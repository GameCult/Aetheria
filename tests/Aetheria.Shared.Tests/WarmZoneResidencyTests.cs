/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Njordr;
using GameCult.Valhalla;
using Xunit;

public sealed class WarmZoneResidencyTests : IDisposable
{
    private const float Dt = 1f / 30f;

    private readonly TempDirectory _temp = new TempDirectory("aetheria-warm-zones-");
    private readonly string _root = TestCatalog.FindRepoRoot();
    private readonly string _composedCatalogPath;
    private readonly AuthoredSettings _authored;
    private readonly string _startingHull;
    private int _runSeq;

    public WarmZoneResidencyTests()
    {
        _composedCatalogPath = AetherDb.ComposeBooted(_root, _temp.Path);
        _authored = AuthoredSettings.Load(_root);
        _startingHull = AetheriaNjordrWorld.ReadStartingHullName(_root);
    }

    public void Dispose()
    {
        _temp.Dispose();
    }

    private sealed class StubSideDriver : IZoneSideDriver
    {
        public object SideKey { get; }
        public bool IsEmpty => false;
        public int RemovedCount { get; private set; }

        public StubSideDriver(object sideKey) => SideKey = sideKey;
        public void Step(float deltaTime) { }
        public void OnShipRemoved(Ship ship) => RemovedCount++;
    }

    private AetheriaNjordrWorld CreateWorld(
        int seed = 1,
        int sideCount = 2,
        int? activeZoneIndex = null,
        bool trackEntranceAsActiveZone = false,
        IEnumerable<int> initialWarmZoneIndices = null,
        WarmZonePolicy warmZonePolicy = null,
        bool keepAutonomousHaulers = false)
    {
        var sides = new SideSpec[sideCount];
        var bots = new string[sideCount];
        for (int s = 0; s < sideCount; s++)
        {
            sides[s] = new SideSpec("contender", 1);
            bots[s] = $"bot-{s}";
        }

        var fixture = new MatchFixture(0, "demo-terminus", seed, "warm-zones", sides, bots);
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);
        string runPath = Path.Combine(_temp.Path, $"run-{++_runSeq}.cc");

