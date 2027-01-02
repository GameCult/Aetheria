/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Njordr;
using GameCult.Valhalla;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using Random = CultMath.Random;

public sealed class SaltyModdingWave1Tests
{
    private static string RepoRoot => TestCatalog.FindRepoRoot();

    // =========================================================================
    // P0 #1: AuthoredSettings culture-invariant parsing + loud parse failures
    // =========================================================================

    [Fact]
    public void AuthoredSettings_ParsesInvariantlyUnderDeDECulture()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            var deDe = CultureInfo.GetCultureInfo("de-DE");
            CultureInfo.CurrentCulture = deDe;
            CultureInfo.CurrentUICulture = deDe;

            var fromAsset = SettingsImportCommand.ReadFromAuthoredAsset(RepoRoot, out var unplaced);
            Assert.Empty(unplaced);

            Assert.Equal("Longinus", fromAsset.StartingHullName);
            Assert.Equal(0.9f, fromAsset.ZoneSettings.ZoneBoundaryRadius);
            Assert.Equal(0.666f, fromAsset.ZoneSettings.AsteroidBeltWidth.Exponent);
            Assert.Equal(0.1f, fromAsset.ZoneSettings.BinaryCreationProbability);
            Assert.Equal(2.0491803f, fromAsset.PlanetSettings.HeightExaggeration);
            Assert.Equal(0.0005f, fromAsset.GameplaySettings.ThermalWearExponent);
            Assert.Equal(0.1f, fromAsset.GameplaySettings.DefaultEntitySettings.ShutdownPerformance);
            Assert.Equal(new float3(0.75f, 0.75f, 0.75f), fromAsset.GameplaySettings.Tiers[0].Color);
            Assert.Equal(-7.88f, fromAsset.DefaultEnvironment.Grid.Offset);

