using System;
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
    private static readonly UTF8Encoding StrictUtf8NoBom =
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly string[] SupportedLeagues =
    {
        "duelist-1v1",
        "derelict-scramble",
        "escort-convoy",
        "facility-raid"
    };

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
                case "--max-sim-seconds":
                    if (!TryReadPositiveDouble(args, ref i, flag, stderr, out double parsedMaxSim)) return 2;
                    maxSimSeconds = parsedMaxSim;
                    break;
                case "--idle-timeout-s":
                    if (!TryReadNonNegativeDouble(args, ref i, flag, stderr, out idleTimeoutS)) return 2;
                    break;
                default:
                    WriteAsciiError(stderr, $"Unknown flag or unexpected argument '{flag}'.");
                    return 2;
            }
        }

        if (!string.Equals(mode, "arena", StringComparison.Ordinal) &&
            !string.Equals(mode, "sandbox", StringComparison.Ordinal))
        {
            WriteAsciiError(stderr, $"Unsupported --mode '{mode}'. Expected 'arena' or 'sandbox'.");
            return 2;
        }

        if (string.Equals(mode, "sandbox", StringComparison.Ordinal))
        {
            if (leagueId != null || opponentSpec != null || sideProvided || sides.HasValue || maxSimSeconds.HasValue)
            {
                WriteAsciiError(stderr, "Flags --league, --opponent, --side, --sides, and --max-sim-seconds are forbidden in --mode sandbox.");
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
            return RunSandbox(seed.Value, sessionDir, idleTimeoutS, stderr, root);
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
        if (opponentSpec == null)
        {
            WriteAsciiError(stderr, "Missing required --opponent flag.");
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

        ITacticalLeague league = CreateLeague(leagueId, sides, maxSimSeconds);
        int sideCount = league.Roster.SideCount;
        if (controlledSide < 0 || controlledSide >= sideCount)
        {
            WriteAsciiError(stderr, $"Flag '--side' must be in [0, {sideCount - 1}] for league '{leagueId}', got {controlledSide}.");
            return 2;
        }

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

        if (!TryValidateOpponentSpec(opponentSpec, stderr))
        {
            return 2;
        }

        if (!TryCreateOpponentFactory(opponentSpec, stderr, out Func<IEinherjarBrain> opponentFactory, out int opponentExitCode))
        {
            return opponentExitCode;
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
                if (s == controlledSide)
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

            using var host = new AetheriaHamrHost(assets, league, config, fixture, controlledSide, sideBrains);
            var options = new HamrSessionOptions(fullSessionDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false,
                IdleTimeoutSec = idleTimeoutS,
                DefaultCaptureFps = 10.0
            };

            var recorder = new FfmpegFrameRecorder(probeOnInit: false);
            var session = new HamrSession(host, options, EinherjarRegistry.Default, recorder);
            session.BeginSession();

            double fixedDt = league.FixedDt;
            const double idlePollDt = 0.02;

            while (!host.ExitRequested && session.Phase != HamrSessionPhase.Done)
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
                    if (!host.ExitRequested && session.Phase == HamrSessionPhase.IdleWaitingForCommand)
                    {
                        Thread.Sleep(20);
                    }
                }
                else
                {
                    session.StepProcessFrame(idlePollDt);
                }
            }

            return host.ExitRequested ? host.ExitCode : 0;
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
        double idleTimeoutS,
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
            using var host = new AetheriaLivingZoneHamrHost(assets, seed);
            var options = new HamrSessionOptions(fullSessionDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                MaxObservationContacts = 32,
                EnableVideoEncoding = false,
                IdleTimeoutSec = idleTimeoutS,
                DefaultCaptureFps = 10.0
            };

            var recorder = new FfmpegFrameRecorder(probeOnInit: false);
            var session = new HamrSession(host, options, EinherjarRegistry.Default, recorder);
            session.BeginSession();

            double fixedDt = SimClock.GameStep;
            const double idlePollDt = 0.02;

            while (!host.ExitRequested && session.Phase != HamrSessionPhase.Done)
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
                    if (!host.ExitRequested && session.Phase == HamrSessionPhase.IdleWaitingForCommand)
                    {
                        Thread.Sleep(20);
                    }
                }
                else
                {
                    session.StepProcessFrame(idlePollDt);
                }
            }

            return host.ExitRequested ? host.ExitCode : 0;
        }
        catch (Exception ex)
        {
            WriteAsciiError(stderr, $"Internal error in hamr command: {ex.Message}");
            return 1;
        }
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

    private static ITacticalLeague CreateLeague(string leagueId, int? sides, double? maxSimSeconds)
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
                return new EscortLeague(maxSimSeconds.HasValue
                    ? new EscortOptions { MaxSimSeconds = maxSimSeconds.Value }
                    : new EscortOptions());
            case "facility-raid":
                return new RaidLeague(maxSimSeconds.HasValue
                    ? new RaidOptions { MaxSimSeconds = maxSimSeconds.Value }
                    : new RaidOptions());
            default:
                throw new InvalidOperationException($"Unsupported league '{leagueId}'.");
        }
    }

    private static void WriteUsage(TextWriter stderr)
    {
        WriteAsciiError(
            stderr,
            "usage: aetherdb hamr [--mode <arena|sandbox>] " +
            "(arena: --league <duelist-1v1|derelict-scramble|escort-convoy|facility-raid> " +
            "--opponent <goap|utility|bt|behaviortree|minion|dsl:<path>> --seed <int> --session-dir <dir> " +
            "[--side <0..N-1>] [--sides <2..6>] [--max-sim-seconds <double>] [--idle-timeout-s <double>] | " +
            "sandbox: --mode sandbox --seed <int> --session-dir <dir> [--idle-timeout-s <double>])");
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
