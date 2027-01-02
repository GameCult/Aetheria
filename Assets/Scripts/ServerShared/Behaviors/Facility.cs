using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;

// The facility gear a station carries to run recipes: a GearData of HardpointType Facility whose Behaviors hold one of these. The type
// says where it mounts (a hull's Facility rows), this says it runs recipes. It holds no field of its own: which recipes a facility
// runs is derived from RecipeData.Facility, so no list is stored here. A facility is installed gear, never a consumable's effect.
[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class FacilityData : BehaviorData
{
    public override Behavior CreateInstance(EquippedItem item)
    {
        return new Facility(this, item);
    }
    public override Behavior CreateInstance(ConsumableItemEffect item)
    {
        throw new System.InvalidOperationException($"{item.Data.Name} cannot carry a facility: a facility is installed gear, never a consumable effect.");
    }
}

// The installed facility (ruling demand-consumed-inputs-processed-by-facilities). It ticks once per zone step, from EquippedItem.Update
// while the item is active, on screen; off screen RegionClock.AdvanceInstalled calls Span with the span the zone missed. Its recipes are
// Tooling.RunList's (ruling facilities-tooled-retooling-is-investment): a processing unit runs the one recipe it is tooled for, a rig
// what its ground holds. The list is derived again whenever the unit's tooling or the host's zone is not the one it was derived for.
//
// Two paths, by where the zone is (ruling auto-mining-is-off-screen-only). Off screen every facility advances by Production.Advance:
// an ore rig's raw recipes start by Production.Pick. On screen the raw ore entries of the list work the zone's rocks instead (Work),
// through Zone.Wear and FireControl.Extract, the player's own mining, an ore at a time as Production.Pick names it, at the recipe's own
// cycle and count, so the units of each ore come as the pick has them off screen; the player sees the rocks break, and the unit's
// FacilityRun is left as the off-screen path last wrote it. Every other entry, a skimmer's volatiles included (ruling
// skimmers-run-their-recipe-on-screen-for-now), runs Advance in both.
public class Facility : Behavior
{
    private IReadOnlyList<RecipeData> _runList;
    // What _runList was derived for: the unit's tooling key (null untooled) and the host's zone.
    private string _toolKey;
    private Zone _zone;
    // Whether the unit's design runs raw recipes only (a rig or skimmer): with nothing in its list the ground holds none of them, Barren.
    private bool _rawBook;
    private IReadOnlyList<RecipeData> _ores;
    private IReadOnlyList<RecipeData> _others;
    private EntityHold _hold;

    // Why the facility advanced no further this step: derived by Advance every step, never stored on the unit.
    public Stall Stall { get; private set; }

    // The hold's Revision when an idle facility last failed to take a cycle's inputs. A failed take reads nothing but the hold, so
    // until the hold changes a retry fails the same way and is skipped. Not persisted: a restored facility tries once on its first step.
    private long _failedAt = -1;

    // Tracks Execute vs Span transitions so switching between on-screen and off-screen paths clears stale _failedAt.
    private bool? _lastOffScreen;

    // Alternates stream preference across completed cycles on mixed ore/other run lists so both streams share one dt budget fairly.
    private bool _preferOthers;

    // How many steps tried to take a cycle's inputs: a diagnostic of the skip above, derived and not persisted.
    public int Attempts { get; private set; }

    // The rig's on-screen cycle, derived and not persisted: how many it has worked (the pick's count, begun from the unit's own count
    // when first worked), the recipe and rock of the one under way, and the sim seconds into it.
    private long _worked = -1;
    private RecipeData _working;
    private ChunkId _rock;
    private bool _rocked;
    private double _into;

    public Facility(FacilityData data, EquippedItem item) : base(data, item)
    {
    }

    // The run list Tooling gives the unit, split into the raw ore entries that work rocks on screen and the rest. Derived again when the
    // unit's tooling or the host's zone differs from the pair it was derived for (the constructor has no zone yet).
    private void SetRunList()
    {
        var catalog = ItemManager.ItemData;
        _toolKey = Item.EquippableItem.Tooling.IsSet() ? Item.EquippableItem.Tooling.Key.Value : null;
        _zone = Entity.Zone;
        _runList = Tooling.RunList(Entity, Item.EquippableItem);
        _rawBook = Tooling.IsRawDesign(catalog, Item.EquippableItem.Data.Key);
        bool Ore(RecipeData recipe) => Recipes.IsRaw(catalog, recipe) && catalog.Get(recipe.Output) is SimpleCommodityData output && FieldKinds.IsOre(catalog, output);
        _ores = _runList.Where(Ore).ToArray();
        _others = _runList.Where(recipe => !Ore(recipe)).ToArray();
        _failedAt = -1;
        Stall = Stall.None;
        _worked = -1;
        _working = null;
        _rocked = false;
        _into = 0;
        _preferOthers = false;
    }

    // The on-screen step: one zone step. Mixed ore/other run lists share the single dt budget sequentially rather than
    // running both streams at full dt.
    public override bool Execute(float dt)
    {
        if (_lastOffScreen == true) _failedAt = -1;
        _lastOffScreen = false;
        Tooled();
        if (_ores.Count == 0)
        {
            Advance(dt, offScreen: false, singleCycle: false, out _);
            return true;
        }
        if (_others.Count == 0)
        {
            double rem = dt;
            for (var slice = 0; slice < 128 && rem > 1e-9; slice++)
            {
                var spent = Work(rem, slice, out var roomThrottled);
                rem = Math.Max(0.0, rem - spent);
                if (Stall != Stall.None || roomThrottled || spent <= 1e-9) break;
            }
            return true;
        }

        // Mixed ore + other run list: alternate single-cycle slices over the single dt budget so neither stream
        // double-spends dt, starves on a mid-cycle stall, drops room-throttled remainders, or hogs multi-cycle dt.
        double remaining = dt;
        var oreBlocked = false;
        var otherBlocked = false;
        var oreSlices = 0;
        for (var guard = 0; guard < 128 && remaining > 1e-9 && !(oreBlocked && otherBlocked); guard++)
        {
            var run = Item.EquippableItem.Run;
            var runInProgress = run != null && run.Progress > 0;
            var oreInProgress = _working != null;

            bool pickOther;
            if (otherBlocked) pickOther = false;
            else if (oreBlocked) pickOther = true;
            else if (runInProgress && !oreInProgress) pickOther = true;
            else if (oreInProgress && !runInProgress) pickOther = false;
            else pickOther = _preferOthers;

            if (pickOther)
            {
                Advance(remaining, offScreen: false, singleCycle: true, out var unspent);
                var spent = Math.Max(0.0, remaining - unspent);
                remaining = unspent;
                if (spent > 1e-9) oreBlocked = false;
                var after = Item.EquippableItem.Run;
                var cycleFinished = after == null || after.Progress <= 0;
                if (Stall != Stall.None)
                {
                    otherBlocked = true;
                    if (cycleFinished) _preferOthers = false;
                }
                else if (cycleFinished)
                {
                    _preferOthers = false;
                }
                else if (spent > 1e-9)
                {
                    _preferOthers = true;
                }
                else
                {
                    otherBlocked = true;
                }
            }
            else
            {
                var spent = Work(remaining, oreSlices++, out var roomThrottled);
                remaining = Math.Max(0.0, remaining - spent);
                // Any mined ore deposited into bays may unblock an Inputs-stalled _others stream in the same tick.
                if (spent > 1e-9) otherBlocked = false;
                if (Stall != Stall.None || roomThrottled)
                {
                    oreBlocked = true;
                    if (_working == null) _preferOthers = true;
                }
                else if (_working == null)
                {
                    _preferOthers = true;
                }
                else if (spent > 1e-9)
                {
                    _preferOthers = false;
                }
                else
                {
                    oreBlocked = true;
                }
            }
        }
        return true;
    }

    // The off-screen step: the span the zone missed, always the recipe rule.
    public void Span(double seconds)
    {
        if (_lastOffScreen == false) _failedAt = -1;
        _lastOffScreen = true;
        _worked = -1;
        _working = null;
        _rocked = false;
        _into = 0;
        Tooled();
        Advance(seconds, offScreen: true, singleCycle: false, out _);
    }

    // The run list for the unit's tooling and zone now.
    private void Tooled()
    {
        var tooling = Item.EquippableItem.Tooling.IsSet() ? Item.EquippableItem.Tooling.Key.Value : null;
        if (_runList == null || tooling != _toolKey || !ReferenceEquals(Entity.Zone, _zone)) SetRunList();
    }

    // Whether the station's output bays have a cell for one unit of the good and its share of the silo has room: the landing Advance's
    // put takes, asked before any rock is worn.
    private bool Lands(CultRecordKey good) =>
        StationWants.Room(Entity, good) >= 1 && StationWants.OutputBays(Entity, good).Any(bay =>
            bay.TryFindSpace(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 1 }));

    // The rock an ore rig works, in sim time dt. A cycle begins at Production.Pick on the cycles worked (then the next recipe the ground
    // holds and the station has room for, as Advance goes on), picks a whole rock whose belt holds that ore, by a stable hash of the cycle
    // (so rocks take turns), and for the recipe's Cycle seconds wears it by what OutputCount units of it owe (what FireControl.Extract
    // pays for the damage it absorbs); a rock that breaks gives way to the next. Extract pays that ore only, into the output bays, by dice
    // of its own stream. Barren with no ore the ground holds or no whole rock of it; Room, with nothing worn, when the ore has no landing.
    private double Work(double dt, int sliceIndex, out bool roomThrottled)
    {
        roomThrottled = false;
        if (!(dt > 0.0)) return 0.0;
        _hold ??= new EntityHold(Entity);
        var catalog = ItemManager.ItemData;
        var zone = Entity.Zone;
        if (zone == null) { Stall = Stall.Barren; return 0.0; }
        if (_worked < 0) _worked = Item.EquippableItem.Run?.Cycles ?? 0;
        if (_working == null)
        {
            var pick = Production.Pick(_ores, _worked, _hold);
            if (pick < 0) { Stall = Stall.Barren; return 0.0; }
            for (var step = 0; step < _ores.Count && _working == null; step++)
            {
                var candidate = _ores[(pick + step) % _ores.Count];
                if (_hold.Deposit(candidate.Output.Key) > 0f && Lands(candidate.Output.Key)) _working = candidate;
            }
            if (_working == null) { Stall = Stall.Room; return 0.0; }
            _into = 0;
            _rocked = false;
        }
        var ore = _working.Output.Key;
        if (!Lands(ore)) { Stall = Stall.Room; return 0.0; }
        if (!_rocked || !zone.ChunkExists(_rock))
        {
            var province = zone.GalaxyZone?.Province?.Type ?? default;
            var whole = new List<ChunkId>();
            foreach (var belt in zone.AsteroidBelts.OrderBy(entry => entry.Value.Data.SiteOr(entry.Key), StringComparer.Ordinal))
            {
                if (!FieldKinds.Yield(belt.Value.Data.Kind, province, catalog).Any(yield => yield.Commodity.Key.Equals(ore))) continue;
                for (var index = 0; index < belt.Value.Data.Asteroids.Length; index++)
                    if (zone.ChunkExists(new ChunkId(belt.Key, index))) whole.Add(new ChunkId(belt.Key, index));
            }
            if (whole.Count == 0) { _rocked = false; Stall = Stall.Barren; return 0.0; }
            _rock = whole[(int) ($"rock:{_worked}:{ore.Value}".StableHash() % (uint) whole.Count)];
            _rocked = true;
        }

        var settings = zone.Settings;
        var outputBays = StationWants.OutputBays(Entity, ore).ToArray();
        var room = StationWants.Room(Entity, ore);
        var physicalRoom = ExtractableCapacity(catalog, outputBays, ore);
        var maxUnits = Math.Min(room, physicalRoom);
        if (maxUnits < 1) { Stall = Stall.Room; return 0.0; }

        var cycleRem = Math.Max(0.0, _working.Cycle - _into);
        var cappedDt = cycleRem > 0.0 ? Math.Min(dt, cycleRem) : dt;
        var ratePerSecond = _working.OutputCount / (double) _working.Cycle;
        var maxOwed = Math.Max(0.0, maxUnits - Math.Max(1e-3, maxUnits * 1e-4));
        var workDt = cappedDt;
        if (ratePerSecond > 0.0 && ratePerSecond * cappedDt > maxOwed)
        {
            workDt = maxOwed / ratePerSecond;
            roomThrottled = true;
        }

        var size = ((AsteroidBeltData) zone.Planets[_rock.Field]).Asteroids[_rock.Index].Size;
        var damage = (float) (ratePerSecond * workDt / settings.AsteroidYield.Evaluate(size) * settings.AsteroidHitpoints.Evaluate(size));
        var place = Entity.Equipment.IndexOf(Item);
        var ordinal = SimulationDice.Mix(unchecked((uint) (long) Math.Floor(zone.ExactTime * 1000))) ^ (uint) place ^ (uint) (sliceIndex * 2654435761u);
        var beforeOre = CountStoredCommodity(outputBays, ore);
        FireControl.Extract(zone, _rock, zone.Wear(_rock, damage), Entity, SimulationDice.For(zone.DropSeed, SimulationDice.RigStream, ordinal),
            ore, outputBays);
        var afterOre = CountStoredCommodity(outputBays, ore);
        if (afterOre > beforeOre) Entity.RecordProducedCommodityUnits(afterOre - beforeOre);
        Stall = Stall.None;
        _into += workDt;
        if (_into >= _working.Cycle - 1e-9) { _worked++; _working = null; _rocked = false; }
        return workDt;
    }

    // Guaranteed single-pass absorbable capacity of `outputBays` for FireControl.Extract's chunked TryStore calls:
    // full MaxStack chunks across all bays plus the largest single-bay remainder, so Extract never spills overflow adrift.
    private static int ExtractableCapacity(CultCache catalog, EquippedCargoBay[] bays, CultRecordKey ore)
    {
        var data = catalog.Get<SimpleCommodityData>(ore);
        if (data?.Shape == null) return 0;
        var maxStack = Math.Max(1, data.MaxStack);
        long fullChunks = 0;
        long maxRemainder = 0;
        for (var i = 0; i < bays.Length; i++)
        {
            var bay = bays[i];
            if (bay == null) continue;
            long bayCap = 0;
            foreach (var held in bay.Cargo.Keys)
                if (held is SimpleCommodity stack && stack.Data.Key.Equals(ore))
                    bayCap += Math.Max(0, maxStack - stack.Quantity);

            var interior = bay.Data.InteriorShape;
            if (data.Shape.Coordinates.Length == 1)
            {
                var emptyCells = 0;
                foreach (var c in interior.Coordinates)
                    if (bay.Occupancy[c.x, c.y] == null) emptyCells++;
                bayCap += (long) emptyCells * maxStack;
            }
            else
            {
                var occupied = new bool[interior.Width, interior.Height];
                foreach (var c in interior.Coordinates)
                    occupied[c.x, c.y] = bay.Occupancy[c.x, c.y] != null;
                while (true)
                {
                    var placed = false;
                    foreach (var origin in interior.Coordinates)
                    {
                        var fits = true;
                        foreach (var p in data.Shape.Coordinates)
                        {
                            var cell = origin + p;
                            if (!interior[cell] || occupied[cell.x, cell.y]) { fits = false; break; }
                        }
                        if (!fits) continue;
                        foreach (var p in data.Shape.Coordinates)
                        {
                            var cell = origin + p;
                            occupied[cell.x, cell.y] = true;
                        }
                        bayCap += maxStack;
                        placed = true;
                        break;
                    }
                    if (!placed) break;
                }
            }

            fullChunks += bayCap / maxStack;
            var rem = bayCap % maxStack;
            if (rem > maxRemainder) maxRemainder = rem;
        }
        var total = fullChunks * maxStack + maxRemainder;
        return (int) Math.Min(total, int.MaxValue);
    }

    private static long CountStoredCommodity(EquippedCargoBay[] bays, CultRecordKey design)
    {
        long total = 0;
        for (var i = 0; i < bays.Length; i++)
        {
            if (bays[i].ItemsOfType.TryGetValue(design, out var items))
            {
                for (var j = 0; j < items.Count; j++)
                    total += items[j] is ICommodityStack stack ? stack.Quantity : 1;
            }
        }
        return total;
    }

    private void Advance(double seconds, bool offScreen, bool singleCycle, out double unspent)
    {
        var list = offScreen ? _runList : _others;
        if (list.Count == 0 && _rawBook && (Item.EquippableItem.Run == null || Item.EquippableItem.Run.Progress <= 0)) { Stall = Stall.Barren; unspent = Math.Max(0.0, seconds); return; }
        _hold ??= new EntityHold(Entity);
        var idle = Item.EquippableItem.Run == null || Item.EquippableItem.Run.Progress <= 0;
        if (idle && Stall == Stall.Inputs && _hold.Revision == _failedAt) { unspent = Math.Max(0.0, seconds); return; }
        Attempts++;
        // A running cycle whose recipe left the catalog or stopped running here is dropped by Advance: the list it was built from is
        // stale, so it is rebuilt from the catalog before that step.
        if (!idle && Production.Live(ItemManager.ItemData, Item.EquippableItem.Run.Recipe) == null)
        {
            SetRunList();
            list = offScreen ? _runList : _others;
        }
        var (run, stall, remainder) = Production.AdvanceWithRemainder(ItemManager.ItemData, list, Item.EquippableItem.Run, seconds, _hold, Item.EquippableItem.Lot, singleCycle);
        Item.EquippableItem.Run = run;
        Stall = stall;
        unspent = remainder;
        if (idle && stall == Stall.Inputs) _failedAt = _hold.Revision;
    }
}
