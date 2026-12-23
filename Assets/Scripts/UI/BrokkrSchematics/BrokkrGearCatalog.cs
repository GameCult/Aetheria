using System;
using System.Collections.Generic;

namespace Aetheria.BrokkrSchematics
{
    public enum BrokkrCoreType
    {
        None = 0,
        ReactorRing,
        HexEmitter,
        TurbineRotor,
        CrosshairCpu,
        CapacitorStack,
        CoilBank,
        SerpentineHeat,
        SiloCluster,
        RotaryBreech,
    }

    public enum BrokkrHeadOrNozzleType
    {
        None = 0,
        TwinRail,
        SniperRail,
        RotaryCannon,
        SiegeTwin,
        QuadFlak,
        LaserLance,
        PlasmaHood,
        CrescentDish,
        RadarBar,
        ForkedScanner,
        DipoleCross,
        MiningShears,
        IonBell,
        TwinVernier,
        TripleCluster,
        HeavyBell,
        Aerospike,
        IonBellUp,
        TwinVernierUp,
    }

    public enum BrokkrLateralType
    {
        None = 0,
        UConduits,
        RadiatorFins,
        TaperFins,
        FuelDrums,
        CoilRibs,
        LouverBays,
        HydraulicStruts,
        RadialHorns,
        AmmoDrum,
        ArmorCheeks,
    }

    public readonly struct BrokkrGearRecipe
    {
        public readonly BrokkrChassisTopology Chassis;
        public readonly BrokkrCoreType Core;
        public readonly BrokkrHeadOrNozzleType HeadOrNozzle;
        public readonly BrokkrLateralType[] Laterals;
        public readonly BrokkrEra Era;
        public readonly bool IsDirectionalThruster;
        public readonly bool IsRadiator;
        public readonly int Seed;

        public BrokkrGearRecipe(
            BrokkrChassisTopology chassis,
            BrokkrCoreType core,
            BrokkrHeadOrNozzleType headOrNozzle,
            BrokkrLateralType[] laterals,
            BrokkrEra era = BrokkrEra.CorporateModular,
            bool isDirectionalThruster = false,
            bool isRadiator = false,
            int seed = 0)
        {
            Chassis = chassis;
            Core = core;
            HeadOrNozzle = headOrNozzle;
            Laterals = laterals ?? Array.Empty<BrokkrLateralType>();
            Era = era;
            IsDirectionalThruster = isDirectionalThruster;
            IsRadiator = isRadiator;
            Seed = seed;
        }
    }

    /// <summary>
    /// Parametric Brokkr gear composer ported from <c>brokkr_kit.py</c>, mapping Aetheria
    /// <see cref="HardpointType"/>, <see cref="WeaponType"/>, and <see cref="BehaviorData"/> specializations
    /// with WxH footprint scaling, 90/270 dimension swap, and exact <see cref="ItemRotation"/> thruster exhaust framing.
    /// </summary>
    public static class BrokkrGearCatalog
    {
        public static BrokkrDrawing Build(EquippableItemData data, ItemRotation rotation = ItemRotation.None)
        {
            if (data == null)
                return Build(HardpointType.Tool, 1, 1, rotation);

            int wCells = Math.Max(1, data.Shape?.Width ?? 1);
            int hCells = Math.Max(1, data.Shape?.Height ?? 1);
            var recipe = ResolveRecipe(data);
            var drawing = ComposeCustom(
                recipe.Chassis,
                recipe.Core,
                recipe.HeadOrNozzle,
                recipe.Laterals,
                wCells,
                hCells,
                recipe.Era,
                recipe.Seed,
                recipe.IsRadiator);
            return ApplyRotation(drawing, rotation, recipe.IsDirectionalThruster);
        }

        public static BrokkrDrawing Build(
            HardpointType hardpointType,
            int wCells = 1,
            int hCells = 1,
            ItemRotation rotation = ItemRotation.None)
        {
            var recipe = ResolveRecipe(hardpointType);
            var drawing = ComposeCustom(
                recipe.Chassis,
                recipe.Core,
                recipe.HeadOrNozzle,
                recipe.Laterals,
                Math.Max(1, wCells),
                Math.Max(1, hCells),
                recipe.Era,
                recipe.Seed,
                recipe.IsRadiator);
            return ApplyRotation(drawing, rotation, recipe.IsDirectionalThruster);
        }

        public static BrokkrDrawing Build(
            WeaponType weaponType,
            int wCells = 1,
            int hCells = 1,
            ItemRotation rotation = ItemRotation.None,
            WeaponCaliber caliber = WeaponCaliber.Medium,
            WeaponRange range = WeaponRange.Medium)
        {
            var recipe = ResolveWeaponRecipe(weaponType, caliber, range, seed: 0);
            var drawing = ComposeCustom(
                recipe.Chassis,
                recipe.Core,
                recipe.HeadOrNozzle,
                recipe.Laterals,
                Math.Max(1, wCells),
                Math.Max(1, hCells),
                recipe.Era,
                recipe.Seed,
                isRadiator: false);
            return ApplyRotation(drawing, rotation, isDirectionalThruster: false);
        }

