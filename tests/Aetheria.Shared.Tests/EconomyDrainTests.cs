using System;
using System.IO;
using System.Linq;
using GameCult.Caching;
using Xunit;

// The station-drain stage of `economy balance --drain` (EconomyDrain) on the demo run of seed 1: the shipped refinery drains its first
// fill into its silo (a silo the outputs cannot land in is the Room stall fault), the trade hub's silo and stock bay take ore apart, and
// the window by steps agrees with the window by spans.
public sealed class EconomyDrainTests
{
    private static string Root => TestCatalog.FindRepoRoot();

    // The base loop's sorties of seed 1, mined once: the one belt of the seed, capped, 131 units of mixed ore.
    private static readonly Lazy<LoopSample[]> Seed1 = new Lazy<LoopSample[]>(() => EconomyLoop.Sorties(TestCatalog.FindRepoRoot(), 1, 150).ToArray());

    private static string Printed(DrainSample sample)
    {
        var text = new StringWriter();
        EconomyDrain.Print(sample, text);
        return text.ToString();
    }

    private static StationDrain Station(DrainSample sample, string role) => sample.Stations.Single(station => station.Role == role);

    // Room for outputs: the refinery's starting gear put away once the sale has filled the bay.
    private static void PutGearAway(DemoArena demo)
    {
        foreach (var bay in demo.Processing.CargoBays)
            foreach (var gear in bay.Cargo.Keys.Where(item => !(item is ICommodityStack)).ToList()) bay.Remove(gear);
    }

