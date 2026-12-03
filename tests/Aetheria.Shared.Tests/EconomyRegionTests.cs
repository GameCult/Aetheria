using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameCult.Caching;
using Xunit;

// The region stage of `economy balance --region` (EconomyRegion): the demo region of seed 1 booted as a run boots it and advanced by
// RegionClock's off-screen step. The harness drives and reads; what sim time does off screen is RegionClock's and Zone.AdvanceTo's.
public sealed class EconomyRegionTests
{
    private static string Root => RunStartTests.FindRepoRoot();

    private const double Hours = 2;

    [Fact]
    public void EveryZoneAdvancesToTheHorizon()
    {
        var advanced = 0;
        var moved = false;
        var sample = EconomyRegion.Run(Root, 1, Hours, atEnd: demo =>
        {
            var zones = demo.Galaxy.Zones.Where(zone => zone.Contents != null).ToList();
            advanced = zones.Count;
            Assert.Equal(demo.Galaxy.Zones.Length, zones.Count);
            // The entrance included: Zone.AdvanceTo sets each zone's clock to the span boundary, none steps by itself. Plain values only: a
            // failed assert formats its arguments, and a Zone, Galaxy or Entity formatted walks the whole object graph (stack overflow).
            var late = zones.Where(zone => zone.Contents.ExactTime != Hours * 3600).Select(zone => $"{zone.Name} at {zone.Contents.ExactTime}").ToList();
            Assert.True(late.Count == 0, "zones not at the horizon: " + string.Join("; ", late));
            // Something off the entrance did more than sit: a facility there stalled for a reason or has a cycle under way.
            moved = zones.Where(zone => zone != demo.Galaxy.Entrance)
                .SelectMany(zone => zone.Contents.Entities)
                .SelectMany(entity => entity.Equipment)
                .Any(unit => unit.Behaviors.OfType<Facility>().Any(facility => facility.Stall != Stall.None) || (unit.EquippableItem.Run?.Progress ?? 0) > 0);
        });
        Assert.Equal(advanced, sample.Zones);
        Assert.Equal((int) (Hours * 3600 / RegionClock.Span), sample.Spans);
        Assert.True(moved, "no facility outside the entrance zone has a Stall or a run: only the entrance advanced");
    }

