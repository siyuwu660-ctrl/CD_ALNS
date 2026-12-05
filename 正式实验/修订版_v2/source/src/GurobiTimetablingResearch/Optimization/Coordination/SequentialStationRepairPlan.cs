using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

/// <summary>A directed difference of two physical event or occupation clocks.</summary>
internal readonly record struct SequentialSeparation(
    string LeadingStopId, bool LeadingArrival, int LeadingOffset,
    string FollowingStopId, bool FollowingArrival, int FollowingOffset, int HeadwaySeconds);

/// <summary>Builds soft rows from legal selected visit alternatives and the two fixed section orders.</summary>
internal sealed record SequentialStationRepairPlan(IReadOnlyList<SequentialSeparation> Separations, int IncompatibleTrackPairs)
{
    /// <summary>Improves the station guidance by preferring compatible, recorded directional pairs.</summary>
    /// <param name="instance">Original route, track and headway data.</param>
    /// <param name="snapshot">Current timetable with the initial section orders.</param>
    /// <param name="profile">Exact station classifications and minimum-conflict guidance.</param>
    /// <param name="endpointOccupationSeconds">Configured origin preparation and destination storage duration.</param>
    /// <param name="remaining">Reports the remaining overall budget in seconds.</param>
    /// <returns>Directed rows for the selected station assignments and the count of incompatible track pairs.</returns>
    internal static SequentialStationRepairPlan Build(TimetablingInstance instance, MasterSolutionSnapshot snapshot,
        ResourceConflictProfile profile, int endpointOccupationSeconds, Func<double> remaining)
    {
        var trains = instance.Trains.ToDictionary(train => train.TrainIndex);
        var stops = instance.TrainStops.ToDictionary(stop => stop.StopId, StringComparer.OrdinalIgnoreCase);
        List<SequentialSeparation> rows = [];
        int incompatiblePairs = 0;
        foreach (ResourceStationProfile station in profile.Stations.Values)
        {
            if (remaining() <= 0) break;
            var choices = station.Assignments.OrderBy(assignment => assignment.TrainIndex)
                .ThenBy(assignment => assignment.RequirementId, StringComparer.Ordinal).ToArray();
            if (station.Status != MicroSolveStatus.Feasible)
            {
                for (int index = 0; index < choices.Length && remaining() > 0; index++)
                {
                    var incumbent = choices[index];
                    var stop = stops[incumbent.RequirementId];
                    var requirement = ResourceConflictProfiler.AssignmentRequirement(
                        StationLevelMicroFeasibilitySlave.BuildRequirementForMode(instance, trains[stop.TrainIndex],
                            stop, incumbent.IsStop, incumbent.ArrivalSeconds, incumbent.DepartureSeconds),
                        endpointOccupationSeconds);
                    var best = Score(incumbent, index);
                    foreach (var alternative in StationRouteTrackAssignmentSolver.BuildAlternatives(requirement))
                    {
                        var score = Score(alternative, index);
                        if (score.CompareTo(best) >= 0) continue;
                        choices[index] = alternative;
                        best = score;
                    }
                }
            }

            for (int firstIndex = 0; firstIndex < choices.Length && remaining() > 0; firstIndex++)
            for (int secondIndex = firstIndex + 1; secondIndex < choices.Length; secondIndex++)
            {
                var pair = BuildPair(instance, snapshot, stops, choices[firstIndex], choices[secondIndex],
                    endpointOccupationSeconds);
                incompatiblePairs += pair.IncompatibleTrackPairs;
                rows.AddRange(pair.Separations);
            }

            /// <summary>Scores a legal replacement against the other selected visits at this station.</summary>
            /// <param name="alternative">Proposed route and track combination for one visit.</param>
            /// <param name="index">Position of this visit in train order.</param>
            /// <returns>Lexicographic score of order incompatibilities, missing records and temporal deficits.</returns>
            (int Incompatible, int Missing, double Deficit) Score(StationRouteTrackAlternative alternative, int index)
            {
                int incompatible = 0, missing = 0;
                double deficit = 0;
                for (int peer = 0; peer < choices.Length; peer++)
                {
                    if (index == peer) continue;
                    var pair = index < peer
                        ? BuildPair(instance, snapshot, stops, alternative, choices[peer], endpointOccupationSeconds)
                        : BuildPair(instance, snapshot, stops, choices[peer], alternative, endpointOccupationSeconds);
                    incompatible += pair.IncompatibleTrackPairs;
                    missing += pair.Missing;
                    deficit += pair.Deficit;
                }

                return (incompatible, missing, deficit);
            }
        }

        return new(rows, incompatiblePairs);
    }

