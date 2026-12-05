using System.Globalization;

namespace GurobiTimetablingResearch.Domain;

/// <summary>Resolves the uniform native thread budget while retaining legacy entry-point aliases.</summary>
internal static class SolverThreadOptions
{
    internal const int Default = 4;
    internal const int Maximum = 64;

    /// <summary>Reads one thread declaration, or the package default.</summary>
    /// <param name="arguments">Command-line flags.</param>
    /// <param name="legacyPrefix">Optional entry-point prefix, including the equals sign.</param>
    /// <returns>An explicit thread budget from one through 64.</returns>
    /// <exception cref="ArgumentException">The value is missing, duplicated or outside the supported budget.</exception>
    internal static int Parse(IReadOnlyList<string> arguments, string? legacyPrefix = null)
    {
        const string prefix = "--threads=";
        var matching = arguments.Where(argument => argument.StartsWith(prefix, StringComparison.Ordinal) ||
            argument == "--threads" || legacyPrefix is not null && argument.StartsWith(legacyPrefix, StringComparison.Ordinal)).ToArray();
        if (matching.Length == 0) return Default;
        if (matching.Length != 1 || !int.TryParse(matching[0].AsSpan(matching[0].IndexOf('=') + 1),
                NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            throw new ArgumentException("Supply one valid --threads=<N> value.");
        return Validate(count);
    }

    /// <summary>Enforces the native thread budget for command-line and in-process callers.</summary>
    /// <param name="threads">Requested native thread count.</param>
    /// <returns>The validated count.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The count falls outside one through 64.</exception>
    internal static int Validate(int threads) => threads is >= 1 and <= Maximum ? threads :
        throw new ArgumentOutOfRangeException(nameof(threads), $"Thread count must be between 1 and {Maximum}.");
}
