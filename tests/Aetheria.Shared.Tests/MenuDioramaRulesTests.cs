/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using CultMath;
using Xunit;
using static CultMath.math;

public sealed class MenuDioramaRulesTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _output;
    public MenuDioramaRulesTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;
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
    public void MenuOrbitPilot_Survives300SecondsWithThrusters()
    {
        var root = AetherDb.FindRoot();
        var catalogPath = Path.Combine(root, "GameData", "Aetheria.cc");
        var showcasePath = Path.Combine(root, "GameData", "Showcase", "showcase.cc");
        Assert.True(File.Exists(showcasePath), $"Missing {showcasePath}");

        var showcaseHashBefore = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(showcasePath)));
        var authored = AuthoredSettings.Load(root);
        var gameplaySettings = authored.Read<GameplaySettings>("GameplaySettings");
        var planetSettings = authored.Read<PlanetSettings>("PlanetSettings");

        using var cache = AetheriaStores.Open(catalogPath, runPath: showcasePath, runReadOnly: true);
        var saved = cache.GetGlobal<SavedGame>();
        Assert.NotNull(saved);
        Assert.InRange(saved.CurrentZone, 0, saved.Zones.Length - 1);

        var galaxy = new Galaxy(cache, saved, _ => { });
        var items = new ItemManager(RunStart.ItemSeed(galaxy, RunStart.ContinueStep), cache, RunSave.Lots(cache), gameplaySettings, _ => { });
        var gz = galaxy.Zones[saved.CurrentZone];
        var zone = new Zone(items, planetSettings, gz.PackedContents, gz, galaxy);
        gz.PackedContents = null;

        Assert.True(zone.Suns().Count >= 1);
        Assert.True(zone.PlanetInstances.Values.Count(p => !(p is Sun)) >= 1);
        Assert.True(zone.AsteroidBelts.Count >= 1);
        Assert.True(zone.Entities.OfType<OrbitalEntity>().Count() >= 1);
        Assert.True(zone.Entities.OfType<Ship>().Count() >= 2);
        Assert.InRange(saved.CurrentZoneEntity, 0, zone.Entities.Count - 1);

        var heroShip = Assert.IsType<Ship>(zone.Entities[saved.CurrentZoneEntity]);
        var sunPos = MenuOrbitPilot.SunPosition(zone);
        float initialRadius = length(heroShip.Position.xz - sunPos);
        var pilot = new MenuOrbitPilot(initialRadius);

        int steps = (int)Math.Ceiling(300f / SimClock.GameStep);
        int thrusterActiveSteps = 0;
        int nanCount = 0;
        float minRadius = float.PositiveInfinity;
        float maxRadius = 0f;
        float minDotFwdVel = float.PositiveInfinity;
        float minDotFwdTangent = float.PositiveInfinity;
        double sumDotFwdVel = 0;
        double sumDotFwdTangent = 0;

        for (int i = 0; i < steps; i++)
        {
            pilot.Step(heroShip, zone);
            zone.Update(SimClock.GameStep);

            Assert.Contains(heroShip, zone.Entities);
            if (!float.IsFinite(heroShip.Position.x) || !float.IsFinite(heroShip.Position.y) || !float.IsFinite(heroShip.Position.z) ||
                !float.IsFinite(heroShip.Velocity.x) || !float.IsFinite(heroShip.Velocity.y) ||
                !float.IsFinite(heroShip.Direction.x) || !float.IsFinite(heroShip.Direction.y))
            {
                nanCount++;
            }

            var rel = heroShip.Position.xz - MenuOrbitPilot.SunPosition(zone);
            float r = length(rel);
            minRadius = min(minRadius, r);
            maxRadius = max(maxRadius, r);
            if (heroShip.GetBehaviors<Thruster>().Any(t => t.Axis > 0f))
                thrusterActiveSteps++;

            var radial = r > 1e-4f ? rel / r : new float2(1f, 0f);
            var tangent = new float2(-radial.y, radial.x);
            var fwd = normalize(heroShip.Direction);
            var vel = normalize(heroShip.Velocity);
            float dotFwdVel = dot(fwd, vel);
            float dotFwdTan = dot(fwd, tangent);
            minDotFwdVel = min(minDotFwdVel, dotFwdVel);
            minDotFwdTangent = min(minDotFwdTangent, dotFwdTan);
            sumDotFwdVel += dotFwdVel;
            sumDotFwdTangent += dotFwdTan;
        }

        _output.WriteLine($"initR={initialRadius:F1}, initSpeed={length(heroShip.Velocity):F2}, force={length(zone.GetForce(heroShip.Position.xz)):F3}, " +
            $"circular={sqrt(max(0f, -dot(zone.GetForce(heroShip.Position.xz), normalize(heroShip.Position.xz - sunPos))) * initialRadius):F2}, " +
            $"minR={minRadius:F1}, maxR={maxRadius:F1}, thrusters={thrusterActiveSteps}/{steps}, " +
            $"dotFwdVel(min={minDotFwdVel:F4},avg={sumDotFwdVel / steps:F4}), dotFwdTan(min={minDotFwdTangent:F4},avg={sumDotFwdTangent / steps:F4})");

        Assert.Equal(0, nanCount);
        Assert.True(minDotFwdVel > 0.95f,
            $"Expected hero nose aligned with velocity across 300s (dot > 0.95), got min={minDotFwdVel:F4}, avg={sumDotFwdVel / steps:F4}");
        Assert.True(minDotFwdTangent > 0.95f,
            $"Expected hero nose aligned with orbital tangent across 300s (dot > 0.95), got min={minDotFwdTangent:F4}, avg={sumDotFwdTangent / steps:F4}");
        Assert.True(thrusterActiveSteps > steps / 2, $"Expected active thrusters across 300s orbit, got {thrusterActiveSteps}/{steps}");
        Assert.True(minRadius > initialRadius * 0.7f, $"Hero orbit decayed too far inward: min={minRadius}, init={initialRadius}");
        Assert.True(maxRadius < initialRadius * 1.3f, $"Hero orbit drifted too far outward: max={maxRadius}, init={initialRadius}");

        cache.FlushAsync().GetAwaiter().GetResult();
        var showcaseHashAfter = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(showcasePath)));
        Assert.Equal(showcaseHashBefore, showcaseHashAfter);
    }
}
