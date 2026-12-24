using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CultMath;
using GameCult.Caching;

// Economy content, world-tech-economy-expansion:
// 1. Seven competing-tech designs (Light Railgun, Heavy Railgun, Split-Warhead Missile Pod, Plasma Torch,
//    Thermal Sink, Precision Sensor Pod, High-Bypass Ion Drive) keyed deterministically under "world-expansion:<name>".
// 2. Twenty-five industrial/component CompoundCommodityData recipes sinking all five dead-ended refined metals
//    (Iron, Aluminium, Copper, Nickel, Uranium) and filling every design role across the catalog.
// 3. Role recipes for all 51 recipe-eligible existing offered designs + all 7 new designs.
// 4. Ten existing CompoundCommodityData items promoted to role-recipe Consumer Goods + outside-market:core-worlds.
// 5. Fourteen raw Workforce tunings bringing every raw link within 2x of the unchanged 0.0072222 median wage.
public sealed class WorldTechEconomyExpansion : EconomyBatch
{
    private EconomyAuthor _a;

    // Existing catalog records referenced by explicit key.
    private static readonly CultRecordKey SheetMetalKey = new("421e9788-d094-4c17-88cc-0d820e3cfeca");
    private static readonly CultRecordKey RebarKey = new("2aa99b2d-80ed-4640-9350-9affcfe6d8cd");
    private static readonly CultRecordKey SupportStrutKey = new("6dc76b7c-65c3-4cc1-bc2a-eace8e4f58d2");
    private static readonly CultRecordKey HeatSinkTileKey = new("0d6a518d-24e9-40bf-9861-301de17b5161");
    private static readonly CultRecordKey ShipFinsKey = new("4681d1af-1a6d-4c7e-b10d-5ee8295b9a79");
    private static readonly CultRecordKey AntireflectiveCoatingKey = new("4810a43b-bbb9-447d-b62e-b723e4d88afc");
    private static readonly CultRecordKey FuelKey = new("6821495a-4875-4350-a8e8-e813c3576aa8");
    private static readonly CultRecordKey AmmoKey = new("3085fc8a-ec0d-4f6f-a339-ea43edb573e6");