            using var shipped = AetheriaStores.Open(Path.Combine(RepoRoot, "GameData", "Aetheria.cc"));
            var fromStore = AetheriaSettingsData.Load(shipped);
            Assert.Equal(fromStore.PlanetSettings.HeightExaggeration, fromAsset.PlanetSettings.HeightExaggeration);
            Assert.Equal(fromStore.ZoneSettings.ZoneBoundaryRadius, fromAsset.ZoneSettings.ZoneBoundaryRadius);
            Assert.Equal(fromStore.GameplaySettings.ThermalWearExponent, fromAsset.GameplaySettings.ThermalWearExponent);
            Assert.Equal(fromStore.DefaultEnvironment.Grid.Offset, fromAsset.DefaultEnvironment.Grid.Offset);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Theory]
    [InlineData("ZoneSettings:\n    SunMass: not_a_float", "ZoneSettings", typeof(ZoneGenerationSettings))]
    [InlineData("ZoneSettings:\n    SunMass: NaN", "ZoneSettings", typeof(ZoneGenerationSettings))]
    [InlineData("ZoneSettings:\n    SunMass:\n    - 1\n    - 2", "ZoneSettings", typeof(ZoneGenerationSettings))]
    [InlineData("ZoneSettings:\n    SunMass:\n      a: 1", "ZoneSettings", typeof(ZoneGenerationSettings))]
    [InlineData("ZoneSettings:\n    SatellitePasses: nope", "ZoneSettings", typeof(ZoneGenerationSettings))]
    [InlineData("DefaultEnvironment:\n    Grid:\n      Enabled: maybe", "DefaultEnvironment", typeof(ZoneEnvironment))]
    [InlineData("GameplaySettings:\n    Tiers: 42", "GameplaySettings", typeof(GameplaySettings))]
    [InlineData("GameplaySettings:\n    Tiers:\n    - {fileID: 0}", "GameplaySettings", typeof(GameplaySettings))]
    [InlineData("DefaultEnvironment:\n    Grid:\n      fileID: 0\n      Enabled: 1", "DefaultEnvironment", typeof(ZoneEnvironment))]
    [InlineData("GameplaySettings:\n    Tiers:\n    - Name: Common\n      Quality: 0.3\n      Color: broken", "GameplaySettings", typeof(GameplaySettings))]
    [InlineData("GameplaySettings:\n    Tiers:\n    - Name: Common\n      Quality: 0.3\n      Color:\n        x: broken\n        y: 0\n        z: 0", "GameplaySettings", typeof(GameplaySettings))]
    public void AuthoredSettings_ThrowsLoudlyOnInvalidScalarOrFloat3(string body, string subtree, Type targetType)
    {
        using var tmp = new TempDirectory("aeth-settings-bad-");
        var resDir = Path.Combine(tmp.Path, "Assets", "Resources");
        Directory.CreateDirectory(resDir);
        File.WriteAllText(
            Path.Combine(resDir, "Settings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n  " + body + "\n");

        var authored = AuthoredSettings.Load(tmp.Path);
        var readMethod = typeof(AuthoredSettings).GetMethod(nameof(AuthoredSettings.Read))!.MakeGenericMethod(targetType);
        var ex = Assert.Throws<System.Reflection.TargetInvocationException>(() => readMethod.Invoke(authored, new object[] { subtree }));
        Assert.IsType<InvalidDataException>(ex.InnerException);
    }

    [Fact]
    public void AuthoredSettings_TrimsBools_AndLoadSettingsFallbackRejectsUnplacedFields()
    {
        using var tmp = new TempDirectory("aeth-settings-trim-");
        var resDir = Path.Combine(tmp.Path, "Assets", "Resources");
        Directory.CreateDirectory(resDir);
        File.WriteAllText(
            Path.Combine(resDir, "Settings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n" +
            "  DefaultEnvironment:\n    Grid:\n      Enabled: \" true \"\n");

        var env = AuthoredSettings.Load(tmp.Path).Read<ZoneEnvironment>("DefaultEnvironment");
        Assert.True(env.Grid.Enabled);

        File.WriteAllText(
            Path.Combine(resDir, "Settings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n" +
            "  DefaultEnvironment:\n    Grid:\n      Enabled: \" 0 \"\n");
        var envOff = AuthoredSettings.Load(tmp.Path).Read<ZoneEnvironment>("DefaultEnvironment");
        Assert.False(envOff.Grid.Enabled);

        // Fallback Settings.asset with unknown field in a read subtree must fail loudly via AetherDb.LoadSettings.
        CopyStandaloneGameData(RepoRoot, tmp.Path);
        var catPath = Path.Combine(tmp.Path, "GameData", "Aetheria.cc");
        using (var strip = AetheriaStores.Open(catPath, catalogWritable: true))
        {
            strip.Remove(AetheriaSettingsData.SingletonKey);
            strip.FlushAsync().GetAwaiter().GetResult();
        }

        var settingsText = File.ReadAllText(Path.Combine(RepoRoot, "Assets", "Resources", "Settings.asset"))
            .Replace("  ZoneSettings:\n", "  ZoneSettings:\n    BogusCorruptField: 123\n");
        File.WriteAllText(Path.Combine(resDir, "Settings.asset"), settingsText);

        using var probe = AetheriaStores.Open(catPath);
        var ex = Assert.Throws<InvalidDataException>(() => AetherDb.LoadSettings(probe, tmp.Path));
        Assert.Contains("BogusCorruptField", ex.Message);
    }

    // =========================================================================
    // P0 #2 & P1 #5: CatalogRev includes mod GLB + Settings; standalone without Assets/
    // =========================================================================

    [Fact]
    public void CatalogRev_IncludesModGlbAndSettings_AndStandaloneBootsWithoutAssets()
    {
        using var tmp = new TempDirectory("aeth-standalone-");
        CopyStandaloneGameData(RepoRoot, tmp.Path);
        Assert.False(Directory.Exists(Path.Combine(tmp.Path, "Assets")));

        // Standalone AetheriaArenaAssets, AetheriaStrategicHost, AetheriaNjordrWorld work with NO Assets/ directory.
        string revBaseline;
        using (var assets = AetheriaArenaAssets.Load(tmp.Path))
        {
            revBaseline = assets.CatalogRev;
            Assert.Matches("^[0-9a-f]{64}$", revBaseline);
            Assert.Equal("Longinus", assets.StartingHullName);
            Assert.Equal("Longinus", AetheriaNjordrWorld.ReadStartingHullName(tmp.Path));
            Assert.NotNull(assets.Settings);
            Assert.Equal(5, assets.GameplaySettings.Tiers.Length);
        }

        // Single CatalogRev authority shared by strategic host.
        Assert.Equal(revBaseline, AetheriaStrategicHost.ComputeBootedCatalogSha256(tmp.Path));

        // Standalone AetheriaStrategicHost runs a tick without Assets/.
        var stratCfg = AetheriaStrategicHost.CreateDefaultVerseConfig(2, "standalone-rev", revBaseline);
        var shortCfg = new VerseConfig(
            stratCfg.VerseId, stratCfg.Revision, stratCfg.LeagueId, stratCfg.CodeRev, stratCfg.CatalogRev,
            stratCfg.HostClass, stratCfg.Roster, 2.0 * AetheriaStrategicHost.DefaultFixedDt,
            AetheriaStrategicHost.DefaultFixedDt, 0.0, CpuBudgetPolicy.Advisory, stratCfg.OntologyDigest);
        var fixture = new MatchFixture(
            0, "demo-terminus", 1, string.Empty, shortCfg.Roster.Sides.ToArray(),
            new[] { "builtin:passive", "builtin:passive" });
        using (var host = new AetheriaStrategicHost(tmp.Path, shortCfg))
        {
            host.InitializeForFixture(fixture, new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
            host.Step(AetheriaStrategicHost.DefaultFixedDt);
            Assert.Equal(1L, host.TickCount);
        }

        // Standalone AetheriaProfitsRisingHamrHost also boots without Assets/ (using native/ for aetherlight.dll).
        var nativeSrc = Path.Combine(RepoRoot, "Assets", "Plugins", "x86_64", "aetherlight.dll");
        if (File.Exists(nativeSrc))
        {
            var nativeDestDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "native", "aetherlight", "target", "release")).FullName;
            File.Copy(nativeSrc, Path.Combine(nativeDestDir, "aetherlight.dll"), overwrite: true);
            var prOpts = new ProfitsRisingHostOptions(
                seed: 1,
                seatSpecs: new[]
                {
                    new ProfitsRisingSeatSpec("team0-strategic", 0, ProfitsRisingSeatRole.Strategic, 0),
                    new ProfitsRisingSeatSpec("team0-tactical-0", 0, ProfitsRisingSeatRole.Tactical, 0)
                },
                teamCount: 2);
            using var prHost = new AetheriaProfitsRisingHamrHost(tmp.Path, prOpts);
            Assert.NotNull(prHost.World);
            Assert.False(Directory.Exists(Path.Combine(tmp.Path, "Assets")));
        }

        // 1. Modifying an included mod's ship.glb MUST change CatalogRev.
        var glbPath = Path.Combine(tmp.Path, "GameData", "Mods", "aetheria.halcyon-cutwater", "ship.glb");
        var originalGlb = File.ReadAllBytes(glbPath);
        try
        {
            // Append a valid trailing zero-padded byte into the BIN chunk (keeping GLB valid and loadable).
            var tweakedGlb = AppendValidGlbBinPadding(originalGlb);
            File.WriteAllBytes(glbPath, tweakedGlb);

            using var assetsAfterGlb = AetheriaArenaAssets.Load(tmp.Path);
            Assert.NotEqual(revBaseline, assetsAfterGlb.CatalogRev);
        }
        finally
        {
            File.WriteAllBytes(glbPath, originalGlb);
        }

        // 2. Quarantined broken mod does NOT crash AetheriaArenaAssets.Load and does NOT alter CatalogRev.
        var brokenDir = Path.Combine(tmp.Path, "GameData", "Mods", "mod.broken-wip");
        Directory.CreateDirectory(brokenDir);
        File.WriteAllBytes(Path.Combine(brokenDir, "ship.cc"), new byte[] { 1, 2, 3 });
        using (var assetsWithBroken = AetheriaArenaAssets.Load(tmp.Path))
        {
            Assert.Equal(revBaseline, assetsWithBroken.CatalogRev);
        }
        Directory.Delete(brokenDir, recursive: true);

        // 3. Modifying AetheriaSettingsData in GameData/Aetheria.cc changes CatalogRev.
        var shippedPath = Path.Combine(tmp.Path, "GameData", "Aetheria.cc");
        var originalShipped = File.ReadAllBytes(shippedPath);
        try
        {
            using (var writable = AetheriaStores.Open(shippedPath, catalogWritable: true))
            {
                var settings = AetheriaSettingsData.Load(writable);
                settings.GameplaySettings.DockingDistance += 10f;
                writable.Upsert(settings, AetheriaSettingsData.SingletonKey);
                writable.FlushAsync().GetAwaiter().GetResult();
            }

            using var assetsAfterSettings = AetheriaArenaAssets.Load(tmp.Path);
            Assert.NotEqual(revBaseline, assetsAfterSettings.CatalogRev);
        }
        finally
        {
            File.WriteAllBytes(shippedPath, originalShipped);
        }

        // 4. Explicit Settings.asset fallback when aetheria.settings is absent from Aetheria.cc:
        //    modifying Settings.asset changes both live GameplaySettings and CatalogRev.
        using (var writable = AetheriaStores.Open(shippedPath, catalogWritable: true))
        {
            writable.Remove(AetheriaSettingsData.SingletonKey);
            writable.FlushAsync().GetAwaiter().GetResult();
        }
        // Without Assets/Resources/Settings.asset, missing singleton throws clearly.
        Assert.Throws<InvalidOperationException>(() => AetheriaArenaAssets.Load(tmp.Path));

        var resDir = Path.Combine(tmp.Path, "Assets", "Resources");
        Directory.CreateDirectory(resDir);
        var fallbackAssetPath = Path.Combine(resDir, "Settings.asset");
        var assetText = File.ReadAllText(Path.Combine(RepoRoot, "Assets", "Resources", "Settings.asset"));
        File.WriteAllText(fallbackAssetPath, assetText);

        string revFallback1;
        using (var fallbackAssets1 = AetheriaArenaAssets.Load(tmp.Path))
        {
            revFallback1 = fallbackAssets1.CatalogRev;
            Assert.Equal(60f, fallbackAssets1.GameplaySettings.DockingDistance);
        }

        File.WriteAllText(fallbackAssetPath, assetText.Replace("DockingDistance: 60", "DockingDistance: 75", StringComparison.Ordinal));
        using (var fallbackAssets2 = AetheriaArenaAssets.Load(tmp.Path))
        {
            Assert.Equal(75f, fallbackAssets2.GameplaySettings.DockingDistance);
            Assert.NotEqual(revFallback1, fallbackAssets2.CatalogRev);
        }
    }

    // =========================================================================
    // P0 #3: Deterministic sorting of CultCache.GetAll<T>() before RNG draws
    // =========================================================================

    [Fact]
    public void GalaxyMainConstructor_FactionOrderIndependentOfCacheInsertionOrder()
    {
        using var tmp = new TempDirectory("aeth-galaxy-order-");
        var authored = AuthoredSettings.Load(RepoRoot);
        var sectorSettings = authored.Read<SectorGenerationSettings>("SectorGenerationSettings");
        var background = authored.Read<SectorBackgroundSettings>("SectorBackgroundSettings");
        sectorSettings.ZoneCount = 24;
        sectorSettings.MegaCount = 6;
        sectorSettings.BossCount = 0;

        var factionSpecs = Enumerable.Range(0, 12)
            .Select(i => (Key: $"faction:{i:D2}", Name: $"Faction-{i:D2}", Short: $"F{i:D2}"))
            .ToArray();

        CultCache BuildCache(string name, IEnumerable<(string Key, string Name, string Short)> order, bool churn)
        {
            var path = Path.Combine(tmp.Path, name + ".cc");
            using (var w = AetheriaStores.Open(path, catalogWritable: true, registry: TestCatalog.Registry()))
            {
                w.Upsert(new VerseGrammar { Revision = 1 });
                if (churn)
                {
                    var dummy = w.Upsert(new Faction { Name = "ZzzDeleted", ShortName = "DEL" }, new CultRecordKey("faction:deleted"));
                    w.Remove(dummy.Key);
                }
                foreach (var spec in order)
                {
                    w.Upsert(new Faction
                    {
                        Name = spec.Name,
                        ShortName = spec.Short,
                        InfluenceDistance = 2,
                        Places = Array.Empty<FactionPlace>()
                    }, new CultRecordKey(spec.Key));
                }
                w.FlushAsync().GetAwaiter().GetResult();
            }
            return AetheriaStores.Open(path, registry: TestCatalog.Registry());
        }

        using var cacheForward = BuildCache("forward", factionSpecs, churn: false);
        using var cacheReversed = BuildCache("reversed", factionSpecs.Reverse(), churn: true);

        var galaxyA = new Galaxy(sectorSettings, background, cacheForward, _ => { }, null, 42u);
        var galaxyB = new Galaxy(sectorSettings, background, cacheReversed, _ => { }, null, 42u);

        Assert.Equal(galaxyA.Factions.Select(f => f.Name), galaxyB.Factions.Select(f => f.Name));
        Assert.Equal(galaxyA.Zones.Select(z => z.Name), galaxyB.Zones.Select(z => z.Name));
    }

    [Fact]
    public void LoadoutGenerator_RandomProductsIndependentOfCacheInsertionOrder()
    {
        using var tmp = new TempDirectory("aeth-loadout-order-");
        var settings = TestCatalog.TestSettings();

        var productSpecs = Enumerable.Range(0, 10)
            .Select(i => (Key: $"prod:{i:D2}", DesignKey: $"gear:{i:D2}", Name: $"GearProduct-{i:D2}", Price: 100 + i * 25))
            .ToArray();

        CultCache BuildCache(string name, IEnumerable<(string Key, string DesignKey, string Name, int Price)> order, bool includeOffMarketExtra)
        {
            var path = Path.Combine(tmp.Path, name + ".cc");
            using (var w = AetheriaStores.Open(path, catalogWritable: true, registry: TestCatalog.Registry()))
            {
                w.Upsert(new VerseGrammar { Revision = 1 });
                var maker = w.Upsert(new Faction { Name = "Maker", ShortName = "MKR" }, new CultRecordKey("faction:maker"));
                if (includeOffMarketExtra)
                {
                    var extraDesign = w.Upsert(new GearData
                    {
                        Name = "OffMarketDesign",
                        Shape = new Shape(1, 1) { Cells = new[,] { { true } } },
                        Price = 500
                    }, new CultRecordKey("gear:offmarket"));
                    w.Upsert(new FactionProductData
                    {
                        Name = "OffMarketProduct",
                        Design = new CultRecordRef<CraftedItemData>(extraDesign.Key),
                        Manufacturer = maker,
                        NotOffered = true
                    }, new CultRecordKey("prod:offmarket"));
                }
                foreach (var spec in order)
                {
                    var design = w.Upsert(new GearData
                    {
                        Name = spec.Name + " Design",
                        Shape = new Shape(1, 1) { Cells = new[,] { { true } } },
                        Price = spec.Price
                    }, new CultRecordKey(spec.DesignKey));
                    w.Upsert(new FactionProductData
                    {
                        Name = spec.Name,
                        Design = new CultRecordRef<CraftedItemData>(design.Key),
                        Manufacturer = maker
                    }, new CultRecordKey(spec.Key));
                }
                w.FlushAsync().GetAwaiter().GetResult();
            }
            return AetheriaStores.Open(path, registry: TestCatalog.Registry());
        }

        using var cacheA = BuildCache("a", productSpecs, includeOffMarketExtra: false);
        using var cacheB = BuildCache("b", productSpecs.Reverse(), includeOffMarketExtra: true);

        var itemsA = new ItemManager(7u, cacheA, new ProvenanceLedger(), settings, _ => { });
        var itemsB = new ItemManager(7u, cacheB, new ProvenanceLedger(), settings, _ => { });
        var rngA = new Random(12345u);
        var rngB = new Random(12345u);
        var genA = new LoadoutGenerator(ref rngA, itemsA, null, null, null, 0.5f);
        var genB = new LoadoutGenerator(ref rngB, itemsB, null, null, null, 0.5f);

        var picksA = genA.RandomProducts<GearData>(20, 1f).Select(e => e.product.Name).ToArray();
        var picksB = genB.RandomProducts<GearData>(20, 1f).Select(e => e.product.Name).ToArray();
        Assert.Equal(20, picksA.Length);
        Assert.Equal(picksA, picksB);
    }

    // =========================================================================
    // P0 #4 & P1 #6: Strategic profits-rising/main-galaxy CLI + Njordr seed & modsRoot
    // =========================================================================

    [Fact]
    public void ValhallaStrategic_ProfitsRisingAndMainGalaxy_RunAndVerifyCleanly()
    {
        Assert.Equal(4, ValhallaCommand.GetStrategicMaxSides("profits-rising"));
        Assert.Equal(4, ValhallaCommand.GetStrategicMaxSides("demo-terminus"));
        Assert.Equal(6, ValhallaCommand.GetStrategicMaxSides("main-galaxy"));

        using var tmp = new TempDirectory("aeth-strat-scenarios-");
        foreach (var scenario in new[] { "profits-rising", "main-galaxy" })
        {
            var replayDir = Path.Combine(tmp.Path, "replays-" + scenario);
            using var runOut = new StringWriter(CultureInfo.InvariantCulture);
            using var runErr = new StringWriter(CultureInfo.InvariantCulture);
            int runCode = ValhallaCommand.Run(
                new[]
                {
                    "strategic",
                    "--scenario", scenario,
                    "--bots", "builtin:passive", "builtin:opportunist",
                    "--seeds", "1",
                    "--mirrors", "1",
                    "--ticks", "2",
                    "--code-rev", "w1-rev",
                    "--replay-dir", replayDir,
                    "--format", "json"
                },
                runOut,
                runErr,
                RepoRoot);
            Assert.True(runCode == 0, $"{scenario} strategic run failed ({runCode}): {runErr}");

            var replayFile = Path.Combine(replayDir, "fixture-0000-seed-0.vhlr");
            Assert.True(File.Exists(replayFile), $"Missing replay {replayFile}");

            using var verOut = new StringWriter(CultureInfo.InvariantCulture);
            using var verErr = new StringWriter(CultureInfo.InvariantCulture);
            int verCode = ValhallaCommand.Run(
                new[] { "verify", "--replay", replayFile, "--code-rev", "w1-rev" },
                verOut,
                verErr,
                RepoRoot);
            Assert.True(verCode == 0, $"{scenario} verify failed ({verCode}): {verOut} / {verErr}");
        }
    }

    [Fact]
    public void AetheriaNjordrWorld_SeedsItemManagerFromGalaxySeed_AndLoadsModGlbHitModels()
    {
        using var tmp = new TempDirectory("aeth-njordr-seed-mods-");
        var composed = AetherDb.ComposeBooted(RepoRoot, tmp.Path);

        MatchFixture Fixture(int seed) => new MatchFixture(
            0, "demo-terminus", seed, string.Empty,
            new[] { new SideSpec("contender", 1), new SideSpec("contender", 1) },
            new[] { "b0", "b1" });

        using var world1 = new AetheriaNjordrWorld(
            RepoRoot, composed, Path.Combine(tmp.Path, "run1.cc"), Fixture(1), 1UL);
        using var world2 = new AetheriaNjordrWorld(
            RepoRoot, composed, Path.Combine(tmp.Path, "run2.cc"), Fixture(2), 2UL);

        // ItemManager RNG is seeded from galaxySeed (non-vacuous InitialSeed check, not hardcoded 1u) and carries ModsRoot.
        Assert.Equal(1u, world1.Items.InitialSeed);
        Assert.Equal(2u, world2.Items.InitialSeed);
        Assert.NotEqual(world1.Items.Random.state, world2.Items.Random.state);
        Assert.Equal(Path.Combine(RepoRoot, "GameData", "Mods"), world1.Items.ModsRoot);

        // A mod ship hull resolves its real 3D GLB HullHitModel (not silent BuildFallback).
        var modHull = world1.Cache.Get<HullData>(ShipModCatalog.HullKey("aetheria.nakovalnya"));
        Assert.NotNull(modHull);
        Assert.True(modHull.Visual.IsSet());

        var realHitModel = world1.Items.GetHitModel(modHull);
        var fallbackModel = HullHitModel.BuildFallback(modHull, world1.Items.GameplaySettings.SchematicCellSize);
        Assert.NotNull(realHitModel);
        Assert.True(realHitModel.Is3DPosed);
        Assert.False(fallbackModel.Is3DPosed);
        Assert.True(realHitModel.Parts[0].Bvh.TriangleCount > 0);
        Assert.NotEqual(fallbackModel.Parts[0].Bvh.TriangleCount, realHitModel.Parts[0].Bvh.TriangleCount);

        // Missing mod GLB when ModsRoot is configured fails loudly instead of silently falling back.
        var emptyModsDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "empty-mods")).FullName;
        var badItems = new ItemManager(1u, world1.Cache, new ProvenanceLedger(), world1.Items.GameplaySettings, _ => { }, emptyModsDir);
        Assert.Throws<FileNotFoundException>(() => badItems.GetHitModel(modHull));

        // ModelAsset path traversal ('..') fails containment check in ItemManager.GetHitModel.
        var escapeModsDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "escape-mods")).FullName;
        Directory.CreateDirectory(Path.Combine(escapeModsDir, "mod.escape"));
        var outsideGlb = Path.Combine(escapeModsDir, "outside.glb");
        File.Copy(Path.Combine(RepoRoot, "GameData", "Mods", "aetheria.nakovalnya", "ship.glb"), outsideGlb);
        var memCache = new CultCache(TestCatalog.Registry());
        var escapeVisual = new ShipAuthoring { Id = "mod.escape", ModelAsset = "../outside.glb" };
        var escapeVisualRef = memCache.Upsert(escapeVisual, ShipModCatalog.AuthoringKey("mod.escape"));
        var escapeHull = new HullData { Name = "EscapeHull", Visual = escapeVisualRef };
        var escapeItems = new ItemManager(1u, memCache, new ProvenanceLedger(), world1.Items.GameplaySettings, _ => { }, escapeModsDir);
        Assert.Throws<InvalidOperationException>(() => escapeItems.GetHitModel(escapeHull));

        // ReadStartingHullName(string) matches ReadStartingHullName(CultCache, string) by throwing on empty stored StartingHullName.
        var blankRoot = Path.Combine(tmp.Path, "blank-starting-hull");
        CopyStandaloneGameData(RepoRoot, blankRoot);
        using (var edit = AetheriaStores.Open(Path.Combine(blankRoot, "GameData", "Aetheria.cc"), catalogWritable: true))
        {
            var s = AetheriaSettingsData.Load(edit);
            s.StartingHullName = "   ";
            edit.Upsert(s, AetheriaSettingsData.SingletonKey);
            edit.FlushAsync().GetAwaiter().GetResult();
        }
        Assert.Throws<InvalidOperationException>(() => AetheriaNjordrWorld.ReadStartingHullName(blankRoot));
    }

    [Fact]
    public void CatalogRev_QuarantinedShippedIdCollisionNotHashed_AndAssetPathContainmentEnforced()
    {
        using var tmp = new TempDirectory("aeth-rev-quarantine-");
        CopyStandaloneGameData(RepoRoot, tmp.Path);

        // Upsert a shipped ShipAuthoring into Aetheria.cc whose Id collides with a mod directory under GameData/Mods/.
        var catPath = Path.Combine(tmp.Path, "GameData", "Aetheria.cc");
        using (var cat = AetheriaStores.Open(catPath, catalogWritable: true))
        {
            cat.Upsert(new ShipAuthoring { Id = "shipped.collide", ModelAsset = "skiff.glb" }, new CultRecordKey("shipped:collide"));
            cat.FlushAsync().GetAwaiter().GetResult();
        }

        var modsRoot = Path.Combine(tmp.Path, "GameData", "Mods");
        var collidingDir = ShipFixture.WritePackage(modsRoot, "shipped.collide", hullName: "CollideHull");
        var collidingGlb = Path.Combine(collidingDir, "skiff.glb");

        string revBefore;
        using (var assets = AetheriaArenaAssets.Load(tmp.Path))
            revBefore = assets.CatalogRev;

        // Mutating the quarantined colliding mod's GLB must NOT change CatalogRev.
        File.WriteAllBytes(collidingGlb, AppendValidGlbBinPadding(File.ReadAllBytes(collidingGlb)));
        using (var assets = AetheriaArenaAssets.Load(tmp.Path))
            Assert.Equal(revBefore, assets.CatalogRev);

        // ResolveModAssetPath normalizes '\' to '/' and refuses traversal/rooted paths.
        var nestedDir = Directory.CreateDirectory(Path.Combine(modsRoot, "mod.nested", "meshes")).FullName;
        var nestedGlb = Path.Combine(nestedDir, "ship.glb");
        File.WriteAllBytes(nestedGlb, new byte[] { 1, 2, 3, 4 });
        var resolvedNested = ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", @"meshes\ship.glb");
        Assert.Equal(Path.GetFullPath(nestedGlb), resolvedNested);

        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "../outside.glb"));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "../mod.nested/meshes/ship.glb"));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "meshes/../meshes/ship.glb"));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "./"));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "."));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "meshes/"));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "meshes//ship.glb"));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "/etc/passwd"));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", @"C:\evil.glb"));
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ResolveModAssetPath(modsRoot, "../evil", "ship.glb"));

        // Symlink / directory junction traversal inside packageDir or as the package directory itself must be rejected.
        var outsideDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "outside-target")).FullName;
        File.WriteAllBytes(Path.Combine(outsideDir, "secret.glb"), new byte[] { 1, 2, 3, 4 });
        var subLink = Path.Combine(modsRoot, "mod.nested", "linked_sub");
        var pkgLink = Path.Combine(modsRoot, "mod.linked_pkg");
        bool createdLinks = TryCreateDirectoryLink(subLink, outsideDir) && TryCreateDirectoryLink(pkgLink, outsideDir);
        try
        {
            Assert.True(createdLinks, "Expected test environment to create a directory junction/symlink.");
            var exSub = Assert.Throws<InvalidOperationException>(() =>
                ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.nested", "linked_sub/secret.glb"));
            Assert.Contains("reparse point", exSub.Message, StringComparison.OrdinalIgnoreCase);

            var exPkg = Assert.Throws<InvalidOperationException>(() =>
                ShipModCatalog.ResolveModAssetPath(modsRoot, "mod.linked_pkg", "secret.glb"));
            Assert.Contains("reparse point", exPkg.Message, StringComparison.OrdinalIgnoreCase);

            var exRead = Assert.Throws<InvalidOperationException>(() =>
                ShipModCatalog.ReadPackage(Path.Combine(pkgLink, "ship.cc")));
            Assert.Contains("reparse point", exRead.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(subLink)) Directory.Delete(subLink, recursive: false);
            if (Directory.Exists(pkgLink)) Directory.Delete(pkgLink, recursive: false);
        }
    }

    [Fact]
    public void ValhallaCommand_BotsFlagStopsAtShortHelp()
    {
        foreach (var cmd in new[] { "tactical", "strategic" })
        {
            using var outW = new StringWriter(CultureInfo.InvariantCulture);
            using var errW = new StringWriter(CultureInfo.InvariantCulture);
            int code = ValhallaCommand.Run(new[] { cmd, "--bots", "builtin:passive", "-h" }, outW, errW, RepoRoot);
            Assert.Equal(0, code);
            Assert.Contains("usage:", outW.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    // =========================================================================
    // P1 #7: HamrCommand supports compiled dll:<path> bots, --loadout, and --help
    // =========================================================================

    [Fact]
    public async Task HamrCommand_SupportsCompiledDllBots_LoadoutFlag_AndHelp()
    {
        using var tmp = new TempDirectory("aeth-hamr-dll-");

        // --help exits 0 and advertises dll:<path> and --loadout.
        using (var helpOut = new StringWriter(CultureInfo.InvariantCulture))
        using (var helpErr = new StringWriter(CultureInfo.InvariantCulture))
        {
            int helpCode = HamrCommand.Run(new[] { "--help" }, helpOut, helpErr, RepoRoot);
            Assert.Equal(0, helpCode);
            Assert.Contains("dll:<path>", helpOut.ToString(), StringComparison.Ordinal);
            Assert.Contains("--loadout", helpOut.ToString(), StringComparison.Ordinal);
        }

        // Unknown --loadout exits 2; --loadout rejected in sandbox and profits-rising.
        using (var err = new StringWriter(CultureInfo.InvariantCulture))
        {
            Assert.Equal(2, HamrCommand.Run(
                new[] { "--league", "duelist-1v1", "--loadout", "No Such Loadout", "--opponent", "goap", "--seed", "1", "--session-dir", Path.Combine(tmp.Path, "bad-loadout") },
                TextWriter.Null, err, RepoRoot));
            Assert.Equal(2, HamrCommand.Run(
                new[] { "--mode", "sandbox", "--loadout", "Halcyon Recon Picket", "--seed", "1", "--session-dir", Path.Combine(tmp.Path, "sbx") },
                TextWriter.Null, err, RepoRoot));
            Assert.Equal(2, HamrCommand.Run(
                new[] { "--mode", "profits-rising", "--loadout", "Halcyon Recon Picket", "--seed", "1", "--session-dir", Path.Combine(tmp.Path, "pr") },
                TextWriter.Null, err, RepoRoot));
        }

        // Compile a clean tactical DLL and a forbidden-API DLL.
        string einherjarAsm = typeof(IEinherjarBrain).Assembly.Location;
        string srcDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "bot-src")).FullName;
        string csproj = Path.Combine(srcDir, "HamrTestBot.csproj");
        File.WriteAllText(csproj, $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""GameCult.Einherjar""><HintPath>{einherjarAsm}</HintPath><Private>false</Private></Reference>
  </ItemGroup>
</Project>");
        File.WriteAllText(Path.Combine(srcDir, "Bot.cs"), @"
using GameCult.Einherjar;

public sealed class HamrProbeBrain : IEinherjarBrain
{
    public BrainKey Key => default;
    public void Reset(int matchSeed, uint actorId, uint teamId) { }
    public TacticalIntent Decide(in EinheriObservation obs)
    {
#if FORBIDDEN_IO
        return System.IO.File.Exists(""x"") ? TacticalIntent.Hold() : TacticalIntent.Hold();
#else
        return TacticalIntent.Hold();
#endif
    }
}");
        RunDotnet(new[] { "restore", csproj });

        string goodOutDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "good-dll")).FullName;
        RunDotnet(new[] { "build", csproj, "-c", "Release", "--no-restore", "-o", goodOutDir, "-p:AssemblyName=HamrGoodBot" });
        string goodDll = Path.Combine(goodOutDir, "HamrGoodBot.dll");

        string badOutDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "bad-dll")).FullName;
        RunDotnet(new[] { "build", csproj, "-c", "Release", "--no-restore", "-o", badOutDir, "-p:AssemblyName=HamrBadBot", "-p:DefineConstants=FORBIDDEN_IO" });
        string badDll = Path.Combine(badOutDir, "HamrBadBot.dll");

        // Corrupt non-PE DLL exits cleanly with code 3 (load error, not shadowed by IOException exit 2).
        string corruptDll = Path.Combine(tmp.Path, "corrupt.dll");
        File.WriteAllBytes(corruptDll, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02 });
        using (var corruptErr = new StringWriter(CultureInfo.InvariantCulture))
        {
            int corruptCode = HamrCommand.Run(
                new[] { "--league", "duelist-1v1", "--opponent", "dll:" + corruptDll, "--seed", "1", "--session-dir", Path.Combine(tmp.Path, "sess-corrupt") },
                TextWriter.Null, corruptErr, RepoRoot);
            Assert.Equal(3, corruptCode);
            Assert.False(string.IsNullOrWhiteSpace(corruptErr.ToString()));
        }

        // Unreadable locked DLL (pure IOException on Windows) exits cleanly with code 2 without crashing.
        if (OperatingSystem.IsWindows())
        {
            string lockedDll = Path.Combine(tmp.Path, "locked.dll");
            using var lockStream = new FileStream(lockedDll, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            using var lockedErr = new StringWriter(CultureInfo.InvariantCulture);
            int lockedCode = HamrCommand.Run(
                new[] { "--league", "duelist-1v1", "--opponent", "dll:" + lockedDll, "--seed", "1", "--session-dir", Path.Combine(tmp.Path, "sess-locked") },
                TextWriter.Null, lockedErr, RepoRoot);
            Assert.Equal(2, lockedCode);
            Assert.False(string.IsNullOrWhiteSpace(lockedErr.ToString()));
        }

        // TryCreateOpponentFactory exposes IDisposable lifetime and disposes LoadedBotSet / ALC cleanly.
        using (var factErr = new StringWriter(CultureInfo.InvariantCulture))
        {
            Assert.True(HamrCommand.TryCreateOpponentFactory("dll:" + goodDll, factErr, out var factory, out var lifetime, out var factCode));
            Assert.Equal(0, factCode);
            Assert.NotNull(lifetime);
            Assert.NotNull(factory());
            lifetime.Dispose();
            Assert.Throws<ObjectDisposedException>(() => factory());
        }

        // Forbidden DLL exits 3 via ValhallaSubmissionAuditor.
        using (var badErr = new StringWriter(CultureInfo.InvariantCulture))
        {
            int badCode = HamrCommand.Run(
                new[] { "--league", "duelist-1v1", "--opponent", "dll:" + badDll, "--seed", "1", "--session-dir", Path.Combine(tmp.Path, "sess-bad") },
                TextWriter.Null, badErr, RepoRoot);
            Assert.Equal(3, badCode);
            Assert.Contains("audit", badErr.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        // Clean DLL + --loadout runs a live Hamr session and quits cleanly on step 1.
        string sessDir = Path.Combine(tmp.Path, "sess-good");
        using var outW = new StringWriter(CultureInfo.InvariantCulture);
        using var errW = new StringWriter(CultureInfo.InvariantCulture);
        Task<int> cliTask = Task.Run(() => HamrCommand.Run(
            new[]
            {
                "--league", "duelist-1v1",
                "--loadout", "Halcyon Recon Picket",
                "--opponent", "dll:" + goodDll,
                "--seed", "3",
                "--session-dir", sessDir,
                "--idle-timeout-s", "15"
            },
            outW,
            errW,
            RepoRoot));

        string readyPath = Path.Combine(sessDir, "ready.json");
        var sw = Stopwatch.StartNew();
        while (!File.Exists(readyPath) && !cliTask.IsCompleted && sw.ElapsedMilliseconds < 15000)
            await Task.Delay(25);

        Assert.True(File.Exists(readyPath), $"Hamr session did not emit ready.json; stderr={errW}");
        File.WriteAllText(
            Path.Combine(sessDir, "cmd_0001.json"),
            "{\"quit\":true}",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        int exitCode = await cliTask.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(exitCode == 0, $"Hamr dll+--loadout session failed ({exitCode}): {errW}");
    }

    // =========================================================================
    // P2 #10: GlbGeometry.World parent cycle guard + ZoneGenerator galaxy.Seed
    // =========================================================================

    [Fact]
    public void GlbGeometry_ThrowsExplicitlyOnParentCycle()
    {
        using var tmp = new TempDirectory("aeth-glb-cycle-");
        var modsDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "Mods")).FullName;
        var dir = ShipFixture.WritePackage(modsDir, "mod.cycle", hullName: "CycleHull");
        var glbPath = Path.Combine(dir, "skiff.glb");

        // 1. Direct parent cycle (0 -> 1 -> 0) on mesh anchor.
        var baseJson = ShipFixture.GlbJson(ShipFixture.Nodes);
        var jObj = Newtonsoft.Json.Linq.JObject.Parse(baseJson);
        var nodes = (Newtonsoft.Json.Linq.JArray)jObj["nodes"]!;
        ((Newtonsoft.Json.Linq.JObject)nodes[0]!)["children"] = new Newtonsoft.Json.Linq.JArray(1);
        ((Newtonsoft.Json.Linq.JObject)nodes[1]!)["children"] = new Newtonsoft.Json.Linq.JArray(0);
        File.WriteAllBytes(glbPath, ShipFixture.Glb(jObj.ToString(Newtonsoft.Json.Formatting.None), ShipFixture.MeshBytes()));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(dir, "ship.cc")));
        Assert.Contains("parent cycle", ex.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Unnamed helper cycle above a meshless joint node (helperA -> helperB -> helperA, helperA -> j1)
        // must fail at ReadNodeIds / ReadPackage / Compose (not leak to runtime BuildHitModel).
        var helperObj = Newtonsoft.Json.Linq.JObject.Parse(baseJson);
        var helperNodes = (Newtonsoft.Json.Linq.JArray)helperObj["nodes"]!;
        int h1 = helperNodes.Count;
        int h2 = helperNodes.Count + 1;
        int j1 = helperNodes.Count + 2;
        helperNodes.Add(new Newtonsoft.Json.Linq.JObject { ["children"] = new Newtonsoft.Json.Linq.JArray(h2, j1) });
        helperNodes.Add(new Newtonsoft.Json.Linq.JObject { ["children"] = new Newtonsoft.Json.Linq.JArray(h1) });
        helperNodes.Add(new Newtonsoft.Json.Linq.JObject { ["extras"] = new Newtonsoft.Json.Linq.JObject { ["aetheria.id"] = "j1" } });
        File.WriteAllBytes(glbPath, ShipFixture.Glb(helperObj.ToString(Newtonsoft.Json.Formatting.None), ShipFixture.MeshBytes()));

        var exHelper = Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(dir, "ship.cc")));
        Assert.Contains("parent cycle", exHelper.Message, StringComparison.OrdinalIgnoreCase);

        // Compose quarantines the helper-cycle package cleanly instead of crashing at runtime.
        var shipped = Path.Combine(RepoRoot, "GameData", "Aetheria.cc");
        var composed = ShipModCatalog.Compose(shipped, Path.Combine(tmp.Path, "derived.cc"), modsDir);
        Assert.Empty(composed.Included);
        Assert.Contains(composed.Excluded, e => e.Package == "mod.cycle" && e.Reason.Contains("parent cycle", StringComparison.OrdinalIgnoreCase));

        // 3. Multi-parent masking (0 -> 1, 1 -> 0, and 2 -> 1) must be rejected instead of overwriting parents[1].
        var multiObj = Newtonsoft.Json.Linq.JObject.Parse(baseJson);
        var multiNodes = (Newtonsoft.Json.Linq.JArray)multiObj["nodes"]!;
        ((Newtonsoft.Json.Linq.JObject)multiNodes[0]!)["children"] = new Newtonsoft.Json.Linq.JArray(1);
        ((Newtonsoft.Json.Linq.JObject)multiNodes[1]!)["children"] = new Newtonsoft.Json.Linq.JArray(0);
        ((Newtonsoft.Json.Linq.JObject)multiNodes[2]!)["children"] = new Newtonsoft.Json.Linq.JArray(1);
        File.WriteAllBytes(glbPath, ShipFixture.Glb(multiObj.ToString(Newtonsoft.Json.Formatting.None), ShipFixture.MeshBytes()));

        var exMulti = Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.ReadPackage(Path.Combine(dir, "ship.cc")));
        Assert.Contains("multiple parents", exMulti.Message, StringComparison.OrdinalIgnoreCase);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void CopyStandaloneGameData(string sourceRepoRoot, string destRoot)
    {
        var destGameData = Path.Combine(destRoot, "GameData");
        Directory.CreateDirectory(destGameData);
        File.Copy(Path.Combine(sourceRepoRoot, "GameData", "Aetheria.cc"), Path.Combine(destGameData, "Aetheria.cc"));

        var srcMods = Path.Combine(sourceRepoRoot, "GameData", "Mods");
        var destMods = Path.Combine(destGameData, "Mods");
        Directory.CreateDirectory(destMods);
        foreach (var dir in Directory.GetDirectories(srcMods))
        {
            var targetDir = Path.Combine(destMods, Path.GetFileName(dir));
            Directory.CreateDirectory(targetDir);
            foreach (var file in Directory.GetFiles(dir))
                File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)));
        }
    }

    private static byte[] AppendValidGlbBinPadding(byte[] glb)
    {
        uint jsonLen = BitConverter.ToUInt32(glb, 12);
        int binHeaderOffset = 20 + (int)jsonLen;
        uint binLen = BitConverter.ToUInt32(glb, binHeaderOffset);
        uint extra = 4u;
        var expanded = new byte[glb.Length + (int)extra];
        Buffer.BlockCopy(glb, 0, expanded, 0, glb.Length);
        BitConverter.GetBytes((uint)expanded.Length).CopyTo(expanded, 8);
        BitConverter.GetBytes(binLen + extra).CopyTo(expanded, binHeaderOffset);
        return expanded;
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit();
            return proc.ExitCode == 0 && Directory.Exists(linkPath);
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
        return Directory.Exists(linkPath);
    }

    private static void RunDotnet(string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        for (int i = 0; i < args.Length; i++)
            psi.ArgumentList.Add(args[i]);

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"dotnet {string.Join(" ", args)} failed ({proc.ExitCode}):\n{stdout}\n{stderr}");
    }
}

