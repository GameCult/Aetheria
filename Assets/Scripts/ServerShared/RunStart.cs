using System;
using System.Collections.Generic;
using System.Linq;
using Random = CultMath.Random;

// The owner of a new run (docs/scenarios-cut.md, R.4). Every new run is a scenario: RunStart generates its galaxy,
// generates its arena (the galaxy's entrance zone) under the scenario's Ambient rule, and admits what the scenario
// stages through Zone.Admit, all of it or none of it. A scenario only declares; nothing else generates a new run's
// galaxy, generates or admits its player, or chooses its hull or faction. It holds no Unity type.
public static class RunStart
{
    public sealed class Staged
    {
        public Ship Player;
        public int Credits;                       // the run's starting credits, as the scenario left them
        public List<Entity> Entities;             // what the scenario placed besides the player, in its order
    }

    // The scenario's galaxy, at the scenario's seed or, when that is zero, the clock's.
    public static Galaxy Generate(Scenario scenario, GalaxyStage stage)
    {
        stage.SeedFrom(scenario);
        return scenario.Generate(stage) ?? throw new InvalidOperationException($"Scenario {scenario.Name} generated no galaxy.");
    }

    public static ZonePack GenerateArena(ItemManager itemManager, ZoneGenerationSettings zoneSettings, PlanetSettings planetSettings, Galaxy galaxy, Scenario scenario)
    {
        if (!scenario.HasEntrancePreference)
        {
            SeedItems(itemManager, galaxy, ArenaStep);
            return galaxy.Entrance.PackedContents = ZoneGenerator.GenerateZone(
                itemManager, zoneSettings, planetSettings, galaxy, galaxy.Entrance, scenario.EntranceStations, scenario.Ambient);
        }

        var initial = galaxy.Entrance;
        var cache = itemManager.ItemData;
        GalaxyZone firstCandidate = null;
        GalaxyZone chosen = null;
        foreach (var candidate in scenario.EntranceCandidates(galaxy))
        {
            if (candidate == null) continue;
            firstCandidate ??= candidate;
            var probePack = ZoneGenerator.GenerateZoneBodies(cache, zoneSettings, planetSettings, galaxy, candidate);
            var probeZone = new Zone(itemManager, planetSettings, probePack, candidate, galaxy);
            var qualifies = scenario.QualifiesEntrance(galaxy, probeZone, itemManager);
            foreach (var body in probePack.Planets) cache.Remove(body.Key);
            foreach (var orbit in probePack.Orbits) cache.Remove(orbit.Key);
            if (qualifies)
            {
                chosen = candidate;
                break;
            }
        }

        var qualified = chosen != null;
        chosen ??= firstCandidate ?? initial;
        if (chosen != galaxy.Entrance) galaxy.SetEntrance(chosen);

        var step = chosen == initial ? ArenaStep : RegionStep + (uint) Array.IndexOf(galaxy.Zones, chosen);
        SeedItems(itemManager, galaxy, step);
        var pack = ZoneGenerator.GenerateZone(
            itemManager, zoneSettings, planetSettings, galaxy, chosen, scenario.EntranceStations, scenario.Ambient);
        if (!qualified)
            scenario.EnsureEntrance(galaxy, pack, zoneSettings, planetSettings, itemManager);
        return chosen.PackedContents = pack;
    }

    // The arena's live Zone, which staging needs before the rest of the region exists. Idempotent.
    public static Zone BuildArena(ItemManager itemManager, PlanetSettings planetSettings, Galaxy galaxy) =>
        Live(itemManager, planetSettings, galaxy, galaxy.Entrance);

