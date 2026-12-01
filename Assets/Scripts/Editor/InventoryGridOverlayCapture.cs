using System;
using System.Collections;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using int2 = CultMath.int2;

// The inventory grid on a ScreenSpaceOverlay canvas, the kind the game's canvases are, which the camera rig of
// InventoryGridParityCapture cannot draw. An overlay canvas draws to the Game view's back buffer, so this enters play mode and
// reads the screen at the end of a frame, and compares the grid's crop with its golden PNG (tests/fixtures/inventory-grid/overlay-*.png).
//
//   Unity -batchmode -projectPath <project> -executeMethod InventoryGridOverlayCapture.Run [-pngOut <dir>] [-goldenIn <dir>] [-goldenOut [<dir>]] -logFile <log>
//
// -goldenIn is where the goldens are read from and -goldenOut writes the grid's crop of each capture as overlay-<name>.png instead (both
// default to tests/fixtures/inventory-grid/); a run with -goldenOut compares nothing.
//
// Needs a GPU device; do not pass -nographics or -quit. Logs "[InventoryGridOverlay]" lines and exits 0 or 1.
public static class InventoryGridOverlayCapture
{
    private const string Pending = "InventoryGridOverlayCapture.pending";
    private const string PngKey = "InventoryGridOverlayCapture.png";
    private const string GoldenKey = "InventoryGridOverlayCapture.golden";
    private const string GoldenInKey = "InventoryGridOverlayCapture.goldenIn";
    // The bound on the largest 8-bit channel difference of the grid's crop against its golden. lodur:ruling:deterministic-bound-margin: the
    // shipped reading is 0 in both of two fresh runs, taken as 1 (the 8-bit quantum); the least claimed mutant is alpha-multiply-dropped at 43
    // (concave-bracket-dropped reads 138); sqrt(1 x 43) = 6.6, bound 7, a separation of 7 below and 6.1 above.
    private const int Bound = 7;

    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        var i = Array.IndexOf(args, "-pngOut");
        SessionState.SetString(PngKey, i >= 0 && i + 1 < args.Length ? args[i + 1] : "");
        var golden = Array.IndexOf(args, "-goldenOut");
        SessionState.SetString(GoldenKey, golden < 0 ? "" : golden + 1 < args.Length && !args[golden + 1].StartsWith("-") ? args[golden + 1]
            : Path.Combine(Directory.GetParent(Application.dataPath)!.FullName, "tests", "fixtures", "inventory-grid"));
        var goldenIn = Array.IndexOf(args, "-goldenIn");
        SessionState.SetString(GoldenInKey, goldenIn >= 0 && goldenIn + 1 < args.Length ? args[goldenIn + 1]
            : Path.Combine(Directory.GetParent(Application.dataPath)!.FullName, "tests", "fixtures", "inventory-grid"));
        SessionState.SetBool(Pending, true);
        EditorApplication.EnterPlaymode();
    }

    [InitializeOnLoadMethod]
    private static void Hook()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(Pending, false)) return;
            SessionState.SetBool(Pending, false);
            new GameObject("Overlay parity").AddComponent<Runner>();
        };
    }

    private static void Log(string line) => Debug.Log("[InventoryGridOverlay] " + line);

    private sealed class Runner : MonoBehaviour
    {
        // An exception inside a coroutine would leave the session running, so any failure exits 1.
        private IEnumerator Start()
        {
            var inner = Capture();
            while (true)
            {
                try
                {
                    if (!inner.MoveNext()) yield break;
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                    EditorApplication.Exit(1);
                    yield break;
                }
                yield return inner.Current;
            }
        }

        private IEnumerator Capture()
        {
            var failed = false;
            var overallWorst = 0;
            var png = SessionState.GetString(PngKey, "");
            var goldenOut = SessionState.GetString(GoldenKey, "");
            var goldenIn = SessionState.GetString(GoldenInKey, "");
            var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/InventoryGrid.shader");
            // An overlay canvas draws to the Game view's back buffer, which batch mode does not create on its own.
            Log("Game view menu item: " + EditorApplication.ExecuteMenuItem("Window/General/Game"));
            yield return null;
            yield return null;
            Log($"screen {Screen.width}x{Screen.height}");
            var watchdog = gameObject.AddComponent<Watchdog>();
            // The first frames of a freshly opened Game view are not drawn yet (solid cyan).
            for (var warm = 0; warm < 5; warm++)
            {
                watchdog.Arm("warm-up end of frame");
                yield return new WaitForEndOfFrame();
                watchdog.Disarm();
            }
            foreach (var (name, size, multiplier, alpha) in new[] { ("S32m1", 32f, 1f, 1f), ("S16m1.5", 16f, 1.5f, 1f), ("S32m1-halfalpha", 32f, 1f, .5f) })
            {
                var canvasObject = new GameObject("Overlay canvas", typeof(RectTransform));
                canvasObject.layer = LayerMask.NameToLayer("UI");
                var canvas = canvasObject.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.vertexColorAlwaysGammaSpace = false;
                canvas.sortingOrder = 5000;
                // The Main Menu scene behind it moves, so the canvas lays an opaque black page under the cells.
                var page = new GameObject("Page", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image)) { layer = canvasObject.layer };
                var pageRect = (RectTransform) page.transform;
                pageRect.SetParent(canvasObject.transform, false);
                pageRect.anchorMin = Vector2.zero;
                pageRect.anchorMax = Vector2.one;
                pageRect.offsetMin = pageRect.offsetMax = Vector2.zero;
                page.GetComponent<Image>().color = Color.black;
                var scaler = canvasObject.AddComponent<CanvasScaler>();
                // The Game view of a batch session is small (321x531), so the canvas runs at the 1920 reference's own scale, one pixel
                // to a canvas unit, which is where the camera rig's 1920 captures sit.
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
                scaler.scaleFactor = 1;
                scaler.referencePixelsPerUnit = 100;
                var stride = size + 8;
                var masks = new System.Collections.Generic.List<int>();
                for (var m = 0; m < 512 && masks.Count < 96; m += 4)
                    if (m != 33 && m != 289 && m != 136 && m != 392) masks.Add(m);
                var iconColor = new Color(.9f, .45f, .15f) * .7071f;
                var bgColor = new Color(.6f, .2f, .1f, .8f);
                Vector2 At(int k) => new Vector2(8 + k % 8 * stride, 8 + k / 8 * stride);

                for (var k = 0; k < masks.Count; k++)
                {
                    var go = new GameObject("Grid", typeof(RectTransform), typeof(CanvasRenderer)) { layer = canvasObject.layer };
                    var rect = (RectTransform) go.transform;
                    rect.SetParent(canvasObject.transform, false);
                    rect.anchorMin = rect.anchorMax = Vector2.zero;
                    rect.pivot = Vector2.zero;
                    rect.anchoredPosition = At(k);
                    rect.sizeDelta = new Vector2(size, size);
                    var grid = go.AddComponent<InventoryGrid>();
                    grid.Shader = shader;
                    grid.color = new Color(1, 1, 1, alpha);
                    grid.IconTexel = InventoryGrid.TexelOf(66f, multiplier);
                    grid.BgTexel = InventoryGrid.TexelOf(100f, 1f);
                    grid.Resize(1, 1, size, new RectOffset(), GridOrientation.LowerLeft);
                    grid.SetCell(new int2(0, 0), new CellRecord
                    {
                        Mask = (byte) (masks[k] & 255), Present = true, Item = masks[k] >= 256, Icon = iconColor, Background = bgColor
                    });
                }
                watchdog.Arm("end of frame, grid");
                yield return new WaitForEndOfFrame();
                watchdog.Disarm();
                var fresh = ScreenCapture.CaptureScreenshotAsTexture();

                var cropW = Mathf.Min(fresh.width, Mathf.CeilToInt(8 + 8 * stride));
                var cropH = Mathf.Min(fresh.height, Mathf.CeilToInt(8 + 12 * stride));
                var b = fresh.GetPixels32();
                var crop = new Color32[cropW * cropH];
                var lit = 0;
                for (var y = 0; y < cropH; y++)
                for (var x = 0; x < cropW; x++)
                {
                    crop[y * cropW + x] = b[y * fresh.width + x];
                    if (crop[y * cropW + x].r + crop[y * cropW + x].g + crop[y * cropW + x].b > 30) lit++;
                }
                var worst = 0;
                Color32[] a = null;
                if (goldenOut != "")
                {
                    Directory.CreateDirectory(goldenOut);
                    var written = new Texture2D(cropW, cropH, TextureFormat.RGBA32, false, true);
                    written.SetPixels32(crop);
                    File.WriteAllBytes(Path.Combine(goldenOut, $"overlay-{name}.png"), written.EncodeToPNG());
                    Destroy(written);
                    Log($"golden written: overlay-{name}.png {cropW}x{cropH}");
                }
                else
                {
                    var path = Path.Combine(goldenIn, $"overlay-{name}.png");
                    var golden = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
                    if (!File.Exists(path) || !golden.LoadImage(File.ReadAllBytes(path)) || golden.width != cropW || golden.height != cropH)
                    {
                        failed = true;
                        Log($"BOUND BREACHED overlay {name}: no golden {path} of {cropW}x{cropH}");
                    }
                    else
                    {
                        a = golden.GetPixels32();
                        for (var i = 0; i < a.Length; i++)
                            worst = Mathf.Max(worst, Mathf.Abs(a[i].r - crop[i].r), Mathf.Abs(a[i].g - crop[i].g), Mathf.Abs(a[i].b - crop[i].b), Mathf.Abs(a[i].a - crop[i].a));
                    }
                    Destroy(golden);
                }
                overallWorst = Mathf.Max(overallWorst, worst);
                Log($"overlay {name}: {masks.Count} masks, max8bitDiff against the golden={worst}, {lit} lit pixels");
                if (lit == 0 || worst > Bound)
                {
                    failed = true;
                    Log($"BOUND BREACHED overlay {name}: worst {worst} (bound {Bound}), lit {lit}");
                }
                if (png != "" && a != null)
                {
                    Directory.CreateDirectory(png);
                    var sheet = new Texture2D(cropW * 3, cropH, TextureFormat.RGBA32, false);
                    var pixels = new Color32[cropW * 3 * cropH];
                    for (var y = 0; y < cropH; y++)
                    for (var x = 0; x < cropW; x++)
                    {
                        var i = y * cropW + x;
                        pixels[y * cropW * 3 + x] = new Color32(a[i].r, a[i].g, a[i].b, 255);
                        pixels[y * cropW * 3 + cropW + x] = new Color32(crop[i].r, crop[i].g, crop[i].b, 255);
                        pixels[y * cropW * 3 + 2 * cropW + x] = new Color32(
                            (byte) Mathf.Min(255, 8 * Mathf.Abs(a[i].r - crop[i].r)), (byte) Mathf.Min(255, 8 * Mathf.Abs(a[i].g - crop[i].g)),
                            (byte) Mathf.Min(255, 8 * Mathf.Abs(a[i].b - crop[i].b)), 255);
                    }
                    sheet.SetPixels32(pixels);
                    File.WriteAllBytes(Path.Combine(png, $"overlay-{name}.png"), sheet.EncodeToPNG());
                }
                Destroy(canvasObject);
                yield return null;
            }
            Log($"SUMMARY overlayWorst={overallWorst} bound={Bound}");
            Log(failed ? "FAIL" : "PASS");
            EditorApplication.Exit(failed ? 1 : 0);
        }
    }

    // Exits when an end of frame never comes: no Game view renders in this batch session, so an overlay canvas cannot be drawn.
    private sealed class Watchdog : MonoBehaviour
    {
        private string _waiting;
        private float _since;
        public void Arm(string what) { _waiting = what; _since = Time.realtimeSinceStartup; }
        public void Disarm() => _waiting = null;
        private void Update()
        {
            if (_waiting == null || Time.realtimeSinceStartup - _since < 20f) return;
            Log($"BLOCKED: no {_waiting} within 20 s; the Game view does not render in this session");
            EditorApplication.Exit(2);
        }
    }
}
