using System.Security.Cryptography;
using System.Text.Json;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C2C3;

/// <summary>Exercises quota-support expansion against synthetic and frozen timetable snapshots.</summary>
internal static class QuotaGates
{
    private static readonly string[] Stations = ["A", "B", "C", "D"];
    private static readonly string[] Sections = ["A-B", "B-C", "C-D"];

    /// <summary>Checks both quota limits, reachable windows and size-matched control selection.</summary>
    internal static void Run()
    {
        var lower = Fixture([new("B", "quota", 1000, 1200, 2, 4)]);
        Check("C3-1 lower", QuotaDependencySupport.Expand(lower.Instance, lower.Anchor, ["T1-B"]), ["T1-B", "T3-B"], true);

        var upper = Fixture([new("B", "quota", 1000, 1200, 0, 2)]);
        Check("C3-2 upper", QuotaDependencySupport.Expand(upper.Instance, upper.Anchor, ["T3-B"]), ["T3-B", "T1-B"], false);

        var exact = Fixture([new("B", "quota", 1000, 1200, 2, 2)]);
        Check("C3-3 exact from loss", QuotaDependencySupport.Expand(exact.Instance, exact.Anchor, ["T1-B"]), ["T1-B", "T3-B"], true);
        Check("C3-3 exact from gain", QuotaDependencySupport.Expand(exact.Instance, exact.Anchor, ["T3-B"]), ["T3-B", "T1-B"], true);

        var crossed = Fixture([new("C", "quota", 1200, 1400, 1, 4)], [new(1, "A", "D", 1, 3, false, false)]);
        string[] seeds = ["T1-B", "T2-C"];
        var guided = QuotaAblation.Expand(crossed.Instance, crossed.Anchor, seeds, 64, 32, null, false);
        var control = QuotaAblation.Expand(crossed.Instance, crossed.Anchor, seeds, 64, 32, null, true);
        Check("C3-4 shared replacement", guided, ["T1-B", "T2-C", "T1-C"], true);
        Gate.Require(guided.SelectedAdditions?.SequenceEqual(["T1-C"]) == true &&
            control.SelectedAdditions?.Count == 1 && guided.FreeStopIds.Count == control.FreeStopIds.Count &&
            guided.FreeTimeStopIds.Count == control.FreeTimeStopIds.Count && TrainCount(guided) == TrainCount(control) &&
            guided.Bounded == control.Bounded && seeds.All(control.FreeTimeStopIds.Contains),
            "C3-4 quota-blind control did not match the guided shape.");
        int TrainCount(QuotaDependencyExpansion result) =>
            result.FreeTimeStopIds.Select(id => crossed.Instance.StopsById[id].TrainIndex).Distinct().Count();

        var violated = Fixture([new("B", "quota", 1000, 1200, 3, 4)]);
        var emptyGuided = QuotaAblation.Expand(violated.Instance, violated.Anchor, [], 64, 32, null, false);
        var emptyControl = QuotaAblation.Expand(violated.Instance, violated.Anchor, [], 64, 32, null, true);
        Gate.Require(emptyControl.FreeStopIds.Count == 1 && emptyGuided.FreeStopIds.Count == 1 &&
            emptyControl.FreeTimeStopIds.Count == emptyGuided.FreeTimeStopIds.Count, "C3-4 control failed on zero initial seeds.");

        Check("C3-1 prefer existing train", QuotaDependencySupport.Expand(lower.Instance, lower.Anchor, ["T1-B", "T5-D"]),
            ["T1-B", "T5-B"], true, ["T1-B", "T5-D", "T5-B"]);

        var fixedOutside = Fixture([new("B", "quota", 1000, 1200, 2, 4)], outside: true);
        Check("C3-1 window rejects pinned outsider", QuotaDependencySupport.Expand(fixedOutside.Instance, fixedOutside.Anchor, ["T1-B", "T3-B"]),
            ["T1-B", "T3-B", "T4-B"], true);

        var crossing = Fixture([new("B", "quota", 1000, 1200, 2, 4)], outside: true, crossing: true);
        Check("C3-1 a fixed stop can enter by time", QuotaDependencySupport.Expand(crossing.Instance, crossing.Anchor, ["T1-B"]),
            ["T1-B"], true, ["T1-B", "T3-B"]);
    }

