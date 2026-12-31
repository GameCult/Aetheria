/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class MiningSensorTests : MiningFixture
{
    [Fact]
    public void SensorGainPassiveAndPingAreLive()
    {
        var s = BuildScene();
        var eyeAt = float2(0, 50);
        var nearAt = float2(30, 120);
        var farAt = float2(-150, 90);
        var observer = SpawnShip(s, eyeAt, dimSensor: true);
        var near = SpawnShip(s, nearAt, crossSection: .2f);
        var far = SpawnShip(s, farAt, crossSection: 9f);

        var nearTrace = new List<float>();
        for (var tick = 0; tick < 60; tick++)
        {
            if (tick == 5) observer.Sensor.Ping();
            Tick((near, nearAt), (far, farAt), (observer, eyeAt));
            nearTrace.Add(observer.EntityInfoGathered[near]);
        }

        Assert.InRange(observer.EntityInfoGathered[near], .05f, .8f);
        Assert.InRange(observer.EntityInfoGathered[far], .05f, .8f);
        Assert.True(nearTrace.Max() > observer.EntityInfoGathered[near] + .1f);
    }

    [Fact]
    public void ChunkInfoMatchesAnEntityHeldStill()
    {
        var kind = Kind("Asteroid", 1f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)));
        var chunk = new ChunkId(s.Belts[0], 0);
        var chunkAt = At(s, chunk);
        var eyeAt = float2(50, -150);
        var observer = SpawnShip(s, eyeAt, sensor: true);
        var cells = s.Zone.ChunkRadius(chunk) / 2f;
        var rock = SpawnShip(s, chunkAt, crossSection: kind.CrossSection * PI * cells * cells);

        for (var tick = 0; tick < 600; tick++) Tick((rock, chunkAt), (observer, eyeAt));

        var settled = observer.ChunkInfo(chunk);
        var perTick = observer.EntityInfoGathered[rock];
        Assert.InRange(settled, .12f, .9f);
        Assert.True(abs(perTick - settled) <= 1e-3f * settled);
    }

    [Fact]
    public void ChunkInfoMatchesAnEntityHeldStillUnderTwoSensors()
    {
        var kind = Kind("Asteroid", 1f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)));
        var chunk = new ChunkId(s.Belts[0], 0);
        var chunkAt = At(s, chunk);
        var eyeAt = float2(50, -150);
        var observer = SpawnShip(s, eyeAt, sensor: true, secondSensor: true);
        var cells = s.Zone.ChunkRadius(chunk) / 2f;
        var rock = SpawnShip(s, chunkAt, crossSection: kind.CrossSection * PI * cells * cells);

        for (var tick = 0; tick < 600; tick++) Tick((rock, chunkAt), (observer, eyeAt));

        var settled = observer.ChunkInfo(chunk);
        var perTick = observer.EntityInfoGathered[rock];
        Assert.InRange(settled, .12f, .9f);
        Assert.True(abs(perTick - settled) <= 2e-3f * settled);
    }

    [Fact]
    public void ChunkInfoIsCappedAtOne()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)));
        var chunk = new ChunkId(s.Belts[0], 0);
        var eyeAt = At(s, chunk) + float2(0, -30);
        var observer = SpawnShip(s, eyeAt, sensor: true);
        Tick((observer, eyeAt));
        Assert.Equal(1f, observer.ChunkInfo(chunk));
    }

    [Fact]
    public void AChunkInDarknessIsNotVisible()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f), Rock(700f, .5f)));
        var lit = new ChunkId(s.Belts[0], 0);
        var dark = new ChunkId(s.Belts[0], 1);
        Assert.Equal(0f, s.Zone.GetLight(At(s, dark)));

        var inTheDark = SpawnShip(s, At(s, dark) + float2(0, -30), sensor: true, weaponRanges: 300f);
        Tick((inTheDark, At(s, dark) + float2(0, -30)));
        Assert.Equal(0f, s.Zone.ChunkVisibility(dark));
        Assert.Equal(0f, inTheDark.ChunkInfo(dark));
        Assert.False(inTheDark.SetTarget(dark));
        Assert.True(inTheDark.Target.Value.IsNone);
        var reachable = new List<ChunkId>();
        inTheDark.VisibleChunksInReach(reachable);
        Assert.DoesNotContain(dark, reachable);

        var inTheLight = SpawnShip(s, At(s, lit) + float2(0, -30), sensor: true);
        Tick((inTheLight, At(s, lit) + float2(0, -30)));
        Assert.True(inTheLight.SetTarget(lit));
        Assert.True(inTheLight.Target.Value.Equals(new TargetRef(lit)));
    }

    [Fact]
    public void ABrighterOrBiggerChunkIsSeenFurther()
    {
        var dim = Kind("Dim", 1f);
        var bright = Kind("Bright", 2f);
        var s = BuildScene(new[] { dim, bright },
            Belt(dim, Rock(150f, 0f, .2f), Rock(150f, .25f, .8f), Rock(250f, .5f, .2f)),
            Belt(bright, Rock(150f, 0f, .2f)));
        var small = new ChunkId(s.Belts[0], 0);
        var big = new ChunkId(s.Belts[0], 1);
        var far = new ChunkId(s.Belts[0], 2);
        var brightTwin = new ChunkId(s.Belts[1], 0);

        foreach (var (chunk, kind) in new[] { (small, dim), (big, dim), (far, dim), (brightTwin, bright) })
            Assert.Equal(ExpectedVisibility(s, chunk, kind), s.Zone.ChunkVisibility(chunk), 4);

        var vSmall = s.Zone.ChunkVisibility(small);
        Assert.Equal(2f, s.Zone.ChunkVisibility(brightTwin) / vSmall, 4);
        var radiusRatio = s.Zone.ChunkRadius(big) / s.Zone.ChunkRadius(small);
        Assert.True(radiusRatio > 1.5f);
        Assert.Equal(radiusRatio * radiusRatio, s.Zone.ChunkVisibility(big) / vSmall, 3);
        var lightRatio = s.Zone.GetLight(At(s, far)) / s.Zone.GetLight(At(s, small));
        Assert.InRange(lightRatio, .01f, .9f);
        Assert.Equal(lightRatio, s.Zone.ChunkVisibility(far) / vSmall, 3);

        var eyeAt = At(s, small) + float2(0, -180);
        var observer = SpawnShip(s, eyeAt, sensor: true);
        Tick((observer, eyeAt));
        Assert.Equal(2f, observer.ChunkInfo(brightTwin) / observer.ChunkInfo(small), 3);
        Assert.False(observer.ChunkVisible(small));
        Assert.True(observer.ChunkVisible(brightTwin));
    }

    [Fact]
    public void AWornChunkDims()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)));
        var chunk = new ChunkId(s.Belts[0], 0);
        var whole = s.Zone.ChunkVisibility(chunk);
        var hitpoints = PlanetSettings().AsteroidHitpoints.Evaluate(.5f);

        Assert.False(s.Zone.Breaks(chunk, hitpoints * .5f));
        var worn = s.Zone.ChunkVisibility(chunk);
        Assert.InRange(worn, whole * .05f, whole * .95f);
        Assert.Equal(ExpectedVisibility(s, chunk, kind), worn, 4);
    }

    [Fact]
    public void ABrokenChunkIsInvisible()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)));
        var chunk = new ChunkId(s.Belts[0], 0);
        var eyeAt = At(s, chunk) + float2(0, -100);
        var observer = SpawnShip(s, eyeAt, sensor: true);
        Tick((observer, eyeAt));
        Assert.True(observer.ChunkVisible(chunk));

        Assert.True(s.Zone.Breaks(chunk, PlanetSettings().AsteroidHitpoints.Evaluate(.5f) * 2f));
        Assert.Equal(0f, s.Zone.ChunkVisibility(chunk));
        Assert.Equal(0f, observer.ChunkInfo(chunk));
        Assert.False(observer.SetTarget(chunk));
    }

    [Fact]
    public void CyclingReachIsTheLongestActiveWeaponRange()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind },
            Belt(kind, Rock(150f), Rock(length(float2(150, 100)), atan2(100f, 150f) / (2 * PI))));
        var near = new ChunkId(s.Belts[0], 0);
        var farther = new ChunkId(s.Belts[0], 1);
        var eyeAt = float2(150, -200);
        var observer = SpawnShip(s, eyeAt, sensor: true, weaponRanges: new[] { 250f, 120f, 350f });
        Tick((observer, eyeAt));

        EquippedItem Gun(float range) => observer.Equipment.Single(item => item.Data.Name == $"Gun {range}");
        var offered = new List<ChunkId>();

        Gun(350f).Enabled.Value = false;
        observer.VisibleChunksInReach(offered);
        Assert.Equal(new[] { near }, offered);

        Gun(250f).Enabled.Value = false;
        observer.VisibleChunksInReach(offered);
        Assert.Empty(offered);

        Gun(350f).Enabled.Value = true;
        observer.VisibleChunksInReach(offered);
        Assert.Equal(2, offered.Count);
        Assert.Contains(near, offered);
        Assert.Contains(farther, offered);
    }

    [Fact]
    public void ChunkTieBreakFollowsSiteNotKey()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)), Belt(kind, Rock(150f)));
        var byKey = s.Belts.OrderBy(key => key.Value, StringComparer.Ordinal).ToArray();
        s.Zone.AsteroidBelts[byKey[0]].Data.Site = "site-b";
        s.Zone.AsteroidBelts[byKey[1]].Data.Site = "site-a";
        var eyeAt = float2(150, -100);
        var observer = SpawnShip(s, eyeAt, sensor: true, weaponRanges: new[] { 400f });
        Tick((observer, eyeAt));
        var offered = new List<ChunkId>();
        observer.VisibleChunksInReach(offered);
        Assert.Equal(new[] { new ChunkId(byKey[1], 0), new ChunkId(byKey[0], 0) }, offered);

        s.Zone.AsteroidBelts[byKey[0]].Data.Site = "site-a";
        s.Zone.AsteroidBelts[byKey[1]].Data.Site = "site-b";
        observer.VisibleChunksInReach(offered);
        Assert.Equal(new[] { new ChunkId(byKey[0], 0), new ChunkId(byKey[1], 0) }, offered);
    }

    [Fact]
    public void TheChunkQueryFindsExactlyTheChunksInRange()
    {
        var kind = Kind("Asteroid", 4f);
        var rocks = Enumerable.Range(0, 12).Select(i => Rock(200f + i * 15f, i / 12f)).ToArray();
        var centre = float2(400, -250);
        var s = BuildSceneAt(centre, new[] { kind }, Belt(kind, rocks));
        var belt = s.Belts[0];
        Assert.True(s.Zone.Breaks(new ChunkId(belt, 5), 1e6f));

        var found = new List<ChunkId>();
        var sawSome = false;
        foreach (var (from, range) in new[]
                 {
                     (centre + float2(0, 0), 150f), (centre + float2(0, 0), 230f), (centre + float2(0, 0), 400f),
                     (centre + float2(220, 0), 40f), (centre + float2(-300, 50), 120f), (centre + float2(600, 0), 360f), (centre + float2(600, 0), 200f)
                 })
        {
            ChunksWithin(s, from, range, found);
            var expected = Enumerable.Range(0, rocks.Length)
                .Where(i => i != 5 && length(At(s, new ChunkId(belt, i)) - from) <= range)
                .Select(i => new ChunkId(belt, i)).ToArray();
            Assert.Equal(expected.ToHashSet(), found.ToHashSet());
            Assert.Equal(expected.Length, found.Count);
            sawSome |= expected.Length > 0;
        }
        Assert.True(sawSome);
    }

    [Fact]
    public void AChunkTargetSurvivesTheInfoPassWhileSeen()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)));
        var chunk = new ChunkId(s.Belts[0], 0);
        var eyeAt = At(s, chunk) + float2(30, -100);
        var observer = SpawnShip(s, eyeAt, sensor: true);
        Tick((observer, eyeAt));
        Assert.True(observer.SetTarget(chunk));

        for (var tick = 0; tick < 5; tick++) Tick((observer, eyeAt));
        Assert.True(observer.Target.Value.Equals(new TargetRef(chunk)));
        Assert.Equal(length(float2(30, -100)), observer.TargetRange, 3);

        observer.Deactivate();
        observer.Activate();
        Assert.True(observer.Target.Value.Equals(new TargetRef(chunk)));
    }

    [Fact]
    public void AChunkTargetIsDroppedWhenItGoesDark()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f), Rock(150f, .25f), Rock(150f, .5f)));
        var eyeAt = float2(0, 0);

        var blinded = SpawnShip(s, eyeAt, sensor: true);
        Tick((blinded, eyeAt));
        Assert.True(blinded.SetTarget(new ChunkId(s.Belts[0], 0)));
        blinded.Equipment.Single(item => item.Data.Name == "Eye").Enabled.Value = false;
        Tick((blinded, eyeAt));
        Assert.True(blinded.Target.Value.IsNone);

        var watcher = SpawnShip(s, eyeAt, sensor: true);
        Tick((watcher, eyeAt));
        var second = new ChunkId(s.Belts[0], 1);
        Assert.True(watcher.SetTarget(second));
        Tick((watcher, eyeAt));
        Assert.True(s.Zone.Breaks(second, 1e6f));
        Tick((watcher, eyeAt));
        Assert.True(watcher.Target.Value.IsNone);

        var docked = SpawnShip(s, eyeAt, sensor: true);
        Tick((docked, eyeAt));
        var third = new ChunkId(s.Belts[0], 2);
        Assert.True(docked.SetTarget(third));
        docked.Deactivate();
        Assert.True(s.Zone.Breaks(third, 1e6f));
        docked.Activate();
        Assert.True(docked.Target.Value.IsNone);
    }

    [Fact]
    public void TargetRefEquality()
    {
        var s = BuildScene();
        var ship = SpawnShip(s, float2(0, 0));
        var other = SpawnShip(s, float2(10, 0));
        var field = new CultRecordKey("field");
        var chunk = new ChunkId(field, 3);

        Assert.True(new TargetRef(chunk).Equals(new TargetRef(new ChunkId(new CultRecordKey("field"), 3))));
        Assert.Equal(new TargetRef(chunk).GetHashCode(), new TargetRef(new ChunkId(new CultRecordKey("field"), 3)).GetHashCode());
        Assert.False(new TargetRef(chunk).Equals(new TargetRef(new ChunkId(field, 4))));
        Assert.False(new TargetRef(chunk).Equals(new TargetRef(new ChunkId(new CultRecordKey("other"), 3))));

        Assert.True(new TargetRef(ship).Equals(new TargetRef(ship)));
        Assert.False(new TargetRef(ship).Equals(new TargetRef(other)));
        Assert.False(new TargetRef(ship).Equals(new TargetRef(chunk)));
        Assert.False(new TargetRef(chunk).Equals(new TargetRef(ship)));
        Assert.False(new TargetRef(ship).Equals(TargetRef.None));

        Assert.True(TargetRef.None.IsNone && new TargetRef((Entity) null).IsNone && new TargetRef((Entity) null).Equals(TargetRef.None));
        Assert.False(new TargetRef(default(ChunkId)).IsNone || new TargetRef(default(ChunkId)).Equals(TargetRef.None));
        Assert.False(new TargetRef(ship).IsNone);
        Assert.True(((object) new TargetRef(chunk)).Equals(new TargetRef(chunk)));
        Assert.Equal(TargetRef.None.GetHashCode(), new TargetRef((Entity) null).GetHashCode());
    }

    [Fact]
    public void ChunkTargetIsNeverLocked()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)));
        var chunk = new ChunkId(s.Belts[0], 0);
        var eyeAt = At(s, chunk) + float2(0, -100);
        var shooter = SpawnShip(s, eyeAt, sensor: true, weaponRanges: 300f);
        Tick((shooter, eyeAt));
        var enemy = SpawnShip(s, eyeAt + float2(0, 50));
        shooter.SetIff(enemy, true);
        shooter.EntityInfoGathered[enemy] = 1;
        shooter.Aim = float3(0, 0, 1);
        var launcher = new LockWeapon(new LockWeaponData
        {
            LockSpeed = Constant(.5f), LockAngle = Constant(180f), DirectionImpact = Constant(1f)
        }, shooter.Equipment.Single(item => item.Behaviors.Any(b => b is Weapon)));

        Assert.True(shooter.SetTarget(enemy));
        launcher.Execute(1f);
        Assert.True(launcher.Lock > 0f);

        Assert.True(shooter.SetTarget(chunk));
        launcher.Execute(1f);
        Assert.Equal(0f, launcher.Lock);
        launcher.Execute(1f);
        Assert.Equal(0f, launcher.Lock);
    }

    [Fact]
    public void AChunkTargetBearsThroughItsOwnPosition()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f, .25f), Rock(150f)));
        var ahead = new ChunkId(s.Belts[0], 0);
        var aside = new ChunkId(s.Belts[0], 1);
        var eyeAt = float2(-10, 50);
        var shooter = SpawnShip(s, eyeAt, sensor: true, weaponRanges: 300f);
        Tick((shooter, eyeAt));
        var gun = shooter.Weapons.Single();

        shooter.Aim = float3(0, 0, -1);
        Assert.True(shooter.SetTarget(ahead));
        Assert.True(gun.ArcAllowsFire && gun.StanceAllowsFire);

        Assert.True(shooter.SetTarget(aside));
        Assert.False(gun.ArcAllowsFire);
        Assert.True(gun.StanceAllowsFire);
    }

    [Fact]
    public void AChunkTargetBearsByItsPose()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f, .25f), Rock(150f)));
        var eyeAt = float2(-10, 50);
        var shooter = SpawnShip(s, eyeAt, sensor: true, weaponRanges: 300f);
        Tick((shooter, eyeAt));
        var gun = shooter.Weapons.Single();

        var ahead = FireControl.Solution(gun, shooter, new ChunkId(s.Belts[0], 0));
        var aside = FireControl.Solution(gun, shooter, new ChunkId(s.Belts[0], 1));
        Assert.True(ahead.Bears && ahead.Subject == null && !aside.Bears);

        var nearAt = float2(100, -100);
        var near = SpawnShip(s, nearAt, sensor: true, weaponRanges: 300f);
        Tick((shooter, eyeAt), (near, nearAt));
        Assert.True(FireControl.Solution(near.Weapons.Single(), near, new ChunkId(s.Belts[0], 1)).Bears);
    }

    [Fact]
    public void LaunchersDoNotCountTowardChunkReach()
    {
        var kind = Kind("Asteroid", 40f);
        var eyeAt = float2(150, -250);
        var nearAt = float2(150, -100);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f), Rock(length(nearAt), 1f + atan2(nearAt.y, nearAt.x) / (2 * PI))));
        var far = new ChunkId(s.Belts[0], 0);
        var near = new ChunkId(s.Belts[0], 1);
        var launcher = Gear("Launcher", new LockWeaponData { Range = Constant(400f), LockSpeed = Constant(.5f), LockAngle = Constant(30f), DirectionImpact = Constant(1f) });
        var gun = Gear("Gun 200", new InstantWeaponData { Range = Constant(200f) });
        s.Cache.Upsert(launcher);
        s.Cache.Upsert(gun);

        Ship Fit(params GearData[] weapons)
        {
            var ship = new Ship(s.Items, s.Zone, Mint(s, s.Hull), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(s, s.Eye)));
            foreach (var weapon in weapons) Assert.True(ship.TryEquip(Mint(s, weapon)));
            s.Zone.Admit(ship, piloted: false);
            Hold(ship, eyeAt);
            ship.Aim = float3(0, 0, 1);
            Tick((ship, eyeAt));
            return ship;
        }

        var offered = new List<ChunkId>();
        var launcherOnly = Fit(launcher);
        Assert.True(launcherOnly.ChunkVisible(far) && launcherOnly.ChunkVisible(near));
        launcherOnly.VisibleChunksInReach(offered);
        Assert.Empty(offered);

        Fit(launcher, gun).VisibleChunksInReach(offered);
        Assert.Equal(new[] { near }, offered);
    }

    [Fact]
    public void AnOfflineWeaponAddsNoReach()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind },
            Belt(kind, Rock(150f), Rock(length(float2(150, 100)), atan2(100f, 150f) / (2 * PI))));
        var near = new ChunkId(s.Belts[0], 0);
        var farther = new ChunkId(s.Belts[0], 1);
        var eyeAt = float2(150, -200);
        var observer = SpawnShip(s, eyeAt, sensor: true, weaponRanges: new[] { 250f, 350f });
        Tick((observer, eyeAt));
        var offered = new List<ChunkId>();
        observer.VisibleChunksInReach(offered);
        Assert.Equal(new[] { near, farther }, offered);

        var longGun = observer.Equipment.Single(item => item.Data.Name == "Gun 350");
        longGun.EquippableItem.Durability = 0f;
        Tick((observer, eyeAt));
        Assert.True(longGun.Enabled.Value && !longGun.Active.Value);
        observer.VisibleChunksInReach(offered);
        Assert.Equal(new[] { near }, offered);
    }

    [Fact]
    public void SetTargetRefusesALitChunkBeyondSight()
    {
        var kind = Kind("Asteroid", 1f);
        var s = BuildScene(new[] { kind }, Belt(kind, Rock(150f)));
        var chunk = new ChunkId(s.Belts[0], 0);
        var eyeAt = At(s, chunk) + float2(0, -900);
        var ship = SpawnShip(s, eyeAt, sensor: true);
        Tick((ship, eyeAt));
        Assert.True(s.Zone.ChunkVisibility(chunk) > 0f);
        Assert.InRange(ship.ChunkInfo(chunk), 1e-3f, .1f);
        Assert.False(ship.ChunkVisible(chunk));
        Assert.False(ship.SetTarget(chunk));
        Assert.True(ship.Target.Value.IsNone);
    }

    [Fact]
    public void TheChunkQueryMatchesBruteForce()
    {
        var kind = Kind("Asteroid", 4f);
        var rng = new System.Random(11);
        var rocks = Enumerable.Range(0, 400).Select(_ => Rock(200f + (float) rng.NextDouble() * 150f, (float) rng.NextDouble())).ToArray();
        var centre = float2(-700, 333);
        var s = BuildSceneAt(centre, new[] { kind }, Belt(kind, rocks), Belt(kind, Rock(600f), Rock(640f, .3f)));
        var found = new List<ChunkId>();
        int mismatches = 0, nonEmpty = 0, acrossOuterEdge = 0;
        for (var q = 0; q < 3000; q++)
        {
            var angle = (float) (rng.NextDouble() * 2 * PI);
            var fromCentre = (float) rng.NextDouble() * 900f;
            var from = centre + fromCentre * float2(cos(angle), sin(angle));
            var range = (float) rng.NextDouble() * 300f;
            ChunksWithin(s, from, range, found);
            var expected = AllChunks(s).Where(c => length(At(s, c) - from) <= range).ToArray();
            if (expected.Length != found.Count || !expected.ToHashSet().SetEquals(found)) mismatches++;
            if (expected.Length > 0) nonEmpty++;
            if (fromCentre > 350f && fromCentre - range < 350f) acrossOuterEdge++;
        }
        Assert.Equal(0, mismatches);
        Assert.True(nonEmpty > 300 && acrossOuterEdge > 300);
    }

    [Fact]
    public void ThePingArmLiftsUnsaturatedTracks()
    {
        var unsaturatedPings = 0;
        foreach (var sensitivity in new[] { 1e-5f, 1e-4f, 1e-3f, 1e-2f })
        foreach (var boost in new[] { 1e-4f, 1e-3f, 2e-2f })
        {
            var (near, far) = PingTrace(sensitivity, boost, true);
            var (nearQuiet, farQuiet) = PingTrace(sensitivity, boost, false);
            Assert.True(near.Zip(nearQuiet, (a, b) => a >= b - 1e-6f).All(x => x));
            Assert.True(far.Zip(farQuiet, (a, b) => a >= b - 1e-6f).All(x => x));
            if (near.Max() < .999f && near.Zip(nearQuiet, (a, b) => abs(a - b)).Max() > .01f) unsaturatedPings++;
            if (far.Max() < .999f && far.Zip(farQuiet, (a, b) => abs(a - b)).Max() > .01f) unsaturatedPings++;
        }
        Assert.True(unsaturatedPings > 0);
    }

    private (float[] near, float[] far) PingTrace(float sensitivity, float boost, bool ping)
    {
        var dir = Path.Combine(Temp.Path, $"ping{FixtureCount++}");
        Directory.CreateDirectory(dir);
        var cache = AetheriaStores.Open(Path.Combine(dir, "Aetheria.cc"), Path.Combine(dir, "run.cc"), catalogWritable: true);
        Caches.Add(cache);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var shape = new Shape(5, 5);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        var hull = new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = shape, Durability = 10, Mass = 1000 };
        cache.Upsert(hull);
        var eye = Gear("Eye", new SensorData
        {
            Sensitivity = Constant(sensitivity), SensitivityCurve = Falloff(), PingBoost = Constant(boost),
            PingEnergy = Constant(0f), PingRange = Constant(300f), PingCooldown = Constant(4f)
        });
        cache.Upsert(eye);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), GameSettings(), _ => { });
        var s = new Scene
        {
            Cache = cache, Items = items, Hull = hull, Eye = eye,
            Zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Ping", Owner = null }, null)
        };
        var eyeAt = float2(0, 50);
        var nearAt = float2(30, 120);
        var farAt = float2(-150, 90);
        var observer = SpawnShip(s, eyeAt, sensor: true);
        var near = SpawnShip(s, nearAt, crossSection: .2f);
        var far = SpawnShip(s, farAt, crossSection: 9f);
        var nearTrace = new float[80];
        var farTrace = new float[80];
        for (var tick = 0; tick < 80; tick++)
        {
            if (tick == 20 && ping) observer.Sensor.Ping();
            Tick((near, nearAt), (far, farAt), (observer, eyeAt));
            nearTrace[tick] = observer.EntityInfoGathered[near];
            farTrace[tick] = observer.EntityInfoGathered[far];
        }
        return (nearTrace, farTrace);
    }

    // Regression for aetheria-arena:finding:cut-v3b.s2.sensor-acos-unclamped-nan:
    // antiparallel unit vectors can dot to -1.0000001f in float32; without clamping, acos returns NaN
    // and SensitivityCurve.Evaluate(NaN) jumps from rear blind spot (0) to full forward gain.
    [Fact]
    public void AntiparallelRearBearingNeverProducesNanOrForwardGain()
    {
        var s = BuildScene();
        var rearBlind = new BezierCurve
        {
            Keys = new[] { new float4(0, 1, 0, 0), new float4(1, 0, 0, 0) }
        };
        var eyeData = s.Eye.Behaviors.OfType<SensorData>().Single();
        eyeData.Sensitivity = Constant(2f);
        eyeData.SensitivityCurve = rearBlind;
        s.Cache.Upsert(s.Eye);

        var observer = SpawnShip(s, float2(0f, 0f), sensor: true);
        var target = SpawnShip(s, float2(0f, -100f), crossSection: 1f);
        target.Update(Dt);
        Assert.True(target.Visibility > 0f, "Target must have non-zero visibility so Sensor.Execute gain is non-vacuous");
        // Sweep headings known to produce dot(forward, normalize(diff)) < -1f in float32.
        for (var i = 1; i < 360; i++)
        {
            var rad = i * (PI / 180f);
            var forward = float2(cos(rad), sin(rad));
            observer.Direction = forward;
            var behind = -forward * 100f;
            var rate = observer.Sensor.PassiveRate(100f, behind);
            Assert.False(float.IsNaN(rate), $"PassiveRate returned NaN at {i} deg");
            Assert.Equal(0f, rate, 5);

            target.Position = float3(behind.x, 0f, behind.y);
            observer.EntityInfoGathered.Clear();
            Assert.True(observer.Sensor.Execute(Dt));
            var info = observer.EntityInfoGathered[target];
            Assert.False(float.IsNaN(info), $"Sensor.Execute produced NaN at {i} deg");
            Assert.Equal(0f, info, 5);
        }
    }

    [Fact]
    public void PingBrightnessIsZeroNotNaNAfterPingEnds()
    {
        var s = BuildScene();
        var at = float2(0f, 0f);
        var observer = SpawnShip(s, at, sensor: true);

        var pingStarted = false;
        var pingEnded = false;
        observer.Sensor.OnPingStart += () => pingStarted = true;
        observer.Sensor.OnPingEnd += () => pingEnded = true;

        for (var tick = 0; tick < 600; tick++)
        {
            if (tick == 5) observer.Sensor.Ping();
            Tick((observer, at));
            Assert.False(float.IsNaN(observer.Sensor.PingBrightness), $"PingBrightness returned NaN at tick {tick}");
            Assert.InRange(observer.Sensor.PingBrightness, 0f, 1f);
        }

        Assert.True(pingStarted, "Ping never started");
        Assert.True(pingEnded, "Ping never ended");
        Assert.Equal(0f, observer.Sensor.PingBrightness);
    }

    [Fact]
    public void CoLocatedTargetProducesFinitePositivePassiveRateAndInfo()
    {
        var s = BuildScene();
        var observer = SpawnShip(s, float2(10f, 10f), sensor: true);
        var target = SpawnShip(s, float2(10f, 10f), crossSection: 1f);
        target.Update(Dt);
        Assert.True(target.Visibility > 0f);

        var rate = observer.Sensor.PassiveRate(target.Visibility, observer.Position.xz);
        Assert.True(float.IsFinite(rate) && rate > 0f, $"co-located PassiveRate={rate}");

        observer.EntityInfoGathered.Clear();
        Assert.True(observer.Sensor.Execute(Dt));
        var info = observer.EntityInfoGathered[target];
        Assert.True(float.IsFinite(info) && info > 0f, $"co-located Sensor.Execute info={info}");

        var darkRate = observer.Sensor.PassiveRate(0f, observer.Position.xz);
        Assert.True(float.IsFinite(darkRate) && darkRate == 0f, $"co-located dark PassiveRate={darkRate}");
    }
}
