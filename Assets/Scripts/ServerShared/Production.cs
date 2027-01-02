using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;

// A facility's cycle in progress, on the installed unit (EquippableItem.Run): the recipe it last ran or is running, and the sim
// seconds of the running cycle. Progress 0 is idle, and Recipe is then the recipe last run (a rig's cursor over its ground). Written only by Facility from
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
    [JsonProperty("inputLots"), Key(3)] public int[] InputLots;
    [JsonProperty("roleFills"), Key(4)] public List<RoleFill> RoleFills;
    [JsonProperty("assemblyQuality"), Key(5)] public float AssemblyQuality;
}

// Why a facility is not advancing, derived on each call and stored nowhere. Barren: idle, and the ground holds none of the raw
// goods its recipes make.
public enum Stall { None, Inputs, Room, Unrunnable, Barren }

public readonly struct ProductionOrigin
{
    public CultRecordRef<Faction> Faction { get; }
    public int StationLot { get; }
    public int FacilityLot { get; }

    public ProductionOrigin(CultRecordRef<Faction> faction, int stationLot, int facilityLot)
    {
        Faction = faction;
        StationLot = stationLot;
        FacilityLot = facilityLot;
    }
}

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

// A production hold capable of minting and storing lot-tracked outputs (compounds, equippables, consumables) and returning
// consumed input lots by slot. Simple-only test doubles implement IProductionHold only.
public interface IGradedProductionHold : IProductionHold
{
    ItemManager ItemManager { get; }
    ProductionOrigin OriginOf(int facilityLot);
    bool CanPutOutput(CultRecordKey design, int count);
    bool TryTakeGraded(IReadOnlyList<(string role, CultRecordKey design, int units)> slots,
        out List<(string role, CultRecordKey design, int lot, int units)> consumed);
    bool TryPutLot(CultRecordKey design, int count, int lot);
}

// The one rule for a facility cycle: which recipe starts, which units it takes, how far it has run, what it stores. On screen its
// caller is Facility, with one zone step (an ore rig works the rocks instead, ruling auto-mining-is-off-screen-only); off screen
// the strategic tick calls it with a longer span. It reads no random, no clock and no crew.
public static class Production
{
    // Authored baseline quality for a design role filled by a lotless simple commodity (matching ProductRole.Mean):
    // fungible bulk never escalates for free to a high-grade facility's assembly quality.
    public const float SimpleCommodityRoleQuality = 0.5f;

    // A recipe a facility can run: simple commodities (raw or processed) and crafted items other than Station and Turret hulls.
    public static bool Runs(CultCache catalog, RecipeData recipe)
    {
        var output = catalog.Get(recipe.Output);
        return output is SimpleCommodityData ||
               (output is CraftedItemData && !(output is HullData hull && (hull.HullType == HullType.Station || hull.HullType == HullType.Turret)));
    }

    // The recipe a run names as the catalog holds it now, or null when the catalog no longer has it or no longer runs it here.
    public static RecipeData Live(CultCache catalog, CultRecordRef<RecipeData> recipe)
    {
        var held = catalog.Get(recipe);
        return held != null && Runs(catalog, held) ? held : null;
    }

