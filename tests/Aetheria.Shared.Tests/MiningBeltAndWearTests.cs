/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float4 = CultMath.float4;

public sealed class MiningBeltAndWearTests : MiningFixture
{
    private const float SunStrength = 400f;
    private const float PlanetStrength = 25f;
    private const int AsteroidCount = 24;
    private const float RootDistance = 4000f;
    private const float RootPhase = 0.17f;

    private static PlanetSettings OrbitSettings() => new PlanetSettings
    {
        BodyRadius = new ExponentialCurve(),
        WellStrength = new ExponentialCurve { Multiplier = 1f, Exponent = 1f },
        RocheLimit = new ExponentialCurve { Constant = 2f },
        AsteroidSize = new ExponentialLerp { Minimum = 2f, Maximum = 9f, Exponent = 1.7f },
        AsteroidHitpoints = new ExponentialLerp { Minimum = 10f, Maximum = 300f, Exponent = 2f },
        AsteroidRespawnTime = new ExponentialLerp { Minimum = 5f, Maximum = 60f, Exponent = 1f }
    };

    private (Zone zone, CultRecordKey beltKey, Asteroid[] asteroids, PlanetSettings settings) BuildOrbitFixture()
    {
        var dir = Path.Combine(Temp.Path, $"orbit{FixtureCount++}");
        Directory.CreateDirectory(dir);
        var cache = AetheriaStores.Open(Path.Combine(dir, "Aetheria.cc"), Path.Combine(dir, "run.cc"), catalogWritable: true);
        Caches.Add(cache);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), GameSettings(), _ => { });
        var settings = OrbitSettings();

        var sunOrbitKey = cache.Upsert(new OrbitData()).Key;
        var sunKey = cache.Upsert(new PlanetData { Name = "Sun", Orbit = new CultRecordRef<OrbitData>(sunOrbitKey), Mass = SunStrength }).Key;
        var rootKey = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(sunOrbitKey), Distance = RootDistance, Phase = RootPhase }).Key;
        var planetKey = cache.Upsert(new PlanetData { Name = "Planet", Orbit = new CultRecordRef<OrbitData>(rootKey), Mass = PlanetStrength }).Key;
        var beltOrbitKey = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(rootKey), Distance = 900f, Phase = 0.42f }).Key;

        var asteroids = Enumerable.Range(0, AsteroidCount).Select(i => new Asteroid
        {
            Distance = 120f + i * 11.3f,
            Phase = frac(i * 0.6180339887f),
            Size = frac(i * 0.37f + 0.1f),
            RotationSpeed = 0.15f + i * 0.037f
        }).ToArray();

        var beltKey = cache.Upsert(new AsteroidBeltData { Orbit = new CultRecordRef<OrbitData>(beltOrbitKey), Asteroids = asteroids }).Key;
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(sunOrbitKey), new CultRecordRef<OrbitData>(rootKey), new CultRecordRef<OrbitData>(beltOrbitKey) },
            Planets = { new CultRecordRef<BodyData>(sunKey), new CultRecordRef<BodyData>(planetKey), new CultRecordRef<BodyData>(beltKey) },
            Radius = 5000f, Mass = 10000f, Time = 0
        };
        return (new Zone(items, settings, pack, new GalaxyZone { Name = "MiningBelt", Owner = null }, null), beltKey, asteroids, settings);
    }

    private static float2 OrbitPosition(double time, float distance, float phase, float strength)
    {
        var period = 2 * PI * distance / sqrt(strength);
        return OrbitData.Evaluate(frac((float) frac(time / period) + phase)) * distance;
    }

    private static float4 ExpectedPose(double time, Asteroid asteroid, float2 parentPosition, float strength, float size)
    {
        var rot = (float) (time * asteroid.RotationSpeed % (PI * 2));
        var period = 2 * PI * asteroid.Distance / sqrt(strength);
        var pos = OrbitData.Evaluate((float) frac(time / period + asteroid.Phase)) * asteroid.Distance + parentPosition;
        return float4(pos.x, pos.y, rot, size);
    }

    private static void AssertClose(float expected, float actual, float eps, string what) =>
        Assert.True(Math.Abs(expected - actual) <= eps, $"{what}: expected {expected}, got {actual} (eps {eps})");

    [Fact]
    public void ChunkPoseIsTheOrbitAtZoneTime()
    {
        var (zone, beltKey, asteroids, settings) = BuildOrbitFixture();
        double time = 0;
        foreach (var dt in new[] { 0.13f, 0.07f, 0.31f, 0.02f, 0.5f, 0.11f, 0.19f, 0.08f, 0.44f, 0.03f, 0.27f, 0.09f })
        {
            zone.Update(dt);
            time += dt;
        }
        var parentPosition = OrbitPosition(time, RootDistance, RootPhase, SunStrength);
        for (var i = 0; i < asteroids.Length; i++)
        {
            var expected = ExpectedPose(time, asteroids[i], parentPosition, PlanetStrength, settings.AsteroidSize.Evaluate(asteroids[i].Size));
            var actual = zone.ChunkPose(beltKey, i);
            AssertClose(expected.x, actual.x, 0.01f, $"asteroid {i} x");
            AssertClose(expected.y, actual.y, 0.01f, $"asteroid {i} y");
            AssertClose(expected.z, actual.z, 0.001f, $"asteroid {i} rot");
            AssertClose(expected.w, actual.w, 0.001f, $"asteroid {i} size");
        }
    }

    [Fact]
    public void ChunkRotationWrapsAtOneTurn()
    {
        var (zone, beltKey, asteroids, settings) = BuildOrbitFixture();
        zone.Update(40f);
        var parentPosition = OrbitPosition(40.0, RootDistance, RootPhase, SunStrength);
        var wrapped = 0;
        for (var i = 0; i < asteroids.Length; i++)
        {
            if (40.0 * asteroids[i].RotationSpeed > PI * 2) wrapped++;
            var expected = ExpectedPose(40.0, asteroids[i], parentPosition, PlanetStrength, settings.AsteroidSize.Evaluate(asteroids[i].Size));
            var actual = zone.ChunkPose(beltKey, i);
            AssertClose(expected.z, actual.z, 0.001f, $"asteroid {i} rot");
            Assert.InRange(actual.z, 0f, PI * 2);
        }
        Assert.True(wrapped > 0);
    }

    [Fact]
    public void ChunkPoseDoesNotDependOnUpdateCadence()
    {
        var (zoneOneStep, beltKeyA, asteroids, _) = BuildOrbitFixture();
        zoneOneStep.Update(1.0f);
        var (zoneManySteps, beltKeyB, _, _) = BuildOrbitFixture();
        for (var i = 0; i < 60; i++) zoneManySteps.Update(1f / 60f);

        for (var i = 0; i < asteroids.Length; i++)
        {
            var a = zoneOneStep.ChunkPose(beltKeyA, i);
            var b = zoneManySteps.ChunkPose(beltKeyB, i);
            AssertClose(a.x, b.x, 0.05f, $"asteroid {i} x");
            AssertClose(a.y, b.y, 0.05f, $"asteroid {i} y");
            AssertClose(a.z, b.z, 0.01f, $"asteroid {i} rot");
            AssertClose(a.w, b.w, 0.0001f, $"asteroid {i} size");
        }
    }

    [Fact]
    public void UndamagedAndDamagedSizeAreThePureCurves()
    {
        var (zone, beltKey, asteroids, settings) = BuildOrbitFixture();
        var belt = zone.AsteroidBelts[beltKey];
        Assert.Equal(settings.AsteroidSize.Evaluate(asteroids[5].Size), belt.UndamagedSize(5, settings), 4);

        var hp = settings.AsteroidHitpoints.Evaluate(asteroids[9].Size);
        var damage = hp * 0.6f;
        var expected = settings.AsteroidSize.Evaluate((hp - damage) / hp * asteroids[9].Size);
        var actual = belt.DamagedSize(9, damage, settings);
        Assert.Equal(expected, actual, 4);
        Assert.True(actual < settings.AsteroidSize.Evaluate(asteroids[9].Size));
    }

    [Fact]
    public void EvaluateBeltFillsEveryAsteroidExactlyAsChunkPoseWould()
    {
        var (zone, beltKey, asteroids, _) = BuildOrbitFixture();
        zone.Update(0.37f);
        var buffer = new float4[asteroids.Length];
        zone.EvaluateBelt(beltKey, buffer, zone.ExactTime);
        for (var i = 0; i < asteroids.Length; i++)
        {
            var expected = zone.ChunkPose(beltKey, i);
            Assert.Equal(expected.x, buffer[i].x, 4);
            Assert.Equal(expected.y, buffer[i].y, 4);
            Assert.Equal(expected.z, buffer[i].z, 4);
            Assert.Equal(expected.w, buffer[i].w, 4);
        }
    }

    [Fact]
    public void BeltRadiusIsTheFarthestAsteroidsDistance()
    {
        var (zone, beltKey, asteroids, _) = BuildOrbitFixture();
        Assert.Equal(asteroids.Max(a => a.Distance), zone.AsteroidBelts[beltKey].Radius, 4);
    }

    // ---- Wear, respawn, and ZonePack persistence ----

    private static readonly MessagePackSerializerOptions PackOptions =
        CultDocumentMessagePackSerialization.OptionsFor(typeof(ZonePack).Assembly);

    private sealed class WearFixture
    {
        public Zone Zone;
        public ItemManager Items;
        public PlanetSettings Settings;
        public CultRecordKey BeltA, BeltB, Planet;
        public Asteroid[] AsteroidsA, AsteroidsB;
    }

    private WearFixture BuildWearFixture()
    {
        var dir = Path.Combine(Temp.Path, $"wear{FixtureCount++}");
        Directory.CreateDirectory(dir);
        var cache = AetheriaStores.Open(Path.Combine(dir, "Aetheria.cc"), Path.Combine(dir, "run.cc"), catalogWritable: true);
        Caches.Add(cache);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), GameSettings(), _ => { });
        var settings = PlanetSettings();
        var rootKey = cache.Upsert(new OrbitData()).Key;
        var planetKey = cache.Upsert(new PlanetData { Name = "Planet", Orbit = new CultRecordRef<OrbitData>(rootKey), Mass = 1f }).Key;

        AsteroidBeltData MakeBelt(int count, float offset)
        {
            var orbitKey = cache.Upsert(new OrbitData { Parent = new CultRecordRef<OrbitData>(rootKey), Distance = 500f + offset }).Key;
            return new AsteroidBeltData
            {
                Orbit = new CultRecordRef<OrbitData>(orbitKey),
                Asteroids = Enumerable.Range(0, count).Select(i => new Asteroid
                {
                    Distance = 100f + i * 15f, Phase = frac(i * 0.6180339887f),
                    Size = frac(i * 0.27f + 0.15f), RotationSpeed = 0.2f + i * 0.05f
                }).ToArray()
            };
        }

        var beltAData = MakeBelt(10, 0f);
        var beltBData = MakeBelt(8, 200f);
        var beltAKey = cache.Upsert(beltAData).Key;
        var beltBKey = cache.Upsert(beltBData).Key;
        var pack = new ZonePack
        {
            Orbits = { new CultRecordRef<OrbitData>(rootKey), new CultRecordRef<OrbitData>(beltAData.Orbit.Key), new CultRecordRef<OrbitData>(beltBData.Orbit.Key) },
            Planets = { new CultRecordRef<BodyData>(beltAKey), new CultRecordRef<BodyData>(beltBKey), new CultRecordRef<BodyData>(planetKey) },
            Radius = 5000f, Mass = 10000f, Time = 0
        };
        return new WearFixture
        {
            Zone = new Zone(items, settings, pack, new GalaxyZone { Name = "Wear", Owner = null }, null),
            Items = items, Settings = settings, BeltA = beltAKey, BeltB = beltBKey, Planet = planetKey,
            AsteroidsA = beltAData.Asteroids, AsteroidsB = beltBData.Asteroids
        };
    }

    [Fact]
    public void WearAccumulatesAndDoesNotBreakUntilStrictlyOverHitpoints()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltA, 3);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[3].Size);

        Assert.False(f.Zone.Breaks(chunk, hp * 0.3f));
        Assert.False(f.Zone.Breaks(chunk, hp * 0.3f));
        Assert.True(f.Zone.ChunkRadius(chunk) < f.Zone.AsteroidBelts[f.BeltA].UndamagedSize(3, f.Settings));

        Assert.False(f.Zone.Breaks(chunk, hp - hp * 0.6f));
        Assert.True(f.Zone.ChunkExists(chunk));

        Assert.True(f.Zone.Breaks(chunk, 0.01f));
        Assert.False(f.Zone.ChunkExists(chunk));
        Assert.Equal(0f, f.Zone.ChunkRadius(chunk));
    }

    [Fact]
    public void ABrokenChunkReturnsAtItsRespawnTimeFullyHealed()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltA, 1);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[1].Size);
        var respawn = f.Settings.AsteroidRespawnTime.Evaluate(f.AsteroidsA[1].Size);

        Assert.True(f.Zone.Breaks(chunk, hp + 1f));
        foreach (var dt in new[] { respawn * 0.2f, respawn * 0.31f, respawn * 0.1f, respawn * 0.15f }) f.Zone.Update(dt);
        Assert.False(f.Zone.ChunkExists(chunk));

        f.Zone.Update(respawn * 0.3f);
        Assert.True(f.Zone.ChunkExists(chunk));
        Assert.Equal(f.Zone.AsteroidBelts[f.BeltA].UndamagedSize(1, f.Settings), f.Zone.ChunkRadius(chunk), 4);
    }

    [Fact]
    public void BrokenThenRespawnedThenWornAgainStartsFromZeroDamage()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltB, 2);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsB[2].Size);
        var respawn = f.Settings.AsteroidRespawnTime.Evaluate(f.AsteroidsB[2].Size);

        Assert.True(f.Zone.Breaks(chunk, hp * 1.5f));
        f.Zone.Update(respawn + 1f);
        Assert.True(f.Zone.ChunkExists(chunk));

        Assert.False(f.Zone.Breaks(chunk, hp * 0.4f));
        var radius = f.Zone.ChunkRadius(chunk);
        Assert.True(radius > 0f && radius < f.Zone.AsteroidBelts[f.BeltB].UndamagedSize(2, f.Settings));
    }

    [Fact]
    public void WearIsIndependentPerChunk()
    {
        var f = BuildWearFixture();
        var chunkA0 = new ChunkId(f.BeltA, 0);
        var chunkB0 = new ChunkId(f.BeltB, 0);
        var chunkA1 = new ChunkId(f.BeltA, 1);
        Assert.True(f.Zone.Breaks(chunkA0, f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[0].Size) + 1f));

        Assert.False(f.Zone.ChunkExists(chunkA0));
        Assert.True(f.Zone.ChunkExists(chunkB0) && f.Zone.ChunkExists(chunkA1));
        Assert.Equal(f.Zone.AsteroidBelts[f.BeltB].UndamagedSize(0, f.Settings), f.Zone.ChunkRadius(chunkB0), 4);
    }

    [Fact]
    public void WearSurvivesPackAndUnpack()
    {
        var f = BuildWearFixture();
        var damaged = new ChunkId(f.BeltA, 4);
        var broken = new ChunkId(f.BeltB, 3);
        var untouched = new ChunkId(f.BeltA, 5);

        Assert.False(f.Zone.Breaks(damaged, f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[4].Size) * 0.45f));
        Assert.True(f.Zone.Breaks(broken, f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsB[3].Size) + 5f));
        f.Zone.Update(1.3f);

        var damagedRadiusBefore = f.Zone.ChunkRadius(damaged);
        var pack = f.Zone.PackZone();
        Assert.True(pack.ChunkWear.Count >= 2);

        var reloaded = new Zone(f.Items, f.Settings, pack, new GalaxyZone { Name = "Reload", Owner = null }, null);
        Assert.True(reloaded.ChunkExists(untouched) && !reloaded.ChunkExists(broken) && reloaded.ChunkExists(damaged));
        Assert.Equal(damagedRadiusBefore, reloaded.ChunkRadius(damaged), 4);
    }

    [Fact]
    public void APackOmitsExpiredWear()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltA, 6);
        Assert.True(f.Zone.Breaks(chunk, f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[6].Size) + 1f));
        f.Zone.Update(f.Settings.AsteroidRespawnTime.Evaluate(f.AsteroidsA[6].Size) + 2f);
        Assert.True(f.Zone.ChunkExists(chunk));

        var pack = f.Zone.PackZone();
        Assert.False(pack.ChunkWear?.Exists(w => w.Field.Equals(chunk.Field) && w.Index == chunk.Index) ?? false);
    }

    [Fact]
    public void ARunWithoutKeySixLoadsWhole()
    {
        var f = BuildWearFixture();
        var oldShapePack = new ZonePack
        {
            Planets = { new CultRecordRef<BodyData>(f.BeltA), new CultRecordRef<BodyData>(f.BeltB) },
            Orbits = f.Zone.Orbits.Keys.ConvertToRefList(),
            Entities = new List<EntityPack>(),
            Radius = 5000f, Mass = 10000f, Time = 12.5
        };

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(6);
        MessagePackSerializer.Serialize(ref writer, oldShapePack.Planets, PackOptions);
        MessagePackSerializer.Serialize(ref writer, oldShapePack.Orbits, PackOptions);
        MessagePackSerializer.Serialize(ref writer, oldShapePack.Entities, PackOptions);
        MessagePackSerializer.Serialize(ref writer, oldShapePack.Radius, PackOptions);
        MessagePackSerializer.Serialize(ref writer, oldShapePack.Mass, PackOptions);
        MessagePackSerializer.Serialize(ref writer, oldShapePack.Time, PackOptions);
        writer.Flush();

        var loadedPack = MessagePackSerializer.Deserialize<ZonePack>(buffer.WrittenMemory, PackOptions);
        Assert.Null(loadedPack.ChunkWear);

        var zone = new Zone(f.Items, f.Settings, loadedPack, new GalaxyZone { Name = "Old", Owner = null }, null);
        Assert.True(zone.ChunkExists(new ChunkId(f.BeltA, 0)));
        Assert.Equal(zone.AsteroidBelts[f.BeltA].UndamagedSize(0, f.Settings), zone.ChunkRadius(new ChunkId(f.BeltA, 0)), 4);
    }

    [Fact]
    public void OutOfRangeChunkIndicesDoNotExist()
    {
        var f = BuildWearFixture();
        Assert.False(f.Zone.ChunkExists(new ChunkId(f.BeltA, -1)));
        Assert.False(f.Zone.ChunkExists(new ChunkId(f.BeltA, f.AsteroidsA.Length)));
    }

    [Fact]
    public void HittingABrokenChunkDoesNotUnbreakItEitherBelowOrAboveHitpoints()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltA, 4);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[4].Size);
        var respawn = f.Settings.AsteroidRespawnTime.Evaluate(f.AsteroidsA[4].Size);

        Assert.True(f.Zone.Breaks(chunk, hp + 1f));
        f.Zone.Update(respawn * 0.2f);
        Assert.False(f.Zone.Breaks(chunk, hp * 0.1f));
        Assert.False(f.Zone.ChunkExists(chunk));
        Assert.Equal(0f, f.Zone.ChunkRadius(chunk));

        f.Zone.Update(respawn * 0.3f);
        Assert.False(f.Zone.Breaks(chunk, hp + 50f));
        Assert.False(f.Zone.ChunkExists(chunk));

        f.Zone.Update(respawn * 0.45f);
        Assert.False(f.Zone.ChunkExists(chunk));

        f.Zone.Update(respawn * 0.1f);
        Assert.True(f.Zone.ChunkExists(chunk));
        Assert.Equal(f.Zone.AsteroidBelts[f.BeltA].UndamagedSize(4, f.Settings), f.Zone.ChunkRadius(chunk), 4);

        Assert.False(f.Zone.Breaks(chunk, hp * 0.9f));
        Assert.True(f.Zone.Breaks(chunk, hp * 0.2f));
        Assert.False(f.Zone.ChunkExists(chunk));
    }

    [Fact]
    public void ReHitDuringRespawnSurvivesSaveRoundTripAtTheSameAbsoluteTime()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltB, 3);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsB[3].Size);
        var respawn = f.Settings.AsteroidRespawnTime.Evaluate(f.AsteroidsB[3].Size);

        Assert.True(f.Zone.Breaks(chunk, hp + 1f));
        f.Zone.Update(respawn * 0.4f);
        Assert.False(f.Zone.Breaks(chunk, hp * 0.5f));

        var reloaded = new Zone(f.Items, f.Settings, f.Zone.PackZone(), new GalaxyZone { Name = "ReHitReload", Owner = null }, null);
        Assert.False(reloaded.ChunkExists(chunk));
        reloaded.Update(respawn * 0.59f);
        Assert.False(reloaded.ChunkExists(chunk));
        reloaded.Update(respawn * 0.02f);
        Assert.True(reloaded.ChunkExists(chunk));
        Assert.Equal(f.Zone.AsteroidBelts[f.BeltB].UndamagedSize(3, f.Settings), reloaded.ChunkRadius(chunk), 4);
    }

    [Fact]
    public void ChunkIdEqualityRequiresBothFieldAndIndex()
    {
        var f = BuildWearFixture();
        var a0 = new ChunkId(f.BeltA, 0);
        Assert.Equal(a0, new ChunkId(f.BeltA, 0));
        Assert.NotEqual(a0, new ChunkId(f.BeltA, 1));
        Assert.NotEqual(a0, new ChunkId(f.BeltB, 0));
    }

    [Fact]
    public void RespawnAndPruneBoundaryIsInclusiveOfExactlyNow()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltA, 7);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[7].Size);
        var respawn = f.Settings.AsteroidRespawnTime.Evaluate(f.AsteroidsA[7].Size);

        Assert.True(f.Zone.Breaks(chunk, hp + 1f));
        f.Zone.Update(respawn);

        Assert.True(f.Zone.ChunkExists(chunk));
        Assert.Equal(f.Zone.AsteroidBelts[f.BeltA].UndamagedSize(7, f.Settings), f.Zone.ChunkRadius(chunk), 4);
        Assert.False(f.Zone.PackZone().ChunkWear?.Exists(w => w.Field.Equals(chunk.Field) && w.Index == chunk.Index) ?? false);
    }

    [Fact]
    public void OnlyADebrisFieldHasChunks()
    {
        var f = BuildWearFixture();
        Assert.True(f.Zone.Planets.ContainsKey(f.Planet));
        Assert.False(f.Zone.ChunkExists(new ChunkId(f.Planet, 0)));
        Assert.False(f.Zone.ChunkExists(new ChunkId(new CultRecordKey(Guid.NewGuid().ToString("N")), 0)));
    }

    [Fact]
    public void AHitOnTheExactRespawnInstantLandsOnTheLiveChunk()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltA, 2);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[2].Size);
        var respawn = f.Settings.AsteroidRespawnTime.Evaluate(f.AsteroidsA[2].Size);

        Assert.True(f.Zone.Breaks(chunk, hp + 1f));
        f.Zone.Update(respawn);
        Assert.True(f.Zone.ChunkExists(chunk));
        Assert.True(f.Zone.Breaks(chunk, hp + 1f));
        Assert.False(f.Zone.ChunkExists(chunk));
    }

    [Fact]
    public void WearAfterRespawnPacksWithoutTheOldRespawnTime()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltA, 1);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[1].Size);
        var respawn = f.Settings.AsteroidRespawnTime.Evaluate(f.AsteroidsA[1].Size);

        Assert.True(f.Zone.Breaks(chunk, hp + 1f));
        f.Zone.Update(respawn + 1f);
        Assert.False(f.Zone.Breaks(chunk, hp * 0.3f));

        var packed = f.Zone.PackZone().ChunkWear.Find(w => w.Field.Equals(chunk.Field) && w.Index == 1);
        Assert.NotNull(packed);
        Assert.Equal(hp * 0.3f, packed.Damage, 4);
        Assert.Null(packed.BrokenUntil);
    }

    [Fact]
    public void ChunkPoseCarriesTheChunksWornSize()
    {
        var f = BuildWearFixture();
        var chunk = new ChunkId(f.BeltA, 3);
        var hp = f.Settings.AsteroidHitpoints.Evaluate(f.AsteroidsA[3].Size);
        var undamaged = f.Zone.ChunkPose(f.BeltA, 3).w;
        Assert.Equal(f.Zone.AsteroidBelts[f.BeltA].UndamagedSize(3, f.Settings), undamaged, 4);

        Assert.False(f.Zone.Breaks(chunk, hp * 0.6f));
        var worn = f.Zone.ChunkPose(f.BeltA, 3).w;
        Assert.Equal(f.Zone.ChunkRadius(chunk), worn, 4);
        Assert.True(worn < undamaged);

        Assert.True(f.Zone.Breaks(chunk, hp));
        Assert.Equal(0f, f.Zone.ChunkPose(f.BeltA, 3).w);
    }

    // ---- Field-kind generation & determinism ----

    [Fact]
    public void FieldKindAssignmentIsAWeightedPickByKey()
    {
        var light = Kind("Light", 1f, 1f);
        var never = Kind("Never", 1f, 0f);
        var middle = Kind("Middle", 1f, 2f);
        var heavy = Kind("Heavy", 1f, 3f);
        var s = BuildScene(new[] { light, never, middle, heavy });
        var counts = new Dictionary<string, int> { ["Light"] = 0, ["Never"] = 0, ["Middle"] = 0, ["Heavy"] = 0 };
        for (var i = 0; i < 2000; i++)
        {
            var key = $"belt-{i}";
            var picked = FieldKinds.Assign(key, s.Cache, default);
            Assert.True(picked.Key.Equals(FieldKinds.Assign(key, s.Cache, default).Key));
            counts[s.Cache.Get(picked).Name]++;
        }
        Assert.Equal(0, counts["Never"]);
        Assert.InRange(counts["Light"] / 2000f, 1f / 6 - .04f, 1f / 6 + .04f);
        Assert.InRange(counts["Middle"] / 2000f, 2f / 6 - .04f, 2f / 6 + .04f);
        Assert.InRange(counts["Heavy"] / 2000f, 3f / 6 - .04f, 3f / 6 + .04f);

        var empty = BuildScene(new[] { never });
        Assert.False(FieldKinds.Assign("belt-0", empty.Cache, default).IsSet());
    }

    [Fact]
    public void FieldKindAssignmentIsOneFunction()
    {
        var a = Kind("A", 1f, 1f);
        var b = Kind("B", 2f, 1f);
        var s = BuildScene(new[] { a, b }, Belt(null, Rock(150f)));
        var beltKey = s.Belts[0];
        var belt = (AsteroidBeltData) s.Zone.Planets[beltKey];
        Assert.True(belt.Kind.IsSet());
        Assert.True(belt.Kind.Key.Equals(FieldKinds.Assign(beltKey.Value, s.Cache, default).Key));
        var assigned = belt.Kind.Key;

        s.Cache.FlushAsync().Wait();
        s.Cache.Dispose();
        Caches.Remove(s.Cache);
        var reopened = AetheriaStores.Open(Path.Combine(s.Dir, "Aetheria.cc"), Path.Combine(s.Dir, "run.cc"), catalogWritable: true);
        Caches.Add(reopened);
        Assert.True(((AsteroidBeltData) reopened.Get(beltKey)).Kind.Key.Equals(assigned));

        reopened.Upsert(Kind("Overwhelming", 9f, 1e6f));
        Assert.False(FieldKinds.Assign(beltKey.Value, reopened, default).Key.Equals(assigned));
        var items = new ItemManager(1u, reopened, new ProvenanceLedger(), GameSettings(), _ => { });
        var reloaded = new Zone(items, PlanetSettings(), s.Pack, new GalaxyZone { Name = "ReloadKind", Owner = null }, null);
        Assert.True(((AsteroidBeltData) reloaded.Planets[beltKey]).Kind.Key.Equals(assigned));
    }

    [Fact]
    public void GenerationAssignsEveryBeltItsKind()
    {
        var belts = 0;
        for (uint seed = 1; seed <= 25 && belts < 3; seed++)
        {
            using var cache = TestCatalog.OpenCopy(Path.Combine(Temp.Path, $"gen{seed}"));
            foreach (var existing in cache.GetAll<FieldKindData>().ToArray()) { existing.GenerationWeight = 0f; cache.Upsert(existing); }
            cache.Upsert(Kind("Gen A", 1f, 1f));
            cache.Upsert(Kind("Gen B", 1f, 2f));
            cache.Upsert(Kind("Gen C", 1f, 4f));

            Galaxy galaxy;
            try { galaxy = new Galaxy(TestCasts.Wide, TestCasts.Background, cache, _ => { }, null, seed); }
            catch (Exception) { continue; }
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), GameSettings(), _ => { });
            foreach (var zone in galaxy.Zones.Take(4))
            {
                var pack = ZoneGenerator.GenerateZone(items, RestoredHullsTests.TutorialZoneSettings(), RestoredHullsTests.AuthoredPlanetSettings(), galaxy, zone, entranceStations: EntranceStationOrder.Any);
                foreach (var body in pack.Planets)
                {
                    if (!(cache.Get(body) is AsteroidBeltData belt)) continue;
                    belts++;
                    Assert.True(belt.Kind.IsSet());
                    Assert.StartsWith("Gen ", cache.Get(belt.Kind).Name);
                }
            }
        }
        Assert.True(belts > 0);
    }

    [Fact]
    public void SameSeedGivesTheSameBeltKinds()
    {
        string[] Generate(uint seed, int run)
        {
            using var cache = TestCatalog.OpenCopy(Path.Combine(Temp.Path, $"same{seed}-{run}"));
            foreach (var existing in cache.GetAll<FieldKindData>().ToArray()) { existing.GenerationWeight = 0f; cache.Upsert(existing); }
            cache.Commit(batch => batch.Upsert(typeof(FieldKindData), Kind("Gen A", 1f, 1f), new CultRecordKey("field-kind:gen-a")));
            cache.Commit(batch => batch.Upsert(typeof(FieldKindData), Kind("Gen B", 1f, 2f), new CultRecordKey("field-kind:gen-b")));
            cache.Commit(batch => batch.Upsert(typeof(FieldKindData), Kind("Gen C", 1f, 4f), new CultRecordKey("field-kind:gen-c")));
            Galaxy galaxy;
            try { galaxy = new Galaxy(TestCasts.Wide, TestCasts.Background, cache, _ => { }, null, seed); }
            catch (Exception) { return null; }
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), GameSettings(), _ => { });
            return galaxy.Zones.Take(6).SelectMany(zone =>
                    ZoneGenerator.GenerateZone(items, RestoredHullsTests.TutorialZoneSettings(), RestoredHullsTests.AuthoredPlanetSettings(), galaxy, zone, entranceStations: EntranceStationOrder.Any)
                        .Planets.Select(body => cache.Get(body)).OfType<AsteroidBeltData>().Select(belt => cache.Get(belt.Kind).Name))
                .ToArray();
        }
        for (uint seed = 1; seed <= 25; seed++)
        {
            var first = Generate(seed, 0);
            if (first == null || first.Length < 4) continue;
            for (var run = 1; run < 4; run++) Assert.Equal(first, Generate(seed, run));
            return;
        }
        Assert.Fail("no seed generated enough belts");
    }

    [Fact]
    public void AFirstLoadKindIsSavedFromACleanStore()
    {
        var kind = Kind("Asteroid", 4f);
        var s = BuildScene(new[] { kind });
        var beltOrbit = s.Cache.Upsert(new OrbitData { Parent = s.Pack.Orbits[0], Distance = 150f }).Key;
        var beltKey = s.Cache.Upsert(new AsteroidBeltData { Orbit = new CultRecordRef<OrbitData>(beltOrbit), Asteroids = new[] { Rock(150f) } }).Key;
        s.Pack.Orbits.Add(new CultRecordRef<OrbitData>(beltOrbit));
        s.Pack.Planets.Add(new CultRecordRef<BodyData>(beltKey));
        s.Cache.FlushAsync().Wait();
        s.Cache.Dispose();
        Caches.Remove(s.Cache);

        var clean = AetheriaStores.Open(Path.Combine(s.Dir, "Aetheria.cc"), Path.Combine(s.Dir, "run.cc"), catalogWritable: true);
        Caches.Add(clean);
        Assert.False(clean.IsDirty);
        Assert.False(((AsteroidBeltData) clean.Get(beltKey)).Kind.IsSet());
        var zone = new Zone(new ItemManager(1u, clean, new ProvenanceLedger(), GameSettings(), _ => { }), PlanetSettings(), s.Pack,
            new GalaxyZone { Name = "Clean", Owner = null }, null);
        var assigned = ((AsteroidBeltData) zone.Planets[beltKey]).Kind;
        Assert.True(assigned.IsSet());
        clean.FlushAsync().Wait();
        clean.Dispose();
        Caches.Remove(clean);

        var reopened = AetheriaStores.Open(Path.Combine(s.Dir, "Aetheria.cc"), Path.Combine(s.Dir, "run.cc"), catalogWritable: false);
        Caches.Add(reopened);
        Assert.True(((AsteroidBeltData) reopened.Get(beltKey)).Kind.Key.Equals(assigned.Key));
    }

    [Fact]
    public void TheShippedCatalogHasAPickableFieldKind()
    {
        using var cache = TestCatalog.OpenReadOnly();
        Assert.Contains(cache.GetAll<FieldKindData>(), kind => kind.GenerationWeight > 0f);
    }
}
