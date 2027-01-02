/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Aetheria.Client.Session;
using Aetheria.Client.Ui;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Aetheria.Client.Rendering;

// Owns the full Fensalir v2 D3D12 pipeline for Aetheria:
//   BindlessHeap -> FrameRing -> ZoneEnvironmentMaps (4 2D maps + 10-mip FogTint)
//   -> AtmospherePass -> ShadowPass (4-split Reverse-Z PSSM)
//   -> PbrMeshPass (depth prepass + HDR PBR + Velocity MRT) -> LightClusterPass (tiled lights)
//   -> AetheriaSkyPass (Reverse-Z z==0 lavender/magenta sky + stars + sun halo)
//   -> VolumetricPass (FromNebula cloud sea) -> AmbientParticlePass (CreateStardust)
//   -> TaaPass (Halton jitter + TAA + RCAS) -> PostPass (HDR Bloom + ACES 2.0)
//   -> ThingOverlayPass (Thing 3.0 ABI v7 HUD).
public sealed class AetheriaSceneRenderer : IDisposable
{
    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public float CameraDistance { get; set; } = 24.0f;
    public float CameraHeightRatio { get; set; } = 0.34f;

    public FensalirDevice Device { get; }
    public BindlessHeap Bindless { get; private set; }
    public FrameRing FrameRing { get; private set; }
    public AetheriaAssetCache Assets { get; private set; }
    public ZoneEnvironmentMaps EnvironmentMaps { get; private set; }
    public ThingOverlayPass ThingPass { get; private set; }

    private IblResources _ibl;
    private AtmospherePass _atmospherePass;
    private AetheriaSkyPass _skyPass;
    private VolumetricPass _volumetricPass;
    private AmbientParticlePass _stardustPass;
    private ShadowPass _shadowPass;
    private PbrMeshPass _pbrPass;
    private LightClusterPass _lightClusterPass;
    private TaaPass _taaPass;
    private PostPass _postPass;

    private readonly Dictionary<Entity, Matrix4x4> _prevWorldByEntity = new();
    private readonly Dictionary<string, Matrix4x4> _prevWorldByKey = new(StringComparer.Ordinal);
    private readonly HashSet<Entity> _liveEntitiesScratch = new();
    private readonly HashSet<string> _liveKeysScratch = new(StringComparer.Ordinal);
    private readonly List<Entity> _staleEntitiesScratch = new();
    private readonly List<string> _staleKeysScratch = new();
    private readonly List<AsteroidCandidate> _asteroidCandidates = new(256);
    private readonly List<PbrMeshPass.DrawItem> _drawItems = new(256);
    private readonly List<PunctualLightGpu> _lights = new(LightClusterPass.MaxLights);
    private readonly Stopwatch _wallClock = Stopwatch.StartNew();

    private Matrix4x4 _prevViewProjUnjittered = Matrix4x4.Identity;
    private Vector2 _prevJitterNdc = Vector2.Zero;
    private Zone _lastZone;
    private bool _lastPaused;
    private bool _forceHudRefresh = true;
    private bool _hasPrevFrame;
    private ulong _frameId;
    private ulong _completedFrameId;
    private long _hudVersion;
    private long _lastHudUpdateMs = -1000;
    private bool _disposed;

    public uint LastDrawItemCount { get; private set; }
    public uint LastLightCount { get; private set; }
    public uint LastThingBatchCount => ThingPass?.LastBatchCount ?? 0u;
    public uint LastThingInstanceCount => ThingPass?.LastInstanceCount ?? 0u;

