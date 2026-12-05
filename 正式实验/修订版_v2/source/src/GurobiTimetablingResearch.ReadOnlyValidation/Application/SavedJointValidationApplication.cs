using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;
using GurobiTimetablingResearch.ReadOnlyValidation.Cli;
using GurobiTimetablingResearch.ReadOnlyValidation.Validation;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Application;

/// <summary>Audit an original standalone saved joint snapshot without needing an experiment checkpoint envelope.</summary>
internal static class SavedJointValidationApplication
{
    /// <summary>Load the named dataset and snapshot and print their independent business-rule findings as JSON.</summary>
    /// <param name="args">Mode flag, --dataset=path, --snapshot=path, and optional endpoint and runtime settings.</param>
    /// <returns>The validation exit code, including three for insufficient evidence.</returns>
    /// <exception cref="ValidationCliException">A CLI argument is missing, duplicated, unknown or invalid.</exception>
    internal static int Run(string[] args)
    {
        Dictionary<string,string> options = new(StringComparer.Ordinal);
        foreach (string argument in args.Where(arg => arg != "--verify-saved-joint"))
        {
            string[] parts = argument.Split('=', 2);
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]) ||
                parts[0] is not ("--dataset" or "--snapshot" or "--endpoint-occupation-seconds" or "--running-time-supplement-ratio") ||
                !options.TryAdd(parts[0], parts[1])) throw new ValidationCliException($"Invalid saved-joint option: {argument}");
        }
        if (!options.TryGetValue("--dataset", out string? dataset) || !options.TryGetValue("--snapshot", out string? snapshot))
            throw new ValidationCliException("Standalone validation requires --dataset and --snapshot.");
        if (!int.TryParse(options.GetValueOrDefault("--endpoint-occupation-seconds", "0"), NumberStyles.None, CultureInfo.InvariantCulture,
                out int endpointSeconds) || endpointSeconds > 86400 ||
            !double.TryParse(options.GetValueOrDefault("--running-time-supplement-ratio", "0.05"), NumberStyles.Float, CultureInfo.InvariantCulture,
                out double ratio) || !double.IsFinite(ratio) || ratio < 0)
            throw new ValidationCliException("Invalid endpoint duration or runtime supplement ratio.");

        TimetablingInstance instance = new NormalizedDatasetLoader().Load(dataset);
        byte[] bytes = File.ReadAllBytes(snapshot);
        ReadOnlyCandidate candidate = CandidateCheckpointReader.ReadSavedJoint(bytes, instance.Meta.InstanceName);
        CandidateCompletenessResult completeness = CandidateCompletenessValidator.Validate(instance, candidate);
        string fingerprint = candidate.ComputeCanonicalFingerprint();
        bool identity = candidate.AdmittedTrainIndices.Order().SequenceEqual(instance.Trains.Select(t => t.TrainIndex).Order()) &&
            candidate.Witnesses.All(witness => witness.VerificationScope == "station_micro_validated" &&
                string.Equals(witness.CandidateSnapshotFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
        const double tolerance = TimetableTimePolicy.NumericToleranceSeconds;
        List<ValidationFinding> findings = [];
        if (completeness.IsComplete)
        {
            SectionRelationshipAnalysis section = SectionRelationshipValidator.Analyze(instance, candidate, tolerance, endpointSeconds);
            findings.AddRange(section.Findings);
            findings.AddRange(ResourceAssignmentValidator.Validate(instance, candidate, endpointSeconds, tolerance));
            findings.AddRange(TemporalRulesValidator.Validate(instance, candidate, section.ActuallyOvertakenStopIds, tolerance));
            findings.AddRange(QuotaRulesValidator.Validate(instance, candidate, tolerance));
            findings.AddRange(RuntimeMaintenanceValidator.Validate(instance, candidate, ratio, tolerance));
        }
        bool complete = completeness.IsComplete && findings.All(finding => finding.Severity is not ("INCOMPLETE" or "UNSUPPORTED" or "ERROR"));
        ValidationConclusion conclusion = ValidationConclusionClassifier.Resolve(findings.Any(finding => finding.Severity == "ERROR"),
            ValidationConclusionClassifier.CountViolations(findings), identity && complete, completeness.IsComplete, true);
        bool passed = conclusion == ValidationConclusion.VALIDATED_FEASIBLE;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            passed, snapshotSha256 = Convert.ToHexString(SHA256.HashData(bytes)), fingerprint, identity,
            instanceName = instance.Meta.InstanceName, complete, conclusion = conclusion.ToString(),
            incomplete = completeness.Rows.Where(row => row.Kind != "MATCHED"), findings
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        return ValidationConclusionClassifier.ExitCode(conclusion);
    }
}
