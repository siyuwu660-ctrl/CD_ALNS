namespace GurobiTimetablingResearch.Optimization;

/// <summary>The selected physical order of two visits sharing a station track.</summary>
/// <param name="StationId">Station business identifier from the selected routes.</param>
/// <param name="TrackId">Station-local track identifier.</param>
/// <param name="LeadingStopId">Visit that clears the track first.</param>
/// <param name="FollowingStopId">Visit that occupies it next in this pair.</param>
public sealed record TrackOrderWitness(string StationId, string TrackId, string LeadingStopId, string FollowingStopId);

/// <summary>Indexes physical order evidence by the two visits and verifies its station and track on lookup.</summary>
internal sealed class TrackOrderIndex
{
    private readonly Dictionary<(string First, string Second), TrackOrderWitness> _orders = new();
    internal List<string> Errors { get; } = [];

    /// <summary>Indexes supplied records and reports malformed or repeated pairs without overwriting evidence.</summary>
    /// <param name="orders">Saved physical decisions, or null for a legacy snapshot.</param>
    internal TrackOrderIndex(IReadOnlyList<TrackOrderWitness>? orders)
    {
        foreach (var entry in orders ?? [])
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.StationId) || string.IsNullOrWhiteSpace(entry.TrackId) ||
                string.IsNullOrWhiteSpace(entry.LeadingStopId) || string.IsNullOrWhiteSpace(entry.FollowingStopId) ||
                string.Equals(entry.LeadingStopId, entry.FollowingStopId, StringComparison.OrdinalIgnoreCase))
            {
                Errors.Add($"Malformed physical track order: {entry}");
                continue;
            }
            if (!_orders.TryAdd(Key(entry.LeadingStopId, entry.FollowingStopId), entry))
                Errors.Add($"Duplicate physical track order: {entry}");
        }
    }

    /// <summary>Returns the recorded direction for the selected station, track and pair of visits.</summary>
    /// <returns>None if the selected allocation contains no matching order witness.</returns>
    internal SelectedRouteEventOrder Find(string station, string track, string first, string second)
    {
        if (!_orders.TryGetValue(Key(first, second), out var entry) ||
            !string.Equals(station, entry.StationId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(track, entry.TrackId, StringComparison.OrdinalIgnoreCase)) return SelectedRouteEventOrder.None;
        return string.Equals(first, entry.LeadingStopId, StringComparison.OrdinalIgnoreCase)
            ? SelectedRouteEventOrder.FirstBeforeSecond : SelectedRouteEventOrder.SecondBeforeFirst;
    }

    private static (string First, string Second) Key(string first, string second) =>
        string.Compare(first, second, StringComparison.OrdinalIgnoreCase) < 0
            ? (first.ToUpperInvariant(), second.ToUpperInvariant()) : (second.ToUpperInvariant(), first.ToUpperInvariant());
}
