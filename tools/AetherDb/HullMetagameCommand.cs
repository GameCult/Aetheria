/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CultMath;
using GameCult.Caching;

// hull-metagame [apply] [--replace] (campaign aetheria-arena, cut hull-metagame-expansion;
// rulings hull-variety-over-art-polish, package-carries-product, thrusters-radiators-are-meshes):
// Authors 8 first-party playable ship packages under GameData/Mods/aetheria.<slug>/{ship.cc,ship.glb}
// with distinct Brokkr-style procedural silhouettes, single-sided directional thruster emitter meshes,
// radiator meshes, closed 3D SchematicLines, plating ProductRole spreads, and 8 validated default Loadouts
// committed into GameData/Aetheria.cc via Loadouts.Commit.
public static class HullMetagameCommand
{
    private const string Usage = "usage: hull-metagame [apply] [--replace]";

    private sealed record HardpointSpec(
        string Id,
        HardpointType Type,
        int X,
        int Y,
        int W,
        int H,
        ItemRotation Rotation,
        float3? Position = null,
        float3? Half = null,
        float3? MuzzleOffset = null);

    private sealed record LoadoutSlotSpec(
        int X,
        int Y,
        ItemRotation Rotation,
        string Design,
        string Product = null);

    private sealed record HullSpec(
        string Id,
        string Name,
        string Maker,
        string HullDescription,
        string ProductDescription,
        string LoadoutName,
        int Width,
        int Height,
        float Mass,
        float Durability,
        float Armor,
        float Drag,
        float TopSpeed,
        float CrossSectionMin,
        float CrossSectionMax,
        int PlatingCount,
        int Price,
        float3 ShieldScale,
        float3 TractorPos,
        float2[] SilhouettePoly,
        float HalfZ,
        HardpointSpec[] Hardpoints,
        LoadoutSlotSpec[] LoadoutSlots,
        int[][] WeaponGroups);

    // Distinct 2D silhouettes in Blender XY metres (nose -Y, stern +Y, port +X, starboard -X),
    // extruded into clean Brokkr placeholder prisms + matching closed 3D SchematicLines.
    private static readonly HullSpec[] Specs = BuildSpecs();

    public static IReadOnlyList<string> ShipIds => Specs.Select(s => s.Id).ToArray();
    public static IReadOnlyList<string> HullNames => Specs.Select(s => s.Name).ToArray();
    public static IReadOnlyList<string> LoadoutNames => Specs.Select(s => s.LoadoutName).ToArray();

    public static int Run(string[] args, string root = null, TextWriter output = null)
    {
        output ??= Console.Out;
        bool apply = false;
        bool replace = false;
        foreach (var arg in args)
        {
            if (arg == "apply") apply = true;
            else if (arg == "--replace") replace = true;
            else
            {
                output.WriteLine(Usage);
                return 1;
            }
        }

        root ??= AetherDb.FindRoot();
        var catalogPath = Path.Combine(root, "GameData", "Aetheria.cc");
        var modsRoot = Path.Combine(root, "GameData", "Mods");
        if (!File.Exists(catalogPath))
            throw new FileNotFoundException($"Missing shipped catalog at {catalogPath}.", catalogPath);

        // Stage all 8 packages into a temp mods directory first, compose with existing mods,
        // validate every package (ValidateLoaded + ReadPackage + MarketFault + Compose) and
        // validate every Loadout via Loadouts.Materialize before touching GameData/Mods or Aetheria.cc.
        var scratch = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aetherdb-hull-metagame-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var stagedMods = Path.Combine(scratch, "Mods");
            Directory.CreateDirectory(stagedMods);

            // Copy existing non-target mod packages so Compose tests full collision & market checks.
            var targetIds = new HashSet<string>(Specs.Select(s => s.Id), StringComparer.Ordinal);
            if (Directory.Exists(modsRoot))
            {
                foreach (var dir in Directory.GetDirectories(modsRoot))
                {
                    var name = Path.GetFileName(dir);
                    if (targetIds.Contains(name)) continue;
                    CopyDirectory(dir, Path.Combine(stagedMods, name));
                }
            }

            HullData referenceHull;
            Dictionary<string, Faction> factionsByShort;
            using (var shipped = AetheriaStores.Open(catalogPath))
            {
                referenceHull = shipped.GetAll<HullData>().FirstOrDefault(h => h.Name == "Longinus")
                    ?? throw new InvalidOperationException("Shipped catalog holds no Longinus reference hull.");
                factionsByShort = shipped.GetAll<Faction>()
                    .Where(f => !string.IsNullOrWhiteSpace(f.ShortName))
                    .ToDictionary(f => f.ShortName, StringComparer.Ordinal);

                foreach (var spec in Specs)
                {
                    if (!factionsByShort.TryGetValue(spec.Maker, out var maker))
                        throw new InvalidOperationException($"Missing faction '{spec.Maker}' for {spec.Id}.");
                    var makerRef = shipped.RefOf(maker);
                    WriteStagedPackage(stagedMods, spec, referenceHull, makerRef);
                    var pkg = ShipModCatalog.ReadPackage(Path.Combine(stagedMods, spec.Id, "ship.cc"));
                    var fault = ShipModCatalog.MarketFault(shipped, pkg.Visual, pkg.Products);
                    if (fault != null)
                        throw new InvalidOperationException($"{spec.Id}: MarketFault: {fault}");
                }
            }

            // Compose shipped catalog + all staged mods and verify zero exclusions.
            var composedPath = Path.Combine(scratch, "Aetheria.composed.cc");
            var composition = ShipModCatalog.Compose(catalogPath, composedPath, stagedMods);
            if (composition.Excluded.Length > 0)
                throw new InvalidOperationException("Compose excluded packages: " + string.Join("; ", composition.Excluded));

            var loadouts = new List<Loadout>(Specs.Length);
            using (var composed = AetheriaStores.Open(composedPath))
            {
                var settings = AuthoredSettings.Load(root).Read<GameplaySettings>("GameplaySettings");

                foreach (var spec in Specs)
                {
                    var loadout = BuildLoadout(composed, spec);
                    var failures = new List<string>();
                    var itemManager = new ItemManager(1u, composed, new ProvenanceLedger(), settings, _ => { });
                    var entity = Loadouts.Materialize(
                        itemManager,
                        null,
                        loadout,
                        design => ProductsOf(composed, design).FirstOrDefault(),
                        failures,
                        quality: DemoTerminus.StarterQuality,
                        stockAmmunition: true);
                    if (entity == null || failures.Count > 0)
                        throw new InvalidOperationException($"Loadout '{spec.LoadoutName}' failed to materialize: {string.Join("; ", failures)}");
                    loadouts.Add(loadout);
                }
            }

            output.WriteLine($"Validated {Specs.Length} hull packages and {loadouts.Count} default loadouts:");
            foreach (var spec in Specs)
            {
                var dir = Path.Combine(modsRoot, spec.Id);
                var status = Directory.Exists(dir) ? (replace ? "replace" : "exists ") : "new    ";
                output.WriteLine($"  {status} {spec.Id,-26} {spec.Name,-25} maker={spec.Maker,-10} grid={spec.Width}x{spec.Height} mass={spec.Mass,5:0} hp={spec.Durability,3:0} armor={spec.Armor,2:0} spd={spec.TopSpeed,3:0} loadout=\"{spec.LoadoutName}\" ({spec.LoadoutSlots.Length} slots)");
            }

            if (!apply)
            {
                output.WriteLine($"\nDry run. Pass \"apply\" to write {Specs.Length} packages to GameData/Mods and commit {loadouts.Count} loadouts to GameData/Aetheria.cc.");
                return 0;
            }

            // Refuse to overwrite existing packages unless --replace is given.
            foreach (var spec in Specs)
            {
                var dest = Path.Combine(modsRoot, spec.Id);
                if (!replace && (File.Exists(Path.Combine(dest, "ship.cc")) || File.Exists(Path.Combine(dest, "ship.glb"))))
                    throw new InvalidOperationException($"Refusing to overwrite existing package {dest}; pass --replace to overwrite.");
            }

            // Copy validated packages into GameData/Mods.
            Directory.CreateDirectory(modsRoot);
            foreach (var spec in Specs)
            {
                var src = Path.Combine(stagedMods, spec.Id);
                var dest = Path.Combine(modsRoot, spec.Id);
                Directory.CreateDirectory(dest);
                File.Copy(Path.Combine(src, "ship.glb"), Path.Combine(dest, "ship.glb"), overwrite: true);
                File.Copy(Path.Combine(src, "ship.cc"), Path.Combine(dest, "ship.cc"), overwrite: true);
            }

            // Commit each validated Loadout through Loadouts.Commit (the single canonical writer).
            foreach (var loadout in loadouts)
            {
                if (!Loadouts.Commit(catalogPath, loadout, replace: replace))
                    throw new InvalidOperationException($"Catalog changed while committing loadout '{loadout.Name}'.");
            }

            output.WriteLine($"\nWrote {Specs.Length} packages to GameData/Mods and committed {loadouts.Count} loadouts to GameData/Aetheria.cc.");
            return 0;
        }
        finally
        {
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }

