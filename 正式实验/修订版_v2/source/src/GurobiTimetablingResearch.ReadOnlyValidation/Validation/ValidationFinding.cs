namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public sealed record ValidationFinding(
    string RuleId,
    string Family,
    string Severity,
    string BusinessObject,
    string InputBasis,
    string ExpectedRelation,
    string ActualValue,
    double? ViolationAmount,
    string SourceLocation,
    string Detail);

public sealed record ConstraintCoverageRow(
    string RuleId,
    string Family,
    string Applicability,
    int EnumeratedObjects,
    int CheckedObjects,
    string ValidatorStatus,
    string ModelExpressionStatus,
    string Evidence,
    string SourceLocation);
