using System.Security.Cryptography;
using System.Text.Json;
using Gurobi;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C4;

/// <summary>Exercises candidate equivalence and native state cleanup across repeated complete-carrier solves.</summary>
internal static class CarrierGate
{
    /// <summary>Runs eight paired checks per dataset and verifies cleanup after a callback exception.</summary>
    /// <param name="smallDataset">Production Small dataset directory.</param>
    /// <param name="aSmallSnapshot">Accepted Small reference candidate.</param>
    /// <param name="secondSmallSnapshot">A different historical Small candidate.</param>
    /// <param name="thirdSmallSnapshot">A third verified Small stopping pattern.</param>
    /// <param name="jzDataset">Production JZ dataset directory matching the historical snapshot.</param>
    /// <param name="jzSnapshot">Historical reference JZ candidate to check under the current macro model.</param>
    /// <param name="secondJzSnapshot">Historical JZ candidate with different stop and section order decisions.</param>
    /// <param name="output">Directory for logs and the JSON Lines result.</param>
    internal static void Run(string smallDataset, string aSmallSnapshot, string secondSmallSnapshot,
        string thirdSmallSnapshot, string jzDataset, string jzSnapshot, string secondJzSnapshot, string output)
    {
        Directory.CreateDirectory(output);
        using StreamWriter evidence = new(Path.Combine(output, "carrier-evidence.jsonl")) { AutoFlush = true };
        RunDataset("small", smallDataset, aSmallSnapshot, secondSmallSnapshot, thirdSmallSnapshot, output, evidence);
        RunDataset("jz", jzDataset, jzSnapshot, secondJzSnapshot, null, output, evidence);
    }

