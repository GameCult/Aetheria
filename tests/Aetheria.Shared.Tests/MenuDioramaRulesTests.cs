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
        const float sunRadius = 35f;
        const float shipRadius = 18f;

        for (int i = 0; i < 36; i++)
        {
            float angle = i * (2f * PI / 36f);
            var pose = MenuDioramaRules.ComputeTerminusRig(angle, fov, aspect, near, far, sunRadius, shipRadius);

            MenuDioramaRules.ProjectViewport(pose.ShipPosition, in pose, fov, aspect, out float shipVx, out float shipVy, out float shipZ);
            Assert.True(shipVx > 0.60f && shipVx < 0.98f, $"angle={angle}: shipVx={shipVx}");
            Assert.True(shipVy > 0.02f && shipVy < 0.40f, $"angle={angle}: shipVy={shipVy}");
            Assert.True(shipZ > near + shipRadius && shipZ < far - shipRadius, $"angle={angle}: shipZ={shipZ}");

            MenuDioramaRules.ProjectViewport(pose.SunPosition, in pose, fov, aspect, out float sunVx, out float sunVy, out float sunZ);
            Assert.True(sunVx > 0.02f && sunVx < 0.40f, $"angle={angle}: sunVx={sunVx}");
            Assert.True(sunVy >= 0.35f && sunVy <= 0.70f, $"angle={angle}: sunVy={sunVy}");
            Assert.True(sunZ > near + sunRadius && sunZ < far - sunRadius, $"angle={angle}: sunZ={sunZ}");
        }
    }
}
