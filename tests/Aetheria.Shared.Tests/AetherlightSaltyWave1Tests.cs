using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using CultMath;
using GameCult.Caching;
using Xunit;
using static CultMath.math;
using int2 = CultMath.int2;

public sealed class AetherlightSaltyWave1Tests : IDisposable
{
    static AetherlightSaltyWave1Tests()
    {
        AetherlightBindingTests.InitNativeResolver();
    }

    private readonly TempDirectory _temp = new TempDirectory("aetheria-salty-w1-");
    private string Root => _temp.Path;
    private string CatalogPath => Path.Combine(Root, "Aetheria.cc");
    private string RunPath => Path.Combine(Root, "run.cc");

    public void Dispose() => _temp.Dispose();

    private sealed class RunFixture : IDisposable
    {
        public CultCache Cache;
        public Galaxy Galaxy;
        public ItemManager Items;
        public Faction FreewayFaction;
        public Faction HarborFaction;
        public Faction SyndicateFaction;
        public HullData SkiffHull;

        public void Dispose()
        {
            Cache?.Dispose();
        }
    }

    private RunFixture BuildFixture()
    {
        var shape = new Shape(4, 4);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;

        using (var setup = AetheriaStores.Open(CatalogPath, catalogWritable: true, registry: TestCatalog.Registry()))
        {
            setup.Commit(batch =>
            {
                batch.Upsert(new VerseGrammar { Revision = 1 });
                batch.Upsert(new Faction { Name = "Freeway Guild", ShortName = "FWG" });
                batch.Upsert(new Faction { Name = "Harbor Authority", ShortName = "HBA" });
                batch.Upsert(new Faction { Name = "Syndicate Exchange", ShortName = "SYN" });
                batch.Upsert(new HullData
                {
                    Name = "Skiff",
                    HullType = HullType.Ship,
                    Shape = shape,
                    Durability = 100,
                    Mass = 100,
                });
            });
        }

        var cache = AetheriaStores.Open(CatalogPath, RunPath, registry: TestCatalog.Registry());
        var factions = cache.GetAll<Faction>().OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        var freeway = factions.Single(f => f.Name == "Freeway Guild");
        var harbor = factions.Single(f => f.Name == "Harbor Authority");
        var syndicate = factions.Single(f => f.Name == "Syndicate Exchange");
        var skiffHull = cache.GetByName<HullData>("Skiff");

        var savedGame = new SavedGame
        {
            InfluenceScale = 1f,
            Factions = new[] { cache.RefOf(freeway), cache.RefOf(harbor), cache.RefOf(syndicate) },
            Relationships = new[] { FactionRelationship.Neutral, FactionRelationship.Neutral, FactionRelationship.Neutral },
            HomeZones = new Dictionary<int, int> { { 0, 0 }, { 1, 0 }, { 2, 1 } },
            BossZones = new Dictionary<int, int>(),
            DiscoveredZones = new[] { 0, 1 },
            VisitedZones = new[] { 0, 1 },
            ActionBarBindings = Array.Empty<SavedActionBarBinding>(),
            Exit = -1,
            Seed = 99u,
        };

        var savedZones = new[]
        {
            new SavedZone
            {
                Name = "Outer Rim",
                Position = float2(0, 0),
                AdjacentZones = new[] { 1 },
                Factions = new[] { 0, 1 },
                Owner = 0,
                Contents = new ZonePack(),
            },
            new SavedZone
            {
                Name = "Harbor Anchor",
                Position = float2(10, 0),
                AdjacentZones = new[] { 0 },
                Factions = new[] { 2 },
                Owner = 2,
                Contents = new ZonePack(),
            },
        };

        RunSave.Commit(cache, savedGame, savedZones, new ProvenanceLedger());
        var galaxy = new Galaxy(cache, cache.GetGlobal<SavedGame>(), _ => { });
        var items = new ItemManager(1u, cache, RunSave.Lots(cache), TestCatalog.TestSettings(), _ => { });

        return new RunFixture
        {
            Cache = cache,
            Galaxy = galaxy,
            Items = items,
            FreewayFaction = freeway,
            HarborFaction = harbor,
            SyndicateFaction = syndicate,
            SkiffHull = skiffHull,
        };
    }

    [Fact]
    public void P0_1_FlushPendingNarrativeOutcomes_PreservesRemainingItemsOnMidLoopThrow()
    {
        using var f = BuildFixture();
        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("pilotA", "Pilot A", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("pilotB", "Pilot B", f.HarborFaction, zoneIndex: 0),
            });

        SubjectId pilotA = host.LookupPilot("pilotA");
        SubjectId pilotB = host.LookupPilot("pilotB");

        host.SubmitPlay(NarrativeCommand.CreateCommitment(
            pilotA,
            pilotB,
            CommitmentKind.Obligation,
            new FictionalMinutes(10),
            null,
            Array.Empty<BoundPrecondition>(),
            new Statement("Deliver fuel reserve.")));
        host.AdvanceTime(15u);

        WovenContractOffer offerA = Assert.Single(host.QueryContracts(pilotA));
        WovenContractOffer offerB = Assert.Single(host.QueryContracts(pilotB));
        Assert.NotNull(offerA.Action);
        Assert.NotNull(offerB.Action);

        SubmitReceipt rA = host.ExecuteAction(pilotA, offerA.Action, host.HeadRevision);
        SubmitReceipt rB = host.ExecuteAction(pilotB, offerB.Action, host.HeadRevision);

        // Pre-declare colliding reputation key for item 0 so item 0 throws PatchRejected during flush.
        host.DeclareClaimedReputation(
            pilotA,
            ReputationAspect.Capability,
            $"act-{offerA.Action.AffordanceKind.Value}-{rA.ResultingRevision}",
            "Collision",
            new Statement("Pre-existing eventRef."));

        var ex = Assert.Throws<AetherlightException>(() => host.FlushPendingNarrativeOutcomes());
        Assert.Equal(AlStatus.PatchRejected, ex.Status);

        // Queue MUST NOT have been wiped upfront: CaptureRunState still refuses, and item 1 is still pending.
        Assert.Throws<InvalidOperationException>(() => host.CaptureRunState());
        var expectedBKey = new ImportKey(
            "aetheria.reputation",
            $"{pilotB.Value:D}/cap/act-{offerB.Action.AffordanceKind.Value}-{rB.ResultingRevision}");
        Assert.Null(host.LookupImportKey(expectedBKey).Found);

        // Retire pilotA so item 0 is skipped cleanly on retry; item 1 MUST flush and succeed.
        host.RetirePilot(pilotA);
        host.FlushPendingNarrativeOutcomes();