    // The one owner of whether a zone of the run exists: every zone, in index order, has a generation snapshot and a live
    // Zone. A zone draws its items from the run seed and its index alone (RegionStep), so the order zones are generated
    // in, or whether the rest were generated at all, moves none of them. A fresh run generates every zone but its arena
    // (GenerateArena's); a saved run generates only a zone it holds neither a Zone nor a pack for. Idempotent, and ambient: only the
    // arena takes the scenario's orders and Ambient rule. RegionClock advances the zones the player is not in.
    // SCAFFOLDING (ruling economy-is-never-faked): GenerateZone conjures every zone's station stock and loadouts (the
    // generated station gear, hardpoint fit, facilities, consumable stock, and the ships and turrets of its ambient
    // populace). This makes them exist across the whole region from tick zero; they stay until the production that should
    // supply them exists, and follow-up conjuring-site-deletions deletes them.
    // `progress` hears "Materializing zones: k of n" as each zone is reached, the loading screen's last long step.
    public static void Materialize(ItemManager itemManager, ZoneGenerationSettings zoneSettings, PlanetSettings planetSettings, Galaxy galaxy,
        Action<string> progress = null)
    {
        for (var i = 0; i < galaxy.Zones.Length; i++)
        {
            progress?.Invoke($"Materializing zones: {i + 1} of {galaxy.Zones.Length}");
            var zone = galaxy.Zones[i];
            if (zone.Contents == null && zone.PackedContents == null)
            {
                SeedItems(itemManager, galaxy, RegionStep + (uint) i);
                zone.PackedContents = ZoneGenerator.GenerateZone(itemManager, zoneSettings, planetSettings, galaxy, zone);
            }
            Live(itemManager, planetSettings, galaxy, zone);
        }
    }

    // The region's tooling and standing haul legs, seeded once a run is generated and never on Continue (tooling is saved on the units,
    // orders are run documents and haulers live in zone packs): the items stream is the legs' own (LegStep); Tooling.Deal tools the
    // processing units where their faction's mines feed them and fits each station's role bays to it, then RegionLegs writes the
    // orders and admits the haulers, whose legs follow the tooled Makes and Consumed.
    internal static void SeedLegs(ItemManager itemManager, Galaxy galaxy)
    {
        SeedItems(itemManager, galaxy, LegStep);
        Tooling.Deal(itemManager, galaxy);
        RegionLegs.Seed(itemManager, galaxy);
    }

    // The pack is the Zone's construction input: once the Zone exists the pack is cleared, so nothing reads a stale copy of a
    // zone that has since moved on.
    private static Zone Live(ItemManager itemManager, PlanetSettings planetSettings, Galaxy galaxy, GalaxyZone zone)
    {
        if (zone.Contents != null) return zone.Contents;
        zone.Contents = new Zone(itemManager, planetSettings, zone.PackedContents, zone, galaxy);
        zone.PackedContents = null;
        return zone.Contents;
    }

    // Off-main-thread preparation of a new run: generates and builds the arena, stages the scenario, and materializes
    // the region when staging succeeds. Writes OrbitData, BodyData, and staged HaulOrderData to itemManager.ItemData
    // without touching Unity scene objects; MUST run inside RunSave.Replace/Beside (after any live simulation has been
    // discarded) together with CompleteRunLegs so rollback/replacement owns every written run record.
    public static Staged PrepareRun(ItemManager itemManager, ZoneGenerationSettings zoneSettings, PlanetSettings planetSettings,
        Galaxy galaxy, Scenario scenario, string startingHull, List<string> failures)
    {
        GenerateArena(itemManager, zoneSettings, planetSettings, galaxy, scenario);
        var arena = BuildArena(itemManager, planetSettings, galaxy);
        var staged = Stage(itemManager, arena, scenario, startingHull, failures);
        if (staged == null) return null;
        Materialize(itemManager, zoneSettings, planetSettings, galaxy, galaxy.Progress);
        return staged;
    }

    // Completion of a prepared run: seeds standing haul legs (writing their run documents to the store)
    // and emits generation's final "Done!" progress mark. Runs inside the same RunSave.Replace/Beside boundary as PrepareRun.
    public static void CompleteRunLegs(ItemManager itemManager, Galaxy galaxy)
    {
        SeedLegs(itemManager, galaxy);
        galaxy.Progress?.Invoke("Done!");
    }

