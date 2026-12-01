using System;
using System.Collections;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using int2 = CultMath.int2;

// Parity of the inventory grid on a ScreenSpaceOverlay canvas, the kind the game's canvases are, which the camera rig of
// InventoryGridParityCapture cannot draw. An overlay canvas draws to the Game view's back buffer, so this enters play mode and
// reads the screen at the end of a frame: once with the sprite cells, once with the grid over the same canvas rects.
//
//   Unity -batchmode -projectPath <project> -executeMethod InventoryGridOverlayCapture.Run [-pngOut <dir>] [-goldenOut [<dir>]] -logFile <log>
//
// -goldenOut also writes the grid's crop of each capture as overlay-<name>.png into <dir> (default tests/fixtures/inventory-grid/).
//
// Needs a GPU device; do not pass -nographics or -quit. Logs "[InventoryGridOverlay]" lines and exits 0 or 1.
public static class InventoryGridOverlayCapture
{
    private const string Pending = "InventoryGridOverlayCapture.pending";
    private const string PngKey = "InventoryGridOverlayCapture.png";
    private const string GoldenKey = "InventoryGridOverlayCapture.golden";
    // The parity harness's atlas bound (InventoryGridParityCapture.AtlasBound): sqrt(4 x 66).
    private const int Bound = 16;

    public static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        var i = Array.IndexOf(args, "-pngOut");
        SessionState.SetString(PngKey, i >= 0 && i + 1 < args.Length ? args[i + 1] : "");
        var golden = Array.IndexOf(args, "-goldenOut");
        SessionState.SetString(GoldenKey, golden < 0 ? "" : golden + 1 < args.Length && !args[golden + 1].StartsWith("-") ? args[golden + 1]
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
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/UI/Inventory.prefab");
            var panel = prefab.GetComponentInChildren<InventoryPanel>(true);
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
                    var cell = Instantiate(panel.NodePrototype.gameObject, canvasObject.transform, false);
                    // The prototype deactivates itself in Start unless it is an instance it handed out; a plain clone is not one.
                    Destroy(cell.GetComponent<Prototype>());
                    cell.SetActive(true);
                    var rect = (RectTransform) cell.transform;
                    rect.anchorMin = rect.anchorMax = Vector2.zero;
                    rect.pivot = Vector2.zero;
                    rect.anchoredPosition = At(k);
                    rect.sizeDelta = new Vector2(size, size);
                    var node = cell.GetComponent<InventoryCell>();
                    node.Background.sprite = panel.NodeBackgroundTextures[masks[k] & 255];
                    node.Background.color = new Color(bgColor.r, bgColor.g, bgColor.b, bgColor.a * alpha);
                    node.Icon.sprite = panel.NodeTextures[masks[k]];
                    node.Icon.pixelsPerUnitMultiplier = multiplier;
                    node.Icon.color = new Color(iconColor.r, iconColor.g, iconColor.b, iconColor.a * alpha);
                }
                yield return null;
                watchdog.Arm("end of frame, sprite cells");
                yield return new WaitForEndOfFrame();
                watchdog.Disarm();
                var old = ScreenCapture.CaptureScreenshotAsTexture();
                for (var c = canvasObject.transform.childCount - 1; c >= 1; c--) Destroy(canvasObject.transform.GetChild(c).gameObject);
                yield return null;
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

                var scale = 1f;
                var worst = 0;
                var lit = 0;
                var a = old.GetPixels32();
                var b = fresh.GetPixels32();
                for (var k = 0; k < masks.Count; k++)
                {
                    var origin = At(k) * scale;
                    for (var y = Mathf.Max(0, Mathf.FloorToInt(origin.y) - 1); y < Mathf.Min(old.height, Mathf.CeilToInt(origin.y + size * scale) + 1); y++)
                    for (var x = Mathf.Max(0, Mathf.FloorToInt(origin.x) - 1); x < Mathf.Min(old.width, Mathf.CeilToInt(origin.x + size * scale) + 1); x++)
                    {
                        var i = y * old.width + x;
                        worst = Mathf.Max(worst, Mathf.Abs(a[i].r - b[i].r), Mathf.Abs(a[i].g - b[i].g), Mathf.Abs(a[i].b - b[i].b));
                        if (a[i].r + a[i].g + a[i].b > 30) lit++;
                    }
                }
                overallWorst = Mathf.Max(overallWorst, worst);
                Log($"overlay {name}: {masks.Count} masks, scale {scale:F3}, max8bitDiff={worst}, {lit} lit pixels in the sprite render");
                if (lit == 0 || worst > Bound)
                {
                    failed = true;
                    Log($"BOUND BREACHED overlay {name}: worst {worst} (bound {Bound}), lit {lit}");
                }
                var cropW = Mathf.Min(old.width, Mathf.CeilToInt((8 + 8 * stride) * scale));
                var cropH = Mathf.Min(old.height, Mathf.CeilToInt((8 + 12 * stride) * scale));
                if (goldenOut != "")
                {
                    Directory.CreateDirectory(goldenOut);
                    var crop = new Texture2D(cropW, cropH, TextureFormat.RGBA32, false, true);
                    var cropPixels = new Color32[cropW * cropH];
                    for (var y = 0; y < cropH; y++)
                    for (var x = 0; x < cropW; x++)
                        cropPixels[y * cropW + x] = b[y * old.width + x];
                    crop.SetPixels32(cropPixels);
                    File.WriteAllBytes(Path.Combine(goldenOut, $"overlay-{name}.png"), crop.EncodeToPNG());
                    Destroy(crop);
                    Log($"golden written: overlay-{name}.png {cropW}x{cropH}");
                }
                if (png != "")
                {
                    Directory.CreateDirectory(png);
                    var sheet = new Texture2D(cropW * 3, cropH, TextureFormat.RGBA32, false);
                    var pixels = new Color32[cropW * 3 * cropH];
                    for (var y = 0; y < cropH; y++)
                    for (var x = 0; x < cropW; x++)
                    {
                        var i = y * old.width + x;
                        pixels[y * cropW * 3 + x] = new Color32(a[i].r, a[i].g, a[i].b, 255);
                        pixels[y * cropW * 3 + cropW + x] = new Color32(b[i].r, b[i].g, b[i].b, 255);
                        pixels[y * cropW * 3 + 2 * cropW + x] = new Color32(
                            (byte) Mathf.Min(255, 8 * Mathf.Abs(a[i].r - b[i].r)), (byte) Mathf.Min(255, 8 * Mathf.Abs(a[i].g - b[i].g)),
                            (byte) Mathf.Min(255, 8 * Mathf.Abs(a[i].b - b[i].b)), 255);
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
