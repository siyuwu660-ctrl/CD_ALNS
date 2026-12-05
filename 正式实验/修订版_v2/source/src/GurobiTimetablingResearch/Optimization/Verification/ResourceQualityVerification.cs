using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

internal enum StrictCandidateAuditOutcome { Unresolved, Passed, Rejected, BudgetExpired }

internal sealed record FastResourceVerification(string Status, MasterSolutionSnapshot? Candidate, double MacroSeconds, double MicroSeconds);

/// <summary>Tracks one provisional working timetable and the last strictly verified recovery anchor.</summary>
internal sealed class ResourceQualityVerification
{
    internal MasterSolutionSnapshot? Current { get; private set; }
    internal MasterSolutionSnapshot? LastStrictlyVerifiedQualityAnchor { get; private set; }
    internal MasterSolutionSnapshot? Pending { get; private set; }
    internal int FastVerifyPassButStrictRejectCount { get; private set; }
    internal bool FastVerifyFinalAuditBudgetExpired { get; private set; }
    internal int? FastVerifyLastRollbackRound { get; private set; }
    internal string? FastVerifyLastRollbackStatus { get; private set; }

    /// <summary>Sets the work timetable and records whether a strict audit is still pending.</summary>
    /// <param name="candidate">The accepted work timetable and its resource evidence.</param>
    /// <param name="strict">Whether the timetable has passed full readback.</param>
    internal void Accept(MasterSolutionSnapshot candidate, bool strict)
    {
        Current = candidate;
        Pending = strict ? null : candidate;
        if (strict) LastStrictlyVerifiedQualityAnchor = candidate;
    }

    /// <summary>Applies a strict-verification outcome and returns whether the working state was rolled back.</summary>
    /// <param name="tested">Exact timetable and witnesses submitted for strict verification.</param>
    /// <param name="outcome">Conclusive audit result or reason for leaving it pending.</param>
    /// <param name="canonical">Canonical saved timetable when the audit passed.</param>
    /// <param name="round">Round that ran the strict audit.</param>
    /// <param name="status">Detailed production verification result.</param>
    /// <param name="finalAudit">Whether this was the extra final audit of a provisional solution.</param>
    internal bool RecordAudit(MasterSolutionSnapshot tested, StrictCandidateAuditOutcome outcome,
        MasterSolutionSnapshot? canonical, int round, string status, bool finalAudit = false)
    {
        if (outcome == StrictCandidateAuditOutcome.Passed)
            LastStrictlyVerifiedQualityAnchor = canonical ?? throw new InvalidOperationException("Strict pass needs a canonical snapshot.");
        if (Pending is null || !SameCandidate(Pending, tested)) return false;

        if (outcome == StrictCandidateAuditOutcome.Passed)
            Accept(canonical!, strict: true);
        else if (outcome == StrictCandidateAuditOutcome.BudgetExpired && finalAudit)
            FastVerifyFinalAuditBudgetExpired = true;
        else if (outcome == StrictCandidateAuditOutcome.Rejected)
        {
            Current = LastStrictlyVerifiedQualityAnchor;
            Pending = null;
            FastVerifyPassButStrictRejectCount++;
            FastVerifyLastRollbackRound = round;
            FastVerifyLastRollbackStatus = status;
            return true;
        }
        return false;
    }

