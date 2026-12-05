using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

internal sealed record Stages45JointProof(bool CompleteMacro,bool JointFeasible,string Status,
    MasterSolutionSnapshot? Canonical,IReadOnlySet<int> ConflictTrains,object? MicroEvidence,
    SavedJointSnapshotVerificationResult? Readback,IReadOnlyList<PromotedMicroComponent> MicroRepairs,double Seconds,
    IReadOnlySet<string>? ConflictStopIds=null,IReadOnlyList<ConditionalMacroTimeCut>? TimeCuts=null,DirectedJointProgress? JointProgress=null, StrictCandidateAuditOutcome AuditOutcome=StrictCandidateAuditOutcome.Unresolved);

internal static class Stages45JointVerifier
{
    /// <summary>Checks Macro completion, both station verdicts and strict saved replay for the candidate.</summary>
    /// <param name="instance">Normalized timetable instance.</param>
    /// <param name="candidate">Proposed Macro clocks, stop pattern and order evidence.</param>
    /// <param name="policy">Service-window policy for objective and carrier checks.</param>
    /// <param name="remaining">Remaining overall verification budget in seconds.</param>
    /// <param name="solveSeconds">Maximum Macro completion time in seconds.</param>
    /// <param name="output">Directory for the Macro, Micro and replay evidence.</param>
    /// <param name="round">Search round used to identify this attempt.</param>
    /// <param name="promotionSlots">Maximum number of conflict components promoted for repair.</param>
    /// <param name="maximumAlternatives">Maximum alternatives per promoted component.</param>
    /// <param name="maximumConditionalRows">Maximum conditional rows per promoted component.</param>
    /// <param name="promoteWitnessFailures">Whether to retain original domains for repair of a rejected saved witness.</param>
    /// <param name="knownTimeCutIds">Known conditional time cut identifiers, if cut projection is enabled.</param>
    /// <param name="retainedCoreComponents">Previously promoted conflict support, if any.</param>
    /// <param name="batchResourceFeedback">Whether to batch time-cut and component feedback.</param>
    /// <param name="preferredAssignments">Optional fixed resource witnesses to validate.</param>
    /// <param name="allowClosedQuotaRecovery">Whether the verification may try a modified Macro candidate to satisfy quota boundaries.</param>
    /// <param name="endpointOccupationSeconds">Endpoint track occupation duration in seconds.</param>
    /// <param name="stationWorkers">Station worker budget, also used for sequential Macro solves.</param>
    /// <returns>The completion, station and readback verdicts with any projected feedback.</returns>
    internal static Stages45JointProof Verify(TimetablingInstance instance,MasterSolutionSnapshot candidate,
        ServiceWindowPolicy policy,Func<double> remaining,double solveSeconds,string output,int round,
        int promotionSlots=3,int maximumAlternatives=800,int maximumConditionalRows=200000,bool promoteWitnessFailures=false,
        IReadOnlySet<string>? knownTimeCutIds=null,IReadOnlyList<PromotedMicroComponent>? retainedCoreComponents=null,bool batchResourceFeedback=false,IReadOnlyList<VerifiedMicroAssignmentWitness>? preferredAssignments=null,
        bool allowClosedQuotaRecovery=true,
        int endpointOccupationSeconds=StationEndpointOccupationPolicy.DefaultSeconds, int stationWorkers = 1)
    {
        _ = StationEndpointOccupationPolicy.ResolveSavedSeconds(candidate.EndpointOccupationSeconds, endpointOccupationSeconds);
        var clock=System.Diagnostics.Stopwatch.StartNew();
        int threads = Math.Max(1, stationWorkers);
        if(allowClosedQuotaRecovery && ClosedQuotaCandidateRecovery.HasViolation(instance,candidate) && remaining()>0)
        {
            var recovered=ClosedQuotaCandidateRecovery.TryRecover(instance,candidate,policy,remaining,solveSeconds,
                new HashSet<string>(StringComparer.Ordinal),Path.Combine(output,$"round_{round:D3}_closed_quota_recovery.log"), threads: threads);
            if(recovered is not null)
            {
                candidate=recovered;
                // A changed timetable or stop pattern invalidates the original resource certificate.
                preferredAssignments=null;
            }
        }
        HashSet<int> conflicts=[];HashSet<string> conflictStops=new(StringComparer.OrdinalIgnoreCase);
        MasterSolutionSnapshot? joint=null;object? evidence=null;List<PromotedMicroComponent> repairs=[];List<object> repairAudit=[];
        IReadOnlyList<ConditionalMacroTimeCut> timeCuts=[];
        DirectedJointProgress? jointProgress=null;
        bool confirmedMicroRejection = false;
        FullMacroCandidateVerification macro=FullMacroCandidateVerifier.Verify(instance,candidate,policy,remaining,solveSeconds,
            Path.Combine(output,$"round_{round:D3}_complete.log"),(model,canonical)=>
            {
                var request=new MicroFeasibilitySlaveRequest(RemainingSeconds:remaining,FixedAssignments:preferredAssignments, TrackOrders:candidate.TrackOrders);
                var slave=CheckerMicroValidationFactory.CreateSlave(endpointOccupationSeconds).Solve(model,request,stationWorkers);
                var independent=CheckerMicroValidationFactory.CreateChecker(endpointOccupationSeconds).Validate(model,request,stationWorkers);
                if(knownTimeCutIds is not null)
                {
                    string source=SnapshotFingerprint.Calculate(canonical);
                    timeCuts=ExactHeadwayMacroFeedbackProjector.TryCreate(instance,canonical,source,
                        "complete_macro_fixed_candidate",$"round_{round}_global_micro",slave.Conflicts)?.ConditionalTimeCuts ?? [];
                }
                bool deferPromotion=!batchResourceFeedback && knownTimeCutIds is not null && timeCuts.Any(c=>!knownTimeCutIds.Contains(c.CutId));
                var preciseCoreStations=slave.StationResults.Where(s=>s.AssignmentResult.Status==MicroSolveStatus.ProvenInfeasible &&
                    s.ConflictCore.SupportStopIds.Count>0).Select(s=>s.StationName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach(var station in slave.StationResults.Where(s=>!s.IsFeasible || s.AssignmentResult.Status!=MicroSolveStatus.Feasible))
                {
                    conflicts.UnionWith(station.ConflictCore.TrainIndices);
                    if(preciseCoreStations.Contains(station.StationName)) conflictStops.UnionWith(station.ConflictCore.SupportStopIds);
                    else conflictStops.UnionWith(instance.TrainStops.Where(s=>s.StationName.Equals(station.StationName,StringComparison.OrdinalIgnoreCase) &&
                        (station.ConflictCore.TrainIndices.Count==0 || station.ConflictCore.TrainIndices.Contains(s.TrainIndex))).Select(s=>s.StopId));
                }
                foreach(var conflict in independent.Conflicts)
                {
                    if(conflict.FirstTrainIndex is null && conflict.SecondTrainIndex is null && preciseCoreStations.Contains(conflict.StationName)) continue;
                    conflictStops.UnionWith(instance.TrainStops.Where(s=>s.StationName.Equals(conflict.StationName,StringComparison.OrdinalIgnoreCase) &&
                        (conflict.FirstTrainIndex is null && conflict.SecondTrainIndex is null || s.TrainIndex==conflict.FirstTrainIndex || s.TrainIndex==conflict.SecondTrainIndex)).Select(s=>s.StopId));
                    if(conflict.FirstTrainIndex is int first) conflicts.Add(first);
                    if(conflict.SecondTrainIndex is int second) conflicts.Add(second);
                }
                foreach(var station in slave.StationResults.Where(s=>s.AssignmentResult.Status==MicroSolveStatus.ProvenInfeasible)
                    .OrderBy(s=>batchResourceFeedback?DirectedFeedbackPriority.LastPromotion(s.StationName,retainedCoreComponents):0)
                    .ThenByDescending(s=>s.Conflicts.Count)
                    .ThenBy(s=>s.StationName,StringComparer.Ordinal))
                {
                    if(remaining()<=0 || deferPromotion || repairs.Count>=promotionSlots) break;
                    var buildClock=System.Diagnostics.Stopwatch.StartNew();
                    var build=knownTimeCutIds is not null?DirectedMicroCoreBuilder.Build(model,station,round,retainedCoreComponents,endpointOccupationSeconds: endpointOccupationSeconds):
                        ValidityFirstHotspotComponentBuilder.BuildCompleteStationComponent(model,station.StationName,endpointOccupationSeconds,round,
                            "stages45_original_resource_repair_restricted_search");
                    var estimate=build.Component is null?null:PromotedMicroCompactRelationEstimator.Estimate(build.Component.Requirements,
                        (a,b)=>instance.TryGetRouteHeadwayRule(a,b,out _));
                    bool supported=build.IsComplete && build.Component is not null && build.AlternativeCount<=maximumAlternatives &&
                        estimate is not null && estimate.ConditionalConstraintCount<=maximumConditionalRows;
                    repairAudit.Add(new { station.StationName,build.IsComplete,build.Reason,build.RequirementCount,build.AlternativeCount,
                        estimate,supported,seconds=buildClock.Elapsed.TotalSeconds,scope="RestrictedSearch",globalInfeasibilityCut=false });
                    if(supported) repairs.Add(build.Component!);
                }
                string fingerprint=SnapshotFingerprint.Calculate(canonical);
                var assignments=VerifiedMicroAssignmentWitnessBuilder.Capture(slave,fingerprint);
                if (slave.Status == MicroSolveStatus.Feasible)
                    canonical = canonical with { TrackOrders = slave.StationResults.SelectMany(station =>
                        StationRouteTrackAssignmentSolver.CaptureOrders(station.StationName, station.AssignmentResult.SelectedAlternatives,
                            (leading, following) => instance.TryGetRouteHeadwayRule(leading, following, out var rule) ? rule!.MinHeadwaySeconds : null)).ToArray() };
                var fixedCheck=VerifiedMicroAssignmentValidator.Validate(instance,canonical,assignments,slave,endpointOccupationSeconds);
                var identity=MacroMicroJointAcceptancePolicy.CheckIdentity(fingerprint,instance.TrainStops.Select(s=>s.StopId),assignments);
                var witnessErrors=fixedCheck.Findings.Where(f=>f.Code!="missing_saved_witness").ToArray();
                var failedStations=slave.StationResults.Where(s=>s.AssignmentResult.Status!=MicroSolveStatus.Feasible || !s.IsFeasible)
                    .Select(s=>s.StationName).Concat(independent.Conflicts.Select(c=>c.StationName))
                    .Concat(instance.Stations.Where(s=>witnessErrors.Any(f=>f.Detail.Contains($"station='{s}'",StringComparison.OrdinalIgnoreCase))))
                    .Where(s=>!string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                jointProgress=new(failedStations,slave.StationResults.Count(s=>s.AssignmentResult.Status==MicroSolveStatus.Unknown),
                    timeCuts.Count,witnessErrors.Length+(identity.IsValid?0:1),
                    slave.StationResults.Count==instance.TrainStops.Select(s=>s.StationName).Distinct(StringComparer.OrdinalIgnoreCase).Count() &&
                    independent.Status!=MicroSolveStatus.Unknown && remaining()>0);
                confirmedMicroRejection = slave.Status == MicroSolveStatus.ProvenInfeasible ||
                    independent.Status == MicroSolveStatus.ProvenInfeasible ||
                    (slave.StationResults.Sum(station => station.Requirements.Count) == instance.TrainStops.Count && witnessErrors.Length > 0);
                if(promoteWitnessFailures && !fixedCheck.IsValid && !deferPromotion)
                {
                    // A rejected saved assignment is not a proof that every assignment is infeasible.
                    // Retain the complete original station domain as restricted-search guidance only.
                    var witnessStations=instance.Stations.Where(station=>fixedCheck.Findings.Any(f=>
                        f.Detail.Contains($"station='{station}'",StringComparison.OrdinalIgnoreCase)) && !preciseCoreStations.Contains(station)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    conflictStops.UnionWith(instance.TrainStops.Where(s=>witnessStations.Contains(s.StationName)).Select(s=>s.StopId));
                    foreach(string station in witnessStations)
                    {
                        if(remaining()<=0 || repairs.Count>=promotionSlots) break;
                        if(repairs.Any(c=>c.StationName.Equals(station,StringComparison.OrdinalIgnoreCase))) continue;
                        var build=ValidityFirstHotspotComponentBuilder.BuildCompleteStationComponent(model,station,endpointOccupationSeconds,round,
                            "directed_saved_witness_repair_restricted_search");
                        var estimate=build.Component is null?null:PromotedMicroCompactRelationEstimator.Estimate(build.Component.Requirements,
                            (a,b)=>instance.TryGetRouteHeadwayRule(a,b,out _));
                        bool supported=build.IsComplete && build.Component is not null && build.AlternativeCount<=maximumAlternatives &&
                            estimate is not null && estimate.ConditionalConstraintCount<=maximumConditionalRows;
                        repairAudit.Add(new { station,reason="saved_witness_rejected",build.IsComplete,build.AlternativeCount,estimate,supported,
                            scope="RestrictedSearch",globalInfeasibilityCut=false });
                        if(supported) { repairs.Add(build.Component!);conflicts.UnionWith(build.Component!.TrainIndices); }
                    }
                }
                evidence=new { status=slave.Status,conflicts=slave.Conflicts,unknownStations=slave.StationResults.Count(s=>s.AssignmentResult.Status==MicroSolveStatus.Unknown),
                    independentStatus=independent.Status,independentConflicts=independent.Conflicts,assignments=assignments.Count,identity,fixedCheck,repairAudit,
                    timeCuts,deferPromotion,jointProgress,feedbackSourceFingerprint=fingerprint };
                if(slave.Status==MicroSolveStatus.Feasible && slave.Conflicts.Count==0 && independent.Status==MicroSolveStatus.Feasible &&
                    independent.IsFeasible && independent.Conflicts.Count==0 && fixedCheck.IsValid && identity.IsValid &&
                    assignments.Count==instance.TrainStops.Count && remaining()>0)
                    joint=canonical with { VerifiedMicroAssignments=assignments,SolutionRole=TimetableSolutionRole.BestJointFeasibleSolution,
                        ServiceObjective=ServiceBusinessObjectiveEvaluator.Calculate(instance,canonical,policy),BoundReport=null,
                        EndpointOccupationSeconds=endpointOccupationSeconds };
            }, threads: threads);
        Stages45Runner.Write(output,$"round_{round:D3}_complete.json",macro with { Snapshot=null });
        Stages45Runner.Write(output,$"round_{round:D3}_micro.json",evidence);
        if (macro.Snapshot is null)
            return Result(false, false, macro.Status, null, null,
                macro.Status is "UnknownCompleteCandidateRejected" or "UnknownCompleteCarrierViolation"
                    ? StrictCandidateAuditOutcome.Rejected : BudgetOrUnresolved(macro.Status));
        if (joint is null)
            return Result(true, false, remaining() > 0 ? "UnknownOrConflictingMicro" : "UnknownJointBudget", macro.Snapshot, null,
                confirmedMicroRejection ? StrictCandidateAuditOutcome.Rejected : BudgetOrUnresolved(macro.Status));
        string path=Path.Combine(output,$"joint_candidate_{round:D3}.snapshot.json");
        MasterSolutionSnapshotStore.Save(path,instance.Meta.InstanceName,joint);
        if(remaining()<=0) return Result(true,false,"UnknownBeforeReadback",macro.Snapshot,null, StrictCandidateAuditOutcome.BudgetExpired);
        try
        {
            var readback=SavedJointSnapshotVerifier.Run(instance,path,Path.Combine(output,$"readback_{round:D3}"),.05,endpointOccupationSeconds,remaining,policy,stationWorkers);
            var loaded=MasterSolutionSnapshotStore.Load(path,instance.Meta.InstanceName,instance.Trains.Select(t=>t.TrainIndex).ToHashSet());
            var expected=ServiceBusinessObjectiveEvaluator.Calculate(instance,joint,policy);
            bool sameObjective=loaded.ServiceObjective==expected && ServiceBusinessObjectiveEvaluator.Calculate(instance,loaded,policy)==expected;
            bool accepted=readback.Passed && sameObjective && remaining()>0;
            var outcome = accepted ? StrictCandidateAuditOutcome.Passed : remaining() <= 0
                ? StrictCandidateAuditOutcome.BudgetExpired : StrictCandidateAuditOutcome.Rejected;
            return Result(true, accepted, accepted ? "JointFeasible" : outcome == StrictCandidateAuditOutcome.BudgetExpired
                ? "UnknownReadbackBudget" : "UnknownReadbackRejected", accepted ? loaded : macro.Snapshot, readback, outcome);
        }
        catch(TimeoutException) { return Result(true,false,"UnknownReadbackBudget",macro.Snapshot,null, StrictCandidateAuditOutcome.BudgetExpired); }
        catch(BoundedSnapshotCandidateRejectedException) { return Result(true,false,"UnknownFixedSavedCandidateRejected",macro.Snapshot,null, StrictCandidateAuditOutcome.Rejected); }
        StrictCandidateAuditOutcome BudgetOrUnresolved(string status) => remaining() <= 0 ||
            macro.NativeStatus == Gurobi.GRB.Status.TIME_LIMIT || status.Contains("Budget", StringComparison.Ordinal)
            ? StrictCandidateAuditOutcome.BudgetExpired : StrictCandidateAuditOutcome.Unresolved;
        Stages45JointProof Result(bool complete,bool accepted,string status,MasterSolutionSnapshot? snapshot,SavedJointSnapshotVerificationResult? readback,
            StrictCandidateAuditOutcome outcome=StrictCandidateAuditOutcome.Unresolved)
            =>new(complete,accepted,status,snapshot,conflicts,evidence,readback,repairs,clock.Elapsed.TotalSeconds,conflictStops,timeCuts,jointProgress,outcome);
    }
}