    /// <summary>Creates the soft physical occupation and recorded route rows for one sorted visit pair.</summary>
    /// <param name="instance">Instance supplying the directed route headway table.</param>
    /// <param name="snapshot">Current timetable and fixed section orders.</param>
    /// <param name="stops">Visit metadata indexed by visit identifier.</param>
    /// <param name="first">Selected alternative of the lower-index visit.</param>
    /// <param name="second">Selected alternative of the higher-index visit.</param>
    /// <param name="endpointOccupationSeconds">Configured endpoint occupation duration.</param>
    /// <returns>Rows and metrics for physical direction compatibility and currently violated separation.</returns>
    private static PairPlan BuildPair(TimetablingInstance instance, MasterSolutionSnapshot snapshot,
        IReadOnlyDictionary<string, TrainStopRecord> stops, StationRouteTrackAlternative first,
        StationRouteTrackAlternative second, int endpointOccupationSeconds)
    {
        const SelectedRouteEventOrder none = SelectedRouteEventOrder.None;
        const SelectedRouteEventOrder forward = SelectedRouteEventOrder.FirstBeforeSecond;
        if (first.TrainIndex == second.TrainIndex) return new([], 0, 0, 0);

        bool sameTrack = first.TrackName.Equals(second.TrackName, StringComparison.OrdinalIgnoreCase);
        var incoming = StationVisitOrder.Section(snapshot.SectionPrecedenceByKey, first.TrainIndex, second.TrainIndex,
            first.IncomingRoute?.SectionName, second.IncomingRoute?.SectionName);
        var outgoing = StationVisitOrder.Section(snapshot.SectionPrecedenceByKey, first.TrainIndex, second.TrainIndex,
            first.OutgoingRoute?.SectionName, second.OutgoingRoute?.SectionName);
        if (sameTrack && incoming != none && outgoing != none && incoming != outgoing)
        {
            // Only a different-track assignment can support this overtaking pair.
            return new([], 1, 0, 0);
        }

        List<SequentialSeparation> rows = [];
        int missing = 0;
        double deficit = 0;
        SelectedRouteEventOrder track = none;
        if (sameTrack)
        {
            var physical = StationVisitOrder.Resolve(true, first.OccupationStartSeconds, first.OccupationEndSeconds,
                second.OccupationStartSeconds, second.OccupationEndSeconds, incoming, outgoing);
            track = incoming != none ? incoming : outgoing != none ? outgoing : physical.Track;
            if (track == SelectedRouteEventOrder.UnwitnessedTrackTie)
                track = TimeOrder(first.OccupationStartSeconds, second.OccupationStartSeconds);
            if (track == forward)
                Add(Occupation(first, start: false), Occupation(second, start: true), 0);
            else
                Add(Occupation(second, start: false), Occupation(first, start: true), 0);
        }

        AddRoute(first.IncomingRoute, second.IncomingRoute, firstArrival: true, secondArrival: true, incoming);
        AddRoute(first.IncomingRoute, second.OutgoingRoute, firstArrival: true, secondArrival: false, none);
        AddRoute(first.OutgoingRoute, second.IncomingRoute, firstArrival: false, secondArrival: true, none);
        AddRoute(first.OutgoingRoute, second.OutgoingRoute, firstArrival: false, secondArrival: false, outgoing);
        return new(rows, 0, missing, deficit);

        /// <summary>Adds a recorded ordered route separation, or scores its absence on a coupled direction.</summary>
        /// <param name="firstRoute">Original incoming or outgoing route of the first visit.</param>
        /// <param name="secondRoute">Original incoming or outgoing route of the second visit.</param>
        /// <param name="firstArrival">Whether the first event is an arrival.</param>
        /// <param name="secondArrival">Whether the second event is an arrival.</param>
        /// <param name="sectionOrder">Precedence on this shared section side, if applicable.</param>
        void AddRoute(RouteRecord? firstRoute, RouteRecord? secondRoute, bool firstArrival, bool secondArrival,
            SelectedRouteEventOrder sectionOrder)
        {
            if (firstRoute is null || secondRoute is null) return;
            var firstClock = new Clock(first, firstArrival);
            var secondClock = new Clock(second, secondArrival);
            var order = track != none ? track : sectionOrder != none ? sectionOrder :
                TimeOrder(firstClock.Seconds, secondClock.Seconds);
            int leadingRouteId = order == forward ? firstRoute.RouteId : secondRoute.RouteId;
            int followingRouteId = order == forward ? secondRoute.RouteId : firstRoute.RouteId;
            if (!instance.TryGetRouteHeadwayRule(leadingRouteId, followingRouteId, out var rule))
            {
                if (sameTrack || sectionOrder != none || instance.TryGetRouteHeadwayRule(followingRouteId, leadingRouteId, out _))
                    missing++;
                return;
            }

            if (order == forward) Add(firstClock, secondClock, rule!.MinHeadwaySeconds);
            else Add(secondClock, firstClock, rule!.MinHeadwaySeconds);
        }

        /// <summary>Maps a physical occupation endpoint to its native clock and fixed offset.</summary>
        /// <param name="visit">Selected route and track combination.</param>
        /// <param name="start">Whether to map the start or the end of occupation.</param>
        /// <returns>The underlying clock and its exact integral offset in seconds.</returns>
        Clock Occupation(StationRouteTrackAlternative visit, bool start) => stops[visit.RequirementId].StopRole switch
        {
            TrainStopRole.Origin => new(visit, false, start && visit.IsStop ? -endpointOccupationSeconds : 0),
            TrainStopRole.Destination => new(visit, true, !start && visit.IsStop ? endpointOccupationSeconds : 0),
            _ => new(visit, start || !visit.IsStop)
        };

        /// <summary>Stores a soft difference row and counts its positive temporal deficit at the current clocks.</summary>
        /// <param name="leading">Ordered leading clock.</param>
        /// <param name="following">Ordered following clock.</param>
        /// <param name="headway">Exact required separation in seconds.</param>
        void Add(Clock leading, Clock following, int headway)
        {
            rows.Add(new(leading.Visit.RequirementId, leading.Arrival, leading.Offset,
                following.Visit.RequirementId, following.Arrival, following.Offset, headway));
            double shortfall = headway + leading.Seconds - following.Seconds;
            if (shortfall > TimetableTimePolicy.NumericToleranceSeconds) deficit += shortfall;
        }
    }

    /// <summary>Orders two clocks in train order when their event times are numerically tied.</summary>
    /// <param name="first">Clock of the lower-index visit in seconds.</param>
    /// <param name="second">Clock of the higher-index visit in seconds.</param>
    /// <returns>The preferred orientation for the fixed repair row.</returns>
    private static SelectedRouteEventOrder TimeOrder(double first, double second) =>
        first <= second + TimetableTimePolicy.NumericToleranceSeconds
            ? SelectedRouteEventOrder.FirstBeforeSecond : SelectedRouteEventOrder.SecondBeforeFirst;

    private sealed record PairPlan(IReadOnlyList<SequentialSeparation> Separations, int IncompatibleTrackPairs,
        int Missing, double Deficit);

    private readonly record struct Clock(StationRouteTrackAlternative Visit, bool Arrival, int Offset = 0)
    {
        internal double Seconds => (Arrival ? Visit.ArrivalSeconds : Visit.DepartureSeconds) + Offset;
    }
}
