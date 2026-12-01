using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UniRx;
using UniRx.Triggers;
using GameCult.Caching;
using int2 = CultMath.int2;

// The parity harness of the inventory grid (map IG): the sheet sprites are the oracle and InventoryGrid is judged against them.
// Every check logs one "[InventoryGridParity]" line, and the run exits 0 when every bound holds, 1 otherwise.
//
//   Unity -batchmode -projectPath <project> -executeMethod InventoryGridParityCapture.Run [-pngOut <dir>] [-mutant <name>] [-hullOnly] [-recordsIn <golden>] [-goldenOut [<dir>]] -logFile <log>
//
// -goldenOut writes the grid renders of the synthetic sections (the atlas, the thermal pipes, vertex alpha and clip) as PNGs into <dir>
// (default tests/fixtures/inventory-grid/), cropped to the judged region. A run that writes them must pass every sprite bound, so the golden is
// the shader's output at a commit where the sheets judged it.
//
// -recordsIn is the golden of the real-hull states (every cell's record and rect in page canvas units, and the temperature display's
// rect) that the first commit of the switch cut wrote from the sprite panels (`-recordsOut`, which exists only at that commit); the live
// panels must equal it. The golden is a run output, kept outside git; Soul regenerates it from that commit.
//
// Needs a GPU device; do not pass -nographics or -quit. A mutant is one named perturbation of the new path (see Mutants); the
// run must then fail a bound.
public static class InventoryGridParityCapture
{
    private const string PrefabPath = "Assets/Prefabs/UI/Inventory.prefab";
    private const string ShaderPath = "Assets/Shaders/InventoryGrid.shader";

    // The bound on the largest 8-bit channel difference of any pixel of the atlas, the real hull, vertex alpha and RectMask2D, outside the
    // footprints of the oracle's own slips. lodur:ruling:deterministic-bound-margin: the geometric mean of the shipped worst reading (4) and the
    // least claimed mutant's reading (66, alpha-multiply-dropped), sqrt(4 x 66) = 16.2, a separation of about 4 on each side. The other
    // mutants read 122 to 255.
    private static int AtlasBound = 16;
    // The bound on a thermal mask's rms difference, 0..1 channel units, in the atlas (the sprites at 1:1 and 2:1): the geometric mean of the
    // shipped worst reading (0.0430, S32 mask 0) and the pipe-width-minus mutant's (0.1306), a separation of 1.74 on each side. The real hull's
    // thermal cells have their own bound, ThermalHullBound, because they sit at half-pixel offsets the sprites blur across: shipped 0.1007,
    // mutant 0.1731, geometric mean 0.132, a separation of 1.31.
    private static double ThermalBound = 0.075;
    private static double ThermalHullBound = 0.132;
    private static int _atlasWorst, _hullWorst, _maskedWorst, _alphaClipWorst;
    private static double _thermalWorst, _thermalHullWorst;

    private static string _mutant = "";
    private static string _pngOut, _recordsIn, _goldenOut;
    private static readonly List<string> Breaches = new List<string>();

    public static readonly string[] Mutants =
    {
        "rule-inset-2", "softness-1.25", "fill-inset-2.5", "arms-0", "icon-multiplier-1", "flip-ignored", "pipe-width-minus", "ghost-full-alpha"
    };

    private static void Log(string line) => Debug.Log("[InventoryGridParity] " + line);

    // The golden of the shader's own output: one RGBA PNG per synthetic case, cropped to the judged region.
    private static string GoldenDefault => Path.Combine(Directory.GetParent(Application.dataPath)!.FullName, "tests", "fixtures", "inventory-grid");

    private static void WriteGolden(string name, Rig rig, Color32[] pixels, RectInt region)
    {
        if (_goldenOut == null) return;
        var x1 = Mathf.Min(rig.Width, region.x + region.width);
        var y1 = Mathf.Min(rig.Height, region.y + region.height);
        region = new RectInt(Mathf.Max(0, region.x), Mathf.Max(0, region.y), x1 - Mathf.Max(0, region.x), y1 - Mathf.Max(0, region.y));
        var crop = new Color32[region.width * region.height];
        for (var y = 0; y < region.height; y++)
        for (var x = 0; x < region.width; x++)
            crop[y * region.width + x] = pixels[(region.y + y) * rig.Width + region.x + x];
        var texture = new Texture2D(region.width, region.height, TextureFormat.RGBA32, false, true);
        texture.SetPixels32(crop);
        File.WriteAllBytes(Path.Combine(_goldenOut, name + ".png"), texture.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(texture);
        Log($"golden written: {name}.png {region.width}x{region.height}");
    }

    public static void Run()
    {
        try
        {
            var args = Environment.GetCommandLineArgs();
            string Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
            _pngOut = Arg("-pngOut");
            _recordsIn = Arg("-recordsIn");
            if (Arg("-recordsOut") != null) throw new InvalidOperationException("-recordsOut writes the golden from the sprite panels and exists only at the first commit of the switch cut.");
            _mutant = Arg("-mutant") ?? "";
            var goldenAt = Array.IndexOf(args, "-goldenOut");
            if (goldenAt >= 0)
            {
                if (_mutant != "") throw new InvalidOperationException("-goldenOut writes the shader's own output and cannot run with a mutant.");
                _goldenOut = goldenAt + 1 < args.Length && !args[goldenAt + 1].StartsWith("-") ? args[goldenAt + 1] : GoldenDefault;
                Directory.CreateDirectory(_goldenOut);
            }
            if (Arg("-atlasBound") != null) AtlasBound = int.Parse(Arg("-atlasBound"));
            if (Arg("-thermalBound") != null) ThermalHullBound = ThermalBound = double.Parse(Arg("-thermalBound"), System.Globalization.CultureInfo.InvariantCulture);
            if (_mutant != "" && !Mutants.Contains(_mutant)) throw new InvalidOperationException("Unknown mutant " + _mutant);
            if (_pngOut != null) Directory.CreateDirectory(_pngOut);
            Log("mutant=" + (_mutant == "" ? "none" : _mutant));

            var hullOnly = Array.IndexOf(args, "-hullOnly") >= 0;
            if (!hullOnly) Atlas();
            if (!hullOnly) Thermal(Array.IndexOf(args, "-fitThermal") >= 0);
            if (!hullOnly) Variants();
            if (!hullOnly) Masked();
            if (!hullOnly) LateLook();
            if (!hullOnly) AlphaAndClip();
            if (Array.IndexOf(args, "-noHull") < 0) { Hull(); Interact(); }
            if (Array.IndexOf(args, "-noHull") < 0) CheckBranchCounts();

            Log($"SUMMARY atlasWorst={_atlasWorst} hullWorst={_hullWorst} thermalWorstRms={_thermalWorst:F4} thermalHullRms={_thermalHullWorst:F4} maskedWorst={_maskedWorst} alphaClipWorst={_alphaClipWorst} bounds atlas={AtlasBound} thermal={ThermalBound} thermalHull={ThermalHullBound}");
            if (Breaches.Count > 0)
            {
                foreach (var breach in Breaches) Log("BOUND BREACHED " + breach);
                EditorApplication.Exit(1);
                return;
            }
            Log("PASS");
            EditorApplication.Exit(0);
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            EditorApplication.Exit(1);
        }
    }

    // A camera canvas at the real CanvasScaler settings, drawn to a texture of (width, height) pixels.
    private sealed class Rig : IDisposable
    {
        public readonly int Width, Height;
        public readonly float Scale;
        public readonly RectTransform Page;
        public Camera Camera => _camera;
        private readonly GameObject _root, _cameraObject;
        private readonly Camera _camera;
        private readonly RenderTexture _target;
        private readonly Canvas _canvas;

        public Rig(int width)
        {
            Width = width;
            Height = width * 9 / 16;
            Scale = width / 1920f;
            _root = new GameObject("Parity canvas", typeof(RectTransform)) { layer = LayerMask.NameToLayer("UI") };
            _cameraObject = new GameObject("Parity camera");
            _camera = _cameraObject.AddComponent<Camera>();
            _camera.orthographic = true;
            _camera.orthographicSize = 5;
            _camera.clearFlags = CameraClearFlags.SolidColor;
            _camera.backgroundColor = new Color(0, 0, 0, 0);
            _camera.cullingMask = 1 << LayerMask.NameToLayer("UI");
            _target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32);
            _camera.targetTexture = _target;
            _canvas = _root.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceCamera;
            _canvas.worldCamera = _camera;
            _canvas.planeDistance = 10;
            _canvas.vertexColorAlwaysGammaSpace = false;
            var scaler = _root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920, 1080);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0;
            scaler.referencePixelsPerUnit = 100;
            typeof(CanvasScaler).GetMethod("Handle", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(scaler, null);
            Canvas.ForceUpdateCanvases();
            var rect = ((RectTransform) _root.transform).rect;
            if (Mathf.Abs(rect.width - 1920) > .01f || Mathf.Abs(_canvas.scaleFactor - Scale) > .001f)
                throw new InvalidOperationException($"Canvas {rect.size} scale {_canvas.scaleFactor}, want 1920 wide at {Scale}.");
            var page = new GameObject("Page", typeof(RectTransform)) { layer = _root.layer };
            Page = (RectTransform) page.transform;
            Page.SetParent(_root.transform, false);
            Page.anchorMin = Vector2.zero;
            Page.anchorMax = Vector2.one;
            Page.offsetMin = Page.offsetMax = Vector2.zero;
        }

        public Color32[] Render()
        {
            Canvas.ForceUpdateCanvases();
            foreach (var grid in Page.GetComponentsInChildren<InventoryGrid>()) grid.Flush();
            _camera.Render();
            var previous = RenderTexture.active;
            RenderTexture.active = _target;
            var read = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            read.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
            RenderTexture.active = previous;
            var pixels = read.GetPixels32();
            UnityEngine.Object.DestroyImmediate(read);
            return pixels;
        }

        public void Dispose()
        {
            UnityEngine.Object.DestroyImmediate(_root);
            UnityEngine.Object.DestroyImmediate(_cameraObject);
            UnityEngine.Object.DestroyImmediate(_target);
        }
    }