        Assert.IsType<ImportKeyTarget.FactTarget>(host.LookupImportKey(expectedBKey).Found);
        Assert.NotEmpty(host.CaptureRunState().JournalBytes);
    }

    [Fact]
    public void P0_1_ShareDiplomaticFact_PreventsSelfSabotage_UnverifiedPunishment_OrphanChannel_DeadLetter_And4uStarvation()
    {
        using var f = BuildFixture();
        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("sender", "Kael", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("vex", "Vex", f.HarborFaction, zoneIndex: 0, office: new OfficeName("harbor_master")),
                new RunPilotSeed("bystander", "Mira", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("retired_pilot", "Ghost", f.FreewayFaction, zoneIndex: 0),
            },
            resources: new[] { "Harbor Berth", "Rival Vault" });

        SubjectId sender = host.LookupPilot("sender");
        SubjectId vex = host.LookupPilot("vex");
        SubjectId bystander = host.LookupPilot("bystander");
        SubjectId retiredPilot = host.LookupPilot("retired_pilot");
        SubjectId harborInst = host.LookupFaction(f.Cache, f.HarborFaction);
        EntityId berth = host.LookupResource("Harbor Berth");
        EntityId rivalVault = host.LookupResource("Rival Vault");

        host.SubmitPlay(NarrativeCommand.BindDependency(vex, DependencyTarget.Resource(berth)));
        host.SubmitPlay(NarrativeCommand.BindDependency(harborInst, DependencyTarget.Resource(rivalVault)));

        // 1. Preconditions checked BEFORE creating pair channel & no dead-letter true on retired recipient.
        EntityId rumorAboutVex = host.DeclareScandalFact(
            sender,
            vex,
            "rumor-doubted",
            "Doubted Rumor",
            new Statement("Unverified dock whisper."),
            deliverTo: new[] { sender },
            confidence: Confidence.Doubted);

        host.RetirePilot(retiredPilot);
        ulong revBeforeRetired = host.HeadRevision;
        Assert.False(host.ShareDiplomaticFact(sender, rumorAboutVex, retiredPilot));
        Assert.Equal(revBeforeRetired, host.HeadRevision);

        ulong revBeforeUnheld = host.HeadRevision;
        Assert.False(host.ShareDiplomaticFact(bystander, rumorAboutVex, harborInst));
        Assert.Equal(revBeforeUnheld, host.HeadRevision);

        // 2. Self-sabotage guard: scandal implicating harborInst shared with harborInst must NOT hurt harborInst.
        EntityId canonicalAboutHarbor = DeclareCanonicalRecord(
            host,
            $"scandal:audit-self:about:{harborInst.Value:D}",
            "Self Audit",
            "Audit flagged Harbor Authority.",
            new[] { sender });

        Assert.Throws<ArgumentException>(() => host.ReportExposedIntel(sender, canonicalAboutHarbor, harborInst));
        Assert.True(host.ShareDiplomaticFact(sender, canonicalAboutHarbor, harborInst));
        host.FlushPendingNarrativeOutcomes();
        Assert.Single(host.Observer.GetKnowledge(harborInst).Dependencies);
        Assert.Contains(host.Observer.GetKnowledge(harborInst).Knowledge, k => k.Fact == canonicalAboutHarbor);

        // 3. Unverified Claimed/Doubted rumors via ShareDiplomaticFact OR Doubted via ReportExposedIntel must NOT punish.
        Assert.True(host.ShareDiplomaticFact(sender, rumorAboutVex, harborInst));
        host.FlushPendingNarrativeOutcomes();
        Assert.Single(host.Observer.GetKnowledge(vex).OfficesHeld);
        Assert.Single(host.Observer.GetKnowledge(vex).Dependencies);

        EntityId believedClaimAboutVex = host.DeclareScandalFact(
            sender,
            vex,
            "rumor-believed",
            "Believed Claim",
            new Statement("Unverified claim shared diplomatically."),
            deliverTo: new[] { sender },
            confidence: Confidence.Believed);
        Assert.True(host.ShareDiplomaticFact(sender, believedClaimAboutVex, harborInst));
        host.FlushPendingNarrativeOutcomes();
        Assert.Single(host.Observer.GetKnowledge(vex).OfficesHeld);
        Assert.Single(host.Observer.GetKnowledge(vex).Dependencies);

        EntityId directDoubted = host.DeclareScandalFact(
            sender,
            vex,
            "direct-doubted",
            "Direct Doubted",
            new Statement("Doubted accusation."),
            deliverTo: new[] { sender },
            confidence: Confidence.Doubted);
        host.ReportExposedIntel(sender, directDoubted, harborInst, channelId: null);
        host.FlushPendingNarrativeOutcomes();
        Assert.Single(host.Observer.GetKnowledge(vex).OfficesHeld);
        Assert.Single(host.Observer.GetKnowledge(vex).Dependencies);

        // 4. Pre-existing 4u pressure must NOT starve Stage 4 of BlownCoverCareerRuinPattern when verified fact is shared!
        Assert.False(host.PatternCounts.ContainsKey(StarterPatternIds.BlownCoverCareerRuin));
        host.SubmitPlay(NarrativeCommand.AdvancePressure(PressureSource.Subject(sender), vex, 4u));
        Assert.Equal(4u, host.GetPressure(vex, PressureSourceKey.FromWire(PressureSource.Subject(sender))));

        EntityId canonicalAboutVex = DeclareCanonicalRecord(
            host,
            $"scandal:verified-leak:about:{vex.Value:D}",
            "Verified Leak",
            "Verified customs manifest forgery.",
            new[] { sender, vex });

        Assert.True(host.ShareDiplomaticFact(sender, canonicalAboutVex, harborInst));
        host.FlushPendingNarrativeOutcomes();

        Assert.Empty(host.Observer.GetKnowledge(vex).OfficesHeld);
        Assert.Empty(host.Observer.GetKnowledge(vex).Dependencies);
        Assert.Equal(6u, host.GetPressure(vex, PressureSourceKey.FromWire(PressureSource.Subject(sender))));
        Assert.True(host.PatternCounts.TryGetValue(StarterPatternIds.BlownCoverCareerRuin, out uint bcCount) && bcCount >= 1u);
        Assert.Contains(
            host.CaptureSifterSnapshot().RankedThreads,
            a => a.PatternId == StarterPatternIds.BlownCoverCareerRuin
                && a.Bindings.TryGetEntity(SiftRole.Fact, out EntityId fId)
                && fId == canonicalAboutVex);
    }

    [Fact]
    public void P0_2_DiplomaticChannels_RejectHijack_TrackMutations_RefreshBroadcast_AndPruneRetired()
    {
        using var f = BuildFixture();
        EntityId savedPair;
        EntityId savedBroadcast;
        SubjectId a;
        SubjectId b;
        SubjectId c;
        SubjectId eve;

        using (var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("a", "Alpha", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("b", "Beta", f.HarborFaction, zoneIndex: 0),
                new RunPilotSeed("c", "Gamma", f.SyndicateFaction, zoneIndex: 1),
                new RunPilotSeed("eve", "Eve", f.SyndicateFaction, zoneIndex: 0),
            }))
        {
            a = host.LookupPilot("a");
            b = host.LookupPilot("b");
            c = host.LookupPilot("c");
            eve = host.LookupPilot("eve");

            // Reject a == b.
            Assert.Throws<ArgumentException>(() => host.EnsureDiplomaticPairChannel(a, a));

            (SubjectId first, SubjectId second) = a.Value.CompareTo(b.Value) <= 0 ? (a, b) : (b, a);
            string pairLabel = $"dip:{first.Value:N}:{second.Value:N}";

            // Spoofed pair channel with eavesdropper eve (uncontrolled) and controlled pair channel must NOT be indexed.
            SubmitReceipt spoofEavesdrop = host.SubmitPlay(NarrativeCommand.DeclareChannel(
                new DraftHandle("spoof_eve"),
                pairLabel,
                ChannelReach.Subjects(new[] { first, second, eve }),
                controller: null));
            EntityId spoofEavesdropId = ExtractChannelId(host, spoofEavesdrop.ResultingRevision);

            SubmitReceipt spoofControlled = host.SubmitPlay(NarrativeCommand.DeclareChannel(
                new DraftHandle("spoof_ctrl"),
                pairLabel,
                ChannelReach.Subjects(new[] { first, second }),
                controller: eve));
            EntityId spoofControlledId = ExtractChannelId(host, spoofControlled.ResultingRevision);

            EntityId realPair = host.EnsureDiplomaticPairChannel(a, b);
            Assert.NotEqual(spoofEavesdropId, realPair);
            Assert.NotEqual(spoofControlledId, realPair);

            // Sharing over realPair must NOT leak to eve.
            EntityId secretFact = DeclareCanonicalRecord(host, "secret:pair:1", "Secret", "Confidential note.", new[] { a });
            Assert.True(host.ShareDiplomaticFact(a, secretFact, b));
            Assert.Contains(host.Observer.GetKnowledge(b).Knowledge, k => k.Fact == secretFact);
            Assert.DoesNotContain(host.Observer.GetKnowledge(eve).Knowledge, k => k.Fact == secretFact);

            // Mutating realPair reach via SetChannelReach to add eve evicts it from index -> Ensure allocates a fresh clean channel.
            host.SubmitPlay(NarrativeCommand.SetChannelReach(realPair, ChannelReach.Subjects(new[] { first, second, eve })));
            EntityId freshPair = host.EnsureDiplomaticPairChannel(a, b);
            Assert.NotEqual(realPair, freshPair);
            savedPair = freshPair;

            // Place channel mutation via SetChannelReach updates _channelsByPlace coherently.
            EntityId zone0 = host.LookupZonePlace(0);
            EntityId zone1 = host.LookupZonePlace(1);
            EntityId origZone0Chan = host.LookupZoneChannel(0);
            SubmitReceipt customPlaceChan = host.SubmitPlay(NarrativeCommand.DeclareChannel(
                new DraftHandle("temp_z0"),
                "Temp Zone0",
                ChannelReach.Place(zone0)));
            EntityId customPlaceChanId = ExtractChannelId(host, customPlaceChan.ResultingRevision);
            Assert.Equal(customPlaceChanId, host.LookupZoneChannel(0));

            host.SubmitPlay(NarrativeCommand.SetChannelReach(customPlaceChanId, ChannelReach.Place(zone1)));
            Assert.Equal(customPlaceChanId, host.LookupZoneChannel(1));
            Assert.Equal(origZone0Chan, host.LookupZoneChannel(0));

            // Spoofed controlled "dip:broadcast" must NOT hijack broadcast channel.
            SubmitReceipt spoofBc = host.SubmitPlay(NarrativeCommand.DeclareChannel(
                new DraftHandle("spoof_bc"),
                "dip:broadcast",
                ChannelReach.Subjects(new[] { a, b, eve }),
                controller: eve));
            EntityId spoofBcId = ExtractChannelId(host, spoofBc.ResultingRevision);

            EntityId bc = host.EnsureDiplomaticBroadcastChannel(new[] { a, b });
            Assert.NotEqual(spoofBcId, bc);

            // Calling again with identical members emits 0 new commits.
            ulong revSameBc = host.HeadRevision;
            Assert.Equal(bc, host.EnsureDiplomaticBroadcastChannel(new[] { b, a }));
            Assert.Equal(revSameBc, host.HeadRevision);

            // Adding faction c refreshes broadcast membership via SetChannelReach so c receives traffic.
            EntityId bcExpanded = host.EnsureDiplomaticBroadcastChannel(new[] { a, b, c });
            Assert.Equal(bc, bcExpanded);
            EntityId bcFact = DeclareCanonicalRecord(host, "broadcast:1", "Bulletin", "All-factions bulletin.", new[] { a });
            host.SubmitPlay(NarrativeCommand.CommunicateFact(a, bcFact, Audience.Channel(bcExpanded)));
            Assert.Contains(host.Observer.GetKnowledge(c).Knowledge, k => k.Fact == bcFact);

            // Retiring c prunes pair channel and removes c from broadcast channel.
            host.EnsureDiplomaticPairChannel(a, c);
            host.RetirePilot(c);
            Assert.Throws<InvalidOperationException>(() => host.EnsureDiplomaticPairChannel(a, c));
            savedBroadcast = bcExpanded;

            // Save run state for reload parity verification.
            var savedGame = f.Cache.GetGlobal<SavedGame>();
            var savedZones = savedGame.Zones.Select(z => f.Cache.Get(z)).ToArray();
            RunSave.Commit(f.Cache, savedGame, savedZones, f.Items.Lots, host.CaptureRunState());
        }

        // Reload must rebuild verified diplomatic indices without being hijacked by spoofed channels in journal history.
        using (var cache2 = AetheriaStores.Open(CatalogPath, RunPath, registry: TestCatalog.Registry()))
        {
            using var reloaded = AetherlightRunHost.Load(cache2);
            ulong revAfterLoad = reloaded.HeadRevision;
            Assert.Equal(savedPair, reloaded.EnsureDiplomaticPairChannel(b, a));
            Assert.Equal(savedBroadcast, reloaded.EnsureDiplomaticBroadcastChannel(new[] { a, b }));
            Assert.Equal(revAfterLoad, reloaded.HeadRevision);
        }
    }

    [Fact]
    public void P0_3_SeenBeatLedger_CooldownOnlyDoesNotPoisonOncePerThreadAcrossSaveLoad()
    {
        var obs = new SubjectId(new Guid("10000000-0000-0000-0000-000000000011"));
        var anchor = new SubjectId(new Guid("20000000-0000-0000-0000-000000000022"));
        var threadId = new ThreadId(42UL, 0UL, 0UL, 0UL);
        var coolStory = new StoryletId("cool_chatter");
        var onceStoryA = new StoryletId("once_story_a");
        var onceStoryB = new StoryletId("once_story_b");

        var ledger = new SeenBeatLedger();
        ledger.MarkDelivered(
            obs,
            coolStory,
            threadId,
            anchor,
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.CooldownOnly,
            new FictionalMinutes(100UL),
            1UL);

        // CooldownOnly delivery MUST NOT poison OncePerThread storylets on (obs, threadId, surface).
        Assert.True(ledger.IsEligible(
            obs,
            onceStoryA,
            threadId,
            anchor,
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.OncePerThread,
            0UL,
            new FictionalMinutes(100UL)));

        // Survives lossless save/load roundtrip through AetherlightRunState.
        var saved = AetherlightRunState.FromSeenBeatRecords(
            new byte[] { 1, 2, 3 },
            1UL,
            "sha256:test",
            ledger.CaptureRecords());
        SeenBeatLedger restored = SeenBeatLedger.FromRecords(saved.ToSeenBeatRecords());

        Assert.True(restored.IsEligible(
            obs,
            onceStoryA,
            threadId,
            anchor,
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.OncePerThread,
            0UL,
            new FictionalMinutes(100UL)));

        // Delivering OncePerThread storyA DOES suppress OncePerThread storyB on the same (obs, threadId, surface).
        restored.MarkDelivered(
            obs,
            onceStoryA,
            threadId,
            anchor,
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.OncePerThread,
            new FictionalMinutes(105UL),
            2UL);

        Assert.False(restored.IsEligible(
            obs,
            onceStoryB,
            threadId,
            anchor,
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.OncePerThread,
            0UL,
            new FictionalMinutes(500UL)));
    }

    [Fact]
    public void P1_4_TryGetFactStanding_ReturnsCanonicalRuledConfidenceAndObserverSpecificBelief()
    {
        using var f = BuildFixture();
        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("alice", "Alice", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("bob", "Bob", f.HarborFaction, zoneIndex: 0),
                new RunPilotSeed("charlie", "Charlie", f.SyndicateFaction, zoneIndex: 1),
            });

        SubjectId alice = host.LookupPilot("alice");
        SubjectId bob = host.LookupPilot("bob");
        SubjectId charlie = host.LookupPilot("charlie");

        EntityId canonFact = DeclareCanonicalRecord(host, "canon:1", "Canon", "Verified shipment.", new[] { alice });

        SubmitReceipt ruledReceipt = host.SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
        {
            new FactBatchItem(
                "Ruled Law",
                new Statement("Dock tariff ruling."),
                FactBatchStanding.Ruled,
                Confidence.Believed,
                key: FactKey.EconomyRecord("ruled:1"),
                deliverTo: new[] { alice }),
        }));
        EntityId ruledFact = ExtractFactId(host, ruledReceipt.ResultingRevision);

        // Canonical & Ruled return Confidence.Certain when observer is omitted (never null!).
        Assert.True(host.TryGetFactStanding(canonFact, null, out FactStandingView canonStanding, out SubjectId? canonAuthor, out Confidence? canonConf, out string canonKey));
        Assert.IsType<FactStandingView.CanonicalStanding>(canonStanding);
        Assert.Null(canonAuthor);
        Assert.Equal(Confidence.Certain, canonConf);
        Assert.Equal("canon:1", canonKey);

        Assert.True(host.TryGetFactStanding(ruledFact, null, out FactStandingView ruledStanding, out SubjectId? ruledAuthor, out Confidence? ruledConf, out _));
        Assert.IsType<FactStandingView.RuledStanding>(ruledStanding);
        Assert.Null(ruledAuthor);
        Assert.Equal(Confidence.Certain, ruledConf);

        // Observer-specific belief on Ruled fact reflects alice's Believed confidence and charlie's null (unheld).
        Assert.True(host.TryGetFactStanding(ruledFact, out _, out Confidence? aliceRuledConf, out _, observer: alice));
        Assert.Equal(Confidence.Believed, aliceRuledConf);
        Assert.True(host.TryGetFactStanding(ruledFact, out _, out Confidence? charlieRuledConf, out _, observer: charlie));
        Assert.Null(charlieRuledConf);

        // Claimed fact: alice authors at Doubted, tells bob (bob believes at Believed), alice forgets -> bob still Believed!
        EntityId claimedFact = host.DeclareScandalFact(
            alice,
            charlie,
            "rumor-1",
            "Rumor",
            new Statement("Charlie cut corners."),
            deliverTo: new[] { alice },
            confidence: Confidence.Doubted);
        host.SubmitPlay(NarrativeCommand.CommunicateFact(alice, claimedFact, Audience.Colocated));

        Assert.True(host.TryGetFactStanding(claimedFact, out SubjectId? claimedAuthor, out Confidence? aliceConf, out _, observer: alice));
        Assert.Equal(alice, claimedAuthor);
        Assert.Equal(Confidence.Doubted, aliceConf);

        Assert.True(host.TryGetFactStanding(claimedFact, out _, out Confidence? bobConf, out _, observer: bob));
        Assert.Equal(Confidence.Believed, bobConf);

        Assert.True(host.TryGetFactStanding(claimedFact, out _, out Confidence? charlieConf, out _, observer: charlie));
        Assert.Null(charlieConf);

        host.SubmitPlay(NarrativeCommand.ForgetKnowledge(alice, claimedFact));
        Assert.True(host.TryGetFactStanding(claimedFact, out _, out Confidence? aliceAfterForget, out _, observer: alice));
        Assert.Null(aliceAfterForget);
        Assert.True(host.TryGetFactStanding(claimedFact, out _, out Confidence? bobAfterForget, out _, observer: bob));
        Assert.Equal(Confidence.Believed, bobAfterForget);
    }

    [Fact]
    public void P1_5_BountyAboutParsing_KeyLengthGuard_GeneralizedEconomyTag_AndParameterizedDispossessionProse()
    {
        Guid g = new Guid("11111111-2222-3333-4444-55555555abcd");
        Assert.True(ParsedFactKey.TryParseAboutSubject($"bounty:hunt-7:about:{g:D}", out string kind, out SubjectId parsed));
        Assert.Equal("bounty", kind);
        Assert.Equal(new SubjectId(g), parsed);
        Assert.False(ParsedFactKey.TryParseAboutSubject($"bounty::about:{g:D}", out _));
        Assert.False(ParsedFactKey.TryParseAboutSubject($"bounty:   :about:{g:D}", out _));
        Assert.False(ParsedFactKey.TryParseAboutSubject($"bounty:{new string('x', 151)}:about:{g:D}", out _));
        Assert.False(ParsedFactKey.TryParseAboutSubject($"bounty:hunt-7:about:{g.ToString("D").ToUpperInvariant()}", out _));

        // Economy tag parser generalizes beyond "econ-Shortage:".
        Assert.True(ParsedFactKey.TryParseEconomyTargetTag($"econ-Tariff:{g:D}", out SubjectId tagged));
        Assert.Equal(new SubjectId(g), tagged);
        Assert.True(ParsedFactKey.TryParseEconomyTargetTag($"econ-Shortage:{g:D}", out SubjectId taggedShortage));
        Assert.Equal(new SubjectId(g), taggedShortage);
        Assert.False(ParsedFactKey.TryParseEconomyTargetTag($"econ-:{g:D}", out _));
        Assert.False(ParsedFactKey.TryParseEconomyTargetTag($"other-Tariff:{g:D}", out _));

        // Live host: oversized bounty tag refused upfront; valid bounty triggers DangerousKnowledgeLeverage on office-holder.
        using var f = BuildFixture();
        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("issuer", "Issuer", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("target", "Vex", f.HarborFaction, zoneIndex: 0, office: new OfficeName("harbor_master")),
                new RunPilotSeed("broker", "Broker", f.SyndicateFaction, zoneIndex: 0),
            },
            resources: new[] { "Iron Ore" });

        SubjectId issuer = host.LookupPilot("issuer");
        SubjectId target = host.LookupPilot("target");
        SubjectId broker = host.LookupPilot("broker");
        SubjectId harborInst = host.LookupFaction(f.Cache, f.HarborFaction);
        EntityId ironOre = host.LookupResource("Iron Ore");

        Assert.Throws<ArgumentException>(() => host.DeclareBountyAnnouncement(
            issuer,
            target,
            new string('b', 151),
            500L,
            "Too long tag",
            new[] { issuer }));

        EntityId bountyFact = host.DeclareBountyAnnouncement(
            issuer,
            target,
            "raider-9",
            500L,
            "Smuggled ore",
            new[] { issuer, broker });

        Assert.True(host.PatternCounts.TryGetValue(StarterPatternIds.DangerousKnowledgeLeverage, out uint levCount) && levCount >= 1u);

        // Non-apartment resource ("Iron Ore") renders accurately across ALL 5 voices of bc_dispossess_hail_* without "apartment".
        host.SubmitPlay(NarrativeCommand.BindDependency(target, DependencyTarget.Resource(ironOre)));
        host.SubmitPlay(NarrativeCommand.AcquireKnowledge(target, bountyFact, AuthoredSource.Witnessed, Confidence.Believed));
        host.ReportExposedIntel(issuer, bountyFact, harborInst, channelId: null);
        host.FlushPendingNarrativeOutcomes();

        foreach (FactionVoiceTag voice in Enum.GetValues(typeof(FactionVoiceTag)))
        {
            IReadOnlyList<WovenBeat> beats = host.WeaveFor(
                target,
                DeliverySurface.InterceptHail,
                new WeaverContext(voiceOverride: voice));
            WovenBeat beat = Assert.Single(beats, b => b.CausalReceipt.PatternId == StarterPatternIds.BlownCoverCareerRuin);
            Assert.StartsWith("bc_dispossess_hail_", beat.StoryletId.Value, StringComparison.Ordinal);
            Assert.Contains("Iron Ore", beat.FormattedText, StringComparison.Ordinal);
            Assert.DoesNotContain("apartment", beat.FormattedText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("eviction", beat.Title, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void P1_6_MultiSourceSqueezeSurvivesResolvePressure_AndArmsOrderIndependentlyWithGeneralizedEconomyTag()
    {
        var cellKey = new ImportKey("aetheria.installation", "sq-cell");
        var targetKey = new ImportKey("aetheria.npc", "sq-target");
        var aggAKey = new ImportKey("aetheria.npc", "sq-agg-a");
        var aggBKey = new ImportKey("aetheria.npc", "sq-agg-b");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Squeeze Edge World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("cell"), "Cell", key: PlaceKey.Installation("sq-cell")),
                GenesisDeclaration.Place(new DraftHandle("depot"), "Depot"),
                GenesisDeclaration.Route(
                    new DraftHandle("r1"),
                    "Lane",
                    Ref<EntityId>.Draft(new DraftHandle("cell")),
                    Ref<EntityId>.Draft(new DraftHandle("depot")),
                    AccessKind.Public,
                    1),
                GenesisDeclaration.Subject(new DraftHandle("target"), "Target", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("cell")), importKey: targetKey),
                GenesisDeclaration.Subject(new DraftHandle("aggA"), "Agg A", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("cell")), importKey: aggAKey),
                GenesisDeclaration.Subject(new DraftHandle("aggB"), "Agg B", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("cell")), importKey: aggBKey),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        EntityId cell = ((ImportKeyTarget.PlaceTarget)bridge.LookupImportKey(cellKey).Found).Id;
        SubjectId target = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(targetKey).Found).Id;
        SubjectId aggA = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(aggAKey).Found).Id;
        SubjectId aggB = ((ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(aggBKey).Found).Id;
        EdgeId route = ((CommitEffect.WorldCreatedEffect)bridge.PullDeltas(0, 1).Commits[0].Effect).Resolved.Routes[0].EdgeId;

        ulong rev = 0UL;
        // 1. Pressure arrives BEFORE economy fact (both aggA=2 and aggB=2 -> total 4).
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(aggA), target, 2u));
        bridge.Submit(rev++, NarrativeCommand.AdvancePressure(PressureSource.Subject(aggB), target, 2u));
        sifter.Drain(bridge);

        // 2. Generalized Ruled economy fact ("econ-Tariff:<target>") arrives AFTER pressure -> must arm order-independently!
        bridge.Submit(rev++, NarrativeCommand.DeclareFactsBatch(new[]
        {
            new FactBatchItem(
                $"econ-Tariff:{target.Value:D}",
                new Statement("Port tariff doubled."),
                FactBatchStanding.Ruled,
                Confidence.Certain,
                key: FactKey.EconomyRecord("tariff-1"),
                witnessAt: cell),
        }));
        sifter.Drain(bridge);

        // 3. Resolve aggA's pressure -> remaining total is 2 (>= threshold 2) -> squeeze partial MUST stay alive!
        bridge.Submit(rev++, NarrativeCommand.ResolvePressure(PressureSource.Subject(aggA), target));
        sifter.Drain(bridge);
        Assert.Equal(2UL, sifter.Projection.GetTotalPressure(target));

        // 4. Close route -> PredatorySqueezeEscalation completes with NO extra AdvancePressureOp!
        bridge.Submit(rev++, NarrativeCommand.SetRouteOpen(route, open: false));
        sifter.Drain(bridge);

        Assert.True(sifter.PatternCounts.TryGetValue(StarterPatternIds.PredatorySqueezeEscalation, out uint count));
        Assert.Equal(1u, count);
    }

    [Fact]
    public void P1_6_DangerousKnowledgeLeverage_SeedsAtGenesis_AndIgnoresRetiredInstitutionOffices()
    {
        // Part A: Genesis-seeded knowledge + office -> DangerousKnowledgeLeverage completes on rev 1 with AnchorRevision=0.
        var instKey = new ImportKey("aetheria.inst", "lev-gen-inst");
        var holderKey = new ImportKey("aetheria.npc", "lev-gen-holder");
        var impKey = new ImportKey("aetheria.npc", "lev-gen-imp");

        var genesisA = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Genesis Leverage World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("lev-gen-st")),
                GenesisDeclaration.Subject(new DraftHandle("inst"), "Guild", SubjectKind.Institution, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: instKey),
                GenesisDeclaration.Subject(new DraftHandle("holder"), "Holder", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: holderKey),
                GenesisDeclaration.Subject(new DraftHandle("imp"), "Implicated", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: impKey),
                GenesisDeclaration.Fact(
                    new DraftHandle("secret0"),
                    "Genesis Secret",
                    new Statement("Secret forged ledger."),
                    GenesisFactStanding.Claimed(Ref<SubjectId>.Draft(new DraftHandle("imp"))),
                    FactKey.EconomyRecord("gen-secret")),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("chair"),
                    new[] { new AuthorityKindName("chair_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("chair"),
                    Ref<SubjectId>.Draft(new DraftHandle("imp"))),
                GenesisOp.AcquireKnowledge(
                    Ref<SubjectId>.Draft(new DraftHandle("holder")),
                    Ref<EntityId>.Draft(new DraftHandle("secret0")),
                    AuthoredSource.Witnessed,
                    Confidence.Certain),
            });

        using (AetherlightSystemBridge bridgeA = AetherlightSystemBridge.Create(genesisA, out _))
        {
            bridgeA.Submit(0UL, NarrativeCommand.AdvanceTime(5u));
            var sifterA = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifterA.Drain(bridgeA);

            DetectedArc levArc = Assert.Single(sifterA.GetRankedThreads(), a => a.PatternId == StarterPatternIds.DangerousKnowledgeLeverage);
            Assert.Equal(0UL, levArc.AnchorRevision);
        }

        // Part B: Retired institution's office MUST NOT count as live leverage.
        var deadInstKey = new ImportKey("aetheria.inst", "lev-dead-inst");
        var genesisB = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Dead Institution Leverage World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("lev-dead-st")),
                GenesisDeclaration.Subject(new DraftHandle("inst"), "Dead Guild", SubjectKind.Institution, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: deadInstKey),
                GenesisDeclaration.Subject(new DraftHandle("holder"), "Holder", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: holderKey),
                GenesisDeclaration.Subject(new DraftHandle("imp"), "Implicated", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("station")), importKey: impKey),
            },
            operations: new[]
            {
                GenesisOp.OpenOffice(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("chair"),
                    new[] { new AuthorityKindName("chair_auth") }),
                GenesisOp.InstallIncumbent(
                    Ref<SubjectId>.Draft(new DraftHandle("inst")),
                    new OfficeName("chair"),
                    Ref<SubjectId>.Draft(new DraftHandle("imp"))),
            });

        using (AetherlightSystemBridge bridgeB = AetherlightSystemBridge.Create(genesisB, out _))
        {
            SubjectId deadInst = ((ImportKeyTarget.SubjectTarget)bridgeB.LookupImportKey(deadInstKey).Found).Id;
            SubjectId holder = ((ImportKeyTarget.SubjectTarget)bridgeB.LookupImportKey(holderKey).Found).Id;
            SubjectId imp = ((ImportKeyTarget.SubjectTarget)bridgeB.LookupImportKey(impKey).Found).Id;

            ulong rev = 0UL;
            bridgeB.Submit(rev++, NarrativeCommand.RetireSubject(deadInst));
            bridgeB.Submit(rev++, NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Post-Death Secret",
                    new Statement("Old scandal."),
                    FactBatchStanding.Claimed(imp),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord("dead-inst-secret"),
                    deliverTo: new[] { holder }),
            }));

            var sifterB = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
            sifterB.Drain(bridgeB);

            Assert.False(sifterB.Projection.HasLiveOfficeHeld(imp));
            Assert.False(sifterB.PatternCounts.ContainsKey(StarterPatternIds.DangerousKnowledgeLeverage));
        }
    }

    [Fact]
    public void P1_7_SifterBoundsEmittedKeysAndCounts_AndDeterministicallyRebuilds()
    {
        var worldId = new WorldId(new Guid("cccccccc-1111-2222-3333-444444444444"));
        var options = new SifterOptions(
            maxPoolSize: 8,
            maxIdleCommits: 50,
            maxCompletedThreads: 4,
            maxEmittedKeys: 10,
            maxSignatureCounts: 6,
            maxPatternCounts: 4);

        var deltas = new List<CommitDelta>(41)
        {
            new CommitDelta(
                0UL,
                worldId,
                "s0",
                "c0",
                new CommitEffect.WorldCreatedEffect(new PrincipalId("owner@example.test"), "Bound Test", new ResolvedPatch(null, null, null, null, null, null, null))),
        };
        for (ulong r = 1UL; r <= 40UL; r++)
        {
            deltas.Add(new CommitDelta(
                r,
                worldId,
                $"s{r}",
                $"c{r}",
                new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));
        }

        var sifter1 = new AetherlightDeltaSifter(new ISiftPattern[] { new BoundedBurstPattern() }, options);
        var sifter2 = new AetherlightDeltaSifter(new ISiftPattern[] { new BoundedBurstPattern() }, options);

        for (int i = 0; i < deltas.Count; i++)
        {
            sifter1.Fold(deltas[i]);
            sifter2.Fold(deltas[i]);
        }

        Assert.True(sifter1.EmittedKeyCount <= 10, $"Expected EmittedKeyCount <= 10, got {sifter1.EmittedKeyCount}.");
        Assert.True(sifter1.SignatureCounts.Count <= 6, $"Expected SignatureCounts.Count <= 6, got {sifter1.SignatureCounts.Count}.");
        Assert.True(sifter1.PatternCounts.Count <= 4, $"Expected PatternCounts.Count <= 4, got {sifter1.PatternCounts.Count}.");
        Assert.Equal(4, sifter1.Diagnostics.CompletedThreads);
        Assert.Equal(40L, sifter1.Diagnostics.CompletedTotal);

        SifterSnapshot snap1 = sifter1.CaptureSnapshot();
        SifterSnapshot snap2 = sifter2.CaptureSnapshot();
        Assert.Equal(snap1.RankedThreads.Count, snap2.RankedThreads.Count);
        for (int i = 0; i < snap1.RankedThreads.Count; i++)
        {
            Assert.Equal(snap1.RankedThreads[i].ThreadId, snap2.RankedThreads[i].ThreadId);
            Assert.Equal(snap1.RankedThreads[i].SalienceStu, snap2.RankedThreads[i].SalienceStu);
        }
    }

    [Fact]
    public void P1_7_NarrativeBindingExecuteAction_VerifiesSinglePassOfferAndRejectsTamperedOrSeenAction()
    {
        using var f = BuildFixture();
        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("debtor", "Debtor", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("creditor", "Creditor", f.HarborFaction, zoneIndex: 0),
            });

        SubjectId debtor = host.LookupPilot("debtor");
        SubjectId creditor = host.LookupPilot("creditor");

        host.SubmitPlay(NarrativeCommand.CreateCommitment(
            debtor,
            creditor,
            CommitmentKind.Obligation,
            new FictionalMinutes(10),
            null,
            Array.Empty<BoundPrecondition>(),
            new Statement("Deliver harbor manifest.")));
        host.AdvanceTime(15u);

        var binding = new AetheriaNarrativeBinding(debtor, host);
        WovenContractOffer offer = Assert.Single(binding.QueryContracts());
        Assert.NotNull(offer.Action);

        // Tampered speech MUST be refused without submitting.
        var tampered = new ProposedWeaverAction(
            offer.Action.Observer,
            offer.Action.ActionId,
            offer.Action.Label,
            offer.Action.AffordanceId,
            offer.Action.AffordanceKind,
            offer.Action.Bindings,
            offer.Action.ProposedEffects,
            offer.Action.RequiresOrderPayload,
            offer.Action.Commitment,
            new Statement("Tampered speech"),
            offer.Action.RenderPath);

        ulong revBeforeTamper = host.HeadRevision;
        Assert.Throws<InvalidOperationException>(() => binding.ExecuteAction(tampered, host.HeadRevision));
        Assert.Equal(revBeforeTamper, host.HeadRevision);

        // Genuine offered action succeeds via single-pass IsActionCurrentlyOffered.
        SubmitReceipt receipt = binding.ExecuteAction(offer.Action, host.HeadRevision);
        Assert.True(receipt.EventId.HasValue);

        // Once beat is marked delivered (OncePerThread), re-executing the same action MUST be refused as not offered.
        WovenBeat beat = Assert.Single(binding.QueryBeats(DeliverySurface.ContractBoard));
        host.MarkBeatDelivered(beat);
        Assert.Throws<InvalidOperationException>(() => binding.ExecuteAction(offer.Action, host.HeadRevision));
    }

    [Fact]
    public void Soul_P0_1_UpsertPartial_EvictingSolePartialOfSamePattern_NeverDetachesBucketOrLeaksCount()
    {
        var worldId = new WorldId(new Guid("dddddddd-1111-2222-3333-444444444444"));
        var s1 = new SubjectId(new Guid("dddddddd-0000-0000-0000-000000000001"));
        var s2 = new SubjectId(new Guid("dddddddd-0000-0000-0000-000000000002"));
        var s3 = new SubjectId(new Guid("dddddddd-0000-0000-0000-000000000003"));

        var probe = new SamePatternEvictionProbePattern(s1, s2, s3);
        var options = new SifterOptions(maxPoolSize: 1, maxIdleCommits: 5, maxCompletedThreads: 4);
        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { probe }, options);

        sifter.Fold(new CommitDelta(
            0UL,
            worldId,
            "s0",
            "c0",
            new CommitEffect.WorldCreatedEffect(new PrincipalId("owner@example.test"), "EvictTest", new ResolvedPatch(null, null, null, null, null, null, null))));

        // Rev 1: insert k1 (sole partial of probe pattern).
        sifter.Fold(new CommitDelta(1UL, worldId, "s1", "c1", new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));
        Assert.Equal(1, sifter.Diagnostics.LivePartials);
        Assert.Equal(0L, sifter.Diagnostics.EvictedPartials);

        // Rev 2: insert k2 -> evicts k1 (same PatternId!) -> k2 MUST live in attached bucket with zero phantom k1.
        sifter.Fold(new CommitDelta(2UL, worldId, "s2", "c2", new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));
        Assert.Equal(1, sifter.Diagnostics.LivePartials);
        Assert.Equal(1L, sifter.Diagnostics.EvictedPartials);
        Assert.True(probe.SawK2Attached);
        Assert.False(probe.SawK1Phantom);

        // Rev 3: insert k3 -> evicts k2 cleanly, then removes k3 cleanly -> LivePartials drops to 0 (no leak!).
        sifter.Fold(new CommitDelta(3UL, worldId, "s3", "c3", new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));
        Assert.Equal(0, sifter.Diagnostics.LivePartials);
        Assert.Equal(2L, sifter.Diagnostics.EvictedPartials);
        Assert.True(probe.RemovedK3Cleanly);
    }

    [Fact]
    public void Soul_P1_2_UnregisteredAndEmptyAboutGuid_NeverBrickFlushOrCaptureRunState()
    {
        Assert.False(ParsedFactKey.TryParseAboutSubject($"scandal:empty:about:{Guid.Empty:D}", out _));
        Assert.False(ParsedFactKey.TryParseAboutSubject($"bounty:empty:about:{Guid.Empty:D}", out _));
        Assert.False(ParsedFactKey.TryParseEconomyTargetTag($"econ-Shortage:{Guid.Empty:D}", out _));

        using var f = BuildFixture();
        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("sender", "Kael", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("vex", "Vex", f.HarborFaction, zoneIndex: 0, office: new OfficeName("harbor_master")),
            });

        SubjectId sender = host.LookupPilot("sender");
        SubjectId harborInst = host.LookupFaction(f.Cache, f.HarborFaction);
        Guid unregisteredGuid = new Guid("eeeeeeee-1111-2222-3333-44444444aaaa");

        EntityId ghostCanonical = DeclareCanonicalRecord(
            host,
            $"scandal:ghost-ref:about:{unregisteredGuid:D}",
            "Ghost Scandal",
            "Implicates an unregistered subject.",
            new[] { sender });

        // ShareDiplomaticFact communicates passively without enqueuing a poison pill.
        Assert.True(host.ShareDiplomaticFact(sender, ghostCanonical, harborInst));
        host.FlushPendingNarrativeOutcomes();
        Assert.NotEmpty(host.CaptureRunState().JournalBytes);

        // Direct ReportExposedIntel with another unregistered :about: fact MUST also never brick flush or save.
        EntityId ghostDirect = DeclareCanonicalRecord(
            host,
            $"scandal:ghost-direct:about:{unregisteredGuid:D}",
            "Ghost Direct",
            "Direct exposure of unregistered subject.",
            new[] { sender });
        host.ReportExposedIntel(sender, ghostDirect, harborInst, channelId: null);
        host.FlushPendingNarrativeOutcomes();
        Assert.NotEmpty(host.CaptureRunState().JournalBytes);
    }

    [Fact]
    public void Soul_P2_3_DangerousKnowledgeLeverage_SameCommitForgetOp_EmitsZeroPhantomLeverage()
    {
        var worldId = new WorldId(new Guid("abababab-1111-2222-3333-444444444444"));
        var placeId = new EntityId(new Guid("abababab-0000-0000-0000-000000000001"));
        var instId = new SubjectId(new Guid("abababab-0000-0000-0000-000000000002"));
        var holderId = new SubjectId(new Guid("abababab-0000-0000-0000-000000000003"));
        var impId = new SubjectId(new Guid("abababab-0000-0000-0000-000000000004"));
        var fact1 = new EntityId(new Guid("abababab-0000-0000-0000-000000000010"));
        var fact2 = new EntityId(new Guid("abababab-0000-0000-0000-000000000011"));
        var chair = new OfficeName("chair");

        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { new DangerousKnowledgeLeveragePattern() });
        sifter.Fold(new CommitDelta(
            0UL,
            worldId,
            "s0",
            "c0",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@example.test"),
                "SameCommitForget",
                new ResolvedPatch(
                    subjects: new[]
                    {
                        new ResolvedSubject(instId, "Guild", SubjectKind.Institution, null, null, placeId),
                        new ResolvedSubject(holderId, "Holder", SubjectKind.Person, null, null, placeId),
                        new ResolvedSubject(impId, "Implicated", SubjectKind.Person, null, null, placeId),
                    },
                    entities: new[] { new ResolvedEntity(placeId, "Station", EntityKind.Place, null, new ImportKey("aetheria.installation", "st")) },
                    routes: null,
                    affordances: null,
                    facts: new[]
                    {
                        new ResolvedFact(fact1, "F1", new ImportKey("aetheria.record", "f1"), new Statement("F1"), FactStandingView.Claimed(impId)),
                        new ResolvedFact(fact2, "F2", new ImportKey("aetheria.record", "f2"), new Statement("F2"), FactStandingView.Claimed(impId)),
                    },
                    channels: null,
                    operations: new ResolvedOp[]
                    {
                        new ResolvedOp.OpenOfficeOp(instId, chair, new[] { new AuthorityKindName("chair_auth") }),
                    }))));

        // Case A: AcquireKnowledge(holder, fact1) + Forget(holder, fact1) in same commit while imp holds office.
        sifter.Fold(new CommitDelta(
            1UL,
            worldId,
            "s1",
            "c1",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                null, null, null, null, null, null,
                new ResolvedOp[]
                {
                    new ResolvedOp.InstallIncumbentOp(instId, chair, impId),
                    new ResolvedOp.AcquireKnowledgeOp(holderId, fact1, AuthoredSource.Witnessed, Confidence.Certain),
                    new ResolvedOp.ForgetOp(holderId, fact1),
                }))));

        Assert.False(sifter.PatternCounts.ContainsKey(StarterPatternIds.DangerousKnowledgeLeverage));
        Assert.Equal(0, sifter.Diagnostics.LivePartials);

        // Case B: Vacate office, acquire fact2 (creates partial), then [InstallIncumbent(imp), Forget(holder, fact2)] in same commit.
        sifter.Fold(new CommitDelta(
            2UL,
            worldId,
            "s2",
            "c2",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                null, null, null, null, null, null,
                new ResolvedOp[]
                {
                    new ResolvedOp.VacateOfficeOp(instId, chair),
                    new ResolvedOp.AcquireKnowledgeOp(holderId, fact2, AuthoredSource.Witnessed, Confidence.Certain),
                }))));
        Assert.Equal(1, sifter.Diagnostics.LivePartials);

        sifter.Fold(new CommitDelta(
            3UL,
            worldId,
            "s3",
            "c3",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                null, null, null, null, null, null,
                new ResolvedOp[]
                {
                    new ResolvedOp.InstallIncumbentOp(instId, chair, impId),
                    new ResolvedOp.ForgetOp(holderId, fact2),
                }))));

        Assert.False(sifter.PatternCounts.ContainsKey(StarterPatternIds.DangerousKnowledgeLeverage));
        Assert.Equal(0, sifter.Diagnostics.LivePartials);
    }

    [Fact]
    public void Soul_P2_4_PredatorySqueeze_Commit1PressureNotAttributedToGenesisRev0()
    {
        var worldId = new WorldId(new Guid("bcbcbcbc-1111-2222-3333-444444444444"));
        var cellId = new EntityId(new Guid("bcbcbcbc-0000-0000-0000-000000000001"));
        var depotId = new EntityId(new Guid("bcbcbcbc-0000-0000-0000-000000000002"));
        var routeId = new EdgeId(new Guid("bcbcbcbc-0000-0000-0000-000000000003"));
        var targetId = new SubjectId(new Guid("bcbcbcbc-0000-0000-0000-000000000004"));
        var aggId = new SubjectId(new Guid("bcbcbcbc-0000-0000-0000-000000000005"));
        var factId = new EntityId(new Guid("bcbcbcbc-0000-0000-0000-000000000006"));

        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { new PredatorySqueezeEscalationPattern() });

        // Rev 0: zero genesis pressure and zero genesis economy facts.
        sifter.Fold(new CommitDelta(
            0UL,
            worldId,
            "s0",
            "c0",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@example.test"),
                "Commit1Squeeze",
                new ResolvedPatch(
                    subjects: new[]
                    {
                        new ResolvedSubject(targetId, "Target", SubjectKind.Person, null, null, cellId),
                        new ResolvedSubject(aggId, "Agg", SubjectKind.Person, null, null, cellId),
                    },
                    entities: new[]
                    {
                        new ResolvedEntity(cellId, "Cell", EntityKind.Place, null, new ImportKey("aetheria.installation", "cell")),
                        new ResolvedEntity(depotId, "Depot", EntityKind.Place, null, null),
                    },
                    routes: new[] { new ResolvedRoute(routeId, "Lane", cellId, depotId, AccessKind.Public, new Cost(1), open: true) },
                    affordances: null,
                    facts: null,
                    channels: null,
                    operations: null))));

        // Commit 1: declares economy fact + applies pressure 2u.
        sifter.Fold(new CommitDelta(
            1UL,
            worldId,
            "s1",
            "c1",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                null, null, null, null,
                facts: new[]
                {
                    new ResolvedFact(factId, $"econ-Shortage:{targetId.Value:D}", new ImportKey("aetheria.record", "short-1"), new Statement("Shortage"), FactStandingView.Canonical),
                },
                channels: null,
                operations: new ResolvedOp[]
                {
                    new ResolvedOp.WitnessOp(factId, cellId, Confidence.Certain),
                    new ResolvedOp.AdvancePressureOp(PressureSource.Subject(aggId), targetId, new PressureMagnitude(2u)),
                }))));

        // Commit 2: closes route -> completes Squeeze; SupportingRevisions MUST NOT contain spurious 0UL!
        sifter.Fold(new CommitDelta(
            2UL,
            worldId,
            "s2",
            "c2",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                null, null, null, null, null, null,
                new ResolvedOp[] { new ResolvedOp.CloseRouteOp(routeId) }))));

        DetectedArc squeeze = Assert.Single(sifter.GetRankedThreads(), a => a.PatternId == StarterPatternIds.PredatorySqueezeEscalation);
        Assert.Equal(1UL, squeeze.AnchorRevision);
        Assert.DoesNotContain(0UL, squeeze.SupportingRevisions);
        Assert.Contains(1UL, squeeze.SupportingRevisions);
        Assert.Contains(2UL, squeeze.SupportingRevisions);
    }

    [Fact]
    public void Soul_P2_5_DiscretionStreak_NeverDuplicatesThreadIdAfterEmittedKeyEviction()
    {
        var worldId = new WorldId(new Guid("cdcdcdcd-1111-2222-3333-444444444444"));
        var subjA = new SubjectId(new Guid("cdcdcdcd-0000-0000-0000-000000000001"));
        var subjB = new SubjectId(new Guid("cdcdcdcd-0000-0000-0000-000000000002"));
        var subjC = new SubjectId(new Guid("cdcdcdcd-0000-0000-0000-000000000003"));

        // MaxEmittedKeys=2 < MaxCompletedThreads=16: forces FIFO eviction of subjA's rep_streak dedupKey while arc stays live.
        var options = new SifterOptions(maxPoolSize: 16, maxIdleCommits: 50, maxCompletedThreads: 16, maxEmittedKeys: 2);
        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { new DiscretionOrCapabilityStreakPattern() }, options);

        sifter.Fold(new CommitDelta(
            0UL,
            worldId,
            "s0",
            "c0",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@example.test"),
                "StreakDedup",
                new ResolvedPatch(
                    subjects: new[]
                    {
                        new ResolvedSubject(subjA, "A", SubjectKind.Person, null, null, null),
                        new ResolvedSubject(subjB, "B", SubjectKind.Person, null, null, null),
                        new ResolvedSubject(subjC, "C", SubjectKind.Person, null, null, null),
                    },
                    null, null, null, null, null, null))));

        ulong rev = 1UL;
        void AddRep(SubjectId s, int idx)
        {
            var fid = new EntityId(new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(s.Value.ToByteArray()[15]), (byte)idx));
            sifter.Fold(new CommitDelta(
                rev++,
                worldId,
                $"s{rev}",
                $"c{rev}",
                new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                    null, null, null, null,
                    facts: new[]
                    {
                        new ResolvedFact(fid, "Rep", new ImportKey("aetheria.reputation", $"{s.Value:D}/dis/ev-{idx}"), new Statement("Rep"), FactStandingView.Ruled),
                    },
                    null, null))));
        }

        // 3 events for A -> emits T1 (rep_streak|A|0).
        AddRep(subjA, 1);
        AddRep(subjA, 2);
        AddRep(subjA, 3);
        DetectedArc t1 = Assert.Single(sifter.GetRankedThreads());

        // 3 events for B + 3 events for C -> evicts A's rep_streak key from FIFO _emittedKeys (cap=2) while T1 stays in _completedThreads.
        AddRep(subjB, 1);
        AddRep(subjB, 2);
        AddRep(subjB, 3);
        AddRep(subjC, 1);
        AddRep(subjC, 2);
        AddRep(subjC, 3);
        Assert.Equal(3, sifter.GetRankedThreads().Count);

        // 4th event for A MUST NOT duplicate T1's ThreadId in _completedThreads!
        AddRep(subjA, 4);
        Assert.Equal(3, sifter.GetRankedThreads().Count);
        Assert.Single(sifter.GetRankedThreads(), a => a.ThreadId == t1.ThreadId);
    }

    [Fact]
    public void Soul_P2_6_PlaceChannelFallback_FollowsLastDeclaredPrecedence()
    {
        using var f = BuildFixture();
        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[] { new RunPilotSeed("p1", "P1", f.FreewayFaction, zoneIndex: 0) });

        EntityId zone0 = host.LookupZonePlace(0);
        EntityId zone1 = host.LookupZonePlace(1);
        EntityId c0 = host.LookupZoneChannel(0);

        SubmitReceipt r1 = host.SubmitPlay(NarrativeCommand.DeclareChannel(
            new DraftHandle("z0_c1"),
            "Zone0 Relay 1",
            ChannelReach.Place(zone0)));
        EntityId c1 = ExtractChannelId(host, r1.ResultingRevision);

        SubmitReceipt r2 = host.SubmitPlay(NarrativeCommand.DeclareChannel(
            new DraftHandle("z0_c2"),
            "Zone0 Relay 2",
            ChannelReach.Place(zone0)));
        EntityId c2 = ExtractChannelId(host, r2.ResultingRevision);

        Assert.Equal(c2, host.LookupZoneChannel(0));

        // Moving c2 away from zone0 MUST fall back to c1 (most recently declared on zone0), NOT c0.
        host.SubmitPlay(NarrativeCommand.SetChannelReach(c2, ChannelReach.Place(zone1)));
        Assert.Equal(c1, host.LookupZoneChannel(0));
        Assert.Equal(c2, host.LookupZoneChannel(1));

        // Moving c1 away from zone0 MUST fall back to c0, and zone1 updates to c1.
        host.SubmitPlay(NarrativeCommand.SetChannelReach(c1, ChannelReach.Place(zone1)));
        Assert.Equal(c0, host.LookupZoneChannel(0));
        Assert.Equal(c1, host.LookupZoneChannel(1));
    }

    private sealed class SamePatternEvictionProbePattern : ISiftPattern
    {
        private readonly SubjectId _s1;
        private readonly SubjectId _s2;
        private readonly SubjectId _s3;

        public PatternId Id => new PatternId("same_pattern_evict_probe");
        public uint Version => 1u;
        public uint BaseWeight => 1000u;

        public bool SawK2Attached { get; private set; }
        public bool SawK1Phantom { get; private set; }
        public bool RemovedK3Cleanly { get; private set; }

        public SamePatternEvictionProbePattern(SubjectId s1, SubjectId s2, SubjectId s3)
        {
            _s1 = s1;
            _s2 = s2;
            _s3 = s3;
        }

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            if (commit.Revision == 1UL)
            {
                context.UpsertPartial(new PartialEntry(
                    Id,
                    "k1",
                    1UL,
                    1UL,
                    1,
                    1,
                    0u,
                    ThreadBindings.Create(new ThreadBindingEntry(SiftRole.Victim, RoleValue.Subject(_s1))),
                    new[] { 1UL }));
            }
            else if (commit.Revision == 2UL)
            {
                context.UpsertPartial(new PartialEntry(
                    Id,
                    "k2",
                    2UL,
                    2UL,
                    1,
                    1,
                    0u,
                    ThreadBindings.Create(new ThreadBindingEntry(SiftRole.Victim, RoleValue.Subject(_s2))),
                    new[] { 2UL }));

                SawK2Attached = context.TryGetPartial(Id, "k2", out PartialEntry foundK2)
                    && foundK2 != null
                    && context.GetPartials(Id).Count == 1
                    && context.GetPartialsBySubject(Id, SiftRole.Victim, _s2).Count == 1;
                SawK1Phantom = context.TryGetPartial(Id, "k1", out _)
                    || context.GetPartialsBySubject(Id, SiftRole.Victim, _s1).Count > 0;
            }
            else if (commit.Revision == 3UL)
            {
                context.UpsertPartial(new PartialEntry(
                    Id,
                    "k3",
                    3UL,
                    3UL,
                    1,
                    1,
                    0u,
                    ThreadBindings.Create(new ThreadBindingEntry(SiftRole.Victim, RoleValue.Subject(_s3))),
                    new[] { 3UL }));

                RemovedK3Cleanly = context.RemovePartial(Id, "k3")
                    && !context.TryGetPartial(Id, "k3", out _)
                    && context.GetPartialsBySubject(Id, SiftRole.Victim, _s3).Count == 0;
            }
        }
    }

    private static EntityId DeclareCanonicalRecord(
        AetherlightRunHost host,
        string recordKey,
        string label,
        string statement,
        IReadOnlyList<SubjectId> deliverTo)
    {
        string evidence = $"ev:{recordKey}";
        SubmitReceipt receipt = host.SubmitPlay(NarrativeCommand.DeclareFactsBatch(new[]
        {
            new FactBatchItem(
                label,
                new Statement(statement),
                FactBatchStanding.Canonical(evidence),
                Confidence.Certain,
                key: FactKey.EconomyRecord(recordKey),
                evidence: new[] { evidence },
                deliverTo: deliverTo),
        }));

        return ExtractFactId(host, receipt.ResultingRevision);
    }

    private static EntityId ExtractFactId(AetherlightRunHost host, ulong revision)
    {
        DeltaBatch batch = host.PullDeltas(revision, 1u);
        var admitted = Assert.IsType<CommitEffect.PatchAdmittedEffect>(Assert.Single(batch.Commits).Effect);
        return Assert.Single(admitted.Resolved.Facts).EntityId;
    }

    private static EntityId ExtractChannelId(AetherlightRunHost host, ulong revision)
    {
        DeltaBatch batch = host.PullDeltas(revision, 1u);
        var admitted = Assert.IsType<CommitEffect.PatchAdmittedEffect>(Assert.Single(batch.Commits).Effect);
        return Assert.Single(admitted.Resolved.Channels).EntityId;
    }

    private sealed class BoundedBurstPattern : ISiftPattern
    {
        public PatternId Id => new PatternId("bounded_burst_root");
        public uint Version => 1u;
        public uint BaseWeight => 1000u;

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            if (commit.Revision < 1UL)
            {
                return;
            }

            var dynamicPatId = new PatternId($"dyn_pat_{commit.Revision % 12UL}");
            var subj = new SubjectId(new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)commit.Revision));
            var bindings = ThreadBindings.Create(
                new ThreadBindingEntry(SiftRole.Subject, RoleValue.Subject(subj)));

            context.CompleteThread(
                dynamicPatId,
                Version,
                BaseWeight,
                commit.Revision,
                commit.Revision,
                new[] { commit.Revision },
                bindings,
                new[] { ObservableClause.DirectSubject(subj) },
                specificity: 1,
                bonusScore: 0u,
                dedupKey: $"burst|{commit.Revision}");
        }
    }
}
