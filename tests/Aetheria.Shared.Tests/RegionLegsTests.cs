/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using Xunit;
using float2 = CultMath.float2;

// The region's standing haul legs (aetheria-living-world, cut region-haul-legs; rulings demo-chain-spans-the-region,
// economy-is-never-faked, demo-hauler-not-replaced, comms-cells-are-zones): RegionLegs seeds same-faction legs at generation,
// haulers are zone members flown by the full sim on screen and by HaulRun.Fly off screen.
public sealed partial class RunStartTests
{
    private static string Name(CultRecordKey key) => key.Value;

    private IEnumerable<(string Id, HaulOrderData Order)> SeededOrders() =>
        _cache.GetAll<HaulOrderData>().Where(order => order.Commitment == RegionLegs.Commitment)
            .Select(order => (order.From.Key.Value + ">" + order.To.Key.Value, order));

    // What a station's recipes draw, read here from its equipment and the catalog, not from StationWants: the crew's table is not in it.
    private IEnumerable<CultRecordKey> RecipeDraws(OrbitalEntity station) =>
        station.Equipment.Select(unit => unit.EquippableItem.Data.Key).Distinct().SelectMany(design => Production.RunList(_cache, design))
            .SelectMany(recipe => Production.Draws(_cache, recipe)).Distinct().ToArray();

    private static IEnumerable<(GalaxyZone Zone, OrbitalEntity Station)> RegionStations(Galaxy galaxy) =>
        galaxy.Zones.SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>().Where(entity => entity.Kind.IsSet() && entity.OrbitData.IsSet()).Select(station => (zone, station)));

    // Every (station, drawable good it does not make) with a same-faction producer has exactly one order naming the good, from the nearest
    // such producer by jumps, then zone index, then entity order; a draw only another faction makes has none; no order names a good its To
    // station makes; the ends of an order share a faction. The expectation is recomputed here by ordering, not by the rule's loop.
    [Fact]
    public void SeededLegsJoinOneFactionNearestFirst()
    {
        foreach (var seed in RegionSeeds)
        {
            var (galaxy, _, failures) = Begun(new DemoTerminus(), seed);
            Assert.True(failures.Count == 0, string.Join("; ", failures));
            var stations = RegionStations(galaxy).ToArray();
            // The run store is shared by the seeds of one test: this seed's orders are those whose ends are its stations.
            var orders = SeededOrders().Select(x => x.Order).Where(order => stations.Any(s => s.Station.OrbitData.Equals(order.From.Key))).ToArray();
            Assert.NotEmpty(orders);
            Assert.Equal(orders.Length, orders.Select(order => (order.From.Key, order.To.Key)).Distinct().Count());
            OrbitalEntity At(CultRecordKey orbit) => stations.Single(s => s.Station.OrbitData.Equals(orbit)).Station;
            foreach (var order in orders)
            {
                Assert.Same(At(order.From.Key).Faction, At(order.To.Key).Faction);
                Assert.Equal(order.Goods.Select(good => good.Key.Value).OrderBy(v => v, StringComparer.Ordinal), order.Goods.Select(good => good.Key.Value));
                Assert.Empty(order.Goods.Select(good => good.Key).Intersect(StationWants.Makes(At(order.To.Key))));
                Assert.Empty(order.Goods.Select(good => good.Key).Except(RecipeDraws(At(order.To.Key))));
            }
            var expectedGoods = 0;
            for (var s = 0; s < stations.Length; s++)
            {
                var (zone, station) = stations[s];
                if (station.Faction == null) continue;
                var makes = StationWants.Makes(station);
                foreach (var good in RecipeDraws(station).Where(good => !makes.Contains(good)))
                {
                    var producers = stations.Select((x, index) => (x.Zone, x.Station, index)).Where(x => x.Station != station && x.Station.Faction == station.Faction
                        && StationWants.Makes(x.Station).Contains(good)).ToArray();
                    var naming = orders.Where(order => order.To.Key.Equals(station.OrbitData) && order.Goods.Any(g => g.Key.Equals(good))).ToArray();
                    if (producers.Length == 0) { Assert.Empty(naming); continue; }
                    var nearest = producers.OrderBy(x => zone.Distance[x.Zone]).ThenBy(x => Array.IndexOf(galaxy.Zones, x.Zone)).ThenBy(x => x.index).First();
                    Assert.Equal(nearest.Station.OrbitData, Assert.Single(naming).From.Key);
                    expectedGoods++;
                }
            }
            Assert.Equal(expectedGoods, orders.Sum(order => order.Goods.Count));
            // Seeds 1 to 97: a dozen to several dozen orders (a crew-only good has none), and legs that jump.
            Assert.InRange(orders.Length, 10, 80);
        }
    }
}