    /// <summary>Compares saved and deliberately changed candidates on one reused and eight fresh carriers.</summary>
    /// <param name="label">Dataset label used in evidence and native logs.</param>
    /// <param name="dataset">Normalized dataset directory.</param>
    /// <param name="firstPath">First historical candidate source.</param>
    /// <param name="secondPath">Second historical candidate source.</param>
    /// <param name="thirdPath">Optional independent stopping pattern for the station-edge expansion check.</param>
    /// <param name="output">Directory for native logs.</param>
    /// <param name="evidence">Open JSON Lines evidence writer.</param>
    private static void RunDataset(string label, string dataset, string firstPath, string secondPath,
        string? thirdPath, string output, StreamWriter evidence)
    {
        TimetablingInstance instance = new NormalizedDatasetLoader().Load(dataset);
        HashSet<int> trainIndices = instance.Trains.Select(train => train.TrainIndex).ToHashSet();
        MasterSolutionSnapshot first = MasterSolutionSnapshotStore.Load(firstPath, instance.Meta.InstanceName, trainIndices);
        MasterSolutionSnapshot second = MasterSolutionSnapshotStore.Load(secondPath, instance.Meta.InstanceName, trainIndices);
        MasterSolutionSnapshot third = thirdPath is null ? second :
            MasterSolutionSnapshotStore.Load(thirdPath, instance.Meta.InstanceName, trainIndices);
        int changedStops = first.StopByStopId.Count(pair => second.StopByStopId[pair.Key] != pair.Value);
        int changedSectionOrders = first.SectionPrecedenceByKey.Count(pair => second.SectionPrecedenceByKey[pair.Key] != pair.Value);
        Gate.Require(changedStops > 0 && changedSectionOrders > 0, $"{label}: alternate fixture must change stops and section orders.");
        Gate.Require(thirdPath is null || first.StopByStopId.Any(pair => third.StopByStopId[pair.Key] != pair.Value) &&
            second.StopByStopId.Any(pair => third.StopByStopId[pair.Key] != pair.Value), $"{label}: third mode must be distinct.");

        var alteredSupplements = new Dictionary<string, double>(
            first.RunningTimeSupplementSecondsByKey ?? throw new InvalidDataException("Missing run supplements."),
            StringComparer.OrdinalIgnoreCase);
        alteredSupplements[alteredSupplements.Keys.First()] += 2;
        var destination = instance.Trains[0].OrderedStops[^1];
        double beyondBound = Math.Max(destination.LatestArrSeconds, destination.LatestDepSeconds) + 2d;
        var badArrivals = new Dictionary<string, double>(first.ArrivalSecondsByStopId, StringComparer.OrdinalIgnoreCase) { [destination.StopId] = beyondBound };
        var badDepartures = new Dictionary<string, double>(first.DepartureSecondsByStopId, StringComparer.OrdinalIgnoreCase) { [destination.StopId] = beyondBound };
        string originId = instance.Trains[0].OrderedStops[0].StopId;
        Gate.Require(third.StopByStopId[originId] == 1, $"{label}: expected a stopped origin");
        var alteredStops = new Dictionary<string, int>(third.StopByStopId, StringComparer.OrdinalIgnoreCase) { [originId] = 0 };
        MasterSolutionSnapshot changedEdges = ChangeStationEdges(instance, third);

        (string Name, MasterSolutionSnapshot Candidate, string Status)[] checks =
        [
            ("saved-a", first, "CompleteMacroFeasible"),
            ("invalid-runtime", first with { RunningTimeSupplementSecondsByKey = alteredSupplements }, "UnknownCompleteCandidateRejected"),
            ("saved-c", second, "CompleteMacroFeasible"),
            ("invalid-destination", first with { ArrivalSecondsByStopId = badArrivals, DepartureSecondsByStopId = badDepartures }, "UnknownCompleteCandidateRejected"),
            ("return-a", first, "CompleteMacroFeasible"),
            ("saved-e-different-station-edges", changedEdges, "CompleteMacroFeasible"),
            ("invalid-origin", changedEdges with { StopByStopId = alteredStops }, "UnknownCompleteCandidateRejected"),
            ("return-c-restore-station-edges", second, "CompleteMacroFeasible")
        ];

        ServiceWindowPolicy policy = ServiceWindowPolicy.Create(instance, new(Enabled: true));
        using PersistentMacroCandidateVerifier persistent = new(instance, policy);
        BasicMilpModel? reusedCarrier = null;
        NativeState? originalState = null;
        HashSet<string>? previousStationKeys = null;
        int expectedBuilds = 0;
        int reuses = 0;
        evidence.WriteLine(JsonSerializer.Serialize(new
        {
            dataset = label, instance = instance.Meta.InstanceName, datasetPath = dataset, trains = trainIndices.Count,
            firstPath, firstSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(firstPath))),
            secondPath, secondSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(secondPath))),
            thirdPath, thirdSha256 = thirdPath is null ? null : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(thirdPath))),
            changedStops, changedSectionOrders,
            servicePolicy = policy.Identity
        }));
        foreach ((string name, MasterSolutionSnapshot candidate, string expectedStatus) in checks)
        {
            string test = $"{label}-{name}";
            var stationKeys = new HashSet<string>(candidate.StationEventPrecedenceByKey.Keys, StringComparer.Ordinal);
            bool requiresBuild = previousStationKeys is null || !previousStationKeys.SetEquals(stationKeys);
            if (requiresBuild) expectedBuilds++;
            else reuses++;
            previousStationKeys = stationKeys;
            BasicMilpModel? previousCarrier = reusedCarrier;
            NativeState? freshState = null;
            NativeState? reusedState = null;
            FullMacroCandidateVerification fresh = FullMacroCandidateVerifier.Verify(instance, candidate, policy,
                () => 90, 90, Path.Combine(output, $"{test}-fresh.log"),
                (carrier, _) => freshState = NativeState.Read(carrier.Model));
            FullMacroCandidateVerification reused = persistent.VerifyMacroOnly(candidate,
                () => 90, 90, Path.Combine(output, $"{test}-reused.log"),
                (carrier, _) =>
                {
                    reusedCarrier = carrier;
                    reusedState = NativeState.Read(carrier.Model);
                });

            Gate.Require(fresh.Status == expectedStatus && reused.Status == expectedStatus,
                $"{test}: expected {expectedStatus}; fresh={fresh.Status}, reused={reused.Status}");
            Gate.Require(fresh.NativeStatus == reused.NativeStatus && fresh.NativeStatus is not null,
                $"{test}: native solve statuses differ");
            Gate.Require(fresh.Variables == reused.Variables && fresh.Rows == reused.Rows &&
                fresh.CompleteRelations == reused.CompleteRelations && fresh.SourceFingerprint == reused.SourceFingerprint,
                $"{test}: paired native model dimensions or input fingerprints differ");
            Gate.Require(persistent.BuildCount == expectedBuilds && persistent.RebuildCount == expectedBuilds - 1,
                $"{test}: wrong station-edge rebuild count");
            Gate.Require(reusedCarrier is not null && (freshState is not null) == (reusedState is not null),
                $"{test}: callback did not match fresh validation");

            double? objectiveDifference = null;
            if (freshState is not null && reusedState is not null)
            {
                Gate.Require(fresh.Validation is { IsFeasible: true, Violations.Count: 0 } &&
                    reused.Validation is { IsFeasible: true, Violations.Count: 0 }, $"{test}: validator not clean");
                Gate.Require(freshState.Status == fresh.NativeStatus && reusedState.Status == reused.NativeStatus,
                    $"{test}: callback did not observe the reported native solution status");
                Gate.Require(freshState.Lower.SequenceEqual(reusedState.Lower) && freshState.Upper.SequenceEqual(reusedState.Upper),
                    $"{test}: bounds changed during candidate optimization");
                Gate.Require(ReferenceEquals(reusedCarrier, previousCarrier) != requiresBuild, $"{test}: wrong carrier identity");
                Gate.Require(reusedCarrier!.StationEventPrecedenceVars.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(stationKeys), $"{test}: borrowed carrier has the wrong station-edge set");
                ServiceObjectiveVector actual = reused.Snapshot?.ServiceObjective ??
                    throw new InvalidOperationException($"{test}: missing reused objective");
                ServiceObjectiveVector expected = fresh.Snapshot?.ServiceObjective ??
                    throw new InvalidOperationException($"{test}: missing fresh objective");
                objectiveDifference = new[]
                {
                    Math.Abs(freshState.Objective - reusedState.Objective),
                    Math.Abs(expected.ServicePenalty - actual.ServicePenalty),
                    Math.Abs(expected.GlobalSpanSeconds - actual.GlobalSpanSeconds),
                    Math.Abs(expected.RunningTimeSupplementSeconds - actual.RunningTimeSupplementSeconds)
                }.Max();
                Gate.Require(expected.PolicyIdentity == actual.PolicyIdentity && objectiveDifference <= 1e-6,
                    $"{test}: objective difference {objectiveDifference}");
            }
            else
            {
                Gate.Require(fresh.NativeStatus == GRB.Status.INFEASIBLE && fresh.Validation is null &&
                    reused.Validation is null && fresh.Snapshot is null && reused.Snapshot is null,
                    $"{test}: rejected candidate returned a validation or snapshot");
            }

            GRBModel native = reusedCarrier!.Model;
            originalState = freshState ?? originalState ?? throw new InvalidOperationException($"{test}: missing fresh baseline");
            originalState.AssertClean(native, test);
            evidence.WriteLine(JsonSerializer.Serialize(new
            {
                test, candidate = fresh.SourceFingerprint, fresh.Status,
                fresh.NativeStatus,
                objectiveDifference, freshSeconds = fresh.Seconds, reusedSeconds = reused.Seconds,
                fresh.CompleteRelations, temporaryRows = fresh.Rows - native.NumConstrs,
                baseRows = native.NumConstrs, variables = native.NumVars, native.NumStart, native.SolCount,
                stationEdges = stationKeys.Count, persistent.BuildCount, persistent.RebuildCount, persistent.BuildSeconds
            }));
        }

        Gate.Require(reuses >= 1 && persistent.RebuildCount >= 2, $"{label}: gate did not exercise reuse and both edge changes");
        NativeState clean = NativeState.ReadBaseline(reusedCarrier!.Model);
        InvalidOperationException callbackError = new("carrier callback fault");
        try
        {
            persistent.VerifyMacroOnly(first, () => 90, 90, Path.Combine(output, $"{label}-callback-fault.log"),
                (_, _) => throw callbackError);
            throw new InvalidOperationException($"{label}: callback exception disappeared");
        }
        catch (InvalidOperationException caught) when (ReferenceEquals(caught, callbackError))
        {
            clean.AssertClean(reusedCarrier.Model, $"{label}-callback-fault");
        }
        var incompleteStops = new Dictionary<string, int>(first.StopByStopId, StringComparer.OrdinalIgnoreCase);
        incompleteStops.Remove(originId);
        try
        {
            persistent.VerifyMacroOnly(first with { StopByStopId = incompleteStops }, () => 90, 90,
                Path.Combine(output, $"{label}-incomplete-candidate.log"));
            throw new InvalidOperationException($"{label}: incomplete stop dictionary was accepted");
        }
        catch (InvalidDataException caught) when (caught.Message == "Incomplete candidate stop keys.")
        {
            clean.AssertClean(reusedCarrier.Model, $"{label}-incomplete-candidate");
        }
        evidence.WriteLine(JsonSerializer.Serialize(new
        {
            dataset = label, pairedCases = checks.Length, reuses, persistent.BuildCount, persistent.RebuildCount,
            persistent.BuildSeconds, callbackExceptionCleanup = true, partialFixExceptionCleanup = true
        }));
    }

    /// <summary>Changes the saved station-edge set without changing the candidate timetable.</summary>
    /// <param name="instance">Dataset with the physical station visits.</param>
    /// <param name="first">Known macro candidate from which to derive the variant.</param>
    /// <returns>A candidate with one station witness removed or added.</returns>
    private static MasterSolutionSnapshot ChangeStationEdges(TimetablingInstance instance, MasterSolutionSnapshot first)
    {
        var stationOrders = new Dictionary<string, int>(first.StationEventPrecedenceByKey, StringComparer.OrdinalIgnoreCase);
        if (stationOrders.Count > 0)
        {
            stationOrders.Remove(stationOrders.Keys.First());
        }
        else
        {
            var pair = instance.TrainStops.Where(stop => stop.StopRole == TrainStopRole.Origin)
                .GroupBy(stop => stop.StationName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() >= 2)
                .Select(group => group.OrderBy(stop => first.DepartureSecondsByStopId[stop.StopId]).ToArray())
                .MaxBy(stops => first.DepartureSecondsByStopId[stops[^1].StopId] - first.DepartureSecondsByStopId[stops[0].StopId])
                ?? throw new InvalidOperationException("The dataset needs two origin departures at a common station.");
            TrainStopRecord leading = pair[0], following = pair[^1];
            StationEventConflictCandidate edge = new(leading.StationName, leading.TrainIndex, following.TrainIndex,
                leading.StationOrder, following.StationOrder, StationEventSide.Outgoing, StationEventSide.Outgoing);
            stationOrders.Add(BasicMilpModelBuilder.BuildStationEventPrecedenceKey(edge), 0);
        }
        return first with { StationEventPrecedenceByKey = stationOrders };
    }

    /// <summary>Stores the fresh carrier's native state to check that the reused model returns to the same base.</summary>
    private sealed record NativeState(string[] BaseRows, string[] Variables, double[] Lower, double[] Upper,
        double Objective, int Status)
    {
        /// <summary>Captures original row names and bounds while the paired fresh carrier has a solution.</summary>
        /// <param name="model">Solved native model with candidate equality rows present.</param>
        /// <returns>Base structure plus native objective and solution status.</returns>
        internal static NativeState Read(GRBModel model) =>
            ReadBaseline(model) with { Objective = model.ObjVal, Status = model.Status };

        /// <summary>Reads base row names and bounds without requiring a native solution.</summary>
        /// <param name="model">Native model whose base structure is being checked.</param>
        /// <returns>Base structure and the current native status.</returns>
        internal static NativeState ReadBaseline(GRBModel model)
        {
            GRBVar[] variables = model.GetVars();
            string[] baseRows = model.GetConstrs().Select(row => row.ConstrName)
                .Where(name => !name.StartsWith("complete_candidate::", StringComparison.Ordinal)).ToArray();
            return new(baseRows, model.Get(GRB.StringAttr.VarName, variables),
                model.Get(GRB.DoubleAttr.LB, variables), model.Get(GRB.DoubleAttr.UB, variables), 0, model.Status);
        }

        /// <summary>Asserts original row and variable identity, unchanged bounds, and no starts or solution.</summary>
        /// <param name="model">Reused native model after verification has returned.</param>
        /// <param name="test">Label identifying the paired case.</param>
        internal void AssertClean(GRBModel model, string test)
        {
            NativeState actual = ReadBaseline(model);
            Gate.Require(model.NumConstrs == BaseRows.Length && actual.BaseRows.SequenceEqual(BaseRows),
                $"{test}: temporary constraints or changed base rows");
            Gate.Require(model.NumVars == Variables.Length && actual.Variables.SequenceEqual(Variables),
                $"{test}: changed variables");
            Gate.Require(actual.Lower.SequenceEqual(Lower) && actual.Upper.SequenceEqual(Upper), $"{test}: changed variable bounds");
            Gate.Require(model.NumStart == 0 && model.Get(GRB.DoubleAttr.Start, model.GetVars()).All(value => value == GRB.UNDEFINED),
                $"{test}: residual MIP start");
            Gate.Require(model.SolCount == 0 && model.Status == GRB.Status.LOADED, $"{test}: residual solution");
        }
    }
}