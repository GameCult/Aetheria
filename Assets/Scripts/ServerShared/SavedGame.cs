using System;
using System.Collections.Generic;
using System.Linq;
using Aetheria.Aetherlight;
using GameCult.Caching;
using MessagePack;
using CultMath;
using static CultMath.math;

// CompatibleSchemaIds accepts dropping retired Key(11) so RunSave.Replace/Clear can overwrite pre-Key(11) run.cc saves.
[CultDocument("aetheria.savedgame", "1", CompatibleSchemaIds = new[] { "sha256:18cb398c1d95866591850cf901766326d5aaef57b788e5046dca862287bcd222", "sha256:05557a6b3be985253b9b3634546dc66c75388b17c91c054bfff13f5e096ce810" }), CultGlobal, MessagePackObject]
public class SavedGame
{
    [Key(0)]
    public CultRecordRef<SavedZone>[] Zones;

    [Key(1)]
    public CultRecordRef<Faction>[] Factions;

    [Key(2)]
    public Dictionary<int, int> HomeZones;

    [Key(3)]
    public Dictionary<int, int> BossZones;

    [Key(4)]
    public int Entrance;

    [Key(5)]
    public int Exit;

    [Key(6)]
    public int CurrentZone;

    [Key(7)]
    public int CurrentZoneEntity;

    [Key(8)]
    public SectorBackgroundSettings Background;

    [Key(9)]
    public int[] DiscoveredZones;

    [Key(10)]
    public SavedActionBarBinding[] ActionBarBindings;

    // Key(11): retired, do not reuse (a retired run-mode flag)

    // Read only by a save written before Standings: its entries follow galaxy.Factions order, not Factions order, so
    // Galaxy trusts it only when the two orders cannot differ (see Galaxy's save constructor).
    [Key(12)]
    public FactionRelationship[] Relationships;

    [Key(13)]
    public int Credits;

    // The run's seed (Galaxy.Seed), minted once by GalaxyStage.SeedFrom. Written only by RunSave.Capture and read only
    // by Galaxy's save constructor; 0 in a save written before run-seed, which then rolls name-only drops.
    [Key(14)]
    public uint Seed;

    // The run's resource provinces (Galaxy.Provinces): each province's seed zone index and its type. Written only by
    // RunSave.Capture and read only by Galaxy's save constructor; null in a save written before ore geography, which then
    // gets Regions, Partition and Deal from its saved graph, boss zones, Exit and seed.
    [Key(15)]
    public List<SavedProvince> Provinces;

    // Each faction's standing, keyed by the faction itself so no list order can misplace it. Written by RunSave.Capture;
    // null in a save written before it, which then reads Relationships.
    [Key(16)]
    public List<SavedStanding> Standings;

    // Galaxy.InfluenceScale: every zone generated after Continue reads it (ZoneGenerator's factionPresence). Written only
    // by RunSave.Capture and read only by Galaxy's save constructor, which refuses a save without one (0).
    [Key(17)]
    public float InfluenceScale;

    // Galaxy.Antagonist: the faction whose gate the galaxy has, the scope and source of the demo's raids, which every zone
    // generated after Continue reads. Written only by RunSave.Capture and read only by Galaxy's save constructor; unset means
    // no gate antagonist, set but not one of Factions refuses Continue. Keyed by the record, as Standings is.
    [Key(18)]
    public CultRecordRef<Faction> Antagonist;

    // The zones the player has entered (Galaxy.VisitedZones), as indices into Zones. Written only by RunSave.Capture and
    // read only by Galaxy's save constructor; null in a save written before it, which read a pack as a visit.
    [Key(19)]
    public int[] VisitedZones;
}

[MessagePackObject]
public class SavedStanding
{
    [Key(0)]
    public CultRecordRef<Faction> Faction;

    [Key(1)]
    public FactionRelationship Relationship;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(2)] [CultElementId] public string Id = "";
}

