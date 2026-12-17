using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using Xunit;

// Fire mode is a design property (ruling fire-mode-is-the-design): a plain InstantWeapon is semi-automatic, and its cycle
// stays at a pace a finger can keep. A gun that cycles faster is an AutoWeapon.
public sealed class SemiAutoCatalogTests
{
    private static PerformanceStat Const(float v) => new PerformanceStat { Min = v, Max = v };

    private static GearData Gun(string name, InstantWeaponData data) => new GearData { Name = name, Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 1, Behaviors = { data } };

    [Fact]
    public void TheShippedCatalogAndItsPackagesHoldNoFasterPlainGun()
    {
        var root = RunStartTests.FindRepoRoot();
        using var work = new TempDirectory();
        var (catalog, excluded) = ShipModCatalog.ResolveCatalog(Path.Combine(root, "GameData", "Aetheria.cc"), Path.Combine(work.Path, "derived.cc"),
            Path.Combine(root, "GameData", "Mods"), TestCatalog.Registry());
        Assert.Empty(excluded);
        using var cache = new CultCache(TestCatalog.Registry());
        cache.AddBackingStore(new SingleFileMessagePackBackingStore(catalog, true), AetheriaStores.CatalogTypes);
        var gear = cache.GetAll<GearData>().ToArray();
        Assert.Empty(InstantWeaponData.SemiAutoFaults(cache.GetAll<ItemData>()));
        // The check reads a catalog that holds guns, and the two automatic ones are AutoWeapons.
        foreach (var name in new[] { "Slug Rifle", "Long Slug Rifle" })
            Assert.IsType<AutoWeaponData>(gear.Single(g => g.Name == name).Behaviors.Single(b => b is InstantWeaponData));
        Assert.Contains(gear, g => g.Behaviors.Any(b => b is InstantWeaponData));
    }

    [Fact]
    public void ThePlainGunCheckRefusesAFastSemiAutoAndOnlyThat()
    {
        var floor = InstantWeaponData.ShortestSemiAutoCooldown;
        var fast = Gun("Fast", new InstantWeaponData { Cooldown = Const(floor / 2) });
        var edge = Gun("Edge", new InstantWeaponData { Cooldown = Const(floor) });
        var auto = Gun("Auto", new AutoWeaponData { Cooldown = Const(.01f) });
        var wide = Gun("Wide", new InstantWeaponData { Cooldown = new PerformanceStat { Min = floor / 2, Max = floor * 2 } });
        var faults = InstantWeaponData.SemiAutoFaults(new[] { fast, edge, auto, wide }).ToArray();
        // The floor is 0.1 s: ten presses a second is allowed, twenty is not.
        Assert.Equal(.1f, floor);
        Assert.Single(InstantWeaponData.SemiAutoFaults(new[] { Gun("Twenty", new InstantWeaponData { Cooldown = Const(.05f) }) }));
        Assert.Empty(InstantWeaponData.SemiAutoFaults(new[] { Gun("Ten", new InstantWeaponData { Cooldown = Const(.1f) }) }));
        Assert.Equal(2, faults.Length);
        Assert.Contains(faults, f => f.StartsWith("Fast:"));
        Assert.Contains(faults, f => f.StartsWith("Wide:"));
    }

    // Fire mode is one property of the weapon's data: every kind but AutoWeaponData is semi-automatic, and the floor holds each of
    // them, as gear or as a consumable. An automatic gun is exempt wherever it is carried.
    public static IEnumerable<object[]> Kinds() => new[]
    {
        new object[] { "plain", (Func<InstantWeaponData>) (() => new InstantWeaponData()) },
        new object[] { "guided", (Func<InstantWeaponData>) (() => new GuidedWeaponData()) },
        new object[] { "mine", (Func<InstantWeaponData>) (() => new MineLayerData()) },
        new object[] { "launcher", (Func<InstantWeaponData>) (() => new LauncherData()) },
        new object[] { "charged", (Func<InstantWeaponData>) (() => new ChargedWeaponData { CanFireEarly = true }) },
    };

    [Theory, MemberData(nameof(Kinds))]
    public void TheFloorRefusesEverySemiAutoKindBelowItAsGearOrConsumable(string kind, Func<InstantWeaponData> make)
    {
        InstantWeaponData At(float cooldown) { var data = make(); data.Cooldown = Const(cooldown); return data; }
        Assert.False(make().Automatic);
        var floor = InstantWeaponData.ShortestSemiAutoCooldown;
        var slow = At(floor);
        var fast = At(floor / 2);
        Assert.Empty(InstantWeaponData.SemiAutoFaults(new ItemData[] { Gun(kind, slow), new ConsumableItemData { Name = kind + " dose", Behaviors = { slow } } }));
        var faults = InstantWeaponData.SemiAutoFaults(new ItemData[] { Gun(kind, fast), new ConsumableItemData { Name = kind + " dose", Behaviors = { fast } } }).ToArray();
        Assert.Equal(2, faults.Length);
        Assert.Contains(faults, f => f.StartsWith(kind + ":"));
        Assert.Contains(faults, f => f.StartsWith(kind + " dose:"));
    }

