using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;

// One card of a zone's deal: the faction that holds the station and the kind it is.
public readonly struct StationCard
{
    public readonly Faction Faction;
    public readonly CultRecordRef<StationKindData> Kind;

    public StationCard(Faction faction, CultRecordRef<StationKindData> kind)
    {
        Faction = faction;
        Kind = kind;
    }
}

// The one owner of which stations a run's zones hold (aetheria-living-world, cut region-chain-deck; ruling demo-chain-spans-the-region):
// how many, whose and of what kind, dealt per region the way Provinces.Deal deals types. Pure: it reads the galaxy's persisted facts and
// the catalog, draws from no random stream and stores nothing, so a generated zone, a Continue and a test all see the same deal.
//
// Slots. A zone holds one slot per story station (the story's faction) and floor(u * (Presence + 1)) ambient slots of its
// StructureFaction, u a stable hash of the run seed and the zone's index. A faction whose non-entrance zones of a region hold fewer
// ambient slots than the kinds it fields gets one slot more in each of those zones, nearest its home first and cycling, until they match.
//
// Cards. A faction's hand in a region is dealt from a deck of one card per kind it fields, drawn without replacement and restored whole
// when empty. The first deck goes to its non-entrance ambient slots, so every kind it fields stands outside the entrance; later cards fill
// the rest of those slots, then its story slots, then its entrance slots.
//
// Placement. Its non-entrance ambient slots lie frontier first (farthest from its home), its cards by StationKindData.Ring ascending:
// raw extraction at the frontier and the chain's heart toward home.
public static class StationDeck
{
    // The faction whose home is nearest the zone.
    public static Faction NearestFaction(Galaxy galaxy, GalaxyZone zone) =>
        galaxy.Factions.MinBy(faction => galaxy.HomeZones[faction].Distance[zone]);

    // How far the zone lies inside its nearest faction's influence, plus one.
    public static int Presence(Galaxy galaxy, GalaxyZone zone)
    {
        var nearest = NearestFaction(galaxy, zone);
        return galaxy.InfluenceOf(nearest) - galaxy.HomeZones[nearest].Distance[zone] + 1;
    }

    // In a galaxy with a gate antagonist that faction raids by DemoPressure's curve; inside its grace its stations and turrets are as
    // absent as its ships, so the zone's structures belong to the nearest faction that is not the antagonist.
    public static Faction StructureFaction(Galaxy galaxy, GalaxyZone zone)
    {
        var nearest = NearestFaction(galaxy, zone);
        var antagonist = galaxy.Antagonist;
        return antagonist != null && nearest == antagonist && DemoPressure.InGrace(galaxy, zone)
            ? galaxy.Factions.Where(faction => faction != antagonist).MinBy(faction => galaxy.HomeZones[faction].Distance[zone])
            : nearest;
    }