[MessagePackObject]
public class SavedProvince
{
    [Key(0)]
    public int Seed;

    [Key(1)]
    public CultRecordRef<ProvinceData> Type;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(2)] [CultElementId] public string Id = "";
}

// The run's lifecycle over the run store. Only Commit creates SavedGame, SavedZone and ProvenanceLedger records;
// the ledger is the fifth run record.
public static class RunSave
{
    // The live run as plain documents. Writes nothing.
    public static (SavedGame Game, SavedZone[] Zones) Capture(CultCache cache, Galaxy galaxy, Zone currentZone,
        Entity currentEntity, SavedActionBarBinding[] actionBar, int credits)
    {
        var factions = galaxy.HomeZones.Keys.ToArray();
        var game = new SavedGame
        {
            DiscoveredZones = galaxy.DiscoveredZones.Select(dz => Array.IndexOf(galaxy.Zones, dz)).ToArray(),
            VisitedZones = galaxy.VisitedZones.Select(vz => Array.IndexOf(galaxy.Zones, vz)).ToArray(),
            Background = galaxy.Background,
            Factions = factions.Select(f => cache.RefOf(f)).ToArray(),
            Standings = galaxy.Factions.Select(f => new SavedStanding
                {Faction = cache.RefOf(f), Relationship = galaxy.FactionRelationships[f]}).ToList(),
            HomeZones = galaxy.HomeZones.ToDictionary(
                x => Array.IndexOf(factions, x.Key),
                x => Array.IndexOf(galaxy.Zones, x.Value)),
            BossZones = galaxy.BossZones.ToDictionary(
                x => Array.IndexOf(factions, x.Key),
                x => Array.IndexOf(galaxy.Zones, x.Value)),
            CurrentZone = Array.FindIndex(galaxy.Zones, zone => zone.Contents == currentZone),
            CurrentZoneEntity = currentZone.Entities.IndexOf(currentEntity),
            Entrance = Array.IndexOf(galaxy.Zones, galaxy.Entrance),
            Exit = Array.IndexOf(galaxy.Zones, galaxy.Exit),
            InfluenceScale = galaxy.InfluenceScale,
            Antagonist = galaxy.Antagonist == null ? default : cache.RefOf(galaxy.Antagonist),
            ActionBarBindings = actionBar,
            Credits = credits,
            Seed = galaxy.Seed
        };

        // Every zone of a run is live, and a save holds a copy of each: the live stacks and runs keep changing after it.
        var zones = galaxy.Zones.Select(zone => new SavedZone
        {
            Name = zone.Name,
            Position = zone.Position,
            AdjacentZones = zone.AdjacentZones.Select(az => Array.IndexOf(galaxy.Zones, az)).ToArray(),
            Factions = zone.Factions.Select(f => Array.IndexOf(factions, f)).ToArray(),
            Contents = (zone.Contents ?? throw new InvalidOperationException($"Zone {zone.Name} has no live contents to save.")).Snapshot(),
            Owner = zone.Owner == null ? -1 : Array.IndexOf(factions, zone.Owner),
            LastSeen = zone.LastSeen, // never mutated, so the save may share it
            Province = Array.IndexOf(galaxy.Zones, zone.Province.Seed)
        }).ToArray();
        game.Provinces = galaxy.Provinces.Select(province => new SavedProvince
            {Seed = Array.IndexOf(galaxy.Zones, province.Seed), Type = province.Type}).ToList();
        return (game, zones);
    }

