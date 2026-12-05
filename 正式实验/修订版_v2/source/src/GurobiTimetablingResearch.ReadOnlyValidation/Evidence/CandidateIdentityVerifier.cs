using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.ReadOnlyValidation.Candidate;
using GurobiTimetablingResearch.ReadOnlyValidation.Cli;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Evidence;

public sealed record CandidateIdentityRequest(
    CandidateCheckpointDocument Checkpoint,
    string ExpectedInstanceName,
    string DataDirectory,
    string ArmManifestPath,
    string RunIdentityPath,
    string ProgressPath,
    string FrozenInputManifestPath,
    CandidateProvenanceMode ProvenanceMode,
    int EndpointOccupationSeconds,
    double RunningTimeSupplementRatio,
    double Tolerance);

public sealed record CandidateIdentityResult(
    string? ComputedFingerprint,
    string? ProgressFingerprint,
    int? ProgressIteration,
    string? Selector,
    string HistoricalDataBinding,
    IReadOnlyList<CandidateEvidenceFinding> Findings)
{
    public bool HasErrors => Findings.Any(finding => finding.Severity == "ERROR");
}

public static class CandidateIdentityVerifier
{
    public static CandidateIdentityResult Verify(CandidateIdentityRequest request)
    {
        List<CandidateEvidenceFinding> findings = [.. request.Checkpoint.Findings];
        ReadOnlyCandidate? candidate = request.Checkpoint.Candidate;
        string? computed = candidate?.ComputeCanonicalFingerprint();
        if (candidate is null)
        {
            findings.Add(Error("CANDIDATE_UNREADABLE", request.Checkpoint.CanonicalPath, "Candidate snapshot could not be read."));
        }
        else
        {
            RequireEqual(computed, request.Checkpoint.DeclaredFingerprint, "CHECKPOINT_FINGERPRINT_MISMATCH", request.Checkpoint.CanonicalPath, findings);
            foreach (ReadOnlyWitness witness in candidate.Witnesses)
            {
                RequireEqual(computed, witness.CandidateSnapshotFingerprint, "WITNESS_FINGERPRINT_MISMATCH", witness.RequirementId, findings);
                if (candidate.ArrivalSecondsByStopId.TryGetValue(witness.RequirementId, out double arrival) &&
                    Math.Abs(arrival - witness.ArrivalSeconds) > request.Tolerance)
                {
                    findings.Add(Error("WITNESS_ARRIVAL_MISMATCH", witness.RequirementId, "Witness arrival does not equal saved candidate arrival."));
                }
                if (candidate.DepartureSecondsByStopId.TryGetValue(witness.RequirementId, out double departure) &&
                    Math.Abs(departure - witness.DepartureSeconds) > request.Tolerance)
                {
                    findings.Add(Error("WITNESS_DEPARTURE_MISMATCH", witness.RequirementId, "Witness departure does not equal saved candidate departure."));
                }
            }
        }

        RequireEqual(request.ExpectedInstanceName, request.Checkpoint.InstanceName, "INSTANCE_MISMATCH", request.Checkpoint.CanonicalPath, findings);
        if (request.Checkpoint.EndpointOccupationSeconds != request.EndpointOccupationSeconds)
            findings.Add(Error("ENDPOINT_CONFIG_MISMATCH", request.Checkpoint.CanonicalPath, "Checkpoint endpoint occupation does not equal the supplied frozen value."));
        if (request.Checkpoint.RunningTimeSupplementRatio is null ||
            Math.Abs(request.Checkpoint.RunningTimeSupplementRatio.Value - request.RunningTimeSupplementRatio) > request.Tolerance)
            findings.Add(Error("RUNNING_RATIO_MISMATCH", request.Checkpoint.CanonicalPath, "Checkpoint running-time supplement ratio does not equal the supplied frozen value."));

        string? selector = null;
        using (JsonDocument arm = JsonDocument.Parse(File.ReadAllText(request.ArmManifestPath)))
        {
            selector = arm.RootElement.TryGetProperty("selector", out JsonElement selectorElement) ? selectorElement.GetString() : null;
            RequireEqual("propagation", selector, "SELECTOR_MISMATCH", request.ArmManifestPath, findings);
            string[] arguments = arm.RootElement.TryGetProperty("run_arguments", out JsonElement args) && args.ValueKind == JsonValueKind.Array
                ? args.EnumerateArray().Select(value => value.GetString() ?? string.Empty).ToArray()
                : [];
            string canonicalData = Path.GetFullPath(request.DataDirectory);
            if (!arguments.Any(argument => PathsEqual(argument, canonicalData)))
                findings.Add(Error("DATA_PATH_NOT_IN_MANIFEST", request.ArmManifestPath, "Arm manifest does not bind the supplied Data/JZ path."));
            if (!arguments.Contains($"--checker-loop-endpoint-occupation-seconds={request.EndpointOccupationSeconds}", StringComparer.Ordinal))
                findings.Add(Error("ENDPOINT_NOT_IN_MANIFEST", request.ArmManifestPath, "Arm manifest endpoint occupation differs or is missing."));
            if (request.ProvenanceMode == CandidateProvenanceMode.FreshFrozen)
            {
                bool freshStart = arm.RootElement.TryGetProperty("fresh_start", out JsonElement freshElement) &&
                                  freshElement.ValueKind == JsonValueKind.True;
                if (!freshStart)
                    findings.Add(Error("FRESH_START_NOT_PROVEN", request.ArmManifestPath, "Fresh-frozen validation requires fresh_start=true."));
                string[] forbiddenPrefixes =
                [
                    "--master-snapshot-input=",
                    "--checker-loop-checkpoint-input=",
                    "--checker-loop-import-artifacts=",
                    "--checker-validity-replay-neighborhood-input=",
                    "--repair-action-selector=rule_based"
                ];
                foreach (string forbidden in forbiddenPrefixes.Where(prefix =>
                             arguments.Any(argument => argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))))
                {
                    findings.Add(Error("FRESH_STATE_INHERITANCE", request.ArmManifestPath,
                        $"Fresh-frozen run contains forbidden inherited-state option '{forbidden}'."));
                }
                string expectedManifestHash = Hash(request.FrozenInputManifestPath);
                string? declaredManifestHash = arm.RootElement.TryGetProperty(
                    "frozen_input_manifest_sha256",
                    out JsonElement hashElement)
                    ? hashElement.GetString()
                    : null;
                RequireEqual(expectedManifestHash, declaredManifestHash,
                    "FROZEN_INPUT_MANIFEST_HASH_MISMATCH", request.ArmManifestPath, findings);
            }
        }

