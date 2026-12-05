using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public static class RuntimeMaintenanceValidator
{
    public static IReadOnlyList<ValidationFinding> Validate(
        TimetablingInstance instance,
        ReadOnlyCandidate candidate,
        double runningTimeSupplementRatio,
        double tolerance)
    {
        List<ValidationFinding> findings = [];
        foreach (TrainRecord train in instance.Trains)
        {
            for (int index = 0; index < train.OrderedStops.Count - 1; index++)
            {
                TrainStopRecord current = train.OrderedStops[index];
                TrainStopRecord next = train.OrderedStops[index + 1];
                string id = $"train={train.TrainIndex}|section={next.IncomingSectionName}|{current.StopId}->{next.StopId}";
                if (!TryResolveRunRule(instance, current, next, out RunTimeRule? rule, out string? error))
                {
                    findings.Add(Error("SECTION_RUNTIME_RULE_MATCH", "RUNTIME", id, error!));
                    continue;
                }
                double realized = candidate.ArrivalSecondsByStopId[next.StopId] - candidate.DepartureSecondsByStopId[current.StopId];
                int required = rule!.RunTimeSeconds +
                               (candidate.StopByStopId[current.StopId] == 1 ? rule.StartAddSeconds : 0) +
                               (candidate.StopByStopId[next.StopId] == 1 ? rule.StopAddSeconds : 0);
                int maximumSupplement = (int)Math.Ceiling(rule.RunTimeSeconds * runningTimeSupplementRatio);
                if (realized < required - tolerance)
                    findings.Add(Violation("SECTION_RUNTIME_MIN", "RUNTIME", id, $"runtime >= {required}", realized.ToString("R"), required - realized,
                        "Data/JZ/运行标尺.csv + saved stop states", "Realized section runtime is below the exact base/start/stop requirement."));
                if (realized > required + maximumSupplement + tolerance)
                    findings.Add(Violation("SECTION_RUNTIME_SUPPLEMENT_LIMIT", "ALGORITHM_CONFIG", id,
                        $"runtime <= {required}+ceil({rule.RunTimeSeconds}*{runningTimeSupplementRatio:R})={required + maximumSupplement}",
                        realized.ToString("R"), realized - required - maximumSupplement,
                        "checkpoint runningTimeSupplementRatio", "Algorithm supplement limit is diagnosed separately from the base business runtime."));

                string supplementKey = $"{train.TrainIndex}::{next.IncomingSectionName}";
                if (!candidate.RunningTimeSupplementSecondsByKey.TryGetValue(supplementKey, out double savedSupplement))
                    findings.Add(Error("RUNTIME_SUPPLEMENT_EVIDENCE", "ALGORITHM_CONFIG", id, $"Saved supplement key '{supplementKey}' is missing."));
                else if (Math.Abs((required + savedSupplement) - realized) > tolerance)
                    findings.Add(Violation("RUNTIME_SUPPLEMENT_IDENTITY", "ALGORITHM_CONFIG", id,
                        "realized=required+savedSupplement", $"realized={realized:R}, required={required}, saved={savedSupplement:R}",
                        Math.Abs((required + savedSupplement) - realized), "checkpoint runningTimeSupplementSecondsByKey",
                        "Saved supplement does not reproduce the saved section runtime."));

                if (!string.IsNullOrWhiteSpace(next.SlowScaleName))
                    findings.Add(new ValidationFinding("SLOW_SCALE_UNSUPPORTED", "RUNTIME", "UNSUPPORTED", id,
                        "Data/JZ/慢行标尺.csv|列车.csv", "explicit slow-scale formula", next.SlowScaleName!, null,
                        "Validation/RuntimeMaintenanceValidator.cs", "A nonempty slow scale is present but is not represented by the normalized domain loader."));

                if (instance.SectionByName.TryGetValue(next.IncomingSectionName!, out SectionRecord? section))
                {
                    TravelDirection direction = DetermineDirection(section, current.StationName, next.StationName);
                    foreach (MaintenanceWindowRule window in instance.MaintenanceWindows.Where(window =>
                                 string.Equals(window.SectionName, section.SectionName, StringComparison.OrdinalIgnoreCase) && window.Direction == direction))
                    {
                        double departure = candidate.DepartureSecondsByStopId[current.StopId];
                        double arrival = candidate.ArrivalSecondsByStopId[next.StopId];
                        if (!(arrival <= window.StartTimeSeconds + tolerance || departure >= window.EndTimeSeconds - tolerance))
                            findings.Add(Violation("MAINTENANCE_WINDOW", "MAINTENANCE", id,
                                $"arrival <= {window.StartTimeSeconds} OR departure >= {window.EndTimeSeconds}",
                                $"departure={departure:R}, arrival={arrival:R}",
                                Math.Min(arrival - window.StartTimeSeconds, window.EndTimeSeconds - departure),
                                "Data/JZ/天窗.csv", $"Traversal intersects a matching {direction} maintenance window; endpoint flags are preserved separately."));
                    }
                }
            }
        }

        Dictionary<int, TrainRecord> trains = instance.Trains.ToDictionary(train => train.TrainIndex);
        foreach (TrainSectionTravelTimeLimitRule rule in instance.TrainSectionTravelTimeLimitRules)
        {
            string id = $"train={rule.TrainIndex}|{rule.SectionStartStation}-{rule.SectionEndStation}";
            if (!trains.TryGetValue(rule.TrainIndex, out TrainRecord? train))
            {
                findings.Add(Error("TRAVEL_TIME_RULE_MATCH", "TRAVEL_TIME", id, "Rule train is absent."));
                continue;
            }
            TrainStopRecord? start = train.OrderedStops.FirstOrDefault(stop => string.Equals(stop.StationName, rule.SectionStartStation, StringComparison.OrdinalIgnoreCase));
            TrainStopRecord? end = train.OrderedStops.FirstOrDefault(stop => string.Equals(stop.StationName, rule.SectionEndStation, StringComparison.OrdinalIgnoreCase));
            if (start is null || end is null || start.StationOrder >= end.StationOrder)
            {
                findings.Add(Error("TRAVEL_TIME_RULE_MATCH", "TRAVEL_TIME", id, "Rule endpoints are absent or reversed in train order."));
                continue;
            }
            double elapsed = candidate.ArrivalSecondsByStopId[end.StopId] - candidate.DepartureSecondsByStopId[start.StopId];
            if (elapsed > rule.MaxTravelTimeSeconds + tolerance)
                findings.Add(Violation("TRAIN_SECTION_TRAVEL_TIME_MAX", "TRAVEL_TIME", id,
                    $"elapsed <= {rule.MaxTravelTimeSeconds}", elapsed.ToString("R"), elapsed - rule.MaxTravelTimeSeconds,
                    "Data/JZ/列车区段旅行时间要求.csv", "Elapsed time is destination arrival minus origin departure."));
        }
        return findings;
    }

    private static bool TryResolveRunRule(TimetablingInstance instance, TrainStopRecord current, TrainStopRecord next,
        out RunTimeRule? rule, out string? error)
    {
        rule = null;
        error = null;
        if (string.IsNullOrWhiteSpace(next.IncomingSectionName) || !instance.SectionByName.TryGetValue(next.IncomingSectionName, out SectionRecord? section))
        {
            error = "Incoming section is missing or unknown.";
            return false;
        }
        TravelDirection direction;
        try { direction = DetermineDirection(section, current.StationName, next.StationName); }
        catch (InvalidDataException exception) { error = exception.Message; return false; }
        if (string.IsNullOrWhiteSpace(next.RunScaleName))
        {
            error = "Run scale is missing.";
            return false;
        }
        rule = instance.RunTimeRules.FirstOrDefault(item =>
            string.Equals(item.ScaleName, next.RunScaleName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.SectionName, next.IncomingSectionName, StringComparison.OrdinalIgnoreCase) && item.Direction == direction);
        if (rule is null) error = $"No runtime rule for scale={next.RunScaleName}, section={next.IncomingSectionName}, direction={direction}.";
        return rule is not null;
    }

    public static TravelDirection DetermineDirection(SectionRecord section, string previousStation, string nextStation)
    {
        if (string.Equals(section.FromStation, previousStation, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(section.ToStation, nextStation, StringComparison.OrdinalIgnoreCase)) return section.DirectionTag;
        if (string.Equals(section.ToStation, previousStation, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(section.FromStation, nextStation, StringComparison.OrdinalIgnoreCase))
            return section.DirectionTag == TravelDirection.Up ? TravelDirection.Down :
                section.DirectionTag == TravelDirection.Down ? TravelDirection.Up : TravelDirection.Unknown;
        throw new InvalidDataException($"Section '{section.SectionName}' does not connect '{previousStation}' to '{nextStation}'.");
    }

    private static ValidationFinding Error(string rule, string family, string id, string detail) =>
        new(rule, family, "ERROR", id, "Data/JZ", "rule can be matched exactly", "unmatched", null,
            "Validation/RuntimeMaintenanceValidator.cs", detail);
    private static ValidationFinding Violation(string rule, string family, string id, string expected, string actual,
        double? amount, string source, string detail) => new(rule, family, "VIOLATION", id, source, expected, actual, amount, source, detail);
}
