/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using Xunit;

// The pace of the seeded legs (aetheria-living-world, cut region-haul-legs fix batch; finding offscreen-flight-2-5x-optimistic,
// advance-pace-and-flight-bound-unpinned, stale-dive-handler-throws-after-fly, legs-wedge-at-a-full-stock-bay, to-can-call-space-clause-hangs,
// stream-copy-and-stale-comments): off screen a hauler crosses a zone in about the time its pilot takes on screen, and the stream, the
// dive and the stock bay are pinned.
public sealed partial class RunStartTests
{
    private float FirstHopReach(Leg candidate) => math.length(candidate.FromZone.Contents.WormholeTo(candidate.Path[1]) - candidate.FromZone.Contents.GetOrbitPosition(candidate.From.OrbitData));

    // The sim seconds a stocked hauler takes from the call at its From station to being a member of the first hop's zone, flown on screen
    // (the zone steps; the pilot flies it) or off screen (HaulRun.Fly given a long budget and told to stop at the hop zone: the seconds it
    // spent are the budget less what it returns). The crossing is the shortest of 2 km or more on seed 2 among the first leg of each zone.
    private double FirstHopSeconds(bool onScreen)
    {
        var (galaxy, _, legs) = SeededRegion(2, quiet: true);
        var leg = legs.Where(candidate => candidate.Path.Length >= 2 && candidate.FromZone != galaxy.Entrance).GroupBy(candidate => candidate.FromZone).Select(group => group.First())
            .Where(candidate => FirstHopReach(candidate) >= 2000).OrderBy(FirstHopReach).First();
        Stock(leg.From, leg.Good, 10);
        var zone = leg.FromZone.Contents;
        var hop = leg.Path[1].Contents;
        if (!onScreen)
        {
            var advanced = new HashSet<Zone>(galaxy.Zones.Select(candidate => candidate.Contents).Where(candidate => candidate != hop));
            var spent = 1000 - HaulRun.Fly(leg.Hauler, 1000, null, advanced);
            Assert.Same(hop, leg.Hauler.Zone);
            return spent;
        }
        var seconds = 0.0;
        while (leg.Hauler.Zone == zone && seconds < 3600) { zone.Update(.02f); seconds += .02; }
        Assert.Same(hop, leg.Hauler.Zone);
        return seconds;
    }

    // Off screen a hauler crosses a zone in about the sim time the same hauler takes on screen: Fly flies distance over TopSpeedOf and
    // charges the dive, which is what the pilot spends (measured on seeds 1 to 3, see HaulRun.Fly). The ratio off/on is bounded on both
    // sides by the margin rule (lodur:ruling:deterministic-bound-margin), measured at the head on Starfire, Debug: shipped 0.996 (25.07 s off, 25.16 s on: a 2.1 km crossing of a 100 m/s hull). Mutants:
    // Fly at half the speed 1.834 (46.1 s), at twice the speed 0.578 (14.5 s). sqrt(.996 * 1.834) = 1.35, sqrt(.996 * .578) = 0.76, 1.36 and 1.31
    // from the shipped reading.
    [Fact]
    public void OffScreenFlightAgreesWithOnScreen()
    {
        var off = FirstHopSeconds(onScreen: false);
        var on = FirstHopSeconds(onScreen: true);
        Assert.InRange(off / on, FlightLow, FlightHigh);
    }

    private const double FlightLow = 0.76, FlightHigh = 1.35;

    // Advance flies a hauler the span its zone missed, no more: a long crossing flown in a pass of 60 s and then one of 5 s moves the hauler
    // speed x 5 s in the second (distance from the first pass's position along its heading), not the absolute time of the pass.
    [Fact]
    public void AdvanceFliesTheSpanAZoneMissed()
    {
        Leg leg = null;
        Galaxy galaxy = null;
        foreach (var seed in new uint[] { 1, 2, 3 })
        {
            var (candidateGalaxy, _, legs) = SeededRegion(seed, quiet: true);
            leg = legs.Where(candidate => candidate.Path.Length >= 2 && candidate.FromZone != candidateGalaxy.Entrance)
                .FirstOrDefault(candidate => FirstHopReach(candidate) > Agent.TopSpeedOf(candidate.Hauler) * 80);
            galaxy = candidateGalaxy;
            if (leg != null) break;
        }
        Assert.NotNull(leg);
        Stock(leg.From, leg.Good, 10);
        var speed = Agent.TopSpeedOf(leg.Hauler);
        var zone = leg.FromZone.Contents;
        var start = zone.ExactTime;
        RegionClock.Advance(galaxy, null, start + 60);
        Assert.Same(zone, leg.Hauler.Zone);
        var before = leg.Hauler.Position.xz;
        RegionClock.Advance(galaxy, null, start + 65);
        Assert.Same(zone, leg.Hauler.Zone);
        Assert.Equal(speed * 5, math.length(leg.Hauler.Position.xz - before), 1);
    }