    // Continue's gate: every design a saved run names (each zone's items and each minted lot) must be one this catalog
    // holds. A run made with a mod that is no longer installed is refused, naming the mod ships, before any scene is
    // built; the save is never edited to fit.
    public static void RequireDesigns(CultCache cache, SavedGame game)
    {
        var designs = new List<CultRecordKey>();
        foreach (var zoneRef in game.Zones ?? Array.Empty<CultRecordRef<SavedZone>>())
        {
            var where = zoneRef.Key.Value;
            var zone = cache.Get(zoneRef) ?? throw MalformedSave($"zone {where} has no record");
            // A zone's contents are null only in a save from before the region was live (RunStart.Materialize fills it).
            foreach (var pack in (zone.Contents?.Entities ?? new List<EntityPack>()).Concat(zone.LastSeen?.Entities ?? new List<EntityPack>()))
                foreach (var item in EntitySerializer.Items(pack))
                    designs.Add((item ?? throw MalformedSave($"an item in {where} is null")).Data.Key);
        }
        foreach (var (number, lot) in Lots(cache).Lots ?? throw MalformedSave("the lot ledger has no lots"))
            designs.Add((lot ?? throw MalformedSave($"lot {number} is null")).Design.Key);
        var named = designs.Where(key => key.IsSet()).Distinct()
            .Where(key => cache.Get<ItemData>(key) == null)
            .Select(key => key.Value).OrderBy(key => key, StringComparer.Ordinal).ToArray();
        if (named.Length == 0) { RequireLayouts(cache, game); return; }
        const string modHull = "mod-hull:";
        var mods = named.Where(key => key.StartsWith(modHull, StringComparison.Ordinal)).Select(key => key.Substring(modHull.Length)).ToArray();
        var others = named.Where(key => !key.StartsWith(modHull, StringComparison.Ordinal)).ToArray();
        throw new InvalidOperationException("This run names designs the catalog no longer holds" +
            (mods.Length > 0 ? $"; missing mod ships: {string.Join(", ", mods)}" : "") +
            (others.Length > 0 ? $"; missing other designs: {string.Join(", ", others)}" : "") +
            ". Reinstall them, or start a new game.");
    }

