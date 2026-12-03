/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using Xunit;
using float2 = CultMath.float2;

// What a station buys on the shipped catalog (aetheria-living-world, cut station-sale-by-wants; rulings
// installed-gear-decides-what-a-station-buys, transit-depots-buy-for-onward-haul, demo-zenith-ore-depot, no-market-absorption):
// a recipe facility's draws, a silo's haul order, the silo as a bay, the order as a run record, and the room generated stock leaves.
public sealed partial class RunStartTests
{
    // A hold that holds `units` of every design but the excluded ones.
    private sealed class FullHold : IProductionHold
    {
        private readonly HashSet<CultRecordKey> _without;
        public FullHold(IEnumerable<CultRecordKey> without = null) => _without = new HashSet<CultRecordKey>(without ?? Array.Empty<CultRecordKey>());
        public int Held(CultRecordKey design) => _without.Contains(design) ? 0 : 1000;
        public bool TryTake(IReadOnlyList<(CultRecordKey design, int units)> units) => true;
        public bool TryPut(CultRecordKey design, int units) => true;
        public int Room(CultRecordKey design) => int.MaxValue;
        public float Deposit(CultRecordKey design) => 0f;
    }

    private IEnumerable<CultRecordKey> ShippedFacilityDesigns() =>
        _cache.GetAll<StationKindData>().SelectMany(kind => kind.Facilities).Select(facility => facility.Key).Distinct()
            .Where(key => StationKinds.IsRecipeFacility(_cache.Get(new CultRecordRef<ItemData>(key))));

    // Production.Draws names every design Take can take: with every good in the hold, and with each filler of each role the only one.
    [Fact]
    public void DrawsNamesEveryDesignTakeTakes()
    {
        var checkedRecipes = 0;
        foreach (var facility in ShippedFacilityDesigns())
            foreach (var recipe in Production.RunList(_cache, facility))
            {
                var draws = Production.Draws(_cache, recipe);
                var all = Production.Take(_cache, recipe, new FullHold());
                Assert.NotNull(all);
                Assert.All(all, entry => Assert.Contains(entry.design, draws));
                foreach (var role in Recipes.RoleInputsOf(_cache, recipe))
                {
                    var fillers = Recipes.Fillers(_cache, role.Name);
                    foreach (var only in fillers)
                    {
                        var taken = Production.Take(_cache, recipe, new FullHold(fillers.Where(filler => !filler.Equals(only))));
                        Assert.NotNull(taken);
                        Assert.All(taken, entry => Assert.Contains(entry.design, draws));
                        Assert.Contains(taken, entry => entry.design.Equals(only));
                    }
                }
                checkedRecipes++;
            }
        Assert.True(checkedRecipes > 10, $"{checkedRecipes} recipes checked");
    }

    // The wants of the Pirates' refinery are the draws of its run list and nothing else: Gun Forging makes a compound, so it is on the
    // facility's RunOn list but not its run list, and what only it draws is not wanted.
    [Fact]
    public void AFacilityThatRunsNothingWantsNothing()
    {
        var (_, arena, _, failures) = Launch(new DemoTerminus(), Inputs(() => 1));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var refinery = StationOfKind(arena, "processing");
        var unit = refinery.Equipment.Single(equipped => StationKinds.IsRecipeFacility(_items.GetData(equipped.EquippableItem)));
        var key = unit.EquippableItem.Data.Key;
        var run = Tooling.RunList(refinery, unit.EquippableItem);
        Assert.Single(run);
        var drawn = new HashSet<CultRecordKey>(run.SelectMany(recipe => Production.Draws(_cache, recipe)));
        // What it wants is what its tooled recipe draws and what its crew eats, and nothing of the rest of the book.
        var crew = refinery.Equipment.SelectMany(equipped => equipped.Behaviors.Select(behavior => behavior.Data).OfType<HabitationData>())
            .SelectMany(habitation => habitation.Table.Where(row => row.Commodity.IsSet()).Select(row => row.Commodity.Key));
        var wantsCrew = crew.ToArray();
        Assert.Equal(drawn.Union(crew).OrderBy(good => good.Value, StringComparer.Ordinal), StationWants.Of(refinery).OrderBy(good => good.Value, StringComparer.Ordinal));

        var skipped = Recipes.RunOn(_cache, key).Except(run).ToArray();
        Assert.NotEmpty(skipped);
        var onlySkipped = skipped.SelectMany(recipe => Production.Draws(_cache, recipe)).Where(good => !drawn.Contains(good)).ToArray();
        Assert.NotEmpty(onlySkipped);
        Assert.Empty(StationWants.Of(refinery).Except(wantsCrew).Intersect(onlySkipped));
    }

