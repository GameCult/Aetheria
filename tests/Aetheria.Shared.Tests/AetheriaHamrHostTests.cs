using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using GameCult.Einherjar.Policy;
using GameCult.Hamr;
using GameCult.Valhalla;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class AetheriaHamrHostTests : IClassFixture<ArenaAssetsFixture>
{
    private const string CodeRev = "cut-v3-hamr-test";

    private const string ValidDslSource = @"
policy ""hamr_test_kiter"":
    rule fight(when=best_hostile.exists):
        engage_target(best_hostile, 140.0, fire_when_aligned, 0.9, 1.0, 20)
    rule wait:
        hold(fire_policy=hold_fire, reason_code=40)
";

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly AetheriaArenaAssets _assets;

    public AetheriaHamrHostTests(ArenaAssetsFixture fixture)
    {
        _assets = fixture.Assets;
    }

    private sealed class TempSessionDir : IDisposable
    {
        public string Path { get; }

        public TempSessionDir(string prefix = "aeth-hamr-test-")
        {
            Path = Directory.CreateDirectory(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"))).FullName;
        }

        public string Child(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private VerseConfig CreateConfig(ITacticalLeague league)
    {
        return league.CreateVerseConfig(
            CodeRev,
            _assets.CatalogRev,
            HostDeterminismClass.Current());
    }

    private static AetheriaHamrHost CreateHost(
        AetheriaArenaAssets assets,
        ITacticalLeague league,
        int seed,
        int controlledSide = 0,
        Func<IEinherjarBrain> opponentFactory = null)
    {
        VerseConfig config = league.CreateVerseConfig(CodeRev, assets.CatalogRev, HostDeterminismClass.Current());
        int sideCount = league.Roster.SideCount;
        var botIds = new string[sideCount];
        var brains = new IEinherjarBrain[sideCount];
        opponentFactory ??= () => new GoapEinherjarBrain();

        for (int s = 0; s < sideCount; s++)
        {
            if (s == controlledSide)
            {
                botIds[s] = "aetheria.hamr";
                brains[s] = null;
            }
            else
            {
                botIds[s] = "opponent";
                brains[s] = opponentFactory();
            }
        }

        var fixture = new MatchFixture(
            fixtureIndex: 0,
            scenarioId: league.LeagueId,
            seed: seed,
            variantTag: string.Empty,
            sides: league.Roster.Sides.ToArray(),
            sideBotIds: botIds);

        return new AetheriaHamrHost(assets, league, config, fixture, controlledSide, brains);
    }

    private static HamrSession CreateHeadlessSession(AetheriaHamrHost host, string sessionDir, double idleTimeoutS = 60.0)
    {
        var opts = new HamrSessionOptions(sessionDir)
        {
            InitialSettleFrames = 0,
            WindowEndSettleFrames = 0,
            EnableVideoEncoding = false,
            IdleTimeoutSec = idleTimeoutS,
            DefaultCaptureFps = 10.0
        };
        var session = new HamrSession(host, opts, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
        session.BeginSession();
        return session;
    }

    private static JsonDocument RunSessionCommand(AetheriaHamrHost host, HamrSession session, int stepIndex, string cmdJson)
    {
        string cmdPath = Path.Combine(session.SessionDir, $"cmd_{stepIndex:D4}.json");
        File.WriteAllText(cmdPath, cmdJson, Utf8NoBom);

        double fixedDt = host.TacticalHost.Config.FixedDt;
        int guard = 0;
        while (!host.ExitRequested && session.NextStepIndex == stepIndex && session.Phase != HamrSessionPhase.Done)
        {
            if (++guard > 20000)
                throw new TimeoutException($"HamrSession step {stepIndex} exceeded 20000 iterations (phase={session.Phase}).");

            if (session.Phase == HamrSessionPhase.RunningWindow)
            {
                session.StepProcessFrame(fixedDt);
                if (session.Phase == HamrSessionPhase.RunningWindow)
                    session.StepSimulationTick(fixedDt);
            }
            else
            {
                session.StepProcessFrame(0.02);
            }
        }

        string statePath = Path.Combine(session.SessionDir, $"state_{stepIndex:D4}.json");
        return ReadPureAsciiJson(statePath);
    }

    private static JsonDocument ReadPureAsciiJson(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, $"BOM found in {path}");
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            Assert.True(b <= 0x7E, $"Non-ASCII byte 0x{b:X2} at offset {i} in {path}");
        }

        string text = Encoding.ASCII.GetString(bytes);
        Assert.DoesNotContain("NaN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Infinity", text, StringComparison.Ordinal);
        return JsonDocument.Parse(text);
    }

    private static void AssertPureAscii(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            Assert.True(c <= 0x7E, $"Non-ASCII char U+{(int)c:X4} at index {i}.");
        }
    }

    [Fact]
    public void HamrHost_AllFourLeagues_ReadyAndStepZero_PureAscii()
    {
        var cases = new (ITacticalLeague League, int ControlledSide)[]
        {
            (new DuelistLeague(), 0),
            (new BattleRoyaleLeague(new BattleRoyaleOptions { SideCount = 4 }), 0),
            (new EscortLeague(), 0),
            (new EscortLeague(), 1),
            (new RaidLeague(), 0),
            (new RaidLeague(), 1)
        };

        foreach (var (league, side) in cases)
        {
            using var tmp = new TempSessionDir($"aeth-hamr-{league.LeagueId}-s{side}-");
            using var host = CreateHost(_assets, league, seed: 42, controlledSide: side);
            HamrSession session = CreateHeadlessSession(host, tmp.Path);

            Assert.Equal(HamrSessionPhase.IdleWaitingForCommand, session.Phase);
            string readyPath = tmp.Child("ready.json");
            string state0Path = tmp.Child("state_0000.json");
            Assert.True(File.Exists(readyPath));
            Assert.True(File.Exists(state0Path));

            using JsonDocument ready = ReadPureAsciiJson(readyPath);
            JsonElement root = ready.RootElement;
            Assert.Equal(0, root.GetProperty("step").GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("frame_path").ValueKind);
            Assert.False(root.GetProperty("ffmpeg_available").GetBoolean());

            var brains = root.GetProperty("registered_brains").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("einherjar.goap", brains);
            Assert.Contains("einherjar.utility", brains);
            Assert.Contains("einherjar.behaviortree", brains);

            var affordances = root.GetProperty("registered_affordances").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Equal(8, affordances.Length);
            Assert.Contains("dock_station", affordances);

            using JsonDocument state0 = ReadPureAsciiJson(state0Path);
            Assert.Equal(0, state0.RootElement.GetProperty("step").GetInt32());
            Assert.Equal(0u, state0.RootElement.GetProperty("tick_index").GetUInt32());
            JsonElement self0 = state0.RootElement.GetProperty("observation_summary").GetProperty("self");
            Assert.True(self0.GetProperty("health_ratio").GetSingle() > 0f);
            Assert.True(self0.GetProperty("can_fire").GetBoolean(), $"{league.LeagueId} side {side}: expected can_fire at t=0.");
            Assert.True(self0.GetProperty("max_weapon_range").GetSingle() > 0f, $"{league.LeagueId} side {side}: expected max_weapon_range > 0 at t=0.");
            Assert.True(self0.GetProperty("preferred_range").GetSingle() > 0f, $"{league.LeagueId} side {side}: expected preferred_range > 0 at t=0.");
        }

        // UnitCount != 1 fail-fast guard.
        var badEscort = new EscortLeague(new EscortOptions { DefenderShipCount = 2 });
        Assert.Throws<ArgumentException>(() => CreateHost(_assets, badEscort, seed: 1, controlledSide: 0));
        var badRaid = new RaidLeague(new RaidOptions { AttackerShipCount = 2 });
        Assert.Throws<ArgumentException>(() => CreateHost(_assets, badRaid, seed: 1, controlledSide: 0));
    }

    [Fact]
    public void HamrHost_AllFourModes_SingleStepViaSideDriver()
    {
        using var tmp = new TempSessionDir();
        var league = new DuelistLeague(new DuelistOptions { BaseSeparation = 60f });
        using var host = CreateHost(_assets, league, seed: 42, controlledSide: 0);
        HamrSession session = CreateHeadlessSession(host, tmp.Path);

        double dt = league.FixedDt;
        long expectedTick = 0;

        // 1. Brain mode (goap).
        int brainTicks = (int)Math.Ceiling(1.5 / dt);
        using (JsonDocument s1 = RunSessionCommand(host, session, 1, @"{""mode"":""brain"",""brain_id"":""einherjar.goap"",""duration_s"":1.5}"))
        {
            expectedTick += brainTicks;
            Assert.Equal(expectedTick, host.TacticalHost.TickCount);
            Assert.Equal("brain", s1.RootElement.GetProperty("mode").GetString());
            Assert.Equal((uint)expectedTick, s1.RootElement.GetProperty("tick_index").GetUInt32());
        }

        // Read a real observed hostile handle_id from state_0001.json (or state_0000.json).
        ulong targetHandle = 0;
        using (JsonDocument s1Read = ReadPureAsciiJson(tmp.Child("state_0001.json")))
        {
            foreach (JsonElement c in s1Read.RootElement.GetProperty("observation_summary").GetProperty("contacts").EnumerateArray())
            {
                if (string.Equals(c.GetProperty("kind").GetString(), "hostile_combatant", StringComparison.Ordinal))
                {
                    targetHandle = c.GetProperty("handle_id").GetUInt64();
                    break;
                }
            }
        }
        Assert.NotEqual(0UL, targetHandle);

        // 2. Intent mode (engage_target on real handle).
        int intentTicks = (int)Math.Ceiling(0.1 / dt);
        using (JsonDocument s2 = RunSessionCommand(
            host,
            session,
            2,
            string.Format(CultureInfo.InvariantCulture, @"{{""mode"":""intent"",""intent"":{{""kind"":""engage_target"",""target_handle"":{0}}},""duration_s"":0.1}}", targetHandle)))
        {
            expectedTick += intentTicks;
            Assert.Equal(expectedTick, host.TacticalHost.TickCount);
            Assert.Equal("intent", s2.RootElement.GetProperty("mode").GetString());
            Assert.Equal("engage_target", s2.RootElement.GetProperty("active_intent_kind").GetString());
        }

        // 3. Policy mode (Pythonic DSL).
        int policyTicks = (int)Math.Ceiling(0.1 / dt);
        string policyCmd = JsonSerializer.Serialize(new
        {
            mode = "policy",
            policy_source = ValidDslSource,
            duration_s = 0.1
        });
        using (JsonDocument s3 = RunSessionCommand(host, session, 3, policyCmd))
        {
            expectedTick += policyTicks;
            Assert.Equal(expectedTick, host.TacticalHost.TickCount);
            Assert.Equal("policy", s3.RootElement.GetProperty("mode").GetString());
            Assert.Equal("hamr_test_kiter", s3.RootElement.GetProperty("policy_telemetry").GetProperty("policy_name").GetString());
        }

        // 4. Raw mode (throttle + fire).
        int rawTicks = (int)Math.Ceiling(0.1 / dt);
        using (JsonDocument s4 = RunSessionCommand(host, session, 4, @"{""mode"":""raw"",""raw"":{""throttle"":1.0,""fire"":true},""duration_s"":0.1}"))
        {
            expectedTick += rawTicks;
            Assert.Equal(expectedTick, host.TacticalHost.TickCount);
            Assert.Equal("raw", s4.RootElement.GetProperty("mode").GetString());
            Assert.True(s4.RootElement.GetProperty("is_raw_probe").GetBoolean());
        }
    }

    [Fact]
    public void HamrHost_BreakWhen_AndTransactionalPolicyError()
    {
        using var tmp = new TempSessionDir();
        var league = new DuelistLeague();
        using var host = CreateHost(_assets, league, seed: 7, controlledSide: 0);
        HamrSession session = CreateHeadlessSession(host, tmp.Path);

        string breakCmd = @"{""mode"":""brain"",""brain_id"":""einherjar.goap"",""duration_s"":5.0,""break_when"":{""name"":""early_time"",""when"":""self.health <= 1.0"",""min_elapsed_s"":0.05}}";
        using (JsonDocument s1 = RunSessionCommand(host, session, 1, breakCmd))
        {
            Assert.Equal("break_when", s1.RootElement.GetProperty("window_end_reason").GetString());
            Assert.Equal("early_time", s1.RootElement.GetProperty("break_rule_triggered").GetString());
            Assert.True(host.TacticalHost.TickCount < 30);
            Assert.Equal((uint)host.TacticalHost.TickCount, s1.RootElement.GetProperty("tick_index").GetUInt32());
        }

        long ticksBeforeError = host.TacticalHost.TickCount;
        float3 posBeforeError = host.PrimaryShip.Position;

        string badPolicyCmd = JsonSerializer.Serialize(new
        {
            mode = "policy",
            policy_source = "policy \"broken\":\n    if invalid syntax >>>\n",
            duration_s = 1.0,
            dev_ops = new[] { new { teleport = new[] { 999f, 999f } } }
        });

        using (JsonDocument s2 = RunSessionCommand(host, session, 2, badPolicyCmd))
        {
            Assert.Equal("policy_compile_error", s2.RootElement.GetProperty("window_end_reason").GetString());
            Assert.False(string.IsNullOrEmpty(s2.RootElement.GetProperty("policy_telemetry").GetProperty("compile_error").GetString()));
            Assert.Equal(ticksBeforeError, host.TacticalHost.TickCount);
            Assert.Equal(posBeforeError, host.PrimaryShip.Position);
        }
    }

    [Fact]
    public void HamrHost_DevOps_TeleportResetAndPostResetEvents()
    {
        using var tmp = new TempSessionDir();
        var league = new DuelistLeague();
        using var host = CreateHost(_assets, league, seed: 11, controlledSide: 0);
        HamrSession session = CreateHeadlessSession(host, tmp.Path);

        // 2D teleport.
        using (JsonDocument s1 = RunSessionCommand(host, session, 1, @"{""duration_s"":0,""dev_ops"":[{""teleport"":[123.5,-45.5]}]}"))
        {
            Assert.Equal(123.5f, host.PrimaryShip.Position.x, 3);
            Assert.Equal(-45.5f, host.PrimaryShip.Position.z, 3);
            Assert.Equal(float2.zero, host.PrimaryShip.Velocity);
            string[] events = s1.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("dev_op:teleport:123.5,-45.5", events);
        }

        // 3D teleport with Y ignored.
        using (JsonDocument s2 = RunSessionCommand(host, session, 2, @"{""duration_s"":0,""dev_ops"":[{""teleport"":[10.0,42.0,-20.0]}]}"))
        {
            Assert.Equal(10.0f, host.PrimaryShip.Position.x, 3);
            Assert.Equal(-20.0f, host.PrimaryShip.Position.z, 3);
            Assert.Equal(host.PrimaryShip.LayerHeight, host.PrimaryShip.Position.y, 3);
            string[] events = s2.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("dev_op:teleport_y_ignored", events);
            Assert.Contains("dev_op:teleport:10.0,-20.0", events);
        }

        // Unsupported swap_archetype and custom_op.
        using (JsonDocument s3 = RunSessionCommand(host, session, 3, @"{""duration_s"":0,""dev_ops"":[{""swap_archetype"":""frigate"",""custom_op"":""heal_all""}]}"))
        {
            string[] events = s3.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("dev_op:unsupported_swap_archetype:frigate", events);
            Assert.Contains("dev_op:unsupported_custom_op:heal_all", events);
        }

        // Advance sim before reset.
        using (JsonDocument s4 = RunSessionCommand(host, session, 4, @"{""mode"":""brain"",""brain_id"":""einherjar.goap"",""duration_s"":0.2}"))
        {
            Assert.True(host.TacticalHost.TickCount > 0);
        }

        Zone oldZone = host.TacticalHost.Zone;
        Ship oldShip = host.PrimaryShip;

        // Reset.
        using (JsonDocument s5 = RunSessionCommand(host, session, 5, @"{""duration_s"":0,""dev_ops"":[{""reset"":true}]}"))
        {
            Assert.Equal(0L, host.TacticalHost.TickCount);
            Assert.Equal(0.0, host.TacticalHost.SimTime);
            Assert.NotSame(oldZone, host.TacticalHost.Zone);
            Assert.NotSame(oldShip, host.PrimaryShip);
            string[] events = s5.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("dev_op:reset", events);
        }

        // Post-reset Rx events still fire on the NEW Zone and NEW Ship.
        Zone newZone = host.TacticalHost.Zone;
        Ship newShip = host.PrimaryShip;
        Ship enemyShip = newZone.Entities.OfType<Ship>().First(s => !ReferenceEquals(s, newShip));

        newShip.DamageHull(5f);
        newZone.ShotResolved.OnNext(new ShotOutcome { Source = enemyShip, Target = newShip, Result = ShotResult.Hit });
        newZone.Contacted.OnNext(new ContactEvent(newShip, enemyShip, newShip.Position.xz, new float2(1f, 0f), 3.5f));

        using (JsonDocument s6 = RunSessionCommand(host, session, 6, @"{""duration_s"":0}"))
        {
            string[] events = s6.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("hull_damage:5.00", events);
            Assert.Contains("shot_resolved:target:Hit", events);
            Assert.Equal(1, s6.RootElement.GetProperty("collision_events").GetArrayLength());
            Assert.Equal("ship_contact", s6.RootElement.GetProperty("collision_events")[0].GetProperty("kind").GetString());
            Assert.Equal(newShip.LayerHeight, s6.RootElement.GetProperty("collision_events")[0].GetProperty("point")[1].GetSingle());
        }
    }

    [Fact]
    public void HamrHost_OpponentMatrix_IncludingMinionAndDslIsolation()
    {
        using var tmp = new TempSessionDir();
        string dslPath = tmp.Child("opp_kiter.py");
        File.WriteAllText(dslPath, ValidDslSource, Utf8NoBom);

        foreach (string spec in new[] { "goap", "utility", "bt", "behaviortree", "minion", "dsl:" + dslPath })
        {
            using var err = new StringWriter(CultureInfo.InvariantCulture);
            Assert.True(HamrCommand.TryCreateOpponentFactory(spec, err, out Func<IEinherjarBrain> factory, out IDisposable lifetime, out int exitCode), spec);
            using (lifetime)
            {
                Assert.Equal(0, exitCode);
                Assert.Equal(string.Empty, err.ToString());

                var league = new DuelistLeague();
                using var host = CreateHost(_assets, league, seed: 19, controlledSide: 0, opponentFactory: factory);
                using var subDir = new TempSessionDir($"aeth-opp-{spec.Replace(':', '_')}-");
                HamrSession session = CreateHeadlessSession(host, subDir.Path);

                using JsonDocument s1 = RunSessionCommand(host, session, 1, @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":0.1}");
                Assert.True(host.TacticalHost.TickCount > 0);

                if (spec == "minion")
                {
                    Ship opponentShip = host.TacticalHost.Zone.Entities.OfType<Ship>().First(s => !ReferenceEquals(s, host.PrimaryShip));
                    Assert.Contains(host.TacticalHost.Zone.Agents, a => ReferenceEquals(a.Ship, opponentShip));
                }
            }
        }

        // derelict-scramble with dsl:<path> must instantiate a fresh EinherjarPolicyBrain per opponent side.
        using (var err = new StringWriter(CultureInfo.InvariantCulture))
        {
            Assert.True(HamrCommand.TryCreateOpponentFactory("dsl:" + dslPath, err, out Func<IEinherjarBrain> dslFactory, out IDisposable dslLifetime, out int code));
            using var _ = dslLifetime;
            Assert.Equal(0, code);
            var brLeague = new BattleRoyaleLeague(new BattleRoyaleOptions { SideCount = 4 });
            var oppBrains = new IEinherjarBrain[] { null, dslFactory(), dslFactory(), dslFactory() };
            Assert.IsType<EinherjarPolicyBrain>(oppBrains[1]);
            Assert.IsType<EinherjarPolicyBrain>(oppBrains[2]);
            Assert.IsType<EinherjarPolicyBrain>(oppBrains[3]);
            Assert.NotSame(oppBrains[1], oppBrains[2]);
            Assert.NotSame(oppBrains[2], oppBrains[3]);
            Assert.NotSame(oppBrains[1], oppBrains[3]);

            var fixture = new MatchFixture(0, brLeague.LeagueId, 5, string.Empty, brLeague.Roster.Sides.ToArray(), new[] { "aetheria.hamr", "dsl", "dsl", "dsl" });
            using var brHost = new AetheriaHamrHost(_assets, brLeague, CreateConfig(brLeague), fixture, 0, oppBrains);
            Assert.True(brHost.TacticalHost.Zone.Entities.Contains(brHost.PrimaryShip));
        }
    }

    [Fact]
    public void HamrHost_ActorDeath_PostCompletion_AndMaxSimSeconds()
    {
        // A. Completing death in duelist-1v1: !isAlive precedes IsMatchEnded!
        {
            using var tmp = new TempSessionDir();
            var league = new DuelistLeague();
            using var host = CreateHost(_assets, league, seed: 42, controlledSide: 0);
            HamrSession session = CreateHeadlessSession(host, tmp.Path);

            Ship enemy = host.TacticalHost.Zone.Entities.OfType<Ship>().First(s => !ReferenceEquals(s, host.PrimaryShip));
            host.PrimaryShip.Shield?.Break();
            host.PrimaryShip.Hull.Durability = 0.01f;
            float2 enemyFront = enemy.Position.xz + enemy.Direction * 40f;
            host.ApplyDevOp(new HamrDevOp { Teleport = new[] { enemyFront.x, enemyFront.y } });

            using JsonDocument s1 = RunSessionCommand(
                host,
                session,
                1,
                @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":4.0,""break_when"":""self.health == 0""}");

            Assert.True(host.TacticalHost.IsCompleted);
            string[] events = s1.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains(events, e => e.StartsWith("actor_destroyed:cause=", StringComparison.Ordinal));
            Assert.Equal(1u, s1.RootElement.GetProperty("observation_summary").GetProperty("team_id").GetUInt32());
            Assert.Contains("match_completed:winner=2,outcome=defeat", events);
            Assert.Equal("blocked", s1.RootElement.GetProperty("execution_feedback").GetProperty("status").GetString());
            Assert.Equal("invalid_target", s1.RootElement.GetProperty("execution_feedback").GetProperty("failure_reason").GetString());
            Assert.True(s1.RootElement.GetProperty("execution_feedback").GetProperty("is_terminal").GetBoolean());
            Assert.Equal(0f, s1.RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle());

            // Dead precedes IsMatchEnded on EstimateAffordance too.
            EinheriAffordanceEstimate est = host.Actor.EstimateAffordance(TacticalIntent.Hold());
            Assert.False(est.IsExecutable);
            Assert.Equal(EinheriFailureReason.InvalidTarget, est.Reason);

            long frozenTicks = host.TacticalHost.TickCount;
            double frozenSim = host.TacticalHost.SimTime;

            using JsonDocument s2 = RunSessionCommand(host, session, 2, @"{""duration_s"":0}");
            Assert.Equal("invalid_target", s2.RootElement.GetProperty("affordance_estimate").GetProperty("reason").GetString());
            Assert.Equal("invalid_target", s2.RootElement.GetProperty("execution_feedback").GetProperty("failure_reason").GetString());
            Assert.True(s2.RootElement.GetProperty("execution_feedback").GetProperty("is_terminal").GetBoolean());
            Assert.Equal(0f, s2.RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle());
            Assert.False(s2.RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("can_fire").GetBoolean());
            Assert.Equal(frozenTicks, host.TacticalHost.TickCount);
            Assert.Equal(frozenSim, host.TacticalHost.SimTime);
        }

        // B. Non-completing death in derelict-scramble (with >= 2 survivors).
        {
            using var tmp = new TempSessionDir();
            var brLeague = new BattleRoyaleLeague(new BattleRoyaleOptions
            {
                SideCount = 4,
                InitialSafeRadius = 200f,
                FinalSafeRadius = 180f,
                ShrinkStartSec = 0.0,
                ShrinkEndSec = 0.01,
                SpawnRingFraction = 0.5f,
                StormDeathWindowSec = 0.05,
                StormBaseTempRateKPerSec = 50000f
            });
            using var host = CreateHost(_assets, brLeague, seed: 5, controlledSide: 0);
            HamrSession session = CreateHeadlessSession(host, tmp.Path);

            host.ApplyDevOp(new HamrDevOp { Teleport = new[] { 500f, 500f } });
            using JsonDocument s1 = RunSessionCommand(
                host,
                session,
                1,
                @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":2.0,""break_when"":""self.health == 0""}");

            Assert.False(host.TacticalHost.IsCompleted);
            string[] events = s1.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("actor_destroyed:cause=Heatstroke", events);
            Assert.Equal("invalid_target", s1.RootElement.GetProperty("execution_feedback").GetProperty("failure_reason").GetString());
            Assert.True(s1.RootElement.GetProperty("execution_feedback").GetProperty("is_terminal").GetBoolean());
            Assert.Equal(0f, s1.RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle());

            long frozenTicks = host.TacticalHost.TickCount;
            double frozenSim = host.TacticalHost.SimTime;
            using JsonDocument s2 = RunSessionCommand(host, session, 2, @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":0.2}");
            Assert.Equal("invalid_target", s2.RootElement.GetProperty("affordance_estimate").GetProperty("reason").GetString());
            Assert.Equal("invalid_target", s2.RootElement.GetProperty("execution_feedback").GetProperty("failure_reason").GetString());
            Assert.True(s2.RootElement.GetProperty("execution_feedback").GetProperty("is_terminal").GetBoolean());
            Assert.Equal(frozenTicks, host.TacticalHost.TickCount);
            Assert.Equal(frozenSim, host.TacticalHost.SimTime);
        }

        // C. Surviving completion in duelist-1v1.
        {
            using var tmp = new TempSessionDir();
            Assert.True(PythonicPolicyParser.TryCompile("policy \"hold_only\":\n    rule wait:\n        hold()\n", out CompiledPolicy holdPolicy, out _, AetheriaSmartObjects.Ontology));
            var league = new DuelistLeague(new DuelistOptions { BaseSeparation = 60f });
            using var host = CreateHost(_assets, league, seed: 42, controlledSide: 0, opponentFactory: () => new EinherjarPolicyBrain(holdPolicy));
            HamrSession session = CreateHeadlessSession(host, tmp.Path);

            Ship enemy = host.TacticalHost.Zone.Entities.OfType<Ship>().First(s => !ReferenceEquals(s, host.PrimaryShip));
            enemy.Shield?.Break();
            enemy.Hull.Durability = 0.01f;

            EinheriObservation initObs = host.Actor.Observe();
            uint actorId = initObs.Tick.ActorId;
            uint teamId = initObs.Tick.TeamId;
            int matchSeed = initObs.Tick.MatchSeed;
            float dtVal = initObs.Tick.Dt;

            using JsonDocument s1 = RunSessionCommand(host, session, 1, @"{""mode"":""brain"",""brain_id"":""einherjar.goap"",""duration_s"":4.0}");
            Assert.True(host.TacticalHost.IsCompleted);

            long frozenTicks = host.TacticalHost.TickCount;
            double frozenSim = host.TacticalHost.SimTime;
            EinheriAffordanceEstimate est = host.Actor.EstimateAffordance(TacticalIntent.Hold());
            Assert.False(est.IsExecutable);
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, est.Reason);

            EinheriExecutionFeedback fb = host.Actor.Execute(TacticalIntent.Hold());
            Assert.Equal(EinheriIntentStatus.Blocked, fb.Status);
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, fb.FailureReason);
            Assert.True(fb.IsTerminal);

            EinheriObservation postObs = host.Actor.Observe();
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, postObs.LastFeedback.FailureReason);
            Assert.True(postObs.LastFeedback.IsTerminal);
            Assert.Equal(actorId, postObs.Tick.ActorId);
            Assert.Equal(teamId, postObs.Tick.TeamId);
            Assert.Equal(matchSeed, postObs.Tick.MatchSeed);
            Assert.Equal(dtVal, postObs.Tick.Dt);
            Assert.Equal(frozenTicks, host.TacticalHost.TickCount);
            Assert.Equal(frozenSim, host.TacticalHost.SimTime);
        }

        // D. MaxSimSeconds timeout.
        {
            using var tmp = new TempSessionDir();
            var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 0.1 });
            using var host = CreateHost(_assets, league, seed: 3, controlledSide: 0);
            HamrSession session = CreateHeadlessSession(host, tmp.Path);

            using JsonDocument s1 = RunSessionCommand(host, session, 1, @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":0.5}");
            string[] events = s1.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains(events, e => e.StartsWith("match_timeout:sim_time_s=", StringComparison.Ordinal));
            Assert.Equal("precondition_not_met", s1.RootElement.GetProperty("execution_feedback").GetProperty("failure_reason").GetString());
            Assert.True(s1.RootElement.GetProperty("execution_feedback").GetProperty("is_terminal").GetBoolean());

            long frozenTicks = host.TacticalHost.TickCount;
            double frozenSim = host.TacticalHost.SimTime;
            EinheriAffordanceEstimate est = host.Actor.EstimateAffordance(TacticalIntent.Hold());
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, est.Reason);
            EinheriExecutionFeedback fb = host.Actor.Execute(TacticalIntent.Hold());
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, fb.FailureReason);
            Assert.True(fb.IsTerminal);
            Assert.Equal(frozenTicks, host.TacticalHost.TickCount);
            Assert.Equal(frozenSim, host.TacticalHost.SimTime);

            // Regression for observe-stale-fb-after-end: out-of-band ship death after PreconditionNotMet
            // must immediately report InvalidTarget in Observe(), matching EstimateAffordance and HealthRatio == 0.
            Ship victim = host.PrimaryShip;
            victim.Hull.Durability = 0.01f;
            victim.DamageHull(50f);
            host.TacticalHost.Zone.Update((float)league.FixedDt);

            EinheriObservation deadAfterTimeoutObs = host.Actor.Observe();
            Assert.Equal(0f, deadAfterTimeoutObs.Self.HealthRatio);
            Assert.False(deadAfterTimeoutObs.Self.CanFire);
            Assert.Equal(EinheriIntentStatus.Blocked, deadAfterTimeoutObs.LastFeedback.Status);
            Assert.Equal(EinheriFailureReason.InvalidTarget, deadAfterTimeoutObs.LastFeedback.FailureReason);
            Assert.True(deadAfterTimeoutObs.LastFeedback.IsTerminal);
            Assert.Equal(EinheriFailureReason.InvalidTarget, host.Actor.EstimateAffordance(TacticalIntent.Hold()).Reason);
        }
    }

    [Fact]
    public void HamrHost_CollisionOtherHandle_ReturnsZeroWhenUnmapped()
    {
        using var tmp = new TempSessionDir();
        var league = new EscortLeague();
        using var host = CreateHost(_assets, league, seed: 8, controlledSide: 0);
        HamrSession session = CreateHeadlessSession(host, tmp.Path);

        // Escort convoy ship is an objective entity not registered as a hostile contact on side 0's adapter.
        Ship convoy = host.TacticalHost.Zone.Entities.OfType<Ship>()
            .First(s => string.Equals(s.Faction?.Name, "EscortConvoy", StringComparison.Ordinal));
        convoy.Position = new float3(host.PrimaryShip.Position.x + 1f, convoy.LayerHeight, host.PrimaryShip.Position.z);
        convoy.Velocity = new float2(-10f, 0f);
        host.PrimaryShip.Velocity = new float2(10f, 0f);

        string cmd = string.Format(CultureInfo.InvariantCulture, @"{{""mode"":""intent"",""intent"":{{""kind"":""hold""}},""duration_s"":{0}}}", league.FixedDt);
        using JsonDocument s1 = RunSessionCommand(host, session, 1, cmd);
        JsonElement collisions = s1.RootElement.GetProperty("collision_events");
        Assert.True(collisions.GetArrayLength() >= 1);
        Assert.Equal(0UL, collisions[0].GetProperty("other_handle").GetUInt64());
        Assert.Equal("ship_contact", collisions[0].GetProperty("kind").GetString());
        Assert.Equal(host.PrimaryShip.LayerHeight, collisions[0].GetProperty("point")[1].GetSingle());
    }

    [Fact]
    public void HamrCommand_CliValidation_ExitCodesAndNoSeedRefusal()
    {
        using var tmp = new TempSessionDir();
        string badDslPath = tmp.Child("bad.py");
        File.WriteAllText(badDslPath, "policy \"bad\":\n    if ???\n", Utf8NoBom);
        string sessionDir = tmp.Child("sess");

        var exit2Cases = new[]
        {
            Array.Empty<string>(),
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--session-dir", sessionDir },
            new[] { "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir },
            new[] { "--league", "duelist-1v1", "--seed", "1", "--session-dir", sessionDir },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--bogus" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--side", "-1" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--side", "2" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--sides", "4" },
            new[] { "--league", "escort-convoy", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--sides", "2" },
            new[] { "--league", "facility-raid", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--sides", "2" },
            new[] { "--league", "derelict-scramble", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--sides", "1" },
            new[] { "--league", "derelict-scramble", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--sides", "7" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--max-sim-seconds", "NaN" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--max-sim-seconds", "Infinity" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--max-sim-seconds", "0" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--idle-timeout-s", "NaN" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--idle-timeout-s", "Infinity" },
            new[] { "--league", "duelist-1v1", "--opponent", "goap", "--seed", "1", "--session-dir", sessionDir, "--idle-timeout-s", "-0.1" },
            new[] { "--league", "duelist-1v1", "--opponent", "dsl:" + tmp.Child("missing.py"), "--seed", "1", "--session-dir", sessionDir }
        };

        string root = TestCatalog.FindRepoRoot();
        foreach (string[] args in exit2Cases)
        {
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            int code = HamrCommand.Run(args, stdout, stderr, root);
            Assert.Equal(2, code);
            AssertPureAscii(stderr.ToString());
        }

        // Invalid DSL syntax exits 3 via TryCompilePolicyDsl with pure-ASCII stderr.
        using (var stdout = new StringWriter(CultureInfo.InvariantCulture))
        using (var stderr = new StringWriter(CultureInfo.InvariantCulture))
        {
            int code = HamrCommand.Run(
                new[] { "--league", "duelist-1v1", "--opponent", "dsl:" + badDslPath, "--seed", "1", "--session-dir", sessionDir },
                stdout,
                stderr,
                root);
            Assert.Equal(3, code);
            string err = stderr.ToString();
            Assert.Contains("PolicyCompileError", err, StringComparison.Ordinal);
            AssertPureAscii(err);
        }
    }
}
