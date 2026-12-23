/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using CultMath;
using CultMath.UnityBridge;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.UI;
using Object = UnityEngine.Object;

public interface IMenuProgressionSource
{
    bool HasReachedNibuShip();
}

public sealed class DefaultMenuProgressionSource : IMenuProgressionSource
{
    public bool HasReachedNibuShip() => false;
}

[ExecuteAlways]
public sealed class MainMenuDioramaController : MonoBehaviour
{
    private const int MinimapLayer = 14;
    private const int IsolineRenderQueue = 2990;
    private const int WellCount = 3;
    private const int FreighterCount = 2;
    private const int EscortCount = 3;
    private const int RaiderCount = 3;
    private const int LatticeSamples = 144;
    private const float SlopeEpsilon = 1e-3f;
    private const float StarContourRange = 270f;
    private const float ArenaGroundSize = 1800f;

    private static readonly int DetailTexId = Shader.PropertyToID("_DetailTex");
    private static readonly int ColorId = Shader.PropertyToID("_Color");

    [Header("Terminus Diorama")]
    public GameObject TerminusDiorama;
    public Camera MainCamera;
    public VolumeCloudRenderer CloudRenderer;
    public Stardust Stardust;
    public PostProcessLayer PostProcessLayer;
    public Transform SunTransform;
    public Light TerminusSunLight;
    public Transform ShipPivot;
    public PlanetObject TerminusPlanetoid;
    public GameObject TutorialShipPrefab;
    public GameObject NibuShipPrefab;
    public float OrbitSpeed = 0.08f;
    public float SunKeyIntensity = 4.5f;

    [Header("Profits Rising Diorama")]
    public GameObject ProfitsRisingDiorama;
    public Camera ProfitsRisingCamera;
    public GameSettings Settings;
    public ComputeShader IsolineExtract;
    public ComputeShader IsolineRender;
    public Material IsolineCompositeMaterial;
    public Material SunIconMaterial;
    public Material PlanetIconMaterial;
    public Material OrbitalIconMaterial;
    public Material ShipIconMaterial;

    [Header("Opaque Wipe Overlay")]
    public RawImage WipeOverlay;
    public Material WipeOpaqueMaterial;

    public MenuDioramaMode ActiveMode { get; private set; } = MenuDioramaMode.Terminus;
    public MenuShipKind ActiveShipKind { get; private set; } = MenuShipKind.Tutorial;
    public int TerminusHistoryResetCount { get; private set; }
    public bool IsWiping => _wiping;
    public RenderTexture WipeSnapshotRT => _wipeSnapshotRT;
    public RenderTexture IsolineTargetRT => _isolineTarget;
    public Material RuntimeIsolineMaterial => _isolineMaterialInstance;
    public IsolineRenderer RuntimeIsolineRenderer => _isolineRenderer;

    private IMenuProgressionSource _progression = new DefaultMenuProgressionSource();
    private DioramaPlanetBaker _planetBaker;
    private GameObject _shipVisualRoot;
    private bool _terminusBuilt;
    private bool _planetBaked;
    private float _orbitAngle;
    private float _dioramaTime;

    private bool _wiping;
    private bool _wipeFromRight;
    private float _wipeLerp;
    private float _wipeDuration = 0.5f;
    private float _wipeExponent = 2f;
    private RenderTexture _wipeSnapshotRT;
    private Material _wipeFallbackMaterial;

    private IsolineRenderer _isolineRenderer;
    private RenderTexture _isolineTarget;
    private CommandBuffer _isolineCmd;
    private ComputeBuffer _wellsBuffer;
    private readonly GravityLowering.TermRecord[] _terms = new GravityLowering.TermRecord[WellCount];

    private bool _profitsHierarchyBuilt;
    private Material _isolineMaterialInstance;
    private readonly List<Material> _ownedMaterials = new List<Material>();
    private Mesh _quadMesh;
    private Mesh _ringMesh;
    private Mesh _orderMesh;
    private Material _overlayMaterial;
    private Transform _profitsRoot;
    private Transform _isolineQuad;
    private Transform _starIcon;
    private readonly Transform[] _planetIcons = new Transform[2];
    private Transform _stationIcon;
    private Transform _stationRing;
    private readonly Transform[] _freighters = new Transform[FreighterCount];
    private readonly Transform[] _escorts = new Transform[EscortCount];
    private readonly Transform[] _raiders = new Transform[RaiderCount];

    private readonly List<Vector3> _orderVerts = new List<Vector3>(128);
    private readonly List<Color> _orderColors = new List<Color>(128);
    private readonly List<int> _orderIndices = new List<int>(128);
    private readonly Vector3[] _frustumCorners = new Vector3[4];

    public void SetProgressionSource(IMenuProgressionSource source)
    {
        _progression = source ?? new DefaultMenuProgressionSource();
        if (_terminusBuilt)
        {
            DestroyShipVisual();
            BuildShipVisual();
            _terminusBuilt = _shipVisualRoot != null || _planetBaked;
        }
    }

    public GameObject ResolveShipPrefab(bool hasReachedNibuShip)
    {
        ActiveShipKind = MenuDioramaRules.ResolveShip(hasReachedNibuShip);
        if (ActiveShipKind == MenuShipKind.Nibu && NibuShipPrefab != null)
            return NibuShipPrefab;
        return TutorialShipPrefab;
    }

