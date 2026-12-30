/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using Fensalir.D3D12;
using GameCult.Caching;

namespace Aetheria.Client.Rendering;

// Loads real GameData/Mods/*/ship.glb hulls through Fensalir GltfMeshLoader (cached by mod ID)
// and synthesizes procedural fallback GltfGpuMesh assets for hulls without a GLB, asteroids,
// mines, loot crates, and projectiles. Owns GPU disposal of all cached meshes.
public sealed class AetheriaAssetCache : IDisposable
{
    private readonly FensalirDevice _device;
    private readonly BindlessHeap _bindless;
    private readonly string _modsRoot;
    private readonly CultCache _cache;
    private readonly string _procTempDir;

    private readonly Dictionary<string, string> _glbPathById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GltfGpuMesh> _glbMeshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GltfGpuMesh> _procMeshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedIds = new(StringComparer.OrdinalIgnoreCase);

    private GltfGpuMesh _asteroidMesh;
    private GltfGpuMesh _projectileMesh;
    private GltfGpuMesh _mineMesh;
    private GltfGpuMesh _planetMesh;
    private GltfGpuMesh _sunMesh;
    private bool _disposed;

    public int LoadedGlbCount => _glbMeshCache.Count;
    public int AvailableGlbCount => _glbPathById.Count;
    public GltfGpuMesh AsteroidMesh => _asteroidMesh ??= CreateCachedProceduralMesh("asteroid", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 5, 8), new Vector4(0.46f, 0.43f, 0.39f, 1f), 0.12f, 0.88f, Vector3.Zero);
    public GltfGpuMesh ProjectileMesh => _projectileMesh ??= CreateCachedProceduralMesh("projectile", () => ProceduralGlbBuilder.CreateBeveledBox(new Vector3(0.28f, 0.28f, 1.8f)), new Vector4(1.0f, 0.72f, 0.25f, 1f), 0.1f, 0.25f, new Vector3(4.5f, 2.8f, 0.7f));
    public GltfGpuMesh MineMesh => _mineMesh ??= CreateCachedProceduralMesh("mine", () => ProceduralGlbBuilder.CreateIcosphere(0.75f, 5, 8), new Vector4(0.85f, 0.22f, 0.15f, 1f), 0.45f, 0.45f, new Vector3(1.6f, 0.25f, 0.12f));
    public GltfGpuMesh PlanetMesh => _planetMesh ??= CreateCachedProceduralMesh("planet", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 12, 20), new Vector4(0.32f, 0.46f, 0.68f, 1f), 0.08f, 0.78f, new Vector3(0.02f, 0.04f, 0.08f));
    public GltfGpuMesh SunMesh => _sunMesh ??= CreateCachedProceduralMesh("sun", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 12, 20), new Vector4(1.0f, 0.88f, 0.62f, 1f), 0.0f, 0.35f, new Vector3(3.5f, 2.6f, 1.4f));

    public AetheriaAssetCache(FensalirDevice device, BindlessHeap bindless, string modsRoot, CultCache cache)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        _modsRoot = modsRoot;
        _cache = cache;
        _procTempDir = Path.Combine(Path.GetTempPath(), "aetheria-fensalir-proc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_procTempDir);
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

    public bool TryGetOrLoadGlb(string modId, out GltfGpuMesh mesh)
    {
        mesh = null;
        if (_disposed || string.IsNullOrWhiteSpace(modId)) return false;
        if (_glbMeshCache.TryGetValue(modId, out mesh)) return mesh != null;
        if (_failedIds.Contains(modId)) return false;

        if (!_glbPathById.TryGetValue(modId, out var glbPath))
        {
            var normalized = modId.Replace(' ', '-').ToLowerInvariant();
            if (!_glbPathById.TryGetValue(normalized, out glbPath) &&
                !_glbPathById.TryGetValue("aetheria." + normalized, out glbPath))
            {
                _failedIds.Add(modId);
                return false;
            }
        }

        try
        {
            var loaded = GltfMeshLoader.LoadFromFile(_device, _bindless, glbPath);
            _glbMeshCache[modId] = loaded;
            mesh = loaded;
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AetheriaAssetCache] Failed to load GLB '{glbPath}': {ex.Message}");
            _failedIds.Add(modId);
            return false;
        }
    }

    public GltfGpuMesh GetMeshForEntity(Entity entity, out bool isRealGlb)
    {
        isRealGlb = false;
        var modId = ResolveModIdForEntity(entity);
        if (modId != null && TryGetOrLoadGlb(modId, out var glbMesh))
        {
            isRealGlb = true;
            return glbMesh;
        }

        var isStation = entity is OrbitalEntity;
        var hullName = entity.HullData?.Name ?? (isStation ? "Station" : "Ship");
        var factionColor = GetFactionColor(entity.Faction);
        var key = $"hull:{hullName}:{factionColor.X:F2},{factionColor.Y:F2},{factionColor.Z:F2}:{(isStation ? 1 : 0)}";

        var cellSize = entity.ItemManager?.GameplaySettings?.SchematicCellSize ?? 1.0f;
        if (cellSize <= 0.01f) cellSize = 1.0f;

        return CreateCachedProceduralMesh(
            key,
            () => ProceduralGlbBuilder.CreateHullFromCells(entity.HullData, isStation, cellSize),
            new Vector4(factionColor * 0.72f + new Vector3(0.22f, 0.25f, 0.30f) * 0.28f, 1.0f),
            metallic: isStation ? 0.55f : 0.48f,
            roughness: isStation ? 0.48f : 0.42f,
            emissive: factionColor * (isStation ? 0.14f : 0.18f));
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
        if (!string.IsNullOrEmpty(name))
        {
            var normalized = name.Replace(' ', '-').ToLowerInvariant();
            if (_glbPathById.ContainsKey(normalized))
                return normalized;
        }

        return null;
    }

    private GltfGpuMesh CreateCachedProceduralMesh(
        string key,
        Func<(PbrVertex[] Vertices, uint[] Indices)> builder,
        Vector4 baseColor,
        float metallic,
        float roughness,
        Vector3 emissive)
    {
        if (_procMeshCache.TryGetValue(key, out var existing))
            return existing;

        var (verts, inds) = builder();
        var fileName = $"proc_{_procMeshCache.Count:D4}.glb";
        var path = Path.Combine(_procTempDir, fileName);
        ProceduralGlbBuilder.WriteMeshGlb(path, verts, inds, baseColor, metallic, roughness, emissive);
        var loaded = GltfMeshLoader.LoadFromFile(_device, _bindless, path);
        _procMeshCache[key] = loaded;
        return loaded;
    }

    public static Vector3 GetFactionColor(Faction faction)
    {
        if (faction == null) return new Vector3(0.42f, 0.72f, 0.96f);
        var id = faction.Name ?? "";
        if (id.Contains("Pirate", StringComparison.OrdinalIgnoreCase)) return new Vector3(0.95f, 0.34f, 0.22f);
        if (id.Contains("Aero", StringComparison.OrdinalIgnoreCase)) return new Vector3(0.28f, 0.78f, 0.98f);
        if (id.Contains("Zhe", StringComparison.OrdinalIgnoreCase)) return new Vector3(0.88f, 0.22f, 0.44f);
        if (id.Contains("Luc", StringComparison.OrdinalIgnoreCase)) return new Vector3(0.95f, 0.78f, 0.28f);

        var hash = Math.Abs(id.GetHashCode()) % 360;
        var h = hash / 60f;
        var f = h - MathF.Floor(h);
        const float s = 0.62f, v = 0.90f;
        var p = v * (1f - s);
        var q = v * (1f - f * s);
        var t = v * (1f - (1f - f) * s);
        return ((int)MathF.Floor(h) % 6) switch
        {
            0 => new Vector3(v, t, p),
            1 => new Vector3(q, v, p),
            2 => new Vector3(p, v, t),
            3 => new Vector3(p, q, v),
            4 => new Vector3(t, p, v),
            _ => new Vector3(v, p, q),
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var mesh in _glbMeshCache.Values) mesh.Dispose();
        _glbMeshCache.Clear();

        foreach (var mesh in _procMeshCache.Values) mesh.Dispose();
        _procMeshCache.Clear();

        _asteroidMesh = null;
        _projectileMesh = null;
        _mineMesh = null;
        _planetMesh = null;
        _sunMesh = null;

        try
        {
            if (Directory.Exists(_procTempDir))
                Directory.Delete(_procTempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
