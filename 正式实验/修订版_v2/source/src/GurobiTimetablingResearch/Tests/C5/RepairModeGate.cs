using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.Optimization;

namespace C5;

/// <summary>Checks the archived Table 6 repair policies using one fixed timetable.</summary>
internal static class RepairModeGate
{
    /// <summary>Verify the neutral scopes, shallow traversal and incompatible treatment settings.</summary>
    internal static void Run()
    {
        (TimetablingInstance instance, MasterSolutionSnapshot anchor) = CreateFixture();
        var failedStation = new ResourceStationProfile("B", "fixture", MicroSolveStatus.ProvenInfeasible, [], [], ["T1-B"]);
        var profile = new ResourceConflictProfile(new Dictionary<string, ResourceStationProfile> { ["B"] = failedStation },
            [new("B", "T1-B", "T2-B", 30)], 30, 0, true);
        var moved = profile with { Conflicts = [new("B", "T2-B", "T3-B", 30)] };
        IReadOnlyList<ResourceTightLink> links = ResourceProximityNeighborhood.BuildLinks(instance, anchor, () => 60);
        var neutral = new ResourceAlnsNeighborhood(instance, neutralFeasibility: true) { BlockingLinks = links };
        var full = new ResourceAlnsNeighborhood(instance) { BlockingLinks = links };
        const int round = 2;
        var joint = new ResourceAlnsAction(ResourceAlnsOperator.Joint, 1);

        Gate.Require(ResourceProximityNeighborhood.SelectSeeds(instance, anchor, round)
                .SequenceEqual(["T1-B", "T2-B", "T3-B"]), "The archived station/time rotation changed.");
        var first = Scopes(neutral, anchor, profile, round, quality: false);
        var afterMove = Scopes(neutral, anchor, moved, round, quality: false);
        Gate.Require(first.SequenceEqual(afterMove), "Moving conflicts changed neutral feasibility actions or their scopes.");
        Gate.Require(!full.Build(anchor, profile, joint, round).SeedStopIds.SetEquals(full.Build(anchor, moved, joint, round).SeedStopIds),
            "The full feasibility locator did not follow the moved conflict.");
        Gate.Require(Scopes(neutral, anchor, profile, round, quality: true)
                .SequenceEqual(Scopes(full, anchor, profile, round, quality: true)),
            "Neutral changed quality actions after joint acceptance.");

        var core = new ResourceNeighborhood(new HashSet<string> { "T1-A" }, new HashSet<string> { "T1-A" },
            new HashSet<string>(), 0, 600);
        ResourceTightLink[] chain = [new("T1-A", "T1-B"), new("T1-B", "T1-C")];
        var fullTimes = ResourceTightSupport.Expand(instance, core, chain, 1).FreeTimeStopIds;
        var shallowTimes = ResourceTightSupport.Expand(instance, core, chain, 1, shallow: true).FreeTimeStopIds;
        Gate.Require(fullTimes.SetEquals(["T1-A", "T1-B", "T1-C"]) && shallowTimes.SetEquals(["T1-A", "T1-B"]),
            "The shallow tier-one blocking action did not stop after a single hop.");
        Gate.Require(Enumerable.Range(1, 3).Select(scale => ResourceTightSupport.MaximumHops(scale, false)).SequenceEqual([2, 4, 8]) &&
            Enumerable.Range(1, 3).Select(scale => ResourceTightSupport.MaximumHops(scale, true)).SequenceEqual([1, 2, 4]),
            "The full or shallow hop limits differ from the archived caps.");

        Gate.Require(!ResourceLnsRunner.ShouldStrictlyVerify(moved), "A resource-conflicted profile reached strict acceptance.");
        Gate.Require(ResourceLnsRunner.ShouldStrictlyVerify(moved with {
            Stations = new Dictionary<string, ResourceStationProfile> { ["B"] = failedStation with { Status = MicroSolveStatus.Feasible } },
            Conflicts = [], ViolationSeconds = 0
        }), "Repair mode altered the strict verification gate.");

        foreach (string mode in new[] { "shallow", "neutral" })
        {
            ResourceLnsRunner.ValidateAblations(true, false, false, false, false, mode);
            Reject(() => ResourceLnsRunner.ValidateAblations(false, false, false, false, false, mode));
            Reject(() => ResourceLnsRunner.ValidateAblations(true, true, false, false, false, mode));
            Reject(() => ResourceLnsRunner.ValidateAblations(true, false, true, false, false, mode));
            Reject(() => ResourceLnsRunner.ValidateAblations(true, false, false, true, false, mode));
            Reject(() => ResourceLnsRunner.ValidateAblations(true, false, false, false, true, mode));
        }
        Reject(() => ResourceLnsRunner.ValidateAblations(true, false, false, false, false, "unknown"));
        ResourceLnsRunner.ValidateAblations(true, false, true, false, false, "full");
        Console.WriteLine("PASS Table 6: neutral feasibility scopes, shared quality actions, shallow hop limits and comparison validation.");
    }

