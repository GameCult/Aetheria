using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using int2 = CultMath.int2;

// A mod ship's visual package: model, anchors, schematic lines. The hull semantics (cells, hardpoints, stats) live in
// the ship's own HullData record beside this one, and HullData.Visual is the only binding between the two.
[CultDocument("aetheria.ship_authoring", "1"), MessagePackObject]
public sealed class ShipAuthoring
{
    [CultName, Key(0)] public string Id;
    // Key 1 held the embedded HullData until S1; it is retired and never reused.
    [Key(2)] public string ModelAsset;
    [Key(3)] public List<ShipAnchor> Anchors = new List<ShipAnchor>();
    [Key(4)] public List<ShipPolyline> SchematicLines = new List<ShipPolyline>();
    // The moving parts of the rig, presentation only (ruling rig-is-presentation): no joint value feeds the simulation.
    [Key(5)] public List<ShipJoint> Joints = new List<ShipJoint>();
}

// A rig joint: a bone of the model's armature. Axes are three floats per degree of freedom, a unit vector in Ship Root
// space at rest (glTF axes, +Y up); Min and Max are that degree of freedom's limits in degrees.
[MessagePackObject]
public sealed class ShipJoint
{
    // The bone's aetheria.id, which is also its GLB node id.
    [Key(0)] public string Id;
    // The nearest joint above this one in the model, or null for a root joint.
    [Key(1)] public string Parent;
    [Key(2)] public float[] Axes;
    [Key(3)] public float[] Min;
    [Key(4)] public float[] Max;

    // Element identity, derived from the bone id so it never changes across rewrites.
    [Key(5)] [CultElementId(nameof(Id))] public string ElementId = "";
}

[MessagePackObject]
public sealed class ShipAnchor
{
    // Stable semantic identity. HullData.Hardpoints[].Transform names this ID for mounts.
    [Key(0)] public string Id;
    // One of: map-icon, hull-collider, shield, tractor, thruster-emitter, weapon-mount,
    // weapon-muzzle, radiator-mesh, or hull-part.
    [Key(1)] public string Role;
    // Stable node ID in the compiled model, never a Blender display name.
    [Key(2)] public string ModelNodeId;
    // Only child roles use ParentId; e.g. a muzzle names its weapon hardpoint.
    [Key(3)] public string ParentId;
    [Key(4)] public int Order;
    // On a weapon-mount anchor: the id of the nearest joint above its node in the model; null or empty is a fixed mount.
    [Key(5)] public string Joint;

    // Element identity, derived from the anchor id so it never changes across rewrites.
    [Key(6)] [CultElementId(nameof(Id))] public string ElementId = "";
}

// Evaluated or baked Grease Pencil stroke coordinates in Blender's right-handed Z-up
// space. The runtime renderer owns its coordinate conversion and camera projection.
[MessagePackObject]
public sealed class ShipPolyline
{
    [Key(0)] public string Layer;
    [Key(1)] public string Material;
    [Key(2)] public float[] Points;
    [Key(3)] public float[] Radii;
    [Key(4)] public float[] Opacities;
    [Key(5)] public bool Cyclic;
    [Key(6)] public float[] Color;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(7)] [CultElementId] public string Id = "";
}

public static class ShipAuthoringStore
{
    // ShipAnchor.Role's vocabulary.
    private static readonly HashSet<string> Roles = new HashSet<string>(StringComparer.Ordinal)
    {
        "map-icon", "hull-collider", "shield", "tractor", "thruster-emitter", "weapon-mount", "weapon-muzzle", "radiator-mesh", "hull-part", "schematic-box"
    };

    // The anchor role a visible hardpoint's mount plays, or null for an internal hardpoint, which has no anchor.
    private static string MountRole(HardpointType type) =>
        type == HardpointType.Thruster ? "thruster-emitter" :
        type == HardpointType.Radiator ? "radiator-mesh" :
        IsWeapon(type) ? "weapon-mount" : null;

    public static bool IsWeapon(HardpointType type) =>
        type == HardpointType.Energy || type == HardpointType.Ballistic || type == HardpointType.Launcher;

    public static CultCache Open(string path, bool writable = false)
    {
        var cache = new CultCache();
        try
        {
            cache.AddBackingStore(new SingleFileMessagePackBackingStore(path, !writable), new[] { typeof(HullData), typeof(ShipAuthoring), typeof(FactionProductData) });
            return cache;
        }
        catch
        {
            cache.Dispose();
            throw;
        }
    }

    // Writes one ship's two records under their deterministic keys, the shape Load expects.
    public static void Write(CultCache cache, HullData hull, ShipAuthoring visual)
    {
        cache.UpsertAsync(typeof(HullData), hull, ShipModCatalog.HullKey(visual.Id)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(ShipAuthoring), visual, ShipModCatalog.AuthoringKey(visual.Id)).GetAwaiter().GetResult();
    }

    // A package's product by one maker, written when a package is made (the key is the ship and the maker); ship-authoring push
    // is the product writer on an existing package, adds, changes and removals alike.
    public static void WriteProduct(CultCache cache, string shipId, FactionProductData product) =>
        cache.UpsertAsync(typeof(FactionProductData), product, ShipModCatalog.ProductKey(shipId, product.Manufacturer.Key)).GetAwaiter().GetResult();

