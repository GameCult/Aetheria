using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Xunit;

// Installed facilities run their recipes on screen (aetheria-living-world, cut facility-production): one cycle rule,
// Production.Advance; the inputs of a cycle are taken when it starts and a simple output is stored when it ends. The fixture seats
// a shipped facility design by hand on a station of its own, over the booted catalog (the recipes are the shipped ones), and steps
// Zone.Update by SimClock.GameStep, the on-screen clock.
public sealed class FacilityProductionTests : IDisposable
{
    private const double IronCycle = 600;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aetheria-facilityproduction-" + Guid.NewGuid().ToString("N"));
    private readonly CultCache _cache;

    public FacilityProductionTests()
    {
        Directory.CreateDirectory(_root);
        _cache = Open("catalog.cc");
        Add(_cache);
    }

    public void Dispose()
    {
        _cache.Dispose();
        Directory.Delete(_root, true);
    }

    private CultCache Open(string name)
    {
        var path = Path.Combine(_root, name);
        File.Copy(TestCatalog.Repo, path);
        var cache = new CultCache(TestCatalog.Registry());
        cache.AddBackingStore(new SingleFileMessagePackBackingStore(path), AetheriaStores.CatalogTypes);
        return cache;
    }

    private static Shape Solid(int width, int height)
    {
        var shape = new Shape(width, height);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    // A hull with one 2x2 Facility row, a bay the size of one cell (a Pocket) and a bay of sixteen (a Crate), and goods to fill them.
    private static void Add(CultCache cache)
    {
        cache.Upsert(new HullData
        {
            Name = "Test Yard", HullType = HullType.Station, Shape = Solid(8, 8), Price = 1, Durability = 10, Mass = 1000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2), Transform = "Fa.1" },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 0), Shape = Solid(2, 2), Transform = "Fa.2" },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 2), Shape = Solid(2, 2), Transform = "Fa.3" },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 5), Shape = Solid(2, 2), Transform = "Fa.4" }
            }
        });
        // A station's holds are by role (ruling station-bays-by-category): a Crate takes what the facility draws, a Warehouse what it makes.
        cache.Upsert(new IngredientBayData { Name = "Crate", Shape = new Shape(), InteriorShape = Solid(4, 4), Price = 20, Durability = 4 });
        cache.Upsert(new ProductBayData { Name = "Warehouse", Shape = new Shape(), InteriorShape = Solid(12, 12), Price = 20, Durability = 4 });
        cache.Upsert(new CargoBayData { Name = "Locker", Shape = new Shape(), InteriorShape = Solid(4, 4), Price = 20, Durability = 4 });
        cache.Upsert(new CargoBayData { Name = "Pocket", Shape = new Shape(), InteriorShape = Solid(1, 1), Price = 5, Durability = 4 });
        cache.Upsert(new SimpleCommodityData { Name = "Slag", Shape = new Shape(), Price = 1, MaxStack = 100 });
        cache.Upsert(new GearData { Name = "Lamp", Shape = Solid(1, 1), Price = 1, Durability = 4, Hardpoint = HardpointType.Tool });
        cache.Upsert(new ConsumableItemData { Name = "Facility Pill", Shape = new Shape(), Price = 1, Behaviors = { new FacilityData() } });
    }

    private sealed class World
    {
        public ItemManager Items;
        public Zone Zone;
        public OrbitalEntity Station;
        public Facility Facility;
        public EquippableItem Unit;
        public EquippableItem Twin;
        public EntityHold Hold;
    }

    private EquippableItem Mint(ItemManager items, CultCache cache, string design)
    {
        var data = cache.GetByName<EquippableItemData>(design);
        return new EquippableItem
        {
            Data = cache.RefOf<ItemData>(data),
            Durability = data.Durability,
            Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(data), Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
        };
    }

    // A station of Test Yard with the named facility on its row and the named bay, and a product bay: the shipped silo on its second row when asked, else a Warehouse.
    // A processing unit is tooled for iron unless the test says otherwise (ruling facilities-tooled-retooling-is-investment); a rig is not tooled.
    private World Build(string facility = "Refinery", string bay = "Crate", bool silo = false, bool twin = false, bool products = true, string tooled = "commodity:iron", string twinTooled = null)
    {
        var items = new ItemManager(1u, _cache, new ProvenanceLedger(), RunSaveTests.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        var station = new OrbitalEntity(items, zone, Mint(items, _cache, "Test Yard"), default, new EntitySettings());
        var unit = Mint(items, _cache, facility);
        if (tooled != "") TestTooling.Tool(_cache, unit, tooled);
        Assert.True(station.TryEquip(unit, new int2(0, 0)));
        Assert.True(station.TryEquip(Mint(items, _cache, bay), new int2(4, 4)));
        if (silo) Assert.True(station.TryEquip(Mint(items, _cache, "Silo"), new int2(2, 0)));
        else if (products) Assert.True(station.TryEquip(Mint(items, _cache, "Warehouse")));
        EquippableItem twinUnit = null;
        if (twin)
        {
            var second = Mint(items, _cache, facility);
            TestTooling.Tool(_cache, second, twinTooled ?? tooled);
            twinUnit = second;
            Assert.True(station.TryEquip(second, new int2(0, 2)));
        }
        zone.Admit(station, piloted: false);
        var world = Wrap(items, zone, station);
        world.Twin = twinUnit;
        return world;
    }

    private static World Wrap(ItemManager items, Zone zone, OrbitalEntity station)
    {
        var item = station.Equipment.First(equipped => equipped.Behaviors.Any(behavior => behavior is Facility));
        return new World
        {
            Items = items, Zone = zone, Station = station, Facility = item.Behaviors.OfType<Facility>().Single(),
            Unit = item.EquippableItem, Hold = new EntityHold(station)
        };
    }

    private SimpleCommodity Goods(string design, int units) =>
        new SimpleCommodity { Data = new CultRecordRef<ItemData>(_cache.RefOf<ItemData>(_cache.GetByName<SimpleCommodityData>(design)).Key), Quantity = units };

    private static SimpleCommodity Goods(CultRecordKey design, int units) =>
        new SimpleCommodity { Data = new CultRecordRef<ItemData>(design), Quantity = units };

    private static void Stock(World world, CultRecordKey design, int units) =>
        Assert.True(world.Station.CargoBays[0].TryStore(Goods(design, units)));

    private static void Step(World world, int steps)
    {
        for (var at = 0; at < steps; at++) world.Zone.Update(SimClock.GameStep);
    }

    // The steps whose sum of GameStep first reaches the cycle: the first of them also starts it.
    private static int StepsOf(double seconds) => (int) Math.Round(seconds / SimClock.GameStep);

    private CultRecordKey[] IronFillers => Recipes.Fillers(_cache, "iron ore");
    private CultRecordKey Iron => new CultRecordKey("commodity:iron");

    // What the station's bays hold and its facilities run, as bytes: nothing else of the entity is read.
    private static byte[] Contents(World world)
    {
        var pack = EntitySerializer.Pack(world.Station);
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        return MessagePackSerializer.Serialize((pack.Equipment, pack.CargoBays, pack.CargoContents), options);
    }

    private static int Held(World world, CultRecordKey design) => world.Hold.Held(design);

    [Fact]
    public void ARefineryTurnsOreIntoIron()
    {
        var world = Build();
        Stock(world, IronFillers[0], 3);
        Step(world, 1);
        Assert.Equal(0, Held(world, IronFillers[0]));
        Assert.Equal(RecipeData.KeyOf(Iron), world.Unit.Run.Recipe.Key);
        Assert.Equal(0, Held(world, Iron));

        Step(world, StepsOf(IronCycle) - 1);
        Assert.Equal(2, Held(world, Iron));
        Assert.Equal(0, Held(world, IronFillers[0]));
        Assert.Equal(0, world.Unit.Run.Progress);
        Assert.Equal(Stall.Inputs, world.Facility.Stall);
        Assert.Equal(1, world.Station.CargoBays[1].Cargo.Count);
    }

    [Fact]
    public void TakenInputsStayTaken()
    {
        var world = Build();
        Stock(world, IronFillers[0], 6);
        Step(world, 1);
        Assert.True(world.Hold.TryTake(new[] { (IronFillers[0], 3) }));
        Assert.Equal(0, Held(world, IronFillers[0]));

        Step(world, StepsOf(IronCycle) - 1);
        Assert.Equal(2, Held(world, Iron));
    }

    [Fact]
    public void ShortHoldWritesNothing()
    {
        var world = Build();
        Stock(world, IronFillers[0], 2);
        var before = Contents(world);
        Step(world, StepsOf(100));
        Assert.Null(world.Unit.Run);
        Assert.Equal(before, Contents(world));
        Assert.Equal(Stall.Inputs, world.Facility.Stall);
    }

    // A product bay with no cell left holds the finished batch: the cycle stays at its end and stalls on Room, then puts when a cell frees.
    [Fact]
    public void FullProductBayHoldsTheBatch()
    {
        var world = Build(silo: true);
        Stock(world, IronFillers[0], 3);
        Step(world, 1);
        Assert.Equal(0, Held(world, IronFillers[0]));
        var silo = SiloOf(world);
        var slag = new List<ItemInstance>();
        while (true)
        {
            var stack = Goods("Slag", 100);
            if (!silo.TryStore(stack)) break;
            slag.Add(stack);
        }

        Step(world, StepsOf(IronCycle) + 100);
        Assert.Equal(Stall.Room, world.Facility.Stall);
        Assert.Equal(IronCycle, world.Unit.Run.Progress);
        Assert.Equal(0, Held(world, Iron));
        Assert.Equal(0, Held(world, IronFillers[0]));

        silo.Remove(slag[0]);
        Step(world, 1);
        Assert.Equal(2, Held(world, Iron));
        Assert.Equal(0, world.Unit.Run.Progress);
        Assert.Equal(Stall.Inputs, world.Facility.Stall);
    }

    // A unit nobody has tooled runs nothing, and a station of such units wants and makes nothing.
    [Fact]
    public void AnUntooledUnitRunsNothing()
    {
        var world = Build(tooled: "");
        Stock(world, IronFillers[0], 6);
        Step(world, 5);
        Assert.Empty(Tooling.RunList(world.Station, world.Unit));
        Assert.Equal(Stall.Unrunnable, world.Facility.Stall);
        Assert.Null(world.Unit.Run);
        Assert.Empty(StationWants.Makes(world.Station));
        Assert.Empty(StationWants.Consumed(world.Station));
    }

    // A tooled refinery is its one recipe: its list, what the station makes and what it consumes are that recipe and its draws.
    [Fact]
    public void ToolingIsTheOneRecipeRun()
    {
        var world = Build();
        var recipe = Assert.Single(Tooling.RunList(world.Station, world.Unit));
        Assert.Equal(Iron, recipe.Output.Key);
        Assert.Equal(new[] { Iron }, StationWants.Makes(world.Station));
        Assert.Equal(Production.Draws(_cache, recipe).OrderBy(good => good.Value, StringComparer.Ordinal), StationWants.Consumed(world.Station).OrderBy(good => good.Value, StringComparer.Ordinal));
        Assert.Equal(18, RefineryRuns.Count);
    }

    // The book is what a design can be tooled for: another design's recipe, a rig, and a unit mid-cycle all refuse.
    [Fact]
    public void ToolRefusesOutsideTheBook()
    {
        var world = Build();
        var algae = Production.RunList(_cache, _cache.RefOf<ItemData>(_cache.GetByName<GearData>("Algae Vats")).Key).First();
        Assert.Throws<InvalidOperationException>(() => Tooling.Tool(_cache, world.Unit, algae));
        Assert.Equal(RecipeData.KeyOf(Iron), world.Unit.Tooling.Key);

        var rig = Build("Extraction Rig");
        Assert.Throws<InvalidOperationException>(() => Tooling.Tool(_cache, rig.Unit, Production.RunList(_cache, rig.Unit.Data.Key).First()));
        Assert.False(rig.Unit.Tooling.IsSet());

        Stock(world, IronFillers[0], 3);
        Step(world, 5);
        Assert.True(world.Unit.Run.Progress > 0);
        var copper = _cache.Get<RecipeData>(RecipeData.KeyOf(new CultRecordKey(Copper)));
        Assert.Throws<InvalidOperationException>(() => Tooling.Tool(_cache, world.Unit, copper));
        Assert.Equal(RecipeData.KeyOf(Iron), world.Unit.Tooling.Key);
    }

    [Fact]
    public void RoundRobinFromTheCursor()
    {
        var world = Build();
        var copperOre = Recipes.Fillers(_cache, "copper ore").Except(IronFillers).First();
        Stock(world, copperOre, 8);
        Stock(world, IronFillers[0], 6);
        var runList = Production.RunList(_cache, _cache.RefOf<ItemData>(_cache.GetByName<GearData>("Refinery")).Key);
        var copper = new CultRecordKey("commodity:copper");
        var cycles = new[] { 900.0, 600.0, 900.0, 600.0 };
        var produced = new List<(int copper, int iron)>();
        FacilityRun run = null;
        foreach (var span in cycles)
        {
            (run, _) = Production.Advance(_cache, runList, run, span, world.Hold);
            produced.Add((Held(world, copper), Held(world, Iron)));
        }
        Assert.Equal(new[] { (1, 0), (1, 2), (2, 2), (2, 4) }, produced);
    }

    [Fact]
    public void RolesFillInFillerOrder()
    {
        var world = Build();
        var fillers = IronFillers;
        var recipe = _cache.Get<RecipeData>(RecipeData.KeyOf(Iron));
        Stock(world, fillers[0], 4);
        Stock(world, fillers[1], 4);
        Assert.Equal(new[] { (fillers[0], 3) }, Production.Take(_cache, recipe, world.Hold));

        Assert.True(world.Hold.TryTake(new[] { (fillers[0], 2) }));
        Assert.Equal(new[] { (fillers[0], 2), (fillers[1], 1) }, Production.Take(_cache, recipe, world.Hold));
    }

    [Fact]
    public void RunListIsTheRule()
    {
        var expected = new Dictionary<string, int> { ["Refinery"] = 18, ["Munitions Line"] = 5, ["Algae Vats"] = 1,
            ["Fabrication Line"] = 0, ["Extraction Rig"] = 19, ["Volatiles Skimmer"] = 3 };
        foreach (var design in _cache.GetAll<GearData>().Where(StationKinds.IsRecipeFacility))
        {
            var key = _cache.RefOf(design).Key;
            var rule = _cache.GetAll<RecipeData>()
                .Where(recipe => recipe.Facility.IsSet() && recipe.Facility.Key.Equals(key))
                .Where(recipe => _cache.Get(recipe.Output) is SimpleCommodityData)
                .OrderBy(recipe => RecipeData.KeyOf(recipe.Output.Key).Value, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(rule, Production.RunList(_cache, key));
            Assert.Equal(expected[design.Name], rule.Length);
        }

        // The test zone has no belt and no gas giant: a rig and a skimmer find nothing in the ground and write nothing.
        foreach (var name in new[] { "Extraction Rig", "Volatiles Skimmer" })
        {
            var world = Build(name);
            Step(world, 2);
            Assert.Equal(Stall.Barren, world.Facility.Stall);
            Assert.Null(world.Unit.Run);
        }
        Assert.All(new[] { "Extraction Rig", "Volatiles Skimmer" }, name => Assert.Empty(Tooling.RunList(Build(name).Station, Build(name).Unit)));
        var fabrication = Build("Fabrication Line");
        Step(fabrication, 2);
        Assert.Equal(Stall.Unrunnable, fabrication.Facility.Stall);
        Assert.Null(fabrication.Unit.Run);
    }

    [Fact]
    public void OneSpanEqualsManySteps()
    {
        var span = Build();
        var steps = Build();
        foreach (var world in new[] { span, steps }) Stock(world, IronFillers[0], 6);
        var runList = Production.RunList(_cache, _cache.RefOf<ItemData>(_cache.GetByName<GearData>("Refinery")).Key);

        var (run, _) = Production.Advance(_cache, runList, null, 2 * IronCycle, span.Hold);
        FacilityRun stepped = null;
        for (var at = 0; at < StepsOf(2 * IronCycle); at++)
            (stepped, _) = Production.Advance(_cache, runList, stepped, SimClock.GameStep, steps.Hold);

        Assert.Equal(4, Held(span, Iron));
        Assert.Equal(Held(span, Iron), Held(steps, Iron));
        Assert.Equal(Held(span, IronFillers[0]), Held(steps, IronFillers[0]));
        Assert.Equal((run.Recipe.Key, run.Progress), (stepped.Recipe.Key, stepped.Progress));
    }

    [Fact]
    public void RunSurvivesThePack()
    {
        var broken = Build();
        var whole = Build();
        foreach (var world in new[] { broken, whole }) Stock(world, IronFillers[0], 3);
        Step(broken, StepsOf(IronCycle) / 2);
        Step(whole, StepsOf(IronCycle) / 2);
        Assert.InRange(broken.Unit.Run.Progress, 1, IronCycle - 1);

        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        var bytes = MessagePackSerializer.Serialize(EntitySerializer.Pack(broken.Station), options);
        var items = broken.Items;
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        var station = (OrbitalEntity) EntitySerializer.Unpack(items, zone, MessagePackSerializer.Deserialize<EntityPack>(bytes, options));
        if (!zone.Entities.Contains(station)) zone.Admit(station, piloted: false);
        var restored = Wrap(items, zone, station);
        Assert.Equal(whole.Unit.Run.Progress, restored.Unit.Run.Progress);

        Step(restored, StepsOf(IronCycle) - StepsOf(IronCycle) / 2);
        Step(whole, StepsOf(IronCycle) - StepsOf(IronCycle) / 2);
        Assert.Equal(2, Held(restored, Iron));
        Assert.Equal((Held(whole, Iron), whole.Unit.Run.Progress), (Held(restored, Iron), restored.Unit.Run.Progress));
    }

    [Fact]
    public void TwoHistoriesAgree()
    {
        var first = Build();
        var second = Build();
        foreach (var world in new[] { first, second }) Stock(world, IronFillers[0], 6);
        foreach (var world in new[] { first, second }) Step(world, StepsOf(2 * IronCycle));
        Assert.Equal(4, Held(first, Iron));
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        Assert.Equal(MessagePackSerializer.Serialize(EntitySerializer.Pack(first.Station), options),
            MessagePackSerializer.Serialize(EntitySerializer.Pack(second.Station), options));
    }

    // Cut facility-output-room: a station with a silo keeps what its facilities make there, and each product holds an even share of it.
    private static EquippedCargoBay SiloOf(World world) => world.Station.CargoBays.Single(bay => bay.Data is SiloData);
    private static EquippedCargoBay StockOf(World world) => world.Station.CargoBays.Single(bay => bay.Data.Role == BayRole.Ingredients);

    private IReadOnlyList<RecipeData> RefineryRuns => Production.RunList(_cache, _cache.RefOf<ItemData>(_cache.GetByName<GearData>("Refinery")).Key);

    // The share of one product: floor(silo cells / products) x the product's MaxStack, computed here from the catalog.
    // The silo's cells are shared by the distinct goods the station's units are tooled to make: one per tooled unit unless a test says more.
    private int ShareOf(CultRecordKey product, int products = 1) => 64 / products * _cache.Get<SimpleCommodityData>(product).MaxStack;

    private void Fill(World world, CultRecordKey product, int products = 1) => Assert.True(world.Hold.TryPut(product, ShareOf(product, products)));

    private const string Copper = "commodity:copper";

    private OrbitalEntity Seller(World world, CultRecordKey ore, int units)
    {
        var seller = new OrbitalEntity(world.Items, world.Zone, Mint(world.Items, _cache, "Test Yard"), default, new EntitySettings());
        Assert.True(seller.TryEquip(Mint(world.Items, _cache, "Crate"), new int2(4, 4)));
        Assert.True(seller.CargoBays[0].TryStore(Goods(ore, units)));
        return seller;
    }

    [Fact]
    public void OutputsLandInTheSilo()
    {
        var world = Build(silo: true);
        Stock(world, IronFillers[0], 3);
        Step(world, StepsOf(IronCycle));
        Assert.Equal(2, SiloOf(world).Count(Iron));
        Assert.Equal(0, StockOf(world).Count(Iron));
        Assert.Equal(0, StockOf(world).Count(IronFillers[0]));
        Assert.Equal(0, SiloOf(world).Count(IronFillers[0]));
    }

    [Fact]
    public void EachProductHoldsItsShare()
    {
        // Two units tooled for iron and copper: the silo is shared by the two goods they make.
        var world = Build(silo: true, twin: true, twinTooled: Copper);
        Assert.Equal(ShareOf(Iron, 2), StationWants.Allocation(world.Station, Iron));
        Assert.Equal(ShareOf(Iron, 2), world.Hold.Room(Iron));
        Fill(world, Iron, 2);
        Assert.Equal(0, world.Hold.Room(Iron));
        var copperOre = Recipes.Fillers(_cache, "copper ore").Except(IronFillers).First();
        Stock(world, copperOre, 8);
        Stock(world, IronFillers[0], 6);
        Step(world, 1);
        Assert.Equal(RecipeData.KeyOf(new CultRecordKey(Copper)), world.Twin.Run.Recipe.Key);
        Assert.Equal(6, Held(world, IronFillers[0]));
        Assert.Equal(ShareOf(Iron, 2), SiloOf(world).Count(Iron));

        // Empty one cycle's worth of the share and iron may start again.
        Assert.True(world.Hold.TryTake(new[] { (Iron, 2) }));
        Assert.Equal(2, world.Hold.Room(Iron));
        Assert.True(StationWants.CanStart(world.Station, _cache.Get<RecipeData>(RecipeData.KeyOf(Iron))));
    }

    [Fact]
    public void AStartNeedsAWholeCycleOfRoom()
    {
        var world = Build(silo: true);
        var cycle = _cache.Get<RecipeData>(RecipeData.KeyOf(Iron)).OutputCount;
        Assert.True(cycle > 1);
        Assert.True(world.Hold.TryPut(Iron, ShareOf(Iron) - cycle + 1));
        Assert.Equal(cycle - 1, world.Hold.Room(Iron));
        Assert.False(StationWants.CanStart(world.Station, _cache.Get<RecipeData>(RecipeData.KeyOf(Iron))));
        Stock(world, IronFillers[0], 3);
        Assert.Equal(Stall.Room, Production.Advance(_cache, RefineryRuns, null, 1, world.Hold).stall);
        Assert.Equal(3, Held(world, IronFillers[0]));
        Assert.True(world.Hold.TryTake(new[] { (Iron, 1) }));
        Assert.Equal(Stall.None, Production.Advance(_cache, RefineryRuns, null, 1, world.Hold).stall);
        Assert.Equal(0, Held(world, IronFillers[0]));
    }

    [Fact]
    public void TwoFacilitiesOfOneKindShareTheirProducts()
    {
        var world = Build(silo: true, twin: true);
        Assert.Equal(ShareOf(Iron), StationWants.Allocation(world.Station, Iron));
    }

    [Fact]
    public void GeneralGearNeverTakesAFacilityRow()
    {
        var items = new ItemManager(1u, _cache, new ProvenanceLedger(), RunSaveTests.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        var station = new OrbitalEntity(items, zone, Mint(items, _cache, "Test Yard"), default, new EntitySettings());
        // Fa.4 is empty and inside the hull: a lamp is refused there, taken beside it, and the row is not free space.
        Assert.False(station.TryEquip(Mint(items, _cache, "Lamp"), new int2(1, 5)));
        Assert.False(station.UnoccupiedSpace[new int2(1, 5)]);
        Assert.True(station.UnoccupiedSpace[new int2(3, 3)]);
        Assert.True(station.TryEquip(Mint(items, _cache, "Lamp"), new int2(3, 3)));
    }

    [Fact]
    public void AFullProductStopsItsOresBeingBought()
    {
        var world = Build(silo: true);
        var ore = IronFillers[0];
        var fed = Tooling.RunList(world.Station, world.Unit).Where(recipe => Production.Draws(_cache, recipe).Contains(ore)).Select(recipe => recipe.Output.Key).ToArray();
        Assert.NotEmpty(fed);
        Assert.Contains(ore, StationWants.Of(world.Station));
        foreach (var product in fed) Fill(world, product);
        Assert.DoesNotContain(ore, StationWants.Of(world.Station));
        Assert.Empty(StationWants.Bays(world.Station, ore));

        var seller = Seller(world, ore, 3);
        var credits = 0;
        Assert.Equal(SaleRefusal.NotWanted, StationServices.TrySellPart(seller.CargoBays[0], world.Station, (ICommodityStack) seller.CargoBays[0].Cargo.Keys.Single(), ref credits).Refusal);

        Assert.True(world.Hold.TryTake(new[] { (fed[0], _cache.Get<RecipeData>(RecipeData.KeyOf(fed[0])).OutputCount) }));
        Assert.Contains(ore, StationWants.Of(world.Station));
    }

    [Fact]
    public void DrawnIntakeNeverLandsInTheSilo()
    {
        var world = Build(silo: true);
        var seller = Seller(world, IronFillers[0], 6);
        var credits = 0;
        var sale = StationServices.TrySellPart(seller.CargoBays[0], world.Station, (ICommodityStack) seller.CargoBays[0].Cargo.Keys.Single(), ref credits);
        Assert.Equal(6, sale.Sold);
        Assert.Equal(6, StockOf(world).Count(IronFillers[0]));
        Assert.Equal(0, SiloOf(world).Count(IronFillers[0]));
    }

    [Fact]
    public void RoomStallOnlyWhenNothingFits()
    {
        var world = Build(silo: true, twin: true, twinTooled: Copper);
        Fill(world, Iron, 2);
        var runs = Tooling.RunList(world.Station, world.Unit).Concat(Tooling.RunList(world.Station, world.Twin)).ToArray();
        Stock(world, IronFillers[0], 3);
        // Iron is the only recipe the hold has inputs for, and it has no room.
        Assert.Equal(Stall.Room, Production.Advance(_cache, runs, null, 1, world.Hold).stall);
        Assert.Equal(3, Held(world, IronFillers[0]));
        // A recipe with inputs and room starts, whatever stands full beside it.
        var copperOre = Recipes.Fillers(_cache, "copper ore").Except(IronFillers).First();
        Stock(world, copperOre, 8);
        Assert.Equal(Stall.None, Production.Advance(_cache, runs, null, 1, world.Hold).stall);
        // A hold with no inputs for any recipe stalls on inputs, whether or not a product is full.
        var empty = Build(silo: true, twin: true, twinTooled: Copper);
        Fill(empty, Iron, 2);
        Assert.Equal(Stall.Inputs, Production.Advance(_cache, runs, null, 1, empty.Hold).stall);
    }

    // Outputs land only in product bays (pin OutputsLandOnlyInProductBays): a station with outputs and no product bay has no room for them,
    // whatever its other bays hold, and starts nothing.
    [Fact]
    public void AStationWithoutAProductBayStartsNothing()
    {
        var world = Build(products: false);
        Assert.Equal(0, StationWants.Allocation(world.Station, Iron));
        Assert.Equal(0, world.Hold.Room(Iron));
        Assert.Empty(StationWants.OutputBays(world.Station, Iron));
        Stock(world, IronFillers[0], 3);
        Step(world, 3);
        Assert.Null(world.Unit.Run);
        Assert.Equal(Stall.Room, world.Facility.Stall);
    }

    [Fact]
    public void NoFacilityOnAConsumable()
    {
        var world = Build();
        var pill = new ConsumableItem
        {
            Data = _cache.RefOf<ItemData>(_cache.GetByName<ConsumableItemData>("Facility Pill")),
            Lot = world.Items.Lots.Add(new Lot { Design = _cache.RefOf<ItemData>(_cache.GetByName<ConsumableItemData>("Facility Pill")),
                Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
        };
        var error = Assert.Throws<InvalidOperationException>(() => new ConsumableItemEffect(pill, world.Station));
        Assert.Contains("Facility Pill", error.Message);
    }

    // The shipped catalog as it boots, a shipped station hull with no heater, the shipped Refinery on its Facility row and the shipped Silo on another: an hour of sim
    // time (the station's cells cool toward 0 meanwhile) turns 15 ore into 5 cycles of iron, one cycle fewer than the hour holds.
    [Fact]
    public void TheShippedRefineryRunsAnHourOnAHeaterlessShippedStation()
    {
        using var shipped = Open("shipped.cc");
        var items = new ItemManager(1u, shipped, new ProvenanceLedger(), RunSaveTests.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        var station = new OrbitalEntity(items, zone, Mint(items, shipped, "Zenith"), default, new EntitySettings());
        Assert.True(station.TryEquip(TestTooling.Tool(shipped, Mint(items, shipped, "Refinery"), "commodity:iron")));
        var bay = shipped.GetAll<CargoBayData>().Where(data => !(data is DockingBayData)).OrderByDescending(data => data.InteriorShape.Coordinates.Length).ThenBy(data => data.Name, StringComparer.Ordinal).First();
        Assert.True(station.TryEquip(Mint(items, shipped, bay.Name)));
        Assert.True(station.TryEquip(Mint(items, shipped, "Silo")));
        Assert.DoesNotContain(station.Equipment.Select(equipped => equipped.Data), data => data is GearData gear && gear.Behaviors.Any(behavior => behavior is HeatData));
        zone.Admit(station, piloted: false);
        var world = Wrap(items, zone, station);
        // An ore only iron takes, so no other recipe competes for it in the round robin.
        var others = shipped.GetAll<RecipeData>().SelectMany(recipe => Recipes.RoleInputsOf(shipped, recipe)).Select(role => role.Name).Where(role => role != "iron ore").Distinct();
        var ore = Recipes.Fillers(shipped, "iron ore").Except(others.SelectMany(role => Recipes.Fillers(shipped, role))).First();
        var maxStack = items.MaxStack(Goods(ore, 1));
        for (var left = 15; left > 0; left -= maxStack) Assert.True(station.CargoBays[0].TryStore(Goods(ore, Math.Min(left, maxStack))));

        Step(world, StepsOf(3600));
        Assert.Equal(10, world.Hold.Held(new CultRecordKey("commodity:iron")));
        Assert.Equal(0, world.Hold.Held(ore));
        Assert.True(world.Station.Equipment.Single(equipped => equipped.Behaviors.Any(behavior => behavior is Facility)).Active.Value);
    }

    [Fact]
    public void AnIdleFacilityTriesAgainWhenTheHoldChanges()
    {
        var world = Build();
        Stock(world, IronFillers[0], 2);
        Step(world, 3);
        Assert.Equal(Stall.Inputs, world.Facility.Stall);
        Assert.Null(world.Unit.Run);

        Stock(world, IronFillers[0], 1);
        Step(world, 1);
        Assert.Equal(RecipeData.KeyOf(Iron), world.Unit.Run.Recipe.Key);
        Assert.Equal(0, Held(world, IronFillers[0]));
    }

    // The entity's cargo revision moves on every kind of change to what its bays hold (a stack stored, merged, split or removed, a unit
    // stored or removed, a bay seated or removed) and on nothing else.
    [Fact]
    public void TheCargoRevisionCountsEveryChangeToWhatTheBaysHold()
    {
        var world = Build(bay: "Locker");
        var bay = world.Station.CargoBays[0];
        var at = world.Station.CargoRevision;
        Assert.Equal(at, world.Hold.Revision);
        void Moved() { Assert.True(world.Station.CargoRevision > at); at = world.Station.CargoRevision; }
        Assert.True(bay.TryStore(Goods("Slag", 5)));
        Moved();
        Assert.True(bay.TryStore(Goods("Slag", 5)));
        Moved();
        var stack = bay.Cargo.Keys.Single();
        Assert.NotNull(bay.Remove(stack, 3));
        Moved();
        Assert.Equal(7, bay.Count(stack.Data.Key));
        Assert.Equal(at, world.Station.CargoRevision);
        bay.Remove(stack);
        Moved();
        var unit = Mint(world.Items, _cache, "Pocket");
        Assert.True(bay.TryStore(unit));
        Moved();
        bay.Remove(unit);
        Moved();
        world.Station.Deactivate();
        var pocket = world.Station.TryEquip(Mint(world.Items, _cache, "Pocket"));
        Assert.True(pocket);
        Moved();
        Assert.NotNull(world.Station.TryUnequip(world.Station.CargoBays.Last()));
        Moved();
    }

    // Soul's sequence: a take fails with 2 ore held; the station is deactivated, its empty second bay removed, one ore stored, and it
    // is activated again. The hold's revision is never the one the failure recorded, so the facility takes the 3 ore.
    [Fact]
    public void AFacilityTakesWhatIsStockedAfterABayLeaves()
    {
        var world = Build();
        world.Station.Deactivate();
        Assert.True(world.Station.TryEquip(Mint(world.Items, _cache, "Pocket")));
        world.Station.Activate();
        Stock(world, IronFillers[0], 2);
        Step(world, 3);
        Assert.Equal(Stall.Inputs, world.Facility.Stall);

        world.Station.Deactivate();
        Assert.NotNull(world.Station.TryUnequip(world.Station.CargoBays.Last()));
        Stock(world, IronFillers[0], 1);
        world.Station.Activate();
        Step(world, 3);
        Assert.NotNull(world.Unit.Run);
        Assert.Equal(0, Held(world, IronFillers[0]));
    }

    // An idle facility whose take failed does not try again until the hold changes: the failed take is recorded.
    [Fact]
    public void AnIdleFacilityDoesNotRetryUntilTheHoldChanges()
    {
        var world = Build();
        Stock(world, IronFillers[0], 2);
        Step(world, 20);
        Assert.Equal(1, world.Facility.Attempts);
        Stock(world, IronFillers[0], 1);
        Step(world, 1);
        Assert.Equal(2, world.Facility.Attempts);
        Assert.NotNull(world.Unit.Run);
    }

    // A save written mid-cycle, then a catalog that no longer has the recipe: the run is dropped, the inputs it took stay consumed, and a
    // unit tooled for a recipe the catalog no longer holds runs nothing until it is retooled. Nothing throws on any step.
    [Fact]
    public void ASaveNamingADeletedRecipeIsDroppedNotThrown()
    {
        var world = Build();
        var copperOre = Recipes.Fillers(_cache, "copper ore").Except(IronFillers).First();
        Stock(world, IronFillers[0], 3);
        Step(world, 101);
        Assert.Equal(RecipeData.KeyOf(Iron), world.Unit.Run.Recipe.Key);
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        var bytes = MessagePackSerializer.Serialize(EntitySerializer.Pack(world.Station), options);

        _cache.Remove(RecipeData.KeyOf(Iron));
        var zone = new Zone(world.Items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        var station = (OrbitalEntity) EntitySerializer.Unpack(world.Items, zone, MessagePackSerializer.Deserialize<EntityPack>(bytes, options));
        if (!zone.Entities.Contains(station)) zone.Admit(station, piloted: false);
        var restored = Wrap(world.Items, zone, station);
        Assert.Equal(RecipeData.KeyOf(Iron), restored.Unit.Run.Recipe.Key);
        Assert.Equal(RecipeData.KeyOf(Iron), restored.Unit.Tooling.Key);

        Step(restored, 2);
        Assert.Null(restored.Unit.Run);
        Assert.Equal(Stall.Unrunnable, restored.Facility.Stall);
        Assert.Equal(0, Held(restored, IronFillers[0]));

        // Retooled for copper, the unit starts it.
        Tooling.Tool(_cache, restored.Unit, _cache.Get<RecipeData>(RecipeData.KeyOf(new CultRecordKey(Copper))));
        Stock(restored, copperOre, 4);
        Step(restored, 2);
        Assert.Equal(RecipeData.KeyOf(new CultRecordKey(Copper)), restored.Unit.Run.Recipe.Key);
        Assert.Equal(0, Held(restored, copperOre));
        Assert.Equal(0, Held(restored, Iron));
    }

    private void Edit(CultRecordKey recipe, Action<RecipeData> change)
    {
        var held = _cache.Get<RecipeData>(recipe);
        change(held);
        _cache.Upsert(typeof(RecipeData), held, recipe);
    }

    private static T Within<T>(Func<T> work)
    {
        var task = System.Threading.Tasks.Task.Run(work);
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "Advance did not return: it spins on a stale run list");
        return task.Result;
    }

    // A run list built before the catalog changed names a recipe the catalog no longer holds, or holds as a raw one: nothing starts
    // from it, the stock is untouched, the call returns, and the recipes that still run still start.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStaleRunListStartsNothingAndReturns(bool removed)
    {
        var world = Build();
        var runList = Production.RunList(_cache, _cache.RefOf<ItemData>(_cache.GetByName<GearData>("Refinery")).Key);
        Assert.Contains(runList, recipe => recipe.Output.Key.Equals(Iron));
        var ironKey = RecipeData.KeyOf(Iron);
        if (removed) _cache.Remove(ironKey);
        else Edit(ironKey, recipe => recipe.RoleInputs.Clear());
        Stock(world, IronFillers[0], 3);

        var (run, stall) = Within(() => Production.Advance(_cache, runList, null, 1200, world.Hold));
        Assert.Null(run);
        Assert.Equal(Stall.Inputs, stall);
        Assert.Equal(3, Held(world, IronFillers[0]));
        Assert.Equal(0, Held(world, Iron));

        var copperOre = Recipes.Fillers(_cache, "copper ore").Except(IronFillers).First();
        Stock(world, copperOre, 4);
        (run, _) = Within(() => Production.Advance(_cache, runList, null, 10, world.Hold));
        Assert.Equal(RecipeData.KeyOf(new CultRecordKey("commodity:copper")), run.Recipe.Key);
    }

    // A running cycle whose recipe the catalog changed under it is dropped, whatever the change: the recipe removed or given a compound
    // output (a graded output needs a lot). The facility's list is rebuilt and it moves on. A recipe made raw is not among them: a raw recipe
    // runs (it takes from the ground), so its running cycle goes on.
    [Theory]
    [InlineData("removed")]
    [InlineData("compound")]
    public void ARunningCycleWhoseRecipeStoppedRunningIsDropped(string change)
    {
        var world = Build();
        Stock(world, IronFillers[0], 3);
        Step(world, 101);
        Assert.Equal(RecipeData.KeyOf(Iron), world.Unit.Run.Recipe.Key);
        var ironKey = RecipeData.KeyOf(Iron);
        if (change == "removed") _cache.Remove(ironKey);
        else Edit(ironKey, recipe => recipe.Output = new CultRecordRef<ItemData>(_cache.RefOf<ItemData>(_cache.GetAll<CompoundCommodityData>().First()).Key));

        Step(world, 2);
        Assert.Null(world.Unit.Run);
        Assert.Equal(0, Held(world, Iron));
        Assert.Equal(0, Held(world, IronFillers[0]));
        Stock(world, IronFillers[0], 3);
        Step(world, 2);
        Assert.Null(world.Unit.Run);
    }

    // Recipes.Fillers reads an index built once per catalog; it is rebuilt when a recipe changes.
    [Fact]
    public void FillersFollowTheCatalogThroughAChange()
    {
        var roles = _cache.GetAll<RecipeData>().SelectMany(recipe => recipe.Fills).Distinct().ToArray();
        foreach (var role in roles)
        {
            var scan = _cache.GetAll<RecipeData>()
                .Where(recipe => recipe.Fills.Contains(role) && Recipes.IsCommodity(_cache.Get(recipe.Output)))
                .Select(recipe => recipe.Output.Key).OrderBy(key => key.Value, StringComparer.Ordinal).ToArray();
            Assert.Equal(scan, Recipes.Fillers(_cache, role));
        }

        var slag = _cache.RefOf<ItemData>(_cache.GetByName<SimpleCommodityData>("Slag"));
        Assert.DoesNotContain(slag.Key, Recipes.Fillers(_cache, "iron ore"));
        _cache.Upsert(typeof(RecipeData), new RecipeData { Output = slag, Fills = { "iron ore" } }, RecipeData.KeyOf(slag.Key));
        Assert.Contains(slag.Key, Recipes.Fillers(_cache, "iron ore"));
        _cache.Remove(RecipeData.KeyOf(slag.Key));
        Assert.DoesNotContain(slag.Key, Recipes.Fillers(_cache, "iron ore"));
        Assert.Empty(Recipes.Fillers(_cache, "no such role"));
    }
}