        using (JsonDocument identity = JsonDocument.Parse(File.ReadAllText(request.RunIdentityPath)))
        {
            string? identityInstance = identity.RootElement.TryGetProperty("instanceName", out JsonElement value) ? value.GetString() : null;
            RequireEqual(request.ExpectedInstanceName, identityInstance, "RUN_IDENTITY_INSTANCE_MISMATCH", request.RunIdentityPath, findings);
        }

        IReadOnlyList<IReadOnlyDictionary<string, string>> progressRows = new SimpleCsvReader().ReadRows(request.ProgressPath);
        IReadOnlyDictionary<string, string>? final = progressRows.LastOrDefault();
        string? progressFingerprint = final is not null && final.TryGetValue("accepted_snapshot_fingerprint", out string? fp) ? fp : null;
        int? progressIteration = final is not null && final.TryGetValue("iteration_index", out string? iterationText) &&
            int.TryParse(iterationText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iteration) ? iteration : null;
        RequireEqual(computed, progressFingerprint, "PROGRESS_FINGERPRINT_MISMATCH", request.ProgressPath, findings);
        if (final is null || !final.TryGetValue("accepted", out string? accepted) || !bool.TryParse(accepted, out bool acceptedValue) || !acceptedValue)
            findings.Add(Error("FINAL_PROGRESS_NOT_ACCEPTED", request.ProgressPath, "Final progress row is not an accepted candidate."));
        if (final is null || !final.TryGetValue("endpoint_occupation_seconds", out string? endpointText) ||
            !int.TryParse(endpointText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int progressEndpoint) || progressEndpoint != request.EndpointOccupationSeconds)
            findings.Add(Error("PROGRESS_ENDPOINT_MISMATCH", request.ProgressPath, "Final progress endpoint occupation differs."));

        if (request.ProvenanceMode == CandidateProvenanceMode.HistoricalUnproven)
        {
            findings.Add(new CandidateEvidenceFinding("INCOMPLETE", "HISTORICAL_DATA_HASH_MISSING", request.ArmManifestPath,
                "Historical evidence has no contemporaneous complete Data/JZ byte manifest; current data compatibility is not cryptographic historical identity."));
        }
        return new CandidateIdentityResult(computed, progressFingerprint, progressIteration, selector,
            request.ProvenanceMode == CandidateProvenanceMode.FreshFrozen
                ? "CONTEMPORANEOUS_FROZEN_INPUT"
                : "COMPATIBLE_BUT_NOT_CRYPTOGRAPHICALLY_PROVEN",
            findings);
    }

    private static void RequireEqual(string? expected, string? actual, string code, string location, List<CandidateEvidenceFinding> findings)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            findings.Add(Error(code, location, $"Expected '{expected ?? "<missing>"}', actual '{actual ?? "<missing>"}'."));
    }

    private static bool PathsEqual(string first, string second)
    {
        try
        {
            return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static CandidateEvidenceFinding Error(string code, string location, string message) =>
        new("ERROR", code, location, message);

    private static string Hash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
