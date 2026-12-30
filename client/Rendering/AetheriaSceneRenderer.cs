/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using Aetheria.Client.Session;
using Aetheria.Client.Ui;
using Fensalir.D3D12;
using Fensalir.D3D12.Thing;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Aetheria.Client.Rendering;

// Owns the full Fensalir v2 D3D12 pipeline for Aetheria:
//   BindlessHeap -> FrameRing -> IblResources -> ShadowPass (4-split Reverse-Z PSSM)
//   -> PbrMeshPass (depth prepass + HDR PBR + Velocity MRT) -> LightClusterPass (tiled engine/beacon lights)
//   -> TaaPass (Halton jitter + TAA + RCAS) -> PostPass (HDR Bloom + ACES 2.0)
//   -> ThingOverlayPass (Thing 2.1 GPU ABI v2 HUD).
public sealed class AetheriaSceneRenderer : IDisposable
{
    public uint Width { get; }
    public uint Height { get; }
    public float CameraDistance { get; set; } = 32.0f;
    public float CameraHeightRatio { get; set; } = 0.62f;

    public FensalirDevice Device { get; }
    public BindlessHeap Bindless { get; }
    public FrameRing FrameRing { get; }
    public AetheriaAssetCache Assets { get; }
    public ThingOverlayPass ThingPass { get; }

    private readonly IblResources _ibl;
    private readonly ShadowPass _shadowPass;
    private readonly PbrMeshPass _pbrPass;
    private readonly LightClusterPass _lightClusterPass;
    private readonly TaaPass _taaPass;
    private readonly PostPass _postPass;

    private readonly Dictionary<Entity, Matrix4x4> _prevWorldByEntity = new();
    private readonly List<PbrMeshPass.DrawItem> _drawItems = new(256);
    private readonly List<PunctualLightGpu> _lights = new(LightClusterPass.MaxLights);

    private Matrix4x4 _prevViewProjUnjittered = Matrix4x4.Identity;
    private Vector2 _prevJitterNdc = Vector2.Zero;
    private bool _hasPrevFrame;
    private ulong _frameId;
    private ulong _completedFrameId;
    private long _hudVersion;
    private long _lastHudUpdateMs = -1000;
    private bool _disposed;

    public uint LastDrawItemCount { get; private set; }
    public uint LastLightCount { get; private set; }
    public uint LastThingBatchCount => ThingPass.LastBatchCount;
    public uint LastThingInstanceCount => ThingPass.LastInstanceCount;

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

        Bindless = new BindlessHeap(device.Device);
        FrameRing = new FrameRing(device.Device);
        Assets = new AetheriaAssetCache(device, Bindless, session.ModsRoot, session.Cache);

        var texDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Textures");
        var irrPath = Path.Combine(texDir, "studio3_irradiance.dds");
        var pmremPath = Path.Combine(texDir, "studio3_pmrem.dds");
        _ibl = IblResources.LoadAndBake(device, Bindless, irrPath, pmremPath);

        _shadowPass = new ShadowPass(device, Bindless, shadowMapSize: 2048, frameCount: FrameRing.FrameCount);
        _pbrPass = new PbrMeshPass(device, Bindless, Width, Height, frameCount: FrameRing.FrameCount);
        _lightClusterPass = new LightClusterPass(device, Bindless, Width, Height, frameCount: FrameRing.FrameCount);
        _taaPass = new TaaPass(device, Bindless, Width, Height);
        _postPass = new PostPass(device, Bindless, Width, Height);

        var fontPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", "UbuntuSans[wdth,wght].ttf");
        ThingPass = new ThingOverlayPass(
            device,
            Bindless,
            Width,
            Height,
            clientName: AetheriaHudBuilder.ProviderId,
            fontPath: File.Exists(fontPath) ? fontPath : null,
            frameCount: FrameRing.FrameCount);

