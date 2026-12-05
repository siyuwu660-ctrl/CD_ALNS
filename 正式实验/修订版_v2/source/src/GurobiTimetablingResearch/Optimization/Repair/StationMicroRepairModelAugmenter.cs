// 车站微观修复增强器把子问题选出的径路股道替代方案加入局部 Gurobi 模型，并创建互斥选择变量。
// 增强结果保存新增变量、约束及选中方案的映射，便于求解后将可行站内分配准确写回主解快照。
using Gurobi;
using GurobiTimetablingResearch.Domain;

namespace GurobiTimetablingResearch.Optimization;

public sealed record LocalMicroRepairSelectedAlternative(
    string StationName,
    string RequirementId,
    int TrainIndex,
    string TrackName,
    int? IncomingRouteId,
    int? OutgoingRouteId,
    bool? IsStop = null);

internal sealed record PromotedMicroChoiceVariableBinding(
    string StationName,
    string RequirementId,
    int TrainIndex,
    bool IsStop,
    string TrackName,
    int? IncomingRouteId,
    int? OutgoingRouteId,
    GRBVar Variable);

internal enum PromotedMicroOrderKind { TrackOccupation, RouteHeadway }

internal sealed record PromotedMicroOrderVariableBinding(
    string StationName,
    string FirstRequirementId,
    string SecondRequirementId,
    PromotedMicroOrderKind Kind,
    StationEventSide FirstEventSide,
    StationEventSide SecondEventSide,
    GRBVar Variable,
    double FirstTimeOffsetSeconds = 0.0,
    double SecondTimeOffsetSeconds = 0.0);

internal sealed class StationMicroRepairAugmentation
{
    private readonly IReadOnlyList<(StationMicroRequirement Requirement, StationRouteTrackAlternative Alternative, GRBVar Variable)> _choices;

    private readonly IReadOnlyList<(string First, string Second, bool Forward)> _fixedTrackOrders;

    internal StationMicroRepairAugmentation(
        IReadOnlyList<(StationMicroRequirement Requirement, StationRouteTrackAlternative Alternative, GRBVar Variable)> choices,
        int conditionalConstraintCount,
        int orderVariableCount,
        int legacyOrderVariableCount,
        int boundPrunedRelationCount,
        IReadOnlyList<PromotedMicroOrderVariableBinding> orderBindings,
        IReadOnlyList<(string First, string Second, bool Forward)>? fixedTrackOrders = null)
    {
        _fixedTrackOrders = fixedTrackOrders ?? [];
        _choices = choices;
        ConditionalConstraintCount = conditionalConstraintCount;
        OrderVariableCount = orderVariableCount;
        LegacyOrderVariableCount = legacyOrderVariableCount;
        BoundPrunedRelationCount = boundPrunedRelationCount;
        OrderBindings = orderBindings;
    }

    internal int AlternativeCount => _choices.Count;
    internal int ConditionalConstraintCount { get; }
    internal int OrderVariableCount { get; }
    internal int LegacyOrderVariableCount { get; }
    internal int BoundPrunedRelationCount { get; }
    internal IReadOnlyList<PromotedMicroOrderVariableBinding> OrderBindings { get; }

    internal IReadOnlyList<PromotedMicroChoiceVariableBinding> ChoiceBindings => _choices
        .Select(choice => new PromotedMicroChoiceVariableBinding(
            choice.Requirement.StationName,
            choice.Requirement.StopId,
            choice.Requirement.TrainIndex,
            choice.Requirement.IsStop,
            choice.Alternative.TrackName,
            choice.Alternative.IncomingRoute?.RouteId,
            choice.Alternative.OutgoingRoute?.RouteId,
            choice.Variable))
        .ToList();