    private void Awake()
    {
        if (!Application.isPlaying) return;
        ApplyModeVisibility(ActiveMode);
        if (WipeOverlay != null)
        {
            if (WipeOpaqueMaterial != null) WipeOverlay.material = WipeOpaqueMaterial;
            WipeOverlay.raycastTarget = false;
            WipeOverlay.enabled = false;
        }
    }

    private void OnEnable()
    {
        if (!Application.isPlaying) return;
        EnsureTerminusBuilt();
        ApplyModeVisibility(ActiveMode);
        if (ActiveMode == MenuDioramaMode.Terminus)
            UpdateTerminusRig();
        else
            StepProfitsRising(0f);
    }

    private void OnDisable()
    {
        EndWipe();
        ReleaseProfitsRisingGpuResources();
    }

    private void OnDestroy()
    {
        EndWipe();
        ReleaseProfitsRisingGpuResources();
        DestroyProfitsHierarchy();
        DestroyShipVisual();
        _planetBaker?.Dispose();
        _planetBaker = null;
        if (TerminusPlanetoid != null)
            TerminusPlanetoid.ReleaseResources();
        _planetBaked = false;
        if (_wipeFallbackMaterial != null)
        {
            Discard(_wipeFallbackMaterial);
            _wipeFallbackMaterial = null;
        }
    }

    private void Update()
    {
        if (!Application.isPlaying) return;
        float dt = Time.deltaTime;
        _dioramaTime += dt;

        if (ActiveMode == MenuDioramaMode.Terminus)
        {
            _orbitAngle = (_orbitAngle + OrbitSpeed * dt) % (Mathf.PI * 2f);
            UpdateTerminusRig();
        }
        else
        {
            StepProfitsRising(dt);
        }

        if (_wiping)
            AdvanceWipe(dt);
    }

    public void RequestMode(MenuDioramaMode targetMode, bool fromRight, float duration, float exponent)
    {
        if (targetMode == ActiveMode) return;

        if (ActiveMode == MenuDioramaMode.Terminus)
            EnsureTerminusBuilt();
        else
            StepProfitsRising(0f);

        CaptureSnapshot(ActiveMode);

        ActiveMode = targetMode;
        ApplyModeVisibility(targetMode);

        if (targetMode == MenuDioramaMode.Terminus)
        {
            EnsureTerminusBuilt();
            UpdateTerminusRig();
            if (CloudRenderer != null) CloudRenderer.ResetHistory();
            if (PostProcessLayer != null) PostProcessLayer.ResetHistory();
            TerminusHistoryResetCount++;
        }
        else
        {
            StepProfitsRising(0f);
        }

        if (_wipeSnapshotRT != null && WipeOverlay != null)
        {
            _wiping = true;
            _wipeFromRight = fromRight;
            _wipeDuration = Mathf.Max(duration, 0.001f);
            _wipeExponent = Mathf.Max(exponent, 0.001f);
            _wipeLerp = 0f;
            ApplyWipeSlice(MenuDioramaRules.EvaluateWipe(0f, _wipeExponent, _wipeFromRight));
        }
        else
        {
            EndWipe();
        }
    }

    public void AdvanceWipe(float deltaTime)
    {
        if (!_wiping) return;
        _wipeLerp += deltaTime / _wipeDuration;
        if (_wipeLerp >= 1f)
        {
            EndWipe();
            return;
        }
        ApplyWipeSlice(MenuDioramaRules.EvaluateWipe(_wipeLerp, _wipeExponent, _wipeFromRight));
    }

    public void EndWipe()
    {
        _wiping = false;
        if (WipeOverlay != null)
        {
            WipeOverlay.texture = null;
            WipeOverlay.enabled = false;
        }
        ReleaseRenderTexture(ref _wipeSnapshotRT);
    }

    private void ApplyWipeSlice(WipeSlice slice)
    {
        if (WipeOverlay == null) return;
        if (WipeOpaqueMaterial != null)
        {
            WipeOverlay.material = WipeOpaqueMaterial;
        }
        else
        {
            if (_wipeFallbackMaterial == null)
            {
                var shader = Shader.Find("UI/MenuWipeOpaque");
                if (shader != null)
                    _wipeFallbackMaterial = new Material(shader) { name = "MenuWipeOpaque_Fallback", hideFlags = HideFlags.HideAndDontSave };
            }
            if (_wipeFallbackMaterial != null)
                WipeOverlay.material = _wipeFallbackMaterial;
        }

        var rect = WipeOverlay.rectTransform;
        rect.anchorMin = new Vector2(slice.AnchorMinX, 0f);
        rect.anchorMax = new Vector2(slice.AnchorMaxX, 1f);
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
        rect.sizeDelta = Vector2.zero;

        WipeOverlay.uvRect = new Rect(slice.UvX, 0f, slice.UvWidth, 1f);
        WipeOverlay.texture = _wipeSnapshotRT;
        WipeOverlay.color = Color.white;
        WipeOverlay.raycastTarget = false;
        WipeOverlay.enabled = true;
    }

    private void CaptureSnapshot(MenuDioramaMode sourceMode)
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
        {
            ReleaseRenderTexture(ref _wipeSnapshotRT);
            return;
        }

