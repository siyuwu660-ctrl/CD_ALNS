using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gurobi;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C5;

/// <summary>Checks the same two-train endpoint timetable through all C5 acceptance paths.</summary>
internal static class EndpointGate
{
    private const int ExtendedSeconds = 300;

    /// <summary>Runs the production models and validators for fixed endpoint movements 120 seconds apart.</summary>
    /// <param name="smallDataset">Original normalized Small directory, read only for CSV schemas.</param>
    /// <param name="validationRelease">Independent validator Release directory.</param>
    /// <param name="output">New evidence directory for the fixture and both duration runs.</param>
    /// <returns>The accepted zero-second snapshot path for other gates.</returns>
    internal static string Run(string smallDataset, string validationRelease, string output)
    {
        string dataset = Path.Combine(output, "fixture");
        WriteFixture(smallDataset, dataset);
        var instance = new NormalizedDatasetLoader().Load(dataset);
        var policy = ServiceWindowPolicy.Create(instance, new(true));
        Gate.Require(CheckerEndpointOccupationArgumentParser.Parse([]) == 0 &&
            CheckerEndpointOccupationArgumentParser.Parse(["--endpoint-occupation-seconds=300"]) == ExtendedSeconds,
            "Endpoint CLI defaults or explicit duration changed.");

        var zero = RunDirect(dataset, output, 0, expectFeasible: true);
        var extended = RunDirect(dataset, output, ExtendedSeconds, expectFeasible: false);
        Gate.Require(zero == "JointFeasible" && extended == "ProvenInfeasible",
            $"Unexpected complete MILP outcomes: {zero}, {extended}.");

        string saved = Path.Combine(output, "direct-0", "best_joint.snapshot.json");
        var original = MasterSolutionSnapshotStore.Load(saved, instance.Meta.InstanceName,
            instance.Trains.Select(train => train.TrainIndex).ToHashSet());
        Gate.Require(original.EndpointOccupationSeconds == 0 && original.VerifiedMicroAssignments?.Count == 4,
            "The accepted snapshot did not record the zero-second rule and all selected resources.");

        string legacyPath = Path.Combine(output, "legacy-120s.snapshot.json");
        var legacy = JsonNode.Parse(File.ReadAllText(saved))!.AsObject();
        legacy["formatVersion"] = 6;
        legacy.Remove("endpointOccupationSeconds");
        File.WriteAllText(legacyPath, legacy.ToJsonString());
        var candidate = original with { EndpointOccupationSeconds = null, VerifiedMicroAssignments = null };
        using var persistent = new PersistentMacroCandidateVerifier(instance, policy);
        var budget = Stopwatch.StartNew();
        double Remaining() => Math.Max(0, 45 - budget.Elapsed.TotalSeconds);
        ResourceConflictProfile? prior = null;
        var outcomes = new List<object>();
        foreach (int seconds in new[] { 0, ExtendedSeconds })
        {
            bool accept = seconds == 0;
            string run = Path.Combine(output, $"checks-{seconds}");
            Directory.CreateDirectory(run);
            var profile = ResourceConflictProfiler.Evaluate(instance, candidate, Remaining, previous: prior,
                endpointOccupationSeconds: seconds);
            Gate.Require(profile.Complete && profile.UnknownStations == 0 && profile.StationCacheHits == 0 &&
                (profile.Conflicts.Count == 0) == accept, "Resource profiling or duration-isolated station reuse failed.");
            prior = profile;
            var macro = persistent.VerifyMacroOnly(candidate, Remaining, 8, Path.Combine(run, "macro.log"));
            Gate.Require(macro.Status == "CompleteMacroFeasible", $"Pure macro check rejected {seconds} seconds.");
            var fast = ResourceQualityVerification.VerifyWorking(instance, persistent, candidate, profile, Remaining,
                Path.Combine(run, "fast.log"), endpointOccupationSeconds: seconds);
            Gate.Require((fast.Candidate is not null) == accept &&
                fast.Status == (accept ? "FastVerifiedWorkingCandidate" : "FastFixedResourceRejected"),
                $"Fast verification returned {fast.Status} for {seconds} seconds.");

            using var template = new ResourceMacroTemplate(instance, policy, candidate, Remaining);
            var neighborhood = new ResourceNeighborhood(instance.StopsById.Keys.ToHashSet(),
                new HashSet<string>(), new HashSet<string>(), 0, null);
            var local = ResourceLocalSolver.Solve(template, candidate, neighborhood, profile,
                new(8, Path.Combine(run, "local.log"), RequireZeroMicro: true, EndpointOccupationSeconds: seconds), Remaining);
            Gate.Require((local.Candidate is not null) == accept &&
                (accept ? local.MicroSlack == 0 : local.NativeStatus == GRB.Status.INFEASIBLE),
                $"The fixed-clock local MILP returned {local.Status} ({local.NativeStatus}) for {seconds} seconds.");

            var corman = instance.Stations.Select(station =>
            {
                var problem = CormanStationAdapter.Build(instance, candidate, station, () => Remaining() > 0,
                    endpointOccupationSeconds: seconds);
                return CormanSmtSolver.Solve(problem.Problem, problem.Boundaries, () => Remaining() > 0).Status;
            }).ToArray();
            Gate.Require(corman.All(status => status == (accept ? CormanStatus.Feasible : CormanStatus.Infeasible)),
                "Corman disagreed on fixed-clock endpoint station feasibility.");

            var strict = Stages45JointVerifier.Verify(instance, candidate, policy, Remaining, 8, run, 0,
                promotionSlots: 0, endpointOccupationSeconds: seconds);
            using var strictReport = JsonDocument.Parse(File.ReadAllText(Path.Combine(run, "round_000_micro.json")));
            string status = accept ? "Feasible" : "ProvenInfeasible";
            Gate.Require(strict.CompleteMacro && strict.JointFeasible == accept &&
                strictReport.RootElement.GetProperty("status").GetString() == status &&
                strictReport.RootElement.GetProperty("independentStatus").GetString() == status,
                "The two internal microscopic checkers disagreed on the fixed-clock endpoint timetable.");

            var readback = SavedJointSnapshotVerifier.Run(instance, legacyPath, Path.Combine(run, "replay"), 0.05,
                seconds, Remaining, policy);
            using var replayReport = JsonDocument.Parse(File.ReadAllText(readback.ReportPath));
            int overlapFindings = replayReport.RootElement.GetProperty("fixedAssignmentValidation").GetProperty("findings")
                .EnumerateArray().Count(finding => finding.GetProperty("code").GetString() == "saved_track_occupation_overlap");
            Gate.Require(readback.Passed == accept && readback.FixedAssignmentValid == accept && readback.MacroViolationCount == 0 &&
                overlapFindings == (accept ? 0 : 2), $"Main saved replay returned the wrong confirmed occupation findings: {readback}.");
            var independent = RunIndependent(validationRelease, dataset, legacyPath, run, seconds);
            Gate.Require(independent.ExitCode == (accept ? 0 : 2) &&
                independent.Report.GetProperty("passed").GetBoolean() == accept &&
                independent.Report.GetProperty("endpointOccupationSeconds").GetInt32() == seconds &&
                independent.Report.GetProperty("findings").EnumerateArray()
                    .Count(finding => finding.GetProperty("ruleId").GetString() == "RESOURCE_TRACK_OCCUPATION") == (accept ? 0 : 2),
                $"Independent CLI returned the wrong endpoint diagnosis for {seconds} seconds.");
            outcomes.Add(new { endpointOccupationSeconds = seconds, macro.Status, fastStatus = fast.Status,
                localStatus = local.Status, strict = strict.Status, readback.Passed, independent.ExitCode,
                corman = corman.Select(item => item.ToString()) });
        }

        Gate.Require(persistent.BuildCount == 1, "Pure macro carrier rebuilt when only endpoint occupation changed.");
        Gate.Require(ResourceQualityVerification.CandidateKey(candidate) !=
            ResourceQualityVerification.CandidateKey(candidate with { EndpointOccupationSeconds = ExtendedSeconds }),
            "Fast candidate identities omitted the endpoint occupation contract.");
        Gate.Require(MicroWitnessCertificate.CurrentRuleVersion(instance, 0) !=
            MicroWitnessCertificate.CurrentRuleVersion(instance, ExtendedSeconds), "Fixed-structure rule versions ignored endpoint seconds.");
        var mismatch = RunIndependent(validationRelease, dataset, saved, output, ExtendedSeconds);
        Gate.Require(mismatch.ExitCode != 0 && mismatch.Report.GetProperty("findings").EnumerateArray()
            .Any(finding => finding.GetProperty("ruleId").GetString() == "ENDPOINT_OCCUPATION_MISMATCH"),
            "ReadOnlyValidation accepted a duration different from the versioned snapshot.");
        try
        {
            SavedJointSnapshotVerifier.Run(instance, saved, Path.Combine(output, "mismatch-main"), 0.05, ExtendedSeconds);
            throw new InvalidOperationException("Main replay accepted a duration different from the versioned snapshot.");
        }
        catch (InvalidDataException exception) when (exception.Message.Contains("differs from requested", StringComparison.Ordinal))
        {
            // Expected contract mismatch at the saved snapshot boundary.
        }

        string contactOutput = Path.Combine(output, "touching-boundary");
        string contactData = Path.Combine(contactOutput, "fixture");
        WriteFixture(smallDataset, contactData, separationSeconds: ExtendedSeconds);
        string boundary = RunDirect(contactData, contactOutput, ExtendedSeconds, expectFeasible: true);
        string boundarySnapshot = Path.Combine(contactOutput, "direct-300", "best_joint.snapshot.json");
        var contactInstance = new NormalizedDatasetLoader().Load(contactData);
        var recordedRule = MasterSolutionSnapshotStore.Load(boundarySnapshot, contactInstance.Meta.InstanceName,
            contactInstance.Trains.Select(train => train.TrainIndex).ToHashSet());
        var defaultMain = SavedJointSnapshotVerifier.Run(contactInstance, boundarySnapshot, Path.Combine(contactOutput, "replay"), 0.05);
        var defaultIndependent = RunIndependent(validationRelease, contactData, boundarySnapshot, contactOutput);
        Gate.Require(boundary == "JointFeasible" && recordedRule.EndpointOccupationSeconds == ExtendedSeconds &&
            defaultMain.Passed && defaultIndependent.ExitCode == 0 &&
            defaultIndependent.Report.GetProperty("endpointOccupationSeconds").GetInt32() == ExtendedSeconds,
            "The exact 300-second boundary or replay inference from versioned metadata failed.");

        CheckFixedLp(contactInstance, recordedRule, contactOutput);
        Stages45Runner.Write(output, "endpoint_gate.json", new { zeroSecondDirect = zero, extendedSecondDirect = extended,
            endpointsGapSeconds = 120, outcomes, touchingBoundarySeconds = ExtendedSeconds, touchingBoundaryDirect = boundary,
            fixedLpStatus = "JointFeasible" });
        return saved;
    }

