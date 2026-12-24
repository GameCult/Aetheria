/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using CultMath.UnityBridge;
using GameCult.Caching;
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
    private const int HologramRenderQueue = 3000;
    private const int LatticeSamples = 256;
    private const int InstancingBatchSize = 1023;
    private const float SlopeEpsilon = 1e-3f;
    private const float ProfitsDepthScale = 1f;
    private const float ProfitsSimTimeScale = 0.25f;
    private const float ProfitsFovDegrees = 38f;
    private const float ProfitsPitchDegrees = 14f;
    private const float ProfitsFarClip = 8000f;
    private const float IdleRespawnCheckSeconds = 5f;

    private static readonly int DetailTexId = Shader.PropertyToID("_DetailTex");
    private static readonly int ColorId = Shader.PropertyToID("_Color");
    private static readonly int FadeParamsId = Shader.PropertyToID("_FadeParams");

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
    public float SunKeyIntensity = 2.4f;

    [Header("Profits Rising Diorama")]
    public GameObject ProfitsRisingDiorama;
    public Camera ProfitsRisingCamera;
    public GameSettings Settings;
    public ComputeShader IsolineExtract;
    public ComputeShader IsolineRender;
    public Material IsolineCompositeMaterial;
    public Material HologramMaterial;
    public GameObject AlternateShipPrefab;
    public GameObject StationZenithPrefab;
    public GameObject StationPlanetOutpostPrefab;
    public GameObject StationAsteroidOutpostPrefab;
    public GameObject TurretPrefab;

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
    public Zone RuntimeProfitsZone => _profitsZone;
    public Vector4 RuntimeProfitsFadeParams => _profitsFadeParams;
    public int ProfitsHoloEntityCount => _holoEntities.Count;
    public int ProfitsBeltInstanceCount { get; private set; }
    public bool ProfitsHasFlatIconQuads
    {
        get
        {
            Transform root = _profitsRoot != null
                ? _profitsRoot
                : (ProfitsRisingDiorama != null ? ProfitsRisingDiorama.transform.Find("ProfitsRisingRuntime") : null);
            if (root == null) return false;

            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (r is SpriteRenderer) return true;
                if (r.gameObject.name == "IsolineBackdropQuad") continue;

                var mats = r.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    var mat = mats[i];
                    if (mat == null || mat.shader == null) continue;
                    string shaderName = mat.shader.name;
                    if (shaderName == "UI/MenuHologram3D" || shaderName == "UI/MenuIsolineComposite")
                        continue;
                    if (shaderName.StartsWith("UI/", StringComparison.Ordinal) ||
                        shaderName.StartsWith("Sprites/", StringComparison.Ordinal))
                        return true;
                }

                var mf = r.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null)
                {
                    var mesh = mf.sharedMesh;
                    if (mesh == _quadMesh ||
                        string.Equals(mesh.name, "Quad", StringComparison.Ordinal) ||
                        (mesh.vertexCount == 4 && mesh.bounds.size.z <= 1e-4f &&
                         r.gameObject.name.IndexOf("Icon", StringComparison.OrdinalIgnoreCase) >= 0))
                        return true;
                }
            }
            return false;
        }
    }
    public string CatalogPathOverride { get; set; }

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
    private ComputeBuffer _profitsWellBuffer;

    private CultCache _catalogCache;
    private ItemManager _profitsItemManager;
    private Galaxy _profitsGalaxy;
    private Zone _profitsZone;
    private bool _catalogMissing;
    private bool _profitsSimulationFailed;
    private int _initialShowcaseShips;
    private float _respawnTimer;
    private bool _profitsRespawnDone;
    private Vector4 _profitsFadeParams;

    private bool _profitsHierarchyBuilt;
    private Material _isolineMaterialInstance;
    private Material _hologramMaterialInstance;
    private MaterialPropertyBlock _holoPropBlock;
    private MaterialPropertyBlock _beltPropBlock;
    private Mesh _quadMesh;
    private Mesh _sphereMesh;
    private Mesh _rockMesh;
    private Mesh _ringMesh;
    private Mesh _lineMesh;
    private Transform _profitsRoot;
    private Transform _isolineQuad;

    private readonly Dictionary<CultRecordKey, (GameObject Body, GameObject Ring)> _holoBodies = new Dictionary<CultRecordKey, (GameObject, GameObject)>();
    private readonly Dictionary<Entity, (GameObject Root, MeshRenderer[] Renderers)> _holoEntities = new Dictionary<Entity, (GameObject, MeshRenderer[])>();
    private readonly Dictionary<CultRecordKey, float4[]> _beltPoses = new Dictionary<CultRecordKey, float4[]>();
    private readonly List<Matrix4x4> _allBeltMatrices = new List<Matrix4x4>(2048);
    private readonly Matrix4x4[] _beltBatchMatrices = new Matrix4x4[InstancingBatchSize];

    private readonly List<Vector3> _lineVerts = new List<Vector3>(512);
    private readonly List<Color> _lineColors = new List<Color>(512);
    private readonly List<int> _lineIndices = new List<int>(512);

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
        DisposeProfitsSimulation();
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
            StepProfitsRising(0f, submitBelts: false);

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
            if (sourceMode == MenuDioramaMode.ProfitsRising)
                SubmitProfitsBeltInstances();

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

    public static GameObject BuildVisualHull(GameObject prefab, Transform parent = null, int layer = 0, Material overrideMaterial = null)
    {
        if (prefab == null) return null;

        var root = new GameObject(prefab.name + "_VisualHull");
        if (parent != null)
            root.transform.SetParent(parent, false);
        root.transform.localPosition = Vector3.zero;
        root.transform.localRotation = Quaternion.identity;
        root.transform.localScale = Vector3.one;
        root.layer = layer;

        int minimapLayer = LayerMask.NameToLayer("Minimap");
        int shieldLayer = LayerMask.NameToLayer("Shield");

        foreach (Transform child in prefab.transform)
            CopyVisualSubtree(child, root.transform, minimapLayer, shieldLayer, layer, overrideMaterial);

        return root;
    }

    private static bool CopyVisualSubtree(Transform source, Transform targetParent, int minimapLayer, int shieldLayer, int targetLayer, Material overrideMaterial)
    {
        if (source == null || !source.gameObject.activeSelf) return false;
        if (string.Equals(source.name, "Icon", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(source.name, "Shield", StringComparison.OrdinalIgnoreCase)) return false;
        int sourceLayer = source.gameObject.layer;
        if ((minimapLayer >= 0 && sourceLayer == minimapLayer) || (shieldLayer >= 0 && sourceLayer == shieldLayer))
            return false;

        var mf = source.GetComponent<MeshFilter>();
        var mr = source.GetComponent<MeshRenderer>();
        bool hasVisualMesh = mf != null && mf.sharedMesh != null && mr != null && mr.enabled;

        var node = new GameObject(source.name);
        node.transform.SetParent(targetParent, false);
        node.transform.localPosition = source.localPosition;
        node.transform.localRotation = source.localRotation;
        node.transform.localScale = source.localScale;
        node.layer = targetLayer;

        if (hasVisualMesh)
        {
            var copyFilter = node.AddComponent<MeshFilter>();
            copyFilter.sharedMesh = mf.sharedMesh;
            var copyRenderer = node.AddComponent<MeshRenderer>();
            if (overrideMaterial != null)
            {
                int matCount = Mathf.Max(mr.sharedMaterials.Length, 1);
                var mats = new Material[matCount];
                for (int i = 0; i < matCount; i++) mats[i] = overrideMaterial;
                copyRenderer.sharedMaterials = mats;
                copyRenderer.shadowCastingMode = ShadowCastingMode.Off;
                copyRenderer.receiveShadows = false;
            }
            else
            {
                copyRenderer.sharedMaterials = mr.sharedMaterials;
                copyRenderer.shadowCastingMode = mr.shadowCastingMode;
                copyRenderer.receiveShadows = mr.receiveShadows;
            }
        }

        bool anyChildVisual = false;
        foreach (Transform child in source)
        {
            if (CopyVisualSubtree(child, node.transform, minimapLayer, shieldLayer, targetLayer, overrideMaterial))
                anyChildVisual = true;
        }

        if (!hasVisualMesh && !anyChildVisual)
        {
            Discard(node);
            return false;
        }
        return true;
    }

    public void StepProfitsRising(float dt, bool submitBelts = true)
    {
        EnsureProfitsHierarchy();
        EnsureProfitsGpuResources();
        if (ProfitsRisingCamera == null) return;

        ConfigureProfitsCamera();
        EnsureProfitsSimulation();

        float aspect = ProfitsRisingCamera.aspect > 0.1f ? ProfitsRisingCamera.aspect : MenuDioramaRules.DefaultTerminusAspect;
        if (_profitsZone == null)
        {
            var fallbackPose = MenuDioramaRules.ComputeProfitsRisingCamera(
                1200f, 50f, _dioramaTime, ProfitsFovDegrees, aspect, ProfitsPitchDegrees);
            _profitsFadeParams = new Vector4(fallbackPose.FadeCenter.x, fallbackPose.FadeCenter.y, fallbackPose.FadeStart, fallbackPose.FadeEnd);
            if (_hologramMaterialInstance != null)
                _hologramMaterialInstance.SetVector(FadeParamsId, _profitsFadeParams);
            ApplyProfitsCameraPose(fallbackPose);
            ClearIsolineTarget();
            return;
        }

        if (dt > 0f)
        {
            _profitsZone.Update(Mathf.Min(dt, 0.05f) * ProfitsSimTimeScale);
            if (_initialShowcaseShips > 0 && !_profitsRespawnDone)
            {
                _respawnTimer += dt;
                if (_respawnTimer >= IdleRespawnCheckSeconds)
                {
                    _respawnTimer = 0f;
                    if (_profitsZone.Entities.Count(e => e is Ship) == 0)
                    {
                        DisposeProfitsSimulation();
                        _profitsRespawnDone = true;
                        EnsureProfitsSimulation();
                        if (_profitsZone == null) return;
                    }
                }
            }
        }

        var terms = GravityLowering.Lower(_profitsZone, 0f, ref _profitsWellBuffer);
        float maxDepth = 0f;
        foreach (var kv in _profitsZone.PlanetInstances)
        {
            float2 p = DrawAhead.Orbit(_profitsZone, kv.Value.BodyData.Orbit.Key, 0f);
            maxDepth = Mathf.Max(maxDepth, -DrawAhead.Height(_profitsZone, p, 0f));
        }
        float contourRange = Mathf.Max(maxDepth, 1f);

        var camPose = MenuDioramaRules.ComputeProfitsRisingCamera(
            _profitsZone.PopulatedRadius, maxDepth, _dioramaTime, ProfitsFovDegrees, aspect, ProfitsPitchDegrees);
        _profitsFadeParams = new Vector4(camPose.FadeCenter.x, camPose.FadeCenter.y, camPose.FadeStart, camPose.FadeEnd);
        if (_hologramMaterialInstance != null)
            _hologramMaterialInstance.SetVector(FadeParamsId, _profitsFadeParams);

        ApplyProfitsCameraPose(camPose);
        UpdateProfitsHologramScene();
        if (submitBelts)
            SubmitProfitsBeltInstances();
        RenderProfitsIsolines(in terms, contourRange);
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
        ProfitsRisingCamera.farClipPlane = ProfitsFarClip;
        ProfitsRisingCamera.fieldOfView = ProfitsFovDegrees;
    }

    private void ApplyProfitsCameraPose(in ProfitsRisingCameraPose pose)
    {
        ProfitsRisingCamera.transform.SetPositionAndRotation(
            pose.CameraPosition.ToUnity(),
            Quaternion.LookRotation(pose.CameraForward.ToUnity(), pose.CameraUp.ToUnity()));

        if (_isolineQuad != null)
        {
            float dist = Mathf.Max(ProfitsRisingCamera.farClipPlane - 200f, 100f);
            float halfH = Mathf.Tan(ProfitsRisingCamera.fieldOfView * 0.5f * Mathf.Deg2Rad) * dist * 1.1f;
            float aspect = ProfitsRisingCamera.aspect > 0.1f ? ProfitsRisingCamera.aspect : MenuDioramaRules.DefaultTerminusAspect;
            _isolineQuad.localPosition = new Vector3(0f, 0f, dist);
            _isolineQuad.localRotation = Quaternion.identity;
            _isolineQuad.localScale = new Vector3(halfH * 2f * aspect, halfH * 2f, 1f);
        }
    }

    private void ClearIsolineTarget()
    {
        if (_isolineTarget == null || !_isolineTarget.IsCreated()) return;
        var prev = RenderTexture.active;
        RenderTexture.active = _isolineTarget;
        GL.Clear(false, true, Color.clear);
        RenderTexture.active = prev;
    }

    private void EnsureProfitsHierarchy()
    {
        if (_profitsHierarchyBuilt) return;
        _profitsHierarchyBuilt = true;

        _quadMesh = CreateQuadMesh();
        _sphereMesh = CreateSphereMesh(16, 12);
        _rockMesh = CreateRockMesh();
        _ringMesh = CreateRingMesh(48);
        _lineMesh = new Mesh { name = "ProfitsRisingLines" };
        _holoPropBlock ??= new MaterialPropertyBlock();
        _beltPropBlock ??= new MaterialPropertyBlock();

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
        if (_isolineMaterialInstance != null && _isolineMaterialInstance.HasProperty(ColorId))
            _isolineMaterialInstance.SetColor(ColorId, new Color(1f, 1f, 1f, 0.85f));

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

        if (HologramMaterial != null)
        {
            _hologramMaterialInstance = new Material(HologramMaterial)
            {
                name = "MenuHologram3D_Runtime",
                renderQueue = HologramRenderQueue,
                enableInstancing = true
            };
        }
        else
        {
            var holoShader = Shader.Find("UI/MenuHologram3D");
            if (holoShader != null)
            {
                _hologramMaterialInstance = new Material(holoShader)
                {
                    name = "MenuHologram3D_Runtime",
                    renderQueue = HologramRenderQueue,
                    enableInstancing = true
                };
            }
        }

        var linesGo = new GameObject("ProfitsRisingLines");
        linesGo.layer = MinimapLayer;
        linesGo.transform.SetParent(_profitsRoot, false);
        linesGo.AddComponent<MeshFilter>().sharedMesh = _lineMesh;
        var linesMr = linesGo.AddComponent<MeshRenderer>();
        linesMr.sharedMaterial = _hologramMaterialInstance;
        linesMr.shadowCastingMode = ShadowCastingMode.Off;
        linesMr.receiveShadows = false;
        _holoPropBlock.Clear();
        _holoPropBlock.SetColor(ColorId, Color.white);
        linesMr.SetPropertyBlock(_holoPropBlock);
    }

    private void EnsureProfitsGpuResources()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
        if (IsolineExtract == null || IsolineRender == null) return;

        int segCap = Settings != null && Settings.MapIsolines.SegmentCapacity > 0
            ? Settings.MapIsolines.SegmentCapacity
            : 65536;
        int poolCap = Settings != null && Settings.MapIsolines.PoolCapacity > 0
            ? Settings.MapIsolines.PoolCapacity
            : 262144;

        if (_isolineRenderer == null)
        {
            _isolineRenderer = new IsolineRenderer(IsolineExtract, IsolineRender, segCap, poolCap);
            _isolineCmd = new CommandBuffer { name = "ProfitsRisingIsolines" };
        }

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

    private void EnsureProfitsSimulation()
    {
        if (_profitsZone != null || _catalogMissing || _profitsSimulationFailed) return;
        if (Settings == null) return;

        string catalogPath = !string.IsNullOrWhiteSpace(CatalogPathOverride)
            ? CatalogPathOverride
            : ResolveDefaultCatalogPath();

        _catalogCache = MenuDioramaZoneBuilder.OpenInMemoryCatalog(catalogPath);
        if (_catalogCache == null)
        {
            _catalogMissing = true;
            return;
        }

        _profitsZone = MenuDioramaZoneBuilder.BuildShowcaseZone(
            _catalogCache,
            Settings.SectorGenerationSettings,
            Settings.SectorBackgroundSettings,
            Settings.CastBackgroundSettings,
            Settings.ZoneSettings,
            Settings.PlanetSettings,
            Settings.GameplaySettings,
            out _profitsItemManager,
            out _profitsGalaxy,
            Debug.Log);

        if (_profitsZone == null)
        {
            _profitsSimulationFailed = true;
            _catalogCache.Dispose();
            _catalogCache = null;
            return;
        }

        _initialShowcaseShips = _profitsZone.Entities.Count(e => e is Ship);
        _respawnTimer = 0f;
    }

    public void DisposeProfitsSimulation()
    {
        foreach (var kv in _holoBodies.Values)
        {
            if (kv.Body != null) Discard(kv.Body);
            if (kv.Ring != null) Discard(kv.Ring);
        }
        _holoBodies.Clear();

        foreach (var kv in _holoEntities.Values)
        {
            if (kv.Root != null) Discard(kv.Root);
        }
        _holoEntities.Clear();
        _beltPoses.Clear();
        _allBeltMatrices.Clear();
        ProfitsBeltInstanceCount = 0;

        if (_lineMesh != null) _lineMesh.Clear();

        _profitsZone = null;
        _profitsGalaxy = null;
        _profitsItemManager = null;
        _catalogCache?.Dispose();
        _catalogCache = null;
        _catalogMissing = false;
        _profitsSimulationFailed = false;
        _initialShowcaseShips = 0;
        _respawnTimer = 0f;
        _profitsRespawnDone = false;
    }

    private static string ResolveDefaultCatalogPath()
    {
        string parentPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "GameData", "Aetheria.cc"));
        if (File.Exists(parentPath)) return parentPath;
        return Path.GetFullPath(Path.Combine(Application.dataPath, "GameData", "Aetheria.cc"));
    }

    private void UpdateProfitsHologramScene()
    {
        if (_profitsZone == null || _profitsRoot == null) return;

        _lineVerts.Clear();
        _lineColors.Clear();
        _lineIndices.Clear();

        double simTime = _profitsZone.ExactTime;

        foreach (var kv in _profitsZone.PlanetInstances)
        {
            var key = kv.Key;
            var planet = kv.Value;
            float2 orbit = DrawAhead.Orbit(_profitsZone, planet.BodyData.Orbit.Key, 0f);
            float groundY = _profitsZone.GetHeight(orbit, simTime) * ProfitsDepthScale;
            float y = groundY + planet.BodyRadius;

            if (!_holoBodies.TryGetValue(key, out var pair) || pair.Body == null)
            {
                var bodyGo = new GameObject("HoloBody_" + planet.BodyData.Name);
                bodyGo.layer = MinimapLayer;
                bodyGo.transform.SetParent(_profitsRoot, false);
                bodyGo.AddComponent<MeshFilter>().sharedMesh = _sphereMesh;
                var bodyMr = bodyGo.AddComponent<MeshRenderer>();
                bodyMr.sharedMaterial = _hologramMaterialInstance;
                bodyMr.shadowCastingMode = ShadowCastingMode.Off;
                bodyMr.receiveShadows = false;

                var ringGo = new GameObject("HoloBodyRing_" + planet.BodyData.Name);
                ringGo.layer = MinimapLayer;
                ringGo.transform.SetParent(_profitsRoot, false);
                ringGo.AddComponent<MeshFilter>().sharedMesh = _ringMesh;
                var ringMr = ringGo.AddComponent<MeshRenderer>();
                ringMr.sharedMaterial = _hologramMaterialInstance;
                ringMr.shadowCastingMode = ShadowCastingMode.Off;
                ringMr.receiveShadows = false;

                pair = (bodyGo, ringGo);
                _holoBodies[key] = pair;
            }

            Color bodyColor = planet is Sun
                ? new Color(2.2f, 1.45f, 0.45f, 0.92f)
                : planet is GasGiant
                    ? new Color(0.35f, 1.0f, 1.45f, 0.85f)
                    : new Color(0.45f, 0.85f, 1.35f, 0.85f);

            pair.Body.transform.position = new Vector3(orbit.x, y, orbit.y);
            pair.Body.transform.localScale = Vector3.one * Mathf.Max(planet.BodyRadius, 6f);
            var bMr = pair.Body.GetComponent<MeshRenderer>();
            if (bMr != null)
            {
                _holoPropBlock.Clear();
                _holoPropBlock.SetColor(ColorId, bodyColor);
                bMr.SetPropertyBlock(_holoPropBlock);
            }

            if (pair.Ring != null)
            {
                pair.Ring.transform.position = new Vector3(orbit.x, groundY, orbit.y);
                pair.Ring.transform.localScale = Vector3.one * Mathf.Max(planet.BodyRadius * 1.85f, 14f);
                var rMr = pair.Ring.GetComponent<MeshRenderer>();
                if (rMr != null)
                {
                    _holoPropBlock.Clear();
                    _holoPropBlock.SetColor(ColorId, new Color(bodyColor.r, bodyColor.g, bodyColor.b, 0.6f));
                    rMr.SetPropertyBlock(_holoPropBlock);
                }
            }

            AddLine3D(
                new Vector3(orbit.x, 0f, orbit.y),
                new Vector3(orbit.x, y, orbit.y),
                new Color(bodyColor.r * 0.7f, bodyColor.g * 0.7f, bodyColor.b * 0.7f, 0.55f));
        }

        // Remove stale entities
        var stale = new List<Entity>();
        foreach (var existing in _holoEntities.Keys)
        {
            if (!_profitsZone.Entities.Contains(existing))
                stale.Add(existing);
        }
        for (int i = 0; i < stale.Count; i++)
        {
            if (_holoEntities.TryGetValue(stale[i], out var removed))
            {
                if (removed.Root != null) Discard(removed.Root);
                _holoEntities.Remove(stale[i]);
            }
        }

        foreach (var entity in _profitsZone.Entities)
        {
            if (entity == null || entity.Parent != null) continue;

            if (!_holoEntities.TryGetValue(entity, out var vis) || vis.Root == null)
            {
                var prefab = SelectEntityPrefab(entity);
                GameObject root;
                if (prefab != null)
                {
                    root = BuildVisualHull(prefab, _profitsRoot, MinimapLayer, _hologramMaterialInstance);
                }
                else
                {
                    root = new GameObject("HoloFallback_" + entity.Name);
                    root.layer = MinimapLayer;
                    root.transform.SetParent(_profitsRoot, false);
                    root.AddComponent<MeshFilter>().sharedMesh = _sphereMesh;
                    var mr = root.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = _hologramMaterialInstance;
                    mr.shadowCastingMode = ShadowCastingMode.Off;
                    mr.receiveShadows = false;
                }
                var renderers = root.GetComponentsInChildren<MeshRenderer>(true);
                vis = (root, renderers);
                _holoEntities[entity] = vis;
            }

            float2 xz = entity.Position.xz;
            float groundY = _profitsZone.GetHeight(xz, simTime) * ProfitsDepthScale;
            float y = groundY + entity.LayerHeight * ProfitsDepthScale;
            vis.Root.transform.position = new Vector3(xz.x, y, xz.y);

            if (entity is Ship ship)
            {
                var q = DrawAhead.Rotation(ship, 0f);
                vis.Root.transform.rotation = IsFinite(q) ? q.ToUnity() : LookRotationXZ(ship.Direction);
                vis.Root.transform.localScale = Vector3.one * 1.6f;
            }
            else if (entity.HullData != null && entity.HullData.HullType == HullType.Turret)
            {
                vis.Root.transform.rotation = LookRotationXZ(entity.Direction);
                vis.Root.transform.localScale = Vector3.one * 1.3f;
            }
            else
            {
                vis.Root.transform.rotation = Quaternion.identity;
                vis.Root.transform.localScale = Vector3.one * 1.25f;
            }

            Color entityColor = ResolveEntityColor(entity);
            _holoPropBlock.Clear();
            _holoPropBlock.SetColor(ColorId, entityColor);
            for (int r = 0; r < vis.Renderers.Length; r++)
            {
                if (vis.Renderers[r] != null)
                    vis.Renderers[r].SetPropertyBlock(_holoPropBlock);
            }

            AddLine3D(
                new Vector3(xz.x, 0f, xz.y),
                new Vector3(xz.x, y, xz.y),
                new Color(entityColor.r * 0.65f, entityColor.g * 0.65f, entityColor.b * 0.65f, 0.5f));

            if (entity is Ship activeShip)
            {
                if (math.lengthsq(activeShip.Velocity) > 0.1f)
                {
                    float2 endXZ = xz + activeShip.Velocity * 1.5f;
                    float endY = _profitsZone.GetHeight(endXZ, simTime) * ProfitsDepthScale + activeShip.LayerHeight * ProfitsDepthScale;
                    AddLine3D(
                        new Vector3(xz.x, y, xz.y),
                        new Vector3(endXZ.x, endY, endXZ.y),
                        new Color(entityColor.r, entityColor.g, entityColor.b, 0.6f));
                }

                var maybeOrder = _profitsZone.OrderOf(activeShip);
                if (maybeOrder.HasValue && maybeOrder.Value.Kind != FleetOrderKind.None)
                {
                    var order = maybeOrder.Value;
                    float2 destXZ = order.Point;
                    bool hasDest = order.Kind == FleetOrderKind.MoveTo || order.Kind == FleetOrderKind.Retreat;
                    if (!hasDest && order.Kind == FleetOrderKind.FocusFire &&
                        TacticalCommander.TryGetContactPosition(_profitsZone, activeShip, order.Target, out destXZ))
                    {
                        hasDest = true;
                    }

                    if (hasDest)
                    {
                        float destY = _profitsZone.GetHeight(destXZ, simTime) * ProfitsDepthScale + activeShip.LayerHeight * ProfitsDepthScale;
                        Color orderColor = order.Kind == FleetOrderKind.FocusFire
                            ? new Color(1.4f, 0.3f, 0.25f, 0.85f)
                            : new Color(0.25f, 1.2f, 1.25f, 0.8f);
                        AddLine3D(new Vector3(xz.x, y, xz.y), new Vector3(destXZ.x, destY, destXZ.y), orderColor);
                    }
                }
            }
        }

        if (_lineMesh != null)
        {
            _lineMesh.Clear();
            if (_lineVerts.Count > 0)
            {
                _lineMesh.SetVertices(_lineVerts);
                _lineMesh.SetColors(_lineColors);
                _lineMesh.SetIndices(_lineIndices, MeshTopology.Lines, 0);
                _lineMesh.RecalculateBounds();
            }
        }
    }

    public void SubmitProfitsBeltInstances()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
        if (_profitsZone == null || ProfitsRisingCamera == null || _rockMesh == null || _hologramMaterialInstance == null)
        {
            ProfitsBeltInstanceCount = 0;
            return;
        }

        _allBeltMatrices.Clear();
        double simTime = _profitsZone.ExactTime;
        float floaterHeight = _profitsItemManager?.GameplaySettings?.FloaterLayerHeight ?? 0f;

        foreach (var kv in _profitsZone.AsteroidBelts)
        {
            var belt = kv.Value;
            int count = belt.Data.Asteroids?.Length ?? 0;
            if (count == 0) continue;

            if (!_beltPoses.TryGetValue(kv.Key, out var poses) || poses.Length != count)
            {
                poses = new float4[count];
                _beltPoses[kv.Key] = poses;
            }

            _profitsZone.EvaluateBelt(kv.Key, poses, simTime);
            for (int i = 0; i < count; i++)
            {
                float4 pose = poses[i];
                float groundY = _profitsZone.GetHeight(pose.xy, simTime) * ProfitsDepthScale;
                float y = groundY + floaterHeight * ProfitsDepthScale;
                var pos = new Vector3(pose.x, y, pose.y);
                var rot = Quaternion.Euler(Mathf.Cos(pose.z) * 45f, pose.z * Mathf.Rad2Deg, Mathf.Sin(pose.z) * 45f);
                var scale = Vector3.one * Mathf.Max(pose.w, 1.5f);
                _allBeltMatrices.Add(Matrix4x4.TRS(pos, rot, scale));
            }
        }

        ProfitsBeltInstanceCount = _allBeltMatrices.Count;
        SubmitBeltMatrixChunks(_allBeltMatrices);
    }

    public void SubmitBeltMatrixChunks(IReadOnlyList<Matrix4x4> matrices)
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) return;
        if (matrices == null || matrices.Count == 0 || ProfitsRisingCamera == null || _rockMesh == null || _hologramMaterialInstance == null)
            return;

        _beltPropBlock ??= new MaterialPropertyBlock();
        _beltPropBlock.Clear();
        _beltPropBlock.SetColor(ColorId, new Color(0.55f, 0.85f, 1.05f, 0.78f));

        float extent = Mathf.Max(_profitsFadeParams.w * 2.5f, 1000f);
        var rp = new RenderParams(_hologramMaterialInstance)
        {
            camera = ProfitsRisingCamera,
            layer = MinimapLayer,
            matProps = _beltPropBlock,
            shadowCastingMode = ShadowCastingMode.Off,
            receiveShadows = false,
            worldBounds = new Bounds(new Vector3(_profitsFadeParams.x, 0f, _profitsFadeParams.y), Vector3.one * extent)
        };

        int total = matrices.Count;
        for (int offset = 0; offset < total; offset += InstancingBatchSize)
        {
            int batchCount = Mathf.Min(InstancingBatchSize, total - offset);
            for (int i = 0; i < batchCount; i++)
                _beltBatchMatrices[i] = matrices[offset + i];
            Graphics.RenderMeshInstanced(rp, _rockMesh, 0, _beltBatchMatrices, batchCount);
        }
    }

    private void RenderProfitsIsolines(in GravityLowering.GravityTerms terms, float contourRange)
    {
        if (_isolineRenderer == null || _isolineTarget == null || _isolineCmd == null) return;

        float halfSpan = Mathf.Max(_profitsFadeParams.w, 200f);
        float step = (halfSpan * 2f) / LatticeSamples;
        var origin = new Vector2(_profitsFadeParams.x - halfSpan, _profitsFadeParams.y - halfSpan);
        var perTexel = new Vector2(step, step);
        var gridSize = new Vector2Int(LatticeSamples + 1, LatticeSamples + 1);

        var levels = new IsolineExtractor.IsolineLevels(0f, contourRange, SlopeEpsilon);
        var look = Settings != null ? Settings.MapIsolines.Look : IsolineLook.Default;
        Matrix4x4 viewProj = GL.GetGPUProjectionMatrix(ProfitsRisingCamera.projectionMatrix, true) * ProfitsRisingCamera.worldToCameraMatrix;

        _isolineCmd.Clear();
        _isolineRenderer.Record(_isolineCmd, in terms, origin, perTexel, gridSize, levels, viewProj, _isolineTarget, in look, _dioramaTime, ProfitsDepthScale, _profitsFadeParams);
        Graphics.ExecuteCommandBuffer(_isolineCmd);
    }

    private GameObject SelectEntityPrefab(Entity entity)
    {
        var hull = entity.HullData;
        if (hull == null)
            return entity is Ship ? TutorialShipPrefab : StationZenithPrefab;

        if (hull.HullType == HullType.Turret)
            return TurretPrefab;

        if (hull.HullType == HullType.Station)
        {
            if (ContainsIgnoreCase(hull.Name, "Asteroid") || ContainsIgnoreCase(hull.Prefab, "58aebcc0cc6525c48bbeaecd37bb63ca"))
                return StationAsteroidOutpostPrefab != null ? StationAsteroidOutpostPrefab : StationZenithPrefab;
            if (ContainsIgnoreCase(hull.Name, "Planet") || ContainsIgnoreCase(hull.Prefab, "684819e6ade014e448c4e2524f6a9026"))
                return StationPlanetOutpostPrefab != null ? StationPlanetOutpostPrefab : StationZenithPrefab;
            return StationZenithPrefab;
        }

        if (ContainsIgnoreCase(hull.Name, "Djinni") || ContainsIgnoreCase(hull.Prefab, "79024f635e46f5546b670b58b07fa037"))
            return AlternateShipPrefab != null ? AlternateShipPrefab : TutorialShipPrefab;

        return TutorialShipPrefab;
    }

    private Color ResolveEntityColor(Entity entity)
    {
        if (_profitsGalaxy != null && entity.Faction != null &&
            _profitsGalaxy.FactionRelationships.TryGetValue(entity.Faction, out var rel))
        {
            if (rel == FactionRelationship.Hated || rel == FactionRelationship.Hostile)
                return new Color(1.55f, 0.35f, 0.30f, 0.92f);
            if (rel == FactionRelationship.Friendly || rel == FactionRelationship.Beloved)
                return new Color(0.30f, 1.45f, 0.72f, 0.92f);
        }
        return entity is OrbitalEntity
            ? new Color(0.35f, 1.25f, 1.50f, 0.90f)
            : new Color(0.45f, 1.05f, 1.45f, 0.88f);
    }

    private void AddLine3D(Vector3 a, Vector3 b, Color color)
    {
        int idx = _lineVerts.Count;
        _lineVerts.Add(a);
        _lineVerts.Add(b);
        _lineColors.Add(color);
        _lineColors.Add(color);
        _lineIndices.Add(idx);
        _lineIndices.Add(idx + 1);
    }

    private static bool ContainsIgnoreCase(string text, string value) =>
        !string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(value) &&
        text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool IsFinite(quaternion q) =>
        float.IsFinite(q.x) && float.IsFinite(q.y) && float.IsFinite(q.z) && float.IsFinite(q.w) &&
        (q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w) > 1e-6f;

    private static Quaternion LookRotationXZ(float2 dir)
    {
        var d = new Vector3(dir.x, 0f, dir.y);
        return d.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(d.normalized, Vector3.up) : Quaternion.identity;
    }

    private void ReleaseProfitsRisingGpuResources()
    {
        if (_isolineQuad != null && _isolineMaterialInstance != null)
            _isolineMaterialInstance.SetTexture(DetailTexId, null);

        _isolineRenderer?.Release();
        _isolineRenderer = null;

        _isolineCmd?.Release();
        _isolineCmd = null;

        _profitsWellBuffer?.Release();
        _profitsWellBuffer = null;

        ReleaseRenderTexture(ref _isolineTarget);
    }

    private void DestroyProfitsHierarchy()
    {
        if (_isolineMaterialInstance != null)
        {
            Discard(_isolineMaterialInstance);
            _isolineMaterialInstance = null;
        }
        if (_hologramMaterialInstance != null)
        {
            Discard(_hologramMaterialInstance);
            _hologramMaterialInstance = null;
        }
        if (_quadMesh != null) { Discard(_quadMesh); _quadMesh = null; }
        if (_sphereMesh != null) { Discard(_sphereMesh); _sphereMesh = null; }
        if (_rockMesh != null) { Discard(_rockMesh); _rockMesh = null; }
        if (_ringMesh != null) { Discard(_ringMesh); _ringMesh = null; }
        if (_lineMesh != null) { Discard(_lineMesh); _lineMesh = null; }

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

    private static Mesh CreateSphereMesh(int lonSegments, int latSegments)
    {
        var verts = new List<Vector3>((latSegments + 1) * (lonSegments + 1));
        var normals = new List<Vector3>((latSegments + 1) * (lonSegments + 1));
        var indices = new List<int>(latSegments * lonSegments * 6);

        for (int lat = 0; lat <= latSegments; lat++)
        {
            float v = (float)lat / latSegments;
            float phi = v * Mathf.PI;
            float sinPhi = Mathf.Sin(phi);
            float cosPhi = Mathf.Cos(phi);

            for (int lon = 0; lon <= lonSegments; lon++)
            {
                float u = (float)lon / lonSegments;
                float theta = u * Mathf.PI * 2f;
                var n = new Vector3(sinPhi * Mathf.Cos(theta), cosPhi, sinPhi * Mathf.Sin(theta));
                verts.Add(n);
                normals.Add(n);
            }
        }

        int stride = lonSegments + 1;
        for (int lat = 0; lat < latSegments; lat++)
        {
            for (int lon = 0; lon < lonSegments; lon++)
            {
                int a = lat * stride + lon;
                int b = a + stride;
                int c = a + 1;
                int d = b + 1;
                indices.Add(a); indices.Add(c); indices.Add(b);
                indices.Add(c); indices.Add(d); indices.Add(b);
            }
        }

        var mesh = new Mesh { name = "DioramaSphere" };
        mesh.SetVertices(verts);
        mesh.SetNormals(normals);
        mesh.SetTriangles(indices, 0);
        mesh.RecalculateBounds();
        return mesh;
    }

    private static Mesh CreateRockMesh()
    {
        float t = (1f + Mathf.Sqrt(5f)) * 0.5f;
        var baseVerts = new[]
        {
            new Vector3(-1f,  t,  0f), new Vector3( 1f,  t,  0f), new Vector3(-1f, -t,  0f), new Vector3( 1f, -t,  0f),
            new Vector3( 0f, -1f,  t), new Vector3( 0f,  1f,  t), new Vector3( 0f, -1f, -t), new Vector3( 0f,  1f, -t),
            new Vector3( t,  0f, -1f), new Vector3( t,  0f,  1f), new Vector3(-t,  0f, -1f), new Vector3(-t,  0f,  1f)
        };
        int[] tris =
        {
            0, 11, 5,  0, 5, 1,   0, 1, 7,   0, 7, 10,  0, 10, 11,
            1, 5, 9,   5, 11, 4,  11, 10, 2, 10, 7, 6,  7, 1, 8,
            3, 9, 4,   3, 4, 2,   3, 2, 6,   3, 6, 8,   3, 8, 9,
            4, 9, 5,   2, 4, 11,  6, 2, 10,  8, 6, 7,   9, 8, 1
        };

        var verts = new Vector3[tris.Length];
        var indices = new int[tris.Length];
        for (int i = 0; i < tris.Length; i++)
        {
            Vector3 p = baseVerts[tris[i]].normalized;
            float crag = 0.85f + 0.25f * Mathf.Sin(p.x * 5.1f + p.y * 3.7f) * Mathf.Cos(p.z * 4.3f);
            verts[i] = p * crag;
            indices[i] = i;
        }

        var mesh = new Mesh { name = "DioramaRock" };
        mesh.SetVertices(verts);
        mesh.SetTriangles(indices, 0);
        mesh.RecalculateNormals();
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
        if (RenderTexture.active == rt)
            RenderTexture.active = null;
        rt.Release();
        Discard(rt);
        rt = null;
    }

    private static void Discard(Object doomed)
    {
        if (doomed == null) return;
        if (Application.isPlaying)
            Destroy(doomed);
        else
            DestroyImmediate(doomed);
    }
}
