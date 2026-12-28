/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using UniRx;
using Xunit;

// What a hauler remembers of its To station's door (aetheria-living-world, cut region-haul-legs fix batch; ruling hauler-remembers-what-it-saw,
// findings hauler-reads-to-bays-across-zones, return-and-mixed-hold-unpinned, pace-parity-is-one-crossing): a hauler acts on what it saw
// itself, dated and saved with it, and never reads another zone's bays.
public sealed class RegionLegsMemoryTests : RegionFixture
{
    private static void FillStock(OrbitalEntity station, CultRecordKey filler)
    {
        foreach (var bay in station.CargoBays.Where(bay => !(bay.Data is SiloData)))
            while (bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(filler), Quantity = 1 })) { }
    }

    private CultRecordKey FillerFor(OrbitalEntity station) =>
        _cache.GetAll<SimpleCommodityData>().Select(data => _cache.RefOf(data).Key).First(key => !StationWants.Consumed(station).Contains(key));

    private static HashSet<Zone> AllZones(Galaxy galaxy) => new HashSet<Zone>(galaxy.Zones.Select(zone => zone.Contents));

    // A hauler learns at the To door, carries what it saw home and gives it back: with the To's stock bays full it flies to To, tries the
    // door once (a visit that moves nothing and writes down the refusal), returns to From, and gives the load back to the output bays.
    [Fact]
    public void AHaulerLearnsAtTheDoorAndCarriesItHome()
    {
        var (galaxy, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Path.Length == 2);
        RegionClock.Advance(galaxy, (Zone) null, 1000);
        Stock(leg.From, leg.Good, 10);
        var before = Held(new[] { leg.From }, leg.Good);
        Assert.True(HaulRun.Call(leg.Hauler, leg.From));
        var carried = Held(new[] { leg.Hauler }, leg.Good);
        Assert.True(carried > 0);
        Assert.Equal(leg.To.OrbitData, HaulRun.Leg(leg.Hauler, leg.Order));
        FillStock(leg.To, FillerFor(leg.To));
        var visits = 0;
        leg.Hauler.Docked.Subscribe(station => { if (ReferenceEquals(station, leg.To)) visits++; });
        // First to the hop into From's zone, which is not advanced: the sight is read before the unload restarts its clock.
        var withoutFrom = AllZones(galaxy);
        withoutFrom.Remove(leg.FromZone.Contents);
        HaulRun.Fly(leg.Hauler, 6000, (Zone) null, withoutFrom);
        Assert.Equal(1, visits);
        Assert.Equal(0, Held(new[] { leg.To }, leg.Good));
        Assert.NotNull(leg.Hauler.HaulSeen);
        var written = Assert.Single(leg.Hauler.HaulSeen.Sights, refusal => refusal.Good.Key.Equals(leg.Good));
        Assert.Equal(leg.ToZone.Contents.ExactTime, written.At);
        Assert.Equal(1, written.Left);
        HaulRun.Fly(leg.Hauler, 6000, (Zone) null, AllZones(galaxy));
        Assert.Equal(0, Held(new[] { leg.Hauler }, leg.Good));
        Assert.Equal(before, Held(new[] { leg.From }, leg.Good));
        Assert.Same(leg.FromZone.Contents, leg.Hauler.Zone);
        Assert.Equal(leg.From.OrbitData, HaulRun.Leg(leg.Hauler, leg.Order));
    }

    // No decision of a hauler reads another zone's bays: with the hauler loaded at From, filling the To station's stock bays in another zone
    // changes neither its leg nor its waypoint nor what a call at From would do.
    [Fact]
    public void NoLegReadsAnotherZonesBays()
    {
        var (_, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Path.Length >= 2);
        Stock(leg.From, leg.Good, 10);
        Assert.True(HaulRun.Call(leg.Hauler, leg.From));
        Stock(leg.From, leg.Good, 10);
        var legBefore = HaulRun.Leg(leg.Hauler, leg.Order);
        var wayBefore = HaulRun.Waypoint(leg.Hauler, leg.Order);
        var canBefore = HaulRun.CanCall(leg.Hauler, leg.From, leg.Order);
        Assert.Equal(leg.To.OrbitData, legBefore);
        FillStock(leg.To, FillerFor(leg.To));
        Assert.Equal(legBefore, HaulRun.Leg(leg.Hauler, leg.Order));
        Assert.Equal(wayBefore, HaulRun.Waypoint(leg.Hauler, leg.Order));
        Assert.Equal(canBefore, HaulRun.CanCall(leg.Hauler, leg.From, leg.Order));
    }

    // The memory decides the leg: a hold with one refused good and one not heads for To (any), only refused goods head for From (all), and a
    // refusal past its life is no refusal.
    [Fact]
    public void TheMemoryDecidesTheLegAndExpires()
    {
        var (_, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Order.Goods.Count >= 2 && candidate.Path.Length >= 2);
        var (a, b) = (leg.Order.Goods[0].Key, leg.Order.Goods[1].Key);
        var zone = leg.FromZone.Contents;
        Assert.True(leg.Hauler.CargoBays[0].TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(a), Quantity = 1 }));
        Assert.True(leg.Hauler.CargoBays[0].TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(b), Quantity = 1 }));
        leg.Hauler.HaulSeen = new HaulSeen { Sights = { new HaulSight { Good = new CultRecordRef<ItemData>(a), At = zone.ExactTime, Left = 1 } } };
        Assert.Equal(leg.To.OrbitData, HaulRun.Leg(leg.Hauler, leg.Order));
        foreach (var bay in leg.Hauler.CargoBays)
            foreach (var stack in bay.Cargo.Keys.OfType<ICommodityStack>().Where(stack => ((ItemInstance) stack).Data.Key.Equals(b)).ToArray())
                bay.Remove((ItemInstance) stack);
        Assert.Equal(leg.From.OrbitData, HaulRun.Leg(leg.Hauler, leg.Order));
        // A sight does not expire under its own cargo: the trip home outlasts its life and the hauler goes on home with what it carries.
        leg.Hauler.HaulSeen.Sights[0].At = zone.ExactTime - 601;
        Assert.Equal(leg.From.OrbitData, HaulRun.Leg(leg.Hauler, leg.Order));
        Assert.Equal(600, HaulRun.SightLife);
        // At From the unload gives it back and starts the clock; a sight older than 600 s that the hold no longer carries is no refusal.
        leg.Hauler.HaulSeen.Sights[0].At = zone.ExactTime - 601;
        Stock(leg.From, a, 1);
        Assert.True(HaulRun.Call(leg.Hauler, leg.From));
        Assert.Equal(0, Held(new[] { leg.Hauler }, a));
        Assert.Equal(zone.ExactTime, leg.Hauler.HaulSeen.Sights[0].At);
        Assert.Contains(a, HaulRun.Refused(leg.Hauler, leg.Order));
        Assert.Equal(1, leg.Hauler.HaulSeen.Sights[0].Left); // the sight keeps what was refused: it governs the next load
        leg.Hauler.HaulSeen.Sights[0].At = zone.ExactTime - 601;
        Assert.DoesNotContain(a, HaulRun.Refused(leg.Hauler, leg.Order));
    }

    // What a hauler gives back at From lands where the From's outputs land (OutputBays: its silo) and nowhere else: with the silo full but
    // for one stack's room, a hold of a stack and two more gives back the stack and keeps the two, and no stock bay takes any.
    [Fact]
    public void ReturnedGoodsLandInTheOutputBays()
    {
        var (_, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.From.CargoBays.Any(bay => bay.Data is SiloData) && candidate.From.CargoBays.Any(bay => !(bay.Data is SiloData)));
        var good = leg.Good;
        var max = _cache.Get<SimpleCommodityData>(good).MaxStack;
        var silos = leg.From.CargoBays.Where(bay => bay.Data is SiloData).ToArray();
        foreach (var bay in silos)
            while (bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 1 })) { }
        var freed = silos.SelectMany(bay => bay.Cargo.Keys).OfType<ICommodityStack>().First(stack => ((ItemInstance) stack).Data.Key.Equals(good));
        silos.First(bay => bay.Cargo.ContainsKey((ItemInstance) freed)).Remove((ItemInstance) freed);
        foreach (var existing in leg.Hauler.CargoBays[0].Cargo.Keys.ToArray()) leg.Hauler.CargoBays[0].Remove(existing);
        Assert.True(leg.Hauler.CargoBays[0].TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = max }));
        Assert.True(leg.Hauler.CargoBays[0].TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 2 }));
        leg.Hauler.HaulSeen = new HaulSeen { Sights = { new HaulSight { Good = new CultRecordRef<ItemData>(good), At = leg.FromZone.Contents.ExactTime, Left = 1 } } };
        var stock = leg.From.CargoBays.Where(bay => !(bay.Data is SiloData)).Sum(bay => bay.Count(good));
        var silo = silos.Sum(bay => bay.Count(good));
        Assert.True(HaulRun.CanCall(leg.Hauler, leg.From, leg.Order));
        Assert.True(HaulRun.Call(leg.Hauler, leg.From));
        Assert.Equal(silo + max, silos.Sum(bay => bay.Count(good)));
        Assert.Equal(2, Held(new[] { leg.Hauler }, good));
        Assert.Equal(stock, leg.From.CargoBays.Where(bay => !(bay.Data is SiloData)).Sum(bay => bay.Count(good)));
    }

    // The dive is charged at every jump: a crossing of two zones costs the distances over speed and two dives.
    [Fact]
    public void TheDiveIsChargedAtEveryJump()
    {
        var (galaxy, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Path.Length >= 3);
        Stock(leg.From, leg.Good, 10);
        var first = leg.Path[0].Contents;
        var second = leg.Path[1].Contents;
        var speed = Agent.TopSpeedOf(leg.Hauler);
        var distance = math.length(first.WormholeTo(leg.Path[1]) - first.GetOrbitPosition(leg.From.OrbitData))
            + math.length(second.WormholeTo(leg.Path[2]) - second.WormholeTo(leg.Path[0]));
        var advanced = new HashSet<Zone>(galaxy.Zones.Select(zone => zone.Contents).Where(zone => zone != leg.Path[2].Contents));
        var spent = 100000 - HaulRun.Fly(leg.Hauler, 100000, (Zone) null, advanced);
        Assert.Same(leg.Path[2].Contents, leg.Hauler.Zone);
        Assert.Equal(distance / speed + 2 * _items.GameplaySettings.WormholeAnimationDuration, spent, 1);
    }

    // The memory is saved with the hauler: a pack and an unpacked ship carry the same dated refusals, as copies the ship's own visits do not change.
    [Fact]
    public void TheMemoryIsSavedWithTheHauler()
    {
        var (_, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First();
        leg.Hauler.HaulSeen = new HaulSeen { Sights = { new HaulSight { Good = new CultRecordRef<ItemData>(leg.Good), At = 123.5, Left = 2 } } };
        var pack = EntitySerializer.Pack(leg.Hauler);
        leg.Hauler.HaulSeen.Sights[0].At = 999;
        var restored = (Ship) EntitySerializer.Unpack(_items, leg.FromZone.Contents, pack);
        var refusal = Assert.Single(restored.HaulSeen.Sights);
        Assert.Equal((leg.Good, 123.5, 2), (refusal.Good.Key, refusal.At, refusal.Left));
        Assert.NotSame(pack.HaulSeen, restored.HaulSeen);
    }

    // A visit that delivers writes no sight: with the To bays free the hauler delivers the load whole, the good has no refusal, and what it
    // gave is in the station.
    [Fact]
    public void AVisitThatDeliversWritesNoSight()
    {
        var (galaxy, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Path.Length >= 2);
        RegionClock.Advance(galaxy, (Zone) null, 1000);
        // The load is what To's share has room for (ruling stations-buy-ingredients-to-target-share): a load past it would be refused in part, which writes a sight.
        var room = StationWants.Landing(leg.To, leg.Good).Sum(landing => landing.Room);
        Assert.True(room > 0);
        Stock(leg.From, leg.Good, Math.Min(10, room));
        var before = Held(new[] { leg.To }, leg.Good);
        Assert.True(HaulRun.Call(leg.Hauler, leg.From));
        var carried = Held(new[] { leg.Hauler }, leg.Good);
        HaulRun.Fly(leg.Hauler, 6000, (Zone) null, AllZones(galaxy));
        var delivered = Held(new[] { leg.To }, leg.Good) - before;
        Assert.True(delivered > 0);
        Assert.Equal(carried, delivered + Held(new[] { leg.Hauler }, leg.Good));
        Assert.DoesNotContain(leg.Hauler.HaulSeen?.Sights ?? new List<HaulSight>(), sight => sight.Good.Key.Equals(leg.Good));
        Assert.DoesNotContain(leg.Good, HaulRun.Refused(leg.Hauler, leg.Order));
    }

    // One rule for a sight, read by Load and Return alike: a stale sight of a good the hold does not carry is dropped before the load, so the
    // good loads and is not returned at the next dock (Soul's w1; the hauler used to load it and give it back every 660 s for ever); a fresh
    // refusal loads none of the good.
    [Fact]
    public void AStaleSightIsDroppedBeforeTheLoad()
    {
        var (_, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Path.Length >= 2);
        var zone = leg.FromZone.Contents;
        Stock(leg.From, leg.Good, 20);
        leg.Hauler.HaulSeen = new HaulSeen { Sights = { new HaulSight { Good = new CultRecordRef<ItemData>(leg.Good), At = zone.ExactTime - 700, Left = 1 } } };
        Assert.True(HaulRun.Call(leg.Hauler, leg.From));
        Assert.True(Held(new[] { leg.Hauler }, leg.Good) > 0);
        Assert.Empty(leg.Hauler.HaulSeen.Sights);
        Assert.Equal(leg.To.OrbitData, HaulRun.Leg(leg.Hauler, leg.Order));
        Assert.False(HaulRun.CanCall(leg.Hauler, leg.From, leg.Order) && HaulRun.Refused(leg.Hauler, leg.Order).Contains(leg.Good));

        var (_, _, again) = SeededRegion(1, quiet: true);
        var fresh = again.First(candidate => candidate.Path.Length >= 2);
        Stock(fresh.From, fresh.Good, 20);
        fresh.Hauler.HaulSeen = new HaulSeen { Sights = { new HaulSight { Good = new CultRecordRef<ItemData>(fresh.Good), At = fresh.FromZone.Contents.ExactTime - 100, Left = 1 } } };
        Assert.False(HaulRun.CanCall(fresh.Hauler, fresh.From, fresh.Order));
        Assert.Equal(0, Held(new[] { fresh.Hauler }, fresh.Good));
    }

    // Fly ends on a hauler that cannot learn: with the To bays full and a memory that forgets at every undock, each visit is a call that leaves
    // the hold as it was and CanCall is true again; Fly makes the first, a second, and waits for the next pass, instead of docking until its
    // step guard (256 docks a pass a hauler, which hung the run under a mutant of the memory).
    [Fact]
    public void FlyStopsOnAHaulerThatCannotLearn()
    {
        var (galaxy, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Path.Length >= 2);
        Stock(leg.From, leg.Good, 10);
        Assert.True(HaulRun.Call(leg.Hauler, leg.From));
        FillStock(leg.To, FillerFor(leg.To));
        var docks = 0;
        leg.Hauler.Docked.Subscribe(station => { if (ReferenceEquals(station, leg.To)) docks++; });
        foreach (var zone in galaxy.Zones.Select(candidate => candidate.Contents))
            zone.Entities.ObserveAdd().Subscribe(add => { if (add.Value == leg.Hauler) leg.Hauler.HaulSeen = null; });
        HaulRun.Fly(leg.Hauler, 6000, (Zone) null, AllZones(galaxy));
        Assert.InRange(docks, 1, 3);
    }

    // No hauler loads at From and gives the load back at its next dock at From without a visit to To between: over 24 sim h on seed 2 and
    // seed 1. That was the livelock of a stale sight that loaded a whole hold and returned it every 660 s, which ate 38 to 49 percent of
    // hauler-seconds (Soul s4). Counted per hauler from its docks and the units it leaves a dock with.
    [Fact]
    public void NoHaulerLoadsAtFromAndReturnsItAtFrom()
    {
        foreach (var seed in new uint[] { 1, 2 })
        {
            var (galaxy, _, legs) = SeededRegion(seed);
            int Units(Ship ship, HaulOrderData order) => order.Goods.Sum(good => Held(new[] { (Entity) ship }, good.Key));
            var loadedAtFrom = legs.ToDictionary(leg => leg.Hauler, leg => false);
            var atFromBefore = new Dictionary<Ship, int>();
            var loops = 0;
            foreach (var leg in legs)
            {
                var l = leg;
                l.Hauler.Docked.Subscribe(station =>
                {
                    if (ReferenceEquals(station, l.To)) { loadedAtFrom[l.Hauler] = false; return; }
                    if (!ReferenceEquals(station, l.From)) return;
                    var carried = Units(l.Hauler, l.Order);
                    if (loadedAtFrom[l.Hauler] && carried > 0) loops++;
                    atFromBefore[l.Hauler] = carried;
                });
            }
            foreach (var zone in galaxy.Zones.Select(candidate => candidate.Contents))
                zone.Entities.ObserveAdd().Subscribe(add =>
                {
                    if (add.Value is Ship ship && atFromBefore.Remove(ship, out var before) && Units(ship, legs.First(l => l.Hauler == ship).Order) > before) loadedAtFrom[ship] = true;
                });
            AdvanceBy(galaxy, null, 0, 24 * 3600);
            Assert.True(loops == 0, $"seed {seed}: {loops} loads returned at From");
        }
    }

    // No ping-pong: over 24 sim h on seed 2 a hauler never turns straight back through the wormhole it came by without a call between (the
    // refusal expiring under its own cargo made it do so 238 times). Counted per hauler from the admissions into zones and its docks.
    // The turn count is the mutant's separator: the refusal expiring under its cargo turns 54 haulers back at the role-bay head (238 before it), 0 shipped.
    // The transfer count has no upper bound: the mutant reads 4313 wormhole transfers on seed 2 over 24 sim h against 4169 shipped (a separation of 1.03,
    // below the 1.2 the margin rule needs), so no bound claims it (lodur:ruling:deterministic-bound-margin). Traffic at all is the one thing it pins.

    [Fact]
    public void NoHaulerTurnsBackWithoutACall()
    {
        var (galaxy, _, legs) = SeededRegion(2);
        var path = legs.ToDictionary(leg => leg.Hauler, leg => new List<Zone> { leg.FromZone.Contents });
        var called = legs.ToDictionary(leg => leg.Hauler, leg => false);
        var turns = 0;
        var transfers = 0;
        foreach (var leg in legs) leg.Hauler.Docked.Subscribe(_ => called[leg.Hauler] = true);
        foreach (var zone in galaxy.Zones.Select(candidate => candidate.Contents))
        {
            var member = zone;
            member.Entities.ObserveAdd().Subscribe(add =>
            {
                if (!(add.Value is Ship ship) || !path.TryGetValue(ship, out var visited) || visited[visited.Count - 1] == member) return;
                transfers++;
                if (visited.Count >= 2 && visited[visited.Count - 2] == member && !called[ship]) turns++;
                visited.Add(member);
                called[ship] = false;
            });
        }
        AdvanceBy(galaxy, null, 0, 24 * 3600);
        Assert.Equal(0, turns);
        Assert.True(transfers >= 1, "no hauler crossed a wormhole");
    }
}
