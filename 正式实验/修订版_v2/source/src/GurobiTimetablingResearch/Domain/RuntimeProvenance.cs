using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;

namespace GurobiTimetablingResearch.Domain;

/// <summary>Records the compiled source identity, declared execution width, and process memory peaks.</summary>
/// <param name="GitCommitHash">Full Git SHA embedded by the .NET SDK, or null if the binary lacks source metadata.</param>
/// <param name="MachineName">Machine on which this process is running.</param>
/// <param name="Workers">Declared number of concurrent experiment workers.</param>
/// <param name="Threads">Configured solver threads, or zero when no solver participates.</param>
/// <param name="PeakWorkingSetBytes">Peak resident working set of this process in bytes.</param>
/// <param name="PeakPagedMemoryBytes">Peak paged memory of this process in bytes.</param>
/// <param name="WorkersSource">Whether the worker count was supplied by the command line, by its caller, or by default.</param>
internal sealed record RuntimeProvenance(
    [property: JsonPropertyName("gitCommitHash")] string? GitCommitHash,
    [property: JsonPropertyName("machineName")] string MachineName,
    [property: JsonPropertyName("workers")] int Workers,
    [property: JsonPropertyName("threads")] int Threads,
    [property: JsonPropertyName("peakWorkingSetBytes")] long PeakWorkingSetBytes,
    [property: JsonPropertyName("peakPagedMemoryBytes")] long PeakPagedMemoryBytes,
    [property: JsonPropertyName("workersSource")] string WorkersSource)
{
    private const string WorkersPrefix = "--workers=";

    /// <summary>Collects provenance at the time an experiment artifact is written.</summary>
    /// <param name="workers">Positive declared worker count for this experiment.</param>
    /// <param name="threads">Nonnegative native solver thread setting.</param>
    /// <returns>Provenance for the executing binary and process.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Either concurrency setting is out of range.</exception>
    internal static RuntimeProvenance Capture(int workers = 1, int threads = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workers, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(threads);
        string workersSource = Environment.GetCommandLineArgs().Any(arg => arg.StartsWith(WorkersPrefix, StringComparison.Ordinal))
            ? "CommandLine"
            : workers == 1 ? "Default" : "Configured";

        using Process process = Process.GetCurrentProcess();
        process.Refresh();
        return new RuntimeProvenance(ReadRevision(), Environment.MachineName, workers, threads,
            process.PeakWorkingSet64, process.PeakPagedMemorySize64, workersSource);
    }

    /// <summary>Reads the optional positive worker count from one experiment's command line.</summary>
    /// <param name="args">Command arguments, including any explicit worker declaration.</param>
    /// <returns>The declared worker count, or one when omitted.</returns>
    /// <exception cref="ArgumentException">The declaration is malformed, nonpositive, or repeated.</exception>
    internal static int ParseWorkers(IReadOnlyList<string> args)
    {
        int? workers = null;
        foreach (string arg in args)
        {
            if (arg == "--workers")
                throw new ArgumentException("Use --workers=<positive integer>.");
            if (!arg.StartsWith(WorkersPrefix, StringComparison.Ordinal))
                continue;
            if (workers.HasValue || !int.TryParse(arg.AsSpan(WorkersPrefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out int value) || value <= 0)
                throw new ArgumentException("Use --workers=<positive integer> once.");
            workers = value;
        }
        return workers ?? 1;
    }

    /// <summary>Reads the full compiled Git object ID without querying the working directory or invoking Git.</summary>
    /// <returns>The Git object ID when the assembly informational version contains it.</returns>
    private static string? ReadRevision()
    {
        string? version = typeof(RuntimeProvenance).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (version is null)
            return null;

        // The SDK appends SourceRevisionId in the version metadata after a plus or period.
        int revisionStart = version.LastIndexOfAny(['+', '.']) + 1;
        string candidate = version[revisionStart..];
        return (candidate.Length is 40 or 64) && candidate.All(Uri.IsHexDigit) ? candidate.ToLowerInvariant() : null;
    }
}