    // A hauler mid-dive in the player's zone, which stops being the player's zone: the next Advance flies it through, and nothing on the
    // ship still points at the dive. Stepped in the hop zone afterwards it throws nothing, is no longer animating, and is a member of one zone.
    [Fact]
    public void AHaulerMidDiveWhenAdvanceFliesItLeavesNoStaleDive()
    {
        var (galaxy, _, legs) = SeededRegion(2, quiet: true);
        var leg = legs.Where(candidate => candidate.Path.Length >= 2 && candidate.FromZone != galaxy.Entrance).OrderBy(FirstHopReach).First(candidate => FirstHopReach(candidate) < 3000);
        Stock(leg.From, leg.Good, 10);
        var zone = leg.FromZone.Contents;
        var hop = leg.Path[1].Contents;
        for (var elapsed = 0f; elapsed < 600 && !leg.Hauler.WormholeAnimationInProgress && leg.Hauler.Zone == zone; elapsed += .02f) zone.Update(.02f);
        Assert.True(leg.Hauler.WormholeAnimationInProgress, "the hauler never began its dive");
        Assert.Same(zone, leg.Hauler.Zone);
        RegionClock.Advance(galaxy, galaxy.Entrance.Contents, zone.ExactTime + 6);
        Assert.Contains(leg.Hauler, hop.Entities);
        Assert.DoesNotContain(leg.Hauler, zone.Entities);
        Assert.False(leg.Hauler.WormholeAnimationInProgress);
        for (var elapsed = 0f; elapsed < 12; elapsed += .02f) hop.Update(.02f);
        Assert.Equal(1, galaxy.Zones.Count(candidate => candidate.Contents.Entities.Contains(leg.Hauler)));
    }

