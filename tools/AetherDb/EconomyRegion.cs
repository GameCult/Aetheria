using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using GameCult.Caching;

// What the demo's whole region does with simulation time, on the path the game ships (ruling demo-chain-spans-the-region): the demo
// region is booted as a run boots it (every zone generated and live, its haul legs seeded), and RegionClock.Advance brings every zone,
// the entrance included, to each multiple of RegionClock.Span up to the horizon: facilities run and the haulers fly their seeded legs. No
// zone steps and no player flies; the harness drives RegionClock's off-screen step and reads what it left. Measurement only: it reads a
// booted scratch copy of the catalog and writes none.
//
// A good only another faction makes has no leg (region-cross-faction-legs), so a station that needs one stalls Inputs, and the report says
// so instead of hiding it.

// One facility of a station: the Stall it ended each span in, counted.
public sealed class RegionFacility
{
    public string Name;
    public SortedDictionary<Stall, int> Stalls = new SortedDictionary<Stall, int>();
    // The recipe outputs of this facility's run list (good names).
    public List<string> Outputs = new List<string>();
    // Whether every recipe of its design's book is raw: a rig or a skimmer, which takes from the ground and is never tooled.
    public bool Extractor;
}

public sealed class RegionStation
{
    public string Zone, Name, Faction, Kind;
    public bool Entrance;
    public float Depth;
    public List<RegionFacility> Facilities = new List<RegionFacility>();
    // Units held of each good any facility here makes, at the start and at the end of the horizon.
    public SortedDictionary<string, (int Start, int End)> Held = new SortedDictionary<string, (int, int)>(StringComparer.Ordinal);
    // Units held at the end of each good the station draws (every bay) and the units it will hold of it (StationWants.Holding).
    public SortedDictionary<string, (int Held, int Holding)> Inputs = new SortedDictionary<string, (int, int)>(StringComparer.Ordinal);
}

// One (faction, kind) of the region's non-entrance stations: how many, and the depth toward the gate they sit at.
public sealed class RegionKind
{
    public string Faction, Kind;
    public int Stations;
    public float DepthMin = float.MaxValue, DepthMax = float.MinValue;
}

// One recipe of a facility the region holds: every station that holds a facility running it, the units its output rose by across
// the spans (the most the harness can see of what was made: a unit another recipe takes in the same span is not counted), and
// whether a cycle of it was ever seen running.
public sealed class RegionRecipe
{
    public string Output;
    public int Stations;
    public long Made;
    public bool Ran => Made > 0 || Started;
    public bool Started;
    // The cycle of the recipe, and the Stall each facility holding it ended the horizon in.
    public double Cycle;
    // The goods a cycle draws, and whether any station holding a facility of the recipe holds some of each when the horizon ends.
    public SortedDictionary<string, bool> Draws = new SortedDictionary<string, bool>(StringComparer.Ordinal);
    internal readonly Dictionary<string, CultRecordKey> DrawKeys = new Dictionary<string, CultRecordKey>(StringComparer.Ordinal);
    internal CultRecordKey OutputKey;
    public SortedDictionary<Stall, int> Final = new SortedDictionary<Stall, int>();
}

public sealed class RegionSample
{
    public uint Seed;
    public double Hours;
    public int Zones, Spans;
    // The haul orders RegionLegs seeded, the ships carrying an order at the horizon, and the goods of seeded orders no ship carries any more.
    public int Legs, Haulers;
    public HashSet<string> LostGoods = new HashSet<string>(StringComparer.Ordinal);
    public List<RegionKind> Kinds = new List<RegionKind>();
    public List<RegionStation> Stations = new List<RegionStation>();
    public List<RegionRecipe> Recipes = new List<RegionRecipe>();
    // Facilities whose run list is all raw recipes (extraction rigs and skimmers) and how many of those started a cycle (FacilityRun.Cycles):
    // nothing enters the region from the ground unless some did.
    public int Extractors, ExtractorsRunning;
    // Recipes of the processing designs the region holds, and how many of them no unit is tooled for: information, not a fault (a
    // faction's mines feed only some of a book).
    public int BookRecipes, UntooledRecipes;
    public bool NoExtraction => Extractors > 0 && ExtractorsRunning == 0;
    // Per faction holding a non-entrance station: the kinds it fields (StationKinds.FieldableKindsOf) that no such station of it is.
    public List<(string Faction, string Kind)> MissingLinks = new List<(string, string)>();
}

public static class EconomyRegion
{
    public const string HIdle = "H-region-idle", HMissingLink = "H-region-missing-link";
    public const double DefaultHours = 24;

