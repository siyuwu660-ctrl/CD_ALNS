using GurobiTimetablingResearch.Optimization;

namespace C4;

/// <summary>Exercises the production state transitions used after strict audits of provisional work.</summary>
internal static class RollbackGate
{
    /// <summary>Checks best-first sequencing, genuine rejection, budget exhaustion and candidate identity.</summary>
    internal static void Run()
    {
        var best = Snapshot(11385);
        var pending = Snapshot(11386);
        var state = new ResourceQualityVerification();
        state.Accept(best, strict: true);
        state.Accept(pending, strict: false);
        var unrelated = Snapshot(11387);
        Gate.Require(!state.RecordAudit(unrelated, StrictCandidateAuditOutcome.Rejected, null, 8, "OtherCandidate"),
            "A different candidate must not roll back pending work.");
        Gate.Require(!state.RecordAudit(best, StrictCandidateAuditOutcome.Passed, best, 9, "JointFeasible"),
            "The primary joint audit must leave pending work intact.");
        Gate.Require(ReferenceEquals(state.Current, pending), "The secondary audit ran before the joint was retained.");
        Gate.Require(state.RecordAudit(pending, StrictCandidateAuditOutcome.Rejected, null, 10, "UnknownReadbackRejected", finalAudit: true),
            "An actual strict readback rejection must roll back.");
        Gate.Require(ReferenceEquals(state.Current, best) && ReferenceEquals(state.LastStrictlyVerifiedQualityAnchor, best) &&
            state.FastVerifyPassButStrictRejectCount == 1 && state.FastVerifyLastRollbackRound == 10 &&
            state.FastVerifyLastRollbackStatus == "UnknownReadbackRejected" && state.Pending is null,
            "Rollback should restore exactly the strictly verified anchor and record the audit.");
        Gate.Require(!state.RecordAudit(pending, StrictCandidateAuditOutcome.Rejected, null, 10, "Duplicate"),
            "A discarded provisional candidate cannot be counted twice.");

        state.Accept(pending, strict: false);
        Gate.Require(!state.RecordAudit(pending, StrictCandidateAuditOutcome.BudgetExpired, null, 11, "UnknownReadbackBudget", finalAudit: true) &&
            state.FastVerifyFinalAuditBudgetExpired && state.FastVerifyPassButStrictRejectCount == 1 &&
            ReferenceEquals(state.Current, pending) && ReferenceEquals(state.LastStrictlyVerifiedQualityAnchor, best),
            "A budget expiry is reported without classifying the candidate as infeasible.");
        Gate.Require(state.RecordAudit(pending, StrictCandidateAuditOutcome.Rejected, null, 12, "UnknownCompleteCarrierViolation") &&
            state.FastVerifyPassButStrictRejectCount == 2 && state.FastVerifyLastRollbackRound == 12 &&
            ReferenceEquals(state.Current, best), "The same rollback must run during search.");
        Console.WriteLine("PASS C4 rollback: joint retained, strict violations counted, budget expiry recorded separately");
    }

    /// <summary>Builds a stable macro identity for a controlled audit scenario.</summary>
    /// <param name="span">Candidate objective in seconds.</param>
    /// <returns>A snapshot used only by the audit state gate.</returns>
    private static MasterSolutionSnapshot Snapshot(double span) => new(span, new Dictionary<string, double>(),
        new Dictionary<string, double>(), new Dictionary<string, int>(), new Dictionary<string, int>(),
        new Dictionary<string, int>(), new HashSet<int>());
}
