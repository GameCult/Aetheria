/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using System.Runtime.InteropServices;
using Aetheria.Client.Session;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Aetheria.Client.Rendering;

/// <summary>
/// Owns Aetheria's 4 2D zone environment maps registered in <see cref="BindlessHeap"/>:
///   - SurfaceHeightTex (256x256 R32_Float): analytical GravityField.Potential sum from Zone.Wells.Terms
///   - PatchTex (256x256 R16_Float): smooth sector cloud bank density mask
///   - PatchHeightTex (256x256 R32_Float): uncompressed world-space cloud bank ceiling height below Zone.GetHeight
///   - FogTintTex (512x512 R16G16B16A16_Float, 10-level mip chain): additive lightmap from AmbientBrush +
///     every SunData.FogTintColor scaled by LightRadius, GPU-downsampled across mips 1..9 for multi-scatter LODs.
/// </summary>
public sealed unsafe class ZoneEnvironmentMaps : IDisposable
{
    public const uint HeightMapSize = 256;
    public const uint FogTintSize = 512;
    public const uint FogTintMipLevels = 10; // 512 -> 256 -> 128 -> 64 -> 32 -> 16 -> 8 -> 4 -> 2 -> 1
    public const float SurfaceClearance = 92f;
    public const float PatchClearance = 14f;

    // Authored material defaults from Assets/Materials/Brushes/Sector Tint.mat and Fog Tint.mat.
    private static readonly Vector3 SectorAmbientColor = new(0.16f, 0.14f, 0.54f);
    private const float SectorAmbientDepth = 0.42f;
    private const float SectorAmbientEdgeBrightness = 0.08f;
    private static readonly Vector3 VioletNebulaBaseColor = new(0.36f, 0.06f, 0.62f);
    private static readonly Vector3 MagentaWispColor = new(0.76f, 0.14f, 0.58f);
    private static readonly Vector3 EmeraldCoreAccent = new(0.08f, 0.78f, 0.62f);

    private readonly BindlessHeap _bindless;
    private readonly ID3D12Device _device;
    private readonly ID3D12PipelineState _mipDownsamplePso;
    private readonly int _frameCount;

    private D3D12TrackedResource _surfaceHeightTex;
    private BindlessSrv _surfaceHeightSrv = BindlessSrv.Invalid;
    private readonly ID3D12Resource[] _surfaceHeightUploads;
    private PlacedSubresourceFootPrint _surfaceHeightFootprint;

    private D3D12TrackedResource _patchTex;
    private BindlessSrv _patchSrv = BindlessSrv.Invalid;
    private readonly ID3D12Resource[] _patchUploads;
    private PlacedSubresourceFootPrint _patchFootprint;

    private D3D12TrackedResource _patchHeightTex;
    private BindlessSrv _patchHeightSrv = BindlessSrv.Invalid;
    private readonly ID3D12Resource[] _patchHeightUploads;
    private PlacedSubresourceFootPrint _patchHeightFootprint;

    private D3D12TrackedResource _fogTintTex;
    private BindlessSrv _fogTintSrv = BindlessSrv.Invalid;
    private readonly BindlessSrv[] _fogTintMipSrvs = new BindlessSrv[FogTintMipLevels];
    private readonly BindlessUav[] _fogTintMipUavs = new BindlessUav[FogTintMipLevels];
    private readonly ID3D12Resource[] _fogTintUploads;
    private PlacedSubresourceFootPrint _fogTintFootprint;

    private Zone _bakedZone;
    private Vector2 _mapCenterRh;
    private float _mapHalfExtent;
    private readonly List<WellTermSnapshot> _currentWells = new(16);
    private readonly List<Vector2> _lastBakedWellPositions = new(16);
    private readonly List<SunStamp> _currentSuns = new(4);
    private readonly List<Vector2> _lastBakedSunPositions = new(4);
    private readonly float[] _lastSurfaceHeights = new float[HeightMapSize * HeightMapSize];
    private readonly float[] _lastPatchHeights = new float[HeightMapSize * HeightMapSize];
    private bool _disposed;

    public D3D12TrackedResource SurfaceHeightTex => _surfaceHeightTex;
    public D3D12TrackedResource PatchTex => _patchTex;
    public D3D12TrackedResource PatchHeightTex => _patchHeightTex;
    public D3D12TrackedResource FogTintTex => _fogTintTex;

    public BindlessSrv SurfaceHeightSrv => _surfaceHeightSrv;
    public BindlessSrv PatchSrv => _patchSrv;
    public BindlessSrv PatchHeightSrv => _patchHeightSrv;
    public BindlessSrv FogTintSrv => _fogTintSrv;

    /// <summary>Single vertical datum (RH world Y) shared by SurfaceHeightTex, PatchHeightTex, and HeightFog.BaseY.</summary>
    public float ReferenceWorldY { get; private set; }

    /// <summary>Maps RH world XZ -> [0,1] UV: uv = worldPos.xz * xy + zw.</summary>
    public Vector4 GridTransform { get; private set; } = new(1f / 1000f, 1f / 1000f, 0.5f, 0.5f);

