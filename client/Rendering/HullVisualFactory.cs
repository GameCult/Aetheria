/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using Aetheria.Client.Session;
using CultMath;
using GameCult.Caching;
using Godot;

namespace Aetheria.Client.Rendering;

// Loads real GameData/Mods/*/ship.glb hulls via GltfDocument/GltfState (cached by mod ID)
// and builds readable procedural cell-hull fallback meshes from HullData.Shape for hulls
// without a GLB (Longinus, Zenith, turrets, mines).
public sealed class HullVisualFactory
{
    private readonly string _modsRoot;
    private readonly CultCache _cache;
    private readonly Dictionary<string, PackedScene> _glbSceneCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _glbPathById = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedGlbIds = new(StringComparer.OrdinalIgnoreCase);

    public int LoadedGlbCount => _glbSceneCache.Count;

    public HullVisualFactory(string modsRoot, CultCache cache)
    {
        _modsRoot = modsRoot;
        _cache = cache;
        IndexModGlbs();
    }

    private void IndexModGlbs()
    {
        if (string.IsNullOrEmpty(_modsRoot) || !Directory.Exists(_modsRoot)) return;
        foreach (var dir in Directory.GetDirectories(_modsRoot))
        {
            var glb = Path.Combine(dir, "ship.glb");
            if (!File.Exists(glb)) continue;
            var folder = Path.GetFileName(dir);
            _glbPathById[folder] = glb;
            // Also index short name without "aetheria." prefix for convenience (e.g. "halcyon-cutwater").
            var dot = folder.IndexOf('.');
            if (dot >= 0 && dot + 1 < folder.Length)
                _glbPathById[folder.Substring(dot + 1)] = glb;
        }
    }

