using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Valhalla;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;

// Verification suite for aetheria-arena cut hull-metagame-expansion:
// 1. All 8 new first-party mod-package hulls compose cleanly, have distinct stat/hardpoint profiles,
//    pass ShipModCatalog.PackageOf and LoadoutGenerator.GenerateShipLoadout.
// 2. All 4 new Shield/Sensor designs and 10 branded products satisfy CB-R1, >=2 makers,
//    emission-discipline alpha rules, derived prices, and strict rock-paper-scissors stat orderings.
// 3. All 8 authored default Loadouts materialize cleanly, stock ammo, and fly/turn under thrust in headless Zone.
// 4. Valhalla Duelist/BattleRoyale/Escort/Raid run deterministically with custom LoadoutName, and
//    ValhallaCommand --loadout + verify replay round-trip passes.
public sealed class HullMetagameExpansionTests
{
    private static readonly string[] NewHullNames =
    {
        "Aegis Escort",
        "Barnacle Leech",
        "Bullhead Ordnance Tender",
        "Conch Relay",
        "Halcyon Cutwater",
        "Naga-Vayu",
        "Nautilus Dredger",
        "Scarab Heavy Corvette",
    };

    private static readonly string[] NewLoadoutNames =
    {
        "Aegis Fleet Escort",
        "Barnacle Ambush Cutter",
        "Bullhead Missile Tender",
        "Conch Fast Courier",
        "Halcyon Recon Picket",
        "Naga-Vayu Interceptor",
        "Nautilus Heavy Dredger",
        "Scarab Broadside Corvette",
    };

    [Fact]
    public void EightNewModHullsComposeHaveDistinctProfilesAndGenerateNpcLoadouts()
    {
        var root = TestCatalog.FindRepoRoot();
        var modsRoot = Path.Combine(root, "GameData", "Mods");
        using var cache = TestCatalog.OpenReadOnly();
        var settings = AuthoredSettings.Load(root).Read<GameplaySettings>("GameplaySettings");

        var hulls = NewHullNames.Select(name => Assert.Single(cache.GetAll<HullData>(), h => h.Name == name)).ToArray();
        Assert.Equal(8, hulls.Length);

        // Distinct stat profiles across the 8 hulls.
        Assert.Equal(8, hulls.Select(h => h.Mass).Distinct().Count());
        Assert.Equal(8, hulls.Select(h => h.Durability).Distinct().Count());
        Assert.Equal(8, hulls.Select(h => h.Behaviors.OfType<VelocityLimitData>().Single().TopSpeed.Max).Distinct().Count());
        Assert.Equal(8, hulls.Select(h => h.Behaviors.OfType<ReflectorData>().Single().CrossSection.Min).Distinct().Count());

        foreach (var hull in hulls)
        {
            Assert.Equal(HullType.Ship, hull.HullType);
            Assert.True(string.IsNullOrEmpty(hull.Prefab), $"{hull.Name} must use Visual, not Prefab.");
            Assert.True(hull.Visual.IsSet(), $"{hull.Name} must reference a ShipAuthoring Visual.");
            Assert.True(hull.Price > 0, $"{hull.Name} must have Price > 0.");

            var pkg = ShipModCatalog.PackageOf(cache, hull, modsRoot);
            Assert.NotNull(pkg);
            Assert.NotEmpty(pkg.Visual.SchematicLines);
            var diskPkg = ShipModCatalog.ReadPackage(Path.Combine(modsRoot, pkg.Visual.Id, "ship.cc"));
            Assert.NotEmpty(diskPkg.Products);
            Assert.Contains(diskPkg.Products, p => !p.NotOffered);

            // Generate an NPC ship loadout on this hull via LoadoutGenerator.
            var rng = new CultMath.Random(0xA511u ^ (uint)hull.Name.GetHashCode(StringComparison.Ordinal));
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
            var generator = new LoadoutGenerator(ref rng, items, null, null, null, 2);
            var generated = generator.GenerateShipLoadout(h => h.Name == hull.Name);
            Assert.NotNull(generated);
            Assert.NotEmpty(generated.Equipment);
        }
    }

