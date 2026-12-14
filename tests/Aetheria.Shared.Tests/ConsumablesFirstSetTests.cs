using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using Xunit;

// The first two consumables (aetheria-release cut consumables-first-set, rulings consumables-scarce,
// overdrive-keep-steering, vapour-cloud-obscuration), read from the shipped catalog and run on a restored hull
// through the real consumable host: the Thruster Overdrive locks the throttle and multiplies the drive, the
// Coolant Vent leaves a cloud and takes its toll on the radiators. Throttles and sight lines belong to
// ThrottleLockTests and VapourCloudTests; this file owns what the catalog says and that it reaches the stats.
public sealed class ConsumablesFirstSetTests
{
    private const string OverdriveName = "Thruster Overdrive";
    private const string VentName = "Coolant Vent";
    internal const float SpecificHeat = 1f;
    internal const float Conductivity = 1f;
    private const float Tick = .25f; // exact in floats, so a duration of 6 s is 24 ticks and 15 s is 60

    private static ConsumableItemData Design(CultCache cache, string name) => Assert.Single(cache.GetAll<ConsumableItemData>(), c => c.Name == name);

    // A restored Djinni with its drives, reactor and one radiator, warmed up; the consumable is minted through the
    // production lot path with the given quality per role.
    private sealed class Run : IDisposable
    {
        public readonly CultCache Cache = TestCatalog.OpenReadOnly();
        public readonly Ship Ship;
        public readonly Zone Zone;

        public Run()
        {
            Ship = RestoredHullsTests.BuildThrustedShip(Cache, "Djinni", HardpointType.Radiator);
            Zone = Ship.Zone;
            Zone.Update(0f);
        }

        public void Dispose() => Cache.Dispose();

        public IEnumerable<EquippedItem> With<T>() where T : BehaviorData => Ship.Equipment.Where(e => e.Data.Behaviors.OfType<T>().Any());

        public float Read<T>(EquippedItem item, Func<T, PerformanceStat> stat) where T : BehaviorData =>
            item.Evaluate(stat(item.Data.Behaviors.OfType<T>().First()));

        public void Activate(ConsumableItemData design, float propellantOrNozzleQuality, float regulatorOrCoolantQuality)
        {
            var first = design.Roles[0].Name;
            var second = design.Roles[1].Name;
            var lot = Ship.ItemManager.Lots.Add(new Lot
            {
                Design = Cache.RefOf<ItemData>(design), Origin = new Attributed(), Quality = 1f,
                Roles = new List<RoleFill>
                {
                    new RoleFill { Role = first, Quality = propellantOrNozzleQuality },
                    new RoleFill { Role = second, Quality = regulatorOrCoolantQuality },
                }
            });
            Ship.ActivateConsumable(new ConsumableItem { Data = Cache.RefOf<ItemData>(design), Lot = lot });
        }

        public void Step(int ticks)
        {
            for (var i = 0; i < ticks; i++) Zone.Update(Tick);
        }
    }

    private static float TopSpeed(Run run) => run.Read<VelocityLimitData>(run.With<VelocityLimitData>().First(), d => d.TopSpeed);

