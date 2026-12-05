using System.Text.Json;
using GurobiTimetablingResearch.Optimization;

namespace C5;

/// <summary>Exercises the three comparison arms and first fixed-structure LP on a strict Small starting solution.</summary>
internal static class AlnsGate
{
    /// <summary>Runs four bounded Small searches and checks their persisted behavior and independently read back results.</summary>
    /// <param name="dataset">Normalized Small input.</param>
    /// <param name="snapshotPath">Existing Small snapshot with a strict resource witness.</param>
    /// <param name="directory">New destination for the four runs.</param>
    internal static void Run(string dataset, string snapshotPath, string directory)
    {
        foreach (string arm in new[] { "ordinary", "no-quota", "no-retiming", "random-train" })
        {
            string output = Path.Combine(directory, arm);
            bool noQuota = arm == "no-quota";
            bool noRetiming = arm == "no-retiming";
            bool random = arm == "random-train";
            List<string> arguments =
            [
                "--resource-lns", "--repair-alns", "--alns-span-improvements", "--repair-resume-joint", "--repair-compact",
                $"--dataset={dataset}", $"--repair-snapshot={snapshotPath}", $"--repair-output={output}", "--repair-total=120",
                "--repair-iteration=4", "--repair-reserve=24", "--repair-seed=5", "--repair-rounds=3", "--repair-target-gap=0",
                "--repair-bound-pass=1", "--repair-bound-total=0", "--repair-quality-iteration=4"
            ];
            if (noQuota) arguments.Add("--disable-quota-expansion");
            if (noRetiming) arguments.Add("--disable-global-retiming");
            if (random) arguments.Add("--random-train-neighborhood");
            Gate.Require(ResourceLnsRunner.Run(arguments.ToArray()) == 0, $"{arm} CLI failed.");
            var configuration = Read(Path.Combine(output, "configuration.json"));
            var summary = Read(Path.Combine(output, "summary.json"));
            int qualityRounds = summary.GetProperty("qualityRounds").GetInt32();
            Gate.Require(summary.GetProperty("jointFeasible").GetBoolean()
                && summary.GetProperty("finalVerificationStatus").GetString() == "Passed" && qualityRounds == 3,
                $"{arm} did not complete the three rounds and strict closing verification.");
            string expectedMode = random ? "RandomTrainBaseline" : "ConflictDriven";
            foreach (var record in new[] { configuration, summary })
            {
                Gate.Require(record.GetProperty("disableQuotaExpansion").GetBoolean() == noQuota
                    && record.GetProperty("disableGlobalRetiming").GetBoolean() == noRetiming
                    && record.GetProperty("neighborhoodMode").GetString() == expectedMode,
                    $"{arm} recorded the wrong comparison settings.");
            }
            var history = File.ReadLines(Path.Combine(output, "iterations.jsonl"))
                .Select(Parse).Where(row => row.TryGetProperty("neighborhoodMode", out _)).ToArray();
            Gate.Require(history.Length == 3 && history.All(row => row.GetProperty("nativeStatus").GetInt32() > 0),
                $"{arm} missed a native local repair.");
            if (noQuota)
                Gate.Require(history.All(row => row.GetProperty("quotaExpansionCount").GetInt32() == 0), "No-quota mode expanded a neighborhood.");
            if (arm == "ordinary")
                Gate.Require(history.Any(row => row.GetProperty("quotaExpansionCount").GetInt32() > 0),
                    "The ordinary comparison did not exercise the quota expansion path.");
            if (random)
            {
                var samples = history.Select(row => row.GetProperty("releasedTrainIndices").EnumerateArray()
                    .Select(item => item.GetInt32()).ToArray()).ToArray();
                Gate.Require(samples.All(sample => sample.Length is > 0 and <= 32 && sample.Distinct().Count() == sample.Length)
                    && samples.Select(sample => string.Join(",", sample)).Distinct().Count() > 1,
                    "Random-train mode did not release changing, capped, distinct sets of trains.");
            }
            var phases = Read(Path.Combine(output, "phase_contribution_breakdown.json"));
            Gate.Require(phases.GetProperty("scope").GetString() == "InternalRecourseStageBreakdown_NotExternalBaseline",
                "Phase contribution scope is missing.");
            var first = phases.GetProperty("first_joint_feasible");
            var initialLp = phases.GetProperty("first_fixed_structure_lp");
            var final = phases.GetProperty("final_joint_best");
            var finalMetrics = Metrics(final.GetProperty("value"));
            Gate.Require(final.GetProperty("fingerprint").GetString() == summary.GetProperty("bestFingerprint").GetString()
                && Math.Abs(finalMetrics.Span - summary.GetProperty("bestObjective").GetProperty("globalSpanSeconds").GetDouble()) <= 1e-6,
                $"{arm} phase 3 does not match the final joint summary.");
            Metrics(first.GetProperty("value"));
            string retimingHistory = Path.Combine(output, "retiming_history.jsonl");
            if (noRetiming)
            {
                Gate.Require(initialLp.GetProperty("status").GetString() == "Disabled"
                    && initialLp.GetProperty("value").ValueKind == JsonValueKind.Null && !File.Exists(retimingHistory),
                    "No-retiming mode attempted or reported an unverified LP.");
            }
            else
            {
                var lpMetrics = Metrics(initialLp.GetProperty("value"));
                Gate.Require(initialLp.GetProperty("status").GetString() == "JointFeasible",
                    $"{arm} did not strictly verify the initial LP.");
                var attempts = File.ReadLines(retimingHistory).Select(Parse).ToArray();
                var initial = attempts.Single(row => row.GetProperty("initialFixedStructureLp").GetBoolean());
                Gate.Require(initial.GetProperty("accepted").GetBoolean() && initial.GetProperty("strictRetimingVerified").GetBoolean()
                    && initial.GetProperty("totalRetimingSeconds").GetDouble() == 0
                    && !attempts.Any(row => row.GetProperty("qualityRound").GetInt32() == 1
                        && row.GetProperty("structure").GetString() == initial.GetProperty("structure").GetString()
                        && row.GetProperty("scalarAttempted").GetBoolean()),
                    $"{arm} duplicated the first LP or charged its elapsed time to the periodic quota.");
                var difference = Metrics(phases.GetProperty("final_minus_first_lp"), delta: true);
                Gate.Require(Math.Abs(difference.Span - (finalMetrics.Span - lpMetrics.Span)) <= 1e-6
                    && Math.Abs(difference.Penalty - (finalMetrics.Penalty - lpMetrics.Penalty)) <= 1e-6,
                    $"{arm} wrote inconsistent LP-to-final deltas.");
            }
            Console.WriteLine($"PASS C5 ALNS {arm}: {qualityRounds} local solves; strict final span={finalMetrics.Span:R}; phase 2={initialLp.GetProperty("status").GetString()}.");
        }
    }

    private static (double Span, double Penalty, double Supplement) Metrics(JsonElement metrics, bool delta = false)
    {
        var values = (Span: metrics.GetProperty("s").GetDouble(), Penalty: metrics.GetProperty("p").GetDouble(),
            Supplement: metrics.GetProperty("r").GetDouble());
        Gate.Require(double.IsFinite(values.Span) && double.IsFinite(values.Penalty) && double.IsFinite(values.Supplement)
            && (delta || values.Span >= 0 && values.Penalty >= 0 && values.Supplement >= 0),
            "Phase breakdown metrics are outside their domain.");
        return values;
    }

    private static JsonElement Read(string path) => Parse(File.ReadAllText(path));

    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
