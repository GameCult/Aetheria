using System;
using System.IO;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Xunit;

// Station packages (aetheria-release, cuts station-packages and station-package-processing): a package hull of type Station enters
// the game as data through the one compose path, names its kind (HullData.Kind, written by ship-authoring kind) and is drawn for that
// kind by StationKinds and LoadoutGenerator. The first is GameData/Mods/aetheria.arsenal-depot, the Zhestokost Arsenal Depot, whose
// offer makes every depot stand-in live; the second is aetheria.seized-refinery, the Pirates' Seized Refinery on a Zhestokost donor,
// the processing station. The tests read the owners (ruling census-tests-read-the-owners).
public sealed class StationPackageTests : IDisposable
{
    private const string Id = "aetheria.arsenal-depot";
    private const string RefineryId = "aetheria.seized-refinery";
    private readonly TempDirectory _temp = new TempDirectory("aetheria-stationpackage-");
    private string _root => _temp.Path;
    private int _caches;

    public void Dispose() => _temp.Dispose();

    private static CultRecordRef<StationKindData> Kind(string id) => new CultRecordRef<StationKindData>(StationKindData.KeyOf(id));

    // The booted catalog (TestCatalog.Repo: shipped catalog with the first-party packages composed in), a private copy so a test may edit it.
    private CultCache Catalog() => TestCatalog.OpenCopy(Path.Combine(_root, $"catalog{_caches++}"), withRunStore: false);

    private static HullData Depot(CultCache cache) => cache.Get(new CultRecordRef<HullData>(ShipModCatalog.HullKey(Id)));

    // What stands in the way of this maker's generator drawing this hull and fitting a docking bay and a heater, or null.
    private static string Fault(CultCache cache, Faction maker, HullData hull)
    {
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var random = new CultMath.Random(1u);
        var generator = new LoadoutGenerator(ref random, items, null, null, maker, .5f);
        OrbitalEntityPack pack;
        try { pack = generator.GenerateStationLoadout(hull.Kind); }
        catch (InvalidLoadoutException error) { return $"{hull.Name}: {error.Message}"; }
        if (pack == null) return $"{hull.Name}: no station was drawn for its kind.";
        var entity = EntitySerializer.Unpack(items, null, pack);
        if (!entity.HullData.Kind.Key.Equals(hull.Kind.Key)) return $"{hull.Name}: the draw gave a {entity.HullData.Name}, not a hull of its kind.";
        if (pack.DockingBays.Length == 0) return $"{hull.Name}: no docking bay was fitted.";
        if (!entity.Equipment.Select(item => item.Data).OfType<GearData>().Any(gear => gear.Behaviors.Any(behavior => behavior is HeatData)))
            return $"{hull.Name}: no heater was fitted.";
        return null;
    }

    [Fact]
    public void TheDepotIsAnOfferedStationOfKindDepot()
    {
        using var cache = Catalog();
        var hull = Depot(cache);
        Assert.NotNull(hull);
        Assert.Equal(("Arsenal Depot", HullType.Station), (hull.Name, hull.HullType));
        Assert.Equal(StationKindData.KeyOf("depot"), hull.Kind.Key);
        Assert.True(hull.Visual.IsSet());
        var product = Assert.Single(cache.GetAll<FactionProductData>(), p => p.Design.Key.Equals(ShipModCatalog.HullKey(Id)));
        Assert.Equal("Zhestokost", cache.Get(product.Manufacturer).Name);
        Assert.True(LoadoutGenerator.IsDrawable(cache, product, hull));
    }

    // The processing station: a Pirate-made, offered Station hull of kind processing whose Facility row takes the Refinery; Pirates, who
    // placed only mining before, can now field processing, and the Zhestokost stand-in to depot is unchanged.
    [Fact]
    public void TheSeizedRefineryIsAnOfferedPirateProcessingStation()
    {
        using var cache = Catalog();
        var hull = cache.Get(new CultRecordRef<HullData>(ShipModCatalog.HullKey(RefineryId)));
        Assert.NotNull(hull);
        Assert.Equal(("🔥🏭", HullType.Station), (hull.Name, hull.HullType));
        Assert.Equal(StationKindData.KeyOf("processing"), hull.Kind.Key);
        Assert.True(hull.Visual.IsSet());
        var product = Assert.Single(cache.GetAll<FactionProductData>(), p => p.Design.Key.Equals(ShipModCatalog.HullKey(RefineryId)));
        var pirates = cache.Get(product.Manufacturer);
        Assert.Equal("Pirates", pirates.Name);
        Assert.True(LoadoutGenerator.IsDrawable(cache, product, hull));
        var refinery = Assert.Single(cache.GetAll<GearData>(), gear => gear.Name == "Refinery");
        Assert.Contains(hull.Hardpoints, row => row.Type == HardpointType.Facility && row.Takes(refinery));
        var processing = Kind("processing");
        Assert.Equal(processing.Key, StationKinds.HullKindFor(cache, pirates, processing).Key);
        Assert.Contains(processing.Key, StationKinds.FieldableKindsOf(cache, pirates).Select(fieldable => fieldable.Key));
    }