    // Continue's second gate: a hull's cells or hardpoints edited under a saved run must still hold what the run
    // equipped on it (a package edited in place keeps its key, so the design check above passes). Each saved piece of
    // gear must sit where equipping would accept it on the hull as the catalog holds it now, by the same rules
    // (HardpointData.TakesAt for hardpoint gear, interior cells for tools); occupancy is not rechecked, the save
    // carries only what equipping admitted.
    private static void RequireLayouts(CultCache cache, SavedGame game)
    {
        var moved = new SortedSet<string>(StringComparer.Ordinal);
        bool Fits(Shape interiorCells, IReadOnlyList<HardpointData> hardpoints, int2 position, EquippableItem item)
        {
            if (item == null || !item.Data.Key.IsSet() || !(cache.Get<ItemData>(item.Data.Key) is EquippableItemData design))
                return true;
            if (design.HardpointType == HardpointType.Hull) return true;
            return design.HardpointType == HardpointType.Tool
                ? design.Shape.Coordinates.All(cell => interiorCells[position + design.Shape.Rotate(cell, item.Rotation)])
                : hardpoints != null && hardpoints.Any(hardpoint => hardpoint.TakesAt(design, position - hardpoint.Position));
        }
        void Check(EntityPack pack)
        {
            if (pack.Hull != null && pack.Hull.Data.Key.IsSet() && cache.Get<ItemData>(pack.Hull.Data.Key) is HullData hull)
            {
                HullPartData FindPart(string partId) =>
                    hull.Parts?.FirstOrDefault(p => p != null && string.Equals(p.Id, partId, StringComparison.Ordinal));
                bool CheckBays((int2 position, EquippableItem item)[] bays, string[] partIds)
                {
                    if (bays == null) return true;
                    for (var i = 0; i < bays.Length; i++)
                    {
                        var (position, item) = bays[i];
                        if (item == null || !item.Data.Key.IsSet() || !(cache.Get<ItemData>(item.Data.Key) is EquippableItemData))
                            continue;
                        var partId = partIds != null && i < partIds.Length ? partIds[i] : null;
                        if (string.IsNullOrEmpty(partId))
                        {
                            if (!Fits(hull.InteriorCells, hull.Hardpoints, position, item)) return false;
                        }
                        else
                        {
                            var part = FindPart(partId);
                            if (part == null) return false;
                            if (!Fits((part.Shape ?? new Shape()).Shrink(), part.Hardpoints, position, item)) return false;
                        }
                    }
                    return true;
                }

                bool GridMismatch(Array grid, Shape shape) =>
                    grid != null && grid.Length > 0 && shape != null &&
                    (grid.GetLength(0) != shape.Width || grid.GetLength(1) != shape.Height);

                if (GridMismatch(pack.Conductivity, hull.Shape) ||
                    GridMismatch(pack.Temperature, hull.Shape) ||
                    GridMismatch(pack.Armor, hull.Shape) ||
                    GridMismatch(pack.CoreInnerArmor, hull.Shape))
                    moved.Add(hull.Name);

                if (pack.Equipment != null)
                    foreach (var (position, item) in pack.Equipment)
                        if (!Fits(hull.InteriorCells, hull.Hardpoints, position, item)) moved.Add(hull.Name);
                if (pack.PartStates != null)
                    foreach (var partPack in pack.PartStates)
                    {
                        if (partPack == null) continue;
                        var part = FindPart(partPack.Id);
                        if (part == null)
                        {
                            if (partPack.Equipment != null && partPack.Equipment.Any(e => e.item != null && e.item.Data.Key.IsSet() &&
                                cache.Get<ItemData>(e.item.Data.Key) is EquippableItemData d && d.HardpointType != HardpointType.Hull))
                                moved.Add(hull.Name);
                            continue;
                        }
                        if (GridMismatch(partPack.Conductivity, part.Shape) ||
                            GridMismatch(partPack.Temperature, part.Shape) ||
                            GridMismatch(partPack.Armor, part.Shape) ||
                            GridMismatch(partPack.InnerArmor, part.Shape))
                            moved.Add(hull.Name);
                        if (partPack.Equipment == null || partPack.Equipment.Length == 0) continue;
                        var partInterior = (part.Shape ?? new Shape()).Shrink();
                        foreach (var (position, item) in partPack.Equipment)
                            if (!Fits(partInterior, part.Hardpoints, position, item)) moved.Add(hull.Name);
                    }
                if (!CheckBays(pack.CargoBays, pack.CargoBayParts) || !CheckBays(pack.DockingBays, pack.DockingBayParts))
                    moved.Add(hull.Name);
            }
            if (pack.Children != null)
                foreach (var child in pack.Children) Check(child);
        }
        foreach (var zoneRef in game.Zones ?? Array.Empty<CultRecordRef<SavedZone>>())
            foreach (var pack in cache.Get(zoneRef).Contents?.Entities ?? new List<EntityPack>())
                Check(pack);
        if (moved.Count > 0)
            throw new InvalidOperationException("This run's equipment no longer fits its hulls' layouts; changed hulls: " +
                string.Join(", ", moved) + ". Restore the earlier version of the mod, or start a new game.");
    }

    private static InvalidOperationException MalformedSave(string where) =>
        new InvalidOperationException($"This run's save is malformed: {where}. Start a new game.");

    // The stored ledger, or a fresh empty one when the run has minted nothing yet.
    public static ProvenanceLedger Lots(CultCache cache) => cache.GetGlobal<ProvenanceLedger>() ?? new ProvenanceLedger();

    // The stored narrative run state, or null when no narrative state has been committed yet.
    public static AetherlightRunState Narrative(CultCache cache) => cache.GetGlobal<AetherlightRunState>();

