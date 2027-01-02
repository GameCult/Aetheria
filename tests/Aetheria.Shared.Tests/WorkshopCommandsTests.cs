using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using Xunit;
using static CultMath.math;
using int2 = CultMath.int2;

public sealed class WorkshopCommandsTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-workshop-");
    private string _root => _temp.Path;

    public void Dispose() => _temp.Dispose();

    private static Shape Solid(int width, int height)
    {
        var shape = new Shape(width, height);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private sealed class Harness
    {
        public CultCache Cache;
        public ItemManager Items;
        public Zone Zone;
        public Faction Faction;
        public SimpleCommodityData Ore;
        public SimpleCommodityData Ingot;
        public CompoundCommodityData EmitterPart;
        public CompoundCommodityData CasingPart;
        public CompoundCommodityData UnstrippedAssembly;
        public GearData RefineryDesign;
        public GearData FabDesign;
        public GearData AssemblyDesign;
        public GearData WorkshopDesign;
        public GearData BackwaterWorkshopDesign;
        public GearData LaserDesign;
        public GearData ShieldDesign;
        public GearData TurretDesign;
        public GearData BoosterDesign;
        public GearData CockpitDesign;
        public ConsumableItemData RepairPillDesign;
        public HullData StationHull;
        public HullData ShipHull;
        public IngredientBayData IngredientBay;
        public ProductBayData ProductBay;
        public CargoBayData StockBay;
        public CargoBayData SmallStockBay;
        public DockingBayData DockingBay;
        public PerformanceStat LaserDamage;
        public PerformanceStat LaserVelocity;
        public PerformanceStat ShieldCapacity;
        public PerformanceStat BoosterModifier;
    }

    private Harness CreateHarness(bool withRunStore = false)
    {
        var h = new Harness();
        var catalogPath = Path.Combine(_root, "Aetheria.cc");
        var runPath = withRunStore ? Path.Combine(_root, "run.cc") : null;
        h.Cache = AetheriaStores.Open(catalogPath, runPath, catalogWritable: true);
        h.Cache.Upsert(new VerseGrammar { Revision = 1 });
        h.Faction = new Faction { Name = "Orbital Works", ShortName = "OW" };
        h.Cache.Upsert(h.Faction);

        h.Ore = new SimpleCommodityData { Name = "Raw Ore", Shape = Solid(1, 1), Price = 5, MaxStack = 50 };
        h.Cache.Upsert(h.Ore);
        h.Ingot = new SimpleCommodityData { Name = "Refined Ingot", Shape = Solid(1, 1), Price = 10, MaxStack = 50 };
        h.Cache.Upsert(h.Ingot);

        h.EmitterPart = new CompoundCommodityData { Name = "Emitter Assembly", Shape = Solid(1, 1), Price = 40, MaxStack = 5 };
        h.Cache.Upsert(h.EmitterPart);
        h.CasingPart = new CompoundCommodityData { Name = "Alloy Casing", Shape = Solid(1, 1), Price = 30, MaxStack = 5 };
        h.Cache.Upsert(h.CasingPart);
        h.UnstrippedAssembly = new CompoundCommodityData
        {
            Name = "Subassembly Block",
            Shape = Solid(1, 1),
            Price = 50,
            MaxStack = 5,
            Roles = { new ItemRole { Name = "emitter", Count = 1 } }
        };
        h.Cache.Upsert(h.UnstrippedAssembly);

        h.RefineryDesign = new GearData { Name = "Refinery", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10, Behaviors = { new FacilityData() } };
        h.Cache.Upsert(h.RefineryDesign);
        h.FabDesign = new GearData { Name = "Fabrication Line", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10, Behaviors = { new FacilityData() } };
        h.Cache.Upsert(h.FabDesign);
        h.AssemblyDesign = new GearData { Name = "Assembly Line", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10, Behaviors = { new FacilityData() } };
        h.Cache.Upsert(h.AssemblyDesign);

        h.WorkshopDesign = new GearData
        {
            Name = "Precision Workshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new WorkshopData { MaxQuality = 1f } }
        };
        h.Cache.Upsert(h.WorkshopDesign);

        h.BackwaterWorkshopDesign = new GearData
        {
            Name = "Backwater Workshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = -1f, OptimalTemperature = 280f, MaximumTemperature = 1000f, PlateauWidth = 560f,
            Behaviors = { new WorkshopData { MaxQuality = 0.60f } }
        };
        h.Cache.Upsert(h.BackwaterWorkshopDesign);

        h.LaserDamage = new PerformanceStat
        {
            Min = 10f, Max = 100f,
            Terms = { new StatTerm { Source = StatSource.Quality, Role = "emitter", Exponent = 1f } }
        };
        h.LaserVelocity = new PerformanceStat
        {
            Min = 100f, Max = 1000f,
            Terms = { new StatTerm { Source = StatSource.Quality, Role = "emitter", Exponent = 1f } }
        };
        h.LaserDesign = new GearData
        {
            Name = "Pulse Laser", Hardpoint = HardpointType.Energy, Shape = Solid(2, 1), Price = 100, Durability = 20,
            MinimumTemperature = 0f, OptimalTemperature = 280f, MaximumTemperature = 500f, PlateauWidth = 100f, Conductivity = 1f, ThermalResilience = 100f,
            Roles = { new ItemRole { Name = "emitter", Count = 1 }, new ItemRole { Name = "casing", Count = 1 } },
            Behaviors =
            {
                new InstantWeaponData
                {
                    Damage = h.LaserDamage,
                    Velocity = h.LaserVelocity,
                    MinRange = new PerformanceStat { Min = 0f, Max = 0f },
                    Range = new PerformanceStat { Min = 1000f, Max = 1000f },
                    Cooldown = new PerformanceStat { Min = 0.5f, Max = 0.5f },
                    Count = new PerformanceStat { Min = 1f, Max = 1f },
                    BurstTime = new PerformanceStat { Min = 0f, Max = 0f },
                    Energy = new PerformanceStat { Min = 0f, Max = 0f },
                    Heat = new PerformanceStat { Min = 0f, Max = 0f },
                    Visibility = new PerformanceStat { Min = 0f, Max = 0f },
                    Spread = new PerformanceStat { Min = 0f, Max = 0f }
                }
            }
        };
        h.Cache.Upsert(h.LaserDesign);

        h.ShieldCapacity = new PerformanceStat
        {
            Min = 50f, Max = 250f,
            Terms =
            {
                new StatTerm { Source = StatSource.Quality, Role = "emitter", Exponent = 1f },
                new StatTerm { Source = StatSource.Heat, Exponent = 1f },
                new StatTerm { Source = StatSource.Durability, Exponent = 1f }
            }
        };
        h.ShieldDesign = new GearData
        {
            Name = "Aegis Shield", Hardpoint = HardpointType.Shield, Shape = Solid(1, 1), Price = 120, Durability = 20,
            MinimumTemperature = -50f, OptimalTemperature = 20f, MaximumTemperature = 90f, PlateauWidth = 0f,
            Roles = { new ItemRole { Name = "emitter", Count = 1 }, new ItemRole { Name = "casing", Count = 1 } },
            Behaviors =
            {
                new ShieldData
                {
                    Capacity = h.ShieldCapacity,
                    Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                    EnergyUsage = new PerformanceStat { Min = 0f, Max = 0f },
                    RefillDuration = new PerformanceStat { Min = 1f, Max = 1f },
                    RestoreDuration = new PerformanceStat { Min = 1f, Max = 1f }
                }
            }
        };
        h.Cache.Upsert(h.ShieldDesign);

        h.TurretDesign = new GearData
        {
            Name = "Turret Brain", Hardpoint = HardpointType.ControlModule, Shape = Solid(1, 1), Price = 50, Durability = 10,
            MinimumTemperature = 0f, OptimalTemperature = 280f, MaximumTemperature = 500f, PlateauWidth = 100f, Conductivity = 1f, ThermalResilience = 100f,
            Behaviors = { new TurretControllerData() }
        };
        h.Cache.Upsert(h.TurretDesign);

        h.BoosterModifier = new PerformanceStat
        {
            Min = 1f, Max = 2f,
            Terms = { new StatTerm { Source = StatSource.Quality, Exponent = 1f } }
        };
        h.BoosterDesign = new GearData
        {
            Name = "Calibration Coil", Hardpoint = HardpointType.Sensors, Shape = Solid(1, 1), Price = 50, Durability = 10,
            MinimumTemperature = 0f, OptimalTemperature = 280f, MaximumTemperature = 500f, PlateauWidth = 100f, Conductivity = 1f, ThermalResilience = 100f,
            Roles = { new ItemRole { Name = "emitter", Count = 1 } },
            Behaviors =
            {
                new StatModifierData
                {
                    Stat = new StatReference { Target = nameof(InstantWeaponData), Stat = nameof(WeaponData.Damage) },
                    Modifier = h.BoosterModifier,
                    Type = StatModifierType.Multiplier
                }
            }
        };
        h.Cache.Upsert(h.BoosterDesign);

        h.CockpitDesign = new GearData
        {
            Name = "Command Pod", Hardpoint = HardpointType.ControlModule, Shape = Solid(1, 1), Price = 80, Durability = 15,
            Roles = { new ItemRole { Name = "emitter", Count = 1 } },
            Behaviors = { new CockpitData() }
        };
        h.Cache.Upsert(h.CockpitDesign);

        h.RepairPillDesign = new ConsumableItemData
        {
            Name = "Patch Kit", Shape = Solid(1, 1), Price = 10, Stackable = true, Duration = 1f,
            Roles = { new ItemRole { Name = "emitter", Count = 1 } }
        };
        h.Cache.Upsert(h.RepairPillDesign);

        h.IngredientBay = new IngredientBayData { Name = "Ingredients Hold", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        h.Cache.Upsert(h.IngredientBay);
        h.ProductBay = new ProductBayData { Name = "Products Hold", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        h.Cache.Upsert(h.ProductBay);
        h.StockBay = new CargoBayData { Name = "Stock Hold", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        h.Cache.Upsert(h.StockBay);
        h.SmallStockBay = new CargoBayData { Name = "Small Hold", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), Durability = 10 };
        h.Cache.Upsert(h.SmallStockBay);
        h.DockingBay = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(4, 4), Durability = 10 };
        h.Cache.Upsert(h.DockingBay);

        h.StationHull = new HullData
        {
            Name = "Works Station", HullType = HullType.Station, Shape = Solid(10, 10), Price = 5000, Durability = 100, Mass = 5000, SpecificHeat = 1f, Conductivity = 1f,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(3, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(4, 1), Shape = Solid(1, 1) }
            }
        };
        h.Cache.Upsert(h.StationHull);

        h.ShipHull = new HullData
        {
            Name = "Courier", HullType = HullType.Ship, Shape = Solid(8, 8), Price = 1000, Durability = 50, Armor = 10, Mass = 100, SpecificHeat = 1f, Conductivity = 1f,
            Roles = { new ItemRole { Name = "casing", Count = 1 } },
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Energy, Position = new int2(1, 1), Shape = Solid(2, 1) },
                new HardpointData { Type = HardpointType.Shield, Position = new int2(3, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.ControlModule, Position = new int2(4, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(5, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.ControlModule, Position = new int2(6, 1), Shape = Solid(1, 1) }
            }
        };
        h.Cache.Upsert(h.ShipHull);

        // Recipes: Ore (raw) -> Ingot (Refinery) -> EmitterPart & CasingPart (Fabrication Line) -> Laser & Shield (Assembly Line)
        UpsertRecipe(h.Cache, h.Ore, h.RefineryDesign, cycle: 10f, inputs: null, fills: new[] { "ore" });
        UpsertRecipe(h.Cache, h.Ingot, h.RefineryDesign, cycle: 10f, roleInputs: new[] { ("ore", 1) }, fills: new[] { "metal" });
        UpsertRecipe(h.Cache, h.EmitterPart, h.FabDesign, cycle: 10f, roleInputs: new[] { ("metal", 1) }, fills: new[] { "emitter" });
        UpsertRecipe(h.Cache, h.CasingPart, h.FabDesign, cycle: 10f, roleInputs: new[] { ("metal", 1) }, fills: new[] { "casing" });
        UpsertRecipe(h.Cache, h.UnstrippedAssembly, h.FabDesign, cycle: 10f, inputs: new (ItemData, int)[] { (h.Ingot, 1) });
        UpsertRecipe(h.Cache, h.LaserDesign, h.AssemblyDesign, cycle: 10f);
        UpsertRecipe(h.Cache, h.ShieldDesign, h.AssemblyDesign, cycle: 10f);

        h.Items = new ItemManager(17u, h.Cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        h.Zone = new Zone(h.Items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone" }, null);
        return h;
    }

    private static void UpsertRecipe(CultCache cache, ItemData output, GearData facility, float cycle = 10f,
        (ItemData item, int count)[] inputs = null, (string role, int count)[] roleInputs = null, string[] fills = null)
    {
        var outputRef = cache.RefOf(output);
        var recipe = new RecipeData
        {
            Output = outputRef,
            OutputCount = 1,
            Cycle = cycle,
            Facility = cache.RefOf<ItemData>(facility),
            Inputs = inputs?.Select(i => new CommodityCount { Commodity = cache.RefOf(i.item), Count = i.count }).ToList() ?? new List<CommodityCount>(),
            RoleInputs = roleInputs?.Select(r => new ItemRole { Name = r.role, Count = r.count }).ToList() ?? new List<ItemRole>(),
            Fills = fills?.ToList() ?? new List<string>()
        };
        cache.Upsert(typeof(RecipeData), recipe, RecipeData.KeyOf(outputRef.Key));
    }

    private static EquippableItem MintEquippable(Harness h, EquippableItemData design, float quality, params RoleFill[] roles)
    {
        var itemRef = h.Cache.RefOf<ItemData>(design);
        var lot = h.Items.Lots.Add(new Lot
        {
            Design = itemRef,
            Origin = new Attributed { Faction = h.Cache.RefOf(h.Faction) },
            Quality = quality,
            Roles = roles.ToList()
        });
        return new EquippableItem { Data = itemRef, Durability = design.Durability, Lot = lot };
    }

    private static CompoundCommodity MintCompound(Harness h, CompoundCommodityData design, float quality, int qty = 1, params RoleFill[] roles)
    {
        var itemRef = h.Cache.RefOf<ItemData>(design);
        var lot = h.Items.Lots.Add(new Lot
        {
            Design = itemRef,
            Origin = new Attributed { Faction = h.Cache.RefOf(h.Faction) },
            Quality = quality,
            Roles = roles.ToList()
        });
        return new CompoundCommodity { Data = itemRef, Lot = lot, Quantity = qty };
    }

    private OrbitalEntity BuildStation(Harness h, bool withWorkshop = true, float workshopQuality = 0.95f, bool backwaterWorkshop = false, bool admit = true)
    {
        var station = new OrbitalEntity(h.Items, h.Zone, MintEquippable(h, h.StationHull, 1f), default, new EntitySettings()) { Faction = h.Faction };
        if (withWorkshop)
        {
            var wsDesign = backwaterWorkshop ? h.BackwaterWorkshopDesign : h.WorkshopDesign;
            Assert.True(station.TryEquip(MintEquippable(h, wsDesign, workshopQuality)));
        }
        Assert.True(station.TryEquip(MintEquippable(h, h.DockingBay, 1f)));
        Assert.True(station.TryEquip(MintEquippable(h, h.IngredientBay, 1f)));
        Assert.True(station.TryEquip(MintEquippable(h, h.ProductBay, 1f)));
        Assert.True(station.TryEquip(MintEquippable(h, h.StockBay, 1f)));
        if (admit) h.Zone.Admit(station, piloted: false);
        return station;
    }

    private Ship BuildShip(Harness h, EquippableItem hull = null, bool withStockBay = true)
    {
        var ship = new Ship(h.Items, h.Zone, hull ?? MintEquippable(h, h.ShipHull, 0.8f), new EntitySettings());
        if (withStockBay) Assert.True(ship.TryEquip(MintEquippable(h, h.StockBay, 1f), new int2(6, 6)));
        return ship;
    }

    [Fact]
    public void EndToEndProducedChainCrossCategoryRetrofitAndFullLineage()
    {
        var h = CreateHarness();
        var station = BuildStation(h, withWorkshop: true, workshopQuality: 0.95f, admit: false);

        // Install Refinery (ingots), two Fabrication Lines (0.95 & 0.35), and Assembly Lines (0.35 & 0.45 sleeper)
        var refinery = MintEquippable(h, h.RefineryDesign, 0.80f);
        Tooling.Tool(h.Cache, refinery, h.Cache.Get<RecipeData>(RecipeData.KeyOf(h.Cache.RefOf(h.Ingot).Key)));
        Assert.True(station.TryEquip(refinery));
        h.Zone.Admit(station, piloted: false);

        var fabHigh = MintEquippable(h, h.FabDesign, 0.95f);
        Tooling.Tool(h.Cache, fabHigh, h.Cache.Get<RecipeData>(RecipeData.KeyOf(h.Cache.RefOf(h.EmitterPart).Key)));
        var fabLow = MintEquippable(h, h.FabDesign, 0.35f);
        Tooling.Tool(h.Cache, fabLow, h.Cache.Get<RecipeData>(RecipeData.KeyOf(h.Cache.RefOf(h.CasingPart).Key)));
        var assemblyLow = MintEquippable(h, h.AssemblyDesign, 0.35f);
        Tooling.Tool(h.Cache, assemblyLow, h.Cache.Get<RecipeData>(RecipeData.KeyOf(h.Cache.RefOf(h.LaserDesign).Key)));

        var hold = new EntityHold(station);
        var oreKey = h.Cache.RefOf(h.Ore).Key;
        var ingotKey = h.Cache.RefOf(h.Ingot).Key;
        var emitterKey = h.Cache.RefOf(h.EmitterPart).Key;
        var casingKey = h.Cache.RefOf(h.CasingPart).Key;
        var laserKey = h.Cache.RefOf(h.LaserDesign).Key;
        var shieldKey = h.Cache.RefOf(h.ShieldDesign).Key;

        // 1. Raw simple ore -> Refinery -> simple ingot (4 ingots: 1 high emitter + 1 low emitter + 2 low casings)
        Assert.True(StationWants.RoleBays(station, BayRole.Ingredients).First().TryStore(new SimpleCommodity { Data = h.Cache.RefOf<ItemData>(h.Ore), Quantity = 10 }));
        var (_, stallIngot) = Production.Advance(h.Cache, Tooling.RunList(station, refinery), null, 40.0, hold, refinery.Lot);
        Assert.Equal(Stall.None, stallIngot);
        Assert.True(hold.Held(ingotKey) >= 4);

        // Move ingots into Ingredients bay so Fabrication lines can consume them
        var ingBay = StationWants.RoleBays(station, BayRole.Ingredients).First();
        foreach (var prodBay in StationWants.RoleBays(station, BayRole.Products).ToArray())
        {
            foreach (var item in prodBay.Cargo.Keys.Where(i => i.Data.Key.Equals(ingotKey)).ToArray())
                Assert.True(prodBay.TryTransferItem(ingBay, item, ((ICommodityStack) item).Quantity));
        }

        // 2. Fabrication Line (0.95) -> high-grade Emitter CompoundCommodity; (0.35) -> low-grade Casing & low-grade Emitter
        var (fabRun1, fabStall1) = Production.Advance(h.Cache, new[] { h.Cache.Get<RecipeData>(RecipeData.KeyOf(emitterKey)) }, null, 10.0, hold, fabHigh.Lot);
        Assert.Equal(Stall.None, fabStall1);
        Assert.Equal(0, fabRun1.Progress);
        var highEmitterStack = StationWants.RoleBays(station, BayRole.Products).SelectMany(b => b.Cargo.Keys).OfType<CompoundCommodity>()
            .Single(c => c.Data.Key.Equals(emitterKey) && h.Items.Lots[c.Lot].Quality > 0.90f);
        var highEmitterLot = highEmitterStack.Lot;

        // Move highEmitter to Ingredients for the sleeper shield; produce a 0.35 emitter + 0.35 casing for the cheap laser
        Assert.True(StationWants.RoleBays(station, BayRole.Products).First(b => b.Cargo.ContainsKey(highEmitterStack)).TryTransferItem(ingBay, highEmitterStack, 1));
        Production.Advance(h.Cache, new[] { h.Cache.Get<RecipeData>(RecipeData.KeyOf(emitterKey)) }, null, 10.0, hold, fabLow.Lot);
        Production.Advance(h.Cache, new[] { h.Cache.Get<RecipeData>(RecipeData.KeyOf(casingKey)) }, null, 20.0, hold, fabLow.Lot);
        foreach (var prodBay in StationWants.RoleBays(station, BayRole.Products).ToArray())
        {
            foreach (var item in prodBay.Cargo.Keys.OfType<CompoundCommodity>().Where(c => h.Items.Lots[c.Lot].Quality < 0.50f).ToArray())
                Assert.True(prodBay.TryTransferItem(ingBay, item, item.Quantity));
        }

        // Keep only the 0.35 emitter and 0.35 casing temporarily to assemble the 0.35 laser
        var tempBay = MintEquippable(h, h.SmallStockBay, 1f);
        var ship = BuildShip(h);
        var parkedHigh = ingBay.Remove(highEmitterStack, 1);

        Production.Advance(h.Cache, new[] { h.Cache.Get<RecipeData>(RecipeData.KeyOf(laserKey)) }, null, 10.0, hold, assemblyLow.Lot);
        var producedLaser = StationWants.RoleBays(station, BayRole.Stock).SelectMany(b => b.Cargo.Keys).OfType<EquippableItem>()
            .Single(e => e.Data.Key.Equals(laserKey));
        Assert.Equal(0.35f, h.Items.Lots[producedLaser.Lot].Quality, 3);
        Assert.Equal(0.35f, h.Items.Lots[producedLaser.Lot].QualityForRole("emitter"), 3);

        // Now assemble the 0.45 sleeper shield using the raw 0.95 emitter!
        Assert.True(ingBay.TryStore(parkedHigh));
        var assemblyMid = MintEquippable(h, h.AssemblyDesign, 0.45f);
        Production.Advance(h.Cache, new[] { h.Cache.Get<RecipeData>(RecipeData.KeyOf(shieldKey)) }, null, 10.0, hold, assemblyMid.Lot);
        var sleeperShield = StationWants.RoleBays(station, BayRole.Stock).SelectMany(b => b.Cargo.Keys).OfType<EquippableItem>()
            .Single(e => e.Data.Key.Equals(shieldKey));
        var sleeperShieldLot = sleeperShield.Lot;
        Assert.Equal(0.45f, h.Items.Lots[sleeperShieldLot].Quality, 3);
        Assert.Equal(0.45f, h.Items.Lots[sleeperShieldLot].QualityForRole("emitter"), 3);
        Assert.Equal(0.95f, WorkshopCommands.RawQualityForRole(h.Items.Lots[sleeperShieldLot], "emitter"), 3);

        // Equip laser + turret + booster on ship, put sleeper shield in ship cargo, activate ship in zone, then dock
        StationWants.RoleBays(station, BayRole.Stock).First(b => b.Cargo.ContainsKey(producedLaser)).Remove(producedLaser);
        StationWants.RoleBays(station, BayRole.Stock).First(b => b.Cargo.ContainsKey(sleeperShield)).Remove(sleeperShield);
        Assert.True(ship.TryEquip(producedLaser));
        var turretItem = MintEquippable(h, h.TurretDesign, 1f);
        Assert.True(ship.TryEquip(turretItem));
        var boosterItem = MintEquippable(h, h.BoosterDesign, 1f);
        Assert.True(ship.TryEquip(boosterItem));
        Assert.True(ship.CargoBays[0].TryStore(sleeperShield));

        var enemy = BuildShip(h);
        enemy.Position = new float3(200f, 0f, 0f);
        enemy.Velocity = new float2(0f, 50f);
        h.Zone.Admit(enemy, piloted: false);
        h.Zone.Admit(ship, piloted: false);

        var equippedLaser = ship.Equipment.Single(e => ReferenceEquals(e.EquippableItem, producedLaser));
        var preDamage = equippedLaser.Evaluate(h.LaserDamage);
        Assert.Equal(lerp(10f, 100f, 0.35f), preDamage, 2);

        // Dock ship at station (ship deactivates)
        Assert.NotNull(station.TryDock(ship));
        Assert.True(WorkshopCommands.IsDockedAt(station, ship));

        // Cross-category Workshop retrofit: shield donor -> laser target ("emitter")
        var result = WorkshopCommands.RetrofitFromDonor(station, ship, producedLaser, "emitter", sleeperShield);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(0.95f, result.AssemblyQuality, 3);
        Assert.Equal(new[] { "emitter" }, result.ReplacedRoles);
        Assert.Equal(result.NewLot, producedLaser.Lot);
        Assert.Equal(0.95f, WorkshopCommands.RawQualityForRole(h.Items.Lots[producedLaser.Lot], "emitter"), 3);
        Assert.Equal(0.95f, h.Items.Lots[producedLaser.Lot].QualityForRole("emitter"), 3);
        Assert.DoesNotContain(sleeperShield, ship.CargoBays.SelectMany(b => b.Cargo.Keys));

        // Immediate Evaluate jump while docked!
        var postDamage = equippedLaser.Evaluate(h.LaserDamage);
        Assert.Equal(lerp(10f, 100f, 0.95f), postDamage, 2);
        Assert.True(postDamage > preDamage * 2f);

        // Undock -> Zone.Admit -> Activate refreshes TurretController & StatModifier
        Assert.True(station.TryUndock(ship));
        Assert.True(ship.Active);
        ship.SetTarget(enemy);
        var turret = ship.Equipment.Single(e => ReferenceEquals(e.EquippableItem, turretItem)).Behaviors.OfType<TurretController>().Single();
        turret.Execute(0.02f);
        // With _shotSpeed = lerp(100, 1000, 0.95) = 955 vs 415, intercept lead z = enemyVel.y * t is smaller (~50 * 200/955 / 200 ~= 0.052 vs 0.12)
        Assert.InRange(ship.Aim.z, 0.03f, 0.08f);

        // StatModifier applies updated damage scale after Activate + Zone.Update (UpdatePerformance + Execute/Update)
        h.Zone.Update(0.02f);
        Assert.Equal(lerp(10f, 100f, 0.95f) * 2f, equippedLaser.Evaluate(h.LaserDamage), 1);

        // Reachable closes over laser, sleeper shield, emitter compound, and fabrication line
        var reachable = h.Items.Lots.Reachable(new[] { producedLaser.Lot });
        Assert.Contains(producedLaser.Lot, reachable.Lots.Keys);
        Assert.Contains(sleeperShieldLot, reachable.Lots.Keys);
        Assert.Contains(highEmitterLot, reachable.Lots.Keys);
        Assert.Contains(fabHigh.Lot, reachable.Lots.Keys);
    }

    [Fact]
    public void StripPartToCargoAndRetrofitFromPartPreservesRawQualityAndLineage()
    {
        var h = CreateHarness();
        var station = BuildStation(h, withWorkshop: true, workshopQuality: 0.95f);
        var ship = BuildShip(h, withStockBay: false);
        // Tight 2x2 bay where donor takes 2x1 and only 2 cells remain free (or fill 2 cells so ONLY donor's freed space works)
        var tightBay = MintEquippable(h, h.SmallStockBay, 1f);
        Assert.True(ship.TryEquip(tightBay, new int2(5, 5)));
        var bay = ship.CargoBays[0];
        // Fill 3 of 4 cells; donor shield is 1x1 so bay is 100% full once donor is stored!
        Assert.True(bay.TryStore(MintEquippable(h, h.TurretDesign, 0.5f), new int2(0, 0)));
        Assert.True(bay.TryStore(MintEquippable(h, h.TurretDesign, 0.5f), new int2(1, 0)));
        Assert.True(bay.TryStore(MintEquippable(h, h.TurretDesign, 0.5f), new int2(0, 1)));

        var fabLine = MintEquippable(h, h.FabDesign, 0.95f);
        var emitterRef = h.Cache.RefOf<ItemData>(h.EmitterPart);
        var emitterLot = h.Items.Lots.Add(new Lot
        {
            Design = emitterRef,
            Origin = new Produced { Faction = h.Cache.RefOf(h.Faction), Station = station.Hull.Lot, Facility = fabLine.Lot, Inputs = Array.Empty<int>() },
            Quality = 0.95f,
            Roles = new List<RoleFill>()
        });

        var sleeperShield = MintEquippable(h, h.ShieldDesign, 0.45f,
            new RoleFill { Role = "emitter", Quality = 0.95f, InputLot = emitterLot },
            new RoleFill { Role = "casing", Quality = 0.45f, InputLot = 0 });
        Assert.True(bay.TryStore(sleeperShield, new int2(1, 1)));

        var laser = MintEquippable(h, h.LaserDesign, 0.50f,
            new RoleFill { Role = "emitter", Quality = 0.30f },
            new RoleFill { Role = "casing", Quality = 0.50f });
        Assert.True(ship.TryEquip(laser));

        h.Zone.Admit(ship, piloted: false);
        Assert.NotNull(station.TryDock(ship));

        // StripPartToCargo succeeds even in full bay because donor is removed first and freed slot is reused
        var strip = WorkshopCommands.StripPartToCargo(station, ship, sleeperShield, "emitter");
        Assert.True(strip.Succeeded, strip.Message);
        Assert.NotNull(strip.StrippedPart);
        Assert.Equal(0.95f, h.Items.Lots[strip.StrippedPart.Lot].Quality, 3);
        var partOrigin = Assert.IsType<Produced>(h.Items.Lots[strip.StrippedPart.Lot].Origin);
        Assert.Contains(emitterLot, partOrigin.Inputs);
        Assert.DoesNotContain(sleeperShield, bay.Cargo.Keys);
        Assert.Contains(strip.StrippedPart, bay.Cargo.Keys);

        // RetrofitFromPart refuses an unstripped assembly compound that happens to declare/carry the same role name (no partLot.Roles bypass)
        var ship2 = BuildShip(h);
        var laser2 = MintEquippable(h, h.LaserDesign, 0.50f, new RoleFill { Role = "emitter", Quality = 0.30f });
        Assert.True(ship2.TryEquip(laser2));
        var unstripped = MintCompound(h, h.UnstrippedAssembly, 0.95f, 1, new RoleFill { Role = "emitter", Quality = 0.95f });
        Assert.True(ship2.CargoBays[0].TryStore(unstripped));
        // Undock first ship so second can dock
        Assert.True(station.TryUndock(ship));
        h.Zone.Admit(ship2, piloted: false);
        Assert.NotNull(station.TryDock(ship2));

        var badPartResult = WorkshopCommands.RetrofitFromPart(station, ship2, laser2, "emitter", unstripped);
        Assert.False(badPartResult.Succeeded);
        Assert.Equal(WorkshopRefusal.PartCannotFillRole, badPartResult.Refusal);

        // Put a stack of 2 valid stripped parts (same lot) in ship2 cargo -> consumes 1, keeps 1, preserves lineage
        var partStack = (CompoundCommodity) h.Items.CreateInstance(strip.StrippedPart.Lot);
        partStack.Quantity = 2;
        Assert.True(ship2.CargoBays[0].TryStore(partStack));

        var retrofit = WorkshopCommands.RetrofitFromPart(station, ship2, laser2, "emitter", partStack);
        Assert.True(retrofit.Succeeded, retrofit.Message);
        Assert.Equal(1, partStack.Quantity);
        Assert.Equal(0.95f, WorkshopCommands.RawQualityForRole(h.Items.Lots[laser2.Lot], "emitter"), 3);
        Assert.Equal(strip.StrippedPart.Lot, h.Items.Lots[laser2.Lot].Roles.Single(r => r.Role == "emitter").InputLot);
        var reachable = h.Items.Lots.Reachable(new[] { laser2.Lot });
        Assert.Contains(emitterLot, reachable.Lots.Keys);
        Assert.Contains(fabLine.Lot, reachable.Lots.Keys);
    }

    [Fact]
    public void BackwaterWorkshopCapsAssemblyAndEliteReassembleUnlocksSleeper()
    {
        var h = CreateHarness();

        // ValidateWorkshop rejects non-finite and out-of-range MaxQuality
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0f, 0.009f, 1.5f })
        {
            var badWs = new GearData { Name = "BadWs", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 5, Behaviors = { new WorkshopData { MaxQuality = bad } } };
            Assert.Throws<InvalidOperationException>(() => StatValidation.ValidateWorkshop(badWs.Name, badWs.Behaviors));
            Assert.Throws<InvalidOperationException>(() => h.Cache.Upsert(badWs));
        }

        var backwaterStation = BuildStation(h, withWorkshop: true, workshopQuality: 0.90f, backwaterWorkshop: true);
        var backwaterWs = WorkshopCommands.FindWorkshop(backwaterStation);
        Assert.NotNull(backwaterWs);
        Assert.Equal(0.60f, backwaterWs.AssemblyQuality, 3);

        var ship = BuildShip(h);
        var sleeperShield = MintEquippable(h, h.ShieldDesign, 0.45f,
            new RoleFill { Role = "emitter", Quality = 0.95f },
            new RoleFill { Role = "casing", Quality = 0.45f });
        var donorLaser = MintEquippable(h, h.LaserDesign, 0.90f,
            new RoleFill { Role = "emitter", Quality = 0.95f },
            new RoleFill { Role = "casing", Quality = 0.90f });
        Assert.True(ship.TryEquip(sleeperShield));
        Assert.True(ship.CargoBays[0].TryStore(donorLaser));

        h.Zone.Admit(ship, piloted: false);
        Assert.NotNull(backwaterStation.TryDock(ship));

        // RetrofitFromDonor at backwater workshop sets Quality = 0.60
        var retro = WorkshopCommands.RetrofitFromDonor(backwaterStation, ship, sleeperShield, "casing", donorLaser);
        Assert.True(retro.Succeeded);
        Assert.Equal(0.60f, h.Items.Lots[sleeperShield.Lot].Quality, 3);

        // Reassemble at same 0.60 workshop refuses NoImprovement (<= oldLot.Quality)
        var noImprove = WorkshopCommands.Reassemble(backwaterStation, ship, sleeperShield);
        Assert.False(noImprove.Succeeded);
        Assert.Equal(WorkshopRefusal.NoImprovement, noImprove.Refusal);

        // Elite workshop at 0.95 unlocks the sleeper emitter!
        Assert.True(backwaterStation.TryUndock(ship));
        var eliteStation = BuildStation(h, withWorkshop: true, workshopQuality: 0.95f);
        Assert.NotNull(eliteStation.TryDock(ship));
        var eliteReassemble = WorkshopCommands.Reassemble(eliteStation, ship, sleeperShield);
        Assert.True(eliteReassemble.Succeeded);
        Assert.Equal(0.95f, h.Items.Lots[sleeperShield.Lot].Quality, 3);
        Assert.Equal(0.95f, h.Items.Lots[sleeperShield.Lot].QualityForRole("emitter"), 3);
    }

    [Fact]
    public void RetrofitAllMatchingRolesGuardsDowngradeAndSeedsEffectiveQuality()
    {
        var h = CreateHarness();
        var station = BuildStation(h, withWorkshop: true, workshopQuality: 0.90f);
        var ship = BuildShip(h);

        // Target declares ["emitter", "casing", "lens"], oldLot only has emitter=0.40, casing=0.90 (Quality=0.80 -> EffectiveQuality=0.60)
        var threeRoleGear = new GearData
        {
            Name = "TriRole", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "emitter", Count = 1 }, new ItemRole { Name = "casing", Count = 1 }, new ItemRole { Name = "lens", Count = 1 } }
        };
        h.Cache.Upsert(threeRoleGear);
        var target = MintEquippable(h, threeRoleGear, 0.80f,
            new RoleFill { Role = "emitter", Quality = 0.40f, Id = "keep-id-1" },
            new RoleFill { Role = "casing", Quality = 0.90f, Id = "keep-id-2" });
        Assert.Equal(0.60f, h.Items.Lots[target.Lot].EffectiveQuality(), 3);

        // Donor upgrades emitter (0.70 > 0.40) and would downgrade casing (0.50 <= 0.90) -> must keep casing at 0.90
        var donor = MintEquippable(h, h.LaserDesign, 0.70f,
            new RoleFill { Role = "emitter", Quality = 0.70f, Id = "donor-id-1" },
            new RoleFill { Role = "casing", Quality = 0.50f, Id = "donor-id-2" });
        // Also test NoImprovement when merged EffectiveQuality at low workshop <= oldLot.EffectiveQuality
        var lowStation = BuildStation(h, withWorkshop: true, workshopQuality: 0.50f);
        Assert.True(ship.TryEquip(target));
        Assert.True(ship.CargoBays[0].TryStore(donor));
        h.Zone.Admit(ship, piloted: false);

        Assert.NotNull(lowStation.TryDock(ship));
        var lowAttempt = WorkshopCommands.RetrofitAllMatchingRoles(lowStation, ship, target, donor);
        Assert.False(lowAttempt.Succeeded);
        Assert.Equal(WorkshopRefusal.NoImprovement, lowAttempt.Refusal);
        Assert.Contains(donor, ship.CargoBays[0].Cargo.Keys);
        Assert.True(lowStation.TryUndock(ship));

        // Now dock at 0.90 station and succeed
        Assert.NotNull(station.TryDock(ship));
        var zeroUpgradeDonor = MintEquippable(h, h.LaserDesign, 0.30f,
            new RoleFill { Role = "emitter", Quality = 0.30f },
            new RoleFill { Role = "casing", Quality = 0.30f });
        Assert.True(ship.CargoBays[0].TryStore(zeroUpgradeDonor));
        var noImprove = WorkshopCommands.RetrofitAllMatchingRoles(station, ship, target, zeroUpgradeDonor);
        Assert.False(noImprove.Succeeded);
        Assert.Equal(WorkshopRefusal.NoImprovement, noImprove.Refusal);
        Assert.Contains(zeroUpgradeDonor, ship.CargoBays[0].Cargo.Keys);

        var ok = WorkshopCommands.RetrofitAllMatchingRoles(station, ship, target, donor);
        Assert.True(ok.Succeeded, ok.Message);
        Assert.Equal(new[] { "emitter" }, ok.ReplacedRoles);
        var merged = h.Items.Lots[target.Lot];
        Assert.Equal(0.70f, WorkshopCommands.RawQualityForRole(merged, "emitter"), 3);
        Assert.Equal(0.90f, WorkshopCommands.RawQualityForRole(merged, "casing"), 3);
        // Missing declared role "lens" seeded from oldLot.EffectiveQuality() (0.60), NOT oldLot.Quality (0.80)
        Assert.Equal(0.60f, WorkshopCommands.RawQualityForRole(merged, "lens"), 3);
        Assert.All(merged.Roles, fill => Assert.Equal("", fill.Id));
    }

    [Fact]
    public void RefusesUnsafeTargetsDonorsAndPreservesState()
    {
        var h = CreateHarness();
        var station = BuildStation(h, withWorkshop: true, workshopQuality: 0.95f);
        var noWsStation = BuildStation(h, withWorkshop: false);
        var ship = BuildShip(h);
        var laser = MintEquippable(h, h.LaserDesign, 0.50f, new RoleFill { Role = "emitter", Quality = 0.50f });
        var shield = MintEquippable(h, h.ShieldDesign, 0.90f, new RoleFill { Role = "emitter", Quality = 0.90f });
        var cockpit = MintEquippable(h, h.CockpitDesign, 0.50f, new RoleFill { Role = "emitter", Quality = 0.50f });
        var pill = (ConsumableItem) h.Items.CreateInstance(h.Items.Lots.Add(new Lot
        {
            Design = h.Cache.RefOf<ItemData>(h.RepairPillDesign), Origin = new Attributed(), Quality = 0.8f
        }));
        var simple = new SimpleCommodity { Data = h.Cache.RefOf<ItemData>(h.Ore), Quantity = 5 };
        var compound = MintCompound(h, h.EmitterPart, 0.8f, 1);

        Assert.True(ship.TryEquip(laser));
        Assert.True(ship.TryEquip(cockpit));
        Assert.True(ship.CargoBays[0].TryStore(shield));
        Assert.True(ship.CargoBays[0].TryStore(pill));
        Assert.True(ship.CargoBays[0].TryStore(simple));
        Assert.True(ship.CargoBays[0].TryStore(compound));
        h.Zone.Admit(ship, piloted: false);

        // NotDocked
        Assert.Equal(WorkshopRefusal.NotDocked, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", shield).Refusal);

        // NoWorkshop (missing, disabled, destroyed, Lot <= 0)
        Assert.NotNull(noWsStation.TryDock(ship));
        Assert.Equal(WorkshopRefusal.NoWorkshop, WorkshopCommands.RetrofitFromDonor(noWsStation, ship, laser, "emitter", shield).Refusal);
        Assert.True(noWsStation.TryUndock(ship));

        Assert.NotNull(station.TryDock(ship));
        var wsEquipped = station.Equipment.Single(e => StationKinds.IsWorkshop(h.Items.GetData(e.EquippableItem)));
        wsEquipped.Enabled.Value = false;
        Assert.Equal(WorkshopRefusal.NoWorkshop, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", shield).Refusal);
        wsEquipped.Enabled.Value = true;
        var savedWsDur = wsEquipped.EquippableItem.Durability;
        wsEquipped.EquippableItem.Durability = 0f;
        Assert.Equal(WorkshopRefusal.NoWorkshop, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", shield).Refusal);
        wsEquipped.EquippableItem.Durability = savedWsDur;
        var savedWsLot = wsEquipped.EquippableItem.Lot;
        wsEquipped.EquippableItem.Lot = 0;
        Assert.Equal(WorkshopRefusal.NoWorkshop, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", shield).Refusal);
        wsEquipped.EquippableItem.Lot = savedWsLot;

        // SameItem
        Assert.Equal(WorkshopRefusal.SameItem, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", laser).Refusal);
        Assert.Equal(WorkshopRefusal.SameItem, WorkshopCommands.RetrofitFromPart(station, ship, laser, "emitter", laser).Refusal);

        // UnsupportedTarget
        Assert.Equal(WorkshopRefusal.UnsupportedTarget, WorkshopCommands.RetrofitFromDonor(station, ship, pill, "emitter", shield).Refusal);
        Assert.Equal(WorkshopRefusal.UnsupportedTarget, WorkshopCommands.RetrofitFromDonor(station, ship, simple, "emitter", shield).Refusal);
        Assert.Equal(WorkshopRefusal.UnsupportedTarget, WorkshopCommands.RetrofitFromDonor(station, ship, compound, "emitter", shield).Refusal);
        Assert.Equal(WorkshopRefusal.UnsupportedTarget, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", pill).Refusal);
        Assert.Equal(WorkshopRefusal.UnsupportedTarget, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", simple).Refusal);

        // DonorNotOwned (equipped/hull)
        Assert.Equal(WorkshopRefusal.DonorNotOwned, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", cockpit).Refusal);
        Assert.Equal(WorkshopRefusal.DonorNotOwned, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", ship.Hull).Refusal);

        // EquippedHull and Cockpit permitted as targets
        Assert.True(WorkshopCommands.Reassemble(station, ship, ship.Hull).Succeeded);
        Assert.True(WorkshopCommands.Reassemble(station, ship, cockpit).Succeeded);

        // RoleNotOnTarget, RoleNotOnDonor, PartCannotFillRole, NoFillerDesign
        Assert.Equal(WorkshopRefusal.RoleNotOnTarget, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "nonexistent", shield).Refusal);
        Assert.Equal(WorkshopRefusal.RoleNotOnDonor, WorkshopCommands.StripPartToCargo(station, ship, shield, "nonexistent").Refusal);
        var casingComp = MintCompound(h, h.CasingPart, 0.9f);
        Assert.True(ship.CargoBays[0].TryStore(casingComp));
        Assert.Equal(WorkshopRefusal.PartCannotFillRole, WorkshopCommands.RetrofitFromPart(station, ship, laser, "emitter", casingComp).Refusal);

        // NoFillerDesign: role filled only by simple commodity or no filler
        var customPartRoleGear = new GearData
        {
            Name = "CustomRoleDonor", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 10,
            Roles = { new ItemRole { Name = "ore", Count = 1 } }
        };
        h.Cache.Upsert(customPartRoleGear);
        var oreDonor = MintEquippable(h, customPartRoleGear, 0.8f, new RoleFill { Role = "ore", Quality = 0.8f });
        Assert.True(ship.CargoBays[0].TryStore(oreDonor));
        Assert.Equal(WorkshopRefusal.NoFillerDesign, WorkshopCommands.StripPartToCargo(station, ship, oreDonor, "ore").Refusal);

        // DestroyedItem (target, donor, ship.Hull, station.Hull)
        laser.Durability = 0f;
        Assert.Equal(WorkshopRefusal.DestroyedItem, WorkshopCommands.Reassemble(station, ship, laser).Refusal);
        laser.Durability = 20f;
        shield.Durability = 0f;
        Assert.Equal(WorkshopRefusal.DestroyedItem, WorkshopCommands.RetrofitFromDonor(station, ship, laser, "emitter", shield).Refusal);
        shield.Durability = 20f;
        ship.Hull.Durability = 0f;
        Assert.Equal(WorkshopRefusal.DestroyedItem, WorkshopCommands.Reassemble(station, ship, laser).Refusal);
        ship.Hull.Durability = 50f;
        station.Hull.Durability = 0f;
        Assert.Equal(WorkshopRefusal.DestroyedItem, WorkshopCommands.Reassemble(station, ship, laser).Refusal);
        station.Hull.Durability = 100f;

        // NoCargoRoom on StripPartToCargo restores donor and rewinds NextLot
        var bigFiller = new CompoundCommodityData { Name = "Bulky Emitter", Shape = Solid(2, 2), Price = 10, MaxStack = 1 };
        h.Cache.Upsert(bigFiller);
        UpsertRecipe(h.Cache, bigFiller, h.FabDesign, cycle: 10f, inputs: new (ItemData, int)[] { (h.Ingot, 1) }, fills: new[] { "bulky" });
        var shipTight = BuildShip(h, withStockBay: false);
        var tightBay = MintEquippable(h, h.SmallStockBay, 1f); // 2x2
        Assert.True(shipTight.TryEquip(tightBay, new int2(5, 5)));
        var bulkyDonor = MintEquippable(h, h.ShieldDesign, 0.5f, new RoleFill { Role = "bulky", Quality = 0.9f });
        Assert.True(shipTight.CargoBays[0].TryStore(MintEquippable(h, h.TurretDesign, 0.5f), new int2(0, 0)));
        Assert.True(shipTight.CargoBays[0].TryStore(bulkyDonor, new int2(1, 0)));
        Assert.True(station.TryUndock(ship));
        h.Zone.Admit(shipTight, piloted: false);
        Assert.NotNull(station.TryDock(shipTight));

        var nextLotBefore = h.Items.Lots.NextLot;
        var noRoom = WorkshopCommands.StripPartToCargo(station, shipTight, bulkyDonor, "bulky", h.Cache.RefOf(bigFiller).Key);
        Assert.False(noRoom.Succeeded);
        Assert.Equal(WorkshopRefusal.NoCargoRoom, noRoom.Refusal);
        Assert.Equal(nextLotBefore, h.Items.Lots.NextLot);
        Assert.Contains(bulkyDonor, shipTight.CargoBays[0].Cargo.Keys);
    }

    [Fact]
    public void MidCycleGradedProductionPreservesPendingFieldsSurvivesRunSaveAndAvoidsDeadlock()
    {
        var h = CreateHarness(withRunStore: true);
        var station = BuildStation(h, withWorkshop: false, admit: false);
        var assembly = MintEquippable(h, h.AssemblyDesign, 0.75f);
        var laserRecipe = h.Cache.Get<RecipeData>(RecipeData.KeyOf(h.Cache.RefOf(h.LaserDesign).Key));
        Tooling.Tool(h.Cache, assembly, laserRecipe);
        Assert.True(station.TryEquip(assembly));

        // Replace StockBay with SmallStockBay (2x2) to test fragmented spatial fit
        var stockBayKey = h.Cache.RefOf(h.StockBay).Key;
        var oldStock = station.CargoBays.Single(e => e.EquippableItem.Data.Key.Equals(stockBayKey));
        Assert.NotNull(station.TryUnequip(oldStock));
        var smallStock = MintEquippable(h, h.SmallStockBay, 1f);
        Assert.True(station.TryEquip(smallStock));
        var dummyFacility = MintEquippable(h, h.RefineryDesign, 0.5f);
        Assert.True(station.TryEquip(dummyFacility));
        h.Zone.Admit(station, piloted: false);
        var stockBay = StationWants.RoleBays(station, BayRole.Stock).Single();

        // Fragment 2x2 Stock bay diagonally so 2 cells remain free (Room>=1 by count) yet 2x1 Laser cannot fit spatially
        var blockerA = MintEquippable(h, h.TurretDesign, 0.5f);
        var blockerB = MintEquippable(h, h.TurretDesign, 0.5f);
        Assert.True(stockBay.TryStore(blockerA, new int2(0, 0)));
        Assert.True(stockBay.TryStore(blockerB, new int2(1, 1)));

        var emitterIn = MintCompound(h, h.EmitterPart, 0.90f, 1);
        var casingIn = MintCompound(h, h.CasingPart, 0.70f, 1);
        var ingBay = StationWants.RoleBays(station, BayRole.Ingredients).Single();
        Assert.True(ingBay.TryStore(emitterIn));
        Assert.True(ingBay.TryStore(casingIn));

        var hold = new EntityHold(station);
        var runList = Tooling.RunList(station, assembly);

        // Fragmented Stock bay fails CanPutOutput before consuming inputs
        Assert.False(hold.CanPutOutput(h.Cache.RefOf(h.LaserDesign).Key, 1));
        var (blockedRun, blockedStall) = Production.Advance(h.Cache, runList, null, 5.0, hold, assembly.Lot);
        Assert.Equal(Stall.Room, blockedStall);
        Assert.Null(blockedRun);
        Assert.Equal(1, hold.Held(h.Cache.RefOf(h.EmitterPart).Key));
        Assert.Equal(1, hold.Held(h.Cache.RefOf(h.CasingPart).Key));

        // Clear blockers so cycle starts and runs mid-cycle across multiple ticks (:167)
        stockBay.Remove(blockerA);
        stockBay.Remove(blockerB);
        var (run1, s1) = Production.Advance(h.Cache, runList, null, 3.0, hold, assembly.Lot);
        Assert.Equal(Stall.None, s1);
        Assert.Equal(3.0, run1.Progress, 3);
        Assert.Equal(new[] { emitterIn.Lot, casingIn.Lot }, run1.InputLots);
        Assert.Equal(0.75f, run1.AssemblyQuality, 3);
        Assert.Equal(2, run1.RoleFills.Count);

        var (run2, s2) = Production.Advance(h.Cache, runList, run1, 4.0, hold, assembly.Lot);
        Assert.Equal(Stall.None, s2);
        Assert.Equal(7.0, run2.Progress, 3);
        Assert.Equal(run1.InputLots, run2.InputLots);

        // Save mid-cycle via RunSave.Commit (including null/<=0 guards on another item's Run)
        assembly.Run = run2;
        dummyFacility.Run = new FacilityRun
        {
            Recipe = new CultRecordRef<RecipeData>(RecipeData.KeyOf(h.Cache.RefOf(h.Ingot).Key)),
            Progress = 1.0,
            InputLots = new[] { 0, -1 },
            RoleFills = new List<RoleFill> { null, new RoleFill { Role = "ore", Quality = 0.5f, InputLot = 0 } }
        };
        var game = new SavedGame();
        var savedZone = new SavedZone { Name = "Test Zone", AdjacentZones = Array.Empty<int>(), Factions = Array.Empty<int>(), Owner = -1, Contents = h.Zone.PackZone() };
        RunSave.Commit(h.Cache, game, new[] { savedZone }, h.Items.Lots);
        var pruned = RunSave.Lots(h.Cache);
        Assert.Contains(emitterIn.Lot, pruned.Lots.Keys);
        Assert.Contains(casingIn.Lot, pruned.Lots.Keys);

        // Fill Stock bay diagonally at completion time so TryPutLot fails -> Stall.Room (:169), NextLot rewound, pending fields preserved
        var tempBlockerA = MintEquippable(h, h.TurretDesign, 0.5f);
        var tempBlockerB = MintEquippable(h, h.TurretDesign, 0.5f);
        Assert.True(stockBay.TryStore(tempBlockerA, new int2(0, 0)));
        Assert.True(stockBay.TryStore(tempBlockerB, new int2(1, 1)));
        var nextLotBeforeStall = h.Items.Lots.NextLot;
        var (stalledRun, stallRoom) = Production.Advance(h.Cache, runList, run2, 5.0, hold, assembly.Lot);
        Assert.Equal(Stall.Room, stallRoom);
        Assert.Equal(10.0, stalledRun.Progress, 3);
        Assert.Equal(nextLotBeforeStall, h.Items.Lots.NextLot);
        Assert.Equal(run2.InputLots, stalledRun.InputLots);
        Assert.Equal(run2.AssemblyQuality, stalledRun.AssemblyQuality);

        // Free Stock bay -> retry completes and clears InputLots/RoleFills/AssemblyQuality (:170)
        stockBay.Remove(tempBlockerA);
        stockBay.Remove(tempBlockerB);
        var (doneRun, doneStall) = Production.Advance(h.Cache, runList, stalledRun, 0.0, hold, assembly.Lot);
        Assert.Equal(Stall.None, doneStall);
        Assert.Equal(0.0, doneRun.Progress, 3);
        Assert.Null(doneRun.InputLots);
        Assert.Null(doneRun.RoleFills);
        Assert.Equal(0f, doneRun.AssemblyQuality);

        // TryPutLot rollback on CompoundCommodity: pre-existing stack of mintedLot (qty 4 in maxStack 5, no empty cells)
        // must NOT be mutated if TryPutLot(count=3) fails on overflow!
        var prodBay = StationWants.RoleBays(station, BayRole.Products).Single();
        foreach (var c in prodBay.Data.InteriorShape.Coordinates)
        {
            if (c.x == 0 && c.y == 0) continue;
            Assert.True(prodBay.TryStore(new SimpleCommodity { Data = h.Cache.RefOf<ItemData>(h.Ore), Quantity = 1 }, c));
        }
        var preStack = MintCompound(h, h.EmitterPart, 0.8f, qty: 4);
        Assert.True(prodBay.TryStore(preStack, new int2(0, 0)));
        Assert.False(hold.TryPutLot(h.Cache.RefOf(h.EmitterPart).Key, 3, preStack.Lot));
        Assert.Equal(4, preStack.Quantity);
    }

    [Fact]
    public void ReachableEnqueuesRoleFillInputLotAndClearsRetiredExtracted()
    {
        var ledger = new ProvenanceLedger();
        var facilityLot = ledger.Add(new Lot { Origin = new Attributed(), Quality = 0.9f, Roles = new List<RoleFill>() });
        var hiddenInputLot = ledger.Add(new Lot { Origin = new Attributed(), Quality = 0.95f, Roles = new List<RoleFill>() });
        var retiredLot = ledger.Add(new Lot { Origin = new RetiredExtracted(), Quality = 0.5f, Roles = new List<RoleFill>() });

        // RoleFill.InputLot pointing outside Produced.Inputs
        var producedLot = ledger.Add(new Lot
        {
            Origin = new Produced { Facility = facilityLot, Inputs = Array.Empty<int>() },
            Quality = 0.8f,
            Roles = new List<RoleFill>
            {
                new RoleFill { Role = "emitter", Quality = 0.95f, InputLot = hiddenInputLot },
                new RoleFill { Role = "old", Quality = 0.5f, InputLot = retiredLot }
            }
        });
        // Non-Produced lot with RoleFill pointing to RetiredExtracted
        var attributedLot = ledger.Add(new Lot
        {
            Origin = new Attributed(),
            Quality = 0.7f,
            Roles = new List<RoleFill> { new RoleFill { Role = "ore", Quality = 0.5f, InputLot = retiredLot } }
        });

        var pruned = ledger.Reachable(new[] { producedLot, attributedLot });
        Assert.Contains(hiddenInputLot, pruned.Lots.Keys);
        Assert.DoesNotContain(retiredLot, pruned.Lots.Keys);
        Assert.Equal(hiddenInputLot, pruned[producedLot].Roles[0].InputLot);
        Assert.Equal(0, pruned[producedLot].Roles[1].InputLot);
        Assert.Equal(0, pruned[attributedLot].Roles[0].InputLot);

        // Second Reachable save over the pruned ledger must not throw
        var second = pruned.Reachable(new[] { producedLot, attributedLot });
        Assert.Contains(hiddenInputLot, second.Lots.Keys);
    }

    [Fact]
    public void WorkshopsExcludedFromRecipeFacilitiesAndNeedPartitionsProductsFromStock()
    {
        var h = CreateHarness(withRunStore: true);
        Assert.True(StationKinds.IsWorkshop(h.WorkshopDesign));
        Assert.False(StationKinds.IsRecipeFacility(h.WorkshopDesign));

        // ConsumableItemEffect throws for WorkshopData
        var badPill = new ConsumableItemData { Name = "Workshop Pill", Shape = Solid(1, 1), Price = 1, Behaviors = { new WorkshopData() } };
        var badRef = h.Cache.Upsert(badPill);
        var badLot = h.Items.Lots.Add(new Lot { Design = new CultRecordRef<ItemData>(badRef.Key), Origin = new Attributed(), Quality = 0.5f });
        var pillInst = new ConsumableItem { Data = new CultRecordRef<ItemData>(badRef.Key), Lot = badLot };
        var kindRef = h.Cache.Upsert(new StationKindData { Name = "Workshop Kind" });
        var station = BuildStation(h, withWorkshop: true);
        station.Kind = kindRef;
        Assert.Throws<InvalidOperationException>(() => new ConsumableItemEffect(pillInst, station));

        // Tooling.Deal & RegionClock.AdvanceInstalled leave workshops untouched
        var wsUnit = station.Equipment.Single(e => StationKinds.IsWorkshop(h.Items.GetData(e.EquippableItem))).EquippableItem;
        var savedZone = new SavedZone { Name = "Z0", AdjacentZones = Array.Empty<int>(), Factions = Array.Empty<int>(), Owner = -1, Contents = h.Zone.PackZone() };
        var savedGame = new SavedGame
        {
            InfluenceScale = 1f,
            Factions = new[] { h.Cache.RefOf(h.Faction) },
            Standings = new List<SavedStanding> { new SavedStanding { Faction = h.Cache.RefOf(h.Faction), Relationship = FactionRelationship.Neutral } },
            DiscoveredZones = Array.Empty<int>(),
            VisitedZones = Array.Empty<int>(),
            HomeZones = new Dictionary<int, int>(),
            BossZones = new Dictionary<int, int>()
        };
        RunSave.Commit(h.Cache, savedGame, new[] { savedZone }, h.Items.Lots);
        var galaxy = new Galaxy(h.Cache, savedGame, _ => { });
        galaxy.Zones[0].Contents = h.Zone;
        Tooling.Deal(h.Items, galaxy);
        RegionClock.AdvanceInstalled(station, 60.0);
        Assert.False(wsUnit.Tooling.IsSet());
        Assert.Null(wsUnit.Run);

        // Station tooled ONLY for a weapon recipe (non-commodity) has Need(Products) == 0, OutputBays == Stock,
        // and LoadoutGenerator.FitRoleBays attaches NO ProductBay!
        var weaponStation = new OrbitalEntity(h.Items, h.Zone, MintEquippable(h, h.StationHull, 1f), default, new EntitySettings()) { Faction = h.Faction };
        var assembly = MintEquippable(h, h.AssemblyDesign, 0.8f);
        Tooling.Tool(h.Cache, assembly, h.Cache.Get<RecipeData>(RecipeData.KeyOf(h.Cache.RefOf(h.LaserDesign).Key)));
        Assert.True(weaponStation.TryEquip(assembly));
        Assert.Equal(0, StationWants.Need(weaponStation, BayRole.Products));
        Assert.All(StationWants.OutputBays(weaponStation, h.Cache.RefOf(h.LaserDesign).Key), bay => Assert.Equal(BayRole.Stock, bay.Data.Role));

        h.Cache.Upsert(new FactionProductData { Name = "IngBay Prod", Manufacturer = h.Cache.RefOf(h.Faction), Design = h.Cache.RefOf<CraftedItemData>(h.IngredientBay) });
        h.Cache.Upsert(new FactionProductData { Name = "ProdBay Prod", Manufacturer = h.Cache.RefOf(h.Faction), Design = h.Cache.RefOf<CraftedItemData>(h.ProductBay) });
        var rng = new CultMath.Random(42u);
        var gen = new LoadoutGenerator(ref rng, h.Items, galaxy, galaxy.Zones[0], h.Faction, 1f);
        gen.FitRoleBays(weaponStation);
        Assert.Empty(StationWants.RoleBays(weaponStation, BayRole.Products));
    }

    [Fact]
    public void RefreshLotUpdatesThermalAndDurabilityExponents()
    {
        var h = CreateHarness();
        var ship = BuildShip(h);
        var shield = MintEquippable(h, h.ShieldDesign, 0.25f,
            new RoleFill { Role = "emitter", Quality = 0.25f },
            new RoleFill { Role = "casing", Quality = 0.25f });
        shield.Durability = h.ShieldDesign.Durability * 0.5f;
        Assert.True(ship.TryEquip(shield));
        h.Zone.Admit(ship, piloted: false);

        var equipped = ship.Equipment.Single(e => ReferenceEquals(e.EquippableItem, shield));
        ship.Temperature[equipped.Position.x, equipped.Position.y] = 0f;
        equipped.UpdatePerformance();
        Assert.True(equipped.ThermalPerformance > 0f && equipped.ThermalPerformance < 1f);
        var initialThermalExp = equipped.ThermalExponent;
        var initialDurabilityExp = equipped.DurabilityExponent;
        var initialCap = equipped.Evaluate(h.ShieldCapacity);

        // Swap Lot directly (simulating WorkshopCommands) and call RefreshLot()
        var highLot = h.Items.Lots.Add(new Lot
        {
            Design = shield.Data,
            Origin = new Attributed { Faction = h.Cache.RefOf(h.Faction) },
            Quality = 0.95f,
            Roles = new List<RoleFill>
            {
                new RoleFill { Role = "emitter", Quality = 0.95f },
                new RoleFill { Role = "casing", Quality = 0.95f }
            }
        });
        shield.Lot = highLot;
        equipped.RefreshLot();

        Assert.NotEqual(initialThermalExp, equipped.ThermalExponent);
        Assert.NotEqual(initialDurabilityExp, equipped.DurabilityExponent);
        var expectedThermalExp = lerp(h.Items.GameplaySettings.ThermalQualityMin, h.Items.GameplaySettings.ThermalQualityMax,
            pow(0.95f, h.Items.GameplaySettings.ThermalQualityExponent));
        var expectedDurabilityExp = lerp(h.Items.GameplaySettings.DurabilityQualityMin, h.Items.GameplaySettings.DurabilityQualityMax,
            pow(0.95f, h.Items.GameplaySettings.DurabilityQualityExponent));
        Assert.Equal(expectedThermalExp, equipped.ThermalExponent, 4);
        Assert.Equal(expectedDurabilityExp, equipped.DurabilityExponent, 4);
        Assert.True(equipped.Evaluate(h.ShieldCapacity) > initialCap);
    }
}
