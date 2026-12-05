using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.ReadOnlyValidation.Evidence;
using GurobiTimetablingResearch.ReadOnlyValidation.Cli;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public static class CoverageTracker
{
    public static IReadOnlyList<ConstraintCoverageRow> Build(
        TimetablingInstance instance,
        CandidateCompletenessResult completeness,
        SectionRelationshipAnalysis section,
        HistoricalModelCoverage historical,
        IReadOnlyList<ValidationFinding> findings,
        bool inputSchemaComplete,
        bool frozenInputMatches,
        bool identityHasErrors,
        CandidateProvenanceMode provenanceMode)
    {
        int intermediate = instance.TrainStops.Count(stop => stop.StopRole == TrainStopRole.Intermediate);
        int traversals = instance.Trains.Sum(train => Math.Max(0, train.OrderedStops.Count - 1));
        int applicableEvents = instance.TrainStops.Sum(stop => stop.StopRole == TrainStopRole.Intermediate ? 2 : 1);
        int outside = section.Pairs.Count(pair => pair.OutsideRadiusFour && pair.SameDirection);
        int outsideModeled = section.Pairs.Count(pair => pair.OutsideRadiusFour && pair.SameDirection && historical.SectionPairKeys.Contains(pair.PairKey));
        int singleTrackOpposing = section.Pairs.Count(pair => !pair.SameDirection &&
            instance.SectionByName[pair.SectionName].SectionType.Contains("\u5355\u7ebf", StringComparison.OrdinalIgnoreCase));
        int stationOrderPairs = instance.TrainStops.Where(stop => stop.StopRole == TrainStopRole.Intermediate)
            .GroupBy(stop => stop.StationName, StringComparer.OrdinalIgnoreCase)
            .Sum(group => group.Count() * (group.Count() - 1) / 2);
        int maintenanceApplications = CountMaintenanceApplications(instance);
        int reversedSectionStopRules = CountReversedSectionStopRules(instance);
        bool hasSlowScale = instance.TrainStops.Any(stop => !string.IsNullOrWhiteSpace(stop.SlowScaleName));

        List<ConstraintCoverageRow> rows =
        [
            Row("INPUT_SCHEMA", "INPUT", 17, 17, inputSchemaComplete ? "COMPLETE" : "INCOMPLETE",
                "N/A", frozenInputMatches ? "Frozen manifest matches current input bytes." : "Frozen manifest mismatch.", "Data/JZ + frozen manifest"),
            Row("CANDIDATE_IDENTITY", "EVIDENCE", 1, identityHasErrors ? 0 : 1, identityHasErrors ? "INCOMPLETE" : "COMPLETE",
                "N/A", "Checkpoint, arm manifest, run identity, and progress are correlated.", "CandidateIdentityVerifier.Verify"),
            Row("WITNESS_COMPLETENESS", "RESOURCE", completeness.ExpectedRequirementCount,
                completeness.Rows.Count(row => row.Kind == "MATCHED"), completeness.IsComplete ? "COMPLETE" : "INCOMPLETE",
                "N/A", $"Saved witness count={completeness.WitnessCount}.", "CandidateCompletenessValidator.Validate"),
            RuleRow("TIME_WINDOWS_AND_AXIS", "TEMPORAL", applicableEvents, findings, "TIME_WINDOW_", "Current builder bounds; independently enumerated for applicable events only.", "TemporalRulesValidator.Validate"),
            RuleRow("STOP_HARD_DOMAIN", "STOP", instance.TrainStops.Count, findings, "STOP_HARD_DOMAIN", "Current builder variable bounds; independently enumerated.", "TemporalRulesValidator.Validate"),
            RuleRow("NORMAL_DWELL", "DWELL", intermediate, findings, "NORMAL_DWELL", historical.MinDwellConstraintCount == intermediate && historical.MaxDwellConstraintCount == intermediate
                ? $"P inventory has {historical.MinDwellConstraintCount} min and {historical.MaxDwellConstraintCount} max names; coefficients not proven by names."
                : $"P inventory counts differ: min={historical.MinDwellConstraintCount}, max={historical.MaxDwellConstraintCount}.", "TemporalRulesValidator.Validate"),
            RuleRow("STATION_STOP_QUOTA", "QUOTA", instance.StationStopQuotaRules.Count, findings, "STATION_STOP_QUOTA", "Current implementation present; independently enumerated.", "QuotaRulesValidator.Validate"),
            RuleRow("SECTION_STOP_QUOTA", "SECTION_STOP", instance.TrainSectionStopQuotaRules.Count, findings, "SECTION_STOP_",
                provenanceMode == CandidateProvenanceMode.FreshFrozen
                    ? $"Fresh constraint inventory contains {historical.SectionStopConstraintCount} section_stop names for {instance.TrainSectionStopQuotaRules.Count} rules; {reversedSectionStopRules} named endpoint pairs are reversed in travel order and are handled direction-independently."
                    : historical.SectionStopConstraintCount == 0
                        ? $"P final constraint inventory contains zero section_stop names; historical builder skipped start-index>end-index and {reversedSectionStopRules} current rules are reversed in travel order."
                        : $"P inventory contains {historical.SectionStopConstraintCount} section_stop names.", "QuotaRulesValidator.Validate"),
            RuleRow("SECTION_RUNTIME", "RUNTIME", traversals, findings, "SECTION_RUNTIME_", "Independent base/start/stop formula.", "RuntimeMaintenanceValidator.Validate"),
            RuleRow("TRAIN_SECTION_TRAVEL_TIME", "TRAVEL_TIME", instance.TrainSectionTravelTimeLimitRules.Count, findings, "TRAIN_SECTION_TRAVEL_TIME", "Independent elapsed-time formula.", "RuntimeMaintenanceValidator.Validate"),
            RuleRow("MAINTENANCE_WINDOW", "MAINTENANCE", maintenanceApplications, findings, "MAINTENANCE_WINDOW", "Matching section/direction windows enumerated from input.", "RuntimeMaintenanceValidator.Validate"),
            RuleRow("ALL_SECTION_RELATIONSHIPS", "SECTION", section.Pairs.Count, findings, "SECTION_", $"Historical P pair inventory has {historical.SectionPairKeys.Count} distinct section pairs.", "SectionRelationshipValidator.Analyze"),
            Row("OUTSIDE_RADIUS_FOUR", "HEADWAY", outside, outside, "COMPLETE",
                outsideModeled == outside ? "P_INVENTORY_ALL_FOUND" : $"P_INVENTORY_MISSING_{outside - outsideModeled}_OF_{outside}",
                "Full input-derived pair set is checked regardless of historical radius/rank.", "SectionRelationshipValidator.Analyze"),
            RuleRow("SINGLE_TRACK_OPPOSING", "SECTION", singleTrackOpposing, findings, "SINGLE_TRACK_OPPOSITE_DIRECTION", "Current model inventory comparison is not reconstructed from names.", "SectionRelationshipValidator.Analyze"),
            Row("STATION_EXACT_ROUTE_HEADWAY", "HEADWAY", section.StationEventPairsChecked + section.StationEventPairsWithoutOrder,
                section.StationEventPairsChecked, section.StationEventPairsWithoutOrder == 0 ? "COMPLETE" : "INCOMPLETE",
                $"Missing ordered route rows={section.OrderedRoutePairsMissing}.",
                $"Selected event pairs without physical order evidence={section.StationEventPairsWithoutOrder}.", "SectionRelationshipValidator.Analyze"),
            RuleRow("TRACK_ROUTE_LEGALITY_AND_CONFLICT", "RESOURCE", instance.TrainStops.Count, findings, "RESOURCE_", "Selected witness values checked without resource selection.", "ResourceAssignmentValidator.Validate"),
            RuleRow("NO_OVERTAKE_AND_ADJACENT_ORDER", "OVERTAKING", stationOrderPairs, findings, "NO_OVERTAKE", $"P inventory no_overtake names={historical.NoOvertakeConstraintCount}.", "SectionRelationshipValidator.Analyze"),
            Row("SLOW_SCALE", "RUNTIME", hasSlowScale ? instance.TrainStops.Count(stop => !string.IsNullOrWhiteSpace(stop.SlowScaleName)) : 0,
                hasSlowScale ? 0 : 0, hasSlowScale ? "UNSUPPORTED" : "N/A", "N/A",
                hasSlowScale ? "Applicable slow-scale fields require an explicit normalized formula." : "No nonempty slow-scale field in the loaded JZ demands.", "RuntimeMaintenanceValidator.Validate")
        ];
        return rows;
    }

    private static int CountMaintenanceApplications(TimetablingInstance instance)
    {
        int count = 0;
        foreach (TrainRecord train in instance.Trains)
        for (int index = 0; index < train.OrderedStops.Count - 1; index++)
        {
            TrainStopRecord first = train.OrderedStops[index];
            TrainStopRecord second = train.OrderedStops[index + 1];
            if (string.IsNullOrWhiteSpace(second.IncomingSectionName) || !instance.SectionByName.TryGetValue(second.IncomingSectionName, out SectionRecord? section)) continue;
            TravelDirection direction = RuntimeMaintenanceValidator.DetermineDirection(section, first.StationName, second.StationName);
            count += instance.MaintenanceWindows.Count(window => string.Equals(window.SectionName, section.SectionName, StringComparison.OrdinalIgnoreCase) && window.Direction == direction);
        }
        return count;
    }

    private static int CountReversedSectionStopRules(TimetablingInstance instance)
    {
        Dictionary<int, TrainRecord> trains = instance.Trains.ToDictionary(train => train.TrainIndex);
        return instance.TrainSectionStopQuotaRules.Count(rule => trains.TryGetValue(rule.TrainIndex, out TrainRecord? train) &&
            train.OrderedStops.ToList().FindIndex(stop => string.Equals(stop.StationName, rule.SectionStartStation, StringComparison.OrdinalIgnoreCase)) >
            train.OrderedStops.ToList().FindIndex(stop => string.Equals(stop.StationName, rule.SectionEndStation, StringComparison.OrdinalIgnoreCase)));
    }

    private static ConstraintCoverageRow RuleRow(string id, string family, int count,
        IReadOnlyList<ValidationFinding> findings, string findingPrefix, string modelStatus, string source)
    {
        bool unsupported = findings.Any(f => f.Severity is "ERROR" or "UNSUPPORTED" &&
            f.RuleId.StartsWith(findingPrefix, StringComparison.Ordinal));
        return Row(id, family, count, unsupported ? Math.Max(0, count - 1) : count,
            unsupported ? "INCOMPLETE" : "COMPLETE", modelStatus,
            $"Independent findings with prefix {findingPrefix}: {findings.Count(f => f.RuleId.StartsWith(findingPrefix, StringComparison.Ordinal))}.", source);
    }

    private static ConstraintCoverageRow Row(string id, string family, int enumerated, int checkedCount,
        string status, string model, string evidence, string source) =>
        new(id, family, enumerated == 0 ? "N/A" : "APPLICABLE", enumerated, checkedCount, status, model, evidence, source);
}
