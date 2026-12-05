using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gurobi;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C5;

/// <summary>Exercises the actual section envelope, continuous repair rounds, and strict saved acceptance.</summary>
internal static class SequentialGate
{
    /// <summary>Runs native synthetic checks and both datasets through the baseline command entry point.</summary>
    /// <param name="smallDataset">Normalized Small data, also used as the synthetic CSV schema.</param>
    /// <param name="output">New evidence root for the fixture and run summaries.</param>
    internal static void Run(string smallDataset, string output)
    {
        string fixture = Path.Combine(output, "conflict-input");
        CreateFixture(smallDataset, fixture);
        var instance = new NormalizedDatasetLoader().Load(fixture);
        var policy = ServiceWindowPolicy.Create(instance, new(true));
        var followingOrigin = instance.Trains.Single(train => train.TrainIndex == 2).OrderedStops[0];

        using (var ordinary = SequentialUpperEnvelopeRunner.BuildMacro(instance, policy, upperEnvelope: false))
        using (var upper = SequentialUpperEnvelopeRunner.BuildMacro(instance, policy, upperEnvelope: true))
        {
            Require(ordinary.SectionConflictCandidates.SequenceEqual(upper.SectionConflictCandidates) &&
                upper.SectionConflictCandidates.Count == 1 && upper.StationEventConflictCandidates.Count == 0 &&
                upper.StationEventPrecedenceVars.Count == 0 &&
                ordinary.Model.NumConstrs == upper.Model.NumConstrs && ordinary.Model.NumIntVars == upper.Model.NumIntVars,
                "Upper-envelope stage must use the ordinary section conflict graph and row families.");
            Require(SolveDeparture(ordinary, followingOrigin.StopId) == 1000 &&
                SolveDeparture(upper, followingOrigin.StopId) == 1120,
                "The ordinary macro admits a zero gap and the upper macro must enforce the largest recorded 120 s.");
        }

        string conflictRun = Path.Combine(output, "conflict");
        int conflictExit = RunBaseline(fixture, conflictRun, 25, 10, 300);
        Require(conflictExit == 2, "A finished run without a strict joint candidate must exit 2.");
        using (var report = ReadSummary(conflictRun))
        {
            JsonElement result = report.RootElement;
            var rounds = result.GetProperty("rounds").EnumerateArray().ToArray();
            Require(result.GetProperty("scope").GetString() == SequentialUpperEnvelopeRunner.Scope &&
                result.GetProperty("status").GetString() == "MicroInfeasible" &&
                !result.GetProperty("jointFeasible").GetBoolean() && rounds.Length == 4,
                "The fixed 120 s departure gap must retain the real endpoint conflict through rounds 0 to 3.");
            for (int index = 0; index < rounds.Length; index++)
            {
                var round = rounds[index];
                Require(round.GetProperty("round").GetInt32() == index &&
                    round.GetProperty("conflictingStationCount").GetInt32() == 1 &&
                    Math.Abs(round.GetProperty("conflictViolationSeconds").GetDouble() - 180) <=
                        TimetableTimePolicy.NumericToleranceSeconds,
                    $"Expected one physical origin-track overlap of 180 s in synthetic round {index}.");
                if (index > 0)
                {
                    Require(round.GetProperty("repairStatus").GetString() == "Optimal" &&
                        round.GetProperty("repairIntegerVariables").GetInt32() == 0 &&
                        round.GetProperty("softRows").GetInt32() == 2 &&
                        Math.Abs(round.GetProperty("minimumSlackSeconds").GetDouble() - 180) <=
                            TimetableTimePolicy.NumericToleranceSeconds,
                        $"Expected exact soft occupation and route rows in continuous repair round {index}.");
                }
            }
        }

        string clearRun = Path.Combine(output, "same-input-zero-endpoint");
        Require(RunBaseline(fixture, clearRun, 25, 10, 0) == 0, "The strict round-zero solution must exit 0.");
        using (var report = ReadSummary(clearRun))
        {
            JsonElement result = report.RootElement;
            Require(result.GetProperty("status").GetString() == "JointFeasible" &&
                result.GetProperty("rounds").GetArrayLength() == 1,
                "The same trains with 0 s endpoint occupation must pass strict verification at k = 0.");
            VerifyIndependent(fixture, result.GetProperty("jointSnapshotPath").GetString()!, clearRun, 0);
        }

        string recoverable = Path.Combine(output, "recoverable-input");
        CreateFixture(smallDataset, recoverable, latestSecondDeparture: 1300);
        string recoverableRun = Path.Combine(output, "recoverable");
        Require(RunBaseline(recoverable, recoverableRun, 25, 10, 300) == 0, "The strictly recovered solution must exit 0.");
        using (var report = ReadSummary(recoverableRun))
        {
            JsonElement result = report.RootElement;
            var rounds = result.GetProperty("rounds").EnumerateArray().ToArray();
            Require(result.GetProperty("status").GetString() == "JointFeasible" && rounds.Length == 2 &&
                rounds[0].GetProperty("conflictViolationSeconds").GetDouble() == 180 &&
                rounds[1].GetProperty("conflictingStationCount").GetInt32() == 0 &&
                rounds[1].GetProperty("minimumSlackSeconds").GetDouble() == 0 &&
                rounds[1].GetProperty("repairIntegerVariables").GetInt32() == 0,
                "The soft LP must move the trailing origin to produce zero slack and a strictly accepted round 1.");
            var repairStages = rounds[1].GetProperty("repairObjectiveStages").EnumerateArray().ToArray();
            Require(repairStages.Select(stage => stage.GetProperty("name").GetString()).SequenceEqual(
                    new[] { "total_slack", "global_span", "service_window_penalty", "running_time_supplement" }) &&
                repairStages.All(stage => stage.GetProperty("status").GetString() == "Optimal"),
                "Zero-slack repair must achieve all scalar lexicographic stages.");
            string path = result.GetProperty("jointSnapshotPath").GetString()!;
            var ids = instance.Trains.Select(train => train.TrainIndex).ToHashSet();
            string caseName = new NormalizedDatasetLoader().Load(recoverable).Meta.InstanceName;
            var initial = MasterSolutionSnapshotStore.Load(Path.Combine(recoverableRun, "stage1_macro.snapshot.json"), caseName, ids);
            var joint = MasterSolutionSnapshotStore.Load(path, caseName, ids);
            Require(initial.StopByStopId.All(pair => joint.StopByStopId[pair.Key] == pair.Value) &&
                initial.SectionPrecedenceByKey.All(pair => joint.SectionPrecedenceByKey[pair.Key] == pair.Value) &&
                joint.DepartureSecondsByStopId[followingOrigin.StopId] == 1300,
                "Successful repair must preserve every original stop and section bit and realize the 300 s occupation gap.");
            VerifyIndependent(recoverable, path, recoverableRun, 300);
        }

        string smallRun = Path.Combine(output, "small");
        int smallExit = RunBaseline(smallDataset, smallRun, 120, 65, 0);
        var nativeObjectiveOrder = Regex.Matches(File.ReadAllText(Path.Combine(smallRun, "stage1_macro.log")),
                @"optimize objective \d+ \(([^)]+)\)", RegexOptions.IgnoreCase)
            .Select(match => match.Groups[1].Value).ToArray();
        string[] objectives = ["global_span", "service_window_penalty", "running_time_supplement"];
        using (var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(smallRun, "stage1_model.json"))))
        {
            var nativePriorities = metadata.RootElement.GetProperty("nativeObjectives").EnumerateArray().ToArray();
            Require(nativePriorities.Select(item => item.GetProperty("name").GetString()).SequenceEqual(objectives) &&
                nativePriorities.Select(item => item.GetProperty("priority").GetInt32()).SequenceEqual(new[] { 5, 4, 3 }),
                "Stage-one native priorities must be span, penalty, supplement.");
        }
        // Gurobi 10 truncates names to eighteen characters in this particular log line.
        Require(nativeObjectiveOrder.SequenceEqual(objectives.Select(name => name[..Math.Min(name.Length, 18)])),
            "The native optimization log must report the same three objective passes in priority order.");
        using (var report = ReadSummary(smallRun))
        {
            JsonElement result = report.RootElement;
            string? status = result.GetProperty("status").GetString();
            var rounds = result.GetProperty("rounds").EnumerateArray().ToArray();
            Require(smallExit == (status == "JointFeasible" ? 0 : 2), "Small standalone exit code must agree with strict acceptance.");
            Require(status is "JointFeasible" or "MicroInfeasible" && rounds.Length is >= 1 and <= 4 &&
                result.GetProperty("macroStationEventConflictCount").GetInt32() == 0 &&
                rounds.Select(round => round.GetProperty("round").GetInt32()).SequenceEqual(Enumerable.Range(0, rounds.Length)) &&
                rounds.Skip(1).All(round => round.GetProperty("repairIntegerVariables").GetInt32() == 0),
                $"Small must complete exact station classification after at most three continuous repairs, got {status}.");
            if (status == "JointFeasible")
                VerifyIndependent(smallDataset, result.GetProperty("jointSnapshotPath").GetString()!, smallRun, 0);
            else
                Require(rounds.Length == 4 && rounds[^1].GetProperty("conflictingStationCount").GetInt32() > 0,
                    "A scoped micro-infeasible result must retain measured conflicts at k = 3.");
        }

        Require(SequentialUpperEnvelopeRunner.Run(["--sequential-upper-envelope"]) == 1,
            "Standalone sequential input errors must exit 1.");
        Console.WriteLine("PASS C5 sequential upper-envelope, objective order, continuous repair and exit codes.");
    }

    /// <summary>Solves a synthetic stage-one macro model to optimality.</summary>
    /// <param name="model">Ordinary or upper-envelope macro model.</param>
    /// <param name="stopId">Trailing train origin identifier.</param>
    /// <returns>Optimal clock of that departure.</returns>
    private static double SolveDeparture(BasicMilpModel model, string stopId)
    {
        model.Model.Set(GRB.IntParam.OutputFlag, 0);
        model.Model.Set(GRB.DoubleParam.TimeLimit, 10);
        model.Model.Set(GRB.IntParam.Threads, 1);
        model.Optimize();
        Require(model.Model.Status == GRB.Status.OPTIMAL, "Synthetic envelope macro did not reach optimality.");
        return model.DepartureVars[stopId].X;
    }

    /// <summary>Runs the sequential baseline command with an explicit short budget.</summary>
    /// <param name="dataset">Normalized test data.</param>
    /// <param name="output">New result directory.</param>
    /// <param name="totalSeconds">Total wall-clock time budget.</param>
    /// <param name="macroSeconds">Wall-clock macro time budget.</param>
    /// <param name="endpointSeconds">Endpoint occupation duration in seconds.</param>
    /// <returns>The standalone CLI exit code.</returns>
    private static int RunBaseline(string dataset, string output, int totalSeconds, int macroSeconds, int endpointSeconds)
    {
        return SequentialUpperEnvelopeRunner.Run(["--sequential-upper-envelope", $"--dataset={dataset}",
            $"--sequential-output={output}", $"--sequential-total={totalSeconds}", $"--sequential-macro={macroSeconds}",
            $"--endpoint-occupation-seconds={endpointSeconds}", "--repair-rounds-cap=3", "--threads=2"]);
    }

    /// <summary>Loads the actual run summary for assertion.</summary>
    /// <param name="output">Completed baseline result directory.</param>
    /// <returns>The parsed summary document, owned by the caller.</returns>
    private static JsonDocument ReadSummary(string output) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "summary.json")));

    /// <summary>Checks the saved joint timetable with the standalone validator CLI.</summary>
    /// <param name="dataset">Original normalized tables.</param>
    /// <param name="snapshot">Strictly accepted snapshot copied by the sequential runner.</param>
    /// <param name="output">Directory receiving independent validation evidence.</param>
    /// <param name="endpointSeconds">Endpoint policy used by the solve.</param>
    private static void VerifyIndependent(string dataset, string snapshot, string output, int endpointSeconds)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "GurobiTimetablingResearch.ReadOnlyValidation.dll"));
        start.ArgumentList.Add("--verify-saved-joint");
        start.ArgumentList.Add("--dataset=" + Path.GetFullPath(dataset));
        start.ArgumentList.Add("--snapshot=" + Path.GetFullPath(snapshot));
        start.ArgumentList.Add($"--endpoint-occupation-seconds={endpointSeconds}");
        using var process = Process.Start(start) ?? throw new IOException("Independent validator did not start.");
        Task<string> json = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Independent validation exceeded 30 s.");
        }

        File.WriteAllText(Path.Combine(output, "independent.json"), json.GetAwaiter().GetResult());
        Require(process.ExitCode == 0, $"Independent validation did not accept {snapshot}: {errors.GetAwaiter().GetResult()}");
    }

    /// <summary>Creates two trains with a 120 s upper-envelope gap and a shared origin track.</summary>
    /// <param name="schemaDirectory">Unmodified normalized production table headers.</param>
    /// <param name="fixture">New directory receiving the synthetic rules and trains.</param>
    /// <param name="latestSecondDeparture">Latest trailing departure, restricting whether repair is possible.</param>
    private static void CreateFixture(string schemaDirectory, string fixture, int latestSecondDeparture = 1120)
    {
        if (Directory.Exists(fixture)) throw new IOException("Sequential conflict fixture already exists.");
        Directory.CreateDirectory(fixture);
        Dictionary<string, string[]> rows = new()
        {
            ["!计算目标区段"] = ["1,A-B"],
            ["区间"] = ["A-B,A,B,上行,双线,1"],
            ["车站"] = ["A", "B"],
            ["运行标尺"] = ["r,A-B,130,0,0,130,0,0"],
            ["列车"] = ["1,T1,客车,1,A,,,1000,1,1,是,0,必停,0,0,,,0,0,1000,1000,1000,1000",
                "1,T1,客车,2,B,A-B,1130,,1,1,是,0,必停,0,0,r,,0,0,1130,1130,1130,1130",
                $"2,T2,客车,1,A,,,1120,1,1,是,0,必停,0,0,,,0,0,1000,{latestSecondDeparture},1000,{latestSecondDeparture}",
                $"2,T2,客车,2,B,A-B,1250,,1,1,是,0,必停,0,0,r,,0,0,1130,{latestSecondDeparture + 130},1130,{latestSecondDeparture + 130}"],
            ["股道"] = ["A,1", "B,1", "B,2"],
            ["进路"] = ["1,A,A-B,1,发车", "2,A,A-B,1,发车", "3,B,A-B,1,接车", "4,B,A-B,2,接车"],
            ["间隔时间"] = ["1,1,30", "1,2,60", "2,1,120"],
            ["列车停站股道"] = ["1,1,A,1", "1,2,B,1", "2,1,A,1", "2,2,B,2"]
        };
        foreach (string file in Directory.EnumerateFiles(schemaDirectory, "*.csv"))
        {
            string header = File.ReadLines(file).First();
            File.WriteAllLines(Path.Combine(fixture, Path.GetFileName(file)),
                new[] { header }.Concat(rows.GetValueOrDefault(Path.GetFileNameWithoutExtension(file)) ?? []));
        }
    }

    /// <summary>Fails the gate with the violated evidence contract.</summary>
    /// <param name="condition">Observed assertion result.</param>
    /// <param name="message">Assertion context.</param>
    /// <exception cref="InvalidOperationException">The assertion failed.</exception>
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
