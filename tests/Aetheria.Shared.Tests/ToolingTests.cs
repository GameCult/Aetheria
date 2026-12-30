using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Xunit;

// Tooling (ruling facilities-tooled-retooling-is-investment): a processing unit runs the one recipe it is tooled for, a rig what its ground
// holds, and Tooling.Deal tools the region's units where their faction's mines feed them. The region seeds are the harness's own.
public sealed class ToolingRegionFixture : IDisposable
{
    public static readonly uint[] Seeds = { 1, 2, 3, 69, 97 };
    public readonly Dictionary<uint, DemoArena> Regions = new Dictionary<uint, DemoArena>();

    public ToolingRegionFixture()
    {
        foreach (var seed in Seeds) Regions[seed] = EconomyLoop.Boot(TestCatalog.FindRepoRoot(), seed, region: true);
    }

    public void Dispose()
    {
        foreach (var region in Regions.Values) region.Dispose();
    }
}

public sealed class ToolingTests : IClassFixture<ToolingRegionFixture>
{
    private readonly ToolingRegionFixture _fixture;

    public ToolingTests(ToolingRegionFixture fixture) => _fixture = fixture;

    private static IEnumerable<(DemoArena Demo, OrbitalEntity Station)> StationsOf(DemoArena demo) =>
        demo.Galaxy.Zones.Where(zone => zone.Contents != null)
            .SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>().Where(entity => entity.Kind.IsSet() && entity.Faction != null).Select(entity => (demo, entity)));

    private static IEnumerable<(DemoArena Demo, OrbitalEntity Station)> Stations(ToolingRegionFixture fixture) => fixture.Regions.Values.SelectMany(StationsOf);

    private static IEnumerable<EquippedItem> Facilities(Entity station) => station.Equipment.Where(unit => unit.Behaviors.OfType<Facility>().Any());

    // What the faction's stations outside the entrance make from the ground, by good.
    private static HashSet<CultRecordKey> GroundGoods(DemoArena demo, Faction faction) =>
        StationsOf(demo).Where(entry => entry.Station.Faction == faction)
            .SelectMany(entry => Facilities(entry.Station).Where(unit => Tooling.IsRawDesign(demo.Cache, unit.EquippableItem.Data.Key))
                .SelectMany(unit => Tooling.RunList(entry.Station, unit.EquippableItem)).Select(recipe => recipe.Output.Key)).ToHashSet();

    [Fact]
    public void ARigMakesWhatItsGroundHolds()
    {
        var rigs = 0;
        foreach (var (demo, station) in Stations(_fixture))
            foreach (var unit in Facilities(station).Where(unit => Tooling.IsRawDesign(demo.Cache, unit.EquippableItem.Data.Key)))
            {
                rigs++;
                var ground = Deposits.Of(station.Zone, demo.Cache).Where(held => held.amount > 0f).Select(held => held.design).ToHashSet();
                var book = Tooling.BookOf(demo.Cache, unit.EquippableItem.Data.Key).Select(recipe => recipe.Output.Key).ToHashSet();
                var runs = Tooling.RunList(station, unit.EquippableItem).Select(recipe => recipe.Output.Key).ToHashSet();
                Assert.Equal(book.Where(ground.Contains).ToHashSet(), runs);
                Assert.Superset(runs, StationWants.Makes(station).Where(good => book.Contains(good)).ToHashSet());
            }
        Assert.True(rigs > 0, "the regions hold no rig or skimmer");
        Assert.Contains(Stations(_fixture), entry => Facilities(entry.Station).Any(unit => Tooling.IsRawDesign(entry.Demo.Cache, unit.EquippableItem.Data.Key)
            && Tooling.RunList(entry.Station, unit.EquippableItem).Count < Tooling.BookOf(entry.Demo.Cache, unit.EquippableItem.Data.Key).Count));
    }

    [Fact]
    public void TheDealToolsOnlyFeasibleRecipes()
    {
        var tooled = 0;
        foreach (var (seed, demo) in _fixture.Regions)
            foreach (var faction in Stations(_fixture).Where(entry => entry.Demo == demo).Select(entry => entry.Station.Faction).Distinct())
            {
                var catalog = demo.Cache;
                var raw = GroundGoods(demo, faction);
                // The entrance refinery's tooling is the scenario's (ruling demo-refinery-entrance-ore), not the deal's,
                // so only non-arena units are asserted; Tooling.Deal still counts the entrance refinery as a supplier in made.
                var allUnits = Stations(_fixture).Where(entry => entry.Demo == demo && entry.Station.Faction == faction)
                    .SelectMany(entry => Facilities(entry.Station).Where(unit => !Tooling.IsRawDesign(catalog, unit.EquippableItem.Data.Key)).Select(unit => unit.EquippableItem)).ToList();
                var units = Stations(_fixture).Where(entry => entry.Demo == demo && entry.Station.Faction == faction && entry.Station.Zone != demo.Arena)
                    .SelectMany(entry => Facilities(entry.Station).Where(unit => !Tooling.IsRawDesign(catalog, unit.EquippableItem.Data.Key)).Select(unit => unit.EquippableItem)).ToList();
                var made = allUnits.Where(unit => unit.Tooling.IsSet()).Select(unit => catalog.Get<RecipeData>(unit.Tooling.Key).Output.Key).ToHashSet();
                foreach (var unit in units.Where(unit => unit.Tooling.IsSet()))
                {
                    tooled++;
                    var recipe = catalog.Get<RecipeData>(unit.Tooling.Key);
                    bool Has(CultRecordKey good) => raw.Contains(good) || made.Contains(good);
                    Assert.True(recipe.Inputs.Concat(recipe.Upkeep).All(input => Has(input.Commodity.Key)), $"seed {seed} {faction.Name}: {recipe.Output.Key.Value} has an input nobody supplies");
                    Assert.True(Recipes.RoleInputsOf(catalog, recipe).All(role => Recipes.Fillers(catalog, role.Name).Any(Has)), $"seed {seed} {faction.Name}: {recipe.Output.Key.Value} has a role nobody fills");
                }
            }
        Assert.True(tooled > 0, "the deal tooled nothing");
    }

    [Fact]
    public void TheDealFollowsSupplyRate()
    {
        var catalog = _fixture.Regions[1].Cache;
        var book = Tooling.BookOf(catalog, catalog.RefOf(catalog.GetByName<GearData>("Refinery")).Key);
        var large = book[0];
        var small = book[1];
        var rates = new Dictionary<RecipeData, double> { [large] = 3, [small] = 1 };
        var seats = new Dictionary<RecipeData, int> { [large] = 0, [small] = 0 };
        var dealt = Enumerable.Range(0, 4).Select(_ => Tooling.Seat(new[] { large, small }, rates, seats, "Pirates")).ToArray();
        Assert.Equal(3, dealt.Count(recipe => recipe == large));
        Assert.Equal(1, dealt.Count(recipe => recipe == small));

        // Equal rates split by the stable hash of faction and recipe, so a faction's tie always falls the same way and another's may not.
        var even = new Dictionary<RecipeData, double> { [large] = 1, [small] = 1 };
        RecipeData Tie(string faction) => Tooling.Seat(new[] { large, small }, even, new Dictionary<RecipeData, int> { [large] = 0, [small] = 0 }, faction);
        Assert.Equal(Tie("Pirates"), Tie("Pirates"));
        Assert.Contains(new[] { "Pirates", "Zhestokost", "Lucent Media", "Aeronautics Unlimited", "Orbital Forge" }, faction => Tie(faction) != Tie("Pirates"));

        // The deal draws no item: a region booted again has each unit tooled as before.
        using var again = EconomyLoop.Boot(TestCatalog.FindRepoRoot(), 1, region: true);
        string Tooling1(DemoArena demo) => string.Join(";", demo.Galaxy.Zones.SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>())
            .SelectMany(station => Facilities(station)).Select(unit => unit.EquippableItem.Tooling.IsSet() ? unit.EquippableItem.Tooling.Key.Value : "-"));
        Assert.Equal(Tooling1(_fixture.Regions[1]), Tooling1(again));
    }

    [Fact]
    public void RoleBaysFollowTheTooling()
    {
        var checkedStations = 0;
        foreach (var (demo, station) in Stations(_fixture))
        {
            if (!Facilities(station).Any()) continue;
            checkedStations++;
            foreach (var role in new[] { BayRole.Ingredients, BayRole.Products })
                Assert.True(StationWants.RoleBays(station, role).Sum(bay => bay.Data.InteriorShape.Coordinates.Length) >= StationWants.Need(station, role),
                    $"{station.Name}: {role} bays are short of the tooled list's need");
        }
        Assert.True(checkedStations > 0);
        // A station none of whose units is tooled needs no bay for them.
        var idle = Stations(_fixture).FirstOrDefault(entry => Facilities(entry.Station).Any() && Facilities(entry.Station).All(unit => !unit.EquippableItem.Tooling.IsSet()
            && !Tooling.IsRawDesign(entry.Demo.Cache, unit.EquippableItem.Data.Key)));
        if (idle.Station != null) Assert.Equal(0, StationWants.Need(idle.Station, BayRole.Products));
    }

    [Fact]
    public void ToolingSurvivesSaveAndLegs()
    {
        var demo = _fixture.Regions[1];
        var (_, station) = Stations(_fixture).First(entry => entry.Demo == demo && Facilities(entry.Station).Any(unit => unit.EquippableItem.Tooling.IsSet()));
        var unit = Facilities(station).First(held => held.EquippableItem.Tooling.IsSet()).EquippableItem;
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        var restored = MessagePackSerializer.Deserialize<EquippableItem>(MessagePackSerializer.Serialize(unit, options), options);
        Assert.Equal(unit.Tooling.Key, restored.Tooling.Key);

        var orders = demo.Cache.GetAll<HaulOrderData>().Where(order => order.Commitment == RegionLegs.Commitment).ToArray();
        Assert.NotEmpty(orders);
        var stations = demo.Galaxy.Zones.SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>()).Where(entity => entity.OrbitData.IsSet()).ToArray();
        foreach (var order in orders)
        {
            var from = stations.First(entity => entity.OrbitData.Equals(order.From.Key) && entity.Faction != null);
            var makes = StationWants.Makes(from);
            Assert.All(order.Goods, good => Assert.Contains(good.Key, makes));
        }
    }
}