    // The design's book: the recipes a facility design runs, in recipe-key order, what a unit of it can be tooled for. Derived from the
    // catalog, never stored. An installed unit's list is Tooling.RunList.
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
        var slots = TakeSlots(catalog, recipe, hold);
        if (slots == null) return null;
        var need = new List<(CultRecordKey design, int units)>();
        foreach (var (_, design, units) in slots)
        {
            var at = need.FindIndex(entry => entry.design.Equals(design));
            if (at < 0) need.Add((design, units));
            else need[at] = (design, need[at].units + units);
        }
        return need;
    }

    private static List<(string role, CultRecordKey design, int units)> TakeSlots(CultCache catalog, RecipeData recipe, IProductionHold hold)
    {
        var slots = new List<(string role, CultRecordKey design, int units)>();
        void Add(string role, CultRecordKey design, int units)
        {
            var at = slots.FindIndex(entry => entry.role == role && entry.design.Equals(design));
            if (at < 0) slots.Add((role, design, units));
            else slots[at] = (role, design, slots[at].units + units);
        }
        int Needed(CultRecordKey design) => slots.Where(entry => entry.design.Equals(design)).Sum(entry => entry.units);

        foreach (var input in recipe.Inputs) Add(null, input.Commodity.Key, input.Count);
        foreach (var upkeep in recipe.Upkeep) Add(null, upkeep.Commodity.Key, upkeep.Count);
        if (slots.Any(entry => hold.Held(entry.design) < entry.units)) return null;

        foreach (var role in Recipes.RoleInputsOf(catalog, recipe))
        {
            var left = role.Count;
            foreach (var filler in Recipes.Fillers(catalog, role.Name))
            {
                var units = Math.Min(left, hold.Held(filler) - Needed(filler));
                if (units < 1) continue;
                Add(role.Name, filler, units);
                left -= units;
                if (left == 0) break;
            }
            if (left > 0) return null;
        }
        return slots;
    }

    // Which raw recipe a facility works next, the one owner of that choice on screen and off: an index into runList by a stable pick
    // on the cycles started so far, each recipe weighing its good's deposit per unit made (so the units of each held good come in
    // proportion to its deposit); -1 when the ground holds none. Advance starts from it, and an ore rig on screen works the rocks of it.
    public static int Pick(IReadOnlyList<RecipeData> runList, long cycles, IProductionHold hold) =>
        FieldKinds.Pick($"extract:{cycles}", runList.Select(recipe => (double) hold.Deposit(recipe.Output.Key) / Math.Max(1, recipe.OutputCount)).ToArray());

    // The facility's state after `seconds` of sim time, and why it is not advancing. An idle facility (run null or Progress 0)
    // starts the first recipe after the cursor, wrapping, whose units the hold grants and whose output the hold has room for
    // (IProductionHold.Room), and takes them at once; a recipe skipped for room leaves the facility on Stall.Room when none starts;
    // a running one adds time; at Progress >= Cycle it stores the output and goes idle, the recipe staying as the cursor. A store the
    // hold refuses holds the batch at Cycle (Room) and retries on the next call. Time left after a cycle ends runs the next one in the
    // same call, so a long span runs several cycles (the rule that makes one span equal as many steps as it covers); time that no cycle
    // can start is dropped. A facility with nothing to start writes nothing.
    // A raw recipe takes from the ground: it starts only where the hold's Deposit of its good is positive. A list of raw recipes starts
    // at Pick, and a list whose ground holds none reads Barren and writes nothing.
    public static (FacilityRun run, Stall stall) Advance(CultCache catalog, IReadOnlyList<RecipeData> runList, FacilityRun run,
        double seconds, IProductionHold hold, int facilityLot = 0)
    {
        var (nextRun, stall, _) = AdvanceWithRemainder(catalog, runList, run, seconds, hold, facilityLot);
        return (nextRun, stall);
    }

    internal static (FacilityRun run, Stall stall, double unspent) AdvanceWithRemainder(CultCache catalog,
        IReadOnlyList<RecipeData> runList, FacilityRun run, double seconds, IProductionHold hold, int facilityLot = 0,
        bool singleCycle = false)
    {
        // A run whose recipe the catalog no longer has, or no longer runs here (a save outliving a catalog edit), is dropped: its
        // progress is gone and the inputs it took stay consumed, as they are taken whole at cycle start and the recipe that named
        // them is not there to return them against. The facility then starts its next recipe. Nothing below can meet a run that is not
        // live: a start is of a recipe the catalog holds and runs, so Advance never throws on one and never spins.
        var cycles = run?.Cycles ?? 0;
        if (run != null && run.Progress > 0 && Live(catalog, run.Recipe) == null) run = null;
        if (runList.Count == 0) return (run, Stall.Unrunnable, Math.Max(0.0, seconds));
        var raw = runList.All(recipe => Recipes.IsRaw(catalog, recipe));
        while (true)
        {
            if (run == null || run.Progress <= 0)
            {
                if (seconds <= 0) return (run, Stall.None, 0.0);
                var cursor = run == null ? -1 : IndexOf(runList, run.Recipe.Key);
                if (raw)
                {
                    // The cursor sits one before the pick, so the pick is the first candidate.
                    var pick = Pick(runList, cycles, hold);
                    if (pick < 0) return (run, Stall.Barren, seconds);
                    cursor = pick - 1;
                }
                RecipeData start = null;
                var skippedForRoom = false;
                var anyRunnable = false;
                var sawUnrunnable = false;
                int[] startedInputLots = null;
                List<RoleFill> startedRoleFills = null;
                float startedAssemblyQuality = 0f;
                for (var step = 1; step <= runList.Count && start == null; step++)
                {
                    // The list may be older than the catalog: a candidate starts only as the catalog now holds it and runs it, so a
                    // started run is always one the next pass of this loop resolves, and a pass over the whole list ends the loop.
                    var candidate = Live(catalog, new CultRecordRef<RecipeData>(RecipeData.KeyOf(runList[(cursor + step + runList.Count) % runList.Count].Output.Key)));
                    if (candidate == null) continue;
                    var isGraded = catalog.Get(candidate.Output) is CraftedItemData;
                    if (isGraded && (!(hold is IGradedProductionHold) || facilityLot <= 0)) { sawUnrunnable = true; continue; }
                    anyRunnable = true;
                    if (Recipes.IsRaw(catalog, candidate) && !(hold.Deposit(candidate.Output.Key) > 0f)) continue;
                    var slots = TakeSlots(catalog, candidate, hold);
                    if (slots == null) continue;
                    var output = candidate.Output.Key;
                    var count = candidate.OutputCount;
                    var hasRoom = hold is IGradedProductionHold gradedCheck ? gradedCheck.CanPutOutput(output, count) : hold.Room(output) >= count;
                    if (!hasRoom) { skippedForRoom = true; continue; }
                    if (isGraded)
                    {
                        var gradedHold = (IGradedProductionHold) hold;
                        if (!gradedHold.TryTakeGraded(slots, out var consumed)) continue;
                        var facilityQuality = gradedHold.ItemManager.Lots[facilityLot].EffectiveQuality();
                        var assemblyQuality = facilityQuality;
                        var isRoleRecipe = Recipes.IsRoleRecipe(catalog, candidate);
                        foreach (var (role, _, lot, _) in consumed)
                            if (lot > 0 && (role == null || !isRoleRecipe))
                                assemblyQuality = Math.Min(assemblyQuality, gradedHold.ItemManager.Lots[lot].EffectiveQuality());
                        startedInputLots = consumed.Where(entry => entry.lot > 0).Select(entry => entry.lot).Distinct().ToArray();
                        startedRoleFills = new List<RoleFill>();
                        if (isRoleRecipe)
                        {
                            var lotlessBaseline = Math.Min(SimpleCommodityRoleQuality, facilityQuality);
                            foreach (var roleInput in Recipes.RoleInputsOf(catalog, candidate))
                            {
                                var minQuality = float.MaxValue;
                                var minLot = 0;
                                var sawLotless = false;
                                foreach (var (role, _, lot, _) in consumed)
                                {
                                    if (role != roleInput.Name) continue;
                                    if (lot <= 0) { sawLotless = true; continue; }
                                    var q = gradedHold.ItemManager.Lots[lot].EffectiveQuality();
                                    if (q < minQuality) { minQuality = q; minLot = lot; }
                                }
                                var roleQuality = minLot > 0
                                    ? (sawLotless ? Math.Min(minQuality, lotlessBaseline) : minQuality)
                                    : lotlessBaseline;
                                startedRoleFills.Add(new RoleFill
                                {
                                    Role = roleInput.Name,
                                    Quality = roleQuality,
                                    InputLot = minLot
                                });
                            }
                        }
                        startedAssemblyQuality = assemblyQuality;
                        start = candidate;
                    }
                    else
                    {
                        var units = new List<(CultRecordKey design, int units)>();
                        foreach (var (_, design, countUnits) in slots)
                        {
                            var at = units.FindIndex(entry => entry.design.Equals(design));
                            if (at < 0) units.Add((design, countUnits));
                            else units[at] = (design, units[at].units + countUnits);
                        }
                        if (hold.TryTake(units)) start = candidate;
                    }
                }
                if (start == null) return (run, skippedForRoom ? Stall.Room : (!anyRunnable && sawUnrunnable) ? Stall.Unrunnable : Stall.Inputs, seconds);
                run = new FacilityRun
                {
                    Recipe = new CultRecordRef<RecipeData>(RecipeData.KeyOf(start.Output.Key)),
                    Progress = 0,
                    Cycles = ++cycles,
                    InputLots = startedInputLots,
                    RoleFills = startedRoleFills,
                    AssemblyQuality = startedAssemblyQuality
                };
            }

            var recipe = Live(catalog, run.Recipe);
            var isGradedRun = catalog.Get(recipe.Output) is CraftedItemData;
            if (isGradedRun && (!(hold is IGradedProductionHold) || facilityLot <= 0))
                return (run, Stall.Unrunnable, seconds);

            var progress = run.Progress;
            if (progress < recipe.Cycle)
            {
                var spent = Math.Min(seconds, recipe.Cycle - progress);
                progress += spent;
                seconds -= spent;
            }
            if (progress < recipe.Cycle)
                return (new FacilityRun
                {
                    Recipe = run.Recipe,
                    Progress = progress,
                    Cycles = cycles,
                    InputLots = run.InputLots,
                    RoleFills = run.RoleFills,
                    AssemblyQuality = run.AssemblyQuality
                }, Stall.None, seconds);

            if (isGradedRun)
            {
                var gradedHold = (IGradedProductionHold) hold;
                var origin = gradedHold.OriginOf(facilityLot);
                var mark = gradedHold.ItemManager.Mark();
                var lot = new Lot
                {
                    Design = recipe.Output,
                    Origin = new Produced
                    {
                        Faction = origin.Faction,
                        Station = origin.StationLot,
                        Facility = origin.FacilityLot,
                        Inputs = run.InputLots ?? Array.Empty<int>()
                    },
                    Quality = run.AssemblyQuality > 0f ? run.AssemblyQuality : gradedHold.ItemManager.Lots[facilityLot].EffectiveQuality(),
                    Roles = run.RoleFills?.Select(f => new RoleFill { Role = f.Role, Quality = f.Quality, InputLot = f.InputLot }).ToList() ?? new List<RoleFill>()
                };
                var mintedLot = gradedHold.ItemManager.Lots.Add(lot);
                if (!gradedHold.TryPutLot(recipe.Output.Key, recipe.OutputCount, mintedLot))
                {
                    gradedHold.ItemManager.Rewind(mark);
                    return (new FacilityRun
                    {
                        Recipe = run.Recipe,
                        Progress = recipe.Cycle,
                        Cycles = cycles,
                        InputLots = run.InputLots,
                        RoleFills = run.RoleFills,
                        AssemblyQuality = run.AssemblyQuality
                    }, Stall.Room, seconds);
                }
            }
            else if (!hold.TryPut(recipe.Output.Key, recipe.OutputCount))
            {
                return (new FacilityRun { Recipe = run.Recipe, Progress = recipe.Cycle, Cycles = cycles }, Stall.Room, seconds);
            }
            run = new FacilityRun { Recipe = run.Recipe, Progress = 0, Cycles = cycles };
            if (singleCycle || seconds <= 0) return (run, Stall.None, Math.Max(0.0, seconds));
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
public sealed class EntityHold : IGradedProductionHold
{
    private readonly Entity _entity;

    public EntityHold(Entity entity) => _entity = entity;

    public ItemManager ItemManager => _entity.ItemManager;

    public ProductionOrigin OriginOf(int facilityLot) =>
        new ProductionOrigin(_entity.Faction != null ? _entity.ItemManager.ItemData.RefOf(_entity.Faction) : default, _entity.Hull?.Lot ?? 0, facilityLot);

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

    public bool TryTakeGraded(IReadOnlyList<(string role, CultRecordKey design, int units)> slots,
        out List<(string role, CultRecordKey design, int lot, int units)> consumed)
    {
        consumed = new List<(string role, CultRecordKey design, int lot, int units)>();
        var taken = new List<(EquippedCargoBay bay, ItemInstance part, int2 origin)>();
        foreach (var (role, design, count) in slots)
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
                    var lot = part is CompoundCommodity compound ? compound.Lot : 0;
                    var qty = ((ICommodityStack) part).Quantity;
                    consumed.Add((role, design, lot, qty));
                    left -= qty;
                }
            }
            if (left == 0) continue;
            for (var at = taken.Count - 1; at >= 0; at--) taken[at].bay.TryStore(taken[at].part, taken[at].origin);
            consumed = null;
            return false;
        }
        return true;
    }

    public bool CanPutOutput(CultRecordKey design, int count)
    {
        if (count <= 0) return true;
        if (Room(design) < count) return false;
        var catalog = _entity.ItemManager.ItemData;
        if (StationWants.IsCommodityOutput(catalog, design)) return true;
        var itemData = catalog.Get<ItemData>(design);
        if (itemData?.Shape == null) return false;
        var remaining = count;
        foreach (var bay in StationWants.OutputBays(_entity, design))
        {
            var interior = bay.Data.InteriorShape;
            var occupied = new bool[interior.Width, interior.Height];
            foreach (var coord in interior.Coordinates)
                occupied[coord.x, coord.y] = bay.Occupancy[coord.x, coord.y] != null;
            while (remaining > 0)
            {
                var placed = false;
                foreach (var cargoCoord in interior.Coordinates)
                {
                    var fits = true;
                    foreach (var p in itemData.Shape.Coordinates)
                    {
                        var c = cargoCoord + p;
                        if (!interior[c] || occupied[c.x, c.y]) { fits = false; break; }
                    }
                    if (!fits) continue;
                    foreach (var p in itemData.Shape.Coordinates)
                    {
                        var c = cargoCoord + p;
                        occupied[c.x, c.y] = true;
                    }
                    remaining--;
                    placed = true;
                    break;
                }
                if (!placed) break;
            }
            if (remaining == 0) return true;
        }
        return false;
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
        if (units <= 0) return true;
        var data = _entity.ItemManager.ItemData.Get<SimpleCommodityData>(design);
        var maxStack = Math.Max(1, data.MaxStack);
        var bays = StationWants.OutputBays(_entity, design).ToArray();
        var added = new List<(EquippedCargoBay bay, SimpleCommodity stack, int qty)>();
        var left = units;
        foreach (var bay in bays)
        {
            if (left == 0) break;
            foreach (var held in bay.Cargo.Keys.OfType<SimpleCommodity>().Where(c => c.Data.Key.Equals(design)).ToArray())
            {
                if (left == 0) break;
                var free = maxStack - held.Quantity;
                if (free <= 0) continue;
                var chunk = Math.Min(left, free);
                var part = new SimpleCommodity { Data = new CultRecordRef<ItemData>(design), Quantity = chunk };
                if (bay.TryStore(part, bay.Cargo[held]))
                {
                    added.Add((bay, held, chunk));
                    left -= chunk;
                }
            }
        }
        while (left > 0)
        {
            var chunk = Math.Min(left, maxStack);
            var part = new SimpleCommodity { Data = new CultRecordRef<ItemData>(design), Quantity = chunk };
            var stored = false;
            foreach (var bay in bays)
            {
                foreach (var coord in bay.Data.InteriorShape.Coordinates)
                {
                    if (!bay.ItemFits(part, coord)) continue;
                    if (bay.TryStore(part, coord))
                    {
                        added.Add((bay, part, chunk));
                        left -= chunk;
                        stored = true;
                        break;
                    }
                }
                if (stored) break;
            }
            if (!stored)
            {
                for (var i = added.Count - 1; i >= 0; i--) added[i].bay.Remove(added[i].stack, added[i].qty);
                return false;
            }
        }
        _entity.RecordProducedCommodityUnits(units);
        return true;
    }

    public bool TryPutLot(CultRecordKey design, int count, int lot)
    {
        if (count <= 0) return true;
        var catalog = _entity.ItemManager.ItemData;
        var bays = StationWants.OutputBays(_entity, design).ToArray();
        if (StationWants.IsCommodityOutput(catalog, design))
        {
            var data = catalog.Get<CompoundCommodityData>(design);
            if (data == null) return false;
            var maxStack = Math.Max(1, data.MaxStack);
            var added = new List<(EquippedCargoBay bay, CompoundCommodity stack, int qty)>();
            var left = count;
            foreach (var bay in bays)
            {
                if (left == 0) break;
                foreach (var held in bay.Cargo.Keys.OfType<CompoundCommodity>().Where(c => c.Data.Key.Equals(design) && c.Lot == lot).ToArray())
                {
                    if (left == 0) break;
                    var free = maxStack - held.Quantity;
                    if (free <= 0) continue;
                    var chunk = Math.Min(left, free);
                    var part = new CompoundCommodity { Data = new CultRecordRef<ItemData>(design), Lot = lot, Quantity = chunk };
                    if (bay.TryStore(part, bay.Cargo[held]))
                    {
                        added.Add((bay, held, chunk));
                        left -= chunk;
                    }
                }
            }
            while (left > 0)
            {
                var chunk = Math.Min(left, maxStack);
                var part = new CompoundCommodity { Data = new CultRecordRef<ItemData>(design), Lot = lot, Quantity = chunk };
                var stored = false;
                foreach (var bay in bays)
                {
                    foreach (var coord in bay.Data.InteriorShape.Coordinates)
                    {
                        if (!bay.ItemFits(part, coord)) continue;
                        if (bay.TryStore(part, coord))
                        {
                            added.Add((bay, part, chunk));
                            left -= chunk;
                            stored = true;
                            break;
                        }
                    }
                    if (stored) break;
                }
                if (!stored)
                {
                    for (var i = added.Count - 1; i >= 0; i--) added[i].bay.Remove(added[i].stack, added[i].qty);
                    return false;
                }
            }
            return true;
        }

        var placed = new List<(EquippedCargoBay bay, CraftedItemInstance instance)>();
        for (var i = 0; i < count; i++)
        {
            var instance = _entity.ItemManager.CreateInstance(lot);
            var storedBay = bays.FirstOrDefault(bay => bay.TryStore(instance));
            if (storedBay == null)
            {
                for (var r = placed.Count - 1; r >= 0; r--) placed[r].bay.Remove(placed[r].instance);
                return false;
            }
            placed.Add((storedBay, instance));
        }
        return true;
    }
}
