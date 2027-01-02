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
// for hulls without a GLB or mount-only hull-metagame GLBs (only map/collider/shield/tractor/thruster/radiator nodes).
// Owns bounded LRU caching (canonical GLB path keys) and deferred GPU disposal of all cached meshes.
public sealed class AetheriaAssetCache : IDisposable
{
    public const int MaxGlbCacheEntries = 64;
    public const int MaxProcCacheEntries = 128;
    internal const string FallbackShipKey = "hull:__fallback_ship";
    internal const string FallbackStationKey = "hull:__fallback_station";

    private readonly FensalirDevice _device;
    private readonly BindlessHeap _bindless;
    private readonly string _modsRoot;
    private CultCache _cache;

    private readonly Dictionary<string, string> _glbPathById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _hasHullBodyByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheEntry> _glbMeshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheEntry> _procMeshCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedProcKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingDecodePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingProcKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<PendingGlbUpload> _readyUploads = new();
    private readonly ConcurrentQueue<PendingProcUpload> _readyProcUploads = new();
    private readonly ConcurrentQueue<string> _failedDecodePaths = new();
    private readonly List<RetiredMesh> _retiredMeshes = new();
    private readonly List<string> _evictScratch = new();

    private GltfGpuMesh _asteroidMesh;
    private GltfGpuMesh _mineMesh;
    private GltfGpuMesh _planetMesh;
    private GltfGpuMesh _sunMesh;
    private GltfGpuMesh _projectileMesh;
    private GltfGpuMesh _lootMesh;
    private GltfGpuMesh _wormholeMesh;
    private GltfGpuMesh _fallbackShipMesh;
    private GltfGpuMesh _fallbackStationMesh;
    private ulong _lastSeenFrameId;
    private int _zoneGeneration;
    private volatile bool _disposed;

    public int LoadedGlbCount => _glbMeshCache.Count;
    public int LoadedProcCount => _procMeshCache.Count;
    public int AvailableGlbCount => _glbPathById.Count;
    public int PendingUploadCount => _readyUploads.Count + _readyProcUploads.Count;
    public int FailedProcCount => _failedProcKeys.Count;
    public bool HasFallbackMeshes => _fallbackShipMesh != null && _fallbackStationMesh != null;
    public int RetiredMeshCount => _retiredMeshes.Count;

