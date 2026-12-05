using System.Diagnostics;
using System.Text.Json;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C4;

/// <summary>Measures complete strict readback and in-memory verification of the same Small solution.</summary>
internal static class QualityGate
{
    /// <summary>Asserts the Small release gate against the real CLI outputs and matching PDB audit.</summary>
    /// <param name="baseline">Step 3 ALNS comparison output directory.</param>
    /// <param name="current">Step 4A ALNS output directory.</param>
    /// <param name="independent">Independent saved-candidate CLI report.</param>
    /// <param name="pdb">Production Portable PDB provenance report.</param>
    internal static void VerifyRun(string baseline, string current, string independent, string pdb)
    {
        var oldSummary = Read(Path.Combine(baseline, "summary.json"));
        var summary = Read(Path.Combine(current, "summary.json"));
        var final = Read(Path.Combine(current, "final_verification.json"));
        var readback = Read(independent);
        var provenance = Read(pdb);
        var rounds = File.ReadLines(Path.Combine(current, "iterations.jsonl"))
            .Select(Parse).Where(record => record.TryGetProperty("verificationLevel", out _)).ToArray();
        int verified = rounds.Count(record => record.GetProperty("candidateFast").GetBoolean());
        Gate.Require(oldSummary.GetProperty("jointFeasible").GetBoolean() && summary.GetProperty("jointFeasible").GetBoolean() &&
            summary.GetProperty("rounds").GetInt32() == oldSummary.GetProperty("rounds").GetInt32() && verified > 0 &&
            final.GetProperty("finalVerificationStatus").GetString() == "Passed" &&
            summary.GetProperty("fastVerifyPassButStrictRejectCount").GetInt32() == 0,
            "Small ALNS did not complete its strict and fast verification gates.");
        Gate.Require(readback.GetProperty("passed").GetBoolean() && readback.GetProperty("complete").GetBoolean() &&
            readback.GetProperty("identity").GetBoolean() && readback.GetProperty("findings").GetArrayLength() == 0 &&
            readback.GetProperty("fingerprint").GetString() == summary.GetProperty("bestFingerprint").GetString(),
            "Independent output does not validate the published Small candidate.");
        Gate.Require(provenance.GetProperty("sourceBinaryBinding").GetString() == "PortablePdbVerified" &&
            !provenance.GetProperty("binding").GetProperty("sourceFiles").EnumerateObject().Any(file =>
                file.Name.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("Tests", StringComparer.OrdinalIgnoreCase)) &&
            provenance.GetProperty("binarySha256").GetString() == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                File.ReadAllBytes(typeof(ResourceLnsRunner).Assembly.Location))), "PDB audit differs from the tested executable or includes Tests.");
        Console.WriteLine($"PASS Small ALNS {rounds.Length} rounds, {verified} fast passes, final strict and independent readback passed.");
    }

    /// <summary>Reads a persisted JSON report.</summary>
    private static JsonElement Read(string path) => Parse(File.ReadAllText(path));

    /// <summary>Returns a JSON value independent of its temporary document lifetime.</summary>
    private static JsonElement Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>Runs a fixed strict candidate through both production verification paths several times.</summary>
    /// <param name="dataset">Small data directory read by both paths.</param>
    /// <param name="snapshotPath">Known strictly validated Small snapshot with resource decisions.</param>
    /// <param name="output">New directory for strict readbacks and timing evidence.</param>
    internal static void Measure(string dataset, string snapshotPath, string output)
    {
        Directory.CreateDirectory(output);
        var instance = new NormalizedDatasetLoader().Load(dataset);
        var candidate = MasterSolutionSnapshotStore.Load(snapshotPath, instance.Meta.InstanceName,
            instance.Trains.Select(train => train.TrainIndex).ToHashSet());
        var policy = ServiceWindowPolicy.Create(instance, new(true));
        var preferred = candidate.VerifiedMicroAssignments!.Select(w => new LocalMicroRepairSelectedAlternative(
            w.StationName, w.RequirementId, w.TrainIndex, w.TrackName, w.IncomingRouteId, w.OutgoingRouteId, w.IsStop)).ToArray();
        var profile = ResourceConflictProfiler.Evaluate(instance, candidate, () => 15, preferred: preferred);
        Gate.Require(ResourceLnsRunner.ShouldStrictlyVerify(profile), "Small timing fixture is not resource-feasible.");
        using var carrier = new PersistentMacroCandidateVerifier(instance, policy);
        for (int repeat = 1; repeat <= 5; repeat++)
        {
            var clock = Stopwatch.StartNew();
            double Left() => Math.Max(0, 20 - clock.Elapsed.TotalSeconds);
            var strict = Stages45JointVerifier.Verify(instance, candidate, policy, Left, 12, output, repeat, promotionSlots: 0,
                preferredAssignments: candidate.VerifiedMicroAssignments, allowClosedQuotaRecovery: false);
            double strictSeconds = clock.Elapsed.TotalSeconds;
            clock.Restart();
            var fast = ResourceQualityVerification.VerifyWorking(instance, carrier, candidate, profile, Left,
                Path.Combine(output, "fast_macro.log"));
            double fastSeconds = clock.Elapsed.TotalSeconds;
            Gate.Require(strict.AuditOutcome == StrictCandidateAuditOutcome.Passed && fast.Candidate is not null &&
                strict.Canonical!.ServiceObjective == fast.Candidate.ServiceObjective &&
                ResourceQualityVerification.SameCandidate(strict.Canonical, fast.Candidate),
                $"Paths disagreed on Small candidate in repetition {repeat}. Strict: {strict.Status}; fast: {fast.Status}.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                repeat, strictSeconds, fastSeconds, fast.MacroSeconds, fast.MicroSeconds, carrier.BuildCount, carrier.RebuildCount,
                strict.Status, FastStatus = fast.Status
            }));
        }
    }
}
