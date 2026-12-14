using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameCult.Caching;
using Newtonsoft.Json.Linq;
using System.Numerics;
using System.Text;
using CultMath;
using static CultMath.math;
using float3 = CultMath.float3;

// Builds the one catalog snapshot CultCache needs. Sources remain the shipped catalog and each
// mod-owned ship.cc; this output is disposable and never becomes an authoring surface.
public static class ShipModCatalog
{
    public sealed class Package
    {
        public HullData Hull;
        public ShipAuthoring Visual;
        public string ModelPath;
        public Dictionary<string, uint> NodeIndices;
        // The package's own products, read from its ship.cc; empty for a package taken from the catalog, where gameplay reads products.
        public FactionProductData[] Products = Array.Empty<FactionProductData>();
    }

    public static CultRecordKey HullKey(string id) => new CultRecordKey("mod-hull:" + id);
    public static CultRecordKey AuthoringKey(string id) => new CultRecordKey("mod-ship:" + id);

    public static CultRecordKey ProductKey(string id, CultRecordKey maker) => new CultRecordKey("mod-product:" + id + ":" + maker.Value);

    // A key a package owns. Any record may reference one (ruling catalog-is-a-package-stack); one whose package is removed
    // fails closed where it is read.
    public static bool IsModKey(CultRecordKey key) =>
        key.IsSet() && (key.Value.StartsWith("mod-hull:", StringComparison.Ordinal) || key.Value.StartsWith("mod-ship:", StringComparison.Ordinal) || key.Value.StartsWith("mod-product:", StringComparison.Ordinal));

    // A package left out of the composition, named by its directory, with every reason it was left out.
    public sealed class Exclusion
    {
        public string Package;
        public string Reason;
        public override string ToString() => $"{Package}: {Reason}";
    }

    public sealed class Composition
    {
        // Ship IDs of the packages composed into the derived catalog, in directory order.
        public string[] Included;
        // Packages that failed on their own or collided with the catalog or with each other, in directory order.
        public Exclusion[] Excluded;
    }