    // A new mod hull that flies like a shipped one. Every member of the reference is copied through the type's own
    // MessagePack round trip, so a member added to HullData later is copied too; then the eight that are the shipped ship's
    // own body and layout are reset: Name, Shape (one occupied cell, so the record loads), Hardpoints, Parts, CoreBasis,
    // Prefab, Schematic, Kind, and Visual, which names this mod's visual record.
    public static HullData HullLike(HullData reference, string name, string shipId)
    {
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        var hull = MessagePackSerializer.Deserialize<HullData>(MessagePackSerializer.Serialize(reference, options), options);
        hull.Name = name;
        hull.Shape = new Shape();
        hull.Hardpoints = new List<HardpointData>();
        hull.Parts = new List<HullPartData>();
        hull.CoreBasis = null;
        hull.CoreTwoSided = false;
        hull.Prefab = null;
        hull.Schematic = null;
        // A station's kind is its own fact, written by ship-authoring kind; a like hull's is never copied.
        hull.Kind = default;
        hull.Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId));
        return hull;
    }

    // The structure of a ship file, without judging its content (drafts load): exactly one hull and one visual, each at
    // its deterministic key, the hull naming that visual by its typed ref, and the hull's products, each at its maker's key.
    public static (HullData Hull, ShipAuthoring Visual, FactionProductData[] Products) Load(string path)
    {
        try
        {
            using var cache = Open(path);
            return Load(cache, path);
        }
        catch (Exception error) when (error is InvalidDataException or MessagePackSerializationException)
        {
            throw new InvalidOperationException($"{path}: a record does not decode as its schema: {error.Message}", error);
        }
        catch (NotSupportedException error)
        {
            throw new InvalidOperationException($"{path}: not a readable ship file: {error.Message}", error);
        }
    }

    // The same structure over a cache the caller opened on path, so a writer commits through the cache it loaded from.
    // The records returned are the cache's own instances.
    public static (HullData Hull, ShipAuthoring Visual, FactionProductData[] Products) Load(CultCache cache, string path)
    {
        RefuseLegacyEmbeddedHull(path);
        return LoadRecords(cache, path);
    }

    // Key 1 of ShipAuthoring held the whole hull before S1. The type no longer has that member, so a deserialized record
    // shows nothing of it, and a file that still carries one would load as a ship silently ignoring its old hull. The
    // raw payload is the only place the old shape is visible.
    private static void RefuseLegacyEmbeddedHull(string path)
    {
        if (!File.Exists(path)) return;
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0) return;
        CultPersistedStoreSnapshot snapshot;
        try { snapshot = CultDocumentMessagePackSerialization.DeserializeSnapshot(bytes); }
        catch (Exception error) when (error is MessagePackSerializationException or NotSupportedException)
        {
            throw new InvalidOperationException($"{path}: not a readable ship file: {error.Message}", error);
        }
        var schema = typeof(ShipAuthoring).GetCustomAttribute<CultDocumentAttribute>().SchemaName;
        foreach (var record in snapshot.Records)
        {
            if (snapshot.SchemaCatalog.FirstOrDefault(entry => entry.SchemaId == record.SchemaId)?.SchemaName != schema) continue;
            var reader = new MessagePackReader(record.Payload);
            if (reader.NextMessagePackType != MessagePackType.Array) continue;
            var slots = reader.ReadArrayHeader();
            for (var slot = 0; slot < slots; slot++)
            {
                if (slot == RetiredHullKey && !reader.TryReadNil())
                    throw new InvalidOperationException($"{path}: {record.Key}: legacy embedded hull at retired key {RetiredHullKey} of the ship authoring record. " +
                        $"Migrate it: write the hull as its own hull record at mod-hull:<id> naming the visual, and rewrite the ship authoring record without key {RetiredHullKey}.");
                if (slot != RetiredHullKey) reader.Skip();
            }
        }
    }

    private const int RetiredHullKey = 1;

    private static (HullData Hull, ShipAuthoring Visual, FactionProductData[] Products) LoadRecords(CultCache cache, string path)
    {
        var hulls = cache.GetAll<HullData>().ToArray();
        var visuals = cache.GetAll<ShipAuthoring>().ToArray();
        if (visuals.Length != 1)
            throw new InvalidOperationException($"{path} must hold exactly one ship authoring record, found {visuals.Length}.");
        if (hulls.Length != 1)
            throw new InvalidOperationException($"{path} must hold exactly one hull record, found {hulls.Length}.");
        var (hull, visual) = (hulls[0], visuals[0]);
        if (!cache.TryGetHandle(hull).Value.Key.Equals(ShipModCatalog.HullKey(visual.Id)) ||
            !cache.TryGetHandle(visual).Value.Key.Equals(ShipModCatalog.AuthoringKey(visual.Id)))
            throw new InvalidOperationException($"{path}: {visual.Id}: records must be stored under {ShipModCatalog.HullKey(visual.Id).Value} and {ShipModCatalog.AuthoringKey(visual.Id).Value}.");
        var products = cache.GetAll<FactionProductData>().ToArray();
        foreach (var product in products)
        {
            if (!product.Manufacturer.IsSet() || ShipModCatalog.IsModKey(product.Manufacturer.Key))
                throw new InvalidOperationException($"{path}: {visual.Id}: a product needs a manufacturer that is a shipped faction.");
            var productKey = ShipModCatalog.ProductKey(visual.Id, product.Manufacturer.Key);
            if (!cache.TryGetHandle(product).Value.Key.Equals(productKey))
                throw new InvalidOperationException($"{path}: {visual.Id}: a product must be stored at {productKey.Value}.");
            if (!product.Design.IsSet() || !product.Design.Key.Equals(ShipModCatalog.HullKey(visual.Id)))
                throw new InvalidOperationException($"{path}: {visual.Id}: a product must name the package hull {ShipModCatalog.HullKey(visual.Id).Value} as its design.");
        }
        return (hull, visual, products);
    }

    public static (HullData Hull, ShipAuthoring Visual, FactionProductData[] Products) Read(string path)
    {
        var (hull, visual, products) = Load(path);
        ValidateLoaded(hull, visual, products);
        return (hull, visual, products);
    }

    // Every judgement a loaded package's records face, in one place: Read, and validate on a draft with no model yet, call it.
    public static void ValidateLoaded(HullData hull, ShipAuthoring visual, FactionProductData[] products)
    {
        Validate(hull, visual);
        ValidateProducts(hull, visual, products);
    }

    // What a package may sell: every product named, no name twice, finite non-negative bin floors, and a price above 0, because generation skips price 0.
    private static void ValidateProducts(HullData hull, ShipAuthoring visual, FactionProductData[] products)
    {
        if (products == null || products.Length == 0) return;
        if (products.Any(product => string.IsNullOrWhiteSpace(product.Name)))
            throw new InvalidOperationException($"{visual.Id}: every product needs a name.");
        if (products.Select(product => product.Name).Distinct(StringComparer.Ordinal).Count() != products.Length)
            throw new InvalidOperationException($"{visual.Id}: product names must be unique within the package.");
        foreach (var product in products)
        {
            if (product.Bin != null && (!float.IsFinite(product.Bin.Floor) || product.Bin.Floor < 0f))
                throw new InvalidOperationException($"{visual.Id}: product '{product.Name}' bin Floor must be finite and not negative.");
        }
        if (hull.Price <= 0)
            throw new InvalidOperationException($"{visual.Id}: a hull with products needs a price above 0 (generation skips price 0).");
    }

    // A hull names one body: a Unity prefab (shipped hulls) or a ShipAuthoring record (mod ships), never both, so no
    // consumer needs a precedence rule. A whitespace-only Prefab is unset. Every path that validates or composes hulls
    // calls this.
    public static void RequireOneBody(HullData hull, string label)
    {
        if (!string.IsNullOrWhiteSpace(hull.Prefab) && hull.Visual.IsSet())
            throw new InvalidOperationException($"{label}: a hull names one body, but this one names both a Unity prefab and a visual record.");
    }

    // The one ship-ID rule, shared by Validate and ship-authoring create. The ID becomes a folder name on every platform, so
    // Windows device names (alone or before a dot) and a trailing dot are refused too. The messages name the rule, never the value.
    public static void RequireShipId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("Ship ID is required.");
        if (!(id[0] >= 'a' && id[0] <= 'z' || id[0] >= '0' && id[0] <= '9') || id.Any(c =>
                !(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '.' || c == '_' || c == '-')))
            throw new InvalidOperationException("Ship ID must use lower-case ASCII letters, digits, dots, underscores, or hyphens.");
        if (id[id.Length - 1] == '.') throw new InvalidOperationException("Ship ID must not end with a dot.");
        var stem = id.Split('.')[0];
        if (stem is "con" or "prn" or "aux" or "nul"
            || stem.Length == 4 && (stem.StartsWith("com") || stem.StartsWith("lpt")) && stem[3] >= '1' && stem[3] <= '9')
            throw new InvalidOperationException("Ship ID must not be a Windows device name.");
    }

    // The one semantic check every path shares: the hull and its visual, judged together.
    public static void Validate(HullData hull, ShipAuthoring ship)
    {
        if (ship == null) throw new InvalidOperationException("Ship authoring record is null.");
        RequireShipId(ship.Id);
        if (hull == null) throw new InvalidOperationException($"{ship.Id}: hull data is required.");
        if (string.IsNullOrWhiteSpace(hull.Name)) throw new InvalidOperationException($"{ship.Id}: hull name is required.");
        if (hull.Shape?.Cells == null || !hull.Shape.Cells.Cast<bool>().Any(occupied => occupied))
            throw new InvalidOperationException($"{ship.Id}: schematic must contain at least one cell.");
        RequireOneBody(hull, ship.Id);
        if (hull.HullType == HullType.Ship && !(hull.Behaviors ?? new List<BehaviorData>()).Any(behavior => behavior is VelocityLimitData))
            throw new InvalidOperationException($"{ship.Id}: a ship hull needs a top speed (VelocityLimit).");
        if (!hull.Visual.Key.Equals(ShipModCatalog.AuthoringKey(ship.Id)))
            throw new InvalidOperationException($"{ship.Id}: the hull must name its visual record {ShipModCatalog.AuthoringKey(ship.Id).Value}.");
        if (string.IsNullOrWhiteSpace(ship.ModelAsset) || Path.IsPathRooted(ship.ModelAsset) ||
            ship.ModelAsset.Replace('\\', '/').Split('/').Any(part => part == ".."))
            throw new InvalidOperationException($"{ship.Id}: model asset must be a relative package path.");

        var anchors = ship.Anchors ?? throw new InvalidOperationException($"{ship.Id}: anchors are required.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in anchors)
        {
            if (anchor == null || string.IsNullOrWhiteSpace(anchor.Id) || !ids.Add(anchor.Id))
                throw new InvalidOperationException($"{ship.Id}: anchor IDs must be present and unique.");
            if (string.IsNullOrWhiteSpace(anchor.ModelNodeId))
                throw new InvalidOperationException($"{ship.Id}: anchor {anchor.Id} needs a model node ID.");
            if (!nodeIds.Add(anchor.ModelNodeId))
                throw new InvalidOperationException($"{ship.Id}: model node {anchor.ModelNodeId} is claimed by more than one anchor.");
        }
        foreach (var anchor in anchors)
            if (!Roles.Contains(anchor.Role))
                throw new InvalidOperationException($"{ship.Id}: anchor {anchor.Id} has unknown role '{anchor.Role}'.");
        foreach (var role in new[] { "map-icon", "hull-collider", "shield", "tractor" })
            if (anchors.Count(anchor => anchor.Role == role) != 1)
                throw new InvalidOperationException($"{ship.Id}: exactly one {role} anchor is required.");

        var mounts = new Dictionary<string, HardpointData>(StringComparer.Ordinal);
        var hardpointPart = new Dictionary<string, string>(StringComparer.Ordinal);
        var hullColliderId = anchors.Single(a => a.Role == "hull-collider").Id;
        var partIds = new HashSet<string>(
            (hull.Parts ?? new List<HullPartData>()).Where(p => p != null && !string.IsNullOrWhiteSpace(p.Id)).Select(p => p.Id),
            StringComparer.Ordinal);
        var schematicBoxTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var anchor in anchors.Where(a => a.Role == "schematic-box"))
        {
            var target = ResolveSchematicBoxTarget(ship.Id, anchor, hullColliderId, partIds);
            if (!schematicBoxTargets.Add(target))
                throw new InvalidOperationException($"{ship.Id}: duplicate schematic-box anchor {anchor.Id} targeting {target}.");
        }
        ValidateHardpoints(ship, hull.Hardpoints, hull.Shape, null, hull.CoreTwoSided, anchors, mounts, hardpointPart);
        ValidateParts(hull, ship, anchors, mounts, hardpointPart, schematicBoxTargets);
        foreach (var row in mounts.Values.Where(hardpoint => hardpoint.Type == HardpointType.Thruster && !string.IsNullOrEmpty(hardpoint.Row))
                     .GroupBy(hardpoint => hardpoint.Row, StringComparer.Ordinal))
        {
            var lead = row.First();
            foreach (var hardpoint in row)
                if (hardpoint.Rotation != lead.Rotation || hardpoint.FiringArc != lead.FiringArc)
                    throw new InvalidOperationException($"{ship.Id}: thruster hardpoints {lead.Transform} and {hardpoint.Transform} are in row {row.Key} and must share Rotation and FiringArc.");
            if (!(lead.FiringArc > 0f))
                throw new InvalidOperationException($"{ship.Id}: thruster row {row.Key} must state a gimbal FiringArc above 0.");
        }
        foreach (var anchor in anchors)
        {
            if (anchor.Role != "schematic-box" && !string.IsNullOrEmpty(anchor.ParentId) && !mounts.ContainsKey(anchor.ParentId))
                throw new InvalidOperationException($"{ship.Id}: anchor {anchor.Id} has unknown hardpoint parent {anchor.ParentId}.");
            // A mount-role anchor is the mount of a hardpoint of its type, never a loose node. The hardpoint loop above has
            // already refused one whose id names a hardpoint of another type, so here it only has to name a hardpoint.
            if ((RigChains.Actuates(anchor.Role) && anchor.Role != "hull-part" || anchor.Role == "radiator-mesh") && !mounts.ContainsKey(anchor.Id))
                throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} must be the mount of a hardpoint of its type.");
            if (anchor.Role == "weapon-muzzle" &&
                (string.IsNullOrEmpty(anchor.ParentId) || !IsWeapon(mounts[anchor.ParentId].Type)))
                throw new InvalidOperationException($"{ship.Id}: muzzle {anchor.Id} must be parented to a weapon hardpoint's mount.");
        }
        foreach (var hardpoint in mounts.Values.Where(hardpoint => IsWeapon(hardpoint.Type)))
            if (!anchors.Any(anchor => anchor.Role == "weapon-muzzle" && anchor.ParentId == hardpoint.Transform))
                throw new InvalidOperationException($"{ship.Id}: weapon hardpoint {hardpoint.Transform} needs at least one muzzle anchor.");
        ValidateRig(hull, ship, anchors, mounts, hardpointPart, nodeIds);

        foreach (var line in ship.SchematicLines ?? new List<ShipPolyline>())
        {
            var points = line?.Points;
            if (points == null || points.Length < 6 || points.Length % 3 != 0 ||
                points.Any(value => float.IsNaN(value) || float.IsInfinity(value)))
                throw new InvalidOperationException($"{ship.Id}: schematic line needs finite XYZ points.");
            var count = points.Length / 3;
            if (line.Radii != null && line.Radii.Length != count ||
                line.Opacities != null && line.Opacities.Length != count)
                throw new InvalidOperationException($"{ship.Id}: schematic line point attributes have the wrong length.");
            if (line.Radii != null && line.Radii.Any(value => float.IsNaN(value) || float.IsInfinity(value) || value < 0) ||
                line.Opacities != null && line.Opacities.Any(value => float.IsNaN(value) || value < 0 || value > 1))
                throw new InvalidOperationException($"{ship.Id}: schematic line radius and opacity must be finite and in range.");
            if (line.Color != null && (line.Color.Length != 4 ||
                line.Color.Any(value => float.IsNaN(value) || float.IsInfinity(value))))
                throw new InvalidOperationException($"{ship.Id}: schematic line color must be finite RGBA.");
        }
    }

    internal static string ResolveSchematicBoxTarget(string shipId, ShipAnchor anchor, string hullColliderId, HashSet<string> partIds)
    {
        if (!string.IsNullOrEmpty(anchor.ParentId))
        {
            if (string.Equals(anchor.ParentId, "core", StringComparison.Ordinal) ||
                string.Equals(anchor.ParentId, hullColliderId, StringComparison.Ordinal))
                return "core";
            if (partIds.Contains(anchor.ParentId))
                return anchor.ParentId;
            throw new InvalidOperationException($"{shipId}: schematic-box anchor {anchor.Id} has unknown parent {anchor.ParentId}.");
        }
        if (anchor.Id.StartsWith("schematic:", StringComparison.Ordinal))
        {
            var suffix = anchor.Id.Substring("schematic:".Length);
            if (string.Equals(suffix, "core", StringComparison.Ordinal) ||
                string.Equals(suffix, hullColliderId, StringComparison.Ordinal))
                return "core";
            if (partIds.Contains(suffix))
                return suffix;
            throw new InvalidOperationException($"{shipId}: schematic-box anchor {anchor.Id} has unknown target {suffix}.");
        }
        return "core";
    }

    private static void ValidateHardpoints(ShipAuthoring ship, List<HardpointData> hardpoints, Shape hostShape, string partId, bool hostIsTwoSided,
        List<ShipAnchor> anchors, Dictionary<string, HardpointData> mounts, Dictionary<string, string> hardpointPart)
    {
        var occupiedHardpointCells = new HashSet<(int x, int y)>();
        var hostLabel = partId == null ? "the hull schematic" : $"hull part {partId} schematic";
        foreach (var hardpoint in hardpoints ?? new List<HardpointData>())
        {
            if (hardpoint == null || string.IsNullOrWhiteSpace(hardpoint.Transform) || mounts.ContainsKey(hardpoint.Transform))
                throw new InvalidOperationException($"{ship.Id}: hardpoint IDs must be present and unique.");
            mounts.Add(hardpoint.Transform, hardpoint);
            if (partId != null) hardpointPart[hardpoint.Transform] = partId;
            if (!Enum.IsDefined(typeof(HardpointType), hardpoint.Type))
                throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} has an unknown type {(int)hardpoint.Type}.");
            if (!Enum.IsDefined(typeof(ItemRotation), hardpoint.Rotation))
                throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} has an unknown rotation {(int)hardpoint.Rotation}.");
            if (!Enum.IsDefined(typeof(PartFace), hardpoint.Face))
                throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} has an unknown face {(int)hardpoint.Face}.");
            if (hardpoint.Face == PartFace.Inner && !hostIsTwoSided)
                throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} targets PartFace.Inner on one-sided {hostLabel}.");
            if (!float.IsFinite(hardpoint.Armor) || hardpoint.Armor < 0 || !float.IsFinite(hardpoint.FiringArc) || hardpoint.FiringArc < 0)
                throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} armor and firing arc must be finite and not negative.");
            // A thruster's gimbal range is the judge's alone, a row of one included: no thruster swings further than a turn.
            if (hardpoint.Type == HardpointType.Thruster && hardpoint.FiringArc > 360f)
                throw new InvalidOperationException($"{ship.Id}: thruster hardpoint {hardpoint.Transform} firing arc may be at most 360 degrees.");
            if (!string.IsNullOrEmpty(hardpoint.Row) && hardpoint.Type != HardpointType.Thruster)
                throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} is a {hardpoint.Type} hardpoint, and only a Thruster hardpoint may state a row.");
            if (hardpoint.Shape?.Cells == null || !hardpoint.Shape.Cells.Cast<bool>().Any(occupied => occupied))
                throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} has no cells.");
            for (var cellX = 0; cellX < hardpoint.Shape.Width; cellX++)
            for (var cellY = 0; cellY < hardpoint.Shape.Height; cellY++)
            {
                if (!hardpoint.Shape.Cells[cellX, cellY]) continue;
                var x = hardpoint.Position.x + cellX;
                var y = hardpoint.Position.y + cellY;
                if (x < 0 || y < 0 || x >= hostShape.Width || y >= hostShape.Height || !hostShape.Cells[x, y])
                    throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} lies outside {hostLabel}.");
                if (!occupiedHardpointCells.Add((x, y)))
                    throw new InvalidOperationException($"{ship.Id}: hardpoint {hardpoint.Transform} overlaps another hardpoint.");
            }
            // Only a hardpoint that shows on the model has a mount anchor, and its type fixes the role that anchor plays.
            var mountAnchor = anchors.FirstOrDefault(anchor => anchor.Id == hardpoint.Transform);
            var mountRole = MountRole(hardpoint.Type);
            if (mountRole == null && mountAnchor != null)
                throw new InvalidOperationException($"{ship.Id}: {hardpoint.Type} hardpoint {hardpoint.Transform} is internal, so no anchor may take its id.");
            if (mountRole != null && mountAnchor == null)
                throw new InvalidOperationException($"{ship.Id}: {hardpoint.Type} hardpoint {hardpoint.Transform} has no model anchor.");
            if (mountRole != null && mountAnchor.Role != mountRole)
                throw new InvalidOperationException($"{ship.Id}: {hardpoint.Type} hardpoint {hardpoint.Transform} needs a {mountRole} anchor of that id.");
        }
    }

    // Per-part schematic and anchor rules (ruling cut-t6-posed-3d-parts-per-part-schematics): each articulated part owns
    // its own local schematic grid, hardpoints, and orthonormal canonical projection basis independent of its 3D joint axes.
    private static void ValidateParts(HullData hull, ShipAuthoring ship, List<ShipAnchor> anchors,
        Dictionary<string, HardpointData> mounts, Dictionary<string, string> hardpointPart, HashSet<string> schematicBoxTargets)
    {
        if (hull.CoreBasis != null && !PartSchematicFrame.ValidateBasis(hull.CoreBasis, out var coreBasisError))
            throw new InvalidOperationException($"{ship.Id}: core schematic basis is invalid: {coreBasisError}.");

        var parts = hull.Parts ?? new List<HullPartData>();
        var coreAnchorId = anchors.FirstOrDefault(a => a.Role == "hull-collider")?.Id;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (part == null || string.IsNullOrWhiteSpace(part.Id) || !ids.Add(part.Id))
                throw new InvalidOperationException($"{ship.Id}: hull part IDs must be present and unique.");
            if (string.Equals(part.Id, "core", StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(coreAnchorId) && string.Equals(part.Id, coreAnchorId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"{ship.Id}: hull part ID '{part.Id}' collides with the hull core.");
            if (part.Shape?.Cells == null || !part.Shape.Cells.Cast<bool>().Any(occupied => occupied))
                throw new InvalidOperationException($"{ship.Id}: hull part {part.Id} has no cells.");
            if (!float.IsFinite(part.Armor) || part.Armor < 0f)
                throw new InvalidOperationException($"{ship.Id}: hull part {part.Id} armor must be finite and not negative.");
            if (!float.IsFinite(part.Slew) || !(part.Slew > 0f))
                throw new InvalidOperationException($"{ship.Id}: hull part {part.Id} slew must be finite and above 0.");
            if (part.SchematicBasis != null)
            {
                if (!PartSchematicFrame.ValidateBasis(part.SchematicBasis, out var basisError))
                    throw new InvalidOperationException($"{ship.Id}: hull part {part.Id} schematic basis is invalid: {basisError}.");
            }
            else if (!schematicBoxTargets.Contains(part.Id))
            {
                throw new InvalidOperationException($"{ship.Id}: hull part {part.Id} schematic basis is invalid: basis is null.");
            }

            var root = anchors.FirstOrDefault(anchor => anchor.Role == "hull-part" && anchor.Id == part.Id);
            if (root == null)
                throw new InvalidOperationException($"{ship.Id}: hull part {part.Id} needs a hull-part anchor of that id.");
            if (string.IsNullOrEmpty(root.Joint))
                throw new InvalidOperationException($"{ship.Id}: hull-part anchor {root.Id} must name a joint.");

            ValidateHardpoints(ship, part.Hardpoints, part.Shape, part.Id, part.IsTwoSided, anchors, mounts, hardpointPart);
        }
        foreach (var anchor in anchors.Where(anchor => anchor.Role == "hull-part"))
            if (!ids.Contains(anchor.Id))
                throw new InvalidOperationException($"{ship.Id}: hull-part anchor {anchor.Id} must match a hull part of that id.");
    }

    // A degree of freedom counts as yaw when its axis lies within 5 degrees of Ship Root up (glTF +Y).
    private static readonly float YawAxisCos = MathF.Cos(5f * MathF.PI / 180f);

    // The joints, which anchors ride them, and whether each driven joint's chain can sweep the arc its guns state.
    private static void ValidateRig(HullData hull, ShipAuthoring ship, List<ShipAnchor> anchors, Dictionary<string, HardpointData> mounts,
        Dictionary<string, string> hardpointPart, HashSet<string> nodeIds)
    {
        var joints = ship.Joints ?? new List<ShipJoint>();
        var byId = new Dictionary<string, ShipJoint>(StringComparer.Ordinal);
        foreach (var joint in joints)
        {
            if (joint == null || string.IsNullOrWhiteSpace(joint.Id) || byId.ContainsKey(joint.Id))
                throw new InvalidOperationException($"{ship.Id}: joint IDs must be present and unique.");
            if (nodeIds.Contains(joint.Id))
                throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} is also an anchor's model node.");
            byId.Add(joint.Id, joint);
        }
        foreach (var joint in joints)
        {
            var dofs = joint.Min?.Length ?? 0;
            if (dofs < 1 || joint.Max?.Length != dofs || joint.Axes?.Length != 3 * dofs)
                throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} needs one or more degrees of freedom: Axes holds three values each, Min and Max one each.");
            for (var dof = 0; dof < dofs; dof++)
            {
                var (x, y, z) = (joint.Axes[3 * dof], joint.Axes[3 * dof + 1], joint.Axes[3 * dof + 2]);
                var (min, max) = (joint.Min[dof], joint.Max[dof]);
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(min) || !float.IsFinite(max))
                    throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} axes and limits must be finite.");
                if (MathF.Abs(MathF.Sqrt(x * x + y * y + z * z) - 1f) > 1e-3f)
                    throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} axis {dof} must be a unit vector.");
                if (min < -180f || max > 180f || min > max)
                    throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} limits {dof} must satisfy -180 <= Min <= Max <= 180.");
            }
            if (!string.IsNullOrEmpty(joint.Parent) && !byId.ContainsKey(joint.Parent))
                throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} has an unknown parent joint.");
        }
        foreach (var joint in joints)
        {
            var step = joint;
            for (var depth = 0; !string.IsNullOrEmpty(step.Parent); depth++)
            {
                if (depth >= joints.Count)
                    throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} is on a parent cycle.");
                step = byId[step.Parent];
            }
        }

        var partRootByPart = new Dictionary<string, string>(StringComparer.Ordinal);
        var partByRootJoint = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var partAnchor in anchors.Where(anchor => anchor.Role == "hull-part" && !string.IsNullOrEmpty(anchor.Joint)))
        {
            if (!byId.ContainsKey(partAnchor.Joint))
                throw new InvalidOperationException($"{ship.Id}: {partAnchor.Role} anchor {partAnchor.Id} names an unknown joint.");
            if (partByRootJoint.TryGetValue(partAnchor.Joint, out var existingPart))
                throw new InvalidOperationException($"{ship.Id}: joint {partAnchor.Joint} carries more than one actuator ({existingPart} and {partAnchor.Id}); a joint has one actuator.");
            partByRootJoint[partAnchor.Joint] = partAnchor.Id;
            partRootByPart[partAnchor.Id] = partAnchor.Joint;
        }

        // The root joint of the hull part a hardpoint belongs to, or null for a Core hardpoint.
        string RootJointOf(HardpointData hardpoint) =>
            hardpoint != null && hardpointPart.TryGetValue(hardpoint.Transform, out var partId) && partRootByPart.TryGetValue(partId, out var rootJoint)
                ? rootJoint : null;

        foreach (var anchor in anchors.Where(anchor => !string.IsNullOrEmpty(anchor.Joint)))
        {
            if (anchor.Role == "radiator-mesh")
            {
                var ownRoot = mounts.TryGetValue(anchor.Id, out var radHp) ? RootJointOf(radHp) : null;
                if (ownRoot != null && string.Equals(anchor.Joint, ownRoot, StringComparison.Ordinal))
                    continue;
                throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} may not ride a joint.");
            }
            if (!RigChains.Actuates(anchor.Role))
                throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} may not name a joint; only a weapon mount, a thruster emitter or a hull part rides one.");
            if (!byId.ContainsKey(anchor.Joint))
                throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} names an unknown joint.");
            if (anchor.Role != "hull-part" && partByRootJoint.TryGetValue(anchor.Joint, out var partOwner))
            {
                var ownRoot = mounts.TryGetValue(anchor.Id, out var hp) ? RootJointOf(hp) : null;
                if (!string.Equals(ownRoot, anchor.Joint, StringComparison.Ordinal))
                    throw new InvalidOperationException($"{ship.Id}: joint {anchor.Joint} carries more than one actuator ({partOwner} and {anchor.Id}); a joint has one actuator.");
            }
        }

        // Visible mounts belonging to an articulated HullPartData must ride that part's root joint (fixed weapon,
        // fixed thruster, or radiator) or a descendant joint below it (turreted weapon or gimballed thruster), so
        // visual transforms and sim MountVolumes stay locked together when the part articulates.
        foreach (var anchor in anchors.Where(a => a.Role == "weapon-mount" || a.Role == "thruster-emitter" || a.Role == "radiator-mesh"))
        {
            if (!mounts.TryGetValue(anchor.Id, out var hp)) continue;
            var ownRoot = RootJointOf(hp);
            if (ownRoot == null) continue;
            if (string.IsNullOrEmpty(anchor.Joint))
                throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} belongs to hull part {hardpointPart[anchor.Id]} and must ride its root joint {ownRoot} (or a child joint below it).");
            var chain = RigChains.Chain(ship, anchor.Joint);
            if (anchor.Role == "radiator-mesh"
                ? !string.Equals(anchor.Joint, ownRoot, StringComparison.Ordinal)
                : Array.IndexOf(chain, ownRoot) < 0)
                throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} belongs to hull part {hardpointPart[anchor.Id]} and must ride its root joint {ownRoot} (or a child joint below it).");
        }

        // A joint has one driver (ruling one-joint-one-driver): a member's own mount, or the hull part whose root it is.
        // RigChains.Drives is the only place that says what drives a joint: a joint carrying two actuators, or whose reach
        // passes through a joint another actuator drives, is refused here, whatever the two actuators are. The one
        // exception is a member whose chain passes through its own hull part's root joint, which the part drives.
        // Fixed mounts and radiators riding their own hull part's root joint are passive riders, not second drivers.
        var all = RigChains.Drives(ship).ToArray();
        string ActuatorOf(ShipAnchor anchor) => anchor.Role == "hull-part" ? RigChains.Actuator(anchor) : RigChains.Actuator(mounts[anchor.Id]);
        foreach (var onJoint in all.GroupBy(drive => drive.Joint, StringComparer.Ordinal))
        {
            var lead = onJoint.First().Anchor;
            var other = onJoint.Select(drive => drive.Anchor).FirstOrDefault(anchor => ActuatorOf(anchor) != ActuatorOf(lead));
            if (other != null)
                throw new InvalidOperationException($"{ship.Id}: joint {onJoint.Key} carries more than one actuator ({lead.Id} and {other.Id}); a joint has one actuator.");
        }
        var driven = RigChains.Driven(ship);
        foreach (var (joint, anchor) in all)
        {
            var own = anchor.Role == "hull-part" ? null : RootJointOf(mounts[anchor.Id]);
            var through = RigChains.Chain(ship, joint).SkipLast(1).FirstOrDefault(step => driven.Contains(step) && step != own);
            if (through != null)
                throw new InvalidOperationException($"{ship.Id}: joint {joint} reaches through joint {through}, which another actuator drives; a joint has one actuator.");
        }

        // An undriven ancestor joint shared across multiple independent driven chains cannot supply exclusive yaw reach
        // to any one actuator (nor can runtime slew drive it without clobbering siblings).
        var jointUsers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in all.GroupBy(drive => drive.Joint, StringComparer.Ordinal))
        {
            var leadAnchor = group.First().Anchor;
            var own = leadAnchor.Role == "hull-part" ? null : RootJointOf(mounts[leadAnchor.Id]);
            var chain = RigChains.Chain(ship, group.Key);
            var start = own == null ? 0 : Array.IndexOf(chain, own) + 1;
            for (var idx = start; idx < chain.Length; idx++)
                jointUsers[chain[idx]] = jointUsers.TryGetValue(chain[idx], out var c) ? c + 1 : 1;
        }
        var sharedUndriven = new HashSet<string>(
            jointUsers.Where(kv => kv.Value > 1 && !driven.Contains(kv.Key)).Select(kv => kv.Key),
            StringComparer.Ordinal);

        var drives = all.Where(drive => drive.Anchor.Role != "hull-part").Select(drive => (drive.Joint, Hardpoint: mounts[drive.Anchor.Id])).ToArray();

        var ridden = drives.Where(drive => IsWeapon(drive.Hardpoint.Type)).ToArray();
        foreach (var (_, hardpoint) in ridden)
            if (!(hardpoint.FiringArc > 0f))
                throw new InvalidOperationException($"{ship.Id}: weapon hardpoint {hardpoint.Transform} rides a joint, so it must state its firing arc above 0.");
        foreach (var group in ridden.GroupBy(mount => mount.Joint, StringComparer.Ordinal))
        {
            var lead = group.First().Hardpoint;
            foreach (var (_, hardpoint) in group)
                if (hardpoint.Rotation != lead.Rotation || hardpoint.FiringArc != lead.FiringArc)
                    throw new InvalidOperationException($"{ship.Id}: weapon hardpoints {lead.Transform} and {hardpoint.Transform} ride joint {group.Key} and must share Rotation and FiringArc.");
            // A member's motion composes on top of its assembly's pose, so its reach is its own joints', never the root's.
            var reach = YawReach(ship, group.Key, RootJointOf(lead), sharedUndriven);
            if (reach < lead.FiringArc)
                throw new InvalidOperationException($"{ship.Id}: joint {group.Key} chain reaches {reach} degrees of yaw, short of the {lead.FiringArc} degree firing arc of {lead.Transform}.");
        }

        // A thruster row is a gimbal: its hardpoints' stated FiringArc is how far the row swings, so a row on a joint rides it
        // whole, and the joint's chain must be able to sweep that arc. A hardpoint with no Row is a row of one.
        var thrusters = mounts.Values.Where(hardpoint => hardpoint.Type == HardpointType.Thruster).ToArray();
        var tilted = drives.Where(drive => drive.Hardpoint.Type == HardpointType.Thruster).ToArray();
        foreach (var (_, hardpoint) in tilted)
            if (!(hardpoint.FiringArc > 0f))
                throw new InvalidOperationException($"{ship.Id}: thruster hardpoint {hardpoint.Transform} rides a joint, so it must state its firing arc above 0; a fixed thruster may not ride a joint.");
        foreach (var onJoint in tilted.GroupBy(drive => drive.Joint, StringComparer.Ordinal))
        {
            var lead = onJoint.First().Hardpoint;
            var members = string.IsNullOrEmpty(lead.Row) ? new[] { lead } : thrusters.Where(hardpoint => hardpoint.Row == lead.Row).ToArray();
            foreach (var member in members)
                if (!tilted.Any(drive => drive.Hardpoint == member && drive.Joint == onJoint.Key))
                    throw new InvalidOperationException($"{ship.Id}: thruster hardpoint {member.Transform} is in the row of {lead.Transform} on joint {onJoint.Key} and must ride it too; a row rides one joint whole.");
            var reach = YawReach(ship, onJoint.Key, RootJointOf(lead), sharedUndriven);
            if (reach < lead.FiringArc)
                throw new InvalidOperationException($"{ship.Id}: joint {onJoint.Key} chain reaches {reach} degrees of yaw, short of the {lead.FiringArc} degree gimbal arc of {lead.Transform}.");
        }
    }

    // The yaw a driven joint's chain can sweep: the summed range of every degree of freedom whose axis is yaw, capped at a turn.
    // With above set, the chain stops below that joint (an assembly's root): its yaw is the assembly's, not the member's.
    private static float YawReach(ShipAuthoring ship, string jointId, string above, HashSet<string> sharedUndriven = null)
    {
        var (low, high) = YawRange(ship, jointId, above, sharedUndriven);
        return MathF.Min(high - low, 360f);
    }

    // The lowest and highest yaw the chain below `above` (or the whole chain when null) can reach, from the authored pose.
    private static (float Low, float High) YawRange(ShipAuthoring ship, string jointId, string above, HashSet<string> sharedUndriven = null)
    {
        var joints = ship.Joints.ToDictionary(joint => joint.Id, StringComparer.Ordinal);
        var chain = RigChains.Chain(ship, jointId);
        var (low, high) = (0f, 0f);
        var start = above == null ? 0 : Array.IndexOf(chain, above) + 1;
        for (var i = start; i < chain.Length; i++)
        {
            if (sharedUndriven != null && sharedUndriven.Contains(chain[i]))
            {
                low = 0f;
                high = 0f;
                continue;
            }
            var joint = joints[chain[i]];
            for (var dof = 0; dof < joint.Min.Length; dof++)
                if (MathF.Abs(joint.Axes[3 * dof + 1]) >= YawAxisCos)
                    // An axis pointing down turns the other way, so its limits mirror.
                    (low, high) = joint.Axes[3 * dof + 1] > 0f ? (low + joint.Min[dof], high + joint.Max[dof]) : (low - joint.Max[dof], high - joint.Min[dof]);
        }
        return (low, high);
    }
}