    private static void WriteStagedPackage(string modsRoot, HullSpec spec, HullData reference, CultRecordRef<Faction> makerRef)
    {
        ShipAuthoringStore.RequireShipId(spec.Id);
        var dir = Path.Combine(modsRoot, spec.Id);
        Directory.CreateDirectory(dir);

        var hull = ShipAuthoringStore.HullLike(reference, spec.Name, spec.Id);
        hull.Description = spec.HullDescription;
        hull.HullType = HullType.Ship;
        hull.Mass = spec.Mass;
        hull.Durability = spec.Durability;
        hull.Armor = spec.Armor;
        hull.Drag = spec.Drag;
        hull.Price = spec.Price;
        hull.CanTow = spec.Id is "aetheria.nautilus-dredger" or "aetheria.conch-relay";
        hull.Shape = Block(spec.Width, spec.Height);
        hull.Roles = new List<ItemRole> { new ItemRole { Name = "plating", Count = spec.PlatingCount } };
        hull.Behaviors = new List<BehaviorData>
        {
            new VelocityLimitData
            {
                TopSpeed = new PerformanceStat
                {
                    Min = spec.TopSpeed,
                    Max = spec.TopSpeed,
                    Terms = new List<StatTerm>(),
                }
            },
            new ReflectorData
            {
                CrossSection = new PerformanceStat
                {
                    Min = spec.CrossSectionMax,
                    Max = spec.CrossSectionMin,
                    Terms = new List<StatTerm>
                    {
                        new StatTerm { Source = StatSource.Quality, Exponent = 1f, Role = "plating" }
                    },
                }
            }
        };

        hull.Hardpoints = spec.Hardpoints.Select(hp => new HardpointData
        {
            Type = hp.Type,
            Position = new int2(hp.X, hp.Y),
            Shape = Block(hp.W, hp.H),
            Transform = hp.Id,
            Rotation = hp.Rotation,
        }).ToList();

        var glbParts = new List<GlbPart>
        {
            new GlbPart { Id = "map", Role = "map-icon", Polygon = spec.SilhouettePoly, PolyHalfZ = 0.06f },
            new GlbPart { Id = "collider", Role = "hull-collider", Polygon = spec.SilhouettePoly, PolyHalfZ = spec.HalfZ },
            new GlbPart { Id = "shield", Role = "shield", Scale = spec.ShieldScale },
            new GlbPart { Id = "tractor", Role = "tractor", Position = spec.TractorPos },
        };

        foreach (var hp in spec.Hardpoints)
        {
            if (hp.Type == HardpointType.Thruster)
            {
                glbParts.Add(new GlbPart
                {
                    Id = hp.Id,
                    Role = "thruster-emitter",
                    Position = hp.Position ?? GridToBlender(spec, hp.X, hp.Y, hp.W, hp.H, 0f),
                    Half = hp.Half ?? new float3(0.35f, 0.35f, 0.35f),
                    Face = ExhaustFaceFor(hp.Rotation),
                });
            }
            else if (hp.Type == HardpointType.Radiator)
            {
                glbParts.Add(new GlbPart
                {
                    Id = hp.Id,
                    Role = "radiator-mesh",
                    Position = hp.Position ?? GridToBlender(spec, hp.X, hp.Y, hp.W, hp.H, spec.HalfZ + 0.12f),
                    Half = hp.Half ?? new float3(0.9f, 0.5f, 0.08f),
                });
            }
            else if (ShipAuthoringStore.IsWeapon(hp.Type))
            {
                var mountPos = hp.Position ?? GridToBlender(spec, hp.X, hp.Y, hp.W, hp.H, spec.HalfZ + 0.15f);
                var muzzleOff = hp.MuzzleOffset ?? new float3(0f, -1.0f, 0f);
                glbParts.Add(new GlbPart
                {
                    Id = hp.Id,
                    Role = "weapon-mount",
                    Position = mountPos,
                });
                glbParts.Add(new GlbPart
                {
                    Id = hp.Id + ".muzzle",
                    Role = "weapon-muzzle",
                    Parent = hp.Id,
                    AnchorParent = hp.Id,
                    Position = mountPos + muzzleOff,
                });
            }
        }

        var ship = new ShipAuthoring
        {
            Id = spec.Id,
            ModelAsset = "ship.glb",
            Anchors = glbParts.Select(p => new ShipAnchor
            {
                Id = p.Id,
                Role = p.Role,
                ModelNodeId = p.Id,
                ParentId = p.AnchorParent,
            }).ToList(),
            SchematicLines = BuildSchematicLines(spec.SilhouettePoly, spec.HalfZ),
        };

        var (mean, dev) = Program.MakerProfiles.TryGetValue(spec.Maker, out var profile)
            ? profile
            : (0.45f, 0.22f); // Pirates: middling and inconsistent per pirates-record.

        var product = new FactionProductData
        {
            Name = spec.Name,
            Description = spec.ProductDescription,
            Design = new CultRecordRef<CraftedItemData>(ShipModCatalog.HullKey(spec.Id)),
            Manufacturer = makerRef,
            NotOffered = false,
            Roles = new List<ProductRole>
            {
                new ProductRole { Role = "plating", Mean = mean, StandardDeviation = dev }
            },
        };

        ShipAuthoringStore.ValidateLoaded(hull, ship, new[] { product });

        File.WriteAllBytes(Path.Combine(dir, ship.ModelAsset), BuildGlb(glbParts));
        var ccPath = Path.Combine(dir, "ship.cc");
        using (var cache = ShipAuthoringStore.Open(ccPath, writable: true))
        {
            ShipAuthoringStore.Write(cache, hull, ship);
            ShipAuthoringStore.WriteProduct(cache, spec.Id, product);
            cache.FlushAsync().Wait();
        }
        ShipModCatalog.ReadPackage(ccPath);
    }

    private static Loadout BuildLoadout(CultCache cache, HullSpec spec)
    {
        var hullProduct = cache.GetAll<FactionProductData>()
            .Single(p => p.Name == spec.Name && p.Design.Key.Equals(ShipModCatalog.HullKey(spec.Id)));
        var hull = cache.Get<HullData>(ShipModCatalog.HullKey(spec.Id))
            ?? throw new InvalidOperationException($"Composed catalog missing hull {spec.Id}.");

        var slots = new List<LoadoutSlot>(spec.LoadoutSlots.Length);
        foreach (var s in spec.LoadoutSlots)
        {
            var design = cache.GetAll<EquippableItemData>().SingleOrDefault(d => d.Name == s.Design)
                ?? throw new InvalidOperationException($"{spec.LoadoutName}: unknown design '{s.Design}'.");
            var slot = new LoadoutSlot
            {
                Position = new int2(s.X, s.Y),
                Rotation = s.Rotation,
                Design = cache.RefOf(design),
            };
            if (!string.IsNullOrEmpty(s.Product))
            {
                var prod = cache.GetAll<FactionProductData>().SingleOrDefault(p => p.Name == s.Product)
                    ?? throw new InvalidOperationException($"{spec.LoadoutName}: unknown product '{s.Product}'.");
                slot.Product = cache.RefOf(prod);
            }
            slots.Add(slot);
        }

        return new Loadout
        {
            Name = spec.LoadoutName,
            Hull = cache.RefOf(hull),
            HullProduct = cache.RefOf(hullProduct),
            Slots = slots,
            WeaponGroups = spec.WeaponGroups,
        };
    }

    private static IEnumerable<FactionProductData> ProductsOf(CultCache cache, CraftedItemData design)
    {
        var key = cache.RefOf(design).Key;
        return cache.GetAll<FactionProductData>()
            .Where(product => product.Design.Key.Equals(key))
            .OrderBy(product => product.Name, StringComparer.Ordinal);
    }

    // Matches ShipModCatalog.BindExhaust:
    // ItemRotation.Reversed -> exhaust aft (+Y in Blender -> -Z in glTF)
    // ItemRotation.None -> exhaust bow (-Y in Blender -> +Z in glTF)
    // ItemRotation.Clockwise -> exhaust starboard (-X in Blender -> -X in glTF)
    // ItemRotation.CounterClockwise -> exhaust port (+X in Blender -> +X in glTF)
    private static (int Axis, int Sign) ExhaustFaceFor(ItemRotation rotation) => rotation switch
    {
        ItemRotation.Reversed => (1, 1),
        ItemRotation.None => (1, -1),
        ItemRotation.Clockwise => (0, -1),
        ItemRotation.CounterClockwise => (0, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(rotation)),
    };

    private static float3 GridToBlender(HullSpec spec, int x, int y, int w, int h, float z)
    {
        float cx = x + w * 0.5f - spec.Width * 0.5f;
        float cy = y + h * 0.5f - spec.Height * 0.5f;
        // Grid +x is starboard (-X in Blender); grid +y is bow (-Y in Blender).
        return new float3(-cx * 0.9f, -cy * 0.9f, z);
    }

    private static List<ShipPolyline> BuildSchematicLines(float2[] poly, float halfZ)
    {
        float[] Flatten(float scale, float z)
        {
            var pts = new float[poly.Length * 3];
            for (int i = 0; i < poly.Length; i++)
            {
                pts[i * 3 + 0] = poly[i].x * scale;
                pts[i * 3 + 1] = poly[i].y * scale;
                pts[i * 3 + 2] = z;
            }
            return pts;
        }

        return new List<ShipPolyline>
        {
            new ShipPolyline
            {
                Layer = "Schematic",
                Material = "Outline",
                Points = Flatten(1.0f, halfZ * 0.25f),
                Cyclic = true,
                Color = new[] { 0.85f, 0.92f, 1.0f, 1.0f },
            },
            new ShipPolyline
            {
                Layer = "Schematic",
                Material = "InnerFrame",
                Points = Flatten(0.62f, halfZ * 0.45f),
                Cyclic = true,
                Color = new[] { 0.55f, 0.72f, 0.90f, 0.85f },
            },
        };
    }