    private static CultRecordKey DesignKey(string name) =>
        new(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("world-expansion:" + name)).AsSpan(0, 16)).ToString("N"));

    private static CultRecordKey CommodityKey(string id) => new("commodity:" + id);

    public override void Author(EconomyAuthor author)
    {
        _a = author;

        AuthorNewDesigns();
        AuthorComponents();
        AuthorDesignBills();
        var consumerKeys = AuthorConsumerGoods();
        TuneRawWorkforces();
        AuthorCoreWorldsMarket(consumerKeys);
    }

    // ---- 1. Seven new competing-tech designs ----

    private void AuthorNewDesigns()
    {
        var ammo = new CultRecordRef<SimpleCommodityData>(AmmoKey);
        var missiles = new CultRecordRef<SimpleCommodityData>(CommodityKey("missiles"));

        // 1a. Light Railgun (1x2 Ballistic, ElectromagneticallyPropelled, ChargedWeaponData)
        PutDesign(new WeaponItemData
        {
            Name = "Light Railgun",
            Description = "Parallel conductive rails that drive a sabot slug past standard breech velocities after a brief capacitor charge.",
            Hardpoint = HardpointType.Ballistic,
            WeaponType = WeaponType.ElectromagneticallyPropelled,
            WeaponRange = WeaponRange.Long,
            WeaponCaliber = WeaponCaliber.Small,
            WeaponFireTypes = WeaponFireType.Direct | WeaponFireType.Charged,
            WeaponModifiers = WeaponModifiers.ArmorPenetrating,
            Shape = Rect(1, 2),
            Mass = 90f,
            Durability = 60f,
            Price = 1,
            SpecificHeat = 1f,
            Conductivity = 1f,
            ThermalResilience = 4f,
            MinimumTemperature = 223.15f,
            MaximumTemperature = 473.15f,
            OptimalTemperature = 286.9f,
            PlateauWidth = 30f,
            Roles = Roles(("rail barrel", 1), ("feed mechanism", 1)),
            Behaviors = new List<BehaviorData>
            {
                new ChargedWeaponData
                {
                    ChargeTime = Flat(0.4f),
                    ChargeEnergy = Flat(25f),
                    ChargeHeat = Flat(150f),
                    CanFireEarly = false,
                    FailureCharge = 0f,
                    FailureDamage = 1f,
                    ChargeFiringDamageMultiplier = 1f,
                    ChargeFiringSpreadMultiplier = 1f,
                    ChargeFiringBurstCountMultiplier = 1f,
                    ChargeFiringVisibilityMultiplier = 1f,
                    ChargeFiringVelocityMultiplier = 1f,
                    ChargeFiringHeatMultiplier = 1f,
                    Count = Flat(1f),
                    BurstTime = Flat(0f),
                    Cooldown = Ranged(0.85f, 0.45f, "feed mechanism", 2f, heat: 0.125f, dur: 0.25f),
                    SingleAmmoBurst = true,
                    DamageType = DamageType.Kinetic,
                    Damage = Ranged(75f, 145f, "rail barrel", 2f, heat: 0.125f, dur: 0.25f),
                    Penetration = Ranged(0.35f, 0.60f, "rail barrel", 1f),
                    DamageSpread = Flat(0f),
                    MinRange = Flat(0f),
                    Range = Ranged(1100f, 1800f, "rail barrel", 2f, heat: 0.125f, dur: 0.25f),
                    EffectiveRange = Ranged(550f, 900f, "rail barrel", 2f, heat: 0.125f, dur: 0.25f),
                    DamageAtMaxRange = 0f,
                    EffectPrefab = "ef449f098500f044e83340f6abe87984",
                    Energy = Ranged(8f, 5f, "feed mechanism", 1.5f, heat: 0.125f, dur: 0.25f),
                    Heat = Ranged(300f, 180f, "feed mechanism", 1.5f, heat: 0.125f, dur: 0.25f),
                    Visibility = Ranged(900f, 450f, "feed mechanism", 1.5f, heat: 0.125f, dur: 0.25f),
                    AmmoType = ammo,
                    MagazineSize = 10,
                    ReloadTime = 3f,
                    Spread = Ranged(0.25f, 0.05f, "feed mechanism", 2f, dur: 0.25f),
                    Velocity = Ranged(800f, 1400f, "rail barrel", 2f, dur: 0.25f),
                    Tracking = FlatNoTerms(4f),
                }
            }
        });

        // 1a. Heavy Railgun (2x2 Ballistic, ElectromagneticallyPropelled, ChargedWeaponData)
        PutDesign(new WeaponItemData
        {
            Name = "Heavy Railgun",
            Description = "Multi-stage coil-jacketed cannon that accelerates heavy penetrators across the engagement zone.",
            Hardpoint = HardpointType.Ballistic,
            WeaponType = WeaponType.ElectromagneticallyPropelled,
            WeaponRange = WeaponRange.Long,
            WeaponCaliber = WeaponCaliber.Large,
            WeaponFireTypes = WeaponFireType.Direct | WeaponFireType.Charged,
            WeaponModifiers = WeaponModifiers.ArmorPenetrating,
            Shape = Rect(2, 2),
            Mass = 260f,
            Durability = 180f,
            Price = 1,
            SpecificHeat = 1f,
            Conductivity = 1f,
            ThermalResilience = 1f,
            MinimumTemperature = 223.15f,
            MaximumTemperature = 473.15f,
            OptimalTemperature = 286.9f,
            PlateauWidth = 30f,
            Roles = Roles(("coil barrel", 4), ("tracking feed", 2)),
            Behaviors = new List<BehaviorData>
            {
                new ChargedWeaponData
                {
                    ChargeTime = Flat(1.5f),
                    ChargeEnergy = Flat(80f),
                    ChargeHeat = Flat(500f),
                    CanFireEarly = false,
                    FailureCharge = 0f,
                    FailureDamage = 1f,
                    ChargeFiringDamageMultiplier = 1f,
                    ChargeFiringSpreadMultiplier = 1f,
                    ChargeFiringBurstCountMultiplier = 1f,
                    ChargeFiringVisibilityMultiplier = 1f,
                    ChargeFiringVelocityMultiplier = 1f,
                    ChargeFiringHeatMultiplier = 1f,
                    Count = Flat(1f),
                    BurstTime = Flat(0f),
                    Cooldown = Ranged(2.2f, 1.4f, "tracking feed", 2f, heat: 0.125f, dur: 0.25f),
                    SingleAmmoBurst = true,
                    DamageType = DamageType.Kinetic,
                    Damage = Ranged(140f, 280f, "coil barrel", 2f, dur: 0.25f),
                    Penetration = Ranged(0.50f, 0.85f, "coil barrel", 1f),
                    DamageSpread = Flat(0f),
                    MinRange = Flat(0f),
                    Range = Ranged(1400f, 2400f, "coil barrel", 2f, heat: 0.125f, dur: 0.25f),
                    EffectiveRange = Ranged(700f, 1200f, "coil barrel", 2f, heat: 0.125f, dur: 0.25f),
                    DamageAtMaxRange = 0f,
                    EffectPrefab = "3e2a11529f2c91b44a49cafdef63d480",
                    Energy = Ranged(30f, 20f, "tracking feed", 1.5f, heat: 0.125f, dur: 0.25f),
                    Heat = Ranged(900f, 550f, "tracking feed", 1.5f, heat: 0.125f, dur: 0.25f),
                    Visibility = Ranged(1400f, 700f, "tracking feed", 1.5f, heat: 0.125f, dur: 0.5f),
                    AmmoType = ammo,
                    MagazineSize = 6,
                    ReloadTime = 4f,
                    Spread = Ranged(0.20f, 0.04f, "tracking feed", 2f, dur: 0.25f),
                    Velocity = Ranged(1000f, 1800f, "coil barrel", 2f, dur: 0.25f),
                    Tracking = FlatNoTerms(2.5f),
                }
            }
        });

        // 1b. Split-Warhead Missile Pod (1x3 Launcher, SplitMissile, GuidedWeaponData Count=4 + all 5 MunitionPartData)
        PutDesign(new WeaponItemData
        {
            Name = "Split-Warhead Missile Pod",
            Description = "Guided pod launching four-round salvos whose clustered sub-frames saturate point defence on approach.",
            Hardpoint = HardpointType.Launcher,
            WeaponType = WeaponType.SplitMissile,
            WeaponRange = WeaponRange.Medium,
            WeaponCaliber = WeaponCaliber.Medium,
            WeaponFireTypes = WeaponFireType.Guided,
            WeaponModifiers = WeaponModifiers.Cluster,
            Shape = Rect(1, 3),
            Mass = 120f,
            Durability = 90f,
            Price = 1,
            SpecificHeat = 1f,
            Conductivity = 1f,
            ThermalResilience = 1f,
            MinimumTemperature = 223.15f,
            MaximumTemperature = 473.15f,
            OptimalTemperature = 286.9f,
            PlateauWidth = 30f,
            Roles = Roles(("warhead", 3), ("guidance system", 1), ("thruster", 2)),
            Behaviors = new List<BehaviorData>
            {
                new GuidedWeaponData
                {
                    GuidanceCurve = new[] { new float4(0f, 0.96f, 0f, 0f), new float4(1f, 1f, 0f, 0f) },
                    ThrustCurve = new[] { new float4(0f, 0f, 0f, 0f), new float4(0.1f, 1f, 0f, 0f), new float4(1f, 0f, 0f, 0f) },
                    LiftCurve = new[] { new float4(0f, 0f, 0f, 0f), new float4(1f, 0f, 0f, 0f) },
                    Count = Flat(4f),
                    BurstTime = Flat(0.3f),
                    Cooldown = Ranged(6f, 3.5f, "guidance system", 1.5f, heat: 0.125f, dur: 0.25f),
                    SingleAmmoBurst = false,
                    DamageType = DamageType.Thermal,
                    Damage = Ranged(200f, 560f, "warhead", 2f, dur: 0.125f),
                    Penetration = Ranged(0.15f, 0.30f, "warhead", 1f),
                    DamageSpread = Ranged(0.8f, 1.4f, "warhead", 1f),
                    MinRange = Flat(0f),
                    Range = Ranged(900f, 1600f, "guidance system", 2f),
                    EffectiveRange = FlatNoTerms(float.PositiveInfinity),
                    DamageAtMaxRange = 0f,
                    EffectPrefab = "ae107f652dc6e6341a779cef636bfb49",
                    Energy = Ranged(15f, 25f, "guidance system", 1f),
                    Heat = Ranged(350f, 600f, "guidance system", 1f),
                    Visibility = Ranged(1100f, 300f, "guidance system", 1.5f, heat: 0.25f, dur: 0.125f),
                    AmmoType = missiles,
                    MagazineSize = 36,
                    ReloadTime = 4f,
                    Spread = Flat(0f),
                    Velocity = Ranged(80f, 140f, "thruster", 2f),
                    Tracking = FlatNoTerms(float.PositiveInfinity),
                },
                new MunitionHullData
                {
                    Durability = FlatNoTerms(20f),
                    Radius = FlatNoTerms(4f),
                },
                new MunitionThrusterData
                {
                    Acceleration = Ranged(600f, 1600f, "thruster", 1.25f, dur: 0.25f),
                    Lateral = Ranged(300f, 800f, "thruster", 1.25f, dur: 0.25f),
                    MaxSpeed = Ranged(400f, 600f, "thruster", 1.5f),
                    Visibility = FlatNoTerms(10f),
                },
                new MunitionSeekerData
                {
                    Sensitivity = FlatNoTerms(0.75f),
                    BeamWidth = FlatNoTerms(60f),
                    Range = FlatNoTerms(600f),
                },
                new MunitionControlData
                {
                    Navigation = FlatNoTerms(3f),
                    Evasion = FlatNoTerms(0.6f),
                    EvasionFrequency = FlatNoTerms(1f),
                    Lifetime = FlatNoTerms(4f),
                    Cognition = FlatNoTerms(0.5f),
                },
                new MunitionFuelData
                {
                    DeltaV = FlatNoTerms(900f),
                }
            }
        });

        // 1b. Plasma Torch (1x2 Energy, Jet, ConstantWeaponData, reactor-fed)
        PutDesign(new WeaponItemData
        {
            Name = "Plasma Torch",
            Description = "Magnetic-nozzle cutter projecting a continuous superheated stream at close quarters straight off the reactor bus.",
            Hardpoint = HardpointType.Energy,
            WeaponType = WeaponType.Jet,
            WeaponRange = WeaponRange.Short,
            WeaponCaliber = WeaponCaliber.Small,
            WeaponFireTypes = WeaponFireType.Direct | WeaponFireType.Continuous,
            WeaponModifiers = WeaponModifiers.Incendiary,
            Shape = Rect(1, 2),
            Mass = 85f,
            Durability = 70f,
            Price = 1,
            SpecificHeat = 1f,
            Conductivity = 1f,
            ThermalResilience = 2f,
            MinimumTemperature = 263.15f,
            MaximumTemperature = 398.15f,
            OptimalTemperature = 297.575f,
            PlateauWidth = 16.2f,
            Roles = Roles(("focusing array", 1), ("power coupling", 1)),
            Behaviors = new List<BehaviorData>
            {
                new ConstantWeaponData
                {
                    AmmoInterval = 1f,
                    DamageType = DamageType.Thermal,
                    Damage = Ranged(35f, 110f, "focusing array", 2f, heat: 0.25f, dur: 0.25f),
                    Penetration = Flat(0f),
                    DamageSpread = Flat(0f),
                    MinRange = Flat(0f),
                    Range = Ranged(300f, 600f, "focusing array", 2f, heat: 0.25f, dur: 0.25f),
                    EffectiveRange = Ranged(150f, 300f, "focusing array", 2f, heat: 0.25f, dur: 0.25f),
                    DamageAtMaxRange = 0f,
                    EffectPrefab = "c02ed92d24947fe4f948d073cc7378b0",
                    Energy = Ranged(30f, 55f, "power coupling", 1.5f),
                    Heat = Ranged(1200f, 650f, "power coupling", 1.75f),
                    Visibility = Ranged(700f, 250f, "power coupling", 2f, heat: 0.25f, dur: 0.25f),
                    AmmoType = default,
                    MagazineSize = 1,
                    ReloadTime = 1f,
                    Spread = Ranged(0.20f, 0.05f, "power coupling", 2f, heat: 0.25f, dur: 0.25f),
                    Velocity = Flat(0f),
                    Tracking = FlatNoTerms(12f),
                }
            }
        });

        // 1c. Thermal Sink (2x1 Radiator, RadiatorData+ThermotoggleData+WearData, ThermalMass 260..420)
        PutDesign(new GearData
        {
            Name = "Thermal Sink",
            Description = "High-capacity phase-change thermal bank paired with a compact heat pump to absorb weapon and drive spikes.",
            Hardpoint = HardpointType.Radiator,
            Shape = Rect(2, 1),
            Mass = 160f,
            Durability = 110f,
            Price = 1,
            SpecificHeat = 1f,
            Conductivity = 1f,
            ThermalResilience = 2f,
            MinimumTemperature = 223.15f,
            MaximumTemperature = 473.15f,
            OptimalTemperature = 286.9f,
            PlateauWidth = 30f,
            Roles = Roles(("fins", 1), ("pump", 1), ("reservoir", 2)),
            Behaviors = new List<BehaviorData>
            {
                new ThermotoggleData
                {
                    TargetTemperature = 273.15f,
                    HighPass = true,
                    Adjustable = false,
                },
                new RadiatorData
                {
                    Emissivity = RangedNoHeat(3f, 6f, "fins", 1.5f, dur: 0.25f),
                    PumpedHeat = Ranged(1200f, 4200f, "pump", 2f, heat: 0.25f, dur: 0.5f, power: 1f),
                    TemperatureFloor = 273.15f,
                    WasteHeat = Ranged(200f, 80f, "fins", 1.5f, heat: 0.25f, dur: 0.5f),
                    EnergyUsage = Ranged(4f, 2f, "pump", 1.5f, heat: 0.25f, dur: 0.5f),
                    ThermalMass = RangedNoHeat(260f, 420f, "reservoir", 2f),
                },
                new WearData { PerSecond = true }
            }
        });

        // 1c. Precision Sensor Pod (1x1 Sensors, SensorData, InterceptFactor 0.5..2 exp Log(3)/Log(2))
        PutDesign(new GearData
        {
            Name = "Precision Sensor Pod",
            Description = "Baffled narrow-band receiver and pulse emitter engineered for clean contact discrimination with tight sidelobe control.",
            Hardpoint = HardpointType.Sensors,
            Shape = Rect(1, 1),
            Mass = 180f,
            Durability = 50f,
            Price = 1,
            SpecificHeat = 1f,
            Conductivity = 1f,
            ThermalResilience = 1f,
            MinimumTemperature = 200f,
            MaximumTemperature = 400f,
            OptimalTemperature = 251f,
            PlateauWidth = 24f,
            Roles = Roles(("receiver", 1), ("emitter", 1), ("emission-discipline", 1)),
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = RangedNoHeat(0.25f, 1.5f, "receiver", 1.5f, heat: 0.4f, dur: 0.4f),
                    SensitivityCurve = new BezierCurve { Keys = new[] { new float4(0f, 1f, 0f, 0f), new float4(1f, 0f, -1.7656243f, -1.7656243f) } },
                    PingBoost = RangedNoHeat(12f, 30f, "emitter", 2f, heat: 0.0625f, dur: 0.125f),
                    PingEnergy = RangedNoHeat(120f, 80f, "emitter", 2f, heat: 0.25f, dur: 0.25f),
                    PingRange = RangedNoHeat(1500f, 6500f, "emitter", 2f, heat: 0.125f, dur: 0.25f),
                    PingCooldown = RangedNoHeat(16f, 4f, "emitter", 2f, heat: 0.125f, dur: 0.125f),
                    PingDuration = 2f,
                    PingRadiusExponent = 0.5f,
                    InterceptFactor = RangedNoHeat(0.5f, 2f, "emission-discipline", MathF.Log(3f) / MathF.Log(2f)),
                }
            }
        });

        // 1c. High-Bypass Ion Drive (2x1 Thruster, ThrusterData+WearData, low vis/heat)
        PutDesign(new GearData
        {
            Name = "High-Bypass Ion Drive",
            Description = "Cold-plume electrostatic thruster tuned for quiet patrol transits with minimal thermal or optical signature.",
            Hardpoint = HardpointType.Thruster,
            Shape = Rect(2, 1),
            Mass = 90f,
            Durability = 80f,
            Price = 1,
            SpecificHeat = 2.5f,
            Conductivity = 5f,
            ThermalResilience = 15f,
            MinimumTemperature = 200f,
            MaximumTemperature = 400f,
            OptimalTemperature = 251f,
            PlateauWidth = 24f,
            Roles = Roles(("injector", 1), ("nozzle", 1)),
            Behaviors = new List<BehaviorData>
            {
                new ThrusterData
                {
                    Thrust = RangedNoHeat(80000f, 220000f, "nozzle", 2f, heat: 0.0625f, dur: 0.5f, power: 1f),
                    Visibility = RangedNoHeat(80f, 15f, "nozzle", 2f, heat: 0.25f, dur: 0.25f),
                    Heat = RangedNoHeat(450f, 180f, "injector", 1.75f, dur: 0.125f),
                    EnergyUsage = FlatNoTerms(0f),
                    ParticlesPrefab = "016516404b2bc1649bdf789bfc96d1cb",
                    Slew = FlatNoTerms(0f),
                },
                new WearData { PerSecond = true }
            }
        });
    }

    // ---- 2. Twenty-five component / industrial CompoundCommodityData recipes ----

    private void AuthorComponents()
    {
        var iron = Commodity("iron");
        var aluminium = Commodity("aluminium");
        var copper = Commodity("copper");
        var nickel = Commodity("nickel");
        var uranium = Named("Uranium");
        var titanium = Commodity("titanium");
        var tungsten = Commodity("tungsten");
        var rareEarth = Commodity("rare-earth-oxides");
        var pgm = Commodity("platinum-group-metals");
        var steel = Commodity("steel");
        var oxygen = Commodity("oxygen");
        var ammonia = Commodity("ammonia");
        var diamond = Named("Diamond");
        var board = Named("Circuit Board");
        var gold = Named("Gold");
        var actuator = Named("Actuator");
        var water = Named("Water");
        var methane = Named("Methane");
        var forging = Named("Gun Forging");

        // 2a. Iron & Aluminium recipes
        var sheetMetal = ExistingCommodity(SheetMetalKey);
        Recipe(sheetMetal, "processing", 600, 14,
            "Cold-rolled iron sheet leaves the mill before the hull yards even cut frames; every repair patch and bulkhead plate begins on these rollers.",
            new[] { "plating" }, (iron, 2));

        var rebar = ExistingCommodity(RebarKey);
        Recipe(rebar, "processing", 480, 12,
            "Twisted iron rod bundled for orbital concrete and station trusses: ugly, heavy, and present in every permanent berth in the Belt.",
            Array.Empty<string>(), (iron, 2));

        var strut = ExistingCommodity(SupportStrutKey);
        Recipe(strut, "fabrication", 600, 16,
            "Steel collars welded over rebar cages form the load-bearing ribs inside habitats and docks, and Core-bound haulers never stop buying them.",
            Array.Empty<string>(), (rebar, 1), (steel, 1));

        var heatSinkTile = ExistingCommodity(HeatSinkTileKey);
        Recipe(heatSinkTile, "fabrication", 600, 16,
            "Bonded aluminium fins brazed over copper heat-spreader plates carry waste heat out to a radiator panel or suppress a launch plume.",
            new[] { "fins", "heat sink" }, (aluminium, 2), (copper, 1));

        var coolantManifold = NewComponent("coolant-manifold", "Coolant Manifold",
            "Brazed aluminium and copper header block with internal circulation channels for thermal loops and field banks.", 8f,
            "fabrication", 720, 18,
            "Every radiator loop and shield projector stores its working volume in manifolds like these; cracks in the brazed copper joints end more sorties than hull breaches.",
            new[] { "reservoir" }, (aluminium, 2), (copper, 1));

        var shipFins = ExistingCommodity(ShipFinsKey);
        Recipe(shipFins, "fabrication", 720, 18,
            "Titanium-stiffened aluminium vanes direct exhaust and vent plumes away from seeker heads and thermal cameras.",
            new[] { "baffles" }, (aluminium, 2), (titanium, 1));

        var arCoating = ExistingCommodity(AntireflectiveCoatingKey);
        Recipe(arCoating, "processing", 900, 20,
            "Vapour-deposited rare-earth fluoride over an aluminium substrate cuts stray glint off sensor windows and optical domes.",
            new[] { "emission-discipline" }, (aluminium, 1), (rareEarth, 1));

        var focusingLens = NewComponent("focusing-lens", "Focusing Lens",
            "Diamond-ground optical element doped with rare earths and seated in a machined aluminium cell.", 4f,
            "fabrication", 1200, 24,
            "An energy mount lives or dies by how clean its lens sits at thermal soak; diamond grit shapes the face and rare-earth doping keeps it from clouding under load.",
            new[] { "focusing array" }, (diamond, 1), (rareEarth, 1), (aluminium, 1));

        // 2b. Copper, Nickel & Uranium recipes
        var powerCoupling = NewComponent("power-coupling", "Power Coupling",
            "Heavy copper busbars mated to a switching controller board for high-current weapon feeds.", 6f,
            "fabrication", 720, 18,
            "A beam weapon's weak link is always where reactor bus meets mount; burnt copper couplings are half of every yard's rush orders.",
            new[] { "power coupling" }, (copper, 2), (board, 1));

        var copperRailBarrel = NewComponent("copper-rail-barrel", "Copper Rail Barrel",
            "Forged gun blank fitted with twin copper armature rails inside a titanium structural spine.", 42f,
            "fabrication", 1200, 30,
            "Railguns eat their copper rails by the magazine: titanium holds the Lorentz kick together while the copper carries the pulse that throws the sabot.",
            new[] { "rail barrel" }, (forging, 1), (copper, 2), (titanium, 1));

        var capacitorBank = NewComponent("capacitor-bank", "Capacitor Bank",
            "Stacked copper-foil dielectric cells in an aluminium casing with a charge-balancing board.", 14f,
            "fabrication", 900, 20,
            "Ships that fight in bursts carry their fight in capacitor banks, trading hull mass for seconds of power no reactor of that size could sustain.",
            new[] { "storage cell" }, (copper, 2), (aluminium, 1), (board, 1));

        var powerRegulator = NewComponent("power-regulator", "Power Regulator",
            "Platinum-contact voltage and current regulator built around copper choke coils and a control board.", 8f,
            "fabrication", 1200, 24,
            "Reactors, shields and capacitors all depend on platinum contacts that do not weld shut when a bus surges.",
            new[] { "regulator", "converter" }, (board, 1), (copper, 2), (pgm, 1));

        var sensorReceiver = NewComponent("sensor-receiver", "Sensor Receiver",
            "Gold-trace front-end amplifier and low-noise receiver board in a shielded copper housing.", 5f,
            "fabrication", 900, 20,
            "Gold wire bonds keep faint returns readable years after cheaper alloys corrode; every listening post and sensor pod starts here.",
            new[] { "receiver" }, (board, 1), (copper, 1), (gold, 1));

        var signalEmitter = NewComponent("signal-emitter", "Signal Emitter",
            "Rare-earth magnetron and copper waveguide assembly housed in a titanium shroud for active pings and field projection.", 7f,
            "fabrication", 1080, 22,
            "Shields and active sensors share the same high-power emitter craft: copper carries the pulse, rare earths shape the field, and titanium keeps the waveguide from warping.",
            new[] { "emitter" }, (rareEarth, 1), (copper, 2), (titanium, 1));

        var antennaArray = NewComponent("antenna-array", "Antenna Array",
            "Phased copper dipole elements mounted on a lightweight aluminium frame with rare-earth phase shifters.", 9f,
            "fabrication", 900, 20,
            "Fire-control computers are blind without an array that steers electronically faster than a hull can turn.",
            new[] { "array" }, (copper, 2), (aluminium, 1), (rareEarth, 1));

        var scanArray = NewComponent("scan-array", "Scan Array",
            "Precision optical-and-RF inspection head combining a focusing lens, copper coils and an analyser board.", 8f,
            "fabrication", 1200, 24,
            "Customs cutters and prospector rigs alike rely on scan arrays to read holds and rock cores without opening a hatch.",
            new[] { "scan array" }, (focusingLens, 1), (board, 1), (copper, 1));

        // 2c. Nickel, Uranium & misc recipes
        var superalloyInjector = NewComponent("superalloy-injector", "Superalloy Injector",
            "Nickel-titanium superalloy propellant manifold and high-pressure injector valve assembly in a steel body.", 12f,
            "fabrication", 900, 22,
            "Drive injectors run on the wrong side of thermal limits: nickel superalloy keeps the throat from eroding while titanium trims the mass.",
            new[] { "injector" }, (nickel, 2), (titanium, 1), (steel, 1));

        var reactionNozzle = NewComponent("reaction-nozzle", "Reaction Nozzle",
            "Tungsten-throated expansion bell clad in nickel superalloy to take continuous exhaust wash.", 16f,
            "fabrication", 900, 22,
            "Every drive and coolant vent pushes hot gas through a tungsten throat; when wolframite ships late, yards stack half-built thrusters waiting on nozzles.",
            new[] { "nozzle" }, (nickel, 2), (tungsten, 1));

        var thermalPump = NewComponent("thermal-pump", "Thermal Pump",
            "Nickel-lined circulation pump driven by a sealed actuator over copper windings.", 10f,
            "fabrication", 720, 18,
            "Heat only moves as fast as the pump pushing coolant through the radiator loop; nickel keeps reactive coolants from eating the impeller.",
            new[] { "pump" }, (nickel, 1), (copper, 1), (actuator, 1));

        var heatingElement = NewComponent("heating-element", "Heating Element",
            "Coiled nickel-resistance heater element bonded to copper terminal lugs.", 4f,
            "fabrication", 480, 14,
            "Cold hulls kill crews and freeze batteries before a shot is fired; simple nickel-copper resistance coils keep compartments and EVA boots alive.",
            new[] { "heating element" }, (nickel, 2), (copper, 1));

        var fissionCore = NewComponent("fission-core", "Fission Core",
            "Enriched uranium fuel assembly clad in tungsten-lined nickel alloy containment.", 45f,
            "fabrication", 1800, 36,
            "Every reactor and emergency life-support cell traces its power back to sealed yellowcake pellets inside tungsten-nickel cladding.",
            new[] { "core" }, (uranium, 2), (tungsten, 1), (nickel, 1));

        var logicCore = NewComponent("logic-core", "Logic Core",
            "Dual circuit boards bridged with gold interconnects and platinum timing relays for fire-control compute.", 3f,
            "fabrication", 1200, 24,
            "A targeting computer is two boards that agree fast enough to matter; gold and platinum keep the bus quiet when the hull takes a hit.",
            new[] { "processor" }, (board, 2), (gold, 1), (pgm, 1));

        var guidanceUnit = NewComponent("guidance-unit", "Guidance Unit",
            "Compact inertial-and-seeker guidance package built with platinum contacts and rare-earth magnetometers.", 3.5f,
            "fabrication", 1080, 22,
            "Missiles live for seconds and spend every one of them pulling hard G; only platinum contacts and rare-earth gyros survive launch.",
            new[] { "guidance system" }, (board, 1), (pgm, 1), (rareEarth, 1));

        var cryoCoolant = NewComponent("cryo-coolant", "Cryo Coolant",
            "Pressurised ammonia-water working fluid blended for emergency thermal venting and closed-loop life support.", 1.5f,
            "processing", 360, 12,
            "Ammonia and water make the simplest working fluid in the Belt: cheap to refill, brutal on a hull leak, and essential when a radiator runs dry.",
            new[] { "coolant" }, (ammonia, 2), (water, 2));

        var fuel = ExistingCommodity(FuelKey);
        Recipe(fuel, "processing", 360, 12,
            "Liquefied methane and oxygen metered for burn canisters, overdrive cartridges and inter-belt freight.",
            new[] { "propellant" }, (methane, 2), (oxygen, 2));
    }

    // ---- 3. Design role recipes (51 existing + 7 new) ----

    private void AuthorDesignBills()
    {
        const string energyLore = "An energy mount pairs a focusing optic with a high-current reactor coupling.";
        const string launcherLore = "A launcher mates warheads and rocket motors under a guidance bus.";
        const string radiatorLore = "A radiator turns reservoir mass, circulation and fin surface into rejected heat.";
        const string reactorLore = "A reactor couples a fissile core to a surge-tolerant power regulator.";
        const string sensorLore = "A sensor pod balances receiver sensitivity, active emission and stray-signature discipline.";
        const string shieldLore = "A shield projector marries field emitters, energy reservoirs and fast regulators.";
        const string thrusterLore = "A drive pairs propellant injectors with an erosion-resistant reaction nozzle.";
        const string hullLore = "A ship hull wraps its frame in cold-rolled hull plating.";

        // 8 Energy weapons
        Bill("Light Laser", 30, energyLore);
        Bill("Cell Blaster", 36, energyLore);
        Bill("Long Laser", 40, energyLore);
        Bill("Point Defense Laser", 30, energyLore);
        Bill("Heavy Beam Laser", 80, energyLore);
        Bill("Charged Blaster", 50, energyLore);
        Bill("Charged Scatter Blaster", 60, energyLore);
        Bill("Lightning Projector", 55, energyLore);

        // 5 Launchers
        Bill("Guided Missile Launcher", 40, launcherLore);
        Bill("Long-Range Missile Rack", 60, launcherLore);
        Bill("Short-Range Missile Rack", 55, launcherLore);
        Bill("Swarm Rocket Pod", 45, launcherLore);
        Bill("Incendiary Rocket Pod", 45, launcherLore);

        // 5 Radiators
        Bill("Radiator", 24, radiatorLore);
        Bill("Long Radiator", 32, radiatorLore);
        Bill("Adaptive Radiator", 36, radiatorLore);
        Bill("Heat Pump", 40, radiatorLore);
        Bill("Cryogenic Heat Pump", 48, radiatorLore);

        // 10 Reactors
        Bill("Compact Reactor", 40, reactorLore);
        Bill("Heavy Reactor", 70, reactorLore);
        Bill("High-Yield Reactor", 80, reactorLore);
        Bill("Ring Reactor", 90, reactorLore);
        Bill("Muon Fusion Reactor", 85, reactorLore);
        Bill("Station Reactor", 100, reactorLore);
        Bill("Heavy Station Reactor", 130, reactorLore);
        Bill("High-Yield Station Reactor", 150, reactorLore);
        Bill("Ring Station Reactor", 140, reactorLore);
        Bill("Muon Fusion Station Reactor", 160, reactorLore);

        // 2 Sensors
        Bill("Compact Sensor", 32, sensorLore);
        Bill("Sensor Array", 70, sensorLore);

        // 2 Shields
        Bill("Light Shield Projector", 45, shieldLore);
        Bill("Heavy Shield Projector", 90, shieldLore);

        // 7 Thrusters
        Bill("Small Drive", 24, thrusterLore);
        Bill("Medium Drive", 32, thrusterLore);
        Bill("Large Drive", 48, thrusterLore);
        Bill("Rugged Drive", 36, thrusterLore);
        Bill("Racing Drive", 48, thrusterLore);
        Bill("High-Thrust Drive", 56, thrusterLore);
        Bill("Burn Drive", 60, thrusterLore);

        // 8 Role-bearing Tools
        Bill("Industrial Thermostatic Heater", 28, "Resistance elements wired across a hull frame keep holds and yards above freezing.");
        Bill("Capacitor", 34, "High-density dielectric cells and regulators smooth burst draws off the main bus.");
        Bill("Passive Array", 28, "Sensitive receivers listen without broadcasting a ping.");
        Bill("Inspection Scanner", 34, "Compact scan heads probe cargo and hulls while keeping stray emissions low.");
        Bill("Launch Baffle", 26, "Venting vanes and sink tiles mask a launcher's exhaust flash.");
        Bill("Launch Suppressor", 30, "Shrouded baffles and heavy heat sinks absorb missile ignition signatures.");
        Bill("Targeting Computer", 36, "Logic cores and phased arrays convert sensor tracks into firing solutions.");
        Bill("Fire Control Array", 48, "Dedicated fire-control compute paired with wide-aperture tracking arrays.");

        // 2 Ship Hulls (explicit plating counts)
        Bill("Longinus", 240, hullLore, ("plating", 200));
        Bill("Djinni", 360, hullLore, ("plating", 350));

        // 2 Consumables
        Bill("Coolant Vent", 18, "Pressurised coolant vented through a sacrificial nozzle dumps emergency heat in a cloud.");
        Bill("Thruster Overdrive", 22, "Hot-burn propellant and a hard-wired regulator push a drive past its rated thrust.");

        // 7 New Designs
        Bill("Light Railgun", 38, "A copper rail barrel and feed mechanism turn stored charge and solid rounds into hypervelocity fire.",
            ("rail barrel", 1), ("feed mechanism", 1));
        Bill("Heavy Railgun", 90, "Four wound coil barrels and twin tracking feeds brace a capital mount for siege shots.",
            ("coil barrel", 4), ("tracking feed", 2));
        Bill("Split-Warhead Missile Pod", 55, launcherLore,
            ("warhead", 3), ("guidance system", 1), ("thruster", 2));
        Bill("Plasma Torch", 38, energyLore,
            ("focusing array", 1), ("power coupling", 1));
        Bill("Thermal Sink", 44, radiatorLore,
            ("fins", 1), ("pump", 1), ("reservoir", 2));
        Bill("Precision Sensor Pod", 40, sensorLore,
            ("receiver", 1), ("emitter", 1), ("emission-discipline", 1));
        Bill("High-Bypass Ion Drive", 38, thrusterLore,
            ("injector", 1), ("nozzle", 1));
    }

    // ---- 4. Ten existing CompoundCommodityData items promoted to Consumer Goods ----

    private CultRecordKey[] AuthorConsumerGoods()
    {
        var specs = new (string Name, int Workforce, string Lore, string[] Roles)[]
        {
            ("Spacesuit", 28,
                "Pressure suit built from hull plating, thermal fins, coolant manifold and an EVA thruster pack for hard-vacuum shifts.",
                new[] { "thruster", "plating", "fins", "reservoir" }),
            ("Emergency Personal Life Support System", 30,
                "Belt-worn micro-reactor, circulation pump, reservoir and cryo-coolant cartridge that buys hours after a hull breach.",
                new[] { "pump", "reservoir", "core", "coolant" }),
            ("Paparazzi Drone", 36,
                "Autonomous camera flyer packed with ship-grade tracking feeds, micro-thrusters and receivers that Core media syndicates buy by the crate.",
                new[] { "thruster", "tracking feed", "dispenser", "receiver", "nozzle", "injector" }),
            ("Holo-desk", 32,
                "Executive projection console combining a focusing optic, power coupling, logic core and phased array.",
                new[] { "focusing array", "power coupling", "processor", "array" }),
            ("Geiger Counter", 24,
                "Shielded radiation and emission surveyor built from a scan array, receiver, emitter and antireflective optics.",
                new[] { "scan array", "receiver", "emitter", "emission-discipline" }),
            ("Safety Goggles", 16,
                "Optical-grade eye protection combining coated filters and precision focusing elements.",
                new[] { "focusing array", "emission-discipline" }),
            ("Crash Test Dummy", 26,
                "Instrumented impact mannequin packed with live-grade sensors, baffling, plating and pyrotechnic test charges.",
                new[] { "warhead", "plating", "guidance system", "baffles" }),
            ("Inertial Compensating Seatbelt", 28,
                "Active restraint harness with regulated capacitor discharge, gas pre-tensioner and heated webbing.",
                new[] { "regulator", "converter", "storage cell", "heating element", "propellant" }),
            ("Magnetic EVA Boots", 22,
                "Plated deck boots with heated soles and capacitive mag-lock coils for zero-g exterior work.",
                new[] { "heating element", "storage cell", "plating" }),
            ("All-Surface Stylus", 18,
                "Active-emitter drafting stylus with a miniature power coupling that writes on raw plate or glass alike.",
                new[] { "power coupling", "emitter" }),
        };

        var keys = new List<CultRecordKey>(specs.Length);
        foreach (var (name, workforce, lore, roles) in specs)
        {
            CultRecordKey key = default;
            _a.Edit<CompoundCommodityData>(name, c =>
            {
                key = _a.Catalog.RefOf(c).Key;
                c.Shape ??= new Shape();
                if (c.Shape.Coordinates == null || c.Shape.Coordinates.Length == 0) c.Shape = new Shape();
                c.Roles = roles.Select(r => new ItemRole { Name = r, Count = 1 }).ToList();
            });
            Recipe(new CultRecordRef<ItemData>(key), "fabrication", 900, workforce, lore, Array.Empty<string>());
            keys.Add(key);
        }
        return keys.ToArray();
    }

    // ---- 5. Tune Workforce on the 14 H-wage raw links ----

    private void TuneRawWorkforces()
    {
        var tunings = new (string Name, int Workforce)[]
        {
            ("Orthoclase", 1),
            ("Regolith", 2),
            ("Sylvite", 2),
            ("Troilite", 4),
            ("Anorthite", 6),
            ("Brannerite", 18),
            ("Uraninite", 24),
            ("Wolframite", 24),
            ("Ammonia", 24),
            ("Monazite", 32),
            ("Columbite", 40),
            ("Sperrylite", 60),
            ("Native Gold", 50),
            ("Isoferroplatinum", 90),
        };

        foreach (var (name, workforce) in tunings)
        {
            var item = _a.Catalog.GetAll<SimpleCommodityData>().SingleOrDefault(i => i.Name == name)
                ?? throw new InvalidOperationException($"Expected one SimpleCommodityData named '{name}'.");
            var recipeKey = RecipeData.KeyOf(_a.Catalog.RefOf(item).Key);
            var recipe = _a.Catalog.Get<RecipeData>(recipeKey)
                ?? throw new InvalidOperationException($"Expected raw recipe for '{name}'.");
            if (recipe.Workforce != workforce)
            {
                recipe.Workforce = workforce;
                _a.Put(recipe, recipeKey);
            }
        }
    }

    // ---- 6. Author outside-market:core-worlds buying all 10 Consumer Goods + Support Strut ----

    private void AuthorCoreWorldsMarket(CultRecordKey[] consumerKeys)
    {
        var prices = EconomyBalance.Prices(_a.Catalog, out var unsettled);
        if (unsettled.Count > 0)
            throw new InvalidOperationException(EconomyBalance.Unsettled(_a.Catalog, unsettled));

        var marketKeys = consumerKeys.Append(SupportStrutKey).ToArray();
        var marketKey = OutsideMarketData.KeyOf("core-worlds");
        var wanted = new OutsideMarketData
        {
            Name = "Core Worlds",
            Rows = marketKeys.Select(k => new OutsideMarketRow
            {
                Commodity = new CultRecordRef<ItemData>(k),
                Price = EconomyBalance.Rounded(prices[k.Value]),
                Buys = true,
                Sells = false,
                RatePerHour = 10f,
            }).ToList()
        };

        var held = _a.Catalog.Get<OutsideMarketData>(marketKey);
        var same = held != null && held.Name == wanted.Name && held.Rows != null && held.Rows.Count == wanted.Rows.Count
            && held.Rows.Zip(wanted.Rows, (a, b) =>
                a != null && a.Commodity.Key.Equals(b.Commodity.Key) && a.Price == b.Price &&
                a.Buys == b.Buys && a.Sells == b.Sells && a.RatePerHour == b.RatePerHour).All(x => x);
        if (!same) _a.Put(wanted, marketKey);
    }

    // ---- Helpers ----

    private void PutDesign(EquippableItemData design)
    {
        var key = DesignKey(design.Name);
        CultRecordRefs.Validate(design);
        _a.Put(design, key);
    }

    private CultRecordRef<ItemData> Commodity(string id)
    {
        var key = CommodityKey(id);
        return _a.Catalog.Get(key) != null
            ? new CultRecordRef<ItemData>(key)
            : throw new InvalidOperationException($"The catalog holds no '{key.Value}'.");
    }

    private CultRecordRef<ItemData> Named(string name)
    {
        var named = _a.Catalog.GetAll<ItemData>().Where(i => i.Name == name).ToArray();
        if (named.Length != 1)
            throw new InvalidOperationException($"{named.Length} items are named '{name}'; expected exactly one.");
        return new CultRecordRef<ItemData>(_a.Catalog.RefOf(named[0]).Key);
    }

    private CultRecordRef<ItemData> ExistingCommodity(CultRecordKey key)
    {
        var item = _a.Catalog.Get<CompoundCommodityData>(key)
            ?? throw new InvalidOperationException($"The catalog holds no CompoundCommodityData '{key.Value}'.");
        if (item.Shape == null || item.Shape.Coordinates == null || item.Shape.Coordinates.Length == 0)
        {
            item.Shape = new Shape();
            _a.Put(item, key);
        }
        return new CultRecordRef<ItemData>(key);
    }

    private CultRecordRef<ItemData> NewComponent(string id, string name, string description, float mass,
        string kind, float cycle, int workforce, string lore, string[] fills,
        params (CultRecordRef<ItemData> Commodity, int Count)[] inputs)
    {
        var key = CommodityKey(id);
        _a.Put(new CompoundCommodityData
        {
            Name = name,
            Description = description,
            Mass = mass,
            MaxStack = 10,
            Price = 1,
            Shape = new Shape(),
            Roles = new List<ItemRole>(),
        }, key);
        var output = new CultRecordRef<ItemData>(key);
        Recipe(output, kind, cycle, workforce, lore, fills, inputs);
        return output;
    }

    private void Bill(string designName, int workforce, string lore, params (string Role, int Count)[] counts)
    {
        CultRecordKey key = default;
        var matched = _a.Catalog.GetAll<CraftedItemData>().Where(i => i.Name == designName).ToArray();
        if (matched.Length != 1)
            throw new InvalidOperationException($"{matched.Length} CraftedItemData records are named '{designName}'; expected exactly one.");
        var item = matched[0];
        key = _a.Catalog.RefOf(item).Key;
        if (counts.Length > 0)
        {
            foreach (var (role, count) in counts)
                (item.Roles.SingleOrDefault(r => r.Name == role)
                    ?? throw new InvalidOperationException($"'{designName}' declares no role '{role}'.")).Count = count;
            _a.Put(item, key);
        }
        var cycle = item is HullData ? 3600f : item is ConsumableItemData ? 600f : 1800f;
        Recipe(new CultRecordRef<ItemData>(key), "fabrication", cycle, workforce, lore, Array.Empty<string>());
    }

    private void Recipe(CultRecordRef<ItemData> output, string kind, float cycle, int workforce, string lore,
        string[] fills, params (CultRecordRef<ItemData> Commodity, int Count)[] inputs)
    {
        _a.Put(new RecipeData
        {
            Output = output,
            OutputCount = 1,
            Inputs = inputs.Select(i => new CommodityCount { Commodity = i.Commodity, Count = i.Count }).ToList(),
            RoleInputs = new List<ItemRole>(),
            Cycle = cycle,
            Workforce = workforce,
            Upkeep = new List<CommodityCount>(),
            StationKind = new CultRecordRef<StationKindData>(StationKindData.KeyOf(kind)),
            Facility = Facilities.Of(_a.Catalog, kind),
            LoreHook = lore,
            Fills = fills.ToList(),
        }, RecipeData.KeyOf(output.Key));
    }

    private static Shape Rect(int width, int height)
    {
        var shape = new Shape(width, height);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private static List<ItemRole> Roles(params (string Name, int Count)[] roles) =>
        roles.Select(r => new ItemRole { Name = r.Name, Count = r.Count }).ToList();

    private static PerformanceStat Flat(float value) => new()
    {
        Min = value,
        Max = value,
        Terms = new List<StatTerm> { new StatTerm { Source = StatSource.Heat, Exponent = 1f } }
    };

    private static PerformanceStat FlatNoTerms(float value) => new()
    {
        Min = value,
        Max = value,
        Terms = new List<StatTerm>()
    };

    private static PerformanceStat Ranged(float min, float max, string role, float exp,
        float heat = 0f, float dur = 0f, float power = 0f)
    {
        var terms = new List<StatTerm>();
        if (heat > 0f) terms.Add(new StatTerm { Source = StatSource.Heat, Exponent = heat });
        if (dur > 0f) terms.Add(new StatTerm { Source = StatSource.Durability, Exponent = dur });
        terms.Add(new StatTerm { Source = StatSource.Quality, Exponent = exp, Role = role });
        if (power > 0f) terms.Add(new StatTerm { Source = StatSource.PowerSupply, Exponent = power });
        return new PerformanceStat { Min = min, Max = max, Terms = terms };
    }

    private static PerformanceStat RangedNoHeat(float min, float max, string role, float exp,
        float heat = 0f, float dur = 0f, float power = 0f) =>
        Ranged(min, max, role, exp, heat, dur, power);
}
