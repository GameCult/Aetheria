using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using GameCult.Caching;
using Newtonsoft.Json.Linq;
using Xunit;

// Compose, ReadPackage and ReadNodeIds: the derived catalog a game would open, and the GLB node ids its anchors bind to.
public sealed class ShipModCatalogTests : IDisposable
{
    private readonly TempDirectory _directory = new TempDirectory();
    private string Shipped => Path.Combine(_directory.Path, "Aetheria.cc");
    private string Derived => Path.Combine(_directory.Path, "Derived", "Aetheria.modded.cc");
    private string Mods => Path.Combine(_directory.Path, "Mods");
    private static readonly string[] FixtureNodes = ShipFixture.Nodes;

    public ShipModCatalogTests()
    {
        Directory.CreateDirectory(Mods);
        using var cache = AetheriaStores.Open(Shipped, catalogWritable: true);
        // A populated catalog must hold the VerseGrammar global.
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Wasp", Shape = ShipAuthoringTests.Fixture().Hull.Shape });
        cache.Upsert(new GearData { Name = "Widget" });
        cache.FlushAsync().Wait();
    }

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void ComposeDerivesACatalogAndLeavesTheShippedOneUntouched()
    {
        WritePackage("mod.skiff");
        Directory.CreateDirectory(Path.Combine(Mods, "notes"));
        var shippedBefore = Hash(Shipped);

        Assert.Equal(1, ShipModCatalog.Compose(Shipped, Derived, Mods).Included.Length);

        Assert.Equal(shippedBefore, Hash(Shipped));
        using var cache = AetheriaStores.Open(Derived);
        Assert.Contains("Wasp", cache.GetAll<HullData>().Select(hull => hull.Name));
        Assert.Contains("Widget", cache.GetAll<GearData>().Select(gear => gear.Name));
        var records = cache.AllStoredDocuments.ToDictionary(record => record.Key.Value, record => record.Document);
        Assert.Equal("Skiff", Assert.IsType<HullData>(records[ShipModCatalog.HullKey("mod.skiff").Value]).Name);
        Assert.Equal("mod.skiff", Assert.IsType<ShipAuthoring>(records[ShipModCatalog.AuthoringKey("mod.skiff").Value]).Id);
        AssertOnlyTheDerivedFile();
    }

    // A maker (by name) the shipped catalog holds, made on first use.
    private CultRecordKey Maker(string name)
    {
        using var cache = AetheriaStores.Open(Shipped, catalogWritable: true);
        var existing = cache.GetAll<Faction>().FirstOrDefault(faction => faction.Name == name);
        var key = existing != null ? cache.RefOf(existing).Key : cache.Upsert(new Faction { Name = name, ShortName = name.Substring(0, 3).ToUpperInvariant() }).Key;
        cache.FlushAsync().Wait();
        return key;
    }

    // A shipped product line a package's product can bin.
    private CultRecordKey ShippedLine(string name, bool notOffered)
    {
        var maker = Maker("Acme");
        using var cache = AetheriaStores.Open(Shipped, catalogWritable: true);
        var hull = cache.Upsert(new HullData { Name = name + " hull", Shape = ShipAuthoringTests.Fixture().Hull.Shape, Price = 10 });
        var line = cache.Upsert(new FactionProductData
        {
            Name = name,
            Design = new CultRecordRef<CraftedItemData>(hull.Key),
            Manufacturer = new CultRecordRef<Faction>(maker),
            NotOffered = notOffered
        });
        cache.FlushAsync().Wait();
        return line.Key;
    }

    // One product of a package: its maker, whether it is itself off the market, and the line it bins, if any.
    private sealed record Sale(string Maker, bool NotOffered = false, CultRecordKey? Bin = null);

    // A priced package selling the given products through the one product writer, with or without schematic lines
    // (`lines` null leaves the record's SchematicLines null).
    private void PricedPackage(string id, bool? lines, params Sale[] sales)
    {
        var makers = sales.Select(sale => Maker(sale.Maker)).ToArray();
        WritePackage(id, id, tweak: ship =>
        {
            ship.Hull.Price = 100;
            if (lines == false) ship.Visual.SchematicLines = new List<ShipPolyline>();
            if (lines == null) ship.Visual.SchematicLines = null;
        });
        using var cache = ShipAuthoringStore.Open(Path.Combine(Mods, id, "ship.cc"), writable: true);
        for (var n = 0; n < sales.Length; n++)
            ShipAuthoringStore.WriteProduct(cache, id, new FactionProductData
            {
                Name = $"{id} product {n}",
                Design = new CultRecordRef<CraftedItemData>(ShipModCatalog.HullKey(id)),
                Manufacturer = new CultRecordRef<Faction>(makers[n]),
                NotOffered = sales[n].NotOffered,
                Bin = sales[n].Bin is { } line ? new ProductBin { Line = new CultRecordRef<FactionProductData>(line), Floor = 1f } : null
            });
        cache.FlushAsync().Wait();
    }

    private static string Excluded(ShipModCatalog.Composition composition, string package) =>
        composition.Excluded.SingleOrDefault(entry => entry.Package == package)?.Reason;

    // An offered hull is drawn by its schematic lines (ShipModVisual.BuildLineMesh builds nothing from none), so one without any
    // is left out of the catalog with its reason; an offered hull with lines and an unoffered stand-in without them both compose.
    [Fact]
    public void ComposeExcludesAnOfferedHullWithoutSchematicLinesAndKeepsTheRest()
    {
        PricedPackage("mod.offeredbare", lines: false, new Sale("Acme"));
        PricedPackage("mod.offeredlined", lines: true, new Sale("Acme"));
        PricedPackage("mod.standin", lines: false, new Sale("Acme", NotOffered: true));

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Equal(new[] { "mod.offeredlined", "mod.standin" }, composition.Included.OrderBy(id => id, StringComparer.Ordinal));
        var excluded = Assert.Single(composition.Excluded);
        Assert.Equal("mod.offeredbare", excluded.Package);
        Assert.Contains("mod.offeredbare", excluded.Reason);
        Assert.Contains("no schematic", excluded.Reason);
    }

    // A hull is offered when any product of it is, and a binned product is offered only if its line is (ruling bin-inherits-line-offered):
    // the verdict is IsOffered's, not a read of the product's own NotOffered.
    [Fact]
    public void OfferedNessComesFromAnyProductAndFromTheBinsLine()
    {
        var offeredLine = ShippedLine("Offered Line", notOffered: false);
        var closedLine = ShippedLine("Closed Line", notOffered: true);
        PricedPackage("mod.binoffered", lines: false, new Sale("Acme", Bin: offeredLine));
        PricedPackage("mod.binclosed", lines: false, new Sale("Acme", Bin: closedLine));
        PricedPackage("mod.oneoftwo", lines: false, new Sale("Acme", NotOffered: true), new Sale("Rival"));

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Contains("no schematic", Excluded(composition, "mod.binoffered"));
        Assert.Null(Excluded(composition, "mod.binclosed"));
        Assert.Contains("no schematic", Excluded(composition, "mod.oneoftwo"));
        Assert.Equal(new[] { "mod.binclosed" }, composition.Included);
    }

    [Fact]
    public void ANullSchematicIsNoSchematicWhenOffered()
    {
        PricedPackage("mod.nulled", lines: null, new Sale("Acme"));
        PricedPackage("mod.nulledstandin", lines: null, new Sale("Acme", NotOffered: true));

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Contains("no schematic", Excluded(composition, "mod.nulled"));
        Assert.Equal(new[] { "mod.nulledstandin" }, composition.Included);
    }

    // A bin's line is a shipped product or one of the package's own, never another package's and never nothing: the catalog read
    // refuses such a bin at boot, so compose leaves the package out and the derived catalog opens.
    [Fact]
    public void ComposeExcludesAPackageWhoseBinNamesNoShippedOrOwnLine()
    {
        var shipped = ShippedLine("Shipped Line", notOffered: false);
        var maker = Maker("Acme");
        PricedPackage("mod.lined", lines: true, new Sale("Acme"));
        PricedPackage("mod.cross", lines: false, new Sale("Rival", Bin: ShipModCatalog.ProductKey("mod.lined", maker)));
        PricedPackage("mod.nothing", lines: true, new Sale("Acme", Bin: new CultRecordKey("product:nowhere")));
        PricedPackage("mod.shippedbin", lines: true, new Sale("Acme", Bin: shipped));
        PricedPackage("mod.ownbin", lines: true, new Sale("Acme"), new Sale("Rival", Bin: ShipModCatalog.ProductKey("mod.ownbin", maker)));

        PricedPackage("mod.binofbin", lines: true, new Sale("Acme", Bin: shipped), new Sale("Rival", Bin: ShipModCatalog.ProductKey("mod.binofbin", maker)));

        var (catalog, excluded) = ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods);

