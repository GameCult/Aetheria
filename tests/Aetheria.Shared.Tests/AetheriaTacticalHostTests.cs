using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using CultMath;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using GameCult.Einherjar.Policy;
using GameCult.Valhalla;
using GameCult.Valhalla.Host.Einherjar;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using int2 = CultMath.int2;

public sealed class ArenaAssetsFixture : IDisposable
{
    public AetheriaArenaAssets Assets { get; }

    public ArenaAssetsFixture()
    {
        Assets = AetheriaArenaAssets.Load(TestCatalog.FindRepoRoot());
    }

    public void Dispose() => Assets.Dispose();
}

public sealed class AetheriaTacticalHostTests : IClassFixture<ArenaAssetsFixture>
{
    private const string CodeRev = "cut-v3a-test";
    private const string PolicyDslSource = @"
policy ""tactical_v3a_dsl"":
    rule escape_storm(when=zone.active and (zone.signed_dist <= 5.0 or zone.urgency >= 0.65)):
        move_to((0, 0, 0), speed_scale=1.0, fire_policy=opportunistic, reason_code=10)
    rule fight(when=best_hostile.exists):
        engage_target(best_hostile, 140.0, fire_when_aligned, 0.9, 1.0, 20)
    rule scavenge(when=nearest_loot.exists):
        loot_nearest(any, nearest_loot, (0, 0, 0), 0.9, opportunistic, 30)
    rule wait:
        hold(fire_policy=hold_fire, reason_code=40)
";

    private readonly AetheriaArenaAssets _assets;

    public AetheriaTacticalHostTests(ArenaAssetsFixture fixture)
    {
        _assets = fixture.Assets;
    }

    private VerseConfig CreateConfig(ITacticalLeague league, double cpuBudgetMs = 0.0, CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory)
    {
        return league.CreateVerseConfig(
            CodeRev,
            _assets.CatalogRev,
            HostDeterminismClass.Current(),
            cpuBudgetMs,
            cpuPolicy);
    }

