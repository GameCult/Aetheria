using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Xunit;

// A population is installed gear (aetheria-living-world, cut habitation-gear; rulings installed-gear-decides-what-a-station-buys,
// mass-populations-live-in-blooms): HabitationData names a capacity and a table, Upkeep.Advance is the one rule for what the occupants
// take, and Habitation.Execute is the one writer of the unit's Habitants. The fixture seats a test Crew Quarters by hand on a station
// of its own, over the booted catalog, and steps Zone.Update by SimClock.GameStep, the on-screen clock.
public sealed class HabitationTests : IDisposable
{
    // Occupants and rates of the fixture design: per occupant per hour, a ratio of six, so spans of 3.75 s add exactly.
    private const int Capacity = 20;
    private const float WaterRate = 90f, AirRate = 15f;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "aetheria-habitation-" + Guid.NewGuid().ToString("N"));
    private readonly CultCache _cache;
    private readonly CultRecordKey _water, _air;

    public HabitationTests()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "catalog.cc");
        File.Copy(TestCatalog.Repo, path);
        _cache = new CultCache(TestCatalog.Registry());
        _cache.AddBackingStore(new SingleFileMessagePackBackingStore(path), AetheriaStores.CatalogTypes);
        _water = Commodity("Test Water");
        _air = Commodity("Test Air");
        _cache.Upsert(new HullData
        {
            Name = "Test Berth", HullType = HullType.Station, Shape = Solid(8, 8), Price = 1, Durability = 10, Mass = 1000
        });
        _cache.Upsert(new CargoBayData { Name = "Test Crate", Shape = new Shape(), InteriorShape = Solid(4, 4), Price = 20, Durability = 4 });
        // The thermal band of every installed design (Facilities): wide enough that a station's cells are inside it, so the unit is Active.
        _cache.Upsert(new GearData
        {
            Name = "Test Crew Quarters", Shape = Solid(2, 2), Price = 1, Durability = 100, Hardpoint = HardpointType.Tool,
            MinimumTemperature = -1, MaximumTemperature = 1000, OptimalTemperature = 280, PlateauWidth = 560,
            Behaviors = { Table() }
        });
    }

    public void Dispose()
    {
        _cache.Dispose();
        Directory.Delete(_root, true);
    }

    private static Shape Solid(int width, int height)
    {
        var shape = new Shape(width, height);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private CultRecordKey Commodity(string name)
    {
        var design = new SimpleCommodityData { Name = name, Shape = new Shape(), Price = 1, MaxStack = 100 };
        _cache.Upsert(design);
        return _cache.RefOf<ItemData>(design).Key;
    }

    private HabitationData Table() => new HabitationData
    {
        Capacity = Capacity,
        Table =
        {
            new HabitationRow { Commodity = new CultRecordRef<ItemData>(_water), PerOccupantHour = WaterRate, Basic = true },
            new HabitationRow { Commodity = new CultRecordRef<ItemData>(_air), PerOccupantHour = AirRate, Basic = true }
        }
    };

    // A hold that is a ledger, as the strategic tick's is: whole or nothing.
    private sealed class Ledger : IProductionHold
    {
        public readonly Dictionary<CultRecordKey, int> Units = new Dictionary<CultRecordKey, int>();
        public int Held(CultRecordKey design) => Units.TryGetValue(design, out var held) ? held : 0;
        public bool TryTake(IReadOnlyList<(CultRecordKey design, int units)> units)
        {
            if (units.Any(entry => Held(entry.design) < entry.units)) return false;
            foreach (var (design, count) in units) Units[design] = Held(design) - count;
            return true;
        }
        public bool TryPut(CultRecordKey design, int units) { Units[design] = Held(design) + units; return true; }
        public int Room(CultRecordKey design) => int.MaxValue;
        public float Deposit(CultRecordKey design) => 0f;
    }

    private Ledger Stocked(int water, int air) => new Ledger { Units = { [_water] = water, [_air] = air } };

    // Runs the spans through Upkeep.Advance, carrying the state as Habitation.Execute does.
    private (Habitants state, IReadOnlyList<CultRecordKey> last) Run(Ledger hold, Habitants state, params double[] spans)
    {
        IReadOnlyList<CultRecordKey> last = new CultRecordKey[0];
        foreach (var span in spans) (state, last) = Upkeep.Advance(Table(), state, span, hold);
        return (state, last);
    }

    [Fact]
    public void ConsumesByTableAndSize()
    {
        // 15 s of twenty occupants: water 20 x 90 x 15 / 3600 = 7.5, air 20 x 15 x 15 / 3600 = 1.25.
        var whole = Stocked(100, 100);
        Run(whole, null, 15);
        Assert.Equal((93, 99), (whole.Held(_water), whole.Held(_air)));

        // The same total in four spans of 3.75 s takes the same whole units: the fraction of a span is kept, not rounded away.
        var split = Stocked(100, 100);
        Run(split, null, 3.75, 3.75, 3.75, 3.75);
        Assert.Equal((93, 99), (split.Held(_water), split.Held(_air)));

        // Size scales the rate: a population of one takes a twentieth, so 240 s of one takes what 12 s of twenty does.
        var small = Stocked(100, 100);
        Upkeep.Advance(Table(), new Habitants { Size = 1, Owed = new double[2] }, 240, small);
        Assert.Equal((94, 99), (small.Held(_water), small.Held(_air)));

        // 1440 s of twenty takes 20 x 90 x 0.4 = 720 water and 120 air.
        var day = Stocked(1000, 1000);
        Run(day, null, Enumerable.Repeat(3.75, 384).ToArray());
        Assert.Equal((1000 - 720, 1000 - 120), (day.Held(_water), day.Held(_air)));
    }

    [Fact]
    public void UnmetUnitsAreDroppedNotOwed()
    {
        // A hold with no water: the water row is short, the air row is not, and nothing is carried as a debt (a minute owes 30 water).
        var hold = Stocked(0, 100);
        var (state, shortfall) = Run(hold, null, 60);
        Assert.Equal(new[] { _water }, shortfall);
        Assert.Equal(0, hold.Held(_water));
        Assert.Equal(95, hold.Held(_air));
        Assert.All(state.Owed, owed => Assert.InRange(owed, 0, 1));

        // Restocked, the next minute takes that minute's 30 units and not the 60 an unpaid first minute would have left.
        hold.Units[_water] = 100;
        (state, shortfall) = Upkeep.Advance(Table(), state, 60, hold);
        Assert.Empty(shortfall);
        Assert.Equal(70, hold.Held(_water));

        // Short of part of the row: what the hold has is taken, and the row is reported short.
        var partial = Stocked(10, 100);
        (_, shortfall) = Run(partial, null, 60);
        Assert.Equal(new[] { _water }, shortfall);
        Assert.Equal(0, partial.Held(_water));
    }

    [Fact]
    public void AnUnsetRowOwesNothing()
    {
        // A row that names no commodity consumes nothing and keeps nothing owed, however long it steps: Owed stays a fraction below one.
        var data = Table();
        data.Table.Add(new HabitationRow { PerOccupantHour = 1000, Basic = true });
        var hold = Stocked(1000, 1000);
        Habitants state = null;
        for (var span = 0; span < 50; span++) (state, _) = Upkeep.Advance(data, state, 3600, hold);
        Assert.Equal(3, state.Owed.Length);
        Assert.Equal(0, state.Owed[2]);
        Assert.All(state.Owed, owed => Assert.InRange(owed, 0, 1));
    }

    [Fact]
    public void ADisabledOrDestroyedHabitationUnitBuysNothing()
    {
        // StationWants.Drawn reads the unit's table only while it runs: a unit switched off or shot out is no crew.
        var world = Build();
        var eaten = new[] { _water, _air };
        Assert.All(eaten, good => Assert.Contains(good, StationWants.Of(world.Station)));
        var unit = world.Station.Equipment.Single(equipped => equipped.Behaviors.OfType<Habitation>().Any());
        unit.Enabled.Value = false;
        Assert.All(eaten, good => Assert.DoesNotContain(good, StationWants.Of(world.Station)));
        unit.Enabled.Value = true;
        Assert.All(eaten, good => Assert.Contains(good, StationWants.Of(world.Station)));
        unit.EquippableItem.Durability = 0;
        Assert.All(eaten, good => Assert.DoesNotContain(good, StationWants.Of(world.Station)));
    }

    [Fact]
    public void NullStateIsFullCapacity()
    {
        var hold = Stocked(100, 100);
        var (state, _) = Upkeep.Advance(Table(), null, 60, hold);
        Assert.Equal(Capacity, state.Size);
        Assert.Equal(70, hold.Held(_water));
        Assert.Equal(95, hold.Held(_air));

        // On a seated unit the first step writes Habitants, and it is the one writer.
        var world = Build();
        Assert.Null(world.Unit.Habitants);
        Step(world, 1);
        Assert.NotNull(world.Unit.Habitants);
        Assert.Equal(Capacity, world.Unit.Habitants.Size);
    }

    private sealed class World
    {
        public ItemManager Items;
        public Zone Zone;
        public OrbitalEntity Station;
        public EquippableItem Unit;
        public EntityHold Hold;
    }

    private EquippableItem Mint(ItemManager items, string design)
    {
        var data = _cache.GetByName<EquippableItemData>(design);
        return new EquippableItem
        {
            Data = _cache.RefOf<ItemData>(data),
            Durability = data.Durability,
            Lot = items.Lots.Add(new Lot { Design = _cache.RefOf<ItemData>(data), Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
        };
    }

    // A station with the test Crew Quarters in its interior and a crate holding 400 of each good.
    private World Build()
    {
        var items = new ItemManager(1u, _cache, new ProvenanceLedger(), RunSaveTests.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        var station = new OrbitalEntity(items, zone, Mint(items, "Test Berth"), default, new EntitySettings());
        Assert.True(station.TryEquip(Mint(items, "Test Crew Quarters"), new int2(2, 2)));
        Assert.True(station.TryEquip(Mint(items, "Test Crate"), new int2(4, 4)));
        zone.Admit(station, piloted: false);
        foreach (var good in new[] { _water, _air })
            for (var chunk = 0; chunk < 4; chunk++)
                Assert.True(station.CargoBays[0].TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 100 }));
        return new World
        {
            Items = items, Zone = zone, Station = station, Hold = new EntityHold(station),
            Unit = station.Equipment.First(unit => unit.Behaviors.OfType<Habitation>().Any()).EquippableItem
        };
    }

    private static void Step(World world, int steps)
    {
        for (var at = 0; at < steps; at++) world.Zone.Update(SimClock.GameStep);
    }

    [Fact]
    public void OffScreenMatchesOnScreen()
    {
        // 120 sim seconds: on screen, one zone step at a time; off screen, two spans of 60 s through RegionClock.AdvanceInstalled.
        var onScreen = Build();
        var offScreen = Build();
        Step(onScreen, (int) Math.Round(120 / SimClock.GameStep));
        RegionClock.AdvanceInstalled(offScreen.Station, 60);
        RegionClock.AdvanceInstalled(offScreen.Station, 60);
        foreach (var (good, rate) in new[] { (_water, WaterRate), (_air, AirRate) })
        {
            var taken = 400 - offScreen.Hold.Held(good);
            Assert.True(taken > 0, "an off-screen population that takes nothing proves nothing");
            Assert.InRange(400 - onScreen.Hold.Held(good), taken - 1, taken + 1);
        }
        Assert.True(onScreen.Unit.Habitants != null && offScreen.Unit.Habitants != null);
    }

    [Fact]
    public void HabitantsRoundTrip()
    {
        var world = Build();
        Step(world, 10);
        world.Unit.Habitants = new Habitants { Size = 17, Owed = new[] { .25, .5 } };
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);

        // The unit as the run stores it: saved mid-span, restored with the same size and the same fractions owed.
        var restored = MessagePackSerializer.Deserialize<EquippableItem>(MessagePackSerializer.Serialize(world.Unit, options), options);
        Assert.Equal(17, restored.Habitants.Size);
        Assert.Equal(new[] { .25, .5 }, restored.Habitants.Owed);

        // A unit stored before the cut has no key 15: the array ends at 14 and Habitants reads null. The current form ends in Habitants then
        // Tooling (key 16, unset here), so the older form is the same array without those two elements.
        world.Unit.Habitants = null;
        var current = MessagePackSerializer.Serialize(world.Unit, options);
        Assert.Equal(new byte[] { 0xdc, 0x00, 0x11 }, current.Take(3));
        Assert.Equal(new byte[] { 0xc0, 0xa0 }, current.TakeLast(2));
        var precut = new byte[] { 0x9f }.Concat(current.Skip(3).Take(current.Length - 5)).ToArray();
        Assert.Null(MessagePackSerializer.Deserialize<EquippableItem>(precut, options).Habitants);
    }
}

