/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.IO;
using System.Text.RegularExpressions;
using CultMath;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using static CultMath.math;

public class MenuDioramaRulesTests
{
    private const string Wormhole1Guid = "4a77c480b4bb2a148954bd57dfe91d0b";

    [Test]
    public void EvaluateWipe_FromRightAndFromLeft_MatchesPanelExponentAndClamps()
    {
        const float exp = 2f;
        foreach (float t in new[] { 0.1f, 0.25f, 0.5f, 0.75f, 0.9f })
        {
            float expectedEdge = pow(1f - t, exp);
            var right = MenuDioramaRules.EvaluateWipe(t, exp, fromRight: true);
            Assert.AreEqual(0f, right.AnchorMinX, 1e-5f);
            Assert.AreEqual(expectedEdge, right.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, right.UvX, 1e-5f);
            Assert.AreEqual(expectedEdge, right.UvWidth, 1e-5f);
            Assert.AreEqual(right.AnchorSpan, right.UvWidth, 1e-5f);

            var left = MenuDioramaRules.EvaluateWipe(t, exp, fromRight: false);
            Assert.AreEqual(1f - expectedEdge, left.AnchorMinX, 1e-5f);
            Assert.AreEqual(1f, left.AnchorMaxX, 1e-5f);
            Assert.AreEqual(1f - expectedEdge, left.UvX, 1e-5f);
            Assert.AreEqual(expectedEdge, left.UvWidth, 1e-5f);
            Assert.AreEqual(left.AnchorSpan, left.UvWidth, 1e-5f);
        }

        foreach (float t in new[] { -0.5f, 0f })
        {
            var r = MenuDioramaRules.EvaluateWipe(t, exp, true);
            Assert.AreEqual(0f, r.AnchorMinX, 1e-5f);
            Assert.AreEqual(1f, r.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, r.UvX, 1e-5f);
            Assert.AreEqual(1f, r.UvWidth, 1e-5f);

            var l = MenuDioramaRules.EvaluateWipe(t, exp, false);
            Assert.AreEqual(0f, l.AnchorMinX, 1e-5f);
            Assert.AreEqual(1f, l.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, l.UvX, 1e-5f);
            Assert.AreEqual(1f, l.UvWidth, 1e-5f);
        }

        foreach (float t in new[] { 1f, 1.5f })
        {
            var r = MenuDioramaRules.EvaluateWipe(t, exp, true);
            Assert.AreEqual(0f, r.AnchorMinX, 1e-5f);
            Assert.AreEqual(0f, r.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, r.UvWidth, 1e-5f);

            var l = MenuDioramaRules.EvaluateWipe(t, exp, false);
            Assert.AreEqual(1f, l.AnchorMinX, 1e-5f);
            Assert.AreEqual(1f, l.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, l.UvWidth, 1e-5f);
        }
    }

    [Test]
    public void ModeForScenarioId_MapsProfitsRisingAndDefaultsTerminus()
    {
        Assert.AreEqual(MenuDioramaMode.ProfitsRising, MenuDioramaRules.ModeForScenarioId("profits-rising"));
        Assert.AreEqual(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId("demo-terminus"));
        Assert.AreEqual(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId(null));
        Assert.AreEqual(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId(string.Empty));
        Assert.AreEqual(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId("unknown"));
    }

    [Test]
    public void ResolveShip_SelectsTutorialOrNibuFromProgressionHook()
    {
        Assert.AreEqual(MenuShipKind.Tutorial, MenuDioramaRules.ResolveShip(false));
        Assert.AreEqual(MenuShipKind.Nibu, MenuDioramaRules.ResolveShip(true));
    }

