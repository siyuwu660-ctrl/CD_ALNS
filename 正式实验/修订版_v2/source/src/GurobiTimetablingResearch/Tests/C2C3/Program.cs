using System.Text.Json;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;
using C2C3;

switch (args)
{
    case ["macro", var small, var logPath]:
        using (var solver = new ResourceGlobalSpanBoundSolver(new NormalizedDatasetLoader().Load(small)))
        {
            var result = solver.Solve(90, () => 90, logPath);
            Console.WriteLine(JsonSerializer.Serialize(result));
            Gate.Require(result.LowerBoundSeconds is double value && double.IsFinite(value) && value <= 11385,
                $"Missing or invalid Small macro lower bound: {result}");
        }
        break;
    case ["runtime", var schemaDirectory, var fixtureDirectory]:
        RuntimeGates.Run(schemaDirectory, fixtureDirectory);
        break;
    case ["quota"]:
        QuotaGates.Run();
        break;
    case ["history", var jz, var snapshot]:
        QuotaGates.Measure(jz, snapshot);
        break;
    case ["history-compare", var results]:
        QuotaGates.CompareHistory(results);
        break;
    case ["bounds", var results]:
        BoundEvidence.Verify(results);
        break;
    default:
        throw new ArgumentException("Expected macro <dataset> <log>, runtime <schema dataset> <fixture>, quota, history <dataset> <snapshot>, history-compare <results>, or bounds <results>.");
}

namespace C2C3
{
    /// <summary>Fails an executable regression when its asserted contract is false.</summary>
    internal static class Gate
    {
        /// <summary>Asserts a production behavior and reports the failing condition.</summary>
        /// <param name="condition">Whether the expected behavior was observed.</param>
        /// <param name="message">Assertion context if the behavior differs.</param>
        internal static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
