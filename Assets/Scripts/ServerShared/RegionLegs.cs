using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using static CultMath.math;
using float3 = CultMath.float3;

// The standing haul legs a fresh run starts with (aetheria-living-world:ruling:demo-chain-spans-the-region, economy-is-never-faked):
// for every station and every good its installed gear could draw that it does not make itself, one order from the nearest station of
// its own faction that makes the good, and one hauler per order to fly it (HaulRun.Fly off screen, the pilot on screen). Written once, at
// generation: orders are run documents and the haulers zone members, so a save carries them and Continue seeds nothing.
//
// INTERIM SCAFFOLDING (economy-is-never-faked, demo-hulls-staged): each hauler's hull and loadout is conjured by the faction's
// LoadoutGenerator, as the demo's hauler is. Follow-up conjuring-site-deletions deletes the draw when a shipyard of the faction in the
// region's chain builds it. A killed hauler is not replaced (demo-hauler-not-replaced); its order stands.
//
// A good only another faction makes gets no order (region-cross-faction-legs).
public static class RegionLegs
{
    public const string Commitment = "generation:region-legs";

    private sealed class Leg
    {
        public GalaxyZone FromZone;
        public OrbitalEntity From, To;
        public List<CultRecordKey> Goods = new List<CultRecordKey>();
    }

    // Writes the orders in one Commit batch, then admits one hauler per order at its From station's orbit, piloted, in that station's
    // zone. Pure in the run seed, the dealt stations and the catalog; draws only from the item stream, which RunStart.SeedLegs seeds.
    // Returns the haulers admitted, in order.
    public static IReadOnlyList<Ship> Seed(ItemManager items, Galaxy galaxy)
    {
        // Every station of the region: an orbital with a kind and an orbit, in zone index then entity order.
        var stations = new List<(GalaxyZone Zone, OrbitalEntity Station, IReadOnlyCollection<CultRecordKey> Makes)>();
        foreach (var zone in galaxy.Zones.Where(zone => zone.Contents != null))
            foreach (var station in zone.Contents.Entities.OfType<OrbitalEntity>().Where(entity => entity.Kind.IsSet() && entity.OrbitData.IsSet()))
                stations.Add((zone, station, StationWants.Makes(station)));

        var legs = new List<Leg>();
        var byEnds = new Dictionary<(OrbitalEntity, OrbitalEntity), Leg>();
        foreach (var (zone, station, makes) in stations)
        {
            if (station.Faction == null) continue;
            foreach (var good in StationWants.Consumed(station).Where(good => !makes.Contains(good)).OrderBy(good => good.Value, StringComparer.Ordinal))
            {
                // The nearest producer of its own faction by jumps, then zone index, then entity order (the list's order: the first
                // of equals wins).
                (GalaxyZone Zone, OrbitalEntity Station, IReadOnlyCollection<CultRecordKey> Makes)? nearest = null;
                foreach (var candidate in stations)
                {
                    if (candidate.Station == station || candidate.Station.Faction != station.Faction || !candidate.Makes.Contains(good)) continue;
                    if (nearest == null || zone.Distance[candidate.Zone] < zone.Distance[nearest.Value.Zone]) nearest = candidate;
                }
                if (nearest == null) continue; // only another faction makes it: region-cross-faction-legs
                var from = nearest.Value;
                if (!byEnds.TryGetValue((from.Station, station), out var leg))
                {
                    leg = new Leg { FromZone = from.Zone, From = from.Station, To = station };
                    byEnds.Add((from.Station, station), leg);
                    legs.Add(leg);
                }
                leg.Goods.Add(good);
            }
        }
        if (legs.Count == 0) return Array.Empty<Ship>();

        string IdOf(Leg leg) => $"region:{leg.From.OrbitData.Value}:{leg.To.OrbitData.Value}";
        items.ItemData.Commit(batch =>
        {
            foreach (var leg in legs)
                batch.Upsert(typeof(HaulOrderData), new HaulOrderData
                {
                    From = new CultRecordRef<OrbitData>(leg.From.OrbitData), To = new CultRecordRef<OrbitData>(leg.To.OrbitData),
                    Goods = leg.Goods.Select(good => new CultRecordRef<ItemData>(good)).ToList(), Commitment = Commitment
                }, HaulOrderData.KeyOf(IdOf(leg)));
        });

        var haulers = new List<Ship>();
        foreach (var leg in legs)
        {
            var home = leg.FromZone.Contents;
            var generator = new LoadoutGenerator(ref items.Random, items, galaxy, leg.FromZone, leg.From.Faction, 2);
            var pack = generator.GenerateShipLoadout();
            items.Random = generator.Random; // the generator draws on its own copy of the stream: carrying it back is what makes the next hauler differ
            if (pack == null) continue; // the faction fields no ship hull: the order stands with no one to fly it
            if (!(EntitySerializer.Unpack(items, home, pack) is Ship hauler)) continue;
            var at = home.GetOrbitPosition(leg.From.OrbitData);
            hauler.Position = float3(at.x, 0, at.y);
            hauler.Haul = new CultRecordRef<HaulOrderData>(HaulOrderData.KeyOf(IdOf(leg)));
            home.Admit(hauler, piloted: true);
            haulers.Add(hauler);
        }
        return haulers;
    }
}
