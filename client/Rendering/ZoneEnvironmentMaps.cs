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
///   - PatchHeightTex (256x256 R16_Float): cloud bank ceiling height relative to SurfaceHeight
///   - FogTintTex (512x512 R16G16B16A16_Float, 10-level mip chain): additive lightmap from AmbientBrush +
///     every SunData.FogTintColor scaled by LightRadius, GPU-downsampled across mips 1..9 for multi-scatter LODs.
/// </summary>
public sealed unsafe class ZoneEnvironmentMaps : IDisposable
{
    public const uint HeightMapSize = 256;
    public const uint FogTintSize = 512;
    public const uint FogTintMipLevels = 10; // 512 -> 256 -> 128 -> 64 -> 32 -> 16 -> 8 -> 4 -> 2 -> 1

    // Authored material defaults from Assets/Materials/Brushes/Sector Tint.mat and Fog Tint.mat.
    private static readonly Vector3 SectorAmbientColor = new(0.18f, 0.24f, 0.68f);
    private const float SectorAmbientDepth = 0.38f;
    private const float SectorAmbientEdgeBrightness = 0.08f;
    private static readonly Vector3 MauveNebulaBaseColor = new(0.56f, 0.14f, 0.74f);

    private readonly BindlessHeap _bindless;
    private readonly FensalirDevice _fensalirDevice;
    private readonly ID3D12Device _device;
    private readonly ID3D12PipelineState _mipDownsamplePso;

    private D3D12TrackedResource _surfaceHeightTex;
    private BindlessSrv _surfaceHeightSrv = BindlessSrv.Invalid;
    private ID3D12Resource _surfaceHeightUpload;
    private PlacedSubresourceFootPrint _surfaceHeightFootprint;

    private D3D12TrackedResource _patchTex;
    private BindlessSrv _patchSrv = BindlessSrv.Invalid;
    private ID3D12Resource _patchUpload;
    private PlacedSubresourceFootPrint _patchFootprint;

    private D3D12TrackedResource _patchHeightTex;
    private BindlessSrv _patchHeightSrv = BindlessSrv.Invalid;
    private ID3D12Resource _patchHeightUpload;
    private PlacedSubresourceFootPrint _patchHeightFootprint;

    private D3D12TrackedResource _fogTintTex;
    private BindlessSrv _fogTintSrv = BindlessSrv.Invalid;
    private readonly BindlessSrv[] _fogTintMipSrvs = new BindlessSrv[FogTintMipLevels];
    private readonly BindlessUav[] _fogTintMipUavs = new BindlessUav[FogTintMipLevels];
    private ID3D12Resource _fogTintUpload;
    private PlacedSubresourceFootPrint _fogTintFootprint;

    private Zone _bakedZone;
    private Vector2 _mapCenterRh;
    private float _mapHalfExtent;
    private bool _disposed;

    public D3D12TrackedResource SurfaceHeightTex => _surfaceHeightTex;
    public D3D12TrackedResource PatchTex => _patchTex;
    public D3D12TrackedResource PatchHeightTex => _patchHeightTex;
    public D3D12TrackedResource FogTintTex => _fogTintTex;

    public BindlessSrv SurfaceHeightSrv => _surfaceHeightSrv;
    public BindlessSrv PatchSrv => _patchSrv;
    public BindlessSrv PatchHeightSrv => _patchHeightSrv;
    public BindlessSrv FogTintSrv => _fogTintSrv;

    /// <summary>Maps RH world XZ -> [0,1] UV: uv = worldPos.xz * xy + zw.</summary>
    public Vector4 GridTransform { get; private set; } = new(1f / 1000f, 1f / 1000f, 0.5f, 0.5f);

    /// <summary>RH XZ center of the baked zone maps.</summary>
    public Vector2 MapCenterRh => _mapCenterRh;

    /// <summary>Half-extent (meters) of the square baked zone maps.</summary>
    public float MapHalfExtent => _mapHalfExtent;

    /// <summary>Dominant zone nebula hue sampled from additive ambient + suns.</summary>
    public Vector3 DominantTintColor { get; private set; } = new(0.62f, 0.52f, 0.88f);

    /// <summary>Secondary sun/nebula accent hue for sky wisps and multi-sun gradients.</summary>
    public Vector3 SecondaryTintColor { get; private set; } = new(0.84f, 0.46f, 0.72f);

