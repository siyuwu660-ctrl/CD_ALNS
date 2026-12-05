using System.Reflection.Metadata;
using C5;

switch (args)
{
    case ["endpoint", var small, var validation, var output]:
        EndpointGate.Run(small, validation, output);
        break;
    case ["alns", var small, var snapshot, var output]:
        AlnsGate.Run(small, snapshot, output);
        break;
    case ["repair-mode"]:
        RepairModeGate.Run();
        break;
    case ["sequential", var small, var output]:
        SequentialGate.Run(small, output);
        break;
    case ["provenance", var main, var validation, var small, var snapshot, var commit, var output]:
        ProvenanceGate.Run(main, validation, small, snapshot, commit, output);
        break;
    case ["pdb", var pdb]:
        using (var stream = File.OpenRead(pdb))
        using (var provider = MetadataReaderProvider.FromPortablePdbStream(stream))
        {
            var metadata = provider.GetMetadataReader();
            Gate.Require(metadata.Documents.Count > 0, "The main PDB has no source documents.");
            foreach (var handle in metadata.Documents)
            {
                string path = metadata.GetString(metadata.GetDocument(handle).Name).Replace('\\', '/');
                Gate.Require(!path.Contains("/Tests/", StringComparison.OrdinalIgnoreCase)
                    && !path.StartsWith("Tests/", StringComparison.OrdinalIgnoreCase), $"Test source compiled into primary PDB: {path}");
            }
            Console.WriteLine($"PASS C5 Portable PDB: {metadata.Documents.Count} production documents.");
        }
        break;
    default:
        throw new ArgumentException("Expected endpoint, alns, repair-mode, sequential, provenance or pdb followed by its inputs.");
}

namespace C5
{
    /// <summary>Provides a fail-fast assertion for the standalone C5 regression executable.</summary>
    internal static class Gate
    {
        /// <summary>Stops the gate as soon as a checked contract fails.</summary>
        /// <param name="condition">The observed contract result.</param>
        /// <param name="description">Evidence to report on failure.</param>
        internal static void Require(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
        }
    }
}
