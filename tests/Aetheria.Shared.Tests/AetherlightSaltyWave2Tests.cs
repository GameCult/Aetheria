using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Hamr;
using GameCult.Njordr;
using GameCult.Valhalla;
using UniRx;
using Xunit;
using Al = Aetheria.Aetherlight;
using Nj = GameCult.Njordr;
using static CultMath.math;
using int2 = CultMath.int2;

public sealed class AetherlightSaltyWave2Tests : IClassFixture<ArenaAssetsFixture>, IDisposable
{
    static AetherlightSaltyWave2Tests()
    {
        AetherlightBindingTests.InitNativeResolver();
    }

    private readonly AetheriaArenaAssets _assets;
    private readonly TempDirectory _temp = new TempDirectory("aetheria-salty-w2-");
    private string Root => _temp.Path;
    private string CatalogPath => Path.Combine(Root, "Aetheria.cc");
    private string RunPath => Path.Combine(Root, "run.cc");

    public AetherlightSaltyWave2Tests(ArenaAssetsFixture fixture)
    {
        _assets = fixture.Assets;
    }

    public void Dispose() => _temp.Dispose();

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
        private readonly Func<long, Nj.FictionalMinutes, IEnumerable<StrategicRecord>> _extraFacts;

        public InjectingWorldProxy(INjordrWorld inner, Func<long, Nj.FictionalMinutes, IEnumerable<StrategicRecord>> extraFacts)
        {
            _inner = inner;
            _extraFacts = extraFacts;
        }