    public IEnumerable<string> AvailableModIds()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _glbPathById.Keys)
        {
            if (key.Contains('.') && seen.Add(key))
                yield return key;
        }
    }

    public bool TryLoadGlbPrototype(string modId, out PackedScene scene)
    {
        scene = null;
        if (string.IsNullOrWhiteSpace(modId)) return false;
        if (_glbSceneCache.TryGetValue(modId, out scene)) return scene != null;
        if (_failedGlbIds.Contains(modId)) return false;

        if (!_glbPathById.TryGetValue(modId, out var glbPath))
        {
            // Try matching case-insensitively by suffix.
            var normalized = modId.Replace(' ', '-').ToLowerInvariant();
            if (!_glbPathById.TryGetValue(normalized, out glbPath) &&
                !_glbPathById.TryGetValue("aetheria." + normalized, out glbPath))
            {
                _failedGlbIds.Add(modId);
                return false;
            }
        }

        try
        {
            var doc = new GltfDocument();
            var state = new GltfState();
            var err = doc.AppendFromFile(glbPath, state);
            if (err != Error.Ok)
            {
                GD.PushWarning($"[HullVisualFactory] Failed to parse GLB '{glbPath}': {err}");
                _failedGlbIds.Add(modId);
                return false;
            }

            var root = doc.GenerateScene(state);
            if (root == null)
            {
                GD.PushWarning($"[HullVisualFactory] GenerateScene returned null for '{glbPath}'");
                _failedGlbIds.Add(modId);
                return false;
            }

            SetOwnerRecursive(root, root);
            var packed = new PackedScene();
            err = packed.Pack(root);
            root.Free();
            if (err != Error.Ok)
            {
                GD.PushWarning($"[HullVisualFactory] PackedScene.Pack failed for '{glbPath}': {err}");
                _failedGlbIds.Add(modId);
                return false;
            }

            _glbSceneCache[modId] = packed;
            scene = packed;
            return true;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[HullVisualFactory] Exception loading GLB '{glbPath}': {ex.Message}");
            _failedGlbIds.Add(modId);
            return false;
        }
    }

    public Node3D InstantiateModGlb(string modId, float targetScale = 1f, Color? tint = null)
    {
        if (!TryLoadGlbPrototype(modId, out var packed)) return null;
        if (packed.Instantiate() is not Node3D instance) return null;
        instance.Name = $"GLB_{modId}";
        if (Mathf.Abs(targetScale - 1f) > 1e-4f)
            instance.Scale = Vector3.One * targetScale;

        // Ensure readable shading in Forward+ even if a GLB lacks textures or has dark base color.
        if (tint.HasValue)
            ApplySubtleTint(instance, tint.Value);

        return instance;
    }

    public Node3D CreateEntityVisual(Entity entity)
    {
        var hull = entity.HullData;
        var factionColor = GetFactionColor(entity.Faction);

        // Try real mod GLB if the hull key is a mod key or matches a mod folder name.
        var candidateId = ResolveModIdForEntity(entity);
        if (candidateId != null && InstantiateModGlb(candidateId) is { } glbNode)
        {
            var wrapper = new Node3D { Name = $"Visual_{entity.Name}" };
            wrapper.AddChild(glbNode);
            AttachProwBeacon(wrapper, entity, factionColor);
            return wrapper;
        }

        // Procedural hull mesh from HullData.Shape occupied cells.
        var cellSize = entity.ItemManager?.GameplaySettings?.SchematicCellSize ?? 1.0f;
        if (cellSize <= 0.01f) cellSize = 1.0f;
        return BuildProceduralHull(hull, entity is OrbitalEntity, factionColor, cellSize, entity.Name);
    }

    private string ResolveModIdForEntity(Entity entity)
    {
        if (_cache != null && entity.HullData != null)
        {
            var handle = _cache.TryGetHandle(entity.HullData);
            if (handle.HasValue && ShipModCatalog.IsModKey(handle.Value.Key))
            {
                var keyVal = handle.Value.Key.Value;
                const string prefix = "mod-hull:";
                if (keyVal.StartsWith(prefix, StringComparison.Ordinal))
                    return keyVal.Substring(prefix.Length);
            }
        }

        var name = entity.HullData?.Name;
        if (!string.IsNullOrEmpty(name) && _glbPathById.ContainsKey(name.Replace(' ', '-').ToLowerInvariant()))
            return name.Replace(' ', '-').ToLowerInvariant();

        return null;
    }

    public Node3D BuildProceduralHull(HullData hull, bool isStation, Color factionColor, float cellSize = 1.0f, string label = "Hull")
    {
        var root = new Node3D { Name = $"ProcHull_{label}" };
        var shape = hull?.Shape;

        // If the hull has a real Shape grid, build a crisp extruded voxel hull centered around its bbox.
        var cells = new List<(int x, int y)>();
        if (shape != null && shape.Cells != null)
        {
            var w = shape.Cells.GetLength(0);
            var h = shape.Cells.GetLength(1);
            for (var x = 0; x < w; x++)
            for (var y = 0; y < h; y++)
            {
                if (shape.Cells[x, y]) cells.Add((x, y));
            }
        }

        var hullMat = new StandardMaterial3D
        {
            AlbedoColor = isStation
                ? new Color(0.22f, 0.25f, 0.30f).Lerp(factionColor, 0.35f)
                : new Color(0.16f, 0.20f, 0.26f).Lerp(factionColor, 0.42f),
            Metallic = 0.38f,
            Roughness = 0.58f,
            EmissionEnabled = true,
            Emission = factionColor * 0.08f,
            EmissionEnergyMultiplier = 0.35f,
        };

        var trimMat = new StandardMaterial3D
        {
            AlbedoColor = factionColor.Lightened(0.25f),
            Metallic = 0.2f,
            Roughness = 0.35f,
            EmissionEnabled = true,
            Emission = factionColor,
            EmissionEnergyMultiplier = isStation ? 1.4f : 2.1f,
        };

        if (cells.Count == 0)
        {
            var fallback = new MeshInstance3D
            {
                Mesh = isStation
                    ? new CylinderMesh { TopRadius = 4f, BottomRadius = 5f, Height = 2.5f, RadialSegments = 8 }
                    : new BoxMesh { Size = new Vector3(1.8f, 0.8f, 3.2f) },
                MaterialOverride = hullMat,
            };
            root.AddChild(fallback);
            AddProwChevron(root, 2.2f, 0.9f, trimMat);
            return root;
        }

        var minX = int.MaxValue;
        var maxX = int.MinValue;
        var minY = int.MaxValue;
        var maxY = int.MinValue;
        foreach (var (cx, cy) in cells)
        {
            if (cx < minX) minX = cx;
            if (cx > maxX) maxX = cx;
            if (cy < minY) minY = cy;
            if (cy > maxY) maxY = cy;
        }

        var centerX = (minX + maxX) * 0.5f;
        var centerY = (minY + maxY) * 0.5f;
        var thickness = isStation ? cellSize * 1.4f : cellSize * 0.7f;

        var mesh = new BoxMesh { Size = new Vector3(cellSize * 0.94f, thickness, cellSize * 0.94f) };
        var multiMesh = new MultiMesh
        {
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            Mesh = mesh,
            InstanceCount = cells.Count,
        };

        for (var i = 0; i < cells.Count; i++)
        {
            var (cx, cy) = cells[i];
            // Mirror X to match RH Godot/glTF (+X port, -X starboard).
            var pos = new Vector3(-(cx - centerX) * cellSize, 0f, (cy - centerY) * cellSize);
            multiMesh.SetInstanceTransform(i, new Transform3D(Basis.Identity, pos));
        }

        var inst = new MultiMeshInstance3D
        {
            Multimesh = multiMesh,
            MaterialOverride = hullMat,
        };
        root.AddChild(inst);

        // Clear prow chevron aligned with +Z (Entity.Direction in SimCoord).
        var halfLength = ((maxY - minY) * 0.5f + 0.5f) * cellSize;
        var halfWidth = ((maxX - minX) * 0.5f + 0.5f) * cellSize;
        if (!isStation)
        {
            AddProwChevron(root, halfLength, Mathf.Clamp(halfWidth * 0.45f, 0.35f, 1.8f), trimMat);
            // Engine glow at stern (-Z).
            var engine = new MeshInstance3D
            {
                Mesh = new SphereMesh { Radius = Mathf.Clamp(halfWidth * 0.25f, 0.25f, 1.1f), Height = 0.5f },
                Position = new Vector3(0f, 0f, -halfLength - 0.15f),
                MaterialOverride = new StandardMaterial3D
                {
                    AlbedoColor = new Color(0.4f, 0.85f, 1.0f),
                    EmissionEnabled = true,
                    Emission = new Color(0.25f, 0.75f, 1.0f),
                    EmissionEnergyMultiplier = 3.0f,
                }
            };
            root.AddChild(engine);
        }
        else
        {
            // Navigation ring beacon for stations.
            var ring = new MeshInstance3D
            {
                Mesh = new TorusMesh
                {
                    InnerRadius = Mathf.Max(halfWidth, halfLength) * 0.85f,
                    OuterRadius = Mathf.Max(halfWidth, halfLength) * 0.92f,
                    Rings = 24,
                    RingSegments = 8,
                },
                MaterialOverride = trimMat,
                Position = new Vector3(0f, thickness * 0.55f, 0f),
            };
            root.AddChild(ring);
        }

        return root;
    }

    private static void AddProwChevron(Node3D parent, float noseZ, float width, Material mat)
    {
        var nose = new MeshInstance3D
        {
            Mesh = new PrismMesh { Size = new Vector3(width * 2f, width * 0.55f, width * 1.4f) },
            // PrismMesh tip points +Y; rotate +90 deg around X so tip points +Z (forward).
            Transform = new Transform3D(
                new Basis(Vector3.Right, Mathf.Pi * 0.5f),
                new Vector3(0f, 0.05f, noseZ + width * 0.6f)),
            MaterialOverride = mat,
        };
        parent.AddChild(nose);
    }

    private static void AttachProwBeacon(Node3D wrapper, Entity entity, Color factionColor)
    {
        var cellSize = entity.ItemManager?.GameplaySettings?.SchematicCellSize ?? 1.0f;
        var extent = entity.HullData != null ? Mathf.Max(2f, entity.HullData.Reach(cellSize) * 0.5f) : 3f;
        var beacon = new MeshInstance3D
        {
            Mesh = new SphereMesh { Radius = 0.22f, Height = 0.44f },
            Position = new Vector3(0f, 0.8f, extent * 0.9f),
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = factionColor,
                EmissionEnabled = true,
                Emission = factionColor,
                EmissionEnergyMultiplier = 2.5f,
            }
        };
        wrapper.AddChild(beacon);
    }

    public static Color GetFactionColor(Faction faction)
    {
        if (faction == null) return new Color(0.55f, 0.72f, 0.95f);
        var id = faction.Name ?? "";
        // Stable palette derived from faction name hash so factions are visually distinct.
        if (id.Contains("Pirate", StringComparison.OrdinalIgnoreCase)) return new Color(0.95f, 0.36f, 0.22f);
        if (id.Contains("Aero", StringComparison.OrdinalIgnoreCase)) return new Color(0.28f, 0.78f, 0.98f);
        if (id.Contains("Zhe", StringComparison.OrdinalIgnoreCase)) return new Color(0.88f, 0.20f, 0.42f);
        if (id.Contains("Luc", StringComparison.OrdinalIgnoreCase)) return new Color(0.95f, 0.78f, 0.28f);

        var hash = id.GetHashCode();
        var hue = Mathf.Abs(hash % 360) / 360f;
        return Color.FromHsv(hue, 0.65f, 0.92f);
    }

    private static void ApplySubtleTint(Node node, Color tint)
    {
        if (node is MeshInstance3D mi)
        {
            var mat = mi.GetActiveMaterial(0) as StandardMaterial3D;
            if (mat != null)
            {
                var copy = (StandardMaterial3D)mat.Duplicate();
                copy.AlbedoColor = copy.AlbedoColor.Lerp(tint, 0.3f);
                mi.MaterialOverride = copy;
            }
        }
        foreach (var child in node.GetChildren())
            ApplySubtleTint(child, tint);
    }

    private static void SetOwnerRecursive(Node node, Node owner)
    {
        if (node != owner) node.Owner = owner;
        foreach (var child in node.GetChildren())
            SetOwnerRecursive(child, owner);
    }
}
