/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json;
using Aetheria.Client.Session;
using Fensalir.Contracts;
using Fensalir.D3D12;
using GameCult.Caching;

namespace Aetheria.Client.Rendering;

// Loads real GameData/Mods/*/ship.glb hulls that contain authored hull body geometry through
// Fensalir GltfMeshLoader (with CPU decode off-thread and upload strictly outside command-list recording).
// Falls back cleanly to in-memory contiguous procedural GltfGpuMesh assets via GltfMeshLoader.CreateProcedural
// for hulls without a GLB or mount-only hull-metagame GLBs (only map/collider/thruster/radiator nodes).
// Owns bounded LRU caching and deferred GPU disposal of all cached meshes.
public sealed class AetheriaAssetCache : IDisposable
{
    public const int MaxGlbCacheEntries = 64;
    public const int MaxProcCacheEntries = 128;

    private readonly FensalirDevice _device;
    private readonly BindlessHeap _bindless;
    private readonly string _modsRoot;
    private readonly CultCache _cache;

    private readonly Dictionary<string, string> _glbPathById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _hasHullBodyByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheEntry> _glbMeshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheEntry> _procMeshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingDecodeIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<PendingGlbUpload> _readyUploads = new();
    private readonly ConcurrentQueue<string> _failedDecodeIds = new();
    private readonly List<RetiredMesh> _retiredMeshes = new();
    private readonly List<string> _evictScratch = new();

    private GltfGpuMesh _asteroidMesh;
    private GltfGpuMesh _mineMesh;
    private GltfGpuMesh _planetMesh;
    private GltfGpuMesh _sunMesh;
    private bool _disposed;

    public int LoadedGlbCount => _glbMeshCache.Count;
    public int LoadedProcCount => _procMeshCache.Count;
    public int AvailableGlbCount => _glbPathById.Count;
    public int PendingUploadCount => _readyUploads.Count;

