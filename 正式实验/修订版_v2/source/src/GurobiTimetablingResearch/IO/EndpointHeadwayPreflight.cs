using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.Optimization;

namespace GurobiTimetablingResearch.IO;

public sealed partial class NormalizedDatasetLoader
{
    /// <summary>Rejects a one-sided endpoint-pair entry before the solver consumes an instance.</summary>
    /// <param name="instance">Loaded original input with permanent endpoint route/track restrictions.</param>
    /// <exception cref="InvalidDataException">Exactly one direction is recorded for eligible terminal and origin routes on a common track.</exception>
    static partial void ValidateSolverEndpointHeadways(TimetablingInstance instance)
    {
        Dictionary<(int TerminalRoute, int OriginRoute), string> issues = [];
        var endpoints = instance.Trains.SelectMany(train => train.OrderedStops
            .Where(stop => stop.StopRole is TrainStopRole.Origin or TrainStopRole.Destination)
            .Where(stop => stop.StopRequirement != StopRequirement.MustPass)
            .Select(stop => StationLevelMicroFeasibilitySlave.BuildRequirementForMode(instance, train, stop, true, 0, 0)));
        foreach (var station in endpoints.GroupBy(visit => visit.StationName, StringComparer.OrdinalIgnoreCase))
        {
            var terminalRoutes = CandidateRoutes(station, TrainStopRole.Destination);
            var originRoutes = CandidateRoutes(station, TrainStopRole.Origin);
            foreach (var pair in terminalRoutes.Join(originRoutes, terminal => terminal.Route.TrackName,
                         origin => origin.Route.TrackName, (terminal, origin) => (terminal, origin), StringComparer.OrdinalIgnoreCase))
            {
                if (pair.terminal.TrainIndex == pair.origin.TrainIndex) continue;
                RouteRecord terminal = pair.terminal.Route;
                RouteRecord origin = pair.origin.Route;
                if (issues.ContainsKey((terminal.RouteId, origin.RouteId))) continue;
                bool hasTerminalFirst = instance.TryGetRouteHeadwayRule(terminal.RouteId, origin.RouteId, out var terminalFirst);
                bool hasOriginFirst = instance.TryGetRouteHeadwayRule(origin.RouteId, terminal.RouteId, out var originFirst);
                if (hasTerminalFirst == hasOriginFirst) continue;
                string forward = hasTerminalFirst ? $"{terminalFirst!.MinHeadwaySeconds}s" : "missing";
                string reverse = hasOriginFirst ? $"{originFirst!.MinHeadwaySeconds}s" : "missing";
                issues.Add((terminal.RouteId, origin.RouteId),
                    $"station={station.Key}, track={terminal.TrackName}, terminalRoute={terminal.RouteId}, originRoute={origin.RouteId}, " +
                    $"间隔时间.csv: {terminal.RouteId}->{origin.RouteId}={forward}, {origin.RouteId}->{terminal.RouteId}={reverse}");
            }
        }
        if (issues.Count > 0)
            throw new InvalidDataException("ENDPOINT_HEADWAY_DIRECTION_MISSING" + Environment.NewLine +
                string.Join(Environment.NewLine, issues.OrderBy(pair => pair.Key.TerminalRoute)
                    .ThenBy(pair => pair.Key.OriginRoute).Select(pair => pair.Value)));
    }

    /// <summary>Enumerates endpoint routes available after all permanent route/track-domain restrictions.</summary>
    /// <param name="visits">Visits attached to one station.</param>
    /// <param name="role">Terminal or origin role whose actual incoming or outgoing route is required.</param>
    /// <returns>Distinct train/route alternatives usable in stopping mode at the selected endpoint.</returns>
    private static IEnumerable<(int TrainIndex, RouteRecord Route)> CandidateRoutes(
        IEnumerable<StationMicroRequirement> visits, TrainStopRole role)
    {
        return visits.Where(visit => visit.StopRole == role)
            .SelectMany(visit => (role == TrainStopRole.Destination ? visit.IncomingRoutes : visit.OutgoingRoutes)
                .Where(route => visit.FeasibleTracks.Contains(route.TrackName, StringComparer.OrdinalIgnoreCase))
                .Select(route => (visit.TrainIndex, route))).Distinct();
    }
}
