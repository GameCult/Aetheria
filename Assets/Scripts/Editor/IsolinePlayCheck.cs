using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Aetheria.EditorTools;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

// Batchmode play check for campaign aetheria-release, cut isoline-wiring (ported from the soul pass's IsolinePlayProbe): the only check that
// runs IsolineView.LateUpdate. It boots a Duel through MainMenu.Launch and asserts that both views draw (target, wiring, coverage), that
// the map screen releases on close and draws again on reopen, that a pan moves no contour on the live pose cameras (the bound of
// IsolineRenderSmoke's anchor check, many poses, the live terms), and that an overflow logs one warning per view.
//
// Needs a graphics device: run WITHOUT -nographics and without -quit; it exits the Editor itself, 0 on success.
//   Unity -batchmode -projectPath <repo> -executeMethod IsolinePlayCheck.Run -logFile <path>
[InitializeOnLoad]
public static class IsolinePlayCheck
{
    const string Tag = "[IsolinePlayCheck]";
    const string Flag = "IsolinePlayCheck.running";
    const double Budget = 540;
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly Stack<IEnumerator> Steps = new Stack<IEnumerator>();
    static readonly List<string> Fails = new List<string>();
    static readonly List<string> Warnings = new List<string>();
    static double _started;
    static int _errors;

    static IsolinePlayCheck()
    {
        if (SessionState.GetBool(Flag, false)) EditorApplication.playModeStateChanged += OnPlayMode;
    }

    static void Log(string line) => Debug.Log($"{Tag} {line}");

    public static void Run()
    {
        try
        {
            EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>("Assets/Scenes/Main Menu.unity")
                ?? throw new InvalidOperationException("No Main Menu scene.");
            SessionState.SetBool(Flag, true);
            EditorApplication.EnterPlaymode();
        }
        catch (Exception exception) { Debug.LogException(exception); EditorApplication.Exit(1); }
    }

    static void OnPlayMode(PlayModeStateChange change)
    {
        if (change != PlayModeStateChange.EnteredPlayMode) return;
        _started = Time.realtimeSinceStartupAsDouble;
        Application.logMessageReceived += OnLog;
        Steps.Push(Play());
        EditorApplication.update += Step;
    }

    static void OnLog(string condition, string stack, LogType type)
    {
        // Other systems' errors (the console view, the editor's indexer) are counted, not failed: only an isoline error fails the check.
        if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
        {
            _errors++;
            if (stack.Contains("Isoline") || condition.Contains("Isoline")) Fails.Add($"logged {type}: {condition}");
        }
        else if (type == LogType.Warning) Warnings.Add(condition);
    }

    static void Step()
    {
        try
        {
            if (Time.realtimeSinceStartupAsDouble - _started > Budget) throw new InvalidOperationException($"did not finish in {Budget} s");
            while (Steps.Count > 0)
            {
                var top = Steps.Peek();
                if (!top.MoveNext()) { Steps.Pop(); continue; }
                if (top.Current is IEnumerator nested) { Steps.Push(nested); continue; }
                return;
            }
            Finish();
        }
        catch (Exception exception) { Debug.LogException(exception); Fails.Add(exception.Message); Finish(); }
    }

    static void Finish()
    {
        EditorApplication.update -= Step;
        Application.logMessageReceived -= OnLog;
        SessionState.SetBool(Flag, false);
        EditorSceneManager.playModeStartScene = null;
        Log($"errors logged during the run: {_errors}; failures: {Fails.Count}");
        foreach (var f in Fails) Log("  FAIL " + f);
        Log(Fails.Count == 0 ? "PASS" : "FAILED");
        EditorApplication.Exit(Fails.Count == 0 ? 0 : 1);
    }

    static void Check(bool condition, string what)
    {
        if (!condition) Fails.Add(what);
        Log((condition ? "ok: " : "FAIL: ") + what);
    }

    static T Get<T>(object o, string field) => (T)o.GetType().GetField(field, Any).GetValue(o);

