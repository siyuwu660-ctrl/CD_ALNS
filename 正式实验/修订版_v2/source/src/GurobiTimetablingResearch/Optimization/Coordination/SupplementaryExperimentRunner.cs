using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;

namespace GurobiTimetablingResearch.Optimization;

/// <summary>Runs the isolated quota audit and scalar service experiment.</summary>
internal static class SupplementaryExperimentRunner
{
    /// <summary>Validate a scaled quota input, audit a frozen witness, or run a capped service solve.</summary>
    /// <param name="args">Mode, dataset directory and the mode-specific arguments.</param>
    /// <returns>Zero for a successful check or strict result, two for a missing strict incumbent, one on error.</returns>
    internal static int Run(string[] args)
    {
        try
        {
            var clock = Stopwatch.StartNew();
            int threads = SolverThreadOptions.Parse(args);
            int workers = RuntimeProvenance.ParseWorkers(args);
            int endpoint = CheckerEndpointOccupationArgumentParser.Parse(args);
            args = args.Where(argument => !argument.StartsWith("--threads=", StringComparison.Ordinal) &&
                !argument.StartsWith("--workers=", StringComparison.Ordinal) &&
                !argument.StartsWith("--endpoint-occupation-seconds=", StringComparison.Ordinal)).ToArray();
            if (args.Length < 3)
                throw new ArgumentException("Supply a supplementary mode and dataset.");
            TimetablingInstance instance = new NormalizedDatasetLoader().Load(Path.GetFullPath(args[2]));
            if (args.Length == 3 && args[1] == "quota")
            {
                WriteQuotaAudit(instance);
                return 0;
            }
            if (args.Length == 4 && args[1] == "audit")
            {
                var snapshot = MasterSolutionSnapshotStore.Load(args[3], instance.Meta.InstanceName,
                    instance.Trains.Select(train => train.TrainIndex).ToHashSet());
                var objective = ServiceBusinessObjectiveEvaluator.Calculate(instance, snapshot,
                    ServiceWindowPolicy.Create(instance, new(true)));
                Console.WriteLine(JsonSerializer.Serialize(objective));
                return 0;
            }
            if (args.Length is not (6 or 7) || args[1] is not ("sp" or "sp-check"))
                throw new ArgumentException("Supply total, reserve and optional span cap for sp-check; sp requires a cap and output.");
            double total = double.Parse(args[3], CultureInfo.InvariantCulture);
            double reserve = double.Parse(args[4], CultureInfo.InvariantCulture);
            double cap = double.Parse(args[5], CultureInfo.InvariantCulture);
            if (!double.IsFinite(cap) || cap <= 0 || !double.IsFinite(total) || !double.IsFinite(reserve) ||
                reserve <= 0 || total <= reserve)
                throw new ArgumentException("Invalid total, reserve or span cap in seconds.");
            if (args[1] == "sp-check" && args.Length == 6)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { caseName=instance.Meta.InstanceName, trains=instance.Trains.Count,
                    objective="MinServicePenaltyUnderSpanCap", total, reserve, spanCapSeconds=cap, threads, seed=0, endpointOccupationSeconds=endpoint,
                    runtimeProvenance=RuntimeProvenance.Capture(workers,threads) }));
                return 0;
            }
            if (args[1] != "sp" || args.Length != 7)
                throw new ArgumentException("Scalar service optimization requires a fresh output path.");
            var result = DirectJointMipRunner.Solve(instance,
                new(args[6], total - clock.Elapsed.TotalSeconds, reserve, Seed:0, Threads:threads, EndpointOccupationSeconds:endpoint, Workers:workers, SpanCapSeconds:cap));
            Console.WriteLine(JsonSerializer.Serialize(new { result.Status, result.JointFeasible, result.NativeStatus }));
            return result.Status.StartsWith("Error", StringComparison.Ordinal) ? 1 : result.JointFeasible ? 0 : 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    /// <summary>Check whether a replayed span respects the cap within the existing solver residual tolerance.</summary>
    /// <param name="actual">Recomputed span in seconds.</param>
    /// <param name="cap">Experimental maximum span in seconds.</param>
    /// <returns>True for a finite span within the cap.</returns>
    internal static bool WithinSpanCap(double actual, double cap) =>
        double.IsFinite(actual) && actual <= cap + TimetableTimePolicy.NumericToleranceSeconds;

    /// <summary>Report necessary legal counts for every station quota using permanent modes and hard event bounds.</summary>
    /// <param name="instance">Frozen instance already loaded with the effective integer quota rules.</param>
    private static void WriteQuotaAudit(TimetablingInstance instance)
    {
        var modes = StopModePreprocessor.Analyze(instance);
        var bounds = HardEventBoundPropagator.Build(instance);
        var decisions = modes.Decisions.ToDictionary(row => row.StopId, StringComparer.OrdinalIgnoreCase);
        double epsilon = TimetableTimePolicy.NumericToleranceSeconds;
        var rows = instance.StationStopQuotaRules.Select(rule =>
        {
            var matched = instance.TrainStops.Where(stop => stop.StationName.Equals(rule.StationName, StringComparison.OrdinalIgnoreCase) &&
                stop.TrainType.Equals(rule.TrainType, StringComparison.OrdinalIgnoreCase)).ToArray();
            var legal = matched.Where(stop => stop.StopRequirement != StopRequirement.MustPass &&
                decisions[stop.StopId].Analysis.Stopping.IsFeasible).ToArray();
            var timed = legal.Select(stop => (Stop:stop, Window:stop.StopRole == TrainStopRole.Origin ?
                bounds.Departure(stop.StopId) : bounds.Arrival(stop.StopId))).ToArray();
            int possible = timed.Count(row => row.Window.Lower <= rule.EndTimeSeconds + epsilon &&
                row.Window.Upper >= rule.StartTimeSeconds - epsilon);
            int required = timed.Count(row => decisions[row.Stop.StopId].FixedStopValue == 1 &&
                row.Window.Lower >= rule.StartTimeSeconds && row.Window.Upper <= rule.EndTimeSeconds);
            string reason = rule.MinStops > rule.MaxStops ? "MinimumAboveOriginalMaximum" :
                possible < rule.MinStops ? "TooFewLegalStopsInWindow" :
                required > rule.MaxStops ? "TooManyMandatoryStopsInWindow" : "PassNecessaryChecks";
            return new { rule, matching=matched.Length, legal=legal.Length, possible, required, reason };
        }).ToArray();
        string? error = null;
        try { StationQuotaPreflight.Validate(instance, modes, bounds); }
        catch (InvalidDataException contradiction) { error = contradiction.Message; }
        if (error is null && (modes.Contradictions.Count > 0 || bounds.Contradictions.Count > 0))
            error = "Permanent mode or hard-event bounds contradict.";
        Console.WriteLine(JsonSerializer.Serialize(new { caseName=instance.Meta.InstanceName, trains=instance.Trains.Count,
            preflightPassed=error is null, error, rows }, new JsonSerializerOptions { PropertyNamingPolicy=JsonNamingPolicy.CamelCase }));
    }
}