    // Quality rises the benefit and lowers the cost: each role's quality picks its own stats' place in Min..Max.
    [Theory]
    [InlineData(1f, 0f, 4.5f, 3f, 5f, 5f)]
    [InlineData(0f, 1f, 3f, 2f, 3f, 3f)]
    public void TheOverdriveLocksAndBoosts(float propellant, float regulator, float thrust, float topSpeed, float heat, float visibility)
    {
        using var run = new Run();
        var design = Design(run.Cache, OverdriveName);
        var drives = run.With<ThrusterData>().ToArray();
        Assert.NotEmpty(drives);
        var baseThrust = drives.Select(d => run.Read<ThrusterData>(d, t => t.Thrust)).ToArray();
        var baseHeat = drives.Select(d => run.Read<ThrusterData>(d, t => t.Heat)).ToArray();
        var baseVisibility = drives.Select(d => run.Read<ThrusterData>(d, t => t.Visibility)).ToArray();
        var baseTopSpeed = TopSpeed(run);
        Assert.All(baseThrust.Concat(baseHeat).Concat(baseVisibility).Append(baseTopSpeed), v => Assert.True(v > 0f));
        Assert.False(run.Ship.ThrottleLocked);
        var entries = run.Ship.Resolver.ModifierEntryCount;

        run.Activate(design, propellant, regulator);
        Assert.True(run.Ship.ThrottleLocked);
        run.Step(2); // the first tick executes the modifiers and the second applies them

        // Heat wears a drive slightly while it burns at full input, so the scale is read within 3 percent.
        for (var i = 0; i < drives.Length; i++)
        {
            Assert.InRange(run.Read<ThrusterData>(drives[i], t => t.Thrust) / baseThrust[i], thrust * .97f, thrust * 1.03f);
            Assert.InRange(run.Read<ThrusterData>(drives[i], t => t.Heat) / baseHeat[i], heat * .97f, heat * 1.03f);
            Assert.InRange(run.Read<ThrusterData>(drives[i], t => t.Visibility) / baseVisibility[i], visibility * .97f, visibility * 1.03f);
        }
        Assert.InRange(TopSpeed(run) / baseTopSpeed, topSpeed * .97f, topSpeed * 1.03f);
        Assert.True(run.Ship.ThrottleLocked);

        run.Step(21); // 5.75 s in: the last tick before the effect runs out
        Assert.True(run.Ship.ThrottleLocked);
        Assert.InRange(TopSpeed(run) / baseTopSpeed, topSpeed * .97f, topSpeed * 1.03f);

        run.Step(1); // 6 s: the effect is spent, the lock goes with it, and no modifier outlives it
        Assert.False(run.Ship.ThrottleLocked);
        Assert.Null(run.Ship.FindActiveConsumable(design));
        Assert.Equal(entries, run.Ship.Resolver.ModifierEntryCount);
        for (var i = 0; i < drives.Length; i++)
        {
            Assert.InRange(run.Read<ThrusterData>(drives[i], t => t.Thrust) / baseThrust[i], 0f, 1.2f);
            Assert.InRange(run.Read<ThrusterData>(drives[i], t => t.Heat) / baseHeat[i], 0f, 1.2f);
            // A drive that has burned for six seconds glows brighter than a cold one (up to 1.34 measured); a boost that
            // outlived the effect would sit at 3 or more, and the resolver's entry count above is the exact check.
            Assert.InRange(run.Read<ThrusterData>(drives[i], t => t.Visibility) / baseVisibility[i], 0f, 1.8f);
        }
        Assert.InRange(TopSpeed(run) / baseTopSpeed, 0f, 1.2f);
    }

    [Theory]
    [InlineData(1f, 0f, 1.5f, .98f, 14f, .3f)]
    [InlineData(0f, 1f, 1f, .90f, 20f, .5f)]
    public void TheCoolantVentsACloud(float nozzle, float coolant, float radiusOfMax, float opacity, float lifetime, float emissivity)
    {
        using var run = new Run();
        var design = Design(run.Cache, VentName);
        var radiatorItem = run.With<RadiatorData>().First();
        var baseEmissivity = run.Read<RadiatorData>(radiatorItem, r => r.Emissivity);
        Assert.True(baseEmissivity > 0f);
        var entries = run.Ship.Resolver.ModifierEntryCount;
        Assert.Empty(run.Zone.Clouds);

        run.Activate(design, nozzle, coolant);
        run.Step(2);

        var cloud = Assert.Single(run.Zone.Clouds);
        var radiusMin = ((VapourDumpData) design.Behaviors[0]).Radius.Min;
        Assert.Equal(radiusMin * radiusOfMax, cloud.Radius, 2);
        Assert.Equal(opacity, cloud.Opacity, 3);
        Assert.Equal(lifetime, cloud.Lifetime, 3);
        Assert.InRange(run.Read<RadiatorData>(radiatorItem, r => r.Emissivity) / baseEmissivity, emissivity * .97f, emissivity * 1.03f);

        run.Step(57); // 14.75 s in: the penalty holds to the last tick
        Assert.InRange(run.Read<RadiatorData>(radiatorItem, r => r.Emissivity) / baseEmissivity, emissivity * .97f, emissivity * 1.03f);

        run.Step(1); // 15 s: the coolant is back
        Assert.Null(run.Ship.FindActiveConsumable(design));
        Assert.Equal(entries, run.Ship.Resolver.ModifierEntryCount);
        Assert.InRange(run.Read<RadiatorData>(radiatorItem, r => r.Emissivity) / baseEmissivity, .97f, 1.03f);
    }

