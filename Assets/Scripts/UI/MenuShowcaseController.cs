/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.IO;
using Cinemachine;
using CultMath;
using CultMath.UnityBridge;
using GameCult.Caching;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;
using static CultMath.math;

/// <summary>
/// Owns the live read-only showcase Zone inside unified ARPG.unity while CurrentGalaxy == null.
/// Loads GameData/Showcase/showcase.cc once at boot (base catalog only, zero writes to run.cc),
/// coasts heroShip continuously via MenuOrbitPilot, switches TerminusCamera <-> StrategicCamera
/// (Forward/SolidColor/HDR/Layer-0 + MenuHologram3D replacement shader + IsolineView Kind.Perspective)
/// with zero hitch/reload, and drives MenuWipeOpaque across switches.
/// </summary>
public sealed class MenuShowcaseController : MonoBehaviour
{
    private const float TerminusFovDegrees = 40f;
    private const float StrategicFovDegrees = 38f;
    private const float StrategicPitchDegrees = 16f;

    private static readonly int HoloTintId = Shader.PropertyToID("_HoloTint");
    private static readonly int FresnelPowerId = Shader.PropertyToID("_FresnelPower");
    private static readonly int FresnelStrengthId = Shader.PropertyToID("_FresnelStrength");
    private static readonly int CoreFillId = Shader.PropertyToID("_CoreFill");
    private static readonly int ScanlineFreqId = Shader.PropertyToID("_ScanlineFreq");
    private static readonly int ScanlineSpeedId = Shader.PropertyToID("_ScanlineSpeed");
    private static readonly int ScanlineDepthId = Shader.PropertyToID("_ScanlineDepth");
    private static readonly int FadeParamsId = Shader.PropertyToID("_FadeParams");

    public ZoneRenderer ZoneRenderer;
    public Camera MainCamera;
    public Camera StrategicCamera;
    public CinemachineBrain CinemachineBrain;
    public GameSettings Settings;
    public RawImage WipeOverlay;
    public IsolineView PerspectiveIsolines;
    public Shader HologramShader;
    public Shader IsolineBlitShader;

    [Header("Hologram Look")]
    [ColorUsage(true, true)]
    public Color HoloTint = new Color(0.35f, 0.90f, 1.0f, 0.85f);
    public float FresnelPower = 2.2f;
    public float FresnelStrength = 1.35f;
    public float CoreFill = 0.35f;
    public float ScanlineFreq = 0.35f;
    public float ScanlineSpeed = 1.5f;
    public float ScanlineDepth = 0.25f;
    public float SimTimeScale = 1f;

    private CultCache _showcaseCache;
    private ItemManager _showcaseItems;
    private Zone _showcaseZone;
    private Ship _heroShip;
    private MenuOrbitPilot _pilot;
    private float _initialOrbitRadius;
    private bool _active;
    private MenuDioramaMode _activeMode = MenuDioramaMode.Terminus;
    private float _strategicTime;

    private RenderTexture _wipeSnapshot;
    private CommandBuffer _isolineCompositeCmd;
    private Material _isolineBlitMaterial;
    private bool _isolineCmdAttached;
    private IsolineView _subscribedIsolines;
    private bool _wiping;
    private float _wipeLerp;
    private float _wipeDuration = 0.5f;
    private float _wipeExponent = 2f;
    private bool _wipeFromRight;

    public MenuDioramaMode ActiveMode => _activeMode;
    public bool IsActive => _active;
    public Zone ShowcaseZone => _showcaseZone;
    public Ship HeroShip => _heroShip;

    public void EnterShowcase()
    {
        if (_active) return;
        var gameData = ActionGameManager.GameDataDirectory.FullName;
        EnterShowcase(Path.Combine(gameData, "Aetheria.cc"), Path.Combine(gameData, "Showcase", "showcase.cc"));
    }

    public void EnterShowcase(string catalogPath, string showcasePath)
    {
        if (_active) return;
        LoadShowcase(catalogPath, showcasePath);
        _active = true;
        _strategicTime = 0f;

        ActionGameManager.Clock.Reset();
        ActionGameManager.Clock.Rate = 1f;

        var brain = ResolveBrain();
        if (brain != null) brain.enabled = false;

        ApplyMode(_activeMode);
        PoseActiveCamera();
    }