    [Test]
    public void ComputeTerminusRig_FramesAndFitsClipPlanesAcrossFullOrbit()
    {
        const float fov = 35f;
        const float aspect = 16f / 9f;
        const float near = 1f;
        const float far = 1024f;
        const float sunRadius = 12f;
        const float shipRadius = 8.5f;
        float tanHalfY = tan(radians(fov * 0.5f));
        float tanHalfX = tanHalfY * aspect;

        for (int i = 0; i < 36; i++)
        {
            float angle = i * (2f * PI / 36f);
            var pose = MenuDioramaRules.ComputeTerminusRig(angle, fov, aspect, near, far, sunRadius, shipRadius);

            var velocityDir = float3(-sin(angle), 0f, cos(angle));
            float forwardDot = dot(normalize(pose.ShipForward), velocityDir);
            Assert.Greater(forwardDot, 0.999f, $"angle={angle}: dot={forwardDot}");

            MenuDioramaRules.ProjectViewport(pose.ShipPosition, in pose, fov, aspect, out float shipVx, out float shipVy, out float shipZ);
            Assert.Greater(shipVx, 0.66f, $"angle={angle}");
            Assert.Less(shipVx, 0.78f, $"angle={angle}");
            Assert.Greater(shipVy, 0.22f, $"angle={angle}");
            Assert.Less(shipVy, 0.34f, $"angle={angle}");
            Assert.Greater(shipZ, near + shipRadius, $"angle={angle}");
            Assert.Less(shipZ, far - shipRadius, $"angle={angle}");

            foreach (var offset in new[]
            {
                pose.CameraRight * shipRadius,
                -pose.CameraRight * shipRadius,
                pose.ShipForward * shipRadius,
                -pose.ShipForward * shipRadius
            })
            {
                MenuDioramaRules.ProjectViewport(pose.ShipPosition + offset, in pose, fov, aspect, out float ex, out _, out _);
                Assert.GreaterOrEqual(ex, 0.52f, $"angle={angle}: ship bound vx={ex}");
                Assert.LessOrEqual(ex, 0.92f, $"angle={angle}: ship bound vx={ex}");
            }

            MenuDioramaRules.ProjectViewport(pose.SunPosition, in pose, fov, aspect, out float sunVx, out float sunVy, out float sunZ);
            Assert.GreaterOrEqual(sunVx, 0.38f, $"angle={angle}");
            Assert.LessOrEqual(sunVx, 0.46f, $"angle={angle}");
            Assert.GreaterOrEqual(sunVy, 0.45f, $"angle={angle}");
            Assert.LessOrEqual(sunVy, 0.54f, $"angle={angle}");
            Assert.Greater(sunZ, near + sunRadius, $"angle={angle}");
            Assert.Less(sunZ, far - sunRadius, $"angle={angle}");

            float sunLeftEdge = sunVx - sunRadius / (2f * sunZ * tanHalfX);
            float sunDiam = (2f * sunRadius) / (2f * sunZ * tanHalfY);
            Assert.Greater(sunLeftEdge, 0.3625f, $"angle={angle}: sunLeftEdge={sunLeftEdge}");
            Assert.Less(sunDiam, 0.08f, $"angle={angle}: sunDiam={sunDiam}");
        }
    }

    [Test]
    public void ComputeProfitsRisingCamera_HorizonOnScreenAndFadeClearsHorizon()
    {
        const float fov = 38f;
        const float aspect = 16f / 9f;
        const float pitch = 14f;

        foreach (float radius in new[] { 600f, 1100f, 1800f, 3000f })
        {
            var pose = MenuDioramaRules.ComputeProfitsRisingCamera(radius, 120f, 3.5f, fov, aspect, pitch);
            Assert.Greater(pose.HorizonViewportY, 0.72f);
            Assert.Less(pose.HorizonViewportY, 0.92f);
            Assert.Greater(pose.FadeEnd, pose.FadeStart);

            var fwdXZ = normalize(float3(pose.CameraForward.x, 0f, pose.CameraForward.z));
            var farFadePoint = float3(pose.FadeCenter.x, 0f, pose.FadeCenter.y) + fwdXZ * pose.FadeEnd;
            MenuDioramaRules.ProjectViewport(farFadePoint, in pose, fov, aspect, out _, out float farVy, out float farZ);
            Assert.Greater(farZ, 0f);
            Assert.Less(farVy, pose.HorizonViewportY - 0.12f, $"farVy={farVy}, horizon={pose.HorizonViewportY}");
        }
    }

