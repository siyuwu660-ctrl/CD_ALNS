using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

/// <summary>Locate joint feasibility repair by station, timetable clocks and train continuity.</summary>
internal static class ResourceProximityNeighborhood
{
    /// <summary>Rotate the anchor station and visit, then select nearby visits at the same station.</summary>
    /// <param name="instance">Visits on the input railway.</param>
    /// <param name="snapshot">Anchor timetable.</param>
    /// <param name="round">One-based round within joint feasibility search.</param>
    /// <returns>The anchor and up to five neighboring visits. Keep the closest visit when a station has at least two visits.</returns>
    internal static IReadOnlyList<string> SelectSeeds(TimetablingInstance instance, MasterSolutionSnapshot snapshot, int round)
    {
        var stations = instance.TrainStops.GroupBy(visit => visit.StationName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.Ordinal).ToArray();
        var visits = stations[(round - 1) % stations.Length]
            .OrderBy(visit => EventSeconds(visit, snapshot)).ThenBy(visit => visit.StopId, StringComparer.Ordinal).ToArray();
        var anchor = visits[((round - 1) / stations.Length) % visits.Length];
        double anchorSeconds = EventSeconds(anchor, snapshot);
        var near = visits.Where(visit => visit.StopId != anchor.StopId)
            .Select(visit => (visit.StopId, Distance: Math.Abs(EventSeconds(visit, snapshot) - anchorSeconds)))
            .OrderBy(visit => visit.Distance).ThenBy(visit => visit.StopId, StringComparer.Ordinal);
        return [anchor.StopId, .. near.Where((visit, rank) => rank == 0 || visit.Distance < 600).Take(5).Select(visit => visit.StopId)];
    }

    /// <summary>Build ordinary expansion links between adjacent time slots at a station and consecutive visits on a train path.</summary>
    /// <param name="instance">Railway visits grouped by train and station.</param>
    /// <param name="snapshot">Anchor timetable with physical clocks in seconds.</param>
    /// <param name="remaining">Remaining construction budget in seconds.</param>
    /// <returns>Undirected visit pairs for the existing bounded blocking action.</returns>
    /// <exception cref="TimeoutException">The construction budget expires.</exception>
    internal static IReadOnlyList<ResourceTightLink> BuildLinks(TimetablingInstance instance, MasterSolutionSnapshot snapshot,
        Func<double> remaining)
    {
        HashSet<ResourceTightLink> links = [];
        foreach (var train in instance.Trains)
            AddConsecutive(train.OrderedStops);
        foreach (var station in instance.TrainStops.GroupBy(visit => visit.StationName, StringComparer.OrdinalIgnoreCase))
            AddConsecutive(station.OrderBy(visit => EventSeconds(visit, snapshot)).ThenBy(visit => visit.StopId, StringComparer.Ordinal));
        return links.ToArray();

        /// <summary>Add successive visits from a train path or chronological station sequence.</summary>
        /// <param name="visits">Ordered visit sequence to link.</param>
        void AddConsecutive(IEnumerable<TrainStopRecord> visits)
        {
            if (remaining() <= 0) throw new TimeoutException("Proximity link deadline expired.");
            string? prior = null;
            foreach (var visit in visits)
            {
                if (prior is not null) ResourceTightSupport.AddLinks(links, [prior, visit.StopId]);
                prior = visit.StopId;
            }
        }
    }

    /// <summary>Get the departure clock at an origin and the arrival clock elsewhere.</summary>
    /// <param name="visit">Visit whose physical clock is requested.</param>
    /// <param name="snapshot">Anchor timetable.</param>
    /// <returns>The event time in seconds.</returns>
    private static double EventSeconds(TrainStopRecord visit, MasterSolutionSnapshot snapshot) =>
        (visit.StopRole == TrainStopRole.Origin ? snapshot.DepartureSecondsByStopId : snapshot.ArrivalSecondsByStopId)[visit.StopId];
}