    public void LoadShowcase(string catalogPath, string showcasePath)
    {
        DisposeShowcaseStore();
        _showcaseCache = AetheriaStores.Open(catalogPath, runPath: showcasePath, runReadOnly: true);
        var saved = _showcaseCache.GetGlobal<SavedGame>()
            ?? throw new InvalidOperationException($"Showcase store {showcasePath} has no SavedGame global.");
        var galaxy = new Galaxy(_showcaseCache, saved, Debug.Log);
        _showcaseItems = new ItemManager(
            RunStart.ItemSeed(galaxy, RunStart.ContinueStep),
            _showcaseCache,
            RunSave.Lots(_showcaseCache),
            Settings.GameplaySettings,
            Debug.Log);

        var gz = galaxy.Zones[saved.CurrentZone];
        _showcaseZone = new Zone(_showcaseItems, Settings.PlanetSettings, gz.PackedContents, gz, galaxy);
        gz.PackedContents = null;

        _heroShip = saved.CurrentZoneEntity >= 0 && saved.CurrentZoneEntity < _showcaseZone.Entities.Count
            ? _showcaseZone.Entities[saved.CurrentZoneEntity] as Ship
            : null;
        if (_heroShip != null)
        {
            _initialOrbitRadius = length(_heroShip.Position.xz - MenuOrbitPilot.SunPosition(_showcaseZone));
            _pilot = new MenuOrbitPilot(_initialOrbitRadius);
        }

        if (ZoneRenderer != null)
        {
            ZoneRenderer.ItemManager = _showcaseItems;
            ZoneRenderer.LoadZone(_showcaseZone);
            ZoneRenderer.SetVisibility(null, revealAll: true, immediate: true);
        }
    }

    public void ExitShowcase()
    {
        EndWipe();
        DetachIsolineComposite();
        if (PerspectiveIsolines != null)
        {
            PerspectiveIsolines.Release();
            PerspectiveIsolines.gameObject.SetActive(false);
        }

        if (StrategicCamera != null)
        {
            StrategicCamera.ResetReplacementShader();
            StrategicCamera.enabled = false;
        }
        if (MainCamera != null)
            MainCamera.enabled = true;

        var brain = ResolveBrain();
        if (brain != null) brain.enabled = true;

        if (ZoneRenderer != null)
        {
            ZoneRenderer.ActiveCamera = MainCamera;
            ZoneRenderer.ClearZone();
        }

        DisposeShowcaseStore();
        _active = false;
    }

    public void RequestMode(MenuDioramaMode mode, bool fromRight, float duration, float exponent)
    {
        if (!_active)
        {
            _activeMode = mode;
            return;
        }
        if (mode == _activeMode) return;

        CaptureOutgoingSnapshot();
        _activeMode = mode;
        ApplyMode(_activeMode);
        PoseActiveCamera();

        if (_wipeSnapshot != null && WipeOverlay != null)
        {
            WipeOverlay.texture = _wipeSnapshot;
            WipeOverlay.gameObject.SetActive(true);
            _wiping = true;
            _wipeLerp = 0f;
            _wipeDuration = Mathf.Max(duration, 0.05f);
            _wipeExponent = Mathf.Max(exponent, 0.001f);
            _wipeFromRight = fromRight;
            ApplyWipeSlice(0f);
        }
    }

    public void EndWipe()
    {
        _wiping = false;
        if (WipeOverlay != null)
        {
            WipeOverlay.texture = null;
            WipeOverlay.gameObject.SetActive(false);
        }
        if (_wipeSnapshot != null)
        {
            _wipeSnapshot.Release();
            Discard(_wipeSnapshot);
            _wipeSnapshot = null;
        }
    }