    // A silo the refinery's outputs cannot land in: every cell holds Iron, so a recipe with room under its share still ends its cycle
    // with nowhere to put the batch.
    private static void JamSilo(DemoArena demo)
    {
        var iron = new CultRecordKey("commodity:iron");
        var stack = demo.Cache.Get<SimpleCommodityData>(iron).MaxStack;
        foreach (var bay in demo.Processing.CargoBays.Where(bay => bay.Data is SiloData))
            while (bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(iron), Quantity = stack })) { }
    }

    [Fact]
    public void DrainIsDeterministic()
    {
        var first = Printed(EconomyDrain.Run(Root, 1, 30, 2, Seed1.Value));
        var second = Printed(EconomyDrain.Run(Root, 1, 30, 2, Seed1.Value));
        Assert.Equal(first, second);
        Assert.Contains("Station drain, seed 1", first);
    }

    // The sortie rig after Boot was lifted out of it, on the shipped catalog, read at the commit before the extraction; re-read at the authored starter
    // (131/73/58, 1295, 131 mined at the generated one): Light Lasers on the Energy mounts instead of the seed-1 draw. What the refinery buys of the
    // 120 mined units is its shares of its ingredient bays, in whole cells (cut station-role-bays), and only of the ores its one tooled recipe
    // takes (cut facility-tooling, ruling demo-refinery-entrance-ore): 50 sold and 67 refused for 220 credits, the 5 cells of the Iron role's one
    // pooled share at IngredientCycles 4 (20 and 97 for 70 with a share split over the role's fillers, 23 and 97 for 895 with the whole
    // book drawn, 10 and 110 for 851 on the stock room, 72 sold for 970 with an unbounded intake); the mined units and the sortie's time are the rig's own and did not move.
    [Fact]
    public void SortieOutputUnchangedByBoot()
    {
        var sample = Seed1.Value.Single();
        Assert.Equal((118, 114, 0), (sample.Units, sample.UnitsSold, sample.UnitsRefused));
        Assert.Equal(537, sample.SellValue);
        Assert.InRange(sample.Repair, 1, 60);
        Assert.True(sample.Net > 0, $"seed 1 sortie net {sample.Net}");
        Assert.Equal(150, sample.SimSeconds, 3);
        Assert.Equal(118, sample.Mined.Sum(m => m.Units));
    }

    // The crew's draw is read apart from the facilities' (finding crew-draw-unmeasured): each station's quarters are stepped through every
    // span of the horizon beside its facilities by the shipped off-screen step, and the drain prints what they asked of the hold per sim hour
    // and the spans they went short in. The shipped stations hold no Water, Oxygen or Algae to start with, so the crew is short in most spans.
    [Fact]
    public void TheDrainReadsTheCrewApartFromTheFacilities()
    {
        var sample = EconomyDrain.Run(Root, 1, 30, 2, Seed1.Value);
        foreach (var station in sample.Stations)
        {
            var crew = Assert.Single(station.Crew);
            Assert.Equal(("Crew Quarters", 20, 120, 7200.0), (crew.Name, crew.Occupants, crew.Spans, crew.Seconds));
            // Twenty occupants over two hours at the drafted rates: Water 2.0, Oxygen 1.5 and Algae 1.0 per occupant hour.
            Assert.Equal(new[] { ("Algae", 40.0), ("Oxygen", 60.0), ("Water", 80.0) }, crew.Asked.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, Math.Round(kv.Value, 6))));
            // Pinned: the first span owes no whole unit of any row (20 occupants x 2 Water an hour is 0.67 a span), every later one owes some
            // and the hold has none.
            Assert.Equal(119, crew.ShortSpans);
            Assert.Contains("crew Crew Quarters (20 occupants): per sim hour asked ", Printed(sample));
        }
    }

    // What the crew asks reads its population: a quarters holding ten of its twenty asks half (the figure reads Habitants.Size, not Capacity).
    [Fact]
    public void TheCrewAsksForItsPopulationNotItsCapacity()
    {
        var sample = EconomyDrain.Run(Root, 1, 30, 2, Seed1.Value, demo =>
        {
            var quarters = demo.Processing.Equipment.Single(unit => unit.Behaviors.OfType<Habitation>().Any());
            quarters.EquippableItem.Habitants = new Habitants { Size = 10, Owed = new double[3] };
        });
        var crew = Assert.Single(Station(sample, "processing").Crew);
        Assert.Equal(new[] { ("Algae", 20.0), ("Oxygen", 30.0), ("Water", 40.0) }, crew.Asked.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, Math.Round(kv.Value, 6))));
    }

    // A drain copy shares no object with the live station: EntitySerializer.Pack alone puts the live stacks in the pack, so a copy
    // made from it would move the original's units when it sells or takes (Soul s1, copy-isolation-unpinned).
    [Fact]
    public void ACopyNeverSharesObjectsWithTheLiveStation()
    {
        using var demo = EconomyLoop.Boot(Root, 1);
        var ore = demo.Cache.GetAll<SimpleCommodityData>().First(design => FieldKinds.IsOre(demo.Cache, design));
        Assert.True(demo.Zenith.CargoBays.Any(bay => bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(demo.Cache.RefOf(ore).Key), Quantity = 5 })));
        var live = demo.Zenith.CargoBays.SelectMany(bay => bay.Cargo.Keys).ToList();
        Assert.Contains(live, item => item is ICommodityStack);

        var copy = EconomyDrain.Copy(demo, demo.Zenith);
        var copied = copy.CargoBays.SelectMany(bay => bay.Cargo.Keys).ToList();
        Assert.Equal(live.Count, copied.Count);
        Assert.DoesNotContain(copied, item => live.Any(held => ReferenceEquals(held, item)));

        long Units(Entity entity) => entity.CargoBays.SelectMany(bay => bay.Cargo.Keys.OfType<ICommodityStack>()).Sum(stack => (long) stack.Quantity);
        var before = Units(demo.Zenith);
        foreach (var bay in copy.CargoBays)
            foreach (var stack in bay.Cargo.Keys.OfType<ICommodityStack>().ToList()) bay.Remove((ItemInstance) stack);
        Assert.Equal(before, Units(demo.Zenith));
        Assert.Equal(0, Units(copy));
    }

    [Fact]
    public void WindowAgreesWithSpans()
    {
        // Long enough for the first cycle to end: a Room stall is inside the window, not only the horizon (Soul s1, window-stall-vacuous).
        // The shipped refinery lands its first batch in the silo and never stalls; the jammed silo does, and both agree with the spans.
        var sample = EconomyDrain.Run(Root, 1, 700, 1, Seed1.Value);
        Assert.All(sample.Stations, station => Assert.Empty(station.WindowDisagreements));
        Assert.DoesNotContain(EconomyDrain.Report(new[] { sample }), fault => fault.Invariant == EconomyDrain.HSim);
        Assert.False(Station(sample, "processing").Facilities.Single().WindowSteps.TryGetValue(Stall.Room, out var shippedRoom) && shippedRoom > 0);

        var jammed = EconomyDrain.Run(Root, 1, 1000, 1, Seed1.Value, beforeWindow: JamSilo);
        Assert.All(jammed.Stations, station => Assert.Empty(station.WindowDisagreements));
        Assert.DoesNotContain(EconomyDrain.Report(new[] { jammed }), fault => fault.Invariant == EconomyDrain.HSim);
        Assert.True(Station(jammed, "processing").Facilities.Single().WindowSteps.TryGetValue(Stall.Room, out var roomSteps) && roomSteps > 0);

        // A facility that does not run on screen while the spans run it: the held counts and the run part.
        var off = EconomyDrain.Run(Root, 1, 120, 1, Seed1.Value, beforeWindow: demo =>
        {
            foreach (var unit in demo.Processing.Equipment.Where(item => item.Behaviors.OfType<Facility>().Any())) unit.Enabled.Value = false;
        });
        Assert.NotEmpty(Station(off, "processing").WindowDisagreements);
        Assert.Contains(EconomyDrain.Report(new[] { off }), fault => fault.Invariant == EconomyDrain.HSim && fault.Record == "seed 1 processing");
    }

    // The screen one step ahead of the span path, which no held count sees: a facility with room has the same units held and a run
    // 0.02 s further on (Soul s1, hsim-blind-to-time-skew).
    [Fact]
    public void WindowSeesATimeSkew()
    {
        var even = EconomyDrain.Run(Root, 1, 120, 1, Seed1.Value, beforeWindow: PutGearAway);
        Assert.Empty(Station(even, "processing").WindowDisagreements);

        var skewed = EconomyDrain.Run(Root, 1, 120, 1, Seed1.Value, beforeWindow: PutGearAway, onStep: (demo, step) =>
        {
            if (step == 0) demo.Arena.Update(EconomyLoop.Step);
        });
        var parted = Station(skewed, "processing").WindowDisagreements;
        Assert.Single(parted);
        Assert.Contains("run", parted[0]);
        Assert.Contains(EconomyDrain.Report(new[] { skewed }), fault => fault.Invariant == EconomyDrain.HSim);
    }

    [Fact]
    public void AFullRefineryIsAStallFault()
    {
        // The sale fills the entrance pool (three sorties of ore, drained in 12 sim h); the outputs land in the silo, so the ore drains to nothing and the stall is Inputs.
        var shipped = EconomyDrain.Run(Root, 1, 30, 24, Seed1.Value);
        var refinery = Station(shipped, "processing");
        Assert.True(refinery.Filled);
        Assert.Contains(refinery.Outputs, pile => pile.Hourly.Any(units => units > 0));
        // The ore drains: what the fill brought is run down to less than one cycle of the recipe takes (a residue that cannot start one is no Room).
        Assert.Contains(refinery.Ores, ore => ore.Hourly.Last() < ore.Hourly.First());
        Assert.Null(refinery.FirstRoomStall);
        Assert.Equal(Stall.Inputs, refinery.Facilities.Single().HorizonEnd);
        // The ore the sale brought lands only to its shares, so goods whose partners the sortie did not bring (Isoferroplatinum without Sperrylite,
        // Native Gold, Troilite without its partner) stay held while the refinery waits Inputs: the supply-bound stall, never a Room one.
        var held = Assert.Single(EconomyDrain.Report(new[] { shipped }), f => f.Invariant == EconomyDrain.HStall);
        Assert.Contains("stalled Inputs", held.Message);
        Assert.DoesNotContain("Room", held.Message);

        // Positive control: a silo the batch cannot land in ends the horizon stalled Room with ore still held, which is the fault.
        var jammed = EconomyDrain.Run(Root, 1, 30, 4, Seed1.Value, beforeWindow: JamSilo);
        var stuck = Station(jammed, "processing");
        Assert.Equal(Stall.Room, stuck.Facilities.Single().HorizonEnd);
        Assert.NotNull(stuck.FirstRoomStall);
        var fault = Assert.Single(EconomyDrain.Report(new[] { jammed }), f => f.Invariant == EconomyDrain.HStall);
        Assert.Contains("Room", fault.Message);
    }

    // Without outflow a supplied refinery saturates: products reach their share and the ores of full products are no longer bought. Each ore comes
    // only to its share (ruling stations-buy-ingredients-to-target-share), so the shipped refinery keeps running the recipes whose products have
    // room: it never stalls Room, where an unbounded intake once filled every product, and the harness names no saturated station. The
    // saturated fault itself is read on a sample that ends Room-stalled.
    [Fact]
    public void ASaturatedRefineryIsNamed()
    {
        var supplied = EconomyDrain.Run(Root, 1, 30, 72, Seed1.Value, supplied: true);
        var refinery = Station(supplied, "processing");
        // A refinery tooled for one recipe has no other to run beside a full product: its ores stop being bought, and it stalls Room once its
        // bays' ore is spent with nothing taking the product out (ruling no-market-absorption), which the report names.
        Assert.NotNull(refinery.FirstSaturated);
        Assert.True(refinery.WantedEnd < refinery.WantedStart);
        Assert.Equal(Stall.Room, refinery.Facilities.Single().HorizonEnd);
        Assert.Contains(EconomyDrain.Report(new[] { supplied }), f => f.Invariant == EconomyDrain.HSaturated);

        var stalled = new DrainSample { Seed = 1, Supplied = true, HorizonHours = 24, Usable = 1 };
        stalled.Stations.Add(new StationDrain
        {
            Role = "processing", FirstSaturated = 3600, WantedStart = 20, WantedEnd = 4,
            Facilities = { new FacilityDrain { Name = "Refinery", HorizonEnd = Stall.Room, Saturated = { "Steel" }, OresLeft = { "Regolith" } } }
        });
        var fault = Assert.Single(EconomyDrain.Report(new[] { stalled }), f => f.Invariant == EconomyDrain.HSaturated);
        Assert.Contains("nothing taking them out", fault.Message);
        Assert.DoesNotContain(EconomyDrain.Report(new[] { stalled }), f => f.Invariant == EconomyDrain.HStall);

        // One fill, no supply: nothing saturates, and the report names none.
        var once = EconomyDrain.Run(Root, 1, 30, 24, Seed1.Value);
        Assert.Null(Station(once, "processing").FirstSaturated);
        Assert.DoesNotContain(EconomyDrain.Report(new[] { once }), f => f.Invariant == EconomyDrain.HSaturated);
    }

    // A sortie the base loop faults is a fault of its own and no sortie of the fill count (Soul s1, fill-count-artifact).
    [Fact]
    public void AFaultedSortieIsReportedAndLeftOutOfTheFill()
    {
        var mined = Seed1.Value.Single().Mined;
        var ammoOut = new LoopSample { Seed = 1, Belt = 0, Belts = 2, BeltKind = "Carbonaceous", Outcome = LoopOutcome.AmmoOut, SimSeconds = 12.4, Units = 18, Mined = mined };
        var rig = new LoopSample { Seed = 1, Belt = 1, Belts = 2, BeltKind = "Metallic", Outcome = LoopOutcome.RigFault, Note = "no rock of the belt could be targeted" };

        var none = EconomyDrain.Run(Root, 1, 20, 1, new[] { ammoOut, rig });
        Assert.Equal(0, none.Usable);
        Assert.Equal(2, none.Excluded.Count);
        Assert.All(none.Stations, station => Assert.Empty(station.Sorties));
        Assert.Equal(2, EconomyDrain.Report(new[] { none }).Count(fault => fault.Invariant == EconomyDrain.HSortie));
        Assert.Contains("sorties usable 0 of 2", Printed(none));

        var some = EconomyDrain.Run(Root, 1, 20, 1, new[] { ammoOut }.Concat(Seed1.Value).ToArray());
        Assert.Equal(1, some.Usable);
        Assert.Single(EconomyDrain.Report(new[] { some }), fault => fault.Invariant == EconomyDrain.HSortie);
        Assert.Equal(EconomyDrain.Run(Root, 1, 20, 1, Seed1.Value).Stations[1].Sorties.Count, some.Stations[1].Sorties.Count);
    }

    [Fact]
    public void DrainRefusesLoopAndStrayOptions()
    {
        var refused = new[]
        {
            new[] { "balance", "--drain", "--loop" },
            new[] { "balance", "--loop", "1", "--window", "5" },
            new[] { "balance", "--drain", "--cap", "5" },
            new[] { "balance", "--drain", "--horizon", "0" },
            new[] { "balance", "--drain", "--window" },
            new[] { "balance", "--loop", "1", "--cap", "1e39" }
        };
        foreach (var args in refused)
        {
            var output = new StringWriter();
            Assert.Equal(1, EconomyCommand.Run(args, output));
            Assert.Contains("balance --drain [<seed>...]", output.ToString());
        }
    }

    [Fact]
    public void IntakeSplitsSiloAndStock()
    {
        var sample = EconomyDrain.Run(Root, 1, 20, 1, Seed1.Value);
        var zenith = Station(sample, "trade-hub");
        var silo = zenith.Bays.Single(bay => bay.Role == BayRole.Products);
        var stock = zenith.Bays.Single(bay => bay.Role == BayRole.Stock);
        Assert.Equal(("Nickel-Iron", 640), silo.Capacity.First(c => c.Ore == "Nickel-Iron"));
        Assert.Equal(("Nickel-Iron", 80), stock.Capacity.First(c => c.Ore == "Nickel-Iron"));
        // Onward-haul ore goes to the silo only (ore-haul-run): the stock bay holds room for it but takes none.
        Assert.True(silo.Taken > 0);
        Assert.Equal(0, stock.Taken);
        Assert.Equal(zenith.Sorties.Sum(sale => sale.Sold), silo.Taken);
        Assert.Equal(1, sample.Parked);
    }
}