    private static Shape Block(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private sealed class GlbPart
    {
        public string Id, Role, Parent, AnchorParent;
        public float3 Position;
        public float3? Half;
        public (int Axis, int Sign)? Face;
        public float3? Scale;
        public float2[] Polygon;
        public float PolyHalfZ;
    }

    // Minimal glTF 2.0 binary writer (same Blender-to-glTF +Y-up convention and extras.aetheria.id
    // as ShipStarterCommand), extended to extrude arbitrary 2D CCW hull silhouettes into 3D prisms.
    private static byte[] BuildGlb(List<GlbPart> parts)
    {
        var bin = new List<byte>();
        var views = new List<string>();
        var accessors = new List<string>();
        var meshes = new List<string>();
        var meshOf = new Dictionary<GlbPart, int>();

        int View(byte[] bytes, int target)
        {
            while (bin.Count % 4 != 0) bin.Add(0);
            views.Add($@"{{""buffer"":0,""byteOffset"":{bin.Count},""byteLength"":{bytes.Length},""target"":{target}}}");
            bin.AddRange(bytes);
            return views.Count - 1;
        }
        static string F(float value) => value.ToString("R", CultureInfo.InvariantCulture);

        void EmitMesh(GlbPart part, List<float> positions, List<float> normals, List<ushort> indices)
        {
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
            for (int i = 0; i < positions.Count; i += 3)
            {
                float x = positions[i], y = positions[i + 1], z = positions[i + 2];
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
                if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
            }
            var posView = View(positions.SelectMany(BitConverter.GetBytes).ToArray(), 34962);
            var nrmView = View(normals.SelectMany(BitConverter.GetBytes).ToArray(), 34962);
            var idxView = View(indices.SelectMany(BitConverter.GetBytes).ToArray(), 34963);
            accessors.Add($@"{{""bufferView"":{posView},""componentType"":5126,""count"":{positions.Count / 3},""type"":""VEC3"",""min"":[{F(minX)},{F(minY)},{F(minZ)}],""max"":[{F(maxX)},{F(maxY)},{F(maxZ)}]}}");
            accessors.Add($@"{{""bufferView"":{nrmView},""componentType"":5126,""count"":{normals.Count / 3},""type"":""VEC3""}}");
            accessors.Add($@"{{""bufferView"":{idxView},""componentType"":5123,""count"":{indices.Count},""type"":""SCALAR""}}");
            meshOf[part] = meshes.Count;
            meshes.Add($@"{{""primitives"":[{{""attributes"":{{""POSITION"":{accessors.Count - 3},""NORMAL"":{accessors.Count - 2}}},""indices"":{accessors.Count - 1}}}]}}");
        }

        foreach (var part in parts)
        {
            if (part.Polygon != null && part.Polygon.Length >= 3)
            {
                var positions = new List<float>();
                var normals = new List<float>();
                var indices = new List<ushort>();
                var poly = part.Polygon;
                int n = poly.Length;
                float hz = part.PolyHalfZ;

                // Ensure CCW winding in Blender XY so outward normals point away from interior.
                float area2 = 0f;
                for (int i = 0; i < n; i++)
                {
                    var a = poly[i];
                    var b = poly[(i + 1) % n];
                    area2 += a.x * b.y - b.x * a.y;
                }
                if (area2 < 0f) poly = poly.Reverse().ToArray();

                // Triangulate the simple CCW polygon with 2D ear-clipping so non-star-shaped
                // silhouettes (e.g. Halcyon Cutwater's twin-pronged bow) produce zero inverted
                // or self-overlapping cap triangles.
                var capTris = TriangulateSimpleCcwPolygon(poly);

                // Top cap (+Z)
                ushort topStart = (ushort)(positions.Count / 3);
                for (int i = 0; i < n; i++)
                {
                    positions.AddRange(Gltf(poly[i].x, poly[i].y, hz));
                    normals.AddRange(Gltf(0f, 0f, 1f));
                }
                foreach (var (a, b, c) in capTris)
                {
                    indices.Add((ushort)(topStart + a));
                    indices.Add((ushort)(topStart + b));
                    indices.Add((ushort)(topStart + c));
                }

                // Bottom cap (-Z)
                ushort botStart = (ushort)(positions.Count / 3);
                for (int i = 0; i < n; i++)
                {
                    positions.AddRange(Gltf(poly[i].x, poly[i].y, -hz));
                    normals.AddRange(Gltf(0f, 0f, -1f));
                }
                foreach (var (a, b, c) in capTris)
                {
                    indices.Add((ushort)(botStart + a));
                    indices.Add((ushort)(botStart + c));
                    indices.Add((ushort)(botStart + b));
                }

                // Side quads
                for (int i = 0; i < n; i++)
                {
                    var a = poly[i];
                    var b = poly[(i + 1) % n];
                    float ex = b.x - a.x;
                    float ey = b.y - a.y;
                    float len = MathF.Sqrt(ex * ex + ey * ey);
                    if (len < 1e-5f) continue;
                    float nx = ey / len;
                    float ny = -ex / len;
                    ushort first = (ushort)(positions.Count / 3);
                    positions.AddRange(Gltf(a.x, a.y, -hz));
                    positions.AddRange(Gltf(b.x, b.y, -hz));
                    positions.AddRange(Gltf(b.x, b.y, hz));
                    positions.AddRange(Gltf(a.x, a.y, hz));
                    for (int k = 0; k < 4; k++) normals.AddRange(Gltf(nx, ny, 0f));
                    indices.AddRange(new ushort[] { first, (ushort)(first + 1), (ushort)(first + 2), first, (ushort)(first + 2), (ushort)(first + 3) });
                }

                EmitMesh(part, positions, normals, indices);
            }
            else if (part.Half != null)
            {
                var (hx, hy, hz) = (part.Half.Value.x, part.Half.Value.y, part.Half.Value.z);
                var positions = new List<float>();
                var normals = new List<float>();
                var indices = new List<ushort>();
                var faces = part.Face != null
                    ? new[] { part.Face.Value }
                    : new[] { (0, 1), (0, -1), (1, 1), (1, -1), (2, 1), (2, -1) };

                foreach (var (axis, sign) in faces)
                {
                    var u = (axis + 1) % 3;
                    var v = (axis + 2) % 3;
                    var half = new[] { hx, hy, hz };
                    var first = (ushort)(positions.Count / 3);
                    foreach (var (a, b) in new[] { (-1, -1), (1, -1), (1, 1), (-1, 1) })
                    {
                        var corner = new float[3];
                        corner[axis] = sign * half[axis];
                        corner[u] = a * half[u];
                        corner[v] = b * half[v];
                        positions.AddRange(Gltf(corner[0], corner[1], corner[2]));
                        var normal = new float[3];
                        normal[axis] = sign;
                        normals.AddRange(Gltf(normal[0], normal[1], normal[2]));
                    }
                    var order = sign > 0 ? new[] { 0, 1, 2, 0, 2, 3 } : new[] { 0, 2, 1, 0, 3, 2 };
                    indices.AddRange(order.Select(i => (ushort)(first + i)));
                }
                EmitMesh(part, positions, normals, indices);
            }
        }

        var byId = parts.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var nodeIndex = parts.Select((p, i) => (p.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        string Node(GlbPart part)
        {
            var translation = part.Parent == null ? part.Position : part.Position - byId[part.Parent].Position;
            var g = Gltf(translation.x, translation.y, translation.z);
            var json = new StringBuilder($@"{{""name"":""{part.Id}""");
            if (meshOf.TryGetValue(part, out var mesh)) json.Append($@",""mesh"":{mesh}");
            if (part.Scale != null)
            {
                var s = Gltf(part.Scale.Value.x, part.Scale.Value.y, part.Scale.Value.z);
                json.Append($@",""scale"":[{F(Math.Abs(s[0]))},{F(Math.Abs(s[1]))},{F(Math.Abs(s[2]))}]");
            }
            json.Append($@",""translation"":[{F(g[0])},{F(g[1])},{F(g[2])}]");
            var children = parts.Where(c => c.Parent == part.Id).Select(c => nodeIndex[c.Id]).ToArray();
            if (children.Length > 0) json.Append($@",""children"":[{string.Join(",", children)}]");
            json.Append($@",""extras"":{{""aetheria.id"":""{part.Id}""}}}}");
            return json.ToString();
        }

        var roots = parts.Where(p => p.Parent == null).Select(p => nodeIndex[p.Id]);
        var document = $@"{{""asset"":{{""version"":""2.0"",""generator"":""AetherDb hull-metagame""}},""scene"":0,""scenes"":[{{""nodes"":[{string.Join(",", roots)}]}}]," +
            $@"""nodes"":[{string.Join(",", parts.Select(Node))}],""meshes"":[{string.Join(",", meshes)}],""accessors"":[{string.Join(",", accessors)}]," +
            $@"""bufferViews"":[{string.Join(",", views)}],""buffers"":[{{""byteLength"":{bin.Count + (4 - bin.Count % 4) % 4}}}]}}";
        return GlbContainer(document, bin.ToArray());
    }

    private static float[] Gltf(float x, float y, float z) => new[] { x, z, -y };

    private static List<(int A, int B, int C)> TriangulateSimpleCcwPolygon(float2[] poly)
    {
        static float Cross2D(float2 u, float2 v) => u.x * v.y - u.y * v.x;

        static bool PointInOrOnTriangleCcw(float2 p, float2 a, float2 b, float2 c)
        {
            const float eps = -1e-6f;
            return Cross2D(b - a, p - a) >= eps
                && Cross2D(c - b, p - b) >= eps
                && Cross2D(a - c, p - c) >= eps;
        }

        int n = poly.Length;
        var remaining = new List<int>(n);
        for (int i = 0; i < n; i++) remaining.Add(i);

        var tris = new List<(int A, int B, int C)>(Math.Max(0, n - 2));
        while (remaining.Count > 3)
        {
            bool clipped = false;
            int m = remaining.Count;
            for (int i = 0; i < m; i++)
            {
                int prev = remaining[(i - 1 + m) % m];
                int curr = remaining[i];
                int next = remaining[(i + 1) % m];
                var a = poly[prev];
                var b = poly[curr];
                var c = poly[next];

                if (Cross2D(b - a, c - a) <= 1e-6f) continue;

                bool containsOther = false;
                for (int j = 0; j < m; j++)
                {
                    int idx = remaining[j];
                    if (idx == prev || idx == curr || idx == next) continue;
                    if (PointInOrOnTriangleCcw(poly[idx], a, b, c))
                    {
                        containsOther = true;
                        break;
                    }
                }
                if (containsOther) continue;

                tris.Add((prev, curr, next));
                remaining.RemoveAt(i);
                clipped = true;
                break;
            }

            if (!clipped)
                throw new InvalidOperationException("Polygon ear-clipping failed: silhouette is not a simple CCW polygon.");
        }

        if (remaining.Count == 3)
        {
            int a = remaining[0], b = remaining[1], c = remaining[2];
            if (Cross2D(poly[b] - poly[a], poly[c] - poly[a]) <= 1e-6f)
                throw new InvalidOperationException("Polygon ear-clipping ended with a degenerate or inverted final triangle.");
            tris.Add((a, b, c));
        }
        return tris;
    }

    private static byte[] GlbContainer(string json, byte[] bin)
    {
        static byte[] Pad(byte[] bytes, byte fill)
        {
            var padded = new byte[(bytes.Length + 3) / 4 * 4];
            Array.Fill(padded, fill);
            bytes.CopyTo(padded, 0);
            return padded;
        }
        var body = Pad(Encoding.UTF8.GetBytes(json), (byte)' ');
        var data = Pad(bin, 0);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0x46546C67u);
        writer.Write(2u);
        writer.Write((uint)(12 + 8 + body.Length + 8 + data.Length));
        writer.Write((uint)body.Length);
        writer.Write(0x4E4F534Au);
        writer.Write(body);
        writer.Write((uint)data.Length);
        writer.Write(0x004E4942u);
        writer.Write(data);
        return stream.ToArray();
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        foreach (var sub in Directory.GetDirectories(source))
            CopyDirectory(sub, Path.Combine(dest, Path.GetFileName(sub)));
    }

