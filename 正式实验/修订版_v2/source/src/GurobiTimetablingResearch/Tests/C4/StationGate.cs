using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C4;

/// <summary>Checks station cache invalidation and independent saved-witness results against the historical JZ input.</summary>
internal static class StationGate
{
    private const string HistoricalSnapshotHash = "273843ECBCE5054BF818EFD57DA47C6A3E865E57C80E3593399D79480BF2B279";

    /// <summary>Compares cached and fresh station profiles and reruns the independent verifier on unchanged historical bytes.</summary>
    /// <param name="jzDataset">Normalized historical JZ input directory.</param>
    /// <param name="jzSnapshot">The historical v5 joint snapshot with three C1 route-headway findings.</param>
    /// <param name="knownC1ReportOutputDir">Step 4A directory for the independent reports and adjusted candidate.</param>
    /// <exception cref="InvalidOperationException">A profile, invalidation, or independent result differs from its expected contract.</exception>
    internal static void Run(string jzDataset, string jzSnapshot, string knownC1ReportOutputDir)
    {
        var instance = new NormalizedDatasetLoader().Load(jzDataset);
        var snapshot = MasterSolutionSnapshotStore.Load(jzSnapshot, instance.Meta.InstanceName,
            instance.Trains.Select(train => train.TrainIndex).ToHashSet());
        Directory.CreateDirectory(knownC1ReportOutputDir);

        JsonElement historical = VerifyIndependently(jzDataset, jzSnapshot);
        var knownFindings = historical.GetProperty("findings").EnumerateArray().ToArray();
        Gate.Require(historical.GetProperty("snapshotSha256").GetString() == HistoricalSnapshotHash &&
            historical.GetProperty("conclusion").GetString() == "VALIDATED_VIOLATIONS" &&
            knownFindings.Length == 3 && knownFindings.All(finding =>
                finding.GetProperty("ruleId").GetString() == "STATION_EXACT_ROUTE_HEADWAY" &&
                finding.GetProperty("violationAmount").GetDouble() == 420),
            "The original JZ witness did not reproduce its three C1 route-headway findings.");
        File.WriteAllText(Path.Combine(knownC1ReportOutputDir, "historical_jz_independent.json"), historical.GetRawText());

        var preferred = snapshot.VerifiedMicroAssignments!.Select(choice => new LocalMicroRepairSelectedAlternative(
            choice.StationName, choice.RequirementId, choice.TrainIndex, choice.TrackName, choice.IncomingRouteId,
            choice.OutgoingRouteId, choice.IsStop)).ToArray();
        ResourceConflictProfile baseline = Evaluate(snapshot, preferred);
        Gate.Require(baseline.Complete && baseline.UnknownStations == 0 && baseline.Stations.Count == 12,
            "Historical JZ station profiling did not complete definitively.");
        RequireEquivalent(baseline, Evaluate(snapshot, preferred.Reverse().ToArray(), baseline), []);

        var train = instance.Trains.Single(item => item.TrainIndex == 13);
        TrainStopRecord first = train.OrderedStops.Single(stop => stop.StationOrder == 3);
        TrainStopRecord second = train.OrderedStops.Single(stop => stop.StationOrder == 4);
        const int seconds = -1;
        var adjusted = AdjustWithinRun(snapshot, first.StopId, second.StopId, seconds);
        string adjustedPath = Path.Combine(knownC1ReportOutputDir, "adjusted_jz.snapshot.json");
        MasterSolutionSnapshotStore.Save(adjustedPath, instance.Meta.InstanceName, adjusted);
        JsonElement adjustedReport = VerifyIndependently(jzDataset, adjustedPath);
        Gate.Require(adjustedReport.GetProperty("findings").EnumerateArray().Select(item => item.GetRawText())
            .SequenceEqual(knownFindings.Select(item => item.GetRawText())),
            "The JZ clock change altered the independently verified findings.");
        File.WriteAllText(Path.Combine(knownC1ReportOutputDir, "adjusted_jz_independent.json"), adjustedReport.GetRawText());
        string[] clockStations = [first.StationName, second.StationName];
        var adjustedCached = Evaluate(adjusted, preferred, baseline);
        RequireEquivalent(Evaluate(adjusted, preferred), adjustedCached, clockStations, baseline);
        Gate.Require(adjustedCached.Conflicts.SequenceEqual(baseline.Conflicts), "The JZ clock change added or changed a station-profile conflict.");

        var sharedSection = instance.SectionByName["站2778-站480"];
        string sectionKey = BasicMilpModelBuilder.BuildSectionPrecedenceKey(sharedSection.SectionName, 10, 58);
        string[] sectionStations = [sharedSection.FromStation, sharedSection.ToStation];
        Gate.Require(snapshot.SectionPrecedenceByKey.ContainsKey(sectionKey) &&
            baseline.Stations.Values.Where(station => station.Assignments.Any(choice => choice.SectionOrders!.ContainsKey(sectionKey)))
                .Select(station => station.StationName).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(sectionStations),
            "An actual same-side shared section key is missing from either endpoint's station assignment.");
        var removedOrders = new Dictionary<string, int>(snapshot.SectionPrecedenceByKey, StringComparer.OrdinalIgnoreCase);
        Gate.Require(removedOrders.Remove(sectionKey), "Cannot remove an absent JZ section key.");
        var removed = snapshot with { SectionPrecedenceByKey = removedOrders };
        var removedCached = Evaluate(removed, preferred, baseline);
        RequireEquivalent(Evaluate(removed, preferred), removedCached, sectionStations, baseline);
        RequireEquivalent(baseline, Evaluate(snapshot, preferred, removedCached), sectionStations, removedCached);
        Gate.Require(removedCached.Stations.Values.SelectMany(station => station.Assignments).All(choice =>
            !choice.SectionOrders!.ContainsKey(sectionKey)) && baseline.Stations.Values.All(station =>
            station.Assignments.All(choice => choice.SectionOrders!.Count < snapshot.SectionPrecedenceByKey.Count)),
            "Station assignments still contain a removed y key or the complete snapshot y dictionary.");

        var flippedOrders = new Dictionary<string, int>(snapshot.SectionPrecedenceByKey, StringComparer.OrdinalIgnoreCase)
        {
            [sectionKey] = 1 - snapshot.SectionPrecedenceByKey[sectionKey]
        };
        var flipped = snapshot with { SectionPrecedenceByKey = flippedOrders };
        RequireEquivalent(Evaluate(flipped, preferred), Evaluate(flipped, preferred, baseline), sectionStations, baseline);

        var trackStation = baseline.Stations.Values.First(station => station.Status == MicroSolveStatus.Feasible &&
            station.Assignments.GroupBy(choice => choice.TrackName, StringComparer.OrdinalIgnoreCase).Any(track => track.Count() >= 2));
        var trackVisits = trackStation.Assignments.GroupBy(choice => choice.TrackName, StringComparer.OrdinalIgnoreCase)
            .First(track => track.Count() >= 2).OrderBy(choice => choice.OccupationStartSeconds)
            .ThenBy(choice => choice.OccupationEndSeconds).Take(2).ToArray();
        var witness = new TrackOrderWitness(trackStation.StationName, trackVisits[0].TrackName,
            trackVisits[0].RequirementId, trackVisits[1].RequirementId);
        var ordered = snapshot with { TrackOrders = (snapshot.TrackOrders ?? []).Append(witness).ToArray() };
        RequireEquivalent(Evaluate(ordered, preferred), Evaluate(ordered, preferred, baseline), [trackStation.StationName], baseline);

        var changedPreferred = preferred.Skip(1).ToArray();
        RequireEquivalent(Evaluate(snapshot, changedPreferred), Evaluate(snapshot, changedPreferred, baseline),
            [preferred[0].StationName], baseline);

        var priorStations = new Dictionary<string, ResourceStationProfile>(baseline.Stations, StringComparer.OrdinalIgnoreCase)
        {
            [trackStation.StationName] = trackStation with { Status = MicroSolveStatus.Unknown }
        };
        var unknownPrior = baseline with { Stations = priorStations };
        RequireEquivalent(baseline, Evaluate(snapshot, preferred, unknownPrior), [trackStation.StationName], unknownPrior);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            gate = "station cache",
            stationCount = baseline.Stations.Count,
            clockChange = new { train = first.TrainIndex, departureStop = first.StopId, arrivalStop = second.StopId, seconds, clockStations },
            clockCacheHits = adjustedCached.StationCacheHits,
            clockCacheMisses = adjustedCached.StationCacheMisses,
            profileConflictCount = adjustedCached.Conflicts.Count,
            historicalFixedRouteViolations = knownFindings.Length,
            sectionKey, sectionStations,
            globalSectionKeyCount = snapshot.SectionPrecedenceByKey.Count,
            localSectionKeyCounts = baseline.Stations.Values.ToDictionary(station => station.StationName,
                station => station.Assignments.FirstOrDefault()?.SectionOrders?.Count ?? 0),
            changedTrackStation = trackStation.StationName,
            changedPreferredStation = preferred[0].StationName
        }));

        ResourceConflictProfile Evaluate(MasterSolutionSnapshot candidate, IReadOnlyList<LocalMicroRepairSelectedAlternative> choices,
            ResourceConflictProfile? previous = null) => ResourceConflictProfiler.Evaluate(instance, candidate, () => 30, previous, choices);
    }

    /// <summary>Checks the exact per-station outputs and the identities of reused station objects.</summary>
    /// <param name="fresh">Expected complete profile from an independent evaluation.</param>
    /// <param name="cached">Profile from the station cache path.</param>
    /// <param name="missedStations">Stations whose dependencies differ.</param>
    /// <param name="prior">The profile supplied for reuse, or the fresh profile when it is also the prior.</param>
    private static void RequireEquivalent(ResourceConflictProfile fresh, ResourceConflictProfile cached,
        IReadOnlyList<string> missedStations, ResourceConflictProfile? prior = null)
    {
        prior ??= fresh;
        var misses = cached.Stations.Keys.Where(station => !ReferenceEquals(cached.Stations[station], prior.Stations[station])).ToArray();
        Gate.Require(misses.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(missedStations),
            $"Unexpected station cache misses: {string.Join(", ", misses)}; expected {string.Join(", ", missedStations)}.");
        Gate.Require(cached.StationCacheMisses == misses.Length &&
            cached.StationCacheHits == cached.Stations.Count - misses.Length, "Reported counts disagree with the station objects reused.");
        Gate.Require(fresh.Complete && cached.Complete && fresh.UnknownStations == 0 && cached.UnknownStations == 0 &&
            fresh.ViolationSeconds == cached.ViolationSeconds && fresh.Conflicts.SequenceEqual(cached.Conflicts) &&
            fresh.Stations.Keys.SequenceEqual(cached.Stations.Keys) && fresh.Stations.All(pair =>
                pair.Value.Status == cached.Stations[pair.Key].Status &&
                pair.Value.Conflicts.SequenceEqual(cached.Stations[pair.Key].Conflicts)),
            "Fresh and cached station statuses or conflict lists differ.");
    }

    /// <summary>Moves both ends of one train's section trip and binds its saved station witnesses to the updated clocks.</summary>
    /// <param name="snapshot">Original clocks and fixed station choices.</param>
    /// <param name="departureStopId">Visit preceding the shared section.</param>
    /// <param name="arrivalStopId">Visit following the shared section.</param>
    /// <param name="seconds">Signed shift applied equally to the departure and arrival, in seconds.</param>
    /// <returns>A candidate whose section runtime and discrete decisions are preserved.</returns>
    private static MasterSolutionSnapshot AdjustWithinRun(MasterSolutionSnapshot snapshot,
        string departureStopId, string arrivalStopId, int seconds)
    {
        var arrivals = new Dictionary<string, double>(snapshot.ArrivalSecondsByStopId, StringComparer.OrdinalIgnoreCase)
        {
            [arrivalStopId] = snapshot.ArrivalSecondsByStopId[arrivalStopId] + seconds
        };
        var departures = new Dictionary<string, double>(snapshot.DepartureSecondsByStopId, StringComparer.OrdinalIgnoreCase)
        {
            [departureStopId] = snapshot.DepartureSecondsByStopId[departureStopId] + seconds
        };
        var adjusted = snapshot with { ArrivalSecondsByStopId = arrivals, DepartureSecondsByStopId = departures };
        string fingerprint = SnapshotFingerprint.Calculate(adjusted);
        return adjusted with
        {
            VerifiedMicroAssignments = snapshot.VerifiedMicroAssignments!.Select(choice => choice with
            {
                CandidateSnapshotFingerprint = fingerprint,
                ArrivalSeconds = arrivals[choice.RequirementId],
                DepartureSeconds = departures[choice.RequirementId]
            }).ToArray()
        };
    }
    /// <summary>Runs the independent saved-witness CLI and checks the candidate identity against the exact file bytes.</summary>
    /// <param name="dataset">Normalized input directory.</param>
    /// <param name="snapshot">The standalone saved joint snapshot passed to the independent CLI.</param>
    /// <returns>The independent JSON report for the identified candidate.</returns>
    private static JsonElement VerifyIndependently(string dataset, string snapshot)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "GurobiTimetablingResearch.ReadOnlyValidation.dll"));
        start.ArgumentList.Add("--verify-saved-joint");
        start.ArgumentList.Add("--dataset=" + Path.GetFullPath(dataset));
        start.ArgumentList.Add("--snapshot=" + Path.GetFullPath(snapshot));
        using var process = Process.Start(start) ?? throw new IOException("The independent JZ validator did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The independent JZ validator exceeded 30 seconds.");
        }
        string error = stderr.GetAwaiter().GetResult();
        Gate.Require(process.ExitCode is 0 or 2, $"The independent JZ validator exited {process.ExitCode}: {error}");
        using var report = JsonDocument.Parse(stdout.GetAwaiter().GetResult());
        var root = report.RootElement;
        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(snapshot)));
        Gate.Require(root.GetProperty("snapshotSha256").GetString() == hash && root.GetProperty("identity").GetBoolean() &&
            root.GetProperty("complete").GetBoolean(), "The independent JZ validator did not establish snapshot identity or evidence completeness.");
        return root.Clone();
    }
}