    public void StepShowcase(float deltaTime)
    {
        if (!_active || _showcaseZone == null) return;
        float dtClamped = Mathf.Clamp(deltaTime, 0f, 0.1f);
        _strategicTime += dtClamped;
        ActionGameManager.Clock.Advance(dtClamped * SimTimeScale, dt =>
        {
            _pilot?.Step(_heroShip, _showcaseZone);
            _showcaseZone.Update(dt);
        });
        PoseActiveCamera();

        if (_wiping)
        {
            float wipeDt = Application.isPlaying && Time.unscaledDeltaTime > 0f
                ? Time.unscaledDeltaTime
                : dtClamped;
            _wipeLerp += wipeDt / _wipeDuration;
            if (_wipeLerp >= 1f) EndWipe();
            else ApplyWipeSlice(_wipeLerp);
        }
    }

    private void Update()
    {
        if (!_active || ActionGameManager.RunLive) return;
        StepShowcase(Time.deltaTime);
    }

    private void OnDisable()
    {
        DetachIsolineComposite();
    }

    private void OnDestroy()
    {
        DetachIsolineComposite();
        _isolineCompositeCmd?.Release();
        _isolineCompositeCmd = null;
        Discard(_isolineBlitMaterial);
        _isolineBlitMaterial = null;
        EndWipe();
        DisposeShowcaseStore();
    }

    private void ApplyMode(MenuDioramaMode mode)
    {
        if (mode == MenuDioramaMode.ProfitsRising)
        {
            if (MainCamera != null) MainCamera.enabled = false;
            if (StrategicCamera != null)
            {
                ConfigureStrategicCamera();
                StrategicCamera.enabled = true;
            }
            if (ZoneRenderer != null) ZoneRenderer.ActiveCamera = StrategicCamera;
            if (PerspectiveIsolines != null)
            {
                PerspectiveIsolines.PoseCamera = StrategicCamera;
                PerspectiveIsolines.ZoneRenderer = ZoneRenderer;
                PerspectiveIsolines.View = IsolineView.Kind.Perspective;
                PerspectiveIsolines.gameObject.SetActive(true);
            }
            AttachIsolineComposite();
        }
        else
        {
            DetachIsolineComposite();
            if (StrategicCamera != null)
            {
                StrategicCamera.ResetReplacementShader();
                StrategicCamera.enabled = false;
            }
            if (MainCamera != null) MainCamera.enabled = true;
            if (ZoneRenderer != null) ZoneRenderer.ActiveCamera = MainCamera;
            if (PerspectiveIsolines != null)
            {
                PerspectiveIsolines.Release();
                PerspectiveIsolines.gameObject.SetActive(false);
            }
        }
    }

    private void ConfigureStrategicCamera()
    {
        StrategicCamera.orthographic = false;
        StrategicCamera.renderingPath = RenderingPath.Forward;
        StrategicCamera.clearFlags = CameraClearFlags.SolidColor;
        StrategicCamera.backgroundColor = Settings != null
            ? Settings.TacticalBackground
            : new Color(0.02f, 0.03f, 0.05f, 1f);
        StrategicCamera.allowHDR = true;
        StrategicCamera.allowMSAA = false;
        StrategicCamera.cullingMask = 1 << 0;
        StrategicCamera.fieldOfView = StrategicFovDegrees;
        StrategicCamera.nearClipPlane = 1f;
        StrategicCamera.farClipPlane = 2.6f * StrategicViewRadius();

        var shader = HologramShader != null ? HologramShader : Shader.Find("UI/MenuHologram3D");
        if (shader != null)
            StrategicCamera.SetReplacementShader(shader, "RenderType");

        Shader.SetGlobalColor(HoloTintId, HoloTint);
        Shader.SetGlobalFloat(FresnelPowerId, FresnelPower);
        Shader.SetGlobalFloat(FresnelStrengthId, FresnelStrength);
        Shader.SetGlobalFloat(CoreFillId, CoreFill);
        Shader.SetGlobalFloat(ScanlineFreqId, ScanlineFreq);
        Shader.SetGlobalFloat(ScanlineSpeedId, ScanlineSpeed);
        Shader.SetGlobalFloat(ScanlineDepthId, ScanlineDepth);
    }

    private void PoseActiveCamera()
    {
        if (_showcaseZone == null) return;
        if (_activeMode == MenuDioramaMode.ProfitsRising) PoseStrategicCamera();
        else PoseTerminusCamera();
    }