    [Test]
    public void MainMenuScene_WormholeRemoved_AndSingleOwnersWired()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string mainMenuPath = Path.Combine(repoRoot, "Assets/Scenes/Main Menu.unity");
        string arpgPath = Path.Combine(repoRoot, "Assets/Scenes/ARPG.unity");

        string mainMenuYaml = File.ReadAllText(mainMenuPath);
        string arpgYaml = File.ReadAllText(arpgPath);

        Assert.IsFalse(mainMenuYaml.Contains(Wormhole1Guid, StringComparison.Ordinal),
            "Wormhole 1 GUID must be absent from Assets/Scenes/Main Menu.unity");
        Assert.IsTrue(arpgYaml.Contains(Wormhole1Guid, StringComparison.Ordinal),
            "Wormhole 1 GUID must remain in Assets/Scenes/ARPG.unity");

        // Verify scene hierarchy and disabled legacy authorities cleanly in EditMode.
        var previousSetup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            Scene scene = EditorSceneManager.OpenScene("Assets/Scenes/Main Menu.unity", OpenSceneMode.Single);
            var roots = scene.GetRootGameObjects();

            GameObject FindByName(string name)
            {
                foreach (var root in roots)
                {
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    {
                        if (t.name == name) return t.gameObject;
                    }
                }
                return null;
            }

            Assert.IsNull(FindByName("Wormhole 1"), "Wormhole 1 must not exist in Main Menu.unity");

            var vcam = FindByName("CM vcam1");
            if (vcam != null)
            {
                foreach (var mb in vcam.GetComponents<MonoBehaviour>())
                    Assert.IsFalse(mb.enabled, "CM vcam1 component must be disabled");
            }

            var mainCameraGo = FindByName("Main Camera");
            Assert.IsNotNull(mainCameraGo, "Main Camera must exist");
            Assert.IsTrue(mainCameraGo.activeSelf, "Main Camera GameObject must stay active for AudioListener");
            var listener = mainCameraGo.GetComponent<AudioListener>();
            Assert.IsNotNull(listener);
            Assert.IsTrue(listener.enabled, "AudioListener must stay enabled");

            foreach (var mb in mainCameraGo.GetComponents<MonoBehaviour>())
            {
                if (mb != null && mb.GetType().Name.Contains("CinemachineBrain", StringComparison.Ordinal))
                    Assert.IsFalse(mb.enabled, "CinemachineBrain must be disabled");
            }

            var center = FindByName("Center");
            if (center != null)
            {
                Assert.IsFalse(center.activeInHierarchy && HasEnabledAutoRotate(center),
                    "Center/AutoRotate must be disabled");
            }

            var terminus = FindByName("TerminusDiorama");
            Assert.IsNotNull(terminus, "TerminusDiorama must exist");

            var sun = terminus.transform.Find("Sun");
            Assert.IsNotNull(sun, "Sun must be parented directly under TerminusDiorama");
            Assert.AreEqual(Vector3.zero, sun.localPosition);

            var sunPointLight = sun.GetComponentInChildren<Light>(true);
            Assert.IsNotNull(sunPointLight, "Sun prefab Point Light must exist");
            Assert.AreEqual(LightType.Point, sunPointLight.type);
            Assert.IsFalse(sunPointLight.enabled, "Sun Point Light must be disabled");

            int minimapLayer = LayerMask.NameToLayer("Minimap");
            foreach (var t in terminus.GetComponentsInChildren<Transform>(true))
            {
                if (t.name == "Minimap Icon" || t.gameObject.layer == minimapLayer)
                    Assert.IsFalse(t.gameObject.activeInHierarchy, $"Terminus child {t.name} must not stay active on Layer 14");
            }
        }
        finally
        {
            if (previousSetup != null && previousSetup.Length > 0)
                EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            else
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }
    }

    private static bool HasEnabledAutoRotate(GameObject center)
    {
        foreach (var mb in center.GetComponents<MonoBehaviour>())
        {
            if (mb != null && mb.GetType().Name.Contains("AutoRotate", StringComparison.Ordinal) && mb.enabled)
                return true;
        }
        return false;
    }
}
