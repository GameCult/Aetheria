using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;

// A facility's cycle in progress, on the installed unit (EquippableItem.Run): the recipe it last ran or is running, and the sim
// seconds of the running cycle. Progress 0 is idle, and Recipe is then the round-robin cursor. Written only by Facility from
// Production.Advance's result, which carries Cycles on every run it returns; the inputs of a running cycle are already taken and
// live nowhere else.
[MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class FacilityRun
{
    [JsonProperty("recipe"), Key(0)] public CultRecordRef<RecipeData> Recipe;
    [JsonProperty("progress"), Key(1)] public double Progress;
    // The cycles this unit has started, written only by Advance: the pick of a raw recipe reads it, so a span and as many steps pick
    // alike. A run saved before this key reads 0.
    [JsonProperty("cycles"), Key(2)] public long Cycles;
}

// Why a facility is not advancing, derived on each call and stored nowhere. Barren: idle, and the ground holds none of the raw
// goods its recipes make.
public enum Stall { None, Inputs, Room, Unrunnable, Barren }

// Where a facility's goods are: its host's bays on screen or off (EntityHold), or a ledger in a test. Each write is whole or nothing.
public interface IProductionHold
{
    int Held(CultRecordKey design);
    bool TryTake(IReadOnlyList<(CultRecordKey design, int units)> units);
    bool TryPut(CultRecordKey design, int units);
    // The units of the design a put may still store; int.MaxValue when the hold sets no bound.
    int Room(CultRecordKey design);
    // How much of the design the host's ground holds (Deposits); 0 where none.
    float Deposit(CultRecordKey design);
}

// The one rule for a facility cycle: which recipe starts, which units it takes, how far it has run, what it stores. On screen its
// caller is Facility, with one zone step (an ore rig works the rocks instead, ruling auto-mining-is-off-screen-only); off screen
// the strategic tick calls it with a longer span. It reads no random, no clock and no crew.
public static class Production
{
    // A recipe a facility can run: it makes a simple commodity, raw or processed. A raw recipe takes from the ground (IProductionHold.Deposit);
    // a graded output needs a lot, which no cycle mints.
    public static bool Runs(CultCache catalog, RecipeData recipe) =>
        catalog.Get(recipe.Output) is SimpleCommodityData;

    // The recipe a run names as the catalog holds it now, or null when the catalog no longer has it or no longer runs it here.
    public static RecipeData Live(CultCache catalog, CultRecordRef<RecipeData> recipe)
    {
        var held = catalog.Get(recipe);
        return held != null && Runs(catalog, held) ? held : null;
    }

    // The recipes a facility design runs, in recipe-key order. Derived from the catalog, never stored.
    public static IReadOnlyList<RecipeData> RunList(CultCache catalog, CultRecordKey facilityDesign) =>
        Recipes.RunOn(catalog, facilityDesign).Where(recipe => Runs(catalog, recipe)).ToArray();

    // The designs Take can take for the recipe: Inputs, Upkeep, and the fillers of each role slot, in that order, each once. Beside
    // Take, which it must never disagree with: a good a recipe draws is a good its facility's station wants (StationWants).
    public static IReadOnlyList<CultRecordKey> Draws(CultCache catalog, RecipeData recipe) =>
        recipe.Inputs.Select(input => input.Commodity.Key)
            .Concat(recipe.Upkeep.Select(upkeep => upkeep.Commodity.Key))
            .Concat(Recipes.RoleInputsOf(catalog, recipe).SelectMany(role => Recipes.Fillers(catalog, role.Name)))
            .Distinct().ToArray();

    // The units one cycle of the recipe takes from the hold, summed per design: Inputs, then Upkeep, then each role slot filled
    // greedily across Recipes.Fillers order. Null when the hold is short of any.
    public static IReadOnlyList<(CultRecordKey design, int units)> Take(CultCache catalog, RecipeData recipe, IProductionHold hold)
    {
        var need = new List<(CultRecordKey design, int units)>();
        void Add(CultRecordKey design, int units)
        {
            var at = need.FindIndex(entry => entry.design.Equals(design));
            if (at < 0) need.Add((design, units));
            else need[at] = (design, need[at].units + units);
        }
        int Needed(CultRecordKey design) => need.Where(entry => entry.design.Equals(design)).Sum(entry => entry.units);

        foreach (var input in recipe.Inputs) Add(input.Commodity.Key, input.Count);
        foreach (var upkeep in recipe.Upkeep) Add(upkeep.Commodity.Key, upkeep.Count);
        if (need.Any(entry => hold.Held(entry.design) < entry.units)) return null;

        foreach (var role in Recipes.RoleInputsOf(catalog, recipe))
        {
            var left = role.Count;
            foreach (var filler in Recipes.Fillers(catalog, role.Name))
            {
                var units = Math.Min(left, hold.Held(filler) - Needed(filler));
                if (units < 1) continue;
                Add(filler, units);
                left -= units;
                if (left == 0) break;
            }
            if (left > 0) return null;
        }
        return need;
    }

    // The units per sim second of the list's ore recipes the ground holds: the expected output of Advance's deposit pick, so the one
    // rate an ore rig runs at off screen and works the rocks at on screen. Each recipe i weighs D_i = hold.Deposit(output_i); it is
    // picked in proportion to D_i / OutputCount_i and makes OutputCount_i units in Cycle_i seconds, so the rate is
    // sum D_i / sum (D_i x Cycle_i / OutputCount_i). 0 when the list holds no ore the ground has.
    public static double OreRate(CultCache catalog, IReadOnlyList<RecipeData> runList, IProductionHold hold)
    {
        double deposit = 0, seconds = 0;
        foreach (var recipe in runList)
        {
            if (!(catalog.Get(recipe.Output) is SimpleCommodityData output) || !FieldKinds.IsOre(catalog, output)) continue;
            var held = hold.Deposit(recipe.Output.Key);
            if (!(held > 0f)) continue;
            deposit += held;
            seconds += held * recipe.Cycle / Math.Max(1, recipe.OutputCount);
        }
        return seconds > 0 ? deposit / seconds : 0;
    }

    // The facility's state after `seconds` of sim time, and why it is not advancing. An idle facility (run null or Progress 0)
    // starts the first recipe after the cursor, wrapping, whose units the hold grants and whose output the hold has room for
    // (IProductionHold.Room), and takes them at once; a recipe skipped for room leaves the facility on Stall.Room when none starts;
    // a running one adds time; at Progress >= Cycle it stores the output and goes idle, the recipe staying as the cursor. A store the
    // hold refuses holds the batch at Cycle (Room) and retries on the next call. Time left after a cycle ends runs the next one in the
    // same call, so a long span runs several cycles (the rule that makes one span equal as many steps as it covers); time that no cycle
    // can start is dropped. A facility with nothing to start writes nothing.
    // A raw recipe takes from the ground: it starts only where the hold's Deposit of its good is positive. A list of raw recipes starts
    // at a pick (FieldKinds.Pick on the cycles started so far) weighted by each good's deposit per unit made, so the units of each held
    // raw good come in proportion to its deposit, and a list whose ground holds none reads Barren and writes nothing.
    public static (FacilityRun run, Stall stall) Advance(CultCache catalog, IReadOnlyList<RecipeData> runList, FacilityRun run,
        double seconds, IProductionHold hold)
    {
        // A run whose recipe the catalog no longer has, or no longer runs here (a save outliving a catalog edit), is dropped: its
        // progress is gone and the inputs it took stay consumed, as they are taken whole at cycle start and the recipe that named
        // them is not there to return them against. The facility then starts its next recipe. Nothing below can meet a run that is not
        // live: a start is of a recipe the catalog holds and runs, so Advance never throws on one and never spins.
        var cycles = run?.Cycles ?? 0;
        if (run != null && run.Progress > 0 && Live(catalog, run.Recipe) == null) run = null;
        if (runList.Count == 0) return (run, Stall.Unrunnable);
        var raw = runList.All(recipe => Recipes.IsRaw(catalog, recipe));
        while (true)
        {
            if (run == null || run.Progress <= 0)
            {
                if (seconds <= 0) return (run, Stall.None);
                var cursor = run == null ? -1 : IndexOf(runList, run.Recipe.Key);
                if (raw)
                {
                    // The cursor sits one before the pick, so the pick is the first candidate: units of each held good come in
                    // proportion to its deposit (a cycle makes OutputCount units, hence the weight per unit made).
                    var pick = FieldKinds.Pick($"extract:{cycles}", runList.Select(recipe => (double) hold.Deposit(recipe.Output.Key) / Math.Max(1, recipe.OutputCount)).ToArray());
                    if (pick < 0) return (run, Stall.Barren);
                    cursor = pick - 1;
                }
                RecipeData start = null;
                var skippedForRoom = false;
                for (var step = 1; step <= runList.Count && start == null; step++)
                {
                    // The list may be older than the catalog: a candidate starts only as the catalog now holds it and runs it, so a
                    // started run is always one the next pass of this loop resolves, and a pass over the whole list ends the loop.
                    var candidate = Live(catalog, new CultRecordRef<RecipeData>(RecipeData.KeyOf(runList[(cursor + step + runList.Count) % runList.Count].Output.Key)));
                    if (candidate == null) continue;
                    if (Recipes.IsRaw(catalog, candidate) && !(hold.Deposit(candidate.Output.Key) > 0f)) continue;
                    var units = Take(catalog, candidate, hold);
                    if (units == null) continue;
                    if (hold.Room(candidate.Output.Key) < candidate.OutputCount) { skippedForRoom = true; continue; }
                    if (hold.TryTake(units)) start = candidate;
                }
                if (start == null) return (run, skippedForRoom ? Stall.Room : Stall.Inputs);
                run = new FacilityRun { Recipe = new CultRecordRef<RecipeData>(RecipeData.KeyOf(start.Output.Key)), Progress = 0, Cycles = ++cycles };
            }

            var recipe = Live(catalog, run.Recipe);
            var progress = run.Progress;
            if (progress < recipe.Cycle)
            {
                var spent = Math.Min(seconds, recipe.Cycle - progress);
                progress += spent;
                seconds -= spent;
            }
            if (progress < recipe.Cycle) return (new FacilityRun { Recipe = run.Recipe, Progress = progress, Cycles = cycles }, Stall.None);
            if (!hold.TryPut(recipe.Output.Key, recipe.OutputCount))
                return (new FacilityRun { Recipe = run.Recipe, Progress = recipe.Cycle, Cycles = cycles }, Stall.Room);
            run = new FacilityRun { Recipe = run.Recipe, Progress = 0, Cycles = cycles };
            if (seconds <= 0) return (run, Stall.None);
        }
    }

    private static int IndexOf(IReadOnlyList<RecipeData> runList, CultRecordKey recipe)
    {
        for (var at = 0; at < runList.Count; at++)
            if (RecipeData.KeyOf(runList[at].Output.Key).Equals(recipe)) return at;
        return -1;
    }
}

// An entity's bays as a production hold. Takes go bay by bay in cell order, so a take never depends on how the stacks came to
// lie; a take or a put that cannot finish puts everything back.
public sealed class EntityHold : IProductionHold
{
    private readonly Entity _entity;

    public EntityHold(Entity entity) => _entity = entity;

    // The entity's cargo revision: moves on every change to the bays' contents and on every bay seated or removed, never repeats.
    public long Revision => _entity.CargoRevision;

    public int Held(CultRecordKey design) => _entity.CargoBays.Sum(bay => bay.Count(design));

    public bool TryTake(IReadOnlyList<(CultRecordKey design, int units)> units)
    {
        var taken = new List<(EquippedCargoBay bay, ItemInstance part, int2 origin)>();
        foreach (var (design, count) in units)
        {
            var left = count;
            foreach (var bay in _entity.CargoBays)
            {
                var stacks = new List<ItemInstance>();
                foreach (var cell in bay.Data.InteriorShape.Coordinates)
                {
                    var held = bay.Occupancy[cell.x, cell.y];
                    if (held is ICommodityStack && held.Data.Key.Equals(design) && !stacks.Contains(held)) stacks.Add(held);
                }
                foreach (var stack in stacks)
                {
                    if (left == 0) break;
                    var origin = bay.Cargo[stack];
                    var part = bay.Remove(stack, Math.Min(left, ((ICommodityStack) stack).Quantity));
                    taken.Add((bay, part, origin));
                    left -= ((ICommodityStack) part).Quantity;
                }
            }
            if (left == 0) continue;
            for (var at = taken.Count - 1; at >= 0; at--) taken[at].bay.TryStore(taken[at].part, taken[at].origin);
            return false;
        }
        return true;
    }

    // The units the output bays may still take of the design (StationWants.Room, the one decision of room).
    public int Room(CultRecordKey design) => StationWants.Room(_entity, design);

    private Zone _ground;
    private (CultRecordKey design, float amount)[] _deposits;

    // What the entity's zone's ground holds of the design (Deposits.Of), computed on the first call and kept: a zone's bodies and the
    // catalog are fixed for a run. Derived, never stored; read again if the entity has moved to another zone.
    public float Deposit(CultRecordKey design)
    {
        if (_deposits == null || !ReferenceEquals(_ground, _entity.Zone))
        {
            _ground = _entity.Zone;
            _deposits = Deposits.Of(_ground, _entity.ItemManager.ItemData);
        }
        foreach (var (held, amount) in _deposits)
            if (held.Equals(design)) return amount;
        return 0f;
    }

    public bool TryPut(CultRecordKey design, int units)
    {
        var data = _entity.ItemManager.ItemData.Get<SimpleCommodityData>(design);
        var stored = 0;
        for (var left = units; left > 0;)
        {
            var chunk = Math.Min(left, data.MaxStack);
            var part = new SimpleCommodity { Data = new CultRecordRef<ItemData>(design), Quantity = chunk };
            if (!StationWants.OutputBays(_entity, design).Any(bay => bay.TryStore(part)))
            {
                if (stored > 0) TryTake(new[] { (design, stored) });
                return false;
            }
            stored += chunk;
            left -= chunk;
        }
        return true;
    }
}