// =========================================================================
// P1 #8: ship-authoring validate collision checks (uses working directory)
// =========================================================================

[Collection("process working directory")]
public sealed class ShipAuthoringValidateCollisionTests : IDisposable
{
    private readonly TempDirectory _root = new TempDirectory("aeth-val-collide-");
    private readonly string _previous = Environment.CurrentDirectory;
    private readonly CultRecordKey _acme;
    private string Shipped => Path.Combine(_root.Path, "GameData", "Aetheria.cc");
    private string Mods => Path.Combine(_root.Path, "GameData", "Mods");

    public ShipAuthoringValidateCollisionTests()
    {
        Directory.CreateDirectory(Mods);
        using var cache = AetheriaStores.Open(Shipped, catalogWritable: true);
        cache.Upsert(new VerseGrammar { Revision = 1 });
        _acme = cache.Upsert(new Faction { Name = "Acme", ShortName = "ACM" }).Key;
        var djinni = cache.Upsert(new HullData { Name = "Djinni", Shape = ShipAuthoringTests.Fixture().Hull.Shape, Price = 100 });
        cache.Upsert(new FactionProductData
        {
            Name = "ShippedBrand",
            Design = new CultRecordRef<CraftedItemData>(djinni.Key),
            Manufacturer = new CultRecordRef<Faction>(_acme)
        });
        cache.UpsertAsync(typeof(ShipAuthoring), ShipAuthoringTests.Fixture().WithId("shipped.id").Visual, new CultRecordKey("shipped:id")).GetAwaiter().GetResult();
        cache.FlushAsync().GetAwaiter().GetResult();
        Environment.CurrentDirectory = _root.Path;
    }