        ThingPass.SetThemeColors(AetheriaHudBuilder.DefaultThemeColors);
    }

    public void RenderFrame(
        AetheriaSession session,
        float lead,
        ulong tickCount,
        float fps,
        bool paused,
        bool captureReadback = false,
        bool presentSwapchain = false)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaSceneRenderer));

        _frameId++;
        var slot = FrameRing.BeginFrame();
        var ringDone = FrameRing.CompletedFrameId;
        if (ringDone > _completedFrameId && ringDone < _frameId)
            _completedFrameId = ringDone;

        // Gather live scene entities + lights (read-only from DrawAhead / SimCoord).
        BuildDrawItemsAndLights(session, lead, out var playerPos, out var sunDir, out var sunColor);

        // Elevated tactical chase camera framing player ship and nearby zone activity.
        var clampedDist = Math.Clamp(CameraDistance, 14f, 160f);
        var target = playerPos + new Vector3(0f, 0f, 0f);
        var camPos = target + new Vector3(clampedDist * 0.28f, clampedDist * CameraHeightRatio, -clampedDist * 0.85f);
        var up = Vector3.UnitY;
        var aspect = (float)Width / Height;
        const float fovY = MathF.PI / 3.6f;
        const float nearPlane = 0.5f;
        const float farPlane = 1800.0f;

        var view = Matrix4x4.CreateLookAt(camPos, target, up);
        var projUnjittered = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(fovY, aspect, nearPlane, farPlane);
        var viewProjUnjittered = view * projUnjittered;

        var jitterPx = TaaPass.GetJitterPixels((int)(_frameId - 1));
        var jitterNdc = TaaPass.JitterPixelsToNdc(jitterPx, Width, Height);
        var projJittered = TaaPass.ApplyProjectionJitter(projUnjittered, jitterPx, Width, Height);
        var viewProjJittered = view * projJittered;

        var prevVp = _hasPrevFrame ? _prevViewProjUnjittered : viewProjUnjittered;
        var prevJitter = _hasPrevFrame ? _prevJitterNdc : jitterNdc;

        Matrix4x4.Invert(projUnjittered, out var invProj);

        // Refresh Thing 2.1 HUD surface at ~10 Hz (or always on first frame).
        var nowMs = (long)(_frameId * 16);
        if (_hudVersion == 0 || (nowMs - _lastHudUpdateMs) >= 100)
        {
            _hudVersion++;
            _lastHudUpdateMs = nowMs;
            var payload = AetheriaHudBuilder.BuildHudSurface(
                session, _hudVersion, fps, tickCount, paused, Width, Height);
            ThingPass.AdmitAndShowSurface(
                AetheriaHudBuilder.ProviderId,
                AetheriaHudBuilder.SurfaceKey,
                payload);
        }

        using var cmd = Device.Device.CreateCommandList<ID3D12GraphicsCommandList>(
            CommandListType.Direct,
            slot.DirectAllocator);
        cmd.Name = $"Aetheria.Frame[{_frameId}]";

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
            iblIntensity: 0.72f,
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
        var lightSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_lights);
        _lightClusterPass.RecordCompute(
            cmd,
            slot.Index,
            _pbrPass.DepthSrv,
            view,
            invProj,
            lightSpan);
        _lightClusterPass.TileHeaderBuffer.Transition(cmd, ResourceStates.PixelShaderResource);
        _lightClusterPass.TileIndicesBuffer.Transition(cmd, ResourceStates.PixelShaderResource);

        // 4. Main HDR PBR + Velocity MRT pass.
        var clearSpace = new Color4(0.012f, 0.018f, 0.036f, 1.0f);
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
            prevJitterNdc: prevJitter);

        // 5. TAA + RCAS resolve.
        _taaPass.Record(
            cmd,
            _pbrPass.GetFrameCameraSrv(slot.Index),
            _pbrPass.HdrColor,
            _pbrPass.HdrColorSrv,
            _pbrPass.DepthTarget,
            _pbrPass.DepthSrv,
            _pbrPass.VelocityTarget,
            _pbrPass.VelocitySrv,
            (uint)(_frameId - 1));

        // 6. HDR Bloom + ACES 2.0 tonemap -> B8G8R8A8_UNorm backbuffer.
        var rtv = Device.GetCurrentRtv();
        _postPass.Record(
            cmd,
            _taaPass.OutputHdr,
            _taaPass.OutputSrv,
            rtv,
            exposure: 1.30f,
            bloomIntensity: 0.28f);

        // 7. Thing 2.1 GPU ABI v2 tactical HUD overlay.
        ThingPass.StepCompileAndRecord(
            cmd,
            slot.Index,
            nowMs: nowMs,
            frameId: _frameId,
            completedFrameId: _completedFrameId,
            dstRtv: rtv,
            scale: 1.0f);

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
        out Vector3 sunColor)
    {
        _drawItems.Clear();
        _lights.Clear();

        var zone = session.Zone;
        var player = session.PlayerShip;
        playerPos = player != null ? SimCoord.ToVector3(DrawAhead.Position(player, lead)) : Vector3.Zero;

        sunDir = Vector3.Normalize(new Vector3(0.55f, 0.72f, 0.42f));
        sunColor = new Vector3(1.0f, 0.94f, 0.84f);

        var cellSize = session.Settings?.GameplaySettings?.SchematicCellSize ?? 1.0f;
        if (cellSize <= 0.01f) cellSize = 1.0f;

        // Track live entities to prune stale PrevWorld entries.
        var liveEntities = new HashSet<Entity>();

        foreach (var entity in zone.Entities)
        {
            if (entity == null) continue;
            liveEntities.Add(entity);

            var pos = DrawAhead.Position(entity, lead);
            Matrix4x4 world;
            if (entity is Ship ship)
                world = SimCoord.ToWorldMatrix(pos, DrawAhead.Rotation(ship, lead));
            else
                world = SimCoord.ToWorldMatrix(pos, entity.Direction);

            if (!SimCoord.IsFinite(world)) continue;

            var mesh = Assets.GetMeshForEntity(entity, out var isRealGlb);
            if (isRealGlb)
            {
                // Normalize real GLB scale so its visual extent matches its hull reach reasonably.
                var desiredRadius = entity.HullData != null
                    ? Math.Clamp(entity.HullData.Reach(cellSize) * 0.65f, 3.0f, 22.0f)
                    : 5.0f;
                var scale = desiredRadius / MathF.Max(mesh.BoundingRadius, 0.001f);
                world =
                    Matrix4x4.CreateTranslation(-mesh.Center) *
                    Matrix4x4.CreateScale(scale) *
                    world;
            }

            var prevWorld = _prevWorldByEntity.TryGetValue(entity, out var prev) ? prev : world;
            _prevWorldByEntity[entity] = world;

            _drawItems.Add(new PbrMeshPass.DrawItem(mesh, world, prevWorld));

            // Add engine plume / beacon point lights for nearby ships and stations.
            if (_lights.Count < LightClusterPass.MaxLights)
            {
                var wp = SimCoord.ToVector3(pos);
                if (Vector3.DistanceSquared(wp, playerPos) < 220f * 220f)
                {
                    if (entity is Ship)
                    {
                        var fwd = SimCoord.SafeNormalize(entity.Direction);
                        var stern = wp - new Vector3(-fwd.X, 0f, fwd.Y) * 4.0f;
                        _lights.Add(PunctualLightGpu.CreatePoint(stern, 22f, new Vector3(0.32f, 0.78f, 1.0f), 14f));
                    }
                    else if (entity is OrbitalEntity)
                    {
                        _lights.Add(PunctualLightGpu.CreatePoint(wp + new Vector3(0f, 4f, 0f), 45f, AetheriaAssetCache.GetFactionColor(entity.Faction), 24f));
                    }
                }
            }
        }

        // Prune removed entities.
        if (_prevWorldByEntity.Count > liveEntities.Count)
        {
            var stale = _prevWorldByEntity.Keys.Where(e => !liveEntities.Contains(e)).ToList();
            foreach (var e in stale) _prevWorldByEntity.Remove(e);
        }

        // Asteroid belts (nearby chunks only to keep frame crisp & fast).
        var drawnTime = DrawAhead.Time(zone, lead);
        var asteroidMesh = Assets.AsteroidMesh;
        foreach (var (key, body) in zone.Planets)
        {
            if (body is AsteroidBeltData beltData && zone.AsteroidBelts.TryGetValue(key, out _))
            {
                var count = beltData.Asteroids?.Length ?? 0;
                var added = 0;
                for (var i = 0; i < count && added < 120; i++)
                {
                    var pose = zone.ChunkPose(key, i, drawnTime);
                    var wPos = DrawAhead.ChunkAt(zone, session.Settings.GameplaySettings, pose, lead);
                    var wp = SimCoord.ToVector3(wPos);
                    if (Vector3.DistanceSquared(wp, playerPos) > 260f * 260f) continue;
                    var r = Math.Clamp(pose.w, 0.7f, 6.0f);
                    var m = Matrix4x4.CreateScale(r) * Matrix4x4.CreateTranslation(wp);
                    _drawItems.Add(new PbrMeshPass.DrawItem(asteroidMesh, m, m));
                    added++;
                }
            }
            else if (body.Orbit.IsSet())
            {
                var pos2 = DrawAhead.Orbit(zone, body.Orbit.Key, lead);
                if (body is SunData sd)
                {
                    var sp = SimCoord.ToVector3(pos2, -40f);
                    var toSun = sp - playerPos;
                    if (toSun.LengthSquared() > 1f)
                        sunDir = Vector3.Normalize(toSun);
                    if (sd.LightColor.x > 0f || sd.LightColor.y > 0f || sd.LightColor.z > 0f)
                        sunColor = Vector3.Clamp(new Vector3(sd.LightColor.x, sd.LightColor.y, sd.LightColor.z), new Vector3(0.4f), Vector3.One);

                    var r = Math.Clamp(MathF.Max(18f, sd.BodyRadiusMultiplier * 28f), 18f, 80f);
                    var m = Matrix4x4.CreateScale(r) * Matrix4x4.CreateTranslation(sp);
                    _drawItems.Add(new PbrMeshPass.DrawItem(Assets.SunMesh, m, m));
                }
                else
                {
                    var r = Math.Clamp(MathF.Max(8f, body.BodyRadiusMultiplier * 14f), 8f, 45f);
                    var m = Matrix4x4.CreateScale(r) * Matrix4x4.CreateTranslation(SimCoord.ToVector3(pos2, -32f));
                    _drawItems.Add(new PbrMeshPass.DrawItem(Assets.PlanetMesh, m, m));
                }
            }
        }

        // Mines & floating loot.
        foreach (var mine in zone.Mines)
        {
            var p = DrawAhead.Position(mine.Body, lead);
            var y = DrawAhead.FloaterHeight(zone, session.Settings.GameplaySettings, p, lead);
            var wp = SimCoord.ToVector3(p, y);
            if (Vector3.DistanceSquared(wp, playerPos) > 220f * 220f) continue;
            var m = Matrix4x4.CreateTranslation(wp);
            _drawItems.Add(new PbrMeshPass.DrawItem(Assets.MineMesh, m, m));
            if (_lights.Count < LightClusterPass.MaxLights)
                _lights.Add(PunctualLightGpu.CreatePoint(wp, 10f, new Vector3(1.0f, 0.25f, 0.12f), 8f));
        }

        // Guarantee at least one light around the player so tiled cluster shader stays warm and the hero ship pops.
        if (_lights.Count < LightClusterPass.MaxLights)
        {
            _lights.Add(PunctualLightGpu.CreatePoint(playerPos + new Vector3(4f, 6f, -5f), 42f, new Vector3(0.75f, 0.88f, 1.0f), 18f));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Device.WaitForIdle(); } catch { /* ignore on shutdown */ }

        ThingPass?.Dispose();
        _postPass?.Dispose();
        _taaPass?.Dispose();
        _lightClusterPass?.Dispose();
        _pbrPass?.Dispose();
        _shadowPass?.Dispose();
        _ibl?.Dispose();
        Assets?.Dispose();
        FrameRing?.Dispose();
        Bindless?.Dispose();
    }
}
