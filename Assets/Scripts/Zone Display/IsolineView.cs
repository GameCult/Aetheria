using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

/// <summary>
/// One view's isoline frame (campaign aetheria-release, cut isoline-wiring): when it draws, on which grid, at which levels, with
/// which look and capacities, and how its target reaches the UI. The map screen's 'Gravity Lines' Image and the minimap's
/// 'Gravity Fields' RawImage each carry one; both own one IsolineRenderer and one target and differ only in PoseCamera, Graphic and
/// GameSettings entry. IsolineExtractor and IsolineRenderer still own every segment and pixel; nothing here reads the lines back.
///
/// Runs after ZoneRenderer.LateUpdate and MapRenderer.LateUpdate (order 100), so the pose camera and MapPresenter.ContourRange are this
/// frame's. The pose camera is axis-aligned (orthographic, looking straight down, never rotated: CopyTransform.CopyRotation is off).
/// </summary>
[DefaultExecutionOrder(100)]
[RequireComponent(typeof(Graphic))]
public sealed class IsolineView : MonoBehaviour
{
    public enum Kind { Map, Minimap }

    public Kind View;
    public Camera PoseCamera;
    public ZoneRenderer ZoneRenderer;
    public ComputeShader Extract;
    public ComputeShader Render;

    const float SlopeEpsilon = 1e-3f;
    const int OverflowEvery = 120;
    static readonly int DetailTex = Shader.PropertyToID("_DetailTex");
    // One overflow warning per view per session.
    static readonly bool[] Warned = new bool[2];

    Graphic _graphic;
    Material _template, _instance;
    IsolineRenderer _renderer;
    RenderTexture _target;
    CommandBuffer _command;
    int _capacities;
    bool _readbackPending;

    /// <summary>
    /// The sample grid of a view: cellPixels target pixels per sample, the origin snapped down (against the step's sign) to the
    /// world lattice of that step per axis, and two samples more than the target spans so the view stays covered wherever the
    /// snap lands. The step is exact, 2 x orthographicSize (x aspect) / target pixels, never a difference of two projected points
    /// (that carries the rounding of the camera's position, so the lattice would shift as the camera moves); only the direction of
    /// each axis and the first pixel's edge are read through ViewportToWorldPoint. A pan therefore moves a contour's vertices by
    /// rounding only (origin + n x step rounds differently per n), and the grid's size is fixed for a target size.
    /// </summary>
    public static void Grid(Camera camera, Vector2Int target, int cellPixels, out Vector2 origin, out Vector2 perTexel, out Vector2Int size)
    {
        Vector2 At(float x, float y)
        {
            var p = camera.ViewportToWorldPoint(new Vector3((x + .5f) / target.x, (y + .5f) / target.y, 100f));
            return new Vector2(p.x, p.z);
        }
        var first = At(0, 0);
        var next = new Vector2(At(1, 0).x, At(0, 1).y);
        var perPixel = new Vector2(
            (next.x < first.x ? -1f : 1f) * (float)(2.0 * camera.orthographicSize * camera.aspect / target.x),
            (next.y < first.y ? -1f : 1f) * (float)(2.0 * camera.orthographicSize / target.y));
        perTexel = perPixel * cellPixels;
        // the view's edge (the first pixel's outer edge) is where the first sample must not lie past
        var edge = first - perPixel * .5f;
        origin = new Vector2(Snap(edge.x, perTexel.x), Snap(edge.y, perTexel.y));
        size = new Vector2Int(Mathf.CeilToInt(target.x / (float)cellPixels) + 2, Mathf.CeilToInt(target.y / (float)cellPixels) + 2);
    }

    // The lattice point of step a at or behind v, against the direction the grid runs in.
    static float Snap(float v, float a) => a > 0 ? Mathf.Floor(v / a) * a : Mathf.Ceil(v / a) * a;

    /// <summary>The overflow warning for a view's last frame, or null when nothing overflowed: stats is IsolineRenderer.Stats
    /// (tile entries requested, written, truncated, segments drawn, extraction Count[0] written and Count[1] requested).</summary>
    public static string OverflowMessage(uint[] stats, int segmentCapacity, int poolCapacity)
    {
        if (stats[5] <= stats[4] && stats[2] == 0) return null;
        return $"isolines overflowed: segments requested {stats[5]}, written {stats[4]} of capacity {segmentCapacity}; tile entries requested {stats[0]}, written {stats[1]}, truncated {stats[2]} of pool {poolCapacity}. Raise the capacities in Settings.asset.";
    }

