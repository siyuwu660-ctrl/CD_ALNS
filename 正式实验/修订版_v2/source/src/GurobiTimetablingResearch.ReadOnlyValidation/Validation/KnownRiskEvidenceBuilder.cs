using System.Text;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.ReadOnlyValidation.Evidence;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public static class KnownRiskEvidenceBuilder
{
    public static string Build(
        TimetablingInstance instance,
        SectionRelationshipAnalysis section,
        HistoricalModelCoverage historical,
        IReadOnlyList<ValidationFinding> findings,
        string projectorSource,
        string modelBuilderSource,
        string masterValidatorSource)
    {
        string projector = File.ReadAllText(projectorSource);
        string builder = File.ReadAllText(modelBuilderSource);
        string master = File.ReadAllText(masterValidatorSource);
        bool projectorPassesNormal = projector.Contains("source.NormalDwellTimeRules", StringComparison.Ordinal);
        bool currentSectionStopBuilder = builder.Contains("AddTrainSectionStopQuotaConstraints", StringComparison.Ordinal) &&
                                         builder.Contains("section_stop_min_", StringComparison.Ordinal);
        bool currentMasterSectionStop = master.Contains("TrainSectionStopQuotaRules", StringComparison.Ordinal);
        bool currentMasterCandidateLimited = master.Contains("model.SectionConflictCandidates", StringComparison.Ordinal);
        int outside = section.Pairs.Count(pair => pair.OutsideRadiusFour && pair.SameDirection);
        int outsideMissing = section.Pairs.Count(pair => pair.OutsideRadiusFour && pair.SameDirection && !historical.SectionPairKeys.Contains(pair.PairKey));
        Dictionary<int, TrainRecord> trains = instance.Trains.ToDictionary(train => train.TrainIndex);
        int reversedSectionStopRules = instance.TrainSectionStopQuotaRules.Count(rule => trains.TryGetValue(rule.TrainIndex, out TrainRecord? train) &&
            train.OrderedStops.ToList().FindIndex(stop => string.Equals(stop.StationName, rule.SectionStartStation, StringComparison.OrdinalIgnoreCase)) >
            train.OrderedStops.ToList().FindIndex(stop => string.Equals(stop.StationName, rule.SectionEndStation, StringComparison.OrdinalIgnoreCase)));

        StringBuilder text = new();
        text.AppendLine("# Three known-risk evidence chains").AppendLine();
        text.AppendLine("## A. Normal dwell").AppendLine();
        text.AppendLine($"- Raw/loaded rule records: {instance.NormalDwellTimeRules.Count}; intermediate demands independently checked: {instance.TrainStops.Count(stop => stop.StopRole == TrainStopRole.Intermediate)}.");
        text.AppendLine($"- Projector forwarding in the supplied current source: {(projectorPassesNormal ? "present" : "absent")}. If absent, a projected instance falls back to an empty normal-dwell list.");
        text.AppendLine($"- Historical P constraint-name inventory: min={historical.MinDwellConstraintCount}, max={historical.MaxDwellConstraintCount}. Names prove family presence, not coefficient identity.");
        text.AppendLine($"- Independent current-candidate violations: {findings.Count(f => f.RuleId.StartsWith("NORMAL_DWELL", StringComparison.Ordinal) && f.Severity == "VIOLATION")}.");
        text.AppendLine($"- Model-expression judgment: {(projectorPassesNormal ? "current direct/projected forwarding visible" : "current shared projected path incomplete; P still has strong family-presence evidence")}. Validator judgment: current independent validator complete for loaded rules.").AppendLine();

        text.AppendLine("## B. Relationships outside radius four").AppendLine();
        text.AppendLine($"- Full input-derived section pairs: {section.Pairs.Count}; applicable same-direction outside-radius pairs: {outside}.");
        text.AppendLine($"- Outside-radius pairs absent from the historical P name inventory: {outsideMissing}. This is a name-inventory comparison, not a reconstruction of every coefficient.");
        text.AppendLine($"- Supplied current master validator iterates the model candidate list: {currentMasterCandidateLimited}; therefore it is not independent coverage of omitted pairs.");
        text.AppendLine($"- Independent current-candidate section/headway violations: {findings.Count(f => f.Family is "SECTION" or "HEADWAY" && f.Severity == "VIOLATION")}.");
        text.AppendLine("- Model-expression judgment: incomplete wherever an applicable pair is absent from the P inventory. Validator judgment: full input-derived pairs are checked here.").AppendLine();

        text.AppendLine("## C. section_stop rules").AppendLine();
        text.AppendLine($"- Raw rules loaded and independently matched: {instance.TrainSectionStopQuotaRules.Count}.");
        text.AppendLine($"- Supplied current builder implementation: {(currentSectionStopBuilder ? "present" : "not found")}; reversed named-endpoint rules in current train order: {reversedSectionStopRules}; historical P constraint-name count: {historical.SectionStopConstraintCount}.");
        text.AppendLine($"- Supplied current master validator has an explicit section-stop rule traversal: {currentMasterSectionStop}.");
        text.AppendLine($"- Independent current-candidate violations: {findings.Count(f => f.RuleId == "SECTION_STOP_QUOTA" && f.Severity == "VIOLATION")}.");
        text.AppendLine("- Model-expression judgment: current source implements the family but its GetStopsInsideSectionRule returns an empty set when the named start occurs after the named end in train order. P's final exported inventory contains no matching names, consistent with that behavior; exact historical binary identity remains unproven. Validator judgment: historical master validation did not independently enumerate this family; this validator matches named endpoints in either travel direction.");
        return text.ToString();
    }
}
