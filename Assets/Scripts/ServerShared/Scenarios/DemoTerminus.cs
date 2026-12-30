using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using static CultMath.math;
using static ItemRotation;
using float2 = CultMath.float2;

// The demo: one gate, one region and one boss, with a fixed cast. The Pirates are the protagonist's ostensible
// employer, Zhestokost the antagonist whose home is the boss zone and the exit, Lucent Media and Aeronautics Unlimited
// the neutrals. A galaxy of that cast at half influence; the player, who is not a Pirate, flies the authored Longinus of
// Starter, the same fit on every seed (ruling demo-start-hull-longinus). Its entrance holds two stations on every seed: Aeronautics Unlimited's Zenith trade hub and the Pirates' refinery.
public sealed class DemoTerminus : Scenario
{
    public static readonly GalaxyCast Cast = new GalaxyCast
    {
        ProtagonistFaction = "Pirates",
        AntagonistFaction = "Zhe",
        BufferFaction = "Luc",
        NeutralFactions = new[] { "Aero" },
        QuestFaction = null,
        ZoneCount = 64,
        LinkDensity = .5f,
        InfluenceScale = .5f
    };

    // Zenith (ruling demo-zenith-ore-depot) and the Pirates' processing station (ruling demo-processing-station-buys-ore),
    // named from the cast so the cast and the orders cannot drift.
    public override IReadOnlyList<EntranceStationOrder> EntranceStations { get; } = new[]
    {
        new EntranceStationOrder(Cast.NeutralFactions[0], "trade-hub"),
        new EntranceStationOrder(Cast.ProtagonistFaction, "processing")
    };

    public override bool BuysSorties(OrbitalEntity station) => station.Kind.Key.Equals(StationKindData.KeyOf("processing"));

    public override bool HasEntrancePreference => true;

    public const double EntranceMinSortieYield = 20.0;

    public override IEnumerable<GalaxyZone> EntranceCandidates(Galaxy galaxy)
    {
        var proHome = galaxy.HomeZones.TryGetValue(galaxy.ResolveFaction(Cast.ProtagonistFaction), out var home) ? home : null;
        var antagonist = galaxy.Antagonist;
        var homes = new HashSet<GalaxyZone>(galaxy.HomeZones.Values);
        var bosses = new HashSet<GalaxyZone>(galaxy.BossZones.Values);
        bool SafeRing(GalaxyZone z) =>
            z.AdjacentZones.All(n => (antagonist == null || n.Owner != antagonist) && !bosses.Contains(n) && n != galaxy.Exit);

        return galaxy.Zones
            .Where(z => z.Owner == null && z != galaxy.Exit && !homes.Contains(z) && !bosses.Contains(z) && SafeRing(z))
            .OrderBy(z => z == galaxy.Entrance ? 0 : 1)
            .ThenBy(z => proHome != null && z.Distance != null && z.Distance.TryGetValue(proHome, out var d) ? d : int.MaxValue)
            .ThenBy(z => System.Array.IndexOf(galaxy.Zones, z));
    }

    public override bool QualifiesEntrance(Galaxy galaxy, Zone zone, ItemManager itemManager)
    {
        if (zone.AsteroidBelts.Count == 0) return false;
        var catalog = itemManager.ItemData;
        var rig = StarterRig(itemManager, zone);
        if (rig == null) return false;

        var processingKind = catalog.Get<StationKindData>(StationKindData.KeyOf("processing"));
        if (processingKind == null) return false;
        var groundRaw = Deposits.Of(zone, catalog).Where(e => e.amount > 0f).Select(e => e.design).ToHashSet();
        var refinable = new HashSet<CultRecordKey>();
        foreach (var facilityRef in processingKind.Facilities)
        {
            if (Tooling.IsRawDesign(catalog, facilityRef.Key)) continue;
            foreach (var recipe in Tooling.BookOf(catalog, facilityRef.Key))
            {
                if (!recipe.Inputs.Concat(recipe.Upkeep).All(i => groundRaw.Contains(i.Commodity.Key))) continue;
                var roles = Recipes.RoleInputsOf(catalog, recipe);
                if (roles.Count == 0 || !roles.All(r => Recipes.Fillers(catalog, r.Name).Any(groundRaw.Contains))) continue;
                foreach (var role in roles)
                    foreach (var filler in Recipes.Fillers(catalog, role.Name))
                        if (groundRaw.Contains(filler) && FieldKinds.IsOre(catalog, catalog.Get(new CultRecordRef<ItemData>(filler))))
                            refinable.Add(filler);
            }
        }
        if (refinable.Count == 0) return false;

        var anyRichBelt = false;
        foreach (var beltKey in zone.AsteroidBelts.Keys)
        {
            var sortie = Deposits.SortieOf(zone, beltKey, catalog, itemManager.GameplaySettings, rig.Value);
            if (!(sortie.Sum(e => e.units) > 0.0)) return false;
            if (sortie.Where(e => refinable.Contains(e.ore)).Sum(e => e.units) >= EntranceMinSortieYield)
                anyRichBelt = true;
        }
        return anyRichBelt;
    }

    public override void EnsureEntrance(Galaxy galaxy, ZonePack pack, ZoneGenerationSettings zoneSettings, PlanetSettings planetSettings, ItemManager itemManager)
    {
        var catalog = itemManager.ItemData;
        var metallic = catalog.GetAll<FieldKindData>()
            .FirstOrDefault(k => string.Equals(k.Name, "Metallic", System.StringComparison.OrdinalIgnoreCase));
        var kindRef = metallic != null ? catalog.RefOf(metallic) : default;
        ZoneGenerator.PlaceSunLitBelt(catalog, pack, galaxy.Seed, galaxy.Entrance, zoneSettings, planetSettings, kindRef);
    }

