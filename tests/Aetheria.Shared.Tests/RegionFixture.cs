/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using Xunit;

public abstract class RegionFixture : RunStartFixture
{
    protected static readonly uint[] RegionSeeds = { 1, 2, 3, 69, 97 };
    protected static readonly uint[] DemoSeeds = { 1, 2, 3, 4, 5 };
    protected static readonly CultRecordKey GoldOre = new CultRecordKey("commodity:native-gold");

    // What MainMenu.Launch does after the arena stages: the demo's galaxy and arena, then every other zone.
    protected (Galaxy galaxy, Zone arena, RunStart.Staged staged) RegionRun(uint seed, bool materialize = true)
    {
        var (galaxy, arena, staged, failures) = Launch(new DemoTerminus(), Inputs(() => seed));
        Assert.True(failures.Count == 0, $"seed {seed}: " + string.Join("; ", failures));
        galaxy.Entrance.Contents = arena;
        galaxy.Entrance.PackedContents = null; // the pack is the Zone's construction input, which RunStart.Live clears
        if (materialize) RunStart.Materialize(_items, _zoneSettings, _planetSettings, galaxy);
        return (galaxy, arena, staged);
    }

    // What a zone's generation drew, as a person reads it: each entity's hull, faction, kind, equipment and cargo designs.
    // A lot's workmanship is a draw; its serial counts the run's mints, which no zone's draws decide, so it is left out.
    protected string[] Drawn(GalaxyZone zone) => zone.Contents.PackZone().Entities.Select(entity =>
    {
        string Design(ItemInstance item) => _items.GetData(item).Name
            + (item is ICommodityStack stack ? "x" + stack.Quantity : "")
            + (item is CraftedItemInstance crafted && crafted.Lot != 0 ? "@" + _items.Lots[crafted.Lot].EffectiveQuality().ToString("R") : "");
        var kind = entity is OrbitalEntityPack orbital ? orbital.Kind.ToString() : "";
        return string.Join("|", entity.Name, Design(entity.Hull), entity.Faction.ToString(), kind,
            string.Join(",", entity.Equipment.Select(e => Design(e.item))),
            string.Join(",", entity.CargoContents.SelectMany(bay => bay).Select(c => Design(c.item))));
    }).ToArray();

    // The real start, as the game runs it: only a staged scenario has the region materialized (RunStart.Begin).
    protected (Galaxy galaxy, RunStart.Staged staged, List<string> failures) Begun(Scenario scenario, uint seed)
    {
        var galaxy = RunStart.Generate(scenario, Inputs(() => seed));
        var failures = new List<string>();
        var staged = RunStart.Begin(_items, _zoneSettings, _planetSettings, galaxy, scenario, _startingHull, failures,
            () => RegionClock.Enter(galaxy, null, galaxy.Entrance)); // PopulateLevel's entry
        return (galaxy, staged, failures);
    }

    // The ore the station's refinery wants, as stacks of the design's size, wherever the bays have room.
    protected void Fill(OrbitalEntity station, int units)
    {
        for (var left = units; left > 0;)
        {
            var stack = new SimpleCommodity { Data = new CultRecordRef<ItemData>(GoldOre), Quantity = 1 };
            stack.Quantity = Math.Min(left, _items.MaxStack(stack));
            Assert.True(station.CargoBays.Any(bay => bay.TryStore(stack)), $"no room for {left} more units");
            left -= stack.Quantity;
        }
    }