    public void Dispose()
    {
        Environment.CurrentDirectory = _previous;
        _root.Dispose();
    }

    private string WriteMod(string id, string hullName, string productName = null)
    {
        var dir = ShipFixture.WritePackage(Mods, id, hullName, tweak: s => s.Hull.Price = 100);
        var path = Path.Combine(dir, "ship.cc");
        if (productName != null)
        {
            using var cache = ShipAuthoringStore.Open(path, writable: true);
            ShipAuthoringStore.WriteProduct(cache, id, new FactionProductData
            {
                Name = productName,
                Design = new CultRecordRef<CraftedItemData>(ShipModCatalog.HullKey(id)),
                Manufacturer = new CultRecordRef<Faction>(_acme)
            });
            cache.FlushAsync().GetAwaiter().GetResult();
        }
        return path;
    }

    private static (int Code, string Output, string Error) Validate(string shipCcPath)
    {
        var code = ConsoleProbe.Capture(() => ShipAuthoringCommands.Run(new[] { "validate", shipCcPath }), out var output, out var error);
        return (code, output, error);
    }

    [Fact]
    public void ValidateRejectsShippedHullName_ProductName_ShipId_AndSiblingCollisions()
    {
        // 1. Shipped hull name collision ("Djinni")
        var hullCollide = WriteMod("mod.hullcollide", "Djinni");
        var (c1, _, e1) = Validate(hullCollide);
        Assert.Equal(1, c1);
        Assert.Contains("hull name 'Djinni' collides", e1);
        Directory.Delete(Path.GetDirectoryName(hullCollide)!, true);

        // 2. Shipped product name collision ("ShippedBrand")
        var prodCollide = WriteMod("mod.prodcollide", "UniqueHullA", "ShippedBrand");
        var (c2, _, e2) = Validate(prodCollide);
        Assert.Equal(1, c2);
        Assert.Contains("product name 'ShippedBrand' collides", e2);
        Directory.Delete(Path.GetDirectoryName(prodCollide)!, true);

        // 3. Shipped ShipAuthoring ID collision ("shipped.id")
        var idCollide = WriteMod("shipped.id", "UniqueHullB");
        var (c3, _, e3) = Validate(idCollide);
        Assert.Equal(1, c3);
        Assert.Contains("ship ID collides", e3);
        Directory.Delete(Path.GetDirectoryName(idCollide)!, true);

        // 4. Sibling mod hull-name and product-name collisions
        var sibValid = WriteMod("mod.sibling", "SiblingHull", "SiblingBrand");
        var (cSib, _, eSib) = Validate(sibValid);
        Assert.True(cSib == 0, eSib);

        var sibHullCollide = WriteMod("mod.wip-hull", "SiblingHull");
        var (c4, _, e4) = Validate(sibHullCollide);
        Assert.Equal(1, c4);
        Assert.Contains("SiblingHull", e4);
        Assert.Contains("mod.sibling", e4);
        Directory.Delete(Path.GetDirectoryName(sibHullCollide)!, true);

        var sibProdCollide = WriteMod("mod.wip-prod", "UniqueHullC", "SiblingBrand");
        var (c5, _, e5) = Validate(sibProdCollide);
        Assert.Equal(1, c5);
        Assert.Contains("SiblingBrand", e5);
        Assert.Contains("mod.sibling", e5);
        Directory.Delete(Path.GetDirectoryName(sibProdCollide)!, true);

        // 5. Clean non-colliding mod passes
        var clean = WriteMod("mod.clean", "CleanHull", "CleanBrand");
        var (c6, o6, e6) = Validate(clean);
        Assert.True(c6 == 0, e6);
        Assert.Contains("records and model", o6);
    }