    // A station kind of a faction, taken from the stations outside the entrance that its faction can field, and every station of
    // that faction and kind taken out before the run.
    private static (string Faction, string Kind) Remove(DemoArena demo)
    {
        var stations = demo.Galaxy.Zones.Where(zone => zone != demo.Galaxy.Entrance && zone.Contents != null)
            .SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>().Where(e => e.Kind.IsSet() && e.Faction != null).Select(e => (zone, entity: e)))
            .ToList();
        var pick = stations.First(s => StationKinds.FieldableKindsOf(demo.Cache, s.entity.Faction).Any(kind => kind.Key.Equals(s.entity.Kind.Key))).entity;
        foreach (var (zone, entity) in stations.Where(s => s.entity.Faction == pick.Faction && s.entity.Kind.Key.Equals(pick.Kind.Key)))
            Assert.True(zone.Contents.Remove(entity));
        return (pick.Faction.Name, demo.Cache.Get(pick.Kind).Name);
    }

    [Fact]
    public void MissingLinkIsReported()
    {
        var baseline = EconomyRegion.Run(Root, 1, 0.05);
        (string Faction, string Kind) removed = default;
        var sample = EconomyRegion.Run(Root, 1, 0.05, beforeRun: demo => removed = Remove(demo));
        Assert.DoesNotContain(removed, baseline.MissingLinks);
        // Exactly the removed link is new: the link set is read from the catalog, not from the stations left.
        Assert.Equal(new[] { removed }, sample.MissingLinks.Except(baseline.MissingLinks).ToArray());
        var named = EconomyRegion.Report(new[] { sample }).Where(fault => fault.Invariant == EconomyRegion.HMissingLink && fault.Message.Contains($"{removed.Faction} fields {removed.Kind},")).ToList();
        Assert.Equal(1, named.Count);
        Assert.Equal(0, EconomyRegion.Report(new[] { baseline }).Count(fault => fault.Message.Contains($"{removed.Faction} fields {removed.Kind},")));
    }

    [Fact]
    public void IdleRecipeIsReported()
    {
        // The entrance refinery handed one stack of each ore it wants: the recipes that draw them run, the rest of the region reads Inputs.
        var stored = 0;
        string tooled = null;
        var fed = EconomyRegion.Run(Root, 1, Hours, beforeRun: demo =>
        {
            var station = demo.Processing;
            var tool = station.Equipment.Select(unit => unit.EquippableItem.Tooling).First(tooling => tooling.IsSet());
            tooled = demo.Cache.Get<ItemData>(demo.Cache.Get<RecipeData>(tool.Key).Output.Key).Name;
            foreach (var ore in StationWants.Of(station).Where(key => FieldKinds.IsOre(demo.Cache, demo.Cache.Get<ItemData>(key))))
            {
                var stack = new SimpleCommodity { Data = new CultRecordRef<ItemData>(ore), Quantity = demo.Cache.Get<SimpleCommodityData>(ore).MaxStack };
                if (StationWants.Bays(station, ore).Any(bay => bay.TryStore(stack))) stored++;
            }
        });
        Assert.True(stored > 0, "the refinery took no ore");
        var ranFed = fed.Recipes.Where(recipe => recipe.Ran).Select(recipe => recipe.Output).ToList();
        // The refinery runs the one recipe it is tooled for (ruling demo-refinery-entrance-ore), and the stack it was handed feeds it.
        Assert.Contains(tooled, ranFed);
        var idle = EconomyRegion.Report(new[] { fed }).Where(fault => fault.Invariant == EconomyRegion.HIdle).Select(fault => fault.Record).OrderBy(record => record, StringComparer.Ordinal).ToArray();
        Assert.Equal(fed.Recipes.Where(recipe => !recipe.Ran && !recipe.Final.Keys.All(stall => stall == Stall.Barren)).Select(recipe => $"seed 1 {recipe.Output}").OrderBy(record => record, StringComparer.Ordinal), idle);
        Assert.All(ranFed, output => Assert.DoesNotContain($"seed 1 {output}", idle));
    }


    // The rigs and skimmers of the region are facilities with recipes of their own: with the ground worked, an idle refinery's cause is the
    // ore only another faction makes or whose leg's hauler is lost, never "no haul leg": legs are seeded and fly. The report says extraction runs.
    // A mine lists only the ores its ground holds (StationWants.FacilityRuns), so a refinery is idle for the ore a cross-faction leg or a lost
    // hauler keeps from it. A recipe that never ran is never idle for Room: its product bays take at least one cycle of it. Refined goods that
    // did run fill their share and stall their refinery on Room afterwards (nothing carries them away: ruling no-market-absorption), which
    // reads in the facility lines, not as an idle recipe.
    [Fact]
    public void ExtractionRunsAndTheIdleCauseIsACrossFactionLegOrALostHauler()
    {
        var sample = EconomyRegion.Run(Root, 1, EconomyRegion.DefaultHours);
        Assert.True(sample.Extractors > 0);
        Assert.True(sample.ExtractorsRunning > 0, "no rig or skimmer started a cycle");
        Assert.False(sample.NoExtraction);
        var idle = EconomyRegion.Report(new[] { sample }).Where(fault => fault.Invariant == EconomyRegion.HIdle).Select(fault => fault.Message).ToList();
        // A deal tools only recipes the faction's mines or its own tooled recipes feed, so a seed may have no idle recipe at all; the cross-faction
        // and lost-hauler causes are pinned on built samples (AMissingInputIsTracedOneHopUpstream and the cross-faction test above it).
        Assert.All(idle, message => Assert.DoesNotContain("no haul leg", message));
        Assert.All(idle, message => Assert.DoesNotContain("no room for its output", message));
        Assert.All(idle, message => Assert.DoesNotContain("no extraction runs", message));
        Assert.All(idle, message => Assert.DoesNotContain("moves no cargo", message));
        var text = new StringWriter();
        EconomyRegion.Print(sample, text);
        Assert.Contains($"extraction runs in {sample.ExtractorsRunning} of {sample.Extractors} extraction facilities", text.ToString());
        Assert.DoesNotContain("no extraction runs in the region", text.ToString());
        Assert.Contains("at least", text.ToString());
    }

    // With every extraction facility switched off, the report names it, and the idle cause is the idle extraction above.
    [Fact]
    public void NoExtractionIsNamedWhenNoRigStarts()
    {
        var sample = EconomyRegion.Run(Root, 1, 0.05, beforeRun: demo =>
        {
            foreach (var unit in demo.Galaxy.Zones.SelectMany(zone => zone.Contents.Entities).SelectMany(entity => entity.Equipment).ToList())
                if (unit.Behaviors.OfType<Facility>().Any() && Production.RunList(demo.Cache, unit.EquippableItem.Data.Key).All(recipe => Recipes.IsRaw(demo.Cache, recipe)))
                    unit.Enabled.Value = false;
        });
        Assert.True(sample.Extractors > 0);
        Assert.True(sample.NoExtraction);
        var idle = EconomyRegion.Report(new[] { sample }).Where(fault => fault.Invariant == EconomyRegion.HIdle).Select(fault => fault.Message).ToList();
        Assert.Contains(idle, message => message.Contains("whose recipe is itself idle"));
        var text = new StringWriter();
        EconomyRegion.Print(sample, text);
        Assert.Contains("no extraction runs in the region: every downstream recipe starves", text.ToString());
    }

    // Cause branches on hand-built samples, each the true cause of its own: the booted region has only one of them today.
    private static RegionRecipe Recipe(string output, Stall final, double cycle = 60, params string[] missing)
    {
        var recipe = new RegionRecipe { Output = output, Stations = 1, Cycle = cycle };
        recipe.Final[final] = 1;
        foreach (var good in missing) recipe.Draws[good] = false;
        return recipe;
    }

    private static RegionSample Sample(int extractorsRunning, params RegionRecipe[] recipes)
    {
        var sample = new RegionSample { Seed = 7, Hours = 1, Spans = 60, Extractors = 3, ExtractorsRunning = extractorsRunning };
        sample.Recipes.AddRange(recipes);
        return sample;
    }

    private static string Message(RegionSample sample, string output) =>
        EconomyRegion.Report(new[] { sample }).Single(fault => fault.Invariant == EconomyRegion.HIdle && fault.Record == $"seed 7 {output}").Message;

    [Fact]
    public void RawOreMissingWithNoExtractionNamesTheExtraction()
    {
        var message = Message(Sample(0, Recipe("Iron", Stall.Inputs, 60, "Iron Ore")), "Iron");
        Assert.Contains("Iron Ore, which no recipe in the region makes and no extraction runs", message);
        Assert.DoesNotContain("haul leg", message);
    }

    // A missing input no recipe makes, with extraction running, is plain: nothing in the region makes it.
    [Fact]
    public void RawOreNoRecipeMakesIsNamedWithExtractionRunning()
    {
        var sample = Sample(1, Recipe("Iron", Stall.Inputs, 60, "Iron Ore"));
        Assert.False(sample.NoExtraction);
        var message = Message(sample, "Iron");
        Assert.Contains("Iron Ore, which no recipe in the region makes", message);
        Assert.DoesNotContain("no extraction runs", message);
        Assert.DoesNotContain("haul leg", message);
    }

    private static RegionStation Station(string faction, bool starved, params string[] outputs)
    {
        var station = new RegionStation { Faction = faction };
        var facility = new RegionFacility { Name = "Works", Outputs = outputs.ToList() };
        if (starved) facility.Stalls[Stall.Inputs] = 1;
        station.Facilities.Add(facility);
        return station;
    }

    // A missing input made only by another faction is a cross-faction leg, which waits (region-cross-faction-legs); one made by the
    // consumer's own faction whose seeded leg lost its hauler says so; one made by its own faction with the hauler flying is just not held yet.
    [Fact]
    public void AMissingInputNamesACrossFactionLegOrALostHauler()
    {
        RegionSample Built(string makerFaction, bool lost)
        {
            var sample = Sample(1, Recipe("Iron", Stall.Inputs, 60, "Iron Ore"), new RegionRecipe { Output = "Iron Ore", Stations = 1, Made = 5 });
            sample.Stations.Add(Station("Pirates", true, "Iron"));
            sample.Stations.Add(Station(makerFaction, false, "Iron Ore"));
            if (lost) sample.LostGoods.Add("Iron Ore");
            return sample;
        }
        var cross = Message(Built("Zhestokost", false), "Iron");
        Assert.Contains("Iron Ore, made only by Zhestokost: a cross-faction leg (region-cross-faction-legs)", cross);
        Assert.Contains("hauler is lost", Message(Built("Pirates", true), "Iron"));
        var flying = Message(Built("Pirates", false), "Iron");
        Assert.Contains("whose recipe ran but whose units are not held where this one is made", flying);
        Assert.DoesNotContain("lost", flying);
        Assert.DoesNotContain("cross-faction", flying);
    }
    // A rig runs what its ground holds (Tooling.RunList): an ore no belt of the region holds is in no rig's list, so it is no recipe of the
    // region to be idle, and no fault of the chain.
    [Fact]
    public void ARigListsOnlyWhatItsGroundHolds()
    {
        var lackedEverywhere = new List<CultRecordKey>();
        var sample = EconomyRegion.Run(Root, 1, EconomyRegion.DefaultHours, atEnd: demo =>
        {
            var holds = demo.Galaxy.Zones.SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>()).Select(station => new EntityHold(station)).ToList();
            lackedEverywhere.AddRange(demo.Cache.GetAll<FieldKindData>().SelectMany(kind => kind.Yields).Select(yield => yield.Commodity.Key).Distinct()
                .Where(ore => holds.All(hold => !(hold.Deposit(ore) > 0f))));
        });
        // The premise: some ore is held by no ground, and by the day's end the rigs' product bays (ProductCycles deep) have filled, so the rigs themselves read Room.
        Assert.NotEmpty(lackedEverywhere);
        Assert.Contains(sample.Recipes, recipe => recipe.Final.ContainsKey(Stall.Room));
        Assert.DoesNotContain(sample.Recipes, recipe => lackedEverywhere.Contains(recipe.OutputKey));
    }

    // A recipe on ground that holds none of its good is the placement's to fix (extraction-aware-placement), shown in the table and not
    // a fault of the chain; one that is Barren in some facilities and stalled in others still is.
    [Fact]
    public void ARecipeOnlyBarrenIsNotAFault()
    {
        var barren = Recipe("Gold Ore", Stall.Barren);
        var sample = Sample(0, barren, Recipe("Silver Ore", Stall.Inputs, 60, "Slag"));
        Assert.Empty(EconomyRegion.Report(new[] { sample }).Where(fault => fault.Record == "seed 7 Gold Ore"));
        Assert.Single(EconomyRegion.Report(new[] { sample }), fault => fault.Record == "seed 7 Silver Ore");
        barren.Final[Stall.Inputs] = 1;
        Assert.Contains("the ground it sits on holds none of its good", Message(sample, "Gold Ore"));
    }

    [Fact]
    public void ARecipeWhoseHoldIsFullIsNotBlamedOnItsInputs()
    {
        var message = Message(Sample(0, Recipe("Steel", Stall.Room, 60, "Iron")), "Steel");
        Assert.Contains("no room for its output", message);
        Assert.DoesNotContain("missing", message);
    }

    [Fact]
    public void AMissingInputIsTracedOneHopUpstream()
    {
        var steel = Recipe("Steel", Stall.Inputs, 60, "Iron");
        var ammo = Recipe("Ammo", Stall.Inputs, 60, "Steel");
        var idle = Message(Sample(0, ammo, steel), "Ammo");
        Assert.Contains("Steel, whose recipe is itself idle", idle);
        Assert.DoesNotContain("extraction", idle);
        steel.Made = 5;
        var ran = Message(Sample(0, ammo, steel), "Ammo");
        Assert.Contains("Steel, whose recipe ran but whose units are not held where this one is made", ran);
        Assert.DoesNotContain("haul leg", ran);
    }

    [Fact]
    public void ARecipeThatTakesNoRawOreIsNotBlamedOnExtraction()
    {
        var message = Message(Sample(0, Recipe("Ammo", Stall.Inputs, 60, "Steel"), Recipe("Steel", Stall.Inputs, 60, "Iron Ore")), "Ammo");
        Assert.DoesNotContain("no extraction runs", message);
    }

    [Fact]
    public void TheRecipeTableIsALowerBoundAndNotesACycleOffTheSpan()
    {
        var text = new StringWriter();
        EconomyRegion.Print(Sample(0, Recipe("Algae", Stall.None, 90), Recipe("Hexamine", Stall.None, 120)), text);
        var lines = text.ToString().Split('\n');
        var algae = lines.Single(line => line.TrimStart().StartsWith("Algae |", StringComparison.Ordinal));
        var hexamine = lines.Single(line => line.TrimStart().StartsWith("Hexamine |", StringComparison.Ordinal));
        Assert.Contains("at least 0 made", algae);
        Assert.Contains("cycle 90 s, not a multiple of the 60 s span", algae);
        Assert.Contains("at least 0 made", hexamine);
        Assert.DoesNotContain("not a multiple", hexamine);
    }
    [Fact]
    public void PrintNamesTheRegionAndItsLegs()
    {
        var sample = EconomyRegion.Run(Root, 1, 0.05);
        var text = new StringWriter();
        EconomyRegion.Print(sample, text);
        Assert.Contains("Region, seed 1 (", text.ToString());
        Assert.Contains($"{sample.Legs} seeded legs, {sample.Haulers} haulers flying an order", text.ToString());
        Assert.True(sample.Legs > 0 && sample.Haulers >= sample.Legs);
        Assert.DoesNotContain("no cargo moves", text.ToString());
        Assert.DoesNotContain("hauler parked", text.ToString());
    }

    // Bound (ruling lodur:ruling:deterministic-bound-margin, measured at the head on Starfire, Debug, seed 1, 24 sim h): the share of spans a
    // served rig is not stalled by Room. Without legs it reads 9.7 to 11 (the hold fills and nothing leaves); shipped, the least of the four
    // served rigs reads 26.3. sqrt(26.3 * 11) = 17.0, 1.55 from each. Re-measured with the ingredient shares (cut stationwants-ingredient-share): a
    // refinery takes only its shares, so less leaves the rigs; shipped, the least of the four reads 16.5 and without legs the most reads 11.0 (no
    // legs: nothing leaves a hold, whatever the stations take). sqrt(16.5 * 11.0) = 13.5, 1.22 from each.
    private const double RigRunningShare = 0.135;

    // The legs feed the chain: haulers carry what the mining stations make to the refineries of their faction, so those rigs drain (their
    // holds stop being full) and the refineries of the Pirates and Zhestokost run. An AU or Lucent rig is not required to drain.
    [Fact]
    public void RegionLegsFeedTheChain()
    {
        var served = new HashSet<string>();
        var sample = EconomyRegion.Run(Root, 1, EconomyRegion.DefaultHours, atEnd: demo =>
        {
            var from = demo.Cache.GetAll<HaulOrderData>().Where(order => order.Commitment == RegionLegs.Commitment).Select(order => order.From.Key).ToHashSet();
            foreach (var zone in demo.Galaxy.Zones)
                foreach (var station in zone.Contents.Entities.OfType<OrbitalEntity>().Where(entity => entity.OrbitData.IsSet() && from.Contains(entity.OrbitData)))
                    served.Add(zone.Name + "|" + station.Name);
        });
        Assert.True(sample.Legs > 0 && sample.Haulers >= sample.Legs);
        foreach (var faction in new[] { "Pirates", "Zhestokost" })
        {
            var refineries = sample.Stations.Where(station => station.Faction == faction && station.Kind == "Processing Station").SelectMany(station => station.Facilities)
                .Where(facility => facility.Name == "Refinery").ToList();
            Assert.NotEmpty(refineries);
            Assert.Contains(refineries, refinery => refinery.Outputs.Any(output => sample.Recipes.Single(recipe => recipe.Output == output).Ran));
            // A faction's refineries are tooled for what its own mines and skimmers feed them, so the producers a leg leaves are of either kind.
            var rigs = sample.Stations.Where(station => station.Faction == faction && (station.Kind == "Mining Station" || station.Kind == "Volatiles Station")
                    && served.Contains(station.Zone + "|" + station.Name))
                .SelectMany(station => station.Facilities.Where(facility => facility.Extractor)).ToList();
            Assert.NotEmpty(rigs);
            foreach (var rig in rigs)
            {
                var running = rig.Stalls.TryGetValue(Stall.None, out var spans) ? (double) spans / rig.Stalls.Values.Sum() : 0;
                Assert.True(running > RigRunningShare, $"{faction}: a served rig ran {running:P1} of the spans, no more than {RigRunningShare:P0}");
            }
        }
    }
}
