using System.Text.Json;
using Gurobi;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C1Gates;

/// <summary>Measures the unpresolved complete micro formulation one independent station block at a time.</summary>
internal static class GateCounts
{
    /// <summary>Builds one shared master and adds each exact production station block with the direct solver's full domains.</summary>
    /// <param name="dataset">Normalized benchmark directory.</param>
    /// <remarks>The station blocks have disjoint auxiliary variables and intersect only at persistent macro variables.
    /// Removed rows and columns are counted before deletion. No model optimization is called.</remarks>
    internal static void Measure(string dataset)
    {
        var instance = new NormalizedDatasetLoader().Load(dataset);
        var windows = ServiceWindowPolicy.Create(instance, new(true));
        using var master = new BasicMilpModelBuilder(instance, neighborRadius: int.MaxValue, serviceWindows: windows, screenTemporalPrecedence: true).Build();
        var model = master.Model;
        model.Update();
        int baseRows = model.NumConstrs, baseVars = model.NumVars, baseBin = model.Get(GRB.IntAttr.NumBinVars), baseInt = model.NumIntVars;
        int microRows = 0, microVars = 0, microBin = 0, microInt = 0, guardedRows = 0, guardedInt = 0, alternatives = 0, stationCount = 0;
        int maxStationGuardRows = 0, maxStationGuardInt = 0;
        var trainByIndex = instance.Trains.ToDictionary(item => item.TrainIndex);
        foreach (var station in instance.TrainStops.GroupBy(stop => stop.StationName, StringComparer.OrdinalIgnoreCase).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            List<StationMicroRequirement> requirements = [];
            foreach (var stop in station)
            {
                var mode = master.StopVars[stop.StopId];
                foreach (var isStop in new[] {false, true})
                {
                    int value = isStop ? 1 : 0;
                    if (value >= mode.LB && value <= mode.UB)
                        requirements.Add(StationLevelMicroFeasibilitySlave.BuildRequirementForMode(instance, trainByIndex[stop.TrainIndex], stop, isStop, 0, 0));
                }
            }
            var ext = StationMicroRepairModelAugmenter.Apply(master, requirements, StationEndpointOccupationPolicy.DefaultSeconds,
                variablePrefix: "direct_station_" + stationCount);
            model.Update();
            int stationRows = model.NumConstrs - baseRows;
            int stationBin = model.Get(GRB.IntAttr.NumBinVars) - baseBin;
            microRows += stationRows;
            microVars += model.NumVars - baseVars;
            microBin += stationBin;
            microInt += model.NumIntVars - baseInt;
            guardedRows += ext.ConditionalConstraintCount;
            guardedInt += ext.OrderVariableCount + ext.AlternativeCount;
            alternatives += ext.AlternativeCount;
            maxStationGuardRows = Math.Max(maxStationGuardRows, ext.ConditionalConstraintCount);
            maxStationGuardInt = Math.Max(maxStationGuardInt, ext.OrderVariableCount + ext.AlternativeCount);
            Console.WriteLine(JsonSerializer.Serialize(new { station = station.Key, stationRows, stationBin,
                guardedRows = ext.ConditionalConstraintCount, guardedInt = ext.OrderVariableCount + ext.AlternativeCount }));
            stationCount++;
            foreach (var row in model.GetConstrs().Skip(baseRows)) model.Remove(row);
            foreach (var variable in model.GetVars().Skip(baseVars)) model.Remove(variable);
            model.Update();
            if (model.NumConstrs != baseRows || model.NumVars != baseVars || model.NumIntVars != baseInt || model.Get(GRB.IntAttr.NumBinVars) != baseBin)
                throw new InvalidOperationException("Station block removal changed the persistent macro model.");
        }
        Console.WriteLine(JsonSerializer.Serialize(new { dataset = instance.Meta.InstanceName, rows = baseRows + microRows,
            binary = baseBin + microBin, integers = baseInt + microInt, vars = baseVars + microVars, baseRows, baseBin, baseInt,
            microRows, microBin, microInt, guardedRows, guardedInt, maxStationGuardRows, maxStationGuardInt, alternatives, stationCount, optimizeCalls = 0 }));
    }
}