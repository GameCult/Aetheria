/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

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
using float4 = CultMath.float4;
using int2 = CultMath.int2;

public abstract class MiningFixture : IDisposable
{
    protected const float Dt = .05f;
    internal readonly TempDirectory Temp = new TempDirectory();
    protected readonly List<CultCache> Caches = new List<CultCache>();
    protected int FixtureCount;
    internal uint GalaxySeed;

    public virtual void Dispose()
    {
        foreach (var cache in Caches) cache.Dispose();
        Temp.Dispose();
    }

    internal static PerformanceStat Constant(float v) => new PerformanceStat { Min = v, Max = v };

    protected static GameplaySettings GameSettings() => new GameplaySettings
    {
        DefaultEntitySettings = new EntitySettings(),
        Tiers = new[] { new RarityTier { Name = "Common", Quality = .5f, Color = new float3(1, 1, 1) } },
        QualityPriceModifier = new ExponentialLerp(),
        VisibilityDecay = .5f,
        TargetInfoDecay = .5f,
        TargetDetectionInfoThreshold = .1f,
        SchematicCellSize = 2f,
        FiringArc = 90f
    };

    public static PlanetSettings PlanetSettings(float lightRadius = 1000f) => new PlanetSettings
    {
        WellStrength = new ExponentialCurve { Constant = 9f },
        RocheLimit = new ExponentialCurve { Constant = 1f },
        AsteroidSize = new ExponentialLerp { Minimum = 2f, Maximum = 9f, Exponent = 1.7f },
        AsteroidHitpoints = new ExponentialLerp { Minimum = 20f, Maximum = 220f, Exponent = 1.6f },
        AsteroidRespawnTime = new ExponentialLerp { Minimum = 8f, Maximum = 96f, Exponent = 1.2f },
        AsteroidYield = new ExponentialLerp { Minimum = 2f, Maximum = 6f, Exponent = 1f },
        ChunkCompositionVariance = .5f,
        BodyRadius = new ExponentialCurve(),
        LightRadius = new ExponentialCurve { Constant = lightRadius }
    };

    protected static BezierCurve Falloff() => new BezierCurve
    {
        Keys = new[] { new float4(0, 1, 0, 0), new float4(1, .3f, 0, 0) }
    };

    internal sealed class Scene
    {
        public string Dir;
        public CultCache Cache;
        public ItemManager Items;
        public Zone Zone;
        public HullData Hull;
        public GearData Eye;
        public GearData DimEye;
        public ZonePack Pack;
        public List<CultRecordKey> Belts = new List<CultRecordKey>();
        public List<FieldKindData> Kinds = new List<FieldKindData>();
    }

    internal sealed class BeltSpec
    {
        public Asteroid[] Asteroids;
        public FieldKindData Kind;
    }

    public static Asteroid Rock(float distance, float phase = 0f, float size = .5f) =>
        new Asteroid { Distance = distance, Phase = phase, Size = size, RotationSpeed = .1f };

    internal Scene BuildScene(FieldKindData[] kinds = null, params BeltSpec[] belts) => BuildSceneAt(float2.zero, kinds, belts);

    internal Scene BuildSceneAt(float2 sunAt, FieldKindData[] kinds, params BeltSpec[] belts) =>
        BuildSceneAt(sunAt, 1000f, 0, null, kinds, belts);

