/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using CultMath;
using GameCult.Caching;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class RockReadoutTests : MiningFixture
{
    private (Scene scene, ChunkId rock) RockWithOres(float size = .5f, float distance = 200f, float crossSection = 4f)
    {
        var kind = Kind("Silicate", crossSection);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(distance, 0f, size)));
        var iron = new SimpleCommodityData { Name = "Iron Ore" };
        var copper = new SimpleCommodityData { Name = "Copper Ore" };
        var ironRef = s.Cache.Upsert(iron);
        var copperRef = s.Cache.Upsert(copper);
        kind.Yields.Add(new FieldYield { Commodity = ironRef, Abundance = 10f });
        kind.Yields.Add(new FieldYield { Commodity = copperRef, Abundance = 1f });
        s.Cache.Upsert(kind);
        return (s, new ChunkId(s.Belts[0], 0));
    }

    [Fact]
    public void ChunkHealthFractionTracksWearBreakAndRespawn()
    {
        var (s, rock) = RockWithOres(size: .5f);
        var maxHp = s.Zone.ChunkMaxHitpoints(rock);
        Assert.True(maxHp > 0f);
        Assert.Equal(1f, s.Zone.ChunkHealthFraction(rock), 4);

        // Partial wear reduces health fraction linearly.
        s.Zone.Wear(rock, maxHp * .25f);
        Assert.Equal(.75f, s.Zone.ChunkHealthFraction(rock), 3);

        // Exceeding max HP breaks the rock: health drops to 0.
        s.Zone.Wear(rock, maxHp);
        Assert.False(s.Zone.ChunkExists(rock));
        Assert.Equal(0f, s.Zone.ChunkHealthFraction(rock));

        // Advancing past respawn time restores the rock to full integrity.
        var respawnTime = s.Zone.Settings.AsteroidRespawnTime.Evaluate(.5f);
        s.Zone.Update(respawnTime + 1f);
        Assert.True(s.Zone.ChunkExists(rock));
        Assert.Equal(1f, s.Zone.ChunkHealthFraction(rock), 4);

        // Missing or out-of-range chunks return 0.
        Assert.Equal(0f, s.Zone.ChunkMaxHitpoints(new ChunkId(s.Belts[0], 999)));
        Assert.Equal(0f, s.Zone.ChunkHealthFraction(new ChunkId(s.Belts[0], 999)));
        Assert.Equal(0f, s.Zone.ChunkHealthFraction(new ChunkId(default, 0)));
    }

    [Fact]
    public void RockImpactCueNormalizesByRockHitpointsWithoutCameraShake()
    {
        var (s, rock) = RockWithOres(size: .5f);
        var maxHp = s.Zone.ChunkMaxHitpoints(rock);
        var absorb = new AbsorbEvent(float3(10f, 0f, 0f), float3(1f, 0f, 0f), maxHp * .25f, DamageType.Kinetic, AbsorbLayer.Hull, rock);

        var cue = Feedback.Cue(absorb, maxHp, receiverIsPlayer: false, shakePreference: 1f, intensityScale: 2f);
        Assert.Equal(.5f, cue.Intensity, 3);
        Assert.Equal(0f, cue.Shake);

        var saturated = Feedback.Cue(absorb, maxHp, receiverIsPlayer: false, shakePreference: 1f, intensityScale: 10f);
        Assert.Equal(1f, saturated.Intensity, 3);
        Assert.Equal(0f, saturated.Shake);
    }

    [Fact]
    public void ChunkReadoutGatesKindIntegrityAndOresBySensorThresholds()
    {
        var (s, rock) = RockWithOres(size: .5f, distance: 200f, crossSection: 4f);
        s.Items.GameplaySettings.TargetDetectionInfoThreshold = .1f;
        s.Items.GameplaySettings.TargetGearInfoThreshold = .6f;
        var rockPos = At(s, rock);
        var maxHp = s.Zone.ChunkMaxHitpoints(rock);
        s.Zone.Wear(rock, maxHp * .5f);

        // No sensor on a 50% worn rock -> undetected, integrity hidden (0f).
        var blind = SpawnShip(s, rockPos + float2(20f, 0f), sensor: false);
        var blindReadout = blind.ChunkReadout(rock);
        Assert.True(blindReadout.Exists);
        Assert.False(blindReadout.Detected);
        Assert.False(blindReadout.Scanned);
        Assert.Equal(0f, blindReadout.VisibilityFraction);
        Assert.Equal(0f, blindReadout.HealthFraction);
        Assert.Equal("", blindReadout.KindName);
        Assert.Empty(blindReadout.Ores);
        Assert.Equal("", blindReadout.FormatLabel());

        // Dim sensor below detection threshold on a 50% worn rock -> undetected, integrity hidden (0f).
        var eyeAt = rockPos + float2(20f, 0f);
        var dim = SpawnShip(s, eyeAt, dimSensor: true);
        Tick((dim, eyeAt));
        var dimInfo = dim.ChunkInfo(rock);
        Assert.True(dimInfo > 0f && dimInfo < 1f);
        s.Items.GameplaySettings.TargetDetectionInfoThreshold = min(1f, dimInfo + .1f);

        var dimUndetected = dim.ChunkReadout(rock);
        Assert.True(dimUndetected.Exists);
        Assert.False(dimUndetected.Detected);
        Assert.False(dimUndetected.Scanned);
        Assert.Equal(0f, dimUndetected.VisibilityFraction);
        Assert.Equal(0f, dimUndetected.HealthFraction);
        Assert.Equal("", dimUndetected.KindName);
        Assert.Empty(dimUndetected.Ores);
        Assert.Equal("", dimUndetected.FormatLabel());

        // Restore thresholds: strong sensor nearby -> detected & scanned (>= TargetGearInfoThreshold), ores revealed.
        s.Items.GameplaySettings.TargetDetectionInfoThreshold = .1f;
        s.Items.GameplaySettings.TargetGearInfoThreshold = .6f;
        var near = SpawnShip(s, eyeAt, sensor: true);
        Tick((near, eyeAt));
        Assert.True(near.ChunkInfo(rock) >= s.Items.GameplaySettings.TargetGearInfoThreshold);

        var scannedReadout = near.ChunkReadout(rock);
        Assert.True(scannedReadout.Exists);
        Assert.True(scannedReadout.Detected);
        Assert.True(scannedReadout.Scanned);
        Assert.Equal("Silicate", scannedReadout.KindName);
        Assert.Equal(.5f, scannedReadout.HealthFraction, 3);
        Assert.True(scannedReadout.VisibilityFraction > 0f);
        Assert.Equal(2, scannedReadout.Ores.Length);
        Assert.Equal("Iron Ore", scannedReadout.Ores[0]);
        Assert.Equal("Copper Ore", scannedReadout.Ores[1]);
        Assert.Equal("Silicate 50%\nIron Ore, Copper Ore", scannedReadout.FormatLabel());

        // Dim sensor sits strictly between detection and gear thresholds -> detected only (kind + integrity shown, ores gated off).
        s.Items.GameplaySettings.TargetDetectionInfoThreshold = dimInfo * .5f;
        s.Items.GameplaySettings.TargetGearInfoThreshold = min(1f, dimInfo + .1f);

        var detectedOnly = dim.ChunkReadout(rock);
        Assert.True(detectedOnly.Detected);
        Assert.False(detectedOnly.Scanned);
        Assert.Equal("Silicate", detectedOnly.KindName);
        Assert.Equal(.5f, detectedOnly.HealthFraction, 3);
        Assert.Empty(detectedOnly.Ores);
        Assert.Equal("Silicate 50%", detectedOnly.FormatLabel());

        // Breaking the rock clears the readout cleanly.
        s.Zone.Wear(rock, maxHp);
        var broken = near.ChunkReadout(rock);
        Assert.False(broken.Exists);
        Assert.False(broken.Detected);
        Assert.Equal(0f, broken.HealthFraction);
        Assert.Equal("", broken.FormatLabel());
    }

    [Fact]
    public void ChunkOreWeightsAppliesPerRockCompositionVariance()
    {
        var kind = Kind("Silicate", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind,
            Rock(200f, 0f, .5f),
            Rock(220f, .2f, .5f),
            Rock(240f, .4f, .5f),
            Rock(260f, .6f, .5f),
            Rock(280f, .8f, .5f),
            Rock(300f, 1.0f, .5f)));
        var ironRef = s.Cache.Upsert(new SimpleCommodityData { Name = "Iron Ore" });
        var copperRef = s.Cache.Upsert(new SimpleCommodityData { Name = "Copper Ore" });
        kind.Yields.Add(new FieldYield { Commodity = ironRef, Abundance = 1f });
        kind.Yields.Add(new FieldYield { Commodity = copperRef, Abundance = 1f });
        s.Cache.Upsert(kind);

        s.Zone.Settings.ChunkCompositionVariance = .6f;
        var sawAsymmetry = false;
        var sawVarianceAcrossRocks = false;
        float? firstRatio = null;
        for (var i = 0; i < 6; i++)
        {
            var weights = s.Zone.ChunkOreWeights(new ChunkId(s.Belts[0], i), s.Cache);
            Assert.Equal(2, weights.Length);
            if (Math.Abs(weights[0].Weight - weights[1].Weight) > 1e-3f) sawAsymmetry = true;
            var ratio = weights[0].Weight / weights[1].Weight;
            if (firstRatio == null) firstRatio = ratio;
            else if (Math.Abs(ratio - firstRatio.Value) > 1e-3f) sawVarianceAcrossRocks = true;
        }
        Assert.True(sawAsymmetry, "Equal-abundance ores should diverge in weight when ChunkCompositionVariance > 0.");
        Assert.True(sawVarianceAcrossRocks, "Per-rock hash variance should produce distinct ore ratios across rocks.");

        // Zero variance collapses weights back to authored base abundance.
        s.Zone.Settings.ChunkCompositionVariance = 0f;
        var flat = s.Zone.ChunkOreWeights(new ChunkId(s.Belts[0], 0), s.Cache);
        Assert.Equal(1f, flat[0].Weight, 4);
        Assert.Equal(1f, flat[1].Weight, 4);
    }
}