// Every station is a population (cut habitation-gear): a Crew Quarters in each station's interior, and what it eats is what the
// station buys. These read the generated region and the demo's arena, so they belong to the run-start fixture.
public sealed partial class RunStartTests
{
    private static bool IsCrewQuartersUnit(EquippedItem unit) => unit.Behaviors.OfType<Habitation>().Any();

    [Fact]
    public void EveryStationCarriesCrewQuarters()
    {
        var stations = 0;
        foreach (var seed in RegionSeeds)
        {
            var (galaxy, _, _) = RegionRun(seed);
            foreach (var station in galaxy.Zones.SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>())
                         .Where(entity => (_items.GetData(entity.Hull) as HullData)?.HullType == HullType.Station))
            {
                stations++;
                Assert.True(station.Equipment.Count(IsCrewQuartersUnit) == 1, $"seed {seed}: {station.Name} carries {station.Equipment.Count(IsCrewQuartersUnit)} crew quarters");
            }
        }
        Assert.True(stations > 0, "a region with no station proves nothing");
    }

    [Fact]
    public void StationBuysWhatItsCrewEats()
    {
        var (_, arena, _, failures) = Launch(new DemoTerminus(), Inputs(() => 1));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var zenith = arena.Entities.OfType<OrbitalEntity>().Single(entity => entity.Kind.Key.Equals(StationKindData.KeyOf("trade-hub")));
        CultRecordKey Good(string name) => _cache.RefOf<ItemData>(_cache.GetByName<SimpleCommodityData>(name)).Key;
        var eaten = new[] { Good("Water"), Good("Oxygen"), Good("Algae") };
        Assert.All(eaten, good => Assert.Contains(good, StationWants.Of(zenith)));

        // Without its quarters (a copy, since a placed station is active).
        var copy = (OrbitalEntity) EntitySerializer.Unpack(_items, arena, EntitySerializer.Pack(zenith));
        var quarters = copy.Equipment.Single(IsCrewQuartersUnit);
        Assert.NotNull(copy.TryUnequip(quarters));
        Assert.All(eaten, good => Assert.DoesNotContain(good, StationWants.Of(copy)));
    }
}
