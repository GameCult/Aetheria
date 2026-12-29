using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using GameCult.Valhalla;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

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
        "Barnacle Leech",
        "Bullhead Ordnance Tender",
        "Conch Relay",
        "Halcyon Cutwater",
        "Magen Escort",
        "Naga-Vayu",
        "Nautilus Dredger",
        "Scarab Heavy Corvette",
    };

    private static readonly string[] NewLoadoutNames =
    {
        "Barnacle Ambush Cutter",
        "Bullhead Missile Tender",
        "Conch Fast Courier",
        "Halcyon Recon Picket",
        "Magen Fleet Escort",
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
            Assert.NotEmpty(ship.CargoBays);

            // Every authored default loadout must equip a TargetingSystemData module so FireControl
            // does not collapse to unaided floors (Acc=0.05, Res=1.0, Prec=0.30).
            var targeting = ship.GetBehavior<TargetingSystem>();
            Assert.NotNull(targeting);
            Assert.Contains(loadout.Slots, s =>
                cache.Get<EquippableItemData>(s.Design.Key)?.Behaviors.OfType<TargetingSystemData>().Any() == true);

            foreach (var weapon in ship.Weapons)
            {
                if (weapon.WeaponData.AmmoType.IsSet())
                {
                    Assert.True(weapon.Reserve > 0,
                        $"{loadoutName} weapon '{weapon.Item.Data.Name}' has zero reserve ammo despite stockAmmunition: true.");
                }
            }

            zone.Admit(ship, piloted: false);
            zone.Update(0f); // warm-up equipment stats
            Assert.True(targeting.Item.Active.Value,
                $"{loadoutName} TargetingSystem '{targeting.Item.Data.Name}' is not active after warm-up (Online={targeting.Item.Online.Value}, PowerSupply={targeting.Item.PowerSupply:0.###}).");
            Assert.True(FireControl.Accuracy(ship) > settings.UnaidedAccuracy,
                $"{loadoutName} FireControl.Accuracy={FireControl.Accuracy(ship):0.###} did not exceed UnaidedAccuracy={settings.UnaidedAccuracy:0.###} (PowerSupply={targeting.Item.PowerSupply:0.###}).");
            Assert.True(FireControl.Resolution(ship) > 1f,
                $"{loadoutName} FireControl.Resolution={FireControl.Resolution(ship):0.###} did not exceed unaided 1.0.");
            Assert.True(FireControl.Precision(ship) > settings.UnaidedPrecision,
                $"{loadoutName} FireControl.Precision={FireControl.Precision(ship):0.###} did not exceed UnaidedPrecision={settings.UnaidedPrecision:0.###}.");
            var startPos = ship.Position;
            var startDir = ship.Direction;

            // Command forward thrust for 60 ticks (1 sim second) under real reactor power (no FreeThrusterPower),
            // then yaw turn for 30 ticks.
            ship.MovementDirection = new float2(0f, 1f);
            ship.Turn = 0f;
            for (int tick = 0; tick < 60; tick++)
            {
                zone.Update((float)SimClock.GameStep);
            }

            float moved = length(ship.Position.xz - startPos.xz);
            Assert.True(moved > 0.25f, $"{loadoutName} failed to accelerate under real-power forward thrust (moved={moved:0.###}).");
            Assert.True(targeting.Item.Active.Value && targeting.Item.PowerSupply >= 0.99f,
                $"{loadoutName} TargetingSystem '{targeting.Item.Data.Name}' browned out under forward thrust (Active={targeting.Item.Active.Value}, PowerSupply={targeting.Item.PowerSupply:0.###}).");
            float minWeaponPower = ship.Weapons.Min(w => w.Item.PowerSupply);
            Assert.True(minWeaponPower >= 0.99f,
                $"{loadoutName} weapons browned out under forward thrust (minWeaponPower={minWeaponPower:0.###}).");

            ship.MovementDirection = float2.zero;
            ship.Turn = 1f;
            for (int tick = 0; tick < 30; tick++)
            {
                zone.Update((float)SimClock.GameStep);
            }

            float turned = MathF.Abs(ship.Direction.x - startDir.x) + MathF.Abs(ship.Direction.y - startDir.y);
            Assert.True(turned > 0.01f, $"{loadoutName} failed to turn under real-power yaw command (turned={turned:0.###}).");
        }
    }

    [Fact]
    public void AllEightExportedGlbsHaveZeroInvertedOrDegenerateTriangles()
    {
        var root = TestCatalog.FindRepoRoot();
        var modsRoot = Path.Combine(root, "GameData", "Mods");
        using var cache = TestCatalog.OpenReadOnly();

        foreach (var hullName in NewHullNames)
        {
            var hull = Assert.Single(cache.GetAll<HullData>(), h => h.Name == hullName);
            var pkg = ShipModCatalog.PackageOf(cache, hull, modsRoot);
            Assert.NotNull(pkg);
            var glbPath = Path.Combine(modsRoot, pkg.Visual.Id, "ship.glb");
            Assert.True(File.Exists(glbPath), $"Missing GLB at {glbPath}");

            var bytes = File.ReadAllBytes(glbPath);
            Assert.True(bytes.Length >= 20);
            Assert.Equal(0x46546C67u, BitConverter.ToUInt32(bytes, 0)); // "glTF"
            Assert.Equal(2u, BitConverter.ToUInt32(bytes, 4));

            int offset = 12;
            string jsonText = null;
            byte[] binChunk = null;
            while (offset + 8 <= bytes.Length)
            {
                int chunkLen = BitConverter.ToInt32(bytes, offset);
                uint chunkType = BitConverter.ToUInt32(bytes, offset + 4);
                offset += 8;
                if (chunkType == 0x4E4F534Au)
                    jsonText = System.Text.Encoding.UTF8.GetString(bytes, offset, chunkLen).TrimEnd('\0', ' ');
                else if (chunkType == 0x004E4942u)
                    binChunk = bytes.AsSpan(offset, chunkLen).ToArray();
                offset += chunkLen;
            }

            Assert.NotNull(jsonText);
            Assert.NotNull(binChunk);

            using var doc = JsonDocument.Parse(jsonText);
            var rootElem = doc.RootElement;
            var nodes = rootElem.GetProperty("nodes");
            var meshes = rootElem.GetProperty("meshes");
            var accessors = rootElem.GetProperty("accessors");
            var bufferViews = rootElem.GetProperty("bufferViews");

            float3[] ReadVec3(int accessorIdx)
            {
                var acc = accessors[accessorIdx];
                var bv = bufferViews[acc.GetProperty("bufferView").GetInt32()];
                int byteOffset = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
                int count = acc.GetProperty("count").GetInt32();
                var result = new float3[count];
                for (int i = 0; i < count; i++)
                {
                    int p = byteOffset + i * 12;
                    result[i] = new float3(
                        BitConverter.ToSingle(binChunk, p),
                        BitConverter.ToSingle(binChunk, p + 4),
                        BitConverter.ToSingle(binChunk, p + 8));
                }
                return result;
            }

            int[] ReadIndices(int accessorIdx)
            {
                var acc = accessors[accessorIdx];
                var bv = bufferViews[acc.GetProperty("bufferView").GetInt32()];
                int byteOffset = bv.TryGetProperty("byteOffset", out var bo) ? bo.GetInt32() : 0;
                int count = acc.GetProperty("count").GetInt32();
                int compType = acc.GetProperty("componentType").GetInt32();
                var result = new int[count];
                for (int i = 0; i < count; i++)
                {
                    result[i] = compType == 5123
                        ? BitConverter.ToUInt16(binChunk, byteOffset + i * 2)
                        : (int)BitConverter.ToUInt32(binChunk, byteOffset + i * 4);
                }
                return result;
            }

            var checkedNodes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in nodes.EnumerateArray())
            {
                if (!node.TryGetProperty("mesh", out var meshProp)) continue;
                var nodeName = node.GetProperty("name").GetString();
                checkedNodes.Add(nodeName);
                var mesh = meshes[meshProp.GetInt32()];

                foreach (var prim in mesh.GetProperty("primitives").EnumerateArray())
                {
                    var attrs = prim.GetProperty("attributes");
                    var positions = ReadVec3(attrs.GetProperty("POSITION").GetInt32());
                    var normals = ReadVec3(attrs.GetProperty("NORMAL").GetInt32());
                    var indices = ReadIndices(prim.GetProperty("indices").GetInt32());
                    Assert.True(indices.Length >= 3 && indices.Length % 3 == 0,
                        $"{pkg.Visual.Id}/{nodeName} has invalid index count {indices.Length}.");

                    int inverted = 0;
                    int degenerate = 0;
                    for (int t = 0; t < indices.Length; t += 3)
                    {
                        var p0 = positions[indices[t]];
                        var p1 = positions[indices[t + 1]];
                        var p2 = positions[indices[t + 2]];
                        var face = cross(p1 - p0, p2 - p0);
                        float faceLen = length(face);
                        if (faceLen <= 1e-6f)
                        {
                            degenerate++;
                            continue;
                        }
                        var avgN = normals[indices[t]] + normals[indices[t + 1]] + normals[indices[t + 2]];
                        float avgLen = length(avgN);
                        Assert.True(avgLen > 1e-6f, $"{pkg.Visual.Id}/{nodeName} tri {t / 3} has zero average vertex normal.");
                        float alignment = dot(face / faceLen, avgN / avgLen);
                        if (alignment <= 0.5f) inverted++;
                    }

                    Assert.Equal(0, degenerate);
                    Assert.Equal(0, inverted);
                }
            }

            Assert.Contains("map", checkedNodes);
            Assert.Contains("collider", checkedNodes);
        }
    }

    [Fact]
    public void NewCombatHullsHaveCalibratedCrossSectionAndEngageInDuelistLeague()
    {
        var root = TestCatalog.FindRepoRoot();
        using var cache = TestCatalog.OpenReadOnly();

        var longinus = Assert.Single(cache.GetAll<HullData>(), h => h.Name == "Longinus");
        var djinni = Assert.Single(cache.GetAll<HullData>(), h => h.Name == "Djinni");
        var longinusCs = longinus.Behaviors.OfType<ReflectorData>().Single().CrossSection;
        var djinniCs = djinni.Behaviors.OfType<ReflectorData>().Single().CrossSection;

        var halcyon = Assert.Single(cache.GetAll<HullData>(), h => h.Name == "Halcyon Cutwater");
        var nautilus = Assert.Single(cache.GetAll<HullData>(), h => h.Name == "Nautilus Dredger");
        var halcyonCs = halcyon.Behaviors.OfType<ReflectorData>().Single().CrossSection;
        var nautilusCs = nautilus.Behaviors.OfType<ReflectorData>().Single().CrossSection;

        // Stealth picket is genuinely quieter than Longinus, while heavy barge scales above Djinni.
        Assert.True(halcyonCs.Min < longinusCs.Min && halcyonCs.Max < longinusCs.Max,
            $"Halcyon Cutwater ({halcyonCs.Max}..{halcyonCs.Min}) should be stealthier than Longinus ({longinusCs.Max}..{longinusCs.Min}).");
        Assert.True(nautilusCs.Min > djinniCs.Min && nautilusCs.Max > djinniCs.Max,
            $"Nautilus Dredger ({nautilusCs.Max}..{nautilusCs.Min}) should have larger RCS than Djinni ({djinniCs.Max}..{djinniCs.Min}).");

        foreach (var hullName in NewHullNames)
        {
            var hull = Assert.Single(cache.GetAll<HullData>(), h => h.Name == hullName);
            var cs = hull.Behaviors.OfType<ReflectorData>().Single().CrossSection;
            Assert.True(cs.Max >= 80f && cs.Min >= 200f,
                $"{hullName} CrossSection ({cs.Max}..{cs.Min}) is underscaled below Aetheria's calibrated hull range.");
        }

        // Verify all 6 combat loadouts detect and engage with non-zero AetheriaMinionBrain fire/hits
        // at DuelistLeague's default 220m separation (no BaseSeparation override).
        var combatLoadouts = new[]
        {
            "Naga-Vayu Interceptor",
            "Halcyon Recon Picket",
            "Barnacle Ambush Cutter",
            "Bullhead Missile Tender",
            "Magen Fleet Escort",
            "Scarab Broadside Corvette",
        };

        using var assets = AetheriaArenaAssets.Load(root);
        foreach (var loadoutName in combatLoadouts)
        {
            var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 30.0, LoadoutName = loadoutName });
            var cfg = league.CreateVerseConfig("test-rev", assets.CatalogRev, HostDeterminismClass.Current());
            double minionShotsHit = 0;
            double minionRawDamage = 0;

            foreach (int seed in new[] { 1, 2, 3 })
            {
                using var host = new AetheriaTacticalHost(assets, league, cfg);
                var fixture = new MatchFixture(0, league.LeagueId, seed: seed, variantTag: "loadout:" + loadoutName,
                    league.Roster.Sides.ToArray(), new[] { "minion-0", "minion-1" });
                var res = ValhallaMatchRunner.Run(
                    host,
                    fixture,
                    new IEinherjarBrain[] { AetheriaMinionBrain.Instance, AetheriaMinionBrain.Instance },
                    captureReplay: false);

                minionShotsHit += res.SideResults[0].Metrics["shots_hit"] + res.SideResults[1].Metrics["shots_hit"];
                minionRawDamage += res.SideResults[0].Metrics["raw_damage_dealt"] + res.SideResults[1].Metrics["raw_damage_dealt"];
                if (minionShotsHit > 0 && minionRawDamage > 0) break;
            }

            Assert.True(minionShotsHit > 0 && minionRawDamage > 0,
                $"{loadoutName} failed to fire/hit with AetheriaMinionBrain at default 220m separation across seeds 1..3 (shots_hit={minionShotsHit}, raw_damage={minionRawDamage}).");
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
            new EscortLeague(new EscortOptions { MaxSimSeconds = 3.0, LoadoutName = "Magen Fleet Escort" }),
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
