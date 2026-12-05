using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.Optimization;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public sealed record SectionPairEvidence(
    string PairKey,
    string SectionName,
    int FirstTrainIndex,
    int SecondTrainIndex,
    int RankGap,
    bool SameDirection,
    bool OutsideRadiusFour,
    string FirstDirection,
    string SecondDirection);

public sealed record SectionRelationshipAnalysis(
    IReadOnlyList<SectionPairEvidence> Pairs,
    IReadOnlySet<string> ActuallyOvertakenStopIds,
    int StationEventPairsChecked,
    int OrderedRoutePairsMissing,
    IReadOnlyList<ValidationFinding> Findings,
    int StationEventPairsWithoutOrder = 0);

public static class SectionRelationshipValidator
{
    /// <summary>Audit section continuity, station overtakes and exact selected route separations.</summary>
    /// <param name="instance">Original railway data, including directional route rules.</param>
    /// <param name="candidate">Complete snapshot and resource witnesses.</param>
    /// <param name="tolerance">Existing tolerance for the section continuity and overtake checks.</param>
    /// <param name="endpointOccupationSeconds">Preparation or storage duration at stopping endpoints.</param>
    /// <returns>Evidence and findings for the selected movements.</returns>
    public static SectionRelationshipAnalysis Analyze(TimetablingInstance instance, ReadOnlyCandidate candidate, double tolerance,
        int endpointOccupationSeconds = 0)
    {
        List<ValidationFinding> findings = [];
        List<SectionPairEvidence> pairEvidence = [];
        Dictionary<int, int> ranks = instance.Trains.OrderBy(train => train.OrderedStops[0].RawDepTimeSeconds ?? train.OrderedStops[0].EarliestDepSeconds)
            .ThenBy(train => train.TrainIndex).Select((train, index) => (train.TrainIndex, index))
            .ToDictionary(item => item.TrainIndex, item => item.index);
        int missingOrderedPairs = 0;

        foreach (SectionRecord section in instance.Sections)
        {
            Traversal[] traversals = ResolveTraversals(instance, section, candidate).OrderBy(item => ranks[item.Train.TrainIndex]).ToArray();
            for (int firstIndex = 0; firstIndex < traversals.Length; firstIndex++)
            for (int secondIndex = firstIndex + 1; secondIndex < traversals.Length; secondIndex++)
            {
                Traversal first = traversals[firstIndex];
                Traversal second = traversals[secondIndex];
                int rankGap = Math.Abs(ranks[first.Train.TrainIndex] - ranks[second.Train.TrainIndex]);
                bool sameDirection = first.Direction == second.Direction;
                string key = $"{section.SectionName}::{Math.Min(first.Train.TrainIndex, second.Train.TrainIndex)}::{Math.Max(first.Train.TrainIndex, second.Train.TrainIndex)}";
                pairEvidence.Add(new SectionPairEvidence(key, section.SectionName, first.Train.TrainIndex, second.Train.TrainIndex,
                    rankGap, sameDirection, rankGap > 4, first.Direction.ToString(), second.Direction.ToString()));
                string business = $"section={section.SectionName}|trains={first.Train.TrainIndex}/{second.Train.TrainIndex}|rank_gap={rankGap}";
                if (sameDirection)
                {
                    int departureOrder = Compare(first.Departure, second.Departure, tolerance);
                    int arrivalOrder = Compare(first.Arrival, second.Arrival, tolerance);
                    if (departureOrder != 0 && arrivalOrder != 0 && departureOrder != arrivalOrder)
                        findings.Add(Violation("SECTION_ORDER_CONTINUITY", "SECTION", business,
                            "train order at section origin equals order at destination",
                            $"departures={first.Departure:R}/{second.Departure:R}, arrivals={first.Arrival:R}/{second.Arrival:R}",
                            Math.Min(Math.Abs(second.Departure - first.Departure), Math.Abs(second.Arrival - first.Arrival)),
                            "Data/JZ/区间.csv + saved timetable", "Order reverses inside a section, implying an impossible in-section overtake."));

                    // Selected section-end events are audited once in the station pair traversal below.
                }
                else if (section.SectionType.Contains("\u5355\u7ebf", StringComparison.OrdinalIgnoreCase))
                {
                    if (first.Departure < second.Arrival - tolerance && first.Arrival > second.Departure + tolerance)
                    {
                        double overlap = Math.Min(first.Arrival, second.Arrival) - Math.Max(first.Departure, second.Departure);
                        findings.Add(Violation("SINGLE_TRACK_OPPOSITE_DIRECTION", "SECTION", business,
                            "opposite-direction traversal intervals are disjoint",
                            $"[{first.Departure:R},{first.Arrival:R}] vs [{second.Departure:R},{second.Arrival:R}]", overlap,
                            "Data/JZ/区间.csv:区间性质", "Opposite-direction trains occupy a single-line section simultaneously."));
                    }
                }
            }
        }

        HashSet<string> overtaken = ResolveOvertakes(instance, candidate, tolerance, findings);
        int stationPairs = CheckAllSelectedStationEvents(instance, candidate, endpointOccupationSeconds, findings,
            ref missingOrderedPairs, out int stationPairsWithoutOrder);
        return new SectionRelationshipAnalysis(pairEvidence, overtaken, stationPairs, missingOrderedPairs, findings, stationPairsWithoutOrder);
    }