    // Every zone's cards by zone index: its story stations' cards first, in Locations order, then its ambient ones.
    public static StationCard[][] Deal(Galaxy galaxy, CultCache catalog, Action<string> log = null)
    {
        var zones = galaxy.Zones;
        var structure = zones.Select(zone => StructureFaction(galaxy, zone)).ToArray();
        var stories = zones.Select(zone => zone.Locations.Where(story => story.Type == LocationType.Station).ToArray()).ToArray();
        // The zone's ambient slot count: u in [0, 1) from the run seed and the zone's index, scaled by presence + 1 and floored,
        // a negative count reading 0.
        var slots = zones.Select((zone, index) =>
            Math.Max(0, (int) Math.Floor($"{galaxy.Seed}:station-slots:{index}".StableHash() / 4294967296.0 * (Presence(galaxy, zone) + 1)))).ToArray();

        var pools = new Dictionary<string, CultRecordRef<StationKindData>[]>(StringComparer.Ordinal);
        string KeyOf(Faction faction) => faction == null ? "" : catalog.RefOf(faction).Key.Value;
        CultRecordRef<StationKindData>[] PoolOf(Faction faction)
        {
            var key = KeyOf(faction);
            if (!pools.TryGetValue(key, out var pool)) pools[key] = pool = StationKinds.PoolOf(catalog, faction, log);
            return pool;
        }

        var regions = Enumerable.Range(0, zones.Length).GroupBy(z => zones[z].Province.Region).OrderBy(group => group.Key)
            .Select(group => (group.Key, Members: group.ToArray())).ToArray();

        // A thin territory gets slots first, so every deal below counts the slots a zone really holds.
        foreach (var (_, members) in regions)
            foreach (var group in members.Where(z => zones[z] != galaxy.Entrance).GroupBy(z => structure[z]))
            {
                var needed = PoolOf(group.Key).Length;
                var total = group.Sum(z => slots[z]);
                var nearestFirst = group.OrderBy(z => galaxy.HomeZones[group.Key].Distance[zones[z]]).ThenBy(z => z).ToArray();
                for (var k = 0; total < needed; k = (k + 1) % nearestFirst.Length, total++) slots[nearestFirst[k]]++;
            }

        var told = stories.Select(zone => new StationCard[zone.Length]).ToArray();
        var ambient = slots.Select(count => new StationCard[count]).ToArray();
        foreach (var (region, members) in regions)
            foreach (var faction in members.SelectMany(z => stories[z].Select(story => story.Faction)).Concat(members.Select(z => structure[z]))
                         .Distinct().OrderBy(KeyOf, StringComparer.Ordinal))
            {
                // A slot is (zone, place): the slot's number in the zone's ambient cards, or the story's index in its zone.
                var outside = members.Where(z => zones[z] != galaxy.Entrance && structure[z] == faction)
                    .SelectMany(z => Enumerable.Range(0, slots[z]).Select(k => (zone: z, place: k)))
                    .OrderByDescending(slot => galaxy.HomeZones[faction].Distance[zones[slot.zone]]).ThenBy(slot => slot.zone).ThenBy(slot => slot.place).ToArray();
                var story = members.SelectMany(z => stories[z].Select((entry, s) => (zone: z, place: s, entry.Faction)).Where(slot => slot.Faction == faction))
                    .Select(slot => (slot.zone, slot.place)).ToArray();
                var entrance = members.Where(z => zones[z] == galaxy.Entrance && structure[z] == faction)
                    .SelectMany(z => Enumerable.Range(0, slots[z]).Select(k => (zone: z, place: k))).ToArray();
                var count = outside.Length + story.Length + entrance.Length;
                if (count == 0) continue;

                var hand = Hand(PoolOf(faction), $"{galaxy.Seed}:station-deal:{region}:{KeyOf(faction)}", count);
                var frontierFirst = hand.Take(outside.Length).OrderBy(kind => kind.IsSet() ? catalog.Get(kind)?.Ring ?? 0 : 0).ToArray();
                for (var i = 0; i < outside.Length; i++) ambient[outside[i].zone][outside[i].place] = new StationCard(faction, frontierFirst[i]);
                for (var i = 0; i < story.Length; i++) told[story[i].zone][story[i].place] = new StationCard(faction, hand[outside.Length + i]);
                for (var i = 0; i < entrance.Length; i++) ambient[entrance[i].zone][entrance[i].place] = new StationCard(faction, hand[outside.Length + story.Length + i]);
            }
        return told.Select((cards, z) => cards.Concat(ambient[z]).ToArray()).ToArray();
    }

    // n kinds drawn from a deck of one card per pool kind, each draw one weighted pick at a site named by the run, region, faction and
    // the draw's place over the cards remaining; the deck is restored whole when it runs out. An empty pool deals unset kinds.
    private static CultRecordRef<StationKindData>[] Hand(CultRecordRef<StationKindData>[] pool, string site, int n)
    {
        var hand = new CultRecordRef<StationKindData>[n];
        if (pool.Length == 0) return hand;
        var remaining = pool.Select(_ => 1.0).ToArray();
        for (var draw = 0; draw < n; draw++)
        {
            if (remaining.Sum() <= 0) remaining = pool.Select(_ => 1.0).ToArray();
            var card = FieldKinds.Pick($"{site}:{draw}", remaining);
            remaining[card] = 0;
            hand[draw] = pool[card];
        }
        return hand;
    }
}