    /// <summary>Capture the ordered action scopes produced for a fixed repair input.</summary>
    /// <param name="neighborhood">The configured adaptive neighborhood policy.</param>
    /// <param name="anchor">Fixed timetable for both conflict profiles.</param>
    /// <param name="profile">Diagnostic station conflict profile.</param>
    /// <param name="round">One-based search round.</param>
    /// <param name="quality">Whether to choose actions after strict joint acceptance.</param>
    /// <returns>Each action and the signature of its release scope.</returns>
    private static (ResourceAlnsAction Action, string Scope)[] Scopes(ResourceAlnsNeighborhood neighborhood,
        MasterSolutionSnapshot anchor, ResourceConflictProfile profile, int round, bool quality) =>
        neighborhood.Available(anchor, profile, quality, round, 60)
            .Select(action => (action, ResourceFeasibilitySearchMemory.ScopeKey(
                neighborhood.Build(anchor, profile, action, round, quality: quality)))).ToArray();

    /// <summary>Require that a comparison declaration fails argument validation.</summary>
    /// <param name="declared">Invocation using incompatible comparison settings.</param>
    /// <exception cref="InvalidOperationException">The invalid settings were accepted.</exception>
    private static void Reject(Action declared)
    {
        try
        {
            declared();
        }
        catch (ArgumentException)
        {
            return;
        }
        throw new InvalidOperationException("An incompatible Table 6 comparison declaration was accepted.");
    }

    /// <summary>Construct the archived three-train, three-station repair-policy fixture.</summary>
    /// <returns>The railway with one B quota and the fixed reference timetable.</returns>
    private static (TimetablingInstance Instance, MasterSolutionSnapshot Anchor) CreateFixture()
    {
        var trains = Enumerable.Range(1, 3).Select(index =>
        {
            string number = "T" + index;
            string trainType = index == 2 ? "other" : "quota";
            int middle = index == 3 ? 1600 : index == 2 ? 1150 : 1100;
            return new TrainRecord(index, number, trainType,
                [Visit(1, "A", TrainStopRole.Origin, StopRequirement.MustStop, middle - 100),
                 Visit(2, "B", TrainStopRole.Intermediate, StopRequirement.OptionalStop, middle),
                 Visit(3, "C", TrainStopRole.Destination, StopRequirement.MustStop, middle + 100)]);

            TrainStopRecord Visit(int order, string station, TrainStopRole role, StopRequirement requirement, int time) =>
                new($"{number}-{station}", index, number, trainType, order, station,
                    order == 1 ? null : order == 2 ? "A-B" : "B-C", null, null,
                    time, time, time, time, true, 1, requirement, 0, 100, order == 1 ? null : "scale", null, 0, 0, 1, 1, role);
        }).ToArray();
        var stops = trains.SelectMany(train => train.OrderedStops).ToArray();
        RouteRecord[] routes =
        [
            new(1, "A", "A-B", "1", "departure", MovementEvent.Departure),
            new(2, "B", "A-B", "1", "arrival", MovementEvent.Arrival),
            new(3, "B", "B-C", "1", "departure", MovementEvent.Departure),
            new(4, "B", "A-B", "1", "pass-arrival", MovementEvent.Passing),
            new(5, "B", "B-C", "1", "pass-departure", MovementEvent.Passing),
            new(6, "C", "B-C", "1", "arrival", MovementEvent.Arrival)
        ];
        TimetablingInstance instance = new(new("repair-mode-fixture", "", "second"),
            new(["A-B", "B-C"], new Dictionary<string, int> { ["A-B"] = 0, ["B-C"] = 1 }),
            ["A", "B", "C"], [], trains, stops, [], [], [new("B", "quota", 0, 86399, 1, 3)], [], [],
            routes, [], [], [], [], []);
        var times = stops.ToDictionary(stop => stop.StopId, stop => (double)stop.EarliestArrSeconds);
        MasterSolutionSnapshot anchor = new(0, times, times,
            stops.ToDictionary(stop => stop.StopId, stop => stop.StopId == "T3-B" ? 0 : 1),
            new Dictionary<string, int>(), new Dictionary<string, int>(), new HashSet<int> { 1, 2, 3 });
        return (instance, anchor);
    }
}
