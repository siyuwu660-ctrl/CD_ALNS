using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GurobiTimetablingResearch.ReadOnlyValidation.Application;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;
using GurobiTimetablingResearch.ReadOnlyValidation.Cli;
using GurobiTimetablingResearch.ReadOnlyValidation.Evidence;
using GurobiTimetablingResearch.ReadOnlyValidation.Input;
using GurobiTimetablingResearch.ReadOnlyValidation.Validation;
using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Reporting;

public sealed record ValidationReportData(
    ReadOnlyValidationOptions Options,
    DateTime StartUtc,
    DateTime EndUtc,
    string ExactCommand,
    InputSchemaAuditResult InputAudit,
    TimetablingInstance Instance,
    bool FrozenInputMatches,
    IReadOnlyList<string> FrozenInputMismatches,
    CandidateCheckpointDocument Checkpoint,
    CandidateIdentityResult Identity,
    CandidateCompletenessResult Completeness,
    IReadOnlyList<ConstraintCoverageRow> Coverage,
    IReadOnlyList<ValidationFinding> Findings,
    HistoricalModelCoverage HistoricalCoverage,
    SectionRelationshipAnalysis SectionAnalysis,
    EvidenceHashSnapshot BeforeHashes,
    EvidenceHashSnapshot AfterHashes,
    IReadOnlyList<EvidenceHashComparison> HashComparisons,
    ValidationConclusion Conclusion,
    int HardViolationCount,
    bool EvidenceComplete,
    bool CoverageComplete,
    string KnownRiskEvidence);

