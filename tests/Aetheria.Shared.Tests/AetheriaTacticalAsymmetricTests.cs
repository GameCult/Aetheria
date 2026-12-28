using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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

public sealed class AetheriaTacticalAsymmetricTests : IClassFixture<ArenaAssetsFixture>
{
    private const string CodeRev = "cut-v3b-test";

    private const string RaidAttackerDslSource = @"
policy ""raid_attacker_v3b"":
    rule siege_station(when=nearest_structure.exists):
        attack_structure(nearest_structure, 65.0, fire_at_will, 0.2, 10)
    rule fight_defender(when=best_hostile.exists):
        engage_target(best_hostile, 80.0, fire_at_will, 0.9, 1.0, 20)
    rule hold_pos:
        hold(fire_policy=hold_fire, reason_code=30)
";

    private const string AsymmetricTournamentDslSource = @"
policy ""asymmetric_tourney_v3b"":
    rule fight(when=best_hostile.exists):
        engage_target(best_hostile, 140.0, fire_when_aligned, 0.9, 1.0, 10)
    rule siege(when=nearest_structure.exists):
        attack_structure(nearest_structure, 110.0, fire_when_aligned, 0.9, 20)
    rule wait:
        hold(fire_policy=hold_fire, reason_code=30)
";

    private readonly AetheriaArenaAssets _assets;

    public AetheriaTacticalAsymmetricTests(ArenaAssetsFixture fixture)
    {
        _assets = fixture.Assets;
    }

    private VerseConfig CreateConfig(ITacticalLeague league)
    {
        return league.CreateVerseConfig(
            CodeRev,
            _assets.CatalogRev,
            HostDeterminismClass.Current());
    }

    [Fact]
    public void Escort_UnopposedConvoy_ReachesExtraction_AndRemovesConvoyCleanly()
    {
        var options = new EscortOptions();
        var league = new EscortLeague(options);
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "escort-extract", seed: 1001, variantTag: "v0", league.Roster.Sides.ToArray(), new[] { "def", "raid" });

