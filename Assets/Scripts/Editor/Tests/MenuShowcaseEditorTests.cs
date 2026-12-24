/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Aetheria.Thing;
using CultMath;
using GameCult.Caching;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using static CultMath.math;

public class MenuShowcaseEditorTests
{
    private const string ArpgScenePath = "Assets/Scenes/ARPG.unity";

    private static readonly string[] LazyInactiveObjectPaths =
    {
        "Thing HUD Schematics",
        "Canvas/Gameplay",
        "Canvas/Action Bar",
        "Galaxy View",
        "Impact Feedback",
        "Cameras/MinimapCameras",
        "Cameras/MapCameras",
        "Cameras/Influence Camera",
        "Cameras/Docked Rig",
        "Cameras/Wormhole Rig",
        "Cameras/Third Person Rig",
    };

    private static string RepoRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
    private static string CatalogPath => Path.Combine(RepoRoot, "GameData", "Aetheria.cc");
    private static string ShowcasePath => Path.Combine(RepoRoot, "GameData", "Showcase", "showcase.cc");

    [TearDown]
    public void TearDown()
    {
        var showcase = UnityEngine.Object.FindFirstObjectByType<MenuShowcaseController>(FindObjectsInactive.Include);
        if (showcase != null) showcase.ExitShowcase();

        ActionGameManager.CurrentGalaxy = null;
        var instanceProp = typeof(ActionGameManager).GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
        instanceProp?.SetValue(null, null);

        var cultCacheField = typeof(ActionGameManager).GetField("_cultCache", BindingFlags.NonPublic | BindingFlags.Static);
        if (cultCacheField?.GetValue(null) is CultCache cache)
        {
            cache.Dispose();
            cultCacheField.SetValue(null, null);
        }

        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
    }

    private static Scene OpenArpgScene()
    {
        var scene = EditorSceneManager.OpenScene(ArpgScenePath, OpenSceneMode.Single);
        Assert.IsTrue(scene.IsValid() && scene.isLoaded, $"Failed to open {ArpgScenePath}");
        return scene;
    }

    private static GameObject FindByScenePath(Scene scene, string path)
    {
        var parts = path.Split('/');
        foreach (var root in scene.GetRootGameObjects())
        {
            if (!string.Equals(root.name, parts[0], StringComparison.Ordinal))
                continue;
            Transform current = root.transform;
            for (int i = 1; i < parts.Length && current != null; i++)
                current = current.Find(parts[i]);
            if (current != null) return current.gameObject;
        }
        return null;
    }