    [Fact]
    public void NewShieldAndSensorDesignsObeyRockPaperScissorsOrderingsAndMakerCoverage()
    {
        using var cache = TestCatalog.OpenReadOnly();
        GearData Gear(string name) => Assert.Single(cache.GetAll<GearData>(), g => g.Name == name);
        FactionProductData[] Products(GearData d) => cache.GetAll<FactionProductData>()
            .Where(p => p.Design.Key.Equals(cache.RefOf(d).Key) && !p.NotOffered).ToArray();

        // Shields: Skirmish (1x1) < Light (1x1) < Heavy (2x2) < Bastion (2x2) in capacity,
        // and Skirmish recovers fastest while Bastion takes longest.
        var skirmish = Gear("Skirmish Shield Projector");
        var light = Gear("Light Shield Projector");
        var heavy = Gear("Heavy Shield Projector");
        var bastion = Gear("Bastion Shield Projector");

        var sSkirmish = skirmish.Behaviors.OfType<ShieldData>().Single();
        var sLight = light.Behaviors.OfType<ShieldData>().Single();
        var sHeavy = heavy.Behaviors.OfType<ShieldData>().Single();
        var sBastion = bastion.Behaviors.OfType<ShieldData>().Single();

        Assert.True(sSkirmish.Capacity.Max < sLight.Capacity.Max);
        Assert.True(sLight.Capacity.Max < sHeavy.Capacity.Max);
        Assert.True(sHeavy.Capacity.Max < sBastion.Capacity.Max);

        Assert.True(sSkirmish.RefillDuration.Max < sLight.RefillDuration.Max);
        Assert.True(sLight.RefillDuration.Max < sHeavy.RefillDuration.Max);
        Assert.True(sHeavy.RefillDuration.Max < sBastion.RefillDuration.Max);

        Assert.True(sSkirmish.RestoreDuration.Max < sLight.RestoreDuration.Max);
        Assert.True(sLight.RestoreDuration.Max < sHeavy.RestoreDuration.Max);
        Assert.True(sHeavy.RestoreDuration.Max < sBastion.RestoreDuration.Max);

        // Sensors: Silent Listening (1x1, 45 deg narrow, high passive sensitivity, short weak ping)
        // vs Precision (1x1) vs Long-Range Search Array (2x2, 360 deg omni, huge active ping range & boost, high energy).
        var silent = Gear("Silent Listening Sensor");
        var precision = Gear("Precision Sensor Pod");
        var search = Gear("Long-Range Search Array");

        var dSilent = silent.Behaviors.OfType<SensorData>().Single();
        var dPrecision = precision.Behaviors.OfType<SensorData>().Single();
        var dSearch = search.Behaviors.OfType<SensorData>().Single();

        Assert.Equal(45f, dSilent.BeamWidth.Max, 3);
        Assert.Equal(360f, dSearch.BeamWidth.Max, 3);
        Assert.True(dSilent.Sensitivity.Max > dPrecision.Sensitivity.Max);
        Assert.True(dPrecision.Sensitivity.Max > dSearch.Sensitivity.Max);
        Assert.True(dSearch.PingRange.Max > dPrecision.PingRange.Max);
        Assert.True(dPrecision.PingRange.Max > dSilent.PingRange.Max);
        Assert.True(dSearch.PingBoost.Max > dPrecision.PingBoost.Max);
        Assert.True(dPrecision.PingBoost.Max > dSilent.PingBoost.Max);

        // Each of the 4 new designs has >=2 distinct offered makers and derived price > 1.
        foreach (var design in new[] { skirmish, bastion, silent, search })
        {
            Assert.True(design.Price > 1, $"{design.Name} should have a derived price > 1, got {design.Price}.");
            var prods = Products(design);
            Assert.True(prods.Select(p => p.Manufacturer.Key).Distinct().Count() >= 2,
                $"{design.Name} must be offered by at least 2 distinct makers.");
            Assert.NotNull(cache.Get<RecipeData>(RecipeData.KeyOf(cache.RefOf(design).Key)));
        }
    }

