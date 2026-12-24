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
        public readonly int BrandVariant;

        public BrokkrGearRecipe(
            BrokkrChassisTopology chassis,
            BrokkrCoreType core,
            BrokkrHeadOrNozzleType headOrNozzle,
            BrokkrLateralType[] laterals,
            BrokkrEra era = BrokkrEra.CorporateModular,
            bool isDirectionalThruster = false,
            bool isRadiator = false,
            int seed = 0,
            int brandVariant = -1)
        {
            Chassis = chassis;
            Core = core;
            HeadOrNozzle = headOrNozzle;
            Laterals = laterals ?? Array.Empty<BrokkrLateralType>();
            Era = era;
            IsDirectionalThruster = isDirectionalThruster;
            IsRadiator = isRadiator;
            Seed = seed;
            BrandVariant = brandVariant;
        }
    }

    /// <summary>
    /// Parametric Brokkr gear composer ported from <c>brokkr_kit.py</c>, mapping Aetheria
    /// <see cref="HardpointType"/>, <see cref="WeaponType"/>, and <see cref="BehaviorData"/> specializations
    /// with WxH footprint scaling, 90/270 dimension swap, and exact <see cref="ItemRotation"/> thruster exhaust framing.
    /// </summary>
    public static class BrokkrGearCatalog
    {
        public static BrokkrDrawing Build(EquippableItemData data, ItemRotation rotation = ItemRotation.None) =>
            BuildInternal(data, rotation, eraOverride: null, manufacturer: null);

        public static BrokkrDrawing Build(EquippableItemData data, ItemRotation rotation, string manufacturer) =>
            BuildInternal(data, rotation, eraOverride: null, manufacturer: manufacturer);

        public static BrokkrDrawing Build(EquippableItemData data, ItemRotation rotation, BrokkrEra era) =>
            BuildInternal(data, rotation, eraOverride: era, manufacturer: null);

        private static BrokkrDrawing BuildInternal(
            EquippableItemData data,
            ItemRotation rotation,
            BrokkrEra? eraOverride,
            string manufacturer)
        {
            if (data == null && !eraOverride.HasValue && string.IsNullOrWhiteSpace(manufacturer))
                return Build(HardpointType.Tool, 1, 1, rotation);

            int wCells = Math.Max(1, data?.Shape?.Width ?? 1);
            int hCells = Math.Max(1, data?.Shape?.Height ?? 1);
            var recipe = ResolveRecipe(data, eraOverride, manufacturer);
            var drawing = ComposeCustom(
                recipe.Chassis,
                recipe.Core,
                recipe.HeadOrNozzle,
                recipe.Laterals,
                wCells,
                hCells,
                recipe.Era,
                recipe.Seed,
                recipe.IsRadiator,
                recipe.BrandVariant);
            return ApplyRotation(drawing, rotation, recipe.IsDirectionalThruster);
        }

        public static BrokkrEra? ResolveManufacturerEra(string manufacturer)
        {
            string key = NormalizeManufacturerKey(manufacturer);
            if (key == null) return null;

            return key switch
            {
                "zhestokost" => BrokkrEra.EarlyIndustrial,
                "forge" or "orbital forge" => BrokkrEra.EarlyIndustrial,
                "pirates" => BrokkrEra.EarlyIndustrial,
                "dme" or "death monkey explosives" => BrokkrEra.EarlyIndustrial,

                "au" or "aeronautics unlimited" => BrokkrEra.CorporateModular,
                "lightsail" or "lightsail express" => BrokkrEra.CorporateModular,
                "r&d" or "rossum & douglas" => BrokkrEra.CorporateModular,
                "aya" or "aya collective" => BrokkrEra.CorporateModular,
                "ewan hart" or "ewan hart inc" => BrokkrEra.CorporateModular,
                "miss terri's" or "miss terri's sugariffic snack company" => BrokkrEra.CorporateModular,

                "alakrita" => BrokkrEra.LateExotic,
                "lucent" or "lucent media" => BrokkrEra.LateExotic,
                "nitelife" or "nitelife energy" => BrokkrEra.LateExotic,
                "finch" or "finch cybernetics" => BrokkrEra.LateExotic,
                "adrasteia" => BrokkrEra.LateExotic,
                "megiddo" => BrokkrEra.LateExotic,

                _ => null,
            };
        }

        public static int ResolveBrandVariant(string manufacturer)
        {
            string key = NormalizeManufacturerKey(manufacturer);
            if (key == null) return -1;

            return key switch
            {
                "zhestokost" => 0,
                "forge" or "orbital forge" => 1,
                "pirates" => 2,
                "dme" or "death monkey explosives" => 3,

                "au" or "aeronautics unlimited" => 0,
                "ewan hart" or "ewan hart inc" => 0,
                "lightsail" or "lightsail express" => 1,
                "r&d" or "rossum & douglas" => 2,
                "aya" or "aya collective" => 3,
                "miss terri's" or "miss terri's sugariffic snack company" => -1,

                "alakrita" => 0,
                "adrasteia" => 0,
                "lucent" or "lucent media" => 1,
                "megiddo" => 1,
                "nitelife" or "nitelife energy" => 2,
                "finch" or "finch cybernetics" => 3,

                _ => -1,
            };
        }

        private static string NormalizeManufacturerKey(string manufacturer)
        {
            if (string.IsNullOrWhiteSpace(manufacturer))
                return null;
            return manufacturer.Trim().Replace('\u2019', '\'').ToLowerInvariant();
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
            WeaponRange range = WeaponRange.Medium,
            WeaponFireType fireTypes = WeaponFireType.None,
            WeaponModifiers modifiers = WeaponModifiers.None,
            BrokkrEra? era = null)
        {
            var recipe = ResolveWeaponRecipe(weaponType, caliber, range, seed: 0, fireTypes: fireTypes, modifiers: modifiers);
            var drawing = ComposeCustom(
                recipe.Chassis,
                recipe.Core,
                recipe.HeadOrNozzle,
                recipe.Laterals,
                Math.Max(1, wCells),
                Math.Max(1, hCells),
                era ?? recipe.Era,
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

        public static BrokkrGearRecipe ResolveRecipe(EquippableItemData data) =>
            ResolveRecipe(data, eraOverride: null, manufacturer: null);

        public static BrokkrGearRecipe ResolveRecipe(
            EquippableItemData data,
            BrokkrEra? eraOverride,
            string manufacturer)
        {
            var recipe = ResolveBaseRecipe(data);
            var resolvedEra = eraOverride ?? ResolveManufacturerEra(manufacturer) ?? recipe.Era;
            int brandVariant = ResolveBrandVariant(manufacturer);
            if (resolvedEra == recipe.Era && brandVariant == recipe.BrandVariant)
                return recipe;

            return new BrokkrGearRecipe(
                recipe.Chassis,
                recipe.Core,
                recipe.HeadOrNozzle,
                recipe.Laterals,
                resolvedEra,
                recipe.IsDirectionalThruster,
                recipe.IsRadiator,
                recipe.Seed,
                brandVariant);
        }

        private static bool HasBehavior<T>(IReadOnlyList<BehaviorData> behaviors) where T : BehaviorData
        {
            if (behaviors == null) return false;
            for (int i = 0; i < behaviors.Count; i++)
            {
                if (behaviors[i] is T)
                    return true;
            }
            return false;
        }

        private static BrokkrGearRecipe ResolveBaseRecipe(EquippableItemData data)
        {
            if (data == null)
                return ResolveRecipe(HardpointType.Tool);

            int seed = ComputeStableSeed(data.Name);
            if (data is WeaponItemData w)
            {
                switch (data.Name)
                {
                    case "Slug Rifle":
                        return new BrokkrGearRecipe(
                            BrokkrChassisTopology.ChamferedArmor,
                            BrokkrCoreType.RotaryBreech,
                            BrokkrHeadOrNozzleType.TwinRail,
                            new[] { BrokkrLateralType.ArmorCheeks },
                            BrokkrEra.EarlyIndustrial, seed: seed);
                    case "Long Slug Rifle":
                        return new BrokkrGearRecipe(
                            BrokkrChassisTopology.TwinSpineLadder,
                            BrokkrCoreType.RotaryBreech,
                            BrokkrHeadOrNozzleType.SniperRail,
                            new[] { BrokkrLateralType.TaperFins },
                            BrokkrEra.EarlyIndustrial, seed: seed);
                    case "Autocannon":
                        return new BrokkrGearRecipe(
                            BrokkrChassisTopology.HFrame,
                            BrokkrCoreType.RotaryBreech,
                            BrokkrHeadOrNozzleType.SiegeTwin,
                            new[] { BrokkrLateralType.AmmoDrum },
                            BrokkrEra.EarlyIndustrial, seed: seed);
                    case "Long Laser":
                        return new BrokkrGearRecipe(
                            BrokkrChassisTopology.TwinSpineLadder,
                            BrokkrCoreType.HexEmitter,
                            BrokkrHeadOrNozzleType.SniperRail,
                            new[] { BrokkrLateralType.CoilRibs, BrokkrLateralType.TaperFins },
                            BrokkrEra.LateExotic, seed: seed);
                    case "Heavy Beam Laser":
                        return new BrokkrGearRecipe(
                            BrokkrChassisTopology.DiamondStealth,
                            BrokkrCoreType.ReactorRing,
                            BrokkrHeadOrNozzleType.LaserLance,
                            new[] { BrokkrLateralType.RadiatorFins, BrokkrLateralType.CoilRibs },
                            BrokkrEra.LateExotic, isRadiator: false, seed: seed);
                    case "Flak Gun":
                        return new BrokkrGearRecipe(
                            BrokkrChassisTopology.YFrame,
                            BrokkrCoreType.RotaryBreech,
                            BrokkrHeadOrNozzleType.QuadFlak,
                            new[] { BrokkrLateralType.AmmoDrum },
                            BrokkrEra.EarlyIndustrial, seed: seed);
                    default:
                        return ResolveWeaponRecipe(w.WeaponType, w.WeaponCaliber, w.WeaponRange, seed, w.WeaponFireTypes, w.WeaponModifiers);
                }
            }

            if (data.Behaviors != null)
            {
                for (int i = 0; i < data.Behaviors.Count; i++)
                {
                    switch (data.Behaviors[i])
                    {
                        case RadiatorData:
                            return data.Name switch
                            {
                                "Adaptive Radiator" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.HFrame,
                                    BrokkrCoreType.SerpentineHeat,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.TaperFins, BrokkrLateralType.HydraulicStruts },
                                    BrokkrEra.LateExotic,
                                    isDirectionalThruster: false,
                                    isRadiator: true,
                                    seed: seed),
                                "Cryogenic Heat Pump" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.CircularRing,
                                    BrokkrCoreType.TurbineRotor,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.RadiatorFins, BrokkrLateralType.CoilRibs },
                                    BrokkrEra.LateExotic,
                                    isDirectionalThruster: false,
                                    isRadiator: true,
                                    seed: seed),
                                "Heat Pump" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.HFrame,
                                    BrokkrCoreType.TurbineRotor,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.RadiatorFins, BrokkrLateralType.LouverBays },
                                    BrokkrEra.CorporateModular,
                                    isDirectionalThruster: false,
                                    isRadiator: true,
                                    seed: seed),
                                _ => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.TwinSpineLadder,
                                    BrokkrCoreType.SerpentineHeat,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.RadiatorFins },
                                    BrokkrEra.CorporateModular,
                                    isDirectionalThruster: false,
                                    isRadiator: true,
                                    seed: seed),
                            };
                        case ThrusterData:
                            return data.Name switch
                            {
                                "Rugged Drive" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.ChamferedArmor,
                                    BrokkrCoreType.TurbineRotor,
                                    BrokkrHeadOrNozzleType.HeavyBell,
                                    new[] { BrokkrLateralType.ArmorCheeks, BrokkrLateralType.HydraulicStruts },
                                    BrokkrEra.EarlyIndustrial,
                                    isDirectionalThruster: true,
                                    isRadiator: false,
                                    seed: seed),
                                "Racing Drive" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.DiamondStealth,
                                    BrokkrCoreType.CoilBank,
                                    BrokkrHeadOrNozzleType.Aerospike,
                                    new[] { BrokkrLateralType.TaperFins },
                                    BrokkrEra.LateExotic,
                                    isDirectionalThruster: true,
                                    isRadiator: false,
                                    seed: seed),
                                "Large Drive" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.HFrame,
                                    BrokkrCoreType.TurbineRotor,
                                    BrokkrHeadOrNozzleType.HeavyBell,
                                    new[] { BrokkrLateralType.FuelDrums, BrokkrLateralType.HydraulicStruts },
                                    BrokkrEra.EarlyIndustrial,
                                    isDirectionalThruster: true,
                                    isRadiator: false,
                                    seed: seed),
                                "High-Thrust Drive" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.ChevronProw,
                                    BrokkrCoreType.TurbineRotor,
                                    BrokkrHeadOrNozzleType.TripleCluster,
                                    new[] { BrokkrLateralType.FuelDrums, BrokkrLateralType.HydraulicStruts },
                                    BrokkrEra.EarlyIndustrial,
                                    isDirectionalThruster: true,
                                    isRadiator: false,
                                    seed: seed),
                                "Burn Drive" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.Hourglass,
                                    BrokkrCoreType.SerpentineHeat,
                                    BrokkrHeadOrNozzleType.Aerospike,
                                    new[] { BrokkrLateralType.LouverBays, BrokkrLateralType.FuelDrums },
                                    BrokkrEra.LateExotic,
                                    isDirectionalThruster: true,
                                    isRadiator: false,
                                    seed: seed),
                                _ => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.ChevronProw,
                                    BrokkrCoreType.TurbineRotor,
                                    (data.Shape?.Width ?? 1) > 1 ? BrokkrHeadOrNozzleType.TwinVernier : BrokkrHeadOrNozzleType.IonBell,
                                    new[] { BrokkrLateralType.FuelDrums, BrokkrLateralType.HydraulicStruts },
                                    BrokkrEra.CorporateModular,
                                    isDirectionalThruster: true,
                                    isRadiator: false,
                                    seed: seed),
                            };
                        case ReactorData:
                            if (HasBehavior<StatModifierData>(data.Behaviors))
                            {
                                return new BrokkrGearRecipe(
                                    BrokkrChassisTopology.Hourglass,
                                    BrokkrCoreType.CoilBank,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.RadialHorns, BrokkrLateralType.UConduits },
                                    BrokkrEra.LateExotic,
                                    seed: seed);
                            }
                            return data.Name switch
                            {
                                "Heavy Reactor" or "Heavy Station Reactor" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.ChamferedArmor,
                                    BrokkrCoreType.ReactorRing,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.ArmorCheeks, BrokkrLateralType.LouverBays },
                                    BrokkrEra.EarlyIndustrial,
                                    seed: seed),
                                "High-Yield Reactor" or "High-Yield Station Reactor" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.OpenTruss,
                                    BrokkrCoreType.ReactorRing,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.RadialHorns, BrokkrLateralType.CoilRibs },
                                    BrokkrEra.LateExotic,
                                    seed: seed),
                                "Station Reactor" => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.HFrame,
                                    BrokkrCoreType.ReactorRing,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.ArmorCheeks, BrokkrLateralType.UConduits },
                                    BrokkrEra.CorporateModular,
                                    seed: seed),
                                _ => new BrokkrGearRecipe(
                                    BrokkrChassisTopology.CircularRing,
                                    BrokkrCoreType.ReactorRing,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.UConduits, BrokkrLateralType.CoilRibs },
                                    BrokkrEra.CorporateModular,
                                    seed: seed),
                            };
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
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.DiamondStealth,
                                BrokkrCoreType.CrosshairCpu,
                                BrokkrHeadOrNozzleType.CrescentDish,
                                new[] { BrokkrLateralType.ArmorCheeks },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case TurretControllerData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.YFrame,
                                BrokkrCoreType.CrosshairCpu,
                                BrokkrHeadOrNozzleType.DipoleCross,
                                new[] { BrokkrLateralType.ArmorCheeks },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case TargetingSystemData:
                            return new BrokkrGearRecipe(
                                BrokkrChassisTopology.DiamondStealth,
                                BrokkrCoreType.CrosshairCpu,
                                BrokkrHeadOrNozzleType.ForkedScanner,
                                new[] { BrokkrLateralType.ArmorCheeks },
                                BrokkrEra.CorporateModular,
                                seed: seed);
                        case LaunchSuppressorData:
                            return data.Name == "Launch Baffle"
                                ? new BrokkrGearRecipe(
                                    BrokkrChassisTopology.HorseshoeCollar,
                                    BrokkrCoreType.SerpentineHeat,
                                    BrokkrHeadOrNozzleType.None,
                                    new[] { BrokkrLateralType.LouverBays },
                                    BrokkrEra.CorporateModular,
                                    seed: seed)
                                : new BrokkrGearRecipe(
                                    BrokkrChassisTopology.ChamferedArmor,
                                    BrokkrCoreType.SerpentineHeat,
                                    BrokkrHeadOrNozzleType.PlasmaHood,
                                    new[] { BrokkrLateralType.LouverBays, BrokkrLateralType.ArmorCheeks },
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

            // Fallback AFTER primary-behavior loop so Cockpit 2x2 and Radiators (which list ThermotoggleData first) are never hijacked.
            if (data.Behaviors != null)
            {
                for (int i = 0; i < data.Behaviors.Count; i++)
                {
                    if (data.Behaviors[i] is ThermotoggleData or HeatData)
                    {
                        return new BrokkrGearRecipe(
                            BrokkrChassisTopology.HFrame,
                            BrokkrCoreType.CoilBank,
                            BrokkrHeadOrNozzleType.None,
                            new[] { BrokkrLateralType.LouverBays, BrokkrLateralType.RadiatorFins },
                            BrokkrEra.EarlyIndustrial,
                            isDirectionalThruster: false,
                            isRadiator: false,
                            seed: seed);
                    }
                }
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
            int seed = 0,
            WeaponFireType fireTypes = WeaponFireType.None,
            WeaponModifiers modifiers = WeaponModifiers.None)
        {
            return weaponType switch
            {
                WeaponType.ElectromagneticallyPropelled => new BrokkrGearRecipe(
                    BrokkrChassisTopology.TwinSpineLadder,
                    BrokkrCoreType.CapacitorStack,
                    range == WeaponRange.Long ? BrokkrHeadOrNozzleType.SniperRail : BrokkrHeadOrNozzleType.TwinRail,
                    new[] { BrokkrLateralType.CoilRibs },
                    BrokkrEra.CorporateModular, seed: seed),
                WeaponType.ExplosivelyPropelled =>
                    (fireTypes & WeaponFireType.Charged) != 0
                        ? new BrokkrGearRecipe(
                            BrokkrChassisTopology.ChamferedArmor,
                            BrokkrCoreType.CapacitorStack,
                            BrokkrHeadOrNozzleType.PlasmaHood,
                            new[] { BrokkrLateralType.CoilRibs, BrokkrLateralType.AmmoDrum },
                            BrokkrEra.EarlyIndustrial, seed: seed)
                    : (modifiers & WeaponModifiers.Cluster) != 0
                        ? new BrokkrGearRecipe(
                            BrokkrChassisTopology.OpenTruss,
                            BrokkrCoreType.SiloCluster,
                            BrokkrHeadOrNozzleType.QuadFlak,
                            new[] { BrokkrLateralType.AmmoDrum },
                            BrokkrEra.EarlyIndustrial, seed: seed)
                    : new BrokkrGearRecipe(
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
                WeaponType.ParticleProjection =>
                    (modifiers & WeaponModifiers.RapidFire) != 0
                        ? new BrokkrGearRecipe(
                            BrokkrChassisTopology.Hourglass,
                            BrokkrCoreType.CapacitorStack,
                            BrokkrHeadOrNozzleType.TwinRail,
                            new[] { BrokkrLateralType.FuelDrums },
                            BrokkrEra.LateExotic, seed: seed)
                    : (modifiers & WeaponModifiers.Cluster) != 0
                        ? new BrokkrGearRecipe(
                            BrokkrChassisTopology.Hourglass,
                            BrokkrCoreType.SiloCluster,
                            BrokkrHeadOrNozzleType.QuadFlak,
                            new[] { BrokkrLateralType.CoilRibs, BrokkrLateralType.RadiatorFins },
                            BrokkrEra.LateExotic, seed: seed)
                    : new BrokkrGearRecipe(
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
                WeaponType.MicroMissile =>
                    (range == WeaponRange.Long || (fireTypes & WeaponFireType.Seeking) != 0)
                        ? new BrokkrGearRecipe(
                            BrokkrChassisTopology.TwinSpineLadder,
                            BrokkrCoreType.SiloCluster,
                            BrokkrHeadOrNozzleType.SiegeTwin,
                            new[] { BrokkrLateralType.TaperFins, BrokkrLateralType.LouverBays },
                            BrokkrEra.CorporateModular, seed: seed)
                    : caliber == WeaponCaliber.ExtraLarge
                        ? new BrokkrGearRecipe(
                            BrokkrChassisTopology.ChamferedArmor,
                            BrokkrCoreType.SiloCluster,
                            BrokkrHeadOrNozzleType.QuadFlak,
                            new[] { BrokkrLateralType.AmmoDrum },
                            BrokkrEra.CorporateModular, seed: seed)
                    : new BrokkrGearRecipe(
                        BrokkrChassisTopology.OpenTruss,
                        BrokkrCoreType.SiloCluster,
                        BrokkrHeadOrNozzleType.QuadFlak,
                        new[] { BrokkrLateralType.LouverBays },
                        BrokkrEra.CorporateModular, seed: seed),
                WeaponType.SplitMissile => new BrokkrGearRecipe(
                    BrokkrChassisTopology.ChevronProw,
                    BrokkrCoreType.SiloCluster,
                    BrokkrHeadOrNozzleType.QuadFlak,
                    new[] { BrokkrLateralType.UConduits, BrokkrLateralType.TaperFins },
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
            bool isRadiator = false,
            int brandVariant = -1)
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
            if (brandVariant >= 0)
                DrawBrandTrim(d, in sockets, era, brandVariant);

            return d;
        }

        private static void DrawBrandTrim(BrokkrDrawing d, in BrokkrChassisSockets sockets, BrokkrEra era, int brandVariant)
        {
            float minX = 0.06f, maxX = d.WCells - 0.06f;
            float minY = 0.06f, maxY = d.HCells - 0.06f;
            float cx = sockets.Cx;
            float cy = Math.Clamp(sockets.MountY, minY + 0.08f, maxY - 0.08f);

            switch (brandVariant)
            {
                case 0: // Swept lateral pin-tabs
                {
                    float tilt = era == BrokkrEra.LateExotic ? 18f : (era == BrokkrEra.EarlyIndustrial ? 8f : 12f);
                    for (int s = -1; s <= 1; s += 2)
                    {
                        float tx = s < 0
                            ? MathF.Max(minX + 0.045f, MathF.Min(cx - 0.20f, sockets.LeftX - 0.01f))
                            : MathF.Min(maxX - 0.045f, MathF.Max(cx + 0.20f, sockets.RightX + 0.01f));
                        d.AddChamferedRect(tx, cy, 0.052f, 0.11f, 0.012f, s * tilt);
                        d.AddRing(tx, cy, 0.012f, null, BrokkrFillKind.Cutout);
                    }
                    break;
                }
                case 1: // Twin flanged upper/lower collar brackets
                {
                    float span = MathF.Min(d.WCells - 0.24f, 0.36f);
                    float yTop = MathF.Max(minY + 0.03f, MathF.Min(cy - 0.08f, sockets.TopY + 0.04f));
                    float yBot = MathF.Min(maxY - 0.03f, MathF.Max(cy + 0.08f, sockets.BotY - 0.04f));
                    float ch = era == BrokkrEra.LateExotic ? 0.008f : 0.004f;
                    for (int sy = 0; sy < 2; sy++)
                    {
                        float yy = sy == 0 ? yTop : yBot;
                        d.AddChamferedRect(cx, yy, span, 0.026f, ch);
                        for (int s = -1; s <= 1; s += 2)
                            d.AddChamferedRect(cx + s * (span * 0.48f), yy, 0.030f, 0.048f, ch);
                    }
                    break;
                }
                case 2: // Diagonal corner tie-bars
                {
                    float inset = 0.04f;
                    float arm = era == BrokkrEra.EarlyIndustrial ? 0.095f : 0.080f;
                    float width = era == BrokkrEra.EarlyIndustrial ? 0.026f : 0.022f;
                    for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        float x0 = sx < 0 ? minX + inset : maxX - inset;
                        float y0 = sy < 0 ? minY + inset : maxY - inset;
                        d.AddAngledStrut(x0, y0, x0 - sx * arm, y0 - sy * arm, width, 0.005f);
                    }
                    break;
                }
                case 3: // Outer octagonal/concentric accent frame
                {
                    float rFrame = MathF.Min(0.40f, MathF.Min(d.WCells, d.HCells) * 0.5f - 0.08f);
                    float fcx = Math.Clamp(sockets.CoreCx, minX + rFrame, maxX - rFrame);
                    float fcy = Math.Clamp(sockets.CoreCy, minY + rFrame, maxY - rFrame);
                    if (era == BrokkrEra.LateExotic)
                        d.AddOctagon(fcx, fcy, rFrame, cutRatio: 0.48f, fillKind: BrokkrFillKind.None);
                    else
                        d.AddRing(fcx, fcy, rFrame, null, BrokkrFillKind.None);
                    for (int k = 0; k < 4; k++)
                    {
                        float ang = k * 90f * (MathF.PI / 180f);
                        float px = fcx + MathF.Cos(ang) * rFrame;
                        float py = fcy + MathF.Sin(ang) * rFrame;
                        d.AddChamferedRect(px, py, 0.032f, 0.032f, 0.006f);
                    }
                    break;
                }
            }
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
                {
                    float cutRatio = era == BrokkrEra.EarlyIndustrial ? 0.30f : (era == BrokkrEra.LateExotic ? 0.55f : 0.45f);
                    d.AddOctagon(cx, cy, r * 1.08f, cutRatio: cutRatio);
                    d.AddOctagon(cx, cy, r * 0.72f, cutRatio: cutRatio, fillKind: BrokkrFillKind.None);
                    d.AddRing(cx, cy, r * 0.44f, r * 0.22f);
                    if (era == BrokkrEra.LateExotic)
                        BrokkrPrimitives.RadialArray(d, cx, cy, 6, r * 0.70f, r * 1.16f, BrokkrSpokeProfile.Bar, ringCount: 0);
                    break;
                }

                case BrokkrCoreType.TurbineRotor:
                    BrokkrPrimitives.RadialArray(
                        d, cx, cy,
                        count: era == BrokkrEra.EarlyIndustrial ? 4 : (era == BrokkrEra.LateExotic ? 7 : 6),
                        innerR: r * 0.36f, outerR: r * 1.08f,
                        spokeProfile: era == BrokkrEra.EarlyIndustrial ? BrokkrSpokeProfile.Bar : BrokkrSpokeProfile.Blade,
                        phaseDeg: (seed & 1) == 0 ? 0f : 15f,
                        ringCount: 2);
                    d.AddRing(cx, cy, r * 0.36f);
                    d.AddRing(cx, cy, r * 0.16f, null, BrokkrFillKind.Cutout);
                    break;

                case BrokkrCoreType.CrosshairCpu:
                {
                    float sz = r * 1.75f;
                    if (era == BrokkrEra.LateExotic)
                    {
                        d.AddOctagon(cx, cy, r * 1.02f, cutRatio: 0.44f);
                        for (int k = 0; k < 8; k++)
                        {
                            float rad = (-90f + k * 45f) * (MathF.PI / 180f);
                            d.AddLine(cx + MathF.Cos(rad) * (r * 0.72f), cy + MathF.Sin(rad) * (r * 0.72f),
                                      cx + MathF.Cos(rad) * (r * 0.98f), cy + MathF.Sin(rad) * (r * 0.98f));
                        }
                    }
                    else
                    {
                        float cpuCh = era == BrokkrEra.EarlyIndustrial ? sz * 0.08f : sz * 0.16f;
                        d.AddChamferedRect(cx, cy, sz, sz, cpuCh);
                        if (era == BrokkrEra.EarlyIndustrial)
                        {
                            for (int sx = -1; sx <= 1; sx += 2)
                            for (int sy = -1; sy <= 1; sy += 2)
                                d.AddChamferedRect(cx + sx * (sz * 0.46f), cy + sy * (sz * 0.46f), r * 0.28f, r * 0.28f, 0.005f);
                        }
                    }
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
                }

                case BrokkrCoreType.CapacitorStack:
                {
                    int nCaps = era == BrokkrEra.EarlyIndustrial ? 3 : 2;
                    float capW = r * 1.75f;
                    float capH = MathF.Min(0.072f, r * 0.44f);
                    if (era == BrokkrEra.LateExotic)
                        d.AddChamferedRect(cx, cy, r * 0.24f, r * 1.32f, 0.008f);
                    for (int i = 0; i < nCaps; i++)
                    {
                        float frac = nCaps == 1 ? 0f : (float)i / (nCaps - 1) - 0.5f;
                        float yy = cy + frac * (r * 1.05f);
                        d.AddChamferedRect(cx, yy, capW, capH, MathF.Min(0.014f, capH * 0.28f));
                        for (int s = -1; s <= 1; s += 2)
                            d.AddChamferedRect(cx + s * (capW * 0.30f), yy, 0.024f, capH * 1.18f, 0.004f);
                    }
                    break;
                }

                case BrokkrCoreType.CoilBank:
                {
                    int coreTurns = era == BrokkrEra.EarlyIndustrial ? 3 : (era == BrokkrEra.LateExotic ? 6 : 4);
                    d.AddCoilPack(cx, cy, r * 1.45f, r * 1.65f, coreTurns, vertical: true, chamfer: 0.016f);
                    d.AddChamferedRect(cx, cy, r * 0.42f, r * 1.25f, 0.008f);
                    break;
                }

                case BrokkrCoreType.SerpentineHeat:
                {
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
                    float gauge = era == BrokkrEra.EarlyIndustrial ? 0.028f : (era == BrokkrEra.LateExotic ? 0.020f : 0.024f);
                    int clamps = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.CorporateModular ? 1 : 0);
                    BrokkrPrimitives.ConduitRun(d, pts, gauge: gauge, cornerRadius: 0.032f, clamps: clamps);
                    break;
                }

                case BrokkrCoreType.SiloCluster:
                {
                    float sr = r * 0.42f;
                    for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        float ox = sx * r * 0.52f, oy = sy * r * 0.44f;
                        if (era == BrokkrEra.EarlyIndustrial)
                        {
                            d.AddChamferedRect(cx + ox, cy + oy, sr * 1.85f, sr * 1.85f, sr * 0.24f);
                            d.AddChamferedRect(cx + ox, cy + oy, sr * 0.96f, sr * 0.96f, sr * 0.12f, 0f, BrokkrFillKind.Cutout);
                        }
                        else
                        {
                            d.AddRing(cx + ox, cy + oy, sr);
                            d.AddRing(cx + ox, cy + oy, sr * 0.52f, null, BrokkrFillKind.Cutout);
                        }
                    }
                    if (era == BrokkrEra.LateExotic)
                        d.AddOctagon(cx, cy, r * 0.34f);
                    break;
                }

                case BrokkrCoreType.RotaryBreech:
                {
                    int chambers = era == BrokkrEra.EarlyIndustrial ? 5 : (era == BrokkrEra.LateExotic ? 8 : 6);
                    float chamberR = chambers >= 8 ? r * 0.16f : r * 0.21f;
                    d.AddRing(cx, cy, r * 1.05f);
                    d.AddRing(cx, cy, r * 0.34f);
                    d.AddRing(cx, cy, r * 0.16f, null, BrokkrFillKind.Cutout);
                    for (int i = 0; i < chambers; i++)
                    {
                        float ang = (-90f + i * (360f / chambers)) * (MathF.PI / 180f);
                        d.AddRing(cx + MathF.Cos(ang) * (r * 0.68f), cy + MathF.Sin(ang) * (r * 0.68f), chamberR, null, BrokkrFillKind.Cutout);
                    }
                    break;
                }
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
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 3, fwdLen, 0.036f, 0.064f, BrokkrMuzzleStyle.Plain, ribs);
                    break;
                case BrokkrHeadOrNozzleType.SiegeTwin:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 2, fwdLen, 0.070f, 0.165f, BrokkrMuzzleStyle.Brake, ribs);
                    break;
                case BrokkrHeadOrNozzleType.QuadFlak:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 4, fwdLen * 0.94f, 0.042f, 0.088f, BrokkrMuzzleStyle.Brake, ribs);
                    break;
                case BrokkrHeadOrNozzleType.LaserLance:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 1, fwdLen * 1.04f, 0.062f, 0.10f, BrokkrMuzzleStyle.Lance, ribs);
                    break;
                case BrokkrHeadOrNozzleType.PlasmaHood:
                    BrokkrPrimitives.BarrelCluster(d, cx, fwdCy, 1, fwdLen * 0.96f, 0.092f, 0.10f, BrokkrMuzzleStyle.Flared, ribs);
                    break;
                case BrokkrHeadOrNozzleType.CrescentDish:
                {
                    float dishY = MathF.Max(0.20f, yTopMount - 0.04f);
                    float spanW = MathF.Min(0.72f, 0.50f + (wCells - 1) * 0.45f);
                    int drumBands = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.CorporateModular ? 1 : 0);
                    d.AddChamferedRect(cx, dishY + 0.04f, 0.11f, 0.11f, 0.015f);
                    d.AddParabolicArcDish(cx, dishY, spanW, 0.19f, 0.056f);
                    for (int s = -1; s <= 1; s += 2)
                        d.AddPropellantDrum(cx + s * (spanW * 0.50f), dishY - 0.05f, 0.078f, 0.18f, 0.026f, drumBands);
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
                    float[] slotFracs = era == BrokkrEra.EarlyIndustrial
                        ? new[] { 0.22f, 0.32f, 0.42f }
                        : (era == BrokkrEra.LateExotic ? new[] { 0.32f } : new[] { 0.26f, 0.38f });
                    for (int s = -1; s <= 1; s += 2)
                    {
                        for (int fi = 0; fi < slotFracs.Length; fi++)
                        {
                            float xx = cx + s * (barW * slotFracs[fi]);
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
                        if (era == BrokkrEra.EarlyIndustrial)
                            d.AddChamferedRect(px, yt + 0.05f, prongW * 1.18f, 0.030f, 0.004f);
                    }
                    if (era == BrokkrEra.LateExotic)
                        d.AddRing(cx, yw - 0.035f, 0.026f);
                    break;
                }
                case BrokkrHeadOrNozzleType.DipoleCross:
                {
                    float dy = MathF.Max(0.22f, yTopMount - 0.04f);
                    float armW = MathF.Min(0.68f, 0.52f + (wCells - 1) * 0.4f);
                    d.AddChamferedRect(cx, dy, 0.068f, 0.34f, 0.014f);
                    d.AddChamferedRect(cx, dy, armW, 0.068f, 0.014f);
                    if (era == BrokkrEra.EarlyIndustrial)
                    {
                        for (int s = -1; s <= 1; s += 2)
                            d.AddChamferedRect(cx + s * (armW * 0.44f), dy, 0.042f, 0.11f, 0.006f);
                    }
                    if (era == BrokkrEra.LateExotic)
                        d.AddOctagon(cx, dy, 0.072f);
                    else
                        d.AddRing(cx, dy, 0.062f);
                    d.AddRing(cx, dy, 0.028f, null, BrokkrFillKind.Cutout);
                    break;
                }
                case BrokkrHeadOrNozzleType.MiningShears:
                {
                    float jawY = MathF.Max(0.18f, yTopMount - 0.02f);
                    if (era == BrokkrEra.EarlyIndustrial)
                        d.AddChamferedRect(cx, jawY + 0.05f, 0.24f, 0.045f, 0.006f);
                    else if (era == BrokkrEra.LateExotic)
                        d.AddOctagon(cx, jawY + 0.05f, 0.052f);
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
                    int collarRibs = era == BrokkrEra.EarlyIndustrial ? 4 : (era == BrokkrEra.CorporateModular ? 2 : 0);
                    BrokkrPrimitives.NozzleCluster(d, cx, ncY, 1, 0.22f, nh, 0.52f, collarRibs, 0.24f, flip);
                    break;
                }
                case BrokkrHeadOrNozzleType.TwinVernier:
                case BrokkrHeadOrNozzleType.TwinVernierUp:
                {
                    bool flip = head == BrokkrHeadOrNozzleType.TwinVernierUp;
                    const float nh = 0.21f;
                    float ncY = flip ? (yTopMount + 0.02f - nh * 0.5f) : (yBotMount - 0.02f + nh * 0.5f);
                    int collarRibs = era == BrokkrEra.EarlyIndustrial ? 4 : (era == BrokkrEra.CorporateModular ? 2 : 0);
                    BrokkrPrimitives.NozzleCluster(d, cx, ncY, 2, 0.16f, nh, 0.48f, collarRibs, 0.24f, flip);
                    break;
                }
                case BrokkrHeadOrNozzleType.TripleCluster:
                {
                    int collarRibs = era == BrokkrEra.EarlyIndustrial ? 4 : (era == BrokkrEra.CorporateModular ? 2 : 0);
                    BrokkrPrimitives.NozzleCluster(d, cx, yBotMount - 0.02f + 0.105f, 3, 0.145f, 0.21f, 0.48f, collarRibs, 0.21f, false);
                    break;
                }
                case BrokkrHeadOrNozzleType.HeavyBell:
                {
                    int collarRibs = era == BrokkrEra.EarlyIndustrial ? 4 : (era == BrokkrEra.CorporateModular ? 2 : 1);
                    BrokkrPrimitives.NozzleCluster(d, cx, yBotMount - 0.02f + 0.135f, 1, 0.34f, 0.27f, 0.56f, collarRibs, 0.24f, false);
                    break;
                }
                case BrokkrHeadOrNozzleType.Aerospike:
                {
                    float ay0 = yBotMount - 0.02f;
                    float ay1 = MathF.Min(hCells - 0.05f, ay0 + 0.24f);
                    int louvers = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.CorporateModular ? 3 : 4);
                    d.AddTrapezoid(cx, ay0, ay1, 0.34f, 0.52f, 0.01f, 0.012f);
                    d.AddChamferedRect(cx, 0.5f * (ay0 + ay1), 0.036f, (ay1 - ay0) * 0.80f, 0.006f);
                    for (int s = -1; s <= 1; s += 2)
                        d.AddLouverVentBank(cx + s * 0.095f, 0.5f * (ay0 + ay1), 0.11f, (ay1 - ay0) * 0.55f, louvers, 0.015f);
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
                        int clamps = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.CorporateModular ? 1 : 0);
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
                            }, 0.026f, 0.035f, clamps);
                        }
                        break;
                    }
                    case BrokkrLateralType.RadiatorFins:
                    {
                        float gap = MathF.Min(wCells - 0.24f, MathF.Max(0.24f, rx - lx - 0.06f));
                        float maxFin = MathF.Max(0.06f, (wCells - gap - 0.12f) * 0.5f);
                        float finLen = MathF.Min(0.16f, maxFin);
                        int eraDelta = era == BrokkrEra.EarlyIndustrial ? -1 : (era == BrokkrEra.LateExotic ? 2 : 0);
                        int finCount = Math.Max(4, 5 + (hCells - 1) * 3 + eraDelta);
                        float pitch = era == BrokkrEra.EarlyIndustrial ? 0.072f : (era == BrokkrEra.LateExotic ? 0.056f : 0.066f);
                        float thick = era == BrokkrEra.EarlyIndustrial ? 0.029f : (era == BrokkrEra.LateExotic ? 0.021f : 0.025f);
                        BrokkrPrimitives.FinArray(d, cx, cy, count: finCount, pitch: pitch, length: finLen,
                            contour: BrokkrFinContour.Wing, thickness: thick, bilateral: true, spineGap: gap, finGroup: finGroup);
                        break;
                    }
                    case BrokkrLateralType.TaperFins:
                    {
                        float gap = MathF.Min(wCells - 0.24f, MathF.Max(0.24f, rx - lx - 0.06f));
                        float maxFin = MathF.Max(0.06f, (wCells - gap - 0.12f) * 0.5f);
                        float finLen = MathF.Min(0.16f, maxFin);
                        int finCount = era == BrokkrEra.EarlyIndustrial ? 4 : (era == BrokkrEra.LateExotic ? 7 : 6);
                        float pitch = era == BrokkrEra.EarlyIndustrial ? 0.070f : (era == BrokkrEra.LateExotic ? 0.050f : 0.058f);
                        float thick = era == BrokkrEra.EarlyIndustrial ? 0.027f : (era == BrokkrEra.LateExotic ? 0.020f : 0.023f);
                        BrokkrPrimitives.FinArray(d, cx, cy, count: finCount, pitch: pitch, length: finLen,
                            contour: BrokkrFinContour.Taper, thickness: thick, bilateral: true, spineGap: gap, finGroup: finGroup);
                        break;
                    }
                    case BrokkrLateralType.FuelDrums:
                    {
                        float dx = MathF.Min(wCells * 0.5f - 0.13f, MathF.Max(0.22f, (rx - cx) + 0.05f));
                        int bands = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.CorporateModular ? 1 : 0);
                        for (int s = -1; s <= 1; s += 2)
                        {
                            float tx = cx + s * dx;
                            BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(tx, cy - 0.15f), new BrokkrPoint(tx, cy - 0.22f), new BrokkrPoint(cx + s * 0.08f, cy - 0.22f) }, 0.022f, 0.025f);
                            BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(tx, cy + 0.15f), new BrokkrPoint(tx, cy + 0.22f), new BrokkrPoint(cx + s * 0.08f, cy + 0.22f) }, 0.022f, 0.025f);
                            d.AddPropellantDrum(tx, cy, 0.115f, 0.26f, 0.036f, bands);
                        }
                        break;
                    }
                    case BrokkrLateralType.CoilRibs:
                    {
                        float dx = MathF.Min(wCells * 0.5f - 0.10f, MathF.Max(0.22f, (rx - cx) + 0.03f));
                        int turns = era == BrokkrEra.EarlyIndustrial ? 3 : (era == BrokkrEra.LateExotic ? 7 : 5);
                        for (int s = -1; s <= 1; s += 2)
                            d.AddCoilPack(cx + s * dx, cy, 0.088f, MathF.Min(0.26f, bh * 0.56f), turns, vertical: true, chamfer: 0.012f);
                        break;
                    }
                    case BrokkrLateralType.LouverBays:
                    {
                        float dx = MathF.Min(wCells * 0.5f - 0.11f, MathF.Max(0.20f, (rx - cx) + 0.02f));
                        int slots = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.LateExotic ? 4 : 3);
                        for (int s = -1; s <= 1; s += 2)
                        {
                            d.AddChamferedRect(cx + s * dx, cy, 0.11f, MathF.Min(0.28f, bh * 0.58f), 0.016f);
                            d.AddLouverVentBank(cx + s * dx, cy, 0.072f, MathF.Min(0.20f, bh * 0.42f), slots, 0.016f);
                        }
                        break;
                    }
                    case BrokkrLateralType.HydraulicStruts:
                    {
                        float yTgt = IsDownwardNozzle(headOrNozzle)
                            ? MathF.Min(hCells - 0.10f, sockets.BotY + 0.09f)
                            : MathF.Max(0.12f, sockets.TopY - 0.10f);
                        float ySrc = IsDownwardNozzle(headOrNozzle) ? cy - 0.05f : cy + 0.05f;
                        int clamps = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.CorporateModular ? 1 : 0);
                        for (int si = 0; si < 2; si++)
                        {
                            float s = si == 0 ? -1f : 1f;
                            float mx = si == 0 ? lx : rx;
                            BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(mx, ySrc), new BrokkrPoint(cx + s * 0.09f, yTgt) }, 0.028f, 0.04f, clamps: clamps);
                        }
                        break;
                    }
                    case BrokkrLateralType.RadialHorns:
                    {
                        int hornCount = era == BrokkrEra.EarlyIndustrial ? 2 : (era == BrokkrEra.LateExotic ? 6 : 4);
                        float phaseDeg = era == BrokkrEra.EarlyIndustrial ? 0f : (era == BrokkrEra.LateExotic ? 30f : 45f);
                        BrokkrPrimitives.RadialArray(
                            d, cx, sockets.CoreCy, hornCount,
                            MathF.Max(0.20f, sockets.CoreR * 1.15f),
                            MathF.Min(0.42f, sockets.CoreR * 1.85f),
                            BrokkrSpokeProfile.Horn, phaseDeg, ringCount: 0);
                        break;
                    }
                    case BrokkrLateralType.AmmoDrum:
                    {
                        float tx = MathF.Min(wCells - 0.11f, rx + 0.065f);
                        float bx = MathF.Max(0.11f, lx - 0.065f);
                        int clamps = era == BrokkrEra.EarlyIndustrial ? 3 : (era == BrokkrEra.CorporateModular ? 2 : 1);
                        d.AddChamferedRect(tx, cy, 0.115f, 0.18f, era == BrokkrEra.EarlyIndustrial ? 0.014f : 0.024f);
                        d.AddLine(tx - 0.025f, cy - 0.075f, tx - 0.025f, cy + 0.075f);
                        d.AddLine(tx + 0.025f, cy - 0.075f, tx + 0.025f, cy + 0.075f);
                        BrokkrPrimitives.ConduitRun(d, new[] { new BrokkrPoint(bx, cy - 0.10f), new BrokkrPoint(bx - 0.025f, cy), new BrokkrPoint(bx, cy + 0.10f) }, 0.040f, 0.02f, clamps: clamps);
                        break;
                    }
                    case BrokkrLateralType.ArmorCheeks:
                    {
                        float cheekCh = era == BrokkrEra.EarlyIndustrial ? 0.010f : (era == BrokkrEra.LateExotic ? 0.028f : 0.018f);
                        float rivetR = era == BrokkrEra.EarlyIndustrial ? 0.011f : (era == BrokkrEra.LateExotic ? 0.005f : 0.008f);
                        for (int si = 0; si < 2; si++)
                        {
                            float s = si == 0 ? -1f : 1f;
                            float mx = si == 0 ? lx : rx;
                            float px = MathF.Max(0.09f, MathF.Min(wCells - 0.09f, mx + s * 0.02f));
                            d.AddRivetedHatchPanel(px, cy, 0.095f, MathF.Min(0.30f, bh * 0.62f), cheekCh, rivetR, 0.022f);
                        }
                        break;
                    }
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