        public WorldTickResult Step(
            long tick,
            Nj.FictionalMinutes now,
            Nj.TickMinutes tickSpan,
            System.Collections.ObjectModel.ReadOnlyCollection<StrategicOrder> admittedOrders,
            ulong tickSeed)
        {
            WorldTickResult res = _inner.Step(tick, now, tickSpan, admittedOrders, tickSeed);
            var combined = new List<StrategicRecord>(res.FactsOut);
            combined.AddRange(_extraFacts(tick, now));
            combined.Sort((a, b) => a.Id.CompareTo(b.Id));
            return new WorldTickResult(combined, res.EconomyDigest);
        }
    }

    private sealed class CombatFixture : IDisposable
    {
        public CultCache Cache;
        public Galaxy Galaxy;
        public ItemManager Items;
        public Faction FreewayFaction;
        public Faction HarborFaction;
        public Zone Zone0;
        public OrbitalEntity Station0;
        public HullData SkiffHull;

        public void Dispose() => Cache?.Dispose();
    }

    private CombatFixture BuildCombatFixture()
    {
        var shape = new Shape(4, 4);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;

        CultRecordKey orbitKey;
        using (var setup = AetheriaStores.Open(CatalogPath, catalogWritable: true, registry: TestCatalog.Registry()))
        {
            var hubKind = setup.Upsert(new StationKindData { Name = "Waystation" });
            setup.Commit(batch =>
            {
                batch.Upsert(new VerseGrammar { Revision = 1 });
                batch.Upsert(new Faction { Name = "Freeway Guild", ShortName = "FWG" });
                batch.Upsert(new Faction { Name = "Harbor Authority", ShortName = "HBA" });
                batch.Upsert(new HullData
                {
                    Name = "Skiff",
                    HullType = HullType.Ship,
                    Shape = shape,
                    Durability = 100,
                    Mass = 100,
                });
                batch.Upsert(new HullData
                {
                    Name = "Hub",
                    HullType = HullType.Station,
                    Kind = hubKind,
                    Shape = shape,
                    Durability = 500,
                    Mass = 1000,
                });
                batch.Upsert(new DockingBayData
                {
                    Name = "Berth",
                    Shape = new Shape(),
                    InteriorShape = shape,
                    MaxSize = new int2(4, 4),
                    Mass = 5,
                });
            });
        }

        var cache = AetheriaStores.Open(CatalogPath, RunPath, registry: TestCatalog.Registry());
        var factions = cache.GetAll<Faction>().OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        var freeway = factions.Single(f => f.Name == "Freeway Guild");
        var harbor = factions.Single(f => f.Name == "Harbor Authority");
        var skiffHull = cache.GetByName<HullData>("Skiff");
        var hubHull = cache.GetByName<HullData>("Hub");
        var berthData = cache.GetByName<DockingBayData>("Berth");
        orbitKey = cache.Upsert(new OrbitData { Distance = 80f }).Key;

        var savedGame = new SavedGame
        {
            InfluenceScale = 1f,
            Factions = new[] { cache.RefOf(freeway), cache.RefOf(harbor) },
            Relationships = new[] { FactionRelationship.Neutral, FactionRelationship.Neutral },
            HomeZones = new Dictionary<int, int> { { 0, 0 }, { 1, 0 } },
            BossZones = new Dictionary<int, int>(),
            DiscoveredZones = new[] { 0 },
            VisitedZones = new[] { 0 },
            ActionBarBindings = Array.Empty<SavedActionBarBinding>(),
            Exit = -1,
            Seed = 77u,
        };

        var savedZones = new[]
        {
            new SavedZone
            {
                Name = "Outer Rim",
                Position = float2(0, 0),
                AdjacentZones = Array.Empty<int>(),
                Factions = new[] { 0, 1 },
                Owner = 0,
                Contents = new ZonePack { Orbits = { new CultRecordRef<OrbitData>(orbitKey) } },
            },
        };

        RunSave.Commit(cache, savedGame, savedZones, new ProvenanceLedger());
        var galaxy = new Galaxy(cache, cache.GetGlobal<SavedGame>(), _ => { });
        var items = new ItemManager(1u, cache, RunSave.Lots(cache), TestCatalog.TestSettings(), _ => { });

        var zone0 = new Zone(items, new PlanetSettings(), galaxy.Zones[0].PackedContents, galaxy.Zones[0], galaxy);
        galaxy.Zones[0].Contents = zone0;

        var stationLot = items.CreateLot(hubHull, cache.RefOf(freeway), 0.5f);
        var stationHull = (EquippableItem)items.CreateInstance(stationLot);
        var station = new OrbitalEntity(items, zone0, stationHull, orbitKey, new EntitySettings())
        {
            Name = "Rim Station",
            Faction = freeway,
        };
        var berthLot = items.CreateLot(berthData, cache.RefOf(freeway), 0.5f);
        Assert.True(station.TryEquip((EquippableItem)items.CreateInstance(berthLot), new int2(1, 1)));
        zone0.Admit(station, piloted: false);

        return new CombatFixture
        {
            Cache = cache,
            Galaxy = galaxy,
            Items = items,
            FreewayFaction = freeway,
            HarborFaction = harbor,
            Zone0 = zone0,
            Station0 = station,
            SkiffHull = skiffHull,
        };
    }

    private static Ship SpawnShip(CombatFixture f, Faction faction, string name)
    {
        var lot = f.Items.CreateLot(f.SkiffHull, f.Cache.RefOf(faction), 0.5f);
        var hull = (EquippableItem)f.Items.CreateInstance(lot);
        var ship = new Ship(f.Items, f.Zone0, hull, new EntitySettings())
        {
            Name = name,
            Faction = faction,
        };
        f.Zone0.Admit(ship, piloted: false);
        return ship;
    }

    private sealed class TickSpanWorldProxy : INjordrWorld
    {
        private readonly INjordrWorld _inner;
        private readonly long _suppressDeliveryAtTick;

        public TickSpanWorldProxy(INjordrWorld inner, long suppressDeliveryAtTick = -1L)
        {
            _inner = inner;
            _suppressDeliveryAtTick = suppressDeliveryAtTick;
        }

        public WorldTickResult Step(
            long tick,
            Nj.FictionalMinutes now,
            Nj.TickMinutes tickSpan,
            System.Collections.ObjectModel.ReadOnlyCollection<StrategicOrder> admittedOrders,
            ulong tickSeed)
        {
            // AetheriaNjordrWorld enforces 1m step spans (now == tick) internally, while
            // AetherlightTickBridge and NjordrTickDriver support arbitrary tickSpan up to 525,600m.
            WorldTickResult res = _inner.Step(tick, new Nj.FictionalMinutes(tick), Nj.TickMinutes.OneMinute, admittedOrders, tickSeed);
            if (tick != _suppressDeliveryAtTick)
            {
                return res;
            }

            var filtered = res.FactsOut.Where(r => !(r.Payload is DeliveryReceiptRecord)).ToList();
            return new WorldTickResult(filtered, res.EconomyDigest);
        }
    }

    private sealed class SeededCastScenario : Scenario
    {
        private static readonly GalaxyCast CastDef = new GalaxyCast
        {
            ProtagonistFaction = "Pirates",
            AntagonistFaction = "Zhe",
            BufferFaction = "Luc",
            NeutralFactions = new[] { "Aero" },
            QuestFaction = null,
            ZoneCount = 16,
            LinkDensity = 0.5f,
            InfluenceScale = 0.5f,
        };

        public override string Name => "SaltyW2 Scenario";
        public override string Id => "salty-w2-scenario";
        public override string Brief => "Wave 2 HAMR test galaxy";
        public override uint Seed => 42u;
        public override bool Ambient => false;
        public override bool Saved => false;
        public override bool HasEntrancePreference => false;
        public override Galaxy Generate(GalaxyStage stage) => stage.Cast(CastDef);
        public override void Stage(ScenarioStage stage) { }
    }

    private static (AetheriaNjordrWorld World, string ScratchDir, ulong RootSeed, NjordrMatchRules Rules, IReadOnlyDictionary<CommodityKey, PriceBand> BaseBands)
        CreateNjordrWorld(int sideCount = 2, int seed = 1, long horizonMinutes = 20_000L)
    {
        string repoRoot = TestCatalog.FindRepoRoot();
        string scratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aetheria-salty-w2-nj-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string composedCatalogPath = AetherDb.ComposeBooted(repoRoot, scratchDir);
            string runCcPath = Path.Combine(scratchDir, "run.cc");
            var sides = new SideSpec[sideCount];
            var bots = new string[sideCount];
            for (int s = 0; s < sideCount; s++)
            {
                sides[s] = new SideSpec("contender", 1);
                bots[s] = $"script-{s}";
            }

            var fixture = new MatchFixture(0, "demo-terminus", seed, string.Empty, sides, bots);
            ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);
            var rules = new NjordrMatchRules(horizonMinutes, 0.75);
            var authored = AuthoredSettings.Load(repoRoot);
            string startingHull = AetheriaNjordrWorld.ReadStartingHullName(repoRoot);

            var world = new AetheriaNjordrWorld(
                repoRoot,
                composedCatalogPath,
                runCcPath,
                fixture,
                rootSeed,
                authored,
                startingHull,
                rules,
                AetheriaGateConfig.Closed);

            IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
                AetheriaStrategicHost.CreateCatalogQuartermasterConfig(repoRoot).BaseBands;
            return (world, scratchDir, rootSeed, rules, baseBands);
        }
        catch
        {
            try { Directory.Delete(scratchDir, recursive: true); } catch (IOException) { }
            throw;
        }
    }

    private static void CleanupScratch(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch (IOException) { }
    }

    private static Dictionary<OfficeKey, IStrategicBrain> PassiveBrains(
        AetheriaNjordrWorld world,
        OfficeKey? scriptedOffice = null,
        Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> decide = null)
    {
        var brains = new Dictionary<OfficeKey, IStrategicBrain>();
        for (int s = 0; s < world.SideCount; s++)
        {
            ActorKey actor = world.GetSideActor(s);
            foreach (CellKey cell in world.AllCells)
            {
                OfficeKey ok = AetheriaNjordrWorld.OfficeKeyFor(actor, cell);
                brains[ok] = (scriptedOffice.HasValue && ok == scriptedOffice.Value && decide != null)
                    ? (IStrategicBrain)new ScriptedBrain("scripted", decide)
                    : PassiveBaselineBrain.Instance;
            }
        }

        return brains;
    }

    private static (OfficeKey Office, Nj.PlaceKey Place, CellKey Cell, ActorKey Side0, ActorKey Side1, CommodityKey Commodity)
        PickOwnedStation(AetheriaNjordrWorld world, IReadOnlyDictionary<CommodityKey, PriceBand> baseBands)
    {
        ActorKey side0 = world.GetSideActor(0);
        ActorKey side1 = world.GetSideActor(1);
        Nj.PlaceKey place = world.GetAllPlaces().First(p => world.GetStationOwner(p) == side0);
        CellKey cell = world.GetPlaceCell(place);
        OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(side0, cell);
        CommodityKey comm = baseBands.Keys.First();
        return (office, place, cell, side0, side1, comm);
    }

    private static StrategicOrderDraft MakePostObligation(
        OfficeKey office,
        string cmdId,
        uint seq,
        Nj.CommitmentKey ck,
        Nj.PlaceKey place,
        ActorKey counterparty,
        Nj.FictionalMinutes dueAt,
        CommodityKey comm,
        long escrow = 50L,
        CellKey? escrowCell = null)
    {
        return new StrategicOrderDraft(
            new OrderId(office, cmdId, seq),
            ck,
            new PostObligationOrder(
                place,
                Nj.CommitmentKind.Obligation,
                counterparty,
                dueAt,
                null,
                DormancyPolicy.SettleFromEscrow,
                null,
                comm,
                1L,
                escrow,
                escrowCell));
    }

    private static StrategicOrderDraft MakeContractSettlement(
        OfficeKey office,
        string cmdId,
        uint seq,
        Nj.CommitmentKey ck,
        Nj.PlaceKey place,
        ActorKey recipient,
        long payout,
        CommitmentStatus finalStatus)
    {
        return new StrategicOrderDraft(
            new OrderId(office, cmdId, seq),
            ck,
            new ContractSettlementOrder(place, finalStatus, recipient, payout, "w2_settle"));
    }

    // =========================================================================
    // P0 #1: Uncompacted >64 MiB journal compacts cleanly & round-trips reload
    // =========================================================================

    [Fact]
    public void P0_1_CompactedJournal_Past64MiBUncompacted_SavesReloadsAndReattachesCleanly()
    {
        var (world, scratchDir, rootSeed, rules, baseBands) = CreateNjordrWorld(horizonMinutes: 50_000L);
        try
        {
            var (office, place, cell, side0, side1, comm) = PickOwnedStation(world, baseBands);
            Faction pilotFaction = world.GetSideFaction(0);

            using var host = AetherlightRunHost.CreateForRun(
                world.Cache,
                world.Galaxy,
                pilots: new[] { new RunPilotSeed("marathon-pilot", "MarathonPilot", pilotFaction, zoneIndex: 0) },
                extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());

            using var bridge = AetherlightTickBridge.AttachToRunHost(host, world);
            var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);

            var activeCk = new Nj.CommitmentKey(side0, "marathon-active-ck", 0u);
            var brains = PassiveBrains(world, office, facts =>
            {
                if (facts.Tick == 1)
                {
                    return new[]
                    {
                        MakePostObligation(office, "t1-post", 0u, activeCk, place, side1, new Nj.FictionalMinutes(40_000), comm, escrow: 75L, escrowCell: cell),
                    };
                }

                return Array.Empty<StrategicOrderDraft>();
            });

            // Tick 1: create an active escrowed commitment on the bridge.
            driver.Step(brains);
            Assert.Equal(75L, bridge.TryGetCommitmentEscrow(activeCk));

            // Emit 7,500 order-bearing pilot Act commits with 4 KiB payloads -> >68 MiB raw uncompacted v1 bytes!
            SubjectId pilot = host.LookupPilot("marathon-pilot");
            ObserverSnapshot pilotSnap = host.Observer.GetKnowledge(pilot);
            AffordanceId acceptAff = pilotSnap.Affordances.Single(a => a.Kind.Value == "accept_contract").Id;

            byte[] payload = new byte[4096];
            for (int i = 0; i < 7_500; i++)
            {
                payload[0] = (byte)(i & 0xff);
                payload[1] = (byte)((i >> 8) & 0xff);
                host.SubmitPlay(NarrativeCommand.Act(
                    actor: pilot,
                    affordance: acceptAff,
                    orderPayload: payload));
            }

            // Advance one more tick and capture run state.
            driver.Step(brains);
            ulong revBeforeSave = host.HeadRevision;
            string digestBeforeSave = host.Observer.GetHead().StateDigest;
            IReadOnlyDictionary<RecordId, StrategicRecord> carried = bridge.SnapshotRecords();

            AetherlightRunState savedState = host.CaptureRunState();
            Assert.NotNull(savedState.JournalBytes);
            Assert.True(
                savedState.JournalBytes.Length < 1_048_576,
                $"Expected compacted >68 MiB uncompacted journal well below 1 MiB (and << 64 MiB MAX_JOURNAL_BYTES), got {savedState.JournalBytes.Length} bytes.");

            // Persist through RunSave and reload via AetherlightRunHost.Load + bridge.ReattachRunHost.
            var stubSavedGame = world.Cache.GetGlobal<SavedGame>() ?? new SavedGame { Seed = 1u };
            RunSave.Commit(
                world.Cache,
                stubSavedGame,
                Array.Empty<SavedZone>(),
                new ProvenanceLedger(),
                savedState);

            using var reloadedHost = AetherlightRunHost.Load(world.Cache);
            Assert.Equal(revBeforeSave, reloadedHost.HeadRevision);
            Assert.Equal(digestBeforeSave, reloadedHost.Observer.GetHead().StateDigest);
            Assert.Equal(pilot, reloadedHost.LookupPilot("marathon-pilot"));

            HeadSnapshot reattachedHead = bridge.ReattachRunHost(reloadedHost, world, carried);
            Assert.Equal(revBeforeSave, reattachedHead.Revision);
            Assert.Equal(digestBeforeSave, reattachedHead.StateDigest);
            Assert.Equal(75L, bridge.TryGetCommitmentEscrow(activeCk));

            // Continue stepping and re-saving after reload on the compacted world!
            driver.Step(brains);
            AetherlightRunState resavedState = reloadedHost.CaptureRunState();
            Assert.True(resavedState.JournalBytes.Length < 1_048_576);
            Assert.True(reloadedHost.HeadRevision > revBeforeSave);

            RunSave.Commit(
                world.Cache,
                stubSavedGame,
                Array.Empty<SavedZone>(),
                new ProvenanceLedger(),
                resavedState);

            using var reloadedAgain = AetherlightRunHost.Load(world.Cache);
            Assert.Equal(reloadedHost.HeadRevision, reloadedAgain.HeadRevision);
            Assert.Equal(reloadedHost.Observer.GetHead().StateDigest, reloadedAgain.Observer.GetHead().StateDigest);
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    // =========================================================================
    // P0 #2A: Pilot accept_contract never bricks AetherlightTickBridge reload
    // =========================================================================

    [Fact]
    public void P0_2A_TickBridge_PilotAcceptContract_RoundTripsReattachAndOpenWithoutError()
    {
        var (world, scratchDir, rootSeed, rules, baseBands) = CreateNjordrWorld();
        try
        {
            Faction pilotFaction = world.GetSideFaction(0);

            var acceptStorylet = new StoryletDefinition(
                new StoryletId("w2_accept_contract"),
                1u,
                StarterPatternIds.DiscretionOrCapabilityStreak,
                DeliverySurface.ContractBoard,
                FactionVoiceTag.Default,
                SiftRole.Subject,
                new[]
                {
                    new RoleRequirement(SiftRole.Subject, RoleValueKind.Subject),
                    new RoleRequirement(SiftRole.Aspect, RoleValueKind.Aspect),
                    new RoleRequirement(SiftRole.EvidenceFact1, RoleValueKind.Entity),
                },
                "Contract Offer: {subject}",
                "Contract available for {subject} ({evidence_fact_1}).",
                cooldownMinutes: 0UL,
                repeatability: StoryletRepeatability.OncePerThread,
                specificityBonus: 5,
                actions: new[]
                {
                    new StoryletActionSpec(
                        actionId: "accept_contract",
                        labelTemplate: "Accept Contract",
                        affordanceKindName: new AffordanceKindName("accept_contract"),
                        requiresOrderPayload: true),
                });

            var catalog = new StoryletCatalog(new[] { acceptStorylet });

            using var host = AetherlightRunHost.CreateForRun(
                world.Cache,
                world.Galaxy,
                pilots: new[] { new RunPilotSeed("pilot-contract", "Vex", pilotFaction, zoneIndex: 0) },
                storylets: catalog,
                extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());

            using var bridge = AetherlightTickBridge.AttachToRunHost(host, world);
            var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);
            var brains = PassiveBrains(world);

            driver.Step(brains);

            SubjectId pilot = host.LookupPilot("pilot-contract");
            for (int i = 1; i <= 3; i++)
            {
                host.DeclareClaimedReputation(
                    pilot,
                    ReputationAspect.Capability,
                    $"w2-job-{i}",
                    $"Job {i}",
                    new Statement($"Completed clean run {i}."),
                    deliverTo: new[] { pilot });
            }

            var binding = new AetheriaNarrativeBinding(pilot, host);
            WovenBeat beat = Assert.Single(binding.QueryBeats(DeliverySurface.ContractBoard));
            ProposedWeaverAction acceptAction = Assert.Single(beat.ProposedActions);
            Assert.True(acceptAction.RequiresOrderPayload);

            // Cinder P0 #2 exact repro: execute pilot accept_contract with raw payload "order-manifest-42", flush, save, ReattachRunHost.
            byte[] rawPayload = Encoding.UTF8.GetBytes("order-manifest-42");
            SubmitReceipt receipt = binding.ExecuteAction(acceptAction, host.HeadRevision, rawPayload);
            Assert.True(receipt.EventId.HasValue);
            host.MarkBeatDelivered(beat);
            host.FlushPendingNarrativeOutcomes();

            AetherlightRunState saved = host.CaptureRunState();
            IReadOnlyDictionary<RecordId, StrategicRecord> carried = bridge.SnapshotRecords();
            RunSave.Commit(
                world.Cache,
                world.Cache.GetGlobal<SavedGame>() ?? new SavedGame { Seed = 1u },
                Array.Empty<SavedZone>(),
                new ProvenanceLedger(),
                saved);

            using var reloadedHost = AetherlightRunHost.Load(world.Cache, storylets: catalog);
            HeadSnapshot head = bridge.ReattachRunHost(reloadedHost, world, carried);
            Assert.Equal(saved.ExpectedRevision, head.Revision);
            Assert.Equal(saved.ExpectedStateDigest, head.StateDigest);

            // Standalone AetherlightTickBridge.Open MUST also succeed cleanly over the pilot accept_contract journal!
            using var standalone = AetherlightTickBridge.Open(
                saved.JournalBytes,
                new Al.OpenMeta(new Al.ExpectedHead(saved.ExpectedRevision, saved.ExpectedStateDigest)),
                currentTick: bridge.LogicalTick,
                currentNow: bridge.Now,
                carriedRecords: carried,
                out HeadSnapshot standaloneHead);
            Assert.Equal(saved.ExpectedStateDigest, standaloneHead.StateDigest);

            // Bridge continues stepping strategic ticks cleanly after reload.
            driver.Step(brains);
            Assert.Equal(2L, bridge.LogicalTick);
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    // =========================================================================
    // P0 #2B: tickSpan > 1 decouples logical ticks from FictionalMinutes
    // =========================================================================

    [Fact]
    public void P0_2B_TickBridge_TickSpan60_ReopenReattachAndOneTickExpiryUseLogicalTicks()
    {
        var (world, scratchDir, rootSeed, rules, baseBands) = CreateNjordrWorld(horizonMinutes: 100_000L);
        try
        {
            var (office, place, cell, side0, side1, comm) = PickOwnedStation(world, baseBands);
            var span60 = new Nj.TickMinutes(60);
            var ck = new Nj.CommitmentKey(side0, "span60-ck", 0u);

            // Part 1: Standalone Create -> step with tickSpan=60 -> ReopenSession + Open validation.
            using (var bridge = AetherlightTickBridge.Create(world, new Al.PrincipalId("owner@aetheria.test"), "Span60 Standalone"))
            {
                var spanProxy1 = new TickSpanWorldProxy(world);
                var driver = new NjordrTickDriver(spanProxy1, bridge, rootSeed, span60, rules);
                var brains = PassiveBrains(world);

                driver.Step(brains);
                Assert.Equal(1L, bridge.LogicalTick);
                Assert.Equal(60L, bridge.Now.Value);

                byte[] exported = bridge.Export();
                HeadSnapshot snap = bridge.CurrentHead;
                IReadOnlyDictionary<RecordId, StrategicRecord> carried = bridge.SnapshotRecords();

                // Cinder P0 #2 repro #2: ReopenSession with _logicalTick=1, head.Now=60 MUST succeed!
                HeadSnapshot reopened = bridge.ReopenSession(
                    exported,
                    new Al.OpenMeta(new Al.ExpectedHead(snap.Revision, snap.StateDigest)),
                    carried);
                Assert.Equal(snap.StateDigest, reopened.StateDigest);
                Assert.Equal(1L, bridge.LogicalTick);
                Assert.Equal(60L, bridge.Now.Value);

                // Mismatched logical tick or fictional minutes MUST still fail loud!
                Assert.Throws<ArgumentException>(() =>
                    AetherlightTickBridge.Open(
                        exported,
                        new Al.OpenMeta(new Al.ExpectedHead(snap.Revision, snap.StateDigest)),
                        currentTick: 2L,
                        currentNow: new Nj.FictionalMinutes(60),
                        carriedRecords: carried,
                        out _));

                Assert.Throws<ArgumentException>(() =>
                    AetherlightTickBridge.Open(
                        exported,
                        new Al.OpenMeta(new Al.ExpectedHead(snap.Revision, snap.StateDigest)),
                        currentTick: 1L,
                        currentNow: new Nj.FictionalMinutes(61),
                        carriedRecords: carried,
                        out _));
            }

            // Part 2: ReattachRunHost with tickSpan=60 and an unconsumed pending settlement expires on tick N+1 (NOT tick 60*N!).
            var (world2, scratchDir2, rootSeed2, rules2, baseBands2) = CreateNjordrWorld(horizonMinutes: 100_000L);
            try
            {
                var (office2, place2, cell2, side0_2, side1_2, comm2) = PickOwnedStation(world2, baseBands2);
                var ck2 = new Nj.CommitmentKey(side0_2, "span60-ck2", 0u);
                using var host = AetherlightRunHost.CreateForRun(
                    world2.Cache,
                    world2.Galaxy,
                    extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());
                using var attachedBridge = AetherlightTickBridge.AttachToRunHost(host, world2);
                var suppressProxy = new TickSpanWorldProxy(world2, suppressDeliveryAtTick: 3L);
                var attachedDriver = new NjordrTickDriver(suppressProxy, attachedBridge, rootSeed2, span60, rules2);

                var brains2 = PassiveBrains(world2, office2, facts =>
                {
                    if (facts.Tick == 1)
                    {
                        return new[]
                        {
                            MakePostObligation(office2, "s60-post", 0u, ck2, place2, side1_2, new Nj.FictionalMinutes(50_000), comm2, escrow: 40L, escrowCell: cell2),
                        };
                    }
                    if (facts.Tick == 2)
                    {
                        // Emit an unconsumed ContractSettlementOrder at logical tick 2 (now = 120m).
                        return new[] { MakeContractSettlement(office2, "s60-settle-1", 0u, ck2, place2, side1_2, 20L, CommitmentStatus.Discharged) };
                    }
                    if (facts.Tick == 3)
                    {
                        // Retry settlement on logical tick 3 (now = 180m): MUST be admitted (not blocked until tick 121!).
                        return new[] { MakeContractSettlement(office2, "s60-settle-2", 0u, ck2, place2, side1_2, 20L, CommitmentStatus.Discharged) };
                    }

                    return Array.Empty<StrategicOrderDraft>();
                });

                attachedDriver.Step(brains2); // Tick 1 (now = 60): PostObligation
                NjordrTickResult r2 = attachedDriver.Step(brains2); // Tick 2 (now = 120): ContractSettlement admitted
                Assert.Contains(r2.AdmittedOrders, o => o.Payload is ContractSettlementOrder);
                Assert.Equal(2L, attachedBridge.LogicalTick);
                Assert.Equal(120L, attachedBridge.Now.Value);

                // Save & ReattachRunHost RIGHT AFTER tick 2 (with pending settlement in flight at tick 2, now = 120m).
                AetherlightRunState saved = host.CaptureRunState();
                IReadOnlyDictionary<RecordId, StrategicRecord> carried2 = attachedBridge.SnapshotRecords();
                RunSave.Commit(
                    world2.Cache,
                    world2.Cache.GetGlobal<SavedGame>() ?? new SavedGame { Seed = 1u },
                    Array.Empty<SavedZone>(),
                    new ProvenanceLedger(),
                    saved);

                using var reloadedHost = AetherlightRunHost.Load(world2.Cache);
                attachedBridge.ReattachRunHost(reloadedHost, world2, carried2);

                // Step tick 3 (logicalTick = 3, now = 180m, DeliveryReceipt suppressed):
                // if PendingSettlement.AdmittedTick had been stamped as 120 instead of 2,
                // ExpireUnconsumedPendingEntries(3) would keep it pinned alive and DENY the retry settlement!
                var retryOrderId = new OrderId(office2, "s60-settle-2", 0u);
                NjordrTickResult r3 = attachedDriver.Step(brains2);
                Assert.DoesNotContain(r3.DeniedOrders, d => d.OrderId.HasValue && d.OrderId.Value == retryOrderId);
                Assert.Contains(r3.AdmittedOrders, o => o.Payload is ContractSettlementOrder && o.Id == retryOrderId);
            }
            finally
            {
                world2.Dispose();
                CleanupScratch(scratchDir2);
            }
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    // =========================================================================
    // P1 #8: Pre-existing/reloaded ship death records Combat Kill + no Rx leaks
    // =========================================================================

    [Fact]
    public void P1_8_PreExistingAndReloadedShips_RecordCombatKillReputation_AndDockedOrDeadShipsNeverLeak()
    {
        using var f = BuildCombatFixture();

        // Admit ships into Zone0 BEFORE host.Attach(Zone0) — exact reload / existing-zone ordering
        // where Zone._deathWatches is Subscriber #1 and AetherlightRunHost is Subscriber #2.
        Ship attackerShip = SpawnShip(f, f.FreewayFaction, "Hunter");
        Ship targetShip = SpawnShip(f, f.HarborFaction, "Prey");
        Ship dockShip = SpawnShip(f, f.FreewayFaction, "Hauler");

        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("hunter", "Hunter", f.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("prey", "Prey", f.HarborFaction, zoneIndex: 0),
                new RunPilotSeed("hauler", "Hauler", f.FreewayFaction, zoneIndex: 0),
            });

        SubjectId hunter = host.LookupPilot("hunter");
        SubjectId prey = host.LookupPilot("prey");
        SubjectId hauler = host.LookupPilot("hauler");

        host.Attach(f.Zone0);
        host.BindEntity(attackerShip, hunter);
        host.BindEntity(targetShip, prey);
        host.BindEntity(dockShip, hauler);

        // Station + 3 ships watched.
        Assert.Equal(4, host.GetWatchedEntityCount(f.Zone0));

        // Deal lethal hit to pre-existing targetShip (Zone.Remove fires BEFORE host's DeathSub!).
        targetShip.IncomingHit.OnNext(attackerShip);
        targetShip.HeatstrokeDeath.OnNext(Unit.Default);

        ObserverSnapshot preySnap = host.Observer.GetKnowledge(prey);
        ObserverSnapshot hunterSnap = host.Observer.GetKnowledge(hunter);

        Assert.Contains(preySnap.Knowledge, k => k.Statement.Value.Contains("lost hull", StringComparison.Ordinal));
        Assert.Contains(
            hunterSnap.Knowledge,
            k => k.ImportKey.HasValue
                && k.ImportKey.Value.Schema == "aetheria.reputation"
                && k.ImportKey.Value.RecordKey.Contains("/cap/kill-", StringComparison.Ordinal)
                && k.Statement.Value.Contains("Destroyed Prey", StringComparison.Ordinal));

        // Dead entity MUST be evicted from both EntityWatches and _entityToSubject (zero pinned destroyed ship graph).
        Assert.False(host.TryGetBoundSubject(targetShip, out _));
        Assert.Equal(3, host.GetWatchedEntityCount(f.Zone0));

        // Docking dockShip MUST dispose ALL watches immediately (no leaked DeathSub/IncomingHitSub while docked/abandoned).
        EquippedDockingBay bay = f.Station0.TryDock(dockShip);
        Assert.NotNull(bay);
        Assert.Equal(2, host.GetWatchedEntityCount(f.Zone0));
        Assert.Contains(
            host.Observer.GetKnowledge(hauler).Knowledge,
            k => k.Statement.Value.Contains("Docked at", StringComparison.Ordinal));

        // Undocking re-admits via Zone.Admit -> ObserveAdd -> EnsureEntityWatched before Ship.Undocked fires.
        Assert.True(f.Station0.TryUndock(dockShip));
        Assert.Equal(3, host.GetWatchedEntityCount(f.Zone0));
        Assert.Contains(
            host.Observer.GetKnowledge(hauler).Knowledge,
            k => k.Statement.Value.Contains("Undocked from", StringComparison.Ordinal));
    }

    // =========================================================================
    // P1 #9A: Default SifterOptions (512 < 4096) never resurrects streak zombies
    // =========================================================================

    [Fact]
    public void P1_9A_DefaultSifterOptions_512Lt4096_NeverResurrectsStreakZombies()
    {
        var worldId = new WorldId(new Guid("9a9a9a9a-1111-2222-3333-444444444444"));
        var pilotA = new SubjectId(new Guid("9a9a9a9a-0000-0000-0000-000000000001"));

        // Default production SifterOptions: maxCompletedThreads = 512 < maxEmittedKeys = 4096.
        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { new DiscretionOrCapabilityStreakPattern() });
        Assert.Equal(512, sifter.Options.MaxCompletedThreads);
        Assert.Equal(4096, sifter.Options.MaxEmittedKeys);

        sifter.Fold(new CommitDelta(
            0UL,
            worldId,
            "s0",
            "c0",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@example.test"),
                "StreakZombieRegression",
                new ResolvedPatch(
                    subjects: new[] { new ResolvedSubject(pilotA, "PilotA", SubjectKind.Person, null, null, null) },
                    null, null, null, null, null, null))));

        ulong rev = 1UL;
        void EmitReputationBatch(SubjectId subject, int count, int startIdx)
        {
            var facts = new ResolvedFact[count];
            for (int i = 0; i < count; i++)
            {
                int idx = startIdx + i;
                byte[] guidBytes = new byte[16];
                BitConverter.GetBytes(rev).CopyTo(guidBytes, 0);
                BitConverter.GetBytes(idx).CopyTo(guidBytes, 8);
                facts[i] = new ResolvedFact(
                    new EntityId(new Guid(guidBytes)),
                    "Rep",
                    new Al.ImportKey("aetheria.reputation", $"{subject.Value:D}/dis/ev-{idx}"),
                    new Statement("Rep"),
                    FactStandingView.Ruled);
            }

            sifter.Fold(new CommitDelta(
                rev,
                worldId,
                $"s{rev}",
                $"c{rev}",
                new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, facts, null, null))));
            rev++;
        }

        // 1. Pilot A gets 3 reputation events -> emits streak T1.
        EmitReputationBatch(pilotA, 3, 1);
        DetectedArc t1 = Assert.Single(sifter.GetRankedThreads());
        Assert.Equal(1u, sifter.PatternCounts[StarterPatternIds.DiscretionOrCapabilityStreak]);

        // 2. Emit 4,200 other subject streaks -> evicts T1 from _completedThreads (cap 512)
        //    AND evicts "rep_streak|<pilotA>|0" from _emittedKeys (cap 4096)!
        for (int otherIdx = 2; otherIdx <= 4_201; otherIdx++)
        {
            byte[] sBytes = new byte[16];
            BitConverter.GetBytes(otherIdx).CopyTo(sBytes, 0);
            sBytes[15] = 0x7f;
            var otherSubj = new SubjectId(new Guid(sBytes));
            EmitReputationBatch(otherSubj, 3, 1);
        }

        Assert.Equal(512, sifter.GetRankedThreads().Count);
        Assert.DoesNotContain(sifter.GetRankedThreads(), a => a.ThreadId == t1.ThreadId);
        uint countBefore = sifter.PatternCounts[StarterPatternIds.DiscretionOrCapabilityStreak];
        long totalBefore = sifter.Diagnostics.CompletedTotal;

        // 3. Emit 4th and 5th reputation events for Pilot A -> T1 MUST NOT resurrect!
        EmitReputationBatch(pilotA, 1, 4);
        EmitReputationBatch(pilotA, 1, 5);

        Assert.Equal(countBefore, sifter.PatternCounts[StarterPatternIds.DiscretionOrCapabilityStreak]);
        Assert.Equal(totalBefore, sifter.Diagnostics.CompletedTotal);
        Assert.DoesNotContain(sifter.GetRankedThreads(), a => a.ThreadId == t1.ThreadId);
    }

    // =========================================================================
    // P1 #9B: Bounded office knowledge, O(1) WeaverContext, bounded SeenBeatLedger
    // =========================================================================

    [Fact]
    public void P1_9B_TickBridgeStrategicKnowledgeBounded_AndReopenSucceedsAfterForgetting()
    {
        var (world, scratchDir, rootSeed, rules, baseBands) = CreateNjordrWorld(horizonMinutes: 50_000L);
        try
        {
            var (office, place, cell, side0, _, comm) = PickOwnedStation(world, baseBands);
            using var bridge = AetherlightTickBridge.Create(world, new Al.PrincipalId("owner@aetheria.test"), "Bounded Knowledge");
            bridge.MaxRetainedStrategicRecordsPerOffice = 12;

            var injectingWorld = new InjectingWorldProxy(world, (tick, now) => new[]
            {
                StrategicRecord.CreateOrigin(
                    new RecordId(place, now, 900),
                    side0,
                    cell,
                    1.0,
                    KnowledgeSource.Witnessed(),
                    new MarketReportRecord(comm, 10L, 20L, 30L, 0L)),
                StrategicRecord.CreateOrigin(
                    new RecordId(place, now, 901),
                    side0,
                    cell,
                    1.0,
                    KnowledgeSource.Witnessed(),
                    new ShortageRecord(comm, null, 10L, "w2_shortage")),
            });

            var driver = new NjordrTickDriver(injectingWorld, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);
            var brains = PassiveBrains(world);

            for (int t = 1; t <= 30; t++)
            {
                driver.Step(brains);
            }

            Assert.True(bridge.TryGetOfficeIncumbent(office, out SubjectId incumbent));
            ObserverSnapshot snap = bridge.Observer.GetKnowledge(incumbent);
            int strategicKnown = snap.Knowledge.Count(k =>
                k.ImportKey.HasValue
                && k.ImportKey.Value.Schema == "aetheria.record"
                && !AetherlightRunHost.IsTacticalEconomyRecordKey(k.ImportKey.Value.RecordKey));
            Assert.True(
                strategicKnown <= 12,
                $"Expected office strategic knowledge <= 12, got {strategicKnown}.");

            // SnapshotRecords and ReopenSession stay 100% consistent after pruning!
            // Bounded strictly by (#contested cells with incumbents) * MaxRetainedStrategicRecordsPerOffice!
            IReadOnlyDictionary<RecordId, StrategicRecord> carried = bridge.SnapshotRecords();
            int maxExpectedCarried = world.ContestedCells.Count * 12;
            Assert.True(
                carried.Count <= maxExpectedCarried,
                $"Expected pruned SnapshotRecords <= {maxExpectedCarried} ({world.ContestedCells.Count} cells x 12), got {carried.Count}.");

            byte[] exported = bridge.Export();
            HeadSnapshot head = bridge.CurrentHead;
            HeadSnapshot reopened = bridge.ReopenSession(
                exported,
                new Al.OpenMeta(new Al.ExpectedHead(head.Revision, head.StateDigest)),
                carried);
            Assert.Equal(head.StateDigest, reopened.StateDigest);
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    [Fact]
    public void P1_9B_WeaverContextZeroCopy_AndSeenBeatLedgerAndSiftProjectionBounded()
    {
        // 1. SeenBeatLedger enforces MaxEntries while preserving anchor cooldowns.
        var ledger = new SeenBeatLedger(maxEntries: 8);
        var obs = new SubjectId(new Guid("11111111-0000-0000-0000-000000000001"));
        var anchor = new SubjectId(new Guid("11111111-0000-0000-0000-000000000002"));
        var sid = new StoryletId("bounded_storylet");

        for (ulong i = 1; i <= 20; i++)
        {
            var tid = new ThreadId(i, 0, 0, 1);
            ledger.MarkDelivered(
                obs,
                sid,
                tid,
                anchor,
                DeliverySurface.ZoneRadio,
                StoryletRepeatability.OncePerThread,
                new Al.FictionalMinutes(i * 10),
                firedRevision: i);
        }

        Assert.Equal(8, ledger.Count);
        // Anchor cooldown at t=200 still blocks at t=205 for cooldown=10.
        Assert.False(ledger.IsEligible(
            obs,
            sid,
            new ThreadId(999, 0, 0, 1),
            anchor,
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.OncePerThread,
            cooldownMinutes: 10UL,
            now: new Al.FictionalMinutes(205)));
        // Round-trip CaptureRecords -> FromRecords preserves exact count.
        SeenBeatLedger restored = SeenBeatLedger.FromRecords(ledger.CaptureRecords(), maxEntries: 8);
        Assert.Equal(8, restored.Count);

        // 1b. SiftProjection evicts forgotten facts once count exceeds MaxRetainedFacts while preserving live knowledge.
        var projWorld = new WorldId(new Guid("9b9b9b9b-1111-2222-3333-444444444444"));
        var holder = new SubjectId(new Guid("9b9b9b9b-0000-0000-0000-000000000001"));
        var boundedSifter = new AetherlightDeltaSifter(
            Array.Empty<ISiftPattern>(),
            new SifterOptions(maxRetainedFacts: 8));
        boundedSifter.Fold(new CommitDelta(
            0UL,
            projWorld,
            "s0",
            "c0",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@example.test"),
                "BoundedProjection",
                new ResolvedPatch(
                    subjects: new[] { new ResolvedSubject(holder, "Holder", SubjectKind.Person, null, null, null) },
                    null, null, null, null, null, null))));
        for (ulong r = 1; r <= 20; r++)
        {
            byte[] fBytes = new byte[16];
            BitConverter.GetBytes(r).CopyTo(fBytes, 0);
            fBytes[15] = 0x55;
            var fid = new EntityId(new Guid(fBytes));
            boundedSifter.Fold(new CommitDelta(
                r,
                projWorld,
                $"s{r}",
                $"c{r}",
                new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                    null, null, null, null,
                    facts: new[] { new ResolvedFact(fid, $"F{r}", new Al.ImportKey("aetheria.record", $"rec-{r}"), new Statement($"S{r}"), FactStandingView.Ruled) },
                    null,
                    operations: new ResolvedOp[]
                    {
                        new ResolvedOp.AcquireKnowledgeOp(holder, fid, AuthoredSource.Evidenced, Confidence.Certain),
                        new ResolvedOp.ForgetOp(holder, fid),
                    }))));
        }
        Assert.True(
            boundedSifter.Projection.Facts.Count <= 8,
            $"Expected SiftProjection.Facts bounded to <= 8 after forgetting, got {boundedSifter.Projection.Facts.Count}.");
        Assert.Empty(boundedSifter.Projection.Knowledge);

        // 2. BuildEffectiveContext / WeaveFor with many declared facts does NOT clone _entityDisplayNames per call.
        using var f = BuildCombatFixture();
        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[] { new RunPilotSeed("weave-pilot", "WeavePilot", f.FreewayFaction, zoneIndex: 0) });

        SubjectId pilot = host.LookupPilot("weave-pilot");
        var batch = new List<FactBatchItem>(32);
        for (int b = 0; b < 32; b++)
        {
            batch.Clear();
            for (int i = 0; i < 32; i++)
            {
                int idx = b * 32 + i;
                batch.Add(new FactBatchItem(
                    $"Fact {idx}",
                    new Statement($"Declared fact {idx}."),
                    FactBatchStanding.Ruled,
                    Confidence.Certain,
                    handle: new DraftHandle($"f_{idx}"),
                    key: FactKey.EconomyRecord($"soak-fact-{idx}")));
            }
            host.SubmitPlay(NarrativeCommand.DeclareFactsBatch(batch));
        }

        // Warm up once, then measure allocation across 10 calls with custom WeaverContext:
        // cloning 1,024 entries twice per call would allocate >500 KB; zero-copy layered context stays small.
        var customCtx = new WeaverContext(
            voiceOverride: FactionVoiceTag.CommercialSyndicate,
            subjectDisplayNames: new Dictionary<SubjectId, string> { { pilot, "Captain Weave" } });
        _ = host.WeaveFor(pilot, DeliverySurface.ContractBoard, customCtx);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            _ = host.WeaveFor(pilot, DeliverySurface.ContractBoard, customCtx);
        }
        long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.True(
            allocDelta < 120_000L,
            $"Expected zero-copy WeaverContext to stay well below double-clone cost across 10 calls, allocated {allocDelta} bytes.");
    }

    // =========================================================================
    // P1 #9C: AetheriaNarrativeBinding custom WeaverContext + HAMR narrative_act
    // =========================================================================

    [Fact]
    public void P1_9C_NarrativeBinding_ExecuteActionHonorsCustomContextFromQuery_AndStillRejectsTampering()
    {
        using var f = BuildCombatFixture();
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
            Al.CommitmentKind.Obligation,
            new Al.FictionalMinutes(10),
            null,
            Array.Empty<BoundPrecondition>(),
            new Statement("Deliver harbor manifest.")));
        host.AdvanceTime(15u);

        var binding = new AetheriaNarrativeBinding(debtor, host);
        var customCtx = new WeaverContext(
            voiceOverride: FactionVoiceTag.CommercialSyndicate,
            subjectDisplayNames: new Dictionary<SubjectId, string>
            {
                { debtor, "CustomDebtor" },
                { creditor, "CustomCreditor" },
            },
            minConfidence: Confidence.Doubted);

        // Cinder P1 #9 repro #2: QueryBeats(surface, customCtx) then 3-arg ExecuteAction(action, head).
        WovenBeat beat = Assert.Single(binding.QueryBeats(DeliverySurface.ContractBoard, customCtx));
        ProposedWeaverAction action = Assert.Single(beat.ProposedActions);

        // Tampered action MUST still be rejected.
        var tampered = new ProposedWeaverAction(
            action.Observer,
            action.ActionId,
            action.Label,
            action.AffordanceId,
            action.AffordanceKind,
            action.Bindings,
            action.ProposedEffects,
            action.RequiresOrderPayload,
            action.Commitment,
            new Statement("Tampered speech under custom context"),
            action.RenderPath);
        Assert.Throws<InvalidOperationException>(() => binding.ExecuteAction(tampered, host.HeadRevision));

        // Genuine action returned by QueryBeats(..., customCtx) MUST succeed via 3-arg ExecuteAction!
        SubmitReceipt receipt = binding.ExecuteAction(action, host.HeadRevision);
        Assert.True(receipt.EventId.HasValue);

        // Once beat is marked delivered (OncePerThread), re-executing MUST be rejected even with customCtx remembered.
        host.MarkBeatDelivered(beat);
        Assert.Throws<InvalidOperationException>(() => binding.ExecuteAction(action, host.HeadRevision));
    }

    [Fact]
    public void P1_9C_HamrNarrativeAct_MarksBeatDeliveredAndFlushesPendingOutcomesForCaptureRunState()
    {
        string tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aeth-w2-hamr-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string runPath = Path.Combine(tempDir, "run.cc");
            using CultCache cache = _assets.OpenMatchCache(runPath);
            var galaxyStage = new GalaxyStage(
                _assets.SectorGenerationSettings,
                _assets.SectorBackgroundSettings,
                _assets.CastBackgroundSettings,
                cache,
                _ => { });

            Galaxy galaxy = RunStart.Generate(new SeededCastScenario(), galaxyStage);
            Faction zhe = galaxy.ResolveFaction("Zhe");
            Faction aero = galaxy.ResolveFaction("Aero");
            int zoneIdx = Math.Max(0, Array.IndexOf(galaxy.Zones, galaxy.HomeZones[zhe]));

            using var narrativeHost = AetherlightRunHost.CreateForRun(
                cache,
                galaxy,
                pilots: new[]
                {
                    new RunPilotSeed("player", "Player", zhe, zoneIndex: zoneIdx),
                    new RunPilotSeed("creditor", "Creditor", aero, zoneIndex: zoneIdx),
                });

            SubjectId player = narrativeHost.LookupPilot("player");
            SubjectId creditor = narrativeHost.LookupPilot("creditor");

            narrativeHost.SubmitPlay(NarrativeCommand.CreateCommitment(
                player,
                creditor,
                Al.CommitmentKind.Obligation,
                new Al.FictionalMinutes(10),
                null,
                Array.Empty<BoundPrecondition>(),
                new Statement("Deliver priority crate.")));
            narrativeHost.AdvanceTime(15u);

            string sessionDir = Path.Combine(tempDir, "hamr");
            Directory.CreateDirectory(sessionDir);
            using var hamrHost = new AetheriaLivingZoneHamrHost(
                _assets,
                seed: 7,
                narrativeHost: narrativeHost,
                playerNarrativeSubject: player);
            var opts = new HamrSessionOptions(sessionDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                MaxObservationContacts = 32,
                EnableVideoEncoding = false,
                IdleTimeoutSec = 60.0,
                DefaultCaptureFps = 10.0,
            };
            var session = new HamrSession(hamrHost, opts, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            string RunCustomOp(int stepIndex, object opPayload)
            {
                string cmdJson = JsonSerializer.Serialize(new
                {
                    duration_s = 0.0,
                    dev_ops = new[] { new { custom_op = JsonSerializer.Serialize(opPayload) } },
                    intent = new { kind = "Hold" },
                });
                File.WriteAllText(Path.Combine(session.SessionDir, $"cmd_{stepIndex:D4}.json"), cmdJson, utf8NoBom);
                double fixedDt = SimClock.GameStep;
                int guard = 0;
                while (!hamrHost.ExitRequested && session.NextStepIndex == stepIndex && session.Phase != HamrSessionPhase.Done)
                {
                    if (++guard > 30000) throw new TimeoutException($"HamrSession step {stepIndex} timed out.");
                    if (session.Phase == HamrSessionPhase.RunningWindow)
                    {
                        session.StepProcessFrame(fixedDt);
                        if (session.Phase == HamrSessionPhase.RunningWindow)
                        {
                            session.StepSimulationTick(fixedDt);
                        }
                    }
                    else
                    {
                        session.StepProcessFrame(0.02);
                    }
                }

                using JsonDocument stateDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(session.SessionDir, $"state_{stepIndex:D4}.json")));
                foreach (JsonElement ev in stateDoc.RootElement.GetProperty("events").EnumerateArray())
                {
                    string s = ev.GetString() ?? "";
                    if (s.StartsWith("living_zone_state:", StringComparison.Ordinal))
                    {
                        using JsonDocument lzDoc = JsonDocument.Parse(s.Substring("living_zone_state:".Length));
                        return lzDoc.RootElement.GetProperty("last_action_result").GetString();
                    }
                }

                throw new InvalidOperationException("Missing living_zone_state event.");
            }

            var binding = new AetheriaNarrativeBinding(player, narrativeHost);
            WovenBeat beat = Assert.Single(binding.QueryBeats(DeliverySurface.ContractBoard));
            string threadId = beat.CausalReceipt.ThreadId.ToString();

            // 1. Execute respond_to_favor via HAMR narrative_act.
            string res1 = RunCustomOp(1, new
            {
                op = "narrative_act",
                thread_id = threadId,
                action_id = "respond_to_favor",
                expected_revision = narrativeHost.HeadRevision,
            });
            Assert.StartsWith("narrative_act:ok:rev=", res1, StringComparison.Ordinal);

            // 2. Cinder P1 #9 repro #3: CaptureRunState() MUST succeed immediately (FlushPendingNarrativeOutcomes was called)!
            AetherlightRunState state = narrativeHost.CaptureRunState();
            Assert.NotEmpty(state.JournalBytes);

            // 3. Re-executing the same OncePerThread beat MUST return narrative_act:not_found (no infinite Capability spam)!
            ulong revAfterFirst = narrativeHost.HeadRevision;
            string res2 = RunCustomOp(2, new
            {
                op = "narrative_act",
                thread_id = threadId,
                action_id = "respond_to_favor",
                expected_revision = narrativeHost.HeadRevision,
            });
            Assert.Equal("narrative_act:not_found", res2);
            Assert.Equal(revAfterFirst, narrativeHost.HeadRevision);
        }
        finally
        {
            CleanupScratch(tempDir);
        }
    }

    // =========================================================================
    // Soul P0 #1: BaselineRevision > 0 seeds all 3 genesis patterns AND preserves
    // original commitment AnchorRevision / ThreadId for OncePerThread dedup!
    // =========================================================================

    [Fact]
    public void Soul_P0_1_CompactedBaseline_SeedsAllThreeGenesisPatterns_AndPreservesCommitmentThreadIdOncePerThread()
    {
        var worldId = new WorldId(new Guid("a0000001-1111-2222-3333-444444444444"));
        var zone = new EntityId(new Guid("a0000001-0000-0000-0000-000000000010"));
        var station = new EntityId(new Guid("a0000001-0000-0000-0000-000000000011"));
        var resource = new EntityId(new Guid("a0000001-0000-0000-0000-000000000012"));
        var debtor = new SubjectId(new Guid("a0000001-0000-0000-0000-000000000101"));
        var creditor = new SubjectId(new Guid("a0000001-0000-0000-0000-000000000102"));
        var holder = new SubjectId(new Guid("a0000001-0000-0000-0000-000000000103"));
        var implicated = new SubjectId(new Guid("a0000001-0000-0000-0000-000000000104"));
        var employer = new SubjectId(new Guid("a0000001-0000-0000-0000-000000000105"));
        var squeezeTarget = new SubjectId(new Guid("a0000001-0000-0000-0000-000000000106"));
        var aggressor = new SubjectId(new Guid("a0000001-0000-0000-0000-000000000107"));
        var claimFact = new EntityId(new Guid("a0000001-0000-0000-0000-000000000201"));
        var econFact = new EntityId(new Guid("a0000001-0000-0000-0000-000000000202"));
        var ckBaseline = new Al.CommitmentKey(new CommandId(new Guid("a0000001-0000-0000-0000-000000000301")), 0u);
        var ckPreamble = new Al.CommitmentKey(new CommandId(new Guid("a0000001-0000-0000-0000-000000000302")), 0u);

        // 1. Live uncompacted reference sifter: ckBaseline created at rev 12, ckPreamble created at rev 42.
        var liveSifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll(), new SifterOptions(maxIdleCommits: 1000));
        liveSifter.Fold(new CommitDelta(
            0UL, worldId, "ls0", "lc0",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@test"), "Live",
                new ResolvedPatch(
                    subjects: new[]
                    {
                        new ResolvedSubject(debtor, "Debtor", SubjectKind.Person, null, null, station),
                        new ResolvedSubject(creditor, "Creditor", SubjectKind.Person, null, null, station),
                    },
                    entities: new[]
                    {
                        new ResolvedEntity(zone, "Zone", EntityKind.Place, null, new Al.ImportKey("aetheria.installation", "zone:0")),
                        new ResolvedEntity(station, "Station", EntityKind.Place, zone, new Al.ImportKey("aetheria.installation", "station:alpha")),
                    },
                    null, null, null, null, null))));
        for (ulong r = 1UL; r <= 501UL; r++)
        {
            ResolvedOp[] ops = r == 12UL
                ? new ResolvedOp[] { new ResolvedOp.CreateCommitmentOp(debtor, ckBaseline, Al.CommitmentKind.Obligation, creditor, new Al.FictionalMinutes(100), null, new Statement("Baseline debt")) }
                : r == 42UL
                    ? new ResolvedOp[] { new ResolvedOp.CreateCommitmentOp(debtor, ckPreamble, Al.CommitmentKind.Obligation, creditor, new Al.FictionalMinutes(100), null, new Statement("Preamble debt")) }
                    : Array.Empty<ResolvedOp>();
            liveSifter.Fold(new CommitDelta(
                r, worldId, $"ls{r}", $"lc{r}",
                new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, ops))));
        }

        liveSifter.Fold(new CommitDelta(
            502UL, worldId, "ls502", "lc502",
            new CommitEffect.TimeAdvancedEffect(
                10u,
                new Al.FictionalMinutes(200),
                Array.Empty<RoutineFulfilled>(),
                new[]
                {
                    new PressureWritten(debtor, PressureSource.Commitment(debtor, ckBaseline), new PressureMagnitude(1u)),
                    new PressureWritten(debtor, PressureSource.Commitment(debtor, ckPreamble), new PressureMagnitude(1u)),
                })));

        DetectedArc liveBaselineArc = liveSifter.GetRankedThreads()
            .Single(a => a.PatternId == StarterPatternIds.FavorCalledOrEvaporating
                && a.Bindings.GetCommitment(SiftRole.Commitment) == ckBaseline);
        DetectedArc livePreambleArc = liveSifter.GetRankedThreads()
            .Single(a => a.PatternId == StarterPatternIds.FavorCalledOrEvaporating
                && a.Bindings.GetCommitment(SiftRole.Commitment) == ckPreamble);
        Assert.Equal(12UL, liveBaselineArc.AnchorRevision);
        Assert.Equal(42UL, livePreambleArc.AnchorRevision);

        // Mark both delivered in SeenBeatLedger (OncePerThread).
        var ledger = new SeenBeatLedger();
        var storyletId = new StoryletId("favor_called");
        ledger.MarkDelivered(creditor, storyletId, liveBaselineArc.ThreadId, debtor, DeliverySurface.ContractBoard, StoryletRepeatability.OncePerThread, new Al.FictionalMinutes(200), 502UL);
        ledger.MarkDelivered(creditor, storyletId, livePreambleArc.ThreadId, debtor, DeliverySurface.ContractBoard, StoryletRepeatability.OncePerThread, new Al.FictionalMinutes(200), 502UL);

        // 2. Compacted sifter starting at BaselineRevision = 500UL with tight partialMaxAgeRevisions = 10UL
        // (proving SeedGenesis* sets lastAdvancedRevision = BaselineRevision = 500UL, NOT 0UL!).
        var compactedSifter = new AetherlightDeltaSifter(
            StarterPatterns.CreateAll(),
            new SifterOptions(maxIdleCommits: 10, squeezePressureThreshold: 2u));

        compactedSifter.Fold(new CommitDelta(
            500UL, worldId, "cs500", "cc500",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@test"), "Compacted",
                new ResolvedPatch(
                    subjects: new[]
                    {
                        new ResolvedSubject(debtor, "Debtor", SubjectKind.Person, null, null, station),
                        new ResolvedSubject(creditor, "Creditor", SubjectKind.Person, null, null, station),
                        new ResolvedSubject(holder, "Holder", SubjectKind.Person, null, null, station),
                        new ResolvedSubject(implicated, "Implicated", SubjectKind.Person, null, null, station),
                        new ResolvedSubject(employer, "Employer", SubjectKind.Institution, null, null, station),
                        new ResolvedSubject(squeezeTarget, "Target", SubjectKind.Person, null, null, station),
                        new ResolvedSubject(aggressor, "Aggressor", SubjectKind.Person, null, null, station),
                    },
                    entities: new[]
                    {
                        new ResolvedEntity(zone, "Zone", EntityKind.Place, null, new Al.ImportKey("aetheria.installation", "zone:0")),
                        new ResolvedEntity(station, "Station", EntityKind.Place, zone, new Al.ImportKey("aetheria.installation", "station:alpha")),
                        new ResolvedEntity(resource, "Ore", EntityKind.Resource, null, null),
                    },
                    routes: null,
                    affordances: null,
                    facts: new[]
                    {
                        new ResolvedFact(claimFact, "Compromising claim", null, new Statement("Implicated broke protocol"), FactStandingView.Claimed(implicated)),
                        new ResolvedFact(econFact, $"econ-Shortage:{squeezeTarget.Value:D}", new Al.ImportKey("aetheria.record", $"about:{squeezeTarget.Value:D}/shortage-0"), new Statement("Shortage"), FactStandingView.Ruled),
                    },
                    channels: null,
                    operations: new ResolvedOp[]
                    {
                        new ResolvedOp.OpenOfficeOp(employer, new OfficeName("factor"), new[] { new AuthorityKindName("trade") }),
                        new ResolvedOp.AcquireKnowledgeOp(holder, claimFact, AuthoredSource.Witnessed, Confidence.Certain),
                        new ResolvedOp.AcquireKnowledgeOp(squeezeTarget, econFact, AuthoredSource.Witnessed, Confidence.Certain),
                        new ResolvedOp.AdvancePressureOp(PressureSource.Subject(aggressor), squeezeTarget, new PressureMagnitude(2u)),
                        new ResolvedOp.CreateCommitmentOp(debtor, ckBaseline, Al.CommitmentKind.Obligation, creditor, new Al.FictionalMinutes(100), null, new Statement("Baseline debt"), createdAtRevision: 12UL),
                    }))));

        Assert.Equal(500UL, compactedSifter.Projection.BaselineRevision);
        Assert.True(compactedSifter.Projection.GenesisPressureByTarget.TryGetValue(squeezeTarget, out ulong baselinePress));
        Assert.Equal(2UL, baselinePress);

        // Rev 501 (BaselineRevision + 1): triggers all 3 SeedGenesis* methods AND delivers ckPreamble with createdAtRevision = 42UL.
        compactedSifter.Fold(new CommitDelta(
            501UL, worldId, "cs501", "cc501",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                null, null, null, null, null, null,
                operations: new ResolvedOp[]
                {
                    new ResolvedOp.CreateCommitmentOp(debtor, ckPreamble, Al.CommitmentKind.Obligation, creditor, new Al.FictionalMinutes(100), null, new Statement("Preamble debt"), createdAtRevision: 42UL),
                }))));

        // None of the seeded partials may be expired at rev 501!
        Assert.Equal(0L, compactedSifter.Diagnostics.ExpiredPartials);

        // Rev 502: trigger all 3 patterns!
        compactedSifter.Fold(new CommitDelta(
            502UL, worldId, "cs502", "cc502",
            new CommitEffect.TimeAdvancedEffect(
                10u,
                new Al.FictionalMinutes(200),
                Array.Empty<RoutineFulfilled>(),
                new[]
                {
                    new PressureWritten(debtor, PressureSource.Commitment(debtor, ckBaseline), new PressureMagnitude(1u)),
                    new PressureWritten(debtor, PressureSource.Commitment(debtor, ckPreamble), new PressureMagnitude(1u)),
                })));

        compactedSifter.Fold(new CommitDelta(
            503UL, worldId, "cs503", "cc503",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                null, null, null, null, null, null,
                operations: new ResolvedOp[]
                {
                    new ResolvedOp.InstallIncumbentOp(employer, new OfficeName("factor"), implicated),
                    new ResolvedOp.TransferOp(squeezeTarget, aggressor, resource, new Quantity(5UL)),
                }))));

        IReadOnlyList<DetectedArc> compactedArcs = compactedSifter.GetRankedThreads();
        DetectedArc compactedBaselineArc = compactedArcs.Single(a =>
            a.PatternId == StarterPatternIds.FavorCalledOrEvaporating
            && a.Bindings.GetCommitment(SiftRole.Commitment) == ckBaseline);
        DetectedArc compactedPreambleArc = compactedArcs.Single(a =>
            a.PatternId == StarterPatternIds.FavorCalledOrEvaporating
            && a.Bindings.GetCommitment(SiftRole.Commitment) == ckPreamble);

        // Exact AnchorRevision AND ThreadId parity across compaction -> SeenBeatLedger OncePerThread deduplicates!
        Assert.Equal(12UL, compactedBaselineArc.AnchorRevision);
        Assert.Equal(liveBaselineArc.ThreadId, compactedBaselineArc.ThreadId);
        Assert.Equal(42UL, compactedPreambleArc.AnchorRevision);
        Assert.Equal(livePreambleArc.ThreadId, compactedPreambleArc.ThreadId);
        Assert.False(ledger.IsEligible(creditor, storyletId, compactedBaselineArc.ThreadId, debtor, DeliverySurface.ContractBoard, StoryletRepeatability.OncePerThread, 0UL, new Al.FictionalMinutes(250)));
        Assert.False(ledger.IsEligible(creditor, storyletId, compactedPreambleArc.ThreadId, debtor, DeliverySurface.ContractBoard, StoryletRepeatability.OncePerThread, 0UL, new Al.FictionalMinutes(250)));

        // Both DangerousKnowledgeLeverage AND PredatorySqueezeEscalation seeded from BaselineRevision=500 fired!
        Assert.Contains(compactedArcs, a => a.PatternId == StarterPatternIds.DangerousKnowledgeLeverage);
        Assert.Contains(compactedArcs, a => a.PatternId == StarterPatternIds.PredatorySqueezeEscalation);
    }

    // =========================================================================
    // Soul P0 #3: Compacted TickBridge preserves _seenOrderIds, _seenCommitmentKeys,
    // discharged status, exact currentTick verification, and unwitnessed/pruned RecordIds
    // =========================================================================

    [Fact]
    public void Soul_P0_3_CompactedTickBridge_PreservesOrderAndCommitmentDedup_DischargedStatus_TickCheck_AndUnwitnessedReconciliation()
    {
        var (world, scratchDir, rootSeed, rules, baseBands) = CreateNjordrWorld(horizonMinutes: 50_000L);
        try
        {
            var (office, place, cell, side0, side1, comm) = PickOwnedStation(world, baseBands);
            Faction pilotFaction = world.GetSideFaction(0);

            // Find an uncontested cell (0 office incumbents -> unwitnessed facts!) if present, else use any cell.
            CellKey unwitnessedCell = world.AllCells.FirstOrDefault(c => !world.ContestedCells.Contains(c));
            if (unwitnessedCell.IsEmpty)
            {
                unwitnessedCell = cell;
            }

            using var host = AetherlightRunHost.CreateForRun(
                world.Cache,
                world.Galaxy,
                pilots: new[] { new RunPilotSeed("p03-pilot", "P03Pilot", pilotFaction, zoneIndex: 0) },
                extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());

            using var bridge = AetherlightTickBridge.AttachToRunHost(host, world);
            bridge.MaxRetainedStrategicRecordsPerOffice = 2;

            var dischargedCk = new Nj.CommitmentKey(side0, "p03-discharged-ck", 0u);
            var orderPost = new OrderId(office, "p03-post", 0u);
            var orderBand = new OrderId(office, "p03-band", 1u);
            var orderSettle = new OrderId(office, "p03-settle", 0u);
            RecordId unwitnessedRecId = new RecordId(place, new Nj.FictionalMinutes(3), 777u);
            RecordId deliveryRecId = default;
            bool injectDuplicateRecord = false;

            var injectingWorld = new InjectingWorldProxy(world, (tick, now) =>
            {
                if (injectDuplicateRecord)
                {
                    return new[]
                    {
                        StrategicRecord.CreateOrigin(
                            deliveryRecId,
                            side0,
                            unwitnessedCell,
                            1.0,
                            KnowledgeSource.Witnessed(),
                            new MarketReportRecord(comm, 10L, 20L, 30L, 0L)),
                    };
                }

                if (tick == 3)
                {
                    // World itself emits the real DeliveryReceipt for orderSettle (discharging dischargedCk as Defaulted).
                    // Inject an unwitnessed record + 3 newer witnessed records so the real DeliveryReceipt gets pruned!
                    return new[]
                    {
                        StrategicRecord.CreateOrigin(
                            unwitnessedRecId,
                            side0,
                            unwitnessedCell,
                            1.0,
                            KnowledgeSource.Witnessed(),
                            new MarketReportRecord(comm, 10L, 20L, 30L, 0L)),
                        StrategicRecord.CreateOrigin(
                            new RecordId(place, now, 780u), side0, cell, 1.0, KnowledgeSource.Witnessed(),
                            new MarketReportRecord(comm, 11L, 21L, 31L, 0L)),
                        StrategicRecord.CreateOrigin(
                            new RecordId(place, now, 781u), side0, cell, 1.0, KnowledgeSource.Witnessed(),
                            new MarketReportRecord(comm, 12L, 22L, 32L, 0L)),
                        StrategicRecord.CreateOrigin(
                            new RecordId(place, now, 782u), side0, cell, 1.0, KnowledgeSource.Witnessed(),
                            new MarketReportRecord(comm, 13L, 23L, 33L, 0L)),
                    };
                }

                return Array.Empty<StrategicRecord>();
            });

            var driver = new NjordrTickDriver(injectingWorld, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);
            var replayAttempt = false;
            var brains = PassiveBrains(world, office, facts =>
            {
                if (facts.Tick == 1)
                {
                    return new[]
                    {
                        MakePostObligation(office, "p03-post", 0u, dischargedCk, place, side1, new Nj.FictionalMinutes(40_000), comm, escrow: 50L, escrowCell: cell),
                        new StrategicOrderDraft(orderBand, new Nj.CommitmentKey(side0, "p03-band-ck", 0u), new PriceBandOrder(place, comm, 10L, 100L, 50L)),
                    };
                }

                if (facts.Tick == 2)
                {
                    return new[]
                    {
                        MakeContractSettlement(office, "p03-settle", 0u, dischargedCk, place, side1, 50L, CommitmentStatus.Defaulted),
                    };
                }

                if (replayAttempt)
                {
                    return new[]
                    {
                        // Replay pre-checkpoint OrderId -> MUST be denied DuplicateOrderId!
                        new StrategicOrderDraft(orderBand, new Nj.CommitmentKey(side0, "p03-band-ck-retry", 0u), new PriceBandOrder(place, comm, 10L, 100L, 50L)),
                        // Re-post pre-checkpoint discharged CommitmentKey with fresh OrderId -> MUST be denied InvalidCommitment!
                        MakePostObligation(office, "p03-repost-discharged", 0u, dischargedCk, place, side1, new Nj.FictionalMinutes(40_000), comm, escrow: 50L, escrowCell: cell),
                    };
                }

                return Array.Empty<StrategicOrderDraft>();
            });

            driver.Step(brains); // tick 1
            driver.Step(brains); // tick 2
            NjordrTickResult tick3 = driver.Step(brains); // tick 3: settles & discharges dischargedCk as Defaulted; prunes real DeliveryReceipt
            deliveryRecId = tick3.FactsOut.Single(r => r.Payload is DeliveryReceiptRecord dr && dr.Order == orderSettle).Id;

            Assert.True(bridge.TryGetCommitment(dischargedCk, out CommitmentRecord liveRec));
            Assert.Equal(CommitmentStatus.Defaulted, liveRec.Status);

            // Force journal past 16 MiB compaction trigger.
            SubjectId pilot = host.LookupPilot("p03-pilot");
            AffordanceId acceptAff = host.Observer.GetKnowledge(pilot).Affordances.Single(a => a.Kind.Value == "accept_contract").Id;
            byte[] pad = new byte[4096];
            for (int i = 0; i < 4_600; i++)
            {
                pad[0] = (byte)(i & 0xff);
                pad[1] = (byte)((i >> 8) & 0xff);
                host.SubmitPlay(NarrativeCommand.Act(pilot, acceptAff, orderPayload: pad));
            }

            driver.Step(brains); // tick 4 -> archives pre-tick orders cleanly

            AetherlightRunState saved = host.CaptureRunState();
            Assert.True(saved.JournalBytes.Length < 1_048_576, $"Expected compacted v2 journal, got {saved.JournalBytes.Length} bytes.");
            IReadOnlyDictionary<RecordId, StrategicRecord> carried = bridge.SnapshotRecords();
            Assert.False(carried.ContainsKey(unwitnessedRecId));

            // 1. Standalone Open MUST reject wrong currentTick (0 or 3) on compacted journal!
            Assert.Throws<ArgumentException>(() =>
                AetherlightTickBridge.Open(
                    saved.JournalBytes,
                    new Al.OpenMeta(new Al.ExpectedHead(saved.ExpectedRevision, saved.ExpectedStateDigest)),
                    currentTick: 0L,
                    carried,
                    out _));
            Assert.Throws<ArgumentException>(() =>
                AetherlightTickBridge.Open(
                    saved.JournalBytes,
                    new Al.OpenMeta(new Al.ExpectedHead(saved.ExpectedRevision, saved.ExpectedStateDigest)),
                    currentTick: 3L,
                    carried,
                    out _));

            // Exact currentTick=4 succeeds and preserves discharged CommitmentStatus.Defaulted + unwitnessed/pruned RecordIds!
            using (var standalone = AetherlightTickBridge.Open(
                saved.JournalBytes,
                new Al.OpenMeta(new Al.ExpectedHead(saved.ExpectedRevision, saved.ExpectedStateDigest)),
                currentTick: 4L,
                carried,
                out HeadSnapshot openHead))
            {
                Assert.Equal(4UL, openHead.TimeAdvanceCount);
                Assert.True(standalone.TryGetCommitment(dischargedCk, out CommitmentRecord reopenedRec));
                Assert.Equal(CommitmentStatus.Defaulted, reopenedRec.Status);
                Assert.Equal(liveRec.EscrowAmount, reopenedRec.EscrowAmount);
                Assert.True(standalone.HasSeenRecordId(unwitnessedRecId));
                Assert.True(standalone.HasSeenRecordId(deliveryRecId));
            }

            // 2. Reattach compacted RunHost and prove pre-checkpoint OrderId & discharged CommitmentKey are DENIED!
            var stubSavedGame = world.Cache.GetGlobal<SavedGame>() ?? new SavedGame { Seed = 1u };
            RunSave.Commit(world.Cache, stubSavedGame, Array.Empty<SavedZone>(), new ProvenanceLedger(), saved);
            using var reloadedHost = AetherlightRunHost.Load(world.Cache);
            bridge.ReattachRunHost(reloadedHost, world, carried);

            Assert.True(bridge.TryGetCommitment(dischargedCk, out CommitmentRecord reattachedRec));
            Assert.Equal(CommitmentStatus.Defaulted, reattachedRec.Status);
            Assert.True(bridge.HasSeenRecordId(unwitnessedRecId));
            Assert.True(bridge.HasSeenRecordId(deliveryRecId));

            replayAttempt = true;
            NjordrTickResult tick5 = driver.Step(brains);
            Assert.Contains(tick5.DeniedOrders, d => d.OrderId == orderBand && d.Reason == OrderDenialReason.DuplicateOrderId);
            Assert.Contains(tick5.DeniedOrders, d => d.OrderId == new OrderId(office, "p03-repost-discharged", 0u) && d.Reason == OrderDenialReason.InvalidCommitment);
            replayAttempt = false;

            // 3. End-to-end: re-submitting pruned DeliveryReceipt RecordId after compacted reload throws duplicate ArgumentException!
            injectDuplicateRecord = true;
            ArgumentException dupEx = Assert.Throws<ArgumentException>(() => driver.Step(brains));
            Assert.Contains(deliveryRecId.ToString(), dupEx.Message, StringComparison.Ordinal);
        }
        finally
        {
            world.Dispose();
            CleanupScratch(scratchDir);
        }
    }

    // =========================================================================
    // Soul P1 #5: SiftProjection caps unwitnessed & compacted zero-holder facts,
    // and AetherlightRunHost._entityDisplayNames never re-inserts evicted facts
    // =========================================================================

    [Fact]
    public void Soul_P1_5_SiftProjection_CapsUnwitnessedAndCompactedZeroHolderFacts_AndEntityDisplayNamesNeverLeaks()
    {
        var worldId = new WorldId(new Guid("a0000005-1111-2222-3333-444444444444"));
        var holder = new SubjectId(new Guid("a0000005-0000-0000-0000-000000000001"));

        // 1. Live unwitnessed facts (0 holders) MUST be evicted past MaxRetainedFacts!
        var liveSifter = new AetherlightDeltaSifter(Array.Empty<ISiftPattern>(), new SifterOptions(maxRetainedFacts: 12));
        var evictedLive = new HashSet<EntityId>();
        liveSifter.Projection.SetFactEvictedCallback(id => evictedLive.Add(id));

        liveSifter.Fold(new CommitDelta(
            0UL, worldId, "s0", "c0",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@test"), "UnwitnessedCap",
                new ResolvedPatch(new[] { new ResolvedSubject(holder, "Holder", SubjectKind.Person, null, null, null) }, null, null, null, null, null, null))));

        for (ulong r = 1; r <= 60; r++)
        {
            byte[] b = new byte[16];
            BitConverter.GetBytes(r).CopyTo(b, 0);
            b[15] = 0x51;
            var fid = new EntityId(new Guid(b));
            liveSifter.Fold(new CommitDelta(
                r, worldId, $"s{r}", $"c{r}",
                new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(
                    null, null, null, null,
                    facts: new[] { new ResolvedFact(fid, $"Unwitnessed-{r}", new Al.ImportKey("aetheria.record", $"unw-{r}"), new Statement($"U{r}"), FactStandingView.Ruled) },
                    null,
                    operations: Array.Empty<ResolvedOp>()))));
        }

        Assert.True(liveSifter.Projection.Facts.Count <= 12, $"Expected <= 12 facts, got {liveSifter.Projection.Facts.Count}");
        Assert.True(evictedLive.Count >= 48);

        // 2. Compacted WorldCreated baseline at rev 500 with 60 zero-holder facts + 4 held facts MUST cap at 12 and keep all 4 held!
        var compactedSifter = new AetherlightDeltaSifter(Array.Empty<ISiftPattern>(), new SifterOptions(maxRetainedFacts: 12));
        var baselineFacts = new List<ResolvedFact>();
        var baselineOps = new List<ResolvedOp>();
        var heldIds = new List<EntityId>();
        for (int i = 1; i <= 64; i++)
        {
            byte[] b = new byte[16];
            BitConverter.GetBytes(i).CopyTo(b, 0);
            b[15] = 0x52;
            var fid = new EntityId(new Guid(b));
            baselineFacts.Add(new ResolvedFact(fid, $"Base-{i}", new Al.ImportKey("aetheria.record", $"base-{i}"), new Statement($"B{i}"), FactStandingView.Ruled));
            if (i <= 4)
            {
                heldIds.Add(fid);
                baselineOps.Add(new ResolvedOp.AcquireKnowledgeOp(holder, fid, AuthoredSource.Witnessed, Confidence.Certain));
            }
        }

        compactedSifter.Fold(new CommitDelta(
            500UL, worldId, "cs500", "cc500",
            new CommitEffect.WorldCreatedEffect(
                new PrincipalId("owner@test"), "CompactedCap",
                new ResolvedPatch(
                    subjects: new[] { new ResolvedSubject(holder, "Holder", SubjectKind.Person, null, null, null) },
                    null, null, null,
                    facts: baselineFacts,
                    null,
                    operations: baselineOps))));

        Assert.True(compactedSifter.Projection.Facts.Count <= 12, $"Expected <= 12 compacted facts, got {compactedSifter.Projection.Facts.Count}");
        foreach (EntityId held in heldIds)
        {
            Assert.True(compactedSifter.Projection.Facts.ContainsKey(held), "Held fact must survive baseline eviction");
        }

        // 3. AetherlightRunHost._entityDisplayNames must NOT re-insert facts evicted in the same Fold(commit)!
        using CombatFixture fx = BuildCombatFixture();
        using var host = AetherlightRunHost.CreateForRun(
            fx.Cache,
            fx.Galaxy,
            pilots: new[] { new RunPilotSeed("p15-pilot", "P15Pilot", fx.FreewayFaction, zoneIndex: 0) });

        int baseDisplayCount = host.EntityDisplayNameCount;
        // Declare 8,250 unwitnessed facts in batches of 64 (> 8192 default MaxRetainedFacts).
        const int totalFacts = 8_256;
        for (int offset = 0; offset < totalFacts; offset += 64)
        {
            var items = new List<FactBatchItem>(64);
            for (int j = 0; j < 64; j++)
            {
                int idx = offset + j;
                items.Add(new FactBatchItem(
                    label: $"unw-label-{idx}",
                    statement: new Statement($"Unwitnessed fact {idx}"),
                    standing: FactBatchStanding.Ruled,
                    confidence: Confidence.Believed,
                    handle: new DraftHandle($"u_{j}"),
                    key: FactKey.EconomyRecord($"unw_{idx}")));
            }
            host.SubmitPlay(NarrativeCommand.DeclareFactsBatch(items));
        }

        int defaultMaxFacts = new SifterOptions().MaxRetainedFacts;
        Assert.True(
            host.EntityDisplayNameCount <= baseDisplayCount + defaultMaxFacts,
            $"Expected EntityDisplayNameCount <= {baseDisplayCount + defaultMaxFacts}, got {host.EntityDisplayNameCount} (evicted facts leaked back into _entityDisplayNames).");
    }

    // =========================================================================
    // Soul P1 #6: SeenBeatLedger prunes _maxFiredAtByAnchor & matches FromRecords
    // =========================================================================

    [Fact]
    public void Soul_P1_6_SeenBeatLedger_EvictionPrunesAnchorIndex_AndMatchesCaptureFromRecords()
    {
        var ledger = new SeenBeatLedger(maxEntries: 6);
        var obs = new SubjectId(new Guid("a0000006-0000-0000-0000-000000000001"));
        var sid = new StoryletId("p16_storylet");
        var anchors = new SubjectId[20];

        for (int i = 0; i < 20; i++)
        {
            byte[] b = new byte[16];
            BitConverter.GetBytes(i + 1).CopyTo(b, 0);
            b[15] = 0x61;
            anchors[i] = new SubjectId(new Guid(b));
        }

        // Insert 2 entries on anchors[0] where the earlier-revision entry has a HIGHER firedAt (1000m)
        // and the later-revision entry has a LOWER firedAt (500m), then push 6 more unique anchors so
        // the earlier-revision entry on anchors[0] is evicted -> maxFiredAt for anchors[0] must recompute to 500m!
        ledger.MarkDelivered(obs, sid, new ThreadId(1, 0, 0, 1), anchors[0], DeliverySurface.ZoneRadio, StoryletRepeatability.OncePerThread, new Al.FictionalMinutes(1000), firedRevision: 1UL);
        ledger.MarkDelivered(obs, sid, new ThreadId(2, 0, 0, 1), anchors[0], DeliverySurface.ZoneRadio, StoryletRepeatability.OncePerThread, new Al.FictionalMinutes(500), firedRevision: 100UL);

        for (int i = 1; i < 20; i++)
        {
            ledger.MarkDelivered(
                obs,
                sid,
                new ThreadId((ulong)(i + 10), 0, 0, 1),
                anchors[i],
                DeliverySurface.ZoneRadio,
                StoryletRepeatability.OncePerThread,
                new Al.FictionalMinutes((ulong)(i * 20)),
                firedRevision: (ulong)(i + 10));
        }

        Assert.Equal(6, ledger.Count);
        Assert.True(ledger.AnchorIndexCount <= 6, $"Expected AnchorIndexCount <= 6, got {ledger.AnchorIndexCount}");

        SeenBeatLedger restored = SeenBeatLedger.FromRecords(ledger.CaptureRecords(), maxEntries: 6);
        Assert.Equal(ledger.Count, restored.Count);
        Assert.Equal(ledger.AnchorIndexCount, restored.AnchorIndexCount);

        // Live and CaptureRecords->FromRecords MUST agree on IsEligible for EVERY anchor across timestamps!
        ulong[] probeTimes = { 100UL, 400UL, 550UL, 900UL, 1050UL, 2000UL };
        for (int i = 0; i < anchors.Length; i++)
        {
            for (int t = 0; t < probeTimes.Length; t++)
            {
                var probeThread = new ThreadId(9999UL, 0, 0, (ulong)(i + 1));
                bool liveEligible = ledger.IsEligible(obs, sid, probeThread, anchors[i], DeliverySurface.ZoneRadio, StoryletRepeatability.OncePerThread, cooldownMinutes: 100UL, now: new Al.FictionalMinutes(probeTimes[t]));
                bool restoredEligible = restored.IsEligible(obs, sid, probeThread, anchors[i], DeliverySurface.ZoneRadio, StoryletRepeatability.OncePerThread, cooldownMinutes: 100UL, now: new Al.FictionalMinutes(probeTimes[t]));
                Assert.Equal(liveEligible, restoredEligible);
            }
        }

        // Specifically verify anchors[0] recomputed from 1000m down to 500m (eligible at t=650 with cooldown=100)!
        Assert.True(ledger.IsEligible(obs, sid, new ThreadId(8888UL, 0, 0, 1), anchors[0], DeliverySurface.ZoneRadio, StoryletRepeatability.OncePerThread, cooldownMinutes: 100UL, now: new Al.FictionalMinutes(650)));
        Assert.False(ledger.IsEligible(obs, sid, new ThreadId(8888UL, 0, 0, 1), anchors[0], DeliverySurface.ZoneRadio, StoryletRepeatability.OncePerThread, cooldownMinutes: 100UL, now: new Al.FictionalMinutes(550)));
    }

    // =========================================================================
    // Soul P1 #7: RunHost does not watch unadmitted/removed bound entities
    // =========================================================================

    [Fact]
    public void Soul_P1_7_RunHost_DoesNotWatchUnadmittedOrRemovedBoundEntities_AndCleansUpInFinally()
    {
        using CombatFixture fx = BuildCombatFixture();

        Ship MakeUnadmittedShip(Faction faction, string name)
        {
            var lot = fx.Items.CreateLot(fx.SkiffHull, fx.Cache.RefOf(faction), 0.5f);
            var hull = (EquippableItem)fx.Items.CreateInstance(lot);
            return new Ship(fx.Items, fx.Zone0, hull, new EntitySettings())
            {
                Name = name,
                Faction = faction,
            };
        }

        // Create two ships whose constructor sets Zone = fx.Zone0 WITHOUT admitting them to fx.Zone0.Entities.
        Ship unadmittedBefore = MakeUnadmittedShip(fx.FreewayFaction, "UnadmittedBefore");
        Ship unadmittedAfter = MakeUnadmittedShip(fx.HarborFaction, "UnadmittedAfter");
        Ship admittedShip = SpawnShip(fx, fx.FreewayFaction, "AdmittedLive");
        Assert.Same(fx.Zone0, unadmittedBefore.Zone);
        Assert.False(fx.Zone0.Entities.Contains(unadmittedBefore));

        using var host = AetherlightRunHost.CreateForRun(
            fx.Cache,
            fx.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("p17-before", "Before", fx.FreewayFaction, zoneIndex: 0),
                new RunPilotSeed("p17-after", "After", fx.HarborFaction, zoneIndex: 0),
                new RunPilotSeed("p17-live", "Live", fx.FreewayFaction, zoneIndex: 0),
            });

        SubjectId subjBefore = host.LookupPilot("p17-before");
        SubjectId subjAfter = host.LookupPilot("p17-after");
        SubjectId subjLive = host.LookupPilot("p17-live");

        // Bind unadmittedBefore BEFORE Attach(zone).
        host.BindEntity(unadmittedBefore, subjBefore);
        host.BindEntity(admittedShip, subjLive);

        host.Attach(fx.Zone0);
        int watchedAfterAttach = host.GetWatchedEntityCount(fx.Zone0);
        Assert.Equal(fx.Zone0.Entities.Count, watchedAfterAttach);

        // Bind unadmittedAfter AFTER Attach(zone) -> MUST NOT leak a watch!
        host.BindEntity(unadmittedAfter, subjAfter);
        Assert.Equal(watchedAfterAttach, host.GetWatchedEntityCount(fx.Zone0));

        // Remove admittedShip from zone (Zone.Remove leaves Zone set on entity) and re-bind -> MUST NOT leak a watch!
        fx.Zone0.Remove(admittedShip);
        Assert.False(fx.Zone0.Entities.Contains(admittedShip));
        int watchedAfterRemove = host.GetWatchedEntityCount(fx.Zone0);
        Assert.Equal(watchedAfterAttach - 1, watchedAfterRemove);

        host.BindEntity(admittedShip, subjLive);
        Assert.Equal(watchedAfterRemove, host.GetWatchedEntityCount(fx.Zone0));
    }
}
