using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;

// What a station buys (aetheria-living-world:ruling:installed-gear-decides-what-a-station-buys): the goods its installed
// recipe facilities draw, the goods its installed habitation modules' tables name (the crew eats), and, when it carries a silo,
// the goods of the haul orders that start at its orbit (ruling transit-depots-buy-for-onward-haul). Derived on every call from the station's gear and the catalog, stored nowhere.
// StationServices.TrySellPart is gated by it and limited by the bays' room.
//
// Where goods land and how much of a product a station holds (cut facility-output-room). A station with a silo keeps what its
// facilities make there, and each product holds an even share of the silo: Allocation, floor(silo cells / products) x the
// product's MaxStack (a good a haul order names has a share of the silo as a product has). A recipe starts only when its product has room (CanStart), and a station draws an ore only while some recipe
// that takes it can start, so a full product stops its ores being bought while the station keeps running its other recipes. Prior
// art: X4's per-ware storage allocation (a full ware stops that production, the station keeps running the rest) and Factorio's
// per-product output slot. A station with no silo has no bound on outputs: they land in any bay and Room happens at the put.
//
// How much of a drawn good a station holds (ruling stations-buy-ingredients-to-target-share): the other half of the same division of
// the hold. The stock bays' cells are shared among the ingredients of the installed recipes in proportion to the rate the facilities
// consume them (Holding), so no one ingredient arriving first can fill the bays and starve its partners; each stops being wanted at
// its share. Prior art: X4 allots storage per ware for what a station buys as for what it makes, and an order-up-to level per input
// is the inventory-control form of a cap on each input. Allocation is the output side, Holding the input side.
public static class StationWants
{
    public static IReadOnlyCollection<CultRecordKey> Of(Entity station)
    {
        var wants = Drawn(station);
        wants.UnionWith(Ordered(station));
        return wants;
    }

    // Where a bought or delivered good may land and how much of it: the non-silo bays, up to the good's Holding less what the station
    // holds of it, when an installed recipe facility draws it (a drawn good is stock, never silo content); the silo bays, up to the
    // good's share of the silo (Room), when the station wants it through a haul order (a transit depot holds goods in its silo, never
    // in its stock bay). The one owner of where a good lands and how much; none when the station does not want it.
    public static IEnumerable<(IReadOnlyList<EquippedCargoBay> Bays, int Room)> Landing(Entity station, CultRecordKey good) =>
        LandingOf(station, Drawn(station), Holding(station), Ordered(station).ToHashSet(), good);

    private static IEnumerable<(IReadOnlyList<EquippedCargoBay> Bays, int Room)> LandingOf(Entity station, HashSet<CultRecordKey> drawn,
        IReadOnlyDictionary<CultRecordKey, int> holding, HashSet<CultRecordKey> ordered, CultRecordKey good)
    {
        if (drawn.Contains(good))
            yield return (station.CargoBays.Where(bay => !(bay.Data is SiloData)).ToArray(), Math.Max(0, holding[good] - station.CargoBays.Sum(bay => bay.Count(good))));
        if (ordered.Contains(good)) yield return (station.CargoBays.Where(bay => bay.Data is SiloData).ToArray(), Room(station, good));
    }

