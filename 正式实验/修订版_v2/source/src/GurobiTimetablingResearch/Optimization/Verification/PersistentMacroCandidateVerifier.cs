using System.Diagnostics;
using Gurobi;
using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

/// <summary>Reuses the complete macro model for successive candidates of one instance and service policy.</summary>
/// <remarks>Calls are sequential. The carrier rebuilds when the exact saved station-event key set changes.</remarks>
internal sealed class PersistentMacroCandidateVerifier : IDisposable
{
    private readonly TimetablingInstance _instance;
    private readonly ServiceWindowPolicy _policy;
    private readonly int _threads;
    private BasicMilpModel? _carrier;
    private HashSet<string>? _stationEdgeKeys;
    private bool _disposed;

    /// <summary>Registers stable model inputs for lazy native construction on the first verification.</summary>
    /// <param name="instance">Full timetable instance shared by all candidates.</param>
    /// <param name="policy">Service windows shared by all candidates.</param>
    /// <param name="threads">Maximum native solver threads from one through 64.</param>
    /// <exception cref="ArgumentOutOfRangeException">The thread count is outside the supported range.</exception>
    internal PersistentMacroCandidateVerifier(TimetablingInstance instance, ServiceWindowPolicy policy,
        int threads=SolverThreadOptions.Default)
    {
        _instance = instance;
        _policy = policy;
        _threads = SolverThreadOptions.Validate(threads);
    }

    /// <summary>Gets the number of successful native builds, including the first build.</summary>
    internal int BuildCount { get; private set; }

    /// <summary>Gets the number of successful replacements of the first carrier.</summary>
    internal int RebuildCount => Math.Max(0, BuildCount - 1);

    /// <summary>Gets the cumulative elapsed seconds of successful native builds.</summary>
    internal double BuildSeconds { get; private set; }

    /// <summary>Verifies exact candidate decisions and optionally exposes the solved carrier during the check.</summary>
    /// <param name="candidate">Candidate containing physical values and saved order witnesses.</param>
    /// <param name="remainingSeconds">Reports the caller's remaining verification budget in seconds.</param>
    /// <param name="solveSeconds">Maximum native solve time in seconds.</param>
    /// <param name="logPath">Path for this candidate's native log.</param>
    /// <param name="onVerified">Optional read-only callback receiving the solved model and canonical snapshot.</param>
    /// <returns>The same candidate status, validation and canonicalization as a fresh complete carrier.</returns>
    /// <exception cref="ObjectDisposedException">The verifier has been disposed.</exception>
    /// <exception cref="InvalidDataException">Candidate keys or physical values violate the complete-carrier contract.</exception>
    /// <remarks>The callback borrows the solved carrier only for the duration of its execution.</remarks>
    internal FullMacroCandidateVerification VerifyMacroOnly(MasterSolutionSnapshot candidate,
        Func<double> remainingSeconds, double solveSeconds, string logPath,
        Action<BasicMilpModel, MasterSolutionSnapshot>? onVerified = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Stopwatch clock = Stopwatch.StartNew();
        string sourceFingerprint = SnapshotFingerprint.Calculate(candidate);
        if (remainingSeconds() <= 0)
            return new("UnknownBudgetBeforeCompleteCarrier", clock.Elapsed.TotalSeconds, 0, 0, 0,
                sourceFingerprint, null, null, null);

        BasicMilpModel carrier = EnsureCarrier(candidate);
        List<GRBConstr> temporaryRows = [];
        FullMacroCandidateVerification result;
        try
        {
            result = FullMacroCandidateVerifier.VerifyCandidate(carrier, candidate, _policy, remainingSeconds,
                solveSeconds, logPath, onVerified, clock, sourceFingerprint, _threads, temporaryRows);
        }
        finally
        {
            try
            {
                // A malformed candidate can fail after adding rows but before publishing them.
                GRBModel native = carrier.Model;
                native.Update();
                foreach (GRBConstr row in temporaryRows)
                    native.Remove(row);
                native.NumStart = 0; // Discard every start slot, including all per-variable Start values.
                native.Set(GRB.IntParam.StartNumber, 0);
                native.Update();
                native.Reset(0);
                native.Set(GRB.IntParam.OutputFlag, 0);
                native.Set(GRB.StringParam.LogFile, string.Empty);
                carrier.IdentityAudit = null;
            }
            catch
            {
                ReleaseCarrier();
                throw;
            }
        }
        return result with { Seconds = clock.Elapsed.TotalSeconds };
    }

    /// <summary>Builds the complete model whenever the saved station-event set differs from the cached set.</summary>
    /// <param name="candidate">Candidate providing the exact saved set for the fresh-carrier builder.</param>
    /// <returns>A native carrier with no candidate fixings.</returns>
    private BasicMilpModel EnsureCarrier(MasterSolutionSnapshot candidate)
    {
        if (_carrier is not null && _stationEdgeKeys?.SetEquals(candidate.StationEventPrecedenceByKey.Keys) == true)
            return _carrier;

        ReleaseCarrier();
        Stopwatch clock = Stopwatch.StartNew();
        HashSet<string> stationEdgeKeys = new(candidate.StationEventPrecedenceByKey.Keys, StringComparer.Ordinal);
        BasicMilpModel carrier = FullMacroCandidateVerifier.BuildCarrier(_instance, candidate, _policy);
        _carrier = carrier;
        _stationEdgeKeys = stationEdgeKeys;
        BuildCount++;
        BuildSeconds += clock.Elapsed.TotalSeconds;
        return carrier;
    }

    /// <summary>Releases the owned native resources and invalidates the cached edge set.</summary>
    private void ReleaseCarrier()
    {
        BasicMilpModel? carrier = _carrier;
        _carrier = null;
        _stationEdgeKeys = null;
        carrier?.Dispose();
    }

    /// <summary>Disposes the owned carrier and prevents subsequent checks.</summary>
    public void Dispose()
    {
        _disposed = true;
        ReleaseCarrier();
    }
}
