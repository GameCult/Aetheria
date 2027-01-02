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

        // RoundOver(shot, miss, RoundEnd(shot, Miss)) must ALWAYS be true even for non-dyadic durations where nearest-float rounds down,
        // while still preserving sub-millisecond double precision at 10^6 s.
        foreach (var (ft, range, spd) in new[] { (0.05f, 1000f, 20f), (0f, 1000f, 30f), (1_000_000f, 8f, 100f), (100_000f, 17f, 33f) })
        {
            var nonDyadic = new PendingShot
            {
                FireOrigin = origin,
                TravelDirection = float2(0f, 1f),
                FireTime = ft,
                ArrivalTime = ft,
                Speed = spd,
                MaxRange = range
            };
            float roundEnd = DrawAhead.RoundEnd(in nonDyadic, ShotResult.Miss);
            Assert.True(DrawAhead.RoundOver(in nonDyadic, miss, roundEnd),
                $"RoundOver returned false at RoundEnd={roundEnd} for FireTime={ft}, MaxRange={range}, Speed={spd}");
        }

        // Verify sub-millisecond precision at 10^6 s with non-dyadic 0.08 s duration (not quantized to 62.5 ms float32 steps).
        var shortHighTime = new PendingShot
        {
            FireOrigin = origin,
            TravelDirection = float2(0f, 1f),
            FireTime = 1_000_000f,
            ArrivalTime = 1_000_000f,
            Speed = 100f,
            MaxRange = 8f
        };
        Assert.False(DrawAhead.RoundOver(in shortHighTime, miss, 1_000_000.070));
        Assert.True(DrawAhead.RoundOver(in shortHighTime, miss, 1_000_000.080));
    }

    // Soul P1 regression: same-thread reentrant Contacts.Step and CargoTransfer.Step triggered from synchronous UniRx OnNext
    // callbacks must never corrupt outer scratch lists (no ArgumentOutOfRangeException, no silently dropped givers).
    [Fact]
    public void ContactsStepAndCargoTransferStepAreSafeUnderSameThreadReentrancy()
    {
        var (cacheA, itemsA, zoneA, hullA, _, _, _, bayA, oreA, _) = BuildPerfZone("reenter-a");
        var (cacheB, itemsB, zoneB, hullB, _, _, _, bayB, oreB, _) = BuildPerfZone("reenter-b");

        // 1. Contacts.Step reentrancy: 3 colliding ships in zoneA; first Contacted.OnNext re-enters Contacts.Step(zoneB).
        var a0 = new Ship(itemsA, zoneA, Mint(cacheA, itemsA, hullA), new EntitySettings()) { Position = float3(0f, 0f, 0f), Velocity = float2(10f, 0f) };
        var a1 = new Ship(itemsA, zoneA, Mint(cacheA, itemsA, hullA), new EntitySettings()) { Position = float3(4f, 0f, 0f), Velocity = float2(-10f, 0f) };
        var a2 = new Ship(itemsA, zoneA, Mint(cacheA, itemsA, hullA), new EntitySettings()) { Position = float3(8f, 0f, 0f), Velocity = float2(-10f, 0f) };
        zoneA.Admit(a0, piloted: false);
        zoneA.Admit(a1, piloted: false);
        zoneA.Admit(a2, piloted: false);

        var b0 = new Ship(itemsB, zoneB, Mint(cacheB, itemsB, hullB), new EntitySettings()) { Position = float3(0f, 0f, 0f), Velocity = float2(10f, 0f) };
        var b1 = new Ship(itemsB, zoneB, Mint(cacheB, itemsB, hullB), new EntitySettings()) { Position = float3(4f, 0f, 0f), Velocity = float2(-10f, 0f) };
        zoneB.Admit(b0, piloted: false);
        zoneB.Admit(b1, piloted: false);

        int outerContacts = 0;
        int innerContacts = 0;
        bool reenteredContacts = false;
        using var subBContact = zoneB.Contacted.Subscribe(_ => innerContacts++);
        using var subAContact = zoneA.Contacted.Subscribe(_ =>
        {
            outerContacts++;
            if (!reenteredContacts)
            {
                reenteredContacts = true;
                Contacts.Step(zoneB);
            }
        });

        Contacts.Step(zoneA);
        Assert.True(reenteredContacts);
        Assert.True(outerContacts >= 2, $"Expected outer zoneA contacts across 3 colliding ships without crash/drop, got {outerContacts}");
        Assert.Equal(1, innerContacts);

        // 2. CargoTransfer.Step reentrancy: 2 active givers (g0, g1) in zoneA; first CargoTransferred.OnNext re-enters CargoTransfer.Step(zoneB).
        Ship MakeCarrier(CultCache cache, ItemManager items, Zone zone, HullData hull, CargoBayData bayData, float x)
        {
            var ship = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings()) { Position = float3(x, 0f, 0f) };
            ship.CargoBays.Add(new EquippedCargoBay(items, Mint(cache, items, bayData), int2(3, 0), ship, "b0"));
            zone.Admit(ship, piloted: false);
            return ship;
        }

        var g0 = MakeCarrier(cacheA, itemsA, zoneA, hullA, bayA, 100f);
        var r0 = MakeCarrier(cacheA, itemsA, zoneA, hullA, bayA, 103f);
        var g1 = MakeCarrier(cacheA, itemsA, zoneA, hullA, bayA, 200f);
        var r1 = MakeCarrier(cacheA, itemsA, zoneA, hullA, bayA, 203f);

        var ore0 = new SimpleCommodity { Data = cacheA.RefOf<ItemData>(oreA), Quantity = 4 };
        var ore1 = new SimpleCommodity { Data = cacheA.RefOf<ItemData>(oreA), Quantity = 4 };
        Assert.True(g0.CargoBays[0].TryStore(ore0));
        Assert.True(g1.CargoBays[0].TryStore(ore1));
        CargoTransfer.Begin(g0, new GiveOrder(r0, ore0, 4));
        CargoTransfer.Begin(g1, new GiveOrder(r1, ore1, 4));

        var bg0 = MakeCarrier(cacheB, itemsB, zoneB, hullB, bayB, 100f);
        var br0 = MakeCarrier(cacheB, itemsB, zoneB, hullB, bayB, 103f);
        var bore = new SimpleCommodity { Data = cacheB.RefOf<ItemData>(oreB), Quantity = 3 };
        Assert.True(bg0.CargoBays[0].TryStore(bore));
        CargoTransfer.Begin(bg0, new GiveOrder(br0, bore, 3));

        bool reenteredCargo = false;
        using var subACargo = zoneA.CargoTransferred.Subscribe(_ =>
        {
            if (!reenteredCargo)
            {
                reenteredCargo = true;
                CargoTransfer.Step(zoneB, 5f);
            }
        });

        CargoTransfer.Step(zoneA, 5f);
        Assert.True(reenteredCargo);
        Assert.Equal(GiveEnd.Done, g0.LastGiveEnd);
        Assert.Equal(GiveEnd.Done, g1.LastGiveEnd); // Must NOT be silently dropped when inner Step(zoneB) ran!
        Assert.Equal(GiveEnd.Done, bg0.LastGiveEnd);
        Assert.Equal(4, r0.CountItemsInCargo(ore0.Data.Key));
        Assert.Equal(4, r1.CountItemsInCargo(ore1.Data.Key));
        Assert.Equal(3, br0.CountItemsInCargo(bore.Data.Key));
    }

    // Salty Wave 2 P1 #5: ZoneSfxObserver must zero continuous flight/beam/tractor state immediately on station docking,
    // pause, and ship death/removal, keep returning zero across repeated 30 Hz SampleState() calls while docked/paused/dead,
    // and resume cleanly on undock/unpause without allocating.
    [Fact]
    public void ZoneSfxObserverZeroesContinuousFlightOnStationDockPauseAndDeathWithoutAlloc()
    {
        var (cache, items, zone, hull, sensorData, capData, weaponData, _, _, faction) = BuildPerfZone("sfx-dock-pause");

        var dockBayData = new DockingBayData
        {
            Name = "Bay",
            Shape = Solid(2, 2),
            InteriorShape = Solid(6, 6),
            Durability = 50,
            MinimumTemperature = -1000,
            MaximumTemperature = 1000,
            OptimalTemperature = 0,
            PlateauWidth = 2000
        };
        var pickupData = new GearData
        {
            Name = "Tractor",
            Hardpoint = HardpointType.Tool,
            Shape = Solid(1, 1),
            Durability = 50,
            MinimumTemperature = -1000,
            MaximumTemperature = 1000,
            OptimalTemperature = 0,
            PlateauWidth = 2000,
            Behaviors =
            {
                new PickupData
                {
                    Range = Const(100f),
                    BeamRadius = Const(10f),
                    GrabPower = Const(0.5f),
                    ExtendTime = Const(0.2f),
                    EnvelopTime = Const(0.2f),
                    PullTime = Const(0.5f),
                    SpinRate = Const(10f)
                }
            }
        };
        var dockShipHull = new HullData
        {
            Name = "DockScout",
            HullType = HullType.Ship,
            Shape = Solid(5, 5),
            Durability = 100,
            Mass = 1000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Tool, Position = int2(1, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Energy, Position = int2(2, 0), Shape = Solid(1, 1), FiringArc = 360 },
                new HardpointData { Type = HardpointType.Tool, Position = int2(3, 0), Shape = Solid(1, 1) }
            }
        };
        var stationHull = new HullData
        {
            Name = "DockStation",
            HullType = HullType.Station,
            Shape = Solid(6, 6),
            Durability = 500,
            Mass = 10000
        };
        cache.Upsert(dockBayData);
        cache.Upsert(pickupData);
        cache.Upsert(dockShipHull);
        cache.Upsert(stationHull);
        cache.FlushAsync().Wait();

        var ship = new Ship(items, zone, Mint(cache, items, dockShipHull), new EntitySettings())
        {
            Faction = faction,
            Position = float3(0f, 0f, 0f),
            Direction = float2(0f, 1f)
        };
        Assert.True(ship.TryEquip(Mint(cache, items, sensorData), 0, int2(0, 0)));
        Assert.True(ship.TryEquip(Mint(cache, items, capData)));
        Assert.True(ship.TryEquip(Mint(cache, items, pickupData)));
        Assert.True(ship.TryEquip(Mint(cache, items, weaponData), 0, int2(2, 0)));

        var station = new OrbitalEntity(items, zone, Mint(cache, items, stationHull), default, new EntitySettings())
        {
            Faction = faction,
            Position = float3(20f, 0f, 0f)
        };
        station.DockingBays.Add(new EquippedDockingBay(items, Mint(cache, items, dockBayData), int2(1, 1), station, "d0"));

        zone.Admit(ship, piloted: false);
        zone.Admit(station, piloted: false);

        var sink = new CountingNullSfxSink();
        using var observer = new ZoneSfxObserver(zone, sink, () => ship, _ => true);

        // Engage thrust, turn, and tractor power.
        ship.Command.Movement = float2(0f, 1f);
        ship.Command.Turn = TurnCommand.OfRate(0.8f);
        ship.Command.Tractor = 1f;
        for (int i = 0; i < 4; i++) zone.Update(0.05f);

        var activeState = observer.SampleState();
        Assert.True(activeState.ThrustIntensity > 0.9f);
        Assert.True(activeState.RcsIntensity > 0.7f);
        Assert.True(activeState.TractorActive);

        // 1. Station docking while Movement/Turn/Tractor remain non-zero on Ship -> MUST immediately zero and STAY zero!
        var dockedBay = station.TryDock(ship);
        Assert.NotNull(dockedBay);
        Assert.Equal(0f, sink.LastFlightState.ThrustIntensity);
        Assert.Equal(0f, sink.LastFlightState.RcsIntensity);
        Assert.False(sink.LastFlightState.MiningActive);
        Assert.False(sink.LastFlightState.TractorActive);

        // Repeated 30 Hz SampleState() calls while docked (exact ActionGameManager behavior) must never resurrect stale thrust/RCS/tractor!
        for (int i = 0; i < 10; i++)
        {
            var dockedState = observer.SampleState();
            Assert.Equal(0f, dockedState.ThrustIntensity);
            Assert.Equal(0f, dockedState.RcsIntensity);
            Assert.Equal(0f, dockedState.WormholeWarp);
            Assert.False(dockedState.MiningActive);
            Assert.False(dockedState.TractorActive);
        }

        // Undock and re-engage -> flight audio resumes cleanly.
        Assert.True(station.TryUndock(ship));
        ship.Command.Movement = float2(0f, 1f);
        ship.Command.Turn = TurnCommand.OfRate(0.6f);
        zone.Update(0.05f);
        var undockedState = observer.SampleState();
        Assert.True(undockedState.ThrustIntensity > 0.9f);
        Assert.True(undockedState.RcsIntensity > 0.5f);

        // 2. Explicit Pause -> immediately zeroes and stays zero across SampleState() calls, then resumes on unpause.
        observer.SetPaused(true);
        Assert.True(observer.IsPaused);
        Assert.Equal(0f, sink.LastFlightState.ThrustIntensity);
        Assert.Equal(0f, sink.LastFlightState.RcsIntensity);
        Assert.Equal(0f, observer.SampleState().ThrustIntensity);

        observer.SetPaused(false);
        Assert.False(observer.IsPaused);
        Assert.True(observer.SampleState().ThrustIntensity > 0.9f);

        // 3. Zero-alloc hot-path check still holds with active flight listener guard.
        observer.SampleState();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) observer.SampleState();
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

        // 4. Death / zone removal -> immediately zeroes and stays zero.
        zone.Remove(ship);
        ship.Deactivate();
        Assert.Equal(0f, sink.LastFlightState.ThrustIntensity);
        Assert.Equal(0f, observer.SampleState().ThrustIntensity);
    }
}
