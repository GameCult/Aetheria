using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using CultMath;
using GameCult.Caching;
using UniRx;
using Xunit;
using static CultMath.math;
using int2 = CultMath.int2;

public sealed class AetherlightStoryPilotsTests : IDisposable
{
    static AetherlightStoryPilotsTests()
    {
        AetherlightBindingTests.InitNativeResolver();
    }

    private readonly TempDirectory _temp = new TempDirectory("aetheria-al7a-");
    private string Root => _temp.Path;
    private string CatalogPath => Path.Combine(Root, "Aetheria.cc");
    private string RunPath => Path.Combine(Root, "run.cc");

    public void Dispose() => _temp.Dispose();

    private sealed class TestFixture : IDisposable
    {
        public CultCache Cache;
        public Galaxy Galaxy;
        public ItemManager Items;
        public Faction PlayerFaction;
        public Faction HarborFaction;
        public int HarborZoneIndex;
        public Zone[] Zones;
        public HullData SkiffHull;
        public HullData HubHull;
        public DockingBayData BerthData;
        public CargoBayData HoldData;
        public CompoundCommodityData OreData;
        public CultRecordKey LiveOrbitKey;
        public CultRecordKey PackedOrbitKey;

        public void Dispose()
        {
            Cache?.Dispose();
        }
    }

