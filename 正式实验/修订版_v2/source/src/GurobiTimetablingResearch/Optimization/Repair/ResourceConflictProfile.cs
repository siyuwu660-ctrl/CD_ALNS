using System.Security.Cryptography;
using System.Text.Json;
using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

internal sealed record ResourcePairConflict(string StationName,string FirstStopId,string SecondStopId,double Seconds, bool IncompatibleOrder = false);

/// <summary>Fixed-clock resource evaluation and dependencies for one station.</summary>
internal sealed record ResourceStationProfile(string StationName,string Identity,MicroSolveStatus Status,
    IReadOnlyList<StationRouteTrackAlternative> Assignments,IReadOnlyList<ResourcePairConflict> Conflicts,
    IReadOnlyList<string> CoreStopIds)
{
    /// <summary>Stable signature of the station's visit clocks and stop decisions.</summary>
    internal string ClockAndStopIdentity { get; init; } = string.Empty;

    /// <summary>Both possible precedence-key orientations for same-side sections in the ordinary alternative domains.</summary>
    internal IReadOnlyList<string> SectionOrderKeyCandidates { get; init; } = [];

    /// <summary>Whether the result and search guidance were completed without hitting a limit.</summary>
    internal bool Reusable { get; init; }
}

/// <summary>Resource search guidance for the profiled stations of a single timetable instance.</summary>
internal sealed record ResourceConflictProfile(IReadOnlyDictionary<string,ResourceStationProfile> Stations,
    IReadOnlyList<ResourcePairConflict> Conflicts,double ViolationSeconds,int UnknownStations,bool Complete)
{
    /// <summary>Number of evaluated stations reused from the immediately supplied profile.</summary>
    internal int StationCacheHits { get; init; }

    /// <summary>Number of evaluated stations computed by this call.</summary>
    internal int StationCacheMisses => Stations.Count - StationCacheHits;

    /// <summary>Instance owning the static route, track and headway data of the cached stations.</summary>
    internal TimetablingInstance? Instance { get; init; }
    internal int EndpointOccupationSeconds { get; init; }
}

