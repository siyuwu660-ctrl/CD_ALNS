namespace GurobiTimetablingResearch.ReadOnlyValidation.Cli;

public static class ValidationPathPolicy
{
    public static void Validate(ReadOnlyValidationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string data = Path.GetFullPath(options.DataDirectory);
        if (!Directory.Exists(data))
        {
            throw new ValidationCliException($"Data directory does not exist: {data}");
        }

        string[] files = options.InputFiles.Select(Path.GetFullPath).ToArray();
        foreach (string file in files)
        {
            if (!File.Exists(file))
            {
                throw new ValidationCliException($"Required evidence file does not exist: {file}");
            }
        }

        string output = Path.GetFullPath(options.OutputDirectory);
        if (File.Exists(output) || Directory.Exists(output))
        {
            throw new ValidationCliException($"Output path already exists: {output}");
        }

        string evidenceRoot = CommonDirectory(
            options.CheckpointPath,
            options.ArmManifestPath,
            options.RunIdentityPath,
            options.ProgressPath,
            options.HistoricalConstraintsPath);
        if (IsEqualOrDescendant(output, data) || IsEqualOrDescendant(output, evidenceRoot))
        {
            throw new ValidationCliException(
                $"Output path must not be inside the data or historical evidence tree: {output}");
        }

        foreach (string suppliedPath in files)
        {
            if (string.Equals(output, suppliedPath, PathComparison))
            {
                throw new ValidationCliException($"Output path aliases an evidence file: {output}");
            }
        }
    }

    private static string CommonDirectory(params string[] paths)
    {
        string[] directories = paths
            .Select(path => Path.GetDirectoryName(Path.GetFullPath(path))
                ?? throw new ValidationCliException($"Evidence path has no directory: {path}"))
            .ToArray();
        string candidate = directories[0];
        while (!directories.All(directory => IsEqualOrDescendant(directory, candidate)))
        {
            candidate = Directory.GetParent(candidate)?.FullName
                ?? throw new ValidationCliException("Historical evidence files do not share a safe directory root.");
        }
        return candidate;
    }

    private static bool IsEqualOrDescendant(string candidate, string parent)
    {
        string fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        string fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        return string.Equals(fullCandidate, fullParent, PathComparison) ||
               fullCandidate.StartsWith(fullParent + Path.DirectorySeparatorChar, PathComparison);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
