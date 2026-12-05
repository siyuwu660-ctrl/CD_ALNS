using System.Globalization;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Cli;

public enum CandidateProvenanceMode
{
    HistoricalUnproven,
    FreshFrozen
}

public sealed record ReadOnlyValidationOptions(
    string CandidateId,
    CandidateProvenanceMode ProvenanceMode,
    string DataDirectory,
    string CheckpointPath,
    string SnapshotProperty,
    string ArmManifestPath,
    string RunIdentityPath,
    string ProgressPath,
    string HistoricalConstraintsPath,
    string FrozenInputManifestPath,
    string ProjectorSourcePath,
    string ModelBuilderSourcePath,
    string MasterValidatorSourcePath,
    string OutputDirectory,
    int EndpointOccupationSeconds,
    double RunningTimeSupplementRatio,
    double TimeToleranceSeconds)
{
    private static readonly string[] RequiredKeys =
    [
        "candidate-id",
        "provenance-mode",
        "data",
        "checkpoint",
        "snapshot-property",
        "arm-manifest",
        "run-identity",
        "progress",
        "historical-constraints",
        "frozen-input-manifest",
        "projector-source",
        "model-builder-source",
        "master-validator-source",
        "output",
        "endpoint-occupation-seconds",
        "running-time-supplement-ratio",
        "time-tolerance-seconds"
    ];

    public static ReadOnlyValidationOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (string argument in args)
        {
            int separator = argument.IndexOf('=');
            if (!argument.StartsWith("--", StringComparison.Ordinal) || separator <= 2)
            {
                throw new ValidationCliException($"Expected --name=value, received '{argument}'.");
            }

            string key = argument[2..separator];
            string value = argument[(separator + 1)..];
            if (!RequiredKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                throw new ValidationCliException($"Unknown option '--{key}'.");
            }
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ValidationCliException($"Option '--{key}' must not be empty.");
            }
            if (!values.TryAdd(key, value))
            {
                throw new ValidationCliException($"Option '--{key}' was supplied more than once.");
            }
        }

        string[] missing = RequiredKeys.Where(key => !values.ContainsKey(key)).ToArray();
        if (missing.Length > 0)
        {
            throw new ValidationCliException($"Missing required options: {string.Join(", ", missing.Select(key => $"--{key}"))}.");
        }

        int endpointSeconds = ParseEndpointSeconds(values, "endpoint-occupation-seconds");
        double supplementRatio = ParseNonNegativeDouble(values, "running-time-supplement-ratio");
        double tolerance = ParsePositiveDouble(values, "time-tolerance-seconds");
        CandidateProvenanceMode provenanceMode = values["provenance-mode"].ToLowerInvariant() switch
        {
            "historical-unproven" => CandidateProvenanceMode.HistoricalUnproven,
            "fresh-frozen" => CandidateProvenanceMode.FreshFrozen,
            _ => throw new ValidationCliException(
                "Option '--provenance-mode' must be 'historical-unproven' or 'fresh-frozen'.")
        };

        return new ReadOnlyValidationOptions(
            values["candidate-id"],
            provenanceMode,
            values["data"],
            values["checkpoint"],
            values["snapshot-property"],
            values["arm-manifest"],
            values["run-identity"],
            values["progress"],
            values["historical-constraints"],
            values["frozen-input-manifest"],
            values["projector-source"],
            values["model-builder-source"],
            values["master-validator-source"],
            values["output"],
            endpointSeconds,
            supplementRatio,
            tolerance);
    }

    public IReadOnlyList<string> InputFiles =>
    [
        CheckpointPath,
        ArmManifestPath,
        RunIdentityPath,
        ProgressPath,
        HistoricalConstraintsPath,
        FrozenInputManifestPath,
        ProjectorSourcePath,
        ModelBuilderSourcePath,
        MasterValidatorSourcePath
    ];

    private static int ParseEndpointSeconds(IReadOnlyDictionary<string, string> values, string key)
    {
        if (!int.TryParse(values[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) || result < 0 || result > 86400)
        {
            throw new ValidationCliException($"Option '--{key}' must be an integer in [0, 86400].");
        }
        return result;
    }

    private static double ParseNonNegativeDouble(IReadOnlyDictionary<string, string> values, string key)
    {
        double result = ParseFiniteDouble(values, key);
        if (result < 0)
        {
            throw new ValidationCliException($"Option '--{key}' must be non-negative.");
        }
        return result;
    }

    private static double ParsePositiveDouble(IReadOnlyDictionary<string, string> values, string key)
    {
        double result = ParseFiniteDouble(values, key);
        if (result <= 0)
        {
            throw new ValidationCliException($"Option '--{key}' must be positive.");
        }
        return result;
    }

    private static double ParseFiniteDouble(IReadOnlyDictionary<string, string> values, string key)
    {
        if (!double.TryParse(values[key], NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ||
            !double.IsFinite(result))
        {
            throw new ValidationCliException($"Option '--{key}' must be a finite invariant-culture number.");
        }
        return result;
    }
}

public sealed class ValidationCliException(string message) : Exception(message);