    GameSettings.IsolineViewSettings Settings => View == Kind.Map ? ZoneRenderer.Settings.MapIsolines : ZoneRenderer.Settings.MinimapIsolines;

    void Awake() => _graphic = GetComponent<Graphic>();

    void OnDisable() => Release();

    void OnDestroy() => Release();

    void LateUpdate()
    {
        if (!ActionGameManager.RunLive || PoseCamera == null || !PoseCamera.isActiveAndEnabled) return;
        var terms = ZoneRenderer.Terms;
        if (terms.Buffer == null) return;
        var settings = Settings;
        var size = TargetSize();
        Ensure(settings, size);

        Grid(PoseCamera, size, Mathf.Max(settings.CellPixels, 1), out var origin, out var perTexel, out var grid);
        var levels = new IsolineExtractor.IsolineLevels(0f, ZoneRenderer.Map.ContourRange, SlopeEpsilon);
        var viewProjection = GL.GetGPUProjectionMatrix(PoseCamera.projectionMatrix, true) * PoseCamera.worldToCameraMatrix;
        _command.Clear();
        _renderer.Record(_command, terms, origin, perTexel, grid, levels, viewProjection, _target, settings.Look, Time.unscaledTime);
        Graphics.ExecuteCommandBuffer(_command);

        if (Debug.isDebugBuild && !Warned[(int)View] && !_readbackPending && Time.frameCount % OverflowEvery == 0)
        {
            _readbackPending = true;
            AsyncGPUReadback.Request(_renderer.Stats, request => ReadStats(request, settings));
        }
    }

    // The map is screen-sized (the display samples it in screen space); the minimap is the square its square pose camera renders.
    Vector2Int TargetSize()
    {
        if (View == Kind.Map) return new Vector2Int(Screen.width, Screen.height);
        var rect = RectTransformUtility.PixelAdjustRect(_graphic.rectTransform, _graphic.canvas);
        var side = Mathf.Max(16, Mathf.CeilToInt(Mathf.Max(rect.width, rect.height)));
        return new Vector2Int(side, side);
    }

    void Ensure(GameSettings.IsolineViewSettings settings, Vector2Int size)
    {
        var capacities = settings.SegmentCapacity ^ (settings.PoolCapacity << 1);
        if (_renderer != null && capacities != _capacities) Release();
        if (_renderer == null)
        {
            _renderer = new IsolineRenderer(Extract, Render, settings.SegmentCapacity, settings.PoolCapacity);
            _command = new CommandBuffer { name = "Isolines " + View };
            _capacities = capacities;
        }
        if (_target != null && _target.width == size.x && _target.height == size.y) return;
        if (_target != null) { _target.Release(); Destroy(_target); }
        _target = new RenderTexture(size.x, size.y, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { enableRandomWrite = true, name = "Isolines " + View };
        _target.Create();
        if (View == Kind.Map)
        {
            if (_instance == null)
            {
                _template = _graphic.material;
                _instance = Instantiate(_template);
                _graphic.material = _instance;
            }
            _instance.SetTexture(DetailTex, _target);
            _graphic.SetMaterialDirty();
        }
        else ((RawImage)_graphic).texture = _target;
    }

    void ReadStats(AsyncGPUReadbackRequest request, GameSettings.IsolineViewSettings settings)
    {
        _readbackPending = false;
        if (request.hasError || Warned[(int)View]) return;
        var stats = request.GetData<uint>().ToArray();
        var message = OverflowMessage(stats, settings.SegmentCapacity, settings.PoolCapacity);
        if (message == null) return;
        Warned[(int)View] = true;
        Debug.LogWarning($"{View} {message}", this);
    }

    void Release()
    {
        if (_graphic != null)
        {
            if (_instance != null) _graphic.material = _template;
            if (_graphic is RawImage raw) raw.texture = null;
        }
        if (_instance != null) Destroy(_instance);
        _instance = null;
        _renderer?.Release();
        _renderer = null;
        _command?.Release();
        _command = null;
        if (_target != null) { _target.Release(); Destroy(_target); }
        _target = null;
    }
}
