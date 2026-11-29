using System;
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
        var baseline = EconomyRegion.Run(Root, 1, Hours);
        // The entrance refinery handed one stack of each ore it wants: the recipes that draw them run, the rest of the region reads Inputs.
        var stored = 0;
        var fed = EconomyRegion.Run(Root, 1, Hours, beforeRun: demo =>
        {
            var station = demo.Processing;
            foreach (var ore in StationWants.Of(station).Where(key => FieldKinds.IsOre(demo.Cache, demo.Cache.Get<ItemData>(key))))
            {
                var stack = new SimpleCommodity { Data = new CultRecordRef<ItemData>(ore), Quantity = demo.Cache.Get<SimpleCommodityData>(ore).MaxStack };
                if (StationWants.Bays(station, ore).Any(bay => bay.TryStore(stack))) stored++;
            }
        });
        Assert.True(stored > 0, "the refinery took no ore");
        var ranFed = fed.Recipes.Where(recipe => recipe.Ran).Select(recipe => recipe.Output).ToList();
        Assert.NotEmpty(ranFed.Except(baseline.Recipes.Where(recipe => recipe.Ran).Select(recipe => recipe.Output)));
        var idle = EconomyRegion.Report(new[] { fed }).Where(fault => fault.Invariant == EconomyRegion.HIdle).Select(fault => fault.Record).OrderBy(record => record, StringComparer.Ordinal).ToArray();
        Assert.Equal(fed.Recipes.Where(recipe => !recipe.Ran).Select(recipe => $"seed 1 {recipe.Output}").OrderBy(record => record, StringComparer.Ordinal), idle);
        Assert.All(ranFed, output => Assert.DoesNotContain($"seed 1 {output}", idle));
    }


    // With no extraction running, an idle recipe's cause is upstream, and no line blames cargo movement for it.
    [Fact]
    public void IdleCauseIsNamedAndUpstreamWhenNothingIsExtracted()
    {
        var sample = EconomyRegion.Run(Root, 1, 0.05);
        Assert.True(sample.Extractors > 0);
        Assert.True(sample.NoExtraction, "an extraction facility ran: the premise of this test is gone");
        var idle = EconomyRegion.Report(new[] { sample }).Where(fault => fault.Invariant == EconomyRegion.HIdle).Select(fault => fault.Message).ToList();
        Assert.NotEmpty(idle);
        // A recipe that draws raw ore says so; one that draws an intermediate names the idle recipe above it instead.
        Assert.Contains(idle, message => message.Contains("no extraction runs"));
        Assert.Contains(idle, message => message.Contains("whose recipe is itself idle"));
        Assert.All(idle, message => Assert.Contains("missing ", message));
        Assert.All(idle, message => Assert.DoesNotContain("moves no cargo", message));
        var text = new StringWriter();
        EconomyRegion.Print(sample, text);
        Assert.Contains("no extraction runs in the region: every downstream recipe starves", text.ToString());
        Assert.Contains("at least", text.ToString());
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

    [Fact]
    public void RawOreMissingWithExtractionRunningNamesTheHaulLeg()
    {
        var sample = Sample(1, Recipe("Iron", Stall.Inputs, 60, "Iron Ore"));
        Assert.False(sample.NoExtraction);
        var message = Message(sample, "Iron");
        Assert.Contains("no haul leg brings from outside", message);
        Assert.DoesNotContain("no extraction runs", message);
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
        Assert.Contains("Steel, whose recipe ran but whose units are not held where this one is made: no haul leg", ran);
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
    public void PrintNamesTheRegionAndWhatItDoesNotMove()
    {
        var sample = EconomyRegion.Run(Root, 1, 0.05);
        var text = new StringWriter();
        EconomyRegion.Print(sample, text);
        Assert.Contains("Region, seed 1 (", text.ToString());
        Assert.Contains("no cargo moves between stations", text.ToString());
    }
}
