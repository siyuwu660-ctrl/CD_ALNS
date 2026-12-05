using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Validation;

public static class TemporalRulesValidator
{
    public static IReadOnlyList<ValidationFinding> Validate(
        TimetablingInstance instance,
        ReadOnlyCandidate candidate,
        IReadOnlySet<string> actuallyOvertakenStopIds,
        double tolerance)
    {
        List<ValidationFinding> findings = [];
        double axisMinimum = instance.TrainStops.SelectMany(stop => new double?[]
            {
                stop.StopRole == TrainStopRole.Origin ? null : stop.EarliestArrSeconds,
                stop.StopRole == TrainStopRole.Destination ? null : stop.EarliestDepSeconds
            }).Where(value => value.HasValue).Min(value => value!.Value);
        double axisMaximum = instance.TrainStops.SelectMany(stop => new double?[]
            {
                stop.StopRole == TrainStopRole.Origin ? null : stop.LatestArrSeconds,
                stop.StopRole == TrainStopRole.Destination ? null : stop.LatestDepSeconds
            }).Where(value => value.HasValue).Max(value => value!.Value);
        foreach (TrainStopRecord stop in instance.TrainStops)
        {
            if (!candidate.ArrivalSecondsByStopId.TryGetValue(stop.StopId, out double arrival) ||
                !candidate.DepartureSecondsByStopId.TryGetValue(stop.StopId, out double departure) ||
                !candidate.StopByStopId.TryGetValue(stop.StopId, out int isStop))
            {
                findings.Add(Violation("TIMETABLE_VALUE_MISSING", "TEMPORAL", stop.StopId, "all saved values present", "missing", null,
                    "checkpoint acceptedSnapshot", "A required timetable value is absent."));
                continue;
            }

            bool arrivalApplicable = stop.StopRole != TrainStopRole.Origin;
            bool departureApplicable = stop.StopRole != TrainStopRole.Destination;
            if (arrivalApplicable) CheckRange("TIME_WINDOW_ARRIVAL", stop.StopId, arrival, stop.EarliestArrSeconds, stop.LatestArrSeconds, tolerance,
                "Data/JZ/列车.csv:最早到达时刻/最晚到达时刻", findings);
            if (departureApplicable) CheckRange("TIME_WINDOW_DEPARTURE", stop.StopId, departure, stop.EarliestDepSeconds, stop.LatestDepSeconds, tolerance,
                "Data/JZ/列车.csv:最早出发时刻/最晚出发时刻", findings);
            bool arrivalOutsideAxis = arrivalApplicable && (arrival < axisMinimum - tolerance || arrival > axisMaximum + tolerance);
            bool departureOutsideAxis = departureApplicable && (departure < axisMinimum - tolerance || departure > axisMaximum + tolerance);
            if (arrivalOutsideAxis || departureOutsideAxis)
                findings.Add(Violation("TIME_AXIS", "TEMPORAL", stop.StopId, $"{axisMinimum:R} <= applicable event <= {axisMaximum:R} without implicit wrap",
                    $"applicable-arr={arrivalApplicable}:{arrival:R}, applicable-dep={departureApplicable}:{departure:R}",
                    Math.Max(arrivalOutsideAxis ? Math.Max(axisMinimum - arrival, arrival - axisMaximum) : 0,
                        departureOutsideAxis ? Math.Max(axisMinimum - departure, departure - axisMaximum) : 0),
                    "Data/JZ applicable event windows", "Saved applicable event is outside the input-derived absolute second axis; terminal -999 denotes a non-event."));

            if (stop.StopRequirement == StopRequirement.MustStop && isStop != 1 ||
                stop.StopRequirement == StopRequirement.MustPass && isStop != 0 ||
                stop.StopRole is TrainStopRole.Origin or TrainStopRole.Destination && isStop != 1)
                findings.Add(Violation("STOP_HARD_DOMAIN", "STOP", stop.StopId,
                    $"requirement={stop.StopRequirement}, role={stop.StopRole}", $"stop={isStop}", 1,
                    "Data/JZ/列车.csv", "Saved stop state violates must-stop/must-pass or terminal-stop semantics."));

            if (stop.StopRole != TrainStopRole.Intermediate) continue;
            double dwell = departure - arrival;
            if (isStop == 0)
            {
                if (Math.Abs(dwell) > tolerance)
                    findings.Add(Violation("PASS_ZERO_DWELL", "DWELL", stop.StopId, "departure-arrival=0 for pass", dwell.ToString("R"), Math.Abs(dwell),
                        "Data/JZ/列车.csv:停站要求", "Passing event has nonzero dwell."));
                continue;
            }

            NormalDwellTimeRule? normal = instance.NormalDwellTimeRules.FirstOrDefault(rule =>
                rule.TrainIndex == stop.TrainIndex && rule.StationOrder == stop.StationOrder);
            if (normal is null)
            {
                findings.Add(new ValidationFinding("NORMAL_DWELL_RULE_MISSING", "DWELL", "ERROR", stop.StopId,
                    "Data/JZ/无待避停站时间.csv", "one exact normal-dwell rule", "missing", null,
                    "Input/NormalizedDatasetLoader.cs", "Normal dwell cannot be checked without its frozen rule."));
                continue;
            }
            if (!string.Equals(normal.StationName, stop.StationName, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new ValidationFinding("NORMAL_DWELL_IDENTITY", "DWELL", "ERROR", stop.StopId,
                    "Data/JZ/无待避停站时间.csv", stop.StationName, normal.StationName, null,
                    "Input/NormalizedDatasetLoader.cs", "Normal-dwell rule station does not match the demand."));
                continue;
            }
            if (dwell < normal.MinDwellSeconds - tolerance)
                findings.Add(Violation("NORMAL_DWELL_MIN", "DWELL", stop.StopId, $"dwell >= {normal.MinDwellSeconds}", dwell.ToString("R"), normal.MinDwellSeconds - dwell,
                    "Data/JZ/无待避停站时间.csv", "Normal stopping dwell is below its minimum."));
            int maximum = actuallyOvertakenStopIds.Contains(stop.StopId) ? stop.MaxDwellSeconds : normal.MaxDwellSeconds;
            if (dwell > maximum + tolerance)
                findings.Add(Violation(actuallyOvertakenStopIds.Contains(stop.StopId) ? "WAITING_DWELL_MAX" : "NORMAL_DWELL_MAX", "DWELL", stop.StopId,
                    $"dwell <= {maximum}", dwell.ToString("R"), dwell - maximum,
                    actuallyOvertakenStopIds.Contains(stop.StopId) ? "Data/JZ/列车.csv:最大停站时间 + derived overtaking" : "Data/JZ/无待避停站时间.csv",
                    "Stopping dwell exceeds the applicable normal/waiting maximum."));
        }
        return findings;
    }

    private static void CheckRange(string rule, string id, double value, double minimum, double maximum, double tolerance,
        string source, ICollection<ValidationFinding> findings)
    {
        if (value < minimum - tolerance || value > maximum + tolerance)
        {
            double amount = value < minimum ? minimum - value : value - maximum;
            findings.Add(Violation(rule, "TEMPORAL", id, $"{minimum} <= value <= {maximum}", value.ToString("R"), amount,
                source, "Saved event time lies outside its input window."));
        }
    }

    private static ValidationFinding Violation(string rule, string family, string id, string expected, string actual,
        double? amount, string source, string detail) => new(rule, family, "VIOLATION", id, source, expected, actual, amount, source, detail);
}
