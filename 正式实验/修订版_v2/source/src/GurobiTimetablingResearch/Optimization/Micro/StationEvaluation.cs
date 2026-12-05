using System.Diagnostics;

namespace GurobiTimetablingResearch.Optimization;

/// <summary>Runs independent fixed-clock station checks within a shared wall-clock and worker budget.</summary>
internal static class StationEvaluation
{
    /// <summary>Samples the overall deadline on the calling thread for safe reads by station workers.</summary>
    /// <param name="remaining">Caller-owned remaining-time source in seconds, or null for no shared deadline.</param>
    /// <returns>A thread-safe remaining-time function with no references to solver state.</returns>
    internal static Func<double> CaptureDeadline(Func<double>? remaining)
    {
        long started = Stopwatch.GetTimestamp();
        double budget = remaining?.Invoke() ?? double.PositiveInfinity;
        return () => budget - Stopwatch.GetElapsedTime(started).TotalSeconds;
    }

    /// <summary>Evaluates independent inputs and returns results in their supplied station order.</summary>
    /// <param name="stations">Station inputs prepared by the caller, in ordinal station order.</param>
    /// <param name="stationWorkers">Maximum simultaneous station evaluations, with a minimum of one.</param>
    /// <param name="remaining">Thread-safe remaining-time function in seconds.</param>
    /// <param name="evaluate">Single-threaded evaluation of one station using its supplied input.</param>
    /// <returns>One slot per station, with null for work left unstarted at the deadline.</returns>
    internal static TResult?[] Run<TInput, TResult>(
        IReadOnlyList<TInput> stations, int stationWorkers, Func<double> remaining, Func<TInput, double, TResult> evaluate)
        where TResult : class
    {
        TResult?[] results = new TResult?[stations.Count];
        if (stationWorkers <= 1 || stations.Count <= 1)
        {
            for (int stationIndex = 0; stationIndex < stations.Count; stationIndex++)
            {
                double seconds = remaining();
                if (seconds <= 0) break;
                results[stationIndex] = evaluate(stations[stationIndex], seconds);
            }
        }
        else
        {
            Parallel.For(0, stations.Count, new ParallelOptions { MaxDegreeOfParallelism = stationWorkers },
                (stationIndex, loop) =>
                {
                    double seconds = remaining();
                    if (seconds <= 0)
                    {
                        loop.Stop();
                        return;
                    }
                    results[stationIndex] = evaluate(stations[stationIndex], seconds);
                });
        }
        return results;
    }
}