    static int Covered(RenderTexture rt)
    {
        var previous = RenderTexture.active;
        RenderTexture.active = rt;
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false);
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        RenderTexture.active = previous;
        var covered = tex.GetPixels().Count(p => p.a > .05f);
        UnityEngine.Object.Destroy(tex);
        return covered;
    }

    static GameSettings.IsolineViewSettings SettingsOf(IsolineView view) =>
        view.View == IsolineView.Kind.Map ? view.ZoneRenderer.Settings.MapIsolines : view.ZoneRenderer.Settings.MinimapIsolines;

    static Vector2Int TargetSizeOf(IsolineView view) => (Vector2Int)typeof(IsolineView).GetMethod("TargetSize", Any).Invoke(view, null);

    struct Frame { public Vector2 origin, perTexel; public Vector2Int size; public IsolineExtractor.IsoSegment[] segments; }

    // The grid of the live pose camera extracted in this frame from the live terms: every pose reads the same field, so only the grid moves.
    static Frame ExtractNow(IsolineView view)
    {
        var renderer = Get<IsolineRenderer>(view, "_renderer");
        IsolineView.Grid(view.PoseCamera, TargetSizeOf(view), Mathf.Max(SettingsOf(view).CellPixels, 1), out var o, out var p, out var s);
        var levels = new IsolineExtractor.IsolineLevels(0f, view.ZoneRenderer.Map.ContourRange, 1e-3f);
        var command = new CommandBuffer { name = "IsolinePlayCheck" };
        renderer.Extractor.Extract(command, view.ZoneRenderer.Terms, o, p, s, levels);
        Graphics.ExecuteCommandBuffer(command);
        command.Release();
        var count = new uint[2];
        renderer.Extractor.Count.GetData(count);
        var n = (int)Mathf.Min(count[0], renderer.Extractor.Capacity);
        var segments = new IsolineExtractor.IsoSegment[n];
        renderer.Extractor.Segments.GetData(segments, 0, 0, n);
        return new Frame { origin = o, perTexel = p, size = s, segments = segments };
    }

    static (Vector2 lo, Vector2 hi) Reach(Frame f)
    {
        var end = f.origin + new Vector2((f.size.x - 1) * f.perTexel.x, (f.size.y - 1) * f.perTexel.y);
        return (Vector2.Min(f.origin, end), Vector2.Max(f.origin, end));
    }

    static float Distance(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        var t = ab.sqrMagnitude < 1e-20f ? 0f : Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
        return (p - (a + ab * t)).magnitude;
    }

    // Worst distance, in steps, of the moved grid's interior vertices (every 6th) from the first grid's polyline of the same key.
    static double Deviation(Frame a, Frame b, double step, out int vertices)
    {
        var ra = Reach(a); var rb = Reach(b);
        var margin = new Vector2((float)step, (float)step) * 2;
        var lo = Vector2.Max(ra.lo, rb.lo) + margin;
        var hi = Vector2.Min(ra.hi, rb.hi) - margin;
        bool In(Vector2 q) => q.x >= lo.x && q.x <= hi.x && q.y >= lo.y && q.y <= hi.y;
        var byKey = a.segments.Where(s => In(s.a) || In(s.b)).GroupBy(s => s.key).ToDictionary(g => g.Key, g => g.ToArray());
        var sample = b.segments.Where(s => In(s.a) && In(s.b)).Where((_, k) => k % 6 == 0).ToArray();
        vertices = sample.Length;
        double worst = 0;
        foreach (var s in sample)
        {
            if (!byKey.TryGetValue(s.key, out var list)) { worst = Math.Max(worst, 1e3); continue; }
            var best = float.MaxValue;
            foreach (var t in list) best = Mathf.Min(best, Distance(s.a, t.a, t.b));
            worst = Math.Max(worst, best / step);
        }
        return worst;
    }

    // Grids of the live pose camera at poses around its home and at that pose moved by (0.37, 0.61) of a step, from the live terms.
    static IEnumerator Pan(IsolineView view, string label, float radius, int poses)
    {
        yield return null;
        var camera = view.PoseCamera;
        var home = camera.transform.position;
        Frame At(Vector2 p) { camera.transform.position = new Vector3(p.x, home.y, p.y); return ExtractNow(view); }
        var rng = new System.Random(5);
        var usable = 0;
        double worst = 0;
        for (var i = 0; i < poses; i++)
        {
            var p = new Vector2(home.x, home.z) + new Vector2((float)(rng.NextDouble() * 2 - 1) * radius, (float)(rng.NextDouble() * 2 - 1) * radius);
            var a = At(p);
            var b = At(p + new Vector2(.37f * Mathf.Abs(a.perTexel.x), .61f * Mathf.Abs(a.perTexel.y)));
            var d = Deviation(a, b, Mathf.Abs(a.perTexel.x), out var vertices);
            if (vertices < 30) continue;
            usable++;
            worst = Math.Max(worst, d);
        }
        camera.transform.position = home;
        Log($"{label} pan: {usable} usable poses of {poses} within +-{radius} u, worst vertex deviation {worst:G3} step (bound {IsolineRenderSmoke.AnchorBound})");
        Check(usable >= poses / 2, $"{label}: the pan test is not vacuous ({usable} usable poses)");
        Check(worst <= IsolineRenderSmoke.AnchorBound, $"{label}: a pan by a fraction of a step moves no vertex off its contour ({worst:G3} step)");
        yield return null;
    }

    static IEnumerator Play()
    {
        MainMenu menu = null;
        while (!(menu = UnityEngine.Object.FindFirstObjectByType<MainMenu>())) yield return null;
        for (var i = 0; i < 30; i++) yield return null;
        var scenario = Scenarios.Tests.First(s => s.Id == "duel");
        Log($"Screen {Screen.width}x{Screen.height}; device {SystemInfo.graphicsDeviceName}; launching {scenario.Name}");
        menu.Launch(scenario);

        ActionGameManager game = null;
        while (!((game = ActionGameManager.Instance) && game.CurrentEntity != null && game.ShipPanel && game.ShipPanel.Grid.Width > 0)) yield return null;
        for (var i = 0; i < 90; i++) yield return null;
        Check(ActionGameManager.RunLive, "the game is live");

        var views = UnityEngine.Object.FindObjectsByType<IsolineView>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        var mini = views.First(v => v.View == IsolineView.Kind.Minimap);
        var map = views.First(v => v.View == IsolineView.Kind.Map);

        // minimap: LateUpdate ran, the RawImage shows the target, the target carries contours
        var miniTarget = Get<RenderTexture>(mini, "_target");
        Check(miniTarget != null, "the minimap view's target exists: LateUpdate ran in play");
        Check(miniTarget != null && ((RawImage)mini.GetComponent<Graphic>()).texture == miniTarget, "RawImage.texture is the minimap target");
        Check(miniTarget != null && Covered(miniTarget) > 200, "the minimap target carries contours");
        var follow = mini.PoseCamera.GetComponent<CopyTransform>();
        if (follow != null) follow.enabled = false;
        yield return Pan(mini, "minimap", 1500f, 20);
        if (follow != null) follow.enabled = true;

        // map screen: an instance of the template carries the target; the template is never written. The zone fills the screen at
        // this scale whatever the Screen size (a batchmode Game view is 640 x 480).
        game.Menu.ShowTab(MenuTab.Map);
        var mapRenderer = UnityEngine.Object.FindFirstObjectByType<MapRenderer>();
        mapRenderer.Scale = 4000f / Screen.height;
        var enough = Screen.width * Screen.height / 400;
        for (var i = 0; i < 30; i++) yield return null;
        var mapTarget = Get<RenderTexture>(map, "_target");
        Check(mapTarget != null, "the map view's target exists: LateUpdate ran in play");
        var instance = Get<Material>(map, "_instance");
        var template = Get<Material>(map, "_template");
        var image = map.GetComponent<Graphic>();
        Check(instance != null && image.material == instance && instance.GetTexture("_DetailTex") == mapTarget, "the Image draws a material instance whose _DetailTex is the target");
        Check(template != null && template != instance && template.GetTexture("_DetailTex") != mapTarget, "the shared template material was never written");
        Check(mapTarget != null && mapTarget.width == Screen.width && mapTarget.height == Screen.height, "the map target is Screen-sized");
        Check(mapTarget != null && Covered(mapTarget) > enough, "the map target carries contours");
        yield return Pan(map, "map", 1500f, 31);

        // closing the map releases, reopening draws again
        game.Menu.ShowTab(MenuTab.Inventory);
        for (var i = 0; i < 20; i++) yield return null;
        Check(Get<RenderTexture>(map, "_target") == null && Get<Material>(map, "_instance") == null, "closing the map releases the target and the instance");
        Check(image.material == template, "closing the map puts the template material back on the Image");
        game.Menu.ShowTab(MenuTab.Map);
        for (var i = 0; i < 20; i++) yield return null;
        var again = Get<RenderTexture>(map, "_target");
        Check(again != null && Covered(again) > enough, "reopening the map draws again");

        // overflow: one warning per view, then no second
        var settings = mini.ZoneRenderer.Settings;
        var saveMini = settings.MinimapIsolines;
        var saveMap = settings.MapIsolines;
        Warnings.Clear();
        var m = saveMini; m.SegmentCapacity = 100; settings.MinimapIsolines = m;
        for (var i = 0; i < 800; i++) yield return null;
        var miniWarnings = Warnings.Where(w => w.Contains("isolines overflowed")).ToList();
        Check(miniWarnings.Count == 1 && miniWarnings[0].StartsWith("Minimap"), $"the minimap view logs exactly one overflow warning in 800 frames ({miniWarnings.Count})");
        settings.MinimapIsolines = saveMini;
        Warnings.Clear();
        var mm = saveMap; mm.PoolCapacity = 100; settings.MapIsolines = mm;
        for (var i = 0; i < 400; i++) yield return null;
        var mapWarnings = Warnings.Where(w => w.Contains("isolines overflowed")).ToList();
        Check(mapWarnings.Count == 1 && mapWarnings[0].StartsWith("Map"), $"the map view logs exactly one overflow warning ({mapWarnings.Count})");
        settings.MapIsolines = saveMap;
    }
}
