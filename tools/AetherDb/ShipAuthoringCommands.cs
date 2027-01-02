using GameCult.Caching;
using GameCult.Caching.MessagePack;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

// Uses the existing database executable; mod authoring does not earn another binary target.
public static class ShipAuthoringCommands
{
    private const string Usage = "ship-authoring create <ship.cc> <stable-id> <name> [--like <shipped ship or station hull name>] | starter <mods-dir> <stable-id> <name> --like <shipped hull name> [--articulated] | regenerate <ship.cc> [apply] | inspect <ship.cc> | open <ship.cc> | push <ship.cc> [apply] (request on stdin) | centre <ship.cc> | validate <ship.cc> | product <ship.cc> <maker> (--name <name> [--description <text>] [--not-offered] | --remove) | price <ship.cc> <price> | stats <ship.cc> [--mass m] [--durability d] [--armor a] [--drag x] [--top-speed v] | kind <ship.cc> <kind-id> | compose <shipped.cc> <derived.cc> <mods-dir>";

    private static readonly string[] StatFlags = { "--mass", "--durability", "--armor", "--drag", "--top-speed" };

    public static int Run(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine(Usage);
            return 1;
        }
        try
        {
            if (args[0] == "compose" && args.Length == 4)
            {
                var composition = ShipModCatalog.Compose(args[1], args[2], args[3]);
                Console.WriteLine($"Composed {composition.Included.Length} mod ships into {Path.GetFullPath(args[2])}");
                foreach (var exclusion in composition.Excluded) Console.Error.WriteLine($"Excluded {exclusion}");
                return composition.Excluded.Length == 0 ? 0 : 1;
            }
            if (args[0] == "inspect" && args.Length == 2)
            {
                var (hull, ship, products) = ShipAuthoringStore.Load(args[1]);
                var partCount = hull.Parts?.Count ?? 0;
                var jointCount = ship.Joints?.Count ?? 0;
                var boxCount = ship.Anchors?.Count(a => a.Role == "schematic-box") ?? 0;
                Console.WriteLine($"{ship.Id}: {hull.Name}, {hull.Hardpoints?.Count ?? 0} hardpoints, {partCount} parts, {jointCount} joints, {boxCount} schematic-boxes, {ship.SchematicLines?.Count ?? 0} lines, {ship.SchematicLines?.Sum(line => line.Points?.Length / 3 ?? 0) ?? 0} points");
                foreach (var product in products) Console.WriteLine($"product {product.Manufacturer.Key.Value}: {product.Name}");
                return 0;
            }
            if (args[0] == "open" && args.Length == 2) return ShipAuthoringPush.Open(args[1], Console.Out);
            if (args[0] == "push" && (args.Length == 2 || args.Length == 3 && args[2] == "apply"))
                return ShipAuthoringPush.Push(args[1], Console.In, args.Length == 3, Console.Out);
            if (args[0] == "centre" && args.Length == 2)
            {
                // The one centre of mass Blender places a ship by: Shape.CenterOfMass in cell coordinates, as "x y".
                var centre = ShipAuthoringStore.Load(args[1]).Hull.Shape.CenterOfMass;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{centre.x:R} {centre.y:R}"));
                return 0;
            }
            if (args[0] == "validate" && args.Length == 2)
            {
                var fullPath = Path.GetFullPath(args[1]);
                var pkgDir = Path.GetDirectoryName(fullPath);
                var pkgName = Path.GetFileName(pkgDir);
                ShipModCatalog.RejectIfReparsePoint(pkgDir, pkgName, "package directory");
                ShipModCatalog.RejectIfReparsePoint(fullPath, pkgName, "package file");
                var (hull, ship, products) = ShipAuthoringStore.Load(args[1]);
                var judged = Judge(args[1], hull, ship, products);
                var partCount = hull.Parts?.Count ?? 0;
                var jointCount = ship.Joints?.Count ?? 0;
                var boxCount = ship.Anchors?.Count(a => a.Role == "schematic-box") ?? 0;
                Console.WriteLine($"{ship.Id}: {hull.Name}, {hull.Hardpoints?.Count ?? 0} hardpoints, {ship.Anchors?.Count ?? 0} anchors, {partCount} parts, {jointCount} joints, {boxCount} schematic-boxes, {ship.SchematicLines?.Count ?? 0} lines ({judged})");
                return 0;
            }
            if (args[0] == "create" && (args.Length == 4 || args.Length == 6 && args[4] == "--like"))
            {
                ShipAuthoringStore.RequireShipId(args[2]);
                var path = Path.GetFullPath(args[1]);
                if (File.Exists(path)) throw new InvalidOperationException($"Refusing to replace {path}");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var ship = new ShipAuthoring { Id = args[2], ModelAsset = "ship.glb", Anchors = new List<ShipAnchor>() };
                var hull = args.Length == 6
                    ? ShipAuthoringStore.HullLike(ShippedLikeHull(args[5]), args[3], ship.Id)
                    : new HullData
                    {
                        Name = args[3],
                        Shape = new Shape(),
                        Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(ship.Id))
                    };
                using (var cache = ShipAuthoringStore.Open(path, writable: true))
                {
                    ShipAuthoringStore.Write(cache, hull, ship);
                    cache.FlushAsync().Wait();
                }
                Console.WriteLine($"Created draft {path}; fill its model bindings and schematic in Blender.");
                return 0;
            }
            if (args[0] == "starter" && args.Length >= 6 && args[4] == "--like" &&
                (args.Length == 6 || (args.Length == 7 && args[6] == "--articulated")))
            {
                var articulated = args.Length == 7;
                var path = ShipStarterCommand.Write(args[1], args[2], args[3], ShippedShipHull(args[5]), articulated);
                Console.WriteLine($"Wrote a flyable starter package {path}; replace its stand-in model through Blender and Package, then set price and product.");
                return 0;
            }
            if (args[0] == "regenerate" && (args.Length == 2 || args.Length == 3 && args[2] == "apply"))
            {
                // A package written before a record dropped a persisted slot cannot be written over (CultSchemaConflictException,
                // retired slots stay read-only). Its decoded records go into a fresh file under today's schema, which must read
                // back identical, and the fresh file replaces the old only with `apply`. Retired slots are the only content lost.
                var (hull, ship, products) = ShipAuthoringStore.Load(args[1]);
                var fresh = Path.GetFullPath(args[1]) + ".regenerating";
                File.Delete(fresh);
                try
                {
                    using (var cache = ShipAuthoringStore.Open(fresh, writable: true))
                    {
                        ShipAuthoringStore.Write(cache, hull, ship);
                        foreach (var product in products) ShipAuthoringStore.WriteProduct(cache, ship.Id, product);
                        cache.FlushAsync().Wait();
                    }
                    var (hull2, ship2, products2) = ShipAuthoringStore.Load(fresh);
                    ShipAuthoringStore.ValidateLoaded(hull2, ship2, products2);
                    var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
                    byte[] Pack<T>(T value) => MessagePack.MessagePackSerializer.Serialize(value, options);
                    var same = Pack(hull).AsSpan().SequenceEqual(Pack(hull2)) && Pack(ship).AsSpan().SequenceEqual(Pack(ship2)) &&
                               products.Length == products2.Length &&
                               products.OrderBy(p => p.Manufacturer.Key.Value, StringComparer.Ordinal).Zip(
                                   products2.OrderBy(p => p.Manufacturer.Key.Value, StringComparer.Ordinal),
                                   (a, b) => Pack(a).AsSpan().SequenceEqual(Pack(b))).All(equal => equal);
                    if (!same) throw new InvalidOperationException($"{ship.Id}: the regenerated file does not read back as the records that went in; {args[1]} is untouched.");
                    Console.WriteLine($"{ship.Id}: {new FileInfo(args[1]).Length} bytes -> {new FileInfo(fresh).Length} bytes, {hull.Hardpoints?.Count ?? 0} hardpoints, {ship.Anchors?.Count ?? 0} anchors, {products.Length} products read back identical.");
                    if (args.Length == 3) File.Move(fresh, args[1], overwrite: true);
                    else Console.WriteLine("Dry run; add apply to replace the file.");
                }
                finally { File.Delete(fresh); File.Delete(fresh + ".lock"); }
                return 0;
            }
            if (args[0] == "price" && args.Length == 3)
            {
                // Judged before the file is touched: a refusal leaves it byte-identical.
                if (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var price))
                    throw new InvalidOperationException("price must be a non-negative whole number.");
                return Build(args[1], request => request.Hull.Price = price, ship => $"{ship}: price {price}.");
            }
            if (args[0] == "stats" && args.Length >= 2)
            {
                // Every flag is judged before the file is touched: a refusal leaves it byte-identical.
                var stats = new Dictionary<string, float>(StringComparer.Ordinal);
                for (var i = 2; i < args.Length; i += 2)
                {
                    if (Array.IndexOf(StatFlags, args[i]) < 0) throw new InvalidOperationException($"stats: unknown flag {args[i]}.");
                    if (stats.ContainsKey(args[i])) throw new InvalidOperationException($"stats: {args[i]} is given twice.");
                    if (i + 1 == args.Length) throw new InvalidOperationException($"stats: {args[i]} needs a value.");
                    if (!float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !float.IsFinite(value) || value < 0)
                        throw new InvalidOperationException($"stats: {args[i]} must be a finite, non-negative number.");
                    stats[args[i]] = value;
                }
                if (stats.Count == 0) throw new InvalidOperationException("stats: name at least one stat.");
                // The push core owns the VelocityLimit rules: the one top speed, the add on a hull with none, the refusal of twins.
                return Build(args[1], request =>
                {
                    if (stats.TryGetValue("--top-speed", out var topSpeed)) request.Hull.TopSpeed = topSpeed;
                    if (stats.TryGetValue("--mass", out var mass)) request.Hull.Mass = mass;
                    if (stats.TryGetValue("--durability", out var durability)) request.Hull.Durability = durability;
                    if (stats.TryGetValue("--armor", out var armor)) request.Hull.Armor = armor;
                    if (stats.TryGetValue("--drag", out var drag)) request.Hull.Drag = drag;
                }, ship => $"{ship}: " + string.Join(", ", stats.Select(stat => string.Create(CultureInfo.InvariantCulture, $"{stat.Key.Substring(2)} {stat.Value:R}"))) + ".");
            }
            if (args[0] == "product" && args.Length >= 4)
            {
                // A trailing --not-offered takes the product off the market (ruling off-market-is-unoffered-product); --remove takes none.
                var notOffered = args[args.Length - 1] == "--not-offered";
                var count = notOffered ? args.Length - 1 : args.Length;
                var remove = !notOffered && count == 4 && args[3] == "--remove";
                var named = count >= 5 && args[3] == "--name" && (count == 5 || count == 7 && args[5] == "--description");
                if (!remove && !named) { Console.Error.WriteLine(Usage); return 1; }
                var makerName = "";
                return Build(args[1], request =>
                {
                    var (makerKey, name) = ShippedFaction(args[2]);
                    makerName = name;
                    if (remove)
                    {
                        if (!request.Products.Any(product => product.Maker == makerKey.Value))
                            throw new InvalidOperationException($"{request.Ship}: the package holds no product by that maker.");
                    }
                    else if (string.IsNullOrWhiteSpace(args[4]))
                        throw new InvalidOperationException("--name: a product needs a name.");
                    request.Products.RemoveAll(product => product.Maker == makerKey.Value);
                    if (!remove)
                        request.Products.Add(new ShipAuthoringPush.ProductRow
                        {
                            Maker = makerKey.Value, Name = args[4], Description = count == 7 ? args[6] : null, Offered = !notOffered
                        });
                }, ship => $"{ship}: {(remove ? "removed" : "wrote")} the product by {makerName}{(notOffered ? ", not offered" : "")}.");
            }
            if (args[0] == "kind" && args.Length == 3)
            {
                // A builder over the push core: the core judges a changed kind by the one kind rule against the shipped catalog
                // and refuses it as '<id>: <fault>', and a hull written since the load is stale and left as it was.
                var kind = StationKindData.KeyOf(args[2]).Value;
                return Build(args[1], request => request.Hull.Kind = kind, ship => $"{ship}: kind {kind}.");
            }
            Console.Error.WriteLine(Usage);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    // price, stats, product and kind are request builders over the push core: each opens the package's request, sets the one
    // section it owns, and applies it. A refusal throws (stderr, exit 1, the file untouched); a record written since the open
    // is stale (exit 2); success prints the builder's own line.
    private static int Build(string path, Action<ShipAuthoringPush.Request> edit, Func<string, string> success)
    {
        ShipAuthoringPush.Request request;
        using (var cache = ShipAuthoringStore.Open(path)) request = ShipAuthoringPush.Opened(cache, path);
        edit(request);
        var result = ShipAuthoringPush.Run(path, request, apply: true, judge: false);
        if (result.Outcome == "refused") throw new InvalidOperationException(result.Message);
        if (result.Outcome == "stale")
        {
            Console.Error.WriteLine($"{request.Ship}: the package was written while this ran; run it again.");
            return 2;
        }
        Console.WriteLine(success(request.Ship));
        return 0;
    }

    // The judgment validate reports and push reports on its derived records: the package's records, its GLB once it
    // exists (node ids, mesh roles), and when a game root with GameData/Aetheria.cc is available (or required by products
    // or a station hull), Compose's shipped-catalog and sibling-mod collision checks plus MarketFault and HullKindFault.
    // Throws the refusal.
    internal static string Judge(string path, HullData hull, ShipAuthoring ship, FactionProductData[] products)
    {
        var full = Path.GetFullPath(path);
        var pkgDir = Path.GetDirectoryName(full);
        var pkgName = Path.GetFileName(pkgDir);
        ShipModCatalog.RejectIfReparsePoint(pkgDir, pkgName, "package directory");
        ShipModCatalog.RejectIfReparsePoint(full, pkgName, "package file");
        ShipAuthoringStore.ValidateLoaded(hull, ship, products);
        if (hull.HullType != HullType.Station && ShipModCatalog.HullKindFault(null, hull) is { } nonStationFault)
            throw new InvalidOperationException($"{ship.Id}: {nonStationFault}");
        var model = string.IsNullOrWhiteSpace(ship.ModelAsset)
            ? null
            : ShipModCatalog.ResolvePackageRelativePath(pkgDir, ship.Id, ship.ModelAsset);
        var judged = model != null && File.Exists(model) ? "records and model" : "records only, no model yet";
        if (judged == "records and model") ShipModCatalog.Bind(hull, ship, products, pkgDir, full);

        var needsCatalog = products.Length > 0 || hull.HullType == HullType.Station;
        var hasRoot = AetherDb.TryFindRoot(out var root, pkgDir) || AetherDb.TryFindRoot(out root);
        if (needsCatalog && !hasRoot)
            root = AetherDb.FindRoot(); // throws the standard DirectoryNotFoundException

        if (hasRoot || needsCatalog)
        {
            // Shipped file alone, on purpose: a package is judged against the shipped catalog it will be composed over, never against itself.
            using var db = AetherDb.OpenShipped(root: root);
            var catalog = db.Cache;
            var collisions = ShipModCatalog.CatalogCollisionFaults(catalog, hull, ship, products);
            collisions.AddRange(ShipModCatalog.SiblingCollisionFaults(Path.Combine(root, "GameData", "Mods"), pkgDir, hull, ship, products));
            if (collisions.Count > 0)
                throw new InvalidOperationException($"{ship.Id}: {string.Join("; ", collisions)}");
            // Compose's verdict on a package's bins and its offered hull's schematic; the author sees it here, before compose.
            if (ShipModCatalog.MarketFault(catalog, ship, products) is { } fault) throw new InvalidOperationException(fault);
            // Every hull type faces the exact same kind and Facility rules Compose applies, so validate and Package never accept
            // a Ship carrying a Kind or a Facility hardpoint that Compose would silently exclude.
            if (ShipModCatalog.HullKindFault(catalog, hull) is { } kindFault)
                throw new InvalidOperationException($"{ship.Id}: {kindFault}");
        }
        return judged;
    }

    // A shipped faction by record key, name or short name, from GameData/Aetheria.cc opened read-only: exactly one, or refused.
    internal static (CultRecordKey Key, string Name) ShippedFaction(string text)
    {
        // Shipped file alone, on purpose: this resolves a shipped faction, the one a package names by key.
        using var db = AetherDb.OpenShipped();
        var catalog = db.Cache;
        var matches = catalog.GetAll<Faction>()
            .Where(faction => string.Equals(faction.Name, text, StringComparison.Ordinal) ||
                              string.Equals(faction.ShortName, text, StringComparison.Ordinal) ||
                              string.Equals(catalog.TryGetHandle(faction).Value.Key.Value, text, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"<maker>: the shipped catalog has {matches.Length} factions with that name or short name; exactly one is required.");
        return (catalog.TryGetHandle(matches[0]).Value.Key, matches[0].Name);
    }

    // A shipped hull by name, from GameData/Aetheria.cc opened read-only, of one of the types allowed.
    private static HullData ShippedHull(string name, params HullType[] allowed)
    {
        // Shipped file alone, on purpose: --like copies a shipped hull, not a package's.
        using var db = AetherDb.OpenShipped();
        var catalog = db.Cache;
        var hull = catalog.GetAll<HullData>().FirstOrDefault(candidate => candidate.Name == name) ??
            throw new InvalidOperationException($"--like: the shipped catalog has no hull named '{name}'.");
        if (!allowed.Contains(hull.HullType))
            throw new InvalidOperationException($"--like: '{name}' is a {hull.HullType} hull, not a {string.Join(" or ", allowed)}.");
        return hull;
    }

    // starter writes a flyable package, so its like hull is a ship; create --like also takes a station (never a turret).
    private static HullData ShippedShipHull(string name) => ShippedHull(name, HullType.Ship);

    private static HullData ShippedLikeHull(string name) => ShippedHull(name, HullType.Ship, HullType.Station);
}