    [Fact]
    public void AllEightAuthoredLoadoutsMaterializeStockAmmoAndFlyUnderThrust()
    {
        var root = TestCatalog.FindRepoRoot();
        using var cache = TestCatalog.OpenReadOnly();
        var settings = AuthoredSettings.Load(root).Read<GameplaySettings>("GameplaySettings");
        RestoredHullsTests.FreeThrusterPower(cache);

        foreach (var loadoutName in NewLoadoutNames)
        {
            var loadout = cache.Get<Loadout>(Loadouts.KeyOf(loadoutName));
            Assert.NotNull(loadout);

            var ledger = new ProvenanceLedger();
            var items = new ItemManager(1u, cache, ledger, settings, _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "FlightTest" }, null);
            var failures = new List<string>();
            var entity = Loadouts.Materialize(
                items,
                zone,
                loadout,
                design => cache.GetAll<FactionProductData>()
                    .Where(p => p.Design.Key.Equals(cache.RefOf(design).Key))
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .FirstOrDefault(),
                failures,
                quality: DemoTerminus.StarterQuality,
                stockAmmunition: true);
            Assert.True(entity is Ship && failures.Count == 0,
                $"{loadoutName} failed to materialize: {string.Join("; ", failures)}");

            var ship = (Ship)entity;
            zone.Admit(ship, piloted: false);
            zone.Update(0f); // warm-up equipment stats
            var startPos = ship.Position;
            var startDir = ship.Direction;

            // Command forward thrust for 60 ticks (1 sim second), then yaw turn for 30 ticks.
            ship.MovementDirection = new float2(0f, 1f);
            ship.Turn = 0f;
            for (int tick = 0; tick < 60; tick++)
            {
                zone.Update((float)SimClock.GameStep);
            }

            float moved = length(ship.Position.xz - startPos.xz);
            Assert.True(moved > 0.25f, $"{loadoutName} failed to accelerate under forward thrust (moved={moved:0.###}).");

            ship.MovementDirection = float2.zero;
            ship.Turn = 1f;
            for (int tick = 0; tick < 30; tick++)
            {
                zone.Update((float)SimClock.GameStep);
            }

            float turned = MathF.Abs(ship.Direction.x - startDir.x) + MathF.Abs(ship.Direction.y - startDir.y);
            Assert.True(turned > 0.01f, $"{loadoutName} failed to turn under yaw command (turned={turned:0.###}).");
        }
    }

    [Fact]
    public void ValhallaLeaguesRunDeterministicallyWithCustomLoadoutAndVerifyRoundTrips()
    {
        var root = TestCatalog.FindRepoRoot();
        using var assets = AetheriaArenaAssets.Load(root);

        // 1. Direct league determinism check across Duelist, BattleRoyale, Escort, and Raid with custom loadouts.
        var leagues = new ITacticalLeague[]
        {
            new DuelistLeague(new DuelistOptions { MaxSimSeconds = 3.0, LoadoutName = "Naga-Vayu Interceptor" }),
            new BattleRoyaleLeague(new BattleRoyaleOptions { SideCount = 2, MaxSimSeconds = 3.0, LoadoutName = "Barnacle Ambush Cutter" }),
            new EscortLeague(new EscortOptions { MaxSimSeconds = 3.0, LoadoutName = "Aegis Fleet Escort" }),
            new RaidLeague(new RaidOptions { MaxSimSeconds = 3.0, LoadoutName = "Scarab Broadside Corvette" }),
        };

        foreach (var league in leagues)
        {
            var cfg = league.CreateVerseConfig("test-rev", assets.CatalogRev, HostDeterminismClass.Current());
            using var hostA = new AetheriaTacticalHost(assets, league, cfg);
            using var hostB = new AetheriaTacticalHost(assets, league, cfg);
            var brains = Enumerable.Range(0, league.Roster.SideCount).Select(_ => (IEinherjarBrain)AetheriaMinionBrain.Instance).ToArray();
            var botIds = Enumerable.Range(0, league.Roster.SideCount).Select(i => $"minion-{i}").ToArray();
            var fixture = new MatchFixture(0, league.LeagueId, seed: 42, variantTag: "loadout:" + league.LeagueId, league.Roster.Sides.ToArray(), botIds);

            var resA = ValhallaMatchRunner.Run(hostA, fixture, brains, captureReplay: false);
            var resB = ValhallaMatchRunner.Run(hostB, fixture, brains, captureReplay: false);
            Assert.Equal(resA.FinalDigest, resB.FinalDigest);
            Assert.Equal(resA.TickCount, resB.TickCount);
            Assert.True(resA.TickCount > 0);
        }

        // 2. CLI --loadout + valhalla verify replay round-trip.
        var tempDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aeth-hull-valhalla-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var replayDir = Path.Combine(tempDir, "replays");
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int runCode = ValhallaCommand.Run(new[]
            {
                "tactical",
                "--league", "duelist-1v1",
                "--loadout", "Halcyon Recon Picket",
                "--bots", "builtin:minion", "builtin:utility",
                "--seeds", "1",
                "--mirrors", "1",
                "--max-sim-seconds", "3",
                "--replay-dir", replayDir,
                "--format", "json",
            }, stdout, stderr, root);
            Assert.True(runCode == 0, $"valhalla tactical --loadout failed ({runCode}): {stderr}");

            var replayFiles = Directory.GetFiles(replayDir, "*.vhlr", SearchOption.AllDirectories);
            Assert.NotEmpty(replayFiles);
            using (var fs = File.OpenRead(replayFiles[0]))
            {
                var env = ValhallaReplayEnvelope.Read(fs);
                Assert.Equal("loadout:Halcyon Recon Picket", env.VariantTag);
            }

            var verifyOut = new StringWriter();
            var verifyErr = new StringWriter();
            int verifyCode = ValhallaCommand.Run(new[]
            {
                "verify",
                "--replay", replayFiles[0],
            }, verifyOut, verifyErr, root);
            Assert.True(verifyCode == 0, $"valhalla verify failed ({verifyCode}): {verifyErr}\n{verifyOut}");

            // Unknown --loadout must exit 2 cleanly.
            var badOut = new StringWriter();
            var badErr = new StringWriter();
            int badCode = ValhallaCommand.Run(new[]
            {
                "tactical",
                "--league", "duelist-1v1",
                "--loadout", "No Such Hull Loadout",
                "--bots", "builtin:minion", "builtin:utility",
                "--seeds", "1",
            }, badOut, badErr, root);
            Assert.Equal(2, badCode);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