        return new AetheriaNjordrWorld(
            _root,
            _composedCatalogPath,
            runPath,
            fixture,
            rootSeed,
            _authored,
            _startingHull,
            NjordrMatchRules.DefaultStrategic,
            AetheriaGateConfig.Closed,
            activeZoneIndex: activeZoneIndex,
            trackEntranceAsActiveZone: trackEntranceAsActiveZone,
            fallbackBuildBills: null,
            initialWarmZoneIndices: initialWarmZoneIndices,
            warmZonePolicy: warmZonePolicy,
            keepAutonomousHaulers: keepAutonomousHaulers);
    }

    private static WorldTickResult StepMinute(AetheriaNjordrWorld world, long tick) =>
        world.Step(
            tick,
            new FictionalMinutes(tick),
            TickMinutes.OneMinute,
            Array.AsReadOnly(Array.Empty<StrategicOrder>()),
            (ulong) tick);

    private static (int fromIdx, int toIdx) FindAdjacentZonePair(Galaxy galaxy, bool requireTargetIndexHigher = false)
    {
        for (int i = 0; i < galaxy.Zones.Length; i++)
        {
            GalaxyZone gz = galaxy.Zones[i];
            if (gz.Contents == null) continue;
            for (int j = 0; j < gz.AdjacentZones.Count; j++)
            {
                GalaxyZone adj = gz.AdjacentZones[j];
                if (adj.Contents == null) continue;
                int adjIdx = Array.IndexOf(galaxy.Zones, adj);
                if (adjIdx < 0) continue;
                if (requireTargetIndexHigher && adjIdx <= i) continue;
                return (i, adjIdx);
            }
        }
        throw new InvalidOperationException("No matching adjacent zone pair found in galaxy.");
    }

    private static Ship SpawnTestShip(AetheriaNjordrWorld world, Zone zone, bool piloted, bool isPlayerShip)
    {
        HullData hull = world.Items.ItemData.GetAll<HullData>().First(h => h.Name == AetheriaNjordrWorld.ReadStartingHullName(TestCatalog.FindRepoRoot()));
        Faction owner = zone.GalaxyZone.Owner ?? world.Galaxy.Factions[0];
        int lot = world.Items.CreateLot(hull, world.Cache.RefOf(owner), 0.5f);
        var hullItem = (EquippableItem) world.Items.CreateInstance(lot);
        var ship = new Ship(world.Items, zone, hullItem, world.Items.GameplaySettings.DefaultEntitySettings);
        ship.Faction = owner;
        ship.IsPlayerShip = isPlayerShip;
        zone.Admit(ship, piloted: piloted);
        return ship;
    }

    [Fact]
    public void MultiZone_SimultaneousStepping_AscendingOrder_And_ColdZoneExclusion()
    {
        using var world = CreateWorld(initialWarmZoneIndices: new[] { 2, 0 });

        // WarmZoneIndices must always be sorted in deterministic ascending order.
        Assert.Equal(new[] { 0, 2 }, world.WarmZones.WarmZoneIndices.ToArray());

        Zone z0 = world.Galaxy.Zones[0].Contents;
        Zone z1 = world.Galaxy.Zones[1].Contents;
        Zone z2 = world.Galaxy.Zones[2].Contents;
        Assert.NotNull(z0);
        Assert.NotNull(z1);
        Assert.NotNull(z2);

        for (int i = 0; i < 30; i++)
            world.StepWarmZones(Dt);

        Assert.Equal(1.0, z0.ExactTime, 3);
        Assert.Equal(1.0, z2.ExactTime, 3);
        Assert.Equal(0.0, z1.ExactTime, 6);
        Assert.Equal(1.0, world.SimTime, 3);

        // Step minute boundary: cold zone z1 advances to 60s; warm zones stay at their 30 Hz time (1.0s).
        StepMinute(world, 1L);
        Assert.Equal(60.0, z1.ExactTime, 6);
        Assert.Equal(1.0, z0.ExactTime, 3);
        Assert.Equal(1.0, z2.ExactTime, 3);
        Assert.True(world.Ledger.VerifyConservation());
    }

    [Fact]
    public void MidMinute_WarmUp_CatchesUp_And_MaintainsBayLedgerParity()
    {
        using var world = CreateWorld(activeZoneIndex: 0);

        Zone z0 = world.Galaxy.Zones[0].Contents;
        Zone z1 = world.Galaxy.Zones[1].Contents;

        // Step warm zone 0 to ~30s mid-minute.
        for (int i = 0; i < 900; i++)
            world.StepWarmZones(Dt);

        Assert.Equal(30.0, world.SimTime, 2);
        Assert.Equal(0.0, z1.ExactTime, 6);

        int warmedEvents = 0;
        world.WarmZones.ZoneWarmed += (idx, _) => { if (idx == 1) warmedEvents++; };

        // Touch cold zone 1 mid-minute: must settle z1 to SimTime and sync bay/ledger parity.
        world.WarmZones.Touch(1);

        Assert.Equal(1, warmedEvents);
        Assert.True(world.WarmZones.IsWarm(1));
        Assert.Equal(world.SimTime, z1.ExactTime, 3);

        // Step remaining 30s and run minute boundary Step (which enforces VerifyConservation + VerifyBayLedgerParity).
        for (int i = 0; i < 900; i++)
            world.StepWarmZones(Dt);

        StepMinute(world, 1L);
        Assert.True(world.Ledger.VerifyConservation());
    }

    [Fact]
    public void PureOffscreen_AdvanceClockTo_PreventsClockSplitOnLaterWarmUp()
    {
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false);
        Assert.Empty(world.WarmZones.WarmZoneIndices);
        Assert.Null(world.ActiveZoneIndex);

        StepMinute(world, 1L);
        StepMinute(world, 2L);
        Assert.Equal(120.0, world.SimTime, 6);

        // Warming a zone after pure-offscreen ticks must keep SimTime == 120.0 and settle the zone cleanly.
        Zone z0 = world.WarmZones.Touch(0);
        Assert.Equal(120.0, world.SimTime, 6);
        Assert.Equal(120.0, z0.ExactTime, 6);
    }

    [Fact]
    public void MidTick_PlayerJumpIntoColdZone_ReentrancySafe_NoDoubleStep_NoMinionSpawned()
    {
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false);
        var (fromIdx, toIdx) = FindAdjacentZonePair(world.Galaxy, requireTargetIndexHigher: true);
        world.WarmZones.Pin(fromIdx, "seat:player");

        Zone fromZone = world.Galaxy.Zones[fromIdx].Contents;
        GalaxyZone toGz = world.Galaxy.Zones[toIdx];
        Zone toZone = toGz.Contents;

        Assert.False(world.WarmZones.IsWarm(toIdx));

        Ship playerShip = SpawnTestShip(world, fromZone, piloted: false, isPlayerShip: true);
        int transferEvents = 0;
        world.Galaxy.ShipTransferred += (s, f, t) =>
        {
            if (ReferenceEquals(s, playerShip) && ReferenceEquals(f, fromZone) && ReferenceEquals(t, toZone))
                transferEvents++;
        };

        HaulRun.Jump(playerShip, toGz);
        Assert.True(playerShip.WormholeAnimationInProgress);

        // Step until the wormhole dive completes mid-tick inside StepWarmZonesOnly.
        int steps = 0;
        while (ReferenceEquals(playerShip.Zone, fromZone) && steps < 300)
        {
            world.StepWarmZones(Dt);
            steps++;
        }

        Assert.Same(toZone, playerShip.Zone);
        Assert.Equal(1, transferEvents);
        Assert.True(world.WarmZones.IsWarm(toIdx));
        // Destination zone was settled to SimTime on the transfer tick and NOT double-stepped to SimTime + Dt.
        Assert.Equal(world.SimTime, toZone.ExactTime, 6);
        // Player ship must NOT get a Minion agent, and must play ExitWormhole because destination is warm.
        Assert.False(toZone.HasMinionAgent(playerShip));
        Assert.True(playerShip.WormholeAnimationInProgress);

        // Next tick steps both zones cleanly and preserves parity.
        world.StepWarmZones(Dt);
        Assert.Equal(world.SimTime, toZone.ExactTime, 5);
        StepMinute(world, 1L);
    }

    [Fact]
    public void SideDriverShip_JumpIntoColdZone_WarmsDestination_WithoutSpawningMinion()
    {
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false);
        var (fromIdx, toIdx) = FindAdjacentZonePair(world.Galaxy, requireTargetIndexHigher: true);
        world.WarmZones.Pin(fromIdx, "seat:tactical");

        Zone fromZone = world.Galaxy.Zones[fromIdx].Contents;
        GalaxyZone toGz = world.Galaxy.Zones[toIdx];
        Zone toZone = toGz.Contents;

        Ship minionShip = SpawnTestShip(world, fromZone, piloted: true, isPlayerShip: false);
        var driver = new StubSideDriver(sideKey: "side-0");
        fromZone.ReplaceAgentWithDriver(minionShip, driver);
        Assert.True(fromZone.HasSideDriver(minionShip));
        Assert.False(fromZone.HasMinionAgent(minionShip));

        HaulRun.Jump(minionShip, toGz);

        int steps = 0;
        while (ReferenceEquals(minionShip.Zone, fromZone) && steps < 300)
        {
            world.StepWarmZones(Dt);
            steps++;
        }

        Assert.Same(toZone, minionShip.Zone);
        Assert.True(world.WarmZones.IsWarm(toIdx));
        Assert.False(toZone.HasMinionAgent(minionShip));
        Assert.True(minionShip.WormholeAnimationInProgress);
        Assert.Equal(1, driver.RemovedCount);
    }

    [Fact]
    public void AutonomousNpcHauler_WarmToColdTransfer_DoesNotCascadeWarm_AndPreservesParity()
    {
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false, keepAutonomousHaulers: true);
        var (fromIdx, toIdx) = FindAdjacentZonePair(world.Galaxy, requireTargetIndexHigher: true);
        world.WarmZones.Pin(fromIdx, "seat:observer");

        Zone fromZone = world.Galaxy.Zones[fromIdx].Contents;
        GalaxyZone toGz = world.Galaxy.Zones[toIdx];
        Zone toZone = toGz.Contents;

        Ship npcHauler = SpawnTestShip(world, fromZone, piloted: true, isPlayerShip: false);
        Assert.True(fromZone.HasMinionAgent(npcHauler));
        Assert.False(fromZone.HasSideDriver(npcHauler));
        Assert.False(npcHauler.IsPlayerShip);

        HaulRun.Jump(npcHauler, toGz);

        int steps = 0;
        while (ReferenceEquals(npcHauler.Zone, fromZone) && steps < 300)
        {
            world.StepWarmZones(Dt);
            steps++;
        }

        Assert.Same(toZone, npcHauler.Zone);
        // Must NOT cascade-warm or mid-minute-settle cold destination.
        Assert.False(world.WarmZones.IsWarm(toIdx));
        Assert.Equal(0.0, toZone.ExactTime, 6);
        // Autonomous NPC hauler is admitted piloted:true and does NOT play on-screen ExitWormhole in a cold zone.
        Assert.True(toZone.HasMinionAgent(npcHauler));
        Assert.False(npcHauler.WormholeAnimationInProgress);

        // Minute boundary Step must succeed with VerifyConservation + VerifyBayLedgerParity.
        StepMinute(world, 1L);
        Assert.Equal(60.0, toZone.ExactTime, 6);
    }

    [Fact]
    public void SoftLruCap_HardPins_UnpinTtlRefresh_And_CanCoolCombatWormholeGuards()
    {
        var policy = new WarmZonePolicy(warmTtlSec: 10.0, maxWarmZones: 2, deferCooldownDuringActiveCombatOrJump: true);
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false, warmZonePolicy: policy);

        // Hard-pin 3 zones: soft LRU cap of 2 must NEVER refuse warming or evict hard-pinned zones.
        world.WarmZones.Pin(0, "p0");
        world.WarmZones.Pin(1, "p1");
        world.WarmZones.Pin(2, "p2");
        Assert.Equal(new[] { 0, 1, 2 }, world.WarmZones.WarmZoneIndices.ToArray());
        Assert.Equal(0, world.WarmZones.SweepCooldowns());
        Assert.Equal(3, world.WarmZones.WarmZoneIndices.Count);

        // Advance time past TTL (15s), then unpin zone 1: Unpin refreshes _lastTouched[1] = SimTime,
        // and we add a PendingShot to zone 1 so CanCool defers soft-cap eviction too.
        world.WarmZones.AdvanceClockTo(15.0);
        Zone z1 = world.Galaxy.Zones[1].Contents;
        z1.PendingShots.Add(default(PendingShot));
        Assert.False(world.WarmZones.CanCool(z1));

        Assert.True(world.WarmZones.Unpin(1, "p1"));
        Assert.Equal(0, world.WarmZones.SweepCooldowns());
        Assert.True(world.WarmZones.IsWarm(1));

        // Clear PendingShot -> CanCool becomes true -> soft LRU cap evicts unpinned zone 1 down to 2.
        z1.PendingShots.Clear();
        Assert.True(world.WarmZones.CanCool(z1));
        Assert.Equal(1, world.WarmZones.SweepCooldowns());
        Assert.False(world.WarmZones.IsWarm(1));
        Assert.Equal(new[] { 0, 2 }, world.WarmZones.WarmZoneIndices.ToArray());

        // Wormhole animation guard: warm zone 1, start wormhole animation on a ship in zone 1 -> CanCool is false.
        world.WarmZones.Touch(1);
        Ship divingShip = SpawnTestShip(world, z1, piloted: false, isPlayerShip: false);
        divingShip.EnterWormhole(new CultMath.float2(100f, 0f));
        Assert.True(divingShip.WormholeAnimationInProgress);
        Assert.False(world.WarmZones.CanCool(z1));
        Assert.Equal(0, world.WarmZones.SweepCooldowns());
        Assert.True(world.WarmZones.IsWarm(1));

        // End wormhole animation -> CanCool becomes true -> zone 1 cools.
        divingShip.EndWormholeAnimation();
        Assert.True(world.WarmZones.CanCool(z1));
        Assert.Equal(1, world.WarmZones.SweepCooldowns());
        Assert.False(world.WarmZones.IsWarm(1));
    }

    [Fact]
    public void ActiveZoneIndex_RemainsStable_WhenLowerIndexZoneWarms()
    {
        using var world = CreateWorld(activeZoneIndex: 2);
        Assert.Equal(2, world.ActiveZoneIndex);

        world.WarmZones.Touch(0);
        Assert.Equal(new[] { 0, 2 }, world.WarmZones.WarmZoneIndices.ToArray());
        // ActiveZoneIndex derives from LegacyActiveZonePinId and stays pinned to 2 even though 0 < 2.
        Assert.Equal(2, world.ActiveZoneIndex);
    }

    [Fact]
    public void WarmZoneManager_DoubleAttachThrows_AndDisposeDetachesCleanly()
    {
        using var world = CreateWorld(activeZoneIndex: 0);
        Galaxy galaxy = world.Galaxy;

        Assert.True(galaxy.HasWarmZoneHooks);
        Assert.Throws<InvalidOperationException>(() => new WarmZoneManager(galaxy));

        world.WarmZones.Dispose();
        Assert.False(galaxy.HasWarmZoneHooks);

        using var replacement = new WarmZoneManager(galaxy);
        Assert.True(galaxy.HasWarmZoneHooks);
    }

    [Fact]
    public void IndustrialOutput_CreditsSameWindowProduceAndConsume_EvenWhenNetDeltaZeroOrCargoUnchanged()
    {
        using var world = CreateWorld(activeZoneIndex: 0);
        ActorKey side0 = world.GetSideActor(0);

        // Find a station owned by side 0 in warm zone 0 (or warm the zone containing a side-0 station).
        PlaceKey targetPlace = world.GetAllPlaces().First(p => world.GetStationOwner(p) == side0);
        int targetZoneIdx = world.GetCellZoneIndex(world.AllCells.First(c => world.GetPlacesInCell(c).Contains(targetPlace)));
        world.WarmZones.Touch(targetZoneIdx);
        world.SyncWarmZoneStock(targetZoneIdx);

        OrbitalEntity station = world.GetStationEntity(targetPlace);
        SimpleCommodityData commodity = world.Cache.GetAll<SimpleCommodityData>()
            .OrderBy(c => world.Cache.RefOf(c).Key.Value, StringComparer.Ordinal)
            .First(c => StationWants.OutputBays(station, world.Cache.RefOf(c).Key).Any());
        CultRecordKey commodityKey = world.Cache.RefOf(commodity).Key;

        double beforeOutput = world.GetSideMetrics(0)["industrial_output"];

        // Produce 5 units via EntityHold.TryPut and immediately consume 5 units via TryTake so net bay delta == 0L.
        var hold = new EntityHold(station);
        Assert.True(hold.TryPut(commodityKey, 5));
        Assert.True(hold.TryTake(new[] { (commodityKey, 5) }));

        world.SyncWarmZoneStock(targetZoneIdx);
        double afterZeroNetOutput = world.GetSideMetrics(0)["industrial_output"];
        Assert.Equal(beforeOutput + 5.0, afterZeroNetOutput);

        // Verify SyncWarmZoneStock does NOT early-return on changedPlaces.Count == 0 before draining ProducedCommodityUnits.
        station.RecordProducedCommodityUnits(3);
        world.SyncWarmZoneStock(targetZoneIdx);
        double afterNoCargoRevOutput = world.GetSideMetrics(0)["industrial_output"];
        Assert.Equal(beforeOutput + 8.0, afterNoCargoRevOutput);
    }

    [Fact]
    public void TryPut_FailedMultiChunkWrite_RollsBackExactOutputBaysWithoutTouchingNonOutputBay()
    {
        using var world = CreateWorld(activeZoneIndex: 0);
        ActorKey side0 = world.GetSideActor(0);
        OrbitalEntity station = world.GetAllPlaces()
            .Where(p => world.GetStationOwner(p) == side0)
            .Select(p => world.GetStationEntity(p))
            .First(s =>
            {
                var c = world.Cache.GetAll<SimpleCommodityData>()
                    .OrderBy(x => world.Cache.RefOf(x).Key.Value, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (c == null) return false;
                var key = world.Cache.RefOf(c).Key;
                var outs = StationWants.OutputBays(s, key).ToHashSet();
                if (outs.Count == 0) return false;
                var firstOutIdx = s.CargoBays.ToList().FindIndex(b => outs.Contains(b));
                return firstOutIdx > 0 && s.CargoBays.Take(firstOutIdx).Any(b => !outs.Contains(b));
            });

        SimpleCommodityData commodity = world.Cache.GetAll<SimpleCommodityData>()
            .OrderBy(c => world.Cache.RefOf(c).Key.Value, StringComparer.Ordinal)
            .First(c => StationWants.OutputBays(station, world.Cache.RefOf(c).Key).Any());
        CultRecordKey commodityKey = world.Cache.RefOf(commodity).Key;
        int maxStack = Math.Max(1, commodity.MaxStack);

        var outputBays = StationWants.OutputBays(station, commodityKey).ToArray();
        var outputSet = outputBays.ToHashSet();
        int firstOutputIndex = station.CargoBays.ToList().FindIndex(b => outputSet.Contains(b));
        EquippedCargoBay nonOutputBay = station.CargoBays.Take(firstOutputIndex).First(b => !outputSet.Contains(b));

        // Ensure a full stack of the same commodity sits in a non-output bay (clear it first if occupied).
        var fillerKey = world.Cache.GetAll<SimpleCommodityData>()
            .Select(c => world.Cache.RefOf(c).Key)
            .First(k => !k.Equals(commodityKey));
        var fillerData = world.Cache.Get<SimpleCommodityData>(fillerKey);
        int fillerMax = Math.Max(1, fillerData.MaxStack);

        // Fill every output bay with filler stacks, leaving exactly one full stack slot of commodityKey room.
        foreach (var bay in outputBays)
        {
            foreach (var held in bay.Cargo.Keys.ToArray()) bay.Remove(held);
            while (bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(fillerKey), Quantity = fillerMax })) { }
        }
        // Make room for exactly 1 stack of commodityKey in the first output bay.
        var lastFiller = outputBays[0].Cargo.Keys.First();
        outputBays[0].Remove(lastFiller);

        // Clear non-output bay and place a full stack of commodityKey in it.
        foreach (var held in nonOutputBay.Cargo.Keys.ToArray()) nonOutputBay.Remove(held);
        Assert.True(nonOutputBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(commodityKey), Quantity = maxStack }));

        int nonOutputBefore = nonOutputBay.Count(commodityKey);
        int outputBefore = outputBays.Sum(b => b.Count(commodityKey));
        var hold = new EntityHold(station);

        // Request 2 full stacks when only 1 stack fits in output bays.
        Assert.False(hold.TryPut(commodityKey, maxStack + 1));

        // Non-output bay must not lose units, and output bays must not retain the partial first chunk.
        Assert.Equal(nonOutputBefore, nonOutputBay.Count(commodityKey));
        Assert.Equal(outputBefore, outputBays.Sum(b => b.Count(commodityKey)));
    }

    [Fact]
    public void WarmOnly_Vs_CoolAndRewarm_ProductionAndIndustrialOutputConverge()
    {
        // Pick a zone that has at least one side-owned station with facilities.
        int testZoneIdx;
        using (var probe = CreateWorld(seed: 1))
        {
            ActorKey side0 = probe.GetSideActor(0);
            PlaceKey place = probe.GetAllPlaces().First(p =>
                probe.GetStationOwner(p) == side0 &&
                probe.GetStationEntity(p).Equipment.Any(e => e.Behaviors.OfType<Facility>().Any()));
            testZoneIdx = probe.GetCellZoneIndex(probe.AllCells.First(c => probe.GetPlacesInCell(c).Contains(place)));
        }

        // World A: keeps testZoneIdx warm for 2 minutes (120s at 30 Hz).
        double warmOnlyOutput;
        using (var worldA = CreateWorld(seed: 1, activeZoneIndex: testZoneIdx))
        {
            for (int m = 1; m <= 2; m++)
            {
                for (int s = 0; s < 1800; s++)
                    worldA.StepWarmZones(Dt);
                StepMinute(worldA, m);
            }
            Assert.True(worldA.Ledger.VerifyConservation());
            warmOnlyOutput = worldA.GetSideMetrics(0)["industrial_output"];
        }

        // World B: runs minute 1 completely cold (off-screen RegionClock), then warms testZoneIdx for minute 2.
        double coolThenWarmOutput;
        using (var worldB = CreateWorld(seed: 1, activeZoneIndex: null, trackEntranceAsActiveZone: false))
        {
            StepMinute(worldB, 1L);
            worldB.WarmZones.Pin(testZoneIdx, "seat:rewarm");
            for (int s = 0; s < 1800; s++)
                worldB.StepWarmZones(Dt);
            StepMinute(worldB, 2L);
            Assert.True(worldB.Ledger.VerifyConservation());
            coolThenWarmOutput = worldB.GetSideMetrics(0)["industrial_output"];
        }

        Assert.True(warmOnlyOutput > 0, $"Expected positive warm-only industrial_output, got {warmOnlyOutput}.");
        Assert.True(coolThenWarmOutput > 0, $"Expected positive cool-then-warm industrial_output, got {coolThenWarmOutput}.");
        double ratio = coolThenWarmOutput / warmOnlyOutput;
        Assert.InRange(ratio, 0.5, 1.5);
    }

    [Fact]
    public void HaulerUnload_BayDeposit_IncreasesLedgerStock_WithoutInflatingIndustrialOutput()
    {
        using var world = CreateWorld(activeZoneIndex: 0);
        ActorKey side0 = world.GetSideActor(0);

        PlaceKey targetPlace = world.GetAllPlaces().First(p => world.GetStationOwner(p) == side0);
        int targetZoneIdx = world.GetCellZoneIndex(world.AllCells.First(c => world.GetPlacesInCell(c).Contains(targetPlace)));
        world.WarmZones.Touch(targetZoneIdx);
        world.SyncWarmZoneStock(targetZoneIdx);

        OrbitalEntity station = world.GetStationEntity(targetPlace);
        SimpleCommodityData commodity = world.Cache.GetAll<SimpleCommodityData>()
            .OrderBy(c => world.Cache.RefOf(c).Key.Value, StringComparer.Ordinal)
            .First(c => StationWants.OutputBays(station, world.Cache.RefOf(c).Key).Any());
        CultRecordKey commodityKey = world.Cache.RefOf(commodity).Key;
        CommodityKey njKey = world.ToNjordrCommodity(commodityKey);

        long stockBefore = world.Ledger.GetStock(targetPlace, njKey);
        double outputBefore = world.GetSideMetrics(0)["industrial_output"];

        // Direct non-production bay deposit (hauler unload): increases station bay stock without ProducedCommodityUnits.
        const int depositQty = 5;
        var unloadedStack = new SimpleCommodity { Data = new CultRecordRef<ItemData>(commodityKey), Quantity = depositQty };
        Assert.True(StationWants.OutputBays(station, commodityKey).Any(bay => bay.TryStore(unloadedStack)));

        world.SyncWarmZoneStock(targetZoneIdx);

        Assert.Equal(stockBefore + depositQty, world.Ledger.GetStock(targetPlace, njKey));
        Assert.Equal(world.CountTotalBayStock(targetPlace, njKey), world.Ledger.GetStock(targetPlace, njKey));
        Assert.Equal(outputBefore, world.GetSideMetrics(0)["industrial_output"]);
        Assert.True(world.Ledger.VerifyConservation());
    }

    [Fact]
    public void Pin_InvalidZoneIndex_PreservesPreviousPinAtomically()
    {
        var policy = new WarmZonePolicy(warmTtlSec: 0.0, maxWarmZones: 0, deferCooldownDuringActiveCombatOrJump: false);
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false, warmZonePolicy: policy);

        world.WarmZones.Pin(0, "seat:player");
        Assert.True(world.WarmZones.IsPinned(0));
        Assert.Equal(0, world.WarmZones.GetPinnedZoneFor("seat:player"));

        // Re-pinning to an out-of-range zone index must throw WITHOUT dropping the existing hard pin on zone 0.
        Assert.Throws<ArgumentOutOfRangeException>(() => world.WarmZones.Pin(-1, "seat:player"));
        Assert.Throws<ArgumentOutOfRangeException>(() => world.WarmZones.Pin(world.Galaxy.Zones.Length, "seat:player"));

        Assert.True(world.WarmZones.IsPinned(0));
        Assert.Equal(0, world.WarmZones.GetPinnedZoneFor("seat:player"));
        // Zone 0 must remain protected from cooldown sweep despite warmTtlSec=0, maxWarmZones=0.
        Assert.Equal(0, world.WarmZones.SweepCooldowns());
        Assert.True(world.WarmZones.IsWarm(0));
    }

    [Fact]
    public void EnsureWarm_RejectsNonFiniteTargetSimTime_AndPreservesSortOrderOnReentrantListener()
    {
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false);

        // Non-finite targetSimTime must throw without mutating SimTime or warming the zone.
        Assert.Throws<ArgumentOutOfRangeException>(() => world.WarmZones.EnsureWarm(0, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => world.WarmZones.EnsureWarm(0, double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => world.WarmZones.EnsureWarm(0, double.NegativeInfinity));
        Assert.Equal(0.0, world.SimTime, 6);
        Assert.False(world.WarmZones.IsWarm(0));

        // Re-entrant BeforeZoneWarmed listener warming a lower-index zone (0) while zone 2 is warming
        // must not corrupt ascending _warmIndices sort order or BinarySearch lookups.
        bool listenerRan = false;
        world.WarmZones.BeforeZoneWarmed += (idx, _) =>
        {
            if (idx == 2 && !listenerRan)
            {
                listenerRan = true;
                world.WarmZones.EnsureWarm(0);
            }
        };

        world.WarmZones.EnsureWarm(2);
        Assert.True(listenerRan);
        Assert.Equal(new[] { 0, 2 }, world.WarmZones.WarmZoneIndices.ToArray());
        Assert.True(world.WarmZones.IsWarm(0));
        Assert.True(world.WarmZones.IsWarm(2));

        // Warming an intermediate zone (1) afterwards must also land in sorted order.
        world.WarmZones.EnsureWarm(1);
        Assert.Equal(new[] { 0, 1, 2 }, world.WarmZones.WarmZoneIndices.ToArray());
        Assert.True(world.WarmZones.IsWarm(1));
    }

    [Fact]
    public void CoolZone_ReentrantBeforeZoneCooledListener_KeepsIndicesSortedAndHonorsPins()
    {
        var policy = new WarmZonePolicy(warmTtlSec: 10.0, maxWarmZones: 8, deferCooldownDuringActiveCombatOrJump: true);
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false, warmZonePolicy: policy);

        world.WarmZones.EnsureWarm(2, 0.0);
        world.WarmZones.AdvanceClockTo(11.0);

        // Warming lower-index zone 0 during BeforeZoneCooled(2) shifts zone 2's index; zone 2 must still be the one removed.
        bool warmedLower = false;
        world.WarmZones.BeforeZoneCooled += (idx, _) =>
        {
            if (idx == 2 && !warmedLower)
            {
                warmedLower = true;
                world.WarmZones.EnsureWarm(0);
            }
        };

        Assert.Equal(1, world.WarmZones.SweepCooldowns());
        Assert.True(warmedLower);
        Assert.Equal(new[] { 0 }, world.WarmZones.WarmZoneIndices.ToArray());
        Assert.True(world.WarmZones.IsWarm(0));
        Assert.False(world.WarmZones.IsWarm(2));

        // Pinning zone 0 during BeforeZoneCooled(0) must abort its cooldown cleanly and report 0 cooled.
        world.WarmZones.AdvanceClockTo(25.0);
        bool pinnedDuringCool = false;
        world.WarmZones.BeforeZoneCooled += (idx, _) =>
        {
            if (idx == 0 && !pinnedDuringCool)
            {
                pinnedDuringCool = true;
                world.WarmZones.Pin(0, "reentrant-pin");
            }
        };

        Assert.Equal(0, world.WarmZones.SweepCooldowns());
        Assert.True(pinnedDuringCool);
        Assert.True(world.WarmZones.IsWarm(0));
        Assert.True(world.WarmZones.IsPinned(0));
    }

    [Fact]
    public void SweepCooldowns_ReentrantTouchDuringTtl_SkipsTouchedZone_AndLruContinuesPastAbortedVictim()
    {
        var policy = new WarmZonePolicy(warmTtlSec: 10.0, maxWarmZones: 8, deferCooldownDuringActiveCombatOrJump: true);
        using var world = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false, warmZonePolicy: policy);

        world.WarmZones.EnsureWarm(0, 0.0);
        world.WarmZones.EnsureWarm(1, 0.0);
        world.WarmZones.AdvanceClockTo(11.0);

        // Touching zone 1 while zone 0 cools must refresh zone 1 past TTL so Pass 1 does not evict it.
        bool touchedNext = false;
        world.WarmZones.ZoneCooled += (idx, _) =>
        {
            if (idx == 0 && !touchedNext)
            {
                touchedNext = true;
                world.WarmZones.Touch(1);
            }
        };

        Assert.Equal(1, world.WarmZones.SweepCooldowns());
        Assert.True(touchedNext);
        Assert.False(world.WarmZones.IsWarm(0));
        Assert.True(world.WarmZones.IsWarm(1));

        // Under MaxWarmZones cap, pinning the oldest victim inside BeforeZoneCooled must not stop eviction of the next victim.
        var capPolicy = new WarmZonePolicy(warmTtlSec: 1000.0, maxWarmZones: 2, deferCooldownDuringActiveCombatOrJump: true);
        using var capWorld = CreateWorld(activeZoneIndex: null, trackEntranceAsActiveZone: false, warmZonePolicy: capPolicy);
        capWorld.WarmZones.EnsureWarm(0, 0.0);
        capWorld.WarmZones.EnsureWarm(1, 1.0);
        capWorld.WarmZones.EnsureWarm(2, 2.0);

        bool pinnedOldest = false;
        capWorld.WarmZones.BeforeZoneCooled += (idx, _) =>
        {
            if (idx == 0 && !pinnedOldest)
            {
                pinnedOldest = true;
                capWorld.WarmZones.Pin(0, "save-oldest");
            }
        };

        Assert.Equal(1, capWorld.WarmZones.SweepCooldowns());
        Assert.True(pinnedOldest);
        Assert.True(capWorld.WarmZones.IsWarm(0));
        Assert.True(capWorld.WarmZones.IsPinned(0));
        Assert.False(capWorld.WarmZones.IsWarm(1));
        Assert.True(capWorld.WarmZones.IsWarm(2));
    }
}
