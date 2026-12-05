using C4;

switch (args)
{
    case ["carrier", var small, var smallFirst, var smallSecond, var smallThird, var jz, var jzFirst, var jzSecond, var output]:
        CarrierGate.Run(small, smallFirst, smallSecond, smallThird, jz, jzFirst, jzSecond, output);
        break;
    case ["station", var jz, var snapshot, var output]:
        StationGate.Run(jz, snapshot, output);
        break;
    case ["jh", var jh, var snapshot, var output]:
        JhGate.Run(jh, snapshot, output);
        break;
    case ["speed", var small, var snapshot, var output]:
        QualityGate.Measure(small, snapshot, output);
        break;
    case ["alns", var baseline, var current, var independent, var pdb]:
        QualityGate.VerifyRun(baseline, current, independent, pdb);
        break;
    case ["rollback"]:
        RollbackGate.Run();
        break;
    default:
        throw new ArgumentException("Expected carrier, station, jh, speed, alns or rollback followed by its inputs.");
}

namespace C4
{
    /// <summary>Provides a fail-fast assertion for the standalone C4 regression executable.</summary>
    internal static class Gate
    {
        /// <summary>Throws with test context if a gate contract is not satisfied.</summary>
        /// <param name="condition">The contract result.</param>
        /// <param name="description">Failure details.</param>
        internal static void Require(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
        }
    }
}