    // The only writer of SavedGame and SavedZone: one Commit to the run store. Zone i lands at savedzone-{i}, stable
    // because a run's zone array is fixed at generation, and every stored SavedZone outside that set is removed. The
    // run store's single-file commit writes its whole view, so orbits and bodies staged by zone generation land too.
    // The ledger lands too, pruned to what the committed zones' entities still reach; the live ledger is untouched.
    // When narrative is null, any existing stored AetherlightRunState is preserved untouched (full game save wiring lands in AL7c).
    public static void Commit(CultCache cache, SavedGame game, IReadOnlyList<SavedZone> zones, ProvenanceLedger lots,
        AetherlightRunState narrative = null)
    {
        var keys = zones.Select((_, i) => new CultRecordKey($"savedzone-{i}")).ToArray();
        var kept = new HashSet<CultRecordKey>(keys);
        var stale = cache.AllStoredDocuments
            .Where(stored => stored.Document is SavedZone && !kept.Contains(stored.Key))
            .Select(stored => stored.Key)
            .ToArray();
        game.Zones = keys.Select(key => new CultRecordRef<SavedZone>(key)).ToArray();
        // Every crafted item roots, Lot 0 included: a crafted item with no lot is corruption and Reachable throws on it.
        // In-flight graded facility runs also root their nonzero consumed InputLots and RoleFill.InputLots so mid-cycle saves keep them.
        // A simple commodity has no lot.
        var craftedItems = zones
            .SelectMany(zone => (zone.Contents?.Entities ?? new List<EntityPack>()).Concat(zone.LastSeen?.Entities ?? new List<EntityPack>()))
            .SelectMany(EntitySerializer.Items)
            .OfType<CraftedItemInstance>()
            .ToArray();
        var roots = craftedItems
            .Select(item => item.Lot)
            .Concat(craftedItems
                .OfType<EquippableItem>()
                .Where(item => item.Run != null)
                .SelectMany(item =>
                    (item.Run.InputLots ?? Array.Empty<int>()).Where(id => id > 0)
                    .Concat((item.Run.RoleFills ?? new List<RoleFill>()).Where(fill => fill != null && fill.InputLot > 0).Select(fill => fill.InputLot))));
        cache.Commit(batch =>
        {
            for (var i = 0; i < keys.Length; i++) batch.Upsert(typeof(SavedZone), zones[i], keys[i]);
            batch.Upsert(game);
            batch.Upsert(lots.Reachable(roots));
            if (narrative != null) batch.Upsert(narrative);
            foreach (var key in stale) batch.Remove(key);
        });
    }

    // Removes every run record (SavedGame, SavedZone, OrbitData, BodyData, ProvenanceLedger, HaulOrderData) in one Commit.
    public static void Clear(CultCache cache) => Remove(cache, Records(cache));

    // A new run replaces the saved one only once it has started: start runs with the saved run still in the store.
    // When it returns a value, the saved run's untouched records go (while any deterministic key overwritten by the new
    // run, such as a scenario HaulOrderData, stays). When it returns null or throws, the records it wrote go and any
    // saved records it overwrote are restored.
    public static T Replace<T>(CultCache cache, Func<T> start) where T : class
    {
        var saved = Snapshot(cache);
        T started = null;
        try
        {
            started = start();
        }
        finally
        {
            if (started != null)
            {
                var current = Snapshot(cache);
                var stale = saved.Values
                    .Where(entry => current.TryGetValue(entry.Key, out var live) && ReferenceEquals(live.Document, entry.Document))
                    .Select(entry => entry.Key)
                    .ToArray();
                Remove(cache, stale);
            }
            else
            {
                Rollback(cache, saved);
            }
        }
        return started;
    }

    // A simulation starts beside the saved run and never replaces it. start runs with the saved run still in the store.
    // When it returns null or throws, the records it wrote go and the saved run stays. When it returns a value, both the
    // value and the Simulation that discards what start wrote come back; the saved run's records are never removed.
    public static (T started, Simulation simulation) Beside<T>(CultCache cache, Func<T> start) where T : class
    {
        var saved = Snapshot(cache);
        T started = null;
        try
        {
            started = start();
        }
        finally
        {
            if (started == null) Rollback(cache, saved);
        }
        return started == null ? (null, null) : (started, new Simulation(saved));
    }