    // Boots the demo region of this seed, runs it to the horizon and reads it. beforeRun sees the booted region before any zone
    // advances (a test removes a station there); atEnd sees it after the last span.
    public static RegionSample Run(string root, uint seed, double hours, Action<DemoArena> beforeRun = null, Action<DemoArena> atEnd = null)
    {
        if (!double.IsFinite(hours) || hours <= 0) throw new ArgumentOutOfRangeException(nameof(hours), "the horizon must be a positive, finite number of sim hours");
        using var demo = EconomyLoop.Boot(root, seed, region: true);
        var catalog = demo.Cache;
        var sample = new RegionSample { Seed = seed, Hours = hours };
        beforeRun?.Invoke(demo);
        var galaxy = demo.Galaxy;
        var zones = galaxy.Zones.Where(zone => zone.Contents != null).ToArray();
        sample.Zones = zones.Length;

        // The stations: every orbital that is some kind of station, in zone index order and entity order.
        string Good(CultRecordKey key) => catalog.Get<ItemData>(key)?.Name ?? key.Value;
        var tracked = new List<(RegionStation station, Entity entity, (EquippedItem unit, Facility facility)[] facilities, CultRecordKey[] outputs)>();
        foreach (var zone in zones)
            foreach (var entity in zone.Contents.Entities.OfType<OrbitalEntity>().Where(e => e.Kind.IsSet()))
            {
                var station = new RegionStation
                {
                    Zone = zone.Name, Name = entity.Name, Entrance = zone == galaxy.Entrance,
                    Faction = entity.Faction?.Name ?? "none", Kind = catalog.Get(entity.Kind)?.Name ?? entity.Kind.Key.Value,
                    Depth = DemoPressure.Depth(galaxy, zone)
                };
                var facilities = entity.Equipment.SelectMany(unit => unit.Behaviors.OfType<Facility>().Select(facility => (unit, facility))).ToArray();
                var outputs = facilities.SelectMany(f => Tooling.RunList(entity, f.unit.EquippableItem)).Select(recipe => recipe.Output.Key).Distinct().ToArray();
                foreach (var (unit, _) in facilities)
                {
                    var run = Tooling.RunList(entity, unit.EquippableItem);
                    station.Facilities.Add(new RegionFacility
                    {
                        Name = demo.Items.GetData(unit.EquippableItem).Name, Outputs = run.Select(recipe => Good(recipe.Output.Key)).ToList(),
                        Extractor = Tooling.IsRawDesign(catalog, unit.EquippableItem.Data.Key)
                    });
                    foreach (var recipe in run)
                    {
                        var entry = sample.Recipes.FirstOrDefault(r => r.Output == Good(recipe.Output.Key));
                        if (entry == null) sample.Recipes.Add(entry = new RegionRecipe { Output = Good(recipe.Output.Key), OutputKey = recipe.Output.Key });
                        entry.Stations++;
                        entry.Cycle = recipe.Cycle;
                        foreach (var draw in Production.Draws(catalog, recipe)) { entry.Draws[Good(draw)] = false; entry.DrawKeys[Good(draw)] = draw; }
                    }
                }
                var hold = new EntityHold(entity);
                foreach (var output in outputs) station.Held[Good(output)] = (hold.Held(output), 0);
                sample.Stations.Add(station);
                tracked.Add((station, entity, facilities, outputs));
            }

        var heldLast = tracked.Select(t => t.outputs.Select(output => new EntityHold(t.entity).Held(output)).ToArray()).ToArray();
        var made = new Dictionary<string, long>(StringComparer.Ordinal);
        var started = new HashSet<string>(StringComparer.Ordinal);
        var ticks = (int) Math.Floor(hours * 3600 / RegionClock.Span + 1e-9);
        for (var tick = 1; tick <= ticks; tick++)
        {
            var time = tick * RegionClock.Span;
            RegionClock.Advance(galaxy, (Zone) null, time);
            for (var s = 0; s < tracked.Count; s++)
            {
                var (station, entity, facilities, outputs) = tracked[s];
                for (var f = 0; f < facilities.Length; f++)
                {
                    var stall = facilities[f].facility.Stall;
                    var tally = station.Facilities[f].Stalls;
                    tally[stall] = tally.TryGetValue(stall, out var n) ? n + 1 : 1;
                    var run = facilities[f].unit.EquippableItem.Run;
                    if (run != null && run.Progress > 0) started.Add(Good(RecipeOutput(catalog, run)));
                }
                var hold = new EntityHold(entity);
                for (var o = 0; o < outputs.Length; o++)
                {
                    var now = hold.Held(outputs[o]);
                    if (now > heldLast[s][o]) made[Good(outputs[o])] = (made.TryGetValue(Good(outputs[o]), out var m) ? m : 0) + now - heldLast[s][o];
                    heldLast[s][o] = now;
                }
            }
        }
        sample.Spans = ticks;
        var legs = catalog.GetAll<HaulOrderData>().Where(order => order.Commitment == RegionLegs.Commitment).ToArray();
        var carriers = galaxy.Zones.SelectMany(zone => zone.Contents.Entities.OfType<Ship>()).Where(ship => ship.Haul.Key.IsSet())
            .Select(ship => HaulRun.OrderOf(demo.Items, ship.Haul.Key)).Where(order => order != null).Select(order => (order.From.Key, order.To.Key)).ToHashSet();
        sample.Legs = legs.Length;
        sample.Haulers = carriers.Count;
        foreach (var leg in legs.Where(order => !carriers.Contains((order.From.Key, order.To.Key))))
            foreach (var good in leg.Goods) sample.LostGoods.Add(Good(good.Key));
        var designs = tracked.SelectMany(entry => entry.facilities).Select(f => f.unit.EquippableItem.Data.Key)
            .Where(design => !Tooling.IsRawDesign(catalog, design)).Distinct().ToArray();
        var book = designs.SelectMany(design => Tooling.BookOf(catalog, design)).Select(recipe => recipe.Output.Key).Distinct().ToHashSet();
        var tooled = tracked.SelectMany(entry => entry.facilities).Where(f => !Tooling.IsRawDesign(catalog, f.unit.EquippableItem.Data.Key))
            .SelectMany(f => f.unit.EquippableItem.Tooling.IsSet() ? new[] { f.unit.EquippableItem.Tooling.Key } : new CultRecordKey[0]).ToHashSet();
        sample.BookRecipes = book.Count;
        sample.UntooledRecipes = book.Count(output => !tooled.Contains(RecipeData.KeyOf(output)));
        for (var s = 0; s < tracked.Count; s++)
        {
            var hold = new EntityHold(tracked[s].entity);
            for (var f = 0; f < tracked[s].facilities.Length; f++)
                foreach (var recipe in sample.Recipes.Where(r => tracked[s].station.Facilities[f].Outputs.Contains(r.Output)))
                    foreach (var draw in recipe.Draws.Keys.ToArray())
                        if (!recipe.Draws[draw] && hold.Held(recipe.DrawKeys[draw]) > 0) recipe.Draws[draw] = true;
        }
        for (var s = 0; s < tracked.Count; s++)
            for (var f = 0; f < tracked[s].facilities.Length; f++)
            {
                var (unit, facility) = tracked[s].facilities[f];
                var outputs = tracked[s].station.Facilities[f].Outputs;
                if (tracked[s].station.Facilities[f].Extractor)
                {
                    sample.Extractors++;
                    if ((unit.EquippableItem.Run?.Cycles ?? 0) > 0) sample.ExtractorsRunning++;
                }
                // A rig or skimmer stalls as a whole, but a raw recipe the ground under it holds none of is Barren whatever else the facility
                // read (EntityHold.Deposit, the rule Advance picks by).
                var ground = new EntityHold(tracked[s].entity);
                foreach (var recipe in sample.Recipes.Where(r => outputs.Contains(r.Output)))
                {
                    var stall = tracked[s].station.Facilities[f].Extractor && !(ground.Deposit(recipe.OutputKey) > 0f) ? Stall.Barren : facility.Stall;
                    recipe.Final[stall] = recipe.Final.TryGetValue(stall, out var n) ? n + 1 : 1;
                }
            }
        for (var s = 0; s < tracked.Count; s++)
            for (var o = 0; o < tracked[s].outputs.Length; o++)
            {
                var name = Good(tracked[s].outputs[o]);
                tracked[s].station.Held[name] = (tracked[s].station.Held[name].Start, heldLast[s][o]);
            }
        foreach (var (station, entity, _, _) in tracked)
        {
            var end = new EntityHold(entity);
            foreach (var (good, holding) in StationWants.Holding(entity))
                station.Inputs[Good(good)] = (end.Held(good), holding);
        }
        foreach (var recipe in sample.Recipes)
        {
            recipe.Made = made.TryGetValue(recipe.Output, out var units) ? units : 0;
            recipe.Started = started.Contains(recipe.Output);
        }

        // Kinds by faction over the non-entrance stations: the count, and the depth range of the zones they sit in.
        var outside = sample.Stations.Where(station => !station.Entrance).ToList();
        foreach (var group in outside.GroupBy(station => (station.Faction, station.Kind)).OrderBy(g => g.Key.Faction, StringComparer.Ordinal).ThenBy(g => g.Key.Kind, StringComparer.Ordinal))
            sample.Kinds.Add(new RegionKind { Faction = group.Key.Faction, Kind = group.Key.Kind, Stations = group.Count(), DepthMin = group.Min(s => s.Depth), DepthMax = group.Max(s => s.Depth) });

        // A faction's link set is the kinds it can field (StationKinds.FieldableKindsOf), read from the catalog and not from the
        // stations: a kind it fields that none of its non-entrance stations is, is a link the region lacks.
        var factions = zones.Where(zone => zone != galaxy.Entrance)
            .SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>().Where(e => e.Kind.IsSet() && e.Faction != null))
            .Select(entity => entity.Faction).Distinct().OrderBy(faction => faction.Name, StringComparer.Ordinal);
        foreach (var faction in factions)
        {
            var held = outside.Where(station => station.Faction == faction.Name).Select(station => station.Kind).ToHashSet(StringComparer.Ordinal);
            foreach (var kind in StationKinds.FieldableKindsOf(catalog, faction))
            {
                var name = catalog.Get(kind)?.Name ?? kind.Key.Value;
                if (!held.Contains(name)) sample.MissingLinks.Add((faction.Name, name));
            }
        }
        atEnd?.Invoke(demo);
        return sample;
    }

    private static CultRecordKey RecipeOutput(CultCache catalog, FacilityRun run) => catalog.Get<RecipeData>(run.Recipe.Key)?.Output.Key ?? run.Recipe.Key;

    // The faults of a set of samples: a recipe of a held facility that made nothing in the horizon, and a kind a faction fields that
    // none of its non-entrance stations is.
    public static List<EconomyFault> Report(IReadOnlyList<RegionSample> samples)
    {
        var faults = new List<EconomyFault>();
        foreach (var sample in samples)
        {
            // A recipe whose every facility ended Barren sits on ground that holds none of its good: extraction-aware-placement's to
            // fix, shown in the table and not a fault of the chain.
            foreach (var recipe in sample.Recipes.Where(r => !r.Ran && !(r.Final.Count > 0 && r.Final.Keys.All(stall => stall == Stall.Barren))))
                faults.Add(new EconomyFault(HIdle, $"seed {sample.Seed} {recipe.Output}", $"{recipe.Output} is a recipe of {recipe.Stations} facilities the region holds and no cycle of it ran in {sample.Hours:0.##} sim h: {Cause(sample, recipe)}"));
            foreach (var (faction, kind) in sample.MissingLinks)
                faults.Add(new EconomyFault(HMissingLink, $"seed {sample.Seed} {faction}", $"{faction} fields {kind}, and no station of it outside the entrance zone is one: the chain has no such link."));
        }
        return faults;
    }

    // Why a recipe made nothing: the Stall its facilities ended in, then each input it draws that no station holding it has, traced one
    // hop upstream to what makes that input in the region and whether that ran.
    private static string Cause(RegionSample sample, RegionRecipe recipe)
    {
        var ends = recipe.Final.Count == 0 ? "no facility Stall was read" : "its facilities ended " + string.Join(", ", recipe.Final.Select(kv => $"{kv.Key} x{kv.Value}"));
        if (recipe.Final.ContainsKey(Stall.Room) && !recipe.Final.ContainsKey(Stall.Inputs)) return ends + ": the hold has no room for its output.";
        if (recipe.Final.ContainsKey(Stall.Barren)) return ends + ": the ground it sits on holds none of its good.";
        var missing = recipe.Draws.Where(draw => !draw.Value).Select(draw => draw.Key).ToList();
        if (missing.Count == 0) return ends + ": it holds some of every input, but not a cycle's quantity of one.";
        return ends + ": missing " + string.Join("; ", missing.Select(good => Upstream(sample, recipe, good))) + ".";
    }

    // One missing input: what in the region makes it, and why that did not deliver to the faction that needs it.
    private static string Upstream(RegionSample sample, RegionRecipe consumer, string good)
    {
        var maker = sample.Recipes.FirstOrDefault(recipe => recipe.Output == good);
        if (maker == null)
            return sample.NoExtraction
                ? $"{good}, which no recipe in the region makes and no extraction runs to supply"
                : $"{good}, which no recipe in the region makes";
        var makers = FactionsMaking(sample, good);
        if (makers.Count > 0 && FactionsMaking(sample, consumer.Output, starved: true).Any(faction => !makers.Contains(faction)))
            return $"{good}, made only by {string.Join(", ", makers)}: a cross-faction leg (region-cross-faction-legs)";
        if (sample.LostGoods.Contains(good)) return $"{good}, whose leg's hauler is lost";
        return maker.Ran
            ? $"{good}, whose recipe ran but whose units are not held where this one is made"
            : $"{good}, whose recipe is itself idle";
    }

    // The factions of the stations whose facilities make the output (starved: only those that stalled on Inputs at some span).
    private static SortedSet<string> FactionsMaking(RegionSample sample, string output, bool starved = false) =>
        new SortedSet<string>(sample.Stations.Where(station => station.Facilities.Any(facility => facility.Outputs.Contains(output) && (!starved || facility.Stalls.ContainsKey(Stall.Inputs)))).Select(station => station.Faction), StringComparer.Ordinal);

    public static void Print(RegionSample sample, TextWriter output)
    {
        var inv = CultureInfo.InvariantCulture;
        output.WriteLine(string.Format(inv, "\nRegion, seed {0} ({1} zones advanced to {2:0.##} sim h in {3} spans of {4:0} s by RegionClock.Advance; no zone steps, no player flies; {5} seeded legs, {6} haulers flying an order)", sample.Seed, sample.Zones, sample.Hours, sample.Spans, RegionClock.Span, sample.Legs, sample.Haulers));
        output.WriteLine(sample.NoExtraction
            ? $"  no extraction runs in the region: every downstream recipe starves ({sample.Extractors} extraction facilities, none running)"
            : $"  extraction runs in {sample.ExtractorsRunning} of {sample.Extractors} extraction facilities");
        output.WriteLine($"  book recipes no unit is tooled for: {sample.UntooledRecipes} of {sample.BookRecipes} (information, not a fault)");
        output.WriteLine("  stations outside the entrance zone by faction and kind (count | depth toward the gate, min to max)");
        foreach (var kind in sample.Kinds)
            output.WriteLine(string.Format(inv, "    {0} {1}: {2} | {3:0.##} to {4:0.##}", kind.Faction, kind.Kind, kind.Stations, kind.DepthMin, kind.DepthMax));
        output.WriteLine(sample.MissingLinks.Count == 0
            ? "  missing links: none"
            : "  missing links: " + string.Join("; ", sample.MissingLinks.Select(link => $"{link.Faction} {link.Kind}")));
        foreach (var station in sample.Stations.Where(s => s.Facilities.Count > 0))
        {
            output.WriteLine($"  {station.Zone} | {station.Name} ({station.Faction} {station.Kind}{(station.Entrance ? ", entrance" : "")})");
            foreach (var facility in station.Facilities)
            {
                var total = facility.Stalls.Values.Sum();
                output.WriteLine($"    facility {facility.Name}{(facility.Extractor ? "" : facility.Outputs.Count == 0 ? " [untooled]" : $" [tooled {string.Join(", ", facility.Outputs)}]")}: {(total == 0 ? "no spans" : string.Join(", ", facility.Stalls.Select(kv => string.Format(inv, "{0} {1:0.#}%", kv.Key, 100.0 * kv.Value / total))))}");
            }
            output.WriteLine("    held at start -> end: " + string.Join("; ", station.Held.Select(kv => $"{kv.Key} {kv.Value.Start} -> {kv.Value.End}")));
            var inputs = station.Inputs.Where(kv => kv.Value.Held > 0).ToArray();
            if (inputs.Length > 0) output.WriteLine("    inputs held at end: " + string.Join("; ", inputs.Select(kv => $"{kv.Key} {kv.Value.Held}/{kv.Value.Holding}")));
        }
        output.WriteLine("  recipes of the facilities the region holds (output | facilities | made: a lower bound, at least N from held-unit rises, so a unit another recipe takes in the same span is missed | ran | facility ends | cycle)");
        foreach (var recipe in sample.Recipes.OrderBy(r => r.Output, StringComparer.Ordinal))
        {
            var multiple = recipe.Cycle > 0 && Math.Abs(recipe.Cycle / RegionClock.Span - Math.Round(recipe.Cycle / RegionClock.Span)) < 1e-9;
            output.WriteLine(string.Format(inv, "    {0} | {1} | at least {2} made | {3} | {4} | cycle {5:0.##} s{6}", recipe.Output, recipe.Stations, recipe.Made, recipe.Ran ? "yes" : "NO",
                string.Join(", ", recipe.Final.Select(kv => $"{kv.Key} x{kv.Value}")), recipe.Cycle, multiple ? "" : $", not a multiple of the {RegionClock.Span:0} s span: a cycle can end between boundaries and its unit reads one span late"));
        }
    }
}