    private static Traversal[] ResolveTraversals(TimetablingInstance instance, SectionRecord section, ReadOnlyCandidate candidate)
    {
        List<Traversal> result = [];
        foreach (TrainRecord train in instance.Trains)
        for (int index = 0; index < train.OrderedStops.Count - 1; index++)
        {
            TrainStopRecord start = train.OrderedStops[index];
            TrainStopRecord end = train.OrderedStops[index + 1];
            if (!string.Equals(end.IncomingSectionName, section.SectionName, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new Traversal(train, start, end,
                RuntimeMaintenanceValidator.DetermineDirection(section, start.StationName, end.StationName),
                candidate.DepartureSecondsByStopId[start.StopId], candidate.ArrivalSecondsByStopId[end.StopId]));
            break;
        }
        return result.ToArray();
    }

    /// <summary>Resolve overtakes independently from saved event times along the shared route.</summary>
    /// <param name="instance">Original train routes and permanent route-track domains.</param>
    /// <param name="candidate">Complete saved arrival and departure times in seconds.</param>
    /// <param name="tolerance">Numerical time comparison tolerance in seconds.</param>
    /// <param name="findings">Receives unsupported or repeated overtakes and per-visit cap violations.</param>
    /// <returns>Visit IDs whose actual event order indicates that the train was overtaken.</returns>
    private static HashSet<string> ResolveOvertakes(
        TimetablingInstance instance,
        ReadOnlyCandidate candidate,
        double tolerance,
        ICollection<ValidationFinding> findings)
    {
        HashSet<string> overtaken = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<int>> overtakers = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<(int First, int Second), int> pairReversals = new();
        var sections = instance.Trains.SelectMany(train => train.OrderedStops.Skip(1).SkipLast(1)
            .Select((stop, index) => new { stop.StopId, Incoming = stop.IncomingSectionName,
                Outgoing = train.OrderedStops[index + 2].IncomingSectionName }))
            .ToDictionary(item => item.StopId, StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, TrainStopRecord> station in instance.TrainStops
                     .Where(stop => stop.StopRole == TrainStopRole.Intermediate)
                     .GroupBy(stop => stop.StationName, StringComparer.OrdinalIgnoreCase))
        {
            TrainStopRecord[] stops = station.ToArray();
            for (int first = 0; first < stops.Length; first++)
            for (int second = first + 1; second < stops.Length; second++)
            {
                if (stops[first].TrainIndex == stops[second].TrainIndex ||
                    !sections.TryGetValue(stops[first].StopId, out var firstSections) ||
                    !sections.TryGetValue(stops[second].StopId, out var secondSections) ||
                    string.IsNullOrWhiteSpace(firstSections.Incoming) || string.IsNullOrWhiteSpace(firstSections.Outgoing) ||
                    !string.Equals(firstSections.Incoming, secondSections.Incoming, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(firstSections.Outgoing, secondSections.Outgoing, StringComparison.OrdinalIgnoreCase)) continue;
                double arr1 = candidate.ArrivalSecondsByStopId[stops[first].StopId];
                double arr2 = candidate.ArrivalSecondsByStopId[stops[second].StopId];
                double dep1 = candidate.DepartureSecondsByStopId[stops[first].StopId];
                double dep2 = candidate.DepartureSecondsByStopId[stops[second].StopId];
                int incomingOrder = Compare(arr1, arr2, tolerance);
                int outgoingOrder = Compare(dep1, dep2, tolerance);
                if (incomingOrder == 0 || outgoingOrder == 0 || incomingOrder == outgoingOrder) continue;
                TrainStopRecord waiting = incomingOrder < 0 ? stops[first] : stops[second];
                overtaken.Add(waiting.StopId);
                if (!overtakers.TryGetValue(waiting.StopId, out HashSet<int>? passingTrains))
                    overtakers[waiting.StopId] = passingTrains = [];
                passingTrains.Add(incomingOrder < 0 ? stops[second].TrainIndex : stops[first].TrainIndex);
                var pairKey = (Math.Min(stops[first].TrainIndex, stops[second].TrainIndex), Math.Max(stops[first].TrainIndex, stops[second].TrainIndex));
                pairReversals[pairKey] = pairReversals.GetValueOrDefault(pairKey) + 1;
                TrainStopRecord passing = incomingOrder < 0 ? stops[second] : stops[first];
                bool hasLegalResources = StationOvertakingResourcePolicy.CanOvertake(instance, waiting, passing);
                if (!hasLegalResources)
                    findings.Add(Violation("NO_OVERTAKE_STATION", "OVERTAKING",
                        $"station={station.Key}|trains={stops[first].TrainIndex}/{stops[second].TrainIndex}",
                        "reversal requires distinct legal route tracks for the specified waiting direction",
                        $"arrivals={arr1:R}/{arr2:R}, departures={dep1:R}/{dep2:R}",
                        Math.Min(Math.Abs(arr2 - arr1), Math.Abs(dep2 - dep1)),
                        "Data/JZ/股道.csv|进路.csv|列车停站股道.csv|列车通过股道.csv",
                        "No legal waiting and overtaking track combination exists for this direction."));
            }
        }
        foreach (var pair in pairReversals.Where(item => item.Value > 1))
            findings.Add(Violation("REPEATED_PAIR_OVERTAKING", "OVERTAKING", $"trains={pair.Key.First}/{pair.Key.Second}",
                "at most one reversal in both directions over a continuous shared route", $"count={pair.Value}", null,
                "actual saved arrival/departure order at every shared intermediate station",
                "The same train pair exchanges order more than once."));
        foreach (var (stopId, passingTrains) in overtakers.Where(pair => pair.Value.Count > 1))
            findings.Add(Violation("MULTIPLE_OVERTAKING", "OVERTAKING", stopId,
                "at most one distinct overtaker during a station visit",
                $"count={passingTrains.Count}, overtakers={string.Join(',', passingTrains.Order())}", null,
                "saved continuous arrival/departure times on shared adjacent sections",
                "More than one train overtakes the same train during this station visit."));
        return overtaken;
    }

    /// <summary>Evaluate each selected station event pair with a common visit order on a shared track.</summary>
    /// <param name="instance">Route records and original ordered headway table.</param>
    /// <param name="candidate">Saved timetable, witnesses and section order bits.</param>
    /// <param name="endpointSeconds">Occupation duration for a stopping endpoint.</param>
    /// <param name="findings">Receives physical-order and selected-route violations.</param>
    /// <param name="missingOrderedPairs">Accumulates missing directed rule lookups.</param>
    /// <param name="pairsWithoutOrder">Number of selected event pairs whose coincident occupations lack direction evidence.</param>
    /// <returns>The number of distinct eligible event pairs examined.</returns>
    private static int CheckAllSelectedStationEvents(TimetablingInstance instance, ReadOnlyCandidate candidate,
        int endpointSeconds, ICollection<ValidationFinding> findings, ref int missingOrderedPairs, out int pairsWithoutOrder)
    {
        pairsWithoutOrder = 0;
        const double tolerance = TimetableTimePolicy.NumericToleranceSeconds;
        var stops = instance.TrainStops.ToDictionary(stop => stop.StopId, StringComparer.OrdinalIgnoreCase);
        var routes = instance.Routes.ToDictionary(route => route.RouteId);
        var savedOrders = IndexTrackOrders(candidate, findings);
        int checkedPairs = 0;
        foreach (var station in candidate.Witnesses.Where(witness => stops.ContainsKey(witness.RequirementId))
                     .GroupBy(witness => witness.StationName, StringComparer.OrdinalIgnoreCase))
        {
            var visits = station.Select(witness => new
            {
                Witness = witness,
                Occupation = ResourceAssignmentValidator.Occupation(stops[witness.RequirementId], candidate, endpointSeconds),
                Events = new[] {
                    new SelectedEvent(true, witness.IncomingRouteId, candidate.ArrivalSecondsByStopId[witness.RequirementId]),
                    new SelectedEvent(false, witness.OutgoingRouteId, candidate.DepartureSecondsByStopId[witness.RequirementId])
                }
            }).ToArray();
            for (int firstIndex = 0; firstIndex < visits.Length; firstIndex++)
            for (int secondIndex = firstIndex + 1; secondIndex < visits.Length; secondIndex++)
            {
                var first = visits[firstIndex];
                var second = visits[secondIndex];
                ReadOnlyWitness left = first.Witness, right = second.Witness;
                if (left.TrainIndex == right.TrainIndex) continue;
                bool sameTrack = string.Equals(left.TrackName, right.TrackName, StringComparison.OrdinalIgnoreCase);
                bool forward = first.Occupation.End <= second.Occupation.Start + tolerance;
                bool reverse = second.Occupation.End <= first.Occupation.Start + tolerance;
                int trackOrder = 0;
                int upstream = SectionOrder(routes, candidate, left, right, left.IncomingRouteId, right.IncomingRouteId);
                int downstream = SectionOrder(routes, candidate, left, right, left.OutgoingRouteId, right.OutgoingRouteId);
                if (sameTrack)
                {
                    string key = $"station={station.Key}|track={left.TrackName}|visits={left.RequirementId}/{right.RequirementId}";
                    int selected = savedOrders.GetValueOrDefault((left.RequirementId, right.RequirementId));
                    int timed = forward != reverse ? (forward ? 1 : -1) : 0;
                    trackOrder = selected != 0 ? selected : timed != 0 ? timed : upstream != 0 ? upstream : downstream;
                    bool selectedContradictsTime = selected != 0 && !(selected > 0 ? forward : reverse);
                    bool contradictsSection = (upstream != 0 && trackOrder != upstream) || (downstream != 0 && trackOrder != downstream);
                    if ((forward || reverse) && (selectedContradictsTime || contradictsSection))
                        findings.Add(Violation("STATION_TRACK_SECTION_ORDER", "HEADWAY", key,
                            "selected order, occupation intervals and shared section directions agree",
                            $"selected={selected}, timed={timed}, upstream={upstream}, downstream={downstream}", null,
                            "trackOrders, saved track occupation and sectionPrecedenceByKey", "Incompatible order witnesses."));
                    if (trackOrder == 0)
                    {
                        // The resource validator reports overlapping occupations. Coincident points require order evidence.
                        if (forward && reverse)
                        {
                            pairsWithoutOrder += first.Events.Count(item => item.RouteId.HasValue) * second.Events.Count(item => item.RouteId.HasValue);
                            findings.Add(new ValidationFinding("INSUFFICIENT_TRACK_ORDER_EVIDENCE", "EVIDENCE", "INCOMPLETE", key,
                                "candidate timetable, trackOrders and sectionPrecedenceByKey", "one physical track order",
                                "coincident occupations without a selected or shared-section order", null,
                                "CheckAllSelectedStationEvents", "No directed headway can be certified for this pair."));
                        }
                        continue;
                    }
                }
                foreach (SelectedEvent firstEvent in first.Events)
                foreach (SelectedEvent secondEvent in second.Events)
                {
                    if (firstEvent.RouteId is not int firstRoute || secondEvent.RouteId is not int secondRoute) continue;
                    checkedPairs++;
                    int sideOrder = firstEvent.Incoming == secondEvent.Incoming ? (firstEvent.Incoming ? upstream : downstream) : 0;
                    CheckHeadway(instance, left, right, firstEvent, secondEvent, firstRoute, secondRoute,
                        sameTrack ? trackOrder : sideOrder, findings, ref missingOrderedPairs);
                }
            }
        }
        return checkedPairs;
    }

    /// <summary>Validate track-order references and index their orientation for each ordered pair of selected visits.</summary>
    /// <param name="candidate">The original selected visits and any explicitly saved track orders.</param>
    /// <param name="findings">Receives duplicate, self-referencing, orphaned or mismatched track orders.</param>
    /// <returns>Directions relative to the original witness visit identifiers, with +1 denoting first before second.</returns>
    private static Dictionary<(string, string), int> IndexTrackOrders(ReadOnlyCandidate candidate, ICollection<ValidationFinding> findings)
    {
        var orders = new Dictionary<(string, string), int>();
        if (candidate.TrackOrders is not { Count: > 0 }) return orders;
        var witnesses = candidate.Witnesses.ToLookup(witness => witness.RequirementId, StringComparer.OrdinalIgnoreCase);
        foreach (var item in candidate.TrackOrders)
        {
            var leading = witnesses[item.LeadingStopId].ToArray();
            var following = witnesses[item.FollowingStopId].ToArray();
            if (leading.Length == 1 && following.Length == 1 && leading[0].TrainIndex != following[0].TrainIndex &&
                SameTrack(leading[0], item) && SameTrack(following[0], item) &&
                orders.TryAdd((leading[0].RequirementId, following[0].RequirementId), 1))
            {
                orders.Add((following[0].RequirementId, leading[0].RequirementId), -1);
                continue;
            }
            findings.Add(Violation("INVALID_TRACK_ORDER_EVIDENCE", "EVIDENCE",
                $"station={item.StationId}|track={item.TrackId}|visits={item.LeadingStopId}/{item.FollowingStopId}",
                "one orientation for two distinct trains selected on this station track",
                "invalid or duplicate directed visit pair", null, "trackOrders and verifiedMicroAssignments",
                "The saved order does not identify a unique pair of compatible witnesses."));
        }
        return orders;

        static bool SameTrack(ReadOnlyWitness witness, ReadOnlyTrackOrder item) =>
            string.Equals(witness.StationName, item.StationId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(witness.TrackName, item.TrackId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Orient a shared section's saved order relative to the two presented visits.</summary>
    /// <param name="routes">Input route records by identifier.</param>
    /// <param name="candidate">Saved binary section decisions.</param>
    /// <param name="first">First presented visit.</param>
    /// <param name="second">Second presented visit.</param>
    /// <param name="firstRoute">First selected route on this event side.</param>
    /// <param name="secondRoute">Second selected route on the same side.</param>
    /// <returns>Positive for first before second, negative for the reverse, or zero without a saved shared order.</returns>
    /// <exception cref="InvalidDataException">A present section order is not binary.</exception>
    private static int SectionOrder(IReadOnlyDictionary<int, RouteRecord> routes, ReadOnlyCandidate candidate,
        ReadOnlyWitness first, ReadOnlyWitness second, int? firstRoute, int? secondRoute)
    {
        if (firstRoute is not int firstId || secondRoute is not int secondId ||
            !routes.TryGetValue(firstId, out var firstRecord) || !routes.TryGetValue(secondId, out var secondRecord) ||
            !string.Equals(firstRecord.SectionName, secondRecord.SectionName, StringComparison.OrdinalIgnoreCase))
            return 0;
        string section = firstRecord.SectionName;
        int orientation = 1;
        if (!candidate.SectionPrecedenceByKey.TryGetValue($"{section}::{first.TrainIndex}::{second.TrainIndex}", out int order))
        {
            if (!candidate.SectionPrecedenceByKey.TryGetValue($"{section}::{second.TrainIndex}::{first.TrainIndex}", out order))
                return 0;
            orientation = -1;
        }
        return order switch { 0 => orientation, 1 => -orientation, _ => throw new InvalidDataException($"Non-binary order {order} on {section}.") };
    }

    /// <summary>Check a forced directed gap, or normal throat compatibility when no physical direction is fixed.</summary>
    /// <param name="instance">Original ordered route headway table.</param>
    /// <param name="first">First presented visit.</param>
    /// <param name="second">Second presented visit.</param>
    /// <param name="firstEvent">Selected event of the first train.</param>
    /// <param name="secondEvent">Selected event of the second train.</param>
    /// <param name="firstRoute">Nonempty first route identifier.</param>
    /// <param name="secondRoute">Nonempty second route identifier.</param>
    /// <param name="order">Positive for first before second, negative for reverse, zero for free throat order.</param>
    /// <param name="findings">Receives violations with the actual directed routes and times.</param>
    /// <param name="missingOrderedPairs">Accumulates absent directed business rules.</param>
    private static void CheckHeadway(TimetablingInstance instance, ReadOnlyWitness first, ReadOnlyWitness second,
        SelectedEvent firstEvent, SelectedEvent secondEvent, int firstRoute, int secondRoute, int order,
        ICollection<ValidationFinding> findings, ref int missingOrderedPairs)
    {
        const double tolerance = TimetableTimePolicy.NumericToleranceSeconds;
        double delta = secondEvent.Time - firstEvent.Time;
        if (order == 0)
        {
            if (delta > tolerance) order = 1;
            else if (delta < -tolerance) order = -1;
            else
            {
                // Independent throat operations may choose either direction only for this unconstrained event pair.
                bool hasForward = instance.TryGetRouteHeadwayRule(firstRoute, secondRoute, out var forward);
                bool hasReverse = instance.TryGetRouteHeadwayRule(secondRoute, firstRoute, out var reverse);
                if (!hasForward || !hasReverse) { missingOrderedPairs++; return; }
                int forwardSeconds = forward!.MinHeadwaySeconds, reverseSeconds = reverse!.MinHeadwaySeconds;
                if (delta >= forwardSeconds - tolerance || -delta >= reverseSeconds - tolerance) return;
                order = forwardSeconds - delta <= reverseSeconds + delta ? 1 : -1;
            }
        }
        bool direct = order > 0;
        int leadingRoute = direct ? firstRoute : secondRoute, followingRoute = direct ? secondRoute : firstRoute;
        bool recorded = instance.TryGetRouteHeadwayRule(leadingRoute, followingRoute, out var rule);
        if (!recorded) missingOrderedPairs++;
        int required = rule?.MinHeadwaySeconds ?? 0;
        double gap = direct ? delta : -delta;
        if (gap >= required - tolerance) return;
        var leader = direct ? first : second;
        var follower = direct ? second : first;
        var earlier = direct ? firstEvent : secondEvent;
        var later = direct ? secondEvent : firstEvent;
        string id = $"station={leader.StationName}|tracks={leader.TrackName}/{follower.TrackName}|" +
            $"{leader.RequirementId}/{(earlier.Incoming ? "in" : "out")}/route={leadingRoute}|" +
            $"{follower.RequirementId}/{(later.Incoming ? "in" : "out")}/route={followingRoute}";
        findings.Add(Violation("STATION_EXACT_ROUTE_HEADWAY", "HEADWAY", id, $"ordered route gap >= {required}",
            $"gap={gap:R}, times={earlier.Time:R}/{later.Time:R}, basis={leadingRoute}->{followingRoute}", required-gap,
            "间隔时间.csv + saved route IDs", recorded ? "Selected routes violate the recorded directed headway." : "Selected events reverse the required physical direction."));
    }

    private static int Compare(double first, double second, double tolerance) =>
        second - first > tolerance ? -1 : first - second > tolerance ? 1 : 0;

    private static ValidationFinding Violation(string rule, string family, string id, string expected, string actual,
        double? amount, string source, string detail) => new(rule, family, "VIOLATION", id, source, expected, actual, amount, source, detail);

    private sealed record Traversal(TrainRecord Train, TrainStopRecord Start, TrainStopRecord End,
        TravelDirection Direction, double Departure, double Arrival);
    private sealed record SelectedEvent(bool Incoming, int? RouteId, double Time);
}
