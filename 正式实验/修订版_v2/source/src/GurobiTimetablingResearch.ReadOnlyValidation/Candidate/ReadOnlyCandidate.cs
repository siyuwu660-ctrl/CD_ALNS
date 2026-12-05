using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Candidate;

public sealed record ReadOnlyWitness(
    string StationName,
    string RequirementId,
    int TrainIndex,
    bool IsStop,
    string TrackName,
    int? IncomingRouteId,
    int? OutgoingRouteId,
    string CandidateSnapshotFingerprint,
    double ArrivalSeconds,
    double DepartureSeconds,
    string VerificationScope);

/// <summary>The selected leading and following visits on one physical station track.</summary>
public sealed record ReadOnlyTrackOrder(string StationId, string TrackId, string LeadingStopId, string FollowingStopId);

public sealed record ReadOnlyCandidate(
    double ObjectiveValue,
    IReadOnlyDictionary<string, double> ArrivalSecondsByStopId,
    IReadOnlyDictionary<string, double> DepartureSecondsByStopId,
    IReadOnlyDictionary<string, int> StopByStopId,
    IReadOnlyDictionary<string, int> SectionPrecedenceByKey,
    IReadOnlyDictionary<string, int> StationEventPrecedenceByKey,
    IReadOnlyList<int> AdmittedTrainIndices,
    IReadOnlyDictionary<string, double> RunningTimeSupplementSecondsByKey,
    IReadOnlyList<ReadOnlyWitness> Witnesses,
    IReadOnlyList<ReadOnlyTrackOrder>? TrackOrders = null, int? EndpointOccupationSeconds = null)
{
    public string ComputeCanonicalFingerprint()
    {
        StringBuilder canonical = new();
        canonical.Append("objective=").AppendLine(ObjectiveValue.ToString("R", CultureInfo.InvariantCulture));
        Append(canonical, "arrival", ArrivalSecondsByStopId, value => value.ToString("R", CultureInfo.InvariantCulture));
        Append(canonical, "departure", DepartureSecondsByStopId, value => value.ToString("R", CultureInfo.InvariantCulture));
        Append(canonical, "stop", StopByStopId, value => value.ToString(CultureInfo.InvariantCulture));
        Append(canonical, "section_precedence", SectionPrecedenceByKey, value => value.ToString(CultureInfo.InvariantCulture));
        Append(canonical, "station_precedence", StationEventPrecedenceByKey, value => value.ToString(CultureInfo.InvariantCulture));
        Append(canonical, "supplement", RunningTimeSupplementSecondsByKey, value => value.ToString("R", CultureInfo.InvariantCulture));
        canonical.Append("trains=").AppendLine(string.Join(',', AdmittedTrainIndices.Order()));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))).ToLowerInvariant();
    }

    private static void Append<T>(StringBuilder builder, string family, IReadOnlyDictionary<string, T> values, Func<T, string> format)
    {
        foreach ((string key, T value) in values.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(family).Append('|').Append(key).Append('=').AppendLine(format(value));
        }
    }
}

public sealed record CandidateEvidenceFinding(
    string Severity,
    string Code,
    string Location,
    string Message);

public sealed record CandidateCheckpointDocument(
    string CanonicalPath,
    int? SchemaVersion,
    string? InstanceName,
    int? LastAcceptedTransitionIndex,
    string? DeclaredFingerprint,
    int? EndpointOccupationSeconds,
    string? SourceIdentity,
    double? RunningTimeSupplementRatio,
    ReadOnlyCandidate? Candidate,
    IReadOnlyList<CandidateEvidenceFinding> Findings,
    IReadOnlyList<string> IgnoredRootProperties)
{
    public bool HasErrors => Findings.Any(finding => finding.Severity == "ERROR");
    public bool HasUnsupported => Findings.Any(finding => finding.Severity == "UNSUPPORTED");
}
