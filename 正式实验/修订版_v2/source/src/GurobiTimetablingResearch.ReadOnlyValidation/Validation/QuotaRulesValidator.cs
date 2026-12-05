using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public static class QuotaRulesValidator
{
    public static IReadOnlyList<ValidationFinding> Validate(TimetablingInstance instance, ReadOnlyCandidate candidate, double tolerance)
    {
        List<ValidationFinding> findings = [];
        foreach (StationStopQuotaRule rule in instance.StationStopQuotaRules)
        {
            TrainStopRecord[] domain = instance.TrainStops.Where(stop =>
                string.Equals(stop.StationName, rule.StationName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(stop.TrainType, rule.TrainType, StringComparison.OrdinalIgnoreCase)).ToArray();
            int count = domain.Count(stop => candidate.StopByStopId.GetValueOrDefault(stop.StopId) == 1 &&
                EventTime(stop, candidate) >= rule.StartTimeSeconds - tolerance &&
                EventTime(stop, candidate) <= rule.EndTimeSeconds + tolerance);
            if (count < rule.MinStops || count > rule.MaxStops)
            {
                double amount = count < rule.MinStops ? rule.MinStops - count : count - rule.MaxStops;
                findings.Add(Violation("STATION_STOP_QUOTA",
                    $"station={rule.StationName}|type={rule.TrainType}|window={rule.StartTimeSeconds}-{rule.EndTimeSeconds}",
                    $"{rule.MinStops} <= count <= {rule.MaxStops}", count.ToString(), amount,
                    "Data/JZ/车站时段停站次数.csv",
                    $"Counted {count} stopping events; origin uses departure, all other roles use arrival; bounds are inclusive."));
            }
        }

        Dictionary<int, TrainRecord> trains = instance.Trains.ToDictionary(train => train.TrainIndex);
        foreach (TrainSectionStopQuotaRule rule in instance.TrainSectionStopQuotaRules)
        {
            if (!trains.TryGetValue(rule.TrainIndex, out TrainRecord? train) || !TryCoveredStops(train, rule, out TrainStopRecord[] covered))
            {
                findings.Add(new ValidationFinding("SECTION_STOP_APPLICABILITY", "SECTION_STOP", "ERROR",
                    $"train={rule.TrainIndex}|{rule.SectionStartStation}-{rule.SectionEndStation}",
                    "Data/JZ/列车区段停站次数.csv", "rule endpoints found in train order", "unmatched", null,
                    "Validation/QuotaRulesValidator.cs", "Section-stop rule cannot be matched and is not treated as passed."));
                continue;
            }
            int count = covered.Count(stop => candidate.StopByStopId.GetValueOrDefault(stop.StopId) == 1);
            if (count < rule.MinStops || count > rule.MaxStops)
            {
                double amount = count < rule.MinStops ? rule.MinStops - count : count - rule.MaxStops;
                findings.Add(Violation("SECTION_STOP_QUOTA",
                    $"train={rule.TrainIndex}|{rule.SectionStartStation}-{rule.SectionEndStation}",
                    $"{rule.MinStops} <= count <= {rule.MaxStops}", count.ToString(), amount,
                    "Data/JZ/列车区段停站次数.csv",
                    $"Covered stops={string.Join('|', covered.Select(stop => stop.StopId))}; endpoint inclusion follows the two input flags."));
            }
        }
        return findings;
    }

    public static bool TryCoveredStops(TrainRecord train, TrainSectionStopQuotaRule rule, out TrainStopRecord[] covered)
    {
        int start = train.OrderedStops.ToList().FindIndex(stop => string.Equals(stop.StationName, rule.SectionStartStation, StringComparison.OrdinalIgnoreCase));
        int end = train.OrderedStops.ToList().FindIndex(stop => string.Equals(stop.StationName, rule.SectionEndStation, StringComparison.OrdinalIgnoreCase));
        if (start < 0 || end < 0)
        {
            covered = [];
            return false;
        }
        int first;
        int last;
        if (start <= end)
        {
            first = rule.IncludeStartStation ? start : start + 1;
            last = rule.IncludeEndStation ? end : end - 1;
        }
        else
        {
            first = rule.IncludeEndStation ? end : end + 1;
            last = rule.IncludeStartStation ? start : start - 1;
        }
        covered = first > last ? [] : train.OrderedStops.Skip(first).Take(last - first + 1).ToArray();
        return true;
    }

    private static double EventTime(TrainStopRecord stop, ReadOnlyCandidate candidate) => stop.StopRole == TrainStopRole.Origin
        ? candidate.DepartureSecondsByStopId[stop.StopId]
        : candidate.ArrivalSecondsByStopId[stop.StopId];

    private static ValidationFinding Violation(string rule, string id, string expected, string actual, double amount,
        string source, string detail) => new(rule, rule.StartsWith("SECTION", StringComparison.Ordinal) ? "SECTION_STOP" : "QUOTA",
        "VIOLATION", id, source, expected, actual, amount, source, detail);
}