    [Fact]
    public void TacticalHost_Duelist_Determinism_AndSeedZeroDistinct()
    {
        var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 12.0 });
        var config = CreateConfig(league);

        var fixtureA = new MatchFixture(0, "duel-smoke", seed: 0, variantTag: "v0", league.Roster.Sides.ToArray(), new[] { "botA", "botB" });
        var fixtureB = new MatchFixture(0, "duel-smoke", seed: 0, variantTag: "v0", league.Roster.Sides.ToArray(), new[] { "botA", "botB" });
        var fixtureSeed1 = new MatchFixture(1, "duel-smoke", seed: 1, variantTag: "v0", league.Roster.Sides.ToArray(), new[] { "botA", "botB" });

        using var host1 = new AetheriaTacticalHost(_assets, league, config);
        var res1 = ValhallaMatchRunner.Run(
            host1,
            fixtureA,
            new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() },
            captureReplay: true);

        uint seedZeroDerived = host1.ArenaSeed;
        Assert.True(seedZeroDerived != 0u);

        using var host2 = new AetheriaTacticalHost(_assets, league, config);
        var res2 = ValhallaMatchRunner.Run(
            host2,
            fixtureB,
            new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() },
            captureReplay: true);

        Assert.Equal(res1.TickCount, res2.TickCount);
        Assert.Equal(res1.FinalDigest, res2.FinalDigest);
        Assert.NotNull(res1.Replay);
        Assert.NotNull(res2.Replay);
        Assert.Equal(res1.Replay.CommandFrames.Count, res2.Replay.CommandFrames.Count);
        for (int i = 0; i < res1.Replay.CommandFrames.Count; i++)
        {
            Assert.Equal(res1.Replay.CommandFrames[i], res2.Replay.CommandFrames[i]);
        }

        using var hostSeed1 = new AetheriaTacticalHost(_assets, league, config);
        var resSeed1 = ValhallaMatchRunner.Run(
            hostSeed1,
            fixtureSeed1,
            new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() },
            captureReplay: true);

        Assert.NotEqual(seedZeroDerived, hostSeed1.ArenaSeed);
        Assert.NotEqual(res1.FinalDigest, resSeed1.FinalDigest);
    }

    [Fact]
    public void TacticalHost_Duelist_RebindSide_AndMinionBaseline()
    {
        var league = new RebindProbeLeague(maxSimSeconds: 5.0);
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "rebind-probe", seed: 42, variantTag: "", league.Roster.Sides.ToArray(), new[] { "minion0", "utility1" });

        using var host = new AetheriaTacticalHost(_assets, league, config);
        var result = ValhallaMatchRunner.Run(
            host,
            fixture,
            new IEinherjarBrain[] { AetheriaMinionBrain.Instance, new UtilityEinherjarBrain() },
            captureReplay: true);

        Assert.True(league.RebindSucceeded);
        Assert.True(result.TickCount > 0);
        Assert.True(result.SideResults[0].DecisionCalls > 0);
        Assert.True(result.SideResults[1].DecisionCalls > 0);
        Assert.Equal(12, result.SideResults[0].Metrics.Count);

        // Verify Zone.RebindSide refuses a ship once a side driver is attached (side 1 uses EinheriSideDriver).
        var side1Ships = host.Zone.Entities.OfType<Ship>().Where(s => ReferenceEquals(s.Faction, host.Zone.Entities.OfType<Ship>().Last().Faction)).ToArray();
        if (side1Ships.Length > 0)
        {
            Assert.Throws<InvalidOperationException>(() => host.Zone.RebindSide(side1Ships[0], new Faction { Name = "Other" }));
        }

        // Verify Minion emitted kind=1 (MinionPostApply) command frames.
        Assert.NotNull(result.Replay);
        var side0Frames = result.Replay.CommandFrames.Where(f => f.SideId == 0).ToArray();
        Assert.NotEmpty(side0Frames);
        using var ms = new MemoryStream(side0Frames[0].Payload);
        using var br = new BinaryReader(ms, Encoding.UTF8);
        Assert.Equal("aetheria.tactical.cmd.v1", br.ReadString());
        Assert.Equal(0, br.ReadInt32());
        Assert.Equal(1, br.ReadInt32());
        br.ReadInt32(); // actorOrdinal
        Assert.Equal((byte)1, br.ReadByte());
    }

    [Fact]
    public void TacticalHost_Duelist_SensorIsolation_AndMutualHostility()
    {
        // First test out-of-range sensor isolation: place ships 10000m apart so neither can sense the other.
        var farLeague = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 1.0, BaseSeparation = 10000f });
        var farConfig = CreateConfig(farLeague);
        var farFixture = new MatchFixture(0, "far-iso", seed: 7, variantTag: "", farLeague.Roster.Sides.ToArray(), new[] { "probe0", "probe1" });

        var spy0 = new RecordingBrain();
        var spy1 = new RecordingBrain();
        using (var farHost = new AetheriaTacticalHost(_assets, farLeague, farConfig))
        {
            ValhallaMatchRunner.Run(farHost, farFixture, new IEinherjarBrain[] { spy0, spy1 });

            var ships = farHost.Zone.Entities.OfType<Ship>().ToArray();
            Assert.Equal(2, ships.Length);
            Assert.True(ships[0].IsHostileTo(ships[1]));
            Assert.True(ships[1].IsHostileTo(ships[0]));

            // Neither PilotView or EinheriObservation saw any enemy contact at 10000m separation.
            Assert.Equal(0, spy0.MaxHostilesObserved);
            Assert.Equal(0, spy1.MaxHostilesObserved);
        }

        // Now verify close range triggers mutual hostility & engagement.
        var closeLeague = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 20.0, BaseSeparation = 160f });
        var closeConfig = CreateConfig(closeLeague);
        var closeFixture = new MatchFixture(0, "close-engage", seed: 11, variantTag: "", closeLeague.Roster.Sides.ToArray(), new[] { "util", "goap" });

        using var closeHost = new AetheriaTacticalHost(_assets, closeLeague, closeConfig);
        var res = ValhallaMatchRunner.Run(
            closeHost,
            closeFixture,
            new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() });

        double totalShotsHit = res.SideResults[0].Metrics["shots_hit"] + res.SideResults[1].Metrics["shots_hit"];
        double totalRawDamage = res.SideResults[0].Metrics["raw_damage_dealt"] + res.SideResults[1].Metrics["raw_damage_dealt"];
        Assert.True(totalShotsHit > 0 || totalRawDamage > 0, $"Expected close duel engagement: shots_hit={totalShotsHit}, raw_damage={totalRawDamage}");
    }

    [Fact]
    public void TacticalHost_BattleRoyale_4SideFfa_LootLifetime_AndNeutralMines()
    {
        float originalLifetime = _assets.GameplaySettings.FloatingItemLifetime;

        var options = new BattleRoyaleOptions();
        var league = new BattleRoyaleLeague(options);
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "br-stage", seed: 101, variantTag: "", league.Roster.Sides.ToArray(), new[] { "b0", "b1", "b2", "b3" });

        using var host = new AetheriaTacticalHost(_assets, league, config);
        host.InitializeForFixture(
            fixture,
            new IEinherjarBrain[]
            {
                new UtilityEinherjarBrain(),
                new GoapEinherjarBrain(),
                new BehaviorTreeEinherjarBrain(),
                new UtilityEinherjarBrain()
            });

        var ships = host.Zone.Entities.OfType<Ship>().ToArray();
        Assert.Equal(4, ships.Length);

        for (int a = 0; a < ships.Length; a++)
        {
            for (int b = 0; b < ships.Length; b++)
            {
                if (a == b) continue;
                Assert.True(ships[a].IsHostileTo(ships[b]));
            }

            // MinObstacleClearance check vs planets and orbital stations
            float2 pos = ships[a].Position.xz;
            foreach (var planet in host.Zone.PlanetInstances.Values)
            {
                Assert.True(length(pos - planet.Orbit.Position) >= planet.BodyRadius + options.MinObstacleClearance - 1e-3f);
            }
            foreach (var orbital in host.Zone.Entities.OfType<OrbitalEntity>())
            {
                float r = orbital.HullData != null
                    ? max(orbital.HullData.Shape.Width, orbital.HullData.Shape.Height) *
                      _assets.GameplaySettings.SchematicCellSize * 0.5f
                    : 20f;
                Assert.True(length(pos - orbital.Position.xz) >= r + options.MinObstacleClearance - 1e-3f);
            }
        }

        // Verify 8 FloatingItems with Lifetime == MaxSimSeconds without mutating GameplaySettings
        Assert.Equal(8, host.Zone.FloatingItems.Count);
        foreach (var floater in host.Zone.FloatingItems)
        {
            Assert.Equal((float)options.MaxSimSeconds, floater.Lifetime);
        }
        Assert.Equal(originalLifetime, _assets.GameplaySettings.FloatingItemLifetime);

        // Verify 4 neutral Mines with unique non-zero Id and pinned payload fields
        Assert.Equal(4, host.Zone.Mines.Count);
        var mineIds = new HashSet<uint>();
        foreach (var mine in host.Zone.Mines)
        {
            Assert.True(mine.Id.Value > 0);
            Assert.True(mineIds.Add(mine.Id.Value));
            Assert.Null(mine.Layer);
            Assert.Null(mine.LayerFaction);
            Assert.Equal(options.MineArmingDelaySec, mine.ArmingDelay);
            Assert.Equal(options.MineFuseDelaySec, mine.FuseDelay);
            Assert.Equal(options.MineLifetimeSec, mine.Lifetime);
            Assert.Equal(options.MineBlastRadius, mine.BlastRadius);
            Assert.Equal(options.MineDamage, mine.Damage);
            Assert.Equal(options.MineDamageType, mine.DamageType);
        }
    }

    [Fact]
    public void TacticalHost_BattleRoyale_StormRing_HeatsExteriorCellsAndKillsStationaryShip()
    {
        var options = new BattleRoyaleOptions
        {
            SideCount = 2,
            InitialSafeRadius = 150f,
            FinalSafeRadius = 50f,
            ShrinkStartSec = 30.0,
            ShrinkEndSec = 60.0,
            MaxSimSeconds = 30.0
        };
        var league = new StormTestLeague(options);
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "storm-probe", seed: 202, variantTag: "", league.Roster.Sides.ToArray(), new[] { "stationary", "escaper" });

        var stationaryBrain = new RecordingBrain(); // Holds outside safe radius
        var escaperBrain = new StormEscapeBrain();  // Flies along obs.Zone.EscapeDirection

        using var host = new AetheriaTacticalHost(_assets, league, config);
        host.InitializeForFixture(fixture, new IEinherjarBrain[] { stationaryBrain, escaperBrain });

        var ships = host.Zone.Entities.OfType<Ship>().OrderBy(s => s.Position.x).ToArray();
        Ship stationaryShip = league.StationaryShip;
        Ship escaperShip = league.EscaperShip;
        double initialCockpitTemp = stationaryShip.Cockpit.Temperature;

        bool stationaryDiedByHeatstroke = false;
        CauseOfDeath? observedCause = null;
        using var deathSub = stationaryShip.Death.Subscribe(c => observedCause = c);

        int maxTicks = (int)Math.Ceiling(options.StormDeathWindowSec / options.FixedDt);
        for (int t = 0; t < maxTicks && !host.IsCompleted; t++)
        {
            host.Step(options.FixedDt);
            if (!host.Zone.Entities.Contains(stationaryShip))
            {
                stationaryDiedByHeatstroke = true;
                break;
            }
        }

        Assert.True(stationaryBrain.LastObservedZone.HasActiveZone);
        Assert.True(stationaryBrain.LastObservedZone.SignedDistanceToEdge <= 0f);
        Assert.Equal(0f, stationaryBrain.LastObservedZone.EscapeDirection.Y);
        Assert.True(stationaryShip.Cockpit.Temperature > initialCockpitTemp);

        Assert.True(stationaryDiedByHeatstroke, $"Stationary ship did not die within {options.StormDeathWindowSec}s; final Heatstroke={stationaryShip.Heatstroke}, CockpitTemp={stationaryShip.Cockpit.Temperature}");
        Assert.Equal(CauseOfDeath.Heatstroke, observedCause);
        Assert.True(host.Zone.Entities.Contains(escaperShip), "Retreating ship should survive storm ring.");

        var m0 = host.ReadMetrics(0);
        Assert.True(m0["storm_ticks"] > 0);
        Assert.True(m0["heatstroke_max"] > 0.99);
        Assert.Equal(0.0, host.ReadMetrics(1)["eliminations"]);

        // Also verify active shrinking across ShrinkStartSec < ShrinkEndSec < MaxSimSeconds.
        var ringOpts = new BattleRoyaleOptions(); // ShrinkStartSec=15, ShrinkEndSec=95, MaxSimSeconds=120
        var ring = new BattleRoyaleStormRing(ringOpts);
        Assert.True(ringOpts.ShrinkStartSec < ringOpts.ShrinkEndSec);
        Assert.True(ringOpts.ShrinkEndSec < ringOpts.MaxSimSeconds);
        Assert.Equal(ringOpts.InitialSafeRadius, ring.GetSafeRadius(0.0));
        Assert.Equal((byte)0, ring.GetPhase(0.0));
        Assert.False(ring.IsStormActive(0.0));
        float midRadius = ring.GetSafeRadius(55.0);
        Assert.Equal((ringOpts.InitialSafeRadius + ringOpts.FinalSafeRadius) * 0.5f, midRadius, precision: 3);
        Assert.Equal((byte)1, ring.GetPhase(55.0));
        Assert.True(ring.IsStormActive(55.0));
        Assert.Equal(ringOpts.FinalSafeRadius, ring.GetSafeRadius(100.0));
        Assert.Equal((byte)2, ring.GetPhase(100.0));
    }

    [Fact]
    public void TacticalHost_Metrics_DeferredDeathPairing_FusedPartition_AndSingleSidedArmor()
    {
        // Case A: Non-fused direct hit kill + single-sided OuterArmor delta + 12 ReadMetrics keys + ties (1,1,3)
        var league = new MetricsProbeLeague(MetricsProbeMode.NonFusedAndSingleSidedArmor);
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "metrics-nonfused", seed: 301, variantTag: "", league.Roster.Sides.ToArray(), new[] { "shooter", "victim" });

        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            host.InitializeForFixture(fixture, new IEinherjarBrain[] { new RawFireBrain(), new RecordingBrain() });

            double expectedVictimOuterArmorDrop = 0.0;
            float prevArmor = SumOuterArmor(league.VictimShip);
            for (int t = 0; t < 180 && !host.IsCompleted; t++)
            {
                host.Step(league.FixedDt);
                float currArmor = SumOuterArmor(league.VictimShip);
                if (prevArmor > currArmor)
                    expectedVictimOuterArmorDrop += prevArmor - currArmor;
                prevArmor = currArmor;
                if (!host.Zone.Entities.Contains(league.VictimShip))
                    break;
            }

            Assert.False(host.Zone.Entities.Contains(league.VictimShip));
            var mShooter = host.ReadMetrics(0);
            var mVictim = host.ReadMetrics(1);

            string[] expectedKeys =
            {
                "alive_units", "survival_time_s", "eliminations", "loot_collected",
                "raw_damage_dealt", "hull_damage_taken", "armor_delta_taken", "shots_hit",
                "remaining_armor_ratio", "heatstroke_max", "storm_ticks", "forfeited"
            };
            Assert.Equal(12, mShooter.Count);
            foreach (string key in expectedKeys)
            {
                Assert.True(mShooter.ContainsKey(key), $"Missing metric key '{key}'");
                Assert.True(mVictim.ContainsKey(key), $"Missing metric key '{key}'");
            }

            Assert.Equal(1.0, mShooter["eliminations"]);
            Assert.True(mShooter["shots_hit"] >= 1.0);
            Assert.True(mShooter["raw_damage_dealt"] > 0.0);
            Assert.Equal(expectedVictimOuterArmorDrop, mVictim["armor_delta_taken"], precision: 2);
            Assert.True(mVictim["hull_damage_taken"] > 0.0);
            Assert.Equal(0.0, mVictim["remaining_armor_ratio"]);
        }

        // Case B: Fused missile kill (credits strictly once in BlastDetonated, zero double count from ShotResolved)
        var fusedLeague = new MetricsProbeLeague(MetricsProbeMode.FusedBlastKill);
        var fusedConfig = CreateConfig(fusedLeague);
        var fusedFixture = new MatchFixture(0, "metrics-fused", seed: 302, variantTag: "", fusedLeague.Roster.Sides.ToArray(), new[] { "shooter", "victim" });

        using (var host = new AetheriaTacticalHost(_assets, fusedLeague, fusedConfig))
        {
            host.InitializeForFixture(fusedFixture, new IEinherjarBrain[] { new RecordingBrain(), new RecordingBrain() });

            double blastDamage = 0.0;
            using var sub = host.Zone.BlastDetonated.Subscribe(det => blastDamage += det.Damage);

            // Step once so PowerBus and Sensor settle before manual FireControl.Fire.
            host.Step(fusedLeague.FixedDt);

            // Fire one fused shot from Shooter -> Victim directly via FireControl.Fire + Step
            var weapon = fusedLeague.ShooterShip.Weapons.First(w => FireControl.FuseOf(w.Item, out _) != null);
            fusedLeague.ShooterShip.SetTarget(new TargetRef(fusedLeague.VictimShip));
            fusedLeague.ShooterShip.EntityInfoGathered[fusedLeague.VictimShip] = 1f;
            float2 dir = normalize(fusedLeague.VictimShip.Position.xz - fusedLeague.ShooterShip.Position.xz);
            fusedLeague.ShooterShip.Direction = dir;
            fusedLeague.ShooterShip.Aim = float3(dir.x, 0f, dir.y);
            FireControl.Fire(weapon, weapon.Item, fusedLeague.ShooterShip, damageOverride: 5000f);

            for (int t = 0; t < 120 && !host.IsCompleted; t++)
            {
                host.Step(fusedLeague.FixedDt);
            }

            Assert.False(host.Zone.Entities.Contains(fusedLeague.VictimShip));
            var mShooter = host.ReadMetrics(0);
            Assert.Equal(1.0, mShooter["eliminations"]);
            Assert.True(blastDamage > 0.0);
            Assert.Equal(blastDamage, mShooter["raw_damage_dealt"], precision: 3);
        }

        // Case C: Neutral mine kill clears prior _lastAttacker and credits 0
        var mineLeague = new MetricsProbeLeague(MetricsProbeMode.NeutralMineKill);
        var mineConfig = CreateConfig(mineLeague);
        var mineFixture = new MatchFixture(0, "metrics-mine", seed: 303, variantTag: "", mineLeague.Roster.Sides.ToArray(), new[] { "shooter", "victim" });

        using (var host = new AetheriaTacticalHost(_assets, mineLeague, mineConfig))
        {
            host.InitializeForFixture(mineFixture, new IEinherjarBrain[] { new RecordingBrain(), new RecordingBrain() });

            // First land a non-lethal hit from Shooter onto Victim so _lastAttacker[Victim] == 0
            var laser = mineLeague.ShooterShip.Weapons.First(w => FireControl.FuseOf(w.Item, out _) == null);
            mineLeague.ShooterShip.SetTarget(new TargetRef(mineLeague.VictimShip));
            mineLeague.ShooterShip.EntityInfoGathered[mineLeague.VictimShip] = 1f;
            float2 dir = normalize(mineLeague.VictimShip.Position.xz - mineLeague.ShooterShip.Position.xz);
            mineLeague.ShooterShip.Direction = dir;
            mineLeague.ShooterShip.Aim = float3(dir.x, 0f, dir.y);
            FireControl.Fire(laser, laser.Item, mineLeague.ShooterShip);

            for (int t = 0; t < 40; t++)
                host.Step(mineLeague.FixedDt);

            Assert.True(host.Zone.Entities.Contains(mineLeague.VictimShip));

            // Lay lethal neutral mine right under VictimShip
            host.Zone.Lay(new Mine
            {
                Id = host.Zone.NextBodyId(),
                Body = new KinematicBody { Position = mineLeague.VictimShip.Position.xz },
                ArmingDelay = 0f,
                FuseDelay = 0f,
                Lifetime = 30f,
                BlastRadius = 15f,
                Damage = 50000f,
                DamageType = DamageType.Thermal,
                Layer = null,
                LayerFaction = null
            });

            for (int t = 0; t < 10 && !host.IsCompleted; t++)
                host.Step(mineLeague.FixedDt);

            Assert.False(host.Zone.Entities.Contains(mineLeague.VictimShip));
            Assert.Equal(0.0, host.ReadMetrics(0)["eliminations"]);
        }

        // Case D: Competition rank ties (1, 1, 3)
        var ranks = TacticalPlacementHelper.RankSides(new[]
        {
            new TacticalSideMetricsSnapshot(0, 1, 30.0, 2, 1, 100.0, 0.8, false),
            new TacticalSideMetricsSnapshot(1, 1, 30.0, 2, 1, 100.0, 0.8, false),
            new TacticalSideMetricsSnapshot(2, 0, 15.0, 0, 0, 20.0, 0.0, false)
        });
        Assert.Equal(new[] { 1, 1, 3 }, ranks);
    }

    [Fact]
    public void TacticalHost_ValhallaTournament_BuiltInsAndPolicyDsl_ParallelParity()
    {
        var dslRes = ValhallaPolicyDslCompiler.CompilePolicyDsl(PolicyDslSource, AetheriaSmartObjects.Ontology);

        var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 6.0 });
        var config = CreateConfig(league);

        var bots = new[] { "goap", "utility", "bt", "minion", "dsl" };
        var meta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
        {
            ["goap"] = new BotEntryMeta("goap", "default", SubmissionKind.BuiltIn, BotEntryMeta.ComputeBuiltInHash("goap")),
            ["utility"] = new BotEntryMeta("utility", "default", SubmissionKind.BuiltIn, BotEntryMeta.ComputeBuiltInHash("utility")),
            ["bt"] = new BotEntryMeta("bt", "default", SubmissionKind.BuiltIn, BotEntryMeta.ComputeBuiltInHash("bt")),
            ["minion"] = new BotEntryMeta("custom", "minion", SubmissionKind.BuiltIn, BotEntryMeta.ComputeBuiltInHash("minion")),
            ["dsl"] = new BotEntryMeta("policy", "dsl", SubmissionKind.PolicyDsl, dslRes.SourceSha256)
        };

        IEinherjarBrain MakeBrain(string botId) => botId switch
        {
            "goap" => new GoapEinherjarBrain(),
            "utility" => new UtilityEinherjarBrain(),
            "bt" => new BehaviorTreeEinherjarBrain(),
            "minion" => AetheriaMinionBrain.Instance,
            "dsl" => new EinherjarPolicyBrain(dslRes.Policy),
            _ => throw new ArgumentOutOfRangeException(nameof(botId))
        };

        var seeds = new[]
        {
            new ScenarioSeedSpec("duelist-1v1", 10),
            new ScenarioSeedSpec("duelist-1v1", 20)
        };
        var ts = new DateTimeOffset(2026, 12, 23, 5, 0, 0, TimeSpan.Zero);

        var seq = ValhallaTournamentRunner.Run(
            "tactical-seq",
            BenchmarkTrack.Quick,
            config,
            seeds,
            bots,
            meta,
            () => new AetheriaTacticalHost(_assets, league, config),
            MakeBrain,
            ts,
            mirrors: 2,
            captureReplays: false,
            maxParallelism: 1);

        var par = ValhallaTournamentRunner.Run(
            "tactical-par",
            BenchmarkTrack.Quick,
            config,
            seeds,
            bots,
            meta,
            () => new AetheriaTacticalHost(_assets, league, config),
            MakeBrain,
            ts,
            mirrors: 2,
            captureReplays: false,
            maxParallelism: 2);

        Assert.Equal(seq.Fixtures.Count, par.Fixtures.Count);
        for (int i = 0; i < seq.Fixtures.Count; i++)
        {
            Assert.NotEqual(MatchEndReason.Faulted, seq.Fixtures[i].EndReason);
            Assert.Equal(seq.Fixtures[i].EndReason, par.Fixtures[i].EndReason);
            Assert.Equal(seq.Fixtures[i].FinalDigest, par.Fixtures[i].FinalDigest);
        }

        Assert.Equal(seq.Leaderboard.Count, par.Leaderboard.Count);
        for (int i = 0; i < seq.Leaderboard.Count; i++)
        {
            Assert.Equal(seq.Leaderboard[i].BotId, par.Leaderboard[i].BotId);
            Assert.Equal(seq.Leaderboard[i].Wins, par.Leaderboard[i].Wins);
            Assert.Equal(seq.Leaderboard[i].Losses, par.Leaderboard[i].Losses);
            Assert.Equal(seq.Leaderboard[i].Draws, par.Leaderboard[i].Draws);
            Assert.Equal(seq.Leaderboard[i].ConservativeScore, par.Leaderboard[i].ConservativeScore);
            Assert.Equal(0, par.Leaderboard[i].Faulted);
        }
    }

    [Fact]
    public void TacticalHost_PolicyDsl_OntologyDigestMismatchRejected()
    {
        var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 5.0 });
        var badConfig = new VerseConfig(
            verseId: league.VerseId,
            revision: league.Revision,
            leagueId: league.LeagueId,
            codeRev: CodeRev,
            catalogRev: _assets.CatalogRev,
            hostClass: HostDeterminismClass.Current(),
            roster: league.Roster,
            maxSimSeconds: league.MaxSimSeconds,
            fixedDt: league.FixedDt,
            ontologyDigest: new string('0', 64));

        Assert.Throws<ArgumentException>(() => new AetheriaTacticalHost(_assets, league, badConfig));
    }

    [Fact]
    public void TacticalHost_ReplayVerifier_RoundTrip_FullDigestSensitivity_AndHostReuseDisposal()
    {
        var league = new BattleRoyaleLeague(new BattleRoyaleOptions { SideCount = 2, MaxSimSeconds = 3.0 });
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "replay-rt", seed: 77, variantTag: "rt", league.Roster.Sides.ToArray(), new[] { "u", "g" });

        ValhallaReplayEnvelope envelope;
        string scratchDir2;
        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            var run1 = ValhallaMatchRunner.Run(
                host,
                fixture,
                new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() },
                captureReplay: true);
            Assert.NotNull(run1.Replay);
            byte[] bytes = run1.Replay.ToBytes();
            envelope = ValhallaReplayEnvelope.Read(bytes);

            Zone zone1 = host.Zone;
            string scratchDir1 = host.MatchScratchDir;
            var zone1Ships = zone1.Entities.OfType<Ship>().ToArray();
            Assert.True(Directory.Exists(scratchDir1));
            Assert.True(zone1Ships.All(s => ((Subject<GrabEvent>)s.Capabilities.Grab).HasObservers));

            // Reuse the same host instance on a second fixture (disposing prior adapters, Rx subs, and OpenMatchCache)
            var fixture2 = new MatchFixture(1, "replay-rt", seed: 78, variantTag: "rt", league.Roster.Sides.ToArray(), new[] { "u", "g" });
            var run2 = ValhallaMatchRunner.Run(
                host,
                fixture2,
                new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() },
                captureReplay: true);

            Assert.False(Directory.Exists(scratchDir1));
            Assert.False(ReferenceEquals(zone1, host.Zone));
            Assert.False(zone1.BlastDetonated.HasObservers);
            Assert.False(zone1.ShotCommitted.HasObservers);
            Assert.False(zone1.ShotResolved.HasObservers);
            Assert.False(zone1.CargoGained.HasObservers);
            Assert.True(zone1Ships.All(s => !((Subject<GrabEvent>)s.Capabilities.Grab).HasObservers));

            // Firing a synthetic BlastDetonation on disposed zone1 must not leak into run2 metrics.
            double run2RawBefore = host.ReadMetrics(0)["raw_damage_dealt"];
            zone1.BlastDetonated.OnNext(new BlastDetonation(
                float2.zero, 50f, 999f, DamageType.Thermal, isMine: false,
                source: zone1Ships[0], target: zone1Ships[1],
                affectedEntities: new Entity[] { zone1Ships[1] },
                affectedChunks: Array.Empty<ChunkId>()));
            Assert.Equal(run2RawBefore, host.ReadMetrics(0)["raw_damage_dealt"]);
            Assert.NotEqual(run1.FinalDigest, run2.FinalDigest);

            scratchDir2 = host.MatchScratchDir;
            Assert.True(Directory.Exists(scratchDir2));
        }

        Assert.False(Directory.Exists(scratchDir2));

        // Verify round-trip against fresh host
        using (var verifyHost = new AetheriaTacticalHost(_assets, league, config))
        {
            var vr = ValhallaReplayVerifier.Verify(
                envelope,
                verifyHost,
                fixture,
                new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() });
            Assert.True(vr.IsMatch, vr.MismatchReason ?? string.Empty);
        }

        // Flipping a command byte diverges
        var badCmdFrames = envelope.CommandFrames.ToArray();
        byte[] flippedPayload = (byte[])badCmdFrames[0].Payload.Clone();
        flippedPayload[flippedPayload.Length - 1] ^= 0x01;
        badCmdFrames[0] = new ReplayCommandFrame(badCmdFrames[0].Tick, badCmdFrames[0].SideId, flippedPayload);
        var mutatedEnvelope = new ValhallaReplayEnvelope(
            envelope.VerseId, envelope.VerseRev, envelope.LeagueId, envelope.CodeRev, envelope.CatalogRev,
            envelope.OntologyDigest, envelope.ScenarioId, envelope.Seed, envelope.VariantTag, envelope.Roster,
            envelope.SideBotIds, envelope.EndReason, envelope.MaxSimSeconds, envelope.SimTime, envelope.TickCount,
            envelope.FixedDt, envelope.CpuBudgetMs, envelope.CpuPolicy, envelope.HostClass, envelope.SubmissionHashes,
            badCmdFrames, envelope.DigestFrames, envelope.SystemEvents, envelope.FinalDigest);

        using (var verifyHost = new AetheriaTacticalHost(_assets, league, config))
        {
            var vr = ValhallaReplayVerifier.Verify(
                mutatedEnvelope,
                verifyHost,
                fixture,
                new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() });
            Assert.False(vr.IsMatch);
        }

        // Full ComputeStateDigest sensitivity probes (Cockpit.Temperature, FloatingItem Drift/Lifetime, Mine payload, PendingShot & ShotOutcome.ArrivalIn)
        using var digestHost = new AetheriaTacticalHost(_assets, league, config);
        digestHost.InitializeForFixture(fixture, new IEinherjarBrain[] { new RecordingBrain(), new RecordingBrain() });
        ulong d0 = digestHost.ComputeStateDigest();

        var ship0 = digestHost.Zone.Entities.OfType<Ship>().First();
        ship0.AddHeat(ship0.Cockpit.Item.Position, 5f, ignoreThermalMass: true);
        ulong dCockpit = digestHost.ComputeStateDigest();
        Assert.NotEqual(d0, dCockpit);

        var floater = digestHost.Zone.FloatingItems[0];
        floater.Body.Drift += new float2(1f, 0f);
        ulong dDrift = digestHost.ComputeStateDigest();
        Assert.NotEqual(dCockpit, dDrift);
        floater.Lifetime += 10f;
        ulong dLifetime = digestHost.ComputeStateDigest();
        Assert.NotEqual(dDrift, dLifetime);

        var mine = digestHost.Zone.Mines[0];
        mine.Damage += 10f;
        ulong dMine = digestHost.ComputeStateDigest();
        Assert.NotEqual(dLifetime, dMine);

        var pendingShot = new PendingShot
        {
            ShotId = digestHost.Zone.NextShotId(),
            Source = ship0,
            Target = digestHost.Zone.Entities.OfType<Ship>().Last(),
            Committed = true,
            Damage = 12f,
            ArrivalTime = 1.5f,
            Outcome = new ShotOutcome
            {
                ShotId = 1,
                Result = ShotResult.Hit,
                ArrivalIn = 0.25f
            }
        };
        digestHost.Zone.PendingShots.Add(pendingShot);
        ulong dShot = digestHost.ComputeStateDigest();
        Assert.NotEqual(dMine, dShot);

        pendingShot.Outcome.ArrivalIn = 0.75f;
        ulong dArrivalIn = digestHost.ComputeStateDigest();
        Assert.NotEqual(dShot, dArrivalIn);
    }

    [Fact]
    public void TacticalHost_CpuForfeitUnmetered_PassiveHold_AndFaultAttribution()
    {
        var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 3.0 });
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "forfeit-probe", seed: 88, variantTag: "", league.Roster.Sides.ToArray(), new[] { "s0", "s1" });

        // 1. Direct OnSideForfeited + PassiveHold + unmetered calls + null decisionMeter
        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            var brain0 = new RecordingBrain();
            var brain1 = new RecordingBrain();
            host.InitializeForFixture(fixture, new IEinherjarBrain[] { brain0, brain1 });

            // Null meter step runs cleanly
            host.Step(league.FixedDt, decisionMeter: null);

            var meter = new SlotDecisionMeter(2, cpuBudgetMs: 100.0, CpuBudgetPolicy.ForfeitSide);
            host.Step(league.FixedDt, meter);
            long callsBefore = meter.GetCalls(0);
            int decideBefore = brain0.DecideCalls;
            Assert.Equal(1, callsBefore);

            var ship0 = host.Zone.Entities.OfType<Ship>().First(s => ReferenceEquals(s.Faction, host.Zone.Entities.OfType<Ship>().First().Faction));
            Assert.True(((Subject<GrabEvent>)ship0.Capabilities.Grab).HasObservers);

            host.OnSideForfeited(0);
            var events = host.DrainSystemEvents();
            Assert.Contains(events, ev => ev.EventKind == RecordedSystemEventKind.SideForfeited);
            Assert.False(((Subject<GrabEvent>)ship0.Capabilities.Grab).HasObservers);

            for (int t = 0; t < 5; t++)
                host.Step(league.FixedDt, meter);

            Assert.Equal(float2.zero, ship0.MovementDirection);
            Assert.Equal(0f, ship0.Turn);
            Assert.Equal(0f, ship0.TractorCommand);
            foreach (var weapon in ship0.Weapons)
                Assert.False(weapon.Firing);

            Assert.Equal(callsBefore, meter.GetCalls(0));
            Assert.Equal(decideBefore, brain0.DecideCalls);
            Assert.Equal(6, meter.GetCalls(1));
            Assert.Equal(1.0, host.ReadMetrics(0)["forfeited"]);
            Assert.Equal(0.0, host.ReadMetrics(1)["forfeited"]);

            var placements = host.GetPlacements();
            Assert.True(placements[0] > placements[1]);
        }

        // 2. Throwing brain -> MatchEndReason.Faulted with exact faulted SideId
        var faultFixture = new MatchFixture(0, "fault-probe", seed: 89, variantTag: "", league.Roster.Sides.ToArray(), new[] { "ok", "boom" });
        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            var res = ValhallaMatchRunner.Run(
                host,
                faultFixture,
                new IEinherjarBrain[] { new RecordingBrain(), new ThrowingBrain() });

            Assert.Equal(MatchEndReason.Faulted, res.EndReason);
            Assert.False(res.SideResults[0].Faulted);
            Assert.True(res.SideResults[1].Faulted);
        }
    }

    [Fact]
    public void TacticalHost_CatalogRev_DeterministicAcrossIndependentLoads_AndCrossLoadReplayVerify()
    {
        string repoRoot = TestCatalog.FindRepoRoot();
        using var assets1 = AetheriaArenaAssets.Load(repoRoot);
        System.Threading.Thread.Sleep(50);
        using var assets2 = AetheriaArenaAssets.Load(repoRoot);

        Assert.Matches("^[0-9a-f]{64}$", assets1.CatalogRev);
        Assert.Equal(assets1.CatalogRev, assets2.CatalogRev);

        var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 3.0 });
        var config1 = league.CreateVerseConfig(CodeRev, assets1.CatalogRev, HostDeterminismClass.Current());
        var config2 = league.CreateVerseConfig(CodeRev, assets2.CatalogRev, HostDeterminismClass.Current());
        var fixture = new MatchFixture(0, "cross-load-verify", seed: 55, variantTag: "v1", league.Roster.Sides.ToArray(), new[] { "u", "g" });

        ValhallaReplayEnvelope envelope;
        using (var host1 = new AetheriaTacticalHost(assets1, league, config1))
        {
            var res = ValhallaMatchRunner.Run(
                host1,
                fixture,
                new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() },
                captureReplay: true);
            Assert.NotNull(res.Replay);
            envelope = ValhallaReplayEnvelope.Read(res.Replay.ToBytes());
        }

        using (var host2 = new AetheriaTacticalHost(assets2, league, config2))
        {
            var vr = ValhallaReplayVerifier.Verify(
                envelope,
                host2,
                fixture,
                new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() });
            Assert.True(vr.IsMatch, vr.MismatchReason ?? string.Empty);
        }
    }

    [Fact]
    public void TacticalHost_EntityOrdinals_UniqueAcrossShipsAndOrbitals_InDuelistAndBattleRoyale()
    {
        var duelist = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 2.0 });
        var duelistCfg = CreateConfig(duelist);
        var duelistFix = new MatchFixture(0, "ord-duelist", seed: 33, variantTag: "", duelist.Roster.Sides.ToArray(), new[] { "a", "b" });
        using (var host = new AetheriaTacticalHost(_assets, duelist, duelistCfg))
        {
            host.InitializeForFixture(duelistFix, new IEinherjarBrain[] { new RecordingBrain(), new RecordingBrain() });
            AssertAllEntityOrdinalsUnique(host);
        }

        var br = new BattleRoyaleLeague(new BattleRoyaleOptions { SideCount = 4, MaxSimSeconds = 2.0 });
        var brCfg = CreateConfig(br);
        var brFix = new MatchFixture(0, "ord-br", seed: 44, variantTag: "", br.Roster.Sides.ToArray(), new[] { "a", "b", "c", "d" });
        using (var host = new AetheriaTacticalHost(_assets, br, brCfg))
        {
            host.InitializeForFixture(brFix, new IEinherjarBrain[] { new RecordingBrain(), new RecordingBrain(), new RecordingBrain(), new RecordingBrain() });
            AssertAllEntityOrdinalsUnique(host);
        }
    }

    [Fact]
    public void TacticalHost_AssignShipToSide_ReassignsInitialMaxArmorAndRemainingRatio()
    {
        var league = new ReassignArmorProbeLeague();
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "reassign-armor", seed: 61, variantTag: "", league.Roster.Sides.ToArray(), new[] { "a", "b" });

        using var host = new AetheriaTacticalHost(_assets, league, config);
        host.InitializeForFixture(fixture, new IEinherjarBrain[] { new RecordingBrain(), new RecordingBrain() });

        double expectedSingle = SumMaxArmor(league.Ship0);
        double expectedBoth = expectedSingle + SumMaxArmor(league.Ship1);

        Assert.Equal(0.0, host.GetInitialSideMaxArmor(0));
        Assert.Equal(expectedBoth, host.GetInitialSideMaxArmor(1), precision: 3);
        Assert.Equal(1.0, host.ReadMetrics(1)["remaining_armor_ratio"], precision: 4);

        // Halve Ship0's OuterArmor to prove remaining_armor_ratio reflects both ships on side 1 and none on side 0.
        for (int p = 0; p < league.Ship0.Parts.Length; p++)
        {
            var outer = league.Ship0.Parts[p].OuterArmor;
            if (outer == null) continue;
            for (int x = 0; x < outer.GetLength(0); x++)
                for (int y = 0; y < outer.GetLength(1); y++)
                    outer[x, y] *= 0.5f;
        }

        double expectedRatioAfter = (expectedSingle * 0.5 + SumMaxArmor(league.Ship1)) / expectedBoth;
        Assert.Equal(expectedRatioAfter, host.ReadMetrics(1)["remaining_armor_ratio"], precision: 4);
    }

    private static void AssertAllEntityOrdinalsUnique(AetheriaTacticalHost host)
    {
        Assert.True(host.Zone.Entities.Count >= 2);
        var seen = new HashSet<int>();
        for (int i = 0; i < host.Zone.Entities.Count; i++)
        {
            var entity = host.Zone.Entities[i];
            Assert.True(host.EntityOrdinals.TryGetValue(entity, out int ord), $"Missing ordinal for {entity.Name}");
            Assert.True(ord > 0);
            Assert.True(seen.Add(ord), $"Duplicate ordinal {ord} on {entity.Name}");
        }
        Assert.Equal(host.Zone.Entities.Count, seen.Count);
    }

    private static double SumMaxArmor(Entity entity)
    {
        if (entity?.Parts == null) return 0.0;
        double sum = 0.0;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.MaxOuterArmor != null)
            {
                for (int x = 0; x < part.MaxOuterArmor.GetLength(0); x++)
                    for (int y = 0; y < part.MaxOuterArmor.GetLength(1); y++)
                        sum += Math.Max(0f, part.MaxOuterArmor[x, y]);
            }
            if (part.IsTwoSided && part.MaxInnerArmor != null)
            {
                for (int x = 0; x < part.MaxInnerArmor.GetLength(0); x++)
                    for (int y = 0; y < part.MaxInnerArmor.GetLength(1); y++)
                        sum += Math.Max(0f, part.MaxInnerArmor[x, y]);
            }
        }
        return sum;
    }

    private sealed class ReassignArmorProbeLeague : ITacticalLeague
    {
        public Ship Ship0 { get; private set; }
        public Ship Ship1 { get; private set; }

        public string VerseId => "aetheria.tactical";
        public int Revision => 1;
        public string LeagueId => "reassign-armor-probe";
        public VerseRosterSpec Roster { get; } = VerseRosterSpec.Symmetric(2, 1, "duelist");
        public double MaxSimSeconds => 5.0;
        public double FixedDt => SimClock.GameStep;

        public VerseConfig CreateVerseConfig(string codeRev, string catalogRev, HostDeterminismClass hostClass, double cpuBudgetMs = 0.0, CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory) =>
            new VerseConfig(VerseId, Revision, LeagueId, codeRev, catalogRev, hostClass, Roster, MaxSimSeconds, FixedDt, cpuBudgetMs, cpuPolicy, AetheriaSmartObjects.Ontology.ComputeCanonicalDigest());

        public ITacticalObjective CreateObjective() => new Objective(this);

        private sealed class Objective : ITacticalObjective
        {
            private readonly ReassignArmorProbeLeague _owner;
            public bool IsCompleted => false;
            public int WinnerSideId => -1;
            public Objective(ReassignArmorProbeLeague owner) => _owner = owner;

            public void Stage(TacticalLeagueContext ctx)
            {
                var s0 = ctx.SpawnStarterShip(new float2(-80f, 0f), new float2(1f, 0f));
                var s1 = ctx.SpawnStarterShip(new float2(80f, 0f), new float2(-1f, 0f));
                ctx.RegisterSideShip(0, s0);
                ctx.RegisterSideShip(1, s1);
                ctx.AssignShipToSide(1, s0);
                _owner.Ship0 = s0;
                _owner.Ship1 = s1;
            }

            public void AfterStep(TacticalLeagueContext ctx, float dt) { }
            public EinheriZonePressure GetZonePressure(int sideId, Ship ship) => EinheriZonePressure.None;
            public void WriteDigest(BinaryWriter writer) => writer.Write(false);
            public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics) =>
                TacticalPlacementHelper.RankSides(sideMetrics);
        }
    }

    private static float SumOuterArmor(Entity entity)
    {
        if (entity?.Parts == null) return 0f;
        float sum = 0f;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var outer = entity.Parts[p].OuterArmor;
            if (outer == null) continue;
            for (int x = 0; x < outer.GetLength(0); x++)
                for (int y = 0; y < outer.GetLength(1); y++)
                    sum += Math.Max(0f, outer[x, y]);
        }
        return sum;
    }

    private sealed class RecordingBrain : IEinherjarBrain
    {
        public BrainKey Key => EinherjarBrains.Utility;
        public int DecideCalls { get; private set; }
        public int MaxHostilesObserved { get; private set; }
        public EinheriZonePressure LastObservedZone { get; private set; }

        public void Reset(int matchSeed, uint actorId, uint teamId) { }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            DecideCalls++;
            LastObservedZone = obs.Zone;
            int hostiles = 0;
            for (int i = 0; i < obs.Contacts.Length; i++)
            {
                if (obs.Contacts[i].Kind == EinheriContactKind.HostileCombatant)
                    hostiles++;
            }
            if (hostiles > MaxHostilesObserved)
                MaxHostilesObserved = hostiles;

            return TacticalIntent.Hold(obs.Self.Position + obs.Self.Forward * 10f, EinheriFirePolicy.HoldFire);
        }
    }

    private sealed class ThrowingBrain : IEinherjarBrain
    {
        public BrainKey Key => EinherjarBrains.Utility;
        public void Reset(int matchSeed, uint actorId, uint teamId) { }
        public TacticalIntent Decide(in EinheriObservation obs) =>
            throw new InvalidOperationException("Intentional test brain fault.");
    }

    private sealed class StormEscapeBrain : IEinherjarBrain
    {
        public BrainKey Key => EinherjarBrains.Utility;
        public void Reset(int matchSeed, uint actorId, uint teamId) { }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            if (obs.Zone.HasActiveZone)
            {
                var target = obs.Self.Position + obs.Zone.EscapeDirection * 120f;
                return TacticalIntent.MoveTo(target, speedScale: 1.0f, firePolicy: EinheriFirePolicy.HoldFire);
            }
            return TacticalIntent.Hold();
        }
    }

    private sealed class RawFireBrain : IEinherjarBrain
    {
        public BrainKey Key => EinherjarBrains.Utility;
        public void Reset(int matchSeed, uint actorId, uint teamId) { }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            for (int i = 0; i < obs.Contacts.Length; i++)
            {
                var c = obs.Contacts[i];
                if (c.Kind == EinheriContactKind.HostileCombatant && c.CanEngage)
                    return TacticalIntent.EngageTarget(c.HandleId, c.AimPosition, obs.Self.Position, 0f, EinheriFirePolicy.FireAtWill, 0f);
            }
            return TacticalIntent.Hold();
        }
    }

    private sealed class RebindProbeLeague : ITacticalLeague
    {
        public string VerseId => "aetheria.tactical";
        public int Revision => 1;
        public string LeagueId => "rebind-probe";
        public VerseRosterSpec Roster { get; } = VerseRosterSpec.Symmetric(2, 1, "duelist");
        public double MaxSimSeconds { get; }
        public double FixedDt => SimClock.GameStep;
        public bool RebindSucceeded { get; private set; }

        public RebindProbeLeague(double maxSimSeconds) => MaxSimSeconds = maxSimSeconds;

        public VerseConfig CreateVerseConfig(string codeRev, string catalogRev, HostDeterminismClass hostClass, double cpuBudgetMs = 0.0, CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory)
        {
            return new VerseConfig(VerseId, Revision, LeagueId, codeRev, catalogRev, hostClass, Roster, MaxSimSeconds, FixedDt, cpuBudgetMs, cpuPolicy, AetheriaSmartObjects.Ontology.ComputeCanonicalDigest());
        }

        public ITacticalObjective CreateObjective() => new Objective(this);

        private sealed class Objective : ITacticalObjective
        {
            private readonly RebindProbeLeague _owner;
            public bool IsCompleted { get; private set; }
            public int WinnerSideId => -1;

            public Objective(RebindProbeLeague owner) => _owner = owner;

            public void Stage(TacticalLeagueContext ctx)
            {
                // Admit ship0 piloted with null faction first, then migrate via AssignShipToSide (Zone.RebindSide).
                var ship0 = ctx.SpawnStarterShip(new float2(-80f, 0f), new float2(1f, 0f));
                ctx.Zone.Admit(ship0, piloted: true);
                ctx.AssignShipToSide(0, ship0);
                _owner.RebindSucceeded = ReferenceEquals(ship0.Faction, ctx.GetSideFaction(0));

                var ship1 = ctx.SpawnStarterShip(new float2(80f, 0f), new float2(-1f, 0f));
                ctx.RegisterSideShip(1, ship1);

                ship0.SetIff(ship1, true);
                ship1.SetIff(ship0, true);
            }

            public void AfterStep(TacticalLeagueContext ctx, float dt)
            {
                if (ctx.GetLivingUnitCount(0) == 0 || ctx.GetLivingUnitCount(1) == 0)
                    IsCompleted = true;
            }

            public EinheriZonePressure GetZonePressure(int sideId, Ship ship) => EinheriZonePressure.None;
            public void WriteDigest(BinaryWriter writer) => writer.Write(IsCompleted);
            public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics) =>
                TacticalPlacementHelper.RankSides(sideMetrics);
        }
    }

    private sealed class StormTestLeague : ITacticalLeague
    {
        private readonly BattleRoyaleOptions _options;
        public Ship StationaryShip { get; private set; }
        public Ship EscaperShip { get; private set; }

        public string VerseId => "aetheria.tactical";
        public int Revision => 1;
        public string LeagueId => "storm-test";
        public VerseRosterSpec Roster { get; } = VerseRosterSpec.Symmetric(2, 1, "scavenger");
        public double MaxSimSeconds => _options.MaxSimSeconds;
        public double FixedDt => _options.FixedDt;

        public StormTestLeague(BattleRoyaleOptions options) => _options = options;

        public VerseConfig CreateVerseConfig(string codeRev, string catalogRev, HostDeterminismClass hostClass, double cpuBudgetMs = 0.0, CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory)
        {
            return new VerseConfig(VerseId, Revision, LeagueId, codeRev, catalogRev, hostClass, Roster, MaxSimSeconds, FixedDt, cpuBudgetMs, cpuPolicy, AetheriaSmartObjects.Ontology.ComputeCanonicalDigest());
        }

        public ITacticalObjective CreateObjective() => new Objective(this, _options);

        private sealed class Objective : ITacticalObjective
        {
            private readonly StormTestLeague _owner;
            private readonly BattleRoyaleOptions _options;
            private readonly BattleRoyaleStormRing _ring;
            private double _lastTime;

            public bool IsCompleted { get; private set; }
            public int WinnerSideId { get; private set; } = -1;

            public Objective(StormTestLeague owner, BattleRoyaleOptions options)
            {
                _owner = owner;
                _options = options;
                _ring = new BattleRoyaleStormRing(options);
            }

            public void Stage(TacticalLeagueContext ctx)
            {
                _lastTime = ctx.Zone.ExactTime;
                var stationary = ctx.SpawnStarterShip(new float2(-152f, 0f), new float2(-1f, 0f));
                var escaper = ctx.SpawnStarterShip(new float2(155f, 0f), new float2(-1f, 0f));
                ctx.RegisterSideShip(0, stationary);
                ctx.RegisterSideShip(1, escaper);
                _owner.StationaryShip = stationary;
                _owner.EscaperShip = escaper;
            }

            public void AfterStep(TacticalLeagueContext ctx, float dt)
            {
                _lastTime = ctx.Zone.ExactTime;
                _ring.StepStormHeat(ctx, dt);
                if (ctx.GetLivingUnitCount(0) == 0 && ctx.GetLivingUnitCount(1) > 0)
                {
                    IsCompleted = true;
                    WinnerSideId = 1;
                }
            }

            public EinheriZonePressure GetZonePressure(int sideId, Ship ship) => _ring.GetPressure(_lastTime, ship);
            public void WriteDigest(BinaryWriter writer) => writer.Write(_ring.GetSafeRadius(_lastTime));
            public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics) =>
                TacticalPlacementHelper.RankSides(sideMetrics);
        }
    }

    private enum MetricsProbeMode
    {
        NonFusedAndSingleSidedArmor,
        FusedBlastKill,
        NeutralMineKill
    }

    private sealed class MetricsProbeLeague : ITacticalLeague
    {
        private readonly MetricsProbeMode _mode;
        public Ship ShooterShip { get; private set; }
        public Ship VictimShip { get; private set; }

        public string VerseId => "aetheria.tactical";
        public int Revision => 1;
        public string LeagueId => "metrics-probe";
        public VerseRosterSpec Roster { get; } = VerseRosterSpec.Symmetric(2, 1, "duelist");
        public double MaxSimSeconds => 30.0;
        public double FixedDt => SimClock.GameStep;

        public MetricsProbeLeague(MetricsProbeMode mode) => _mode = mode;

        public VerseConfig CreateVerseConfig(string codeRev, string catalogRev, HostDeterminismClass hostClass, double cpuBudgetMs = 0.0, CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory)
        {
            return new VerseConfig(VerseId, Revision, LeagueId, codeRev, catalogRev, hostClass, Roster, MaxSimSeconds, FixedDt, cpuBudgetMs, cpuPolicy, AetheriaSmartObjects.Ontology.ComputeCanonicalDigest());
        }

        public ITacticalObjective CreateObjective() => new Objective(this, _mode);

        private sealed class Objective : ITacticalObjective
        {
            private readonly MetricsProbeLeague _owner;
            private readonly MetricsProbeMode _mode;

            public bool IsCompleted { get; private set; }
            public int WinnerSideId { get; private set; } = -1;

            public Objective(MetricsProbeLeague owner, MetricsProbeMode mode)
            {
                _owner = owner;
                _mode = mode;
            }

            public void Stage(TacticalLeagueContext ctx)
            {
                float sep = _mode == MetricsProbeMode.NonFusedAndSingleSidedArmor ? 40f : 120f;
                Ship shooter;
                if (_mode == MetricsProbeMode.FusedBlastKill)
                {
                    var stage = new ScenarioStage(ctx.ItemManager, ctx.Zone, null);
                    var fit = stage.Fit("Longinus", DemoTerminus.StarterQuality,
                        ("Cockpit 2x2", new int2(2, 6), ItemRotation.None),
                        ("Compact Reactor", new int2(2, 4), ItemRotation.None),
                        ("Smoke Proximity", new int2(1, 8), ItemRotation.None),
                        ("Radiator", new int2(2, 2), ItemRotation.CounterClockwise),
                        ("Radiator", new int2(3, 2), ItemRotation.Clockwise),
                        ("not if i see you first", new int2(3, 10), ItemRotation.None),
                        ("Panopticon Prime", new int2(1, 6), ItemRotation.Clockwise));
                    var chooser = new LoadoutGenerator(ref ctx.ItemManager.Random, ctx.ItemManager, ctx.Zone.Galaxy, ctx.Zone.GalaxyZone, null, 2);
                    var failures = new List<string>();
                    shooter = (Ship)Loadouts.Materialize(ctx.ItemManager, ctx.Zone, fit.Loadout, chooser.ChooseProduct, failures, quality: DemoTerminus.StarterQuality, stockAmmunition: true);
                    Assert.Empty(failures);
                    shooter.Position = new CultMath.float3(-sep * 0.5f, 0f, 0f);
                    shooter.Direction = new float2(1f, 0f);
                }
                else
                {
                    shooter = ctx.SpawnStarterShip(new float2(-sep * 0.5f, 0f), new float2(1f, 0f));
                }
                var victim = ctx.SpawnStarterShip(new float2(sep * 0.5f, 0f), new float2(-1f, 0f));

                if (_mode == MetricsProbeMode.NonFusedAndSingleSidedArmor)
                {
                    // Disable fused/launcher weapons on shooter so only non-fused lasers fire, and weaken victim hull so it dies quickly.
                    foreach (var w in shooter.Weapons)
                    {
                        if ((FireControl.FuseOf(w.Item, out _) != null || w is LockWeapon) && w.Item != null)
                            w.Item.Enabled.Value = false;
                    }
                    victim.Hull.Durability = 15f;
                }
                else if (_mode == MetricsProbeMode.FusedBlastKill || _mode == MetricsProbeMode.NeutralMineKill)
                {
                    victim.Hull.Durability = 5f;
                }

                ctx.RegisterSideShip(0, shooter);
                ctx.RegisterSideShip(1, victim);
                shooter.SetIff(victim, true);
                victim.SetIff(shooter, true);

                _owner.ShooterShip = shooter;
                _owner.VictimShip = victim;
            }

            public void AfterStep(TacticalLeagueContext ctx, float dt)
            {
                if (ctx.GetLivingUnitCount(1) == 0)
                {
                    IsCompleted = true;
                    WinnerSideId = ctx.GetLivingUnitCount(0) > 0 ? 0 : -1;
                }
            }

            public EinheriZonePressure GetZonePressure(int sideId, Ship ship) => EinheriZonePressure.None;
            public void WriteDigest(BinaryWriter writer) => writer.Write(IsCompleted);
            public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics) =>
                TacticalPlacementHelper.RankSides(sideMetrics);
        }
    }
}