    /// <summary>Measures the same deterministic tight-quota seeds under each compiled repository version.</summary>
    /// <param name="dataset">The original JZ input directory.</param>
    /// <param name="snapshotPath">The previously verified read-only JZ ALNS snapshot.</param>
    internal static void Measure(string dataset, string snapshotPath)
    {
        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(snapshotPath)));
        Gate.Require(hash == "273843ECBCE5054BF818EFD57DA47C6A3E865E57C80E3593399D79480BF2B279", "Unexpected JZ snapshot identity.");
        var instance = new NormalizedDatasetLoader().Load(dataset);
        var snapshot = MasterSolutionSnapshotStore.Load(snapshotPath, instance.Meta.InstanceName,
            instance.Trains.Select(train => train.TrainIndex).ToHashSet());
        var domains = StructuralStopDomains.Build(instance);
        var seeds = QuotaDependencySupport.Analyze(instance, snapshot)
            .Where(row => row.Count == row.Lower || row.Count == row.Upper)
            .SelectMany(row => row.StopIds.Where(id => domains[id].Lower == 0 && domains[id].Upper == 1 &&
                (row.Count == row.Lower && row.Contributions[id] == 1 || row.Count == row.Upper && row.Contributions[id] == 0))
                .OrderBy(id => instance.StopsById[id].TrainIndex).ThenBy(id => id, StringComparer.Ordinal)
                .Take(4).Select(id => (Row: row.Key, Seed: id)))
            .ToArray();
        Gate.Require(seeds.Length > 0, "No eligible JZ tight quota seed.");
        foreach (var sample in seeds)
        {
            var result = QuotaDependencySupport.Expand(instance, snapshot, [sample.Seed]);
            Console.WriteLine(JsonSerializer.Serialize(new HistorySample(sample.Row, sample.Seed, result.FreeStopIds.Count,
                result.FreeTimeStopIds.Count, result.Bounded, result.NeedsReplacement, hash)));
        }
        Gate.Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(snapshotPath))) == hash, "JZ snapshot changed.");
    }

    private sealed record HistorySample(string Row, string Seed, int FreeStopIds, int FreeTimeStopIds,
        bool Bounded, bool NeedsReplacement, string SnapshotSha256);

    /// <summary>Pairs frozen and revised JZ measurements and asserts that the sampled expansion shrinks.</summary>
    /// <param name="directory">Directory holding JSONL from the two assemblies.</param>
    internal static void CompareHistory(string directory)
    {
        var baseline = Read("jz-baseline.jsonl");
        var revised = Read("jz-step3.jsonl");
        Gate.Require(baseline.Length > 0 && baseline.Length == revised.Length, "JZ history sample sizes differ.");
        var pairs = baseline.Zip(revised).ToArray();
        Gate.Require(pairs.All(pair => pair.First.Row == pair.Second.Row && pair.First.Seed == pair.Second.Seed &&
            pair.First.SnapshotSha256 == pair.Second.SnapshotSha256), "JZ history rows, seeds or snapshot identities differ.");
        Gate.Require(revised.Average(item => item.FreeStopIds) < baseline.Average(item => item.FreeStopIds) &&
            revised.Average(item => item.FreeTimeStopIds) < baseline.Average(item => item.FreeTimeStopIds) &&
            revised.Count(item => item.Bounded) < baseline.Count(item => item.Bounded), "C3-5 JZ sample did not shrink.");
        Console.WriteLine(JsonSerializer.Serialize(new { samples = baseline.Length, baseline = Summary(baseline), current = Summary(revised) }));

        HistorySample[] Read(string file) => File.ReadLines(Path.Combine(directory, file))
            .Select(line => JsonSerializer.Deserialize<HistorySample>(line) ?? throw new InvalidDataException(file)).ToArray();
    }

    /// <summary>Summarizes released visits and cap hits across the sampled expansion calls.</summary>
    private static object Summary(HistorySample[] samples) => new
    {
        averageStops = samples.Average(item => item.FreeStopIds), averageTimes = samples.Average(item => item.FreeTimeStopIds),
        maximumStops = samples.Max(item => item.FreeStopIds), maximumTimes = samples.Max(item => item.FreeTimeStopIds),
        bounded = samples.Count(item => item.Bounded), needsReplacement = samples.Count(item => item.NeedsReplacement)
    };

    /// <summary>Asserts the exact selected sets, cap status and lower-limit exposure of one expansion.</summary>
    private static void Check(string name, QuotaDependencyExpansion result, string[] stopIds, bool needsReplacement,
        string[]? timeIds = null)
    {
        Gate.Require(!result.Bounded && result.NeedsReplacement == needsReplacement &&
            result.FreeStopIds.SetEquals(stopIds) && result.FreeTimeStopIds.SetEquals(timeIds ?? stopIds),
            $"{name}: stops [{string.Join(',', result.FreeStopIds)}], times [{string.Join(',', result.FreeTimeStopIds)}], " +
            $"bounded {result.Bounded}, needsReplacement {result.NeedsReplacement}.");
        Console.WriteLine($"PASS {name}");
    }

    /// <summary>Builds a multi-train fixture with legal stop/pass routes and configurable quota windows.</summary>
    private static (TimetablingInstance Instance, MasterSolutionSnapshot Anchor) Fixture(
        StationStopQuotaRule[] stationRules, TrainSectionStopQuotaRule[]? sectionRules = null, bool outside = false, bool crossing = false)
    {
        var trains = Enumerable.Range(1, 7).Select(train =>
        {
            string number = $"T{train}";
            var stops = Stations.Select((station, index) =>
            {
                int time = 950 + index * 150;
                bool pinnedOutside = outside && train == 3 && station == "B";
                if (pinnedOutside) time = 1500;
                var role = index == 0 ? TrainStopRole.Origin : index == Stations.Length - 1
                    ? TrainStopRole.Destination : TrainStopRole.Intermediate;
                var mode = role != TrainStopRole.Intermediate || pinnedOutside && crossing
                    ? StopRequirement.MustStop : StopRequirement.OptionalStop;
                return new TrainStopRecord($"{number}-{station}", train, number, "quota", index + 1, station,
                    index == 0 ? null : Sections[index - 1], time, time, pinnedOutside && crossing ? 1000 : time,
                    time, pinnedOutside && crossing ? 1000 : time, time, true, 1, mode, 0, 100, "scale", null, 0, 0, 1, 1, role);
            }).ToArray();
            return new TrainRecord(train, number, "quota", stops);
        }).ToArray();
        var visits = trains.SelectMany(train => train.OrderedStops).ToArray();
        List<RouteRecord> routes = [];
        int routeId = 1;
        for (int section = 0; section < Sections.Length; section++)
        {
            routes.Add(new(routeId++, Stations[section], Sections[section], "1", "departure", MovementEvent.Departure));
            routes.Add(new(routeId++, Stations[section + 1], Sections[section], "1", "arrival", MovementEvent.Arrival));
            routes.Add(new(routeId++, Stations[section], Sections[section], "1", "pass-departure", MovementEvent.Passing));
            routes.Add(new(routeId++, Stations[section + 1], Sections[section], "1", "pass-arrival", MovementEvent.Passing));
        }
        var instance = new TimetablingInstance(new("quota-step3", "", "second"),
            new(Sections, Sections.Select((section, index) => (section, index)).ToDictionary(row => row.section, row => row.index)),
            Stations, [], trains, visits, [], [], stationRules, sectionRules ?? [], [], routes, [], [], [], [], []);
        var times = visits.ToDictionary(stop => stop.StopId, stop => (double)stop.RawArrTimeSeconds!.Value);
        var states = visits.ToDictionary(stop => stop.StopId, stop => stop.StopRequirement == StopRequirement.MustStop ||
            stop.StopId is "T1-B" or "T2-B" or "T2-C" ? 1 : 0);
        return (instance, new(0, times, times, states, new Dictionary<string, int>(), new Dictionary<string, int>(),
            trains.Select(train => train.TrainIndex).ToHashSet()));
    }
}