    private void PoseTerminusCamera()
    {
        if (MainCamera == null || _heroShip == null) return;
        float lead = ActionGameManager.Clock.Lead;
        var shipPos = DrawAhead.Position(_heroShip, lead).ToUnity();
        var sunPos2 = MenuOrbitPilot.SunPosition(_showcaseZone);

        var toShipXZ = new Vector3(shipPos.x - sunPos2.x, 0f, shipPos.z - sunPos2.y);
        var radial = toShipXZ.sqrMagnitude > 1e-4f ? toShipXZ.normalized : Vector3.right;
        var tangent = new Vector3(-radial.z, 0f, radial.x);

        var camPos = shipPos - tangent * 36f + radial * 38f;
        float localWellHeight = DrawAhead.Height(_showcaseZone, new CultMath.float2(camPos.x, camPos.z), lead);
        camPos.y = Mathf.Max(shipPos.y, localWellHeight) + 16f;
        var toShip = (shipPos - camPos).normalized;
        var right = Vector3.Cross(Vector3.up, toShip).normalized;
        var up = Vector3.Cross(toShip, right);

        MainCamera.fieldOfView = TerminusFovDegrees;
        MainCamera.nearClipPlane = 0.5f;
        MainCamera.farClipPlane = Mathf.Max(_showcaseZone.Pack.Radius * 2.5f, 4000f);

        float aspect = MainCamera.aspect > 0.1f ? MainCamera.aspect : 16f / 9f;
        float tanHalfY = Mathf.Tan(TerminusFovDegrees * 0.5f * Mathf.Deg2Rad);
        float tanHalfX = tanHalfY * aspect;
        // Frame hero ship bottom-right (0.76, 0.26) so sun sits near the left horizon.
        var camForward = (toShip - right * ((0.76f - 0.5f) * 2f * tanHalfX) - up * ((0.26f - 0.5f) * 2f * tanHalfY)).normalized;
        MainCamera.transform.SetPositionAndRotation(camPos, Quaternion.LookRotation(camForward, Vector3.up));
    }

    private float StrategicViewRadius() =>
        _showcaseZone != null ? Mathf.Clamp(_showcaseZone.PopulatedRadius, 900f, 2200f) : 1200f;

    private void PoseStrategicCamera()
    {
        if (StrategicCamera == null) return;
        float viewRadius = StrategicViewRadius();
        float dist = 1.12f * viewRadius;
        float pitchRad = StrategicPitchDegrees * Mathf.Deg2Rad;
        float yawRad = -0.32f + _strategicTime * 0.025f;

        var fwdXZ = new Vector3(Mathf.Sin(yawRad), 0f, Mathf.Cos(yawRad));
        var camRight = Vector3.Cross(Vector3.up, fwdXZ).normalized;
        var camForward = (fwdXZ * Mathf.Cos(pitchRad) - Vector3.up * Mathf.Sin(pitchRad)).normalized;
        var camUp = Vector3.Cross(camForward, camRight);

        var sunPos2 = MenuOrbitPilot.SunPosition(_showcaseZone);
        var center = new Vector3(sunPos2.x, 0f, sunPos2.y);
        var focus = center - camRight * (viewRadius * 0.20f);
        var camPos = focus - camForward * dist;
        StrategicCamera.transform.SetPositionAndRotation(camPos, Quaternion.LookRotation(camForward, camUp));

        var fadeParams = new Vector4(sunPos2.x, sunPos2.y, 0.52f * viewRadius, 0.88f * viewRadius);
        Shader.SetGlobalVector(FadeParamsId, fadeParams);
        if (PerspectiveIsolines != null)
        {
            PerspectiveIsolines.FocusXZ = new Vector2(sunPos2.x, sunPos2.y);
            PerspectiveIsolines.HalfSpan = viewRadius;
            PerspectiveIsolines.FadeParams = fadeParams;
            PerspectiveIsolines.DepthScale = 1f;
        }
    }

    private void CaptureOutgoingSnapshot()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
        var cam = _activeMode == MenuDioramaMode.ProfitsRising ? StrategicCamera : MainCamera;
        if (cam == null) return;

