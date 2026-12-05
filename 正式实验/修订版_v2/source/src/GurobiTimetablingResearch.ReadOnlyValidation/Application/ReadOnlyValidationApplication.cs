using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;
using GurobiTimetablingResearch.ReadOnlyValidation.Cli;
using GurobiTimetablingResearch.ReadOnlyValidation.Evidence;
using GurobiTimetablingResearch.ReadOnlyValidation.Input;
using GurobiTimetablingResearch.ReadOnlyValidation.Reporting;
using GurobiTimetablingResearch.ReadOnlyValidation.Validation;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Application;

public sealed record ValidationApplicationResult(ValidationConclusion Conclusion, int ExitCode, string OutputDirectory);

public static class ReadOnlyValidationApplication
{
    public static ValidationApplicationResult Run(ReadOnlyValidationOptions options, string exactCommand)
    {
        ValidationPathPolicy.Validate(options);
        DateTime start = DateTime.UtcNow;
        string output = Path.GetFullPath(options.OutputDirectory);
        string staging = output + ".staging-" + Guid.NewGuid().ToString("N");
        IEnumerable<string> evidencePaths = new[] { options.DataDirectory }.Concat(options.InputFiles);
        EvidenceHashSnapshot before = EvidenceHashTracker.Capture(evidencePaths, "before");

        InputSchemaAuditResult audit = InputSchemaAuditor.Audit(options.DataDirectory);
        TimetablingInstance instance = new NormalizedDatasetLoader().Load(options.DataDirectory);
        (bool frozenMatches, IReadOnlyList<string> frozenMismatches) = CompareFrozenInput(options.FrozenInputManifestPath, audit);
        CandidateCheckpointDocument checkpoint = CandidateCheckpointReader.Read(options.CheckpointPath, options.SnapshotProperty);
        if (checkpoint.Candidate is null)
            throw new InvalidDataException("The selected saved candidate could not be parsed; no default candidate is created.");
        ReadOnlyCandidate candidate = checkpoint.Candidate;
        CandidateIdentityResult identity = CandidateIdentityVerifier.Verify(new CandidateIdentityRequest(
            checkpoint, "JZ", options.DataDirectory, options.ArmManifestPath, options.RunIdentityPath,
            options.ProgressPath, options.FrozenInputManifestPath, options.ProvenanceMode,
            options.EndpointOccupationSeconds, options.RunningTimeSupplementRatio, options.TimeToleranceSeconds));

        CandidateCompletenessResult completeness = CandidateCompletenessValidator.Validate(instance, candidate);
        List<ValidationFinding> findings = [];
        SectionRelationshipAnalysis section;
        if (completeness.IsComplete)
        {
            section = SectionRelationshipValidator.Analyze(instance, candidate, options.TimeToleranceSeconds, options.EndpointOccupationSeconds);
            findings.AddRange(section.Findings);
            findings.AddRange(ResourceAssignmentValidator.Validate(instance, candidate, options.EndpointOccupationSeconds, options.TimeToleranceSeconds));
            findings.AddRange(TemporalRulesValidator.Validate(instance, candidate, section.ActuallyOvertakenStopIds, options.TimeToleranceSeconds));
            findings.AddRange(QuotaRulesValidator.Validate(instance, candidate, options.TimeToleranceSeconds));
            findings.AddRange(RuntimeMaintenanceValidator.Validate(instance, candidate, options.RunningTimeSupplementRatio, options.TimeToleranceSeconds));
        }
        else
        {
            section = new SectionRelationshipAnalysis([], new HashSet<string>(), 0, 0, []);
            findings.Add(new ValidationFinding("VALIDATION_BLOCKED_BY_INCOMPLETE_CANDIDATE", "EVIDENCE", "ERROR", options.CandidateId,
                options.CheckpointPath, "complete saved timetable and witness key sets", "incomplete", null,
                "CandidateCompletenessValidator.Validate", "Downstream rules were not evaluated with missing keys; no values were synthesized."));
        }

        HistoricalModelCoverage historical = HistoricalModelCoverageReader.Read(options.HistoricalConstraintsPath);
        bool inputComplete = !audit.HasErrors && !audit.HasUnsupported;
        IReadOnlyList<ConstraintCoverageRow> coverage = CoverageTracker.Build(instance, completeness, section, historical,
            findings, inputComplete, frozenMatches, identity.HasErrors, options.ProvenanceMode);
        bool coverageComplete = inputComplete && completeness.IsComplete &&
                                coverage.All(row => row.ValidatorStatus is "COMPLETE" or "N/A") &&
                                !findings.Any(finding => finding.Severity is "ERROR" or "UNSUPPORTED");
        bool evidenceComplete = frozenMatches &&
            !identity.Findings.Any(finding => finding.Severity is "ERROR" or "INCOMPLETE" or "UNSUPPORTED") &&
            !findings.Any(finding => finding.Severity == "INCOMPLETE");
        int hardViolations = ValidationConclusionClassifier.CountViolations(findings);

        EvidenceHashSnapshot after = EvidenceHashTracker.Capture(evidencePaths, "after");
        IReadOnlyList<EvidenceHashComparison> hashComparisons = EvidenceHashTracker.Compare(before, after);
        bool unchanged = hashComparisons.All(comparison => comparison.Unchanged);
        ValidationConclusion conclusion = ValidationConclusionClassifier.Resolve(false, hardViolations,
            evidenceComplete, coverageComplete, unchanged);
        string risk = options.ProvenanceMode == CandidateProvenanceMode.FreshFrozen
            ? BuildFreshRiskEvidence(instance, section, historical, findings, options)
            : KnownRiskEvidenceBuilder.Build(instance, section, historical, findings,
                options.ProjectorSourcePath, options.ModelBuilderSourcePath, options.MasterValidatorSourcePath);
        DateTime end = DateTime.UtcNow;
        ValidationReportData data = new(options, start, end, exactCommand, audit, instance, frozenMatches, frozenMismatches,
            checkpoint, identity, completeness, coverage, findings, historical, section, before, after,
            hashComparisons, conclusion, hardViolations, evidenceComplete, coverageComplete, risk);
        try
        {
            ValidationReportWriter.Write(staging, data);
            Directory.Move(staging, output);
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                string failed = output + ".failed-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                Directory.Move(staging, failed);
            }
            throw;
        }
        return new ValidationApplicationResult(conclusion, ValidationConclusionClassifier.ExitCode(conclusion), output);
    }

    private static (bool Matches, IReadOnlyList<string> Mismatches) CompareFrozenInput(string manifestPath, InputSchemaAuditResult audit)
    {
        IReadOnlyList<IReadOnlyDictionary<string, string>> rows = new SimpleCsvReader().ReadRows(manifestPath);
        Dictionary<string, InputFileAudit> actual = audit.Files.ToDictionary(file => file.FileName, StringComparer.OrdinalIgnoreCase);
        List<string> mismatches = [];
        foreach (IReadOnlyDictionary<string, string> row in rows)
        {
            if (!row.TryGetValue("Path", out string? name) || !row.TryGetValue("Sha256", out string? expectedHash))
            {
                mismatches.Add("Frozen input manifest lacks Path or Sha256.");
                continue;
            }
            if (!actual.TryGetValue(name, out InputFileAudit? file))
                mismatches.Add($"Frozen file missing from actual input: {name}");
            else if (!string.Equals(file.Sha256, expectedHash, StringComparison.OrdinalIgnoreCase))
                mismatches.Add($"Hash mismatch for {name}: expected {expectedHash}, actual {file.Sha256}");
        }
        foreach (string extra in actual.Keys.Where(name => !rows.Any(row => row.TryGetValue("Path", out string? value) && string.Equals(value, name, StringComparison.OrdinalIgnoreCase))))
            mismatches.Add($"Actual input is absent from frozen manifest: {extra}");
        return (mismatches.Count == 0, mismatches);
    }

    private static string BuildFreshRiskEvidence(
        TimetablingInstance instance,
        SectionRelationshipAnalysis section,
        HistoricalModelCoverage modelCoverage,
        IReadOnlyList<ValidationFinding> findings,
        ReadOnlyValidationOptions options)
    {
        int sectionStopViolations = findings.Count(finding =>
            finding.RuleId == "SECTION_STOP_QUOTA" && finding.Severity == "VIOLATION");
        int outsidePairs = section.Pairs.Count(pair => pair.OutsideRadiusFour && pair.SameDirection);
        int outsideViolations = findings.Count(finding =>
            finding.Severity == "VIOLATION" &&
            finding.BusinessObject.Contains("rank_gap=", StringComparison.Ordinal));
        return $"""
            # Fresh JZ known-risk evidence

            - Candidate: `{options.CandidateId}` (`fresh-frozen`).
            - Normal dwell: independently enumerated from Data/JZ; current violations: {findings.Count(finding => finding.RuleId.StartsWith("NORMAL_DWELL", StringComparison.Ordinal) && finding.Severity == "VIOLATION")}.
            - Outside radius four: {outsidePairs} same-direction applicable pairs checked independently; current violations: {outsideViolations}. This check is not restricted to model constraint names.
            - Section-stop: {instance.TrainSectionStopQuotaRules.Count} rules independently matched; current violations: {sectionStopViolations}; final model inventory has {modelCoverage.SectionStopConstraintCount} `section_stop_*` rows (two mathematical bounds per rule are expected for the current construction).
            - Independent extraction: `QuotaRulesValidator.TryCoveredStops` remains in the solver-free validation assembly and does not call the modeling-side `TrainSectionStopQuotaCoverageResolver`.
            - Source inputs inspected: `{options.ModelBuilderSourcePath}`, `{options.MasterValidatorSourcePath}`, `{options.ProjectorSourcePath}`.
            """;
    }
}