    public AetheriaSceneRenderer(
        FensalirDevice device,
        AetheriaSession session,
        uint width,
        uint height)
    {
        Device = device ?? throw new ArgumentNullException(nameof(device));
        ArgumentNullException.ThrowIfNull(session);

        Width = Math.Max(1u, width);
        Height = Math.Max(1u, height);

        try
        {
            Bindless = new BindlessHeap(device.Device);
            FrameRing = new FrameRing(device.Device);
            Assets = new AetheriaAssetCache(device, Bindless, session.ModsRoot, session.Cache);
            EnvironmentMaps = new ZoneEnvironmentMaps(device, Bindless, FrameRing.FrameCount);

            var texDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Textures");
            var irrPath = Path.Combine(texDir, "studio3_irradiance.dds");
            var pmremPath = Path.Combine(texDir, "studio3_pmrem.dds");
            _ibl = IblResources.LoadAndBake(device, Bindless, irrPath, pmremPath);

            // Space-nebula atmosphere preset (negligible Rayleigh/Mie aerial haze so Earth sky never washes out Aetheria's stars/nebula).
            var spaceAtmo = new AtmospherePreset(
                SunDir: Vector3.Normalize(new Vector3(0.42f, 0.24f, 0.88f)),
                SunIlluminance: Vector3.Zero,
                PlanetRadiusM: 6_360_000f,
                AtmosphereRadiusM: 6_460_000f,
                ObserverAltM: 80_000f,
                RayleighScattering: new Vector3(1e-9f, 1e-9f, 2e-9f),
                RayleighScaleHeightM: 8_000f,
                MieScattering: new Vector3(1e-9f, 1e-9f, 1e-9f),
                MieScaleHeightM: 1_200f,
                MieAbsorption: Vector3.Zero,
                MieG: 0.7f,
                OzoneAbsorption: Vector3.Zero,
                GroundAlbedo: Vector3.Zero);
            _atmospherePass = new AtmospherePass(device, Bindless, initialPreset: spaceAtmo, frameCount: FrameRing.FrameCount);
            _skyPass = new AetheriaSkyPass(device, Bindless, frameCount: FrameRing.FrameCount);
            _stardustPass = new AmbientParticlePass(device, Bindless, frameCount: FrameRing.FrameCount, maxParticles: 16_384);
            _shadowPass = new ShadowPass(device, Bindless, shadowMapSize: 2048, frameCount: FrameRing.FrameCount);
            CreateSizeDependentPasses(Width, Height);

            // Prewarm common assets and starting zone hulls BEFORE entering the render loop.
            Assets.PrewarmZoneAssets(session, frameId: 1);
            _lastZone = session.Zone;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreateSizeDependentPasses(uint width, uint height)
    {
        _pbrPass = new PbrMeshPass(Device, Bindless, width, height, frameCount: FrameRing.FrameCount);
        _lightClusterPass = new LightClusterPass(Device, Bindless, width, height, frameCount: FrameRing.FrameCount);
        _volumetricPass = new VolumetricPass(
            Device,
            Bindless,
            width,
            height,
            marchScale: VolumetricMarchScale.Half,
            frameCount: FrameRing.FrameCount);
        _taaPass = new TaaPass(Device, Bindless, width, height);
        _postPass = new PostPass(Device, Bindless, width, height);

        var fontPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        ThingPass = new ThingOverlayPass(
            Device,
            Bindless,
            width,
            height,
            clientName: AetheriaHudBuilder.ProviderId,
            fontPath: File.Exists(fontPath) ? fontPath : null,
            frameCount: FrameRing.FrameCount);
        ThingPass.SetThemeColors(AetheriaHudBuilder.DefaultThemeColors);
    }

    public void Resize(int width, int height)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaSceneRenderer));
        if (width <= 0 || height <= 0) return;

        var uw = (uint)width;
        var uh = (uint)height;
        if (uw == Width && uh == Height) return;

        Device.WaitForIdle();
        Device.Resize(uw, uh);

        ThingPass?.Dispose();
        ThingPass = null;
        _postPass?.Dispose();
        _postPass = null;
        _taaPass?.Dispose();
        _taaPass = null;
        _volumetricPass?.Dispose();
        _volumetricPass = null;
        _lightClusterPass?.Dispose();
        _lightClusterPass = null;
        _pbrPass?.Dispose();
        _pbrPass = null;

        Width = uw;
        Height = uh;
        _hudVersion = 0;
        _lastHudUpdateMs = -1000;
        _forceHudRefresh = true;
        _hasPrevFrame = false;
        _prevJitterNdc = Vector2.Zero;
        _prevViewProjUnjittered = Matrix4x4.Identity;