    public GltfGpuMesh AsteroidMesh { get { ObjectDisposedException.ThrowIf(_disposed, this); return _asteroidMesh ??= CreateStaticProceduralMesh("asteroid", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 5, 8), new Vector4(0.46f, 0.43f, 0.39f, 1f), 0.12f, 0.88f, Vector3.Zero); } }
    public GltfGpuMesh MineMesh { get { ObjectDisposedException.ThrowIf(_disposed, this); return _mineMesh ??= CreateStaticProceduralMesh("mine", () => ProceduralGlbBuilder.CreateIcosphere(0.75f, 5, 8), new Vector4(0.85f, 0.22f, 0.15f, 1f), 0.45f, 0.45f, new Vector3(1.6f, 0.25f, 0.12f)); } }
    public GltfGpuMesh PlanetMesh { get { ObjectDisposedException.ThrowIf(_disposed, this); return _planetMesh ??= CreateStaticProceduralMesh("planet", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 12, 20), new Vector4(0.32f, 0.46f, 0.68f, 1f), 0.08f, 0.78f, new Vector3(0.02f, 0.04f, 0.08f)); } }
    public GltfGpuMesh SunMesh { get { ObjectDisposedException.ThrowIf(_disposed, this); return _sunMesh ??= CreateStaticProceduralMesh("sun", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 12, 20), new Vector4(1.0f, 0.88f, 0.62f, 1f), 0.0f, 0.35f, new Vector3(3.5f, 2.6f, 1.4f)); } }
    public GltfGpuMesh ProjectileMesh { get { ObjectDisposedException.ThrowIf(_disposed, this); return _projectileMesh ??= CreateStaticProceduralMesh("projectile", () => ProceduralGlbBuilder.CreateIcosphere(0.55f, 4, 6), new Vector4(1.0f, 0.90f, 0.55f, 1f), 0.1f, 0.25f, new Vector3(4.2f, 2.6f, 0.95f)); } }
    public GltfGpuMesh LootMesh { get { ObjectDisposedException.ThrowIf(_disposed, this); return _lootMesh ??= CreateStaticProceduralMesh("loot", () => ProceduralGlbBuilder.CreateIcosphere(0.85f, 4, 6), new Vector4(0.95f, 0.78f, 0.28f, 1f), 0.65f, 0.32f, new Vector3(1.4f, 1.05f, 0.25f)); } }
    public GltfGpuMesh WormholeMesh { get { ObjectDisposedException.ThrowIf(_disposed, this); return _wormholeMesh ??= CreateStaticProceduralMesh("wormhole", () => ProceduralGlbBuilder.CreateIcosphere(1.0f, 10, 16), new Vector4(0.45f, 0.72f, 1.0f, 1f), 0.1f, 0.2f, new Vector3(1.4f, 2.4f, 4.0f)); } }

    public void BindCache(CultCache cache)
    {
        if (_disposed) return;
        _cache = cache;
    }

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
            var canonical = CanonicalizeGlbPath(glb);
            var folder = Path.GetFileName(dir);
            _glbPathById[folder] = canonical;
            var dot = folder.IndexOf('.');
            if (dot >= 0 && dot + 1 < folder.Length)
                _glbPathById[folder.Substring(dot + 1)] = canonical;
        }
    }

    public static string CanonicalizeGlbPath(string glbPath) => Path.GetFullPath(glbPath);

    public static ulong ComputeRetireFrameId(ulong currentFrameId, ulong lastUsedFrame) =>
        Math.Max(currentFrameId, lastUsedFrame);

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
    /// (map, collider, shield, tractor, thruster.*, radiator.*).
    /// </summary>
    public static bool HasRenderableHullGeometry(string glbPath)
    {
        if (string.IsNullOrWhiteSpace(glbPath) || !File.Exists(glbPath))
            return false;

        try
        {
            using var fs = File.OpenRead(glbPath);
            var fileLen = fs.Length;
            if (fileLen < 20) return false;

            Span<byte> header = stackalloc byte[20];
            fs.ReadExactly(header);

            var magic = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4));
            var jsonLen = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
            var jsonType = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(16, 4));
            var remaining = (ulong)(fileLen - 20);
            if (magic != 0x46546C67u || jsonType != 0x4E4F534Au || jsonLen == 0 || jsonLen > 16u * 1024u * 1024u || jsonLen > remaining)
                return false;

            var jsonBytes = new byte[jsonLen];
            fs.ReadExactly(jsonBytes);

            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;
            if (!root.TryGetProperty("meshes", out var meshes) || meshes.ValueKind != JsonValueKind.Array)
                return false;
            var meshCount = meshes.GetArrayLength();
            if (meshCount <= 0)
                return false;

            if (!root.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var node in nodes.EnumerateArray())
            {
                if (!node.TryGetProperty("mesh", out var meshProp) ||
                    meshProp.ValueKind != JsonValueKind.Number ||
                    !meshProp.TryGetInt32(out var meshIdx) ||
                    meshIdx < 0 ||
                    meshIdx >= meshCount)
                {
                    continue;
                }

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
            || t.StartsWith("Hull Collider", StringComparison.OrdinalIgnoreCase)
            || t.Equals("shield", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("shield.", StringComparison.OrdinalIgnoreCase)
            || t.Equals("tractor", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("tractor.", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("thruster.", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("radiator.", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Prewarms common meshes, pinned fallback hull placeholders, and every hull currently present
    /// in <see cref="AetheriaSession.Zone"/> BEFORE entering the frame render loop, eliminating
    /// mid-frame upload stalls on load and zone swap.
    /// </summary>
    public void PrewarmZoneAssets(AetheriaSession session, ulong frameId)
    {
        if (_disposed || session == null) return;
        TrackFrameId(frameId);

        _ = AsteroidMesh;
        _ = MineMesh;
        _ = PlanetMesh;
        _ = SunMesh;
        _ = ProjectileMesh;
        _ = LootMesh;
        _ = WormholeMesh;
        EnsureFallbackMeshes();

        var zone = session.Zone;
        if (zone == null) return;

        foreach (var entity in zone.Entities)
        {
            if (entity == null) continue;
            _ = GetMeshForEntity(entity, frameId, allowSyncUpload: true, out _);
        }
    }

    private void EnsureFallbackMeshes()
    {
        _fallbackShipMesh ??= CreateStaticProceduralMesh(
            FallbackShipKey,
            () => ProceduralGlbBuilder.CreateHullFromCells(hull: null, isStation: false, cellSize: 1.0f),
            new Vector4(0.32f, 0.36f, 0.44f, 1.0f),
            metallic: 0.65f,
            roughness: 0.38f,
            emissive: new Vector3(0.02f, 0.03f, 0.05f));

        _fallbackStationMesh ??= CreateStaticProceduralMesh(
            FallbackStationKey,
            () => ProceduralGlbBuilder.CreateHullFromCells(hull: null, isStation: true, cellSize: 1.0f),
            new Vector4(0.30f, 0.32f, 0.38f, 1.0f),
            metallic: 0.70f,
            roughness: 0.42f,
            emissive: new Vector3(0.02f, 0.02f, 0.04f));
    }

    /// <summary>
    /// Discards queued departing-zone uploads and invalidates any in-flight background decodes
    /// from the departing zone before prewarming the incoming zone on zone swap.
    /// </summary>
    public void ClearPendingUploads()
    {
        if (_disposed) return;
        Interlocked.Increment(ref _zoneGeneration);
        while (_readyUploads.TryDequeue(out _)) { }
        while (_failedDecodePaths.TryDequeue(out var failedPath))
            _failedPaths.Add(failedPath);
        while (_readyProcUploads.TryDequeue(out _)) { }
        _pendingDecodePaths.Clear();
        _pendingProcKeys.Clear();
    }

    /// <summary>
    /// Drains deferred GPU disposals for evicted meshes whose retiring frame has completed,
    /// and uploads ready background-decoded GLBs and deferred procedural hulls strictly BEFORE
    /// frame command-list recording.
    /// </summary>
    public void ServiceUploadsAndRetirements(ulong frameId, ulong completedFrameId, int maxUploadsPerFrame = 1)
    {
        if (_disposed) return;
        TrackFrameId(frameId);

        while (_failedDecodePaths.TryDequeue(out var failedPath))
        {
            _pendingDecodePaths.Remove(failedPath);
            _failedPaths.Add(failedPath);
        }

        DrainRetired(completedFrameId);

        var currentGen = Volatile.Read(ref _zoneGeneration);
        var uploaded = 0;
        while (uploaded < maxUploadsPerFrame && _readyUploads.TryDequeue(out var item))
        {
            _pendingDecodePaths.Remove(item.CanonicalPath);
            if (item.ZoneGeneration != currentGen) continue;
            if (_glbMeshCache.ContainsKey(item.CanonicalPath) || _failedPaths.Contains(item.CanonicalPath)) continue;

            try
            {
                var gpuMesh = GltfMeshLoader.UploadToGpu(_device, _bindless, item.Decoded);
                _glbMeshCache[item.CanonicalPath] = new CacheEntry(gpuMesh, frameId);
                EvictIfOverBudget(_glbMeshCache, MaxGlbCacheEntries, frameId);
                uploaded++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[AetheriaAssetCache] Failed to upload GLB '{item.CanonicalPath}': {ex.Message}");
                _failedPaths.Add(item.CanonicalPath);
            }
        }

        while (uploaded < maxUploadsPerFrame && _readyProcUploads.TryDequeue(out var proc))
        {
            _pendingProcKeys.Remove(proc.Key);
            if (_procMeshCache.ContainsKey(proc.Key) || _failedProcKeys.Contains(proc.Key)) continue;

            try
            {
                var gpuMesh = UploadProceduralMesh(proc.Key, proc.Vertices, proc.Indices, proc.BaseColor, proc.Metallic, proc.Roughness, proc.Emissive);
                _procMeshCache[proc.Key] = new CacheEntry(gpuMesh, frameId);
                EvictIfOverBudget(_procMeshCache, MaxProcCacheEntries, frameId);
                uploaded++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[AetheriaAssetCache] Failed to upload procedural mesh '{proc.Key}': {ex.Message}");
                _failedProcKeys.Add(proc.Key);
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
        TrackFrameId(currentFrameId);
        TrimDictionary(_glbMeshCache, currentFrameId, maxIdleFrames);
        TrimDictionary(_procMeshCache, currentFrameId, maxIdleFrames);
        DrainRetired(completedFrameId);
    }

    public bool TryGetOrLoadGlb(string modId, out GltfGpuMesh mesh)
    {
        return TryGetOrLoadGlb(modId, _lastSeenFrameId, allowSyncUpload: true, out mesh);
    }

    public bool TryGetOrLoadGlb(string modId, ulong frameId, bool allowSyncUpload, out GltfGpuMesh mesh)
    {
        mesh = null;
        if (_disposed || string.IsNullOrWhiteSpace(modId)) return false;
        TrackFrameId(frameId);

        if (!TryResolveGlbPath(modId, out var canonicalPath))
            return false;

        if (_glbMeshCache.TryGetValue(canonicalPath, out var entry))
        {
            entry.LastUsedFrame = Math.Max(entry.LastUsedFrame, frameId);
            mesh = entry.Mesh;
            return mesh != null;
        }

        if (_failedPaths.Contains(canonicalPath)) return false;

        if (!allowSyncUpload)
        {
            if (_pendingDecodePaths.Add(canonicalPath))
            {
                var capturedPath = canonicalPath;
                var capturedGen = Volatile.Read(ref _zoneGeneration);
                _ = Task.Run(() =>
                {
                    if (_disposed || Volatile.Read(ref _zoneGeneration) != capturedGen) return;
                    try
                    {
                        var decoded = GltfMeshLoader.DecodeFromFile(capturedPath);
                        if (!_disposed && Volatile.Read(ref _zoneGeneration) == capturedGen)
                            _readyUploads.Enqueue(new PendingGlbUpload(capturedPath, decoded, capturedGen));
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[AetheriaAssetCache] Async decode failed for '{capturedPath}': {ex.Message}");
                        if (!_disposed)
                            _failedDecodePaths.Enqueue(capturedPath);
                    }
                });
            }
            return false;
        }

        try
        {
            var loaded = GltfMeshLoader.LoadFromFile(_device, _bindless, canonicalPath);
            _glbMeshCache[canonicalPath] = new CacheEntry(loaded, frameId);
            EvictIfOverBudget(_glbMeshCache, MaxGlbCacheEntries, frameId);
            mesh = loaded;
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AetheriaAssetCache] Failed to load GLB '{canonicalPath}': {ex.Message}");
            _failedPaths.Add(canonicalPath);
            return false;
        }
    }

    public GltfGpuMesh GetMeshForEntity(Entity entity, out bool isRealGlb)
    {
        return GetMeshForEntity(entity, _lastSeenFrameId, allowSyncUpload: true, out isRealGlb);
    }

    public GltfGpuMesh GetMeshForEntity(Entity entity, ulong frameId, bool allowSyncUpload, out bool isRealGlb)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entity);
        isRealGlb = false;
        TrackFrameId(frameId);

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
            existing.LastUsedFrame = Math.Max(existing.LastUsedFrame, frameId);
            return existing.Mesh;
        }

        if (_failedProcKeys.Contains(key))
        {
            EnsureFallbackMeshes();
            return isStation ? _fallbackStationMesh : _fallbackShipMesh;
        }

        var cellSize = entity.ItemManager?.GameplaySettings?.SchematicCellSize ?? 1.0f;
        if (!float.IsFinite(cellSize) || cellSize <= 0.01f) cellSize = 1.0f;
        var baseColor = new Vector4(factionColor * 0.42f + new Vector3(0.10f, 0.12f, 0.16f), 1.0f);
        var metallic = isStation ? 0.72f : 0.68f;
        var roughness = isStation ? 0.40f : 0.34f;
        var emissive = factionColor * 0.03f;

        if (!allowSyncUpload)
        {
            EnsureFallbackMeshes();
            // Never perform synchronous GPU uploads during active command-list recording.
            // Queue the exact procedural hull for upload before the next frame and return the pinned fallback.
            if (_pendingProcKeys.Add(key))
            {
                try
                {
                    var (verts, inds) = ProceduralGlbBuilder.CreateHullFromCells(entity.HullData, isStation, cellSize);
                    _readyProcUploads.Enqueue(new PendingProcUpload(key, verts, inds, baseColor, metallic, roughness, emissive));
                }
                catch (Exception ex)
                {
                    _pendingProcKeys.Remove(key);
                    _failedProcKeys.Add(key);
                    Console.Error.WriteLine($"[AetheriaAssetCache] Failed to build procedural mesh '{key}': {ex.Message}");
                }
            }
            return isStation ? _fallbackStationMesh : _fallbackShipMesh;
        }

        try
        {
            var (syncVerts, syncInds) = ProceduralGlbBuilder.CreateHullFromCells(entity.HullData, isStation, cellSize);
            var mesh = UploadProceduralMesh(key, syncVerts, syncInds, baseColor, metallic, roughness, emissive);
            _procMeshCache[key] = new CacheEntry(mesh, frameId);
            EvictIfOverBudget(_procMeshCache, MaxProcCacheEntries, frameId);
            return mesh;
        }
        catch (Exception ex)
        {
            _failedProcKeys.Add(key);
            Console.Error.WriteLine($"[AetheriaAssetCache] Failed to upload procedural mesh '{key}': {ex.Message}");
            EnsureFallbackMeshes();
            return isStation ? _fallbackStationMesh : _fallbackShipMesh;
        }
    }

    private void TrackFrameId(ulong frameId)
    {
        if (frameId > _lastSeenFrameId)
            _lastSeenFrameId = frameId;
    }

    private bool TryResolveGlbPath(string modId, out string canonicalPath)
    {
        if (_glbPathById.TryGetValue(modId, out canonicalPath)) return true;
        var normalized = modId.Replace(' ', '-').ToLowerInvariant();
        return _glbPathById.TryGetValue(normalized, out canonicalPath)
            || _glbPathById.TryGetValue("aetheria." + normalized, out canonicalPath);
    }

    private bool HasHullBodyCached(string canonicalGlbPath)
    {
        if (_hasHullBodyByPath.TryGetValue(canonicalGlbPath, out var hasBody))
            return hasBody;
        hasBody = HasRenderableHullGeometry(canonicalGlbPath);
        _hasHullBodyByPath[canonicalGlbPath] = hasBody;
        if (!hasBody)
            Console.WriteLine($"[AetheriaAssetCache] GLB '{canonicalGlbPath}' has mount/helper nodes only (no hull body); using contiguous procedural hull.");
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

        var (verts, inds) = builder();
        var mesh = UploadProceduralMesh(name, verts, inds, baseColor, metallic, roughness, emissive);
        _procMeshCache[name] = new CacheEntry(mesh, ulong.MaxValue);
        return mesh;
    }

    private GltfGpuMesh UploadProceduralMesh(
        string name,
        PbrVertex[] verts,
        uint[] inds,
        Vector4 baseColor,
        float metallic,
        float roughness,
        Vector3 emissive)
    {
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
            _retiredMeshes.Add(new RetiredMesh(ComputeRetireFrameId(currentFrameId, evicted.LastUsedFrame), evicted.Mesh));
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
            _retiredMeshes.Add(new RetiredMesh(ComputeRetireFrameId(currentFrameId, entry.LastUsedFrame), entry.Mesh));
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

        while (_readyUploads.TryDequeue(out _)) { }
        while (_readyProcUploads.TryDequeue(out _)) { }
        while (_failedDecodePaths.TryDequeue(out _)) { }
        _pendingDecodePaths.Clear();
        _pendingProcKeys.Clear();
        _failedProcKeys.Clear();

        _asteroidMesh = null;
        _mineMesh = null;
        _planetMesh = null;
        _sunMesh = null;
        _projectileMesh = null;
        _lootMesh = null;
        _wormholeMesh = null;
        _fallbackShipMesh = null;
        _fallbackStationMesh = null;
        _cache = null;
    }

    private sealed class CacheEntry(GltfGpuMesh mesh, ulong lastUsedFrame)
    {
        public GltfGpuMesh Mesh { get; } = mesh;
        public ulong LastUsedFrame { get; set; } = lastUsedFrame;
    }

    private readonly record struct PendingGlbUpload(string CanonicalPath, DecodedGltfAsset Decoded, int ZoneGeneration);
    private readonly record struct PendingProcUpload(
        string Key,
        PbrVertex[] Vertices,
        uint[] Indices,
        Vector4 BaseColor,
        float Metallic,
        float Roughness,
        Vector3 Emissive);
    private readonly record struct RetiredMesh(ulong RetireFrameId, GltfGpuMesh Mesh);
}
