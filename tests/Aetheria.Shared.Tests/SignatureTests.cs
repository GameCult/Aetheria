/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

// Visibility cut 1 (ruling visibility-per-capability-reveal): every light signature names the channel it travels
// on and the item that produced it, through the one writer Entity.SetSignature, and Visibility stays the sum. No
// number changes. Each fixture is the production path the rule is about: a real ship, real gear, real ticks.
public sealed class SignatureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aetheria-signature-" + Guid.NewGuid().ToString("N"));
    private readonly List<CultCache> _caches = new List<CultCache>();

    public SignatureTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var c in _caches) c.Dispose();
        Directory.Delete(_root, true);
    }

    private static PerformanceStat Constant(float v) => new PerformanceStat { Min = v, Max = v };

    // Per-test authoring of the numbers a rule is a function of (all default to the values the other tests rely on).
    private float _weaponVisibility = 100f;
    private float _radiationMultiplier = 0f; // the hull radiates nothing unless a test says so
    private float _radiationExponent = 1f;

    private GameplaySettings Settings(float visibilityDecay) => new GameplaySettings
    {
        DefaultEntitySettings = new EntitySettings(),
        Tiers = new[] { new RarityTier { Name = "Common", Quality = .5f, Color = new float3(1, 1, 1) } },
        QualityPriceModifier = new ExponentialLerp(),
        TargetDetectionInfoThreshold = .1f,
        TargetGearInfoThreshold = .8f,
        FiringArc = 170,
        CommitHorizon = .5f,
        SchematicCellSize = 2f,
        UnaidedAccuracy = .05f,
        UnaidedTracking = 10f,
        UnaidedPrecision = 1000f,
        AgentMinHitProbability = .2f,
        BeamResolveInterval = .1f,
        VisibilityDecay = visibilityDecay,
        // The hull radiates nothing by default, so every sum below is the sum of the authored constants.
        HeatRadiationMultiplier = _radiationMultiplier,
        HeatRadiationExponent = _radiationExponent
    };

    private static GearData Gear(string name, BehaviorData behavior) => new GearData
    {
        Name = name, Hardpoint = HardpointType.Tool, Shape = new Shape(), Durability = 10,
        MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
        Behaviors = { behavior }
    };

    private enum Armament { None, Gun, Beam }

    private sealed class Rig
    {
        public Zone Zone;
        public Ship Ship;
        public EquippedItem WeaponItem;
        public Weapon Weapon;
    }

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    // A 5x5 hull with a reactor and, optionally, a fused gun or beam (it fires at no target: Range 40 outruns its
    // arming distance 30), then the given gear. A thruster goes on the centre column so it needs no torque.
    private Rig Build(Armament armament, float visibilityDecay, ThrusterData thruster, params BehaviorData[] gear)
        => Build(armament, visibilityDecay, thruster, withSun: false, gear);

    private Rig Build(Armament armament, float visibilityDecay, ThrusterData thruster, bool withSun, params BehaviorData[] gear)
    {
        var runPath = withSun ? Path.Combine(_root, Guid.NewGuid().ToString("N") + ".run") : null;
        var cache = AetheriaStores.Open(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".cc"), runPath: runPath, catalogWritable: true);
        _caches.Add(cache);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "Skiff", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 1000000, Mass = 1000,
            Hardpoints = { new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() } }
        };
        cache.Upsert(hull);
        cache.Upsert(Gear("Reactor", new ReactorData { Charge = Constant(1000), Efficiency = Constant(1), OverloadEfficiency = Constant(1), ThrottlingFactor = Constant(2) }));
        cache.Upsert(Gear("Targeting", new TargetingSystemData { Accuracy = Constant(1), Resolution = Constant(1000f), Precision = Constant(1000f), Tracking = Constant(1000000f) }));
        if (armament != Armament.None)
        {
            WeaponData behavior = armament == Armament.Beam
                ? new ConstantWeaponData()
                : new InstantWeaponData { Count = Constant(1), BurstTime = Constant(0), Cooldown = Constant(1) };
            behavior.Damage = Constant(100);
            behavior.Range = Constant(40);
            behavior.MinRange = Constant(0);
            behavior.Velocity = Constant(0);
            behavior.Spread = Constant(0);
            behavior.DamageSpread = Constant(0);
            behavior.Penetration = Constant(0);
            behavior.Energy = Constant(50);
            behavior.Heat = Constant(0);
            behavior.Visibility = Constant(_weaponVisibility);
            behavior.MagazineSize = armament == Armament.Gun ? 5 : 0;
            cache.Upsert(new WeaponItemData
            {
                Name = "Gun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
                MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
                Fuse = WeaponFuse.Proximity, BlastRadius = 30f,
                Behaviors = { behavior }
            });
        }
        if (thruster != null) cache.Upsert(Gear("Thruster", thruster));
        for (var i = 0; i < gear.Length; i++) cache.Upsert(Gear("Gear" + i, gear[i]));

        var pack = new ZonePack();
        var planetSettings = new PlanetSettings();
        if (withSun)
        {
            planetSettings.BodyRadius = new ExponentialCurve();
            planetSettings.WellStrength = new ExponentialCurve { Constant = 9f };
            planetSettings.RocheLimit = new ExponentialCurve { Constant = 1f };
            planetSettings.LightRadius = new ExponentialCurve { Constant = 1000f };
            var orbit = cache.Upsert(new OrbitData { FixedPosition = float2.zero }).Key;
            var sun = cache.Upsert(new SunData { Orbit = new CultRecordRef<OrbitData>(orbit), Mass = 1f }).Key;
            pack.Orbits.Add(new CultRecordRef<OrbitData>(orbit));
            pack.Planets.Add(new CultRecordRef<BodyData>(sun));
        }
        cache.FlushAsync().Wait();

        var ledger = new ProvenanceLedger();
        for (var i = 1; i <= 100; i++) ledger.Lots[i] = new Lot { Origin = new Attributed(), Quality = 1 };
        var items = new ItemManager(1u, cache, ledger, Settings(visibilityDecay), _ => { });
        var zone = new Zone(items, planetSettings, pack, new GalaxyZone { Name = "Signatures", Owner = null }, null);
        var lot = 1;
        EquippableItem Make(string name) => new EquippableItem
        {
            Data = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<ItemData>(name)), Durability = 10, Lot = lot++
        };

        var ship = new Ship(items, zone, new EquippableItem { Data = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<HullData>("Skiff")), Durability = 1000000, Lot = lot++ }, new EntitySettings());
        var rig = new Rig { Zone = zone, Ship = ship };
        if (armament != Armament.None)
        {
            var gun = Make("Gun");
            Assert.True(ship.TryEquip(gun, new int2(0, 0)));
            rig.WeaponItem = ship.Equipment.Single(x => x.EquippableItem == gun);
            rig.Weapon = (Weapon) rig.WeaponItem.Behaviors.Single(b => b is Weapon);
        }
        if (thruster != null) Assert.True(ship.TryEquip(Make("Thruster"), new int2(2, 1)));
        foreach (var name in new[] { "Targeting", "Reactor" }.Concat(gear.Select((_, i) => "Gear" + i)))
        {
            var item = Make(name);
            Assert.True(ship.TryFindSpace(item, out var at));
            Assert.True(ship.TryEquip(item, at));
        }

        zone.Admit(ship, piloted: false);
        ship.Aim = float3(0, 0, 1);
        zone.Update(1f);
        return rig;
    }

    private static void Fire(Rig r)
    {
        if (r.Weapon is InstantWeapon gun)
        {
            var capacitor = (InputCapacitor) typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(gun);
            capacitor.AddCharge(1000f);
        }
        r.Ship.SetTarget(TargetRef.None);
        r.Weapon.Activate();
        if (r.Weapon is InstantWeapon) r.Weapon.Deactivate(); // a gun is tapped; a beam burns while held
        for (var i = 0; i < 5; i++) r.Zone.Update(.1f);
    }

    private static Signature Of(Ship ship, object source) => ship.VisibilitySources[source];

    private static T Single<T>(Ship ship) where T : Behavior => ship.GetBehavior<T>();

    // ---- EveryWriterNamesItsChannel ----

    // The channel is the writer's meaning, not the strength's: a strong flash and one below any plausible threshold
    // travel on the same channel.
    [Theory]
    [InlineData(100f)]
    [InlineData(.5f)]
    public void AFiredGunShowsALaunchFlashWithItsItem(float visibility)
    {
        _weaponVisibility = visibility;
        var r = Build(Armament.Gun, 0f, null);
        Fire(r);
        var s = Of(r.Ship, r.Weapon);
        Assert.Equal(Spectrum.Band(SpectralBand.Flash, visibility), s.Spectrum);
        Assert.Same(r.WeaponItem, s.Item);
        Assert.Equal(visibility, s.Spectrum.Total, 3);
    }

    [Theory]
    [InlineData(100f)]
    [InlineData(.5f)]
    public void ABurningBeamShowsALaunchFlashWithItsItem(float visibility)
    {
        _weaponVisibility = visibility;
        var r = Build(Armament.Beam, 0f, null);
        Fire(r);
        var s = Of(r.Ship, r.Weapon);
        Assert.Equal(Spectrum.Band(SpectralBand.Flash, visibility), s.Spectrum);
        Assert.Same(r.WeaponItem, s.Item);
        Assert.Equal(visibility, s.Spectrum.Total, 3);
    }

    private static ThrusterData Drive(float visibility) =>
        new ThrusterData { Thrust = Constant(100), Visibility = Constant(visibility), Heat = Constant(0), EnergyUsage = Constant(10) };

    private static void Burn(Rig r, float input)
    {
        r.Ship.MovementDirection = float2(0, -input);
        r.Zone.Update(.1f);
    }

    [Theory]
    [InlineData(10f)]
    [InlineData(.5f)]
    public void ABurningThrusterShowsADrivePlumeWithItsItem(float visibility)
    {
        var r = Build(Armament.None, 0f, Drive(visibility));
        var thruster = Single<Thruster>(r.Ship);
        thruster.Item.UpdatePerformance();
        Burn(r, 1f);
        var s = Of(r.Ship, thruster);
        Assert.Equal(Spectrum.Band(SpectralBand.Plume, s.Spectrum.Total), s.Spectrum);
        Assert.Same(thruster.Item, s.Item);
        Assert.Equal(visibility, s.Spectrum.Total, 3);
    }

    // The radiator's light is HeatRadiationMultiplier x Emissivity at a radiation exponent of 0 (the temperature
    // drops out), so the strength is a function of two authored inputs: .25 x 3.
    [Fact]
    public void ARadiatorShowsAThermalSignatureWithItsItem()
    {
        _radiationMultiplier = .25f;
        _radiationExponent = 0f;
        var r = Build(Armament.None, 0f, null, new RadiatorData
        {
            Emissivity = Constant(3), PumpedHeat = Constant(0), TemperatureFloor = 0, WasteHeat = Constant(0), EnergyUsage = Constant(0), ThermalMass = Constant(1000)
        });
        var radiator = Single<Radiator>(r.Ship);
        var s = Of(r.Ship, radiator);
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalHigh, .75f), s.Spectrum);
        Assert.Same(radiator.Item, s.Item);
        Assert.Equal(.75f, s.Spectrum.Total, 3);
    }

    // At a radiation exponent of 2 the strength is T^2 x multiplier x emissivity of the radiator's own temperature,
    // at two different temperatures: a signature that ignores temperature cannot match both.
    [Fact]
    public void ARadiatorsStrengthFollowsItsTemperature()
    {
        _radiationMultiplier = .001f;
        _radiationExponent = 2f;
        var r = Build(Armament.None, 0f, null, new RadiatorData
        {
            Emissivity = Constant(3), PumpedHeat = Constant(0), TemperatureFloor = 0, WasteHeat = Constant(0), EnergyUsage = Constant(0), ThermalMass = Constant(1000)
        });
        var radiator = Single<Radiator>(r.Ship);
        var seen = new System.Collections.Generic.List<double>();
        for (var round = 0; round < 2; round++)
        {
            var t = radiator.RadiatorTemperature;
            seen.Add(t);
            Assert.True(t > 1f, "fixture: the radiator is warm");
            radiator.Update(0f); // no cooling: the entry is the formula at exactly t
            var expected = Math.Pow(t, 2) * .001 * 3;
            var spec = Of(r.Ship, radiator).Spectrum;
            Assert.InRange(spec.Total, expected * .999, expected * 1.001);
            Assert.Equal(spec.Total, spec[SpectralBand.ThermalHigh]);
            r.Zone.Update(1f); // the radiator cools
        }
        Assert.True(Math.Abs(seen[0] - seen[1]) > 1e-3, "fixture: the two temperatures differ");
    }

    // A tick that cools the radiator publishes the strength of the temperature it started the tick at, not the
    // cooled one (follow-up radiator-sampling-instant-pin).
    [Fact]
    public void ARadiatorsSignatureIsSampledBeforeTheTicksCooling()
    {
        _radiationMultiplier = .001f;
        _radiationExponent = 2f;
        var r = Build(Armament.None, 0f, null, new RadiatorData
        {
            Emissivity = Constant(3), PumpedHeat = Constant(0), TemperatureFloor = 0, WasteHeat = Constant(0), EnergyUsage = Constant(0), ThermalMass = Constant(1000)
        });
        var radiator = Single<Radiator>(r.Ship);
        var before = radiator.RadiatorTemperature;
        Assert.True(before > 1f, "fixture: the radiator is warm");

        radiator.Update(1f);

        var cooled = radiator.RadiatorTemperature;
        Assert.True(cooled < before - 1e-3, "fixture: this tick cooled the radiator");
        var expected = Math.Pow(before, 2) * .001 * 3;
        var spec = Of(r.Ship, radiator).Spectrum;
        Assert.InRange(spec.Total, expected * .999, expected * 1.001);
        Assert.Equal(spec.Total, spec[SpectralBand.ThermalHigh]);
    }

    [Fact]
    public void AReflectorShowsAReflectionWithItsItem()
    {
        var r = Build(Armament.None, 0f, null, withSun: true, new ReflectorData { CrossSection = Constant(3) });
        var reflector = Single<Reflector>(r.Ship);
        var s = Of(r.Ship, reflector);
        Assert.Equal(Spectrum.Band(SpectralBand.Reflected, 3f), s.Spectrum);
        Assert.Same(reflector.Item, s.Item);
        Assert.Equal(3f, s.Spectrum.Total, 3);
    }

    [Fact]
    public void TheHullRadiatesOnTheThermalChannelWithNoItem()
    {
        _radiationMultiplier = .25f;
        _radiationExponent = 0f;
        var r = Build(Armament.None, 0f, null);
        var s = Of(r.Ship, r.Ship);
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalLow, s.Spectrum.Total), s.Spectrum);
        Assert.True(s.Spectrum.ThermalLow > 0f);
        Assert.Null(s.Item);
    }

    // Non-light reveals (Emission, Scan) cannot carry a non-zero Spectrum: RecordReveal refuses them before writing.
    [Theory]
    [InlineData(RevealKind.Emission)]
    [InlineData(RevealKind.Scan)]
    public void RecordRevealRefusesSpectrumOnNonLightReveal(RevealKind kind)
    {
        var r = Build(Armament.Gun, 0f, null);
        var observer = new Ship(r.Ship.ItemManager, r.Zone, r.Ship.Hull, new EntitySettings());
        r.Zone.Admit(observer, piloted: false);

        Assert.Throws<ArgumentException>(() =>
            observer.RecordReveal(r.Ship, r.WeaponItem, kind, Spectrum.Band(SpectralBand.Flash, 1f), r.WeaponItem.Data));
        Assert.Empty(observer.RevealsOf(r.Ship));

        observer.RecordReveal(r.Ship, r.WeaponItem, kind, Spectrum.Zero, r.WeaponItem.Data);
        var reveal = Assert.Single(observer.RevealsOf(r.Ship));
        Assert.Equal(kind, reveal.Kind);
        Assert.Equal(Spectrum.Zero, reveal.Spectrum);
    }

    // A catalog-authored Visibility behaviour writes Normalized(Spectrum) * Visibility, falling back to ThermalLow if zero.
    [Fact]
    public void AVisibilityBehaviourTravelsOnItsAuthoredSpectrum()
    {
        var shape = new Spectrum(1f, 0f, 3f, 0f, 0f, 0f, 0f);
        var r = Build(Armament.None, 0f, null, new VisibilityData { Visibility = Constant(8f), VisibilityDecay = Constant(0), Spectrum = shape });
        var behaviour = Single<Visibility>(r.Ship);
        var s = Of(r.Ship, behaviour);
        Assert.Same(behaviour.Item, s.Item);
        Assert.Equal(2f, s.Spectrum.ThermalLow, 3);
        Assert.Equal(6f, s.Spectrum.Reflected, 3);
        Assert.Equal(8f, s.Spectrum.Total, 3);

        var zeroShape = Build(Armament.None, 0f, null, new VisibilityData { Visibility = Constant(5f), VisibilityDecay = Constant(0), Spectrum = Spectrum.Zero });
        var z = Of(zeroShape.Ship, Single<Visibility>(zeroShape.Ship));
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalLow, 5f), z.Spectrum);
    }

    [Fact]
    public void AVisibilityBehaviourDefaultsToThermalLow()
    {
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalLow, 1f), new VisibilityData().Spectrum);
    }

    [Fact]
    public void NormalizedSpectrumAndDecayPreserveShape()
    {
        var clamped = new Spectrum(-2f, 3f, float.NaN, 1f, float.PositiveInfinity, 0f, -0.5f);
        Assert.Equal(0f, clamped.ThermalLow);
        Assert.Equal(3f, clamped.ThermalHigh);
        Assert.Equal(0f, clamped.Reflected);
        Assert.Equal(1f, clamped.Plume);
        Assert.Equal(0f, clamped.Flash);
        Assert.Equal(0f, clamped.Bio);
        Assert.Equal(4f, clamped.Total);
        Assert.True(clamped.HasEnergy);
        Assert.False(Spectrum.Zero.HasEnergy);
        Assert.Equal(Spectrum.Zero, Spectrum.Zero.Normalized());

        var shape = new Spectrum(1f, 2f, 0f, 5f, 2f, 0f, 0f);
        var norm = shape.Normalized();
        Assert.Equal(1f, norm.Total, 5);
        Assert.Equal(.1f, norm.ThermalLow, 5);
        Assert.Equal(.2f, norm.ThermalHigh, 5);
        Assert.Equal(.5f, norm.Plume, 5);
        Assert.Equal(.2f, norm.Flash, 5);

        var decayed = shape.Decay(.5f, 1f);
        Assert.Equal(decay(shape.Total, .5f, 1f), decayed.Total, 4);
        var decayedNorm = decayed.Normalized();
        Assert.Equal(norm.ThermalLow, decayedNorm.ThermalLow, 4);
        Assert.Equal(norm.ThermalHigh, decayedNorm.ThermalHigh, 4);
        Assert.Equal(norm.Plume, decayedNorm.Plume, 4);
        Assert.Equal(norm.Flash, decayedNorm.Flash, 4);
    }

    // ---- TotalSpectrumSumsBands ----

    // Every band lit at once: a fired gun (100 on Flash), Visibility gears on ThermalLow (7), Reflected (4),
    // Plume (3) and a second Reflected (2), a reflector under no sun (0) and the non-radiating hull (0).
    // Visibility == TotalSpectrum.Total == 116, and TotalSpectrum splits by band cleanly.
    [Fact]
    public void TotalSpectrumSumsBands()
    {
        var r = Build(Armament.Gun, 0f, null,
            new VisibilityData { Visibility = Constant(7), VisibilityDecay = Constant(0) },
            new VisibilityData { Visibility = Constant(4), VisibilityDecay = Constant(0), Spectrum = Spectrum.Band(SpectralBand.Reflected, 1f) },
            new VisibilityData { Visibility = Constant(3), VisibilityDecay = Constant(0), Spectrum = Spectrum.Band(SpectralBand.Plume, 1f) },
            new VisibilityData { Visibility = Constant(2), VisibilityDecay = Constant(0), Spectrum = Spectrum.Band(SpectralBand.Reflected, 1f) },
            new ReflectorData { CrossSection = Constant(3) });
        Fire(r);
        var ship = r.Ship;

        var total = ship.TotalSpectrum;
        Assert.Equal(116f, ship.Visibility, 2);
        Assert.Equal(total.Total, ship.Visibility, 3);
        Assert.Equal(100f, total[SpectralBand.Flash], 2);
        Assert.Equal(7f, total[SpectralBand.ThermalLow], 2);
        Assert.Equal(6f, total[SpectralBand.Reflected], 2);
        Assert.Equal(3f, total[SpectralBand.Plume], 2);
        Assert.Equal(0f, total[SpectralBand.ThermalHigh], 2);
        Assert.Equal(0f, total[SpectralBand.Core], 2);
        Assert.Equal(0f, total[SpectralBand.Bio], 2);
    }

    // ---- DecayKeepsSpectrumAndItem ----

    [Fact]
    public void DecayKeepsSpectrumAndItem()
    {
        const float lambda = .5f;
        var r = Build(Armament.Gun, lambda, null);
        Fire(r);
        var before = Of(r.Ship, r.Weapon);
        Assert.True(before.Spectrum.Total > 0f);
        Assert.Equal(Spectrum.Band(SpectralBand.Flash, before.Spectrum.Total), before.Spectrum);

        r.Zone.Update(1f);
        var after = Of(r.Ship, r.Weapon);
        Assert.Equal(decay(before.Spectrum.Total, lambda, 1f), after.Spectrum.Total, 3);
        Assert.True(after.Spectrum.Total < before.Spectrum.Total);
        Assert.Equal(before.Spectrum.Normalized(), after.Spectrum.Normalized());
        Assert.Same(r.WeaponItem, after.Item);

        for (var i = 0; i < 30; i++) r.Zone.Update(1f);
        Assert.False(r.Ship.VisibilitySources.ContainsKey(r.Weapon), "a signature below 0.1 is gone");
    }

    // Decay rebuilds every entry from its own. A gun and a drive that has stopped burning wrote once and are never
    // rewritten, so after a long tick the only thing touching them is decay; with a Visibility gear (which rewrites
    // its light each tick) each still names the item of the source that wrote it, and the three items differ.
    [Fact]
    public void DecayKeepsEachSourcesOwnItem()
    {
        var r = Build(Armament.Gun, .5f, Drive(10),
            new VisibilityData { Visibility = Constant(5f), VisibilityDecay = Constant(0), Spectrum = Spectrum.Band(SpectralBand.Reflected, 1f) });
        var thruster = Single<Thruster>(r.Ship);
        var sensor = Single<Visibility>(r.Ship);
        thruster.Item.UpdatePerformance();
        Burn(r, 1f);
        Burn(r, 0f); // the drive stops: its entry is no longer rewritten
        Fire(r);

        var sources = new Behavior[] { thruster, sensor, r.Weapon };
        var bands = new[] { SpectralBand.Plume, SpectralBand.Reflected, SpectralBand.Flash };
        var before = sources.Select(b => Of(r.Ship, b)).ToArray();
        Assert.Equal(3, before.Select(e => e.Item).Distinct().Count());
        Assert.All(before, e => Assert.True(e.Spectrum.Total > 1f, "fixture: each source has a live entry"));

        r.Zone.Update(1f);
        for (var i = 0; i < sources.Length; i++)
        {
            var after = Of(r.Ship, sources[i]);
            if (sources[i] != sensor) Assert.True(after.Spectrum.Total < before[i].Spectrum.Total, "fixture: decay touched the entry");
            Assert.Same(sources[i].Item, after.Item);
            Assert.Equal(after.Spectrum.Total, after.Spectrum[bands[i]], 3);
        }
    }

    // The exposed view is not the private dictionary: a cast back to Dictionary cannot write around SetSignature.
    [Fact]
    public void TheVisibilityViewIsNotTheWritableDictionary()
    {
        var r = Build(Armament.None, 0f, null);
        var view = r.Ship.VisibilitySources;
        Assert.False(view is Dictionary<object, Signature>);
        Assert.True(ReferenceEquals(view, r.Ship.VisibilitySources), "one view object per entity"); // not Assert.Same: its failure message formats the entity graph and aborts the test host
        Assert.Throws<NotSupportedException>(() => ((IDictionary<object, Signature>) view)[r.Ship] = new Signature(Spectrum.Band(SpectralBand.ThermalLow, 1f), null, null));
    }

    // ---- APlumeKeepsTheLargerBurn ----

    [Fact]
    public void APlumeKeepsTheLargerBurn()
    {
        var r = Build(Armament.None, 0f, Drive(10));
        var thruster = Single<Thruster>(r.Ship);
        thruster.Item.UpdatePerformance();

        Burn(r, 1f);
        var full = Of(r.Ship, thruster).Spectrum.Total;
        Burn(r, .5f);
        Assert.Equal(full, Of(r.Ship, thruster).Spectrum.Total, 3);
        Assert.True(full > 1f, "fixture: the full burn lit the plume");
    }

    [Fact]
    public void APlumeRisesToALargerBurn()
    {
        var r = Build(Armament.None, 0f, Drive(10));
        var thruster = Single<Thruster>(r.Ship);
        thruster.Item.UpdatePerformance();

        Burn(r, .5f);
        var half = Of(r.Ship, thruster).Spectrum.Total;
        Burn(r, 1f);
        var full = Of(r.Ship, thruster).Spectrum.Total;
        Assert.True(full > half && half > 0f, $"half {half}, full {full}");
    }

    // ---- The persisted field ----

    private static MessagePackSerializerOptions Options => CultDocumentMessagePackSerialization.OptionsFor(typeof(ZonePack).Assembly);

    // Key 3 is retired (Nil), and Spectrum sits at Key 4 of VisibilityData (union 22): the golden bytes, not a round trip against itself.
    [Fact]
    public void TheSpectrumIsKey4OfUnion22()
    {
        var spec = new Spectrum(1f, 2f, 3f, 4f, 5f, 6f, 7f);
        var data = new VisibilityData { Visibility = Constant(1f), VisibilityDecay = Constant(2f), Spectrum = spec };
        var bytes = MessagePackSerializer.Serialize<BehaviorData>(data, Options);

        var reader = new MessagePackReader(bytes);
        Assert.Equal(2, reader.ReadArrayHeader());
        Assert.Equal(22, reader.ReadInt32());
        Assert.Equal(38, reader.ReadArrayHeader());
        reader.Skip(); // Group
        Assert.Equal(1f, MessagePackSerializer.Deserialize<PerformanceStat>(ref reader, Options).Min);
        Assert.Equal(2f, MessagePackSerializer.Deserialize<PerformanceStat>(ref reader, Options).Min);
        Assert.True(reader.TryReadNil(), "Key(3) must remain retired as Nil");
        Assert.Equal(spec, MessagePackSerializer.Deserialize<Spectrum>(ref reader, Options));
    }

    // Append-only: a record written before Spectrum existed (three slots) reads as ThermalLow.
    [Fact]
    public void ARecordWithoutTheSpectrumReadsAsThermalLow()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(2);
        writer.Write(22);
        writer.WriteArrayHeader(3);
        writer.Write(0);
        writer.Flush();
        MessagePackSerializer.Serialize(buffer, Constant(7f), Options);
        MessagePackSerializer.Serialize(buffer, Constant(0f), Options);

        var data = Assert.IsType<VisibilityData>(MessagePackSerializer.Deserialize<BehaviorData>(buffer.WrittenMemory, Options));
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalLow, 1f), data.Spectrum);
        Assert.Equal(7f, data.Visibility.Min);
    }

    // Persisted ordinals: reordering the enum would silently re-label every authored Spectrum band.
    [Fact]
    public void TheSpectralBandOrdinalsAreFixed()
    {
        Assert.Equal(0, (int) SpectralBand.ThermalLow);
        Assert.Equal(1, (int) SpectralBand.ThermalHigh);
        Assert.Equal(2, (int) SpectralBand.Reflected);
        Assert.Equal(3, (int) SpectralBand.Plume);
        Assert.Equal(4, (int) SpectralBand.Flash);
        Assert.Equal(5, (int) SpectralBand.Core);
        Assert.Equal(6, (int) SpectralBand.Bio);
        Assert.Equal(7, Enum.GetValues(typeof(SpectralBand)).Length);
    }

    [Fact]
    public void TheSpectrumIsTheJsonPropertySpectrum()
    {
        var spec = new Spectrum(1f, 2f, 3f, 4f, 5f, 6f, 7f);
        var json = JObject.Parse(JsonConvert.SerializeObject(new VisibilityData { Spectrum = spec }));
        var s = Assert.IsType<JObject>(json["spectrum"]);
        Assert.Equal(1f, (float) s["thermalLow"]);
        Assert.Equal(2f, (float) s["thermalHigh"]);
        Assert.Equal(3f, (float) s["reflected"]);
        Assert.Equal(4f, (float) s["plume"]);
        Assert.Equal(5f, (float) s["flash"]);
        Assert.Equal(6f, (float) s["core"]);
        Assert.Equal(7f, (float) s["bio"]);
    }

    // Through the real catalog store: authored spectra come back from a reopened file, the unauthored one ThermalLow.
    [Fact]
    public void AnAuthoredSpectrumSurvivesTheCatalogFile()
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".cc");
        var plume = new Spectrum(0f, 1f, 0f, 3f, 0f, 0f, 0f);
        using (var cache = AetheriaStores.Open(path, catalogWritable: true))
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(Gear("Plume", new VisibilityData { Visibility = Constant(1), Spectrum = plume }));
            cache.Upsert(Gear("Plain", new VisibilityData { Visibility = Constant(1) }));
            cache.FlushAsync().Wait();
        }

        using var reopened = AetheriaStores.Open(path, catalogWritable: true);
        VisibilityData Read(string name) => Assert.IsType<VisibilityData>(reopened.GetByName<GearData>(name).Behaviors.Single());
        Assert.Equal(plume, Read("Plume").Spectrum);
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalLow, 1f), Read("Plain").Spectrum);
    }

    [Fact]
    public void JsonDeserializationClampsNegativeAndNonFiniteBandsBeforeVisibilityExecute()
    {
        var negAndFlash = JsonConvert.DeserializeObject<Spectrum>("{\"thermalLow\":-5,\"flash\":10}");
        Assert.Equal(0f, negAndFlash.ThermalLow);
        Assert.Equal(0, BitConverter.SingleToInt32Bits(negAndFlash.ThermalLow));
        Assert.Equal(0f, negAndFlash.ThermalHigh);
        Assert.Equal(0f, negAndFlash.Reflected);
        Assert.Equal(0f, negAndFlash.Plume);
        Assert.Equal(10f, negAndFlash.Flash);
        Assert.Equal(0f, negAndFlash.Core);
        Assert.Equal(0f, negAndFlash.Bio);
        Assert.Equal(10f, negAndFlash.Total);

        var nonFinite = JsonConvert.DeserializeObject<Spectrum>(
            "{\"thermalLow\":\"NaN\",\"thermalHigh\":\"Infinity\",\"reflected\":\"-Infinity\",\"plume\":-0.0,\"flash\":-1.5,\"core\":2.5,\"bio\":0}");
        Assert.Equal(new Spectrum(0f, 0f, 0f, 0f, 0f, 2.5f, 0f), nonFinite);
        Assert.Equal(2.5f, nonFinite.Total);

        var data = JsonConvert.DeserializeObject<VisibilityData>(
            "{\"visibility\":{\"min\":10,\"max\":10},\"spectrum\":{\"thermalLow\":-5,\"flash\":10}}");
        Assert.Equal(Spectrum.Band(SpectralBand.Flash, 10f), data.Spectrum);

        var r = Build(Armament.None, 0f, null, data);
        Assert.Equal(10f, r.Ship.Visibility, 3);
        Assert.Equal(Spectrum.Band(SpectralBand.Flash, 10f), r.Ship.TotalSpectrum);
    }

    private interface ITestInspectorDrawer { }

    [CultInspectorDrawer(typeof(Spectrum))]
    private sealed class TestSpectrumDrawer : ITestInspectorDrawer { }

    [Fact]
    public void VisibilityDataSpectrumIsEditableInStudio()
    {
        var model = CultCacheMessagePack.CreateInspectorModel(TestCatalog.Registry());
        var spectrumMember = Assert.Single(model.MembersOf(typeof(VisibilityData)), m => m.Name == nameof(VisibilityData.Spectrum));
        Assert.False(spectrumMember.IsReadOnly);
        Assert.True(spectrumMember.IsAssignable);
        Assert.Equal(typeof(Spectrum), spectrumMember.ValueType);

        // Spectrum's own readonly fields stay non-assignable in CultInspectorModel, so Studio requires a
        // [CultInspectorDrawer(typeof(Spectrum))] drawer to edit all 7 bands via new Spectrum(...) instead of
        // falling back to DrawNested's DisabledScope(true).
        Assert.All(model.MembersOf(typeof(Spectrum)), band => Assert.True(band.IsReadOnly));

        var claims = new CultInspectorDrawerClaims(new[] { typeof(TestSpectrumDrawer) }, typeof(ITestInspectorDrawer));
        var claim = claims.Resolve(typeof(Spectrum), spectrumMember.Member);
        Assert.Null(claim.Conflict);
        Assert.Equal(typeof(TestSpectrumDrawer), claim.Drawer);

        var drawersPath = Path.Combine(RunStartTests.FindRepoRoot(), "Assets", "Scripts", "Editor", "CultCacheDrawers.cs");
        var drawersSource = File.ReadAllText(drawersPath);
        Assert.Matches(
            new Regex(@"(?m)^\s*\[CultInspectorDrawer\(typeof\(Spectrum\)\)\]\s*\r?\n\s*public\s+sealed\s+class\s+\w+\s*:\s*ICultInspectorDrawer\b"),
            drawersSource);
        Assert.Contains("new Spectrum(", drawersSource);
        foreach (var band in new[] { "ThermalLow", "ThermalHigh", "Reflected", "Plume", "Flash", "Core", "Bio" })
            Assert.Contains("." + band, drawersSource);

        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".cc");
        using var cache = AetheriaStores.Open(path, catalogWritable: true);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var key = cache.Upsert(Gear("Beacon", new VisibilityData { Visibility = Constant(5f) })).Key;
        cache.FlushAsync().Wait();

        var stored = cache.AllStoredDocuments.Single(d => d.Key.Equals(key));
        var edit = model.BeginEdit(stored);
        var visData = Assert.IsType<VisibilityData>(((GearData) edit.Document).Behaviors.Single());
        var edited = new Spectrum(-2f, 1.5f, 2.5f, 3.5f, 4.5f, 5.5f, 6.5f);
        spectrumMember.SetValue(visData, edited);
        Assert.True(edit.Commit(cache, out var error), error);

        var persisted = Assert.IsType<VisibilityData>(cache.GetByName<GearData>("Beacon").Behaviors.Single());
        Assert.Equal(new Spectrum(0f, 1.5f, 2.5f, 3.5f, 4.5f, 5.5f, 6.5f), persisted.Spectrum);
    }
}