    /// <summary>Solves the fixed-structure LP using certificates with exact 300-second endpoint offsets.</summary>
    /// <param name="instance">The touching-boundary fixture.</param>
    /// <param name="snapshot">Accepted 300-second snapshot with complete station assignments.</param>
    /// <param name="output">Directory for continuous optimization and strict replay evidence.</param>
    private static void CheckFixedLp(TimetablingInstance instance, MasterSolutionSnapshot snapshot, string output)
    {
        var policy = ServiceWindowPolicy.Create(instance, new(true));
        string ruleVersion = MicroWitnessCertificate.CurrentRuleVersion(instance, ExtendedSeconds);
        var certificates = snapshot.VerifiedMicroAssignments!.GroupBy(witness => witness.StationName).Select(station =>
        {
            var built = MicroWitnessCertificateBuilder.Build(new(instance, snapshot, station.ToArray(),
                instance.Meta.InstanceName, ruleVersion, 0, ExtendedSeconds));
            return built.Certificate ?? throw new InvalidDataException(built.Reason);
        }).ToArray();
        var occupationRows = certificates.SelectMany(certificate => certificate.Conditions)
            .Where(row => row.Kind == MicroCertificateConditionKind.TrackOccupationOrder).ToArray();
        Gate.Require(occupationRows.Length == 2 && occupationRows.All(row => row.MinimumDifferenceSeconds == 0 &&
            row.EarlierOffsetSeconds - row.LaterOffsetSeconds == ExtendedSeconds),
            "Fixed-structure certificate rows do not encode exact endpoint occupation.");
        var budget = Stopwatch.StartNew();
        double Remaining() => Math.Max(0, 15 - budget.Elapsed.TotalSeconds);
        using var coordinator = FixedDiscreteContinuousCoordinator.Build(instance, snapshot, certificates,
            stationEventEdges: SavedJointSnapshotVerifier.ResolveSavedStationEdges(instance, snapshot),
            endpointOccupationSeconds: ExtendedSeconds, serviceWindows: policy, spanFirstRetiming: true, remaining: Remaining);
        var retimed = coordinator.SolveSpanFirst(Remaining(), Remaining, Path.Combine(output, "fixed-lp.log"));
        Gate.Require(retimed?.Snapshot?.EndpointOccupationSeconds == ExtendedSeconds && retimed.MacroValidated,
            "Continuous retiming did not preserve the 300-second endpoint rule.");
        var proof = Stages45JointVerifier.Verify(instance, retimed!.Snapshot!, policy, Remaining, 8, output, 1,
            promotionSlots: 0, preferredAssignments: snapshot.VerifiedMicroAssignments, endpointOccupationSeconds: ExtendedSeconds);
        Gate.Require(proof.JointFeasible && proof.Readback?.Passed == true,
            "The fixed-structure LP candidate did not pass strict 300-second readback.");
    }