        Assert.Equal(new[] { "mod.binofbin", "mod.cross", "mod.nothing" }, excluded.Select(entry => entry.Package).OrderBy(id => id, StringComparer.Ordinal));
        Assert.All(excluded, entry => Assert.Contains("bins a line", entry.Reason));
        Assert.Equal(Derived, catalog);
        using var cache = AetheriaStores.Open(Derived);
        Assert.Contains("mod.ownbin product 1", cache.GetAll<FactionProductData>().Select(product => product.Name));
        Assert.DoesNotContain("mod.cross product 0", cache.GetAll<FactionProductData>().Select(product => product.Name));
    }

    // A package's station kind is checked per package: a bad one is left out, named with its reason, and the derived catalog
    // still opens. The shipped catalog's own check is unchanged.
    [Fact]
    public void ComposeExcludesPackagesWithBadStationKinds()
    {
        using (var cache = AetheriaStores.Open(Shipped, catalogWritable: true))
        {
            cache.Upsert(new StationKindData { Name = "Hub" });
            cache.FlushAsync().Wait();
        }
        string kindKey;
        using (var cache = AetheriaStores.Open(Shipped)) kindKey = cache.RefOf(cache.GetAll<StationKindData>().Single()).Key.Value;
        var held = new CultRecordRef<StationKindData>(new CultRecordKey(kindKey));
        WritePackage("mod.kindless", "Kindless", tweak: p => p.Hull.HullType = HullType.Station);
        WritePackage("mod.unknown", "Unknown", tweak: p => { p.Hull.HullType = HullType.Station; p.Hull.Kind = new CultRecordRef<StationKindData>(new CultRecordKey("station-kind:nowhere")); });
        WritePackage("mod.shipkind", "ShipKind", tweak: p => p.Hull.Kind = held);
        WritePackage("mod.good", "GoodStation", tweak: p => { p.Hull.HullType = HullType.Station; p.Hull.Kind = held; });

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Equal(new[] { "mod.good" }, composition.Included);
        Assert.Equal(new[] { "mod.kindless", "mod.shipkind", "mod.unknown" }, composition.Excluded.Select(e => e.Package).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Contains("no Kind", composition.Excluded.Single(e => e.Package == "mod.kindless").Reason);
        Assert.Contains("names no station kind", composition.Excluded.Single(e => e.Package == "mod.unknown").Reason);
        Assert.Contains("only a station hull has one", composition.Excluded.Single(e => e.Package == "mod.shipkind").Reason);
        using var derived = AetheriaStores.Open(Derived);
        Assert.Contains("GoodStation", derived.GetAll<HullData>().Select(hull => hull.Name));
        Assert.DoesNotContain("Kindless", derived.GetAll<HullData>().Select(hull => hull.Name));
    }

    // Correction 2 of the S0 map: the derived catalog held each mod hull twice, once as a HullData and once inside the
    // ship's authoring record. The hull is now one record, and the visual holds no hull.
    [Fact]
    public void ComposedCatalogHoldsOneHullPerModShip()
    {
        WritePackage("mod.skiff", hullName: "Skiffhull");
        ShipModCatalog.Compose(Shipped, Derived, Mods);

        using var cache = AetheriaStores.Open(Derived);
        Assert.Equal(1, cache.GetAll<HullData>().Count(hull => hull.Name == "Skiffhull"));
        // The hull's name is stored exactly once in the derived file, so no second copy of the hull hides in another record.
        Assert.Equal(1, Occurrences(File.ReadAllBytes(Derived), Encoding.UTF8.GetBytes("Skiffhull")));
        var visual = cache.GetAll<ShipAuthoring>().Single();
        Assert.Equal("mod.skiff", visual.Id);
    }

    [Fact]
    public void ComposeRefusesAShippedHullThatNamesTwoBodies()
    {
        WritePackage("mod.skiff");
        using (var cache = AetheriaStores.Open(Shipped, catalogWritable: true))
        {
            cache.Upsert(new HullData
            {
                Name = "Chimera",
                Shape = ShipAuthoringTests.Fixture().Hull.Shape,
                Prefab = "Djinni",
                Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey("mod.skiff"))
            });
            cache.FlushAsync().Wait();
        }
        Assert.Contains("Chimera: a hull names one body",
            Assert.Throws<InvalidOperationException>(() => ShipModCatalog.Compose(Shipped, Derived, Mods)).Message);
        Assert.False(File.Exists(Derived));
    }

    [Fact]
    public void ComposeCopiesTheModStoresRecordsUnchangedAndTheHullNamesItsVisualByRef()
    {
        WritePackage("mod.skiff");
        var (modHull, modVisual, _) = ShipAuthoringStore.Read(Path.Combine(Mods, "mod.skiff", "ship.cc"));
        ShipModCatalog.Compose(Shipped, Derived, Mods);

        using var cache = AetheriaStores.Open(Derived);
        var hull = cache.Get<HullData>(ShipModCatalog.HullKey("mod.skiff"));
        var visual = cache.Get<ShipAuthoring>(ShipModCatalog.AuthoringKey("mod.skiff"));
        Assert.Same(visual, cache.Get(hull.Visual));
        var options = GameCult.Caching.MessagePack.CultDocumentMessagePackSerialization.OptionsFor(typeof(ShipAuthoring).Assembly);
        Assert.Equal(MessagePack.MessagePackSerializer.Serialize(modHull, options), MessagePack.MessagePackSerializer.Serialize(hull, options));
        Assert.Equal(MessagePack.MessagePackSerializer.Serialize(modVisual, options), MessagePack.MessagePackSerializer.Serialize(visual, options));
    }

    // The package the Unity smoke (ShipModPreview.Smoke) loads. Set AETHERIA_SHIP_FIXTURE_DIR to have this run leave it
    // there: `-shipModPath $AETHERIA_SHIP_FIXTURE_DIR/mod.skiff/ship.cc`.
    [Fact]
    public void TheFixturePackageIsCompleteAndItsGlbCarriesAScene()
    {
        var directory = ShipFixture.WritePackage(Mods, "mod.skiff");

        var package = ShipModCatalog.ReadPackage(Path.Combine(directory, "ship.cc"));
        Assert.Equal(ShipFixture.Nodes.Length, package.NodeIndices.Count);
        var glb = File.ReadAllBytes(package.ModelPath);
        var json = JObject.Parse(Encoding.UTF8.GetString(glb, 20, (int)BitConverter.ToUInt32(glb, 12)));
        Assert.Equal(0, (int)json["scene"]);
        Assert.Equal(Enumerable.Range(0, ShipFixture.Nodes.Length), json["scenes"][0]["nodes"].Select(node => (int)node));
        Assert.Equal(1, ShipModCatalog.Compose(Shipped, Derived, Mods).Included.Length);

        var export = Environment.GetEnvironmentVariable("AETHERIA_SHIP_FIXTURE_DIR");
        if (string.IsNullOrEmpty(export)) return;
        var target = Path.Combine(export, "mod.skiff");
        Directory.CreateDirectory(target);
        foreach (var name in new[] { "ship.cc", "skiff.glb" }) File.Copy(Path.Combine(directory, name), Path.Combine(target, name), true);
    }

    [Fact]
    public void TheFixtureGlbCarriesARealMeshOnEveryAnchorTheAssemblerReadsOneFrom()
    {
        var package = ShipModCatalog.ReadPackage(Path.Combine(ShipFixture.WritePackage(Mods, "mod.skiff"), "ship.cc"));
        var glb = File.ReadAllBytes(package.ModelPath);
        var jsonLength = (int)BitConverter.ToUInt32(glb, 12);
        var json = JObject.Parse(Encoding.UTF8.GetString(glb, 20, jsonLength));
        var binLength = (int)BitConverter.ToUInt32(glb, 20 + jsonLength);
        Assert.Equal(0x004E4942u, BitConverter.ToUInt32(glb, 24 + jsonLength));
        Assert.Equal(glb.Length, 28 + jsonLength + binLength);
        Assert.Equal((int)json["buffers"][0]["byteLength"], ShipFixture.MeshBytes().Length);
        Assert.True(binLength >= ShipFixture.MeshBytes().Length);

        var roles = new[] { "map-icon", "hull-collider", "thruster-emitter", "radiator-mesh" };
        var needed = package.Visual.Anchors.Where(anchor => roles.Contains(anchor.Role)).ToArray();
        Assert.Contains(needed, anchor => anchor.Role == "thruster-emitter");
        foreach (var anchor in needed)
        {
            var node = json["nodes"][(int)package.NodeIndices[anchor.ModelNodeId]];
            var mesh = json["meshes"][(int)node["mesh"]];
            var accessor = json["accessors"][(int)mesh["primitives"][0]["attributes"]["POSITION"]];
            Assert.True((int)accessor["count"] >= 4, anchor.Id);
        }
        Assert.Contains(package.Visual.Anchors, anchor => anchor.Role == "weapon-muzzle" && anchor.ParentId == "gun");
        Assert.Contains(package.Hull.Hardpoints, hardpoint => hardpoint.Type == HardpointType.Energy && hardpoint.Transform == "gun");
    }

    [Fact]
    public void ComposeCountsEveryPackageAndReplacesAnExistingDerivedCatalog()
    {
        WritePackage("mod.skiff");
        Assert.Equal(1, ShipModCatalog.Compose(Shipped, Derived, Mods).Included.Length);
        WritePackage("mod.barge", hullName: "Barge");

        Assert.Equal(2, ShipModCatalog.Compose(Shipped, Derived, Mods).Included.Length);

        using var cache = AetheriaStores.Open(Derived);
        Assert.Equal(new[] { "Barge", "Skiff", "Wasp" }, cache.GetAll<HullData>().Select(hull => hull.Name).OrderBy(name => name));
        AssertOnlyTheDerivedFile();
    }

    // One bad package never stops the game: it is left out and named, and the rest are composed.
    [Fact]
    public void ABadPackageIsExcludedAndNamedWhileTheGoodOnesCompose()
    {
        WritePackage("mod.good", hullName: "Good");
        WritePackage("mod.nomodel", hullName: "Nomodel", nodes: FixtureNodes.Where(node => node != "shield").ToArray());
        WritePackage("mod.nofile", hullName: "Nofile");
        File.Delete(Path.Combine(Mods, "mod.nofile", "skiff.glb"));
        Directory.CreateDirectory(Path.Combine(Mods, "mod.garbage"));
        File.WriteAllText(Path.Combine(Mods, "mod.garbage", "ship.cc"), "not a ship file");

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Equal(new[] { "mod.good" }, composition.Included);
        Assert.Equal(new[] { "mod.garbage", "mod.nofile", "mod.nomodel" }, composition.Excluded.Select(exclusion => exclusion.Package));
        Assert.Contains("model has no node with aetheria.id=shield", composition.Excluded.Single(e => e.Package == "mod.nomodel").Reason);
        Assert.Contains("must name an existing GLB", composition.Excluded.Single(e => e.Package == "mod.nofile").Reason);
        Assert.Contains("mod.nofile: ", composition.Excluded.Single(e => e.Package == "mod.nofile").ToString());
        using (var cache = AetheriaStores.Open(Derived))
            Assert.Equal(new[] { "Good", "Wasp" }, cache.GetAll<HullData>().Select(hull => hull.Name).OrderBy(name => name));
        AssertOnlyTheDerivedFile();
    }

    // A name collision leaves out every package that claims the name; the verdict does not depend on directory order.
    [Fact]
    public void ACollisionExcludesEveryPackageInvolvedAndNoneOfTheRest()
    {
        WritePackage("mod.a", hullName: "Skiff");
        WritePackage("mod.b", hullName: "Skiff");
        WritePackage("mod.c", hullName: "Skiff");
        WritePackage("mod.d", hullName: "Wasp");
        WritePackage("mod.e", hullName: "Fine");

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Equal(new[] { "mod.e" }, composition.Included);
        Assert.Equal(new[] { "mod.a", "mod.b", "mod.c", "mod.d" }, composition.Excluded.Select(exclusion => exclusion.Package));
        Assert.Equal("hull name 'Skiff' is also claimed by mod.b, mod.c.", composition.Excluded[0].Reason);
        Assert.Equal("hull name 'Skiff' is also claimed by mod.a, mod.c.", composition.Excluded[1].Reason);
        Assert.Equal("hull name 'Wasp' collides with an existing catalog item.", composition.Excluded[3].Reason);
        using var cache = AetheriaStores.Open(Derived);
        Assert.Equal(new[] { "Fine", "Wasp" }, cache.GetAll<HullData>().Select(hull => hull.Name).OrderBy(name => name));
    }

    // A package that fails for two reasons names both.
    [Fact]
    public void APackageThatCollidesTwiceNamesBothReasons()
    {
        WritePackage("mod.a", hullName: "Wasp");
        WritePackage("mod.b", hullName: "Wasp");

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Empty(composition.Included);
        Assert.Equal("hull name 'Wasp' collides with an existing catalog item.; hull name 'Wasp' is also claimed by mod.b.",
            composition.Excluded[0].Reason);
    }

    [Theory]
    [InlineData("mod-hull:mod.skiff", false)]
    [InlineData("mod-ship:mod.skiff", true)]
    public void APackageWhoseKeyAlreadyExistsInTheCatalogIsExcluded(string key, bool authoring)
    {
        WritePackage("mod.skiff");
        WritePackage("mod.other", hullName: "Other");
        using (var cache = AetheriaStores.Open(Shipped, catalogWritable: true))
        {
            if (authoring)
            {
                var stranger = ShipAuthoringTests.Fixture().WithId("stranger").Visual;
                cache.UpsertAsync(typeof(ShipAuthoring), stranger, new CultRecordKey(key)).GetAwaiter().GetResult();
            }
            else
                cache.UpsertAsync(typeof(HullData), new HullData { Name = "Stranger", Shape = ShipAuthoringTests.Fixture().Hull.Shape },
                    new CultRecordKey(key)).GetAwaiter().GetResult();
            cache.FlushAsync().Wait();
        }

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Equal(new[] { "mod.other" }, composition.Included);
        Assert.Contains("a mod key collides", Assert.Single(composition.Excluded).Reason);
        Assert.Equal("mod.skiff", composition.Excluded[0].Package);
    }

    [Theory]
    [InlineData(typeof(HullData))]
    [InlineData(typeof(GearData))]
    public void APackageWithAHullNamedLikeAShippedItemIsExcluded(Type shippedType)
    {
        using (var cache = AetheriaStores.Open(Shipped, catalogWritable: true))
        {
            if (shippedType == typeof(HullData))
                cache.Upsert(new HullData { Name = "Skiff", Shape = ShipAuthoringTests.Fixture().Hull.Shape });
            else
                cache.Upsert(new GearData { Name = "Skiff" });
            cache.FlushAsync().Wait();
        }
        WritePackage("mod.skiff");

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Empty(composition.Included);
        Assert.Equal("hull name 'Skiff' collides with an existing catalog item.", Assert.Single(composition.Excluded).Reason);
    }

    [Fact]
    public void APackageWhoseShipIdAShippedAuthoringRecordAlreadyUsesIsExcluded()
    {
        using (var cache = AetheriaStores.Open(Shipped, catalogWritable: true))
        {
            cache.UpsertAsync(typeof(ShipAuthoring), ShipAuthoringTests.Fixture().Visual, new CultRecordKey("shipped:skiff")).GetAwaiter().GetResult();
            cache.FlushAsync().Wait();
        }
        WritePackage("mod.skiff", hullName: "Different");

        var composition = ShipModCatalog.Compose(Shipped, Derived, Mods);

        Assert.Empty(composition.Included);
        Assert.Equal("ship ID collides with an existing catalog ship authoring record.", Assert.Single(composition.Excluded).Reason);
    }

    // The loader and the LFS rule (GameData/Mods/**/*.glb) agree: only a lowercase .glb is a model.
    [Fact]
    public void AModelWithAnUppercaseExtensionIsRefused()
    {
        WritePackage("mod.skiff", modelAsset: "skiff.GLB");

        var excluded = Assert.Single(ShipModCatalog.Compose(Shipped, Derived, Mods).Excluded);

        Assert.Equal("mod.skiff", excluded.Package);
        Assert.Contains("GLB", excluded.Reason);
    }

    // Bind is the one verdict on whether a mod hull exists: a package whose GLB names a node mesh the importer cannot build
    // (dangling or negative index, no meshes array, non-integer index, no POSITION on any one primitive, non-triangle mode, skinned node, no primitives) never reaches the boot catalog, so Preload has nothing left to refuse on file facts.
    [Fact]
    public void ABootCatalogHoldsNoHullTheImporterCannotBuild()
    {
        WritePackage("mod.good", hullName: "Good");
        var broken = new Dictionary<string, (string From, string To)>
        {
            ["mod.dangling"] = (@"{""name"":""collider"",""mesh"":0", @"{""name"":""collider"",""mesh"":7"),
            ["mod.nopos"] = (@"""attributes"":{""POSITION"":0}", @"""attributes"":{}"),
            ["mod.skinned"] = (@"{""name"":""map"",""mesh"":0", @"{""name"":""map"",""mesh"":0,""skin"":0"),
            ["mod.noprims"] = (@"""primitives"":[{""attributes"":{""POSITION"":0}}]", @"""primitives"":[]"),
            ["mod.onebad"] = (@"""primitives"":[{""attributes"":{""POSITION"":0}}]", @"""primitives"":[{""attributes"":{""POSITION"":0}},{""attributes"":{}}]"),
            ["mod.points"] = (@"""attributes"":{""POSITION"":0}}", @"""attributes"":{""POSITION"":0},""mode"":0}"),
            ["mod.negative"] = (@"""mesh"":0", @"""mesh"":-1"),
            ["mod.nomeshes"] = (@"""meshes"":", @"""other"":"),
            ["mod.fractional"] = (@"""mesh"":0", @"""mesh"":0.0")
        };
        foreach (var (package, (from, to)) in broken)
        {
            WritePackage(package, hullName: package.Substring(4));
            var json = ShipFixture.GlbJson(FixtureNodes);
            Assert.Contains(from, json);
            File.WriteAllBytes(Path.Combine(Mods, package, "skiff.glb"), ShipFixture.Glb(json.Replace(from, to), ShipFixture.MeshBytes()));
        }

        var (catalog, excluded) = ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods);

        Assert.Equal(Derived, catalog);
        Assert.Equal(broken.Keys.OrderBy(name => name, StringComparer.Ordinal), excluded.Select(e => e.Package).OrderBy(name => name, StringComparer.Ordinal));
        Assert.All(excluded, e => Assert.Contains("needs a mesh", e.Reason));
        using var cache = AetheriaStores.Open(catalog);
        var hulls = cache.GetAll<HullData>().Where(hull => hull.Visual.IsSet()).ToArray();
        Assert.Equal(new[] { "Good" }, hulls.Select(hull => hull.Name));
        var keys = cache.AllStoredDocuments.Select(record => record.Key.Value).ToHashSet();
        foreach (var package in broken.Keys)
        {
            Assert.DoesNotContain(ShipModCatalog.HullKey(package).Value, keys);
            Assert.DoesNotContain(ShipModCatalog.AuthoringKey(package).Value, keys);
        }
        // Preload's own two steps over file facts, run headlessly: neither may refuse a hull the catalog holds.
        foreach (var hull in hulls)
        {
            var package = ShipModCatalog.PackageOf(cache, hull, Mods);
            ShipModPlan.Build(package.Hull, package.Visual);
        }
    }

    // The game's boot: a bad package is named and the rest boot; with none left, the shipped catalog boots.
    [Fact]
    public void TheBootCatalogSurvivesBadPackages()
    {
        WritePackage("mod.good", hullName: "Good");
        WritePackage("mod.bad", hullName: "Bad", nodes: FixtureNodes.Where(node => node != "shield").ToArray());

        var (catalog, excluded) = ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods);
        Assert.Equal(Derived, catalog);
        Assert.Equal("mod.bad", Assert.Single(excluded).Package);

        Directory.Delete(Path.Combine(Mods, "mod.good"), true);
        (catalog, excluded) = ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods);
        Assert.Equal(Shipped, catalog);
        Assert.Equal("mod.bad", Assert.Single(excluded).Package);
    }

    public void ComposeRefusesUnsafeInputsAndOutputs()
    {
        WritePackage("mod.skiff");
        Assert.Contains("Shipped catalog is missing", Assert.Throws<FileNotFoundException>(() =>
            ShipModCatalog.Compose(Path.Combine(_directory.Path, "absent.cc"), Derived, Mods)).Message);
        Assert.Contains("Mod root is missing", Assert.Throws<DirectoryNotFoundException>(() =>
            ShipModCatalog.Compose(Shipped, Derived, Path.Combine(_directory.Path, "NoMods"))).Message);
        var before = Hash(Shipped);
        Assert.Contains("cannot replace the shipped catalog", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.Compose(Shipped, Shipped, Mods)).Message);
        Assert.Contains("cannot replace the shipped catalog", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.Compose(Shipped, Shipped.ToUpperInvariant().Replace(_directory.Path.ToUpperInvariant(), _directory.Path), Mods)).Message);
        Assert.Contains("cannot replace a mod source or asset", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.Compose(Shipped, Path.Combine(Mods, "mod.skiff", "out.cc"), Mods)).Message);
        Assert.Equal(before, Hash(Shipped));
        Assert.False(File.Exists(Path.Combine(Mods, "mod.skiff", "out.cc")));
    }

    [Fact]
    public void ReadPackageBindsTheShipToItsDirectoryAndGlb()
    {
        WritePackage("mod.skiff");
        var package = ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"));
        Assert.Equal("mod.skiff", package.Visual.Id);
        Assert.Equal(Path.GetFullPath(Path.Combine(Mods, "mod.skiff", "skiff.glb")), package.ModelPath);
        Assert.Equal(new Dictionary<string, uint> { ["map"] = 0, ["collider"] = 1, ["shield"] = 2, ["tractor"] = 3, ["thruster-port"] = 4, ["gun"] = 5, ["gun-muzzle"] = 6 }, package.NodeIndices);
    }

    [Fact]
    public void ReadPackageRefusesADirectoryNameThatIsNotTheShipId()
    {
        WritePackage("mod.skiff");
        Directory.Move(Path.Combine(Mods, "mod.skiff"), Path.Combine(Mods, "renamed"));
        Assert.Contains("ship ID must match its package directory name", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(Mods, "renamed", "ship.cc"))).Message);
    }

    [Fact]
    public void ReadPackageRefusesAMissingOrWronglyNamedModel()
    {
        WritePackage("mod.skiff");
        File.Delete(Path.Combine(Mods, "mod.skiff", "skiff.glb"));
        Assert.Contains("must name an existing GLB inside its package", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"))).Message);

        Directory.Delete(Path.Combine(Mods, "mod.skiff"), true);
        WritePackage("mod.skiff", modelAsset: "skiff.bin");
        Assert.Contains("must name an existing GLB inside its package", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"))).Message);
    }

    [Fact]
    public void ReadPackageAppliesTheCatalogsItemValidationToTheHull()
    {
        WritePackage("mod.skiff", tweak: ship => ship.Hull.MinimumTemperature = ship.Hull.MaximumTemperature);
        Assert.Contains("zero-span range", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"))).Message);
    }

    [Fact]
    public void ReadPackageRefusesAnAnchorWhoseNodeIsNotInTheModel()
    {
        WritePackage("mod.skiff", nodes: FixtureNodes.Where(node => node != "thruster-port").ToArray());
        Assert.Contains("model has no node with aetheria.id=thruster-port for anchor thruster.port", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"))).Message);
    }

    // Ruling thrusters-radiators-are-meshes: a thruster's mesh is its emission surface and a radiator's is what glows, so
    // either on an empty node is refused before compose, as are the map icon and hull collider Assemble reads a mesh from,
    // and a shield whose node does not carry three positive radii; a weapon mount (and shield, tractor) may be an empty.
    [Fact]
    public void AMeshRoleAnchorOnAnEmptyNodeIsRefused()
    {
        var withoutThrusterMesh = ShipFixture.MeshNodes.Where(node => node != "thruster-port").ToArray();
        WritePackage("mod.skiff", meshNodes: withoutThrusterMesh);
        Assert.Contains("thruster-emitter anchor thruster.port needs a mesh, but model node thruster-port has none", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"))).Message);

        Directory.Delete(Path.Combine(Mods, "mod.skiff"), true);
        void AsRadiator(ShipParts ship)
        {
            ship.Hull.Hardpoints.Single(hardpoint => hardpoint.Transform == "thruster.port").Type = HardpointType.Radiator;
            ship.Visual.Anchors.Single(anchor => anchor.Id == "thruster.port").Role = "radiator-mesh";
        }
        WritePackage("mod.skiff", tweak: AsRadiator, meshNodes: withoutThrusterMesh);
        Assert.Contains("radiator-mesh anchor thruster.port needs a mesh", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"))).Message);

        foreach (var (dropped, message) in new[] { ("map", "map-icon anchor map needs a mesh"), ("collider", "hull-collider anchor collider needs a mesh") })
        {
            Directory.Delete(Path.Combine(Mods, "mod.skiff"), true);
            WritePackage("mod.skiff", meshNodes: ShipFixture.MeshNodes.Where(node => node != dropped).ToArray());
            Assert.Contains(message, Assert.Throws<InvalidOperationException>(() =>
                ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"))).Message);
        }
        foreach (var shieldNode in new[] { @"{""name"":""shield"",""scale"":[1,0,1]", @"{""name"":""shield"",""scale"":[1,1,-1]", @"{""name"":""shield"",""matrix"":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1]" })
        {
            Directory.Delete(Path.Combine(Mods, "mod.skiff"), true);
            WritePackage("mod.skiff");
            var glb = Path.Combine(Mods, "mod.skiff", "skiff.glb");
            var json = ShipFixture.GlbJson(FixtureNodes).Replace(@"{""name"":""shield""", shieldNode);
            File.WriteAllBytes(glb, ShipFixture.Glb(json, ShipFixture.MeshBytes()));
            Assert.Contains("shield anchor shield needs three positive scale radii", Assert.Throws<InvalidOperationException>(() =>
                ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc"))).Message);
        }

        // The same radiator on a mesh node, and the weapon mount, shield and tractor on empty nodes, are accepted.
        Directory.Delete(Path.Combine(Mods, "mod.skiff"), true);
        WritePackage("mod.skiff", tweak: AsRadiator);
        var nodes = ShipModCatalog.ReadNodeIds(Path.Combine(Mods, "mod.skiff", "skiff.glb"));
        Assert.False(nodes["gun"].HasMesh || nodes["shield"].HasMesh || nodes["tractor"].HasMesh);
        Assert.Equal("mod.skiff", ShipModCatalog.ReadPackage(Path.Combine(Mods, "mod.skiff", "ship.cc")).Visual.Id);
    }

    // AetherDb's validate judges the GLB once it exists, so Blender's Package sees what Compose would refuse.
    [Fact]
    public void ValidateCommandReadsTheGlbWhenPresent()
    {
        WritePackage("mod.skiff", nodes: FixtureNodes.Where(node => node != "thruster-port").ToArray());
        var path = Path.Combine(Mods, "mod.skiff", "ship.cc");
        var (code, output, error) = Run("validate", path);
        Assert.Equal(1, code);
        Assert.Contains("model has no node with aetheria.id=thruster-port for anchor thruster.port", error);

        File.Delete(Path.Combine(Mods, "mod.skiff", "skiff.glb"));
        (code, output, error) = Run("validate", path);
        Assert.Equal(0, code);
        Assert.Contains("records only", output);

        WritePackage("mod.good");
        (code, output, _) = Run("validate", Path.Combine(Mods, "mod.good", "ship.cc"));
        Assert.Equal(0, code);
        Assert.Contains("records and model", output);
    }

    [Theory]
    [InlineData("con"), InlineData("nul.x"), InlineData("abc.")]
    public void CreateRefusesABadIdBeforeTouchingTheDisk(string id)
    {
        var target = Path.Combine(_directory.Path, "GameData", "Mods", id, "ship.cc");
        // The display name is itself a valid ship ID, so a rule applied to it instead of the ID would not refuse.
        var (code, output, error) = Run("create", target, id, "probe", "--like", "Djinni");
        Assert.Equal(1, code);
        Assert.Contains("Ship ID", error);
        Assert.False(Directory.Exists(Path.Combine(_directory.Path, "GameData")));
    }

    [Fact]
    public void CreateJudgesTheIdAndTakesAnyDisplayName()
    {
        var target = Path.Combine(_directory.Path, "GameData", "Mods", "probe.a", "ship.cc");
        var (code, output, error) = Run("create", target, "probe.a", "Probe A");
        Assert.Equal(0, code);
        Assert.True(File.Exists(target), error);
    }

    // A station package: create --like Zenith makes a Station and never copies Zenith's kind; kind is the one writer of it, judged
    // by the one kind rule against the shipped catalog; a refusal leaves the file byte-identical.
    [Fact]
    public void AStationPackageGetsItsKindOnlyFromTheKindCommand()
    {
        var target = Path.Combine(_directory.Path, "GameData", "Mods", "probe.depot", "ship.cc");
        Assert.Equal(0, Run("create", target, "probe.depot", "Probe Depot", "--like", "Zenith").Code);
        var (hull, _, _) = ShipAuthoringStore.Load(target);
        Assert.Equal(HullType.Station, hull.HullType);
        Assert.False(hull.Kind.IsSet());

        var before = File.ReadAllBytes(target);
        var (code, _, error) = Run("kind", target, "no-such-kind");
        Assert.Equal(1, code);
        Assert.Contains("names no station kind", error);
        Assert.Equal(before, File.ReadAllBytes(target));

        (code, _, error) = Run("kind", target, "depot");
        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Equal("station-kind:depot", ShipAuthoringStore.Load(target).Hull.Kind.Key.Value);

        // A station made like Zenith carries no roles; its product still takes none.
        (code, _, error) = Run("product", target, "Zhestokost", "--name", "Probe Depot");
        Assert.Equal((0, ""), (code, error));
        Assert.Empty(ShipAuthoringStore.Load(target).Products.Single().Roles);
    }

    // validate judges a finished station package's kind with the rule Compose applies, before compose does.
    [Fact]
    public void ValidateRefusesAKindlessStationAndAcceptsOneThatNamesAShippedKind()
    {
        WritePackage("mod.station", tweak: parts => parts.Hull.HullType = HullType.Station);
        var path = Path.Combine(Mods, "mod.station", "ship.cc");
        var (code, _, error) = Run("validate", path);
        Assert.Equal(1, code);
        Assert.Contains("has no Kind", error);
        Assert.Equal(0, Run("kind", path, "depot").Code);
        Assert.Equal(0, Run("validate", path).Code);
    }

    [Fact]
    public void TheKindCommandRefusesAShipHullAndLeavesTheFileUntouched()
    {
        var target = Path.Combine(_directory.Path, "GameData", "Mods", "probe.ship", "ship.cc");
        Assert.Equal(0, Run("create", target, "probe.ship", "Probe Ship", "--like", "Djinni").Code);
        var before = File.ReadAllBytes(target);
        var (code, _, error) = Run("kind", target, "depot");
        Assert.Equal(1, code);
        Assert.Contains("only a station hull has one", error);
        Assert.Equal(before, File.ReadAllBytes(target));
    }

    // starter: a complete package from nothing but a hull to take stats from. The package must pass the reader the game boots
    // with (GLB node ids and mesh roles included) and plan a rig, and a second run must not touch the first package.
    [Fact]
    public void StarterWritesAPackageTheGameLoadsAndPlansARigFrom()
    {
        var like = new HullData { Name = "Like", HullType = HullType.Ship, Mass = 1234, Behaviors = { new VelocityLimitData() } };
        var mods = Path.Combine(_directory.Path, "GameData", "Mods");
        var path = ShipStarterCommand.Write(mods, "probe.starter", "Probe Starter", like);

        var package = ShipModCatalog.ReadPackage(path);
        Assert.Equal(("Probe Starter", 1234f), (package.Hull.Name, package.Hull.Mass));
        var plan = ShipModPlan.Build(package.Hull, package.Visual);
        Assert.Equal(2, plan.Thrusters.Length);
        Assert.Single(plan.Radiators);
        Assert.Equal(new[] { 1, 1 }, plan.Weapons.Select(weapon => weapon.Muzzles.Length));
        Assert.Equal(package.Hull.Shape.Width * package.Hull.Shape.Height, package.Hull.Shape.Cells.Cast<bool>().Count(cell => cell));

        var before = File.ReadAllBytes(path);
        Assert.Throws<InvalidOperationException>(() => ShipStarterCommand.Write(mods, "probe.starter", "Other", like));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void CentreCommandPrintsShapeCenterOfMass()
    {
        // An L: its centre of mass (1.2, 0.2) is not the bounds centre (1.5, 0.5).
        var shape = new Shape(4, 2);
        foreach (var (x, y) in new[] { (0, 0), (1, 0), (2, 0), (3, 0), (0, 1) }) shape.Cells[x, y] = true;
        var target = Path.Combine(_directory.Path, "GameData", "Mods", "probe.l", "ship.cc");
        Assert.Equal(0, Run("create", target, "probe.l", "Probe L").Code);
        var (hull, ship, _) = ShipAuthoringStore.Load(target);
        hull.Shape = shape;
        using (var cache = ShipAuthoringStore.Open(target, writable: true))
        {
            ShipAuthoringStore.Write(cache, hull, ship);
            cache.FlushAsync().Wait();
        }
        var (code, output, error) = Run("centre", target);
        Assert.Equal(0, code);
        Assert.Equal("1.2 0.2", output.Trim());
        Assert.Equal("", error);
    }

    private static (int Code, string Output, string Error) Run(params string[] args)
    {
        var code = ConsoleProbe.Capture(() => ShipAuthoringCommands.Run(args), out var output, out var error);
        return (code, output, error);
    }

    [Fact]
    public void NodeIdsMapToTheirGlbNodeIndexSkippingNodesWithoutOne()
    {
        var path = Write("nodes.glb", ShipFixture.Glb(@"{""asset"":{""version"":""2.0""},""nodes"":[
            {""name"":""plain""},{""extras"":{""aetheria.id"":""a""}},{""extras"":{}},{""extras"":{""aetheria.id"":""""}},{""mesh"":0,""extras"":{""aetheria.id"":""b""}},{""mesh"":7,""extras"":{""aetheria.id"":""c""}}],
            ""meshes"":[{""primitives"":[{""attributes"":{""POSITION"":0}}]}]}"));
        Assert.Equal(new Dictionary<string, (uint, bool, int, bool)> { ["a"] = (1, false, -1, true), ["b"] = (4, true, -1, true), ["c"] = (5, false, -1, true) }, ShipModCatalog.ReadNodeIds(path));
    }

    [Fact]
    public void PositiveScaleReadsAnAbsentScaleAsPositiveAndANegativeComponentOrAMatrixAsNot()
    {
        var path = Write("scales.glb", ShipFixture.Glb(@"{""asset"":{""version"":""2.0""},""nodes"":[
            {""extras"":{""aetheria.id"":""none""}},{""scale"":[2,3,4],""extras"":{""aetheria.id"":""pos""}},{""scale"":[1,-1,1],""extras"":{""aetheria.id"":""neg""}},
            {""scale"":[1,1,0],""extras"":{""aetheria.id"":""zero""}},{""matrix"":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],""extras"":{""aetheria.id"":""matrix""}}]}"));
        var nodes = ShipModCatalog.ReadNodeIds(path);
        Assert.Equal(new[] { "none", "pos" }, nodes.Where(node => node.Value.PositiveScale).Select(node => node.Key).OrderBy(key => key));
        Assert.Equal(new[] { "matrix", "neg", "zero" }, nodes.Where(node => !node.Value.PositiveScale).Select(node => node.Key).OrderBy(key => key));
    }

    [Fact]
    public void AGlbWithoutNodesHasNoIds() =>
        Assert.Empty(ShipModCatalog.ReadNodeIds(Write("empty.glb", ShipFixture.Glb(@"{""asset"":{""version"":""2.0""}}"))));

    [Fact]
    public void ADuplicateNodeIdIsRefused() =>
        Assert.Contains("duplicate GLB node aetheria.id=a", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadNodeIds(Write("dup.glb", ShipFixture.Glb(@"{""nodes"":[{""extras"":{""aetheria.id"":""a""}},{""extras"":{""aetheria.id"":""a""}}]}")))).Message);

    [Fact]
    public void GlbValidationRefusesCompressionBoundsNaNAndZeroTriangleMeshesEvenWithoutParts()
    {
        var like = new HullData { Name = "Like", HullType = HullType.Ship, Mass = 1000, Behaviors = { new VelocityLimitData() } };
        var starterMods = Path.Combine(_directory.Path, "ModsVal");
        var validPath = ShipStarterCommand.Write(starterMods, "mod.valbase", "Val Base", like);
        var validDir = Path.GetDirectoryName(validPath);
        var validGlb = File.ReadAllBytes(Path.Combine(validDir, "ship.glb"));

        // Helper: clone valid starter package and mutate its ship.glb JSON+BIN.
        string CloneAndMutate(string id, Func<Newtonsoft.Json.Linq.JObject, byte[], (Newtonsoft.Json.Linq.JObject, byte[])> mutate)
        {
            var dir = Path.Combine(starterMods, id);
            var cc = ShipStarterCommand.Write(starterMods, id, "Mut " + id, like);
            var glbPath = Path.Combine(dir, "ship.glb");
            var bytes = File.ReadAllBytes(glbPath);
            var jsonLen = (int)BitConverter.ToUInt32(bytes, 12);
            var json = Newtonsoft.Json.Linq.JObject.Parse(Encoding.UTF8.GetString(bytes, 20, jsonLen));
            var at = 20 + jsonLen;
            var binLen = (int)BitConverter.ToUInt32(bytes, at);
            var bin = bytes.Skip(at + 8).Take(binLen).ToArray();
            var (newJson, newBin) = mutate(json, bin);
            var jsonBytes = Encoding.UTF8.GetBytes(newJson.ToString(Newtonsoft.Json.Formatting.None));
            var padJson = new byte[(jsonBytes.Length + 3) / 4 * 4];
            Array.Fill(padJson, (byte)' ');
            jsonBytes.CopyTo(padJson, 0);
            var padBin = new byte[(newBin.Length + 3) / 4 * 4];
            newBin.CopyTo(padBin, 0);
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(0x46546C67u);
            bw.Write(2u);
            bw.Write((uint)(28 + padJson.Length + padBin.Length));
            bw.Write((uint)padJson.Length);
            bw.Write(0x4E4F534Au);
            bw.Write(padJson);
            bw.Write((uint)padBin.Length);
            bw.Write(0x004E4942u);
            bw.Write(padBin);
            File.WriteAllBytes(glbPath, ms.ToArray());
            return cc;
        }

        // 1. KHR_draco_mesh_compression refused:
        var draco = CloneAndMutate("mod.valdraco", (j, b) =>
        {
            j["meshes"][0]["primitives"][0]["extensions"] = new Newtonsoft.Json.Linq.JObject { ["KHR_draco_mesh_compression"] = new Newtonsoft.Json.Linq.JObject() };
            return (j, b);
        });
        Assert.Contains("KHR_draco_mesh_compression", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(draco)).Message);

        // 2. EXT_meshopt_compression refused:
        var meshopt = CloneAndMutate("mod.valmeshopt", (j, b) =>
        {
            j["bufferViews"][0]["extensions"] = new Newtonsoft.Json.Linq.JObject { ["EXT_meshopt_compression"] = new Newtonsoft.Json.Linq.JObject() };
            return (j, b);
        });
        Assert.Contains("EXT_meshopt_compression", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(meshopt)).Message);

        // 3. Out-of-bounds BIN/accessor refused:
        var oobBin = CloneAndMutate("mod.valoobbin", (j, b) =>
        {
            j["accessors"][0]["count"] = 999999;
            return (j, b);
        });
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(oobBin));

        // 4. Out-of-range vertex index refused:
        var oobIdx = CloneAndMutate("mod.valoobidx", (j, b) =>
        {
            var idxAcc = (int)j["meshes"][0]["primitives"][0]["indices"];
            var bv = (int)j["accessors"][idxAcc]["bufferView"];
            var off = (int)(j["bufferViews"][bv]["byteOffset"] ?? 0) + (int)(j["accessors"][idxAcc]["byteOffset"] ?? 0);
            BitConverter.GetBytes((ushort)9999).CopyTo(b, off);
            return (j, b);
        });
        Assert.Contains("out-of-range vertex index", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(oobIdx)).Message);

        // 5. NaN vertex refused:
        var nanVert = CloneAndMutate("mod.valnan", (j, b) =>
        {
            var posAcc = (int)j["meshes"][0]["primitives"][0]["attributes"]["POSITION"];
            var bv = (int)j["accessors"][posAcc]["bufferView"];
            var off = (int)(j["bufferViews"][bv]["byteOffset"] ?? 0) + (int)(j["accessors"][posAcc]["byteOffset"] ?? 0);
            BitConverter.GetBytes(float.NaN).CopyTo(b, off);
            return (j, b);
        });
        Assert.Contains("non-finite", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(nanVert)).Message);

        // 6. All-degenerate (0-triangle area) mesh refused even when Parts.Count == 0:
        var degen = CloneAndMutate("mod.valdegen", (j, b) =>
        {
            var posAcc = (int)j["meshes"][0]["primitives"][0]["attributes"]["POSITION"];
            var bv = (int)j["accessors"][posAcc]["bufferView"];
            var off = (int)(j["bufferViews"][bv]["byteOffset"] ?? 0);
            var len = (int)j["bufferViews"][bv]["byteLength"];
            Array.Clear(b, off, len);
            return (j, b);
        });
        Assert.Contains("no non-degenerate triangles", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(degen)).Message);

        // 7. ship-authoring starter --articulated writes a valid articulated package with SchematicBoxNodeIndices:
        var artPath = ShipStarterCommand.Write(starterMods, "mod.valart", "Val Art", like, articulated: true);
        var artPkg = ShipModCatalog.ReadPackage(artPath);
        Assert.Single(artPkg.Hull.Parts);
        Assert.Single(artPkg.Visual.Joints);
        Assert.Single(artPkg.SchematicBoxNodeIndices);
        Assert.True(artPkg.Hull.Parts[0].IsTwoSided);
    }

    [Fact]
    public void AMalformedGlbHeaderIsRefused()
    {
        var good = ShipFixture.Glb(@"{""nodes"":[]}");
        void Refuse(string name, byte[] bytes, string message) =>
            Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadNodeIds(Write(name, bytes))).Message);

        Refuse("short.glb", With(good.Take(19).ToArray(), 8, 19), "invalid GLB 2 header");
        Refuse("magic.glb", With(good, 0, 0x46546C68), "invalid GLB 2 header");
        Refuse("version.glb", With(good, 4, 1), "invalid GLB 2 header");
        Refuse("longer.glb", With(good, 8, (uint)good.Length + 1), "invalid GLB 2 header");
        Refuse("shorter.glb", With(good, 8, (uint)good.Length - 4), "invalid GLB 2 header");
        Refuse("chunktype.glb", With(good, 16, 0x004E4942), "missing GLB JSON chunk");
        Refuse("chunklength.glb", With(good, 12, (uint)good.Length), "missing GLB JSON chunk");
    }

    [Fact]
    public void AGlbWhoseJsonChunkFillsTheFileIsAccepted()
    {
        var json = Encoding.UTF8.GetBytes(@"{""nodes"":[{""extras"":{""aetheria.id"":""a""}}]}   ");
        var bytes = new byte[20 + json.Length];
        BitConverter.GetBytes(0x46546C67u).CopyTo(bytes, 0);
        BitConverter.GetBytes(2u).CopyTo(bytes, 4);
        BitConverter.GetBytes((uint)bytes.Length).CopyTo(bytes, 8);
        BitConverter.GetBytes((uint)json.Length).CopyTo(bytes, 12);
        BitConverter.GetBytes(0x4E4F534Au).CopyTo(bytes, 16);
        json.CopyTo(bytes, 20);
        Assert.Equal(new Dictionary<string, uint> { ["a"] = 0 }, Indices(ShipModCatalog.ReadNodeIds(Write("full.glb", bytes))));
    }

    // A run store references a mod hull by its key, so the same packages must derive the same records on every launch,
    // whatever order the directories were created in.
    [Fact]
    public void ComposeAtBootIsDeterministic()
    {
        var ids = new[] { "mod.a", "mod.b", "mod.c", "mod.d", "mod.e", "mod.f" };
        foreach (var id in ids.Reverse()) WritePackage(id, hullName: "Hull " + id);
        var firstMods = Mods;
        var secondMods = Path.Combine(_directory.Path, "Mods2");
        foreach (var id in ids) ShipFixture.WritePackage(secondMods, id, "Hull " + id);
        var second = Path.Combine(_directory.Path, "Derived2", "Aetheria.modded.cc");

        ShipModCatalog.Compose(Shipped, Derived, firstMods);
        ShipModCatalog.Compose(Shipped, second, secondMods);
        ShipModCatalog.Compose(Shipped, Path.Combine(_directory.Path, "Derived3", "Aetheria.modded.cc"), firstMods);

        // Two packages written separately carry separately minted ids: same content, ids blank.
        Assert.Equal(Records(Derived, blindMods: true), Records(second, blindMods: true));
        Assert.Equal(Records(Derived), Records(Path.Combine(_directory.Path, "Derived3", "Aetheria.modded.cc")));
        Assert.Contains(ShipModCatalog.HullKey("mod.c").Value, Records(Derived).Keys);
    }

    private string RemovedMods => Path.Combine(_directory.Path, "RemovedMods");

    [Fact]
    public void RemovePackageMovesItAsideAndTheNextBootDoesNotLoadIt()
    {
        WritePackage("mod.skiff");
        var before = (Ship: Hash(Path.Combine(Mods, "mod.skiff", "ship.cc")), Glb: Hash(Path.Combine(Mods, "mod.skiff", "skiff.glb")));
        Assert.Equal(Derived, ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods).Catalog);

        var destination = ShipModCatalog.RemovePackage(Mods, "mod.skiff");

        Assert.Equal(Path.Combine(RemovedMods, "mod.skiff"), destination);
        Assert.False(Directory.Exists(Path.Combine(Mods, "mod.skiff")));
        Assert.Equal(before, (Hash(Path.Combine(destination, "ship.cc")), Hash(Path.Combine(destination, "skiff.glb"))));
        Assert.Equal(Shipped, ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods).Catalog);
    }

    [Fact]
    public void RemovingAPackageTwiceKeepsBothCopies()
    {
        WritePackage("mod.skiff");
        ShipModCatalog.RemovePackage(Mods, "mod.skiff");
        File.WriteAllText(Path.Combine(RemovedMods, "mod.skiff", "marker.txt"), "first");
        WritePackage("mod.skiff");
        var second = ShipModCatalog.RemovePackage(Mods, "mod.skiff");

        Assert.Equal(Path.Combine(RemovedMods, "mod.skiff (2)"), second);
        Assert.Equal("first", File.ReadAllText(Path.Combine(RemovedMods, "mod.skiff", "marker.txt")));
        Assert.False(File.Exists(Path.Combine(second, "marker.txt")));
    }

    // Hostile ids: the ones a filesystem rewrites or resolves elsewhere. A directory is created for each where the platform
    // allows it, so a refusal that merely finds nothing is not enough. Nothing outside the intended package may move.
    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData(".. ")]
    [InlineData("a.")]
    [InlineData("a ")]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("NUL")]
    [InlineData("a:b")]
    [InlineData("(all mods)")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("../Mods")]
    [InlineData("../Mods2")]
    [InlineData("missing")]
    public void RemovePackageRefusesWhatIsNotAPackageDirectory(string name)
    {
        WritePackage("mod.skiff");
        File.WriteAllText(Path.Combine(_directory.Path, "outside.txt"), "x");
        Directory.CreateDirectory(Path.Combine(_directory.Path, "Mods2"));
        if (name != "missing") try { Directory.CreateDirectory(Path.Combine(Mods, name)); } catch (Exception) { }
        var before = Directory.GetDirectories(Mods).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        Assert.ThrowsAny<Exception>(() => ShipModCatalog.RemovePackage(Mods, name));

        Assert.True(Directory.Exists(Mods));
        Assert.True(Directory.Exists(Path.Combine(Mods, "mod.skiff")));
        Assert.True(Directory.Exists(Path.Combine(_directory.Path, "Mods2")));
        Assert.True(File.Exists(Path.Combine(_directory.Path, "outside.txt")));
        Assert.False(Directory.Exists(RemovedMods));
        Assert.Equal(before, Directory.GetDirectories(Mods).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void RemovePackageRefusesAnAbsolutePathAndAnInPackageLinkOutsideMods()
    {
        WritePackage("mod.skiff");
        var outside = Path.Combine(_directory.Path, "Outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "x");
        Assert.ThrowsAny<Exception>(() => ShipModCatalog.RemovePackage(Mods, outside));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));

        var linked = true;
        try { Directory.CreateSymbolicLink(Path.Combine(Mods, "link"), outside); } catch (Exception) { linked = false; }
        if (linked)
        {
            Assert.ThrowsAny<Exception>(() => ShipModCatalog.RemovePackage(Mods, "link"));
            Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
            Assert.True(Directory.Exists(Path.Combine(Mods, "link")));
        }
        Assert.False(Directory.Exists(RemovedMods));
        Assert.True(Directory.Exists(Path.Combine(Mods, "mod.skiff")));
    }

    [Fact]
    public void TheBootCatalogIsTheShippedOneUntilAModIsInstalled()
    {
        Assert.Equal(Shipped, ShipModCatalog.ResolveCatalog(Shipped, Derived, Path.Combine(_directory.Path, "absent")).Catalog);
        Directory.CreateDirectory(Path.Combine(Mods, "notes"));
        Assert.Equal(Shipped, ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods).Catalog);
        Assert.False(File.Exists(Derived));

        WritePackage("mod.skiff");
        Assert.Equal(Derived, ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods).Catalog);
        using (var cache = AetheriaStores.Open(Derived))
            Assert.Contains("Skiff", cache.GetAll<HullData>().Select(hull => hull.Name));

        // Recomposed on every call: a mod removed since the last boot is gone from the file the game opens next.
        Directory.Delete(Path.Combine(Mods, "mod.skiff"), true);
        Assert.Equal(Shipped, ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods).Catalog);
        WritePackage("mod.barge", hullName: "Barge");
        Assert.Equal(Derived, ShipModCatalog.ResolveCatalog(Shipped, Derived, Mods).Catalog);
        using (var cache = AetheriaStores.Open(Derived))
            Assert.Equal(new[] { "Barge", "Wasp" }, cache.GetAll<HullData>().Select(hull => hull.Name).OrderBy(name => name));
    }

    // A failure of the composition itself is a mod problem too: the game boots on the shipped catalog and names it.
    [Fact]
    public void TheBootCatalogSurvivesAComposeThatFails()
    {
        WritePackage("mod.skiff");
        var blocker = Path.Combine(_directory.Path, "blocker");
        File.WriteAllText(blocker, "a file where the derived catalog's directory should be");

        var (catalog, excluded) = ShipModCatalog.ResolveCatalog(Shipped, Path.Combine(blocker, "Aetheria.modded.cc"), Mods);

        Assert.Equal(Shipped, catalog);
        var exclusion = Assert.Single(excluded);
        Assert.Equal("(all mods)", exclusion.Package);
        Assert.False(string.IsNullOrWhiteSpace(exclusion.Reason));
        // An invalid output (the shipped catalog itself) is refused the same way, with its reason.
        (catalog, excluded) = ShipModCatalog.ResolveCatalog(Shipped, Shipped, Mods);
        Assert.Equal(Shipped, catalog);
        Assert.Contains("cannot replace the shipped catalog", Assert.Single(excluded).Reason);
    }

    // Gameplay reads a mod ship's records from the derived catalog; the package directory supplies only the GLB.
    [Fact]
    public void PackageOfTakesItsRecordsFromTheCatalogAndOnlyTheGlbFromTheMod()
    {
        WritePackage("mod.skiff");
        ShipModCatalog.Compose(Shipped, Derived, Mods);
        File.Delete(Path.Combine(Mods, "mod.skiff", "ship.cc"));

        using var cache = AetheriaStores.Open(Derived);
        var hull = cache.GetAll<HullData>().Single(candidate => candidate.Name == "Skiff");
        var package = ShipModCatalog.PackageOf(cache, hull, Mods);

        Assert.Same(hull, package.Hull);
        Assert.Same(cache.Get(hull.Visual), package.Visual);
        Assert.Equal(Path.Combine(Mods, "mod.skiff", "skiff.glb"), package.ModelPath);
        Assert.Equal(ShipFixture.Nodes.Length, package.NodeIndices.Count);

        // The shared validator judges the catalog's records too, not only a ship.cc.
        hull.Prefab = "Djinni";
        Assert.Contains("names both a Unity prefab and a visual record", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.PackageOf(cache, hull, Mods)).Message);
        hull.Prefab = null;

        // A hull whose visual the catalog does not hold, and a mod whose GLB is gone, are refused.
        Assert.Contains("holds no visual record", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.PackageOf(cache, new HullData { Name = "Ghost" }, Mods)).Message);
        File.Delete(package.ModelPath);
        Assert.Contains("model asset must name an existing GLB", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.PackageOf(cache, hull, Mods)).Message);
    }

    [Fact]
    public void ReadNodeIdsRefusesNonIntegerChildrenTokenWithInvalidOperationException()
    {
        var path = Write("bad-children.glb", ShipFixture.Glb(
            "{\"asset\":{\"version\":\"2.0\"},\"nodes\":[{\"children\":[\"bad\"]},{}]}"));
        var ex = Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadNodeIds(path));
        Assert.Contains("children[0] must be an integer", ex.Message);
    }

    // Every stored record's key, schema and payload bytes. StoredAt is a write timestamp, not record content. The shipped
    // catalog holds no element ids, so each open mints new random ones for the records Compose copies from it; those are
    // always compared with ids blank. A mod package's records carry the ids its ship.cc persisted and are compared as stored,
    // unless the two sides are packages written separately (blindMods), where each write minted its own.
    private static Dictionary<string, string> Records(string path, bool blindMods = false) =>
        GameCult.Caching.MessagePack.CultDocumentMessagePackSerialization.DeserializeSnapshot(File.ReadAllBytes(path)).Records
            .ToDictionary(record => record.Key, record => record.SchemaId + ":" + Convert.ToHexString(
                !blindMods && ShipModCatalog.IsModKey(new CultRecordKey(record.Key)) ? record.Payload
                    : ElementIdBlind.Payload(TestCatalog.Registry(), record.SchemaId, record.Payload)));

    private void AssertOnlyTheDerivedFile()
    {
        var names = Directory.GetFileSystemEntries(Path.GetDirectoryName(Derived)).Select(entry => Path.GetFileName(entry)).ToArray();
        Assert.True(names.Length == 1 && names[0] == "Aetheria.modded.cc", string.Join(" | ", names));
    }

    private static byte[] With(byte[] bytes, int offset, uint value)
    {
        var copy = (byte[])bytes.Clone();
        BitConverter.GetBytes(value).CopyTo(copy, offset);
        return copy;
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_directory.Path, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private void WritePackage(string id, string hullName = "Skiff", string[] nodes = null, string modelAsset = "skiff.glb",
        Action<ShipParts> tweak = null, string[] meshNodes = null) => ShipFixture.WritePackage(Mods, id, hullName, nodes, modelAsset, tweak, meshNodes);

    private static Dictionary<string, uint> Indices(Dictionary<string, (uint Index, bool HasMesh, int Parent, bool PositiveScale)> nodes) =>
        nodes.ToDictionary(node => node.Key, node => node.Value.Index);

    private static int Occurrences(byte[] haystack, byte[] needle)
    {
        var count = 0;
        for (var start = 0; start <= haystack.Length - needle.Length; start++)
            if (haystack.AsSpan(start, needle.Length).SequenceEqual(needle)) count++;
        return count;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
