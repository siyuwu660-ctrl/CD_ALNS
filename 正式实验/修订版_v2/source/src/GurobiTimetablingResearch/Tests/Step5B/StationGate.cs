using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gurobi;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

/// <summary>Compares both station checks and the resource cache at two worker budgets for the same fixed candidates.</summary>
internal static class StationGate
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Reads each case's dataset and source snapshot, then writes evidence under the given directory.</summary>
    /// <param name="args">Artifact directory followed by three dataset/snapshot pairs for Small, JZ and JH.</param>
    /// <exception cref="ArgumentException">The required fixture arguments are missing.</exception>
    private static void Main(string[] args)
    {
        if (args.Length != 7) throw new ArgumentException("Expected output directory and Small, JZ and JH dataset/snapshot pairs.");
        Directory.CreateDirectory(args[0]);
        foreach (var test in new[] { ("Small", 1), ("JZ", 3), ("JH", 5) })
            Run(test.Item1, args[test.Item2], args[test.Item2 + 1], args[0]);
    }

    /// <summary>Verifies full coverage, ordered results, assignments, conflicting pairs, track orders and cache reuse.</summary>
    /// <param name="name">Case name used in the evidence files.</param>
    /// <param name="dataset">Normalized source dataset.</param>
    /// <param name="sourcePath">Immutable historical snapshot used as the fixture base.</param>
    /// <param name="output">Gate evidence directory.</param>
    private static void Run(string name, string dataset, string sourcePath, string output)
    {
        var instance = new NormalizedDatasetLoader().Load(dataset);
        var source = MasterSolutionSnapshotStore.Load(sourcePath, instance.Meta.InstanceName,
            instance.Trains.Select(train => train.TrainIndex).ToHashSet());
        var candidate = source;
        var request = new MicroFeasibilitySlaveRequest(TrackOrders: candidate.TrackOrders);
        var slave = new StationLevelMicroFeasibilitySlave(candidate.EndpointOccupationSeconds ?? 0);
        var checker = new MasterMicroFeasibilityChecker(candidate.EndpointOccupationSeconds ?? 0);
        var sourceProfile = Profile(1);
        string? injectedStation = null;
        if (!sourceProfile.Stations.Values.Any(station => station.Status == MicroSolveStatus.ProvenInfeasible))
        {
            var congested = instance.TrainStops.Where(stop => stop.StopRole == TrainStopRole.Intermediate)
                .GroupBy(stop => stop.StationName, StringComparer.Ordinal)
                .Where(group => sourceProfile.Stations[group.Key].Status == MicroSolveStatus.Feasible)
                .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal).First();
            injectedStation = congested.Key;
            var arrivals = new Dictionary<string, double>(source.ArrivalSecondsByStopId, StringComparer.OrdinalIgnoreCase);
            var departures = new Dictionary<string, double>(source.DepartureSecondsByStopId, StringComparer.OrdinalIgnoreCase);
            var stops = new Dictionary<string, int>(source.StopByStopId, StringComparer.OrdinalIgnoreCase);
            foreach (var visit in congested)
            {
                arrivals[visit.StopId] = 36000;
                departures[visit.StopId] = 36600;
                stops[visit.StopId] = 1;
            }
            candidate = source with
            {
                ArrivalSecondsByStopId = arrivals, DepartureSecondsByStopId = departures, StopByStopId = stops,
                VerifiedMicroAssignments = null
            };
        }

        using var carrier = CreateStationFixtureCarrier(instance, candidate);
        var sequentialProfile = Measure(() => Profile(1));
        var parallelProfile = Measure(() => Profile(4));
        var sequentialSlave = Measure(() => slave.Solve(carrier, request, stationWorkers: 1));
        var parallelSlave = Measure(() => slave.Solve(carrier, request, stationWorkers: 4));
        var sequentialChecker = Measure(() => checker.Validate(carrier, request, stationWorkers: 1));
        var parallelChecker = Measure(() => checker.Validate(carrier, request, stationWorkers: 4));
        var expectedStations = instance.TrainStops.Select(stop => stop.StationName).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal).ToArray();

        string serialProfileJson = JsonSerializer.Serialize(ProfileEvidence(sequentialProfile.Result), JsonOptions);
        string parallelProfileJson = JsonSerializer.Serialize(ProfileEvidence(parallelProfile.Result), JsonOptions);
        string serialSlaveJson = JsonSerializer.Serialize(SlaveEvidence(sequentialSlave.Result), JsonOptions);
        string parallelSlaveJson = JsonSerializer.Serialize(SlaveEvidence(parallelSlave.Result), JsonOptions);
        string serialCheckerJson = JsonSerializer.Serialize(sequentialChecker.Result, JsonOptions);
        string parallelCheckerJson = JsonSerializer.Serialize(parallelChecker.Result, JsonOptions);
        var cached = Profile(4, sequentialProfile.Result);
        var fixedWitnesses = sequentialSlave.Result.StationResults.Where(station => station.IsFeasible)
            .SelectMany(station => station.AssignmentResult.SelectedAlternatives.Select(choice =>
                new VerifiedMicroAssignmentWitness(station.StationName, choice.RequirementId,
                    choice.TrainIndex, choice.IsStop, choice.TrackName, choice.IncomingRoute?.RouteId, choice.OutgoingRoute?.RouteId)))
            .ToArray();
        var fixedRequest = request with { FixedAssignments = fixedWitnesses };
        var serialFixed = slave.Solve(carrier, fixedRequest, stationWorkers: 1);
        var parallelFixed = slave.Solve(carrier, fixedRequest, stationWorkers: 4);
        var fixedJson = JsonSerializer.Serialize(SlaveEvidence(serialFixed), JsonOptions);

        var summary = new
        {
            name, dataset, sourcePath,
            sourceSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sourcePath))),
            candidateFingerprint = SnapshotFingerprint.Calculate(candidate),
            injectedStation, stations = expectedStations.Length,
            profile = new
            {
                serialMs = sequentialProfile.Milliseconds, parallelMs = parallelProfile.Milliseconds,
                feasibleStations = sequentialProfile.Result.Stations.Values.Count(station => station.Status == MicroSolveStatus.Feasible),
                conflictStations = sequentialProfile.Result.Stations.Values.Count(station => station.Status == MicroSolveStatus.ProvenInfeasible),
                unknownStations = sequentialProfile.Result.UnknownStations,
                conflicts = sequentialProfile.Result.Conflicts.Count,
                sequentialProfile.Result.ViolationSeconds,
                equal = serialProfileJson == parallelProfileJson,
                cacheHits = cached.StationCacheHits
            },
            slave = new
            {
                serialMs = sequentialSlave.Milliseconds, parallelMs = parallelSlave.Milliseconds,
                feasibleStations = sequentialSlave.Result.StationResults.Count(station => station.IsFeasible &&
                    station.AssignmentResult.Status == MicroSolveStatus.Feasible),
                conflictStations = sequentialSlave.Result.StationResults.Count(station => station.Conflicts.Count > 0),
                unknownStations = sequentialSlave.Result.StationResults.Count(station => station.AssignmentResult.Status == MicroSolveStatus.Unknown),
                conflicts = sequentialSlave.Result.Conflicts.Count,
                selectedAlternatives = sequentialSlave.Result.StationResults.Sum(station => station.AssignmentResult.SelectedAlternatives.Count),
                trackOrders = sequentialSlave.Result.StationResults.Where(station => station.AssignmentResult.IsFeasible)
                    .Sum(station => TrackOrders(station.StationName, station.AssignmentResult.SelectedAlternatives).Count),
                equal = serialSlaveJson == parallelSlaveJson,
                fixedEqual = fixedJson == JsonSerializer.Serialize(SlaveEvidence(parallelFixed), JsonOptions)
            },
            checker = new
            {
                serialMs = sequentialChecker.Milliseconds, parallelMs = parallelChecker.Milliseconds,
                equal = serialCheckerJson == parallelCheckerJson
            }
        };

        if (injectedStation is not null)
            MasterSolutionSnapshotStore.Save(Path.Combine(output, name + ".candidate.snapshot.json"), instance.Meta.InstanceName, candidate);
        File.WriteAllText(Path.Combine(output, name + ".profile.json"), parallelProfileJson);
        File.WriteAllText(Path.Combine(output, name + ".station.json"), parallelSlaveJson);
        File.WriteAllText(Path.Combine(output, name + ".checker.json"), parallelCheckerJson);
        File.WriteAllText(Path.Combine(output, name + ".summary.json"), JsonSerializer.Serialize(summary, JsonOptions));
        Console.WriteLine(JsonSerializer.Serialize(summary));
        Require(summary.profile.equal && summary.slave.equal && summary.slave.fixedEqual && summary.checker.equal,
            name + ": station result differed at 1 and 4 workers.");
        Require(sequentialProfile.Result.Complete && summary.profile.unknownStations == 0 && summary.slave.unknownStations == 0 &&
            summary.profile.feasibleStations > 0 && summary.profile.conflictStations > 0 &&
            summary.slave.feasibleStations > 0 && summary.slave.conflictStations > 0 &&
            summary.slave.selectedAlternatives > 0 && summary.slave.trackOrders > 0,
            name + ": gate requires definitive results with both feasible and conflicting stations and real track orders.");
        Require(cached.StationCacheHits == expectedStations.Length &&
            serialProfileJson == JsonSerializer.Serialize(ProfileEvidence(cached), JsonOptions),
            name + ": completed stations did not retain deterministic cache results.");
        Require(sequentialProfile.Result.Stations.Keys.SequenceEqual(expectedStations) &&
            sequentialSlave.Result.StationResults.Select(station => station.StationName).SequenceEqual(expectedStations) &&
            sequentialChecker.Result.StationSummaries.Select(station => station.StationName).SequenceEqual(expectedStations),
            name + ": station results do not cover the complete fixed ordinal station sequence.");

        int? Headway(int leading, int following) =>
            instance.TryGetRouteHeadwayRule(leading, following, out var rule) ? rule!.MinHeadwaySeconds : null;
        IReadOnlyList<TrackOrderWitness> TrackOrders(string station, IReadOnlyList<StationRouteTrackAlternative> choices) =>
            StationRouteTrackAssignmentSolver.CaptureOrders(station, choices, Headway);
        ResourceConflictProfile Profile(int workers, ResourceConflictProfile? previous = null) =>
            ResourceConflictProfiler.Evaluate(instance, candidate, () => double.PositiveInfinity, previous,
                endpointOccupationSeconds: candidate.EndpointOccupationSeconds ?? 0, stationWorkers: workers);
        object ProfileEvidence(ResourceConflictProfile result) => new
        {
            result.Complete, result.UnknownStations, result.Conflicts, result.ViolationSeconds,
            stations = result.Stations.Values.Select(station => new
            {
                station.StationName, station.Status, assignments = station.Assignments.Select(Assignment), station.Conflicts, station.CoreStopIds,
                trackOrders = station.Status == MicroSolveStatus.Feasible ? TrackOrders(station.StationName, station.Assignments) : []
            })
        };
        object SlaveEvidence(StationLevelMicroFeasibilitySlaveResult result) => new
        {
            result.Status, result.Conflicts, result.RouteChoiceDiagnostics,
            stations = result.StationResults.Select(station => new
            {
                station.StationName, station.IsFeasible, station.Conflicts, station.ConflictCore,
                assignmentResult = new
                {
                    station.AssignmentResult.IsFeasible, station.AssignmentResult.Status,
                    station.AssignmentResult.FailureEvidence, station.AssignmentResult.ExploredNodes,
                    station.AssignmentResult.ComponentCount, station.AssignmentResult.InfeasibleCore,
                    selectedAlternatives = station.AssignmentResult.SelectedAlternatives.Select(Assignment)
                },
                trackOrders = station.AssignmentResult.IsFeasible
                    ? TrackOrders(station.StationName, station.AssignmentResult.SelectedAlternatives) : []
            })
        };
    }

    /// <summary>Projects the selected times, stop pattern, track and routes without repeating shared order tables.</summary>
    /// <param name="choice">One selected station assignment.</param>
    /// <returns>The exact assignment values for deterministic comparisons.</returns>
    private static object Assignment(StationRouteTrackAlternative choice) => new
    {
        choice.RequirementId, choice.TrainIndex, choice.IsStop,
        choice.ArrivalSeconds, choice.DepartureSeconds, choice.OccupationStartSeconds, choice.OccupationEndSeconds,
        choice.TrackName, incomingRouteId = choice.IncomingRoute?.RouteId, outgoingRouteId = choice.OutgoingRoute?.RouteId
    };

    /// <summary>Creates a one-thread native value carrier for checking station feasibility independently of Macro.</summary>
    /// <param name="instance">Instance with the original station domains.</param>
    /// <param name="candidate">Exact fixture values fixed in the carrier.</param>
    /// <returns>A disposable optimized fixed-value carrier.</returns>
    private static BasicMilpModel CreateStationFixtureCarrier(TimetablingInstance instance, MasterSolutionSnapshot candidate)
    {
        GRBEnv environment = new(true);
        try
        {
            environment.Set(GRB.IntParam.OutputFlag, 0);
            environment.Set(GRB.IntParam.Threads, 1);
            environment.Start();
            GRBModel native = new(environment);
            try
            {
                var model = new BasicMilpModel(environment, native, instance,
                    Fix(candidate.ArrivalSecondsByStopId), Fix(candidate.DepartureSecondsByStopId),
                    Fix(candidate.StopByStopId.ToDictionary(item => item.Key, item => (double)item.Value)),
                    [], Fix(candidate.SectionPrecedenceByKey.ToDictionary(item => item.Key, item => (double)item.Value)),
                    [], new Dictionary<string, GRBVar>());
                native.Optimize();
                Require(model.HasIncumbentSolution, "Fixed station fixture carrier has no incumbent.");
                return model;
            }
            catch
            {
                native.Dispose();
                throw;
            }

            Dictionary<string, GRBVar> Fix(IReadOnlyDictionary<string, double> values) =>
                values.ToDictionary(item => item.Key, item => native.AddVar(item.Value, item.Value, 0, GRB.CONTINUOUS, ""),
                    StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            environment.Dispose();
            throw;
        }
    }

    /// <summary>Measures one full evaluation with the process-local wall clock.</summary>
    /// <param name="evaluate">Station evaluation under the requested worker budget.</param>
    /// <returns>The result and elapsed time in milliseconds.</returns>
    private static (T Result, double Milliseconds) Measure<T>(Func<T> evaluate)
    {
        var clock = Stopwatch.StartNew();
        T result = evaluate();
        return (result, clock.Elapsed.TotalMilliseconds);
    }

    /// <summary>Fails the gate with case context when a required property is false.</summary>
    /// <param name="condition">Gate condition.</param>
    /// <param name="message">Failure details.</param>
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