    // The run-record snapshot captured when a simulation began: everything else in the run store is the simulation's.
    public sealed class Simulation
    {
        private readonly Dictionary<CultRecordKey, SavedRecord> _saved;

        internal Simulation(Dictionary<CultRecordKey, SavedRecord> saved) => _saved = saved;

        public void Discard(CultCache cache) => Rollback(cache, _saved);
    }

    internal readonly struct SavedRecord
    {
        public readonly CultRecordKey Key;
        public readonly Type Type;
        public readonly object Document;

        public SavedRecord(CultRecordKey key, Type type, object document)
        {
            Key = key;
            Type = type;
            Document = document;
        }
    }

    private static Dictionary<CultRecordKey, SavedRecord> Snapshot(CultCache cache) =>
        cache.AllStoredDocuments
            .Where(stored => IsRunRecord(stored.Descriptor.DocumentType))
            .ToDictionary(
                stored => stored.Key,
                stored => new SavedRecord(stored.Key, stored.Descriptor.DocumentType, stored.Document));

    private static CultRecordKey[] Records(CultCache cache) =>
        cache.AllStoredDocuments
            .Where(stored => IsRunRecord(stored.Descriptor.DocumentType))
            .Select(stored => stored.Key)
            .ToArray();

    private static void Rollback(CultCache cache, Dictionary<CultRecordKey, SavedRecord> saved)
    {
        var current = Snapshot(cache);
        var added = current.Keys.Where(key => !saved.ContainsKey(key)).ToArray();
        var overwritten = saved.Values
            .Where(entry => !current.TryGetValue(entry.Key, out var live) || !ReferenceEquals(live.Document, entry.Document))
            .ToArray();
        cache.Commit(batch =>
        {
            foreach (var key in added) batch.Remove(key);
            foreach (var entry in overwritten) batch.Upsert(entry.Type, entry.Document, entry.Key);
        });
    }

    private static void Remove(CultCache cache, CultRecordKey[] records) =>
        cache.Commit(batch =>
        {
            foreach (var key in records) batch.Remove(key);
        });

    public static bool IsRunRecord(Type documentType) =>
        AetheriaStores.RunTypes.Any(home => home.IsAssignableFrom(documentType));
}

[CultDocument("aetheria.savedzone", "1"), MessagePackObject]
public class SavedZone
{
    [Key(0)]
    public string Name;

    [Key(1)]
    public float2 Position;

    [Key(2)]
    public int[] AdjacentZones;

    [Key(3)]
    public int[] Factions;

    [Key(4)]
    public int Owner;

    [Key(5)]
    public ZonePack Contents;

    // The seed zone index of the zone's province. Written only by RunSave.Capture and read only by Galaxy's save
    // constructor; meaningful only when SavedGame.Provinces is present.
    [Key(6)]
    public int Province;

    // What the player saw of the zone when he last left it (GalaxyZone.LastSeen). Written only by RunSave.Capture and read
    // only by Galaxy's save constructor; null in a save from before it, and for a zone never left.
    [Key(7)]
    public ZonePack LastSeen;
}

[MessagePackObject,
 Union(0, typeof(SavedActionBarConsumableBinding)),
 Union(1, typeof(SavedActionBarGearBinding)),
 Union(2, typeof(SavedActionBarWeaponGroupBinding))
]
public abstract class SavedActionBarBinding
{

    // Element identity: minted by the cache on write; "" means unset.
    [Key(2)] [CultElementId] public string Id = "";
}

[MessagePackObject]
public class SavedActionBarConsumableBinding : SavedActionBarBinding
{
    [Key(0)] public CultRecordRef<ConsumableItemData> Target;
}

[MessagePackObject]
public class SavedActionBarGearBinding : SavedActionBarBinding
{
    [Key(0)] public int EquipmentIndex;
    [Key(1)] public int BehaviorIndex;
}

[MessagePackObject]
public class SavedActionBarWeaponGroupBinding : SavedActionBarBinding
{
    [Key(0)] public int Group;
}