    // CanCall at the To station reads the physical space: with the stock bays full of other goods a carried good that the station wants has
    // no place to land and the call is refused (a call allowed here docks, stores nothing and undocks, once per step of Fly).
    [Fact]
    public void ACallAtAFullStockBayIsRefused()
    {
        var (_, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Path.Length >= 2);
        Stock(leg.From, leg.Good, 10);
        Assert.True(HaulRun.CanCall(leg.Hauler, leg.From, leg.Order));
        Assert.True(HaulRun.Call(leg.Hauler, leg.From) > 0);
        Assert.True(Held(new[] { leg.Hauler }, leg.Good) > 0);
        Assert.NotEmpty(StationWants.Landing(leg.To, leg.Good));
        Assert.True(HaulRun.CanCall(leg.Hauler, leg.To, leg.Order));
        var filler = _cache.GetAll<SimpleCommodityData>().First(data => !StationWants.Consumed(leg.To).Contains(_cache.RefOf(data).Key) && data.MaxStack > 0);
        foreach (var bay in leg.To.CargoBays.Where(bay => !(bay.Data is SiloData)))
            while (bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(_cache.RefOf(filler).Key), Quantity = 1 })) { }
        Assert.NotEmpty(StationWants.Landing(leg.To, leg.Good).Where(landing => landing.Room > 0));
        Assert.False(HaulRun.CanCall(leg.Hauler, leg.To, leg.Order));
    }

    // An order carries only goods its To station's installed recipes consume, and a hauler holds nothing else: after 24 sim h on seed 1 every
    // hauler's cargo of its order's goods is something its To station draws.
    [Fact]
    public void NoHaulerHoldsAGoodItsToNeverConsumes()
    {
        var (galaxy, _, legs) = SeededRegion(1);
        AdvanceBy(galaxy, null, 0, 24 * 3600);
        Assert.NotEmpty(legs);
        foreach (var leg in legs)
        {
            var consumed = StationWants.Consumed(leg.To);
            Assert.All(leg.Order.Goods.Select(good => good.Key), good => Assert.Contains(good, consumed));
            foreach (var bay in leg.Hauler.CargoBays)
                foreach (var stack in bay.Cargo.Keys.OfType<ICommodityStack>().Where(stack => leg.Order.Goods.Any(good => good.Key.Equals(((ItemInstance) stack).Data.Key))))
                    Assert.Contains(((ItemInstance) stack).Data.Key, consumed);
        }
    }

    // The legs' item stream is their own (RunStart.LegStep, clear of the steps and the region's) and moves from hauler to hauler: LoadoutGenerator
    // draws on its own copy of the stream, so without RegionLegs carrying it back every hauler of a faction would be the same ship.
    [Fact]
    public void TheLegStreamIsItsOwnAndMoves()
    {
        Assert.DoesNotContain(RunStart.LegStep, new[] { RunStart.ArenaStep, RunStart.StageStep, RunStart.ContinueStep });
        Assert.True(RunStart.LegStep < RunStart.RegionStep);
        var (_, _, legs) = SeededRegion(1);
        string Fingerprint(Ship ship) => string.Join("|", _items.GetData(ship.EquippedHull.EquippableItem).Name, string.Join(",", ship.Equipment.Select(unit => _items.GetData(unit.EquippableItem).Name)));
        foreach (var faction in legs.GroupBy(leg => leg.Hauler.Faction).Where(group => group.Count() >= 4))
            Assert.True(faction.Select(leg => Fingerprint(leg.Hauler)).Distinct().Count() > 1, $"every hauler of {faction.Key?.Name} is the same ship");
    }

    // Soul's wedge probe (finding legs-wedge-at-a-full-stock-bay): after 24 sim h of seed 1, no hauler waits at its To station's door holding
    // goods the station refuses (9 of 37 did). A hauler whose To takes nothing it holds heads for From and returns the load there
    // (ruling leftover-unloads-at-from), so what it holds at the door is something the station takes.
    [Fact]
    public void NoHaulerWaitsAtItsToDoorHoldingWhatItRefuses()
    {
        var (galaxy, _, legs) = SeededRegion(1);
        AdvanceBy(galaxy, null, 0, 24 * 3600);
        var refused = new List<string>();
        foreach (var leg in legs)
        {
            var zone = leg.Hauler.Zone;
            if (zone == null || zone != leg.ToZone.Contents || !zone.Entities.Contains(leg.Hauler)) continue;
            if (math.length(leg.Hauler.Position.xz - zone.GetOrbitPosition(leg.To.OrbitData)) > 30) continue;
            var carried = leg.Order.Goods.Select(good => good.Key).Where(good => Held(new[] { leg.Hauler }, good) > 0).ToArray();
            bool Takes(CultRecordKey good) => StationWants.Landing(leg.To, good).Any(landing => landing.Room > 0
                && landing.Bays.Any(bay => bay.TryFindSpace(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 1 })));
            if (carried.Length > 0 && !carried.Any(Takes)) refused.Add($"{leg.From.Name}>{leg.To.Name}");
        }
        Assert.Empty(refused);
    }

    // A call at From returns what the hold carries that To refuses to the output bays, then loads what To takes: a hauler holding only a
    // good its To's bays cannot take is called at From, gives it back, and carries none of it away.
    [Fact]
    public void ACallAtFromReturnsWhatToRefuses()
    {
        var (_, _, legs) = SeededRegion(1, quiet: true);
        var leg = legs.First(candidate => candidate.Path.Length >= 2 && !candidate.From.CargoBays.Any(bay => bay.Data is SiloData));
        Stock(leg.From, leg.Good, 10);
        Assert.True(HaulRun.Call(leg.Hauler, leg.From) > 0);
        var carried = Held(new[] { leg.Hauler }, leg.Good);
        Assert.True(carried > 0);
        Assert.Equal(leg.To.OrbitData, HaulRun.Leg(leg.Hauler, leg.Order));
        var filler = _cache.GetAll<SimpleCommodityData>().First(data => !StationWants.Consumed(leg.To).Contains(_cache.RefOf(data).Key) && data.MaxStack > 0);
        foreach (var bay in leg.To.CargoBays.Where(bay => !(bay.Data is SiloData)))
            while (bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(_cache.RefOf(filler).Key), Quantity = 1 })) { }
        Assert.Equal(leg.From.OrbitData, HaulRun.Leg(leg.Hauler, leg.Order));
        var fromBefore = Held(new[] { leg.From }, leg.Good);
        Assert.True(HaulRun.CanCall(leg.Hauler, leg.From, leg.Order));
        HaulRun.Call(leg.Hauler, leg.From);
        Assert.Equal(0, Held(new[] { leg.Hauler }, leg.Good));
        Assert.Equal(fromBefore + carried, Held(new[] { leg.From }, leg.Good));
        Assert.False(HaulRun.CanCall(leg.Hauler, leg.From, leg.Order));
    }
}