        int w = Mathf.Max(Screen.width, 64);
        int h = Mathf.Max(Screen.height, 64);
        if (_wipeSnapshot != null && (_wipeSnapshot.width != w || _wipeSnapshot.height != h))
        {
            _wipeSnapshot.Release();
            Discard(_wipeSnapshot);
            _wipeSnapshot = null;
        }
        if (_wipeSnapshot == null)
        {
            _wipeSnapshot = new RenderTexture(w, h, 24, RenderTextureFormat.DefaultHDR)
            {
                name = "MenuShowcaseWipeSnapshot"
            };
            _wipeSnapshot.Create();
        }

        var prevTarget = cam.targetTexture;
        cam.targetTexture = _wipeSnapshot;
        try
        {
            ZoneRenderer?.SyncPresentation(ActionGameManager.Clock.Lead, cam);
            if (_activeMode == MenuDioramaMode.ProfitsRising && PerspectiveIsolines != null)
                PerspectiveIsolines.RenderNow();
            cam.Render();
        }
        finally
        {
            cam.targetTexture = prevTarget;
        }
    }

    private void AttachIsolineComposite()
    {
        if (PerspectiveIsolines != null && _subscribedIsolines != PerspectiveIsolines)
        {
            if (_subscribedIsolines != null)
                _subscribedIsolines.TargetChanged -= OnIsolineTargetChanged;
            _subscribedIsolines = PerspectiveIsolines;
            _subscribedIsolines.TargetChanged += OnIsolineTargetChanged;
        }

        _isolineCompositeCmd ??= new CommandBuffer { name = "ShowcaseIsolineComposite" };
        if (StrategicCamera != null && !_isolineCmdAttached)
        {
            StrategicCamera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _isolineCompositeCmd);
            _isolineCmdAttached = true;
        }
        OnIsolineTargetChanged(PerspectiveIsolines != null ? PerspectiveIsolines.Target : null);
    }

    private void DetachIsolineComposite()
    {
        if (_subscribedIsolines != null)
        {
            _subscribedIsolines.TargetChanged -= OnIsolineTargetChanged;
            _subscribedIsolines = null;
        }
        if (_isolineCmdAttached && StrategicCamera != null && _isolineCompositeCmd != null)
            StrategicCamera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _isolineCompositeCmd);
        _isolineCmdAttached = false;
        _isolineCompositeCmd?.Clear();
    }

    private void OnIsolineTargetChanged(RenderTexture target)
    {
        if (_isolineCompositeCmd == null) return;
        _isolineCompositeCmd.Clear();
        if (target == null) return;
        var mat = EnsureIsolineBlitMaterial();
        if (mat == null) return;
        _isolineCompositeCmd.Blit(target, BuiltinRenderTextureType.CameraTarget, mat);
    }

    private Material EnsureIsolineBlitMaterial()
    {
        if (_isolineBlitMaterial != null) return _isolineBlitMaterial;
        var shader = IsolineBlitShader != null ? IsolineBlitShader : Shader.Find("Hidden/MenuIsolineBlit");
        if (shader == null) return null;
        _isolineBlitMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        return _isolineBlitMaterial;
    }

    private static void Discard(UnityEngine.Object doomed)
    {
        if (doomed == null) return;
        if (Application.isPlaying) Destroy(doomed);
        else DestroyImmediate(doomed);
    }

    private void ApplyWipeSlice(float lerp)
    {
        if (WipeOverlay == null) return;
        var slice = MenuDioramaRules.EvaluateWipe(lerp, _wipeExponent, _wipeFromRight);
        var rt = WipeOverlay.rectTransform;
        rt.anchorMin = new Vector2(slice.AnchorMinX, 0f);
        rt.anchorMax = new Vector2(slice.AnchorMaxX, 1f);
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
        WipeOverlay.uvRect = new Rect(slice.UvX, 0f, slice.UvWidth, 1f);
    }

    private CinemachineBrain ResolveBrain() =>
        CinemachineBrain != null ? CinemachineBrain : (MainCamera != null ? MainCamera.GetComponent<CinemachineBrain>() : null);

    private void DisposeShowcaseStore()
    {
        _pilot = null;
        _heroShip = null;
        _showcaseZone = null;
        _showcaseItems = null;
        _showcaseCache?.Dispose();
        _showcaseCache = null;
    }
}
