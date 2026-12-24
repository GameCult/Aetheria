using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;

// What a station is for: one authored catalog record per kind (mining, trade-hub, shipyard...). The catalog's list of
// these records is the one list of station kinds. A kind names no hull: the hull names its kind (HullData.Kind), and
// which hull a faction builds for a kind is derived from the products that faction makes (StationKinds), so a package can
// add a faction's model of a kind without editing any kind record. Records are keyed station-kind:<id>.
[CultDocument("aetheria.stationkinddata", "1"), MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class StationKindData
{
    [CultName, JsonProperty("name"), Key(0)]
    public string Name;

    [JsonProperty("description"), Key(1)]
    public string Description;

    // A faction with no model of this kind builds the stand-in's hull and the station stays this kind. Ignored once the
    // faction offers a model of this kind.
    [JsonProperty("standIns"), Key(2)]
    public List<StationKindStandIn> StandIns = new List<StationKindStandIn>();

    // The facility gear a station of this kind is fitted with (ruling installed-gear-decides-what-a-station-buys). Records written
    // before key 3 read it empty.
    [JsonProperty("facilities"), Key(3)]
    public List<CultRecordRef<ItemData>> Facilities = new List<CultRecordRef<ItemData>>();

    // Which ring of a faction's territory this kind sits in: 0 at its frontier, higher toward its home (StationDeck places a
    // faction's stations by it). A placement knob like a price (ruling economy-numbers-are-sim-tuned-knobs), authored by the
    // StationRings economy batch. Records written before key 4 read 0.
    [JsonProperty("ring"), Key(4)]
    public int Ring;

    // Generation-time faction habitation module defaults for stations of this kind. Records written before key 5 read it empty.
    [JsonProperty("habitationDefaults"), Key(5)]
    public List<StationKindHabitation> HabitationDefaults = new List<StationKindHabitation>();

    public static CultRecordKey KeyOf(string id) => new CultRecordKey("station-kind:" + id);
}

[MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class StationKindStandIn
{
    [JsonProperty("faction"), Key(0)]
    public CultRecordRef<Faction> Faction;

    // The kind whose model this faction builds in place of the owning kind's.
    [JsonProperty("kind"), Key(1)]
    public CultRecordRef<StationKindData> Kind;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(2)] [CultElementId] public string Id = "";
}

[MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class StationKindHabitation
{
    [JsonProperty("faction"), Key(0)]
    public CultRecordRef<Faction> Faction;

    // The habitation module this faction seats on its stations of this kind at generation time.
    [JsonProperty("module"), Key(1)]
    public CultRecordRef<ItemData> Module;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(2)] [CultElementId] public string Id = "";
}

// The one owner of which kinds a faction builds, which kind a station gets, and which hull kind stands in.
public static class StationKinds
{
    // The kinds this faction can place: those of the station hulls its products offer, and those that stand in for it.
    // Ordered by key so a choice never depends on store order. Empty for no faction.
    public static CultRecordRef<StationKindData>[] KindsOf(CultCache catalog, Faction faction)
    {
        if (faction == null) return Array.Empty<CultRecordRef<StationKindData>>();
        var kinds = new HashSet<string>(OfferedStationHulls(catalog, faction).Select(hull => hull.Kind.Key.Value), StringComparer.Ordinal);
        foreach (var kind in catalog.GetAll<StationKindData>())
            if (kind.StandIns.Any(standIn => catalog.Get(standIn.Faction) == faction))
                kinds.Add(catalog.RefOf(kind).Key.Value);
        return Ordered(kinds);
    }

    // The kinds this faction places that a station can be drawn for: those whose hull kind (its own model, else its stand-in's) some
    // maker offers. A stand-in whose model has not landed leaves its kind out.
    public static CultRecordRef<StationKindData>[] FieldableKindsOf(CultCache catalog, Faction faction) =>
        KindsOf(catalog, faction).Where(kind => HasModel(catalog, faction, kind) || LiveStandIn(catalog, faction, kind).IsSet()).ToArray();

    // The kinds a faction's stations are dealt from (StationDeck): those it can field. A kind the faction places but cannot field
    // (neither its own model nor a stand-in's hull kind is carried by any offered station hull) is not in the pool; a faction left
    // with no kind to field falls back to any kind some offered station hull carries, logged, and the hull draw then falls back to any
    // maker. Empty when the catalog offers none. Ordered by key, and it draws nothing.
    public static CultRecordRef<StationKindData>[] PoolOf(CultCache catalog, Faction faction, Action<string> log = null)
    {
        var pool = FieldableKindsOf(catalog, faction);
        if (pool.Length > 0) return pool;
        pool = Ordered(OfferedKinds(catalog));
        if (pool.Length > 0) log?.Invoke($"{faction?.Name ?? "This galaxy"} builds no station kind it can field; placing a station of any kind some maker offers.");
        return pool;
    }

    // The kind of hull a faction builds for a station kind: the kind itself when the faction offers a model of it (a model
    // wins over a stale stand-in), else the kind its stand-in names when some maker offers that, else the kind itself (the hull
    // draw then falls back to any maker).
    public static CultRecordRef<StationKindData> HullKindFor(CultCache catalog, Faction faction, CultRecordRef<StationKindData> kind)
    {
        if (!kind.IsSet() || HasModel(catalog, faction, kind)) return kind;
        var standIn = LiveStandIn(catalog, faction, kind);
        return standIn.IsSet() ? standIn : kind;
    }

    private static bool HasModel(CultCache catalog, Faction faction, CultRecordRef<StationKindData> kind) =>
        OfferedStationHulls(catalog, faction).Any(hull => hull.Kind.Key.Equals(kind.Key));

    // The kind the faction's stand-in names for this kind, when some maker offers a hull of it; else unset.
    private static CultRecordRef<StationKindData> LiveStandIn(CultCache catalog, Faction faction, CultRecordRef<StationKindData> kind)
    {
        var standIn = catalog.Get(kind)?.StandIns.FirstOrDefault(entry => catalog.Get(entry.Faction) == faction);
        return standIn != null && standIn.Kind.IsSet() && OfferedKinds(catalog).Contains(standIn.Kind.Key.Value) ? standIn.Kind : default;
    }

    // A recipe facility: facility gear a station runs recipes on. The hardpoint type says where it mounts, FacilityData says it runs
    // recipes.
    public static bool IsRecipeFacility(ItemData item) =>
        item is GearData gear && gear.HardpointType == HardpointType.Facility && gear.Behaviors != null && gear.Behaviors.Any(behavior => behavior is FacilityData);

    // Crew Quarters: the station plant that houses a station's crew, Facility gear holding HabitationData. Every station carries one, on a
    // Facility row of its own (ruling station-facilities-on-typed-mounts), so the row count of a hull is its kind's facilities plus one.
    public static bool IsCrewQuarters(ItemData item) =>
        item is GearData gear && gear.HardpointType == HardpointType.Facility && gear.Behaviors != null && gear.Behaviors.Any(behavior => behavior is HabitationData);

    // Workshop: station plant that disassembles, retrofits, and reassembles docked ship items. Excluded from IsRecipeFacility so
    // workshops never enter Tooling.Deal or RegionClock.
    public static bool IsWorkshop(ItemData item) =>
        item is GearData gear && gear.HardpointType == HardpointType.Facility && gear.Behaviors != null && gear.Behaviors.Any(behavior => behavior is WorkshopData);

    // What a station of the kind installs on its Facility rows, in the order rows are counted and seated: the kind's facilities, largest
    // shape first then by name, then the habitation module — the faction's HabitationDefaults entry if matched (replacing any
    // IsCrewQuarters design in Facilities), else any IsCrewQuarters already in Facilities, else the first unclaimed IsCrewQuarters
    // design by name (falling back to the first IsCrewQuarters by name if all are claimed). The one owner of that list, read by
    // FacilityRoomFaults and LoadoutGenerator.EquipFacilities. A null kind has only the fallback quarters.
    public static EquippableItemData[] InstalledDesigns(CultCache catalog, StationKindData kind, Faction faction = null)
    {
        var designs = (kind?.Facilities ?? new List<CultRecordRef<ItemData>>()).Select(facility => catalog.Get(facility)).OfType<EquippableItemData>()
            .OrderByDescending(design => design.Shape.Coordinates.Length).ThenBy(design => design.Name, StringComparer.Ordinal).ToList();
        var factionDefault = faction != null && kind?.HabitationDefaults != null
            ? kind.HabitationDefaults.FirstOrDefault(entry => catalog.Get(entry.Faction) == faction)
            : null;
        var defaultModule = factionDefault != null ? catalog.Get(factionDefault.Module) as EquippableItemData : null;
        if (defaultModule != null)
        {
            designs.RemoveAll(IsCrewQuarters);
            designs.Add(defaultModule);
        }
        else if (!designs.Any(IsCrewQuarters))
        {
            var quarters = FallbackHabitationDesign(catalog);
            if (quarters != null) designs.Add(quarters);
        }
        return designs.ToArray();
    }

    private static EquippableItemData FallbackHabitationDesign(CultCache catalog)
    {
        var allQuarters = catalog.GetAll<EquippableItemData>()
            .Where(IsCrewQuarters)
            .OrderBy(design => design.Name, StringComparer.Ordinal)
            .ToArray();
        if (allQuarters.Length == 0) return null;
        var claimed = new HashSet<CultRecordKey>();
        foreach (var kind in catalog.GetAll<StationKindData>())
        {
            if (kind.Facilities != null)
                foreach (var facility in kind.Facilities)
                    if (facility.IsSet()) claimed.Add(facility.Key);
            if (kind.HabitationDefaults != null)
                foreach (var entry in kind.HabitationDefaults)
                    if (entry.Module.IsSet()) claimed.Add(entry.Module.Key);
        }
        return allQuarters.FirstOrDefault(design => !claimed.Contains(catalog.RefOf(design).Key)) ?? allQuarters[0];
    }

    // Every offered station hull takes the facilities of every kind (and faction habitation default) it serves, one station at a time
    // (a station is one kind, so the designs of one (kind, faction) each take a distinct Facility row; two kinds may share a row). A hull
    // of kind H serves (H, null) and every (kind, faction) whose hull kind is H (HullKindFor). One line per design that finds no row,
    // naming the hull, the kind and the design, ordered deterministically without duplicate lines. Reads the catalog and nothing else.
    public static string[] FacilityRoomFaults(CultCache catalog)
    {
        var served = new Dictionary<string, HashSet<(string KindKey, Faction Faction)>>(StringComparer.Ordinal);
        void AddServed(string hullKind, string kindKey, Faction faction)
        {
            if (!served.TryGetValue(hullKind, out var pairs))
                served[hullKind] = pairs = new HashSet<(string KindKey, Faction Faction)>();
            pairs.Add((kindKey, faction));
        }

        foreach (var faction in catalog.GetAll<Faction>())
            foreach (var kind in KindsOf(catalog, faction))
                AddServed(HullKindFor(catalog, faction, kind).Key.Value, kind.Key.Value, faction);

        foreach (var kind in catalog.GetAll<StationKindData>())
        {
            if (kind.HabitationDefaults == null) continue;
            var kindRef = catalog.RefOf(kind);
            foreach (var entry in kind.HabitationDefaults)
            {
                var faction = catalog.Get(entry.Faction);
                if (faction == null) continue;
                AddServed(HullKindFor(catalog, faction, kindRef).Key.Value, kindRef.Key.Value, faction);
            }
        }

        var faults = new List<(string Hull, string Kind, string Line)>();
        foreach (var hull in DrawableStationProducts(catalog).Select(entry => entry.hull).Distinct().OrderBy(hull => hull.Name, StringComparer.Ordinal))
        {
            var own = hull.Kind.Key.Value;
            var pairs = new HashSet<(string KindKey, Faction Faction)>(
                served.TryGetValue(own, out var found) ? found : Enumerable.Empty<(string KindKey, Faction Faction)>())
            {
                (own, null)
            };
            foreach (var (kindKey, faction) in pairs
                .OrderBy(pair => pair.KindKey, StringComparer.Ordinal)
                .ThenBy(pair => pair.Faction == null ? string.Empty : catalog.RefOf(pair.Faction).Key.Value, StringComparer.Ordinal))
            {
                var kind = catalog.Get<StationKindData>(new CultRecordKey(kindKey));
                if (kind == null) continue;
                var rows = hull.Hardpoints.Where(hardpoint => hardpoint.Type == HardpointType.Facility).ToList();
                foreach (var design in InstalledDesigns(catalog, kind, faction))
                {
                    var row = rows.FirstOrDefault(hardpoint => hardpoint.Takes(design));
                    if (row != null) rows.Remove(row);
                    else faults.Add((hull.Name, kindKey, $"Station hull '{hull.Name}' has no free Facility row that takes {design.Name}, a facility of station kind '{kind.Name}'."));
                }
            }
        }
        return faults
            .OrderBy(fault => fault.Hull, StringComparer.Ordinal)
            .ThenBy(fault => fault.Kind, StringComparer.Ordinal)
            .ThenBy(fault => fault.Line, StringComparer.Ordinal)
            .Select(fault => fault.Line)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    // What is wrong with a hull's station facts, or null: a Station hull names a kind the catalog holds, and no other hull names one
    // or carries a Facility row.
    // The one rule, applied to the catalog on Open and to each mod package on Compose.
    public static string HullKindFault(CultCache catalog, HullData hull)
    {
        if (hull.HullType == HullType.Station)
        {
            if (!hull.Kind.IsSet())
                return $"Station hull '{hull.Name}' has no Kind; a station hull names the station kind it is built to be.";
            if (catalog.Get(hull.Kind) == null)
                return $"Station hull '{hull.Name}' Kind names no station kind this catalog holds.";
        }
        else
        {
            if (hull.Kind.IsSet())
                return $"Hull '{hull.Name}' is a {hull.HullType} and names a Kind; only a station hull has one.";
            if (hull.Hardpoints != null && hull.Hardpoints.Any(hardpoint => hardpoint.Type == HardpointType.Facility))
                return $"Hull '{hull.Name}' is a {hull.HullType} and has a Facility row; only a station hull takes facilities.";
        }
        return null;
    }

    // Open refuses a malformed kind catalog, naming the record and field. Every Station hull names a kind the catalog holds
    // and no other hull names one; every stand-in names a faction and a kind the catalog holds, is never its own kind, and
    // does not stand on another stand-in for the same faction (one hop). A caller that gives kindlessStation is the owner
    // of the catalog being repaired: a Station hull with no Kind is reported to it by name instead of refused.
    public static void Validate(CultCache catalog, Action<string> kindlessStation = null)
    {
        foreach (var hull in catalog.GetAll<HullData>())
        {
            var fault = HullKindFault(catalog, hull);
            if (fault == null) continue;
            if (kindlessStation != null && hull.HullType == HullType.Station && !hull.Kind.IsSet()) kindlessStation(fault);
            else throw new InvalidOperationException(fault);
        }
        foreach (var kind in catalog.GetAll<StationKindData>())
        {
            var self = catalog.RefOf(kind).Key;
            for (var i = 0; i < kind.StandIns.Count; i++)
            {
                var entry = kind.StandIns[i];
                var at = $"Station kind '{kind.Name}' StandIns[{i}]";
                var faction = catalog.Get(entry.Faction);
                if (faction == null) throw new InvalidOperationException($"{at}.Faction names no faction this catalog holds.");
                var other = catalog.Get(entry.Kind);
                if (other == null) throw new InvalidOperationException($"{at}.Kind names no station kind this catalog holds.");
                if (entry.Kind.Key.Equals(self)) throw new InvalidOperationException($"{at}.Kind is the kind itself; a kind cannot stand in for itself.");
                if (other.StandIns.Any(next => catalog.Get(next.Faction) == faction))
                    throw new InvalidOperationException($"{at}.Kind stands in for the same faction itself; a stand-in is one hop.");
            }
            if (kind.HabitationDefaults == null) continue;
            var seenFactions = new HashSet<Faction>();
            for (var i = 0; i < kind.HabitationDefaults.Count; i++)
            {
                var entry = kind.HabitationDefaults[i];
                var at = $"Station kind '{kind.Name}' HabitationDefaults[{i}]";
                var faction = catalog.Get(entry.Faction);
                if (faction == null) throw new InvalidOperationException($"{at}.Faction names no faction this catalog holds.");
                if (!seenFactions.Add(faction)) throw new InvalidOperationException($"{at}.Faction duplicates an earlier faction on this station kind.");
                var module = catalog.Get(entry.Module);
                if (module == null) throw new InvalidOperationException($"{at}.Module names no item this catalog holds.");
                if (!IsCrewQuarters(module)) throw new InvalidOperationException($"{at}.Module '{module.Name}' is not a habitation module.");
            }
        }
    }

    // The hull kinds some maker offers: the pool a station can always be drawn from.
    private static HashSet<string> OfferedKinds(CultCache catalog) =>
        new HashSet<string>(DrawableStationProducts(catalog).Select(entry => entry.hull.Kind.Key.Value), StringComparer.Ordinal);

    private static IEnumerable<HullData> OfferedStationHulls(CultCache catalog, Faction faction) =>
        DrawableStationProducts(catalog).Where(entry => catalog.Get(entry.product.Manufacturer) == faction).Select(entry => entry.hull);

    // The station hulls a hull draw can reach (LoadoutGenerator.IsDrawable, the one definition), with the product that sells each.
    private static IEnumerable<(FactionProductData product, HullData hull)> DrawableStationProducts(CultCache catalog) =>
        catalog.GetAll<FactionProductData>()
            .Select(product => (product, hull: catalog.Get(product.Design) as HullData))
            .Where(entry => entry.hull != null && entry.hull.HullType == HullType.Station && entry.hull.Kind.IsSet() &&
                LoadoutGenerator.IsDrawable(catalog, entry.product, entry.hull));

    private static CultRecordRef<StationKindData>[] Ordered(IEnumerable<string> keys) =>
        keys.OrderBy(key => key, StringComparer.Ordinal).Select(key => new CultRecordRef<StationKindData>(new CultRecordKey(key))).ToArray();
}