    /// <summary>RH XZ center of the baked zone maps.</summary>
    public Vector2 MapCenterRh => _mapCenterRh;

    /// <summary>Half-extent (meters) of the square baked zone maps.</summary>
    public float MapHalfExtent => _mapHalfExtent;

    /// <summary>Dominant zone nebula hue sampled from additive ambient + suns.</summary>
    public Vector3 DominantTintColor { get; private set; } = new(0.62f, 0.34f, 0.86f);

    /// <summary>Secondary sun/nebula accent hue for sky wisps and multi-sun gradients.</summary>
    public Vector3 SecondaryTintColor { get; private set; } = new(0.84f, 0.32f, 0.68f);

    public float SurfaceHeightMin { get; private set; }
    public float SurfaceHeightMax { get; private set; }
    public float PlayerSurfaceHeight { get; private set; }
    public int HeightBakeCount { get; private set; }
    public int FogTintBakeCount { get; private set; }

    public bool IsBaked => _bakedZone != null;

    /// <summary>
    /// Uncompressed gravity-well surface floor height (RH world Y) stored in <see cref="SurfaceHeightTex"/>.
    /// Anchored <see cref="SurfaceClearance"/> meters below the exact analytical <see cref="Zone.GetHeight"/>
    /// field so even peak negative flow displacement sculpts cloud ridges strictly beneath ships and cameras
    /// at any gravity-well depth or outer-rim altitude.
    /// </summary>
    public static float ComputeWorldSurfaceHeight(float fieldY) =>
        float.IsFinite(fieldY) ? fieldY - SurfaceClearance : -SurfaceClearance;

    /// <summary>
    /// Cloud-bank ceiling height (RH world Y) stored in <see cref="PatchHeightTex"/> (R32_Float).
    /// Always remains strictly below the ship deck plane (<paramref name="fieldY"/>) at every gravity-well depth
    /// without R16F quantization terracing in deep gravity wells.
    /// </summary>
    public static float ComputeWorldPatchHeight(float fieldY, float fbm01)
    {
        var safeField = float.IsFinite(fieldY) ? fieldY : 0f;
        var safeFbm = float.IsFinite(fbm01) ? Math.Clamp(fbm01, 0f, 1f) : 0.5f;
        var raw = safeField - PatchClearance + safeFbm * 10f;
        return float.IsFinite(raw) ? raw : -PatchClearance;
    }

    /// <summary>
    /// Bilinearly samples the most recently baked CPU-side height maps at an RH world XZ coordinate,
    /// matching <see cref="GridTransform"/> and GPU clamp sampling.
    /// </summary>
    public bool TrySampleLastBakedHeights(Vector2 worldXzRh, out float surfaceHeight, out float patchHeight)
    {
        surfaceHeight = 0f;
        patchHeight = 0f;
        if (!IsBaked || !SimCoord.IsFinite(worldXzRh)) return false;

        var u = Math.Clamp(worldXzRh.X * GridTransform.X + GridTransform.Z, 0f, 1f);
        var v = Math.Clamp(worldXzRh.Y * GridTransform.Y + GridTransform.W, 0f, 1f);
        var fx = Math.Clamp(u * HeightMapSize - 0.5f, 0f, HeightMapSize - 1f);
        var fy = Math.Clamp(v * HeightMapSize - 0.5f, 0f, HeightMapSize - 1f);
        var x0 = (int)MathF.Floor(fx);
        var y0 = (int)MathF.Floor(fy);
        var x1 = Math.Min(x0 + 1, (int)HeightMapSize - 1);
        var y1 = Math.Min(y0 + 1, (int)HeightMapSize - 1);
        var tx = fx - x0;
        var ty = fy - y0;

        static float Bilerp(float[] grid, int x0, int y0, int x1, int y1, float tx, float ty)
        {
            var stride = (int)HeightMapSize;
            var a = grid[y0 * stride + x0];
            var b = grid[y0 * stride + x1];
            var c = grid[y1 * stride + x0];
            var d = grid[y1 * stride + x1];
            return (a + (b - a) * tx) + ((c + (d - c) * tx) - (a + (b - a) * tx)) * ty;
        }

        surfaceHeight = Bilerp(_lastSurfaceHeights, x0, y0, x1, y1, tx, ty);
        patchHeight = Bilerp(_lastPatchHeights, x0, y0, x1, y1, tx, ty);
        return true;
    }

    public ZoneEnvironmentMaps(FensalirDevice fensalirDevice, BindlessHeap bindless, int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        _bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);
        _device = fensalirDevice.Device;
        _frameCount = frameCount;
        _surfaceHeightUploads = new ID3D12Resource[frameCount];
        _patchUploads = new ID3D12Resource[frameCount];
        _patchHeightUploads = new ID3D12Resource[frameCount];
        _fogTintUploads = new ID3D12Resource[frameCount];
        Array.Fill(_fogTintMipSrvs, BindlessSrv.Invalid);
        Array.Fill(_fogTintMipUavs, BindlessUav.Invalid);

