using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using Xunit;

public sealed class AetherlightStoryletWeaverTests
{
    static AetherlightStoryletWeaverTests()
    {
        AetherlightBindingTests.InitNativeResolver();
    }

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

    private static RoleRequirement[] BaseBlownCoverRoles() => new[]
    {
        new RoleRequirement(SiftRole.Victim, RoleValueKind.Subject),
        new RoleRequirement(SiftRole.Leaker, RoleValueKind.Subject),
        new RoleRequirement(SiftRole.Employer, RoleValueKind.Subject),
        new RoleRequirement(SiftRole.Office, RoleValueKind.Office),
        new RoleRequirement(SiftRole.Fact, RoleValueKind.Entity),
    };

    [Fact]
    public void BlownCover_RuinedCareerAndLostApartment_EmitsInterceptHailWithCausalReceipt()
    {
        var stationKey = new ImportKey("aetheria.installation", "w1-station");
        var employerKey = new ImportKey("aetheria.inst", "w1-employer");
        var victimKey = new ImportKey("aetheria.npc", "w1-victim");
        var leakerKey = new ImportKey("aetheria.npc", "w1-leaker");
        var bystanderKey = new ImportKey("aetheria.npc", "w1-bystander");

        GenesisRequest MakeGenesis(bool bindApartmentResource) => new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "BlownCover Weaver World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("w1-station")),
                GenesisDeclaration.Place(
                    new DraftHandle("bay"),
                    "Bay",
                    container: Ref<EntityId>.Draft(new DraftHandle("station"))),
                GenesisDeclaration.Resource(new DraftHandle("apartment"), "Apartment 4B"),
                GenesisDeclaration.Route(
                    new DraftHandle("dock_route"),
                    "Dock Route",
                    Ref<EntityId>.Draft(new DraftHandle("station")),
                    Ref<EntityId>.Draft(new DraftHandle("bay")),
                    AccessKind.Public,
                    1),
                GenesisDeclaration.Subject(
                    new DraftHandle("employer"),
                    "Harbor Authority",
                    SubjectKind.Institution,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: employerKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("victim"),
                    "Pilot Vex",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: victimKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("leaker"),
                    "Leaker Kael",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: leakerKey),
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
                    Ref<SubjectId>.Draft(new DraftHandle("employer")),
                    new OfficeName("harbor_master"),
                    new[] { new AuthorityKindName("harbor_control") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("employer")),
                    new OfficeName("harbor_master"),
                    Ref<SubjectId>.Draft(new DraftHandle("victim"))),
                bindApartmentResource
                    ? GenesisOp.Bind(
                        Ref<SubjectId>.Draft(new DraftHandle("victim")),
                        GenesisDependencyTarget.Resource(Ref<EntityId>.Draft(new DraftHandle("apartment"))))
                    : GenesisOp.Bind(
                        Ref<SubjectId>.Draft(new DraftHandle("victim")),
                        GenesisDependencyTarget.Route(Ref<EdgeId>.Draft(new DraftHandle("dock_route")))),
            });

        // Case 1: Entity LostTarget -> dispossession storylet beats bare fallback with "apartment" prose.
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(MakeGenesis(true), out _))
        {
            DeltaBatch rev0 = bridge.PullDeltas(0, 1);
            var created = Assert.IsType<CommitEffect.WorldCreatedEffect>(rev0.Commits[0].Effect);
            EntityId apartment = created.Resolved.Entities.Single(e => e.Kind == EntityKind.Resource).EntityId;

            SubjectId employer = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(employerKey).Found).Id;
            SubjectId victim = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(victimKey).Found).Id;
            SubjectId leaker = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(leakerKey).Found).Id;

            ulong rev = 0;
            var repKey = new ImportKey("aetheria.reputation", $"{victim.Value:D}/dis/bc-ent-1");
            bridge.Submit(
                rev++,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Security Breach",
                        new Statement("clearance code leaked"),
                        FactBatchStanding.Claimed(victim),
                        Confidence.Believed,
                        key: FactKey.Reputation(victim, ReputationAspect.Discretion, "bc-ent-1"),
                        deliverTo: new[] { leaker, victim }),
                }));
            EntityId factId = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(repKey).Found).Id;

            bridge.Submit(rev++, NarrativeCommand.CommunicateFact(leaker, factId, Audience.Colocated));
            bridge.Submit(rev++, NarrativeCommand.ReleaseDependency(victim, DependencyTarget.Resource(apartment)));
            bridge.Submit(rev++, NarrativeCommand.VacateOffice(employer, new OfficeName("harbor_master")));
            bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(leaker), victim, 2));

            var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifter.Drain(bridge);

            DetectedArc arc = Assert.Single(sifter.GetRankedThreads(), a => a.PatternId == StarterPatternIds.BlownCoverCareerRuin);
            var weaver = new StoryletWeaver(sifter, StarterStorylets.CreateDefault(), new SeenBeatLedger());

            var ctx = new WeaverContext(
                subjectDisplayNames: new Dictionary<SubjectId, string>
                {
                    [victim] = "Vex",
                    [leaker] = "Kael",
                    [employer] = "Harbor Authority",
                },
                entityDisplayNames: new Dictionary<EntityId, string>
                {
                    [apartment] = "Dockside 4B",
                });

            IReadOnlyList<WovenBeat> hails = weaver.WeaveFor(bridge.Observer, victim, DeliverySurface.InterceptHail, ctx);
            WovenBeat beat = Assert.Single(hails);
            Assert.Equal("bc_dispossess_hail_default", beat.StoryletId.Value);
            Assert.Equal(6, beat.CriterionSpecificity);
            Assert.DoesNotContain("apartment", beat.FormattedText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Dockside 4B", beat.FormattedText, StringComparison.Ordinal);
            Assert.Contains("clearance code leaked", beat.FormattedText, StringComparison.Ordinal);

            Assert.Equal(arc.ThreadId, beat.CausalReceipt.ThreadId);
            Assert.Equal(StarterPatternIds.BlownCoverCareerRuin, beat.CausalReceipt.PatternId);
            Assert.Equal(apartment, beat.CausalReceipt.Bindings.GetEntity(SiftRole.LostTarget));
            Assert.Equal(new[] { factId }, beat.CausalReceipt.TriggeringFacts);
        }

        // Case 2: Edge LostTarget -> falls back cleanly to bare career-ruin template.
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(MakeGenesis(false), out _))
        {
            DeltaBatch rev0 = bridge.PullDeltas(0, 1);
            var created = Assert.IsType<CommitEffect.WorldCreatedEffect>(rev0.Commits[0].Effect);
            EdgeId route = Assert.Single(created.Resolved.Routes).EdgeId;

            SubjectId employer = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(employerKey).Found).Id;
            SubjectId victim = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(victimKey).Found).Id;
            SubjectId leaker = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(leakerKey).Found).Id;

            ulong rev = 0;
            var repKey = new ImportKey("aetheria.reputation", $"{victim.Value:D}/dis/bc-edge-1");
            bridge.Submit(
                rev++,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Security Breach",
                        new Statement("route key leaked"),
                        FactBatchStanding.Claimed(victim),
                        Confidence.Believed,
                        key: FactKey.Reputation(victim, ReputationAspect.Discretion, "bc-edge-1"),
                        deliverTo: new[] { leaker, victim }),
                }));
            EntityId factId = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(repKey).Found).Id;

            bridge.Submit(rev++, NarrativeCommand.CommunicateFact(leaker, factId, Audience.Colocated));
            bridge.Submit(rev++, NarrativeCommand.ReleaseDependency(victim, DependencyTarget.Route(route)));
            bridge.Submit(rev++, NarrativeCommand.VacateOffice(employer, new OfficeName("harbor_master")));
            bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(leaker), victim, 2));

            var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifter.Drain(bridge);

            var weaver = new StoryletWeaver(sifter, StarterStorylets.CreateDefault(), new SeenBeatLedger());
            IReadOnlyList<WovenBeat> hails = weaver.WeaveFor(bridge.Observer, victim, DeliverySurface.InterceptHail);
            WovenBeat beat = Assert.Single(hails);
            Assert.Equal("bc_hail_default", beat.StoryletId.Value);
            Assert.Equal(5, beat.CriterionSpecificity);
            Assert.DoesNotContain("apartment", beat.FormattedText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(route, beat.CausalReceipt.Bindings.GetEdge(SiftRole.LostTarget));
        }
    }

    [Fact]
    public void EpistemicGate_BystanderAndUninformedTarget_ReceiveZeroLeakedBeats()
    {
        var stationKey = new ImportKey("aetheria.installation", "ep-station");
        var instKey = new ImportKey("aetheria.inst", "ep-inst");
        var victimKey = new ImportKey("aetheria.npc", "ep-victim");
        var leakerKey = new ImportKey("aetheria.npc", "ep-leaker");
        var bystanderKey = new ImportKey("aetheria.npc", "ep-bystander");
        var holderKey = new ImportKey("aetheria.npc", "ep-holder");
        var implicatedKey = new ImportKey("aetheria.npc", "ep-implicated");
        var sqTargetKey = new ImportKey("aetheria.npc", "ep-sqtarget");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Epistemic Gate World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("ep-station")),
                GenesisDeclaration.Place(new DraftHandle("depot"), "Depot"),
                GenesisDeclaration.Route(
                    new DraftHandle("sq_route"),
                    "Supply Route",
                    Ref<EntityId>.Draft(new DraftHandle("station")),
                    Ref<EntityId>.Draft(new DraftHandle("depot")),
                    AccessKind.Public,
                    1),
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
                    new DraftHandle("bystander"),
                    "Bystander",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: bystanderKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("holder"),
                    "Holder",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("depot")),
                    importKey: holderKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("implicated"),
                    "Implicated",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("depot")),
                    importKey: implicatedKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("sq_target"),
                    "Squeeze Target",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: sqTargetKey),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("chair"),
                    new[] { new AuthorityKindName("chair_auth") }),
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("warden"),
                    new[] { new AuthorityKindName("warden_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("chair"),
                    Ref<SubjectId>.Draft(new DraftHandle("victim"))),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("warden"),
                    Ref<SubjectId>.Draft(new DraftHandle("implicated"))),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        DeltaBatch rev0 = bridge.PullDeltas(0, 1);
        EdgeId route = Assert.Single(Assert.IsType<CommitEffect.WorldCreatedEffect>(rev0.Commits[0].Effect).Resolved.Routes).EdgeId;

        SubjectId inst = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(instKey).Found).Id;
        SubjectId victim = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(victimKey).Found).Id;
        SubjectId leaker = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(leakerKey).Found).Id;
        SubjectId bystander = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(bystanderKey).Found).Id;
        SubjectId holder = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(holderKey).Found).Id;
        SubjectId implicated = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(implicatedKey).Found).Id;
        SubjectId sqTarget = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(sqTargetKey).Found).Id;

        ulong rev = 0;

        // 1. BlownCover: bystander knows fact at Certain, still gets 0 beats across all 4 surfaces.
        var bcRepKey = new ImportKey("aetheria.reputation", $"{victim.Value:D}/dis/ep-bc");
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Leak",
                    new Statement("compromised badge"),
                    FactBatchStanding.Claimed(victim),
                    Confidence.Certain,
                    key: FactKey.Reputation(victim, ReputationAspect.Discretion, "ep-bc"),
                    deliverTo: new[] { leaker, bystander, victim }),
            }));
        EntityId bcFact = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(bcRepKey).Found).Id;
        bridge.Submit(rev++, NarrativeCommand.CommunicateFact(leaker, bcFact, Audience.Colocated));
        bridge.Submit(rev++, NarrativeCommand.VacateOffice(inst, new OfficeName("chair")));
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(leaker), victim, 2));

        // 2. DangerousKnowledgeLeverage: holder knows secret at Doubted, implicated also knows it.
        var levKey = new ImportKey("aetheria.record", "ep-lev");
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Bribe",
                    new Statement("hidden slush fund"),
                    FactBatchStanding.Claimed(implicated),
                    Confidence.Doubted,
                    key: FactKey.EconomyRecord("ep-lev"),
                    deliverTo: new[] { implicated, holder }),
            }));
        EntityId levFact = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(levKey).Found).Id;

        // 3. PredatorySqueezeEscalation: bystander witnessed economy record, sqTarget is squeezed.
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Tariff Arrears",
                    new Statement("berth arrears overdue"),
                    FactBatchStanding.Claimed(sqTarget),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord("ep-sq"),
                    witnessAt: station),
            }));
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(leaker), sqTarget, 2));
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(route, open: false));

        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        var weaver = new StoryletWeaver(sifter, StarterStorylets.CreateDefault(), new SeenBeatLedger());

        // Bystander holding BlownCover factId at Certain and economy record gets 0 BlownCover & 0 Squeeze beats on all 4 surfaces;
        // implicated office-holder gets 0 beats on all 4 surfaces.
        foreach (DeliverySurface surface in Enum.GetValues(typeof(DeliverySurface)))
        {
            IReadOnlyList<WovenBeat> bystBeats = weaver.WeaveFor(
                bridge.Observer,
                bystander,
                surface,
                new WeaverContext(minConfidence: Confidence.Doubted));
            Assert.DoesNotContain(bystBeats, b => b.CausalReceipt.PatternId == StarterPatternIds.BlownCoverCareerRuin);
            Assert.DoesNotContain(bystBeats, b => b.CausalReceipt.PatternId == StarterPatternIds.PredatorySqueezeEscalation);

            Assert.Empty(weaver.WeaveFor(bridge.Observer, implicated, surface, new WeaverContext(minConfidence: Confidence.Doubted)));
        }

        // Victim sees BlownCover; sqTarget sees Squeeze.
        Assert.Contains(
            weaver.WeaveFor(bridge.Observer, victim, DeliverySurface.InterceptHail),
            b => b.CausalReceipt.PatternId == StarterPatternIds.BlownCoverCareerRuin);
        Assert.Contains(
            weaver.WeaveFor(bridge.Observer, sqTarget, DeliverySurface.ZoneRadio),
            b => b.CausalReceipt.PatternId == StarterPatternIds.PredatorySqueezeEscalation);

        // Holder has levFact ONLY at Doubted -> Believed gets 0 leverage beats (fails closed), Doubted gets leverage beat.
        Assert.DoesNotContain(
            weaver.WeaveFor(bridge.Observer, holder, DeliverySurface.DockDialogue, new WeaverContext(minConfidence: Confidence.Believed)),
            b => b.CausalReceipt.PatternId == StarterPatternIds.DangerousKnowledgeLeverage);
        Assert.Contains(
            weaver.WeaveFor(bridge.Observer, holder, DeliverySurface.DockDialogue, new WeaverContext(minConfidence: Confidence.Doubted)),
            b => b.CausalReceipt.PatternId == StarterPatternIds.DangerousKnowledgeLeverage);

        // Explicit fail-closed {fact_statement} test: even when arc observability passes (DirectSubject),
        // a storylet referencing {fact_statement} fails closed when Fact confidence < MinConfidence.
        ObserverSnapshot holderSnap = bridge.Observer.GetKnowledge(holder);
        var syntheticId = new PatternId("direct_fact_probe");
        var probeSifter = new AetherlightDeltaSifter(new ISiftPattern[]
        {
            new DirectSubjectWithFactProbePattern(syntheticId, holder, levFact),
        });
        probeSifter.Fold(new CommitDelta(0, holderSnap.WorldId, "s0", "c0",
            new CommitEffect.WorldCreatedEffect(new PrincipalId("owner@example.test"), "Probe", new ResolvedPatch(null, null, null, null, null, null, null))));
        probeSifter.Fold(new CommitDelta(1, holderSnap.WorldId, "s1", "c1",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));

        var probeCatalog = new StoryletCatalog(new[]
        {
            new StoryletDefinition(
                new StoryletId("probe_stmt_storylet"),
                1u,
                syntheticId,
                DeliverySurface.DockDialogue,
                FactionVoiceTag.Default,
                SiftRole.Holder,
                new[]
                {
                    new RoleRequirement(SiftRole.Holder, RoleValueKind.Subject),
                    new RoleRequirement(SiftRole.Fact, RoleValueKind.Entity),
                },
                "Probe",
                "Statement: {fact_statement}"),
        });
        var probeWeaver = new StoryletWeaver(probeSifter, probeCatalog, new SeenBeatLedger());
        Assert.Empty(probeWeaver.WeaveFor(holderSnap, DeliverySurface.DockDialogue, new WeaverContext(minConfidence: Confidence.Believed)));
        Assert.Single(probeWeaver.WeaveFor(holderSnap, DeliverySurface.DockDialogue, new WeaverContext(minConfidence: Confidence.Doubted)));
    }

    [Fact]
    public void FactionVoice_PredatorySqueeze_DiffersInVoiceWithIdenticalCausalReceipt()
    {
        var stationKey = new ImportKey("aetheria.installation", "fv-station");
        var targetKey = new ImportKey("aetheria.npc", "fv-target");
        var aggressorKey = new ImportKey("aetheria.npc", "fv-aggressor");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Faction Voice World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("fv-station")),
                GenesisDeclaration.Place(new DraftHandle("depot"), "Depot"),
                GenesisDeclaration.Route(
                    new DraftHandle("fv_route"),
                    "Supply Route",
                    Ref<EntityId>.Draft(new DraftHandle("station")),
                    Ref<EntityId>.Draft(new DraftHandle("depot")),
                    AccessKind.Public,
                    1),
                GenesisDeclaration.Subject(
                    new DraftHandle("target"),
                    "Target",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: targetKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("aggressor"),
                    "Aggressor",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: aggressorKey),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        SubjectId target = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(targetKey).Found).Id;
        SubjectId aggressor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(aggressorKey).Found).Id;
        EdgeId route = Assert.Single(
            Assert.IsType<CommitEffect.WorldCreatedEffect>(bridge.PullDeltas(0, 1).Commits[0].Effect).Resolved.Routes).EdgeId;

        ulong rev = 0;
        bridge.Submit(
            rev++,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Tariff Ledger",
                    new Statement("docking tariffs spiked"),
                    FactBatchStanding.Claimed(target),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord("fv-sq"),
                    witnessAt: station),
            }));
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(aggressor), target, 2));
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(route, open: false));

        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        var weaver = new StoryletWeaver(sifter, StarterStorylets.CreateDefault(), new SeenBeatLedger());

        // ImportKeyVoices resolves without VoiceOverride.
        var commCtx = new WeaverContext(
            importKeyVoices: new Dictionary<ImportKey, FactionVoiceTag>
            {
                [targetKey] = FactionVoiceTag.CommercialSyndicate,
            });
        var indCtx = new WeaverContext(voiceOverride: FactionVoiceTag.IndustrialMilitant);
        var artCtx = new WeaverContext(voiceOverride: FactionVoiceTag.ArtisanalHouse);
        var freeCtx = new WeaverContext(voiceOverride: FactionVoiceTag.FreelanceUnaffiliated);

        WovenBeat commBeat = Assert.Single(weaver.WeaveFor(bridge.Observer, target, DeliverySurface.ZoneRadio, commCtx));
        WovenBeat indBeat = Assert.Single(weaver.WeaveFor(bridge.Observer, target, DeliverySurface.ZoneRadio, indCtx));
        WovenBeat artBeat = Assert.Single(weaver.WeaveFor(bridge.Observer, target, DeliverySurface.ZoneRadio, artCtx));
        WovenBeat freeBeat = Assert.Single(weaver.WeaveFor(bridge.Observer, target, DeliverySurface.ZoneRadio, freeCtx));

        Assert.Equal(FactionVoiceTag.CommercialSyndicate, commBeat.VoiceUsed);
        Assert.Equal(FactionVoiceTag.IndustrialMilitant, indBeat.VoiceUsed);
        Assert.Equal(FactionVoiceTag.ArtisanalHouse, artBeat.VoiceUsed);
        Assert.Equal(FactionVoiceTag.FreelanceUnaffiliated, freeBeat.VoiceUsed);

        Assert.NotEqual(commBeat.FormattedText, indBeat.FormattedText);
        Assert.NotEqual(artBeat.FormattedText, freeBeat.FormattedText);

        Assert.Equal(commBeat.CausalReceipt, indBeat.CausalReceipt);
        Assert.Equal(commBeat.CausalReceipt.GetHashCode(), indBeat.CausalReceipt.GetHashCode());
        Assert.Equal(artBeat.CausalReceipt, freeBeat.CausalReceipt);
        Assert.Equal(artBeat.CausalReceipt.GetHashCode(), freeBeat.CausalReceipt.GetHashCode());

        // M1: higher-priority mismatched-voice template MUST be excluded by pre-ranking voice filter.
        var defsWithTrap = new List<StoryletDefinition>(StarterStorylets.CreateDefaultDefinitions())
        {
            new StoryletDefinition(
                new StoryletId("sq_radio_industrial_high_prio"),
                1u,
                StarterPatternIds.PredatorySqueezeEscalation,
                DeliverySurface.ZoneRadio,
                FactionVoiceTag.IndustrialMilitant,
                SiftRole.Target,
                new[]
                {
                    new RoleRequirement(SiftRole.Target, RoleValueKind.Subject),
                    new RoleRequirement(SiftRole.Installation, RoleValueKind.Entity),
                    new RoleRequirement(SiftRole.Fact, RoleValueKind.Entity),
                },
                "Trap Title",
                "Trap Body",
                specificityBonus: 50,
                priority: 9999),
        };
        var trapWeaver = new StoryletWeaver(sifter, new StoryletCatalog(defsWithTrap), new SeenBeatLedger());
        WovenBeat filteredComm = Assert.Single(trapWeaver.WeaveFor(bridge.Observer, target, DeliverySurface.ZoneRadio, commCtx));
        Assert.Equal(FactionVoiceTag.CommercialSyndicate, filteredComm.VoiceUsed);
        Assert.NotEqual("sq_radio_industrial_high_prio", filteredComm.StoryletId.Value);
    }

    [Fact]
    public void SeenBeatLedger_LosslessRepeatabilityCooldownAndEdgeCases()
    {
        var stationKey = new ImportKey("aetheria.installation", "sb-station");
        var debtorKey = new ImportKey("aetheria.npc", "sb-debtor");
        var creditorKey = new ImportKey("aetheria.npc", "sb-creditor");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Ledger World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("sb-station")),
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
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        SubjectId debtor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(debtorKey).Found).Id;
        SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;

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

        var ledger = new SeenBeatLedger();
        var weaver = new StoryletWeaver(sifter, StarterStorylets.CreateDefault(), ledger);

        // WeaveFor twice leaves kernel StateDigest/Revision and ledger completely unchanged.
        HeadSnapshot headBefore = bridge.Observer.GetHead();
        IReadOnlyList<WovenBeat> pass1 = weaver.WeaveFor(bridge.Observer, debtor, DeliverySurface.ContractBoard);
        IReadOnlyList<WovenBeat> pass2 = weaver.WeaveFor(bridge.Observer, debtor, DeliverySurface.ContractBoard);
        HeadSnapshot headAfter = bridge.Observer.GetHead();
        Assert.Equal(headBefore.Revision, headAfter.Revision);
        Assert.Equal(headBefore.StateDigest, headAfter.StateDigest);
        Assert.Equal(0, ledger.Count);
        Assert.Empty(ledger.CaptureRecords());
        WovenBeat beat = Assert.Single(pass1);
        Assert.Equal(beat.StoryletId, Assert.Single(pass2).StoryletId);

        // OncePerThread suppresses across storylets on (Observer, ThreadId, Surface) for that observer only.
        ledger.MarkDelivered(beat, headAfter.Now, headAfter.Revision);
        Assert.Empty(weaver.WeaveFor(bridge.Observer, debtor, DeliverySurface.ContractBoard));
        Assert.Single(weaver.WeaveFor(bridge.Observer, creditor, DeliverySurface.ContractBoard));
        Assert.Single(weaver.WeaveFor(bridge.Observer, debtor, DeliverySurface.ZoneRadio));

        // Synthetic ledger tests: OncePerThread cross-storylet + CooldownMinutes on (Observer, StoryletId, AnchorSubject).
        var obsA = new SubjectId(new Guid("10000000-0000-0000-0000-000000000001"));
        var obsB = new SubjectId(new Guid("10000000-0000-0000-0000-000000000002"));
        var anchor1 = new SubjectId(new Guid("20000000-0000-0000-0000-000000000001"));
        var thread1 = new ThreadId(1, 0, 0, 0);
        var thread2 = new ThreadId(2, 0, 0, 0);
        var storyA = new StoryletId("story_a");
        var storyB = new StoryletId("story_b");
        var storyCool = new StoryletId("story_cool");

        var l2 = new SeenBeatLedger();
        l2.MarkDelivered(obsA, storyA, thread1, anchor1, DeliverySurface.InterceptHail, StoryletRepeatability.OncePerThread, new FictionalMinutes(100), 5UL);
        // Cross-storylet suppression on same (obsA, thread1, InterceptHail).
        Assert.False(l2.IsEligible(obsA, storyB, thread1, anchor1, DeliverySurface.InterceptHail, StoryletRepeatability.OncePerThread, 0UL, new FictionalMinutes(1000)));
        // Other observer still eligible.
        Assert.True(l2.IsEligible(obsB, storyB, thread1, anchor1, DeliverySurface.InterceptHail, StoryletRepeatability.OncePerThread, 0UL, new FictionalMinutes(100)));
        // OncePerThread STILL obeys CooldownMinutes on (obsA, storyA, anchor1) even for a different thread2.
        Assert.False(l2.IsEligible(obsA, storyA, thread2, anchor1, DeliverySurface.InterceptHail, StoryletRepeatability.OncePerThread, 50UL, new FictionalMinutes(149)));
        Assert.True(l2.IsEligible(obsA, storyA, thread2, anchor1, DeliverySurface.InterceptHail, StoryletRepeatability.OncePerThread, 50UL, new FictionalMinutes(150)));

        // CooldownOnly: rollback blocks even when cooldown == 0; cooldown blocks until elapsed; overflow-safe near ulong.MaxValue.
        l2.MarkDelivered(obsA, storyCool, thread1, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, new FictionalMinutes(100), 5UL);
        Assert.False(l2.IsEligible(obsA, storyCool, thread1, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 0UL, new FictionalMinutes(99)));
        Assert.True(l2.IsEligible(obsA, storyCool, thread1, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 0UL, new FictionalMinutes(100)));
        Assert.False(l2.IsEligible(obsA, storyCool, thread1, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 25UL, new FictionalMinutes(124)));
        Assert.True(l2.IsEligible(obsA, storyCool, thread1, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 25UL, new FictionalMinutes(125)));

        // Monotonic LastFiredAt / LastFiredRevision on out-of-order MarkDelivered.
        l2.MarkDelivered(obsA, storyCool, thread1, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, new FictionalMinutes(50), 2UL);
        Assert.True(l2.TryGetRecord(obsA, storyCool, thread1, DeliverySurface.ZoneRadio, out SeenBeatRecord coolRec));
        Assert.Equal(100UL, coolRec.LastFiredAt.Value);
        Assert.Equal(5UL, coolRec.LastFiredRevision);
        Assert.Equal(2u, coolRec.FireCount);

        // Overflow-safe cooldown & saturating uint.MaxValue FireCount + lossless CaptureRecords/FromRecords roundtrip.
        var maxRec = new SeenBeatRecord(
            obsA,
            new StoryletId("story_max"),
            thread2,
            anchor1,
            DeliverySurface.ContractBoard,
            StoryletRepeatability.CooldownOnly,
            new FictionalMinutes(ulong.MaxValue - 5UL),
            99UL,
            uint.MaxValue);
        var maxLedger = SeenBeatLedger.FromRecords(new[] { maxRec });
        Assert.False(maxLedger.IsEligible(obsA, new StoryletId("story_max"), thread2, anchor1, DeliverySurface.ContractBoard, StoryletRepeatability.CooldownOnly, ulong.MaxValue, new FictionalMinutes(ulong.MaxValue)));
        maxLedger.MarkDelivered(obsA, new StoryletId("story_max"), thread2, anchor1, DeliverySurface.ContractBoard, StoryletRepeatability.CooldownOnly, new FictionalMinutes(ulong.MaxValue), 100UL);
        Assert.True(maxLedger.TryGetRecord(obsA, new StoryletId("story_max"), thread2, DeliverySurface.ContractBoard, out SeenBeatRecord satRec));
        Assert.Equal(uint.MaxValue, satRec.FireCount);

        IReadOnlyList<SeenBeatRecord> captured = l2.CaptureRecords();
        SeenBeatLedger restored = SeenBeatLedger.FromRecords(captured);
        Assert.Equal(captured, restored.CaptureRecords());
        // Secondary indexes rebuilt by FromRecords enforce OncePerThread and anchor cooldown identically.
        Assert.False(restored.IsEligible(obsA, storyB, thread1, anchor1, DeliverySurface.InterceptHail, StoryletRepeatability.OncePerThread, 0UL, new FictionalMinutes(1000)));
        Assert.False(restored.IsEligible(obsA, storyA, thread2, anchor1, DeliverySurface.InterceptHail, StoryletRepeatability.OncePerThread, 50UL, new FictionalMinutes(149)));
        Assert.True(restored.IsEligible(obsA, storyA, thread2, anchor1, DeliverySurface.InterceptHail, StoryletRepeatability.OncePerThread, 50UL, new FictionalMinutes(150)));

        // Multiple threads sharing (observer, storyletId, anchorSubject): max LastFiredAt governs cooldown and rollback.
        var thread3 = new ThreadId(3, 0, 0, 0);
        var anchor2 = new SubjectId(new Guid("20000000-0000-0000-0000-000000000002"));
        var l3 = new SeenBeatLedger();
        l3.MarkDelivered(obsA, storyCool, thread1, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, new FictionalMinutes(100), 1UL);
        l3.MarkDelivered(obsA, storyCool, thread2, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, new FictionalMinutes(200), 2UL);
        Assert.False(l3.IsEligible(obsA, storyCool, thread3, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 0UL, new FictionalMinutes(199)));
        Assert.False(l3.IsEligible(obsA, storyCool, thread3, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 50UL, new FictionalMinutes(249)));
        Assert.True(l3.IsEligible(obsA, storyCool, thread3, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 50UL, new FictionalMinutes(250)));
        // Primary key check still applies when queried with a different anchorSubject.
        Assert.False(l3.IsEligible(obsA, storyCool, thread2, anchor2, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 50UL, new FictionalMinutes(249)));
        Assert.True(l3.IsEligible(obsA, storyCool, thread2, anchor2, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 50UL, new FictionalMinutes(250)));
        // Roundtrip through FromRecords keeps the max LastFiredAt across threads.
        SeenBeatLedger l3Restored = SeenBeatLedger.FromRecords(l3.CaptureRecords());
        Assert.False(l3Restored.IsEligible(obsA, storyCool, thread3, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 0UL, new FictionalMinutes(199)));
        Assert.False(l3Restored.IsEligible(obsA, storyCool, thread3, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 50UL, new FictionalMinutes(249)));
        Assert.True(l3Restored.IsEligible(obsA, storyCool, thread3, anchor1, DeliverySurface.ZoneRadio, StoryletRepeatability.CooldownOnly, 50UL, new FictionalMinutes(250)));

        // FromRecords rejects null, FireCount==0, duplicate keys, empty IDs, invalid enums.
        Assert.Throws<ArgumentNullException>(() => SeenBeatLedger.FromRecords(null));
        Assert.Throws<ArgumentException>(() => SeenBeatLedger.FromRecords(new SeenBeatRecord[] { null }));
        Assert.Throws<ArgumentException>(() => SeenBeatLedger.FromRecords(new[]
        {
            new SeenBeatRecord(obsA, storyA, thread1, anchor1, DeliverySurface.DockDialogue, StoryletRepeatability.OncePerThread, new FictionalMinutes(1), 1UL, 0u),
        }));
        Assert.Throws<ArgumentException>(() => SeenBeatLedger.FromRecords(new[] { maxRec, maxRec }));
        Assert.Throws<ArgumentException>(() => SeenBeatLedger.FromRecords(new[]
        {
            new SeenBeatRecord(SubjectId.Empty, storyA, thread1, anchor1, DeliverySurface.DockDialogue, StoryletRepeatability.OncePerThread, new FictionalMinutes(1), 1UL, 1u),
        }));
        Assert.Throws<ArgumentException>(() => SeenBeatLedger.FromRecords(new[]
        {
            new SeenBeatRecord(obsA, storyA, thread1, anchor1, (DeliverySurface)99, StoryletRepeatability.OncePerThread, new FictionalMinutes(1), 1UL, 1u),
        }));
    }

    [Fact]
    public void SharedContractIntake_DebtorAndCreditor_UseIdenticalOfferAndAtomicKernelSeam()
    {
        for (int order = 0; order < 2; order++)
        {
            var stationKey = new ImportKey("aetheria.installation", $"sc-station-{order}");
            var debtorKey = new ImportKey("aetheria.npc", $"sc-debtor-{order}");
            var creditorKey = new ImportKey("aetheria.npc", $"sc-creditor-{order}");

            var genesis = new GenesisRequest(
                new PrincipalId("owner@example.test"),
                $"Shared Contract World {order}",
                declarations: new[]
                {
                    GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation($"sc-station-{order}")),
                    GenesisDeclaration.Affordance(
                        new DraftHandle("respond_to_favor"),
                        new AffordanceKindName("respond_to_favor"),
                        preconditions: new[] { Precondition.CanBroadcast(AudienceSpec.Colocated) },
                        outcomeBands: new[] { new OutcomeBand(1) },
                        carriesSpeech: true,
                        carriesOrder: false),
                    GenesisDeclaration.Subject(
                        new DraftHandle("debtor"),
                        "Debtor",
                        SubjectKind.Person,
                        affordances: new[] { Ref<AffordanceId>.Draft(new DraftHandle("respond_to_favor")) },
                        position: Ref<EntityId>.Draft(new DraftHandle("station")),
                        importKey: debtorKey),
                    GenesisDeclaration.Subject(
                        new DraftHandle("creditor"),
                        "Creditor",
                        SubjectKind.Person,
                        affordances: new[] { Ref<AffordanceId>.Draft(new DraftHandle("respond_to_favor")) },
                        position: Ref<EntityId>.Draft(new DraftHandle("station")),
                        importKey: creditorKey),
                });

            using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
            SubjectId debtor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(debtorKey).Found).Id;
            SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;

            bridge.Submit(
                0,
                NarrativeCommand.CreateCommitment(
                    debtor,
                    creditor,
                    CommitmentKind.Obligation,
                    new FictionalMinutes(10),
                    null,
                    Array.Empty<BoundPrecondition>(),
                    new Statement("Deliver fuel reserve.")));
            bridge.Submit(1, NarrativeCommand.AdvanceTime(15));

            var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifter.Drain(bridge);

            var weaver = new StoryletWeaver(sifter, StarterStorylets.CreateDefault(), new SeenBeatLedger());
            WovenBeat debtorBeat = Assert.Single(weaver.WeaveFor(bridge.Observer, debtor, DeliverySurface.ContractBoard));
            WovenBeat creditorBeat = Assert.Single(weaver.WeaveFor(bridge.Observer, creditor, DeliverySurface.ContractBoard));

            Assert.NotNull(debtorBeat.ContractOffer);
            Assert.NotNull(creditorBeat.ContractOffer);
            Assert.Equal(debtorBeat.CausalReceipt.ThreadId, creditorBeat.CausalReceipt.ThreadId);
            Assert.Equal(debtorBeat.ContractOffer.CommitmentKey, creditorBeat.ContractOffer.CommitmentKey);
            Assert.Equal(debtorBeat.ContractOffer.Due, creditorBeat.ContractOffer.Due);
            Assert.Equal(debtorBeat.ContractOffer.PastDue, creditorBeat.ContractOffer.PastDue);
            Assert.True(debtorBeat.ContractOffer.PastDue);
            Assert.Equal(debtorBeat.ContractOffer.Statement, creditorBeat.ContractOffer.Statement);
            Assert.True(debtorBeat.ContractOffer.IsOwedBySelf);
            Assert.False(creditorBeat.ContractOffer.IsOwedBySelf);
            Assert.Equal(creditor, debtorBeat.ContractOffer.Counterparty);
            Assert.Equal(debtor, creditorBeat.ContractOffer.Counterparty);

            ProposedWeaverAction debtorAct = Assert.IsType<ProposedWeaverAction>(debtorBeat.ContractOffer.Action);
            ProposedWeaverAction creditorAct = Assert.IsType<ProposedWeaverAction>(creditorBeat.ContractOffer.Action);
            Assert.Equal(debtorAct.AffordanceId, creditorAct.AffordanceId);

            ulong expectedRev = bridge.Observer.GetHead().Revision;
            if (order == 0)
            {
                SubmitReceipt r1 = bridge.Submit(expectedRev, debtorAct.ToCommand(debtor));
                Assert.True(r1.EventId.HasValue);
                var ex = Assert.Throws<AetherlightException>(() => bridge.Submit(expectedRev, creditorAct.ToCommand(creditor)));
                Assert.Equal(AlStatus.RevisionMismatch, ex.Status);
            }
            else
            {
                SubmitReceipt r1 = bridge.Submit(expectedRev, creditorAct.ToCommand(creditor));
                Assert.True(r1.EventId.HasValue);
                var ex = Assert.Throws<AetherlightException>(() => bridge.Submit(expectedRev, debtorAct.ToCommand(debtor)));
                Assert.Equal(AlStatus.RevisionMismatch, ex.Status);
            }
        }
    }

    [Fact]
    public void ActionParity_EnforcesProposedEffectsCarriesOrderCarriesSpeechAndObserverCheck()
    {
        var stationKey = new ImportKey("aetheria.installation", "ap-station");
        var debtorKey = new ImportKey("aetheria.npc", "ap-debtor");
        var creditorKey = new ImportKey("aetheria.npc", "ap-creditor");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Action Parity World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("ap-station")),
                GenesisDeclaration.Affordance(
                    new DraftHandle("press_debtor"),
                    new AffordanceKindName("press_debtor"),
                    roles: new[] { new RoleSpec(new Role("target"), RefKindSpec.Subject(null)) },
                    preconditions: new[] { Precondition.CanBroadcast(AudienceSpec.Colocated) },
                    effectSlots: new[]
                    {
                        new EffectSlot(
                            ComponentOpKind.AdvancePressure(1),
                            new[] { new Role("target") },
                            Bounds.None),
                    },
                    outcomeBands: new[] { new OutcomeBand(1, new[] { 0u }) },
                    carriesSpeech: true,
                    carriesOrder: true),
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
                    affordances: new[] { Ref<AffordanceId>.Draft(new DraftHandle("press_debtor")) },
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: creditorKey),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        SubjectId debtor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(debtorKey).Found).Id;
        SubjectId creditor = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(creditorKey).Found).Id;

        bridge.Submit(
            0,
            NarrativeCommand.CreateCommitment(
                debtor,
                creditor,
                CommitmentKind.Obligation,
                new FictionalMinutes(10),
                null,
                Array.Empty<BoundPrecondition>(),
                new Statement("Pay debt.")));
        bridge.Submit(1, NarrativeCommand.AdvanceTime(15));

        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        var roles = new[]
        {
            new RoleRequirement(SiftRole.Debtor, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Creditor, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Commitment, RoleValueKind.Commitment),
        };

        var validAction = new StoryletActionSpec(
            "press_action",
            "Press {debtor}",
            new AffordanceKindName("press_debtor"),
            roleMap: new[] { new RoleMapEntry(new Role("target"), SiftRole.Debtor) },
            proposedEffects: new[] { new ProposedEffect(0, Magnitude.None) },
            requiresOrderPayload: true,
            speechTemplate: "{debtor}, settle now.");

        var wrongOrderFlag = new StoryletActionSpec(
            "wrong_order",
            "Press {debtor}",
            new AffordanceKindName("press_debtor"),
            roleMap: new[] { new RoleMapEntry(new Role("target"), SiftRole.Debtor) },
            proposedEffects: new[] { new ProposedEffect(0, Magnitude.None) },
            requiresOrderPayload: false,
            speechTemplate: "{debtor}, settle now.");

        var wrongSpeechFlag = new StoryletActionSpec(
            "wrong_speech",
            "Press {debtor}",
            new AffordanceKindName("press_debtor"),
            roleMap: new[] { new RoleMapEntry(new Role("target"), SiftRole.Debtor) },
            proposedEffects: new[] { new ProposedEffect(0, Magnitude.None) },
            requiresOrderPayload: true,
            speechTemplate: null);

        var blankRenderedSpeech = new StoryletActionSpec(
            "blank_speech",
            "Press {debtor}",
            new AffordanceKindName("press_debtor"),
            roleMap: new[] { new RoleMapEntry(new Role("target"), SiftRole.Debtor) },
            proposedEffects: new[] { new ProposedEffect(0, Magnitude.None) },
            requiresOrderPayload: true,
            speechTemplate: "{debtor}");

        var catalog = new StoryletCatalog(new[]
        {
            new StoryletDefinition(
                new StoryletId("ap_board_test"),
                1u,
                StarterPatternIds.FavorCalledOrEvaporating,
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                SiftRole.Debtor,
                roles,
                "Debt due",
                "{debtor} owes {creditor}.",
                actions: new[] { wrongOrderFlag, wrongSpeechFlag, validAction }),
        });

        var weaver = new StoryletWeaver(sifter, catalog, new SeenBeatLedger());

        // Blank rendered speech ("   ") skips blank_speech; wrongOrderFlag & wrongSpeechFlag skip;
        // validAction would also render blank if debtor's display name is "   ", so test blank speech in isolation first.
        var blankSpeechCatalog = new StoryletCatalog(new[]
        {
            new StoryletDefinition(
                new StoryletId("ap_blank_only"),
                1u,
                StarterPatternIds.FavorCalledOrEvaporating,
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                SiftRole.Debtor,
                roles,
                "Debt due",
                "{debtor} owes {creditor}.",
                actions: new[] { blankRenderedSpeech }),
        });
        var blankWeaver = new StoryletWeaver(sifter, blankSpeechCatalog, new SeenBeatLedger());
        WovenBeat blankBeat = Assert.Single(blankWeaver.WeaveFor(
            bridge.Observer,
            creditor,
            DeliverySurface.ContractBoard,
            new WeaverContext(subjectDisplayNames: new Dictionary<SubjectId, string> { [debtor] = "   " })));
        Assert.Empty(blankBeat.ProposedActions);

        // Full parity beat: only validAction survives; ToCommand checks actor, observer, and orderPayload; Submit succeeds!
        WovenBeat beat = Assert.Single(weaver.WeaveFor(bridge.Observer, creditor, DeliverySurface.ContractBoard));
        ProposedWeaverAction action = Assert.Single(beat.ProposedActions);
        Assert.Equal("press_action", action.ActionId);
        Assert.Single(action.ProposedEffects);
        Assert.True(action.RequiresOrderPayload);

        Assert.Throws<ArgumentException>(() => action.ToCommand(SubjectId.Empty, new byte[] { 1 }));
        Assert.Throws<ArgumentException>(() => action.ToCommand(debtor, new byte[] { 1 }));
        Assert.Throws<ArgumentException>(() => action.ToCommand(creditor, null));
        Assert.Throws<ArgumentException>(() => action.ToCommand(creditor, Array.Empty<byte>()));

        ulong rev = bridge.Observer.GetHead().Revision;
        NarrativeCommand cmd = action.ToCommand(creditor, new byte[] { 0x01, 0x02 });
        var actCmd = Assert.IsType<NarrativeCommand.ActCommand>(cmd);
        Assert.Single(actCmd.Proposed);
        SubmitReceipt receipt = bridge.Submit(rev, cmd);
        Assert.True(receipt.EventId.HasValue);

        // Also verify ToCommand rejects non-empty orderPayload when RequiresOrderPayload == false.
        var noOrderAction = new ProposedWeaverAction(
            creditor,
            "no_order",
            "Speak",
            action.AffordanceId,
            action.AffordanceKind,
            Array.Empty<RoleBinding>(),
            Array.Empty<ProposedEffect>(),
            requiresOrderPayload: false,
            commitment: null,
            speech: new Statement("Hello"),
            renderPath: null);
        Assert.Throws<ArgumentException>(() => noOrderAction.ToCommand(creditor, new byte[] { 0x99 }));
        Assert.IsType<NarrativeCommand.ActCommand>(noOrderAction.ToCommand(creditor));

        // Direct ProposedWeaverAction rejects whitespace-only and untrimmed Speech Statements.
        Assert.Throws<ArgumentException>(() => new ProposedWeaverAction(
            creditor, "ws", "Speak", action.AffordanceId, action.AffordanceKind,
            Array.Empty<RoleBinding>(), Array.Empty<ProposedEffect>(),
            requiresOrderPayload: false, commitment: null, speech: new Statement("   "), renderPath: null));
        Assert.Throws<ArgumentException>(() => new ProposedWeaverAction(
            creditor, "untrimmed", "Speak", action.AffordanceId, action.AffordanceKind,
            Array.Empty<RoleBinding>(), Array.Empty<ProposedEffect>(),
            requiresOrderPayload: false, commitment: null, speech: new Statement("  hi  "), renderPath: null));

        // Leading/trailing whitespace in caller display names (e.g. "  Vex  ") is trimmed in Speech and commits cleanly on live kernel.
        var edgeSpeechAction = new StoryletActionSpec(
            "edge_speech",
            "Press {debtor}",
            new AffordanceKindName("press_debtor"),
            roleMap: new[] { new RoleMapEntry(new Role("target"), SiftRole.Debtor) },
            proposedEffects: new[] { new ProposedEffect(0, Magnitude.None) },
            requiresOrderPayload: true,
            speechTemplate: "{debtor}, settle now {debtor}");
        var edgeSpeechCatalog = new StoryletCatalog(new[]
        {
            new StoryletDefinition(
                new StoryletId("ap_edge_speech"),
                1u,
                StarterPatternIds.FavorCalledOrEvaporating,
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                SiftRole.Debtor,
                roles,
                "Debt due",
                "{debtor} owes {creditor}.",
                actions: new[] { edgeSpeechAction }),
        });
        var edgeWeaver = new StoryletWeaver(sifter, edgeSpeechCatalog, new SeenBeatLedger());
        WovenBeat edgeBeat = Assert.Single(edgeWeaver.WeaveFor(
            bridge.Observer,
            creditor,
            DeliverySurface.ContractBoard,
            new WeaverContext(subjectDisplayNames: new Dictionary<SubjectId, string> { [debtor] = "  Vex  " })));
        ProposedWeaverAction trimmedAct = Assert.Single(edgeBeat.ProposedActions);
        Assert.True(trimmedAct.Speech.HasValue);
        Assert.Equal("Vex  , settle now   Vex", trimmedAct.Speech.Value.Value);
        ulong rev2 = bridge.Observer.GetHead().Revision;
        SubmitReceipt trimmedReceipt = bridge.Submit(rev2, trimmedAct.ToCommand(creditor, new byte[] { 0x03 }));
        Assert.True(trimmedReceipt.EventId.HasValue);
    }

    [Fact]
    public void ContractOffer_MissingCommitmentInSnapshot_FailsClosedNull()
    {
        var worldId = new WorldId(new Guid("70000000-0000-0000-0000-000000000001"));
        var obs = new SubjectId(new Guid("70000000-0000-0000-0000-000000000002"));
        var affId = new AffordanceId(new Guid("70000000-0000-0000-0000-000000000003"));
        var missingKey = new CommitmentKey(new CommandId(new Guid("70000000-0000-0000-0000-000000000004")), 0u);
        var patId = new PatternId("missing_ck_probe");

        var bindings = ThreadBindings.Create(
            new ThreadBindingEntry(SiftRole.Subject, RoleValue.Subject(obs)),
            new ThreadBindingEntry(SiftRole.Commitment, RoleValue.Commitment(missingKey)));

        var sifter = new AetherlightDeltaSifter(new ISiftPattern[]
        {
            new DirectArcProbePattern(patId, bindings, new[] { ObservableClause.DirectSubject(obs) }, 1000u),
        });
        sifter.Fold(new CommitDelta(0, worldId, "s0", "c0",
            new CommitEffect.WorldCreatedEffect(new PrincipalId("owner@example.test"), "Probe", new ResolvedPatch(null, null, null, null, null, null, null))));
        sifter.Fold(new CommitDelta(1, worldId, "s1", "c1",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));

        var catalog = new StoryletCatalog(new[]
        {
            new StoryletDefinition(
                new StoryletId("missing_ck_board"),
                1u,
                patId,
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                SiftRole.Subject,
                new[]
                {
                    new RoleRequirement(SiftRole.Subject, RoleValueKind.Subject),
                    new RoleRequirement(SiftRole.Commitment, RoleValueKind.Commitment),
                },
                "Board Notice",
                "Check {commitment}",
                actions: new[]
                {
                    new StoryletActionSpec(
                        "speak_act",
                        "Speak",
                        new AffordanceKindName("speak"),
                        speechTemplate: "Ready."),
                }),
        });

        var snap = new ObserverSnapshot(
            worldId,
            1UL,
            new FictionalMinutes(10),
            "s1",
            obs,
            "Obs",
            SubjectKind.Person,
            null,
            false,
            null,
            null,
            affordances: new[]
            {
                new ObserverAffordance(affId, new AffordanceKindName("speak"), null, carriesSpeech: true, carriesOrder: false),
            },
            null, null, null, null, null, null, null, null, null, null, null, null);

        var weaver = new StoryletWeaver(sifter, catalog, new SeenBeatLedger());
        WovenBeat beat = Assert.Single(weaver.WeaveFor(snap, DeliverySurface.ContractBoard));
        Assert.Equal(missingKey, beat.CausalReceipt.TriggeringCommitment);
        ProposedWeaverAction act = Assert.Single(beat.ProposedActions);
        Assert.Equal(missingKey, act.Commitment);
        Assert.Null(beat.ContractOffer);
    }

    [Fact]
    public void StoryletCatalog_ValidationAndSinglePassParser_RefusesBadSpecsAndReScans()
    {
        PatternId pat = StarterPatternIds.BlownCoverCareerRuin;
        RoleRequirement[] validRoles = BaseBlownCoverRoles();

        StoryletDefinition MakeDef(
            string id,
            string title = "Title {victim}",
            string body = "Body {leaker}",
            RoleRequirement[] reqRoles = null,
            SiftRole anchor = SiftRole.Victim,
            ReputationAspect? reqAspect = null,
            StoryletActionSpec[] actions = null,
            PatternId? pattern = null) =>
            new StoryletDefinition(
                new StoryletId(id),
                1u,
                pattern ?? pat,
                DeliverySurface.InterceptHail,
                FactionVoiceTag.Default,
                anchor,
                reqRoles ?? validRoles,
                title,
                body,
                actions: actions,
                requiredAspect: reqAspect);

        // Starter catalog is valid, all IDs <= 48 chars, and covers all 5 x 4 (PatternId, Surface) cells.
        StoryletCatalog starter = StarterStorylets.CreateDefault();
        Assert.All(starter.Definitions, d => Assert.True(d.Id.Value.Length <= 48));
        PatternId[] allPatterns =
        {
            StarterPatternIds.BlownCoverCareerRuin,
            StarterPatternIds.FavorCalledOrEvaporating,
            StarterPatternIds.DangerousKnowledgeLeverage,
            StarterPatternIds.PredatorySqueezeEscalation,
            StarterPatternIds.DiscretionOrCapabilityStreak,
        };
        foreach (PatternId p in allPatterns)
        {
            foreach (DeliverySurface s in Enum.GetValues(typeof(DeliverySurface)))
            {
                Assert.NotEmpty(starter.GetByPatternAndSurface(p, s));
            }
        }

        // Duplicate StoryletId refused.
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[] { MakeDef("dup_id"), MakeDef("dup_id") }));
        // Non-canonical or >48-char ID refused.
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[] { MakeDef("BadCase") }));
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[] { MakeDef("1bad") }));
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[] { MakeDef(new string('a', 49)) }));

        // >32-char or 'actor' role refused.
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[]
        {
            MakeDef("bad_role_len", actions: new[]
            {
                new StoryletActionSpec("act", "Go", new AffordanceKindName("go"),
                    roleMap: new[] { new RoleMapEntry(new Role(new string('r', 33)), SiftRole.Victim) }),
            }),
        }));
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[]
        {
            MakeDef("bad_actor_role", actions: new[]
            {
                new StoryletActionSpec("act", "Go", new AffordanceKindName("go"),
                    roleMap: new[] { new RoleMapEntry(new Role("actor"), SiftRole.Victim) }),
            }),
        }));

        // Duplicate ActionId per definition refused; reuse across definitions allowed.
        var sharedAction = new StoryletActionSpec("shared_act", "Go", new AffordanceKindName("go"));
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[]
        {
            MakeDef("dup_act", actions: new[] { sharedAction, sharedAction }),
        }));
        var reusedCatalog = new StoryletCatalog(new[]
        {
            MakeDef("def_one", actions: new[] { sharedAction }),
            MakeDef("def_two", actions: new[] { sharedAction }),
        });
        Assert.Equal(2, reusedCatalog.Definitions.Count);

        // Duplicate TargetRole refused.
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[]
        {
            MakeDef("dup_target_role", actions: new[]
            {
                new StoryletActionSpec("act", "Go", new AffordanceKindName("go"),
                    roleMap: new[]
                    {
                        new RoleMapEntry(new Role("target"), SiftRole.Victim),
                        new RoleMapEntry(new Role("target"), SiftRole.Leaker),
                    }),
            }),
        }));

        // SourceRole outside {Subject, Entity, Edge} refused.
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[]
        {
            MakeDef("bad_source_role", actions: new[]
            {
                new StoryletActionSpec("act", "Go", new AffordanceKindName("go"),
                    roleMap: new[] { new RoleMapEntry(new Role("office"), SiftRole.Office) }),
            }),
        }));

        // RequiredAspect without (Aspect, Aspect) refused.
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[]
        {
            MakeDef("bad_aspect", reqAspect: ReputationAspect.Discretion),
        }));

        // Duplicate ProposedEffect Slot refused.
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[]
        {
            MakeDef("dup_slot", actions: new[]
            {
                new StoryletActionSpec("act", "Go", new AffordanceKindName("go"),
                    proposedEffects: new[]
                    {
                        new ProposedEffect(0, Magnitude.None),
                        new ProposedEffect(0, Magnitude.None),
                    }),
            }),
        }));

        // Blank or untrimmed templates refused.
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[] { MakeDef("blank_t", title: "   ") }));
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[] { MakeDef("untrim_t", title: " Title") }));
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[] { MakeDef("untrim_b", body: "Body ") }));
        Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[]
        {
            MakeDef("blank_speech", actions: new[]
            {
                new StoryletActionSpec("act", "Go", new AffordanceKindName("go"), speechTemplate: "   "),
            }),
        }));

        // Malformed placeholder tokens refused: {}, { victim }, {foo{bar}}, {{}, unclosed {, lone }.
        string[] badTemplates = { "{}", "{ victim }", "{foo{bar}}", "{{}", "open {victim", "lone } brace", "{unknown_tok}" };
        for (int i = 0; i < badTemplates.Length; i++)
        {
            string bad = badTemplates[i];
            Assert.Throws<ArgumentException>(() => new StoryletCatalog(new[] { MakeDef($"bad_tmpl_{i}", body: bad) }));
        }

        // Valid single-pass rendering: {{{victim}}} -> '{<victim>}', display name '{leaker}' or '}}' verbatim.
        var victimId = new SubjectId(new Guid("10000000-0000-0000-0000-000000000001"));
        var leakerId = new SubjectId(new Guid("20000000-0000-0000-0000-000000000002"));
        var employerId = new SubjectId(new Guid("30000000-0000-0000-0000-000000000003"));
        var factId = new EntityId(new Guid("40000000-0000-0000-0000-000000000004"));
        var worldId = new WorldId(new Guid("50000000-0000-0000-0000-000000000005"));

        var bindings = ThreadBindings.Create(
            new ThreadBindingEntry(SiftRole.Victim, RoleValue.Subject(victimId)),
            new ThreadBindingEntry(SiftRole.Leaker, RoleValue.Subject(leakerId)),
            new ThreadBindingEntry(SiftRole.Employer, RoleValue.Subject(employerId)),
            new ThreadBindingEntry(SiftRole.Office, RoleValue.Office(new OfficeName("clerk"))),
            new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(factId)));

        var probeSifter = new AetherlightDeltaSifter(new ISiftPattern[]
        {
            new DirectArcProbePattern(pat, bindings, new[] { ObservableClause.DirectSubject(victimId) }, salience: 1000u),
        });
        probeSifter.Fold(new CommitDelta(0, worldId, "s0", "c0",
            new CommitEffect.WorldCreatedEffect(new PrincipalId("owner@example.test"), "Probe", new ResolvedPatch(null, null, null, null, null, null, null))));
        probeSifter.Fold(new CommitDelta(1, worldId, "s1", "c1",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));

        var escapeCatalog = new StoryletCatalog(new[]
        {
            MakeDef("escape_test", title: "{{{victim}}}", body: "{victim} met {leaker}"),
        });
        var snap = new ObserverSnapshot(
            worldId, 1UL, new FictionalMinutes(10), "s1", victimId, "V", SubjectKind.Person, null, false, null, null,
            null, null, null, null, null, null, null, null, null, null, null, null, null);
        var weaver = new StoryletWeaver(probeSifter, escapeCatalog, new SeenBeatLedger());

        var ctx1 = new WeaverContext(subjectDisplayNames: new Dictionary<SubjectId, string>
        {
            [victimId] = "Alice",
            [leakerId] = "{leaker}",
        });
        WovenBeat b1 = Assert.Single(weaver.WeaveFor(snap, DeliverySurface.InterceptHail, ctx1));
        Assert.Equal("{Alice}", b1.Title);
        Assert.Equal("Alice met {leaker}", b1.FormattedText);

        var ctx2 = new WeaverContext(subjectDisplayNames: new Dictionary<SubjectId, string>
        {
            [victimId] = "}}",
            [leakerId] = "Bob",
        });
        WovenBeat b2 = Assert.Single(weaver.WeaveFor(snap, DeliverySurface.InterceptHail, ctx2));
        Assert.Equal("{}}}", b2.Title);
        Assert.Equal("}} met Bob", b2.FormattedText);
    }

    [Fact]
    public void Weaver_DeterminismAndMaxBeatsCap_SelectsTopStuAndHandlesNullContext()
    {
        var worldId = new WorldId(new Guid("60000000-0000-0000-0000-000000000001"));
        var obs = new SubjectId(new Guid("60000000-0000-0000-0000-000000000002"));
        var other1 = new SubjectId(new Guid("60000000-0000-0000-0000-000000000003"));
        var other2 = new SubjectId(new Guid("60000000-0000-0000-0000-000000000004"));
        var other3 = new SubjectId(new Guid("60000000-0000-0000-0000-000000000005"));

        var patHigh = new PatternId("pat_high");
        var patMid = new PatternId("pat_mid");
        var patLow = new PatternId("pat_low");

        ThreadBindings MakeBindings(SubjectId target) => ThreadBindings.Create(
            new ThreadBindingEntry(SiftRole.Subject, RoleValue.Subject(obs)),
            new ThreadBindingEntry(SiftRole.Target, RoleValue.Subject(target)));

        var pHigh = new DirectArcProbePattern(patHigh, MakeBindings(other1), new[] { ObservableClause.DirectSubject(obs) }, 3000u, specificity: 3);
        var pMid = new DirectArcProbePattern(patMid, MakeBindings(other2), new[] { ObservableClause.DirectSubject(obs) }, 2000u, specificity: 2);
        var pLow = new DirectArcProbePattern(patLow, MakeBindings(other3), new[] { ObservableClause.DirectSubject(obs) }, 1000u, specificity: 1);

        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { pLow, pHigh, pMid });
        sifter.Fold(new CommitDelta(0, worldId, "s0", "c0",
            new CommitEffect.WorldCreatedEffect(new PrincipalId("owner@example.test"), "Probe", new ResolvedPatch(null, null, null, null, null, null, null))));
        sifter.Fold(new CommitDelta(1, worldId, "s1", "c1",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));

        var reqRoles = new[]
        {
            new RoleRequirement(SiftRole.Subject, RoleValueKind.Subject),
            new RoleRequirement(SiftRole.Target, RoleValueKind.Subject),
        };

        // Two storylets match patHigh -> max 1 winning beat per DetectedArc (high_winner wins by CriterionSpecificity).
        var catalog = new StoryletCatalog(new[]
        {
            new StoryletDefinition(new StoryletId("high_loser"), 1u, patHigh, DeliverySurface.ZoneRadio, FactionVoiceTag.Default,
                SiftRole.Subject, reqRoles, "High Loser", "Target {target}", priority: 100),
            new StoryletDefinition(new StoryletId("high_winner"), 1u, patHigh, DeliverySurface.ZoneRadio, FactionVoiceTag.Default,
                SiftRole.Subject, reqRoles, "High Winner", "Target {target}", specificityBonus: 2),
            new StoryletDefinition(new StoryletId("mid_winner"), 1u, patMid, DeliverySurface.ZoneRadio, FactionVoiceTag.Default,
                SiftRole.Subject, reqRoles, "Mid Winner", "Target {target}"),
            new StoryletDefinition(new StoryletId("low_winner"), 1u, patLow, DeliverySurface.ZoneRadio, FactionVoiceTag.Default,
                SiftRole.Subject, reqRoles, "Low Winner", "Target {target}"),
        });

        var snap = new ObserverSnapshot(
            worldId, 1UL, new FictionalMinutes(20), "s1", obs, "Obs", SubjectKind.Person, null, false, null, null,
            null, null, null, null, null, null, null, null, null, null, null, null, null);
        var weaver = new StoryletWeaver(sifter, catalog, new SeenBeatLedger());

        // null context uses defaults (MaxBeats=8, MinConfidence=Believed); max 1 beat per DetectedArc -> 3 beats total.
        IReadOnlyList<WovenBeat> all = weaver.WeaveFor(snap, DeliverySurface.ZoneRadio, context: null);
        Assert.Equal(3, all.Count);
        Assert.Equal("high_winner", all[0].StoryletId.Value);
        Assert.Equal("mid_winner", all[1].StoryletId.Value);
        Assert.Equal("low_winner", all[2].StoryletId.Value);

        // MaxBeats <= 0 returns empty.
        Assert.Empty(weaver.WeaveFor(snap, DeliverySurface.ZoneRadio, new WeaverContext(maxBeats: 0)));
        Assert.Empty(weaver.WeaveFor(snap, DeliverySurface.ZoneRadio, new WeaverContext(maxBeats: -3)));

        // MaxBeats = 2 returns top 2 in StU order.
        IReadOnlyList<WovenBeat> top2 = weaver.WeaveFor(snap, DeliverySurface.ZoneRadio, new WeaverContext(maxBeats: 2));
        Assert.Equal(2, top2.Count);
        Assert.Equal("high_winner", top2[0].StoryletId.Value);
        Assert.Equal("mid_winner", top2[1].StoryletId.Value);
    }

    [Fact]
    public void WeaverSource_ContainsNoForbiddenTokens()
    {
        string weaverDir = Path.Combine(
            FindRepoRoot(),
            "Assets",
            "Scripts",
            "ServerShared",
            "Aetherlight",
            "Weaver");
        string[] files = Directory.GetFiles(weaverDir, "*.cs", SearchOption.TopDirectoryOnly);
        Assert.Equal(5, files.Length);

        var forbiddenRules = new[]
        {
            new Regex(@"\b(UnityEngine|unsafe|float|double|Random|Regex|DateTime|DateTimeOffset|Stopwatch|TickCount|TickCount64|NewGuid|CurrentCulture|IsPlayer|isPlayer|PlayerId)\b"),
            new Regex(@"\.GetHashCode\("),
            new Regex(@"\brecord\s+\w|\binit\s*[;{]"),
            new Regex(@"\b(AetherlightSystemBridge|SiftProjection|SifterSnapshot|AetherlightNative|AetherlightCallGate)\b|\.Projection\b"),
            new Regex(@"\.(GetRankedThreads|CaptureSnapshot|Submit|Export|Drain|Rebuild|Fold|Reset|PullDeltas|CheckAffordance|CheckGate|SubjectsAtPlace|LookupImportKey|SetMessage)\("),
        };

        // Positive sanity checks proving every forbidden regex rule catches real violations.
        Assert.Matches(forbiddenRules[0], "float x = 1; TickCount64; CultureInfo.CurrentCulture;");
        Assert.Matches(forbiddenRules[0], "if (IsPlayer || PlayerId != null) {}");
        Assert.Matches(forbiddenRules[1], "x.GetHashCode();");
        Assert.Matches(forbiddenRules[2], "public record Foo(); int X { get; init; }");
        Assert.Matches(forbiddenRules[2], "int Y { get; init { _y = value; } }");
        Assert.Matches(forbiddenRules[3], "AetherlightSystemBridge b; sifter.Projection;");
        Assert.Matches(forbiddenRules[4], "sifter.GetRankedThreads(); bridge.Submit(0, cmd); ship.SetMessage(\"hi\");");

        // StripComments sanity check for char literal '"' and verbatim string @"..."
        string charAndVerbatimSample = "char q = '\"'; string v = @\"a \"\"b\"\" // not comment\"; // real comment: float";
        string strippedSample = StripComments(charAndVerbatimSample);
        Assert.DoesNotContain("float", strippedSample, StringComparison.Ordinal);
        Assert.Contains("not comment", strippedSample, StringComparison.Ordinal);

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

    private static string StripComments(string source)
    {
        var sb = new StringBuilder(source.Length);
        bool inLineComment = false;
        bool inBlockComment = false;
        bool inString = false;
        bool inVerbatimString = false;
        bool inChar = false;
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

            if (inVerbatimString)
            {
                sb.Append(c);
                if (c == '"')
                {
                    if (next == '"')
                    {
                        sb.Append(next);
                        i++;
                    }
                    else
                    {
                        inVerbatimString = false;
                    }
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

            if (inChar)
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
                else if (c == '\'')
                {
                    inChar = false;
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

            if (c == '@' && next == '"')
            {
                inVerbatimString = true;
                sb.Append(c);
                sb.Append(next);
                i++;
                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '\'')
            {
                inChar = true;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private sealed class DirectSubjectWithFactProbePattern : ISiftPattern
    {
        private readonly SubjectId _observer;
        private readonly EntityId _fact;
        private bool _emitted;

        public PatternId Id { get; }
        public uint Version => 1u;
        public uint BaseWeight => 1000u;

        public DirectSubjectWithFactProbePattern(PatternId id, SubjectId observer, EntityId fact)
        {
            Id = id;
            _observer = observer;
            _fact = fact;
        }

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            if (commit.Revision < 1UL || _emitted) return;
            _emitted = true;
            context.CompleteThread(
                Id,
                Version,
                BaseWeight,
                commit.Revision,
                commit.Revision,
                new[] { commit.Revision },
                ThreadBindings.Create(
                    new ThreadBindingEntry(SiftRole.Holder, RoleValue.Subject(_observer)),
                    new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(_fact))),
                new[] { ObservableClause.DirectSubject(_observer) },
                specificity: 2,
                bonusScore: 0u,
                dedupKey: $"probe|{Id.Value}");
        }
    }

    private sealed class DirectArcProbePattern : ISiftPattern
    {
        private readonly ThreadBindings _bindings;
        private readonly ObservableClause[] _clauses;
        private readonly uint _baseWeight;
        private readonly int _specificity;
        private bool _emitted;

        public PatternId Id { get; }
        public uint Version => 1u;
        public uint BaseWeight => _baseWeight;

        public DirectArcProbePattern(
            PatternId id,
            ThreadBindings bindings,
            ObservableClause[] clauses,
            uint salience,
            int specificity = 2)
        {
            Id = id;
            _bindings = bindings;
            _clauses = clauses;
            _baseWeight = salience;
            _specificity = specificity;
        }

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            if (commit.Revision < 1UL || _emitted) return;
            _emitted = true;
            context.CompleteThread(
                Id,
                Version,
                _baseWeight,
                commit.Revision,
                commit.Revision,
                new[] { commit.Revision },
                _bindings,
                _clauses,
                specificity: _specificity,
                bonusScore: 0u,
                dedupKey: $"direct_probe|{Id.Value}");
        }
    }
}
