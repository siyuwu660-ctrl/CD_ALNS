using System.Security.Cryptography;
using System.Text.Json;
using GurobiTimetablingResearch.Domain;
using GurobiTimetablingResearch.Optimization;

namespace C1Gates;

/// <summary>Checks that physical station orders and separate section orders survive all certificate persistence paths.</summary>
internal static class CertificateGate
{
    /// <summary>Replay the native station-B witnesses through the production certificate, bundle, pool and checkpoint stores.</summary>
    /// <param name="instance">Normalized endpoint or overtaking fixture.</param>
    /// <param name="snapshotPath">Native snapshot already accepted by both production validators.</param>
    /// <param name="output">Scenario-specific directory for the artifacts written by the stores.</param>
    /// <param name="endpoint">True for the coincident origin-before-terminal case, false for the overtaking case.</param>
    /// <exception cref="InvalidDataException">A certificate, stored decision or replay outcome differs from the fixture.</exception>
    internal static void Verify(TimetablingInstance instance, string snapshotPath, string output, bool endpoint)
    {
        Directory.CreateDirectory(output);
        var source = MasterSolutionSnapshotStore.Load(snapshotPath, instance.Meta.InstanceName,
            instance.Trains.Select(train => train.TrainIndex).ToHashSet());
        var witnesses = source.VerifiedMicroAssignments!.Where(witness => witness.StationName == "B").ToArray();
        string version = MicroWitnessCertificate.CurrentRuleVersion(instance, 0);
        string data = $"{instance.Meta.InstanceName}:{instance.Trains.Count}:{instance.TrainStops.Count}";
        string codeHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(MicroWitnessCertificate).Assembly.Location)));
        var request = new MicroWitnessCertificateBuildRequest(instance, source, witnesses, data, version, 0, 0);
        var built = MicroWitnessCertificateBuilder.Build(request);
        var proof = built.Certificate ?? throw new InvalidDataException(built.Reason);
        var expectedTrack = new TrackOrderWitness("B", "1", "train-2-stop-1", "train-1-stop-2");
        var expectedSections = endpoint ? new Dictionary<string,int>() :
            new Dictionary<string,int> { ["A-B::1::2"] = 0, ["B-C::1::2"] = 1 };
        string[] expectedRules = endpoint ? ["route_headway:13>10:physical_order_recorded"] :
            ["route_headway:10>12:physical_order_recorded", "route_headway:13>11:physical_order_recorded"];
        Require(built.IsSupported && witnesses.Length == 2, "native station witnesses build a zero-business-tolerance certificate");
        string bundlePath = Path.Combine(output, "bundle.json");
        var bundle = MicroPatternReconstructionBundle.Create("C1-native", instance, source, snapshotPath, data, version,
            codeHash, 0.05, 0, ["B"], [proof]);
        MicroPatternReconstructionBundleStore.Save(bundlePath, bundle);
        var bundleProof = MicroPatternReconstructionBundleStore.Load(bundlePath, instance, source).Patterns.Single();
        string fingerprint = SnapshotFingerprint.Calculate(source);
        string poolPath = Path.Combine(output, "pool");
        var pool = new StationPatternPool(poolPath, instance.Meta.InstanceName, fingerprint, version);
        var pattern = StationPattern.Create(proof);
        Require(pool.Add(pattern), "add native pattern");
        pool.Save();
        var restored = StationPatternPool.Load(poolPath, instance.Meta.InstanceName, fingerprint, version).Patterns.Single();
        Require(restored.PatternId == pattern.PatternId, "restored canonical pattern identity");
        foreach (var (store, certificate) in new[] { ("built", proof), ("bundle", bundleProof), ("pool", restored.Certificate) })
        {
            Require(certificate.Evaluate(source) == CertificateValidityOutcome.Valid, $"{store} accepts original witness");
            var headways = certificate.Conditions.Where(condition => condition.Kind == MicroCertificateConditionKind.RouteHeadway).ToArray();
            Require(headways.Select(row => row.SourceRuleId).Order().SequenceEqual(expectedRules.Order()) &&
                headways.All(row => row.MinimumDifferenceSeconds == (endpoint ? 0 : 60)), $"{store} exact directed CSV route rows");
            Require(certificate.SectionOrderGuards?.Count == expectedSections.Count &&
                expectedSections.All(item => certificate.SectionOrderGuards.TryGetValue(item.Key, out var bit) && bit == item.Value),
                $"{store} separate incoming and outgoing section guards");
            foreach (var guard in expectedSections)
            {
                var changed = new Dictionary<string,int>(source.SectionPrecedenceByKey) { [guard.Key] = 1 - guard.Value };
                Require(certificate.Evaluate(source with { SectionPrecedenceByKey = changed }) == CertificateValidityOutcome.OutsideCertifiedDomain,
                    $"{store} flip only {guard.Key}");
                changed.Remove(guard.Key);
                Require(certificate.Evaluate(source with { SectionPrecedenceByKey = changed }) == CertificateValidityOutcome.IncompleteSnapshot,
                    $"{store} missing only {guard.Key}");
            }
            if (endpoint)
            {
                Require(certificate.TrackDecisions().SequenceEqual([expectedTrack]), $"{store} keeps the actual origin-first track order");
                var reversed = expectedTrack with { LeadingStopId = expectedTrack.FollowingStopId, FollowingStopId = expectedTrack.LeadingStopId };
                Require(certificate.Evaluate(source with { TrackOrders = [reversed] }) == CertificateValidityOutcome.OutsideCertifiedDomain,
                    $"{store} reversed track order outside domain");
                Require(certificate.Evaluate(source with { TrackOrders = null }) == CertificateValidityOutcome.IncompleteSnapshot,
                    $"{store} tied endpoints without track order incomplete");
            }
        }
        string legacyRule = "physical-track-section-v3;" + version[(version.IndexOf(';') + 1)..];
        Require(!MicroWitnessCertificateBuilder.Build(request with { RuleVersion = legacyRule }).IsSupported &&
            (proof with { RuleVersion = legacyRule }).Evaluate(source) == CertificateValidityOutcome.OutsideCertifiedDomain, "v3 rule rejected");
        Require(!MicroWitnessCertificateBuilder.Build(request with { CheckerToleranceSeconds = 1 }).IsSupported &&
            (proof with { CheckerToleranceSeconds = 1 }).Evaluate(source) == CertificateValidityOutcome.OutsideCertifiedDomain,
            "one-second business tolerance rejected");
        Require((proof with { SectionOrderGuards = null }).Evaluate(source) == CertificateValidityOutcome.OutsideCertifiedDomain,
            "certificate without its guard collection rejected");
        if (endpoint)
        {
            string path = Path.Combine(output, "checkpoint.json");
            var checkpoint = new CheckerCheckpoint(0, source, [], [], new HashSet<string>(), false, 0, "C1", DateTimeOffset.UtcNow,
                InitialReferenceSnapshot: source, BestJointFeasibleSolution: source with { SolutionRole = TimetableSolutionRole.BestJointFeasibleSolution });
            CheckerCheckpointStore.SaveAtomic(path, instance.Meta.InstanceName, checkpoint);
            var loaded = CheckerCheckpointStore.Load(path, instance, false, 0, 0.05);
            foreach (var state in new[] { loaded.Snapshot, loaded.InitialReferenceSnapshot, loaded.BestJointFeasibleSolution })
                Require(state?.TrackOrders?.SequenceEqual([expectedTrack]) == true && proof.Evaluate(state) == CertificateValidityOutcome.Valid,
                    "checkpoint retained original endpoint direction");
        }

        void Require(bool correct, string check)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { certificateFixture = instance.Meta.InstanceName, check, codeHash, correct }));
            if (!correct) throw new InvalidDataException(check);
        }
    }
}
