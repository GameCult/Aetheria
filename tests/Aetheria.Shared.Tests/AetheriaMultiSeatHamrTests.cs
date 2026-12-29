using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Aetheria.Aetherlight;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using GameCult.Hamr;
using GameCult.Valhalla;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class AetheriaMultiSeatHamrTests : IClassFixture<ArenaAssetsFixture>
{
    private const string CodeRev = "cut-aetheria-hamr-multiseat-test";

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly AetheriaArenaAssets _assets;

    public AetheriaMultiSeatHamrTests(ArenaAssetsFixture fixture)
    {
        _assets = fixture.Assets;
    }

    private sealed class TempSessionDir : IDisposable
    {
        public string Path { get; }

        public TempSessionDir(string prefix = "aeth-multiseat-test-")
        {
            Path = Directory.CreateDirectory(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"))).FullName;
        }

        public string SeatDir(string seatId) => System.IO.Path.Combine(Path, "seats", seatId);
        public string SeatFile(string seatId, string name) => System.IO.Path.Combine(Path, "seats", seatId, name);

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

    private static AetheriaHamrHost CreateMultiSeatHost(
        AetheriaArenaAssets assets,
        ITacticalLeague league,
        int seed,
        IReadOnlyList<AetheriaHamrSeatSpec> seatSpecs,
        Func<IEinherjarBrain> aiFactory = null)
    {
        VerseConfig config = league.CreateVerseConfig(CodeRev, assets.CatalogRev, HostDeterminismClass.Current());
        int sideCount = league.Roster.SideCount;
        var hamrSides = new HashSet<int>(seatSpecs.Select(s => s.SideId));
        var botIds = new string[sideCount];
        var brains = new IEinherjarBrain[sideCount];
        aiFactory ??= () => new GoapEinherjarBrain();

        for (int s = 0; s < sideCount; s++)
        {
            if (hamrSides.Contains(s))
            {
                botIds[s] = "aetheria.hamr";
                brains[s] = null;
            }
            else
            {
                botIds[s] = "ai";
                brains[s] = aiFactory();
            }
        }

        var fixture = new MatchFixture(
            fixtureIndex: 0,
            scenarioId: league.LeagueId,
            seed: seed,
            variantTag: string.Empty,
            sides: league.Roster.Sides.ToArray(),
            sideBotIds: botIds);

        return new AetheriaHamrHost(assets, league, config, fixture, seatSpecs, brains);
    }

    private static HamrSession CreateMultiSeatSession(
        IMultiSeatHamrHost host,
        string sessionDir,
        double idleTimeoutS = 60.0,
        HamrCaptureMode defaultCaptureMode = HamrCaptureMode.None)
    {
        var opts = new HamrSessionOptions(sessionDir)
        {
            InitialSettleFrames = 0,
            WindowEndSettleFrames = 0,
            EnableVideoEncoding = false,
            IdleTimeoutSec = idleTimeoutS,
            DefaultCaptureFps = 10.0,
            DefaultCaptureMode = defaultCaptureMode
        };
        var session = new HamrSession(host, opts, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
        session.BeginSession();
        return session;
    }

    private static void AdvanceUntilIdle(HamrSession session, Func<bool> exitRequested, double fixedDt)
    {
        int guard = 0;
        while (!exitRequested() && session.Phase != HamrSessionPhase.IdleWaitingForCommand && session.Phase != HamrSessionPhase.Done)
        {
            if (++guard > 5000)
                throw new TimeoutException($"HamrSession did not reach IdleWaitingForCommand (phase={session.Phase}).");
            session.StepProcessFrame(fixedDt);
        }
    }

    private static Dictionary<string, JsonDocument> RunMultiSeatStep(
        HamrSession session,
        Func<bool> exitRequested,
        double fixedDt,
        int stepIndex,
        IReadOnlyList<(string SeatId, string CmdJson)> orderedCommands,
        bool stepBetweenArrivals = false)
    {
        AdvanceUntilIdle(session, exitRequested, fixedDt);

        for (int i = 0; i < orderedCommands.Count; i++)
        {
            var (seatId, cmdJson) = orderedCommands[i];
            string cmdPath = Path.Combine(session.SessionDir, "seats", seatId, $"cmd_{stepIndex:D4}.json");
            File.WriteAllText(cmdPath, cmdJson, Utf8NoBom);
            if (stepBetweenArrivals && i + 1 < orderedCommands.Count)
            {
                session.StepProcessFrame(0.02);
            }
        }

        int guard = 0;
        while (!exitRequested() && session.NextStepIndex == stepIndex && session.Phase != HamrSessionPhase.Done)
        {
            if (++guard > 20000)
                throw new TimeoutException($"Multi-seat HamrSession step {stepIndex} exceeded 20000 iterations (phase={session.Phase}).");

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

        var results = new Dictionary<string, JsonDocument>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < orderedCommands.Count; i++)
        {
            string seatId = orderedCommands[i].SeatId;
            string statePath = Path.Combine(session.SessionDir, "seats", seatId, $"state_{stepIndex:D4}.json");
            Assert.True(File.Exists(statePath), $"Missing {statePath}");
            results[seatId] = ReadPureAsciiJson(statePath);
        }
        return results;
    }

    private static JsonDocument ReadPureAsciiJson(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, $"UTF-8 BOM found in {path}");
        for (int i = 0; i < bytes.Length; i++)
            Assert.True(bytes[i] <= 0x7F, $"Non-ASCII byte 0x{bytes[i]:X2} at offset {i} in {path}");
        return JsonDocument.Parse(Encoding.ASCII.GetString(bytes));
    }

    private static void AssertPureAscii(string text)
    {
        for (int i = 0; i < text.Length; i++)
            Assert.True(text[i] <= 0x7F, $"Non-ASCII char U+{(int)text[i]:X4} in: {text}");
    }

    private static JsonElement ExtractLivingZoneState(JsonDocument stateDoc)
    {
        foreach (var ev in stateDoc.RootElement.GetProperty("events").EnumerateArray())
        {
            string s = ev.GetString();
            if (s != null && s.StartsWith("living_zone_state:", StringComparison.Ordinal))
            {
                using var parsed = JsonDocument.Parse(s.Substring("living_zone_state:".Length));
                return parsed.RootElement.Clone();
            }
        }
        throw new Xunit.Sdk.XunitException("Expected living_zone_state event in state JSON.");
    }

    [Fact]
    public void MultiSeat_Duelist1v1_Competitive_SimultaneousTick_ArrivalOrderInvariance_AndIsolation()
    {
        var specs = new[]
        {
            new AetheriaHamrSeatSpec("alpha", sideId: 0, unitIndex: 0),
            new AetheriaHamrSeatSpec("beta", sideId: 1, unitIndex: 0)
        };

        string alphaCmd1 = @"{""mode"":""raw"",""raw"":{""move_axis"":[0,0,1]},""duration_s"":0.5}";
        string betaCmd1 = @"{""mode"":""raw"",""raw"":{""move_axis"":[1,0,0]},""duration_s"":0.5}";

        long ticksA;
        double simTimeA;
        float3 alphaPosA, betaPosA;

        // Run 1: alpha arrives before beta.
        using (var tmpA = new TempSessionDir("aeth-ms-duel-a-"))
        {
            var league = new DuelistLeague(new DuelistOptions { BaseSeparation = 80f });
            using var host = CreateMultiSeatHost(_assets, league, seed: 101, specs);

            // Legacy single-seat IHamrHost surface must throw when >1 seat is configured.
            Assert.Throws<InvalidOperationException>(() => _ = host.Actor);
            Assert.Throws<InvalidOperationException>(() => host.ApplyDevOp(new HamrDevOp()));
            Assert.Throws<InvalidOperationException>(() => host.DrainCollisions(new List<HamrCollisionEvent>()));
            Assert.Throws<InvalidOperationException>(() => host.DrainEvents(new List<string>()));

            HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, tmpA.Path);
            AdvanceUntilIdle(session, () => host.ExitRequested, league.FixedDt);

            Assert.True(File.Exists(tmpA.SeatFile("alpha", "ready.json")));
            Assert.True(File.Exists(tmpA.SeatFile("beta", "ready.json")));

            int expectedTicks = (int)Math.Ceiling(0.5 / league.FixedDt);
            var s1 = RunMultiSeatStep(
                session, () => host.ExitRequested, league.FixedDt, 1,
                new[] { ("alpha", alphaCmd1), ("beta", betaCmd1) },
                stepBetweenArrivals: true);
            try
            {
                // Zero double-stepping: TickCount equals expectedTicks exactly.
                Assert.Equal(expectedTicks, host.TacticalHost.TickCount);
                Assert.Equal((uint)expectedTicks, s1["alpha"].RootElement.GetProperty("tick_index").GetUInt32());
                Assert.Equal((uint)expectedTicks, s1["beta"].RootElement.GetProperty("tick_index").GetUInt32());
                ticksA = host.TacticalHost.TickCount;
                simTimeA = host.TacticalHost.SimTime;
                alphaPosA = host.GetSeatShip("alpha").Position;
                betaPosA = host.GetSeatShip("beta").Position;
            }
            finally
            {
                foreach (var d in s1.Values) d.Dispose();
            }

            // Step 2: Seat-scoped teleport on alpha only + opaque PeerWindowEnded on beta when alpha triggers break_when.
            float3 betaPosBeforeTp = host.GetSeatShip("beta").Position;
            string alphaCmd2 = @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":1.0,""dev_ops"":[{""teleport"":[250,0,250]}],""break_when"":[{""name"":""secret_alpha_rule"",""when"":""self.health <= 1.0"",""min_elapsed_s"":0.1}]}";
            string betaCmd2 = @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":1.0}";

            var s2 = RunMultiSeatStep(
                session, () => host.ExitRequested, league.FixedDt, 2,
                new[] { ("alpha", alphaCmd2), ("beta", betaCmd2) });
            try
            {
                // Alpha teleported to (250, *, 250); beta was NOT teleported.
                float3 alphaPosAfterTp = host.GetSeatShip("alpha").Position;
                float3 betaPosAfterTp = host.GetSeatShip("beta").Position;
                string[] alphaEvents = s2["alpha"].RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
                string[] betaEvents = s2["beta"].RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
                Assert.Contains(alphaEvents, e => e.StartsWith("dev_op:teleport:250.0,250.0", StringComparison.Ordinal));
                Assert.DoesNotContain(betaEvents, e => e.StartsWith("dev_op:teleport:", StringComparison.Ordinal));
                Assert.True(
                    MathF.Abs(alphaPosAfterTp.x - 250f) < 15f && MathF.Abs(alphaPosAfterTp.z - 250f) < 15f,
                    $"Expected alpha near (250,250), got ({alphaPosAfterTp.x:F2},{alphaPosAfterTp.z:F2}); beta=({betaPosAfterTp.x:F2},{betaPosAfterTp.z:F2})");
                Assert.True(
                    MathF.Abs(betaPosAfterTp.x - betaPosBeforeTp.x) < 50f,
                    $"Expected beta near ({betaPosBeforeTp.x:F2},{betaPosBeforeTp.z:F2}), got ({betaPosAfterTp.x:F2},{betaPosAfterTp.z:F2})");

                // Alpha stopped via break_when; beta received opaque peer_window_ended with zero leak of secret_alpha_rule.
                Assert.Equal("break_when", s2["alpha"].RootElement.GetProperty("window_end_reason").GetString());
                Assert.Equal("secret_alpha_rule", s2["alpha"].RootElement.GetProperty("break_rule_triggered").GetString());
                Assert.Equal("peer_window_ended", s2["beta"].RootElement.GetProperty("window_end_reason").GetString());
                string betaRawJson = File.ReadAllText(tmpA.SeatFile("beta", "state_0002.json"));
                Assert.DoesNotContain("secret_alpha_rule", betaRawJson, StringComparison.Ordinal);
            }
            finally
            {
                foreach (var d in s2.Values) d.Dispose();
            }
        }

        // Run 2: beta arrives before alpha (reversed arrival order). Must be bit-for-bit identical!
        using (var tmpB = new TempSessionDir("aeth-ms-duel-b-"))
        {
            var league = new DuelistLeague(new DuelistOptions { BaseSeparation = 80f });
            using var host = CreateMultiSeatHost(_assets, league, seed: 101, specs);
            HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, tmpB.Path);

            var s1 = RunMultiSeatStep(
                session, () => host.ExitRequested, league.FixedDt, 1,
                new[] { ("beta", betaCmd1), ("alpha", alphaCmd1) },
                stepBetweenArrivals: true);
            try
            {
                Assert.Equal(ticksA, host.TacticalHost.TickCount);
                Assert.Equal(simTimeA, host.TacticalHost.SimTime, precision: 9);
                Assert.Equal(alphaPosA, host.GetSeatShip("alpha").Position);
                Assert.Equal(betaPosA, host.GetSeatShip("beta").Position);
            }
            finally
            {
                foreach (var d in s1.Values) d.Dispose();
            }
        }
    }

    [Fact]
    public void MultiSeat_BattleRoyale_MixedHumanAndAi_AndSurvivorContinuesAfterSeatDeath()
    {
        using var tmp = new TempSessionDir("aeth-ms-br-");
        var league = new BattleRoyaleLeague(new BattleRoyaleOptions { SideCount = 4 });
        var specs = new[]
        {
            new AetheriaHamrSeatSpec("side0", sideId: 0, unitIndex: 0),
            new AetheriaHamrSeatSpec("side1", sideId: 1, unitIndex: 0)
        };

        using var host = CreateMultiSeatHost(_assets, league, seed: 77, specs, () => new GoapEinherjarBrain());
        HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, tmp.Path);

        string holdCmd = @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":0.2}";
        var s1 = RunMultiSeatStep(
            session, () => host.ExitRequested, league.FixedDt, 1,
            new[] { ("side0", holdCmd), ("side1", holdCmd) });
        foreach (var d in s1.Values) d.Dispose();

        long ticksAfterStep1 = host.TacticalHost.TickCount;
        Assert.True(ticksAfterStep1 > 0);

        // Kill seat 0 out-of-band while seat 1 stays alive.
        Ship ship0 = host.GetSeatShip("side0");
        ship0.Hull.Durability = 0.01f;
        ship0.DamageHull(50f);
        host.TacticalHost.Zone.Update((float)league.FixedDt);

        var s2 = RunMultiSeatStep(
            session, () => host.ExitRequested, league.FixedDt, 2,
            new[] { ("side0", holdCmd), ("side1", holdCmd) });
        try
        {
            // World MUST continue ticking because seat 1 is still alive!
            Assert.True(host.TacticalHost.TickCount > ticksAfterStep1);

            // Seat 0 reports dead InvalidTarget; seat 1 stays alive.
            Assert.Equal(0f, s2["side0"].RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle());
            Assert.Equal("invalid_target", s2["side0"].RootElement.GetProperty("execution_feedback").GetProperty("failure_reason").GetString());
            Assert.True(s2["side0"].RootElement.GetProperty("execution_feedback").GetProperty("is_terminal").GetBoolean());

            Assert.True(s2["side1"].RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle() > 0f);
        }
        finally
        {
            foreach (var d in s2.Values) d.Dispose();
        }

        // Now kill seat 1 as well -> all Hamr seats dead -> world freezes.
        Ship ship1 = host.GetSeatShip("side1");
        ship1.Hull.Durability = 0.01f;
        ship1.DamageHull(50f);
        host.TacticalHost.Zone.Update((float)league.FixedDt);

        long frozenTicks = host.TacticalHost.TickCount;
        var s3 = RunMultiSeatStep(
            session, () => host.ExitRequested, league.FixedDt, 3,
            new[] { ("side0", holdCmd), ("side1", holdCmd) });
        try
        {
            Assert.Equal(frozenTicks, host.TacticalHost.TickCount);
            Assert.Equal("invalid_target", s3["side1"].RootElement.GetProperty("execution_feedback").GetProperty("failure_reason").GetString());
        }
        finally
        {
            foreach (var d in s3.Values) d.Dispose();
        }
    }

    [Fact]
    public void MultiSeat_CoopEscortAndRaid_SharedTeamPilotView_AndAdapterByShipSurvival()
    {
        // 1. Same-side 2-player co-op on escort-convoy (2 defenders vs AI raider) + adapter-by-Ship survival.
        using (var tmp = new TempSessionDir("aeth-ms-escort-"))
        {
            var league = new EscortLeague(new EscortOptions { DefenderShipCount = 2, RaiderShipCount = 1 });
            var specs = new[]
            {
                new AetheriaHamrSeatSpec("def0", sideId: 0, unitIndex: 0),
                new AetheriaHamrSeatSpec("def1", sideId: 0, unitIndex: 1)
            };

            using var host = CreateMultiSeatHost(_assets, league, seed: 55, specs, () => new GoapEinherjarBrain());
            HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, tmp.Path);

            Ship def0 = host.GetSeatShip("def0");
            Ship def1 = host.GetSeatShip("def1");
            Assert.NotSame(def0, def1);

            float3 def0Start = def0.Position;
            float3 def1Start = def1.Position;

            // Multiplexing proof: def0 thrusts forward while def1 holds.
            string thrustCmd = @"{""mode"":""raw"",""raw"":{""move_axis"":[0,0,1]},""duration_s"":1.0}";
            string holdCmd = @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":1.0}";
            var s1 = RunMultiSeatStep(
                session, () => host.ExitRequested, league.FixedDt, 1,
                new[] { ("def0", thrustCmd), ("def1", holdCmd) });
            try
            {
                float def0Moved = CultMath.math.length(def0.Position.xz - def0Start.xz);
                float def1Moved = CultMath.math.length(def1.Position.xz - def1Start.xz);
                Assert.True(def0Moved > def1Moved + 0.5f, $"Expected def0 ({def0Moved:F2}m) to move more than holding def1 ({def1Moved:F2}m).");

                // Teammates share team PilotView without mutual hostility: neither sees its teammate as hostile_combatant.
                uint def0ActorId = host.MultiSeatHost.Seats[0].Actor.Observe().Tick.ActorId;
                uint def1ActorId = host.MultiSeatHost.Seats[1].Actor.Observe().Tick.ActorId;
                Assert.NotEqual(def0ActorId, def1ActorId);
                Assert.Equal(host.MultiSeatHost.Seats[0].Actor.Observe().Tick.TeamId, host.MultiSeatHost.Seats[1].Actor.Observe().Tick.TeamId);
            }
            finally
            {
                foreach (var d in s1.Values) d.Dispose();
            }

            // Kill unit 0 (def0); unit 1 (def1) must keep its live adapter via GetAdapterForShip!
            def0.Hull.Durability = 0.01f;
            def0.DamageHull(50f);
            host.TacticalHost.Zone.Update((float)league.FixedDt);

            EinheriObservation def0DeadObs = host.MultiSeatHost.Seats[0].Actor.Observe();
            EinheriObservation def1LiveObs = host.MultiSeatHost.Seats[1].Actor.Observe();
            Assert.Equal(0f, def0DeadObs.Self.HealthRatio);
            Assert.Equal(EinheriFailureReason.InvalidTarget, def0DeadObs.LastFeedback.FailureReason);
            Assert.True(def1LiveObs.Self.HealthRatio > 0f);

            var s2 = RunMultiSeatStep(
                session, () => host.ExitRequested, league.FixedDt, 2,
                new[] { ("def0", holdCmd), ("def1", thrustCmd) });
            try
            {
                Assert.Equal("invalid_target", s2["def0"].RootElement.GetProperty("execution_feedback").GetProperty("failure_reason").GetString());
                Assert.True(s2["def1"].RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle() > 0f);
            }
            finally
            {
                foreach (var d in s2.Values) d.Dispose();
            }
        }

        // 2. Same-side 2-player co-op on facility-raid (2 attackers vs AI defender).
        using (var tmp = new TempSessionDir("aeth-ms-raid-"))
        {
            var league = new RaidLeague(new RaidOptions { AttackerShipCount = 2, DefenderShipCount = 1 });
            var specs = new[]
            {
                new AetheriaHamrSeatSpec("atk0", sideId: 0, unitIndex: 0),
                new AetheriaHamrSeatSpec("atk1", sideId: 0, unitIndex: 1)
            };

            using var host = CreateMultiSeatHost(_assets, league, seed: 56, specs, () => new GoapEinherjarBrain());
            HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, tmp.Path);

            string holdCmd = @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":0.2}";
            var s1 = RunMultiSeatStep(
                session, () => host.ExitRequested, league.FixedDt, 1,
                new[] { ("atk0", holdCmd), ("atk1", holdCmd) });
            try
            {
                int expectedTicks = (int)Math.Ceiling(0.2 / league.FixedDt);
                Assert.Equal(expectedTicks, host.TacticalHost.TickCount);
                Assert.True(s1["atk0"].RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle() > 0f);
                Assert.True(s1["atk1"].RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle() > 0f);
            }
            finally
            {
                foreach (var d in s1.Values) d.Dispose();
            }
        }

        // 3. 2v2 team match on escort-convoy (all 4 seats Hamr-controlled, zero AI sides).
        using (var tmp = new TempSessionDir("aeth-ms-2v2-"))
        {
            var league = new EscortLeague(new EscortOptions { DefenderShipCount = 2, RaiderShipCount = 2 });
            var specs = new[]
            {
                new AetheriaHamrSeatSpec("def0", sideId: 0, unitIndex: 0),
                new AetheriaHamrSeatSpec("def1", sideId: 0, unitIndex: 1),
                new AetheriaHamrSeatSpec("raid0", sideId: 1, unitIndex: 0),
                new AetheriaHamrSeatSpec("raid1", sideId: 1, unitIndex: 1)
            };

            using var host = CreateMultiSeatHost(_assets, league, seed: 57, specs);
            HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, tmp.Path);

            string holdCmd = @"{""mode"":""intent"",""intent"":{""kind"":""hold""},""duration_s"":0.2}";
            var s1 = RunMultiSeatStep(
                session, () => host.ExitRequested, league.FixedDt, 1,
                new[] { ("def0", holdCmd), ("def1", holdCmd), ("raid0", holdCmd), ("raid1", holdCmd) });
            try
            {
                int expectedTicks = (int)Math.Ceiling(0.2 / league.FixedDt);
                Assert.Equal(expectedTicks, host.TacticalHost.TickCount);
            }
            finally
            {
                foreach (var d in s1.Values) d.Dispose();
            }
        }
    }

    [Fact]
    public void MultiSeat_LivingZoneSandbox_TwoPlayerCoop_SingleZoneStep_AndCaptureModeNoneStateRefresh()
    {
        // 1. 1-player determinism check.
        float3 p0PosRun1, p0PosRun2;
        using (var w1 = LivingZoneSandboxBuilder.Build(_assets, seed: 42, playerCount: 1))
        {
            Assert.Single(w1.Players);
            Assert.Same(w1.Player, w1.Players[0]);
            p0PosRun1 = w1.Player.Position;
        }
        using (var w2 = LivingZoneSandboxBuilder.Build(_assets, seed: 42, playerCount: 1))
        {
            p0PosRun2 = w2.Player.Position;
        }
        Assert.Equal(p0PosRun1, p0PosRun2);

        // 2. 2-player co-op sandbox session with capture_mode=none.
        using var tmp = new TempSessionDir("aeth-ms-sandbox-");
        using var host = new AetheriaLivingZoneHamrHost(_assets, seed: 42, playerCount: 2);

        Assert.Equal(2, host.SeatCount);
        Assert.Equal(2, host.Players.Count);
        Assert.Throws<InvalidOperationException>(() => _ = host.Actor);
        Assert.Throws<InvalidOperationException>(() => host.ApplyDevOp(new HamrDevOp()));

        HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, tmp.Path, defaultCaptureMode: HamrCaptureMode.None);

        // Step 1: player0 runs custom_op unknown_op_test + moves, player1 holds; both use capture_mode=none.
        string p0Cmd1 = @"{""mode"":""raw"",""capture_mode"":""none"",""raw"":{""move_axis"":[0,0,1]},""duration_s"":0.3,""dev_ops"":[{""custom_op"":""unknown_op_test""}]}";
        string p1Cmd1 = @"{""mode"":""intent"",""capture_mode"":""none"",""intent"":{""kind"":""hold""},""duration_s"":0.3}";

        int expectedTicks = (int)Math.Ceiling(0.3 / SimClock.GameStep);
        var s1 = RunMultiSeatStep(
            session, () => host.ExitRequested, SimClock.GameStep, 1,
            new[] { ("player0", p0Cmd1), ("player1", p1Cmd1) });
        try
        {
            // Single Zone.Update per tick (zero double-stepping).
            Assert.Equal(expectedTicks, host.TickCount);

            // Both seats receive fresh living_zone_state under capture_mode=none via SyncPauseState(true).
            JsonElement lz0 = ExtractLivingZoneState(s1["player0"]);
            JsonElement lz1 = ExtractLivingZoneState(s1["player1"]);

            // Per-seat isolation: custom_op error only on player0, not player1.
            Assert.Equal("error:unknown_op", lz0.GetProperty("last_action_result").GetString());
            Assert.Equal("ready", lz1.GetProperty("last_action_result").GetString());

            // Independent item ID registries & credits.
            Assert.Equal(LivingZoneSandboxBuilder.DefaultStartingCredits, lz0.GetProperty("credits").GetInt32());
            Assert.Equal(LivingZoneSandboxBuilder.DefaultStartingCredits, lz1.GetProperty("credits").GetInt32());
            Assert.Equal("item:1", lz0.GetProperty("equipped")[0].GetProperty("item_id").GetString());
            Assert.Equal("item:1", lz1.GetProperty("equipped")[0].GetProperty("item_id").GetString());

            // Mutually friendly in shared PilotView: no ship contact marked hostile.
            foreach (var c in lz0.GetProperty("visible_contacts").EnumerateArray())
                Assert.False(c.GetProperty("hostile").GetBoolean());
            foreach (var c in lz1.GetProperty("visible_contacts").EnumerateArray())
                Assert.False(c.GetProperty("hostile").GetBoolean());
        }
        finally
        {
            foreach (var d in s1.Values) d.Dispose();
        }
    }

    [Fact]
    public void MultiSeat_ObserveStaleFbAfterEnd_AndDeadSeatInvalidTarget()
    {
        // 1. Multi-seat AetheriaHamrHost: timeout caches PreconditionNotMet; out-of-band death of seat 0
        //    must immediately report InvalidTarget in Observe(), while living seat 1 still reports PreconditionNotMet.
        {
            var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 0.05 });
            var specs = new[]
            {
                new AetheriaHamrSeatSpec("s0", sideId: 0, unitIndex: 0),
                new AetheriaHamrSeatSpec("s1", sideId: 1, unitIndex: 0)
            };
            using var host = CreateMultiSeatHost(_assets, league, seed: 3, specs);
            var ms = host.MultiSeatHost;

            for (int tick = 0; tick < 4; tick++)
            {
                ms.Seats[0].Actor.Execute(TacticalIntent.Hold());
                ms.Seats[1].Actor.Execute(TacticalIntent.Hold());
                ms.AdvanceSimulationTick(league.FixedDt);
            }

            Assert.Equal(EinheriFailureReason.PreconditionNotMet, ms.Seats[0].Actor.Observe().LastFeedback.FailureReason);
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, ms.Seats[1].Actor.Observe().LastFeedback.FailureReason);

            Ship ship0 = host.GetSeatShip("s0");
            ship0.Hull.Durability = 0.01f;
            ship0.DamageHull(50f);
            host.TacticalHost.Zone.Update((float)league.FixedDt);

            EinheriObservation deadObs = ms.Seats[0].Actor.Observe();
            Assert.Equal(0f, deadObs.Self.HealthRatio);
            Assert.Equal(EinheriIntentStatus.Blocked, deadObs.LastFeedback.Status);
            Assert.Equal(EinheriFailureReason.InvalidTarget, deadObs.LastFeedback.FailureReason);
            Assert.True(deadObs.LastFeedback.IsTerminal);
            Assert.Equal(EinheriFailureReason.InvalidTarget, ms.Seats[0].Actor.EstimateAffordance(TacticalIntent.Hold()).Reason);

            // Living seat 1 still reports PreconditionNotMet.
            EinheriObservation liveObs = ms.Seats[1].Actor.Observe();
            Assert.True(liveObs.Self.HealthRatio > 0f);
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, liveObs.LastFeedback.FailureReason);
        }

        // 2. Multi-seat AetheriaLivingZoneHamrHost: out-of-band death of player0 immediately reports InvalidTarget.
        {
            using var host = new AetheriaLivingZoneHamrHost(_assets, seed: 11, playerCount: 2);
            var ms = host.MultiSeatHost;
            Ship p0 = host.Players[0];
            p0.Hull.Durability = 0.01f;
            p0.DamageHull(50f);
            host.Zone.Update((float)SimClock.GameStep);

            EinheriObservation deadObs = ms.Seats[0].Actor.Observe();
            Assert.Equal(0f, deadObs.Self.HealthRatio);
            Assert.Equal(EinheriIntentStatus.Blocked, deadObs.LastFeedback.Status);
            Assert.Equal(EinheriFailureReason.InvalidTarget, deadObs.LastFeedback.FailureReason);
            Assert.True(deadObs.LastFeedback.IsTerminal);
            Assert.Equal(EinheriFailureReason.InvalidTarget, ms.Seats[0].Actor.EstimateAffordance(TacticalIntent.Hold()).Reason);

            Assert.True(ms.Seats[1].Actor.Observe().Self.HealthRatio > 0f);
        }
    }

    [Fact]
    public void HamrCommand_MultiSeatCli_ValidationAndAllHumanNoOpponent()
    {
        using var tmp = new TempSessionDir("aeth-ms-cli-");

        string root = TestCatalog.FindRepoRoot();

        void AssertCliFails(int expectedCode, string expectedSubstr, params string[] args)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int code = HamrCommand.Run(args, stdout, stderr, root);
            string err = stderr.ToString();
            Assert.Equal(expectedCode, code);
            AssertPureAscii(err);
            Assert.Contains(expectedSubstr, err, StringComparison.OrdinalIgnoreCase);
        }

        // --side + --seat mutually exclusive.
        AssertCliFails(2, "mutually exclusive",
            "--league", "duelist-1v1", "--side", "0", "--seat", "1", "--seed", "1", "--session-dir", tmp.Path);

        // --seat forbidden in sandbox.
        AssertCliFails(2, "forbidden in --mode sandbox",
            "--mode", "sandbox", "--seat", "0", "--seed", "1", "--session-dir", tmp.Path);

        // --players forbidden in arena.
        AssertCliFails(2, "only valid in --mode sandbox",
            "--league", "duelist-1v1", "--opponent", "goap", "--players", "2", "--seed", "1", "--session-dir", tmp.Path);

        // --players out of range.
        AssertCliFails(2, "--players",
            "--mode", "sandbox", "--players", "0", "--seed", "1", "--session-dir", tmp.Path);
        AssertCliFails(2, "--players",
            "--mode", "sandbox", "--players", "5", "--seed", "1", "--session-dir", tmp.Path);

        // Invalid policy flags / negative timeouts.
        AssertCliFails(2, "--seat-timeout-policy",
            "--league", "duelist-1v1", "--seat", "0", "--seat", "1", "--seat-timeout-policy", "bogus", "--seed", "1", "--session-dir", tmp.Path);
        AssertCliFails(2, "--seat-quit-policy",
            "--league", "duelist-1v1", "--seat", "0", "--seat", "1", "--seat-quit-policy", "bogus", "--seed", "1", "--session-dir", tmp.Path);
        AssertCliFails(2, ">= 0",
            "--league", "duelist-1v1", "--seat", "0", "--seat", "1", "--seat-timeout-s", "-1", "--seed", "1", "--session-dir", tmp.Path);
        AssertCliFails(2, ">= 0",
            "--league", "duelist-1v1", "--seat", "0", "--seat", "1", "--max-window-s", "-0.5", "--seed", "1", "--session-dir", tmp.Path);

        // Duplicate seat IDs (case-insensitive) and invalid seat IDs.
        AssertCliFails(2, "Duplicate seat ID",
            "--league", "duelist-1v1", "--seat", "0:Alpha", "--seat", "1:alpha", "--seed", "1", "--session-dir", tmp.Path);
        AssertCliFails(2, "Invalid seat ID",
            "--league", "duelist-1v1", "--seat", "0:bad/id", "--seat", "1:ok", "--seed", "1", "--session-dir", tmp.Path);
        AssertCliFails(2, "cannot be empty",
            "--league", "duelist-1v1", "--seat", "0:", "--seat", "1:ok", "--seed", "1", "--session-dir", tmp.Path);

        // Co-op refusal on duelist-1v1 and derelict-scramble.
        AssertCliFails(2, "does not support multiple seats on the same side",
            "--league", "duelist-1v1", "--seat", "0", "--seat", "0", "--opponent", "goap", "--seed", "1", "--session-dir", tmp.Path);
        AssertCliFails(2, "does not support multiple seats on the same side",
            "--league", "derelict-scramble", "--sides", "4", "--seat", "0", "--seat", "0", "--opponent", "goap", "--seed", "1", "--session-dir", tmp.Path);

        // All-human --opponent refusal; partial-human missing --opponent refusal.
        AssertCliFails(2, "forbidden when all sides are controlled by --seat",
            "--league", "duelist-1v1", "--seat", "0", "--seat", "1", "--opponent", "goap", "--seed", "1", "--session-dir", tmp.Path);
        AssertCliFails(2, "Missing required --opponent",
            "--league", "derelict-scramble", "--sides", "4", "--seat", "0", "--seat", "1", "--seed", "1", "--session-dir", tmp.Path);

        // All-human without --opponent starts and exits cleanly on idle-timeout-s=0!
        using var allHumanDir = new TempSessionDir("aeth-ms-allhuman-");
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            int code = HamrCommand.Run(
                new[]
                {
                    "--league", "duelist-1v1",
                    "--seat", "0:p1",
                    "--seat", "1:p2",
                    "--seed", "42",
                    "--session-dir", allHumanDir.Path,
                    "--idle-timeout-s", "0",
                    "--seat-timeout-s", "1.0",
                    "--seat-timeout-policy", "forfeit",
                    "--seat-quit-policy", "terminate",
                    "--max-window-s", "5.0"
                },
                stdout, stderr, root);
            Assert.Equal(0, code);
            Assert.True(File.Exists(allHumanDir.SeatFile("p1", "ready.json")));
            Assert.True(File.Exists(allHumanDir.SeatFile("p2", "ready.json")));
        }
    }

    [Fact]
    public void LivingZone_DockedFeedbackClearedOnUndock_AndObserveIgnoresStaleDockedFeedback()
    {
        using var tmp = new TempSessionDir("aeth-ms-lz-undock-");
        using var host = new AetheriaLivingZoneHamrHost(_assets, seed: 42, playerCount: 2);
        HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, tmp.Path, defaultCaptureMode: HamrCaptureMode.None);

        OrbitalEntity station = host.Zone.Entities.OfType<OrbitalEntity>().First();
        Ship p0 = host.Players[0];
        var bay = station.TryDock(p0);
        Assert.NotNull(bay);
        Assert.IsAssignableFrom<OrbitalEntity>(p0.Parent);

        // Step 1: Docked non-Hold intent caches Blocked(PreconditionNotMet, isTerminal=true).
        string moveCmd = @"{""mode"":""intent"",""capture_mode"":""none"",""intent"":{""kind"":""move_to"",""target_pos"":[100,0,0]},""duration_s"":0.05}";
        string holdCmd = @"{""mode"":""intent"",""capture_mode"":""none"",""intent"":{""kind"":""hold""},""duration_s"":0.05}";
        var s1 = RunMultiSeatStep(
            session, () => host.ExitRequested, SimClock.GameStep, 1,
            new[] { ("player0", moveCmd), ("player1", holdCmd) });
        try
        {
            var fb1 = s1["player0"].RootElement.GetProperty("execution_feedback");
            Assert.Equal("precondition_not_met", fb1.GetProperty("failure_reason").GetString());
            Assert.True(fb1.GetProperty("is_terminal").GetBoolean());
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, host.MultiSeatHost.Seats[0].Actor.Observe().LastFeedback.FailureReason);
        }
        finally
        {
            foreach (var d in s1.Values) d.Dispose();
        }

        // Step 2: Zero-duration custom_op undock (Execute is not called).
        string undockCmd = @"{""mode"":""intent"",""capture_mode"":""none"",""intent"":{""kind"":""move_to"",""target_pos"":[100,0,0]},""duration_s"":0.0,""dev_ops"":[{""custom_op"":""undock""}]}";
        string holdZeroCmd = @"{""mode"":""intent"",""capture_mode"":""none"",""intent"":{""kind"":""hold""},""duration_s"":0.0}";
        var s2 = RunMultiSeatStep(
            session, () => host.ExitRequested, SimClock.GameStep, 2,
            new[] { ("player0", undockCmd), ("player1", holdZeroCmd) });
        try
        {
            Assert.False(p0.Parent is OrbitalEntity);
            string[] p0Events = s2["player0"].RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("custom_op:undock:ok", p0Events);

            // Host Actor.Observe() must immediately stop returning stale DockedFeedback(PreconditionNotMet).
            EinheriObservation obs2 = host.MultiSeatHost.Seats[0].Actor.Observe();
            Assert.NotEqual(EinheriFailureReason.PreconditionNotMet, obs2.LastFeedback.FailureReason);
            Assert.Equal(EinheriIntentStatus.None, obs2.LastFeedback.Status);

            var est2 = s2["player0"].RootElement.GetProperty("affordance_estimate");
            Assert.Equal("none", est2.GetProperty("reason").GetString());
            Assert.Equal(
                EinheriFailureReason.None,
                host.MultiSeatHost.Seats[0].Actor.EstimateAffordance(TacticalIntent.MoveTo(new System.Numerics.Vector3(100f, 0f, 0f))).Reason);
        }
        finally
        {
            foreach (var d in s2.Values) d.Dispose();
        }

        // Direct out-of-band undock (bypassing custom_op): Observe() must still ignore/clear stale DockedFeedback.
        Assert.NotNull(station.TryDock(p0));
        var dockedFb = host.MultiSeatHost.Seats[0].Actor.Execute(TacticalIntent.MoveTo(new System.Numerics.Vector3(100f, 0f, 0f)));
        Assert.Equal(EinheriFailureReason.PreconditionNotMet, dockedFb.FailureReason);
        Assert.Equal(EinheriFailureReason.PreconditionNotMet, host.MultiSeatHost.Seats[0].Actor.Observe().LastFeedback.FailureReason);

        Assert.True(station.TryUndock(p0, piloted: false));
        Assert.False(p0.Parent is OrbitalEntity);
        Assert.NotEqual(EinheriFailureReason.PreconditionNotMet, host.MultiSeatHost.Seats[0].Actor.Observe().LastFeedback.FailureReason);
    }

    private sealed class MinimalNarrativeCastScenario : Scenario
    {
        private static readonly GalaxyCast SmallCast = new GalaxyCast
        {
            ProtagonistFaction = "Pirates",
            AntagonistFaction = "Zhe",
            BufferFaction = "Luc",
            NeutralFactions = new[] { "Aero" },
            QuestFaction = null,
            ZoneCount = 16,
            LinkDensity = 0.5f,
            InfluenceScale = 0.5f,
        };

        public override string Name => "MultiSeat Narrative Test";
        public override string Id => "multiseat-narrative-test";
        public override string Brief => "Minimal narrative galaxy";
        public override uint Seed => 42u;
        public override bool Ambient => false;
        public override bool Saved => false;
        public override bool HasEntrancePreference => false;
        public override Galaxy Generate(GalaxyStage stage) => stage.Cast(SmallCast);
        public override void Stage(ScenarioStage stage) { }
    }

    [Fact]
    public void LivingZone_MultiSeat_NarrativeDeliverHails_UnavailableOnNonNarrativeSeat()
    {
        AetherlightBindingTests.InitNativeResolver();

        using var runDir = new TempSessionDir("aeth-ms-lz-narr-run-");
        using var sessionDir = new TempSessionDir("aeth-ms-lz-narr-sess-");
        using CultCache cache = _assets.OpenMatchCache(Path.Combine(runDir.Path, "run.cc"));
        var galaxyStage = new GalaxyStage(
            _assets.SectorGenerationSettings,
            _assets.SectorBackgroundSettings,
            _assets.CastBackgroundSettings,
            cache,
            _ => { });
        Galaxy galaxy = RunStart.Generate(new MinimalNarrativeCastScenario(), galaxyStage);
        Faction zhe = galaxy.ResolveFaction("Zhe");
        Faction aero = galaxy.ResolveFaction("Aero");
        int zheZoneIndex = Math.Max(0, Array.IndexOf(galaxy.Zones, galaxy.HomeZones[zhe]));

        using var narrativeHost = AetherlightRunHost.CreateForRun(
            cache,
            galaxy,
            pilots: new[]
            {
                new RunPilotSeed("player", "Kael", zhe, zoneIndex: zheZoneIndex),
                new RunPilotSeed("vex", "Vex", aero, zoneIndex: zheZoneIndex),
            });

        using var host = new AetheriaLivingZoneHamrHost(_assets, seed: 42, narrativeHost: narrativeHost, playerCount: 2);
        Assert.True(narrativeHost.TryGetBoundSubject(host.Players[0], out _));
        Assert.False(narrativeHost.TryGetBoundSubject(host.Players[1], out _));

        // Direct seat-1 dev_op while paused: must return unavailable and must NOT mark seat 0's shared state dirty.
        var p0Drain = new List<string>();
        var p1Drain = new List<string>();
        host.MultiSeatHost.SyncPauseState(true);
        host.MultiSeatHost.Seats[0].DrainEvents(p0Drain);
        host.MultiSeatHost.Seats[1].DrainEvents(p1Drain);
        p0Drain.Clear();
        p1Drain.Clear();

        host.MultiSeatHost.Seats[1].ApplyDevOp(new HamrDevOp { CustomOp = "narrative_deliver_hails" });
        host.MultiSeatHost.Seats[0].DrainEvents(p0Drain);
        host.MultiSeatHost.Seats[1].DrainEvents(p1Drain);

        Assert.Empty(p0Drain);
        Assert.Contains("custom_op:narrative_deliver_hails:unavailable", p1Drain);
        Assert.DoesNotContain(p1Drain, e => e.StartsWith("custom_op:narrative_deliver_hails:ok:", StringComparison.Ordinal));

        // End-to-end HamrSession check: seat 1 gets unavailable + narrative=null; seat 0 succeeds.
        HamrSession session = CreateMultiSeatSession(host.MultiSeatHost, sessionDir.Path, defaultCaptureMode: HamrCaptureMode.None);
        string holdZero = @"{""mode"":""intent"",""capture_mode"":""none"",""intent"":{""kind"":""hold""},""duration_s"":0.0}";
        string deliverHailsZero = @"{""mode"":""intent"",""capture_mode"":""none"",""intent"":{""kind"":""hold""},""duration_s"":0.0,""dev_ops"":[{""custom_op"":""narrative_deliver_hails""}]}";

        var s1 = RunMultiSeatStep(
            session, () => host.ExitRequested, SimClock.GameStep, 1,
            new[] { ("player0", holdZero), ("player1", deliverHailsZero) });
        try
        {
            string[] p1Events = s1["player1"].RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("custom_op:narrative_deliver_hails:unavailable", p1Events);
            JsonElement lz1 = ExtractLivingZoneState(s1["player1"]);
            Assert.Equal("narrative_deliver_hails:unavailable", lz1.GetProperty("last_action_result").GetString());
            Assert.Equal(JsonValueKind.Null, lz1.GetProperty("narrative").ValueKind);
        }
        finally
        {
            foreach (var d in s1.Values) d.Dispose();
        }

        var s2 = RunMultiSeatStep(
            session, () => host.ExitRequested, SimClock.GameStep, 2,
            new[] { ("player0", deliverHailsZero), ("player1", holdZero) });
        try
        {
            string[] p0Events = s2["player0"].RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains(p0Events, e => e.StartsWith("custom_op:narrative_deliver_hails:ok:count=", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var d in s2.Values) d.Dispose();
        }
    }

    [Fact]
    public void LivingZone_CockpitUndockGuard_NarrativeHailGuard_AndMultiSeatResetGuard()
    {
        using var host = new AetheriaLivingZoneHamrHost(_assets, seed: 42, playerCount: 2);
        var p0Events = new List<string>();
        var p1Events = new List<string>();

        host.MultiSeatHost.SyncPauseState(true);
        host.MultiSeatHost.Seats[0].DrainEvents(p0Events);
        host.MultiSeatHost.Seats[1].DrainEvents(p1Events);
        p0Events.Clear();
        p1Events.Clear();

        // BUG-LZ2: non-host seat (Narrative == null) narrative_hail returns unavailable.
        host.MultiSeatHost.Seats[1].ApplyDevOp(new HamrDevOp { CustomOp = "{\"op\":\"narrative_hail\",\"text\":\"hello\"}" });
        host.MultiSeatHost.Seats[1].DrainEvents(p1Events);
        Assert.Contains("custom_op:narrative_hail:unavailable", p1Events);
        p1Events.Clear();

        // BUG-LZ3: non-host seat reset is refused without wiping player0.
        Ship originalP0 = host.Players[0];
        var sentinelPos = new float3(123f, originalP0.Position.y, -45f);
        originalP0.Position = sentinelPos;

        host.MultiSeatHost.Seats[1].ApplyDevOp(new HamrDevOp { Reset = true });
        host.MultiSeatHost.Seats[0].DrainEvents(p0Events);
        host.MultiSeatHost.Seats[1].DrainEvents(p1Events);
        Assert.Contains("dev_op:reset_forbidden_for_non_host_seat", p1Events);
        Assert.DoesNotContain("dev_op:reset", p0Events);
        Assert.Same(originalP0, host.Players[0]);
        Assert.Equal(sentinelPos, host.Players[0].Position);
        p0Events.Clear();
        p1Events.Clear();

        // BUG-LZ1: unequipping cockpit while docked refuses undock with undock:missing_control_module; re-equipping allows undock:ok.
        var station = host.Zone.Entities.OfType<OrbitalEntity>().First(o => o.DockingBays.Count > 0);
        Assert.NotNull(station.TryDock(originalP0));
        Assert.Same(station, originalP0.Parent);
        Assert.NotNull(originalP0.Cockpit);

        // Drain living_zone_state to refresh seat item registry and find the equipped cockpit item_id.
        host.MultiSeatHost.Seats[0].ApplyDevOp(new HamrDevOp { CustomOp = "{\"op\":\"undock_probe_noop\"}" });
        host.MultiSeatHost.Seats[0].DrainEvents(p0Events);
        string lzRaw = p0Events.Last(e => e.StartsWith("living_zone_state:", StringComparison.Ordinal))
            .Substring("living_zone_state:".Length);
        p0Events.Clear();

        string cockpitItemId = null;
        using (JsonDocument doc = JsonDocument.Parse(lzRaw))
        {
            foreach (JsonElement eq in doc.RootElement.GetProperty("equipped").EnumerateArray())
            {
                string hp = eq.TryGetProperty("hardpoint", out var hpEl) ? hpEl.GetString() : null;
                string name = eq.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                if (string.Equals(hp, "ControlModule", StringComparison.OrdinalIgnoreCase) ||
                    (name != null && name.Contains("Cockpit", StringComparison.OrdinalIgnoreCase)))
                {
                    cockpitItemId = eq.GetProperty("item_id").GetString();
                    break;
                }
            }
        }
        Assert.False(string.IsNullOrEmpty(cockpitItemId), "Expected an equipped ControlModule/Cockpit item_id in living_zone_state.");

        // Malformed and non-object CustomPayload fail cleanly instead of being silently ignored.
        host.MultiSeatHost.Seats[0].ApplyDevOp(new HamrDevOp { CustomOp = "unequip", CustomPayload = "{not-json" });
        host.MultiSeatHost.Seats[0].ApplyDevOp(new HamrDevOp { CustomOp = "unequip", CustomPayload = "[]" });
        host.MultiSeatHost.Seats[0].DrainEvents(p0Events);
        Assert.Contains("custom_op:error:malformed_json", p0Events);
        Assert.Contains("custom_op:error:invalid_json_object", p0Events);
        Assert.NotNull(originalP0.Cockpit);
        p0Events.Clear();

        // Unequip cockpit while docked via plain verb + CustomPayload (hamr_step.py wire shape) -> ok.
        host.MultiSeatHost.Seats[0].ApplyDevOp(new HamrDevOp { CustomOp = "unequip", CustomPayload = $"{{\"item_id\":\"{cockpitItemId}\"}}" });
        host.MultiSeatHost.Seats[0].DrainEvents(p0Events);
        Assert.Contains("custom_op:unequip:ok", p0Events);
        Assert.Null(originalP0.Cockpit);
        p0Events.Clear();

        // Undock without cockpit -> refused with undock:missing_control_module; ship remains docked.
        host.MultiSeatHost.Seats[0].ApplyDevOp(new HamrDevOp { CustomOp = "undock" });
        host.MultiSeatHost.Seats[0].DrainEvents(p0Events);
        Assert.Contains("custom_op:undock:missing_control_module", p0Events);
        Assert.Same(station, originalP0.Parent);
        p0Events.Clear();

        // Re-equip cockpit -> ok.
        host.MultiSeatHost.Seats[0].ApplyDevOp(new HamrDevOp { CustomOp = $"{{\"op\":\"equip\",\"item_id\":\"{cockpitItemId}\"}}" });
        host.MultiSeatHost.Seats[0].DrainEvents(p0Events);
        Assert.Contains("custom_op:equip:ok", p0Events);
        Assert.NotNull(originalP0.Cockpit);
        p0Events.Clear();

        // Undock with cockpit restored -> undock:ok and ship leaves station.
        host.MultiSeatHost.Seats[0].ApplyDevOp(new HamrDevOp { CustomOp = "undock" });
        host.MultiSeatHost.Seats[0].DrainEvents(p0Events);
        Assert.Contains("custom_op:undock:ok", p0Events);
        Assert.Null(originalP0.Parent);
    }
}