    private OrbitalEntity DemoStation(string kind, uint seed = 1)
    {
        var (_, arena, _, failures) = Launch(new DemoTerminus(), Inputs(() => seed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        return StationOfKind(arena, kind);
    }

    // A haul order from the refinery's orbit (a run record, as the demo's own order is), naming the goods.
    private void OrderFrom(OrbitalEntity station, params CultRecordKey[] goods) =>
        _cache.Upsert(typeof(HaulOrderData), new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(station.OrbitData), To = new CultRecordRef<OrbitData>(station.OrbitData),
            Goods = goods.Select(good => new CultRecordRef<ItemData>(good)).ToList()
        }, HaulOrderData.KeyOf("refinery-onward"));

    // A good bought for an onward haul holds a share of the refinery's silo as a product does (cut facility-output-room): a sale of it stops at
    // the share, the products' shares are not crowded, and the room of a product and of an ordered good is one rule.
    [Fact]
    public void AnOrderedGoodHoldsItsOwnShareOfTheSilo()
    {
        var (_, arena, staged, failures) = Launch(new DemoTerminus(), Inputs(() => 1));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var refinery = StationOfKind(arena, "processing");
        var steel = new CultRecordKey("commodity:steel");
        var iron = new CultRecordKey("commodity:iron");
        var before = StationWants.Allocation(refinery, iron);
        OrderFrom(refinery, steel);
        var slots = refinery.Equipment.SelectMany(unit => Tooling.RunList(refinery, unit.EquippableItem)).Select(r => r.Output.Key).Union(new[] { steel }).Count();
        var cells = StationWants.RoleBays(refinery, BayRole.Products).Sum(bay => bay.Data.InteriorShape.Coordinates.Length);
        var share = cells / slots * _cache.Get<SimpleCommodityData>(steel).MaxStack;
        Assert.Equal(share, StationWants.Allocation(refinery, steel));
        Assert.Equal(StationWants.Allocation(refinery, steel), StationWants.Allocation(refinery, iron));
        Assert.True(StationWants.Allocation(refinery, iron) <= before);

        var hold = staged.Player.CargoBays[0];
        var credits = 0;
        var sold = 0;
        for (var stack = 0; stack < share / _cache.Get<SimpleCommodityData>(steel).MaxStack + 2; stack++)
        {
            var offered = new SimpleCommodity { Data = new CultRecordRef<ItemData>(steel), Quantity = _cache.Get<SimpleCommodityData>(steel).MaxStack };
            if (!hold.TryStore(offered)) break;
            sold += StationServices.TrySellPart(hold, refinery, offered, ref credits).Sold;
        }
        Assert.Equal(share, sold);
        Assert.Equal(0, StationWants.Room(refinery, steel));
        Assert.Equal(StationWants.Allocation(refinery, iron), StationWants.Room(refinery, iron));
        Assert.Equal(share, refinery.CargoBays.Where(bay => bay.Data is SiloData).Sum(bay => bay.Count(steel)));
    }

    // A good both drawn and ordered lands in the stock bays and in the silo, each by its own rule.
    [Fact]
    public void ADrawnAndOrderedGoodLandsInBoth()
    {
        var refinery = DemoStation("processing");
        var ore = StationWants.Of(refinery).First(key => FieldKinds.IsOre(_cache, _cache.Get(new CultRecordRef<ItemData>(key))));
        Assert.DoesNotContain(refinery.CargoBays.Where(bay => bay.Data is SiloData), bay => StationWants.Bays(refinery, ore).Contains(bay));
        OrderFrom(refinery, ore);
        var bays = StationWants.Bays(refinery, ore).ToArray();
        Assert.Contains(bays, bay => bay.Data is SiloData);
        Assert.Contains(bays, bay => !(bay.Data is SiloData));
    }

    // Zenith's silo is a bay on its Facility row, in CargoBays and not in Equipment; it survives a pack and restore, takes ore and
    // refuses gear and consumables, and generated gear stock never lands in it.
    [Fact]
    public void ASiloIsABayOnItsFacilityRowAndHoldsBulkOnly()
    {
        var (_, arena, _, failures) = Launch(new DemoTerminus(), Inputs(() => 1));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var zenith = StationOfKind(arena, "trade-hub");
        var silo = Assert.Single(zenith.CargoBays, bay => bay.Data is SiloData);
        Assert.NotNull(silo.Hardpoint);
        Assert.Equal(HardpointType.Facility, silo.Hardpoint.Type);
        Assert.DoesNotContain(zenith.Equipment, equipped => equipped.Data is SiloData);
        Assert.Empty(silo.Cargo);
        Assert.Contains(zenith.CargoBays, bay => !(bay.Data is SiloData) && bay.Cargo.Count > 0);

        var ore = StationWants.Of(zenith).OrderBy(good => good.Value, StringComparer.Ordinal).First();
        Assert.True(silo.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ore), Quantity = 3 }));
        var gear = _cache.GetAll<GearData>().First(data => data.HardpointType == HardpointType.Sensors);
        var instance = _items.CreateInstance(_cache.GetAll<FactionProductData>().First(product => product.Design.Key.Equals(_cache.RefOf(gear).Key)));
        Assert.False(silo.TryStore(instance));
        Assert.False(silo.TryFindSpace(instance));

        var restored = EntitySerializer.Unpack(_items, arena, EntitySerializer.Pack(zenith));
        var restoredSilo = Assert.Single(restored.CargoBays, bay => bay.Data is SiloData);
        Assert.Equal(3, restoredSilo.Count(ore));
        Assert.Equal(zenith.CargoBays.Count, restored.CargoBays.Count);
    }

    // Zenith buys ore for its haul order and what its crew quarters eat: with the order removed, or the silo removed, it buys only the crew's goods, and with the quarters gone too, none.
    [Fact]
    public void ZenithBuysOnlyTheHaulOrdersGoods()
    {
        var zenith = DemoStation("trade-hub");
        var order = Assert.Single(_cache.GetAll<HaulOrderData>());
        var crew = zenith.Equipment.SelectMany(unit => unit.Behaviors.Select(behavior => behavior.Data).OfType<HabitationData>()).SelectMany(data => data.Table.Select(row => row.Commodity.Key)).ToArray();
        Assert.NotEmpty(crew);
        Assert.Equal(order.Goods.Select(good => good.Key).Concat(crew).OrderBy(good => good.Value, StringComparer.Ordinal), StationWants.Of(zenith).OrderBy(good => good.Value, StringComparer.Ordinal));
        Assert.NotEmpty(order.Goods);
        Assert.All(order.Goods, good => Assert.True(FieldKinds.IsOre(_cache, _cache.Get(good))));

        // The same station without its silo (a copy, since a placed station is active) wants only what its crew eats: the ore was its silo's.
        var copy = (OrbitalEntity) EntitySerializer.Unpack(_items, zenith.Zone, EntitySerializer.Pack(zenith));
        Assert.Equal(StationWants.Of(zenith).Count, StationWants.Of(copy).Count);
        var quarters = copy.Equipment.Single(unit => unit.Behaviors.OfType<Habitation>().Any());
        Assert.NotNull(copy.TryUnequip(copy.CargoBays.Single(bay => bay.Data is SiloData)));
        Assert.Equal(crew.OrderBy(good => good.Value, StringComparer.Ordinal), StationWants.Of(copy).OrderBy(good => good.Value, StringComparer.Ordinal));
        Assert.NotNull(copy.TryUnequip(quarters));
        Assert.Empty(StationWants.Of(copy));

        var key = _cache.AllStoredDocuments.Single(stored => stored.Descriptor.DocumentType == typeof(HaulOrderData)).Key;
        _cache.Commit(batch => batch.Remove(key));
        Assert.Equal(crew.OrderBy(good => good.Value, StringComparer.Ordinal), StationWants.Of(zenith).OrderBy(good => good.Value, StringComparer.Ordinal));
    }

    // The staged order is a run record: Clear and a discarded Simulation remove it, and a refused stage writes none.
    [Fact]
    public void HaulOrderGoesWithTheRun()
    {
        Assert.True(RunSave.IsRunRecord(typeof(HaulOrderData)));
        var (started, simulation) = RunSave.Beside(_cache, () =>
        {
            var (_, _, _, failures) = Launch(new DemoTerminus(), Inputs(() => 1));
            Assert.True(failures.Count == 0, string.Join("; ", failures));
            return new object();
        });
        Assert.NotNull(started);
        Assert.Single(_cache.GetAll<HaulOrderData>());
        simulation.Discard(_cache);
        Assert.Empty(_cache.GetAll<HaulOrderData>());

        Launch(new DemoTerminus(), Inputs(() => 2));
        Assert.Single(_cache.GetAll<HaulOrderData>());
        RunSave.Clear(_cache);
        Assert.Empty(_cache.GetAll<HaulOrderData>());

        // A stage that queues an order and then fails writes nothing.
        var (_, _, staged, refused) = Launch(new Scripted(false, stage =>
        {
            var station = stage.Arena.Entities.OfType<OrbitalEntity>().First();
            stage.HaulOrder("refused", station, station, new[] { new CultRecordRef<ItemData>(new CultRecordKey("commodity:iron")) }, "scenario:test");
            stage.Station("no-such-kind");
            stage.Player(stage.Generated(""), float2.zero);
        }), Inputs());
        Assert.Null(staged);
        Assert.Contains(refused, failure => failure.Contains("no-such-kind"));
        Assert.DoesNotContain(refused, failure => failure.Contains("orbit"));
        Assert.Empty(_cache.GetAll<HaulOrderData>());
    }

    // Generated gear stock stops at half the Stock bays: every demo station keeps at least (1 - StationStockShare) of their cells free.
    [Fact]
    public void GeneratedStockLeavesRoom()
    {
        foreach (var seed in new uint[] { 1, 2, 3, 4, 5, 69, 97 })
        {
            var (_, arena, _, failures) = Launch(new DemoTerminus(), Inputs(() => seed));
            Assert.True(failures.Count == 0, $"seed {seed}: " + string.Join("; ", failures));
            foreach (var station in arena.Entities.OfType<OrbitalEntity>().Where(entity => entity.HullData.HullType == HullType.Station))
            {
                var bays = StationWants.RoleBays(station, BayRole.Stock).ToArray();
                var cells = bays.Sum(bay => bay.Data.InteriorShape.Coordinates.Length);
                var free = bays.Sum(bay => bay.Data.InteriorShape.Coordinates.Count(cell => bay.Occupancy[cell.x, cell.y] == null));
                var floor = cells - (int) (cells * LoadoutGenerator.StationStockShare);
                Assert.True(free >= floor, $"seed {seed} {station.Name}: {free} of {cells} cells free, at least {floor} wanted");
            }
        }
    }

    // What a station buys to hold (aetheria-living-world, cut stationwants-ingredient-share; ruling stations-buy-ingredients-to-target-share):
    // each ingredient of the installed recipes stops at its share of the stock bays, split by the rate its slots are consumed at.
    private CultRecordKey GoodNamed(string name) => _cache.RefOf(_cache.GetAll<SimpleCommodityData>().Single(data => data.Name == name)).Key;

    private int MaxStack(CultRecordKey good) => _cache.Get<SimpleCommodityData>(good).MaxStack;

    // Every slot of the station's recipe facilities, read again from the catalog and not from StationWants: its rate (count over the sum of the
    // run list's cycles), its count and the goods that fill it.
    private List<(double Rate, int Count, CultRecordKey[] Goods)> SlotsOf(Entity station)
    {
        var slots = new List<(double, int, CultRecordKey[])>();
        foreach (var unit in station.Equipment)
        {
            var design = _items.GetData(unit.EquippableItem);
            if (!StationKinds.IsRecipeFacility(design)) continue;
            var run = Tooling.RunList(station, unit.EquippableItem);
            var cycles = run.Sum(recipe => (double) recipe.Cycle);
            foreach (var recipe in run)
            {
                foreach (var input in recipe.Inputs) slots.Add((input.Count / cycles, input.Count, new[] { input.Commodity.Key }));
                foreach (var upkeep in recipe.Upkeep) slots.Add((upkeep.Count / cycles, upkeep.Count, new[] { upkeep.Commodity.Key }));
                foreach (var role in Recipes.RoleInputsOf(_cache, recipe)) slots.Add((role.Count / cycles, role.Count, Recipes.Fillers(_cache, role.Name)));
            }
        }
        return slots;
    }

    // A ratio of whole numbers that is 8 to the last digit floors to 8.
    private static int Floored(double share) => (int) Math.Floor(share + 1e-9);

    // A good's floor (the largest count of a slot it fills) and its weight (the slots' rates, each shared by the slot's fillers), from the slots above.
    private static (int Floor, double Weight) FloorAndWeight(List<(double Rate, int Count, CultRecordKey[] Goods)> slots, CultRecordKey good)
    {
        var fills = slots.Where(slot => slot.Goods.Contains(good)).ToArray();
        return (fills.Max(slot => slot.Count), fills.Sum(slot => slot.Rate / slot.Goods.Length));
    }

    private int FloorCells(CultRecordKey good, int floor) => Math.Max(1, (int) Math.Ceiling(floor / (double) MaxStack(good)));

    private static int IngredientCells(Entity station) => StationWants.RoleBays(station, BayRole.Ingredients).Sum(bay => bay.Data.InteriorShape.Coordinates.Length);

    // What a good holds by the rule, worked out here from the catalog: the cells of its floor, and its weight's part of the cells the floors
    // and the crew's goods leave, times its stack.
    private int Expected(Entity station, List<(double Rate, int Count, CultRecordKey[] Goods)> slots, CultRecordKey good)
    {
        var goods = slots.SelectMany(slot => slot.Goods).Distinct().ToArray();
        var crewOnly = station.Equipment.SelectMany(unit => unit.Behaviors.Select(behavior => behavior.Data).OfType<HabitationData>())
            .SelectMany(data => data.Table.Select(row => row.Commodity.Key)).Distinct().Count(crew => !goods.Contains(crew));
        var left = IngredientCells(station) - goods.Sum(other => FloorCells(other, FloorAndWeight(slots, other).Floor)) - crewOnly;
        var (floor, weight) = FloorAndWeight(slots, good);
        return (FloorCells(good, floor) + (left > 0 ? Floored(left * weight / slots.Sum(slot => slot.Rate)) : 0)) * MaxStack(good);
    }

    // Puts exactly `units` of the good in the station's ingredient bays, after taking out what is there.
    private static void Hold(Entity station, CultRecordKey good, int units)
    {
        foreach (var bay in StationWants.RoleBays(station, BayRole.Ingredients))
            foreach (var stack in bay.Cargo.Keys.Where(stack => stack is SimpleCommodity held && held.Data.Key.Equals(good)).ToArray())
                bay.Remove(stack);
        for (var left = units; left > 0; left -= 10)
            Assert.True(StationWants.RoleBays(station, BayRole.Ingredients).Any(bay => bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = Math.Min(10, left) })));
        Assert.Equal(units, station.CargoBays.Sum(bay => bay.Count(good)));
    }

    // Sells `units` of the good from the player's hold, a stack at a time, and returns the units that went across.
    private int SoldFrom(EquippedCargoBay hold, Entity station, CultRecordKey good, int units)
    {
        var credits = 0;
        var sold = 0;
        for (var left = units; left > 0; left -= 10)
        {
            var offered = new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = Math.Min(10, left) };
            if (!hold.TryStore(offered)) break;
            sold += StationServices.TrySellPart(hold, station, offered, ref credits).Sold;
        }
        return sold;
    }

    // Eighty of one input stop at its share, so one ore arriving first cannot fill the bay and starve its partners: the rest stays with the
    // seller and the partner is still taken.
    [Fact]
    public void AnIngredientStopsAtItsShare()
    {
        var (_, arena, staged, failures) = Launch(new DemoTerminus(), Inputs(() => 1));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var refinery = StationOfKind(arena, "processing");
        var regolith = GoodNamed("Regolith");
        var partner = GoodNamed("Nickel-Iron");
        var share = StationWants.Holding(refinery)[regolith];
        Assert.InRange(share, 1, 79);
        var held = refinery.CargoBays.Sum(bay => bay.Count(regolith));
        var hold = staged.Player.CargoBays[0];
        var sold = SoldFrom(hold, refinery, regolith, 80);
        Assert.Equal(Math.Max(0, share - held), sold);
        Assert.Equal(80 - sold, hold.Count(regolith));
        Assert.Contains(partner, StationWants.Takable(refinery, new[] { regolith, partner }));
        Assert.DoesNotContain(regolith, StationWants.Takable(refinery, new[] { regolith, partner }));
        var credits = 0;
        var left = hold.Cargo.Keys.OfType<ICommodityStack>().First(stack => ((ItemInstance) stack).Data.Key.Equals(regolith));
        Assert.Equal(SaleRefusal.NoRoom, StationServices.TrySellPart(hold, refinery, left, ref credits).Refusal);
    }

    // The split is by the rate the installed recipes consume each slot at: after its one-cycle floor, every drawn good holds its slots' part of what
    // the floors leave of the target, so the ore Steel takes three to one over the others holds more of it, and a role's fillers share the role's part.
    [Fact]
    public void TheShareFollowsTheRecipesSlots()
    {
        var shipped = DemoStation("processing");
        // The shipped refinery's ingredient bays are fitted to its floors (Need), so they leave next to nothing to split: the split is read on a copy
        // given every ingredient bay its hull has room for.
        var refinery = (OrbitalEntity) EntitySerializer.Unpack(_items, shipped.Zone, EntitySerializer.Pack(shipped));
        var bay = _cache.GetAll<FactionProductData>().First(product => _cache.Get(product.Design) is IngredientBayData);
        // The copy is retooled for steel, whose slots (iron, and the ore beside it) are not one role's, so the split is uneven.
        var unit = refinery.Equipment.Single(equipped => StationKinds.IsRecipeFacility(_items.GetData(equipped.EquippableItem))).EquippableItem;
        unit.Run = null;
        Tooling.Tool(_cache, unit, _cache.Get<RecipeData>(RecipeData.KeyOf(new CultRecordKey("commodity:steel"))));
        while (refinery.TryEquip(_items.CreateInstance(bay) as EquippableItem)) { }
        Assert.True(IngredientCells(refinery) > IngredientCells(shipped) + 8);
        var slots = SlotsOf(refinery);
        var holding = StationWants.Holding(refinery);
        // The goods only the crew's table names hold one cell each; every other good holds by the slots.
        var slotGoods = slots.SelectMany(slot => slot.Goods).Distinct().OrderBy(good => good.Value, StringComparer.Ordinal).ToArray();
        Assert.Equal(slotGoods, holding.Keys.Where(slotGoods.Contains).OrderBy(good => good.Value, StringComparer.Ordinal));
        Assert.All(holding.Keys.Except(slotGoods), good => Assert.Equal(MaxStack(good), holding[good]));
        foreach (var good in slotGoods) Assert.Equal(Expected(refinery, slots, good), holding[good]);
        var extra = slotGoods.ToDictionary(good => good, good => holding[good] / MaxStack(good) - FloorCells(good, FloorAndWeight(slots, good).Floor));
        Assert.True(extra.Values.Max() > extra.Values.Min(), "the split is even");
    }

    // A role slot is one slot, not one per filler: the fillers of a role that fill nothing else hold the same, each its even part of the slot's rate.
    [Fact]
    public void ARoleFillerHoldsItsPartOfTheRole()
    {
        var refinery = DemoStation("processing");
        var slots = SlotsOf(refinery);
        var holding = StationWants.Holding(refinery);
        var checkedRoles = 0;
        foreach (var slot in slots.Where(slot => slot.Goods.Length > 1))
        {
            var alone = slot.Goods.Where(good => slots.Count(other => other.Goods.Contains(good)) == 1).ToArray();
            if (alone.Length < 2) continue;
            checkedRoles++;
            Assert.All(alone, good => Assert.Equal(holding[alone[0]], holding[good]));
            Assert.Equal(Expected(refinery, slots, alone[0]), holding[alone[0]]);
        }
        Assert.True(checkedRoles > 0, "no role slot has two fillers that fill nothing else");
    }

    // Every slot can start a cycle: a good holds at least the most any slot it fills takes, and on the shipped refinery the target leaves so
    // little over the floors that some goods sit at theirs.
    [Fact]
    public void AShareIsAtLeastOneCycle()
    {
        var refinery = DemoStation("processing");
        var slots = SlotsOf(refinery);
        var holding = StationWants.Holding(refinery);
        foreach (var good in holding.Keys)
            Assert.True(holding[good] >= FloorAndWeight(slots, good).Floor, $"{_cache.Get<ItemData>(good).Name}: {holding[good]} held for a slot of {FloorAndWeight(slots, good).Floor}");
        Assert.All(holding.Keys, good => Assert.Equal(0, holding[good] % MaxStack(good)));
    }

    // Whole cells (pin SharesAreWholeCells): every drawn good holds at least one cell, each share is whole cells of its stack, and the cells of the
    // shares together are at most the ingredient bays' cells: the first goods to arrive cannot fill a bay the shares overcommit.
    [Fact]
    public void SharesAreWholeCells()
    {
        var refinery = DemoStation("processing");
        var holding = StationWants.Holding(refinery);
        var slots = SlotsOf(refinery);
        foreach (var share in holding)
        {
            Assert.True(share.Value >= MaxStack(share.Key), $"{_cache.Get<ItemData>(share.Key).Name} holds under a cell");
            Assert.Equal(0, share.Value % MaxStack(share.Key));
        }
        var cells = holding.Sum(share => share.Value / MaxStack(share.Key));
        Assert.True(cells <= IngredientCells(refinery), $"{cells} cells of shares in {IngredientCells(refinery)}");
        Assert.True(slots.SelectMany(slot => slot.Goods).Distinct().All(good => holding.ContainsKey(good)));
    }

    // A hull whose one-cycle floors exceed its ingredient cells cannot start a cycle of every slot at once: FloorCells reads the excess, and the
    // shares are the floors. The catalog is edited (a refinery recipe gains an input of 400 units a cycle) to make the shipped hull overflow.
    [Fact]
    public void FloorsBeyondTheRoomAreAHullFault()
    {
        var refinery = DemoStation("processing");
        Assert.True(StationWants.FloorCells(refinery) <= IngredientCells(refinery), $"the shipped refinery's floors take {StationWants.FloorCells(refinery)} of {IngredientCells(refinery)} cells");
        var design = refinery.Equipment.Select(unit => _items.GetData(unit.EquippableItem)).Single(data => StationKinds.IsRecipeFacility(data));
        var recipe = Production.RunList(_cache, _cache.RefOf(design).Key).First(candidate => candidate.Inputs.Count > 0);
        recipe.Inputs.Add(new CommodityCount { Commodity = new CultRecordRef<ItemData>(GoodNamed("Regolith")), Count = 400 });
        _cache.Upsert(typeof(RecipeData), recipe, RecipeData.KeyOf(recipe.Output.Key));
        Assert.True(StationWants.FloorCells(refinery) > IngredientCells(refinery));
        var slots = SlotsOf(refinery);
        Assert.All(StationWants.Holding(refinery).Where(share => slots.Any(slot => slot.Goods.Contains(share.Key))), share =>
            Assert.Equal(FloorCells(share.Key, FloorAndWeight(slots, share.Key).Floor) * MaxStack(share.Key), share.Value));
    }

    // One cap for every buyer: at its share a good is refused by the player's sale, the ore sale, a hauler's delivery and the hauler's door
    // test; one unit below the share each moves exactly one.
    [Fact]
    public void SaleAndDeliveryStopAtOneCap()
    {
        var world = HaulStage(silo: 0);
        var station = world.Refinery;
        var good = world.Good;
        var share = StationWants.Holding(station)[good];
        Assert.InRange(share, 1, 70);
        var hold = world.Player.CargoBays[0];
        var credits = 0;
        void Carry(EquippedCargoBay bay, int units)
        {
            foreach (var stack in bay.Cargo.Keys.ToArray()) bay.Remove(stack);
            Assert.True(bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = units }));
        }
        int ByPlayer()
        {
            Carry(hold, 1);
            return StationServices.TrySellPart(hold, station, hold.Cargo.Keys.OfType<ICommodityStack>().Single(), ref credits).Sold;
        }
        int ByOreSale()
        {
            Carry(hold, 1);
            return StationServices.TrySellOre(new[] { hold }, station, ref credits).Sold;
        }
        int ByHauler()
        {
            Carry(world.Hauler.CargoBays[0], 1);
            world.Hauler.HaulSeen = null;
            HaulRun.Call(world.Hauler, station);
            return 1 - Units(world.Hauler.CargoBays, good);
        }
        var buyers = new (string Name, Func<int> Sell)[] { ("player", ByPlayer), ("ore sale", ByOreSale), ("hauler", ByHauler) };

        Hold(station, good, share);
        Assert.DoesNotContain(good, StationWants.Takable(station, new[] { good }));
        foreach (var (name, sell) in buyers)
        {
            Assert.Equal(0, sell());
            Assert.True(share == Units(station.CargoBays, good), $"{name} stored past the share");
        }
        foreach (var (name, sell) in buyers)
        {
            Hold(station, good, share - 1);
            Assert.Contains(good, StationWants.Takable(station, new[] { good }));
            Assert.True(1 == sell(), $"{name} moved other than one unit below the share");
            Assert.Equal(share, Units(station.CargoBays, good));
        }
    }

    // Stock above its share is kept, never removed: a sale and a facility's own working leave it, the station refuses more, and the room
    // reads nothing rather than less than nothing.
    [Fact]
    public void StockAboveItsShareIsKeptAndRefused()
    {
        var world = HaulStage(silo: 0);
        var station = world.Refinery;
        var good = world.Good;
        var share = StationWants.Holding(station)[good];
        var over = share + 8;
        Hold(station, good, over);
        Assert.Equal(over, Units(station.CargoBays, good));
        Assert.DoesNotContain(good, StationWants.Takable(station, new[] { good }));
        Assert.Equal(0, StationWants.Landing(station, good).Sum(landing => landing.Room));
        Assert.Equal(0, SoldFrom(world.Player.CargoBays[0], station, good, 10));
        Assert.Equal(over, Units(station.CargoBays, good));
        Assert.Equal(SaleRefusal.NoRoom, SaleRefusalOf(world.Player.CargoBays[0], station, good));
    }

    private SaleRefusal SaleRefusalOf(EquippedCargoBay hold, Entity station, CultRecordKey good)
    {
        var credits = 0;
        var offered = new SimpleCommodity { Data = new CultRecordRef<ItemData>(good), Quantity = 1 };
        Assert.True(hold.TryStore(offered));
        return StationServices.TrySellPart(hold, station, offered, ref credits).Refusal;
    }

    // No drawn good is unbounded: a station whose only drawing gear is its crew's quarters holds one stack of each good of the table.
    [Fact]
    public void ACrewOnlyGoodHoldsOneStack()
    {
        var zenith = DemoStation("trade-hub");
        Assert.DoesNotContain(zenith.Equipment, unit => StationKinds.IsRecipeFacility(_items.GetData(unit.EquippableItem)));
        var crew = zenith.Equipment.SelectMany(unit => unit.Behaviors.Select(behavior => behavior.Data).OfType<HabitationData>()).SelectMany(data => data.Table.Select(row => row.Commodity.Key)).Distinct().ToArray();
        Assert.NotEmpty(crew);
        var holding = StationWants.Holding(zenith);
        Assert.Equal(crew.OrderBy(good => good.Value, StringComparer.Ordinal), holding.Keys.OrderBy(good => good.Value, StringComparer.Ordinal));
        foreach (var good in crew)
        {
            Assert.Equal(MaxStack(good), holding[good]);
            Hold(zenith, good, MaxStack(good));
            Assert.Equal(0, StationWants.Landing(zenith, good).Sum(landing => landing.Room));
            Assert.DoesNotContain(good, StationWants.Takable(zenith, new[] { good }));
            Hold(zenith, good, 0);
        }
    }

    // What a station will hold is read from the gear installed on it at every call: take the refinery unit off a copy and the shares of what only it
    // consumed are gone, and the original, never written to, reads as it did.
    [Fact]
    public void HoldingFollowsInstalledFacilities()
    {
        var refinery = DemoStation("processing");
        var before = StationWants.Holding(refinery).ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.NotEmpty(before);
        var copy = (OrbitalEntity) EntitySerializer.Unpack(_items, refinery.Zone, EntitySerializer.Pack(refinery));
        Assert.Equal(before.OrderBy(kv => kv.Key.Value, StringComparer.Ordinal), StationWants.Holding(copy).OrderBy(kv => kv.Key.Value, StringComparer.Ordinal));
        var facilities = copy.Equipment.Where(unit => StationKinds.IsRecipeFacility(_items.GetData(unit.EquippableItem))).ToArray();
        Assert.NotEmpty(facilities);
        var crew = copy.Equipment.SelectMany(unit => unit.Behaviors.Select(behavior => behavior.Data).OfType<HabitationData>()).SelectMany(data => data.Table.Select(row => row.Commodity.Key)).ToHashSet();
        foreach (var unit in facilities) Assert.NotNull(copy.TryUnequip(unit));
        var after = StationWants.Holding(copy);
        Assert.All(before.Keys.Where(good => !crew.Contains(good)), good => Assert.False(after.ContainsKey(good)));
        Assert.Equal(before.OrderBy(kv => kv.Key.Value, StringComparer.Ordinal), StationWants.Holding(refinery).OrderBy(kv => kv.Key.Value, StringComparer.Ordinal));
    }

    // What a bay is for is the design's (cut station-role-bays, ruling station-bays-by-category): read from the type, never stored.
    [Fact]
    public void ARoleIsTheDesigns()
    {
        Assert.Equal(BayRole.Stock, new CargoBayData().Role);
        Assert.Equal(BayRole.Stock, new DockingBayData().Role);
        Assert.Equal(BayRole.Ingredients, new IngredientBayData().Role);
        Assert.Equal(BayRole.Products, new ProductBayData().Role);
        Assert.Equal(BayRole.Products, new SiloData().Role);
    }

    // An ingredient or product bay holds commodity stacks only; a Stock bay takes gear.
    [Fact]
    public void RoleBaysHoldBulkOnly()
    {
        var refinery = DemoStation("processing");
        var gear = _cache.GetAll<FactionProductData>().Where(product => _cache.Get(product.Design) is GearData data && data.Shape.Coordinates.Length == 1 && !(data is HullData)).OrderBy(product => product.Name, StringComparer.Ordinal).First();
        foreach (var role in new[] { BayRole.Ingredients, BayRole.Products })
            Assert.All(StationWants.RoleBays(refinery, role), bay => Assert.False(bay.TryStore(_items.CreateInstance(gear)), $"a {role} bay took gear"));
        Assert.Contains(StationWants.RoleBays(refinery, BayRole.Stock), bay => bay.TryStore(_items.CreateInstance(gear)));
    }

    // A sale of a drawn good lands in the ingredient bays and nowhere else.
    [Fact]
    public void ADrawnGoodLandsOnlyInIngredientBays()
    {
        var (_, arena, staged, failures) = Launch(new DemoTerminus(), Inputs(() => 1));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var refinery = StationOfKind(arena, "processing");
        var regolith = GoodNamed("Regolith");
        Assert.All(StationWants.Bays(refinery, regolith), bay => Assert.Equal(BayRole.Ingredients, bay.Data.Role));
        Assert.NotEmpty(StationWants.Bays(refinery, regolith));
        var sold = SoldFrom(staged.Player.CargoBays[0], refinery, regolith, 30);
        Assert.True(sold > 0);
        Assert.Equal(sold, StationWants.RoleBays(refinery, BayRole.Ingredients).Sum(bay => bay.Count(regolith)));
        Assert.Equal(0, refinery.CargoBays.Where(bay => bay.Data.Role != BayRole.Ingredients).Sum(bay => bay.Count(regolith)));
    }

    // Generation fits the role bays to Need for every demo station of the pinned seeds.
    [Fact]
    public void GenerationMeetsNeed()
    {
        foreach (var seed in new uint[] { 1, 2, 3, 69, 97 })
        {
            var (_, arena, _, failures) = Launch(new DemoTerminus(), Inputs(() => seed));
            Assert.True(failures.Count == 0, $"seed {seed}: " + string.Join("; ", failures));
            foreach (var station in arena.Entities.OfType<OrbitalEntity>().Where(entity => entity.HullData.HullType == HullType.Station))
                foreach (var role in new[] { BayRole.Ingredients, BayRole.Products })
                {
                    var cells = StationWants.RoleBays(station, role).Sum(bay => bay.Data.InteriorShape.Coordinates.Length);
                    Assert.True(cells >= StationWants.Need(station, role), $"seed {seed} {station.Name}: {cells} {role} cells, needs {StationWants.Need(station, role)}");
                }
        }
    }

    // A station whose hull cannot take the bays it needs is a hull fault, named: here the refinery recipe's draw outgrows every hull.
    [Fact]
    public void AHullWithoutRoomFailsByName()
    {
        var design = _cache.GetAll<GearData>().Single(data => data.Name == "Refinery");
        // Every recipe of the book, since the demo refinery is tooled for the one that takes the entrance's main ore.
        foreach (var recipe in Production.RunList(_cache, _cache.RefOf(design).Key))
        {
            recipe.Inputs.Add(new CommodityCount { Commodity = new CultRecordRef<ItemData>(GoodNamed("Regolith")), Count = 4000 });
            _cache.Upsert(typeof(RecipeData), recipe, RecipeData.KeyOf(recipe.Output.Key));
        }
        var error = Assert.Throws<InvalidLoadoutException>(() => Launch(new DemoTerminus(), Inputs(() => 1)));
        Assert.Contains("Ingredients", error.Message);
        Assert.Contains("needs", error.Message);
    }

    // Generated gear lands only in the Stock bays and stops at StationStockShare of their cells.
    [Fact]
    public void GearStockOnlyInStockBays()
    {
        foreach (var seed in new uint[] { 1, 2, 3, 69, 97 })
        {
            var (_, arena, _, failures) = Launch(new DemoTerminus(), Inputs(() => seed));
            Assert.True(failures.Count == 0, $"seed {seed}: " + string.Join("; ", failures));
            foreach (var station in arena.Entities.OfType<OrbitalEntity>().Where(entity => entity.HullData.HullType == HullType.Station))
            {
                Assert.All(station.CargoBays.Where(bay => bay.Data.Role != BayRole.Stock), bay => Assert.Empty(bay.Cargo.Keys.Where(item => !(item is ICommodityStack))));
                var stock = StationWants.RoleBays(station, BayRole.Stock).ToArray();
                var gear = stock.Sum(bay => bay.Cargo.Keys.Where(item => !(item is ICommodityStack)).Sum(item => _items.GetData(item).Shape.Coordinates.Length));
                var cells = stock.Sum(bay => bay.Data.InteriorShape.Coordinates.Length);
                Assert.True(gear <= (int) (cells * LoadoutGenerator.StationStockShare) + 1, $"seed {seed} {station.Name}: {gear} of {cells} stock cells hold gear");
            }
        }
    }
}
