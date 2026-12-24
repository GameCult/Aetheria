/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Aetheria.Thing;
using Cinemachine;
using CultMath;
using CultMath.UnityBridge;
using GameCult.Caching;
using NUnit.Framework;
using UnityEditor;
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

        // Terminus camera clearance and sun/ship framing across a full 360-degree orbit on the showcase zone.
        var mainCam = showcase.MainCamera;
        var primarySun = zoneRef.PlanetInstances.Values.OfType<Sun>().FirstOrDefault();
        Assert.IsNotNull(primarySun, "Showcase zone must have a primary sun");
        float prevSimScale = showcase.SimTimeScale;
        mainCam.aspect = 16f / 9f;
        showcase.SimTimeScale = 6f;
        try
        {
            double sweptAngle = 0.0;
            var sunPos0 = MenuOrbitPilot.SunPosition(zoneRef);
            var prevRel = heroRef.Position.xz - sunPos0;
            float minClear = float.MaxValue;
            float minSunX = float.MaxValue, maxSunX = float.MinValue;
            float minSunY = float.MaxValue, maxSunY = float.MinValue;
            float minSunEdgeX = float.MaxValue, maxSunEdgeX = float.MinValue;
            float minSunEdgeY = float.MaxValue, maxSunEdgeY = float.MinValue;
            var sunObj = showcase.ZoneRenderer.Planets.Values.OfType<SunObject>().FirstOrDefault();
            var sunRenderer = sunObj != null && sunObj.Body != null ? sunObj.Body.GetComponent<Renderer>() : null;
            float sunWorldRadius = sunRenderer != null ? Mathf.Max(sunRenderer.bounds.extents.x, sunRenderer.bounds.extents.y, sunRenderer.bounds.extents.z) : primarySun.BodyRadius;
            for (int step = 0; step < 2000; step++)
            {
                showcase.StepShowcase(0.1f);
                float lead = ActionGameManager.Clock.Lead;
                var camPos = mainCam.transform.position;
                float wellAtCam = DrawAhead.Height(zoneRef, new CultMath.float2(camPos.x, camPos.z), lead);
                float clear = camPos.y - wellAtCam;
                if (clear < minClear) minClear = clear;
                Assert.GreaterOrEqual(clear, 16f - 1e-3f,
                    $"Terminus camera must clear local well height by >=16u at step {step} (camY={camPos.y:F4}, well={wellAtCam:F4}, clear={clear:F4})");

                var shipWorld = DrawAhead.Position(heroRef, lead).ToUnity();
                var shipVp = mainCam.WorldToViewportPoint(shipWorld);
                Assert.Greater(shipVp.z, 0f, "Hero ship must remain in front of Terminus camera");
                Assert.That(shipVp.x, Is.InRange(0.65f, 0.85f), $"Hero ship X framing drifted at step {step}: {shipVp}");
                Assert.That(shipVp.y, Is.InRange(0.12f, 0.38f), $"Hero ship Y framing drifted at step {step}: {shipVp}");

                var sunXZ = MenuOrbitPilot.SunPosition(zoneRef);
                float sunHeight = DrawAhead.Height(zoneRef, sunXZ, lead);
                var sunCenter = new Vector3(sunXZ.x, sunHeight + primarySun.BodyRadius * 2f, sunXZ.y);
                var sunVp = mainCam.WorldToViewportPoint(sunCenter);
                if (sunVp.x < minSunX) minSunX = sunVp.x;
                if (sunVp.x > maxSunX) maxSunX = sunVp.x;
                if (sunVp.y < minSunY) minSunY = sunVp.y;
                if (sunVp.y > maxSunY) maxSunY = sunVp.y;

                var sunLeftVp = mainCam.WorldToViewportPoint(sunCenter - mainCam.transform.right * sunWorldRadius);
                var sunRightVp = mainCam.WorldToViewportPoint(sunCenter + mainCam.transform.right * sunWorldRadius);
                var sunBotVp = mainCam.WorldToViewportPoint(sunCenter - mainCam.transform.up * sunWorldRadius);
                var sunTopVp = mainCam.WorldToViewportPoint(sunCenter + mainCam.transform.up * sunWorldRadius);
                if (sunLeftVp.x < minSunEdgeX) minSunEdgeX = sunLeftVp.x;
                if (sunRightVp.x > maxSunEdgeX) maxSunEdgeX = sunRightVp.x;
                if (sunBotVp.y < minSunEdgeY) minSunEdgeY = sunBotVp.y;
                if (sunTopVp.y > maxSunEdgeY) maxSunEdgeY = sunTopVp.y;

                Assert.Greater(sunVp.z, 0f, "Primary sun must remain in front of Terminus camera");
                Assert.That(sunVp.x, Is.InRange(0.22f, 0.34f), $"Sun X framing drifted at step {step}: {sunVp}");
                Assert.That(sunVp.y, Is.InRange(0.28f, 0.88f), $"Sun Y framing drifted at step {step}: {sunVp}");
                Assert.Greater(sunLeftVp.x, 0f, $"Sun disc left edge clipped at step {step}: {sunLeftVp}");
                Assert.Less(sunRightVp.x, 1f, $"Sun disc right edge clipped at step {step}: {sunRightVp}");
                Assert.Greater(sunBotVp.y, 0f, $"Sun disc bottom edge clipped at step {step}: {sunBotVp}");
                Assert.Less(sunTopVp.y, 1f, $"Sun disc top edge clipped at step {step}: {sunTopVp}");

                // Ray from camera to sun center must stay cleanly above the gravity funnel floor.
                for (int s = 1; s <= 8; s++)
                {
                    float frac = s / 9f;
                    var samplePos = Vector3.Lerp(camPos, sunCenter, frac);
                    float sampleWell = DrawAhead.Height(zoneRef, new CultMath.float2(samplePos.x, samplePos.z), lead);
                    Assert.Greater(samplePos.y - sampleWell, 0f,
                        $"Sun sightline dipped below gravity floor at step {step}, t={frac:F2}");
                }

                var rel = heroRef.Position.xz - sunXZ;
                float crossVal = prevRel.x * rel.y - prevRel.y * rel.x;
                float dotVal = prevRel.x * rel.x + prevRel.y * rel.y;
                sweptAngle += Math.Abs(Math.Atan2(crossVal, dotVal));
                prevRel = rel;
                if (sweptAngle >= 2.0 * Math.PI) break;
            }
            Assert.GreaterOrEqual(sweptAngle, 2.0 * Math.PI,
                $"Expected 360-degree Terminus orbit sweep, only swept {sweptAngle * Mathf.Rad2Deg:F1} deg");
        }
        finally
        {
            showcase.SimTimeScale = prevSimScale;
            mainCam.ResetAspect();
        }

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

            var zone = showcase.ShowcaseZone;
            int belts = zone.AsteroidBelts.Count;
            int suns = 0, gasGiants = 0, rocky = 0;
            foreach (var p in zone.PlanetInstances.Values)
            {
                if (p is Sun) suns++;
                else if (p is GasGiant) gasGiants++;
                else rocky++;
            }
            int stations = 0, ships = 0;
            foreach (var e in zone.Entities)
            {
                if (e is OrbitalEntity) stations++;
                else if (e is Ship) ships++;
            }
            Assert.AreEqual(1, suns, "Showcase must have exactly one sun");
            Assert.Greater(gasGiants, 0, "Showcase needs a gas giant");
            Assert.Greater(rocky, 0, "Showcase needs rocky planets");
            Assert.Greater(belts, 0, "Showcase needs an asteroid belt");
            Assert.Greater(stations, 0, "Showcase needs a station");
            Assert.GreaterOrEqual(ships, 2, "Showcase needs multiple ships");

            const float maxShowcaseClusterDist = 1800f;
            var primarySun = zone.PlanetInstances.Values.OfType<Sun>().First();
            var primarySunPos = zone.GetOrbitPosition(primarySun.BodyData.Orbit.Key);
            foreach (var p in zone.PlanetInstances.Values)
            {
                float dist = length(zone.GetOrbitPosition(p.BodyData.Orbit.Key) - primarySunPos);
                Assert.LessOrEqual(dist, maxShowcaseClusterDist,
                    $"Showcase planet '{p.BodyData.Name}' at {dist:F1}u exceeds {maxShowcaseClusterDist:F0}u off-stage prune cutoff");
            }
            foreach (var beltKey in zone.AsteroidBelts.Keys)
            {
                var beltData = zone.Planets[beltKey];
                float dist = length(zone.GetOrbitPosition(beltData.Orbit.Key) - primarySunPos);
                Assert.LessOrEqual(dist, maxShowcaseClusterDist,
                    $"Showcase asteroid belt '{beltData.Name}' at {dist:F1}u exceeds {maxShowcaseClusterDist:F0}u off-stage prune cutoff");
            }
            foreach (var e in zone.Entities)
            {
                float dist = e is OrbitalEntity orbital
                    ? length(zone.GetOrbitPosition(orbital.OrbitData) - primarySunPos)
                    : length(e.Position.xz - primarySunPos);
                Assert.LessOrEqual(dist, maxShowcaseClusterDist,
                    $"Showcase entity {e.GetType().Name} '{e.Name}' at {dist:F1}u exceeds {maxShowcaseClusterDist:F0}u off-stage prune cutoff");
            }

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

            // 4) Negative check for opaque-shader-leaks: VFX/UI shaders and Invisible.mat placed at strategic focus (horizonFade == 1)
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

            var invisibleMat = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Invisible.mat");
            Assert.IsNotNull(invisibleMat, "Expected Assets/Materials/Invisible.mat");
            Assert.AreEqual("Transparent", invisibleMat.GetTag("RenderType", false),
                "Invisible.mat must carry RenderType=Transparent so MenuHologram3D replacement skips it");
            {
                var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
                q.layer = 0;
                q.transform.SetPositionAndRotation(cam.transform.position + cam.transform.forward * focusDist, cam.transform.rotation);
                q.transform.localScale = Vector3.one * 400f;
                q.GetComponent<MeshRenderer>().sharedMaterial = invisibleMat;
                cam.Render();
                int invLit = CountLit(ReadPixelsFromRt(rt), cam.backgroundColor);
                UnityEngine.Object.DestroyImmediate(q);
                Assert.AreEqual(0, invLit, $"Invisible.mat leaked into MenuHologram3D replacement pass (lit={invLit})");
            }

            // 4b) Strategic horizon-fade clip & farClipPlane tightening:
            // Opaque geometry outside _FadeParams.w (fadeEnd) and sub-1% faint edge (< 0.01 horizonFade) must emit 0 lit pixels
            // and write 0 depth in HoloDepthPrepass.
            Assert.AreEqual(2.6f * viewRadius, cam.farClipPlane, 1e-2f,
                "StrategicCamera.farClipPlane must match 2.6 * StrategicViewRadius()");
            SetAllVisible(false);
            var sunPos2 = MenuOrbitPilot.SunPosition(showcase.ShowcaseZone);
            var fadeParams = Shader.GetGlobalVector("_FadeParams");
            float fadeStart = fadeParams.z;
            float fadeEnd = fadeParams.w;
            Assert.Greater(fadeEnd, fadeStart, "Expected valid _FadeParams fade range");

            var savedHoloTint2 = showcase.HoloTint;
            var savedCoreFill2 = showcase.CoreFill;
            var savedScanDepth2 = showcase.ScanlineDepth;
            Shader.SetGlobalColor("_HoloTint", new Color(0f, 1f, 0f, 1f));
            Shader.SetGlobalFloat("_CoreFill", 1f);
            Shader.SetGlobalFloat("_ScanlineDepth", 0f);

            var camFwdXZ = new Vector3(cam.transform.forward.x, 0f, cam.transform.forward.z).normalized;
            Vector3 PlaceAtExactFadeDist(float distFromSunXZ)
            {
                var pXZ = new Vector3(sunPos2.x, 0f, sunPos2.y) + camFwdXZ * distFromSunXZ;
                float t = Vector3.Dot(pXZ - cam.transform.position, cam.transform.forward);
                return new Vector3(pXZ.x, cam.transform.position.y + cam.transform.forward.y * t, pXZ.z);
            }

            var farSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            farSphere.layer = 0;
            farSphere.transform.position = PlaceAtExactFadeDist(fadeEnd + 80f);
            farSphere.transform.localScale = Vector3.one * 80f; // radius 40 -> nearest XZ point is fadeEnd + 40
            cam.Render();
            int farLit = CountLit(ReadPixelsFromRt(rt), cam.backgroundColor);
            UnityEngine.Object.DestroyImmediate(farSphere);
            Assert.AreEqual(0, farLit, $"Opaque sphere beyond _FadeParams.w must emit 0 lit pixels, saw {farLit}");

            // Faint edge below 0.01 horizonFade (1 - smoothstep(0.980) = 0.00117 < 0.01) must also clip.
            // Use HDR _HoloTint=(0,50000,0,1) so removing clip(horizonFade - 1e-2h) yields blended green > 0.05 >> 1e-5.
            float faintRadius = Mathf.Clamp(0.015f * (fadeEnd - fadeStart), 5f, 16f);
            var faintSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            faintSphere.layer = 0;
            faintSphere.transform.position = PlaceAtExactFadeDist(Mathf.Lerp(fadeStart, fadeEnd, 0.980f));
            faintSphere.transform.localScale = Vector3.one * (2f * faintRadius);
            var faintVp = cam.WorldToViewportPoint(faintSphere.transform.position);
            Assert.That(faintVp.x, Is.InRange(0.1f, 0.9f), $"faintSphere must project inside viewport: {faintVp}");
            Assert.That(faintVp.y, Is.InRange(0.1f, 0.9f), $"faintSphere must project inside viewport: {faintVp}");
            Assert.That(faintVp.z, Is.InRange(cam.nearClipPlane + 10f, cam.farClipPlane - 10f), $"faintSphere must stay inside clip planes: {faintVp}");
            Shader.SetGlobalColor("_HoloTint", new Color(0f, 50000f, 0f, 1f));
            cam.Render();
            var faintPixels = ReadPixelsFromRt(rt);
            int faintLit = CountLit(faintPixels, cam.backgroundColor);
            Color faintBg = QualitySettings.activeColorSpace == ColorSpace.Linear ? cam.backgroundColor.linear : cam.backgroundColor;
            float maxFaintDiff = 0f;
            foreach (var px in faintPixels)
            {
                float d = Mathf.Abs(px.r - faintBg.r) + Mathf.Abs(px.g - faintBg.g) + Mathf.Abs(px.b - faintBg.b);
                if (d > maxFaintDiff) maxFaintDiff = d;
            }
            Shader.SetGlobalColor("_HoloTint", new Color(0f, 1f, 0f, 1f));
            UnityEngine.Object.DestroyImmediate(faintSphere);
            Assert.AreEqual(0, faintLit, $"Faint edge geometry below 0.01 horizonFade must clip, saw {faintLit} (maxDiff={maxFaintDiff:G4})");
            Assert.Less(maxFaintDiff, 1e-5f, $"Faint edge geometry below 0.01 horizonFade must emit zero color, saw maxDiff={maxFaintDiff:G4}");

            // Zero depth writes: place green sphere at horizonFade == 1 directly behind farSphere; it must remain unoccluded.
            farSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            farSphere.layer = 0;
            farSphere.transform.position = cam.transform.position + cam.transform.forward * focusDist;
            farSphere.transform.localScale = Vector3.one * 80f; // radius 40
            var behindSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            behindSphere.layer = 0;
            behindSphere.transform.position = cam.transform.position + cam.transform.forward * (focusDist + 240f);
            behindSphere.transform.localScale = Vector3.one * 240f; // radius 120
            var behindXZ = new Vector2(behindSphere.transform.position.x, behindSphere.transform.position.z);
            Shader.SetGlobalVector("_FadeParams", new Vector4(behindXZ.x, behindXZ.y, 140f, 160f));
            // Nearest XZ point of farSphere (radius 40) to behindXZ must lie outside fadeEnd=160 while behindSphere (radius 120) stays inside fadeStart=140.
            float farFromCenter = Vector2.Distance(new Vector2(farSphere.transform.position.x, farSphere.transform.position.z), behindXZ) - 40f;
            Assert.Greater(farFromCenter, 175f, $"Test geometry setup: farSphere must lie outside temporary fadeEnd (nearest dist={farFromCenter:F1})");
            cam.Render();
            var depthTestPixels = ReadPixelsFromRt(rt);
            Color depthCenter = depthTestPixels[(rt.height / 2) * rt.width + (rt.width / 2)];
            Assert.Greater(depthCenter.g, 0.65f,
                $"Beyond-fadeEnd sphere in front must write 0 depth so behind sphere renders unoccluded, got {depthCenter}");

            UnityEngine.Object.DestroyImmediate(farSphere);
            UnityEngine.Object.DestroyImmediate(behindSphere);
            Shader.SetGlobalColor("_HoloTint", savedHoloTint2);
            Shader.SetGlobalFloat("_CoreFill", savedCoreFill2);
            Shader.SetGlobalFloat("_ScanlineDepth", savedScanDepth2);
            showcase.StepShowcase(0f); // restores _FadeParams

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
    public void IsolineGlowAndDashContinuity()
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            Assert.Ignore("Requires GPU device (-nographics omitted)");

        Assert.AreEqual(40, System.Runtime.InteropServices.Marshal.SizeOf<IsolineExtractor.IsoSegment>(),
            "IsoSegment must be 40 bytes (10 words) after dropping sA/sB");

        var extract = AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/IsolineExtract.compute");
        var render = AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/IsolineRender.compute");
        var settings = AssetDatabase.LoadAssetAtPath<GameSettings>("Assets/Resources/Settings.asset");
        Assert.IsNotNull(extract, "Expected IsolineExtract.compute");
        Assert.IsNotNull(render, "Expected IsolineRender.compute");
        Assert.IsNotNull(settings, "Expected Settings.asset");

        var capturedLogs = new List<(LogType type, string message)>();
        Application.LogCallback onLog = (cond, stack, type) => capturedLogs.Add((type, cond));
        Application.logMessageReceived += onLog;

        const int Size = 256;
        RenderTexture colorRt = null, rawContourRt = null, rawRayRt = null;
        Texture2D readTex = null;
        ComputeBuffer wellsBuffer = null;
        GameObject camObj = null;
        IsolineRenderer isoRenderer = null;

        try
        {
            colorRt = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBHalf) { enableRandomWrite = true };
            colorRt.Create();
            rawContourRt = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBFloat) { enableRandomWrite = true };
            rawContourRt.Create();
            rawRayRt = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBFloat) { enableRandomWrite = true };
            rawRayRt.Create();
            readTex = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false);

            Color[] ReadRt(RenderTexture src)
            {
                RenderTexture.active = src;
                readTex.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                readTex.Apply();
                RenderTexture.active = null;
                return readTex.GetPixels();
            }

            camObj = new GameObject("IsolineTestCam");
            var cam = camObj.AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = 300f;
            cam.aspect = 1f;
            cam.nearClipPlane = 1f;
            cam.farClipPlane = 1000f;
            cam.transform.SetPositionAndRotation(new Vector3(0f, 500f, 0f), Quaternion.Euler(90f, 0f, 0f));

            var viewProj = GL.GetGPUProjectionMatrix(cam.projectionMatrix, true) * cam.worldToCameraMatrix;
            var look = settings.MapIsolines.Look;
            var levels = new IsolineExtractor.IsolineLevels(0f, 150f, 1e-3f);
            IsolineView.GridPerspective(Vector2.zero, 300f, 64, out var origin, out var perTexel, out var grid);

            wellsBuffer = new ComputeBuffer(1, System.Runtime.InteropServices.Marshal.SizeOf<GravityLowering.TermRecord>());
            var well = new GravityLowering.TermRecord
            {
                Position = Vector2.zero,
                Strength = 40f,
                Softening = 25f,
                Inner = 0f,
                Outer = float.PositiveInfinity,
                Reference = 40f * 0.5f * Mathf.Log(1000f * 1000f + 625f)
            };
            wellsBuffer.SetData(new[] { well });
            var terms = new GravityLowering.GravityTerms(wellsBuffer, 1, 1f);

            isoRenderer = new IsolineRenderer(extract, render, 131072, 1048576);
            var cmd = new CommandBuffer { name = "IsolineGlowAndDashTest" };
            isoRenderer.Record(cmd, terms, origin, perTexel, grid, levels, viewProj, colorRt, look, 0f);
            isoRenderer.Draw(cmd, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, levels, viewProj, rawContourRt, look, 0f, raw: true, rawFamily: 0);
            isoRenderer.Draw(cmd, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, levels, viewProj, rawRayRt, look, 0f, raw: true, rawFamily: 1);
            Graphics.ExecuteCommandBuffer(cmd);
            cmd.Release();

            var colorPx = ReadRt(colorRt);
            var rawContourPx = ReadRt(rawContourRt);
            var rawRayPx = ReadRt(rawRayRt);

            float maxHaloAlpha = 0f;
            float maxCoreAlpha = 0f;
            int haloChecked = 0;
            int haloLit = 0;
            int coreChecked = 0;

            for (int i = 0; i < colorPx.Length; i++)
            {
                float hC = rawContourPx[i].g;
                float hR = rawRayPx[i].g;
                float a = colorPx[i].a;
                if (hC <= 0.35f)
                {
                    coreChecked++;
                    if (a > maxCoreAlpha) maxCoreAlpha = a;
                }
                if (hC >= 2.5f && hC < 1e8f && hR >= 2.5f)
                {
                    haloChecked++;
                    if (a > 0.05f) haloLit++;
                    if (a > maxHaloAlpha) maxHaloAlpha = a;
                    Assert.LessOrEqual(a, 0.501f,
                        $"Halo-only pixel at hC={hC:F2}, hR={hR:F2} exceeded 0.5 cap (alpha={a:F4})");
                }
            }

            Assert.Greater(coreChecked, 100, "Expected steep-well contour core pixels");
            Assert.Greater(maxCoreAlpha, 0.80f, $"Core stroke must stand proud above 0.5 halo (maxCoreAlpha={maxCoreAlpha:F4})");
            Assert.Greater(haloChecked, 100, "Expected halo-only pixels around contours");
            Assert.Greater(haloLit, 20, "Expected visible halo pixels (>0.05 alpha) to verify 0..0.5 cap");
            Assert.LessOrEqual(maxHaloAlpha, 0.501f, $"Max halo alpha must stay <= 0.501, saw {maxHaloAlpha:F4}");

            // Calm crowded contour check: low-slope dense contours must still keep every core brighter than the crowded 0..0.5 halo.
            cam.orthographicSize = 180f;
            var calmViewProj = GL.GetGPUProjectionMatrix(cam.projectionMatrix, true) * cam.worldToCameraMatrix;
            IsolineView.GridPerspective(Vector2.zero, 180f, 128, out var calmOrigin, out var calmPerTexel, out var calmGrid);
            var calmWell = new GravityLowering.TermRecord
            {
                Position = Vector2.zero,
                Strength = 10f,
                Softening = 60f,
                Inner = 0f,
                Outer = float.PositiveInfinity,
                Reference = 10f * 0.5f * Mathf.Log(1000f * 1000f + 3600f)
            };
            wellsBuffer.SetData(new[] { calmWell });
            var calmLevels = new IsolineExtractor.IsolineLevels(15f, 12f, 1e-3f, contourCount: 61, rayCount: 12);
            var calmCmd = new CommandBuffer { name = "IsolineCalmCrowdedTest" };
            isoRenderer.Record(calmCmd, terms, calmOrigin, calmPerTexel, calmGrid, calmLevels, calmViewProj, colorRt, look, 0f);
            isoRenderer.Draw(calmCmd, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, calmLevels, calmViewProj, rawContourRt, look, 0f, raw: true, rawFamily: 0);
            isoRenderer.Draw(calmCmd, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, calmLevels, calmViewProj, rawRayRt, look, 0f, raw: true, rawFamily: 1);
            Graphics.ExecuteCommandBuffer(calmCmd);
            calmCmd.Release();

            var calmColorPx = ReadRt(colorRt);
            var calmRawC = ReadRt(rawContourRt);
            var calmRawR = ReadRt(rawRayRt);
            int calmCoreChecked = 0, calmHaloChecked = 0;
            float minCalmCoreAlpha = float.MaxValue, maxCalmHaloAlpha = 0f;
            float minCalmCoreBlue = float.MaxValue, maxCalmHaloBlue = 0f;
            for (int i = 0; i < calmColorPx.Length; i++)
            {
                float dC = calmRawC[i].r;
                float hC = calmRawC[i].g;
                float hR = calmRawR[i].g;
                float a = calmColorPx[i].a;
                float bToned = calmColorPx[i].b * a;
                if (dC >= 3.5f && hC <= 0.35f)
                {
                    calmCoreChecked++;
                    if (a < minCalmCoreAlpha) minCalmCoreAlpha = a;
                    if (bToned < minCalmCoreBlue) minCalmCoreBlue = bToned;
                }
                if (dC >= 1.0f && hC >= 2.5f && hC < 1e8f && hR >= 2.5f)
                {
                    calmHaloChecked++;
                    if (a > maxCalmHaloAlpha) maxCalmHaloAlpha = a;
                    if (bToned > maxCalmHaloBlue) maxCalmHaloBlue = bToned;
                    Assert.LessOrEqual(a, 0.501f, $"Calm crowded halo pixel exceeded 0.5 cap (alpha={a:F4})");
                }
            }
            Assert.Greater(calmCoreChecked, 50, "Expected calm crowded core pixels (dC >= 3.5, hC <= 0.35)");
            Assert.Greater(calmHaloChecked, 20, "Expected calm crowded halo pixels (dC >= 1.0, hC >= 2.5)");
            Assert.Greater(minCalmCoreAlpha, 0.501f,
                $"Calm crowded core alpha ({minCalmCoreAlpha:F4}) must exceed 0.5 halo cap");
            Assert.Greater(minCalmCoreAlpha, maxCalmHaloAlpha,
                $"Calm crowded core alpha ({minCalmCoreAlpha:F4}) must strictly exceed crowded halo ({maxCalmHaloAlpha:F4})");
            Assert.Greater(minCalmCoreBlue, maxCalmHaloBlue,
                $"Calm crowded core blue ({minCalmCoreBlue:F4}) must strictly exceed crowded halo ({maxCalmHaloBlue:F4})");

            // Restore single steep well and verify _Time > 0 downhill ray dash motion (dt = 0.25 / Speed).
            cam.orthographicSize = 300f;
            wellsBuffer.SetData(new[] { well });
            float dashQuarterDt = 0.25f / look.Ray.Speed;
            var timeCmd = new CommandBuffer { name = "IsolineDashTimeTest" };
            isoRenderer.Record(timeCmd, terms, origin, perTexel, grid, levels, viewProj, colorRt, look, dashQuarterDt);
            Graphics.ExecuteCommandBuffer(timeCmd);
            timeCmd.Release();
            var colorPxDt = ReadRt(colorRt);

            float period = look.Ray.Period;
            Assert.Greater(period, 0f);
            int onToOffCount = 0, offToOnCount = 0;
            double onToOffSum = 0.0, offToOnSum = 0.0;
            for (int i = 0; i < colorPx.Length; i++)
            {
                float hC = rawContourPx[i].g;
                float hR = rawRayPx[i].g;
                float s = rawRayPx[i].b;
                if (hR <= 0.45f && hC >= 2.5f && s < -10f && s > -360f)
                {
                    float phi0 = s / period;
                    float frac0 = phi0 - Mathf.Floor(phi0);
                    float dLum = colorPxDt[i].a - colorPx[i].a;
                    if (frac0 >= 0.30f && frac0 <= 0.45f)
                    {
                        onToOffCount++;
                        onToOffSum += dLum;
                    }
                    else if (frac0 >= 0.80f && frac0 <= 0.95f)
                    {
                        offToOnCount++;
                        offToOnSum += dLum;
                    }
                }
            }
            Assert.Greater(onToOffCount, 20, "Expected ray core pixels in [0.30, 0.45] phase window");
            Assert.Greater(offToOnCount, 20, "Expected ray core pixels in [0.80, 0.95] phase window");
            float meanOnToOff = (float)(onToOffSum / onToOffCount);
            float meanOffToOn = (float)(offToOnSum / offToOnCount);
            Assert.Less(meanOnToOff, -0.15f,
                $"Downhill dash advance (_Time={dashQuarterDt:F3}) must turn [0.30,0.45] ON dashes OFF (mean dAlpha={meanOnToOff:F4})");
            Assert.Greater(meanOffToOn, 0.15f,
                $"Downhill dash advance (_Time={dashQuarterDt:F3}) must turn [0.80,0.95] OFF gaps ON (mean dAlpha={meanOffToOn:F4})");

            // Moving-well ray dash phase continuity across sample-grid cell boundaries (step = 0.5u across 9.375u cell).
            Color[] prevRawRay = rawRayPx;
            float maxDeltaPhase = 0f;
            int comparedPixels = 0;

            for (int step = 1; step <= 20; step++)
            {
                well.Position = new Vector2(step * 0.5f, 0f);
                wellsBuffer.SetData(new[] { well });
                var moveCmd = new CommandBuffer { name = "IsolineMoveStep" };
                isoRenderer.Extractor.Extract(moveCmd, terms, origin, perTexel, grid, levels);
                isoRenderer.Draw(moveCmd, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, levels, viewProj, rawRayRt, look, 0f, raw: true, rawFamily: 1);
                Graphics.ExecuteCommandBuffer(moveCmd);
                moveCmd.Release();

                var curRawRay = ReadRt(rawRayRt);
                for (int i = 0; i < curRawRay.Length; i++)
                {
                    float h0 = prevRawRay[i].g;
                    float h1 = curRawRay[i].g;
                    if (h0 < 1.2f && h1 < 1.2f)
                    {
                        Assert.AreEqual(-1f, curRawRay[i].a, 1e-3f, "Ray dir must be -1 (toward greater depth)");
                        float dPhase = (curRawRay[i].b - prevRawRay[i].b) / period;
                        float wrapped = Mathf.Abs(dPhase - Mathf.Round(dPhase));
                        if (wrapped > maxDeltaPhase) maxDeltaPhase = wrapped;
                        comparedPixels++;
                        Assert.Less(wrapped, 0.05f,
                            $"Ray dash phase jumped at step {step} pixel {i}: prevS={prevRawRay[i].b:F2}, curS={curRawRay[i].b:F2}, dPhase={wrapped:F4}");
                    }
                }
                prevRawRay = curRawRay;
            }

            Assert.Greater(comparedPixels, 200, "Expected ray pixels tracked across moving well steps");
            Assert.Less(maxDeltaPhase, 0.05f, $"Max ray dash phase delta across 0.5u well shifts must be < 0.05 period (saw {maxDeltaPhase:F4})");

            // Two-well moving saddle/pair shift: verify smooth ray phase continuity across shifting saddle topology.
            using (var pairBuffer = new ComputeBuffer(2, System.Runtime.InteropServices.Marshal.SizeOf<GravityLowering.TermRecord>()))
            {
                float pairRef = 20f * 0.5f * Mathf.Log(1000f * 1000f + 900f);
                var wellA = new GravityLowering.TermRecord
                {
                    Position = new Vector2(-70f, 0f),
                    Strength = 20f,
                    Softening = 30f,
                    Inner = 0f,
                    Outer = float.PositiveInfinity,
                    Reference = pairRef
                };
                var wellB = new GravityLowering.TermRecord
                {
                    Position = new Vector2(70f, 0f),
                    Strength = 20f,
                    Softening = 30f,
                    Inner = 0f,
                    Outer = float.PositiveInfinity,
                    Reference = pairRef
                };
                var pairTerms = new GravityLowering.GravityTerms(pairBuffer, 2, 1f);
                pairBuffer.SetData(new[] { wellA, wellB });
                var pairInitCmd = new CommandBuffer { name = "IsolinePairInit" };
                isoRenderer.Extractor.Extract(pairInitCmd, pairTerms, origin, perTexel, grid, levels);
                isoRenderer.Draw(pairInitCmd, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, levels, viewProj, rawRayRt, look, 0f, raw: true, rawFamily: 1);
                Graphics.ExecuteCommandBuffer(pairInitCmd);
                pairInitCmd.Release();

                var prevPairRaw = ReadRt(rawRayRt);
                float maxPairDelta = 0f;
                int pairCompared = 0;
                for (int step = 1; step <= 20; step++)
                {
                    wellB.Position = new Vector2(70f + step * 0.5f, 0f);
                    pairBuffer.SetData(new[] { wellA, wellB });
                    var pairCmd = new CommandBuffer { name = "IsolinePairMove" };
                    isoRenderer.Extractor.Extract(pairCmd, pairTerms, origin, perTexel, grid, levels);
                    isoRenderer.Draw(pairCmd, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, levels, viewProj, rawRayRt, look, 0f, raw: true, rawFamily: 1);
                    Graphics.ExecuteCommandBuffer(pairCmd);
                    pairCmd.Release();

                    var curPairRaw = ReadRt(rawRayRt);
                    for (int i = 0; i < curPairRaw.Length; i++)
                    {
                        if (prevPairRaw[i].g < 1.2f && curPairRaw[i].g < 1.2f)
                        {
                            Assert.AreEqual(-1f, curPairRaw[i].a, 1e-3f, "Two-well ray dir must be -1");
                            float dPhase = (curPairRaw[i].b - prevPairRaw[i].b) / period;
                            float wrapped = Mathf.Abs(dPhase - Mathf.Round(dPhase));
                            if (wrapped > maxPairDelta) maxPairDelta = wrapped;
                            pairCompared++;
                            Assert.Less(wrapped, 0.05f,
                                $"Two-well saddle shift jumped at step {step} pixel {i}: prevS={prevPairRaw[i].b:F2}, curS={curPairRaw[i].b:F2}, dPhase={wrapped:F4}");
                        }
                    }
                    prevPairRaw = curPairRaw;
                }
                Assert.Greater(pairCompared, 200, "Expected two-well ray pixels tracked across saddle shift");
                Assert.Less(maxPairDelta, 0.05f, $"Two-well max phase delta must be < 0.05 period (saw {maxPairDelta:F4})");
            }

            // Perspective camera check (wA != wB): verify perspective dsdp / dtauDu and downhill dash advance.
            cam.orthographic = false;
            cam.fieldOfView = 50f;
            cam.transform.SetPositionAndRotation(new Vector3(0f, 220f, -240f), Quaternion.LookRotation(new Vector3(0f, -220f, 240f), Vector3.up));
            var perspViewProj = GL.GetGPUProjectionMatrix(cam.projectionMatrix, true) * cam.worldToCameraMatrix;
            well.Position = Vector2.zero;
            wellsBuffer.SetData(new[] { well });
            var perspCmd0 = new CommandBuffer { name = "IsolinePersp0" };
            isoRenderer.Record(perspCmd0, terms, origin, perTexel, grid, levels, perspViewProj, colorRt, look, 0f);
            isoRenderer.Draw(perspCmd0, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, levels, perspViewProj, rawContourRt, look, 0f, raw: true, rawFamily: 0);
            isoRenderer.Draw(perspCmd0, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, levels, perspViewProj, rawRayRt, look, 0f, raw: true, rawFamily: 1);
            Graphics.ExecuteCommandBuffer(perspCmd0);
            perspCmd0.Release();
            var perspColor0 = ReadRt(colorRt);
            var perspRawC = ReadRt(rawContourRt);
            var perspRawR0 = ReadRt(rawRayRt);

            var perspCmdDt = new CommandBuffer { name = "IsolinePerspDt" };
            isoRenderer.Draw(perspCmdDt, isoRenderer.Extractor.Segments, isoRenderer.Extractor.Count, levels, perspViewProj, colorRt, look, dashQuarterDt, raw: false);
            Graphics.ExecuteCommandBuffer(perspCmdDt);
            perspCmdDt.Release();
            var perspColorDt = ReadRt(colorRt);

            int perspOnToOff = 0, perspOffToOn = 0;
            double perspOnToOffSum = 0.0, perspOffToOnSum = 0.0;
            for (int i = 0; i < perspColor0.Length; i++)
            {
                float hC = perspRawC[i].g;
                float hR = perspRawR0[i].g;
                float s = perspRawR0[i].b;
                if (hR <= 0.45f && hC >= 2.5f && s < -10f && s > -360f)
                {
                    float phi0 = s / period;
                    float frac0 = phi0 - Mathf.Floor(phi0);
                    float dLum = perspColorDt[i].a - perspColor0[i].a;
                    if (frac0 >= 0.30f && frac0 <= 0.45f) { perspOnToOff++; perspOnToOffSum += dLum; }
                    else if (frac0 >= 0.80f && frac0 <= 0.95f) { perspOffToOn++; perspOffToOnSum += dLum; }
                }
            }
            Assert.Greater(perspOnToOff, 10, "Expected perspective ray pixels in [0.30, 0.45]");
            Assert.Greater(perspOffToOn, 10, "Expected perspective ray pixels in [0.80, 0.95]");
            Assert.Less((float)(perspOnToOffSum / perspOnToOff), -0.10f, "Perspective ray dashes must turn OFF downhill");
            Assert.Greater((float)(perspOffToOnSum / perspOffToOn), 0.10f, "Perspective ray gaps must turn ON downhill");
        }
        finally
        {
            isoRenderer?.Release();
            wellsBuffer?.Release();
            if (camObj != null) UnityEngine.Object.DestroyImmediate(camObj);
            RenderTexture.active = null;
            if (readTex != null) UnityEngine.Object.DestroyImmediate(readTex);
            if (colorRt != null) { colorRt.Release(); UnityEngine.Object.DestroyImmediate(colorRt); }
            if (rawContourRt != null) { rawContourRt.Release(); UnityEngine.Object.DestroyImmediate(rawContourRt); }
            if (rawRayRt != null) { rawRayRt.Release(); UnityEngine.Object.DestroyImmediate(rawRayRt); }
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