    private static Deposits.SortieRig? StarterRig(ItemManager itemManager, Zone probeZone)
    {
        var scratchItems = new ItemManager(1u, itemManager.ItemData, new ProvenanceLedger(), itemManager.GameplaySettings, _ => { });
        var scratchStage = new ScenarioStage(scratchItems, probeZone, null);
        var fit = Starter(scratchStage);
        if (fit == null) return null;
        var player = scratchStage.Player(fit, float2.zero);
        return player == null ? (Deposits.SortieRig?) null : Deposits.RigOf(player);
    }

    public override string Name => "Terminus (Demo)";
    public override string Id => "demo-terminus";
    public override string Brief => "One gate, one region, one boss. Allied: the Pirates. Opposed: Zhestokost. " +
                                    "Neutral: Lucent Media and Aeronautics Unlimited.";

    // The quality of every lot of the starter: a sim-tuned knob (economy-numbers-are-sim-tuned-knobs), repair scales with it.
    public const float StarterQuality = .5f;

    // The demo player's ship (ruling demo-start-hull-longinus, read by economy-is-never-faked: an authored fit, no random draw):
    // the Longinus with its Light Lasers on the two Energy mounts, since a Cell Blaster there is ammunition-fed and the starter
    // mines with its lasers. Everything else is the design the generator gives every seed, by product, at the generator's cells.
    public static ScenarioFit Starter(ScenarioStage stage) => stage.Fit("Longinus", StarterQuality,
        ("Wheelhouse", int2(2, 6), None), // Cockpit 2x2
        ("True North", int2(1, 0), Reversed), // Large Drive
        ("True North", int2(3, 0), Reversed), // Large Drive
        ("Hestia", int2(2, 4), None), // Compact Reactor
        ("Homer", int2(0, 5), None), // Guided Missile Launcher
        ("Homer", int2(5, 5), None), // Guided Missile Launcher
        ("Stagecoach", int2(2, 14), CounterClockwise), // Medium Drive
        ("Stagecoach", int2(3, 14), Clockwise), // Medium Drive
        ("Spotlight", int2(1, 8), None), // Light Laser
        ("Spotlight", int2(4, 8), None), // Light Laser
        ("Iapyx", int2(2, 2), CounterClockwise), // Radiator
        ("Iapyx", int2(3, 2), Clockwise), // Radiator
        ("not if i see you first", int2(3, 10), None), // Compact Sensor
        ("PotaT+-", int2(1, 5), None), // Capacitor
        ("👀🎯", int2(1, 6), None), // Targeting Computer
        ("Space Tractor", int2(1, 7), None), // Tractor Beam
        ("Pithos", int2(2, 8), None)); // Cargo Bay

    public override Galaxy Generate(GalaxyStage stage)
    {
        var galaxy = stage.Cast(Cast);
        galaxy.PlaceGate(galaxy.ResolveFaction(Cast.AntagonistFaction));
        return galaxy;
    }

    public override void Stage(ScenarioStage stage)
    {
        var galaxy = stage.Galaxy;
        var pirates = galaxy.ResolveFaction(Cast.ProtagonistFaction);
        galaxy.FactionRelationships[pirates] = FactionRelationship.Friendly;
        galaxy.FactionRelationships[galaxy.ResolveFaction(Cast.AntagonistFaction)] = FactionRelationship.Hated;
        galaxy.FactionRelationships[galaxy.ResolveFaction(Cast.BufferFaction)] = FactionRelationship.Neutral;
        foreach (var neutral in Cast.NeutralFactions)
            galaxy.FactionRelationships[galaxy.ResolveFaction(neutral)] = FactionRelationship.Neutral;
        var player = stage.Player(Starter(stage), float2.zero);
        if (player == null) return; // the stage names why

        // Zenith's silo buys the ores the refinery's gear draws (ruling demo-zenith-ore-depot), by a standing order to the
        // refinery, and a hauler of Zenith's faction carries it (ore-haul-run).
        var zenith = stage.Station("trade-hub");
        var refinery = stage.Station("processing");
        if (refinery == null) return;
        var items = refinery.ItemManager;
        // The refinery starts tooled for the metal of the main ore the entrance's ground can feed (ruling demo-refinery-entrance-ore): the one
        // staged exception to Tooling.Deal, which keeps a unit already tooled, so the first sorties sell where they mine. Tooling picks the ore;
        // the haul order below then carries the ores that recipe takes.
        Tooling.ToolForGround(refinery, stage.Arena, Deposits.RigOf(player));
        var ores = StationWants.Of(refinery).Where(good => FieldKinds.IsOre(items.ItemData, items.ItemData.Get(new CultRecordRef<ItemData>(good))))
            .OrderBy(good => good.Value, System.StringComparer.Ordinal).Select(good => new CultRecordRef<ItemData>(good));
        stage.HaulOrder("demo-terminus-ore", zenith, refinery, ores, "scenario:demo-terminus");
        // Interim scaffolding (economy-is-never-faked): the hauler's draw is deleted when an Aeronautics Unlimited shipyard in the
        // region's chain (demo-chain-spans-the-region) builds it.
        stage.Hauler(stage.Generated(null, zenith.Faction), "demo-terminus-ore", stage.Arena.GetOrbitPosition(zenith.OrbitData));
    }
}
