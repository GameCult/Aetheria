/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Random = CultMath.Random;

// Commands over the game database, run with: dotnet run --project tools/AetherDb -- <command>
public static class Program
{
    public static int Main(string[] args)
    {
        var command = args.FirstOrDefault() ?? "help";
        switch (command)
        {
            case "census": return Census();
            case "station-fit": return StationFit();
            case "hardpoint-fit": return HardpointFit();
            case "shield-catalog":
            {
                var apply = args.Contains("apply");
                using var db = AetherDb.OpenShipped(catalogWritable: apply);
                var code = ShieldCatalog.Run(db.Cache, apply, Console.Out);
                if (apply) db.Cache.FlushAsync().GetAwaiter().GetResult();
                return code;
            }
            case "loadout": return Loadout(args.Skip(1).ToArray());
            case "loadout-commit": return LoadoutCommitCommand.Run(args.Skip(1).ToArray());
            case "save": return Save();
            case "factions": return Factions();
            case "dangling": return Dangling(args.Skip(1).ToArray());
            case "settings": return Settings();
            case "settings-dump": return SettingsDump();
            case "settings-import": return SettingsImportCommand.Run(args.Contains("apply"));
            case "weapon-ammo": return WeaponAmmo();
            case "range-falloff": return RangeFalloff(args.Skip(1).ToArray());
            case "ship-authoring": return ShipAuthoringCommands.Run(args.Skip(1).ToArray());
            case "verse-grammar": return VerseGrammarCommand.Run(args.Contains("apply"));
            case "product-lines": return ProductLinesCommand.Run(args.Skip(1).ToArray());
            case "minor-power-factions": return MinorPowerFactionsCommand.Run(args.Skip(1).ToArray());
            case "station-reactor-spread":
            {
                var apply = args.Contains("apply");
                using var db = AetherDb.OpenShipped(catalogWritable: apply);
                return StationReactorSpreadCommand.Run(db.Cache, apply, Console.Out);
            }
            case "place-names":
                Console.OutputEncoding = new System.Text.UTF8Encoding(false);
                return PlaceNamesCommand.Run(args.Skip(1).ToArray());
            case "station-kinds":
            {
                var apply = args.Contains("apply");
                // Shipped file alone, on purpose: every form here (the kinds report included) is the dry run of an apply that writes the shipped
                // file, so it reads what apply would change; its report is identical over the composed catalog.
                using var db = AetherDb.OpenShipped(catalogWritable: apply);
                int code;
                if (args.Length > 1 && args[1] == "hull")
                {
                    if (args.Length != (apply ? 5 : 4)) { Console.WriteLine("station-kinds hull \"<hull name>\" <kind> [apply]"); return 1; }
                    code = StationKindsCatalog.SetHullKind(db.Cache, args[2], args[3], apply, Console.Out);
                }
                else if (args.Length > 1 && args[1] == "facilities")
                {
                    var words = args.Skip(2).Where(a => a != "apply").ToArray();
                    if (words.Length < 1) { Console.WriteLine(StationKindsCatalog.FacilitiesUsage); return 1; }
                    code = StationKindsCatalog.SetFacilityRows(db.Cache, words[0], words.Skip(1).ToArray(), apply, Console.Out);
                }
                else code = StationKindsCatalog.Run(db.Cache, apply, Console.Out);
                if (apply) db.Cache.FlushAsync().GetAwaiter().GetResult();
                return code;
            }
            case "catalog":
            {
                if (args.Length < 2 || args[1] != "resave") { Console.WriteLine("catalog resave [apply]"); return 1; }
                var apply = args.Contains("apply");
                // Shipped file alone, on purpose: a resave restamps GameData/Aetheria.cc itself, so a composed catalog would write the packages into it.
                using var db = AetherDb.OpenShipped(catalogWritable: apply);
                return CatalogResaveCommand.Run(db.Cache, apply, Console.Out);
            }
            case "economy": return EconomyCommand.Run(args.Skip(1).ToArray(), Console.Out);
            case "doctrine-catalog":
            {
                var apply = args.Contains("apply");
                using var db = AetherDb.OpenShipped(catalogWritable: apply);
                return DoctrineCatalog.Run(db.Cache, apply, Console.Out);
            }
            case "valhalla": return ValhallaCommand.Run(args.Skip(1).ToArray(), Console.Out, Console.Error);
            case "hamr": return HamrCommand.Run(args.Skip(1).ToArray());
            case "showcase": return ShowcaseCommand.Run(args.Skip(1).ToArray(), Console.Out);
            case "narrative": return NarrativeCiCommand.Run(args.Skip(1).ToArray(), Console.Out, Console.Error);
            case "hull-metagame": return HullMetagameCommand.Run(args.Skip(1).ToArray());
            case "--help":
            case "-h":
            case "help":
                WriteUsage(Console.Out);
                return 0;
            default:
                WriteUsage(Console.Out);
                return 1;
        }
    }

    private static void WriteUsage(TextWriter output) =>
        output.WriteLine("commands: census, factions, station-fit, hardpoint-fit, loadout [seed], loadout-commit <name> <hull product> [<x>,<y>,<rotation>,<design>[@<product>]]... [--group <i>,<j>...]... [--replace] [--boss-of <faction>], save, settings, settings-dump, settings-import [apply], catalog resave [apply], dangling [clear <Type.Member>]... [apply], range-falloff [apply] [--effective <fraction>] [--end <multiplier>], ship-authoring create|starter|regenerate|inspect|open|push|centre|validate|product|price|stats|kind|compose, verse-grammar [apply], minor-power-factions [apply], place-names [apply], product-lines weapons|minor-powers|gear|world-expansion|hull-metagame|tiers [apply], hull-metagame [apply] [--replace], doctrine-catalog [apply], shield-catalog [apply], station-kinds [hull \"<name>\" <kind> | facilities \"<hull>\" <x>,<y>:<footprint>...] [apply], station-reactor-spread [apply], economy report|prices|author <batch>... [apply]|balance, valhalla tactical|strategic|verify|leaderboard, hamr [--mode arena|sandbox|profits-rising] [--help], showcase, narrative ci|soak");

