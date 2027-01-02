using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;

// What a station buys (aetheria-living-world:ruling:installed-gear-decides-what-a-station-buys): the goods its installed
// recipe facilities draw, by what each is tooled for (ruling facilities-tooled-retooling-is-investment: a processing unit stocks the
// inputs of its one tooled recipe, a mine the ores its ground holds; Tooling.RunList decides the draws), the goods its installed habitation modules' tables name (the crew eats), and, when it has a product bay, the
// goods of the haul orders that start at its orbit (ruling transit-depots-buy-for-onward-haul). Derived on every call from the station's
// gear and the catalog, stored nowhere. StationServices.TrySellPart is gated by it and limited by the bays' room.
//
// Where goods land (ruling station-bays-by-category): every bay has one role, its design's (CargoBayData.Role). Drawn and crew goods
// land only in the Ingredients bays; outputs and ordered goods only in the Products bays (a silo is one); gear and pawned goods never
// pass through here, they are the Stock bays'. A station with outputs and no product bay has no room for them.
//
// How much of a product a station holds (cut facility-output-room): each product holds an even share of the product bays, Allocation,
// floor(product cells / products) x the product's MaxStack (a good a haul order names has a share as a product has). A recipe starts only
// when its product has room (CanStart), and a station draws an ore only while some recipe that takes it can start, so a full product stops
// its ores being bought while the station keeps running its other recipes. Prior art: X4's per-ware storage allocation (a full ware stops
// that production, the station keeps running the rest) and Factorio's per-product output slot.
//
// How much of a drawn good a station holds (rulings stations-buy-ingredients-to-target-share, ores-fill-metal-roles): the other half of the
// same division, per slot. A slot is one Input or Upkeep of an installed recipe (its one good) or one role of it (every good that fills
// the role): a role is one pooled share, not one per filler, and an explicit input's share counts only its good, so a role's fillers cannot
// crowd out a partner input. The ingredient bays' cells are divided among the slots in proportion to the rate the facilities consume them
// (Shares), whole cells, so no one ingredient arriving first can fill the bays and starve its partners; a good is wanted while some slot it
// fills is below its share. How many cells of each role a generated station gets is Need, applied by LoadoutGenerator.FitRoleBays. Prior art:
// X4 allots storage per ware for what a station buys as for what it makes, and substitutable stock-keeping units are pooled into one
// order-up-to level in inventory control (risk pooling).
public static class StationWants
{
    public static IReadOnlyCollection<CultRecordKey> Of(Entity station)
    {
        var wants = Drawn(station);
        wants.UnionWith(Ordered(station));
        return wants;
    }

    // The bays of a role.
    public static IEnumerable<EquippedCargoBay> RoleBays(Entity station, BayRole role) => station.CargoBays.Where(bay => bay.Data.Role == role);

    // Where a bought or delivered good may land and how much of it: the ingredient bays, up to the most room any slot the good fills has
    // (its share less what the bays hold of the slot's goods), when the station draws it; the product bays, up to the good's share (Room), when the station wants it through a haul order.
    // The one owner of where a good lands and how much; none when the station does not want it.
    public static IEnumerable<(IReadOnlyList<EquippedCargoBay> Bays, int Room)> Landing(Entity station, CultRecordKey good) =>
        LandingOf(station, Drawn(station), Shares(station), Ordered(station).ToHashSet(), good);

    private static IEnumerable<(IReadOnlyList<EquippedCargoBay> Bays, int Room)> LandingOf(Entity station, HashSet<CultRecordKey> drawn,
        IReadOnlyList<Slot> shares, HashSet<CultRecordKey> ordered, CultRecordKey good)
    {
        if (drawn.Contains(good))
        {
            var bays = RoleBays(station, BayRole.Ingredients).ToArray();
            yield return (bays, RoomOf(shares, bays, good));
        }
        if (ordered.Contains(good)) yield return (RoleBays(station, BayRole.Products).ToArray(), Room(station, good));
    }

