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
        public uint[] SchematicBoxNodeIndices = Array.Empty<uint>();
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
        var rootTrimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var outputTrimmed = output.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = rootTrimmed + Path.DirectorySeparatorChar;
        if (string.Equals(outputTrimmed, rootTrimmed, StringComparison.OrdinalIgnoreCase) ||
            output.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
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
                var index = new CatalogCollisionIndex(cache);
                foreach (var (directory, package) in packages)
                {
                    var (hull, ship) = (package.Hull, package.Visual);
                    CollectCatalogCollisionFaults(index, hull, ship, package.Products,
                        reason => Exclude(directory, reason),
                        () =>
                        {
                            if (HullKindFault(cache, hull) is { } kindFault) Exclude(directory, kindFault);
                            if (MarketFault(cache, ship, package.Products) is { } marketFault) Exclude(directory, marketFault);
                        });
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

    private readonly struct CatalogCollisionIndex
    {
        public readonly HashSet<CultRecordKey> Keys;
        public readonly HashSet<string> ItemNames;
        public readonly HashSet<string> ShipIds;
        public readonly HashSet<CultRecordKey> FactionKeys;
        public readonly HashSet<string> ProductNames;

        public CatalogCollisionIndex(CultCache cache)
        {
            Keys = new HashSet<CultRecordKey>(cache.AllStoredDocuments.Select(record => record.Key));
            ItemNames = new HashSet<string>(cache.GetAll<ItemData>().Select(item => item.Name), StringComparer.Ordinal);
            ShipIds = new HashSet<string>(cache.GetAll<ShipAuthoring>().Select(existing => existing.Id), StringComparer.Ordinal);
            FactionKeys = new HashSet<CultRecordKey>(cache.GetAll<Faction>().Select(faction => cache.TryGetHandle(faction).Value.Key));
            ProductNames = new HashSet<string>(cache.GetAll<FactionProductData>().Select(product => product.Name), StringComparer.Ordinal);
        }
    }

    private static void CollectCatalogCollisionFaults(
        CatalogCollisionIndex index,
        HullData hull,
        ShipAuthoring ship,
        FactionProductData[] products,
        Action<string> report,
        Action betweenHullAndProducts = null)
    {
        if (index.Keys.Contains(HullKey(ship.Id)) || index.Keys.Contains(AuthoringKey(ship.Id)))
            report("a mod key collides with an existing catalog record.");
        if (index.ItemNames.Contains(hull.Name))
            report($"hull name '{hull.Name}' collides with an existing catalog item.");
        if (index.ShipIds.Contains(ship.Id))
            report("ship ID collides with an existing catalog ship authoring record.");
        betweenHullAndProducts?.Invoke();
        foreach (var product in products)
        {
            if (!index.FactionKeys.Contains(product.Manufacturer.Key))
                report($"product '{product.Name}' names a manufacturer the shipped catalog holds no faction for.");
            if (index.Keys.Contains(ProductKey(ship.Id, product.Manufacturer.Key)))
                report("a mod product key collides with an existing catalog record.");
            if (index.ProductNames.Contains(product.Name))
                report($"product name '{product.Name}' collides with an existing catalog product.");
        }
    }

    // Shared shipped-catalog collision verdict for Compose and `ship-authoring validate`.
    public static List<string> CatalogCollisionFaults(CultCache shipped, HullData hull, ShipAuthoring ship, FactionProductData[] products)
    {
        if (shipped == null) throw new ArgumentNullException(nameof(shipped));
        var faults = new List<string>();
        CollectCatalogCollisionFaults(new CatalogCollisionIndex(shipped), hull, ship, products ?? Array.Empty<FactionProductData>(), faults.Add);
        return faults;
    }

    // Checks a package against valid sibling packages in modsRoot (excluding packageDir itself) for ID, hull-name, and
    // product-name collisions matching Compose's sibling rules.
    public static List<string> SiblingCollisionFaults(string modsRoot, string packageDir, HullData hull, ShipAuthoring ship, FactionProductData[] products)
    {
        var faults = new List<string>();
        if (string.IsNullOrWhiteSpace(modsRoot) || !Directory.Exists(modsRoot)) return faults;

        var selfDir = string.IsNullOrWhiteSpace(packageDir)
            ? null
            : Path.GetFullPath(packageDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var pathComparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var idCollisions = new List<string>();
        var hullCollisions = new List<string>();
        var productCollisions = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var ownProductNames = new HashSet<string>((products ?? Array.Empty<FactionProductData>()).Select(p => p.Name), StringComparer.Ordinal);

        foreach (var directory in Directory.GetDirectories(Path.GetFullPath(modsRoot)).OrderBy(p => p, StringComparer.Ordinal))
        {
            var normalizedDir = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (selfDir != null && string.Equals(normalizedDir, selfDir, pathComparison)) continue;

            var shipCc = Path.Combine(directory, "ship.cc");
            if (!File.Exists(shipCc)) continue;

            Package sibling;
            try { sibling = ReadPackage(shipCc); }
            catch { continue; }

            var dirName = Path.GetFileName(directory);
            if (string.Equals(sibling.Visual.Id, ship.Id, StringComparison.Ordinal))
                idCollisions.Add(dirName);
            if (string.Equals(sibling.Hull.Name, hull.Name, StringComparison.Ordinal))
                hullCollisions.Add(dirName);
            foreach (var sibProduct in sibling.Products)
            {
                if (!ownProductNames.Contains(sibProduct.Name)) continue;
                if (!productCollisions.TryGetValue(sibProduct.Name, out var dirs))
                    productCollisions[sibProduct.Name] = dirs = new List<string>();
                if (!dirs.Contains(dirName, StringComparer.Ordinal))
                    dirs.Add(dirName);
            }
        }

        if (idCollisions.Count > 0)
            faults.Add($"ship ID '{ship.Id}' is also claimed by {string.Join(", ", idCollisions)}.");
        if (hullCollisions.Count > 0)
            faults.Add($"hull name '{hull.Name}' is also claimed by {string.Join(", ", hullCollisions)}.");
        foreach (var kv in productCollisions.OrderBy(e => e.Key, StringComparer.Ordinal))
            faults.Add($"product name '{kv.Key}' is also claimed by {string.Join(", ", kv.Value)}.");
        return faults;
    }

    // Shared hull-kind & Facility-hardpoint verdict for Compose, `ship-authoring validate`, and `ship-authoring push`.
    // Extends StationKinds.HullKindFault to articulated HullPartData hardpoints as well, and allows catalog == null
    // when checking non-station hulls outside a game root.
    public static string HullKindFault(CultCache catalog, HullData hull)
    {
        if (hull == null) return null;
        if (catalog != null || hull.HullType != HullType.Station)
        {
            if (StationKinds.HullKindFault(catalog, hull) is { } fault) return fault;
        }
        if (hull.HullType != HullType.Station &&
            hull.Parts != null &&
            hull.Parts.Any(part => part?.Hardpoints != null && part.Hardpoints.Any(hp => hp?.Type == HardpointType.Facility)))
        {
            return $"Hull '{hull.Name}' is a {hull.HullType} and has a Facility row on a hull part; only a station hull takes facilities.";
        }
        return null;
    }

    // Why a package's products cannot join the catalog, or null; the one judgement Compose and `ship-authoring validate` share.
    // `items` is the shipped catalog. A product's bin may name only a product line the shipped catalog holds (owned by the same
    // manufacturer, to prevent cross-faction market sabotage) or one of the package's own products (and that line must not be a
    // bin itself), with a finite non-negative Floor: the catalog read refuses non-finite floors and dangling/chained bins at
    // boot. With every bin resolved, a hull offered through any of its products is drawn on the map and the schematic by its
    // lines (ShipModVisual.BuildLineMesh builds nothing from none), so an offered hull without any is refused; an unoffered
    // stand-in is left alone. Offered is LoadoutGenerator.IsOffered, the one reader of NotOffered (ruling
    // off-market-is-unoffered-product), resolving a line among the package's own products too.
    public static string MarketFault(CultCache items, ShipAuthoring ship, FactionProductData[] products)
    {
        var own = new Dictionary<CultRecordKey, FactionProductData>();
        foreach (var product in products) own[ProductKey(ship.Id, product.Manufacturer.Key)] = product;
        FactionProductData LineOf(CultRecordRef<FactionProductData> line) => items.Get(line) ?? (own.TryGetValue(line.Key, out var found) ? found : null);
        foreach (var product in products.Where(product => product.Bin != null))
        {
            if (!float.IsFinite(product.Bin.Floor) || product.Bin.Floor < 0f)
                return $"{ship.Id}: product '{product.Name}' bin Floor must be finite and not negative.";
            var shippedLine = items.Get(product.Bin.Line);
            var line = shippedLine ?? (own.TryGetValue(product.Bin.Line.Key, out var ownLine) ? ownLine : null);
            if (line == null || line.Bin != null)
                return $"{ship.Id}: product '{product.Name}' bins a line that is neither an unbinned shipped product nor an unbinned product of this package.";
            if (shippedLine != null && !product.Manufacturer.Key.Equals(shippedLine.Manufacturer.Key))
                return $"{ship.Id}: product '{product.Name}' cannot bin a shipped line owned by a different manufacturer.";
        }
        if (ship.SchematicLines != null && ship.SchematicLines.Any(line => line?.Points != null && line.Points.Length > 0)) return null;
        return products.Any(product => LoadoutGenerator.IsOffered(product, LineOf))
            ? $"{ship.Id}: the hull is offered on the market but has no schematic lines." : null;
    }

    public static Package ReadPackage(string shipPath)
    {
        var path = Path.GetFullPath(shipPath);
        var directory = Path.GetDirectoryName(path);
        var name = Path.GetFileName(directory);
        RejectIfReparsePoint(directory, name, "package directory");
        RejectIfReparsePoint(path, name, "package file");
        var (hull, ship, products) = ShipAuthoringStore.Read(path);
        return Bind(hull, ship, products, directory, path);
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
    public static (string Catalog, string[] Included, Exclusion[] Excluded) ResolveCatalogWithIncluded(
        string shippedCatalog, string derivedCatalog, string modsRoot, CultDocumentRegistry registry = null)
    {
        if (!Directory.Exists(modsRoot) ||
            !Directory.GetDirectories(modsRoot).Any(directory => File.Exists(Path.Combine(directory, "ship.cc"))))
            return (shippedCatalog, Array.Empty<string>(), Array.Empty<Exclusion>());
        Composition composition;
        // A failure of the composition itself (an unwritable derived path, say) is still a mod problem, never a reason not to boot.
        try { composition = Compose(shippedCatalog, derivedCatalog, modsRoot, registry); }
        catch (Exception error) { return (shippedCatalog, Array.Empty<string>(), new[] { new Exclusion { Package = "(all mods)", Reason = error.Message } }); }
        return (composition.Included.Length == 0 ? shippedCatalog : derivedCatalog, composition.Included, composition.Excluded);
    }

    public static (string Catalog, Exclusion[] Excluded) ResolveCatalog(string shippedCatalog, string derivedCatalog, string modsRoot,
        CultDocumentRegistry registry = null)
    {
        var (catalog, _, excluded) = ResolveCatalogWithIncluded(shippedCatalog, derivedCatalog, modsRoot, registry);
        return (catalog, excluded);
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

    // Resolves a package-relative asset path (normalizing '\' to '/') and verifies strict containment inside packageDir.
    // Refuses rooted paths, drive letters, '..' segments, trailing-separator self-directories ('./', 'sub/../'), and
    // symlinks / reparse points from packageDir down through every existing segment to the target file.
    internal static string ResolvePackageRelativePath(string packageDir, string shipId, string relativeAsset)
    {
        if (string.IsNullOrWhiteSpace(packageDir))
            throw new ArgumentException("Package directory cannot be null or whitespace.", nameof(packageDir));
        if (string.IsNullOrWhiteSpace(relativeAsset))
            throw new InvalidOperationException($"{shipId}: model asset path cannot be empty.");

        var normalized = relativeAsset.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal) ||
            normalized.EndsWith("/", StringComparison.Ordinal) ||
            Path.IsPathRooted(normalized) ||
            normalized.IndexOf(':') >= 0)
            throw new InvalidOperationException($"{shipId}: asset path '{relativeAsset}' must be a relative file path inside its package.");

        var rawSegments = normalized.Split('/');
        var segments = new List<string>(rawSegments.Length);
        for (var i = 0; i < rawSegments.Length; i++)
        {
            var seg = rawSegments[i];
            if (string.IsNullOrEmpty(seg) || seg == "..")
                throw new InvalidOperationException($"{shipId}: asset path '{relativeAsset}' contains a forbidden path segment.");
            if (seg == ".") continue;
            segments.Add(seg);
        }
        if (segments.Count == 0)
            throw new InvalidOperationException($"{shipId}: asset path '{relativeAsset}' must name a file inside its package.");

        var fullDir = Path.GetFullPath(packageDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullAsset = Path.GetFullPath(Path.Combine(fullDir, string.Join(Path.DirectorySeparatorChar.ToString(), segments)));
        var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (fullAsset.Length <= fullDir.Length + 1 ||
            !fullAsset.StartsWith(fullDir + Path.DirectorySeparatorChar, comparison))
            throw new InvalidOperationException($"{shipId}: asset path '{relativeAsset}' escapes package directory '{fullDir}'.");

        // Never inspect ancestors above fullDir; walk from fullDir down through each existing segment.
        RejectIfReparsePoint(fullDir, shipId, "package directory");
        var cursor = fullDir;
        for (var i = 0; i < segments.Count; i++)
        {
            cursor = Path.Combine(cursor, segments[i]);
            RejectIfReparsePoint(cursor, shipId, "asset path");
        }
        return fullAsset;
    }

    internal static void RejectIfReparsePoint(string path, string shipId, string description)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"{shipId}: {description} '{path}' must not be a symlink or reparse point.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    // Resolves a mod asset under <modsRoot>/<shipId>/<relativeAsset> with strict package-name and containment checks.
    public static string ResolveModAssetPath(string modsRoot, string shipId, string relativeAsset)
    {
        if (string.IsNullOrWhiteSpace(modsRoot))
            throw new ArgumentException("Mods root cannot be null or whitespace.", nameof(modsRoot));
        if (!IsPackageName(shipId))
            throw new InvalidOperationException($"Invalid mod ship ID '{shipId}'.");

        var fullModsRoot = Path.GetFullPath(modsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var modDir = ChildOf(fullModsRoot, shipId)
            ?? throw new InvalidOperationException($"Mod '{shipId}' does not resolve directly under '{fullModsRoot}'.");
        return ResolvePackageRelativePath(modDir, shipId, relativeAsset);
    }

    internal static Package Bind(HullData hull, ShipAuthoring ship, FactionProductData[] products, string directory, string path)
    {
        if (!string.Equals(Path.GetFileName(directory), ship.Id, StringComparison.Ordinal))
            throw new InvalidOperationException($"{path}: ship ID must match its package directory name.");
        if (products != null)
        {
            foreach (var product in products)
                if (product?.Bin != null && (!float.IsFinite(product.Bin.Floor) || product.Bin.Floor < 0f))
                    throw new InvalidOperationException($"{ship.Id}: product '{product.Name}' bin Floor must be finite and not negative.");
        }
        var modelPath = ResolvePackageRelativePath(directory, ship.Id, ship.ModelAsset);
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
        var nodeIndices = modelNodes.ToDictionary(node => node.Key, node => node.Value.Index, StringComparer.Ordinal);
        var model = GlbGeometry.Read(modelPath);
        // BindRig first validates that declared joints exist as GLB nodes, match nearest-joint parentage, and align
        // their rest orientation with Ship Root space.
        BindRig(hull, ship, modelNodes, model);
        model.ValidateMainSceneReachability(ship.Id, ship, nodeIndices);
        foreach (var anchor in ship.Anchors)
        {
            var nodeIndex = (int)modelNodes[anchor.ModelNodeId].Index;
            var requirePositiveDet = anchor.Role == "hull-collider" || anchor.Role == "hull-part" ||
                                     anchor.Role == "shield" || anchor.Role == "schematic-box";
            var isMeshRole = anchor.Role == "thruster-emitter" || anchor.Role == "radiator-mesh" ||
                             anchor.Role == "map-icon" || anchor.Role == "hull-collider" || anchor.Role == "hull-part";
            if (isMeshRole || (anchor.Role == "weapon-mount" && (modelNodes[anchor.ModelNodeId].HasMesh || model.HasDeclaredMesh(nodeIndex))))
                model.ValidateMeshNode(nodeIndex, ship.Id, anchor.Id, requirePositiveDet);
            else
                model.ValidateWorldTransform(nodeIndex, ship.Id, anchor.Id, requirePositiveDet);
        }
        var (schematicBoxes, partFrames) = BindParts(hull, ship, modelNodes, model);
        BindExhaust(hull, ship, modelNodes, model, partFrames);
        CultRecordRefs.Validate(hull);
        return new Package
        {
            Hull = hull, Visual = ship, Products = products, ModelPath = modelPath,
            NodeIndices = nodeIndices,
            SchematicBoxNodeIndices = schematicBoxes
        };
    }

    // A thruster emitter's mesh is the surface its exhaust is born from, along each triangle's normal, so the mesh has to face
    // the way the exhaust goes. Every thruster is a directional thruster today: its Rotation faces its exhaust, the push
    // is the opposite way, and an emitter triangle whose normal has a non-negative dot with the push would fire exhaust
    // along it (a closed box fires both ways). For a thruster mounted on an articulated HullPartData, its rest exhaust
    // direction is evaluated through the part's resolved PartSchematicFrame and rest transform (matching Entity.Orient).
    private static void BindExhaust(HullData hull, ShipAuthoring ship, Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)> nodes,
        GlbGeometry model, Dictionary<string, PartSchematicFrame> partFrames)
    {
        var emitters = ship.Anchors.Where(anchor => anchor.Role == "thruster-emitter").ToArray();
        if (emitters.Length == 0) return;
        var partByHardpoint = new Dictionary<string, (HullPartData Part, HardpointData Hardpoint)>(StringComparer.Ordinal);
        foreach (var part in hull.Parts ?? new List<HullPartData>())
            foreach (var hp in part?.Hardpoints ?? new List<HardpointData>())
                if (hp != null && hp.Type == HardpointType.Thruster && !string.IsNullOrEmpty(hp.Transform))
                    partByHardpoint[hp.Transform] = (part, hp);
        var coreByHardpoint = new Dictionary<string, HardpointData>(StringComparer.Ordinal);
        foreach (var hp in hull.Hardpoints ?? new List<HardpointData>())
            if (hp != null && hp.Type == HardpointType.Thruster && !string.IsNullOrEmpty(hp.Transform))
                coreByHardpoint[hp.Transform] = hp;

        foreach (var anchor in emitters)
        {
            HardpointData hardpoint;
            Vector3 push;
            if (partByHardpoint.TryGetValue(anchor.Id, out var owned))
            {
                hardpoint = owned.Hardpoint;
                var facing = hardpoint.Rotation.Direction();
                if (partFrames != null && partFrames.TryGetValue(owned.Part.Id, out var frame))
                {
                    var partAnchor = ship.Anchors.First(a => a.Role == "hull-part" && a.Id == owned.Part.Id);
                    var partToShipSim = GlbFrame.ToSimMatrix(model.WorldTransformGlb((int)nodes[partAnchor.ModelNodeId].Index));
                    var localVecSim = frame.AxisU * facing.x + frame.AxisV * facing.y;
                    var shipVecSim = GlbFrame.TransformVector(localVecSim, partToShipSim);
                    var exhaustGlb = new Vector3(-shipVecSim.x, shipVecSim.y, shipVecSim.z);
                    push = exhaustGlb.LengthSquared() > 1e-12f
                        ? -Vector3.Normalize(exhaustGlb)
                        : -new Vector3(-facing.x, 0f, facing.y);
                }
                else
                {
                    push = -new Vector3(-facing.x, 0f, facing.y);
                }
            }
            else if (coreByHardpoint.TryGetValue(anchor.Id, out hardpoint))
            {
                var facing = hardpoint.Rotation.Direction();
                // The model's frame is glTF's, nose toward +Z and port toward +X (the Blender kit's nose at -Y and port at +X,
                // through the exporter's Y-up conversion): a hardpoint facing (x, y) in the grid faces (-x, 0, y) in the model.
                push = -new Vector3(-facing.x, 0f, facing.y);
            }
            else
            {
                continue;
            }
            var wrong = model.Normals((int)nodes[anchor.ModelNodeId].Index).Count(normal => !(Vector3.Dot(normal, push) < 0f));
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
    // skewed, or degenerate projections), and refuses any orphaned/misparented schematic-box or hull-part GLB tags.
    private static (uint[] SchematicBoxes, Dictionary<string, PartSchematicFrame> PartFrames) BindParts(
        HullData hull, ShipAuthoring ship, Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)> nodes, GlbGeometry model)
    {
        var parts = hull.Parts;
        var hasParts = parts != null && parts.Count > 0;
        var hasCoreBasis = hull.CoreBasis != null;
        var coreAnchor = ship.Anchors.FirstOrDefault(a => a.Role == "hull-collider");
        var nodeIndices = nodes.ToDictionary(kv => kv.Key, kv => kv.Value.Index, StringComparer.Ordinal);
        var partIds = new HashSet<string>((parts ?? new List<HullPartData>()).Select(p => p.Id), StringComparer.Ordinal);
        var hullColliderId = coreAnchor?.Id ?? "core";
        var partFrames = new Dictionary<string, PartSchematicFrame>(StringComparer.Ordinal);

        var validParentTargets = new Dictionary<int, string>();
        if (coreAnchor != null)
            validParentTargets[(int)nodes[coreAnchor.ModelNodeId].Index] = "core";
        var declaredPartNodes = new HashSet<int>();
        if (hasParts)
        {
            foreach (var part in parts)
            {
                var anchor = ship.Anchors.First(a => a.Role == "hull-part" && a.Id == part.Id);
                var idx = (int)nodes[anchor.ModelNodeId].Index;
                declaredPartNodes.Add(idx);
                validParentTargets[idx] = part.Id;
            }
        }

        var schematicBoxNodes = model.ValidateTaggedNodesAndCollectBoxes(
            ship.Id, validParentTargets, declaredPartNodes, hullColliderId);
        foreach (var anchor in ship.Anchors.Where(a => a.Role == "schematic-box"))
            schematicBoxNodes.Add(nodes[anchor.ModelNodeId].Index);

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

        if (hasParts)
        {
            foreach (var part in parts)
            {
                var anchor = ship.Anchors.First(a => a.Role == "hull-part" && a.Id == part.Id);
                var nodeIndex = (int)nodes[anchor.ModelNodeId].Index;
                var frame = ResolvePartFrame(model, ship, nodeIndices, nodeIndex, part.Id, hullColliderId, partIds,
                    part.Shape, part.SchematicBasis, 1f, allowDefaultCore: false);
                partFrames[part.Id] = frame;
                var triangles = model.LocalTrianglesSim(nodeIndex);
                var bvh = MeshBvh.FromTriangles(triangles);
                bvh.ComputeBasisExtent(frame, out var spanU, out var spanV);
                if (!(spanU > 1e-4f) || !(spanV > 1e-4f))
                    throw new InvalidOperationException($"{ship.Id}: hull part {part.Id} mesh projects with zero extent onto its PartSchematicBasis (spanU={spanU:F4}, spanV={spanV:F4}).");
            }
        }

        return (schematicBoxNodes.OrderBy(index => index).ToArray(), partFrames);
    }

    private static readonly float YawAxisCos = MathF.Cos(5f * MathF.PI / 180f);

    private static int RequireNodeIndex(IReadOnlyDictionary<string, uint> nodeIndices, string nodeId, string shipId, string modelPath, string roleDescription)
    {
        if (nodeIndices == null || string.IsNullOrEmpty(nodeId) || !nodeIndices.TryGetValue(nodeId, out var rawIdx))
            throw new InvalidOperationException($"{shipId}: GLB model '{modelPath}' is missing required {roleDescription} node (aetheria.id='{nodeId}').");
        return (int)rawIdx;
    }

    private static bool JointHasYawDof(ShipJoint joint)
    {
        var dofs = joint?.Min?.Length ?? 0;
        if (dofs == 0 || joint.Axes == null || joint.Axes.Length < 3 * dofs) return false;
        for (var d = 0; d < dofs; d++)
            if (MathF.Abs(joint.Axes[3 * d + 1]) >= YawAxisCos) return true;
        return false;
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
            var jNodeIdx = RequireNodeIndex(nodeIndices, j.Id, ship.Id, modelPath, $"joint '{j.Id}'");
            var jWorld = model.ValidateWorldTransform(jNodeIdx, ship.Id, $"joint {j.Id}", requirePositiveDeterminant: true);
            Matrix4x4 restLocal;
            if (parentIndex >= 0)
            {
                var pNodeIdx = RequireNodeIndex(nodeIndices, orderedJoints[parentIndex].Id, ship.Id, modelPath, $"parent joint '{orderedJoints[parentIndex].Id}'");
                var pWorld = model.WorldTransformGlb(pNodeIdx);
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
        var coreAnchor = (ship.Anchors ?? new List<ShipAnchor>()).FirstOrDefault(a => a.Role == "hull-collider")
            ?? throw new InvalidOperationException($"{ship.Id}: visual record has no hull-collider anchor.");
        var coreNode = RequireNodeIndex(nodeIndices, coreAnchor.ModelNodeId, ship.Id, modelPath, $"hull-collider anchor '{coreAnchor.Id}'");
        partNodeIdx[0] = coreNode;
        var coreWorldGlb = model.ValidateWorldTransform(coreNode, ship.Id, coreAnchor.Id, requirePositiveDeterminant: true);
        var coreTris = model.LocalTrianglesSim(coreNode);
        var coreFrame = ResolvePartFrame(model, ship, nodeIndices, coreNode, "core", coreAnchor.Id, partIds,
            hull.Shape, hull.CoreBasis, defaultCellSize, allowDefaultCore: true);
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
            var anchor = ship.Anchors.FirstOrDefault(a => a.Role == "hull-part" && a.Id == part.Id)
                ?? throw new InvalidOperationException($"{ship.Id}: hull part '{part.Id}' has no hull-part anchor.");
            var node = RequireNodeIndex(nodeIndices, anchor.ModelNodeId, ship.Id, modelPath, $"hull-part anchor '{anchor.Id}'");
            partNodeIdx[pIndex] = node;
            var nodeWorldGlb = model.ValidateWorldTransform(node, ship.Id, anchor.Id, requirePositiveDeterminant: true);
            var tris = model.LocalTrianglesSim(node);
            var frame = ResolvePartFrame(model, ship, nodeIndices, node, part.Id, coreAnchor.Id, partIds,
                part.Shape, part.SchematicBasis, defaultCellSize, allowDefaultCore: false);
            var jIdx = !string.IsNullOrEmpty(anchor.Joint) && jointIndexById.TryGetValue(anchor.Joint, out var ji) ? ji : -1;
            Matrix4x4 restToJointGlb;
            if (jIdx >= 0)
            {
                var jNodeIdx = RequireNodeIndex(nodeIndices, anchor.Joint, ship.Id, modelPath, $"joint '{anchor.Joint}' for hull-part '{part.Id}'");
                var jWorld = model.WorldTransformGlb(jNodeIdx);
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
            var mNode = RequireNodeIndex(nodeIndices, anchor.ModelNodeId, ship.Id, modelPath, $"{anchor.Role} anchor '{anchor.Id}'");
            var mWorldGlb = model.ValidateWorldTransform(mNode, ship.Id, anchor.Id, requirePositiveDeterminant: false);
            var mTris = model.LocalTrianglesSim(mNode);
            if (mTris.Length == 0) continue;

            var pWorldGlb = model.WorldTransformGlb(partNodeIdx[owner.PartIndex]);
            var relGlb = Matrix4x4.Invert(pWorldGlb, out var pInv) ? mWorldGlb * pInv : mWorldGlb;
            var hpCells = owner.Hardpoint.Shape.Coordinates
                .Select(c => owner.Hardpoint.Position + c)
                .ToArray();
            mounts.Add(new HullHitModel.MountVolume(
                anchor.Id, anchor.Role, owner.PartIndex, owner.Hardpoint.Transform, hpCells,
                MeshBvh.FromTriangles(mTris), GlbFrame.ToSimMatrix(relGlb), owner.Hardpoint.Face));
        }

        // Collect yaw-driving weapon joints (excluding any HullPartData root joint and any shared ancestor joint) for
        // Entity.UpdateJointTargets. For a 2-axis turret (e.g. turret.yaw -> turret.pitch -> weapon-mount) where the
        // leaf joint carries no yaw DOF, resolve the exclusive ancestor yaw joint in its chain so azimuth slew works
        // without clobbering sibling mounts or parent hull-part joints.
        var weaponJointList = new List<HullHitModel.WeaponJointNode>();
        if (orderedJoints.Count > 0)
        {
            var partOwnedJoints = new HashSet<string>(
                partVolumes.Where(v => !string.IsNullOrEmpty(v.JointId)).Select(v => v.JointId),
                StringComparer.Ordinal);
            var weaponGroups = ship.Anchors
                .Where(a => a.Role == "weapon-mount" && !string.IsNullOrEmpty(a.Joint) && hardpointOwnerPart.ContainsKey(a.Id))
                .GroupBy(a => a.Joint, StringComparer.Ordinal)
                .ToArray();
            var thrusterGroups = ship.Anchors
                .Where(a => a.Role == "thruster-emitter" && !string.IsNullOrEmpty(a.Joint) && hardpointOwnerPart.ContainsKey(a.Id))
                .GroupBy(a => a.Joint, StringComparer.Ordinal)
                .ToArray();

            var jointChainUsers = new Dictionary<string, int>(StringComparer.Ordinal);
            void MarkChain(string leafJointId, string stopAtJointId)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var cur = leafJointId; !string.IsNullOrEmpty(cur) && cur != stopAtJointId && seen.Add(cur);)
                {
                    if (!jointIndexById.TryGetValue(cur, out var idx)) break;
                    if (stopAtJointId != null && partOwnedJoints.Contains(cur)) break;
                    jointChainUsers[cur] = jointChainUsers.TryGetValue(cur, out var count) ? count + 1 : 1;
                    cur = orderedJoints[idx].Parent;
                }
            }
            foreach (var pv in partVolumes.Where(v => !string.IsNullOrEmpty(v.JointId)))
                MarkChain(pv.JointId, null);
            foreach (var wg in weaponGroups)
            {
                if (partOwnedJoints.Contains(wg.Key)) continue;
                var owner = hardpointOwnerPart[wg.First().Id];
                var stopAt = owner.PartIndex > 0 ? partVolumes[owner.PartIndex].JointId : null;
                MarkChain(wg.Key, stopAt);
            }
            foreach (var tg in thrusterGroups)
            {
                if (partOwnedJoints.Contains(tg.Key)) continue;
                var owner = hardpointOwnerPart[tg.First().Id];
                var stopAt = owner.PartIndex > 0 ? partVolumes[owner.PartIndex].JointId : null;
                MarkChain(tg.Key, stopAt);
            }

            foreach (var group in weaponGroups)
            {
                if (partOwnedJoints.Contains(group.Key)) continue;
                var leadAnchor = group.First();
                var owner = hardpointOwnerPart[leadAnchor.Id];
                var stopAt = owner.PartIndex > 0 ? partVolumes[owner.PartIndex].JointId : null;
                var targetJointId = group.Key;
                if (jointIndexById.TryGetValue(group.Key, out var leafIdx) && !JointHasYawDof(orderedJoints[leafIdx]))
                {
                    // Leaf joint has no yaw DOF (e.g. elevation/pitch joint of a 2-axis turret): walk up exclusive
                    // ancestors below the owning hull part's root joint to find the azimuth/yaw joint.
                    var seen = new HashSet<string>(StringComparer.Ordinal) { group.Key };
                    for (var cur = orderedJoints[leafIdx].Parent; !string.IsNullOrEmpty(cur) && cur != stopAt && seen.Add(cur);)
                    {
                        if (partOwnedJoints.Contains(cur)) break;
                        if (!jointIndexById.TryGetValue(cur, out var curIdx)) break;
                        if (jointChainUsers.TryGetValue(cur, out var users) && users > 1) break;
                        if (JointHasYawDof(orderedJoints[curIdx]))
                        {
                            targetJointId = cur;
                            break;
                        }
                        cur = orderedJoints[curIdx].Parent;
                    }
                }
                var transforms = group.Select(a => hardpointOwnerPart[a.Id].Hardpoint.Transform).Distinct(StringComparer.Ordinal).ToArray();
                weaponJointList.Add(new HullHitModel.WeaponJointNode(
                    targetJointId, owner.PartIndex, owner.Hardpoint.Transform, transforms,
                    owner.Hardpoint.Rotation, owner.Hardpoint.FiringArc));
            }
        }

        return new HullHitModel(true, partVolumes, mounts.ToArray(), jointNodes, weaponJointList.ToArray());
    }

    private static bool TryReadJsonLong(JToken token, out long value)
    {
        value = 0;
        if (token is not JValue jv || jv.Type != JTokenType.Integer) return false;
        switch (jv.Value)
        {
            case long l:
                value = l;
                return true;
            case int i:
                value = i;
                return true;
            case ulong ul:
                if (ul > long.MaxValue) return false;
                value = (long)ul;
                return true;
            case BigInteger bi:
                if (bi < long.MinValue || bi > long.MaxValue) return false;
                value = (long)bi;
                return true;
            default:
                try
                {
                    value = (long)token;
                    return true;
                }
                catch (OverflowException)
                {
                    return false;
                }
                catch (InvalidCastException)
                {
                    return false;
                }
        }
    }

    private static int ReadGlbIndex(JToken token, int count, string context)
    {
        if (token == null || token.Type != JTokenType.Integer)
            throw new InvalidOperationException($"{context} must be an integer.");
        if (!TryReadJsonLong(token, out var raw) || raw < 0 || raw >= count)
            throw new InvalidOperationException($"{context} index {token} is out of range.");
        return (int)raw;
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
            if (bytes.Length < 20 || BitConverter.ToUInt32(bytes, 0) != 0x46546C67u ||
                BitConverter.ToUInt32(bytes, 4) != 2u || BitConverter.ToUInt32(bytes, 8) != (uint)bytes.Length)
                throw new InvalidOperationException($"{path}: invalid GLB 2 header.");
            var jsonLength = BitConverter.ToUInt32(bytes, 12);
            var jsonType = BitConverter.ToUInt32(bytes, 16);
            if (jsonType != 0x4E4F534Au || jsonLength > (uint)(bytes.Length - 20))
                throw new InvalidOperationException($"{path}: invalid or truncated GLB JSON chunk.");
            var json = JObject.Parse(Encoding.UTF8.GetString(bytes, 20, (int)jsonLength));
            var at = 20L + jsonLength;
            byte[] bin = Array.Empty<byte>();
            if (at < bytes.Length)
            {
                if (at + 8 > bytes.Length)
                    throw new InvalidOperationException($"{path}: truncated GLB BIN chunk header.");
                var binLength = BitConverter.ToUInt32(bytes, (int)at);
                var binType = BitConverter.ToUInt32(bytes, (int)at + 4);
                if (binType == 0x004E4942u)
                {
                    if (binLength > (uint)(bytes.Length - (at + 8)))
                        throw new InvalidOperationException($"{path}: GLB BIN chunk length ({binLength}) exceeds file bounds.");
                    bin = new byte[binLength];
                    Buffer.BlockCopy(bytes, (int)at + 8, bin, 0, (int)binLength);
                }
            }
            return new GlbGeometry(json, bin, path);
        }

        private void CheckGlobalExtensions()
        {
            if (_json["extensionsRequired"] is JArray req)
            {
                foreach (var ext in req)
                {
                    var name = ext?.Type == JTokenType.String ? (string)ext : null;
                    if (name != null && HidesGeometry(name))
                        throw Unreadable($"model requires unsupported geometry compression extension {name}");
                }
            }
        }

        public bool HasDeclaredMesh(int node)
        {
            var nodes = _json["nodes"] as JArray;
            if (nodes == null || node < 0 || node >= nodes.Count || nodes[node] is not JObject obj) return false;
            return obj["mesh"] != null && obj["mesh"].Type != JTokenType.Null;
        }

        private long ReadUnreadableLong(JToken token, string context)
        {
            if (token == null || token.Type != JTokenType.Integer || !TryReadJsonLong(token, out var value))
                throw Unreadable($"{context} is not a valid integer");
            return value;
        }

        private int ReadUnreadableInt(JToken token, string context)
        {
            var value = ReadUnreadableLong(token, context);
            if (value < 0 || value > int.MaxValue)
                throw Unreadable($"{context} ({value}) is out of range");
            return (int)value;
        }

        private JArray PrimitivesOf(int node, out int meshIndex)
        {
            CheckGlobalExtensions();
            var nodes = _json["nodes"] as JArray ?? throw Unreadable("missing nodes array");
            if (node < 0 || node >= nodes.Count || nodes[node] is not JObject nodeObj)
                throw Unreadable($"node {node} is out of range");
            var meshTok = nodeObj["mesh"];
            if (meshTok == null || meshTok.Type == JTokenType.Null)
            {
                meshIndex = -1;
                return null;
            }
            if (meshTok.Type != JTokenType.Integer)
                throw Unreadable($"node {node} has non-integer mesh index");
            meshIndex = ReadUnreadableInt(meshTok, $"node {node} mesh index");
            var meshes = _json["meshes"] as JArray;
            if (meshes == null || meshIndex < 0 || meshIndex >= meshes.Count || meshes[meshIndex] is not JObject meshObj)
                throw Unreadable($"mesh {meshIndex} is out of range");
            var primitives = meshObj["primitives"] as JArray;
            if (primitives == null || primitives.Count == 0)
                throw Unreadable($"mesh {meshIndex} has no primitives");
            return primitives;
        }

        public void ValidateMainSceneReachability(string shipId, ShipAuthoring ship, IReadOnlyDictionary<string, uint> nodeIndices)
        {
            var nodes = _json["nodes"] as JArray;
            var nodeCount = nodes?.Count ?? 0;
            var scenesTok = _json["scenes"];
            if (scenesTok is not JArray scenes || scenes.Count == 0)
                throw new InvalidOperationException($"{shipId}: GLB has no scenes; a default main scene is required for instantiation.");
            var sceneTok = _json["scene"];
            if (sceneTok == null || sceneTok.Type != JTokenType.Integer)
                throw new InvalidOperationException($"{shipId}: GLB has no default main scene index ('scene'); a default main scene is required for instantiation.");
            if (!TryReadJsonLong(sceneTok, out var sceneRaw) || sceneRaw < 0 || sceneRaw >= scenes.Count || scenes[(int)sceneRaw] is not JObject mainScene)
                throw new InvalidOperationException($"{shipId}: GLB main scene index {sceneTok} is out of range (scenes count {scenes.Count}).");
            var sceneIdx = (int)sceneRaw;
            var rootNodesTok = mainScene["nodes"];
            if (rootNodesTok is not JArray rootNodes || rootNodes.Count == 0)
                throw new InvalidOperationException($"{shipId}: GLB main scene {sceneIdx} has no root nodes.");

            var hasParent = new bool[nodeCount];
            if (nodes != null)
            {
                for (var p = 0; p < nodeCount; p++)
                {
                    if (nodes[p] is not JObject parentObj) continue;
                    var childrenTok = parentObj["children"];
                    if (childrenTok == null || childrenTok.Type == JTokenType.Null) continue;
                    if (childrenTok is not JArray childrenArr)
                        throw new InvalidOperationException($"{shipId}: GLB node {p} children must be a JSON array.");
                    for (var c = 0; c < childrenArr.Count; c++)
                    {
                        var childIdx = ReadGlbIndex(childrenArr[c], nodeCount, $"{shipId}: GLB node {p} children[{c}]");
                        hasParent[childIdx] = true;
                    }
                }
            }

            var reachable = new HashSet<int>();
            var stack = new Stack<int>();
            for (var i = 0; i < rootNodes.Count; i++)
            {
                var idx = ReadGlbIndex(rootNodes[i], nodeCount, $"{shipId}: GLB main scene {sceneIdx} nodes[{i}]");
                if (hasParent[idx])
                    throw new InvalidOperationException($"{shipId}: GLB main scene {sceneIdx} nodes[{i}] index {idx} is not a root node (it is a child of another node).");
                if (!reachable.Add(idx))
                    throw new InvalidOperationException($"{shipId}: GLB main scene {sceneIdx} lists duplicate root node index {idx}.");
                stack.Push(idx);
            }

            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (nodes[cur] is not JObject curObj) continue;
                var childrenTok = curObj["children"];
                if (childrenTok == null || childrenTok.Type == JTokenType.Null) continue;
                if (childrenTok is not JArray childrenArr)
                    throw new InvalidOperationException($"{shipId}: GLB node {cur} children must be a JSON array.");
                for (var c = 0; c < childrenArr.Count; c++)
                {
                    var childIdx = ReadGlbIndex(childrenArr[c], nodeCount, $"{shipId}: GLB node {cur} children[{c}]");
                    if (reachable.Add(childIdx)) stack.Push(childIdx);
                }
            }

            foreach (var anchor in ship.Anchors)
            {
                var idx = (int)nodeIndices[anchor.ModelNodeId];
                if (!reachable.Contains(idx))
                    throw new InvalidOperationException($"{shipId}: anchor {anchor.Id} (model node {anchor.ModelNodeId}) is not reachable from GLB main scene {sceneIdx}.");
            }
            foreach (var joint in ship.Joints ?? new List<ShipJoint>())
            {
                if (!nodeIndices.TryGetValue(joint.Id, out var rawIdx)) continue;
                var idx = (int)rawIdx;
                if (!reachable.Contains(idx))
                    throw new InvalidOperationException($"{shipId}: joint {joint.Id} is not reachable from GLB main scene {sceneIdx}.");
            }
        }

        private static bool IsFiniteMatrix(in Matrix4x4 m) =>
            float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
            float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
            float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
            float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);

        public void ValidatePositiveUniformLocalScale(int node, string shipId, string label)
        {
            var nodes = _json["nodes"] as JArray;
            if (nodes == null || node < 0 || node >= nodes.Count || nodes[node] is not JObject nodeObj)
                throw new InvalidOperationException($"{shipId}: node transform for {label} is missing.");
            var scaleTok = nodeObj["scale"];
            if (scaleTok == null || scaleTok.Type == JTokenType.Null) return;
            if (scaleTok is not JArray arr || arr.Count != 3)
                throw new InvalidOperationException($"{shipId}: {label} has invalid local scale array.");
            var s = new float[3];
            for (var i = 0; i < 3; i++)
            {
                if (arr[i].Type != JTokenType.Integer && arr[i].Type != JTokenType.Float)
                    throw new InvalidOperationException($"{shipId}: {label} local scale[{i}] must be a number.");
                s[i] = (float)arr[i];
            }
            if (!float.IsFinite(s[0]) || !float.IsFinite(s[1]) || !float.IsFinite(s[2]) ||
                !(s[0] > 0f) || !(s[1] > 0f) || !(s[2] > 0f))
                throw new InvalidOperationException($"{shipId}: {label} has non-positive local scale ({s[0]:G4}, {s[1]:G4}, {s[2]:G4}); joint nodes and their ancestors must use strictly positive uniform local scale.");
            var maxS = MathF.Max(s[0], MathF.Max(s[1], s[2]));
            if (MathF.Abs(s[0] - s[1]) > 1e-3f * maxS || MathF.Abs(s[0] - s[2]) > 1e-3f * maxS || MathF.Abs(s[1] - s[2]) > 1e-3f * maxS)
                throw new InvalidOperationException($"{shipId}: {label} has non-uniform scale ({s[0]:G4}, {s[1]:G4}, {s[2]:G4}); joint nodes and their ancestors must use strictly positive uniform local scale.");
        }

        public Matrix4x4 ValidateWorldTransform(int node, string shipId, string label, bool requirePositiveDeterminant)
        {
            var world = World(node);
            if (!IsFiniteMatrix(world))
                throw new InvalidOperationException($"{shipId}: node transform for {label} is not finite.");
            var r0 = new Vector3(world.M11, world.M12, world.M13);
            var r1 = new Vector3(world.M21, world.M22, world.M23);
            var r2 = new Vector3(world.M31, world.M32, world.M33);
            var l0 = r0.Length();
            var l1 = r1.Length();
            var l2 = r2.Length();
            if (!float.IsFinite(l0) || !float.IsFinite(l1) || !float.IsFinite(l2) ||
                l0 < 1e-3f || l1 < 1e-3f || l2 < 1e-3f)
                throw new InvalidOperationException($"{shipId}: node transform for {label} has degenerate scale.");
            var det = world.GetDeterminant();
            if (!float.IsFinite(det) || MathF.Abs(det) < 1e-9f)
                throw new InvalidOperationException($"{shipId}: node transform for {label} is singular (det={det:G4}).");
            if (requirePositiveDeterminant && det <= 0f)
                throw new InvalidOperationException($"{shipId}: node transform for {label} has negative-scale or mirrored determinant (det={det:G4}).");
            if (!Matrix4x4.Invert(world, out var inv) || !IsFiniteMatrix(inv))
                throw new InvalidOperationException($"{shipId}: node transform for {label} cannot be inverted.");
            return world;
        }

        public void ValidateMeshNode(int node, string shipId, string label, bool requirePositiveDeterminant = false)
        {
            var world = ValidateWorldTransform(node, shipId, label, requirePositiveDeterminant);
            var primitives = PrimitivesOf(node, out var meshIndex);
            if (primitives == null)
                throw new InvalidOperationException($"{shipId}: mesh for {label} is missing.");
            var nonDegenerate = 0;
            foreach (var primTok in primitives)
            {
                if (primTok is not JObject primitive)
                    throw Unreadable($"mesh {meshIndex} contains a non-object primitive");
                if (primitive["extensions"] is JObject extensions && extensions.Properties().Any(p => HidesGeometry(p.Name)))
                    throw Unreadable($"mesh {meshIndex} is compressed by {extensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
                if (primitive["mode"] != null && (!TryReadJsonLong(primitive["mode"], out var mode) || mode != 4))
                    throw Unreadable($"mesh {meshIndex} uses non-triangle primitive mode");
                var attributes = primitive["attributes"] as JObject ?? throw Unreadable($"mesh {meshIndex} primitive has no attributes");
                if (attributes["POSITION"] == null || attributes["POSITION"].Type != JTokenType.Integer)
                    throw Unreadable($"mesh {meshIndex} primitive has no POSITION accessor");
                var positions = Vectors(ReadUnreadableInt(attributes["POSITION"], $"mesh {meshIndex} POSITION accessor"));
                if (attributes["NORMAL"] != null)
                {
                    if (attributes["NORMAL"].Type != JTokenType.Integer)
                        throw Unreadable($"mesh {meshIndex} primitive has invalid NORMAL accessor");
                    Vectors(ReadUnreadableInt(attributes["NORMAL"], $"mesh {meshIndex} NORMAL accessor"));
                }
                int[] indices;
                if (primitive["indices"] == null)
                {
                    indices = Enumerable.Range(0, positions.Length).ToArray();
                }
                else
                {
                    if (primitive["indices"].Type != JTokenType.Integer)
                        throw Unreadable($"mesh {meshIndex} primitive has invalid indices accessor");
                    indices = Indices(ReadUnreadableInt(primitive["indices"], $"mesh {meshIndex} indices accessor"));
                }
                for (var i = 0; i < indices.Length; i++)
                {
                    if (indices[i] < 0 || indices[i] >= positions.Length)
                        throw Unreadable($"mesh {meshIndex} has out-of-range vertex index {indices[i]} (vertex count {positions.Length})");
                }
                var worldPositions = new Vector3[positions.Length];
                for (var i = 0; i < positions.Length; i++)
                {
                    var wp = Vector3.Transform(positions[i], world);
                    if (!float.IsFinite(wp.X) || !float.IsFinite(wp.Y) || !float.IsFinite(wp.Z))
                        throw new InvalidOperationException($"{shipId}: mesh for {label} produces non-finite world vertex positions.");
                    worldPositions[i] = wp;
                }
                for (var i = 0; i + 2 < indices.Length; i += 3)
                {
                    var i0 = indices[i];
                    var i1 = indices[i + 1];
                    var i2 = indices[i + 2];
                    var localFace = Vector3.Cross(positions[i1] - positions[i0], positions[i2] - positions[i0]);
                    var worldFace = Vector3.Cross(worldPositions[i1] - worldPositions[i0], worldPositions[i2] - worldPositions[i0]);
                    var localSq = localFace.LengthSquared();
                    var worldSq = worldFace.LengthSquared();
                    if (!float.IsFinite(localSq) || !float.IsFinite(worldSq))
                        throw new InvalidOperationException($"{shipId}: mesh for {label} contains a triangle with non-finite area.");
                    if (localSq > 1e-12f && worldSq > 1e-12f)
                        nonDegenerate++;
                }
            }
            if (nonDegenerate == 0)
                throw new InvalidOperationException($"{shipId}: mesh for {label} has no non-degenerate triangles.");
        }

        public HashSet<uint> ValidateTaggedNodesAndCollectBoxes(string shipId,
            Dictionary<int, string> validParentTargets, HashSet<int> declaredPartNodes, string hullColliderId)
        {
            var boxes = new HashSet<uint>();
            var nodes = _json["nodes"] as JArray;
            if (nodes == null) return boxes;
            for (var i = 0; i < nodes.Count; i++)
            {
                if (nodes[i] is not JObject node) continue;
                var extras = node["extras"] as JObject;
                var role = extras?["aetheria.role"]?.Type == JTokenType.String ? (string)extras["aetheria.role"] : null;
                var id = extras?["aetheria.id"]?.Type == JTokenType.String ? (string)extras["aetheria.id"] : null;
                var name = node["name"]?.Type == JTokenType.String ? (string)node["name"] : null;

                if (string.Equals(role, "hull-part", StringComparison.Ordinal))
                {
                    if (!declaredPartNodes.Contains(i))
                        throw new InvalidOperationException($"{shipId}: GLB node '{id ?? name ?? i.ToString()}' is tagged aetheria.role=hull-part but matches no declared HullPartData.");
                }

                var isSchematicBox = string.Equals(role, "schematic-box", StringComparison.Ordinal) ||
                                     (id != null && id.StartsWith("schematic:", StringComparison.Ordinal)) ||
                                     (name != null && name.StartsWith("schematic:", StringComparison.Ordinal));
                if (!isSchematicBox) continue;

                var parentIdx = ParentOf(i);
                if (!validParentTargets.TryGetValue(parentIdx, out var parentTarget))
                    throw new InvalidOperationException($"{shipId}: schematic-box GLB node '{id ?? name ?? i.ToString()}' is orphaned or misparented (must be a direct child of core or a declared hull-part).");

                string explicitTarget = null;
                if (id != null && id.StartsWith("schematic:", StringComparison.Ordinal))
                    explicitTarget = id.Substring("schematic:".Length);
                else if (name != null && name.StartsWith("schematic:", StringComparison.Ordinal))
                    explicitTarget = name.Substring("schematic:".Length);

                if (explicitTarget != null)
                {
                    var matchesParent = string.Equals(explicitTarget, parentTarget, StringComparison.Ordinal) ||
                                        (string.Equals(parentTarget, "core", StringComparison.Ordinal) &&
                                         !string.IsNullOrEmpty(hullColliderId) &&
                                         string.Equals(explicitTarget, hullColliderId, StringComparison.Ordinal));
                    if (!matchesParent)
                        throw new InvalidOperationException($"{shipId}: schematic-box GLB node '{id ?? name}' targets '{explicitTarget}' and must be a direct child of '{explicitTarget}', not '{parentTarget}'.");
                }

                boxes.Add((uint)i);
            }
            return boxes;
        }

        // Unit normals in the model frame: each triangle's face normal (its winding, flipped when the node's world transform
        // mirrors, as glTF says) and each vertex normal the primitive carries.
        public IEnumerable<Vector3> Normals(int node)
        {
            var world = World(node);
            var mirrored = world.GetDeterminant() < 0f;
            var primitives = PrimitivesOf(node, out var meshIndex);
            if (primitives == null) yield break;
            foreach (var primTok in primitives)
            {
                var primitive = (JObject)primTok;
                var attributes = (JObject)primitive["attributes"];
                if (primitive["extensions"] is JObject extensions && extensions.Properties().Any(p => HidesGeometry(p.Name)))
                    throw Unreadable($"mesh {meshIndex} is compressed by {extensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
                var normalMatrix = Matrix4x4.Invert(world, out var inverse) ? Matrix4x4.Transpose(inverse) : throw Unreadable($"node {node} has a transform that cannot be inverted");
                var positions = Vectors(ReadUnreadableInt(attributes["POSITION"], $"mesh {meshIndex} POSITION accessor")).Select(point => Vector3.Transform(point, world)).ToArray();
                var indices = primitive["indices"] == null ? Enumerable.Range(0, positions.Length).ToArray() : Indices(ReadUnreadableInt(primitive["indices"], $"mesh {meshIndex} indices accessor"));
                for (var i = 0; i < indices.Length; i++)
                    if (indices[i] < 0 || indices[i] >= positions.Length)
                        throw Unreadable($"mesh {meshIndex} has out-of-range vertex index {indices[i]}");
                for (var i = 0; i + 2 < indices.Length; i += 3)
                {
                    var face = Vector3.Cross(positions[indices[i + 1]] - positions[indices[i]], positions[indices[i + 2]] - positions[indices[i]]);
                    if (face.LengthSquared() < 1e-12f) continue;
                    yield return Vector3.Normalize(mirrored ? -face : face);
                }
                if (attributes["NORMAL"] != null)
                    foreach (var normal in Vectors(ReadUnreadableInt(attributes["NORMAL"], $"mesh {meshIndex} NORMAL accessor")))
                        if (normal.LengthSquared() > 1e-12f) yield return Vector3.Normalize(Vector3.TransformNormal(normal, normalMatrix));
            }
        }

        // Local-space triangles of a GLB node converted to Sim space (X-mirrored via GlbFrame).
        public MeshBvh.Triangle[] LocalTrianglesSim(int node)
        {
            var primitives = PrimitivesOf(node, out var meshIndex);
            if (primitives == null) return Array.Empty<MeshBvh.Triangle>();
            var list = new List<MeshBvh.Triangle>();
            foreach (var primTok in primitives)
            {
                var primitive = (JObject)primTok;
                var attributes = (JObject)primitive["attributes"];
                if (primitive["extensions"] is JObject extensions && extensions.Properties().Any(p => HidesGeometry(p.Name)))
                    throw Unreadable($"mesh {meshIndex} is compressed by {extensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
                var positions = Vectors(ReadUnreadableInt(attributes["POSITION"], $"mesh {meshIndex} POSITION accessor"));
                var indices = primitive["indices"] == null ? Enumerable.Range(0, positions.Length).ToArray() : Indices(ReadUnreadableInt(primitive["indices"], $"mesh {meshIndex} indices accessor"));
                for (var i = 0; i < indices.Length; i++)
                    if (indices[i] < 0 || indices[i] >= positions.Length)
                        throw Unreadable($"mesh {meshIndex} has out-of-range vertex index {indices[i]}");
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
                {
                    var childIdx = ReadGlbIndex(children[c], nodes.Count, $"GLB node {parent} children[{c}]");
                    if (childIdx == node) return parent;
                }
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
            for (var i = 0; i < children.Count; i++)
                result[i] = ReadGlbIndex(children[i], nodes.Count, $"GLB node {node} children[{i}]");
            return result;
        }

        public Matrix4x4 LocalTransformGlb(int node) => Local((JObject)_json["nodes"][node]);

        public bool TryLocalMeshBoundsSim(int node, out float3 minSim, out float3 maxSim)
        {
            minSim = float3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            maxSim = float3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            var primitives = PrimitivesOf(node, out var meshIndex);
            if (primitives == null) return false;
            var found = false;
            foreach (var primTok in primitives)
            {
                if (primTok is not JObject primitive)
                    throw Unreadable($"mesh {meshIndex} contains a non-object primitive");
                if (primitive["extensions"] is JObject extensions && extensions.Properties().Any(p => HidesGeometry(p.Name)))
                    throw Unreadable($"mesh {meshIndex} is compressed by {extensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
                var attributes = primitive["attributes"] as JObject ?? throw Unreadable($"mesh {meshIndex} primitive has no attributes");
                if (attributes["POSITION"] == null || attributes["POSITION"].Type != JTokenType.Integer)
                    throw Unreadable($"mesh {meshIndex} primitive has no POSITION accessor");
                var positions = Vectors(ReadUnreadableInt(attributes["POSITION"], $"mesh {meshIndex} POSITION accessor"));
                for (var i = 0; i < positions.Length; i++)
                {
                    var p = GlbFrame.ToSimPoint(positions[i]);
                    minSim = min(minSim, p);
                    maxSim = max(maxSim, p);
                    found = true;
                }
            }
            if (!found)
                throw Unreadable($"mesh {meshIndex} has no vertices");
            return true;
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
                var extras = child["extras"] as JObject;
                var role = extras?["aetheria.role"]?.Type == JTokenType.String ? (string)extras["aetheria.role"] : null;
                var id = extras?["aetheria.id"]?.Type == JTokenType.String ? (string)extras["aetheria.id"] : null;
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
            var boxObj = (JObject)_json["nodes"][boxNode];
            if (boxObj["scale"] is JArray scaleArr)
            {
                if (scaleArr.Count != 3)
                    throw new InvalidOperationException($"{shipId}: schematic-box for {targetLabel} has invalid scale array.");
                for (var s = 0; s < 3; s++)
                {
                    if (scaleArr[s].Type != JTokenType.Integer && scaleArr[s].Type != JTokenType.Float)
                        throw new InvalidOperationException($"{shipId}: schematic-box for {targetLabel} scale[{s}] must be a number.");
                    var sc = (float)scaleArr[s];
                    if (!float.IsFinite(sc) || !(sc > 0f))
                        throw new InvalidOperationException($"{shipId}: schematic-box for {targetLabel} must have finite strictly positive scale.");
                }
            }

            var mSim = GlbFrame.ToSimMatrix(LocalTransformGlb(boxNode));
            var det = mSim.GetDeterminant();
            if (!float.IsFinite(det) || !(det > 0f))
                throw new InvalidOperationException($"{shipId}: schematic-box for {targetLabel} has negative or degenerate determinant ({det:F4}).");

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
            {
                var childrenTok = nodes[parent]["children"];
                if (childrenTok == null || childrenTok.Type == JTokenType.Null) continue;
                if (childrenTok is not JArray childrenArray)
                    throw new InvalidOperationException($"GLB node {parent} children must be a JSON array.");
                for (var c = 0; c < childrenArray.Count; c++)
                {
                    var child = ReadGlbIndex(childrenArray[c], nodes.Count, $"GLB node {parent} children[{c}]");
                    if (parents.TryGetValue(child, out var existingParent))
                        throw Unreadable($"node {child} has multiple parents ({existingParent} and {parent})");
                    parents[child] = parent;
                }
            }
            var world = Matrix4x4.Identity;
            var visited = new HashSet<int>();
            for (int at = node; ;)
            {
                if (at < 0 || at >= nodes.Count)
                    throw Unreadable($"node index {at} is out of range");
                if (!visited.Add(at))
                    throw Unreadable($"node hierarchy contains a parent cycle involving node {at}");
                world *= Local((JObject)nodes[at]);
                if (!parents.TryGetValue(at, out at)) break;
            }
            return world;
        }

        private static Matrix4x4 Local(JObject node)
        {
            if (node == null) throw new InvalidOperationException("GLB node is null.");
            if (node["matrix"] != null && node["matrix"].Type != JTokenType.Null)
            {
                if (node["matrix"] is not JArray m || m.Count != 16)
                    throw new InvalidOperationException("GLB node matrix must be a 16-element numeric array.");
                var v = new float[16];
                for (var i = 0; i < 16; i++)
                {
                    if (m[i].Type != JTokenType.Integer && m[i].Type != JTokenType.Float)
                        throw new InvalidOperationException($"GLB node matrix[{i}] must be a number.");
                    v[i] = (float)m[i];
                    if (!float.IsFinite(v[i]))
                        throw new InvalidOperationException($"GLB node matrix[{i}] must be finite.");
                }
                if (MathF.Abs(v[3]) > 1e-4f || MathF.Abs(v[7]) > 1e-4f || MathF.Abs(v[11]) > 1e-4f || MathF.Abs(v[15] - 1f) > 1e-4f)
                    throw new InvalidOperationException("GLB node matrix must be an affine transform (fourth column [0, 0, 0, 1]).");
                return new Matrix4x4(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7], v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15]);
            }
            float[] ReadVec(string key, int expectedLen, float[] fallback)
            {
                var tok = node[key];
                if (tok == null || tok.Type == JTokenType.Null) return fallback;
                if (tok is not JArray a || a.Count != expectedLen)
                    throw new InvalidOperationException($"GLB node {key} must be a {expectedLen}-element numeric array.");
                var res = new float[expectedLen];
                for (var i = 0; i < expectedLen; i++)
                {
                    if (a[i].Type != JTokenType.Integer && a[i].Type != JTokenType.Float)
                        throw new InvalidOperationException($"GLB node {key}[{i}] must be a number.");
                    res[i] = (float)a[i];
                    if (!float.IsFinite(res[i]))
                        throw new InvalidOperationException($"GLB node {key}[{i}] must be finite.");
                }
                return res;
            }
            var scale = ReadVec("scale", 3, new[] { 1f, 1f, 1f });
            var rotation = ReadVec("rotation", 4, new[] { 0f, 0f, 0f, 1f });
            var translation = ReadVec("translation", 3, new[] { 0f, 0f, 0f });
            var qLenSq = rotation[0] * rotation[0] + rotation[1] * rotation[1] + rotation[2] * rotation[2] + rotation[3] * rotation[3];
            if (!float.IsFinite(qLenSq) || qLenSq <= 1e-6f || MathF.Abs(MathF.Sqrt(qLenSq) - 1f) > 1e-2f)
                throw new InvalidOperationException("GLB node rotation must be a finite unit quaternion.");
            var q = Quaternion.Normalize(new Quaternion(rotation[0], rotation[1], rotation[2], rotation[3]));
            return Matrix4x4.CreateScale(scale[0], scale[1], scale[2]) *
                   Matrix4x4.CreateFromQuaternion(q) *
                   Matrix4x4.CreateTranslation(translation[0], translation[1], translation[2]);
        }

        // The bytes an accessor reads from: its view's slice of the BIN chunk, at the view's stride.
        private (int Offset, int Stride, int Count, int Component, string Type) Locate(int accessor)
        {
            var accessors = _json["accessors"] as JArray;
            if (accessors == null || accessor < 0 || accessor >= accessors.Count || accessors[accessor] is not JObject a)
                throw Unreadable($"accessor {accessor} is out of range");
            if (a["sparse"] != null || a["bufferView"] == null || a["bufferView"].Type != JTokenType.Integer)
                throw Unreadable($"accessor {accessor} is sparse or has no buffer view");
            var viewIdx = ReadUnreadableInt(a["bufferView"], $"accessor {accessor} bufferView");
            var bufferViews = _json["bufferViews"] as JArray;
            if (bufferViews == null || viewIdx < 0 || viewIdx >= bufferViews.Count || bufferViews[viewIdx] is not JObject view)
                throw Unreadable($"accessor {accessor} references out-of-range bufferView {viewIdx}");
            if (view["buffer"] != null)
            {
                if (view["buffer"].Type != JTokenType.Integer)
                    throw Unreadable($"bufferView {viewIdx} has invalid buffer index");
                var bufIdx = ReadUnreadableLong(view["buffer"], $"bufferView {viewIdx} buffer");
                var buffers = _json["buffers"] as JArray;
                if (bufIdx != 0 || (buffers != null && (bufIdx < 0 || bufIdx >= buffers.Count)))
                    throw Unreadable($"bufferView {viewIdx} references unsupported buffer {bufIdx}");
            }
            if (view["extensions"] is JObject viewExtensions && viewExtensions.Properties().Any(p => HidesGeometry(p.Name)))
                throw Unreadable($"accessor {accessor} is compressed by {viewExtensions.Properties().First(p => HidesGeometry(p.Name)).Name}");
            if (a["componentType"] == null || a["componentType"].Type != JTokenType.Integer ||
                a["type"] == null || a["type"].Type != JTokenType.String ||
                a["count"] == null || a["count"].Type != JTokenType.Integer)
                throw Unreadable($"accessor {accessor} is missing componentType, type, or count");
            var component = ReadUnreadableInt(a["componentType"], $"accessor {accessor} componentType");
            var type = (string)a["type"];
            int compBytes;
            switch (component)
            {
                case 5120:
                case 5121: compBytes = 1; break;
                case 5122:
                case 5123: compBytes = 2; break;
                case 5125:
                case 5126: compBytes = 4; break;
                default: throw Unreadable($"accessor {accessor} has unsupported componentType {component}");
            }
            int compCount;
            switch (type)
            {
                case "SCALAR": compCount = 1; break;
                case "VEC2": compCount = 2; break;
                case "VEC3": compCount = 3; break;
                case "VEC4":
                case "MAT2": compCount = 4; break;
                case "MAT3": compCount = 9; break;
                case "MAT4": compCount = 16; break;
                default: throw Unreadable($"accessor {accessor} has unsupported type {type}");
            }
            var width = compBytes * compCount;
            var viewOffset = view["byteOffset"] != null ? ReadUnreadableInt(view["byteOffset"], $"bufferView {viewIdx} byteOffset") : 0;
            var accOffset = a["byteOffset"] != null ? ReadUnreadableInt(a["byteOffset"], $"accessor {accessor} byteOffset") : 0;
            var offsetLong = (long)viewOffset + accOffset;
            if (offsetLong > _bin.Length)
                throw Unreadable($"accessor {accessor} byteOffset reaches past the BIN chunk");
            int stride;
            if (view["byteStride"] != null)
            {
                if (view["byteStride"].Type != JTokenType.Integer)
                    throw Unreadable($"bufferView {viewIdx} has non-integer byteStride");
                stride = ReadUnreadableInt(view["byteStride"], $"bufferView {viewIdx} byteStride");
                if (stride < width)
                    throw Unreadable($"bufferView {viewIdx} byteStride {stride} is smaller than element width {width}");
            }
            else
            {
                stride = width;
            }
            var count = ReadUnreadableInt(a["count"], $"accessor {accessor} count");
            if (view["byteLength"] != null)
            {
                if (view["byteLength"].Type != JTokenType.Integer)
                    throw Unreadable($"bufferView {viewIdx} has invalid byteLength");
                var viewLen = ReadUnreadableInt(view["byteLength"], $"bufferView {viewIdx} byteLength");
                if ((long)viewOffset + viewLen > _bin.Length)
                    throw Unreadable($"bufferView {viewIdx} reaches past the BIN chunk");
                if (count > 0 && (long)accOffset + (long)(count - 1) * stride + width > viewLen)
                    throw Unreadable($"accessor {accessor} reaches past bufferView {viewIdx}");
            }
            if (count > 0 && offsetLong + (long)(count - 1) * stride + width > _bin.Length)
                throw Unreadable($"accessor {accessor} reaches past the BIN chunk");
            return ((int)offsetLong, stride, count, component, type);
        }

        private Vector3[] Vectors(int accessor)
        {
            var (offset, stride, count, component, type) = Locate(accessor);
            if (component != 5126 || type != "VEC3") throw Unreadable($"accessor {accessor} is not float VEC3");
            var result = new Vector3[count];
            for (var i = 0; i < count; i++)
            {
                var at = offset + i * stride;
                var x = BitConverter.ToSingle(_bin, at);
                var y = BitConverter.ToSingle(_bin, at + 4);
                var z = BitConverter.ToSingle(_bin, at + 8);
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                    throw Unreadable($"accessor {accessor} contains non-finite vertex coordinate");
                result[i] = new Vector3(x, y, z);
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
                if (component == 5121)
                {
                    result[i] = _bin[at];
                }
                else if (component == 5123)
                {
                    result[i] = BitConverter.ToUInt16(_bin, at);
                }
                else
                {
                    var raw = BitConverter.ToUInt32(_bin, at);
                    if (raw > int.MaxValue)
                        throw Unreadable($"accessor {accessor} contains out-of-range 32-bit index {raw}");
                    result[i] = (int)raw;
                }
            }
            return result;
        }

        // The extensions that store geometry in a form this reader does not decode; any other (materials, variants) leaves the
        // positions and normals where the accessors say.
        private static bool HidesGeometry(string extension) => extension == "KHR_draco_mesh_compression" || extension == "EXT_meshopt_compression";

        private InvalidOperationException Unreadable(string reason) => new InvalidOperationException($"{_path}: emitter geometry is unreadable: {reason}.");
    }

    // The rig the record states must be the rig the model has: every joint is a node whose rest orientation keeps its
    // local DOF axes aligned with its authored Ship Root axes, each joint's Parent and each mount's Joint is the nearest
    // joint above its node (ancestors without an id walked through by ReadNodeIds), a Core radiator sits under no joint,
    // and every visible mount belonging to an articulated HullPartData sits under that part's root joint.
    private static void BindRig(HullData hull, ShipAuthoring ship,
        Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)> nodes, GlbGeometry model)
    {
        var joints = new HashSet<string>((ship.Joints ?? new List<ShipJoint>()).Select(joint => joint.Id), StringComparer.Ordinal);
        var idAt = nodes.ToDictionary(node => (int)node.Value.Index, node => node.Key);
        var partRootByHardpoint = new Dictionary<string, (string PartId, string RootJoint)>(StringComparer.Ordinal);
        var partRootByPart = ship.Anchors
            .Where(a => a.Role == "hull-part" && !string.IsNullOrEmpty(a.Joint))
            .ToDictionary(a => a.Id, a => a.Joint, StringComparer.Ordinal);
        foreach (var part in hull.Parts ?? new List<HullPartData>())
        {
            if (part == null || !partRootByPart.TryGetValue(part.Id, out var rootJoint)) continue;
            foreach (var hp in part.Hardpoints ?? new List<HardpointData>())
                if (hp != null && !string.IsNullOrEmpty(hp.Transform))
                    partRootByHardpoint[hp.Transform] = (part.Id, rootJoint);
        }

        // Parent is already the nearest ancestor that carries an id, so the walk up is the chain of those.
        string JointAbove(string nodeId)
        {
            var visited = new HashSet<int>();
            var parent = nodes[nodeId].Parent;
            while (parent >= 0)
            {
                if (!visited.Add(parent))
                    throw new InvalidOperationException($"{ship.Id}: node hierarchy contains a parent cycle involving node {parent}.");
                if (joints.Contains(idAt[parent])) return idAt[parent];
                parent = nodes[idAt[parent]].Parent;
            }
            return null;
        }

        foreach (var joint in ship.Joints ?? new List<ShipJoint>())
        {
            if (!nodes.ContainsKey(joint.Id))
                throw new InvalidOperationException($"{ship.Id}: model has no node with aetheria.id={joint.Id} for a joint.");
            if (!string.Equals(JointAbove(joint.Id) ?? "", joint.Parent ?? "", StringComparison.Ordinal))
                throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} must name the nearest joint above its model node as its Parent.");
            var jointNodeIdx = (int)nodes[joint.Id].Index;
            var world = model.ValidateWorldTransform(jointNodeIdx, ship.Id, $"joint {joint.Id}", requirePositiveDeterminant: true);
            for (var cur = jointNodeIdx; cur >= 0; cur = model.ParentOf(cur))
            {
                var nodeLabel = cur == jointNodeIdx ? $"joint {joint.Id}" : $"ancestor node {cur} of joint {joint.Id}";
                model.ValidatePositiveUniformLocalScale(cur, ship.Id, nodeLabel);
                var w = cur == jointNodeIdx
                    ? world
                    : model.ValidateWorldTransform(cur, ship.Id, nodeLabel, requirePositiveDeterminant: true);
                var cr0 = new Vector3(w.M11, w.M12, w.M13);
                var cr1 = new Vector3(w.M21, w.M22, w.M23);
                var cr2 = new Vector3(w.M31, w.M32, w.M33);
                var cl0 = cr0.Length();
                var cl1 = cr1.Length();
                var cl2 = cr2.Length();
                var maxL = MathF.Max(cl0, MathF.Max(cl1, cl2));
                if (MathF.Abs(cl0 - cl1) > 1e-3f * maxL || MathF.Abs(cl0 - cl2) > 1e-3f * maxL || MathF.Abs(cl1 - cl2) > 1e-3f * maxL)
                    throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} has non-uniform scale ({cl0:G4}, {cl1:G4}, {cl2:G4}); joint nodes and their ancestors must use uniform scale.");
                var cu0 = cr0 / cl0;
                var cu1 = cr1 / cl1;
                var cu2 = cr2 / cl2;
                if (MathF.Abs(Vector3.Dot(cu0, cu1)) > 1e-3f ||
                    MathF.Abs(Vector3.Dot(cu0, cu2)) > 1e-3f ||
                    MathF.Abs(Vector3.Dot(cu1, cu2)) > 1e-3f)
                    throw new InvalidOperationException($"{ship.Id}: joint {joint.Id} has a sheared or non-orthogonal rest transform.");
            }
            var r0 = new Vector3(world.M11, world.M12, world.M13);
            var r1 = new Vector3(world.M21, world.M22, world.M23);
            var r2 = new Vector3(world.M31, world.M32, world.M33);
            var u0 = r0 / r0.Length();
            var u1 = r1 / r1.Length();
            var u2 = r2 / r2.Length();
            var dofs = joint.Min?.Length ?? 0;
            for (var d = 0; d < dofs; d++)
            {
                var axis = Vector3.Normalize(new Vector3(joint.Axes[3 * d], joint.Axes[3 * d + 1], joint.Axes[3 * d + 2]));
                var appliedWorldAxis = Vector3.Normalize(axis.X * u0 + axis.Y * u1 + axis.Z * u2);
                var dotVal = Vector3.Dot(appliedWorldAxis, axis);
                if (dotVal < YawAxisCos)
                    throw new InvalidOperationException(
                        $"{ship.Id}: joint {joint.Id} rest transform rotates DOF {d} axis away from Ship Root space (dot={dotVal:F3}); " +
                        "zero or apply the joint node's rest rotation so its local axis aligns with its authored Ship Root axis.");
            }
        }
        foreach (var anchor in ship.Anchors.Where(anchor => RigChains.Actuates(anchor.Role) || anchor.Role == "radiator-mesh"))
        {
            var above = JointAbove(anchor.ModelNodeId);
            if (partRootByHardpoint.TryGetValue(anchor.Id, out var owned))
            {
                if (string.IsNullOrEmpty(above))
                    throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} belongs to hull part {owned.PartId} and must sit under its root joint {owned.RootJoint} in the model.");
                var chain = RigChains.Chain(ship, above);
                if (anchor.Role == "radiator-mesh"
                    ? !string.Equals(above, owned.RootJoint, StringComparison.Ordinal)
                    : Array.IndexOf(chain, owned.RootJoint) < 0)
                    throw new InvalidOperationException($"{ship.Id}: {anchor.Role} anchor {anchor.Id} belongs to hull part {owned.PartId} and must sit under its root joint {owned.RootJoint} in the model.");
            }
            if (string.Equals(above ?? "", anchor.Joint ?? "", StringComparison.Ordinal)) continue;
            throw new InvalidOperationException(anchor.Role == "radiator-mesh"
                ? (partRootByHardpoint.ContainsKey(anchor.Id)
                    ? $"{ship.Id}: radiator-mesh anchor {anchor.Id} must name the nearest joint above its model node as its Joint."
                    : $"{ship.Id}: {anchor.Role} anchor {anchor.Id} sits under a joint in the model.")
                : $"{ship.Id}: {(anchor.Role == "weapon-mount" ? "weapon mount" : anchor.Role == "hull-part" ? "hull part" : "thruster emitter")} {anchor.Id} must name the nearest joint above its model node as its Joint.");
        }
    }

    // No matrix, and every scale component (default 1) finite and strictly above zero: what Assemble's shield radii need.
    private static bool PositiveScale(JObject node)
    {
        if (node["matrix"] != null && node["matrix"].Type != JTokenType.Null) return false;
        var scaleTok = node["scale"];
        if (scaleTok == null || scaleTok.Type == JTokenType.Null) return true;
        if (scaleTok is not JArray arr || arr.Count != 3) return false;
        for (var i = 0; i < 3; i++)
        {
            if (arr[i].Type != JTokenType.Integer && arr[i].Type != JTokenType.Float) return false;
            var component = (double)arr[i];
            if (!double.IsFinite(component) || !(component > 1e-4)) return false;
        }
        return true;
    }

    // A mesh the importer builds as a plain mesh node: no skin (glTFast makes a skinned node a SkinnedMeshRenderer, which
    // Assemble's MeshRenderer/MeshFilter reads cannot see), a mesh index inside meshes, at least one primitive, and every
    // primitive with POSITION and a mode absent or 4 (triangles). Geometry accessors and buffers are not read.
    private static bool BuildsMesh(JObject json, JObject node)
    {
        if (node["skin"] != null && node["skin"].Type != JTokenType.Null) return false;
        var meshes = json["meshes"] as JArray;
        if (meshes == null || !TryReadJsonLong(node["mesh"], out var index)) return false;
        if (index < 0 || index >= meshes.Count) return false;
        var primitives = (meshes[(int)index] as JObject)?["primitives"] as JArray;
        return primitives != null && primitives.Count > 0 && primitives.All(primitive =>
            primitive is JObject p && p["attributes"] is JObject attrs && attrs["POSITION"] != null &&
            (p["mode"] == null || (TryReadJsonLong(p["mode"], out var mode) && mode == 4)));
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
        JObject[] nodes;
        if (json["nodes"] == null)
        {
            nodes = Array.Empty<JObject>();
        }
        else if (json["nodes"] is JArray nodeArray)
        {
            nodes = new JObject[nodeArray.Count];
            for (var n = 0; n < nodeArray.Count; n++)
            {
                if (nodeArray[n] is not JObject obj)
                    throw new InvalidOperationException($"{path}: GLB nodes[{n}] is not a JSON object.");
                nodes[n] = obj;
            }
        }
        else
        {
            throw new InvalidOperationException($"{path}: GLB nodes must be a JSON array.");
        }
        var parents = Enumerable.Repeat(-1, nodes.Length).ToArray();
        for (var parent = 0; parent < nodes.Length; parent++)
        {
            var childrenTok = nodes[parent]["children"];
            if (childrenTok == null || childrenTok.Type == JTokenType.Null) continue;
            if (childrenTok is not JArray childrenArray)
                throw new InvalidOperationException($"{path}: GLB node {parent} children must be a JSON array.");
            for (var c = 0; c < childrenArray.Count; c++)
            {
                var child = ReadGlbIndex(childrenArray[c], nodes.Length, $"{path}: GLB node {parent} children[{c}]");
                if (parents[child] != -1)
                    throw new InvalidOperationException($"{path}: GLB node {child} has multiple parents ({parents[child]} and {parent}).");
                parents[child] = parent;
            }
        }
        // glTF 2.0 requires the node hierarchy to be a strict forest: reject any parent cycle across all nodes
        // (including unnamed helper chains above joints, shields, tractors, and meshless mounts) before binding.
        var visitState = new byte[nodes.Length];
        for (var start = 0; start < nodes.Length; start++)
        {
            if (visitState[start] == 2) continue;
            for (var at = start; at >= 0; at = parents[at])
            {
                if (visitState[at] == 2) break;
                if (visitState[at] == 1)
                    throw new InvalidOperationException($"{path}: GLB node hierarchy contains a parent cycle involving node {at}.");
                visitState[at] = 1;
            }
            for (var at = start; at >= 0 && visitState[at] == 1; at = parents[at])
                visitState[at] = 2;
        }
        uint index = 0;
        foreach (var node in nodes)
        {
            var idTok = node["extras"] is JObject extras ? extras["aetheria.id"] : null;
            if (idTok == null || idTok.Type == JTokenType.Null) { index++; continue; }
            if (idTok.Type != JTokenType.String)
                throw new InvalidOperationException($"{path}: GLB node {index} has non-string extras['aetheria.id'].");
            var id = (string)idTok;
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
            if (nodes[parent]["extras"] is JObject extras &&
                extras["aetheria.id"] is { Type: JTokenType.String } idTok &&
                !string.IsNullOrEmpty((string)idTok))
                return parent;
        return -1;
    }
}
