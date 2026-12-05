using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

/// <summary>Builds a size-tiered neighborhood using a uniform train sample instead of conflict or tight-arc rankings.</summary>
internal static class RandomTrainNeighborhood
{
    /// <summary>Samples trains without replacement and retains the normal time, mode and quota release caps.</summary>
    /// <param name="instance">Complete normalized train and visit domains.</param>
    /// <param name="snapshot">Current candidate used by quota support after sampling.</param>
    /// <param name="seed">Run seed.</param>
    /// <param name="round">Search round used in the random stream.</param>
    /// <param name="action">Local repair type and size tier.</param>
    /// <param name="quality">Whether the search already has a strict joint timetable.</param>
    /// <param name="radiusCap">Additional feasibility-phase limit on time movements.</param>
    /// <param name="remaining">Remaining neighborhood construction time in seconds.</param>
    /// <returns>Release scope confined to the sampled train set.</returns>
    internal static ResourceNeighborhood Build(TimetablingInstance instance, MasterSolutionSnapshot snapshot, int seed, int round,
        ResourceAlnsAction action, bool quality, double? radiusCap, Func<double>? remaining)
    {
        int tier = action.Scale - 1;
        int trainLimit = new[] { 12, 20, 32 }[tier];
        if (action.Operator == ResourceAlnsOperator.Boundary) trainLimit = Math.Min(32, trainLimit + new[] { 2, 4, 6 }[tier]);
        int stopCap = action.Operator == ResourceAlnsOperator.Quota ? new[] { 32, 48, 64 }[tier] : 64;
        int depth = new[] { 2, 4, quality && action.Operator != ResourceAlnsOperator.Boundary ? 8 : int.MaxValue }[tier];
        bool timeOnly = action.Operator == ResourceAlnsOperator.Time;
        bool releaseModes = action.Operator != ResourceAlnsOperator.Legacy || !quality || round % 2 == 0;
        var trains = instance.Trains.OrderBy(train => train.TrainIndex).ToArray();
        var random = new Random(ResourceLnsRunner.FeasibilityNativeSeed(seed, round));
        int count = Math.Min(trainLimit, trains.Length);
        var seeds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var freeTimes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sampledTrains = new HashSet<int>();
        for (int index = 0; index < count; index++)
        {
            if (remaining?.Invoke() <= 0) throw new TimeoutException("Random train construction budget expired.");
            int chosen = random.Next(index, trains.Length);
            (trains[index], trains[chosen]) = (trains[chosen], trains[index]);
            var train = trains[index];
            sampledTrains.Add(train.TrainIndex);
            int visit = random.Next(train.OrderedStops.Count);
            seeds.Add(train.OrderedStops[visit].StopId);
            int first = Math.Max(0, visit - depth);
            int last = depth == int.MaxValue ? train.OrderedStops.Count - 1 : Math.Min(train.OrderedStops.Count - 1, visit + depth);
            freeTimes.UnionWith(train.OrderedStops.Skip(first).Take(last - first + 1).Select(stop => stop.StopId));
        }

        var domains = StructuralStopDomains.Build(instance);
        var freeStops = timeOnly || !releaseModes ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) :
            seeds.Where(id => domains[id].Lower == 0 && domains[id].Upper == 1).Take(stopCap).ToHashSet(StringComparer.OrdinalIgnoreCase);
        QuotaDependencyExpansion? support = null;
        if (releaseModes)
        {
            support = QuotaAblation.Expand(instance, snapshot, seeds, stopCap, trainLimit, remaining, control: false, allowedTrains: sampledTrains);
            if (!timeOnly) freeStops.UnionWith(support.FreeStopIds);
            freeTimes.UnionWith(support.FreeTimeStopIds);
        }

        double? radius = new double?[] { 600, 1800, null }[tier];
        if (radiusCap is double cap) radius = Math.Min(radius ?? cap, cap);
        return new(seeds, freeTimes, freeStops, timeOnly || !releaseModes ? 0 : new[] { 4, 8, 12 }[tier],
            radius,
            FreeSectionOrderKeys: timeOnly ? new HashSet<string>() : null,
            FreeStationOrderKeys: timeOnly ? new HashSet<string>() : null,
            QuotaExpansions: support is null ? [] : [support]);
    }
}