    public GltfGpuMesh AsteroidMesh => _asteroidMesh ??= CreateStaticProceduralMesh("asteroid", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 5, 8), new Vector4(0.46f, 0.43f, 0.39f, 1f), 0.12f, 0.88f, Vector3.Zero);
    public GltfGpuMesh MineMesh => _mineMesh ??= CreateStaticProceduralMesh("mine", () => ProceduralGlbBuilder.CreateIcosphere(0.75f, 5, 8), new Vector4(0.85f, 0.22f, 0.15f, 1f), 0.45f, 0.45f, new Vector3(1.6f, 0.25f, 0.12f));
    public GltfGpuMesh PlanetMesh => _planetMesh ??= CreateStaticProceduralMesh("planet", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 12, 20), new Vector4(0.32f, 0.46f, 0.68f, 1f), 0.08f, 0.78f, new Vector3(0.02f, 0.04f, 0.08f));
    public GltfGpuMesh SunMesh => _sunMesh ??= CreateStaticProceduralMesh("sun", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 12, 20), new Vector4(1.0f, 0.88f, 0.62f, 1f), 0.0f, 0.35f, new Vector3(3.5f, 2.6f, 1.4f));

    public AetheriaAssetCache(FensalirDevice device, BindlessHeap bindless, string modsRoot, CultCache cache)
    {
        _device = device ?? throw new ArgumentNullException(nameof(device));
        _bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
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

    /// <summary>
    /// Inspects a GLB JSON chunk (without loading textures or GPU buffers) to determine whether
    /// it contains authored hull body geometry beyond non-visual helpers and mount plates
    /// (map, collider, thruster.*, radiator.*).
    /// </summary>
    public static bool HasRenderableHullGeometry(string glbPath)
    {
        if (string.IsNullOrWhiteSpace(glbPath) || !File.Exists(glbPath))
            return false;

        try
        {
            using var fs = File.OpenRead(glbPath);
            if (fs.Length < 20) return false;

            Span<byte> header = stackalloc byte[20];
            if (fs.Read(header) != 20) return false;

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4));
            var jsonLen = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
            var jsonType = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(16, 4));
            if (magic != 0x46546C67u || jsonType != 0x4E4F534Au || jsonLen == 0 || jsonLen > 16u * 1024u * 1024u)
                return false;

            var jsonBytes = new byte[jsonLen];
            var totalRead = 0;
            while (totalRead < jsonBytes.Length)
            {
                var n = fs.Read(jsonBytes, totalRead, jsonBytes.Length - totalRead);
                if (n == 0) return false;
                totalRead += n;
            }

            using var doc = JsonDocument.Parse(jsonBytes);
            if (!doc.RootElement.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var node in nodes.EnumerateArray())
            {
                if (!node.TryGetProperty("mesh", out _)) continue;
                var name = node.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String
                    ? nProp.GetString() ?? string.Empty
                    : string.Empty;
                if (!IsHelperOrMountOnlyNode(name))
                    return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHelperOrMountOnlyNode(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var t = name.Trim();
        return t.Equals("map", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Map Icon", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("map_icon", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("map icon", StringComparison.OrdinalIgnoreCase)
            || t.Equals("collider", StringComparison.OrdinalIgnoreCase)
            || t.Equals("collision", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("collider", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Hull Collider", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("thruster.", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("radiator.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Prewarms common meshes and every hull currently present in <see cref="AetheriaSession.Zone"/>
    /// BEFORE entering the frame render loop, eliminating mid-frame upload stalls on load and zone swap.
    /// </summary>
    public void PrewarmZoneAssets(AetheriaSession session, ulong frameId)
    {
        if (_disposed || session == null) return;
        _ = AsteroidMesh;
        _ = MineMesh;
        _ = PlanetMesh;
        _ = SunMesh;

        var zone = session.Zone;
        if (zone == null) return;

        foreach (var entity in zone.Entities)
        {
            if (entity == null) continue;
            _ = GetMeshForEntity(entity, frameId, allowSyncUpload: true, out _);
        }
    }

    /// <summary>
    /// Drains deferred GPU disposals for evicted meshes whose retiring frame has completed,
    /// and uploads ready background-decoded GLBs strictly BEFORE frame command-list recording.
    /// </summary>
    public void ServiceUploadsAndRetirements(ulong frameId, ulong completedFrameId, int maxUploadsPerFrame = 1)
    {
        if (_disposed) return;

        while (_failedDecodeIds.TryDequeue(out var failedId))
        {
            _pendingDecodeIds.Remove(failedId);
            _failedIds.Add(failedId);
        }

        DrainRetired(completedFrameId);

        var uploaded = 0;
        while (uploaded < maxUploadsPerFrame && _readyUploads.TryDequeue(out var item))
        {
            _pendingDecodeIds.Remove(item.ModId);
            if (_glbMeshCache.ContainsKey(item.ModId)) continue;

            try
            {
                var gpuMesh = GltfMeshLoader.UploadToGpu(_device, _bindless, item.Decoded);
                _glbMeshCache[item.ModId] = new CacheEntry(gpuMesh, frameId);
                EvictIfOverBudget(_glbMeshCache, MaxGlbCacheEntries, frameId);
                uploaded++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[AetheriaAssetCache] Failed to upload GLB '{item.ModId}': {ex.Message}");
                _failedIds.Add(item.ModId);
            }
        }
    }

    /// <summary>
    /// Evicts stale cached entries not used within <paramref name="maxIdleFrames"/> and drains completed disposals.
    /// Call on zone transitions so switching zones never grows VRAM/bindless slots unboundedly.
    /// </summary>
    public void TrimUnused(ulong currentFrameId, ulong completedFrameId, ulong maxIdleFrames = 240)
    {
        if (_disposed) return;
        TrimDictionary(_glbMeshCache, currentFrameId, maxIdleFrames);
        TrimDictionary(_procMeshCache, currentFrameId, maxIdleFrames);
        DrainRetired(completedFrameId);
    }

    public bool TryGetOrLoadGlb(string modId, out GltfGpuMesh mesh)
    {
        return TryGetOrLoadGlb(modId, frameId: 0, allowSyncUpload: true, out mesh);
    }

    public bool TryGetOrLoadGlb(string modId, ulong frameId, bool allowSyncUpload, out GltfGpuMesh mesh)
    {
        mesh = null;
        if (_disposed || string.IsNullOrWhiteSpace(modId)) return false;

        if (_glbMeshCache.TryGetValue(modId, out var entry))
        {
            entry.LastUsedFrame = frameId;
            mesh = entry.Mesh;
            return mesh != null;
        }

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

        if (!allowSyncUpload)
        {
            if (_pendingDecodeIds.Add(modId))
            {
                var capturedId = modId;
                var capturedPath = glbPath;
                _ = Task.Run(() =>
                {
                    try
                    {
                        var decoded = GltfMeshLoader.DecodeFromFile(capturedPath);
                        _readyUploads.Enqueue(new PendingGlbUpload(capturedId, decoded));
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[AetheriaAssetCache] Async decode failed for '{capturedPath}': {ex.Message}");
                        _failedDecodeIds.Enqueue(capturedId);
                    }
                });
            }
            return false;
        }

        try
        {
            var loaded = GltfMeshLoader.LoadFromFile(_device, _bindless, glbPath);
            _glbMeshCache[modId] = new CacheEntry(loaded, frameId);
            EvictIfOverBudget(_glbMeshCache, MaxGlbCacheEntries, frameId);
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
        return GetMeshForEntity(entity, frameId: 0, allowSyncUpload: true, out isRealGlb);
    }

    public GltfGpuMesh GetMeshForEntity(Entity entity, ulong frameId, bool allowSyncUpload, out bool isRealGlb)
    {
        isRealGlb = false;
        var modId = ResolveModIdForEntity(entity);
        if (modId != null && TryResolveGlbPath(modId, out var glbPath) && HasHullBodyCached(glbPath))
        {
            if (TryGetOrLoadGlb(modId, frameId, allowSyncUpload, out var glbMesh))
            {
                isRealGlb = true;
                return glbMesh;
            }
        }

        var isStation = entity is OrbitalEntity;
        var hullName = entity.HullData?.Name ?? (isStation ? "Station" : "Ship");
        var factionColor = GetFactionColor(entity.Faction);
        var key = $"hull:{hullName}:{factionColor.X:F2},{factionColor.Y:F2},{factionColor.Z:F2}:{(isStation ? 1 : 0)}";

        if (_procMeshCache.TryGetValue(key, out var existing))
        {
            existing.LastUsedFrame = frameId;
            return existing.Mesh;
        }

        if (!allowSyncUpload)
        {
            // During active frame recording, never trigger a synchronous UploadToGpu WaitForIdle stall.
            // Reuse any cached generic fallback hull for the current frame until PrewarmZoneAssets uploads the exact one.
            var fallbackKey = isStation ? "hull:__fallback_station" : "hull:__fallback_ship";
            if (_procMeshCache.TryGetValue(fallbackKey, out var generic))
            {
                generic.LastUsedFrame = frameId;
                return generic.Mesh;
            }
        }

        var cellSize = entity.ItemManager?.GameplaySettings?.SchematicCellSize ?? 1.0f;
        if (cellSize <= 0.01f) cellSize = 1.0f;

        var mesh = CreateProceduralHull(
            key,
            () => ProceduralGlbBuilder.CreateHullFromCells(entity.HullData, isStation, cellSize),
            new Vector4(factionColor * 0.42f + new Vector3(0.10f, 0.12f, 0.16f), 1.0f),
            metallic: isStation ? 0.72f : 0.68f,
            roughness: isStation ? 0.40f : 0.34f,
            emissive: factionColor * 0.03f);
        _procMeshCache[key] = new CacheEntry(mesh, frameId);
        EvictIfOverBudget(_procMeshCache, MaxProcCacheEntries, frameId);
        return mesh;
    }

    private bool TryResolveGlbPath(string modId, out string glbPath)
    {
        if (_glbPathById.TryGetValue(modId, out glbPath)) return true;
        var normalized = modId.Replace(' ', '-').ToLowerInvariant();
        return _glbPathById.TryGetValue(normalized, out glbPath)
            || _glbPathById.TryGetValue("aetheria." + normalized, out glbPath);
    }

    private bool HasHullBodyCached(string glbPath)
    {
        if (_hasHullBodyByPath.TryGetValue(glbPath, out var hasBody))
            return hasBody;
        hasBody = HasRenderableHullGeometry(glbPath);
        _hasHullBodyByPath[glbPath] = hasBody;
        if (!hasBody)
            Console.WriteLine($"[AetheriaAssetCache] GLB '{glbPath}' has mount/helper nodes only (no hull body); using contiguous procedural hull.");
        return hasBody;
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

    private GltfGpuMesh CreateStaticProceduralMesh(
        string name,
        Func<(PbrVertex[] Vertices, uint[] Indices)> builder,
        Vector4 baseColor,
        float metallic,
        float roughness,
        Vector3 emissive)
    {
        if (_procMeshCache.TryGetValue(name, out var existing))
        {
            existing.LastUsedFrame = ulong.MaxValue;
            return existing.Mesh;
        }

        var mesh = CreateProceduralHull(name, builder, baseColor, metallic, roughness, emissive);
        _procMeshCache[name] = new CacheEntry(mesh, ulong.MaxValue);
        return mesh;
    }

    private GltfGpuMesh CreateProceduralHull(
        string name,
        Func<(PbrVertex[] Vertices, uint[] Indices)> builder,
        Vector4 baseColor,
        float metallic,
        float roughness,
        Vector3 emissive)
    {
        var (verts, inds) = builder();
        var material = new PbrMaterialGpu
        {
            BaseColorFactor = baseColor,
            EmissiveFactorAndMetallic = new Vector4(emissive.X, emissive.Y, emissive.Z, metallic),
            RoughnessFactor = roughness,
            NormalScale = 1.0f,
            BaseColorSrv = BindlessSrv.InvalidIndex,
            MetallicRoughnessSrv = BindlessSrv.InvalidIndex,
            NormalSrv = BindlessSrv.InvalidIndex,
            EmissiveSrv = BindlessSrv.InvalidIndex,
            DoubleSided = 0u,
            AlphaMode = 0u,
            AlphaCutoff = 0.5f,
        };
        return GltfMeshLoader.CreateProcedural(_device, _bindless, name, verts, inds, material, doubleSided: false);
    }

    private void EvictIfOverBudget(Dictionary<string, CacheEntry> cache, int maxEntries, ulong currentFrameId)
    {
        while (cache.Count > maxEntries)
        {
            string oldestKey = null;
            var oldestFrame = ulong.MaxValue;
            foreach (var (k, v) in cache)
            {
                // Never evict pinned static meshes (LastUsedFrame == ulong.MaxValue) or entries used this frame.
                if (v.LastUsedFrame == ulong.MaxValue || v.LastUsedFrame == currentFrameId) continue;
                if (v.LastUsedFrame < oldestFrame)
                {
                    oldestFrame = v.LastUsedFrame;
                    oldestKey = k;
                }
            }

            if (oldestKey == null) break;
            var evicted = cache[oldestKey];
            cache.Remove(oldestKey);
            _retiredMeshes.Add(new RetiredMesh(currentFrameId, evicted.Mesh));
        }
    }

    private void TrimDictionary(Dictionary<string, CacheEntry> cache, ulong currentFrameId, ulong maxIdleFrames)
    {
        _evictScratch.Clear();
        foreach (var (k, v) in cache)
        {
            if (v.LastUsedFrame == ulong.MaxValue) continue;
            if (currentFrameId > v.LastUsedFrame && (currentFrameId - v.LastUsedFrame) >= maxIdleFrames)
                _evictScratch.Add(k);
        }

        for (var i = 0; i < _evictScratch.Count; i++)
        {
            var key = _evictScratch[i];
            var entry = cache[key];
            cache.Remove(key);
            _retiredMeshes.Add(new RetiredMesh(currentFrameId, entry.Mesh));
        }
    }

    private void DrainRetired(ulong completedFrameId)
    {
        for (var i = _retiredMeshes.Count - 1; i >= 0; i--)
        {
            if (_retiredMeshes[i].RetireFrameId <= completedFrameId)
            {
                _retiredMeshes[i].Mesh.Dispose();
                _retiredMeshes.RemoveAt(i);
            }
        }
    }

    public static Vector3 GetFactionColor(Faction faction)
    {
        if (faction == null) return new Vector3(0.42f, 0.72f, 0.96f);
        var id = faction.Name ?? "";
        if (id.Contains("Pirate", StringComparison.OrdinalIgnoreCase)) return new Vector3(0.95f, 0.34f, 0.22f);
        if (id.Contains("Aero", StringComparison.OrdinalIgnoreCase)) return new Vector3(0.28f, 0.78f, 0.98f);
        if (id.Contains("Zhe", StringComparison.OrdinalIgnoreCase)) return new Vector3(0.88f, 0.22f, 0.44f);
        if (id.Contains("Luc", StringComparison.OrdinalIgnoreCase)) return new Vector3(0.95f, 0.78f, 0.28f);

        // Deterministic FNV-1a 32-bit hash (unsigned, overflow-free, stable across processes).
        var hash = 2166136261u;
        for (var i = 0; i < id.Length; i++)
        {
            hash ^= id[i];
            hash *= 16777619u;
        }
        var h = (hash % 360u) / 60f;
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

        foreach (var entry in _glbMeshCache.Values) entry.Mesh.Dispose();
        _glbMeshCache.Clear();

        foreach (var entry in _procMeshCache.Values) entry.Mesh.Dispose();
        _procMeshCache.Clear();

        for (var i = 0; i < _retiredMeshes.Count; i++)
            _retiredMeshes[i].Mesh.Dispose();
        _retiredMeshes.Clear();

        _asteroidMesh = null;
        _mineMesh = null;
        _planetMesh = null;
        _sunMesh = null;
    }

    private sealed class CacheEntry(GltfGpuMesh mesh, ulong lastUsedFrame)
    {
        public GltfGpuMesh Mesh { get; } = mesh;
        public ulong LastUsedFrame { get; set; } = lastUsedFrame;
    }

    private readonly record struct PendingGlbUpload(string ModId, DecodedGltfAsset Decoded);
    private readonly record struct RetiredMesh(ulong RetireFrameId, GltfGpuMesh Mesh);
}
