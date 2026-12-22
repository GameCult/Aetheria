/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;
using Random = CultMath.Random;

public sealed class FireControlTargetingTests : CombatFixture
{
    private static readonly (ItemRotation, float)[] SideThenForward = { (ItemRotation.Clockwise, 0f), (ItemRotation.None, 0f) };
    private static readonly (ItemRotation, float)[] SideMount = { (ItemRotation.Clockwise, 0f) };

    private static InstantWeaponData DataOf(EquippedItem weaponItem) =>
        (InstantWeaponData) weaponItem.Data.Behaviors.Single(b => b is InstantWeaponData);

    // ---- Tracking, Resolution, Thin-limb, Precision, PSpread ----

    [Fact]
    public void UnaidedTrackingFallsBackToSettingNotZero()
    {
        var e = Build(TestSettings(), SolidShape(5, 5), equipTargeting: false);
        Assert.Equal(TestSettings().UnaidedTracking, FireControl.Tracking(e.Shooter));
    }

    [Fact]
    public void TrackingIsAFloorNotACliff()
    {
        var settings = TestSettings(cellSize: 1f);
        settings.UnaidedAccuracy = 1f;
        settings.UnaidedTracking = 10f;
        var e = Build(settings, SolidShape(5, 5), damage: 5, velocity: 0, accuracy: 1, resolution: 1, equipTargeting: false, zoneName: "TrackingFloor");
        e.Items.Random = new Random(9001u);

        var hits = 0;
        e.Zone.ShotResolved.Subscribe(o => { if (o.Hit) hits++; });

        var basePosition = e.Target.Position;
        for (var i = 0; i < 30; i++)
        {
            e.Target.Position = basePosition;
            FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
            e.Target.Position = basePosition + float3(3, 0, 0);
            e.Zone.Update(.01f);
        }

        Assert.True(hits > 0);
    }

    [Fact]
    public void HigherResolutionYieldsHigherOrEqualHitProbability()
    {
        var settings = TestSettings(cellSize: 1f);
        var low = Build(settings, SolidShape(5, 5), resolution: 2f);
        var high = Build(settings, SolidShape(5, 5), resolution: 4f);

        foreach (var info in new[] { .15f, .2f, .3f, .5f, .75f, .99f })
        {
            low.Shooter.EntityInfoGathered[low.Target] = info;
            high.Shooter.EntityInfoGathered[high.Target] = info;
            var pLow = FireControl.HitProbability(low.Weapon, low.Shooter, low.Target);
            var pHigh = FireControl.HitProbability(high.Weapon, high.Shooter, high.Target);
            Assert.True(pHigh >= pLow - 1e-5f, $"at info {info}: pHigh={pHigh} pLow={pLow}");
        }

        low.Shooter.EntityInfoGathered[low.Target] = .3f;
        high.Shooter.EntityInfoGathered[high.Target] = .3f;
        Assert.True(FireControl.HitProbability(high.Weapon, high.Shooter, high.Target) > FireControl.HitProbability(low.Weapon, low.Shooter, low.Target));
    }

    [Fact]
    public void NoSellerDegradesToUnaidedInsteadOfThrowing()
    {
        var catalog = Path.Combine(Temp.Path, "noseller.cc");
        var run = Path.Combine(Temp.Path, "run.cc");
        var player = Path.Combine(Temp.Path, "player.cc");

        CultRecordRef<Faction> maker, targetingMaker;
        using (var seedCache = AetheriaStores.Open(catalog, catalogWritable: true))
        {
            seedCache.Upsert(new VerseGrammar { Revision = 1 });
            maker = seedCache.Upsert(new Faction { Name = "Maker", ShortName = "MKR" });
            targetingMaker = seedCache.Upsert(new Faction { Name = "Targeting Maker", ShortName = "TGM" });

            var hull = seedCache.Upsert(new HullData
            {
                Name = "Armed", HullType = HullType.Ship, Shape = SolidShape(5, 5), Price = 100,
                Hardpoints = { new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() } }
            });
            var gun = seedCache.Upsert(new GearData { Name = "Gun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Price = 1, Behaviors = { new InstantWeaponData() } });
            var cargo = seedCache.Upsert(new CargoBayData { Name = "Crate", Shape = new Shape(), InteriorShape = new Shape(), Price = 5 });
            var capacitor = seedCache.Upsert(new GearData { Name = "Cap", Hardpoint = HardpointType.Tool, Shape = new Shape(), Price = 1, Behaviors = { new CapacitorData() } });
            var targeting = seedCache.Upsert(new GearData { Name = "Targeting", Hardpoint = HardpointType.Tool, Shape = new Shape(), Price = 1, Behaviors = { new TargetingSystemData() } });
            var tractor = seedCache.Upsert(new GearData { Name = "Tractor", Hardpoint = HardpointType.Tool, Shape = new Shape(), Price = 1, Behaviors = { new PickupData() } });

            foreach (var (name, design, factionMaker) in new[]
                     {
                         ("Armed by Maker", hull.Key, maker), ("Gun by Maker", gun.Key, maker),
                         ("Crate by Maker", cargo.Key, maker), ("Cap by Maker", capacitor.Key, maker),
                         ("Tractor by Maker", tractor.Key, maker),
                         ("Targeting by Targeting Maker", targeting.Key, targetingMaker)
                     })
                seedCache.Upsert(new FactionProductData { Name = name, Design = new CultRecordRef<CraftedItemData>(design), Manufacturer = factionMaker });
            seedCache.FlushAsync().Wait();
        }

        using var cache = AetheriaStores.Open(catalog, run, player);
        var game = new SavedGame
        {
            InfluenceScale = 1,
            Factions = new[] { maker },
            Relationships = new[] { FactionRelationship.Neutral },
            HomeZones = new Dictionary<int, int> { { 0, 0 } },
            BossZones = new Dictionary<int, int>(),
            DiscoveredZones = new[] { 0 },
            ActionBarBindings = Array.Empty<SavedActionBarBinding>(),
            Exit = -1
        };
        var zones = new[]
        {
            new SavedZone { Name = "Zone 0", Position = float2(0, 0), AdjacentZones = Array.Empty<int>(), Factions = new[] { 0 }, Owner = 0, Contents = null }
        };
        RunSave.Commit(cache, game, zones, new ProvenanceLedger());
        var galaxy = new Galaxy(cache, cache.GetGlobal<SavedGame>(), _ => { });
        var makerFaction = cache.Get(maker);
        Assert.False(makerFaction.Allegiance.ContainsKey(targetingMaker));

        var random = new Random(1u);
        var settings = TestSettings();
        var log = new List<string>();
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, log.Add);
        var generator = new LoadoutGenerator(ref random, items, galaxy, null, makerFaction, .5f);

        var pack = generator.GenerateShipLoadout(candidate => candidate.Name == "Armed");
        Assert.NotNull(pack);
        Assert.DoesNotContain(pack.Equipment, e => (cache.Get(e.item.Data) as GearData)?.Behaviors.Any(b => b is TargetingSystemData) ?? false);
        Assert.Contains(log, l => l.Contains("targeting", StringComparison.OrdinalIgnoreCase));

        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test", Owner = null }, null);
        var entity = EntitySerializer.Unpack(items, zone, pack);
        zone.Admit(entity, piloted: false);
        zone.Update(0f);

        Assert.Null(entity.GetBehavior<TargetingSystem>());
        Assert.Equal(settings.UnaidedAccuracy, FireControl.Accuracy(entity), 4);
        Assert.Equal(settings.UnaidedTracking, FireControl.Tracking(entity), 4);
    }

    [Fact]
    public void ThinLimbCostsHitChance()
    {
        var shape = new Shape(9, 5);
        for (var x = 0; x < 5; x++)
        for (var y = 0; y < 5; y++)
            shape[new int2(x, y)] = true;
        shape[new int2(5, 2)] = true;
        for (var x = 6; x < 9; x++)
        for (var y = 1; y < 4; y++)
            shape[new int2(x, y)] = true;
        var limb = new int2(7, 2);

        float Prob(float precision, bool aimAtLimb)
        {
            var e = Build(TestSettings(cellSize: 1f), shape, precision: precision,
                markers: aimAtLimb ? new[] { (limb, 1000000f) } : null);
            if (aimAtLimb)
            {
                e.Shooter.RecordReveal(e.Target, e.Markers[0], RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), e.Markers[0].Data);
                Assert.True(e.Shooter.TrySelectTargetItem(e.Markers[0]));
            }
            return FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
        }