public static class ValidationReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static void Write(string outputDirectory, ValidationReportData data)
    {
        Directory.CreateDirectory(outputDirectory);
        WriteIdentity(Path.Combine(outputDirectory, "candidate_identity.json"), data);
        WriteCompleteness(Path.Combine(outputDirectory, "witness_completeness.csv"), data.Completeness.Rows);
        WriteCoverage(Path.Combine(outputDirectory, "constraint_coverage.csv"), data.Coverage);
        WriteFindings(Path.Combine(outputDirectory, "candidate_violations.csv"), data.Findings, data.CoverageComplete);
        WriteSectionStopStatus(Path.Combine(outputDirectory, "section_stop_rule_satisfaction.csv"), data);
        File.WriteAllText(Path.Combine(outputDirectory, "known_risk_evidence.md"), data.KnownRiskEvidence, new UTF8Encoding(false));
        WriteHashes(Path.Combine(outputDirectory, "evidence_hashes.csv"), data.HashComparisons);
        File.WriteAllText(Path.Combine(outputDirectory, "readonly_validation_report.md"), BuildReport(data), new UTF8Encoding(false));
        WriteManifest(Path.Combine(outputDirectory, "run_manifest.json"), outputDirectory, data);
    }

    public static void WritePlaceholderContractForTest(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        foreach (string name in new[]
                 {
                     "candidate_identity.json", "witness_completeness.csv", "constraint_coverage.csv",
                     "candidate_violations.csv", "readonly_validation_report.md", "known_risk_evidence.md",
                     "evidence_hashes.csv", "section_stop_rule_satisfaction.csv", "run_manifest.json"
                 })
        {
            File.WriteAllText(Path.Combine(outputDirectory, name), string.Empty);
        }
    }

    private static void WriteIdentity(string path, ValidationReportData data)
    {
        object value = new
        {
            candidateId = data.Options.CandidateId,
            provenanceMode = data.Options.ProvenanceMode.ToString(),
            instance = data.Checkpoint.InstanceName,
            checkpoint = data.Checkpoint.CanonicalPath,
            snapshotProperty = data.Options.SnapshotProperty,
            declaredFingerprint = data.Checkpoint.DeclaredFingerprint,
            computedFingerprint = data.Identity.ComputedFingerprint,
            progressFingerprint = data.Identity.ProgressFingerprint,
            acceptedIteration = data.Identity.ProgressIteration,
            selector = data.Identity.Selector,
            witnessCount = data.Checkpoint.Candidate?.Witnesses.Count,
            trainCount = data.Checkpoint.Candidate?.AdmittedTrainIndices.Count,
            endpointOccupationSeconds = data.Options.EndpointOccupationSeconds,
            runningTimeSupplementRatio = data.Options.RunningTimeSupplementRatio,
            timeToleranceSeconds = data.Options.TimeToleranceSeconds,
            historicalDataBinding = data.Identity.HistoricalDataBinding,
            currentFrozenInputMatches = data.FrozenInputMatches,
            inputMismatches = data.FrozenInputMismatches,
            findings = data.Identity.Findings,
            historicalCandidateBytesUnchanged = data.HashComparisons.All(item => item.Unchanged)
        };
        File.WriteAllText(path, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(false));
    }

    private static void WriteCompleteness(string path, IReadOnlyList<WitnessCompletenessRow> rows)
    {
        using StreamWriter writer = NewCsv(path);
        WriteRow(writer, "Kind", "RequirementId", "ExpectedCount", "ActualCount", "Detail");
        foreach (WitnessCompletenessRow row in rows)
            WriteRow(writer, row.Kind, row.RequirementId, row.ExpectedCount, row.ActualCount, row.Detail);
    }

    private static void WriteCoverage(string path, IReadOnlyList<ConstraintCoverageRow> rows)
    {
        using StreamWriter writer = NewCsv(path);
        WriteRow(writer, "RuleId", "Family", "Applicability", "EnumeratedObjects", "CheckedObjects", "ValidatorStatus", "ModelExpressionStatus", "Evidence", "SourceLocation");
        foreach (ConstraintCoverageRow row in rows)
            WriteRow(writer, row.RuleId, row.Family, row.Applicability, row.EnumeratedObjects, row.CheckedObjects,
                row.ValidatorStatus, row.ModelExpressionStatus, row.Evidence, row.SourceLocation);
    }

    private static void WriteFindings(string path, IReadOnlyList<ValidationFinding> findings, bool coverageComplete)
    {
        using StreamWriter writer = NewCsv(path);
        WriteRow(writer, "RuleId", "Family", "Severity", "BusinessObject", "InputBasis", "ExpectedRelation", "ActualValue", "ViolationAmount", "SourceLocation", "CoverageRemainingIncomplete", "Detail");
        foreach (ValidationFinding finding in findings.OrderBy(finding => finding.RuleId, StringComparer.Ordinal).ThenBy(finding => finding.BusinessObject, StringComparer.Ordinal))
            WriteRow(writer, finding.RuleId, finding.Family, finding.Severity, finding.BusinessObject, finding.InputBasis,
                finding.ExpectedRelation, finding.ActualValue, finding.ViolationAmount?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty,
                finding.SourceLocation, (!coverageComplete).ToString(), finding.Detail);
    }

    private static void WriteHashes(string path, IReadOnlyList<EvidenceHashComparison> comparisons)
    {
        using StreamWriter writer = NewCsv(path);
        WriteRow(writer, "CanonicalPath", "Status", "Unchanged", "BeforeSha256", "AfterSha256", "BeforeBytes", "AfterBytes");
        foreach (EvidenceHashComparison item in comparisons)
            WriteRow(writer, item.CanonicalPath, item.Status, item.Unchanged, item.BeforeSha256, item.AfterSha256,
                item.BeforeBytes, item.AfterBytes);
    }

    private static string BuildReport(ValidationReportData data)
    {
        if (data.Options.ProvenanceMode == CandidateProvenanceMode.FreshFrozen)
        {
            return BuildFreshReport(data);
        }
        int violations = data.Findings.Count(item => item.Severity == "VIOLATION");
        int errors = data.Findings.Count(item => item.Severity == "ERROR");
        int unsupported = data.Findings.Count(item => item.Severity == "UNSUPPORTED");
        int outside = data.SectionAnalysis.Pairs.Count(item => item.OutsideRadiusFour);
        int outsideViolations = data.Findings.Count(item => item.Severity == "VIOLATION" &&
            item.BusinessObject.Contains("rank_gap=", StringComparison.Ordinal));
        StringBuilder report = new();
        report.AppendLine("# JZ recovery, licensing, and P-20260909 read-only revalidation").AppendLine();
        report.AppendLine($"**Overall conclusion:** `{data.Conclusion}`").AppendLine();
        report.AppendLine("## Recovery and Gurobi diagnosis").AppendLine();
        report.AppendLine("- No surviving `dotnet` or Gurobi-named process was found before recovery, so no historical task was restarted or terminated.");
        report.AppendLine("- Reproduced environment failure: the Release/`--no-build` test launch under `CodexSandboxOffline` failed while constructing `GRBEnv`, before any solve call, with `GRBException` code `10009`, message `User name mismatch`; InnerException was null.");
        report.AppendLine("- License discovery evidence: `GRB_LICENSE_FILE` was unset, so the process used the standard user-profile file. The inspected, redacted metadata identifies a NODE license for major version 13, expiring 2027-07-17; host and x64 runtime matched, but the license user `siri` did not match the sandbox account. No key, secret, or LicenseID is recorded here.");
        report.AppendLine("- Runtime evidence: .NET 8 x64 loaded Gurobi .NET 13.0.2 with `gurobi130.dll`. The same Release/`--no-build` test command under the licensed host account `Siri` completed successfully, including its existing bounded artificial-model tests. Thus the installed runtime/license works in the authorized account; the sandbox failure is a NODE identity mismatch, not expiry, missing DLL, infeasibility, or time limit.");
        report.AppendLine("- Historical P failure is separate: after iteration 10 was accepted and Validator/GlobalMicro plus 685 witnesses were recorded feasible, export read unavailable `ObjBound` and threw from historical `MasterSolutionExporter.WriteModelStats` line 193. The old log contains no numeric error code. Current source guards multi-objective/loaded-state and data-not-available attribute reads; its targeted regression assertions passed.");
        report.AppendLine("- No license file, machine-wide setting, solver version, business model, A/B configuration, or historical artifact was changed. The necessary validation-path fix was to keep this executable solver-free. The first integrated validator attempt is preserved at `artifacts/JZ/readonly_validation/P-20260909_20260913_123059`; it exposed and led to fixes for terminal `-999` non-event handling and direction-independent section-stop endpoint matching.").AppendLine();
        report.AppendLine("## Read-only validation result").AppendLine();
        report.AppendLine($"- Input actually read: `{Path.GetFullPath(data.Options.DataDirectory)}`; derived size: {data.Checkpoint.Candidate?.AdmittedTrainIndices.Count} trains, {data.InputAudit.Files.Single(file => file.FileName.Contains("车站.csv", StringComparison.Ordinal)).DataRowCount} stations, {data.Completeness.ExpectedRequirementCount} Micro demands.");
        report.AppendLine($"- Candidate fingerprint: `{data.Identity.ComputedFingerprint}`; accepted iteration: {data.Identity.ProgressIteration}; saved witnesses: {data.Completeness.WitnessCount}.");
        report.AppendLine($"- Acceptance-blocking violations (including configured runtime limits and saved-value consistency): {data.HardViolationCount}; all reported validation findings: {violations}; errors: {errors}; unsupported: {unsupported}.");
        report.AppendLine($"- Witness key coverage complete: {data.Completeness.IsComplete}; independent rule coverage complete: {data.CoverageComplete}; evidence complete: {data.EvidenceComplete}.");
        report.AppendLine($"- Full section pairs checked: {data.SectionAnalysis.Pairs.Count}; outside radius four: {outside}; violations on rows carrying rank-gap evidence: {outsideViolations}.");
        report.AppendLine($"- Evidence files unchanged before/after: {data.HashComparisons.All(item => item.Unchanged)}; current Data/JZ matches its frozen manifest: {data.FrozenInputMatches}.").AppendLine();
        report.AppendLine("The top-level conclusion retains the missing contemporaneous 2026-09-09 complete Data/JZ hash as a provenance limitation. The deterministic constraint result applies to the current frozen `Data/JZ`; it does not prove the two D-drive source directories were converted correctly, and neither directory was substituted.").AppendLine();
        report.AppendLine("## Execution boundary").AppendLine();
        report.AppendLine("The executable has no solver package or optimization-project reference. It only parsed saved values and deterministically derived intervals, orders, dwell, runtimes, and applicable rule sets. It did not initialize a solver environment, search/replace resources, repair stop states, run A or B, or modify P.").AppendLine();
        report.AppendLine("## Historical-process caveat").AppendLine();
        report.AppendLine("This revalidation is not a claim that the historical process exited normally. The historical candidate was accepted and its 685-resource witness was recorded before the later exporter failure. Original timing records and exporter evidence remain unchanged.").AppendLine();
        report.AppendLine("## Numerical policy").AppendLine();
        report.AppendLine($"Seconds; single-day absolute axis without implicit wrap; tolerance `{data.Options.TimeToleranceSeconds.ToString("R", CultureInfo.InvariantCulture)}` seconds. Lower bounds fail below expected minus tolerance and upper bounds fail above expected plus tolerance. Discrete IDs and stop states have no tolerance.").AppendLine();
        report.AppendLine("## Evidence limitations and next correction scope").AppendLine();
        foreach (CandidateEvidenceFinding finding in data.Identity.Findings)
            report.AppendLine($"- [{finding.Severity}] {finding.Code}: {finding.Message}");
        foreach (string mismatch in data.FrozenInputMismatches)
            report.AppendLine($"- [ERROR] frozen input: {mismatch}");
        report.AppendLine("- Model follow-up is limited to proven expression/coverage gaps in `known_risk_evidence.md`; P itself was not changed.").AppendLine();
        report.AppendLine("## Reproduction").AppendLine();
        report.AppendLine("```powershell").AppendLine(data.ExactCommand).AppendLine("```").AppendLine();
        report.AppendLine($"Started UTC: `{data.StartUtc:O}`; ended UTC: `{data.EndUtc:O}`; elapsed: `{data.EndUtc - data.StartUtc}`.");
        return report.ToString();
    }

    private static string BuildFreshReport(ValidationReportData data)
    {
        int violations = data.Findings.Count(item => item.Severity == "VIOLATION");
        int errors = data.Findings.Count(item => item.Severity == "ERROR");
        int unknown = data.Findings.Count(item => item.Severity == "UNSUPPORTED");
        int outside = data.SectionAnalysis.Pairs.Count(item => item.OutsideRadiusFour);
        int sectionStop = data.Findings.Count(item => item.RuleId == "SECTION_STOP_QUOTA" && item.Severity == "VIOLATION");
        StringBuilder report = new();
        report.AppendLine($"# JZ fresh candidate {data.Options.CandidateId} read-only validation").AppendLine();
        report.AppendLine($"**Overall conclusion:** `{data.Conclusion}`").AppendLine();
        report.AppendLine("## Identity and frozen input").AppendLine();
        report.AppendLine($"- Candidate fingerprint: `{data.Identity.ComputedFingerprint}`; accepted iteration: {data.Identity.ProgressIteration}; selector: `{data.Identity.Selector}`.");
        report.AppendLine($"- Input: `{Path.GetFullPath(data.Options.DataDirectory)}`; frozen bytes match: {data.FrozenInputMatches}; evidence unchanged during validation: {data.HashComparisons.All(item => item.Unchanged)}.");
        report.AppendLine($"- Witnesses: {data.Completeness.WitnessCount}/{data.Completeness.ExpectedRequirementCount}; exact key coverage: {data.Completeness.IsComplete}.").AppendLine();
        report.AppendLine("## Independent result").AppendLine();
        report.AppendLine($"- Hard violations: {data.HardViolationCount}; all violations: {violations}; errors: {errors}; unsupported: {unknown}.");
        report.AppendLine($"- Rule coverage complete: {data.CoverageComplete}; evidence complete: {data.EvidenceComplete}.");
        report.AppendLine($"- Section pairs checked: {data.SectionAnalysis.Pairs.Count}; outside radius four: {outside}; section-stop violations: {sectionStop}.");
        report.AppendLine("- The path parsed saved times and saved resource witnesses only. It did not initialize Gurobi, call Optimize, run a repairer, or select/replace a resource.").AppendLine();
        report.AppendLine("## Numerical policy").AppendLine();
        report.AppendLine($"Seconds; single-day absolute axis; tolerance `{data.Options.TimeToleranceSeconds.ToString("R", CultureInfo.InvariantCulture)}` seconds. Discrete IDs and stop states have no tolerance.").AppendLine();
        report.AppendLine("## Remaining evidence findings").AppendLine();
        if (data.Identity.Findings.Count == 0 && data.FrozenInputMismatches.Count == 0)
            report.AppendLine("- None.");
        foreach (CandidateEvidenceFinding finding in data.Identity.Findings)
            report.AppendLine($"- [{finding.Severity}] {finding.Code}: {finding.Message}");
        foreach (string mismatch in data.FrozenInputMismatches)
            report.AppendLine($"- [ERROR] frozen input: {mismatch}");
        report.AppendLine().AppendLine("## Reproduction").AppendLine();
        report.AppendLine("```powershell").AppendLine(data.ExactCommand).AppendLine("```").AppendLine();
        report.AppendLine($"Started UTC: `{data.StartUtc:O}`; ended UTC: `{data.EndUtc:O}`; elapsed: `{data.EndUtc - data.StartUtc}`.");
        return report.ToString();
    }

    private static void WriteSectionStopStatus(string path, ValidationReportData data)
    {
        using StreamWriter writer = NewCsv(path);
        WriteRow(writer, "RuleId", "TrainIndex", "OriginalStart", "OriginalEnd", "IncludeStart", "IncludeEnd",
            "CountedStopIds", "MinStops", "MaxStops", "ActualStops", "Status", "Detail");
        if (data.Checkpoint.Candidate is null)
            return;
        Dictionary<int, TrainRecord> trains = data.Instance.Trains.ToDictionary(train => train.TrainIndex);
        for (int index = 0; index < data.Instance.TrainSectionStopQuotaRules.Count; index++)
        {
            TrainSectionStopQuotaRule rule = data.Instance.TrainSectionStopQuotaRules[index];
            string id = $"section-stop-{index + 1:D3}";
            if (!trains.TryGetValue(rule.TrainIndex, out TrainRecord? train) ||
                !QuotaRulesValidator.TryCoveredStops(train, rule, out TrainStopRecord[] covered))
            {
                WriteRow(writer, id, rule.TrainIndex, rule.SectionStartStation, rule.SectionEndStation,
                    rule.IncludeStartStation, rule.IncludeEndStation, string.Empty, rule.MinStops, rule.MaxStops,
                    string.Empty, "ERROR", "Endpoint mapping failed.");
                continue;
            }
            int actual = covered.Count(stop => data.Checkpoint.Candidate.StopByStopId.GetValueOrDefault(stop.StopId) == 1);
            WriteRow(writer, id, rule.TrainIndex, rule.SectionStartStation, rule.SectionEndStation,
                rule.IncludeStartStation, rule.IncludeEndStation, string.Join('|', covered.Select(stop => stop.StopId)),
                rule.MinStops, rule.MaxStops, actual,
                actual >= rule.MinStops && actual <= rule.MaxStops ? "SATISFIED" : "VIOLATED",
                "Independent named-endpoint traversal; endpoint flags preserved.");
        }
    }

    private static void WriteManifest(string path, string outputDirectory, ValidationReportData data)
    {
        string[] files = Directory.GetFiles(outputDirectory).Where(file => !string.Equals(file, path, StringComparison.OrdinalIgnoreCase)).Order().ToArray();
        object manifest = new
        {
            candidateId = data.Options.CandidateId,
            provenanceMode = data.Options.ProvenanceMode.ToString(),
            conclusion = data.Conclusion.ToString(),
            exitCode = ValidationConclusionClassifier.ExitCode(data.Conclusion),
            command = data.ExactCommand,
            startUtc = data.StartUtc,
            endUtc = data.EndUtc,
            elapsedSeconds = (data.EndUtc - data.StartUtc).TotalSeconds,
            process = new { user = Environment.UserName, machine = Environment.MachineName, framework = Environment.Version.ToString(), architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString() },
            outputHashes = files.Select(file => new { file = Path.GetFileName(file), bytes = new FileInfo(file).Length, sha256 = Hash(file) })
        };
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(false));
    }

    private static StreamWriter NewCsv(string path) => new(path, false, new UTF8Encoding(true));
    private static void WriteRow(StreamWriter writer, params object?[] cells) =>
        writer.WriteLine(string.Join(',', cells.Select(cell => $"\"{(cell?.ToString() ?? string.Empty).Replace("\"", "\"\"")}\"")));
    private static string Hash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