    internal IReadOnlyList<LocalMicroRepairSelectedAlternative> CaptureSelectedAlternatives() => _choices
        .Where(choice => choice.Variable.Get(GRB.DoubleAttr.X) >= 0.5)
        .Select(choice => new LocalMicroRepairSelectedAlternative(
            choice.Requirement.StationName,
            choice.Requirement.StopId,
            choice.Requirement.TrainIndex,
            choice.Alternative.TrackName,
            choice.Alternative.IncomingRoute?.RouteId,
            choice.Alternative.OutgoingRoute?.RouteId,
            choice.Requirement.IsStop))
        .OrderBy(choice => choice.StationName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(choice => choice.TrainIndex)
        .ThenBy(choice => choice.RequirementId, StringComparer.Ordinal)
        .ToList();

    /// <summary>Reads active physical orders from the incumbent, including directions fixed by bound pruning.</summary>
    /// <returns>One order for each selected same-track pair represented by this station extension.</returns>
    internal IReadOnlyList<TrackOrderWitness> CaptureSelectedTrackOrders() =>
        CaptureTrackOrders(ChoiceBindings, OrderBindings, _fixedTrackOrders);

    /// <summary>Captures track, visit and physical direction for active station alternatives only.</summary>
    internal static IReadOnlyList<TrackOrderWitness> CaptureTrackOrders(
        IEnumerable<PromotedMicroChoiceVariableBinding> choices, IEnumerable<PromotedMicroOrderVariableBinding> orders,
        IEnumerable<(string First, string Second, bool Forward)> fixedOrders)
    {
        var selected = choices.Where(choice => choice.Variable.X >= 0.5)
            .ToDictionary(choice => choice.RequirementId, StringComparer.OrdinalIgnoreCase);
        List<TrackOrderWitness> result = [];
        foreach (var pair in fixedOrders) Capture(pair.First, pair.Second, pair.Forward);
        foreach (var binding in orders.Where(order => order.Kind == PromotedMicroOrderKind.TrackOccupation))
            Capture(binding.FirstRequirementId, binding.SecondRequirementId, binding.Variable.X >= 0.5);
        return result;

        void Capture(string first, string second, bool forward)
        {
            if (selected.TryGetValue(first, out var left) && selected.TryGetValue(second, out var right) &&
                string.Equals(left.TrackName, right.TrackName, StringComparison.OrdinalIgnoreCase))
                result.Add(new(left.StationName, left.TrackName, forward ? first : second, forward ? second : first));
        }
    }

    /// <summary>Fixes active promoted track decisions to the certified order using unit choice coefficients.</summary>
    /// <param name="model">Model owning this station extension.</param>
    /// <param name="evidence">Physical decisions of the fixed resource assignment.</param>
    /// <param name="prefix">Unique group name for the added rows.</param>
    /// <returns>Names of the active-choice implications added to the model.</returns>
    internal IReadOnlyList<string> BindFixedOrders(BasicMilpModel model, TrackOrderIndex evidence, string prefix)
    {
        List<string> added = [];
        var byVisit = _choices.ToLookup(choice => choice.Requirement.StopId, StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var order in OrderBindings.Where(item => item.Kind == PromotedMicroOrderKind.TrackOccupation))
        {
            var rightTracks = byVisit[order.SecondRequirementId].ToLookup(choice => choice.Alternative.TrackName, StringComparer.OrdinalIgnoreCase);
            foreach (var left in byVisit[order.FirstRequirementId].GroupBy(choice => choice.Alternative.TrackName, StringComparer.OrdinalIgnoreCase))
            {
                var selected = evidence.Find(order.StationName, left.Key, order.FirstRequirementId, order.SecondRequirementId);
                if (selected == SelectedRouteEventOrder.None || !rightTracks.Contains(left.Key)) continue;
                GRBLinExpr choices = new();
                foreach (var alternative in left) choices.AddTerm(1, alternative.Variable);
                foreach (var alternative in rightTracks[left.Key]) choices.AddTerm(1, alternative.Variable);
                string name = $"{prefix}_{index++}";
                if (selected == SelectedRouteEventOrder.FirstBeforeSecond)
                    model.Model.AddConstr(order.Variable - choices, GRB.GREATER_EQUAL, -1, name);
                else
                    model.Model.AddConstr(order.Variable + choices, GRB.LESS_EQUAL, 2, name);
                added.Add(name);
            }
        }
        return added;
    }

    internal PromotedMicroComponent BuildPromotedComponent(
        string stationName,
        string sourceCore,
        int promotionIteration,
        int persistentRounds)
    {
        IReadOnlyList<PromotedStationRequirement> requirements = _choices
            .GroupBy(choice => choice.Requirement.StopId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PromotedStationRequirement(
                group.Key,
                group.First().Requirement.TrainIndex,
                group.First().Requirement.StationOrder,
                group.First().Requirement.IsStop,
                group.Select(choice => new PromotedRouteTrackAlternative(
                        choice.Alternative.TrackName,
                        choice.Alternative.IncomingRoute?.RouteId,
                        choice.Alternative.OutgoingRoute?.RouteId,
                        choice.Requirement.IsStop))
                    .Distinct()
                    .ToList()))
            .ToList();
        string trainKey = string.Join('-', requirements.Select(item => item.TrainIndex).Distinct().Order());
        string componentId = $"promoted::{stationName}::{trainKey}";
        return new PromotedMicroComponent(
            componentId,
            stationName,
            requirements.Select(item => item.TrainIndex).Distinct().Order().ToList(),
            requirements,
            "proven_station_core_or_persistent_hotspot",
            sourceCore,
            promotionIteration,
            persistentRounds,
            true);
    }
}

internal static class StationMicroRepairModelAugmenter
{
    private const double BigM = 172800.0;