        var gaps = new List<(float Precision, float Gap)>();
        foreach (var precision in new[] { 1.5f, 1f, .6f })
        {
            var center = Prob(precision, false);
            var onLimb = Prob(precision, true);
            Assert.True(onLimb < center, $"precision {precision}: limb {onLimb} vs center {center}");
            gaps.Add((precision, center - onLimb));
        }
        for (var i = 1; i < gaps.Count; i++)
            Assert.True(gaps[i].Gap > gaps[i - 1].Gap);
    }

    [Fact]
    public void DestroyedItemStopsBeingAimPoint()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(6, 4),
            markers: new[] { (new int2(2, 1), 1f), (new int2(3, 1), 1f) });
        var first = e.Markers[0];
        var second = e.Markers[1];

        e.Shooter.RecordReveal(e.Target, first, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), first.Data);
        e.Shooter.RecordReveal(e.Target, second, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), second.Data);
        Assert.True(FireControl.IsRevealed(e.Shooter, first));
        Assert.True(FireControl.IsRevealed(e.Shooter, second));
        Assert.True(e.Shooter.TrySelectTargetItem(first));

        first.EquippableItem.Durability = 0f;
        Assert.False(FireControl.IsRevealed(e.Shooter, first));
        Assert.Null(e.Shooter.ResolvedTargetItem);
        Assert.True(FireControl.IsRevealed(e.Shooter, second));
    }

    [Fact]
    public void AimedItemDropsOutWhenItIsDestroyedBeforeFire()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5),
            markers: new[] { (new int2(2, 2), 1f) });
        var aimedItem = e.Markers[0];

        e.Shooter.RecordReveal(e.Target, aimedItem, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), aimedItem.Data);
        Assert.True(e.Shooter.TrySelectTargetItem(aimedItem));
        Assert.Same(aimedItem, e.Shooter.ResolvedTargetItem);

        aimedItem.EquippableItem.Durability = 0f;
        Assert.Same(aimedItem, e.Shooter.AimedAt.Item);
        Assert.Null(e.Shooter.ResolvedTargetItem);

        var shotId = FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        var shot = e.Zone.PendingShots.Single(s => s.ShotId == shotId);

        Assert.True(shot.PFire > 0f);
        Assert.Null(shot.Aimed);
    }

    [Fact]
    public void ShippedCatalogOpensAndGeneratesAnArmedHull()
    {
        using var cache = TestCatalog.OpenReadOnly(TestCatalog.Repo, out _);
        var missing = cache.Registry.AllDescriptors.FirstOrDefault(descriptor =>
            descriptor.IsGlobal &&
            AetheriaStores.CatalogTypes.Any(home => home.IsAssignableFrom(descriptor.DocumentType)) &&
            cache.AllStoredDocuments.All(stored => stored.Descriptor != descriptor));
        Assert.Null(missing);
        foreach (var data in cache.GetAll<EquippableItemData>())
        {
            StatValidation.ValidateHeatResponse(data);
            StatValidation.ValidateStatModifiers(data.Name, data.Behaviors);
            StatValidation.ValidateRoleUsage(data.Name, data.Roles, data.Behaviors);
        }
        foreach (var data in cache.GetAll<ConsumableItemData>())
        {
            StatValidation.ValidateStatModifiers(data.Name, data.Behaviors);
            StatValidation.ValidateRoleUsage(data.Name, data.Roles, data.Behaviors);
        }

        var equippable = cache.GetAll<EquippableItemData>().ToList();
        Assert.NotEmpty(equippable);
        Assert.Contains(equippable, e => e is WeaponItemData);

        var hull = cache.GetByName<HullData>("Longinus");
        Assert.NotNull(hull);

        var settings = TestCatalog.TestSettings();
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var random = new Random(1u);
        var generator = new LoadoutGenerator(ref random, items, null, null, null, .5f);
        var pack = generator.GenerateShipLoadout(candidate => candidate == hull);

        Assert.NotNull(pack);
        Assert.Contains(pack.Equipment, e => (cache.Get(e.item.Data) as GearData)?.Behaviors.Any(b => b is TargetingSystemData) ?? false);
    }

    // ---- Shot die, uniformity, determinism, zone seeds ----

    private static bool FireSynthetic(Engagement e, int shotId, float pFire, float precision = 1000f)
    {
        bool? hit = null;
        using var sub = e.Zone.ShotResolved.Subscribe(o => { if (o.ShotId == shotId) hit = o.Hit; });
        e.Zone.PendingShots.Add(new PendingShot
        {
            ShotId = shotId, Source = e.Shooter, Target = e.Target, Damage = 1f, Penetration = 0f,
            DamageSpread = 0f, DamageType = DamageType.Kinetic, PFire = pFire, Tracking = 1e6f,
            Precision = precision, TravelDirection = normalize((e.Target.Position - e.Shooter.Position).xz),
            Spread = 0f, FireRange = length((e.Target.Position - e.Shooter.Position).xz),
            FireTargetPosition = e.Target.Position, FireTargetVelocity = float3.zero,
            FireTime = e.Zone.Time, CommitTime = e.Zone.Time - 1f, ArrivalTime = e.Zone.Time - 1f
        });
        e.Zone.Update(0.001f);
        if (hit == null) throw new InvalidOperationException($"synthetic shot {shotId} did not resolve");
        return hit.Value;
    }

    private static float BisectRoll(Engagement e, int shotId)
    {
        float lo = 0f, hi = 1f;
        for (var i = 0; i < 24; i++)
        {
            var mid = (lo + hi) / 2f;
            if (FireSynthetic(e, shotId, mid)) hi = mid; else lo = mid;
        }
        return (lo + hi) / 2f;
    }

    [Fact]
    public void TheDieIsUniform()
    {
        var settings = TestSettings(cellSize: 1f);
        foreach (var zoneName in new[] { "Cut9-Alpha", "Cut9-Beta", "Cut9-Gamma", "Cut9-Delta", "Cut9-Epsilon" })
        {
            var e = Build(settings, SolidShape(5, 5), zoneName: zoneName);
            var rolls = Enumerable.Range(0, 300).Select(id => BisectRoll(e, id)).ToList();
            Assert.True(rolls.Max() - rolls.Min() > 0.2f);

            foreach (var p in new[] { .3f, .6f })
            {
                const int n = 500;
                var hits = 0;
                for (var shotId = 0; shotId < n; shotId++)
                    if (FireSynthetic(e, 1_000_000 + shotId, p)) hits++;
                Assert.True(Math.Abs(hits / (float) n - p) < 0.08f);
            }
        }
    }

    [Fact]
    public void ShotIdsDifferingOnlyInTheLowBitShareTheirDraw()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), zoneName: "Cut9-LowBit");
        var four = BisectRoll(e, 4);
        Assert.Equal(four, BisectRoll(e, 5), 5);
        var six = BisectRoll(e, 6);
        Assert.Equal(six, BisectRoll(e, 7), 5);
        Assert.NotEqual(four, six, 3);
    }

    [Fact]
    public void SameFightRollsSameThroughUnrelatedDraws()
    {
        var settings = TestSettings(cellSize: 1f);
        List<(bool hit, int2 cell)> RunFight(Action<ItemManager, int> unrelatedDraws)
        {
            var e = Build(settings, SolidShape(5, 5), damage: 10, velocity: 0, accuracy: 1, resolution: 1, precision: 1f, zoneName: "SameFight");
            var outcomes = new List<(bool, int2)>();
            e.Zone.ShotResolved.Subscribe(o => outcomes.Add((o.Hit, o.Cell)));
            for (var i = 0; i < 8; i++)
            {
                unrelatedDraws?.Invoke(e.Items, i);
                FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
                e.Zone.Update(.01f);
            }
            return outcomes;
        }

        var baseline = RunFight(null);
        var perturbed = RunFight((items, i) => { for (var k = 0; k < i * 3 + 1; k++) items.Random.NextFloat(); });
        Assert.NotEmpty(baseline);
        Assert.Equal(baseline, perturbed);
    }

    [Fact]
    public void ShotIdDecidesTheDie()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), damage: 10, velocity: 0, accuracy: 1, resolution: 1, precision: 1f, zoneName: "ShotId");
        var cells = new List<int2>();
        e.Zone.ShotResolved.Subscribe(o => { if (o.Hit) cells.Add(o.Cell); });
        for (var i = 0; i < 12; i++) { FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter); e.Zone.Update(.01f); }
        Assert.True(cells.Count > 1 && cells.Distinct().Count() > 1);
    }

    [Fact]
    public void DifferentZonesRollDifferently()
    {
        bool[] Sequence(string zoneName)
        {
            var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 3), accuracy: .5f, zoneName: zoneName);
            var p = FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
            var hits = new List<bool>();
            using var r = e.Zone.ShotResolved.Subscribe(o => hits.Add(o.Hit));
            for (var i = 0; i < 400; i++) { FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter); e.Zone.Update(0f); }
            Assert.Equal(400, hits.Count);
            Assert.True(Math.Abs(hits.Count(h => h) / 400f - p) < .08f);
            return hits.ToArray();
        }

        var a = Sequence("Rhea");
        var b = Sequence("Mimas");
        Assert.True(a.Zip(b, (x, y) => x != y).Count(d => d) / 400f > .3f);
    }

    [Fact]
    public void POnHullNeverCollapsesAboveThePrecisionCliff()
    {
        var settings = TestSettings(cellSize: 1f);
        var precisions = new[] { .1f, .3f, .6f, 1f, 1.19f, 2f, 3f, 4f, 5f, 6f, 8f, 10f, 15f, 25f, 50f, 100f, 250f, 500f, 1000f };
        var hullShape = SolidShape(6, 12);

        var samples = precisions.Select(p =>
        {
            var e = Build(settings, hullShape, precision: p, resolution: 2f);
            return (Precision: p, POnHull: FireControl.Inspect(e.Weapon, e.Shooter, e.Target).POnHull);
        }).ToList();

        foreach (var (_, pOnHull) in samples) Assert.True(pOnHull > 0.05f);
        var peakIndex = samples.Select(s => s.POnHull).ToList().IndexOf(samples.Max(s => s.POnHull));
        for (var i = peakIndex + 1; i < samples.Count; i++)
            Assert.True(samples[i].POnHull > samples[peakIndex].POnHull * 0.5f);
    }

    [Fact]
    public void TheHudShowsTheFactorsTheSimulationMultiplies()
    {
        var settings = TestSettings(cellSize: 1f);
        var checkedConfigurations = 0;
        var sawPartialSpread = false;
        var origin = float3(37, 0, -11);

        foreach (var precision in new[] { .3f, 1.19f, 5f })
        {
            var e = Build(settings, SolidShape(6, 12), precision: precision, resolution: 2f, spread: 8, weaponRange: 1000f);
            e.Shooter.Position = origin;
            e.Target.Position = origin + float3(0, 0, 100);
            e.Target.Direction = normalize(float2(.8f, .6f));

            foreach (var info in new[] { .2f, .5f, 1f })
            {
                e.Shooter.EntityInfoGathered[e.Target] = info;
                var hud = FireControl.Inspect(e.Weapon, e.Shooter, e.Target);
                var hot = FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
                Assert.True(hud.Designated && hud.InArc && hot > 0f);
                Assert.Equal(hot, hud.Accuracy * hud.PSensor * hud.PSpread * hud.POnHull, 5);
                sawPartialSpread |= hud.PSpread < .99f;
                checkedConfigurations++;
            }
            e.Shooter.EntityInfoGathered[e.Target] = 1f;

            void Closed(Func<FireControlDiagnostic, bool> gate)
            {
                var hud = FireControl.Inspect(e.Weapon, e.Shooter, e.Target);
                Assert.False(gate(hud));
                Assert.Equal(0f, FireControl.HitProbability(e.Weapon, e.Shooter, e.Target));
                checkedConfigurations++;
            }

            e.Target.Position = origin + float3(0, 0, 5000);
            Closed(d => d.Designated);
            e.Target.Position = origin + float3(0, 0, -100);
            Closed(d => d.InArc);

            e.Shooter.Position = float3(600, 0, 0);
            e.Target.Position = float3(600, 0, 500);
            var far = FireControl.Inspect(e.Weapon, e.Shooter, e.Target);
            Assert.Equal(500f, far.Range, 3);
            Assert.True(far.Designated && FireControl.HitProbability(e.Weapon, e.Shooter, e.Target) > 0f);
            checkedConfigurations++;
            e.Shooter.Position = origin;
            e.Target.Position = origin + float3(0, 0, 100);

            e.Shooter.VisibleEntities.Remove(e.Target);
            Closed(d => d.Designated);

            Assert.False(FireControl.Inspect(e.Weapon, e.Shooter, null).HasTarget);
            Assert.Equal(0f, FireControl.HitProbability(e.Weapon, e.Shooter, null));
        }
        Assert.True(sawPartialSpread);
        Assert.Equal(21, checkedConfigurations);
    }

    [Fact]
    public void GatedOutHitProbabilityAllocatesNothing()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(6, 12), precision: 1.19f, weaponRange: 1000f);
        e.Target.Position = e.Shooter.Position + float3(0, 0, 5000);

        for (var i = 0; i < 100; i++) FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sum = 0f;
        for (var i = 0; i < 1000; i++) sum += FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0f, sum);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void PSpreadIsTheSilhouettesShareOfTheSpreadCone()
    {
        const float halfExtent = 5f, halfCone = 5f;
        float At(float range)
        {
            var e = Build(TestSettings(cellSize: 2f), SolidShape(5, 3), spread: 2 * halfCone, targetRange: range);
            return FireControl.Inspect(e.Weapon, e.Shooter, e.Target).PSpread;
        }

        var fills = halfExtent / (float) Math.Tan(halfCone * Math.PI / 180);
        var half = halfExtent / (float) Math.Tan(halfCone / 2 * Math.PI / 180);
        Assert.Equal(1f, At(fills), 2);
        Assert.Equal(.5f, At(half), 2);
        Assert.Equal(1f, At(fills / 3), 2);
        Assert.True(At(half * 2) < At(half));
    }

    // ---- Shot authority, commit/arrival, jink, leaving target, snapshot, shield ----

    [Fact]
    public void RollsAreSeeded()
    {
        List<(bool Hit, bool Shielded, int2 Cell)> Run(uint seed)
        {
            var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), accuracy: .6f, precision: .5f, zoneName: "Seeded");
            e.Items.Random = new Random(seed);
            var results = new List<(bool, bool, int2)>();
            e.Zone.ShotResolved.Subscribe(outcome => results.Add((outcome.Hit, outcome.Shielded, outcome.Cell)));
            for (var i = 0; i < 50; i++)
            {
                FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
                FireControl.Step(e.Zone, 0f);
            }
            return results;
        }

        Assert.Equal(Run(777u), Run(777u));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    public void AShotProvokes(float accuracy)
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), accuracy: accuracy, precision: .5f);
        Assert.Null(e.Target.IffOverride(e.Shooter));

        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        FireControl.Step(e.Zone, 0f);

        Assert.True(e.Target.IffOverride(e.Shooter));
    }

    [Fact]
    public void ProbabilityFollowsInputs()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), accuracy: .8f, resolution: 1f, spread: 0f, targetRange: 100, weaponRange: 200);

        e.Shooter.EntityInfoGathered[e.Target] = 0f;
        Assert.Equal(0f, FireControl.HitProbability(e.Weapon, e.Shooter, e.Target));

        e.Shooter.EntityInfoGathered[e.Target] = .2f;
        var low = FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
        e.Shooter.EntityInfoGathered[e.Target] = .6f;
        var mid = FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
        e.Shooter.EntityInfoGathered[e.Target] = 1f;
        var full = FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
        Assert.True(low < mid && mid <= full && full > 0f);

        e.Target.Position = e.Shooter.Position + float3(0, 0, 500);
        Assert.Equal(0f, FireControl.HitProbability(e.Weapon, e.Shooter, e.Target));
        e.Target.Position = e.Shooter.Position + float3(0, 0, 100);

        DataOf(e.WeaponItem).Spread = Constant(0f);
        e.Weapon.Execute(0f);
        var noSpread = FireControl.HitProbability(e.Weapon, e.Shooter, e.Target);
        DataOf(e.WeaponItem).Spread = Constant(60f);
        e.Weapon.Execute(0f);
        Assert.True(FireControl.HitProbability(e.Weapon, e.Shooter, e.Target) < noSpread);

        var unaided = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), accuracy: .8f, resolution: 1f, targetRange: 100, weaponRange: 200, equipTargeting: false);
        Assert.Equal(unaided.Items.GameplaySettings.UnaidedAccuracy, FireControl.HitProbability(unaided.Weapon, unaided.Shooter, unaided.Target), 3);
    }

    [Theory]
    [InlineData(100f, 0f)]
    [InlineData(0f, 100f)]
    public void CombatNeverDrawsFromTheSharedStream(float x, float z)
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), accuracy: 1, resolution: 1, shooterPosition: float3.zero);
        e.Target.Position = float3(x, 0, z);

        const uint seed = 4242u;
        var expected = new Random(seed).NextFloat();
        e.Items.Random = new Random(seed);
        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        FireControl.Step(e.Zone, 0f);

        Assert.Equal(expected, e.Items.Random.NextFloat());
    }

    [Fact]
    public void ShotResolvesOnArrival()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), damage: 100, velocity: 10, targetRange: 50);
        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        var before = e.Target.Hull.Durability;

        e.Zone.Update(4f);
        Assert.Equal(before, e.Target.Hull.Durability);
        e.Zone.Update(.55f);
        Assert.Equal(before, e.Target.Hull.Durability);
        e.Zone.Update(1f);
        Assert.True(e.Target.Hull.Durability < before);
    }

    [Fact]
    public void DeadEntityStopsTakingShots()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), damage: 100, velocity: 10, targetRange: 50);
        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        var before = e.Target.Hull.Durability;

        e.Zone.Remove(e.Target);
        e.Zone.Update(10f);

        Assert.Equal(before, e.Target.Hull.Durability);
        SafeAssert.NoShots(e.Zone);
    }

    [Fact]
    public void OutcomeCommitsBeforeImpact()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), velocity: 10, targetRange: 50);
        var commits = new List<float>();
        var resolves = new List<float>();
        e.Zone.ShotCommitted.Subscribe(_ => commits.Add(e.Zone.Time));
        e.Zone.ShotResolved.Subscribe(_ => resolves.Add(e.Zone.Time));

        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        for (var i = 0; i < 100; i++) e.Zone.Update(.1f);

        Assert.Single(commits);
        Assert.Single(resolves);
        Assert.Equal(e.Items.GameplaySettings.CommitHorizon, resolves[0] - commits[0], 2);
    }

    [Fact]
    public void EvasionCountsUntilCommitAndNotAfter()
    {
        bool RunWithJink(float jinkTime)
        {
            var e = Build(TestSettings(commitHorizon: .5f, cellSize: 1f), SolidShape(5, 5), damage: 10, velocity: 10, tracking: 1f, targetRange: 50);
            e.Zone.Update(2.5f);
            e.Target.Velocity = float2(4, 0);
            FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
            var t = 0f;
            const float dt = .05f;
            var jinked = false;
            var before = e.Target.Hull.Durability;
            while (t < 6f && e.Zone.PendingShots.Count > 0)
            {
                if (!jinked && t >= jinkTime) { e.Target.Position += float3(50, 0, 0); jinked = true; }
                e.Zone.Update(dt);
                t += dt;
            }
            return e.Target.Hull.Durability < before;
        }

        Assert.False(RunWithJink(1f));
        Assert.True(RunWithJink(4.6f));
    }

    [Fact]
    public void ShortFlightCommitsAtFire()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), velocity: 0, damage: 10);
        var order = new List<string>();
        e.Zone.ShotCommitted.Subscribe(_ => order.Add("committed"));
        e.Zone.ShotResolved.Subscribe(_ => order.Add("resolved"));

        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        e.Zone.Update(.016f);

        Assert.Equal(new[] { "committed", "resolved" }, order);
        SafeAssert.NoShots(e.Zone);
    }

    [Fact]
    public void OutcomeIsSnapshotNotReread()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), damage: 10, velocity: 10, targetRange: 50);
        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        var before = e.Target.Hull.Durability;

        e.Zone.Update(2f);
        DataOf(e.WeaponItem).Damage = Constant(99999f);
        e.Weapon.Execute(0f);
        Assert.Equal(99999f, e.Weapon.Damage, 1);

        e.Zone.Update(4f);
        var dealt = before - e.Target.Hull.Durability;
        Assert.True(dealt > 0f && dealt < 100f);
    }

    [Fact]
    public void AimedHitLandsOnSelectedItem()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), damage: 50, velocity: 0, precision: 1000, penetration: 5,
            markers: new[] { (new int2(2, 2), 1f) }, zoneName: "Test");
        var aimedItem = e.Markers[0];

        e.Shooter.RecordReveal(e.Target, aimedItem, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), aimedItem.Data);
        Assert.True(e.Shooter.TrySelectTargetItem(aimedItem));

        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        e.Zone.Update(.1f);

        Assert.True(aimedItem.EquippableItem.Durability < 1f);
    }

    [Fact]
    public void ShieldTakesHit()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), damage: 50, velocity: 0, equipShield: true, shieldCapacity: 1000f, chargeShield: true);
        Assert.True(e.Target.Shield.CanTakeHit(DamageType.Kinetic, 50));

        var beforeHull = e.Target.Hull.Durability;
        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        e.Zone.Update(.1f);

        Assert.Equal(beforeHull, e.Target.Hull.Durability);
    }

    [Fact]
    public void ShotAtTargetThatLeavesResolvesAsMiss()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 3), velocity: 20, targetRange: 100f);
        ShotOutcome committed = null, resolved = null;
        var commits = 0;
        using var c = e.Zone.ShotCommitted.Subscribe(o => { committed = o; commits++; });
        using var r = e.Zone.ShotResolved.Subscribe(o => resolved = o);

        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        e.Zone.Update(4.7f);
        Assert.NotNull(committed);
        Assert.True(committed.Hit);
        Assert.Null(resolved);
        Assert.Equal(.3f, committed.ArrivalIn, 3);

        e.Zone.Remove(e.Target);
        e.Zone.Update(1f);

        Assert.NotNull(resolved);
        Assert.Equal(committed.ShotId, resolved.ShotId);
        Assert.False(resolved.Hit);
        Assert.True(committed.Hit);
        Assert.Equal(1, commits);
    }

    [Fact]
    public void ShotAtTargetThatLeavesBeforeCommitCommitsAsAMiss()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 3), velocity: 20, targetRange: 100f, equipShield: true, chargeShield: true);
        var committed = new List<ShotOutcome>();
        var resolved = new List<ShotOutcome>();
        using var c = e.Zone.ShotCommitted.Subscribe(committed.Add);
        using var r = e.Zone.ShotResolved.Subscribe(resolved.Add);

        var shotId = FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        e.Zone.Update(1f);
        SafeAssert.Empty(committed);

        e.Zone.Remove(e.Target);
        e.Zone.Update(1f);

        foreach (var outcome in new[] { SafeAssert.Only(committed), SafeAssert.Only(resolved) })
        {
            Assert.Equal(shotId, outcome.ShotId);
            Assert.False(outcome.Hit);
            Assert.False(outcome.Shielded);
            Assert.False(outcome.ShieldBroken);
        }
        SafeAssert.NoShots(e.Zone);
    }

    [Fact]
    public void AFittedTargetingSystemForgivesAJink()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 3), velocity: 20);
        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        e.Zone.Update(1f);
        e.Target.Position += float3(5, 0, 0);

        var shot = e.Zone.PendingShots.Single();
        var p = FireControl.DeviationProbability(shot, e.Zone.Time, out var deviation);
        Assert.Equal(5f, deviation, 3);
        Assert.True(p > .99f);
    }

    [Fact]
    public void ADamageOverrideIsWhatTheShotCarries()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 3), damage: 5, velocity: 20);
        var full = FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        var partial = FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter, damageOverride: .5f);

        Assert.Equal(5f, e.Zone.PendingShots.Single(s => s.ShotId == full).Damage);
        Assert.Equal(.5f, e.Zone.PendingShots.Single(s => s.ShotId == partial).Damage);
    }

    // ---- Arc, Mount Rotation, AI Reveal/Claim Selection, Intercept Lead ----

    [Fact]
    public void PointBlankBearingAlwaysBears()
    {
        var e = Build(TestSettings(), SolidShape(3, 3), equipTargeting: false);
        e.Shooter.Position = float3(5, 0, 5);
        e.Target.Position = e.Shooter.Position;

        Assert.True(FireControl.InArc(e.WeaponItem, e.Target.Position - e.Shooter.Position));
        Assert.True(e.Weapon.ArcAllowsFire);
    }

    [Fact]
    public void WeaponArcAllowsFireReflectsRealBearing()
    {
        var e = Build(TestSettings(firingArc: 60), SolidShape(3, 3), equipTargeting: false, shooterPosition: float3.zero);
        e.Target.Position = float3(100, 0, 0);
        e.Shooter.Aim = float3(0, 0, -1);
        Assert.False(e.Weapon.ArcAllowsFire);

        e.Target.Position = float3(0, 0, 100);
        e.Shooter.Aim = float3(0, 0, 1);
        Assert.True(e.Weapon.ArcAllowsFire);
    }

    [Fact]
    public void ArcFollowsMountRotation()
    {
        var r = BuildRig(mounts: new[] { (ItemRotation.None, 0f), (ItemRotation.Clockwise, 0f) }, firingArc: 120f);
        var forward = r.Guns[0].Item;
        var starboard = r.Guns[1].Item;

        Assert.True(FireControl.InArc(forward, float3(0, 0, 1)));
        Assert.False(FireControl.InArc(forward, float3(1, 0, 0)));
        Assert.True(FireControl.InArc(starboard, float3(1, 0, 0)));
        Assert.False(FireControl.InArc(starboard, float3(0, 0, 1)));
    }

    [Fact]
    public void ArcBoundaryIsHalfWidth()
    {
        var r = BuildRig(mounts: new[] { (ItemRotation.None, 0f) }, firingArc: 120f);
        float3 AtAngle(float deg) => float3(sin(radians(deg)), 0, cos(radians(deg)));

        Assert.True(FireControl.InArc(r.Gun.Item, AtAngle(59)));
        Assert.False(FireControl.InArc(r.Gun.Item, AtAngle(61)));
    }

    [Fact]
    public void ArcIsPlanar()
    {
        var r = BuildRig(mounts: new[] { (ItemRotation.None, 0f) }, firingArc: 120f);
        Assert.True(FireControl.InArc(r.Gun.Item, float3(0, 1000, 1)));
    }

    [Fact]
    public void HardpointOverrideBeatsDefault()
    {
        var r = BuildRig(mounts: new[] { (ItemRotation.None, 360f), (ItemRotation.None, 0f) }, firingArc: 120f);
        float3 AtAngle(float deg) => float3(sin(radians(deg)), 0, cos(radians(deg)));

        Assert.True(FireControl.InArc(r.Guns[0].Item, AtAngle(170)));
        Assert.False(FireControl.InArc(r.Guns[1].Item, AtAngle(170)));
        Assert.True(FireControl.InArc(r.Guns[1].Item, AtAngle(5)));
    }

    private Rig BuildCombatEncounter(float3 targetOffset, float projectileSpeed = 0f, bool twoTargetGuns = false, bool well = false)
    {
        var r = BuildRig(damage: 10f, range: 1000f, targetRange: 10f, minHit: 0f, velocity: projectileSpeed,
            equipTargeting: false, twoTargetGuns: twoTargetGuns, well: well, firingArc: 120f);
        r.Shooter.Position = float3.zero;
        r.Target.Position = targetOffset;
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        return r;
    }

    private static GearData ClaimedDesign(string name, float damage, float range = 1000f, float? effective = null, float end = 0f) => new GearData
    {
        Name = name,
        Behaviors =
        {
            new InstantWeaponData
            {
                Damage = new PerformanceStat { Min = 0, Max = damage }, Count = Constant(1),
                Cooldown = Constant(1), Range = new PerformanceStat { Min = 0, Max = range },
                MinRange = Constant(0),
                EffectiveRange = effective.HasValue ? Constant(effective.Value) : Constant(float.PositiveInfinity),
                DamageAtMaxRange = end
            }
        }
    };

    [Fact]
    public void CombatStateStepsHeadless()
    {
        var r = BuildCombatEncounter(float3(0, 0, 10));
        var ex = Record.Exception(() => { r.Zone.Update(1f); r.Zone.Update(1f); });
        Assert.Null(ex);
        Assert.True(r.Shooter.Weapons.Single().Firing);
    }

    [Fact]
    public void TheAIAimsOnlyAtWhatItSaw()
    {
        var r = BuildCombatEncounter(float3(0, 0, 10));
        var targetGun = r.Target.Equipment.Single(x => x.Behaviors.Any(b => b is Weapon));

        r.Zone.Update(1f);
        r.Zone.Update(1f);
        Assert.Null(r.Shooter.AimedAt.Item);

        r.Shooter.RecordReveal(r.Target, targetGun, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), targetGun.Data);
        r.Zone.Update(1f);
        Assert.Same(targetGun, r.Shooter.AimedAt.Item);

        targetGun.EquippableItem.Durability = 0f;
        r.Zone.Update(1f);
        Assert.Null(r.Shooter.AimedAt.Item);
    }

    [Fact]
    public void TheAIChoosesFromWhatItBelieves()
    {
        var r = BuildCombatEncounter(float3(0, 0, 10));
        var targetGun = r.Target.Equipment.Single(x => x.Behaviors.Any(b => b is Weapon));

        r.Target.Claim(targetGun, new GearData { Name = "NotAGun" });
        r.Shooter.RecordReveal(r.Target, targetGun, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(targetGun));
        r.Zone.Update(1f);
        r.Zone.Update(1f);
        Assert.Null(r.Shooter.AimedAt.Item);

        r.Target.Claim(targetGun, null);
        r.Shooter.RecordReveal(r.Target, targetGun, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(targetGun));
        r.Zone.Update(1f);
        Assert.Same(targetGun, r.Shooter.AimedAt.Item);
    }

    [Fact]
    public void AWeakerGunClaimedAsAStrongerDesignIsChosen()
    {
        var r = BuildCombatEncounter(float3(0, 0, 10), twoTargetGuns: true);
        var strong = r.Target.Equipment.Single(x => x.Data.Name == "Gun");
        var weak = r.Target.Equipment.Single(x => x.Data.Name == "WeakGun");

        void See()
        {
            r.Shooter.RecordReveal(r.Target, strong, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(strong));
            r.Shooter.RecordReveal(r.Target, weak, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(weak));
            r.Zone.Update(1f);
            r.Zone.Update(1f);
        }

        See();
        Assert.Same(strong, r.Shooter.AimedAt.Item);

        r.Target.Claim(strong, ClaimedDesign("Pea", 2f));
        r.Target.Claim(weak, ClaimedDesign("Cannon", 90f));
        See();
        Assert.Same(weak, r.Shooter.AimedAt.Item);
    }

    [Fact]
    public void TheAIRanksClaimsAtTheTargetsDistance()
    {
        var r = BuildCombatEncounter(float3(0, 0, 10), twoTargetGuns: true);
        var strong = r.Target.Equipment.Single(x => x.Data.Name == "Gun");
        var weak = r.Target.Equipment.Single(x => x.Data.Name == "WeakGun");

        r.Target.Claim(strong, ClaimedDesign("Dart", 10f, range: 12f, effective: 0f));
        r.Target.Claim(weak, ClaimedDesign("Slug", 5f));
        r.Shooter.RecordReveal(r.Target, strong, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(strong));
        r.Shooter.RecordReveal(r.Target, weak, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(weak));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.Same(weak, r.Shooter.AimedAt.Item);
    }

    [Fact]
    public void ADrawnShipRidesTheFieldAtItsDrawnPosition()
    {
        var r = BuildRig(well: true, shipLayerHeight: 2.5f);
        var ship = r.Shooter;
        var zone = r.Zone;
        ship.Position = float3(200, 0, 0);
        zone.Update(1f);
        ship.Velocity = float2(100, 0);
        const float lead = .1f;

        var drawn = DrawAhead.Position(ship, lead);
        Assert.Equal(ship.Position.x + 100 * lead, drawn.x, 4);
        Assert.Equal(zone.GetHeight(float2(drawn.x, drawn.z)) + 2.5f, drawn.y, 4);
        Assert.Equal(zone.GetHeight(float2(ship.Position.x, ship.Position.z)) + 2.5f, ship.Position.y, 4);
        Assert.True(abs(drawn.y - ship.Position.y) > .1f);

        var still = DrawAhead.Position(ship, 0f);
        Assert.Equal(ship.Position, still);

        var child = new Ship(r.Items, zone, ship.Hull, new EntitySettings()) { Position = float3(-500, 7, 300), Velocity = float2(-30, 40), Parent = ship };
        var carried = DrawAhead.Position(child, lead);
        Assert.Equal(drawn.x, carried.x, 4);
        Assert.Equal(drawn.y, carried.y, 4);
        Assert.Equal(drawn.z, carried.z, 4);
    }

    [Fact]
    public void TheAIMeasuresTheTargetOnTheGroundPlane()
    {
        var r = BuildCombatEncounter(float3(0, 0, 600), twoTargetGuns: true, well: true);
        var strong = r.Target.Equipment.Single(x => x.Data.Name == "Gun");
        var weak = r.Target.Equipment.Single(x => x.Data.Name == "WeakGun");
        r.Zone.Update(1f);
        var planar = length((r.Target.Position - r.Shooter.Position).xz);
        var space = length(r.Target.Position - r.Shooter.Position);
        Assert.True(space - planar > 4f);

        r.Target.Claim(strong, ClaimedDesign("Dart", 100f, range: (planar + space) / 2f, effective: planar));
        r.Target.Claim(weak, ClaimedDesign("Slug", 5f));
        r.Shooter.RecordReveal(r.Target, strong, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(strong));
        r.Shooter.RecordReveal(r.Target, weak, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(weak));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.Same(strong, r.Shooter.AimedAt.Item);
    }

    [Fact]
    public void TheAIHoldsAtItsEffectiveRange()
    {
        var r = BuildRig(damage: 10f, range: 1000f, effective: 500f, targetRange: 10f, minHit: 0f, equipTargeting: false);
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        r.Zone.Update(1f);
        r.Zone.Update(1f);
        var agent = r.Zone.Agents.Single();
        var state = (CombatState) typeof(Agent).GetField("_currentState", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(agent);
        Assert.InRange(state.OptimumRange, 500f - 1000f / 32f, 500f + 1000f / 32f);
    }

    [Fact]
    public void TheAIRanksByTheDesignNotTheTargetsLiveGun()
    {
        var r = BuildCombatEncounter(float3(0, 0, 10), twoTargetGuns: true);
        var strong = r.Target.Equipment.Single(x => x.Data.Name == "Gun");
        var weak = r.Target.Equipment.Single(x => x.Data.Name == "WeakGun");
        var strongData = (InstantWeaponData) strong.Data.Behaviors.Single(b => b is InstantWeaponData);
        r.Target.Resolver.AttachModifier(strong, strongData.Damage, "worn", StatModifierType.Multiplier, .01f);

        r.Shooter.RecordReveal(r.Target, strong, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(strong));
        r.Shooter.RecordReveal(r.Target, weak, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(weak));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.True(strong.Behaviors.OfType<Weapon>().Single().RangeDamagePerSecond(10f) < weak.Behaviors.OfType<Weapon>().Single().RangeDamagePerSecond(10f));
        Assert.Same(strong, r.Shooter.AimedAt.Item);
    }

    [Fact]
    public void EqualClaimsAreTakenInTheTargetsEquipmentOrder()
    {
        var r = BuildCombatEncounter(float3(0, 0, 10), twoTargetGuns: true);
        var first = r.Target.Equipment.Single(x => x.Data.Name == "Gun");
        var second = r.Target.Equipment.Single(x => x.Data.Name == "WeakGun");
        Assert.True(r.Target.Equipment.IndexOf(first) < r.Target.Equipment.IndexOf(second));
        var design = ClaimedDesign("Twin", 5f);
        r.Target.Claim(first, design);
        r.Target.Claim(second, design);

        r.Shooter.RecordReveal(r.Target, second, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(second));
        r.Shooter.RecordReveal(r.Target, first, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), r.Target.ClaimOf(first));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.Equal(new[] { first, second }, r.Shooter.RevealedWeapons(r.Target).Select(x => x.Item).ToArray());
        Assert.Same(first, r.Shooter.AimedAt.Item);
    }

    [Fact]
    public void CombatAimsAtTheInterceptAndTurnsTowardIt()
    {
        var r = BuildCombatEncounter(float3(10, 0, 10));
        var direction = r.Shooter.Direction;

        r.Zone.Update(1f);
        r.Zone.Update(1f);

        var bearing = normalize(r.Target.Position.xz - r.Shooter.Position.xz);
        Assert.True(dot(normalize(r.Shooter.Aim.xz), bearing) > .999f);
        Assert.Equal(direction, r.Shooter.Direction);
        Assert.Equal(Steering.Toward(r.Shooter, r.Shooter.Aim.xz), r.Shooter.Turn);
        Assert.True(abs(r.Shooter.Turn) > .5f);
    }

    [Fact]
    public void CombatLeadsAMovingTarget()
    {
        var r = BuildCombatEncounter(float3(0, 0, 100), projectileSpeed: 20f);
        r.Zone.Update(1f);

        r.Target.Position = float3(0, 0, 100);
        r.Target.Velocity = float2(4, 0);
        var weapon = r.Shooter.Weapons.Single();
        var intercept = normalize((FireControl.PredictedIntercept(weapon, r.Shooter, r.Target) - r.Shooter.Position).xz);
        var bearing = normalize(r.Target.Position.xz - r.Shooter.Position.xz);
        Assert.True(dot(intercept, bearing) < cos(radians(5f)));

        r.Zone.Update(1f);
        Assert.True(dot(normalize(r.Shooter.Aim.xz), intercept) > .9999f);
        Assert.Equal(Steering.Toward(r.Shooter, intercept), r.Shooter.Turn);
        Assert.True(r.Shooter.Turn > 0f);
    }

    [Fact]
    public void AMinionThatLosesItsTargetStopsTurning()
    {
        var r = BuildCombatEncounter(float3(10, 0, 10));
        r.Zone.Update(1f);
        r.Zone.Update(1f);
        Assert.True(abs(r.Shooter.Turn) > .5f);

        r.Shooter.SetTarget(TargetRef.None);
        r.Zone.Update(1f);
        r.Zone.Update(1f);
        Assert.Equal(0f, r.Shooter.Turn);
    }

    // ---- Per-weapon AI, turret, doctrine, forecast & PilotView readouts ----

    [Fact]
    public void CombatDecidesEachWeaponOfAGroupForItself()
    {
        var r = BuildRig(SideThenForward);
        var group = r.Shooter.WeaponGroups.Single(g => g.weapons.Count == 2).weapons;
        Assert.True(ReferenceEquals(group[0], r.Guns[0].Weapon));
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.False(r.Guns[0].Weapon.Firing);
        Assert.True(r.Guns[1].Weapon.Firing);
    }

    [Fact]
    public void CombatFiresAFusedWeaponAtADesignatedTargetOutOfArc()
    {
        var r = BuildRig(SideThenForward, fuse: WeaponFuse.Proximity, blast: 4f);
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.True(r.Guns[0].Weapon.Firing);
        Assert.True(r.Guns[1].Weapon.Firing);
    }

    [Fact]
    public void ATurretFiresAFusedWeaponAtADesignatedTargetOutOfArc()
    {
        var r = BuildRig(SideMount, fuse: WeaponFuse.Proximity, blast: 4f, turret: true);
        r.Zone.Update(1f);
        r.Zone.Update(1f);
        Assert.True(r.Gun.Weapon.Firing);
    }

    [Theory]
    [InlineData(.6f, false)]
    [InlineData(.4f, true)]
    public void ATurretKeepsTheGlobalHitProbabilityThresholdForADirectHitWeapon(float minHit, bool fires)
    {
        var r = BuildRig(accuracy: .5f, minHit: minHit, turret: true);
        var p = FireControl.HitProbability(r.Gun.Weapon, r.Shooter, r.Target);
        Assert.True(p > .4f && p < .6f);

        r.Zone.Update(1f);
        r.Zone.Update(1f);
        Assert.Equal(fires, r.Gun.Weapon.Firing);
    }

    [Theory]
    [InlineData(.005f, false)]
    [InlineData(-.005f, true)]
    public void ATurretHoldsAShotJustUnderTheThresholdAndTakesOneJustOver(float thresholdAbovePrice, bool fires)
    {
        var probe = BuildRig(accuracy: .5f, minHit: 0f, turret: true);
        var price = FireControl.HitProbability(probe.Gun.Weapon, probe.Shooter, probe.Target);
        var r = BuildRig(accuracy: .5f, minHit: price + thresholdAbovePrice, turret: true);
        Assert.Equal(price, FireControl.HitProbability(r.Gun.Weapon, r.Shooter, r.Target), 5);

        r.Zone.Update(1f);
        r.Zone.Update(1f);
        Assert.Equal(fires, r.Gun.Weapon.Firing);
    }

    [Theory]
    [InlineData(50f, 0f, 110f)]
    [InlineData(200f, 0f, 220f)]
    [InlineData(50f, 40f, 40f)]
    [InlineData(50f, 250f, 250f)]
    public void AFlightHoldsOffAtTheDefaultOrAuthoredStandoff(float range, float holdStandoff, float expected)
    {
        var r = BuildRig(range: range, decoy: true);
        r.Shooter.SetIff(r.Target, null);
        if (!r.Shooter.VisibleEnemies.Contains(r.Target)) r.Shooter.VisibleEnemies.Add(r.Target);
        var flight = new Flight(new FactionDoctrine
        {
            EngageOn = EngageOn.Detection, Grace = 5, Combatant = new RoleDoctrine { MinHitProbability = .2f, HoldStandoff = holdStandoff }
        }, r.Items.GameplaySettings);
        var agent = new Minion(r.Shooter, flight.Combatant);
        flight.Join(agent, new PatrolOrbitsTask());

        flight.Update(.1f);
        PilotApplier.Apply(r.Shooter);
        Assert.Equal(expected, ((FollowTask) agent.Task).Standoff, 2);
    }

    private static void AssertAimsAtTarget(Rig r)
    {
        var toTarget = r.Target.Position - r.Shooter.Position;
        Assert.True(abs(toTarget.y) > 30f);
        var expected = normalize(toTarget);
        Assert.Equal(expected.x, r.Shooter.Aim.x, 3);
        Assert.Equal(expected.y, r.Shooter.Aim.y, 3);
        Assert.Equal(expected.z, r.Shooter.Aim.z, 3);
    }

    [Fact]
    public void ATurretAimsAtTheHeightATargetRidesAt()
    {
        var r = BuildRig(turret: true, velocity: 500f, targetLayerHeight: 40f);
        r.Zone.Update(1f);
        AssertAimsAtTarget(r);
    }

    [Fact]
    public void CombatAimsAtTheHeightATargetRidesAt()
    {
        var r = BuildRig(velocity: 500f, targetLayerHeight: 40f);
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        r.Zone.Update(1f);
        r.Zone.Update(1f);
        AssertAimsAtTarget(r);
    }

    [Fact]
    public void ViewReadoutsAreFireControls()
    {
        var r = BuildRig(velocity: 500f, targetLayerHeight: 40f);
        var targetGun = r.Target.Equipment.Single(i => i.Behaviors.OfType<Weapon>().Any());
        r.Shooter.RecordReveal(r.Target, targetGun, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), targetGun.Data);
        var view = new PilotView(r.Shooter);
        var contact = PilotView.Handle(r.Target);
        var weapon = r.Gun.Weapon;
        var minHit = r.Items.GameplaySettings.AgentMinHitProbability;

        Assert.True(FireControl.Designated(weapon, r.Shooter, r.Target, out _));
        Assert.True(view.Designated(r.Shooter, weapon, contact));
        Assert.Equal(FireControl.Refuses(weapon, r.Shooter, r.Target), view.Refuses(r.Shooter, weapon, contact));
        Assert.Equal(FireControl.AgentFires(weapon, r.Shooter, r.Target, minHit, AimTarget.None),
            view.Fires(r.Shooter, weapon, contact, minHit, null));

        var reveal = Assert.Single(view.WeaponReveals(r.Shooter, contact));
        Assert.Same(targetGun.Data, reveal.Claimed);
        Assert.Equal(FireControl.IsRevealed(r.Shooter, targetGun), reveal.Aimable);
        Assert.True(reveal.Aimable);
        Assert.Equal(FireControl.AgentFires(weapon, r.Shooter, r.Target, minHit, AimTarget.OfItem(targetGun)),
            view.Fires(r.Shooter, weapon, contact, minHit, reveal.Id));
        Assert.Equal(FireControl.AgentFires(weapon, r.Shooter, r.Target, 0f, AimTarget.OfItem(targetGun)),
            view.Fires(r.Shooter, weapon, contact, 0f, reveal.Id));
        Assert.Equal(FireControl.AgentFires(weapon, r.Shooter, r.Target, 2f, AimTarget.OfItem(targetGun)),
            view.Fires(r.Shooter, weapon, contact, 2f, reveal.Id));

        view.SelectItem(r.Shooter, reveal.Id);
        view.SelectItem(r.Shooter, null);
        PilotApplier.Apply(r.Shooter);

        r.Target.Position = new float3(r.Target.Position.x, 0, r.Target.Position.z);
        var expected = FireControl.PredictedIntercept(weapon, r.Shooter, r.Target);
        var planarY = expected.y;
        expected.y = r.Target.RideHeight(expected.xz);
        Assert.NotEqual(planarY, expected.y);
        Assert.Equal(expected, view.Intercept(r.Shooter, weapon, contact).Value);
    }

    public enum Standing { TrackingMember, NotAMember, LostTheTrack }

    [Theory]
    [InlineData(Standing.TrackingMember)]
    [InlineData(Standing.NotAMember)]
    [InlineData(Standing.LostTheTrack)]
    public void AViewAnswersFireControlOnlyForAMemberThatTracksTheContact(Standing standing)
    {
        var r = BuildRig(velocity: 500f);
        var targetGun = r.Target.Equipment.Single(i => i.Behaviors.OfType<Weapon>().Any());
        r.Shooter.RecordReveal(r.Target, targetGun, RevealKind.Light, Spectrum.Band(SpectralBand.Flash, 1f), targetGun.Data);
        var view = standing == Standing.NotAMember ? new PilotView() : new PilotView(r.Shooter);
        var contact = PilotView.Handle(r.Target);
        var weapon = r.Gun.Weapon;
        var reveal = new PilotView(r.Shooter).WeaponReveals(r.Shooter, contact).Single();
        if (standing == Standing.LostTheTrack) r.Shooter.VisibleEntities.Remove(r.Target);

        var intercept = view.Intercept(r.Shooter, weapon, contact);
        var reveals = view.WeaponReveals(r.Shooter, contact);
        view.SelectItem(r.Shooter, reveal.Id);
        if (standing == Standing.TrackingMember)
        {
            Assert.NotNull(intercept);
            Assert.Single(reveals);
            Assert.True(view.Designated(r.Shooter, weapon, contact));
            Assert.False(view.Refuses(r.Shooter, weapon, contact));
            Assert.True(view.Fires(r.Shooter, weapon, contact, 0f, null));
            Assert.Single(r.Shooter.Command.Selections);
        }
        else
        {
            Assert.Null(intercept);
            Assert.Empty(reveals);
            Assert.False(view.Designated(r.Shooter, weapon, contact));
            Assert.True(view.Refuses(r.Shooter, weapon, contact));
            Assert.False(view.Fires(r.Shooter, weapon, contact, 0f, null));
            if (standing == Standing.NotAMember) Assert.Empty(r.Shooter.Command.Selections);
        }
    }

    public enum Withheld { NoTarget, OutOfRange, NotVisible, Unlocked }

    [Theory]
    [InlineData(Withheld.NoTarget)]
    [InlineData(Withheld.OutOfRange)]
    [InlineData(Withheld.NotVisible)]
    [InlineData(Withheld.Unlocked)]
    public void AnAgentNeverFiresAFusedWeaponAtNothing(Withheld reason)
    {
        var r = BuildRig(fuse: WeaponFuse.Proximity, blast: 4f, range: 100f,
            targetRange: reason == Withheld.OutOfRange ? 150f : 60f, lockWeapon: reason == Withheld.Unlocked);
        var target = reason == Withheld.NoTarget ? null : r.Target;
        if (reason == Withheld.NotVisible) r.Shooter.VisibleEntities.Remove(r.Target);

        Assert.False(FireControl.AgentFires(r.Gun.Weapon, r.Shooter, target, r.Items.GameplaySettings.AgentMinHitProbability));
    }

    [Fact]
    public void AnAgentFiresAFusedWeaponAtAValidTargetWhateverItsHitChance()
    {
        var r = BuildRig(SideMount, fuse: WeaponFuse.Proximity, blast: 4f, accuracy: 0f);
        Assert.True(FireControl.AgentFires(r.Gun.Weapon, r.Shooter, r.Target, r.Items.GameplaySettings.AgentMinHitProbability));
    }

    [Theory]
    [InlineData(.5f, .2f, true)]
    [InlineData(.5f, .9f, false)]
    public void AnAgentKeepsTheHitProbabilityThresholdForADirectHitWeapon(float accuracy, float minHit, bool fires)
    {
        var r = BuildRig(accuracy: accuracy, minHit: minHit);
        var p = FireControl.HitProbability(r.Gun.Weapon, r.Shooter, r.Target);
        Assert.True(p > .3f && p < .7f);
        Assert.Equal(fires, FireControl.AgentFires(r.Gun.Weapon, r.Shooter, r.Target, r.Items.GameplaySettings.AgentMinHitProbability));
    }

    [Theory]
    [InlineData(60f, 100f, false, false, FireOutcome.Burst, 60f)]
    [InlineData(20f, 100f, false, false, FireOutcome.Burst, 30f)]
    [InlineData(60f, 40f, true, false, FireOutcome.Burst, 40f)]
    [InlineData(60f, 100f, false, true, FireOutcome.Burst, 60f)]
    [InlineData(60f, 29.5f, false, false, FireOutcome.Refused, 0f)]
    [InlineData(60f, 29.5f, true, false, FireOutcome.Refused, 0f)]
    public void TheForecastIsTheOutcomeFireDelivers(float targetRange, float range, bool noTarget, bool outOfArc, FireOutcome outcome, float reach)
    {
        var r = BuildRig(outOfArc ? SideMount : null, fuse: WeaponFuse.Proximity, blast: 30f, range: range, targetRange: targetRange);
        if (noTarget) r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));

        var d = FireControl.Inspect(r.Gun.Weapon, r.Shooter, r.Shooter.Target.Value.Entity);
        var shotId = FireControl.Fire(r.Gun.Weapon, r.Gun.Item, r.Shooter);

        Assert.Equal(outcome, d.Outcome);
        Assert.Equal(outcome != FireOutcome.Refused, shotId != 0);
        if (outcome == FireOutcome.Refused) return;
        Assert.Equal(reach, d.BurstReach, 2);
        var shot = SafeAssert.OnlyShot(r.Zone);
        Assert.Equal(d.BurstReach, length((shot.BurstPosition - shot.FireOrigin).xz), 2);
    }

    [Fact]
    public void AWeaponWithoutAFuseForecastsADirectHit()
    {
        var r = BuildRig();
        var d = FireControl.Inspect(r.Gun.Weapon, r.Shooter, r.Target);
        Assert.Equal(FireOutcome.Direct, d.Outcome);
        Assert.True(d.PBase > 0f);
    }

    [Theory]
    [InlineData(29.5f, false)]
    [InlineData(40f, true)]
    public void AnAgentNeverFiresARefusedFusedWeapon(float range, bool fires)
    {
        var r = BuildRig(fuse: WeaponFuse.Proximity, blast: 30f, range: range, targetRange: 20f);
        Assert.Equal(fires, FireControl.AgentFires(r.Gun.Weapon, r.Shooter, r.Target, r.Items.GameplaySettings.AgentMinHitProbability));
    }

    [Fact]
    public void CombatDoesNotPickAGroupWhoseWeaponIsRefused()
    {
        var r = BuildRig(fuse: WeaponFuse.Proximity, blast: 30f, range: 29.5f, targetRange: 20f, decoy: true);
        Assert.True(r.Gun.Weapon.RangeDamagePerSecond(20f) > r.Decoy.Weapon.RangeDamagePerSecond(20f));
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.False(r.Gun.Weapon.Firing);
        Assert.True(r.Decoy.Weapon.Firing);
    }

    [Fact]
    public void CombatDoesNotPickAGroupWhoseWeaponCannotReachTheTarget()
    {
        var r = BuildRig(range: 10f, targetRange: 20f, decoy: true);
        Assert.True(r.Gun.Weapon.RangeDamagePerSecond(5f) > r.Decoy.Weapon.RangeDamagePerSecond(5f));
        Assert.Equal(0f, r.Gun.Weapon.RangeDamagePerSecond(20f));
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.False(r.Gun.Weapon.Firing);
        Assert.True(r.Decoy.Weapon.Firing);
    }

    [Theory]
    [InlineData(10f, false)]
    [InlineData(40f, true)]
    public void CombatPicksTheGroupStrongestAtTheTargetsDistance(float effective, bool gunPicked)
    {
        var r = BuildRig(range: 100f, targetRange: 60f, effective: effective, decoy: true);
        var decoy = r.Decoy.Weapon.RangeDamagePerSecond(60f);
        Assert.Equal(gunPicked, r.Gun.Weapon.RangeDamagePerSecond(60f) > decoy);
        Assert.True(r.Gun.Weapon.RangeDamagePerSecond(effective == 10f ? 30f : 120f) > decoy == !gunPicked);
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        r.Zone.Update(1f);
        r.Zone.Update(1f);

        Assert.Equal(gunPicked, r.Gun.Weapon.Firing);
        Assert.Equal(!gunPicked, r.Decoy.Weapon.Firing);
    }

    [Fact]
    public void CombatCountsATargetExactlyAtMaxRangeAsInReach()
    {
        var r = BuildRig(range: 60f, targetRange: 60f);
        var agent = new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant);
        agent.Update(.01f);
        PilotApplier.Apply(r.Shooter);
        agent.Update(.01f);
        PilotApplier.Apply(r.Shooter);
        Assert.True(r.Gun.Weapon.Firing);
    }

    [Fact]
    public void AnAgentFiresAtExactlyTheHitProbabilityThreshold()
    {
        var probe = BuildRig(accuracy: .5f);
        var price = FireControl.HitProbability(probe.Gun.Weapon, probe.Shooter, probe.Target);
        Assert.True(price > 0f);

        var atThreshold = BuildRig(accuracy: .5f, minHit: price);
        var overThreshold = BuildRig(accuracy: .5f, minHit: MathF.BitIncrement(price));
        Assert.True(FireControl.AgentFires(atThreshold.Gun.Weapon, atThreshold.Shooter, atThreshold.Target, atThreshold.Items.GameplaySettings.AgentMinHitProbability));
        Assert.False(FireControl.AgentFires(overThreshold.Gun.Weapon, overThreshold.Shooter, overThreshold.Target, overThreshold.Items.GameplaySettings.AgentMinHitProbability));
    }

    [Fact]
    public void TheDoctrinesThresholdDecidesFire()
    {
        var r = BuildRig(accuracy: .5f, minHit: 0f);
        var price = FireControl.HitProbability(r.Gun.Weapon, r.Shooter, r.Target);
        Assert.True(price > 0f);
        Assert.True(FireControl.AgentFires(r.Gun.Weapon, r.Shooter, r.Target, price));
        Assert.False(FireControl.AgentFires(r.Gun.Weapon, r.Shooter, r.Target, MathF.BitIncrement(price)));
    }

    [Fact]
    public void TheDoctrinesExponentMovesTheOptimumRange()
    {
        var r = BuildRig(range: 400f, decoy: true);
        float Optimum(float exponent)
        {
            var combat = new CombatState(new Minion(r.Shooter, new RoleDoctrine { RangeExponent = exponent, MinHitProbability = .2f }));
            combat.Update(0f);
            return combat.OptimumRange;
        }
        Assert.True(Optimum(1f) - Optimum(0f) > 100f);
    }

    [Fact]
    public void AnAgentsSampleOffsetIsItsOwnAndNotTheItemStreams()
    {
        var r = BuildRig(range: 400f, decoy: true);
        float Optimum(uint id, int itemsMintedFirst)
        {
            for (var i = 0; i < itemsMintedFirst; i++) r.Items.Random.NextFloat();
            var combat = new CombatState(new Minion(r.Shooter, new RoleDoctrine { RangeExponent = 1f, MinHitProbability = .2f }) { Id = id });
            combat.Update(0f);
            return combat.OptimumRange;
        }

        Assert.Equal(Optimum(3, 0), Optimum(3, 0));
        Assert.Equal(Optimum(3, 0), Optimum(3, 17));
        Assert.True(Enumerable.Range(1, 8).Select(i => Optimum((uint) i, 0)).Distinct().Count() > 1);

        var min = r.Shooter.Weapons.Min(w => w.MinRange);
        var step = (r.Shooter.Weapons.Max(w => w.Range) - min) / 32f;
        foreach (var id in Enumerable.Range(1, 16).Select(i => (uint) i))
        {
            var offset = SimulationDice.For(r.Zone.CombatSeed, SimulationDice.CombatSampleStream, id).NextFloat(step);
            var cells = (Optimum(id, 0) - offset - min) / step;
            Assert.True(MathF.Abs(cells - MathF.Round(cells)) < .01f);
        }

        var before = r.Items.Random;
        Optimum(5, 0);
        Assert.Equal(before.NextFloat(), r.Items.Random.NextFloat());
    }
}
