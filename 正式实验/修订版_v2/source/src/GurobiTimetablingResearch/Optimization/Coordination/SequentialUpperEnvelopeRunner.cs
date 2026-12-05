using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Gurobi;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;

namespace GurobiTimetablingResearch.Optimization;

internal sealed record SequentialUpperEnvelopeOptions(string OutputDirectory, double TotalSeconds = 43200,
    double MacroSeconds = 3600, int RepairRoundsCap = 3, int Seed = 0, int Threads = 4, int Workers = 1,
    int EndpointOccupationSeconds = StationEndpointOccupationPolicy.DefaultSeconds);

internal sealed record SequentialRound(int Round, bool IsFeasible, int ConflictingStationCount,
    double ConflictViolationSeconds, int UnknownStationCount, int MissingDomainVisits, double Seconds,
    string? StrictVerificationStatus, string? RepairStatus, int? RepairIntegerVariables, int? SoftRows,
    int? IncompatibleTrackPairs, double? MinimumSlackSeconds, IReadOnlyList<SequentialRepairStage>? RepairObjectiveStages);

internal sealed record SequentialUpperEnvelopeResult(string Scope, string Status, bool JointFeasible, double Seconds,
    int MacroNativeStatus, int MacroSectionConflictCount, int MacroStationEventConflictCount, int ConflictingStationCount,
    double ConflictViolationSeconds, IReadOnlyList<SequentialRound> Rounds, ServiceObjectiveVector? Objective,
    string? JointSnapshotPath, RuntimeProvenance RuntimeProvenance);

/// <summary>Runs the section upper-envelope baseline with exact station assignment and bounded continuous repair.</summary>
internal static class SequentialUpperEnvelopeRunner
{
    internal const string Scope = "SequentialUpperEnvelopeBaseline";