    [Fact]
    public void ConsumableProgressFactorGuardsNullEmptyCurveAndNonPositiveDurationWhileEvaluatingAuthoredCurves()
    {
        using var run = new Run();
        foreach (var name in new[] { VentName, OverdriveName })
        {
            var shipped = Design(run.Cache, name);
            run.Activate(shipped, 1f, 1f);
            var active = run.Ship.FindActiveConsumable(shipped);
            Assert.NotNull(active);
            Assert.Equal(1f, active.ConsumableProgressFactor(1f));
            Assert.Equal(1f, active.ConsumableProgressFactor(2f));
        }

        // Empty Keys and Duration <= 0 fall back to 1f without throwing or producing NaN.
        using var temp = new TempDirectory("aetheria-consumable-progress-");
        var catalogPath = System.IO.Path.Combine(temp.Path, "Aetheria.cc");
        using var cache = AetheriaStores.Open(catalogPath, catalogWritable: true);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var emptyKeysDesign = new ConsumableItemData
        {
            Name = "EmptyCurve",
            Duration = 4f,
            Effectiveness = new BezierCurve { Keys = Array.Empty<float4>() }
        };
        var zeroDurationDesign = new ConsumableItemData
        {
            Name = "ZeroDuration",
            Duration = 0f,
            Effectiveness = new BezierCurve { Keys = new[] { new float4(0f, 0.5f, 0f, 0f), new float4(1f, 0.5f, 0f, 0f) } }
        };
        var rampingStat = new PerformanceStat
        {
            Min = 0f,
            Max = 10f,
            Terms = { new StatTerm { Source = StatSource.ConsumableProgress, Exponent = 1f } }
        };
        var rampingDesign = new ConsumableItemData
        {
            Name = "RampingBoost",
            Duration = 4f,
            Effectiveness = new BezierCurve
            {
                Keys = new[]
                {
                    new float4(0f, 1f, 0f, -0.5f),
                    new float4(1f, 0.5f, -0.5f, 0f)
                }
            },
            Behaviors = { new VapourDumpData { Radius = rampingStat } }
        };
        var emptyKey = new CultRecordKey("consumable:empty-curve");
        var zeroKey = new CultRecordKey("consumable:zero-duration");
        // Write malformed curves directly via raw batch to simulate legacy/corrupt deserialized records at runtime.
        cache.Commit(batch =>
        {
            batch.Upsert(typeof(ConsumableItemData), emptyKeysDesign, emptyKey);
            batch.Upsert(typeof(ConsumableItemData), zeroDurationDesign, zeroKey);
        });
        var rampingRef = cache.Upsert(rampingDesign);
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Progress" }, null);
        var hull = new HullData { Name = "TestHull", HullType = HullType.Ship, Shape = new Shape(), Durability = 10, Armor = 10 };
        var hullRef = cache.Upsert(hull);
        var hullLot = items.Lots.Add(new Lot { Design = new CultRecordRef<ItemData>(hullRef.Key), Origin = new Attributed(), Quality = 1f });
        var ship = new Ship(items, zone, new EquippableItem { Data = new CultRecordRef<ItemData>(hullRef.Key), Durability = 10, Lot = hullLot }, new EntitySettings());

        ConsumableItemEffect ActivateLocal(CultRecordKey key)
        {
            var lot = items.Lots.Add(new Lot { Design = new CultRecordRef<ItemData>(key), Origin = new Attributed(), Quality = 1f });
            return new ConsumableItemEffect(new ConsumableItem { Data = new CultRecordRef<ItemData>(key), Lot = lot }, ship);
        }

        var emptyEffect = ActivateLocal(emptyKey);
        Assert.Equal(1f, emptyEffect.ConsumableProgressFactor(1f));

        var zeroEffect = ActivateLocal(zeroKey);
        Assert.Equal(1f, zeroEffect.ConsumableProgressFactor(1f));

        var rampingEffect = ActivateLocal(rampingRef.Key);
        Assert.InRange(rampingEffect.Evaluate(rampingStat), 9.9f, 10.1f);
        rampingEffect.Update(2f);
        Assert.InRange(rampingEffect.Evaluate(rampingStat), 7.4f, 7.6f);
        rampingEffect.Update(2f);
        Assert.InRange(rampingEffect.Evaluate(rampingStat), 4.9f, 5.1f);
    }

