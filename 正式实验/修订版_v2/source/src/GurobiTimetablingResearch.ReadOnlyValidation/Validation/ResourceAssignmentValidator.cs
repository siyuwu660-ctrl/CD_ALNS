using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public static class ResourceAssignmentValidator
{
    /// <summary>Check selected track domains, routes and physical occupancy in the saved timetable.</summary>
    /// <param name="instance">Dataset supplying the original visits, routes and track choices.</param>
    /// <param name="candidate">Saved timetable and selected witnesses.</param>
    /// <param name="endpointOccupationSeconds">Endpoint occupation duration in seconds.</param>
    /// <param name="tolerance">Legacy validation argument; physical comparisons use the common numerical tolerance.</param>
    /// <returns>Each resource rule violated by the selected assignments.</returns>
    public static IReadOnlyList<ValidationFinding> Validate(
        TimetablingInstance instance,
        ReadOnlyCandidate candidate,
        int endpointOccupationSeconds,
        double tolerance)
    {
        List<ValidationFinding> findings = [];
        Dictionary<string, TrainStopRecord> stops = instance.TrainStops.ToDictionary(stop => stop.StopId, StringComparer.OrdinalIgnoreCase);
        Dictionary<int, TrainRecord> trains = instance.Trains.ToDictionary(train => train.TrainIndex);
        Dictionary<int, RouteRecord> routes = instance.Routes.ToDictionary(route => route.RouteId);

        foreach (ReadOnlyWitness witness in candidate.Witnesses)
        {
            if (!stops.TryGetValue(witness.RequirementId, out TrainStopRecord? stop))
            {
                findings.Add(Finding("RESOURCE_DEMAND_IDENTITY", witness.RequirementId, "demand key exists", "missing", null,
                    "Data/JZ/列车.csv", "Witness does not identify a frozen input demand."));
                continue;
            }
            if (witness.TrainIndex != stop.TrainIndex || !string.Equals(witness.StationName, stop.StationName, StringComparison.OrdinalIgnoreCase))
                findings.Add(Finding("RESOURCE_DEMAND_IDENTITY", witness.RequirementId,
                    $"train={stop.TrainIndex}, station={stop.StationName}", $"train={witness.TrainIndex}, station={witness.StationName}", null,
                    "Data/JZ/列车.csv", "Witness train/station identity differs from the demand."));

            double arrival = candidate.ArrivalSecondsByStopId[stop.StopId];
            double departure = candidate.DepartureSecondsByStopId[stop.StopId];
            if (Math.Abs(arrival - witness.ArrivalSeconds) > TimetableTimePolicy.NumericToleranceSeconds ||
                Math.Abs(departure - witness.DepartureSeconds) > TimetableTimePolicy.NumericToleranceSeconds)
                findings.Add(Finding("RESOURCE_WITNESS_TIME_IDENTITY", stop.StopId,
                    "witness times match saved timetable", $"snapshot={arrival:R}/{departure:R}, witness={witness.ArrivalSeconds:R}/{witness.DepartureSeconds:R}",
                    null, "saved timetable and resource witnesses", "Witness belongs to a different timetable."));
            int mode = candidate.StopByStopId.GetValueOrDefault(stop.StopId, -1);
            if ((mode == 1) != witness.IsStop)
                findings.Add(Finding("RESOURCE_STOP_MODE_IDENTITY", stop.StopId, $"witness stop={mode == 1}", $"witness stop={witness.IsStop}", null,
                    "checkpoint acceptedSnapshot", "Witness stop mode differs from the saved stop decision."));
            if (stop.StopRequirement == StopRequirement.MustStop && !witness.IsStop ||
                stop.StopRequirement == StopRequirement.MustPass && witness.IsStop)
                findings.Add(Finding("RESOURCE_STOP_MODE_HARD_DOMAIN", stop.StopId, stop.StopRequirement.ToString(), witness.IsStop ? "Stop" : "Pass", 1,
                    "Data/JZ/列车.csv", "Saved stop mode violates the hard demand mode."));

            TrainRecord train = trains[stop.TrainIndex];
            TrainStopRecord? next = train.OrderedStops.FirstOrDefault(item => item.StationOrder == stop.StationOrder + 1);
            MovementEvent incomingEvent = witness.IsStop ? MovementEvent.Arrival : MovementEvent.Passing;
            MovementEvent outgoingEvent = witness.IsStop ? MovementEvent.Departure : MovementEvent.Passing;
            RouteRecord[] incomingDomain = ResolveRoutes(instance, stop.StationName, stop.IncomingSectionName, incomingEvent, true);
            RouteRecord[] outgoingDomain = ResolveRoutes(instance, stop.StationName, next?.IncomingSectionName, outgoingEvent, false);
            IReadOnlyList<string> preferred = instance.TryGetTrackChoiceRecord(stop.TrainIndex, stop.StationOrder, witness.IsStop, out TrainTrackChoiceRecord? choice) && choice is not null
                ? choice.AllowedTrackNames : [];
            HashSet<string> feasibleTracks = ResolveFeasibleTracks(incomingDomain, outgoingDomain, preferred);
            if (instance.TryGetBenchmarkTrackRestriction(stop.TrainIndex, stop.StationOrder, out BenchmarkTrackRestriction? restriction) && restriction is not null)
                feasibleTracks.IntersectWith(restriction.AllowedTrackNames);
            if (!feasibleTracks.Contains(witness.TrackName))
                findings.Add(Finding("RESOURCE_TRACK_DOMAIN", stop.StopId,
                    $"track in [{string.Join('|', feasibleTracks.OrderBy(value => value))}]", witness.TrackName, 1,
                    "Data/JZ/列车停站股道.csv|列车通过股道.csv|列车特殊作业股道限制.csv|进路.csv",
                    "Saved track is outside the deterministic legal-domain intersection."));

            ValidateRoute("INCOMING", stop.StopId, stop.StopRole != TrainStopRole.Origin, witness.IncomingRouteId,
                incomingDomain, witness.TrackName, routes, findings);
            ValidateRoute("OUTGOING", stop.StopId, stop.StopRole != TrainStopRole.Destination && next is not null, witness.OutgoingRouteId,
                outgoingDomain, witness.TrackName, routes, findings);
        }

        ReadOnlyWitness[] unique = candidate.Witnesses
            .GroupBy(witness => witness.RequirementId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1 && stops.ContainsKey(group.Key))
            .Select(group => group.Single()).ToArray();
        foreach (IGrouping<string, ReadOnlyWitness> station in unique
                     .GroupBy(witness => witness.StationName, StringComparer.OrdinalIgnoreCase))
        {
            ReadOnlyWitness[] values = station.ToArray();
            for (int first = 0; first < values.Length; first++)
            for (int second = first + 1; second < values.Length; second++)
            {
                if (values[first].TrainIndex == values[second].TrainIndex ||
                    !string.Equals(values[first].TrackName, values[second].TrackName, StringComparison.OrdinalIgnoreCase)) continue;
                (double start1, double end1) = Occupation(stops[values[first].RequirementId], candidate, endpointOccupationSeconds);
                (double start2, double end2) = Occupation(stops[values[second].RequirementId], candidate, endpointOccupationSeconds);
                if (end1 > start2 + TimetableTimePolicy.NumericToleranceSeconds && end2 > start1 + TimetableTimePolicy.NumericToleranceSeconds)
                {
                    double overlap = Math.Min(end1, end2) - Math.Max(start1, start2);
                    findings.Add(Finding("RESOURCE_TRACK_OCCUPATION", $"{values[first].RequirementId}|{values[second].RequirementId}",
                        "same-track occupation intervals do not overlap", $"[{start1:R},{end1:R}] vs [{start2:R},{end2:R}]", overlap,
                        "business formula: origin=[dep-E,dep], destination=[arr,arr+E], intermediate=[arr,dep]",
                        $"Train movements overlap at station {station.Key}, track {values[first].TrackName}."));
                }
            }
        }
        return findings;
    }

    private static void ValidateRoute(
        string side,
        string stopId,
        bool required,
        int? routeId,
        IReadOnlyList<RouteRecord> domain,
        string track,
        IReadOnlyDictionary<int, RouteRecord> allRoutes,
        ICollection<ValidationFinding> findings)
    {
        string rule = $"RESOURCE_{side}_ROUTE";
        if (required && !routeId.HasValue || !required && routeId.HasValue)
        {
            findings.Add(Finding(rule, stopId, required ? "one route required" : "route must be null",
                routeId?.ToString() ?? "null", 1, "Data/JZ/进路.csv|列车.csv", "Route presence is incompatible with stop role."));
            return;
        }
        if (!routeId.HasValue) return;
        if (!allRoutes.TryGetValue(routeId.Value, out RouteRecord? selected) || !domain.Any(route => route.RouteId == routeId.Value))
        {
            findings.Add(Finding(rule, stopId, $"route in [{string.Join('|', domain.Select(route => route.RouteId))}]", routeId.Value.ToString(), 1,
                "Data/JZ/进路.csv", "Saved route is absent or outside the station/section/event domain."));
            return;
        }
        if (!string.Equals(selected.TrackName, track, StringComparison.OrdinalIgnoreCase))
            findings.Add(Finding(rule, stopId, $"route track={track}", $"route track={selected.TrackName}", 1,
                "Data/JZ/进路.csv", "Saved route does not correspond to the saved track."));
    }

    private static RouteRecord[] ResolveRoutes(TimetablingInstance instance, string station, string? section, MovementEvent movement, bool incoming) =>
        string.IsNullOrWhiteSpace(section) ? [] : instance.Routes.Where(route =>
            string.Equals(route.StationName, station, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(route.SectionName, section, StringComparison.OrdinalIgnoreCase) &&
            route.MovementEvent == movement && (movement != MovementEvent.Passing ||
                route.OperationType == (incoming ? "通过接车" : "通过发车"))).ToArray();

    private static HashSet<string> ResolveFeasibleTracks(
        IReadOnlyList<RouteRecord> incoming,
        IReadOnlyList<RouteRecord> outgoing,
        IReadOnlyList<string> preferred)
    {
        HashSet<string>? domain = null;
        if (incoming.Count > 0) domain = incoming.Select(route => route.TrackName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (outgoing.Count > 0)
        {
            HashSet<string> values = outgoing.Select(route => route.TrackName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            domain = domain is null ? values : domain.Intersect(values, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        domain ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (preferred.Count > 0)
        {
            if (domain.Count == 0) domain.UnionWith(preferred); else domain.IntersectWith(preferred);
        }
        return domain;
    }

    /// <summary>Read a visit's occupation interval from the saved physical event times.</summary>
    /// <param name="stop">Dataset visit and endpoint role.</param>
    /// <param name="candidate">Complete timetable and stop decisions indexed by visit.</param>
    /// <param name="endpointSeconds">Preparation or storage duration for a stopping endpoint.</param>
    /// <returns>The closed interval in seconds; passing visits occupy an event point.</returns>
    internal static (double Start, double End) Occupation(TrainStopRecord stop, ReadOnlyCandidate candidate, int endpointSeconds)
    {
        double arrival = candidate.ArrivalSecondsByStopId[stop.StopId];
        double departure = candidate.DepartureSecondsByStopId[stop.StopId];
        if (candidate.StopByStopId[stop.StopId] == 0)
        {
            double passing = stop.StopRole == TrainStopRole.Origin ? departure : arrival;
            return (passing, passing);
        }
        return stop.StopRole switch
        {
            TrainStopRole.Origin => (departure - endpointSeconds, departure),
            TrainStopRole.Destination => (arrival, arrival + endpointSeconds),
            _ => (arrival, departure)
        };
    }

    private static ValidationFinding Finding(string rule, string businessObject, string expected, string actual,
        double? violation, string source, string detail) =>
        new(rule, "RESOURCE", "VIOLATION", businessObject, source, expected, actual, violation, source, detail);
}
