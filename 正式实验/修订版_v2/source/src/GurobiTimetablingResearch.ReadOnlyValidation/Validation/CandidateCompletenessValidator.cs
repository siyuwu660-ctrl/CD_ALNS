using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public sealed record WitnessCompletenessRow(
    string Kind,
    string RequirementId,
    int ExpectedCount,
    int ActualCount,
    string Detail);

public sealed record CandidateCompletenessResult(
    int ExpectedRequirementCount,
    int WitnessCount,
    IReadOnlyList<WitnessCompletenessRow> Rows)
{
    public bool IsComplete => Rows.All(row => row.Kind == "MATCHED");
}

public static class CandidateCompletenessValidator
{
    public static CandidateCompletenessResult Validate(TimetablingInstance instance, ReadOnlyCandidate candidate)
    {
        Dictionary<string, int> expected = instance.TrainStops
            .GroupBy(stop => stop.StopId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> witnesses = candidate.Witnesses
            .GroupBy(witness => witness.RequirementId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        List<WitnessCompletenessRow> rows = [];

        foreach (string key in expected.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase))
        {
            int actual = witnesses.GetValueOrDefault(key);
            string kind = expected[key] != 1 ? "DUPLICATE_INPUT_REQUIREMENT" : actual == 0 ? "MISSING_WITNESS" :
                actual > 1 ? "DUPLICATE_WITNESS" : "MATCHED";
            rows.Add(new WitnessCompletenessRow(kind, key, expected[key], actual,
                $"Input demand multiplicity={expected[key]}, saved witness multiplicity={actual}."));
        }

        foreach ((string key, int count) in witnesses.Where(item => !expected.ContainsKey(item.Key))
                     .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            rows.Add(new WitnessCompletenessRow("EXTRA_WITNESS", key, 0, count,
                $"Saved witness has no demand in frozen input; multiplicity={count}."));
        }

        AddTimetableKeyRows("ARRIVAL", candidate.ArrivalSecondsByStopId.Keys, expected, rows);
        AddTimetableKeyRows("DEPARTURE", candidate.DepartureSecondsByStopId.Keys, expected, rows);
        AddTimetableKeyRows("STOP", candidate.StopByStopId.Keys, expected, rows);
        return new CandidateCompletenessResult(expected.Values.Sum(), candidate.Witnesses.Count, rows);
    }

    private static void AddTimetableKeyRows(
        string family,
        IEnumerable<string> actualKeys,
        IReadOnlyDictionary<string, int> expected,
        ICollection<WitnessCompletenessRow> rows)
    {
        HashSet<string> actual = actualKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string missing in expected.Keys.Where(key => !actual.Contains(key)))
            rows.Add(new WitnessCompletenessRow($"MISSING_{family}", missing, 1, 0, $"Saved {family.ToLowerInvariant()} value is missing."));
        foreach (string extra in actual.Where(key => !expected.ContainsKey(key)))
            rows.Add(new WitnessCompletenessRow($"EXTRA_{family}", extra, 0, 1, $"Saved {family.ToLowerInvariant()} key is not in frozen input."));
    }
}