    [Fact]
    public void SettingsImportCommand_ApplyWritesToExplicitRootNotCwd()
    {
        var repoRoot = TestCatalog.FindRepoRoot();
        using var cwdDir = new TempDirectory("aeth-settings-cwd-");
        using var targetDir = new TempDirectory("aeth-settings-target-");

        foreach (var d in new[] { cwdDir.Path, targetDir.Path })
        {
            Directory.CreateDirectory(Path.Combine(d, "GameData"));
            Directory.CreateDirectory(Path.Combine(d, "Assets", "Resources"));
            File.Copy(Path.Combine(repoRoot, "GameData", "Aetheria.cc"), Path.Combine(d, "GameData", "Aetheria.cc"));
            File.Copy(Path.Combine(repoRoot, "Assets", "Resources", "Settings.asset"), Path.Combine(d, "Assets", "Resources", "Settings.asset"));
        }

        // Customize StartingHullName ONLY in targetDir's Settings.asset.
        var targetSettingsPath = Path.Combine(targetDir.Path, "Assets", "Resources", "Settings.asset");
        var modifiedYaml = File.ReadAllText(targetSettingsPath).Replace("StartingHullName: Longinus", "StartingHullName: TargetImportHull");
        File.WriteAllText(targetSettingsPath, modifiedYaml);

        var cwdCatalogPath = Path.Combine(cwdDir.Path, "GameData", "Aetheria.cc");
        var cwdBytesBefore = File.ReadAllBytes(cwdCatalogPath);

        Environment.CurrentDirectory = cwdDir.Path;
        try
        {
            int code = SettingsImportCommand.Run(apply: true, root: targetDir.Path);
            Assert.Equal(0, code);
        }
        finally
        {
            Environment.CurrentDirectory = _previous;
        }

        // targetDir's catalog received the update; cwdDir's catalog remained byte-identical.
        Assert.Equal(cwdBytesBefore, File.ReadAllBytes(cwdCatalogPath));
        using var targetCache = AetheriaStores.Open(Path.Combine(targetDir.Path, "GameData", "Aetheria.cc"));
        Assert.Equal("TargetImportHull", AetheriaSettingsData.Load(targetCache).StartingHullName);
    }
}