    private sealed class Oracle : IDisposable
    {
        public readonly GameObject PanelObject;
        public readonly InventoryPanel Panel;
        public Oracle()
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath) ?? throw new InvalidOperationException("No " + PrefabPath);
            PanelObject = (GameObject) PrefabUtility.InstantiatePrefab(prefab);
            Panel = PanelObject.GetComponent<InventoryPanel>() ?? PanelObject.GetComponentInChildren<InventoryPanel>(true);
        }
        public void Dispose() => UnityEngine.Object.DestroyImmediate(PanelObject);
    }

    private static Shader GridShader() => AssetDatabase.LoadAssetAtPath<Shader>(ShaderPath) ?? throw new InvalidOperationException("No " + ShaderPath);

    // The look of the new path with the named mutant applied.
    private static void Look(InventoryGrid grid, float iconMultiplier)
    {
        grid.Shader = GridShader();
        grid.IconTexel = InventoryGrid.TexelOf(66f, _mutant == "icon-multiplier-1" ? 1f : iconMultiplier);
        grid.BgTexel = InventoryGrid.TexelOf(100f, 1f);
        switch (_mutant)
        {
            case "rule-inset-2": grid.RuleInset = 2f; break;
            case "softness-1.25": grid.Softness = 1.25f; break;
            case "fill-inset-2.5": grid.FillInset = 2.5f; break;
            case "arms-0": grid.ArmTexels = 0f; break;
            case "pipe-width-minus": grid.PipeHalfWidth -= .5f / 32f; break;
        }
    }

    private static GameObject NewObject(string name, RectTransform parent, float x, float y, float size)
    {
        var go = new GameObject(name, typeof(RectTransform)) { layer = parent.gameObject.layer };
        var rect = (RectTransform) go.transform;
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = Vector2.zero;
        rect.pivot = Vector2.zero;
        rect.anchoredPosition = new Vector2(x, y);
        rect.sizeDelta = new Vector2(size, size);
        return go;
    }

    private struct Regime
    {
        public string Name;
        public float Size, IconMultiplier;
    }

    private static readonly Regime[] Regimes =
    {
        new Regime { Name = "S32m1", Size = 32, IconMultiplier = 1f },
        new Regime { Name = "S16m1.5", Size = 16, IconMultiplier = 1.5f },
        new Regime { Name = "S10m1.5", Size = 10, IconMultiplier = 1.5f },
        new Regime { Name = "S6m1.5", Size = 6, IconMultiplier = 1.5f },
    };

    // Icon and background colour of the three passes: white over the menu's background, a hardpoint tint times .7071 over the
    // HUD's, grey .25 over a non-black pulse colour.
    private static readonly (Color icon, Color bg)[] Passes =
    {
        (Color.white, new Color(0, 0, 0, .902f)),
        (new Color(.9f, .45f, .15f) * .7071f, new Color(0, 0, 0, .949f)),
        (new Color(.25f, .25f, .25f), new Color(.6f, .2f, .1f, .8f)),
    };

    private static int MaxDifference(Color32 a, Color32 b) => Mathf.Max(Mathf.Abs(a.r - b.r), Mathf.Abs(a.g - b.g), Mathf.Abs(a.b - b.b));

    private static void Atlas()
    {
        using var oracle = new Oracle();
        var panel = oracle.Panel;
        // The texel constants rest on the sheets' pixels per unit (map IG-B1 states 66 for both; the background sheet is 100).
        var iconPpu = panel.NodeTextures[0].pixelsPerUnit;
        var bgPpu = panel.NodeBackgroundTextures[0].pixelsPerUnit;
        Log($"sheets pixelsPerUnit icon={iconPpu} background={bgPpu}");
        if (iconPpu != 66f || bgPpu != 100f) Breaches.Add($"sheet pixels per unit {iconPpu} / {bgPpu}, want 66 / 100");
        foreach (var width in new[] { 1920, 2560 })
        using (var rig = new Rig(width))
        foreach (var regime in Regimes)
        {
            var stride = regime.Size + 8f;
            const int columns = 32;
            for (var pass = 0; pass < Passes.Length; pass++)
            {
                var (iconColor, bgColor) = Passes[pass];
                // Old: one two-image cell per mask, the sheet's own sprites.
                ClearPage(rig);
                var cells = new List<GameObject>();
                for (var m = 0; m < 512; m++)
                {
                    var cell = UnityEngine.Object.Instantiate(panel.NodePrototype.gameObject, rig.Page, false);
                    cell.SetActive(true);
                    var rect = (RectTransform) cell.transform;
                    rect.anchorMin = rect.anchorMax = Vector2.zero;
                    rect.pivot = Vector2.zero;
                    rect.anchoredPosition = new Vector2(8 + m % columns * stride, 8 + m / columns * stride);
                    rect.sizeDelta = new Vector2(regime.Size, regime.Size);
                    var node = cell.GetComponent<InventoryCell>();
                    node.Background.sprite = panel.NodeBackgroundTextures[m & 255];
                    node.Background.color = bgColor;
                    node.Icon.sprite = panel.NodeTextures[m];
                    node.Icon.pixelsPerUnitMultiplier = regime.IconMultiplier;
                    node.Icon.color = iconColor;
                    cells.Add(cell);
                }
                var old = rig.Render();
                ClearPage(rig);

                // New: one grid per mask at the same rects, fed the same record.
                for (var m = 0; m < 512; m++)
                {
                    var go = NewObject("Grid " + m, rig.Page, 8 + m % columns * stride, 8 + m / columns * stride, regime.Size);
                    var grid = go.AddComponent<InventoryGrid>();
                    Look(grid, regime.IconMultiplier);
                    grid.Resize(1, 1, regime.Size, new RectOffset(), GridOrientation.LowerLeft);
                    grid.SetCell(new int2(0, 0), new CellRecord
                    {
                        Mask = (byte) (m & 255), Present = true, Item = m >= 256, Icon = iconColor, Background = bgColor
                    });
                }
                var fresh = rig.Render();

                // Judge each cell's pixels; masks 33 and 289 are judged outside their authoring-slip footprint (IG-B3).
                var worst = 0;
                var worstMask = -1;
                var slip = 0;
                var pad = 0;
                for (var m = 0; m < 512; m++)
                {
                    var x0 = Mathf.Max(0, Mathf.FloorToInt((8 + m % columns * stride) * rig.Scale) - 2);
                    var y0 = Mathf.Max(0, Mathf.FloorToInt((8 + m / columns * stride) * rig.Scale) - 2);
                    var x1 = Mathf.CeilToInt((8 + m % columns * stride + regime.Size) * rig.Scale) + 2;
                    var y1 = Mathf.CeilToInt((8 + m / columns * stride + regime.Size) * rig.Scale) + 2;
                    var cellTop = (8 + m / columns * stride + regime.Size) * rig.Scale;
                    var tMin = Mathf.Min(InventoryGrid.TexelOf(66f, regime.IconMultiplier), InventoryGrid.TexelOf(100f, 1f));
                    var tMax = Mathf.Max(InventoryGrid.TexelOf(66f, regime.IconMultiplier), InventoryGrid.TexelOf(100f, 1f));
                    var isSlip = m == 33 || m == 289;
                    // Nodes8_392 and Nodes8BG_136 carry a wrong pad on their top and bottom edge (columns 5 to 8 read 0 where the
                    // sprite's own edge is filled), so the oracle itself bleeds there; half a texel and a pixel of each edge is not judged.
                    var isPad = m == 136 || m == 392;
                    var cellBottom = (8 + m / columns * stride) * rig.Scale;
                    for (var y = y0; y < y1; y++)
                    for (var x = x0; x < x1; x++)
                    {
                        var i = y * rig.Width + x;
                        var diff = MaxDifference(old[i], fresh[i]);
                        if (isPad)
                        {
                            var edge = Mathf.Min(cellTop - (y + .5f), y + .5f - cellBottom) / rig.Scale;
                            if (edge < .5f * tMax + 1.5f) { pad = Mathf.Max(pad, diff); continue; }
                        }
                        if (isSlip)
                        {
                            var fromTop = (cellTop - (y + .5f)) / rig.Scale;
                            if (fromTop > 1.5f * tMin - 1.5f && fromTop < 3.5f * tMax + 1.5f) { slip = Mathf.Max(slip, diff); continue; }
                        }
                        if (diff > worst) { worst = diff; worstMask = m; }
                    }
                }
                Log($"atlas {regime.Name} w={width} pass={pass} max8bitDiff={worst} (mask {worstMask}) slipFootprintMax={slip} padSlipMax={pad}");
                _atlasWorst = Math.Max(_atlasWorst, worst);
                if (worst > AtlasBound) Breaches.Add($"atlas {regime.Name} w={width} pass={pass}: {worst} > {AtlasBound}");
                var atlasRegion = new RectInt(0, 0, Mathf.CeilToInt((8 + columns * stride) * rig.Scale), Mathf.CeilToInt((8 + 16 * stride) * rig.Scale));
                WriteGolden($"atlas-{regime.Name}-w{width}-pass{pass}", rig, fresh, atlasRegion);
                if (pass == 0 || pass == 2) SaveSideBySide($"atlas-{regime.Name}-{width}-pass{pass}.png", rig, old, fresh, atlasRegion);
                _ = cells;
            }
        }
    }

    private static void ClearPage(Rig rig)
    {
        for (var i = rig.Page.childCount - 1; i >= 0; i--) UnityEngine.Object.DestroyImmediate(rig.Page.GetChild(i).gameObject);
    }

    // ---- Masked, late-configured and faded use ---------------------------------------------------------------------------

    private static InventoryGrid MakeGrid(RectTransform parent, float x, float y, float size, float iconMultiplier)
    {
        var grid = NewObject("Grid", parent, x, y, size).AddComponent<InventoryGrid>();
        Look(grid, iconMultiplier);
        return grid;
    }

    private static CellRecord SampleRecord(int m, Color icon, Color background) => new CellRecord
    {
        Mask = (byte) (m & 255), Present = true, Item = m >= 256, Conductivity = (byte) (m & 15), Icon = icon, Background = background
    };

    // Under a stencil Mask Unity draws a clone of the material, so a grid reconfigured after its first draw (Resize, orientation, Thermal,
    // look) must still draw as a grid configured that way from the start. Each step is compared with a fresh grid outside any mask.
    private static void Masked()
    {
        using var rig = new Rig(1920);
        var holder = NewObject("Mask", rig.Page, 100, 100, 500);
        holder.AddComponent<UnityEngine.UI.Image>();
        holder.AddComponent<Mask>().showMaskGraphic = false;
        var masked = MakeGrid((RectTransform) holder.transform, 20, 20, 300, 1f);
        ((RectTransform) masked.transform).sizeDelta = new Vector2(300, 300);

        // The masked grid stays enabled through every step (disabling and enabling it would rebuild its clone and hide a stale one); a fresh
        // unmasked grid with the same configuration sits 700 canvas units to its right in the same render, and the two regions are compared.
        void Fill(InventoryGrid grid, int w, int h)
        {
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                grid.SetCell(new int2(x, y), SampleRecord(x * 37 + y * 101 + 9, new Color(.9f, .5f, .2f), new Color(.1f, .2f, .5f, .9f)));
        }
        void Step(string name, Action<InventoryGrid> configure)
        {
            configure(masked);
            masked.Flush();
            var side = NewObject("Reference", rig.Page, 800, 100, 500);
            var reference = MakeGrid((RectTransform) side.transform, 20, 20, 300, 1f);
            ((RectTransform) reference.transform).sizeDelta = new Vector2(300, 300);
            configure(reference);
            reference.Flush();
            var drawn = rig.Render();
            UnityEngine.Object.DestroyImmediate(side);
            var worst = 0;
            var lit = 0;
            for (var y = 100; y < 600; y++)
            for (var x = 100; x < 600; x++)
            {
                worst = Mathf.Max(worst, MaxDifference(drawn[y * rig.Width + x], drawn[y * rig.Width + x + 700]));
                if (drawn[y * rig.Width + x].r > 30) lit++;
            }
            var clone = masked.canvasRenderer.GetMaterial() != masked.material;
            Log($"masked {name}: max8bitDiff against a fresh unmasked grid = {worst}, {lit} lit pixels; drawn through a stencil clone of the material: {clone}");
            _maskedWorst = Math.Max(_maskedWorst, worst);
            if (worst > 1) Breaches.Add($"masked {name}: {worst} > 1");
            if (lit == 0 || !clone) Breaches.Add($"masked {name}: the check drew nothing or not through a stencil clone, so it proves nothing");
        }
        // The reference helper configures a fresh grid with the same calls, so each step is a full configuration, not a delta.
        var steps = new List<Action<InventoryGrid>>();
        steps.Add(grid => { grid.Resize(1, 1, 32, new RectOffset(), GridOrientation.LowerLeft); Fill(grid, 1, 1); });
        steps.Add(grid => { grid.Resize(3, 3, 48, new RectOffset(), GridOrientation.UpperRight); Fill(grid, 3, 3); });
        steps.Add(grid => { grid.Thermal = true; });
        steps.Add(grid => { grid.RuleInset = 2f; });
        var applied = new List<Action<InventoryGrid>>();
        var names = new[] { "first draw", "resize 3x3 at 48, UpperRight", "late Thermal", "late RuleInset" };
        for (var i = 0; i < steps.Count; i++)
        {
            applied.Add(steps[i]);
            var upto = applied.ToArray();
            Step(names[i], grid => { foreach (var apply in upto) apply(grid); });
        }
    }

    // A look field changed on a live grid, with no Resize and no other write, reaches the pixels at the next Flush. Every look field is changed
    // in turn on a grid that has already been drawn through a stencil Mask; the result is compared in one render with a grid built with the
    // change, and the change is asserted visible by comparing that grid with one built without it.
    private static void LateLook()
    {
        using var rig = new Rig(1920);
        var fields = new (string name, Action<InventoryGrid> change, bool thermal)[]
        {
            ("RuleInset", g => g.RuleInset = 2.4f, false), ("RuleWidth", g => g.RuleWidth = 2f, false),
            ("ArmTexels", g => g.ArmTexels = 2f, false), ("FillInset", g => g.FillInset = 2f, false),
            ("Softness", g => g.Softness = 1.8f, false), ("RuleAlpha", g => g.RuleAlpha = .7f, false),
            ("BracketAlpha", g => g.BracketAlpha = .5f, false), ("FillAlpha", g => g.FillAlpha = .6f, false),
            ("BlobRadius", g => g.BlobRadius = .22f, true), ("PipeHalfWidth", g => g.PipeHalfWidth = .2f, true),
            ("Fillet", g => g.Fillet = .3f, true), ("PipeSoft", g => g.PipeSoft = 6f, true),
            ("IconTexel", g => g.IconTexel = 3f, false), ("BgTexel", g => g.BgTexel = 3f, false),
        };
        void Configure(InventoryGrid grid, bool thermal)
        {
            grid.Thermal = thermal;
            grid.Resize(4, 4, 64, new RectOffset(), GridOrientation.LowerLeft);
            for (var y = 0; y < 4; y++)
            for (var x = 0; x < 4; x++)
            {
                var record = SampleRecord(x * 37 + y * 101 + 9 + 256 * ((x + y) % 2), new Color(.9f, .5f, .2f), new Color(.1f, .2f, .5f, .9f));
                record.Conductivity = (byte) (x * 5 + y * 3 + 7);
                grid.SetCell(new int2(x, y), record);
            }
            grid.Flush();
        }
        InventoryGrid Place(float x, bool masked)
        {
            var side = NewObject("Place", rig.Page, x, 100, 500);
            if (masked)
            {
                side.AddComponent<UnityEngine.UI.Image>();
                side.AddComponent<Mask>().showMaskGraphic = false;
            }
            var grid = MakeGrid((RectTransform) side.transform, 20, 20, 300, 1f);
            ((RectTransform) grid.transform).sizeDelta = new Vector2(300, 300);
            return grid;
        }
        foreach (var (name, change, thermal) in fields)
        {
            ClearPage(rig);
            var live = Place(100, true);
            Configure(live, thermal);
            rig.Render();
            change(live);
            live.Flush();
            var changed = Place(800, false);
            change(changed);
            Configure(changed, thermal);
            var unchanged = Place(1300, false);
            Configure(unchanged, thermal);
            var drawn = rig.Render();
            var worst = 0;
            var visible = 0;
            for (var y = 100; y < 600; y++)
            for (var x = 100; x < 600; x++)
            {
                worst = Mathf.Max(worst, MaxDifference(drawn[y * rig.Width + x], drawn[y * rig.Width + x + 700]));
                visible = Mathf.Max(visible, MaxDifference(drawn[y * rig.Width + x + 700], drawn[y * rig.Width + x + 1200]));
            }
            Log($"late look {name}: live grid against a grid built with the change = {worst}; the change moves the picture by {visible}");
            _maskedWorst = Math.Max(_maskedWorst, worst);
            if (worst > 1) Breaches.Add($"late look {name}: {worst} > 1");
            if (visible < 8) Breaches.Add($"late look {name}: the change is not visible ({visible}), so the check proves nothing");
        }
    }

    // The vertex alpha (a CanvasGroup fade, the drag ghost's half alpha) and a RectMask2D clip, against the same two on the sprite cells.
    private static void AlphaAndClip()
    {
        using var oracle = new Oracle();
        var panel = oracle.Panel;
        using var rig = new Rig(1920);
        const float stride = 40;
        foreach (var (name, alpha, clip) in new[] { ("opaque", 1f, false), ("quarter alpha", .25f, false), ("half alpha", .5f, false), ("RectMask2D", 1f, true), ("RectMask2D and half alpha", .5f, true) })
        {
            // Old: the cells under the clip rect (children of a RectMask2D object).
            Transform OldRoot()
            {
                ClearPage(rig);
                if (!clip) return rig.Page;
                var mask = NewObject("Clip", rig.Page, 8 + 3 * stride - 9f, 8 + 1 * stride + 5f, 0);
                mask.AddComponent<RectMask2D>();
                var rect = (RectTransform) mask.transform;
                rect.sizeDelta = new Vector2(6 * stride + 3.5f, 4 * stride + 7f);
                return rect;
            }
            var origin = clip ? new Vector2(8 + 3 * stride - 9f, 8 + 1 * stride + 5f) : Vector2.zero;
            var (iconColor, bgColor) = Passes[1];
            var oldParent = OldRoot();
            for (var m = 0; m < 64; m++)
            {
                if (m + 128 == 136) continue; // Nodes8BG_136 carries a wrong pad (see the atlas)
                var cell = UnityEngine.Object.Instantiate(panel.NodePrototype.gameObject, oldParent, false);
                cell.SetActive(true);
                var rect = (RectTransform) cell.transform;
                rect.anchorMin = rect.anchorMax = Vector2.zero;
                rect.pivot = Vector2.zero;
                rect.anchoredPosition = new Vector2(8 + m % 16 * stride, 8 + m / 16 * stride) - origin;
                rect.sizeDelta = new Vector2(32, 32);
                var node = cell.GetComponent<InventoryCell>();
                node.Background.color = new Color(bgColor.r, bgColor.g, bgColor.b, bgColor.a * alpha);
                node.Icon.sprite = panel.NodeTextures[m + 128];
                node.Background.sprite = panel.NodeBackgroundTextures[(m + 128) & 255];
                node.Icon.color = new Color(iconColor.r, iconColor.g, iconColor.b, iconColor.a * alpha);
            }
            var old = rig.Render();
            var newParent = OldRoot();
            for (var m = 0; m < 64; m++)
            {
                if (m + 128 == 136) continue;
                var grid = MakeGrid((RectTransform) newParent, 0, 0, 32, 1f);
                var rect = (RectTransform) grid.transform;
                rect.anchoredPosition = new Vector2(8 + m % 16 * stride, 8 + m / 16 * stride) - origin;
                grid.color = new Color(1, 1, 1, alpha);
                grid.Resize(1, 1, 32, new RectOffset(), GridOrientation.LowerLeft);
                grid.SetCell(new int2(0, 0), SampleRecord(m + 128, iconColor, bgColor));
            }
            var fresh = rig.Render();
            var worst = 0;
            var lit = 0;
            for (var i = 0; i < old.Length; i++)
            {
                worst = Mathf.Max(worst, MaxDifference(old[i], fresh[i]));
                if (fresh[i].r + fresh[i].g + fresh[i].b > 30) lit++;
            }
            Log($"{name}: max8bitDiff against the sprite cells = {worst}, {lit} lit pixels");
            _alphaClipWorst = Math.Max(_alphaClipWorst, worst);
            if (lit == 0) Breaches.Add($"{name}: nothing drawn");
            if (worst > AtlasBound) Breaches.Add($"{name}: {worst} > {AtlasBound}");
            var clipRegion = new RectInt(0, 0, Mathf.CeilToInt(8 + 16 * stride), Mathf.CeilToInt(8 + 4 * stride));
            WriteGolden($"alpha-clip-{name.Replace(' ', '-')}", rig, fresh, clipRegion);
            SaveSideBySide($"alpha-clip-{name.Replace(' ', '-')}.png", rig, old, fresh, clipRegion);
        }
    }

    // The shader's keyword variants: with and without UNITY_UI_CLIP_RECT and UNITY_UI_ALPHACLIP it reports no shader error and draws what the
    // plain variant draws (the clip rect is opened wide, so clipping changes nothing).
    private static void Variants()
    {
        var shader = GridShader();
        var errors = UnityEditor.ShaderUtil.GetShaderMessages(shader).Where(m => m.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error).ToArray();
        Log($"shader messages: {UnityEditor.ShaderUtil.GetShaderMessageCount(shader)} total, {errors.Length} errors");
        foreach (var error in errors) Breaches.Add($"shader error: {error.message} ({error.file}:{error.line})");
        using var rig = new Rig(1920);
        Color32[] Draw(string[] keywords)
        {
            ClearPage(rig);
            var grid = NewObject("Variant", rig.Page, 16, 16, 32).AddComponent<InventoryGrid>();
            Look(grid, 1f);
            grid.Resize(1, 1, 32, new RectOffset(), GridOrientation.LowerLeft);
            grid.SetCell(new int2(0, 0), new CellRecord { Mask = 0b10011001, Present = true, Item = true, Icon = new Color(.9f, .5f, .2f), Background = new Color(0, 0, 0, .9f) });
            grid.Flush();
            foreach (var keyword in keywords) grid.material.EnableKeyword(keyword);
            grid.material.SetVector("_ClipRect", new Vector4(-1e5f, -1e5f, 1e5f, 1e5f));
            return rig.Render();
        }
        var plain = Draw(new string[0]);
        foreach (var keywords in new[] { new[] { "UNITY_UI_CLIP_RECT" }, new[] { "UNITY_UI_ALPHACLIP" }, new[] { "UNITY_UI_CLIP_RECT", "UNITY_UI_ALPHACLIP" } })
        {
            var drawn = Draw(keywords);
            var worst = 0;
            for (var i = 0; i < plain.Length; i++) worst = Mathf.Max(worst, MaxDifference(plain[i], drawn[i]));
            Log($"variant {string.Join("+", keywords)} max8bitDiff against the plain variant = {worst}");
            if (worst > 0) Breaches.Add($"variant {string.Join("+", keywords)} differs from the plain variant by {worst}");
        }
    }

    // Thermal pipes: the 16 pipe sprites against the grid's blob and capsules, icon layer only. With -fitThermal the four look
    // parameters are first fitted to the sprites by least squares (Nelder-Mead on the squared difference of both sizes) and printed.
    private static void Thermal(bool fit)
    {
        using var oracle = new Oracle();
        var panel = oracle.Panel;
        const float stride = 48;
        var sizes = new[] { 32f, 16f };
        var rigs = sizes.Select(_ => new Rig(1920)).ToArray();
        var olds = new Color32[sizes.Length][];
        for (var k = 0; k < sizes.Length; k++)
        {
            var rig = rigs[k];
            ClearPage(rig);
            for (var m = 0; m < 16; m++)
            {
                var cell = UnityEngine.Object.Instantiate(panel.NodePrototype.gameObject, rig.Page, false);
                cell.SetActive(true);
                var rect = (RectTransform) cell.transform;
                rect.anchorMin = rect.anchorMax = Vector2.zero;
                rect.pivot = Vector2.zero;
                rect.anchoredPosition = new Vector2(8 + m * stride, 8);
                rect.sizeDelta = new Vector2(sizes[k], sizes[k]);
                var node = cell.GetComponent<InventoryCell>();
                node.Background.color = new Color(0, 0, 0, 0);
                node.Icon.sprite = panel.ThermalTextures[m];
                node.Icon.color = Color.white;
            }
            olds[k] = rig.Render();
            ClearPage(rig);
        }
        var grids = new InventoryGrid[sizes.Length][];
        for (var k = 0; k < sizes.Length; k++)
        {
            grids[k] = new InventoryGrid[16];
            for (var m = 0; m < 16; m++)
            {
                var grid = NewObject("Pipes " + m, rigs[k].Page, 8 + m * stride, 8, sizes[k]).AddComponent<InventoryGrid>();
                Look(grid, 1f);
                grid.Thermal = true;
                grid.Resize(1, 1, sizes[k], new RectOffset(), GridOrientation.LowerLeft);
                grid.SetCell(new int2(0, 0), new CellRecord
                {
                    Mask = 0, Present = true, Item = false, Conductivity = (byte) m, Icon = Color.white, Background = new Color(0, 0, 0, 0)
                });
                grids[k][m] = grid;
            }
        }

        double[] Rms(int k, Color32[] fresh)
        {
            var result = new double[16];
            for (var m = 0; m < 16; m++)
            {
                double sum = 0;
                var n = 0;
                for (var y = 6; y < 8 + sizes[k] + 2; y++)
                for (var x = 8 + m * (int) stride - 2; x < 8 + m * (int) stride + sizes[k] + 2; x++)
                {
                    var i = y * rigs[k].Width + x;
                    var d = (olds[k][i].r - fresh[i].r) / 255.0;
                    sum += d * d;
                    n++;
                }
                result[m] = Math.Sqrt(sum / n);
            }
            return result;
        }

        void Apply(double[] p)
        {
            foreach (var row in grids)
            foreach (var grid in row)
            {
                grid.BlobRadius = (float) p[0];
                grid.PipeHalfWidth = (float) p[1];
                grid.Fillet = (float) p[2];
                grid.PipeSoft = (float) p[3];
                grid.SetMaterialDirty();
            }
        }

        double Cost(double[] p)
        {
            Apply(p);
            double total = 0;
            for (var k = 0; k < sizes.Length; k++) total += Rms(k, rigs[k].Render()).Sum(r => r * r);
            return total;
        }

        var best = new double[] { grids[0][0].BlobRadius, grids[0][0].PipeHalfWidth, grids[0][0].Fillet, grids[0][0].PipeSoft };
        if (fit)
        {
            var simplex = new double[5][];
            var cost = new double[5];
            for (var i = 0; i < 5; i++)
            {
                simplex[i] = (double[]) best.Clone();
                if (i > 0) simplex[i][i - 1] *= 1.15;
                cost[i] = Cost(simplex[i]);
            }
            for (var iteration = 0; iteration < 120; iteration++)
            {
                var order = Enumerable.Range(0, 5).OrderBy(i => cost[i]).ToArray();
                simplex = order.Select(i => simplex[i]).ToArray();
                cost = order.Select(i => cost[i]).ToArray();
                var centroid = new double[4];
                for (var i = 0; i < 4; i++) for (var d = 0; d < 4; d++) centroid[d] += simplex[i][d] / 4;
                double[] Along(double t) => Enumerable.Range(0, 4).Select(d => Math.Max(1e-3, centroid[d] + t * (simplex[4][d] - centroid[d]))).ToArray();
                var reflected = Along(-1);
                var reflectedCost = Cost(reflected);
                if (reflectedCost < cost[0])
                {
                    var expanded = Along(-2);
                    var expandedCost = Cost(expanded);
                    if (expandedCost < reflectedCost) { simplex[4] = expanded; cost[4] = expandedCost; }
                    else { simplex[4] = reflected; cost[4] = reflectedCost; }
                }
                else if (reflectedCost < cost[3]) { simplex[4] = reflected; cost[4] = reflectedCost; }
                else
                {
                    var contracted = Along(.5);
                    var contractedCost = Cost(contracted);
                    if (contractedCost < cost[4]) { simplex[4] = contracted; cost[4] = contractedCost; }
                    else
                        for (var i = 1; i < 5; i++)
                        {
                            for (var d = 0; d < 4; d++) simplex[i][d] = simplex[0][d] + .5 * (simplex[i][d] - simplex[0][d]);
                            cost[i] = Cost(simplex[i]);
                        }
                }
            }
            var bestIndex = Enumerable.Range(0, 5).OrderBy(i => cost[i]).First();
            best = simplex[bestIndex];
            Log($"thermal fit BlobRadius={best[0]:F4} PipeHalfWidth={best[1]:F4} Fillet={best[2]:F4} PipeSoft={best[3]:F4} cost={cost[bestIndex]:F5}");
        }

        Apply(best);
        for (var k = 0; k < sizes.Length; k++)
        {
            var fresh = rigs[k].Render();
            var rms = Rms(k, fresh);
            var worst = rms.Max();
            Log($"thermal S{sizes[k]} worstRms={worst:F4} (mask {Array.IndexOf(rms, worst)})");
            _thermalWorst = Math.Max(_thermalWorst, worst);
            if (worst > ThermalBound) Breaches.Add($"thermal S{sizes[k]}: rms {worst:F4} > {ThermalBound}");
            var thermalRegion = new RectInt(0, 0, Mathf.CeilToInt(8 + 16 * stride), Mathf.CeilToInt(8 + sizes[k] + 8));
            WriteGolden($"thermal-S{sizes[k]}", rigs[k], fresh, thermalRegion);
            SaveSideBySide($"thermal-S{sizes[k]}.png", rigs[k], olds[k], fresh, thermalRegion);
        }
        foreach (var rig in rigs) rig.Dispose();
    }


    // ---- Real hull ------------------------------------------------------------------------------------------------------

    private sealed class Fixture : IDisposable
    {
        public ItemManager Items;
        public Zone Zone;
        public Entity Ship;
        public HullData Hull;
        public ActionGameManager Manager;
        private readonly List<UnityEngine.Object> _objects = new List<UnityEngine.Object>();

        public static Fixture Build()
        {
            var fixture = new Fixture();
            var root = Directory.GetParent(Application.dataPath)!.FullName;
            // The catalog is a package stack: the shipped catalog plus the ship packages under GameData/Mods, composed the way the game does.
            var derived = Path.Combine(Path.GetTempPath(), $"inventory-grid-parity-{Guid.NewGuid():N}.cc");
            var composition = ShipModCatalog.Compose(Path.Combine(root, "GameData", "Aetheria.cc"), derived, Path.Combine(root, "GameData", "Mods"));
            Log($"packages composed: {string.Join(", ", composition.Included)}; excluded {composition.Excluded.Length}");
            var cache = AetheriaStores.Open(derived);
            var settings = AssetDatabase.LoadAssetAtPath<GameSettings>("Assets/Resources/Settings.asset")?.GameplaySettings
                ?? throw new InvalidOperationException("No Settings.asset.");
            fixture.Items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
            fixture.Zone = new Zone(fixture.Items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Parity", Owner = null }, null);

            // The hull whose hardpoints carry the most distinct types, among those a Loadout fits: a faction's boss loadout
            // first, else any Loadout naming the hull.
            var loadouts = new Dictionary<string, Loadout>();
            foreach (var faction in cache.GetAll<Faction>())
                if (Loadouts.BossOf(cache, faction, out _) is { } boss && cache.Get(boss.Hull) is { } bossHull)
                    loadouts.TryAdd(bossHull.Name, boss);
            foreach (var loadout in cache.GetAll<Loadout>())
                if (cache.Get(loadout.Hull) is { } hull) loadouts.TryAdd(hull.Name, loadout);
            Log($"catalog: {cache.GetAll<Faction>().Count()} factions, {cache.GetAll<Loadout>().Count()} loadouts ({loadouts.Count} by hull), {cache.GetAll<ItemData>().OfType<HullData>().Count()} hulls");
            foreach (var l in cache.GetAll<Loadout>()) Log($"loadout {l.Name}: hull key {l.Hull.Key.Value} resolves {cache.Get(l.Hull)?.Name ?? "null"}");
            foreach (var h in cache.GetAll<ItemData>().OfType<HullData>()) Log($"hull {h.Name} {h.HullType} key {cache.RefOf(h).Key.Value} types {h.Hardpoints.Select(x => x.Type).Distinct().Count()}");
            var candidate = cache.GetAll<ItemData>().OfType<HullData>()
                .Where(hull => hull.HullType == HullType.Ship && loadouts.ContainsKey(hull.Name))
                .OrderByDescending(hull => hull.Hardpoints.Select(h => h.Type).Distinct().Count())
                .ThenBy(hull => hull.Name, StringComparer.Ordinal)
                .FirstOrDefault() ?? throw new InvalidOperationException("No ship hull has a Loadout.");
            var chosen = loadouts[candidate.Name];
            FactionProductData Choose(CraftedItemData design)
            {
                var key = cache.RefOf(design).Key;
                return cache.GetAll<FactionProductData>().Where(product => product.Design.Key.Equals(key))
                    .OrderBy(product => product.Name, StringComparer.Ordinal).FirstOrDefault();
            }
            var failures = new List<string>();
            fixture.Ship = Loadouts.Materialize(fixture.Items, fixture.Zone, chosen, Choose, failures)
                ?? throw new InvalidOperationException($"Cannot build {candidate.Name}: {string.Join("; ", failures)}");
            fixture.Hull = candidate;

            // The loadout carries no cargo bay: fit the smallest bay design the hull takes, and store three distinct commodities in it.
            if (!fixture.Ship.CargoBays.Any())
                foreach (var bay in cache.GetAll<ItemData>().OfType<CargoBayData>().OrderBy(b => b.InteriorShape.Width * b.InteriorShape.Height))
                {
                    var unit = (EquippableItem) fixture.Items.CreateInstance(fixture.Items.CreateLot(bay, default, Loadouts.UnbrandedQuality));
                    if (fixture.Ship.TryFindSpace(unit, out var spot) && fixture.Ship.TryEquip(unit, spot)) break;
                }
            var cargo = fixture.Ship.CargoBays.FirstOrDefault() ?? throw new InvalidOperationException("No cargo bay design fits the hull.");
            foreach (var commodity in cache.GetAll<ItemData>().OfType<SimpleCommodityData>().Take(8))
            {
                var stack = new SimpleCommodity { Data = cache.RefOf<ItemData>(commodity), Quantity = 1 };
                cargo.TryStore(stack);
            }
            var stored = cargo.Occupancy.Cast<ItemInstance>().Where(i => i != null).Distinct().Count();
            Log($"cargo bay {cargo.Data.Name}: {stored} distinct stored items");
            if (stored < 3) throw new InvalidOperationException($"The cargo bay holds {stored} items, want at least 3.");
            Log($"hull {candidate.Name}: {candidate.Hardpoints.Select(h => h.Type).Distinct().Count()} hardpoint types, {candidate.Shape.Width}x{candidate.Shape.Height} cells, {fixture.Ship.Equipment.Count} items fitted, {fixture.Ship.CargoBays.Count()} cargo bays");

            var managerObject = new GameObject("Parity game manager");
            fixture._objects.Add(managerObject);
            fixture.Manager = managerObject.AddComponent<ActionGameManager>();
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            typeof(ActionGameManager).GetProperty("Instance", Any).SetValue(null, fixture.Manager);
            typeof(ActionGameManager).GetProperty("ItemManager", Any).GetSetMethod(true).Invoke(fixture.Manager, new object[] { fixture.Items });
            typeof(ActionGameManager).GetProperty("Zone", Any).GetSetMethod(true).Invoke(fixture.Manager, new object[] { fixture.Zone });
            fixture.Manager.CurrentEntity = fixture.Ship as Ship;
            return fixture;
        }

        public void Dispose()
        {
            foreach (var o in _objects) if (o) UnityEngine.Object.DestroyImmediate(o);
        }
    }

    private struct HullState
    {
        public string Name;
        public bool Hud, Enemy, Thermal, Cargo;
        public Action<InventoryPanel, Fixture> Setup;
    }

    private static void Hull()
    {
        using var fixture = Fixture.Build();
        var states = new[]
        {
            new HullState { Name = "menu" },
            new HullState { Name = "hud", Hud = true },
            new HullState { Name = "enemy", Hud = true, Enemy = true },
            new HullState
            {
                Name = "hover",
                Setup = (panel, f) =>
                {
                    var item = f.Ship.Equipment.First(e => e.EquippableItem != null).EquippableItem;
                    var occupancy = new Shape(f.Hull.Shape.Width, f.Hull.Shape.Height);
                    foreach (var v in f.Hull.Shape.AllCoordinates.Where(c => f.Hull.Shape[c]).Take(5)) occupancy[v] = true;
                    panel.FakeItem = item;
                    panel.FakeOccupancy = occupancy;
                }
            },
            new HullState
            {
                Name = "drag",
                Setup = (panel, f) =>
                {
                    var item = f.Ship.Equipment.First(e => e.EquippableItem != null);
                    panel.IgnoreOccupancy = f.Hull.Shape.Inset(item.Data.Shape, item.Position, item.EquippableItem.Rotation);
                }
            },
            new HullState { Name = "thermal", Thermal = true },
            new HullState { Name = "cargo", Cargo = true },
        };

        foreach (var width in new[] { 1920, 2560 })
        using (var rig = new Rig(width))
        foreach (var state in states)
            HullStateCheck(rig, fixture, state, width);
    }

    // The scene's own panel, copied into the rig page as it is authored: nothing about its rect, cell size, start corner, Flip or
    // multiplier is set here. The scene is opened additively for the copy and closed.
    private static GameObject SceneClone(string path, RectTransform page)
    {
        var scene = EditorSceneManager.OpenScene("Assets/Scenes/ARPG.unity", OpenSceneMode.Additive);
        try
        {
            var slash = path.IndexOf('/');
            var root = scene.GetRootGameObjects().FirstOrDefault(o => o.name == path.Substring(0, slash)) ?? throw new InvalidOperationException("No root " + path.Substring(0, slash) + " in ARPG.unity");
            var found = root.transform.Find(path.Substring(slash + 1)) ?? throw new InvalidOperationException("No " + path + " in ARPG.unity");
            var copy = UnityEngine.Object.Instantiate(found.gameObject, page, false);
            copy.SetActive(true);
            return copy;
        }
        finally { EditorSceneManager.CloseScene(scene, true); }
    }

    private static void HullStateCheck(Rig rig, Fixture fixture, HullState state, int width)
    {
        ClearPage(rig);
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
        var panelObject = state.Hud
            ? SceneClone(state.Enemy ? "Canvas/Gameplay/Enemy Inventory" : "Canvas/Gameplay/Hud Schematic/Inventory", rig.Page)
            : (GameObject) PrefabUtility.InstantiatePrefab(prefab, rig.Page);
        var panel = panelObject.GetComponent<InventoryPanel>() ?? panelObject.GetComponentInChildren<InventoryPanel>(true);
        panel.GameManager = fixture.Manager;
        if (!panel.Settings) panel.Settings = AssetDatabase.LoadAssetAtPath<GameSettings>("Assets/Resources/Settings.asset");
        panel.NodePrototype.gameObject.SetActive(false);
        var panelRect = (RectTransform) panel.transform;
        if (!state.Hud)
        {
            panelRect.anchorMin = panelRect.anchorMax = new Vector2(.5f, .5f);
            panelRect.pivot = new Vector2(.5f, .5f);
            panelRect.anchoredPosition = Vector2.zero;
            panelRect.sizeDelta = new Vector2(1200, 900);
        }
        var iconMultiplier = panel.NodePrototype.GetComponent<InventoryCell>().Icon.pixelsPerUnitMultiplier;
        var grid = panel.Grid;
        state.Setup?.Invoke(panel, fixture);
        // A bay shown after the thermal view on the same panel must not draw pipes.
        if (state.Cargo) panel.Display(fixture.Ship, false, true);
        if (state.Cargo) panel.Display(fixture.Ship.CargoBays.First());
        else panel.Display(fixture.Ship, state.Hud, state.Thermal);
        MutateLook(panel, state);
        // The container of the cells lays them out (the menu's Content sizes itself to them).
        LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform) grid.transform.parent);
        Canvas.ForceUpdateCanvases();

        // The temperature display follows the first cell in Update, which edit mode never runs: run it once, without the labels, which
        // need the player's settings.
        if (panel.TemperatureDisplay && state.Name != "cargo")
        {
            panel.MinTempLabel = panel.MaxTempLabel = null;
            typeof(InventoryPanel).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(panel, null);
        }
        var records = LiveRecords(grid);
        var columns = grid.Width;
        var rows = grid.Height;
        var gridRect = grid.rectTransform;
        CountBranches(fixture, panel, state, records);
        CompareGolden(rig, state, panel, records, width);

        // The live panel as it draws.
        var fresh = rig.Render();

        // The oracle: the sheets' own sprite cells of the same records at the live cell rects, the grid hidden.
        var cellRects = new Dictionary<int2, RectTransform>();
        var oracle = new Dictionary<int2, InventoryCell>();
        foreach (var (v, record) in records)
        {
            var cell = panel.NodePrototype.Instantiate<InventoryCell>();
            // Under the grid's own object: in the same mask as the grid and outside the container's layout group (the menu's), which would
            // move them. The grid is hidden by a clear vertex colour, not by disabling it: a disabled grid leaves the layout and the
            // container collapses.
            cell.transform.SetParent(grid.transform, false);
            var rect = (RectTransform) cell.transform;
            var at = grid.CellRect(v);
            rect.anchorMin = rect.anchorMax = Vector2.zero;
            rect.pivot = Vector2.zero;
            rect.sizeDelta = at.size;
            rect.position = gridRect.TransformPoint(at.min);
            cell.Background.sprite = panel.NodeBackgroundTextures[record.Mask];
            cell.Background.color = record.Background;
            cell.Icon.sprite = state.Thermal ? panel.ThermalTextures[record.Conductivity] : panel.NodeTextures[record.Mask + (record.Item ? 256 : 0)];
            cell.Icon.color = record.Icon;
            oracle.Add(v, cell);
            cellRects.Add(v, rect);
        }
        grid.color = Color.clear;
        var old = rig.Render();
        grid.color = Color.white;
        foreach (var cell in oracle.Values) cell.gameObject.SetActive(false);

        // Judge the whole panel's pixels; cells whose sprite has a known authoring slip are judged outside its footprint.
        var camera = rig.Camera;
        Rect PixelRect(RectTransform rect)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            var a = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
            var b = RectTransformUtility.WorldToScreenPoint(camera, corners[2]);
            return Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
        }
        var excluded = new bool[rig.Width * rig.Height];
        var ties = 0;
        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxX = 0;
        var maxY = 0;
        foreach (var (v, record) in records)
        {
            var pixels = PixelRect(cellRects[v]);
            minX = Mathf.Min(minX, Mathf.FloorToInt(pixels.xMin));
            minY = Mathf.Min(minY, Mathf.FloorToInt(pixels.yMin));
            maxX = Mathf.Max(maxX, Mathf.CeilToInt(pixels.xMax));
            maxY = Mathf.Max(maxY, Mathf.CeilToInt(pixels.yMax));
            // A pixel centre exactly on a cell boundary (panels at half-pixel offsets at 1920) is not judged. The sprite cells are separate
            // quads whose edges the rasteriser resolves by float noise: the pixel comes out as one neighbour or the other, or as both
            // (the additive icon doubled), and the choice moves with the panel's offset. The grid draws it from one cell by the
            // floor of its coordinate, so a boundary pixel can differ from the sprite cells by one seam's worth of rule or bracket
            // tip. Trying the fill rule with float slack in the shader matched no better (the menu stayed at 122, the enemy state
            // went from 1 to 131), so the shader keeps the plain floor.
            for (var y = Mathf.Max(0, Mathf.FloorToInt(pixels.yMin) - 1); y < Mathf.Min(rig.Height, Mathf.CeilToInt(pixels.yMax) + 1); y++)
            for (var x = Mathf.Max(0, Mathf.FloorToInt(pixels.xMin) - 1); x < Mathf.Min(rig.Width, Mathf.CeilToInt(pixels.xMax) + 1); x++)
                if (Mathf.Abs(x + .5f - pixels.xMin) < .01f || Mathf.Abs(x + .5f - pixels.xMax) < .01f ||
                    Mathf.Abs(y + .5f - pixels.yMin) < .01f || Mathf.Abs(y + .5f - pixels.yMax) < .01f)
                {
                    if (!excluded[y * rig.Width + x]) ties++;
                    excluded[y * rig.Width + x] = true;
                }
            var iconMask = record.Mask | (record.Item ? 256 : 0);
            var slip = (!state.Thermal && (iconMask == 33 || iconMask == 289)) || record.Mask == 33;
            var padSlip = record.Mask == 136 || (!state.Thermal && iconMask == 392);
            if (!slip && !padSlip) continue;
            var texelMin = Mathf.Min(InventoryGrid.TexelOf(66f, iconMultiplier), InventoryGrid.TexelOf(100f, 1f)) * rig.Scale;
            var texelMax = Mathf.Max(InventoryGrid.TexelOf(66f, iconMultiplier), InventoryGrid.TexelOf(100f, 1f)) * rig.Scale;
            for (var y = Mathf.Max(0, Mathf.FloorToInt(pixels.yMin) - 2); y < Mathf.Min(rig.Height, Mathf.CeilToInt(pixels.yMax) + 2); y++)
            for (var x = Mathf.Max(0, Mathf.FloorToInt(pixels.xMin) - 2); x < Mathf.Min(rig.Width, Mathf.CeilToInt(pixels.xMax) + 2); x++)
            {
                var fromTop = pixels.yMax - (y + .5f);
                var fromBottom = y + .5f - pixels.yMin;
                if (slip && fromTop > 1.5f * texelMin - 1.5f && fromTop < 3.5f * texelMax + 1.5f) excluded[y * rig.Width + x] = true;
                if (padSlip && Mathf.Min(fromTop, fromBottom) < .5f * texelMax + 1.5f) excluded[y * rig.Width + x] = true;
            }
        }
        var worst = 0;
        var worstAt = (0, 0);
        for (var y = Mathf.Max(0, minY - 2); y < Mathf.Min(rig.Height, maxY + 2); y++)
        for (var x = Mathf.Max(0, minX - 2); x < Mathf.Min(rig.Width, maxX + 2); x++)
        {
            var i = y * rig.Width + x;
            var diff = MaxDifference(old[i], fresh[i]);
            if (!excluded[i] && diff > worst) { worst = diff; worstAt = (x, y); }
        }
        if (worst > AtlasBound)
        {
            var perCell = new List<(int diff, int2 v, string at)>();
            foreach (var (v, record) in records)
            {
                var pixels = PixelRect(cellRects[v]);
                var cellWorst = 0;
                var at = "";
                for (var y = Mathf.Max(0, Mathf.FloorToInt(pixels.yMin)); y < Mathf.Min(rig.Height, Mathf.CeilToInt(pixels.yMax)); y++)
                for (var x = Mathf.Max(0, Mathf.FloorToInt(pixels.xMin)); x < Mathf.Min(rig.Width, Mathf.CeilToInt(pixels.xMax)); x++)
                    if (!excluded[y * rig.Width + x])
                    {
                        var d = MaxDifference(old[y * rig.Width + x], fresh[y * rig.Width + x]);
                        if (d > cellWorst) { cellWorst = d; at = $"px {x},{y} cell px [{pixels.xMin:F2},{pixels.xMax:F2}]x[{pixels.yMin:F2},{pixels.yMax:F2}] old {old[y * rig.Width + x]} new {fresh[y * rig.Width + x]}"; }
                    }
                if (cellWorst > AtlasBound) perCell.Add((cellWorst, v, at));
            }
            foreach (var (diff, v, where) in perCell.OrderByDescending(c => c.diff).Take(8))
            {
                var r = records[v];
                Log($"  worst cell {v.x},{v.y} {where}: diff {diff} mask {r.Mask} ({Convert.ToString(r.Mask, 2).PadLeft(8, '0')}) item {r.Item} icon {r.Icon} bg {r.Background} sprite {oracle[v].Icon.sprite.name}/{oracle[v].Background.sprite.name}");
            }
        }
        Log($"hull {state.Name} w={width} cells={records.Count} max8bitDiff={worst} at {worstAt} boundaryPixelsNotJudged={ties}" + (state.Thermal ? " (thermal: the pipes are a fit, judged by cell rms)" : ""));
        if (!state.Thermal) _hullWorst = Math.Max(_hullWorst, worst);
        if (!state.Thermal && worst > AtlasBound) Breaches.Add($"hull {state.Name} w={width}: {worst} > {AtlasBound}");
        if (state.Thermal)
        {
            var worstRms = 0.0;
            foreach (var (v, _) in records)
            {
                var pixels = PixelRect(cellRects[v]);
                double sum = 0;
                var n = 0;
                for (var y = Mathf.Max(0, Mathf.FloorToInt(pixels.yMin)); y < Mathf.Min(rig.Height, Mathf.CeilToInt(pixels.yMax)); y++)
                for (var x = Mathf.Max(0, Mathf.FloorToInt(pixels.xMin)); x < Mathf.Min(rig.Width, Mathf.CeilToInt(pixels.xMax)); x++)
                {
                    var d = (old[y * rig.Width + x].r - fresh[y * rig.Width + x].r) / 255.0;
                    sum += d * d;
                    n++;
                }
                if (n > 0) worstRms = Math.Max(worstRms, Math.Sqrt(sum / n));
            }
            Log($"hull thermal w={width} worst cell rms={worstRms:F4}");

            // The background layer of every thermal cell, icons hidden in both paths, judged by the atlas bound.
            foreach (var cell in oracle.Values)
            {
                cell.gameObject.SetActive(true);
                var hidden = cell.Icon.color;
                hidden.a = 0;
                cell.Icon.color = hidden;
            }
            grid.color = Color.clear;
            var old2 = rig.Render();
            foreach (var cell in oracle.Values) cell.gameObject.SetActive(false);
            grid.color = Color.white;
            foreach (var (v, record) in records)
            {
                var hiddenRecord = record;
                hiddenRecord.Icon.a = 0;
                grid.SetCell(v, hiddenRecord);
            }
            var fresh2 = rig.Render();
            var worstBackground = 0;
            for (var y = Mathf.Max(0, minY - 2); y < Mathf.Min(rig.Height, maxY + 2); y++)
            for (var x = Mathf.Max(0, minX - 2); x < Mathf.Min(rig.Width, maxX + 2); x++)
                if (!excluded[y * rig.Width + x]) worstBackground = Mathf.Max(worstBackground, MaxDifference(old2[y * rig.Width + x], fresh2[y * rig.Width + x]));
            Log($"hull thermal w={width} background layer max8bitDiff={worstBackground}");
            _hullWorst = Math.Max(_hullWorst, worstBackground);
            if (worstBackground > AtlasBound) Breaches.Add($"hull thermal background w={width}: {worstBackground} > {AtlasBound}");
            _thermalHullWorst = Math.Max(_thermalHullWorst, worstRms);
            if (worstRms > ThermalHullBound) Breaches.Add($"hull thermal w={width}: cell rms {worstRms:F4} > {ThermalHullBound}");
        }

        // Hit-testing: CellAt returns the cell at every cell centre and nothing over an absent cell; empty cells pass clicks through.
        var misses = 0;
        var centres = 0;
        for (var y = 0; y < rows; y++)
        for (var x = 0; x < columns; x++)
        {
            var cell = new int2(x, y);
            var world = gridRect.TransformPoint(grid.CellRect(cell).center);
            var screen = RectTransformUtility.WorldToScreenPoint(camera, world);
            var hit = grid.CellAt(screen, camera, out var found, out _);
            var valid = grid.IsRaycastLocationValid(screen, camera);
            centres++;
            if (records.ContainsKey(cell) ? !(hit && found.Equals(cell) && valid) : valid) misses++;
        }
        Log($"hull {state.Name} w={width} hit-test centres={centres} wrong={misses}");
        if (misses > 0) Breaches.Add($"hull {state.Name} w={width}: {misses} hit-test centres wrong");

        if (_pngOut != null && minX < int.MaxValue)
        {
            var x0 = Mathf.Max(0, minX - 8);
            var y0 = Mathf.Max(0, minY - 8);
            var region = new RectInt(x0, y0, Mathf.Min(rig.Width, maxX + 8) - x0, Mathf.Min(rig.Height, maxY + 8) - y0);
            SaveSideBySide($"hull-{state.Name}-{width}.png", rig, old, fresh, region);
        }
        ClearPage(rig);
    }

    // ---- Interaction: pointer events through the grid ----------------------------------------------------------------------

    private static void Check(bool holds, string what)
    {
        Log((holds ? "ok " : "FAILED ") + "interact: " + what);
        if (!holds) Breaches.Add("interact: " + what);
    }

    private static Rect ScreenRect(Camera camera, RectTransform rect)
    {
        var corners = new Vector3[4];
        rect.GetWorldCorners(corners);
        var a = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
        var b = RectTransformUtility.WorldToScreenPoint(camera, corners[2]);
        return Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
    }

    // Two prefab panels (equipment and cargo) and a drag parent on one page, an event system, and events sent to the grids with
    // ExecuteEvents at cell centres: what the input module would send, with the canvas' raycaster as the event module.
    private static void Interact()
    {
        using var fixture = Fixture.Build();
        using var rig = new Rig(2560);
        var canvas = rig.Page.GetComponentInParent<Canvas>();
        var raycaster = canvas.gameObject.AddComponent<GraphicRaycaster>();
        var eventSystem = new GameObject("Parity event system", typeof(EventSystem)).GetComponent<EventSystem>();
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
        var settings = AssetDatabase.LoadAssetAtPath<GameSettings>("Assets/Resources/Settings.asset");
        var dragParent = (RectTransform) new GameObject("Drag parent", typeof(RectTransform)) { layer = rig.Page.gameObject.layer }.transform;
        dragParent.SetParent(rig.Page, false);

        InventoryPanel MakePanel(float x)
        {
            var go = (GameObject) PrefabUtility.InstantiatePrefab(prefab, rig.Page);
            // Edit mode refuses to reparent a prefab instance's child, which the drag ghost does.
            PrefabUtility.UnpackPrefabInstance(go, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
            var panel = go.GetComponent<InventoryPanel>() ?? go.GetComponentInChildren<InventoryPanel>(true);
            panel.GameManager = fixture.Manager;
            if (!panel.Settings) panel.Settings = settings;
            panel.DragParent = dragParent;
            panel.NodePrototype.gameObject.SetActive(false);
            var rect = (RectTransform) panel.transform;
            rect.anchorMin = rect.anchorMax = new Vector2(.5f, .5f);
            rect.pivot = new Vector2(.5f, .5f);
            rect.anchoredPosition = new Vector2(x, 0);
            rect.sizeDelta = new Vector2(800, 900);
            dragParent.SetAsLastSibling();
            return panel;
        }

        PointerEventData Pointer(GameObject target, Vector2 position, Vector2? press = null)
        {
            var hit = new RaycastResult { gameObject = target, module = raycaster };
            return new PointerEventData(eventSystem)
            {
                position = position, pressPosition = press ?? position, button = PointerEventData.InputButton.Left,
                pointerCurrentRaycast = hit, pointerPressRaycast = hit, pointerEnter = target, pointerPress = target, pointerDrag = target
            };
        }
        Vector2 ScreenOf(InventoryGrid grid, Vector2 gridLocal) => RectTransformUtility.WorldToScreenPoint(rig.Camera, grid.rectTransform.TransformPoint(gridLocal));
        Vector2 Centre(InventoryGrid grid, int2 v) => ScreenOf(grid, grid.CellRect(v).center);
        void Layout(InventoryPanel panel)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform) panel.Grid.transform.parent);
            Canvas.ForceUpdateCanvases();
        }
        Color32[] RenderAll() => rig.Render();

        try
        {
            var ship = fixture.Ship;
            var hull = fixture.Hull;
            var equipment = MakePanel(-400);
            var cargoPanel = MakePanel(500);
            equipment.Display(ship);
            Layout(equipment);
            var grid = equipment.Grid;
            // The smallest equipped item whose cells are all on the screen with a margin (the hull is taller than the page).
            bool OnScreen(int2 v)
            {
                var r = grid.CellRect(v);
                var a = ScreenOf(grid, r.min);
                var b = ScreenOf(grid, r.max);
                return Mathf.Min(a.x, b.x) > 40 && Mathf.Max(a.x, b.x) < rig.Width - 40 && Mathf.Min(a.y, b.y) > 40 && Mathf.Max(a.y, b.y) < rig.Height - 40;
            }
            var equipped = ship.Equipment.Where(e => e.EquippableItem != null)
                .Where(e => hull.Shape.Inset(e.Data.Shape, e.Position, e.EquippableItem.Rotation).Coordinates.All(OnScreen))
                .OrderBy(e => e.Data.Shape.Coordinates.Length).First();
            var item = equipped.EquippableItem;
            var occupancy = hull.Shape.Inset(equipped.Data.Shape, equipped.Position, item.Rotation);
            var itemCells = occupancy.Coordinates.ToArray();
            var other = hull.Shape.AllCoordinates.First(c => hull.Shape[c] && !itemCells.Any(i => i.Equals(c)));
            Check(grid.GetComponent<ObservablePointerClickTrigger>() && grid.GetComponent<ObservableBeginDragTrigger>(), "an interactive panel's grid carries the triggers its subscriptions added");

            // Clicks: (v, 1), then (v, 2); a press on one cell released on another gives none.
            var clicks = new List<(int2 cell, int count)>();
            using (equipment.OnClickAsObservable().Subscribe(e => clicks.Add((e.data.Position, e.clickCount))))
            {
                var a = itemCells[0];
                ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, a)), ExecuteEvents.pointerClickHandler);
                Check(clicks.Count == 1 && clicks[0].cell.Equals(a) && clicks[0].count == 1, $"a click on cell {a.x},{a.y} gives ({a.x},{a.y}), 1");
                ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, a)), ExecuteEvents.pointerClickHandler);
                Check(clicks.Count == 2 && clicks[1].cell.Equals(a) && clicks[1].count == 2, "a second click on it gives its count 2");
                ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, other), Centre(grid, a)), ExecuteEvents.pointerClickHandler);
                Check(clicks.Count == 2, "a press on one cell released on another gives no click");
            }

            // The selection highlight: every item cell draws GetColor(v, true), and the next refresh clears it.
            equipment.SetHighlight(item, true);
            var highlighted = itemCells.All(v => Pack(grid.RecordAt(v).Icon) == Pack(equipment.GetColor(v, true)));
            var distinct = itemCells.All(v => Pack(equipment.GetColor(v, true)) != Pack(equipment.GetColor(v)));
            Check(highlighted && distinct, "SetHighlight(item, true) draws GetColor(v, true) on each of the item's cells, which differs from GetColor(v)");
            equipment.RefreshCells();
            Check(itemCells.All(v => Pack(grid.RecordAt(v).Icon) == Pack(equipment.GetColor(v))), "the next RefreshCells clears the highlight");

            // The panel whose item is dragged over the other panel: a begin drag on an item cell shows the ghost; the pointer moving over a
            // fitting cell of the cargo panel sets its FakeOccupancy, and leaving clears it.
            var bay = ship.CargoBays.First();
            foreach (var stored in bay.Occupancy.Cast<ItemInstance>().Where(i => i != null).Distinct().ToArray()) bay.Remove(stored);
            cargoPanel.Display(bay);
            Layout(cargoPanel);
            var cargoGrid = cargoPanel.Grid;
            var offset = equipped.Position - itemCells[0];
            var target = bay.Data.InteriorShape.AllCoordinates.FirstOrDefault(h => bay.Data.InteriorShape[h] && bay.ItemFits(item, h + offset));
            var fits = bay.Data.InteriorShape[target] && bay.ItemFits(item, target + offset);
            Check(fits, $"an equipped item fits the emptied bay (item {equipped.Data.Name}, shape {equipped.Data.Shape.Width}x{equipped.Data.Shape.Height}, bay {bay.Data.InteriorShape.Width}x{bay.Data.InteriorShape.Height})");

            if (_mutant == "ghost-full-alpha") equipment.DragGhost.color = Color.white;
            var press = Centre(grid, itemCells[0]);
            ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, press), ExecuteEvents.beginDragHandler);
            var ghost = equipment.DragGhost;
            Check(ghost.gameObject.activeSelf && ghost.transform.parent == dragParent, $"a begin drag on an item cell activates DragGhost under DragParent (active {ghost.gameObject.activeSelf}, parent {ghost.transform.parent?.name}, DragParent {dragParent.name})");
            var min = new int2(itemCells.Min(c => c.x), itemCells.Min(c => c.y));
            var present = Enumerable.Range(0, ghost.Height).SelectMany(y => Enumerable.Range(0, ghost.Width).Select(x => new int2(x, y))).Count(c => ghost.RecordAt(c).Present);
            Check(itemCells.All(v => ghost.RecordAt(v - min).Present) && present == itemCells.Length, $"the ghost holds the item's {itemCells.Length} cells and no other");
            Check(itemCells.All(v => equipment.IgnoreOccupancy?[v] ?? false), "the dragged item's cells are ignored (IgnoreOccupancy)");
            Check(fixture.Manager.DragObject is EquippedItemDragObject, "the drag protocol began with the item");

            // Its rect is the union of the item cells' rects.
            var union = itemCells.Select(v => PageRect(rig, grid.rectTransform.TransformPoint(grid.CellRect(v).min), grid.rectTransform.TransformPoint(grid.CellRect(v).max))).ToArray();
            var want = new[] { union.Min(r => r[0]), union.Min(r => r[1]), 0f, 0f };
            want[2] = union.Max(r => r[0] + r[2]) - want[0];
            want[3] = union.Max(r => r[1] + r[3]) - want[1];
            var rectGap = Worst(PageRect(rig, ghost.rectTransform), want);
            Check(rectGap <= RectBound, $"the ghost's rect is the union of the item's cell rects (worst {rectGap:F5}, bound {RectBound}; ghost {string.Join(",", PageRect(rig, ghost.rectTransform))}, union {string.Join(",", want)})");

            // Its pixels against the sprite cells of the same records at half alpha.
            Canvas.ForceUpdateCanvases();
            var withGhost = RenderAll();
            ghost.gameObject.SetActive(false);
            var excluded = new List<Rect>();
            var oracle = new List<GameObject>();
            foreach (var v in itemCells)
            {
                var record = ghost.RecordAt(v - min);
                var cell = equipment.NodePrototype.Instantiate<InventoryCell>();
                cell.transform.SetParent(rig.Page, false);
                var rect = (RectTransform) cell.transform;
                var at = ghost.CellRect(v - min);
                rect.anchorMin = rect.anchorMax = Vector2.zero;
                rect.pivot = Vector2.zero;
                rect.sizeDelta = at.size;
                rect.position = ghost.rectTransform.TransformPoint(at.min);
                cell.Background.sprite = equipment.NodeBackgroundTextures[record.Mask];
                cell.Icon.sprite = equipment.NodeTextures[record.Mask + (record.Item ? 256 : 0)];
                Color Half(Color32 c) => new Color(c.r / 255f, c.g / 255f, c.b / 255f, c.a / 255f * .5f);
                cell.Background.color = Half(record.Background);
                cell.Icon.color = Half(record.Icon);
                oracle.Add(cell.gameObject);
                var iconMask = record.Mask + (record.Item ? 256 : 0);
                if (record.Mask == 33 || iconMask == 33 || iconMask == 289 || record.Mask == 136 || iconMask == 392) excluded.Add(ScreenRect(rig.Camera, rect));
            }
            var withOracle = RenderAll();
            foreach (var cell in oracle) UnityEngine.Object.DestroyImmediate(cell);
            var ghostPixels = ScreenRect(rig.Camera, ghost.rectTransform);
            var worstGhost = 0;
            var litGhost = 0;
            for (var y = Mathf.Max(0, Mathf.FloorToInt(ghostPixels.yMin) - 2); y < Mathf.Min(rig.Height, Mathf.CeilToInt(ghostPixels.yMax) + 2); y++)
            for (var x = Mathf.Max(0, Mathf.FloorToInt(ghostPixels.xMin) - 2); x < Mathf.Min(rig.Width, Mathf.CeilToInt(ghostPixels.xMax) + 2); x++)
            {
                if (excluded.Any(r => x + .5f > r.xMin - 2 && x + .5f < r.xMax + 2 && y + .5f > r.yMin - 2 && y + .5f < r.yMax + 2)) continue;
                worstGhost = Mathf.Max(worstGhost, MaxDifference(withGhost[y * rig.Width + x], withOracle[y * rig.Width + x]));
                if (withOracle[y * rig.Width + x].r > 20) litGhost++;
            }
            Check(worstGhost <= AtlasBound && litGhost > 100, $"the ghost's pixels equal the oracle cells at half alpha (max channel diff {worstGhost}, bound {AtlasBound}, {litGhost} lit pixels judged, {excluded.Count} slip cells not judged, ghost px {ghostPixels})");
            if (_pngOut != null)
                SaveSideBySide("interact-ghost.png", rig, withOracle, withGhost, new RectInt(Mathf.Max(0, (int) ghostPixels.xMin - 16), Mathf.Max(0, (int) ghostPixels.yMin - 16), (int) ghostPixels.width + 32, (int) ghostPixels.height + 32));
            ghost.gameObject.SetActive(true);

            // A drag moves the ghost by the pointer's delta.
            var before = ghost.rectTransform.position;
            ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, press + new Vector2(40, -25), press), ExecuteEvents.dragHandler);
            var moved = ghost.rectTransform.position - before;
            Check(Vector2.Distance(moved, new Vector2(40, -25)) < .01f && Mathf.Abs(moved.z) < 1e-4f, $"a drag moves the ghost by the pointer's delta (moved {moved})");

            // Over a fitting cell of the other panel: FakeOccupancy; leaving it clears.
            if (fits)
            {
                ExecuteEvents.Execute(cargoGrid.gameObject, Pointer(cargoGrid.gameObject, Centre(cargoGrid, target)), ExecuteEvents.pointerMoveHandler);
                Check(cargoPanel.FakeItem == item && cargoPanel.FakeOccupancy != null && cargoPanel.FakeOccupancy.Coordinates.Any(), "the pointer moving onto a fitting cell of the other panel sets its FakeOccupancy");
                ExecuteEvents.Execute(cargoGrid.gameObject, Pointer(cargoGrid.gameObject, Centre(cargoGrid, target)), ExecuteEvents.pointerExitHandler);
                Check(cargoPanel.FakeItem == null && cargoPanel.FakeOccupancy == null, "the pointer leaving it clears the FakeOccupancy");
            }
            ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, press + new Vector2(40, -25), press), ExecuteEvents.endDragHandler);
            Check(!ghost.gameObject.activeSelf && equipment.IgnoreOccupancy == null && fixture.Manager.DragObject == null, "an end drag deactivates the ghost and ends the drag");

            // The thermal view: a click in the left toggle region of a cell toggles the left conductivity.
            equipment.Display(ship, false, true);
            Layout(equipment);
            var thermal = hull.Shape.AllCoordinates.First(c => hull.Shape[c] && hull.Shape[new int2(c.x - 1, c.y)]);
            var left = new int2(thermal.x - 1, thermal.y);
            var wasOn = ship.HullConductivity[left.x, left.y].x;
            var cell01 = grid.CellRect(thermal);
            var inRegion = ScreenOf(grid, cell01.min + new Vector2(cell01.width * equipment.ThermalToggleRegionSize * .25f, cell01.height * .5f));
            ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, inRegion), ExecuteEvents.pointerClickHandler);
            var toggled = ship.HullConductivity[left.x, left.y].x != wasOn;
            var drawn = ((grid.RecordAt(thermal).Conductivity & 8) != 0) == ship.HullConductivity[left.x, left.y].x;
            Check(toggled && drawn, $"a thermal click at the left of cell {thermal.x},{thermal.y} toggles the left conductivity and draws it");
            ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, inRegion), ExecuteEvents.pointerClickHandler);
            Check(ship.HullConductivity[left.x, left.y].x == wasOn, "a second thermal click restores it");

            // A HUD panel is not interactive: its grid gets no trigger component.
            var hud = SceneClone("Canvas/Gameplay/Hud Schematic/Inventory", rig.Page).GetComponent<InventoryPanel>();
            hud.GameManager = fixture.Manager;
            if (!hud.Settings) hud.Settings = settings;
            hud.Display(ship, true);
            Check(!hud.Interactive && hud.Grid.GetComponents<ObservableTriggerBase>().Length == 0, "a HUD panel (Interactive false) adds no trigger component to its grid");

            // ---- the handler paths the first checks do not reach: click state, hover subscriptions, thermal edges, the equip flow ----
            {
                // click on a different cell after a double click starts again at 1
                var clicks2 = new List<(int2 cell, int count)>();
                equipment.Display(ship);
                Layout(equipment);
                using (equipment.OnClickAsObservable().Subscribe(e => clicks2.Add((e.data.Position, e.clickCount))))
                {
                    var a2 = itemCells[0];
                    ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, a2)), ExecuteEvents.pointerClickHandler);
                    ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, a2)), ExecuteEvents.pointerClickHandler);
                    ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, other)), ExecuteEvents.pointerClickHandler);
                    Check(clicks2.Count == 3 && clicks2[1].count == clicks2[0].count + 1 && clicks2[2].cell.Equals(other) && clicks2[2].count == 1, $"a click on another cell after a double click counts 1 (got {string.Join(";", clicks2.Select(c => c.cell.x + "," + c.cell.y + "x" + c.count))})");
                }
                // subscriptions do not accumulate over Display
                int Handlers(InventoryGrid g) => ((Delegate) typeof(InventoryGrid).GetField("HoveredCellChanged", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(g))?.GetInvocationList().Length ?? 0;
                equipment.Display(ship); equipment.Display(ship); equipment.Display(ship, false, true); equipment.Display(ship);
                cargoPanel.Display(bay); cargoPanel.Display(bay); cargoPanel.Display(bay);
                Check(Handlers(grid) == 1 && Handlers(cargoGrid) == 1, $"one hover handler per grid after repeated Display (equipment {Handlers(grid)}, cargo {Handlers(cargoGrid)})");
                // thermal: right, up and down regions toggle their neighbours
                equipment.Display(ship, false, true);
                Layout(equipment);
                var t = hull.Shape.AllCoordinates.First(c => hull.Shape[c] && hull.Shape[new int2(c.x + 1, c.y)] && hull.Shape[new int2(c.x, c.y + 1)] && hull.Shape[new int2(c.x, c.y - 1)]);
                var cr = grid.CellRect(t);
                Vector2 At(float fx, float fy) => ScreenOf(grid, cr.min + new Vector2(cr.width * fx, cr.height * fy));
                var rightWas = ship.HullConductivity[t.x, t.y].x; var upWas = ship.HullConductivity[t.x, t.y].y; var downWas = ship.HullConductivity[t.x, t.y - 1].y;
                ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, At(.9f, .5f)), ExecuteEvents.pointerClickHandler);
                Check(ship.HullConductivity[t.x, t.y].x != rightWas, "a thermal click at the right of a cell toggles the right conductivity");
                ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, At(.5f, .9f)), ExecuteEvents.pointerClickHandler);
                Check(ship.HullConductivity[t.x, t.y].y != upWas, "a thermal click at the top of a cell toggles the upward conductivity");
                ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, At(.5f, .1f)), ExecuteEvents.pointerClickHandler);
                Check(ship.HullConductivity[t.x, t.y - 1].y != downWas, "a thermal click at the bottom of a cell toggles the downward conductivity");
                equipment.Display(ship);
                Layout(equipment);
                // the equip flow: an item dragged from the bay onto the equipment panel
                var gone = ship.TryUnequip(equipped);
                Check(gone != null, "the equipped item unequips");
                if (gone != null)
                {
                    bay.TryStore(gone);
                    cargoPanel.Display(bay); equipment.Display(ship);
                    Layout(cargoPanel); Layout(equipment);
                    var pos = bay.Cargo[gone];
                    var gdata = fixture.Manager.ItemManager.GetData(gone);
                    var grab = bay.Data.InteriorShape.Inset(gdata.Shape, pos, gone.Rotation).Coordinates[0];
                    var off = pos - grab;
                    var landing = equipped.Position - off;
                    var press2 = Centre(cargoGrid, grab);
                    ExecuteEvents.Execute(cargoGrid.gameObject, Pointer(cargoGrid.gameObject, press2), ExecuteEvents.beginDragHandler);
                    Check(fixture.Manager.DragObject is ItemInstanceDragObject && (cargoPanel.IgnoreOccupancy?[grab] ?? false), "a begin drag on the bay's item starts an item-instance drag and ignores its cells");
                    ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, landing)), ExecuteEvents.pointerMoveHandler);
                    Check(equipment.FakeItem == gone && equipment.FakeOccupancy != null && equipment.FakeOccupancy.Coordinates.Any(), $"the pointer over a fitting hull cell sets the equipment panel's FakeOccupancy (landing {landing.x},{landing.y})");
                    ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, landing)), ExecuteEvents.pointerExitHandler);
                    Check(equipment.FakeItem == null && equipment.FakeOccupancy == null, "leaving the hull clears the equipment panel's FakeOccupancy");
                    ExecuteEvents.Execute(grid.gameObject, Pointer(grid.gameObject, Centre(grid, landing)), ExecuteEvents.pointerMoveHandler);
                    ExecuteEvents.Execute(cargoGrid.gameObject, Pointer(cargoGrid.gameObject, Centre(grid, landing), press2), ExecuteEvents.endDragHandler);
                    Check(cargoPanel.IgnoreOccupancy == null && fixture.Manager.DragObject == null, "an end drag in the bay clears its IgnoreOccupancy and the drag");
                    Check(ship.Equipment.Any(e => e.EquippableItem == gone) && !bay.Occupancy.Cast<ItemInstance>().Any(i => i == gone), "the drop equipped the item and took it out of the bay");
                    var back = hull.Shape.Inset(gdata.Shape, ship.Equipment.First(e => e.EquippableItem == gone).Position, gone.Rotation).Coordinates;
                    Check(back.All(v => grid.RecordAt(v).Item), "the equipment panel draws the dropped item's cells");
                }
            }
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(eventSystem.gameObject);
            UnityEngine.Object.DestroyImmediate(raycaster);
        }
    }

    // ---- The live panel against the golden -----------------------------------------------------------------------------

    // The bound on a cell rect or the temperature display's rect against the golden, in page canvas units. The shipped worst reading is
    // 2.4e-4 (cell rects 1.2e-4: float spacing near 1000 is 6e-5; the HUD's temperature rect at 2560 wide); mutant temperature-anchor-0 moves
    // the display one cell, 8.0 units at the HUD's smallest cell (32 at the menu's). lodur:ruling:deterministic-bound-margin: sqrt(2.4e-4 x
    // 8.0) = 0.044, a separation of 183 on each side.
    private const float RectBound = .044f;

    [Serializable] private sealed class GoldenCell
    {
        public int x, y, mask, conductivity;
        public bool present, item;
        public uint icon, background;
        public float[] rect;
    }

    [Serializable] private sealed class GoldenState
    {
        public string name;
        public GoldenCell[] cells;
        public float[] temperature;
    }

    [Serializable] private sealed class Golden { public GoldenState[] states; }

    private static Golden _golden;

    private static Dictionary<int2, CellRecord> LiveRecords(InventoryGrid grid)
    {
        var records = new Dictionary<int2, CellRecord>();
        for (var y = 0; y < grid.Height; y++)
        for (var x = 0; x < grid.Width; x++)
            if (grid.RecordAt(new int2(x, y)) is { Present: true } record) records[new int2(x, y)] = record;
        return records;
    }

    private static float[] PageRect(Rig rig, Vector3 a, Vector3 b)
    {
        var low = rig.Page.InverseTransformPoint(a);
        var high = rig.Page.InverseTransformPoint(b);
        return new[] { low.x, low.y, high.x - low.x, high.y - low.y };
    }

    private static float[] PageRect(Rig rig, RectTransform rect)
    {
        var corners = new Vector3[4];
        rect.GetWorldCorners(corners);
        return PageRect(rig, corners[0], corners[2]);
    }

    private static uint Pack(Color32 c) => (uint) c.r << 24 | (uint) c.g << 16 | (uint) c.b << 8 | c.a;

    private static float Worst(float[] a, float[] b) => a.Zip(b, (p, q) => Mathf.Abs(p - q)).Max();

    // Every live record equals the golden's exactly (mask, present, item, conductivity, icon and background bytes), no other cell is
    // present, and each cell rect and the temperature display's rect sit within RectBound.
    private static void CompareGolden(Rig rig, HullState state, InventoryPanel panel, Dictionary<int2, CellRecord> records, int width)
    {
        if (_recordsIn == null) return;
        _golden ??= JsonUtility.FromJson<Golden>(File.ReadAllText(_recordsIn));
        var golden = _golden.states.FirstOrDefault(s => s.name == state.Name) ?? throw new InvalidOperationException("No golden state " + state.Name);
        var grid = panel.Grid;
        var expected = golden.cells.ToDictionary(c => new int2(c.x, c.y));
        var wrong = 0;
        var worstRect = 0f;
        foreach (var (v, cell) in expected)
        {
            var live = records.TryGetValue(v, out var found) ? found : default;
            var same = records.ContainsKey(v) && live.Mask == cell.mask && live.Present == cell.present && live.Item == cell.item &&
                       live.Conductivity == cell.conductivity && Pack(live.Icon) == cell.icon && Pack(live.Background) == cell.background;
            if (!same && wrong++ < 6) Log($"  golden {state.Name} cell {v.x},{v.y}: live mask {live.Mask} item {live.Item} cond {live.Conductivity} icon {Pack(live.Icon):x8} bg {Pack(live.Background):x8}, golden mask {cell.mask} item {cell.item} cond {cell.conductivity} icon {cell.icon:x8} bg {cell.background:x8}");
            var rect = grid.CellRect(v);
            worstRect = Mathf.Max(worstRect, Worst(PageRect(rig, grid.rectTransform.TransformPoint(rect.min), grid.rectTransform.TransformPoint(rect.max)), cell.rect));
        }
        var extra = records.Keys.Count(v => !expected.ContainsKey(v));
        var worstTemperature = 0f;
        var temperature = "none";
        if (golden.temperature != null && golden.temperature.Length > 0)
        {
            if (!panel.TemperatureDisplay) { worstTemperature = float.PositiveInfinity; temperature = "missing"; }
            else
            {
                worstTemperature = Worst(PageRect(rig, panel.TemperatureDisplay.rectTransform), golden.temperature);
                temperature = worstTemperature.ToString("F5");
            }
        }
        Log($"golden {state.Name} w={width} cells={records.Count}/{expected.Count} wrongRecords={wrong} extraCells={extra} worstRect={worstRect:F5} temperatureRect={temperature} (bound {RectBound})");
        if (wrong > 0 || extra > 0) Breaches.Add($"golden {state.Name} w={width}: {wrong} records differ, {extra} extra cells");
        if (worstRect > RectBound) Breaches.Add($"golden {state.Name} w={width}: cell rect {worstRect:F5} > {RectBound}");
        if (worstTemperature > RectBound) Breaches.Add($"golden {state.Name} w={width}: temperature rect {temperature} > {RectBound}");
    }

    // The look mutants of the new path, applied to the live panel's grid; flip-ignored lays the enemy grid out unflipped.
    private static void MutateLook(InventoryPanel panel, HullState state)
    {
        var grid = panel.Grid;
        switch (_mutant)
        {
            case "rule-inset-2": grid.RuleInset = 2f; break;
            case "softness-1.25": grid.Softness = 1.25f; break;
            case "fill-inset-2.5": grid.FillInset = 2.5f; break;
            case "arms-0": grid.ArmTexels = 0f; break;
            case "pipe-width-minus": grid.PipeHalfWidth -= .5f / 32f; break;
            case "icon-multiplier-1": grid.IconTexel = InventoryGrid.TexelOf(66f, 1f); break;
            case "flip-ignored" when state.Enemy:
                grid.Resize(grid.Width, grid.Height, grid.CellSize, grid.Padding, GridOrientation.LowerLeft);
                panel.RefreshCells();
                break;
        }
    }

    // The branches of RefreshCells the states reach: a hardpoint cell, an interior cell with an item, an empty interior cell, an exterior
    // cell, a cell shown as the fake occupancy, a cell ignored as the drag's source. Each must be reached by some state.
    private static readonly Dictionary<string, int> Branches = new[] { "hardpoint", "interior with item", "interior empty", "exterior", "fake", "ignored" }.ToDictionary(n => n, _ => 0);

    private static void CountBranches(Fixture fixture, InventoryPanel panel, HullState state, Dictionary<int2, CellRecord> records)
    {
        var counts = Branches.Keys.ToDictionary(n => n, _ => 0);
        void Count(string branch) { counts[branch]++; Branches[branch]++; }
        foreach (var (v, record) in records)
        {
            if (state.Cargo)
            {
                Count(record.Item ? "interior with item" : "interior empty");
            }
            else if (fixture.Ship.Hardpoints[v.x, v.y] != null) Count("hardpoint");
            else if (fixture.Hull.InteriorCells[v]) Count(record.Item ? "interior with item" : "interior empty");
            else Count("exterior");
            if (panel.FakeOccupancy?[v] ?? false) Count("fake");
            if (panel.IgnoreOccupancy?[v] ?? false) Count("ignored");
        }
        Log($"branches {state.Name}: " + string.Join(", ", counts.Select(c => $"{c.Key} {c.Value}")));
    }

    private static void CheckBranchCounts()
    {
        foreach (var (branch, count) in Branches)
            if (count == 0) Breaches.Add($"no state reached the {branch} branch of RefreshCells");
    }

    // old | new | abs difference x 8, cropped to the region.
    private static void SaveSideBySide(string name, Rig rig, Color32[] old, Color32[] fresh, RectInt region)
    {
        if (_pngOut == null) return;
        var x1 = Mathf.Min(rig.Width, region.x + region.width);
        var y1 = Mathf.Min(rig.Height, region.y + region.height);
        region = new RectInt(Mathf.Max(0, region.x), Mathf.Max(0, region.y), x1 - Mathf.Max(0, region.x), y1 - Mathf.Max(0, region.y));
        if (region.width <= 0 || region.height <= 0) throw new InvalidOperationException($"{name}: the region {region} lies outside the {rig.Width}x{rig.Height} frame.");
        var output = new Texture2D(region.width * 3, region.height, TextureFormat.RGBA32, false);
        var pixels = new Color32[region.width * 3 * region.height];
        for (var y = 0; y < region.height; y++)
        for (var x = 0; x < region.width; x++)
        {
            var i = (region.y + y) * rig.Width + region.x + x;
            Color32 Over(Color32 c) => new Color32(c.r, c.g, c.b, 255);
            pixels[y * region.width * 3 + x] = Over(old[i]);
            pixels[y * region.width * 3 + region.width + x] = Over(fresh[i]);
            pixels[y * region.width * 3 + 2 * region.width + x] = new Color32(
                (byte) Mathf.Min(255, 8 * Mathf.Abs(old[i].r - fresh[i].r)), (byte) Mathf.Min(255, 8 * Mathf.Abs(old[i].g - fresh[i].g)),
                (byte) Mathf.Min(255, 8 * Mathf.Abs(old[i].b - fresh[i].b)), 255);
        }
        output.SetPixels32(pixels);
        File.WriteAllBytes(Path.Combine(_pngOut, name), output.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(output);
    }
}