    public static bool IsCommodityOutput(CultCache catalog, CultRecordKey good)
    {
        var item = catalog.Get<ItemData>(good);
        return item is SimpleCommodityData || item is CompoundCommodityData;
    }

    private static ItemInstance ProbeStack(CultCache catalog, CultRecordKey good) =>
        catalog.Get<ItemData>(good) is CompoundCommodityData
            ? new CompoundCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 1 }
            : new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 1 };

    // Of the goods, those the station would take a unit of now: it wants the good (Landing), has room for it and a bay with a place for a
    // unit. What a station wants is derived from its gear on every read, so this asks once for all the goods: a hauler asks on every call.
    public static HashSet<CultRecordKey> Takable(Entity station, IEnumerable<CultRecordKey> goods)
    {
        var catalog = station.ItemManager.ItemData;
        var drawn = Drawn(station);
        var shares = Shares(station);
        var ordered = Ordered(station).ToHashSet();
        return goods.Where(good => LandingOf(station, drawn, shares, ordered, good).Any(landing => landing.Room > 0
            && landing.Bays.Any(bay => bay.TryFindSpace(ProbeStack(catalog, good))))).ToHashSet();
    }

    public static IEnumerable<EquippedCargoBay> Bays(Entity station, CultRecordKey good) => Landing(station, good).SelectMany(landing => landing.Bays);

    // The bays a facility's output may land in: Products for commodities, Stock for non-commodity crafted items. The one owner of where a facility output lands.
    public static IEnumerable<EquippedCargoBay> OutputBays(Entity station, CultRecordKey good) =>
        RoleBays(station, IsCommodityOutput(station.ItemManager.ItemData, good) ? BayRole.Products : BayRole.Stock);

    // The units of a good the station may hold in its output bays: Products cells partitioned evenly across commodity Makes + Ordered
    // (each share worth at least one stack when the bay fits one); Stock cells partitioned evenly across non-commodity crafted Makes
    // divided by footprint (at least one unit when Stock bays have enough cells for one). Null (no bound) when nothing occupies that
    // partition; 0 when the matching bays cannot fit even one unit. Derived on every call, stored nowhere.
    public static int? Allocation(Entity station, CultRecordKey good)
    {
        var catalog = station.ItemManager.ItemData;
        var outputs = Makes(station);
        if (IsCommodityOutput(catalog, good))
        {
            var commodityOutputs = outputs.Where(output => IsCommodityOutput(catalog, output)).ToArray();
            var orderedCommodities = Ordered(station).Where(order => IsCommodityOutput(catalog, order)).ToArray();
            var slots = commodityOutputs.Concat(orderedCommodities).Distinct().Count();
            if (slots == 0) return null;
            var cells = RoleBays(station, BayRole.Products).Sum(bay => bay.Data.InteriorShape.Coordinates.Length);
            var commodityFootprint = Math.Max(1, catalog.Get<ItemData>(good)?.Shape?.Coordinates.Length ?? 1);
            if (cells < commodityFootprint) return 0;
            var stacksPerSlot = Math.Max(1, cells / slots / commodityFootprint);
            return (int) Math.Min((long) stacksPerSlot * Stack(catalog, good), int.MaxValue);
        }
        var stockOutputs = outputs.Where(output => !IsCommodityOutput(catalog, output)).ToArray();
        if (stockOutputs.Length == 0) return null;
        var stockCells = RoleBays(station, BayRole.Stock).Sum(bay => bay.Data.InteriorShape.Coordinates.Length);
        var footprint = Math.Max(1, catalog.Get<ItemData>(good)?.Shape?.Coordinates.Length ?? 1);
        if (stockCells < footprint) return 0;
        return Math.Max(1, stockCells / stockOutputs.Length / footprint);
    }

    // The units of a good that may still be stored in the product bays: its share less what they hold, int.MaxValue with no bound.
    // The one decision of room: a recipe starts on it (CanStart, EntityHold.Room) and a sale of an ordered good stops at it.
    public static int Room(Entity station, CultRecordKey good)
    {
        var allocation = Allocation(station, good);
        return allocation == null ? int.MaxValue : Math.Max(0, allocation.Value - OutputBays(station, good).Sum(bay => bay.Count(good)));
    }

    // Whether the recipe's product has room for one more cycle's output.
    public static bool CanStart(Entity station, RecipeData recipe) => Room(station, recipe.Output.Key) >= recipe.OutputCount;

    // The run list of each installed recipe facility unit: two units of one design are two lists. What a unit runs is Tooling's to say
    // (a processing unit its tooled recipe, a mine the ores its ground holds); tooling is what decides the draws, so Need, the shares
    // and the legs follow it.
    private static IEnumerable<IReadOnlyList<RecipeData>> FacilityRuns(Entity station)
    {
        var catalog = station.ItemManager.ItemData;
        (CultRecordKey design, float amount)[] ground = null;
        foreach (var equipped in station.Equipment)
        {
            if (!StationKinds.IsRecipeFacility(station.ItemManager.GetData(equipped.EquippableItem))) continue;
            yield return Tooling.RunList(station, equipped.EquippableItem, () => ground ??= Deposits.Of(station.Zone, catalog));
        }
    }

    private static IEnumerable<RecipeData> FacilityRecipes(Entity station) => FacilityRuns(station).SelectMany(run => run);

    // Every good the station's installed recipe facilities consume, startable or not: what a standing haul order may carry to it (a
    // seeded leg waits on room and never writes an order for a good no installed recipe takes). The crew's table is not here: it is
    // bought by sale, never hauled by a seeded leg. Drawn is the startable part.
    public static IReadOnlyCollection<CultRecordKey> Consumed(Entity station) =>
        FacilityRecipes(station).SelectMany(recipe => Production.Draws(station.ItemManager.ItemData, recipe)).ToHashSet();

    // The goods its installed recipe facilities make: the set Allocation builds.
    public static IReadOnlyCollection<CultRecordKey> Makes(Entity station) => FacilityRecipes(station).Select(recipe => recipe.Output.Key).ToHashSet();

    private static HashSet<CultRecordKey> Drawn(Entity station)
    {
        var catalog = station.ItemManager.ItemData;
        var wants = new HashSet<CultRecordKey>();
        foreach (var recipe in FacilityRecipes(station).Where(recipe => CanStart(station, recipe)))
            foreach (var draw in Production.Draws(catalog, recipe))
                wants.Add(draw);
        wants.UnionWith(Crew(station));
        return wants;
    }

    // What its crew eats: the table of every habitation unit that runs (the module defines what and how much it consumes).
    private static IEnumerable<CultRecordKey> Crew(Entity station) =>
        station.Equipment.Where(unit => unit.Enabled.Value && !unit.EquippableItem.IsDestroyed)
            .SelectMany(unit => unit.Behaviors.Select(behavior => behavior.Data).OfType<HabitationData>())
            .SelectMany(habitation => habitation.Table.Where(row => row.Commodity.IsSet()).Select(row => row.Commodity.Key));

    // How many cycles of one slot's draw a generated station's ingredient bays hold, and how many cycles of each product its product bays
    // hold: balance knobs (ruling economy-numbers-are-sim-tuned-knobs), beside LoadoutGenerator.StationStockShare. Tuned on tooled run lists
    // (one recipe a unit; cut facility-tooling r3): IngredientCycles x ProductCycles over {2, 4, 8, 16} x {2, 4, 8}, economy balance
    // --region --drain --loop on seeds 1 2 3 69 97, 24 sim h. At 4 x 8: H-region-idle 2, refineries at Inputs >= 90 6 of 38, rigs at Room > 50
    // with an in-faction consumer 3 of 98 (at 2 x 2: 3, 11, 5). Product depth 8 is what halves the rigs at Room > 50 (61 -> 38); ingredient
    // depth 4 is the least that takes a station past one 4-cell bay (its Iron recipe takes 3 ore units a cycle: 2 cycles fit 10 units of the
    // role, 4 fit 50, 16 fit no further bay). The cycles do not set how many sorties the entrance takes: EntranceSorties does. To reproduce an
    // arm, set the constant and run `economy balance --region --drain --loop 1 2 3 69 97`.
    public const int IngredientCycles = 4;
    public const int ProductCycles = 8;

    // How many sorties of the ore its ground yields the entrance's ingredient bays hold, so the entrance takes ore for that many sorties in a
    // row before it fills (ruling station-intake-few-sorties, read as 3 to 6 sorties; ruling entrance-tooling-by-sortie-yield): a balance knob
    // (economy-numbers-are-sim-tuned-knobs). Sizing the pool from IngredientCycles could not do it: the cycle depth stops at two 4-cell bays
    // whatever a sortie brings (cut facility-tooling h2: seeds 1 and 97 filled in one sortie at 4 to 16 cycles), and the sortie is what differs
    // by seed. A bay is 4 cells, 3 of them held by crew-only goods in the first, so the role pool is 10, 50, 90, 130 ... units: the entrance
    // fills where a sortie brings home about a third of a pool that size. Entrance sorties to fill on seeds 1 2 3 69 97 (the harness's drain),
    // 4 sorties: 3 7 4 8 4; 3 sorties (shipped): 3 7 4 4 3; 2 sorties: 2 7 1 4 2. Seed 2 (8 units a sortie) has no pool between 10 (2 sorties)
    // and 50 (7).
    public const float EntranceSorties = 3f;

    // The cells of a role a station needs, the one measure FitRoleBays fits to. A cell holds one stack of one good, so each slot takes at
    // least one cell. Ingredients: per slot, the more of its floor, IngredientCycles x the units one combined cycle of the installed
    // run lists takes of it, and for a station that buys sorties (a rig) EntranceSorties x the units a sortie to its ground brings of the slot's goods,
    // in cells of its stack, plus one cell per good only the crew's table names. Products: per made good, the more
    // of one cell and ProductCycles x the units one combined cycle makes, in cells. Stock needs none. Derived on every call.
    public static int Need(Entity station, BayRole role, Deposits.SortieRig? sortieRig = null)
    {
        var catalog = station.ItemManager.ItemData;
        if (role == BayRole.Ingredients)
        {
            var slots = Slots(station);
            var sortie = sortieRig is Deposits.SortieRig rig ? Deposits.Sortie(station.Zone, catalog, station.ItemManager.GameplaySettings, rig).ToDictionary(entry => entry.design, entry => (double) entry.amount) : null;
            double Brought(Slot slot) => sortie == null ? 0 : slot.Goods.Sum(good => sortie.TryGetValue(good, out var units) ? units : 0);
            var cells = slots.Sum(slot => Math.Max(slot.FloorCells(catalog), Math.Max((int) Math.Ceiling(IngredientCycles * slot.Units / slot.Stack(catalog) - 1e-9),
                (int) Math.Ceiling(EntranceSorties * Brought(slot) / slot.Stack(catalog) - 1e-9))));
            return cells + CrewOnly(station, slots).Count();
        }
        if (role != BayRole.Products) return 0;
        var made = new Dictionary<CultRecordKey, double>();
        foreach (var run in FacilityRuns(station))
            foreach (var recipe in run)
                if (IsCommodityOutput(catalog, recipe.Output.Key))
                    made[recipe.Output.Key] = (made.TryGetValue(recipe.Output.Key, out var count) ? count : 0) + recipe.OutputCount;
        return made.Sum(good => Math.Max(1, (int) Math.Ceiling(ProductCycles * good.Value / Stack(catalog, good.Key) - 1e-9)));
    }

    private static IEnumerable<CultRecordKey> CrewOnly(Entity station, IReadOnlyList<Slot> slots) =>
        Crew(station).Where(good => !slots.Any(slot => slot.Goods.Contains(good))).Distinct();

    private static int BayCells(Entity station) => RoleBays(station, BayRole.Ingredients).Sum(bay => bay.Data.InteriorShape.Coordinates.Length);

    private static int Stack(CultCache catalog, CultRecordKey good) =>
        catalog.Get<ItemData>(good) is CompoundCommodityData compound ? compound.MaxStack : catalog.Get<SimpleCommodityData>(good)?.MaxStack ?? 1;

    // The cells the slots' floors and the crew's goods take: one cycle of each slot, at least one cell per slot. A hull whose floors exceed
    // its ingredient cells cannot start a cycle of every slot at once.
    public static int FloorCells(Entity station)
    {
        var slots = Slots(station);
        return slots.Sum(slot => slot.FloorCells(station.ItemManager.ItemData)) + CrewOnly(station, slots).Count();
    }

    // A slot of the installed recipe facilities: one Input or Upkeep (its good) or one role (its fillers). Slots of the same goods merge:
    // Rate is the units a second the facilities take through it, Floor the most one cycle takes, Units what one combined cycle of every run
    // list takes. Share is set by Shares.
    public sealed class Slot
    {
        public IReadOnlyList<CultRecordKey> Goods;
        public double Rate;
        public int Floor;
        public double Units;
        // The units the slot may hold: whole cells of its smallest stack.
        public int Share;

        public int Stack(CultCache catalog) => Goods.Min(good => StationWants.Stack(catalog, good));
        public int FloorCells(CultCache catalog) => Math.Max(1, (int) Math.Ceiling(Floor / (double) Stack(catalog) - 1e-9));
    }

    // The slots of the installed recipe facilities, in the order their goods first appear.
    private static IReadOnlyList<Slot> Slots(Entity station)
    {
        var catalog = station.ItemManager.ItemData;
        var slots = new Dictionary<string, Slot>();
        void Add(double rate, int count, IReadOnlyCollection<CultRecordKey> goods)
        {
            var ordered = goods.OrderBy(good => good.Value, StringComparer.Ordinal).ToArray();
            var id = string.Join("|", ordered.Select(good => good.Value));
            if (!slots.TryGetValue(id, out var slot)) slots[id] = slot = new Slot { Goods = ordered };
            slot.Rate += rate;
            slot.Floor = Math.Max(slot.Floor, count);
            slot.Units += count;
        }
        foreach (var run in FacilityRuns(station))
        {
            var cycles = run.Sum(recipe => (double) recipe.Cycle);
            if (cycles <= 0) continue;
            foreach (var recipe in run)
            {
                foreach (var input in recipe.Inputs.Concat(recipe.Upkeep)) Add(input.Count / cycles, input.Count, new[] { input.Commodity.Key });
                foreach (var role in Recipes.RoleInputsOf(catalog, recipe)) Add(role.Count / cycles, role.Count, Recipes.Fillers(catalog, role.Name));
            }
        }
        return slots.Values.ToList();
    }

    // The slots with their shares: every slot first holds the cells of one cycle (its floor, at least one cell); the cells left of the
    // ingredient bays after the floors and the crew-only goods are divided by slot rate, whole cells, so the shares together never exceed
    // the ingredient bays' cells. A good only the crew's table names holds one cell, as a slot of its own. When the floors alone exceed the
    // cells the hull is at fault: the shares are the floors (FloorCells reads the excess). Derived on every call, stored nowhere: a facility
    // removed takes its shares with it. Stock above a share is kept (Room reads 0), never removed.
    public static IReadOnlyList<Slot> Shares(Entity station)
    {
        var catalog = station.ItemManager.ItemData;
        var slots = Slots(station);
        var total = slots.Sum(slot => slot.Rate);
        var crew = CrewOnly(station, slots).ToArray();
        var left = BayCells(station) - slots.Sum(slot => slot.FloorCells(catalog)) - crew.Length;
        foreach (var slot in slots)
        {
            // The share is a ratio of whole numbers: a quotient that is 8 to the last digit must not floor to 7.
            var extra = left > 0 && total > 0 ? (int) Math.Floor(left * slot.Rate / total + 1e-9) : 0;
            slot.Share = (slot.FloorCells(catalog) + extra) * slot.Stack(catalog);
        }
        return slots.Concat(crew.Select(good => new Slot { Goods = new[] { good }, Share = Stack(catalog, good) })).ToList();
    }

    // The room of a good in the ingredient bays: the most, over the slots it fills, of the slot's share less what the bays hold of every good
    // that fills it; 0 when no slot has room.
    private static int RoomOf(IReadOnlyList<Slot> shares, IReadOnlyList<EquippedCargoBay> bays, CultRecordKey good) =>
        shares.Where(slot => slot.Goods.Contains(good)).Select(slot => slot.Share - slot.Goods.Sum(filler => bays.Sum(bay => bay.Count(filler)))).DefaultIfEmpty(0).Max() is var room && room > 0 ? room : 0;

    // The units of each drawn good the station would hold with its bays empty: the most any slot it fills may hold (the good's cap; its
    // room is Landing's). Read by the harness; no decision reads it.
    public static IReadOnlyDictionary<CultRecordKey, int> Holding(Entity station)
    {
        var holding = new Dictionary<CultRecordKey, int>();
        foreach (var slot in Shares(station))
            foreach (var good in slot.Goods)
                holding[good] = Math.Max(holding.TryGetValue(good, out var held) ? held : 0, slot.Share);
        return holding;
    }

    private static IEnumerable<CultRecordKey> Ordered(Entity station)
    {
        if (!(station is OrbitalEntity { OrbitData: var orbit }) || !orbit.IsSet() || !station.CargoBays.Any(bay => bay.Data.Role == BayRole.Products))
            return Enumerable.Empty<CultRecordKey>();
        return station.ItemManager.ItemData.GetAll<HaulOrderData>().Where(order => order.From.Key.Equals(orbit))
            .SelectMany(order => order.Goods.Select(good => good.Key)).ToArray();
    }
}

