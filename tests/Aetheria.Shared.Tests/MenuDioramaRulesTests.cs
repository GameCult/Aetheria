/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using CultMath;
using Xunit;
using static CultMath.math;

public sealed class MenuDioramaRulesTests
{
    [Fact]
    public void EvaluateWipe_FromRightAndFromLeft_MatchesPanelExponentAndClamps()
    {
        float exp = 2f;
        foreach (float t in new[] { 0.1f, 0.25f, 0.5f, 0.75f, 0.9f })
        {
            float expectedEdge = pow(1f - t, exp);
            var right = MenuDioramaRules.EvaluateWipe(t, exp, fromRight: true);
            Assert.Equal(0f, right.AnchorMinX, 5);
            Assert.Equal(expectedEdge, right.AnchorMaxX, 5);
            Assert.Equal(0f, right.UvX, 5);
            Assert.Equal(expectedEdge, right.UvWidth, 5);
            Assert.Equal(right.AnchorSpan, right.UvWidth, 5);

            var left = MenuDioramaRules.EvaluateWipe(t, exp, fromRight: false);
            Assert.Equal(1f - expectedEdge, left.AnchorMinX, 5);
            Assert.Equal(1f, left.AnchorMaxX, 5);
            Assert.Equal(1f - expectedEdge, left.UvX, 5);
            Assert.Equal(expectedEdge, left.UvWidth, 5);
            Assert.Equal(left.AnchorSpan, left.UvWidth, 5);
        }

        foreach (float t in new[] { -0.5f, 0f })
        {
            var r = MenuDioramaRules.EvaluateWipe(t, exp, true);
            Assert.Equal(0f, r.AnchorMinX, 5);
            Assert.Equal(1f, r.AnchorMaxX, 5);
            Assert.Equal(0f, r.UvX, 5);
            Assert.Equal(1f, r.UvWidth, 5);

            var l = MenuDioramaRules.EvaluateWipe(t, exp, false);
            Assert.Equal(0f, l.AnchorMinX, 5);
            Assert.Equal(1f, l.AnchorMaxX, 5);
            Assert.Equal(0f, l.UvX, 5);
            Assert.Equal(1f, l.UvWidth, 5);
        }

        foreach (float t in new[] { 1f, 1.5f })
        {
            var r = MenuDioramaRules.EvaluateWipe(t, exp, true);
            Assert.Equal(0f, r.AnchorMinX, 5);
            Assert.Equal(0f, r.AnchorMaxX, 5);
            Assert.Equal(0f, r.UvWidth, 5);

            var l = MenuDioramaRules.EvaluateWipe(t, exp, false);
            Assert.Equal(1f, l.AnchorMinX, 5);
            Assert.Equal(1f, l.AnchorMaxX, 5);
            Assert.Equal(0f, l.UvWidth, 5);
        }
    }

    [Fact]
    public void ModeForScenarioId_MapsProfitsRisingAndDefaultsTerminus()
    {
        Assert.Equal(MenuDioramaMode.ProfitsRising, MenuDioramaRules.ModeForScenarioId("profits-rising"));
        Assert.Equal(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId("demo-terminus"));
        Assert.Equal(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId(null));
        Assert.Equal(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId(string.Empty));
        Assert.Equal(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId("unknown-scenario"));
    }

    [Fact]
    public void ResolveShip_SelectsTutorialOrNibuFromProgressionHook()
    {
        Assert.Equal(MenuShipKind.Tutorial, MenuDioramaRules.ResolveShip(false));
        Assert.Equal(MenuShipKind.Nibu, MenuDioramaRules.ResolveShip(true));
    }

    [Fact]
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
            Assert.True(forwardDot > 0.999f, $"angle={angle}: dot={forwardDot}");

            MenuDioramaRules.ProjectViewport(pose.ShipPosition, in pose, fov, aspect, out float shipVx, out float shipVy, out float shipZ);
            Assert.True(shipVx > 0.66f && shipVx < 0.78f, $"angle={angle}: shipVx={shipVx}");
            Assert.True(shipVy > 0.22f && shipVy < 0.34f, $"angle={angle}: shipVy={shipVy}");
            Assert.True(shipZ > near + shipRadius && shipZ < far - shipRadius, $"angle={angle}: shipZ={shipZ}");

            foreach (var offset in new[]
            {
                pose.CameraRight * shipRadius,
                -pose.CameraRight * shipRadius,
                pose.ShipForward * shipRadius,
                -pose.ShipForward * shipRadius
            })
            {
                MenuDioramaRules.ProjectViewport(pose.ShipPosition + offset, in pose, fov, aspect, out float ex, out _, out _);
                Assert.True(ex >= 0.52f && ex <= 0.92f, $"angle={angle}: ship bound vx={ex}");
            }

            MenuDioramaRules.ProjectViewport(pose.SunPosition, in pose, fov, aspect, out float sunVx, out float sunVy, out float sunZ);
            Assert.True(sunVx >= 0.38f && sunVx <= 0.46f, $"angle={angle}: sunVx={sunVx}");
            Assert.True(sunVy >= 0.45f && sunVy <= 0.54f, $"angle={angle}: sunVy={sunVy}");
            Assert.True(sunZ > near + sunRadius && sunZ < far - sunRadius, $"angle={angle}: sunZ={sunZ}");

            float sunLeftEdge = sunVx - sunRadius / (2f * sunZ * tanHalfX);
            float sunDiam = (2f * sunRadius) / (2f * sunZ * tanHalfY);
            Assert.True(sunLeftEdge > 0.3625f, $"angle={angle}: sunLeftEdge={sunLeftEdge}");
            Assert.True(sunDiam < 0.08f, $"angle={angle}: sunDiam={sunDiam}");
        }
    }

    [Fact]
    public void ComputeProfitsRisingCamera_HorizonOnScreenAndFadeClearsHorizon()
    {
        const float fov = 38f;
        const float aspect = 16f / 9f;
        const float pitch = 14f;

        foreach (float radius in new[] { 600f, 1100f, 1800f, 3000f })
        {
            var pose = MenuDioramaRules.ComputeProfitsRisingCamera(radius, 120f, 3.5f, fov, aspect, pitch);
            Assert.True(pose.HorizonViewportY > 0.72f && pose.HorizonViewportY < 0.92f, $"horizon={pose.HorizonViewportY}");
            Assert.True(pose.FadeEnd > pose.FadeStart);

            var fwdXZ = normalize(float3(pose.CameraForward.x, 0f, pose.CameraForward.z));
            var farFadePoint = float3(pose.FadeCenter.x, 0f, pose.FadeCenter.y) + fwdXZ * pose.FadeEnd;
            MenuDioramaRules.ProjectViewport(farFadePoint, in pose, fov, aspect, out _, out float farVy, out float farZ);
            Assert.True(farZ > 0f);
            Assert.True(farVy < pose.HorizonViewportY - 0.12f, $"farVy={farVy}, horizon={pose.HorizonViewportY}");
        }
    }

    [Fact]
    public void ScoreShowcaseZone_AndMissingCatalog_BehaveCleanly()
    {
        int rich = MenuDioramaRules.ScoreShowcaseZone(1, 4, 2, 2, 5);
        int sparse = MenuDioramaRules.ScoreShowcaseZone(1, 1, 0, 0, 0);
        Assert.True(rich > sparse);
        Assert.Null(MenuDioramaZoneBuilder.OpenInMemoryCatalog("nonexistent/missing/Aetheria.cc"));
    }
}
