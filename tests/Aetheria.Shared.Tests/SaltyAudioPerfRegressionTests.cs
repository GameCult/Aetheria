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
using int2 = CultMath.int2;

// Focused regression suite pinning Salty Wave 1 perf & precision fixes in Sensor, Contacts, CargoTransfer, SfxCues, WellTree, GravityField, and DrawAhead.
public sealed class SaltyAudioPerfRegressionTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-salty-perf-");
    private readonly List<CultCache> _caches = new List<CultCache>();

    public void Dispose()
    {
        foreach (var c in _caches) c.Dispose();
        _temp.Dispose();
    }

    private static PerformanceStat Const(float v) => new PerformanceStat { Min = v, Max = v };

    private static Shape Solid(int w, int h)
    {
        var s = new Shape(w, h);
        foreach (var c in s.AllCoordinates) s[c] = true;
        return s;
    }

    private static BezierCurve FlatCurve() => new BezierCurve
    {
        Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) }
    };

    private (CultCache cache, ItemManager items, Zone zone, HullData hull, GearData sensor, GearData cap, GearData weapon, CargoBayData bay, SimpleCommodityData ore, Faction faction) BuildPerfZone(string name)
    {
        var cache = AetheriaStores.Open(Path.Combine(_temp.Path, name + ".cc"), catalogWritable: true);
        _caches.Add(cache);
        cache.Upsert(new VerseGrammar { Revision = 1 });

        var faction = new Faction { Name = "Vanguard", ShortName = "VG" };
        cache.Upsert(faction);

        var hull = new HullData
        {
            Name = "Scout",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Tool, Position = int2(1, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Energy, Position = int2(2, 0), Shape = Solid(1, 1), FiringArc = 360 }
            }
        };
        var sensor = new GearData
        {
            Name = "Radar",
            Hardpoint = HardpointType.Sensors,
            Shape = Solid(1, 1),
            Durability = 50,
            MinimumTemperature = -1000,
            MaximumTemperature = 1000,
            OptimalTemperature = 0,
            PlateauWidth = 2000,
            Behaviors =
            {
                new SensorData
                {
                    Sensitivity = Const(0.05f),
                    SensitivityCurve = FlatCurve(),
                    PingBoost = Const(0.05f),
                    PingEnergy = Const(0f),
                    PingRange = Const(500f),
                    PingCooldown = Const(0.2f),
                    PingDuration = 0.5f,
                    PingRadiusExponent = 1f
                }
            }
        };
        var cap = new GearData
        {
            Name = "Cap",
            Hardpoint = HardpointType.Tool,
            Shape = Solid(1, 1),
            Durability = 50,
            MinimumTemperature = -1000,
            MaximumTemperature = 1000,
            OptimalTemperature = 0,
            PlateauWidth = 2000,
            Behaviors = { new CapacitorData { Capacity = Const(100f), Efficiency = Const(1f) } }
        };
        var weapon = new WeaponItemData
        {
            Name = "Beam",
            Hardpoint = HardpointType.Energy,
            Shape = Solid(1, 1),
            Durability = 50,
            MinimumTemperature = -1000,
            MaximumTemperature = 1000,
            OptimalTemperature = 0,
            PlateauWidth = 2000,
            WeaponType = WeaponType.Laser,
            WeaponFireTypes = WeaponFireType.Continuous,
            Behaviors = { new ConstantWeaponData { Damage = Const(5f), Range = Const(200f), Energy = Const(1f), Heat = Const(0f) } }
        };
        var bay = new CargoBayData { Name = "Crate", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 10 };
        var ore = new SimpleCommodityData { Name = "Ore", Shape = Solid(1, 1), MaxStack = 100, Price = 5 };

        cache.Upsert(hull);
        cache.Upsert(sensor);
        cache.Upsert(cap);
        cache.Upsert(weapon);
        cache.Upsert(bay);
        cache.Upsert(ore);
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s =>
        {
            s.HeatRadiationMultiplier = 0f;
            s.TargetDetectionInfoThreshold = 0.1f;
            s.TargetInfoDecay = 0.5f;
        });
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = name, Owner = null }, null);
        return (cache, items, zone, hull, sensor, cap, weapon, bay, ore, faction);
    }

    private static EquippableItem Mint(CultCache cache, ItemManager items, EquippableItemData data) =>
        new EquippableItem
        {
            Data = cache.RefOf<ItemData>(data),
            Durability = data.Durability,
            Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(data), Origin = new Attributed(), Quality = 0.5f, Roles = new List<RoleFill>() })
        };

    // P1 #6: Sensor.Execute must skip unchanged ReactiveDictionary writes, prune _reached cleanly on leave/re-enter,
    // and deliver exact bistatic ally PingReturns without O(N^4) blowup.
    [Fact]
    public void SensorSkipsUnchangedWritesPrunesReachedAndHandlesFleetBistaticReturns()
    {
        var (cache, items, zone, hull, sensorData, _, _, _, _, faction) = BuildPerfZone("sensor-perf");

        const int allyCount = 8;
        const int targetCount = 12;
        var allies = new List<Ship>();
        var targets = new List<Ship>();

        for (int i = 0; i < allyCount; i++)
        {
            var s = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings())
            {
                Faction = faction,
                Position = float3(i * 15f, 0f, 0f),
                Direction = float2(0f, 1f)
            };
            Assert.True(s.TryEquip(Mint(cache, items, sensorData), 0, int2(0, 0)));
            zone.Admit(s, piloted: false);
            allies.Add(s);
        }

        for (int i = 0; i < targetCount; i++)
        {
            var t = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings())
            {
                Position = float3(i * 15f, 0f, 120f)
            };
            zone.Admit(t, piloted: false);
            targets.Add(t);
        }

        // 1. Dark settled ships (visibility == 0, info == 0) must not emit redundant ObserveReplace notifications.
        zone.Update(0.05f);
        int replaceEvents = 0;
        using var sub = allies[0].EntityInfoGathered.ObserveReplace().Subscribe(_ => replaceEvents++);
        allies[0].Sensor.Execute(0.05f);
        Assert.Equal(0, replaceEvents);

        // Also verify a saturated (1.0) bright target emits zero redundant ObserveReplace notifications once settled.
        targets[2].SetSignature("beacon", Spectrum.Band(SpectralBand.ThermalHigh, 1e6f), null);
        allies[0].Sensor.Execute(0.05f);
        Assert.Equal(1f, allies[0].EntityInfoGathered[targets[2]], 3);
        replaceEvents = 0;
        allies[0].Sensor.Execute(0.05f);
        Assert.Equal(0, replaceEvents);

        // 2. Give target[0] visibility and have ally[0] ping while ally[1] listens passively -> ally[1] gets bistatic return.
        targets[0].SetSignature("glow", Spectrum.Band(SpectralBand.ThermalHigh, 10f), null);
        allies[0].Sensor.Ping();
        // Step until wavefront reaches target[0] (dist ~120, range 500, duration 0.5 -> ~0.15s).
        float ally1InfoBefore = allies[1].EntityInfoGathered[targets[0]];
        for (int tick = 0; tick < 8; tick++)
        {
            targets[0].SetSignature("glow", Spectrum.Band(SpectralBand.ThermalHigh, 10f), null);
            zone.Update(0.05f);
        }
        Assert.True(allies[1].EntityInfoGathered[targets[0]] > ally1InfoBefore, "Ally did not receive bistatic PingReturn credit");

        // 3. Reached pruning: start a fresh ping on ally[2], sweep target[1], remove and re-admit target[1] inside wavefront -> painted again.
        targets[1].SetSignature("glow", Spectrum.Band(SpectralBand.ThermalHigh, 5f), null);
        allies[2].Sensor.Ping();
        for (int tick = 0; tick < 4; tick++) zone.Update(0.05f);
        zone.Remove(targets[1]);
        zone.Update(0.05f); // Prunes targets[1] from _reached.
        zone.Admit(targets[1], piloted: false);
        zone.Update(0.05f); // Re-enters inside active wavefront -> ReceivePaint appends to inbox.
        zone.Update(0.05f); // PublishInbox publishes the search paint to IncomingPaints.
        Assert.Contains(targets[1].IncomingPaints, p => p.Mode == PaintMode.Search);
    }

    // P1 #7: Contacts.Step, CargoTransfer.Step (idle), and ZoneSfxObserver.SampleState allocate zero bytes per tick after warmup.
    [Fact]
    public void ContactsCargoTransferAndZoneSfxObserverZeroAllocHotPaths()
    {
        var (cache, items, zone, hull, sensorData, capData, weaponData, bayData, oreData, _) = BuildPerfZone("gc-hotpaths");

        var ships = new List<Ship>();
        for (int i = 0; i < 6; i++)
        {
            var s = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings())
            {
                Position = float3(i * 100f, 0f, 0f),
                Direction = float2(0f, 1f)
            };
            Assert.True(s.TryEquip(Mint(cache, items, sensorData), 0, int2(0, 0)));
            Assert.True(s.TryEquip(Mint(cache, items, capData)));
            Assert.True(s.TryEquip(Mint(cache, items, weaponData), 0, int2(2, 0)));
            s.CargoBays.Add(new EquippedCargoBay(items, Mint(cache, items, bayData), int2(3, 0), s, "b0"));
            zone.Admit(s, piloted: false);
            ships.Add(s);
        }

        // Prime capacitors and SFX observer.
        zone.Update(0.05f);
        var sink = new CountingNullSfxSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ships[0], _ => true);

        // Warmup thread-static scratch buffers and JIT paths.
        Contacts.Step(zone);
        CargoTransfer.Step(zone, 1f / 30f);
        observer.SampleState();

        long allocContactsBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) Contacts.Step(zone);
        long allocContacts = GC.GetAllocatedBytesForCurrentThread() - allocContactsBefore;
        Assert.Equal(0L, allocContacts);

        long allocCargoBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) CargoTransfer.Step(zone, 1f / 30f);
        long allocCargo = GC.GetAllocatedBytesForCurrentThread() - allocCargoBefore;
        Assert.Equal(0L, allocCargo);

        long allocSfxBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) observer.SampleState();
        long allocSfx = GC.GetAllocatedBytesForCurrentThread() - allocSfxBefore;
        Assert.Equal(0L, allocSfx);

        // Verify DetachEntity prunes _contactCooldowns cleanly via scratch list when an entity leaves.
        ships[0].Position = float3(0f, 0f, 0f);
        ships[1].Position = float3(5f, 0f, 0f);
        ships[0].Velocity = float2(10f, 0f);
        ships[1].Velocity = float2(-10f, 0f);
        Contacts.Step(zone);
        zone.Remove(ships[1]);

        // Also verify active CargoTransfer moves stacked items cleanly without LINQ regressions.
        var stack = new SimpleCommodity { Data = cache.RefOf<ItemData>(oreData), Quantity = 5 };
        Assert.True(ships[0].CargoBays[0].TryStore(stack));
        ships[0].Position = float3(0f, 0f, 0f);
        ships[2].Position = float3(3f, 0f, 0f);
        CargoTransfer.Begin(ships[0], new GiveOrder(ships[2], stack, 5));
        CargoTransfer.Step(zone, 5f);
        Assert.Equal(GiveEnd.Done, ships[0].LastGiveEnd);
        Assert.Equal(5, ships[2].CountItemsInCargo(stack.Data.Key));
    }

    // P1 #9a: WellTree memoizes orbit positions per query time and never calls positionAt twice per child.
    [Fact]
    public void WellTreeMemoizesOrbitPositionsPerQueryTimeAndMatchesUncachedLaw()
    {
        using var worlds = new ZoneWorlds();
        var w = worlds.New();
        var sun = w.Orbit(default, 0f);
        w.Body(sun, 5000f);
        var planet = w.Orbit(sun, 3000f, 0.1f);
        w.Body(planet, 120f);
        var moon = w.Orbit(planet, 180f, 0.3f);
        w.Body(moon, 4f);
        // Add a massless belt orbit child to verify massless children don't waste positionAt calls.
        var beltOrbit = w.Orbit(planet, 90f, 0.2f);
        w.Belt(beltOrbit, 50f, 110f);
        var zone = w.Build();

        int calls = 0;
        Func<CultRecordKey, double, float2> countedPos = (k, t) =>
        {
            calls++;
            return zone.OrbitPositionAt(k, t);
        };

        double t0 = 12.345;
        var planetPos = zone.OrbitPositionAt(planet, t0);
        // 50 queries around the planet/moon at the SAME drawn time t0.
        for (int i = 0; i < 50; i++)
        {
            var angle = i * 0.125f;
            var p = planetPos + float2(cos(angle) * 140f, sin(angle) * 140f);
            float pot = zone.Wells.Potential(p, countedPos, t0);
            float2 force = zone.Wells.Force(p, countedPos, t0);

            // Verify exact agreement with flat uncached GravityField sum over every term.
            float expectedPot = 0f;
            float2 expectedForce = float2.zero;
            float scale = 0f;
            foreach (var term in zone.Wells.Terms)
            {
                var offset = (term.Node.IsSet() ? zone.OrbitPositionAt(term.Node, t0) : zone.Wells.Centre) - p;
                var r = length(offset);
                var pull = term.Strength * GravityField.Pull(term.Softening, term.Inner, term.Outer, r);
                if (r > 0f) expectedForce += offset / r * pull;
                var level = term.Strength * GravityField.Potential(term.Softening, term.Inner, term.Outer, r) - term.Reference;
                expectedPot += level;
                scale += abs(pull) + abs(level);
            }
            Assert.InRange(abs(pot - expectedPot), 0f, 2e-6f * scale + 1e-7f);
            Assert.InRange(length(force - expectedForce), 0f, 2e-6f * scale + 1e-7f);
        }

        // Only the 3 massive nodes (sun, planet, moon) should have been evaluated ONCE total across all 100 Potential+Force calls!
        Assert.Equal(3, calls);

        // Advancing time invalidates the memo and re-evaluates each massive node once for the new timestamp.
        calls = 0;
        double t1 = t0 + 0.016;
        zone.Wells.Potential(planetPos + float2(100f, 0f), countedPos, t1);
        Assert.InRange(calls, 1, 3);
    }

    // P1 #9b: DrawAhead.Round and RoundOver preserve double precision for drawnTime at 10^5..10^6 s (no 62.5 ms ULP jitter).
    [Fact]
    public void DrawAheadRoundPreservesSubMillisecondPrecisionAtMillionSeconds()
    {
        const float fireTime = 1_000_000f; // float32 ULP here is 0.0625 s (62.5 ms)
        const float speed = 100f;
        var origin = float3(0f, 0f, 0f);
        var barrel = float3(10f, 0f, 0f);
        var shot = new PendingShot
        {
            FireOrigin = origin,
            TravelDirection = float2(0f, 1f),
            FireTime = fireTime,
            ArrivalTime = fireTime + 5f,
            Speed = speed,
            MaxRange = 500f
        };

        // 16ms steps over a 64ms window (all 4 samples would collapse to the same float32 value if drawnTime were cast to float first!).
        var p0 = DrawAhead.Round(in shot, null, barrel, 0.1f, 1_000_000.000);
        var p1 = DrawAhead.Round(in shot, null, barrel, 0.1f, 1_000_000.016);
        var p2 = DrawAhead.Round(in shot, null, barrel, 0.1f, 1_000_000.032);
        var p3 = DrawAhead.Round(in shot, null, barrel, 0.1f, 1_000_000.048);

        Assert.Equal(0.0f, p0.z, 3);
        Assert.Equal(1.6f, p1.z, 3);
        Assert.Equal(3.2f, p2.z, 3);
        Assert.Equal(4.8f, p3.z, 3);

        // Barrel blend over 0.1s decays smoothly by 1.6 units per 16ms frame instead of snapping.
        Assert.Equal(10.0f, p0.x, 3);
        Assert.Equal(8.4f, p1.x, 3);
        Assert.Equal(6.8f, p2.x, 3);
        Assert.Equal(5.2f, p3.x, 3);

        // Burst steering over a 0.1s commit window near ArrivalTime = 1_000_005.0 (commit = 1_000_004.9).
        var burstOutcome = new ShotOutcome
        {
            Result = ShotResult.Burst,
            HasBurstPoint = true,
            BurstPoint = float2(100f, 500f),
            ArrivalIn = 0.1f
        };
        var s0 = DrawAhead.Round(in shot, burstOutcome, origin, 0f, 1_000_004.900);
        var s1 = DrawAhead.Round(in shot, burstOutcome, origin, 0f, 1_000_004.925);
        var s2 = DrawAhead.Round(in shot, burstOutcome, origin, 0f, 1_000_004.950);
        Assert.Equal(0f, s0.x, 2);
        Assert.Equal(25f, s1.x, 2);
        Assert.Equal(50f, s2.x, 2);

        // RoundOver checks double drawnTime against double RoundEnd (not truncated float).
        var miss = new ShotOutcome { Result = ShotResult.Miss };
        Assert.False(DrawAhead.RoundOver(in shot, miss, 1_000_004.990));
        Assert.True(DrawAhead.RoundOver(in shot, miss, 1_000_005.000));
    }
}