        Camera sourceCamera = sourceMode == MenuDioramaMode.Terminus ? MainCamera : ProfitsRisingCamera;
        if (sourceCamera == null)
        {
            ReleaseRenderTexture(ref _wipeSnapshotRT);
            return;
        }

        int width = Mathf.Max(sourceCamera.pixelWidth > 0 ? sourceCamera.pixelWidth : Screen.width, 64);
        int height = Mathf.Max(sourceCamera.pixelHeight > 0 ? sourceCamera.pixelHeight : Screen.height, 64);
        RenderTextureFormat format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
            ? RenderTextureFormat.ARGBHalf
            : RenderTextureFormat.DefaultHDR;

        if (_wipeSnapshotRT == null || _wipeSnapshotRT.width != width || _wipeSnapshotRT.height != height || _wipeSnapshotRT.format != format)
        {
            ReleaseRenderTexture(ref _wipeSnapshotRT);
            _wipeSnapshotRT = new RenderTexture(width, height, 24, format, RenderTextureReadWrite.Linear)
            {
                name = "MenuDioramaWipeSnapshot",
                filterMode = FilterMode.Bilinear
            };
            _wipeSnapshotRT.Create();
        }

        var prevTarget = sourceCamera.targetTexture;
        var prevEnabled = sourceCamera.enabled;
        try
        {
            sourceCamera.targetTexture = _wipeSnapshotRT;
            sourceCamera.enabled = true;
            sourceCamera.Render();
        }
        finally
        {
            sourceCamera.targetTexture = prevTarget;
            sourceCamera.enabled = prevEnabled;
        }
    }

    private void ApplyModeVisibility(MenuDioramaMode mode)
    {
        bool isTerminus = mode == MenuDioramaMode.Terminus;
        if (TerminusDiorama != null) TerminusDiorama.SetActive(isTerminus);
        if (ProfitsRisingDiorama != null) ProfitsRisingDiorama.SetActive(!isTerminus);

        // Keep MainCamera GameObject active so its AudioListener remains alive across modes.
        if (MainCamera != null) MainCamera.enabled = isTerminus;
        if (CloudRenderer != null) CloudRenderer.enabled = isTerminus;
        if (Stardust != null) Stardust.enabled = isTerminus;
        if (TerminusSunLight != null) TerminusSunLight.enabled = isTerminus;

        if (ProfitsRisingCamera != null) ProfitsRisingCamera.enabled = !isTerminus;
    }

    private void EnsureTerminusBuilt()
    {
        if (_terminusBuilt) return;
        if (ShipPivot == null && TerminusPlanetoid == null) return;

        if (_shipVisualRoot == null)
            BuildShipVisual();

        if (TerminusPlanetoid != null && !_planetBaked)
        {
            _planetBaker ??= new DioramaPlanetBaker();
            _planetBaker.BakeAndApply(TerminusPlanetoid, "terminus-menu-planetoid", 80f, isPlanetoid: true);
            _planetBaked = true;
        }

        _terminusBuilt = _shipVisualRoot != null || _planetBaked;
    }

    private void BuildShipVisual()
    {
        var shipPrefab = ResolveShipPrefab(_progression?.HasReachedNibuShip() ?? false);
        if (shipPrefab != null && ShipPivot != null)
            _shipVisualRoot = BuildVisualHull(shipPrefab, ShipPivot);
    }

    private void DestroyShipVisual()
    {
        if (_shipVisualRoot != null)
        {
            Discard(_shipVisualRoot);
            _shipVisualRoot = null;
        }
        _terminusBuilt = false;
    }

    private void UpdateTerminusRig()
    {
        float fov = MainCamera != null ? MainCamera.fieldOfView : MenuDioramaRules.DefaultTerminusFovDegrees;
        float aspect = MainCamera != null && MainCamera.aspect > 0.1f ? MainCamera.aspect : MenuDioramaRules.DefaultTerminusAspect;
        float near = MainCamera != null ? MainCamera.nearClipPlane : MenuDioramaRules.DefaultTerminusNearClip;
        float far = MainCamera != null ? MainCamera.farClipPlane : MenuDioramaRules.DefaultTerminusFarClip;

        var pose = MenuDioramaRules.ComputeTerminusRig(_orbitAngle, fov, aspect, near, far);

        if (SunTransform != null)
            SunTransform.position = pose.SunPosition.ToUnity();

        if (MainCamera != null)
        {
            MainCamera.transform.SetPositionAndRotation(
                pose.CameraPosition.ToUnity(),
                Quaternion.LookRotation(pose.CameraForward.ToUnity(), pose.CameraUp.ToUnity()));
        }

        if (ShipPivot != null)
        {
            ShipPivot.SetPositionAndRotation(
                pose.ShipPosition.ToUnity(),
                Quaternion.LookRotation(pose.ShipForward.ToUnity(), pose.ShipUp.ToUnity()));
        }

        if (TerminusPlanetoid != null)
            TerminusPlanetoid.transform.position = pose.PlanetoidPosition.ToUnity();

        if (TerminusSunLight != null)
        {
            Vector3 keyDir = (pose.ShipPosition.ToUnity() - pose.SunPosition.ToUnity()).normalized;
            if (keyDir.sqrMagnitude > 1e-4f)
                TerminusSunLight.transform.rotation = Quaternion.LookRotation(keyDir, Vector3.up);
            TerminusSunLight.intensity = SunKeyIntensity;
        }
    }

    public static GameObject BuildVisualHull(GameObject prefab, Transform parent = null)
    {
        if (prefab == null) return null;

        var root = new GameObject(prefab.name + "_VisualHull");
        if (parent != null)
            root.transform.SetParent(parent, false);
        root.transform.localPosition = Vector3.zero;
        root.transform.localRotation = Quaternion.identity;
        root.transform.localScale = Vector3.one;
        root.layer = 0;

        int minimapLayer = LayerMask.NameToLayer("Minimap");
        int shieldLayer = LayerMask.NameToLayer("Shield");

        foreach (Transform child in prefab.transform)
            CopyVisualSubtree(child, root.transform, minimapLayer, shieldLayer);

        return root;
    }

    private static bool CopyVisualSubtree(Transform source, Transform targetParent, int minimapLayer, int shieldLayer)
    {
        if (source == null || !source.gameObject.activeSelf) return false;
        if (string.Equals(source.name, "Icon", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(source.name, "Shield", StringComparison.OrdinalIgnoreCase)) return false;
        int layer = source.gameObject.layer;
        if ((minimapLayer >= 0 && layer == minimapLayer) || (shieldLayer >= 0 && layer == shieldLayer))
            return false;

        var mf = source.GetComponent<MeshFilter>();
        var mr = source.GetComponent<MeshRenderer>();
        bool hasVisualMesh = mf != null && mf.sharedMesh != null && mr != null && mr.enabled;

        var node = new GameObject(source.name);
        node.transform.SetParent(targetParent, false);
        node.transform.localPosition = source.localPosition;
        node.transform.localRotation = source.localRotation;
        node.transform.localScale = source.localScale;
        node.layer = 0;

        if (hasVisualMesh)
        {
            var copyFilter = node.AddComponent<MeshFilter>();
            copyFilter.sharedMesh = mf.sharedMesh;
            var copyRenderer = node.AddComponent<MeshRenderer>();
            copyRenderer.sharedMaterials = mr.sharedMaterials;
            copyRenderer.shadowCastingMode = mr.shadowCastingMode;
            copyRenderer.receiveShadows = mr.receiveShadows;
        }

        bool anyChildVisual = false;
        foreach (Transform child in source)
        {
            if (CopyVisualSubtree(child, node.transform, minimapLayer, shieldLayer))
                anyChildVisual = true;
        }

        if (!hasVisualMesh && !anyChildVisual)
        {
            Discard(node);
            return false;
        }
        return true;
    }

    public void StepProfitsRising(float dt)
    {
        EnsureProfitsHierarchy();
        EnsureProfitsGpuResources();
        if (ProfitsRisingCamera == null) return;

        ConfigureProfitsCamera();
        UpdateProfitsCameraPose();
        UpdateProfitsSimulationAndIcons();
        RenderProfitsIsolines();
    }

    private void ConfigureProfitsCamera()
    {
        ProfitsRisingCamera.orthographic = false;
        ProfitsRisingCamera.allowHDR = true;
        ProfitsRisingCamera.allowMSAA = false;
        ProfitsRisingCamera.cullingMask = 1 << MinimapLayer;
        ProfitsRisingCamera.clearFlags = CameraClearFlags.SolidColor;
        ProfitsRisingCamera.backgroundColor = Settings != null
            ? Settings.TacticalBackground
            : new Color(0.02f, 0.03f, 0.05f, 1f);
        ProfitsRisingCamera.nearClipPlane = 1f;
        ProfitsRisingCamera.farClipPlane = 5000f;
        ProfitsRisingCamera.fieldOfView = 38f;
    }

    private void UpdateProfitsCameraPose()
    {
        float pitch = Settings != null ? Settings.TacticalPitch : 55f;
        float yaw = -18f + Mathf.Sin(_dioramaTime * 0.04f) * 8f;
        Quaternion rot = Quaternion.Euler(pitch, yaw, 0f);
        Vector3 focus = new Vector3(-40f, 0f, 20f);
        Vector3 camPos = focus - (rot * Vector3.forward) * 980f;
        ProfitsRisingCamera.transform.SetPositionAndRotation(camPos, rot);

        if (_isolineQuad != null)
        {
            float dist = Mathf.Max(ProfitsRisingCamera.farClipPlane - 200f, 100f);
            float halfH = Mathf.Tan(ProfitsRisingCamera.fieldOfView * 0.5f * Mathf.Deg2Rad) * dist * 1.1f;
            float aspect = ProfitsRisingCamera.aspect > 0.1f ? ProfitsRisingCamera.aspect : 16f / 9f;
            _isolineQuad.localPosition = new Vector3(0f, 0f, dist);
            _isolineQuad.localRotation = Quaternion.identity;
            _isolineQuad.localScale = new Vector3(halfH * 2f * aspect, halfH * 2f, 1f);
        }
    }

    private void EnsureProfitsHierarchy()
    {
        if (_profitsHierarchyBuilt) return;
        _profitsHierarchyBuilt = true;

        _quadMesh = CreateQuadMesh();
        _ringMesh = CreateRingMesh(36);
        _orderMesh = new Mesh { name = "ProfitsRisingOrders" };

        var parent = ProfitsRisingDiorama != null ? ProfitsRisingDiorama.transform : transform;
        var rootGo = new GameObject("ProfitsRisingRuntime");
        rootGo.transform.SetParent(parent, false);
        rootGo.layer = MinimapLayer;
        _profitsRoot = rootGo.transform;

        if (IsolineCompositeMaterial != null)
        {
            _isolineMaterialInstance = new Material(IsolineCompositeMaterial)
            {
                name = "MenuIsolineComposite_Runtime",
                renderQueue = IsolineRenderQueue
            };
        }
        else
        {
            var isoShader = Shader.Find("UI/MenuIsolineComposite");
            if (isoShader != null)
            {
                _isolineMaterialInstance = new Material(isoShader)
                {
                    name = "MenuIsolineComposite_Runtime",
                    renderQueue = IsolineRenderQueue
                };
            }
        }

        var quadGo = new GameObject("IsolineBackdropQuad");
        quadGo.layer = MinimapLayer;
        if (ProfitsRisingCamera != null)
            quadGo.transform.SetParent(ProfitsRisingCamera.transform, false);
        else
            quadGo.transform.SetParent(_profitsRoot, false);
        quadGo.AddComponent<MeshFilter>().sharedMesh = _quadMesh;
        var quadMr = quadGo.AddComponent<MeshRenderer>();
        quadMr.sharedMaterial = _isolineMaterialInstance;
        quadMr.shadowCastingMode = ShadowCastingMode.Off;
        quadMr.receiveShadows = false;
        _isolineQuad = quadGo.transform;

        var overlayShader = Shader.Find("Sprites/Default");
        if (overlayShader != null)
        {
            _overlayMaterial = new Material(overlayShader) { name = "ProfitsRisingOverlay" };
            _overlayMaterial.renderQueue = 3010;
        }

        _starIcon = CreateIcon("SunIcon", SunIconMaterial, new Color(1f, 0.92f, 0.72f, 1f), 64f, _profitsRoot);
        _planetIcons[0] = CreateIcon("PlanetIcon_0", PlanetIconMaterial, new Color(0.55f, 0.80f, 1f, 1f), 34f, _profitsRoot);
        _planetIcons[1] = CreateIcon("PlanetIcon_1", PlanetIconMaterial, new Color(0.85f, 0.65f, 0.45f, 1f), 28f, _profitsRoot);
        _stationIcon = CreateIcon("StationIcon", OrbitalIconMaterial, new Color(0.25f, 0.95f, 0.92f, 1f), 32f, _profitsRoot);

        var ringGo = new GameObject("StationRing");
        ringGo.layer = MinimapLayer;
        ringGo.transform.SetParent(_profitsRoot, false);
        ringGo.AddComponent<MeshFilter>().sharedMesh = _ringMesh;
        var ringMr = ringGo.AddComponent<MeshRenderer>();
        if (_overlayMaterial != null)
        {
            var ringMat = new Material(_overlayMaterial) { name = "StationRing_Runtime" };
            ringMat.SetColor(ColorId, new Color(0.20f, 0.95f, 1f, 0.85f));
            _ownedMaterials.Add(ringMat);
            ringMr.sharedMaterial = ringMat;
        }
        ringMr.shadowCastingMode = ShadowCastingMode.Off;
        ringMr.receiveShadows = false;
        _stationRing = ringGo.transform;

        for (int i = 0; i < FreighterCount; i++)
            _freighters[i] = CreateIcon("Freighter_" + i, ShipIconMaterial, new Color(0.30f, 0.85f, 0.95f, 1f), 18f, _profitsRoot);
        for (int i = 0; i < EscortCount; i++)
            _escorts[i] = CreateIcon("Escort_" + i, ShipIconMaterial, new Color(0.25f, 0.95f, 0.45f, 1f), 20f, _profitsRoot);
        for (int i = 0; i < RaiderCount; i++)
            _raiders[i] = CreateIcon("Raider_" + i, ShipIconMaterial, new Color(1f, 0.28f, 0.24f, 1f), 20f, _profitsRoot);

        var ordersGo = new GameObject("TacticalOrders");
        ordersGo.layer = MinimapLayer;
        ordersGo.transform.SetParent(_profitsRoot, false);
        ordersGo.AddComponent<MeshFilter>().sharedMesh = _orderMesh;
        var ordersMr = ordersGo.AddComponent<MeshRenderer>();
        ordersMr.sharedMaterial = _overlayMaterial;
        ordersMr.shadowCastingMode = ShadowCastingMode.Off;
        ordersMr.receiveShadows = false;
    }

    private Transform CreateIcon(string name, Material template, Color tint, float scale, Transform parent)
    {
        var go = new GameObject(name);
        go.layer = MinimapLayer;
        go.transform.SetParent(parent, false);
        go.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        go.transform.localScale = Vector3.one * scale;
        go.AddComponent<MeshFilter>().sharedMesh = _quadMesh;
        var mr = go.AddComponent<MeshRenderer>();
        if (template != null)
        {
            var mat = new Material(template) { name = name + "_Runtime" };
            if (mat.HasProperty(ColorId)) mat.SetColor(ColorId, tint);
            _ownedMaterials.Add(mat);
            mr.sharedMaterial = mat;
        }
        mr.shadowCastingMode = ShadowCastingMode.Off;
        mr.receiveShadows = false;
        return go.transform;
    }

    private void EnsureProfitsGpuResources()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
        if (IsolineExtract == null || IsolineRender == null) return;

        int segCap = Settings != null && Settings.MapIsolines.SegmentCapacity > 0
            ? Settings.MapIsolines.SegmentCapacity
            : 16384;
        int poolCap = Settings != null && Settings.MapIsolines.PoolCapacity > 0
            ? Settings.MapIsolines.PoolCapacity
            : 65536;

        if (_isolineRenderer == null)
        {
            _isolineRenderer = new IsolineRenderer(IsolineExtract, IsolineRender, segCap, poolCap);
            _isolineCmd = new CommandBuffer { name = "ProfitsRisingIsolines" };
        }

        if (_wellsBuffer == null)
            _wellsBuffer = new ComputeBuffer(WellCount, System.Runtime.InteropServices.Marshal.SizeOf<GravityLowering.TermRecord>());

        int w = Mathf.Max(ProfitsRisingCamera != null && ProfitsRisingCamera.pixelWidth > 0 ? ProfitsRisingCamera.pixelWidth : Screen.width, 64);
        int h = Mathf.Max(ProfitsRisingCamera != null && ProfitsRisingCamera.pixelHeight > 0 ? ProfitsRisingCamera.pixelHeight : Screen.height, 64);

        if (_isolineTarget == null || _isolineTarget.width != w || _isolineTarget.height != h)
        {
            ReleaseRenderTexture(ref _isolineTarget);
            _isolineTarget = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                enableRandomWrite = true,
                name = "ProfitsRisingIsolineTarget",
                filterMode = FilterMode.Bilinear
            };
            _isolineTarget.Create();
        }

        if (_isolineMaterialInstance != null)
            _isolineMaterialInstance.SetTexture(DetailTexId, _isolineTarget);
    }

    private void UpdateProfitsSimulationAndIcons()
    {
        float t = _dioramaTime;
        Vector2 starPos = new Vector2(-120f, 30f);
        float p1Angle = t * 0.09f + 0.6f;
        float p2Angle = -t * 0.055f + 2.5f;
        Vector2 p1Pos = starPos + new Vector2(Mathf.Cos(p1Angle), Mathf.Sin(p1Angle)) * 270f;
        Vector2 p2Pos = starPos + new Vector2(Mathf.Cos(p2Angle), Mathf.Sin(p2Angle)) * 460f;

        _terms[0] = new GravityLowering.TermRecord
        {
            Position = starPos,
            Strength = 80f,
            Softening = 42f,
            Inner = 0f,
            Outer = float.PositiveInfinity,
            Reference = 80f * 0.5f * Mathf.Log(1200f * 1200f + 42f * 42f)
        };
        _terms[1] = new GravityLowering.TermRecord
        {
            Position = p1Pos,
            Strength = 42f,
            Softening = 20f,
            Inner = 0f,
            Outer = 260f,
            Reference = 0f
        };
        _terms[2] = new GravityLowering.TermRecord
        {
            Position = p2Pos,
            Strength = 30f,
            Softening = 18f,
            Inner = 0f,
            Outer = 220f,
            Reference = 0f
        };

        if (_wellsBuffer != null)
            _wellsBuffer.SetData(_terms);

        if (_starIcon != null)
            _starIcon.position = new Vector3(starPos.x, 0f, starPos.y);
        if (_planetIcons[0] != null)
            _planetIcons[0].position = new Vector3(p1Pos.x, 0f, p1Pos.y);
        if (_planetIcons[1] != null)
            _planetIcons[1].position = new Vector3(p2Pos.x, 0f, p2Pos.y);

        float stAngle = t * 0.22f + 1.1f;
        Vector2 stationPos = p1Pos + new Vector2(Mathf.Cos(stAngle), Mathf.Sin(stAngle)) * 74f;
        if (_stationIcon != null)
            _stationIcon.position = new Vector3(stationPos.x, 0.1f, stationPos.y);
        if (_stationRing != null)
        {
            _stationRing.position = new Vector3(stationPos.x, 0.12f, stationPos.y);
            _stationRing.localScale = Vector3.one * 46f;
        }

        _orderVerts.Clear();
        _orderColors.Clear();
        _orderIndices.Clear();

        Color moveColor = new Color(0.15f, 0.9f, 0.85f, 0.85f);
        Color focusColor = new Color(1f, 0.25f, 0.25f, 0.9f);
        const float orderY = 0.21f;

        for (int i = 0; i < FreighterCount; i++)
        {
            float phase = Mathf.PingPong(t * 0.12f + i * 0.5f, 1f);
            float arc = Mathf.Sin(phase * Mathf.PI) * 35f * (i == 0 ? 1f : -1f);
            Vector2 dir = (p2Pos - stationPos).normalized;
            Vector2 perp = new Vector2(-dir.y, dir.x);
            Vector2 pos = Vector2.Lerp(stationPos, p2Pos, phase) + perp * arc;
            float heading = Mathf.Atan2(dir.x, dir.y) * Mathf.Rad2Deg + (Mathf.FloorToInt(t * 0.12f + i * 0.5f) % 2 == 1 ? 180f : 0f);
            if (_freighters[i] != null)
            {
                _freighters[i].SetPositionAndRotation(
                    new Vector3(pos.x, 0.2f, pos.y),
                    Quaternion.Euler(90f, heading, 0f));
            }
            Vector2 dest = (Mathf.FloorToInt(t * 0.12f + i * 0.5f) % 2 == 0) ? p2Pos : stationPos;
            AddOrderLine(pos, dest, orderY, moveColor);
        }

        for (int i = 0; i < RaiderCount; i++)
        {
            float rAngle = t * 0.14f + i * (Mathf.PI * 2f / RaiderCount) + 0.4f;
            float rDist = 330f + Mathf.Sin(t * 0.45f + i) * 55f;
            Vector2 rPos = starPos + new Vector2(Mathf.Cos(rAngle), Mathf.Sin(rAngle)) * rDist;
            Vector2 toStation = (stationPos - rPos).normalized;
            float rHeading = Mathf.Atan2(toStation.x, toStation.y) * Mathf.Rad2Deg;
            if (_raiders[i] != null)
            {
                _raiders[i].SetPositionAndRotation(
                    new Vector3(rPos.x, 0.2f, rPos.y),
                    Quaternion.Euler(90f, rHeading, 0f));
            }

            if (i < EscortCount && _escorts[i] != null)
            {
                float ePhase = Mathf.Sin(t * 0.6f + i * 1.3f) * 0.5f + 0.5f;
                Vector2 escortOrbit = Vector2.Lerp(stationPos, rPos, 0.35f + 0.25f * ePhase);
                Vector2 eDir = (rPos - escortOrbit).normalized;
                float eHeading = Mathf.Atan2(eDir.x, eDir.y) * Mathf.Rad2Deg;
                _escorts[i].SetPositionAndRotation(
                    new Vector3(escortOrbit.x, 0.2f, escortOrbit.y),
                    Quaternion.Euler(90f, eHeading, 0f));
                AddOrderLine(escortOrbit, rPos, orderY, focusColor);
                AddFocusReticle(rPos, orderY, 14f, focusColor);
            }
        }

        if (_orderMesh != null)
        {
            _orderMesh.Clear();
            if (_orderVerts.Count > 0)
            {
                _orderMesh.SetVertices(_orderVerts);
                _orderMesh.SetColors(_orderColors);
                _orderMesh.SetIndices(_orderIndices, MeshTopology.Lines, 0);
                _orderMesh.RecalculateBounds();
            }
        }
    }

    private void AddOrderLine(Vector2 a, Vector2 b, float y, Color color)
    {
        int idx = _orderVerts.Count;
        _orderVerts.Add(new Vector3(a.x, y, a.y));
        _orderVerts.Add(new Vector3(b.x, y, b.y));
        _orderColors.Add(color);
        _orderColors.Add(color);
        _orderIndices.Add(idx);
        _orderIndices.Add(idx + 1);
    }

    private void AddFocusReticle(Vector2 center, float y, float radius, Color color)
    {
        Vector3 n = new Vector3(center.x, y, center.y + radius);
        Vector3 e = new Vector3(center.x + radius, y, center.y);
        Vector3 s = new Vector3(center.x, y, center.y - radius);
        Vector3 w = new Vector3(center.x - radius, y, center.y);
        int idx = _orderVerts.Count;
        _orderVerts.Add(n);
        _orderVerts.Add(e);
        _orderVerts.Add(s);
        _orderVerts.Add(w);
        _orderColors.Add(color);
        _orderColors.Add(color);
        _orderColors.Add(color);
        _orderColors.Add(color);
        _orderIndices.Add(idx); _orderIndices.Add(idx + 1);
        _orderIndices.Add(idx + 1); _orderIndices.Add(idx + 2);
        _orderIndices.Add(idx + 2); _orderIndices.Add(idx + 3);
        _orderIndices.Add(idx + 3); _orderIndices.Add(idx);
    }

    private void RenderProfitsIsolines()
    {
        if (_isolineRenderer == null || _isolineTarget == null || _wellsBuffer == null || _isolineCmd == null) return;

        ComputeGroundLattice(out Vector2 origin, out Vector2 perTexel, out Vector2Int gridSize);
        var terms = new GravityLowering.GravityTerms(_wellsBuffer, WellCount, 1f);
        var levels = new IsolineExtractor.IsolineLevels(0f, StarContourRange, SlopeEpsilon);
        var look = Settings != null ? Settings.MapIsolines.Look : IsolineLook.Default;
        Matrix4x4 viewProj = GL.GetGPUProjectionMatrix(ProfitsRisingCamera.projectionMatrix, true) * ProfitsRisingCamera.worldToCameraMatrix;

        _isolineCmd.Clear();
        _isolineRenderer.Record(_isolineCmd, in terms, origin, perTexel, gridSize, levels, viewProj, _isolineTarget, in look, _dioramaTime);
        Graphics.ExecuteCommandBuffer(_isolineCmd);
    }

    private void ComputeGroundLattice(out Vector2 origin, out Vector2 perTexel, out Vector2Int size)
    {
        Vector3 camPos = ProfitsRisingCamera.transform.position;
        Vector3 camFwd = ProfitsRisingCamera.transform.forward;
        float centerT = camFwd.y < -0.05f ? -camPos.y / camFwd.y : 900f;
        Vector3 groundCenter = camPos + camFwd * Mathf.Clamp(centerT, 100f, 1500f);

        ProfitsRisingCamera.CalculateFrustumCorners(new Rect(0f, 0f, 1f, 1f), 1f, Camera.MonoOrStereoscopicEye.Mono, _frustumCorners);
        float minX = float.MaxValue, maxX = float.MinValue;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        for (int i = 0; i < 4; i++)
        {
            Vector3 dir = ProfitsRisingCamera.transform.TransformVector(_frustumCorners[i]).normalized;
            float t = dir.y < -0.08f ? -camPos.y / dir.y : ArenaGroundSize;
            t = Mathf.Clamp(t, 10f, ArenaGroundSize);
            Vector3 hit = camPos + dir * t;
            hit.x = Mathf.Clamp(hit.x, groundCenter.x - ArenaGroundSize, groundCenter.x + ArenaGroundSize);
            hit.z = Mathf.Clamp(hit.z, groundCenter.z - ArenaGroundSize, groundCenter.z + ArenaGroundSize);
            minX = Mathf.Min(minX, hit.x);
            maxX = Mathf.Max(maxX, hit.x);
            minZ = Mathf.Min(minZ, hit.z);
            maxZ = Mathf.Max(maxZ, hit.z);
        }

        float spanX = Mathf.Max(maxX - minX, 200f);
        float spanZ = Mathf.Max(maxZ - minZ, 200f);
        float step = Mathf.Max(spanX / LatticeSamples, spanZ / LatticeSamples);
        origin = new Vector2(Mathf.Floor(minX / step) * step, Mathf.Floor(minZ / step) * step);
        perTexel = new Vector2(step, step);
        int nx = Mathf.Clamp(Mathf.CeilToInt(spanX / step) + 2, 16, 192);
        int ny = Mathf.Clamp(Mathf.CeilToInt(spanZ / step) + 2, 16, 192);
        size = new Vector2Int(nx, ny);
    }

    private void ReleaseProfitsRisingGpuResources()
    {
        if (_isolineQuad != null)
        {
            var mr = _isolineQuad.GetComponent<MeshRenderer>();
            if (mr != null && _isolineMaterialInstance != null)
                _isolineMaterialInstance.SetTexture(DetailTexId, null);
        }

        _isolineRenderer?.Release();
        _isolineRenderer = null;

        _isolineCmd?.Release();
        _isolineCmd = null;

        _wellsBuffer?.Release();
        _wellsBuffer = null;

        ReleaseRenderTexture(ref _isolineTarget);
    }

    private void DestroyProfitsHierarchy()
    {
        if (_isolineMaterialInstance != null)
        {
            Discard(_isolineMaterialInstance);
            _isolineMaterialInstance = null;
        }
        for (int i = 0; i < _ownedMaterials.Count; i++)
        {
            if (_ownedMaterials[i] != null)
                Discard(_ownedMaterials[i]);
        }
        _ownedMaterials.Clear();

        if (_overlayMaterial != null)
        {
            Discard(_overlayMaterial);
            _overlayMaterial = null;
        }
        if (_quadMesh != null) { Discard(_quadMesh); _quadMesh = null; }
        if (_ringMesh != null) { Discard(_ringMesh); _ringMesh = null; }
        if (_orderMesh != null) { Discard(_orderMesh); _orderMesh = null; }

        if (_isolineQuad != null) { Discard(_isolineQuad.gameObject); _isolineQuad = null; }
        if (_profitsRoot != null) { Discard(_profitsRoot.gameObject); _profitsRoot = null; }
        _profitsHierarchyBuilt = false;
    }

    private static Mesh CreateQuadMesh()
    {
        var mesh = new Mesh { name = "DioramaQuad" };
        mesh.SetVertices(new[]
        {
            new Vector3(-0.5f, -0.5f, 0f),
            new Vector3(0.5f, -0.5f, 0f),
            new Vector3(0.5f, 0.5f, 0f),
            new Vector3(-0.5f, 0.5f, 0f),
        });
        mesh.SetUVs(0, new[]
        {
            new Vector2(0f, 0f),
            new Vector2(1f, 0f),
            new Vector2(1f, 1f),
            new Vector2(0f, 1f),
        });
        mesh.SetIndices(new[] { 0, 2, 1, 0, 3, 2 }, MeshTopology.Triangles, 0);
        mesh.RecalculateBounds();
        return mesh;
    }

    private static Mesh CreateRingMesh(int segments)
    {
        var verts = new Vector3[segments];
        var indices = new int[segments * 2];
        for (int i = 0; i < segments; i++)
        {
            float a = i * (Mathf.PI * 2f / segments);
            verts[i] = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            indices[i * 2] = i;
            indices[i * 2 + 1] = (i + 1) % segments;
        }
        var mesh = new Mesh { name = "DioramaRing" };
        mesh.SetVertices(verts);
        mesh.SetIndices(indices, MeshTopology.Lines, 0);
        mesh.RecalculateBounds();
        return mesh;
    }

    private static void ReleaseRenderTexture(ref RenderTexture rt)
    {
        if (rt == null) return;
        if (rt.IsCreated()) rt.Release();
        Discard(rt);
        rt = null;
    }

    private static void Discard(Object obj)
    {
        if (obj == null) return;
        if (Application.isPlaying)
            Object.Destroy(obj);
        else
            Object.DestroyImmediate(obj);
    }
}