// A standing haul order: goods that move from one station's orbit to another's, keyed haul-order:<id>. A run document: saved
// with the run, cleared, replaced and discarded with it. Fixed until offices issue orders (ruling transit-depots-buy-for-onward-haul);
// From and To are the stations' orbit records until installations give a station a key of its own.
[CultDocument("aetheria.haulorderdata", "1"), MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class HaulOrderData
{
    [JsonProperty("from"), Key(0)] public CultRecordRef<OrbitData> From;
    [JsonProperty("to"), Key(1)] public CultRecordRef<OrbitData> To;
    [JsonProperty("goods"), Key(2)] public List<CultRecordRef<ItemData>> Goods = new List<CultRecordRef<ItemData>>();
    // What stood this order up (scenario:<id>), so a reader can tell a staged order from one an office issues.
    [JsonProperty("commitment"), Key(3)] public string Commitment;

    public static CultRecordKey KeyOf(string id) => new CultRecordKey("haul-order:" + id);
}

// What a hauler last saw at its To station's door (ruling hauler-remembers-what-it-saw): for each good of its order that it carried there,
// whether the station refused it (Left, units refused) and when (zone time of the visit). The hauler's own knowledge, set
// at the door and read to choose its leg and its load; saved with it (EntityPack Key 25). A sight lives HaulRun.SightLife seconds.
[MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class HaulSeen
{
    [JsonProperty("sights"), Key(0)] public List<HaulSight> Sights = new List<HaulSight>();

    // A copy no later visit changes: what a pack holds and what the ship holds are never one list.
    public HaulSeen Copy() => new HaulSeen { Sights = Sights.Select(sight => new HaulSight { Good = sight.Good, At = sight.At, Left = sight.Left }).ToList() };
}

[MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class HaulSight
{
    [JsonProperty("good"), Key(0)] public CultRecordRef<ItemData> Good;
    [JsonProperty("at"), Key(1)] public double At;
    [JsonProperty("left"), Key(3)] public int Left;
    // Element identity: minted by the cache on write; "" means unset.
    [Key(2)] [CultElementId] public string Id = "";
}