        CreateSizeDependentPasses(uw, uh);
        _taaPass.ResetHistory();
        _volumetricPass.ResetHistory();
    }

    public void RenderFrame(
        AetheriaSession session,
        float lead,
        ulong tickCount,
        float fps,
        bool paused,
        bool captureReadback = false,
        bool presentSwapchain = false,
        float dpiScale = 1.0f,
        long? wallTimeMs = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaSceneRenderer));

        var safeDpiScale = dpiScale > 0f && float.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 0.5f, 4.0f) : 1.0f;

        // Detect zone changes BEFORE starting frame command recording: reset temporal history,
        // prune stale motion vectors, trim idle cached meshes, and prewarm the new zone's hulls.
        if (!ReferenceEquals(_lastZone, session.Zone))
        {
            _lastZone = session.Zone;
            _hasPrevFrame = false;
            _prevJitterNdc = Vector2.Zero;
            _prevViewProjUnjittered = Matrix4x4.Identity;
            _prevWorldByEntity.Clear();
            _prevWorldByKey.Clear();
            _taaPass?.ResetHistory();
            _volumetricPass?.ResetHistory();
            Assets.TrimUnused(_frameId + 1, _completedFrameId);
            Assets.PrewarmZoneAssets(session, _frameId + 1);
            _forceHudRefresh = true;
        }

        // Drain deferred GPU disposals and upload any ready background-decoded GLBs / procedural hulls BEFORE FrameRing.BeginFrame().
        Assets.ServiceUploadsAndRetirements(_frameId + 1, _completedFrameId);

        _frameId++;
        var slot = FrameRing.BeginFrame();
        var ringDone = FrameRing.CompletedFrameId;
        var safeCompleted = _frameId > 0 ? Math.Min(ringDone, _frameId - 1) : 0UL;
        if (safeCompleted > _completedFrameId)
            _completedFrameId = safeCompleted;

        // Gather live scene entities + lights (read-only from DrawAhead / SimCoord; zero sync uploads mid-frame).
        BuildDrawItemsAndLights(
            session,
            lead,
            out var playerPos,
            out var sunDir,
            out var sunColor,
            out var secondarySunDir,
            out var secondarySunColor,
            out var fillLightIndex);

        // Heroic chase camera framing the player ship clearly above the billowing nebula sea with the luminous sky horizon visible.
        var clampedDist = Math.Clamp(CameraDistance, 14f, 160f);
        var target = playerPos + new Vector3(0f, 1.2f, 0f);
        var camPos = target + new Vector3(-clampedDist * 0.34f, clampedDist * CameraHeightRatio, -clampedDist * 0.87f);
        var up = Vector3.UnitY;
        var aspect = (float)Width / Height;
        const float fovY = MathF.PI / 3.4f;
        const float nearPlane = 0.5f;
        const float farPlane = 1800.0f;

        var view = Matrix4x4.CreateLookAt(camPos, target, up);
        var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(fovY, aspect, nearPlane, farPlane);
        var viewProjUnjittered = view * projUnjittered;
        Matrix4x4.Invert(viewProjUnjittered, out var invViewProjUnjittered);

        var jitterPx = TaaPass.GetJitterPixels((int)(_frameId - 1));
        var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, Width, Height);
        var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, Width, Height);
        var viewProjJittered = view * projJittered;

        var prevVp = _hasPrevFrame ? _prevViewProjUnjittered : viewProjUnjittered;
        var prevJitter = _hasPrevFrame ? _prevJitterNdc : jitterNdc;

        Matrix4x4.Invert(projUnjittered, out var invProj);

        // Refresh Thing 3.0 HUD surface on monotonic wall-clock 10 Hz cadence, and immediately on discrete state edges.
        var nowMs = wallTimeMs ?? _wallClock.ElapsedMilliseconds;
        var stateEdge = _forceHudRefresh || paused != _lastPaused;
        if (_hudVersion == 0 || stateEdge || (nowMs - _lastHudUpdateMs) >= 100)
        {
            _hudVersion++;
            _lastHudUpdateMs = nowMs;
            _lastPaused = paused;
            _forceHudRefresh = false;
            var payload = AetheriaHudBuilder.BuildHudSurface(
                session, _hudVersion, fps, tickCount, paused, Width / safeDpiScale, Height / safeDpiScale);
            ThingPass.AdmitAndShowSurface(
                AetheriaHudBuilder.ProviderId,
                AetheriaHudBuilder.SurfaceKey,
                payload);
        }

        // Simulation-driven clock kept in double precision for FlowField's modulo-1 fold (freezes cleanly when paused).
        var drawnTimeD = session.Zone != null ? DrawAhead.Time(session.Zone, lead) : 0.0;
        var drawnTime = (float)drawnTimeD;

        using var cmd = Device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            slot.DirectAllocator);
        cmd.Name = $"Aetheria.Frame[{_frameId}]";

        // 0. Bake 2D zone maps (SurfaceHeight, Patch, PatchHeight, 10-mip FogTint) + Atmosphere LUTs when dirty.
        if (EnvironmentMaps.BakeIfDirty(cmd, slot.Index, session, lead) && fillLightIndex >= 0 && fillLightIndex < _lights.Count)
        {
            var fill = _lights[fillLightIndex];
            fill.Color = Vector3.Lerp(new Vector3(0.75f, 0.88f, 1.0f), EnvironmentMaps.DominantTintColor, 0.35f);
            _lights[fillLightIndex] = fill;
        }
        _atmospherePass.SetSunDirection(sunDir);
        _atmospherePass.RecordComputeIfDirty(cmd, slot.Index);

        // 1. 4-split Reverse-Z PSSM directional starlight shadow pass.
        var shadowDataSrv = _shadowPass.Record(
            cmd,
            slot.Index,
            camPos,
            target,
            up,
            fovY,
            aspect,
            nearPlane,
            shadowFarPlane: 220f,
            directionToSun: sunDir,
            sunColor: sunColor,
            sunIntensity: 3.4f,
            iblIntensity: 0.78f,
            drawItems: _drawItems);

        // 2. Reverse-Z depth prepass (for tiled light culling + early-Z).
        _pbrPass.RecordDepthPrepass(
            cmd,
            slot.Index,
            viewProjJittered,
            _drawItems,
            transitionForComputeRead: true);

        // 3. Tiled dynamic point light culling (engine plumes, projectiles, beacons).
        Bindless.Bind(cmd);
        cmd.SetComputeRootSignature(Bindless.RootSignature);
        var lightSpan = CollectionsMarshal.AsSpan(_lights);
        _lightClusterPass.RecordCompute(
            cmd,
            slot.Index,
            _pbrPass.DepthSrv,
            view,
            invProj,
            lightSpan);
        _lightClusterPass.TileHeaderBuffer.Transition(cmd, ResourceStates.PixelShaderResource);
        _lightClusterPass.TileIndicesBuffer.Transition(cmd, ResourceStates.PixelShaderResource);

        // 4. Main HDR PBR + Velocity MRT pass (subtle violet-indigo fallback clear; sky pass covers z == 0).
        //    G2: Bind Aetheria's 10-mip FogTint lightmap so hulls catch near low-mip nebula bounce from below
        //    and high-mip skylight from above. Construct ZoneLightmapParams directly to match
        //    ZoneEnvironmentMaps.GridTransform exactly (uv = (worldPos.xz - (center - halfExtent)) / span).
        var env = session.Settings?.DefaultEnvironment;
        var lighting = env?.Lighting;
        var mapSpan = EnvironmentMaps.MapHalfExtent * 2f;
        var zoneLightmap = (EnvironmentMaps.FogTintSrv.IsValid && mapSpan > 1e-3f)
            ? new ZoneLightmapParams(
                EnvironmentMaps.FogTintSrv,
                EnvironmentMaps.MapCenterRh - new Vector2(EnvironmentMaps.MapHalfExtent),
                new Vector2(mapSpan, mapSpan),
                LodLow: lighting?.DynamicLodLow ?? 2.0f,
                LodHigh: lighting?.DynamicLodHigh ?? 7.0f,
                SkyBoost: lighting?.DynamicSkyBoost ?? 2.0f,
                Intensity: lighting != null && lighting.DynamicIntensity > 0f ? lighting.DynamicIntensity : 0.5f)
            : (ZoneLightmapParams?)null;

        var clearSpace = new Color4(0.10f, 0.08f, 0.18f, 1.0f);
        EnvironmentMaps.FogTintTex.Transition(cmd, ResourceStates.PixelShaderResource);
        _pbrPass.Record(
            cmd,
            slot.Index,
            viewProjUnjittered,
            camPos,
            _drawItems,
            clearSpace,
            ibl: _ibl,
            shadowDataSrv: shadowDataSrv,
            usedDepthPrepass: true,
            lightBufferSrv: _lightClusterPass.GetLightBufferSrv(slot.Index),
            tileLightHeaderSrv: _lightClusterPass.TileHeaderSrv,
            tileLightIndicesSrv: _lightClusterPass.TileIndicesSrv,
            tileCountX: _lightClusterPass.TileCountX,
            lightCount: (uint)_lights.Count,
            prevViewProj: prevVp,
            viewProjJittered: viewProjJittered,
            jitterNdc: jitterNdc,
            prevJitterNdc: prevJitter,
            zoneLightmap: zoneLightmap);

        // 5. Aetheria deep violet-magenta luminous sky dome + subtle stars + glowing sun halo at Reverse-Z z == 0.
        var skyHorizon = Vector3.Lerp(new Vector3(0.46f, 0.12f, 0.50f), EnvironmentMaps.DominantTintColor, 0.25f);
        var skyMid = new Vector3(0.14f, 0.045f, 0.30f);
        var skyZenith = new Vector3(0.022f, 0.012f, 0.085f);
        _skyPass.Record(
            cmd,
            slot.Index,
            _pbrPass,
            invViewProjUnjittered,
            sunDir0: sunDir,
            sunColor0: sunColor,
            horizonTint: skyHorizon,
            midSkyTint: skyMid,
            zenithTint: skyZenith,
            timeSeconds: drawnTime,
            sunDir1: secondarySunDir,
            sunColor1: secondarySunColor,
            sunIntensity0: 1.75f,
            sunIntensity1: 0.95f,
            starIntensity: 1.85f,
            exposure: 0.88f);

        // 6. Volumetric nebula cloud sea driven by ZoneEnvironment (from GameData/Aetheria.cc) + ZoneEnvironmentMaps
        //    using Fensalir G1 (negative TintLodExponent + emissive ambient), G3 (zFar=1800m quadratic 32-step march),
        //    and G4 (dual-phase flow pos.y displacement).
        var neb = env?.Nebula;
        var noise = env?.Noise;
        var flow = session.Settings?.PlanetSettings?.Flow;
        var frameCameraSrv = _pbrPass.GetFrameCameraSrv(slot.Index);
        var flowScroll = flow != null ? FlowField.Scroll(flow, drawnTimeD) : new CultMath.float2(0f, 0f);
        var flowCycle = flow != null ? FlowField.Cycle(drawnTimeD, flow.Period) : 0f;

        if (_frameId == 1)
        {
            Console.WriteLine(
                $"[Aetheria] Frame1 cam=({camPos.X:F1},{camPos.Y:F1},{camPos.Z:F1}) target=({target.X:F1},{target.Y:F1},{target.Z:F1}) " +
                $"sunDir=({sunDir.X:F2},{sunDir.Y:F2},{sunDir.Z:F2}) player='{session.PlayerShip?.HullData?.Name}'");
            Console.WriteLine(
                $"[Aetheria] Env.Nebula fill={neb?.FillDensity:E2} fillDist={neb?.FillDistance:F1} fillExp={neb?.FillExponent:F2} fillOff={neb?.FillOffset:F1} " +
                $"patch={neb?.PatchDensity:F3} floorOff={neb?.FloorOffset:F1} floorBlend={neb?.FloorBlend:F1} patchBlend={neb?.PatchBlend:F1} " +
                $"lum={neb?.Luminance:F3} ext={neb?.Extinction:F3} tintLodExp={neb?.TintLodExponent:F3} safeDist={neb?.SafetyDistance:F1}");
            Console.WriteLine(
                $"[Aetheria] Env.Noise scale={noise?.Scale:F2} amp={noise?.Amplitude:F2} exp={noise?.Exponent:F3} speed={noise?.Speed:F5} slopeExp={noise?.SlopeExponent:F3} | " +
                $"Flow scale={flow?.GlobalScale:F1} amp={flow?.GlobalAmplitude:F2} scroll={flow?.GlobalScrollSpeed:F4} period={flow?.Period:F1}");
            Console.WriteLine(
                $"[Aetheria] Env.Lighting lodLow={lighting?.DynamicLodLow:F2} lodHigh={lighting?.DynamicLodHigh:F2} skyBoost={lighting?.DynamicSkyBoost:F2} intensity={lighting?.DynamicIntensity:F3}");
        }

        // Use EnvironmentMaps.ReferenceWorldY as the single vertical datum owner shared with SurfaceHeightTex & PatchHeightTex.
        var refSurfaceBaseY = EnvironmentMaps.ReferenceWorldY - 92f;
        var heightFog = HeightFogParamsGpu.FromNebula(
            fillDensity: neb?.FillDensity ?? 1e-9f,
            fillDistance: neb?.FillDistance ?? 120f,
            fillExponent: neb?.FillExponent ?? 5f,
            fillOffset: neb?.FillOffset ?? 70f,
            patchDensity: neb?.PatchDensity ?? 0.35f,
            floorOffset: neb?.FloorOffset ?? -20f,
            floorBlend: MathF.Max((neb?.FloorBlend ?? 10f) * 1.4f, 1e-3f),
            patchBlend: MathF.Max(neb?.PatchBlend ?? 25f, 1e-3f),
            // Under HEIGHT_FOG_FLAG_NEBULA_EMISSIVE, converged HDR color is tint * luminance / extinction.
            // Keep real Aetheria.cc TintLodExponent (-0.45) so dense cores sample low-mip emerald/warm tints
            // while wispy outer tendrils sample high-mip violet-magenta washes.
            luminance: (neb?.Luminance ?? 1.0f) * 0.52f,
            extinction: MathF.Max((neb?.Extinction ?? 0.5f) * 1.35f, 0.45f),
            tintLodExponent: neb?.TintLodExponent ?? -0.45f,
            // Bound displacement height fade at 92m above floorH (~refY - 20m) so rolling ridges sculpt cleanly
            // beneath the ship and camera without ever submerging either in fog soup.
            safetyDistance: 92f,
            baseY: refSurfaceBaseY,
            heightFalloff: 0.14f,
            maxDistance: farPlane,
            albedo: Vector3.One,
            phaseG: 0.52f,
            noiseScale: MathF.Max(noise?.Scale ?? 414.2167f, 520f),
            noiseExponent: noise?.Exponent ?? -0.25f,
            noiseAmplitude: noise?.Amplitude ?? -36.17f,
            noiseSlopeExponent: noise?.SlopeExponent ?? 0.15f,
            noiseTime: drawnTime,
            flowCycle: flowCycle,
            flowPeriod: flow?.Period ?? 8f,
            flowScale: MathF.Max(flow?.GlobalScale ?? 512.0f, 250.0f),
            flowAmplitude: flow?.GlobalAmplitude ?? 15.0f,
            flowScroll: flowScroll.x,
            gridTransform: EnvironmentMaps.GridTransform,
            surfaceHeightSrv: EnvironmentMaps.SurfaceHeightSrv.Index,
            patchSrv: EnvironmentMaps.PatchSrv.Index,
            patchHeightSrv: EnvironmentMaps.PatchHeightSrv.Index,
            tintSrv: EnvironmentMaps.FogTintSrv.Index,
            flags: (uint)(HeightFogFlags.NebulaEmissive | HeightFogFlags.FlowDisplaceY),
            flowScrollY: flowScroll.y,
            noiseSpeed: noise?.Speed ?? 0.0025f,
            nebulaSunScatterScale: 0f);

        _pbrPass.DepthTarget.Transition(cmd, ResourceStates.NonPixelShaderResource);
        EnvironmentMaps.SurfaceHeightTex.Transition(cmd, ResourceStates.NonPixelShaderResource);
        EnvironmentMaps.PatchTex.Transition(cmd, ResourceStates.NonPixelShaderResource);
        EnvironmentMaps.PatchHeightTex.Transition(cmd, ResourceStates.NonPixelShaderResource);
        EnvironmentMaps.FogTintTex.Transition(cmd, ResourceStates.NonPixelShaderResource);

        _volumetricPass.RecordAsyncCompute(
            cmd,
            slot.Index,
            frameCameraSrv,
            _pbrPass.DepthSrv,
            _atmospherePass,
            heightFog,
            CloudParamsGpu.None,
            emitters: ReadOnlySpan<VolumetricEmitterGpu>.Empty,
            sunDir: sunDir,
            sunIntensity: 2.6f,
            sunColor: sunColor,
            frameIndex: (uint)(_frameId - 1),
            timeSeconds: drawnTime,
            cameraPos: camPos,
            zFar: farPlane);

        EnvironmentMaps.FogTintTex.Transition(cmd, ResourceStates.Common);
        EnvironmentMaps.PatchHeightTex.Transition(cmd, ResourceStates.Common);
        EnvironmentMaps.PatchTex.Transition(cmd, ResourceStates.Common);
        EnvironmentMaps.SurfaceHeightTex.Transition(cmd, ResourceStates.Common);

        _volumetricPass.RecordResolve(cmd, slot.Index, frameCameraSrv, _pbrPass);

        // 7. Foreground Aetheria stardust motes tinted by zone multi-sun nebula hue (paused with DrawAhead.Time).
        var stardust = AmbientParticleParamsGpu.CreateStardust(
            cameraPos: camPos,
            timeSeconds: drawnTime,
            intensity: 0.90f,
            span: 56,
            layers: 3,
            spacing: 1.6f);
        stardust.Tint = Vector3.Lerp(new Vector3(0.86f, 0.78f, 1.35f), EnvironmentMaps.DominantTintColor * 1.45f, 0.55f);
        stardust.FloorHeight = playerPos.Y - 12f;
        stardust.CeilingHeight = playerPos.Y + 26f;
        stardust.MinSize = 0.045f;
        stardust.MaxSize = 0.13f;

        _stardustPass.RecordCompute(cmd, slot.Index, in stardust);
        _stardustPass.RecordDraw(cmd, slot.Index, frameCameraSrv, _pbrPass);

        // 8. TAA + RCAS resolve.
        _taaPass.Record(
            cmd,
            frameCameraSrv,
            _pbrPass.HdrColor,
            _pbrPass.HdrColorSrv,
            _pbrPass.DepthTarget,
            _pbrPass.DepthSrv,
            _pbrPass.VelocityTarget,
            _pbrPass.VelocitySrv,
            (uint)(_frameId - 1));

        // 9. HDR Bloom + ACES 2.0 tonemap -> B8G8R8A8_UNorm backbuffer.
        var useSwapchainBarriers = presentSwapchain || !Device.IsHeadless;
        var backBuffer = useSwapchainBarriers ? Device.GetCurrentRenderTargetResource() : null;
        if (backBuffer is not null)
            TransitionPresentToRenderTarget(cmd, backBuffer);

        var rtv = Device.GetCurrentRtv();
        _postPass.Record(
            cmd,
            _taaPass.OutputHdr,
            _taaPass.OutputSrv,
            rtv,
            exposure: 1.05f,
            bloomIntensity: 0.30f);

        // 10. Thing 3.0 ABI v7 tactical HUD overlay (per-monitor DPI scaled).
        ThingPass.StepCompileAndRecord(
            cmd,
            slot.Index,
            nowMs: nowMs,
            frameId: _frameId,
            completedFrameId: _completedFrameId,
            dstRtv: rtv,
            scale: safeDpiScale);

        if (backBuffer is not null)
            TransitionRenderTargetToPresent(cmd, backBuffer);

        if (captureReadback)
            Device.RecordCopyHeadlessToReadback(cmd);

        cmd.Close();
        Device.DirectQueue.ExecuteCommandList(cmd);

        if (presentSwapchain)
            Device.Present(1);

        FrameRing.EndFrame(Device.DirectQueue);

        _prevViewProjUnjittered = viewProjUnjittered;
        _prevJitterNdc = jitterNdc;
        _hasPrevFrame = true;

        LastDrawItemCount = (uint)_drawItems.Count;
        LastLightCount = (uint)_lights.Count;
    }

    private void BuildDrawItemsAndLights(
        AetheriaSession session,
        float lead,
        out Vector3 playerPos,
        out Vector3 sunDir,
        out Vector3 sunColor,
        out Vector3? secondarySunDir,
        out Vector3? secondarySunColor,
        out int fillLightIndex)
    {
        _drawItems.Clear();
        _lights.Clear();
        fillLightIndex = -1;

        var zone = session.Zone;
        var player = session.PlayerShip;
        playerPos = player != null ? SimCoord.ToVector3(DrawAhead.Position(player, lead)) : Vector3.Zero;

        // Default heroic rim-sun slightly above the horizon ahead of the player camera.
        sunDir = Vector3.Normalize(new Vector3(0.06f, 0.13f, 0.99f));
        sunColor = new Vector3(1.0f, 0.86f, 0.72f);
        secondarySunDir = null;
        secondarySunColor = null;

        if (zone == null) return;

        var cellSize = session.Settings?.GameplaySettings?.SchematicCellSize ?? 1.0f;
        if (cellSize <= 0.01f) cellSize = 1.0f;

        // Track live entities and world keys to prune stale PrevWorld entries unconditionally.
        _liveEntitiesScratch.Clear();
        _liveKeysScratch.Clear();

        foreach (var entity in zone.Entities)
        {
            if (entity == null) continue;

            var pos = DrawAhead.Position(entity, lead);
            Matrix4x4 world;
            if (entity is Ship ship)
                world = SimCoord.ToWorldMatrix(pos, DrawAhead.Rotation(ship, lead));
            else
                world = SimCoord.ToWorldMatrix(pos, entity.Direction);

            if (!SimCoord.IsFinite(world)) continue;
            _liveEntitiesScratch.Add(entity);

            var fwdRh = new Vector3(world.M31, world.M32, world.M33);

            var mesh = Assets.GetMeshForEntity(entity, _frameId, allowSyncUpload: false, out var isRealGlb);
            if (isRealGlb)
            {
                var desiredRadius = entity.HullData != null
                    ? Math.Clamp(entity.HullData.Reach(cellSize) * 0.65f, 3.0f, 22.0f)
                    : 5.0f;
                var scale = desiredRadius / MathF.Max(mesh.BoundingRadius, 0.001f);
                world =
                    Matrix4x4.CreateTranslation(-mesh.Center) *
                    Matrix4x4.CreateScale(scale) *
                    world;
            }

            if (_frameId == 1 && ReferenceEquals(entity, player))
            {
                Console.WriteLine(
                    $"[Aetheria] PlayerMesh name='{mesh.Name}' isRealGlb={isRealGlb} subMeshes={mesh.SubMeshes.Count} " +
                    $"bounds=({mesh.BoundsMin.X:F2},{mesh.BoundsMin.Y:F2},{mesh.BoundsMin.Z:F2})..({mesh.BoundsMax.X:F2},{mesh.BoundsMax.Y:F2},{mesh.BoundsMax.Z:F2})");
            }

            var prevWorld = _prevWorldByEntity.TryGetValue(entity, out var prev) ? prev : world;
            _prevWorldByEntity[entity] = world;

            _drawItems.Add(new PbrMeshPass.DrawItem(mesh, world, prevWorld));

            if (_lights.Count < LightClusterPass.MaxLights)
            {
                var wp = SimCoord.ToVector3(pos);
                if (Vector3.DistanceSquared(wp, playerPos) < 220f * 220f)
                {
                    if (entity is Ship)
                    {
                        var stern = wp - fwdRh * 4.0f;
                        _lights.Add(PunctualLightGpu.CreatePoint(stern, 22f, new Vector3(0.32f, 0.78f, 1.0f), 14f));
                    }
                    else if (entity is OrbitalEntity)
                    {
                        _lights.Add(PunctualLightGpu.CreatePoint(wp + new Vector3(0f, 4f, 0f), 45f, AetheriaAssetCache.GetFactionColor(entity.Faction), 24f));
                    }
                }
            }
        }

        _staleEntitiesScratch.Clear();
        foreach (var e in _prevWorldByEntity.Keys)
        {
            if (!_liveEntitiesScratch.Contains(e))
                _staleEntitiesScratch.Add(e);
        }
        foreach (var e in _staleEntitiesScratch)
            _prevWorldByEntity.Remove(e);

        Matrix4x4 TrackWorld(string key, Matrix4x4 world)
        {
            _liveKeysScratch.Add(key);
            var prev = _prevWorldByKey.TryGetValue(key, out var p) ? p : world;
            _prevWorldByKey[key] = world;
            return prev;
        }

        // Asteroid belts & orbiting bodies (distance-prioritized nearest-120 culling, scaled via DrawAhead.RockScale).
        var drawnTime = DrawAhead.Time(zone, lead);
        var asteroidMesh = Assets.AsteroidMesh;
        var asteroidMeshRadius = MathF.Max(asteroidMesh.BoundingRadius, 0.001f);
        var sunFoundCount = 0;

        foreach (var (key, body) in zone.Planets)
        {
            if (body is AsteroidBeltData beltData && zone.AsteroidBelts.TryGetValue(key, out _))
            {
                var count = beltData.Asteroids?.Length ?? 0;
                _asteroidCandidates.Clear();
                for (var i = 0; i < count; i++)
                {
                    var pose = zone.ChunkPose(key, i, drawnTime);
                    if (pose.w <= 0f || !float.IsFinite(pose.w)) continue;
                    var wPos = DrawAhead.ChunkAt(zone, session.Settings.GameplaySettings, pose, lead);
                    var wp = SimCoord.ToVector3(wPos);
                    var distSq = Vector3.DistanceSquared(wp, playerPos);
                    if (distSq > 260f * 260f) continue;
                    _asteroidCandidates.Add(new AsteroidCandidate(i, distSq, wp, pose.w));
                }

                _asteroidCandidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
                var drawCount = Math.Min(_asteroidCandidates.Count, 120);
                for (var idx = 0; idx < drawCount; idx++)
                {
                    var c = _asteroidCandidates[idx];
                    var s = DrawAhead.RockScale(c.GameplayRadius, asteroidMeshRadius);
                    var m = Matrix4x4.CreateScale(s) * Matrix4x4.CreateTranslation(c.WorldPos);
                    var prev = TrackWorld($"ast:{key.Value}:{c.Index}", m);
                    _drawItems.Add(new PbrMeshPass.DrawItem(asteroidMesh, m, prev));
                }
            }
            else if (body.Orbit.IsSet())
            {
                var pos2 = DrawAhead.Orbit(zone, body.Orbit.Key, lead);
                if (body is SunData sd)
                {
                    var sp = SimCoord.ToVector3(pos2, -40f);
                    var planar = new Vector2(sp.X - playerPos.X, sp.Z - playerPos.Z);
                    // Derive sun direction from planar orbit offset with horizon elevation so ships deep in a central
                    // gravity well still get raking sunlight and a visible horizon corona instead of straight zenith (0,1,0).
                    var dir = planar.LengthSquared() > 25f
                        ? Vector3.Normalize(new Vector3(planar.X, planar.Length() * 0.22f, planar.Y))
                        : sunDir;

                    var sColor = (sd.FogTintColor.x > 0.01f || sd.FogTintColor.y > 0.01f || sd.FogTintColor.z > 0.01f)
                        ? Vector3.Clamp(new Vector3(sd.FogTintColor.x, sd.FogTintColor.y, sd.FogTintColor.z), new Vector3(0.35f), new Vector3(1.4f))
                        : ((sd.LightColor.x > 0f || sd.LightColor.y > 0f || sd.LightColor.z > 0f)
                            ? Vector3.Clamp(new Vector3(sd.LightColor.x, sd.LightColor.y, sd.LightColor.z), new Vector3(0.4f), Vector3.One)
                            : sunColor);

                    if (sunFoundCount == 0)
                    {
                        sunDir = dir;
                        sunColor = sColor;
                    }
                    else if (sunFoundCount == 1)
                    {
                        secondarySunDir = dir;
                        secondarySunColor = sColor;
                    }
                    sunFoundCount++;

                    var r = Math.Clamp(MathF.Max(18f, sd.BodyRadiusMultiplier * 28f), 18f, 80f);
                    var m = Matrix4x4.CreateScale(r) * Matrix4x4.CreateTranslation(sp);
                    var prev = TrackWorld($"sun:{key.Value}", m);
                    _drawItems.Add(new PbrMeshPass.DrawItem(Assets.SunMesh, m, prev));
                }
                else
                {
                    var r = Math.Clamp(MathF.Max(8f, body.BodyRadiusMultiplier * 14f), 8f, 45f);
                    var m = Matrix4x4.CreateScale(r) * Matrix4x4.CreateTranslation(SimCoord.ToVector3(pos2, -32f));
                    var prev = TrackWorld($"planet:{key.Value}", m);
                    _drawItems.Add(new PbrMeshPass.DrawItem(Assets.PlanetMesh, m, prev));
                }
            }
        }

        // Mines.
        foreach (var mine in zone.Mines)
        {
            var p = DrawAhead.Position(mine.Body, lead);
            var y = DrawAhead.FloaterHeight(zone, session.Settings.GameplaySettings, p, lead);
            var wp = SimCoord.ToVector3(p, y);
            if (Vector3.DistanceSquared(wp, playerPos) > 220f * 220f) continue;
            var m = Matrix4x4.CreateTranslation(wp);
            var prev = TrackWorld($"mine:{mine.Id.Value}", m);
            _drawItems.Add(new PbrMeshPass.DrawItem(Assets.MineMesh, m, prev));
            if (_lights.Count < LightClusterPass.MaxLights)
                _lights.Add(PunctualLightGpu.CreatePoint(wp, 10f, new Vector3(1.0f, 0.25f, 0.12f), 8f));
        }

        _staleKeysScratch.Clear();
        foreach (var k in _prevWorldByKey.Keys)
        {
            if (!_liveKeysScratch.Contains(k))
                _staleKeysScratch.Add(k);
        }
        foreach (var k in _staleKeysScratch)
            _prevWorldByKey.Remove(k);

        if (_lights.Count < LightClusterPass.MaxLights)
        {
            fillLightIndex = _lights.Count;
            _lights.Add(PunctualLightGpu.CreatePoint(playerPos + new Vector3(4f, 6f, -5f), 42f, Vector3.Lerp(new Vector3(0.75f, 0.88f, 1.0f), EnvironmentMaps.DominantTintColor, 0.35f), 18f));
        }
    }

    public static void TransitionPresentToRenderTarget(ID3D12GraphicsCommandList commandList, ID3D12Resource backBuffer)
    {
        commandList.ResourceBarrier(ResourceBarrier.BarrierTransition(
            backBuffer, ResourceStates.Present, ResourceStates.RenderTarget));
    }

    public static void TransitionRenderTargetToPresent(ID3D12GraphicsCommandList commandList, ID3D12Resource backBuffer)
    {
        commandList.ResourceBarrier(ResourceBarrier.BarrierTransition(
            backBuffer, ResourceStates.RenderTarget, ResourceStates.Present));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Device?.WaitForIdle(); } catch { /* ignore on shutdown */ }

        ThingPass?.Dispose();
        ThingPass = null;
        _postPass?.Dispose();
        _postPass = null;
        _taaPass?.Dispose();
        _taaPass = null;
        _volumetricPass?.Dispose();
        _volumetricPass = null;
        _lightClusterPass?.Dispose();
        _lightClusterPass = null;
        _pbrPass?.Dispose();
        _pbrPass = null;
        _shadowPass?.Dispose();
        _shadowPass = null;
        _stardustPass?.Dispose();
        _stardustPass = null;
        _skyPass?.Dispose();
        _skyPass = null;
        _atmospherePass?.Dispose();
        _atmospherePass = null;
        _ibl?.Dispose();
        _ibl = null;
        EnvironmentMaps?.Dispose();
        EnvironmentMaps = null;
        Assets?.Dispose();
        Assets = null;
        FrameRing?.Dispose();
        FrameRing = null;
        Bindless?.Dispose();
        Bindless = null;
    }

    private readonly record struct AsteroidCandidate(int Index, float DistSq, Vector3 WorldPos, float GameplayRadius);
}