    public float SurfaceHeightMin { get; private set; }
    public float SurfaceHeightMax { get; private set; }
    public float PlayerSurfaceHeight { get; private set; }

    public bool IsBaked => _bakedZone != null;

    public ZoneEnvironmentMaps(FensalirDevice fensalirDevice, BindlessHeap bindless)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        _bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        _fensalirDevice = fensalirDevice;
        _device = fensalirDevice.Device;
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

            (_surfaceHeightTex, _surfaceHeightSrv, _surfaceHeightUpload, _surfaceHeightFootprint) =
                CreateUploadableTex2D(Format.R32_Float, HeightMapSize, HeightMapSize, "Aetheria.FogSurfaceHeight");

            (_patchTex, _patchSrv, _patchUpload, _patchFootprint) =
                CreateUploadableTex2D(Format.R16_Float, HeightMapSize, HeightMapSize, "Aetheria.FogPatch");

            (_patchHeightTex, _patchHeightSrv, _patchHeightUpload, _patchHeightFootprint) =
                CreateUploadableTex2D(Format.R16_Float, HeightMapSize, HeightMapSize, "Aetheria.FogPatchHeight");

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
            _fogTintUpload = _device.CreateCommittedResource(
                HeapType.Upload,
                ResourceDescription.Buffer(fogUploadBytes),
                ResourceStates.GenericRead);
            _fogTintUpload.Name = "Aetheria.FogTint.Upload";
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private (D3D12TrackedResource Tex, BindlessSrv Srv, ID3D12Resource Upload, PlacedSubresourceFootPrint Footprint)
        CreateUploadableTex2D(Format format, uint width, uint height, string name)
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
        var upload = _device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(uploadBytes),
            ResourceStates.GenericRead);
        upload.Name = name + ".Upload";
        return (tracked, srv, upload, fp);
    }

    /// <summary>
    /// Bakes all 4 zone maps and generates the 10-level GPU mip chain for <see cref="FogTintTex"/> when the zone changes.
    /// Leaves all 4 textures in <see cref="ResourceStates.Common"/> for cross-queue safety.
    /// </summary>
    public bool BakeIfDirty(ID3D12GraphicsCommandList commandList, AetheriaSession session, float lead, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(session);

        var zone = session.Zone;
        if (zone == null) return false;
        if (!force && ReferenceEquals(_bakedZone, zone)) return false;

        // Wait for in-flight frames before overwriting shared staging upload buffers on a re-bake.
        if (_bakedZone != null)
            _fensalirDevice.WaitForIdle();

        _bakedZone = zone;

        static float FiniteOr(float v, float fallback) => float.IsFinite(v) ? v : fallback;
        static float ClampFinite(float v, float min, float max, float fallback) =>
            float.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;

        // Frame map around zone center with enough margin to cover populated radius and orbiting bodies.
        var wells = zone.Wells;
        var centreX = wells != null ? FiniteOr(wells.Centre.x, 0f) : 0f;
        var centreY = wells != null ? FiniteOr(wells.Centre.y, 0f) : 0f;
        var packRadius = MathF.Max(FiniteOr(zone.Pack?.Radius ?? 2000f, 2000f), 500f);
        var populatedRadius = MathF.Max(FiniteOr(zone.PopulatedRadius, 250f), 250f);
        _mapHalfExtent = MathF.Max(packRadius * 1.15f, populatedRadius * 1.35f);
        _mapCenterRh = new Vector2(-centreX, centreY);

        var span = _mapHalfExtent * 2f;
        var invSpan = 1f / span;
        GridTransform = new Vector4(
            invSpan,
            invSpan,
            0.5f - _mapCenterRh.X * invSpan,
            0.5f - _mapCenterRh.Y * invSpan);

        // Snapshot gravity well terms at DrawAhead.Time (exact same law as GravityLowering.cs + Gravity.cginc).
        var rawTerms = wells?.Terms;
        var wellCount = rawTerms?.Count ?? 0;
        var wellTerms = new WellTermSnapshot[wellCount];
        for (var i = 0; i < wellCount; i++)
        {
            var term = rawTerms[i];
            var at = term.Node.IsSet() ? DrawAhead.Orbit(zone, term.Node, lead) : wells.Centre;
            // Preserve +Infinity on the zone's global gravity term (GravityField.Potential handles +Inf natively);
            // only replace NaN or -Infinity with 0.
            var outer = float.IsNaN(term.Outer) || float.IsNegativeInfinity(term.Outer) ? 0f : term.Outer;
            wellTerms[i] = new WellTermSnapshot(
                FiniteOr(at.x, 0f),
                FiniteOr(at.y, 0f),
                FiniteOr(term.Strength, 0f),
                FiniteOr(term.Softening, 1f),
                FiniteOr(term.Inner, 0f),
                outer,
                FiniteOr(term.Reference, 0f));
        }
        var exaggeration = FiniteOr(zone.Settings?.HeightExaggeration ?? 1f, 1f);
        if (exaggeration <= 1e-4f) exaggeration = 1f;

        // Snapshot suns for additive FogTint painting (SunObject.FogTint scaled to sun.LightRadius, tinted by FogTintColor).
        var suns = new List<SunStamp>(4);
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
            suns.Add(new SunStamp(FiniteOr(pos2.x, 0f), FiniteOr(pos2.y, 0f), radius, tintColor));
        }

        // Compute dominant/secondary tints from zone suns + authored mauve/periwinkle ambient.
        if (suns.Count > 0)
        {
            var sum = Vector3.Zero;
            for (var i = 0; i < suns.Count; i++) sum += suns[i].Color;
            DominantTintColor = Vector3.Clamp(
                Vector3.Lerp(MauveNebulaBaseColor, sum / suns.Count, 0.55f),
                new Vector3(0.25f),
                new Vector3(1.8f));
            SecondaryTintColor = suns.Count > 1
                ? Vector3.Clamp(suns[1].Color, new Vector3(0.25f), new Vector3(1.8f))
                : Vector3.Clamp(Vector3.Lerp(SectorAmbientColor, new Vector3(0.85f, 0.42f, 0.78f), 0.55f), new Vector3(0.25f), new Vector3(1.8f));
        }
        else
        {
            DominantTintColor = new Vector3(0.68f, 0.48f, 0.82f);
            SecondaryTintColor = new Vector3(0.86f, 0.44f, 0.72f);
        }

        // Bake 1..3: SurfaceHeight (R32F), Patch (R16F), PatchHeight (R16F).
        var playerRh = session.PlayerShip != null ? SimCoord.ToVector3(DrawAhead.Position(session.PlayerShip, lead)) : Vector3.Zero;
        FillHeightAndPatchMaps(wellTerms, exaggeration, populatedRadius, playerRh);
        Console.WriteLine(
            $"[ZoneEnvMaps] Baked {zone.GalaxyZone?.Name ?? "?"}: wells={wellCount}, suns={suns.Count}, " +
            $"surfH=[{SurfaceHeightMin:F1}..{SurfaceHeightMax:F1}] (playerY={playerRh.Y:F1}), " +
            $"tint=({DominantTintColor.X:F2},{DominantTintColor.Y:F2},{DominantTintColor.Z:F2}), " +
            $"sun0={(suns.Count > 0 ? $"({suns[0].Color.X:F2},{suns[0].Color.Y:F2},{suns[0].Color.Z:F2})@{suns[0].Radius:F0}" : "none")}, halfExtent={_mapHalfExtent:F0}");

        // Bake 4: FogTint mip 0 (512x512 RGBA16F) painted additively from AmbientBrush + mauve base + SunData.FogTintColor.
        FillFogTintMip0(suns, populatedRadius, new Vector2(centreX, centreY));

        // Upload all 4 maps via staging buffers.
        UploadTex2D(commandList, _surfaceHeightTex, _surfaceHeightUpload, _surfaceHeightFootprint);
        UploadTex2D(commandList, _patchTex, _patchUpload, _patchFootprint);
        UploadTex2D(commandList, _patchHeightTex, _patchHeightUpload, _patchHeightFootprint);
        UploadTex2DSubresource(commandList, _fogTintTex, 0, _fogTintUpload, _fogTintFootprint);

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

        // Restore all 4 maps to Common for cross-queue safety.
        _fogTintTex.Transition(commandList, ResourceStates.Common);
        _patchHeightTex.Transition(commandList, ResourceStates.Common);
        _patchTex.Transition(commandList, ResourceStates.Common);
        _surfaceHeightTex.Transition(commandList, ResourceStates.Common);

        return true;
    }

    private void FillHeightAndPatchMaps(WellTermSnapshot[] terms, float exaggeration, float populatedRadius, Vector3 playerRh)
    {
        void* surfPtr = null;
        void* patchPtr = null;
        void* patchHPtr = null;
        _surfaceHeightUpload.Map(0, null, &surfPtr);
        _patchUpload.Map(0, null, &patchPtr);
        _patchHeightUpload.Map(0, null, &patchHPtr);

        var surfBytes = (byte*)surfPtr;
        var patchBytes = (byte*)patchPtr;
        var patchHBytes = (byte*)patchHPtr;

        // Compute the reference potential at the player position so the visual nebula sea sits cleanly
        // relative to the ship deck plane while preserving exact analytical gravity well topology.
        var playerSimX = -playerRh.X;
        var playerSimY = playerRh.Z;
        var rawPlayerH = 0f;
        for (var i = 0; i < terms.Length; i++)
        {
            ref readonly var t = ref terms[i];
            var dx = playerSimX - t.X;
            var dy = playerSimY - t.Y;
            var r = MathF.Sqrt(dx * dx + dy * dy);
            if (r < t.Outer)
            {
                var termH = t.Strength * GravityField.Potential(t.Softening, t.Inner, t.Outer, r) - t.Reference;
                if (float.IsFinite(termH)) rawPlayerH += termH;
            }
        }
        var playerSurfaceRaw = float.IsFinite(rawPlayerH / exaggeration) ? rawPlayerH / exaggeration : 0f;
        var playerY = float.IsFinite(playerRh.Y) ? playerRh.Y : 0f;
        PlayerSurfaceHeight = 0f;

        var span = _mapHalfExtent * 2f;
        var envScale = 1f / MathF.Max(populatedRadius, 200f);
        var minH = float.MaxValue;
        var maxH = float.MinValue;

        for (uint y = 0; y < HeightMapSize; y++)
        {
            var v = (y + 0.5f) / HeightMapSize;
            var worldZ = _mapCenterRh.Y + (v - 0.5f) * span;
            var simY = worldZ;

            var surfRow = (float*)(surfBytes + (long)y * _surfaceHeightFootprint.Footprint.RowPitch);
            var patchRow = (Half*)(patchBytes + (long)y * _patchFootprint.Footprint.RowPitch);
            var patchHRow = (Half*)(patchHBytes + (long)y * _patchHeightFootprint.Footprint.RowPitch);

            for (uint x = 0; x < HeightMapSize; x++)
            {
                var u = (x + 0.5f) / HeightMapSize;
                var worldX = _mapCenterRh.X + (u - 0.5f) * span;
                var simX = -worldX;

                // Analytical potential sum matching Gravity.cginc gravityHeight(), centered on player deck datum.
                var h = 0f;
                for (var i = 0; i < terms.Length; i++)
                {
                    ref readonly var t = ref terms[i];
                    var dx = simX - t.X;
                    var dy = simY - t.Y;
                    var r = MathF.Sqrt(dx * dx + dy * dy);
                    if (r < t.Outer)
                    {
                        var termH = t.Strength * GravityField.Potential(t.Softening, t.Inner, t.Outer, r) - t.Reference;
                        if (float.IsFinite(termH)) h += termH;
                    }
                }
                // Compress extreme well-wall rise relative to player datum so distant gravity rims form
                // rolling nebula waves along the horizon instead of an opaque wall enveloping the camera.
                var deltaH = h / exaggeration - playerSurfaceRaw;
                var surfaceH = float.IsFinite(deltaH) ? Math.Clamp(deltaH * 0.14f, -45f, 10f) : 0f;
                // Keep SurfaceHeightTex in the same absolute world-Y datum as PatchHeightTex and worldPos.y,
                // dropped well below the ship plane so the billowing ridges sculpt undulating valleys and crests
                // cleanly beneath Naga-Vayu without submerging the hull or saturating flat against SafetyDistance.
                var worldSurfaceH = float.IsFinite(playerY - 62f + surfaceH) ? playerY - 62f + surfaceH : 0f;
                surfRow[x] = worldSurfaceH;
                if (worldSurfaceH < minH) minH = worldSurfaceH;
                if (worldSurfaceH > maxH) maxH = worldSurfaceH;

                // Low-frequency layered banks matching Aetheria's Sector Patch Depth layers.
                var nx = simX * envScale * 2.1f;
                var ny = simY * envScale * 2.1f;
                var n1 = ValueNoise2(nx, ny);
                var n2 = ValueNoise2(nx * 2.15f + 7.3f, ny * 2.15f - 4.1f);
                var n3 = ValueNoise2(nx * 4.4f - 2.9f, ny * 4.4f + 5.7f);
                var fbm = n1 * 0.55f + n2 * 0.30f + n3 * 0.15f;

                var distNorm = MathF.Sqrt(simX * simX + simY * simY) * envScale;
                var rimLift = Math.Clamp((distNorm - 0.25f) * 0.7f, 0f, 0.65f);
                var patchDensity = Math.Clamp(0.18f + fbm * 0.82f + rimLift, 0.04f, 1.0f);
                var rawPatchHeight = playerY - 2f + surfaceH + fbm * 14f;
                var patchHeight = float.IsFinite(rawPatchHeight) ? Math.Clamp(rawPatchHeight, -65000f, 65000f) : 0f;

                patchRow[x] = (Half)patchDensity;
                patchHRow[x] = (Half)patchHeight;
            }
        }

        SurfaceHeightMin = terms.Length > 0 ? minH : 0f;
        SurfaceHeightMax = terms.Length > 0 ? maxH : 0f;

        _surfaceHeightUpload.Unmap(0);
        _patchUpload.Unmap(0);
        _patchHeightUpload.Unmap(0);
    }

    private void FillFogTintMip0(List<SunStamp> suns, float populatedRadius, Vector2 wellCentreSim)
    {
        void* ptr = null;
        _fogTintUpload.Map(0, null, &ptr);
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

                // 1. AmbientBrush Gaussian (Sector Tint.mat periwinkle/indigo base) centered on zone.Wells.Centre.
                var ambDx = simX - wellCentreSim.X;
                var ambDy = simY - wellCentreSim.Y;
                var rNorm = MathF.Sqrt(ambDx * ambDx + ambDy * ambDy) * invPopRadius;
                var gauss = MathF.Exp(-rNorm * rNorm * kAmbient);
                var color = SectorAmbientColor * (SectorAmbientDepth * (0.20f + 0.85f * gauss));

                // 2. Subtle mauve/magenta nebula cloud wash (Fog Tint.mat).
                var swirl = ValueNoise2(simX * invPopRadius * 3.8f + 3.1f, simY * invPopRadius * 3.8f - 1.9f);
                color += MauveNebulaBaseColor * (0.08f + 0.46f * swirl * swirl);

                // 3. Additive SunObject.FogTint stamps (Blend One One): cap effective stamp radius to a fraction
                //    of the zone span so a huge LightRadius (e.g. 3700m vs 1488m halfExtent) doesn't wash out the
                //    entire lightmap into flat uniform tint; dense cores stay sharp while tendrils fade to violet/magenta.
                for (var s = 0; s < suns.Count; s++)
                {
                    var sun = suns[s];
                    var dx = simX - sun.X;
                    var dy = simY - sun.Y;
                    var d2 = dx * dx + dy * dy;
                    var effectiveR = MathF.Min(sun.Radius, MathF.Max(populatedRadius * 0.55f, 360f));
                    var r2 = effectiveR * effectiveR;
                    var falloff = MathF.Exp(-d2 / MathF.Max(r2 * 0.35f, 1f));
                    color += sun.Color * (falloff * 1.55f);
                }

                // Clamp cleanly inside finite half-float HDR range.
                var off = x * 4u;
                row[off + 0] = (Half)(float.IsFinite(color.X) ? Math.Clamp(color.X, 0f, 32f) : 0f);
                row[off + 1] = (Half)(float.IsFinite(color.Y) ? Math.Clamp(color.Y, 0f, 32f) : 0f);
                row[off + 2] = (Half)(float.IsFinite(color.Z) ? Math.Clamp(color.Z, 0f, 32f) : 0f);
                row[off + 3] = (Half)1.0f;
            }
        }

        _fogTintUpload.Unmap(0);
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

        _fogTintUpload?.Dispose();
        _patchHeightUpload?.Dispose();
        _patchUpload?.Dispose();
        _surfaceHeightUpload?.Dispose();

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
