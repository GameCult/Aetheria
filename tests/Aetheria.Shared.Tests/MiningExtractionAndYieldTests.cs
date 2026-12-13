/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class MiningExtractionAndYieldTests : MiningFixture
{
    private (Scene scene, ChunkId rock) OneRock(float size = .5f, float distance = 200f)
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(distance, 0f, size)));
        return (s, new ChunkId(s.Belts[0], 0));
    }

    private static List<AbsorbEvent> Absorbs(Scene s, List<IDisposable> subs)
    {
        var list = new List<AbsorbEvent>();
        subs.Add(s.Zone.ChunkCapabilities.Absorb.Subscribe(list.Add));
        return list;
    }

    private static double NumericLens(double d, double r1, double r2)
    {
        var lo = Math.Max(-r1, d - r2);
        var hi = Math.Min(r1, d + r2);
        if (hi <= lo) return 0;
        const int n = 400000;
        var h = (hi - lo) / n;
        var area = 0.0;
        for (var i = 0; i < n; i++)
        {
            var x = lo + (i + .5) * h;
            var a = Math.Sqrt(Math.Max(0, r1 * r1 - x * x));
            var b = Math.Sqrt(Math.Max(0, r2 * r2 - (x - d) * (x - d)));
            area += 2 * Math.Min(a, b) * h;
        }
        return area;
    }

    // ---- Blast lens & rock wear ----

    [Theory]
    [InlineData(5f, 3f, 4f)]
    [InlineData(1f, 3f, 4f)]
    [InlineData(6.5f, 3f, 4f)]
    [InlineData(2.5f, 2f, 5f)]
    [InlineData(3f, 3f, 3f)]
    public void CircleCircleOverlapIsTheLens(float d, float r1, float r2)
    {
        var expected = NumericLens(d, r1, r2);
        Assert.Equal(expected, FireControl.CircleCircleOverlap(d, r1, r2), 3);
        Assert.Equal(expected, FireControl.CircleCircleOverlap(d, r2, r1), 3);
    }

    [Fact]
    public void CircleCircleOverlapIsExactAtTheLimits()
    {
        Assert.Equal(0f, FireControl.CircleCircleOverlap(7f, 3f, 4f));
        Assert.Equal(0f, FireControl.CircleCircleOverlap(8f, 3f, 4f));
        Assert.Equal(PI * 9f, FireControl.CircleCircleOverlap(1f, 3f, 4f), 3);
        Assert.Equal(PI * 9f, FireControl.CircleCircleOverlap(0f, 4f, 3f), 3);
        Assert.Equal(0f, FireControl.CircleCircleOverlap(0f, 0f, 3f));
    }

    [Fact]
    public void ABlastBesideAnUntargetedRockWearsIt()
    {
        var (s, rock) = OneRock();
        var at = At(s, rock);
        var undamaged = s.Zone.ChunkRadius(rock);
        FireControl.Detonate(s.Zone, at + float2(3f, 0), 5f, 10f, DamageType.Kinetic);

        var share = (float) (10.0 * NumericLens(3, 5, undamaged) / (Math.PI * 25));
        Assert.True(share > 0f);
        Assert.Equal(s.Zone.AsteroidBelts[rock.Field].DamagedSize(rock.Index, share, s.Zone.Settings), s.Zone.ChunkRadius(rock), 3);
    }

    [Fact]
    public void ABlastSharesItsDiscOverCellsAndRocksByArea()
    {
        var (s, rock) = OneRock();
        var rockAt = At(s, rock);
        var rockRadius = s.Zone.ChunkRadius(rock);
        var ship = SpawnShip(s, rockAt + float2(-12f, 0f));
        var radius = 6f;
        var blast = rockAt + float2(-5.5f, 0f);
        var subs = new List<IDisposable>();
        var hullAbsorbs = new List<AbsorbEvent>();
        subs.Add(ship.Capabilities.Absorb.Subscribe(hullAbsorbs.Add));
        var rockAbsorbs = Absorbs(s, subs);

        FireControl.Detonate(s.Zone, blast, radius, 1f, DamageType.Kinetic);
        subs.ForEach(sub => sub.Dispose());

        var p = ship.Position.xz;
        var area = Math.PI * radius * radius;
        var hullArea = CombatFixture.DiscAreaInRect(blast.x, blast.y, radius, p.x - 5, p.x + 5, p.y - 5, p.y + 5);
        var rockArea = NumericLens(length(rockAt - blast), radius, rockRadius);
        Assert.True(hullArea > 0 && rockArea > 0 && hullArea + rockArea < area);
        var hull = Assert.Single(hullAbsorbs);
        var worn = Assert.Single(rockAbsorbs);
        Assert.Equal(hullArea / area, hull.Magnitude, 3);
        Assert.Equal(rockArea / area, worn.Magnitude, 4);
        Assert.Equal(1.0, hull.Magnitude + worn.Magnitude + (area - hullArea - rockArea) / area, 3);
    }

    [Fact]
    public void ARockWhoseCentreIsOutsideTheBlastIsStillWorn()
    {
        var (s, rock) = OneRock(size: 1f);
        var at = At(s, rock);
        Assert.Equal(9f, s.Zone.ChunkRadius(rock), 3);
        var subs = new List<IDisposable>();
        var absorbs = Absorbs(s, subs);
        FireControl.Detonate(s.Zone, at + float2(8f, 0f), 3f, 10f, DamageType.Kinetic);
        subs.ForEach(x => x.Dispose());

        var worn = Assert.Single(absorbs);
        Assert.Equal(10.0 * NumericLens(8, 3, 9) / (Math.PI * 9), worn.Magnitude, 4);
        Assert.True(s.Zone.ChunkRadius(rock) < 9f);
    }

    [Fact]
    public void ATangentOrDistantBlastWearsNothing()
    {
        var (s, rock) = OneRock();
        var at = At(s, rock);
        var radius = s.Zone.ChunkRadius(rock);
        var subs = new List<IDisposable>();
        var absorbs = Absorbs(s, subs);
        FireControl.Detonate(s.Zone, at + float2(2f * radius, 0f), radius, 10f, DamageType.Kinetic);
        FireControl.Detonate(s.Zone, at + float2(60f, 0f), 5f, 10f, DamageType.Kinetic);
        subs.ForEach(x => x.Dispose());

        Assert.Empty(absorbs);
        Assert.Equal(radius, s.Zone.ChunkRadius(rock));
    }

    [Fact]
    public void ABrokenRockTakesNothingAndPublishesNothing()
    {
        var (s, rock) = OneRock();
        var at = At(s, rock);
        Assert.True(s.Zone.Breaks(rock, 1e6f));
        var subs = new List<IDisposable>();
        var absorbs = Absorbs(s, subs);
        FireControl.Detonate(s.Zone, at, 8f, 10f, DamageType.Kinetic);
        subs.ForEach(x => x.Dispose());

        Assert.Empty(absorbs);
        Assert.False(s.Zone.ChunkExists(rock));
        Assert.Equal(0f, s.Zone.ChunkRadius(rock));
    }

    [Fact]
    public void EachWornRockPublishesOneAbsorb()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(200f, 0f, .5f), Rock(300f, 0f, .5f), Rock(205f, 0f, .5f)));
        var a = new ChunkId(s.Belts[0], 0);
        var b = new ChunkId(s.Belts[0], 2);
        var far = new ChunkId(s.Belts[0], 1);
        var blast = (At(s, a) + At(s, b)) / 2f;
        var seen = new List<(AbsorbEvent e, float aRadius, float bRadius)>();
        using var sub = s.Zone.ChunkCapabilities.Absorb.Subscribe(e => seen.Add((e, s.Zone.ChunkRadius(a), s.Zone.ChunkRadius(b))));
        var undamagedA = s.Zone.ChunkRadius(a);
        var undamagedB = s.Zone.ChunkRadius(b);

        FireControl.Detonate(s.Zone, blast, 8f, 10f, DamageType.Kinetic);

        Assert.Equal(2, seen.Count);
        Assert.All(seen, x => Assert.Equal(AbsorbLayer.Hull, x.e.Layer));
        Assert.All(seen, x => Assert.Equal(0f, x.e.Position.y));
        Assert.Equal(undamagedA, seen[0].aRadius);
        Assert.Equal(undamagedB, seen[0].bRadius);
        Assert.True(seen[1].aRadius < undamagedA);
        Assert.Equal(undamagedB, seen[1].bRadius);
        Assert.Equal(10.0 * NumericLens(length(At(s, a) - blast), 8, undamagedA) / (Math.PI * 64), seen[0].e.Magnitude, 4);
        Assert.Equal(10.0 * NumericLens(length(At(s, b) - blast), 8, undamagedB) / (Math.PI * 64), seen[1].e.Magnitude, 4);
        var away = normalize(At(s, a) - blast);
        Assert.Equal(away.x, seen[0].e.Direction.x, 4);
        Assert.Equal(away.y, seen[0].e.Direction.z, 4);
        Assert.Equal(s.Zone.AsteroidBelts[far.Field].UndamagedSize(far.Index, s.Zone.Settings), s.Zone.ChunkRadius(far));
    }

    [Fact]
    public void RocksAreWornInFieldThenIndexOrder()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind },
            Belt(kind, Rock(200f, .7f, .5f), Rock(200f, .1f, .5f), Rock(200f, .4f, .5f)),
            Belt(kind, Rock(200f, .9f, .5f), Rock(200f, .2f, .5f)));
        var rocks = new[] { 0, 1, 2 }.Select(i => new ChunkId(s.Belts[0], i)).Concat(new[] { 0, 1 }.Select(i => new ChunkId(s.Belts[1], i))).ToList();
        var seen = new List<AbsorbEvent>();
        using var sub = s.Zone.ChunkCapabilities.Absorb.Subscribe(seen.Add);

        FireControl.Detonate(s.Zone, float2.zero, 400f, 1000f, DamageType.Kinetic);

        Assert.Equal(rocks.Count, seen.Count);
        var expected = rocks.OrderBy(r => r.Field.Value, StringComparer.Ordinal).ThenBy(r => r.Index).ToList();
        for (var i = 0; i < expected.Count; i++)
        {
            var away = normalize(At(s, expected[i]) - float2.zero);
            Assert.Equal(away.x, seen[i].Direction.x, 3);
            Assert.Equal(away.y, seen[i].Direction.z, 3);
        }
    }

    [Fact]
    public void AMineBlastWearsRocks()
    {
        var (s, rock) = OneRock();
        var at = At(s, rock);
        var undamaged = s.Zone.ChunkRadius(rock);
        var absorbs = new List<AbsorbEvent>();
        using var sub = s.Zone.ChunkCapabilities.Absorb.Subscribe(absorbs.Add);
        s.Zone.Lay(new Mine
        {
            Id = s.Zone.NextBodyId(), Body = new KinematicBody { Position = at + float2(2f, 0f), Velocity = float2.zero },
            ArmingDelay = 0f, FuseDelay = 100f, Lifetime = 0f, BlastRadius = 6f, Damage = 10f,
            DamageType = DamageType.Kinetic, Layer = null, LayerFaction = null
        });

        s.Zone.Update(.001f);

        Assert.Empty(s.Zone.Mines);
        Assert.Single(absorbs);
        Assert.True(s.Zone.ChunkRadius(rock) < undamaged);
    }

    // ---- Firing at rocks: factors, monotonicity bounds, lead, break-miss, absorb height ----

    [Fact]
    public void ARockShotUsesTheSameFactors()
    {
        var rig = BuildMiningRig(spread: 4f, precision: 1f, crossSection: 1f);
        var s = rig.Scene;
        Assert.Equal(1f, rig.Zone.ChunkCells(rig.Rock), 4);
        var info = rig.Shooter.ChunkInfo(rig.Rock);
        Assert.InRange(info, .11f, .999f);

        var hull = new HullData { Name = "Pair", HullType = HullType.Ship, Shape = new Shape(2, 2), Durability = 10, Mass = 1000 };
        foreach (var cell in hull.Shape.AllCoordinates) hull.Shape[cell] = true;
        s.Cache.Upsert(hull);
        var at = At(s, rig.Rock);
        var ship = new Ship(s.Items, rig.Zone, Mint(s, hull), new EntitySettings());
        rig.Zone.Admit(ship, piloted: false);
        ship.Position = float3(at.x, 0, at.y);
        ship.Direction = float2(0, 1);
        rig.Shooter.EntityInfoGathered[ship] = info;
        rig.Shooter.VisibleEntities.Add(ship);

        var rock = FireControl.HitProbability(rig.Gun, rig.Shooter, rig.Rock);
        var vessel = FireControl.HitProbability(rig.Gun, rig.Shooter, ship);
        Assert.InRange(rock, .05f, .99f);
        Assert.Equal(vessel, rock, 4);
    }

    [Fact]
    public void AnUnseenRockCannotBeFiredOn()
    {
        var blind = BuildMiningRig(sensor: false);
        Assert.False(FireControl.Designated(blind.Gun, blind.Shooter, blind.Rock, out var range));
        Assert.Equal(RigDistance, range, 2);
        Assert.Equal(0f, FireControl.HitProbability(blind.Gun, blind.Shooter, blind.Rock));
        Assert.False(FireControl.Solve(blind.Gun, blind.GunItem, blind.Shooter, blind.Rock).Designated);

        var sighted = BuildMiningRig();
        Assert.True(FireControl.Designated(sighted.Gun, sighted.Shooter, sighted.Rock, out _));
        Assert.True(FireControl.HitProbability(sighted.Gun, sighted.Shooter, sighted.Rock) > 0f);
    }

    [Fact]
    public void LaunchersCannotFireOnARock()
    {
        var launcher = BuildMiningRig(launcher: true);
        Assert.False(FireControl.Designated(launcher.Gun, launcher.Shooter, launcher.Rock, out _));
        Assert.Equal(0f, FireControl.HitProbability(launcher.Gun, launcher.Shooter, launcher.Rock));
        var plain = BuildMiningRig();
        Assert.True(FireControl.Designated(plain.Gun, plain.Shooter, plain.Rock, out _));
    }

    [Fact]
    public void DiscHitProbabilityIsMonotonicInRadiusAndPrecision()
    {
        float Prob(float rockSize, float precision)
        {
            var rig = BuildMiningRig(spread: 0f, precision: precision, rockSize: rockSize);
            return FireControl.HitProbability(rig.Gun, rig.Shooter, rig.Rock);
        }

        var small = Prob(0f, .5f);
        var mid = Prob(.5f, .5f);
        var large = Prob(1f, .5f);
        Assert.True(small > 0f && small < mid && mid < large && large <= 1f);

        var loose = Prob(.5f, .25f);
        var medium = Prob(.5f, .75f);
        var tight = Prob(.5f, 100f);
        Assert.True(loose > 0f && loose < medium && medium < tight && tight <= 1f);
        Assert.True(tight > .95f);
    }

    [Fact]
    public void TheForecastIsTheCommitPriceForARock()
    {
        var rig = BuildMiningRig(spread: 4f, precision: 1f, velocity: 50f);
        var forecast = FireControl.HitProbability(rig.Gun, rig.Shooter, rig.Rock);
        var id = FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter);
        Assert.True(rig.Zone.TryGetShot(id, out var shot));
        Assert.Equal(rig.Rock, shot.Chunk);
        Assert.Null(shot.Target);
        Assert.Equal(forecast, FireControl.CommitProbability(shot, shot.FireTime, out _), 4);
    }

    [Fact]
    public void DirectHitsWearTheRock()
    {
        var rig = BuildMiningRig(damage: 3f, rockSize: .5f, precision: 1000f, effective: 50f);
        var absorbs = new List<AbsorbEvent>();
        var surface = new List<float>();
        rig.Zone.ChunkCapabilities.Absorb.Subscribe(e =>
        {
            absorbs.Add(e);
            var centre = At(rig.Scene, rig.Rock);
            surface.Add(length(float2(e.Position.x, e.Position.z) - centre) - rig.Zone.ChunkRadius(rig.Rock));
        });
        var before = rig.Zone.ChunkRadius(rig.Rock);
        var factor = WeaponData.RangeFactor(0f, 50f, 500f, 0f, RigDistance);

        for (var shot = 0; shot < 12; shot++) { FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter); RunRig(rig, .02f); }

        var hits = rig.Resolved.Count(o => o.Hit);
        Assert.InRange(hits, 1, 12);
        Assert.Equal(hits, absorbs.Count);
        Assert.All(rig.Resolved.Where(o => o.Hit), o => { Assert.Equal(0, o.Cell.x); Assert.Equal(0, o.Cell.y); Assert.False(o.Shielded); });
        Assert.All(absorbs, e => Assert.Equal(3f * factor, e.Magnitude, 2));
        Assert.All(surface, d => Assert.True(abs(d) < 1e-3f));
        Assert.All(absorbs, e => Assert.Equal(AbsorbLayer.Hull, e.Layer));
        var hp = PlanetSettings().AsteroidHitpoints.Evaluate(.5f);
        var expected = PlanetSettings().AsteroidSize.Evaluate((hp - hits * 3f * factor) / hp * .5f);
        Assert.Equal(expected, rig.Zone.ChunkRadius(rig.Rock), 3);
        Assert.True(rig.Zone.ChunkRadius(rig.Rock) < before);
    }

    [Fact]
    public void AContactRoundAtARockDetonatesAtItsCentre()
    {
        var rig = BuildMiningRig(damage: 10f, fuse: WeaponFuse.Contact, blastRadius: 6f, precision: 1000f, rockSize: .5f);
        var at = At(rig.Scene, rig.Rock);
        var bystander = new Ship(rig.Scene.Items, rig.Zone, Mint(rig.Scene, rig.Scene.Hull), new EntitySettings());
        rig.Zone.Admit(bystander, piloted: false);
        bystander.Position = float3(at.x + 3f, 0, at.y);
        var burstAt = new List<float>();
        bystander.Capabilities.Absorb.Subscribe(e => burstAt.Add(length(float2(e.Position.x, e.Position.z) - At(rig.Scene, rig.Rock))));

        for (var shot = 0; shot < 12; shot++) { FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter); RunRig(rig, .02f); }

        Assert.InRange(rig.Resolved.Count(o => o.Hit), 1, 12);
        Assert.NotEmpty(burstAt);
        Assert.All(burstAt, d => Assert.True(d < 1e-2f));
    }

    [Fact]
    public void ARockThatBreaksMidFlightIsAMiss()
    {
        var rig = BuildMiningRig(velocity: 50f, precision: 1000f);
        var absorbs = 0;
        rig.Zone.ChunkCapabilities.Absorb.Subscribe(_ => absorbs++);
        FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter);
        Assert.Empty(rig.Resolved);

        Assert.True(rig.Zone.Breaks(rig.Rock, 1e6f));
        RunRig(rig, 2.5f);

        Assert.Equal(ShotResult.Miss, Assert.Single(rig.Resolved).Result);
        Assert.Equal(0, absorbs);
        Assert.False(rig.Zone.ChunkExists(rig.Rock));
    }

    [Fact]
    public void RockDiceAreTheShotsOwn()
    {
        List<ShotResult> Roll()
        {
            var rig = BuildMiningRig(precision: 1f);
            for (var shot = 0; shot < 20; shot++) { FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter); RunRig(rig, .02f); }
            return rig.Resolved.Select(o => o.Result).ToList();
        }
        var first = Roll();
        Assert.Equal(20, first.Count);
        Assert.Contains(ShotResult.Hit, first);
        Assert.Contains(ShotResult.Miss, first);
        Assert.Equal(first, Roll());
    }

    [Fact]
    public void ARockMovesAtItsPoseVelocity()
    {
        var rig = BuildMiningRig();
        var velocity = rig.Zone.ChunkVelocity(rig.Rock);
        var ahead = rig.Zone.ChunkPose(rig.Rock.Field, rig.Rock.Index, rig.Zone.Time + .5).xy;
        var now = At(rig.Scene, rig.Rock);
        Assert.True(length(velocity) > 1f);
        Assert.True(length(velocity * .5f - (ahead - now)) < .05f * length(ahead - now));
    }

    [Fact]
    public void ARockEvadesNothing()
    {
        var tight = BuildMiningRig(spread: 4f, precision: 1f, tracking: 10f);
        var loose = BuildMiningRig(spread: 4f, precision: 1f, tracking: 1000000f);
        var loosePrice = FireControl.HitProbability(loose.Gun, loose.Shooter, loose.Rock);
        Assert.InRange(loosePrice, .05f, .99f);
        Assert.Equal(loosePrice, FireControl.HitProbability(tight.Gun, tight.Shooter, tight.Rock), 5);
    }

    [Fact]
    public void AMovingRockIsLeadAtItsPoseVelocity()
    {
        var rig = BuildMiningRig(velocity: 50f);
        var velocity = rig.Zone.ChunkVelocity(rig.Rock);
        var now = At(rig.Scene, rig.Rock);
        Assert.True(length(velocity) > 1f);

        var point = FireControl.PredictedIntercept(rig.Gun, rig.Shooter, rig.Rock);
        var flight = length(point.xz - rig.Shooter.Position.xz) / 50f;
        var there = now + velocity * flight;
        Assert.True(length(point.xz - now) > .5f);
        Assert.Equal(there.x, point.x, 2);
        Assert.Equal(there.y, point.z, 2);
    }

    [Fact]
    public void ARockThatBreaksAfterCommitIsAMissNotAFrozenHit()
    {
        var rig = BuildMiningRig(velocity: 50f, precision: 1000f);
        var committed = new List<ShotOutcome>();
        rig.Zone.ShotCommitted.Subscribe(committed.Add);
        var absorbs = 0;
        rig.Zone.ChunkCapabilities.Absorb.Subscribe(_ => absorbs++);
        FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter);
        for (var waited = 0f; committed.Count == 0 && waited < 3f; waited += .01f) rig.Zone.Update(.01f);
        Assert.True(Assert.Single(committed).Hit);
        Assert.Empty(rig.Resolved);

        Assert.True(rig.Zone.Breaks(rig.Rock, 1e6f));
        RunRig(rig, 2.5f);
        Assert.False(Assert.Single(rig.Resolved).Hit);
        Assert.Equal(0, absorbs);
    }

    private static void Wear(MiningRig rig, int shots, out int hits, out List<AbsorbEvent> absorbs, out float worn)
    {
        var seen = new List<AbsorbEvent>();
        rig.Zone.ChunkCapabilities.Absorb.Subscribe(seen.Add);
        for (var shot = 0; shot < shots; shot++) { FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter); RunRig(rig, .02f); }
        hits = rig.Resolved.Count(o => o.Hit);
        absorbs = seen;
        worn = seen.Sum(e => e.Magnitude);
    }

    [Fact]
    public void AContactRoundWearsARockExactlyOnce()
    {
        var rig = BuildMiningRig(damage: 10f, fuse: WeaponFuse.Contact, blastRadius: 6f, precision: 1000f, rockSize: .5f);
        Wear(rig, 12, out var hits, out var absorbs, out var worn);
        Assert.InRange(hits, 1, 12);
        Assert.Equal(hits, absorbs.Count);
        Assert.True(rig.Zone.ChunkExists(rig.Rock));
        Assert.Equal(rig.Zone.AsteroidBelts[rig.Rock.Field].DamagedSize(rig.Rock.Index, worn, rig.Zone.Settings), rig.Zone.ChunkRadius(rig.Rock), 3);
    }

    [Fact]
    public void AProximityRoundWearsARockExactlyOnce()
    {
        var rig = BuildMiningRig(damage: 10f, fuse: WeaponFuse.Proximity, blastRadius: 6f, precision: 1000f, rockSize: .5f);
        Wear(rig, 12, out _, out var absorbs, out var worn);
        Assert.Equal(12, rig.Resolved.Count);
        Assert.NotEmpty(absorbs);
        Assert.True(rig.Zone.ChunkExists(rig.Rock));
        Assert.Equal(rig.Zone.AsteroidBelts[rig.Rock.Field].DamagedSize(rig.Rock.Index, worn, rig.Zone.Settings), rig.Zone.ChunkRadius(rig.Rock), 3);
    }

    [Fact]
    public void ARockAbsorbHasOneHeightRule()
    {
        var rig = BuildMiningRig(damage: 3f, rockSize: .5f, precision: 1000f);
        rig.Shooter.Position = float3(0, 7, 0);
        var heights = new List<float>();
        rig.Zone.ChunkCapabilities.Absorb.Subscribe(e => heights.Add(e.Position.y));
        for (var shot = 0; shot < 6; shot++) { FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter); RunRig(rig, .02f); }
        var direct = heights.Count;
        FireControl.Detonate(rig.Zone, At(rig.Scene, rig.Rock), 5f, 3f, DamageType.Kinetic);
        Assert.True(direct > 0 && heights.Count > direct);
        Assert.All(heights, h => Assert.Equal(0f, h));
    }

    // ---- Yield conservation, cargo overflow, and seeded composition ----

    private (MiningRig Rig, EquippedCargoBay Bay) Mining(int bayWidth = 4, int bayHeight = 4, float damage = 1000f,
        WeaponFuse? fuse = null, float velocity = 0f, uint galaxySeed = 0, float rockSize = .5f, params (SimpleCommodityData, float)[] ores)
    {
        var kind = Kind("Asteroid", 20f);
        var rig = BuildMiningRig(damage: damage, fuse: fuse, blastRadius: fuse == null ? 0f : 6f, precision: 1000f,
            rockSize: rockSize, velocity: velocity, kind: kind, galaxySeed: galaxySeed);
        Stock(rig.Scene, kind, ores.Length > 0 ? ores : new[] { (Commodity("Rock"), 1f) });
        return (rig, Bay(rig.Scene, rig.Shooter, bayWidth, bayHeight, "Hold"));
    }

    private static int Hits(MiningRig rig, int cap = 40)
    {
        for (var shot = 0; shot < cap && !rig.Resolved.Any(o => o.Hit); shot++)
        {
            FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter);
            RunRig(rig, .05f);
        }
        return rig.Resolved.Count(o => o.Hit);
    }

    private static float Hitpoints(MiningRig rig) =>
        rig.Zone.Settings.AsteroidHitpoints.Evaluate(rig.Zone.AsteroidBelts[rig.Rock.Field].Data.Asteroids[rig.Rock.Index].Size);

    [Fact]
    public void WearReturnsWhatTheRockAbsorbed()
    {
        var (rig, _) = Mining();
        var hp = Hitpoints(rig);
        Assert.Equal(hp * .3f, rig.Zone.Wear(rig.Rock, hp * .3f), 3);
        Assert.Equal(hp * .7f, rig.Zone.Wear(rig.Rock, hp * 5f), 3);
        Assert.False(rig.Zone.ChunkExists(rig.Rock));
        Assert.Equal(0f, rig.Zone.Wear(rig.Rock, hp));
    }

    [Fact]
    public void ARockYieldsItsAuthoredTotalWhateverBreaksIt()
    {
        const int rocks = 300;
        var kind = Kind("Asteroid", 4f);
        var scene = BuildScene(new[] { kind }, Belt(kind,
            Enumerable.Range(0, rocks).Select(i => Rock(150f + i * .1f, i / (float) rocks, .3f)).ToArray()));
        Stock(scene, kind, (Commodity("Rock"), 1f));
        var ship = new Ship(scene.Items, scene.Zone, Mint(scene, scene.Hull), new EntitySettings());
        scene.Zone.Admit(ship, piloted: false);
        var bay = Bay(scene, ship, 8, 8, "Hold");
        var hp = scene.Zone.Settings.AsteroidHitpoints.Evaluate(.3f);
        var owed = scene.Zone.Settings.AsteroidYield.Evaluate(.3f);

        uint ordinal = 0;
        void Hit(int rock, float fraction) =>
            FireControl.Extract(scene.Zone, new ChunkId(scene.Belts[0], rock), scene.Zone.Wear(new ChunkId(scene.Belts[0], rock), hp * fraction),
                ship, SimulationDice.For(scene.Zone.DropSeed, SimulationDice.OreStream, ++ordinal));

        for (var rock = 0; rock < rocks / 2; rock++) Hit(rock, 2f);
        var wholeHits = Units(bay.Cargo.Keys.Concat(scene.Zone.FloatingItems.Select(f => f.Item)), "Rock", scene);
        for (var rock = rocks / 2; rock < rocks; rock++) for (var part = 0; part < 4; part++) Hit(rock, .25f);
        var quartered = Units(bay.Cargo.Keys.Concat(scene.Zone.FloatingItems.Select(f => f.Item)), "Rock", scene) - wholeHits;

        Assert.InRange(wholeHits, 480 - 30, 480 + 30);
        Assert.InRange(quartered, 480 - 30, 480 + 30);
        Assert.Equal(3.2f, owed, 3);
    }

    [Fact]
    public void ADirectHitPaysTheShooter()
    {
        var (rig, bay) = Mining(ores: new[] { (Commodity("Rock"), 1f), (Commodity("Gold"), 1f) });
        Assert.Equal(2, FieldKinds.Yield(rig.Zone.AsteroidBelts[rig.Rock.Field].Data.Kind, default, rig.Scene.Cache).Length);
        Assert.Equal(1, Hits(rig));
        Assert.False(rig.Zone.ChunkExists(rig.Rock));
        Assert.Equal(4, Units(bay, "Rock", rig.Scene) + Units(bay, "Gold", rig.Scene));
        Assert.Empty(rig.Zone.FloatingItems);
    }

    [Fact]
    public void ABlastPaysTheShooter()
    {
        var (rig, bay) = Mining(fuse: WeaponFuse.Contact, ores: new[] { (Commodity("Rock"), 1f) });
        Hits(rig);
        Assert.False(rig.Zone.ChunkExists(rig.Rock));
        Assert.Equal(4, Units(bay, "Rock", rig.Scene));
    }

    [Fact]
    public void AMineWearsButYieldsNothing()
    {
        var (rig, bay) = Mining();
        FireControl.Detonate(rig.Zone, At(rig.Scene, rig.Rock), 6f, 1000f, DamageType.Kinetic);
        Assert.False(rig.Zone.ChunkExists(rig.Rock));
        Assert.Empty(bay.Cargo);
        Assert.Empty(rig.Zone.FloatingItems);
    }

    [Fact]
    public void AFullHoldReleasesTheOverflow()
    {
        var grit = Commodity("Grit", maxStack: 2);
        var (rig, bay) = Mining(bayWidth: 1, bayHeight: 1, ores: new[] { (grit, 1f) });
        Hits(rig);

        Assert.Equal(2, Units(bay, "Grit", rig.Scene));
        var floating = Assert.Single(rig.Zone.FloatingItems);
        Assert.Equal(2, Assert.IsType<SimpleCommodity>(floating.Item).Quantity);
        Assert.True(length(floating.Body.Position - At(rig.Scene, rig.Rock)) < 1f);

        var taker = new Ship(rig.Scene.Items, rig.Zone, Mint(rig.Scene, rig.Scene.Hull), new EntitySettings());
        rig.Zone.Admit(taker, piloted: false);
        var takerBay = Bay(rig.Scene, taker, 4, 4, "Taker");
        Assert.True(rig.Zone.TryPickUp(taker, floating.Id));
        Assert.Equal(2, Units(takerBay, "Grit", rig.Scene));
    }

    [Fact]
    public void AGoneShooterReleasesEverything()
    {
        var (rig, bay) = Mining(velocity: 50f);
        FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter);
        rig.Shooter.HeatstrokeDeath.OnNext(UniRx.Unit.Default);
        RunRig(rig, 3f);

        Assert.Empty(bay.Cargo);
        Assert.Equal(4, Units(rig.Zone.FloatingItems.Select(f => f.Item), "Rock", rig.Scene));
    }

    private (Scene Scene, Func<Zone> NewZone, Ship Shooter) Field(int rocks, float size, float variance = .5f, float yield = 4f)
    {
        var kind = Kind("Asteroid", 4f);
        var scene = BuildScene(new[] { kind }, Belt(kind,
            Enumerable.Range(0, rocks).Select(i => Rock(150f + i, i / (float) rocks, size)).ToArray()));
        Stock(scene, kind, (Commodity("Rock"), 1f), (Commodity("Gold"), 1f));
        var ship = new Ship(scene.Items, scene.Zone, Mint(scene, scene.Hull), new EntitySettings());
        Zone NewZone()
        {
            var settings = PlanetSettings();
            settings.ChunkCompositionVariance = variance;
            settings.AsteroidYield = new ExponentialLerp { Minimum = yield, Maximum = yield, Exponent = 1f };
            return new Zone(scene.Items, settings, scene.Pack, new GalaxyZone { Name = "MiningScene", Owner = null }, null);
        }
        return (scene, NewZone, ship);
    }

    private static (int Rock, int Gold)[] Break(Scene scene, Zone zone, Ship ship, int rocks, uint seed, int belt = 0) =>
        Enumerable.Range(0, rocks).Select(rock =>
        {
            var chunk = new ChunkId(scene.Belts[belt], rock);
            var before = zone.FloatingItems.Select(f => f.Item).ToArray();
            FireControl.Extract(zone, chunk, zone.Wear(chunk, 1e6f), ship, SimulationDice.For(seed, SimulationDice.OreStream, (uint) rock));
            var added = zone.FloatingItems.Select(f => f.Item).Except(before).ToArray();
            return (Units(added, "Rock", scene), Units(added, "Gold", scene));
        }).ToArray();

    [Fact]
    public void TheSameShotGivesTheSameOre()
    {
        var (scene, newZone, ship) = Field(20, .5f);
        var first = Break(scene, newZone(), ship, 20, 11);
        Assert.Equal(first, Break(scene, newZone(), ship, 20, 11));
        Assert.NotEqual(first, Break(scene, newZone(), ship, 20, 12));
    }

    [Fact]
    public void TwoBeltsOfOneSiteGiveTheSameOre()
    {
        const int rocks = 20;
        var kind = Kind("Asteroid", 4f);
        BeltSpec MakeBelt() => Belt(kind, Enumerable.Range(0, rocks).Select(i => Rock(150f + i, i / (float) rocks, .5f)).ToArray());
        var scene = BuildScene(new[] { kind }, MakeBelt(), MakeBelt());
        Stock(scene, kind, (Commodity("Rock"), 1f), (Commodity("Gold"), 1f));
        var settings = PlanetSettings();
        settings.ChunkCompositionVariance = 2f;
        settings.AsteroidYield = new ExponentialLerp { Minimum = 40f, Maximum = 40f, Exponent = 1f };
        var ship = new Ship(scene.Items, scene.Zone, Mint(scene, scene.Hull), new EntitySettings());
        Zone NewZone() => new Zone(scene.Items, settings, scene.Pack, new GalaxyZone { Name = "MiningScene", Owner = null }, null);

        Assert.NotEqual(Break(scene, NewZone(), ship, rocks, 11, belt: 0), Break(scene, NewZone(), ship, rocks, 11, belt: 1));

        var zone = NewZone();
        foreach (var key in scene.Belts) zone.AsteroidBelts[key].Data.Site = "7:belt:3";
        Assert.Equal(Break(scene, zone, ship, rocks, 11, belt: 0), Break(scene, NewZone(), ship, rocks, 11, belt: 1));
    }

    [Fact]
    public void CompositionVariesByRockAndIsDerived()
    {
        var (scene, even, ship) = Field(12, 1f, variance: 0f, yield: 600f);
        Assert.All(Break(scene, even(), ship, 12, 5), m => Assert.InRange(m.Rock, 240, 360));

        var (scene2, varied, ship2) = Field(12, 1f, variance: 2f, yield: 600f);
        var mixes = Break(scene2, varied(), ship2, 12, 5).Select(m => m.Rock).ToArray();
        Assert.True(mixes.Max() - mixes.Min() > 100);
        Assert.Equal(mixes, Break(scene2, varied(), ship2, 12, 5).Select(m => m.Rock));
    }

    private (MiningRig Rig, EquippedCargoBay Bay) Rich(WeaponFuse? fuse, float damage, uint galaxySeed = 0)
    {
        var (rig, bay) = Mining(bayWidth: 8, bayHeight: 8, damage: damage, fuse: fuse, galaxySeed: galaxySeed, rockSize: 1f,
            ores: new[] { (Commodity("Rock"), 1f), (Commodity("Gold"), 1f), (Commodity("Ice"), 1f) });
        rig.Zone.Settings.AsteroidYield = new ExponentialLerp { Minimum = 6000f, Maximum = 6000f, Exponent = 1f };
        rig.Zone.Settings.ChunkCompositionVariance = 0f;
        return (rig, bay);
    }

    private static (int, int, int)[] Payouts(MiningRig rig, EquippedCargoBay bay, int hits)
    {
        IEnumerable<ItemInstance> Held() => bay.Cargo.Keys.Concat(rig.Zone.FloatingItems.Select(f => f.Item));
        var paid = new List<(int, int, int)>();
        var before = (0, 0, 0);
        for (var shot = 0; shot < 100 && paid.Count < hits; shot++)
        {
            var landed = rig.Resolved.Count(o => o.Hit);
            FireControl.Fire(rig.Gun, rig.GunItem, rig.Shooter);
            RunRig(rig, .05f);
            if (rig.Resolved.Count(o => o.Hit) == landed) continue;
            Assert.True(rig.Zone.ChunkExists(rig.Rock));
            var held = Held().ToArray();
            var now = (Units(held, "Rock", rig.Scene), Units(held, "Gold", rig.Scene), Units(held, "Ice", rig.Scene));
            paid.Add((now.Item1 - before.Item1, now.Item2 - before.Item2, now.Item3 - before.Item3));
            before = now;
        }
        Assert.Equal(hits, paid.Count);
        return paid.ToArray();
    }

    private static int[][] Mix(IEnumerable<(int, int, int)> paid) =>
        paid.Select(p => new[] { p.Item1, p.Item2, p.Item3 }.OrderBy(n => n).ToArray()).ToArray();

    [Theory]
    [InlineData(null, 8f)]
    [InlineData(WeaponFuse.Contact, 40f)]
    public void TwoShotsInOneZonePayDifferentOre(WeaponFuse? fuse, float damage)
    {
        var (rig, bay) = Rich(fuse, damage);
        var paid = Payouts(rig, bay, 2);
        Assert.All(paid, p => Assert.True(p.Item1 + p.Item2 + p.Item3 > 100));
        Assert.NotEqual(paid[0], paid[1]);
    }

    [Theory]
    [InlineData(null, 8f)]
    [InlineData(WeaponFuse.Contact, 40f)]
    public void ADifferentRunSeedPaysDifferentOreForTheSameShot(WeaponFuse? fuse, float damage)
    {
        var (a, bayA) = Rich(fuse, damage, galaxySeed: 7);
        var (b, bayB) = Rich(fuse, damage, galaxySeed: 8);
        Assert.NotEqual(a.Zone.DropSeed, b.Zone.DropSeed);
        Assert.Equal(a.Zone.CombatSeed, b.Zone.CombatSeed);
        Assert.NotEqual(Mix(Payouts(a, bayA, 1)), Mix(Payouts(b, bayB, 1)));

        var (c, bayC) = Rich(fuse, damage, galaxySeed: 7);
        var (d, bayD) = Rich(fuse, damage, galaxySeed: 7);
        Assert.Equal(Mix(Payouts(c, bayC, 1)), Mix(Payouts(d, bayD, 1)));
    }
}