        using var host = new AetheriaTacticalHost(_assets, league, config);
        host.InitializeForFixture(fixture, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });

        var convoy = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.Name == "EscortConvoy");
        Assert.True(convoy.Active);

        int maxSteps = (int)Math.Ceiling(options.MaxSimSeconds / options.FixedDt) + 10;
        for (int i = 0; i < maxSteps && !host.IsCompleted; i++)
        {
            host.Step(options.FixedDt);
        }

        Assert.True(host.IsCompleted);
        Assert.InRange(host.SimTime, options.MaxSimSeconds * 0.40, options.MaxSimSeconds * 0.65);

        Assert.False(host.Zone.Entities.Contains(convoy));
        Assert.False(convoy.Active);
        Assert.Empty(host.Zone.FloatingItems);

        var sideDriversField = typeof(Zone).GetField("_sideDrivers", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(sideDriversField);
        var sideDrivers = (List<IZoneSideDriver>)sideDriversField.GetValue(host.Zone);
        Assert.DoesNotContain(sideDrivers, d => d is ConvoyAutopilotDriver);

        var placements = host.GetPlacements();
        Assert.Equal(new[] { 1, 2 }, placements);

        var mDef = host.ReadMetrics(0);
        var mRaid = host.ReadMetrics(1);
        Assert.Equal(19, mDef.Count);
        Assert.Equal(19, mRaid.Count);
        Assert.Equal(1.0, mDef["objective_won"]);
        Assert.Equal(0.0, mRaid["objective_won"]);
        Assert.Equal(1.0, mDef["objective_progress"], precision: 4);
        Assert.Equal(0.0, mDef["convoy_alive"]);
        Assert.Equal(1.0, mDef["convoy_extracted"]);
        Assert.True(mDef["convoy_hp_ratio"] > 0.9);
        Assert.Equal(0.0, mDef["convoy_distance_to_exit"]);
        Assert.Equal((double)EscortOutcome.ConvoyReachedExtraction, mDef["objective_outcome"]);
    }

    [Fact]
    public void Escort_ConvoyDestroyed_RaiderWinsEvenIfDefenderAlive()
    {
        // Single-convoy defeat with Defender alive
        var singleOptions = new EscortOptions
        {
            RouteLength = 600f,
            RaiderInterceptDistance = 50f,
            ConvoyHullDurabilityOverride = 5f,
            MaxSimSeconds = 40.0
        };
        var singleLeague = new EscortLeague(singleOptions);
        var singleConfig = CreateConfig(singleLeague);
        var singleFixture = new MatchFixture(0, "escort-kill-1", seed: 1002, variantTag: "", singleLeague.Roster.Sides.ToArray(), new[] { "def", "raid" });

        using (var host = new AetheriaTacticalHost(_assets, singleLeague, singleConfig))
        {
            host.InitializeForFixture(singleFixture, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });

            var convoy = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.Name == "EscortConvoy");
            var raider = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");

            host.Step(singleOptions.FixedDt);
            KillTargetWithRealShot(host, raider, convoy, singleOptions.FixedDt, damageOverride: 5000f);

            for (int t = 0; t < 180 && !host.IsCompleted; t++)
                host.Step(singleOptions.FixedDt);

            Assert.True(host.IsCompleted);
            Assert.Equal(new[] { 2, 1 }, host.GetPlacements());

            var mDef = host.ReadMetrics(0);
            var mRaid = host.ReadMetrics(1);
            Assert.True(mDef["alive_units"] >= 1.0);
            Assert.True(mRaid["raw_damage_dealt"] > 0.0);
            Assert.Equal(0.0, mRaid["eliminations"]);
            Assert.Equal(0.0, mDef["objective_won"]);
            Assert.Equal(1.0, mRaid["objective_won"]);
            Assert.Equal(0.0, mDef["convoy_alive"]);
            Assert.Equal(0.0, mDef["convoy_hp_ratio"]);
            Assert.Equal(singleOptions.RouteLength, mDef["convoy_distance_to_exit"], precision: 2);
            Assert.Equal((double)EscortOutcome.ConvoyDestroyed, mDef["objective_outcome"]);
        }

        // Multi-convoy defeat: losing 1 of 2 required convoys ends match immediately while 2nd convoy and Defender live
        var multiOptions = new EscortOptions
        {
            ConvoyCount = 2,
            RequiredExtractedCount = 2,
            RouteLength = 600f,
            RaiderInterceptDistance = 50f,
            ConvoyHullDurabilityOverride = 5f,
            MaxSimSeconds = 40.0
        };
        var multiLeague = new EscortLeague(multiOptions);
        var multiConfig = CreateConfig(multiLeague);
        var multiFixture = new MatchFixture(1, "escort-kill-2", seed: 1003, variantTag: "", multiLeague.Roster.Sides.ToArray(), new[] { "def", "raid" });

        using (var host = new AetheriaTacticalHost(_assets, multiLeague, multiConfig))
        {
            host.InitializeForFixture(multiFixture, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });

            var convoys = host.Zone.Entities.OfType<Ship>().Where(s => s.Faction?.Name == "EscortConvoy").ToArray();
            Assert.Equal(2, convoys.Length);
            var raider = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");

            host.Step(multiOptions.FixedDt);
            KillTargetWithRealShot(host, raider, convoys[0], multiOptions.FixedDt, damageOverride: 5000f);

            for (int t = 0; t < 180 && !host.IsCompleted; t++)
                host.Step(multiOptions.FixedDt);

            Assert.True(host.IsCompleted);
            Assert.Equal(new[] { 2, 1 }, host.GetPlacements());
            var mDef = host.ReadMetrics(0);
            Assert.Equal(1.0, mDef["alive_units"]);
            Assert.Equal(1.0, mDef["convoy_alive"]);
            Assert.Equal((double)EscortOutcome.ConvoyDestroyed, mDef["objective_outcome"]);
        }
    }

    [Fact]
    public void Escort_DefenderEliminated_MatchContinuesUntilConvoyFate()
    {
        var options = new EscortOptions
        {
            RouteLength = 500f,
            ExtractionRadius = 55f,
            ConvoySpeedScale = 0.25f,
            MaxSimSeconds = 40.0
        };
        var league = new EscortLeague(options);
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "escort-def-killed", seed: 1004, variantTag: "", league.Roster.Sides.ToArray(), new[] { "def", "raid" });

        using var host = new AetheriaTacticalHost(_assets, league, config);
        host.InitializeForFixture(fixture, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });

        var defender = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S0");
        var raider = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");
        defender.Hull.Durability = 1f;

        host.Step(options.FixedDt);
        KillTargetWithRealShot(host, raider, defender, options.FixedDt, damageOverride: 5000f);

        Assert.False(host.Zone.Entities.Contains(defender));
        Assert.Equal(0.0, host.ReadMetrics(0)["alive_units"]);
        Assert.False(host.IsCompleted);

        int maxSteps = (int)Math.Ceiling(options.MaxSimSeconds / options.FixedDt);
        for (int t = 0; t < maxSteps && !host.IsCompleted; t++)
            host.Step(options.FixedDt);

        Assert.True(host.IsCompleted);
        Assert.Equal((double)EscortOutcome.ConvoyReachedExtraction, host.ReadMetrics(0)["objective_outcome"]);
        Assert.Equal(new[] { 1, 2 }, host.GetPlacements());
    }

    [Fact]
    public void Escort_Timeout_DistanceProgressRanksAndMutualIff()
    {
        // Case A: timeout with progress > 0.5 -> Defender rank 1 even if Defender eliminated; verify mutual IFF, unarmed convoy, and planar leash
        var fastTimeoutOptions = new EscortOptions
        {
            RouteLength = 600f,
            ConvoySpeedScale = 0.25f,
            ConvoyArmed = false,
            MaxSimSeconds = 18.0
        };
        var fastLeague = new EscortLeague(fastTimeoutOptions);
        var fastConfig = CreateConfig(fastLeague);
        var fastFixture = new MatchFixture(0, "escort-to-hi", seed: 1005, variantTag: "", fastLeague.Roster.Sides.ToArray(), new[] { "def", "raid" });

        var defSpy = new ZoneRecordingBrain();
        using (var host = new AetheriaTacticalHost(_assets, fastLeague, fastConfig))
        {
            host.InitializeForFixture(fastFixture, new IEinherjarBrain[] { defSpy, new HoldBrain() });

            var convoy = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.Name == "EscortConvoy");
            var defender = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S0");
            var raider = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");

            // ConvoyArmed = false disables weapons
            foreach (var w in convoy.Weapons)
                Assert.False(w.Item.Enabled.Value);

            // Mutual IFF & Provoke immunity
            Assert.False(defender.IsHostileTo(convoy));
            Assert.False(convoy.IsHostileTo(defender));
            Assert.Equal(false, defender.IffOverride(convoy));
            defender.Provoke(convoy);
            Assert.False(defender.IsHostileTo(convoy));
            Assert.Equal(false, defender.IffOverride(convoy));
            Assert.True(raider.IsHostileTo(convoy));
            Assert.True(convoy.IsHostileTo(raider));
            Assert.True(defender.IsHostileTo(raider));
            Assert.True(raider.IsHostileTo(defender));

            // Eliminate defender partway through while convoy runs
            defender.Hull.Durability = 1f;
            host.Step(fastTimeoutOptions.FixedDt);

            Assert.True(defSpy.LastObservedZone.HasActiveZone);
            Assert.Equal(fastTimeoutOptions.DefenderLeashRadius, defSpy.LastObservedZone.SafeRadius);
            Assert.InRange(Math.Abs(defSpy.LastObservedZone.SafeCenter.Y - defender.LayerHeight), 0f, 1e-4f);
            Assert.InRange(Math.Abs(defSpy.LastObservedZone.EscapeDirection.Y), 0f, 1e-4f);

            KillTargetWithRealShot(host, raider, defender, fastTimeoutOptions.FixedDt, damageOverride: 5000f);

            int totalSteps = (int)Math.Floor(fastTimeoutOptions.MaxSimSeconds / fastTimeoutOptions.FixedDt);
            for (int t = 0; t < totalSteps && !host.IsCompleted; t++)
                host.Step(fastTimeoutOptions.FixedDt);

            Assert.False(host.IsCompleted);
            Assert.Equal(0.0, host.ReadMetrics(0)["alive_units"]);
            Assert.True(host.ReadMetrics(0)["objective_progress"] > 0.5);
            Assert.Equal(new[] { 1, 2 }, host.GetPlacements());
        }

        // Case B: timeout with progress < 0.5 -> Raider rank 1; plus single & double forfeit
        var slowTimeoutOptions = new EscortOptions
        {
            RouteLength = 1500f,
            ConvoySpeedScale = 0.25f,
            MaxSimSeconds = 10.0
        };
        var slowLeague = new EscortLeague(slowTimeoutOptions);
        var slowConfig = CreateConfig(slowLeague);
        var slowFixture = new MatchFixture(1, "escort-to-lo", seed: 1006, variantTag: "", slowLeague.Roster.Sides.ToArray(), new[] { "def", "raid" });

        using (var host = new AetheriaTacticalHost(_assets, slowLeague, slowConfig))
        {
            var res = ValhallaMatchRunner.Run(host, slowFixture, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });
            Assert.Equal(MatchEndReason.Timeout, res.EndReason);
            Assert.True(res.SideResults[0].Metrics["objective_progress"] < 0.5);
            Assert.Equal(2, res.SideResults[0].Rank);
            Assert.Equal(1, res.SideResults[1].Rank);

            host.OnSideForfeited(0);
            Assert.Equal(new[] { 2, 1 }, host.GetPlacements());
            host.OnSideForfeited(1);
            Assert.Equal(new[] { 1, 1 }, host.GetPlacements());
        }
    }

    [Fact]
    public void Escort_1v1_NoRearEndCollision_AndPriorityConvoyContacts()
    {
        var options = new EscortOptions
        {
            DefenderShipCount = 1,
            RaiderShipCount = 1,
            ConvoyCount = 1,
            RaiderInterceptDistance = 120f
        };
        var league = new EscortLeague(options);
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "escort-bug-t5", seed: 1009, variantTag: "", league.Roster.Sides.ToArray(), new[] { "def", "raid" });

        var defProbe = new EscortContactProbeBrain();
        var raidProbe = new EscortContactProbeBrain();

        using var host = new AetheriaTacticalHost(_assets, league, config);
        host.InitializeForFixture(fixture, new IEinherjarBrain[] { defProbe, raidProbe });

        var convoy = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.Name == "EscortConvoy");
        var defender = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S0");
        var raider = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");

        int defenderConvoyCollisions = 0;
        using var contactSub = host.Zone.Contacted.Subscribe(c =>
        {
            if ((ReferenceEquals(c.A, defender) && ReferenceEquals(c.B, convoy)) ||
                (ReferenceEquals(c.A, convoy) && ReferenceEquals(c.B, defender)))
            {
                defenderConvoyCollisions++;
            }
        });

        // Hold for 5.0s (past full convoy pass-by): defender spawned on flank must NOT collide with convoy.
        int holdSteps = (int)Math.Ceiling(5.0 / options.FixedDt);
        for (int i = 0; i < holdSteps && !host.IsCompleted; i++)
            host.Step(options.FixedDt);

        Assert.Equal(0, defenderConvoyCollisions);

        // Damage convoy hull so we can prove raider still gets sentinel HealthRatio == 1f (A-truthful-view).
        convoy.Hull.Durability *= 0.5f;
        // Move raider within sensor range of convoy to guarantee live track if not already sensed.
        raider.Position = new float3(convoy.Position.x + 80f, raider.RideHeight(new float2(convoy.Position.x + 80f, convoy.Position.z)), convoy.Position.z);
        raider.Direction = new float2(-1f, 0f);
        for (int i = 0; i < 40 && !(defProbe.SawPriorityAlly && raidProbe.SawPriorityHostile); i++)
            host.Step(options.FixedDt);

        Assert.True(defProbe.SawPriorityAlly, "Defender should observe convoy as AlliedCombatant | IsPriority.");
        Assert.True(raidProbe.SawPriorityHostile, "Raider should observe convoy as HostileCombatant | IsPriority.");
        Assert.Equal(1f, raidProbe.PriorityHostileHealthRatio, precision: 4);
    }

    [Fact]
    public void Escort_MultiUnitAndMultiConvoy_Hold5Seconds_ZeroFriendlyCollisions()
    {
        var cases = new (int Defenders, int Raiders, int Convoys, int Seed, string ScenarioOverride)[]
        {
            (1, 1, 1, 42, null),
            (1, 1, 1, 777, null),
            (2, 2, 1, 1009, null),
            (3, 3, 1, 1009, null),
            (2, 2, 2, 1009, null),
            (2, 2, 2, 42, null),
            (2, 2, 2, 6, null),
            (3, 3, 3, 1009, null),
            (3, 3, 3, 8, null),
            (4, 4, 3, 7, null),
            (4, 4, 3, 7, "s2-4v4-c3-s7"),
            (4, 4, 3, 15, null),
        };

        foreach (var (defCount, raidCount, convoyCount, seed, scenarioOverride) in cases)
        {
            var options = new EscortOptions
            {
                DefenderShipCount = defCount,
                RaiderShipCount = raidCount,
                ConvoyCount = convoyCount,
                RequiredExtractedCount = 1,
                RaiderInterceptDistance = 240f
            };
            var league = new EscortLeague(options);
            var config = CreateConfig(league);
            string scenarioId = scenarioOverride ?? $"escort-clear-{defCount}v{raidCount}-c{convoyCount}-s{seed}";
            var fixture = new MatchFixture(
                0,
                scenarioId,
                seed: seed,
                variantTag: "",
                league.Roster.Sides.ToArray(),
                new[] { "def", "raid" });

            using var host = new AetheriaTacticalHost(_assets, league, config);
            host.InitializeForFixture(fixture, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });

            int friendlyCollisions = 0;
            using var contactSub = host.Zone.Contacted.Subscribe(c =>
            {
                if (c.A is Ship sa && c.B is Ship sb)
                {
                    bool aIsRaider = sa.Faction?.ShortName == "S1";
                    bool bIsRaider = sb.Faction?.ShortName == "S1";
                    if (aIsRaider == bIsRaider)
                        friendlyCollisions++;
                }
            });

            int holdSteps = (int)Math.Ceiling(5.0 / options.FixedDt);
            for (int i = 0; i < holdSteps && !host.IsCompleted; i++)
                host.Step(options.FixedDt);

            Assert.True(
                friendlyCollisions == 0,
                $"Expected 0 friendly ship_contact collisions over 5.0s for {defCount}v{raidCount} c={convoyCount} seed={seed} ({scenarioId}), got {friendlyCollisions}.");
        }
    }

    private sealed class EscortContactProbeBrain : IEinherjarBrain
    {
        public BrainKey Key => EinherjarBrains.Utility;
        public bool SawPriorityAlly { get; private set; }
        public bool SawPriorityHostile { get; private set; }
        public float PriorityHostileHealthRatio { get; private set; } = -1f;

        public void Reset(int matchSeed, uint actorId, uint teamId) { }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            var contacts = obs.Contacts;
            for (int i = 0; i < contacts.Length; i++)
            {
                ref readonly var c = ref contacts[i];
                if ((c.Flags & EinheriContactFlags.IsPriority) == 0)
                    continue;

                if (c.Kind == EinheriContactKind.AlliedCombatant)
                    SawPriorityAlly = true;
                else if (c.Kind == EinheriContactKind.HostileCombatant)
                {
                    SawPriorityHostile = true;
                    PriorityHostileHealthRatio = c.HealthRatio;
                }
            }

            return TacticalIntent.Hold(obs.Self.Position + obs.Self.Forward * 10f, EinheriFirePolicy.HoldFire);
        }
    }

    [Fact]
    public void Raid_StructureVisibility_CanEngage_AndAttackerPolicyDsl()
    {
        var options = new RaidOptions();
        var league = new RaidLeague(options);
        var config = CreateConfig(league);
        var fixture = new MatchFixture(0, "raid-dsl", seed: 2001, variantTag: "", league.Roster.Sides.ToArray(), new[] { "atk", "def" });

        // Part A: Multi-seed sensing verification (OrbitData=default, Faction=S1, forward flank geometry, all 3 detections within 3s)
        var probeCases = new (string ScenarioId, int Seed)[]
        {
            ("raid-sense-2001", 2001),
            ("raid-sense-2002", 2002),
            ("raid-sense-2003", 2003),
            ("raid-sense-42", 42),
            ("raid-sense-1001", 1001),
            ("sw-734", 734),
            ("sw-254", 254),
            ("sw-479", 479)
        };
        int maxProbeSteps = (int)Math.Ceiling(3.0 / options.FixedDt);
        foreach (var (scenarioId, seed) in probeCases)
        {
            var probeFix = new MatchFixture(0, scenarioId, seed: seed, variantTag: "", league.Roster.Sides.ToArray(), new[] { "atk", "def" });
            var atkSpy = new ZoneRecordingBrain();
            var defSpy = new ZoneRecordingBrain();
            using var probeHost = new AetheriaTacticalHost(_assets, league, config);
            probeHost.InitializeForFixture(probeFix, new IEinherjarBrain[] { atkSpy, defSpy });

            var station = probeHost.Zone.Entities.OfType<OrbitalEntity>().Single(o => !o.OrbitData.IsSet() && o.Faction?.ShortName == "S1");
            var atkShip = probeHost.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S0");
            var defShip = probeHost.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");
            Assert.False(station.OrbitData.IsSet());
            Assert.Equal("S1", station.Faction.ShortName);
            Assert.Equal(800f, station.Hull.Durability);

            float2 defFwd = normalize(defShip.Direction);
            float2 defToStation = normalize(station.Position.xz - defShip.Position.xz);
            float2 defToAtk = normalize(atkShip.Position.xz - defShip.Position.xz);
            Assert.True(dot(defFwd, defToStation) > 0f, $"{scenarioId}: Defender->Station angle >= 90 deg (dot={dot(defFwd, defToStation):F3}).");
            Assert.True(dot(defFwd, defToAtk) > 0f, $"{scenarioId}: Defender->Attacker angle >= 90 deg (dot={dot(defFwd, defToAtk):F3}).");

            bool detectedAllThree = false;
            for (int t = 0; t < maxProbeSteps; t++)
            {
                probeHost.Step(options.FixedDt);
                if (atkSpy.SawEngagableStructure && defSpy.SawObjectiveWithSmartObject && defSpy.SawHostileCombatant)
                {
                    detectedAllThree = true;
                    break;
                }
            }
            Assert.True(
                detectedAllThree,
                $"{scenarioId}: expected Attacker Structure+CanEngage ({atkSpy.SawEngagableStructure}), Defender Objective+SmartObject ({defSpy.SawObjectiveWithSmartObject}), and Defender HostileContact ({defSpy.SawHostileCombatant}) within 3s.");
        }

        // Part B: Undefended Raid with compiled Policy DSL attack_structure destroys default station within 120s
        var dslRes = ValhallaPolicyDslCompiler.CompilePolicyDsl(RaidAttackerDslSource, AetheriaSmartObjects.Ontology);
        var atkBrain = new EinherjarPolicyBrain(dslRes.Policy);

        using (var siegeHost = new AetheriaTacticalHost(_assets, league, config))
        {
            var res = ValhallaMatchRunner.Run(siegeHost, fixture, new IEinherjarBrain[] { atkBrain, new HoldBrain() });
            Assert.Equal(MatchEndReason.Completed, res.EndReason);
            Assert.True(res.SimTime <= options.MaxSimSeconds);
            Assert.Equal(1, res.SideResults[0].Rank);
            Assert.Equal(2, res.SideResults[1].Rank);

            var mAtk = res.SideResults[0].Metrics;
            Assert.Equal(18, mAtk.Count);
            Assert.Equal(1.0, mAtk["objective_won"]);
            Assert.Equal(1.0, mAtk["objective_destroyed"]);
            Assert.Equal(0.0, mAtk["objective_shield_up"]);
            Assert.Equal(0.0, mAtk["objective_hp_ratio"]);
            Assert.Equal(1.0, mAtk["objective_progress"]);
            Assert.Equal((double)RaidOutcome.ObjectiveDestroyed, mAtk["objective_outcome"]);
            Assert.True(mAtk["raw_damage_dealt"] > 0.0);
        }
    }

    [Fact]
    public void Raid_ObjectiveDestroyed_AndAllAttackersEliminated_ObjectiveFirstRanking()
    {
        var options = new RaidOptions { MaxSimSeconds = 30.0 };
        var league = new RaidLeague(options);
        var config = CreateConfig(league);

        // Case A: Station death -> ObjectiveDestroyed (Attacker rank 1 even if Defender alive)
        var fixDestroy = new MatchFixture(0, "raid-obj-dead", seed: 2002, variantTag: "", league.Roster.Sides.ToArray(), new[] { "atk", "def" });
        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            host.InitializeForFixture(fixDestroy, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });
            var attacker = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S0");
            var station = host.Zone.Entities.OfType<OrbitalEntity>().Single(o => !o.OrbitData.IsSet() && o.Faction?.ShortName == "S1");
            station.Hull.Durability = 1f;

            host.Step(options.FixedDt);
            KillTargetWithRealShot(host, attacker, station, options.FixedDt, damageOverride: 5000f);

            for (int t = 0; t < 180 && !host.IsCompleted; t++)
                host.Step(options.FixedDt);

            Assert.True(host.IsCompleted);
            Assert.Equal(new[] { 1, 2 }, host.GetPlacements());
            Assert.True(host.ReadMetrics(1)["alive_units"] >= 1.0);
            Assert.Equal((double)RaidOutcome.ObjectiveDestroyed, host.ReadMetrics(0)["objective_outcome"]);
        }

        // Case B: Attacker wipe -> AllAttackersEliminated (Defender rank 1)
        var fixWipe = new MatchFixture(1, "raid-atk-wipe", seed: 2003, variantTag: "", league.Roster.Sides.ToArray(), new[] { "atk", "def" });
        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            host.InitializeForFixture(fixWipe, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });
            var attacker = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S0");
            var defender = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");
            attacker.Hull.Durability = 1f;

            host.Step(options.FixedDt);
            KillTargetWithRealShot(host, defender, attacker, options.FixedDt, damageOverride: 5000f);

            for (int t = 0; t < 180 && !host.IsCompleted; t++)
                host.Step(options.FixedDt);

            Assert.True(host.IsCompleted);
            Assert.Equal(new[] { 2, 1 }, host.GetPlacements());
            Assert.Equal((double)RaidOutcome.AllAttackersEliminated, host.ReadMetrics(1)["objective_outcome"]);
        }

        // Case C: Defender wipe keeps match running while station lives
        var fixDefWipe = new MatchFixture(2, "raid-def-wipe", seed: 2004, variantTag: "", league.Roster.Sides.ToArray(), new[] { "atk", "def" });
        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            host.InitializeForFixture(fixDefWipe, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });
            var attacker = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S0");
            var defender = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");
            defender.Hull.Durability = 1f;

            host.Step(options.FixedDt);
            KillTargetWithRealShot(host, attacker, defender, options.FixedDt, damageOverride: 5000f);

            Assert.False(host.Zone.Entities.Contains(defender));
            Assert.False(host.IsCompleted);
        }

        // Case D: Cross-registration guards & non-mutating AssignShipToSide rejection
        var guardProbe = new CrossRegistrationProbeLeague();
        var guardConfig = CreateConfig(guardProbe);
        var guardFix = new MatchFixture(4, "cross-reg-probe", seed: 2006, variantTag: "", guardProbe.Roster.Sides.ToArray(), new[] { "a", "b" });
        using (var host = new AetheriaTacticalHost(_assets, guardProbe, guardConfig))
        {
            host.InitializeForFixture(guardFix, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });
            Assert.True(guardProbe.AllGuardsPassed);
        }
    }

    [Fact]
    public void Raid_Timeout_ObjectiveHpRatioRanksAndDefenderPerimeter()
    {
        var options = new RaidOptions { MaxSimSeconds = 3.0 };
        var league = new RaidLeague(options);
        var config = CreateConfig(league);

        // Case A: hpRatio > 0.5 -> Defender rank 1 (even alive_units == 0); plus planar perimeter pressure
        var defSpy = new ZoneRecordingBrain();
        var fixHi = new MatchFixture(0, "raid-to-hi", seed: 2007, variantTag: "", league.Roster.Sides.ToArray(), new[] { "atk", "def" });
        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            host.InitializeForFixture(fixHi, new IEinherjarBrain[] { new HoldBrain(), defSpy });
            var attacker = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S0");
            var defender = host.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.ShortName == "S1");

            defender.Hull.Durability = 1f;
            host.Step(options.FixedDt);

            Assert.True(defSpy.LastObservedZone.HasActiveZone);
            Assert.Equal(options.DefenderPerimeterRadius, defSpy.LastObservedZone.SafeRadius);
            Assert.InRange(Math.Abs(defSpy.LastObservedZone.SafeCenter.Y - defender.LayerHeight), 0f, 1e-4f);
            Assert.InRange(Math.Abs(defSpy.LastObservedZone.EscapeDirection.Y), 0f, 1e-4f);

            KillTargetWithRealShot(host, attacker, defender, options.FixedDt, damageOverride: 5000f);

            int maxSteps = (int)Math.Floor(options.MaxSimSeconds / options.FixedDt);
            for (int t = 0; t < maxSteps && !host.IsCompleted; t++)
                host.Step(options.FixedDt);

            Assert.False(host.IsCompleted);
            Assert.Equal(0.0, host.ReadMetrics(1)["alive_units"]);
            Assert.True(host.ReadMetrics(1)["objective_hp_ratio"] > 0.5);
            Assert.Equal(new[] { 2, 1 }, host.GetPlacements());
        }

        // Case B: hpRatio < 0.5 -> Attacker rank 1; plus single & double forfeit
        var fixLo = new MatchFixture(1, "raid-to-lo", seed: 2008, variantTag: "", league.Roster.Sides.ToArray(), new[] { "atk", "def" });
        using (var host = new AetheriaTacticalHost(_assets, league, config))
        {
            host.InitializeForFixture(fixLo, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });
            var station = host.Zone.Entities.OfType<OrbitalEntity>().Single(o => !o.OrbitData.IsSet() && o.Faction?.ShortName == "S1");
            station.Hull.Durability = 50f;
            ZeroEntityArmor(station);

            host.Step(options.FixedDt);
            Assert.True(host.ReadMetrics(0)["objective_hp_ratio"] < 0.5);
            Assert.Equal(new[] { 1, 2 }, host.GetPlacements());

            host.OnSideForfeited(0);
            Assert.Equal(new[] { 2, 1 }, host.GetPlacements());

            host.OnSideForfeited(1);
            Assert.Equal(new[] { 1, 1 }, host.GetPlacements());
        }
    }

    [Fact]
    public void Asymmetric_MirroredTournament_RoleCounts_AndParallelParity()
    {
        var dslRes = ValhallaPolicyDslCompiler.CompilePolicyDsl(AsymmetricTournamentDslSource, AetheriaSmartObjects.Ontology);
        var bots = new[] { "utility", "goap", "dsl" };
        var meta = new Dictionary<string, BotEntryMeta>(StringComparer.Ordinal)
        {
            ["utility"] = new BotEntryMeta("utility", "default", SubmissionKind.BuiltIn, BotEntryMeta.ComputeBuiltInHash("utility")),
            ["goap"] = new BotEntryMeta("goap", "default", SubmissionKind.BuiltIn, BotEntryMeta.ComputeBuiltInHash("goap")),
            ["dsl"] = new BotEntryMeta("policy", "dsl", SubmissionKind.PolicyDsl, dslRes.SourceSha256)
        };

        IEinherjarBrain MakeBrain(string botId) => botId switch
        {
            "utility" => new UtilityEinherjarBrain(),
            "goap" => new GoapEinherjarBrain(),
            "dsl" => new EinherjarPolicyBrain(dslRes.Policy),
            _ => throw new ArgumentOutOfRangeException(nameof(botId))
        };

        var ts = new DateTimeOffset(2026, 12, 23, 7, 30, 0, TimeSpan.Zero);

        // Escort 1v2 mirrored tournament
        var escortLeague = new EscortLeague(new EscortOptions
        {
            DefenderShipCount = 1,
            RaiderShipCount = 2,
            MaxSimSeconds = 6.0
        });
        VerifyTournamentParity(escortLeague, "escort-convoy", new[] { "defender", "raider" }, 19, bots, meta, MakeBrain, ts);

        // Raid 1v2 mirrored tournament
        var raidLeague = new RaidLeague(new RaidOptions
        {
            AttackerShipCount = 1,
            DefenderShipCount = 2,
            MaxSimSeconds = 6.0
        });
        VerifyTournamentParity(raidLeague, "facility-raid", new[] { "attacker", "defender" }, 18, bots, meta, MakeBrain, ts);
    }

    [Fact]
    public void Asymmetric_ReplayVerifier_RoundTrip_ObjectiveDigestSensitivity_AndHostReuse()
    {
        var escortLeague = new EscortLeague(new EscortOptions { MaxSimSeconds = 3.0 });
        var escortConfig = CreateConfig(escortLeague);
        var escortFix = new MatchFixture(0, "rt-escort", seed: 3001, variantTag: "v0", escortLeague.Roster.Sides.ToArray(), new[] { "u", "g" });

        var raidLeague = new RaidLeague(new RaidOptions { MaxSimSeconds = 3.0 });
        var raidConfig = CreateConfig(raidLeague);
        var raidFix = new MatchFixture(1, "rt-raid", seed: 3002, variantTag: "v0", raidLeague.Roster.Sides.ToArray(), new[] { "u", "g" });

        ValhallaReplayEnvelope escortEnv;
        ValhallaReplayEnvelope raidEnv;
        string dir1;
        string dir2;

        // Host reuse across Escort -> Escort
        using (var host1 = new AetheriaTacticalHost(_assets, escortLeague, escortConfig))
        {
            var run1 = ValhallaMatchRunner.Run(host1, escortFix, new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() }, captureReplay: true);
            Assert.NotNull(run1.Replay);
            escortEnv = ValhallaReplayEnvelope.Read(run1.Replay.ToBytes());

            Zone zone1 = host1.Zone;
            dir1 = host1.MatchScratchDir;
            var zone1Ships = zone1.Entities.OfType<Ship>().ToArray();
            Assert.True(Directory.Exists(dir1));

            var escortFix2 = new MatchFixture(2, "rt-escort-2", seed: 3003, variantTag: "v0", escortLeague.Roster.Sides.ToArray(), new[] { "u", "g" });
            var run2 = ValhallaMatchRunner.Run(host1, escortFix2, new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() }, captureReplay: true);
            Assert.False(Directory.Exists(dir1));
            Assert.False(zone1.BlastDetonated.HasObservers);
            Assert.False(zone1.ShotCommitted.HasObservers);
            Assert.False(zone1.ShotResolved.HasObservers);
            Assert.False(zone1.CargoGained.HasObservers);
            Assert.True(zone1Ships.All(s => !((Subject<GrabEvent>)s.Capabilities.Grab).HasObservers));
            Assert.NotEqual(run1.FinalDigest, run2.FinalDigest);
            dir2 = host1.MatchScratchDir;
            Assert.True(Directory.Exists(dir2));
        }
        Assert.False(Directory.Exists(dir2));

        using (var verifyEscort = new AetheriaTacticalHost(_assets, escortLeague, escortConfig))
        {
            var vr = ValhallaReplayVerifier.Verify(escortEnv, verifyEscort, escortFix, new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() });
            Assert.True(vr.IsMatch, vr.MismatchReason ?? string.Empty);
        }

        using (var hostRaid = new AetheriaTacticalHost(_assets, raidLeague, raidConfig))
        {
            var runRaid = ValhallaMatchRunner.Run(hostRaid, raidFix, new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() }, captureReplay: true);
            Assert.NotNull(runRaid.Replay);
            raidEnv = ValhallaReplayEnvelope.Read(runRaid.Replay.ToBytes());
        }

        using (var verifyRaid = new AetheriaTacticalHost(_assets, raidLeague, raidConfig))
        {
            var vr = ValhallaReplayVerifier.Verify(raidEnv, verifyRaid, raidFix, new IEinherjarBrain[] { new UtilityEinherjarBrain(), new GoapEinherjarBrain() });
            Assert.True(vr.IsMatch, vr.MismatchReason ?? string.Empty);
        }

        var leagueCtxField = typeof(AetheriaTacticalHost).GetField("_leagueContext", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(leagueCtxField);

        // Escort objective digest sensitivity (zero Step calls: isolates WriteDigest from tick/time)
        using (var digestEscort = new AetheriaTacticalHost(_assets, escortLeague, escortConfig))
        {
            digestEscort.InitializeForFixture(escortFix, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });
            var escortCtx = (TacticalLeagueContext)leagueCtxField.GetValue(digestEscort);
            var convoy = digestEscort.Zone.Entities.OfType<Ship>().Single(s => s.Faction?.Name == "EscortConvoy");

            byte[] od0 = CaptureObjectiveDigest(digestEscort.Objective);
            ulong d0 = digestEscort.ComputeStateDigest();

            convoy.Hull.Durability *= 0.5f;
            digestEscort.Objective.AfterStep(escortCtx, 0f);
            byte[] od1 = CaptureObjectiveDigest(digestEscort.Objective);
            ulong d1 = digestEscort.ComputeStateDigest();
            Assert.NotEqual(od0, od1);
            Assert.NotEqual(d0, d1);

            convoy.Position = new CultMath.float3(convoy.Position.x + 25f, convoy.Position.y, convoy.Position.z);
            digestEscort.Objective.AfterStep(escortCtx, 0f);
            byte[] od2 = CaptureObjectiveDigest(digestEscort.Objective);
            ulong d2 = digestEscort.ComputeStateDigest();
            Assert.NotEqual(od1, od2);
            Assert.NotEqual(d1, d2);
        }

        // Raid objective digest sensitivity (zero Step calls: station armor, hull, and removal)
        using (var digestRaid = new AetheriaTacticalHost(_assets, raidLeague, raidConfig))
        {
            digestRaid.InitializeForFixture(raidFix, new IEinherjarBrain[] { new HoldBrain(), new HoldBrain() });
            var raidCtx = (TacticalLeagueContext)leagueCtxField.GetValue(digestRaid);
            var station = digestRaid.Zone.Entities.OfType<OrbitalEntity>().Single(o => !o.OrbitData.IsSet() && o.Faction?.ShortName == "S1");

            byte[] rd0 = CaptureObjectiveDigest(digestRaid.Objective);
            ulong d0 = digestRaid.ComputeStateDigest();

            ZeroEntityArmor(station);
            digestRaid.Objective.AfterStep(raidCtx, 0f);
            byte[] rd1 = CaptureObjectiveDigest(digestRaid.Objective);
            ulong d1 = digestRaid.ComputeStateDigest();
            Assert.NotEqual(rd0, rd1);
            Assert.NotEqual(d0, d1);

            station.Hull.Durability *= 0.5f;
            digestRaid.Objective.AfterStep(raidCtx, 0f);
            byte[] rd2 = CaptureObjectiveDigest(digestRaid.Objective);
            ulong d2 = digestRaid.ComputeStateDigest();
            Assert.NotEqual(rd1, rd2);
            Assert.NotEqual(d1, d2);

            digestRaid.Zone.Remove(station);
            digestRaid.Objective.AfterStep(raidCtx, 0f);
            byte[] rd3 = CaptureObjectiveDigest(digestRaid.Objective);
            ulong d3 = digestRaid.ComputeStateDigest();
            Assert.NotEqual(rd2, rd3);
            Assert.NotEqual(d2, d3);
        }
    }

    private void VerifyTournamentParity(
        ITacticalLeague league,
        string scenarioId,
        string[] expectedRoles,
        int expectedMetricCount,
        string[] bots,
        IReadOnlyDictionary<string, BotEntryMeta> meta,
        Func<string, IEinherjarBrain> makeBrain,
        DateTimeOffset ts)
    {
        var config = CreateConfig(league);
        var seeds = new[]
        {
            new ScenarioSeedSpec(scenarioId, 10),
            new ScenarioSeedSpec(scenarioId, 20)
        };

        var seq = ValhallaTournamentRunner.Run(
            $"{scenarioId}-seq",
            BenchmarkTrack.Quick,
            config,
            seeds,
            bots,
            meta,
            () => new AetheriaTacticalHost(_assets, league, config),
            makeBrain,
            ts,
            mirrors: 2,
            captureReplays: false,
            maxParallelism: 1);

        var par = ValhallaTournamentRunner.Run(
            $"{scenarioId}-par",
            BenchmarkTrack.Quick,
            config,
            seeds,
            bots,
            meta,
            () => new AetheriaTacticalHost(_assets, league, config),
            makeBrain,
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

            foreach (var sr in seq.Fixtures[i].SideResults)
            {
                Assert.Equal(expectedMetricCount, sr.Metrics.Count);
                foreach (var kv in sr.Metrics)
                    Assert.True(double.IsFinite(kv.Value), $"Non-finite metric {kv.Key}={kv.Value}");
            }
        }

        Assert.Equal(seq.Leaderboard.Count, par.Leaderboard.Count);
        for (int i = 0; i < seq.Leaderboard.Count; i++)
        {
            var sb = seq.Leaderboard[i];
            var pb = par.Leaderboard[i];
            Assert.Equal(sb.BotId, pb.BotId);
            Assert.Equal(sb.Wins, pb.Wins);
            Assert.Equal(sb.Losses, pb.Losses);
            Assert.Equal(sb.Draws, pb.Draws);
            Assert.Equal(sb.ConservativeScore, pb.ConservativeScore);
            Assert.Equal(0, pb.Faulted);

            Assert.Equal(sb.RoleCounts[expectedRoles[0]], sb.RoleCounts[expectedRoles[1]]);
            Assert.True(sb.RoleCounts[expectedRoles[0]] > 0);
        }
    }

    private static byte[] CaptureObjectiveDigest(ITacticalObjective objective)
    {
        using var ms = new MemoryStream(128);
        using (var bw = new BinaryWriter(ms))
        {
            objective.WriteDigest(bw);
            bw.Flush();
        }
        return ms.ToArray();
    }

    private static void KillTargetWithRealShot(AetheriaTacticalHost host, Ship shooter, Entity target, double dt, float damageOverride)
    {
        var weapon = shooter.Weapons.First(w => FireControl.FuseOf(w.Item, out _) == null && !(w is LockWeapon));
        for (int attempt = 0; attempt < 90 && host.Zone.Entities.Contains(target) && !host.IsCompleted; attempt++)
        {
            if (attempt % 4 == 0)
            {
                if (!shooter.VisibleEntities.Contains(target))
                {
                    shooter.EntityInfoGathered[target] = 0f;
                    shooter.EntityInfoGathered[target] = 1f;
                }
                shooter.SetTarget(new TargetRef(target));
                float2 delta = target.Position.xz - shooter.Position.xz;
                float dist = length(delta);
                float2 dir = dist > 1e-4f ? delta / dist : new float2(1f, 0f);
                if (dist > weapon.Range * 0.8f && shooter.Zone.Entities.Contains(shooter))
                {
                    float2 closePos = target.Position.xz - dir * Math.Min(40f, weapon.Range * 0.5f);
                    shooter.Position = float3(closePos.x, shooter.Position.y, closePos.y);
                }
                shooter.Direction = dir;
                shooter.Aim = float3(dir.x, 0f, dir.y);
                FireControl.Fire(weapon, weapon.Item, shooter, damageOverride: damageOverride);
            }
            host.Step(dt);
        }
    }

    private static void ZeroEntityArmor(Entity entity)
    {
        if (entity?.Parts == null) return;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.OuterArmor != null)
            {
                for (int x = 0; x < part.OuterArmor.GetLength(0); x++)
                    for (int y = 0; y < part.OuterArmor.GetLength(1); y++)
                        part.OuterArmor[x, y] = 0f;
            }
            if (part.IsTwoSided && part.InnerArmor != null)
            {
                for (int x = 0; x < part.InnerArmor.GetLength(0); x++)
                    for (int y = 0; y < part.InnerArmor.GetLength(1); y++)
                        part.InnerArmor[x, y] = 0f;
            }
        }
    }

    private sealed class HoldBrain : IEinherjarBrain
    {
        public BrainKey Key => EinherjarBrains.Utility;
        public void Reset(int matchSeed, uint actorId, uint teamId) { }
        public TacticalIntent Decide(in EinheriObservation obs) =>
            TacticalIntent.Hold(obs.Self.Position + obs.Self.Forward * 10f, EinheriFirePolicy.HoldFire);
    }

    private sealed class ZoneRecordingBrain : IEinherjarBrain
    {
        public BrainKey Key => EinherjarBrains.Utility;
        public EinheriZonePressure LastObservedZone { get; private set; }
        public bool SawEngagableStructure { get; private set; }
        public bool SawObjectiveWithSmartObject { get; private set; }
        public bool SawHostileCombatant { get; private set; }

        public void Reset(int matchSeed, uint actorId, uint teamId) { }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            LastObservedZone = obs.Zone;
            for (int i = 0; i < obs.Contacts.Length; i++)
            {
                var c = obs.Contacts[i];
                if (c.Kind == EinheriContactKind.Structure && c.CanEngage)
                    SawEngagableStructure = true;
                if (c.Kind == EinheriContactKind.Objective && c.SmartObject.HasArchetype)
                    SawObjectiveWithSmartObject = true;
                if (c.Kind == EinheriContactKind.HostileCombatant)
                    SawHostileCombatant = true;
            }
            return TacticalIntent.Hold(obs.Self.Position + obs.Self.Forward * 10f, EinheriFirePolicy.HoldFire);
        }
    }

    private sealed class CrossRegistrationProbeLeague : ITacticalLeague
    {
        public bool AllGuardsPassed { get; private set; }

        public string VerseId => "aetheria.tactical";
        public int Revision => 1;
        public string LeagueId => "cross-reg-probe";
        public VerseRosterSpec Roster { get; } = VerseRosterSpec.Symmetric(2, 1, "duelist");
        public double MaxSimSeconds => 5.0;
        public double FixedDt => SimClock.GameStep;

        public VerseConfig CreateVerseConfig(string codeRev, string catalogRev, HostDeterminismClass hostClass, double cpuBudgetMs = 0.0, CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory) =>
            new VerseConfig(VerseId, Revision, LeagueId, codeRev, catalogRev, hostClass, Roster, MaxSimSeconds, FixedDt, cpuBudgetMs, cpuPolicy, AetheriaSmartObjects.Ontology.ComputeCanonicalDigest());

        public ITacticalObjective CreateObjective() => new Objective(this);

        private sealed class Objective : ITacticalObjective
        {
            private readonly CrossRegistrationProbeLeague _owner;
            public bool IsCompleted => false;
            public int WinnerSideId => -1;
            public Objective(CrossRegistrationProbeLeague owner) => _owner = owner;

            public void Stage(TacticalLeagueContext ctx)
            {
                var s0 = ctx.SpawnStarterShip(new float2(-80f, 0f), new float2(1f, 0f));
                var s1 = ctx.SpawnStarterShip(new float2(80f, 0f), new float2(-1f, 0f));
                var convoy = ctx.SpawnStarterShip(new float2(0f, 0f), new float2(1f, 0f));

                var convoyFaction = new Faction
                {
                    Name = "EscortConvoy",
                    ShortName = "CV",
                    Doctrine = FactionDoctrine.Default(ctx.ItemManager.GameplaySettings)
                };
                convoy.Faction = convoyFaction;
                ctx.Zone.Admit(convoy, piloted: false);

                ctx.RegisterSideShip(0, s0);
                ctx.RegisterSideShip(1, s1);
                ctx.RegisterObjectiveEntity(0, convoy);

                // Non-Zone entity throws
                var orphan = ctx.SpawnStarterShip(new float2(0f, 120f), new float2(1f, 0f));
                Assert.Throws<InvalidOperationException>(() => ctx.RegisterObjectiveEntity(0, orphan));

                // RegisterObjectiveEntity on tracked ship throws
                Assert.Throws<InvalidOperationException>(() => ctx.RegisterObjectiveEntity(0, s0));
                // Conflicting ownerSideId throws
                Assert.Throws<InvalidOperationException>(() => ctx.RegisterObjectiveEntity(1, convoy));
                // AssignShipToSide on objective entity throws BEFORE mutating convoy.Faction
                Assert.Throws<InvalidOperationException>(() => ctx.AssignShipToSide(1, convoy));
                Assert.Same(convoyFaction, convoy.Faction);
                // RegisterSideShip on objective entity throws BEFORE mutating convoy.Faction
                Assert.Throws<InvalidOperationException>(() => ctx.RegisterSideShip(1, convoy));
                Assert.Same(convoyFaction, convoy.Faction);

                _owner.AllGuardsPassed = true;
            }

            public void AfterStep(TacticalLeagueContext ctx, float dt) { }
            public EinheriZonePressure GetZonePressure(int sideId, Ship ship) => EinheriZonePressure.None;
            public void WriteDigest(BinaryWriter writer) => writer.Write(false);
            public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics) =>
                TacticalPlacementHelper.RankSides(sideMetrics);
        }
    }
}
