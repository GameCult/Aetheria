/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Newtonsoft.Json;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class SpectrumProfilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aetheria-spectrum-profiles-" + Guid.NewGuid().ToString("N"));
    private readonly List<CultCache> _caches = new List<CultCache>();

    public SpectrumProfilesTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var c in _caches) c.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static PerformanceStat Const(float v) => new PerformanceStat { Min = v, Max = v };

    private static MessagePackSerializerOptions Options => CultDocumentMessagePackSerialization.OptionsFor(typeof(ZonePack).Assembly);

    private static GameplaySettings Settings(float visibilityDecay = 100f, float heatRadiationMultiplier = 0f) => new GameplaySettings
    {
        DefaultEntitySettings = new EntitySettings(),
        Tiers = new[] { new RarityTier { Name = "Common", Quality = .5f, Color = new float3(1, 1, 1) } },
        QualityPriceModifier = new ExponentialLerp(),
        TargetDetectionInfoThreshold = .1f,
        TargetGearInfoThreshold = .8f,
        TargetInfoDecay = .5f,
        VisibilityDecay = visibilityDecay,
        BearingMemory = 2f,
        FiringArc = 170,
        CommitHorizon = .5f,
        SchematicCellSize = 2f,
        UnaidedAccuracy = .05f,
        UnaidedTracking = 10f,
        UnaidedPrecision = 1000f,
        AgentMinHitProbability = 0f,
        BeamResolveInterval = .1f,
        HeatRadiationMultiplier = heatRadiationMultiplier,
        HeatRadiationExponent = 1f,
    };

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var c in shape.AllCoordinates) shape[c] = true;
        return shape;
    }

    private static GearData Tool(string name, params BehaviorData[] behaviors) => new GearData
    {
        Name = name,
        Hardpoint = HardpointType.Tool,
        Shape = new Shape(),
        Durability = 10,
        MinimumTemperature = -1000,
        MaximumTemperature = 1000,
        OptimalTemperature = 0,
        PlateauWidth = 2000,
        Behaviors = behaviors.ToList(),
    };

    private static GearData SensorEye(string name, float sensitivity) => new GearData
    {
        Name = name,
        Hardpoint = HardpointType.Sensors,
        Shape = new Shape(),
        Durability = 1,
        MinimumTemperature = -1000,
        MaximumTemperature = 1000,
        OptimalTemperature = 0,
        PlateauWidth = 2000,
        Behaviors =
        {
            new SensorData
            {
                Sensitivity = Const(sensitivity),
                SensitivityCurve = new BezierCurve { Keys = new[] { float4(0, 1, 0, 0), float4(1, 1, 0, 0) } },
                PingBoost = Const(.0001f),
                PingEnergy = Const(0),
                PingRange = Const(300),
                PingCooldown = Const(4),
            }
        }
    };

    private static void AssertSpectrumClose(Spectrum expected, Spectrum actual, int precision = 4)
    {
        Assert.Equal(expected.ThermalLow, actual.ThermalLow, precision);
        Assert.Equal(expected.ThermalHigh, actual.ThermalHigh, precision);
        Assert.Equal(expected.Reflected, actual.Reflected, precision);
        Assert.Equal(expected.Plume, actual.Plume, precision);
        Assert.Equal(expected.Flash, actual.Flash, precision);
        Assert.Equal(expected.Core, actual.Core, precision);
        Assert.Equal(expected.Bio, actual.Bio, precision);
    }

    private (Zone Zone, ItemManager Items, CultCache Cache) CreateZone(
        Action<CultCache> author,
        GameplaySettings settings = null,
        bool withSun = false)
    {
        var runPath = withSun ? Path.Combine(_root, Guid.NewGuid().ToString("N") + ".run") : null;
        var cache = AetheriaStores.Open(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".cc"), runPath: runPath, catalogWritable: true);
        _caches.Add(cache);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        author(cache);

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
        for (var i = 1; i <= 100; i++) ledger.Lots[i] = new Lot { Origin = new Attributed(), Quality = 1f };
        var items = new ItemManager(1u, cache, ledger, settings ?? Settings(), _ => { });
        var zone = new Zone(items, planetSettings, pack, new GalaxyZone { Name = "SpectrumZone", Owner = null }, null);
        return (zone, items, cache);
    }

    [Fact]
    public void ShapeOrNormalizesOrFallsBack()
    {
        var raw = new Spectrum(1f, 3f, 0f, 0f, 2f, 4f, 0f);
        var shaped = raw.ShapeOr(SpectralBand.Bio);
        Assert.Equal(1f, shaped.Total, 5);
        AssertSpectrumClose(new Spectrum(.1f, .3f, 0f, 0f, .2f, .4f, 0f), shaped);

        foreach (SpectralBand band in Enum.GetValues(typeof(SpectralBand)))
        {
            var fallback = Spectrum.Zero.ShapeOr(band);
            Assert.Equal(Spectrum.Band(band, 1f), fallback);
            Assert.Equal(1f, fallback.Total, 5);
        }

        // Finite positive bands whose sum overflows float Total to +Infinity still normalize cleanly instead of returning Zero.
        var overflow = new Spectrum(float.MaxValue, float.MaxValue, 0f, 0f, 0f, 0f, 0f);
        Assert.True(float.IsInfinity(overflow.Total));
        var overflowShaped = overflow.ShapeOr(SpectralBand.Core);
        Assert.Equal(1f, overflowShaped.Total, 5);
        AssertSpectrumClose(new Spectrum(.5f, .5f, 0f, 0f, 0f, 0f, 0f), overflowShaped);
    }

    [Fact]
    public void ReactorEmitsCoreAndThermalWithoutGrantingReveal()
    {
        var reactorShape = new Spectrum(0.35f, 0.15f, 0f, 0f, 0f, 0.50f, 0f);
        var (zone, items, _) = CreateZone(cache =>
        {
            cache.Upsert(new HullData
            {
                Name = "Hull", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 1000000, Mass = 1000,
                Hardpoints = { new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() } },
            });
            cache.Upsert(Tool("Reactor", new ReactorData
            {
                Charge = Const(100),
                Efficiency = Const(1),
                OverloadEfficiency = Const(1),
                ThrottlingFactor = Const(2),
                Visibility = Const(10),
                Spectrum = reactorShape,
            }));
            cache.Upsert(Tool("Load", new EnergyDrawData { EnergyDraw = Const(100), PerSecond = true }));
            cache.Upsert(SensorEye("Eye", sensitivity: 2f));
            cache.Upsert(Tool("Scanner", new ScannerData
            {
                Range = Const(200f),
                ScanTime = Const(1f),
            }));
        });

        var lot = 1;
        EquippableItem Make(string name) => new EquippableItem
        {
            Data = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<ItemData>(name)),
            Durability = 10,
            Lot = lot++,
        };

        var subject = new Ship(items, zone, Make("Hull"), new EntitySettings()) { Faction = new Faction { Name = "Subject" } };
        var reactorItem = Make("Reactor");
        Assert.True(subject.TryFindSpace(reactorItem, out var rAt));
        Assert.True(subject.TryEquip(reactorItem, rAt));
        var equippedReactor = subject.Equipment.Single(e => e.EquippableItem == reactorItem);
        var loadItem = Make("Load");
        Assert.True(subject.TryFindSpace(loadItem, out var lAt));
        Assert.True(subject.TryEquip(loadItem, lAt));
        zone.Admit(subject, piloted: false);
        subject.Position = float3(0, 0, 50);

        var observer = new Ship(items, zone, Make("Hull"), new EntitySettings()) { Faction = new Faction { Name = "Observer" } };
        Assert.True(observer.TryEquip(Make("Eye"), new int2(0, 0)));
        Assert.True(observer.TryFindSpace(Make("Scanner"), out var sAt));
        Assert.True(observer.TryEquip(Make("Scanner"), sAt));
        zone.Admit(observer, piloted: false);
        observer.Position = float3.zero;

        // Several ticks grow passive track info well above threshold without entering the reactor in RevealsOf.
        for (var i = 0; i < 30; i++) zone.Update(.1f);

        var reactorBehavior = subject.GetBehavior<Reactor>();
        Assert.True(subject.VisibilitySources.TryGetValue(reactorBehavior, out var sig));
        Assert.Null(sig.Item);
        AssertSpectrumClose(reactorShape * 10f, sig.Spectrum);
        AssertSpectrumClose(reactorShape * 10f, subject.TotalSpectrum);
        Assert.Equal(10f, subject.Visibility, 3);

        var contact = observer.ContactOf(subject);
        Assert.True(contact.Tracked);
        Assert.True(contact.Info > items.GameplaySettings.TargetDetectionInfoThreshold);
        Assert.Empty(observer.RevealsOf(subject));
        Assert.False(FireControl.IsRevealed(observer, equippedReactor));

        // Active Scanner.Execute reveals the reactor item and enables FireControl.IsRevealed.
        observer.SetTarget(new TargetRef(subject));
        for (var i = 0; i < 15; i++) zone.Update(.1f);

        var scanReveal = Assert.Single(observer.RevealsOf(subject), r => r.Item == equippedReactor);
        Assert.Equal(RevealKind.Scan, scanReveal.Kind);
        Assert.True(FireControl.IsRevealed(observer, equippedReactor));
    }

    [Fact]
    public void ReactorScalesWithHeatLoadAndStaysSilentWhenUnauthoredOrDisabled()
    {
        var reactorShape = new Spectrum(0.15f, 0.10f, 0f, 0f, 0f, 0.75f, 0f);
        var (zone, items, _) = CreateZone(cache =>
        {
            cache.Upsert(new HullData
            {
                Name = "Hull", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 1000000, Mass = 1000,
            });
            cache.Upsert(Tool("AuthoredReactor", new ReactorData
            {
                Charge = Const(100),
                Efficiency = Const(1),
                OverloadEfficiency = Const(.5f),
                ThrottlingFactor = Const(2),
                Visibility = Const(10),
                Spectrum = reactorShape,
            }));
            cache.Upsert(Tool("DarkReactor", new ReactorData
            {
                Charge = Const(100),
                Efficiency = Const(1),
                OverloadEfficiency = Const(1),
                ThrottlingFactor = Const(2),
            }));
            cache.Upsert(Tool("Draw100", new EnergyDrawData { EnergyDraw = Const(100), PerSecond = true }));
            cache.Upsert(Tool("Draw200", new EnergyDrawData { EnergyDraw = Const(200), PerSecond = true }));
        }, Settings(visibilityDecay: 2f));

        var lot = 1;
        EquippableItem Make(string name) => new EquippableItem
        {
            Data = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<ItemData>(name)),
            Durability = 10,
            Lot = lot++,
        };

        Ship MakeShip(string reactorName, string drawName = null)
        {
            var ship = new Ship(items, zone, Make("Hull"), new EntitySettings()) { Faction = new Faction { Name = "F" + lot } };
            var r = Make(reactorName);
            Assert.True(ship.TryFindSpace(r, out var rAt));
            Assert.True(ship.TryEquip(r, rAt));
            if (drawName != null)
            {
                var d = Make(drawName);
                Assert.True(ship.TryFindSpace(d, out var dAt));
                Assert.True(ship.TryEquip(d, dAt));
            }
            zone.Admit(ship, piloted: false);
            return ship;
        }

        // Exact match (share == 0): loadScale == 1 -> vis = 10
        var matched = MakeShip("AuthoredReactor", "Draw100");
        // Idle / surplus (share < 0): charge=10, share=-10, Reactor.Execute heat = 10 - (-10)*(1 - 0.5) = 15 -> loadScale = 1.5 -> vis = 15
        var throttled = MakeShip("AuthoredReactor");
        // Overloaded (share > 0): charge=10, share=+10, heat=10 + 10/0.5 = 30 -> loadScale = 3 -> vis = 30
        var overloaded = MakeShip("AuthoredReactor", "Draw200");
        // Unauthored Visibility=0: emits nothing
        var dark = MakeShip("DarkReactor", "Draw100");

        zone.Update(.1f);

        AssertSpectrumClose(reactorShape * 10f, matched.VisibilitySources[matched.GetBehavior<Reactor>()].Spectrum);
        AssertSpectrumClose(reactorShape * 15f, throttled.VisibilitySources[throttled.GetBehavior<Reactor>()].Spectrum);
        AssertSpectrumClose(reactorShape * 30f, overloaded.VisibilitySources[overloaded.GetBehavior<Reactor>()].Spectrum);
        Assert.False(dark.VisibilitySources.ContainsKey(dark.GetBehavior<Reactor>()));
        Assert.Equal(0f, dark.Visibility);

        // Disabling the reactor stops Execute and lets _visibilitySources decay below 0.1f.
        var matchedReactor = matched.Equipment.Single(e => e.Behaviors.Any(b => b is Reactor));
        matchedReactor.Enabled.Value = false;
        for (var i = 0; i < 20; i++) zone.Update(.25f);
        Assert.True(matched.Visibility < .1f, $"expected decayed Visibility < 0.1, got {matched.Visibility}");
        Assert.False(matched.VisibilitySources.ContainsKey(matched.GetBehavior<Reactor>()));
    }

    [Fact]
    public void MixedBandWeaponSuppressorThinsOnlyFlash()
    {
        var weaponShape = new Spectrum(0f, 0.20f, 0f, 0.10f, 0.70f, 0f, 0f);
        var cellShape = Solid(1, 1);
        var (zone, items, _) = CreateZone(cache =>
        {
            cache.Upsert(new HullData
            {
                Name = "Hull", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 1000000, Mass = 1000,
                Hardpoints = { new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() } },
            });
            cache.Upsert(Tool("Reactor", new ReactorData { Charge = Const(1000), Efficiency = Const(1), OverloadEfficiency = Const(1), ThrottlingFactor = Const(2) }));
            cache.Upsert(Tool("Targeting", new TargetingSystemData { Accuracy = Const(1), Resolution = Const(1000f), Precision = Const(1000f), Tracking = Const(1000000f) }));
            cache.Upsert(new WeaponItemData
            {
                Name = "MixedGun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
                MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
                Fuse = WeaponFuse.Proximity, BlastRadius = 30f,
                Behaviors =
                {
                    new InstantWeaponData
                    {
                        Damage = Const(100), Range = Const(40), MinRange = Const(0), Velocity = Const(0),
                        Spread = Const(0), DamageSpread = Const(0), Penetration = Const(0),
                        Energy = Const(0), Heat = Const(0), Visibility = Const(100),
                        MagazineSize = 5, Count = Const(1), BurstTime = Const(0), Cooldown = Const(1),
                        Spectrum = weaponShape,
                    }
                }
            });
            cache.Upsert(new GearData
            {
                Name = "Suppressor", Hardpoint = HardpointType.Tool, Shape = cellShape, Durability = 10,
                MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
                Behaviors = { new LaunchSuppressorData { Factor = Const(.1f), HeatPerUnit = Const(2f), RatedTemperature = Const(400f) } }
            });
        }, Settings(visibilityDecay: 0f));

        var lot = 1;
        EquippableItem Make(string name) => new EquippableItem
        {
            Data = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<ItemData>(name)),
            Durability = 10,
            Lot = lot++,
        };

        var ship = new Ship(items, zone, Make("Hull"), new EntitySettings());
        var gunItem = Make("MixedGun");
        Assert.True(ship.TryEquip(gunItem, new int2(0, 0)));
        var supItem = Make("Suppressor");
        Assert.True(ship.TryFindSpace(supItem, out var supAt));
        Assert.True(ship.TryEquip(supItem, supAt));
        var supCell = ship.Equipment.Single(e => e.EquippableItem == supItem).InsetShape.Coordinates.Single();
        foreach (var n in new[] { "Targeting", "Reactor" })
        {
            var item = Make(n);
            Assert.True(ship.TryFindSpace(item, out var at));
            Assert.True(ship.TryEquip(item, at));
        }
        zone.Admit(ship, piloted: false);
        zone.Update(1f);

        var tempBefore = ship.Temperature[supCell.x, supCell.y];
        var gun = ship.GetBehavior<InstantWeapon>();
        var capacitor = (InputCapacitor) typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(gun);
        capacitor.AddCharge(1000f);
        ship.SetTarget(TargetRef.None);
        gun.Activate();
        gun.Deactivate();
        zone.Update(.1f);

        // Unsuppressed: TH=20, Plume=10, Flash=70. Factor=0.1 scales Flash to 7 (63 removed).
        var expected = new Spectrum(0f, 20f, 0f, 10f, 7f, 0f, 0f);
        AssertSpectrumClose(expected, ship.VisibilitySources[gun].Spectrum, 3);
        AssertSpectrumClose(expected, ship.TotalSpectrum, 3);

        // Heat paid only for removed Flash energy: (70 - 7) * 2 = 126 heat on suppressor's own cell.
        var expectedTempDelta = (63f * 2f) / ship.ThermalMass[supCell.x, supCell.y];
        var actualTempDelta = ship.Temperature[supCell.x, supCell.y] - tempBefore;
        Assert.InRange(actualTempDelta, expectedTempDelta * .98f, expectedTempDelta * 1.02f);
    }

    [Fact]
    public void EmittersUseAuthoredProfilesAndPreserveAmplitude()
    {
        var gunShape = new Spectrum(0.05f, 0.15f, 0f, 0.05f, 0.75f, 0f, 0f);
        var beamShape = new Spectrum(0f, 0.20f, 0.10f, 0f, 0.70f, 0f, 0f);
        var thrusterShape = new Spectrum(0.10f, 0.20f, 0f, 0.70f, 0f, 0f, 0f);
        var radiatorShape = new Spectrum(0.40f, 0.60f, 0f, 0f, 0f, 0f, 0f);
        var reflectorShape = new Spectrum(0f, 0f, 0.80f, 0f, 0.20f, 0f, 0f);
        var hullShape = new Spectrum(0.75f, 0.05f, 0.20f, 0f, 0f, 0f, 0f);

        var (zone, items, _) = CreateZone(cache =>
        {
            cache.Upsert(new HullData
            {
                Name = "Hull", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 1000000, Mass = 1000,
                Spectrum = hullShape,
                Hardpoints =
                {
                    new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() },
                    new HardpointData { Type = HardpointType.Sensors, Position = new int2(1, 0), Shape = new Shape() },
                },
            });
            cache.Upsert(Tool("Reactor", new ReactorData { Charge = Const(1000), Efficiency = Const(1), OverloadEfficiency = Const(1), ThrottlingFactor = Const(2) }));
            cache.Upsert(Tool("Targeting", new TargetingSystemData { Accuracy = Const(1), Resolution = Const(1000f), Precision = Const(1000f), Tracking = Const(1000000f) }));
            cache.Upsert(new WeaponItemData
            {
                Name = "Gun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
                MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
                Fuse = WeaponFuse.Proximity, BlastRadius = 30f,
                Behaviors =
                {
                    new InstantWeaponData
                    {
                        Damage = Const(100), Range = Const(40), MinRange = Const(0), Velocity = Const(0),
                        Spread = Const(0), DamageSpread = Const(0), Penetration = Const(0),
                        Energy = Const(0), Heat = Const(0), Visibility = Const(20),
                        MagazineSize = 5, Count = Const(1), BurstTime = Const(0), Cooldown = Const(1),
                        Spectrum = gunShape,
                    }
                }
            });
            cache.Upsert(new WeaponItemData
            {
                Name = "Beam", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
                MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
                Fuse = WeaponFuse.Proximity, BlastRadius = 30f,
                Behaviors =
                {
                    new ConstantWeaponData
                    {
                        Damage = Const(100), Range = Const(40), MinRange = Const(0), Velocity = Const(0),
                        Spread = Const(0), DamageSpread = Const(0), Penetration = Const(0),
                        Energy = Const(0), Heat = Const(0), Visibility = Const(12),
                        MagazineSize = 0, Spectrum = beamShape,
                    }
                }
            });
            cache.Upsert(Tool("Thruster", new ThrusterData
            {
                Thrust = Const(10), Visibility = Const(16), Heat = Const(0), EnergyUsage = Const(0), Slew = Const(1),
                Spectrum = thrusterShape,
            }));
            cache.Upsert(Tool("Radiator", new RadiatorData
            {
                Emissivity = Const(2), PumpedHeat = Const(0), TemperatureFloor = 0, WasteHeat = Const(0), EnergyUsage = Const(0), ThermalMass = Const(1000),
                Spectrum = radiatorShape,
            }));
            cache.Upsert(Tool("Reflector", new ReflectorData
            {
                CrossSection = Const(5),
                Spectrum = reflectorShape,
            }));
        }, Settings(visibilityDecay: 0f, heatRadiationMultiplier: 1e-4f), withSun: true);

        var lot = 1;
        EquippableItem Make(string name) => new EquippableItem
        {
            Data = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<ItemData>(name)),
            Durability = 10,
            Lot = lot++,
        };

        var ship = new Ship(items, zone, Make("Hull"), new EntitySettings());
        Assert.True(ship.TryEquip(Make("Gun"), new int2(0, 0)));
        Assert.True(ship.TryEquip(Make("Beam"), new int2(1, 0)));
        Assert.True(ship.TryEquip(Make("Thruster"), new int2(2, 1)));
        foreach (var n in new[] { "Targeting", "Reactor", "Radiator", "Reflector" })
        {
            var item = Make(n);
            Assert.True(ship.TryFindSpace(item, out var at));
            Assert.True(ship.TryEquip(item, at));
        }
        zone.Admit(ship, piloted: false);
        ship.Position = float3(100, 0, 0);
        zone.Update(.1f);

        var gun = ship.GetBehavior<InstantWeapon>();
        var capacitor = (InputCapacitor) typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(gun);
        capacitor.AddCharge(1000f);
        var beam = ship.GetBehavior<ConstantWeapon>();
        var thruster = ship.GetBehavior<Thruster>();
        var radiator = ship.GetBehavior<Radiator>();
        var reflector = ship.GetBehavior<Reflector>();

        ship.SetTarget(TargetRef.None);
        gun.Activate();
        gun.Deactivate();
        beam.Activate();
        ship.MovementDirection = float2(0, -1f);
        zone.Update(.1f);
        beam.Deactivate();

        AssertSpectrumClose(gunShape * 20f, ship.VisibilitySources[gun].Spectrum, 3);
        Assert.Equal(20f, ship.VisibilitySources[gun].Spectrum.Total, 3);

        AssertSpectrumClose(beamShape * 12f, ship.VisibilitySources[beam].Spectrum, 3);
        Assert.Equal(12f, ship.VisibilitySources[beam].Spectrum.Total, 3);

        AssertSpectrumClose(thrusterShape * 16f, ship.VisibilitySources[thruster].Spectrum, 3);
        Assert.Equal(16f, ship.VisibilitySources[thruster].Spectrum.Total, 3);

        var radTotal = ship.VisibilitySources[radiator].Spectrum.Total;
        Assert.True(radTotal > 0f);
        AssertSpectrumClose(radiatorShape * radTotal, ship.VisibilitySources[radiator].Spectrum, 3);

        var expectedReflect = 5f * zone.GetLight(ship.Position.xz);
        Assert.True(expectedReflect > 0f);
        AssertSpectrumClose(reflectorShape * expectedReflect, ship.VisibilitySources[reflector].Spectrum, 3);
        Assert.Equal(expectedReflect, ship.VisibilitySources[reflector].Spectrum.Total, 3);

        var hullTotal = ship.VisibilitySources[ship].Spectrum.Total;
        Assert.True(hullTotal > 0f);
        Assert.Null(ship.VisibilitySources[ship].Item);
        AssertSpectrumClose(hullShape * hullTotal, ship.VisibilitySources[ship].Spectrum, 3);
    }

    [Fact]
    public void AllSixNewSpectrumFieldsClampJsonAndEditInStudio()
    {
        const string unclampedJson = "{\"spectrum\":{\"thermalLow\":-1,\"thermalHigh\":\"NaN\",\"reflected\":\"Infinity\",\"plume\":-0.0,\"flash\":4.5,\"core\":5.5,\"bio\":6.5}}";
        var clamped = new Spectrum(0f, 0f, 0f, 0f, 4.5f, 5.5f, 6.5f);

        Assert.Equal(clamped, JsonConvert.DeserializeObject<ReactorData>(unclampedJson).Spectrum);
        Assert.Equal(clamped, JsonConvert.DeserializeObject<InstantWeaponData>(unclampedJson).Spectrum);
        Assert.Equal(clamped, JsonConvert.DeserializeObject<ConstantWeaponData>(unclampedJson).Spectrum);
        Assert.Equal(clamped, JsonConvert.DeserializeObject<ThrusterData>(unclampedJson).Spectrum);
        Assert.Equal(clamped, JsonConvert.DeserializeObject<RadiatorData>(unclampedJson).Spectrum);
        Assert.Equal(clamped, JsonConvert.DeserializeObject<ReflectorData>(unclampedJson).Spectrum);
        Assert.Equal(clamped, JsonConvert.DeserializeObject<HullData>(unclampedJson).Spectrum);
        Assert.Equal(0, BitConverter.SingleToInt32Bits(JsonConvert.DeserializeObject<ReactorData>(unclampedJson).Spectrum.Plume));

        var model = CultCacheMessagePack.CreateInspectorModel(TestCatalog.Registry());
        var types = new[]
        {
            typeof(ReactorData),
            typeof(InstantWeaponData),
            typeof(ConstantWeaponData),
            typeof(ThrusterData),
            typeof(RadiatorData),
            typeof(ReflectorData),
            typeof(HullData),
        };

        foreach (var type in types)
        {
            var member = Assert.Single(model.MembersOf(type), m => m.Name == "Spectrum");
            Assert.False(member.IsReadOnly);
            Assert.True(member.IsAssignable);
            Assert.Equal(typeof(Spectrum), member.ValueType);
        }

        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".cc");
        CultRecordKey reactorKey, weaponKey, thrusterKey, radiatorKey, reflectorKey, hullKey;
        using (var cache = AetheriaStores.Open(path, catalogWritable: true))
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            reactorKey = cache.Upsert(Tool("R", new ReactorData())).Key;
            weaponKey = cache.Upsert(new WeaponItemData
            {
                Name = "W", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1,
                Behaviors = { new InstantWeaponData() }
            }).Key;
            thrusterKey = cache.Upsert(Tool("T", new ThrusterData())).Key;
            radiatorKey = cache.Upsert(Tool("Rad", new RadiatorData())).Key;
            reflectorKey = cache.Upsert(Tool("Ref", new ReflectorData())).Key;
            hullKey = cache.Upsert(new HullData { Name = "H", HullType = HullType.Ship, Shape = Solid(3, 3) }).Key;
            cache.FlushAsync().Wait();

            // Build a genuinely unclamped Spectrum (bypassing the constructor) so commit + store reload proves persistence clamping.
            object unclamped = default(Spectrum);
            typeof(Spectrum).GetField(nameof(Spectrum.ThermalLow)).SetValue(unclamped, -1f);
            typeof(Spectrum).GetField(nameof(Spectrum.ThermalHigh)).SetValue(unclamped, float.NaN);
            typeof(Spectrum).GetField(nameof(Spectrum.Reflected)).SetValue(unclamped, float.PositiveInfinity);
            typeof(Spectrum).GetField(nameof(Spectrum.Plume)).SetValue(unclamped, -0.0f);
            typeof(Spectrum).GetField(nameof(Spectrum.Flash)).SetValue(unclamped, 4.5f);
            typeof(Spectrum).GetField(nameof(Spectrum.Core)).SetValue(unclamped, 5.5f);
            typeof(Spectrum).GetField(nameof(Spectrum.Bio)).SetValue(unclamped, 6.5f);
            Assert.NotEqual(clamped, (Spectrum) unclamped);

            void EditAndCommit(CultRecordKey key, Type targetType, Func<object, object> unwrap)
            {
                var stored = cache.AllStoredDocuments.Single(d => d.Key.Equals(key));
                var edit = model.BeginEdit(stored);
                var target = unwrap(edit.Document);
                var member = model.MembersOf(targetType).Single(m => m.Name == "Spectrum");
                member.SetValue(target, unclamped);
                Assert.True(edit.Commit(cache, out var error), error);
            }

            EditAndCommit(reactorKey, typeof(ReactorData), d => ((GearData) d).Behaviors.Single());
            EditAndCommit(weaponKey, typeof(InstantWeaponData), d => ((WeaponItemData) d).Behaviors.Single());
            EditAndCommit(thrusterKey, typeof(ThrusterData), d => ((GearData) d).Behaviors.Single());
            EditAndCommit(radiatorKey, typeof(RadiatorData), d => ((GearData) d).Behaviors.Single());
            EditAndCommit(reflectorKey, typeof(ReflectorData), d => ((GearData) d).Behaviors.Single());
            EditAndCommit(hullKey, typeof(HullData), d => d);
            cache.FlushAsync().Wait();
        }

        using var reopened = AetheriaStores.Open(path, catalogWritable: false);
        Assert.Equal(clamped, reopened.Get<GearData>(reactorKey).Behaviors.OfType<ReactorData>().Single().Spectrum);
        Assert.Equal(clamped, reopened.Get<WeaponItemData>(weaponKey).Behaviors.OfType<InstantWeaponData>().Single().Spectrum);
        Assert.Equal(clamped, reopened.Get<GearData>(thrusterKey).Behaviors.OfType<ThrusterData>().Single().Spectrum);
        Assert.Equal(clamped, reopened.Get<GearData>(radiatorKey).Behaviors.OfType<RadiatorData>().Single().Spectrum);
        Assert.Equal(clamped, reopened.Get<GearData>(reflectorKey).Behaviors.OfType<ReflectorData>().Single().Spectrum);
        Assert.Equal(clamped, reopened.Get<HullData>(hullKey).Spectrum);
    }

    private static byte[] TruncateBehaviorArray(BehaviorData behavior, int keepCount)
    {
        var full = MessagePackSerializer.Serialize<BehaviorData>(behavior, Options);
        var reader = new MessagePackReader(full);
        Assert.Equal(2, reader.ReadArrayHeader());
        var unionId = reader.ReadInt32();
        var len = reader.ReadArrayHeader();
        Assert.True(len > keepCount);

        var outBuf = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(outBuf);
        writer.WriteArrayHeader(2);
        writer.Write(unionId);
        writer.WriteArrayHeader(keepCount);
        for (var i = 0; i < keepCount; i++)
            writer.WriteRaw(reader.ReadRaw());
        writer.Flush();
        return outBuf.WrittenSpan.ToArray();
    }

    private static byte[] TruncateTopLevelArray<T>(T value, int keepCount)
    {
        var full = MessagePackSerializer.Serialize(value, Options);
        var reader = new MessagePackReader(full);
        var len = reader.ReadArrayHeader();
        Assert.True(len > keepCount);

        var outBuf = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(outBuf);
        writer.WriteArrayHeader(keepCount);
        for (var i = 0; i < keepCount; i++)
            writer.WriteRaw(reader.ReadRaw());
        writer.Flush();
        return outBuf.WrittenSpan.ToArray();
    }

    private static byte[] NilBehaviorSlots(BehaviorData behavior, params int[] nilSlots)
    {
        var full = MessagePackSerializer.Serialize<BehaviorData>(behavior, Options);
        var reader = new MessagePackReader(full);
        Assert.Equal(2, reader.ReadArrayHeader());
        var unionId = reader.ReadInt32();
        var len = reader.ReadArrayHeader();
        var nilSet = new HashSet<int>(nilSlots);

        var outBuf = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(outBuf);
        writer.WriteArrayHeader(2);
        writer.Write(unionId);
        writer.WriteArrayHeader(len);
        for (var i = 0; i < len; i++)
        {
            var raw = reader.ReadRaw();
            if (nilSet.Contains(i)) writer.WriteNil();
            else writer.WriteRaw(raw);
        }
        writer.Flush();
        return outBuf.WrittenSpan.ToArray();
    }

    [Fact]
    public void LegacyRecordsMissingSpectrumFallbackToDefaultBand()
    {
        // Truncated arrays (older than the new keys) AND 38-element BehaviorData arrays padded with nil before Key(37) Id.
        var reactor = Assert.IsType<ReactorData>(MessagePackSerializer.Deserialize<BehaviorData>(
            TruncateBehaviorArray(new ReactorData { Charge = Const(42) }, 5), Options));
        Assert.Equal(0f, reactor.Visibility.Min);
        Assert.Equal(0f, reactor.Visibility.Max);
        Assert.Equal(Spectrum.Band(SpectralBand.Core, 1f), reactor.Spectrum);
        Assert.Equal(Spectrum.Band(SpectralBand.Core, 1f), reactor.Spectrum.ShapeOr(SpectralBand.Core));

        var reactorNil = Assert.IsType<ReactorData>(MessagePackSerializer.Deserialize<BehaviorData>(
            NilBehaviorSlots(new ReactorData { Charge = Const(42), Visibility = Const(9), Spectrum = Spectrum.Band(SpectralBand.Flash, 1f) }, 5, 6), Options));
        Assert.Null(reactorNil.Visibility);
        Assert.Equal(Spectrum.Band(SpectralBand.Core, 1f), reactorNil.Spectrum.ShapeOr(SpectralBand.Core));

        // Ticking a legacy ReactorData with Visibility == null must not throw and must remain silent.
        var (zone, items, _) = CreateZone(cache =>
        {
            cache.Upsert(new HullData { Name = "Hull", HullType = HullType.Ship, Shape = Solid(5, 5), Durability = 1000000, Mass = 1000 });
            cache.Upsert(Tool("NilVisReactor", reactorNil));
        });
        var ship = new Ship(items, zone, new EquippableItem
        {
            Data = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<HullData>("Hull")),
            Durability = 10,
            Lot = 1,
        }, new EntitySettings());
        var reactorItem = new EquippableItem
        {
            Data = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<GearData>("NilVisReactor")),
            Durability = 10,
            Lot = 2,
        };
        Assert.True(ship.TryFindSpace(reactorItem, out var rAt));
        Assert.True(ship.TryEquip(reactorItem, rAt));
        zone.Admit(ship, piloted: false);
        zone.Update(.1f);
        Assert.False(ship.VisibilitySources.ContainsKey(ship.GetBehavior<Reactor>()));
        Assert.Equal(0f, ship.Visibility);

        var instant = Assert.IsType<InstantWeaponData>(MessagePackSerializer.Deserialize<BehaviorData>(
            TruncateBehaviorArray(new InstantWeaponData { Damage = Const(15) }, 38), Options));
        Assert.Equal(15f, instant.Damage.Min);
        Assert.Equal(Spectrum.Band(SpectralBand.Flash, 1f), instant.Spectrum);
        Assert.Equal(Spectrum.Band(SpectralBand.Flash, 1f), instant.Spectrum.ShapeOr(SpectralBand.Flash));

        var constant = Assert.IsType<ConstantWeaponData>(MessagePackSerializer.Deserialize<BehaviorData>(
            TruncateBehaviorArray(new ConstantWeaponData { Damage = Const(25) }, 38), Options));
        Assert.Equal(25f, constant.Damage.Min);
        Assert.Equal(Spectrum.Band(SpectralBand.Flash, 1f), constant.Spectrum);

        var thruster = Assert.IsType<ThrusterData>(MessagePackSerializer.Deserialize<BehaviorData>(
            TruncateBehaviorArray(new ThrusterData { Thrust = Const(99) }, 7), Options));
        Assert.Equal(99f, thruster.Thrust.Min);
        Assert.Equal(Spectrum.Band(SpectralBand.Plume, 1f), thruster.Spectrum);
        var thrusterNil = Assert.IsType<ThrusterData>(MessagePackSerializer.Deserialize<BehaviorData>(
            NilBehaviorSlots(new ThrusterData { Thrust = Const(99), Spectrum = Spectrum.Band(SpectralBand.Flash, 1f) }, 7), Options));
        Assert.Equal(Spectrum.Band(SpectralBand.Plume, 1f), thrusterNil.Spectrum.ShapeOr(SpectralBand.Plume));

        var radiator = Assert.IsType<RadiatorData>(MessagePackSerializer.Deserialize<BehaviorData>(
            TruncateBehaviorArray(new RadiatorData { Emissivity = Const(2) }, 7), Options));
        Assert.Equal(2f, radiator.Emissivity.Min);
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalHigh, 1f), radiator.Spectrum);
        var radiatorNil = Assert.IsType<RadiatorData>(MessagePackSerializer.Deserialize<BehaviorData>(
            NilBehaviorSlots(new RadiatorData { Emissivity = Const(2), Spectrum = Spectrum.Band(SpectralBand.Flash, 1f) }, 7), Options));
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalHigh, 1f), radiatorNil.Spectrum.ShapeOr(SpectralBand.ThermalHigh));

        var reflector = Assert.IsType<ReflectorData>(MessagePackSerializer.Deserialize<BehaviorData>(
            TruncateBehaviorArray(new ReflectorData { CrossSection = Const(3) }, 2), Options));
        Assert.Equal(3f, reflector.CrossSection.Min);
        Assert.Equal(Spectrum.Band(SpectralBand.Reflected, 1f), reflector.Spectrum);
        var reflectorNil = Assert.IsType<ReflectorData>(MessagePackSerializer.Deserialize<BehaviorData>(
            NilBehaviorSlots(new ReflectorData { CrossSection = Const(3), Spectrum = Spectrum.Band(SpectralBand.Flash, 1f) }, 2), Options));
        Assert.Equal(Spectrum.Band(SpectralBand.Reflected, 1f), reflectorNil.Spectrum.ShapeOr(SpectralBand.Reflected));

        var hull = MessagePackSerializer.Deserialize<HullData>(
            TruncateTopLevelArray(new HullData { Name = "LegacyHull", HullType = HullType.Ship, Mass = 500 }, 35), Options);
        Assert.Equal("LegacyHull", hull.Name);
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalLow, 1f), hull.Spectrum);
        Assert.Equal(Spectrum.Band(SpectralBand.ThermalLow, 1f), hull.Spectrum.ShapeOr(SpectralBand.ThermalLow));
    }

    [Fact]
    public void ShippedCatalogHasDistinctProfilesAndReactorSeparation()
    {
        using var cache = RestoredHullsTests.OpenCatalog();
        var gears = cache.GetAll<GearData>().ToArray();
        var weapons = cache.GetAll<WeaponItemData>().ToArray();
        var hulls = cache.GetAll<HullData>().ToArray();

        Assert.Equal(10, SpectrumProfilesCatalog.Reactors.Length);
        Assert.Equal(7, SpectrumProfilesCatalog.Thrusters.Length);
        Assert.Equal(5, SpectrumProfilesCatalog.Radiators.Length);
        Assert.Equal(27, SpectrumProfilesCatalog.Weapons.Length);
        Assert.Equal(5, SpectrumProfilesCatalog.Hulls.Length);

        var allSpectra = new List<(string Name, Spectrum Spectrum)>();

        foreach (var row in SpectrumProfilesCatalog.Reactors)
        {
            var gear = Assert.Single(gears, g => g.Name == row.Name);
            var reactor = Assert.Single(gear.Behaviors.OfType<ReactorData>());
            Assert.True(reactor.Spectrum.HasEnergy, $"{row.Name} has no spectral energy");
            Assert.Equal(1f, reactor.Spectrum.Total, 4);
            Assert.Equal(row.Spectrum, reactor.Spectrum);
            Assert.Equal(row.Visibility, reactor.Visibility.Min);
            Assert.Equal(row.Visibility, reactor.Visibility.Max);
            Assert.True(reactor.Visibility.Terms == null || reactor.Visibility.Terms.Count == 0);
            allSpectra.Add((row.Name, reactor.Spectrum));
        }

        // 5 reactor families pairwise L1 >= 0.30
        var familyNames = new[]
        {
            "Compact Reactor",
            "Heavy Reactor",
            "High-Yield Reactor",
            "Ring Reactor",
            "Muon Fusion Reactor",
        };
        var families = familyNames.Select(n =>
            gears.Single(g => g.Name == n).Behaviors.OfType<ReactorData>().Single().Spectrum).ToArray();
        for (var i = 0; i < families.Length; i++)
            for (var j = i + 1; j < families.Length; j++)
            {
                double l1 = 0;
                foreach (SpectralBand band in Enum.GetValues(typeof(SpectralBand)))
                    l1 += Math.Abs((double) families[i][band] - families[j][band]);
                Assert.True(l1 >= 0.30 - 1e-6, $"Reactor pair {familyNames[i]} vs {familyNames[j]} L1={l1}");
            }

        foreach (var row in SpectrumProfilesCatalog.Thrusters)
        {
            var gear = Assert.Single(gears, g => g.Name == row.Name);
            var thruster = Assert.Single(gear.Behaviors.OfType<ThrusterData>());
            Assert.True(thruster.Spectrum.HasEnergy);
            Assert.Equal(1f, thruster.Spectrum.Total, 4);
            Assert.Equal(row.Spectrum, thruster.Spectrum);
            allSpectra.Add((row.Name, thruster.Spectrum));
        }

        foreach (var row in SpectrumProfilesCatalog.Radiators)
        {
            var gear = Assert.Single(gears, g => g.Name == row.Name);
            var radiator = Assert.Single(gear.Behaviors.OfType<RadiatorData>());
            Assert.True(radiator.Spectrum.HasEnergy);
            Assert.Equal(1f, radiator.Spectrum.Total, 4);
            Assert.Equal(row.Spectrum, radiator.Spectrum);
            allSpectra.Add((row.Name, radiator.Spectrum));
        }

        foreach (var row in SpectrumProfilesCatalog.Weapons)
        {
            var item = Assert.Single(weapons, w => w.Name == row.Name);
            var weapon = Assert.Single(item.Behaviors.OfType<WeaponData>());
            Assert.True(weapon.Spectrum.HasEnergy);
            Assert.Equal(1f, weapon.Spectrum.Total, 4);
            Assert.True(weapon.Spectrum.Flash >= 0.25f, $"{row.Name} Flash < 0.25");
            Assert.Equal(row.Spectrum, weapon.Spectrum);
            allSpectra.Add((row.Name, weapon.Spectrum));
        }

        foreach (var row in SpectrumProfilesCatalog.Hulls)
        {
            var hull = Assert.Single(hulls, h => h.Name == row.Name);
            Assert.True(hull.Spectrum.HasEnergy);
            Assert.Equal(1f, hull.Spectrum.Total, 4);
            Assert.Equal(row.Spectrum, hull.Spectrum);
            allSpectra.Add((row.Name, hull.Spectrum));
        }

        Assert.Equal(54, allSpectra.Count);
        foreach (var (name, spec) in allSpectra)
            Assert.Equal(0f, spec.Bio);
    }

    [Fact]
    public void SpectrumProfilesCommandIsIdempotentAndBytePreserving()
    {
        var scratchRoot = Path.Combine(_root, "scratch-catalog");
        Directory.CreateDirectory(Path.Combine(scratchRoot, "GameData"));
        var catalogPath = Path.Combine(scratchRoot, "GameData", "Aetheria.cc");
        File.Copy(Path.Combine(AetherDb.FindRoot(), "GameData", "Aetheria.cc"), catalogPath);

        var emitterKeys = new HashSet<CultRecordKey>();

        // Clear emitter Spectrum (and Reactor Visibility) on the scratch catalog.
        using (var db = AetherDb.OpenShipped(catalogWritable: true, root: scratchRoot))
        {
            var cache = db.Cache;
            var changed = new List<(EquippableItemData Doc, CultRecordKey Key)>();

            foreach (var row in SpectrumProfilesCatalog.Reactors)
            {
                var gear = cache.GetAll<GearData>().Single(g => g.Name == row.Name);
                var reactor = gear.Behaviors.OfType<ReactorData>().Single();
                reactor.Visibility = new PerformanceStat();
                reactor.Spectrum = Spectrum.Zero;
                var key = cache.RefOf(gear).Key;
                emitterKeys.Add(key);
                changed.Add((gear, key));
            }

            foreach (var row in SpectrumProfilesCatalog.Thrusters)
            {
                var gear = cache.GetAll<GearData>().Single(g => g.Name == row.Name);
                gear.Behaviors.OfType<ThrusterData>().Single().Spectrum = Spectrum.Zero;
                var key = cache.RefOf(gear).Key;
                emitterKeys.Add(key);
                changed.Add((gear, key));
            }

            foreach (var row in SpectrumProfilesCatalog.Radiators)
            {
                var gear = cache.GetAll<GearData>().Single(g => g.Name == row.Name);
                gear.Behaviors.OfType<RadiatorData>().Single().Spectrum = Spectrum.Zero;
                var key = cache.RefOf(gear).Key;
                emitterKeys.Add(key);
                changed.Add((gear, key));
            }

            foreach (var row in SpectrumProfilesCatalog.Weapons)
            {
                var weapon = cache.GetAll<WeaponItemData>().Single(w => w.Name == row.Name);
                weapon.Behaviors.OfType<WeaponData>().Single().Spectrum = Spectrum.Zero;
                var key = cache.RefOf(weapon).Key;
                emitterKeys.Add(key);
                changed.Add((weapon, key));
            }

            foreach (var row in SpectrumProfilesCatalog.Hulls)
            {
                var hull = cache.GetAll<HullData>().Single(h => h.Name == row.Name);
                hull.Spectrum = Spectrum.Zero;
                var key = cache.RefOf(hull).Key;
                emitterKeys.Add(key);
                changed.Add((hull, key));
            }

            Assert.Equal(54, emitterKeys.Count);
            cache.Commit(batch =>
            {
                batch.ExpectUnchanged();
                foreach (var (doc, key) in changed) batch.Upsert(doc.GetType(), doc, key);
            });
            cache.FlushAsync().Wait();
        }

        // Snapshot non-emitter stored payloads and whole-file bytes before dry run.
        var emitterKeyStrings = new HashSet<string>(emitterKeys.Select(k => k.Value), StringComparer.Ordinal);
        var beforeBytes = File.ReadAllBytes(catalogPath);
        var nonEmitterBytes = CultDocumentMessagePackSerialization.DeserializeSnapshot(beforeBytes).Records
            .Where(r => !emitterKeyStrings.Contains(r.Key))
            .ToDictionary(r => r.Key, r => r.Payload, StringComparer.Ordinal);

        // Dry run leaves bytes identical.
        using (var db = AetherDb.OpenShipped(catalogWritable: false, root: scratchRoot))
        {
            var output = new StringWriter();
            Assert.Equal(0, SpectrumProfilesCatalog.Run(db.Cache, apply: false, output));
            Assert.Contains("Dry run", output.ToString());
        }
        Assert.Equal(beforeBytes, File.ReadAllBytes(catalogPath));

        // Apply writes all 54 records leaving non-emitter records byte-identical.
        using (var db = AetherDb.OpenShipped(catalogWritable: true, root: scratchRoot))
        {
            var output = new StringWriter();
            Assert.Equal(0, SpectrumProfilesCatalog.Run(db.Cache, apply: true, output));
            Assert.Contains("Wrote 54 emitter records", output.ToString());
            db.Cache.FlushAsync().Wait();
        }

        var afterApplyBytes = File.ReadAllBytes(catalogPath);
        Assert.NotEqual(beforeBytes, afterApplyBytes);

        var afterRecords = CultDocumentMessagePackSerialization.DeserializeSnapshot(afterApplyBytes).Records
            .ToDictionary(r => r.Key, r => r.Payload, StringComparer.Ordinal);
        foreach (var (key, bytes) in nonEmitterBytes)
            Assert.True(bytes.AsSpan().SequenceEqual(afterRecords[key]), $"Non-emitter record {key} changed bytes");

        // Second apply writes 0 changes and leaves file bytes identical.
        using (var db = AetherDb.OpenShipped(catalogWritable: true, root: scratchRoot))
        {
            var output = new StringWriter();
            Assert.Equal(0, SpectrumProfilesCatalog.Run(db.Cache, apply: true, output));
            Assert.Contains("nothing to do", output.ToString());
            db.Cache.FlushAsync().Wait();
        }
        Assert.Equal(afterApplyBytes, File.ReadAllBytes(catalogPath));

        // IsFlat detection alone (with reactor.Spectrum already matching) must flag non-flat Visibility (Terms present or Min != Max).
        using (var db = AetherDb.OpenShipped(catalogWritable: true, root: scratchRoot))
        {
            var compact = db.Cache.GetAll<GearData>().Single(g => g.Name == "Compact Reactor");
            var reactor = compact.Behaviors.OfType<ReactorData>().Single();
            reactor.Visibility = new PerformanceStat
            {
                Min = 4f,
                Max = 4f,
                Terms = new List<StatTerm> { new StatTerm { Source = StatSource.Quality, Role = "core", Exponent = 1f } },
            };
            db.Cache.Commit(batch =>
            {
                batch.ExpectUnchanged();
                batch.Upsert(typeof(GearData), compact, db.Cache.RefOf(compact).Key);
            });
            db.Cache.FlushAsync().Wait();
        }
        using (var db = AetherDb.OpenShipped(catalogWritable: false, root: scratchRoot))
        {
            var output = new StringWriter();
            Assert.Equal(0, SpectrumProfilesCatalog.Run(db.Cache, apply: false, output));
            Assert.Contains("Compact Reactor", output.ToString());
            Assert.Contains("update 1 emitter records", output.ToString());
        }
        using (var db = AetherDb.OpenShipped(catalogWritable: true, root: scratchRoot))
        {
            var output = new StringWriter();
            Assert.Equal(0, SpectrumProfilesCatalog.Run(db.Cache, apply: true, output));
            Assert.Contains("Wrote 1 emitter records", output.ToString());
            db.Cache.FlushAsync().Wait();
            var restored = db.Cache.GetAll<GearData>().Single(g => g.Name == "Compact Reactor").Behaviors.OfType<ReactorData>().Single();
            Assert.Equal(4f, restored.Visibility.Min);
            Assert.Equal(4f, restored.Visibility.Max);
            Assert.Empty(restored.Visibility.Terms);
        }
    }
}
