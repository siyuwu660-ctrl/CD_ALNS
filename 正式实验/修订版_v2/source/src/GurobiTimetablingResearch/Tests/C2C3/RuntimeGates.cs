extern alias validation;

using Gurobi;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;
using ReadOnlyCandidate = validation::GurobiTimetablingResearch.ReadOnlyValidation.Candidate.ReadOnlyCandidate;
using ReadOnlyLoader = validation::GurobiTimetablingResearch.IO.NormalizedDatasetLoader;
using RuntimeValidator = validation::GurobiTimetablingResearch.ReadOnlyValidation.Validation.RuntimeMaintenanceValidator;

namespace C2C3;

/// <summary>Checks the same integer supplement limits in Gurobi, propagation, repair and independent validation.</summary>
internal static class RuntimeGates
{
    /// <summary>Builds and evaluates a one-train fixture with 130 s and 120 s section runtimes.</summary>
    /// <param name="schemaDirectory">Read-only directory supplying normalized CSV headers.</param>
    /// <param name="fixtureDirectory">New directory for the generated synthetic inputs.</param>
    internal static void Run(string schemaDirectory, string fixtureDirectory)
    {
        CreateFixture(schemaDirectory, fixtureDirectory);
        var instance = new NormalizedDatasetLoader().Load(fixtureDirectory);
        var readOnly = new ReadOnlyLoader().Load(fixtureDirectory);
        var visits = instance.Trains.Single().OrderedStops;
        const double ratio = 0.05;
        var bounds = HardEventBoundPropagator.Build(instance, runningTimeSupplementRatio: ratio);
        Gate.Require(bounds.Contradictions.Count == 0 && bounds.Arrival(visits[1].StopId).Upper == 1137 &&
            bounds.Arrival(visits[2].StopId).Upper == 1263, "C2 propagation must allow maxima 1137 and 1263.");

        foreach ((int first, int second, bool accepted) in new[] { (7, 6, true), (8, 6, false), (7, 7, false) })
        {
            int[] clocks = [1000, 1130 + first, 1250 + first + second];
            var times = visits.Select((visit, index) => (visit.StopId, Time: (double)clocks[index]))
                .ToDictionary(entry => entry.StopId, entry => entry.Time);
            var stops = visits.ToDictionary(visit => visit.StopId, _ => 1);
            var supplements = new Dictionary<string, double> { ["1::A-B"] = first, ["1::B-C"] = second };
            var empty = new Dictionary<string, int>();
            var snapshot = new MasterSolutionSnapshot(clocks[^1] - clocks[0], times, times, stops, empty, empty,
                new HashSet<int> { 1 }, supplements);
            var saved = new ReadOnlyCandidate(snapshot.ObjectiveValue, times, times, stops, empty, empty, [1], supplements, []);
            var findings = RuntimeValidator.Validate(readOnly, saved, ratio, TimetableTimePolicy.NumericToleranceSeconds);
            Gate.Require(findings.Count == (accepted ? 0 : 1) && findings.All(item => item.RuleId == "SECTION_RUNTIME_SUPPLEMENT_LIMIT"),
                $"C2 independent findings differ for +{first}/+{second}.");

            using var model = new BasicMilpModelBuilder(instance, runningTimeSupplementRatio: ratio).Build();
            var native = model.Model;
            native.Set(GRB.IntParam.OutputFlag, 0);
            Gate.Require(model.RunningTimeSupplementVars["1::A-B"].UB == 7 && model.RunningTimeSupplementVars["1::B-C"].UB == 6,
                "C2 macro supplement bounds differ.");
            StructuralRepairNeighborhoodApplier.ApplyDecisionNeighborhood(model, snapshot,
                new(RepairDecisionLevel.TimeAndRunningSupplement, new HashSet<int> { 1 },
                    new Dictionary<int, RepairGeographicSpan> { [1] = new(1, 3) }), ratio);
            native.Update();
            Gate.Require(model.RunningTimeSupplementVars["1::A-B"].UB == 7 && model.RunningTimeSupplementVars["1::B-C"].UB == 6,
                "C2 released repair supplement bounds differ.");
            foreach (var visit in visits)
            {
                native.AddConstr(model.ArrivalVars[visit.StopId], GRB.EQUAL, times[visit.StopId], $"test_arr_{visit.StationOrder}");
                native.AddConstr(model.DepartureVars[visit.StopId], GRB.EQUAL, times[visit.StopId], $"test_dep_{visit.StationOrder}");
            }
            model.Optimize();
            Gate.Require(native.Status == (accepted ? GRB.Status.OPTIMAL : GRB.Status.INFEASIBLE),
                $"C2 macro/repair native status {native.Status} for +{first}/+{second}.");
            Console.WriteLine($"PASS C2 runtimes +{first}/+{second}; native {native.Status}; independent findings {findings.Count}");
        }
    }

    /// <summary>Writes a fresh fixture with production table headers and a single direction.</summary>
    private static void CreateFixture(string schemaDirectory, string fixture)
    {
        if (Directory.Exists(fixture)) throw new IOException("Runtime fixture directory already exists.");
        Directory.CreateDirectory(fixture);
        Dictionary<string, string[]> rows = new()
        {
            ["!计算目标区段"] = ["1,A-B", "2,B-C"],
            ["区间"] = ["A-B,A,B,上行,双线,1", "B-C,B,C,上行,双线,1"],
            ["车站"] = ["A", "B", "C"],
            ["运行标尺"] = ["r,A-B,130,0,0,130,0,0", "r,B-C,120,0,0,120,0,0"],
            ["列车"] = ["1,T1,客车,1,A,,,1000,1,1,是,0,必停,0,0,,,0,0,1000,1000,1000,1000",
                "1,T1,客车,2,B,A-B,1130,1130,1,1,是,0,必停,0,0,r,,0,0,1100,1400,1100,1400",
                "1,T1,客车,3,C,B-C,1250,,1,1,是,0,必停,0,0,r,,0,0,1200,1600,1200,1600"],
            ["股道"] = ["A,1", "B,1", "C,1"],
            ["进路"] = ["1,A,A-B,1,发车", "2,B,A-B,1,接车", "3,B,B-C,1,发车", "4,C,B-C,1,接车"],
            ["列车停站股道"] = ["1,1,A,1", "1,2,B,1", "1,3,C,1"],
            ["无待避停站时间"] = ["1,2,B,0,0"]
        };
        foreach (string file in Directory.EnumerateFiles(schemaDirectory, "*.csv"))
        {
            string header = File.ReadLines(file).First();
            File.WriteAllLines(Path.Combine(fixture, Path.GetFileName(file)),
                new[] { header }.Concat(rows.GetValueOrDefault(Path.GetFileNameWithoutExtension(file)) ?? []));
        }
    }
}
