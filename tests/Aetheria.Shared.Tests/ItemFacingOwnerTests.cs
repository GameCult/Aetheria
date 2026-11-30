using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using Xunit;
using static CultMath.math;

// Cut item-facing-owner: EquippedItem.Orient is the one derivation of an item's facing. Behaviour-neutral, so every
// expectation below is the pre-cut expression written inline (rotate the body vector by the item's authored
// rotation; torque from the lever to the hull's centre of mass) and compared bit for bit. The file compiles and
// passes unchanged against the base commit, which is how the before/after equality was taken.
public sealed class ItemFacingOwnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aetheria-itemfacing-" + Guid.NewGuid().ToString("N"));
    private string Catalog => Path.Combine(_root, "Aetheria.cc");

    public ItemFacingOwnerTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private static PerformanceStat Constant(float v) => new PerformanceStat { Min = v, Max = v };

    private static EquippableItem Mint(CultCache cache, ItemManager items, ItemData design, ItemRotation rotation = ItemRotation.None) => new EquippableItem
    {
        Data = cache.RefOf<ItemData>(design),
        Rotation = rotation,
        Durability = design is EquippableItemData equippable ? equippable.Durability : 0,
        Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(design), Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
    };

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private static readonly ItemRotation[] Rotations =
        { ItemRotation.None, ItemRotation.CounterClockwise, ItemRotation.Reversed, ItemRotation.Clockwise };

    // A 7x7 hull, a reactor, and one off-centre 1x1 thruster per rotation, so every column has a torque.
    private Ship Build(CultCache cache, out ItemManager items, out HullData hullData)
    {
        items = new ItemManager(1u, cache, new ProvenanceLedger(),
            new GameplaySettings
            {
                DefaultEntitySettings = new EntitySettings(),
                Tiers = new[] { new RarityTier { Name = "Common", Quality = .5f, Color = new float3(1, 1, 1) } },
                QualityPriceModifier = new ExponentialLerp(),
                ThrustScale = 1.3f, TorqueMultiplier = 1.7f, FiringArc = 110
            }, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        hullData = cache.GetByName<HullData>("Skiff");
        var ship = new Ship(items, zone, Mint(cache, items, hullData), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor"))));
        var cells = new[] { int2(3, 1), int2(5, 2), int2(2, 5), int2(4, 4) };
        for (var i = 0; i < Rotations.Length; i++)
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Drive"), Rotations[i]), cells[i]), $"drive {i}");
        zone.Admit(ship, piloted: false);
        foreach (var item in ship.Equipment) item.UpdatePerformance();
        ship.Update(.1f);
        return ship;
    }

    private CultCache OpenCatalog()
    {
        var cache = AetheriaStores.Open(Catalog, catalogWritable: true);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = Solid(7, 7), Durability = 10, Mass = 1000 });
        cache.Upsert(new GearData
        {
            Name = "Reactor", Hardpoint = HardpointType.Tool, Shape = new Shape(), Durability = 10,
            MinimumTemperature = 0, MaximumTemperature = 1000, OptimalTemperature = 280, PlateauWidth = 400,
            Behaviors = { new ReactorData { Charge = Constant(1000), Efficiency = Constant(1), OverloadEfficiency = Constant(1), ThrottlingFactor = Constant(2) } }
        });
        cache.Upsert(new GearData
        {
            Name = "Drive", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 10,
            MinimumTemperature = 0, MaximumTemperature = 1000, OptimalTemperature = 280, PlateauWidth = 400,
            Behaviors = { new ThrusterData { Thrust = Constant(100), Visibility = Constant(0), Heat = Constant(0), EnergyUsage = Constant(100) } }
        });
        cache.FlushAsync().Wait();
        return cache;
    }

    private static float2 Pre(float2 v, ItemRotation r) => r switch
    {
        ItemRotation.None => v,
        ItemRotation.CounterClockwise => float2(-v.y, v.x),
        ItemRotation.Reversed => float2(-v.x, -v.y),
        _ => float2(v.y, -v.x)
    };

    [Fact]
    public void FacingReadsIdenticallyForEveryRotation()
    {
        using var cache = OpenCatalog();
        var ship = Build(cache, out var items, out var hullData);
        var thrusters = ship.GetBehaviors<Thruster>().ToList();
        Assert.Equal(Rotations.Length, thrusters.Count);
        foreach (var heading in new[] { float2(0, 1), float2(1, 0), normalize(float2(.6f, -.8f)), normalize(float2(-.28f, .96f)) })
        {
            ship.Direction = heading;
            foreach (var thruster in thrusters)
            {
                var item = thruster.Item;
                var rotation = item.EquippableItem.Rotation;
                var rotated = Pre(heading, rotation);

                Assert.Equal(float3(rotated.x, 0, rotated.y), thruster.Direction);
                Assert.Equal(normalize(float3(rotated.x, 0, rotated.y)), FireControl.MountDirection(item));

                var toCenter = hullData.Shape.CenterOfMass
                    - hullData.Shape.Inset(items.GetData(item.EquippableItem).Shape, item.Position, rotation).CenterOfMass;
                var torque = -dot(normalize(toCenter), Pre(float2(1, 0), rotation));
                Assert.Equal(torque, thruster.Torque);

                // Weapon arcs (InArc) and the aim's mount direction are decided by this one facing: a sweep of bearings,
                // at a 110-degree arc, so both sides of the edge are crossed.
                var arc = FireControl.ArcFor(item);
                for (var k = 0; k < 24; k++)
                {
                    var angle = k * MathF.PI / 12f + .01f;
                    var toTarget = float3(sin(angle), 0, cos(angle));
                    var expectedBears = dot(normalize(float3(rotated.x, 0, rotated.y)), normalize(toTarget)) >= cos(radians(arc / 2f));
                    Assert.Equal(arc >= 360f || expectedBears, FireControl.InArc(item, toTarget));
                }

                Assert.True(item.Active.Value);
                var thrust = 37f;
                var settings = items.GameplaySettings;
                var push = -Pre(float2(0, 1), rotation) * thrust * settings.ThrustScale / ship.Mass;
                Assert.Equal(float3(push.x, push.y, torque * thrust * settings.TorqueMultiplier / ship.Mass), thruster.Column(thrust));
            }
            Assert.True(thrusters.Count(t => MathF.Abs(t.Torque) > .05f) >= 3, "the fixture must give most columns a real torque");
        }
    }
}