    [Fact]
    public void AnAutomaticGunIsExemptAsGearOrConsumable()
    {
        var auto = new AutoWeaponData { Cooldown = Const(.01f) };
        Assert.True(auto.Automatic);
        Assert.Empty(InstantWeaponData.SemiAutoFaults(new ItemData[] { Gun("Auto", auto), new ConsumableItemData { Name = "Auto dose", Behaviors = { auto } } }));
    }

    // The floor is the 0.1 s constant itself, not a function of the tick: a 0.08 s semi-auto gun is refused at a step length
    // whose own multiple (2 x GameStep at 30 Hz is 0.067 s) would let it through, and refused at the constant's edge from
    // below however the step moves. Kills: SemiAutoFaults comparing against a step-derived value.
    [Fact]
    public void TheFloorIsTheConstantNotAMultipleOfTheStep()
    {
        Assert.NotEqual(InstantWeaponData.ShortestSemiAutoCooldown, SimClock.GameStep * 2f);
        Assert.True(SimClock.GameStep * 2f < .08f, "fixture: a step-derived floor would let 0.08 s through");
        Assert.Single(InstantWeaponData.SemiAutoFaults(new[] { Gun("Eighty", new InstantWeaponData { Cooldown = Const(.08f) }) }));
        Assert.Single(InstantWeaponData.SemiAutoFaults(new[] { Gun("Just under", new InstantWeaponData { Cooldown = Const(.0999f) }) }));
        Assert.Empty(InstantWeaponData.SemiAutoFaults(new[] { Gun("Just over", new InstantWeaponData { Cooldown = Const(.1001f) }) }));
    }

    // Runtime StatModifier stacks cannot push a semi-auto weapon's evaluated Cooldown or InputCapacitor cadence below
    // ShortestSemiAutoCooldown (0.1 s), while an AutoWeapon remains unconstrained.
    [Fact]
    public void RuntimeCooldownRespectsTheSemiAutoFloorThroughModifiers()
    {
        using var work = new TempDirectory();
        using var cache = AetheriaStores.Open(Path.Combine(work.Path, "Aetheria.cc"), catalogWritable: true);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hullShape = new Shape(4, 4);
        foreach (var cell in hullShape.AllCoordinates) hullShape[cell] = true;
        cache.Upsert(new HullData
        {
            Name = "Skiff",
            HullType = HullType.Ship,
            Shape = hullShape,
            Durability = 100,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(1, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(2, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 1), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(1, 1), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(2, 1), Shape = new Shape() },
            }
        });
        cache.Upsert(new GearData
        {
            Name = "Reactor",
            Hardpoint = HardpointType.Sensors,
            Shape = new Shape(),
            Durability = 10,
            Behaviors = { new ReactorData { Charge = Const(1000f), Efficiency = Const(1f), OverloadEfficiency = Const(1f), ThrottlingFactor = Const(2f) } }
        });
        cache.Upsert(new GearData
        {
            Name = "MultiplierBooster",
            Hardpoint = HardpointType.Sensors,
            Shape = new Shape(),
            Durability = 10,
            Behaviors =
            {
                new StatModifierData
                {
                    Stat = new StatReference { Target = nameof(InstantWeaponData), Stat = nameof(InstantWeaponData.Cooldown) },
                    Modifier = Const(.25f),
                    Type = StatModifierType.Multiplier
                }
            }
        });
        cache.Upsert(new GearData
        {
            Name = "NegativeBooster",
            Hardpoint = HardpointType.Sensors,
            Shape = new Shape(),
            Durability = 10,
            Behaviors =
            {
                new StatModifierData
                {
                    Stat = new StatReference { Target = nameof(InstantWeaponData), Stat = nameof(InstantWeaponData.Cooldown) },
                    Modifier = Const(-.5f),
                    Type = StatModifierType.Constant
                }
            }
        });
        cache.Upsert(Gun("Plain", new InstantWeaponData { Cooldown = Const(.15f), Energy = Const(10f), Count = Const(1f), BurstTime = Const(0f) }));
        cache.Upsert(Gun("Charged", new ChargedWeaponData
        {
            Cooldown = Const(.15f), Energy = Const(10f), Count = Const(1f), BurstTime = Const(0f),
            ChargeTime = Const(1f), ChargeEnergy = Const(0f), CanFireEarly = true
        }));
        cache.Upsert(Gun("Auto", new AutoWeaponData { Cooldown = Const(.15f), Energy = Const(10f), Count = Const(1f), BurstTime = Const(0f) }));
        cache.FlushAsync().Wait();

