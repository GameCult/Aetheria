/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CultMath;
using GameCult.Caching;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public abstract class ContactRevealFixture : IDisposable
{
    internal readonly TempDirectory Temp = new TempDirectory("aetheria-contact-");
    protected string Catalog => Path.Combine(Temp.Path, "Aetheria.cc");
    protected CultCache _openCache;
    protected ItemManager _items;
    protected Zone _zone;
    protected CultRecordRef<Faction> _maker;
    protected int _nextLot = 1000;
    // Lots a test built through the ItemManager for the next mount of that name, ahead of Add (a ship takes no gear once deployed).
    protected readonly Dictionary<string, int> _preparedLots = new Dictionary<string, int>();

    protected const float Identify = .8f;
    protected const float ScanStep = .125f;

    protected ContactRevealFixture()
    {
        using (var cache = AetheriaStores.Open(Catalog, catalogWritable: true))
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new Faction { Name = "Maker", ShortName = "MKR" });
            var solid = new Shape(5, 5);
            foreach (var cell in solid.AllCoordinates) solid[cell] = true;
            cache.Upsert(new HullData
            {
                Name = "Rack", HullType = HullType.Ship, Shape = solid, Durability = 1000000, Mass = 1000,
                Hardpoints =
                {
                    new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() },
                    new HardpointData { Type = HardpointType.Sensors, Position = new int2(1, 0), Shape = new Shape() },
                    new HardpointData { Type = HardpointType.Sensors, Position = new int2(2, 0), Shape = new Shape() }
                }
            });
            // Layout-aim: a hull whose mounts are bigger than what is fitted to them. The reactor mount covers the 2x2 block at
            // (3,3), off the origin and against the hull's far edge, while the reactor is the one cell at (3,3), so the mount's
            // centre (3.5, 3.5) is not the reactor's (3, 3) and the two price a shot apart.
            var bayBlock = new Shape(2, 2);
            foreach (var cell in bayBlock.AllCoordinates) bayBlock[cell] = true;
            var bayHull = new Shape(5, 5);
            foreach (var cell in bayHull.AllCoordinates) bayHull[cell] = true;
            cache.Upsert(new HullData
            {
                Name = "Bay", HullType = HullType.Ship, Shape = bayHull, Durability = 1000000, Mass = 1000,
                Hardpoints =
                {
                    new HardpointData { Type = HardpointType.Reactor, Position = new int2(3, 3), Shape = bayBlock },
                    new HardpointData { Type = HardpointType.Shield, Position = new int2(3, 0), Shape = new Shape() },
                    new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 3), Shape = new Shape() }
                }
            });
            // Layout-aim: a hull off the diagonal with two mounts of one type. The first Sensors mount covers (0,0) and (1,0), the
            // second (2,3) and (3,3): a transposed position gives another cell, and a rule that matches mounts by type cannot
            // tell the two apart.
            var wingMount = new Shape(2, 1);
            foreach (var cell in wingMount.AllCoordinates) wingMount[cell] = true;
            var wingHull = new Shape(5, 5);
            foreach (var cell in wingHull.AllCoordinates) wingHull[cell] = true;
            cache.Upsert(new HullData
            {
                Name = "Wing", HullType = HullType.Ship, Shape = wingHull, Durability = 1000000, Mass = 1000,
                Hardpoints =
                {
                    new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = wingMount },
                    new HardpointData { Type = HardpointType.Sensors, Position = new int2(2, 3), Shape = wingMount }
                }
            });
            var bayReactor = Tool("BayReactor", new ReactorData { Charge = Const(1000), Efficiency = Const(1), OverloadEfficiency = Const(1), ThrottlingFactor = Const(2) });
            bayReactor.Hardpoint = HardpointType.Reactor;
            cache.Upsert(bayReactor);
            cache.Upsert(Eye("Eye", sensitivity: 2f));
            cache.Upsert(Eye("Ear", sensitivity: 4f));
            // Narrow beams (10 degrees, facing +z) so a hearer off the beam is never painted: the ping is heard at its
            // PingRange (300) over the intercept factor.
            cache.Upsert(Eye("Shout", sensitivity: 2f, interceptFactor: 2f, beamWidth: 10f));
            cache.Upsert(Eye("Roar", sensitivity: 2f, interceptFactor: .5f, beamWidth: 10f));
            // The catalog's sensor alpha (AetherDb sensor-stat-set): .5 to 2 over one Quality term on the equipped lot's
            // emission-discipline role, exponent log2(3) so a middling part (.5) reads 1.
            var disciplined = Eye("Disciplined", sensitivity: 2f);
            disciplined.Roles.Add(new ItemRole { Name = "emission-discipline" });
            disciplined.Behaviors.OfType<SensorData>().Single().InterceptFactor = DisciplineStat();
            cache.Upsert(disciplined);
            var disciplinedScanner = Tool("DisciplinedScanner", ScannerBehavior(range: 200f, scanTime: 2f));
            disciplinedScanner.Roles.Add(new ItemRole { Name = "emission-discipline" });
            disciplinedScanner.Behaviors.OfType<ScannerData>().Single().InterceptFactor = DisciplineStat();
            cache.Upsert(disciplinedScanner);
            cache.Upsert(Listener("Listener", 3f));
            cache.Upsert(new ConsumableItemData { Name = "Earpiece", Duration = 30f, Shape = new Shape(), Behaviors = { new ListenerData { Multiple = Const(3f) } } });
            cache.Upsert(Listener("Wide", 5f));
            cache.Upsert(Listener("Narrow", 1.5f));
            cache.Upsert(Listener("Hush", .5f));
            cache.Upsert(new ConsumableItemData { Name = "HushEarpiece", Duration = 30f, Shape = new Shape(), Behaviors = { new ListenerData { Multiple = Const(.5f) } } });
            cache.Upsert(new ConsumableItemData { Name = "WideEarpiece", Duration = 30f, Shape = new Shape(), Behaviors = { new ListenerData { Multiple = Const(5f) } } });
            cache.Upsert(new ConsumableItemData { Name = "NarrowEarpiece", Duration = 30f, Shape = new Shape(), Behaviors = { new ListenerData { Multiple = Const(1.5f) } } });
            cache.Upsert(Tool("Reactor", new ReactorData { Charge = Const(1000), Efficiency = Const(1), OverloadEfficiency = Const(1), ThrottlingFactor = Const(2) }));
            cache.Upsert(Tool("Targeting", new TargetingSystemData { Accuracy = Const(1), Resolution = Const(1000f), Precision = Const(1000f), Tracking = Const(1000000f) }));
            cache.Upsert(Tool("Thruster", new ThrusterData { Thrust = Const(100), Visibility = Const(10), Heat = Const(0), EnergyUsage = Const(10) }));
            cache.Upsert(Tool("Radiator", new RadiatorData
            {
                Emissivity = Const(3), PumpedHeat = Const(0), TemperatureFloor = 0, WasteHeat = Const(0), EnergyUsage = Const(0), ThermalMass = Const(1000)
            }));
            // Launch suppressors (aetheria-ew): one solid cell each, so the heat they pay has a cell to land in. Rated 400.
            cache.Upsert(Suppressor("Suppressor", factor: .1f, heatPerUnit: 2f));
            cache.Upsert(Suppressor("SuppressorCold", factor: .1f, heatPerUnit: 0f));
            cache.Upsert(Suppressor("SuppressorOpen", factor: 1f, heatPerUnit: 2f));
            cache.Upsert(Suppressor("SuppressorHalf", factor: .5f, heatPerUnit: 1f));
            cache.Upsert(Suppressor("SuppressorFifth", factor: .2f, heatPerUnit: 10f));
            cache.Upsert(Suppressor("SuppressorBright", factor: 3f, heatPerUnit: 2f));
            cache.Upsert(Suppressor("SuppressorNegative", factor: -1f, heatPerUnit: 2f));
            var gun = Armed(new InstantWeaponData { Count = Const(1), BurstTime = Const(0), Cooldown = Const(1) }, 5);
            cache.Upsert(new WeaponItemData
            {
                Name = "Gun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
                MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
                Fuse = WeaponFuse.Proximity, BlastRadius = 30f,
                Behaviors = { gun }
            });
            cache.Upsert(new WeaponItemData
            {
                Name = "Beam", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
                MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
                Fuse = WeaponFuse.Proximity, BlastRadius = 30f,
                Behaviors = { Armed(new ConstantWeaponData(), 0) }
            });
            // Weapons authored so the rated figure is a function of every stat: a falling damage curve, a Range span, a
            // MinRange above 0, burst and charge spans (a stat with no terms resolves to its Max live).
            cache.Upsert(SpannedWeapon("SpanGun", Spanned(new InstantWeaponData { BurstTime = Const(0) })));
            cache.Upsert(SpannedWeapon("SpanCharged", Spanned(new ChargedWeaponData
            {
                BurstTime = Const(0), ChargeTime = Span(1, 3), ChargeEnergy = Const(1), ChargeHeat = Const(0), ChargeFiringDamageMultiplier = 2f
            })));
            cache.Upsert(SpannedWeapon("SpanBeam", Spanned(new ConstantWeaponData())));
            cache.Upsert(Locker("Locker", interceptFactor: null));
            cache.Upsert(Locker("Hushed", interceptFactor: 4f));
            // Scanners (cut inspection-scanner): range 200 and a two second scan; "QuietScanner" is heard at a quarter of it.
            cache.Upsert(Tool("Scanner", ScannerBehavior(range: 200f, scanTime: 2f)));
            cache.Upsert(Tool("QuietScanner", ScannerBehavior(range: 200f, scanTime: 2f, interceptFactor: 4f)));
            cache.Upsert(new ConsumableItemData
            {
                Name = "ScannerCharge", Duration = 30f, Shape = new Shape(),
                Behaviors = { ScannerBehavior(range: 200f, scanTime: 2f) }
            });
            cache.Upsert(new ConsumableItemData
            {
                Name = "Pinger", Duration = 30f, Shape = new Shape(),
                Behaviors = { SensorBehavior(sensitivity: 2f) }
            });
            cache.FlushAsync().Wait();
        }

        _openCache = AetheriaStores.Open(Catalog, catalogWritable: true);
        var ledger = new ProvenanceLedger();
        for (var lot = 1000; lot < 2000; lot++) ledger.Lots[lot] = new Lot { Origin = new Attributed(), Quality = 1 };
        _items = new ItemManager(1u, _openCache, ledger, new GameplaySettings
        {
            DefaultEntitySettings = new EntitySettings(),
            Tiers = new[] { new RarityTier { Name = "Common", Quality = .5f, Color = new float3(1, 1, 1) } },
            QualityPriceModifier = new ExponentialLerp(),
            TargetDetectionInfoThreshold = .1f,
            TargetGearInfoThreshold = .8f,
            TargetInfoDecay = .5f,
            VisibilityDecay = 100f,
            BearingMemory = 2f,
            FiringArc = 170,
            CommitHorizon = .5f,
            SchematicCellSize = 2f,
            UnaidedAccuracy = .05f,
            UnaidedTracking = 10f,
            UnaidedPrecision = 1000f,
            AgentMinHitProbability = 0f,
            BeamResolveInterval = .1f,
            HeatRadiationMultiplier = 0f, // a hull radiates nothing unless a test says so
            HeatRadiationExponent = 1f
        }, _ => { });
        _maker = _openCache.RefOf(_openCache.GetByName<Faction>("Maker"));
        _zone = new Zone(_items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
    }

    public virtual void Dispose()
    {
        _openCache?.Dispose();
        Temp.Dispose();
    }

    protected static PerformanceStat Const(float v) => new PerformanceStat { Min = v, Max = v };

    protected static PerformanceStat Span(float min, float max) => new PerformanceStat { Min = min, Max = max };

    protected EquippableItemData DataOf(string name) => (EquippableItemData) _items.ItemData.GetByName<ItemData>(name);

    // The weapon fields every fixture weapon shares; a gun and a beam differ only in their behaviour type and magazine.
    protected static WeaponData Armed(WeaponData weapon, int magazine)
    {
        weapon.Damage = Const(100);
        weapon.Range = Const(40);
        weapon.MinRange = Const(0);
        weapon.Velocity = Const(0);
        weapon.Spread = Const(0);
        weapon.DamageSpread = Const(0);
        weapon.Penetration = Const(0);
        weapon.Energy = Const(50);
        weapon.Heat = Const(0);
        weapon.Visibility = Const(5);
        weapon.MagazineSize = magazine;
        return weapon;
    }

    protected static WeaponData Spanned(WeaponData weapon)
    {
        Armed(weapon, 5);
        weapon.Damage = Span(10, 100);
        weapon.MinRange = Span(0, 20);
        weapon.Range = Span(50, 120);
        weapon.EffectiveRange = Span(30, 60);
        weapon.DamageAtMaxRange = .2f;
        if (weapon is InstantWeaponData instant)
        {
            instant.Count = Span(1, 2);
            instant.Cooldown = Span(8, 2);
        }
        return weapon;
    }

    protected static WeaponItemData SpannedWeapon(string name, WeaponData weapon) => new WeaponItemData
    {
        Name = name, Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
        MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
        Fuse = WeaponFuse.Proximity, BlastRadius = 30f,
        Behaviors = { weapon }
    };

    protected static GearData Suppressor(string name, float factor, float heatPerUnit)
    {
        var cell = new Shape(1, 1);
        cell[new int2(0, 0)] = true;
        return new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = cell, Durability = 10,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = { new LaunchSuppressorData { Factor = Const(factor), HeatPerUnit = Const(heatPerUnit), RatedTemperature = Const(400f) } }
        };
    }

    // A launcher with Range 1000, heard at that Range over its intercept factor while it paints.
    protected static GearData Locker(string name, float? interceptFactor) => new GearData
    {
        Name = name, Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
        MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
        Behaviors =
        {
            new LauncherData
            {
                Damage = Const(0), Range = Const(1000), MinRange = Const(0), Velocity = Const(0),
                Spread = Const(0), DamageSpread = Const(0), Penetration = Const(0), Count = Const(1),
                BurstTime = Const(0), Cooldown = Const(1000),
                LockSpeed = Const(.6f), SensorImpact = Const(1), LockAngle = Const(30), DirectionImpact = Const(1), Decay = Const(.1f),
                InterceptFactor = interceptFactor.HasValue ? Const(interceptFactor.Value) : null
            },
            // A munition design carries one of each part (missile-stats); the reveal tests read none of them.
            new MunitionHullData(), new MunitionThrusterData(), new MunitionSeekerData(), new MunitionControlData(), new MunitionFuelData()
        }
    };

    protected static SensorData SensorBehavior(float sensitivity, float? interceptFactor = null, float? beamWidth = null) => new SensorData
    {
        Sensitivity = Const(sensitivity),
        SensitivityCurve = new BezierCurve { Keys = new[] { float4(0, 1, 0, 0), float4(1, 1, 0, 0) } }, // the same gain at every bearing
        PingBoost = Const(.0001f), PingEnergy = Const(0), PingRange = Const(300), PingCooldown = Const(4),
        InterceptFactor = interceptFactor.HasValue ? Const(interceptFactor.Value) : null,
        BeamWidth = beamWidth.HasValue ? Const(beamWidth.Value) : null
    };

    protected static GearData Eye(string name, float sensitivity, float? interceptFactor = null, float? beamWidth = null) => new GearData
    {
        Name = name, Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
        MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
        Behaviors = { SensorBehavior(sensitivity, interceptFactor, beamWidth) }
    };

    // The catalog's intercept factor (AetherDb sensor-stat-set and inspection-scanner): .5 to 2 over one Quality term on the
    // lot's emission-discipline, exponent log2(3).
    protected static PerformanceStat DisciplineStat() => new PerformanceStat
    {
        Min = .5f, Max = 2f,
        Terms = { new StatTerm { Source = StatSource.Quality, Exponent = MathF.Log(3f) / MathF.Log(2f), Role = "emission-discipline" } }
    };

    protected static GearData Tool(string name, BehaviorData behavior) => new GearData
    {
        Name = name, Hardpoint = HardpointType.Tool, Shape = new Shape(), Durability = 10,
        MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
        Behaviors = { behavior }
    };

    protected static GearData Listener(string name, float multiple)
    {
        var cell = new Shape(1, 1);
        cell[new int2(0, 0)] = true;
        return new GearData
        {
            Name = name, Hardpoint = HardpointType.Tool, Shape = cell, Durability = 10,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = { new ListenerData { Multiple = Const(multiple) } }
        };
    }

    protected void Activate(Ship ship, string consumable)
    {
        var data = _openCache.GetByName<ConsumableItemData>(consumable);
        ship.ActivateConsumable(Assert.IsType<ConsumableItem>(_items.CreateInstance(_items.CreateLot(data, _maker, .5f))));
    }

    protected EquippableItem Make(string name) => new EquippableItem
    {
        Data = _items.ItemData.RefOf<ItemData>(_items.ItemData.GetByName<ItemData>(name)), Durability = 10,
        Lot = _preparedLots.Remove(name, out var prepared) ? prepared : _nextLot++
    };

    // A ship at `position` with `mounts` on its sensor hardpoints in order, the tools on free cells and a thruster
    // on the centre column. A ship with a gun also gets the reactor and targeting a gun needs to fire.
    protected Ship Add(float3 position, string[] mounts = null, string[] tools = null, bool thruster = false)
    {
        var hullRef = _items.ItemData.RefOf<ItemData>(_items.ItemData.GetByName<HullData>("Rack"));
        var ship = new Ship(_items, _zone, new EquippableItem { Data = hullRef, Durability = 1000000, Lot = _nextLot++ }, new EntitySettings())
            { Faction = new Faction { Name = "F" + Guid.NewGuid().ToString("N") } };
        var cell = 0;
        foreach (var mount in mounts ?? new string[0]) Assert.True(ship.TryEquip(Make(mount), new int2(cell++, 0)));
        if (thruster) Assert.True(ship.TryEquip(Make("Thruster"), new int2(2, 1)));
        foreach (var name in (tools ?? new string[0]).Concat(mounts != null && mounts.Contains("Gun") ? new[] { "Targeting", "Reactor" } : new string[0]))
        {
            var item = Make(name);
            Assert.True(ship.TryFindSpace(item, out var at));
            Assert.True(ship.TryEquip(item, at));
        }
        _zone.Admit(ship, piloted: false);
        ship.Position = position;
        ship.Aim = float3(0, 0, 1);
        _zone.Update(0f); // brings the gear online
        return ship;
    }

    protected void Tick(float dt) => _zone.Update(dt);

    protected static EquippedItem[] Guns(Entity e) => e.Equipment.Where(i => i.Behaviors.Any(b => b is InstantWeapon && !(b is LockWeapon))).ToArray();

    // Fires the given gun and ticks until its light shows; returns the zone clock of that tick.
    protected float Fire(Ship ship, EquippedItem item)
    {
        var gun = (InstantWeapon) item.Behaviors.Single(b => b is InstantWeapon);
        var capacitor = (InputCapacitor) typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(gun);
        capacitor.AddCharge(1000f);
        ship.SetTarget(TargetRef.None);
        gun.Activate();
        gun.Deactivate();
        for (var i = 0; i < 10; i++)
        {
            Tick(.1f);
            if (ship.VisibilitySources.ContainsKey(gun)) return _zone.Time;
        }
        throw new Exception("fixture: the gun fires");
    }

    protected static float Track(Entity observer, Entity subject) =>
        observer.EntityInfoGathered.TryGetValue(subject, out var info) ? info : 0f;

    protected static void AssertBearing(float x, float y, float2 bearing)
    {
        Assert.Equal(x, bearing.x, 4);
        Assert.Equal(y, bearing.y, 4);
    }

    protected static VapourCloud Hand(Zone zone, float2 at, float radius, float opacity)
    {
        var cloud = new VapourCloud { Body = new KinematicBody { Position = at }, Radius = radius, Opacity = opacity, Lifetime = 1000f };
        zone.Vent(cloud);
        return cloud;
    }

    protected Action SenseOf(Entity observer) =>
        (Action) Delegate.CreateDelegate(typeof(Action), observer, typeof(Entity).GetMethod("Sense", BindingFlags.Instance | BindingFlags.NonPublic));

    // The ways a ship leaves a zone: removed by anything, the warp path (Deactivate, then Remove) and death.
    protected static void Leave(Zone zone, Entity e, string how)
    {
        switch (how)
        {
            case "remove": zone.Remove(e); break;
            case "warp": e.Deactivate(); zone.Remove(e); break;
            case "death": e.Hull.Durability = 0f; e.HullDamage.OnNext(1f); break;
            default: throw new Exception("fixture: " + how);
        }
        Assert.False(zone.Entities.Contains(e), "fixture: the subject left the zone");
    }

    // Leaves the ship showing exactly `strength` of light: whatever its guns left glowing is put out first.
    protected static void ShowOnly(Entity e, float strength, EquippedItem item)
    {
        foreach (var source in e.VisibilitySources.Keys.ToArray()) e.SetSignature(source, SignatureChannel.Reflection, 0f, item);
        e.SetSignature(new object(), SignatureChannel.Reflection, strength, item);
        Assert.Equal(strength, e.Visibility, 4);
    }

    protected static float Freshest(Entity observer, Entity subject) => observer.RevealsOf(subject).Max(r => r.Time);

    protected static Sensor SensorOf(Entity e) => e.Equipment.SelectMany(i => i.Behaviors).OfType<Sensor>().Single();

    protected static EquippedItem SensorItemOf(Entity e) => e.Equipment.Single(i => i.Behaviors.Any(b => b is Sensor));

    // The pinger's first tick opens its ping cooldown; Ping() is refused before it. Returns the sweeping tick's clock.
    protected float PingAt(Entity pinger)
    {
        Tick(.1f);
        SensorOf(pinger).Ping();
        Tick(.1f);
        return _zone.Time;
    }

    // A launcher at the origin locking a ship 200 ahead of it. Two ticks: the first paint is published on the second.
    protected (Ship locker, Ship target) LockOn(string launcher)
    {
        var locker = Add(float3(0, 0, 0), new[] { launcher });
        var target = Add(float3(0, 0, 200));
        locker.SetIff(target, true);
        locker.EntityInfoGathered[target] = 1f;
        locker.SetTarget(target);
        locker.Aim = float3(0, 0, 1);
        return (locker, target);
    }

    // A Bay at `position`: its reactor on the reactor mount, a gun on the weapon mount when asked (with the targeting system
    // and reactor tool it needs to fire), and `tools` on free cells.
    protected Ship NewShip(string hull)
    {
        var hullRef = _items.ItemData.RefOf<ItemData>(_items.ItemData.GetByName<HullData>(hull));
        return new Ship(_items, _zone, new EquippableItem { Data = hullRef, Durability = 1000000, Lot = _nextLot++ }, new EntitySettings())
            { Faction = new Faction { Name = "F" + Guid.NewGuid().ToString("N") } };
    }

    protected Ship Place(Ship ship, float3 position)
    {
        _zone.Admit(ship, piloted: false);
        ship.Position = position;
        ship.Aim = float3(0, 0, 1);
        _zone.Update(0f);
        return ship;
    }

    protected Ship AddBay(float3 position, bool gun = false, string[] tools = null)
    {
        var ship = NewShip("Bay");
        Assert.True(ship.TryEquip(Make("BayReactor"), new int2(3, 3)));
        if (gun) Assert.True(ship.TryEquip(Make("Gun"), new int2(0, 3)));
        foreach (var name in (tools ?? new string[0]).Concat(gun ? new[] { "Targeting", "Reactor" } : new string[0]))
        {
            var item = Make(name);
            Assert.True(ship.TryFindSpace(item, out var at));
            Assert.True(ship.TryEquip(item, at));
        }
        return Place(ship, position);
    }

    // A Wing at `position` with a gun on each of its two Sensors mounts: gunA on the mount at (0,0), gunB at (2,3).
    protected (Ship wing, EquippedItem gunA, EquippedItem gunB) AddWing(float3 position)
    {
        var ship = NewShip("Wing");
        Assert.True(ship.TryEquip(Make("Gun"), new int2(0, 0)));
        Assert.True(ship.TryEquip(Make("Gun"), new int2(2, 3)));
        Place(ship, position);
        var gunA = ship.Equipment.Single(i => i.Data.Name == "Gun" && i.Position.x == 0);
        var gunB = ship.Equipment.Single(i => i.Data.Name == "Gun" && i.Position.x == 2);
        Assert.True(gunA.Hardpoint != null && gunB.Hardpoint != null && !ReferenceEquals(gunA.Hardpoint, gunB.Hardpoint), "fixture: each gun sits on its own mount");
        return (ship, gunA, gunB);
    }

    protected static EquippedItem Fitted(Entity e, string design) => e.Equipment.Single(i => i.Data.Name == design);

    // An observer at the origin that identifies a Bay 100 ahead (nothing revealed, nothing targeted).
    protected (Ship bay, Ship observer, EquippedItem reactor) Identified(float info = 1f)
    {
        var bay = AddBay(float3(0, 0, 100));
        var observer = Add(float3(0, 0, 0));
        observer.EntityInfoGathered[bay] = info;
        return (bay, observer, Fitted(bay, "BayReactor"));
    }

    protected static void Target(Entity observer, Entity subject)
    {
        observer.SetTarget(subject);
        Assert.True(ReferenceEquals(subject, observer.Target.Value.Entity), "fixture: the observer targets the ship");
    }

    protected static ScannerData ScannerBehavior(float range, float scanTime, float? interceptFactor = null) => new ScannerData
    {
        Range = Const(range), ScanTime = Const(scanTime),
        InterceptFactor = interceptFactor.HasValue ? Const(interceptFactor.Value) : null
    };

    protected static Scanner ScannerOf(Entity e) => e.Equipment.SelectMany(i => i.Behaviors).OfType<Scanner>().Single();

    protected static EquippedItem ScannerItemOf(Entity e) => e.Equipment.Single(i => i.Behaviors.Any(b => b is Scanner));

    // A scanner ship at the origin, with the named scanner and no sensor (an AI ship with a sensor pings once it loses its
    // track, which would paint the target beside the scan), tracking and targeting a ship `distance`
    // ahead that carries a reactor, a radiator and a suppressor, none of which ever acts.
    protected (Ship scanner, Ship target) ScanOn(string scanner = "Scanner", float distance = 100f, float info = .5f, string[] targetMounts = null)
    {
        var target = Add(float3(0, 0, distance), targetMounts, tools: new[] { "Reactor", "Radiator", "SuppressorCold" });
        var s = Add(float3(0, 0, 0), tools: new[] { scanner });
        s.EntityInfoGathered[target] = info;
        s.SetTarget(target);
        Assert.True(ReferenceEquals(target, s.Target.Value.Entity), "fixture: the scanner's ship targets the ship it scans");
        return (s, target);
    }

    // Ticks `ticks` steps, holding the observer's track on each of `tracked` at `info` before each.
    protected void Hold(Entity observer, int ticks, float info, params Entity[] tracked)
    {
        for (var i = 0; i < ticks; i++)
        {
            foreach (var t in tracked) observer.EntityInfoGathered[t] = info;
            Tick(ScanStep);
        }
    }

    protected void Hold(Entity observer, int ticks, params Entity[] tracked) => Hold(observer, ticks, .5f, tracked);
}
