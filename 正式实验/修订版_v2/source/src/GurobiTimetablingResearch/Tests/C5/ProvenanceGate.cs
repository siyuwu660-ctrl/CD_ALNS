using System.Diagnostics;
using System.Text.Json;
using GurobiTimetablingResearch.Domain;

namespace C5;

/// <summary>Checks embedded revisions and declared experiment settings from isolated DLL copies.</summary>
internal static class ProvenanceGate
{
    /// <summary>Runs the packaged structural bound, server preflight, and independent snapshot replay.</summary>
    /// <param name="mainRelease">Main executable's Release artifact directory.</param>
    /// <param name="validationRelease">Independent validator's Release artifact directory.</param>
    /// <param name="smallDataset">Normalized Small instance.</param>
    /// <param name="acceptedSnapshot">Strictly accepted Small snapshot under the zero-second endpoint policy.</param>
    /// <param name="expectedCommit">Full Git object ID of the rebuilt artifacts.</param>
    /// <param name="output">New directory for this gate's package copies and evidence.</param>
    internal static void Run(string mainRelease, string validationRelease, string smallDataset, string acceptedSnapshot,
        string expectedCommit, string output)
    {
        Gate.Require(RuntimeProvenance.ParseWorkers([]) == 1, "Default worker count must be one.");
        Gate.Require(RuntimeProvenance.ParseWorkers(["--workers=3"]) == 3, "Explicit worker count was ignored.");
        foreach (string[] invalid in new[] { new[] { "--workers=0" }, new[] { "--workers=-1" }, new[] { "--workers=2", "--workers=3" } })
        {
            try
            {
                RuntimeProvenance.ParseWorkers(invalid);
                throw new InvalidOperationException("A nonpositive or repeated worker declaration was accepted.");
            }
            catch (ArgumentException)
            {
                // Expected rejection at the CLI boundary.
            }
        }

        Gate.Require(!Directory.Exists(output), "Use a new provenance gate output directory.");
        string package = Path.Combine(Path.GetFullPath(output), "package");
        string main = CopyRelease(mainRelease, Path.Combine(package, "solver"), "GurobiTimetablingResearch");
        string independent = CopyRelease(validationRelease, Path.Combine(package, "validator"),
            "GurobiTimetablingResearch.ReadOnlyValidation");
        Gate.Require(!Directory.EnumerateDirectories(package, ".git", SearchOption.AllDirectories).Any(),
            "The package fixture includes a repository directory.");

        string ordinaryCertificate = Path.Combine(output, "analytic-zero", "certificate.json");
        string endpointCertificate = Path.Combine(output, "analytic-300", "certificate.json");
        JsonElement ordinary = RunJson(package, main, ["--structural-span-bound", $"--dataset={smallDataset}",
            $"--certificate-output={ordinaryCertificate}"], Path.Combine(output, "analytic-zero.stdout.json"));
        JsonElement endpoint = RunJson(package, main, ["--structural-span-bound", $"--dataset={smallDataset}",
            $"--certificate-output={endpointCertificate}", "--endpoint-occupation-seconds=300", "--workers=2"],
            Path.Combine(output, "analytic-300.stdout.json"));
        Check(ordinary, expectedCommit, 1, 0, "Default");
        Check(endpoint, expectedCommit, 2, 0, "CommandLine");
        foreach (var (path, seconds, workers) in new[] { (ordinaryCertificate, 0, 1), (endpointCertificate, 300, 2) })
        {
            JsonElement certificate = ReadJson(path);
            JsonElement configuration = ReadJson(Path.Combine(Path.GetDirectoryName(path)!, "configuration.json"));
            string workerSource = workers == 1 ? "Default" : "CommandLine";
            Check(certificate, expectedCommit, workers, 0, workerSource);
            Check(configuration, expectedCommit, workers, 0, workerSource);
            Gate.Require(certificate.GetProperty("sourceBinaryBinding").GetString() == "PortablePdbVerified" &&
                !certificate.GetProperty("sourceFiles").EnumerateObject().Any(file => file.Name.Replace('\\', '/').Contains("/Tests/", StringComparison.OrdinalIgnoreCase)),
                "Structural bound did not verify its PDB or contains test sources.");
            Gate.Require(!configuration.GetProperty("macroEndpointOccupationApplies").GetBoolean() &&
                !configuration.GetProperty("stationResourceConstraintsIncluded").GetBoolean() &&
                configuration.GetProperty("endpointOccupationSeconds").GetInt32() == seconds,
                "The analytic bound reports the wrong endpoint policy.");
        }
        Gate.Require(ReadJson(ordinaryCertificate).GetProperty("lowerBoundSeconds").GetDouble() ==
            ReadJson(endpointCertificate).GetProperty("lowerBoundSeconds").GetDouble(),
            "The pure macro analytic bound changed with endpoint occupation.");

        JsonElement server = RunJson(package, main, ["--server-package", "--check-only", "--method=alns", "--quota-mode=guided",
            $"--dataset={smallDataset}", $"--output={Path.Combine(output, "unused-server-run")}", "--total=120",
            "--reserve=20", "--macro=30", "--bound=20", "--seed=5", "--workers=2"],
            Path.Combine(output, "server-seed5.stdout.json"));
        Check(server, expectedCommit, 2, 4, "CommandLine");
        Gate.Require(server.GetProperty("seed").GetInt32() == 5 && !server.GetProperty("licenseChecked").GetBoolean(),
            "Server preflight did not reach the Seed 5 check-only result.");

        JsonElement replay = RunJson(package, independent, ["--verify-saved-joint", $"--dataset={smallDataset}",
            $"--snapshot={acceptedSnapshot}", "--endpoint-occupation-seconds=0", "--running-time-supplement-ratio=0.05"],
            Path.Combine(output, "independent.stdout.json"));
        Check(replay, expectedCommit, 1, 0, "Default");
        Gate.Require(replay.GetProperty("passed").GetBoolean(), "The independent replay did not accept the archived Small witness.");
        Console.WriteLine($"PASS C5 provenance: packaged main and independent revision {expectedCommit}; worker settings; metrics; Seed 5; analytic 0/300 s invariance.");
    }