        var settings = new GameplaySettings
        {
            DefaultEntitySettings = new EntitySettings(),
            Tiers = new[] { new RarityTier { Name = "Common", Quality = .5f, Color = new float3(1, 1, 1) } },
            QualityPriceModifier = new ExponentialLerp()
        };
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test Zone", Owner = null }, null);
        EquippableItem Mint(ItemData design) => new EquippableItem
        {
            Data = cache.RefOf<ItemData>(design),
            Durability = design is EquippableItemData eq ? eq.Durability : 0,
            Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(design), Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
        };

        var hull = cache.GetByName<HullData>("Skiff");
        var reactor = cache.GetByName<GearData>("Reactor");
        var mulBooster = cache.GetByName<GearData>("MultiplierBooster");
        var negBooster = cache.GetByName<GearData>("NegativeBooster");
        var plainData = cache.GetByName<GearData>("Plain");
        var chargedData = cache.GetByName<GearData>("Charged");
        var autoData = cache.GetByName<GearData>("Auto");

        // Multiplier 0.25x on 0.15 s -> raw 0.0375 s: semi-auto kinds clamp to 0.1 s, AutoWeapon evaluates to 0.0375 s.
        var mulShip = new Ship(items, zone, Mint(hull), new EntitySettings());
        Assert.True(mulShip.TryEquip(Mint(reactor), new int2(0, 0)));
        Assert.True(mulShip.TryEquip(Mint(mulBooster), new int2(1, 0)));
        Assert.True(mulShip.TryEquip(Mint(plainData), new int2(2, 0)));
        Assert.True(mulShip.TryEquip(Mint(chargedData), new int2(0, 1)));
        Assert.True(mulShip.TryEquip(Mint(autoData), new int2(1, 1)));
        zone.Admit(mulShip, piloted: false);

        // Stacked Multiplier 0.25x + Constant -0.5 s on semi-auto -> raw negative cooldown: still clamped to 0.1 s.
        var stackedShip = new Ship(items, zone, Mint(hull), new EntitySettings());
        Assert.True(stackedShip.TryEquip(Mint(reactor), new int2(0, 0)));
        Assert.True(stackedShip.TryEquip(Mint(mulBooster), new int2(1, 0)));
        Assert.True(stackedShip.TryEquip(Mint(negBooster), new int2(2, 0)));
        Assert.True(stackedShip.TryEquip(Mint(plainData), new int2(0, 1)));
        Assert.True(stackedShip.TryEquip(Mint(chargedData), new int2(1, 1)));
        zone.Admit(stackedShip, piloted: false);

        zone.Update(.001f);
        zone.Update(.001f);

        var mulPlain = (InstantWeapon) mulShip.Weapons.Single(w => w.Item.Data.Name == "Plain");
        var mulCharged = (ChargedWeapon) mulShip.Weapons.Single(w => w.Item.Data.Name == "Charged");
        var mulAuto = (AutoWeapon) mulShip.Weapons.Single(w => w.Item.Data.Name == "Auto");

        Assert.Equal(.1f, mulPlain.Cooldown, 4);
        Assert.Equal(.1f, mulCharged.Cooldown, 4);
        Assert.Equal(.0375f, mulAuto.Cooldown, 4);
        Assert.Equal(10f / .1f * .01f, mulPlain.PowerRequest(.01f), 4);
        Assert.Equal(10f / .1f * .01f, mulCharged.PowerRequest(.01f), 4);
        Assert.Equal(10f / .0375f * .01f, mulAuto.PowerRequest(.01f), 4);

        var stackedPlain = (InstantWeapon) stackedShip.Weapons.Single(w => w.Item.Data.Name == "Plain");
        var stackedCharged = (ChargedWeapon) stackedShip.Weapons.Single(w => w.Item.Data.Name == "Charged");

        Assert.Equal(.1f, stackedPlain.Cooldown, 4);
        Assert.Equal(.1f, stackedCharged.Cooldown, 4);
        Assert.Equal(10f / .1f * .01f, stackedPlain.PowerRequest(.01f), 4);
        Assert.Equal(10f / .1f * .01f, stackedCharged.PowerRequest(.01f), 4);
    }
}