    [Fact]
    public void EveryDepotStandInIsLive()
    {
        using var cache = Catalog();
        var depot = Kind("depot");
        var standIns = cache.GetAll<StationKindData>()
            .SelectMany(kind => kind.StandIns.Where(entry => entry.Kind.Key.Equals(depot.Key)).Select(entry => (kind: cache.RefOf(kind), faction: cache.Get(entry.Faction))))
            .ToArray();
        Assert.NotEmpty(standIns);
        foreach (var (kind, faction) in standIns)
        {
            Assert.Equal(depot.Key, StationKinds.HullKindFor(cache, faction, kind).Key);
            Assert.Contains(kind.Key, StationKinds.FieldableKindsOf(cache, faction).Select(fieldable => fieldable.Key));
        }
    }

    [Fact]
    public void EveryStationPackageGeneratesItsKind()
    {
        using var cache = Catalog();
        var packages = cache.GetAll<HullData>().Where(hull => hull.HullType == HullType.Station && hull.Visual.IsSet()).ToArray();
        Assert.Contains(Depot(cache), packages);
        Assert.Contains(cache.Get(new CultRecordRef<HullData>(ShipModCatalog.HullKey(RefineryId))), packages);
        foreach (var hull in packages)
        {
            var makers = cache.GetAll<FactionProductData>().Where(p => p.Design.Key.Equals(cache.RefOf(hull).Key)).Select(p => cache.Get(p.Manufacturer));
            foreach (var maker in makers) Assert.Null(Fault(cache, maker, hull));
        }
    }

    // The generation check is not vacuous: a station package too small to take a docking bay fails it, naming the package.
    [Fact]
    public void AStationThatTakesNoDockingBayFails()
    {
        using var cache = Catalog();
        var depot = Depot(cache);
        var depotProduct = cache.GetAll<FactionProductData>().Single(p => p.Design.Key.Equals(cache.RefOf(depot).Key));
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        var tiny = MessagePackSerializer.Deserialize<HullData>(MessagePackSerializer.Serialize(depot, options), options);
        tiny.Name = "Tiny Depot";
        tiny.Shape = new Shape(3, 3);
        foreach (var cell in tiny.Shape.AllCoordinates) tiny.Shape[cell] = true;
        tiny.Hardpoints.Clear();
        var row = new Shape(2, 2);
        foreach (var cell in row.AllCoordinates) row[cell] = true;
        // The one Facility row a depot's facilities and quarters ask for: the fault under test is the docking bay, which comes after them.
        tiny.Hardpoints.Add(new HardpointData { Type = HardpointType.Facility, Position = new CultMath.int2(1, 0), Shape = row, Transform = "Fa.1" });
        var tinyRef = cache.Upsert(tiny);
        var tinyProduct = MessagePackSerializer.Deserialize<FactionProductData>(MessagePackSerializer.Serialize(depotProduct, options), options);
        tinyProduct.Name = "Tiny Depot";
        tinyProduct.Design = new CultRecordRef<CraftedItemData>(tinyRef.Key);
        cache.Upsert(tinyProduct);
        depotProduct.NotOffered = true;
        cache.Upsert(depotProduct);

        var fault = Fault(cache, cache.Get(tinyProduct.Manufacturer), tiny);
        Assert.NotNull(fault);
        Assert.Contains("Tiny Depot", fault);
        Assert.Contains("docking bay", fault);
    }

    // Every station hull must carry a ReflectorData cross-section so it cannot drop out of sensor visibility once combat heat fades.
    [Fact]
    public void EveryStationHullCarriesReflectorData()
    {
        using var cache = Catalog();
        var stations = cache.GetAll<HullData>().Where(hull => hull.HullType == HullType.Station).ToArray();
        Assert.NotEmpty(stations);
        foreach (var station in stations)
        {
            var reflectors = (station.Behaviors ?? new System.Collections.Generic.List<BehaviorData>()).OfType<ReflectorData>().ToArray();
            Assert.NotEmpty(reflectors);
            Assert.All(reflectors, r => Assert.True(r.CrossSection.Min > 0f && r.CrossSection.Max > 0f,
                $"{station.Name} has non-positive ReflectorData CrossSection ({r.CrossSection.Min}..{r.CrossSection.Max})."));
        }
    }
}
