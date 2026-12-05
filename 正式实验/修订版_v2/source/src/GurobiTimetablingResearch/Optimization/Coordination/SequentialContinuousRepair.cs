using Gurobi;
using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

internal sealed record SequentialRepairStage(string Name, string Status, double? Value);

internal sealed record SequentialRepairResult(string Status, MasterSolutionSnapshot? Snapshot,
    int IntegerVariables, int SoftRows, int IncompatibleTrackPairs, double? MinimumSlackSeconds,
    MasterValidationReport? MacroValidation, IReadOnlyList<SequentialRepairStage> ObjectiveStages);

/// <summary>Solves the fixed macro branch with soft station separations and exact lexicographic priorities.</summary>
internal static class SequentialContinuousRepair
{
    /// <summary>Minimizes slack and span, followed by service penalty and supplement when slack is zero within tolerance.</summary>
    /// <param name="instance">Input supplying all original hard macro constraints.</param>
    /// <param name="serviceWindows">The service-window policy of the macro stage.</param>
    /// <param name="branch">Initial macro integer decisions keyed by native variable name.</param>
    /// <param name="plan">Selected route and occupation separations for the current clock iterate.</param>
    /// <param name="remaining">Reports the remaining budget in seconds.</param>
    /// <param name="threads">Native LP thread limit.</param>
    /// <param name="endpointOccupationSeconds">Endpoint occupation duration to record in the new candidate.</param>
    /// <param name="logPath">Destination for the native repair log.</param>
    /// <returns>LP status and the updated clocks when both priorities complete.</returns>
    /// <exception cref="InvalidDataException">The original macro branch cannot be reproduced as a continuous model.</exception>
    internal static SequentialRepairResult Solve(TimetablingInstance instance, ServiceWindowPolicy serviceWindows,
        IReadOnlyDictionary<string, double> branch, SequentialStationRepairPlan plan, Func<double> remaining,
        int threads, int endpointOccupationSeconds, string logPath)
    {
        using var model = SequentialUpperEnvelopeRunner.BuildMacro(instance, serviceWindows, upperEnvelope: false);
        GRBModel native = model.Model;
        native.Set(GRB.IntParam.LogToConsole, 0);
        native.Set(GRB.StringParam.LogFile, logPath);
        native.Set(GRB.IntParam.Threads, threads);
        ResourceLocalSolver.ConfigureNumerics(native);
        foreach (GRBVar variable in native.GetVars().Where(variable => variable.VType != GRB.CONTINUOUS))
        {
            if (!branch.TryGetValue(variable.VarName, out double selected) || selected < variable.LB || selected > variable.UB)
                throw new InvalidDataException($"Missing or inconsistent macro branch value for {variable.VarName}.");
            variable.LB = selected;
            variable.UB = selected;
            variable.VType = GRB.CONTINUOUS;
        }

        foreach (var binding in model.StopPairProductBindings)
        {
            double product = branch[model.StopVars[binding.FirstStopId].VarName] *
                branch[model.StopVars[binding.SecondStopId].VarName];
            binding.ProductVariable.LB = product;
            binding.ProductVariable.UB = product;
        }

        native.Update();
        GRBLinExpr totalSlack = new();
        List<SequentialRepairStage> objectiveStages = [];
        int row = 0;
        foreach (SequentialSeparation separation in plan.Separations)
        {
            if (remaining() <= 0) return Result("UnknownRepairBudget");
            GRBVar slack = native.AddVar(0, GRB.INFINITY, 0, GRB.CONTINUOUS, $"sequential_slack_{row}");
            GRBLinExpr separationWithSlack = new();
            separationWithSlack.AddTerm(1, (separation.FollowingArrival ? model.ArrivalVars : model.DepartureVars)[separation.FollowingStopId]);
            separationWithSlack.AddTerm(-1, (separation.LeadingArrival ? model.ArrivalVars : model.DepartureVars)[separation.LeadingStopId]);
            separationWithSlack.AddTerm(1, slack);
            native.AddConstr(separationWithSlack, GRB.GREATER_EQUAL,
                separation.HeadwaySeconds + separation.LeadingOffset - separation.FollowingOffset, $"sequential_separation_{row}");
            totalSlack.AddTerm(1, slack);
            row++;
        }

        native.Update();
        if (native.NumIntVars != 0 || native.NumGenConstrs != 0 || native.NumSOS != 0 || native.NumQConstrs != 0)
            throw new InvalidDataException("Sequential station repair requires a purely continuous linear macro branch.");

        Dictionary<string, GRBLinExpr> originalObjectives = new(StringComparer.Ordinal);
        for (int objectiveIndex = 0; objectiveIndex < native.NumObj; objectiveIndex++)
        {
            native.Set(GRB.IntParam.ObjNumber, objectiveIndex);
            originalObjectives.Add(native.ObjNName, native.GetObjective(objectiveIndex));
        }

        GRBLinExpr span = new();
        span.AddTerm(1, native.GetVarByName("global_last_arrival"));
        span.AddTerm(-1, native.GetVarByName("global_first_departure"));
        native.NumObj = 1;
        native.SetObjective(totalSlack, GRB.MINIMIZE);
        string slackStatus = Optimize("total_slack");
        if (slackStatus != "Optimal") return Result(slackStatus);

        double minimumSlack = Math.Max(0, native.ObjVal);
        native.AddConstr(totalSlack, GRB.LESS_EQUAL, minimumSlack, "sequential_minimum_total_slack");
        native.SetObjective(span, GRB.MINIMIZE);
        string spanStatus = Optimize("global_span");
        if (spanStatus != "Optimal") return Result(spanStatus, slack: minimumSlack);
        if (minimumSlack <= TimetableTimePolicy.NumericToleranceSeconds)
        {
            native.AddConstr(span, GRB.LESS_EQUAL, native.ObjVal, "sequential_optimal_span");
            if (originalObjectives.TryGetValue("service_window_penalty", out var penalty))
            {
                native.SetObjective(penalty, GRB.MINIMIZE);
                string penaltyStatus = Optimize("service_window_penalty");
                if (penaltyStatus != "Optimal") return Result(penaltyStatus, slack: minimumSlack);
                native.AddConstr(penalty, GRB.LESS_EQUAL, native.ObjVal, "sequential_optimal_service_penalty");
            }
            native.SetObjective(originalObjectives["running_time_supplement"], GRB.MINIMIZE);
            string supplementStatus = Optimize("running_time_supplement");
            if (supplementStatus != "Optimal") return Result(supplementStatus, slack: minimumSlack);
        }

        var validation = new MasterSolutionValidator().Validate(model);
        if (!validation.IsFeasible)
            return Result("UnresolvedRepairMacroBusinessValidation", slack: minimumSlack, validation: validation);

        return Result("Optimal", MasterSolutionSnapshot.Capture(model, endpointOccupationSeconds: endpointOccupationSeconds), minimumSlack);

        /// <summary>Solves one priority against the shared wall-clock deadline.</summary>
        /// <param name="name">Recorded scalar objective name.</param>
        /// <returns>Optimal, budget expiration or the native unresolved status.</returns>
        string Optimize(string name)
        {
            double budget = remaining();
            if (budget <= 0) return "UnknownRepairBudget";
            native.Set(GRB.DoubleParam.TimeLimit, budget);
            model.Optimize();
            string status = native.Status == GRB.Status.OPTIMAL ? "Optimal" :
                native.Status == GRB.Status.TIME_LIMIT || remaining() <= 0 ? "UnknownRepairBudget" :
                $"UnresolvedRepairNativeStatus_{native.Status}";
            objectiveStages.Add(new(name, status, native.SolCount > 0 ? native.ObjVal : null));
            return status;
        }

        /// <summary>Records LP evidence alongside a candidate, if both priorities completed.</summary>
        /// <param name="status">Status of the latest optimization or budget check.</param>
        /// <param name="candidate">Updated candidate when both priorities were optimized.</param>
        /// <param name="slack">Minimum total slack when the first priority was proved optimal.</param>
        /// <param name="validation">Independent macro findings when the repaired clocks fail a hard business check.</param>
        /// <returns>Status, updated clocks and model size evidence.</returns>
        SequentialRepairResult Result(string status, MasterSolutionSnapshot? candidate = null, double? slack = null,
            MasterValidationReport? validation = null) =>
            new(status, candidate, native.NumIntVars, row, plan.IncompatibleTrackPairs, slack, validation, objectiveStages.ToArray());
    }
}