        public static BrokkrDrawing ApplyRotation(BrokkrDrawing drawing, ItemRotation rotation, bool isDirectionalThruster)
        {
            if (isDirectionalThruster)
            {
                // Canonical thruster nozzle points DOWN (+Y_thing), matching sim exhaust -Y (ItemRotation.Reversed).
                return rotation switch
                {
                    ItemRotation.Reversed => drawing,
                    ItemRotation.None => drawing.Flip180(),
                    ItemRotation.Clockwise => drawing.Rotate90CCW(),       // nozzle -> +X_thing (RIGHT)
                    ItemRotation.CounterClockwise => drawing.Rotate90CW(), // nozzle -> -X_thing (LEFT)
                    _ => drawing,
                };
            }

            // Canonical non-thruster business end points UP (-Y_thing), matching sim +Y (ItemRotation.None).
            return rotation switch
            {
                ItemRotation.None => drawing,
                ItemRotation.Clockwise => drawing.Rotate90CW(),
                ItemRotation.Reversed => drawing.Flip180(),
                ItemRotation.CounterClockwise => drawing.Rotate90CCW(),
                _ => drawing,
            };
        }

        public static BrokkrGearRecipe ResolveRecipe(EquippableItemData data)
        {
            if (data == null)
                return ResolveRecipe(HardpointType.Tool);

            int seed = ComputeStableSeed(data.Name);
            if (data is WeaponItemData w)
                return ResolveWeaponRecipe(w.WeaponType, w.WeaponCaliber, w.WeaponRange, seed);

            if (data.Behaviors != null)
            {
                for (int i = 0; i < data.Behaviors.Count; i++)
                {
                    switch (data.Behaviors[i])
                    {
                        case RadiatorData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.TwinSpineLadder,
                                BrokkrCoreType.SerpentineHeat,
                                BrokkrHeadOrNozzleType.None,
                                new[] { BrokkrLateralType.RadiatorFins },
                                BrokkrEra.CorporateModular,
                                isDirectionalThruster: false,
                                isRadiator: true,
                                seed: seed);
                        case ThrusterData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.ChevronProw,
                                BrokkrCoreType.TurbineRotor,
                                (data.Shape?.Width ?? 1) > 1 ? BrokkrHeadOrNozzleType.TwinVernier : BrokkrHeadOrNozzleType.IonBell,
                                new[] { BrokkrLateralType.FuelDrums, BrokkrLateralType.HydraulicStruts },
                                BrokkrEra.CorporateModular,
                                isDirectionalThruster: true,
                                isRadiator: false,
                                seed: seed);
                        case ReactorData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.CircularRing,
                                BrokkrCoreType.ReactorRing,
                                BrokkrHeadOrNozzleType.None,
                                new[] { BrokkrLateralType.UConduits, BrokkrLateralType.CoilRibs },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case ShieldData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.CircularRing,
                                BrokkrCoreType.HexEmitter,
                                BrokkrHeadOrNozzleType.None,
                                new[] { BrokkrLateralType.RadialHorns },
                                BrokkrEra.LateExotic,
                                seed: seed);
                        case SensorData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.YFrame,
                                BrokkrCoreType.CrosshairCpu,
                                BrokkrHeadOrNozzleType.CrescentDish,
                                new[] { BrokkrLateralType.UConduits },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case ScannerData:
                        case ResourceScannerData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.YFrame,
                                BrokkrCoreType.CrosshairCpu,
                                BrokkrHeadOrNozzleType.RadarBar,
                                new[] { BrokkrLateralType.CoilRibs },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case ListenerData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.YFrame,
                                BrokkrCoreType.HexEmitter,
                                BrokkrHeadOrNozzleType.ForkedScanner,
                                new[] { BrokkrLateralType.UConduits },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case CapacitorData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.HFrame,
                                BrokkrCoreType.CapacitorStack,
                                BrokkrHeadOrNozzleType.None,
                                new[] { BrokkrLateralType.CoilRibs },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case HeatStorageData:
                        case VapourDumpData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.HFrame,
                                BrokkrCoreType.SerpentineHeat,
                                BrokkrHeadOrNozzleType.None,
                                new[] { BrokkrLateralType.LouverBays },
                                BrokkrEra.EarlyIndustrial,
                                seed: seed);
                        case CockpitData:
                        case TargetingSystemData:
                        case TurretControllerData:
                        case LaunchSuppressorData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.DiamondStealth,
                                BrokkrCoreType.CrosshairCpu,
                                BrokkrHeadOrNozzleType.ForkedScanner,
                                new[] { BrokkrLateralType.ArmorCheeks },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case VelocityConversionData:
                        case VelocityLimitData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.Hourglass,
                                BrokkrCoreType.CoilBank,
                                BrokkrHeadOrNozzleType.None,
                                new[] { BrokkrLateralType.RadialHorns },
                                BrokkrEra.LateExotic,
                                seed: seed);
                        case PickupData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.BoomGantry,
                                BrokkrCoreType.CoilBank,
                                BrokkrHeadOrNozzleType.MiningShears,
                                new[] { BrokkrLateralType.HydraulicStruts },
                                BrokkrEra.EarlyIndustrial,
                                seed: seed);
                        case ReflectorData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.ChamferedArmor,
                                BrokkrCoreType.HexEmitter,
                                BrokkrHeadOrNozzleType.None,
                                new[] { BrokkrLateralType.ArmorCheeks },
                                BrokkrEra.LateExotic,
                                seed: seed);
                        case FacilityData:
                        case HabitationData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.OpenTruss,
                                BrokkrCoreType.TurbineRotor,
                                BrokkrHeadOrNozzleType.None,
                                new[] { BrokkrLateralType.LouverBays },
                                BrokkrEra.EarlyIndustrial,
                                seed: seed);
                    }
                }
            }

            if (data is CargoBayData)
            {
                return new BrokkrGearRecipe(
                    BrokkrChassisTopology.OpenTruss,
                    BrokkrCoreType.None,
                    BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.ArmorCheeks },
                    BrokkrEra.EarlyIndustrial,
                    seed: seed);
            }

            return ResolveRecipe(data.HardpointType, seed);
        }

        public static BrokkrGearRecipe ResolveRecipe(HardpointType type, int seed = 0)
        {
            return type switch
            {
                HardpointType.Tool => new BrokkrGearRecipe(
                    BrokkrChassisTopology.BoomGantry, BrokkrCoreType.None, BrokkrHeadOrNozzleType.MiningShears,
                    new[] { BrokkrLateralType.HydraulicStruts }, BrokkrEra.EarlyIndustrial, seed: seed),
                HardpointType.Thermal => new BrokkrGearRecipe(
                    BrokkrChassisTopology.HFrame, BrokkrCoreType.SerpentineHeat, BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.LouverBays }, BrokkrEra.EarlyIndustrial, seed: seed),
                HardpointType.Thruster => new BrokkrGearRecipe(
                    BrokkrChassisTopology.ChevronProw, BrokkrCoreType.TurbineRotor, BrokkrHeadOrNozzleType.IonBell,
                    new[] { BrokkrLateralType.FuelDrums, BrokkrLateralType.HydraulicStruts }, BrokkrEra.CorporateModular,
                    isDirectionalThruster: true, seed: seed),
                HardpointType.WarpDrive => new BrokkrGearRecipe(
                    BrokkrChassisTopology.Hourglass, BrokkrCoreType.CoilBank, BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.RadialHorns }, BrokkrEra.LateExotic, seed: seed),
                HardpointType.Reactor => new BrokkrGearRecipe(
                    BrokkrChassisTopology.CircularRing, BrokkrCoreType.ReactorRing, BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.UConduits, BrokkrLateralType.CoilRibs }, BrokkrEra.CorporateModular, seed: seed),
                HardpointType.Radiator => new BrokkrGearRecipe(
                    BrokkrChassisTopology.TwinSpineLadder, BrokkrCoreType.SerpentineHeat, BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.RadiatorFins }, BrokkrEra.CorporateModular,
                    isDirectionalThruster: false, isRadiator: true, seed: seed),
                HardpointType.Shield => new BrokkrGearRecipe(
                    BrokkrChassisTopology.CircularRing, BrokkrCoreType.HexEmitter, BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.RadialHorns }, BrokkrEra.LateExotic, seed: seed),
                HardpointType.Sensors => new BrokkrGearRecipe(
                    BrokkrChassisTopology.YFrame, BrokkrCoreType.CrosshairCpu, BrokkrHeadOrNozzleType.CrescentDish,
                    new[] { BrokkrLateralType.UConduits }, BrokkrEra.CorporateModular, seed: seed),
                HardpointType.Energy => new BrokkrGearRecipe(
                    BrokkrChassisTopology.HFrame, BrokkrCoreType.CapacitorStack, BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.CoilRibs }, BrokkrEra.CorporateModular, seed: seed),
                HardpointType.Ballistic => new BrokkrGearRecipe(
                    BrokkrChassisTopology.HFrame, BrokkrCoreType.RotaryBreech, BrokkrHeadOrNozzleType.RotaryCannon,
                    new[] { BrokkrLateralType.AmmoDrum }, BrokkrEra.EarlyIndustrial, seed: seed),
                HardpointType.Launcher => new BrokkrGearRecipe(
                    BrokkrChassisTopology.ChamferedArmor, BrokkrCoreType.SiloCluster, BrokkrHeadOrNozzleType.QuadFlak,
                    new[] { BrokkrLateralType.AmmoDrum }, BrokkrEra.EarlyIndustrial, seed: seed),
                HardpointType.ControlModule => new BrokkrGearRecipe(
                    BrokkrChassisTopology.DiamondStealth, BrokkrCoreType.CrosshairCpu, BrokkrHeadOrNozzleType.ForkedScanner,
                    new[] { BrokkrLateralType.ArmorCheeks }, BrokkrEra.CorporateModular, seed: seed),
                HardpointType.Facility => new BrokkrGearRecipe(
                    BrokkrChassisTopology.OpenTruss, BrokkrCoreType.TurbineRotor, BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.LouverBays }, BrokkrEra.EarlyIndustrial, seed: seed),
                _ => new BrokkrGearRecipe(
                    BrokkrChassisTopology.ChamferedArmor, BrokkrCoreType.None, BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.ArmorCheeks }, BrokkrEra.EarlyIndustrial, seed: seed),
            };
        }

        public static BrokkrGearRecipe ResolveWeaponRecipe(
            WeaponType weaponType,
            WeaponCaliber caliber = WeaponCaliber.Medium,
            WeaponRange range = WeaponRange.Medium,
            int seed = 0)
        {
            return weaponType switch
            {
                WeaponType.ElectromagneticallyPropelled => new BrokkrGearRecipe(
                    BrokkrChassisTopology.TwinSpineLadder,
                    BrokkrCoreType.CapacitorStack,
                    range == WeaponRange.Long ? BrokkrHeadOrNozzleType.SniperRail : BrokkrHeadOrNozzleType.TwinRail,
                    new[] { BrokkrLateralType.CoilRibs },
                    BrokkrEra.CorporateModular, seed: seed),
                WeaponType.ExplosivelyPropelled => new BrokkrGearRecipe(
                    BrokkrChassisTopology.HFrame,
                    BrokkrCoreType.RotaryBreech,
                    caliber >= WeaponCaliber.Large ? BrokkrHeadOrNozzleType.SiegeTwin : BrokkrHeadOrNozzleType.RotaryCannon,
                    new[] { BrokkrLateralType.AmmoDrum },
                    BrokkrEra.EarlyIndustrial, seed: seed),
                WeaponType.Laser => new BrokkrGearRecipe(
                    BrokkrChassisTopology.DiamondStealth,
                    BrokkrCoreType.HexEmitter,
                    BrokkrHeadOrNozzleType.LaserLance,
                    new[] { BrokkrLateralType.TaperFins },
                    BrokkrEra.LateExotic, seed: seed),
                WeaponType.Electrostatic => new BrokkrGearRecipe(
                    BrokkrChassisTopology.CircularRing,
                    BrokkrCoreType.CoilBank,
                    BrokkrHeadOrNozzleType.DipoleCross,
                    new[] { BrokkrLateralType.UConduits },
                    BrokkrEra.CorporateModular, seed: seed),
                WeaponType.ParticleProjection => new BrokkrGearRecipe(
                    BrokkrChassisTopology.Hourglass,
                    BrokkrCoreType.ReactorRing,
                    BrokkrHeadOrNozzleType.PlasmaHood,
                    new[] { BrokkrLateralType.RadiatorFins },
                    BrokkrEra.LateExotic, seed: seed),
                WeaponType.Missile => new BrokkrGearRecipe(
                    BrokkrChassisTopology.ChamferedArmor,
                    BrokkrCoreType.SiloCluster,
                    BrokkrHeadOrNozzleType.SiegeTwin,
                    new[] { BrokkrLateralType.AmmoDrum },
                    BrokkrEra.EarlyIndustrial, seed: seed),
                WeaponType.MicroMissile => new BrokkrGearRecipe(
                    BrokkrChassisTopology.OpenTruss,
                    BrokkrCoreType.SiloCluster,
                    BrokkrHeadOrNozzleType.QuadFlak,
                    new[] { BrokkrLateralType.LouverBays },
                    BrokkrEra.CorporateModular, seed: seed),
                WeaponType.SplitMissile => new BrokkrGearRecipe(
                    BrokkrChassisTopology.ChevronProw,
                    BrokkrCoreType.SiloCluster,
                    BrokkrHeadOrNozzleType.QuadFlak,
                    new[] { BrokkrLateralType.UConduits },
                    BrokkrEra.LateExotic, seed: seed),
                WeaponType.Mine => new BrokkrGearRecipe(
                    BrokkrChassisTopology.HorseshoeCollar,
                    BrokkrCoreType.SiloCluster,
                    BrokkrHeadOrNozzleType.None,
                    new[] { BrokkrLateralType.ArmorCheeks },
                    BrokkrEra.EarlyIndustrial, seed: seed),
                WeaponType.Jet => new BrokkrGearRecipe(
                    BrokkrChassisTopology.LFrame,
                    BrokkrCoreType.SerpentineHeat,
                    BrokkrHeadOrNozzleType.PlasmaHood,
                    new[] { BrokkrLateralType.FuelDrums },
                    BrokkrEra.CorporateModular, seed: seed),
                _ => ResolveRecipe(HardpointType.Ballistic, seed),
            };
        }

        public static BrokkrDrawing ComposeCustom(
            BrokkrChassisTopology chassis = BrokkrChassisTopology.YFrame,
            BrokkrCoreType core = BrokkrCoreType.ReactorRing,
            BrokkrHeadOrNozzleType headOrNozzle = BrokkrHeadOrNozzleType.TwinRail,
            IReadOnlyList<BrokkrLateralType> laterals = null,
            int wCells = 1,
            int hCells = 1,
            BrokkrEra era = BrokkrEra.CorporateModular,
            int seed = 0,
            bool isRadiator = false)
        {
            wCells = Math.Max(1, wCells);
            hCells = Math.Max(1, hCells);
            var d = new BrokkrDrawing(wCells, hCells, BrokkrPathBuilder.StrokeCells);
            float cx = wCells * 0.5f;
            float cy = hCells * 0.5f;

            bool isDownNozzle = IsDownwardNozzle(headOrNozzle);
            float cyFrame = headOrNozzle == BrokkrHeadOrNozzleType.None
                ? cy
                : (isDownNozzle ? cy - 0.12f : cy + 0.12f);
            float hFrame = headOrNozzle == BrokkrHeadOrNozzleType.None
                ? (float)hCells
                : MathF.Max(0.72f, hCells - 0.24f);

            var sockets = BrokkrPrimitives.ChassisFrame(d, cx, cyFrame, wCells, hFrame, chassis, era, chamfer: 0.095f);

            if (laterals != null)
                DrawLaterals(d, laterals, sockets, wCells, hCells, era, headOrNozzle, isRadiator);
            DrawCore(d, core, sockets, era, seed);
            DrawHeadOrNozzle(d, headOrNozzle, sockets, wCells, hCells, era);

            return d;
        }

        private static bool IsDownwardNozzle(BrokkrHeadOrNozzleType head) =>
            head == BrokkrHeadOrNozzleType.IonBell ||
            head == BrokkrHeadOrNozzleType.TwinVernier ||
            head == BrokkrHeadOrNozzleType.TripleCluster ||
            head == BrokkrHeadOrNozzleType.HeavyBell ||
            head == BrokkrHeadOrNozzleType.Aerospike;

        private static void DrawCore(BrokkrDrawing d, BrokkrCoreType core, in BrokkrChassisSockets sockets, BrokkrEra era, int seed)
        {
            if (core == BrokkrCoreType.None) return;
            float cx = sockets.CoreCx;
            float cy = sockets.CoreCy;
            float r = MathF.Max(0.11f, MathF.Min(0.26f, sockets.CoreR));

            switch (core)
            {
                case BrokkrCoreType.ReactorRing:
                    BrokkrPrimitives.RadialArray(
                        d, cx, cy,
                        count: era == BrokkrEra.LateExotic ? 8 : 6,
                        innerR: r * 0.42f, outerR: r * 1.12f,
                        spokeProfile: era != BrokkrEra.EarlyIndustrial ? BrokkrSpokeProfile.Pylon : BrokkrSpokeProfile.Bar,
                        ringCount: era == BrokkrEra.LateExotic ? 3 : 2);
                    d.AddRing(cx, cy, r * 0.44f);
                    d.AddRing(cx, cy, r * 0.22f, null, BrokkrFillKind.Cutout);
                    break;

                case BrokkrCoreType.HexEmitter:
                    d.AddOctagon(cx, cy, r * 1.08f, cutRatio: 0.5f);
                    d.AddOctagon(cx, cy, r * 0.72f, cutRatio: 0.5f, fillKind: BrokkrFillKind.None);
                    d.AddRing(cx, cy, r * 0.44f, r * 0.22f);
                    if (era == BrokkrEra.LateExotic)
                        BrokkrPrimitives.RadialArray(d, cx, cy, 6, r * 0.70f, r * 1.16f, BrokkrSpokeProfile.Bar, ringCount: 0);
                    break;

                case BrokkrCoreType.TurbineRotor:
                    BrokkrPrimitives.RadialArray(
                        d, cx, cy,
                        count: era == BrokkrEra.LateExotic ? 7 : 6,
                        innerR: r * 0.36f, outerR: r * 1.08f,
                        spokeProfile: BrokkrSpokeProfile.Blade,
                        phaseDeg: (seed & 1) == 0 ? 0f : 15f,
                        ringCount: 2);
                    d.AddRing(cx, cy, r * 0.36f);
                    d.AddRing(cx, cy, r * 0.16f, null, BrokkrFillKind.Cutout);
                    break;

                case BrokkrCoreType.CrosshairCpu:
                    float sz = r * 1.75f;
                    d.AddChamferedRect(cx, cy, sz, sz, sz * 0.16f);
                    d.AddRing(cx, cy, r * 0.68f);
                    d.AddRing(cx, cy, r * 0.42f, null, BrokkrFillKind.Cutout);
                    d.AddRing(cx, cy, r * 0.24f);
                    for (int k = 0; k < 4; k++)
                    {
                        float rad = (-90f + k * 90f) * (MathF.PI / 180f);
                        d.AddLine(cx + MathF.Cos(rad) * (r * 0.24f), cy + MathF.Sin(rad) * (r * 0.24f),
                                  cx + MathF.Cos(rad) * (r * 0.72f), cy + MathF.Sin(rad) * (r * 0.72f));
                    }
                    break;

                case BrokkrCoreType.CapacitorStack:
                    int nCaps = era == BrokkrEra.EarlyIndustrial ? 3 : 2;
                    float capW = r * 1.75f;
                    float capH = MathF.Min(0.072f, r * 0.44f);
                    for (int i = 0; i < nCaps; i++)
                    {
                        float frac = nCaps == 1 ? 0f : (float)i / (nCaps - 1) - 0.5f;
                        float yy = cy + frac * (r * 1.05f);
                        d.AddChamferedRect(cx, yy, capW, capH, MathF.Min(0.014f, capH * 0.28f));
                        for (int s = -1; s <= 1; s += 2)
                            d.AddChamferedRect(cx + s * (capW * 0.30f), yy, 0.024f, capH * 1.18f, 0.004f);
                    }
                    break;

                case BrokkrCoreType.CoilBank:
                    d.AddCoilPack(cx, cy, r * 1.45f, r * 1.65f, era == BrokkrEra.LateExotic ? 6 : 4, vertical: true, chamfer: 0.016f);
                    d.AddChamferedRect(cx, cy, r * 0.42f, r * 1.25f, 0.008f);
                    break;

                case BrokkrCoreType.SerpentineHeat:
                    const int nPasses = 4;
                    float hw = MathF.Min(0.115f, r * 0.78f);
                    float hh = MathF.Min(0.125f, r * 0.78f);
                    var pts = new List<BrokkrPoint>(nPasses * 2);
                    for (int i = 0; i < nPasses; i++)
                    {
                        float yy = cy - hh + 2f * hh * i / (nPasses - 1);
                        if (i % 2 == 0)
                        {
                            pts.Add(new BrokkrPoint(cx - hw, yy));
                            pts.Add(new BrokkrPoint(cx + hw, yy));
                        }
                        else
                        {
                            pts.Add(new BrokkrPoint(cx + hw, yy));
                            pts.Add(new BrokkrPoint(cx - hw, yy));
                        }
                    }
                    BrokkrPrimitives.ConduitRun(d, pts, gauge: 0.024f, cornerRadius: 0.032f, clamps: era == BrokkrEra.EarlyIndustrial ? 2 : 0);
                    break;

                case BrokkrCoreType.SiloCluster:
                    float sr = r * 0.42f;
                    for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        float ox = sx * r * 0.52f, oy = sy * r * 0.44f;
                        d.AddRing(cx + ox, cy + oy, sr);
                        d.AddRing(cx + ox, cy + oy, sr * 0.52f, null, BrokkrFillKind.Cutout);
                    }
                    break;

                case BrokkrCoreType.RotaryBreech:
                    d.AddRing(cx, cy, r * 1.05f);
                    d.AddRing(cx, cy, r * 0.34f);
                    d.AddRing(cx, cy, r * 0.16f, null, BrokkrFillKind.Cutout);
                    for (int i = 0; i < 6; i++)
                    {
                        float ang = (-90f + i * 60f) * (MathF.PI / 180f);
                        d.AddRing(cx + MathF.Cos(ang) * (r * 0.68f), cy + MathF.Sin(ang) * (r * 0.68f), r * 0.21f, null, BrokkrFillKind.Cutout);
                    }
                    break;
            }
        }

        private static void DrawHeadOrNozzle(BrokkrDrawing d, BrokkrHeadOrNozzleType head, in BrokkrChassisSockets sockets, int wCells, int hCells, BrokkrEra era)
        {
            if (head == BrokkrHeadOrNozzleType.None) return;
            float cx = sockets.Cx;
            float yTopMount = sockets.TopY;
            float yBotMount = sockets.BotY;
            int ribs = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.CorporateModular ? 1 : 0);

            const float fwdTip = 0.055f;
            float fwdLen = MathF.Max(0.24f, (yTopMount + 0.05f) - fwdTip);
            float fwdCy = yTopMount + 0.05f - fwdLen * 0.5f;

            switch (head)
            {
                case BrokkrHeadOrNozzleType.TwinRail:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 2, fwdLen, 0.064f, 0.145f, BrokkrMuzzleStyle.Rail, ribs);
                    break;
                case BrokkrHeadOrNozzleType.SniperRail:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 1, fwdLen * 1.05f, 0.056f, 0.09f, BrokkrMuzzleStyle.Rail, ribs);
                    break;
                case BrokkrHeadOrNozzleType.RotaryCannon:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 3, fwdLen, 0.036f, 0.064f, BrokkrMuzzleStyle.Plain, Math.Max(1, ribs));
                    break;
                case BrokkrHeadOrNozzleType.SiegeTwin:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 2, fwdLen, 0.070f, 0.165f, BrokkrMuzzleStyle.Brake, Math.Max(1, ribs));
                    break;
                case BrokkrHeadOrNozzleType.QuadFlak:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 4, fwdLen * 0.94f, 0.042f, 0.088f, BrokkrMuzzleStyle.Brake, 0);
                    break;
                case BrokkrHeadOrNozzleType.LaserLance:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 1, fwdLen * 1.04f, 0.062f, 0.10f, BrokkrMuzzleStyle.Lance, 0);
                    break;
                case BrokkrHeadOrNozzleType.PlasmaHood:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 1, fwdLen * 0.96f, 0.092f, 0.10f, BrokkrMuzzleStyle.Flared, Math.Max(1, ribs));
                    break;
                case BrokkrHeadOrNozzleType.CrescentDish:
                {
                    float dishY = MathF.Max(0.20f, yTopMount - 0.04f);
                    float spanW = MathF.Min(0.72f, 0.50f + (wCells - 1) * 0.45f);
                    d.AddChamferedRect(cx, dishY + 0.04f, 0.11f, 0.11f, 0.015f);
                    d.AddParabolicArcDish(cx, dishY, spanW, 0.19f, 0.056f);
                    for (int s = -1; s <= 1; s += 2)
                        d.AddPropellantDrum(cx + s * (spanW * 0.50f), dishY - 0.05f, 0.078f, 0.18f, 0.026f, 1);
                    break;
                }
                case BrokkrHeadOrNozzleType.RadarBar:
                {
                    float barY = MathF.Max(0.16f, yTopMount - 0.10f);
                    float barW = MathF.Min(0.84f, 0.72f + (wCells - 1) * 0.65f);
                    for (int s = -1; s <= 1; s += 2)
                        BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(cx + s * 0.14f, barY + 0.04f), new BrokkrPoint(cx + s * 0.08f, yTopMount + 0.06f) }, 0.036f, 0.02f);
                    d.AddChamferedRect(cx, barY, barW, 0.125f, 0.028f);
                    d.AddChamferedRect(cx, barY, barW * 0.36f, 0.105f, 0.012f);
                    for (int s = -1; s <= 1; s += 2)
                    {
                        foreach (float frac in new[] { 0.26f, 0.38f })
                        {
                            float xx = cx + s * (barW * frac);
                            d.AddLine(xx, barY - 0.045f, xx, barY + 0.045f);
                        }
                    }
                    break;
                }
                case BrokkrHeadOrNozzleType.ForkedScanner:
                {
                    const float forkW = 0.32f, prongW = 0.088f;
                    float forkH = MathF.Max(0.24f, yTopMount - 0.05f);
                    float hw = forkW * 0.5f;
                    float iw = MathF.Max(0.04f, hw - prongW);
                    float yt = yTopMount + 0.03f - forkH;
                    float yw = yTopMount - forkH * 0.25f;
                    d.AddPoly(new[]
                    {
                        new BrokkrPoint(cx - hw, yTopMount + 0.02f), new BrokkrPoint(cx - hw, yt + 0.025f),
                        new BrokkrPoint(cx - hw + 0.025f, yt), new BrokkrPoint(cx - iw, yt),
                        new BrokkrPoint(cx - iw, yw), new BrokkrPoint(cx + iw, yw),
                        new BrokkrPoint(cx + iw, yt), new BrokkrPoint(cx + hw - 0.025f, yt),
                        new BrokkrPoint(cx + hw, yt + 0.025f), new BrokkrPoint(cx + hw, yTopMount + 0.02f),
                    }, closed: true);
                    for (int s = -1; s <= 1; s += 2)
                    {
                        float px = cx + s * (iw + prongW * 0.5f);
                        d.AddLine(px, yt + 0.025f, px, yw + 0.02f);
                    }
                    break;
                }
                case BrokkrHeadOrNozzleType.DipoleCross:
                {
                    float dy = MathF.Max(0.22f, yTopMount - 0.04f);
                    float armW = MathF.Min(0.68f, 0.52f + (wCells - 1) * 0.4f);
                    d.AddChamferedRect(cx, dy, 0.068f, 0.34f, 0.014f);
                    d.AddChamferedRect(cx, dy, armW, 0.068f, 0.014f);
                    d.AddRing(cx, dy, 0.062f);
                    d.AddRing(cx, dy, 0.028f, null, BrokkrFillKind.Cutout);
                    break;
                }
                case BrokkrHeadOrNozzleType.MiningShears:
                {
                    float jawY = MathF.Max(0.18f, yTopMount - 0.02f);
                    for (int s = -1; s <= 1; s += 2)
                    {
                        d.AddPoly(new[]
                        {
                            new BrokkrPoint(cx + s * 0.04f, jawY + 0.08f),
                            new BrokkrPoint(cx + s * 0.12f, jawY - 0.06f),
                            new BrokkrPoint(cx + s * 0.07f, jawY - 0.18f),
                            new BrokkrPoint(cx + s * 0.18f, jawY - 0.19f),
                            new BrokkrPoint(cx + s * 0.21f, jawY - 0.02f),
                            new BrokkrPoint(cx + s * 0.10f, jawY + 0.10f),
                        }, closed: true);
                        d.AddRing(cx + s * 0.07f, jawY + 0.05f, 0.022f, null, BrokkrFillKind.Cutout);
                    }
                    break;
                }
                case BrokkrHeadOrNozzleType.IonBell:
                case BrokkrHeadOrNozzleType.IonBellUp:
                {
                    bool flip = head == BrokkrHeadOrNozzleType.IonBellUp;
                    const float nh = 0.23f;
                    float ncY = flip ? (yTopMount + 0.02f - nh * 0.5f) : (yBotMount - 0.02f + nh * 0.5f);
                    BrokkrPrimitives.NozzleCluster(d, cx, ncY, 1, 0.22f, nh, 0.52f, 2, 0.24f, flip);
                    break;
                }
                case BrokkrHeadOrNozzleType.TwinVernier:
                case BrokkrHeadOrNozzleType.TwinVernierUp:
                {
                    bool flip = head == BrokkrHeadOrNozzleType.TwinVernierUp;
                    const float nh = 0.21f;
                    float ncY = flip ? (yTopMount + 0.02f - nh * 0.5f) : (yBotMount - 0.02f + nh * 0.5f);
                    BrokkrPrimitives.NozzleCluster(d, cx, ncY, 2, 0.16f, nh, 0.48f, 2, 0.24f, flip);
                    break;
                }
                case BrokkrHeadOrNozzleType.TripleCluster:
                    BrokkrPrimitives.NozzleCluster(d, cx, yBotMount - 0.02f + 0.105f, 3, 0.145f, 0.21f, 0.48f, 2, 0.21f, false);
                    break;
                case BrokkrHeadOrNozzleType.HeavyBell:
                    BrokkrPrimitives.NozzleCluster(d, cx, yBotMount - 0.02f + 0.135f, 1, 0.34f, 0.27f, 0.56f, 4, 0.24f, false);
                    break;
                case BrokkrHeadOrNozzleType.Aerospike:
                {
                    float ay0 = yBotMount - 0.02f;
                    float ay1 = MathF.Min(hCells - 0.05f, ay0 + 0.24f);
                    d.AddTrapezoid(cx, ay0, ay1, 0.34f, 0.52f, 0.01f, 0.012f);
                    d.AddChamferedRect(cx, 0.5f * (ay0 + ay1), 0.036f, (ay1 - ay0) * 0.80f, 0.006f);
                    for (int s = -1; s <= 1; s += 2)
                        d.AddLouverVentBank(cx + s * 0.095f, 0.5f * (ay0 + ay1), 0.11f, (ay1 - ay0) * 0.55f, 3, 0.015f);
                    break;
                }
            }
        }

        private static void DrawLaterals(
            BrokkrDrawing d,
            IReadOnlyList<BrokkrLateralType> laterals,
            in BrokkrChassisSockets sockets,
            int wCells,
            int hCells,
            BrokkrEra era,
            BrokkrHeadOrNozzleType headOrNozzle,
            bool isRadiator)
        {
            float cx = sockets.Cx;
            float cy = sockets.MountY;
            float lx = MathF.Max(0.14f, sockets.LeftX);
            float rx = MathF.Min(wCells - 0.14f, sockets.RightX);
            float bh = sockets.BodyH;
            var finGroup = isRadiator ? BrokkrThermalGroup.RadiatorFin : BrokkrThermalGroup.Internal;

            for (int i = 0; i < laterals.Count; i++)
            {
                switch (laterals[i])
                {
                    case BrokkrLateralType.UConduits:
                    {
                        const float reach = 0.075f;
                        for (int si = 0; si < 2; si++)
                        {
                            float s = si == 0 ? -1f : 1f;
                            float mx = si == 0 ? lx : rx;
                            float ax = MathF.Max(0.08f, MathF.Min(wCells - 0.08f, mx + s * reach));
                            BrokkrPrimitives.ConduitRun(d, new[]
                            {
                                new BrokkrPoint(mx - s * 0.02f, cy - bh * 0.24f),
                                new BrokkrPoint(ax, cy - bh * 0.24f),
                                new BrokkrPoint(ax, cy + bh * 0.24f),
                                new BrokkrPoint(mx - s * 0.02f, cy + bh * 0.24f),
                            }, 0.026f, 0.035f, era == BrokkrEra.EarlyIndustrial ? 2 : 0);
                        }
                        break;
                    }
                    case BrokkrLateralType.RadiatorFins:
                    {
                        float gap = MathF.Min(wCells - 0.24f, MathF.Max(0.24f, rx - lx - 0.06f));
                        float maxFin = MathF.Max(0.06f, (wCells - gap - 0.12f) * 0.5f);
                        float finLen = MathF.Min(0.16f, maxFin);
                        int finCount = Math.Max(5, 5 + (hCells - 1) * 3);
                        BrokkrPrimitives.FinArray(d, cx, cy, count: finCount, pitch: 0.066f, length: finLen,
                            contour: BrokkrFinContour.Wing, thickness: 0.025f, bilateral: true, spineGap: gap, finGroup: finGroup);
                        break;
                    }
                    case BrokkrLateralType.TaperFins:
                    {
                        float gap = MathF.Min(wCells - 0.24f, MathF.Max(0.24f, rx - lx - 0.06f));
                        float maxFin = MathF.Max(0.06f, (wCells - gap - 0.12f) * 0.5f);
                        float finLen = MathF.Min(0.16f, maxFin);
                        BrokkrPrimitives.FinArray(d, cx, cy, count: 6, pitch: 0.058f, length: finLen,
                            contour: BrokkrFinContour.Taper, thickness: 0.023f, bilateral: true, spineGap: gap, finGroup: finGroup);
                        break;
                    }
                    case BrokkrLateralType.FuelDrums:
                    {
                        float dx = MathF.Min(wCells * 0.5f - 0.13f, MathF.Max(0.22f, (rx - cx) + 0.05f));
                        for (int s = -1; s <= 1; s += 2)
                        {
                            float tx = cx + s * dx;
                            BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(tx, cy - 0.15f), new BrokkrPoint(tx, cy - 0.22f), new BrokkrPoint(cx + s * 0.08f, cy - 0.22f) }, 0.022f, 0.025f);
                            BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(tx, cy + 0.15f), new BrokkrPoint(tx, cy + 0.22f), new BrokkrPoint(cx + s * 0.08f, cy + 0.22f) }, 0.022f, 0.025f);
                            d.AddPropellantDrum(tx, cy, 0.115f, 0.26f, 0.036f, 1);
                        }
                        break;
                    }
                    case BrokkrLateralType.CoilRibs:
                    {
                        float dx = MathF.Min(wCells * 0.5f - 0.10f, MathF.Max(0.22f, (rx - cx) + 0.03f));
                        for (int s = -1; s <= 1; s += 2)
                            d.AddCoilPack(cx + s * dx, cy, 0.088f, MathF.Min(0.26f, bh * 0.56f), 5, vertical: true, chamfer: 0.012f);
                        break;
                    }
                    case BrokkrLateralType.LouverBays:
                    {
                        float dx = MathF.Min(wCells * 0.5f - 0.11f, MathF.Max(0.20f, (rx - cx) + 0.02f));
                        for (int s = -1; s <= 1; s += 2)
                        {
                            d.AddChamferedRect(cx + s * dx, cy, 0.11f, MathF.Min(0.28f, bh * 0.58f), 0.016f);
                            d.AddLouverVentBank(cx + s * dx, cy, 0.072f, MathF.Min(0.20f, bh * 0.42f), 3, 0.016f);
                        }
                        break;
                    }
                    case BrokkrLateralType.HydraulicStruts:
                    {
                        float yTgt = IsDownwardNozzle(headOrNozzle)
                            ? MathF.Min(hCells - 0.10f, sockets.BotY + 0.09f)
                            : MathF.Max(0.12f, sockets.TopY - 0.10f);
                        float ySrc = IsDownwardNozzle(headOrNozzle) ? cy - 0.05f : cy + 0.05f;
                        for (int si = 0; si < 2; si++)
                        {
                            float s = si == 0 ? -1f : 1f;
                            float mx = si == 0 ? lx : rx;
                            BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(mx, ySrc), new BrokkrPoint(cx + s * 0.09f, yTgt) }, 0.028f, 0.04f, clamps: 1);
                        }
                        break;
                    }
                    case BrokkrLateralType.RadialHorns:
                        BrokkrPrimitives.RadialArray(
                            d, cx, sockets.CoreCy, 4,
                            MathF.Max(0.20f, sockets.CoreR * 1.15f),
                            MathF.Min(0.42f, sockets.CoreR * 1.85f),
                            BrokkrSpokeProfile.Horn, 45f, ringCount: 0);
                        break;
                    case BrokkrLateralType.AmmoDrum:
                    {
                        float tx = MathF.Min(wCells - 0.11f, rx + 0.065f);
                        float bx = MathF.Max(0.11f, lx - 0.065f);
                        d.AddChamferedRect(tx, cy, 0.115f, 0.18f, 0.024f);
                        d.AddLine(tx - 0.025f, cy - 0.075f, tx - 0.025f, cy + 0.075f);
                        d.AddLine(tx + 0.025f, cy - 0.075f, tx + 0.025f, cy + 0.075f);
                        BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(bx, cy - 0.10f), new BrokkrPoint(bx - 0.025f, cy), new BrokkrPoint(bx, cy + 0.10f) }, 0.040f, 0.02f, clamps: 3);
                        break;
                    }
                    case BrokkrLateralType.ArmorCheeks:
                        for (int si = 0; si < 2; si++)
                        {
                            float s = si == 0 ? -1f : 1f;
                            float mx = si == 0 ? lx : rx;
                            float px = MathF.Max(0.09f, MathF.Min(wCells - 0.09f, mx + s * 0.02f));
                            d.AddRivetedHatchPanel(px, cy, 0.095f, MathF.Min(0.30f, bh * 0.62f), 0.018f, 0.008f, 0.022f);
                        }
                        break;
                }
            }
        }

        private static int ComputeStableSeed(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            unchecked
            {
                int h = 23;
                for (int i = 0; i < name.Length; i++)
                    h = h * 31 + name[i];
                return h;
            }
        }
    }
}