    [Fact]
    public void StoreRefusesMalformedConsumableEffectivenessAndMissingProgressCurve()
    {
        using var temp = new TempDirectory("aetheria-consumable-validate-");
        var catalogPath = System.IO.Path.Combine(temp.Path, "Aetheria.cc");
        using (var cache = AetheriaStores.Open(catalogPath, catalogWritable: true))
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });

            // Default-constructed ConsumableItemData has a valid flat-1 curve.
            var defaultConsumable = new ConsumableItemData { Name = "DefaultValid", Duration = 5f };
            Assert.NotNull(defaultConsumable.Effectiveness);
            Assert.Equal(1f, defaultConsumable.Effectiveness.Evaluate(0.5f), 4);
            cache.Upsert(defaultConsumable);

            // Empty Keys
            Assert.Throws<InvalidOperationException>(() => cache.Upsert(new ConsumableItemData
            {
                Name = "EmptyKeys",
                Duration = 5f,
                Effectiveness = new BezierCurve { Keys = Array.Empty<float4>() }
            }));

            // NaN key coordinate
            Assert.Throws<InvalidOperationException>(() => cache.Upsert(new ConsumableItemData
            {
                Name = "NaNKey",
                Duration = 5f,
                Effectiveness = new BezierCurve { Keys = new[] { new float4(0f, float.NaN, 0f, 0f) } }
            }));

            // Descending x
            Assert.Throws<InvalidOperationException>(() => cache.Upsert(new ConsumableItemData
            {
                Name = "DescendingX",
                Duration = 5f,
                Effectiveness = new BezierCurve
                {
                    Keys = new[] { new float4(1f, 1f, 0f, 0f), new float4(0f, 1f, 0f, 0f) }
                }
            }));

            // Declares ConsumableProgress with null Effectiveness
            var progressBehavior = new VapourDumpData
            {
                Radius = new PerformanceStat
                {
                    Min = 1f, Max = 2f,
                    Terms = { new StatTerm { Source = StatSource.ConsumableProgress, Exponent = 1f } }
                }
            };
            Assert.Throws<InvalidOperationException>(() => cache.Upsert(new ConsumableItemData
            {
                Name = "ProgressNullCurve",
                Duration = 5f,
                Effectiveness = null,
                Behaviors = { progressBehavior }
            }));

            // Declares ConsumableProgress with Duration <= 0
            Assert.Throws<InvalidOperationException>(() => cache.Upsert(new ConsumableItemData
            {
                Name = "ProgressZeroDuration",
                Duration = 0f,
                Behaviors = { progressBehavior }
            }));

            // Write a bad curve bypassing Upsert to verify AetheriaStores.Open rejects it on reload.
            var bad = new ConsumableItemData
            {
                Name = "CorruptOnDisk",
                Duration = 5f,
                Effectiveness = new BezierCurve { Keys = Array.Empty<float4>() }
            };
            cache.Commit(batch => batch.Upsert(typeof(ConsumableItemData), bad, new CultRecordKey("consumable:corrupt")));
            cache.FlushAsync().Wait();
        }

        Assert.Throws<InvalidOperationException>(() => AetheriaStores.Open(catalogPath));
    }
}