// A rig's actuators and the joints they drive. An actuator is a weapon mount, a thruster emitter or a hull part that names
// a joint; a gun group (every gun on a joint) or a thruster row is one actuator, a hull part is its own, and a joint has one
// driver (ruling one-joint-one-driver). This is the only place that says which anchors are actuators, so the judge, the binder
// and the plan all follow it.
public static class RigChains
{
    public static bool Actuates(string role) => role == "weapon-mount" || role == "thruster-emitter" || role == "hull-part";

    // Every actuator anchor that drives a joint, with the joint it drives. Mounts riding a hull part's own root joint
    // are passive riders (the hull part drives that joint), so they are excluded here.
    public static IEnumerable<(string Joint, ShipAnchor Anchor)> Drives(ShipAuthoring ship)
    {
        var partJoints = new HashSet<string>(
            ship.Anchors.Where(anchor => anchor.Role == "hull-part" && !string.IsNullOrEmpty(anchor.Joint)).Select(anchor => anchor.Joint),
            StringComparer.Ordinal);
        return ship.Anchors
            .Where(anchor => Actuates(anchor.Role) && !string.IsNullOrEmpty(anchor.Joint) &&
                             (anchor.Role == "hull-part" || !partJoints.Contains(anchor.Joint)))
            .Select(anchor => (anchor.Joint, anchor));
    }