    /// <summary>Copies the Release DLL, runtime and symbols required by a packaged test command.</summary>
    /// <param name="source">Directory of the actual Release output.</param>
    /// <param name="destination">Package directory without build or repository artifacts.</param>
    /// <param name="assemblyName">The assembly base name to run.</param>
    /// <returns>The absolute path to the copied managed executable.</returns>
    private static string CopyRelease(string source, string destination, string assemblyName)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            if (Path.GetExtension(file) is ".dll" or ".pdb" or ".json")
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
        return Path.Combine(destination, assemblyName + ".dll");
    }

    /// <summary>Runs a packaged assembly using the current dotnet host and reads its JSON result.</summary>
    /// <param name="package">Working directory containing only copied Release files.</param>
    /// <param name="assembly">The copied managed DLL.</param>
    /// <param name="arguments">Native command argument values.</param>
    /// <param name="output">Where to record standard output.</param>
    /// <returns>The command's final JSON object.</returns>
    private static JsonElement RunJson(string package, string assembly, string[] arguments, string output)
    {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("Missing dotnet host path.");
        Gate.Require(Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase),
            "Invoke the C5 test DLL with dotnet.");
        var start = new ProcessStartInfo(host)
        {
            WorkingDirectory = package,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["PATH"] = Path.GetDirectoryName(host);
        start.Environment["GIT_DIR"] = Path.Combine(package, ".git");
        start.ArgumentList.Add(assembly);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not start packaged gate process.");
        Task<string> stdout = child.StandardOutput.ReadToEndAsync();
        Task<string> stderr = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(30000))
        {
            child.Kill(entireProcessTree: true);
            throw new TimeoutException($"Packaged C5 gate exceeded thirty seconds: {assembly}.");
        }
        string content = stdout.GetAwaiter().GetResult();
        File.WriteAllText(output, content);
        Gate.Require(child.ExitCode == 0, $"Packaged gate exited {child.ExitCode}: {stderr.GetAwaiter().GetResult()}\n{content}");
        return ParseJson(content.Split('\n').Last(line => line.TrimStart().StartsWith('{')));
    }

    /// <summary>Checks the reported version, configuration and process memory evidence.</summary>
    /// <param name="result">A command's published JSON result or manifest.</param>
    /// <param name="expectedCommit">The full compiled Git SHA.</param>
    /// <param name="workers">Expected experiment worker declaration.</param>
    /// <param name="threads">Expected declared solver concurrency, or zero for an analytic-only runner.</param>
    /// <param name="workerSource">Expected origin of the worker declaration.</param>
    private static void Check(JsonElement result, string expectedCommit, int workers, int threads, string workerSource)
    {
        JsonElement provenance = result.GetProperty("runtimeProvenance");
        Gate.Require(provenance.GetProperty("gitCommitHash").GetString() == expectedCommit &&
            provenance.GetProperty("machineName").GetString() == Environment.MachineName &&
            provenance.GetProperty("workers").GetInt32() == workers &&
            provenance.GetProperty("threads").GetInt32() == threads &&
            provenance.GetProperty("workersSource").GetString() == workerSource &&
            provenance.GetProperty("peakWorkingSetBytes").GetInt64() > 0 &&
            provenance.GetProperty("peakPagedMemoryBytes").GetInt64() >= 0,
            $"Incorrect runtime provenance: {provenance.GetRawText()}");
    }

    /// <summary>Reads one saved JSON artifact.</summary>
    /// <param name="path">Artifact path.</param>
    private static JsonElement ReadJson(string path) => ParseJson(File.ReadAllText(path));

    /// <summary>Reads a JSON object whose owned document can immediately be disposed.</summary>
    /// <param name="content">Serialized JSON object.</param>
    private static JsonElement ParseJson(string content)
    {
        using JsonDocument parsed = JsonDocument.Parse(content);
        return parsed.RootElement.Clone();
    }
}