internal static class ResourceConflictProfiler
{
    /// <summary>Evaluates fixed-clock resource conflicts and reuses completed stations with identical local inputs.</summary>
    /// <param name="instance">Instance providing the immutable route, track and headway data.</param>
    /// <param name="snapshot">Candidate station clocks, stop decisions, section orders and physical track orders.</param>
    /// <param name="remaining">Remaining overall profiling time in seconds.</param>
    /// <param name="previous">Previous evaluation for the same instance, or null to evaluate all stations afresh.</param>
    /// <param name="preferred">Optional resource choices supplied by a repair for the candidate timetable.</param>
    /// <returns>Station results and deterministic conflict guidance for the stations reached within the budget.</returns>
    internal static ResourceConflictProfile Evaluate(TimetablingInstance instance,MasterSolutionSnapshot snapshot,
        Func<double> remaining,ResourceConflictProfile? previous=null,IReadOnlyList<LocalMicroRepairSelectedAlternative>? preferred=null,
        int endpointOccupationSeconds=StationEndpointOccupationPolicy.DefaultSeconds)
    {
        Dictionary<string,ResourceStationProfile> stations=new(StringComparer.OrdinalIgnoreCase);
        var trainById=instance.Trains.ToDictionary(t=>t.TrainIndex);
        var groups=instance.TrainStops.GroupBy(s=>s.StationName,StringComparer.OrdinalIgnoreCase).ToArray();
        _ = StationEndpointOccupationPolicy.ResolveSavedSeconds(snapshot.EndpointOccupationSeconds, endpointOccupationSeconds);
        var previousStations = ReferenceEquals(previous?.Instance, instance) && previous?.EndpointOccupationSeconds == endpointOccupationSeconds
            ? previous?.Stations : null;
        var ordersByStation = (snapshot.TrackOrders ?? []).Where(order => !string.IsNullOrWhiteSpace(order?.StationId))
            .ToLookup(order => order.StationId, StringComparer.OrdinalIgnoreCase);
        var choicesByStation = preferred?.ToLookup(choice => choice.StationName, StringComparer.OrdinalIgnoreCase);
        int cacheHits = 0;
        foreach(var group in groups)
        {
            if(remaining()<=0) break;
            string clockAndStopIdentity = Hash(group.OrderBy(stop => stop.StopId, StringComparer.Ordinal).Select(stop => new
            {
                stop.StopId,
                Arrival = snapshot.ArrivalSecondsByStopId[stop.StopId],
                Departure = snapshot.DepartureSecondsByStopId[stop.StopId],
                IsStop = snapshot.StopByStopId[stop.StopId] == 1
            }));
            ResourceStationProfile? cached = previousStations?.GetValueOrDefault(group.Key);
            StationAssignmentRequirement[]? assignmentRequirements = null;
            List<StationRouteTrackAlternative>[]? domains = null;
            IReadOnlyList<string> sectionKeyCandidates;
            if (cached?.ClockAndStopIdentity == clockAndStopIdentity)
            {
                sectionKeyCandidates = cached.SectionOrderKeyCandidates;
            }
            else
            {
                assignmentRequirements = BuildStationRequirements(instance, snapshot, group, trainById, endpointOccupationSeconds);
                domains = assignmentRequirements.Select(StationRouteTrackAssignmentSolver.BuildAlternatives).ToArray();
                sectionKeyCandidates = CollectSectionOrderKeys(domains);
            }

            Dictionary<string, int> sectionOrders = new(StringComparer.Ordinal);
            foreach (string key in sectionKeyCandidates)
            {
                if (snapshot.SectionPrecedenceByKey.TryGetValue(key, out int value))
                    sectionOrders.Add(key, value);
            }

            var physical = ordersByStation[group.Key].ToArray();
            var resourceChoices = choicesByStation?[group.Key].OrderBy(choice => choice.RequirementId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(choice => choice.TrainIndex).ThenBy(choice => choice.TrackName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(choice => choice.IncomingRouteId).ThenBy(choice => choice.OutgoingRouteId).ThenBy(choice => choice.IsStop)
                .ToArray() ?? [];
            string identity = Hash(new
            {
                clockAndStopIdentity, sectionOrders,
                TrackOrders = physical.OrderBy(item => TrackPair(item).First, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => TrackPair(item).Second, StringComparer.OrdinalIgnoreCase),
                resourceChoices
            });
            if (cached is { Reusable: true } && cached.Status != MicroSolveStatus.Unknown && cached.Identity == identity)
            {
                stations.Add(group.Key, cached);
                cacheHits++;
                continue;
            }

            assignmentRequirements ??= BuildStationRequirements(instance, snapshot, group, trainById, endpointOccupationSeconds);
            var trackIndex = new TrackOrderIndex(physical);
            assignmentRequirements = assignmentRequirements.Select(requirement => requirement with
            {
                SectionOrders = sectionOrders,
                TrackOrders = trackIndex
            }).ToArray();
            if (domains is null)
            {
                domains = assignmentRequirements.Select(StationRouteTrackAssignmentSolver.BuildAlternatives).ToArray();
            }
            else
            {
                foreach (var domain in domains)
                {
                    for (int choiceIndex = 0; choiceIndex < domain.Count; choiceIndex++)
                        domain[choiceIndex] = domain[choiceIndex] with { SectionOrders = sectionOrders, TrackOrders = trackIndex };
                }
            }
            if(domains.Any(d=>d.Count==0))
            {
                stations.Add(group.Key, WithCacheMetadata(new(group.Key,identity,MicroSolveStatus.ProvenInfeasible,[],[],
                    assignmentRequirements.Where((_,i)=>domains[i].Count==0).Select(r=>r.RequirementId).ToArray())));
                continue;
            }
            int? Headway(int a,int b)=>instance.TryGetRouteHeadwayRule(a,b,out var rule)?rule!.MinHeadwaySeconds:null;
            StationRouteTrackAlternative[]? proposed=null;
            if(resourceChoices.Length==assignmentRequirements.Length && resourceChoices.Select(c=>c.RequirementId).Distinct(StringComparer.OrdinalIgnoreCase).Count()==assignmentRequirements.Length)
            {
                var choices=resourceChoices.ToDictionary(c=>c.RequirementId,StringComparer.OrdinalIgnoreCase);
                var matched=domains.Select(d=>d.FirstOrDefault(a=>choices.TryGetValue(a.RequirementId,out var c) &&
                    c.TrainIndex==a.TrainIndex && c.IsStop==a.IsStop && c.TrackName.Equals(a.TrackName,StringComparison.OrdinalIgnoreCase) &&
                    c.IncomingRouteId==a.IncomingRoute?.RouteId && c.OutgoingRouteId==a.OutgoingRoute?.RouteId)).ToArray();
                if(matched.All(a=>a is not null)) proposed=matched.Select(a=>a!).ToArray();
            }
            StationRouteTrackAssignmentResult? fixedResult=null;
            if(proposed is not null)
            {
                var fixedRequirements=assignmentRequirements.Select(r=>{
                    var a=proposed.First(a=>a.RequirementId==r.RequirementId);
                    return r with { FeasibleTracks=[a.TrackName],IncomingRoutes=a.IncomingRoute is null?[]:[a.IncomingRoute],
                        OutgoingRoutes=a.OutgoingRoute is null?[]:[a.OutgoingRoute] };
                }).ToArray();
                fixedResult=StationRouteTrackAssignmentSolver.Solve(fixedRequirements,Headway,
                    new(250_000,TimeSpan.FromSeconds(Math.Max(.001,Math.Min(2,remaining())))));
            }
            var exact=fixedResult?.IsFeasible==true?fixedResult:StationRouteTrackAssignmentSolver.Solve(assignmentRequirements,Headway,
                new(250_000,TimeSpan.FromSeconds(Math.Max(.001,Math.Min(2,remaining())))));
            StationRouteTrackAlternative[] selected;
            if(exact.IsFeasible) selected=exact.SelectedAlternatives.OrderBy(a=>a.TrainIndex).ToArray();
            else
            {
                // Deterministic coordinate descent gives a comparable search score, not a bound.
                selected=domains.Select(d=>d[0]).ToArray();
                for(int pass=0;pass<12 && remaining()>0;pass++)
                {
                    bool changed=false;
                    for(int i=0;i<domains.Length;i++)
                    {
                        var best=selected[i];double bestCost=Cost(best,i);
                        foreach(var alternative in domains[i])
                        {
                            double cost=Cost(alternative,i);
                            if(cost<bestCost-1e-6) { best=alternative;bestCost=cost; }
                        }
                        if(!Equals(best,selected[i])) { selected[i]=best;changed=true; }
                    }
                    if(!changed) break;
                }
                double Cost(StationRouteTrackAlternative value,int index)=>selected.Where((_,j)=>j!=index).Sum(other=>PairCost(value,other,Headway));
            }
            // A partial-slack MIP result is search guidance only. Validate its domain and
            // evaluate every pair; never promote it to feasible just because its score is small.
            double Total(StationRouteTrackAlternative[] a)
            {
                double value=0;for(int i=0;i<a.Length;i++) for(int j=i+1;j<a.Length;j++) value+=PairCost(a[i],a[j],Headway);
                return value;
            }
            if(!exact.IsFeasible && proposed is not null && Total(proposed)<Total(selected)-1e-6) selected=proposed;
            List<ResourcePairConflict> conflicts=[];
            for(int a=0;a<selected.Length;a++) for(int b=a+1;b<selected.Length;b++)
            {
                double cost = StationRouteTrackAssignmentSolver.PairViolation(selected[a], selected[b], Headway, out bool incompatibleOrder);
                if (incompatibleOrder || cost > TimetableTimePolicy.NumericToleranceSeconds)
                    conflicts.Add(new(group.Key, selected[a].RequirementId, selected[b].RequirementId, cost, incompatibleOrder));
            }
            bool searchCompleted = fixedResult?.Status != MicroSolveStatus.Unknown &&
                exact.InfeasibleCore?.MinimalityStatus != StationCoreMinimalityStatus.NonMinimalUnknown;
            stations.Add(group.Key, WithCacheMetadata(new(group.Key, identity, exact.Status, selected, conflicts,
                exact.InfeasibleCore?.RequirementIds ?? []), searchCompleted));

            /// <summary>Attaches the local input signature and disallows reuse if any station computation hit its limit.</summary>
            /// <param name="profile">The evaluated station status, assignments and conflicts.</param>
            /// <param name="searchCompleted">Whether all attempted assignment searches completed within their limits.</param>
            /// <returns>The station profile with its cache metadata.</returns>
            ResourceStationProfile WithCacheMetadata(ResourceStationProfile profile, bool searchCompleted = true) => profile with
            {
                ClockAndStopIdentity = clockAndStopIdentity,
                SectionOrderKeyCandidates = sectionKeyCandidates,
                Reusable = searchCompleted && profile.Status != MicroSolveStatus.Unknown && remaining() > 0
            };
        }
        var all=stations.Values.SelectMany(s=>s.Conflicts).ToArray();
        int unknown=groups.Length-stations.Count+stations.Values.Count(s=>s.Status==MicroSolveStatus.Unknown);
        // Empty route domains contribute a finite search penalty.
        double missing=stations.Values.Where(s=>s.Assignments.Count==0).Sum(s=>s.CoreStopIds.Count*86400.0);
        return new(stations,all,all.Sum(c=>c.Seconds)+missing,unknown,stations.Count==groups.Length && remaining()>0)
        {
            Instance = instance,
            StationCacheHits = cacheHits,
            EndpointOccupationSeconds = endpointOccupationSeconds
        };
    }

    /// <summary>Builds the ordinary mode-specific route and track domains for a station's current visits.</summary>
    /// <param name="instance">Instance with the static resource domains.</param>
    /// <param name="snapshot">Current arrival, departure and stop decisions.</param>
    /// <param name="stops">The station's visits in instance order.</param>
    /// <param name="trainById">Train lookup used to resolve the outgoing section from the next visit.</param>
    /// <returns>Assignment requirements without snapshot order state.</returns>
    private static StationAssignmentRequirement[] BuildStationRequirements(TimetablingInstance instance, MasterSolutionSnapshot snapshot,
        IEnumerable<TrainStopRecord> stops, IReadOnlyDictionary<int, TrainRecord> trainById, int endpointOccupationSeconds) =>
        stops.Select(stop => AssignmentRequirement(StationLevelMicroFeasibilitySlave.BuildRequirementForMode(
            instance, trainById[stop.TrainIndex], stop, snapshot.StopByStopId[stop.StopId] == 1,
            snapshot.ArrivalSecondsByStopId[stop.StopId], snapshot.DepartureSecondsByStopId[stop.StopId]), endpointOccupationSeconds)).ToArray();

    /// <summary>Finds the precedence keys the selected alternatives could query for same-side shared sections.</summary>
    /// <param name="domains">Ordinary station alternatives after route and track filtering.</param>
    /// <returns>Both lookup orientations, including candidates whose key is currently absent from the snapshot.</returns>
    private static string[] CollectSectionOrderKeys(IReadOnlyList<List<StationRouteTrackAlternative>> domains)
    {
        HashSet<string> keys = new(StringComparer.Ordinal);
        AddSharedKeys(choice => choice.IncomingRoute);
        AddSharedKeys(choice => choice.OutgoingRoute);
        return keys.Order(StringComparer.Ordinal).ToArray();

        /// <summary>Collects lookup keys for one route side for pairs of distinct trains.</summary>
        /// <param name="selectRoute">Selects the incoming or outgoing route of an ordinary alternative.</param>
        void AddSharedKeys(Func<StationRouteTrackAlternative, RouteRecord?> selectRoute)
        {
            var stationSections = domains.SelectMany(domain => domain)
                .Select(choice => (choice.TrainIndex, SectionName: selectRoute(choice)?.SectionName))
                .Where(visit => !string.IsNullOrEmpty(visit.SectionName)).Distinct()
                .GroupBy(visit => visit.SectionName!, StringComparer.OrdinalIgnoreCase);
            foreach (var section in stationSections)
            {
                int[] trains = section.Select(visit => visit.TrainIndex).Distinct().ToArray();
                foreach (var visit in section)
                foreach (int otherTrain in trains)
                {
                    if (visit.TrainIndex == otherTrain) continue;
                    keys.Add(BasicMilpModelBuilder.BuildSectionPrecedenceKey(visit.SectionName!, visit.TrainIndex, otherTrain));
                    keys.Add(BasicMilpModelBuilder.BuildSectionPrecedenceKey(visit.SectionName!, otherTrain, visit.TrainIndex));
                }
            }
        }
    }

    /// <summary>Canonicalizes a witness pair for ordering while preserving input precedence among duplicates.</summary>
    /// <param name="order">A physical track order witness.</param>
    /// <returns>The undirected pair in ordinal case-insensitive order.</returns>
    private static (string First, string Second) TrackPair(TrackOrderWitness order) =>
        string.Compare(order.LeadingStopId, order.FollowingStopId, StringComparison.OrdinalIgnoreCase) <= 0
            ? (order.LeadingStopId, order.FollowingStopId) : (order.FollowingStopId, order.LeadingStopId);

    /// <summary>Hashes the structured local inputs without relying on separators in business identifiers.</summary>
    /// <typeparam name="T">The structured input type.</typeparam>
    /// <param name="data">A deterministic representation of a station's dependency values.</param>
    /// <returns>A hexadecimal SHA-256 identity.</returns>
    private static string Hash<T>(T data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    internal static StationAssignmentRequirement AssignmentRequirement(StationMicroRequirement requirement,
        int endpointOccupationSeconds=StationEndpointOccupationPolicy.DefaultSeconds)
    {
        var occupation=StationEndpointOccupationPolicy.Resolve(requirement.StopRole,requirement.IsStop,
            requirement.ArrivalSeconds,requirement.DepartureSeconds,endpointOccupationSeconds,0,86400);
        return new(requirement.StopId,requirement.TrainIndex,requirement.IsStop,requirement.ArrivalSeconds,
            requirement.DepartureSeconds,occupation.StartSeconds,occupation.EndSeconds,requirement.IncomingRoutes,
            requirement.OutgoingRoutes,requirement.FeasibleTracks);
    }

    internal static double PairCost(StationRouteTrackAlternative a,StationRouteTrackAlternative b,Func<int,int,int?> headway)
        => StationRouteTrackAssignmentSolver.PairViolation(a, b, headway, out _);
}
