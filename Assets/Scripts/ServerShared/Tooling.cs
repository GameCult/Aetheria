using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;

// What an installed facility unit runs (ruling facilities-tooled-retooling-is-investment): a processing unit (a refinery, a fabricator,
// a munitions line) is tooled for one recipe of its design's book, stored on the unit (EquippableItem.Tooling) and written only by Tool;
// a rig or skimmer, whose book is all raw, is not tooled: it runs the raw goods its host's ground holds (Deposits.Of at the host's zone),
// stored nowhere. RunList is the one reader of both, for Facility on screen and off, StationWants, RegionLegs through them and the
// balance harness. Production.RunList is the design's book: what a unit of the design can be tooled for.
//
// Deal is the one generator of tooling, at the start of a run: no unit starts untooled by luck, so each processing design's units are
// tooled where the faction's own mines can feed them (ruling economy-is-never-faked: a recipe whose inputs nobody supplies is not
// tooled, and an unfed unit stays untooled until retooling). Prior art: X4's per-station production modules, each built for one
// ware, and D'Hondt's highest-averages apportionment for dealing a whole number of units over weighted recipes.
public static class Tooling
{
    public delegate (CultRecordKey design, float amount)[] GroundOf();

    // Whether the design's book is all raw: its units mine or skim and are never tooled. An empty book (a design none of whose recipes a
    // facility can run) is not raw.
    // What a unit of the design can be tooled for: its book (Production.RunList), for a reader that asks what a design could run.
    public static IReadOnlyList<RecipeData> BookOf(CultCache catalog, CultRecordKey design) => Production.RunList(catalog, design);

    public static bool IsRawDesign(CultCache catalog, CultRecordKey design) => IsRawBook(catalog, Production.RunList(catalog, design));

    private static bool IsRawBook(CultCache catalog, IReadOnlyList<RecipeData> book) => book.Count > 0 && book.All(recipe => Recipes.IsRaw(catalog, recipe));

    // The recipes the installed unit runs, in recipe-key order. A raw design: the book filtered to the goods the host's ground holds (a
    // host with no zone has no ground to read and lists the whole book). Any other: the book's recipe the unit is tooled for, or none.
    // `ground` lets a caller that asks of many units read the host's ground once.
    public static IReadOnlyList<RecipeData> RunList(Entity host, EquippableItem unit, GroundOf ground = null)
    {
        var catalog = host.ItemManager.ItemData;
        var book = Production.RunList(catalog, unit.Data.Key);
        if (IsRawBook(catalog, book))
        {
            if (host.Zone == null) return book;
            var held = (ground ?? (() => Deposits.Of(host.Zone, catalog)))();
            return book.Where(recipe => held.Any(entry => entry.design.Equals(recipe.Output.Key) && entry.amount > 0f)).ToArray();
        }
        if (!unit.Tooling.IsSet()) return Array.Empty<RecipeData>();
        return book.Where(recipe => RecipeData.KeyOf(recipe.Output.Key).Equals(unit.Tooling.Key)).ToArray();
    }

    // The one writer of EquippableItem.Tooling. A unit is tooled only for a recipe its design's book holds, never a raw design, and
    // never while a cycle is in progress (its inputs are already taken).
    public static void Tool(CultCache catalog, EquippableItem unit, RecipeData recipe)
    {
        var book = Production.RunList(catalog, unit.Data.Key);
        if (IsRawBook(catalog, book))
            throw new InvalidOperationException($"{catalog.Get(unit.Data)?.Name} runs what its ground holds: a raw facility is not tooled.");
        if (!book.Contains(recipe))
            throw new InvalidOperationException($"{catalog.Get(unit.Data)?.Name} cannot be tooled for the recipe of {catalog.Get(recipe.Output)?.Name}: its design does not run it.");
        if (unit.Run != null && unit.Run.Progress > 0)
            throw new InvalidOperationException($"{catalog.Get(unit.Data)?.Name} is mid-cycle: it is retooled between cycles.");
        unit.Tooling = new CultRecordRef<RecipeData>(RecipeData.KeyOf(recipe.Output.Key));
    }