    // Of the goods, those the station would take a unit of now: it wants the good (Landing), has room for it and a bay with a place for a
    // unit. What a station wants is derived from its gear on every read, so this asks once for all the goods: a hauler asks on every call.
    public static HashSet<CultRecordKey> Takable(Entity station, IEnumerable<CultRecordKey> goods)
    {
        var drawn = Drawn(station);
        var holding = Holding(station);
        var ordered = Ordered(station).ToHashSet();
        return goods.Where(good => LandingOf(station, drawn, holding, ordered, good).Any(landing => landing.Room > 0
            && landing.Bays.Any(bay => bay.TryFindSpace(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 1 })))).ToHashSet();
    }

    public static IEnumerable<EquippedCargoBay> Bays(Entity station, CultRecordKey good) => Landing(station, good).SelectMany(landing => landing.Bays);

    // The bays a facility's output may land in: the silo bays when the station has one, else every bay. The one owner of where
    // a facility output lands.
    public static IEnumerable<EquippedCargoBay> OutputBays(Entity station, CultRecordKey good) =>
        station.CargoBays.Any(bay => bay.Data is SiloData) ? station.CargoBays.Where(bay => bay.Data is SiloData) : station.CargoBays;

    // The units of a good the station may hold in its silo: the silo's cells divided evenly among the distinct goods that land there,
    // the outputs of its recipe facilities and the goods of its haul orders, each share worth that many full stacks of the good. Null
    // (no bound) without a silo or a recipe facility (a depot with no facility holds what its orders name). Derived on every call,
    // stored nowhere.
    public static int? Allocation(Entity station, CultRecordKey good)
    {
        var silos = station.CargoBays.Where(bay => bay.Data is SiloData).ToArray();
        if (silos.Length == 0) return null;
        var outputs = Makes(station);
        if (outputs.Count == 0) return null;
        var slots = outputs.Concat(Ordered(station)).Distinct().Count();
        var cells = silos.Sum(bay => bay.Data.InteriorShape.Coordinates.Length);
        var stack = station.ItemManager.ItemData.Get<SimpleCommodityData>(good)?.MaxStack ?? 0;
        return cells / slots * stack;
    }

    // The units of a good that may still be stored in the silo: its share less what the output bays hold, int.MaxValue with no bound.
    // The one decision of room: a recipe starts on it (CanStart, EntityHold.Room) and a sale of an ordered good stops at it.
    public static int Room(Entity station, CultRecordKey good)
    {
        var allocation = Allocation(station, good);
        return allocation == null ? int.MaxValue : Math.Max(0, allocation.Value - OutputBays(station, good).Sum(bay => bay.Count(good)));
    }

    // Whether the recipe's product has room for one more cycle's output.
    public static bool CanStart(Entity station, RecipeData recipe) => Room(station, recipe.Output.Key) >= recipe.OutputCount;

    // The run list of each installed recipe facility unit: two units of one design are two lists.
    private static IEnumerable<IReadOnlyList<RecipeData>> FacilityRuns(Entity station)
    {
        var catalog = station.ItemManager.ItemData;
        foreach (var equipped in station.Equipment)
        {
            var design = station.ItemManager.GetData(equipped.EquippableItem);
            if (StationKinds.IsRecipeFacility(design)) yield return Production.RunList(catalog, catalog.RefOf(design).Key);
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

    // The share of the stock bays' room, after the gear stock, that the facility ingredients may fill together: a balance knob (ruling
    // economy-numbers-are-sim-tuned-knobs), beside LoadoutGenerator.StationStockShare, which is the gear stock's.
    public const float IngredientShare = 1.0f;

    // The stock bays' cells that gear (anything that is not a commodity stack) does not occupy: the room the ingredients divide.
    public static int StockRoom(Entity station) =>
        station.CargoBays.Where(bay => !(bay.Data is SiloData))
            .Sum(bay => bay.Data.InteriorShape.Coordinates.Count(cell => bay.Occupancy[cell.x, cell.y] == null || bay.Occupancy[cell.x, cell.y] is ICommodityStack));

    // The units of each drawn good the station will hold, the input side of the division of the hold. Every installed recipe facility
    // unit consumes round-robin over its run list, so each slot of each recipe (an Input, an Upkeep, a role) is taken at count / (sum of
    // the list's cycles). A role slot is one slot: its rate is shared evenly by the goods that can fill it, so the shares of a good are the
    // part of W (the sum of the slot rates) its slots carry. Every good first holds one cycle of the largest slot it fills (Floor), so
    // a cycle can always start; the rest of IngredientShare x StockRoom, in MaxStack units, is divided by those parts, so the shares
    // together never exceed the target. When the floors alone exceed it the hull is at fault: the shares are the floors (FloorCells
    // reads the excess). A good only the crew's table names holds one stack. Derived on every call, stored nowhere: a facility removed
    // takes its shares with it. Held is counted over every bay, so a product the station also consumes counts toward its share, and
    // stock above a share is kept (Room reads 0), never removed.
    public static IReadOnlyDictionary<CultRecordKey, int> Holding(Entity station)
    {
        var catalog = station.ItemManager.ItemData;
        var (floors, weights) = Slots(station);
        var total = weights.Values.Sum();
        var holding = new Dictionary<CultRecordKey, int>();
        var left = IngredientShare * StockRoom(station) - FloorCells(station, floors);
        foreach (var (good, floor) in floors)
        {
            // The share is a ratio of whole numbers: a quotient that is 8 to the last digit must not floor to 7.
            var extra = left > 0 ? (int) Math.Floor(left * Stack(catalog, good) * weights[good] / total + 1e-9) : 0;
            holding[good] = floor + extra;
        }
        foreach (var good in Crew(station))
            if (!holding.ContainsKey(good)) holding[good] = Stack(catalog, good);
        return holding;
    }

    private static int Stack(CultCache catalog, CultRecordKey good) =>
        catalog.Get<ItemData>(good) is CompoundCommodityData compound ? compound.MaxStack : catalog.Get<SimpleCommodityData>(good)?.MaxStack ?? 1;

    // The cells the floors take: each good's one-cycle floor in MaxStack units. A hull whose floors exceed its stock room cannot start a cycle
    // of every slot at once.
    public static double FloorCells(Entity station) => FloorCells(station, Slots(station).Floors);

    private static double FloorCells(Entity station, IReadOnlyDictionary<CultRecordKey, int> floors) =>
        floors.Sum(floor => (double) floor.Value / Stack(station.ItemManager.ItemData, floor.Key));

    // Per drawn good of the installed recipe facilities: its floor (the largest count of a slot it fills) and its weight (the sum, over the
    // slots it can fill, of the slot's rate shared by that slot's fillers).
    private static (IReadOnlyDictionary<CultRecordKey, int> Floors, IReadOnlyDictionary<CultRecordKey, double> Weights) Slots(Entity station)
    {
        var catalog = station.ItemManager.ItemData;
        var floors = new Dictionary<CultRecordKey, int>();
        var weights = new Dictionary<CultRecordKey, double>();
        void Slot(double rate, int count, IReadOnlyCollection<CultRecordKey> goods)
        {
            foreach (var good in goods)
            {
                floors[good] = Math.Max(floors.TryGetValue(good, out var floor) ? floor : 0, count);
                weights[good] = (weights.TryGetValue(good, out var weight) ? weight : 0) + rate / goods.Count;
            }
        }
        foreach (var run in FacilityRuns(station))
        {
            var cycles = run.Sum(recipe => (double) recipe.Cycle);
            if (cycles <= 0) continue;
            foreach (var recipe in run)
            {
                foreach (var input in recipe.Inputs.Concat(recipe.Upkeep)) Slot(input.Count / cycles, input.Count, new[] { input.Commodity.Key });
                foreach (var role in Recipes.RoleInputsOf(catalog, recipe)) Slot(role.Count / cycles, role.Count, Recipes.Fillers(catalog, role.Name));
            }
        }
        return (floors, weights);
    }

    private static IEnumerable<CultRecordKey> Ordered(Entity station)
    {
        if (!(station is OrbitalEntity { OrbitData: var orbit }) || !orbit.IsSet() || !station.CargoBays.Any(bay => bay.Data is SiloData))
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