    private static (bool exists, long length, DateTime lastWriteUtc) SnapshotFile(string path) =>
        File.Exists(path)
            ? (true, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path))
            : (false, 0L, default);

    [Test]
    public void MenuShowcase_SingleZonePersistsAndCoastsAcrossModeSwitch()
    {
        OpenArpgScene();
        var showcase = UnityEngine.Object.FindFirstObjectByType<MenuShowcaseController>(FindObjectsInactive.Include);
        Assert.IsNotNull(showcase, "Expected MenuShowcaseController in ARPG.unity");

        showcase.EnterShowcase(CatalogPath, ShowcasePath);
        Assert.IsTrue(showcase.IsActive);
        Assert.IsNotNull(showcase.ShowcaseZone);
        Assert.IsNotNull(showcase.HeroShip);
        Assert.IsTrue(showcase.ZoneRenderer.HasZone);

        var zoneRef = showcase.ShowcaseZone;
        var heroRef = showcase.HeroShip;
        var t0 = zoneRef.ExactTime;
        var pos0 = heroRef.Position;

        for (int i = 0; i < 20; i++)
            showcase.StepShowcase(0.05f);

        var t1 = zoneRef.ExactTime;
        var pos1 = heroRef.Position;
        Assert.Greater(t1, t0, "ShowcaseZone ExactTime should advance");
        Assert.Greater(length(pos1 - pos0), 0.1f, "HeroShip should coast along orbit");

        showcase.RequestMode(MenuDioramaMode.ProfitsRising, fromRight: true, duration: 0.5f, exponent: 2f);
        Assert.AreEqual(MenuDioramaMode.ProfitsRising, showcase.ActiveMode);
        Assert.AreSame(zoneRef, showcase.ShowcaseZone, "Switching to ProfitsRising must reuse the same Zone instance");
        Assert.AreSame(heroRef, showcase.HeroShip);
        Assert.IsTrue(showcase.StrategicCamera.enabled);
        Assert.IsFalse(showcase.MainCamera.enabled);

        for (int i = 0; i < 15; i++)
            showcase.StepShowcase(0.05f);
        Assert.Greater(showcase.ShowcaseZone.ExactTime, t1);
        Assert.IsFalse(showcase.WipeOverlay.gameObject.activeSelf, "Wipe overlay should hide once wipe finishes");

        showcase.RequestMode(MenuDioramaMode.Terminus, fromRight: false, duration: 0.5f, exponent: 2f);
        Assert.AreEqual(MenuDioramaMode.Terminus, showcase.ActiveMode);
        Assert.AreSame(zoneRef, showcase.ShowcaseZone, "Switching back to Terminus must reuse the same Zone instance");
        Assert.IsTrue(showcase.MainCamera.enabled);
        Assert.IsFalse(showcase.StrategicCamera.enabled);
    }

    [Test]
    public void MenuShowcase_StrategicReplacementRendersSunGasGiantBeltsAndShips()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            Assert.Ignore("Requires GPU device (-nographics omitted)");

        OpenArpgScene();
        var showcase = UnityEngine.Object.FindFirstObjectByType<MenuShowcaseController>(FindObjectsInactive.Include);
        Assert.IsNotNull(showcase);

        var capturedLogs = new List<(LogType type, string message)>();
        Application.LogCallback onLog = (cond, stack, type) => capturedLogs.Add((type, cond));
        Application.logMessageReceived += onLog;

        RenderTexture rt = null;
        Texture2D tex = null;
        try
        {
            showcase.EnterShowcase(CatalogPath, ShowcasePath);
            showcase.RequestMode(MenuDioramaMode.ProfitsRising, fromRight: true, duration: 0.25f, exponent: 2f);
            showcase.EndWipe();
            showcase.StepShowcase(0.05f);

            var cam = showcase.StrategicCamera;
            Assert.IsNotNull(cam);
            Assert.IsFalse(cam.orthographic);
            Assert.AreEqual(RenderingPath.Forward, cam.renderingPath);
            Assert.AreEqual(CameraClearFlags.SolidColor, cam.clearFlags);
            Assert.IsTrue(cam.allowHDR);
            Assert.AreEqual(1 << 0, cam.cullingMask);

            int belts = showcase.ShowcaseZone.AsteroidBelts.Count;
            int suns = 0, gasGiants = 0;
            foreach (var p in showcase.ShowcaseZone.PlanetInstances.Values)
            {
                if (p is Sun) suns++;
                else if (p is GasGiant) gasGiants++;
            }
            int ships = 0;
            foreach (var e in showcase.ShowcaseZone.Entities)
                if (e is Ship) ships++;
            Assert.Greater(suns, 0, "Showcase needs a sun");
            Assert.Greater(gasGiants, 0, "Showcase needs a gas giant");
            Assert.Greater(belts, 0, "Showcase needs an asteroid belt");
            Assert.GreaterOrEqual(ships, 2, "Showcase needs multiple ships");

            // Layer-0 particles stay absent during strategic pass.
            int activeLayer0Particles = 0;
            foreach (var ps in UnityEngine.Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None))
                if (ps.gameObject.layer == 0 && ps.isPlaying)
                    activeLayer0Particles++;
            Assert.AreEqual(0, activeLayer0Particles, "Layer-0 particles must be absent in showcase strategic pass");

            rt = new RenderTexture(512, 288, 24, RenderTextureFormat.ARGBHalf);
            rt.Create();
            cam.targetTexture = rt;
            showcase.ZoneRenderer.DrawBelts(ActionGameManager.Clock.Lead, cam);
            cam.Render();

            RenderTexture.active = rt;
            tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply();

            Color bg = cam.backgroundColor;
            Color[] pixels = tex.GetPixels();
            int litPixels = 0;
            foreach (var px in pixels)
            {
                float diff = Mathf.Abs(px.r - bg.r) + Mathf.Abs(px.g - bg.g) + Mathf.Abs(px.b - bg.b);
                if (diff > 0.05f) litPixels++;
            }
            Assert.Greater(litPixels, 200, $"Expected hologram replacement pass to render non-background pixels, saw {litPixels}");
        }
        finally
        {
            if (showcase != null && showcase.StrategicCamera != null)
                showcase.StrategicCamera.targetTexture = null;
            RenderTexture.active = null;
            if (tex != null) UnityEngine.Object.DestroyImmediate(tex);
            if (rt != null)
            {
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
            Application.logMessageReceived -= onLog;
        }

        foreach (var (type, message) in capturedLogs)
        {
            Assert.IsFalse(message.Contains("Releasing render texture", StringComparison.OrdinalIgnoreCase),
                $"Unexpected render texture leak warning: {message}");
            Assert.IsFalse(type == LogType.Error || type == LogType.Exception,
                $"Unexpected log {type}: {message}");
            Assert.IsFalse(message.Contains("Shader error", StringComparison.OrdinalIgnoreCase),
                $"Unexpected shader error: {message}");
        }
    }

    [Test]
    public void MenuShowcase_LoadsReadOnlyAndMissingThrows()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), $"missing-showcase-{Guid.NewGuid():N}.cc");
        Assert.Throws<FileNotFoundException>(() =>
            AetheriaStores.Open(CatalogPath, runPath: missingPath, runReadOnly: true));

        string runPath = Path.Combine(RepoRoot, "GameData", "run.cc");
        var before = SnapshotFile(runPath);

        OpenArpgScene();
        var showcase = UnityEngine.Object.FindFirstObjectByType<MenuShowcaseController>(FindObjectsInactive.Include);
        showcase.EnterShowcase(CatalogPath, ShowcasePath);
        Assert.IsNull(ActionGameManager.CurrentGalaxy, "Showcase boot must leave CurrentGalaxy == null");
        showcase.StepShowcase(0.05f);
        showcase.RequestMode(MenuDioramaMode.ProfitsRising, true, 0.2f, 2f);
        showcase.EndWipe();
        showcase.ExitShowcase();

        var after = SnapshotFile(runPath);
        Assert.AreEqual(before, after, "Showcase must never create or mutate GameData/run.cc");
    }

    [Test]
    public void ArpgBoot_UnusedGameplaySurfacesInactiveAndNoThingHost()
    {
        var scene = OpenArpgScene();

        var manager = UnityEngine.Object.FindFirstObjectByType<ActionGameManager>(FindObjectsInactive.Include);
        Assert.IsNotNull(manager, "ActionGameManager missing from ARPG.unity");
        Assert.IsFalse(manager.GameplayInitialized, "Gameplay must not be initialized at ARPG boot");
        Assert.IsNotNull(manager.Showcase, "ActionGameManager.Showcase must be wired in ARPG.unity");

        var menuCanvas = FindByScenePath(scene, "Main Menu Canvas");
        Assert.IsNotNull(menuCanvas);
        Assert.IsTrue(menuCanvas.activeSelf, "Main Menu Canvas must be active at unified boot");
        var mainMenu = menuCanvas.GetComponent<MainMenu>();
        Assert.IsNotNull(mainMenu);
        Assert.IsNotNull(mainMenu.CloudRenderer, "MainMenu.CloudRenderer must be wired in ARPG.unity");
        Assert.IsNotNull(mainMenu.ShowcaseController, "MainMenu.ShowcaseController must be wired in ARPG.unity");

        var wipeCanvasObj = FindByScenePath(scene, "MenuWipeCanvas");
        Assert.IsNotNull(wipeCanvasObj);
        var wipeCanvas = wipeCanvasObj.GetComponent<Canvas>();
        Assert.IsNotNull(wipeCanvas);
        Assert.AreEqual(-1, wipeCanvas.sortingOrder);

        var strategicCamObj = FindByScenePath(scene, "Cameras/StrategicCamera");
        Assert.IsNotNull(strategicCamObj, "Expected Cameras/StrategicCamera in ARPG.unity");
        var strategicCam = strategicCamObj.GetComponent<Camera>();
        Assert.IsNotNull(strategicCam);
        Assert.IsFalse(strategicCam.enabled, "StrategicCamera must start disabled at boot");

        foreach (var path in LazyInactiveObjectPaths)
        {
            var go = FindByScenePath(scene, path);
            Assert.IsNotNull(go, $"Expected GameObject '{path}' in ARPG.unity");
            Assert.IsFalse(go.activeSelf, $"Expected '{path}' inactive (m_IsActive: 0) at lazy ARPG boot");
        }

        foreach (var thingHost in UnityEngine.Object.FindObjectsByType<ThingHostBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            Assert.IsFalse(thingHost.gameObject.activeInHierarchy,
                $"ThingHostBehaviour '{thingHost.name}' must remain inactive while showcase is active");
    }

    [UnityTest]
    public IEnumerator ArpgLifecycle_InPlaceLaunchPauseDieEndRun()
    {
        var scene = OpenArpgScene();
        var manager = UnityEngine.Object.FindFirstObjectByType<ActionGameManager>(FindObjectsInactive.Include);
        var showcase = manager.Showcase;
        Assert.IsNotNull(showcase);

        string tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aeth-lifecycle-" + Guid.NewGuid().ToString("N"))).FullName;
        var (resolvedCatalog, _) = ShipModCatalog.ResolveCatalog(
            CatalogPath,
            Path.Combine(tempDir, "derived.cc"),
            ActionGameManager.ModsPath);
        var tempCache = AetheriaStores.Open(
            resolvedCatalog,
            runPath: Path.Combine(tempDir, "run.cc"),
            playerPath: Path.Combine(tempDir, "player.cc"));

        try
        {
            typeof(ActionGameManager).GetField("_cultCache", BindingFlags.NonPublic | BindingFlags.Static)
                .SetValue(null, tempCache);

            var preload = ShipModShips.Preload(tempCache, ActionGameManager.ModsPath);
            while (!preload.IsCompleted) yield return null;
            preload.GetAwaiter().GetResult();

            var startMethod = typeof(ActionGameManager).GetMethod("Start", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(startMethod);
            startMethod.Invoke(manager, null);

            Assert.IsTrue(showcase.IsActive, "Boot with PendingRun==null must enter showcase");
            Assert.IsFalse(manager.GameplayInitialized, "Showcase boot must not initialize gameplay");
            Assert.IsFalse(ActionGameManager.RunLive);

            var scenario = Scenarios.Terminus;
            ActionGameManager.PreparedRun PrepareTempRun(uint seed)
            {
                var itemManager = new ItemManager(
                    seed, tempCache, new ProvenanceLedger(),
                    manager.Settings.GameplaySettings, Debug.Log, modsRoot: ActionGameManager.ModsPath);
                var stage = new GalaxyStage(
                    manager.Settings.SectorGenerationSettings,
                    manager.Settings.SectorBackgroundSettings,
                    manager.Settings.CastBackgroundSettings,
                    tempCache, Debug.Log, null, () => seed);
                var failures = new List<string>();
                Galaxy generated = null;
                var committed = RunSave.Replace(tempCache, () =>
                {
                    generated = RunStart.Generate(scenario, stage);
                    var staged = RunStart.PrepareRun(
                        itemManager, manager.Settings.ZoneSettings, manager.Settings.PlanetSettings,
                        generated, scenario, manager.Settings.StartingHullName, failures);
                    if (staged == null) return null;
                    RunStart.CompleteRunLegs(itemManager, generated);
                    return staged;
                });
                Assert.IsNotNull(committed, string.Join("; ", failures));
                return new ActionGameManager.PreparedRun
                {
                    Galaxy = generated,
                    ItemManager = itemManager,
                    Staged = committed,
                    Scenario = scenario
                };
            }

            manager.StartPreparedGame(PrepareTempRun(1u));

            Assert.IsFalse(showcase.IsActive, "StartPreparedGame must exit showcase");
            Assert.IsTrue(ActionGameManager.RunLive, "StartPreparedGame must set CurrentGalaxy / RunLive");
            Assert.IsTrue(manager.GameplayInitialized, "StartPreparedGame must initialize gameplay lazily");
            Assert.IsNotNull(manager.Zone);
            Assert.AreEqual(1f, ActionGameManager.Clock.Rate);
            Assert.AreEqual(0f, manager.DeathPost.weight);

            // Pause-menu guard: enabling/disabling MainMenu while RunLive == true must not touch showcase.
            manager.MainMenu.gameObject.SetActive(true);
            Assert.IsFalse(showcase.IsActive);
            Assert.AreSame(manager.Zone, manager.ZoneRenderer.Zone);
            manager.MainMenu.gameObject.SetActive(false);
            Assert.IsFalse(showcase.IsActive);

            // Die with 0 transition time returns immediately to showcase with DeathPost reset to 0.
            manager.DeathPostTransitionTime = 0f;
            manager.Die(CauseOfDeath.HullDestroyed);
            Assert.IsFalse(ActionGameManager.RunLive);
            Assert.IsNull(manager.Zone);
            Assert.AreEqual(0f, manager.DeathPost.weight);
            Assert.IsTrue(showcase.IsActive, "Die must return cleanly to showcase");
            Assert.IsNotNull(showcase.ShowcaseZone);

            // Second run + EndRun exercises SectorMap.EnsureInitialized re-entry idempotence.
            manager.StartPreparedGame(PrepareTempRun(2u));
            Assert.IsTrue(ActionGameManager.RunLive);
            Assert.IsFalse(showcase.IsActive);

            manager.EndRun();
            Assert.IsFalse(ActionGameManager.RunLive);
            Assert.IsNull(manager.Zone);
            Assert.IsTrue(showcase.IsActive);
        }
        finally
        {
            if (showcase != null) showcase.ExitShowcase();
            ActionGameManager.CurrentGalaxy = null;
            typeof(ActionGameManager).GetField("_cultCache", BindingFlags.NonPublic | BindingFlags.Static)
                ?.SetValue(null, null);
            tempCache.Dispose();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