    protected static IEnumerable<(GalaxyZone Zone, OrbitalEntity Station)> RegionStations(Galaxy galaxy) =>
        galaxy.Zones.SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>().Where(entity => entity.Kind.IsSet() && entity.OrbitData.IsSet()).Select(station => (zone, station)));

    protected sealed class Leg
    {
        public HaulOrderData Order;
        public Ship Hauler;
        public OrbitalEntity From, To;
        public GalaxyZone FromZone, ToZone;
        public CultRecordKey Good;
        public GalaxyZone[] Path;
    }

    // A demo region of the seed as a run starts it (legs seeded), and its seeded legs. quiet switches off every Facility and Habitation unit
    // of the region, so the only thing that moves goods is a hauler.
    protected (Galaxy Galaxy, RunStart.Staged Staged, List<Leg> Legs) SeededRegion(uint seed, bool quiet = false)
    {
        var (galaxy, staged, failures) = Begun(new DemoTerminus(), seed);
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        if (quiet)
            foreach (var unit in galaxy.Zones.SelectMany(zone => zone.Contents.Entities).SelectMany(entity => entity.Equipment).ToList())
                if (unit.Behaviors.Any(behavior => behavior is Facility || behavior is Habitation)) unit.Enabled.Value = false;
        var stations = RegionStations(galaxy).ToArray();
        var legs = new List<Leg>();
        foreach (var zone in galaxy.Zones)
            foreach (var hauler in zone.Contents.Entities.OfType<Ship>().Where(ship => ship.Haul.Key.IsSet()))
            {
                var order = HaulRun.OrderOf(_items, hauler.Haul.Key);
                if (order == null || order.Commitment != RegionLegs.Commitment) continue;
                var from = stations.Single(s => s.Station.OrbitData.Equals(order.From.Key));
                var to = stations.Single(s => s.Station.OrbitData.Equals(order.To.Key));
                // A leg is worth flying when its To station still wants one of its goods (a crew that is switched off eats nothing).
                var good = order.Goods.Select(g => g.Key).FirstOrDefault(g => StationWants.Of(to.Station).Contains(g));
                if (!good.IsSet()) continue;
                legs.Add(new Leg
                {
                    Order = order, Hauler = hauler, From = from.Station, To = to.Station, FromZone = from.Zone, ToZone = to.Zone,
                    Good = good, Path = galaxy.FindPath(from.Zone, to.Zone)
                });
            }
        return (galaxy, staged, legs);
    }

    protected static void Stock(OrbitalEntity station, CultRecordKey good, int units)
    {
        for (var left = units; left > 0; left -= 10)
            Assert.True(StationWants.OutputBays(station, good).Any(bay => bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = Math.Min(10, left) })));
    }

    protected static int Held(IEnumerable<Entity> entities, CultRecordKey good) => entities.Sum(entity => entity.CargoBays.Sum(bay => bay.Count(good)));

    protected static IEnumerable<Entity> EveryHolder(Galaxy galaxy) => galaxy.Zones.SelectMany(zone => zone.Contents.Entities);

    protected static void AdvanceBy(Galaxy galaxy, Zone current, double from, double to)
    {
        for (var time = from + RegionClock.Span; time <= to + 1e-9; time += RegionClock.Span) RegionClock.Advance(galaxy, current, time);
    }

    protected sealed class HaulWorld
    {
        public Zone Arena;
        public OrbitalEntity Zenith, Refinery;
        public Ship Player, Hauler;
        public EquippedCargoBay Silo;
        public HaulOrderData Order;
        public CultRecordKey Good;
        public RunStart.Staged Started;
    }

    // The demo entrance on a seed, with `silo` units of the order's ore sold into Zenith's silo.
    protected HaulWorld HaulStage(uint seed = 1, int silo = 40)
    {
        var (_, arena, staged, failures) = Launch(new DemoTerminus(), Inputs(() => seed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var world = new HaulWorld
        {
            Arena = arena, Started = staged, Player = staged.Player,
            Zenith = StationOfKind(arena, "trade-hub"), Refinery = StationOfKind(arena, "processing"),
            Order = Assert.Single(_cache.GetAll<HaulOrderData>())
        };
        world.Hauler = Assert.Single(arena.Entities.OfType<Ship>(), ship => ship.Haul.Key.IsSet());
        world.Silo = world.Zenith.CargoBays.Single(bay => bay.Data is SiloData);
        world.Good = world.Order.Goods.Select(good => good.Key).OrderBy(key => key.Value, StringComparer.Ordinal).First();
        for (var left = silo; left > 0; left -= 10)
            Assert.True(world.Silo.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(world.Good), Quantity = Math.Min(10, left) }));
        return world;
    }

    protected static int Units(IEnumerable<EquippedCargoBay> bays, CultRecordKey good) => bays.Sum(bay => bay.Count(good));

    protected static void Fly(Zone arena, float seconds, Action each = null)
    {
        for (var elapsed = 0f; elapsed < seconds; elapsed += .02f)
        {
            arena.Update(.02f);
            each?.Invoke();
        }
    }

    // The one station of a kind in the arena: the demo's two stations are told apart by what they are for, never by hull.
    protected static OrbitalEntity StationOfKind(Zone arena, string kind) =>
        arena.Entities.OfType<OrbitalEntity>().Single(entity => entity.Kind.Key.Equals(StationKindData.KeyOf(kind)));

    protected string KeyOf(Faction faction) => faction == null ? "" : _cache.RefOf(faction).Key.Value;

    protected Galaxy DemoGalaxy(uint seed) => RunStart.Generate(new DemoTerminus(), Inputs(() => seed));

    protected ZonePack BossZonePack(Galaxy galaxy, ItemManager items, GalaxyZone zone, bool ambient = true, uint seed = 7)
    {
        items.Random = new CultMath.Random(seed);
        return ZoneGenerator.GenerateZone(items, _zoneSettings, _planetSettings, galaxy, zone, entranceStations: EntranceStationOrder.Any, ambient);
    }

    protected static Faction Zhestokost(Galaxy galaxy) => galaxy.Factions.Single(faction => faction.Name == "Zhestokost");

    protected ItemManager LoggingItems(List<string> log) =>
        new ItemManager(1u, _cache, new ProvenanceLedger(), Authored.Read<GameplaySettings>("GameplaySettings"), log.Add);

    protected static string HullName(ItemManager items, EntityPack pack) => items.GetData(pack.Hull).Name;

    // What a ship carries, cell by cell, as a Loadout would name it: position, rotation, design, product.
    protected static string[] Cells(ItemManager items, EntityPack pack)
    {
        var captured = Loadouts.Capture(items, (Ship) EntitySerializer.Unpack(items, null, pack), "probe");
        return captured.Slots.OrderBy(slot => slot.Position.x).ThenBy(slot => slot.Position.y)
            .Select(slot => $"{slot.Position.x},{slot.Position.y},{slot.Rotation},{items.ItemData.Get(slot.Design).Name},{(slot.Product.IsSet() ? items.ItemData.Get(slot.Product).Name : "-")}").ToArray();
    }

    // Everything a generated zone exposes afterwards: the serialized ledger, the roster and the gear of its ships, and
    // the next draw of the item stream. A faction's generator stream shows in the ships it outfitted, so it is in the pack.
    protected string ZoneFacts(ItemManager items, ZonePack pack)
    {
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        var bytes = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(MessagePack.MessagePackSerializer.Serialize(items.Lots, options)));
        var gear = pack.Entities.Select(entity => $"{HullName(items, entity)}|{(entity.Faction.IsSet() ? entity.Faction.Key.ToString() : "-")}|{(EntitySerializer.Unpack(items, null, entity) is Ship ? string.Join(";", Cells(items, entity)) : "-")}");
        return $"ledger {bytes} NextLot={items.Lots.NextLot} lots={items.Lots.Lots.Count}\n{string.Join("\n", gear)}\nnext item draw {items.Random.NextFloat():R}";
    }
}