    /// <summary>Identifies the timetable and its selected micro resource decisions.</summary>
    /// <param name="candidate">A timetable with its current order and resource witnesses.</param>
    /// <returns>Identity for matching a pending audit or reusing an anchor profile.</returns>
    internal static string CandidateKey(MasterSolutionSnapshot candidate)
    {
        var orders = (candidate.TrackOrders ?? []).OrderBy(item => item.StationId, StringComparer.Ordinal)
            .ThenBy(item => item.TrackId, StringComparer.Ordinal).ThenBy(item => item.LeadingStopId, StringComparer.Ordinal)
            .ThenBy(item => item.FollowingStopId, StringComparer.Ordinal);
        var selected = (candidate.VerifiedMicroAssignments ?? []).OrderBy(w => w.RequirementId, StringComparer.Ordinal)
            .Select(w => new { w.StationName, w.RequirementId, w.TrackName, w.IncomingRouteId, w.OutgoingRouteId });
        int endpointSeconds=candidate.EndpointOccupationSeconds ?? StationEndpointOccupationPolicy.DefaultSeconds;
        byte[] physicalEvidence = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { selected, orders, endpointSeconds });
        return SnapshotFingerprint.Calculate(candidate) + "|" +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(physicalEvidence));
    }

    /// <summary>Tests exact timetable and resource identity, ignoring report metadata.</summary>
    internal static bool SameCandidate(MasterSolutionSnapshot first, MasterSolutionSnapshot second) =>
        ReferenceEquals(first, second) || string.Equals(CandidateKey(first), CandidateKey(second), StringComparison.Ordinal);

    /// <summary>Checks the profiler's exact assignment in memory using the full macro carrier and saved-witness rules.</summary>
    /// <param name="instance">Original instance used by the carrier and station profiler.</param>
    /// <param name="carrier">Reusable complete macro carrier.</param>
    /// <param name="candidate">Physical timetable to verify.</param>
    /// <param name="profile">Complete resource assignment evaluated for the candidate.</param>
    /// <param name="remaining">Available validation time in seconds.</param>
    /// <param name="logPath">Native carrier log path.</param>
    /// <returns>An accepted working snapshot or the reason that it could not be accepted.</returns>
    internal static FastResourceVerification VerifyWorking(TimetablingInstance instance, PersistentMacroCandidateVerifier carrier,
        MasterSolutionSnapshot candidate, ResourceConflictProfile profile, Func<double> remaining, string logPath,
        int endpointOccupationSeconds=StationEndpointOccupationPolicy.DefaultSeconds)
    {
        StationEndpointOccupationPolicy.ResolveSavedSeconds(candidate.EndpointOccupationSeconds, endpointOccupationSeconds);
        StationEndpointOccupationPolicy.ResolveSavedSeconds(profile.EndpointOccupationSeconds, endpointOccupationSeconds);
        MasterSolutionSnapshot? accepted = null;
        double microSeconds = 0;
        string microStatus = "FastFixedResourceRejected";
        var macro = carrier.VerifyMacroOnly(candidate, remaining, Math.Min(120, remaining()), logPath, (model, canonical) =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (!ResourceLnsRunner.ShouldStrictlyVerify(profile)) return;
                string fingerprint = SnapshotFingerprint.Calculate(canonical);
                var assignments = profile.Stations.Values.SelectMany(station => station.Assignments.Select(assignment =>
                    new VerifiedMicroAssignmentWitness(station.StationName, assignment.RequirementId, assignment.TrainIndex,
                        assignment.IsStop, assignment.TrackName, assignment.IncomingRoute?.RouteId, assignment.OutgoingRoute?.RouteId,
                        fingerprint, assignment.ArrivalSeconds, assignment.DepartureSeconds))).ToArray();
                if (!MacroMicroJointAcceptancePolicy.CheckIdentity(fingerprint, instance.TrainStops.Select(stop => stop.StopId), assignments).IsValid)
                    return;
                int? Headway(int leading, int following) =>
                    instance.TryGetRouteHeadwayRule(leading, following, out var rule) ? rule!.MinHeadwaySeconds : null;
                var orders = profile.Stations.Values.SelectMany(station =>
                    StationRouteTrackAssignmentSolver.CaptureOrders(station.StationName, station.Assignments, Headway)).ToArray();
                var saved = canonical with { VerifiedMicroAssignments = assignments, TrackOrders = orders,
                    SolutionRole = TimetableSolutionRole.WorkingSolution, BoundReport = null, EndpointOccupationSeconds = endpointOccupationSeconds };
                var fixedRequest = new MicroFeasibilitySlaveRequest(RemainingSeconds: remaining, FixedAssignments: assignments,
                    TrackOrders: orders, RequireTrackEvidence: true);
                var stationCheck = CheckerMicroValidationFactory.CreateSlave(endpointOccupationSeconds).Solve(model, fixedRequest);
                if (stationCheck.Status != MicroSolveStatus.Feasible || !stationCheck.IsFeasible || stationCheck.Conflicts.Count != 0)
                {
                    if (remaining() <= 0) microStatus = "UnknownFastMicroBudget";
                    return;
                }
                var witness = VerifiedMicroAssignmentValidator.Validate(instance, saved, assignments, stationCheck, endpointOccupationSeconds);
                if (witness.IsValid && remaining() > 0) accepted = saved;
            }
            finally
            {
                microSeconds = clock.Elapsed.TotalSeconds;
            }
        });
        bool passed = macro.Status == "CompleteMacroFeasible" && accepted is not null;
        return new(passed ? "FastVerifiedWorkingCandidate" : macro.Status == "CompleteMacroFeasible" ? microStatus : macro.Status,
            passed ? accepted : null, Math.Max(0, macro.Seconds - microSeconds), microSeconds);
    }
}