    // What a new run does, in order, for the game and for tests alike: the arena is generated and given its Zone, `enter`
    // makes it the player's zone, the scenario stages, and only a staged scenario has the rest of the region materialized,
    // so a refused start leaves no zone but the arena. Returns null, with the failures listed, when staging fails.
    public static Staged Begin(ItemManager itemManager, ZoneGenerationSettings zoneSettings, PlanetSettings planetSettings,
        Galaxy galaxy, Scenario scenario, string startingHull, List<string> failures, Action enter)
    {
        GenerateArena(itemManager, zoneSettings, planetSettings, galaxy, scenario);
        var arena = BuildArena(itemManager, planetSettings, galaxy);
        enter();
        var staged = Stage(itemManager, arena, scenario, startingHull, failures);
        if (staged == null) return null;
        Materialize(itemManager, zoneSettings, planetSettings, galaxy, galaxy.Progress);
        SeedLegs(itemManager, galaxy);
        galaxy.Progress?.Invoke("Done!"); // generation's last word comes after the last zone exists
        return staged;
    }

    // Runs a start and answers whether it produced a run: null, with the reason in `failures`, when `start` throws or
    // returns nothing. The caller shows the failure and clears its run; nothing past a null may run the game.
    public static Staged Launch(Func<Staged> start, List<string> failures, Action<Exception> log = null)
    {
        Staged staged = null;
        try { staged = start(); }
        catch (Exception exception)
        {
            log?.Invoke(exception);
            failures.Add(exception.Message);
        }
        if (staged == null && failures.Count == 0) failures.Add("the start produced no run");
        return staged;
    }

    // Runs the scenario's Stage, then has the stage admit its player and everything it placed.
    // Returns null, with every failure listed and the arena unchanged,
    // unless the whole scenario staged.
    public static Staged Stage(ItemManager itemManager, Zone arena, Scenario scenario, string startingHull,
        List<string> failures)
    {
        SeedItems(itemManager, arena.Galaxy, StageStep);
        var stage = new ScenarioStage(itemManager, arena, startingHull);
        scenario.Stage(stage);
        var reported = failures.Count;
        failures.AddRange(stage.Failures);
        if (!stage.PlayerPlaced)
            failures.Add("player: the scenario places no player");
        if (failures.Count > reported) return null;
        stage.Admit();
        // The scenario's tooling (the entrance refinery's) decides what the entrance stations need: their bays are fitted here, as Tooling.Deal
        // fits the rest of the region's.
        Tooling.FitBays(itemManager, arena.Galaxy, arena.Entities.OfType<OrbitalEntity>().Where(entity => entity.Kind.IsSet() && entity.Faction != null).ToList(), station => scenario.BuysSorties(station) ? Deposits.RigOf(stage.PlayerShip) : (Deposits.SortieRig?) null);
        return new Staged { Player = stage.PlayerShip, Credits = stage.Credits, Entities = stage.Placed.Select(placed => placed.Entity).ToList() };
    }

    // A new run's item draws (each lot's quality, each generated fit) come from its galaxy's seed, not the process clock,
    // so a fixed seed fixes the arena's gear and the player's fit. Each step draws its own stream, so whatever runs
    // between them (populating the level) cannot shift it.
    private static void SeedItems(ItemManager itemManager, Galaxy galaxy, uint step) =>
        itemManager.Random = new Random(ItemSeed(galaxy, step));

    // The steps of a run that draw items: generating its arena, staging its scenario, continuing a saved run, and generating each zone of the region.
    public const uint ArenaStep = 1;
    public const uint StageStep = 2;
    public const uint ContinueStep = 3;
    // The region's standing haul legs (RegionLegs.Seed): its own stream, clear of the steps above and of RegionStep, so seeding moves no zone's items.
    public const uint LegStep = 4;

    // Zone i of the region draws its items from ItemSeed(galaxy, RegionStep + i). It sits clear of the steps above, since
    // zone indices start at 0 and the steps end at ContinueStep (3): no zone's stream is another step's.
    public const uint RegionStep = 0x100;

    // The item seed of an ActionGameManager scene opened with no galaxy. No run is loaded, so nothing a run decides
    // draws from it.
    public const uint NoRunSeed = 0x5EED0001u;

    // The item stream's seed for one step of a run: the run's seed and the step. Never zero, which no stream accepts.
    public static uint ItemSeed(Galaxy galaxy, uint step)
    {
        var seed = galaxy.Seed * 0x9E3779B1u + step;
        if (seed == 0) throw new InvalidOperationException($"Item seed is zero for galaxy seed {galaxy.Seed} at step {step}.");
        return seed;
    }
}
