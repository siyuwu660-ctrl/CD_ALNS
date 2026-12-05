using System.Text.RegularExpressions;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Evidence;

public sealed record HistoricalModelCoverage(
    IReadOnlySet<string> SectionPairKeys,
    int MinDwellConstraintCount,
    int MaxDwellConstraintCount,
    int SectionStopConstraintCount,
    int NoOvertakeConstraintCount,
    long ConstraintRowsRead,
    IReadOnlyDictionary<string, int> FamilyCounts);

public static partial class HistoricalModelCoverageReader
{
    public static HistoricalModelCoverage Read(string path)
    {
        HashSet<string> pairs = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> families = new(StringComparer.OrdinalIgnoreCase);
        int minDwell = 0, maxDwell = 0, sectionStop = 0, noOvertake = 0;
        long rows = 0;
        foreach (string line in File.ReadLines(path).Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            rows++;
            string name = line.Split(',', 2)[0].Trim('"');
            if (name.StartsWith("min_dwell_", StringComparison.Ordinal)) minDwell++;
            if (name.StartsWith("max_dwell_", StringComparison.Ordinal)) maxDwell++;
            if (name.StartsWith("section_stop_", StringComparison.Ordinal)) sectionStop++;
            if (name.StartsWith("no_overtake_", StringComparison.Ordinal)) noOvertake++;
            Match pair = SectionPairRegex().Match(name);
            if (pair.Success)
            {
                int first = int.Parse(pair.Groups["first"].Value, System.Globalization.CultureInfo.InvariantCulture);
                int second = int.Parse(pair.Groups["second"].Value, System.Globalization.CultureInfo.InvariantCulture);
                pairs.Add($"{pair.Groups["section"].Value}::{Math.Min(first, second)}::{Math.Max(first, second)}");
            }
            string family = name.Split('_', 2)[0];
            families[family] = families.GetValueOrDefault(family) + 1;
        }
        return new HistoricalModelCoverage(pairs, minDwell, maxDwell, sectionStop, noOvertake, rows, families);
    }

    [GeneratedRegex("^headway_fwd_sec_(?<section>.+)_t(?<first>\\d+)_t(?<second>\\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SectionPairRegex();
}