    // The one staged exception to Deal (rulings demo-refinery-entrance-ore, entrance-tooling-by-sortie-yield): tools every untooled processing unit of the station for the
    // metal of the ore a first sortie mines most. Over the ground's goods, the most a sortie mines first (Deposits.Sortie of the staged ship's rig, the sortie the balance harness flies; then the largest deposit), the first good for which the unit's
    // book has a recipe that takes it in a role and whose every input, upkeep and role the ground alone supplies; that recipe, first by key,
    // is the unit's. A good that is only an explicit input (Regolith) is never the pick; a unit no ore qualifies for stays untooled, and
    // Deal deals it. Returns how many units it tooled.
    public static int ToolForGround(Entity station, Zone ground, Deposits.SortieRig rig)
    {
        var catalog = station.ItemManager.ItemData;
        var mined = Deposits.Sortie(ground, catalog, station.ItemManager.GameplaySettings, rig).ToDictionary(entry => entry.design, entry => entry.amount);
        var held = Deposits.Of(ground, catalog).Where(entry => entry.amount > 0f)
            .OrderByDescending(entry => mined.TryGetValue(entry.design, out var units) ? units : 0f).ThenByDescending(entry => entry.amount)
            .ThenBy(entry => entry.design.Value, StringComparer.Ordinal).Select(entry => entry.design).ToArray();
        return ToolForRanked(station, held);
    }

    // ToolForGround over goods already ranked: the ground supplies exactly these goods.
    public static int ToolForRanked(Entity station, IReadOnlyList<CultRecordKey> held)
    {
        var catalog = station.ItemManager.ItemData;
        var raw = held.ToHashSet();
        var tooled = 0;
        foreach (var equipped in station.Equipment.Where(equipped => StationKinds.IsRecipeFacility(station.ItemManager.GetData(equipped.EquippableItem))))
        {
            var unit = equipped.EquippableItem;
            var book = Production.RunList(catalog, unit.Data.Key);
            if (IsRawBook(catalog, book) || unit.Tooling.IsSet()) continue;
            var recipe = held.Select(good => book.FirstOrDefault(candidate => TakesInRole(catalog, candidate, good) && Fed(catalog, candidate, raw, new HashSet<CultRecordKey>())))
                .FirstOrDefault(candidate => candidate != null);
            if (recipe == null) continue;
            Tool(catalog, unit, recipe);
            tooled++;
        }
        return tooled;
    }

    private static bool TakesInRole(CultCache catalog, RecipeData recipe, CultRecordKey good) =>
        Recipes.RoleInputsOf(catalog, recipe).Any(role => Recipes.Fillers(catalog, role.Name).Contains(good));

    // Deals every untooled processing unit of the region its recipe, before the legs are seeded, and then fits each station's role bays
    // to what it was tooled for. Draws no Random for the tooling; the bays' lots draw from the item stream as they did.
    //
    // Per faction: the supply of each raw good is the units a second its rigs and skimmers give it, as Production.Pick shares their
    // cycles (a good's deposit per unit made, its share of the cycles, times the units its recipe makes a second). A processing recipe is
    // feasible when every input and upkeep and one filler of each role is supplied, a processed output being supplied at the rate its
    // recipe's scarcest slot allows (closure, in rounds so a recipe's rate never depends on the order recipes are read). Each design's units
    // of the faction, in zone then entity order, are apportioned over its feasible recipes by D'Hondt on that rate, ties by the stable
    // hash of faction and recipe; a unit already tooled (the staged exception) holds its seat; a unit with no feasible recipe stays untooled.
    public static void Deal(ItemManager items, Galaxy galaxy)
    {
        var catalog = items.ItemData;
        var stations = galaxy.Zones.Where(zone => zone.Contents != null)
            .SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>().Where(entity => entity.Kind.IsSet() && entity.Faction != null)).ToList();
        var processing = catalog.GetAll<RecipeData>().Where(recipe => recipe.Facility.IsSet() && Production.Runs(catalog, recipe) && !Recipes.IsRaw(catalog, recipe))
            .OrderBy(recipe => RecipeData.KeyOf(recipe.Output.Key).Value, StringComparer.Ordinal).ToArray();

