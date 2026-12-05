using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gurobi;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.IO;
using GurobiTimetablingResearch.Optimization;

namespace C1Gates;

/// <summary>Checks fixed synthetic witnesses using both production validators and solves the overtaking case on the complete microscopic MILP.</summary>
internal static class GateChecks
{
    private sealed record Visit(string Id, int Train, string Station, string Track, bool Stop,
        double Arrival, double Departure, int? Incoming, int? Outgoing);
    private sealed record Fixture(string Name, bool Expected, Dictionary<string,int> Orders, Visit[] Visits, bool InputPreflightOnly);
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Checks each synthetic input independently, including its bound snapshot and native crossing solution.</summary>
    /// <param name="fixtures">Directory populated with synthetic case.json and input tables.</param>
    /// <param name="output">Directory used only for generated evidence.</param>
    /// <returns>True when every observed result matches its declared expectation.</returns>
    internal static bool CheckAll(string fixtures, string output)
    {
        bool passed = true;
        foreach (string folder in Directory.GetDirectories(fixtures).Order(StringComparer.Ordinal))
        {
            var contract = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(Path.Combine(folder, "case.json")), Options)
                ?? throw new InvalidDataException("Invalid fixture descriptor.");
            if (contract.InputPreflightOnly)
            {
                passed &= CheckEndpointDataPreflight(folder);
                continue;
            }
            var instance = new NormalizedDatasetLoader().Load(folder);
            var arrivals = contract.Visits.ToDictionary(visit => visit.Id, visit => visit.Arrival);
            var departures = contract.Visits.ToDictionary(visit => visit.Id, visit => visit.Departure);
            var stops = contract.Visits.ToDictionary(visit => visit.Id, visit => visit.Stop ? 1 : 0);
            Dictionary<string,double> supplements = [];
            foreach (var train in instance.Trains)
                foreach (var stop in train.OrderedStops.Skip(1))
                    supplements.Add($"{train.TrainIndex}::{stop.IncomingSectionName}",0);
            MasterSolutionSnapshot candidate = new(0, arrivals, departures, stops, contract.Orders,
                new Dictionary<string,int>(), instance.Trains.Select(t=>t.TrainIndex).ToHashSet(), supplements);
            string caseOut = Path.Combine(output, contract.Name);
            Directory.CreateDirectory(caseOut);
            bool correct;
            if (contract.Name == "04_terminal_origin")
            {
                Visit terminal = contract.Visits.Single(visit => visit.Station == "B" && visit.Incoming.HasValue);
                Visit origin = contract.Visits.Single(visit => visit.Station == "B" && visit.Outgoing.HasValue);
                var order = new TrackOrderWitness("B", terminal.Track, terminal.Id, origin.Id);
                var reverse = new TrackOrderWitness("B", terminal.Track, origin.Id, terminal.Id);
                correct = instance.TryGetRouteHeadwayRule(10, 13, out var forward) && forward?.MinHeadwaySeconds == 60 &&
                    instance.TryGetRouteHeadwayRule(13, 10, out var backward) && backward?.MinHeadwaySeconds == 0;
                correct &= CheckSnapshot(instance, folder, Path.Combine(caseOut, "terminal-first"),
                    AttachWitnesses(candidate with { TrackOrders = [order] }, contract), false);
                correct &= CheckSnapshot(instance, folder, Path.Combine(caseOut, "origin-first"),
                    AttachWitnesses(candidate with { TrackOrders = [reverse] }, contract), true);
                correct &= CheckSnapshot(instance, folder, Path.Combine(caseOut, "legacy-unknown"),
                    AttachWitnesses(candidate, contract), false, legacyUnknown: true);
                correct &= CheckEndpointOrders(instance, contract, caseOut, folder);
            }
            else
                correct = CheckSnapshot(instance, folder, caseOut, AttachWitnesses(candidate, contract), contract.Expected);
            if (contract.Name.StartsWith("07") || contract.Name.StartsWith("08")) correct &= CheckFixedBounds(instance, contract);
            if(contract.Name=="05_overtake") correct &= SolveOvertake(instance,contract,caseOut,folder);
            passed &= correct;
        }
        return passed;
    }

    /// <summary>Check a rejected production input against the underlying one-direction-only CSV and replay loader.</summary>
    /// <param name="folder">Synthetic terminal-origin dataset with only route 10 to 13 recorded.</param>
    /// <returns>True when production rejects the precise missing direction and replay keeps its raw absence.</returns>
    private static bool CheckEndpointDataPreflight(string folder)
    {
        var loader = new NormalizedDatasetLoader();
        var replay = loader.LoadForSnapshotReplay(folder);
        bool raw = replay.TryGetRouteHeadwayRule(10, 13, out var forward) && forward?.MinHeadwaySeconds == 60 &&
            !replay.TryGetRouteHeadwayRule(13, 10, out _);
        try
        {
            loader.Load(folder);
        }
        catch (InvalidDataException exception) when (exception.Message.Contains("ENDPOINT_HEADWAY_DIRECTION_MISSING", StringComparison.Ordinal))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { dataset = replay.Meta.InstanceName, stage = "production input preflight",
                exception.Message, terminalToOrigin = forward?.MinHeadwaySeconds, originToTerminal = (int?)null, correct = raw }));
            return raw;
        }
        Console.WriteLine(JsonSerializer.Serialize(new { dataset = replay.Meta.InstanceName, stage = "input unexpectedly accepted", correct = false }));
        return false;
    }

    /// <summary>Stamp the fixed fixture's selected routes with its actual candidate identity.</summary>
    /// <param name="candidate">Candidate clocks, macro decisions, and available physical order evidence.</param>
    /// <param name="fixture">Fixed selected station-track-route alternatives.</param>
    /// <returns>Candidate with complete saved station witnesses.</returns>
    private static MasterSolutionSnapshot AttachWitnesses(MasterSolutionSnapshot candidate, Fixture fixture)
    {
        string fingerprint = SnapshotFingerprint.Calculate(candidate);
        var witnesses = fixture.Visits.Select(visit => new VerifiedMicroAssignmentWitness(visit.Station, visit.Id, visit.Train,
            visit.Stop, visit.Track, visit.Incoming, visit.Outgoing, fingerprint, visit.Arrival, visit.Departure)).ToArray();
        return candidate with { VerifiedMicroAssignments = witnesses };
    }

    /// <summary>Serialize a fixture and verify the identical bytes with the production saved-joint verifier and independent CLI.</summary>
    /// <param name="instance">Loaded normalized input.</param>
    /// <param name="folder">Input directory passed to the independent CLI.</param>
    /// <param name="output">Dedicated output directory for this scenario.</param>
    /// <param name="candidate">Fixed macro and micro choices.</param>
    /// <param name="expected">Expected success of both full validators.</param>
    /// <param name="legacyUnknown">Write a genuine version-five snapshot missing track orders and require an evidence finding.</param>
    /// <returns>Whether both full validators and their detailed findings match the expected outcome.</returns>
    private static bool CheckSnapshot(TimetablingInstance instance, string folder, string output,
        MasterSolutionSnapshot candidate, bool expected, bool legacyUnknown = false)
    {
        Directory.CreateDirectory(output);
        string path = Path.Combine(output, "fixture.snapshot.json");
        MasterSolutionSnapshotStore.Save(path, instance.Meta.InstanceName, candidate);
        if (legacyUnknown)
        {
            var legacy = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            legacy.Remove("trackOrders");
            legacy["formatVersion"] = 5;
            File.WriteAllText(path, legacy.ToJsonString());
        }
        var timer = Stopwatch.StartNew();
        var main = SavedJointSnapshotVerifier.Run(instance, path, output, 0.05, 0, () => Math.Max(0, 30 - timer.Elapsed.TotalSeconds));
        var other = Independent(folder, path, legacyUnknown);
        using var report = JsonDocument.Parse(File.ReadAllText(main.ReportPath));
        var findings = report.RootElement.GetProperty("fixedAssignmentValidation").GetProperty("findings");
        string mainCode = legacyUnknown ? "insufficient_track_order_evidence" : "saved_route_headway_violation";
        string independentCode = legacyUnknown ? "INSUFFICIENT_TRACK_ORDER_EVIDENCE" : "STATION_EXACT_ROUTE_HEADWAY";
        string decision = report.RootElement.GetProperty("decision").GetString()!;
        string expectedDecision = legacyUnknown ? "insufficient_track_order_evidence" : expected ? "passed" : "rejected";
        bool correct = decision == expectedDecision && main.FixedAssignmentValid == expected && main.Passed == expected &&
            findings.GetArrayLength() == (expected ? 0 : 1) && other.Length == (expected ? 0 : 1) &&
            findings.EnumerateArray().All(row => row.GetProperty("code").GetString() == mainCode) &&
            other.All(row => row.GetProperty("ruleId").GetString() == independentCode);
        Console.WriteLine(JsonSerializer.Serialize(new { name = instance.Meta.InstanceName, scenario = Path.GetFileName(output),
            expected, decision, primary = main.Passed, primaryFixed = main.FixedAssignmentValid, independent = other.Length == 0,
            mainDetail = findings, independentDetail = other, correct }));
        return correct;
    }

    /// <summary>Runs the complete stand-alone production CLI against the exact serialized snapshot used by the main verifier.</summary>
    /// <param name="folder">Normalized input directory.</param>
    /// <param name="snapshot">Existing standalone joint snapshot file.</param>
    /// <param name="missingTrackOrder">Require incomplete evidence and exit 3 for an unwitnessed legacy endpoint tie.</param>
    /// <returns>Detailed findings for the confirmed snapshot identity; process and reporting errors throw.</returns>
    private static JsonElement[] Independent(string folder, string snapshot, bool missingTrackOrder = false)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute=false, RedirectStandardOutput=true, RedirectStandardError=true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"GurobiTimetablingResearch.ReadOnlyValidation.dll"));
        start.ArgumentList.Add("--verify-saved-joint");
        start.ArgumentList.Add("--dataset="+Path.GetFullPath(folder));
        start.ArgumentList.Add("--snapshot="+Path.GetFullPath(snapshot));
        start.ArgumentList.Add("--endpoint-occupation-seconds=0");
        start.ArgumentList.Add("--running-time-supplement-ratio=0.05");
        using var process=Process.Start(start) ?? throw new IOException("Independent validator did not start.");
        var standardOutput=process.StandardOutput.ReadToEndAsync();
        var standardError=process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill(entireProcessTree:true);
            throw new TimeoutException("Independent validation exceeded 30 s.");
        }
        string json=standardOutput.GetAwaiter().GetResult();
        string error=standardError.GetAwaiter().GetResult();
        File.WriteAllText(Path.ChangeExtension(snapshot,".independent.json"),json);
        if (missingTrackOrder ? process.ExitCode != 3 : process.ExitCode is not (0 or 2))
            throw new InvalidOperationException($"Independent validation failed with exit {process.ExitCode}: {error}");
        using var document=JsonDocument.Parse(json);
        JsonElement report=document.RootElement;
        string expectedHash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(snapshot)));
        if (report.GetProperty("snapshotSha256").GetString()!=expectedHash || !report.GetProperty("identity").GetBoolean() ||
            report.GetProperty("complete").GetBoolean() == missingTrackOrder || report.GetProperty("passed").GetBoolean()!=(process.ExitCode==0))
            throw new InvalidDataException("The independent validator did not confirm the complete snapshot identity.");
        JsonElement[] findings=report.GetProperty("findings").EnumerateArray().Select(row=>row.Clone()).ToArray();
        string conclusion = missingTrackOrder ? "VALIDATION_INCOMPLETE" : process.ExitCode == 0 ? "VALIDATED_FEASIBLE" : "VALIDATED_VIOLATIONS";
        if (report.GetProperty("conclusion").GetString() != conclusion || (findings.Length==0)!=(process.ExitCode==0) ||
            findings.Any(row => row.GetProperty("severity").GetString() != (missingTrackOrder ? "INCOMPLETE" : "VIOLATION")))
            throw new InvalidDataException("Unexpected independent finding: "+json);
        return findings;
    }

    /// <summary>Holds a common zero-duration endpoint and both witnesses fixed and observes the latent track-order direction.</summary>
    /// <param name="instance">The synthetic terminal-origin instance with directed headways of 60 and 0 seconds.</param>
    /// <param name="fixture">The identical-second fixed timetable.</param>
    /// <param name="output">Directory for native endpoint snapshots and both production readbacks.</param>
    /// <param name="folder">Normalized input directory.</param>
    /// <returns>Whether free and fixed directions obtain their expected native statuses and captured orders.</returns>
    private static bool CheckEndpointOrders(TimetablingInstance instance, Fixture fixture, string output, string folder)
    {
        bool fixedDirectionsCorrect = true;
        foreach (string scenario in new[] { "free", "terminalFirst", "originFirst" })
        {
            using var master = new BasicMilpModelBuilder(instance, neighborRadius: int.MaxValue, screenTemporalPrecedence:false).Build();
            var timer = Stopwatch.StartNew();
            var extensions = DirectJointMipRunner.AddCompleteMicro(master, () => 30 - timer.Elapsed.TotalSeconds);
            var visitById = fixture.Visits.ToDictionary(visit => visit.Id);
            foreach (var visit in fixture.Visits)
            {
                master.ArrivalVars[visit.Id].LB = master.ArrivalVars[visit.Id].UB = visit.Arrival;
                master.DepartureVars[visit.Id].LB = master.DepartureVars[visit.Id].UB = visit.Departure;
            }
            foreach (var binding in extensions.SelectMany(item => item.ChoiceBindings))
            {
                var visit = visitById[binding.RequirementId];
                bool selected = binding.IsStop == visit.Stop && binding.TrackName == visit.Track &&
                    binding.IncomingRouteId == visit.Incoming && binding.OutgoingRouteId == visit.Outgoing;
                binding.Variable.LB = binding.Variable.UB = selected ? 1 : 0;
            }
            var track = extensions.SelectMany(item=>item.OrderBindings)
                .Where(item=>item.StationName=="B" && item.Kind==PromotedMicroOrderKind.TrackOccupation).SingleOrDefault();
            if (track is null)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { diagnostic="endpoint order",scenario,trackVariable="absent" }));
                fixedDirectionsCorrect = false;
                continue;
            }
            bool terminalIsFirst = visitById[track.FirstRequirementId].Train == 1;
            if (scenario!="free") track.Variable.LB = track.Variable.UB = (terminalIsFirst == (scenario=="terminalFirst")) ? 1 : 0;
            master.Model.Set(GRB.IntParam.OutputFlag,0);
            master.Model.Set(GRB.IntParam.Threads,1);
            master.Model.Set(GRB.DoubleParam.TimeLimit,5.0);
            ResourceLocalSolver.ConfigureNumerics(master.Model);
            master.Optimize();
            bool incumbent = master.HasIncumbentSolution;
            if (scenario=="terminalFirst") fixedDirectionsCorrect &= !incumbent && master.Model.Status==GRB.Status.INFEASIBLE;
            if (scenario!="terminalFirst") fixedDirectionsCorrect &= incumbent;
            if (incumbent)
            {
                var native = CaptureNativeSnapshot(master, extensions);
                var actualOrder = native.TrackOrders!.Single(item => item.StationId == "B" && item.TrackId == "1");
                fixedDirectionsCorrect &= actualOrder.LeadingStopId == "train-2-stop-1" && actualOrder.FollowingStopId == "train-1-stop-2";
                string nativeOutput = Path.Combine(output, "native-" + scenario);
                fixedDirectionsCorrect &= CheckSnapshot(instance, folder, nativeOutput, native, true);
                if (scenario == "free" && fixedDirectionsCorrect)
                    CertificateGate.Verify(instance, Path.Combine(nativeOutput, "fixture.snapshot.json"), Path.Combine(nativeOutput, "certificate"), endpoint: true);
            }
            double? bit = incumbent ? track.Variable.X : null;
            Console.WriteLine(JsonSerializer.Serialize(new { diagnostic="endpoint order",scenario,
                track.FirstRequirementId,track.SecondRequirementId,trackVariable=track.Variable.VarName,
                nativeStatus=master.Model.Status,solutions=master.Model.SolCount,bit,
                terminalFirst=incumbent ? ((bit>=.5)==terminalIsFirst) : (bool?)null }));
        }
        return fixedDirectionsCorrect;
    }


    /// <summary>Applies exact fixed macro anchors before branch pruning and solves the resulting selected resource subproblem.</summary>
    /// <param name="instance">Two-train input with a 420-second selected route headway.</param>
    /// <param name="fixture">Pinned snapshot clocks, shared section bits and expected answer.</param>
    /// <returns>True if the unchanged native numerical policy accepts or disproves the fixed assignment as expected.</returns>
    private static bool CheckFixedBounds(TimetablingInstance instance, Fixture fixture)
    {
        using var master = new BasicMilpModelBuilder(instance, neighborRadius: int.MaxValue, screenTemporalPrecedence:false).Build();
        foreach (var visit in fixture.Visits)
        {
            master.ArrivalVars[visit.Id].LB = master.ArrivalVars[visit.Id].UB = visit.Arrival;
            master.DepartureVars[visit.Id].LB = master.DepartureVars[visit.Id].UB = visit.Departure;
        }
        foreach (var pair in fixture.Orders)
            master.SectionPrecedenceVars[pair.Key].LB = master.SectionPrecedenceVars[pair.Key].UB = pair.Value;
        master.Model.Update();
        var watch = Stopwatch.StartNew();
        var extensions = DirectJointMipRunner.AddCompleteMicro(master, () => 30-watch.Elapsed.TotalSeconds);
        var visits = fixture.Visits.ToDictionary(visit=>visit.Id);
        foreach (var choice in extensions.SelectMany(item => item.ChoiceBindings))
        {
            Visit visit=visits[choice.RequirementId];
            bool selected=choice.IsStop==visit.Stop && choice.TrackName==visit.Track &&
                choice.IncomingRouteId==visit.Incoming && choice.OutgoingRouteId==visit.Outgoing;
            choice.Variable.LB = choice.Variable.UB = selected ? 1 : 0;
        }
        ResourceLocalSolver.ConfigureNumerics(master.Model);
        master.Model.Set(GRB.IntParam.OutputFlag,0);
        master.Model.Set(GRB.IntParam.Threads,1);
        master.Model.Set(GRB.DoubleParam.TimeLimit,5);
        master.Optimize();
        bool feasible=master.HasIncumbentSolution;
        bool correct=fixture.Expected ? feasible : !feasible && master.Model.Status==GRB.Status.INFEASIBLE;
        Console.WriteLine(JsonSerializer.Serialize(new {diagnostic="fixed macro anchors before micro pruning",fixture.Name,
            nativeStatus=master.Model.Status,solutions=master.Model.SolCount,correct}));
        return correct;
    }

    /// <summary>Solves with production microscopic constraints already present, then verifies both section bits and the captured native assignment.</summary>
    /// <param name="instance">Two-train and three-station instance.</param>
    /// <param name="fixture">Event times and expected section directions.</param>
    /// <param name="output">Directory receiving the solved candidate and production readback.</param>
    /// <param name="folder">Independent validator input directory.</param>
    /// <returns>True if the native solution has the required overtake and both validators accept it.</returns>
    private static bool SolveOvertake(TimetablingInstance instance, Fixture fixture, string output, string folder)
    {
        using var master=new BasicMilpModelBuilder(instance,neighborRadius:int.MaxValue,screenTemporalPrecedence:false).Build();
        var timer=Stopwatch.StartNew();
        var extensions=DirectJointMipRunner.AddCompleteMicro(master,()=>30-timer.Elapsed.TotalSeconds);
        // Pin the timetable only after model construction; both section and route-order variables remain present.
        foreach(var visit in fixture.Visits)
        {
            master.ArrivalVars[visit.Id].LB=master.ArrivalVars[visit.Id].UB=visit.Arrival;
            master.DepartureVars[visit.Id].LB=master.DepartureVars[visit.Id].UB=visit.Departure;
        }
        master.Model.Set(GRB.IntParam.OutputFlag,0);
        master.Model.Set(GRB.IntParam.Threads,1);
        master.Model.Set(GRB.DoubleParam.TimeLimit,5.0);
        master.Optimize();
        if (!master.HasIncumbentSolution)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { nativeStatus=master.Model.Status,nativeSolutionCount=master.Model.SolCount }));
            return false;
        }
        var candidate = CaptureNativeSnapshot(master, extensions);
        string path=Path.Combine(output,"native.snapshot.json");
        MasterSolutionSnapshotStore.Save(path,instance.Meta.InstanceName,candidate);
        var main=SavedJointSnapshotVerifier.Run(instance,path,Path.Combine(output,"native-readback"),0.05,0);
        var other=Independent(folder,path);
        var selected=candidate.VerifiedMicroAssignments!.Where(item=>item.StationName=="B").OrderBy(item=>item.TrainIndex).ToArray();
        bool correct=selected.Length==2 && selected[0].IsStop && selected[0].TrackName=="2" && !selected[1].IsStop && selected[1].TrackName=="1"
            && fixture.Orders.All(pair=>candidate.SectionPrecedenceByKey[pair.Key]==pair.Value) && main.Passed && other.Length==0;
        Console.WriteLine(JsonSerializer.Serialize(new { nativeStatus=master.Model.Status,nativeSolutions=master.Model.SolCount,
            sectionOrders=candidate.SectionPrecedenceByKey,stationB=selected,primary=main.Passed,independent=other.Length==0,correct}));
        if (correct) CertificateGate.Verify(instance, path, Path.Combine(output, "certificate"), endpoint: false);
        return correct;
    }
    /// <summary>Capture native track order literals and selected station alternatives from one feasible Gurobi incumbent.</summary>
    /// <param name="master">Solved macro model with a readable incumbent.</param>
    /// <param name="extensions">Production microscopic augmentations used in this model.</param>
    /// <returns>Physical track orders and selected alternatives tied to the saved candidate.</returns>
    private static MasterSolutionSnapshot CaptureNativeSnapshot(BasicMilpModel master, IReadOnlyList<StationMicroRepairAugmentation> extensions)
    {
        var orders = extensions.SelectMany(extension => extension.CaptureSelectedTrackOrders()).ToArray();
        var candidate = MasterSolutionSnapshot.Capture(master) with { TrackOrders = orders };
        string fingerprint = SnapshotFingerprint.Calculate(candidate);
        var assignments = extensions.SelectMany(extension => extension.CaptureSelectedAlternatives())
            .Select(choice => new VerifiedMicroAssignmentWitness(choice.StationName, choice.RequirementId, choice.TrainIndex,
                choice.IsStop!.Value, choice.TrackName, choice.IncomingRouteId, choice.OutgoingRouteId, fingerprint,
                candidate.ArrivalSecondsByStopId[choice.RequirementId], candidate.DepartureSecondsByStopId[choice.RequirementId])).ToArray();
        return candidate with { VerifiedMicroAssignments = assignments };
    }

}