    private static HullSpec[] BuildSpecs() => new[]
    {
        // 1. Naga-Vayu (Alakrita interceptor) - narrow delta dart
        new HullSpec(
            Id: "aetheria.naga-vayu",
            Name: "Naga-Vayu",
            Maker: "Alakrita",
            HullDescription: "Needle-nosed Alakrita interceptor frame tuned for high top speed, low radar return and rapid skirmish passes.",
            ProductDescription: "Alakrita's knife-edge pursuit hull: fast enough to pick the range and thin enough to leave before the reply arrives.",
            LoadoutName: "Naga-Vayu Interceptor",
            Width: 6, Height: 9,
            Mass: 2200f, Durability: 140f, Armor: 14f, Drag: 0.08f, TopSpeed: 210f,
            CrossSectionMin: 130f, CrossSectionMax: 400f, PlatingCount: 120, Price: 32000,
            ShieldScale: new float3(3.6f, 5.2f, 2.0f),
            TractorPos: new float3(0f, -4.6f, 0f),
            SilhouettePoly: new[]
            {
                new float2(0f, -4.6f), new float2(1.0f, -1.6f), new float2(3.0f, 3.2f),
                new float2(2.2f, 4.4f), new float2(0.8f, 3.8f), new float2(-0.8f, 3.8f),
                new float2(-2.2f, 4.4f), new float2(-3.0f, 3.2f), new float2(-1.0f, -1.6f),
            },
            HalfZ: 0.75f,
            Hardpoints: new[]
            {
                new HardpointSpec("thruster.main.port", HardpointType.Thruster, 0, 0, 2, 1, ItemRotation.Reversed, new float3(1.6f, 4.3f, 0f)),
                new HardpointSpec("thruster.main.stbd", HardpointType.Thruster, 4, 0, 2, 1, ItemRotation.Reversed, new float3(-1.6f, 4.3f, 0f)),
                new HardpointSpec("thruster.rcs.aft.port", HardpointType.Thruster, 0, 1, 1, 1, ItemRotation.CounterClockwise, new float3(2.8f, 3.0f, 0f)),
                new HardpointSpec("thruster.rcs.aft.stbd", HardpointType.Thruster, 5, 1, 1, 1, ItemRotation.Clockwise, new float3(-2.8f, 3.0f, 0f)),
                new HardpointSpec("thruster.rcs.bow.port", HardpointType.Thruster, 0, 7, 1, 1, ItemRotation.CounterClockwise, new float3(1.1f, -2.0f, 0f)),
                new HardpointSpec("thruster.rcs.bow.stbd", HardpointType.Thruster, 5, 7, 1, 1, ItemRotation.Clockwise, new float3(-1.1f, -2.0f, 0f)),
                new HardpointSpec("thruster.retro.port", HardpointType.Thruster, 1, 8, 1, 1, ItemRotation.None, new float3(0.7f, -3.4f, 0f)),
                new HardpointSpec("thruster.retro.stbd", HardpointType.Thruster, 4, 8, 1, 1, ItemRotation.None, new float3(-0.7f, -3.4f, 0f)),
                new HardpointSpec("radiator.dorsal", HardpointType.Radiator, 2, 0, 2, 1, ItemRotation.None, new float3(0f, 2.6f, 0.85f), new float3(1.1f, 0.6f, 0.06f)),
                new HardpointSpec("weapon.port", HardpointType.Energy, 0, 4, 1, 2, ItemRotation.None, new float3(1.6f, -0.4f, 0.85f)),
                new HardpointSpec("weapon.stbd", HardpointType.Ballistic, 5, 4, 1, 2, ItemRotation.None, new float3(-1.6f, -0.4f, 0.85f)),
                new HardpointSpec("internal.reactor", HardpointType.Reactor, 2, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.control", HardpointType.ControlModule, 2, 7, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.shield", HardpointType.Shield, 1, 1, 1, 1, ItemRotation.None),
                new HardpointSpec("internal.sensors", HardpointType.Sensors, 4, 1, 1, 1, ItemRotation.None),
            },
            LoadoutSlots: new[]
            {
                new LoadoutSlotSpec(0, 0, ItemRotation.Reversed, "Medium Drive", "Stagecoach"),
                new LoadoutSlotSpec(4, 0, ItemRotation.Reversed, "Medium Drive", "Stagecoach"),
                new LoadoutSlotSpec(0, 1, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 1, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(0, 7, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 7, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(1, 8, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(4, 8, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 0, ItemRotation.None, "Adaptive Radiator", "Puffin"),
                new LoadoutSlotSpec(0, 4, ItemRotation.None, "Light Laser", "Sparrow"),
                new LoadoutSlotSpec(5, 4, ItemRotation.None, "Light Railgun", "Slipstream"),
                new LoadoutSlotSpec(2, 1, ItemRotation.None, "Compact Reactor", "Hestia"),
                new LoadoutSlotSpec(2, 7, ItemRotation.None, "Cockpit 2x2", "Wheelhouse"),
                new LoadoutSlotSpec(1, 1, ItemRotation.None, "Skirmish Shield Projector", "Flicker"),
                new LoadoutSlotSpec(4, 1, ItemRotation.None, "Precision Sensor Pod", "Windvane"),
                new LoadoutSlotSpec(2, 3, ItemRotation.None, "Cargo Bay", "Pithos"),
                new LoadoutSlotSpec(2, 5, ItemRotation.None, "Targeting Computer", "Cold Logic"),
            },
            WeaponGroups: new[] { new[] { 9, 10 } }
        ),

        // 2. Halcyon Cutwater (Alakrita stealth picket) - twin-pronged catamaran
        new HullSpec(
            Id: "aetheria.halcyon-cutwater",
            Name: "Halcyon Cutwater",
            Maker: "Alakrita",
            HullDescription: "Low-observable twin-bow picket hull faceted to minimize radar reflection while running cold ion drives.",
            ProductDescription: "Faceted outrigger scout built to listen from the dark side of a belt and slip away before a ping returns.",
            LoadoutName: "Halcyon Recon Picket",
            Width: 6, Height: 9,
            Mass: 2800f, Durability: 185f, Armor: 16f, Drag: 0.09f, TopSpeed: 185f,
            CrossSectionMin: 85f, CrossSectionMax: 260f, PlatingCount: 140, Price: 44000,
            ShieldScale: new float3(3.8f, 5.4f, 2.0f),
            TractorPos: new float3(0f, -4.5f, 0f),
            SilhouettePoly: new[]
            {
                new float2(1.4f, -4.6f), new float2(2.4f, -3.0f), new float2(2.6f, 3.8f),
                new float2(1.4f, 4.4f), new float2(0.8f, 2.8f), new float2(-0.8f, 2.8f),
                new float2(-1.4f, 4.4f), new float2(-2.6f, 3.8f), new float2(-2.4f, -3.0f),
                new float2(-1.4f, -4.6f), new float2(-0.7f, -2.0f), new float2(0.7f, -2.0f),
            },
            HalfZ: 0.70f,
            Hardpoints: new[]
            {
                new HardpointSpec("thruster.main.port", HardpointType.Thruster, 0, 0, 2, 1, ItemRotation.Reversed, new float3(1.8f, 4.3f, 0f)),
                new HardpointSpec("thruster.main.stbd", HardpointType.Thruster, 4, 0, 2, 1, ItemRotation.Reversed, new float3(-1.8f, 4.3f, 0f)),
                new HardpointSpec("thruster.rcs.aft.port", HardpointType.Thruster, 0, 1, 1, 1, ItemRotation.CounterClockwise, new float3(2.6f, 3.0f, 0f)),
                new HardpointSpec("thruster.rcs.aft.stbd", HardpointType.Thruster, 5, 1, 1, 1, ItemRotation.Clockwise, new float3(-2.6f, 3.0f, 0f)),
                new HardpointSpec("thruster.rcs.bow.port", HardpointType.Thruster, 0, 7, 1, 1, ItemRotation.CounterClockwise, new float3(2.3f, -2.8f, 0f)),
                new HardpointSpec("thruster.rcs.bow.stbd", HardpointType.Thruster, 5, 7, 1, 1, ItemRotation.Clockwise, new float3(-2.3f, -2.8f, 0f)),
                new HardpointSpec("thruster.retro.port", HardpointType.Thruster, 1, 8, 1, 1, ItemRotation.None, new float3(1.4f, -4.2f, 0f)),
                new HardpointSpec("thruster.retro.stbd", HardpointType.Thruster, 4, 8, 1, 1, ItemRotation.None, new float3(-1.4f, -4.2f, 0f)),
                new HardpointSpec("radiator.dorsal", HardpointType.Radiator, 2, 0, 2, 1, ItemRotation.None, new float3(0f, 1.8f, 0.80f), new float3(1.0f, 0.6f, 0.06f)),
                new HardpointSpec("weapon.port", HardpointType.Ballistic, 0, 4, 1, 2, ItemRotation.None, new float3(1.8f, -1.2f, 0.80f)),
                new HardpointSpec("weapon.stbd", HardpointType.Energy, 5, 4, 1, 2, ItemRotation.None, new float3(-1.8f, -1.2f, 0.80f)),
                new HardpointSpec("internal.reactor", HardpointType.Reactor, 2, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.control", HardpointType.ControlModule, 2, 7, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.shield", HardpointType.Shield, 1, 1, 1, 1, ItemRotation.None),
                new HardpointSpec("internal.sensors", HardpointType.Sensors, 4, 1, 1, 1, ItemRotation.None),
            },
            LoadoutSlots: new[]
            {
                new LoadoutSlotSpec(0, 0, ItemRotation.Reversed, "High-Bypass Ion Drive", "Courier Silk"),
                new LoadoutSlotSpec(4, 0, ItemRotation.Reversed, "High-Bypass Ion Drive", "Courier Silk"),
                new LoadoutSlotSpec(0, 1, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 1, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(0, 7, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 7, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(1, 8, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(4, 8, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 0, ItemRotation.None, "Adaptive Radiator", "Puffin"),
                new LoadoutSlotSpec(0, 4, ItemRotation.None, "Light Railgun", "Slipstream"),
                new LoadoutSlotSpec(5, 4, ItemRotation.None, "Light Laser", "Sparrow"),
                new LoadoutSlotSpec(2, 1, ItemRotation.None, "Compact Reactor", "Hestia"),
                new LoadoutSlotSpec(2, 7, ItemRotation.None, "Cockpit 2x2", "Wheelhouse"),
                new LoadoutSlotSpec(1, 1, ItemRotation.None, "Skirmish Shield Projector", "Flicker"),
                new LoadoutSlotSpec(4, 1, ItemRotation.None, "Silent Listening Sensor", "Gossamer Ear"),
                new LoadoutSlotSpec(2, 3, ItemRotation.None, "Cargo Bay", "Pithos"),
                new LoadoutSlotSpec(2, 5, ItemRotation.None, "Targeting Computer", "Cold Logic"),
            },
            WeaponGroups: new[] { new[] { 9, 10 } }
        ),

        // 3. Conch Relay (Lightsail fast courier) - streamlined teardrop with aft stabilizer fins
        new HullSpec(
            Id: "aetheria.conch-relay",
            Name: "Conch Relay",
            Maker: "Lightsail",
            HullDescription: "High-speed Lightsail courier hull pairing a clean hold with economical ion propulsion and light self-defense.",
            ProductDescription: "Built for priority packets and dispatches that cannot wait for a convoy: quick on the lane, roomy enough to pay its own fuel.",
            LoadoutName: "Conch Fast Courier",
            Width: 6, Height: 9,
            Mass: 3400f, Durability: 220f, Armor: 18f, Drag: 0.085f, TopSpeed: 195f,
            CrossSectionMin: 105f, CrossSectionMax: 310f, PlatingCount: 160, Price: 38000,
            ShieldScale: new float3(3.8f, 5.5f, 2.2f),
            TractorPos: new float3(0f, -4.5f, 0f),
            SilhouettePoly: new[]
            {
                new float2(0f, -4.6f), new float2(1.8f, -3.2f), new float2(2.4f, 0.5f),
                new float2(3.2f, 3.4f), new float2(2.0f, 4.5f), new float2(-2.0f, 4.5f),
                new float2(-3.2f, 3.4f), new float2(-2.4f, 0.5f), new float2(-1.8f, -3.2f),
            },
            HalfZ: 0.90f,
            Hardpoints: new[]
            {
                new HardpointSpec("thruster.main.port", HardpointType.Thruster, 0, 0, 2, 1, ItemRotation.Reversed, new float3(1.6f, 4.4f, 0f)),
                new HardpointSpec("thruster.main.stbd", HardpointType.Thruster, 4, 0, 2, 1, ItemRotation.Reversed, new float3(-1.6f, 4.4f, 0f)),
                new HardpointSpec("thruster.rcs.aft.port", HardpointType.Thruster, 0, 1, 1, 1, ItemRotation.CounterClockwise, new float3(3.0f, 3.2f, 0f)),
                new HardpointSpec("thruster.rcs.aft.stbd", HardpointType.Thruster, 5, 1, 1, 1, ItemRotation.Clockwise, new float3(-3.0f, 3.2f, 0f)),
                new HardpointSpec("thruster.rcs.bow.port", HardpointType.Thruster, 0, 7, 1, 1, ItemRotation.CounterClockwise, new float3(1.8f, -2.8f, 0f)),
                new HardpointSpec("thruster.rcs.bow.stbd", HardpointType.Thruster, 5, 7, 1, 1, ItemRotation.Clockwise, new float3(-1.8f, -2.8f, 0f)),
                new HardpointSpec("thruster.retro.port", HardpointType.Thruster, 1, 8, 1, 1, ItemRotation.None, new float3(1.0f, -3.8f, 0f)),
                new HardpointSpec("thruster.retro.stbd", HardpointType.Thruster, 4, 8, 1, 1, ItemRotation.None, new float3(-1.0f, -3.8f, 0f)),
                new HardpointSpec("radiator.dorsal", HardpointType.Radiator, 2, 0, 2, 1, ItemRotation.None, new float3(0f, 2.8f, 0.98f), new float3(1.2f, 0.6f, 0.06f)),
                new HardpointSpec("weapon.port", HardpointType.Energy, 0, 5, 1, 1, ItemRotation.None, new float3(2.0f, -1.0f, 0.98f)),
                new HardpointSpec("weapon.stbd", HardpointType.Energy, 5, 5, 1, 2, ItemRotation.None, new float3(-2.0f, -1.0f, 0.98f)),
                new HardpointSpec("internal.reactor", HardpointType.Reactor, 2, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.control", HardpointType.ControlModule, 2, 7, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.shield", HardpointType.Shield, 1, 1, 1, 1, ItemRotation.None),
                new HardpointSpec("internal.sensors", HardpointType.Sensors, 4, 1, 1, 1, ItemRotation.None),
            },
            LoadoutSlots: new[]
            {
                new LoadoutSlotSpec(0, 0, ItemRotation.Reversed, "High-Bypass Ion Drive", "Long Breath"),
                new LoadoutSlotSpec(4, 0, ItemRotation.Reversed, "High-Bypass Ion Drive", "Long Breath"),
                new LoadoutSlotSpec(0, 1, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 1, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(0, 7, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 7, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(1, 8, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(4, 8, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 0, ItemRotation.None, "Radiator", "Shade Sail"),
                new LoadoutSlotSpec(0, 5, ItemRotation.None, "Point Defense Laser", "Porch Light"),
                new LoadoutSlotSpec(5, 5, ItemRotation.None, "Light Laser", "Sparrow"),
                new LoadoutSlotSpec(2, 1, ItemRotation.None, "Compact Reactor", "Night Shift"),
                new LoadoutSlotSpec(2, 7, ItemRotation.None, "Cockpit 2x2", "Wheelhouse"),
                new LoadoutSlotSpec(1, 1, ItemRotation.None, "Skirmish Shield Projector", "Quickwall"),
                new LoadoutSlotSpec(4, 1, ItemRotation.None, "Precision Sensor Pod", "Windvane"),
                new LoadoutSlotSpec(2, 3, ItemRotation.None, "Cargo Bay", "Pithos"),
                new LoadoutSlotSpec(2, 5, ItemRotation.None, "Targeting Computer", "Panopticon"),
            },
            WeaponGroups: new[] { new[] { 9, 10 } }
        ),

        // 4. Barnacle Leech (Pirates ambush cutter) - asymmetric claw cutter
        new HullSpec(
            Id: "aetheria.barnacle-leech",
            Name: "Barnacle Leech",
            Maker: "Pirates",
            HullDescription: "Asymmetrical close-quarters ambush cutter welded from reinforced salvage plate for boarding-range brawls.",
            ProductDescription: "Crooked, ugly, and mean up close: hides behind rocks until the freighter is inside torch range.",
            LoadoutName: "Barnacle Ambush Cutter",
            Width: 7, Height: 9,
            Mass: 3800f, Durability: 260f, Armor: 24f, Drag: 0.11f, TopSpeed: 168f,
            CrossSectionMin: 145f, CrossSectionMax: 440f, PlatingCount: 175, Price: 41000,
            ShieldScale: new float3(4.2f, 5.4f, 2.3f),
            TractorPos: new float3(0.4f, -4.4f, 0f),
            SilhouettePoly: new[]
            {
                new float2(1.8f, -4.4f), new float2(3.2f, -1.8f), new float2(3.0f, 3.6f),
                new float2(1.8f, 4.4f), new float2(-2.2f, 4.2f), new float2(-3.4f, 2.4f),
                new float2(-3.0f, -2.6f), new float2(-1.4f, -4.0f), new float2(-0.2f, -2.4f),
            },
            HalfZ: 0.95f,
            Hardpoints: new[]
            {
                new HardpointSpec("thruster.main.port", HardpointType.Thruster, 0, 0, 2, 1, ItemRotation.Reversed, new float3(1.8f, 4.3f, 0f)),
                new HardpointSpec("thruster.main.stbd", HardpointType.Thruster, 5, 0, 2, 1, ItemRotation.Reversed, new float3(-1.8f, 4.3f, 0f)),
                new HardpointSpec("thruster.rcs.aft.port", HardpointType.Thruster, 0, 1, 1, 1, ItemRotation.CounterClockwise, new float3(3.0f, 3.0f, 0f)),
                new HardpointSpec("thruster.rcs.aft.stbd", HardpointType.Thruster, 6, 1, 1, 1, ItemRotation.Clockwise, new float3(-3.3f, 2.4f, 0f)),
                new HardpointSpec("thruster.rcs.bow.port", HardpointType.Thruster, 0, 7, 1, 1, ItemRotation.CounterClockwise, new float3(3.0f, -2.0f, 0f)),
                new HardpointSpec("thruster.rcs.bow.stbd", HardpointType.Thruster, 6, 7, 1, 1, ItemRotation.Clockwise, new float3(-2.9f, -2.4f, 0f)),
                new HardpointSpec("thruster.retro.port", HardpointType.Thruster, 1, 8, 1, 1, ItemRotation.None, new float3(1.4f, -3.8f, 0f)),
                new HardpointSpec("thruster.retro.stbd", HardpointType.Thruster, 5, 8, 1, 1, ItemRotation.None, new float3(-1.4f, -3.6f, 0f)),
                new HardpointSpec("radiator.dorsal", HardpointType.Radiator, 2, 0, 2, 1, ItemRotation.None, new float3(0f, 2.6f, 1.05f), new float3(1.2f, 0.7f, 0.08f)),
                new HardpointSpec("weapon.claw.port", HardpointType.Energy, 0, 4, 1, 2, ItemRotation.None, new float3(2.4f, -1.0f, 1.05f)),
                new HardpointSpec("weapon.claw.stbd", HardpointType.Ballistic, 5, 4, 2, 2, ItemRotation.None, new float3(-2.2f, -1.0f, 1.05f)),
                new HardpointSpec("weapon.pod.bow", HardpointType.Launcher, 1, 7, 1, 1, ItemRotation.None, new float3(1.4f, -2.8f, 1.05f)),
                new HardpointSpec("internal.reactor", HardpointType.Reactor, 2, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.control", HardpointType.ControlModule, 2, 7, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.shield", HardpointType.Shield, 1, 1, 1, 1, ItemRotation.None),
                new HardpointSpec("internal.sensors", HardpointType.Sensors, 4, 1, 1, 1, ItemRotation.None),
            },
            LoadoutSlots: new[]
            {
                new LoadoutSlotSpec(0, 0, ItemRotation.Reversed, "Medium Drive", "Stagecoach"),
                new LoadoutSlotSpec(5, 0, ItemRotation.Reversed, "Medium Drive", "Stagecoach"),
                new LoadoutSlotSpec(0, 1, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(6, 1, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(0, 7, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(6, 7, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(1, 8, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 8, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 0, ItemRotation.None, "Thermal Sink", "Bulkhead Sump"),
                new LoadoutSlotSpec(0, 4, ItemRotation.None, "Plasma Torch", "Flaregun"),
                new LoadoutSlotSpec(5, 4, ItemRotation.None, "Charged Scattergun", "Grapeshot"),
                new LoadoutSlotSpec(1, 7, ItemRotation.None, "Swarm Rocket Pod", "Confetti"),
                new LoadoutSlotSpec(2, 1, ItemRotation.None, "Compact Reactor", "Hestia"),
                new LoadoutSlotSpec(2, 7, ItemRotation.None, "Cockpit 2x2", "Wheelhouse"),
                new LoadoutSlotSpec(1, 1, ItemRotation.None, "Skirmish Shield Projector", "Quickwall"),
                new LoadoutSlotSpec(4, 1, ItemRotation.None, "Silent Listening Sensor", "Nightjar"),
                new LoadoutSlotSpec(2, 3, ItemRotation.None, "Cargo Bay", "Pithos"),
                new LoadoutSlotSpec(2, 5, ItemRotation.None, "Targeting Computer", "LockOn"),
            },
            WeaponGroups: new[] { new[] { 9, 10 }, new[] { 11 } }
        ),

        // 5. Bullhead Ordnance Tender (AU missile boat) - wide hammerhead prow
        new HullSpec(
            Id: "aetheria.bullhead-tender",
            Name: "Bullhead Ordnance Tender",
            Maker: "AU",
            HullDescription: "Broad-prowed ordnance tender built around twin heavy missile racks, auxiliary salvo pods and long-range search radar.",
            ProductDescription: "Aeronautics Unlimited's standoff workhorse: wide enough to carry four launcher bays and steady enough to empty them.",
            LoadoutName: "Bullhead Missile Tender",
            Width: 8, Height: 10,
            Mass: 7800f, Durability: 390f, Armor: 30f, Drag: 0.13f, TopSpeed: 122f,
            CrossSectionMin: 560f, CrossSectionMax: 2200f, PlatingCount: 280, Price: 76000,
            ShieldScale: new float3(5.4f, 6.4f, 2.8f),
            TractorPos: new float3(0f, -5.0f, 0f),
            SilhouettePoly: new[]
            {
                new float2(4.4f, -4.8f), new float2(4.4f, -1.8f), new float2(2.6f, -1.0f),
                new float2(2.8f, 4.8f), new float2(-2.8f, 4.8f), new float2(-2.6f, -1.0f),
                new float2(-4.4f, -1.8f), new float2(-4.4f, -4.8f),
            },
            HalfZ: 1.25f,
            Hardpoints: new[]
            {
                new HardpointSpec("thruster.main.port", HardpointType.Thruster, 0, 0, 2, 1, ItemRotation.Reversed, new float3(1.8f, 4.9f, 0f)),
                new HardpointSpec("thruster.main.stbd", HardpointType.Thruster, 6, 0, 2, 1, ItemRotation.Reversed, new float3(-1.8f, 4.9f, 0f)),
                new HardpointSpec("thruster.rcs.aft.port", HardpointType.Thruster, 0, 1, 1, 1, ItemRotation.CounterClockwise, new float3(2.8f, 3.6f, 0f)),
                new HardpointSpec("thruster.rcs.aft.stbd", HardpointType.Thruster, 7, 1, 1, 1, ItemRotation.Clockwise, new float3(-2.8f, 3.6f, 0f)),
                new HardpointSpec("thruster.rcs.bow.port", HardpointType.Thruster, 0, 9, 1, 1, ItemRotation.CounterClockwise, new float3(4.4f, -3.4f, 0f)),
                new HardpointSpec("thruster.rcs.bow.stbd", HardpointType.Thruster, 7, 9, 1, 1, ItemRotation.Clockwise, new float3(-4.4f, -3.4f, 0f)),
                new HardpointSpec("thruster.retro.port", HardpointType.Thruster, 2, 9, 1, 1, ItemRotation.None, new float3(2.0f, -4.8f, 0f)),
                new HardpointSpec("thruster.retro.stbd", HardpointType.Thruster, 5, 9, 1, 1, ItemRotation.None, new float3(-2.0f, -4.8f, 0f)),
                new HardpointSpec("radiator.port", HardpointType.Radiator, 2, 0, 2, 1, ItemRotation.None, new float3(1.2f, 2.8f, 1.35f), new float3(1.0f, 0.8f, 0.08f)),
                new HardpointSpec("radiator.stbd", HardpointType.Radiator, 4, 0, 2, 1, ItemRotation.None, new float3(-1.2f, 2.8f, 1.35f), new float3(1.0f, 0.8f, 0.08f)),
                new HardpointSpec("weapon.rack.port", HardpointType.Launcher, 0, 3, 3, 2, ItemRotation.None, new float3(3.4f, -3.0f, 1.35f)),
                new HardpointSpec("weapon.rack.stbd", HardpointType.Launcher, 5, 3, 3, 2, ItemRotation.None, new float3(-3.4f, -3.0f, 1.35f)),
                new HardpointSpec("weapon.pod.port", HardpointType.Launcher, 0, 6, 1, 3, ItemRotation.None, new float3(2.0f, -3.8f, 1.35f)),
                new HardpointSpec("weapon.pod.stbd", HardpointType.Launcher, 7, 6, 1, 3, ItemRotation.None, new float3(-2.0f, -3.8f, 1.35f)),
                new HardpointSpec("weapon.pd.bow", HardpointType.Ballistic, 1, 8, 1, 1, ItemRotation.None, new float3(0f, -4.2f, 1.35f)),
                new HardpointSpec("internal.shield", HardpointType.Shield, 1, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.reactor", HardpointType.Reactor, 3, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.sensors", HardpointType.Sensors, 5, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.control", HardpointType.ControlModule, 3, 8, 2, 2, ItemRotation.None),
            },
            LoadoutSlots: new[]
            {
                new LoadoutSlotSpec(0, 0, ItemRotation.Reversed, "Medium Drive", "Stagecoach"),
                new LoadoutSlotSpec(6, 0, ItemRotation.Reversed, "Medium Drive", "Stagecoach"),
                new LoadoutSlotSpec(0, 1, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(7, 1, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(0, 9, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(7, 9, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 9, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 9, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 0, ItemRotation.None, "Radiator", "Shade Sail"),
                new LoadoutSlotSpec(4, 0, ItemRotation.None, "Radiator", "Shade Sail"),
                new LoadoutSlotSpec(0, 3, ItemRotation.None, "Long-Range Missile Rack", "Long Haul"),
                new LoadoutSlotSpec(5, 3, ItemRotation.None, "Short-Range Missile Rack", "Short Fuse"),
                new LoadoutSlotSpec(0, 6, ItemRotation.None, "Split-Warhead Missile Pod", "Fencepost"),
                new LoadoutSlotSpec(7, 6, ItemRotation.None, "Guided Missile Launcher", "Homer"),
                new LoadoutSlotSpec(1, 8, ItemRotation.None, "Point Defense Gun", "Watchman"),
                new LoadoutSlotSpec(1, 1, ItemRotation.None, "Bastion Shield Projector", "Anvil Ward"),
                new LoadoutSlotSpec(3, 1, ItemRotation.None, "Compact Reactor", "Hestia"),
                new LoadoutSlotSpec(5, 1, ItemRotation.None, "Long-Range Search Array", "Overwatch"),
                new LoadoutSlotSpec(3, 8, ItemRotation.None, "Cockpit 2x2", "Wheelhouse"),
                new LoadoutSlotSpec(3, 3, ItemRotation.None, "Cargo Bay", "SafeStuff"),
                new LoadoutSlotSpec(3, 5, ItemRotation.None, "Cargo Bay", "Pithos"),
                new LoadoutSlotSpec(3, 7, ItemRotation.None, "Fire Control Array", "Panopticon Prime"),
            },
            WeaponGroups: new[] { new[] { 10, 11, 12, 13 }, new[] { 14 } }
        ),

        // 6. Aegis Escort (Megiddo heavy-shield PD escort) - wide chevron bastion wing
        new HullSpec(
            Id: "aetheria.aegis-escort",
            Name: "Aegis Escort",
            Maker: "Megiddo",
            HullDescription: "Fleet-escort hull built around a 2x2 shield bus, wide-coverage point-defense batteries and sector search radar.",
            ProductDescription: "Megiddo's convoy umbrella: parks between the freighter and the raiders and turns incoming salvos into scrap.",
            LoadoutName: "Aegis Fleet Escort",
            Width: 8, Height: 10,
            Mass: 8400f, Durability: 460f, Armor: 38f, Drag: 0.135f, TopSpeed: 118f,
            CrossSectionMin: 340f, CrossSectionMax: 1350f, PlatingCount: 310, Price: 92000,
            ShieldScale: new float3(5.8f, 6.4f, 3.0f),
            TractorPos: new float3(0f, -4.8f, 0f),
            SilhouettePoly: new[]
            {
                new float2(0f, -4.8f), new float2(2.4f, -3.6f), new float2(4.6f, 0.8f),
                new float2(4.0f, 3.8f), new float2(2.0f, 4.8f), new float2(-2.0f, 4.8f),
                new float2(-4.0f, 3.8f), new float2(-4.6f, 0.8f), new float2(-2.4f, -3.6f),
            },
            HalfZ: 1.30f,
            Hardpoints: new[]
            {
                new HardpointSpec("thruster.main.port", HardpointType.Thruster, 0, 0, 2, 1, ItemRotation.Reversed, new float3(1.8f, 4.9f, 0f)),
                new HardpointSpec("thruster.main.stbd", HardpointType.Thruster, 6, 0, 2, 1, ItemRotation.Reversed, new float3(-1.8f, 4.9f, 0f)),
                new HardpointSpec("thruster.rcs.aft.port", HardpointType.Thruster, 0, 1, 1, 1, ItemRotation.CounterClockwise, new float3(4.0f, 3.4f, 0f)),
                new HardpointSpec("thruster.rcs.aft.stbd", HardpointType.Thruster, 7, 1, 1, 1, ItemRotation.Clockwise, new float3(-4.0f, 3.4f, 0f)),
                new HardpointSpec("thruster.rcs.bow.port", HardpointType.Thruster, 0, 9, 1, 1, ItemRotation.CounterClockwise, new float3(2.6f, -3.0f, 0f)),
                new HardpointSpec("thruster.rcs.bow.stbd", HardpointType.Thruster, 7, 9, 1, 1, ItemRotation.Clockwise, new float3(-2.6f, -3.0f, 0f)),
                new HardpointSpec("thruster.retro.port", HardpointType.Thruster, 2, 9, 1, 1, ItemRotation.None, new float3(1.4f, -4.2f, 0f)),
                new HardpointSpec("thruster.retro.stbd", HardpointType.Thruster, 5, 9, 1, 1, ItemRotation.None, new float3(-1.4f, -4.2f, 0f)),
                new HardpointSpec("radiator.port", HardpointType.Radiator, 2, 0, 2, 1, ItemRotation.None, new float3(1.5f, 3.0f, 1.40f), new float3(1.1f, 0.8f, 0.08f)),
                new HardpointSpec("radiator.stbd", HardpointType.Radiator, 4, 0, 2, 1, ItemRotation.None, new float3(-1.5f, 3.0f, 1.40f), new float3(1.1f, 0.8f, 0.08f)),
                new HardpointSpec("weapon.rail.port", HardpointType.Ballistic, 0, 4, 2, 2, ItemRotation.None, new float3(3.2f, 0.2f, 1.40f)),
                new HardpointSpec("weapon.flak.stbd", HardpointType.Ballistic, 6, 4, 1, 2, ItemRotation.None, new float3(-3.2f, 0.2f, 1.40f)),
                new HardpointSpec("weapon.pdg.port", HardpointType.Ballistic, 0, 7, 1, 1, ItemRotation.None, new float3(2.8f, -1.6f, 1.40f)),
                new HardpointSpec("weapon.pdg.stbd", HardpointType.Ballistic, 7, 7, 1, 1, ItemRotation.None, new float3(-2.8f, -1.6f, 1.40f)),
                new HardpointSpec("weapon.pdl.port", HardpointType.Energy, 1, 8, 1, 1, ItemRotation.None, new float3(1.6f, -3.0f, 1.40f)),
                new HardpointSpec("weapon.pdl.stbd", HardpointType.Energy, 6, 8, 1, 1, ItemRotation.None, new float3(-1.6f, -3.0f, 1.40f)),
                new HardpointSpec("internal.shield", HardpointType.Shield, 1, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.reactor", HardpointType.Reactor, 3, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.sensors", HardpointType.Sensors, 5, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.control", HardpointType.ControlModule, 3, 8, 2, 2, ItemRotation.None),
            },
            LoadoutSlots: new[]
            {
                new LoadoutSlotSpec(0, 0, ItemRotation.Reversed, "Medium Drive", "Stagecoach"),
                new LoadoutSlotSpec(6, 0, ItemRotation.Reversed, "Medium Drive", "Stagecoach"),
                new LoadoutSlotSpec(0, 1, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(7, 1, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(0, 9, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(7, 9, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 9, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 9, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 0, ItemRotation.None, "Thermal Sink", "Entropy Well"),
                new LoadoutSlotSpec(4, 0, ItemRotation.None, "Thermal Sink", "Entropy Well"),
                new LoadoutSlotSpec(0, 4, ItemRotation.None, "Heavy Railgun", "Iron Axiom"),
                new LoadoutSlotSpec(6, 4, ItemRotation.None, "Flak Gun", "Perimeter"),
                new LoadoutSlotSpec(0, 7, ItemRotation.None, "Point Defense Gun", "Watchman"),
                new LoadoutSlotSpec(7, 7, ItemRotation.None, "Point Defense Gun", "Watchman"),
                new LoadoutSlotSpec(1, 8, ItemRotation.None, "Point Defense Laser", "Vigil"),
                new LoadoutSlotSpec(6, 8, ItemRotation.None, "Point Defense Laser", "Vigil"),
                new LoadoutSlotSpec(1, 1, ItemRotation.None, "Bastion Shield Projector", "Citadel Wall"),
                new LoadoutSlotSpec(3, 1, ItemRotation.None, "Compact Reactor", "Hestia"),
                new LoadoutSlotSpec(5, 1, ItemRotation.None, "Long-Range Search Array", "Highwatch"),
                new LoadoutSlotSpec(3, 8, ItemRotation.None, "Cockpit 2x2", "Wheelhouse"),
                new LoadoutSlotSpec(3, 4, ItemRotation.None, "Cargo Bay", "SafeStuff"),
                new LoadoutSlotSpec(3, 6, ItemRotation.None, "Fire Control Array", "Panopticon Prime"),
            },
            WeaponGroups: new[] { new[] { 10, 11 }, new[] { 12, 13, 14, 15 } }
        ),

        // 7. Scarab Heavy Corvette (Zhestokost broadside gunship) - heavy beetle carapace
        new HullSpec(
            Id: "aetheria.scarab-corvette",
            Name: "Scarab Heavy Corvette",
            Maker: "Zhestokost",
            HullDescription: "Heavily armored broadside corvette housing a 3x3 heavy reactor bay, twin 2x2 main drives and capital ballistic mounts.",
            ProductDescription: "Zhestokost's iron beetle: thick plate, heavy guns, and enough reactor headroom to keep firing when lighter hulls cook.",
            LoadoutName: "Scarab Broadside Corvette",
            Width: 8, Height: 11,
            Mass: 9800f, Durability: 560f, Armor: 48f, Drag: 0.145f, TopSpeed: 108f,
            CrossSectionMin: 420f, CrossSectionMax: 1650f, PlatingCount: 360, Price: 108000,
            ShieldScale: new float3(5.6f, 7.0f, 3.2f),
            TractorPos: new float3(0f, -5.6f, 0f),
            SilhouettePoly: new[]
            {
                new float2(1.4f, -5.6f), new float2(3.6f, -3.8f), new float2(4.2f, 0.0f),
                new float2(3.8f, 4.4f), new float2(2.4f, 5.4f), new float2(-2.4f, 5.4f),
                new float2(-3.8f, 4.4f), new float2(-4.2f, 0.0f), new float2(-3.6f, -3.8f),
                new float2(-1.4f, -5.6f),
            },
            HalfZ: 1.45f,
            Hardpoints: new[]
            {
                new HardpointSpec("thruster.main.port", HardpointType.Thruster, 0, 0, 2, 2, ItemRotation.Reversed, new float3(2.0f, 5.5f, 0f), new float3(0.7f, 0.5f, 0.6f)),
                new HardpointSpec("thruster.main.stbd", HardpointType.Thruster, 6, 0, 2, 2, ItemRotation.Reversed, new float3(-2.0f, 5.5f, 0f), new float3(0.7f, 0.5f, 0.6f)),
                new HardpointSpec("thruster.rcs.aft.port", HardpointType.Thruster, 0, 2, 1, 1, ItemRotation.CounterClockwise, new float3(3.8f, 3.6f, 0f)),
                new HardpointSpec("thruster.rcs.aft.stbd", HardpointType.Thruster, 7, 2, 1, 1, ItemRotation.Clockwise, new float3(-3.8f, 3.6f, 0f)),
                new HardpointSpec("thruster.rcs.bow.port", HardpointType.Thruster, 0, 10, 1, 1, ItemRotation.CounterClockwise, new float3(3.4f, -3.6f, 0f)),
                new HardpointSpec("thruster.rcs.bow.stbd", HardpointType.Thruster, 7, 10, 1, 1, ItemRotation.Clockwise, new float3(-3.4f, -3.6f, 0f)),
                new HardpointSpec("thruster.retro.port", HardpointType.Thruster, 5, 10, 1, 1, ItemRotation.None, new float3(1.6f, -5.2f, 0f)),
                new HardpointSpec("thruster.retro.stbd", HardpointType.Thruster, 6, 10, 1, 1, ItemRotation.None, new float3(-1.6f, -5.2f, 0f)),
                new HardpointSpec("radiator.port", HardpointType.Radiator, 2, 0, 2, 1, ItemRotation.None, new float3(1.6f, 3.6f, 1.55f), new float3(1.2f, 0.9f, 0.08f)),
                new HardpointSpec("radiator.stbd", HardpointType.Radiator, 4, 0, 2, 1, ItemRotation.None, new float3(-1.6f, 3.6f, 1.55f), new float3(1.2f, 0.9f, 0.08f)),
                new HardpointSpec("weapon.auto.port", HardpointType.Ballistic, 0, 4, 2, 2, ItemRotation.None, new float3(3.2f, 0.2f, 1.55f)),
                new HardpointSpec("weapon.auto.stbd", HardpointType.Ballistic, 6, 4, 2, 2, ItemRotation.None, new float3(-3.2f, 0.2f, 1.55f)),
                new HardpointSpec("weapon.rail.bow", HardpointType.Ballistic, 0, 7, 2, 2, ItemRotation.None, new float3(2.2f, -3.0f, 1.55f)),
                new HardpointSpec("weapon.flak.bow", HardpointType.Ballistic, 6, 7, 1, 2, ItemRotation.None, new float3(-2.2f, -3.0f, 1.55f)),
                new HardpointSpec("internal.reactor", HardpointType.Reactor, 2, 1, 3, 3, ItemRotation.None),
                new HardpointSpec("internal.shield", HardpointType.Shield, 5, 2, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.sensors", HardpointType.Sensors, 1, 9, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.control", HardpointType.ControlModule, 3, 9, 2, 2, ItemRotation.None),
            },
            LoadoutSlots: new[]
            {
                new LoadoutSlotSpec(0, 0, ItemRotation.Reversed, "Large Drive", "Juggernaut"),
                new LoadoutSlotSpec(6, 0, ItemRotation.Reversed, "Large Drive", "Juggernaut"),
                new LoadoutSlotSpec(0, 2, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(7, 2, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(0, 10, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(7, 10, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 10, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(6, 10, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 0, ItemRotation.None, "Adaptive Radiator", "Puffin"),
                new LoadoutSlotSpec(4, 0, ItemRotation.None, "Thermal Sink", "Bulkhead Sump"),
                new LoadoutSlotSpec(0, 4, ItemRotation.None, "Autocannon", "Hammerfall"),
                new LoadoutSlotSpec(6, 4, ItemRotation.None, "Autocannon", "Hammerfall"),
                new LoadoutSlotSpec(0, 7, ItemRotation.None, "Heavy Railgun", "Kuznets"),
                new LoadoutSlotSpec(6, 7, ItemRotation.None, "Flak Gun", "Perimeter"),
                new LoadoutSlotSpec(2, 1, ItemRotation.None, "Heavy Reactor", "HR-9 Bulwark"),
                new LoadoutSlotSpec(5, 2, ItemRotation.None, "Bastion Shield Projector", "Anvil Ward"),
                new LoadoutSlotSpec(1, 9, ItemRotation.None, "Long-Range Search Array", "Overwatch"),
                new LoadoutSlotSpec(3, 9, ItemRotation.None, "Cockpit 2x2", "Wheelhouse"),
                new LoadoutSlotSpec(3, 4, ItemRotation.None, "Cargo Bay", "SafeStuff"),
                new LoadoutSlotSpec(3, 7, ItemRotation.None, "Fire Control Array", "ClapBack Ultra"),
            },
            WeaponGroups: new[] { new[] { 10, 11, 12 }, new[] { 13 } }
        ),

        // 8. Nautilus Dredger (R&D heavy hauler) - terraced industrial barge
        new HullSpec(
            Id: "aetheria.nautilus-dredger",
            Name: "Nautilus Dredger",
            Maker: "R&D",
            HullDescription: "Heavy industrial hauler and salvage barge with a cavernous internal hold, dual 2x2 drives and defensive turret mounts.",
            ProductDescription: "Certified for heavy bulk haulage and belt dredging under all published load limits.* Slow, tough, and built to bring the whole vein home.",
            LoadoutName: "Nautilus Heavy Dredger",
            Width: 8, Height: 12,
            Mass: 12500f, Durability: 640f, Armor: 42f, Drag: 0.16f, TopSpeed: 94f,
            CrossSectionMin: 680f, CrossSectionMax: 2800f, PlatingCount: 400, Price: 88000,
            ShieldScale: new float3(6.0f, 7.8f, 3.4f),
            TractorPos: new float3(0f, -6.2f, 0f),
            SilhouettePoly: new[]
            {
                new float2(3.2f, -6.0f), new float2(4.4f, -4.0f), new float2(4.4f, 4.8f),
                new float2(3.2f, 6.0f), new float2(-3.2f, 6.0f), new float2(-4.4f, 4.8f),
                new float2(-4.4f, -4.0f), new float2(-3.2f, -6.0f),
            },
            HalfZ: 1.60f,
            Hardpoints: new[]
            {
                new HardpointSpec("thruster.main.port", HardpointType.Thruster, 0, 0, 2, 2, ItemRotation.Reversed, new float3(2.4f, 6.1f, 0f), new float3(0.8f, 0.5f, 0.7f)),
                new HardpointSpec("thruster.main.stbd", HardpointType.Thruster, 6, 0, 2, 2, ItemRotation.Reversed, new float3(-2.4f, 6.1f, 0f), new float3(0.8f, 0.5f, 0.7f)),
                new HardpointSpec("thruster.rcs.aft.port", HardpointType.Thruster, 0, 2, 1, 1, ItemRotation.CounterClockwise, new float3(4.4f, 4.2f, 0f)),
                new HardpointSpec("thruster.rcs.aft.stbd", HardpointType.Thruster, 7, 2, 1, 1, ItemRotation.Clockwise, new float3(-4.4f, 4.2f, 0f)),
                new HardpointSpec("thruster.rcs.bow.port", HardpointType.Thruster, 0, 11, 1, 1, ItemRotation.CounterClockwise, new float3(4.2f, -4.2f, 0f)),
                new HardpointSpec("thruster.rcs.bow.stbd", HardpointType.Thruster, 7, 11, 1, 1, ItemRotation.Clockwise, new float3(-4.2f, -4.2f, 0f)),
                new HardpointSpec("thruster.retro.port", HardpointType.Thruster, 2, 11, 1, 1, ItemRotation.None, new float3(2.2f, -6.0f, 0f)),
                new HardpointSpec("thruster.retro.stbd", HardpointType.Thruster, 5, 11, 1, 1, ItemRotation.None, new float3(-2.2f, -6.0f, 0f)),
                new HardpointSpec("radiator.port", HardpointType.Radiator, 2, 0, 2, 1, ItemRotation.None, new float3(1.8f, 4.0f, 1.70f), new float3(1.2f, 0.9f, 0.08f)),
                new HardpointSpec("radiator.stbd", HardpointType.Radiator, 4, 0, 2, 1, ItemRotation.None, new float3(-1.8f, 4.0f, 1.70f), new float3(1.2f, 0.9f, 0.08f)),
                new HardpointSpec("weapon.auto.port", HardpointType.Ballistic, 0, 5, 2, 2, ItemRotation.None, new float3(3.6f, 0.0f, 1.70f)),
                new HardpointSpec("weapon.auto.stbd", HardpointType.Ballistic, 6, 5, 2, 2, ItemRotation.None, new float3(-3.6f, 0.0f, 1.70f)),
                new HardpointSpec("weapon.pdg.bow", HardpointType.Ballistic, 0, 9, 1, 1, ItemRotation.None, new float3(2.8f, -3.6f, 1.70f)),
                new HardpointSpec("weapon.pdl.bow", HardpointType.Energy, 7, 9, 1, 1, ItemRotation.None, new float3(-2.8f, -3.6f, 1.70f)),
                new HardpointSpec("internal.reactor", HardpointType.Reactor, 3, 1, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.shield", HardpointType.Shield, 1, 2, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.sensors", HardpointType.Sensors, 5, 2, 2, 2, ItemRotation.None),
                new HardpointSpec("internal.control", HardpointType.ControlModule, 3, 10, 2, 2, ItemRotation.None),
            },
            LoadoutSlots: new[]
            {
                new LoadoutSlotSpec(0, 0, ItemRotation.Reversed, "Large Drive", "Juggernaut"),
                new LoadoutSlotSpec(6, 0, ItemRotation.Reversed, "Large Drive", "Juggernaut"),
                new LoadoutSlotSpec(0, 2, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(7, 2, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(0, 11, ItemRotation.CounterClockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(7, 11, ItemRotation.Clockwise, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 11, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(5, 11, ItemRotation.None, "Small Drive", "Short Hop"),
                new LoadoutSlotSpec(2, 0, ItemRotation.None, "Radiator", "Shade Sail"),
                new LoadoutSlotSpec(4, 0, ItemRotation.None, "Radiator", "Shade Sail"),
                new LoadoutSlotSpec(0, 5, ItemRotation.None, "Autocannon", "Workhorse"),
                new LoadoutSlotSpec(6, 5, ItemRotation.None, "Autocannon", "Workhorse"),
                new LoadoutSlotSpec(0, 9, ItemRotation.None, "Point Defense Gun", "Pattern 2"),
                new LoadoutSlotSpec(7, 9, ItemRotation.None, "Point Defense Laser", "Porch Light"),
                new LoadoutSlotSpec(3, 1, ItemRotation.None, "Compact Reactor", "Hestia"),
                new LoadoutSlotSpec(1, 2, ItemRotation.None, "Heavy Shield Projector", "Redoubt"),
                new LoadoutSlotSpec(5, 2, ItemRotation.None, "Sensor Array", "Ranger"),
                new LoadoutSlotSpec(3, 10, ItemRotation.None, "Cockpit 2x2", "Wheelhouse"),
                new LoadoutSlotSpec(2, 4, ItemRotation.None, "Cargo Bay", "SafeStuff"),
                new LoadoutSlotSpec(4, 4, ItemRotation.None, "Cargo Bay", "Pithos"),
                new LoadoutSlotSpec(3, 8, ItemRotation.None, "Targeting Computer", "Panopticon"),
            },
            WeaponGroups: new[] { new[] { 10, 11 }, new[] { 12, 13 } }
        ),
    };
}
