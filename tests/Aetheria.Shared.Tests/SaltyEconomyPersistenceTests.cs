using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

// Focused regression suite pinning Salty Wave 1 (Economy, Inventory & Persistence) P0 & P1 fixes:
// - P0 #1 + Kestrel #3 (Entity.cs): self-transfer / duplicate store / out-of-bounds store / duplicate TryUnequip / cubic radiation clamp
// - P0 #2 (EntitySerializer.cs, SavedGame.cs): bay-index preservation across failed equips, orphan spill/log, DockingBayAssignments bounds, Conductivity/grid bounds & RequireDesigns gate
// - P0 #4 (Zone.cs): station/carrier death drops DockingBays.Cargo and ejects surviving docked ships cleanly
// - P1 #5 (StationServices.cs): zero-price BuyableQuantity, negative/zero quantity TryBuy/BuyPrice, SellPrice int overflow clamp
// - P1 #6 (StationWants.cs): pure transit-depot Allocation cap, floor-at-1 preventing 0-allocation deadlock on small stations/shipyards
// - P1 #7 (Behaviors/Facility.cs): SetRunList clears stale _failedAt/Stall, mixed-list single-dt sharing, on-screen Extract cap enforcement
// - P1 #8 (WorkshopCommands.cs): full ItemRole.Count consumption, effective-quality improvement check, FindWorkshop operational gate, equipped bay targets
// - P1 #9 (Production.cs, RegionClock.cs): no free lotless simple-commodity quality escalation, RegionClock operational gate & off-screen thermal wear
public sealed class SaltyEconomyPersistenceTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-salty-econ-");
    private readonly List<CultCache> _caches = new List<CultCache>();

    public void Dispose()
    {
        foreach (var c in _caches) c.Dispose();
        _temp.Dispose();
    }

    private CultCache OpenCache(string name)
    {
        var cache = AetheriaStores.Open(
            Path.Combine(_temp.Path, name + ".cc"),
            Path.Combine(_temp.Path, name + ".run.cc"),
            catalogWritable: true);
        _caches.Add(cache);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        return cache;
    }

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private static float SumGrid(float[,] grid)
    {
        var sum = 0f;
        for (var x = 0; x < grid.GetLength(0); x++)
            for (var y = 0; y < grid.GetLength(1); y++)
                sum += grid[x, y];
        return sum;
    }

    private static EquippableItem Mint(CultCache cache, ItemManager items, EquippableItemData design, float quality = 0.5f, params RoleFill[] roles)
    {
        var r = cache.RefOf<ItemData>(design);
        var lot = items.Lots.Add(new Lot
        {
            Design = r,
            Origin = new Attributed(),
            Quality = quality,
            Roles = roles.ToList()
        });
        return new EquippableItem { Data = r, Durability = design.Durability, Lot = lot };
    }

    private static CompoundCommodity MintCompound(CultCache cache, ItemManager items, CompoundCommodityData design, float quality, int quantity = 1)
    {
        var r = cache.RefOf<ItemData>(design);
        var lot = items.Lots.Add(new Lot
        {
            Design = r,
            Origin = new Attributed(),
            Quality = quality,
            Roles = new List<RoleFill>()
        });
        return new CompoundCommodity { Data = r, Lot = lot, Quantity = quantity };
    }

    private static ConsumableItem MintConsumable(CultCache cache, ItemManager items, ConsumableItemData design, float quality = 0.5f)
    {
        var r = cache.RefOf<ItemData>(design);
        var lot = items.Lots.Add(new Lot
        {
            Design = r,
            Origin = new Attributed(),
            Quality = quality,
            Roles = new List<RoleFill>()
        });
        return new ConsumableItem { Data = r, Lot = lot };
    }

    // =========================================================================
    // P0 #1 + Kestrel #3: Entity.cs
    // =========================================================================

    [Fact]
    public void P0_1_SelfTransferAndDuplicateStoreDoNotLoseItemsOrCorruptCounts()
    {
        var cache = OpenCache("p0-1-self-transfer");
        var hull = new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 20, Mass = 1000, SpecificHeat = 1f, Conductivity = 1f };
        var bayData = new CargoBayData { Name = "Crate", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10, Mass = 50 };
        var gearData = new GearData { Name = "Laser", Hardpoint = HardpointType.Tool, Shape = Solid(2, 1), Durability = 10, Mass = 120, SpecificHeat = 2f };
        var pillData = new ConsumableItemData { Name = "Med", Shape = Solid(1, 1), Mass = 15, SpecificHeat = 1.5f };
        var oreData = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), Mass = 3, MaxStack = 50, SpecificHeat = 1f };
        cache.Upsert(hull);
        cache.Upsert(bayData);
        cache.Upsert(gearData);
        cache.Upsert(pillData);
        cache.Upsert(oreData);
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test" }, null);
        var ship = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, bayData), new int2(1, 1)));
        var bay = ship.CargoBays.Single();

        var gear = Mint(cache, items, gearData);
        var pill = MintConsumable(cache, items, pillData);
        var ore = new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 12 };

        Assert.True(bay.TryStore(gear, new int2(0, 0)));
        Assert.True(bay.TryStore(pill, new int2(2, 0)));
        Assert.True(bay.TryStore(ore, new int2(3, 0)));

        var bayMassBefore = bay.Mass;
        var bayThermalBefore = bay.ThermalMass;
        Assert.True(bayMassBefore > bayData.Mass);
        Assert.True(bayThermalBefore > bayData.Mass * bayData.SpecificHeat);

        // Self-transfer must return false and leave items, occupancy, counts, and bay mass/thermal mass intact.
        Assert.False(bay.TryTransferItem(bay, gear, 1));
        Assert.False(bay.TryTransferItem(bay, pill, 1));
        Assert.False(bay.TryTransferItem(bay, ore, 5));
        Assert.False(bay.TryTransferItem(null, gear, 1));

        Assert.True(bay.Cargo.ContainsKey(gear));
        Assert.True(bay.Cargo.ContainsKey(pill));
        Assert.True(bay.Cargo.ContainsKey(ore));
        Assert.Same(gear, bay.Occupancy[0, 0]);
        Assert.Same(gear, bay.Occupancy[1, 0]);
        Assert.Same(pill, bay.Occupancy[2, 0]);
        Assert.Same(ore, bay.Occupancy[3, 0]);
        Assert.Equal(1, bay.Count(gear.Data.Key));
        Assert.Equal(1, bay.Count(pill.Data.Key));
        Assert.Equal(12, bay.Count(ore.Data.Key));
        Assert.Equal(bayMassBefore, bay.Mass, 4);
        Assert.Equal(bayThermalBefore, bay.ThermalMass, 4);

        // Duplicate store of an already-held unit or stack must return false without double-counting.
        Assert.False(bay.TryStore(gear, new int2(0, 2)));
        Assert.False(bay.TryStore(pill, new int2(2, 2)));
        Assert.False(bay.TryStore(ore, new int2(3, 2)));
        Assert.Equal(1, bay.Count(gear.Data.Key));
        Assert.Equal(1, bay.Count(pill.Data.Key));
        Assert.Equal(12, bay.Count(ore.Data.Key));
        Assert.Equal(bayMassBefore, bay.Mass, 4);
        Assert.Equal(bayThermalBefore, bay.ThermalMass, 4);

        // Out-of-bounds store coordinates must return false cleanly without IndexOutOfRangeException.
        var freshOre = new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 5 };
        Assert.False(bay.TryStore(freshOre, new int2(-1, -1)));
        Assert.False(bay.TryStore(freshOre, new int2(99, 99)));
        Assert.Equal(12, bay.Count(ore.Data.Key));
    }

    [Fact]
    public void P0_1_DuplicateTryUnequipDoesNotDoubleSubtractMassOrUnequipHull()
    {
        var cache = OpenCache("p0-1-unequip");
        var hull = new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 20, Mass = 1000, SpecificHeat = 1f, Conductivity = 1f };
        var gearData = new GearData { Name = "Thruster", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 10, Mass = 250, SpecificHeat = 2f };
        var bayData = new CargoBayData { Name = "Crate", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), Durability = 10, Mass = 80 };
        var dockData = new DockingBayData { Name = "Berth", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(2, 2), Durability = 10, Mass = 120 };
        cache.Upsert(hull);
        cache.Upsert(gearData);
        cache.Upsert(bayData);
        cache.Upsert(dockData);
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test" }, null);
        var ship = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings());

        var baseMass = ship.Mass;
        var baseThermal = SumGrid(ship.ThermalMass);

        Assert.True(ship.TryEquip(Mint(cache, items, gearData), new int2(1, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, bayData), new int2(2, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, dockData), new int2(3, 1)));

        var equippedGear = ship.Equipment.Single(e => items.GetData(e.EquippableItem).Name == "Thruster");
        var equippedBay = ship.CargoBays.Single();
        var equippedDock = ship.DockingBays.Single();

        // Hull cannot be unequipped.
        Assert.Null(ship.TryUnequip(ship.EquippedHull));

        // First unequip succeeds; second unequip on the same reference returns null and leaves mass untouched.
        Assert.NotNull(ship.TryUnequip(equippedGear));
        var massAfterGear = ship.Mass;
        Assert.Null(ship.TryUnequip(equippedGear));
        Assert.Equal(massAfterGear, ship.Mass, 4);

        Assert.NotNull(ship.TryUnequip(equippedBay));
        var massAfterBay = ship.Mass;
        Assert.Null(ship.TryUnequip(equippedBay));
        Assert.Equal(massAfterBay, ship.Mass, 4);

        Assert.NotNull(ship.TryUnequip(equippedDock));
        Assert.Null(ship.TryUnequip(equippedDock));
        Assert.Equal(baseMass, ship.Mass, 4);
        Assert.Equal(baseThermal, SumGrid(ship.ThermalMass), 4);
    }

    [Fact]
    public void P0_1_Kestrel3_ExtremeCubicRadiativeCoolingStaysFiniteAndNonNegative()
    {
        var cache = OpenCache("p0-1-kestrel3-radiation");
        var hull = new HullData
        {
            Name = "Furnace", HullType = HullType.Ship, Shape = Solid(3, 3),
            Durability = 100, Mass = 100, SpecificHeat = 1f, Conductivity = 1f
        };
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s =>
        {
            s.HeatRadiationExponent = 3f;
            s.HeatRadiationMultiplier = 1f;
            s.HeatConductionMultiplier = 1f;
        });
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test" }, null);
        var ship = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings());
        zone.Admit(ship, piloted: false);

        // Spike hull cells to 10,000 K where unclamped cubic Euler (-dt * 1e12 / m) explodes to -Inf/+Inf/NaN.
        for (var x = 0; x < ship.Temperature.GetLength(0); x++)
            for (var y = 0; y < ship.Temperature.GetLength(1); y++)
                ship.Temperature[x, y] = 10_000f;

        for (var tick = 0; tick < 10; tick++)
        {
            ship.Update(1f);
            for (var x = 0; x < ship.Temperature.GetLength(0); x++)
                for (var y = 0; y < ship.Temperature.GetLength(1); y++)
                {
                    var t = ship.Temperature[x, y];
                    Assert.False(float.IsNaN(t), $"Cell ({x},{y}) became NaN on tick {tick}.");
                    Assert.False(float.IsInfinity(t), $"Cell ({x},{y}) became Infinity on tick {tick}.");
                    Assert.True(t >= 0f, $"Cell ({x},{y}) went negative ({t}) on tick {tick}.");
                }
            Assert.False(float.IsNaN(ship.MaxTemp) || float.IsInfinity(ship.MaxTemp));
            Assert.True(ship.MinTemp >= 0f);
        }
    }

    // =========================================================================
    // P0 #2: EntitySerializer.cs & SavedGame.cs
    // =========================================================================

    [Fact]
    public void P0_2_RestorePreservesBaySlotsSpillsOrphansAndGuardsDockingAssignments()
    {
        var cache = OpenCache("p0-2-bays");
        var stationHull = new HullData { Name = "Depot", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000 };
        var shipHull = new HullData { Name = "Scout", HullType = HullType.Ship, Shape = Solid(2, 2), Durability = 20, Mass = 200 };
        var bayData = new CargoBayData { Name = "Crate", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), Durability = 10, Mass = 50 };
        var dockData = new DockingBayData { Name = "Berth", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(4, 4), Durability = 10, Mass = 80 };
        var oreData = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), Mass = 1, MaxStack = 100 };
        var fuelData = new SimpleCommodityData { Name = "Fuel", Shape = Solid(1, 1), Mass = 1, MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(shipHull);
        cache.Upsert(bayData);
        cache.Upsert(dockData);
        cache.Upsert(oreData);
        cache.Upsert(fuelData);
        cache.FlushAsync().Wait();

        var logs = new List<string>();
        var items = new ItemManager(2u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), msg => logs.Add(msg));
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test" }, null);

        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        Assert.True(station.TryEquip(Mint(cache, items, bayData), new int2(1, 1)));
        Assert.True(station.TryEquip(Mint(cache, items, bayData), new int2(3, 1)));
        Assert.True(station.TryEquip(Mint(cache, items, dockData), new int2(1, 3)));
        Assert.True(station.TryEquip(Mint(cache, items, dockData), new int2(3, 3)));

        var bay0Ore = new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 11 };
        var bay1Fuel = new SimpleCommodity { Data = cache.RefOf<ItemData>(fuelData), Quantity = 22 };
        Assert.True(station.CargoBays[0].TryStore(bay0Ore, new int2(0, 0)));
        Assert.True(station.CargoBays[1].TryStore(bay1Fuel, new int2(2, 2)));

        var ship0 = new Ship(items, zone, Mint(cache, items, shipHull), new EntitySettings());
        var ship1 = new Ship(items, zone, Mint(cache, items, shipHull), new EntitySettings());
        ship0.SetParent(station);
        ship1.SetParent(station);
        station.DockingBays[0].DockedShip = ship0;
        station.DockingBays[1].DockedShip = ship1;

        var pack = EntitySerializer.Pack(station);

        // Corrupt cargo bay 0 and docking bay 0 positions out of bounds so both fail TryEquip on restore,
        // while cargo bay 1 and docking bay 1 remain valid.
        Assert.Equal(2, pack.CargoBays.Length);
        Assert.Equal(2, pack.DockingBays.Length);

        pack.CargoBays[0] = (new int2(99, 99), pack.CargoBays[0].item);
        pack.DockingBays[0] = (new int2(99, 99), pack.DockingBays[0].item);
        // Append an out-of-range child index assignment to verify bounds guarding.
        pack.DockingBayAssignments = pack.DockingBayAssignments.Concat(new[] { 99 }).ToArray();

        logs.Clear();
        var restored = EntitySerializer.Unpack(items, zone, pack);

        // Surviving cargo bay 1 keeps its Fuel at (2,2), AND receives spilled Ore from failed bay 0 (not silently dropped).
        Assert.Single(restored.CargoBays);
        var survivingBay = restored.CargoBays[0];
        Assert.Equal(22, survivingBay.Count(cache.RefOf<ItemData>(fuelData).Key));
        Assert.Same(survivingBay.Cargo.Keys.Single(k => k.Data.Key.Equals(cache.RefOf<ItemData>(fuelData).Key)), survivingBay.Occupancy[2, 2]);
        Assert.Equal(11, survivingBay.Count(cache.RefOf<ItemData>(oreData).Key));

        // Surviving docking bay 1 keeps ship1 (its own docked ship) and is NOT stolen by ship0's fallback.
        Assert.Single(restored.DockingBays);
        Assert.NotNull(restored.DockingBays[0].DockedShip);
        Assert.Equal(ship1.Hull.Lot, restored.DockingBays[0].DockedShip.Hull.Lot);

        // Unassignable ship0 is NOT left stranded in restored.Children, does NOT mutate zone prematurely during Unpack,
        // keeps host Entity.Mass balanced, and is surfaced on UnassignedDockedShips until Zone.Admit releases it.
        Assert.Single(restored.Children);
        Assert.Same(restored.DockingBays[0].DockedShip, restored.Children[0]);
        Assert.DoesNotContain(zone.Entities.OfType<Ship>(), s => s.Hull.Lot == ship0.Hull.Lot);
        var pendingShip0 = Assert.Single(restored.UnassignedDockedShips);
        Assert.Equal(ship0.Hull.Lot, pendingShip0.Hull.Lot);
        Assert.Null(pendingShip0.Parent);
        var expectedMass = stationHull.Mass + bayData.Mass + dockData.Mass + shipHull.Mass;
        Assert.Equal(expectedMass, restored.Mass, 4);

        // Admitting restored into zone drains UnassignedDockedShips and ejects ship0 cleanly into Zone.Entities.
        zone.Admit(restored, piloted: false);
        Assert.Empty(restored.UnassignedDockedShips);
        var ejectedShip0 = zone.Entities.OfType<Ship>().SingleOrDefault(s => s.Hull.Lot == ship0.Hull.Lot);
        Assert.NotNull(ejectedShip0);
        Assert.Null(ejectedShip0.Parent);
        Assert.True(ejectedShip0.Active);

        // Diagnostics were logged for failed bays, spilled/orphaned cargo, and invalid docking assignment.
        Assert.Contains(logs, m => m.Contains("Spilled") || m.Contains("Dropped"));
        Assert.Contains(logs, m => m.Contains("out-of-range child index"));
    }

    [Fact]
    public void P0_2_RestoreHandlesNullOrMismatchedConductivityAndRequireDesignsRefusesHullResize()
    {
        var cache = OpenCache("p0-2-conductivity");
        var hullData = new HullData { Name = "Corvette", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 50, Mass = 1000, SpecificHeat = 1f, Conductivity = 1f };
        cache.Upsert(hullData);
        cache.FlushAsync().Wait();

        var logs = new List<string>();
        var items = new ItemManager(3u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), msg => logs.Add(msg));
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test" }, null);
        var ship = new Ship(items, zone, Mint(cache, items, hullData), new EntitySettings());

        // Case A: null Conductivity restores cleanly without crashing.
        var packNull = EntitySerializer.Pack(ship);
        packNull.Conductivity = null;
        var restoredNull = EntitySerializer.Unpack(items, zone, packNull);
        Assert.NotNull(restoredNull);

        // Case B: mismatched 2x2 Conductivity/Temperature/Armor against 5x5 hull restores cleanly and logs mismatch.
        var packMismatch = EntitySerializer.Pack(ship);
        packMismatch.Conductivity = new bool2[2, 2];
        packMismatch.Temperature = new float[2, 2];
        packMismatch.Armor = new float[2, 2];
        logs.Clear();
        var restoredMismatch = EntitySerializer.Unpack(items, zone, packMismatch);
        Assert.NotNull(restoredMismatch);
        Assert.Contains(logs, m => m.Contains("Saved core Conductivity dimensions") && m.Contains("do not match"));

        // Case C: RunSave.RequireDesigns refuses Continue naming the resized hull when saved Conductivity grid no longer matches hull.Shape.
        var savedPack = EntitySerializer.Pack(ship);
        var savedZone = new SavedZone
        {
            Name = "Z0",
            Contents = new ZonePack { Entities = new List<EntityPack> { savedPack } }
        };
        cache.Upsert(savedZone);
        var savedGame = new SavedGame
        {
            Zones = new[] { cache.RefOf(savedZone) },
            Factions = Array.Empty<CultRecordRef<Faction>>()
        };

        // Resize hull in catalog from 5x5 to 6x6 (equipment still fits, but grid dimensions no longer match).
        hullData.Shape = Solid(6, 6);
        cache.Upsert(hullData);

        var ex = Assert.Throws<InvalidOperationException>(() => RunSave.RequireDesigns(cache, savedGame));
        Assert.Contains("Corvette", ex.Message);
    }

    // =========================================================================
    // P0 #4: Zone.cs
    // =========================================================================

    [Fact]
    public void P0_4_CarrierDeathDropsDockingBayCargoAndEjectsSurvivingDockedShips()
    {
        var cache = OpenCache("p0-4-carrier-death");
        var stationHull = new HullData { Name = "Carrier", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000 };
        var shipHull = new HullData { Name = "Shuttle", HullType = HullType.Ship, Shape = Solid(2, 2), Durability = 50, Mass = 300 };
        var dockData = new DockingBayData { Name = "Hangar", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), MaxSize = new int2(4, 4), Durability = 20, Mass = 100 };
        var oreData = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), Mass = 1, MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(shipHull);
        cache.Upsert(dockData);
        cache.Upsert(oreData);
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s => { s.LootDropProbability = 0f; s.LootDropVelocity = 10f; s.FloatingItemLifetime = 30f; });
        var items = new ItemManager(4u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Battle" }, null);

        var carrier = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        Assert.True(carrier.TryEquip(Mint(cache, items, dockData), new int2(1, 1)));
        Assert.True(carrier.TryEquip(Mint(cache, items, dockData), new int2(3, 1)));
        zone.Admit(carrier, piloted: false);
        carrier.Position = float3(40f, 0f, -20f);

        // Place cargo inside docking bay 0.
        var dockOre = new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 17 };
        Assert.True(carrier.DockingBays[0].TryStore(dockOre));

        // Dock one player ship and one NPC ship inside the carrier.
        var playerShip = new Ship(items, zone, Mint(cache, items, shipHull), new EntitySettings()) { IsPlayerShip = true };
        var npcShip = new Ship(items, zone, Mint(cache, items, shipHull), new EntitySettings()) { IsPlayerShip = false };
        playerShip.SetParent(carrier);
        npcShip.SetParent(carrier);
        carrier.DockingBays[0].DockedShip = playerShip;
        carrier.DockingBays[1].DockedShip = npcShip;

        var undockedEvents = new List<(Ship ship, Entity from)>();
        playerShip.Undocked.Subscribe(from => undockedEvents.Add((playerShip, from)));
        npcShip.Undocked.Subscribe(from => undockedEvents.Add((npcShip, from)));

        // Kill the carrier through the production death stream.
        carrier.HeatstrokeDeath.OnNext(Unit.Default);

        // Docking bay cargo was dropped into Zone.FloatingItems rather than vaporized.
        Assert.Contains(zone.FloatingItems, f => ReferenceEquals(f.Item, dockOre));
        Assert.Empty(carrier.DockingBays[0].Cargo);

        // Both surviving ships were cleanly ejected back into Zone.Entities, active, parentless, with Undocked fired.
        Assert.DoesNotContain(carrier, zone.Entities);
        Assert.Contains(playerShip, zone.Entities);
        Assert.Contains(npcShip, zone.Entities);
        Assert.True(playerShip.Active);
        Assert.True(npcShip.Active);
        Assert.Null(playerShip.Parent);
        Assert.Null(npcShip.Parent);
        Assert.Empty(carrier.Children);
        Assert.Null(carrier.DockingBays[0].DockedShip);
        Assert.Null(carrier.DockingBays[1].DockedShip);
        Assert.Contains(undockedEvents, e => ReferenceEquals(e.ship, playerShip) && ReferenceEquals(e.from, carrier));
        Assert.Contains(undockedEvents, e => ReferenceEquals(e.ship, npcShip) && ReferenceEquals(e.from, carrier));
        // Player ship is unpiloted; NPC ship gets an agent.
        Assert.DoesNotContain(zone.Agents, a => ReferenceEquals(a.Ship, playerShip));
        Assert.Contains(zone.Agents, a => ReferenceEquals(a.Ship, npcShip));
    }

    // =========================================================================
    // P1 #5: StationServices.cs
    // =========================================================================

    [Fact]
    public void P1_5_StationServicesGuardsZeroPriceNegativeQuantityAndSellPriceOverflow()
    {
        var cache = OpenCache("p1-5-services");
        var zeroOre = new SimpleCommodityData { Name = "Dust", Shape = Solid(1, 1), Price = 0, MaxStack = 100 };
        var cheapGear = new GearData { Name = "Penny", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Price = 1, Durability = 10 };
        var priceyOre = new SimpleCommodityData { Name = "Antimatter", Shape = Solid(1, 1), Price = 1_000_000, MaxStack = 10_000 };
        var priceyPart = new CompoundCommodityData { Name = "Core", Shape = Solid(1, 1), Price = 1_000_000, MaxStack = 10_000 };
        cache.Upsert(zeroOre);
        cache.Upsert(cheapGear);
        cache.Upsert(priceyOre);
        cache.Upsert(priceyPart);
        cache.FlushAsync().Wait();

        var items = new ItemManager(5u, cache, new ProvenanceLedger(), TestCatalog.AuthoredGameplaySettings(), _ => { });

        // Zero-priced simple commodity and low-quality gear whose GetPrice truncates to 0 must not throw DivideByZeroException.
        var dust = new SimpleCommodity { Data = cache.RefOf<ItemData>(zeroOre), Quantity = 25 };
        Assert.Equal(10, StationServices.BuyableQuantity(items, dust, typed: 10, credits: 500));
        Assert.Equal(1, StationServices.BuyableQuantity(items, dust, typed: 10, credits: -5));

        var lowGear = Mint(cache, items, cheapGear, quality: 0.01f);
        Assert.Equal(1, StationServices.BuyableQuantity(items, lowGear, typed: 5, credits: 100));

        // Negative or zero quantity in TryBuy is rejected without touching credits or invoking deliver.
        var credits = 1000;
        var delivered = false;
        Assert.Equal(BuyResult.NoRoom, StationServices.TryBuy(items, dust, quantity: -5, ref credits, () => { delivered = true; return true; }));
        Assert.Equal(BuyResult.NoRoom, StationServices.TryBuy(items, dust, quantity: 0, ref credits, () => { delivered = true; return true; }));
        Assert.False(delivered);
        Assert.Equal(1000, credits);
        Assert.Throws<ArgumentOutOfRangeException>(() => StationServices.BuyPrice(items, dust, quantity: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => StationServices.BuyPrice(items, dust, quantity: -1));

        // Massive stacks clamp cleanly to int.MaxValue instead of wrapping negative.
        var hugeSimple = new SimpleCommodity { Data = cache.RefOf<ItemData>(priceyOre), Quantity = 10_000 };
        var hugeCompound = MintCompound(cache, items, priceyPart, quality: 1f, quantity: 10_000);
        Assert.Equal(int.MaxValue, StationServices.SellPrice(items, hugeSimple));
        Assert.Equal(int.MaxValue, StationServices.SellPrice(items, hugeCompound));
    }

    // =========================================================================
    // P1 #6: StationWants.cs
    // =========================================================================

    [Fact]
    public void P1_6_StationWantsPartitionsTransitDepotAndPreventsZeroAllocationDeadlock()
    {
        var cache = OpenCache("p1-6-wants");
        var stationHull = new HullData
        {
            Name = "Outpost", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 0), Shape = Solid(2, 2) }
            }
        };
        var productBay4 = new ProductBayData { Name = "SmallProd", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), Durability = 10 };
        var stockBay20 = new CargoBayData { Name = "SmallYard", Shape = Solid(1, 1), InteriorShape = Solid(5, 4), Durability = 10 };
        var stockBay9 = new CargoBayData { Name = "TinyYard", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), Durability = 10 };
        var depotFacility = new GearData { Name = "Dispatch", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10 };
        var smelter = new GearData { Name = "Smelter", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10, Behaviors = { new FacilityData() } };
        var shipyard = new GearData { Name = "Slipway", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10, Behaviors = { new FacilityData() } };
        var shipA = new HullData { Name = "Frigate A", HullType = HullType.Ship, Shape = Solid(4, 4), Durability = 50, Mass = 1000 };
        var shipB = new HullData { Name = "Frigate B", HullType = HullType.Ship, Shape = Solid(4, 4), Durability = 50, Mass = 1000 };
        cache.Upsert(stationHull);
        cache.Upsert(productBay4);
        cache.Upsert(stockBay20);
        cache.Upsert(stockBay9);
        cache.Upsert(depotFacility);
        cache.Upsert(smelter);
        cache.Upsert(shipyard);
        cache.Upsert(shipA);
        cache.Upsert(shipB);

        var wares = new SimpleCommodityData[5];
        for (var i = 0; i < wares.Length; i++)
        {
            wares[i] = new SimpleCommodityData { Name = "Ware" + i, Shape = Solid(1, 1), Price = 10, MaxStack = 50 };
            cache.Upsert(wares[i]);
            var r = cache.RefOf<ItemData>(wares[i]);
            cache.Upsert(typeof(RecipeData), new RecipeData
            {
                Output = r, OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(smelter)
            }, RecipeData.KeyOf(r.Key));
        }
        foreach (var h in new[] { shipA, shipB })
        {
            var r = cache.RefOf<ItemData>(h);
            cache.Upsert(typeof(RecipeData), new RecipeData
            {
                Output = r, OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(shipyard),
                Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(wares[0]), Count = 1 } }
            }, RecipeData.KeyOf(r.Key));
        }
        cache.FlushAsync().Wait();

        var items = new ItemManager(6u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "DepotZone" }, null);

        // 1. Pure transit depot: no recipe facility, 4-cell ProductBay, 4 outgoing haul orders -> partitioned (not null / int.MaxValue).
        var transitOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var destOrbit = cache.Upsert(new OrbitData { FixedPosition = new float2(500, 0) }).Key;
        var transit = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), transitOrbit, new EntitySettings());
        Assert.True(transit.TryEquip(Mint(cache, items, productBay4), new int2(4, 4)));
        zone.Admit(transit, piloted: false);
        cache.Upsert(typeof(HaulOrderData), new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(transitOrbit),
            To = new CultRecordRef<OrbitData>(destOrbit),
            Goods = Enumerable.Range(0, 4).Select(i => cache.RefOf<ItemData>(wares[i])).ToList()
        }, HaulOrderData.KeyOf("transit-4"));
        var transitAlloc = StationWants.Allocation(transit, cache.RefOf<ItemData>(wares[0]).Key);
        Assert.NotNull(transitAlloc);
        Assert.Equal(50, transitAlloc.Value); // 4 cells / 4 ordered commodities = 1 stack (50 units)

        // 2. Small station: 4 product cells, 5 ordered commodities -> floored at 1 stack (50), not truncated to 0.
        var tinyOrbit = cache.Upsert(new OrbitData { FixedPosition = new float2(100, 0) }).Key;
        var tinyTransit = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), tinyOrbit, new EntitySettings());
        Assert.True(tinyTransit.TryEquip(Mint(cache, items, productBay4), new int2(4, 4)));
        zone.Admit(tinyTransit, piloted: false);
        cache.Upsert(typeof(HaulOrderData), new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(tinyOrbit),
            To = new CultRecordRef<OrbitData>(destOrbit),
            Goods = Enumerable.Range(0, 5).Select(i => cache.RefOf<ItemData>(wares[i])).ToList()
        }, HaulOrderData.KeyOf("transit-5"));
        var flooredCommodityAlloc = StationWants.Allocation(tinyTransit, cache.RefOf<ItemData>(wares[0]).Key);
        Assert.Equal(50, flooredCommodityAlloc); // 4 / 5 would truncate to 0; floored at 1 * MaxStack

        // 3. Small shipyard: 20 stock cells, two 16-cell ship recipes -> floored at 1 (not 20/2/16 = 0); 9 cells (< 16) -> 0.
        var yard20 = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        var slip1 = Mint(cache, items, shipyard);
        var slip2 = Mint(cache, items, shipyard);
        Tooling.Tool(cache, slip1, cache.Get<RecipeData>(RecipeData.KeyOf(cache.RefOf<ItemData>(shipA).Key)));
        Tooling.Tool(cache, slip2, cache.Get<RecipeData>(RecipeData.KeyOf(cache.RefOf<ItemData>(shipB).Key)));
        Assert.True(yard20.TryEquip(slip1, new int2(0, 0)));
        Assert.True(yard20.TryEquip(slip2, new int2(2, 0)));
        Assert.True(yard20.TryEquip(Mint(cache, items, stockBay20), new int2(4, 4)));
        zone.Admit(yard20, piloted: false);
        Assert.Equal(1, StationWants.Allocation(yard20, cache.RefOf<ItemData>(shipA).Key));
        Assert.True(StationWants.CanStart(yard20, cache.Get<RecipeData>(RecipeData.KeyOf(cache.RefOf<ItemData>(shipA).Key))));

        var yard9 = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        var slip3 = Mint(cache, items, shipyard);
        Tooling.Tool(cache, slip3, cache.Get<RecipeData>(RecipeData.KeyOf(cache.RefOf<ItemData>(shipA).Key)));
        Assert.True(yard9.TryEquip(slip3, new int2(0, 0)));
        Assert.True(yard9.TryEquip(Mint(cache, items, stockBay9), new int2(4, 4)));
        zone.Admit(yard9, piloted: false);
        Assert.Equal(0, StationWants.Allocation(yard9, cache.RefOf<ItemData>(shipA).Key));
    }

    // =========================================================================
    // P1 #7: Behaviors/Facility.cs
    // =========================================================================

    [Fact]
    public void P1_7_FacilityRetoolClearsStaleStallWithoutCargoChange()
    {
        var cache = OpenCache("p1-7-retool");
        var stationHull = new HullData
        {
            Name = "Yard", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2) } }
        };
        var refinery = new GearData
        {
            Name = "Refinery", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var oreA = new SimpleCommodityData { Name = "OreA", Shape = Solid(1, 1), MaxStack = 100 };
        var oreB = new SimpleCommodityData { Name = "OreB", Shape = Solid(1, 1), MaxStack = 100 };
        var barA = new SimpleCommodityData { Name = "BarA", Shape = Solid(1, 1), MaxStack = 100 };
        var barB = new SimpleCommodityData { Name = "BarB", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(refinery);
        cache.Upsert(ingBay);
        cache.Upsert(prodBay);
        cache.Upsert(oreA);
        cache.Upsert(oreB);
        cache.Upsert(barA);
        cache.Upsert(barB);

        var recA = new RecipeData
        {
            Output = cache.RefOf<ItemData>(barA), OutputCount = 1, Cycle = 5, Facility = cache.RefOf<ItemData>(refinery),
            Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(oreA), Count = 1 } }
        };
        var recB = new RecipeData
        {
            Output = cache.RefOf<ItemData>(barB), OutputCount = 1, Cycle = 5, Facility = cache.RefOf<ItemData>(refinery),
            Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(oreB), Count = 1 } }
        };
        cache.Upsert(typeof(RecipeData), recA, RecipeData.KeyOf(recA.Output.Key));
        cache.Upsert(typeof(RecipeData), recB, RecipeData.KeyOf(recB.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(7u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Z" }, null);
        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        var unit = Mint(cache, items, refinery);
        Tooling.Tool(cache, unit, recA);
        Assert.True(station.TryEquip(unit, new int2(0, 0)));
        Assert.True(station.TryEquip(Mint(cache, items, ingBay), new int2(4, 2)));
        Assert.True(station.TryEquip(Mint(cache, items, prodBay), new int2(4, 4)));
        // Stock OreB ONLY; OreA is absent so recA stalls on Stall.Inputs.
        Assert.True(StationWants.RoleBays(station, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(oreB), Quantity = 5 }));
        zone.Admit(station, piloted: false);

        var facility = station.Equipment.Single(e => e.GetBehavior<Facility>() != null).GetBehavior<Facility>();
        zone.Update(1f);
        Assert.Equal(Stall.Inputs, facility.Stall);
        var revBefore = station.CargoRevision;

        // Retool to recB WITHOUT touching cargo (CargoRevision stays identical).
        Tooling.Tool(cache, unit, recB);
        Assert.Equal(revBefore, station.CargoRevision);

        zone.Update(1f);
        Assert.Equal(Stall.None, facility.Stall);
        Assert.NotNull(unit.Run);
        Assert.Equal(RecipeData.KeyOf(recB.Output.Key), unit.Run.Recipe.Key);
        Assert.True(unit.Run.Progress > 0);
    }

    [Fact]
    public void P1_7_MixedFacilitySharesSingleDtBudgetAndEnforcesOnScreenExtractCap()
    {
        var cache = OpenCache("p1-7-mixed-and-cap");
        var stationHull = new HullData
        {
            Name = "RigStation", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2) } }
        };
        var hybridRig = new GearData
        {
            Name = "HybridRig", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        var oreRig = new GearData
        {
            Name = "OreRig", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        var vault = new ProductBayData { Name = "Vault", Shape = Solid(1, 1), InteriorShape = Solid(10, 10), Durability = 10 };
        var pocket = new ProductBayData { Name = "Pocket", Shape = Solid(1, 1), InteriorShape = Solid(1, 1), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "IronOre", Shape = Solid(1, 1), MaxStack = 100 };
        var gas = new SimpleCommodityData { Name = "Methane", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(hybridRig);
        cache.Upsert(oreRig);
        cache.Upsert(vault);
        cache.Upsert(pocket);
        cache.Upsert(ore);
        cache.Upsert(gas);

        var field = new FieldKindData { Name = "IronBelt", CrossSection = 1f, GenerationWeight = 0f };
        field.Yields.Add(new FieldYield { Commodity = cache.RefOf(ore), Abundance = 1f });
        cache.Upsert(field);

        var atmo = new AtmosphereData { Name = "GasAtmo" };
        atmo.Yields.Add(new FieldYield { Commodity = cache.RefOf(gas), Abundance = 1f });
        cache.Upsert(typeof(AtmosphereData), atmo, AtmosphereData.KeyOf(Deposits.GasGiantAtmosphere));

        // Hybrid rig has BOTH an ore recipe (cycle 2s -> 1 ore) and a volatile recipe (cycle 2s -> 1 gas).
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(ore), OutputCount = 1, Cycle = 2, Facility = cache.RefOf<ItemData>(hybridRig) }, RecipeData.KeyOf(cache.RefOf<ItemData>(ore).Key));
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(gas), OutputCount = 1, Cycle = 2, Facility = cache.RefOf<ItemData>(hybridRig) }, RecipeData.KeyOf(cache.RefOf<ItemData>(gas).Key));
        cache.FlushAsync().Wait();

        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sunKey = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltKey = cache.Upsert(new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit),
            Kind = cache.RefOf(field),
            Asteroids = Enumerable.Range(0, 60).Select(i => MiningFixture.Rock(100f + 3f * i, (i * 0.6180339887f) % 1f, 0.5f)).ToArray()
        }).Key;
        var giantOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 600f }).Key;
        var giantKey = cache.Upsert(new GasGiantData { Orbit = new CultRecordRef<OrbitData>(giantOrbit), Mass = 1f }).Key;
        cache.FlushAsync().Wait();

        var zonePack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit), new CultRecordRef<OrbitData>(giantOrbit) },
            Planets = { new CultRecordRef<BodyData>(sunKey), new CultRecordRef<BodyData>(beltKey), new CultRecordRef<BodyData>(giantKey) },
            Radius = 5000f, Mass = 10000f
        };
        var planetSettings = MiningFixture.PlanetSettings();
        planetSettings.ChunkCompositionVariance = 0f;
        var items = new ItemManager(8u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, planetSettings, zonePack, new GalaxyZone { Name = "MixedZone" }, null);

        // 1. Mixed facility over 60 seconds (cycle = 2s => 1x theoretical max = 30 total units, never 2x = 60).
        var hybridStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        Assert.True(hybridStation.TryEquip(Mint(cache, items, hybridRig), new int2(0, 0)));
        Assert.True(hybridStation.TryEquip(Mint(cache, items, vault), new int2(4, 4)));
        zone.Admit(hybridStation, piloted: false);

        for (var i = 0; i < 600; i++) zone.Update(0.1f);
        var oreCount = hybridStation.CargoBays.Sum(b => b.Count(cache.RefOf<ItemData>(ore).Key));
        var gasCount = hybridStation.CargoBays.Sum(b => b.Count(cache.RefOf<ItemData>(gas).Key));
        Assert.True(oreCount > 0 && gasCount > 0, $"Expected both streams to advance, got ore={oreCount}, gas={gasCount}.");
        Assert.InRange(oreCount + gasCount, 20, 34); // Single dt budget (~30 cycles), far below old 2x (~60)

        // 2. On-screen Extract cap enforcement: 1-cell Pocket (MaxStack 100) prefilled to 98 -> room for only 2 units,
        // even under a huge single dt step; zero overflow items dropped into Zone.FloatingItems.
        var capCache = OpenCache("p1-7-cap");
        capCache.Upsert(stationHull);
        capCache.Upsert(oreRig);
        capCache.Upsert(pocket);
        capCache.Upsert(ore);
        var capField = new FieldKindData { Name = "CapIronBelt", CrossSection = 1f, GenerationWeight = 0f };
        capField.Yields.Add(new FieldYield { Commodity = capCache.RefOf(ore), Abundance = 1f });
        capCache.Upsert(capField);
        var capSunOrbit = capCache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var capSunKey = capCache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(capSunOrbit), Mass = 1f }).Key;
        var capBeltOrbit = capCache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(capSunOrbit), Distance = 150f }).Key;
        var capBeltKey = capCache.Upsert(new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(capBeltOrbit),
            Kind = capCache.RefOf(capField),
            Asteroids = Enumerable.Range(0, 60).Select(i => MiningFixture.Rock(100f + 3f * i, (i * 0.6180339887f) % 1f, 0.5f)).ToArray()
        }).Key;
        capCache.Upsert(typeof(RecipeData), new RecipeData { Output = capCache.RefOf<ItemData>(ore), OutputCount = 1, Cycle = 2, Facility = capCache.RefOf<ItemData>(oreRig) }, RecipeData.KeyOf(capCache.RefOf<ItemData>(ore).Key));
        capCache.FlushAsync().Wait();

        var capItems = new ItemManager(9u, capCache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var capPack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(capSunOrbit), new CultRecordRef<OrbitData>(capBeltOrbit) },
            Planets = { new CultRecordRef<BodyData>(capSunKey), new CultRecordRef<BodyData>(capBeltKey) },
            Radius = 5000f, Mass = 10000f
        };
        var capZone = new Zone(capItems, planetSettings, capPack, new GalaxyZone { Name = "CapZone" }, null);
        var tinyRigStation = new OrbitalEntity(capItems, capZone, Mint(capCache, capItems, stationHull), default, new EntitySettings());
        Assert.True(tinyRigStation.TryEquip(Mint(capCache, capItems, oreRig), new int2(0, 0)));
        Assert.True(tinyRigStation.TryEquip(Mint(capCache, capItems, pocket), new int2(4, 4)));
        Assert.True(tinyRigStation.CargoBays.Single().TryStore(new SimpleCommodity { Data = capCache.RefOf<ItemData>(ore), Quantity = 98 }));
        capZone.Admit(tinyRigStation, piloted: false);

        // A large dt step (10s => 5 units uncapped) must be capped to remaining bay room (2) with zero floating overflow.
        capZone.Update(10f);
        Assert.Empty(capZone.FloatingItems);
        for (var i = 0; i < 40; i++) capZone.Update(0.5f);
        Assert.Equal(100, tinyRigStation.CargoBays.Single().Count(capCache.RefOf<ItemData>(ore).Key));
        Assert.Empty(capZone.FloatingItems);
    }

    // =========================================================================
    // P1 #8: WorkshopCommands.cs
    // =========================================================================

    [Fact]
    public void P1_8_WorkshopEnforcesRoleCountImprovementGateOperationalCheckAndBayTargets()
    {
        var cache = OpenCache("p1-8-workshop");
        var stationHull = new HullData
        {
            Name = "Works", HullType = HullType.Station, Shape = Solid(10, 10), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        var shipHull = new HullData
        {
            Name = "Courier", HullType = HullType.Ship, Shape = Solid(8, 8), Durability = 50, Mass = 500,
            Hardpoints = { new HardpointData { Type = HardpointType.Energy, Position = new int2(1, 1), Shape = Solid(1, 1) } }
        };
        var poweredWorkshop = new GearData
        {
            Name = "Powered Workshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 25f, Max = 25f }, PerSecond = true },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var backwaterWorkshop = new GearData
        {
            Name = "Backwater Workshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new WorkshopData { MaxQuality = 0.50f } }
        };
        var reactor = new GearData
        {
            Name = "Reactor", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 100f, Max = 100f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var dockData = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(8, 8), Durability = 10 };
        var bayData = new CargoBayData { Name = "Bay", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var emitterPart = new CompoundCommodityData { Name = "Emitter", Shape = Solid(1, 1), MaxStack = 10 };
        var quadLaser = new GearData
        {
            Name = "QuadLaser", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "emitter", Count = 4 } }
        };
        var donorLaser = new GearData
        {
            Name = "DonorLaser", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "emitter", Count = 1 } }
        };
        var fab = new GearData { Name = "Fab", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10, Behaviors = { new FacilityData() } };
        cache.Upsert(stationHull);
        cache.Upsert(shipHull);
        cache.Upsert(poweredWorkshop);
        cache.Upsert(backwaterWorkshop);
        cache.Upsert(reactor);
        cache.Upsert(dockData);
        cache.Upsert(bayData);
        cache.Upsert(emitterPart);
        cache.Upsert(quadLaser);
        cache.Upsert(donorLaser);
        cache.Upsert(fab);
        cache.Upsert(typeof(RecipeData), new RecipeData
        {
            Output = cache.RefOf<ItemData>(emitterPart), OutputCount = 1, Cycle = 5,
            Facility = cache.RefOf<ItemData>(fab), Fills = { "emitter" }
        }, RecipeData.KeyOf(cache.RefOf<ItemData>(emitterPart).Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(10u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ShopZone" }, null);

        // 1. Operational checks on FindWorkshop: inactive station, no power source for EnergyDraw workshop,
        // overheated workshop, ThermalOnline=false, PowerSupply=0 all return null.
        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var wsItem = Mint(cache, items, poweredWorkshop, 0.95f);
        Assert.True(station.TryEquip(wsItem, new int2(1, 1)));
        Assert.True(station.TryEquip(Mint(cache, items, dockData, 1f), new int2(5, 5)));

        // Inactive station -> null
        Assert.Null(WorkshopCommands.FindWorkshop(station));

        // Active station with EnergyDraw > 0 and NO power source -> null
        zone.Admit(station, piloted: false);
        Assert.Null(WorkshopCommands.FindWorkshop(station));

        // Install a reactor on a new active station -> operational!
        var poweredStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(poweredStation.TryEquip(Mint(cache, items, poweredWorkshop, 0.95f), new int2(1, 1)));
        Assert.True(poweredStation.TryEquip(Mint(cache, items, reactor, 1f), new int2(3, 1)));
        Assert.True(poweredStation.TryEquip(Mint(cache, items, dockData, 1f), new int2(5, 5)));
        zone.Admit(poweredStation, piloted: false);
        Assert.NotNull(WorkshopCommands.FindWorkshop(poweredStation));

        var equippedWs = poweredStation.Equipment.Single(e => e.GetBehavior<Workshop>() != null);
        var equippedReactor = poweredStation.Equipment.Single(e => e.GetBehavior<Reactor>() != null);
        // Reactor offline (zero live supply) -> null
        equippedReactor.Enabled.Value = false;
        Assert.Null(WorkshopCommands.FindWorkshop(poweredStation));
        equippedReactor.Enabled.Value = true;
        Assert.NotNull(WorkshopCommands.FindWorkshop(poweredStation));

        // Overheated cell -> null
        poweredStation.Temperature[1, 1] = 1500f;
        Assert.Null(WorkshopCommands.FindWorkshop(poweredStation));
        poweredStation.Temperature[1, 1] = 280f;

        // ThermalOnline = false -> null
        equippedWs.ThermalOnline.Value = false;
        Assert.Null(WorkshopCommands.FindWorkshop(poweredStation));
        equippedWs.ThermalOnline.Value = true;
        Assert.NotNull(WorkshopCommands.FindWorkshop(poweredStation));

        // 2. Full ItemRole.Count consumption (Count = 4): 3 units refused with InsufficientParts; 4 units (split 2+2 same lot) succeed and consume all 4.
        var ship = new Ship(items, zone, Mint(cache, items, shipHull, 0.8f), new EntitySettings());
        var shipBay = Mint(cache, items, bayData, 0.40f);
        var shipDock = Mint(cache, items, dockData, 0.40f);
        Assert.True(ship.TryEquip(shipBay, new int2(5, 5)));
        Assert.True(ship.TryEquip(shipDock, new int2(6, 5)));
        var targetLaser = Mint(cache, items, quadLaser, 0.80f, new RoleFill { Role = "emitter", Quality = 0.30f });
        Assert.True(ship.TryEquip(targetLaser, new int2(1, 1)));
        ship.SetParent(poweredStation);
        poweredStation.DockingBays[0].DockedShip = ship;

        var bay = ship.CargoBays.Single();
        var stackA = MintCompound(cache, items, emitterPart, quality: 0.90f, quantity: 2);
        var stackB = new CompoundCommodity { Data = stackA.Data, Lot = stackA.Lot, Quantity = 1 };
        Assert.True(bay.TryStore(stackA, new int2(0, 0)));
        Assert.True(bay.TryStore(stackB, new int2(1, 0)));

        var shortRes = WorkshopCommands.RetrofitFromPart(poweredStation, ship, targetLaser, "emitter", stackA);
        Assert.False(shortRes.Succeeded);
        Assert.Equal(WorkshopRefusal.InsufficientParts, shortRes.Refusal);
        Assert.Equal(3, bay.Count(stackA.Data.Key)); // untouched

        // Add 1 more unit of the same lot (now 2 + 2 = 4 across two stacks) -> succeeds and consumes all 4.
        stackB.Quantity = 2;
        var okRes = WorkshopCommands.RetrofitFromPart(poweredStation, ship, targetLaser, "emitter", stackA);
        Assert.True(okRes.Succeeded);
        Assert.Equal(0, bay.Count(stackA.Data.Key));

        // 3. Equipped CargoBay and DockingBay are valid Reassemble targets.
        Assert.True(WorkshopCommands.Reassemble(poweredStation, ship, shipBay).Succeeded);
        Assert.True(WorkshopCommands.Reassemble(poweredStation, ship, shipDock).Succeeded);

        // 4. Silent assembly downgrade blocked on both RetrofitFromDonor and RetrofitFromPart at a backwater (0.50) workshop.
        var backwaterStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(backwaterStation.TryEquip(Mint(cache, items, backwaterWorkshop, 1f), new int2(1, 1)));
        Assert.True(backwaterStation.TryEquip(Mint(cache, items, dockData, 1f), new int2(5, 5)));
        zone.Admit(backwaterStation, piloted: false);

        var ship2 = new Ship(items, zone, Mint(cache, items, shipHull, 0.8f), new EntitySettings());
        Assert.True(ship2.TryEquip(Mint(cache, items, bayData, 0.8f), new int2(5, 5)));
        // Target already has assembly 0.80 & emitter 0.70 => EffectiveQuality 0.70.
        // Incoming 0.90 emitter at backwater workshop (0.50 cap) would DROP EffectiveQuality to 0.50!
        var goodLaser = Mint(cache, items, donorLaser, 0.80f, new RoleFill { Role = "emitter", Quality = 0.70f });
        var donor = Mint(cache, items, donorLaser, 0.90f, new RoleFill { Role = "emitter", Quality = 0.90f });
        var elitePart = MintCompound(cache, items, emitterPart, quality: 0.90f, quantity: 1);
        Assert.True(ship2.TryEquip(goodLaser, new int2(1, 1)));
        Assert.True(ship2.CargoBays.Single().TryStore(donor, new int2(0, 0)));
        Assert.True(ship2.CargoBays.Single().TryStore(elitePart, new int2(1, 0)));
        ship2.SetParent(backwaterStation);
        backwaterStation.DockingBays[0].DockedShip = ship2;

        var donorDown = WorkshopCommands.RetrofitFromDonor(backwaterStation, ship2, goodLaser, "emitter", donor);
        Assert.False(donorDown.Succeeded);
        Assert.Equal(WorkshopRefusal.NoImprovement, donorDown.Refusal);
        Assert.True(ship2.CargoBays.Single().Cargo.ContainsKey(donor)); // donor not consumed

        var partDown = WorkshopCommands.RetrofitFromPart(backwaterStation, ship2, goodLaser, "emitter", elitePart);
        Assert.False(partDown.Succeeded);
        Assert.Equal(WorkshopRefusal.NoImprovement, partDown.Refusal);
        Assert.True(ship2.CargoBays.Single().Cargo.ContainsKey(elitePart)); // part not consumed
    }

    // =========================================================================
    // P1 #9: Production.cs & RegionClock.cs
    // =========================================================================

    [Fact]
    public void P1_9_ProductionDoesNotEscalateLotlessSimpleRoleFillsToFacilityQuality()
    {
        var cache = OpenCache("p1-9-production");
        var stationHull = new HullData
        {
            Name = "Factory", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2) } }
        };
        var assembler = new GearData
        {
            Name = "Assembler", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(6, 6), Durability = 10 };
        var stockBay = new CargoBayData { Name = "Stock", Shape = Solid(1, 1), InteriorShape = Solid(6, 6), Durability = 10 };
        var simpleMetal = new SimpleCommodityData { Name = "SimpleMetal", Shape = Solid(1, 1), MaxStack = 100 };
        var eliteAlloy = new CompoundCommodityData { Name = "EliteAlloy", Shape = Solid(1, 1), MaxStack = 100 };
        var singleRoleGear = new GearData
        {
            Name = "Blade", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "metal", Count = 1 } }
        };
        var dualRoleGear = new GearData
        {
            Name = "HeavyBlade", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "metal", Count = 2 } }
        };
        cache.Upsert(stationHull);
        cache.Upsert(assembler);
        cache.Upsert(ingBay);
        cache.Upsert(stockBay);
        cache.Upsert(simpleMetal);
        cache.Upsert(eliteAlloy);
        cache.Upsert(singleRoleGear);
        cache.Upsert(dualRoleGear);

        // Both SimpleMetal (lotless) and EliteAlloy (lot-bearing) fill the "metal" role.
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(simpleMetal), OutputCount = 1, Cycle = 5, Facility = cache.RefOf<ItemData>(assembler), Fills = { "metal" } }, RecipeData.KeyOf(cache.RefOf<ItemData>(simpleMetal).Key));
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(eliteAlloy), OutputCount = 1, Cycle = 5, Facility = cache.RefOf<ItemData>(assembler), Fills = { "metal" } }, RecipeData.KeyOf(cache.RefOf<ItemData>(eliteAlloy).Key));
        var bladeRecipe = new RecipeData { Output = cache.RefOf<ItemData>(singleRoleGear), OutputCount = 1, Cycle = 5, Facility = cache.RefOf<ItemData>(assembler) };
        var heavyRecipe = new RecipeData { Output = cache.RefOf<ItemData>(dualRoleGear), OutputCount = 1, Cycle = 5, Facility = cache.RefOf<ItemData>(assembler) };
        cache.Upsert(typeof(RecipeData), bladeRecipe, RecipeData.KeyOf(bladeRecipe.Output.Key));
        cache.Upsert(typeof(RecipeData), heavyRecipe, RecipeData.KeyOf(heavyRecipe.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(11u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "FabZone" }, null);

        // 1. High-quality factory (0.95) fed lotless SimpleMetal must produce RoleFill.Quality == 0.50 (NOT 0.95).
        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var highFac = Mint(cache, items, assembler, 0.95f);
        var lowFac = Mint(cache, items, assembler, 0.35f);
        Assert.True(station.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(station.TryEquip(Mint(cache, items, stockBay, 1f), new int2(4, 4)));
        zone.Admit(station, piloted: false);

        var hold = new EntityHold(station);
        var ing = StationWants.RoleBays(station, BayRole.Ingredients).Single();
        var stock = StationWants.RoleBays(station, BayRole.Stock).Single();

        Assert.True(ing.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(simpleMetal), Quantity = 1 }));
        var (_, stall1) = Production.Advance(cache, new[] { bladeRecipe }, null, 5, hold, highFac.Lot);
        Assert.Equal(Stall.None, stall1);
        var bladeHigh = stock.Cargo.Keys.OfType<EquippableItem>().Single();
        var bladeHighLot = items.Lots[bladeHigh.Lot];
        Assert.Equal(0.95f, bladeHighLot.Quality, 4);
        Assert.Equal(Production.SimpleCommodityRoleQuality, bladeHighLot.Roles.Single(r => r.Role == "metal").Quality, 4);
        Assert.Equal(Production.SimpleCommodityRoleQuality, bladeHighLot.EffectiveQuality(), 4);
        stock.Remove(bladeHigh);

        // 2. Low-quality factory (0.35) fed lotless SimpleMetal caps at facilityQuality (0.35), never exceeds it.
        Assert.True(ing.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(simpleMetal), Quantity = 1 }));
        var (_, stall2) = Production.Advance(cache, new[] { bladeRecipe }, null, 5, hold, lowFac.Lot);
        Assert.Equal(Stall.None, stall2);
        var bladeLow = stock.Cargo.Keys.OfType<EquippableItem>().Single();
        var bladeLowLot = items.Lots[bladeLow.Lot];
        Assert.Equal(0.35f, bladeLowLot.Roles.Single(r => r.Role == "metal").Quality, 4);
        stock.Remove(bladeLow);

        // 3. Mixed Count=2 role: 1 elite compound (0.95) + 1 lotless SimpleMetal must pull role quality down to 0.50.
        Assert.True(ing.TryStore(MintCompound(cache, items, eliteAlloy, quality: 0.95f, quantity: 1)));
        Assert.True(ing.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(simpleMetal), Quantity = 1 }));
        var (_, stall3) = Production.Advance(cache, new[] { heavyRecipe }, null, 5, hold, highFac.Lot);
        Assert.Equal(Stall.None, stall3);
        var heavy = stock.Cargo.Keys.OfType<EquippableItem>().Single();
        var heavyLot = items.Lots[heavy.Lot];
        Assert.Equal(Production.SimpleCommodityRoleQuality, heavyLot.Roles.Single(r => r.Role == "metal").Quality, 4);
    }

    [Fact]
    public void P1_9_RegionClockGatesOfflineFacilitiesAndAccruesOffScreenThermalWear()
    {
        var cache = OpenCache("p1-9-regionclock");
        var stationHull = new HullData
        {
            Name = "Outpost", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(1, 1) } }
        };
        var poweredSmelter = new GearData
        {
            Name = "PoweredSmelter", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 20f, Max = 20f }, PerSecond = true },
                new FacilityData()
            }
        };
        var reactor = new GearData
        {
            Name = "Reactor", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 100f, Max = 100f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var bar = new SimpleCommodityData { Name = "Bar", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(poweredSmelter);
        cache.Upsert(reactor);
        cache.Upsert(ingBay);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(bar);

        var recipe = new RecipeData
        {
            Output = cache.RefOf<ItemData>(bar), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(poweredSmelter),
            Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } }
        };
        cache.Upsert(typeof(RecipeData), recipe, RecipeData.KeyOf(recipe.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(12u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ColdZone" }, null);

        // 1. Unpowered EnergyDraw facility (no reactor) must NOT run off-screen.
        var unpowered = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var unitNoPower = Mint(cache, items, poweredSmelter, 0.8f);
        Tooling.Tool(cache, unitNoPower, recipe);
        Assert.True(unpowered.TryEquip(unitNoPower, new int2(0, 0)));
        Assert.True(unpowered.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(unpowered.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(unpowered, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(unpowered, piloted: false);

        RegionClock.AdvanceInstalled(unpowered, 60);
        Assert.Equal(0, StationWants.RoleBays(unpowered, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key));

        // 2. Powered station: overheated / ThermalOnline=false / PowerSupply=0 all block off-screen production.
        var powered = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var unit = Mint(cache, items, poweredSmelter, 0.8f);
        Tooling.Tool(cache, unit, recipe);
        Assert.True(powered.TryEquip(unit, new int2(0, 0)));
        Assert.True(powered.TryEquip(Mint(cache, items, reactor, 1f), new int2(2, 2)));
        Assert.True(powered.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(powered.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(powered, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 50 }));
        zone.Admit(powered, piloted: false);

        var equipped = powered.Equipment.Single(e => ReferenceEquals(e.EquippableItem, unit));
        var prod = StationWants.RoleBays(powered, BayRole.Products).Single();

        // Overheated (1200 K > MaximumTemperature 1000 K) -> 0 bars produced
        powered.Temperature[0, 0] = 1200f;
        RegionClock.AdvanceInstalled(powered, 60);
        Assert.Equal(0, prod.Count(cache.RefOf<ItemData>(bar).Key));
        powered.Temperature[0, 0] = 280f;

        // ThermalOnline = false -> 0 bars produced
        equipped.ThermalOnline.Value = false;
        RegionClock.AdvanceInstalled(powered, 60);
        Assert.Equal(0, prod.Count(cache.RefOf<ItemData>(bar).Key));
        equipped.ThermalOnline.Value = true;

        // Reactor offline (zero live supply) -> 0 bars produced
        var equippedReactor = powered.Equipment.Single(e => e.GetBehavior<Reactor>() != null);
        equippedReactor.Enabled.Value = false;
        RegionClock.AdvanceInstalled(powered, 60);
        Assert.Equal(0, prod.Count(cache.RefOf<ItemData>(bar).Key));
        equippedReactor.Enabled.Value = true;

        // 3. Running hot outside thermal plateau (700 K in [-1, 1000], optimal 280, plateau 560 => upper edge 560 K):
        // accrues steady-state thermal wear and stops once durability hits 0.
        powered.Temperature[0, 0] = 700f;
        unit.Durability = 20f;
        var wearRate = equipped.SteadyThermalWearRate();
        Assert.True(wearRate > 0f);

        // Advance far beyond remaining durability lifetime -> caps work at wear lifetime (crossing IsDestroyed < 0.01f), flips DurabilityOnline=false.
        var maxLifeSeconds = (20.0 - 0.01) / wearRate;
        RegionClock.AdvanceInstalled(powered, maxLifeSeconds + 1000.0);
        Assert.True(unit.IsDestroyed);
        Assert.True(unit.Durability < 0.01f);
        Assert.False(equipped.DurabilityOnline.Value);
        var producedAtDeath = prod.Count(cache.RefOf<ItemData>(bar).Key);
        Assert.True(producedAtDeath <= (int) Math.Floor(maxLifeSeconds / 10.0) + 1);

        // Further advances produce zero additional bars while broken.
        RegionClock.AdvanceInstalled(powered, 600.0);
        Assert.Equal(producedAtDeath, prod.Count(cache.RefOf<ItemData>(bar).Key));
    }

    // =========================================================================
    // Soul Counterexample Regression Tests (P0 #1, P1 #2-#6, P2 #7-#9)
    // =========================================================================

    [Fact]
    public void Soul_P0_1_OnScreenTransientDeltaTempWearDoesNotDestroyOptimalRimFacilityOffScreen()
    {
        var cache = OpenCache("soul-p0-1-transient-wear");
        var stationHull = new HullData
        {
            Name = "RimStation", HullType = HullType.Station, Shape = Solid(6, 6), Durability = 100, Mass = 5000,
            SpecificHeat = 1f, Conductivity = 1f,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(1, 1) } }
        };
        var refinery = new GearData
        {
            Name = "RimRefinery", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            ThermalResilience = 1f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 1000 };
        var bar = new SimpleCommodityData { Name = "Bar", Shape = Solid(1, 1), MaxStack = 1000 };
        cache.Upsert(stationHull);
        cache.Upsert(refinery);
        cache.Upsert(ingBay);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(bar);
        var recipe = new RecipeData
        {
            Output = cache.RefOf<ItemData>(bar), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(refinery),
            Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } }
        };
        cache.Upsert(typeof(RecipeData), recipe, RecipeData.KeyOf(recipe.Output.Key));
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s =>
        {
            s.DeltaTempWearExponent = 0.0005f;
            s.HeatRadiationExponent = 1f;
            s.HeatRadiationMultiplier = 1f;
            s.HeatConductionMultiplier = 1f;
        });
        var items = new ItemManager(21u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "RimZone" }, null);

        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var unit = Mint(cache, items, refinery, 0.5f);
        Tooling.Tool(cache, unit, recipe);
        Assert.True(station.TryEquip(unit, new int2(0, 0))); // rim hardpoint (exterior cell cools radiatively on screen)
        Assert.True(station.TryEquip(Mint(cache, items, ingBay, 1f), new int2(2, 2)));
        Assert.True(station.TryEquip(Mint(cache, items, prodBay, 1f), new int2(3, 2)));
        Assert.True(StationWants.RoleBays(station, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 500 }));
        zone.Admit(station, piloted: false);

        var equipped = station.Equipment.Single(e => ReferenceEquals(e.EquippableItem, unit));
        // Step one on-screen tick so rim radiative cooling creates a non-zero transient deltaTemp shock in unit.Wear.
        zone.Update(0.05f);
        Assert.True(equipped.Wear > 0f, "Expected transient on-screen deltaTemp wear to be non-zero.");
        Assert.Equal(0f, equipped.SteadyThermalWearRate(), 6);

        // Player leaves zone: 1 hour off-screen at optimal temperature must cause ZERO durability loss and run full cycles.
        RegionClock.AdvanceInstalled(station, 3600.0);
        Assert.Equal(100f, unit.Durability, 4);
        Assert.True(equipped.DurabilityOnline.Value);
        Assert.True(StationWants.RoleBays(station, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key) >= 350);
    }

    [Fact]
    public void Soul_P1_2_IsUnitOperationalRejectsStalePowerBusOverheatedReactorAndHandlesUntickedTermedStats()
    {
        var cache = OpenCache("soul-p1-2-operational");
        var stationHull = new HullData
        {
            Name = "PowerStation", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        // Heat+Durability termed consumer and reactor with Min = 0 so unticked ThermalPerformance/DurabilityPerformance == 0
        // would evaluate to 0 if IsUnitOperational used stale unticked PowerRequest/Generation alone.
        var termedDraw = new PerformanceStat
        {
            Min = 0f, Max = 25f,
            Terms = { new StatTerm { Source = StatSource.Heat, Exponent = 1f }, new StatTerm { Source = StatSource.Durability, Exponent = 1f } }
        };
        var termedCharge = new PerformanceStat
        {
            Min = 0f, Max = 100f,
            Terms = { new StatTerm { Source = StatSource.Heat, Exponent = 1f }, new StatTerm { Source = StatSource.Durability, Exponent = 1f } }
        };
        var workshop = new GearData
        {
            Name = "TermedWorkshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = termedDraw, PerSecond = true },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var drainDummy = new GearData
        {
            Name = "OtherConsumer", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 10f, Max = 10f }, PerSecond = true } }
        };
        var reactor = new GearData
        {
            Name = "TermedReactor", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = termedCharge,
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        cache.Upsert(stationHull);
        cache.Upsert(workshop);
        cache.Upsert(drainDummy);
        cache.Upsert(reactor);
        cache.FlushAsync().Wait();

        var items = new ItemManager(22u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "PowerZone" }, null);

        // Case A: Unticked powered station with Heat+Durability termed Charge & EnergyDraw (Min=0) MUST pass BEFORE tick 1.
        var powered = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(powered.TryEquip(Mint(cache, items, workshop, 0.9f), new int2(1, 1)));
        Assert.True(powered.TryEquip(Mint(cache, items, reactor, 0.9f), new int2(3, 3)));
        zone.Admit(powered, piloted: false);
        Assert.NotNull(WorkshopCommands.FindWorkshop(powered));

        // Case B: Unticked unpowered station with Heat+Durability termed EnergyDraw (Min=0) MUST fail BEFORE tick 1.
        var unpowered = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var disabledWs = Mint(cache, items, workshop, 0.9f);
        Assert.True(unpowered.TryEquip(disabledWs, new int2(1, 1)));
        Assert.True(unpowered.TryEquip(Mint(cache, items, drainDummy, 0.9f), new int2(3, 3)));
        zone.Admit(unpowered, piloted: false);
        Assert.Null(WorkshopCommands.FindWorkshop(unpowered));

        // Case C: Stale PowerBus bypass on reactorless station: disable workshop, step 1 tick so OtherConsumer sets
        // PowerBus.TotalDemand > 0 while disabled workshop keeps default PowerSupply == 1f, then re-enable workshop -> MUST still fail!
        var eqDisabledWs = unpowered.Equipment.Single(e => ReferenceEquals(e.EquippableItem, disabledWs));
        eqDisabledWs.Enabled.Value = false;
        zone.Update(0.05f);
        Assert.True(unpowered.PowerBus.TotalDemand > 0f);
        Assert.Equal(1f, eqDisabledWs.PowerSupply, 4);
        eqDisabledWs.Enabled.Value = true;
        Assert.Null(WorkshopCommands.FindWorkshop(unpowered));

        // Case D: Post-tick-1 reactor disabled or overheated (1500 K with stale ThermalOnline=true) -> MUST immediately fail!
        zone.Update(0.05f);
        Assert.True(powered.PowerBus.TotalGeneration > 0f);
        var eqReactor = powered.Equipment.Single(e => e.GetBehavior<Reactor>() != null);

        eqReactor.Enabled.Value = false;
        Assert.Null(WorkshopCommands.FindWorkshop(powered));
        eqReactor.Enabled.Value = true;
        Assert.NotNull(WorkshopCommands.FindWorkshop(powered));

        // Overheat reactor cell without ticking UpdatePerformance (ThermalOnline still stale true) -> MUST fail!
        powered.Temperature[3, 3] = 1500f;
        Assert.True(eqReactor.ThermalOnline.Value);
        Assert.Null(WorkshopCommands.FindWorkshop(powered));
        powered.Temperature[3, 3] = 280f;
        Assert.NotNull(WorkshopCommands.FindWorkshop(powered));
    }

    [Fact]
    public void Soul_P1_3_P2_7_RestorePreservesNullChildIndicesDedupsAssignmentsRefreshesRestoredTempAndChecksInnerArmor()
    {
        var cache = OpenCache("soul-p1-3-restore");
        var stationHull = new HullData
        {
            Name = "TwoSidedStation", HullType = HullType.Station, Shape = Solid(8, 8), CoreTwoSided = true,
            Durability = 100, Mass = 5000,
            Parts = { new HullPartData { Id = "wing.a", Shape = Solid(3, 3), Armor = 10, IsTwoSided = true } }
        };
        var shipHull = new HullData { Name = "Shuttle", HullType = HullType.Ship, Shape = Solid(2, 2), Durability = 20, Mass = 200 };
        var dockData = new DockingBayData { Name = "Berth", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(4, 4), Durability = 10 };
        var highTempGear = new GearData
        {
            Name = "FurnaceUnit", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = 400f, OptimalTemperature = 600f, MaximumTemperature = 800f, PlateauWidth = 200f
        };
        var bayData = new CargoBayData { Name = "Crate", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), Durability = 10 };
        cache.Upsert(stationHull);
        cache.Upsert(shipHull);
        cache.Upsert(dockData);
        cache.Upsert(highTempGear);
        cache.Upsert(bayData);
        cache.FlushAsync().Wait();

        var logs = new List<string>();
        var items = new ItemManager(23u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), msg => logs.Add(msg));
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Z" }, null);

        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(station.TryEquip(Mint(cache, items, dockData, 1f), new int2(1, 1)));
        Assert.True(station.TryEquip(Mint(cache, items, dockData, 1f), new int2(3, 1)));
        Assert.True(station.TryEquip(Mint(cache, items, highTempGear, 1f), new int2(5, 5)));
        Assert.True(station.TryEquip(Mint(cache, items, bayData, 1f), new int2(2, 5)));
        station.Temperature[5, 5] = 600f; // optimal for FurnaceUnit (400..800), whereas default 280 K is offline!

        var ship1 = new Ship(items, zone, Mint(cache, items, shipHull, 1f), new EntitySettings()) { Name = "Ship1" };
        var ship2 = new Ship(items, zone, Mint(cache, items, shipHull, 1f), new EntitySettings()) { Name = "Ship2" };
        ship1.SetParent(station);
        ship2.SetParent(station);
        station.DockingBays[0].DockedShip = ship1;
        station.DockingBays[1].DockedShip = ship2;

        // Case A: Leading null in pack.Children ([null, ship1, ship2]) with assignments [1, 2] must NOT shift ship2 into bay 0.
        var pack = EntitySerializer.Pack(station);
        pack.Children = new EntityPack[] { null, pack.Children[0], pack.Children[1] };
        pack.DockingBayAssignments = new[] { 1, 2 };
        // Also inject a null item into CargoContents to verify RestoreStack null guard.
        pack.CargoContents[0] = new (int2, ItemInstance)[] { (new int2(0, 0), null) };

        logs.Clear();
        var restored = EntitySerializer.Unpack(items, zone, pack);
        Assert.Equal(2, restored.DockingBays.Count);
        Assert.Equal(ship1.Hull.Lot, restored.DockingBays[0].DockedShip.Hull.Lot);
        Assert.Equal(ship2.Hull.Lot, restored.DockingBays[1].DockedShip.Hull.Lot);
        Assert.Contains(logs, m => m.Contains("Dropped null saved item"));

        // Restored FurnaceUnit (saved at 600 K) must IMMEDIATELY have ThermalOnline == true right after Unpack (before Admit).
        var furnace = restored.Equipment.Single(e => items.GetData(e.EquippableItem).Name == "FurnaceUnit");
        Assert.True(furnace.ThermalOnline.Value);

        // Case B: Duplicate childIndex [1, 1] binds bay 0 to ship1 and leaves bay 1 empty (never dual-bound).
        var dupPack = EntitySerializer.Pack(station);
        dupPack.Children = new EntityPack[] { null, dupPack.Children[0] };
        dupPack.DockingBayAssignments = new[] { 1, 1 };
        logs.Clear();
        var dupRestored = EntitySerializer.Unpack(items, zone, dupPack);
        Assert.Equal(ship1.Hull.Lot, dupRestored.DockingBays[0].DockedShip.Hull.Lot);
        Assert.Null(dupRestored.DockingBays[1].DockedShip);
        Assert.Contains(logs, m => m.Contains("duplicate child index"));

        // Case C: RequireDesigns rejects mismatched CoreInnerArmor and articulated part InnerArmor grids.
        var innerCorePack = EntitySerializer.Pack(station);
        innerCorePack.CoreInnerArmor = new float[2, 2];
        var savedZoneCore = new SavedZone { Name = "ZCore", Contents = new ZonePack { Entities = new List<EntityPack> { innerCorePack } } };
        cache.Upsert(savedZoneCore);
        Assert.Throws<InvalidOperationException>(() => RunSave.RequireDesigns(cache, new SavedGame { Zones = new[] { cache.RefOf(savedZoneCore) }, Factions = Array.Empty<CultRecordRef<Faction>>() }));

        var innerPartPack = EntitySerializer.Pack(station);
        innerPartPack.PartStates[0].InnerArmor = new float[2, 2];
        var savedZonePart = new SavedZone { Name = "ZPart", Contents = new ZonePack { Entities = new List<EntityPack> { innerPartPack } } };
        cache.Upsert(savedZonePart);
        Assert.Throws<InvalidOperationException>(() => RunSave.RequireDesigns(cache, new SavedGame { Zones = new[] { cache.RefOf(savedZonePart) }, Factions = Array.Empty<CultRecordRef<Faction>>() }));
    }

    [Fact]
    public void Soul_P1_4_SpillOrphanedTopsUpSplitPartialSurvivingBayRoom()
    {
        var cache = OpenCache("soul-p1-4-split-spill");
        var hull = new HullData { Name = "Hauler", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000 };
        var bay1x1 = new CargoBayData { Name = "Pocket", Shape = Solid(1, 1), InteriorShape = Solid(1, 1), Durability = 10 };
        var oreData = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(hull);
        cache.Upsert(bay1x1);
        cache.Upsert(oreData);
        cache.FlushAsync().Wait();

        var logs = new List<string>();
        var items = new ItemManager(24u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), msg => logs.Add(msg));
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Z" }, null);

        // Case A: Bay 0 (failed on restore) has Ore x 50; Bay 1 and Bay 2 each hold Ore x 70 (30 free each, 0 empty cells).
        // Total free = 60 -> ALL 50 units must spill across Bay 1 (100) + Bay 2 (90), 0 dropped.
        var stationA = new OrbitalEntity(items, zone, Mint(cache, items, hull, 1f), default, new EntitySettings());
        Assert.True(stationA.TryEquip(Mint(cache, items, bay1x1, 1f), new int2(1, 1)));
        Assert.True(stationA.TryEquip(Mint(cache, items, bay1x1, 1f), new int2(2, 1)));
        Assert.True(stationA.TryEquip(Mint(cache, items, bay1x1, 1f), new int2(3, 1)));
        Assert.True(stationA.CargoBays[0].TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 50 }));
        Assert.True(stationA.CargoBays[1].TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 70 }));
        Assert.True(stationA.CargoBays[2].TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 70 }));

        var packA = EntitySerializer.Pack(stationA);
        packA.CargoBays[0] = (new int2(99, 99), packA.CargoBays[0].item);
        logs.Clear();
        var restoredA = EntitySerializer.Unpack(items, zone, packA);
        var oreKey = cache.RefOf<ItemData>(oreData).Key;
        Assert.Equal(2, restoredA.CargoBays.Count);
        Assert.Equal(190, restoredA.CargoBays.Sum(b => b.Count(oreKey)));
        Assert.DoesNotContain(logs, m => m.Contains("Dropped saved units"));

        // Case B: Only 1 surviving bay with 30 free room -> 30 saved (100 total), 20 dropped & logged.
        var stationB = new OrbitalEntity(items, zone, Mint(cache, items, hull, 1f), default, new EntitySettings());
        Assert.True(stationB.TryEquip(Mint(cache, items, bay1x1, 1f), new int2(1, 1)));
        Assert.True(stationB.TryEquip(Mint(cache, items, bay1x1, 1f), new int2(2, 1)));
        Assert.True(stationB.CargoBays[0].TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 50 }));
        Assert.True(stationB.CargoBays[1].TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 70 }));
        var packB = EntitySerializer.Pack(stationB);
        packB.CargoBays[0] = (new int2(99, 99), packB.CargoBays[0].item);
        logs.Clear();
        var restoredB = EntitySerializer.Unpack(items, zone, packB);
        Assert.Equal(100, restoredB.CargoBays.Single().Count(oreKey));
        Assert.Contains(logs, m => m.Contains("Spilled") && m.Contains("x30"));
        Assert.Contains(logs, m => m.Contains("Dropped saved units") && m.Contains("x20"));
    }

    [Fact]
    public void Soul_P1_5_MixedFacilityNeverDoubleSpendsDtOrStarvesOthersOnMidCycleOreStall()
    {
        var cache = OpenCache("soul-p1-5-mixed");
        var stationHull = new HullData
        {
            Name = "MixedStation", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2) } }
        };
        var hybrid = new GearData
        {
            Name = "HybridRig", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 10 };
        var gas = new SimpleCommodityData { Name = "Gas", Shape = Solid(1, 1), MaxStack = 10 };
        cache.Upsert(stationHull);
        cache.Upsert(hybrid);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(gas);

        var field = new FieldKindData { Name = "Belt", CrossSection = 1f, GenerationWeight = 0f };
        field.Yields.Add(new FieldYield { Commodity = cache.RefOf(ore), Abundance = 1f });
        cache.Upsert(field);
        var atmo = new AtmosphereData { Name = "Atmo" };
        atmo.Yields.Add(new FieldYield { Commodity = cache.RefOf(gas), Abundance = 1f });
        cache.Upsert(typeof(AtmosphereData), atmo, AtmosphereData.KeyOf(Deposits.GasGiantAtmosphere));

        // Ore cycle = 2s -> 1 ore; Gas cycle = 1s -> 1 gas (both raw, split into _ores and _others).
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(ore), OutputCount = 1, Cycle = 2, Facility = cache.RefOf<ItemData>(hybrid) }, RecipeData.KeyOf(cache.RefOf<ItemData>(ore).Key));
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(gas), OutputCount = 1, Cycle = 1, Facility = cache.RefOf<ItemData>(hybrid) }, RecipeData.KeyOf(cache.RefOf<ItemData>(gas).Key));

        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sunKey = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltKey = cache.Upsert(new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit), Kind = cache.RefOf(field),
            Asteroids = Enumerable.Range(0, 40).Select(i => MiningFixture.Rock(100f + 3f * i, (i * 0.6180339887f) % 1f, 1.0f)).ToArray()
        }).Key;
        var giantOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 600f }).Key;
        var giantKey = cache.Upsert(new GasGiantData { Orbit = new CultRecordRef<OrbitData>(giantOrbit), Mass = 1f }).Key;
        cache.FlushAsync().Wait();

        var planetSettings = MiningFixture.PlanetSettings();
        planetSettings.ChunkCompositionVariance = 0f;
        var items = new ItemManager(25u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit), new CultRecordRef<OrbitData>(giantOrbit) },
            Planets = { new CultRecordRef<BodyData>(sunKey), new CultRecordRef<BodyData>(beltKey), new CultRecordRef<BodyData>(giantKey) },
            Radius = 5000f, Mass = 10000f
        };
        var zone = new Zone(items, planetSettings, pack, new GalaxyZone { Name = "MixZ" }, null);

        // Scenario A: Mid-cycle ore stall (ore bay fills to allocation cap while _working is mid-cycle) MUST NOT starve _others (Gas).
        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(station.TryEquip(Mint(cache, items, hybrid, 1f), new int2(0, 0)));
        Assert.True(station.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4))); // 4 cells / 2 outputs = 2 stacks (20 units) per good
        zone.Admit(station, piloted: false);

        var outBay = StationWants.RoleBays(station, BayRole.Products).Single();
        var oreKey = cache.RefOf<ItemData>(ore).Key;
        var gasKey = cache.RefOf<ItemData>(gas).Key;

        // Step 0.5s so ore starts mid-cycle (_working != null, _into = 0.5 < Cycle = 2.0).
        zone.Update(0.5f);
        // Now fill Ore to its full allocation (20 units -> Stall.Room on ore).
        var needOre = 20 - outBay.Count(oreKey);
        while (needOre > 0)
        {
            var chunk = Math.Min(needOre, 10);
            Assert.True(outBay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = chunk }));
            needOre -= chunk;
        }
        Assert.Equal(0, StationWants.Room(station, oreKey));

        // Step 10 seconds: Gas (_others) MUST advance and produce ~10 units (not permanently starved at 0!).
        for (var i = 0; i < 20; i++) zone.Update(0.5f);
        Assert.True(outBay.Count(gasKey) >= 8, $"Expected Gas to advance while Ore stalled mid-cycle, got {outBay.Count(gasKey)}.");

        // Scenario B (non-vacuous): Ore runs at 4 units/s (Cycle = 1, OutputCount = 4), Gas runs at 1 unit/s (Cycle = 1, OutputCount = 1).
        // When _preferOthers completes a 1.0s Gas cycle and then stalls on Gas Room inside a dt = 1.25s step,
        // ONLY the remaining 0.25s goes to Ore (owed = 4 * 0.25 = 1.0 => 1 unit, NOT buggy double-spent 1.25s => owed = 5.0 => 5 units!).
        var fastOre = new SimpleCommodityData { Name = "FastOre", Shape = Solid(1, 1), MaxStack = 50 };
        var fastGas = new SimpleCommodityData { Name = "FastGas", Shape = Solid(1, 1), MaxStack = 50 };
        var fastHybrid = new GearData
        {
            Name = "FastHybridRig", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        var fastCache = OpenCache("soul-p1-5-nonvacuous");
        fastCache.Upsert(stationHull);
        fastCache.Upsert(fastHybrid);
        fastCache.Upsert(prodBay);
        fastCache.Upsert(fastOre);
        fastCache.Upsert(fastGas);
        var fastField = new FieldKindData { Name = "FastBelt", CrossSection = 1f, GenerationWeight = 0f };
        fastField.Yields.Add(new FieldYield { Commodity = fastCache.RefOf(fastOre), Abundance = 1f });
        fastCache.Upsert(fastField);
        var fastAtmo = new AtmosphereData { Name = "FastAtmo" };
        fastAtmo.Yields.Add(new FieldYield { Commodity = fastCache.RefOf(fastGas), Abundance = 1f });
        fastCache.Upsert(typeof(AtmosphereData), fastAtmo, AtmosphereData.KeyOf(Deposits.GasGiantAtmosphere));
        fastCache.Upsert(typeof(RecipeData), new RecipeData { Output = fastCache.RefOf<ItemData>(fastOre), OutputCount = 4, Cycle = 1, Facility = fastCache.RefOf<ItemData>(fastHybrid) }, RecipeData.KeyOf(fastCache.RefOf<ItemData>(fastOre).Key));
        fastCache.Upsert(typeof(RecipeData), new RecipeData { Output = fastCache.RefOf<ItemData>(fastGas), OutputCount = 1, Cycle = 1, Facility = fastCache.RefOf<ItemData>(fastHybrid) }, RecipeData.KeyOf(fastCache.RefOf<ItemData>(fastGas).Key));
        var fSunOrbit = fastCache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var fSunKey = fastCache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(fSunOrbit), Mass = 1f }).Key;
        var fBeltOrbit = fastCache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(fSunOrbit), Distance = 150f }).Key;
        var fBeltKey = fastCache.Upsert(new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(fBeltOrbit), Kind = fastCache.RefOf(fastField),
            Asteroids = Enumerable.Range(0, 40).Select(i => MiningFixture.Rock(100f + 3f * i, (i * 0.6180339887f) % 1f, 0.5f)).ToArray()
        }).Key;
        var fGiantOrbit = fastCache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(fSunOrbit), Distance = 600f }).Key;
        var fGiantKey = fastCache.Upsert(new GasGiantData { Orbit = new CultRecordRef<OrbitData>(fGiantOrbit), Mass = 1f }).Key;
        fastCache.FlushAsync().Wait();

        var fastItems = new ItemManager(250u, fastCache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var fastZone = new Zone(fastItems, planetSettings, new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(fSunOrbit), new CultRecordRef<OrbitData>(fBeltOrbit), new CultRecordRef<OrbitData>(fGiantOrbit) },
            Planets = { new CultRecordRef<BodyData>(fSunKey), new CultRecordRef<BodyData>(fBeltKey), new CultRecordRef<BodyData>(fGiantKey) },
            Radius = 5000f, Mass = 10000f
        }, new GalaxyZone { Name = "FastMixZ" }, null);

        var stationB = new OrbitalEntity(fastItems, fastZone, Mint(fastCache, fastItems, stationHull, 1f), default, new EntitySettings());
        Assert.True(stationB.TryEquip(Mint(fastCache, fastItems, fastHybrid, 1f), new int2(0, 0)));
        Assert.True(stationB.TryEquip(Mint(fastCache, fastItems, prodBay, 1f), new int2(4, 4))); // 4 cells / 2 outputs = 2 stacks (100 units) per good
        fastZone.Admit(stationB, piloted: false);
        var outBayB = StationWants.RoleBays(stationB, BayRole.Products).Single();
        var fastOreKey = fastCache.RefOf<ItemData>(fastOre).Key;
        var fastGasKey = fastCache.RefOf<ItemData>(fastGas).Key;

        // Finish one 1.0s ore cycle so _preferOthers flips to true while both streams are idle.
        fastZone.Update(1.0f);
        var oreBefore = outBayB.Count(fastOreKey);
        // Fill FastGas to 99/100 (room for exactly 1 more 1.0s cycle before Gas stalls on Room).
        var needGas = 99 - outBayB.Count(fastGasKey);
        while (needGas > 0)
        {
            var chunk = Math.Min(needGas, 50);
            Assert.True(outBayB.TryStore(new SimpleCommodity { Data = fastCache.RefOf<ItemData>(fastGas), Quantity = chunk }));
            needGas -= chunk;
        }
        // Step 1.25s: 1.0s finishes Gas (100/100 -> Room), leaving ONLY 0.25s for Ore (owed = 4*0.25 = 1.0 => <= 2 units, never double-spent 5 units!).
        fastZone.Update(1.25f);
        Assert.Equal(100, outBayB.Count(fastGasKey));
        var oreDelta = outBayB.Count(fastOreKey) - oreBefore;
        Assert.InRange(oreDelta, 1, 2); // Buggy double-spend Work(1.25f) yields 5 units and fails here.
    }

    [Fact]
    public void Soul_P1_6_RetrofitFromDonorAndAllMatchingRolesEnforceRoleCount()
    {
        var cache = OpenCache("soul-p1-6-donor-count");
        var stationHull = new HullData
        {
            Name = "Works", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) } }
        };
        var shipHull = new HullData
        {
            Name = "Ship", HullType = HullType.Ship, Shape = Solid(8, 8), Durability = 50, Mass = 500,
            Hardpoints = { new HardpointData { Type = HardpointType.Energy, Position = new int2(1, 1), Shape = Solid(1, 1) } }
        };
        var workshop = new GearData
        {
            Name = "Workshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new WorkshopData { MaxQuality = 0.60f } }
        };
        var dockData = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(8, 8), Durability = 10 };
        var bayData = new CargoBayData { Name = "Bay", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var quadLaser = new GearData
        {
            Name = "QuadLaser", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "emitter", Count = 4 } }
        };
        var singleLaser = new GearData
        {
            Name = "SingleLaser", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "emitter", Count = 1 } }
        };
        var heavyQuadDonor = new GearData
        {
            Name = "HeavyQuadDonor", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "emitter", Count = 4 } }
        };
        cache.Upsert(stationHull);
        cache.Upsert(shipHull);
        cache.Upsert(workshop);
        cache.Upsert(dockData);
        cache.Upsert(bayData);
        cache.Upsert(quadLaser);
        cache.Upsert(singleLaser);
        cache.Upsert(heavyQuadDonor);
        cache.FlushAsync().Wait();

        var items = new ItemManager(26u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Z" }, null);

        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(station.TryEquip(Mint(cache, items, workshop, 1f), new int2(1, 1)));
        Assert.True(station.TryEquip(Mint(cache, items, dockData, 1f), new int2(4, 4)));
        zone.Admit(station, piloted: false);

        var ship = new Ship(items, zone, Mint(cache, items, shipHull, 0.8f), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, bayData, 1f), new int2(4, 4)));
        var target = Mint(cache, items, quadLaser, 0.8f, new RoleFill { Role = "emitter", Quality = 0.30f });
        Assert.True(ship.TryEquip(target, new int2(1, 1)));
        var cheapDonor = Mint(cache, items, singleLaser, 0.95f, new RoleFill { Role = "emitter", Quality = 0.95f });
        var validDonor = Mint(cache, items, heavyQuadDonor, 0.95f, new RoleFill { Role = "emitter", Quality = 0.95f });
        Assert.True(ship.CargoBays.Single().TryStore(cheapDonor, new int2(0, 0)));
        Assert.True(ship.CargoBays.Single().TryStore(validDonor, new int2(1, 0)));
        ship.SetParent(station);
        station.DockingBays[0].DockedShip = ship;

        // Count=1 donor cannot fill Count=4 role via either RetrofitFromDonor or RetrofitAllMatchingRoles.
        var singleRes = WorkshopCommands.RetrofitFromDonor(station, ship, target, "emitter", cheapDonor);
        Assert.False(singleRes.Succeeded);
        Assert.Equal(WorkshopRefusal.InsufficientParts, singleRes.Refusal);
        Assert.True(ship.CargoBays.Single().Cargo.ContainsKey(cheapDonor));

        var allRes = WorkshopCommands.RetrofitAllMatchingRoles(station, ship, target, cheapDonor);
        Assert.False(allRes.Succeeded);
        Assert.Equal(WorkshopRefusal.InsufficientParts, allRes.Refusal);
        Assert.True(ship.CargoBays.Single().Cargo.ContainsKey(cheapDonor));

        // Count=4 donor succeeds cleanly.
        var okRes = WorkshopCommands.RetrofitFromDonor(station, ship, target, "emitter", validDonor);
        Assert.True(okRes.Succeeded);
        Assert.False(ship.CargoBays.Single().Cargo.ContainsKey(validDonor));
    }

    [Fact]
    public void Soul_P2_8_P2_9_NestedCarrierDeathAndBulkyCommodityFootprintAllocation()
    {
        var cache = OpenCache("soul-p2-8-9");
        var stationHull = new HullData
        {
            Name = "OuterStation", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(1, 1) } }
        };
        var carrierHull = new HullData { Name = "MidCarrier", HullType = HullType.Ship, Shape = Solid(4, 4), Durability = 50, Mass = 1000 };
        var shuttleHull = new HullData { Name = "InnerShuttle", HullType = HullType.Ship, Shape = Solid(2, 2), Durability = 20, Mass = 200 };
        var dockData = new DockingBayData { Name = "Hangar", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(6, 6), Durability = 10 };
        var prodBay4 = new ProductBayData { Name = "Prod4", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), Durability = 10 };
        var fab = new GearData { Name = "Fab", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10, Behaviors = { new FacilityData() } };
        var bulkyPart = new CompoundCommodityData { Name = "BulkyEmitter", Shape = Solid(2, 2), Price = 100, MaxStack = 50 };
        var rawOre = new SimpleCommodityData { Name = "RawOre", Shape = Solid(1, 1), Price = 5, MaxStack = 50 };
        cache.Upsert(stationHull);
        cache.Upsert(carrierHull);
        cache.Upsert(shuttleHull);
        cache.Upsert(dockData);
        cache.Upsert(prodBay4);
        cache.Upsert(fab);
        cache.Upsert(bulkyPart);
        cache.Upsert(rawOre);
        var bulkyRecipe = new RecipeData
        {
            Output = cache.RefOf<ItemData>(bulkyPart), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(fab),
            Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(rawOre), Count = 1 } }
        };
        cache.Upsert(typeof(RecipeData), bulkyRecipe, RecipeData.KeyOf(bulkyRecipe.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(27u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "NestedZ" }, null);

        // P2 #9: Bulky 2x2 commodity (footprint = 4, MaxStack = 50) in 4-cell Products bay (1 slot) -> Allocation == 50 (1 stack), NOT 200.
        var fabStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var fabUnit = Mint(cache, items, fab, 1f);
        Tooling.Tool(cache, fabUnit, bulkyRecipe);
        Assert.True(fabStation.TryEquip(fabUnit, new int2(0, 0)));
        Assert.True(fabStation.TryEquip(Mint(cache, items, prodBay4, 1f), new int2(4, 4)));
        zone.Admit(fabStation, piloted: false);
        Assert.Equal(50, StationWants.Allocation(fabStation, cache.RefOf<ItemData>(bulkyPart).Key));

        // P2 #8: Outer station holds destroyed mid-carrier which holds surviving inner shuttle.
        // Killing outer station drops mid-carrier's loot, does NOT emit Undocked for destroyed mid-carrier,
        // and recursively ejects surviving inner shuttle into Zone.Entities with Undocked emitted.
        var outer = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(outer.TryEquip(Mint(cache, items, dockData, 1f), new int2(2, 2)));
        zone.Admit(outer, piloted: false);

        var mid = new Ship(items, zone, Mint(cache, items, carrierHull, 1f), new EntitySettings());
        Assert.True(mid.TryEquip(Mint(cache, items, dockData, 1f), new int2(1, 1)));
        var inner = new Ship(items, zone, Mint(cache, items, shuttleHull, 1f), new EntitySettings()) { IsPlayerShip = true };
        inner.SetParent(mid);
        mid.DockingBays[0].DockedShip = inner;

        mid.Hull.Durability = 0f; // mid-carrier is destroyed inside outer station
        Assert.True(mid.Hull.IsDestroyed);
        mid.SetParent(outer);
        outer.DockingBays[0].DockedShip = mid;

        var midUndocked = false;
        var innerUndocked = false;
        mid.Undocked.Subscribe(_ => midUndocked = true);
        inner.Undocked.Subscribe(_ => innerUndocked = true);

        outer.HeatstrokeDeath.OnNext(Unit.Default);

        Assert.False(midUndocked, "Destroyed docked carrier must not emit Undocked.");
        Assert.DoesNotContain(mid, zone.Entities);
        Assert.True(innerUndocked, "Surviving nested shuttle must emit Undocked when recursively ejected.");
        Assert.Contains(inner, zone.Entities);
        Assert.Null(inner.Parent);
        Assert.True(inner.Active);
    }

    // =========================================================================
    // Soul Round 2 Regression Tests (P1 #1-#4, P2 #5-#8)
    // =========================================================================

    [Fact]
    public void SoulR2_P1_1_LiveTierStarvationPostBlackoutRecoveryDescendingDrawAndBatteryDrain()
    {
        var cache = OpenCache("soulr2-p1-1-power");
        var stationHull = new HullData
        {
            Name = "BusStation", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        var smallReactor = new GearData
        {
            Name = "SmallReactor", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 50f, Max = 50f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var criticalDrain = new GearData
        {
            Name = "CriticalLoad", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 80f, Max = 80f }, PerSecond = true } }
        };
        var utilWorkshop = new GearData
        {
            Name = "UtilWorkshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 20f, Max = 20f }, PerSecond = true },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var utilSmelter = new GearData
        {
            Name = "UtilSmelter", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 20f, Max = 20f }, PerSecond = true },
                new FacilityData()
            }
        };
        // Valid descending EnergyDraw (Min=25 > Max=0 with Heat+Durability terms): live draw at optimal 280K/100% dur is 0!
        var descendingZeroDrawWs = new GearData
        {
            Name = "ZeroDrawWorkshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData
                {
                    EnergyDraw = new PerformanceStat
                    {
                        Min = 25f, Max = 0f,
                        Terms = { new StatTerm { Source = StatSource.Heat, Exponent = 1f }, new StatTerm { Source = StatSource.Durability, Exponent = 1f } }
                    },
                    PerSecond = true
                },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        // Non-EnergyDraw IPowerConsumer (Radiator) with Min=0 and Heat term: must STILL require power before tick 1!
        var radiatorWorkshop = new GearData
        {
            Name = "RadiatorWorkshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new RadiatorData
                {
                    Emissivity = new PerformanceStat { Min = 1f, Max = 1f },
                    PumpedHeat = new PerformanceStat { Min = 100f, Max = 100f },
                    WasteHeat = new PerformanceStat { Min = 1f, Max = 1f },
                    EnergyUsage = new PerformanceStat { Min = 0f, Max = 25f, Terms = { new StatTerm { Source = StatSource.Heat, Exponent = 1f } } }
                },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var battery = new GearData
        {
            Name = "BusCap", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 500f, Max = 500f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var bar = new SimpleCommodityData { Name = "Bar", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(smallReactor);
        cache.Upsert(criticalDrain);
        cache.Upsert(utilWorkshop);
        cache.Upsert(utilSmelter);
        cache.Upsert(descendingZeroDrawWs);
        cache.Upsert(radiatorWorkshop);
        cache.Upsert(battery);
        cache.Upsert(ingBay);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(bar);
        var recipe = new RecipeData
        {
            Output = cache.RefOf<ItemData>(bar), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(utilSmelter),
            Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } }
        };
        cache.Upsert(typeof(RecipeData), recipe, RecipeData.KeyOf(recipe.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(31u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "BusZone" }, null);

        // 1. Multi-unit priority-tier starvation (pre-tick-1 AND off-screen): 80W Critical consumer saturates 50W reactor
        // -> Utility workshop & smelter MUST be starved (false / 0 bars) even with default PowerSupply == 1f!
        var starvedStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var critItem = Mint(cache, items, criticalDrain, 1f);
        critItem.PowerTier = PowerTiers.Critical;
        var wsItem = Mint(cache, items, utilWorkshop, 1f);
        wsItem.PowerTier = PowerTiers.Utility;
        var smeltItem = Mint(cache, items, utilSmelter, 1f);
        smeltItem.PowerTier = PowerTiers.Utility;
        Tooling.Tool(cache, smeltItem, recipe);
        Assert.True(starvedStation.TryEquip(Mint(cache, items, smallReactor, 1f), new int2(3, 3)));
        Assert.True(starvedStation.TryEquip(critItem, new int2(4, 3)));
        Assert.True(starvedStation.TryEquip(wsItem, new int2(1, 1)));
        Assert.True(starvedStation.TryEquip(smeltItem, new int2(2, 1)));
        Assert.True(starvedStation.TryEquip(Mint(cache, items, ingBay, 1f), new int2(3, 5)));
        Assert.True(starvedStation.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 5)));
        Assert.True(StationWants.RoleBays(starvedStation, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(starvedStation, piloted: false);

        Assert.Null(WorkshopCommands.FindWorkshop(starvedStation));
        RegionClock.AdvanceInstalled(starvedStation, 60);
        Assert.Equal(0, StationWants.RoleBays(starvedStation, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key));

        // 2. Post-blackout recovery: step on-screen while reactor is disabled so PowerBus writes PowerSupply = 0f,
        // then disable critical load & re-enable reactor WITHOUT stepping again -> BOTH FindWorkshop & AdvanceInstalled recover immediately!
        var eqReactor = starvedStation.Equipment.Single(e => e.GetBehavior<Reactor>() != null);
        var eqCrit = starvedStation.Equipment.Single(e => ReferenceEquals(e.EquippableItem, critItem));
        var eqWs = starvedStation.Equipment.Single(e => ReferenceEquals(e.EquippableItem, wsItem));
        eqReactor.Enabled.Value = false;
        zone.Update(0.1f);
        Assert.Equal(0f, eqWs.PowerSupply, 4);
        Assert.Null(WorkshopCommands.FindWorkshop(starvedStation));

        eqCrit.Enabled.Value = false;
        eqReactor.Enabled.Value = true;
        Assert.NotNull(WorkshopCommands.FindWorkshop(starvedStation));
        RegionClock.AdvanceInstalled(starvedStation, 30);
        Assert.Equal(3, StationWants.RoleBays(starvedStation, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key));

        // 3. Descending zero-draw EnergyDraw (Min=25 > Max=0): live draw is 0 -> passes on reactorless station!
        var descStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(descStation.TryEquip(Mint(cache, items, descendingZeroDrawWs, 1f), new int2(1, 1)));
        zone.Admit(descStation, piloted: false);
        Assert.NotNull(WorkshopCommands.FindWorkshop(descStation));

        // 4. Non-EnergyDraw unticked IPowerConsumer (Radiator with Min=0 + Heat term) MUST still require power before tick 1!
        var radStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(radStation.TryEquip(Mint(cache, items, radiatorWorkshop, 1f), new int2(1, 1)));
        zone.Admit(radStation, piloted: false);
        Assert.Null(WorkshopCommands.FindWorkshop(radStation));

        // 5. Battery-only station:
        //    (a) On-screen final-drain tick grants positive PowerSupply while draining capacitor to 0 -> FindWorkshop matches bus grant!
        //    (b) Off-screen 0.001f capacitor charge drains to 0 and CANNOT power infinite spans (0 bars produced)!
        var batStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var batWs = Mint(cache, items, utilWorkshop, 1f);
        var batSmelt = Mint(cache, items, utilSmelter, 1f);
        Tooling.Tool(cache, batSmelt, recipe);
        Assert.True(batStation.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(batStation.TryEquip(batWs, new int2(1, 1)));
        Assert.True(batStation.TryEquip(batSmelt, new int2(2, 1)));
        Assert.True(batStation.TryEquip(Mint(cache, items, ingBay, 1f), new int2(3, 5)));
        Assert.True(batStation.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 5)));
        Assert.True(StationWants.RoleBays(batStation, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(batStation, piloted: false);
        var cap = batStation.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        // Step one tick first so Capacitor.Execute initializes Capacity = 500f, then charge to 1.0f.
        zone.Update(0.01f);
        Assert.Equal(500f, cap.Capacity, 2);
        // Set cap charge to 1.0f -> operational while charge > 1e-4f; after 0.1s drain empties cap to 0f -> offline immediately!
        cap.AddCharge(1.0f - cap.Charge);
        Assert.Equal(1.0f, cap.Charge, 4);
        Assert.NotNull(WorkshopCommands.FindWorkshop(batStation));
        zone.Update(0.1f);
        Assert.Equal(0f, cap.Charge, 4);
        Assert.Null(WorkshopCommands.FindWorkshop(batStation));

        // Now give residual 0.001f charge and run 600s off-screen -> drains cleanly to 0f (clearing unusable sub-cutoff dust),
        // leaving FindWorkshop null and producing 0 bars on both this span and subsequent spans!
        cap.AddCharge(0.001f);
        Assert.Equal(0.001f, cap.Charge, 5);
        RegionClock.AdvanceInstalled(batStation, 600);
        Assert.Equal(0f, cap.Charge, 6);
        Assert.Null(WorkshopCommands.FindWorkshop(batStation));
        Assert.Equal(0, StationWants.RoleBays(batStation, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key));
        RegionClock.AdvanceInstalled(batStation, 600);
        Assert.Equal(0f, cap.Charge, 6);
        Assert.Equal(0, StationWants.RoleBays(batStation, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key));
    }

    [Fact]
    public void SoulR2_P1_2_P1_3_P2_5_P2_6_RestoreMassZoneNullGrandchildrenNoTick1ShockAndPartialMergeConsolidate()
    {
        var cache = OpenCache("soulr2-restore");
        var carrierHull = new HullData { Name = "LightCarrier", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 500, SpecificHeat = 1f, Conductivity = 1f };
        var heavyShipHull = new HullData { Name = "HeavyBarge", HullType = HullType.Ship, Shape = Solid(4, 4), Durability = 50, Mass = 2000 }; // outweighs carrier!
        var shuttleHull = new HullData { Name = "Shuttle", HullType = HullType.Ship, Shape = Solid(2, 2), Durability = 20, Mass = 100 };
        var dockData = new DockingBayData { Name = "Hangar", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(6, 6), Durability = 10, Mass = 50 };
        var bay2x1 = new CargoBayData { Name = "TwinBay", Shape = Solid(1, 1), InteriorShape = Solid(2, 1), Durability = 10, Mass = 20 };
        var bay1x1 = new CargoBayData { Name = "SingleBay", Shape = Solid(1, 1), InteriorShape = Solid(1, 1), Durability = 10, Mass = 10 };
        var furnaceGear = new GearData
        {
            Name = "FurnaceUnit", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 1f,
            MinimumTemperature = 400f, OptimalTemperature = 600f, MaximumTemperature = 800f, PlateauWidth = 200f
        };
        var oreData = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var lootData = new SimpleCommodityData { Name = "Gold", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(carrierHull);
        cache.Upsert(heavyShipHull);
        cache.Upsert(shuttleHull);
        cache.Upsert(dockData);
        cache.Upsert(bay2x1);
        cache.Upsert(bay1x1);
        cache.Upsert(furnaceGear);
        cache.Upsert(oreData);
        cache.Upsert(lootData);
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s => { s.DeltaTempWearExponent = 0.005f; s.HeatRadiationMultiplier = 0f; });
        var items = new ItemManager(32u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "RZ" }, null);

        // 1. Heavy unassignable ship outweighing carrier (2000 > 500): host Mass MUST stay exact (never negative!),
        //    and when zone == null, detached ship is preserved on UnassignedDockedShips (never silently dropped!).
        var host = new OrbitalEntity(items, zone, Mint(cache, items, carrierHull, 1f), default, new EntitySettings());
        Assert.True(host.TryEquip(Mint(cache, items, dockData, 1f), new int2(1, 1)));
        Assert.True(host.TryEquip(Mint(cache, items, furnaceGear, 1f), new int2(4, 4)));
        for (var x = 0; x < 8; x++)
            for (var y = 0; y < 8; y++)
                host.Temperature[x, y] = 600f;

        var heavy = new Ship(items, zone, Mint(cache, items, heavyShipHull, 1f), new EntitySettings()) { Name = "Heavy" };
        Assert.True(heavy.TryEquip(Mint(cache, items, dockData, 1f), new int2(1, 1)));
        Assert.True(heavy.DockingBays[0].TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(lootData), Quantity = 5 }));
        var grandchild = new Ship(items, zone, Mint(cache, items, shuttleHull, 1f), new EntitySettings()) { Name = "Grandchild", IsPlayerShip = true };
        grandchild.SetParent(heavy);
        heavy.DockingBays[0].DockedShip = grandchild;
        heavy.Hull.Durability = 0f; // destroyed nested carrier!
        heavy.SetParent(host);
        host.DockingBays[0].DockedShip = heavy;

        var pack = EntitySerializer.Pack(host);
        pack.DockingBays[0] = (new int2(99, 99), pack.DockingBays[0].item); // force docking bay 0 to fail

        // Unpack with zone == null: heavy is preserved on UnassignedDockedShips, host.Mass == 500 (not -1500!).
        var unpackedNoZone = EntitySerializer.Unpack(items, null, EntitySerializer.Copy(pack));
        Assert.Equal(carrierHull.Mass, unpackedNoZone.Mass, 4);
        Assert.Empty(unpackedNoZone.Children);
        var preservedHeavy = Assert.Single(unpackedNoZone.UnassignedDockedShips);
        Assert.Equal(heavy.Hull.Lot, preservedHeavy.Hull.Lot);

        // Unpack with zone != null + Admit: destroyed heavy drops its loot AND recursively ejects surviving grandchild!
        var unpackedWithZone = EntitySerializer.Unpack(items, zone, EntitySerializer.Copy(pack));
        Assert.Equal(carrierHull.Mass, unpackedWithZone.Mass, 4);
        Assert.DoesNotContain(zone.Entities.OfType<Ship>(), s => s.Hull.Lot == grandchild.Hull.Lot); // no premature Zone mutation!
        unpackedWithZone.Position = float3(100f, 0f, -50f);
        zone.Admit(unpackedWithZone, piloted: false);

        Assert.Empty(unpackedWithZone.UnassignedDockedShips);
        Assert.Contains(zone.FloatingItems, f => f.Item.Data.Key.Equals(cache.RefOf<ItemData>(lootData).Key));
        var rescuedGrandchild = zone.Entities.OfType<Ship>().SingleOrDefault(s => s.Hull.Lot == grandchild.Hull.Lot);
        Assert.NotNull(rescuedGrandchild);
        Assert.Null(rescuedGrandchild.Parent);
        Assert.True(rescuedGrandchild.Active);
        Assert.Equal(100f, rescuedGrandchild.Position.x, 3);
        Assert.Equal(-50f, rescuedGrandchild.Position.z, 3);
        Assert.Equal(rescuedGrandchild.RideHeight(new float2(100f, -50f)), rescuedGrandchild.Position.y, 3);

        // 2. P2 #5: Tick 1 after save/load of 600 K FurnaceUnit must produce ZERO phantom deltaTemp Wear shock!
        var restoredFurnace = unpackedWithZone.Equipment.Single(e => items.GetData(e.EquippableItem).Name == "FurnaceUnit");
        zone.Update(0.05f);
        Assert.Equal(0f, restoredFurnace.Wear, 6);

        // 3. P2 #6a & #6b: RestoreStack partial merge does NOT duplicate units, and Consolidate BEFORE SpillOrphaned
        //    frees cells occupied by unconsolidated fragments so orphaned items fit instead of dropping!
        var stMerge = new OrbitalEntity(items, zone, Mint(cache, items, carrierHull, 1f), default, new EntitySettings());
        Assert.True(stMerge.TryEquip(Mint(cache, items, bay2x1, 1f), new int2(1, 1)));
        Assert.True(stMerge.TryEquip(Mint(cache, items, bay1x1, 1f), new int2(3, 1)));
        var oreKey = cache.RefOf<ItemData>(oreData).Key;
        var mergePack = EntitySerializer.Pack(stMerge);
        // Bay 0 (surviving 2x1): cell (0,0) has Ore x 40, cell (1,0) has Ore x 40 (consolidates to 1 cell of 80, freeing 1 empty cell!)
        // AND add an oversize Ore x 150 at (0,0) after existing Ore x 40 -> first(100) merges 60 into (0,0), leaves 40 -> total must stay 40+40+150=230 (not 230+60=290!).
        // Test both separately so counts are crystal clear:
        // (a) Partial merge conservation: Bay 0 (2x1) has Ore x 40 at (0,0) + oversize Ore x 150 at (0,0). Total saved = 190 (fits in 2 cells = 200!).
        var pmPack = EntitySerializer.Copy(mergePack);
        pmPack.CargoContents[0] = new (int2, ItemInstance)[]
        {
            (new int2(0, 0), new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 40 }),
            (new int2(0, 0), new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 150 })
        };
        var pmRestored = EntitySerializer.Unpack(items, zone, pmPack);
        Assert.Equal(190, pmRestored.CargoBays[0].Count(oreKey)); // 40 + 150 = 190 exact (zero duplication!)

        // (b) Consolidate before SpillOrphaned: Bay 0 (surviving 2x1) holds two Ore x 40 fragments at (0,0) and (1,0);
        //     Bay 1 (failed 1x1) holds Gold x 10 (different item, needs an empty cell). Consolidating Bay 0 BEFORE
        //     SpillOrphaned merges Ore into 1 cell (80) and frees (1,0) so Gold x 10 survives!
        var consPack = EntitySerializer.Copy(mergePack);
        consPack.CargoContents[0] = new (int2, ItemInstance)[]
        {
            (new int2(0, 0), new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 40 }),
            (new int2(1, 0), new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 40 })
        };
        consPack.CargoContents[1] = new (int2, ItemInstance)[]
        {
            (new int2(0, 0), new SimpleCommodity { Data = cache.RefOf<ItemData>(lootData), Quantity = 10 })
        };
        consPack.CargoBays[1] = (new int2(99, 99), consPack.CargoBays[1].item);
        var consRestored = EntitySerializer.Unpack(items, zone, consPack);
        Assert.Single(consRestored.CargoBays);
        Assert.Equal(80, consRestored.CargoBays[0].Count(oreKey));
        Assert.Equal(10, consRestored.CargoBays[0].Count(cache.RefOf<ItemData>(lootData).Key));
    }

    [Fact]
    public void SoulR2_P1_4_MixedFacilityYieldsRoomThrottledDtReturnsUnspentOnStalledOthersAndAlternatesLargeDt()
    {
        var cache = OpenCache("soulr2-p1-4-mixed");
        var stationHull = new HullData
        {
            Name = "MixYard", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2) } }
        };
        var hybrid = new GearData
        {
            Name = "Hybrid", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 10 };
        var gas = new SimpleCommodityData { Name = "Gas", Shape = Solid(1, 1), MaxStack = 10 };
        cache.Upsert(stationHull);
        cache.Upsert(hybrid);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(gas);

        var field = new FieldKindData { Name = "Belt", CrossSection = 1f, GenerationWeight = 0f };
        field.Yields.Add(new FieldYield { Commodity = cache.RefOf(ore), Abundance = 1f });
        cache.Upsert(field);
        var atmo = new AtmosphereData { Name = "Atmo" };
        atmo.Yields.Add(new FieldYield { Commodity = cache.RefOf(gas), Abundance = 1f });
        cache.Upsert(typeof(AtmosphereData), atmo, AtmosphereData.KeyOf(Deposits.GasGiantAtmosphere));

        // Ore: Cycle = 2s -> 4 units (2/s). Gas: Cycle = 1s -> 1 unit (1/s).
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(ore), OutputCount = 4, Cycle = 2, Facility = cache.RefOf<ItemData>(hybrid) }, RecipeData.KeyOf(cache.RefOf<ItemData>(ore).Key));
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(gas), OutputCount = 1, Cycle = 1, Facility = cache.RefOf<ItemData>(hybrid) }, RecipeData.KeyOf(cache.RefOf<ItemData>(gas).Key));

        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sunKey = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltKey = cache.Upsert(new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit), Kind = cache.RefOf(field),
            Asteroids = Enumerable.Range(0, 40).Select(i => MiningFixture.Rock(100f + 3f * i, (i * 0.6180339887f) % 1f, 1.0f)).ToArray()
        }).Key;
        var giantOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 600f }).Key;
        var giantKey = cache.Upsert(new GasGiantData { Orbit = new CultRecordRef<OrbitData>(giantOrbit), Mass = 1f }).Key;
        cache.FlushAsync().Wait();

        var planetSettings = MiningFixture.PlanetSettings();
        planetSettings.ChunkCompositionVariance = 0f;
        var items = new ItemManager(33u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, planetSettings, new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit), new CultRecordRef<OrbitData>(giantOrbit) },
            Planets = { new CultRecordRef<BodyData>(sunKey), new CultRecordRef<BodyData>(beltKey), new CultRecordRef<BodyData>(giantKey) },
            Radius = 5000f, Mass = 10000f
        }, new GalaxyZone { Name = "MixR2" }, null);

        var oreKey = cache.RefOf<ItemData>(ore).Key;
        var gasKey = cache.RefOf<ItemData>(gas).Key;

        // 1. Large single dt = 9.0s must alternate Ore (2s) and Gas (1s) cycles cleanly (3 Ore cycles = 6s + 3 Gas cycles = 3s = 9s),
        //    rather than letting one stream hog the whole 9.0s!
        var altStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(altStation.TryEquip(Mint(cache, items, hybrid, 1f), new int2(0, 0)));
        Assert.True(altStation.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4))); // 20 cap per good
        zone.Admit(altStation, piloted: false);
        zone.Update(9.0f);
        var altBay = StationWants.RoleBays(altStation, BayRole.Products).Single();
        Assert.Equal(3, altBay.Count(gasKey));
        Assert.InRange(altBay.Count(oreKey), 10, 14);
        zone.Remove(altStation);

        // 2. Room-throttled Work (Ore has only 1 unit of room left = 0.5s out of dt = 3.5s) MUST yield remaining 3.0s to Gas!
        var zone2 = new Zone(items, planetSettings, new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit), new CultRecordRef<OrbitData>(giantOrbit) },
            Planets = { new CultRecordRef<BodyData>(sunKey), new CultRecordRef<BodyData>(beltKey), new CultRecordRef<BodyData>(giantKey) },
            Radius = 5000f, Mass = 10000f
        }, new GalaxyZone { Name = "MixR2b" }, null);
        var throttleStation = new OrbitalEntity(items, zone2, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(throttleStation.TryEquip(Mint(cache, items, hybrid, 1f), new int2(0, 0)));
        Assert.True(throttleStation.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        var tBay = StationWants.RoleBays(throttleStation, BayRole.Products).Single();
        Assert.True(tBay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 10 }));
        Assert.True(tBay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 9 })); // 19/20 -> room=1 (0.5s max)
        zone2.Admit(throttleStation, piloted: false);
        zone2.Update(3.5f);
        Assert.True(tBay.Count(gasKey) >= 2, $"Expected room-throttled Work remainder (~3.0s) to yield to Gas, got {tBay.Count(gasKey)}.");
        Assert.Empty(zone2.FloatingItems);

        // 3. Ore cycle finishes in 2.0s inside dt = 4.0s while Gas is stalled (20/20 Room) -> returns remaining 2.0s to Ore (second cycle = ~8 total)!
        var zone3 = new Zone(items, planetSettings, new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit), new CultRecordRef<OrbitData>(giantOrbit) },
            Planets = { new CultRecordRef<BodyData>(sunKey), new CultRecordRef<BodyData>(beltKey), new CultRecordRef<BodyData>(giantKey) },
            Radius = 5000f, Mass = 10000f
        }, new GalaxyZone { Name = "MixR2c" }, null);
        var retStation = new OrbitalEntity(items, zone3, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(retStation.TryEquip(Mint(cache, items, hybrid, 1f), new int2(0, 0)));
        Assert.True(retStation.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        var rBay = StationWants.RoleBays(retStation, BayRole.Products).Single();
        Assert.True(rBay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(gas), Quantity = 10 }));
        Assert.True(rBay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(gas), Quantity = 10 })); // Gas full -> Stall.Room
        zone3.Admit(retStation, piloted: false);
        zone3.Update(4.0f);
        Assert.InRange(rBay.Count(oreKey), 7, 9); // 2 full 2.0s cycles (4*2=8 units), NOT dropped to 1 cycle (4 units)!
    }

    [Fact]
    public void SoulR2_P2_8_RetrofitDonorRefusalPrecedenceAligned()
    {
        var cache = OpenCache("soulr2-p2-8-precedence");
        var stationHull = new HullData
        {
            Name = "Works", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) } }
        };
        var shipHull = new HullData
        {
            Name = "Ship", HullType = HullType.Ship, Shape = Solid(8, 8), Durability = 50, Mass = 500,
            Hardpoints = { new HardpointData { Type = HardpointType.Energy, Position = new int2(1, 1), Shape = Solid(1, 1) } }
        };
        var workshop = new GearData
        {
            Name = "Workshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new WorkshopData { MaxQuality = 0.60f } }
        };
        var dockData = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(8, 8), Durability = 10 };
        var bayData = new CargoBayData { Name = "Bay", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var targetDual = new GearData
        {
            Name = "TargetDual", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "emitter", Count = 4 }, new ItemRole { Name = "casing", Count = 1 } }
        };
        var donorDual = new GearData
        {
            Name = "DonorDual", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "emitter", Count = 1 }, new ItemRole { Name = "casing", Count = 1 } }
        };
        cache.Upsert(stationHull);
        cache.Upsert(shipHull);
        cache.Upsert(workshop);
        cache.Upsert(dockData);
        cache.Upsert(bayData);
        cache.Upsert(targetDual);
        cache.Upsert(donorDual);
        cache.FlushAsync().Wait();

        var items = new ItemManager(34u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Z" }, null);

        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(station.TryEquip(Mint(cache, items, workshop, 1f), new int2(1, 1)));
        Assert.True(station.TryEquip(Mint(cache, items, dockData, 1f), new int2(4, 4)));
        zone.Admit(station, piloted: false);

        var ship = new Ship(items, zone, Mint(cache, items, shipHull, 0.8f), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, bayData, 1f), new int2(4, 4)));
        // Target: bottleneck emitter=0.30 (Count=4), casing=0.70 (Count=1) => EffectiveQuality=0.30.
        var target = Mint(cache, items, targetDual, 0.90f,
            new RoleFill { Role = "emitter", Quality = 0.30f },
            new RoleFill { Role = "casing", Quality = 0.70f });
        Assert.True(ship.TryEquip(target, new int2(1, 1)));

        // Case A: Single shared role with BOTH donorCount < requiredCount AND non-improving quality (0.20 <= 0.30):
        // RetrofitFromDonor and RetrofitAllMatchingRoles BOTH agree on InsufficientParts!
        var lowCountDonor = Mint(cache, items, donorDual, 0.90f,
            new RoleFill { Role = "emitter", Quality = 0.20f },
            new RoleFill { Role = "casing", Quality = 0.60f });
        Assert.True(ship.CargoBays.Single().TryStore(lowCountDonor, new int2(0, 0)));
        ship.SetParent(station);
        station.DockingBays[0].DockedShip = ship;

        var resSingle = WorkshopCommands.RetrofitFromDonor(station, ship, target, "emitter", lowCountDonor);
        var resAll = WorkshopCommands.RetrofitAllMatchingRoles(station, ship, target, lowCountDonor);
        Assert.Equal(WorkshopRefusal.InsufficientParts, resSingle.Refusal);
        Assert.Equal(WorkshopRefusal.InsufficientParts, resAll.Refusal);

        // Case B: Multi-role bottleneck at 0.60-capped workshop: donor has improving bottleneck emitter=0.95 (blocked by Count 1 < 4)
        // AND slightly improving non-bottleneck casing=0.72 (eligible, but reassembling at 0.60 lowers EffectiveQuality!).
        // RetrofitAllMatchingRoles surfaces InsufficientParts instead of misleading NoImprovement.
        var bottleneckDonor = Mint(cache, items, donorDual, 0.95f,
            new RoleFill { Role = "emitter", Quality = 0.95f },
            new RoleFill { Role = "casing", Quality = 0.72f });
        Assert.True(ship.CargoBays.Single().TryStore(bottleneckDonor, new int2(1, 0)));
        var resBottleneck = WorkshopCommands.RetrofitAllMatchingRoles(station, ship, target, bottleneckDonor);
        Assert.False(resBottleneck.Succeeded);
        Assert.Equal(WorkshopRefusal.InsufficientParts, resBottleneck.Refusal);
    }

    // =========================================================================
    // Soul Round 3 Regression Tests (P1 #1-#2, P2 #3-#5)
    // =========================================================================

    [Fact]
    public void SoulR3_P1_1_OffScreenBatteryConservesEnergyAcrossTiersAndDrainsUnderPartialDeficit()
    {
        var cache = OpenCache("soulr3-p1-1-battery");
        var stationHull = new HullData
        {
            Name = "BatOutpost", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        var facHigh = new GearData
        {
            Name = "HighFac", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 0.01f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 10f, Max = 10f }, PerSecond = true },
                new FacilityData()
            }
        };
        var facUtil = new GearData
        {
            Name = "UtilFac", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 1f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 90f, Max = 90f }, PerSecond = true },
                new FacilityData()
            }
        };
        var fac100 = new GearData
        {
            Name = "HeavyFac", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 1f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 100f, Max = 100f }, PerSecond = true },
                new FacilityData()
            }
        };
        var utilNonFac = new GearData
        {
            Name = "UtilLoad", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 90f, Max = 90f }, PerSecond = true } }
        };
        var reactor10 = new GearData
        {
            Name = "TinyReactor", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 10f, Max = 10f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var battery = new GearData
        {
            Name = "Cap100", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 500f, Max = 500f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var barA = new SimpleCommodityData { Name = "BarA", Shape = Solid(1, 1), MaxStack = 100 };
        var barB = new SimpleCommodityData { Name = "BarB", Shape = Solid(1, 1), MaxStack = 100 };
        var barC = new SimpleCommodityData { Name = "BarC", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(facHigh);
        cache.Upsert(facUtil);
        cache.Upsert(fac100);
        cache.Upsert(utilNonFac);
        cache.Upsert(reactor10);
        cache.Upsert(battery);
        cache.Upsert(ingBay);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(barA);
        cache.Upsert(barB);
        cache.Upsert(barC);
        var recA = new RecipeData { Output = cache.RefOf<ItemData>(barA), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(facHigh), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recB = new RecipeData { Output = cache.RefOf<ItemData>(barB), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(facUtil), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recC = new RecipeData { Output = cache.RefOf<ItemData>(barC), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(fac100), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        cache.Upsert(typeof(RecipeData), recA, RecipeData.KeyOf(recA.Output.Key));
        cache.Upsert(typeof(RecipeData), recB, RecipeData.KeyOf(recB.Output.Key));
        cache.Upsert(typeof(RecipeData), recC, RecipeData.KeyOf(recC.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(41u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "BatZ" }, null);

        // Case A: Multi-tier energy conservation — 0W gen, 100 J cap, High 10W Facility A (Cycle=10s) + Utility 90W Facility B (Cycle=10s).
        // Total bus deficit = 100 W -> BOTH run for exactly 1.0s (Progress == 1.0, 0 bars completed, cap drained to 0 J; NEVER 190 J!).
        var stA = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var unitA = Mint(cache, items, facHigh, 1f); unitA.PowerTier = PowerTiers.High; Tooling.Tool(cache, unitA, recA);
        var unitB = Mint(cache, items, facUtil, 1f); unitB.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, unitB, recB);
        Assert.True(stA.TryEquip(unitA, new int2(1, 1)));
        Assert.True(stA.TryEquip(unitB, new int2(2, 1)));
        Assert.True(stA.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stA.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stA.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stA, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stA, piloted: false);
        var capA = stA.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        zone.Update(0.01f); // initialize cap.Capacity = 500
        capA.AddCharge(100f - capA.Charge);
        Assert.Equal(100f, capA.Charge, 3);

        RegionClock.AdvanceInstalled(stA, 10.0);
        Assert.Equal(0f, capA.Charge, 4);
        Assert.Equal(0, StationWants.RoleBays(stA, BayRole.Products).Single().Count(cache.RefOf<ItemData>(barA).Key));
        Assert.Equal(0, StationWants.RoleBays(stA, BayRole.Products).Single().Count(cache.RefOf<ItemData>(barB).Key));
        // Utility cuts off at capCutoff(Utility) = (10 + 1e-4*90)/30 = 0.33363 J (t = 0.99666 s), handing the final tick's
        // 0.3336 J exclusively to High (t = 1.0300 s), conserving exact 10*1.0300 + 90*0.99666 = 100.000 J (NEVER 190 J!).
        Assert.Equal(1.0300, unitA.Run.Progress, 3);
        Assert.Equal(0.9967, unitB.Run.Progress, 3);
        Assert.Equal(100.0, 10.0 * unitA.Run.Progress + 90.0 * unitB.Run.Progress, 2);

        // Case B: Partial reactor deficit — 10W reactor + 100 J cap + 100W Utility Facility (90W bus deficit).
        // AdvanceInstalled(60.0) MUST drain all 100 J from the capacitor (not leave 100 J untouched!).
        var stB = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var unitC = Mint(cache, items, fac100, 1f); unitC.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, unitC, recC);
        Assert.True(stB.TryEquip(unitC, new int2(1, 1)));
        Assert.True(stB.TryEquip(Mint(cache, items, reactor10, 1f), new int2(3, 2)));
        Assert.True(stB.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stB.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stB.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stB, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stB, piloted: false);
        var capB = stB.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        zone.Update(0.01f);
        capB.AddCharge(100f - capB.Charge);

        RegionClock.AdvanceInstalled(stB, 60.0);
        Assert.Equal(0f, capB.Charge, 4);

        // Case C: Early-wear energy conservation — High facility (10W) wears out early at 900K while 90W non-facility stays active:
        // AdvanceInstalled(0.5) drains exact (10W * wearLimit + 90W * 0.5s), neither under-draining (5 J) nor charging for a broken facility (50 J)!
        var stC = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var wearUnit = Mint(cache, items, facHigh, 0.5f); wearUnit.PowerTier = PowerTiers.High; wearUnit.Durability = 1.0f; Tooling.Tool(cache, wearUnit, recA);
        var nonFac = Mint(cache, items, utilNonFac, 1f); nonFac.PowerTier = PowerTiers.Utility;
        Assert.True(stC.TryEquip(wearUnit, new int2(1, 1)));
        Assert.True(stC.TryEquip(nonFac, new int2(2, 2)));
        Assert.True(stC.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stC.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stC.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stC, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stC, piloted: false);
        var capC = stC.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        var eqWear = stC.Equipment.Single(e => ReferenceEquals(e.EquippableItem, wearUnit));
        zone.Update(0.01f);
        capC.AddCharge(100f - capC.Charge);
        stC.Temperature[1, 1] = 750f; // hot outside plateau (still thermally online) so wearUnit wears out at exact 0.1 s
        var wearRateC = eqWear.SteadyThermalWearRate();
        Assert.True(wearRateC > 1f, $"Expected strong thermal wear rate, got {wearRateC}");
        wearUnit.Durability = 0.01f + wearRateC * 0.1f; // exact 0.1s above IsDestroyed (0.01f)
        Assert.False(wearUnit.IsDestroyed);
        var expectedRemaining = (float) (100.0 - (10.0 * 0.1 + 90.0 * 0.5)); // 54.0 J

        RegionClock.AdvanceInstalled(stC, 0.5);
        Assert.True(wearUnit.IsDestroyed);
        Assert.Equal(expectedRemaining, capC.Charge, 2);
    }

    [Fact]
    public void SoulR3_P1_2_P2_3_EmptyCapacitorNoBypassDimensionalBatteryAndPureShieldRate()
    {
        var cache = OpenCache("soulr3-p1-2-operational");
        var stationHull = new HullData
        {
            Name = "OpStation", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Shield, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        var reactor20 = new GearData
        {
            Name = "Reactor20", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 20f, Max = 20f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var reactor150 = new GearData
        {
            Name = "Reactor150", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 150f, Max = 150f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var workshop20 = new GearData
        {
            Name = "Workshop20", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 20f, Max = 20f }, PerSecond = true },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var crit100 = new GearData
        {
            Name = "Crit100", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 100f, Max = 100f }, PerSecond = true } }
        };
        var fastShield = new GearData
        {
            Name = "FastShield", Hardpoint = HardpointType.Shield, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ShieldData
                {
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    EnergyUsage = new PerformanceStat { Min = 1f, Max = 1f },
                    Capacity = new PerformanceStat { Min = 100f, Max = 100f },
                    RefillDuration = new PerformanceStat { Min = 0.5f, Max = 0.5f }, // 100 / 0.5 = 200 W in High tier!
                    RestoreDuration = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var battery = new GearData
        {
            Name = "Cap", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 200f, Max = 200f } } }
        };
        cache.Upsert(stationHull);
        cache.Upsert(reactor20);
        cache.Upsert(reactor150);
        cache.Upsert(workshop20);
        cache.Upsert(crit100);
        cache.Upsert(fastShield);
        cache.Upsert(battery);
        cache.FlushAsync().Wait();

        var items = new ItemManager(42u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "OpZ" }, null);

        // Case A (P1 #2): Reactor (20W) + intact empty Capacitor (0 J) + Utility Workshop (20W).
        // Tick 1 sets TotalGrant > 0 and workshop.PowerSupply == 1f while cap.Charge stays 0f.
        // Disabling Reactor MUST immediately return FindWorkshop == null (no empty-capacitor stale-PowerBus bypass!).
        var stA = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(stA.TryEquip(Mint(cache, items, reactor20, 1f), new int2(3, 2)));
        Assert.True(stA.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stA.TryEquip(Mint(cache, items, workshop20, 1f), new int2(1, 1)));
        zone.Admit(stA, piloted: false);
        zone.Update(0.1f);
        var capA = stA.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        var eqReactorA = stA.Equipment.Single(e => e.GetBehavior<Reactor>() != null);
        Assert.Equal(0f, capA.Charge, 5);
        Assert.True(stA.PowerBus.TotalGrant > 0f);
        Assert.NotNull(WorkshopCommands.FindWorkshop(stA));

        eqReactorA.Enabled.Value = false;
        Assert.Null(WorkshopCommands.FindWorkshop(stA));

        // Case B (P2 #3a dimensional check): 0W gen, 100W Critical load, 20W Utility Workshop, 50 J Capacitor.
        // 50 J powers the whole bus for 0.416s -> FindWorkshop MUST return non-null (not fail 0 + 50 <= 100!).
        var stB = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var critItem = Mint(cache, items, crit100, 1f); critItem.PowerTier = PowerTiers.Critical;
        Assert.True(stB.TryEquip(critItem, new int2(3, 2)));
        Assert.True(stB.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stB.TryEquip(Mint(cache, items, workshop20, 1f), new int2(1, 1)));
        zone.Admit(stB, piloted: false);
        zone.Update(0.01f); // initialize cap.Capacity
        var capB = stB.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capB.AddCharge(50f);
        Assert.NotNull(WorkshopCommands.FindWorkshop(stB));

        // Case C (P2 #3b pure Shield rate with cooldown < 1s): High-tier Shield (Capacity=100, RefillDuration=0.5s => 200W)
        // on a 150W reactor starves Utility Workshop (FindWorkshop == null) WITHOUT mutating shield.ReserveCapacity (remains 0f before tick 1)!
        var stC = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(stC.TryEquip(Mint(cache, items, reactor150, 1f), new int2(3, 2)));
        Assert.True(stC.TryEquip(Mint(cache, items, fastShield, 1f), new int2(2, 1)));
        Assert.True(stC.TryEquip(Mint(cache, items, workshop20, 1f), new int2(1, 1)));
        zone.Admit(stC, piloted: false);
        var shield = stC.Equipment.Single(e => e.GetBehavior<Shield>() != null).GetBehavior<Shield>();
        Assert.Equal(0f, shield.ReserveCapacity, 5);
        Assert.Null(WorkshopCommands.FindWorkshop(stC));
        Assert.Equal(0f, shield.ReserveCapacity, 5); // pure read: did NOT mutate InputCapacitor!

        // Case D: Once Shield's reserve fills on-screen (ReserveCharge == Capacity), it draws 0 W so Workshop comes online!
        for (var tick = 0; tick < 20; tick++) zone.Update(0.1f);
        Assert.True(shield.ReserveCharge >= 99.9f);
        Assert.NotNull(WorkshopCommands.FindWorkshop(stC));
    }

    [Fact]
    public void SoulR3_P2_4_P2_5_MixedFacilityUnblocksOthersOnRoomThrottledMineAndScatterPlacesEjectedAtHost()
    {
        var cache = OpenCache("soulr3-p2-4-5");
        var stationHull = new HullData
        {
            Name = "MixSmelter", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2) } }
        };
        var hybrid = new GearData
        {
            Name = "MineSkimmer", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new FacilityData() }
        };
        // 2-cell ProductBay with 2 raw outputs (Ore MaxStack=3, Gas MaxStack=100) -> StationWants.Allocation(Ore) = 3, Allocation(Gas) = 100.
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(2, 1), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 3 };
        var gas = new SimpleCommodityData { Name = "Gas", Shape = Solid(1, 1), MaxStack = 100 };
        var carrierHull = new HullData { Name = "Carrier", HullType = HullType.Ship, Shape = Solid(6, 6), Durability = 50, Mass = 1000 };
        var scoutHull = new HullData { Name = "Scout", HullType = HullType.Ship, Shape = Solid(2, 2), Durability = 20, Mass = 200 };
        var dockData = new DockingBayData { Name = "Berth", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(4, 4), Durability = 10, Mass = 50 };
        cache.Upsert(stationHull);
        cache.Upsert(hybrid);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(gas);
        cache.Upsert(carrierHull);
        cache.Upsert(scoutHull);
        cache.Upsert(dockData);

        var field = new FieldKindData { Name = "Belt", CrossSection = 1f, GenerationWeight = 0f };
        field.Yields.Add(new FieldYield { Commodity = cache.RefOf(ore), Abundance = 1f });
        cache.Upsert(field);
        var atmo = new AtmosphereData { Name = "GasGiant" };
        atmo.Yields.Add(new FieldYield { Commodity = cache.RefOf(gas), Abundance = 1f });
        cache.Upsert(typeof(AtmosphereData), atmo, AtmosphereData.KeyOf(Deposits.GasGiantAtmosphere));

        // Raw Ore (Cycle=4s, OutputCount=4 -> 1/s, room=3 < 4 forces roomThrottled) + raw volatile Gas (Upkeep = 2 Ore, Cycle=1s, OutputCount=1).
        // Because Gas has Inputs=[] and RoleInputs=[], Recipes.IsRaw is true -> Tooling.IsRawDesign is true -> Tooling.RunList
        // yields BOTH [Ore, Gas], splitting into _ores=[Ore] and _others=[Gas] through 100% public production APIs.
        cache.Upsert(typeof(RecipeData), new RecipeData { Output = cache.RefOf<ItemData>(ore), OutputCount = 4, Cycle = 4, Facility = cache.RefOf<ItemData>(hybrid) }, RecipeData.KeyOf(cache.RefOf<ItemData>(ore).Key));
        cache.Upsert(typeof(RecipeData), new RecipeData
        {
            Output = cache.RefOf<ItemData>(gas), OutputCount = 1, Cycle = 1, Facility = cache.RefOf<ItemData>(hybrid),
            Upkeep = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 2 } }
        }, RecipeData.KeyOf(cache.RefOf<ItemData>(gas).Key));

        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sunKey = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltKey = cache.Upsert(new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit), Kind = cache.RefOf(field),
            Asteroids = Enumerable.Range(0, 40).Select(i => MiningFixture.Rock(100f + 3f * i, (i * 0.6180339887f) % 1f, 1.0f)).ToArray()
        }).Key;
        var giantOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 400f }).Key;
        var giantKey = cache.Upsert(new GasGiantData { Orbit = new CultRecordRef<OrbitData>(giantOrbit), Mass = 10f }).Key;
        var stationOrbit = cache.Upsert(new OrbitData { FixedPosition = new float2(320f, -180f) }).Key;
        cache.FlushAsync().Wait();

        var planetSettings = MiningFixture.PlanetSettings();
        planetSettings.ChunkCompositionVariance = 0f;
        var items = new ItemManager(43u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });

        // P2 #4: Prime _preferOthers = true by completing one 4s Ore cycle in two 2s ticks (never room-throttled since 2 < 2.999),
        // then clear bay to 0 Ore / 0 Gas and step dt = 10f:
        //   guard 0: Advance(10) runs Gas first -> Stall.Inputs (0 Ore < 2 Ore) -> otherBlocked = true, remaining = 10
        //   guard 1: Work(10) mines Ore, hits roomThrottled at ~3s -> deposits >= 2 Ore -> MUST reset otherBlocked = false!
        //   guard 2+: Advance consumes freshly mined Ore and produces >= 2 Gas in the SAME tick (without the fix, Gas == 0!).
        var mixPack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit), new CultRecordRef<OrbitData>(giantOrbit) },
            Planets = { new CultRecordRef<BodyData>(sunKey), new CultRecordRef<BodyData>(beltKey), new CultRecordRef<BodyData>(giantKey) },
            Radius = 5000f, Mass = 10000f
        };
        var mixZone = new Zone(items, planetSettings, mixPack, new GalaxyZone { Name = "MixR3" }, null);
        var st = new OrbitalEntity(items, mixZone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(st.TryEquip(Mint(cache, items, hybrid, 1f), new int2(0, 0)));
        Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        mixZone.Admit(st, piloted: false);
        var bay = StationWants.RoleBays(st, BayRole.Products).Single();
        void ClearBay() { foreach (var stack in bay.Cargo.Keys.ToArray()) bay.Remove(stack); }

        mixZone.Update(2f);
        ClearBay();
        mixZone.Update(2f); // completes the 4s Ore cycle with 0 remaining -> sets _preferOthers = true!
        ClearBay();
        Assert.Equal(0, bay.Count(cache.RefOf<ItemData>(ore).Key));
        Assert.Equal(0, bay.Count(cache.RefOf<ItemData>(gas).Key));

        mixZone.Update(10f);
        var gasProduced = bay.Count(cache.RefOf<ItemData>(gas).Key);
        Assert.True(gasProduced >= 2, $"Expected >= 2 Gas produced in the same 10s tick after room-throttled Work unblocks _others, got {gasProduced}.");

        // P2 #5a: Origin-packed non-player carrier scatter runs BEFORE Admit/ReleasePendingEjected.
        var tmpZone = new Zone(items, planetSettings, new ZonePack { Radius = 5000f }, new GalaxyZone { Name = "Tmp" }, null);
        var carrier = new Ship(items, tmpZone, Mint(cache, items, carrierHull, 1f), new EntitySettings()) { Name = "NpcCarrier", IsPlayerShip = false, Position = float3.zero };
        Assert.True(carrier.TryEquip(Mint(cache, items, dockData, 1f), new int2(1, 1)));
        var scout = new Ship(items, tmpZone, Mint(cache, items, scoutHull, 1f), new EntitySettings()) { Name = "DockedScout", IsPlayerShip = true };
        scout.SetParent(carrier);
        carrier.DockingBays[0].DockedShip = scout;
        var carrierPack = EntitySerializer.Pack(carrier);
        carrierPack.DockingBays[0] = (new int2(99, 99), carrierPack.DockingBays[0].item); // force ejection on restore

        var scatterPack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit) },
            Planets = { new CultRecordRef<BodyData>(sunKey) },
            Entities = new List<EntityPack> { carrierPack },
            Radius = 4000f, Mass = 10000f
        };
        var scatterZone = new Zone(items, planetSettings, scatterPack, new GalaxyZone { Name = "ScatterZ" }, null);
        var scatteredCarrier = scatterZone.Entities.OfType<Ship>().Single(s => s.Name == "NpcCarrier");
        var ejectedScout = scatterZone.Entities.OfType<Ship>().Single(s => s.Name == "DockedScout");
        Assert.True(lengthsq(scatteredCarrier.Position.xz) > 10f, "Expected origin-packed NPC carrier to scatter.");
        Assert.Equal(scatteredCarrier.Position.x, ejectedScout.Position.x, 3);
        Assert.Equal(scatteredCarrier.Position.z, ejectedScout.Position.z, 3);
        Assert.Equal(ejectedScout.RideHeight(scatteredCarrier.Position.xz), ejectedScout.Position.y, 3);

        // P2 #5b: OrbitalEntity unpacked with zone == null resolves its orbit position on Admit so ejected ships appear at the station's orbit, not (0,0,0).
        var orbZonePack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(stationOrbit) },
            Planets = { new CultRecordRef<BodyData>(sunKey) },
            Radius = 4000f, Mass = 10000f
        };
        var orbZone = new Zone(items, planetSettings, orbZonePack, new GalaxyZone { Name = "OrbZ" }, null);
        var orbStation = new OrbitalEntity(items, orbZone, Mint(cache, items, stationHull, 1f), stationOrbit, new EntitySettings()) { Name = "OrbitBase" };
        Assert.True(orbStation.TryEquip(Mint(cache, items, dockData, 1f), new int2(3, 3)));
        var orbScout = new Ship(items, orbZone, Mint(cache, items, scoutHull, 1f), new EntitySettings()) { Name = "OrbScout", IsPlayerShip = true };
        orbScout.SetParent(orbStation);
        orbStation.DockingBays[0].DockedShip = orbScout;
        var orbPack = EntitySerializer.Pack(orbStation);
        orbPack.DockingBays[0] = (new int2(99, 99), orbPack.DockingBays[0].item);

        var unpackedOrb = (OrbitalEntity) EntitySerializer.Unpack(items, null, orbPack);
        Assert.Equal(float3.zero, unpackedOrb.Position);
        unpackedOrb.Zone = orbZone;
        orbZone.Admit(unpackedOrb, piloted: false);
        var ejectedOrbScout = orbZone.Entities.OfType<Ship>().Single(s => s.Name == "OrbScout");
        Assert.Equal(320f, unpackedOrb.Position.x, 3);
        Assert.Equal(-180f, unpackedOrb.Position.z, 3);
        Assert.Equal(320f, ejectedOrbScout.Position.x, 3);
        Assert.Equal(-180f, ejectedOrbScout.Position.z, 3);
        Assert.Equal(ejectedOrbScout.RideHeight(new float2(320f, -180f)), ejectedOrbScout.Position.y, 3);
    }

    [Fact]
    public void SoulR4_P1_1_NonFacilityShipUntouchedAndSoleWearFailingFacilityStopsDraining()
    {
        var cache = OpenCache("soulr4-p1-1-wear-ship");
        var shipHull = new HullData { Name = "ColdShip", HullType = HullType.Ship, Shape = Solid(6, 6), Durability = 100, Mass = 500 };
        var stationHull = new HullData
        {
            Name = "WearBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints = { new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(2, 2) } }
        };
        var load100 = new GearData
        {
            Name = "Load100", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 100f, Max = 100f }, PerSecond = true } }
        };
        var fac100 = new GearData
        {
            Name = "Fac100", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 0.01f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 100f, Max = 100f }, PerSecond = true },
                new FacilityData()
            }
        };
        var battery = new GearData
        {
            Name = "Cap1000", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 1000f, Max = 1000f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var bar = new SimpleCommodityData { Name = "Bar", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(shipHull);
        cache.Upsert(stationHull);
        cache.Upsert(load100);
        cache.Upsert(fac100);
        cache.Upsert(battery);
        cache.Upsert(ingBay);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(bar);
        var rec = new RecipeData { Output = cache.RefOf<ItemData>(bar), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(fac100), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        cache.Upsert(typeof(RecipeData), rec, RecipeData.KeyOf(rec.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(44u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ColdZ" }, null);

        // Case A: Cold-zone ship with zero Facility/Habitation MUST NOT have its bus capacitors drained by AdvanceInstalled!
        var ship = new Ship(items, zone, Mint(cache, items, shipHull, 1f), new EntitySettings()) { Name = "ParkedHauler", IsPlayerShip = true };
        Assert.True(ship.TryEquip(Mint(cache, items, load100, 1f), new int2(1, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, battery, 1f), new int2(2, 2)));
        zone.Admit(ship, piloted: false);
        var shipCap = ship.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        zone.Update(0.01f); // initialize cap.Capacity = 1000
        shipCap.AddCharge(200f - shipCap.Charge);
        Assert.Equal(200f, shipCap.Charge, 3);

        RegionClock.AdvanceInstalled(ship, 60.0);
        Assert.Equal(200f, shipCap.Charge, 4);

        // Case B: Station whose sole consumer is a 100W Facility dying from wear at exactly 0.1s (10 J consumed)
        // MUST drain only 10 J (leaving 990 J), never wiping all 1000 J after the sole consumer breaks!
        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var unit = Mint(cache, items, fac100, 0.5f); Tooling.Tool(cache, unit, rec);
        Assert.True(station.TryEquip(unit, new int2(1, 1)));
        Assert.True(station.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(station.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(station.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(station, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(station, piloted: false);
        var stCap = station.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        var eqUnit = station.Equipment.Single(e => ReferenceEquals(e.EquippableItem, unit));
        zone.Update(0.01f);
        stCap.AddCharge(1000f - stCap.Charge);
        station.Temperature[1, 1] = 750f; // outside thermal plateau (still online) so SteadyThermalWearRate > 0
        var wearRate = eqUnit.SteadyThermalWearRate();
        Assert.True(wearRate > 1f, $"Expected strong thermal wear rate, got {wearRate}");
        unit.Durability = 0.01f + wearRate * 0.1f; // exact 0.1s above IsDestroyed (0.01f)
        Assert.False(unit.IsDestroyed);

        RegionClock.AdvanceInstalled(station, 60.0);
        Assert.True(unit.IsDestroyed);
        Assert.NotNull(unit.Run);
        Assert.Equal(0.1, unit.Run.Progress, 3);
        Assert.Equal(990f, stCap.Charge, 2);
    }

    [Fact]
    public void SoulR4_P1_2_UnpackedShieldAndWeaponDoNotBrickOffScreenFacilityOrDrainCapacitor()
    {
        var cache = OpenCache("soulr4-p1-2-transient-buffers");
        var stationHull = new HullData
        {
            Name = "DefenseBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Shield, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        var reactor150 = new GearData
        {
            Name = "Reactor150", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 150f, Max = 150f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var fastShield = new GearData
        {
            Name = "FastShield", Hardpoint = HardpointType.Shield, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ShieldData
                {
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    EnergyUsage = new PerformanceStat { Min = 1f, Max = 1f },
                    Capacity = new PerformanceStat { Min = 100f, Max = 100f },
                    RefillDuration = new PerformanceStat { Min = 0.5f, Max = 0.5f }, // 200W High tier when empty
                    RestoreDuration = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var defenseGun = new GearData
        {
            Name = "DefenseGun", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new InstantWeaponData
                {
                    Energy = new PerformanceStat { Min = 100f, Max = 100f },
                    Cooldown = new PerformanceStat { Min = 0.5f, Max = 0.5f }, // 200W Low tier when empty
                    Count = new PerformanceStat { Min = 1f, Max = 1f },
                    Damage = new PerformanceStat { Min = 10f, Max = 10f },
                    Range = new PerformanceStat { Min = 100f, Max = 100f }
                }
            }
        };
        var fac20 = new GearData
        {
            Name = "Fac20", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 20f, Max = 20f }, PerSecond = true },
                new FacilityData()
            }
        };
        var battery = new GearData
        {
            Name = "Cap500", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 500f, Max = 500f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var bar = new SimpleCommodityData { Name = "Bar", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(reactor150);
        cache.Upsert(fastShield);
        cache.Upsert(defenseGun);
        cache.Upsert(fac20);
        cache.Upsert(battery);
        cache.Upsert(ingBay);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(bar);
        var rec = new RecipeData { Output = cache.RefOf<ItemData>(bar), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(fac20), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        cache.Upsert(typeof(RecipeData), rec, RecipeData.KeyOf(rec.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(45u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "DefZ" }, null);

        var st = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var unit = Mint(cache, items, fac20, 1f); unit.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, unit, rec);
        Assert.True(st.TryEquip(unit, new int2(1, 1)));
        Assert.True(st.TryEquip(Mint(cache, items, fastShield, 1f), new int2(2, 1)));
        Assert.True(st.TryEquip(Mint(cache, items, defenseGun, 1f), new int2(3, 1)));
        Assert.True(st.TryEquip(Mint(cache, items, reactor150, 1f), new int2(3, 2)));
        Assert.True(st.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(st.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(st, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 50 }));
        zone.Admit(st, piloted: false);

        // Initialize bus capacitor capacity without filling Shield/Weapon buffers (emulating unpacked/cold-zone state).
        var cap = st.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        var shield = st.Equipment.Single(e => e.GetBehavior<Shield>() != null).GetBehavior<Shield>();
        cap.Execute(0.01f);
        cap.AddCharge(500f);
        Assert.Equal(0f, shield.ReserveCharge, 5);
        Assert.Equal(500f, cap.Charge, 3);

        // Two 60s off-screen spans MUST keep cap at 500 J and run Utility Facility for all 120s (12 bars).
        RegionClock.AdvanceInstalled(st, 60.0);
        Assert.Equal(500f, cap.Charge, 3);
        Assert.Equal(6, StationWants.RoleBays(st, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key));

        RegionClock.AdvanceInstalled(st, 60.0);
        Assert.Equal(500f, cap.Charge, 3);
        Assert.Equal(12, StationWants.RoleBays(st, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key));
    }

    [Fact]
    public void SoulR4_P1_3_P2_4_P2_5_BatteryPriorityTierBufferCapAndDoubleDeficitPrecision()
    {
        var cache = OpenCache("soulr4-p1-3-p2-4-5");
        var stationHull = new HullData
        {
            Name = "BusBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Shield, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        var crit100 = new GearData
        {
            Name = "Crit100", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 100f, Max = 100f }, PerSecond = true } }
        };
        var high1000 = new GearData
        {
            Name = "High1000", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 1000f, Max = 1000f }, PerSecond = true } }
        };
        var reactor150 = new GearData
        {
            Name = "Reactor150", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 150f, Max = 150f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var reactor1000 = new GearData
        {
            Name = "Reactor1000", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 1000f, Max = 1000f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var workshop20 = new GearData
        {
            Name = "Workshop20", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 20f, Max = 20f }, PerSecond = true },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var tinyFac = new GearData
        {
            Name = "TinyFac", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 1e-5f, Max = 1e-5f }, PerSecond = true },
                new FacilityData()
            }
        };
        var fastShield = new GearData
        {
            Name = "FastShield", Hardpoint = HardpointType.Shield, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ShieldData
                {
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    EnergyUsage = new PerformanceStat { Min = 1f, Max = 1f },
                    Capacity = new PerformanceStat { Min = 100f, Max = 100f },
                    RefillDuration = new PerformanceStat { Min = 0.5f, Max = 0.5f }, // 200W full rate
                    RestoreDuration = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var battery = new GearData
        {
            Name = "Cap500", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 500f, Max = 500f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var bar = new SimpleCommodityData { Name = "Bar", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(crit100);
        cache.Upsert(high1000);
        cache.Upsert(reactor150);
        cache.Upsert(reactor1000);
        cache.Upsert(workshop20);
        cache.Upsert(tinyFac);
        cache.Upsert(fastShield);
        cache.Upsert(battery);
        cache.Upsert(ingBay);
        cache.Upsert(prodBay);
        cache.Upsert(ore);
        cache.Upsert(bar);
        var rec = new RecipeData { Output = cache.RefOf<ItemData>(bar), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(tinyFac), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        cache.Upsert(typeof(RecipeData), rec, RecipeData.KeyOf(rec.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(46u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "PrioZ" }, null);

        // Case A (P1 #3): 0W gen, 100W Critical (3.333 J/tick), 20W Utility Workshop:
        //   - At 1.0 J cap (< 3.333 J/tick): Critical eats all 1.0 J -> FindWorkshop MUST be null!
        //   - After draining 4.005 J down to PowerBus.DrainEvenly's 0.005 J residual -> workshop.PowerSupply == 0f -> FindWorkshop MUST be null!
        //   - At 50 J cap (> 3.333 J/tick): FindWorkshop MUST be non-null!
        var stA = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var critItem = Mint(cache, items, crit100, 1f); critItem.PowerTier = PowerTiers.Critical;
        Assert.True(stA.TryEquip(critItem, new int2(3, 2)));
        Assert.True(stA.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stA.TryEquip(Mint(cache, items, workshop20, 1f), new int2(1, 1)));
        zone.Admit(stA, piloted: false);
        var capA = stA.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        var wsA = stA.Equipment.Single(e => e.GetBehavior<Workshop>() != null);
        capA.Execute(0.01f);
        capA.AddCharge(1.0f);
        Assert.Null(WorkshopCommands.FindWorkshop(stA));

        capA.AddCharge(4.005f - capA.Charge);
        zone.Update(SimClock.GameStep); // drains 4.0 J -> 0.005 J residual below DrainEvenly 0.01f cutoff
        zone.Update(SimClock.GameStep); // Critical takes all 0.005 J -> wsA.PowerSupply == 0f
        Assert.True(capA.Charge > 1e-4f && capA.Charge < 0.01f);
        Assert.Equal(0f, wsA.PowerSupply, 5);
        Assert.Null(WorkshopCommands.FindWorkshop(stA));

        capA.AddCharge(50f - capA.Charge);
        Assert.NotNull(WorkshopCommands.FindWorkshop(stA));

        // Case B (P2 #4): 150W Reactor, High-tier fastShield (Capacity=100, 200W rate) at 99.9 J (only 0.1 J = 3 W missing over GameStep),
        // Utility Workshop (20W) -> LiveConsumerRate caps shield at 3 W (< 150 W), so FindWorkshop MUST be non-null!
        var stB = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(stB.TryEquip(Mint(cache, items, reactor150, 1f), new int2(3, 2)));
        Assert.True(stB.TryEquip(Mint(cache, items, fastShield, 1f), new int2(2, 1)));
        Assert.True(stB.TryEquip(Mint(cache, items, workshop20, 1f), new int2(1, 1)));
        zone.Admit(stB, piloted: false);
        var shieldB = stB.Equipment.Single(e => e.GetBehavior<Shield>() != null).GetBehavior<Shield>();
        for (var t = 0; t < 25; t++) zone.Update(0.1f); // fill shield to 100 J
        Assert.Equal(100f, shieldB.ReserveCharge, 3);
        shieldB.TakeHit(DamageType.Thermal, 0.1f); // ReserveCharge = 99.9 J -> 0.1 J missing = 3 W over GameStep
        Assert.Equal(99.9f, shieldB.ReserveCharge, 3);
        Assert.NotNull(WorkshopCommands.FindWorkshop(stB));

        // Case C (P2 #5): 1000W Reactor + 1000W High load + 1e-5W Utility Facility + 500 J Capacitor.
        // Float32 would cancel 1000f + 1e-5f - 1000f to 0f; double precision MUST power the facility for the full 60s (6 bars)!
        var stC = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var highItem = Mint(cache, items, high1000, 1f); highItem.PowerTier = PowerTiers.High;
        var tinyUnit = Mint(cache, items, tinyFac, 1f); tinyUnit.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, tinyUnit, rec);
        Assert.True(stC.TryEquip(Mint(cache, items, reactor1000, 1f), new int2(3, 2)));
        Assert.True(stC.TryEquip(highItem, new int2(3, 1)));
        Assert.True(stC.TryEquip(tinyUnit, new int2(1, 1)));
        Assert.True(stC.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stC.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stC.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stC, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stC, piloted: false);
        var capC = stC.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capC.Execute(0.01f);
        capC.AddCharge(500f);

        RegionClock.AdvanceInstalled(stC, 60.0);
        Assert.Equal(6, StationWants.RoleBays(stC, BayRole.Products).Single().Count(cache.RefOf<ItemData>(bar).Key));
    }

    [Fact]
    public void SoulR5_P1_1_PiecewiseWearDeathClearsHigherTierDemandWithoutCliffOrCascadeLoss()
    {
        var cache = OpenCache("soulr5-p1-1-piecewise");
        var stationHull = new HullData
        {
            Name = "CascadeBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(3, 1), Shape = Solid(1, 1) }
            }
        };
        GearData MakeFac(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 0.01f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true },
                new FacilityData()
            }
        };
        var facA100 = MakeFac("FacA100", 100f);
        var facB20 = MakeFac("FacB20", 20f);
        var facB200 = MakeFac("FacB200", 200f);
        var facLow100 = MakeFac("FacLow100", 100f);
        var reactor100 = new GearData
        {
            Name = "Reactor100", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 100f, Max = 100f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        var battery = new GearData
        {
            Name = "Cap5000", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 5000f, Max = 5000f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var barA = new SimpleCommodityData { Name = "BarA", Shape = Solid(1, 1), MaxStack = 100 };
        var barB = new SimpleCommodityData { Name = "BarB", Shape = Solid(1, 1), MaxStack = 100 };
        var barB200 = new SimpleCommodityData { Name = "BarB200", Shape = Solid(1, 1), MaxStack = 100 };
        var barLow = new SimpleCommodityData { Name = "BarLow", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(facA100); cache.Upsert(facB20); cache.Upsert(facB200); cache.Upsert(facLow100);
        cache.Upsert(reactor100); cache.Upsert(battery); cache.Upsert(ingBay); cache.Upsert(prodBay);
        cache.Upsert(ore); cache.Upsert(barA); cache.Upsert(barB); cache.Upsert(barB200); cache.Upsert(barLow);
        var recA = new RecipeData { Output = cache.RefOf<ItemData>(barA), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facA100), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recB = new RecipeData { Output = cache.RefOf<ItemData>(barB), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facB20), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recB200 = new RecipeData { Output = cache.RefOf<ItemData>(barB200), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facB200), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recLow = new RecipeData { Output = cache.RefOf<ItemData>(barLow), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facLow100), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        cache.Upsert(typeof(RecipeData), recA, RecipeData.KeyOf(recA.Output.Key));
        cache.Upsert(typeof(RecipeData), recB, RecipeData.KeyOf(recB.Output.Key));
        cache.Upsert(typeof(RecipeData), recB200, RecipeData.KeyOf(recB200.Output.Key));
        cache.Upsert(typeof(RecipeData), recLow, RecipeData.KeyOf(recLow.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(47u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "CascZ" }, null);

        (OrbitalEntity st, EquippableItem uA, EquippableItem uB, Capacitor cap) BuildTwoTier(GearData bDesign, RecipeData bRec, float initialCap)
        {
            var st = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
            var uA = Mint(cache, items, facA100, 0.5f); uA.PowerTier = PowerTiers.High; Tooling.Tool(cache, uA, recA);
            var uB = Mint(cache, items, bDesign, 1f); uB.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uB, bRec);
            Assert.True(st.TryEquip(uA, new int2(1, 1)));
            Assert.True(st.TryEquip(uB, new int2(2, 1)));
            Assert.True(st.TryEquip(Mint(cache, items, reactor100, 1f), new int2(3, 2)));
            Assert.True(st.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
            Assert.True(st.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
            Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
            Assert.True(StationWants.RoleBays(st, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
            zone.Admit(st, piloted: false);
            var cap = st.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
            cap.Execute(0.01f);
            if (initialCap > 0f) cap.AddCharge(initialCap);
            st.Temperature[1, 1] = 750f; // hot outside plateau -> wears out in exact 10.0s
            var eqA = st.Equipment.Single(e => ReferenceEquals(e.EquippableItem, uA));
            uA.Durability = 0.01f + eqA.SteadyThermalWearRate() * 10.0f;
            return (st, uA, uB, cap);
        }

        // Case A (Cap = 0 J): A dies at 10s, releasing 100W Reactor so B runs [10, 60] = 50.0s (matches split 10 + 50!).
        var (st0, uA0, uB0, cap0) = BuildTwoTier(facB20, recB, 0f);
        RegionClock.AdvanceInstalled(st0, 60.0);
        Assert.True(uA0.IsDestroyed);
        Assert.Equal(10.0, uA0.Run.Progress, 2);
        Assert.Equal(50.0, uB0.Run.Progress, 2);

        // Case B (Cap = 100 J): Battery exhausts at 5s; A dies at 10s; B runs [0, 5] U [10, 60] = 55.0s!
        var (st100, uA100, uB100, cap100) = BuildTwoTier(facB20, recB, 100f);
        RegionClock.AdvanceInstalled(st100, 60.0);
        Assert.True(uA100.IsDestroyed);
        Assert.Equal(10.0, uA100.Run.Progress, 2);
        Assert.Equal(55.0, uB100.Run.Progress, 2);
        Assert.Equal(0f, cap100.Charge, 3);

        // Case C (Cap = 200.0 J vs 200.0001 J): ZERO cliff at exact breakpoint exhaustion before surplus interval!
        var (st200, uA200, uB200, cap200) = BuildTwoTier(facB20, recB, 200.0f);
        RegionClock.AdvanceInstalled(st200, 60.0);
        Assert.True(uA200.IsDestroyed);
        Assert.Equal(60.0, uB200.Run.Progress, 2);
        Assert.Equal(0f, cap200.Charge, 3);

        var (st200p, uA200p, uB200p, cap200p) = BuildTwoTier(facB20, recB, 200.0001f);
        RegionClock.AdvanceInstalled(st200p, 60.0);
        Assert.True(uA200p.IsDestroyed);
        Assert.Equal(60.0, uB200p.Run.Progress, 2);
        Assert.True(cap200p.Charge <= 0.001f);

        // Case D (B = 200W > 100W Reactor, Cap = 2500 J): [0, 10] drains 2000 J & kills A; [10, 15] drains 500 J;
        // [15, 60] stays powered on 100W Reactor (grant ratio 0.5 > 1e-4) -> B runs full 60.0s!
        var (st2500, uA2500, uB2500, cap2500) = BuildTwoTier(facB200, recB200, 2500f);
        RegionClock.AdvanceInstalled(st2500, 60.0);
        Assert.True(uA2500.IsDestroyed);
        Assert.Equal(60.0, uB2500.Run.Progress, 2);
        Assert.Equal(0f, cap2500.Charge, 3);

        // Case E (Multi-wearing cascade): High A (100W, 10s), Low B (100W, 20s), Utility C (20W, healthy), 100W Reactor + 1000 J Cap:
        // Battery exhausts at 8.333s; A dies at 10s; B resumes [10, 21.667] (total 20s) and dies; C runs [0, 8.333] U [21.667, 60] = 46.667s!
        var stCasc = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var cA = Mint(cache, items, facA100, 0.5f); cA.PowerTier = PowerTiers.High; Tooling.Tool(cache, cA, recA);
        var cB = Mint(cache, items, facLow100, 0.5f); cB.PowerTier = PowerTiers.Low; Tooling.Tool(cache, cB, recLow);
        var cC = Mint(cache, items, facB20, 1f); cC.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, cC, recB);
        Assert.True(stCasc.TryEquip(cA, new int2(1, 1)));
        Assert.True(stCasc.TryEquip(cB, new int2(2, 1)));
        Assert.True(stCasc.TryEquip(cC, new int2(3, 1)));
        Assert.True(stCasc.TryEquip(Mint(cache, items, reactor100, 1f), new int2(3, 2)));
        Assert.True(stCasc.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stCasc.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stCasc.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stCasc, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stCasc, piloted: false);
        var capCasc = stCasc.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capCasc.Execute(0.01f);
        capCasc.AddCharge(1000f);
        stCasc.Temperature[1, 1] = 750f;
        stCasc.Temperature[2, 1] = 750f;
        var eqCA = stCasc.Equipment.Single(e => ReferenceEquals(e.EquippableItem, cA));
        var eqCB = stCasc.Equipment.Single(e => ReferenceEquals(e.EquippableItem, cB));
        cA.Durability = 0.01f + eqCA.SteadyThermalWearRate() * 10.0f;
        cB.Durability = 0.01f + eqCB.SteadyThermalWearRate() * 20.0f;

        RegionClock.AdvanceInstalled(stCasc, 60.0);
        Assert.True(cA.IsDestroyed);
        Assert.True(cB.IsDestroyed);
        Assert.Equal(10.0, cA.Run.Progress, 2);
        Assert.Equal(20.0, cB.Run.Progress, 2);
        // Utility cuts off at capCutoff(Utility)=3.3334 J (t=8.3056 s), Low runs to 8.3389 s before A dies at 10 s,
        // B finishes at 21.6611 s, and C runs [0, 8.3056] U [21.6611, 60] = 46.6445 s (split-span invariant!).
        Assert.Equal(46.6445, cC.Run.Progress, 2);
        Assert.Equal(0f, capCasc.Charge, 2);
    }

    [Fact]
    public void SoulR5_P2_2_3_4_5_GrantRatioParityStarvedBillingAutoWeaponClampAndIsDestroyedThreshold()
    {
        var cache = OpenCache("soulr5-p2-2-3-4-5");
        var stationHull = new HullData
        {
            Name = "ParityBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        GearData MakeReactor(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = watts, Max = watts },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        GearData MakeLoad(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true } }
        };
        GearData MakeFac(string name, float watts, float resilience = 1f) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = resilience,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true },
                new FacilityData()
            }
        };
        var reactorTrickle = MakeReactor("Reactor100_001", 100.001f);
        var reactorTiny = MakeReactor("ReactorTiny", 5e-7f);
        var reactor150 = MakeReactor("Reactor150", 150f);
        var crit100 = MakeLoad("Crit100", 100f);
        var ws100 = new GearData
        {
            Name = "Ws100", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 100f, Max = 100f }, PerSecond = true },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var ws20 = new GearData
        {
            Name = "Ws20", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 20f, Max = 20f }, PerSecond = true },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var autoGun = new GearData
        {
            Name = "HeatShrinkAuto", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new AutoWeaponData
                {
                    // Drops from 100 J (at perf=1) down toward 50 J (when heated), while cooldown=0.25s => 200..400 W!
                    Energy = new PerformanceStat { Min = 50f, Max = 100f, Terms = { new StatTerm { Source = StatSource.Heat, Exponent = 1f } } },
                    Cooldown = new PerformanceStat { Min = 0.25f, Max = 0.25f },
                    Count = new PerformanceStat { Min = 1f, Max = 1f },
                    Damage = new PerformanceStat { Min = 10f, Max = 10f },
                    Range = new PerformanceStat { Min = 100f, Max = 100f }
                }
            }
        };
        var facTiny = MakeFac("FacTiny", 5e-7f);
        var facCrit100 = MakeFac("FacCrit100", 100f);
        var facUtil1000 = MakeFac("FacUtil1000", 1000f);
        var facSlowWear = MakeFac("FacSlowWear", 10f, resilience: 1000f);
        var battery = new GearData
        {
            Name = "Cap", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 500f, Max = 500f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var bar1 = new SimpleCommodityData { Name = "Bar1", Shape = Solid(1, 1), MaxStack = 100 };
        var bar2 = new SimpleCommodityData { Name = "Bar2", Shape = Solid(1, 1), MaxStack = 100 };
        var bar3 = new SimpleCommodityData { Name = "Bar3", Shape = Solid(1, 1), MaxStack = 100 };
        var bar4 = new SimpleCommodityData { Name = "Bar4", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull);
        cache.Upsert(reactorTrickle); cache.Upsert(reactorTiny); cache.Upsert(reactor150);
        cache.Upsert(crit100); cache.Upsert(ws100); cache.Upsert(ws20); cache.Upsert(autoGun);
        cache.Upsert(facTiny); cache.Upsert(facCrit100); cache.Upsert(facUtil1000); cache.Upsert(facSlowWear);
        cache.Upsert(battery); cache.Upsert(ingBay); cache.Upsert(prodBay);
        cache.Upsert(ore); cache.Upsert(bar1); cache.Upsert(bar2); cache.Upsert(bar3); cache.Upsert(bar4);
        var recTiny = new RecipeData { Output = cache.RefOf<ItemData>(bar1), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facTiny), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recCrit = new RecipeData { Output = cache.RefOf<ItemData>(bar2), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facCrit100), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recUtil = new RecipeData { Output = cache.RefOf<ItemData>(bar3), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facUtil1000), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recSlow = new RecipeData { Output = cache.RefOf<ItemData>(bar4), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facSlowWear), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        cache.Upsert(typeof(RecipeData), recTiny, RecipeData.KeyOf(recTiny.Output.Key));
        cache.Upsert(typeof(RecipeData), recCrit, RecipeData.KeyOf(recCrit.Output.Key));
        cache.Upsert(typeof(RecipeData), recUtil, RecipeData.KeyOf(recUtil.Output.Key));
        cache.Upsert(typeof(RecipeData), recSlow, RecipeData.KeyOf(recSlow.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(48u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ParZ" }, null);

        // Case A1 (P2 #2 battery grant-ratio <= 1e-4f): 0W gen, 100W Critical, 100W Utility Workshop, Cap = 3.3335 J -> PowerSupply = 5e-5f -> null!
        var stA1 = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var c1 = Mint(cache, items, crit100, 1f); c1.PowerTier = PowerTiers.Critical;
        Assert.True(stA1.TryEquip(c1, new int2(3, 2)));
        Assert.True(stA1.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stA1.TryEquip(Mint(cache, items, ws100, 1f), new int2(1, 1)));
        zone.Admit(stA1, piloted: false);
        var capA1 = stA1.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capA1.Execute(0.01f);
        capA1.AddCharge(3.3335f);
        Assert.Null(WorkshopCommands.FindWorkshop(stA1));

        // Case A2 (P2 #2 reactor trickle <= 1e-4f): 100.001W Reactor, 100W Critical, 100W Utility Workshop -> PowerSupply = 1e-5f -> null!
        var stA2 = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var c2 = Mint(cache, items, crit100, 1f); c2.PowerTier = PowerTiers.Critical;
        Assert.True(stA2.TryEquip(Mint(cache, items, reactorTrickle, 1f), new int2(3, 1)));
        Assert.True(stA2.TryEquip(c2, new int2(3, 2)));
        Assert.True(stA2.TryEquip(Mint(cache, items, ws100, 1f), new int2(1, 1)));
        zone.Admit(stA2, piloted: false);
        Assert.Null(WorkshopCommands.FindWorkshop(stA2));

        // Case A3 (P2 #2 tiny demand 5e-7W fully funded by 5e-7W reactor): PowerSupply = 1.0f -> runs full 60s!
        var stA3 = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uTiny = Mint(cache, items, facTiny, 1f); Tooling.Tool(cache, uTiny, recTiny);
        Assert.True(stA3.TryEquip(Mint(cache, items, reactorTiny, 1f), new int2(3, 2)));
        Assert.True(stA3.TryEquip(uTiny, new int2(1, 1)));
        Assert.True(stA3.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stA3.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stA3, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 10 }));
        zone.Admit(stA3, piloted: false);
        RegionClock.AdvanceInstalled(stA3, 60.0);
        Assert.Equal(60.0, uTiny.Run.Progress, 2);

        // Case B (P2 #3 starved Utility Facility NOT billed): 0W gen, 3.0 J Cap, Critical 100W + Utility 1000W -> Critical gets full 0.030s, Utility gets 0s!
        var stB = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uCrit = Mint(cache, items, facCrit100, 1f); uCrit.PowerTier = PowerTiers.Critical; Tooling.Tool(cache, uCrit, recCrit);
        var uUtil = Mint(cache, items, facUtil1000, 1f); uUtil.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uUtil, recUtil);
        Assert.True(stB.TryEquip(uCrit, new int2(1, 1)));
        Assert.True(stB.TryEquip(uUtil, new int2(2, 1)));
        Assert.True(stB.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stB.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stB.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stB, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 10 }));
        zone.Admit(stB, piloted: false);
        var capB = stB.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capB.Execute(0.01f);
        capB.AddCharge(3.0f);
        RegionClock.AdvanceInstalled(stB, 1.0);
        Assert.Equal(0.030, uCrit.Run.Progress, 4);
        Assert.Null(uUtil.Run);
        Assert.True(capB.Charge < 0.001f);

        // Case C (P2 #4 repeating AutoWeapon charge clamp): AutoWeapon charged to 100 J, then heated so perShot drops below 100 J while firing.
        // LiveConsumerRate MUST still report full rate (> 200 W), starving Utility Workshop on 150 W reactor!
        var stC = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(stC.TryEquip(Mint(cache, items, reactor150, 1f), new int2(3, 2)));
        Assert.True(stC.TryEquip(Mint(cache, items, autoGun, 1f), new int2(3, 1)));
        Assert.True(stC.TryEquip(Mint(cache, items, ws20, 1f), new int2(1, 1)));
        zone.Admit(stC, piloted: false);
        for (var tick = 0; tick < 20; tick++) zone.Update(0.1f); // fill AutoWeapon._capacitor to 100 J
        var gun = stC.Equipment.Single(e => e.GetBehavior<AutoWeapon>() != null).GetBehavior<AutoWeapon>();
        gun.Activate(); // hold trigger (repeating == true)
        stC.Temperature[3, 1] = 800f; // shrinks live perShot below cached 100 J charge while still online!
        Assert.Null(WorkshopCommands.FindWorkshop(stC));

        // Case D (P2 #5 IsDestroyed < 0.01f threshold): slow-wearing facility starting at 0.01f + wearRate * 1.0s
        // MUST stop at exact 1.0s (NOT 60s!) and cross IsDestroyed!
        var stD = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uSlow = Mint(cache, items, facSlowWear, 0.5f); Tooling.Tool(cache, uSlow, recSlow);
        Assert.True(stD.TryEquip(Mint(cache, items, reactor150, 1f), new int2(3, 2)));
        Assert.True(stD.TryEquip(uSlow, new int2(1, 1)));
        Assert.True(stD.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stD.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stD, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 10 }));
        zone.Admit(stD, piloted: false);
        stD.Temperature[1, 1] = 750f;
        var eqSlow = stD.Equipment.Single(e => ReferenceEquals(e.EquippableItem, uSlow));
        var slowWearRate = eqSlow.SteadyThermalWearRate();
        Assert.True(slowWearRate > 0f && slowWearRate < 1e-2f, $"Expected tiny wear rate, got {slowWearRate}");
        uSlow.Durability = 0.01f + slowWearRate * 1.0f; // exact 1.0s above IsDestroyed (0.01f), whereas Durability/wearRate > 100s!
        Assert.False(uSlow.IsDestroyed);
        RegionClock.AdvanceInstalled(stD, 60.0);
        Assert.True(uSlow.IsDestroyed);
        Assert.Equal(1.0, uSlow.Run.Progress, 2);
    }

    [Fact]
    public void SoulR6_P2_1_BatteryTierCutoffsMonotonicAndSplitSpanInvariant()
    {
        var cache = OpenCache("soulr6-p2-1-cutoffs");
        var stationHull = new HullData
        {
            Name = "CutoffBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(3, 1), Shape = Solid(1, 1) }
            }
        };
        GearData MakeReactor(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = watts, Max = watts },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        GearData MakeLoad(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true } }
        };
        GearData MakeFac(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 0.01f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true },
                new FacilityData()
            }
        };
        var reactor100 = MakeReactor("Reactor100", 100f);
        var critLoad100 = MakeLoad("CritLoad100", 100f);
        var facCrit100 = MakeFac("FacCrit100", 100f);
        var facUtil1000 = MakeFac("FacUtil1000", 1000f);
        var facHigh1 = MakeFac("FacHigh1", 1f);
        var facUtil100k = MakeFac("FacUtil100k", 100_000f);
        var facHigh100 = MakeFac("FacHigh100", 100f);
        var facLow100 = MakeFac("FacLow100", 100f);
        var facUtil20 = MakeFac("FacUtil20", 20f);
        var battery = new GearData
        {
            Name = "Cap5000", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 5000f, Max = 5000f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var bars = Enumerable.Range(0, 7).Select(i => new SimpleCommodityData { Name = $"Bar{i}", Shape = Solid(1, 1), MaxStack = 100 }).ToArray();
        cache.Upsert(stationHull); cache.Upsert(reactor100); cache.Upsert(critLoad100);
        cache.Upsert(facCrit100); cache.Upsert(facUtil1000); cache.Upsert(facHigh1); cache.Upsert(facUtil100k);
        cache.Upsert(facHigh100); cache.Upsert(facLow100); cache.Upsert(facUtil20);
        cache.Upsert(battery); cache.Upsert(ingBay); cache.Upsert(prodBay); cache.Upsert(ore);
        var facs = new[] { facCrit100, facUtil1000, facHigh1, facUtil100k, facHigh100, facLow100, facUtil20 };
        var recs = new RecipeData[facs.Length];
        for (var i = 0; i < facs.Length; i++)
        {
            cache.Upsert(bars[i]);
            recs[i] = new RecipeData { Output = cache.RefOf<ItemData>(bars[i]), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facs[i]), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
            cache.Upsert(typeof(RecipeData), recs[i], RecipeData.KeyOf(recs[i].Output.Key));
        }
        cache.FlushAsync().Wait();

        var items = new ItemManager(49u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "CutZ" }, null);

        // Case A: SoulR5 Case B station (0W gen, Critical 100W, Utility 1000W):
        //   - Monotonicity across 3.00 J < 3.33 J < 3.34 J < 30.0 J (NO 11x cliff at 3.34 J!).
        //   - Split-span invariance at 10.0 J: AdvanceInstalled(1.0) == AdvanceInstalled(0.0061) + AdvanceInstalled(0.9939).
        (OrbitalEntity st, EquippableItem uC, EquippableItem uU, Capacitor cap) BuildCaseA(float charge)
        {
            var st = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
            var uC = Mint(cache, items, facCrit100, 1f); uC.PowerTier = PowerTiers.Critical; Tooling.Tool(cache, uC, recs[0]);
            var uU = Mint(cache, items, facUtil1000, 1f); uU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uU, recs[1]);
            Assert.True(st.TryEquip(uC, new int2(1, 1)));
            Assert.True(st.TryEquip(uU, new int2(2, 1)));
            Assert.True(st.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
            Assert.True(st.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
            Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
            Assert.True(StationWants.RoleBays(st, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
            zone.Admit(st, piloted: false);
            var cap = st.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
            cap.Execute(0.01f);
            cap.AddCharge(charge);
            return (st, uC, uU, cap);
        }

        var (st300, c300, _, _) = BuildCaseA(3.00f); RegionClock.AdvanceInstalled(st300, 1.0);
        var (st333, c333, _, _) = BuildCaseA(3.33f); RegionClock.AdvanceInstalled(st333, 1.0);
        var (st334, c334, _, _) = BuildCaseA(3.34f); RegionClock.AdvanceInstalled(st334, 1.0);
        var (st30, c30, _, _) = BuildCaseA(30.0f); RegionClock.AdvanceInstalled(st30, 1.0);
        Assert.True(c333.Run.Progress > c300.Run.Progress);
        Assert.True(c334.Run.Progress > c333.Run.Progress, $"Expected monotonic Critical runtime across 3.33->3.34 J, got {c333.Run.Progress} vs {c334.Run.Progress}");
        Assert.True(c30.Run.Progress > c334.Run.Progress);

        var (st10Single, c10S, u10S, _) = BuildCaseA(10.0f);
        RegionClock.AdvanceInstalled(st10Single, 1.0);
        var (st10Split, c10P, u10P, _) = BuildCaseA(10.0f);
        RegionClock.AdvanceInstalled(st10Split, 0.0061);
        RegionClock.AdvanceInstalled(st10Split, 0.9939);
        Assert.Equal(c10S.Run.Progress, c10P.Run.Progress, 4);
        Assert.Equal(u10S.Run.Progress, u10P.Run.Progress, 4);

        // Case B: 100,000x cliff probe (100W reactor, 100W Critical non-plant, 1W High Facility, 100 kW Utility Facility):
        //   - cap = 0.36 J vs 0.37 J: High runtime is monotonic (~0.360s -> ~0.367s, NEVER drops to 3.7 us!).
        //   - cap = 1.0 J: single 60s == split (1e-5 + rest) to 1e-4s (~0.3667s).
        (OrbitalEntity st, EquippableItem uH, EquippableItem uU) BuildCaseB(float charge)
        {
            var st = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
            var cLoad = Mint(cache, items, critLoad100, 1f); cLoad.PowerTier = PowerTiers.Critical;
            var uH = Mint(cache, items, facHigh1, 1f); uH.PowerTier = PowerTiers.High; Tooling.Tool(cache, uH, recs[2]);
            var uU = Mint(cache, items, facUtil100k, 1f); uU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uU, recs[3]);
            Assert.True(st.TryEquip(Mint(cache, items, reactor100, 1f), new int2(3, 2)));
            Assert.True(st.TryEquip(cLoad, new int2(3, 4)));
            Assert.True(st.TryEquip(uH, new int2(1, 1)));
            Assert.True(st.TryEquip(uU, new int2(2, 1)));
            Assert.True(st.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
            Assert.True(st.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
            Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
            Assert.True(StationWants.RoleBays(st, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
            zone.Admit(st, piloted: false);
            var cap = st.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
            cap.Execute(0.01f);
            cap.AddCharge(charge);
            return (st, uH, uU);
        }

        var (st036, h036, _) = BuildCaseB(0.36f); RegionClock.AdvanceInstalled(st036, 60.0);
        var (st037, h037, _) = BuildCaseB(0.37f); RegionClock.AdvanceInstalled(st037, 60.0);
        Assert.Equal(0.360, h036.Run.Progress, 3);
        Assert.True(h037.Run.Progress > h036.Run.Progress, $"Expected monotonic High runtime across 0.36->0.37 J, got {h036.Run.Progress} vs {h037.Run.Progress}");

        var (st1S, h1S, _) = BuildCaseB(1.0f); RegionClock.AdvanceInstalled(st1S, 60.0);
        var (st1P, h1P, _) = BuildCaseB(1.0f); RegionClock.AdvanceInstalled(st1P, 1e-5); RegionClock.AdvanceInstalled(st1P, 60.0 - 1e-5);
        Assert.Equal(0.3667, h1S.Run.Progress, 3);
        Assert.Equal(h1S.Run.Progress, h1P.Run.Progress, 4);

        // Case C: SoulR5 Case E multi-wearing cascade split-span invariance (60.0s vs 8.31s + 51.69s).
        (OrbitalEntity st, EquippableItem cA, EquippableItem cB, EquippableItem cC) BuildCaseE()
        {
            var st = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
            var cA = Mint(cache, items, facHigh100, 0.5f); cA.PowerTier = PowerTiers.High; Tooling.Tool(cache, cA, recs[4]);
            var cB = Mint(cache, items, facLow100, 0.5f); cB.PowerTier = PowerTiers.Low; Tooling.Tool(cache, cB, recs[5]);
            var cC = Mint(cache, items, facUtil20, 1f); cC.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, cC, recs[6]);
            Assert.True(st.TryEquip(cA, new int2(1, 1)));
            Assert.True(st.TryEquip(cB, new int2(2, 1)));
            Assert.True(st.TryEquip(cC, new int2(3, 1)));
            Assert.True(st.TryEquip(Mint(cache, items, reactor100, 1f), new int2(3, 2)));
            Assert.True(st.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
            Assert.True(st.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
            Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
            Assert.True(StationWants.RoleBays(st, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
            zone.Admit(st, piloted: false);
            var cap = st.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
            cap.Execute(0.01f);
            cap.AddCharge(1000f);
            st.Temperature[1, 1] = 750f;
            st.Temperature[2, 1] = 750f;
            cA.Durability = 0.01f + st.Equipment.Single(e => ReferenceEquals(e.EquippableItem, cA)).SteadyThermalWearRate() * 10.0f;
            cB.Durability = 0.01f + st.Equipment.Single(e => ReferenceEquals(e.EquippableItem, cB)).SteadyThermalWearRate() * 20.0f;
            return (st, cA, cB, cC);
        }

        var (stES, eAS, eBS, eCS) = BuildCaseE(); RegionClock.AdvanceInstalled(stES, 60.0);
        var (stEP, eAP, eBP, eCP) = BuildCaseE(); RegionClock.AdvanceInstalled(stEP, 8.31); RegionClock.AdvanceInstalled(stEP, 51.69);
        Assert.Equal(eAS.Run.Progress, eAP.Run.Progress, 3);
        Assert.Equal(eBS.Run.Progress, eBP.Run.Progress, 3);
        Assert.Equal(eCS.Run.Progress, eCP.Run.Progress, 3);
    }

    [Fact]
    public void SoulR6_P2_2_MultiTierPlantBillsAllFundedTiersWithoutFreeBatteryPower()
    {
        var cache = OpenCache("soulr6-p2-2-multitier-plant");
        var stationHull = new HullData
        {
            Name = "MultiTierBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        var reactor100 = new GearData
        {
            Name = "Reactor100", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = 100f, Max = 100f },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        // Plant unit P with PowerTier = Unassigned: Critical 100W Radiator + Utility 2000W EnergyDraw + Facility.
        var multiTierFacP = new GearData
        {
            Name = "MultiTierFacP", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new RadiatorData
                {
                    Emissivity = new PerformanceStat { Min = 1f, Max = 1f },
                    PumpedHeat = new PerformanceStat { Min = 1000f, Max = 1000f },
                    WasteHeat = new PerformanceStat { Min = 1f, Max = 1f },
                    EnergyUsage = new PerformanceStat { Min = 100f, Max = 100f },
                    ThermalMass = new PerformanceStat { Min = 100f, Max = 100f }
                },
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 2000f, Max = 2000f }, PerSecond = true },
                new FacilityData()
            }
        };
        var facQ10 = new GearData
        {
            Name = "FacQ10", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 10f, Max = 10f }, PerSecond = true },
                new FacilityData()
            }
        };
        var battery = new GearData
        {
            Name = "Cap", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 100f, Max = 100f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var barP = new SimpleCommodityData { Name = "BarP", Shape = Solid(1, 1), MaxStack = 100 };
        var barQ = new SimpleCommodityData { Name = "BarQ", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull); cache.Upsert(reactor100); cache.Upsert(multiTierFacP); cache.Upsert(facQ10);
        cache.Upsert(battery); cache.Upsert(ingBay); cache.Upsert(prodBay); cache.Upsert(ore); cache.Upsert(barP); cache.Upsert(barQ);
        var recP = new RecipeData { Output = cache.RefOf<ItemData>(barP), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(multiTierFacP), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var recQ = new RecipeData { Output = cache.RefOf<ItemData>(barQ), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facQ10), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        cache.Upsert(typeof(RecipeData), recP, RecipeData.KeyOf(recP.Output.Key));
        cache.Upsert(typeof(RecipeData), recQ, RecipeData.KeyOf(recQ.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(50u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "MultiZ" }, null);

        var st = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uP = Mint(cache, items, multiTierFacP, 1f); uP.PowerTier = PowerTiers.Unassigned; Tooling.Tool(cache, uP, recP);
        var uQ = Mint(cache, items, facQ10, 1f); uQ.PowerTier = PowerTiers.High; Tooling.Tool(cache, uQ, recQ);
        Assert.True(st.TryEquip(uP, new int2(1, 1)));
        Assert.True(st.TryEquip(uQ, new int2(2, 1)));
        // Ensure uP keeps PowerTier == Unassigned so its Critical Radiator and Utility EnergyDraw sit in distinct tiers.
        uP.PowerTier = PowerTiers.Unassigned;
        Assert.True(st.TryEquip(Mint(cache, items, reactor100, 1f), new int2(3, 2)));
        Assert.True(st.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(st.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(st, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(st, piloted: false);
        var cap = st.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        cap.Execute(0.01f);
        cap.AddCharge(0.34f);

        // Critical (100W) + High (10W) are funded -> deficit = 10W -> drains 0.34 J in 0.034s! Q MUST NOT get 60s free power!
        RegionClock.AdvanceInstalled(st, 60.0);
        Assert.Null(uP.Run);
        Assert.NotNull(uQ.Run);
        Assert.Equal(0.034, uQ.Run.Progress, 3);
        Assert.True(cap.Charge < 0.001f);
    }

    [Fact]
    public void SoulR6_P2_3_ResidualBatteryGateAlignedToDrainThreshold1e6()
    {
        var cache = OpenCache("soulr6-p2-3-1e6-gate");
        var stationHull = new HullData
        {
            Name = "TinyCapBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        var wsTiny = new GearData
        {
            Name = "WsTiny", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 5e-7f, Max = 5e-7f }, PerSecond = true },
                new WorkshopData { MaxQuality = 1f }
            }
        };
        var facTiny = new GearData
        {
            Name = "FacTiny", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 5e-7f, Max = 5e-7f }, PerSecond = true },
                new FacilityData()
            }
        };
        var facHigh10 = new GearData
        {
            Name = "FacHigh10", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 0.01f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 10f, Max = 10f }, PerSecond = true },
                new FacilityData()
            }
        };
        var facUtil1e5 = new GearData
        {
            Name = "FacUtil1e5", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = 1e-5f, Max = 1e-5f }, PerSecond = true },
                new FacilityData()
            }
        };
        var battery = new GearData
        {
            Name = "Cap", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 500f, Max = 500f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var bar1 = new SimpleCommodityData { Name = "Bar1", Shape = Solid(1, 1), MaxStack = 100 };
        var bar2 = new SimpleCommodityData { Name = "Bar2", Shape = Solid(1, 1), MaxStack = 100 };
        var bar3 = new SimpleCommodityData { Name = "Bar3", Shape = Solid(1, 1), MaxStack = 100 };
        cache.Upsert(stationHull); cache.Upsert(wsTiny); cache.Upsert(facTiny); cache.Upsert(facHigh10); cache.Upsert(facUtil1e5);
        cache.Upsert(battery); cache.Upsert(ingBay); cache.Upsert(prodBay); cache.Upsert(ore);
        cache.Upsert(bar1); cache.Upsert(bar2); cache.Upsert(bar3);
        var rec1 = new RecipeData { Output = cache.RefOf<ItemData>(bar1), OutputCount = 1, Cycle = 200, Facility = cache.RefOf<ItemData>(facTiny), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var rec2 = new RecipeData { Output = cache.RefOf<ItemData>(bar2), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facHigh10), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        var rec3 = new RecipeData { Output = cache.RefOf<ItemData>(bar3), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facUtil1e5), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
        cache.Upsert(typeof(RecipeData), rec1, RecipeData.KeyOf(rec1.Output.Key));
        cache.Upsert(typeof(RecipeData), rec2, RecipeData.KeyOf(rec2.Output.Key));
        cache.Upsert(typeof(RecipeData), rec3, RecipeData.KeyOf(rec3.Output.Key));
        cache.FlushAsync().Wait();

        var items = new ItemManager(51u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TinyZ" }, null);

        // Case A: 0W reactor + 5e-5 J cap + 5e-7 W Workshop & Facility -> operational AND runs full 100s on battery
        // identically across single 200s and split 99s + 101s (zero 1e-6 split-span discontinuity)!
        var stWs = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(stWs.TryEquip(Mint(cache, items, wsTiny, 1f), new int2(1, 1)));
        Assert.True(stWs.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        zone.Admit(stWs, piloted: false);
        var capWs = stWs.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capWs.Execute(0.01f);
        capWs.AddCharge(5e-5f);
        Assert.NotNull(WorkshopCommands.FindWorkshop(stWs));

        // Even 5e-7 J on a 5e-7 W Workshop (30x single-tick demand => PowerSupply = 1.0f) is operational,
        // while sub-cutoff 1e-12 J (PowerSupply = 6e-5f <= 1e-4f) and 0f are rejected!
        capWs.AddCharge(5e-7f - capWs.Charge);
        Assert.NotNull(WorkshopCommands.FindWorkshop(stWs));
        capWs.AddCharge(1e-12f - capWs.Charge);
        Assert.Null(WorkshopCommands.FindWorkshop(stWs));
        capWs.AddCharge(-capWs.Charge);
        Assert.Null(WorkshopCommands.FindWorkshop(stWs));

        (OrbitalEntity st, EquippableItem uTiny, Capacitor capFac) BuildTinyFac()
        {
            var stFac = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
            var uTiny = Mint(cache, items, facTiny, 1f); Tooling.Tool(cache, uTiny, rec1);
            Assert.True(stFac.TryEquip(uTiny, new int2(1, 1)));
            Assert.True(stFac.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
            Assert.True(stFac.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
            Assert.True(stFac.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
            Assert.True(StationWants.RoleBays(stFac, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 10 }));
            zone.Admit(stFac, piloted: false);
            var capFac = stFac.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
            capFac.Execute(0.01f);
            capFac.AddCharge(5e-5f);
            return (stFac, uTiny, capFac);
        }

        var (stFacSingle, uTinySingle, capFacSingle) = BuildTinyFac();
        RegionClock.AdvanceInstalled(stFacSingle, 200.0);
        Assert.Equal(100.0, uTinySingle.Run.Progress, 2);
        Assert.Equal(0f, capFacSingle.Charge, 6);

        var (stFacSplit, uTinySplit, capFacSplit) = BuildTinyFac();
        RegionClock.AdvanceInstalled(stFacSplit, 99.0);
        RegionClock.AdvanceInstalled(stFacSplit, 101.0);
        Assert.Equal(100.0, uTinySplit.Run.Progress, 2);
        Assert.Equal(0f, capFacSplit.Charge, 6);

        // Case B: Mid-span stranding fix — 0W reactor + 10.00006 J cap + wearing 10W High (dies at 1.0s, capCutoff=3.33e-5 J < 5e-5 J) + 1e-5 W Utility:
        // High consumes 10.0 J + Utility consumes ~1e-5 J during [0, 0.967], leaving ~5e-5 J (> 1e-6d, < 1e-4d) at High's death:
        // Utility resumes and runs an extra ~5.0s (total ~5.97s, NOT stranded at ~0.97s by a 1e-4d floor!).
        var stStrand = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uH = Mint(cache, items, facHigh10, 0.5f); uH.PowerTier = PowerTiers.High; Tooling.Tool(cache, uH, rec2);
        var uU = Mint(cache, items, facUtil1e5, 1f); uU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uU, rec3);
        Assert.True(stStrand.TryEquip(uH, new int2(1, 1)));
        Assert.True(stStrand.TryEquip(uU, new int2(2, 1)));
        Assert.True(stStrand.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stStrand.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stStrand.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stStrand, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 10 }));
        zone.Admit(stStrand, piloted: false);
        var capStrand = stStrand.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capStrand.Execute(0.01f);
        capStrand.AddCharge(10.00006f);
        stStrand.Temperature[1, 1] = 750f;
        uH.Durability = 0.01f + stStrand.Equipment.Single(e => ReferenceEquals(e.EquippableItem, uH)).SteadyThermalWearRate() * 1.0f;

        RegionClock.AdvanceInstalled(stStrand, 60.0);
        Assert.True(uH.IsDestroyed);
        Assert.Equal(1.0, uH.Run.Progress, 3);
        Assert.True(uU.Run.Progress > 5.5, $"Expected Utility to run ~5.97s on post-death ~5e-5 J residual, got {uU.Run.Progress}");
        Assert.Equal(0f, capStrand.Charge, 6);
    }

    [Fact]
    public void SoulR7_P0_P1_ExhaustedCutoffDrainsDustNoPerpetualMotionAndNoFloatWorkshopBypass()
    {
        var cache = OpenCache("soulr7-p0-p1-dust-handoff");
        var stationHull = new HullData
        {
            Name = "DustBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(3, 1), Shape = Solid(1, 1) }
            }
        };
        GearData MakeReactor(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = watts, Max = watts },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        GearData MakeLoad(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true } }
        };
        GearData MakeFacWs(string name, float watts, bool withWorkshop)
        {
            var g = new GearData
            {
                Name = name, Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
                MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
                Behaviors =
                {
                    new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true },
                    new FacilityData()
                }
            };
            if (withWorkshop) g.Behaviors.Add(new WorkshopData { MaxQuality = 1f });
            return g;
        }
        var reactor100 = MakeReactor("Reactor100", 100f);
        var critLoad100 = MakeLoad("Crit100", 100f);
        var fac40 = MakeFacWs("FacWs40", 40f, withWorkshop: true);
        var fac100 = MakeFacWs("FacWs100", 100f, withWorkshop: true);
        var fac2000 = MakeFacWs("FacWs2000", 2000f, withWorkshop: true);
        var facCrit100 = MakeFacWs("FacCrit100", 100f, withWorkshop: false);
        var facUtil1000 = MakeFacWs("FacWsUtil1000", 1000f, withWorkshop: true);
        var battery = new GearData
        {
            Name = "Cap", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 500f, Max = 500f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var facs = new[] { fac40, fac100, fac2000, facCrit100, facUtil1000 };
        var bars = Enumerable.Range(0, facs.Length).Select(i => new SimpleCommodityData { Name = $"Bar{i}", Shape = Solid(1, 1), MaxStack = 100 }).ToArray();
        cache.Upsert(stationHull); cache.Upsert(reactor100); cache.Upsert(critLoad100);
        cache.Upsert(battery); cache.Upsert(ingBay); cache.Upsert(prodBay); cache.Upsert(ore);
        var recs = new RecipeData[facs.Length];
        for (var i = 0; i < facs.Length; i++)
        {
            cache.Upsert(facs[i]); cache.Upsert(bars[i]);
            recs[i] = new RecipeData { Output = cache.RefOf<ItemData>(bars[i]), OutputCount = 1, Cycle = 10, Facility = cache.RefOf<ItemData>(facs[i]), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
            cache.Upsert(typeof(RecipeData), recs[i], RecipeData.KeyOf(recs[i].Output.Key));
        }
        cache.FlushAsync().Wait();

        var items = new ItemManager(52u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });

        void VerifyExhaustedZeroPerpetualMotion(GearData utilFac, RecipeData utilRec, float initialCharge, bool with100WReactorAndCrit)
        {
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = $"Z_{utilFac.Name}_{initialCharge}_{with100WReactorAndCrit}" }, null);
            var st = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
            var uUtil = Mint(cache, items, utilFac, 1f); uUtil.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uUtil, utilRec);
            Assert.True(st.TryEquip(uUtil, new int2(1, 1)));
            if (with100WReactorAndCrit)
            {
                var cLoad = Mint(cache, items, critLoad100, 1f); cLoad.PowerTier = PowerTiers.Critical;
                Assert.True(st.TryEquip(Mint(cache, items, reactor100, 1f), new int2(3, 2)));
                Assert.True(st.TryEquip(cLoad, new int2(3, 4)));
            }
            Assert.True(st.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
            Assert.True(st.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
            Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
            Assert.True(StationWants.RoleBays(st, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 50 }));
            zone.Admit(st, piloted: false);
            var cap = st.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
            var eqUtil = st.Equipment.Single(e => ReferenceEquals(e.EquippableItem, uUtil));
            cap.Execute(0.01f);
            cap.AddCharge(initialCharge);

            // Exhaust battery off-screen: residual sub-cutoff dust MUST drain cleanly to 0f.
            RegionClock.AdvanceInstalled(st, 600.0);
            Assert.Equal(0f, cap.Charge);
            Assert.Null(WorkshopCommands.FindWorkshop(st));

            var progressBeforeOnScreen = uUtil.Run?.Progress ?? 0.0;
            var barsBeforeOnScreen = StationWants.RoleBays(st, BayRole.Products).Single().Count(utilRec.Output.Key);

            // Enter zone on-screen: 100 ticks of PowerBus.Step + Facility.Execute MUST NOT produce perpetual motion!
            for (var tick = 0; tick < 100; tick++)
            {
                zone.Update(SimClock.GameStep);
                Assert.True(eqUtil.PowerSupply <= 1e-4f, $"Perpetual motion detected on {utilFac.Name}: tick {tick} PowerSupply={eqUtil.PowerSupply}, cap={cap.Charge}");
                Assert.Null(WorkshopCommands.FindWorkshop(st));
            }
            Assert.Equal(progressBeforeOnScreen, uUtil.Run?.Progress ?? 0.0, 6);
            Assert.Equal(barsBeforeOnScreen, StationWants.RoleBays(st, BayRole.Products).Single().Count(utilRec.Output.Key));
        }

        // Cases A, B, C: exact Soul r7 repros (batStation 40W@10J, 100W@100J, 100W reactor + 100W Crit + 100W/2000W Util@100J).
        VerifyExhaustedZeroPerpetualMotion(fac40, recs[0], 10f, with100WReactorAndCrit: false);
        VerifyExhaustedZeroPerpetualMotion(fac100, recs[1], 100f, with100WReactorAndCrit: false);
        VerifyExhaustedZeroPerpetualMotion(fac100, recs[1], 100f, with100WReactorAndCrit: true);
        VerifyExhaustedZeroPerpetualMotion(fac2000, recs[2], 100f, with100WReactorAndCrit: true);

        // Case D (mid-tier cutoff float handoff): 0W gen, Critical 100W, Utility 1000W Workshop+Facility, 10 J cap.
        // Stopping right at exact Utility cutoff (dt = (10 - (100 + 0.1)/30) / 1100) leaves ~3.336 J for Critical
        // AND guarantees IEEE-754 float cap charge sits strictly below Utility cutoff -> FindWorkshop == null immediately!
        var midZone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "MidCutZ" }, null);
        var stMid = new OrbitalEntity(items, midZone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uCrit = Mint(cache, items, facCrit100, 1f); uCrit.PowerTier = PowerTiers.Critical; Tooling.Tool(cache, uCrit, recs[3]);
        var uUtilMid = Mint(cache, items, facUtil1000, 1f); uUtilMid.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uUtilMid, recs[4]);
        Assert.True(stMid.TryEquip(uCrit, new int2(1, 1)));
        Assert.True(stMid.TryEquip(uUtilMid, new int2(2, 1)));
        Assert.True(stMid.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stMid.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stMid.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stMid, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        midZone.Admit(stMid, piloted: false);
        var capMid = stMid.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capMid.Execute(0.01f);
        capMid.AddCharge(10.0f);
        var exactUtilityCutoffDt = (10.0 - (100.0 + 1e-4 * 1000.0) * SimClock.GameStep) / 1100.0;
        RegionClock.AdvanceInstalled(stMid, exactUtilityCutoffDt);
        Assert.True(capMid.Charge > 3.3f && capMid.Charge < 3.34f);
        Assert.Null(WorkshopCommands.FindWorkshop(stMid));

        // Case E (P2 #2 DrainCapacitorsEvenly multi-cap pass 1): [1.01e-6f, 1.0f] draining 3.0e-6f drains full 3.0e-6f across pass 0 + pass 1!
        var capZone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "MultiCapZ" }, null);
        var stCap = new OrbitalEntity(items, capZone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(stCap.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stCap.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 4)));
        capZone.Admit(stCap, piloted: false);
        var caps = stCap.Equipment.Select(e => e.GetBehavior<Capacitor>()).Where(c => c != null).ToList();
        Assert.Equal(2, caps.Count);
        foreach (var c in caps) c.Execute(0.01f);
        caps[0].AddCharge(1.01e-6f);
        caps[1].AddCharge(1.0f);
        Entity.DrainCapacitorsEvenly(caps, 3.0e-6f);
        Assert.Equal(0f, caps[0].Charge);
        Assert.True(caps[1].Charge < 1.0f - 1.75e-6f, $"Expected pass 1 to drain remaining 0.49e-6f from cap1, got {caps[1].Charge}");
        Assert.Equal(1.0f - 1.99e-6f, caps[1].Charge, 6);
    }

    [Fact]
    public void SoulR8_P0_PartialSteadyBrownoutDoesNotWipeLiveBattery()
    {
        var cache = OpenCache("soulr8-p0-partial-steady");
        var stationHull = new HullData
        {
            Name = "BrownoutBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) }
            }
        };
        GearData MakeReactor(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = watts, Max = watts },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        GearData MakeLoad(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true } }
        };
        GearData MakeFac(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100, ThermalResilience = 0.01f,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true },
                new FacilityData()
            }
        };
        var reactor99 = MakeReactor("Reactor99", 99f);
        var reactor100 = MakeReactor("Reactor100", 100f);
        var reactor500 = MakeReactor("Reactor500", 500f);
        var reactor5000 = MakeReactor("Reactor5000", 5000f);
        var critLoad5000 = MakeLoad("Crit5000", 5000f);
        var critLoad1000 = MakeLoad("Crit1000", 1000f);
        var fac100 = MakeFac("Fac100", 100f);
        var fac200 = MakeFac("Fac200", 200f);
        var fac100k = MakeFac("Fac100k", 100_000f);
        var battery = new GearData
        {
            Name = "BigCap", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 20_000f, Max = 20_000f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var facs = new[] { fac100, fac200, fac100k };
        var bars = Enumerable.Range(0, facs.Length).Select(i => new SimpleCommodityData { Name = $"Bar{i}", Shape = Solid(1, 1), MaxStack = 100 }).ToArray();
        cache.Upsert(stationHull); cache.Upsert(reactor99); cache.Upsert(reactor100); cache.Upsert(reactor500); cache.Upsert(reactor5000);
        cache.Upsert(critLoad5000); cache.Upsert(critLoad1000); cache.Upsert(battery); cache.Upsert(ingBay); cache.Upsert(prodBay); cache.Upsert(ore);
        var recs = new RecipeData[facs.Length];
        for (var i = 0; i < facs.Length; i++)
        {
            cache.Upsert(facs[i]); cache.Upsert(bars[i]);
            recs[i] = new RecipeData { Output = cache.RefOf<ItemData>(bars[i]), OutputCount = 1, Cycle = 100, Facility = cache.RefOf<ItemData>(facs[i]), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
            cache.Upsert(typeof(RecipeData), recs[i], RecipeData.KeyOf(recs[i].Output.Key));
        }
        cache.FlushAsync().Wait();

        var items = new ItemManager(53u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "BrownZ" }, null);

        // Case A: 99W reactor, 100W Utility Facility (steady = 0.99 > 1e-4), 10,000 J cap -> 1s drains 1 J (~9999 J), NOT 0f!
        var stA = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uA = Mint(cache, items, fac100, 1f); uA.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uA, recs[0]);
        Assert.True(stA.TryEquip(Mint(cache, items, reactor99, 1f), new int2(3, 2)));
        Assert.True(stA.TryEquip(uA, new int2(1, 1)));
        Assert.True(stA.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stA.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stA.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stA, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stA, piloted: false);
        var capA = stA.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capA.Execute(0.01f);
        capA.AddCharge(10_000f);

        RegionClock.AdvanceInstalled(stA, 1.0);
        Assert.Equal(9999f, capA.Charge, 1);
        Assert.Equal(1.0, uA.Run.Progress, 3);
        // Sub-picosecond call hitting post-loop check MUST ALSO preserve ~9999 J (not wipe to 0f!).
        RegionClock.AdvanceInstalled(stA, 1e-13);
        Assert.Equal(9999f, capA.Charge, 1);

        // Case B: 100W reactor, wearing 100W High A (dies at 10s), 200W Utility B, 2500 J cap:
        // At t = 10.0s cap MUST be 500 J; at t = 12.0s cap MUST be 300 J (NOT wiped to 0f at t = 10.0s!).
        var stB = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uBA = Mint(cache, items, fac100, 0.5f); uBA.PowerTier = PowerTiers.High; Tooling.Tool(cache, uBA, recs[0]);
        var uBB = Mint(cache, items, fac200, 1f); uBB.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uBB, recs[1]);
        Assert.True(stB.TryEquip(Mint(cache, items, reactor100, 1f), new int2(3, 2)));
        Assert.True(stB.TryEquip(uBA, new int2(1, 1)));
        Assert.True(stB.TryEquip(uBB, new int2(2, 1)));
        Assert.True(stB.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stB.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stB.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stB, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stB, piloted: false);
        var capB = stB.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capB.Execute(0.01f);
        capB.AddCharge(2500f);
        stB.Temperature[1, 1] = 750f;
        uBA.Durability = 0.01f + stB.Equipment.Single(e => ReferenceEquals(e.EquippableItem, uBA)).SteadyThermalWearRate() * 10.0f;

        RegionClock.AdvanceInstalled(stB, 10.001);
        Assert.True(uBA.IsDestroyed);
        Assert.Equal(499.9f, capB.Charge, 1);
        RegionClock.AdvanceInstalled(stB, 1.999);
        Assert.Equal(300f, capB.Charge, 1);

        // Case C: 5000W reactor, 5000W non-plant Crit, wearing 100kW Crit Facility (dies at 0.01s, steady=0.0476),
        // 100W Utility Facility, 3000 J cap -> Crit dies draining 1000 J, Utility runs full 20.0s on remaining 2000 J!
        var stC = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var cNonPlant = Mint(cache, items, critLoad5000, 1f); cNonPlant.PowerTier = PowerTiers.Critical;
        var uCC = Mint(cache, items, fac100k, 0.5f); uCC.PowerTier = PowerTiers.Critical; Tooling.Tool(cache, uCC, recs[2]);
        var uCU = Mint(cache, items, fac100, 1f); uCU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uCU, recs[0]);
        Assert.True(stC.TryEquip(Mint(cache, items, reactor5000, 1f), new int2(3, 2)));
        Assert.True(stC.TryEquip(cNonPlant, new int2(3, 4)));
        Assert.True(stC.TryEquip(uCC, new int2(1, 1)));
        Assert.True(stC.TryEquip(uCU, new int2(2, 1)));
        Assert.True(stC.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stC.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stC.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stC, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stC, piloted: false);
        var capC = stC.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capC.Execute(0.01f);
        capC.AddCharge(3000f);
        stC.Temperature[1, 1] = 750f;
        uCC.Durability = 0.01f + stC.Equipment.Single(e => ReferenceEquals(e.EquippableItem, uCC)).SteadyThermalWearRate() * 0.01f;

        RegionClock.AdvanceInstalled(stC, 60.0);
        Assert.True(uCC.IsDestroyed);
        Assert.NotNull(uCU.Run);
        Assert.Equal(20.0, uCU.Run.Progress, 1);

        // Case D: 500W reactor, 1000W Critical (steady = 0.5), 100W Utility, 500 J cap stopped at exact dtCutU:
        // Post-loop check MUST preserve ~16.67 J for Critical (NOT vaporize 16.67 J -> 0f!).
        var stD = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var c1000 = Mint(cache, items, critLoad1000, 1f); c1000.PowerTier = PowerTiers.Critical;
        var uDU = Mint(cache, items, fac100, 1f); uDU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uDU, recs[0]);
        Assert.True(stD.TryEquip(Mint(cache, items, reactor500, 1f), new int2(3, 2)));
        Assert.True(stD.TryEquip(c1000, new int2(3, 4)));
        Assert.True(stD.TryEquip(uDU, new int2(1, 1)));
        Assert.True(stD.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stD.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stD.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stD, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stD, piloted: false);
        var capD = stD.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capD.Execute(0.01f);
        capD.AddCharge(500f);
        var cutoffU = (1000.0 + (double) 1e-4f * 100.0 - 500.0) * SimClock.GameStep;
        var dtCutU = (500.0 - cutoffU) / 600.0;

        RegionClock.AdvanceInstalled(stD, dtCutU);
        Assert.Equal((float) cutoffU, capD.Charge, 2);
    }

    [Fact]
    public void SoulR8_P1_ExactWaterFillAndFinalStateTrimNoCancellationOrMultiCapBypass()
    {
        var cache = OpenCache("soulr8-p1-waterfill-trim");
        var stationHull = new HullData
        {
            Name = "ExactDrainBase", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 100, Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(3, 1), Shape = Solid(1, 1) }
            }
        };
        GearData MakeReactor(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors =
            {
                new ReactorData
                {
                    Charge = new PerformanceStat { Min = watts, Max = watts },
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    ThrottlingFactor = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        GearData MakeLoad(string name, float watts) => new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true } }
        };
        GearData MakeFacWs(string name, float watts, bool withWorkshop)
        {
            var g = new GearData
            {
                Name = name, Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
                MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
                Behaviors =
                {
                    new EnergyDrawData { EnergyDraw = new PerformanceStat { Min = watts, Max = watts }, PerSecond = true },
                    new FacilityData()
                }
            };
            if (withWorkshop) g.Behaviors.Add(new WorkshopData { MaxQuality = 1f });
            return g;
        }
        var reactor100 = MakeReactor("Reactor100", 100f);
        var critLoad100 = MakeLoad("Crit100", 100f);
        var facHighTiny = MakeFacWs("FacHighTiny", 5e-7f, withWorkshop: false);
        var facUtil6 = MakeFacWs("FacUtil6", 6.0f, withWorkshop: true);
        var facCrit100 = MakeFacWs("FacCrit100", 100f, withWorkshop: false);
        var facUtil1000 = MakeFacWs("FacUtil1000", 1000f, withWorkshop: true);
        var facCrit01 = MakeFacWs("FacCrit01", 0.1f, withWorkshop: false);
        var facUtil100 = MakeFacWs("FacUtil100", 100f, withWorkshop: true);
        var facHigh5e6 = MakeFacWs("FacHigh5e6", 5e-6f, withWorkshop: false);
        var facUtil1e4 = MakeFacWs("FacUtil1e4", 1e-4f, withWorkshop: true);
        var battery = new GearData
        {
            Name = "Cap", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new CapacitorData { Capacity = new PerformanceStat { Min = 2000f, Max = 2000f } } }
        };
        var ingBay = new IngredientBayData { Name = "In", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var prodBay = new ProductBayData { Name = "Out", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100 };
        var facs = new[] { facHighTiny, facUtil6, facCrit100, facUtil1000, facCrit01, facUtil100, facHigh5e6, facUtil1e4 };
        var bars = Enumerable.Range(0, facs.Length).Select(i => new SimpleCommodityData { Name = $"Bar{i}", Shape = Solid(1, 1), MaxStack = 100 }).ToArray();
        cache.Upsert(stationHull); cache.Upsert(reactor100); cache.Upsert(critLoad100);
        cache.Upsert(battery); cache.Upsert(ingBay); cache.Upsert(prodBay); cache.Upsert(ore);
        var recs = new RecipeData[facs.Length];
        for (var i = 0; i < facs.Length; i++)
        {
            cache.Upsert(facs[i]); cache.Upsert(bars[i]);
            recs[i] = new RecipeData { Output = cache.RefOf<ItemData>(bars[i]), OutputCount = 1, Cycle = 200, Facility = cache.RefOf<ItemData>(facs[i]), Inputs = { new CommodityCount { Commodity = cache.RefOf<ItemData>(ore), Count = 1 } } };
            cache.Upsert(typeof(RecipeData), recs[i], RecipeData.KeyOf(recs[i].Output.Key));
        }
        cache.FlushAsync().Wait();

        var items = new ItemManager(54u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TrimZ" }, null);

        // Case A (500f cancellation): 100W reactor + 100W Crit + 5e-7W High + 6.0W Util + 500f cap.
        // Splitting right at dtCutU MUST preserve ~2.0017e-5 J (NOT wipe to 0f via float cancellation!),
        // so High runs full 123.3667s identically to a single 200s span!
        (OrbitalEntity st, EquippableItem uH, Capacitor cap) Build500Cancel()
        {
            var st = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
            var c100 = Mint(cache, items, critLoad100, 1f); c100.PowerTier = PowerTiers.Critical;
            var uH = Mint(cache, items, facHighTiny, 1f); uH.PowerTier = PowerTiers.High; Tooling.Tool(cache, uH, recs[0]);
            var uU = Mint(cache, items, facUtil6, 1f); uU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uU, recs[1]);
            Assert.True(st.TryEquip(Mint(cache, items, reactor100, 1f), new int2(3, 2)));
            Assert.True(st.TryEquip(c100, new int2(3, 4)));
            Assert.True(st.TryEquip(uH, new int2(1, 1)));
            Assert.True(st.TryEquip(uU, new int2(2, 1)));
            Assert.True(st.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
            Assert.True(st.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
            Assert.True(st.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
            Assert.True(StationWants.RoleBays(st, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
            zone.Admit(st, piloted: false);
            var cap = st.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
            cap.Execute(0.01f);
            cap.AddCharge(500f);
            return (st, uH, cap);
        }

        var (st500S, uH500S, _) = Build500Cancel();
        RegionClock.AdvanceInstalled(st500S, 200.0);
        var cutoffU500 = (100.0 + 5e-7 + (double) 1e-4f * 6.0 - 100.0) * SimClock.GameStep;
        var dtCutU500 = (500.0 - cutoffU500) / (6.0 + 5e-7);
        var (st500P, uH500P, cap500P) = Build500Cancel();
        RegionClock.AdvanceInstalled(st500P, dtCutU500);
        Assert.True(cap500P.Charge > 1.9e-5f, $"Expected ~2.0017e-5 J preserved for High, got {cap500P.Charge}");
        Assert.Null(WorkshopCommands.FindWorkshop(st500P)); // Utility workshop is cut off!
        RegionClock.AdvanceInstalled(st500P, 200.0 - dtCutU500);
        Assert.Equal(123.3667, uH500S.Run.Progress, 2);
        Assert.Equal(uH500S.Run.Progress, uH500P.Run.Progress, 2);

        // Case B (dtCut + eps bypass on single cap): 0W gen, Critical 100W, Utility 1000W Workshop+Facility, cap = 100f.
        // Advancing by exactUtilityCutoffDt + 1e-9 MUST still report FindWorkshop == null!
        var stEps = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var uEC = Mint(cache, items, facCrit100, 1f); uEC.PowerTier = PowerTiers.Critical; Tooling.Tool(cache, uEC, recs[2]);
        var uEU = Mint(cache, items, facUtil1000, 1f); uEU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uEU, recs[3]);
        Assert.True(stEps.TryEquip(uEC, new int2(1, 1)));
        Assert.True(stEps.TryEquip(uEU, new int2(2, 1)));
        Assert.True(stEps.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stEps.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stEps.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stEps, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stEps, piloted: false);
        var capEps = stEps.Equipment.Single(e => e.GetBehavior<Capacitor>() != null).GetBehavior<Capacitor>();
        capEps.Execute(0.01f);
        capEps.AddCharge(100f);
        var exactDt100 = (100.0 - (100.0 + (double) 1e-4f * 1000.0) * SimClock.GameStep) / 1100.0;
        RegionClock.AdvanceInstalled(stEps, exactDt100 + 1e-9);
        Assert.Null(WorkshopCommands.FindWorkshop(stEps));

        // Case C (Multi-cap at exact dtCutU): 2-cap [0.1f, 10f] AND 5-cap [10f x 5] on 0W gen, Crit 0.1W, Util 100W -> FindWorkshop == null!
        void VerifyMultiCapCutoff(float[] initialCharges)
        {
            var stM = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
            var uMC = Mint(cache, items, facCrit01, 1f); uMC.PowerTier = PowerTiers.Critical; Tooling.Tool(cache, uMC, recs[4]);
            var uMU = Mint(cache, items, facUtil100, 1f); uMU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uMU, recs[5]);
            Assert.True(stM.TryEquip(uMC, new int2(1, 1)));
            Assert.True(stM.TryEquip(uMU, new int2(2, 1)));
            for (var i = 0; i < initialCharges.Length; i++)
                Assert.True(stM.TryEquip(Mint(cache, items, battery, 1f), new int2(1 + (i % 5), 3 + (i / 5))));
            Assert.True(stM.TryEquip(Mint(cache, items, ingBay, 1f), new int2(1, 5)));
            Assert.True(stM.TryEquip(Mint(cache, items, prodBay, 1f), new int2(2, 5)));
            Assert.True(StationWants.RoleBays(stM, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
            zone.Admit(stM, piloted: false);
            var capsM = stM.Equipment.Select(e => e.GetBehavior<Capacitor>()).Where(c => c != null).ToList();
            double totalInit = 0.0;
            for (var i = 0; i < capsM.Count; i++)
            {
                capsM[i].Execute(0.01f);
                capsM[i].AddCharge(initialCharges[i]);
                totalInit += initialCharges[i];
            }
            var cutM = (0.1 + (double) 1e-4f * 100.0) * SimClock.GameStep;
            var dtCutM = (totalInit - cutM) / 100.1;
            RegionClock.AdvanceInstalled(stM, dtCutM);
            Assert.Null(WorkshopCommands.FindWorkshop(stM));
        }
        VerifyMultiCapCutoff(new[] { 0.1f, 10f });
        VerifyMultiCapCutoff(new[] { 10f, 10f, 10f, 10f, 10f });

        // Case D (Tight 2-cap gap [3.33333325f, 5.203e-7f]): 0W gen, Critical 100W, High 5e-6W, Utility 1e-4W Workshop.
        // Trimming MUST target fine cap1 (leaving coarse cap0 intact), keeping High operational AND Utility cut off!
        var stGap = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        var cGap = Mint(cache, items, critLoad100, 1f); cGap.PowerTier = PowerTiers.Critical;
        var uGapH = Mint(cache, items, facHigh5e6, 1f); uGapH.PowerTier = PowerTiers.High; Tooling.Tool(cache, uGapH, recs[6]);
        var uGapU = Mint(cache, items, facUtil1e4, 1f); uGapU.PowerTier = PowerTiers.Utility; Tooling.Tool(cache, uGapU, recs[7]);
        Assert.True(stGap.TryEquip(cGap, new int2(3, 4)));
        Assert.True(stGap.TryEquip(uGapH, new int2(1, 1)));
        Assert.True(stGap.TryEquip(uGapU, new int2(2, 1)));
        Assert.True(stGap.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stGap.TryEquip(Mint(cache, items, battery, 1f), new int2(4, 3)));
        Assert.True(stGap.TryEquip(Mint(cache, items, ingBay, 1f), new int2(4, 2)));
        Assert.True(stGap.TryEquip(Mint(cache, items, prodBay, 1f), new int2(4, 4)));
        Assert.True(StationWants.RoleBays(stGap, BayRole.Ingredients).Single().TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ore), Quantity = 20 }));
        zone.Admit(stGap, piloted: false);
        var capsGap = stGap.Equipment.Select(e => e.GetBehavior<Capacitor>()).Where(c => c != null).ToList();
        foreach (var c in capsGap) c.Execute(0.01f);
        capsGap[0].AddCharge(3.33333325f);
        capsGap[1].AddCharge(5.203e-7f);
        var eqGapH = stGap.Equipment.Single(e => ReferenceEquals(e.EquippableItem, uGapH));
        var eqGapU = stGap.Equipment.Single(e => ReferenceEquals(e.EquippableItem, uGapU));
        var cutGapU = (100.0 + 5e-6 + (double) 1e-4f * 1e-4) * SimClock.GameStep;
        var dtGapU = ((double) capsGap[0].Charge + (double) capsGap[1].Charge - cutGapU) / (100.0 + 5e-6 + 1e-4);

        RegionClock.AdvanceInstalled(stGap, dtGapU);
        Assert.Equal(3.33333325f, capsGap[0].Charge); // coarse cap0 preserved!
        Assert.True(stGap.IsUnitOperational(eqGapH), "Expected High facility to stay operational inside tight tier gap.");
        Assert.False(stGap.IsUnitOperational(eqGapU), "Expected Utility facility to be cut off.");
        Assert.Null(WorkshopCommands.FindWorkshop(stGap));

        // Case E (DrainCapacitorsEvenly float-absorption): [1000f, 1e-4f] draining 4e-5f drains full 4e-5f from cap1 (NOT 50% under-drain!).
        var stAbs = new OrbitalEntity(items, zone, Mint(cache, items, stationHull, 1f), default, new EntitySettings());
        Assert.True(stAbs.TryEquip(Mint(cache, items, battery, 1f), new int2(3, 3)));
        Assert.True(stAbs.TryEquip(Mint(cache, items, battery, 1f), new int2(4, 3)));
        zone.Admit(stAbs, piloted: false);
        var capsAbs = stAbs.Equipment.Select(e => e.GetBehavior<Capacitor>()).Where(c => c != null).ToList();
        foreach (var c in capsAbs) c.Execute(0.01f);
        capsAbs[0].AddCharge(1000f);
        capsAbs[1].AddCharge(1e-4f);
        Entity.DrainCapacitorsEvenly(capsAbs, 4e-5f);
        Assert.Equal(1000f, capsAbs[0].Charge);
        Assert.Equal(6e-5f, capsAbs[1].Charge, 6);
    }
}
