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
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class SfxHookCoverageTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-sfx-");

    public void Dispose() => _temp.Dispose();

    private sealed class RecordingSink : ISfxSink
    {
        public readonly List<SfxEvent> Events = new List<SfxEvent>();
        public FlightSfxState LastFlight { get; private set; }

        public void Emit(in SfxEvent sfx) => Events.Add(sfx);
        public void UpdateFlight(in FlightSfxState state) => LastFlight = state;

        public bool Has(SfxCue cue) => Events.Any(e => e.Cue == cue);
        public int Count(SfxCue cue) => Events.Count(e => e.Cue == cue);
        public void Clear() => Events.Clear();
    }

    private static T Thermal<T>(T gear) where T : EquippableItemData
    {
        gear.MinimumTemperature = 0;
        gear.MaximumTemperature = 1000;
        gear.OptimalTemperature = 280;
        gear.PlateauWidth = 400;
        return gear;
    }

    private static PerformanceStat Const(float v) => new PerformanceStat { Min = v, Max = v };

    private static Shape Solid(int w, int h)
    {
        var s = new Shape(w, h);
        foreach (var c in s.AllCoordinates) s[c] = true;
        return s;
    }

    private static EquippableItem Mint(CultCache cache, ItemManager items, EquippableItemData data) =>
        new EquippableItem
        {
            Data = cache.RefOf<ItemData>(data),
            Durability = data.Durability,
            Lot = items.Lots.Add(new Lot
            {
                Design = cache.RefOf<ItemData>(data),
                Origin = new Attributed(),
                Quality = 0.5f,
                Roles = new List<RoleFill>()
            })
        };

    private CultCache OpenCatalog(string name, bool withRun = false)
    {
        var catalogPath = Path.Combine(_temp.Path, $"{name}.cc");
        var cache = withRun
            ? AetheriaStores.Open(catalogPath, runPath: Path.Combine(_temp.Path, $"{name}.run.cc"), catalogWritable: true)
            : AetheriaStores.Open(catalogPath, catalogWritable: true);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        return cache;
    }

    private static Ship CreateShip(CultCache cache, ItemManager items, Zone zone, HullData hull, bool isPlayer = true)
    {
        var ship = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings()) { IsPlayerShip = isPlayer, Direction = float2(0, 1) };
        return ship;
    }

    [Fact]
    public void WeaponFireClassificationCoversEveryWeaponType()
    {
        Assert.Equal(SfxCue.WeaponFireLaserPulse, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.Laser));
        Assert.Equal(SfxCue.WeaponFireRailgun, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.ElectromagneticallyPropelled));
        Assert.Equal(SfxCue.WeaponFireAutocannon, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.ExplosivelyPropelled));
        Assert.Equal(SfxCue.WeaponFireLightningArc, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.Electrostatic));
        Assert.Equal(SfxCue.WeaponFireParticleJet, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.ParticleProjection));
        Assert.Equal(SfxCue.WeaponFireParticleJet, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.Jet));
        Assert.Equal(SfxCue.WeaponFireMissile, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.Missile));
        Assert.Equal(SfxCue.WeaponFireMicroMissile, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.MicroMissile));
        Assert.Equal(SfxCue.WeaponFireSplitMissile, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.SplitMissile));
        Assert.Equal(SfxCue.WeaponLayMine, ZoneSfxObserver.ClassifyWeaponFire(null, WeaponType.Mine));
    }

    [Fact]
    public void WeaponsReloadChargeBeamMineAndBlastsEmitTypedCues()
    {
        using var cache = OpenCatalog("weapons");
        var hull = new HullData
        {
            Name = "Hull",
            HullType = HullType.Ship,
            Shape = Solid(7, 7),
            Durability = 200,
            Mass = 1000,
            Armor = 50,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Ballistic, Position = int2(1, 1), Shape = Solid(1, 1), FiringArc = 360 },
                new HardpointData { Type = HardpointType.Energy, Position = int2(2, 1), Shape = Solid(1, 1), FiringArc = 360 },
                new HardpointData { Type = HardpointType.Energy, Position = int2(3, 1), Shape = Solid(1, 1), FiringArc = 360 },
                new HardpointData { Type = HardpointType.Launcher, Position = int2(4, 1), Shape = Solid(1, 1), FiringArc = 360 },
                new HardpointData { Type = HardpointType.Reactor, Position = int2(1, 3), Shape = Solid(1, 1) },
            }
        };
        var ammo = new SimpleCommodityData { Name = "Shell", Shape = Solid(1, 1), MaxStack = 100, Price = 1 };
        var cargoBay = new CargoBayData { Name = "Bay", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), Durability = 10 };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(5000f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        cache.Upsert(ammo);
        cache.Upsert(cargoBay);
        cache.Upsert(reactor);
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var cannonData = Thermal(new WeaponItemData
        {
            Name = "Cannon",
            Hardpoint = HardpointType.Ballistic,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.ExplosivelyPropelled,
            WeaponFireTypes = WeaponFireType.Direct,
            Behaviors = new List<BehaviorData>
            {
                new InstantWeaponData
                {
                    DamageType = DamageType.Kinetic,
                    Damage = Const(10f),
                    Range = Const(200f),
                    MinRange = Const(0f),
                    Cooldown = Const(0.15f),
                    Count = Const(1f),
                    BurstTime = Const(0.01f),
                    Energy = Const(1f),
                    Heat = Const(0f),
                    Velocity = Const(100f),
                    AmmoType = cache.RefOf<SimpleCommodityData>(ammo),
                    MagazineSize = 2,
                    ReloadTime = 0.2f
                }
            }
        });
        var chargedData = Thermal(new WeaponItemData
        {
            Name = "Rail",
            Hardpoint = HardpointType.Energy,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.ElectromagneticallyPropelled,
            WeaponFireTypes = WeaponFireType.Charged,
            Behaviors = new List<BehaviorData>
            {
                new ChargedWeaponData
                {
                    DamageType = DamageType.Kinetic,
                    Damage = Const(20f),
                    Range = Const(200f),
                    MinRange = Const(0f),
                    Cooldown = Const(0.2f),
                    Count = Const(1f),
                    BurstTime = Const(0.01f),
                    Energy = Const(1f),
                    Heat = Const(0f),
                    Velocity = Const(0f),
                    ChargeTime = Const(0.2f),
                    ChargeEnergy = Const(10f),
                    ChargeHeat = Const(0f),
                    CanFireEarly = false,
                    FailureCharge = 1.5f,
                    FailureDamage = 1f
                }
            }
        });
        var beamData = Thermal(new WeaponItemData
        {
            Name = "Beam",
            Hardpoint = HardpointType.Energy,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.Laser,
            WeaponFireTypes = WeaponFireType.Continuous,
            Behaviors = new List<BehaviorData>
            {
                new ConstantWeaponData
                {
                    DamageType = DamageType.Optical,
                    Damage = Const(10f),
                    Range = Const(200f),
                    MinRange = Const(0f),
                    Energy = Const(1f),
                    Heat = Const(0f),
                    Velocity = Const(0f)
                }
            }
        });
        var mineData = Thermal(new WeaponItemData
        {
            Name = "Miner",
            Hardpoint = HardpointType.Launcher,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.Mine,
            Fuse = WeaponFuse.Proximity,
            BlastRadius = 15f,
            Behaviors = new List<BehaviorData>
            {
                new MineLayerData
                {
                    DamageType = DamageType.Kinetic,
                    Damage = Const(25f),
                    Range = Const(200f),
                    Cooldown = Const(0.2f),
                    Count = Const(1f),
                    BurstTime = Const(0.01f),
                    Energy = Const(1f),
                    Heat = Const(0f),
                    ArmingDelay = 0.05f,
                    FuseDelay = 0.05f,
                    Lifetime = 0.15f
                }
            }
        });
        cache.Upsert(cannonData);
        cache.Upsert(chargedData);
        cache.Upsert(beamData);
        cache.Upsert(mineData);
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s => s.BeamResolveInterval = 0.05f);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Arena" }, null);

        var shooter = CreateShip(cache, items, zone, hull, isPlayer: true);
        var target = CreateShip(cache, items, zone, hull, isPlayer: false);
        target.Position = float3(0, 0, 20);
        shooter.SetIff(target, true);

        Assert.True(shooter.TryEquip(Mint(cache, items, reactor), 0, int2(1, 3)));
        Assert.True(shooter.TryEquip(Mint(cache, items, cannonData), 0, int2(1, 1)));
        Assert.True(shooter.TryEquip(Mint(cache, items, chargedData), 0, int2(2, 1)));
        Assert.True(shooter.TryEquip(Mint(cache, items, beamData), 0, int2(3, 1)));
        Assert.True(shooter.TryEquip(Mint(cache, items, mineData), 0, int2(4, 1)));
        var bay = new EquippedCargoBay(items, Mint(cache, items, cargoBay), int2(5, 5), shooter, "b0");
        bay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ammo), Quantity = 5 }, int2(0, 0));
        shooter.CargoBays.Add(bay);

        zone.Admit(shooter, piloted: false);
        zone.Admit(target, piloted: false);
        shooter.VisibleEntities.Add(target);
        shooter.Aim = float3(0, 0, 1);
        shooter.SetTarget(target);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => shooter, _ => true);

        // Prime capacitors
        for (var i = 0; i < 5; i++) { zone.Update(0.1f); observer.SampleState(); }

        var cannon = shooter.Weapons.OfType<InstantWeapon>().First(w => w.Item.Data == cannonData);
        var rail = shooter.Weapons.OfType<ChargedWeapon>().First();
        var beam = shooter.Weapons.OfType<ConstantWeapon>().First();
        var mineLayer = shooter.Weapons.OfType<InstantWeapon>().First(w => FireControl.IsMineLayer(w));

        // 1. Autocannon fire -> cooldown ready (shot 1 of 2), then empty bay so shot 2 leaves mag at 0,
        //    restock bay and pull trigger -> OnReloadBegin -> OnReloadComplete.
        cannon.Activate();
        zone.Update(0.05f);
        cannon.Deactivate();
        for (var i = 0; i < 6; i++) zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.WeaponFireAutocannon));
        Assert.True(sink.Has(SfxCue.WeaponCooldownReady));

        // Remove reserve ammo so shot 2's countdown cannot auto-reload; mag stays at 0.
        var reserveStack = bay.Cargo.Keys.OfType<SimpleCommodity>().First();
        bay.Remove(reserveStack, reserveStack.Quantity);
        cannon.Activate();
        zone.Update(0.05f);
        cannon.Deactivate();
        for (var i = 0; i < 8; i++) zone.Update(0.05f);
        Assert.Equal(0, cannon.Ammo);

        // Restock reserve ammo and pull trigger -> triggers UseAmmo's OnReloadBegin -> FinishCountdown's OnReloadComplete.
        bay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ammo), Quantity = 5 }, int2(0, 0));
        cannon.Activate();
        zone.Update(0.05f);
        cannon.Deactivate();
        for (var i = 0; i < 10; i++) zone.Update(0.05f);

        Assert.True(sink.Has(SfxCue.WeaponReloadStart));
        Assert.True(sink.Has(SfxCue.WeaponReloadComplete));

        // 2. Charged weapon: charge start -> ready -> stop -> fire (hitscan) and charge failure
        rail.Activate();
        for (var i = 0; i < 5; i++) zone.Update(0.05f); // charge > 1
        rail.Deactivate();
        zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.WeaponChargeStart));
        Assert.True(sink.Has(SfxCue.WeaponChargeReady));
        Assert.True(sink.Has(SfxCue.WeaponChargeStop));
        Assert.True(sink.Has(SfxCue.WeaponFireRailgun));

        // Let cooldown finish then overcharge to FailureCharge
        for (var i = 0; i < 10; i++) zone.Update(0.05f);
        rail.Activate();
        for (var i = 0; i < 10; i++) zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.WeaponChargeFailed));

        // 3. Beam weapon: start -> tick -> stop
        beam.Activate();
        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        beam.Deactivate();
        zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.WeaponBeamStart));
        Assert.True(sink.Has(SfxCue.WeaponBeamTick));
        Assert.True(sink.Has(SfxCue.WeaponBeamStop));

        // 4. Mine lay -> mine detonate
        mineLayer.Activate();
        zone.Update(0.05f);
        mineLayer.Deactivate();
        for (var i = 0; i < 10; i++) zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.WeaponLayMine));
        Assert.True(sink.Has(SfxCue.MineDetonate));

        // 5. General blast detonation (non-mine)
        FireControl.Detonate(zone, float2(50, 50), 10f, 30f, DamageType.Thermal, source: shooter);
        Assert.True(sink.Has(SfxCue.ImpactBlast));

        // 6. Hitscan & Projectile impacts via ShotResolved
        zone.ShotResolved.OnNext(new ShotOutcome { HitPartIndex = 0, Result = ShotResult.Hit, Target = target, ArrivalIn = 0f, DamageType = DamageType.Optical });
        zone.ShotResolved.OnNext(new ShotOutcome { HitPartIndex = 0, Result = ShotResult.Hit, Target = target, ArrivalIn = 0.5f, DamageType = DamageType.Kinetic });
        Assert.True(sink.Has(SfxCue.ImpactHitscan));
        Assert.True(sink.Has(SfxCue.ImpactProjectile));
    }

    [Fact]
    public void ShieldArmorItemWeaponAndShipDamageCuesFireFromRealPaths()
    {
        using var cache = OpenCatalog("defense");
        var hull = new HullData
        {
            Name = "TwoSidedHull",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            CoreTwoSided = true,
            Durability = 50,
            Mass = 1000,
            Armor = 5,
            Parts = new List<HullPartData>
            {
                new HullPartData { Id = "petal_a", Shape = Solid(3, 3), Armor = 5, IsTwoSided = false }
            },
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Shield, Position = int2(2, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Ballistic, Position = int2(3, 1), Shape = Solid(1, 1), FiringArc = 360 }
            }
        };
        var reactor = new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            MinimumTemperature = 0,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 400,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        };
        var shieldData = new GearData
        {
            Name = "Shield",
            Hardpoint = HardpointType.Shield,
            Shape = Solid(1, 1),
            Durability = 50,
            MinimumTemperature = 0,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 400,
            Behaviors = new List<BehaviorData>
            {
                new ShieldData
                {
                    Efficiency = Const(10f),
                    EnergyUsage = Const(1f),
                    Capacity = Const(10f),
                    RefillDuration = Const(0.2f),
                    RestoreDuration = Const(0.2f)
                }
            }
        };
        var gunData = new WeaponItemData
        {
            Name = "Gun",
            Hardpoint = HardpointType.Ballistic,
            Shape = Solid(1, 1),
            Durability = 5,
            WeaponType = WeaponType.ExplosivelyPropelled,
            Behaviors = new List<BehaviorData> { new InstantWeaponData { Damage = Const(5f), Cooldown = Const(0.5f), Count = Const(1f), BurstTime = Const(0.01f) } }
        };
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(shieldData);
        cache.Upsert(gunData);
        cache.FlushAsync().Wait();

        var items = new ItemManager(2u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test" }, null);

        var ship = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(ship.TryEquip(Mint(cache, items, reactor), 0, int2(1, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, shieldData), 0, int2(2, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, gunData), 0, int2(3, 1)));
        zone.Admit(ship, piloted: false);

        var bareShip = CreateShip(cache, items, zone, hull, isPlayer: false);
        zone.Admit(bareShip, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ship, _ => true);

        // Charge shield
        for (var i = 0; i < 6; i++) zone.Update(0.05f);

        // Shield toggle off & on
        ship.Command.ToggleShield();
        zone.Update(0.05f);
        ship.Command.ToggleShield();
        zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.ShieldToggleOff));
        Assert.True(sink.Has(SfxCue.ShieldToggleOn));

        // Shield toggle fail on ship without shield
        using (var bareObs = new ZoneSfxObserver(zone, sink, () => bareShip, _ => true))
        {
            bareShip.Command.ToggleShield();
            zone.Update(0.05f);
        }
        Assert.True(sink.Has(SfxCue.ShieldToggleFail));

        // Shield absorb, break, restore
        ship.Capabilities.PublishAbsorb(new AbsorbEvent(ship.Position, float3(0, 0, 1), 10f, DamageType.Optical, AbsorbLayer.Shield));
        ship.Shield.Break();
        for (var i = 0; i < 10; i++) zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.ShieldAbsorb));
        Assert.True(sink.Has(SfxCue.ShieldBreak));
        Assert.True(sink.Has(SfxCue.ShieldRestore));

        // Outer, Inner, Petal armor hits + depletion
        ship.ArmorAbsorb(0, int2(0, 0), 10f, PartFace.Outer);
        ship.ArmorAbsorb(0, int2(0, 0), 10f, PartFace.Inner);
        ship.ArmorAbsorb(1, int2(0, 0), 10f, PartFace.Outer);
        Assert.True(sink.Has(SfxCue.ArmorHitOuter));
        Assert.True(sink.Has(SfxCue.ArmorHitInner));
        Assert.True(sink.Has(SfxCue.ArmorHitPetal));
        Assert.True(sink.Has(SfxCue.ArmorDepleted));

        // Item damage, item destroyed, weapon destroyed, ship destroyed
        var gun = ship.Equipment.First(e => e.Data == gunData);
        ship.ItemAbsorb(gun, new float[] { 2f });
        ship.ItemAbsorb(gun, new float[] { 20f });
        ship.DamageHull(500f);
        Assert.True(sink.Has(SfxCue.ItemDamaged));
        Assert.True(sink.Has(SfxCue.ItemDestroyed));
        Assert.True(sink.Has(SfxCue.WeaponDestroyed));
        Assert.True(sink.Has(SfxCue.ShipDestroyed));
    }

    [Fact]
    public void FlightDockWormholeCargoMiningContactsAndTractorEmitCues()
    {
        using var cache = OpenCatalog("world");
        var hull = new HullData
        {
            Name = "Skiff",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 50,
            Mass = 1000
        };
        var stationHull = new HullData
        {
            Name = "Station",
            HullType = HullType.Station,
            Shape = Solid(5, 5),
            Durability = 500,
            Mass = 10000
        };
        var dockBayData = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), MaxSize = int2(10, 10), Durability = 50 };
        var cargoBayData = new CargoBayData { Name = "Bay", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), Durability = 50 };
        var oreData = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100, Price = 5 };
        cache.Upsert(hull);
        cache.Upsert(stationHull);
        cache.Upsert(dockBayData);
        cache.Upsert(cargoBayData);
        cache.Upsert(oreData);
        cache.FlushAsync().Wait();

        var items = new ItemManager(3u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "World" }, null);

        var ship = CreateShip(cache, items, zone, hull, isPlayer: true);
        var peer = CreateShip(cache, items, zone, hull, isPlayer: false);
        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        station.DockingBays.Add(new EquippedDockingBay(items, Mint(cache, items, dockBayData), int2(1, 1), station, "d0"));

        var shipBay = new EquippedCargoBay(items, Mint(cache, items, cargoBayData), int2(1, 1), ship, "b0");
        var peerBay = new EquippedCargoBay(items, Mint(cache, items, cargoBayData), int2(1, 1), peer, "b0");
        var ore = new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 2 };
        shipBay.TryStore(ore, int2(0, 0));
        ship.CargoBays.Add(shipBay);
        peer.CargoBays.Add(peerBay);

        zone.Admit(ship, piloted: false);
        zone.Admit(peer, piloted: false);
        zone.Admit(station, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ship, _ => true);

        // Dock & Undock
        var bay = station.TryDock(ship);
        Assert.NotNull(bay);
        Assert.True(station.TryUndock(ship));
        Assert.True(sink.Has(SfxCue.DockSuccess));
        Assert.True(sink.Has(SfxCue.UndockSuccess));

        // Wormhole enter & exit
        ship.EnterWormhole(float2(10, 0));
        for (var i = 0; i < 5; i++) { zone.Update(0.5f); observer.SampleState(); }
        ship.ExitWormhole(float2(10, 0), float2(1, 0));
        for (var i = 0; i < 5; i++) { zone.Update(0.5f); observer.SampleState(); }
        Assert.True(sink.Has(SfxCue.WormholeEnter));
        Assert.True(sink.Has(SfxCue.WormholeExit));

        // Tractor grab lifecycle
        var bodyId = new FloatingBodyId(1);
        ship.Capabilities.PublishGrab(new GrabEvent(bodyId, GrabPhase.Started, float3(1, 0, 0), 0.1f));
        ship.Capabilities.PublishGrab(new GrabEvent(bodyId, GrabPhase.Pull, float3(1, 0, 0), 0.1f));
        ship.Capabilities.PublishGrab(new GrabEvent(bodyId, GrabPhase.Completed, float3(1, 0, 0), 0f));
        ship.Capabilities.PublishGrab(new GrabEvent(bodyId, GrabPhase.Cancelled, float3(1, 0, 0), 0f));
        Assert.True(sink.Has(SfxCue.TractorGrabStart));
        Assert.True(sink.Has(SfxCue.TractorGrabPull));
        Assert.True(sink.Has(SfxCue.TractorGrabComplete));
        Assert.True(sink.Has(SfxCue.TractorGrabCancel));

        // Mining rock hit, ore extracted, pickup collected
        zone.ChunkCapabilities.PublishAbsorb(new AbsorbEvent(float3(5, 0, 5), float3(0, 0, 1), 10f, DamageType.Optical, AbsorbLayer.Hull, source: ship));
        zone.CargoGained.OnNext(new CargoGain { Taker = ship, Design = cache.RefOf<ItemData>(oreData), Stored = 1, Kind = GainKind.Mined });
        zone.CargoGained.OnNext(new CargoGain { Taker = ship, Design = cache.RefOf<ItemData>(oreData), Stored = 1, Kind = GainKind.Collected });
        Assert.True(sink.Has(SfxCue.MiningRockHit));
        Assert.True(sink.Has(SfxCue.OreExtracted));
        Assert.True(sink.Has(SfxCue.PickupCollected));

        // Cargo transfer complete
        ship.Position = float3(0, 0, 0);
        peer.Position = float3(1, 0, 0);
        CargoTransfer.Begin(ship, new GiveOrder(peer, ore, 1));
        CargoTransfer.Step(zone, 5f);
        Assert.True(sink.Has(SfxCue.CargoTransferComplete));

        // Hull collision
        ship.Position = float3(0, 0, 0);
        peer.Position = float3(1, 0, 0);
        ship.Velocity = float2(5, 0);
        peer.Velocity = float2(-5, 0);
        Contacts.Step(zone);
        Assert.True(sink.Has(SfxCue.HullCollision));

        // FlightSfxState continuous sampling
        ship.Command.Movement = float2(0, 1);
        ship.Command.Turn = TurnCommand.OfRate(0.5f);
        zone.Update(0.05f);
        var flight = observer.SampleState();
        Assert.True(flight.ThrustIntensity > 0.9f);
        Assert.True(flight.RcsIntensity > 0.4f);
    }

    [Fact]
    public void SensorsLockOnPaintsThermalPowerConsumablesAndObjectiveEmitCues()
    {
        using var cache = OpenCatalog("systems", withRun: true);
        var hull = new HullData
        {
            Name = "Skiff",
            HullType = HullType.Ship,
            Shape = Solid(6, 6),
            Durability = 100,
            Mass = 1000,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(1, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Tool, Position = int2(2, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(3, 1), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Launcher, Position = int2(4, 1), Shape = Solid(1, 1), FiringArc = 360 },
                new HardpointData { Type = HardpointType.ControlModule, Position = int2(1, 2), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Tool, Position = int2(2, 2), Shape = Solid(1, 1) }
            }
        };
        var reactor = Thermal(new GearData
        {
            Name = "SmallReactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(10f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var cap = Thermal(new GearData
        {
            Name = "Cap",
            Hardpoint = HardpointType.Tool,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new CapacitorData { Capacity = Const(100f), Efficiency = Const(1f) } }
        });
        var drain = Thermal(new GearData
        {
            Name = "Drain",
            Hardpoint = HardpointType.Tool,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new EnergyDrawData { EnergyDraw = Const(500f), PerSecond = true } }
        });
        var sensorData = Thermal(new GearData
        {
            Name = "Radar",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Const(10f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) } },
                    PingBoost = Const(10f),
                    PingEnergy = Const(0f),
                    PingRange = Const(200f),
                    PingCooldown = Const(0.1f),
                    PingDuration = 0.1f
                }
            }
        });
        var lockLauncher = Thermal(new WeaponItemData
        {
            Name = "MissilePod",
            Hardpoint = HardpointType.Launcher,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.Missile,
            Behaviors = new List<BehaviorData>
            {
                new LockWeaponData
                {
                    Damage = Const(10f),
                    Range = Const(200f),
                    MinRange = Const(0f),
                    Cooldown = Const(0.5f),
                    Count = Const(1f),
                    BurstTime = Const(0.01f),
                    LockSpeed = Const(5f),
                    SensorImpact = Const(0f),
                    LockAngle = Const(45f),
                    DirectionImpact = Const(0f),
                    Decay = Const(5f)
                }
            }
        });
        var cockpit = Thermal(new GearData
        {
            Name = "Cockpit",
            Hardpoint = HardpointType.ControlModule,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new CockpitData() }
        });
        var cargoBayData = new CargoBayData { Name = "Bay", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), Durability = 50 };
        var stim = new ConsumableItemData { Name = "Stim", Shape = Solid(1, 1), Duration = 0.1f, Stackable = false };
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(cap);
        cache.Upsert(drain);
        cache.Upsert(sensorData);
        cache.Upsert(lockLauncher);
        cache.Upsert(cockpit);
        cache.Upsert(cargoBayData);
        cache.Upsert(stim);
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s =>
        {
            s.TargetDetectionInfoThreshold = 0.2f;
            s.TargetInfoDecay = 0.1f;
            s.SevereHeatstrokeRiskThreshold = 0.2f;
            s.HypothermiaTemperature = 150f;
            s.HypothermiaExponent = 1f;
            s.HypothermiaMultiplier = 0.05f;
            s.HeatstrokeTemperature = 400f;
            s.HeatstrokeExponent = 1f;
            s.HeatstrokeMultiplier = 0.05f;
        });
        var items = new ItemManager(4u, cache, new ProvenanceLedger(), settings, _ => { });
        var savedZone = new SavedZone { Name = "Exit", AdjacentZones = new int[0], Factions = new int[0], Owner = -1 };
        cache.Upsert(savedZone);
        cache.FlushAsync().Wait();
        var savedGame = new SavedGame
        {
            InfluenceScale = 1f,
            Factions = new CultRecordRef<Faction>[0],
            Relationships = new FactionRelationship[0],
            Zones = new[] { cache.RefOf<SavedZone>(savedZone) },
            DiscoveredZones = new[] { 0 },
            VisitedZones = new[] { 0 },
            HomeZones = new Dictionary<int, int>(),
            BossZones = new Dictionary<int, int>(),
            Entrance = 0,
            Exit = 0
        };
        var galaxy = new Galaxy(cache, savedGame, _ => { });
        var galaxyZone = galaxy.Exit;
        var zone = new Zone(items, new PlanetSettings(), new ZonePack { BossSpawned = true }, galaxyZone, galaxy);

        var ship = CreateShip(cache, items, zone, hull, isPlayer: true);
        var enemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        enemy.IsBoss = true;
        enemy.Position = float3(0, 0, 5000);

        Assert.True(ship.TryEquip(Mint(cache, items, reactor), 0, int2(1, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, cap), 0, int2(2, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, sensorData), 0, int2(3, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, lockLauncher), 0, int2(4, 1)));
        Assert.True(ship.TryEquip(Mint(cache, items, cockpit), 0, int2(1, 2)));
        Assert.True(ship.TryEquip(Mint(cache, items, drain), 0, int2(2, 2)));

        var bay = new EquippedCargoBay(items, Mint(cache, items, cargoBayData), int2(0, 3), ship, "b0");
        bay.TryStore(new ConsumableItem
        {
            Data = cache.RefOf<ItemData>(stim),
            Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(stim), Origin = new Attributed(), Quality = 0.5f, Roles = new List<RoleFill>() })
        }, int2(0, 0));
        ship.CargoBays.Add(bay);

        zone.Admit(ship, piloted: false);
        zone.Admit(enemy, piloted: false);
        ship.SetIff(enemy, true);
        ship.Aim = float3(0, 0, 1);

        // Start cockpit at comfortable temperature (300K) so the pilot stays alive until the thermal warning checks.
        var initTemp = ship.Parts[0].Temperature;
        for (var x = 0; x < initTemp.GetLength(0); x++)
            for (var y = 0; y < initTemp.GetLength(1); y++)
                initTemp[x, y] = 300f;

        // Pre-charge capacitor above threshold before attaching observer so drain crosses CapacitorLow cleanly.
        var drainItem = ship.Equipment.First(e => e.Data == drain);
        drainItem.Enabled.Value = false;
        zone.Update(0.05f);
        ship.GetBehavior<Capacitor>().AddCharge(80f);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ship, _ => true);

        // Power brownout & Capacitor low (drain > reactor)
        drainItem.Enabled.Value = true;
        for (var i = 0; i < 6; i++) { zone.Update(0.1f); observer.SampleState(); }
        Assert.True(sink.Has(SfxCue.PowerBrownout));
        Assert.True(sink.Has(SfxCue.CapacitorLow));

        // Turn off drain -> power restored
        ship.Equipment.First(e => e.Data == drain).Enabled.Value = false;
        zone.Update(0.1f);
        observer.SampleState();
        Assert.True(sink.Has(SfxCue.PowerRestored));

        // Heatsinks & OverrideShutdown toggles
        ship.Command.ToggleHeatsinks();
        ship.Command.ToggleOverrideShutdown();
        zone.Update(0.05f);
        observer.SampleState();
        ship.Command.ToggleHeatsinks();
        ship.Command.ToggleOverrideShutdown();
        zone.Update(0.05f);
        observer.SampleState();
        Assert.True(sink.Has(SfxCue.HeatsinksToggleOff));
        Assert.True(sink.Has(SfxCue.HeatsinksToggleOn));
        Assert.True(sink.Has(SfxCue.OverrideShutdownOn));
        Assert.True(sink.Has(SfxCue.OverrideShutdownOff));

        // Radar ping start & return + ContactDetected / ContactLost
        // Ensure enemy starts undetected and far enough that the ping wavefront (not prior passive sensing) reveals it.
        ship.EntityInfoGathered[enemy] = 0f;
        enemy.Position = float3(0, 0, 150);
        ship.Command.Ping();
        for (var i = 0; i < 6; i++)
        {
            enemy.SetSignature(enemy, Spectrum.Band(SpectralBand.Reflected, 2f), null);
            zone.Update(0.05f);
            observer.SampleState();
        }
        Assert.True(sink.Has(SfxCue.RadarPingStart));
        Assert.True(sink.Has(SfxCue.RadarPingReturn));
        Assert.True(sink.Has(SfxCue.ContactDetected));

        // LockOnBegin -> LockOnAcquired -> LockOnLost
        enemy.Position = float3(0, 0, 30);
        ship.EntityInfoGathered[enemy] = 1f;
        ship.SetTarget(enemy);
        for (var i = 0; i < 8; i++) zone.Update(0.05f);
        ship.Aim = float3(0, 0, -1); // aim away so lock decays / drops
        for (var i = 0; i < 8; i++) zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.LockOnBegin));
        Assert.True(sink.Has(SfxCue.LockOnAcquired));
        Assert.True(sink.Has(SfxCue.LockOnLost));

        // Incoming paints (Search, Track, Scan)
        ship.ReceivePaint(enemy, ship.Equipment.First(), PaintMode.Search, 0f);
        ship.ReceivePaint(enemy, ship.Equipment.First(), PaintMode.Track, 0.5f);
        ship.ReceivePaint(enemy, ship.Equipment.First(), PaintMode.Scan, 0.5f);
        ship.PublishInbox();
        observer.SampleState();
        Assert.True(sink.Has(SfxCue.IncomingSearchPaint));
        Assert.True(sink.Has(SfxCue.IncomingLockWarning));
        Assert.True(sink.Has(SfxCue.IncomingScanAlert));

        // Consumable activated -> failed (empty cargo / non-stackable) -> expired
        Assert.True(ship.TryActivateConsumable(stim));
        Assert.False(ship.TryActivateConsumable(stim));
        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.ConsumableActivated));
        Assert.True(sink.Has(SfxCue.ConsumableFailed));
        Assert.True(sink.Has(SfxCue.ConsumableExpired));

        // Thermal shutdown & recovery on equipped item
        var trackedItem = ship.Equipment.First(e => e.Data == reactor);
        trackedItem.ThermalOnline.Value = false;
        trackedItem.ThermalOnline.Value = true;
        Assert.True(sink.Has(SfxCue.ItemOverheatShutdown));
        Assert.True(sink.Has(SfxCue.ThermalRecovery));

        // HypothermiaRisk bug pin: fires on cold cockpit temperature (Hypothermia, NOT Heatstroke!)
        var coreTemp = ship.Parts[0].Temperature;
        for (var x = 0; x < coreTemp.GetLength(0); x++)
            for (var y = 0; y < coreTemp.GetLength(1); y++)
                coreTemp[x, y] = 100f; // well below HypothermiaTemperature (250K)
        Assert.Equal(0f, ship.Heatstroke);
        for (var i = 0; i < 2; i++) zone.Update(0.05f);
        Assert.True(ship.Hypothermia > settings.SevereHeatstrokeRiskThreshold);
        Assert.True(sink.Has(SfxCue.HypothermiaWarning));

        // HeatstrokeRisk
        for (var x = 0; x < coreTemp.GetLength(0); x++)
            for (var y = 0; y < coreTemp.GetLength(1); y++)
                coreTemp[x, y] = 500f; // well above HeatstrokeTemperature (400K)
        for (var i = 0; i < 2; i++) zone.Update(0.05f);
        Assert.True(sink.Has(SfxCue.OverheatWarning));

        // ContactLost & ObjectiveComplete when boss dies
        enemy.DamageHull(500f);
        zone.Remove(enemy);
        observer.SampleState();
        Assert.True(sink.Has(SfxCue.ContactLost));
        Assert.True(sink.Has(SfxCue.ObjectiveComplete));
    }

    [Fact]
    public void RefusedDiscreteAndChargedWeaponsEmitZeroSfxEvents()
    {
        using var cache = OpenCatalog("refused");
        var hull = new HullData
        {
            Name = "Hull",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Ballistic, Position = int2(1, 0), Shape = Solid(1, 1), FiringArc = 360 },
                new HardpointData { Type = HardpointType.Energy, Position = int2(2, 0), Shape = Solid(1, 1), FiringArc = 360 }
            }
        };
        var reactor = new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(1000f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        };
        // Fused weapons with BlastRadius > Range so FireControl.Refuses returns true (arming distance unreachable).
        var refusedDiscrete = new WeaponItemData
        {
            Name = "RefusedGun",
            Hardpoint = HardpointType.Ballistic,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.ExplosivelyPropelled,
            Fuse = WeaponFuse.Proximity,
            BlastRadius = 100f,
            Behaviors = new List<BehaviorData>
            {
                new InstantWeaponData { Damage = Const(10f), Range = Const(5f), Cooldown = Const(0.2f), Count = Const(1f), BurstTime = Const(0.01f), Energy = Const(1f) }
            }
        };
        var refusedCharged = new WeaponItemData
        {
            Name = "RefusedRail",
            Hardpoint = HardpointType.Energy,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.ElectromagneticallyPropelled,
            Fuse = WeaponFuse.Proximity,
            BlastRadius = 100f,
            Behaviors = new List<BehaviorData>
            {
                new ChargedWeaponData { Damage = Const(10f), Range = Const(5f), Cooldown = Const(0.2f), Count = Const(1f), BurstTime = Const(0.01f), Energy = Const(1f), ChargeTime = Const(0.2f), ChargeEnergy = Const(10f) }
            }
        };
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(refusedDiscrete);
        cache.Upsert(refusedCharged);
        cache.FlushAsync().Wait();

        var items = new ItemManager(5u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Refused" }, null);

        var ship = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(ship.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(ship.TryEquip(Mint(cache, items, refusedDiscrete), 0, int2(1, 0)));
        Assert.True(ship.TryEquip(Mint(cache, items, refusedCharged), 0, int2(2, 0)));
        zone.Admit(ship, piloted: false);
        ship.Aim = float3(0, 0, 1);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ship, _ => true);

        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        sink.Clear();

        foreach (var w in ship.Weapons)
        {
            Assert.True(FireControl.Refuses(w, ship));
            w.Activate();
        }
        for (var i = 0; i < 6; i++) zone.Update(0.05f);
        foreach (var w in ship.Weapons) w.Deactivate();
        zone.Update(0.05f);

        Assert.Empty(sink.Events);
    }

    [Fact]
    public void UnperceivedEnemyActionsAreFilteredOut()
    {
        using var cache = OpenCatalog("perception");
        var hull = new HullData
        {
            Name = "Hull",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 50,
            Mass = 1000,
            Armor = 10,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Ballistic, Position = int2(1, 0), Shape = Solid(1, 1), FiringArc = 360 }
            }
        };
        var reactor = new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        };
        var gun = new WeaponItemData
        {
            Name = "Gun",
            Hardpoint = HardpointType.Ballistic,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.ExplosivelyPropelled,
            Behaviors = new List<BehaviorData> { new InstantWeaponData { Damage = Const(5f), Range = Const(200f), Cooldown = Const(0.1f), Count = Const(1f), BurstTime = Const(0.01f), Energy = Const(1f) } }
        };
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(gun);
        cache.FlushAsync().Wait();

        var items = new ItemManager(6u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Stealth" }, null);

        var listener = CreateShip(cache, items, zone, hull, isPlayer: true);
        var unseenEnemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        unseenEnemy.Position = float3(500, 0, 500);
        Assert.True(unseenEnemy.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(unseenEnemy.TryEquip(Mint(cache, items, gun), 0, int2(1, 0)));

        zone.Admit(listener, piloted: false);
        zone.Admit(unseenEnemy, piloted: false);

        var sink = new RecordingSink();
        // Default perception predicate: only listener + listener.VisibleEntities can be heard.
        using var observer = new ZoneSfxObserver(zone, sink, () => listener);

        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        sink.Clear();

        // Unseen enemy fires, takes armor damage, and dies -> listener must hear ZERO world cues.
        unseenEnemy.Aim = float3(0, 0, 1);
        unseenEnemy.Weapons.First().Activate();
        zone.Update(0.05f);
        unseenEnemy.ArmorAbsorb(0, int2(0, 0), 15f, PartFace.Outer);
        unseenEnemy.DamageHull(500f);

        Assert.Empty(sink.Events);
    }

    [Fact]
    public void UnperceivedBlastsMinesAndRockHitsDoNotLeak()
    {
        using var cache = OpenCatalog("perception-blasts");
        var hull = new HullData
        {
            Name = "Hull",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 50,
            Mass = 1000,
            Armor = 10,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Launcher, Position = int2(1, 0), Shape = Solid(1, 1), FiringArc = 360 }
            }
        };
        var reactor = new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        };
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.FlushAsync().Wait();

        var items = new ItemManager(7u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "StealthBlasts" }, null);

        var listener = CreateShip(cache, items, zone, hull, isPlayer: true);
        var stealthEnemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        var distantEnemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        stealthEnemy.Position = float3(150, 0, 0);
        distantEnemy.Position = float3(1000, 0, 1000);
        zone.Admit(listener, piloted: false);
        zone.Admit(stealthEnemy, piloted: false);
        zone.Admit(distantEnemy, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => listener);

        // Stealth unperceived enemy at 150m AND distant unperceived enemy at 1000m must all be silent.
        zone.ChunkCapabilities.PublishAbsorb(new AbsorbEvent(float3(150, 0, 0), float3(0, 0, 1), 10f, DamageType.Kinetic, AbsorbLayer.Hull, source: stealthEnemy));
        FireControl.Detonate(zone, float2(150, 0), 15f, 30f, DamageType.Kinetic, source: stealthEnemy);
        FireControl.Detonate(zone, float2(150, 0), 15f, 30f, DamageType.Kinetic, isMine: true, source: stealthEnemy);

        zone.ChunkCapabilities.PublishAbsorb(new AbsorbEvent(float3(1000, 0, 1000), float3(0, 0, 1), 10f, DamageType.Kinetic, AbsorbLayer.Hull, source: distantEnemy));
        FireControl.Detonate(zone, float2(1000, 1000), 15f, 30f, DamageType.Kinetic, source: distantEnemy);
        FireControl.Detonate(zone, float2(1000, 1000), 15f, 30f, DamageType.Kinetic, isMine: true, source: distantEnemy);

        Assert.Equal(0, sink.Count(SfxCue.MiningRockHit));
        Assert.Equal(0, sink.Count(SfxCue.ImpactBlast));
        Assert.Equal(0, sink.Count(SfxCue.MineDetonate));

        // Perceived source or blast affecting listener must be audible.
        zone.ChunkCapabilities.PublishAbsorb(new AbsorbEvent(float3(20, 0, 20), float3(0, 0, 1), 10f, DamageType.Kinetic, AbsorbLayer.Hull, source: listener));
        FireControl.Detonate(zone, float2(20, 20), 15f, 30f, DamageType.Kinetic, source: listener);
        FireControl.Detonate(zone, float2(0, 0), 15f, 5f, DamageType.Kinetic, isMine: true);

        Assert.Equal(1, sink.Count(SfxCue.MiningRockHit));
        Assert.Equal(1, sink.Count(SfxCue.ImpactBlast));
        Assert.Equal(1, sink.Count(SfxCue.MineDetonate));
    }

    [Fact]
    public void PlayerLaidMineTriggeredAt600mByUnperceivedEnemyIsSilent()
    {
        using var cache = OpenCatalog("remote-mine");
        var hull = new HullData
        {
            Name = "Hull",
            HullType = HullType.Ship,
            Shape = Solid(3, 3),
            Durability = 100,
            Mass = 500,
            Armor = 10
        };
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var items = new ItemManager(13u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "RemoteMine" }, null);

        var player = CreateShip(cache, items, zone, hull, isPlayer: true);
        var unseenEnemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        player.Position = float3(0, 0, 0);
        unseenEnemy.Position = float3(600, 0, 0);
        player.SetIff(unseenEnemy, true);
        unseenEnemy.SetIff(player, true);

        zone.Admit(player, piloted: false);
        zone.Admit(unseenEnemy, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => player);

        var mine = new Mine
        {
            Layer = player,
            Body = new KinematicBody { Position = float2(600, 0), Velocity = float2.zero },
            BlastRadius = 20f,
            Damage = 25f,
            DamageType = DamageType.Kinetic,
            LaidAt = zone.ExactTime,
            ArmingDelay = 0f,
            FuseDelay = 0.05f,
            Lifetime = 10f
        };
        zone.Mines.Add(mine);

        for (var i = 0; i < 4; i++) zone.Update(0.05f);

        Assert.Empty(zone.Mines);
        Assert.Equal(0, sink.Count(SfxCue.MineDetonate));
    }

    [Fact]
    public void VisibleChunkMinedAt250mByPlayerBeamEmitsMiningRockHit()
    {
        using var cache = OpenCatalog("mining-250m", withRun: true);
        var kind = new FieldKindData { Name = "Silicate", CrossSection = 10f, GenerationWeight = 1f };
        cache.Upsert(kind);
        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sun = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltData = new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit),
            Kind = cache.RefOf(kind),
            Asteroids = new[] { new Asteroid { Distance = 250f, Phase = 0f, Size = 0.8f } }
        };
        var beltKey = cache.Upsert(beltData).Key;

        var hull = new HullData
        {
            Name = "Miner",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(1, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Energy, Position = int2(2, 0), Shape = Solid(1, 1), FiringArc = 360 }
            }
        };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var sensor = Thermal(new GearData
        {
            Name = "Sensor",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Const(5f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) } },
                    PingBoost = Const(1f),
                    PingCooldown = Const(1f),
                    PingEnergy = Const(0f),
                    PingRange = Const(500f),
                    PingDuration = 0.1f
                },
                new TargetingSystemData
                {
                    Accuracy = Const(1f),
                    Resolution = Const(1000f),
                    Precision = Const(100f),
                    Tracking = Const(1000000f)
                }
            }
        });
        var beamData = Thermal(new WeaponItemData
        {
            Name = "MiningBeam",
            Hardpoint = HardpointType.Energy,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.Laser,
            WeaponFireTypes = WeaponFireType.Continuous,
            Behaviors = new List<BehaviorData>
            {
                new ConstantWeaponData
                {
                    DamageType = DamageType.Optical,
                    Damage = Const(10f),
                    Range = Const(400f),
                    MinRange = Const(0f),
                    EffectiveRange = Const(400f),
                    Energy = Const(1f),
                    Heat = Const(0f),
                    Velocity = Const(0f)
                }
            }
        });
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(sensor);
        cache.Upsert(beamData);
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s => s.BeamResolveInterval = 0.05f);
        var items = new ItemManager(17u, cache, new ProvenanceLedger(), settings, _ => { });
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit) },
            Planets = { new CultRecordRef<BodyData>(sun), new CultRecordRef<BodyData>(beltKey) },
            Radius = 5000f,
            Mass = 10000f
        };
        var planetSettings = MiningFixture.PlanetSettings(2000f);
        var zone = new Zone(items, planetSettings, pack, new GalaxyZone { Name = "Mining250m" }, null);

        var chunk = new ChunkId(beltKey, 0);
        var rockPos = zone.ChunkPose(chunk.Field, chunk.Index).xy;

        var player = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(player.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(player.TryEquip(Mint(cache, items, sensor), 0, int2(1, 0)));
        Assert.True(player.TryEquip(Mint(cache, items, beamData), 0, int2(2, 0)));
        player.Position = float3(rockPos.x - 250f, 0f, rockPos.y);
        player.Aim = float3(rockPos.x, 0f, rockPos.y);
        zone.Admit(player, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => player);

        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        Assert.True(player.ChunkVisible(chunk));
        Assert.True(player.SetTarget(new TargetRef(chunk)));

        var beam = player.Weapons.OfType<ConstantWeapon>().First();
        beam.Activate();
        for (var i = 0; i < 6; i++) zone.Update(0.05f);
        beam.Deactivate();

        Assert.True(sink.Count(SfxCue.WeaponBeamTick) > 0);
        Assert.True(sink.Count(SfxCue.MiningRockHit) > 0);
    }

    [Fact]
    public void UnseenEnemyUntargetedBlastSplashingVisibleAllyAt300mEmitsImpactBlast()
    {
        using var cache = OpenCatalog("ally-splash");
        var hull = new HullData
        {
            Name = "Hull",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 200,
            Mass = 1000,
            Armor = 100
        };
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var items = new ItemManager(14u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "AllySplash" }, null);

        var player = CreateShip(cache, items, zone, hull, isPlayer: true);
        var visibleAlly = CreateShip(cache, items, zone, hull, isPlayer: false);
        var unseenEnemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        player.Position = float3(0, 0, 0);
        visibleAlly.Position = float3(300, 0, 0);
        unseenEnemy.Position = float3(500, 0, 0);

        zone.Admit(player, piloted: false);
        zone.Admit(visibleAlly, piloted: false);
        zone.Admit(unseenEnemy, piloted: false);
        player.VisibleEntities.Add(visibleAlly);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => player);

        // Untargeted blast (shot == null, target == null) from unseen enemy splashing visible ally at 300m.
        FireControl.Detonate(zone, float2(300, 0), 20f, 30f, DamageType.Kinetic, source: unseenEnemy);

        Assert.True(sink.Count(SfxCue.ArmorHitOuter) > 0);
        Assert.Equal(1, sink.Count(SfxCue.ImpactBlast));

        // Even if a lethal blast kills the visible ally during DetonateAt, both ShipDestroyed and ImpactBlast emit.
        sink.Clear();
        FireControl.Detonate(zone, float2(300, 0), 20f, 500000f, DamageType.Kinetic, source: unseenEnemy);
        Assert.Equal(1, sink.Count(SfxCue.ShipDestroyed));
        Assert.Equal(1, sink.Count(SfxCue.ImpactBlast));
    }

    [Fact]
    public void PreExistingVisibleEnemyKilledEmitsShipDestroyedInPopulateLevelOrder()
    {
        using var cache = OpenCatalog("preexisting-kill");
        var hull = new HullData { Name = "Ship", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 500, Armor = 10 };
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var items = new ItemManager(15u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "PopulateOrder" }, null);

        var player = CreateShip(cache, items, zone, hull, isPlayer: true);
        var enemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        enemy.Position = float3(0, 0, 100);

        // Match ActionGameManager.PopulateLevel: Zone.Admit runs BEFORE ZoneSfxObserver is constructed.
        zone.Admit(player, piloted: false);
        zone.Admit(enemy, piloted: false);
        player.VisibleEntities.Add(enemy);
        player.EntityInfoGathered[enemy] = 1f;

        var sink = new RecordingSink();
        // Match ActionGameManager's DrawsAt gate (ContactOf(entity).Tracked).
        using var observer = new ZoneSfxObserver(zone, sink, () => player, e => ReferenceEquals(e, player) || player.ContactOf(e).Tracked);

        enemy.DamageHull(500f);

        Assert.Equal(1, sink.Count(SfxCue.ShipDestroyed));
    }

    [Fact]
    public void NonDockZoneRemoveAndPostDockDeathCleanUpDockSubscriptions()
    {
        using var cache = OpenCatalog("dock-sub-cleanup");
        var shipHull = new HullData { Name = "Ship", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 500, Armor = 10 };
        var stationHull = new HullData { Name = "Station", HullType = HullType.Station, Shape = Solid(5, 5), Durability = 500, Mass = 10000, Armor = 50 };
        var dockBayData = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), MaxSize = int2(10, 10), Durability = 100 };
        cache.Upsert(shipHull);
        cache.Upsert(stationHull);
        cache.Upsert(dockBayData);
        cache.FlushAsync().Wait();

        var items = new ItemManager(16u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "DockCleanup" }, null);

        var listener = CreateShip(cache, items, zone, shipHull, isPlayer: true);
        var wormholeNpc = CreateShip(cache, items, zone, shipHull, isPlayer: false);
        var postDockNpc = CreateShip(cache, items, zone, shipHull, isPlayer: false);
        var visibleStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        visibleStation.DockingBays.Add(new EquippedDockingBay(items, Mint(cache, items, dockBayData), int2(1, 1), visibleStation, "d0"));

        zone.Admit(listener, piloted: false);
        zone.Admit(wormholeNpc, piloted: false);
        zone.Admit(postDockNpc, piloted: false);
        zone.Admit(visibleStation, piloted: false);
        listener.VisibleEntities.Add(wormholeNpc);
        listener.VisibleEntities.Add(postDockNpc);
        listener.VisibleEntities.Add(visibleStation);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => listener);

        // 1. Non-dock Zone.Remove (e.g. wormhole exit) cleans up _dockSubs immediately.
        Assert.True(zone.Remove(wormholeNpc));
        sink.Clear();
        wormholeNpc.Docked.OnNext(visibleStation);
        Assert.Equal(0, sink.Count(SfxCue.DockSuccess));

        // 2. Normal dock emits DockSuccess once, then cleans up _dockSubs so post-dock Death/events do not leak.
        sink.Clear();
        Assert.NotNull(visibleStation.TryDock(postDockNpc));
        Assert.Equal(1, sink.Count(SfxCue.DockSuccess));

        postDockNpc.DamageHull(500f);
        sink.Clear();
        postDockNpc.Docked.OnNext(visibleStation);
        Assert.Equal(0, sink.Count(SfxCue.DockSuccess));
    }

    [Fact]
    public void VisibleNpcDockEmitsDockSuccessAndDeathCleansUpDockSubscription()
    {
        using var cache = OpenCatalog("npc-dock");
        var shipHull = new HullData { Name = "Ship", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 500, Armor = 10 };
        var stationHull = new HullData
        {
            Name = "Station",
            HullType = HullType.Station,
            Shape = Solid(5, 5),
            Durability = 500,
            Mass = 10000,
            Armor = 50
        };
        var dockBayData = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), MaxSize = int2(10, 10), Durability = 100 };
        cache.Upsert(shipHull);
        cache.Upsert(stationHull);
        cache.Upsert(dockBayData);
        cache.FlushAsync().Wait();

        var items = new ItemManager(8u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "DockArena" }, null);

        var listener = CreateShip(cache, items, zone, shipHull, isPlayer: true);
        var visibleNpc = CreateShip(cache, items, zone, shipHull, isPlayer: false);
        var unseenNpc = CreateShip(cache, items, zone, shipHull, isPlayer: false);
        var dyingNpc = CreateShip(cache, items, zone, shipHull, isPlayer: false);
        var visibleStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        var unseenStation = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        visibleStation.DockingBays.Add(new EquippedDockingBay(items, Mint(cache, items, dockBayData), int2(1, 1), visibleStation, "d0"));
        unseenStation.DockingBays.Add(new EquippedDockingBay(items, Mint(cache, items, dockBayData), int2(1, 1), unseenStation, "d0"));

        zone.Admit(listener, piloted: false);
        zone.Admit(visibleNpc, piloted: false);
        zone.Admit(unseenNpc, piloted: false);
        zone.Admit(dyingNpc, piloted: false);
        zone.Admit(visibleStation, piloted: false);
        zone.Admit(unseenStation, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => listener);

        listener.VisibleEntities.Add(visibleNpc);
        listener.VisibleEntities.Add(visibleStation);
        sink.Clear();

        // Visible NPC docks at visible station -> must emit DockSuccess despite Zone.Remove clearing VisibleEntities.
        Assert.NotNull(visibleStation.TryDock(visibleNpc));
        Assert.Equal(1, sink.Count(SfxCue.DockSuccess));

        // Unseen NPC docks at unseen station -> must remain silent.
        sink.Clear();
        Assert.NotNull(unseenStation.TryDock(unseenNpc));
        Assert.Equal(0, sink.Count(SfxCue.DockSuccess));

        // Destroyed NPC cleans up its Docked subscription.
        dyingNpc.DamageHull(500f);
        sink.Clear();
        dyingNpc.Docked.OnNext(visibleStation);
        Assert.Equal(0, sink.Count(SfxCue.DockSuccess));
    }

    [Fact]
    public void PartArmorDepletedFiresOnlyOncePerCellDepletion()
    {
        using var cache = OpenCatalog("armor-edge");
        var hull = new HullData { Name = "Hull", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 500, Armor = 5 };
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var items = new ItemManager(9u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ArmorEdge" }, null);
        var ship = CreateShip(cache, items, zone, hull, isPlayer: true);
        zone.Admit(ship, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ship, _ => true);

        ship.ArmorAbsorb(0, int2(0, 0), 10f, PartFace.Outer);
        ship.ArmorAbsorb(0, int2(0, 0), 10f, PartFace.Outer);
        ship.ArmorAbsorb(0, int2(0, 0), 10f, PartFace.Outer);

        Assert.Equal(3, sink.Count(SfxCue.ArmorHitOuter));
        Assert.Equal(1, sink.Count(SfxCue.ArmorDepleted));
    }

    [Fact]
    public void LockWeaponResetsStateAcrossDockAndUndock()
    {
        using var cache = OpenCatalog("lock-dock");
        var hull = new HullData
        {
            Name = "Ship",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Launcher, Position = int2(1, 0), Shape = Solid(1, 1), FiringArc = 360 }
            }
        };
        var stationHull = new HullData
        {
            Name = "Station",
            HullType = HullType.Station,
            Shape = Solid(5, 5),
            Durability = 500,
            Mass = 10000,
            Armor = 50
        };
        var dockBayData = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(3, 3), MaxSize = int2(10, 10), Durability = 100 };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var lockLauncher = Thermal(new WeaponItemData
        {
            Name = "LockLauncher",
            Hardpoint = HardpointType.Launcher,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.Missile,
            Behaviors = new List<BehaviorData>
            {
                new LockWeaponData
                {
                    Damage = Const(10f),
                    Range = Const(200f),
                    MinRange = Const(0f),
                    Cooldown = Const(0.5f),
                    Count = Const(1f),
                    BurstTime = Const(0.01f),
                    Energy = Const(1f),
                    LockSpeed = Const(20f),
                    SensorImpact = Const(0f),
                    LockAngle = Const(60f),
                    DirectionImpact = Const(0f),
                    Decay = Const(10f)
                }
            }
        });
        cache.Upsert(hull);
        cache.Upsert(stationHull);
        cache.Upsert(dockBayData);
        cache.Upsert(reactor);
        cache.Upsert(lockLauncher);
        cache.FlushAsync().Wait();

        var items = new ItemManager(10u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "LockDock" }, null);

        var ship = CreateShip(cache, items, zone, hull, isPlayer: true);
        var enemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(ship.TryEquip(Mint(cache, items, lockLauncher), 0, int2(1, 0)));
        station.DockingBays.Add(new EquippedDockingBay(items, Mint(cache, items, dockBayData), int2(1, 1), station, "d0"));
        enemy.Position = float3(0, 0, 20);
        ship.SetIff(enemy, true);

        zone.Admit(ship, piloted: false);
        zone.Admit(enemy, piloted: false);
        zone.Admit(station, piloted: false);
        ship.VisibleEntities.Add(enemy);
        ship.EntityInfoGathered[enemy] = 1f;
        ship.Aim = float3(0, 0, 1);
        ship.SetTarget(enemy);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ship);

        var lw = ship.Weapons.OfType<LockWeapon>().First();
        for (var i = 0; i < 6; i++) zone.Update(0.05f);
        Assert.True(lw.IsLocked);

        // Dock while locked, remove enemy while docked, then undock -> no stale lock and no spurious LockOnLost.
        Assert.NotNull(station.TryDock(ship));
        Assert.False(lw.IsLocked);
        Assert.Equal(0f, lw.Lock);

        zone.Remove(enemy);
        Assert.True(station.TryUndock(ship, piloted: false));
        sink.Clear();
        zone.Update(0.05f);

        Assert.False(lw.IsLocked);
        Assert.Equal(0f, lw.Lock);
        Assert.Equal(0, sink.Count(SfxCue.LockOnLost));
    }

    [Fact]
    public void EmptyRadarPingDoesNotFalseFireRadarPingReturnWithKnownStation()
    {
        using var cache = OpenCatalog("radar-empty-ping");
        var shipHull = new HullData
        {
            Name = "Ship",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(1, 0), Shape = Solid(1, 1) }
            }
        };
        var stationHull = new HullData { Name = "Station", HullType = HullType.Station, Shape = Solid(5, 5), Durability = 500, Mass = 10000, Armor = 50 };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var sensorData = Thermal(new GearData
        {
            Name = "Sensor",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Const(1f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) } },
                    PingBoost = Const(1f),
                    PingCooldown = Const(0.2f),
                    PingEnergy = Const(0f),
                    PingRange = Const(100f),
                    PingDuration = 0.15f
                }
            }
        });
        cache.Upsert(shipHull);
        cache.Upsert(stationHull);
        cache.Upsert(reactor);
        cache.Upsert(sensorData);
        cache.FlushAsync().Wait();

        var items = new ItemManager(11u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "RadarEmpty" }, null);

        var ship = CreateShip(cache, items, zone, shipHull, isPlayer: true);
        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings());
        station.Position = float3(0, 0, -50);
        Assert.True(ship.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(ship.TryEquip(Mint(cache, items, sensorData), 0, int2(1, 0)));

        zone.Admit(ship, piloted: false);
        zone.Admit(station, piloted: false);
        ship.VisibleEntities.Add(station);
        ship.Aim = float3(0, 0, 1);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ship);
        for (var i = 0; i < 3; i++) { zone.Update(0.05f); observer.SampleState(); }
        sink.Clear();

        ship.Command.Ping();
        for (var i = 0; i < 8; i++) { zone.Update(0.05f); observer.SampleState(); }

        Assert.Equal(1, sink.Count(SfxCue.RadarPingStart));
        Assert.Equal(0, sink.Count(SfxCue.RadarPingReturn));
    }

    [Fact]
    public void DelegatingSfxSinkRetargetsLiveZoneSfxObserver()
    {
        using var cache = OpenCatalog("delegating-sink");
        var hull = new HullData { Name = "Ship", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 500, Armor = 10 };
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var items = new ItemManager(12u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "SwapSink" }, null);
        var ship = CreateShip(cache, items, zone, hull, isPlayer: true);
        zone.Admit(ship, piloted: false);

        var sinkA = new RecordingSink();
        var sinkB = new RecordingSink();
        ISfxSink current = sinkA;
        var liveSink = new DelegatingSfxSink(() => current);

        using var observer = new ZoneSfxObserver(zone, liveSink, () => ship, _ => true);

        ship.ArmorAbsorb(0, int2(0, 0), 2f, PartFace.Outer);
        Assert.Equal(1, sinkA.Count(SfxCue.ArmorHitOuter));
        Assert.Equal(0, sinkB.Count(SfxCue.ArmorHitOuter));

        current = sinkB;
        ship.ArmorAbsorb(0, int2(0, 0), 2f, PartFace.Outer);
        Assert.Equal(1, sinkA.Count(SfxCue.ArmorHitOuter));
        Assert.Equal(1, sinkB.Count(SfxCue.ArmorHitOuter));
    }

    [Fact]
    public void UnseenEnemyBlastBreakingVisibleAndInvisibleChunksEmitsCuesOnlyForVisibleChunk()
    {
        using var cache = OpenCatalog("blast-rock-visibility", withRun: true);
        var kind = new FieldKindData { Name = "Silicate", CrossSection = 10f, GenerationWeight = 1f };
        cache.Upsert(kind);
        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sun = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltData = new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit),
            Kind = cache.RefOf(kind),
            Asteroids = new[]
            {
                new Asteroid { Distance = 250f, Phase = 0f, Size = 0.8f },
                new Asteroid { Distance = 3000f, Phase = (float) Math.PI, Size = 0.8f }
            }
        };
        var beltKey = cache.Upsert(beltData).Key;

        var hull = new HullData
        {
            Name = "Ship",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(1, 0), Shape = Solid(1, 1) }
            }
        };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var sensor = Thermal(new GearData
        {
            Name = "Sensor",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Const(5f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) } },
                    PingBoost = Const(1f),
                    PingCooldown = Const(1f),
                    PingEnergy = Const(0f),
                    PingRange = Const(500f),
                    PingDuration = 0.1f
                }
            }
        });
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(sensor);
        cache.FlushAsync().Wait();

        var items = new ItemManager(18u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit) },
            Planets = { new CultRecordRef<BodyData>(sun), new CultRecordRef<BodyData>(beltKey) },
            Radius = 5000f,
            Mass = 10000f
        };
        var zone = new Zone(items, MiningFixture.PlanetSettings(2000f), pack, new GalaxyZone { Name = "BlastRock" }, null);

        var visibleChunk = new ChunkId(beltKey, 0);
        var invisibleChunk = new ChunkId(beltKey, 1);
        var visiblePos = zone.ChunkPose(visibleChunk.Field, visibleChunk.Index).xy;
        var invisiblePos = zone.ChunkPose(invisibleChunk.Field, invisibleChunk.Index).xy;

        var player = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(player.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(player.TryEquip(Mint(cache, items, sensor), 0, int2(1, 0)));
        player.Position = float3(visiblePos.x - 250f, 0f, visiblePos.y);
        player.Aim = float3(visiblePos.x, 0f, visiblePos.y);

        var unseenEnemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        unseenEnemy.Position = float3(visiblePos.x + 2000f, 0f, visiblePos.y);

        zone.Admit(player, piloted: false);
        zone.Admit(unseenEnemy, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => player);

        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        Assert.True(player.ChunkVisible(visibleChunk));
        Assert.False(player.ChunkVisible(invisibleChunk));
        Assert.False(player.VisibleEntities.Contains(unseenEnemy));
        sink.Clear();

        FireControl.Detonate(zone, visiblePos, 20f, 100000f, DamageType.Kinetic, source: unseenEnemy);
        Assert.False(zone.ChunkExists(visibleChunk));
        Assert.Equal(1, sink.Count(SfxCue.MiningRockHit));
        Assert.Equal(1, sink.Count(SfxCue.ImpactBlast));

        sink.Clear();
        FireControl.Detonate(zone, invisiblePos, 20f, 100000f, DamageType.Kinetic, source: unseenEnemy);
        Assert.False(zone.ChunkExists(invisibleChunk));
        Assert.Equal(0, sink.Count(SfxCue.MiningRockHit));
        Assert.Equal(0, sink.Count(SfxCue.ImpactBlast));
    }

    [Fact]
    public void MineBreakingVisibleAndInvisibleChunksEmitsCuesOnlyForVisibleChunk()
    {
        using var cache = OpenCatalog("mine-rock-visibility", withRun: true);
        var kind = new FieldKindData { Name = "Silicate", CrossSection = 10f, GenerationWeight = 1f };
        cache.Upsert(kind);
        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sun = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltData = new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit),
            Kind = cache.RefOf(kind),
            Asteroids = new[]
            {
                new Asteroid { Distance = 250f, Phase = 0f, Size = 0.8f },
                new Asteroid { Distance = 3000f, Phase = (float) Math.PI, Size = 0.8f }
            }
        };
        var beltKey = cache.Upsert(beltData).Key;

        var hull = new HullData
        {
            Name = "Ship",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(1, 0), Shape = Solid(1, 1) }
            }
        };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var sensor = Thermal(new GearData
        {
            Name = "Sensor",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Const(5f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) } },
                    PingBoost = Const(1f),
                    PingCooldown = Const(1f),
                    PingEnergy = Const(0f),
                    PingRange = Const(500f),
                    PingDuration = 0.1f
                }
            }
        });
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(sensor);
        cache.FlushAsync().Wait();

        var items = new ItemManager(19u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit) },
            Planets = { new CultRecordRef<BodyData>(sun), new CultRecordRef<BodyData>(beltKey) },
            Radius = 5000f,
            Mass = 10000f
        };
        var zone = new Zone(items, MiningFixture.PlanetSettings(2000f), pack, new GalaxyZone { Name = "MineRock" }, null);

        var visibleChunk = new ChunkId(beltKey, 0);
        var invisibleChunk = new ChunkId(beltKey, 1);
        var visiblePos = zone.ChunkPose(visibleChunk.Field, visibleChunk.Index).xy;
        var invisiblePos = zone.ChunkPose(invisibleChunk.Field, invisibleChunk.Index).xy;

        var player = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(player.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(player.TryEquip(Mint(cache, items, sensor), 0, int2(1, 0)));
        player.Position = float3(visiblePos.x - 250f, 0f, visiblePos.y);
        player.Aim = float3(visiblePos.x, 0f, visiblePos.y);
        zone.Admit(player, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => player);

        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        Assert.True(player.ChunkVisible(visibleChunk));
        Assert.False(player.ChunkVisible(invisibleChunk));
        sink.Clear();

        zone.Mines.Add(new Mine
        {
            Layer = player,
            Body = new KinematicBody { Position = visiblePos, Velocity = float2.zero },
            BlastRadius = 20f,
            Damage = 100000f,
            DamageType = DamageType.Kinetic,
            LaidAt = zone.ExactTime,
            ArmingDelay = 0f,
            FuseDelay = 0.05f,
            Lifetime = 0.05f
        });
        zone.Update(0.05f);

        Assert.False(zone.ChunkExists(visibleChunk));
        Assert.Equal(1, sink.Count(SfxCue.MiningRockHit));
        Assert.Equal(1, sink.Count(SfxCue.MineDetonate));

        sink.Clear();
        zone.Mines.Add(new Mine
        {
            Layer = player,
            Body = new KinematicBody { Position = invisiblePos, Velocity = float2.zero },
            BlastRadius = 20f,
            Damage = 100000f,
            DamageType = DamageType.Kinetic,
            LaidAt = zone.ExactTime,
            ArmingDelay = 0f,
            FuseDelay = 0.05f,
            Lifetime = 0.05f
        });
        zone.Update(0.05f);

        Assert.False(zone.ChunkExists(invisibleChunk));
        Assert.Equal(0, sink.Count(SfxCue.MiningRockHit));
        Assert.Equal(0, sink.Count(SfxCue.MineDetonate));
    }

    [Fact]
    public void LethalDirectHitKillingVisibleEnemyEmitsShipDestroyedAndImpactCue()
    {
        using var cache = OpenCatalog("lethal-direct-hit");
        var playerHull = new HullData
        {
            Name = "Player",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 200,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(1, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Energy, Position = int2(2, 0), Shape = Solid(1, 1), FiringArc = 360 },
                new HardpointData { Type = HardpointType.Ballistic, Position = int2(3, 0), Shape = Solid(1, 1), FiringArc = 360 }
            }
        };
        var enemyHull = new HullData
        {
            Name = "Enemy",
            HullType = HullType.Ship,
            Shape = Solid(3, 3),
            Durability = 20,
            Mass = 500,
            Armor = 0
        };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(5000f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var targeting = Thermal(new GearData
        {
            Name = "Targeting",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new TargetingSystemData
                {
                    Accuracy = Const(1f),
                    Resolution = Const(1000f),
                    Precision = Const(1000f),
                    Tracking = Const(1000000f)
                }
            }
        });
        var hitscanData = Thermal(new WeaponItemData
        {
            Name = "Hitscan",
            Hardpoint = HardpointType.Energy,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.Laser,
            WeaponFireTypes = WeaponFireType.Direct,
            Behaviors = new List<BehaviorData>
            {
                new InstantWeaponData
                {
                    DamageType = DamageType.Optical,
                    Damage = Const(5000f),
                    Range = Const(200f),
                    MinRange = Const(0f),
                    EffectiveRange = Const(200f),
                    Cooldown = Const(0.2f),
                    Count = Const(1f),
                    BurstTime = Const(0f),
                    Energy = Const(0f),
                    Heat = Const(0f),
                    Velocity = Const(0f),
                    Spread = Const(0f)
                }
            }
        });
        var projectileData = Thermal(new WeaponItemData
        {
            Name = "Projectile",
            Hardpoint = HardpointType.Ballistic,
            Shape = Solid(1, 1),
            Durability = 50,
            WeaponType = WeaponType.ExplosivelyPropelled,
            WeaponFireTypes = WeaponFireType.Direct,
            Behaviors = new List<BehaviorData>
            {
                new InstantWeaponData
                {
                    DamageType = DamageType.Kinetic,
                    Damage = Const(5000f),
                    Range = Const(200f),
                    MinRange = Const(0f),
                    EffectiveRange = Const(200f),
                    Cooldown = Const(0.2f),
                    Count = Const(1f),
                    BurstTime = Const(0f),
                    Energy = Const(0f),
                    Heat = Const(0f),
                    Velocity = Const(200f),
                    Spread = Const(0f)
                }
            }
        });
        cache.Upsert(playerHull);
        cache.Upsert(enemyHull);
        cache.Upsert(reactor);
        cache.Upsert(targeting);
        cache.Upsert(hitscanData);
        cache.Upsert(projectileData);
        cache.FlushAsync().Wait();

        var items = new ItemManager(20u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "LethalDirect" }, null);

        var player = CreateShip(cache, items, zone, playerHull, isPlayer: true);
        Assert.True(player.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(player.TryEquip(Mint(cache, items, targeting), 0, int2(1, 0)));
        Assert.True(player.TryEquip(Mint(cache, items, hitscanData), 0, int2(2, 0)));
        Assert.True(player.TryEquip(Mint(cache, items, projectileData), 0, int2(3, 0)));

        var enemy1 = CreateShip(cache, items, zone, enemyHull, isPlayer: false);
        enemy1.Position = float3(0f, 0f, 50f);
        var enemy2 = CreateShip(cache, items, zone, enemyHull, isPlayer: false);
        enemy2.Position = float3(0f, 0f, 50f);

        zone.Admit(player, piloted: false);
        zone.Admit(enemy1, piloted: false);
        zone.Admit(enemy2, piloted: false);
        player.VisibleEntities.Add(enemy1);
        player.EntityInfoGathered[enemy1] = 1f;
        player.SetIff(enemy1, true);
        player.VisibleEntities.Add(enemy2);
        player.EntityInfoGathered[enemy2] = 1f;
        player.SetIff(enemy2, true);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => player, e => ReferenceEquals(e, player) || player.ContactOf(e).Tracked);

        var hitscanItem = player.Equipment.Single(x => x.Data.Name == "Hitscan");
        var hitscanWeapon = hitscanItem.GetBehavior<InstantWeapon>();
        var projectileItem = player.Equipment.Single(x => x.Data.Name == "Projectile");
        var projectileWeapon = projectileItem.GetBehavior<InstantWeapon>();

        player.SetTarget(enemy1);
        player.Aim = enemy1.Position;
        zone.Update(0.05f);
        sink.Clear();

        FireControl.Fire(hitscanWeapon, hitscanItem, player);
        zone.Update(0.05f);

        Assert.False(zone.Entities.Contains(enemy1));
        Assert.Equal(1, sink.Count(SfxCue.ShipDestroyed));
        Assert.Equal(1, sink.Count(SfxCue.ImpactHitscan));

        player.SetTarget(enemy2);
        player.Aim = enemy2.Position;
        zone.Update(0.05f);
        sink.Clear();

        FireControl.Fire(projectileWeapon, projectileItem, player);
        for (var i = 0; i < 6 && zone.Entities.Contains(enemy2); i++)
            zone.Update(0.05f);

        Assert.False(zone.Entities.Contains(enemy2));
        Assert.Equal(1, sink.Count(SfxCue.ShipDestroyed));
        Assert.Equal(1, sink.Count(SfxCue.ImpactProjectile));
    }

    [Fact]
    public void VisibleChunkCacheClearsAcrossTickRollover()
    {
        using var cache = OpenCatalog("chunk-rollover", withRun: true);
        var kind = new FieldKindData { Name = "Silicate", CrossSection = 10f, GenerationWeight = 1f };
        cache.Upsert(kind);
        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sun = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltData = new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit),
            Kind = cache.RefOf(kind),
            Asteroids = new[] { new Asteroid { Distance = 250f, Phase = 0f, Size = 0.8f } }
        };
        var beltKey = cache.Upsert(beltData).Key;

        var hull = new HullData
        {
            Name = "Ship",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(1, 0), Shape = Solid(1, 1) }
            }
        };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var sensor = Thermal(new GearData
        {
            Name = "Sensor",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Const(5f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) } },
                    PingBoost = Const(1f),
                    PingCooldown = Const(1f),
                    PingEnergy = Const(0f),
                    PingRange = Const(500f),
                    PingDuration = 0.1f
                }
            }
        });
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(sensor);
        cache.FlushAsync().Wait();

        var items = new ItemManager(21u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit) },
            Planets = { new CultRecordRef<BodyData>(sun), new CultRecordRef<BodyData>(beltKey) },
            Radius = 5000f,
            Mass = 10000f
        };
        var zone = new Zone(items, MiningFixture.PlanetSettings(2000f), pack, new GalaxyZone { Name = "Rollover" }, null);

        var chunk = new ChunkId(beltKey, 0);
        var rockPos = zone.ChunkPose(chunk.Field, chunk.Index).xy;

        var player = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(player.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        var sensorItem = Mint(cache, items, sensor);
        Assert.True(player.TryEquip(sensorItem, 0, int2(1, 0)));
        player.Position = float3(rockPos.x - 250f, 0f, rockPos.y);

        var unseenEnemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        unseenEnemy.Position = float3(50000f, 0f, 0f);

        zone.Admit(player, piloted: false);
        zone.Admit(unseenEnemy, piloted: false);

        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => player);

        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        Assert.True(player.ChunkVisible(chunk));
        Assert.False(player.VisibleEntities.Contains(unseenEnemy));

        // Record chunk visibility in _visibleChunksThisTick at tick T0 without breaking it.
        zone.ChunkCapabilities.PublishAbsorb(new AbsorbEvent(
            float3(rockPos.x, 0f, rockPos.y), float3(0f, 0f, 1f), 10f, DamageType.Kinetic, AbsorbLayer.Hull,
            chunk: chunk, source: unseenEnemy));
        Assert.Equal(1, sink.Count(SfxCue.MiningRockHit));

        // Advance time and disable the sensor so chunk is no longer visible on later tick T1.
        var recordedAt = zone.ExactTime;
        player.Equipment.Single(e => e.EquippableItem == sensorItem).Enabled.Value = false;
        zone.Update(0.25f);
        for (var i = 0; i < 40 && player.ChunkVisible(chunk); i++) zone.Update(0.25f);
        Assert.True(zone.ExactTime > recordedAt);
        Assert.False(player.ChunkVisible(chunk));
        Assert.False(player.VisibleEntities.Contains(unseenEnemy));

        sink.Clear();
        FireControl.Detonate(zone, zone.ChunkPose(chunk.Field, chunk.Index).xy, 20f, 100000f, DamageType.Kinetic, source: unseenEnemy);
        Assert.False(zone.ChunkExists(chunk));
        Assert.Equal(0, sink.Count(SfxCue.MiningRockHit));
        Assert.Equal(0, sink.Count(SfxCue.ImpactBlast));
    }

    [Fact]
    public void DisposeClearsVisibleChunkCache()
    {
        using var cache = OpenCatalog("chunk-dispose", withRun: true);
        var kind = new FieldKindData { Name = "Silicate", CrossSection = 10f, GenerationWeight = 1f };
        cache.Upsert(kind);
        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sun = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltData = new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit),
            Kind = cache.RefOf(kind),
            Asteroids = new[] { new Asteroid { Distance = 250f, Phase = 0f, Size = 0.8f } }
        };
        var beltKey = cache.Upsert(beltData).Key;

        var hull = new HullData
        {
            Name = "Ship",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(1, 0), Shape = Solid(1, 1) }
            }
        };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var sensor = Thermal(new GearData
        {
            Name = "Sensor",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Const(5f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) } },
                    PingBoost = Const(1f),
                    PingCooldown = Const(1f),
                    PingEnergy = Const(0f),
                    PingRange = Const(500f),
                    PingDuration = 0.1f
                }
            }
        });
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(sensor);
        cache.FlushAsync().Wait();

        var items = new ItemManager(22u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit) },
            Planets = { new CultRecordRef<BodyData>(sun), new CultRecordRef<BodyData>(beltKey) },
            Radius = 5000f,
            Mass = 10000f
        };
        var zone = new Zone(items, MiningFixture.PlanetSettings(2000f), pack, new GalaxyZone { Name = "DisposeCache" }, null);

        var chunk = new ChunkId(beltKey, 0);
        var rockPos = zone.ChunkPose(chunk.Field, chunk.Index).xy;

        var player = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(player.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(player.TryEquip(Mint(cache, items, sensor), 0, int2(1, 0)));
        player.Position = float3(rockPos.x - 250f, 0f, rockPos.y);
        zone.Admit(player, piloted: false);

        var sink = new RecordingSink();
        var observer = new ZoneSfxObserver(zone, sink, () => player);
        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        Assert.True(player.ChunkVisible(chunk));

        zone.ChunkCapabilities.PublishAbsorb(new AbsorbEvent(
            float3(rockPos.x, 0f, rockPos.y), float3(0f, 0f, 1f), 10f, DamageType.Kinetic, AbsorbLayer.Hull,
            chunk: chunk));

        var field = typeof(ZoneSfxObserver).GetField("_visibleChunksThisTick", BindingFlags.Instance | BindingFlags.NonPublic);
        var cached = (HashSet<ChunkId>) field.GetValue(observer);
        Assert.Single(cached);

        observer.Dispose();
        Assert.Empty(cached);
    }

    [Fact]
    public void MidTickListenerSwapIsolatesVisibleChunkCache()
    {
        using var cache = OpenCatalog("chunk-listener-swap", withRun: true);
        var kind = new FieldKindData { Name = "Silicate", CrossSection = 10f, GenerationWeight = 1f };
        cache.Upsert(kind);
        var sunOrbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
        var sun = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(sunOrbit), Mass = 1f }).Key;
        var beltOrbit = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbit), Distance = 150f }).Key;
        var beltData = new AsteroidBeltData
        {
            Orbit = new CultRecordRef<OrbitData>(beltOrbit),
            Kind = cache.RefOf(kind),
            Asteroids = new[] { new Asteroid { Distance = 250f, Phase = 0f, Size = 0.8f } }
        };
        var beltKey = cache.Upsert(beltData).Key;

        var hull = new HullData
        {
            Name = "Ship",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Armor = 20,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Reactor, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Sensors, Position = int2(1, 0), Shape = Solid(1, 1) }
            }
        };
        var reactor = Thermal(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Reactor,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData> { new ReactorData { Charge = Const(500f), Efficiency = Const(1e6f), OverloadEfficiency = Const(1e6f), ThrottlingFactor = Const(1f) } }
        });
        var sensor = Thermal(new GearData
        {
            Name = "Sensor",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Const(5f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) } },
                    PingBoost = Const(1f),
                    PingCooldown = Const(1f),
                    PingEnergy = Const(0f),
                    PingRange = Const(500f),
                    PingDuration = 0.1f
                }
            }
        });
        cache.Upsert(hull);
        cache.Upsert(reactor);
        cache.Upsert(sensor);
        cache.FlushAsync().Wait();

        var items = new ItemManager(23u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbit), new CultRecordRef<OrbitData>(beltOrbit) },
            Planets = { new CultRecordRef<BodyData>(sun), new CultRecordRef<BodyData>(beltKey) },
            Radius = 5000f,
            Mass = 10000f
        };
        var zone = new Zone(items, MiningFixture.PlanetSettings(2000f), pack, new GalaxyZone { Name = "SwapListener" }, null);

        var chunk = new ChunkId(beltKey, 0);
        var rockPos = zone.ChunkPose(chunk.Field, chunk.Index).xy;

        var playerA = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(playerA.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        Assert.True(playerA.TryEquip(Mint(cache, items, sensor), 0, int2(1, 0)));
        playerA.Position = float3(rockPos.x - 250f, 0f, rockPos.y);

        var playerB = CreateShip(cache, items, zone, hull, isPlayer: true);
        Assert.True(playerB.TryEquip(Mint(cache, items, reactor), 0, int2(0, 0)));
        playerB.Position = float3(rockPos.x - 4000f, 0f, rockPos.y);

        var unseenEnemy = CreateShip(cache, items, zone, hull, isPlayer: false);
        unseenEnemy.Position = float3(50000f, 0f, 0f);

        zone.Admit(playerA, piloted: false);
        zone.Admit(playerB, piloted: false);
        zone.Admit(unseenEnemy, piloted: false);

        Entity currentListener = playerA;
        var sink = new RecordingSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => currentListener);

        for (var i = 0; i < 4; i++) zone.Update(0.05f);
        Assert.True(playerA.ChunkVisible(chunk));
        Assert.False(playerB.ChunkVisible(chunk));
        Assert.False(playerB.VisibleEntities.Contains(unseenEnemy));

        // Record chunk under playerA on the current tick, then swap listener mid-tick before SampleState() runs.
        zone.ChunkCapabilities.PublishAbsorb(new AbsorbEvent(
            float3(rockPos.x, 0f, rockPos.y), float3(0f, 0f, 1f), 10f, DamageType.Kinetic, AbsorbLayer.Hull,
            chunk: chunk, source: unseenEnemy));
        currentListener = playerB;
        sink.Clear();

        FireControl.Detonate(zone, rockPos, 20f, 100000f, DamageType.Kinetic, source: unseenEnemy);
        Assert.False(zone.ChunkExists(chunk));
        Assert.Equal(0, sink.Count(SfxCue.MiningRockHit));
        Assert.Equal(0, sink.Count(SfxCue.ImpactBlast));
    }

    [Fact]
    public void HullCollisionGatesGrazingScalesIntensityAndEnforcesCooldown()
    {
        using var cache = OpenCatalog("contacts-sfx");
        var hull = new HullData
        {
            Name = "Ship",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Hardpoints = new List<HardpointData>()
        };
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var items = new ItemManager(29u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack { Radius = 0f }, new GalaxyZone { Name = "ContactSfx" }, null);

        var a = CreateShip(cache, items, zone, hull, isPlayer: true);
        var b = CreateShip(cache, items, zone, hull, isPlayer: false);
        var c = CreateShip(cache, items, zone, hull, isPlayer: false);
        zone.Admit(a, piloted: false);
        zone.Admit(b, piloted: false);
        zone.Admit(c, piloted: false);

        Entity currentListener = a;
        var sink = new RecordingSink();
        var observer = new ZoneSfxObserver(zone, sink, () => currentListener);

        // 1. Grazing contact below minimum closing speed is skipped and does not arm cooldown.
        zone.Contacted.OnNext(new ContactEvent(a, b, float2(5f, 0f), float2(1f, 0f), closingSpeed: 0.5f));
        Assert.Equal(0, sink.Count(SfxCue.HullCollision));

        // 2. Real impact emits with scaled intensity (< 1 for moderate speed).
        zone.Contacted.OnNext(new ContactEvent(a, b, float2(5f, 0f), float2(1f, 0f), closingSpeed: 10f));
        var first = Assert.Single(sink.Events);
        Assert.Equal(SfxCue.HullCollision, first.Cue);
        Assert.InRange(first.Intensity, 0.35f, 0.45f);

        // 3. Repeated contacts within 0.25s (including reversed B/A order) are suppressed.
        zone.Update(0.10f);
        zone.Contacted.OnNext(new ContactEvent(a, b, float2(5f, 0f), float2(1f, 0f), closingSpeed: 20f));
        zone.Update(0.10f);
        zone.Contacted.OnNext(new ContactEvent(b, a, float2(5f, 0f), float2(-1f, 0f), closingSpeed: 20f));
        Assert.Equal(1, sink.Count(SfxCue.HullCollision));

        // 4. Independent pair (a, c) is not suppressed by (a, b)'s cooldown; high speed clamps intensity to 1.
        zone.Contacted.OnNext(new ContactEvent(a, c, float2(5f, 0f), float2(1f, 0f), closingSpeed: 40f));
        Assert.Equal(2, sink.Count(SfxCue.HullCollision));
        Assert.Equal(1f, sink.Events[1].Intensity, 4);

        // 5. Once >= 0.25s elapses from the first (a, b) impact (0.10 + 0.10 + 0.06 = 0.26s), (a, b) emits again.
        zone.Update(0.06f);
        zone.Contacted.OnNext(new ContactEvent(a, b, float2(5f, 0f), float2(1f, 0f), closingSpeed: 15f));
        Assert.Equal(3, sink.Count(SfxCue.HullCollision));

        // 6. Listener swap clears cooldowns immediately so (a, b) can emit again without waiting.
        currentListener = b;
        zone.Contacted.OnNext(new ContactEvent(a, b, float2(5f, 0f), float2(1f, 0f), closingSpeed: 15f));
        Assert.Equal(4, sink.Count(SfxCue.HullCollision));

        // 7. Dispose stops further emissions.
        observer.Dispose();
        zone.Update(0.50f);
        zone.Contacted.OnNext(new ContactEvent(a, b, float2(5f, 0f), float2(1f, 0f), closingSpeed: 25f));
        Assert.Equal(4, sink.Count(SfxCue.HullCollision));
    }
}
