using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using GameCult.Einherjar.Policy;
using GameCult.Hamr;
using GameCult.Valhalla;
using GameCult.Valhalla.Host.Einherjar;

public static class HamrCommand
{
    private const int MaxCoopUnitsPerSide = 6;
    private const int MaxSandboxPlayers = 4;

    private static readonly UTF8Encoding StrictUtf8NoBom =
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly string[] SupportedLeagues =
    {
        "duelist-1v1",
        "derelict-scramble",
        "escort-convoy",
        "facility-raid"
    };

    private sealed class RawSeatArg
    {
        public int SideId { get; }
        public string ExplicitSeatId { get; }

        public RawSeatArg(int sideId, string explicitSeatId)
        {
            SideId = sideId;
            ExplicitSeatId = explicitSeatId;
        }
    }

    public static int Run(string[] args) => Run(args, Console.Out, Console.Error, null);

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, string root = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        if (args == null || args.Length == 0)
        {
            WriteUsage(stderr);
            return 2;
        }

        string mode = "arena";
        string leagueId = null;
        string opponentSpec = null;
        int? seed = null;
        string sessionDir = null;
        int controlledSide = 0;
        bool sideProvided = false;
        int? sides = null;
        double? maxSimSeconds = null;
        double idleTimeoutS = 600.0;
        var rawSeats = new List<RawSeatArg>();
        int? players = null;
        double seatTimeoutS = 0.0;
        HamrSeatTimeoutPolicy seatTimeoutPolicy = HamrSeatTimeoutPolicy.HoldOnce;
        HamrSeatQuitPolicy seatQuitPolicy = HamrSeatQuitPolicy.SeatDisconnect;
        double maxWindowS = 0.0;
        int? prTeams = null;
        var rawStrategicSeats = new List<RawSeatArg>();
        var rawTacticalSeats = new List<RawSeatArg>();
        string prAiStrategic = null;
        double? prWarmTtlS = null;
        int? prMaxWarmZones = null;
        string prScenario = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            switch (flag)
            {
                case "--mode":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out mode)) return 2;
                    break;
                case "--league":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out leagueId)) return 2;
                    break;
                case "--opponent":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out opponentSpec)) return 2;
                    break;
                case "--seed":
                    if (!TryReadInt(args, ref i, flag, stderr, out int parsedSeed)) return 2;
                    seed = parsedSeed;
                    break;
                case "--session-dir":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out sessionDir)) return 2;
                    break;
                case "--side":
                    if (!TryReadInt(args, ref i, flag, stderr, out controlledSide)) return 2;
                    sideProvided = true;
                    break;
                case "--sides":
                    if (!TryReadInt(args, ref i, flag, stderr, out int parsedSides)) return 2;
                    sides = parsedSides;
                    break;
                case "--seat":
                    if (!TryReadSeatArg(args, ref i, flag, stderr, out RawSeatArg seatArg)) return 2;
                    rawSeats.Add(seatArg);
                    break;
                case "--players":
                    if (!TryReadInt(args, ref i, flag, stderr, out int parsedPlayers)) return 2;
                    players = parsedPlayers;
                    break;
                case "--max-sim-seconds":
                    if (!TryReadPositiveDouble(args, ref i, flag, stderr, out double parsedMaxSim)) return 2;
                    maxSimSeconds = parsedMaxSim;
                    break;
                case "--idle-timeout-s":
                    if (!TryReadNonNegativeDouble(args, ref i, flag, stderr, out idleTimeoutS)) return 2;
                    break;
                case "--seat-timeout-s":
                    if (!TryReadNonNegativeDouble(args, ref i, flag, stderr, out seatTimeoutS)) return 2;
                    break;
                case "--seat-timeout-policy":
                    if (!TryReadSeatTimeoutPolicy(args, ref i, flag, stderr, out seatTimeoutPolicy)) return 2;
                    break;
                case "--seat-quit-policy":
                    if (!TryReadSeatQuitPolicy(args, ref i, flag, stderr, out seatQuitPolicy)) return 2;
                    break;
                case "--max-window-s":
                    if (!TryReadNonNegativeDouble(args, ref i, flag, stderr, out maxWindowS)) return 2;
                    break;
                case "--teams":
                    if (!TryReadInt(args, ref i, flag, stderr, out int parsedTeams)) return 2;
                    prTeams = parsedTeams;
                    break;
                case "--strategic-seat":
                    if (!TryReadSeatArg(args, ref i, flag, stderr, out RawSeatArg stratSeatArg)) return 2;
                    rawStrategicSeats.Add(stratSeatArg);
                    break;
                case "--tactical-seat":
                    if (!TryReadSeatArg(args, ref i, flag, stderr, out RawSeatArg tactSeatArg)) return 2;
                    rawTacticalSeats.Add(tactSeatArg);
                    break;
                case "--ai-strategic":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out prAiStrategic)) return 2;
                    break;
                case "--warm-ttl-s":
                    if (!TryReadNonNegativeDouble(args, ref i, flag, stderr, out double parsedWarmTtl)) return 2;
                    prWarmTtlS = parsedWarmTtl;
                    break;
                case "--max-warm-zones":
                    if (!TryReadInt(args, ref i, flag, stderr, out int parsedMaxWarm)) return 2;
                    prMaxWarmZones = parsedMaxWarm;
                    break;
                case "--scenario":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out prScenario)) return 2;
                    break;
                default:
                    WriteAsciiError(stderr, $"Unknown flag or unexpected argument '{flag}'.");
                    return 2;
            }
        }

        if (!string.Equals(mode, "arena", StringComparison.Ordinal) &&
            !string.Equals(mode, "sandbox", StringComparison.Ordinal) &&
            !string.Equals(mode, "profits-rising", StringComparison.Ordinal))
        {
            WriteAsciiError(stderr, $"Unsupported --mode '{mode}'. Expected 'arena', 'sandbox', or 'profits-rising'.");
            return 2;
        }

        bool hasPrOnlyFlags = prTeams.HasValue || rawStrategicSeats.Count > 0 || rawTacticalSeats.Count > 0 ||
                              prAiStrategic != null || prWarmTtlS.HasValue || prMaxWarmZones.HasValue || prScenario != null;

        if (string.Equals(mode, "profits-rising", StringComparison.Ordinal))
        {
            if (leagueId != null || opponentSpec != null || sideProvided || sides.HasValue || rawSeats.Count > 0 || players.HasValue)
            {
                WriteAsciiError(stderr, "Flags --league, --opponent, --side, --sides, --seat, and --players are forbidden in --mode profits-rising.");
                return 2;
            }
            if (!seed.HasValue)
            {
                WriteAsciiError(stderr, "Missing required --seed <int> flag.");
                return 2;
            }
            if (sessionDir == null)
            {
                WriteAsciiError(stderr, "Missing required --session-dir <dir> flag.");
                return 2;
            }

            int effectiveTeams = prTeams ?? ProfitsRisingHostOptions.DefaultTeamCount;
            if (effectiveTeams < 1 || effectiveTeams > 6)
            {
                WriteAsciiError(stderr, $"Flag '--teams' must be in [1, 6], got {effectiveTeams}.");
                return 2;
            }
            if (prMaxWarmZones.HasValue && prMaxWarmZones.Value < 0)
            {
                WriteAsciiError(stderr, $"Flag '--max-warm-zones' must be >= 0, got {prMaxWarmZones.Value}.");
                return 2;
            }

            string effectiveAi = prAiStrategic ?? ProfitsRisingHostOptions.DefaultAiStrategicKind;
            string normalizedAi = effectiveAi.Trim().ToLowerInvariant();
            if (normalizedAi != "passive" && normalizedAi != "quartermaster" && normalizedAi != "scheme")
            {
                WriteAsciiError(stderr, $"Unsupported --ai-strategic '{effectiveAi}'. Expected 'passive', 'quartermaster', or 'scheme'.");
                return 2;
            }

            var prSeatSpecs = new List<ProfitsRisingSeatSpec>();
            if (rawStrategicSeats.Count == 0 && rawTacticalSeats.Count == 0)
            {
                prSeatSpecs.Add(new ProfitsRisingSeatSpec("team0-strategic", 0, ProfitsRisingSeatRole.Strategic, 0));
                prSeatSpecs.Add(new ProfitsRisingSeatSpec("team0-tactical-0", 0, ProfitsRisingSeatRole.Tactical, 0));
            }
            else
            {
                var strategicTeamSeen = new HashSet<int>();
                var tacticalUnitsByTeam = new int[effectiveTeams];
                try
                {
                    for (int s = 0; s < rawStrategicSeats.Count; s++)
                    {
                        RawSeatArg raw = rawStrategicSeats[s];
                        if (raw.SideId < 0 || raw.SideId >= effectiveTeams)
                        {
                            WriteAsciiError(stderr, $"Flag '--strategic-seat' teamId must be in [0, {effectiveTeams - 1}], got {raw.SideId}.");
                            return 2;
                        }
                        if (!strategicTeamSeen.Add(raw.SideId))
                        {
                            WriteAsciiError(stderr, $"Duplicate --strategic-seat for team {raw.SideId}.");
                            return 2;
                        }
                        string seatId = raw.ExplicitSeatId ?? $"team{raw.SideId}-strategic";
                        prSeatSpecs.Add(new ProfitsRisingSeatSpec(seatId, raw.SideId, ProfitsRisingSeatRole.Strategic, 0));
                    }

                    for (int t = 0; t < rawTacticalSeats.Count; t++)
                    {
                        RawSeatArg raw = rawTacticalSeats[t];
                        if (raw.SideId < 0 || raw.SideId >= effectiveTeams)
                        {
                            WriteAsciiError(stderr, $"Flag '--tactical-seat' teamId must be in [0, {effectiveTeams - 1}], got {raw.SideId}.");
                            return 2;
                        }
                        int unitIdx = tacticalUnitsByTeam[raw.SideId]++;
                        string seatId = raw.ExplicitSeatId ?? $"team{raw.SideId}-tactical-{unitIdx}";
                        prSeatSpecs.Add(new ProfitsRisingSeatSpec(seatId, raw.SideId, ProfitsRisingSeatRole.Tactical, unitIdx));
                    }
                }
                catch (ArgumentException ex)
                {
                    WriteAsciiError(stderr, ex.Message);
                    return 2;
                }
            }

            var warmPolicy = new WarmZonePolicy(
                warmTtlSec: prWarmTtlS ?? WarmZonePolicy.Default.WarmTtlSec,
                maxWarmZones: prMaxWarmZones ?? WarmZonePolicy.Default.MaxWarmZones,
                deferCooldownDuringActiveCombatOrJump: true);

            ProfitsRisingHostOptions prHostOptions;
            try
            {
                prHostOptions = new ProfitsRisingHostOptions(
                    seed: seed.Value,
                    seatSpecs: prSeatSpecs,
                    scenarioId: prScenario ?? ProfitsRisingHostOptions.DefaultScenarioId,
                    teamCount: effectiveTeams,
                    aiStrategicKind: normalizedAi,
                    warmZonePolicy: warmPolicy,
                    maxSimSeconds: maxSimSeconds ?? ProfitsRisingHostOptions.DefaultMaxSimSeconds);
            }
            catch (ArgumentException ex)
            {
                WriteAsciiError(stderr, ex.Message);
                return 2;
            }

            return RunProfitsRising(
                prHostOptions,
                sessionDir,
                idleTimeoutS,
                seatTimeoutS,
                seatTimeoutPolicy,
                seatQuitPolicy,
                maxWindowS,
                stderr,
                root);
        }

        if (hasPrOnlyFlags)
        {
            WriteAsciiError(stderr, "Flags --teams, --strategic-seat, --tactical-seat, --ai-strategic, --warm-ttl-s, --max-warm-zones, and --scenario are only valid in --mode profits-rising.");
            return 2;
        }

        if (string.Equals(mode, "sandbox", StringComparison.Ordinal))
        {
            if (leagueId != null || opponentSpec != null || sideProvided || sides.HasValue || maxSimSeconds.HasValue || rawSeats.Count > 0)
            {
                WriteAsciiError(stderr, "Flags --league, --opponent, --side, --sides, --seat, and --max-sim-seconds are forbidden in --mode sandbox.");
                return 2;
            }
            int effectivePlayers = players ?? 1;
            if (effectivePlayers < 1 || effectivePlayers > MaxSandboxPlayers)
            {
                WriteAsciiError(stderr, $"Flag '--players' must be in [1, {MaxSandboxPlayers}], got {effectivePlayers}.");
                return 2;
            }
            if (!seed.HasValue)
            {
                WriteAsciiError(stderr, "Missing required --seed <int> flag.");
                return 2;
            }
            if (sessionDir == null)
            {
                WriteAsciiError(stderr, "Missing required --session-dir <dir> flag.");
                return 2;
            }
            return RunSandbox(
                seed.Value,
                sessionDir,
                effectivePlayers,
                idleTimeoutS,
                seatTimeoutS,
                seatTimeoutPolicy,
                seatQuitPolicy,
                maxWindowS,
                stderr,
                root);
        }

        // Arena mode.
        if (players.HasValue)
        {
            WriteAsciiError(stderr, "Flag '--players' is only valid in --mode sandbox.");
            return 2;
        }
        if (sideProvided && rawSeats.Count > 0)
        {
            WriteAsciiError(stderr, "Flags '--side' and '--seat' are mutually exclusive.");
            return 2;
        }
        if (leagueId == null)
        {
            WriteAsciiError(stderr, "Missing required --league flag.");
            return 2;
        }
        if (!SupportedLeagues.Contains(leagueId, StringComparer.Ordinal))
        {
            WriteAsciiError(stderr, $"Unsupported --league '{leagueId}'. Expected: {string.Join("|", SupportedLeagues)}.");
            return 2;
        }
        if (!seed.HasValue)
        {
            WriteAsciiError(stderr, "Missing required --seed <int> flag.");
            return 2;
        }
        if (sessionDir == null)
        {
            WriteAsciiError(stderr, "Missing required --session-dir <dir> flag.");
            return 2;
        }

        if (sides.HasValue && !string.Equals(leagueId, "derelict-scramble", StringComparison.Ordinal))
        {
            WriteAsciiError(stderr, $"Flag '--sides' is only valid for league 'derelict-scramble', not '{leagueId}'.");
            return 2;
        }
        if (string.Equals(leagueId, "derelict-scramble", StringComparison.Ordinal))
        {
            int effectiveSides = sides ?? 4;
            if (effectiveSides < 2 || effectiveSides > 6)
            {
                WriteAsciiError(stderr, $"--sides for derelict-scramble must be in [2, 6], got {effectiveSides}.");
                return 2;
            }
        }

        int expectedSideCount = string.Equals(leagueId, "derelict-scramble", StringComparison.Ordinal)
            ? (sides ?? 4)
            : 2;

        bool isMultiSeat = rawSeats.Count > 0;
        var sideShipCounts = new int[expectedSideCount];
        for (int s = 0; s < expectedSideCount; s++)
            sideShipCounts[s] = 1;

        List<AetheriaHamrSeatSpec> seatSpecs = null;
        var hamrSides = new HashSet<int>();

        if (isMultiSeat)
        {
            var countsPerSide = new int[expectedSideCount];
            for (int i = 0; i < rawSeats.Count; i++)
            {
                int sid = rawSeats[i].SideId;
                if (sid < 0 || sid >= expectedSideCount)
                {
                    WriteAsciiError(stderr, $"Flag '--seat' sideId must be in [0, {expectedSideCount - 1}] for league '{leagueId}', got {sid}.");
                    return 2;
                }
                countsPerSide[sid]++;
            }

            bool allowsCoop = string.Equals(leagueId, "escort-convoy", StringComparison.Ordinal) ||
                              string.Equals(leagueId, "facility-raid", StringComparison.Ordinal);
            for (int s = 0; s < expectedSideCount; s++)
            {
                if (countsPerSide[s] > 1 && !allowsCoop)
                {
                    WriteAsciiError(stderr, $"League '{leagueId}' does not support multiple seats on the same side (side {s} has {countsPerSide[s]} seats).");
                    return 2;
                }
                if (countsPerSide[s] > MaxCoopUnitsPerSide)
                {
                    WriteAsciiError(stderr, $"Side {s} exceeds maximum {MaxCoopUnitsPerSide} co-op seats, got {countsPerSide[s]}.");
                    return 2;
                }
                if (countsPerSide[s] > 0)
                {
                    sideShipCounts[s] = countsPerSide[s];
                    hamrSides.Add(s);
                }
            }

            var nextUnitPerSide = new int[expectedSideCount];
            var seenSeatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            seatSpecs = new List<AetheriaHamrSeatSpec>(rawSeats.Count);

            for (int i = 0; i < rawSeats.Count; i++)
            {
                var raw = rawSeats[i];
                int unitIdx = nextUnitPerSide[raw.SideId]++;
                string seatId = raw.ExplicitSeatId
                    ?? (countsPerSide[raw.SideId] > 1
                        ? $"side{raw.SideId}_u{unitIdx}"
                        : $"side{raw.SideId}");

                if (!HamrSession.IsValidSeatId(seatId))
                {
                    WriteAsciiError(stderr, $"Invalid seat ID '{seatId}'. Must match ^[A-Za-z0-9_-]{{1,32}}$.");
                    return 2;
                }
                if (!seenSeatIds.Add(seatId))
                {
                    WriteAsciiError(stderr, $"Duplicate seat ID '{seatId}' (seat IDs must be unique case-insensitively).");
                    return 2;
                }

                seatSpecs.Add(new AetheriaHamrSeatSpec(seatId, raw.SideId, unitIdx));
            }
        }
        else
        {
            if (controlledSide < 0 || controlledSide >= expectedSideCount)
            {
                WriteAsciiError(stderr, $"Flag '--side' must be in [0, {expectedSideCount - 1}] for league '{leagueId}', got {controlledSide}.");
                return 2;
            }
            hamrSides.Add(controlledSide);
        }

        bool hasAiSides = hamrSides.Count < expectedSideCount;
        if (hasAiSides && opponentSpec == null)
        {
            WriteAsciiError(stderr, "Missing required --opponent flag.");
            return 2;
        }
        if (!hasAiSides && opponentSpec != null)
        {
            WriteAsciiError(stderr, "Flag '--opponent' is forbidden when all sides are controlled by --seat.");
            return 2;
        }

        ITacticalLeague league = CreateLeague(leagueId, sides, maxSimSeconds, sideShipCounts);
        int sideCount = league.Roster.SideCount;

        string fullSessionDir;
        try
        {
            fullSessionDir = Path.GetFullPath(sessionDir);
            if (File.Exists(fullSessionDir))
            {
                WriteAsciiError(stderr, $"Session directory path '{fullSessionDir}' is an existing file.");
                return 2;
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
        {
            WriteAsciiError(stderr, $"Invalid --session-dir '{sessionDir}': {ex.Message}");
            return 2;
        }

        Func<IEinherjarBrain> opponentFactory = null;
        if (hasAiSides)
        {
            if (!TryValidateOpponentSpec(opponentSpec, stderr))
            {
                return 2;
            }

            if (!TryCreateOpponentFactory(opponentSpec, stderr, out opponentFactory, out int opponentExitCode))
            {
                return opponentExitCode;
            }
        }

        string resolvedRoot;
        try
        {
            resolvedRoot = root != null ? Path.GetFullPath(root) : AetherDb.FindRoot();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException || ex is ArgumentException || ex is IOException)
        {
            WriteAsciiError(stderr, $"Failed to resolve Aetheria root: {ex.Message}");
            return 1;
        }

        try
        {
            Directory.CreateDirectory(fullSessionDir);

            using AetheriaArenaAssets assets = AetheriaArenaAssets.Load(resolvedRoot);
            VerseConfig config = league.CreateVerseConfig(
                codeRev: "hamr-local",
                catalogRev: assets.CatalogRev,
                hostClass: HostDeterminismClass.Current());

            var sideBotIds = new string[sideCount];
            var sideBrains = new IEinherjarBrain[sideCount];
            for (int s = 0; s < sideCount; s++)
            {
                if (hamrSides.Contains(s))
                {
                    sideBotIds[s] = "aetheria.hamr";
                    sideBrains[s] = null;
                }
                else
                {
                    sideBotIds[s] = opponentSpec;
                    sideBrains[s] = opponentFactory();
                }
            }

            var fixture = new MatchFixture(
                fixtureIndex: 0,
                scenarioId: league.LeagueId,
                seed: seed.Value,
                variantTag: string.Empty,
                sides: league.Roster.Sides.ToArray(),
                sideBotIds: sideBotIds);

            using var host = isMultiSeat
                ? new AetheriaHamrHost(assets, league, config, fixture, seatSpecs, sideBrains)
                : new AetheriaHamrHost(assets, league, config, fixture, controlledSide, sideBrains);

            var options = new HamrSessionOptions(fullSessionDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false,
                IdleTimeoutSec = idleTimeoutS,
                DefaultCaptureFps = 10.0,
                SeatCommandTimeoutSec = seatTimeoutS,
                SeatTimeoutPolicy = seatTimeoutPolicy,
                SeatQuitPolicy = seatQuitPolicy,
                MaxWindowDurationSec = maxWindowS
            };

            var recorder = new FfmpegFrameRecorder(probeOnInit: false);
            var session = isMultiSeat
                ? new HamrSession(host.MultiSeatHost, options, EinherjarRegistry.Default, recorder)
                : new HamrSession(host, options, EinherjarRegistry.Default, recorder);

            return RunSessionLoop(session, () => host.ExitRequested, () => host.ExitCode, league.FixedDt);
        }
        catch (Exception ex)
        {
            WriteAsciiError(stderr, $"Internal error in hamr command: {ex.Message}");
            return 1;
        }
    }

    private static int RunProfitsRising(
        ProfitsRisingHostOptions hostOptions,
        string sessionDir,
        double idleTimeoutS,
        double seatTimeoutS,
        HamrSeatTimeoutPolicy seatTimeoutPolicy,
        HamrSeatQuitPolicy seatQuitPolicy,
        double maxWindowS,
        TextWriter stderr,
        string root)
    {
        string fullSessionDir;
        try
        {
            fullSessionDir = Path.GetFullPath(sessionDir);
            if (File.Exists(fullSessionDir))
            {
                WriteAsciiError(stderr, $"Session directory path '{fullSessionDir}' is an existing file.");
                return 2;
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
        {
            WriteAsciiError(stderr, $"Invalid --session-dir '{sessionDir}': {ex.Message}");
            return 2;
        }

        string resolvedRoot;
        try
        {
            resolvedRoot = root != null ? Path.GetFullPath(root) : AetherDb.FindRoot();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException || ex is ArgumentException || ex is IOException)
        {
            WriteAsciiError(stderr, $"Failed to resolve Aetheria root: {ex.Message}");
            return 1;
        }

        try
        {
            Directory.CreateDirectory(fullSessionDir);
            using var host = new AetheriaProfitsRisingHamrHost(resolvedRoot, hostOptions);
            var options = new HamrSessionOptions(fullSessionDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                MaxObservationContacts = 32,
                EnableVideoEncoding = false,
                IdleTimeoutSec = idleTimeoutS,
                DefaultCaptureFps = 10.0,
                SeatCommandTimeoutSec = seatTimeoutS,
                SeatTimeoutPolicy = seatTimeoutPolicy,
                SeatQuitPolicy = seatQuitPolicy,
                MaxWindowDurationSec = maxWindowS
            };

            var recorder = new FfmpegFrameRecorder(probeOnInit: false);
            var session = new HamrSession(host, options, EinherjarRegistry.Default, recorder);
            return RunSessionLoop(session, () => host.ExitRequested, () => host.ExitCode, SimClock.GameStep);
        }
        catch (Exception ex)
        {
            WriteAsciiError(stderr, $"Internal error in hamr command: {ex.Message}");
            return 1;
        }
    }

    private static int RunSandbox(
        int seed,
        string sessionDir,
        int players,
        double idleTimeoutS,
        double seatTimeoutS,
        HamrSeatTimeoutPolicy seatTimeoutPolicy,
        HamrSeatQuitPolicy seatQuitPolicy,
        double maxWindowS,
        TextWriter stderr,
        string root)
    {
        string fullSessionDir;
        try
        {
            fullSessionDir = Path.GetFullPath(sessionDir);
            if (File.Exists(fullSessionDir))
            {
                WriteAsciiError(stderr, $"Session directory path '{fullSessionDir}' is an existing file.");
                return 2;
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
        {
            WriteAsciiError(stderr, $"Invalid --session-dir '{sessionDir}': {ex.Message}");
            return 2;
        }

        string resolvedRoot;
        try
        {
            resolvedRoot = root != null ? Path.GetFullPath(root) : AetherDb.FindRoot();
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException || ex is ArgumentException || ex is IOException)
        {
            WriteAsciiError(stderr, $"Failed to resolve Aetheria root: {ex.Message}");
            return 1;
        }

        try
        {
            Directory.CreateDirectory(fullSessionDir);
            using AetheriaArenaAssets assets = AetheriaArenaAssets.Load(resolvedRoot);
            using var host = new AetheriaLivingZoneHamrHost(assets, seed, playerCount: players);
            var options = new HamrSessionOptions(fullSessionDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                MaxObservationContacts = 32,
                EnableVideoEncoding = false,
                IdleTimeoutSec = idleTimeoutS,
                DefaultCaptureFps = 10.0,
                SeatCommandTimeoutSec = seatTimeoutS,
                SeatTimeoutPolicy = seatTimeoutPolicy,
                SeatQuitPolicy = seatQuitPolicy,
                MaxWindowDurationSec = maxWindowS
            };

            var recorder = new FfmpegFrameRecorder(probeOnInit: false);
            var session = players >= 2
                ? new HamrSession(host.MultiSeatHost, options, EinherjarRegistry.Default, recorder)
                : new HamrSession(host, options, EinherjarRegistry.Default, recorder);

            return RunSessionLoop(session, () => host.ExitRequested, () => host.ExitCode, SimClock.GameStep);
        }
        catch (Exception ex)
        {
            WriteAsciiError(stderr, $"Internal error in hamr command: {ex.Message}");
            return 1;
        }
    }

    private static int RunSessionLoop(
        HamrSession session,
        Func<bool> isExitRequested,
        Func<int> getExitCode,
        double fixedDt)
    {
        session.BeginSession();

        const double idlePollDt = 0.02;

        while (!isExitRequested() && session.Phase != HamrSessionPhase.Done)
        {
            if (session.Phase == HamrSessionPhase.RunningWindow)
            {
                session.StepProcessFrame(fixedDt);
                if (session.Phase == HamrSessionPhase.RunningWindow)
                {
                    session.StepSimulationTick(fixedDt);
                }
            }
            else if (session.Phase == HamrSessionPhase.IdleWaitingForCommand)
            {
                session.StepProcessFrame(idlePollDt);
                if (!isExitRequested() && session.Phase == HamrSessionPhase.IdleWaitingForCommand)
                {
                    Thread.Sleep(20);
                }
            }
            else
            {
                session.StepProcessFrame(idlePollDt);
            }
        }

        return isExitRequested() ? getExitCode() : 0;
    }

    internal static bool TryCreateOpponentFactory(
        string opponentSpec,
        TextWriter stderr,
        out Func<IEinherjarBrain> factory,
        out int exitCode)
    {
        switch (opponentSpec)
        {
            case "goap":
                factory = () => new GoapEinherjarBrain();
                exitCode = 0;
                return true;
            case "utility":
                factory = () => new UtilityEinherjarBrain();
                exitCode = 0;
                return true;
            case "bt":
            case "behaviortree":
                factory = () => new BehaviorTreeEinherjarBrain();
                exitCode = 0;
                return true;
            case "minion":
                factory = () => AetheriaMinionBrain.Instance;
                exitCode = 0;
                return true;
        }

        if (opponentSpec.StartsWith("dsl:", StringComparison.Ordinal))
        {
            string rawPath = opponentSpec.Substring("dsl:".Length);
            string fullPath = Path.GetFullPath(rawPath);
            byte[] rawBytes;
            try
            {
                rawBytes = File.ReadAllBytes(fullPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                WriteAsciiError(stderr, $"Failed to read DSL policy '{fullPath}': {ex.Message}");
                factory = null;
                exitCode = 2;
                return false;
            }

            if ((rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF) ||
                (rawBytes.Length >= 2 && ((rawBytes[0] == 0xFF && rawBytes[1] == 0xFE) || (rawBytes[0] == 0xFE && rawBytes[1] == 0xFF))))
            {
                WriteAsciiError(stderr, $"DSL policy '{fullPath}' must be UTF-8 without BOM.");
                factory = null;
                exitCode = 3;
                return false;
            }

            string source;
            try
            {
                source = StrictUtf8NoBom.GetString(rawBytes);
            }
            catch (DecoderFallbackException ex)
            {
                WriteAsciiError(stderr, $"Invalid UTF-8 in DSL policy '{fullPath}': {ex.Message}");
                factory = null;
                exitCode = 3;
                return false;
            }

            if (!ValhallaPolicyDslCompiler.TryCompilePolicyDsl(
                    source,
                    out PolicySubmissionResult res,
                    out PolicyCompileError err,
                    AetheriaSmartObjects.Ontology))
            {
                WriteAsciiError(stderr, $"PolicyCompileError in '{fullPath}': {err}");
                factory = null;
                exitCode = 3;
                return false;
            }

            CompiledPolicy policy = res.Policy;
            factory = () => new EinherjarPolicyBrain(policy);
            exitCode = 0;
            return true;
        }

        WriteAsciiError(stderr, $"Unsupported --opponent '{opponentSpec}'. Expected goap|utility|bt|behaviortree|minion|dsl:<path>.");
        factory = null;
        exitCode = 2;
        return false;
    }

    private static bool TryValidateOpponentSpec(string opponentSpec, TextWriter stderr)
    {
        switch (opponentSpec)
        {
            case "goap":
            case "utility":
            case "bt":
            case "behaviortree":
            case "minion":
                return true;
        }

        if (opponentSpec.StartsWith("dsl:", StringComparison.Ordinal))
        {
            string rawPath = opponentSpec.Substring("dsl:".Length);
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                WriteAsciiError(stderr, "Missing path in --opponent 'dsl:<path>'.");
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(rawPath);
                if (!File.Exists(fullPath))
                {
                    WriteAsciiError(stderr, $"DSL policy file not found: '{fullPath}'.");
                    return false;
                }
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is NotSupportedException)
            {
                WriteAsciiError(stderr, $"Invalid DSL path '{rawPath}': {ex.Message}");
                return false;
            }
        }

        WriteAsciiError(stderr, $"Unsupported --opponent '{opponentSpec}'. Expected goap|utility|bt|behaviortree|minion|dsl:<path>.");
        return false;
    }

    private static ITacticalLeague CreateLeague(string leagueId, int? sides, double? maxSimSeconds, int[] sideShipCounts)
    {
        switch (leagueId)
        {
            case "duelist-1v1":
                return new DuelistLeague(maxSimSeconds.HasValue
                    ? new DuelistOptions { MaxSimSeconds = maxSimSeconds.Value }
                    : new DuelistOptions());
            case "derelict-scramble":
                return new BattleRoyaleLeague(new BattleRoyaleOptions
                {
                    SideCount = sides ?? 4,
                    MaxSimSeconds = maxSimSeconds ?? new BattleRoyaleOptions().MaxSimSeconds
                });
            case "escort-convoy":
                return new EscortLeague(new EscortOptions
                {
                    DefenderShipCount = sideShipCounts != null && sideShipCounts.Length > 0 ? sideShipCounts[0] : 1,
                    RaiderShipCount = sideShipCounts != null && sideShipCounts.Length > 1 ? sideShipCounts[1] : 1,
                    MaxSimSeconds = maxSimSeconds ?? new EscortOptions().MaxSimSeconds
                });
            case "facility-raid":
                return new RaidLeague(new RaidOptions
                {
                    AttackerShipCount = sideShipCounts != null && sideShipCounts.Length > 0 ? sideShipCounts[0] : 1,
                    DefenderShipCount = sideShipCounts != null && sideShipCounts.Length > 1 ? sideShipCounts[1] : 1,
                    MaxSimSeconds = maxSimSeconds ?? new RaidOptions().MaxSimSeconds
                });
            default:
                throw new InvalidOperationException($"Unsupported league '{leagueId}'.");
        }
    }

    private static void WriteUsage(TextWriter stderr)
    {
        WriteAsciiError(
            stderr,
            "usage: aetherdb hamr [--mode <arena|sandbox|profits-rising>] " +
            "(arena: --league <duelist-1v1|derelict-scramble|escort-convoy|facility-raid> " +
            "[--opponent <goap|utility|bt|behaviortree|minion|dsl:<path>>] --seed <int> --session-dir <dir> " +
            "[--side <0..N-1> | --seat <sideId>[:<seatId>] ...] [--sides <2..6>] [--max-sim-seconds <double>] " +
            "[--idle-timeout-s <double>] [--seat-timeout-s <double>] [--seat-timeout-policy <hold-once|forfeit>] " +
            "[--seat-quit-policy <disconnect|terminate>] [--max-window-s <double>] | " +
            "sandbox: --mode sandbox --seed <int> --session-dir <dir> [--players <1..4>] " +
            "[--idle-timeout-s <double>] [--seat-timeout-s <double>] [--seat-timeout-policy <hold-once|forfeit>] " +
            "[--seat-quit-policy <disconnect|terminate>] [--max-window-s <double>] | " +
            "profits-rising: --mode profits-rising --seed <int> --session-dir <dir> [--teams <1..6>] " +
            "[--strategic-seat <teamId>[:<seatId>] ...] [--tactical-seat <teamId>[:<seatId>] ...] " +
            "[--ai-strategic <passive|quartermaster|scheme>] [--warm-ttl-s <double>] [--max-warm-zones <int>] " +
            "[--scenario <id>] [--max-sim-seconds <double>] [--idle-timeout-s <double>] " +
            "[--seat-timeout-s <double>] [--seat-timeout-policy <hold-once|forfeit>] " +
            "[--seat-quit-policy <disconnect|terminate>] [--max-window-s <double>])");
    }

    private static void WriteAsciiError(TextWriter stderr, string message)
    {
        stderr.WriteLine(SanitizeAscii(message));
    }

    private static string SanitizeAscii(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if ((c >= 0x20 && c <= 0x7E) || c == '\r' || c == '\n' || c == '\t')
                sb.Append(c);
            else
                sb.Append('?');
        }
        return sb.ToString();
    }

    private static bool TryReadNonWhitespaceValue(string[] args, ref int index, string flag, TextWriter stderr, out string value)
    {
        if (index + 1 >= args.Length)
        {
            WriteAsciiError(stderr, $"Missing value for flag '{flag}'.");
            value = null;
            return false;
        }
        value = args[++index];
        if (string.IsNullOrWhiteSpace(value))
        {
            WriteAsciiError(stderr, $"Value for flag '{flag}' cannot be empty or whitespace.");
            value = null;
            return false;
        }
        return true;
    }

    private static bool TryReadSeatArg(string[] args, ref int index, string flag, TextWriter stderr, out RawSeatArg seatArg)
    {
        seatArg = null;
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out string raw))
            return false;

        int colonIdx = raw.IndexOf(':');
        string sidePart;
        string seatIdPart = null;
        if (colonIdx >= 0)
        {
            if (raw.IndexOf(':', colonIdx + 1) >= 0)
            {
                WriteAsciiError(stderr, $"Invalid --seat value '{raw}'. Expected '<sideId>' or '<sideId>:<seatId>'.");
                return false;
            }
            sidePart = raw.Substring(0, colonIdx);
            seatIdPart = raw.Substring(colonIdx + 1);
            if (string.IsNullOrWhiteSpace(seatIdPart))
            {
                WriteAsciiError(stderr, $"Invalid --seat value '{raw}': seatId after ':' cannot be empty.");
                return false;
            }
        }
        else
        {
            sidePart = raw;
        }

        if (!int.TryParse(sidePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sideId))
        {
            WriteAsciiError(stderr, $"Invalid sideId in --seat value '{raw}'. Expected integer '<sideId>' or '<sideId>:<seatId>'.");
            return false;
        }

        seatArg = new RawSeatArg(sideId, seatIdPart);
        return true;
    }

    private static bool TryReadSeatTimeoutPolicy(string[] args, ref int index, string flag, TextWriter stderr, out HamrSeatTimeoutPolicy policy)
    {
        policy = HamrSeatTimeoutPolicy.HoldOnce;
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out string raw))
            return false;

        switch (raw)
        {
            case "hold-once":
                policy = HamrSeatTimeoutPolicy.HoldOnce;
                return true;
            case "forfeit":
                policy = HamrSeatTimeoutPolicy.Forfeit;
                return true;
            default:
                WriteAsciiError(stderr, $"Unsupported {flag} '{raw}'. Expected 'hold-once' or 'forfeit'.");
                return false;
        }
    }

    private static bool TryReadSeatQuitPolicy(string[] args, ref int index, string flag, TextWriter stderr, out HamrSeatQuitPolicy policy)
    {
        policy = HamrSeatQuitPolicy.SeatDisconnect;
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out string raw))
            return false;

        switch (raw)
        {
            case "disconnect":
                policy = HamrSeatQuitPolicy.SeatDisconnect;
                return true;
            case "terminate":
                policy = HamrSeatQuitPolicy.TerminateSession;
                return true;
            default:
                WriteAsciiError(stderr, $"Unsupported {flag} '{raw}'. Expected 'disconnect' or 'terminate'.");
                return false;
        }
    }

    private static bool TryReadInt(string[] args, ref int index, string flag, TextWriter stderr, out int value)
    {
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out string raw) ||
            !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            WriteAsciiError(stderr, $"Invalid integer value for flag '{flag}'.");
            value = 0;
            return false;
        }
        return true;
    }

    private static bool TryReadPositiveDouble(string[] args, ref int index, string flag, TextWriter stderr, out double value)
    {
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out string raw) ||
            !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
            !double.IsFinite(value) ||
            value <= 0.0)
        {
            WriteAsciiError(stderr, $"Flag '{flag}' must be a finite number > 0.");
            value = 0.0;
            return false;
        }
        return true;
    }

    private static bool TryReadNonNegativeDouble(string[] args, ref int index, string flag, TextWriter stderr, out double value)
    {
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out string raw) ||
            !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
            !double.IsFinite(value) ||
            value < 0.0)
        {
            WriteAsciiError(stderr, $"Flag '{flag}' must be a finite number >= 0.");
            value = 0.0;
            return false;
        }
        return true;
    }
}