        try
        {
            var shaderPath = Path.Combine(AppContext.BaseDirectory, "Shaders", "MipDownsample.cs.hlsl");
            var compiler = new DxcShaderCompiler();
            var cs = compiler.LoadOrCompile(shaderPath, "main", DxcShaderCompiler.DefaultComputeProfile);
            _mipDownsamplePso = _device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = _bindless.RootSignature,
                ComputeShader = cs.ToArray(),
            });
            _mipDownsamplePso.Name = "Aetheria.FogTintMipDownsamplePso";

            (_surfaceHeightTex, _surfaceHeightSrv, _surfaceHeightFootprint) =
                CreateUploadableTex2D(Format.R32_Float, HeightMapSize, HeightMapSize, "Aetheria.FogSurfaceHeight", _surfaceHeightUploads);

            (_patchTex, _patchSrv, _patchFootprint) =
                CreateUploadableTex2D(Format.R16_Float, HeightMapSize, HeightMapSize, "Aetheria.FogPatch", _patchUploads);

            (_patchHeightTex, _patchHeightSrv, _patchHeightFootprint) =
                CreateUploadableTex2D(Format.R32_Float, HeightMapSize, HeightMapSize, "Aetheria.FogPatchHeight", _patchHeightUploads);

            // 512x512 linear HDR FogTint with full 10-level mip chain (GPU-downsampled).
            var fogDesc = ResourceDescription.Texture2D(
                Format.R16G16B16A16_Float,
                FogTintSize,
                FogTintSize,
                arraySize: 1,
                mipLevels: (ushort)FogTintMipLevels,
                sampleCount: 1,
                sampleQuality: 0,
                flags: ResourceFlags.AllowUnorderedAccess);
            var fogRes = _device.CreateCommittedResource(HeapType.Default, fogDesc, ResourceStates.Common);
            fogRes.Name = "Aetheria.FogTint";
            _fogTintTex = new D3D12TrackedResource(fogRes, ResourceStates.Common, "Aetheria.FogTint");

            _fogTintSrv = _bindless.AllocateSrv(fogRes, new ShaderResourceViewDescription
            {
                Format = Format.R16G16B16A16_Float,
                ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                Shader4ComponentMapping = ShaderComponentMapping.Default,
                Texture2D = new Texture2DShaderResourceView
                {
                    MostDetailedMip = 0,
                    MipLevels = FogTintMipLevels,
                },
            });

            for (uint m = 0; m < FogTintMipLevels; m++)
            {
                _fogTintMipSrvs[m] = _bindless.AllocateSrv(fogRes, new ShaderResourceViewDescription
                {
                    Format = Format.R16G16B16A16_Float,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Texture2D = new Texture2DShaderResourceView
                    {
                        MostDetailedMip = m,
                        MipLevels = 1,
                    },
                });
                _fogTintMipUavs[m] = _bindless.AllocateUav(fogRes, null, new UnorderedAccessViewDescription
                {
                    Format = Format.R16G16B16A16_Float,
                    ViewDimension = UnorderedAccessViewDimension.Texture2D,
                    Texture2D = new Texture2DUnorderedAccessView
                    {
                        MipSlice = m,
                    },
                });
            }

            var fogRowPitch = (FogTintSize * 8u + 255u) & ~255u; // RGBA16F = 8 bytes/pixel
            _fogTintFootprint = new PlacedSubresourceFootPrint
            {
                Offset = 0,
                Footprint = new SubresourceFootPrint(Format.R16G16B16A16_Float, FogTintSize, FogTintSize, 1, fogRowPitch),
            };
            var fogUploadBytes = (ulong)fogRowPitch * FogTintSize;
            for (var s = 0; s < _frameCount; s++)
            {
                var upload = _device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(fogUploadBytes),
                    ResourceStates.GenericRead);
                upload.Name = $"Aetheria.FogTint.Upload[{s}]";
                _fogTintUploads[s] = upload;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private (D3D12TrackedResource Tex, BindlessSrv Srv, PlacedSubresourceFootPrint Footprint)
        CreateUploadableTex2D(Format format, uint width, uint height, string name, ID3D12Resource[] uploadSlots)
    {
        var desc = ResourceDescription.Texture2D(format, width, height, arraySize: 1, mipLevels: 1);
        var res = _device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.Common);
        res.Name = name;
        var tracked = new D3D12TrackedResource(res, ResourceStates.Common, name);
        var srv = _bindless.AllocateSrv(res, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        });
        var bytesPerPixel = format switch
        {
            Format.R32_Float => 4u,
            Format.R16_Float => 2u,
            Format.R16G16B16A16_Float => 8u,
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported zone map format."),
        };
        var rowPitch = (width * bytesPerPixel + 255u) & ~255u;
        var fp = new PlacedSubresourceFootPrint
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(format, width, height, 1, rowPitch),
        };
        var uploadBytes = (ulong)rowPitch * height;
        for (var s = 0; s < uploadSlots.Length; s++)
        {
            var upload = _device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(uploadBytes),
                ResourceStates.GenericRead);
            upload.Name = $"{name}.Upload[{s}]";
            uploadSlots[s] = upload;
        }
        return (tracked, srv, fp);
    }

    /// <summary>
    /// Updates the live vertical datum (<see cref="ReferenceWorldY"/>) every frame with zero CPU map churn,
    /// and bakes the zone environment maps on zone change or when orbiting gravity wells / suns drift past a texel threshold.
    /// Uses per-frame-slot upload staging buffers so updates never call WaitForIdle().
    /// Leaves all 4 textures in <see cref="ResourceStates.Common"/> for cross-queue safety.
    /// </summary>
    public bool BakeIfDirty(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        AetheriaSession session,
        float lead,
        bool force = false,
        float? datumWorldY = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, _frameCount);

        var zone = session.Zone;
        if (zone == null) return false;

        static float FiniteOr(float v, float fallback) => float.IsFinite(v) ? v : fallback;
        static float ClampFinite(float v, float min, float max, float fallback) =>
            float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

        // Track live player/camera vertical datum EVERY frame without re-baking textures so HeightFogParamsGpu.BaseY
        // never strands the fill fog plane behind when descending into deep gravity wells or climbing outer rims.
        float liveDatumY;
        if (datumWorldY.HasValue && float.IsFinite(datumWorldY.Value))
        {
            liveDatumY = datumWorldY.Value;
        }
        else if (session.PlayerShip != null)
        {
            var ship = session.PlayerShip;
            var liveInZone = ship.Parent != null || (ship.Active && ReferenceEquals(ship.Zone, zone) && zone.Entities.Contains(ship));
            var playerSim = liveInZone ? DrawAhead.Position(ship, lead) : ship.Position;
            liveDatumY = FiniteOr(playerSim.y, ReferenceWorldY);
        }
        else
        {
            liveDatumY = 0f;
        }
        ReferenceWorldY = liveDatumY;

        if (session.PlayerShip != null)
        {
            var ship = session.PlayerShip;
            var planar = ship.Position.xz;
            var fieldY = DrawAhead.Height(zone, planar, lead);
            if (float.IsFinite(fieldY))
                PlayerSurfaceHeight = ComputeWorldSurfaceHeight(fieldY);
        }

        var zoneChanged = force || !ReferenceEquals(_bakedZone, zone);
        var wells = zone.Wells;
        var centreX = wells != null ? FiniteOr(wells.Centre.x, 0f) : 0f;
        var centreY = wells != null ? FiniteOr(wells.Centre.y, 0f) : 0f;
        var populatedRadius = MathF.Max(FiniteOr(zone.PopulatedRadius, 250f), 250f);

        if (zoneChanged)
        {
            var packRadius = MathF.Max(FiniteOr(zone.Pack?.Radius ?? 2000f, 2000f), 500f);
            _mapHalfExtent = MathF.Max(packRadius * 1.15f, populatedRadius * 1.35f);
            _mapCenterRh = new Vector2(-centreX, centreY);

            var span = _mapHalfExtent * 2f;
            var invSpan = 1f / span;
            GridTransform = new Vector4(
                invSpan,
                invSpan,
                0.5f - _mapCenterRh.X * invSpan,
                0.5f - _mapCenterRh.Y * invSpan);
        }

        // Snapshot gravity well terms at DrawAhead.Time into reusable scratch storage (zero per-frame allocs).
        _currentWells.Clear();
        var rawTerms = wells?.Terms;
        var wellCount = rawTerms?.Count ?? 0;
        for (var i = 0; i < wellCount; i++)
        {
            var term = rawTerms[i];
            var at = term.Node.IsSet() ? DrawAhead.Orbit(zone, term.Node, lead) : wells.Centre;
            // Preserve +Infinity on the zone's global gravity term (GravityField.Potential handles +Inf natively);
            // only replace NaN or -Infinity with 0.
            var outer = float.IsNaN(term.Outer) || float.IsNegativeInfinity(term.Outer) ? 0f : term.Outer;
            _currentWells.Add(new WellTermSnapshot(
                FiniteOr(at.x, 0f),
                FiniteOr(at.y, 0f),
                FiniteOr(term.Strength, 0f),
                FiniteOr(term.Softening, 1f),
                FiniteOr(term.Inner, 0f),
                outer,
                FiniteOr(term.Reference, 0f)));
        }

        // Snapshot suns for additive FogTint painting into reusable scratch storage.
        _currentSuns.Clear();
        foreach (var (key, body) in zone.Planets)
        {
            if (body is not SunData sd) continue;
            if (!zone.PlanetInstances.TryGetValue(key, out var inst) || inst is not Sun sunInst) continue;
            var pos2 = body.Orbit.IsSet() ? DrawAhead.Orbit(zone, body.Orbit.Key, lead) : (wells?.Centre ?? default);
            var radius = MathF.Max(FiniteOr(sunInst.LightRadius, 220f), 220f);
            var tintColor = new Vector3(
                ClampFinite(sd.FogTintColor.x, 0.05f, 4.0f, 0.85f),
                ClampFinite(sd.FogTintColor.y, 0.05f, 4.0f, 0.55f),
                ClampFinite(sd.FogTintColor.z, 0.05f, 4.0f, 0.72f));
            _currentSuns.Add(new SunStamp(FiniteOr(pos2.x, 0f), FiniteOr(pos2.y, 0f), radius, tintColor));
        }

        var mapSpan = _mapHalfExtent * 2f;
        var heightDriftThreshold = Math.Clamp((mapSpan / HeightMapSize) * 0.75f, 4f, 16f);
        var sunDriftThreshold = Math.Clamp((mapSpan / FogTintSize) * 1.5f, 4f, 20f);
        var rebakeHeights = zoneChanged || HaveWellsDrifted(_currentWells, _lastBakedWellPositions, heightDriftThreshold * heightDriftThreshold);
        var rebakeFogTint = zoneChanged || HaveSunsDrifted(_currentSuns, _lastBakedSunPositions, sunDriftThreshold * sunDriftThreshold);

        if (!rebakeHeights && !rebakeFogTint)
            return false;

        _bakedZone = zone;

        if (zoneChanged)
        {
            // Compute dominant/secondary tints from zone suns + rich violet-magenta nebula base.
            if (_currentSuns.Count > 0)
            {
                var sum = Vector3.Zero;
                for (var i = 0; i < _currentSuns.Count; i++) sum += _currentSuns[i].Color;
                DominantTintColor = Vector3.Clamp(
                    Vector3.Lerp(VioletNebulaBaseColor, MagentaWispColor, 0.45f) * 0.65f + (sum / _currentSuns.Count) * 0.35f,
                    new Vector3(0.20f),
                    new Vector3(1.4f));
                SecondaryTintColor = _currentSuns.Count > 1
                    ? Vector3.Clamp(_currentSuns[1].Color, new Vector3(0.25f), new Vector3(1.5f))
                    : Vector3.Clamp(Vector3.Lerp(EmeraldCoreAccent, MagentaWispColor, 0.55f), new Vector3(0.20f), new Vector3(1.4f));
            }
            else
            {
                DominantTintColor = new Vector3(0.56f, 0.22f, 0.78f);
                SecondaryTintColor = new Vector3(0.84f, 0.28f, 0.68f);
            }
        }

        if (rebakeHeights)
        {
            var exaggeration = FiniteOr(zone.Settings?.HeightExaggeration ?? 1f, 1f);
            if (exaggeration <= 1e-4f) exaggeration = 1f;

            FillHeightAndPatchMaps(frameSlotIndex, _currentWells, exaggeration, populatedRadius, writePatchMask: zoneChanged);
            UploadTex2D(commandList, _surfaceHeightTex, _surfaceHeightUploads[frameSlotIndex], _surfaceHeightFootprint);
            if (zoneChanged)
                UploadTex2D(commandList, _patchTex, _patchUploads[frameSlotIndex], _patchFootprint);
            UploadTex2D(commandList, _patchHeightTex, _patchHeightUploads[frameSlotIndex], _patchHeightFootprint);

            _patchHeightTex.Transition(commandList, ResourceStates.Common);
            if (zoneChanged)
                _patchTex.Transition(commandList, ResourceStates.Common);
            _surfaceHeightTex.Transition(commandList, ResourceStates.Common);

            _lastBakedWellPositions.Clear();
            for (var i = 0; i < _currentWells.Count; i++)
                _lastBakedWellPositions.Add(new Vector2(_currentWells[i].X, _currentWells[i].Y));
            HeightBakeCount++;

            if (zoneChanged)
            {
                Console.WriteLine(
                    $"[ZoneEnvMaps] Baked {zone.GalaxyZone?.Name ?? "?"}: wells={wellCount}, suns={_currentSuns.Count}, " +
                    $"surfH=[{SurfaceHeightMin:F1}..{SurfaceHeightMax:F1}] (refY={ReferenceWorldY:F1}), " +
                    $"tint=({DominantTintColor.X:F2},{DominantTintColor.Y:F2},{DominantTintColor.Z:F2}), " +
                    $"sun0={(_currentSuns.Count > 0 ? $"({_currentSuns[0].Color.X:F2},{_currentSuns[0].Color.Y:F2},{_currentSuns[0].Color.Z:F2})@{_currentSuns[0].Radius:F0}" : "none")}, halfExtent={_mapHalfExtent:F0}");
            }
        }

        if (rebakeFogTint)
        {
            // Bake FogTint mip 0 (512x512 RGBA16F) painted additively from deep violet/magenta wisps + crisp emerald/warm sun cores.
            FillFogTintMip0(frameSlotIndex, _currentSuns, populatedRadius, new Vector2(centreX, centreY));
            UploadTex2DSubresource(commandList, _fogTintTex, 0, _fogTintUploads[frameSlotIndex], _fogTintFootprint);

            // Generate FogTint GPU mip chain (mips 1..9) cleanly with explicit per-subresource barriers.
            _fogTintTex.Transition(commandList, ResourceStates.NonPixelShaderResource);
            _bindless.Bind(commandList);
            commandList.SetComputeRootSignature(_bindless.RootSignature);
            commandList.SetPipelineState(_mipDownsamplePso);

            for (uint m = 0; m < FogTintMipLevels - 1; m++)
            {
                var dstMip = m + 1;
                var dstW = Math.Max(1u, FogTintSize >> (int)dstMip);
                var dstH = Math.Max(1u, FogTintSize >> (int)dstMip);

                commandList.ResourceBarrier(ResourceBarrier.BarrierTransition(
                    _fogTintTex.Resource,
                    ResourceStates.NonPixelShaderResource,
                    ResourceStates.UnorderedAccess,
                    subresource: dstMip));

                var rc = new MipDownsampleConstants
                {
                    SrcSrv = _fogTintMipSrvs[m].Index,
                    DstUav = _fogTintMipUavs[dstMip].Index,
                    DstWidth = dstW,
                    DstHeight = dstH,
                    SrcMip = 0u, // Per-mip SRV has MostDetailedMip = m, MipLevels = 1.
                };
                commandList.SetComputeRoot32BitConstants(0, 5, &rc, 0);
                commandList.Dispatch((dstW + 7u) / 8u, (dstH + 7u) / 8u, 1);

                commandList.ResourceBarrier(ResourceBarrier.BarrierTransition(
                    _fogTintTex.Resource,
                    ResourceStates.UnorderedAccess,
                    ResourceStates.NonPixelShaderResource,
                    subresource: dstMip));
            }

            _fogTintTex.Transition(commandList, ResourceStates.Common);

            _lastBakedSunPositions.Clear();
            for (var i = 0; i < _currentSuns.Count; i++)
                _lastBakedSunPositions.Add(new Vector2(_currentSuns[i].X, _currentSuns[i].Y));
            FogTintBakeCount++;
        }

        return true;
    }

    private static bool HaveWellsDrifted(List<WellTermSnapshot> current, List<Vector2> previous, float thresholdSq)
    {
        if (current.Count != previous.Count) return true;
        for (var i = 0; i < current.Count; i++)
        {
            var dx = current[i].X - previous[i].X;
            var dy = current[i].Y - previous[i].Y;
            if (dx * dx + dy * dy >= thresholdSq)
                return true;
        }
        return false;
    }

    private static bool HaveSunsDrifted(List<SunStamp> current, List<Vector2> previous, float thresholdSq)
    {
        if (current.Count != previous.Count) return true;
        for (var i = 0; i < current.Count; i++)
        {
            var dx = current[i].X - previous[i].X;
            var dy = current[i].Y - previous[i].Y;
            if (dx * dx + dy * dy >= thresholdSq)
                return true;
        }
        return false;
    }

    private void FillHeightAndPatchMaps(int slotIndex, List<WellTermSnapshot> terms, float exaggeration, float populatedRadius, bool writePatchMask)
    {
        var surfUpload = _surfaceHeightUploads[slotIndex];
        var patchUpload = writePatchMask ? _patchUploads[slotIndex] : null;
        var patchHUpload = _patchHeightUploads[slotIndex];

        void* surfPtr = null;
        void* patchPtr = null;
        void* patchHPtr = null;
        surfUpload.Map(0, null, &surfPtr);
        if (patchUpload != null) patchUpload.Map(0, null, &patchPtr);
        patchHUpload.Map(0, null, &patchHPtr);

        var surfBytes = (byte*)surfPtr;
        var patchBytes = (byte*)patchPtr;
        var patchHBytes = (byte*)patchHPtr;

        var span = _mapHalfExtent * 2f;
        var envScale = 1f / MathF.Max(populatedRadius, 200f);
        var minH = float.MaxValue;
        var maxH = float.MinValue;
        var termCount = terms.Count;

        for (uint y = 0; y < HeightMapSize; y++)
        {
            var v = (y + 0.5f) / HeightMapSize;
            var worldZ = _mapCenterRh.Y + (v - 0.5f) * span;
            var simY = worldZ;

            var surfRow = (float*)(surfBytes + (long)y * _surfaceHeightFootprint.Footprint.RowPitch);
            var patchRow = writePatchMask ? (Half*)(patchBytes + (long)y * _patchFootprint.Footprint.RowPitch) : null;
            var patchHRow = (float*)(patchHBytes + (long)y * _patchHeightFootprint.Footprint.RowPitch);
            var rowOffset = (int)(y * HeightMapSize);

            for (uint x = 0; x < HeightMapSize; x++)
            {
                var u = (x + 0.5f) / HeightMapSize;
                var worldX = _mapCenterRh.X + (u - 0.5f) * span;
                var simX = -worldX;

                // Exact uncompressed analytical gravity height matching Zone.GetHeight / Gravity.cginc gravityHeight().
                var h = 0f;
                for (var i = 0; i < termCount; i++)
                {
                    var t = terms[i];
                    var dx = simX - t.X;
                    var dy = simY - t.Y;
                    var r = MathF.Sqrt(dx * dx + dy * dy);
                    if (r < t.Outer)
                    {
                        var termH = t.Strength * GravityField.Potential(t.Softening, t.Inner, t.Outer, r) - t.Reference;
                        if (float.IsFinite(termH)) h += termH;
                    }
                }
                var fieldY = float.IsFinite(h / exaggeration) ? h / exaggeration : 0f;

                // Anchor SurfaceHeightTex strictly SurfaceClearance (92m) below the uncompressed Zone.GetHeight funnel
                // so ships descending 250-450m+ into gravity wells or climbing outer rims stay cleanly above the nebula sea.
                var worldSurfaceH = ComputeWorldSurfaceHeight(fieldY);
                surfRow[x] = worldSurfaceH;
                _lastSurfaceHeights[rowOffset + (int)x] = worldSurfaceH;
                if (worldSurfaceH < minH) minH = worldSurfaceH;
                if (worldSurfaceH > maxH) maxH = worldSurfaceH;

                // Multi-octave nebula banks with dark abyss troughs between bright billowing wisps.
                var nx = simX * envScale * 2.4f;
                var ny = simY * envScale * 2.4f;
                var n1 = ValueNoise2(nx, ny);
                var n2 = ValueNoise2(nx * 2.15f + 7.3f, ny * 2.15f - 4.1f);
                var n3 = ValueNoise2(nx * 4.5f - 2.9f, ny * 4.5f + 5.7f);
                var fbm = n1 * 0.52f + n2 * 0.30f + n3 * 0.18f;

                if (writePatchMask)
                {
                    var distNorm = MathF.Sqrt(simX * simX + simY * simY) * envScale;
                    var rimLift = Math.Clamp((distNorm - 0.35f) * 0.45f, 0f, 0.35f);
                    // High-contrast mask creates wispy tendrils and dark violet canyons rather than a uniform opaque sheet.
                    var ridge = MathF.Max(0f, fbm - 0.16f) / 0.84f;
                    var patchDensity = Math.Clamp(ridge * ridge * 1.18f + rimLift * 0.38f, 0.0f, 1.0f);
                    patchRow[x] = (Half)patchDensity;
                }

                var patchHeight = ComputeWorldPatchHeight(fieldY, fbm);
                patchHRow[x] = patchHeight;
                _lastPatchHeights[rowOffset + (int)x] = patchHeight;
            }
        }

        SurfaceHeightMin = minH;
        SurfaceHeightMax = maxH;

        surfUpload.Unmap(0);
        if (patchUpload != null) patchUpload.Unmap(0);
        patchHUpload.Unmap(0);
    }

    private void FillFogTintMip0(int slotIndex, List<SunStamp> suns, float populatedRadius, Vector2 wellCentreSim)
    {
        var fogUpload = _fogTintUploads[slotIndex];
        void* ptr = null;
        fogUpload.Map(0, null, &ptr);
        var bytes = (byte*)ptr;

        var span = _mapHalfExtent * 2f;
        var kAmbient = MathF.Log(1f / SectorAmbientEdgeBrightness);
        var invPopRadius = 1f / MathF.Max(populatedRadius, 120f);

        for (uint y = 0; y < FogTintSize; y++)
        {
            var v = (y + 0.5f) / FogTintSize;
            var worldZ = _mapCenterRh.Y + (v - 0.5f) * span;
            var simY = worldZ;

            var row = (Half*)(bytes + (long)y * _fogTintFootprint.Footprint.RowPitch);

            for (uint x = 0; x < FogTintSize; x++)
            {
                var u = (x + 0.5f) / FogTintSize;
                var worldX = _mapCenterRh.X + (u - 0.5f) * span;
                var simX = -worldX;

                // 1. Deep cosmic indigo base centered on zone.Wells.Centre.
                var ambDx = simX - wellCentreSim.X;
                var ambDy = simY - wellCentreSim.Y;
                var rNorm = MathF.Sqrt(ambDx * ambDx + ambDy * ambDy) * invPopRadius;
                var gauss = MathF.Exp(-rNorm * rNorm * kAmbient);
                var color = SectorAmbientColor * (SectorAmbientDepth * (0.28f + 0.90f * gauss));

                // 2. Deep violet-magenta wispy tendril layers (read prominently in high-mip outer cloud edges).
                var sx = simX * invPopRadius * 4.2f;
                var sy = simY * invPopRadius * 4.2f;
                var swirlA = ValueNoise2(sx + 3.1f, sy - 1.9f);
                var swirlB = ValueNoise2(sx * 2.3f - 5.4f, sy * 2.3f + 2.7f);
                var tendril = MathF.Pow(Math.Clamp(swirlA * 0.65f + swirlB * 0.35f, 0f, 1f), 1.6f);
                color += VioletNebulaBaseColor * (0.22f + 0.72f * (1f - tendril) * swirlA);
                color += MagentaWispColor * (tendril * 0.95f);

                // Subtle emerald ionized filaments weaving between magenta banks (visible in crisp low-mip cores).
                var veinNoise = ValueNoise2(sx * 3.1f + 11.2f, sy * 3.1f - 8.4f);
                var veinMask = MathF.Max(0f, 1f - MathF.Abs(veinNoise - 0.52f) * 6.5f);
                color += EmeraldCoreAccent * (veinMask * veinMask * 0.58f);

                // 3. Localized SunObject.FogTint cores: keep effective radius tight so giant LightRadius
                //    values (e.g. 3700m vs 1488m halfExtent) carve crisp emerald/warm cores instead of
                //    washing the whole sector into flat beige mud.
                for (var s = 0; s < suns.Count; s++)
                {
                    var sun = suns[s];
                    var dx = simX - sun.X;
                    var dy = simY - sun.Y;
                    var d2 = dx * dx + dy * dy;
                    var coreR = Math.Clamp(populatedRadius * 0.22f, 160f, 360f);
                    var effectiveR = MathF.Min(sun.Radius, coreR);
                    var r2 = effectiveR * effectiveR;
                    var coreFalloff = MathF.Exp(-d2 / MathF.Max(r2 * 0.28f, 1f));
                    var haloRing = MathF.Exp(-MathF.Pow(MathF.Sqrt(d2) / MathF.Max(effectiveR * 1.15f, 1f) - 0.85f, 2f) * 8.0f);
                    color += sun.Color * (coreFalloff * 1.45f);
                    color += Vector3.Lerp(EmeraldCoreAccent, sun.Color, 0.25f) * (haloRing * 0.52f);
                }

                // Clamp cleanly inside finite half-float HDR range.
                var off = x * 4u;
                row[off + 0] = (Half)(float.IsFinite(color.X) ? Math.Clamp(color.X, 0f, 32f) : 0f);
                row[off + 1] = (Half)(float.IsFinite(color.Y) ? Math.Clamp(color.Y, 0f, 32f) : 0f);
                row[off + 2] = (Half)(float.IsFinite(color.Z) ? Math.Clamp(color.Z, 0f, 32f) : 0f);
                row[off + 3] = (Half)1.0f;
            }
        }

        fogUpload.Unmap(0);
    }

    private static void UploadTex2D(
        ID3D12GraphicsCommandList commandList,
        D3D12TrackedResource dst,
        ID3D12Resource upload,
        in PlacedSubresourceFootPrint footprint)
    {
        UploadTex2DSubresource(commandList, dst, 0, upload, in footprint);
    }

    private static void UploadTex2DSubresource(
        ID3D12GraphicsCommandList commandList,
        D3D12TrackedResource dst,
        uint subresource,
        ID3D12Resource upload,
        in PlacedSubresourceFootPrint footprint)
    {
        dst.Transition(commandList, ResourceStates.CopyDest);
        var dstLoc = new TextureCopyLocation(dst.Resource, subresource);
        var srcLoc = new TextureCopyLocation(upload, footprint);
        commandList.CopyTextureRegion(dstLoc, 0, 0, 0, srcLoc, null);
    }

    private static float Hash21(int x, int y)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263);
            h = (h ^ (h >> 13)) * 1274126177u;
            return (h ^ (h >> 16)) * (1.0f / 4294967296.0f);
        }
    }

    private static float ValueNoise2(float x, float y)
    {
        var ix = (int)MathF.Floor(x);
        var iy = (int)MathF.Floor(y);
        var fx = x - ix;
        var fy = y - iy;
        fx = fx * fx * (3f - 2f * fx);
        fy = fy * fy * (3f - 2f * fy);

        var a = Hash21(ix, iy);
        var b = Hash21(ix + 1, iy);
        var c = Hash21(ix, iy + 1);
        var d = Hash21(ix + 1, iy + 1);
        return (a + (b - a) * fx) + ((c + (d - c) * fx) - (a + (b - a) * fx)) * fy;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        for (var s = 0; s < _frameCount; s++)
        {
            _fogTintUploads[s]?.Dispose(); _fogTintUploads[s] = null;
            _patchHeightUploads[s]?.Dispose(); _patchHeightUploads[s] = null;
            _patchUploads[s]?.Dispose(); _patchUploads[s] = null;
            _surfaceHeightUploads[s]?.Dispose(); _surfaceHeightUploads[s] = null;
        }

        for (var m = 0; m < FogTintMipLevels; m++)
        {
            if (_fogTintMipUavs[m].IsValid) { _bindless.Free(_fogTintMipUavs[m]); _fogTintMipUavs[m] = BindlessUav.Invalid; }
            if (_fogTintMipSrvs[m].IsValid) { _bindless.Free(_fogTintMipSrvs[m]); _fogTintMipSrvs[m] = BindlessSrv.Invalid; }
        }
        if (_fogTintSrv.IsValid) { _bindless.Free(_fogTintSrv); _fogTintSrv = BindlessSrv.Invalid; }
        _fogTintTex?.Dispose();

        if (_patchHeightSrv.IsValid) { _bindless.Free(_patchHeightSrv); _patchHeightSrv = BindlessSrv.Invalid; }
        _patchHeightTex?.Dispose();

        if (_patchSrv.IsValid) { _bindless.Free(_patchSrv); _patchSrv = BindlessSrv.Invalid; }
        _patchTex?.Dispose();

        if (_surfaceHeightSrv.IsValid) { _bindless.Free(_surfaceHeightSrv); _surfaceHeightSrv = BindlessSrv.Invalid; }
        _surfaceHeightTex?.Dispose();

        _mipDownsamplePso?.Dispose();
    }

    private readonly record struct WellTermSnapshot(
        float X, float Y, float Strength, float Softening, float Inner, float Outer, float Reference);

    private readonly record struct SunStamp(float X, float Y, float Radius, Vector3 Color);

    [StructLayout(LayoutKind.Sequential)]
    private struct MipDownsampleConstants
    {
        public uint SrcSrv;
        public uint DstUav;
        public uint DstWidth;
        public uint DstHeight;
        public uint SrcMip;
    }
}
