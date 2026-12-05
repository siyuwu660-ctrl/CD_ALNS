using GurobiTimetablingResearch.ReadOnlyValidation.Validation;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Application;

public enum ValidationConclusion
{
    VALIDATED_FEASIBLE,
    VALIDATED_VIOLATIONS,
    VALIDATION_INCOMPLETE,
    VALIDATION_ERROR
}

public static class ValidationConclusionClassifier
{
    // Diagnostic families do not exempt detected violations from acceptance.
    public static int CountViolations(IEnumerable<ValidationFinding> findings) =>
        findings.Count(finding => finding.Severity == "VIOLATION");

    public static ValidationConclusion Resolve(
        bool executionError,
        int violationCount,
        bool evidenceComplete,
        bool coverageComplete,
        bool hashesUnchanged)
    {
        if (executionError || !hashesUnchanged) return ValidationConclusion.VALIDATION_ERROR;
        if (violationCount > 0) return ValidationConclusion.VALIDATED_VIOLATIONS;
        if (!evidenceComplete || !coverageComplete) return ValidationConclusion.VALIDATION_INCOMPLETE;
        return ValidationConclusion.VALIDATED_FEASIBLE;
    }

    public static int ExitCode(ValidationConclusion conclusion) => conclusion switch
    {
        ValidationConclusion.VALIDATED_FEASIBLE => 0,
        ValidationConclusion.VALIDATED_VIOLATIONS => 2,
        ValidationConclusion.VALIDATION_INCOMPLETE => 3,
        _ => 4
    };
}
