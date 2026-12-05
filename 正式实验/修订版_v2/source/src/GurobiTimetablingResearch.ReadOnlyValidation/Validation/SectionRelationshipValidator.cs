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
    IReadOnlyList<ValidationFinding> Findings);

public static class SectionRelationshipValidator
{
    public static SectionRelationshipAnalysis Analyze(TimetablingInstance instance, ReadOnlyCandidate candidate, double tolerance)
    {
        List<ValidationFinding> findings = [];
        List<SectionPairEvidence> pairEvidence = [];
        Dictionary<int, int> ranks = instance.Trains.OrderBy(train => train.OrderedStops[0].RawDepTimeSeconds ?? train.OrderedStops[0].EarliestDepSeconds)
            .ThenBy(train => train.TrainIndex).Select((train, index) => (train.TrainIndex, index))
            .ToDictionary(item => item.TrainIndex, item => item.index);
        Dictionary<string, ReadOnlyWitness> witnesses = candidate.Witnesses.GroupBy(w => w.RequirementId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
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

                    int? firstOutgoing = witnesses.GetValueOrDefault(first.Start.StopId)?.OutgoingRouteId;
                    int? secondOutgoing = witnesses.GetValueOrDefault(second.Start.StopId)?.OutgoingRouteId;
                    CheckHeadway(instance, "SECTION_EXACT_HEADWAY_ORIGIN", business, firstOutgoing, first.Departure,
                        secondOutgoing, second.Departure, tolerance, findings, ref missingOrderedPairs);
                    int? firstIncoming = witnesses.GetValueOrDefault(first.End.StopId)?.IncomingRouteId;
                    int? secondIncoming = witnesses.GetValueOrDefault(second.End.StopId)?.IncomingRouteId;
                    CheckHeadway(instance, "SECTION_EXACT_HEADWAY_DESTINATION", business, firstIncoming, first.Arrival,
                        secondIncoming, second.Arrival, tolerance, findings, ref missingOrderedPairs);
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
        int stationPairs = CheckAllSelectedStationEvents(instance, candidate, tolerance, findings, ref missingOrderedPairs);
        return new SectionRelationshipAnalysis(pairEvidence, overtaken, stationPairs, missingOrderedPairs, findings);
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

    private static int CheckAllSelectedStationEvents(
        TimetablingInstance instance,
        ReadOnlyCandidate candidate,
        double tolerance,
        ICollection<ValidationFinding> findings,
        ref int missingOrderedPairs)
    {
        List<SelectedEvent> events = [];
        foreach (ReadOnlyWitness witness in candidate.Witnesses)
        {
            if (witness.IncomingRouteId.HasValue && candidate.ArrivalSecondsByStopId.TryGetValue(witness.RequirementId, out double arrival))
                events.Add(new SelectedEvent(witness.StationName, witness.RequirementId, witness.TrainIndex, "Incoming", witness.IncomingRouteId.Value, arrival));
            if (witness.OutgoingRouteId.HasValue && candidate.DepartureSecondsByStopId.TryGetValue(witness.RequirementId, out double departure))
                events.Add(new SelectedEvent(witness.StationName, witness.RequirementId, witness.TrainIndex, "Outgoing", witness.OutgoingRouteId.Value, departure));
        }
        int checkedPairs = 0;
        foreach (IGrouping<string, SelectedEvent> station in events.GroupBy(item => item.Station, StringComparer.OrdinalIgnoreCase))
        {
            SelectedEvent[] values = station.ToArray();
            for (int first = 0; first < values.Length; first++)
            for (int second = first + 1; second < values.Length; second++)
            {
                if (values[first].TrainIndex == values[second].TrainIndex) continue;
                checkedPairs++;
                string business = $"station={station.Key}|{values[first].RequirementId}/{values[first].Side}/route={values[first].RouteId}|" +
                                  $"{values[second].RequirementId}/{values[second].Side}/route={values[second].RouteId}";
                CheckHeadway(instance, "STATION_EXACT_ROUTE_HEADWAY", business, values[first].RouteId, values[first].Time,
                    values[second].RouteId, values[second].Time, tolerance, findings, ref missingOrderedPairs);
            }
        }
        return checkedPairs;
    }

    private static void CheckHeadway(
        TimetablingInstance instance,
        string ruleId,
        string business,
        int? firstRoute,
        double firstTime,
        int? secondRoute,
        double secondTime,
        double tolerance,
        ICollection<ValidationFinding> findings,
        ref int missingOrderedPairs)
    {
        if (!firstRoute.HasValue || !secondRoute.HasValue) return;
        int? forward = instance.TryGetRouteHeadwayRule(firstRoute.Value, secondRoute.Value, out RouteHeadwayRule? f) && f is not null ? f.MinHeadwaySeconds : null;
        int? reverse = instance.TryGetRouteHeadwayRule(secondRoute.Value, firstRoute.Value, out RouteHeadwayRule? r) && r is not null ? r.MinHeadwaySeconds : null;
        double delta = secondTime - firstTime;
        int required;
        double gap;
        string basis;
        if (delta > tolerance)
        {
            if (!forward.HasValue) { missingOrderedPairs++; return; }
            required = forward.Value; gap = delta; basis = $"{firstRoute}->{secondRoute}";
        }
        else if (delta < -tolerance)
        {
            if (!reverse.HasValue) { missingOrderedPairs++; return; }
            required = reverse.Value; gap = -delta; basis = $"{secondRoute}->{firstRoute}";
        }
        else
        {
            if (!forward.HasValue || forward.Value <= tolerance || !reverse.HasValue || reverse.Value <= tolerance)
            {
                if (!forward.HasValue || !reverse.HasValue) missingOrderedPairs++;
                return;
            }
            required = Math.Min(forward.Value, reverse.Value); gap = 0; basis = $"tie:min({firstRoute}->{secondRoute},{secondRoute}->{firstRoute})";
        }
        if (gap < required - tolerance)
            findings.Add(Violation(ruleId, "HEADWAY", business, $"ordered route gap >= {required}",
                $"gap={gap:R}, times={firstTime:R}/{secondTime:R}, basis={basis}", required - gap,
                "Data/JZ/间隔时间.csv + saved route IDs", "Selected ordered route pair violates its exact recorded minimum headway."));
    }

    private static int Compare(double first, double second, double tolerance) =>
        second - first > tolerance ? -1 : first - second > tolerance ? 1 : 0;

    private static ValidationFinding Violation(string rule, string family, string id, string expected, string actual,
        double? amount, string source, string detail) => new(rule, family, "VIOLATION", id, source, expected, actual, amount, source, detail);

    private sealed record Traversal(TrainRecord Train, TrainStopRecord Start, TrainStopRecord End,
        TravelDirection Direction, double Departure, double Arrival);
    private sealed record SelectedEvent(string Station, string RequirementId, int TrainIndex, string Side, int RouteId, double Time);
}