        foreach (var faction in stations.GroupBy(station => station.Faction.Name).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var supply = new Dictionary<CultRecordKey, double>();
            var units = new List<(Entity Station, EquippableItem Unit)>();
            foreach (var station in faction)
            {
                (CultRecordKey design, float amount)[] ground = null;
                foreach (var equipped in station.Equipment)
                {
                    if (!StationKinds.IsRecipeFacility(items.GetData(equipped.EquippableItem))) continue;
                    var unit = equipped.EquippableItem;
                    var list = RunList(station, unit, () => ground ??= Deposits.Of(station.Zone, catalog));
                    if (!IsRawBook(catalog, Production.RunList(catalog, unit.Data.Key))) { units.Add((station, unit)); continue; }
                    if (station.Zone == null || list.Count == 0) continue;
                    ground ??= Deposits.Of(station.Zone, catalog);
                    var weights = list.Select(recipe => (double) ground.First(entry => entry.design.Equals(recipe.Output.Key)).amount / Math.Max(1, recipe.OutputCount)).ToArray();
                    var total = weights.Sum();
                    for (var at = 0; at < list.Count; at++)
                        Add(supply, list[at].Output.Key, weights[at] / total * list[at].OutputCount / list[at].Cycle);
                }
            }

            // Closure by rounds: a recipe's rate is read from the supply the previous rounds left, and a good one recipe makes is supplied
            // at that recipe's rate.
            var rawGoods = supply.Keys.ToHashSet();
            var rates = new Dictionary<RecipeData, double>();
            for (var changed = true; changed;)
            {
                changed = false;
                var found = new List<(RecipeData Recipe, double Rate)>();
                foreach (var recipe in processing.Where(recipe => !rates.ContainsKey(recipe)))
                {
                    var rate = Rate(catalog, recipe, supply);
                    if (rate > 0) found.Add((recipe, rate));
                }
                foreach (var (recipe, rate) in found)
                {
                    rates[recipe] = rate;
                    Add(supply, recipe.Output.Key, rate);
                    changed = true;
                }
            }

            // Dealt in memory first, then written: a recipe is tooled only where its inputs are supplied by a mine of the faction or by a
            // recipe some unit of the faction is tooled for. Pass 0 deals by the closure above, which assumes every feasible recipe is
            // tooled; a unit whose recipe then lacks a tooled supplier is cleared, and the cleared units are dealt again over the recipes
            // the tooled supply supports, until nothing is cleared (a chain that cannot be fed stays untooled).
            var tooled = new Dictionary<EquippableItem, RecipeData>();
            foreach (var (_, unit) in units.Where(entry => entry.Unit.Tooling.IsSet()))
                tooled[unit] = Production.RunList(catalog, unit.Data.Key).FirstOrDefault(recipe => RecipeData.KeyOf(recipe.Output.Key).Equals(unit.Tooling.Key));
            for (var pass = 0; pass < Passes; pass++)
            {
                var made = tooled.Values.Where(recipe => recipe != null).Select(recipe => recipe.Output.Key).ToHashSet();
                bool Supported(RecipeData recipe) => pass == 0 ? rates.ContainsKey(recipe) : rates.ContainsKey(recipe) && Fed(catalog, recipe, rawGoods, made);
                foreach (var design in units.GroupBy(entry => entry.Unit.Data.Key.Value, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
                {
                    var candidates = Production.RunList(catalog, new CultRecordKey(design.Key)).Where(Supported).ToArray();
                    if (candidates.Length == 0) continue;
                    var seats = candidates.ToDictionary(recipe => recipe, recipe => design.Count(entry => tooled.TryGetValue(entry.Unit, out var held) && held == recipe));
                    foreach (var (_, unit) in design.Where(entry => !tooled.ContainsKey(entry.Unit)))
                    {
                        tooled[unit] = Seat(candidates, rates, seats, faction.Key);
                    }
                }
                var madeNow = tooled.Values.Where(recipe => recipe != null).Select(recipe => recipe.Output.Key).ToHashSet();
                var cleared = tooled.Where(entry => entry.Value != null && !entry.Key.Tooling.IsSet() && !Fed(catalog, entry.Value, rawGoods, madeNow)).Select(entry => entry.Key).ToArray();
                if (cleared.Length == 0) break;
                foreach (var unit in cleared) tooled.Remove(unit);
            }
            // Whatever the last pass left unfed is dropped, so no recipe is tooled on a supplier nobody is tooled for.
            for (var changed = true; changed;)
            {
                var madeEnd = tooled.Values.Where(recipe => recipe != null).Select(recipe => recipe.Output.Key).ToHashSet();
                var unfed = tooled.Where(entry => entry.Value != null && !entry.Key.Tooling.IsSet() && !Fed(catalog, entry.Value, rawGoods, madeEnd)).Select(entry => entry.Key).ToArray();
                changed = unfed.Length > 0;
                foreach (var unit in unfed) tooled.Remove(unit);
            }
            foreach (var (unit, recipe) in tooled.Where(entry => entry.Value != null && !entry.Key.Tooling.IsSet()))
                Tool(catalog, unit, recipe);
        }

        FitBays(items, galaxy, stations);
    }

    // Fits each station's role bays to what its units are tooled for (LoadoutGenerator.FitRoleBays, the one fit): a station's bays follow its
    // tooling, so they are fitted once the station is tooled, here for the whole region and by RunStart.Stage for the entrance whose
    // refinery the scenario tools. A station none of whose role cells is short of Need is not touched. The codebase refits only an inactive
    // entity (Entity.TryEquip refuses while deployed; docking deactivates a ship and undocking activates it), and every station is admitted
    // by now, so a short one is stood down for the fit and set back up as Zone.Admit set it up. Generation only, before any zone steps:
    // Activate re-initialises the behaviours, which is not a mid-play operation.
    public static void FitBays(ItemManager items, Galaxy galaxy, IEnumerable<OrbitalEntity> stations, Func<OrbitalEntity, Deposits.SortieRig?> sortieOf = null)
    {
        foreach (var station in stations)
        {
            var sorties = sortieOf?.Invoke(station);
            if (!new[] { BayRole.Ingredients, BayRole.Products }.Any(role => StationWants.RoleBays(station, role).Sum(bay => bay.Data.InteriorShape.Coordinates.Length) < StationWants.Need(station, role, sorties))) continue;
            var generator = new LoadoutGenerator(ref items.Random, items, galaxy, station.Zone.GalaxyZone, station.Faction, 2);
            var live = station.Active;
            if (live) station.Deactivate();
            generator.FitRoleBays(station, sorties);
            if (live) station.Activate();
            items.Random = generator.Random;
        }
    }

    // The units a second the supply sustains of a recipe's output: the scarcest slot's supply over its count, times the recipe's output.
    // A role slot is fed by the sum of its fillers' supply. 0 when any slot is unsupplied.
    private static double Rate(CultCache catalog, RecipeData recipe, IReadOnlyDictionary<CultRecordKey, double> supply)
    {
        double Of(CultRecordKey good) => supply.TryGetValue(good, out var rate) ? rate : 0;
        var slots = recipe.Inputs.Concat(recipe.Upkeep).Select(input => Of(input.Commodity.Key) / Math.Max(1, input.Count))
            .Concat(Recipes.RoleInputsOf(catalog, recipe).Select(role => Recipes.Fillers(catalog, role.Name).Sum(Of) / Math.Max(1, role.Count)))
            .ToArray();
        return slots.Length == 0 ? 0 : slots.Min() * recipe.OutputCount;
    }

    // The next seat by D'Hondt's highest averages: the candidate whose rate over its seats held plus one is greatest, ties by the stable hash
    // of the faction and the recipe. Takes the seat. Draws no Random.
    internal static RecipeData Seat(IReadOnlyList<RecipeData> candidates, IReadOnlyDictionary<RecipeData, double> rates, Dictionary<RecipeData, int> seats, string faction)
    {
        var best = candidates.OrderByDescending(recipe => rates[recipe] / (seats[recipe] + 1))
            .ThenBy(recipe => $"{faction}:{RecipeData.KeyOf(recipe.Output.Key).Value}".StableHash()).First();
        seats[best]++;
        return best;
    }

    // Whether every slot of the recipe is filled by a good the faction's mines supply or one a tooled recipe makes.
    private static bool Fed(CultCache catalog, RecipeData recipe, HashSet<CultRecordKey> raw, HashSet<CultRecordKey> made)
    {
        bool Has(CultRecordKey good) => raw.Contains(good) || made.Contains(good);
        return recipe.Inputs.Concat(recipe.Upkeep).All(input => Has(input.Commodity.Key)) &&
               Recipes.RoleInputsOf(catalog, recipe).All(role => Recipes.Fillers(catalog, role.Name).Any(Has));
    }

    // Rounds of clearing and dealing again before the unfed are left untooled.
    private const int Passes = 8;

    private static void Add(Dictionary<CultRecordKey, double> supply, CultRecordKey good, double rate) =>
        supply[good] = (supply.TryGetValue(good, out var held) ? held : 0) + rate;
}