    internal Scene BuildSceneAt(float2 sunAt, float lightRadius, double time, float2[] moreSuns, FieldKindData[] kinds, params BeltSpec[] belts)
    {
        var dir = Path.Combine(Temp.Path, $"scene{FixtureCount++}");
        Directory.CreateDirectory(dir);
        var cache = AetheriaStores.Open(Path.Combine(dir, "Aetheria.cc"), Path.Combine(dir, "run.cc"), catalogWritable: true);
        Caches.Add(cache);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hullShape = new Shape(5, 5);
        foreach (var cell in hullShape.AllCoordinates) hullShape[cell] = true;
        var hull = new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = hullShape, Durability = 10, Mass = 1000 };
        cache.Upsert(hull);
        var eye = Gear("Eye", new SensorData
        {
            Sensitivity = Constant(3f), SensitivityCurve = Falloff(), PingBoost = Constant(.02f),
            PingEnergy = Constant(0f), PingRange = Constant(300f), PingCooldown = Constant(4f)
        });
        cache.Upsert(eye);
        var dimEye = Gear("Dim eye", new SensorData
        {
            Sensitivity = Constant(.01f), SensitivityCurve = Falloff(), PingBoost = Constant(.02f),
            PingEnergy = Constant(0f), PingRange = Constant(300f), PingCooldown = Constant(4f)
        });
        cache.Upsert(dimEye);
        foreach (var kind in kinds ?? Array.Empty<FieldKindData>()) cache.Upsert(kind);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), GameSettings(), _ => { });

        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = sunAt }).Key;
        var sun = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit) },
            Planets = { new CultRecordRef<BodyData>(sun) },
            Radius = 5000f, Mass = 10000f, Time = time
        };
        foreach (var at in moreSuns ?? Array.Empty<float2>())
        {
            var orbit = cache.Upsert(new OrbitData { FixedPosition = at }).Key;
            pack.Orbits.Add(new CultRecordRef<OrbitData>(orbit));
            pack.Planets.Add(new CultRecordRef<BodyData>(cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(orbit), Mass = 1f }).Key));
        }
        var scene = new Scene { Dir = dir, Cache = cache, Items = items, Hull = hull, Eye = eye, DimEye = dimEye, Pack = pack };
        scene.Kinds.AddRange(kinds ?? Array.Empty<FieldKindData>());
        foreach (var spec in belts)
        {
            var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
            var belt = new AsteroidBeltData { Orbit = new CultRecordRef<OrbitData>(beltOrbit), Asteroids = spec.Asteroids };
            if (spec.Kind != null) belt.Kind = cache.RefOf(spec.Kind);
            var key = cache.Upsert(belt).Key;
            pack.Orbits.Add(new CultRecordRef<OrbitData>(beltOrbit));
            pack.Planets.Add(new CultRecordRef<BodyData>(key));
            scene.Belts.Add(key);
        }
        scene.Zone = new Zone(items, PlanetSettings(lightRadius), pack, new GalaxyZone { Name = "MiningScene", Owner = null },
            GalaxySeed == 0 ? null : RunSeedFixture.Continue(cache, "MiningScene", GalaxySeed));
        return scene;
    }

    internal static FieldKindData Kind(string name, float crossSection, float weight = 1f) =>
        new FieldKindData { Name = name, CrossSection = crossSection, GenerationWeight = weight };

    internal static BeltSpec Belt(FieldKindData kind, params Asteroid[] asteroids) => new BeltSpec { Kind = kind, Asteroids = asteroids };

    internal static float2 At(Scene s, ChunkId chunk) => s.Zone.ChunkPose(chunk.Field, chunk.Index).xy;

    internal static float ExpectedVisibility(Scene s, ChunkId chunk, FieldKindData kind)
    {
        var cells = s.Zone.ChunkRadius(chunk) / 2f;
        return kind.CrossSection * PI * cells * cells * s.Zone.GetLight(At(s, chunk));
    }

    internal static GearData Gear(string name, BehaviorData behavior) => new GearData
    {
        Name = name, Hardpoint = HardpointType.Tool, Shape = new Shape(), Durability = 1,
        MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
        Behaviors = { behavior }
    };

    internal static EquippableItem Mint(Scene s, ItemData design) => new EquippableItem
    {
        Data = s.Cache.RefOf<ItemData>(design),
        Durability = design is EquippableItemData equippable ? equippable.Durability : 0,
        Lot = s.Items.Lots.Add(new Lot { Design = s.Cache.RefOf<ItemData>(design), Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
    };

    internal Ship SpawnShip(Scene s, float2 at, bool sensor = false, float crossSection = 0f, bool secondSensor = false, bool dimSensor = false, params float[] weaponRanges)
    {
        var ship = new Ship(s.Items, s.Zone, Mint(s, s.Hull), new EntitySettings());
        if (sensor) Assert.True(ship.TryEquip(Mint(s, s.Eye)));
        if (secondSensor) Assert.True(ship.TryEquip(Mint(s, s.Eye)));
        if (dimSensor) Assert.True(ship.TryEquip(Mint(s, s.DimEye)));
        if (crossSection > 0f)
        {
            var mirror = Gear($"Mirror {crossSection}", new ReflectorData { CrossSection = Constant(crossSection) });
            s.Cache.Upsert(mirror);
            Assert.True(ship.TryEquip(Mint(s, mirror)));
        }
        foreach (var range in weaponRanges)
        {
            var gun = Gear($"Gun {range}", new InstantWeaponData { Range = Constant(range) });
            s.Cache.Upsert(gun);
            Assert.True(ship.TryEquip(Mint(s, gun)));
        }
        s.Zone.Admit(ship, piloted: false);
        Hold(ship, at);
        ship.Aim = float3(0, 0, 1);
        return ship;
    }

    protected static void Hold(Entity entity, float2 at)
    {
        entity.Position = float3(at.x, entity.Position.y, at.y);
        entity.Velocity = float2.zero;
        entity.Direction = float2(0, 1);
    }

    protected static void Tick(params (Entity entity, float2 at)[] held)
    {
        foreach (var (entity, at) in held)
        {
            Hold(entity, at);
            entity.Update(Dt);
        }
    }

    internal static void ChunksWithin(Scene s, float2 from, float range, List<ChunkId> into)
    {
        var candidates = new List<TargetCandidate>();
        s.Zone.Targets.Within(new TargetSearch(from, range), candidates);
        into.Clear();
        into.AddRange(candidates.Where(c => c.Target.Chunk.HasValue).Select(c => c.Target.Chunk.Value));
    }

    internal static IEnumerable<ChunkId> AllChunks(Scene s) =>
        s.Belts.SelectMany(b => Enumerable.Range(0, ((AsteroidBeltData) s.Zone.Planets[b]).Asteroids.Length).Select(i => new ChunkId(b, i)));

    protected static Asteroid[] Annulus(System.Random rng, int count, float inner, float outer) =>
        Enumerable.Range(0, count).Select(_ =>
            Rock(sqrt(inner * inner + (float) rng.NextDouble() * (outer * outer - inner * inner)), (float) rng.NextDouble(),
                (float) rng.NextDouble())).ToArray();

    internal Ship Observer(Scene s, float2 at, float reach, float sensitivity, BezierCurve curve)
    {
        var eye = Gear($"Eye {Guid.NewGuid():N}", new SensorData
        {
            Sensitivity = Constant(sensitivity), SensitivityCurve = curve, PingBoost = Constant(.02f),
            PingEnergy = Constant(0f), PingRange = Constant(300f), PingCooldown = Constant(4f)
        });
        s.Cache.Upsert(eye);
        var gun = Gear($"Gun {reach}", new InstantWeaponData { Range = Constant(reach) });
        s.Cache.Upsert(gun);
        var ship = new Ship(s.Items, s.Zone, Mint(s, s.Hull), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(s, eye)));
        Assert.True(ship.TryEquip(Mint(s, gun)));
        s.Zone.Admit(ship, piloted: false);
        Hold(ship, at);
        ship.Aim = float3(0, 0, 1);
        Tick((ship, at));
        return ship;
    }

    protected const float RigDistance = 100f;

    internal sealed class MiningRig
    {
        public Scene Scene;
        public Zone Zone => Scene.Zone;
        public Ship Shooter;
        public EquippedItem GunItem;
        public Weapon Gun;
        public ChunkId Rock;
        public List<ShotOutcome> Resolved = new List<ShotOutcome>();
    }

    internal MiningRig BuildMiningRig(
        bool sensor = true, bool launcher = false, float damage = 10f, float velocity = 0f, float spread = 0f,
        float precision = 1f, float effective = float.PositiveInfinity, WeaponFuse? fuse = null, float blastRadius = 0f,
        float rockSize = 0f, float crossSection = 20f, bool target = true, float tracking = 1000000f, FieldKindData kind = null, uint galaxySeed = 0)
    {
        GalaxySeed = galaxySeed;
        kind ??= Kind("Asteroid", crossSection);
        var scene = BuildScene(new[] { kind }, Belt(kind, Rock(RigDistance, .25f, rockSize)));
        var gear = Gear("Targeting", new TargetingSystemData
        {
            Accuracy = Constant(1f), Resolution = Constant(1000f),
            Precision = Constant(precision), Tracking = Constant(tracking)
        });
        scene.Cache.Upsert(gear);
        InstantWeaponData behavior = launcher ? new LockWeaponData
        {
            LockSpeed = Constant(1000), SensorImpact = Constant(1), LockAngle = Constant(180),
            DirectionImpact = Constant(1), Decay = Constant(1)
        } : new InstantWeaponData();
        behavior.Damage = Constant(damage);
        behavior.Range = Constant(500f);
        behavior.MinRange = Constant(0);
        behavior.EffectiveRange = Constant(effective);
        behavior.DamageAtMaxRange = 0f;
        behavior.Velocity = Constant(velocity);
        behavior.Spread = Constant(spread);
        behavior.DamageSpread = Constant(0);
        behavior.Penetration = Constant(0);
        behavior.Count = Constant(1);
        behavior.BurstTime = Constant(0);
        behavior.Cooldown = Constant(1000);
        var gun = new WeaponItemData
        {
            Name = "Gun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Fuse = fuse, BlastRadius = blastRadius, Behaviors = { behavior }
        };
        scene.Cache.Upsert(gun);

        var shape = new Shape(5, 5);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        var hull = new HullData
        {
            Name = "Gunship", HullType = HullType.Ship, Shape = shape, Durability = 10, Mass = 1000,
            Hardpoints = { new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() } }
        };
        scene.Cache.Upsert(hull);
        var shooter = new Ship(scene.Items, scene.Zone, Mint(scene, hull), new EntitySettings());
        if (sensor) Assert.True(shooter.TryEquip(Mint(scene, scene.Eye)), "eye");
        Assert.True(shooter.TryEquip(Mint(scene, gear)), "targeting");
        var minted = Mint(scene, gun);
        Assert.True(shooter.TryEquip(minted, new int2(0, 0)), "gun");
        scene.Zone.Admit(shooter, piloted: false);
        shooter.Position = float3.zero;
        shooter.Direction = float2(0, 1);
        shooter.Aim = float3(0, 0, 1);

        shooter.Update(.05f);
        shooter.Position = float3.zero;
        shooter.Velocity = float2.zero;
        var item = shooter.Equipment.Single(x => x.EquippableItem == minted);
        var rig = new MiningRig
        {
            Scene = scene, Shooter = shooter, GunItem = item, Gun = (Weapon) item.Behaviors.Single(b => b is Weapon),
            Rock = new ChunkId(scene.Belts[0], 0)
        };
        scene.Zone.ShotResolved.Subscribe(outcome => rig.Resolved.Add(outcome));
        if (target && sensor) Assert.True(shooter.SetTarget(rig.Rock), "target");
        return rig;
    }

    internal static void RunRig(MiningRig rig, float seconds)
    {
        for (var elapsed = 0f; elapsed < seconds; elapsed += .01f) rig.Zone.Update(.01f);
    }

    internal static SimpleCommodityData Commodity(string name, int maxStack = 100) =>
        new SimpleCommodityData { Name = name, Shape = new Shape(), Price = 5, MaxStack = maxStack };

    internal static void Stock(Scene scene, FieldKindData kind, params (SimpleCommodityData Ore, float Abundance)[] yields)
    {
        kind.Yields.Clear();
        foreach (var (ore, abundance) in yields)
        {
            scene.Cache.Upsert(ore);
            kind.Yields.Add(new FieldYield { Commodity = scene.Cache.RefOf(ore), Abundance = abundance });
        }
        scene.Cache.Upsert(kind);
    }

    internal static EquippedCargoBay Bay(Scene scene, Ship ship, int width, int height, string name)
    {
        var shape = new Shape(width, height);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        var data = new CargoBayData { Name = name, Shape = new Shape(), InteriorShape = shape, Price = 1, Durability = 4 };
        scene.Cache.Upsert(data);
        var bay = new EquippedCargoBay(scene.Items, Mint(scene, data), new int2(1, 1), ship, name);
        ship.CargoBays.Add(bay);
        return bay;
    }

    internal static int Units(IEnumerable<ItemInstance> items, string ore, Scene scene) =>
        items.OfType<SimpleCommodity>().Where(c => scene.Items.GetData(c).Name == ore).Sum(c => c.Quantity);

    internal static int Units(EquippedCargoBay bay, string ore, Scene scene) => Units(bay.Cargo.Keys, ore, scene);
}

internal static class ChunkWearTestExtensions
{
    public static bool Breaks(this Zone zone, ChunkId chunk, float damage)
    {
        var there = zone.ChunkExists(chunk);
        zone.Wear(chunk, damage);
        return there && !zone.ChunkExists(chunk);
    }

    public static List<CultRecordRef<OrbitData>> ConvertToRefList(this IEnumerable<CultRecordKey> keys)
    {
        var list = new List<CultRecordRef<OrbitData>>();
        foreach (var key in keys) list.Add(new CultRecordRef<OrbitData>(key));
        return list;
    }
}
