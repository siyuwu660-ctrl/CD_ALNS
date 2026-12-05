using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Gurobi;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C4;

/// <summary>Measures native model sizes in production CD-ALNS neighborhoods for the saved JH timetable.</summary>
internal static class JhGate
{
    /// <summary>Builds three conflict-driven JH models without starting Gurobi optimization.</summary>
    /// <param name="jhDataset">Read-only normalized JH data corresponding to the historical anchor.</param>
    /// <param name="jhSnapshot">Read-only archive copy of the JH timetable and resource assignments.</param>
    /// <param name="output">Revised-version artifact directory for construction measurements.</param>
    /// <exception cref="InvalidOperationException">An input identity, action or construction check fails.</exception>
    internal static void Run(string jhDataset, string jhSnapshot, string output)
    {
        const string expectedSnapshotSha256 = "6B79EB1B091D787E7E5B81284DFAA08BF6B55B388DEF322BB3A606525EBA9CAC";
        string snapshotSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(jhSnapshot)));
        Gate.Require(snapshotSha256 == expectedSnapshotSha256, "JH archive snapshot differs from the historical manifest.");
        var instance = new NormalizedDatasetLoader().Load(jhDataset);
        var snapshot = MasterSolutionSnapshotStore.Load(jhSnapshot, instance.Meta.InstanceName,
            instance.Trains.Select(train => train.TrainIndex).ToHashSet());
        var policy = ServiceWindowPolicy.Create(instance, new(true));
        const double profileBudgetSeconds = 90;
        var profileClock = Stopwatch.StartNew();
        var profile = ResourceConflictProfiler.Evaluate(instance, snapshot,
            () => profileBudgetSeconds - profileClock.Elapsed.TotalSeconds);
        profileClock.Stop();
        Gate.Require(profile.Complete, "JH resource conflict profile did not cover the full instance.");

        Directory.CreateDirectory(output);
        const double buildBudgetSeconds = 90;
        var templateClock = Stopwatch.StartNew();
        using var template = new ResourceMacroTemplate(instance, policy, snapshot,
            () => buildBudgetSeconds - templateClock.Elapsed.TotalSeconds);
        templateClock.Stop();
        var neighborhoods = new ResourceAlnsNeighborhood(instance);
        (ResourceAlnsOperator Operator, int Scale, int Round, int Stagnation)[] scenarios =
        [
            (ResourceAlnsOperator.Time, 1, 1, 0),
            (ResourceAlnsOperator.Boundary, 2, 4, 3),
            (ResourceAlnsOperator.Joint, 3, 9, 8)
        ];
        List<object> measurements = [];
        List<string> failed = [];
        foreach (var scenario in scenarios)
        {
            neighborhoods.FeasibilityRadiusCap = ResourceFeasibilitySearchMemory.RadiusCap(scenario.Stagnation);
            var action = new ResourceAlnsAction(scenario.Operator, scenario.Scale);
            var available = neighborhoods.Available(snapshot, profile, quality: false, round: scenario.Round, seconds: 60);
            Gate.Require(available.Contains(action),
                $"JH {action.Id} is unavailable in round {scenario.Round}. Available: {string.Join(", ", available.Select(item => item.Id))}.");
            var neighborhood = neighborhoods.Build(snapshot, profile, action, scenario.Round, stagnation: scenario.Stagnation);
            var stations = neighborhood.SeedStopIds.Concat(neighborhood.FreeTimeStopIds).Concat(neighborhood.FreeStopIds)
                .Select(stopId => instance.StopsById[stopId].StationName).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal).ToArray();
            var result = ResourceLocalSolver.Solve(template, snapshot, neighborhood, profile,
                new(buildBudgetSeconds, Path.Combine(output, $"jh_{action.Id}.log"),
                    BoundedAlnsConstruction: true) { BuildOnly = true });
            var size = result.BuildStats;
            bool built = result.Status == "LocalBuildOnly" && size is { NativeStatus: GRB.Status.LOADED, SolutionCount: 0 } &&
                size.Rows >= result.MicroRows && size.Integers >= result.MicroIntegers &&
                result.MicroRows > 0 && result.MicroIntegers > 0 && result.MicroRows <= ResourceLocalSolver.MaximumMicroRows &&
                result.MicroIntegers <= ResourceLocalSolver.MaximumMicroIntegers;
            bool capped = result.Status == "UnknownLocalSizeLimit" && result.ConstructionLimitReason is not null;
            if ((!built && !capped) || result.Candidate is not null || result.SolveSeconds != 0 || result.NativeStatus != 0)
                failed.Add($"{action.Id}: {result.Status}");
            measurements.Add(new
            {
                action = action.Id,
                scenario.Round,
                scenario.Stagnation,
                phase = "resource feasibility",
                neighborhood.RadiusSeconds,
                neighborhood.MaxStopChanges,
                seedVisits = neighborhood.SeedStopIds.Count,
                timeReleasedVisits = neighborhood.FreeTimeStopIds.Count,
                stopReleasedVisits = neighborhood.FreeStopIds.Count,
                timeReleasedTrains = neighborhood.FreeTimeStopIds.Select(stopId => instance.StopsById[stopId].TrainIndex).Distinct().Count(),
                microStations = stations,
                scopeFingerprint = ResourceFeasibilitySearchMemory.ScopeKey(neighborhood),
                bounded = true,
                capOutcome = built ? "within cap" : capped ? "cap rejected" : "unmeasured",
                result.Status,
                result.ConstructionLimitReason,
                result.BuildSeconds,
                rows = size?.Rows,
                integers = size?.Integers,
                microRows = size is null ? (int?)null : result.MicroRows,
                microIntegers = size is null ? (int?)null : result.MicroIntegers,
                modelStatus = size?.NativeStatus,
                solutionCount = size?.SolutionCount,
                result.SolveSeconds,
                optimizeCalls = 0
            });
            Console.WriteLine($"JH {action.Id} {result.Status}; rows {size?.Rows}; integers {size?.Integers}; " +
                $"micro rows {result.MicroRows}; micro integers {result.MicroIntegers}; Optimize calls 0.");
        }

        File.WriteAllText(Path.Combine(output, "jh_build_sizes.json"), JsonSerializer.Serialize(new
        {
            jhDataset = Path.GetFullPath(jhDataset),
            jhSnapshot = Path.GetFullPath(jhSnapshot),
            snapshotSha256,
            snapshotFingerprint = SnapshotFingerprint.Calculate(snapshot),
            sourceRows = template.SourceRows,
            sourceVariables = template.SourceVariables,
            profile = new
            {
                profile.Complete,
                profile.UnknownStations,
                conflicts = profile.Conflicts.Count,
                seconds = profileClock.Elapsed.TotalSeconds
            },
            templateSeconds = templateClock.Elapsed.TotalSeconds,
            buildBudgetSeconds,
            microRowCap = ResourceLocalSolver.MaximumMicroRows,
            microIntegerCap = ResourceLocalSolver.MaximumMicroIntegers,
            optimizeCalls = 0,
            measurements
        }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Gate.Require(failed.Count == 0, $"JH construction checks failed: {string.Join(", ", failed)}.");
    }
}
