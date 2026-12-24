/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Aetheria.Thing;
using Cinemachine;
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

        var brain = showcase.MainCamera.GetComponent<CinemachineBrain>();
        Assert.IsNotNull(brain);
        Assert.IsTrue(brain.enabled, "CinemachineBrain should start enabled before EnterShowcase");

        showcase.EnterShowcase(CatalogPath, ShowcasePath);
        Assert.IsTrue(showcase.IsActive);
        Assert.IsFalse(brain.enabled, "CinemachineBrain must be disabled while showcase is active");
        Assert.IsNotNull(showcase.ShowcaseZone);
        Assert.IsNotNull(showcase.HeroShip);
        Assert.IsTrue(showcase.ZoneRenderer.HasZone);

        var heroInst = showcase.ZoneRenderer.EntityInstances[showcase.HeroShip];
        Assert.IsNotNull(heroInst);
        var fadeField = typeof(EntityInstance).GetField("_fade", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(fadeField);
        heroInst.SetFadeImmediate(0.5f);
        float midFade = (float)fadeField.GetValue(heroInst);
        Assert.IsFalse(float.IsNaN(midFade));
        Assert.AreEqual(0.5f, midFade, 1e-4f);
        heroInst.SetFadeImmediate(1f);
        float fullFade = (float)fadeField.GetValue(heroInst);
        Assert.IsFalse(float.IsNaN(fullFade));
        Assert.AreEqual(1f, fullFade, 1e-4f);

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
        Assert.AreEqual(1f, showcase.PerspectiveIsolines.DepthScale, 1e-4f,
            "PerspectiveIsolines.DepthScale must be 1f because Gravity.cginc already divides by _HeightExaggeration");

        for (int i = 0; i < 15; i++)
            showcase.StepShowcase(0.05f);
        Assert.Greater(showcase.ShowcaseZone.ExactTime, t1);
        Assert.IsFalse(showcase.WipeOverlay.gameObject.activeSelf, "Wipe overlay should hide once wipe finishes");

        showcase.RequestMode(MenuDioramaMode.Terminus, fromRight: false, duration: 0.5f, exponent: 2f);
        Assert.AreEqual(MenuDioramaMode.Terminus, showcase.ActiveMode);
        Assert.AreSame(zoneRef, showcase.ShowcaseZone, "Switching back to Terminus must reuse the same Zone instance");
        Assert.IsTrue(showcase.MainCamera.enabled);
        Assert.IsFalse(showcase.StrategicCamera.enabled);
        Assert.AreEqual(0, showcase.StrategicCamera.GetCommandBuffers(CameraEvent.BeforeForwardOpaque).Length,
            "StrategicCamera CommandBuffer must detach when leaving ProfitsRising");

        showcase.ExitShowcase();
        Assert.IsTrue(brain.enabled, "CinemachineBrain must be re-enabled on ExitShowcase");
        Assert.IsNull(showcase.ZoneRenderer.Zone, "ClearZone must clear Zone");
        Assert.IsFalse(showcase.ZoneRenderer.HasZone);
        Assert.IsNull(showcase.ZoneRenderer.PerspectiveEntity, "ClearZone must clear PerspectiveEntity");
        Assert.AreEqual(0, showcase.ZoneRenderer.EntityInstances.Count);
        Assert.AreEqual(0, showcase.ZoneRenderer.Planets.Count);
    }

    [Test]
    public void MenuShowcase_StrategicReplacementRendersSunGasGiantBeltsAndShips()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            Assert.Ignore("Requires GPU device (-nographics omitted)");

        var scene = OpenArpgScene();
        var showcase = UnityEngine.Object.FindFirstObjectByType<MenuShowcaseController>(FindObjectsInactive.Include);
        Assert.IsNotNull(showcase);

        var wipeCanvasObj = FindByScenePath(scene, "MenuWipeCanvas");
        Assert.IsNotNull(wipeCanvasObj);
        Assert.IsNull(wipeCanvasObj.transform.Find("IsolineOverlay"),
            "IsolineOverlay must be removed from ScreenSpaceOverlay MenuWipeCanvas");
        Assert.IsNotNull(showcase.PerspectiveIsolines);
        Assert.IsNull(showcase.PerspectiveIsolines.GetComponentInParent<Canvas>(),
            "PerspectiveIsolines must not live under a Canvas");

        var capturedLogs = new List<(LogType type, string message)>();
        Application.LogCallback onLog = (cond, stack, type) => capturedLogs.Add((type, cond));
        Application.logMessageReceived += onLog;

        RenderTexture rt = null;
        Texture2D tex = null;
        GameObject blockerSphere = null;
        var leakQuads = new List<GameObject>();
        var leakMats = new List<Material>();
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
            Assert.AreEqual(1f, showcase.PerspectiveIsolines.DepthScale, 1e-4f);

            float heroHeight = showcase.ShowcaseZone.GetHeight(showcase.HeroShip.Position.xz);
            Assert.Less(heroHeight, -250f, $"Showcase funnel depth at hero ship should match Zone.GetHeight (got {heroHeight:F1})");

            int belts = showcase.ShowcaseZone.AsteroidBelts.Count;
            int suns = 0, gasGiants = 0, rocky = 0;
            foreach (var p in showcase.ShowcaseZone.PlanetInstances.Values)
            {
                if (p is Sun) suns++;
                else if (p is GasGiant) gasGiants++;
                else rocky++;
            }
            int ships = 0;
            foreach (var e in showcase.ShowcaseZone.Entities)
                if (e is Ship) ships++;
            Assert.Greater(suns, 0, "Showcase needs a sun");
            Assert.Greater(gasGiants, 0, "Showcase needs a gas giant");
            Assert.Greater(rocky, 0, "Showcase needs rocky planets");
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
            tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false);

            Color[] ReadPixelsFromRt(RenderTexture source)
            {
                RenderTexture.active = source;
                if (tex.width != source.width || tex.height != source.height)
                    tex.Reinitialize(source.width, source.height);
                tex.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0);
                tex.Apply();
                RenderTexture.active = null;
                return tex.GetPixels();
            }

            int CountLit(Color[] pixels, Color camBg)
            {
                Color bg = QualitySettings.activeColorSpace == ColorSpace.Linear ? camBg.linear : camBg;
                int lit = 0;
                foreach (var px in pixels)
                {
                    float diff = Mathf.Abs(px.r - bg.r) + Mathf.Abs(px.g - bg.g) + Mathf.Abs(px.b - bg.b);
                    if (diff > 0.05f) lit++;
                }
                return lit;
            }

            cam.targetTexture = rt;
            showcase.ZoneRenderer.SyncPresentation(ActionGameManager.Clock.Lead, cam);
            showcase.PerspectiveIsolines.RenderNow();

            Assert.IsNotNull(showcase.PerspectiveIsolines.Target, "PerspectiveIsolines must allocate and render its target RT");
            Assert.AreEqual(1, cam.GetCommandBuffers(CameraEvent.BeforeForwardOpaque).Length,
                "StrategicCamera must carry the BeforeForwardOpaque isoline composite CommandBuffer");
            var isoPixels = ReadPixelsFromRt(showcase.PerspectiveIsolines.Target);
            int isoNonZero = 0;
            foreach (var px in isoPixels)
                if (px.a > 0.05f) isoNonZero++;
            Assert.Greater(isoNonZero, 200, $"Expected PerspectiveIsolines to draw non-zero isoline pixels, saw {isoNonZero}");

            // 1) Isoline composite pass alone (cullingMask = 0) produces isolines on StrategicCamera.
            cam.cullingMask = 0;
            cam.Render();
            int isoOnlyLit = CountLit(ReadPixelsFromRt(rt), cam.backgroundColor);
            Assert.Greater(isoOnlyLit, 200, $"Expected BeforeForwardOpaque isoline composite on StrategicCamera, saw {isoOnlyLit}");

            // 2) Occlusion check: a solid green 3D hologram placed at the strategic focus (horizonFade == 1) overwrites
            // the bright isoline pixels behind it, proving isolines render BEFORE / BEHIND 3D holograms.
            cam.cullingMask = 1 << 0;
            float viewRadius = Mathf.Clamp(showcase.ShowcaseZone.PopulatedRadius, 900f, 2200f);
            float focusDist = 1.12f * viewRadius;
            var prevHoloTint = showcase.HoloTint;
            var prevCoreFill = showcase.CoreFill;
            var prevScanDepth = showcase.ScanlineDepth;
            Shader.SetGlobalColor("_HoloTint", new Color(0f, 1f, 0f, 1f));
            Shader.SetGlobalFloat("_CoreFill", 1f);
            Shader.SetGlobalFloat("_ScanlineDepth", 0f);
            blockerSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            blockerSphere.layer = 0;
            blockerSphere.transform.position = cam.transform.position + cam.transform.forward * focusDist;
            blockerSphere.transform.localScale = Vector3.one * 300f;
            cam.Render();
            var occlPixels = ReadPixelsFromRt(rt);
            Color centerPx = occlPixels[(rt.height / 2) * rt.width + (rt.width / 2)];
            Assert.Greater(centerPx.g, 0.65f, $"Expected 3D hologram in front of isolines at screen center, got {centerPx}");
            Assert.Less(centerPx.r, 0.15f, $"Expected isoline behind hologram to be occluded by green hologram, got {centerPx}");
            UnityEngine.Object.DestroyImmediate(blockerSphere);
            blockerSphere = null;
            Shader.SetGlobalColor("_HoloTint", prevHoloTint);
            Shader.SetGlobalFloat("_CoreFill", prevCoreFill);
            Shader.SetGlobalFloat("_ScanlineDepth", prevScanDepth);

            // 3) Per-category hologram rendering checks (detach BeforeForwardOpaque isoline CB so each 3D category proves itself).
            var savedIsoCmds = cam.GetCommandBuffers(CameraEvent.BeforeForwardOpaque);
            cam.RemoveCommandBuffers(CameraEvent.BeforeForwardOpaque);
            showcase.PerspectiveIsolines.gameObject.SetActive(false);

            void SetAllVisible(bool visible)
            {
                foreach (var p in showcase.ZoneRenderer.Planets.Values)
                    if (p != null) p.gameObject.SetActive(visible);
                foreach (var inst in showcase.ZoneRenderer.EntityInstances.Values)
                    if (inst != null) inst.gameObject.SetActive(visible);
            }

            int RenderCategory(Func<Transform> enableCategory, float viewDistance = 0f)
            {
                SetAllVisible(false);
                var focusTarget = enableCategory();
                var savedPos = cam.transform.position;
                var savedRot = cam.transform.rotation;
                if (focusTarget != null)
                {
                    Shader.SetGlobalVector("_FadeParams", Vector4.zero);
                    cam.transform.position = focusTarget.position - cam.transform.forward * viewDistance;
                }
                cam.Render();
                int lit = CountLit(ReadPixelsFromRt(rt), cam.backgroundColor);
                if (focusTarget != null)
                {
                    cam.transform.SetPositionAndRotation(savedPos, savedRot);
                    showcase.StepShowcase(0f); // restores _FadeParams
                }
                return lit;
            }

            int sunLit = RenderCategory(() =>
            {
                foreach (var p in showcase.ZoneRenderer.Planets.Values)
                    if (p is SunObject) p.gameObject.SetActive(true);
                return null;
            });
            Assert.Greater(sunLit, 20, $"Expected Sun hologram pixels > 20, saw {sunLit}");

            int gasLit = RenderCategory(() =>
            {
                PlanetObject first = null;
                foreach (var p in showcase.ZoneRenderer.Planets.Values)
                    if (p is GasGiantObject && !(p is SunObject))
                    {
                        p.gameObject.SetActive(true);
                        first ??= p;
                    }
                return first?.Body.transform;
            }, 180f);
            Assert.Greater(gasLit, 20, $"Expected GasGiant hologram pixels > 20, saw {gasLit}");

            int rockyLit = RenderCategory(() =>
            {
                PlanetObject first = null;
                foreach (var p in showcase.ZoneRenderer.Planets.Values)
                    if (!(p is GasGiantObject))
                    {
                        p.gameObject.SetActive(true);
                        first ??= p;
                    }
                return first?.Body.transform;
            }, 140f);
            Assert.Greater(rockyLit, 10, $"Expected Rocky Planet hologram pixels > 10, saw {rockyLit}");

            int shipLit = RenderCategory(() =>
            {
                EntityInstance first = null;
                foreach (var kv in showcase.ZoneRenderer.EntityInstances)
                    if (kv.Key is Ship && kv.Value != null)
                    {
                        kv.Value.gameObject.SetActive(true);
                        first ??= kv.Value;
                    }
                return first?.transform;
            }, 80f);
            Assert.Greater(shipLit, 10, $"Expected Ship hologram pixels > 10, saw {shipLit}");

            SetAllVisible(false);
            Vector3? beltFocus = null;
            foreach (var bKey in showcase.ShowcaseZone.AsteroidBelts.Keys)
            {
                if (showcase.ShowcaseZone.Planets[bKey] is AsteroidBeltData bData && bData.Asteroids.Length > 0)
                {
                    var poses = new CultMath.float4[bData.Asteroids.Length];
                    showcase.ShowcaseZone.EvaluateBelt(bKey, poses, DrawAhead.Time(showcase.ShowcaseZone, ActionGameManager.Clock.Lead));
                    int bestIdx = 0;
                    float bestRad = -1f;
                    for (int i = 0; i < bData.Asteroids.Length; i++)
                    {
                        float r = showcase.ShowcaseZone.ChunkRadius(new ChunkId(bKey, i));
                        if (r > bestRad) { bestRad = r; bestIdx = i; }
                    }
                    var p = DrawAhead.ChunkAt(showcase.ShowcaseZone, showcase.Settings.GameplaySettings, poses[bestIdx], ActionGameManager.Clock.Lead);
                    beltFocus = new Vector3(p.x, p.y, p.z);
                    break;
                }
            }
            var savedBeltCamPos = cam.transform.position;
            var savedBeltCamRot = cam.transform.rotation;
            if (beltFocus.HasValue)
            {
                Shader.SetGlobalVector("_FadeParams", Vector4.zero);
                cam.transform.position = beltFocus.Value - cam.transform.forward * 45f;
            }
            showcase.ZoneRenderer.DrawBelts(ActionGameManager.Clock.Lead, cam);
            cam.Render();
            int beltLit = CountLit(ReadPixelsFromRt(rt), cam.backgroundColor);
            if (beltFocus.HasValue)
            {
                cam.transform.SetPositionAndRotation(savedBeltCamPos, savedBeltCamRot);
                showcase.StepShowcase(0f);
            }
            Assert.Greater(beltLit, 20, $"Expected Asteroid Belt hologram pixels > 20, saw {beltLit}");

            // 4) Negative check for opaque-shader-leaks: VFX/UI shaders placed at strategic focus (horizonFade == 1)
            // must NOT be replaced into cyan hologram geometry.
            string[] transparentShaders =
            {
                "Aetheria/Shield",
                "Aetheria/GPU Lightning",
                "Aetheria/Slime Particles",
                "Particles/Standard Unlit RGBA",
                "Custom/MaskedUIBlur"
            };
            foreach (var shaderName in transparentShaders)
            {
                var sh = Shader.Find(shaderName);
                Assert.IsNotNull(sh, $"Expected shader '{shaderName}' to exist");
                var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
                q.layer = 0;
                q.transform.SetPositionAndRotation(cam.transform.position + cam.transform.forward * focusDist, cam.transform.rotation);
                q.transform.localScale = Vector3.one * 400f;
                var mat = new Material(sh);
                q.GetComponent<MeshRenderer>().sharedMaterial = mat;
                cam.Render();
                var px = ReadPixelsFromRt(rt);
                int shLit = CountLit(px, cam.backgroundColor);
                Assert.AreEqual(0, shLit, $"Shader '{shaderName}' (tag='{mat.GetTag("RenderType", false)}') leaked into MenuHologram3D replacement pass (lit={shLit}, center={px[(rt.height / 2) * rt.width + (rt.width / 2)]})");
                UnityEngine.Object.DestroyImmediate(q);
                UnityEngine.Object.DestroyImmediate(mat);
            }

            foreach (var q in leakQuads) UnityEngine.Object.DestroyImmediate(q);
            leakQuads.Clear();
            foreach (var m in leakMats) UnityEngine.Object.DestroyImmediate(m);
            leakMats.Clear();

            // 5) Full showcase frame + CaptureOutgoingSnapshot() from ProfitsRising -> Terminus contains BOTH isolines and 3D holograms.
            SetAllVisible(true);
            cam.targetTexture = null;
            showcase.RequestMode(MenuDioramaMode.Terminus, fromRight: false, duration: 0.25f, exponent: 2f);
            showcase.EndWipe();
            showcase.RequestMode(MenuDioramaMode.ProfitsRising, fromRight: true, duration: 0.25f, exponent: 2f);
            showcase.EndWipe();
            showcase.StepShowcase(0.05f);

            // Switch ProfitsRising -> Terminus: CaptureOutgoingSnapshot captures StrategicCamera with isolines + holograms into WipeOverlay.texture.
            showcase.RequestMode(MenuDioramaMode.Terminus, fromRight: false, duration: 0.25f, exponent: 2f);
            Assert.IsTrue(showcase.WipeOverlay.gameObject.activeSelf, "WipeOverlay must activate for outgoing snapshot");
            var snapRt = showcase.WipeOverlay.texture as RenderTexture;
            Assert.IsNotNull(snapRt, "CaptureOutgoingSnapshot must populate WipeOverlay.texture");
            Assert.AreEqual(0, cam.GetCommandBuffers(CameraEvent.BeforeForwardOpaque).Length,
                "CommandBuffer must be detached after switching back to Terminus");

            var snapPixels = ReadPixelsFromRt(snapRt);
            int snapLit = CountLit(snapPixels, cam.backgroundColor);
            int holoCyan = 0;
            int isolineHue = 0;
            foreach (var px in snapPixels)
            {
                if (px.b > 0.25f && px.g > 0.20f && px.r < px.g * 0.7f) holoCyan++;
                if ((px.r > px.g + 0.04f) || (px.r > 0.15f && px.b > 0.15f && px.g < px.r * 0.7f)) isolineHue++;
            }
            Assert.Greater(snapLit, 200, $"Expected non-background pixels in outgoing snapshot, saw {snapLit}");
            Assert.Greater(holoCyan, 50, $"Expected 3D hologram cyan pixels in outgoing snapshot, saw {holoCyan}");
            Assert.Greater(isolineHue, 50, $"Expected perspective isoline pixels in outgoing snapshot, saw {isolineHue}");
        }
        finally
        {
            if (blockerSphere != null) UnityEngine.Object.DestroyImmediate(blockerSphere);
            foreach (var q in leakQuads) if (q != null) UnityEngine.Object.DestroyImmediate(q);
            foreach (var m in leakMats) if (m != null) UnityEngine.Object.DestroyImmediate(m);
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
        Assert.IsNull(wipeCanvasObj.transform.Find("IsolineOverlay"),
            "IsolineOverlay must not remain inside MenuWipeCanvas");
        Assert.IsNotNull(manager.Showcase.PerspectiveIsolines);
        Assert.IsNull(manager.Showcase.PerspectiveIsolines.GetComponentInParent<Canvas>());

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

            var brain = showcase.MainCamera.GetComponent<CinemachineBrain>();
            Assert.IsNotNull(brain);
            Assert.IsTrue(showcase.IsActive, "Boot with PendingRun==null must enter showcase");
            Assert.IsFalse(brain.enabled, "CinemachineBrain must be disabled during showcase");
            Assert.IsFalse(manager.GameplayInitialized, "Showcase boot must not initialize gameplay");
            Assert.IsFalse(ActionGameManager.RunLive);
            Assert.AreEqual(DrawAhead.Time(showcase.ShowcaseZone, ActionGameManager.Clock.Lead), VolumeSampling.FlowClock, 1e-3,
                "VolumeSampling.FlowClock must fall back to ZoneRenderer.Zone when manager.Zone == null");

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
            Assert.IsTrue(brain.enabled, "CinemachineBrain must be re-enabled during gameplay");
            Assert.IsTrue(ActionGameManager.RunLive, "StartPreparedGame must set CurrentGalaxy / RunLive");
            Assert.IsTrue(manager.GameplayInitialized, "StartPreparedGame must initialize gameplay lazily");
            Assert.IsNotNull(manager.Zone);
            Assert.AreEqual(1f, ActionGameManager.Clock.Rate);
            Assert.AreEqual(0f, manager.DeathPost.weight);
            Assert.AreEqual(DrawAhead.Time(manager.Zone, ActionGameManager.Clock.Lead), VolumeSampling.FlowClock, 1e-3,
                "VolumeSampling.FlowClock must track live gameplay Zone");

            // Pause-menu guard: enabling/disabling MainMenu while RunLive == true must not touch showcase.
            manager.MainMenu.gameObject.SetActive(true);
            Assert.IsFalse(showcase.IsActive);
            Assert.AreSame(manager.Zone, manager.ZoneRenderer.Zone);
            manager.MainMenu.gameObject.SetActive(false);
            Assert.IsFalse(showcase.IsActive);

            // Die with non-zero DeathPostTransitionTime resets DeathPost.weight to 0f and returns cleanly to showcase.
            manager.DeathPostTransitionTime = 0.25f;
            manager.DeathPost.weight = 0.65f;
            manager.Die(CauseOfDeath.HullDestroyed);
            Assert.IsFalse(ActionGameManager.RunLive);
            Assert.IsNull(manager.Zone);
            Assert.AreSame(showcase.ShowcaseZone, manager.ZoneRenderer.Zone);
            Assert.IsNull(manager.ZoneRenderer.PerspectiveEntity);
            Assert.AreEqual(0f, manager.DeathPost.weight, "Die returning to showcase must reset DeathPost.weight to 0f");
            Assert.IsTrue(showcase.IsActive);
            Assert.IsFalse(brain.enabled);
            Assert.IsNotNull(showcase.ShowcaseZone);

            // Second run starts cleanly even if DeathPost.weight was non-zero, and EndRun returns cleanly to showcase.
            manager.DeathPost.weight = 0.5f;
            manager.StartPreparedGame(PrepareTempRun(2u));
            Assert.AreEqual(0f, manager.DeathPost.weight, "StartPreparedGame must reset DeathPost.weight to 0f");
            Assert.IsTrue(ActionGameManager.RunLive);
            Assert.IsFalse(showcase.IsActive);
            Assert.IsTrue(brain.enabled);

            manager.DeathPost.weight = 0.4f;
            manager.EndRun();
            Assert.IsFalse(ActionGameManager.RunLive);
            Assert.IsNull(manager.Zone);
            Assert.AreEqual(0f, manager.DeathPost.weight, "EndRun returning to showcase must reset DeathPost.weight to 0f");
            Assert.IsTrue(showcase.IsActive);
            Assert.IsFalse(brain.enabled);
            Assert.IsNotNull(showcase.ShowcaseZone);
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