    private TestFixture BuildFixture()
    {
        var shape = new Shape(4, 4);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;

        var smallShape = new Shape(1, 1);
        smallShape[new int2(0, 0)] = true;

        CultRecordKey liveOrbitKey;
        CultRecordKey packedOrbitKey;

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
                batch.Upsert(new CargoBayData
                {
                    Name = "Hold",
                    Shape = new Shape(),
                    InteriorShape = shape,
                    Mass = 5,
                });
                batch.Upsert(new CompoundCommodityData
                {
                    Name = "Alloy Plate",
                    Shape = smallShape,
                    MaxStack = 20,
                    Mass = 1,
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
        var holdData = cache.GetByName<CargoBayData>("Hold");
        var oreData = cache.GetByName<CompoundCommodityData>("Alloy Plate");

        liveOrbitKey = cache.Upsert(new OrbitData { Distance = 80f }).Key;
        packedOrbitKey = cache.Upsert(new OrbitData { Distance = 120f }).Key;

        var savedGame = new SavedGame
        {
            InfluenceScale = 1f,
            Factions = new[] { cache.RefOf(freeway), cache.RefOf(harbor) },
            Relationships = new[] { FactionRelationship.Neutral, FactionRelationship.Neutral },
            HomeZones = new Dictionary<int, int> { { 0, 0 }, { 1, 1 } },
            BossZones = new Dictionary<int, int>(),
            DiscoveredZones = new[] { 0, 1 },
            VisitedZones = new[] { 0, 1 },
            ActionBarBindings = Array.Empty<SavedActionBarBinding>(),
            Exit = -1,
            Seed = 42u,
        };

        var tempItems = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var tempStationLot = tempItems.CreateLot(hubHull, cache.RefOf(harbor), 0.5f);
        var tempStationHull = (EquippableItem)tempItems.CreateInstance(tempStationLot);
        var tempStation = new OrbitalEntity(tempItems, null, tempStationHull, packedOrbitKey, new EntitySettings())
        {
            Name = "Packed Harbor Terminal",
            Faction = harbor,
        };
        var packedStationPack = (OrbitalEntityPack)EntitySerializer.Pack(tempStation);
        packedStationPack.Orbit = new CultRecordRef<OrbitData>(packedOrbitKey);

        var zone0Pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(liveOrbitKey) },
        };
        var zone1Pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(packedOrbitKey) },
            Entities = { packedStationPack },
        };

        var initialLots = tempItems.Lots;

        var savedZones = new[]
        {
            new SavedZone
            {
                Name = "Outer Rim",
                Position = float2(0, 0),
                AdjacentZones = new[] { 1 },
                Factions = new[] { 0 },
                Owner = 0,
                Contents = zone0Pack,
            },
            new SavedZone
            {
                Name = "Harbor Anchor",
                Position = float2(10, 0),
                AdjacentZones = new[] { 0 },
                Factions = new[] { 1 },
                Owner = 1,
                Contents = zone1Pack,
            },
        };

        RunSave.Commit(cache, savedGame, savedZones, initialLots);
        var galaxy = new Galaxy(cache, cache.GetGlobal<SavedGame>(), _ => { });
        var items = new ItemManager(1u, cache, RunSave.Lots(cache), TestCatalog.TestSettings(), _ => { });

        // Keep Zone 0 live (Contents != null) and Zone 1 packed (Contents == null, PackedContents != null)
        // so genesis station seeding covers both live and packed galaxy zones.
        var liveZone0 = new Zone(items, new PlanetSettings(), galaxy.Zones[0].PackedContents, galaxy.Zones[0], galaxy);
        galaxy.Zones[0].Contents = liveZone0;

        var liveStationLot = items.CreateLot(hubHull, cache.RefOf(freeway), 0.5f);
        var liveStationHull = (EquippableItem)items.CreateInstance(liveStationLot);
        var liveStation = new OrbitalEntity(items, liveZone0, liveStationHull, liveOrbitKey, new EntitySettings())
        {
            Name = "Rim Waystation",
            Faction = freeway,
        };
        var berthLot = items.CreateLot(berthData, cache.RefOf(freeway), 0.5f);
        var berthItem = (EquippableItem)items.CreateInstance(berthLot);
        Assert.True(liveStation.TryEquip(berthItem, new int2(1, 1)));
        liveZone0.Admit(liveStation, piloted: false);

        int harborZoneIdx = Array.IndexOf(galaxy.Zones, galaxy.HomeZones[harbor]);
        Assert.Equal(1, harborZoneIdx);

        return new TestFixture
        {
            Cache = cache,
            Galaxy = galaxy,
            Items = items,
            PlayerFaction = freeway,
            HarborFaction = harbor,
            HarborZoneIndex = harborZoneIdx,
            Zones = new[] { liveZone0, null },
            SkiffHull = skiffHull,
            HubHull = hubHull,
            BerthData = berthData,
            HoldData = holdData,
            OreData = oreData,
            LiveOrbitKey = liveOrbitKey,
            PackedOrbitKey = packedOrbitKey,
        };
    }

    private static Zone MaterializeZone(TestFixture f, int zoneIndex)
    {
        if (f.Zones[zoneIndex] != null) return f.Zones[zoneIndex];
        var gz = f.Galaxy.Zones[zoneIndex];
        var zone = new Zone(f.Items, new PlanetSettings(), gz.PackedContents, gz, f.Galaxy);
        gz.Contents = zone;
        f.Zones[zoneIndex] = zone;
        return zone;
    }

    private static Ship SpawnShip(TestFixture f, Zone zone, Faction faction, string name, bool withHold = false)
    {
        var lot = f.Items.CreateLot(f.SkiffHull, faction == null ? default : f.Cache.RefOf(faction), 0.5f);
        var hull = (EquippableItem)f.Items.CreateInstance(lot);
        var ship = new Ship(f.Items, zone, hull, new EntitySettings())
        {
            Name = name,
            Faction = faction,
            Position = CultMath.float3.zero,
        };
        if (withHold)
        {
            var holdLot = f.Items.CreateLot(f.HoldData, faction == null ? default : f.Cache.RefOf(faction), 0.5f);
            var holdItem = (EquippableItem)f.Items.CreateInstance(holdLot);
            Assert.True(ship.TryEquip(holdItem, new int2(1, 1)));
        }
        zone.Admit(ship, piloted: false);
        return ship;
    }

    [Fact]
    public void GenesisDeterminism_CoversLiveAndPackedStationsAndExactAffordances()
    {
        using var f = BuildFixture();

        var seeds = new[]
        {
            new RunPilotSeed("player", "Kael", f.PlayerFaction, zoneIndex: f.HarborZoneIndex),
            new RunPilotSeed("vex", "Vex", f.HarborFaction, zoneIndex: f.HarborZoneIndex, office: new OfficeName("harbor_master")),
        };

        using var host1 = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: seeds,
            resources: new[] { "  Dockside 4B  ", "Dockside 4B" },
            owner: new PrincipalId("run@aetheria.local"));

        using var host2 = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: seeds,
            resources: new[] { "Dockside 4B" },
            owner: new PrincipalId("run@aetheria.local"));

        AetherlightRunState s1 = host1.CaptureRunState();
        AetherlightRunState s2 = host2.CaptureRunState();
        Assert.Equal(s1.ExpectedRevision, s2.ExpectedRevision);
        Assert.Equal(s1.ExpectedStateDigest, s2.ExpectedStateDigest);

        // Both live and packed stations are seeded.
        EntityId liveStationPlace = host1.LookupStationPlace(f.LiveOrbitKey.Value);
        EntityId packedStationPlace = host1.LookupStationPlace(f.PackedOrbitKey.Value);
        Assert.False(liveStationPlace.IsEmpty);
        Assert.False(packedStationPlace.IsEmpty);
        Assert.NotEqual(liveStationPlace, packedStationPlace);

        // Zone channels and unique trimmed resource are indexed.
        Assert.False(host1.LookupZoneChannel(0).IsEmpty);
        Assert.False(host1.LookupZoneChannel(1).IsEmpty);
        Assert.False(host1.LookupResource("Dockside 4B").IsEmpty);

        // Pilots get 4 affordances (no duplicate KERNEL_SPEAK_HANDLE); institutions get speak + dialogue_act.
        SubjectId playerId = host1.LookupPilot("player");
        SubjectId harborId = host1.LookupFaction(f.Cache, f.HarborFaction);

        ObserverSnapshot playerSnap = host1.Observer.GetKnowledge(playerId);
        Assert.Equal(4, playerSnap.Affordances.Count);
        Assert.Single(playerSnap.Affordances, a => a.Kind.Value == "speak");
        Assert.Single(playerSnap.Affordances, a => a.Kind.Value == "respond_to_favor");
        Assert.Single(playerSnap.Affordances, a => a.Kind.Value == "dialogue_act");
        Assert.Single(playerSnap.Affordances, a => a.Kind.Value == "accept_contract");

        ObserverSnapshot harborSnap = host1.Observer.GetKnowledge(harborId);
        Assert.Equal(2, harborSnap.Affordances.Count);
        Assert.Single(harborSnap.Affordances, a => a.Kind.Value == "speak");
        Assert.Single(harborSnap.Affordances, a => a.Kind.Value == "dialogue_act");

        // Post-genesis RegisterPilot also receives all 4 affordances.
        SubjectId extraId = host1.RegisterPilot(new RunPilotSeed("rookie", "Rookie", f.PlayerFaction, zoneIndex: 0));
        ObserverSnapshot extraSnap = host1.Observer.GetKnowledge(extraId);
        Assert.Equal(4, extraSnap.Affordances.Count);
    }

    [Fact]
    public void BlownCover_SaveLoad_DeliversInterceptHailWithTargetHintAndOncePerThreadSurvival()
    {
        using var f = BuildFixture();
        Zone harborZone = MaterializeZone(f, f.HarborZoneIndex);

        var seeds = new[]
        {
            new RunPilotSeed("player", "Kael", f.PlayerFaction, zoneIndex: f.HarborZoneIndex),
            new RunPilotSeed("vex", "Vex", f.HarborFaction, zoneIndex: f.HarborZoneIndex, office: new OfficeName("harbor_master")),
            new RunPilotSeed("bystander", "Mira", f.PlayerFaction, zoneIndex: 0),
        };

        using (var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: seeds,
            resources: new[] { "Dockside 4B" },
            owner: new PrincipalId("run@aetheria.local")))
        {
            SubjectId playerId = host.LookupPilot("player");
            SubjectId vexId = host.LookupPilot("vex");
            SubjectId harborId = host.LookupFaction(f.Cache, f.HarborFaction);
            EntityId apt = host.LookupResource("Dockside 4B");

            host.SubmitPlay(NarrativeCommand.BindDependency(vexId, DependencyTarget.Resource(apt)));
            EntityId factId = host.DeclareClaimedReputation(
                vexId,
                ReputationAspect.Discretion,
                "dock-leak-1",
                "Security Breach",
                new Statement("lease ledger forged"),
                deliverTo: new[] { playerId, vexId });
            host.SubmitPlay(NarrativeCommand.CommunicateFact(playerId, factId, Audience.Colocated));
            host.SubmitPlay(NarrativeCommand.ReleaseDependency(vexId, DependencyTarget.Resource(apt)));
            host.SubmitPlay(NarrativeCommand.VacateOffice(harborId, new OfficeName("harbor_master")));
            host.SubmitPlay(NarrativeCommand.AdvancePressure(PressureSource.Subject(playerId), vexId, 2u));

            var playerShip = SpawnShip(f, harborZone, f.PlayerFaction, "Kael Skiff");
            var (savedGame, savedZones) = RunSave.Capture(f.Cache, f.Galaxy, harborZone, playerShip, Array.Empty<SavedActionBarBinding>(), 100);
            RunSave.Commit(f.Cache, savedGame, savedZones, f.Items.Lots, host.CaptureRunState());
        }

        // Verify legacy RunSave.Commit(narrative: null) preserves stored AetherlightRunState.
        using (var checkCache = AetheriaStores.Open(CatalogPath, RunPath, registry: TestCatalog.Registry()))
        {
            AetherlightRunState before = RunSave.Narrative(checkCache);
            Assert.NotNull(before);
            var g = checkCache.GetGlobal<SavedGame>();
            var z = g.Zones.Select(zr => checkCache.Get(zr)).ToArray();
            RunSave.Commit(checkCache, g, z, RunSave.Lots(checkCache));
            AetherlightRunState after = RunSave.Narrative(checkCache);
            Assert.NotNull(after);
            Assert.Equal(before.ExpectedStateDigest, after.ExpectedStateDigest);
            Assert.Equal(before.ExpectedRevision, after.ExpectedRevision);
        }

        // Session 2: Load, rebind, verify display names, targetHint filter, SetMessage prose & causal receipt.
        using (var cache2 = AetheriaStores.Open(CatalogPath, RunPath, registry: TestCatalog.Registry()))
        {
            var galaxy2 = new Galaxy(cache2, cache2.GetGlobal<SavedGame>(), _ => { });
            var items2 = new ItemManager(1u, cache2, RunSave.Lots(cache2), TestCatalog.TestSettings(), _ => { });
            var zone2 = new Zone(items2, new PlanetSettings(), galaxy2.Zones[f.HarborZoneIndex].PackedContents, galaxy2.Zones[f.HarborZoneIndex], galaxy2);
            galaxy2.Zones[f.HarborZoneIndex].Contents = zone2;

            using var reloaded = AetherlightRunHost.Load(cache2, galaxy2);
            reloaded.Attach(zone2);

            SubjectId vexId2 = reloaded.LookupPilot("vex");
            SubjectId playerId2 = reloaded.LookupPilot("player");
            SubjectId bystanderId2 = reloaded.LookupPilot("bystander");

            var harbor2 = cache2.GetByName<Faction>("Harbor Authority");
            var skiff2 = cache2.GetByName<HullData>("Skiff");
            var vexShip2 = new Ship(items2, zone2, (EquippableItem)items2.CreateInstance(items2.CreateLot(skiff2, cache2.RefOf(harbor2), 0.5f)), new EntitySettings());
            zone2.Admit(vexShip2, piloted: false);
            reloaded.BindEntity(vexShip2, vexId2);

            Assert.True(reloaded.TryGetBoundSubject(vexShip2, out SubjectId boundCheck));
            Assert.Equal(vexId2, boundCheck);

            int hailedCount = 0;
            using var hailSub = zone2.PilotHailed.Subscribe(_ => hailedCount++);

            // targetHint mismatch returns empty and does NOT mark SeenBeatLedger.
            IReadOnlyList<WovenBeat> filteredOut = reloaded.DeliverInterceptHails(vexShip2, vexId2, targetHint: bystanderId2);
            Assert.Empty(filteredOut);
            Assert.Empty(vexShip2.Messages);

            // Matching targetHint delivers the dispossession hail with real display names.
            IReadOnlyList<WovenBeat> delivered = reloaded.DeliverInterceptHails(vexShip2, vexId2, targetHint: playerId2);
            WovenBeat beat = Assert.Single(delivered);
            Assert.Equal("bc_dispossess_hail_default", beat.StoryletId.Value);
            Assert.Contains("Kael", beat.FormattedText, StringComparison.Ordinal);
            Assert.Contains("Vex", beat.FormattedText, StringComparison.Ordinal);
            Assert.Contains("Dockside 4B", beat.FormattedText, StringComparison.Ordinal);
            Assert.DoesNotContain("apartment", beat.FormattedText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("lease ledger forged", beat.FormattedText, StringComparison.Ordinal);
            Assert.Contains(beat.FormattedText, vexShip2.Messages.Keys);
            Assert.Equal(0, hailedCount); // Entity.SetMessage never emits Zone.PilotHailed!

            // Second call returns empty (OncePerThread).
            Assert.Empty(reloaded.DeliverInterceptHails(vexShip2, vexId2, targetHint: playerId2));

            // Save SeenBeatLedger state and reload a 3rd session: OncePerThread still holds!
            LiveRegion.Fill(items2, galaxy2);
            var freeway2 = cache2.GetByName<Faction>("Freeway Guild");
            var playerShip2 = new Ship(items2, zone2, (EquippableItem)items2.CreateInstance(items2.CreateLot(skiff2, cache2.RefOf(freeway2), 0.5f)), new EntitySettings());
            zone2.Admit(playerShip2, piloted: false);
            var (sg2, sz2) = RunSave.Capture(cache2, galaxy2, zone2, playerShip2, Array.Empty<SavedActionBarBinding>(), 100);
            RunSave.Commit(cache2, sg2, sz2, items2.Lots, reloaded.CaptureRunState());
        }

        using (var cache3 = AetheriaStores.Open(CatalogPath, RunPath, registry: TestCatalog.Registry()))
        {
            var galaxy3 = new Galaxy(cache3, cache3.GetGlobal<SavedGame>(), _ => { });
            var items3 = new ItemManager(1u, cache3, RunSave.Lots(cache3), TestCatalog.TestSettings(), _ => { });
            var zone3 = new Zone(items3, new PlanetSettings(), galaxy3.Zones[f.HarborZoneIndex].PackedContents, galaxy3.Zones[f.HarborZoneIndex], galaxy3);

            using var reloaded3 = AetherlightRunHost.Load(cache3, galaxy3);
            SubjectId vexId3 = reloaded3.LookupPilot("vex");
            SubjectId playerId3 = reloaded3.LookupPilot("player");
            var harbor3 = cache3.GetByName<Faction>("Harbor Authority");
            var skiff3 = cache3.GetByName<HullData>("Skiff");
            var vexShip3 = new Ship(items3, zone3, (EquippableItem)items3.CreateInstance(items3.CreateLot(skiff3, cache3.RefOf(harbor3), 0.5f)), new EntitySettings());
            zone3.Admit(vexShip3, piloted: false);

            Assert.Empty(reloaded3.DeliverInterceptHails(vexShip3, vexId3, targetHint: playerId3));
            Assert.Empty(vexShip3.Messages);
        }
    }

    [Fact]
    public void TamperedDigestCorruptJournalAndInvalidSavedSeenBeat_AreRefusedLoudly()
    {
        using var f = BuildFixture();

        byte[] cleanJournal;
        ulong cleanRev;
        string cleanDigest;

        using (var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[] { new RunPilotSeed("p1", "Kael", f.PlayerFaction, zoneIndex: 0) }))
        {
            AetherlightRunState state = host.CaptureRunState();
            cleanJournal = state.JournalBytes;
            cleanRev = state.ExpectedRevision;
            cleanDigest = state.ExpectedStateDigest;

            // Missing run state throws.
            Assert.Throws<InvalidOperationException>(() => AetherlightRunHost.Load(f.Cache, f.Galaxy));
        }

        // Direct AetherlightSystemBridge.Open refuses tampered ExpectedStateDigest and corrupt bytes.
        var digestEx = Assert.Throws<AetherlightException>(() =>
            AetherlightSystemBridge.Open(cleanJournal, new OpenMeta(new ExpectedHead(cleanRev, "sha256:0000")), out _));
        Assert.Equal(AlStatus.HeadMismatch, digestEx.Status);

        byte[] corrupt = (byte[])cleanJournal.Clone();
        corrupt[corrupt.Length / 2] ^= 0xff;
        var corruptEx = Assert.Throws<AetherlightException>(() =>
            AetherlightSystemBridge.Open(corrupt, new OpenMeta(), out _));
        Assert.Equal(AlStatus.CorruptJournal, corruptEx.Status);

        // Tampered state committed to RunSave is refused loudly by AetherlightRunHost.Load.
        var savedGame = f.Cache.GetGlobal<SavedGame>();
        var savedZones = savedGame.Zones.Select(z => f.Cache.Get(z)).ToArray();

        RunSave.Commit(f.Cache, savedGame, savedZones, f.Items.Lots, new AetherlightRunState
        {
            JournalBytes = cleanJournal,
            ExpectedRevision = cleanRev,
            ExpectedStateDigest = "sha256:deadbeef",
        });
        var loadDigestEx = Assert.Throws<AetherlightException>(() => AetherlightRunHost.Load(f.Cache, f.Galaxy));
        Assert.Equal(AlStatus.HeadMismatch, loadDigestEx.Status);

        RunSave.Commit(f.Cache, savedGame, savedZones, f.Items.Lots, new AetherlightRunState
        {
            JournalBytes = corrupt,
            ExpectedRevision = cleanRev,
            ExpectedStateDigest = cleanDigest,
        });
        var loadCorruptEx = Assert.Throws<AetherlightException>(() => AetherlightRunHost.Load(f.Cache, f.Galaxy));
        Assert.Equal(AlStatus.CorruptJournal, loadCorruptEx.Status);

        // Invalid SavedSeenBeat validation in ToSeenBeatRecords().
        var validBeat = new SavedSeenBeat
        {
            Observer = Guid.NewGuid(),
            StoryletId = "bc_hail_default",
            ThreadP0 = 1UL,
            AnchorSubject = Guid.NewGuid(),
            Surface = (int)DeliverySurface.InterceptHail,
            Repeatability = (int)StoryletRepeatability.OncePerThread,
            LastFiredAt = 10UL,
            LastFiredRevision = 2UL,
            FireCount = 1u,
        };

        SavedSeenBeat CloneBeat(Action<SavedSeenBeat> mutate)
        {
            var b = new SavedSeenBeat
            {
                Observer = validBeat.Observer,
                StoryletId = validBeat.StoryletId,
                ThreadP0 = validBeat.ThreadP0,
                ThreadP1 = validBeat.ThreadP1,
                ThreadP2 = validBeat.ThreadP2,
                ThreadP3 = validBeat.ThreadP3,
                AnchorSubject = validBeat.AnchorSubject,
                Surface = validBeat.Surface,
                Repeatability = validBeat.Repeatability,
                LastFiredAt = validBeat.LastFiredAt,
                LastFiredRevision = validBeat.LastFiredRevision,
                FireCount = validBeat.FireCount,
            };
            mutate(b);
            return b;
        }

        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { null } }.ToSeenBeatRecords());
        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { CloneBeat(b => b.Observer = Guid.Empty) } }.ToSeenBeatRecords());
        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { CloneBeat(b => b.AnchorSubject = Guid.Empty) } }.ToSeenBeatRecords());
        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { CloneBeat(b => b.ThreadP0 = 0UL) } }.ToSeenBeatRecords());
        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { CloneBeat(b => b.StoryletId = "  ") } }.ToSeenBeatRecords());
        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { CloneBeat(b => b.Surface = 999) } }.ToSeenBeatRecords());
        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { CloneBeat(b => b.Repeatability = -1) } }.ToSeenBeatRecords());
        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { CloneBeat(b => b.FireCount = 0u) } }.ToSeenBeatRecords());
        Assert.Throws<InvalidOperationException>(() => new AetherlightRunState { SeenBeats = { CloneBeat(_ => { }), CloneBeat(_ => { }) } }.ToSeenBeatRecords());

        // Cooldown survival via SavedSeenBeat roundtrip.
        var cooldownRecord = new SeenBeatRecord(
            new SubjectId(validBeat.Observer),
            new StoryletId("cool_story"),
            new ThreadId(10UL, 0UL, 0UL, 0UL),
            new SubjectId(validBeat.AnchorSubject),
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.CooldownOnly,
            new FictionalMinutes(100UL),
            4UL,
            2u);
        var stateWithCooldown = AetherlightRunState.FromSeenBeatRecords(cleanJournal, cleanRev, cleanDigest, new[] { cooldownRecord });
        SeenBeatLedger restoredLedger = SeenBeatLedger.FromRecords(stateWithCooldown.ToSeenBeatRecords());
        Assert.False(restoredLedger.IsEligible(
            cooldownRecord.Observer,
            cooldownRecord.StoryletId,
            cooldownRecord.ThreadId,
            cooldownRecord.AnchorSubject,
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.CooldownOnly,
            cooldownMinutes: 50UL,
            now: new FictionalMinutes(149UL)));
        Assert.True(restoredLedger.IsEligible(
            cooldownRecord.Observer,
            cooldownRecord.StoryletId,
            cooldownRecord.ThreadId,
            cooldownRecord.AnchorSubject,
            DeliverySurface.ZoneRadio,
            StoryletRepeatability.CooldownOnly,
            cooldownMinutes: 50UL,
            now: new FictionalMinutes(150UL)));
    }

    [Fact]
    public void DialogueAsWorldAction_ContractExecutionAndRevisionMismatchRace()
    {
        using var f = BuildFixture();
        Zone zone0 = f.Zones[0];

        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("debtor", "Debtor", f.PlayerFaction, zoneIndex: 0),
                new RunPilotSeed("creditor", "Creditor", f.PlayerFaction, zoneIndex: 0),
            });

        SubjectId debtorId = host.LookupPilot("debtor");
        SubjectId creditorId = host.LookupPilot("creditor");

        host.SubmitPlay(NarrativeCommand.CreateCommitment(
            debtorId,
            creditorId,
            CommitmentKind.Obligation,
            new FictionalMinutes(10),
            null,
            Array.Empty<BoundPrecondition>(),
            new Statement("Deliver harbor manifest.")));
        host.AdvanceTime(15u);

        WovenContractOffer debtorOffer = Assert.Single(host.QueryContracts(debtorId));
        WovenContractOffer creditorOffer = Assert.Single(host.QueryContracts(creditorId));
        Assert.NotNull(debtorOffer.Action);
        Assert.NotNull(creditorOffer.Action);
        Assert.Equal("respond_to_favor", debtorOffer.Action.AffordanceKind.Value);
        Assert.Equal(debtorOffer.CommitmentKey, creditorOffer.CommitmentKey);

        ulong raceRev = host.HeadRevision;
        SubmitReceipt winReceipt = host.ExecuteAction(debtorId, debtorOffer.Action, raceRev);
        Assert.True(winReceipt.EventId.HasValue);
        Assert.Equal(raceRev + 1UL, host.HeadRevision);

        var raceEx = Assert.Throws<AetherlightException>(() =>
            host.ExecuteAction(creditorId, creditorOffer.Action, raceRev));
        Assert.Equal(AlStatus.RevisionMismatch, raceEx.Status);

        // DeliverZoneRadio also delivers beats to Entity.Messages and respects OncePerThread.
        var radioShip = SpawnShip(f, zone0, f.PlayerFaction, "Radio Receiver");
        IReadOnlyList<WovenBeat> radioBeats = host.DeliverZoneRadio(radioShip, creditorId);
        WovenBeat radioBeat = Assert.Single(radioBeats);
        Assert.Contains(radioBeat.FormattedText, radioShip.Messages.Keys);
        Assert.Empty(host.DeliverZoneRadio(radioShip, creditorId));
    }

    [Fact]
    public void ScanLowering_ReadsSupplyChainIntelOnlyWithZeroLeak()
    {
        using var f = BuildFixture();
        Zone zone0 = f.Zones[0];

        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("scanner", "Scanner", f.PlayerFaction, zoneIndex: 0),
                new RunPilotSeed("target", "Target", f.HarborFaction, zoneIndex: 0),
            });

        SubjectId scannerId = host.LookupPilot("scanner");
        SubjectId targetId = host.LookupPilot("target");

        Ship scannerShip = SpawnShip(f, zone0, f.PlayerFaction, "Scout");
        Ship targetShip = SpawnShip(f, zone0, f.HarborFaction, "Hauler", withHold: true);

        int oreLot = f.Items.CreateLot(f.OreData, f.Cache.RefOf(f.HarborFaction), 0.75f);
        var ore = new CompoundCommodity { Data = f.Cache.RefOf<ItemData>(f.OreData), Quantity = 5, Lot = oreLot };
        Assert.True(targetShip.CargoBays[0].TryStore(ore));

        // Attach before BindEntity works and lowers SupplyChainIntel scan on RecordInspection.
        host.Attach(zone0);
        host.BindEntity(scannerShip, scannerId);

        ulong revBefore = host.HeadRevision;
        scannerShip.RecordInspection(targetShip);
        Assert.Equal(revBefore + 1UL, host.HeadRevision);

        ObserverSnapshot scannerKnowledge = host.Observer.GetKnowledge(scannerId);
        KnowledgeView scanFact = Assert.Single(scannerKnowledge.Knowledge);
        string expectedLotTag = SupplyChainIntel.FormatLotTag(oreLot);
        Assert.Contains(expectedLotTag, scanFact.Statement.Value, StringComparison.Ordinal);
        Assert.DoesNotContain($"Lot {oreLot}", scanFact.Statement.Value, StringComparison.Ordinal);

        // Zero leak to other observer.
        ObserverSnapshot targetKnowledge = host.Observer.GetKnowledge(targetId);
        Assert.Empty(targetKnowledge.Knowledge);

        // Station ObservedStationIntel lowering also works directly.
        var stationIntel = new ObservedStationIntel(
            new CultRecordRef<OrbitData>(f.LiveOrbitKey),
            f.Cache.RefOf<ItemData>(f.HubHull),
            f.Cache.RefOf(f.PlayerFaction),
            default,
            10.0,
            10.0,
            zone0.GalaxyZone.Name,
            hasOperationalWorkshop: false,
            new QualityBand("Common", 0.5f),
            hasRecipeFacility: false,
            Array.Empty<ObservedDockedShipIntel>(),
            Array.Empty<ObservedItemIntel>(),
            Array.Empty<ObservedShipmentIntel>());
        EntityId stationFactId = host.LowerScanObservation(scannerId, in stationIntel);
        Assert.False(stationFactId.IsEmpty);
    }

    [Fact]
    public void CustodyRoundtrip_ReusesPlacesAndRoutesAndRejectsOversizedKeys()
    {
        using var f = BuildFixture();

        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[] { new RunPilotSeed("pilot-custody", "Kael", f.PlayerFaction, zoneIndex: 0) });

        SubjectId pilot = host.LookupPilot("pilot-custody");
        EntityId zone0Place = host.LookupZonePlace(0);
        EntityId zone1Place = host.LookupZonePlace(1);

        // Cannot recover pod when not in pod.
        Assert.Throws<InvalidOperationException>(() => host.RecoverPod(pilot, 0));

        // 1st EjectToPod -> RecoverPod(1)
        host.EjectToPod(pilot);
        EntityId podPlace = host.Observer.GetKnowledge(pilot).Position.Value;
        Assert.NotEqual(zone0Place, podPlace);

        host.RecoverPod(pilot, 1);
        Assert.Equal(zone1Place, host.Observer.GetKnowledge(pilot).Position.Value);

        // MoveToAirlock -> BringAboard -> EjectToPod -> RecoverPod(0)
        host.MoveToAirlock(pilot);
        EntityId airlockPlace = host.Observer.GetKnowledge(pilot).Position.Value;
        Assert.NotEqual(zone1Place, airlockPlace);

        host.BringAboard(pilot);
        EntityId aboardPlace = host.Observer.GetKnowledge(pilot).Position.Value;
        Assert.NotEqual(airlockPlace, aboardPlace);

        host.EjectToPod(pilot);
        Assert.Equal(podPlace, host.Observer.GetKnowledge(pilot).Position.Value);
        host.RecoverPod(pilot, 0);
        Assert.Equal(zone0Place, host.Observer.GetKnowledge(pilot).Position.Value);

        // 2nd EjectToPod from zone:0 -> pod reuses BOTH existing custody place and route (only +1 rev for OpenRouteAndRelocate!).
        ulong revBeforeReuse = host.HeadRevision;
        host.EjectToPod(pilot);
        Assert.Equal(revBeforeReuse + 1UL, host.HeadRevision);
        Assert.Equal(podPlace, host.Observer.GetKnowledge(pilot).Position.Value);

        // UTF-8 byte boundary validation on PilotKey (>192) and eventRef (>159).
        string tooLongPilotKey = new string('p', 193);
        Assert.Throws<ArgumentException>(() => host.RegisterPilot(new RunPilotSeed(tooLongPilotKey, "Long", f.PlayerFaction)));

        string tooLongEventRef = new string('e', 160);
        Assert.Throws<ArgumentException>(() =>
            host.DeclareClaimedReputation(pilot, ReputationAspect.Capability, tooLongEventRef, "Rep", new Statement("x")));

        // RetirePilot retires subject cleanly.
        host.RetirePilot(pilot);
        Assert.True(host.Observer.GetKnowledge(pilot).Retired);
    }

    [Fact]
    public void DeathDockAndHail_LowerAcrossTryDockRemoveAndSkipBlankHails()
    {
        using var f = BuildFixture();
        Zone zone0 = f.Zones[0];
        OrbitalEntity station = zone0.Entities.OfType<OrbitalEntity>().Single();

        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("dock-pilot", "DockPilot", f.PlayerFaction, zoneIndex: 0),
                new RunPilotSeed("death-pilot", "DeathPilot", f.PlayerFaction, zoneIndex: 0),
            });

        SubjectId dockPilot = host.LookupPilot("dock-pilot");
        SubjectId deathPilot = host.LookupPilot("death-pilot");

        Ship dockShip = SpawnShip(f, zone0, f.PlayerFaction, "Dock Ship");
        Ship deathShip = SpawnShip(f, zone0, f.PlayerFaction, "Doomed Ship");

        // Attach BEFORE BindEntity.
        host.Attach(zone0);
        host.BindEntity(dockShip, dockPilot);
        host.BindEntity(deathShip, deathPilot);

        // Blank / whitespace hail is skipped without touching HeadRevision.
        ulong revBeforeBlank = host.HeadRevision;
        dockShip.Command.Hail("   \t  ");
        zone0.Update(0.1f);
        Assert.Equal(revBeforeBlank, host.HeadRevision);

        // Non-blank hail lowers trimmed speech act.
        dockShip.Command.Hail("  Requesting berth clearance.  ");
        zone0.Update(0.1f);
        Assert.Equal(revBeforeBlank + 1UL, host.HeadRevision);

        // Ship.Docked fires across TryDock's Zone.Remove (Parent != null), then Undocked fires on TryUndock.
        ulong revBeforeDock = host.HeadRevision;
        EquippedDockingBay bay = station.TryDock(dockShip);
        Assert.NotNull(bay);
        Assert.Equal(revBeforeDock + 1UL, host.HeadRevision);
        Assert.Contains(host.Observer.GetKnowledge(dockPilot).Knowledge, k => k.Statement.Value.Contains("Docked at", StringComparison.Ordinal));

        Assert.True(station.TryUndock(dockShip));
        Assert.Equal(revBeforeDock + 2UL, host.HeadRevision);
        Assert.Contains(host.Observer.GetKnowledge(dockPilot).Knowledge, k => k.Statement.Value.Contains("Undocked from", StringComparison.Ordinal));

        // Entity.Death lowers loss fact WITHOUT auto-retiring the pilot.
        ulong revBeforeDeath = host.HeadRevision;
        deathShip.HeatstrokeDeath.OnNext(Unit.Default);
        Assert.Equal(revBeforeDeath + 1UL, host.HeadRevision);
        ObserverSnapshot deathSnap = host.Observer.GetKnowledge(deathPilot);
        Assert.False(deathSnap.Retired);
        Assert.Contains(deathSnap.Knowledge, k => k.Statement.Value.Contains("lost hull", StringComparison.Ordinal));

        // Pilot can still eject to pod after ship loss.
        host.EjectToPod(deathPilot);
        host.RecoverPod(deathPilot, 0);

        // Detach evicts entity bindings for zone0.
        host.Detach(zone0);
        Assert.False(host.TryGetBoundSubject(dockShip, out _));
        Assert.False(host.TryGetBoundSubject(deathShip, out _));
    }

    [Fact]
    public void CrossZoneTransfer_DisposesOldWatchAndPreservesBindingAcrossSourceDetach()
    {
        using var f = BuildFixture();
        Zone zone0 = f.Zones[0];
        Zone zone1 = MaterializeZone(f, 1);

        using var host = AetherlightRunHost.CreateForRun(
            f.Cache,
            f.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("xfer-a", "TransferA", f.PlayerFaction, zoneIndex: 0),
                new RunPilotSeed("xfer-b", "TransferB", f.PlayerFaction, zoneIndex: 0),
            });

        SubjectId pilotA = host.LookupPilot("xfer-a");
        SubjectId pilotB = host.LookupPilot("xfer-b");
        Ship shipA = SpawnShip(f, zone0, f.PlayerFaction, "Transfer Ship A");
        Ship shipB = SpawnShip(f, zone0, f.PlayerFaction, "Transfer Ship B");

        host.Attach(zone0);
        host.Attach(zone1);
        host.BindEntity(shipA, pilotA);
        host.BindEntity(shipB, pilotB);

        // Mirror HaulRun.Transfer for both ships while zone0 and zone1 are both attached.
        zone0.Remove(shipA);
        shipA.Deactivate();
        shipA.Zone = zone1;
        zone1.Admit(shipA, piloted: true);

        zone0.Remove(shipB);
        shipB.Deactivate();
        shipB.Zone = zone1;
        zone1.Admit(shipB, piloted: true);

        // Even with zone0 still attached, death on shipA in zone1 emits only 1 loss fact.
        ulong revBeforeDeath = host.HeadRevision;
        shipA.HeatstrokeDeath.OnNext(Unit.Default);
        Assert.Equal(revBeforeDeath + 1UL, host.HeadRevision);
        int lossFacts = host.Observer.GetKnowledge(pilotA).Knowledge
            .Count(k => k.Statement.Value.Contains("lost hull", StringComparison.Ordinal));
        Assert.Equal(1, lossFacts);

        // Detaching zone0 must not evict shipB now living in zone1; detaching zone1 must evict it.
        host.Detach(zone0);
        Assert.True(host.TryGetBoundSubject(shipB, out SubjectId boundAfterZone0Detach));
        Assert.Equal(pilotB, boundAfterZone0Detach);

        host.Detach(zone1);
        Assert.False(host.TryGetBoundSubject(shipB, out _));
    }

    [Fact]
    public void RegisterPilot_InvalidFactionWithOffice_ThrowsWithoutCommittingPilot()
    {
        using var f = BuildFixture();
        using var host = AetherlightRunHost.CreateForRun(f.Cache, f.Galaxy);

        ulong revBefore = host.HeadRevision;
        var unregisteredFaction = new Faction { Name = "Ghost Guild", ShortName = "GHG" };
        var seed = new RunPilotSeed(
            "orphan-check",
            "Orphan Pilot",
            unregisteredFaction,
            zoneIndex: 0,
            office: new OfficeName("Harbor Master"));

        Assert.Throws<InvalidOperationException>(() => host.RegisterPilot(seed));
        Assert.Equal(revBefore, host.HeadRevision);
        Assert.Throws<KeyNotFoundException>(() => host.LookupPilot("orphan-check"));
    }

    [Fact]
    public void SourceHygiene_EnforcesNegativeChecksAndFfiFreeSim()
    {
        string repoRoot = TestCatalog.FindRepoRoot();
        string runHostPath = Path.Combine(repoRoot, "Assets", "Scripts", "ServerShared", "Aetherlight", "AetherlightRunHost.cs");
        string runStatePath = Path.Combine(repoRoot, "Assets", "Scripts", "ServerShared", "Aetherlight", "AetherlightRunState.cs");
        string zonePath = Path.Combine(repoRoot, "Assets", "Scripts", "ServerShared", "Zone.cs");
        string galaxyPath = Path.Combine(repoRoot, "Assets", "Scripts", "ServerShared", "Galaxy.cs");
        string entityPath = Path.Combine(repoRoot, "Assets", "Scripts", "ServerShared", "Entity.cs");

        string runHost = File.ReadAllText(runHostPath);
        string runState = File.ReadAllText(runStatePath);
        string zone = File.ReadAllText(zonePath);
        string galaxy = File.ReadAllText(galaxyPath);
        string entity = File.ReadAllText(entityPath);

        var forbiddenBoth = new Regex(@"ProvenanceLedger|UnityEngine|System\.Text\.RegularExpressions|System\.Text\.Json|\bunsafe\b|\brecord\b|\binit;");
        Assert.DoesNotMatch(forbiddenBoth, runHost);
        Assert.DoesNotMatch(forbiddenBoth, runState);

        var forbiddenHostOnly = new Regex(@"GetRankedThreads|internal .*Bridge|public .*Bridge");
        Assert.DoesNotMatch(forbiddenHostOnly, runHost);

        Assert.DoesNotContain("Aetherlight", zone, StringComparison.Ordinal);
        Assert.DoesNotContain("Aetherlight", galaxy, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"PilotHailed\.OnNext"), entity);
    }

    [Fact]
    public void Load_RebuildsDiplomaticChannelIndexesWithoutRedeclaring()
    {
        EntityId pairBefore;
        EntityId broadcastBefore;
        SubjectId playerId;
        SubjectId vexId;
        ulong revAfterChannels;

        using (var f = BuildFixture())
        {
            Zone harborZone = MaterializeZone(f, f.HarborZoneIndex);
            var seeds = new[]
            {
                new RunPilotSeed("player", "Kael", f.PlayerFaction, zoneIndex: f.HarborZoneIndex),
                new RunPilotSeed("vex", "Vex", f.HarborFaction, zoneIndex: f.HarborZoneIndex),
            };

            using var host = AetherlightRunHost.CreateForRun(
                f.Cache,
                f.Galaxy,
                pilots: seeds,
                resources: Array.Empty<string>(),
                owner: new PrincipalId("run@aetheria.local"));
            playerId = host.LookupPilot("player");
            vexId = host.LookupPilot("vex");
            pairBefore = host.EnsureDiplomaticPairChannel(playerId, vexId);
            broadcastBefore = host.EnsureDiplomaticBroadcastChannel(new[] { playerId, vexId });
            revAfterChannels = host.HeadRevision;

            var playerShip = SpawnShip(f, harborZone, f.PlayerFaction, "Kael Skiff");
            var (savedGame, savedZones) = RunSave.Capture(f.Cache, f.Galaxy, harborZone, playerShip, Array.Empty<SavedActionBarBinding>(), 100);
            RunSave.Commit(f.Cache, savedGame, savedZones, f.Items.Lots, host.CaptureRunState());
        }

        using (var cache2 = AetheriaStores.Open(CatalogPath, RunPath, registry: TestCatalog.Registry()))
        {
            var galaxy2 = new Galaxy(cache2, cache2.GetGlobal<SavedGame>(), _ => { });
            using var reloaded = AetherlightRunHost.Load(cache2, galaxy2);

            // Reversed order must still hit the canonicalized pair channel without declaring a duplicate.
            EntityId pairAfter = reloaded.EnsureDiplomaticPairChannel(vexId, playerId);
            EntityId broadcastAfter = reloaded.EnsureDiplomaticBroadcastChannel(new[] { playerId, vexId });

            Assert.Equal(pairBefore, pairAfter);
            Assert.Equal(broadcastBefore, broadcastAfter);
            Assert.Equal(revAfterChannels, reloaded.HeadRevision);
        }
    }
}
