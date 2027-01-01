using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using Xunit;

public sealed class EntitySerializerIntegrityTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-entityser-");
    private string Catalog => Path.Combine(_temp.Path, "Aetheria.cc");

    public void Dispose() => _temp.Dispose();

    private static PerformanceStat Constant(float v) => new PerformanceStat { Min = v, Max = v };

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private static EquippableItem Mint(CultCache cache, ItemManager items, ItemData design) => new EquippableItem
    {
        Data = cache.RefOf<ItemData>(design),
        Durability = design is EquippableItemData eq ? eq.Durability : 0,
        Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(design), Origin = new Attributed(), Quality = 0.5f, Roles = new List<RoleFill>() })
    };

    private CultCache OpenCatalog()
    {
        var cache = AetheriaStores.Open(Catalog, catalogWritable: true);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData
        {
            Name = "Skiff",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 10,
            Mass = 1000,
            Price = 500,
            Parts = { new HullPartData { Id = "wing.port", Shape = Solid(3, 3), Armor = 10 } }
        });
        cache.Upsert(new GearData
        {
            Name = "CoreGear",
            Hardpoint = HardpointType.Tool,
            Shape = Solid(1, 1),
            Durability = 10,
            Price = 100
        });
        cache.Upsert(new GearData
        {
            Name = "PartGear",
            Hardpoint = HardpointType.Tool,
            Shape = Solid(1, 1),
            Durability = 10,
            Price = 250
        });
        cache.Upsert(new GearData
        {
            Name = "Laser",
            Hardpoint = HardpointType.Tool,
            Shape = Solid(1, 1),
            Durability = 10,
            Price = 300,
            Behaviors = { new ConstantWeaponData { Damage = Constant(5), Range = Constant(100) } }
        });
        cache.FlushAsync().Wait();
        return cache;
    }

    [Fact]
    public void EntityPackPrice_IncludesPartEquipment()
    {
        using var cache = OpenCatalog();
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone" }, null);

        var hull = Mint(cache, items, cache.GetByName<HullData>("Skiff"));
        var ship = new Ship(items, zone, hull, new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("CoreGear")), 0, new int2(1, 1)));
        var priceBeforePart = EntitySerializer.Pack(ship).Price(items);
        Assert.Equal(600, priceBeforePart);

        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("PartGear")), 1, new int2(1, 1)));
        var pack = EntitySerializer.Pack(ship);
        var priceAfterPart = pack.Price(items);

        Assert.Equal(850, priceAfterPart);
        Assert.Equal(850, EntitySerializer.Copy(pack).Price(items));
    }

    [Fact]
    public void Restore_PreservesWeaponGroupBindings_WhenEarlierEquipFails()
    {
        using var cache = OpenCatalog();
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone" }, null);

        var hull = Mint(cache, items, cache.GetByName<HullData>("Skiff"));
        var ship = new Ship(items, zone, hull, new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("CoreGear")), 0, new int2(1, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Laser")), 0, new int2(2, 1)));

        var laser = ship.Equipment.Single(e => e.GetBehavior<Weapon>() != null);
        ship.WeaponGroups = new[]
        {
            (new List<Weapon> { laser.GetBehavior<Weapon>() }, new List<EquippedItem> { laser })
        };

        var pack = EntitySerializer.Pack(ship);
        var coreGearIndex = Array.FindIndex(pack.Equipment, e => items.GetData(e.item).Name == "CoreGear");
        Assert.True(coreGearIndex >= 0);
        // Force an earlier pack.Equipment entry to fail TryEquip by moving it out of bounds.
        pack.Equipment[coreGearIndex] = (new int2(99, 99), pack.Equipment[coreGearIndex].item);

        var restored = EntitySerializer.Unpack(items, zone, pack);
        var restoredLaser = restored.Equipment.Single(e => e.GetBehavior<Weapon>() != null);

        Assert.Single(restored.WeaponGroups);
        Assert.Single(restored.WeaponGroups[0].items);
        Assert.Same(restoredLaser, restored.WeaponGroups[0].items[0]);
        Assert.Single(restored.WeaponGroups[0].weapons);
    }
}