    // One bad package never stops the rest. Each package is read and validated on its own; one that fails is excluded and
    // named. A collision (with the shipped catalog, or with another package's hull name) excludes every package involved,
    // since neither has a claim to the name. The derived catalog holds the shipped catalog plus the included packages.
    // Unsafe inputs and outputs (a missing catalog, a derived file that would replace a source) still throw: nothing is composed.
    public static Composition Compose(string shippedCatalog, string outputCatalog, string modsRoot, CultDocumentRegistry registry = null)
    {
        var source = Path.GetFullPath(shippedCatalog);
        var output = Path.GetFullPath(outputCatalog);
        var root = Path.GetFullPath(modsRoot);
        if (!File.Exists(source)) throw new FileNotFoundException("Shipped catalog is missing", source);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Mod root is missing: {root}");
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The derived catalog cannot replace the shipped catalog.");
        if (output.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The derived catalog cannot replace a mod source or asset.");

        var reasons = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        void Exclude(string package, string reason)
        {
            if (!reasons.TryGetValue(package, out var list)) reasons[package] = list = new List<string>();
            list.Add(reason);
        }
        var packages = new List<(string Directory, Package Package)>();
        foreach (var directory in Directory.GetDirectories(root).OrderBy(path => path, StringComparer.Ordinal))
        {
            var path = Path.Combine(directory, "ship.cc");
            if (!File.Exists(path)) continue;
            var name = Path.GetFileName(directory);
            // A package can fail in any way a hostile or broken file can, so its failure is quarantined whatever it is.
            try { packages.Add((name, ReadPackage(path))); }
            catch (Exception error) { Exclude(name, error.Message); }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(output));
        // The store keeps a lock file beside every file it opens, so the working copy gets its own directory and the
        // whole directory goes away, whatever the store left in it.
        var workspace = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var temporary = Path.Combine(workspace, "catalog.cc");
        try
        {
            Directory.CreateDirectory(workspace);
            File.Copy(source, temporary);
            Composition composition;
            using (var cache = AetheriaStores.Open(temporary, catalogWritable: true, registry: registry))
            {
                // Collisions are judged against the shipped records alone, before any package is written, so the
                // verdict does not depend on directory order. CultCache indexes names per concrete type and lets the
                // last writer win, and GetByName over a base type throws on a match across subtypes: a mod hull named
                // like any shipped item, or like another mod's hull, would make name lookups wrong or throw.
                var keys = new HashSet<CultRecordKey>(cache.AllStoredDocuments.Select(record => record.Key));
                var itemNames = new HashSet<string>(cache.GetAll<ItemData>().Select(item => item.Name), StringComparer.Ordinal);
                var shipIds = new HashSet<string>(cache.GetAll<ShipAuthoring>().Select(existing => existing.Id), StringComparer.Ordinal);
                var factionKeys = new HashSet<CultRecordKey>(cache.GetAll<Faction>().Select(faction => cache.TryGetHandle(faction).Value.Key));
                var productNames = new HashSet<string>(cache.GetAll<FactionProductData>().Select(product => product.Name), StringComparer.Ordinal);
                foreach (var (directory, package) in packages)
                {
                    var (hull, ship) = (package.Hull, package.Visual);
                    if (keys.Contains(HullKey(ship.Id)) || keys.Contains(AuthoringKey(ship.Id)))
                        Exclude(directory, $"a mod key collides with an existing catalog record.");
                    if (itemNames.Contains(hull.Name))
                        Exclude(directory, $"hull name '{hull.Name}' collides with an existing catalog item.");
                    if (shipIds.Contains(ship.Id))
                        Exclude(directory, $"ship ID collides with an existing catalog ship authoring record.");
                    if (StationKinds.HullKindFault(cache, hull) is { } kindFault) Exclude(directory, kindFault);
                    if (MarketFault(cache, ship, package.Products) is { } marketFault) Exclude(directory, marketFault);
                    foreach (var product in package.Products)
                    {
                        if (!factionKeys.Contains(product.Manufacturer.Key))
                            Exclude(directory, $"product '{product.Name}' names a manufacturer the shipped catalog holds no faction for.");
                        if (keys.Contains(ProductKey(ship.Id, product.Manufacturer.Key)))
                            Exclude(directory, $"a mod product key collides with an existing catalog record.");
                        if (productNames.Contains(product.Name))
                            Exclude(directory, $"product name '{product.Name}' collides with an existing catalog product.");
                    }
                }
                foreach (var claim in packages.GroupBy(package => package.Package.Hull.Name, StringComparer.Ordinal).Where(group => group.Count() > 1))
                    foreach (var (directory, package) in claim)
                        Exclude(directory, $"hull name '{claim.Key}' is also claimed by " +
                            string.Join(", ", claim.Where(other => other.Directory != directory).Select(other => other.Directory)) + ".");
                foreach (var claim in packages.SelectMany(package => package.Package.Products.Select(product => (package.Directory, product.Name)))
                             .GroupBy(entry => entry.Name, StringComparer.Ordinal).Where(group => group.Select(entry => entry.Directory).Distinct().Count() > 1))
                    foreach (var directory in claim.Select(entry => entry.Directory).Distinct())
                        Exclude(directory, $"product name '{claim.Key}' is also claimed by " +
                            string.Join(", ", claim.Select(entry => entry.Directory).Where(other => other != directory).Distinct()) + ".");

                var included = packages.Where(package => !reasons.ContainsKey(package.Directory)).Select(package => package.Package).ToArray();
                foreach (var package in included)
                {
                    // Verbatim: the mod store's own records, under the keys it already holds them at.
                    ShipAuthoringStore.Write(cache, package.Hull, package.Visual);
                    foreach (var product in package.Products) ShipAuthoringStore.WriteProduct(cache, package.Visual.Id, product);
                }
                // Shipped hulls too: the derived catalog must not hold a hull that names two bodies.
                foreach (var hull in cache.GetAll<HullData>())
                    ShipAuthoringStore.RequireOneBody(hull, hull.Name);
                cache.FlushAsync().GetAwaiter().GetResult();
                composition = new Composition
                {
                    Included = included.Select(package => package.Visual.Id).ToArray(),
                    Excluded = reasons.Select(entry => new Exclusion { Package = entry.Key, Reason = string.Join("; ", entry.Value) }).ToArray()
                };
            }
            if (File.Exists(output)) File.Replace(temporary, output, null);
            else File.Move(temporary, output);
            return composition;
        }
        finally
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, true);
        }
    }

    // Why a package's products cannot join the catalog, or null; the one judgement Compose and `ship-authoring validate` share.
    // `items` is the shipped catalog. A product's bin may name only a product line the shipped catalog holds or one of the
    // package's own products (and that line must not be a bin itself): the catalog read refuses any other bin, and a line in
    // another package is no promise, since packages compose independently. With every bin resolved, a hull offered through any of its
    // products is drawn on the map and the schematic by its lines (ShipModVisual.BuildLineMesh builds nothing from none), so an
    // offered hull without any is refused; an unoffered stand-in is left alone. Offered is LoadoutGenerator.IsOffered, the one
    // reader of NotOffered (ruling off-market-is-unoffered-product), resolving a line among the package's own products too.
    public static string MarketFault(CultCache items, ShipAuthoring ship, FactionProductData[] products)
    {
        var own = new Dictionary<CultRecordKey, FactionProductData>();
        foreach (var product in products) own[ProductKey(ship.Id, product.Manufacturer.Key)] = product;
        FactionProductData LineOf(CultRecordRef<FactionProductData> line) => items.Get(line) ?? (own.TryGetValue(line.Key, out var found) ? found : null);
        foreach (var product in products.Where(product => product.Bin != null))
            if (LineOf(product.Bin.Line) is not { } line || line.Bin != null)
                return $"{ship.Id}: product '{product.Name}' bins a line that is neither an unbinned shipped product nor an unbinned product of this package.";
        if (ship.SchematicLines != null && ship.SchematicLines.Any(line => line?.Points != null && line.Points.Length > 0)) return null;
        return products.Any(product => LoadoutGenerator.IsOffered(product, LineOf))
            ? $"{ship.Id}: the hull is offered on the market but has no schematic lines." : null;
    }

    public static Package ReadPackage(string shipPath)
    {
        var path = Path.GetFullPath(shipPath);
        var (hull, ship, products) = ShipAuthoringStore.Read(path);
        return Bind(hull, ship, products, Path.GetDirectoryName(path), path);
    }

    // The package a catalog hull names: its two records come from the catalog, and only the GLB comes from the mod
    // directory (<modsRoot>/<id>/<ModelAsset>). Gameplay reads a mod ship through this, never through its ship.cc.
    public static Package PackageOf(CultCache catalog, HullData hull, string modsRoot)
    {
        var ship = catalog.Get(hull.Visual) ??
            throw new InvalidOperationException($"{hull.Name}: the catalog holds no visual record {hull.Visual.Key.Value}.");
        ShipAuthoringStore.Validate(hull, ship);
        var directory = Path.Combine(Path.GetFullPath(modsRoot), ship.Id);
        return Bind(hull, ship, Array.Empty<FactionProductData>(), directory, Path.Combine(directory, "ship.cc"));
    }

    // The one game-side choice of catalog: the shipped file when no package is installed or none survives composition,
    // otherwise the derived file, composed afresh from the shipped one and the surviving packages. Recomposed every
    // call, so the derived file is never stale and never an authority. Excluded packages come back named, for the menu.
    public static (string Catalog, Exclusion[] Excluded) ResolveCatalog(string shippedCatalog, string derivedCatalog, string modsRoot,
        CultDocumentRegistry registry = null)
    {
        if (!Directory.Exists(modsRoot) ||
            !Directory.GetDirectories(modsRoot).Any(directory => File.Exists(Path.Combine(directory, "ship.cc"))))
            return (shippedCatalog, Array.Empty<Exclusion>());
        Composition composition;
        // A failure of the composition itself (an unwritable derived path, say) is still a mod problem, never a reason not to boot.
        try { composition = Compose(shippedCatalog, derivedCatalog, modsRoot, registry); }
        catch (Exception error) { return (shippedCatalog, new[] { new Exclusion { Package = "(all mods)", Reason = error.Message } }); }
        return (composition.Included.Length == 0 ? shippedCatalog : derivedCatalog, composition.Excluded);
    }

    // The one uninstall: presence under Mods is the only enablement (MR1), so a package leaves by moving, never by deletion,
    // to <parent of modsRoot>/RemovedMods/<package> ('<package> (2)' and on when taken). Moving it back reinstalls it.
    // Returns the destination. Compose and ResolveCatalog never read RemovedMods.
    public static string RemovePackage(string modsRoot, string package)
    {
        var root = Path.GetFullPath(modsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // Containment, not a blacklist: the package must resolve to a strict child of the mods folder whose final name is
        // the name given. A name the filesystem rewrites ('...', 'a.', 'a ', 'CON', 'a:b') resolves to something else.
        if (!IsPackageName(package)) throw new ArgumentException("Not a mod package name.", nameof(package));
        var source = ChildOf(root, package) ?? throw new ArgumentException("Not a mod package name.", nameof(package));
        var info = new DirectoryInfo(source);
        if (!info.Exists) throw new DirectoryNotFoundException("The package is not a directory under the mods folder.");
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("A package that is a link is not removed.", nameof(package));
        var removed = RemovedRoot(modsRoot);
        Directory.CreateDirectory(removed);
        var destination = ChildOf(removed, package);
        for (var copy = 2; destination != null && (Directory.Exists(destination) || File.Exists(destination)); copy++)
            destination = ChildOf(removed, $"{package} ({copy})");
        if (destination == null) throw new ArgumentException("Not a mod package name.", nameof(package));
        Directory.Move(source, destination);
        return destination;
    }

    private static readonly string[] ReservedDeviceNames =
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
          "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    // A name Windows keeps as written: no separator, stream colon or wildcard, no trailing dot or space, and
    // not a device name (with or without an extension). Held on every platform so a mod moves the same way everywhere.
    private static bool IsPackageName(string name) =>
        !string.IsNullOrEmpty(name) && name != "(all mods)" &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|', '/', '\\' }) < 0 &&
        name.All(character => character >= ' ') && !name.EndsWith('.') && !name.EndsWith(' ') &&
        !ReservedDeviceNames.Contains(name.Split('.')[0].TrimEnd(' '), StringComparer.OrdinalIgnoreCase);

    // The full path of `name` directly under `root`, or null when the filesystem would resolve it anywhere else or under
    // another name. The comparison is of resolved path segments, never of a string prefix ('Mods2' is not inside 'Mods').
    private static string ChildOf(string root, string name)
    {
        var full = Path.GetFullPath(Path.Combine(root, name));
        return string.Equals(Path.GetDirectoryName(full), root, StringComparison.Ordinal) &&
               string.Equals(Path.GetFileName(full), name, StringComparison.Ordinal) ? full : null;
    }

    private static string RemovedRoot(string modsRoot) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(modsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), "RemovedMods");

    internal static Package Bind(HullData hull, ShipAuthoring ship, FactionProductData[] products, string directory, string path)
    {
        if (!string.Equals(Path.GetFileName(directory), ship.Id, StringComparison.Ordinal))
            throw new InvalidOperationException($"{path}: ship ID must match its package directory name.");
        var modelPath = Path.GetFullPath(Path.Combine(directory, ship.ModelAsset));
        // Containment is ShipAuthoringStore.Validate's job: it refuses rooted and `..` model paths before this line.
        if (!File.Exists(modelPath) || !string.Equals(Path.GetExtension(modelPath), ".glb", StringComparison.Ordinal))
            throw new InvalidOperationException($"{ship.Id}: model asset must name an existing GLB inside its package.");
        var modelNodes = ReadNodeIds(modelPath);
        foreach (var anchor in ship.Anchors)
            if (!modelNodes.ContainsKey(anchor.ModelNodeId))
                throw new InvalidOperationException($"{ship.Id}: model has no node with aetheria.id={anchor.ModelNodeId} for anchor {anchor.Id}.");
        // Assemble reads a renderer or collider mesh from these anchors' nodes, and the shield node's scale as three positive
        // radii (ruling thrusters-radiators-are-meshes). These refusals cover everything the package's files say about whether
        // the importer can build a node (skin, dangling or empty mesh, not only "names a mesh") and are Assemble's only judge,
        // so a package Compose includes is one the importer's assembler can build; the exhaust emission surface and the
        // glowing radiator are meshes by that same ruling. A weapon mount and a tractor may be empties.
        foreach (var anchor in ship.Anchors)
            if ((anchor.Role == "thruster-emitter" || anchor.Role == "radiator-mesh" || anchor.Role == "map-icon" || anchor.Role == "hull-collider" || anchor.Role == "hull-part") &&
                !modelNodes[anchor.ModelNodeId].HasMesh)
                throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} needs a mesh, but model node {anchor.ModelNodeId} has none the importer can build.");
        foreach (var anchor in ship.Anchors)
            if (anchor.Role == "shield" && !modelNodes[anchor.ModelNodeId].PositiveScale)
                throw new InvalidOperationException($"{ship.Id}: shield anchor {anchor.Id} needs three positive scale radii on model node {anchor.ModelNodeId}, with no matrix.");
        BindExhaust(hull, ship, modelNodes, modelPath);
        BindRig(ship, modelNodes);
        BindParts(hull, ship, modelNodes, modelPath);
        CultRecordRefs.Validate(hull);
        return new Package
        {
            Hull = hull, Visual = ship, Products = products, ModelPath = modelPath,
            NodeIndices = modelNodes.ToDictionary(node => node.Key, node => node.Value.Index, StringComparer.Ordinal)
        };
    }

    // A thruster emitter's mesh is the surface its exhaust is born from, along each triangle's normal, so the mesh has to face
    // the way the exhaust goes. Every thruster is a directional thruster today: its Rotation faces its exhaust, the push
    // is the opposite way, and an emitter triangle whose normal has a non-negative dot with the push would fire exhaust
    // along it (a closed box fires both ways). A thruster of another class, a ring thruster whose exhaust leaves radially,
    // is not this rule's to judge: it would come with its own class on the hardpoint and its own rule beside this one.
    private static void BindExhaust(HullData hull, ShipAuthoring ship, Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)> nodes, string modelPath)
    {
        var emitters = ship.Anchors.Where(anchor => anchor.Role == "thruster-emitter").ToArray();
        if (emitters.Length == 0) return;
        var model = GlbGeometry.Read(modelPath);
        foreach (var anchor in emitters)
        {
            var hardpoint = (hull.Hardpoints ?? new List<HardpointData>())
                .Concat((hull.Parts ?? new List<HullPartData>()).SelectMany(p => p.Hardpoints ?? new List<HardpointData>()))
                .FirstOrDefault(candidate => candidate.Type == HardpointType.Thruster && candidate.Transform == anchor.Id);
            // An emitter anchor with no thruster hardpoint is already a package fault: ShipAuthoringStore.Validate (run by Read and
            // PackageOf before Bind) refuses a mount-role anchor that is not the mount of a hardpoint of its type.
            if (hardpoint == null) continue;
            var facing = hardpoint.Rotation.Direction();
            // The model's frame is glTF's, nose toward +Z and port toward +X (the Blender kit's nose at -Y and port at +X,
            // through the exporter's Y-up conversion): a hardpoint facing (x, y) in the grid faces (-x, 0, y) in the model.
            var push = -new Vector3(-facing.x, 0f, facing.y);
            var wrong = model.Normals((int)nodes[anchor.ModelNodeId].Index).Count(normal => Vector3.Dot(normal, push) >= 0f);
            if (wrong > 0)
                throw new InvalidOperationException($"{ship.Id}: thruster emitter {anchor.Id} has {wrong} face or vertex normal(s) that do not face its exhaust " +
                                                    $"({hardpoint.Rotation}); a directional thruster's emitter fires only along its exhaust, so it must be one-sided, not a closed box.");
        }
    }

    // Resolves the canonical PartSchematicFrame for Core or an articulated part: prefers a direct child GLB
    // schematic-box node (ruling cut-t6-wireframe-box-projection-authoring), falling back to explicit PartSchematicBasis.
    private static PartSchematicFrame ResolvePartFrame(GlbGeometry model, ShipAuthoring ship,
        IReadOnlyDictionary<string, uint> nodeIndices, int parentNodeIndex, string targetKey, string hullColliderId,
        HashSet<string> partIds, Shape shape, PartSchematicBasis explicitBasis, float defaultCellSize, bool allowDefaultCore)
    {
        var boxNode = -1;
        ShipAnchor boxAnchor = null;
        foreach (var anchor in ship.Anchors)
        {
            if (anchor.Role != "schematic-box") continue;
            var target = ShipAuthoringStore.ResolveSchematicBoxTarget(ship.Id, anchor, hullColliderId, partIds);
            if (!string.Equals(target, targetKey, StringComparison.Ordinal)) continue;
            boxAnchor = anchor;
            break;
        }

        if (boxAnchor != null)
        {
            if (!nodeIndices.TryGetValue(boxAnchor.ModelNodeId, out var rawIdx))
                throw new InvalidOperationException($"{ship.Id}: schematic-box anchor {boxAnchor.Id} references missing model node {boxAnchor.ModelNodeId}.");
            boxNode = (int)rawIdx;
            if (model.ParentOf(boxNode) != parentNodeIndex)
                throw new InvalidOperationException($"{ship.Id}: schematic-box anchor {boxAnchor.Id} (node {boxAnchor.ModelNodeId}) must be a direct child of {targetKey} GLB node.");
        }
        else
        {
            boxNode = model.FindSchematicBoxNode(parentNodeIndex, targetKey, hullColliderId, ship.Id);
        }

        if (boxNode >= 0)
        {
            var derived = model.DerivePartSchematicBasis(boxNode, shape, ship.Id, targetKey);
            return PartSchematicFrame.FromBasis(derived);
        }

        if (explicitBasis != null)
            return PartSchematicFrame.FromBasis(explicitBasis);

        if (allowDefaultCore)
            return PartSchematicFrame.DefaultCore(shape, defaultCellSize);

        throw new InvalidOperationException($"{ship.Id}: hull part {targetKey} has neither a GLB schematic-box child node nor an explicit PartSchematicBasis.");
    }

    // Verifies HullData.CoreBasis / Core schematic-box (when authored) and every HullPartData mesh project with non-zero
    // area onto both AxisU and AxisV of their resolved PartSchematicFrame (failing Bind loudly on edge-on, misparented,
    // skewed, or degenerate projections).
    private static void BindParts(HullData hull, ShipAuthoring ship, Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)> nodes, string modelPath)
    {
        var parts = hull.Parts;
        var hasParts = parts != null && parts.Count > 0;
        var hasCoreBasis = hull.CoreBasis != null;
        var hasBoxAnchors = ship.Anchors.Any(a => a.Role == "schematic-box");
        var coreAnchor = ship.Anchors.FirstOrDefault(a => a.Role == "hull-collider");
        if (!hasParts && !hasCoreBasis && !hasBoxAnchors && coreAnchor == null) return;

        var model = GlbGeometry.Read(modelPath);
        var nodeIndices = nodes.ToDictionary(kv => kv.Key, kv => kv.Value.Index, StringComparer.Ordinal);
        var partIds = new HashSet<string>((parts ?? new List<HullPartData>()).Select(p => p.Id), StringComparer.Ordinal);
        var hullColliderId = coreAnchor?.Id ?? "core";

        if (coreAnchor != null)
        {
            var coreNode = (int)nodes[coreAnchor.ModelNodeId].Index;
            var hasCoreBoxAnchor = ship.Anchors.Any(a => a.Role == "schematic-box" &&
                string.Equals(ShipAuthoringStore.ResolveSchematicBoxTarget(ship.Id, a, hullColliderId, partIds), "core", StringComparison.Ordinal));
            var hasCoreBoxChild = !hasCoreBoxAnchor && model.FindSchematicBoxNode(coreNode, "core", hullColliderId, ship.Id) >= 0;
            if (hasCoreBasis || hasCoreBoxAnchor || hasCoreBoxChild)
            {
                var coreFrame = ResolvePartFrame(model, ship, nodeIndices, coreNode, "core", hullColliderId, partIds,
                    hull.Shape, hull.CoreBasis, 1f, allowDefaultCore: false);
                var coreTriangles = model.LocalTrianglesSim(coreNode);
                var coreBvh = MeshBvh.FromTriangles(coreTriangles);
                coreBvh.ComputeBasisExtent(coreFrame, out var coreSpanU, out var coreSpanV);
                if (!(coreSpanU > 1e-4f) || !(coreSpanV > 1e-4f))
                    throw new InvalidOperationException($"{ship.Id}: hull Core mesh projects with zero extent onto HullData.CoreBasis (spanU={coreSpanU:F4}, spanV={coreSpanV:F4}).");
            }
        }

        if (!hasParts) return;
        foreach (var part in parts)
        {
            var anchor = ship.Anchors.First(a => a.Role == "hull-part" && a.Id == part.Id);
            var nodeIndex = (int)nodes[anchor.ModelNodeId].Index;
            var frame = ResolvePartFrame(model, ship, nodeIndices, nodeIndex, part.Id, hullColliderId, partIds,
                part.Shape, part.SchematicBasis, 1f, allowDefaultCore: false);
            var triangles = model.LocalTrianglesSim(nodeIndex);
            var bvh = MeshBvh.FromTriangles(triangles);
            bvh.ComputeBasisExtent(frame, out var spanU, out var spanV);
            if (!(spanU > 1e-4f) || !(spanV > 1e-4f))
                throw new InvalidOperationException($"{ship.Id}: hull part {part.Id} mesh projects with zero extent onto its PartSchematicBasis (spanU={spanU:F4}, spanV={spanV:F4}).");
        }
    }

    // Builds the immutable cached HullHitModel (static per-part local BVHs, visible mount sub-BVHs, and root-first
    // 3D joint hierarchy) once from a validated mod package GLB.
    public static HullHitModel BuildHitModel(HullData hull, ShipAuthoring ship, string modelPath,
        Dictionary<string, uint> nodeIndices, float defaultCellSize = 1f)
    {
        var model = GlbGeometry.Read(modelPath);
        var partList = hull.Parts ?? new List<HullPartData>();

        // Order joints root-first so forward kinematics is a single linear pass.
        var rawJoints = ship.Joints ?? new List<ShipJoint>();
        var orderedJoints = new List<ShipJoint>(rawJoints.Count);
        var addedJoints = new HashSet<string>(StringComparer.Ordinal);
        while (orderedJoints.Count < rawJoints.Count)
        {
            var progress = false;
            foreach (var j in rawJoints)
            {
                if (addedJoints.Contains(j.Id)) continue;
                if (!string.IsNullOrEmpty(j.Parent) && !addedJoints.Contains(j.Parent)) continue;
                orderedJoints.Add(j);
                addedJoints.Add(j.Id);
                progress = true;
            }
            if (!progress) break;
        }

        var jointIndexById = new Dictionary<string, int>(orderedJoints.Count, StringComparer.Ordinal);
        var jointNodes = new HullHitModel.JointNode[orderedJoints.Count];
        for (var i = 0; i < orderedJoints.Count; i++)
        {
            var j = orderedJoints[i];
            jointIndexById[j.Id] = i;
            var parentIndex = !string.IsNullOrEmpty(j.Parent) && jointIndexById.TryGetValue(j.Parent, out var pIdx) ? pIdx : -1;
            var jWorld = model.WorldTransformGlb((int)nodeIndices[j.Id]);
            Matrix4x4 restLocal;
            if (parentIndex >= 0)
            {
                var pWorld = model.WorldTransformGlb((int)nodeIndices[orderedJoints[parentIndex].Id]);
                restLocal = Matrix4x4.Invert(pWorld, out var pInv) ? jWorld * pInv : jWorld;
            }
            else
            {
                restLocal = jWorld;
            }
            jointNodes[i] = new HullHitModel.JointNode(j.Id, parentIndex, restLocal, j);
        }

        var partVolumes = new HullHitModel.PartVolume[1 + partList.Count];
        var partNodeIdx = new int[1 + partList.Count];
        var partIds = new HashSet<string>(partList.Select(p => p.Id), StringComparer.Ordinal);

        // Core (PartIndex 0) from hull-collider anchor.
        var coreAnchor = ship.Anchors.Single(a => a.Role == "hull-collider");
        var coreNode = (int)nodeIndices[coreAnchor.ModelNodeId];
        partNodeIdx[0] = coreNode;
        var coreTris = model.LocalTrianglesSim(coreNode);
        var coreFrame = ResolvePartFrame(model, ship, nodeIndices, coreNode, "core", coreAnchor.Id, partIds,
            hull.Shape, hull.CoreBasis, defaultCellSize, allowDefaultCore: true);
        var coreWorldGlb = model.WorldTransformGlb(coreNode);
        partVolumes[0] = new HullHitModel.PartVolume(
            0, "core", MeshBvh.FromTriangles(coreTris), coreFrame, hull.Shape,
            null, -1, Matrix4x4.Identity, GlbFrame.ToSimMatrix(coreWorldGlb), hull.CoreTwoSided);

        var hardpointOwnerPart = new Dictionary<string, (int PartIndex, HardpointData Hardpoint)>(StringComparer.Ordinal);
        foreach (var hp in hull.Hardpoints ?? new List<HardpointData>())
            hardpointOwnerPart[hp.Transform] = (0, hp);

        for (var i = 0; i < partList.Count; i++)
        {
            var part = partList[i];
            var pIndex = i + 1;
            var anchor = ship.Anchors.Single(a => a.Role == "hull-part" && a.Id == part.Id);
            var node = (int)nodeIndices[anchor.ModelNodeId];
            partNodeIdx[pIndex] = node;
            var tris = model.LocalTrianglesSim(node);
            var frame = ResolvePartFrame(model, ship, nodeIndices, node, part.Id, coreAnchor.Id, partIds,
                part.Shape, part.SchematicBasis, defaultCellSize, allowDefaultCore: false);
            var nodeWorldGlb = model.WorldTransformGlb(node);
            var jIdx = !string.IsNullOrEmpty(anchor.Joint) && jointIndexById.TryGetValue(anchor.Joint, out var ji) ? ji : -1;
            Matrix4x4 restToJointGlb;
            if (jIdx >= 0)
            {
                var jWorld = model.WorldTransformGlb((int)nodeIndices[anchor.Joint]);
                restToJointGlb = Matrix4x4.Invert(jWorld, out var jInv) ? nodeWorldGlb * jInv : nodeWorldGlb;
            }
            else
            {
                restToJointGlb = nodeWorldGlb;
            }
            partVolumes[pIndex] = new HullHitModel.PartVolume(
                pIndex, part.Id, MeshBvh.FromTriangles(tris), frame, part.Shape,
                anchor.Joint, jIdx, restToJointGlb, GlbFrame.ToSimMatrix(nodeWorldGlb), part.IsTwoSided);

            foreach (var hp in part.Hardpoints ?? new List<HardpointData>())
                hardpointOwnerPart[hp.Transform] = (pIndex, hp);
        }

        // Visible mounted sub-BVHs (radiator-mesh, weapon-mount with mesh, thruster-emitter).
        var mounts = new List<HullHitModel.MountVolume>();
        foreach (var anchor in ship.Anchors)
        {
            if (anchor.Role != "radiator-mesh" && anchor.Role != "weapon-mount" && anchor.Role != "thruster-emitter")
                continue;
            if (!hardpointOwnerPart.TryGetValue(anchor.Id, out var owner)) continue;
            var mNode = (int)nodeIndices[anchor.ModelNodeId];
            var mTris = model.LocalTrianglesSim(mNode);
            if (mTris.Length == 0) continue;

            var mWorldGlb = model.WorldTransformGlb(mNode);
            var pWorldGlb = model.WorldTransformGlb(partNodeIdx[owner.PartIndex]);
            var relGlb = Matrix4x4.Invert(pWorldGlb, out var pInv) ? mWorldGlb * pInv : mWorldGlb;
            var hpCells = owner.Hardpoint.Shape.Coordinates
                .Select(c => owner.Hardpoint.Position + c)
                .ToArray();
            mounts.Add(new HullHitModel.MountVolume(
                anchor.Id, anchor.Role, owner.PartIndex, owner.Hardpoint.Transform, hpCells,
                MeshBvh.FromTriangles(mTris), GlbFrame.ToSimMatrix(relGlb), owner.Hardpoint.Face));
        }

        return new HullHitModel(true, partVolumes, mounts.ToArray(), jointNodes);
    }

    // The triangles of a GLB as the node tree places them, read for emitter orientation and local-space hit BVHs.
    // Float positions and normals, indices of 1, 2 or 4 bytes or none, no sparse, no compression: a model the
    // exporter writes. Anything else is refused as unreadable rather than guessed at.
    internal sealed class GlbGeometry
    {
        private readonly JObject _json;
        private readonly byte[] _bin;
        private readonly string _path;

        private GlbGeometry(JObject json, byte[] bin, string path) { _json = json; _bin = bin; _path = path; }

        public static GlbGeometry Read(string path)
        {
            var bytes = File.ReadAllBytes(path);
            var jsonLength = (int)BitConverter.ToUInt32(bytes, 12);
            var json = JObject.Parse(Encoding.UTF8.GetString(bytes, 20, jsonLength));
            var at = 20 + jsonLength;
            var bin = at + 8 <= bytes.Length && BitConverter.ToUInt32(bytes, at + 4) == 0x004E4942u
                ? bytes.Skip(at + 8).Take((int)BitConverter.ToUInt32(bytes, at)).ToArray() : Array.Empty<byte>();
            return new GlbGeometry(json, bin, path);
        }

        // Unit normals in the model frame: each triangle's face normal (its winding, flipped when the node's world transform
        // mirrors, as glTF says) and each vertex normal the primitive carries.
        public IEnumerable<Vector3> Normals(int node)
        {
            var world = World(node);
            var mirrored = world.GetDeterminant() < 0f;
            var meshIndex = (int?)_json["nodes"][node]["mesh"];
            if (meshIndex == null) yield break;
            foreach (var primitive in (JArray)_json["meshes"][meshIndex.Value]["primitives"])
            {
                var attributes = (JObject)primitive["attributes"];
                if (primitive["extensions"] is JObject extensions && extensions.Properties().Any(p => HidesGeometry(p.Name)))
                    throw Unreadable($"mesh {meshIndex} is compressed by {extensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
                var normalMatrix = Matrix4x4.Invert(world, out var inverse) ? Matrix4x4.Transpose(inverse) : throw Unreadable($"node {node} has a transform that cannot be inverted");
                var positions = Vectors((int)attributes["POSITION"]).Select(point => Vector3.Transform(point, world)).ToArray();
                var indices = primitive["indices"] == null ? Enumerable.Range(0, positions.Length).ToArray() : Indices((int)primitive["indices"]);
                for (var i = 0; i + 2 < indices.Length; i += 3)
                {
                    var face = Vector3.Cross(positions[indices[i + 1]] - positions[indices[i]], positions[indices[i + 2]] - positions[indices[i]]);
                    if (face.LengthSquared() < 1e-12f) continue;
                    yield return Vector3.Normalize(mirrored ? -face : face);
                }
                if (attributes["NORMAL"] != null)
                    foreach (var normal in Vectors((int)attributes["NORMAL"]))
                        if (normal.LengthSquared() > 1e-12f) yield return Vector3.Normalize(Vector3.TransformNormal(normal, normalMatrix));
            }
        }

        // Local-space triangles of a GLB node converted to Sim space (X-mirrored via GlbFrame).
        public MeshBvh.Triangle[] LocalTrianglesSim(int node)
        {
            var meshIndex = (int?)_json["nodes"][node]["mesh"];
            if (meshIndex == null) return Array.Empty<MeshBvh.Triangle>();
            var list = new List<MeshBvh.Triangle>();
            foreach (var primitive in (JArray)_json["meshes"][meshIndex.Value]["primitives"])
            {
                var attributes = (JObject)primitive["attributes"];
                if (primitive["extensions"] is JObject extensions && extensions.Properties().Any(p => HidesGeometry(p.Name)))
                    throw Unreadable($"mesh {meshIndex} is compressed by {extensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
                var positions = Vectors((int)attributes["POSITION"]);
                var indices = primitive["indices"] == null ? Enumerable.Range(0, positions.Length).ToArray() : Indices((int)primitive["indices"]);
                for (var i = 0; i + 2 < indices.Length; i += 3)
                {
                    var v0 = GlbFrame.ToSimPoint(positions[indices[i]]);
                    var v1 = GlbFrame.ToSimPoint(positions[indices[i + 1]]);
                    var v2 = GlbFrame.ToSimPoint(positions[indices[i + 2]]);
                    list.Add(new MeshBvh.Triangle(v0, v1, v2));
                }
            }
            return list.ToArray();
        }

        public Matrix4x4 WorldTransformGlb(int node) => World(node);

        public int ParentOf(int node)
        {
            var nodes = _json["nodes"] as JArray;
            if (nodes == null) return -1;
            for (var parent = 0; parent < nodes.Count; parent++)
            {
                var children = nodes[parent]["children"] as JArray;
                if (children == null) continue;
                for (var c = 0; c < children.Count; c++)
                    if ((int)children[c] == node) return parent;
            }
            return -1;
        }

        public int[] DirectChildren(int node)
        {
            var nodes = _json["nodes"] as JArray;
            if (nodes == null || node < 0 || node >= nodes.Count) return Array.Empty<int>();
            var children = nodes[node]["children"] as JArray;
            if (children == null || children.Count == 0) return Array.Empty<int>();
            var result = new int[children.Count];
            for (var i = 0; i < children.Count; i++) result[i] = (int)children[i];
            return result;
        }

        public Matrix4x4 LocalTransformGlb(int node) => Local((JObject)_json["nodes"][node]);

        public bool TryLocalMeshBoundsSim(int node, out float3 minSim, out float3 maxSim)
        {
            minSim = float3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            maxSim = float3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            var meshIndex = (int?)_json["nodes"][node]["mesh"];
            if (meshIndex == null) return false;
            var found = false;
            foreach (var primitive in (JArray)_json["meshes"][meshIndex.Value]["primitives"])
            {
                var attributes = (JObject)primitive["attributes"];
                if (primitive["extensions"] is JObject extensions && extensions.Properties().Any(p => HidesGeometry(p.Name)))
                    throw Unreadable($"mesh {meshIndex} is compressed by {extensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
                if (attributes["POSITION"] == null) continue;
                var positions = Vectors((int)attributes["POSITION"]);
                for (var i = 0; i < positions.Length; i++)
                {
                    var p = GlbFrame.ToSimPoint(positions[i]);
                    minSim = min(minSim, p);
                    maxSim = max(maxSim, p);
                    found = true;
                }
            }
            return found;
        }

        public int FindSchematicBoxNode(int parentNode, string targetKey, string hullColliderId, string shipId)
        {
            var nodes = _json["nodes"] as JArray;
            if (nodes == null) return -1;
            var expectedPrimary = "schematic:" + targetKey;
            var expectedAlt = string.Equals(targetKey, "core", StringComparison.Ordinal) && !string.IsNullOrEmpty(hullColliderId)
                ? "schematic:" + hullColliderId : null;
            var matched = -1;
            foreach (var childIdx in DirectChildren(parentNode))
            {
                if (childIdx < 0 || childIdx >= nodes.Count) continue;
                var child = nodes[childIdx] as JObject;
                if (child == null) continue;
                var role = child["extras"]?["aetheria.role"]?.Type == JTokenType.String ? (string)child["extras"]["aetheria.role"] : null;
                var id = child["extras"]?["aetheria.id"]?.Type == JTokenType.String ? (string)child["extras"]["aetheria.id"] : null;
                var name = child["name"]?.Type == JTokenType.String ? (string)child["name"] : null;
                var isMatch =
                    string.Equals(role, "schematic-box", StringComparison.Ordinal) ||
                    string.Equals(id, expectedPrimary, StringComparison.Ordinal) ||
                    (expectedAlt != null && string.Equals(id, expectedAlt, StringComparison.Ordinal)) ||
                    string.Equals(name, expectedPrimary, StringComparison.Ordinal) ||
                    (expectedAlt != null && string.Equals(name, expectedAlt, StringComparison.Ordinal));
                if (!isMatch) continue;
                if (matched >= 0)
                    throw new InvalidOperationException($"{shipId}: multiple schematic-box child nodes found under {targetKey}.");
                matched = childIdx;
            }
            return matched;
        }

        public PartSchematicBasis DerivePartSchematicBasis(int boxNode, Shape shape, string shipId, string targetLabel)
        {
            var mSim = GlbFrame.ToSimMatrix(LocalTransformGlb(boxNode));
            var vecX = float3(mSim.M11, mSim.M12, mSim.M13);
            var vecY = float3(mSim.M21, mSim.M22, mSim.M23);
            var vecZ = float3(mSim.M31, mSim.M32, mSim.M33);

            var lenX = length(vecX);
            var lenY = length(vecY);
            var lenZ = length(vecZ);
            if (!float.IsFinite(lenX) || !float.IsFinite(lenY) || !float.IsFinite(lenZ) ||
                lenX <= 1e-4f || lenY <= 1e-4f || lenZ <= 1e-4f)
                throw new InvalidOperationException($"{shipId}: schematic-box for {targetLabel} has degenerate scale.");

            var axisU = vecX / lenX;
            var normal = vecY / lenY;
            var axisV = vecZ / lenZ;
            const float orthoTol = 1e-3f;
            if (MathF.Abs(dot(axisU, axisV)) > orthoTol ||
                MathF.Abs(dot(axisU, normal)) > orthoTol ||
                MathF.Abs(dot(axisV, normal)) > orthoTol)
                throw new InvalidOperationException($"{shipId}: schematic-box for {targetLabel} has skewed or non-orthogonal transform.");

            float3 localCenter;
            float3 localSpan;
            if (TryLocalMeshBoundsSim(boxNode, out var localMin, out var localMax))
            {
                localCenter = (localMin + localMax) * 0.5f;
                localSpan = localMax - localMin;
            }
            else
            {
                // Meshless Empty cube: unit half-extents [-1, +1] matching ShieldEnvelope convention.
                localCenter = float3.zero;
                localSpan = float3(2f, 2f, 2f);
            }

            var spanU = localSpan.x * lenX;
            var spanV = localSpan.z * lenZ;
            if (!float.IsFinite(spanU) || !float.IsFinite(spanV) || !(spanU > 1e-4f) || !(spanV > 1e-4f))
                throw new InvalidOperationException($"{shipId}: schematic-box for {targetLabel} has zero projection extent (spanU={spanU:F4}, spanV={spanV:F4}).");

            var w = Math.Max(1, shape?.Width ?? 1);
            var h = Math.Max(1, shape?.Height ?? 1);
            var cellSize = 0.5f * (spanU / w + spanV / h);
            var boxCenter = GlbFrame.TransformPoint(localCenter, mSim);
            var origin = boxCenter - axisU * ((w - 1) * 0.5f * cellSize) - axisV * ((h - 1) * 0.5f * cellSize);

            var basis = new PartSchematicBasis
            {
                Origin = origin,
                AxisU = axisU,
                AxisV = axisV,
                Normal = normal,
                CellSize = cellSize
            };
            if (!PartSchematicFrame.ValidateBasis(basis, out var err))
                throw new InvalidOperationException($"{shipId}: schematic-box for {targetLabel} produced an invalid PartSchematicBasis: {err}.");
            return basis;
        }

        // Row-vector matrices, so a child's world is its local times its parent's world.
        private Matrix4x4 World(int node)
        {
            var parents = new Dictionary<int, int>();
            var nodes = (JArray)_json["nodes"];
            for (var parent = 0; parent < nodes.Count; parent++)
                foreach (var child in nodes[parent]["children"]?.Select(token => (int)token) ?? Enumerable.Empty<int>()) parents[child] = parent;
            var world = Matrix4x4.Identity;
            for (int at = node, steps = 0; steps <= nodes.Count; steps++)
            {
                world *= Local((JObject)nodes[at]);
                if (!parents.TryGetValue(at, out at)) break;
            }
            return world;
        }

        private static Matrix4x4 Local(JObject node)
        {
            if (node["matrix"] is JArray m)
            {
                var v = m.Select(token => (float)token).ToArray();
                return new Matrix4x4(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15]);
            }
            float[] Of(string key, float[] fallback) => node[key] is JArray a ? a.Select(token => (float)token).ToArray() : fallback;
            var scale = Of("scale", new[] { 1f, 1f, 1f });
            var rotation = Of("rotation", new[] { 0f, 0f, 0f, 1f });
            var translation = Of("translation", new[] { 0f, 0f, 0f });
            return Matrix4x4.CreateScale(scale[0], scale[1], scale[2]) *
                   Matrix4x4.CreateFromQuaternion(new Quaternion(rotation[0], rotation[1], rotation[2], rotation[3])) *
                   Matrix4x4.CreateTranslation(translation[0], translation[1], translation[2]);
        }

        // The bytes an accessor reads from: its view's slice of the BIN chunk, at the view's stride.
        private (int Offset, int Stride, int Count, int Component, string Type) Locate(int accessor)
        {
            var a = (JObject)_json["accessors"][accessor];
            if (a["sparse"] != null || a["bufferView"] == null) throw Unreadable($"accessor {accessor} is sparse or has no buffer view");
            var view = (JObject)_json["bufferViews"][(int)a["bufferView"]];
            if (view["extensions"] is JObject viewExtensions && viewExtensions.Properties().Any(p => HidesGeometry(p.Name)))
                throw Unreadable($"accessor {accessor} is compressed by {viewExtensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
            var component = (int)a["componentType"];
            var type = (string)a["type"];
            var width = (component == 5126 || component == 5125 ? 4 : component == 5123 ? 2 : 1) * (type == "VEC3" ? 3 : 1);
            var offset = ((int?)view["byteOffset"] ?? 0) + ((int?)a["byteOffset"] ?? 0);
            var stride = (int?)view["byteStride"] ?? width;
            var count = (int)a["count"];
            if (offset < 0 || count < 0 || (count > 0 && offset + (long)(count - 1) * stride + width > _bin.Length)) throw Unreadable($"accessor {accessor} reaches past the BIN chunk");
            return (offset, stride, count, component, type);
        }

        private Vector3[] Vectors(int accessor)
        {
            var (offset, stride, count, component, type) = Locate(accessor);
            if (component != 5126 || type != "VEC3") throw Unreadable($"accessor {accessor} is not float VEC3");
            var result = new Vector3[count];
            for (var i = 0; i < count; i++)
            {
                var at = offset + i * stride;
                result[i] = new Vector3(BitConverter.ToSingle(_bin, at), BitConverter.ToSingle(_bin, at + 4), BitConverter.ToSingle(_bin, at + 8));
            }
            return result;
        }

        private int[] Indices(int accessor)
        {
            var (offset, stride, count, component, type) = Locate(accessor);
            if (type != "SCALAR" || component != 5121 && component != 5123 && component != 5125) throw Unreadable($"accessor {accessor} is not an index accessor");
            var result = new int[count];
            for (var i = 0; i < count; i++)
            {
                var at = offset + i * stride;
                result[i] = component == 5121 ? _bin[at] : component == 5123 ? BitConverter.ToUInt16(_bin, at) : (int)BitConverter.ToUInt32(_bin, at);
            }
            return result;
        }

        // The extensions that store geometry in a form this reader does not decode; any other (materials, variants) leaves the
        // positions and normals where the accessors say.
        private static bool HidesGeometry(string extension) => extension == "KHR_draco_mesh_compression" || extension == "EXT_meshopt_compression";

        private InvalidOperationException Unreadable(string reason) => new InvalidOperationException($"{_path}: emitter geometry is unreadable: {reason}.");
    }

    // The rig the record states must be the rig the model has: every joint is a node, each joint's Parent and each mount's
    // Joint is the nearest joint above its node, ancestors without an id being walked through by ReadNodeIds, and a radiator
    // mesh sits under no joint.
    private static void BindRig(ShipAuthoring ship, Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)> nodes)
    {
        var joints = new HashSet<string>((ship.Joints ?? new List<ShipJoint>()).Select(joint => joint.Id), StringComparer.Ordinal);
        var idAt = nodes.ToDictionary(node => (int)node.Value.Index, node => node.Key);
        // Parent is already the nearest ancestor that carries an id, so the walk up is the chain of those.
        string JointAbove(string nodeId)
        {
            // glTF forbids cycles; the bound keeps a malformed model from hanging the binder.
            var parent = nodes[nodeId].Parent;
            for (var steps = 0; parent >= 0 && steps <= nodes.Count; steps++, parent = nodes[idAt[parent]].Parent)
                if (joints.Contains(idAt[parent])) return idAt[parent];
            return null;
        }

        foreach (var joint in ship.Joints ?? new List<ShipJoint>())
        {
            if (!nodes.ContainsKey(joint.Id))
                throw new InvalidOperationException($"{ship.Id}: model has no node with aetheria.id={joint.Id} for a joint.");
            if (!string.Equals(JointAbove(joint.Id) ?? "", joint.Parent ?? "", StringComparison.Ordinal))
                throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} must name the nearest joint above its model node as its Parent.");
        }
        foreach (var anchor in ship.Anchors.Where(anchor => RigChains.Actuates(anchor.Role) || anchor.Role == "radiator-mesh"))
        {
            var above = JointAbove(anchor.ModelNodeId);
            if (string.Equals(above ?? "", anchor.Joint ?? "", StringComparison.Ordinal)) continue;
            throw new InvalidOperationException(anchor.Role == "radiator-mesh"
                ? $"{ship.Id}: {anchor.Role} anchor {anchor.Id} sits under a joint in the model."
                : $"{ship.Id}: {(anchor.Role == "weapon-mount" ? "weapon mount" : anchor.Role == "hull-part" ? "hull part" : "thruster emitter")} {anchor.Id} must name the nearest joint above its model node as its Joint.");
        }
    }

    // No matrix, and every scale component (default 1) above zero: what Assemble's shield radii need.
    private static bool PositiveScale(JObject node) =>
        node["matrix"] == null && (node["scale"] == null || node["scale"].Select(component => (double)component).All(component => component > 0));

    // A mesh the importer builds as a plain mesh node: no skin (glTFast makes a skinned node a SkinnedMeshRenderer, which
    // Assemble's MeshRenderer/MeshFilter reads cannot see), a mesh index inside meshes, at least one primitive, and every
    // primitive with POSITION and a mode absent or 4 (triangles). Geometry accessors and buffers are not read.
    private static bool BuildsMesh(JObject json, JObject node)
    {
        if (node["skin"] != null && node["skin"].Type != JTokenType.Null) return false;
        var meshes = json["meshes"] as JArray;
        if (node["mesh"] == null || node["mesh"].Type != JTokenType.Integer || meshes == null) return false;
        var index = (long)node["mesh"];
        if (index < 0 || index >= meshes.Count) return false;
        var primitives = (meshes[(int)index] as JObject)?["primitives"] as JArray;
        return primitives != null && primitives.Count > 0 && primitives.All(primitive =>
            primitive is JObject p && p["attributes"]?["POSITION"] != null &&
            (p["mode"] == null || (p["mode"].Type == JTokenType.Integer && (int)p["mode"] == 4)));
    }

    // GLB is the xenos asset boundary. Only its node extras, whether each node carries a mesh the importer builds as a plain mesh node, and its nearest identified ancestor's node index
    // (-1 for none) are read here, plus whether the node's scale is three positive radii with no matrix; geometry belongs to the runtime importer.
    public static Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)> ReadNodeIds(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 20 || reader.ReadUInt32() != 0x46546C67 || reader.ReadUInt32() != 2 ||
            reader.ReadUInt32() != stream.Length)
            throw new InvalidOperationException($"{path}: invalid GLB 2 header.");
        var chunkLength = reader.ReadUInt32();
        if (reader.ReadUInt32() != 0x4E4F534A || chunkLength > stream.Length - stream.Position)
            throw new InvalidOperationException($"{path}: missing GLB JSON chunk.");
        var json = JObject.Parse(Encoding.UTF8.GetString(reader.ReadBytes((int)chunkLength)));
        var ids = new Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)>(StringComparer.Ordinal);
        var nodes = (json["nodes"]?.OfType<JObject>() ?? Enumerable.Empty<JObject>()).ToArray();
        var parents = Enumerable.Repeat(-1, nodes.Length).ToArray();
        for (var parent = 0; parent < nodes.Length; parent++)
            foreach (var child in nodes[parent]["children"]?.Select(token => (int)token) ?? Enumerable.Empty<int>())
                if (child >= 0 && child < nodes.Length) parents[child] = parent;
        uint index = 0;
        foreach (var node in nodes)
        {
            var id = (string)node["extras"]?["aetheria.id"];
            if (string.IsNullOrEmpty(id)) { index++; continue; }
            if (!ids.TryAdd(id, (index, BuildsMesh(json, node), IdentifiedAncestor(parents, nodes, (int)index), PositiveScale(node))))
                throw new InvalidOperationException($"{path}: duplicate GLB node aetheria.id={id}.");
            index++;
        }
        return ids;
    }

    private static int IdentifiedAncestor(int[] parents, JObject[] nodes, int index)
    {
        var parent = parents[index];
        for (var steps = 0; parent >= 0 && steps <= nodes.Length; steps++, parent = parents[parent])
            if (!string.IsNullOrEmpty((string)nodes[parent]["extras"]?["aetheria.id"])) return parent;
        return -1;
    }
}
