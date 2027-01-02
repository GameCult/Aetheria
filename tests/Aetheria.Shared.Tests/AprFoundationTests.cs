using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CultMath;
using GameCult.Caching;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class AprFoundationTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-apr1-");
    private readonly List<CultCache> _caches = new List<CultCache>();

    public void Dispose()
    {
        foreach (var cache in _caches) cache.Dispose();
        _temp.Dispose();
    }

    private CultCache OpenCache(string name = "Aetheria.cc")
    {
        var path = Path.Combine(_temp.Path, name);
        var runPath = Path.Combine(_temp.Path, name + ".run.cc");
        var cache = AetheriaStores.Open(path, runPath: runPath, catalogWritable: true, registry: TestCatalog.Registry());
        _caches.Add(cache);
        return cache;
    }

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var c in shape.AllCoordinates) shape[c] = true;
        return shape;
    }

    private static GameplaySettings TestSettings() => TestCatalog.TestSettings(s =>
    {
        s.TargetDetectionInfoThreshold = .5f;
        s.AgentMinHitProbability = 0f;
        s.WeaponGroupCount = 6;
    });

    private static Zone NewZone(ItemManager items, GalaxyZone galaxyZone = null) =>
        new Zone(items, new PlanetSettings(), new ZonePack(), galaxyZone, null);

    private static void See(Entity observer, Entity subject)
    {
        observer.EntityInfoGathered[subject] = 1f;
        if (!observer.VisibleEntities.Contains(subject)) observer.VisibleEntities.Add(subject);
        if (!observer.VisibleEnemies.Contains(subject)) observer.VisibleEnemies.Add(subject);
    }

    private sealed class LedgerHold : IProductionHold
    {
        public readonly Dictionary<CultRecordKey, int> Stock = new Dictionary<CultRecordKey, int>();
        public int TakeCalls;
        public bool FailTryTake;
        public bool ThrowTryTake;

        public int Held(CultRecordKey design) => Stock.TryGetValue(design, out var units) ? units : 0;

        public bool TryTake(IReadOnlyList<(CultRecordKey design, int units)> units)
        {
            TakeCalls++;
            if (ThrowTryTake) throw new InvalidOperationException("Simulated TryTake failure.");
            if (FailTryTake) return false;
            foreach (var (design, count) in units)
                if (Held(design) < count) return false;
            foreach (var (design, count) in units)
                Stock[design] = Held(design) - count;
            return true;
        }

        public bool TryPut(CultRecordKey design, int units)
        {
            Stock[design] = Held(design) + units;
            return true;
        }

        public int Room(CultRecordKey design) => int.MaxValue;
        public float Deposit(CultRecordKey design) => 0f;
    }

    private sealed class StubSideDriver : IZoneSideDriver
    {
        public readonly List<Ship> Ships = new List<Ship>();
        public object SideKey { get; }
        public bool IsEmpty => Ships.Count == 0;
        public int StepCalls { get; private set; }
        public int RemovedCalls { get; private set; }

        public StubSideDriver(object sideKey) => SideKey = sideKey;
        public void Step(float deltaTime) => StepCalls++;
        public void OnShipRemoved(Ship ship)
        {
            RemovedCalls++;
            Ships.Remove(ship);
        }
    }

    private static EquippableItem MintUnbranded(ItemManager items, CultRecordKey design, Faction maker = null)
    {
        var data = items.ItemData.Get<CraftedItemData>(design);
        var lot = items.CreateLot(data, maker != null && items.ItemData.TryGetHandle(maker) != null ? items.ItemData.RefOf(maker) : default, 1f);
        return (EquippableItem) items.CreateInstance(lot);
    }

    [Fact]
    public void RetoolFacilityDelegatesAndRefusesInvalid()
    {
        var cache = OpenCache();
        var maker = cache.Upsert(new Faction { Name = "Maker", ShortName = "MKR" });
        var ore = new CultRecordKey("commodity:ore");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Ore" }, ore);
        var ingot = new CultRecordKey("commodity:ingot");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Ingot" }, ingot);
        var plate = new CultRecordKey("commodity:plate");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Plate" }, plate);
        var wire = new CultRecordKey("commodity:wire");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Wire" }, wire);

        var refineryKey = new CultRecordKey("gear:refinery");
        cache.Upsert(typeof(GearData), new GearData
        {
            Name = "Refinery", Hardpoint = HardpointType.Facility, Shape = new Shape(), Durability = 10,
            Behaviors = { new FacilityData() }
        }, refineryKey);

        var rigKey = new CultRecordKey("gear:rig");
        cache.Upsert(typeof(GearData), new GearData
        {
            Name = "Rig", Hardpoint = HardpointType.Facility, Shape = new Shape(), Durability = 10,
            Behaviors = { new FacilityData() }
        }, rigKey);

        var quartersKey = new CultRecordKey("gear:quarters");
        cache.Upsert(typeof(GearData), new GearData
        {
            Name = "Quarters", Hardpoint = HardpointType.Facility, Shape = new Shape(), Durability = 10,
            Behaviors = { new HabitationData() }
        }, quartersKey);

        var rawKey = RecipeData.KeyOf(ore);
        cache.Upsert(typeof(RecipeData), new RecipeData
        {
            Output = new CultRecordRef<ItemData>(ore), Facility = new CultRecordRef<ItemData>(rigKey), LoreHook = "raw"
        }, rawKey);

        var ingotRecipeKey = RecipeData.KeyOf(ingot);
        cache.Upsert(typeof(RecipeData), new RecipeData
        {
            Output = new CultRecordRef<ItemData>(ingot), Facility = new CultRecordRef<ItemData>(refineryKey),
            Inputs = { new CommodityCount { Commodity = new CultRecordRef<ItemData>(ore), Count = 1 } }, LoreHook = "ingot"
        }, ingotRecipeKey);

        var plateRecipeKey = RecipeData.KeyOf(plate);
        cache.Upsert(typeof(RecipeData), new RecipeData
        {
            Output = new CultRecordRef<ItemData>(plate), Facility = new CultRecordRef<ItemData>(refineryKey),
            Inputs = { new CommodityCount { Commodity = new CultRecordRef<ItemData>(ingot), Count = 1 } }, LoreHook = "plate"
        }, plateRecipeKey);

        var otherFacilityKey = new CultRecordKey("gear:fab");
        cache.Upsert(typeof(GearData), new GearData
        {
            Name = "Fab", Hardpoint = HardpointType.Facility, Shape = new Shape(), Durability = 10,
            Behaviors = { new FacilityData() }
        }, otherFacilityKey);
        var wireRecipeKey = RecipeData.KeyOf(wire);
        cache.Upsert(typeof(RecipeData), new RecipeData
        {
            Output = new CultRecordRef<ItemData>(wire), Facility = new CultRecordRef<ItemData>(otherFacilityKey),
            Inputs = { new CommodityCount { Commodity = new CultRecordRef<ItemData>(ingot), Count = 1 } }, LoreHook = "wire"
        }, wireRecipeKey);

        var hullKey = new CultRecordKey("hull:station");
        cache.Upsert(typeof(HullData), new HullData
        {
            Name = "Depot", HullType = HullType.Station, Shape = Solid(5, 5), Durability = 100, Mass = 100,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 0), Shape = new Shape() }
            }
        }, hullKey);

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = NewZone(items, new GalaxyZone { Name = "Test Zone", Owner = null });
        var station = new OrbitalEntity(items, zone, MintUnbranded(items, hullKey), default, new EntitySettings()) { Faction = cache.Get(maker) };
        var refineryItem = MintUnbranded(items, refineryKey);
        var rigItem = MintUnbranded(items, rigKey);
        var quartersItem = MintUnbranded(items, quartersKey);
        Assert.True(station.TryEquip(quartersItem, new int2(2, 0)));
        Assert.True(station.TryEquip(refineryItem, new int2(0, 0)));
        Assert.True(station.TryEquip(rigItem, new int2(1, 0)));
        zone.Admit(station, false);

        var ok = StationCommands.RetoolFacility(cache, station, 0, plateRecipeKey);
        Assert.True(ok.Succeeded);
        Assert.Equal(plateRecipeKey, refineryItem.Tooling.Key);

        var rawRefusal = StationCommands.RetoolFacility(cache, station, 1, rawKey);
        Assert.False(rawRefusal.Succeeded);
        Assert.Equal(StationCommandRefusal.RawFacility, rawRefusal.Refusal);

        var lowOrdinal = StationCommands.RetoolFacility(cache, station, -1, plateRecipeKey);
        Assert.Equal(StationCommandRefusal.UnknownFacility, lowOrdinal.Refusal);
        var highOrdinal = StationCommands.RetoolFacility(cache, station, 2, plateRecipeKey);
        Assert.Equal(StationCommandRefusal.UnknownFacility, highOrdinal.Refusal);

        var notInBook = StationCommands.RetoolFacility(cache, station, 0, wireRecipeKey);
        Assert.Equal(StationCommandRefusal.NotInBook, notInBook.Refusal);
        var missingRecipe = StationCommands.RetoolFacility(cache, station, 0, new CultRecordKey("recipe:missing"));
        Assert.Equal(StationCommandRefusal.NotInBook, missingRecipe.Refusal);

        refineryItem.Run = new FacilityRun { Recipe = new CultRecordRef<RecipeData>(plateRecipeKey), Progress = 0.25, Cycles = 1 };
        var midCycle = StationCommands.RetoolFacility(cache, station, 0, ingotRecipeKey);
        Assert.Equal(StationCommandRefusal.MidCycle, midCycle.Refusal);
        Assert.Equal(plateRecipeKey, refineryItem.Tooling.Key);
    }

    [Fact]
    public void HaulOrderLifecycleAndAssignShipHaulPersistsAcrossTicks()
    {
        var cache = OpenCache();
        var faction = cache.Upsert(new Faction { Name = "Traders", ShortName = "TRD" });
        var ore = new CultRecordKey("commodity:ore");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Ore" }, ore);
        var gear = new CultRecordKey("gear:laser");
        cache.Upsert(typeof(GearData), new GearData { Name = "Laser", Hardpoint = HardpointType.Energy, Shape = new Shape(), Durability = 1 }, gear);
        var orbitA = new CultRecordKey("orbit:a");
        var orbitB = new CultRecordKey("orbit:b");
        cache.Upsert(typeof(OrbitData), new OrbitData { Distance = 100 }, orbitA);
        cache.Upsert(typeof(OrbitData), new OrbitData { Distance = 200 }, orbitB);

        var stationHullKey = new CultRecordKey("hull:station");
        cache.Upsert(typeof(HullData), new HullData { Name = "Station", HullType = HullType.Station, Shape = Solid(3, 3), Durability = 100, Mass = 100 }, stationHullKey);
        var shipHullKey = new CultRecordKey("hull:hauler");
        cache.Upsert(typeof(HullData), new HullData { Name = "Hauler", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 50 }, shipHullKey);

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var pack = new ZonePack { Orbits = { new CultRecordRef<OrbitData>(orbitA), new CultRecordRef<OrbitData>(orbitB) } };
        var zone = new Zone(items, new PlanetSettings(), pack, new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        var stationA = new OrbitalEntity(items, zone, MintUnbranded(items, stationHullKey), orbitA, new EntitySettings()) { Faction = cache.Get(faction) };
        var stationB = new OrbitalEntity(items, zone, MintUnbranded(items, stationHullKey), orbitB, new EntitySettings()) { Faction = cache.Get(faction) };
        var noOrbitStation = new OrbitalEntity(items, zone, MintUnbranded(items, stationHullKey), default, new EntitySettings()) { Faction = cache.Get(faction) };
        zone.Admit(stationA, false);
        zone.Admit(stationB, false);

        Assert.Equal(StationCommandRefusal.InvalidOrder, StationCommands.SetHaulOrder(cache, stationA, stationB, new[] { ore }, "", "player").Refusal);
        Assert.Equal(StationCommandRefusal.InvalidOrder, StationCommands.SetHaulOrder(cache, stationA, stationB, Array.Empty<CultRecordKey>(), "o1", "player").Refusal);
        Assert.Equal(StationCommandRefusal.InvalidOrder, StationCommands.SetHaulOrder(cache, stationA, stationB, new[] { new CultRecordKey("commodity:missing") }, "o1", "player").Refusal);
        Assert.Equal(StationCommandRefusal.InvalidOrder, StationCommands.SetHaulOrder(cache, stationA, stationB, new[] { gear }, "o1", "player").Refusal);
        Assert.Equal(StationCommandRefusal.InvalidOrder, StationCommands.SetHaulOrder(cache, stationA, stationA, new[] { ore }, "o1", "player").Refusal);
        Assert.Equal(StationCommandRefusal.InvalidOrder, StationCommands.SetHaulOrder(cache, noOrbitStation, stationB, new[] { ore }, "o1", "player").Refusal);

        var setOk = StationCommands.SetHaulOrder(cache, stationA, stationB, new[] { ore, ore }, "o1", "player:1");
        Assert.True(setOk.Succeeded);
        var orderKey = HaulOrderData.KeyOf("o1");
        Assert.Equal("haul-order:o1", orderKey.Value);
        var stored = cache.Get<HaulOrderData>(orderKey);
        Assert.NotNull(stored);
        Assert.Equal(orbitA, stored.From.Key);
        Assert.Equal(orbitB, stored.To.Key);
        Assert.Single(stored.Goods);
        Assert.Equal(ore, stored.Goods[0].Key);
        Assert.Equal("player:1", stored.Commitment);

        Assert.Equal(StationCommandRefusal.UnknownOrder, StationCommands.CancelHaulOrder(cache, "missing").Refusal);

        var pilotedShip = new Ship(items, zone, MintUnbranded(items, shipHullKey), new EntitySettings()) { Faction = cache.Get(faction) };
        var nonMemberShip = new Ship(items, zone, MintUnbranded(items, shipHullKey), new EntitySettings()) { Faction = cache.Get(faction) };
        var driverShip = new Ship(items, zone, MintUnbranded(items, shipHullKey), new EntitySettings()) { Faction = cache.Get(faction) };
        var unpilotedShip = new Ship(items, zone, MintUnbranded(items, shipHullKey), new EntitySettings()) { Faction = cache.Get(faction) };

        Assert.Equal(StationCommandRefusal.NotZoneMember, StationCommands.AssignShipHaul(cache, zone, nonMemberShip, orderKey).Refusal);

        zone.Admit(pilotedShip, piloted: true);
        zone.Admit(driverShip, piloted: false);
        zone.Admit(unpilotedShip, piloted: false);
        var driver = new StubSideDriver("driver-side");
        driver.Ships.Add(driverShip);
        zone.ReplaceAgentWithDriver(driverShip, driver);

        Assert.Equal(StationCommandRefusal.UnknownOrder, StationCommands.AssignShipHaul(cache, zone, pilotedShip, HaulOrderData.KeyOf("nope")).Refusal);

        Assert.True(StationCommands.AssignShipHaul(cache, zone, pilotedShip, orderKey).Succeeded);
        Assert.Equal(orderKey, pilotedShip.Haul.Key);
        var agent = zone.Agents.Single(a => ReferenceEquals(a.Ship, pilotedShip));
        Assert.IsType<HaulingTask>(agent.Task);

        for (var i = 0; i < 5; i++)
        {
            zone.Update(0.1f);
            var hauling = Assert.IsType<HaulingTask>(agent.Task);
            Assert.Equal(orderKey, hauling.Order);
        }

        Assert.True(StationCommands.AssignShipHaul(cache, zone, driverShip, orderKey).Succeeded);
        Assert.Equal(orderKey, driverShip.Haul.Key);
        Assert.True(StationCommands.AssignShipHaul(cache, zone, unpilotedShip, orderKey).Succeeded);
        Assert.Equal(orderKey, unpilotedShip.Haul.Key);

        Assert.True(StationCommands.AssignShipHaul(cache, zone, pilotedShip, default).Succeeded);
        Assert.False(pilotedShip.Haul.IsSet());
        Assert.Null(agent.Task);
        zone.Update(0.1f);
        Assert.Null(agent.Task);

        Assert.True(StationCommands.CancelHaulOrder(cache, "o1").Succeeded);
        Assert.Null(cache.Get<HaulOrderData>(orderKey));
    }

    [Fact]
    public void InstallRemoveStationGearSafeTurretAndStockConservation()
    {
        var cache = OpenCache();
        var maker = cache.Upsert(new Faction { Name = "Builders", ShortName = "BLD" });
        var ore = new CultRecordKey("commodity:ore");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Ore" }, ore);
        var steel = new CultRecordKey("commodity:steel");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Steel" }, steel);
        var compound = new CultRecordKey("commodity:alloy");
        cache.Upsert(typeof(CompoundCommodityData), new CompoundCommodityData { Name = "Alloy" }, compound);

        Assert.Throws<ArgumentNullException>(() => new BuildBill(null));
        Assert.Throws<ArgumentException>(() => new BuildBill(Array.Empty<(CultRecordKey, int)>()));
        Assert.Throws<ArgumentException>(() => new BuildBill(new[] { (default(CultRecordKey), 1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BuildBill(new[] { (ore, 0) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BuildBill(new[] { (ore, -3) }));
        Assert.Throws<OverflowException>(() => new BuildBill(new[] { (ore, int.MaxValue), (ore, 1) }));

        var merged = new BuildBill(new[] { (ore, 2), (steel, 3), (ore, 4) });
        Assert.Equal(2, merged.Lines.Count);
        Assert.Equal((ore, 6), merged.Lines[0]);
        Assert.Equal((steel, 3), merged.Lines[1]);
        Assert.True(merged.ValidateAgainst(cache));

        var badBill = new BuildBill(new[] { (compound, 1) });
        Assert.False(badBill.ValidateAgainst(cache));

        var controllerKey = new CultRecordKey("gear:ctrl");
        cache.Upsert(typeof(GearData), new GearData
        {
            Name = "Turret Ctrl", Hardpoint = HardpointType.ControlModule, Shape = new Shape(), Durability = 10,
            Behaviors = { new TurretControllerData() }
        }, controllerKey);

        var weaponKey = new CultRecordKey("gear:gun");
        cache.Upsert(typeof(WeaponItemData), new WeaponItemData
        {
            Name = "Turret Gun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 10,
            MinimumTemperature = 0, MaximumTemperature = 1000, OptimalTemperature = 280, PlateauWidth = 400,
            Behaviors =
            {
                new ConstantWeaponData
                {
                    Range = new PerformanceStat { Min = 2000, Max = 2000 },
                    MinRange = new PerformanceStat { Min = 0, Max = 0 },
                    Damage = new PerformanceStat { Min = 5, Max = 5 }
                }
            }
        }, weaponKey);
        // ResolveBuildBill includes Upkeep + RoleInputs and scales by OutputCount (ceiling division).
        var plateKey = new CultRecordKey("commodity:plate");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Plate" }, plateKey);
        cache.Upsert(typeof(RecipeData), new RecipeData
        {
            Output = new CultRecordRef<ItemData>(plateKey),
            Fills = { "Plate" },
            LoreHook = "plate"
        }, RecipeData.KeyOf(plateKey));

        var weaponRecipe = new RecipeData
        {
            Output = new CultRecordRef<ItemData>(weaponKey),
            OutputCount = 2,
            Inputs = { new CommodityCount { Commodity = new CultRecordRef<ItemData>(steel), Count = 3 } },
            Upkeep = { new CommodityCount { Commodity = new CultRecordRef<ItemData>(ore), Count = 1 } },
            RoleInputs = { new ItemRole { Name = "Plate", Count = 3 } },
            LoreHook = "gun"
        };
        cache.Upsert(typeof(RecipeData), weaponRecipe, RecipeData.KeyOf(weaponKey));

        var resolvedBill = StationCommands.ResolveBuildBill(cache, weaponKey);
        Assert.NotNull(resolvedBill);
        Assert.Equal(3, resolvedBill.Lines.Count);
        Assert.Equal((steel, 2), resolvedBill.Lines[0]); // ceil(3 / 2) = 2
        Assert.Equal((ore, 1), resolvedBill.Lines[1]);   // ceil(1 / 2) = 1
        Assert.Equal((plateKey, 2), resolvedBill.Lines[2]); // ceil(3 / 2) = 2

        // Reset weaponRecipe to simple steel=2 bill for remaining gear tests.
        cache.Upsert(typeof(RecipeData), new RecipeData
        {
            Output = new CultRecordRef<ItemData>(weaponKey),
            Inputs = { new CommodityCount { Commodity = new CultRecordRef<ItemData>(steel), Count = 2 } },
            LoreHook = "gun"
        }, RecipeData.KeyOf(weaponKey));
        resolvedBill = StationCommands.ResolveBuildBill(cache, weaponKey);
        Assert.NotNull(resolvedBill);
        Assert.Single(resolvedBill.Lines);
        Assert.Equal((steel, 2), resolvedBill.Lines[0]);

        var rivalFaction = cache.Upsert(new Faction { Name = "RivalCorp", ShortName = "RVL" });
        cache.Upsert(new FactionProductData
        {
            Name = "AAA Rival Gun",
            Design = new CultRecordRef<CraftedItemData>(weaponKey),
            Manufacturer = rivalFaction
        });

        var fallbackMap = new Dictionary<CultRecordKey, BuildBill> { [controllerKey] = new BuildBill(new[] { (ore, 1) }) };
        Assert.Same(fallbackMap[controllerKey], StationCommands.ResolveBuildBill(cache, controllerKey, fallbackMap));
        Assert.Null(StationCommands.ResolveBuildBill(cache, controllerKey));

        var facilityKey = new CultRecordKey("gear:fac");
        cache.Upsert(typeof(GearData), new GearData
        {
            Name = "Fac", Hardpoint = HardpointType.Facility, Shape = new Shape(), Durability = 10,
            Behaviors = { new FacilityData() }
        }, facilityKey);

        var quartersKey = new CultRecordKey("gear:hab");
        cache.Upsert(typeof(GearData), new GearData
        {
            Name = "Hab", Hardpoint = HardpointType.Facility, Shape = new Shape(), Durability = 10,
            Behaviors = { new HabitationData() }
        }, quartersKey);

        var stockBayKey = new CultRecordKey("bay:stock");
        cache.Upsert(typeof(CargoBayData), new CargoBayData
        {
            Name = "Stock", Shape = new Shape(), InteriorShape = Solid(2, 2), Durability = 10
        }, stockBayKey);

        var hullKey = new CultRecordKey("hull:turret-station");
        cache.Upsert(typeof(HullData), new HullData
        {
            Name = "Bastion", HullType = HullType.Station, Shape = Solid(5, 5), Durability = 100, Mass = 100,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.ControlModule, Position = new int2(0, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(1, 0), Shape = new Shape(), FiringArc = 360f },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(2, 0), Shape = new Shape(), FiringArc = 360f },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 4), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 4), Shape = new Shape() }
            }
        }, hullKey);

        var shipHullKey = new CultRecordKey("hull:target");
        cache.Upsert(typeof(HullData), new HullData
        {
            Name = "Target", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 100, Mass = 50
        }, shipHullKey);

        var items = new ItemManager(77u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = NewZone(items); // GalaxyZone == null checks Activate null-guard
        var station = new OrbitalEntity(items, zone, MintUnbranded(items, hullKey), default, new EntitySettings()) { Faction = cache.Get(maker) };

        var ctrlItem = MintUnbranded(items, controllerKey);
        var w1Item = MintUnbranded(items, weaponKey);
        var facItem = MintUnbranded(items, facilityKey);
        var habItem = MintUnbranded(items, quartersKey);
        var stockBayItem = MintUnbranded(items, stockBayKey);
        facItem.Run = new FacilityRun { Progress = 0.75, Cycles = 4 };
        habItem.Habitants = new Habitants { Size = 12 };

        Assert.True(station.TryEquip(ctrlItem, new int2(0, 0)));
        Assert.True(station.TryEquip(w1Item, new int2(1, 0)));
        Assert.True(station.TryEquip(facItem, new int2(0, 4)));
        Assert.True(station.TryEquip(habItem, new int2(1, 4)));
        Assert.True(station.TryEquip(stockBayItem, new int2(2, 2)));

        // Inactive station stays inactive across Install/Remove.
        var hold = new LedgerHold();
        hold.TryPut(steel, 20);
        var inactiveInstall = StationCommands.InstallStationGear(cache, items, station, weaponKey, 0, new int2(2, 0), hold, resolvedBill);
        Assert.True(inactiveInstall.Succeeded);
        Assert.False(station.Active);
        Assert.Equal(18, hold.Held(steel));

        var secondEquipped = station.Equipment.Single(e => e.Position.Equals(new int2(2, 0)));
        Assert.True(StationCommands.RemoveStationGear(cache, station, secondEquipped, out var removedInactive).Succeeded);
        Assert.False(station.Active);
        Assert.NotNull(removedInactive);
        Assert.Single(station.CargoBays.Single().Cargo);
        station.CargoBays.Single().Remove(removedInactive);

        // Admit active station and test live TurretController, blocked hardpoint, rollback, Run/Habitants, Death watch.
        zone.Admit(station, false);
        Assert.True(station.Active);
        var deathWatchCountBefore = CountDeathWatches(zone);
        Assert.Equal(1, deathWatchCountBefore);

        var lotBeforeBlocked = items.Lots.NextLot;
        var rngBeforeBlocked = items.Random;
        var blocked = StationCommands.InstallStationGear(cache, items, station, weaponKey, 0, new int2(1, 0), hold, resolvedBill);
        Assert.Equal(StationCommandRefusal.HardpointBlocked, blocked.Refusal);
        Assert.Equal(lotBeforeBlocked, items.Lots.NextLot);
        Assert.Equal(rngBeforeBlocked, items.Random);

        hold.FailTryTake = true;
        var countBeforeRollback = station.Equipment.Count;
        var rollback = StationCommands.InstallStationGear(cache, items, station, weaponKey, 0, new int2(2, 0), hold, resolvedBill);
        Assert.Equal(StationCommandRefusal.InsufficientMaterials, rollback.Refusal);
        Assert.Equal(countBeforeRollback, station.Equipment.Count);
        Assert.True(station.Active);
        Assert.Equal(lotBeforeBlocked, items.Lots.NextLot);
        Assert.Equal(rngBeforeBlocked, items.Random);
        hold.FailTryTake = false;

        hold.ThrowTryTake = true;
        Assert.Throws<InvalidOperationException>(() =>
            StationCommands.InstallStationGear(cache, items, station, weaponKey, 0, new int2(2, 0), hold, resolvedBill));
        Assert.Equal(countBeforeRollback, station.Equipment.Count);
        Assert.True(station.Active);
        Assert.Equal(lotBeforeBlocked, items.Lots.NextLot);
        Assert.Equal(rngBeforeBlocked, items.Random);
        hold.ThrowTryTake = false;

        // Install second live weapon on slot (2, 0); rival product must NOT be selected for station's faction.
        Assert.True(StationCommands.InstallStationGear(cache, items, station, weaponKey, 0, new int2(2, 0), hold, resolvedBill).Succeeded);
        Assert.True(station.Active);
        Assert.Equal(deathWatchCountBefore, CountDeathWatches(zone));
        Assert.Equal(0.75, facItem.Run.Progress);
        Assert.Equal(4, facItem.Run.Cycles);
        Assert.Equal(12, habItem.Habitants.Size);
        var installedW2 = station.Equipment.Single(e => e.Position.Equals(new int2(2, 0)));
        Assert.Null(items.Brand(installedW2.EquippableItem).Product);

        var turretCtrl = station.Equipment.SelectMany(e => e.Behaviors).OfType<TurretController>().Single();
        var weaponsField = typeof(TurretController).GetField("_weapons", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.Equal(2, ((List<Weapon>) weaponsField.GetValue(turretCtrl)).Count);

        var enemy = new Ship(items, zone, MintUnbranded(items, shipHullKey), new EntitySettings())
        {
            Faction = new Faction { Name = "Hostile" },
            Position = new float3(500, 0, 0)
        };
        zone.Admit(enemy, false);
        station.SetIff(enemy, true);
        See(station, enemy);
        station.SetTarget(enemy);

        turretCtrl.Execute(0.1f);
        var w1Equipped = station.Equipment.Single(e => ReferenceEquals(e.EquippableItem, w1Item));
        var w2Equipped = station.Equipment.Single(e => e.Position.Equals(new int2(2, 0)));
        var w1Behavior = w1Equipped.GetBehavior<Weapon>();
        var w2Behavior = w2Equipped.GetBehavior<Weapon>();
        Assert.True(w1Behavior.Firing);
        Assert.True(w2Behavior.Firing);

        // RemoveStationGear refusals: EquippedHull, bays, NoStockBayRoom.
        Assert.Equal(StationCommandRefusal.CannotRemoveHull,
            StationCommands.RemoveStationGear(cache, station, station.EquippedHull, out _).Refusal);
        Assert.Equal(StationCommandRefusal.UnsupportedTarget,
            StationCommands.RemoveStationGear(cache, station, station.CargoBays.Single(), out _).Refusal);

        // Fill all 4 cells of the 2x2 Stock bay (MaxStack = 10 each) so NoStockBayRoom fires before Deactivate/TryUnequip.
        for (var c = 0; c < 4; c++)
            Assert.True(station.CargoBays.Single().TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ore), Quantity = 10 }));
        Assert.Equal(StationCommandRefusal.NoStockBayRoom,
            StationCommands.RemoveStationGear(cache, station, w2Equipped, out _).Refusal);
        Assert.Contains(w2Equipped, station.Equipment);

        // Free space in Stock bay and remove w2Equipped.
        station.CargoBays.Single().Remove(station.CargoBays.Single().Cargo.Keys.First());
        Assert.True(StationCommands.RemoveStationGear(cache, station, w2Equipped, out var removedLive).Succeeded);
        Assert.Same(w2Equipped.EquippableItem, removedLive);
        Assert.Contains(removedLive, station.CargoBays.Single().Cargo.Keys);
        Assert.DoesNotContain(w2Equipped, station.Equipment);
        Assert.Equal(1, ((List<Weapon>) weaponsField.GetValue(turretCtrl)).Count);

        // Step turret again: RemoveStationGear already deactivated w2 so w1 fires and removed w2 does not.
        Assert.False(w2Behavior.Firing);
        station.SetIff(enemy, true);
        See(station, enemy);
        station.SetTarget(enemy);
        turretCtrl.Execute(0.1f);
        Assert.True(w1Behavior.Firing);
        Assert.False(w2Behavior.Firing);

        // If Activate() throws (e.g. StatModifier cycle), station is NOT charged and rolls back cleanly.
        var cycleModKey = new CultRecordKey("gear:cycle-mod");
        cache.Upsert(typeof(GearData), new GearData
        {
            Name = "CycleMod",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 10,
            Behaviors =
            {
                new StatModifierData
                {
                    Stat = new StatReference { Target = nameof(StatModifierData), Stat = nameof(StatModifierData.Modifier) },
                    Modifier = new PerformanceStat { Min = 1.1f, Max = 1.1f },
                    Type = StatModifierType.Multiplier
                }
            }
        }, cycleModKey);
        hold.TakeCalls = 0;
        var heldBeforeThrow = hold.Held(steel);
        var equipCountBeforeThrow = station.Equipment.Count;
        Assert.Throws<InvalidOperationException>(() =>
            StationCommands.InstallStationGear(cache, items, station, cycleModKey, 0, new int2(1, 1), hold, resolvedBill));
        Assert.Equal(0, hold.TakeCalls);
        Assert.Equal(heldBeforeThrow, hold.Held(steel));
        Assert.Equal(equipCountBeforeThrow, station.Equipment.Count);
        Assert.True(station.Active);

        // Death watch fires once (not duplicated by Deactivate/Activate): 1 for station + 1 for enemy = 2.
        Assert.Equal(2, CountDeathWatches(zone));
        var deathCount = 0;
        station.Death.Subscribe(_ => deathCount++);
        station.Hull.Durability = 0f;
        station.HullDamage.OnNext(1f);
        Assert.Equal(1, deathCount);
        Assert.DoesNotContain(station, zone.Entities);
        Assert.Equal(1, CountDeathWatches(zone)); // only enemy remains
    }

    private static int CountDeathWatches(Zone zone)
    {
        var field = typeof(Zone).GetField("_deathWatches", BindingFlags.NonPublic | BindingFlags.Instance);
        var dict = (System.Collections.IDictionary) field.GetValue(zone);
        return dict.Count;
    }

    [Fact]
    public void BuildShipBillValidationAndNoFreeAmmo()
    {
        var cache = OpenCache();
        var maker = cache.Upsert(new Faction { Name = "Shipwrights", ShortName = "SHP" });
        var steel = new CultRecordKey("commodity:steel");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Steel" }, steel);
        var rounds = new CultRecordKey("commodity:rounds");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "Rounds", MaxStack = 100 }, rounds);

        var yardHullKey = new CultRecordKey("hull:shipyard");
        cache.Upsert(typeof(HullData), new HullData { Name = "Shipyard", HullType = HullType.Station, Shape = Solid(3, 3), Durability = 100, Mass = 100 }, yardHullKey);
        var turretHullKey = new CultRecordKey("hull:turret");
        cache.Upsert(typeof(HullData), new HullData { Name = "Turret", HullType = HullType.Turret, Shape = Solid(3, 3), Durability = 50, Mass = 50 }, turretHullKey);
        var shipHullKey = new CultRecordKey("hull:corvette");
        cache.Upsert(typeof(HullData), new HullData
        {
            Name = "Corvette", HullType = HullType.Ship, Shape = Solid(4, 4), Durability = 50, Mass = 50,
            Hardpoints = { new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() } }
        }, shipHullKey);
        var otherShipHullKey = new CultRecordKey("hull:frigate");
        cache.Upsert(typeof(HullData), new HullData { Name = "Frigate", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 50 }, otherShipHullKey);

        var bayKey = new CultRecordKey("bay:hold");
        cache.Upsert(typeof(CargoBayData), new CargoBayData { Name = "Hold", Shape = new Shape(), InteriorShape = Solid(2, 2), Durability = 10 }, bayKey);
        var ammoGunKey = new CultRecordKey("gear:cannon");
        cache.Upsert(typeof(WeaponItemData), new WeaponItemData
        {
            Name = "Autocannon", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 10,
            Behaviors = { new InstantWeaponData { AmmoType = new CultRecordRef<SimpleCommodityData>(rounds), MagazineSize = 0 } }
        }, ammoGunKey);

        foreach (var (name, designKey) in new[]
        {
            ("Corvette Mk1", shipHullKey),
            ("Hold Mk1", bayKey),
            ("Cannon Mk1", ammoGunKey)
        })
        {
            cache.Upsert(new FactionProductData
            {
                Name = name,
                Design = new CultRecordRef<CraftedItemData>(designKey),
                Manufacturer = maker
            });
        }

        var items = new ItemManager(19u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = NewZone(items, new GalaxyZone { Name = "Test Zone", Owner = null });
        var yard = new OrbitalEntity(items, zone, MintUnbranded(items, yardHullKey), default, new EntitySettings())
        {
            Faction = cache.Get(maker),
            Position = new float3(100, 0, 50)
        };
        var outsiderYard = new OrbitalEntity(items, zone, MintUnbranded(items, yardHullKey), default, new EntitySettings());
        zone.Admit(yard, false);

        var loadout = new Loadout
        {
            Name = "Corvette Loadout",
            Hull = new CultRecordRef<HullData>(shipHullKey),
            Slots =
            {
                new LoadoutSlot { Position = new int2(0, 0), Design = new CultRecordRef<EquippableItemData>(ammoGunKey) },
                new LoadoutSlot { Position = new int2(1, 1), Design = new CultRecordRef<EquippableItemData>(bayKey) }
            },
            WeaponGroups = new[] { new[] { 0 } }
        };
        var turretLoadout = new Loadout { Name = "Turret", Hull = new CultRecordRef<HullData>(turretHullKey) };
        var stationLoadout = new Loadout { Name = "Station", Hull = new CultRecordRef<HullData>(yardHullKey) };

        FactionProductData Choose(CraftedItemData d)
        {
            var key = cache.RefOf(d).Key;
            return cache.GetAll<FactionProductData>().FirstOrDefault(p => p.Design.Key.Equals(key));
        }

        var bill = new BuildBill(new[] { (steel, 5) });
        var hold = new LedgerHold();
        var lotBefore = items.Lots.NextLot;
        var rngBefore = items.Random;

        Assert.Null(StationCommands.BuildShip(items, zone, outsiderYard, shipHullKey, cache.Get(maker), loadout, hold, bill, Choose, float2.zero, new float2(1, 0), true, out var res));
        Assert.Equal(StationCommandRefusal.InvalidShipyard, res.Refusal);

        Assert.Null(StationCommands.BuildShip(items, zone, yard, turretHullKey, cache.Get(maker), turretLoadout, hold, bill, Choose, float2.zero, new float2(1, 0), true, out res));
        Assert.Equal(StationCommandRefusal.InvalidHull, res.Refusal);

        Assert.Null(StationCommands.BuildShip(items, zone, yard, yardHullKey, cache.Get(maker), stationLoadout, hold, bill, Choose, float2.zero, new float2(1, 0), true, out res));
        Assert.Equal(StationCommandRefusal.InvalidHull, res.Refusal);

        Assert.Null(StationCommands.BuildShip(items, zone, yard, otherShipHullKey, cache.Get(maker), loadout, hold, bill, Choose, float2.zero, new float2(1, 0), true, out res));
        Assert.Equal(StationCommandRefusal.LoadoutMismatch, res.Refusal);

        Assert.Null(StationCommands.BuildShip(items, zone, yard, shipHullKey, cache.Get(maker), loadout, hold, bill, null, float2.zero, new float2(1, 0), true, out res));
        Assert.Equal(StationCommandRefusal.MaterializeFailed, res.Refusal);

        Assert.Null(StationCommands.BuildShip(items, zone, yard, shipHullKey, cache.Get(maker), loadout, hold, null, Choose, float2.zero, new float2(1, 0), true, out res));
        Assert.Equal(StationCommandRefusal.InvalidBill, res.Refusal);

        Assert.Null(StationCommands.BuildShip(items, zone, yard, shipHullKey, cache.Get(maker), loadout, hold, bill, Choose, float2.zero, new float2(1, 0), true, out res));
        Assert.Equal(StationCommandRefusal.InsufficientMaterials, res.Refusal);

        Assert.Equal(lotBefore, items.Lots.NextLot);
        Assert.Equal(rngBefore, items.Random);

        hold.TryPut(steel, 10);
        hold.FailTryTake = true;
        var entityCountBefore = zone.Entities.Count;
        Assert.Null(StationCommands.BuildShip(items, zone, yard, shipHullKey, cache.Get(maker), loadout, hold, bill, Choose, float2.zero, new float2(1, 0), true, out res));
        Assert.Equal(StationCommandRefusal.InsufficientMaterials, res.Refusal);
        Assert.Equal(entityCountBefore, zone.Entities.Count);
        Assert.Equal(lotBefore, items.Lots.NextLot);
        Assert.Equal(rngBefore, items.Random);
        hold.FailTryTake = false;

        hold.ThrowTryTake = true;
        Assert.Throws<InvalidOperationException>(() =>
            StationCommands.BuildShip(items, zone, yard, shipHullKey, cache.Get(maker), loadout, hold, bill, Choose, float2.zero, new float2(1, 0), true, out res));
        Assert.Equal(entityCountBefore, zone.Entities.Count);
        Assert.Equal(lotBefore, items.Lots.NextLot);
        Assert.Equal(rngBefore, items.Random);
        hold.ThrowTryTake = false;
        hold.TakeCalls = 0;

        var built = StationCommands.BuildShip(items, zone, yard, shipHullKey, cache.Get(maker), loadout, hold, bill, Choose, new float2(25, -10), new float2(0, -1), true, out res);
        Assert.True(res.Succeeded);
        Assert.NotNull(built);
        Assert.Equal(1, hold.TakeCalls);
        Assert.Equal(5, hold.Held(steel));
        Assert.Contains(built, zone.Entities);
        Assert.Equal(0, built.CountItemsInCargo(rounds));
        Assert.Equal(new float2(125, 40), built.Position.xz);
        Assert.Equal(new float2(0, -1), built.Direction);
    }

    [Fact]
    public void FleetOrderMoveRetargetAndRetreatRestore()
    {
        var cache = OpenCache();
        var hullKey = new CultRecordKey("hull:scout");
        cache.Upsert(typeof(HullData), new HullData { Name = "Scout", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 50 }, hullKey);
        var orbitKey = new CultRecordKey("orbit:patrol");
        cache.Upsert(typeof(OrbitData), new OrbitData { Distance = 50 }, orbitKey);

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var pack = new ZonePack { Orbits = { new CultRecordRef<OrbitData>(orbitKey) } };
        var zone = new Zone(items, new PlanetSettings(), pack, new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        var faction = new Faction { Name = "Blue" };
        var ship = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Faction = faction };
        var enemy = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Faction = new Faction { Name = "Red" }, Position = new float3(200, 0, 0) };
        zone.Admit(ship, piloted: true);
        zone.Admit(enemy, piloted: false);

        var agent = zone.Agents.Single(a => ReferenceEquals(a.Ship, ship));
        var baseline = Assert.IsType<PatrolOrbitsTask>(agent.Task);

        See(ship, enemy);
        zone.Update(0.1f);
        Assert.Same(enemy, ship.Target.Value.Entity);

        var pointA = new float2(500, 0);
        var pointB = new float2(-400, 300);
        Assert.True(zone.IssueOrder(ship, FleetOrder.MoveTo(pointA, 15f)));
        zone.Update(0.1f); // Flight sets MoveToPointTask(A); CombatState -> _rootState
        Assert.True(ship.Target.Value.IsNone);
        var moveA = Assert.IsType<MoveToPointTask>(agent.Task);
        Assert.Equal(pointA, moveA.Point);

        zone.Update(0.1f); // _rootState -> MoveToPointState(A)
        zone.Update(0.1f); // MoveToPointState(A).Update aims toward A (+X)
        var aimTowardA = ship.Command.Aim;
        Assert.True(aimTowardA.HasValue && aimTowardA.Value.x > 0.5f);

        // Retarget to B mid-flight: MoveToPointState updates Point and steers toward B on the VERY FIRST tick (t=1).
        var currentStateField = typeof(Agent).GetField("_currentState", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.True(zone.IssueOrder(ship, FleetOrder.MoveTo(pointB, 15f)));
        zone.Update(0.1f); // t=1: steers toward B immediately without bouncing through _rootState
        var moveB = Assert.IsType<MoveToPointTask>(agent.Task);
        Assert.Equal(pointB, moveB.Point);
        var activeState = Assert.IsType<MoveToPointState>(currentStateField.GetValue(agent));
        Assert.Equal(pointB, activeState.Point);
        Assert.True(ship.Command.Aim.HasValue && ship.Command.Aim.Value.x < 0f);

        // Arrival clears MoveTo and restores Baseline.
        ship.Position = new float3(pointB.x + 5f, 0, pointB.y);
        zone.Update(0.1f);
        Assert.Null(zone.OrderOf(ship));
        Assert.Same(baseline, agent.Task);

        // Retreat also overrides, then clears on arrival and restores Baseline.
        var retreatPoint = new float2(-900, 0);
        Assert.True(zone.IssueOrder(ship, FleetOrder.Retreat(retreatPoint, 20f)));
        zone.Update(0.1f);
        Assert.True(ship.Target.Value.IsNone);
        Assert.IsType<MoveToPointTask>(agent.Task);

        ship.Position = new float3(retreatPoint.x, 0, retreatPoint.y + 10f);
        zone.Update(0.1f);
        Assert.Null(zone.OrderOf(ship));
        Assert.Same(baseline, agent.Task);
    }

    [Fact]
    public void FleetOrderFocusFireValidatedForMinionAndDriver()
    {
        var cache = OpenCache();
        var hullKey = new CultRecordKey("hull:fighter");
        cache.Upsert(typeof(HullData), new HullData { Name = "Fighter", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 50 }, hullKey);
        var orbitKey = new CultRecordKey("orbit:patrol");
        cache.Upsert(typeof(OrbitData), new OrbitData { Distance = 50 }, orbitKey);

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var pack = new ZonePack { Orbits = { new CultRecordRef<OrbitData>(orbitKey) } };
        var zone = new Zone(items, new PlanetSettings(), pack, new GalaxyZone { Name = "Test Zone", Owner = null }, null);

        Assert.Null(zone.FlightOf((Ship) null));
        Assert.Null(zone.FlightOf((Faction) null));

        var outsider = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings());
        Assert.Throws<InvalidOperationException>(() => zone.EnsureAgent(outsider));

        var allyFaction = new Faction
        {
            Name = "Allies",
            Doctrine = new FactionDoctrine { EngageOn = EngageOn.Never }
        };
        var ally2Faction = new Faction { Name = "Allies2" };
        var enemyFaction = new Faction { Name = "Enemies" };

        var lead = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Faction = allyFaction, Position = new float3(0, 0, 0) };
        var wing = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Faction = allyFaction, Position = new float3(-50, 0, 0) };
        var driverShip = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Faction = ally2Faction, Position = new float3(20, 0, 0) };
        var driverMate = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Faction = ally2Faction, Position = new float3(25, 0, 0) };
        var soloShip = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Position = new float3(40, 0, 0) };
        var enemy = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Faction = enemyFaction, Position = new float3(300, 0, 0) };

        zone.Admit(lead, piloted: true);
        zone.Admit(wing, piloted: true);
        zone.Admit(driverShip, piloted: false);
        zone.Admit(driverMate, piloted: false);
        zone.Admit(soloShip, piloted: false);
        zone.Admit(enemy, piloted: false);

        var driver = new StubSideDriver("einherjar-side");
        driver.Ships.Add(driverShip);
        driver.Ships.Add(driverMate);
        zone.ReplaceAgentWithDriver(driverShip, driver);
        zone.ReplaceAgentWithDriver(driverMate, driver);

        var enemyContact = PilotView.Handle(enemy);
        var leadAgent = zone.Agents.Single(a => ReferenceEquals(a.Ship, lead));
        var wingAgent = zone.Agents.Single(a => ReferenceEquals(a.Ship, wing));
        var wingBaseline = wingAgent.Task;

        // Untracked contact refused for Flight ships, driver ships, and unpiloted solo ships.
        Assert.False(zone.IssueOrder(lead, FleetOrder.FocusFire(enemyContact)));
        Assert.False(zone.IssueOrder(driverShip, FleetOrder.FocusFire(enemyContact)));
        Assert.False(zone.IssueOrder(soloShip, FleetOrder.FocusFire(enemyContact)));

        // Sidemate on same IZoneSideDriver is excluded by IsVisibleToSide even with hostile IffOverride.
        driverShip.SetIff(driverMate, true);
        See(driverShip, driverMate);
        Assert.False(zone.IssueOrder(driverShip, FleetOrder.FocusFire(PilotView.Handle(driverMate))));

        // Only lead sees enemy: both lead and wing can accept FocusFire, lead designates, wing gets bearing-only FollowTask.
        See(lead, enemy);
        Assert.True(zone.IssueOrder(wing, FleetOrder.MoveTo(new float2(1000, 1000), 10f)));
        zone.Update(0.1f);
        Assert.IsType<MoveToPointTask>(wingAgent.Task);

        Assert.True(zone.IssueOrder(lead, FleetOrder.FocusFire(enemyContact)));
        Assert.True(zone.IssueOrder(wing, FleetOrder.FocusFire(enemyContact)));
        zone.Update(0.1f);

        Assert.Same(enemy, lead.Target.Value.Entity);
        Assert.True(wing.Target.Value.IsNone);
        var follow = Assert.IsType<FollowTask>(wingAgent.Task);
        Assert.Equal(enemyContact, follow.Anchor);

        // IffOverride == false refuses/clears FocusFire.
        wing.SetIff(enemy, false);
        zone.Update(0.1f);
        Assert.Null(zone.OrderOf(wing));
        Assert.Same(wingBaseline, wingAgent.Task);
        Assert.False(zone.IssueOrder(wing, FleetOrder.FocusFire(enemyContact)));

        // Driver and solo ships accept FocusFire once tracked, and prune on loss.
        See(driverShip, enemy);
        See(soloShip, enemy);
        Assert.True(zone.IssueOrder(driverShip, FleetOrder.FocusFire(enemyContact)));
        Assert.True(zone.IssueOrder(soloShip, FleetOrder.FocusFire(enemyContact)));

        zone.Update(0.1f);
        Assert.NotNull(zone.OrderOf(driverShip));
        Assert.NotNull(zone.OrderOf(soloShip));

        driverShip.VisibleEnemies.Remove(enemy);
        soloShip.VisibleEnemies.Remove(enemy);
        zone.Update(0.1f);
        Assert.Null(zone.OrderOf(driverShip));
        Assert.Null(zone.OrderOf(soloShip));

        // RebindSide clears FocusFire so no stale order targets a new ally.
        Assert.NotNull(zone.OrderOf(lead));
        zone.RebindSide(lead, enemyFaction);
        Assert.Null(zone.OrderOf(lead));

        // Zone.Remove clears FleetOrder and detaches driver.
        See(driverShip, enemy);
        Assert.True(zone.IssueOrder(driverShip, FleetOrder.FocusFire(enemyContact)));
        Assert.NotNull(zone.OrderOf(driverShip));
        Assert.True(zone.Remove(driverShip));
        Assert.Null(zone.OrderOf(driverShip));
        Assert.Equal(1, driver.RemovedCalls);

        // EnsureAgent and ReplaceAgentWithDriver clear stale FleetOrders on pilot swap.
        var swapped = new Ship(items, zone, MintUnbranded(items, hullKey), new EntitySettings()) { Faction = ally2Faction };
        zone.Admit(swapped, piloted: false);
        var driver2 = new StubSideDriver("swap-side");
        driver2.Ships.Add(swapped);
        Assert.True(zone.IssueOrder(swapped, FleetOrder.MoveTo(new float2(100, 0), 10f)));
        zone.ReplaceAgentWithDriver(swapped, driver2);
        Assert.Null(zone.OrderOf(swapped));
        Assert.Null(zone.FlightOf(swapped));

        Assert.True(zone.IssueOrder(swapped, FleetOrder.MoveTo(new float2(200, 0), 10f)));
        var ensured = zone.EnsureAgent(swapped);
        Assert.NotNull(ensured);
        Assert.Null(zone.OrderOf(swapped));
        Assert.NotNull(zone.FlightOf(swapped));
        Assert.Equal(1, driver2.RemovedCalls);
    }
}