    // Designs by kind and manufacturer, designs no product sells, and products with authored role quality.
    private static int Census()
    {
        using var db = AetherDb.OpenBooted();
        var items = db.Cache.GetAll<EquippableItemData>().ToArray();
        var products = db.Cache.GetAll<FactionProductData>()
            .OrderBy(p => db.Cache.RefOf(p).Key.Value, StringComparer.Ordinal).ToArray();

        // The manufacturer no longer lives on the design; a runtime item's brand is the product its lot records, but
        // census must not invent that same attribution for a design with several sellers. Instead it lists every
        // distinct maker that sells the design (via products), in record-key order. A design no product sells,
        // or that only unset-manufacturer products sell, shows "(none)".
        string MakerOf(EquippableItemData item)
        {
            var design = db.Cache.RefOf(item).Key;
            var makers = products
                .Where(p => p.Design.Key.Equals(design) && p.Manufacturer.IsSet())
                .Select(p => p.Manufacturer.Key)
                .Distinct()
                .OrderBy(k => k.Value, StringComparer.Ordinal)
                .Select(k => db.Cache.Get<Faction>(k)?.ShortName ?? "(none)")
                .ToArray();
            return makers.Length == 0 ? "(none)" : string.Join(", ", makers);
        }

        var kinds = new Dictionary<string, List<string>>();
        foreach (var item in items)
        {
            var kind = item is HullData hull ? $"Hull/{hull.HullType}"
                : item is DockingBayData ? "DockingBay"
                : item is CargoBayData ? "CargoBay"
                : item is WeaponItemData weapon ? $"Weapon/{weapon.HardpointType}"
                : item.HardpointType.ToString();
            if (!kinds.TryGetValue(kind, out var makers)) kinds[kind] = makers = new List<string>();
            makers.Add(MakerOf(item));
        }

        Console.WriteLine($"{items.Length} designs, {products.Length} products\n");
        foreach (var kind in kinds.OrderBy(k => k.Key))
            Console.WriteLine($"{kind.Key,-22} {kind.Value.Count,3}  " + string.Join(", ",
                kind.Value.GroupBy(m => m).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}:{g.Count()}")));

        var sold = SoldDesigns(products);
        var orphans = items.Where(i => !sold.Contains(db.Cache.RefOf(i).Key)).ToArray();
        Console.WriteLine($"\n{orphans.Length} designs no product sells, so they cannot spawn:");
        foreach (var item in orphans) Console.WriteLine($"  {item.Name}");

        var authored = products.Where(p => p.Roles != null && p.Roles.Count > 0).ToArray();
        Console.WriteLine($"\n{authored.Length} products carry role quality:");
        foreach (var product in authored)
            Console.WriteLine($"  {product.Name,-28} by {db.Cache.Get(product.Manufacturer)?.ShortName ?? "(none)",-12} " +
                string.Join(", ", product.Roles.Select(r => $"{r.Role} {r.Mean:0.00}±{r.StandardDeviation:0.00}")));
        if (authored.Length == 0) Console.WriteLine("  none yet: add roles to a design, then set each product's means");

        // Cut 7 (docs/stats-and-power-cut.md): "adding a role to a shipped design changes nothing for existing
        // lots... but a newly minted lot from a product with no spread for that role rolls new ProductRole() --
        // mean .5 ... The census is where that is caught, and the two must land together." A design's roles and
        // a selling product's role spread can drift independently (a role added after the product was authored,
        // or a product added after roles landed), so every sold, role-bearing design is checked against every
        // product that actually sells it, not only the ones this run's roles-migrate happened to touch.
        var roleGaps = 0;
        foreach (var (product, item, missing) in RoleGaps(db.Cache, items, products))
        {
            roleGaps++;
            Console.WriteLine($"  GAP: {product.Name} sells {item.Name} but authors no spread for: {string.Join(", ", missing)}" +
                " -- a newly minted lot rolls the ProductRole default (mean .5) for these, not this maker's own quality");
        }
        Console.WriteLine($"\n{roleGaps} (product, role) pairs where a sold, role-bearing design's product authors no matching spread");
        return 0;
    }

    // Every seller of a role-bearing design that authors no spread for one of its roles. A bin authors no spread: it reads its
    // line's (ProductBin), so it is never a gap.
    internal static IEnumerable<(FactionProductData Product, EquippableItemData Design, string[] Missing)> RoleGaps(
        GameCult.Caching.CultCache cache, IEnumerable<EquippableItemData> items, IEnumerable<FactionProductData> products)
    {
        foreach (var item in items.Where(i => i.Roles != null && i.Roles.Count > 0))
        {
            var design = cache.RefOf(item).Key;
            foreach (var product in products.Where(p => p.Bin == null && p.Design.Key.Equals(design)))
            {
                var covered = new HashSet<string>((product.Roles ?? new List<ProductRole>()).Select(r => r.Role));
                var missing = item.Roles.Select(r => r.Name).Where(r => !covered.Contains(r)).ToArray();
                if (missing.Length > 0) yield return (product, item, missing);
            }
        }
    }

    // Cut 7 (docs/stats-and-power-cut.md): "products author quality, designs author roles." Zero designs
    // declared a role and zero products authored role quality before this command; every field->role table below
    // is the one place that content is decided, so the operator reviews a legible table instead of hand-picking
    // through 51 catalog records. Field names are matched against the concrete behaviour Type they appear on, not
    // by name alone, so "Range" on a launcher's guidance system and "Range" on a mining tool never collide.
    //
    // A stat is only worth pointing at a role if it actually varies with Quality *and* the value moves (Min !=
    // Max) -- Cut 1's flat placeholder stats (min == max, a bare "Heat^1" term the migration used as a harmless
    // non-empty Terms list) carry no observable role-vs-workmanship difference, so authoring a role there would
    // be authoring fiction. Fields the maps below do not mention keep generic quality; the report says why.
    private static readonly Dictionary<string, string> BallisticWeaponRoles = new Dictionary<string, string>
    {
        ["Damage"] = "barrel", ["Range"] = "barrel", ["EffectiveRange"] = "barrel", ["Velocity"] = "barrel", ["Penetration"] = "barrel",
        ["Cooldown"] = "feed mechanism", ["Spread"] = "feed mechanism", ["Heat"] = "feed mechanism",
        ["Visibility"] = "feed mechanism", ["Energy"] = "feed mechanism", ["Count"] = "feed mechanism",
    };

    private static readonly Dictionary<string, string> EnergyWeaponRoles = new Dictionary<string, string>
    {
        ["Damage"] = "focusing array", ["Range"] = "focusing array", ["EffectiveRange"] = "focusing array", ["Velocity"] = "focusing array",
        ["Penetration"] = "focusing array", ["DamageSpread"] = "focusing array",
        ["Energy"] = "power coupling", ["Heat"] = "power coupling", ["ChargeTime"] = "power coupling",
        ["ChargeEnergy"] = "power coupling", ["ChargeHeat"] = "power coupling", ["Cooldown"] = "power coupling",
        ["Spread"] = "power coupling", ["Visibility"] = "power coupling",
    };

    private static readonly Dictionary<string, string> LauncherRoles = new Dictionary<string, string>
    {
        ["Damage"] = "warhead", ["Penetration"] = "warhead", ["DamageSpread"] = "warhead",
        ["LockSpeed"] = "guidance system", ["SensorImpact"] = "guidance system", ["LockAngle"] = "guidance system",
        ["DirectionImpact"] = "guidance system", ["Decay"] = "guidance system", ["Range"] = "guidance system",
        ["MinRange"] = "guidance system",
        ["Cooldown"] = "guidance system", ["Spread"] = "guidance system", ["Visibility"] = "guidance system",
        ["Energy"] = "guidance system", ["Heat"] = "guidance system",
        ["Velocity"] = "thruster",
        // The munition thruster part's own stats. A part's fields are keyed by type and field (RoleKey), because Range
        // and Visibility also name the seeker's and plume's flat stats, which this map must not range.
        ["MunitionThrusterData.Acceleration"] = "thruster", ["MunitionThrusterData.Lateral"] = "thruster",
        ["MunitionThrusterData.MaxSpeed"] = "thruster",
    };

    // How a role map names a behaviour's stat: a munition part's fields by type and field (several parts share a field name
    // with the launcher's own stats), every other behaviour's by field.
    private static string RoleKey(BehaviorData behavior, string field) =>
        behavior is MunitionPartData ? $"{behavior.GetType().Name}.{field}" : field;

    // Warhead and dispenser: a mine layer is a launcher without guidance or thrust, so its stats split between the
    // charge it lays and the mechanism that lays it. ArmingDelay, FuseDelay and Lifetime are timings, not stats.
    private static readonly Dictionary<string, string> MineLayerRoles = new Dictionary<string, string>
    {
        ["Damage"] = "warhead", ["Penetration"] = "warhead", ["DamageSpread"] = "warhead",
        ["Range"] = "dispenser", ["Cooldown"] = "dispenser", ["Spread"] = "dispenser", ["Velocity"] = "dispenser",
        ["Energy"] = "dispenser", ["Heat"] = "dispenser", ["Visibility"] = "dispenser",
    };

    private static readonly Dictionary<string, string> RadiatorRoles = new Dictionary<string, string>
    {
        ["Emissivity"] = "fins", ["WasteHeat"] = "fins",
        ["PumpedHeat"] = "pump", ["EnergyUsage"] = "pump",
        ["ThermalMass"] = "reservoir",
    };

    private static readonly Dictionary<string, string> ReactorRoles = new Dictionary<string, string>
    {
        ["Charge"] = "core", ["Efficiency"] = "core", ["Modifier"] = "core",
        ["OverloadEfficiency"] = "regulator", ["ThrottlingFactor"] = "regulator",
    };

    private static readonly Dictionary<string, string> SensorRoles = new Dictionary<string, string>
    {
        ["Sensitivity"] = "receiver",
        ["PingBoost"] = "emitter", ["PingEnergy"] = "emitter", ["PingRange"] = "emitter",
        ["PingCooldown"] = "emitter", ["InterceptFactor"] = "emission-discipline",
    };

    private static readonly Dictionary<string, string> ThrusterRoles = new Dictionary<string, string>
    {
        ["Thrust"] = "nozzle", ["Visibility"] = "nozzle",
        ["Heat"] = "injector", ["EnergyUsage"] = "injector",
    };

    // A shield's emitter sets how much of a hit it turns, the reservoir how much it can take, the regulator how it spends
    // and recovers energy.
    private static readonly Dictionary<string, string> ShieldRoles = new Dictionary<string, string>
    {
        ["Efficiency"] = "emitter",
        ["Capacity"] = "reservoir",
        ["EnergyUsage"] = "regulator", ["RefillDuration"] = "regulator", ["RestoreDuration"] = "regulator",
    };

    private static readonly Dictionary<string, string> HullShipRoles = new Dictionary<string, string>
    {
        ["CrossSection"] = "plating",
    };

    // Tool designs are not a shared kind the way a laser or a radiator is -- each is its own bespoke gadget, so
    // its role map is keyed by design name rather than by behaviour field, same as the census already treats
    // "Tool" as a catch-all HardpointType. A design with no entry here carries no field with a natural role
    // (Assembly Line, Deep Ore Extractor, Refinery, Shipyard, Surface Ore Extractor carry no PerformanceStat
    // behaviour at all in the current catalog).
    private const string EmissionDiscipline = "emission-discipline";

    private static readonly Dictionary<string, Dictionary<string, string>> ToolRolesByDesign =
        new Dictionary<string, Dictionary<string, string>>
        {
            ["Industrial Thermostatic Heater"] = new Dictionary<string, string>
            {
                ["EnergyDraw"] = "heating element", ["Heat"] = "heating element",
            },
            ["Capacitor"] = new Dictionary<string, string>
            {
                ["Capacity"] = "storage cell", ["Efficiency"] = "converter",
            },
            ["Passive Array"] = new Dictionary<string, string> { ["Multiple"] = "receiver" },
            ["Inspection Scanner"] = new Dictionary<string, string>
            {
                ["Range"] = "scan array", ["ScanTime"] = "scan array", ["InterceptFactor"] = EmissionDiscipline,
            },
        };

    // One Mean / StandardDeviation per maker, applied to every role of a design the maker sells (catalog-growth
    // addenda, "Maker profiles"); the Pirates are middling and inconsistent (pirates-record). Read by ProductLinesCommand too.
    internal static readonly Dictionary<string, (float Mean, float Dev)> MakerProfiles = new Dictionary<string, (float Mean, float Dev)>
    {
        ["Zhestokost"] = (.50f, .08f), ["AU"] = (.50f, .12f), ["Lightsail"] = (.55f, .10f), ["R&D"] = (.60f, .15f),
        ["Lucent"] = (.60f, .15f), ["NiteLife"] = (.55f, .12f), ["Finch"] = (.65f, .20f), ["Alakrita"] = (.60f, .14f),
        ["DME"] = (.55f, .20f), ["Adrasteia"] = (.60f, .10f),
        ["Aya"] = (.50f, .08f), ["Megiddo"] = (.75f, .05f), ["Forge"] = (.45f, .15f),
    };

    private static string KindOf(EquippableItemData item) =>
        item is HullData hull ? $"Hull/{hull.HullType}"
        : item is DockingBayData ? "DockingBay"
        : item is CargoBayData ? "CargoBay"
        : item is WeaponItemData weapon ? $"Weapon/{weapon.HardpointType}"
        : item.HardpointType.ToString();

    // The field->role map for one design, or null when its kind carries no per-part behaviour stat at all
    // (CargoBay, DockingBay, ControlModule, Hull/Station, Hull/Turret -- none of their behaviours read
    // StatSource.Quality today, so there is no natural role to author and the report says so per design).
    private static Dictionary<string, string> RoleMapFor(EquippableItemData item, string kind) =>
        item.Behaviors != null && item.Behaviors.OfType<MineLayerData>().Any() ? MineLayerRoles : kind switch
    {
        "Weapon/Ballistic" => BallisticWeaponRoles,
        "Weapon/Energy" => EnergyWeaponRoles,
        "Weapon/Launcher" => LauncherRoles,
        "Radiator" => RadiatorRoles,
        "Reactor" => ReactorRoles,
        "Sensors" => SensorRoles,
        "Shield" => ShieldRoles,
        "Thruster" => ThrusterRoles,
        _ when kind == "Hull/Ship" => HullShipRoles,
        "Tool" => ToolRolesByDesign.TryGetValue(item.Name, out var byName) ? byName : null,
        _ => null,
    };

    // The field->role map roles-backfill would apply to this design, or null; the catalog tests ask the tool, so they keep no
    // copy of the kinds or the maps.
    public static IReadOnlyDictionary<string, string> RoleMapOf(EquippableItemData item) => RoleMapFor(item, KindOf(item));

    // Whether CB-R1 maps this design's stats to roles.
    public static bool HasRoleMap(EquippableItemData item) => RoleMapOf(item) != null;

    private static HashSet<GameCult.Caching.CultRecordKey> SoldDesigns(IEnumerable<FactionProductData> products) =>
        new HashSet<GameCult.Caching.CultRecordKey>(products.Select(p => p.Design.Key));

    // Some docking bay fits every station hull, which LoadoutGenerator.GenerateStationLoadout requires.
    // Models the rule the game applies: an interior cell is usable when no gear occupies it, empty hardpoint
    // cells included. Reports both the empty hull and the case where every hardpoint is already filled, because
    // generation equips hardpoint gear first and only the first of those is guaranteed.
    private static int StationFit()
    {
        using var db = AetherDb.OpenBooted();
        var bays = db.Cache.GetAll<DockingBayData>().ToArray();
        var failures = 0;
        foreach (var hull in db.Cache.GetAll<HullData>().Where(h => h.HullType == HullType.Station))
        {
            var empty = new Shape(hull.Shape.Width, hull.Shape.Height);
            foreach (var v in hull.InteriorCells.Coordinates) empty[v] = true;

            var hardpointsFilled = new Shape(hull.Shape.Width, hull.Shape.Height);
            foreach (var v in hull.InteriorCells.Coordinates) hardpointsFilled[v] = true;
            foreach (var hardpoint in hull.Hardpoints)
                foreach (var v in hardpoint.Shape.Coordinates)
                    hardpointsFilled[hardpoint.Position + v] = false;

            var onEmpty = bays.Where(b => b.Shape.FitsWithin(empty, out _, out _)).Select(b => b.Name).ToArray();
            var onFilled = bays.Where(b => b.Shape.FitsWithin(hardpointsFilled, out _, out _)).Select(b => b.Name).ToArray();
            if (onEmpty.Length == 0) failures++;
            Console.WriteLine($"{hull.Name}: empty hull fits [{string.Join(", ", onEmpty)}], every hardpoint filled fits [{string.Join(", ", onFilled)}]");
            if (onEmpty.Length > 0 && onFilled.Length == 0)
                Console.WriteLine("    depends on hardpoint gear leaving cells free; generation can still fail here");
        }
        return failures;
    }

    // Every hardpoint on every hull the game boots (the shipped catalog with GameData/Mods composed in), and which designs
    // can fill it. Fit is loose (HardpointData.Takes: a design of the mount's type whose shape lies within the mount's cells,
    // at its rotation), so a smaller design serves a larger mount. A hardpoint no product sells a design for is gear the game
    // cannot place; the count is UnfillableHardpoints', and so is the exit code.
    private static int HardpointFit()
    {
        using var db = AetherDb.OpenBooted();
        var designs = db.Cache.GetAll<EquippableItemData>().ToArray();
        var sold = SoldDesigns(db.Cache.GetAll<FactionProductData>());
        foreach (var hull in db.Cache.GetAll<HullData>().OrderBy(h => h.HullType).ThenBy(h => h.Name, StringComparer.Ordinal))
        {
            Console.WriteLine($"\n{hull.Name} ({hull.HullType}):");
            foreach (var hardpoint in hull.Hardpoints.OrderByDescending(h => h.Shape.Coordinates.Length))
            {
                var cells = hardpoint.Shape.Coordinates.Length;
                var matches = designs.Where(hardpoint.Takes).ToArray();
                var soldMatches = matches.Where(m => sold.Contains(db.Cache.RefOf(m).Key)).ToArray();
                Console.WriteLine($"  {hardpoint.Type,-14} {cells,2} cells: {matches.Length} designs match, {soldMatches.Length} sold" +
                    (matches.Length == 0 ? "   <- no design of that size" : soldMatches.Length == 0 ? "   <- designs exist but no product sells them" : ""));
                foreach (var match in matches)
                    Console.WriteLine($"      {match.Name,-28} {match.Shape.Coordinates.Length} cells" +
                        (sold.Contains(db.Cache.RefOf(match).Key) ? "" : "  (unsold)"));
            }
        }
        var unfillable = UnfillableHardpoints(db.Cache);
        foreach (var line in unfillable) Console.WriteLine($"unfillable: {line}");
        Console.WriteLine($"\n{unfillable.Count} hardpoints no product can fill");
        return unfillable.Count;
    }

    // One line per hull hardpoint no design a product sells Takes, by hull type, then name, then position: the census the
    // hardpoint-fit command prints and HardpointFitTests pins, over whatever catalog it is given.
    public static IReadOnlyList<string> UnfillableHardpoints(CultCache cache)
    {
        var sold = SoldDesigns(cache.GetAll<FactionProductData>());
        var offered = cache.GetAll<EquippableItemData>().Where(design => sold.Contains(cache.RefOf(design).Key)).ToArray();
        return cache.GetAll<HullData>()
            .OrderBy(h => h.HullType).ThenBy(h => h.Name, StringComparer.Ordinal)
            .SelectMany(hull => hull.Hardpoints
                .Where(hardpoint => !offered.Any(hardpoint.Takes))
                .OrderBy(hardpoint => hardpoint.Position.x).ThenBy(hardpoint => hardpoint.Position.y)
                .Select(hardpoint => $"{hull.Name} ({hull.HullType}) {hardpoint.Type} {hardpoint.Shape.Width}x{hardpoint.Shape.Height} at ({hardpoint.Position.x},{hardpoint.Position.y})"))
            .ToArray();
    }

    // The parsed shape of the settings asset, for checking where sequence items actually landed.
    private static int SettingsDump()
    {
        var authored = AuthoredSettings.Load(AetherDb.FindRoot());
        authored.Dump("CastBackgroundSettings", 2);
        Console.WriteLine();
        authored.Dump("GameplaySettings", 2);
        return 0;
    }

    // What the authored settings asset actually yields, so a fixture using it can be trusted before it reports
    // anything about galaxies. Prints the values that matter to generation and every field it could not place.
    private static int Settings()
    {
        var authored = AuthoredSettings.Load(AetherDb.FindRoot());

        var background = authored.Read<SectorBackgroundSettings>("CastBackgroundSettings");
        var zones = authored.Read<ZoneGenerationSettings>("ZoneSettings");
        var gameplay = authored.Read<GameplaySettings>("GameplaySettings");

        Console.WriteLine($"background: frequency {background.NoiseFrequency}, amplitude {background.NoiseAmplitude}, " +
            $"cloud exponent {background.CloudExponent}, density at centre {background.CloudDensity(new float2(.5f)):0.000}");
        Console.WriteLine($"zones: sun mass {zones.SunMass}, planet mass {zones.PlanetMass}, satellite passes {zones.SatellitePasses}, " +
            $"belt probability {zones.BeltProbability}");
        Console.WriteLine($"  zone radius curve {zones.ZoneRadius?.Minimum}-{zones.ZoneRadius?.Maximum} exponent {zones.ZoneRadius?.Exponent}");
        Console.WriteLine($"  sub zone count {zones.SubZoneCount?.Minimum}-{zones.SubZoneCount?.Maximum} exponent {zones.SubZoneCount?.Exponent}");
        Console.WriteLine($"gameplay: weapon groups {gameplay.WeaponGroupCount}, shutdown performance {gameplay.DefaultEntitySettings?.ShutdownPerformance}");
        Console.WriteLine($"  tiers: {string.Join(", ", (gameplay.Tiers ?? new RarityTier[0]).Select(t => $"{t.Name} q{t.Quality}"))}");
        Console.WriteLine($"  price modifier {gameplay.QualityPriceModifier?.Minimum}-{gameplay.QualityPriceModifier?.Maximum} exponent {gameplay.QualityPriceModifier?.Exponent}");

        // Assert counts, not non-null: an empty array reads as populated and would make every number a fixture
        // reports downstream a fiction. These are the authored values as of the asset read above.
        var missing = new List<string>();
        if (zones.ZoneRadius == null || zones.ZoneRadius.Maximum <= 0) missing.Add("ZoneSettings.ZoneRadius");
        if (zones.SubZoneCount == null || zones.SubZoneCount.Maximum <= 0) missing.Add("ZoneSettings.SubZoneCount");
        if (gameplay.Tiers == null || gameplay.Tiers.Length != 5) missing.Add($"GameplaySettings.Tiers (expected 5, got {gameplay.Tiers?.Length ?? 0})");
        else if (gameplay.Tiers.Any(t => string.IsNullOrEmpty(t.Name) || t.Quality <= 0)) missing.Add("GameplaySettings.Tiers (a tier parsed without a name or quality)");
        if (gameplay.DefaultEntitySettings == null) missing.Add("GameplaySettings.DefaultEntitySettings");
        if (gameplay.QualityPriceModifier == null || gameplay.QualityPriceModifier.Maximum <= 0) missing.Add("GameplaySettings.QualityPriceModifier");

        Console.WriteLine($"\n{authored.Unplaced.Count} fields in the asset had nowhere to go");
        foreach (var field in authored.Unplaced.Take(20)) Console.WriteLine($"  {field}");
        Console.WriteLine($"{missing.Count} settings generation needs came back unset");
        foreach (var field in missing) Console.WriteLine($"  {field}");
        return missing.Count;
    }

    // Every CultRecordRef in the catalog that resolves to nothing, as "<record> <DeclaringType.Member> -> <key>".
    // Each "clear <DeclaringType.Member>" argument unsets that member's dangling refs, or removes that dictionary's
    // dangling keys (a faction's BossLoadout member clears boss references that name no Loadout). Dry
    // run unless passed "apply", which alone opens the catalog writable and lands every changed record in one commit.
    private static int Dangling(string[] args)
    {
        var apply = args.Contains("apply");
        var clear = new HashSet<string>(args.Select((arg, i) => (arg, i))
            .Where(p => p.arg == "clear" && p.i + 1 < args.Length)
            .Select(p => args[p.i + 1]));
        using var db = AetherDb.OpenShipped(catalogWritable: apply);

        var changed = new List<(object Document, CultRecordKey Key)>();
        var found = 0;
        foreach (var stored in db.Cache.AllStoredDocuments.OrderBy(s => NameOf(s.Document) ?? s.Key.Value, StringComparer.Ordinal))
        {
            var name = NameOf(stored.Document) ?? stored.Key.Value;
            var cleared = 0;
            foreach (var dangling in DanglingRefs(db.Cache, stored.Document, new HashSet<object>(System.Collections.Generic.ReferenceEqualityComparer.Instance)))
            {
                found++;
                var member = $"{dangling.Field.DeclaringType.Name}.{dangling.Field.Name}";
                var clearing = clear.Contains(member);
                Console.WriteLine($"{name} {member} -> {dangling.Key}{(clearing ? "   (cleared)" : "")}");
                if (!clearing) continue;
                dangling.Clear();
                cleared++;
            }
            if (cleared > 0) changed.Add((stored.Document, stored.Key));
        }

        Console.WriteLine($"\n{found} dangling refs");
        if (changed.Count == 0) return 0;
        if (!apply)
        {
            Console.WriteLine($"Dry run. Pass \"apply\" to land {changed.Count} changed records.");
            return 0;
        }

        // F7 (docs/stats-and-power-cut.md, Soul pass 2026-09-19): this repair must preserve the record's existing
        // key, which the validating CultRecordRefs.Upsert extension does not support (see AetheriaStores.cs's own
        // Validate comment) -- so it calls the same validation directly, right before the identity-preserving
        // write, instead of writing raw and unvalidated the way this line used to.
        foreach (var (document, _) in changed) CultRecordRefs.Validate(document);
        db.Cache.Commit(batch =>
        {
            foreach (var (document, key) in changed) batch.Upsert(document.GetType(), document, key);
        });
        Console.WriteLine($"Landed {changed.Count} changed records in Aetheria.cc");
        return 0;
    }

    private sealed record DanglingRef(FieldInfo Field, CultRecordKey Key, Action Clear);

    // Walks fields by reflection: plain refs, list and array elements, ref-keyed dictionary keys, and nested
    // [MessagePackObject] and [Union] values. Clearing a list element unsets it; clearing a dictionary key removes it.
    private static IEnumerable<DanglingRef> DanglingRefs(CultCache cache, object value, HashSet<object> seen)
    {
        if (value == null || !seen.Add(value)) yield break;
        foreach (var field in value.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var owner = value;
            var member = field.GetValue(owner);
            if (member == null) continue;
            if (member is ICultRecordRef reference)
            {
                if (Dangles(cache, reference))
                    yield return new DanglingRef(field, reference.Key, () => field.SetValue(owner, Activator.CreateInstance(field.FieldType)));
            }
            else if (member is IDictionary dictionary)
            {
                foreach (var key in dictionary.Keys.Cast<object>().ToArray())
                {
                    if (key is ICultRecordRef keyRef && Dangles(cache, keyRef))
                        yield return new DanglingRef(field, keyRef.Key, () => dictionary.Remove(key));
                    else foreach (var nested in DanglingRefs(cache, key, seen)) yield return nested;
                    if (dictionary.Contains(key))
                        foreach (var nested in DanglingRefs(cache, dictionary[key], seen)) yield return nested;
                }
            }
            else if (member is IList list && !(member is Array { Rank: > 1 }))
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var index = i;
                    if (list[i] is ICultRecordRef elementRef)
                    {
                        if (Dangles(cache, elementRef))
                            yield return new DanglingRef(field, elementRef.Key, () => list[index] = Activator.CreateInstance(elementRef.GetType()));
                    }
                    else if (list[i] != null && IsSerializedObject(list[i].GetType()))
                        foreach (var nested in DanglingRefs(cache, list[i], seen)) yield return nested;
                }
            }
            else if (IsSerializedObject(member.GetType()))
                foreach (var nested in DanglingRefs(cache, member, seen)) yield return nested;
        }
    }

    private static string NameOf(object document) => document.GetType()
        .GetFields(BindingFlags.Instance | BindingFlags.Public)
        .FirstOrDefault(f => f.IsDefined(typeof(CultNameAttribute), true))?.GetValue(document) as string;

    private static bool Dangles(CultCache cache, ICultRecordRef reference) =>
        reference.Key.IsSet() && cache.Get(reference.Key) == null;

    private static bool IsSerializedObject(Type type)
    {
        for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            if (t.IsDefined(typeof(MessagePack.MessagePackObjectAttribute), false) || t.IsDefined(typeof(MessagePack.UnionAttribute), false))
                return true;
        return false;
    }

    // Each faction's generation-critical links and the size of its curated place list. An empty list is not broken:
    // Galaxy.NamePlaces falls back to catalogue designations for a faction without one.
    private static int Factions()
    {
        using var db = AetherDb.OpenBooted();
        var products = db.Cache.GetAll<FactionProductData>().ToArray();
        Console.WriteLine($"{"faction",-26} {"short",-13} {"places",-22} {"boss loadout",-14} {"influence",-9} {"doctrine",-10} products");
        var broken = 0;
        foreach (var faction in db.Cache.GetAll<Faction>().OrderBy(f => f.Name))
        {
            var key = db.Cache.RefOf(faction).Key;
            var loadout = Loadouts.BossOf(db.Cache, faction, out var refusal);
            var boss = refusal == BossRefusal.Unset ? "none" : loadout?.Name ?? "MISSING";
            if (refusal == BossRefusal.Missing) broken++;
            Console.WriteLine($"{faction.Name,-26} {faction.ShortName,-13} {faction.Places.Length,-22} {boss,-14} {faction.InfluenceDistance,-9} {(faction.Doctrine == null ? "none" : faction.Doctrine.EngageOn.ToString()),-10} " +
                products.Count(p => p.Manufacturer.Key.Equals(key)));
        }
        Console.WriteLine($"\n{broken} factions carry a link that would break generation");
        return broken;
    }

    // What the saved run actually holds per zone. A zone carrying orbits but no orbital entities was packed by a
    // generation run that failed partway, and is reused on revisit rather than regenerated, so a fixed generator
    // does not repopulate it.
    private static int Save()
    {
        var path = Path.Combine(AetherDb.FindRoot(), "GameData", "run.cc");
        if (!File.Exists(path))
        {
            Console.WriteLine($"no save at {path}");
            return 0;
        }

        using var db = AetherDb.OpenBooted(withRun: true);

        var run = db.Cache.GetGlobal<SavedGame>();
        if (run?.Zones == null)
        {
            Console.WriteLine("run store holds no SavedGame");
            return 0;
        }

        Console.WriteLine($"{run.Zones.Length} zones, current zone {run.CurrentZone}\n");
        var suspect = 0;
        var crafted = new List<CraftedItemInstance>();
        for (var i = 0; i < run.Zones.Length; i++)
        {
            var zone = db.Cache.Get(run.Zones[i]);
            if (zone?.Contents == null) continue;
            var stations = zone.Contents.Entities.Count(e => e is OrbitalEntityPack);
            var ships = zone.Contents.Entities.Count(e => e is ShipPack);
            var owner = zone.Owner >= 0 && zone.Owner < run.Factions.Length
                ? db.Cache.Get(run.Factions[zone.Owner])?.ShortName ?? "(unknown)"
                : "(none)";
            var packedEmpty = zone.Contents.Orbits.Count > 0 && stations == 0;
            if (packedEmpty) suspect++;
            crafted.AddRange(zone.Contents.Entities.SelectMany(EntitySerializer.Items).OfType<CraftedItemInstance>());
            Console.WriteLine($"  [{i,3}] {zone.Name,-18} owner {owner,-12} orbits {zone.Contents.Orbits.Count,3}  " +
                $"stations {stations,2}  ships {ships,2}{(packedEmpty ? "   <- packed with orbits but no stations" : "")}");
        }

        Console.WriteLine($"\n{suspect} visited zones packed with orbits but no stations");

        // The only headless check of a real played save: does every crafted instance still resolve its lot, and
        // does its Data still equal the lot's Design (the one invariant CreateInstance(int) is meant to hold)?
        var lots = RunSave.Lots(db.Cache);
        var absent = 0;
        var mismatched = 0;
        foreach (var item in crafted)
        {
            if (!lots.Lots.TryGetValue(item.Lot, out var lot)) { absent++; continue; }
            if (!lot.Design.Key.Equals(item.Data.Key)) mismatched++;
        }
        Console.WriteLine($"\n{lots.Lots.Count} lots, {crafted.Count} crafted instances, " +
            $"{absent} instances whose lot is absent, {mismatched} instances whose Data differs from Lot.Design");
        return 0;
    }

    // Runs the real LoadoutGenerator against every hull, so a generation failure reproduces here instead of on a
    // flight to a populated sector. No galaxy, so this covers placement, roles and products but NOT
    // availability filtering or distance weighting, which need a real galaxy. Seeded: a failure repeats.
    private static int Loadout(string[] args)
    {
        var seed = uint.TryParse(args.FirstOrDefault(), out var parsed) ? parsed : 1u;
        using var db = AetherDb.OpenBooted();
        var settings = new GameplaySettings
        {
            DefaultEntitySettings = new EntitySettings(),
            Tiers = new[] { new RarityTier { Name = "Common", Quality = .5f, Color = new float3(1, 1, 1) } },
            QualityPriceModifier = new ExponentialLerp()
        };

        var log = new List<string>();
        // A fixed seed: the catalog command's output must not depend on the clock.
        var itemManager = new ItemManager(1u, db.Cache, new ProvenanceLedger(), settings, log.Add, Path.Combine(db.Root, "GameData", "Mods"));
        var failures = 0;
        var targetingGaps = 0;

        foreach (var hull in db.Cache.GetAll<HullData>().OrderBy(h => h.HullType).ThenBy(h => h.Name))
        {
            var random = new Random(seed);
            var generator = new LoadoutGenerator(ref random, itemManager, null, null, null, .5f);
            log.Clear();
            string outcome;
            try
            {
                var pack = hull.HullType switch
                {
                    HullType.Ship => generator.GenerateShipLoadout(candidate => candidate == hull),
                    HullType.Turret => generator.GenerateTurretLoadout(),
                    _ => generator.GenerateStationLoadout(hull.Kind)
                };
                outcome = pack == null ? "NO LOADOUT (nothing suitable found)" : "ok";
                if (pack == null) failures++;
                if (pack != null && log.Any(l => l.Contains("targeting system available", StringComparison.OrdinalIgnoreCase))) targetingGaps++;
            }
            catch (Exception e)
            {
                outcome = $"THREW {e.GetType().Name}: {e.Message}";
                failures++;
            }

            Console.WriteLine($"{hull.Name,-12} ({hull.HullType,-7}) {outcome}");
            foreach (var line in log.Distinct()) Console.WriteLine($"      {line}");
        }

        // Every station kind each faction can field: the hull it draws and the facilities it carries on its Facility rows (LoadoutGenerator.EquipFacilities).
        foreach (var faction in db.Cache.GetAll<Faction>().OrderBy(f => f.Name, StringComparer.Ordinal))
            foreach (var kind in StationKinds.FieldableKindsOf(db.Cache, faction))
            {
                var random = new Random(seed);
                var generator = new LoadoutGenerator(ref random, itemManager, null, null, faction, .5f);
                var label = $"{faction.Name} / {db.Cache.Get(kind).Name}";
                try
                {
                    var station = EntitySerializer.Unpack(itemManager, null, generator.GenerateStationLoadout(kind));
                    var facilities = station.Equipment.Where(item => item.Data.HardpointType == HardpointType.Facility).Select(item => item.Data.Name).ToArray();
                    Console.WriteLine($"{label,-48} on {station.HullData.Name}: {(facilities.Length == 0 ? "no Facilities" : string.Join(", ", facilities))}");
                }
                catch (Exception e)
                {
                    Console.WriteLine($"{label,-48} THREW {e.GetType().Name}: {e.Message}");
                    failures++;
                }
            }

        Console.WriteLine($"\n{failures} hulls failed to generate a loadout (seed {seed}), {targetingGaps} armed hulls generated with no targeting system (fired unaided)");
        return failures;
    }

    // Read-only: what every weapon design draws per shot (reactor energy, magazine, rounds), so ammunition rulings are audited
    // against the catalog and not against names.
    private static int WeaponAmmo()
    {
        using var db = AetherDb.OpenBooted();
        Console.WriteLine($"{"weapon",-28} {"behaviour",-20} {"energy",-11} {"mag",5} {"reload",6} ammo");
        foreach (var item in db.Cache.GetAll<WeaponItemData>().OrderBy(i => i.Name, StringComparer.Ordinal))
            foreach (var w in item.Behaviors.OfType<WeaponData>())
                Console.WriteLine($"{item.Name,-28} {w.GetType().Name,-20} {w.Energy.Min}-{w.Energy.Max,-6} {w.MagazineSize,5} {w.ReloadTime,6} " +
                    (w.AmmoType.IsSet() ? db.Cache.Get<SimpleCommodityData>(w.AmmoType.Key)?.Name ?? w.AmmoType.Key.Value : "-"));
        return 0;
    }

    // Damage falloff (aetheria-release, damage-curve-fate-ruled): every gun and beam authors an effective range at a
    // fraction of its Range (Min and Max scaled, Terms copied so the effective range wears and heats as the range does)
    // and a damage multiplier at maximum range. Guided weapons, lock weapons and mine layers keep the unauthored
    // defaults (no falloff). The command upserts every weapon design, which is also what drops the retired damage curve
    // (key 7) from the stored records. Idempotent: the values are functions of Range alone. Dry run unless "apply".
    private static int RangeFalloff(string[] args)
    {
        var apply = args.Contains("apply");
        float Option(string name, float fallback)
        {
            var at = Array.IndexOf(args, name);
            return at >= 0 && at + 1 < args.Length ? float.Parse(args[at + 1], System.Globalization.CultureInfo.InvariantCulture) : fallback;
        }
        var fraction = Option("--effective", .5f);
        var end = Option("--end", 0f);
        using var db = AetherDb.OpenShipped(catalogWritable: apply);
        // A record is rewritten only when what it would store differs from what is stored: that is what drops the retired
        // key 7 from a record the command leaves otherwise unchanged, and what makes a second apply change no byte.
        var persisted = CultDocumentMessagePackSerialization.DeserializeSnapshot(File.ReadAllBytes(Path.Combine(db.Root, "GameData", "Aetheria.cc")))
            .Records.ToDictionary(r => r.Key, r => r.Payload);

        Console.WriteLine($"{"weapon",-28} {"behaviour",-20} {"range",9} {"effective",9} {"end",5}");
        var changed = new List<(object Document, CultRecordKey Key)>();
        foreach (var item in db.Cache.GetAll<WeaponItemData>().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            var key = db.Cache.RefOf(item).Key;
            foreach (var weapon in item.Behaviors.OfType<WeaponData>())
            {
                var falls = !(weapon is LockWeaponData || weapon is GuidedWeaponData || weapon is MineLayerData);
                if (falls)
                {
                    weapon.EffectiveRange = new PerformanceStat
                    {
                        Min = weapon.Range.Min * fraction, Max = weapon.Range.Max * fraction,
                        Terms = weapon.Range.Terms.Select(t => new StatTerm { Source = t.Source, Exponent = t.Exponent, Role = t.Role }).ToList()
                    };
                    weapon.DamageAtMaxRange = end;
                }
                Console.WriteLine($"{item.Name,-28} {weapon.GetType().Name,-20} {weapon.Range.Max,9:0.##} {(falls ? weapon.EffectiveRange.Max : float.PositiveInfinity),9:0.##} {weapon.DamageAtMaxRange,5:0.##}");
            }
            if (!persisted[key.Value].SequenceEqual(CultDocumentMessagePackSerialization.SerializeUntyped(item, item.GetType(), db.Cache.Registry)))
                changed.Add((item, key));
        }

        Console.WriteLine($"\n{changed.Count} weapon records to rewrite");
        if (changed.Count == 0) return 0;
        if (!apply)
        {
            Console.WriteLine($"Dry run. Pass \"apply\" to land {changed.Count} records.");
            return 0;
        }
        foreach (var (document, _) in changed) CultRecordRefs.Validate(document);
        db.Cache.Commit(batch =>
        {
            foreach (var (document, key) in changed) batch.Upsert(document.GetType(), document, key);
        });
        Console.WriteLine($"Landed {changed.Count} records in Aetheria.cc");
        return 0;
    }

    // generic-designs: the rename, brand and product-text tables (map: "Generic design names", "Content: brands, flavour and
    // functional text"). Public so the command test reads the same rows the command writes.
    public const string AuthoringNote = " (new text)";

    public static readonly (string Old, string Generic, string Functional)[] Renames =
    {
        ("ClearPath", "Light Machine Gun", "Light ballistic hose: many small rounds at short range."),
        ("6k Shooter", "Slug Rifle", "Single heavy slugs, fired as fast as the trigger."),
        ("Earp", "Long Slug Rifle", "A lighter slug rifle with the longest ballistic reach."),
        ("DeathCluster", "Cluster Cannon", "Medium shotgun: a heavy volley of pellets."),
        ("pretty pretty bang bang", "Charged Scattergun", "Ballistic shotgun that charges for a heavier volley."),
        ("Spectra", "Light Laser", "The lightest beam: low damage, quick cycle, long reach."),
        ("FastBlast+-", "Cell Blaster", "Rapid energy bursts fed by cells that cut its reactor draw."),
        ("ColdFire", "Long Laser", "Heavy small beam: slow, hard-hitting, long reach."),
        ("CShot RainbowLite Lazer", "Heavy Beam Laser", "The heaviest beam: nine cells, enormous damage and reach."),
        ("ChargeBlast+-", "Charged Blaster", "One charged knockout shot."),
        ("ChargeBlast SG", "Charged Scatter Blaster", "Charged energy shotgun."),
        ("plight", "Lightning Projector", "Charged chain lightning."),
        ("GT 3K", "Guided Missile Launcher", "Fires guided missiles."),
        ("LRMM72", "Long-Range Missile Rack", "Large missile rack for long engagements."),
        ("SRMM72", "Short-Range Missile Rack", "Extra-large rack of short-range missiles."),
        ("pswarm", "Swarm Rocket Pod", "Dumbfire rockets in a swarm."),
        ("scorched void policy", "Incendiary Rocket Pod", "Incendiary dumbfire rockets."),
        ("Arctica", "Adaptive Radiator", "Radiator whose output scales widely with conditions."),
        ("Iapyx", "Radiator", "Standard two-cell radiator."),
        ("Skiron", "Long Radiator", "Four-cell radiator with a large surface."),
        ("OK Disperser", "Heat Pump", "Moves heat to where it can be shed."),
        ("cold like my heart", "Cryogenic Heat Pump", "Heavy heat pump that drives temperatures far down."),
        ("Core Power", "Compact Reactor", "Small reactor."),
        ("Manhattan", "Heavy Reactor", "Large three-by-three reactor."),
        ("Notorious", "High-Yield Reactor", "Large reactor with a wide output range."),
        ("Vulcan", "Ring Reactor", "Ring-shaped reactor, four by four."),
        ("MoveOnPro", "Muon Fusion Reactor", "Compact fusion reactor that draws a reservoir."),
        ("Core Power Station Reactor", "Station Reactor", "A reactor sized for a station's core."),
        ("Manhattan Station Reactor", "Heavy Station Reactor", "A heavy reactor sized for a station's core."),
        ("Notorious Station Reactor", "High-Yield Station Reactor", "A high-yield reactor sized for a station's core."),
        ("Vulcan Station Reactor", "Ring Station Reactor", "A ring reactor sized for a station's core."),
        ("MoveOnPro Station Reactor", "Muon Fusion Station Reactor", "A muon fusion reactor sized for a station's core."),
        ("RevvITup 2.0", "High-Thrust Drive", "Large drive: huge thrust, little torque."),
        ("deep space burnout", "Burn Drive", "Large drive that runs very hot."),
        ("Talaria", "Rugged Drive", "Two-cell working drive."),
        ("Victoire", "Racing Drive", "Feather-light two-cell drive with extreme response."),
        ("The Bat", "Sensor Array", "Two-by-two long-range sensor array."),
        ("not if i see you first", "Compact Sensor", "One-cell sensor."),
        ("PotaT+-", "Capacitor", "Stores charge for burst draw."),
        ("SafeStuff II", "Secure Cargo Bay", "Three-by-three secured hold."),
        ("Store-All Enterprise Edition", "Large Cargo Bay", "Six-by-six hold."),
        ("Store-All Plus", "Cargo Bay", "Two-by-two hold."),
        ("Store-All Plus Mini", "Small Cargo Bay", "One-cell hold."),
    };

    public static readonly (string Design, string Maker, string OldProduct, string Brand, string Text, string DesignText)[] Brands =
    {
        ("Autocannon", "Zhestokost", "Autocannon", "Hammerfall",
            "The rounds fall steadily, and they do not stop until the work is done.",
            "Belt-fed cannon: a steady stream of rounds at long reach."),
        ("Cockpit 2x2", "Lightsail", "Cockpit 2x2", "Wheelhouse",
            "Every Lightsail captain's favourite chair. The view comes standard.",
            "Two-by-two crew cockpit."),
        ("Industrial Thermostatic Heater", "Lightsail", "Industrial Thermostatic Heater", "Hearth",
            "A warm hold, a warm crew, and a warm welcome at the cold end of the run.",
            "Turns reactor power into heat to keep the hull warm."),
        ("Medium Drive", "Lightsail", "Medium Drive", "Steady Haul",
            "Keeps you going and going and going...",
            "Mid-sized working drive."),
        ("Small Drive", "Lightsail", "Small Drive", "Short Hop",
            "Dock to dock, and not a metre further than the manifest says.",
            "Small working drive."),
        ("Turret Control Module", "AU", "Turret Control Module", "Watchtower",
            "Point it at the dark and get back to work. It keeps watch.",
            "Control module for a station turret."),
        ("Medium Docking Bay", "AU", "Medium Docking Bay", "Open Berth",
            "Room for a friend, a customer or a tug. We don't ask which.",
            "Docking bay for mid-sized ships."),
        ("Mine Launcher", "DME", "Mine Launcher", "parting gift",
            "we were never here/ but we left you something/ it's waiting where we were",
            "Lays a drifting proximity mine that arms after two seconds."),
    };
}
