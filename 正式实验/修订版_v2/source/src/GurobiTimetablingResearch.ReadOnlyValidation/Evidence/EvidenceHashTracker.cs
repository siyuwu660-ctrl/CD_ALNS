using System.Security.Cryptography;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Evidence;

public sealed record EvidenceFileHash(
    string CanonicalPath,
    long Bytes,
    DateTime LastWriteUtc,
    string Sha256,
    string Phase);

public sealed record EvidenceHashSnapshot(
    string Phase,
    DateTime CapturedUtc,
    IReadOnlyList<EvidenceFileHash> Files);

public sealed record EvidenceHashComparison(
    string CanonicalPath,
    bool Unchanged,
    string Status,
    string? BeforeSha256,
    string? AfterSha256,
    long? BeforeBytes,
    long? AfterBytes);

public static class EvidenceHashTracker
{
    public static EvidenceHashSnapshot Capture(IEnumerable<string> paths, string phase)
    {
        ArgumentNullException.ThrowIfNull(paths);
        List<string> files = [];
        foreach (string supplied in paths)
        {
            string canonical = Path.GetFullPath(supplied);
            if (File.Exists(canonical))
            {
                files.Add(canonical);
            }
            else if (Directory.Exists(canonical))
            {
                files.AddRange(Directory.GetFiles(canonical, "*", SearchOption.AllDirectories));
            }
            else
            {
                throw new FileNotFoundException("Evidence path does not exist.", canonical);
            }
        }

        EvidenceFileHash[] hashes = files
            .Distinct(PathComparer)
            .OrderBy(path => path, PathComparer)
            .Select(path =>
            {
                FileInfo info = new(path);
                using FileStream stream = File.OpenRead(path);
                return new EvidenceFileHash(
                    Path.GetFullPath(path),
                    info.Length,
                    info.LastWriteTimeUtc,
                    Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(),
                    phase);
            })
            .ToArray();
        return new EvidenceHashSnapshot(phase, DateTime.UtcNow, hashes);
    }

    public static IReadOnlyList<EvidenceHashComparison> Compare(
        EvidenceHashSnapshot before,
        EvidenceHashSnapshot after)
    {
        Dictionary<string, EvidenceFileHash> beforeMap = before.Files.ToDictionary(file => file.CanonicalPath, PathComparer);
        Dictionary<string, EvidenceFileHash> afterMap = after.Files.ToDictionary(file => file.CanonicalPath, PathComparer);
        return beforeMap.Keys.Concat(afterMap.Keys).Distinct(PathComparer).OrderBy(path => path, PathComparer)
            .Select(path =>
            {
                beforeMap.TryGetValue(path, out EvidenceFileHash? first);
                afterMap.TryGetValue(path, out EvidenceFileHash? second);
                bool unchanged = first is not null && second is not null &&
                                 first.Bytes == second.Bytes && first.Sha256 == second.Sha256;
                string status = first is null ? "ADDED" : second is null ? "MISSING" : unchanged ? "UNCHANGED" :
                    first.Bytes != second.Bytes ? "SIZE_CHANGED" : "HASH_CHANGED";
                return new EvidenceHashComparison(path, unchanged, status, first?.Sha256, second?.Sha256,
                    first?.Bytes, second?.Bytes);
            })
            .ToArray();
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
