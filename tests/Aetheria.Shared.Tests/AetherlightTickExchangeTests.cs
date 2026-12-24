using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GameCult.Njordr;
using GameCult.Valhalla;
using Xunit;
using Al = Aetheria.Aetherlight;
using Nj = GameCult.Njordr;

public sealed class AetherlightTickExchangeTests
{
    private static string Root => TestCatalog.FindRepoRoot();

    private sealed class ScriptedBrain : IStrategicBrain
    {
        private readonly Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> _decide;
        public string BrainKind { get; }

        public ScriptedBrain(string brainKind, Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> decide)
        {
            BrainKind = brainKind;
            _decide = decide;
        }

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts) => _decide(facts);
    }

    private sealed class InjectingWorldProxy : INjordrWorld
    {
        private readonly INjordrWorld _inner;
        private readonly Func<long, IEnumerable<StrategicRecord>> _extraFacts;

        public InjectingWorldProxy(INjordrWorld inner, Func<long, IEnumerable<StrategicRecord>> extraFacts)
        {
            _inner = inner;
            _extraFacts = extraFacts;
        }

        public WorldTickResult Step(long tick, Nj.FictionalMinutes now, Nj.TickMinutes tickSpan, System.Collections.ObjectModel.ReadOnlyCollection<StrategicOrder> admittedOrders, ulong tickSeed)
        {
            WorldTickResult res = _inner.Step(tick, now, tickSpan, admittedOrders, tickSeed);
            var combined = new List<StrategicRecord>(res.FactsOut);
            combined.AddRange(_extraFacts(tick));
            combined.Sort((a, b) => a.Id.CompareTo(b.Id));
            return new WorldTickResult(combined, res.EconomyDigest);
        }
    }

    private static (AetheriaNjordrWorld World, string ScratchDir, ulong RootSeed, NjordrMatchRules Rules, IReadOnlyDictionary<CommodityKey, PriceBand> BaseBands)
        CreateWorld(int sideCount, int seed, long horizonMinutes = 200L)
    {
        string scratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aetheria-s1-world-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string composedCatalogPath = AetherDb.ComposeBooted(Root, scratchDir);
            string runCcPath = Path.Combine(scratchDir, "run.cc");
            var sides = new SideSpec[sideCount];
            var bots = new string[sideCount];
            for (int s = 0; s < sideCount; s++)
            {
                sides[s] = new SideSpec("contender", 1);
                bots[s] = $"scheme-{s}";
            }

            var fixture = new MatchFixture(0, "demo-terminus", seed, string.Empty, sides, bots);
            ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);
            var rules = new NjordrMatchRules(horizonMinutes, 0.75);
            var authored = AuthoredSettings.Load(Root);
            string startingHull = AetheriaNjordrWorld.ReadStartingHullName(Root);

            var world = new AetheriaNjordrWorld(
                Root,
                composedCatalogPath,
                runCcPath,
                fixture,
                rootSeed,
                authored,
                startingHull,
                rules,
                AetheriaGateConfig.Closed);

            IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
                AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root).BaseBands;
            return (world, scratchDir, rootSeed, rules, baseBands);
        }
        catch
        {
            try { Directory.Delete(scratchDir, recursive: true); } catch (IOException) { }
            throw;
        }
    }

    private static void CleanupScratch(string scratchDir)
    {
        try { Directory.Delete(scratchDir, recursive: true); } catch (IOException) { }
    }

    private static Dictionary<OfficeKey, IStrategicBrain> BuildSchemeBrainsByOffice(
        AetheriaNjordrWorld world,
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands,
        long minEscrow = 50L,
        long maxEscrow = 150L)
    {
        var result = new Dictionary<OfficeKey, IStrategicBrain>();
        var sideActors = new ActorKey[world.SideCount];
        for (int s = 0; s < world.SideCount; s++)
        {
            sideActors[s] = world.GetSideActor(s);
        }

        for (int s = 0; s < world.SideCount; s++)
        {
            ActorKey actor = sideActors[s];
            Faction faction = world.GetSideFaction(s);
            FactionStrategicProfile profile = FactionStrategicProfile.FromFaction(faction);

            var peers = new List<ActorKey>();
            for (int other = 0; other < world.SideCount; other++)
            {
                if (other != s) peers.Add(sideActors[other]);
            }
            peers.Sort();

            var protectedPlaces = new HashSet<PlaceKey>();
            PlaceKey? cap = world.GetSideCapital(s);
            if (cap.HasValue) protectedPlaces.Add(cap.Value);

            var cfg = new SchemeBrainConfig(
                baseBands: baseBands,
                minEscrowReward: minEscrow,
                maxEscrowReward: maxEscrow,
                eligibleConcessionRecipients: peers,
                protectedPlaces: protectedPlaces);
            var sideBrain = new StrategicSchemeBrain(profile, cfg);

            for (int c = 0; c < world.ContestedCells.Count; c++)
            {
                OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, world.ContestedCells[c]);
                result[office] = sideBrain;
            }
        }

        return result;
    }

    private static Dictionary<OfficeKey, IStrategicBrain> BuildPassiveBrainsByOffice(
        AetheriaNjordrWorld world,
        params (OfficeKey Office, IStrategicBrain Brain)[] overrides)
    {
        var map = new Dictionary<OfficeKey, IStrategicBrain>();
        for (int s = 0; s < world.SideCount; s++)
        {
            ActorKey actor = world.GetSideActor(s);
            for (int c = 0; c < world.ContestedCells.Count; c++)
            {
                map[AetheriaNjordrWorld.OfficeKeyFor(actor, world.ContestedCells[c])] = PassiveBaselineBrain.Instance;
            }
        }

        foreach (var (office, brain) in overrides)
        {
            map[office] = brain;
        }

        return map;
    }

    [Fact]
    public void AetherlightOrderCodec_RoundtripsFullEnvelope_AndRejectsBounds()
    {
        AetherlightBindingTests.InitNativeResolver();

        var actor = new ActorKey(new Nj.ImportKey("aetheria.faction", "0001"));
        var peer = new ActorKey(new Nj.ImportKey("aetheria.faction", "0002"));
        var cell = new CellKey("zone-0000");
        var office = new OfficeKey(actor, "office-zone-0000");
        var receivingOffice = new OfficeKey(peer, "office-zone-0000");
        var placeA = new PlaceKey(new Nj.ImportKey("aetheria.station", "z0000-s0000"));
        var placeB = new PlaceKey("raw-dest-station");
        var commodity = new CommodityKey(new Nj.ImportKey("aetheria.item", "ore"));
        var recipe = new Nj.ImportKey("aetheria.recipe", "smelt_ore");
        var gear = new Nj.ImportKey("aetheria.gear", "furnace_mk1");
        var batch = new BatchKey(placeA, 1, commodity, 2, certified: true);

        var rec1 = new RecordId(placeA, new Nj.FictionalMinutes(1), 0);
        var rec2 = new RecordId(placeA, new Nj.FictionalMinutes(2), 1);

        var drafts = new StrategicOrderDraft[]
        {
            new StrategicOrderDraft(
                new OrderId(office, "cmd-1", 0),
                new CommitmentKey(actor, "ck-1", 0),
                new FacilitySettingOrder(new FacilitySlot(placeA, 0), recipe, QualityMode.Good, certifyOutput: true)),
            new StrategicOrderDraft(
                new OrderId(office, "cmd-2", 1),
                new CommitmentKey(actor, "ck-2", 0),
                new BuildOrRemoveGearOrder(new FacilitySlot(placeA, 1), GearOperation.Install, gear)),
            new StrategicOrderDraft(
                new OrderId(office, "cmd-3", 0),
                new CommitmentKey(actor, "ck-3", 0),
                new PriceBandOrder(placeA, commodity, 50L, 150L, 25L)),
            new StrategicOrderDraft(
                new OrderId(office, "cmd-4", 0),
                new CommitmentKey(actor, "ck-4", 0),
                new PostObligationOrder(
                    placeA,
                    Nj.CommitmentKind.Obligation,
                    peer,
                    new Nj.FictionalMinutes(60),
                    null,
                    DormancyPolicy.TransferToInstitution,
                    peer,
                    commodity,
                    10L,
                    250L,
                    cell)),
            new StrategicOrderDraft(
                new OrderId(office, "cmd-5", 0),
                new CommitmentKey(actor, "ck-5", 0),
                new HaulOrder(placeA, placeB, commodity, 12L, batch, new[] { rec2, rec1 })),
            new StrategicOrderDraft(
                new OrderId(office, "cmd-6", 0),
                new CommitmentKey(actor, "ck-6", 0),
                new TradeOrder(placeA, TradeSide.Buy, commodity, 8L, 120L, batch)),
            new StrategicOrderDraft(
                new OrderId(office, "cmd-7", 0),
                new CommitmentKey(actor, "ck-7", 0),
                new TransferOwnershipOrder(placeA, peer, receivingOffice)),
            new StrategicOrderDraft(
                new OrderId(office, "cmd-8", 0),
                new CommitmentKey(actor, "ck-8", 0),
                new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, peer, 125L, "fulfilled_clean")),
        };

        // Also test live Aetherlight Act digest parity for one encoded payload
        var genesis = new Al.GenesisRequest(
            new Al.PrincipalId("owner@aetheria.test"),
            "Codec Digest World",
            declarations: new[]
            {
                Al.GenesisDeclaration.Affordance(
                    new Al.DraftHandle("order_haul"),
                    new Al.AffordanceKindName("order_haul"),
                    outcomeBands: new[] { new Al.OutcomeBand(1) },
                    carriesOrder: true),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("actor"),
                    "Actor",
                    Al.SubjectKind.Person,
                    affordances: new[] { Al.Ref<Al.AffordanceId>.Draft(new Al.DraftHandle("order_haul")) },
                    importKey: new Al.ImportKey("aetheria.test", "actor")),
            });

        using Al.AetherlightSystemBridge sys = Al.AetherlightSystemBridge.Create(genesis, out _);
        Al.SubjectId subj = ((Al.ImportKeyTarget.SubjectTarget)sys.LookupImportKey(new Al.ImportKey("aetheria.test", "actor")).Found).Id;
        Al.AffordanceId aff = sys.Observer.GetKnowledge(subj).Affordances.Single(a => a.Kind.Value == "order_haul").Id;

        for (int i = 0; i < drafts.Length; i++)
        {
            StrategicOrderDraft d = drafts[i];
            byte[] encoded = AetherlightOrderCodec.Encode(d);
            byte[] encoded2 = AetherlightOrderCodec.Encode(d);
            Assert.Equal(encoded, encoded2);
            Assert.InRange(encoded.Length, 1, AetherlightOrderCodec.MaxOrderPayloadBytes);

            AetherlightDecodedOrder decoded = AetherlightOrderCodec.Decode(encoded);
            Assert.Equal(AetherlightOrderCodec.EnvelopeVersion, decoded.Version);
            Assert.Equal(d.Id, decoded.OrderId);
            Assert.Equal(d.Commitment, decoded.Commitment);
            Assert.Equal(d.Payload.Kind, decoded.Payload.Kind);

            // Digest parity via NjordrDigest
            Assert.Equal(DigestOf(d.Payload), DigestOf(decoded.Payload));

            if (d.Payload is HaulOrder haul)
            {
                var decodedHaul = Assert.IsType<HaulOrder>(decoded.Payload);
                Assert.Equal(new[] { rec1, rec2 }, decodedHaul.CarriedRecords);
                Assert.Equal(haul.SpecificBatch, decodedHaul.SpecificBatch);
            }
            else if (d.Payload is PostObligationOrder post)
            {
                var decodedPost = Assert.IsType<PostObligationOrder>(decoded.Payload);
                Assert.Equal(post.Dormancy, decodedPost.Dormancy);
                Assert.Equal(post.DormancyRecipient, decodedPost.DormancyRecipient);
                Assert.Equal(post.EscrowReward, decodedPost.EscrowReward);
                Assert.Equal(post.EscrowCell, decodedPost.EscrowCell);
            }

            if (d.Payload is HaulOrder)
            {
                Al.SubmitReceipt receipt = sys.Submit(0, Al.NarrativeCommand.Act(subj, aff, orderPayload: encoded));
                string sha = AetherlightOrderCodec.ComputeSha256Prefixed(encoded);
                Assert.Equal(sha, receipt.OrderPayloadDigest);
                Al.DeltaBatch deltas = sys.PullDeltas(1, 4);
                var acted = Assert.IsType<Al.CommitEffect.ActedEffect>(Assert.Single(deltas.Commits).Effect);
                Assert.Equal(sha, acted.OrderPayloadDigest);
                AetherlightDecodedOrder reDecoded = AetherlightOrderCodec.Decode(acted.Invocation.OrderPayload);
                Assert.Equal(DigestOf(d.Payload), DigestOf(reDecoded.Payload));
            }
        }

        // Bounds & corrupt checks
        Assert.Throws<ArgumentException>(() => AetherlightOrderCodec.Decode(Array.Empty<byte>()));
        Assert.Throws<ArgumentException>(() => AetherlightOrderCodec.Decode(new byte[4097]));

        byte[] sample = AetherlightOrderCodec.Encode(drafts[0]);
        byte[] badVersion = (byte[])sample.Clone();
        badVersion[0] = 0x99;
        Assert.Throws<ArgumentException>(() => AetherlightOrderCodec.Decode(badVersion));

        byte[] truncated = new byte[sample.Length - 1];
        Array.Copy(sample, truncated, truncated.Length);
        Assert.Throws<ArgumentException>(() => AetherlightOrderCodec.Decode(truncated));

        byte[] trailing = new byte[sample.Length + 1];
        Array.Copy(sample, trailing, sample.Length);
        Assert.Throws<ArgumentException>(() => AetherlightOrderCodec.Decode(trailing));

        // > 4096 B on Encode throws
        var hugeRecords = Enumerable.Range(0, 120)
            .Select(idx => new RecordId(placeA, new Nj.FictionalMinutes(idx + 1), (uint)idx))
            .ToArray();
        var hugeDraft = new StrategicOrderDraft(
            new OrderId(office, "cmd-huge", 0),
            new CommitmentKey(actor, "ck-huge", 0),
            new HaulOrder(placeA, placeB, null, 0L, null, hugeRecords));
        Assert.Throws<ArgumentException>(() => AetherlightOrderCodec.Encode(hugeDraft));

        // Encode/Decode symmetry: mismatched Promisor and SelfCommitment throw on Encode too
        Assert.Throws<ArgumentException>(() => AetherlightOrderCodec.Encode(
            new OrderId(office, "cmd-mismatch", 0),
            new CommitmentKey(peer, "ck-mismatch", 0),
            new PriceBandOrder(placeA, commodity, 10L, 20L, 5L)));

        Assert.Throws<ArgumentException>(() => AetherlightOrderCodec.Encode(
            new OrderId(office, "cmd-self", 0),
            new CommitmentKey(actor, "ck-self", 0),
            new PostObligationOrder(
                placeA,
                Nj.CommitmentKind.Obligation,
                counterparty: actor,
                dueAt: new Nj.FictionalMinutes(60),
                period: null,
                dormancy: DormancyPolicy.CancelOrDefault,
                dormancyRecipient: null,
                commodity: commodity,
                quantity: 1L,
                escrowReward: 0L,
                escrowCell: null)));
    }

    [Fact]
    public void DemoTerminus_SchemeBrain_IngestsFk_AndEmitsVerifiedOrderPayloadDigests()
    {
        AetherlightBindingTests.InitNativeResolver();

        var (world, scratchDir, rootSeed, rules, baseBands) = CreateWorld(sideCount: 2, seed: 1, horizonMinutes: 100L);
        try
        {
            using AetherlightTickBridge bridge = AetherlightTickBridge.Create(
                world,
                new Al.PrincipalId("owner@aetheria.test"),
                "DemoTerminus Strategic S1");

            var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);
            Dictionary<OfficeKey, IStrategicBrain> brains = BuildSchemeBrainsByOffice(world, baseBands);

            int totalAdmitted = 0;
            bool sawCommitmentTransition = false;
            bool sawPositiveEscrow = false;

            for (long t = 1; t <= 15; t++)
            {
                NjordrTickResult res = driver.Step(brains);
                Assert.Empty(world.LastTickRejections);
                Assert.True(world.Ledger.VerifyConservation());
                totalAdmitted += res.AdmittedOrders.Count;

                foreach (StrategicOrder admitted in res.AdmittedOrders)
                {
                    if (admitted.Payload is PostObligationOrder post && post.EscrowReward > 0L)
                    {
                        long? lookupEscrow = bridge.TryGetCommitmentEscrow(admitted.Commitment);
                        Assert.Equal(post.EscrowReward, lookupEscrow);
                        sawPositiveEscrow = true;
                    }
                }

                if (res.AppliedCommitmentTransitions.Count > 0)
                {
                    sawCommitmentTransition = true;
                }
            }

            Assert.True(totalAdmitted > 0, "Expected StrategicSchemeBrain to emit admitted orders across 15 ticks.");
            Assert.True(sawPositiveEscrow, "Expected at least one escrowed PostObligation order with TryGetCommitmentEscrow parity.");
            Assert.True(sawCommitmentTransition, "Expected at least one commitment lifecycle transition.");

            // Verify F_k MarketReport/Shortage/DeliveryReceipt landed as aetheria.record facts with non-numeric statements & cell isolation
            IReadOnlyDictionary<RecordId, StrategicRecord> carried = bridge.SnapshotRecords();
            Assert.Contains(carried.Values, r => r.Payload is MarketReportRecord);
            Assert.Contains(carried.Values, r => r.Payload is ShortageRecord);
            Assert.Contains(carried.Values, r => r.Payload is DeliveryReceiptRecord);

            var actedCommits = new List<Al.CommitEffect.ActedEffect>();
            ulong fromRev = 0UL;
            bool hasMore = true;
            int pages = 0;
            while (hasMore)
            {
                Al.DeltaBatch deltas = bridge.PullDeltas(fromRev, 512);
                pages++;
                foreach (Al.CommitDelta commit in deltas.Commits)
                {
                    if (commit.Effect is Al.CommitEffect.PatchAdmittedEffect patchAdmitted)
                    {
                        foreach (Al.ResolvedFact rf in patchAdmitted.Resolved.Facts)
                        {
                            if (rf.ImportKey.HasValue && rf.ImportKey.Value.Schema == "aetheria.record")
                            {
                                Assert.False(Regex.IsMatch(rf.Statement.Value, @"\d"), $"Numeric leak in statement: '{rf.Statement.Value}'");
                            }
                        }
                    }
                    else if (commit.Effect is Al.CommitEffect.ActedEffect acted)
                    {
                        actedCommits.Add(acted);
                        byte[] raw = acted.Invocation.OrderPayload;
                        Assert.NotNull(raw);
                        Assert.Equal(AetherlightOrderCodec.ComputeSha256Prefixed(raw), acted.OrderPayloadDigest);
                        AetherlightDecodedOrder decoded = AetherlightOrderCodec.Decode(raw);
                        Assert.True(AetherlightOrderCodec.IsWiredOrderKind(decoded.Payload.Kind));
                    }
                }

                fromRev = deltas.NextRevision;
                hasMore = deltas.HasMore;
            }

            Assert.True(pages >= 2, $"Expected paginated PullDeltas (>=2 pages at maxCommits=512), saw {pages} page(s).");
            Assert.Equal(totalAdmitted, actedCommits.Count);

            // Cell isolation check across two distinct contested cells if present
            if (world.ContestedCells.Count >= 2)
            {
                ActorKey side0 = world.GetSideActor(0);
                CellKey cellA = world.ContestedCells[0];
                CellKey cellB = world.ContestedCells[1];
                OfficeKey officeA = AetheriaNjordrWorld.OfficeKeyFor(side0, cellA);
                Assert.True(bridge.TryGetOfficeIncumbent(officeA, out Al.SubjectId incA));
                // Check via Open() / Observer using PullDeltas + SnapshotRecords
                byte[] exported = bridge.Export();
                Al.HeadSnapshot head = bridge.CurrentHead;
                using var reopenedSys = Al.AetherlightSystemBridge.Open(
                    exported,
                    new Al.OpenMeta(new Al.ExpectedHead(head.Revision, head.StateDigest)),
                    out _);
                Al.ObserverSnapshot snapA = reopenedSys.Observer.GetKnowledge(incA);
                Assert.NotEmpty(snapA.Knowledge);
                int checkedRecords = 0;
                foreach (Al.KnowledgeView kv in snapA.Knowledge)
                {
                    if (kv.ImportKey.HasValue && kv.ImportKey.Value.Schema == "aetheria.record")
                    {
                        StrategicRecord rec = carried.Values.Single(r => r.Id.ToString() == kv.ImportKey.Value.RecordKey);
                        Assert.NotEqual(cellB, rec.Cell);
                        Assert.Equal(cellA, rec.Cell);
                        checkedRecords++;
                    }
                }
                Assert.True(checkedRecords > 0, "Expected incumbent snapA.Knowledge to contain cellA aetheria.record facts.");
            }
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    [Fact]
    public void PerCellOfficeInstitution_BlocksCrossCellLeak_AndUnauthorizedActs()
    {
        AetherlightBindingTests.InitNativeResolver();

        // Find a DemoTerminus seed where side 0 owns stations in at least 2 distinct contested cells
        int? foundSeed = null;
        CellKey cellA = default;
        CellKey cellB = default;
        PlaceKey ownPlaceA = default;
        PlaceKey ownPlaceB = default;
        PlaceKey rivalPlace = default;

        for (int seed = 1; seed <= 32; seed++)
        {
            var (w, dir, _, _, _) = CreateWorld(sideCount: 2, seed: seed, horizonMinutes: 50L);
            try
            {
                ActorKey s0 = w.GetSideActor(0);
                ActorKey s1 = w.GetSideActor(1);
                var s0Cells = new List<(CellKey Cell, PlaceKey Place)>();
                PlaceKey? s1Place = null;

                foreach (CellKey cell in w.ContestedCells)
                {
                    foreach (PlaceKey p in w.GetPlacesInCell(cell))
                    {
                        ActorKey owner = w.GetStationOwner(p);
                        if (owner == s0 && !s0Cells.Any(x => x.Cell == cell))
                        {
                            s0Cells.Add((cell, p));
                        }
                        else if (owner == s1 && !s1Place.HasValue)
                        {
                            s1Place = p;
                        }
                    }
                }

                if (s0Cells.Count >= 2 && s1Place.HasValue)
                {
                    foundSeed = seed;
                    cellA = s0Cells[0].Cell;
                    ownPlaceA = s0Cells[0].Place;
                    cellB = s0Cells[1].Cell;
                    ownPlaceB = s0Cells[1].Place;
                    rivalPlace = s1Place.Value;
                    break;
                }
            }
            finally
            {
                w.Dispose();
                CleanupScratch(dir);
            }
        }

        Assert.True(foundSeed.HasValue, "Expected a seed in 1..32 where side 0 owns stations in >= 2 contested cells.");

        var (world, scratchDir, rootSeed, rules, baseBands) = CreateWorld(sideCount: 2, seed: foundSeed.Value, horizonMinutes: 50L);
        try
        {
            using AetherlightTickBridge bridge = AetherlightTickBridge.Create(
                world,
                new Al.PrincipalId("owner@aetheria.test"),
                "Per-Cell Isolation S1");

            ActorKey side0 = world.GetSideActor(0);
            OfficeKey officeA = AetheriaNjordrWorld.OfficeKeyFor(side0, cellA);
            CommodityKey comm = baseBands.Keys.First();

            Assert.True(bridge.TryGetOfficeIncumbent(officeA, out Al.SubjectId incA));
            Assert.True(bridge.TryGetPlaceEntity(ownPlaceB, out Al.EntityId ownPlaceBEntity));
            Assert.True(bridge.TryGetPlaceEntity(rivalPlace, out Al.EntityId rivalPlaceEntity));
            Assert.True(bridge.TryGetAffordance(OrderKind.PriceBand, out Al.AffordanceId priceBandAff));
            Assert.True(bridge.TryGetCellPlace(cellA, out Al.EntityId cellAEntity));

            // 1. Direct aetherlight.dll Submit(Act) negative probes (Soul Spec-Skepticism Note 1):
            // (a) Same-faction cross-cell: zone A incumbent targeting same-faction station in zone B -> ActionRejected(NotAuthorized)
            byte[] crossCellPayload = AetherlightOrderCodec.Encode(
                new OrderId(officeA, "probe-cross", 0),
                new CommitmentKey(side0, "ck-cross", 0),
                new PriceBandOrder(ownPlaceB, comm, 50L, 150L, 20L));
            var crossEx = Assert.Throws<Al.AetherlightException>(() =>
                bridge.SubmitRawActForTest(incA, priceBandAff, ownPlaceBEntity, crossCellPayload));
            Assert.Equal(Al.AlStatus.ActionRejected, crossEx.Status);
            Assert.Contains(crossEx.ActionMismatches, m => m.Kind == Al.ActionMismatchKind.NotAuthorized);

            // (b) Rival station: zone A incumbent targeting rival station -> ActionRejected(NotAuthorized)
            byte[] rivalPayload = AetherlightOrderCodec.Encode(
                new OrderId(officeA, "probe-rival", 0),
                new CommitmentKey(side0, "ck-rival", 0),
                new PriceBandOrder(rivalPlace, comm, 50L, 150L, 20L));
            var rivalEx = Assert.Throws<Al.AetherlightException>(() =>
                bridge.SubmitRawActForTest(incA, priceBandAff, rivalPlaceEntity, rivalPayload));
            Assert.Equal(Al.AlStatus.ActionRejected, rivalEx.Status);
            Assert.Contains(rivalEx.ActionMismatches, m => m.Kind == Al.ActionMismatchKind.NotAuthorized);

            // (c) Unappointed Person WITH affordance -> ActionRejected(NotAuthorized)
            var unappointedIk = new Al.ImportKey("aetheria.test", "unappointed-person");
            bridge.SubmitCommandForTest(Al.NarrativeCommand.RegisterSubject(
                new Al.DraftHandle("unappointed"),
                "Unappointed Officer",
                Al.SubjectKind.Person,
                affordances: new[] { priceBandAff },
                position: cellAEntity,
                importKey: unappointedIk));
            Al.SubjectId unappointedId = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKeyForTest(unappointedIk)).Id;
            var unappEx = Assert.Throws<Al.AetherlightException>(() =>
                bridge.SubmitRawActForTest(unappointedId, priceBandAff, ownPlaceBEntity, crossCellPayload));
            Assert.Equal(Al.AlStatus.ActionRejected, unappEx.Status);
            Assert.Contains(unappEx.ActionMismatches, m => m.Kind == Al.ActionMismatchKind.NotAuthorized);

            // (d) Person WITHOUT affordance -> AffordanceDenied
            var bareIk = new Al.ImportKey("aetheria.test", "bare-person");
            bridge.SubmitCommandForTest(Al.NarrativeCommand.RegisterSubject(
                new Al.DraftHandle("bare"),
                "Bare Person",
                Al.SubjectKind.Person,
                affordances: Array.Empty<Al.AffordanceId>(),
                position: cellAEntity,
                importKey: bareIk));
            Al.SubjectId bareId = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKeyForTest(bareIk)).Id;
            var bareEx = Assert.Throws<Al.AetherlightException>(() =>
                bridge.SubmitRawActForTest(bareId, priceBandAff, ownPlaceBEntity, crossCellPayload));
            Assert.Equal(Al.AlStatus.AffordanceDenied, bareEx.Status);

            // 2. Also prove bridge.Admit blocks cross-cell & rival-station before OrderAdmitter and leaves ledger/quotes unchanged
            CommodityKey commB = baseBands.Keys.FirstOrDefault(c => world.TryQuotePrice(ownPlaceB, c, out _));
            if (commB.IsEmpty) commB = comm;
            CommodityKey commRival = baseBands.Keys.FirstOrDefault(c => world.TryQuotePrice(rivalPlace, c, out _));
            if (commRival.IsEmpty) commRival = comm;

            bool hasQuoteB = world.TryQuotePrice(ownPlaceB, commB, out PriceQuote quoteBBefore);
            bool hasQuoteRival = world.TryQuotePrice(rivalPlace, commRival, out PriceQuote quoteRivalBefore);
            long stockBBefore = world.Ledger.GetStock(ownPlaceB, commB);

            ActorKey side1 = world.GetSideActor(1);
            OfficeKey office1B = AetheriaNjordrWorld.OfficeKeyFor(side1, cellB);

            var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);
            var badBrain = new ScriptedBrain("cross-cell-probe", facts => new[]
            {
                new StrategicOrderDraft(
                    new OrderId(officeA, "deny-cross", 0),
                    new CommitmentKey(side0, "ck-dc", 0),
                    new PriceBandOrder(ownPlaceB, commB, 10L, 20L, 99L)),
                new StrategicOrderDraft(
                    new OrderId(officeA, "deny-rival", 1),
                    new CommitmentKey(side0, "ck-dr", 0),
                    new PriceBandOrder(rivalPlace, commRival, 10L, 20L, 99L)),
                new StrategicOrderDraft(
                    new OrderId(officeA, "deny-recv-cross-cell", 2),
                    new CommitmentKey(side0, "ck-rx", 0),
                    new TransferOwnershipOrder(ownPlaceA, side1, office1B)),
            });

            NjordrTickResult tick1 = driver.Step(BuildPassiveBrainsByOffice(world, (officeA, badBrain)));
            Assert.Empty(tick1.AdmittedOrders);
            Assert.Equal(3, tick1.DeniedOrders.Count);
            Assert.All(tick1.DeniedOrders, d => Assert.Equal(OrderDenialReason.OutsideJurisdiction, d.Reason));

            // Step once more so any hypothetical admitted order would have executed in Phase 1
            NjordrTickResult tick2 = driver.Step(BuildPassiveBrainsByOffice(world));
            Assert.Empty(tick2.AppliedTransfers);
            Assert.Equal(side0, world.GetStationOwner(ownPlaceA));
            Assert.Equal(hasQuoteB, world.TryQuotePrice(ownPlaceB, commB, out PriceQuote quoteBAfter));
            Assert.Equal(hasQuoteRival, world.TryQuotePrice(rivalPlace, commRival, out PriceQuote quoteRivalAfter));
            if (hasQuoteB) Assert.Equal(quoteBBefore, quoteBAfter);
            if (hasQuoteRival) Assert.Equal(quoteRivalBefore, quoteRivalAfter);
            Assert.Equal(stockBBefore, world.Ledger.GetStock(ownPlaceB, commB));
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    [Fact]
    public void PreValidation_BlocksGhostActedCommits_AndFailedReceiptKeepsCommitmentActive()
    {
        AetherlightBindingTests.InitNativeResolver();

        var (world, scratchDir, rootSeed, rules, baseBands) = CreateWorld(sideCount: 2, seed: 1, horizonMinutes: 50L);
        try
        {
            using AetherlightTickBridge bridge = AetherlightTickBridge.Create(
                world,
                new Al.PrincipalId("owner@aetheria.test"),
                "PreValidation S1");

            ActorKey side0 = world.GetSideActor(0);
            ActorKey side1 = world.GetSideActor(1);
            CellKey cell0 = world.ContestedCells[0];
            OfficeKey office0 = AetheriaNjordrWorld.OfficeKeyFor(side0, cell0);
            PlaceKey place0 = world.GetPlacesInCell(cell0).First(p => world.GetStationOwner(p) == side0);
            CommodityKey comm = baseBands.Keys.First();

            var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);

            var validCk = new CommitmentKey(side0, "preval-escrow-ok", 0);
            var zeroEscrowCk = new CommitmentKey(side0, "preval-zero-escrow", 0);
            var probeMissingEscrowCk = new CommitmentKey(side0, "preval-probe-missing", 0);

            var brain = new ScriptedBrain("preval-brain", facts =>
            {
                if (facts.Tick == 1)
                {
                    // DueAt == nextNow (1) AND GoalWithCounterparty -> BOTH must be denied InvalidOrder with ZERO Acted commits
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "bad-due", 0),
                            new CommitmentKey(side0, "ck-bad-due", 0),
                            new PostObligationOrder(
                                place0,
                                Nj.CommitmentKind.Obligation,
                                side1,
                                facts.Now, // DueAt == nextNow!
                                null,
                                DormancyPolicy.CancelOrDefault,
                                null,
                                comm,
                                1L,
                                0L,
                                null)),
                        new StrategicOrderDraft(
                            new OrderId(office0, "bad-goal", 1),
                            new CommitmentKey(side0, "ck-bad-goal", 0),
                            new PostObligationOrder(
                                place0,
                                Nj.CommitmentKind.Goal,
                                side1, // Goal with Counterparty!
                                new Nj.FictionalMinutes(facts.Now.Value + 10),
                                null,
                                DormancyPolicy.CompleteBeforeExpiry,
                                null,
                                comm,
                                1L,
                                0L,
                                null)),
                    };
                }

                if (facts.Tick == 2)
                {
                    // Post valid escrowed obligation + zero-escrow obligation + second zero-escrow obligation for lookup test
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "post-ok", 0),
                            validCk,
                            new PostObligationOrder(
                                place0,
                                Nj.CommitmentKind.Obligation,
                                side1,
                                new Nj.FictionalMinutes(facts.Now.Value + 20),
                                null,
                                DormancyPolicy.SettleFromEscrow,
                                null,
                                comm,
                                2L,
                                100L,
                                cell0)),
                        new StrategicOrderDraft(
                            new OrderId(office0, "post-zero", 1),
                            zeroEscrowCk,
                            new PostObligationOrder(
                                place0,
                                Nj.CommitmentKind.Obligation,
                                side1,
                                new Nj.FictionalMinutes(facts.Now.Value + 20),
                                null,
                                DormancyPolicy.CancelOrDefault,
                                null,
                                comm,
                                1L,
                                0L,
                                null)),
                        new StrategicOrderDraft(
                            new OrderId(office0, "post-probe-missing", 2),
                            probeMissingEscrowCk,
                            new PostObligationOrder(
                                place0,
                                Nj.CommitmentKind.Obligation,
                                side1,
                                new Nj.FictionalMinutes(facts.Now.Value + 20),
                                null,
                                DormancyPolicy.CancelOrDefault,
                                null,
                                comm,
                                1L,
                                0L,
                                null)),
                    };
                }

                if (facts.Tick == 3)
                {
                    // Settle with PaidAmount > 0 and SettledBy = null -> World emits DeliveryReceiptRecord(Succeeded = false)
                    // Also settle zeroEscrowCk with PaidAmount == 0L -> expectsEscrow == false -> no-escrow-settled!
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "settle-fail", 0),
                            validCk,
                            new ContractSettlementOrder(place0, CommitmentStatus.Discharged, settledBy: null, paidAmount: 50L, reasonCode: "missing-payee")),
                        new StrategicOrderDraft(
                            new OrderId(office0, "settle-zero", 1),
                            zeroEscrowCk,
                            new ContractSettlementOrder(place0, CommitmentStatus.Cancelled, settledBy: null, paidAmount: 0L, reasonCode: "zero-escrow-cancel")),
                    };
                }

                if (facts.Tick == 5)
                {
                    // Retry settlement validly after failed receipt left commitment Active
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "settle-retry", 0),
                            validCk,
                            new ContractSettlementOrder(place0, CommitmentStatus.Discharged, settledBy: side1, paidAmount: 50L, reasonCode: "retry-ok")),
                    };
                }

                if (facts.Tick == 6)
                {
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "settle-missing-lookup", 0),
                            probeMissingEscrowCk,
                            new ContractSettlementOrder(place0, CommitmentStatus.Cancelled, settledBy: null, paidAmount: 0L, reasonCode: "probe-missing")),
                    };
                }

                return Array.Empty<StrategicOrderDraft>();
            });

            Dictionary<OfficeKey, IStrategicBrain> brains = BuildPassiveBrainsByOffice(world, (office0, brain));

            // Tick 1: both invalid PostObligations denied; ZERO Acted commits in PullDeltas!
            NjordrTickResult r1 = driver.Step(brains);
            Assert.Empty(r1.AdmittedOrders);
            Assert.Equal(2, r1.DeniedOrders.Count);
            Assert.All(r1.DeniedOrders, d => Assert.Equal(OrderDenialReason.InvalidOrder, d.Reason));

            Al.DeltaBatch d1 = bridge.PullDeltas(0, 512);
            Assert.DoesNotContain(d1.Commits, c => c.Effect is Al.CommitEffect.ActedEffect);

            // Tick 2: valid PostObligations admitted
            NjordrTickResult r2 = driver.Step(brains);
            Assert.Equal(3, r2.AdmittedOrders.Count);

            // Tick 3: failing ContractSettlementOrder + zero-escrow PaidAmount==0L ContractSettlementOrder admitted
            NjordrTickResult r3 = driver.Step(brains);
            Assert.Equal(2, r3.AdmittedOrders.Count);

            // Tick 4: failed DeliveryReceiptRecord keeps validCk Active; zeroEscrowCk settles with no-escrow-settled!
            NjordrTickResult r4 = driver.Step(brains);
            Assert.Contains(r4.FactsOut, f => f.Payload is DeliveryReceiptRecord dr && dr.Commitment == validCk && !dr.Succeeded);
            Assert.Contains(r4.FactsOut, f => f.Payload is DeliveryReceiptRecord dr && dr.Commitment == zeroEscrowCk && dr.Succeeded && dr.ReasonCode == "no-escrow-settled");
            Assert.Single(r4.AppliedCommitmentTransitions, t => t.Commitment == zeroEscrowCk && t.FinalStatus == CommitmentStatus.Cancelled);
            Assert.True(bridge.TryGetCommitment(validCk, out CommitmentRecord recAfterFail));
            Assert.Equal(CommitmentStatus.Active, recAfterFail.Status);

            // Tick 5: retry ContractSettlementOrder admitted (not blocked by stale pending settlement)
            NjordrTickResult r5 = driver.Step(brains);
            Assert.Single(r5.AdmittedOrders);
            Assert.Empty(r5.DeniedOrders);

            // Tick 6: succeeded DeliveryReceiptRecord discharges validCk; admit probeMissingEscrowCk with PaidAmount == 0L
            NjordrTickResult r6 = driver.Step(brains);
            Assert.Contains(r6.FactsOut, f => f.Payload is DeliveryReceiptRecord dr && dr.Commitment == validCk && dr.Succeeded);
            CommitmentTransitionApplied transition = Assert.Single(r6.AppliedCommitmentTransitions);
            Assert.Equal(validCk, transition.Commitment);
            Assert.Equal(CommitmentStatus.Discharged, transition.FinalStatus);
            Assert.True(bridge.TryGetCommitment(validCk, out CommitmentRecord recAfterRetry));
            Assert.Equal(CommitmentStatus.Discharged, recAfterRetry.Status);

            // Tick 7: temporarily supply positive escrow lookup for probeMissingEscrowCk (not in _ledger) with PaidAmount == 0L -> missing-escrow!
            world.AttachCommitmentEscrowLookup(ck => ck == probeMissingEscrowCk ? 250L : bridge.TryGetCommitmentEscrow(ck));
            NjordrTickResult r7 = driver.Step(brains);
            Assert.Contains(r7.FactsOut, f => f.Payload is DeliveryReceiptRecord dr && dr.Commitment == probeMissingEscrowCk && !dr.Succeeded && dr.ReasonCode == "missing-escrow");
            Assert.Empty(r7.AppliedCommitmentTransitions);
            Assert.True(bridge.TryGetCommitment(probeMissingEscrowCk, out CommitmentRecord recStillActive));
            Assert.Equal(CommitmentStatus.Active, recStillActive.Status);
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    [Fact]
    public void ExportOpen_AndReopenSession_MidFlightSettlementAndTransfer_PreserveLtHash16()
    {
        AetherlightBindingTests.InitNativeResolver();

        // Find a seed where side 0 has at least 2 stations in one contested cell (one non-capital for transfer)
        int? foundSeed = null;
        CellKey targetCell = default;
        PlaceKey keepPlace = default;
        PlaceKey transferPlace = default;

        for (int seed = 1; seed <= 32; seed++)
        {
            var (w, dir, _, _, _) = CreateWorld(sideCount: 2, seed: seed, horizonMinutes: 100L);
            try
            {
                ActorKey s0 = w.GetSideActor(0);
                PlaceKey? cap0 = w.GetSideCapital(0);
                foreach (CellKey cell in w.ContestedCells)
                {
                    var s0Places = w.GetPlacesInCell(cell).Where(p => w.GetStationOwner(p) == s0).ToList();
                    var nonCap = s0Places.Where(p => !cap0.HasValue || p != cap0.Value).ToList();
                    if (s0Places.Count >= 2 && nonCap.Count >= 1)
                    {
                        foundSeed = seed;
                        targetCell = cell;
                        transferPlace = nonCap[0];
                        keepPlace = s0Places.First(p => p != transferPlace);
                        break;
                    }
                }

                if (foundSeed.HasValue) break;
            }
            finally
            {
                w.Dispose();
                CleanupScratch(dir);
            }
        }

        Assert.True(foundSeed.HasValue, "Expected a seed in 1..32 with >=2 side-0 stations in one cell.");

        var (worldA, dirA, rootSeedA, rulesA, baseBandsA) = CreateWorld(sideCount: 2, seed: foundSeed.Value, horizonMinutes: 100L);
        var (worldB, dirB, rootSeedB, rulesB, baseBandsB) = CreateWorld(sideCount: 2, seed: foundSeed.Value, horizonMinutes: 100L);
        try
        {
            using AetherlightTickBridge bridgeA = AetherlightTickBridge.Create(worldA, new Al.PrincipalId("owner@aetheria.test"), "Parity Match");
            using AetherlightTickBridge bridgeB = AetherlightTickBridge.Create(worldB, new Al.PrincipalId("owner@aetheria.test"), "Parity Match");

            var driverA = new NjordrTickDriver(worldA, bridgeA, rootSeedA, Nj.TickMinutes.OneMinute, rulesA);
            var driverB = new NjordrTickDriver(worldB, bridgeB, rootSeedB, Nj.TickMinutes.OneMinute, rulesB);

            ActorKey side0 = worldA.GetSideActor(0);
            ActorKey side1 = worldA.GetSideActor(1);
            OfficeKey office0 = AetheriaNjordrWorld.OfficeKeyFor(side0, targetCell);
            CommodityKey comm = baseBandsA.Keys.First();
            var ckMid = new CommitmentKey(side0, "midflight-ck", 0);
            var colonCk = new CommitmentKey(side0, "cmd:with:colon", 0);

            IStrategicBrain MakeMidFlightBrain() => new ScriptedBrain("midflight-script", facts =>
            {
                if (facts.Tick == 1)
                {
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "t1-post", 0),
                            ckMid,
                            new PostObligationOrder(
                                keepPlace,
                                Nj.CommitmentKind.Obligation,
                                side1,
                                new Nj.FictionalMinutes(30),
                                null,
                                DormancyPolicy.SettleFromEscrow,
                                null,
                                comm,
                                2L,
                                80L,
                                targetCell)),
                        new StrategicOrderDraft(
                            new OrderId(office0, "t1-post-colon", 1),
                            colonCk,
                            new PostObligationOrder(
                                keepPlace,
                                Nj.CommitmentKind.Obligation,
                                side1,
                                new Nj.FictionalMinutes(35),
                                null,
                                DormancyPolicy.SettleFromEscrow,
                                null,
                                comm,
                                1L,
                                45L,
                                targetCell)),
                    };
                }

                if (facts.Tick == 2)
                {
                    // Admit BOTH ContractSettlementOrder AND TransferOwnershipOrder right before splitTick=2
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "t2-settle", 0),
                            ckMid,
                            new ContractSettlementOrder(keepPlace, CommitmentStatus.Discharged, side1, 40L, "midflight_settle")),
                        new StrategicOrderDraft(
                            new OrderId(office0, "t2-xfer", 1),
                            new CommitmentKey(side0, "t2-xfer-ck", 0),
                            new TransferOwnershipOrder(transferPlace, side1, receivingOffice: null)),
                    };
                }

                return Array.Empty<StrategicOrderDraft>();
            });

            Dictionary<OfficeKey, IStrategicBrain> brainsA = BuildPassiveBrainsByOffice(worldA, (office0, MakeMidFlightBrain()));
            Dictionary<OfficeKey, IStrategicBrain> brainsB = BuildPassiveBrainsByOffice(worldB, (office0, MakeMidFlightBrain()));

            // Step ticks 1 and 2 (splitTick = 2: ContractSettlementOrder + TransferOwnershipOrder are IN-FLIGHT!)
            for (long t = 1; t <= 2; t++)
            {
                NjordrTickResult rA = driverA.Step(brainsA);
                NjordrTickResult rB = driverB.Step(brainsB);
                Assert.Equal(bridgeA.CurrentHead.StateDigest, bridgeB.CurrentHead.StateDigest);
                Assert.Equal(rA.EconomyDigest, rB.EconomyDigest);
                Assert.Equal(rA.CompositeDigest, rB.CompositeDigest);
            }

            byte[] journalBytes = bridgeB.Export();
            Al.HeadSnapshot snapB = bridgeB.CurrentHead;
            IReadOnlyDictionary<RecordId, StrategicRecord> carriedB = bridgeB.SnapshotRecords();
            Assert.NotEmpty(carriedB);

            // Standalone Open() checks:
            // (a) Mismatched currentTick throws
            Assert.Throws<ArgumentException>(() =>
                AetherlightTickBridge.Open(
                    journalBytes,
                    new Al.OpenMeta(new Al.ExpectedHead(snapB.Revision, snapB.StateDigest)),
                    currentTick: driverB.LogicalTick + 1,
                    carriedRecords: carriedB,
                    out _));

            // (b) Missing incumbent-known carriedRecord fails loud
            var missingCarried = new Dictionary<RecordId, StrategicRecord>(carriedB);
            RecordId removedId = carriedB.Values.First(r => r.Cell == targetCell).Id;
            missingCarried.Remove(removedId);
            Assert.Throws<InvalidOperationException>(() =>
                AetherlightTickBridge.Open(
                    journalBytes,
                    new Al.OpenMeta(new Al.ExpectedHead(snapB.Revision, snapB.StateDigest)),
                    currentTick: driverB.LogicalTick,
                    carriedRecords: missingCarried,
                    out _));

            // (c) Extra un-known carriedRecord is ignored cleanly
            var extraCarried = new Dictionary<RecordId, StrategicRecord>(carriedB);
            var extraId = new RecordId(keepPlace, new Nj.FictionalMinutes(1), 999);
            extraCarried[extraId] = StrategicRecord.CreateOrigin(
                extraId,
                side0,
                targetCell,
                1.0,
                KnowledgeSource.Witnessed(),
                new MarketReportRecord(comm, 10L, 50L, 100L, 0L));

            using (AetherlightTickBridge standalone = AetherlightTickBridge.Open(
                journalBytes,
                new Al.OpenMeta(new Al.ExpectedHead(snapB.Revision, snapB.StateDigest)),
                currentTick: driverB.LogicalTick,
                carriedRecords: extraCarried,
                out Al.HeadSnapshot reopenedHead))
            {
                Assert.Equal(snapB.StateDigest, reopenedHead.StateDigest);
                Assert.Equal(80L, standalone.TryGetCommitmentEscrow(ckMid));
                Assert.True(standalone.TryGetCommitment(colonCk, out CommitmentRecord colonRec));
                Assert.Equal(45L, colonRec.EscrowAmount);
                Assert.Equal(45L, standalone.TryGetCommitmentEscrow(colonCk));
                Assert.False(standalone.SnapshotRecords().ContainsKey(extraId));
            }

            // Failed ReopenSession (missing carriedRecords) MUST be atomic: leave bridgeB intact!
            int preFailRecordCount = bridgeB.SnapshotRecords().Count;
            Assert.Throws<InvalidOperationException>(() =>
                bridgeB.ReopenSession(
                    journalBytes,
                    new Al.OpenMeta(new Al.ExpectedHead(snapB.Revision, snapB.StateDigest)),
                    missingCarried));
            Assert.Equal(preFailRecordCount, bridgeB.SnapshotRecords().Count);
            Assert.Equal(80L, bridgeB.TryGetCommitmentEscrow(ckMid));
            Assert.Equal(45L, bridgeB.TryGetCommitmentEscrow(colonCk));

            // Live ReopenSession() on bridgeB clearing ALL caches & rebuilding from PullDeltas
            Al.HeadSnapshot swappedHead = bridgeB.ReopenSession(
                journalBytes,
                new Al.OpenMeta(new Al.ExpectedHead(snapB.Revision, snapB.StateDigest)),
                carriedB);
            Assert.Equal(bridgeA.CurrentHead.StateDigest, swappedHead.StateDigest);
            Assert.Equal(45L, bridgeB.TryGetCommitmentEscrow(colonCk));

            // Step ticks 3..6: both in-flight ContractSettlementOrder & TransferOwnershipOrder reconcile identically!
            for (long t = 3; t <= 6; t++)
            {
                NjordrTickResult rA = driverA.Step(brainsA);
                NjordrTickResult rB = driverB.Step(brainsB);
                Assert.Equal(bridgeA.CurrentHead.StateDigest, bridgeB.CurrentHead.StateDigest);
                Assert.Equal(rA.AuthorityDigest, rB.AuthorityDigest);
                Assert.Equal(rA.EconomyDigest, rB.EconomyDigest);
                Assert.Equal(rA.CompositeDigest, rB.CompositeDigest);

                if (t == 3)
                {
                    Assert.Single(rB.AppliedTransfers);
                    Assert.Single(rB.AppliedCommitmentTransitions);
                }
            }
        }
        finally
        {
            worldA.Dispose();
            worldB.Dispose();
            CleanupScratch(dirA);
            CleanupScratch(dirB);
        }
    }

    [Fact]
    public void OwnershipChanged_TransfersPlaceSubtreeAuthority_AndHandlesNpcSource()
    {
        AetherlightBindingTests.InitNativeResolver();

        // Find a seed with a contested cell containing >=2 side-0 stations AND >=1 NPC-owned station
        int? foundSeed = null;
        CellKey cell = default;
        PlaceKey side0Place = default;
        PlaceKey npcPlace = default;

        for (int seed = 1; seed <= 32; seed++)
        {
            var (w, dir, _, _, _) = CreateWorld(sideCount: 2, seed: seed, horizonMinutes: 50L);
            try
            {
                ActorKey s0 = w.GetSideActor(0);
                ActorKey s1 = w.GetSideActor(1);
                PlaceKey? cap0 = w.GetSideCapital(0);

                foreach (CellKey c in w.ContestedCells)
                {
                    PlaceKey? s0NonCap = null;
                    PlaceKey? npcP = null;
                    foreach (PlaceKey p in w.GetPlacesInCell(c))
                    {
                        ActorKey owner = w.GetStationOwner(p);
                        if (owner == s0 && (!cap0.HasValue || p != cap0.Value) && !s0NonCap.HasValue)
                        {
                            s0NonCap = p;
                        }
                        else if (owner != s0 && owner != s1 && !npcP.HasValue)
                        {
                            npcP = p;
                        }
                    }

                    if (s0NonCap.HasValue && npcP.HasValue)
                    {
                        foundSeed = seed;
                        cell = c;
                        side0Place = s0NonCap.Value;
                        npcPlace = npcP.Value;
                        break;
                    }
                }

                if (foundSeed.HasValue) break;
            }
            finally
            {
                w.Dispose();
                CleanupScratch(dir);
            }
        }

        Assert.True(foundSeed.HasValue, "Expected a seed in 1..32 with a contested cell holding both a side-0 station and an NPC station.");

        var (world, scratchDir, rootSeed, rules, baseBands) = CreateWorld(sideCount: 2, seed: foundSeed.Value, horizonMinutes: 50L);
        try
        {
            using AetherlightTickBridge bridge = AetherlightTickBridge.Create(
                world,
                new Al.PrincipalId("owner@aetheria.test"),
                "Ownership Transfer S1");

            ActorKey side0 = world.GetSideActor(0);
            ActorKey side1 = world.GetSideActor(1);
            OfficeKey office0 = AetheriaNjordrWorld.OfficeKeyFor(side0, cell);
            OfficeKey office1 = AetheriaNjordrWorld.OfficeKeyFor(side1, cell);
            CommodityKey comm = baseBands.Keys.First();

            Assert.True(bridge.TryGetOfficeInstitution(office0, out Al.SubjectId office0Inst));
            Assert.True(bridge.TryGetOfficeInstitution(office1, out Al.SubjectId office1Inst));
            Assert.True(bridge.TryGetOfficeIncumbent(office0, out Al.SubjectId inc0));
            Assert.True(bridge.TryGetPlaceEntity(side0Place, out Al.EntityId side0PlaceEnt));
            Assert.True(bridge.TryGetAffordance(OrderKind.PriceBand, out Al.AffordanceId priceBandAff));
            Assert.False(bridge.TryGetStationAuthorityHolder(npcPlace, out _));

            var npcTransferRecord = StrategicRecord.CreateOrigin(
                new RecordId(npcPlace, new Nj.FictionalMinutes(4), 99),
                issuerActor: null,
                originCell: cell,
                confidence: 1.0,
                source: KnowledgeSource.Witnessed(),
                payload: new OwnershipChangedRecord(npcPlace, previousOwner: null, newOwner: side1, causeOrder: null));

            var proxyWorld = new InjectingWorldProxy(world, t => t == 4 ? new[] { npcTransferRecord } : Array.Empty<StrategicRecord>());
            var driver = new NjordrTickDriver(proxyWorld, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);

            var brain0 = new ScriptedBrain("side0-xfer", facts =>
            {
                if (facts.Tick == 1)
                {
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "xfer-s0-s1", 0),
                            new CommitmentKey(side0, "ck-xfer", 0),
                            new TransferOwnershipOrder(side0Place, side1, receivingOffice: office1)),
                    };
                }

                if (facts.Tick == 3)
                {
                    // Old office0 tries to order side0Place after transfer -> must be denied OutsideJurisdiction
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office0, "post-xfer-old", 0),
                            new CommitmentKey(side0, "ck-old", 0),
                            new PriceBandOrder(side0Place, comm, 10L, 50L, 10L)),
                    };
                }

                return Array.Empty<StrategicOrderDraft>();
            });

            var brain1 = new ScriptedBrain("side1-act", facts =>
            {
                if (facts.Tick == 3)
                {
                    // New office1 orders transferred station -> must be admitted!
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office1, "post-xfer-new", 0),
                            new CommitmentKey(side1, "ck-new", 0),
                            new PriceBandOrder(side0Place, comm, 10L, 50L, 10L)),
                    };
                }

                if (facts.Tick == 4)
                {
                    // After NPC->side transfer ingested in Pass 1 of tick 4, side1 immediately acts on npcPlace!
                    return new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(office1, "act-on-npc-place", 0),
                            new CommitmentKey(side1, "ck-npc-act", 0),
                            new PriceBandOrder(npcPlace, comm, 10L, 50L, 10L)),
                    };
                }

                return Array.Empty<StrategicOrderDraft>();
            });

            Dictionary<OfficeKey, IStrategicBrain> brains = BuildPassiveBrainsByOffice(world, (office0, brain0), (office1, brain1));

            driver.Step(brains); // Tick 1: TransferOwnershipOrder admitted
            NjordrTickResult r2 = driver.Step(brains); // Tick 2: OwnershipChangedRecord applied -> revoke office0Inst, grant office1Inst
            OwnershipTransferApplied applied = Assert.Single(r2.AppliedTransfers);
            Assert.Equal(side0Place, applied.Place);
            Assert.Equal(side1, applied.NewOwner);
            Assert.Equal(office1, applied.AssignedOffice);
            Assert.True(bridge.TryGetStationAuthorityHolder(side0Place, out Al.SubjectId newHolder));
            Assert.Equal(office1Inst, newHolder);
            Assert.NotEqual(office0Inst, newHolder);

            NjordrTickResult r3 = driver.Step(brains); // Tick 3: old denied, new admitted
            Assert.Single(r3.DeniedOrders, d => d.Office == office0 && d.Reason == OrderDenialReason.OutsideJurisdiction);
            Assert.Single(r3.AdmittedOrders, o => o.Office == office1 && o.Payload.ScopePlace == side0Place);

            // Direct raw Act check on old incumbent confirms Rust NotAuthorized and zero OverlappingJurisdiction
            byte[] oldRawPayload = AetherlightOrderCodec.Encode(
                new OrderId(office0, "raw-old-after-xfer", 0),
                new CommitmentKey(side0, "ck-raw-old", 0),
                new PriceBandOrder(side0Place, comm, 10L, 50L, 10L));
            var notAuthEx = Assert.Throws<Al.AetherlightException>(() =>
                bridge.SubmitRawActForTest(inc0, priceBandAff, side0PlaceEnt, oldRawPayload));
            Assert.Equal(Al.AlStatus.ActionRejected, notAuthEx.Status);
            Assert.Contains(notAuthEx.ActionMismatches, m => m.Kind == Al.ActionMismatchKind.NotAuthorized);

            // Tick 4: NPC->side transfer skips revoke (no NoOperationEffect) and grants to side1's cell officeInst
            NjordrTickResult r4 = driver.Step(brains);
            Assert.Single(r4.AppliedTransfers, t => t.Place == npcPlace && t.NewOwner == side1);
            Assert.Empty(r4.DeniedOrders);
            Assert.Single(r4.AdmittedOrders, o => o.Payload.ScopePlace == npcPlace);
            Assert.True(bridge.TryGetStationAuthorityHolder(npcPlace, out Al.SubjectId npcNewHolder));
            Assert.Equal(office1Inst, npcNewHolder);
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    [Fact]
    public void UnwiredOrderKind_RefusedDeterministically()
    {
        AetherlightBindingTests.InitNativeResolver();

        var (world, scratchDir, rootSeed, rules, baseBands) = CreateWorld(sideCount: 2, seed: 1, horizonMinutes: 20L);
        try
        {
            using AetherlightTickBridge bridge = AetherlightTickBridge.Create(
                world,
                new Al.PrincipalId("owner@aetheria.test"),
                "Unwired OrderKind S1");

            ActorKey side0 = world.GetSideActor(0);
            CellKey cell0 = world.ContestedCells[0];
            OfficeKey office0 = AetheriaNjordrWorld.OfficeKeyFor(side0, cell0);
            PlaceKey place0 = world.GetPlacesInCell(cell0).First(p => world.GetStationOwner(p) == side0);
            CommodityKey comm = baseBands.Keys.First();

            var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);
            var unwiredBrain = new ScriptedBrain("unwired-ration", facts => new[]
            {
                new StrategicOrderDraft(
                    new OrderId(office0, "ration-1", 0),
                    new CommitmentKey(side0, "ck-ration", 0),
                    new PopulationRationOrder(new FacilitySlot(place0, 0), comm, 0.5)),
            });

            NjordrTickResult res = driver.Step(BuildPassiveBrainsByOffice(world, (office0, unwiredBrain)));
            Assert.Empty(res.AdmittedOrders);
            DeniedOrder denied = Assert.Single(res.DeniedOrders);
            Assert.Equal(OrderDenialReason.WrongOrderKind, denied.Reason);
            Assert.Equal(OrderKind.PopulationRation, denied.Kind);

            Al.DeltaBatch deltas = bridge.PullDeltas(0, 512);
            Assert.DoesNotContain(deltas.Commits, c => c.Effect is Al.CommitEffect.ActedEffect);
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    private static ulong DigestOf<T>(T value) where T : INjordrDigestible
    {
        NjordrDigest d = NjordrDigest.Create();
        value.WriteTo(ref d);
        return d.Finish();
    }
}