    public static HashSet<string> Driven(ShipAuthoring ship) =>
        new HashSet<string>(Drives(ship).Select(drive => drive.Joint), StringComparer.Ordinal);

    // The actuator a mount belongs to: all guns on a joint are one, a thruster is its row, and a thruster of no row is its own.
    public static string Actuator(HardpointData hardpoint) =>
        ShipAuthoringStore.IsWeapon(hardpoint.Type) ? "weapon" : string.IsNullOrEmpty(hardpoint.Row) ? "thruster:" + hardpoint.Transform : "row:" + hardpoint.Row;

    // A hull part drives its root joint: its own actuator, distinct from every member's.
    public static string Actuator(ShipAnchor hullPartAnchor) => "part:" + hullPartAnchor.Id;

    // The joint and its ancestors, root-first. The judge refuses a driven joint whose ancestors another actuator drives,
    // so for an accepted ship this is the whole chain the actuator's reach is summed over.
    public static string[] Chain(ShipAuthoring ship, string jointId)
    {
        var joints = ship.Joints.ToDictionary(joint => joint.Id, StringComparer.Ordinal);
        var chain = new List<string> { jointId };
        for (var parent = joints[jointId].Parent; !string.IsNullOrEmpty(parent); parent = joints[parent].Parent)
            chain.Add(parent);
        chain.Reverse();
        return chain.ToArray();
    }
}