    /// <summary>Calls the complete MILP command and returns the persisted solver disposition.</summary>
    /// <param name="dataset">Two-train normalized input folder.</param>
    /// <param name="output">Parent evidence folder.</param>
    /// <param name="seconds">Endpoint occupation to pass through the CLI.</param>
    /// <param name="expectFeasible">Whether the configured duration fits the fixture.</param>
    /// <returns>Solver summary status for the requested rule.</returns>
    private static string RunDirect(string dataset, string output, int seconds, bool expectFeasible)
    {
        string run = Path.Combine(output, $"direct-{seconds}");
        int exit = DirectJointMipRunner.Run([$"--dataset={dataset}", $"--direct-output={run}",
            "--direct-total=20", "--direct-reserve=4", "--direct-threads=1", $"--endpoint-occupation-seconds={seconds}"]);
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(run, "configuration.json")));
        using var summary = JsonDocument.Parse(File.ReadAllText(Path.Combine(run, "summary.json")));
        Gate.Require(exit == (expectFeasible ? 0 : 2) &&
            config.RootElement.GetProperty("endpointOccupationSeconds").GetInt32() == seconds, "Direct MILP CLI duration was not recorded.");
        return summary.RootElement.GetProperty("status").GetString()!;
    }

    /// <summary>Replays the exact saved bytes using the independent production CLI.</summary>
    /// <param name="validationRelease">Directory containing the independent validator DLL.</param>
    /// <param name="dataset">Normalized instance folder.</param>
    /// <param name="snapshot">Versioned or legacy saved solution path.</param>
    /// <param name="output">Directory for the CLI's JSON output.</param>
    /// <param name="seconds">Optional explicit endpoint occupation argument in seconds.</param>
    /// <returns>Native exit code and structured audit report.</returns>
    private static (int ExitCode, JsonElement Report) RunIndependent(string validationRelease, string dataset,
        string snapshot, string output, int? seconds = null)
    {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("Missing dotnet host.");
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string assembly = Path.Combine(validationRelease, "GurobiTimetablingResearch.ReadOnlyValidation.dll");
        foreach (string argument in new[] { assembly, "--verify-saved-joint", $"--dataset={dataset}", $"--snapshot={snapshot}" })
            start.ArgumentList.Add(argument);
        if (seconds.HasValue) start.ArgumentList.Add($"--endpoint-occupation-seconds={seconds.Value}");
        using Process process = Process.Start(start) ?? throw new IOException("Independent validator did not start.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Independent validation exceeded 30 seconds.");
        }

        string json = stdout.GetAwaiter().GetResult();
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException($"Independent validator produced no report: {stderr.GetAwaiter().GetResult()}");
        File.WriteAllText(Path.Combine(output, "independent.json"), json);
        using var report = JsonDocument.Parse(json);
        return (process.ExitCode, report.RootElement.Clone());
    }

    /// <summary>Builds two trains with one track per endpoint and no route-headway records.</summary>
    /// <param name="source">Small input directory supplying normalized table headers.</param>
    /// <param name="destination">New synthetic fixture directory.</param>
    /// <param name="separationSeconds">Fixed difference between both trains' corresponding event clocks.</param>
    private static void WriteFixture(string source, string destination, int separationSeconds = 120)
    {
        Directory.CreateDirectory(destination);
        var rows = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["!计算目标区段"] = ["1,A-B"],
            ["区间"] = ["A-B,A,B,上行,双线,1"],
            ["车站"] = ["A", "B"],
            ["运行标尺"] = ["r,A-B,100,0,0,100,0,0"],
            ["股道"] = ["A,1", "B,1"],
            ["进路"] = ["1,A,A-B,1,发车", "2,B,A-B,1,接车"],
            ["列车停站股道"] = ["1,1,A,1", "1,2,B,1", "2,1,A,1", "2,2,B,1"],
            ["列车"] = []
        };
        foreach ((int train, int departure) in new[] { (1, 1000), (2, 1000 + separationSeconds) })
        {
            int arrival = departure + 100;
            rows["列车"].Add(FormattableString.Invariant(
                $"{train},T{train},客车,1,A,,,{departure},1,1,是,0,必停,0,0,,,0,0,{departure},{departure},{departure},{departure}"));
            rows["列车"].Add(FormattableString.Invariant(
                $"{train},T{train},客车,2,B,A-B,{arrival},,1,1,是,0,必停,0,0,r,,0,0,{arrival},{arrival},{arrival},{arrival}"));
        }
        foreach (string schema in Directory.EnumerateFiles(source, "*.csv"))
        {
            string name = Path.GetFileNameWithoutExtension(schema);
            string header = File.ReadLines(schema).First();
            IReadOnlyList<string> contents = rows.TryGetValue(name, out var values) ? values : [];
            File.WriteAllLines(Path.Combine(destination, Path.GetFileName(schema)), [header, ..contents]);
        }
    }
}