    /// <summary>Runs the baseline from a normalized dataset and writes its run evidence.</summary>
    /// <param name="args">Dataset, output, solve budgets, thread settings and endpoint options.</param>
    /// <returns>Zero for a strictly accepted joint result, two for a completed run without one, or one on execution error.</returns>
    internal static int Run(string[] args)
    {
        try
        {
            var result = RunWithArguments(args);
            Console.WriteLine(JsonSerializer.Serialize(result));
            return result.JointFeasible ? 0 : 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>Decodes the standalone CLI and starts the sequential baseline.</summary>
    /// <param name="args">Explicit command-line arguments.</param>
    /// <returns>The baseline result.</returns>
    private static SequentialUpperEnvelopeResult RunWithArguments(string[] args)
    {
        string? Value(string key) => args.SingleOrDefault(arg => arg.StartsWith(key, StringComparison.Ordinal))?[key.Length..];
        string Need(string key) => Value(key) ?? throw new ArgumentException("Missing " + key);
        double Number(string key, double fallback) =>
            Value(key) is string value ? double.Parse(value, CultureInfo.InvariantCulture) : fallback;
        int Integer(string key, int fallback) =>
            Value(key) is string value ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;

        var instance = new NormalizedDatasetLoader().Load(Path.GetFullPath(Need("--dataset=")));
        double total = Number("--sequential-total=", 43200);
        var options = new SequentialUpperEnvelopeOptions(Need("--sequential-output="), total,
            Number("--sequential-macro=", Math.Min(3600, total * .75)), Integer("--repair-rounds-cap=", 3),
            Integer("--seed=", 0), SolverThreadOptions.Parse(args), RuntimeProvenance.ParseWorkers(args),
            CheckerEndpointOccupationArgumentParser.Parse(args));
        return Solve(instance, options);
    }

    /// <summary>Solves the two-stage baseline and publishes only strictly verified joint evidence.</summary>
    /// <param name="instance">Complete original instance and resource data.</param>
    /// <param name="options">Budget, solver configuration and new evidence directory.</param>
    /// <returns>Scoped status, native macro evidence, actual per-round conflicts and any accepted timetable.</returns>
    /// <exception cref="ArgumentException">The configured solve budgets or integer options are invalid.</exception>
    /// <exception cref="IOException">The requested evidence directory already exists.</exception>
    internal static SequentialUpperEnvelopeResult Solve(TimetablingInstance instance, SequentialUpperEnvelopeOptions options)
    {
        if (!double.IsFinite(options.TotalSeconds) || !double.IsFinite(options.MacroSeconds) ||
            options.TotalSeconds <= 0 || options.MacroSeconds <= 0 || options.MacroSeconds >= options.TotalSeconds ||
            options.RepairRoundsCap is < 0 or > 3 || options.Seed is < 0 or > 2_000_000_000 ||
            options.Threads is < 1 or > SolverThreadOptions.Maximum || options.Workers < 1)
            throw new ArgumentException("Invalid sequential upper-envelope options.", nameof(options));

        _ = StationEndpointOccupationPolicy.ResolveSavedSeconds(options.EndpointOccupationSeconds);
        string output = Path.GetFullPath(options.OutputDirectory);
        if (Directory.Exists(output) || File.Exists(output)) throw new IOException("Refusing to overwrite sequential run evidence.");
        Directory.CreateDirectory(output);
        var clock = Stopwatch.StartNew();
        double Remaining() => Math.Max(0, options.TotalSeconds - clock.Elapsed.TotalSeconds);
        var policy = ServiceWindowPolicy.Create(instance, new(true));
        List<SequentialRound> rounds = [];
        int macroStatus = 0, sectionConflicts = 0, stationConflicts = 0;
        string? jointSnapshotPath = null;
        ServiceObjectiveVector? acceptedObjective = null;
        Stages45Runner.Write(output, "configuration.json", new
        {
            scope = Scope,
            options,
            instance.Meta,
            policy,
            stage1 = new { sectionConflictGraph = "CompleteMacro", envelope = "MaximumRecordedDirectedHeadway",
                stationEventEdges = 0, endpointOccupationApplies = false,
                objectiveOrder = new[] { "GlobalSpan", "ServicePenalty", "RunningSupplement" } },
            stage2 = new { envelope = "OriginalLowerEnvelope", macroBranch = "FixedInitialIntegerDecisions",
                endpointOccupationApplies = true, objectiveOrder = new[] { "TotalStationSlack", "GlobalSpan" },
                zeroSlackObjectiveOrder = new[] { "TotalStationSlack", "GlobalSpan", "ServicePenalty", "RunningSupplement" } },
            endpointOccupationSeconds = options.EndpointOccupationSeconds,
            runtimeProvenance = RuntimeProvenance.Capture(options.Workers, options.Threads)
        });

        MasterSolutionSnapshot candidate;
        IReadOnlyDictionary<string, double> branch;
        using (var macro = BuildMacro(instance, policy, upperEnvelope: true))
        {
            GRBModel native = macro.Model;
            sectionConflicts = macro.SectionConflictCandidates.Count;
            stationConflicts = macro.StationEventConflictCandidates.Count;
            ResourceSpanObjectivePolicy.ApplyLocalPriorities(native, qualityPhase: true);
            native.Update();
            var nativeObjectives = Enumerable.Range(0, native.NumObj).Select(index =>
            {
                native.Set(GRB.IntParam.ObjNumber, index);
                return new { name = native.ObjNName, priority = native.ObjNPriority };
            }).OrderByDescending(objective => objective.priority).ToArray();
            native.Set(GRB.IntParam.ObjNumber, 0);
            Stages45Runner.Write(output, "stage1_model.json", new
            {
                sectionConflictCount = sectionConflicts,
                stationEventConflictCount = stationConflicts,
                status = "Built",
                nativeObjectives,
                native.NumConstrs,
                native.NumIntVars
            });
            double macroRemaining = options.MacroSeconds - clock.Elapsed.TotalSeconds;
            if (macroRemaining <= 0) return Finish("UnknownMacroBudget");
            LowMemoryMipPolicy.Apply(native, options.Threads);
            ResourceLocalSolver.ConfigureNumerics(native);
            native.Set(GRB.IntParam.MIPFocus, 1);
            // A nonzero native MIP gap also permits deterioration between multiobjective passes.
            native.Set(GRB.DoubleParam.MIPGap, 0);
            native.Set(GRB.DoubleParam.MIPGapAbs, 0);
            native.Set(GRB.IntParam.Seed, options.Seed);
            native.Set(GRB.IntParam.LogToConsole, 0);
            native.Set(GRB.StringParam.LogFile, Path.Combine(output, "stage1_macro.log"));
            native.Set(GRB.DoubleParam.TimeLimit, Math.Min(macroRemaining, Remaining()));
            macro.Optimize();
            macroStatus = native.Status;
            if (!macro.HasIncumbentSolution)
                return Finish(macroStatus == GRB.Status.INFEASIBLE ? "MacroInfeasible" :
                    macroStatus == GRB.Status.TIME_LIMIT || Remaining() <= 0 ? "UnknownMacroBudget" : "UnknownMacroNoIncumbent");
            var validation = new MasterSolutionValidator().Validate(macro);
            Stages45Runner.Write(output, "stage1_macro_validation.json", validation);
            if (!validation.IsFeasible) return Finish("UnresolvedMacroBusinessValidation");
            candidate = MasterSolutionSnapshot.Capture(macro, endpointOccupationSeconds: options.EndpointOccupationSeconds);
            branch = native.GetVars().Where(variable => variable.VType != GRB.CONTINUOUS)
                .ToDictionary(variable => variable.VarName, variable => Math.Round(variable.X), StringComparer.Ordinal);
        }

        MasterSolutionSnapshotStore.Save(Path.Combine(output, "stage1_macro.snapshot.json"),
            instance.Meta.InstanceName, candidate);
        SequentialRepairResult? repair = null;
        var roundClock = Stopwatch.StartNew();
        for (int round = 0; round <= options.RepairRoundsCap; round++)
        {
            if (Remaining() <= 0) return Finish("UnknownStationBudget");
            var profile = ResourceConflictProfiler.Evaluate(instance, candidate, Remaining,
                endpointOccupationSeconds: options.EndpointOccupationSeconds, stationWorkers: options.Threads);
            var conflictingStations = profile.Stations.Values
                .Where(station => station.Status == MicroSolveStatus.ProvenInfeasible)
                .Select(station => station.StationName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            double violationSeconds = profile.Conflicts.Where(conflict => conflictingStations.Contains(conflict.StationName))
                .Sum(conflict => conflict.Seconds);
            int missingVisits = profile.Stations.Values.Where(station => conflictingStations.Contains(station.StationName) &&
                station.Assignments.Count == 0).Sum(station => station.CoreStopIds.Count);

            Stages45JointProof? proof = null;
            if (profile.Complete && profile.UnknownStations == 0 && conflictingStations.Count == 0)
            {
                proof = Stages45JointVerifier.Verify(instance, candidate, policy, Remaining, Math.Min(120, Remaining()),
                    output, round, promotionSlots: 0, allowClosedQuotaRecovery: false,
                    endpointOccupationSeconds: options.EndpointOccupationSeconds, stationWorkers: options.Threads);
            }

            bool isJoint = proof is { JointFeasible: true, Canonical: not null, Readback.Passed: true };
            var evidence = new SequentialRound(round, isJoint, conflictingStations.Count, violationSeconds,
                profile.UnknownStations, missingVisits, roundClock.Elapsed.TotalSeconds, proof?.Status,
                repair?.Status, repair?.IntegerVariables, repair?.SoftRows, repair?.IncompatibleTrackPairs,
                repair?.MinimumSlackSeconds, repair?.ObjectiveStages);
            rounds.Add(evidence);
            Stages45Runner.Write(output, $"round_{round:D3}.json", new
            {
                scope = Scope, evidence, conflictingStations = conflictingStations.Order(StringComparer.OrdinalIgnoreCase),
                measuredConflicts = profile.Conflicts, readback = proof?.Readback
            });

            if (isJoint)
            {
                acceptedObjective = proof!.Canonical!.ServiceObjective;
                jointSnapshotPath = Path.Combine(output, "best_joint.snapshot.json");
                File.Copy(proof.Readback!.SnapshotPath, jointSnapshotPath);
                return Finish("JointFeasible");
            }

            if (Remaining() <= 0 || proof?.AuditOutcome == StrictCandidateAuditOutcome.BudgetExpired)
                return Finish(proof is null ? "UnknownStationBudget" : "UnknownStrictVerificationBudget");
            if (proof is not null) return Finish("UnresolvedStrictVerification_" + proof.Status);
            if (round == options.RepairRoundsCap)
                return Finish(conflictingStations.Count > 0 ? "MicroInfeasible" : "UnknownStationAssignment");

            roundClock.Restart();
            var plan = SequentialStationRepairPlan.Build(instance, candidate, profile, options.EndpointOccupationSeconds, Remaining);
            if (Remaining() <= 0) return Finish("UnknownRepairBudget");
            repair = SequentialContinuousRepair.Solve(instance, policy, branch, plan, Remaining, options.Threads,
                options.EndpointOccupationSeconds, Path.Combine(output, $"round_{round + 1:D3}_repair.log"));
            if (repair.Snapshot is null)
            {
                Stages45Runner.Write(output, "incomplete_repair.json", new { round = round + 1, repair.Status,
                    repair.IntegerVariables, repair.SoftRows, repair.IncompatibleTrackPairs, repair.MinimumSlackSeconds,
                    repair.MacroValidation, seconds = roundClock.Elapsed.TotalSeconds });
                return Finish(repair.Status);
            }

            candidate = repair.Snapshot;
        }

        throw new InvalidOperationException("Sequential repair did not return a terminal status.");

        /// <summary>Writes the scoped final status and the latest exact station evidence.</summary>
        /// <param name="status">Terminal experiment status.</param>
        /// <returns>The serialized experiment result.</returns>
        SequentialUpperEnvelopeResult Finish(string status)
        {
            var latest = rounds.LastOrDefault();
            var result = new SequentialUpperEnvelopeResult(Scope, status, jointSnapshotPath is not null,
                clock.Elapsed.TotalSeconds, macroStatus, sectionConflicts, stationConflicts,
                latest?.ConflictingStationCount ?? 0, latest?.ConflictViolationSeconds ?? 0, rounds,
                acceptedObjective, jointSnapshotPath, RuntimeProvenance.Capture(options.Workers, options.Threads));
            Stages45Runner.Write(output, "summary.json", result);
            return result;
        }
    }

    /// <summary>Builds the ordinary complete section graph with the chosen directed envelope.</summary>
    /// <param name="instance">Original hard macro constraints and route domains.</param>
    /// <param name="policy">Shared service-window formulation.</param>
    /// <param name="upperEnvelope">Whether the recorded maximum replaces the ordinary lower envelope.</param>
    /// <returns>The native macro model with section precedence and no station-event edges.</returns>
    internal static BasicMilpModel BuildMacro(TimetablingInstance instance, ServiceWindowPolicy policy, bool upperEnvelope) =>
        new BasicMilpModelBuilder(instance, neighborRadius: int.MaxValue, serviceWindows: policy,
            useSectionUpperEnvelope: upperEnvelope).Build();
}