    /// <summary>Adds exact station choice, occupation and directed separation rows to the borrowed model.</summary>
    /// <param name="model">Macro model and its original station event and section-order bindings.</param>
    /// <param name="requirements">Legal stop/pass domains for the visits at one station.</param>
    /// <param name="endpointOccupationSeconds">Physical endpoint occupation duration in seconds.</param>
    /// <param name="allowedAlternativesByRequirement">Optional restrictions on admissible route-track choices.</param>
    /// <param name="variablePrefix">Name prefix for this station's variables and rows.</param>
    /// <param name="remaining">Optional remaining construction time in seconds.</param>
    /// <param name="maximumRows">Available conditional-row budget.</param>
    /// <param name="maximumAlternatives">Available choice and order integer budget.</param>
    /// <param name="fixedSectionOrders">Section-order values eliminated by a compiled local model.</param>
    /// <returns>Choice and order bindings and the number of conditional rows constructed.</returns>
    internal static StationMicroRepairAugmentation Apply(
        BasicMilpModel model,
        IReadOnlyList<StationMicroRequirement> requirements,
        int endpointOccupationSeconds,
        IReadOnlyDictionary<string, IReadOnlyList<PromotedRouteTrackAlternative>>? allowedAlternativesByRequirement = null,
        string variablePrefix = "micro",Func<double>? remaining=null,int? maximumRows=null,int? maximumAlternatives=null,
        IReadOnlyDictionary<string,int>? fixedSectionOrders=null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(requirements);
        if (requirements.Count == 0)
        {
            throw new ArgumentException("A station Micro repair requires at least one station requirement.", nameof(requirements));
        }

        void CheckBudget() { if(remaining?.Invoke()<=0) throw new TimeoutException("Micro augmentation deadline expired."); }
        CheckBudget();
        List<Choice> choices = [];
        foreach ((StationMicroRequirement requirement, int requirementIndex) in requirements.Select((value, index) => (value, index)))
        {
            CheckBudget();
            StationOccupationInterval occupation = StationEndpointOccupationPolicy.Resolve(
                requirement.StopRole,
                requirement.IsStop,
                requirement.ArrivalSeconds,
                requirement.DepartureSeconds,
                endpointOccupationSeconds,
                0.0,
                86400.0);
            StationAssignmentRequirement assignmentRequirement = new(
                requirement.StopId,
                requirement.TrainIndex,
                requirement.IsStop,
                requirement.ArrivalSeconds,
                requirement.DepartureSeconds,
                occupation.StartSeconds,
                occupation.EndSeconds,
                requirement.IncomingRoutes,
                requirement.OutgoingRoutes,
                requirement.FeasibleTracks);
            IReadOnlyList<StationRouteTrackAlternative> alternatives =
                StationRouteTrackAssignmentSolver.BuildAlternatives(assignmentRequirement);
            if (allowedAlternativesByRequirement is not null &&
                allowedAlternativesByRequirement.TryGetValue(requirement.StopId, out IReadOnlyList<PromotedRouteTrackAlternative>? allowed))
            {
                alternatives = alternatives.Where(alternative => allowed.Any(item =>
                    (item.IsStop ?? requirement.IsStop) == requirement.IsStop &&
                    string.Equals(item.TrackName, alternative.TrackName, StringComparison.OrdinalIgnoreCase) &&
                    item.IncomingRouteId == alternative.IncomingRoute?.RouteId &&
                    item.OutgoingRouteId == alternative.OutgoingRoute?.RouteId)).ToList();
            }
            if (alternatives.Count == 0)
            {
                // Flexible stop decisions are represented by two requirements with the same
                // StopId.  It is legitimate for one of the stop/pass modes to have no legal
                // route-track alternative; that mode must be removed from the domain rather
                // than aborting the entire station model.  The shared stop-mode equation below
                // then fixes the stop variable to the remaining legal mode.
                continue;
            }

            foreach ((StationRouteTrackAlternative alternative, int alternativeIndex) in alternatives.Select((value, index) => (value, index)))
            {
                CheckBudget();
                if(choices.Count>=maximumAlternatives) throw new ResourceNeighborhoodSizeException("Micro alternatives exceed the configured local limit.");
                GRBVar variable = model.Model.AddVar(
                    0.0,
                    1.0,
                    0.0,
                    GRB.BINARY,
                    $"{variablePrefix}_choice_r{requirementIndex}_a{alternativeIndex}");
                choices.Add(new Choice(requirement, alternative, variable));
            }
        }

        int conditionalConstraintCount = 0;
        int orderVariableCount = 0;
        int legacyOrderVariableCount = 0;
        int boundPrunedRelationCount = 0;
        List<PromotedMicroOrderVariableBinding> orderBindings = [];
        List<(string First, string Second, bool Forward)> fixedTrackOrders = [];
        int reservedRows=0;
        void ReserveRows(int count)
        {
            CheckBudget();
            if(maximumRows is int limit && count>limit-reservedRows)
                throw new ResourceNeighborhoodSizeException($"Actual micro rows after bound pruning exceed local limit {limit} (next total {reservedRows+count}).");
            reservedRows+=count;
        }
        void ReserveOrder()
        {
            CheckBudget();
            if(choices.Count+orderBindings.Count>=maximumAlternatives)
                throw new ResourceNeighborhoodSizeException("Actual micro choice/order integers exceed the configured local limit.");
        }
        IReadOnlyList<RequirementChoiceGroup> choicesByRequirement = choices
            .GroupBy(choice => choice.Requirement.StopId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new RequirementChoiceGroup(group.Key, group.ToList()))
            .ToList();
        string? emptyRequirement = requirements.Select(item => item.StopId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(stopId => choicesByRequirement.All(group => !string.Equals(
                group.RequirementId, stopId, StringComparison.OrdinalIgnoreCase)));
        if (emptyRequirement is not null)
            throw new InvalidOperationException(
                $"Station Micro repair has an empty alternative domain for every legal stop/pass mode " +
                $"of requirement '{emptyRequirement}'.");
        foreach ((RequirementChoiceGroup requirementChoices, int requirementIndex) in
                 choicesByRequirement.Select((value, index) => (value, index)))
        {
            GRBLinExpr exactlyOne = new();
            GRBLinExpr stoppingChoice = new();
            foreach (Choice choice in requirementChoices.Choices)
            {
                exactlyOne.AddTerm(1.0, choice.Variable);
                if (choice.Requirement.IsStop)
                {
                    stoppingChoice.AddTerm(1.0, choice.Variable);
                }
            }

            // 同一作业的全部停站和通过替代共用一个选择约束，并把停站替代之和绑定到 Macro 停站变量。
            model.Model.AddConstr(
                exactlyOne,
                GRB.EQUAL,
                1.0,
                $"{variablePrefix}_choice_one_r{requirementIndex}");
            model.Model.AddConstr(
                stoppingChoice - model.StopVars[requirementChoices.RequirementId],
                GRB.EQUAL,
                0.0,
                $"{variablePrefix}_stop_mode_link_r{requirementIndex}");
        }

        // 新增候选变量后先刷新一次模型索引，随后才能可靠读取到发变量的上下界来做安全筛除和收紧 Big-M。
        model.Model.Update();

        for (int firstRequirementIndex = 0; firstRequirementIndex < choicesByRequirement.Count; firstRequirementIndex++)
        {
            for (int secondRequirementIndex = firstRequirementIndex + 1; secondRequirementIndex < choicesByRequirement.Count; secondRequirementIndex++)
            {
                CheckBudget();
                if (choicesByRequirement[firstRequirementIndex].Choices[0].Requirement.TrainIndex ==
                    choicesByRequirement[secondRequirementIndex].Choices[0].Requirement.TrainIndex)
                    continue;
                string pairName = $"r{firstRequirementIndex}_{secondRequirementIndex}";
                CompactRelationBuildCounts occupationCounts = AddCompactOccupationDisjunctions(
                    model,
                    choicesByRequirement[firstRequirementIndex],
                    choicesByRequirement[secondRequirementIndex],
                    endpointOccupationSeconds,
                    pairName,
                    variablePrefix,
                    orderBindings,ReserveRows,ReserveOrder,out OrderLiteral? trackOrder);
                if (trackOrder is { Variable: null })
                    fixedTrackOrders.Add((choicesByRequirement[firstRequirementIndex].RequirementId,
                        choicesByRequirement[secondRequirementIndex].RequirementId, trackOrder.Value));
                CompactRelationBuildCounts routeCounts = AddCompactRouteHeadways(
                    model,
                    choicesByRequirement[firstRequirementIndex],
                    choicesByRequirement[secondRequirementIndex],
                    pairName,
                    variablePrefix,
                    orderBindings,ReserveRows,ReserveOrder,CheckBudget,trackOrder,fixedSectionOrders);
                conditionalConstraintCount += occupationCounts.ConstraintCount + routeCounts.ConstraintCount;
                orderVariableCount += occupationCounts.OrderVariableCount + routeCounts.OrderVariableCount;
                legacyOrderVariableCount += occupationCounts.LegacyOrderVariableCount + routeCounts.LegacyOrderVariableCount;
                boundPrunedRelationCount += occupationCounts.BoundPrunedRelationCount + routeCounts.BoundPrunedRelationCount;
            }
        }

        model.Model.Update();
        return new StationMicroRepairAugmentation(
            choices.Select(choice => (choice.Requirement, choice.Alternative, choice.Variable)).ToList(),
            conditionalConstraintCount,
            orderVariableCount,
            legacyOrderVariableCount,
            boundPrunedRelationCount,
            orderBindings, fixedTrackOrders);
    }

    /// <summary>Builds one order for all common-track alternatives of two visits, including point occupations.</summary>
    /// <param name="model">Macro model supplying event clocks and valid bounds.</param>
    /// <param name="firstGroup">Choices of the first visit.</param>
    /// <param name="secondGroup">Choices of the second visit.</param>
    /// <param name="endpointOccupationSeconds">Endpoint occupation duration in seconds.</param>
    /// <param name="pairName">Visit pair identifier.</param>
    /// <param name="variablePrefix">Station binding name prefix.</param>
    /// <param name="orderBindings">Receives newly created order variables.</param>
    /// <param name="reserveRows">Checks the conditional-row budget.</param>
    /// <param name="reserveOrder">Checks the integer budget.</param>
    /// <param name="trackOrder">Receives the first-before-second literal if a common track exists.</param>
    /// <returns>Counts of actual variables, conditional rows and pruned relations.</returns>
    private static CompactRelationBuildCounts AddCompactOccupationDisjunctions(
        BasicMilpModel model,
        RequirementChoiceGroup firstGroup,
        RequirementChoiceGroup secondGroup,
        int endpointOccupationSeconds,
        string pairName,
        string variablePrefix,
        ICollection<PromotedMicroOrderVariableBinding> orderBindings,Action<int> reserveRows,Action reserveOrder,
        out OrderLiteral? trackOrder)
    {
        trackOrder = null;
        Dictionary<string, IReadOnlyList<Choice>> firstByTrack = firstGroup.Choices
            .GroupBy(choice => choice.Alternative.TrackName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<Choice>)group.ToList(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, IReadOnlyList<Choice>> secondByTrack = secondGroup.Choices
            .GroupBy(choice => choice.Alternative.TrackName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<Choice>)group.ToList(), StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> commonTracks = firstByTrack.Keys
            .Intersect(secondByTrack.Keys, StringComparer.OrdinalIgnoreCase)
            .OrderBy(track => track, StringComparer.OrdinalIgnoreCase)
            .ToList();
        int legacyCount = commonTracks.Sum(track =>
            firstByTrack[track].Count * secondByTrack[track].Count);
        if (commonTracks.Count == 0)
        {
            return new CompactRelationBuildCounts(0, 0, legacyCount, 0);
        }

        Choice first = firstByTrack[commonTracks[0]][0];
        Choice second = secondByTrack[commonTracks[0]][0];
        OccupationExpression firstOccupation = BuildOccupationExpressions(
            model,
            first.Requirement,
            endpointOccupationSeconds);
        OccupationExpression secondOccupation = BuildOccupationExpressions(
            model,
            second.Requirement,
            endpointOccupationSeconds);
        // A zero-duration tie admits two physical orders. Keep its shared decision.
        // Only a direction proved feasible and a converse proved impossible fixes it.
        double tolerance = TimetableTimePolicy.NumericToleranceSeconds;
        bool forwardGuaranteed = secondOccupation.StartLowerBound - firstOccupation.EndUpperBound >=
            (secondOccupation.StartLowerBound == secondOccupation.StartUpperBound &&
             firstOccupation.EndLowerBound == firstOccupation.EndUpperBound ? -tolerance : 0);
        bool reverseGuaranteed = firstOccupation.StartLowerBound - secondOccupation.EndUpperBound >=
            (firstOccupation.StartLowerBound == firstOccupation.StartUpperBound &&
             secondOccupation.EndLowerBound == secondOccupation.EndUpperBound ? -tolerance : 0);
        bool reverseImpossible = firstOccupation.StartUpperBound - secondOccupation.EndLowerBound < -tolerance;
        bool forwardImpossible = secondOccupation.StartUpperBound - firstOccupation.EndLowerBound < -tolerance;
        if ((forwardGuaranteed && reverseImpossible) || (reverseGuaranteed && forwardImpossible))
        {
            trackOrder = new(null, forwardGuaranteed, false);
            return new CompactRelationBuildCounts(0, 0, legacyCount, commonTracks.Count);
        }

        reserveRows(2*commonTracks.Count);
        reserveOrder();
        GRBVar firstBeforeSecond = model.Model.AddVar(
            0.0,
            1.0,
            0.0,
            GRB.BINARY,
            $"{variablePrefix}_track_order_{pairName}");
        trackOrder = new(firstBeforeSecond, false, false);
        orderBindings.Add(new(
            first.Requirement.StationName,
            firstGroup.RequirementId,
            secondGroup.RequirementId,
            PromotedMicroOrderKind.TrackOccupation,
            ResolveOccupationStartSide(first.Requirement.StopRole),
            ResolveOccupationStartSide(second.Requirement.StopRole),
            firstBeforeSecond,
            first.Requirement.StopRole == TrainStopRole.Origin ? -endpointOccupationSeconds : 0.0,
            second.Requirement.StopRole == TrainStopRole.Origin ? -endpointOccupationSeconds : 0.0));
        int constraintCount = 0;
        foreach ((string track, int trackIndex) in commonTracks.Select((value, index) => (value, index)))
        {
            AddActivatedOrderDisjunction(
                model,
                secondOccupation.StartExpression - firstOccupation.EndExpression,
                secondOccupation.StartLowerBound - firstOccupation.EndUpperBound,
                0.0,
                firstOccupation.StartExpression - secondOccupation.EndExpression,
                firstOccupation.StartLowerBound - secondOccupation.EndUpperBound,
                0.0,
                trackOrder,
                firstByTrack[track],
                secondByTrack[track],
                $"{variablePrefix}_track_{pairName}_t{trackIndex}");
            constraintCount += 2;
        }

        return new CompactRelationBuildCounts(1, constraintCount, legacyCount, 0);
    }

    /// <summary>Represents "first visit leads second" as a binary, its complement, or a fixed truth value.</summary>
    private sealed record OrderLiteral(GRBVar? Variable, bool Value, bool Complement)
    {
        /// <summary>Returns a unit-coefficient affine expression for the oriented Boolean.</summary>
        internal GRBLinExpr Expression()
        {
            GRBLinExpr expression = new();
            if (Variable is null) expression.AddConstant(Value ? 1 : 0);
            else
            {
                if (Complement) expression.AddConstant(1);
                expression.AddTerm(Complement ? -1 : 1, Variable);
            }
            return expression;
        }
    }

    /// <summary>Resolves the original train-pair encoding of the common incoming or outgoing section.</summary>
    /// <param name="model">Macro variables, whose section keys retain their original train ordering.</param>
    /// <param name="first">First station visit.</param>
    /// <param name="second">Second station visit.</param>
    /// <param name="firstSide">Incoming or outgoing event of the first visit.</param>
    /// <param name="secondSide">Incoming or outgoing event of the second visit.</param>
    /// <param name="fixedOrders">Section bits eliminated during local compilation.</param>
    /// <returns>First-before-second literal for the common section, or null when no shared section variable exists.</returns>
    private static OrderLiteral? SectionOrder(BasicMilpModel model, StationMicroRequirement first,
        StationMicroRequirement second, string firstSide, string secondSide, IReadOnlyDictionary<string,int>? fixedOrders)
    {
        if (firstSide != secondSide) return null;
        string? section = firstSide == "in" ? first.IncomingSectionName : first.OutgoingSectionName;
        string? other = secondSide == "in" ? second.IncomingSectionName : second.OutgoingSectionName;
        if (section is null || !string.Equals(section, other, StringComparison.OrdinalIgnoreCase)) return null;
        foreach (bool direct in new[] { true, false })
        {
            string key = BasicMilpModelBuilder.BuildSectionPrecedenceKey(section,
                direct ? first.TrainIndex : second.TrainIndex, direct ? second.TrainIndex : first.TrainIndex);
            // The section binary is zero when the first train in the stored key leads.
            if (model.SectionPrecedenceVars.TryGetValue(key, out GRBVar? sectionVariable))
            {
                if (sectionVariable.LB == sectionVariable.UB)
                    return new(null, (sectionVariable.LB < .5) == direct, false);
                return new(sectionVariable, false, direct);
            }
            if (fixedOrders is not null && fixedOrders.TryGetValue(key, out int bit))
                return new(null, (bit == 0) == direct, false);
        }
        return null;
    }

    /// <summary>Enforces recorded route gaps under the selected track order and the corresponding section-side order.</summary>
    /// <param name="model">Macro model with station clocks and section orders.</param>
    /// <param name="firstGroup">Choices of the first visit.</param>
    /// <param name="secondGroup">Choices of the second visit.</param>
    /// <param name="pairName">Visit pair identifier.</param>
    /// <param name="variablePrefix">Station binding name prefix.</param>
    /// <param name="orderBindings">Receives new free event-pair order variables.</param>
    /// <param name="reserveRows">Checks the conditional-row budget.</param>
    /// <param name="reserveOrder">Checks the integer budget.</param>
    /// <param name="checkBudget">Checks remaining construction time.</param>
    /// <param name="trackOrder">Physical order applying only to alternatives on the same track.</param>
    /// <param name="fixedSectionOrders">Section-order bits eliminated during local model compilation.</param>
    /// <returns>Counts of actual variables and conditional rows, and of pruned relations.</returns>
    private static CompactRelationBuildCounts AddCompactRouteHeadways(
        BasicMilpModel model,
        RequirementChoiceGroup firstGroup,
        RequirementChoiceGroup secondGroup,
        string pairName,
        string variablePrefix,
        ICollection<PromotedMicroOrderVariableBinding> orderBindings,Action<int> reserveRows,Action reserveOrder,Action checkBudget,
        OrderLiteral? trackOrder, IReadOnlyDictionary<string,int>? fixedSectionOrders)
    {
        int constraintCount = 0;
        int orderVariableCount = 0;
        int legacyOrderVariableCount = 0;
        int boundPrunedRelationCount = 0;
        foreach (string firstSide in new[] { "in", "out" })
        {
            IReadOnlyList<RouteChoiceGroup> firstRoutes = BuildRouteChoiceGroups(firstGroup, firstSide);
            if (firstRoutes.Count == 0)
            {
                continue;
            }
            foreach (string secondSide in new[] { "in", "out" })
            {
                IReadOnlyList<RouteChoiceGroup> secondRoutes = BuildRouteChoiceGroups(secondGroup, secondSide);
                if (secondRoutes.Count == 0)
                {
                    continue;
                }

                GRBVar firstTime = ResolveEventTime(model, firstGroup, firstSide);
                GRBVar secondTime = ResolveEventTime(model, secondGroup, secondSide);
                double forwardLower = secondTime.LB - firstTime.UB;
                double reverseLower = firstTime.LB - secondTime.UB;
                double tolerance = TimetableTimePolicy.NumericToleranceSeconds;
                bool anchored = firstTime.LB == firstTime.UB && secondTime.LB == secondTime.UB;
                double pruningTolerance = anchored ? tolerance : 0;
                bool? timeOrder = forwardLower > tolerance ? true : reverseLower > tolerance ? false : null;
                OrderLiteral? sectionOrder = SectionOrder(model, firstGroup.Choices[0].Requirement,
                    secondGroup.Choices[0].Requirement, firstSide, secondSide, fixedSectionOrders);
                List<RouteRelation> activeRelations = [];
                foreach (RouteChoiceGroup firstRoute in firstRoutes)
                {
                    checkBudget();
                    foreach (RouteChoiceGroup secondRoute in secondRoutes)
                    {
                        int? forward = FindHeadway(model.Instance, firstRoute.Route.RouteId, secondRoute.Route.RouteId);
                        int? reverse = FindHeadway(model.Instance, secondRoute.Route.RouteId, firstRoute.Route.RouteId);
                        bool sameTrack = string.Equals(firstRoute.Route.TrackName, secondRoute.Route.TrackName,
                            StringComparison.OrdinalIgnoreCase);
                        // Same-track occupation already orders every event for a zero/zero pair;
                        // a shared section can also order visits on different tracks.
                        if (!forward.HasValue && !reverse.HasValue && sectionOrder is null) continue;
                        if (forward.HasValue || reverse.HasValue)
                            legacyOrderVariableCount += firstRoute.Choices.Count * secondRoute.Choices.Count;
                        int forwardBoundary = forward ?? 0;
                        int reverseBoundary = reverse ?? 0;
                        bool forwardSafe = forwardLower >= forwardBoundary - pruningTolerance;
                        bool reverseSafe = reverseLower >= reverseBoundary - pruningTolerance;
                        bool forced = sameTrack || sectionOrder is not null;
                        if (!forced && (forwardSafe || reverseSafe))
                        {
                            boundPrunedRelationCount++;
                            continue;
                        }
                        bool includeForward = !forwardSafe && timeOrder != false;
                        bool includeReverse = !reverseSafe && timeOrder != true;
                        if (!includeForward && !includeReverse)
                        {
                            boundPrunedRelationCount++;
                            continue;
                        }
                        reserveRows((includeForward ? 1 : 0) + (includeReverse ? 1 : 0));
                        activeRelations.Add(new(firstRoute, secondRoute, forwardBoundary, reverseBoundary,
                            includeForward, includeReverse));
                    }
                }

                string eventName = $"{pairName}_{firstSide}_{secondSide}";
                string linkName = $"{variablePrefix}_couple_{eventName}";
                if (activeRelations.Count == 0 && sectionOrder is null) continue;

                // A known temporal order or a shared section literal can stand in for the route
                // Boolean exactly. Otherwise one Boolean selects the direction for this event pair.
                OrderLiteral routeOrder;
                if (timeOrder.HasValue) routeOrder = new(null, timeOrder.Value, false);
                else if (sectionOrder is not null) routeOrder = sectionOrder;
                else
                {
                    reserveOrder();
                    GRBVar variable = model.Model.AddVar(0, 1, 0, GRB.BINARY,
                        $"{variablePrefix}_route_order_{eventName}");
                    routeOrder = new(variable, false, false);
                    orderBindings.Add(new(firstGroup.Choices[0].Requirement.StationName,
                        firstGroup.RequirementId, secondGroup.RequirementId, PromotedMicroOrderKind.RouteHeadway,
                        firstSide == "in" ? StationEventSide.Incoming : StationEventSide.Outgoing,
                        secondSide == "in" ? StationEventSide.Incoming : StationEventSide.Outgoing, variable));
                    orderVariableCount++;
                }

                if (timeOrder.HasValue && sectionOrder is not null &&
                    (sectionOrder.Variable is not null || sectionOrder.Value != timeOrder.Value))
                {
                    reserveRows(1);
                    model.Model.AddConstr(sectionOrder.Expression(), GRB.EQUAL, timeOrder.Value ? 1 : 0,
                        linkName + "_section");
                    constraintCount++;
                }
                // For strictly separated event windows the occupation disjunction already
                // selects this direction whenever the two visits share a track.
                if (!timeOrder.HasValue && trackOrder is not null)
                {
                    foreach (IGrouping<string,Choice> left in firstGroup.Choices
                        .Where(choice => ResolveRoute(choice, firstSide) is not null)
                        .GroupBy(choice => choice.Alternative.TrackName, StringComparer.OrdinalIgnoreCase))
                    {
                        Choice[] right = secondGroup.Choices.Where(choice =>
                            string.Equals(choice.Alternative.TrackName, left.Key, StringComparison.OrdinalIgnoreCase) &&
                            ResolveRoute(choice, secondSide) is not null).ToArray();
                        if (right.Length == 0) continue;
                        if (routeOrder.Variable is null && trackOrder.Variable is null &&
                            routeOrder.Value == trackOrder.Value) continue;
                        GRBLinExpr bothTracks = new();
                        foreach (Choice choice in left) bothTracks.AddTerm(1, choice.Variable);
                        foreach (Choice choice in right) bothTracks.AddTerm(1, choice.Variable);
                        // |u_route - u_track| <= 2 - W1 - W2, using unit coefficients only.
                        reserveRows(2);
                        model.Model.AddConstr(bothTracks + routeOrder.Expression() - trackOrder.Expression(),
                            GRB.LESS_EQUAL, 2, linkName + "_track_a_" + left.Key);
                        model.Model.AddConstr(bothTracks + trackOrder.Expression() - routeOrder.Expression(),
                            GRB.LESS_EQUAL, 2, linkName + "_track_b_" + left.Key);
                        constraintCount += 2;
                    }
                }
                foreach (RouteRelation relation in activeRelations)
                {
                    AddActivatedOrderDisjunction(
                        model,
                        secondTime - firstTime,
                        secondTime.Get(GRB.DoubleAttr.LB) - firstTime.Get(GRB.DoubleAttr.UB),
                        relation.ForwardHeadwaySeconds,
                        firstTime - secondTime,
                        firstTime.Get(GRB.DoubleAttr.LB) - secondTime.Get(GRB.DoubleAttr.UB),
                        relation.ReverseHeadwaySeconds,
                        routeOrder,
                        relation.First.Choices,
                        relation.Second.Choices,
                        $"{variablePrefix}_route_{eventName}_q{relation.First.Route.RouteId}_{relation.Second.Route.RouteId}",
                        relation.IncludeForward, relation.IncludeReverse);
                    constraintCount += (relation.IncludeForward ? 1 : 0) + (relation.IncludeReverse ? 1 : 0);
                }
            }
        }

        return new CompactRelationBuildCounts(
            orderVariableCount,
            constraintCount,
            legacyOrderVariableCount,
            boundPrunedRelationCount);
    }

    private static IReadOnlyList<RouteChoiceGroup> BuildRouteChoiceGroups(
        RequirementChoiceGroup requirementGroup,
        string side)
    {
        return requirementGroup.Choices
            .Where(choice => ResolveRoute(choice, side) is not null)
            .GroupBy(choice => ResolveRoute(choice, side)!.RouteId)
            .Select(group => new RouteChoiceGroup(
                ResolveRoute(group.First(), side)!,
                group.ToList()))
            .OrderBy(group => group.Route.RouteId)
            .ToList();
    }

    private static RouteRecord? ResolveRoute(Choice choice, string side) =>
        side == "in" ? choice.Alternative.IncomingRoute : choice.Alternative.OutgoingRoute;

    private static GRBVar ResolveEventTime(
        BasicMilpModel model,
        RequirementChoiceGroup group,
        string side) => side == "in"
        ? model.ArrivalVars[group.RequirementId]
        : model.DepartureVars[group.RequirementId];

    private static StationEventSide ResolveOccupationStartSide(TrainStopRole role) =>
        role == TrainStopRole.Origin ? StationEventSide.Outgoing : StationEventSide.Incoming;

    private static void AddActivatedOrderDisjunction(
        BasicMilpModel model,
        GRBLinExpr forwardExpression,
        double forwardLowerBound,
        double forwardRightHandSide,
        GRBLinExpr reverseExpression,
        double reverseLowerBound,
        double reverseRightHandSide,
        OrderLiteral firstBeforeSecond,
        IReadOnlyList<Choice> firstActivationChoices,
        IReadOnlyList<Choice> secondActivationChoices,
        string constraintPrefix, bool includeForward=true, bool includeReverse=true)
    {
        double forwardRelaxation = SafeRelaxation(forwardRightHandSide, forwardLowerBound);
        double reverseRelaxation = SafeRelaxation(reverseRightHandSide, reverseLowerBound);
        AddActivationRelaxation(
            forwardExpression,
            forwardRelaxation,
            firstBeforeSecond,
            relaxWhenOrderIsOne: false,
            firstActivationChoices,
            secondActivationChoices);
        AddActivationRelaxation(
            reverseExpression,
            reverseRelaxation,
            firstBeforeSecond,
            relaxWhenOrderIsOne: true,
            firstActivationChoices,
            secondActivationChoices);
        if (includeForward) model.Model.AddConstr(
            forwardExpression,
            GRB.GREATER_EQUAL,
            forwardRightHandSide,
            $"{constraintPrefix}_fwd");
        if (includeReverse) model.Model.AddConstr(
            reverseExpression,
            GRB.GREATER_EQUAL,
            reverseRightHandSide,
            $"{constraintPrefix}_rev");
    }

    private static void AddActivationRelaxation(
        GRBLinExpr expression,
        double relaxation,
        OrderLiteral orderVariable,
        bool relaxWhenOrderIsOne,
        IReadOnlyList<Choice> firstActivationChoices,
        IReadOnlyList<Choice> secondActivationChoices)
    {
        if (relaxation <= 0.0)
        {
            return;
        }

        if (orderVariable.Variable is null)
        {
            if (orderVariable.Value == relaxWhenOrderIsOne) expression.AddConstant(relaxation);
        }
        else if (relaxWhenOrderIsOne != orderVariable.Complement)
        {
            expression.AddTerm(relaxation, orderVariable.Variable);
        }
        else
        {
            expression.AddConstant(relaxation);
            expression.AddTerm(-relaxation, orderVariable.Variable);
        }
        expression.AddConstant(2.0 * relaxation);
        foreach (Choice choice in firstActivationChoices)
        {
            expression.AddTerm(-relaxation, choice.Variable);
        }
        foreach (Choice choice in secondActivationChoices)
        {
            expression.AddTerm(-relaxation, choice.Variable);
        }
    }

    private static double SafeRelaxation(double rightHandSide, double expressionLowerBound)
    {
        if (!double.IsFinite(expressionLowerBound))
        {
            return BigM;
        }
        return Math.Max(0.0, rightHandSide - expressionLowerBound);
    }

    private static OccupationExpression BuildOccupationExpressions(
        BasicMilpModel model,
        StationMicroRequirement requirement,
        int endpointOccupationSeconds)
    {
        GRBVar arrival = model.ArrivalVars[requirement.StopId];
        GRBVar departure = model.DepartureVars[requirement.StopId];
        return requirement.StopRole switch
        {
            TrainStopRole.Origin => new OccupationExpression(
                departure - endpointOccupationSeconds,
                departure,
                departure.Get(GRB.DoubleAttr.LB) - endpointOccupationSeconds,
                departure.Get(GRB.DoubleAttr.UB) - endpointOccupationSeconds,
                departure.Get(GRB.DoubleAttr.LB),
                departure.Get(GRB.DoubleAttr.UB)),
            TrainStopRole.Destination => new OccupationExpression(
                arrival,
                arrival + endpointOccupationSeconds,
                arrival.Get(GRB.DoubleAttr.LB),
                arrival.Get(GRB.DoubleAttr.UB),
                arrival.Get(GRB.DoubleAttr.LB) + endpointOccupationSeconds,
                arrival.Get(GRB.DoubleAttr.UB) + endpointOccupationSeconds),
            _ => new OccupationExpression(
                arrival,
                departure,
                arrival.Get(GRB.DoubleAttr.LB),
                arrival.Get(GRB.DoubleAttr.UB),
                departure.Get(GRB.DoubleAttr.LB),
                departure.Get(GRB.DoubleAttr.UB))
        };
    }

    private static int? FindHeadway(TimetablingInstance instance, int leadingRouteId, int followingRouteId) =>
        instance.TryGetRouteHeadwayRule(leadingRouteId, followingRouteId, out RouteHeadwayRule? rule) && rule is not null
            ? rule.MinHeadwaySeconds
            : null;

    private sealed record Choice(
        StationMicroRequirement Requirement,
        StationRouteTrackAlternative Alternative,
        GRBVar Variable);

    private sealed record RequirementChoiceGroup(
        string RequirementId,
        IReadOnlyList<Choice> Choices);

    private sealed record RouteChoiceGroup(
        RouteRecord Route,
        IReadOnlyList<Choice> Choices);

    private sealed record RouteRelation(
        RouteChoiceGroup First,
        RouteChoiceGroup Second,
        int ForwardHeadwaySeconds,
        int ReverseHeadwaySeconds,
        bool IncludeForward, bool IncludeReverse);

    private sealed record OccupationExpression(
        GRBLinExpr StartExpression,
        GRBLinExpr EndExpression,
        double StartLowerBound,
        double StartUpperBound,
        double EndLowerBound,
        double EndUpperBound);

    private readonly record struct CompactRelationBuildCounts(
        int OrderVariableCount,
        int ConstraintCount,
        int LegacyOrderVariableCount,
        int BoundPrunedRelationCount);
}
