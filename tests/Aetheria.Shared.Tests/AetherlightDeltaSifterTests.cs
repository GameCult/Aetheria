using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using Xunit;

public sealed class AetherlightDeltaSifterTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "native", "aetherlight", "Cargo.toml")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate native/aetherlight/Cargo.toml walking up from '{AppContext.BaseDirectory}'.");
    }

    private static (AetherlightSystemBridge Bridge, EntityId Station, EntityId Bay, SubjectId Employer, SubjectId OtherInst, SubjectId Victim, SubjectId Victim2, SubjectId Leaker, SubjectId Bystander, SubjectId Replacement, EdgeId Route)
        CreateBlownCoverWorld()
    {
        var stationKey = new ImportKey("aetheria.installation", "bc-station");
        var employerKey = new ImportKey("aetheria.inst", "bc-employer");
        var otherInstKey = new ImportKey("aetheria.inst", "bc-other");
        var victimKey = new ImportKey("aetheria.npc", "bc-victim");
        var victim2Key = new ImportKey("aetheria.npc", "bc-victim2");
        var leakerKey = new ImportKey("aetheria.npc", "bc-leaker");
        var bystanderKey = new ImportKey("aetheria.npc", "bc-bystander");
        var replacementKey = new ImportKey("aetheria.npc", "bc-replacement");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "BlownCover World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("bc-station")),
                GenesisDeclaration.Place(
                    new DraftHandle("bay"),
                    "Bay",
                    container: Ref<EntityId>.Draft(new DraftHandle("station"))),
                GenesisDeclaration.Route(
                    new DraftHandle("dock_route"),
                    "Dock Route",
                    Ref<EntityId>.Draft(new DraftHandle("station")),
                    Ref<EntityId>.Draft(new DraftHandle("bay")),
                    AccessKind.Public,
                    1),
                GenesisDeclaration.Subject(
                    new DraftHandle("employer"),
                    "Guild Employer",
                    SubjectKind.Institution,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: employerKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("other_inst"),
                    "Other Guild",
                    SubjectKind.Institution,
                    position: Ref<EntityId>.Draft(new DraftHandle("bay")),
                    importKey: otherInstKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("victim"),
                    "Agent Victim",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: victimKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("victim2"),
                    "Agent Victim 2",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: victim2Key),
                GenesisDeclaration.Subject(
                    new DraftHandle("leaker"),
                    "Leaker",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: leakerKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("bystander"),
                    "Bystander",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: bystanderKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("replacement"),
                    "Replacement",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("bay")),
                    importKey: replacementKey),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("employer")),
                    new OfficeName("harbor_master"),
                    new[] { new AuthorityKindName("harbor_control") }),
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("employer")),
                    new OfficeName("auditor"),
                    new[] { new AuthorityKindName("audit_control") }),
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("other_inst")),
                    new OfficeName("liaison"),
                    new[] { new AuthorityKindName("liaison_control") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("employer")),
                    new OfficeName("harbor_master"),
                    Ref<SubjectId>.Draft(new DraftHandle("victim"))),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("employer")),
                    new OfficeName("auditor"),
                    Ref<SubjectId>.Draft(new DraftHandle("victim2"))),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("other_inst")),
                    new OfficeName("liaison"),
                    Ref<SubjectId>.Draft(new DraftHandle("victim"))),
                GenesisOp.Bind(
                    Ref<SubjectId>.Draft(new DraftHandle("victim")),
                    GenesisDependencyTarget.Route(Ref<EdgeId>.Draft(new DraftHandle("dock_route")))),
            });

        AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        DeltaBatch rev0 = bridge.PullDeltas(0, 1);
        var created = Assert.IsType<CommitEffect.WorldCreatedEffect>(rev0.Commits[0].Effect);
        EntityId bay = created.Resolved.Entities.Single(e => e.Container == station).EntityId;
        EdgeId route = Assert.Single(created.Resolved.Routes).EdgeId;

        SubjectId employer = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(employerKey).Found).Id;
        SubjectId otherInst = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(otherInstKey).Found).Id;
        SubjectId victim = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(victimKey).Found).Id;
        SubjectId victim2 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(victim2Key).Found).Id;
        SubjectId leaker = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(leakerKey).Found).Id;
        SubjectId bystander = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(bystanderKey).Found).Id;
        SubjectId replacement = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(replacementKey).Found).Id;

        return (bridge, station, bay, employer, otherInst, victim, victim2, leaker, bystander, replacement, route);
    }

    [Fact]
    public void BlownCoverCareerRuin_NpcVsNpc_And_PlayerVsNpc_AreSymmetric()
    {
        // Lane A: NPC-vs-NPC (CommunicateFact) + Release(Route) -> Edge LostTarget, InstallIncumbent killer & dedup.
        var wA = CreateBlownCoverWorld();
        using (wA.Bridge)
        {
            ulong rev = 0;
            var repKey = new ImportKey("aetheria.reputation", $"{wA.Victim.Value:D}/dis/blown-npc");
            wA.Bridge.Submit(
                rev++,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Compromised Cover",
                        new Statement("Agent slipped clearance code."),
                        FactBatchStanding.Claimed(wA.Victim),
                        Confidence.Believed,
                        key: FactKey.Reputation(wA.Victim, ReputationAspect.Discretion, "blown-npc"),
                        deliverTo: new[] { wA.Leaker, wA.Bystander, wA.Victim }),
                }));
            EntityId factId = Assert.IsType<ImportKeyTarget.FactTarget>(wA.Bridge.LookupImportKey(repKey).Found).Id;

            var repKey2 = new ImportKey("aetheria.reputation", $"{wA.Victim2.Value:D}/dis/blown-npc2");
            wA.Bridge.Submit(
                rev++,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Second Leak",
                        new Statement("Auditor slipped ledger."),
                        FactBatchStanding.Claimed(wA.Victim2),
                        Confidence.Believed,
                        key: FactKey.Reputation(wA.Victim2, ReputationAspect.Discretion, "blown-npc2"),
                        deliverTo: new[] { wA.Leaker }),
                }));
            EntityId fact2Id = Assert.IsType<ImportKeyTarget.FactTarget>(wA.Bridge.LookupImportKey(repKey2).Found).Id;

            // Communicate both facts from leaker to employer (colocated at station).
            wA.Bridge.Submit(rev++, NarrativeCommand.CommunicateFact(wA.Leaker, factId, Audience.Colocated));
            wA.Bridge.Submit(rev++, NarrativeCommand.CommunicateFact(wA.Leaker, fact2Id, Audience.Colocated));

            var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifter.Drain(wA.Bridge);
            Assert.Equal(2, sifter.Diagnostics.LivePartials);

            // InstallIncumbent on otherInst/liaison does NOT kill (employer, harbor_master) partial!
            wA.Bridge.Submit(rev++, NarrativeCommand.InstallIncumbent(wA.OtherInst, new OfficeName("liaison"), wA.Replacement));
            // InstallIncumbent on (employer, auditor) DOES kill victim2's (employer, auditor) partial!
            wA.Bridge.Submit(rev++, NarrativeCommand.InstallIncumbent(wA.Employer, new OfficeName("auditor"), wA.Replacement));
            sifter.Drain(wA.Bridge);
            Assert.Equal(1, sifter.Diagnostics.LivePartials);

            // Optional Stages 2-4: Release route dependency -> +1 Spec, +250 Bonus, Edge LostTarget.
            wA.Bridge.Submit(rev++, NarrativeCommand.ReleaseDependency(wA.Victim, DependencyTarget.Route(wA.Route)));
            // Stage 3: VacateOffice(employer, harbor_master) -> evicts victim.
            wA.Bridge.Submit(rev++, NarrativeCommand.VacateOffice(wA.Employer, new OfficeName("harbor_master")));
            // Stage 4: AdvancePressure(victim, SubjectSource(leaker)).
            wA.Bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(wA.Leaker), wA.Victim, 2));
            // Repeated AdvancePressureOp MUST NOT re-emit!
            wA.Bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(wA.Leaker), wA.Victim, 1));

            sifter.Drain(wA.Bridge);
            Assert.Equal(1u, sifter.PatternCounts[StarterPatternIds.BlownCoverCareerRuin]);
            DetectedArc arcA = Assert.Single(
                sifter.GetRankedThreads(),
                a => a.PatternId == StarterPatternIds.BlownCoverCareerRuin);
            Assert.Equal(5, arcA.Specificity);
            Assert.Equal(2450u, arcA.SalienceStu); // 1200/1 + 500/1 + 500 + 250

            // Typed LostTarget getters & TryGet* variant mismatch checks.
            Assert.False(arcA.Bindings.TryGetEntity(SiftRole.LostTarget, out _));
            Assert.False(arcA.Bindings.TryGetSubject(SiftRole.LostTarget, out _));
            Assert.True(arcA.Bindings.TryGetEdge(SiftRole.LostTarget, out EdgeId lostEdge));
            Assert.Equal(wA.Route, lostEdge);
            Assert.Throws<InvalidOperationException>(() => arcA.Bindings.GetEntity(SiftRole.LostTarget));
            Assert.Throws<InvalidOperationException>(() => arcA.Bindings.GetSubject(SiftRole.Target));

            // Epistemic gate: bystander who KNOWS `factId` is still DENIED; victim & employer are ALLOWED.
            Assert.False(arcA.IsObservableBy(wA.Bridge.Observer, wA.Bystander, Confidence.Doubted));
            Assert.True(arcA.IsObservableBy(wA.Bridge.Observer, wA.Victim, Confidence.Believed));
            Assert.True(arcA.IsObservableBy(wA.Bridge.Observer, wA.Employer, Confidence.Believed));
            Assert.DoesNotContain(
                sifter.GetObservableThreads(wA.Bridge.Observer, wA.Bystander, Confidence.Doubted),
                a => a.PatternId == StarterPatternIds.BlownCoverCareerRuin);
            Assert.Contains(
                sifter.GetObservableThreads(wA.Bridge.Observer, wA.Victim, Confidence.Believed),
                a => a.ThreadId == arcA.ThreadId);
            Assert.Contains(
                sifter.GetObservableThreads(wA.Bridge.Observer, wA.Employer, Confidence.Believed),
                a => a.ThreadId == arcA.ThreadId);

            // Once SubjectSource(leaker) pressure is resolved and victim lacks Told(leaker)/Claimed(leaker) provenance,
            // victim no longer observes BlownCover (closing SiftRole.Leaker leak), while employer still observes it.
            wA.Bridge.Submit(rev++, NarrativeCommand.ResolvePressure(PressureSource.Subject(wA.Leaker), wA.Victim));
            Assert.False(arcA.IsObservableBy(wA.Bridge.Observer, wA.Victim, Confidence.Doubted));
            Assert.True(arcA.IsObservableBy(wA.Bridge.Observer, wA.Employer, Confidence.Believed));
        }

        // Lane B: Player-vs-NPC (AcquireKnowledge on Claimed(leaker) + ReputationKey(victim) fact).
        var wB = CreateBlownCoverWorld();
        using (wB.Bridge)
        {
            ulong rev = 0;
            var repKey = new ImportKey("aetheria.reputation", $"{wB.Victim.Value:D}/dis/blown-pvp");
            wB.Bridge.Submit(
                rev++,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Dossier",
                        new Statement("Leaked dossier."),
                        FactBatchStanding.Claimed(wB.Leaker),
                        Confidence.Believed,
                        key: FactKey.Reputation(wB.Victim, ReputationAspect.Discretion, "blown-pvp"),
                        deliverTo: new[] { wB.Employer, wB.Bystander, wB.Victim }),
                }));

            wB.Bridge.Submit(rev++, NarrativeCommand.ReleaseDependency(wB.Victim, DependencyTarget.Route(wB.Route)));
            wB.Bridge.Submit(rev++, NarrativeCommand.VacateOffice(wB.Employer, new OfficeName("harbor_master")));
            wB.Bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(wB.Leaker), wB.Victim, 2));

            var sifterB = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifterB.Drain(wB.Bridge);

            DetectedArc arcB = Assert.Single(
                sifterB.GetRankedThreads(),
                a => a.PatternId == StarterPatternIds.BlownCoverCareerRuin);
            Assert.Equal(5, arcB.Specificity);
            Assert.Equal(2450u, arcB.SalienceStu);
            Assert.False(arcB.IsObservableBy(wB.Bridge.Observer, wB.Bystander, Confidence.Doubted));
            Assert.True(arcB.IsObservableBy(wB.Bridge.Observer, wB.Victim, Confidence.Believed));
            Assert.True(arcB.IsObservableBy(wB.Bridge.Observer, wB.Employer, Confidence.Believed));
        }
    }

    [Fact]
    public void FavorCalledOrEvaporating_PastDue_And_ExternalDistress_GateEpistemicCorrectly()
    {
        var stationKey = new ImportKey("aetheria.installation", "fav-station");
        var instKey = new ImportKey("aetheria.inst", "fav-inst");
        var debtorKey = new ImportKey("aetheria.npc", "fav-debtor");
        var creditorKey = new ImportKey("aetheria.npc", "fav-creditor");
        var bystanderKey = new ImportKey("aetheria.npc", "fav-bystander");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Favor World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("fav-station")),
                GenesisDeclaration.Subject(new DraftHandle("inst"), "Guild", SubjectKind.Institution, importKey: instKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("debtor"),
                    "Debtor",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: debtorKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("creditor"),
                    "Creditor",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: creditorKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("bystander"),
                    "Bystander",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: bystanderKey),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("quartermaster"),
                    new[] { new AuthorityKindName("quartermaster_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("quartermaster"),
                    Ref<SubjectId>.Draft(new DraftHandle("debtor"))),
            });

        // Case 1: Past-due obligation observable by creditor (false for bystander).
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _))
        {
            SubjectId debtor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(debtorKey).Found).Id;
            SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;
            SubjectId bystander = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(bystanderKey).Found).Id;

            bridge.Submit(
                0,
                NarrativeCommand.CreateCommitment(
                    debtor,
                    creditor,
                    CommitmentKind.Obligation,
                    new FictionalMinutes(10),
                    null,
                    Array.Empty<BoundPrecondition>(),
                    new Statement("Deliver fuel.")));
            bridge.Submit(1, NarrativeCommand.AdvanceTime(15));

            var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifter.Drain(bridge);

            DetectedArc arc = Assert.Single(sifter.GetRankedThreads());
            Assert.Equal(StarterPatternIds.FavorCalledOrEvaporating, arc.PatternId);
            Assert.True(arc.IsObservableBy(bridge.Observer, creditor));
            Assert.False(arc.IsObservableBy(bridge.Observer, bystander));

            // DischargeCommitment deletes commitment pressures & clears commitment.
            ObserverSnapshot debtorSnap = bridge.Observer.GetKnowledge(debtor);
            CommitmentKey key = Assert.Single(debtorSnap.CommitmentsOwedBySelf).Key;
            Assert.True(sifter.Projection.PressureTotals.ContainsKey((debtor, PressureSourceKey.Commitment(debtor, key))));

            bridge.Submit(2, NarrativeCommand.DischargeCommitment(debtor, key));
            sifter.Drain(bridge);
            Assert.False(sifter.Projection.PressureTotals.ContainsKey((debtor, PressureSourceKey.Commitment(debtor, key))));
            Assert.False(sifter.Projection.Commitments.ContainsKey((debtor, key)));
        }

        // Case 2: External VacateOffice WITHOUT corroborating fact -> observable ONLY by debtor.
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _))
        {
            SubjectId inst = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(instKey).Found).Id;
            SubjectId debtor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(debtorKey).Found).Id;
            SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;
            SubjectId bystander = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(bystanderKey).Found).Id;

            bridge.Submit(
                0,
                NarrativeCommand.CreateCommitment(
                    debtor,
                    creditor,
                    CommitmentKind.Obligation,
                    new FictionalMinutes(500),
                    null,
                    Array.Empty<BoundPrecondition>(),
                    new Statement("Return favor.")));
            bridge.Submit(1, NarrativeCommand.VacateOffice(inst, new OfficeName("quartermaster")));

            var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifter.Drain(bridge);

            DetectedArc arc = Assert.Single(sifter.GetRankedThreads());
            Assert.True(arc.IsObservableBy(bridge.Observer, debtor));
            Assert.False(arc.IsObservableBy(bridge.Observer, creditor));
            Assert.False(arc.IsObservableBy(bridge.Observer, bystander));
        }

        // Case 3: External VacateOffice WITH corroborating fact in [stage1Rev, stage2Rev] flips creditor false -> true.
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _))
        {
            SubjectId inst = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(instKey).Found).Id;
            SubjectId debtor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(debtorKey).Found).Id;
            SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;
            SubjectId bystander = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(bystanderKey).Found).Id;

            bridge.Submit(
                0,
                NarrativeCommand.CreateCommitment(
                    debtor,
                    creditor,
                    CommitmentKind.Obligation,
                    new FictionalMinutes(500),
                    null,
                    Array.Empty<BoundPrecondition>(),
                    new Statement("Repay loan.")));

            var recKey = new ImportKey("aetheria.record", "debtor-audit-1");
            bridge.Submit(
                1,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Audit",
                        new Statement("Quartermaster under investigation."),
                        FactBatchStanding.Claimed(debtor),
                        Confidence.Believed,
                        key: FactKey.EconomyRecord("debtor-audit-1"),
                        deliverTo: new[] { debtor }),
                }));
            EntityId corrobFact = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(recKey).Found).Id;

            bridge.Submit(2, NarrativeCommand.VacateOffice(inst, new OfficeName("quartermaster")));

            var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifter.Drain(bridge);

            DetectedArc arc = Assert.Single(sifter.GetRankedThreads());
            Assert.Equal(3, arc.Specificity);
            Assert.Equal(corrobFact, arc.Bindings.GetEntity(SiftRole.Fact));
            Assert.False(arc.IsObservableBy(bridge.Observer, creditor));
            Assert.False(arc.IsObservableBy(bridge.Observer, bystander));

            // Communicate corroborating fact to creditor -> creditor flips false -> true; bystander remains false!
            bridge.Submit(3, NarrativeCommand.CommunicateFact(debtor, corrobFact, Audience.Colocated));
            sifter.Drain(bridge);
            Assert.True(arc.IsObservableBy(bridge.Observer, creditor));
            Assert.False(arc.IsObservableBy(bridge.Observer, bystander));
        }

        // Case 4: DischargeCommitment before distress kills live partial.
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _))
        {
            SubjectId debtor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(debtorKey).Found).Id;
            SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;

            bridge.Submit(
                0,
                NarrativeCommand.CreateCommitment(
                    debtor,
                    creditor,
                    CommitmentKind.Obligation,
                    new FictionalMinutes(500),
                    null,
                    Array.Empty<BoundPrecondition>(),
                    new Statement("Temp loan.")));

            var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifter.Drain(bridge);
            Assert.Equal(1, sifter.Diagnostics.LivePartials);

            CommitmentKey key = Assert.Single(bridge.Observer.GetKnowledge(debtor).CommitmentsOwedBySelf).Key;
            bridge.Submit(1, NarrativeCommand.DischargeCommitment(debtor, key));
            sifter.Drain(bridge);
            Assert.Equal(0, sifter.Diagnostics.LivePartials);
            Assert.Empty(sifter.GetRankedThreads());
        }
    }

    [Fact]
    public void DangerousKnowledgeLeverage_StrictlyGatesOnObserverKnowledge()
    {
        var stationKey = new ImportKey("aetheria.installation", "lev-station");
        var inst1Key = new ImportKey("aetheria.inst", "lev-inst1");
        var inst2Key = new ImportKey("aetheria.inst", "lev-inst2");
        var implicatedKey = new ImportKey("aetheria.npc", "lev-implicated");
        var nonOfficeKey = new ImportKey("aetheria.npc", "lev-nonoffice");
        var holderKey = new ImportKey("aetheria.npc", "lev-holder");
        var bystanderKey = new ImportKey("aetheria.npc", "lev-bystander");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Leverage World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("lev-station")),
                GenesisDeclaration.Subject(new DraftHandle("inst1"), "Guild 1", SubjectKind.Institution, importKey: inst1Key),
                GenesisDeclaration.Subject(new DraftHandle("inst2"), "Guild 2", SubjectKind.Institution, importKey: inst2Key),
                GenesisDeclaration.Subject(
                    new DraftHandle("implicated"),
                    "Implicated",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: implicatedKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("nonoffice"),
                    "NonOffice",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: nonOfficeKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("holder"),
                    "Holder",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: holderKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("bystander"),
                    "Bystander",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: bystanderKey),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst1")),
                    new OfficeName("chair"),
                    new[] { new AuthorityKindName("chair_auth") }),
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst2")),
                    new OfficeName("warden"),
                    new[] { new AuthorityKindName("warden_auth") }),
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst1")),
                    new OfficeName("clerk"),
                    new[] { new AuthorityKindName("clerk_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst1")),
                    new OfficeName("chair"),
                    Ref<SubjectId>.Draft(new DraftHandle("implicated"))),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst2")),
                    new OfficeName("warden"),
                    Ref<SubjectId>.Draft(new DraftHandle("implicated"))),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        SubjectId inst1 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(inst1Key).Found).Id;
        SubjectId implicated = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(implicatedKey).Found).Id;
        SubjectId nonOffice = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(nonOfficeKey).Found).Id;
        SubjectId holder = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(holderKey).Found).Id;
        SubjectId bystander = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(bystanderKey).Found).Id;

        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());

        // 1. Multi-institution: implicated loses 1 of 2 offices, still holds inst2/warden -> leverage stays live!
        ulong rev = 0;
        bridge.Submit(rev++, NarrativeCommand.VacateOffice(inst1, new OfficeName("chair")));

        var secretKey = new ImportKey("aetheria.record", "lev-secret");
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Secret",
                    new Statement("Bribe ledger."),
                    FactBatchStanding.Claimed(implicated),
                    Confidence.Believed,
                    key: FactKey.EconomyRecord("lev-secret"),
                    deliverTo: new[] { implicated, bystander, holder }),
            }));
        EntityId secretFact = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(secretKey).Found).Id;

        // 2. Non-officeholder fact learned by holder -> creates pending partial; Forget before install kills it!
        var nonOfficeSecretKey = new ImportKey("aetheria.record", "lev-nonoffice-secret");
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "NonOffice Secret",
                    new Statement("Old incident."),
                    FactBatchStanding.Claimed(nonOffice),
                    Confidence.Believed,
                    key: FactKey.EconomyRecord("lev-nonoffice-secret"),
                    deliverTo: new[] { holder }),
            }));
        EntityId nonOfficeFact = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(nonOfficeSecretKey).Found).Id;

        sifter.Drain(bridge);
        Assert.Equal(1, sifter.Diagnostics.LivePartials);

        bridge.Submit(rev++, NarrativeCommand.ForgetKnowledge(holder, nonOfficeFact));
        bridge.Submit(rev++, NarrativeCommand.InstallIncumbent(inst1, new OfficeName("clerk"), nonOffice));
        sifter.Drain(bridge);

        Assert.Equal(0, sifter.Diagnostics.LivePartials);
        DetectedArc arc = Assert.Single(
            sifter.GetRankedThreads(),
            a => a.Bindings.GetSubject(SiftRole.Holder) == holder);
        Assert.Equal(StarterPatternIds.DangerousKnowledgeLeverage, arc.PatternId);
        Assert.Equal(implicated, arc.Bindings.GetSubject(SiftRole.Implicated));
        Assert.Equal(holder, arc.Bindings.GetSubject(SiftRole.Holder));
        Assert.Equal(secretFact, arc.Bindings.GetEntity(SiftRole.Fact));

        // 3. Strictly gates: FALSE for BOTH bystander AND implicated even when both know `secretFact`; TRUE only for holder!
        Assert.False(arc.IsObservableBy(bridge.Observer, bystander, Confidence.Doubted));
        Assert.False(arc.IsObservableBy(bridge.Observer, implicated, Confidence.Doubted));
        Assert.True(arc.IsObservableBy(bridge.Observer, holder, Confidence.Believed));

        // 4. ForgetKnowledge by holder flips observable true -> false.
        bridge.Submit(rev++, NarrativeCommand.ForgetKnowledge(holder, secretFact));
        Assert.False(arc.IsObservableBy(bridge.Observer, holder, Confidence.Doubted));
    }

    [Fact]
    public void PredatorySqueezeEscalation_MatchesSustainedPressureAndInstallationShift()
    {
        var stationKey = new ImportKey("aetheria.installation", "sq-station");
        var targetKey = new ImportKey("aetheria.npc", "sq-target");
        var aggressorKey = new ImportKey("aetheria.npc", "sq-aggressor");
        var bystanderKey = new ImportKey("aetheria.npc", "sq-bystander");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Squeeze World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("sq-station")),
                GenesisDeclaration.Place(
                    new DraftHandle("dock"),
                    "Dock",
                    container: Ref<EntityId>.Draft(new DraftHandle("station"))),
                GenesisDeclaration.Place(new DraftHandle("depot"), "Depot"),
                GenesisDeclaration.Route(
                    new DraftHandle("dep_route"),
                    "Supply Route",
                    Ref<EntityId>.Draft(new DraftHandle("dock")),
                    Ref<EntityId>.Draft(new DraftHandle("depot")),
                    AccessKind.Public,
                    1),
                GenesisDeclaration.Subject(
                    new DraftHandle("target"),
                    "Target",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("dock")),
                    importKey: targetKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("aggressor"),
                    "Aggressor",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: aggressorKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("bystander"),
                    "Bystander",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("dock")),
                    importKey: bystanderKey),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        SubjectId target = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(targetKey).Found).Id;
        SubjectId aggressor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(aggressorKey).Found).Id;
        SubjectId bystander = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(bystanderKey).Found).Id;

        DeltaBatch rev0 = bridge.PullDeltas(0, 1);
        EdgeId depRoute = Assert.Single(Assert.IsType<CommitEffect.WorldCreatedEffect>(rev0.Commits[0].Effect).Resolved.Routes).EdgeId;

        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        ulong rev = 0;

        // Explicitly linked aetheria.record for target, witnessed by bystander at the busy installation.
        var recKey = new ImportKey("aetheria.record", "sq-ledger");
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Debt Ledger",
                    new Statement("Docking fees overdue."),
                    FactBatchStanding.Claimed(target),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord("sq-ledger"),
                    witnessAt: station),
            }));
        EntityId recFact = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(recKey).Found).Id;

        // 1. TimeAdvancedEffect.Pressed replaces magnitude (never adds): 2 ticks of +1 past-due obligation -> 2 (not 1+2=3).
        bridge.Submit(
            rev++,
            NarrativeCommand.CreateCommitment(
                bystander,
                aggressor,
                CommitmentKind.Obligation,
                new FictionalMinutes(5),
                null,
                Array.Empty<BoundPrecondition>(),
                new Statement("Bystander routine obligation.")));
        bridge.Submit(rev++, NarrativeCommand.AdvanceTime(6));
        bridge.Submit(rev++, NarrativeCommand.AdvanceTime(6));
        sifter.Drain(bridge);
        CommitmentKey bystKey = Assert.Single(bridge.Observer.GetKnowledge(bystander).CommitmentsOwedBySelf).Key;
        Assert.Equal(2u, sifter.Projection.PressureTotals[(bystander, PressureSourceKey.Commitment(bystander, bystKey))]);

        // 2. ReleaseOp zeroes dependency pressure.
        bridge.Submit(rev++, NarrativeCommand.BindDependency(target, DependencyTarget.Route(depRoute)));
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Dependency(DependencyTarget.Route(depRoute)), target, 2));
        sifter.Drain(bridge);
        int partialsWithSqueeze = sifter.Diagnostics.LivePartials;
        Assert.Equal(3, partialsWithSqueeze); // 2 Leverage pending partials (aggressor/bystander) + 1 Squeeze partial
        bridge.Submit(rev++, NarrativeCommand.ReleaseDependency(target, DependencyTarget.Route(depRoute)));
        sifter.Drain(bridge);
        Assert.Equal(0UL, sifter.Projection.GetTotalPressure(target));
        Assert.Equal(partialsWithSqueeze - 1, sifter.Diagnostics.LivePartials);

        // 3. ResolvePressure keeps partial alive while remaining total pressure >= threshold, and removes it once total drops below threshold.
        // Use bystander as second SubjectSource pressure source alongside aggressor.
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(aggressor), target, 2));
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(bystander), target, 2));
        sifter.Drain(bridge);
        Assert.Equal(partialsWithSqueeze, sifter.Diagnostics.LivePartials);
        bridge.Submit(rev++, NarrativeCommand.ResolvePressure(PressureSource.Subject(aggressor), target));
        sifter.Drain(bridge);
        Assert.Equal(partialsWithSqueeze, sifter.Diagnostics.LivePartials);
        Assert.Equal(2UL, sifter.Projection.GetTotalPressure(target)); // bystander pressure still >= threshold!
        bridge.Submit(rev++, NarrativeCommand.ResolvePressure(PressureSource.Subject(bystander), target));
        sifter.Drain(bridge);
        Assert.Equal(partialsWithSqueeze - 1, sifter.Diagnostics.LivePartials);
        Assert.Equal(0UL, sifter.Projection.GetTotalPressure(target));
        // Subsequent Stage 3 shift MUST NOT bypass the removed partial!
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(depRoute, open: false));
        sifter.Drain(bridge);
        Assert.DoesNotContain(sifter.GetRankedThreads(), t => t.PatternId == StarterPatternIds.PredatorySqueezeEscalation);

        // Re-open route, re-arm via AdvancePressure, then close route -> emits Squeeze with Stage 2 SupportingRevisions preserved.
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(depRoute, open: true));
        ulong armCommitRevision = rev + 1;
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(aggressor), target, 2));
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(depRoute, open: false));
        sifter.Drain(bridge);

        DetectedArc squeeze = Assert.Single(sifter.GetRankedThreads(), t => t.PatternId == StarterPatternIds.PredatorySqueezeEscalation);
        Assert.Contains(armCommitRevision, squeeze.SupportingRevisions);
        Assert.Equal(target, squeeze.Bindings.GetSubject(SiftRole.Target));
        Assert.Equal(station, squeeze.Bindings.GetEntity(SiftRole.Installation));
        Assert.Equal(aggressor, squeeze.Bindings.GetSubject(SiftRole.Aggressor));
        Assert.Equal(recFact, squeeze.Bindings.GetEntity(SiftRole.Fact));

        // Bystander at busy installation holding recFact gets FALSE; target and aggressor get TRUE!
        Assert.False(squeeze.IsObservableBy(bridge.Observer, bystander, Confidence.Doubted));
        Assert.True(squeeze.IsObservableBy(bridge.Observer, target, Confidence.Believed));
        Assert.True(squeeze.IsObservableBy(bridge.Observer, aggressor, Confidence.Believed));
    }

    [Fact]
    public void DiscretionOrCapabilityStreak_TracksTypedReputationWithoutProseScraping()
    {
        // ParsedFactKey boundary tests: uppercase GUID rejected; '/' in event_ref + 159-byte UTF-8 accepted; 160-byte rejected.
        var sampleSubj = new SubjectId(new Guid("00112233-4455-6677-8899-aabbccddeeff"));
        string upperGuid = sampleSubj.Value.ToString("D").ToUpperInvariant();
        Assert.False(ParsedFactKey.TryParse(new ImportKey("aetheria.reputation", $"{upperGuid}/dis/ev-1"), out _));
        Assert.True(ParsedFactKey.TryParse(new ImportKey("aetheria.reputation", $"{sampleSubj.Value:D}/dis/sector/7/ev-1"), out ParsedFactKey slashParsed));
        var slashRep = Assert.IsType<ParsedFactKey.ReputationKey>(slashParsed);
        Assert.Equal("sector/7/ev-1", slashRep.EventRef);

        string ok159 = new string('a', 159);
        string bad160 = new string('a', 160);
        Assert.True(ParsedFactKey.TryParse(new ImportKey("aetheria.reputation", $"{sampleSubj.Value:D}/cap/{ok159}"), out _));
        Assert.False(ParsedFactKey.TryParse(new ImportKey("aetheria.reputation", $"{sampleSubj.Value:D}/cap/{bad160}"), out _));

        // Multi-byte UTF-8 boundary: 53 x 3-byte chars = 159 bytes (accepted), 53 x 3-byte + 'a' = 160 bytes (rejected).
        string utf8Ok159 = new string('\u2605', 53);
        string utf8Bad160 = utf8Ok159 + "a";
        Assert.Equal(159, Encoding.UTF8.GetByteCount(utf8Ok159));
        Assert.Equal(160, Encoding.UTF8.GetByteCount(utf8Bad160));
        Assert.True(ParsedFactKey.TryParse(new ImportKey("aetheria.reputation", $"{sampleSubj.Value:D}/dis/{utf8Ok159}"), out _));
        Assert.False(ParsedFactKey.TryParse(new ImportKey("aetheria.reputation", $"{sampleSubj.Value:D}/dis/{utf8Bad160}"), out _));

        var stationKey = new ImportKey("aetheria.installation", "rep-station");
        var pilotKey = new ImportKey("aetheria.pilot", "rep-pilot");
        var otherKey = new ImportKey("aetheria.npc", "rep-other");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Rep World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("rep-station")),
                GenesisDeclaration.Subject(
                    new DraftHandle("pilot"),
                    "Pilot",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: pilotKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("other"),
                    "Other",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: otherKey),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        SubjectId pilot = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(pilotKey).Found).Id;
        SubjectId other = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(otherKey).Found).Id;

        // MaxCompletedThreads = 1 so we can prove evicted completed streak does NOT re-emit on 4th fact.
        var sifter = new AetherlightDeltaSifter(
            StarterPatterns.CreateAll(),
            new SifterOptions(maxCompletedThreads: 1));

        ulong rev = 0;
        // 1st distinct event_ref + misleading "LOUD EXPLOSION" prose.
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "LOUD EXPLOSION",
                    new Statement("LOUD EXPLOSION ALARM SIREN PROSE TRAP"),
                    FactBatchStanding.Ruled,
                    Confidence.Certain,
                    key: FactKey.Reputation(pilot, ReputationAspect.Discretion, "dock/op-1"),
                    witnessAt: station),
            }));

        // Duplicate event_ref fed directly via CommitDelta is ignored by SiftProjection (does not double-count).
        var dupFactId1 = new EntityId(new Guid("10000000-0000-0000-0000-000000000001"));
        var dupFactId2 = new EntityId(new Guid("10000000-0000-0000-0000-000000000002"));
        var repImport = new ImportKey("aetheria.reputation", $"{pilot.Value:D}/dis/dup-ev");
        var dupWorld = new WorldId(new Guid("20000000-0000-0000-0000-000000000001"));
        var dupPatch = new ResolvedPatch(
            null,
            null,
            null,
            null,
            new[]
            {
                new ResolvedFact(dupFactId1, "F1", repImport, new Statement("One"), FactStandingView.Ruled),
                new ResolvedFact(dupFactId2, "F2", repImport, new Statement("Two"), FactStandingView.Ruled),
            },
            null,
            null);
        var dupSifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        dupSifter.Fold(EmptyPatchDelta(dupWorld, 0));
        dupSifter.Fold(new CommitDelta(1, dupWorld, "s", "c", new CommitEffect.PatchAdmittedEffect(dupPatch)));
        Assert.Single(dupSifter.Projection.GetReputationEvents(pilot, ReputationAspect.Discretion));

        // 2nd distinct event_ref -> still 2-of-3 == false.
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Silent 2",
                    new Statement("LOUD EXPLOSION"),
                    FactBatchStanding.Ruled,
                    Confidence.Certain,
                    key: FactKey.Reputation(pilot, ReputationAspect.Discretion, "dock/op-2"),
                    witnessAt: station),
            }));
        sifter.Drain(bridge);
        Assert.Empty(sifter.GetRankedThreads());

        // 3rd distinct event_ref -> 3-of-3 == true!
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Silent 3",
                    new Statement("LOUD EXPLOSION"),
                    FactBatchStanding.Ruled,
                    Confidence.Certain,
                    key: FactKey.Reputation(pilot, ReputationAspect.Discretion, "dock/op-3"),
                    witnessAt: station),
            }));
        sifter.Drain(bridge);

        DetectedArc streak = Assert.Single(sifter.GetRankedThreads());
        Assert.Equal(StarterPatternIds.DiscretionOrCapabilityStreak, streak.PatternId);
        Assert.Equal(pilot, streak.Bindings.GetSubject(SiftRole.Subject));
        Assert.Equal(ReputationAspect.Discretion, streak.Bindings.GetAspect(SiftRole.Aspect));
        Assert.True(streak.IsObservableBy(bridge.Observer, pilot));

        // Evict the completed streak by emitting a Capability streak for `other`.
        for (int i = 1; i <= 3; i++)
        {
            bridge.Submit(
                rev++,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        $"Other Cap {i}",
                        new Statement("Clean job."),
                        FactBatchStanding.Ruled,
                        Confidence.Certain,
                        key: FactKey.Reputation(other, ReputationAspect.Capability, $"cap-ev-{i}"),
                        witnessAt: station),
                }));
        }
        sifter.Drain(bridge);
        Assert.Equal(2L, sifter.Diagnostics.CompletedTotal);
        Assert.Equal(1L, sifter.Diagnostics.EvictedThreads);
        Assert.Equal(other, Assert.Single(sifter.GetRankedThreads()).Bindings.GetSubject(SiftRole.Subject));

        // 4th reputation fact for `pilot` Discretion MUST NOT re-emit even though the 1st streak was evicted!
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Silent 4",
                    new Statement("Fourth event."),
                    FactBatchStanding.Ruled,
                    Confidence.Certain,
                    key: FactKey.Reputation(pilot, ReputationAspect.Discretion, "dock/op-4"),
                    witnessAt: station),
            }));
        sifter.Drain(bridge);
        Assert.Equal(2L, sifter.Diagnostics.CompletedTotal);
        Assert.Equal(other, Assert.Single(sifter.GetRankedThreads()).Bindings.GetSubject(SiftRole.Subject));

        // ReputationStreakThreshold > 3: waits for 4 facts, caps Specificity & ObservableRequirements to 3 bound roles.
        var sifterThresh4 = new AetherlightDeltaSifter(
            StarterPatterns.CreateAll(),
            new SifterOptions(reputationStreakThreshold: 4));
        sifterThresh4.Drain(bridge);
        DetectedArc streak4 = Assert.Single(
            sifterThresh4.GetRankedThreads(),
            a => a.Bindings.GetSubject(SiftRole.Subject) == pilot);
        Assert.Equal(3, streak4.Specificity);
        Assert.Equal(3, streak4.ObservableRequirements.Count);
        Assert.True(streak4.Bindings.TryGetEntity(SiftRole.EvidenceFact1, out _));
        Assert.True(streak4.Bindings.TryGetEntity(SiftRole.EvidenceFact2, out _));
        Assert.True(streak4.Bindings.TryGetEntity(SiftRole.EvidenceFact3, out _));
    }

    [Fact]
    public void IncrementalSifting_EqualsFullRebuildFromRevision0_AcrossBatchSizes()
    {
        var stationKey = new ImportKey("aetheria.installation", "inc-station");
        var instKey = new ImportKey("aetheria.inst", "inc-inst");
        var victimKey = new ImportKey("aetheria.npc", "inc-victim");
        var leakerKey = new ImportKey("aetheria.npc", "inc-leaker");
        var creditorKey = new ImportKey("aetheria.npc", "inc-creditor");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Incremental Parity World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("inc-station")),
                GenesisDeclaration.Subject(
                    new DraftHandle("inst"),
                    "Guild",
                    SubjectKind.Institution,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: instKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("victim"),
                    "Victim",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: victimKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("leaker"),
                    "Leaker",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: leakerKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("creditor"),
                    "Creditor",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: creditorKey),
                // Seed rev-0 facts: EconomyRecord Claimed(victim).
                GenesisDeclaration.Fact(
                    new DraftHandle("rec0"),
                    "Rec0",
                    new Statement("Rev 0 record."),
                    GenesisFactStanding.Claimed(Ref<SubjectId>.Draft(new DraftHandle("victim"))),
                    FactKey.EconomyRecord("rev0-rec")),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("warden"),
                    new[] { new AuthorityKindName("warden_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("warden"),
                    Ref<SubjectId>.Draft(new DraftHandle("victim"))),
                GenesisOp.CreateCommitment(
                    Ref<SubjectId>.Draft(new DraftHandle("victim")),
                    Ref<SubjectId>.Draft(new DraftHandle("creditor")),
                    CommitmentKind.Obligation,
                    new FictionalMinutes(10),
                    null,
                    Array.Empty<GenesisPreconditionRef>(),
                    new Statement("Rev 0 obligation.")),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        SubjectId inst = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(instKey).Found).Id;
        SubjectId victim = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(victimKey).Found).Id;
        SubjectId leaker = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(leakerKey).Found).Id;
        EntityId rec0 = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(new ImportKey("aetheria.record", "rev0-rec")).Found).Id;

        var sifter1 = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        var sifter3 = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        var sifter256 = new AetherlightDeltaSifter(StarterPatterns.CreateAll());

        // Drain rev 0 first on sifter1 and sifter3.
        sifter1.Drain(bridge, maxCommits: 1);
        sifter3.Drain(bridge, maxCommits: 3);

        ulong rev = 0;
        // Rev 1: leaker communicates rev-0 seeded rec0 to inst (BlownCover Stage 2 on rev-0 fact + rev-0 office!).
        bridge.Submit(rev++, NarrativeCommand.CommunicateFact(leaker, rec0, Audience.Colocated));
        sifter1.Drain(bridge, 1);

        // Rev 2: AdvanceTime past due -> FavorCalled on rev-0 seeded Obligation!
        bridge.Submit(rev++, NarrativeCommand.AdvanceTime(15));
        sifter1.Drain(bridge, 1);

        // Rev 3: VacateOffice on rev-0 seeded office.
        bridge.Submit(rev++, NarrativeCommand.VacateOffice(inst, new OfficeName("warden")));
        sifter1.Drain(bridge, 1);
        sifter3.Drain(bridge, 3);

        // Rev 4: AdvancePressure -> completes BlownCover (rev-0 AnchorRevision == 0!).
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(leaker), victim, 2));
        sifter1.Drain(bridge, 1);

        // Rev 5: CloseRoute / Transfer -> completes PredatorySqueeze (rev-0 rec0 AnchorRevision == 0!).
        bridge.Submit(
            rev++,
            NarrativeCommand.CreateCommitment(
                victim,
                leaker,
                CommitmentKind.Obligation,
                new FictionalMinutes(100),
                null,
                Array.Empty<BoundPrecondition>(),
                new Statement("Coerced pledge.")));
        sifter1.Drain(bridge, 1);
        sifter3.Drain(bridge, 3);
        sifter256.Drain(bridge, 256);

        var sifterRebuild = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifterRebuild.Drain(bridge, 256);
        sifterRebuild.Rebuild(bridge, 256);

        SifterSnapshot snap1 = sifter1.CaptureSnapshot();
        SifterSnapshot snap3 = sifter3.CaptureSnapshot();
        SifterSnapshot snap256 = sifter256.CaptureSnapshot();
        SifterSnapshot snapRebuild = sifterRebuild.CaptureSnapshot();

        Assert.True(snapRebuild.RankedThreads.Count >= 3);
        Assert.Contains(snapRebuild.RankedThreads, a => a.PatternId == StarterPatternIds.BlownCoverCareerRuin && a.AnchorRevision == 0UL);
        Assert.Contains(snapRebuild.RankedThreads, a => a.PatternId == StarterPatternIds.FavorCalledOrEvaporating && a.AnchorRevision == 0UL);
        Assert.Contains(snapRebuild.RankedThreads, a => a.PatternId == StarterPatternIds.PredatorySqueezeEscalation && a.AnchorRevision == 0UL);

        AssertSnapshotsEqual(snapRebuild, snap1);
        AssertSnapshotsEqual(snapRebuild, snap3);
        AssertSnapshotsEqual(snapRebuild, snap256);

        // Also verify rev-0 seeded Reputation facts (2 of 3 at rev 0, 3rd at rev 1) anchor at rev 0 identically.
        var repWorld = new WorldId(new Guid("30000000-0000-0000-0000-000000000001"));
        var repSubject = new SubjectId(new Guid("30000000-0000-0000-0000-000000000002"));
        var repPatch0 = new ResolvedPatch(
            new[] { new ResolvedSubject(repSubject, "RepSubj", SubjectKind.Person, null, null, null) },
            null,
            null,
            null,
            new[]
            {
                new ResolvedFact(new EntityId(new Guid("30000000-0000-0000-0000-000000000011")), "R1", new ImportKey("aetheria.reputation", $"{repSubject.Value:D}/dis/r0-1"), new Statement("R1"), FactStandingView.Ruled),
                new ResolvedFact(new EntityId(new Guid("30000000-0000-0000-0000-000000000012")), "R2", new ImportKey("aetheria.reputation", $"{repSubject.Value:D}/dis/r0-2"), new Statement("R2"), FactStandingView.Ruled),
            },
            null,
            null);
        var repPatch1 = new ResolvedPatch(
            null,
            null,
            null,
            null,
            new[]
            {
                new ResolvedFact(new EntityId(new Guid("30000000-0000-0000-0000-000000000013")), "R3", new ImportKey("aetheria.reputation", $"{repSubject.Value:D}/dis/r1-3"), new Statement("R3"), FactStandingView.Ruled),
            },
            null,
            null);
        var repSifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        repSifter.Fold(new CommitDelta(0, repWorld, "s0", "c0", new CommitEffect.WorldCreatedEffect(new PrincipalId("o"), "Rep", repPatch0)));
        Assert.Empty(repSifter.GetRankedThreads());
        repSifter.Fold(new CommitDelta(1, repWorld, "s1", "c1", new CommitEffect.PatchAdmittedEffect(repPatch1)));
        DetectedArc repArc = Assert.Single(repSifter.GetRankedThreads());
        Assert.Equal(StarterPatternIds.DiscretionOrCapabilityStreak, repArc.PatternId);
        Assert.Equal(0UL, repArc.AnchorRevision);
    }

    [Fact]
    public void DeterministicStuRanking_PrefersRarerAndMoreSpecificThreads()
    {
        var worldId = new WorldId(new Guid("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));
        var subA = new SubjectId(new Guid("00000000-0000-0000-0000-000000000001"));
        var subB = new SubjectId(new Guid("00000000-0000-0000-0000-000000000002"));
        var subC = new SubjectId(new Guid("00000000-0000-0000-0000-000000000003"));

        // Verify signature key exact format: 'patternId|Ordinal-sorted SiftRole=SubjectId'.
        var sigBindings = ThreadBindings.Create(
            new ThreadBindingEntry(SiftRole.Victim, RoleValue.Subject(subA)),
            new ThreadBindingEntry(SiftRole.Employer, RoleValue.Subject(subB)),
            new ThreadBindingEntry(SiftRole.Office, RoleValue.Office(new OfficeName("clerk"))));
        string expectedSig =
            $"blown_cover_career_ruin|Employer={subB.Value:D},Victim={subA.Value:D}";
        Assert.Equal(expectedSig, AetherlightDeltaSifter.BuildSignatureKey(StarterPatternIds.BlownCoverCareerRuin, sigBindings));

        var p1 = new SyntheticEmitPattern(new PatternId("pat_a"), 1200u);
        var p2 = new SyntheticEmitPattern(new PatternId("pat_b"), 1200u);
        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { p1, p2 });

        // Rev 0 seeds world.
        sifter.Fold(EmptyPatchDelta(worldId, 0));

        // Rev 1: pat_a emits 1st time (count=1 -> 1200/1 + 500/1 + 400 + 0 = 2100).
        p1.Enqueue(subA, subB, specificity: 4, bonus: 0, dedupKey: "a1", fact: new EntityId(subA.Value));
        sifter.Fold(EmptyPatchDelta(worldId, 1));

        // Rev 2: pat_a emits 2nd time with same signature (count=2 -> 1200/2 + 500/2 + 400 + 0 = 1250).
        p1.Enqueue(subA, subB, specificity: 4, bonus: 0, dedupKey: "a2", fact: new EntityId(subB.Value));
        sifter.Fold(EmptyPatchDelta(worldId, 2));

        // Rev 3: pat_b emits bare (count=1, spec=4, bonus=0 -> 1200/1 + 500/1 + 400 + 0 = 2100).
        p2.Enqueue(subB, subC, specificity: 4, bonus: 0, dedupKey: "b1", fact: new EntityId(subC.Value));
        sifter.Fold(EmptyPatchDelta(worldId, 3));

        // Rev 4: pat_b emits lost-apartment bonus variant? Let's test on fresh sifter for equal count comparison.
        IReadOnlyList<DetectedArc> ranked = sifter.GetRankedThreads();
        Assert.Equal(3, ranked.Count);
        Assert.Equal(2100u, ranked[0].SalienceStu);
        Assert.Equal(3UL, ranked[0].CompletedAtRevision); // Tie-break on SalienceStu=2100, Spec=4 -> higher CompletedAtRevision (3 > 1).
        Assert.Equal(2100u, ranked[1].SalienceStu);
        Assert.Equal(1UL, ranked[1].CompletedAtRevision);
        Assert.Equal(1250u, ranked[2].SalienceStu); // Increment-before-divide: 1200/2 + 500/2 + 400 = 1250.

        // Equal-count comparison: bare vs lost-apartment bonus (+1 Spec, +250 StU) beats bare!
        var sifterEq = new AetherlightDeltaSifter(new ISiftPattern[] { p1, p2 });
        sifterEq.Fold(EmptyPatchDelta(worldId, 0));
        p1.Enqueue(subA, subB, specificity: 4, bonus: 0u, dedupKey: "bare", fact: new EntityId(subA.Value));
        p2.Enqueue(subB, subC, specificity: 5, bonus: 250u, dedupKey: "bonus", fact: new EntityId(subC.Value));
        sifterEq.Fold(EmptyPatchDelta(worldId, 1));
        IReadOnlyList<DetectedArc> eqRanked = sifterEq.GetRankedThreads();
        Assert.Equal(2, eqRanked.Count);
        Assert.Equal(new PatternId("pat_b"), eqRanked[0].PatternId);
        Assert.Equal(2450u, eqRanked[0].SalienceStu);
        Assert.Equal(2100u, eqRanked[1].SalienceStu);
    }

    [Fact]
    public void BoundedPool_EnforcesMaxPoolSize_MaxIdleCommits_And_MaxCompletedThreads()
    {
        var worldId = new WorldId(new Guid("bbbbbbbb-1111-2222-3333-444444444444"));
        var pattern = new SyntheticPoolPattern();
        var options = new SifterOptions(maxPoolSize: 4, maxIdleCommits: 5, maxCompletedThreads: 2);
        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { pattern }, options);

        sifter.Fold(EmptyPatchDelta(worldId, 0));

        // 1. Insert 6 partials at rev 1 -> MaxPoolSize=4 caps LivePartials <= 4 with EvictedPartials == 2.
        pattern.PartialsToUpsert = 6;
        sifter.Fold(EmptyPatchDelta(worldId, 1));
        Assert.Equal(4, sifter.Diagnostics.LivePartials);
        Assert.Equal(2L, sifter.Diagnostics.EvictedPartials);

        // 2. Advance idle commits through rev 7 (7 - 1 = 6 > 5) -> ExpiredPartials == 4, LivePartials == 0.
        pattern.PartialsToUpsert = 0;
        for (ulong r = 2; r <= 7; r++)
        {
            sifter.Fold(EmptyPatchDelta(worldId, r));
        }
        Assert.Equal(0, sifter.Diagnostics.LivePartials);
        Assert.Equal(4L, sifter.Diagnostics.ExpiredPartials);

        // 3. Emit 4 completed threads -> MaxCompletedThreads=2 keeps 2, evicts lowest CompletedAtRevision/ThreadId,
        //    while _patternCounts / _signatureCounts / _emittedKeys remain monotonic!
        var s1 = new SubjectId(new Guid("00000000-0000-0000-0000-000000000010"));
        var s2 = new SubjectId(new Guid("00000000-0000-0000-0000-000000000020"));
        for (ulong r = 8; r <= 11; r++)
        {
            pattern.EmitOnCommit = true;
            pattern.TargetSubject = s1;
            pattern.OtherSubject = s2;
            pattern.FactEntity = new EntityId(new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)r));
            pattern.DedupKey = $"k-{r}";
            sifter.Fold(EmptyPatchDelta(worldId, r));
        }

        Assert.Equal(4L, sifter.Diagnostics.CompletedTotal);
        Assert.Equal(2L, sifter.Diagnostics.EvictedThreads);
        Assert.Equal(2, sifter.Diagnostics.CompletedThreads);
        Assert.Equal(4u, sifter.PatternCounts[pattern.Id]);
        IReadOnlyList<DetectedArc> kept = sifter.GetRankedThreads();
        Assert.All(kept, a => Assert.True(a.CompletedAtRevision >= 10UL));

        // Duplicate dedupKey of evicted rev-8 thread MUST NOT re-emit because _emittedKeys is monotonic.
        pattern.EmitOnCommit = true;
        pattern.DedupKey = "k-8";
        sifter.Fold(EmptyPatchDelta(worldId, 12));
        Assert.Equal(4L, sifter.Diagnostics.CompletedTotal);
        Assert.Equal(4u, sifter.PatternCounts[pattern.Id]);
    }

    [Fact]
    public void SifterSource_ContainsNoForbiddenTokens()
    {
        string sifterDir = Path.Combine(
            FindRepoRoot(),
            "Assets",
            "Scripts",
            "ServerShared",
            "Aetherlight",
            "Sifter");
        string[] files = Directory.GetFiles(sifterDir, "*.cs", SearchOption.TopDirectoryOnly);
        Assert.Equal(5, files.Length);

        var forbiddenRules = new[]
        {
            new Regex(@"\b(UnityEngine|unsafe|float|double|Random|Regex|DateTime|DateTimeOffset|Stopwatch|TickCount|NewGuid|IsPlayer|isPlayer|PlayerId)\b"),
            // Cut S5: FactEntry.Label (from ResolvedFact.Label) is allowed for deterministic kind tags (e.g. "econ-Shortage");
            // .Statement prose and .GetHashCode() remain strictly forbidden in Sifter/*.cs.
            new Regex(@"\.GetHashCode\(|\.Statement\b"),
            new Regex(@"\brecord\s+[A-Z]|\binit\s*;"),
            new Regex(@"AetherlightSystemBridge\s+_|\.Submit\(|\.Export\("),
        };

        // Positive sanity checks proving every forbidden regex rule catches real violations.
        Assert.Matches(forbiddenRules[0], "float x = 1;");
        Assert.Matches(forbiddenRules[1], "x.GetHashCode(); x.Statement;");
        Assert.Matches(forbiddenRules[2], "public record Foo(); int X { get; init; }");
        Assert.Matches(forbiddenRules[3], "bridge.Submit(0, cmd);");
        Assert.Matches(forbiddenRules[3], "bridge.Export();");
        Assert.Matches(forbiddenRules[3], "private readonly AetherlightSystemBridge _bridge;");

        foreach (string file in files)
        {
            string raw = File.ReadAllText(file);
            string stripped = StripComments(raw);
            foreach (Regex rule in forbiddenRules)
            {
                Match rawMatch = rule.Match(raw);
                Assert.False(rawMatch.Success, $"Forbidden token '{rawMatch.Value}' found in raw source '{Path.GetFileName(file)}'.");
                Match strippedMatch = rule.Match(stripped);
                Assert.False(strippedMatch.Success, $"Forbidden token '{strippedMatch.Value}' found in '{Path.GetFileName(file)}'.");
            }
        }
    }

    [Fact]
    public void CursorSafety_RefusesMismatchedWorldIdStaleRevisionAndGaps()
    {
        var stationKey = new ImportKey("aetheria.installation", "cur-station");
        var pilotKey = new ImportKey("aetheria.pilot", "cur-pilot");
        var otherKey = new ImportKey("aetheria.npc", "cur-other");

        GenesisRequest MakeWorld(string title) => new GenesisRequest(
            new PrincipalId("owner@example.test"),
            title,
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("cur-station")),
                GenesisDeclaration.Subject(
                    new DraftHandle("pilot"),
                    "Pilot",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: pilotKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("other"),
                    "Other",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: otherKey),
            });

        using AetherlightSystemBridge bridge1 = AetherlightSystemBridge.Create(MakeWorld("W1"), out CreationReceipt r1);
        using AetherlightSystemBridge bridge2 = AetherlightSystemBridge.Create(MakeWorld("W2"), out CreationReceipt r2);
        Assert.NotEqual(r1.WorldId, r2.WorldId);

        SubjectId pilot1 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge1.LookupImportKey(pilotKey).Found).Id;
        SubjectId other1 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge1.LookupImportKey(otherKey).Found).Id;
        EntityId station1 = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge1.LookupImportKey(stationKey).Found).Id;

        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifter.Drain(bridge1);
        Assert.Equal(r1.WorldId, sifter.WorldId);

        // Drain on 0 new commits (bridge2 at rev 0, or even at rev 1) refuses mismatched WorldId!
        Assert.Throws<InvalidOperationException>(() => sifter.Drain(bridge2));

        // Capture stale snapshot at rev 0 before streak completes at rev 3.
        ObserverSnapshot staleSnap = bridge1.Observer.GetKnowledge(pilot1);
        Assert.Equal(0UL, staleSnap.Revision);

        for (ulong i = 0; i < 3; i++)
        {
            bridge1.Submit(
                i,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        $"Cap {i}",
                        new Statement("Clean dock."),
                        FactBatchStanding.Ruled,
                        Confidence.Certain,
                        key: FactKey.Reputation(pilot1, ReputationAspect.Capability, $"cur-ev-{i}"),
                        witnessAt: station1),
                }));
        }
        sifter.Drain(bridge1);
        DetectedArc arc = Assert.Single(sifter.GetRankedThreads());
        Assert.Equal(3UL, arc.CompletedAtRevision);

        // GetObservableThreads rejects mismatched WorldId and skips snap.Revision < arc.CompletedAtRevision.
        SubjectId pilot2 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge2.LookupImportKey(pilotKey).Found).Id;
        ObserverSnapshot wrongWorldSnap = bridge2.Observer.GetKnowledge(pilot2);
        Assert.Throws<InvalidOperationException>(() => sifter.GetObservableThreads(wrongWorldSnap));
        Assert.False(arc.IsObservableBy(wrongWorldSnap));

        Assert.Empty(sifter.GetObservableThreads(staleSnap));
        Assert.False(arc.IsObservableBy(staleSnap));

        ObserverSnapshot currentSnap = bridge1.Observer.GetKnowledge(pilot1);
        Assert.Single(sifter.GetObservableThreads(currentSnap));

        // Skipped revision throws in Fold.
        Assert.Throws<InvalidOperationException>(() => sifter.Fold(EmptyPatchDelta(r1.WorldId, sifter.NextRevision + 1)));

        // Reset() clears _worldId so bridge2 can now be drained cleanly.
        sifter.Reset();
        Assert.False(sifter.HasWorld);
        Assert.Equal(0UL, sifter.NextRevision);
        sifter.Drain(bridge2);
        Assert.Equal(r2.WorldId, sifter.WorldId);
        Assert.Equal(1UL, sifter.NextRevision);
    }

    [Fact]
    public void SiftProjection_AudienceParity_MatchesKernelCommunicateAndWitness()
    {
        var instKey = new ImportKey("aetheria.inst", "aud-inst");
        var rootKey = new ImportKey("aetheria.installation", "aud-root");
        var roomAKey = new ImportKey("aetheria.room", "aud-roomA");
        var s1Key = new ImportKey("aetheria.npc", "aud-s1");
        var s2Key = new ImportKey("aetheria.npc", "aud-s2");
        var s3Key = new ImportKey("aetheria.npc", "aud-s3");
        var s4Key = new ImportKey("aetheria.npc", "aud-s4");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Audience Parity World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("root"), "Root", key: PlaceKey.Installation("aud-root")),
                GenesisDeclaration.Place(new DraftHandle("sub"), "Sub", container: Ref<EntityId>.Draft(new DraftHandle("root"))),
                GenesisDeclaration.Place(new DraftHandle("elsewhere"), "Elsewhere"),
                GenesisDeclaration.Route(
                    new DraftHandle("r_sub_elsewhere"),
                    "To Elsewhere",
                    Ref<EntityId>.Draft(new DraftHandle("sub")),
                    Ref<EntityId>.Draft(new DraftHandle("elsewhere")),
                    AccessKind.Public,
                    1),
                GenesisDeclaration.Subject(new DraftHandle("inst"), "Inst", SubjectKind.Institution, importKey: instKey),
                GenesisDeclaration.Subject(new DraftHandle("s1"), "S1", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("root")), importKey: s1Key),
                GenesisDeclaration.Subject(new DraftHandle("s2"), "S2", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("root")), importKey: s2Key),
                GenesisDeclaration.Subject(new DraftHandle("s3"), "S3", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("sub")), importKey: s3Key),
                GenesisDeclaration.Subject(new DraftHandle("s4"), "S4", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("elsewhere")), importKey: s4Key),
                GenesisDeclaration.Channel(
                    new DraftHandle("ch_place"),
                    "Station PA",
                    GenesisReach.Place(Ref<EntityId>.Draft(new DraftHandle("root"))),
                    controller: Ref<SubjectId>.Draft(new DraftHandle("s4"))),
                GenesisDeclaration.Channel(
                    new DraftHandle("ch_subj"),
                    "Private Comms",
                    GenesisReach.Subjects(new[]
                    {
                        Ref<SubjectId>.Draft(new DraftHandle("s1")),
                        Ref<SubjectId>.Draft(new DraftHandle("s3")),
                        Ref<SubjectId>.Draft(new DraftHandle("s4")),
                    }),
                    controller: Ref<SubjectId>.Draft(new DraftHandle("s1"))),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("director"),
                    new[] { new AuthorityKindName("director_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("director"),
                    Ref<SubjectId>.Draft(new DraftHandle("s1"))),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId root = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(rootKey).Found).Id;
        SubjectId inst = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(instKey).Found).Id;
        SubjectId s1 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(s1Key).Found).Id;
        SubjectId s2 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(s2Key).Found).Id;
        SubjectId s3 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(s3Key).Found).Id;
        SubjectId s4 = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(s4Key).Found).Id;

        DeltaBatch rev0 = bridge.PullDeltas(0, 1);
        var created = Assert.IsType<CommitEffect.WorldCreatedEffect>(rev0.Commits[0].Effect);
        EdgeId routeSubToElsewhere = Assert.Single(created.Resolved.Routes).EdgeId;
        EntityId chPlace = created.Resolved.Channels[0].EntityId;
        EntityId chSubj = created.Resolved.Channels[1].EntityId;

        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        ulong rev = 0;

        // 1. InstallIncumbent overwrite clears displaced incumbent (s1 -> s2).
        bridge.Submit(rev++, NarrativeCommand.InstallIncumbent(inst, new OfficeName("director"), s2));
        sifter.Drain(bridge);
        Assert.False(sifter.Projection.TryGetOfficesHeld(s1, out _));
        Assert.True(sifter.Projection.TryGetOfficesHeld(s2, out IReadOnlyCollection<OfficeSeat> s2Seats));
        Assert.Single(s2Seats);

        // 2. RelocateOp moves s3 -> elsewhere; RetireOp removes s4's position.
        bridge.Submit(rev++, NarrativeCommand.RelocateSubject(s3, routeSubToElsewhere));
        bridge.Submit(rev++, NarrativeCommand.RetireSubject(s4));
        sifter.Drain(bridge);
        Assert.False(sifter.Projection.SubjectPositions.ContainsKey(s4));
        Assert.True(sifter.Projection.IsRetired(s4));

        // 3. SetReachOp on chSubj + CommunicateFact parity (Colocated, Channel(Place), Channel(Subjects), Unheld).
        bridge.Submit(rev++, NarrativeCommand.SetChannelReach(chSubj, ChannelReach.Subjects(new[] { s1, s2, s4 })));
        var fColocKey = new ImportKey("aetheria.record", "aud-coloc");
        var fPlaceKey = new ImportKey("aetheria.record", "aud-place");
        var fSubjKey = new ImportKey("aetheria.record", "aud-subj");
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem("Coloc", new Statement("Coloc"), FactBatchStanding.Ruled, Confidence.Certain, key: FactKey.EconomyRecord("aud-coloc"), deliverTo: new[] { s1 }),
                new FactBatchItem("Place", new Statement("Place"), FactBatchStanding.Ruled, Confidence.Certain, key: FactKey.EconomyRecord("aud-place"), deliverTo: new[] { s1 }),
                new FactBatchItem("Subj", new Statement("Subj"), FactBatchStanding.Ruled, Confidence.Certain, key: FactKey.EconomyRecord("aud-subj"), deliverTo: new[] { s1, s2 }),
            }));
        EntityId fColoc = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(fColocKey).Found).Id;
        EntityId fPlace = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(fPlaceKey).Found).Id;
        EntityId fSubj = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(fSubjKey).Found).Id;
        sifter.Drain(bridge);

        // Compare projection FanOut BEFORE CommunicateFact with actual kernel GetKnowledge AFTER CommunicateFact!
        List<SubjectId> projColoc = sifter.Projection.FanOut(s1, fColoc, Audience.Colocated);
        Assert.Equal(new[] { s2 }, projColoc);
        bridge.Submit(rev++, NarrativeCommand.CommunicateFact(s1, fColoc, Audience.Colocated));

        List<SubjectId> projPlace = sifter.Projection.FanOut(s1, fPlace, Audience.Channel(chPlace));
        Assert.Equal(new[] { s2 }, projPlace); // s3 relocated to elsewhere, s4 retired!
        bridge.Submit(rev++, NarrativeCommand.CommunicateFact(s1, fPlace, Audience.Channel(chPlace)));

        // chSubj has [s1, s2, s4]: s1 is speaker, s2 already holds fSubj (Unheld filters!), s4 is retired -> empty!
        List<SubjectId> projSubj = sifter.Projection.FanOut(s1, fSubj, Audience.Channel(chSubj));
        Assert.Empty(projSubj);
        bridge.Submit(rev++, NarrativeCommand.CommunicateFact(s1, fSubj, Audience.Channel(chSubj)));
        sifter.Drain(bridge);

        ObserverSnapshot snap2 = bridge.Observer.GetKnowledge(s2);
        ObserverSnapshot snap3 = bridge.Observer.GetKnowledge(s3);
        Assert.Contains(snap2.Knowledge, k => k.Fact == fColoc);
        Assert.Contains(snap2.Knowledge, k => k.Fact == fPlace);
        Assert.DoesNotContain(snap3.Knowledge, k => k.Fact == fColoc);
        Assert.DoesNotContain(snap3.Knowledge, k => k.Fact == fPlace);
    }

    private static CommitDelta EmptyPatchDelta(WorldId worldId, ulong revision)
    {
        var patch = new ResolvedPatch(null, null, null, null, null, null, null);
        CommitEffect effect = revision == 0
            ? new CommitEffect.WorldCreatedEffect(new PrincipalId("owner"), "Test", patch)
            : (CommitEffect)new CommitEffect.PatchAdmittedEffect(patch);
        return new CommitDelta(revision, worldId, "sha256:state", "sha256:commit", effect);
    }

    private static void AssertSnapshotsEqual(SifterSnapshot expected, SifterSnapshot actual)
    {
        Assert.Equal(expected.WorldId, actual.WorldId);
        Assert.Equal(expected.NextRevision, actual.NextRevision);
        Assert.Equal(expected.Diagnostics.LivePartials, actual.Diagnostics.LivePartials);
        Assert.Equal(expected.Diagnostics.EvictedPartials, actual.Diagnostics.EvictedPartials);
        Assert.Equal(expected.Diagnostics.ExpiredPartials, actual.Diagnostics.ExpiredPartials);
        Assert.Equal(expected.Diagnostics.CompletedTotal, actual.Diagnostics.CompletedTotal);
        Assert.Equal(expected.Diagnostics.EvictedThreads, actual.Diagnostics.EvictedThreads);
        Assert.Equal(expected.Diagnostics.CompletedThreads, actual.Diagnostics.CompletedThreads);
        Assert.Equal(expected.Diagnostics.ProcessedCommits, actual.Diagnostics.ProcessedCommits);

        Assert.Equal(expected.RankedThreads.Count, actual.RankedThreads.Count);
        for (int i = 0; i < expected.RankedThreads.Count; i++)
        {
            DetectedArc e = expected.RankedThreads[i];
            DetectedArc a = actual.RankedThreads[i];
            Assert.Equal(e.WorldId, a.WorldId);
            Assert.Equal(e.ThreadId, a.ThreadId);
            Assert.Equal(e.PatternId, a.PatternId);
            Assert.Equal(e.PatternVersion, a.PatternVersion);
            Assert.Equal(e.SalienceStu, a.SalienceStu);
            Assert.Equal(e.Specificity, a.Specificity);
            Assert.Equal(e.AnchorRevision, a.AnchorRevision);
            Assert.Equal(e.CompletedAtRevision, a.CompletedAtRevision);
            Assert.Equal(e.SupportingRevisions, a.SupportingRevisions);
            Assert.Equal(e.Bindings, a.Bindings);
            Assert.Equal(e.ObservableRequirements.Count, a.ObservableRequirements.Count);
            for (int k = 0; k < e.ObservableRequirements.Count; k++)
            {
                Assert.Equal(e.ObservableRequirements[k], a.ObservableRequirements[k]);
            }
        }
    }

    [Fact]
    public void NoCartesianRecordLinking_UnrelatedPatchOpsNeverImplicateBystanders()
    {
        var stationKey = new ImportKey("aetheria.installation", "cart-station");
        var instKey = new ImportKey("aetheria.inst", "cart-inst");
        var aliceKey = new ImportKey("aetheria.npc", "cart-alice");
        var bobKey = new ImportKey("aetheria.npc", "cart-bob");
        var carolKey = new ImportKey("aetheria.npc", "cart-carol");
        var daveKey = new ImportKey("aetheria.npc", "cart-dave");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "NoCartesian World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("cart-station")),
                GenesisDeclaration.Place(new DraftHandle("depot"), "Depot"),
                GenesisDeclaration.Route(
                    new DraftHandle("cart_route"),
                    "Cart Route",
                    Ref<EntityId>.Draft(new DraftHandle("station")),
                    Ref<EntityId>.Draft(new DraftHandle("depot")),
                    AccessKind.Public,
                    1),
                GenesisDeclaration.Subject(new DraftHandle("inst"), "Guild", SubjectKind.Institution, importKey: instKey),
                GenesisDeclaration.Subject(new DraftHandle("alice"), "Alice", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: aliceKey),
                GenesisDeclaration.Subject(new DraftHandle("bob"), "Bob", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: bobKey),
                GenesisDeclaration.Subject(new DraftHandle("carol"), "Carol", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: carolKey),
                GenesisDeclaration.Subject(new DraftHandle("dave"), "Dave", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: daveKey),
                GenesisDeclaration.Fact(
                    new DraftHandle("alice_rec"),
                    "Alice Record",
                    new Statement("Alice shipment manifest."),
                    GenesisFactStanding.Claimed(Ref<SubjectId>.Draft(new DraftHandle("alice"))),
                    FactKey.EconomyRecord("alice-rec-01")),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("magistrate"),
                    new[] { new AuthorityKindName("magistrate_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("magistrate"),
                    Ref<SubjectId>.Draft(new DraftHandle("dave"))),
                GenesisOp.Bind(
                    Ref<SubjectId>.Draft(new DraftHandle("bob")),
                    GenesisDependencyTarget.Route(Ref<EdgeId>.Draft(new DraftHandle("cart_route")))),
                GenesisOp.GrantAuthority(
                    Ref<SubjectId>.Draft(new DraftHandle("bob")),
                    new AuthorityKindName("dock_ops"),
                    GenesisAuthorityTarget.PlaceSubtree(Ref<EntityId>.Draft(new DraftHandle("station")))),
                GenesisOp.CreateCommitment(
                    Ref<SubjectId>.Draft(new DraftHandle("carol")),
                    Ref<SubjectId>.Draft(new DraftHandle("dave")),
                    CommitmentKind.Obligation,
                    new FictionalMinutes(100),
                    null,
                    Array.Empty<GenesisPreconditionRef>(),
                    new Statement("Unrelated obligation.")),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        SubjectId alice = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(aliceKey).Found).Id;
        EntityId aliceRec = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(new ImportKey("aetheria.record", "alice-rec-01")).Found).Id;

        bridge.Submit(0, NarrativeCommand.AcquireKnowledge(alice, aliceRec, AuthoredSource.Witnessed, Confidence.Believed));

        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        Assert.True(sifter.Projection.TryGetLinkedSubjects(aliceRec, out IReadOnlyCollection<SubjectId> linked));
        Assert.Single(linked);
        Assert.Contains(alice, linked);
        Assert.Empty(sifter.GetRankedThreads());
    }

    [Fact]
    public void PartialPoolEvictionAndExpiration_BlocksSubsequentCompletionForSqueezeAndFavorCalled()
    {
        var stationKey = new ImportKey("aetheria.installation", "pool-station");
        var instKey = new ImportKey("aetheria.inst", "pool-inst");
        var targetKey = new ImportKey("aetheria.npc", "pool-target");
        var creditorKey = new ImportKey("aetheria.npc", "pool-creditor");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Pool Gate World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("pool-station")),
                GenesisDeclaration.Resource(new DraftHandle("ore"), "Ore"),
                GenesisDeclaration.Subject(new DraftHandle("inst"), "Guild", SubjectKind.Institution, importKey: instKey),
                GenesisDeclaration.Subject(new DraftHandle("target"), "Target", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: targetKey),
                GenesisDeclaration.Subject(new DraftHandle("creditor"), "Creditor", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: creditorKey),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("clerk"),
                    new[] { new AuthorityKindName("clerk_auth") }),
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("auditor"),
                    new[] { new AuthorityKindName("auditor_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("clerk"),
                    Ref<SubjectId>.Draft(new DraftHandle("target"))),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("auditor"),
                    Ref<SubjectId>.Draft(new DraftHandle("creditor"))),
                GenesisOp.Admit(
                    Ref<SubjectId>.Draft(new DraftHandle("target")),
                    Ref<EntityId>.Draft(new DraftHandle("ore")),
                    5,
                    "ev:ore:pool"),
            },
            evidence: new[] { "ev:ore:pool" });

        // Case 1: MaxIdleCommits=2 expires both FavorCalled (on creditor) and Squeeze (on target) -> subsequent VacateOffice/GrantAuthority must NOT emit.
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _))
        {
            EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
            SubjectId inst = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(instKey).Found).Id;
            SubjectId target = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(targetKey).Found).Id;
            SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;

            var sifter = new AetherlightDeltaSifter(
                StarterPatterns.CreateAll(),
                new SifterOptions(maxPoolSize: 8, maxIdleCommits: 2));

            ulong rev = 0;
            bridge.Submit(
                rev++,
                NarrativeCommand.CreateCommitment(
                    creditor,
                    target,
                    CommitmentKind.Obligation,
                    new FictionalMinutes(500),
                    null,
                    Array.Empty<BoundPrecondition>(),
                    new Statement("Loan.")));
            bridge.Submit(
                rev++,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Rec",
                        new Statement("Target debt."),
                        FactBatchStanding.Claimed(target),
                        Confidence.Certain,
                        key: FactKey.EconomyRecord("pool-rec"),
                        deliverTo: new[] { target }),
                }));
            bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(creditor), target, 2));
            sifter.Drain(bridge);
            Assert.Equal(2, sifter.Diagnostics.LivePartials);

            // Advance 3 idle commits (exceeding MaxIdleCommits=2) -> all partials expire!
            bridge.Submit(rev++, NarrativeCommand.AdvanceTime(1));
            bridge.Submit(rev++, NarrativeCommand.AdvanceTime(1));
            bridge.Submit(rev++, NarrativeCommand.AdvanceTime(1));
            sifter.Drain(bridge);
            Assert.Equal(0, sifter.Diagnostics.LivePartials);
            Assert.Equal(2L, sifter.Diagnostics.ExpiredPartials);

            // Subsequent Stage 2/3 triggers must NOT bypass expired partials.
            bridge.Submit(rev++, NarrativeCommand.VacateOffice(inst, new OfficeName("auditor")));
            bridge.Submit(rev++, NarrativeCommand.GrantAuthority(creditor, new AuthorityKindName("dock_fee"), AuthorityTarget.PlaceSubtree(station)));
            sifter.Drain(bridge);
            Assert.Equal(0L, sifter.Diagnostics.CompletedTotal);
        }

        // Case 2: MaxPoolSize=1 evicts FavorCalled partial when Squeeze partial enters -> VacateOffice must NOT emit FavorCalled.
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _))
        {
            EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
            SubjectId inst = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(instKey).Found).Id;
            SubjectId target = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(targetKey).Found).Id;
            SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;

            var sifter = new AetherlightDeltaSifter(
                StarterPatterns.CreateAll(),
                new SifterOptions(maxPoolSize: 1, maxIdleCommits: 50));

            ulong rev = 0;
            bridge.Submit(
                rev++,
                NarrativeCommand.CreateCommitment(
                    creditor,
                    target,
                    CommitmentKind.Obligation,
                    new FictionalMinutes(500),
                    null,
                    Array.Empty<BoundPrecondition>(),
                    new Statement("Loan.")));
            sifter.Drain(bridge);
            Assert.Equal(1, sifter.Diagnostics.LivePartials);

            bridge.Submit(
                rev++,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Rec2",
                        new Statement("Target debt 2."),
                        FactBatchStanding.Claimed(target),
                        Confidence.Certain,
                        key: FactKey.EconomyRecord("pool-rec-2"),
                        deliverTo: new[] { target }),
                }));
            bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(creditor), target, 2));
            sifter.Drain(bridge);
            Assert.Equal(1, sifter.Diagnostics.LivePartials);
            Assert.Equal(1L, sifter.Diagnostics.EvictedPartials);

            bridge.Submit(rev++, NarrativeCommand.VacateOffice(inst, new OfficeName("auditor")));
            sifter.Drain(bridge);
            Assert.DoesNotContain(sifter.GetRankedThreads(), t => t.PatternId == StarterPatternIds.FavorCalledOrEvaporating);
        }
    }

    private static string StripComments(string source)
    {
        var sb = new StringBuilder(source.Length);
        bool inLineComment = false;
        bool inBlockComment = false;
        bool inString = false;
        bool escape = false;

        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                    sb.Append(c);
                }
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                else if (c == '\n')
                {
                    sb.Append(c);
                }
                continue;
            }

            if (inString)
            {
                sb.Append(c);
                if (escape)
                {
                    escape = false;
                }
                else if (c == '\\')
                {
                    escape = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (c == '/' && next == '/')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            if (c == '"')
            {
                inString = true;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private sealed class SyntheticEmitPattern : ISiftPattern
    {
        private readonly Queue<(SubjectId A, SubjectId B, int Spec, uint Bonus, string Dedup, EntityId Fact)> _queue =
            new Queue<(SubjectId, SubjectId, int, uint, string, EntityId)>();

        public PatternId Id { get; }
        public uint Version => 1u;
        public uint BaseWeight { get; }

        public SyntheticEmitPattern(PatternId id, uint baseWeight)
        {
            Id = id;
            BaseWeight = baseWeight;
        }

        public void Enqueue(SubjectId a, SubjectId b, int specificity, uint bonus, string dedupKey, EntityId fact)
        {
            _queue.Enqueue((a, b, specificity, bonus, dedupKey, fact));
        }

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            while (_queue.Count > 0)
            {
                var item = _queue.Dequeue();
                var bindings = ThreadBindings.Create(
                    new ThreadBindingEntry(SiftRole.Victim, RoleValue.Subject(item.A)),
                    new ThreadBindingEntry(SiftRole.Employer, RoleValue.Subject(item.B)));
                context.CompleteThread(
                    Id,
                    Version,
                    BaseWeight,
                    commit.Revision,
                    commit.Revision,
                    new[] { commit.Revision },
                    bindings,
                    new[] { ObservableClause.FactKnown(item.Fact) },
                    item.Spec,
                    item.Bonus,
                    item.Dedup);
            }
        }
    }

    private sealed class SyntheticPoolPattern : ISiftPattern
    {
        public PatternId Id { get; } = new PatternId("synthetic_pool");
        public uint Version => 1u;
        public uint BaseWeight => 1000u;

        public int PartialsToUpsert { get; set; }
        public bool EmitOnCommit { get; set; }
        public SubjectId TargetSubject { get; set; }
        public SubjectId OtherSubject { get; set; }
        public EntityId FactEntity { get; set; }
        public string DedupKey { get; set; }

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            for (int i = 0; i < PartialsToUpsert; i++)
            {
                context.UpsertPartial(new PartialEntry(
                    Id,
                    $"p-{commit.Revision}-{i}",
                    commit.Revision,
                    commit.Revision,
                    matchedStages: 1,
                    specificity: 1,
                    bonusScore: 0u,
                    ThreadBindings.Empty,
                    new[] { commit.Revision }));
            }

            if (EmitOnCommit)
            {
                EmitOnCommit = false;
                var bindings = ThreadBindings.Create(
                    new ThreadBindingEntry(SiftRole.Target, RoleValue.Subject(TargetSubject)),
                    new ThreadBindingEntry(SiftRole.Aggressor, RoleValue.Subject(OtherSubject)));
                context.CompleteThread(
                    Id,
                    Version,
                    BaseWeight,
                    commit.Revision,
                    commit.Revision,
                    new[] { commit.Revision },
                    bindings,
                    new[] { ObservableClause.FactKnown(FactEntity) },
                    specificity: 2,
                    bonusScore: 0u,
                    DedupKey);
            }
        }
    }

    [Fact]
    public void PredatorySqueezeEscalation_DoesNotCiteRivalShortageInSameCell()
    {
        var cellKey = new ImportKey("aetheria.installation", "shared-cell");
        var targetKey = new ImportKey("aetheria.office_incumbent", "factor-a");
        var rivalKey = new ImportKey("aetheria.office_incumbent", "factor-b");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Rival Shortage Isolation",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("cell"), "Shared Cell", key: PlaceKey.Installation("shared-cell")),
                GenesisDeclaration.Place(new DraftHandle("depot"), "Depot"),
                GenesisDeclaration.Route(
                    new DraftHandle("cell_route"),
                    "Supply Route",
                    Ref<EntityId>.Draft(new DraftHandle("cell")),
                    Ref<EntityId>.Draft(new DraftHandle("depot")),
                    AccessKind.Public,
                    1),
                GenesisDeclaration.Subject(
                    new DraftHandle("target"),
                    "Factor A",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("cell")),
                    importKey: targetKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("rival"),
                    "Factor B",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("cell")),
                    importKey: rivalKey),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        EntityId cell = ((ImportKeyTarget.PlaceTarget)bridge.LookupImportKey(cellKey).Found).Id;
        SubjectId target = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(targetKey).Found).Id;
        SubjectId rival = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(rivalKey).Found).Id;
        EdgeId route = ((CommitEffect.WorldCreatedEffect)bridge.PullDeltas(0, 1).Commits[0].Effect).Resolved.Routes[0].EdgeId;

        ulong rev = 0UL;
        // Rival suffers a witnessed canonical shortage in the shared cell; target ALSO witnesses it at cell place.
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    $"econ-Shortage:{rival.Value:D}",
                    new Statement("Economy shortage recorded."),
                    FactBatchStanding.Canonical("njordr:rival-short-1"),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord("rival-short-1"),
                    evidence: new[] { "njordr:rival-short-1" },
                    witnessAt: cell),
            }));
        sifter.Drain(bridge);

        // Pressuring target and closing the route must NOT arm/complete PredatorySqueezeEscalation citing rival's shortage.
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(rival), target, 2u));
        sifter.Drain(bridge);
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(route, open: false));
        sifter.Drain(bridge);

        Assert.Equal(0u, sifter.PatternCounts.TryGetValue(StarterPatternIds.PredatorySqueezeEscalation, out uint beforeOwnShortage) ? beforeOwnShortage : 0u);

        // Once target has its OWN tagged shortage fact, PredatorySqueezeEscalation arms and completes citing target's shortage.
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(route, open: true));
        sifter.Drain(bridge);
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    $"econ-Shortage:{target.Value:D}",
                    new Statement("Economy shortage recorded."),
                    FactBatchStanding.Canonical("njordr:target-short-1"),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord("target-short-1"),
                    evidence: new[] { "njordr:target-short-1" },
                    witnessAt: cell),
            }));
        sifter.Drain(bridge);

        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(rival), target, 1u));
        sifter.Drain(bridge);
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(route, open: false));
        sifter.Drain(bridge);

        Assert.Equal(1u, sifter.PatternCounts[StarterPatternIds.PredatorySqueezeEscalation]);
        DetectedArc squeezeArc = Assert.Single(sifter.GetRankedThreads(), a => a.PatternId == StarterPatternIds.PredatorySqueezeEscalation);
        EntityId citedFact = squeezeArc.Bindings.GetEntity(SiftRole.Fact);
        Assert.Equal($"econ-Shortage:{target.Value:D}", sifter.Projection.Facts[citedFact].Label);
    }
}
