using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using GameCult.Einherjar;
using GameCult.Njordr;
using GameCult.Valhalla;
using GameCult.Valhalla.Caching;

public static class ValhallaCommand
{
    private const string TacticalVerseId = "aetheria.tactical";
    private const string StrategicScenarioId = "demo-terminus";

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly string[] ForbiddenStoreMarkers =
    {
        "run.cc",
        "player.cc",
        "Aetheria.cc",
        "run.cc.records",
        "player.cc.records",
        "Aetheria.cc.records"
    };

    private static readonly string[] SupportedStrategicScenarios =
    {
        StrategicScenarioId,
        "main-galaxy",
        "profits-rising"
    };

    private static bool IsSupportedStrategicScenario(string scenarioId) =>
        SupportedStrategicScenarios.Contains(scenarioId, StringComparer.Ordinal);

    private static readonly string[] SupportedTacticalLeagues =
    {
        "duelist-1v1",
        "derelict-scramble",
        "escort-convoy",
        "facility-raid"
    };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, string root = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        if (args == null || args.Length == 0)
        {
            WriteUsage(stderr);
            return 2;
        }

        try
        {
            string subcommand = args[0];
            string[] rest = args.Skip(1).ToArray();
            switch (subcommand)
            {
                case "--help":
                case "-h":
                case "help":
                    WriteUsage(stdout);
                    return 0;
                case "tactical":
                    return RunTactical(rest, stdout, stderr, root);
                case "strategic":
                    return RunStrategic(rest, stdout, stderr, root);
                case "verify":
                    return RunVerify(rest, stdout, stderr, root);
                case "leaderboard":
                    return RunLeaderboard(rest, stdout, stderr);
                default:
                    stderr.WriteLine($"Unknown valhalla subcommand '{subcommand}'.");
                    WriteUsage(stderr);
                    return 2;
            }
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Internal error in valhalla command: {ex.Message}");
            return 1;
        }
    }

    private static void WriteUsage(TextWriter stderr)
    {
        stderr.WriteLine("usage: aetherdb valhalla <tactical|strategic|verify|leaderboard> [options]");
    }

    private static int RunTactical(string[] args, TextWriter stdout, TextWriter stderr, string root)
    {
        string leagueId = null;
        string loadoutName = null;
        var botSpecs = new List<string>();
        int? seedCount = null;
        int seedStart = 0;
        string scenarioId = null;
        int mirrors = 2;
        int? sides = null;
        int parallel = 1;
        BenchmarkTrack track = BenchmarkTrack.Quick;
        double cpuBudgetMs = 0.0;
        CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory;
        double? maxSimSeconds = null;
        string codeRevArg = null;
        string runId = null;
        string storeDir = null;
        bool captureReplays = false;
        string replayDir = null;
        string format = "markdown";
        string jsonOut = null;
        string ndjsonOut = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            switch (flag)
            {
                case "--help":
                case "-h":
                    WriteUsage(stdout);
                    return 0;
                case "--league":
                    if (!TryReadValue(args, ref i, flag, stderr, out leagueId)) return 2;
                    break;
                case "--loadout":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out loadoutName)) return 2;
                    break;
                case "--bots":
                {
                    int start = i + 1;
                    while (i + 1 < args.Length &&
                           !args[i + 1].StartsWith("--", StringComparison.Ordinal) &&
                           !string.Equals(args[i + 1], "-h", StringComparison.Ordinal))
                    {
                        i++;
                        botSpecs.Add(args[i]);
                    }
                    if (i + 1 == start)
                    {
                        stderr.WriteLine("Flag '--bots' requires at least one bot specification.");
                        return 2;
                    }
                    break;
                }
                case "--seeds":
                    if (!TryReadPositiveInt(args, ref i, flag, stderr, out int parsedSeeds)) return 2;
                    seedCount = parsedSeeds;
                    break;
                case "--seed-start":
                    if (!TryReadInt(args, ref i, flag, stderr, out seedStart)) return 2;
                    break;
                case "--scenario":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out scenarioId)) return 2;
                    break;
                case "--mirrors":
                    if (!TryReadPositiveInt(args, ref i, flag, stderr, out mirrors)) return 2;
                    break;
                case "--sides":
                    if (!TryReadPositiveInt(args, ref i, flag, stderr, out int parsedSides)) return 2;
                    sides = parsedSides;
                    break;
                case "--parallel":
                    if (!TryReadPositiveInt(args, ref i, flag, stderr, out parallel)) return 2;
                    break;
                case "--track":
                    if (!TryReadEnum(args, ref i, flag, stderr, out track)) return 2;
                    break;
                case "--cpu-budget-ms":
                    if (!TryReadNonNegativeDouble(args, ref i, flag, stderr, out cpuBudgetMs)) return 2;
                    break;
                case "--cpu-policy":
                    if (!TryReadEnum(args, ref i, flag, stderr, out cpuPolicy)) return 2;
                    break;
                case "--max-sim-seconds":
                    if (!TryReadPositiveDouble(args, ref i, flag, stderr, out double parsedMaxSim)) return 2;
                    maxSimSeconds = parsedMaxSim;
                    break;
                case "--code-rev":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out codeRevArg)) return 2;
                    break;
                case "--run-id":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out runId)) return 2;
                    break;
                case "--store":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out storeDir)) return 2;
                    break;
                case "--capture-replays":
                    captureReplays = true;
                    break;
                case "--replay-dir":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out replayDir)) return 2;
                    break;
                case "--format":
                    if (!TryReadFormat(args, ref i, flag, new[] { "markdown", "json", "ndjson" }, stderr, out format)) return 2;
                    break;
                case "--json-out":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out jsonOut)) return 2;
                    break;
                case "--ndjson-out":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out ndjsonOut)) return 2;
                    break;
                default:
                    stderr.WriteLine($"Unknown flag or unexpected argument '{flag}'.");
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(leagueId) || !SupportedTacticalLeagues.Contains(leagueId, StringComparer.Ordinal))
        {
            stderr.WriteLine($"Invalid or missing --league '{leagueId}'. Expected one of: {string.Join(", ", SupportedTacticalLeagues)}.");
            return 2;
        }
        if (botSpecs.Count == 0)
        {
            stderr.WriteLine("Missing required --bots <spec>... flag.");
            return 2;
        }
        if (!seedCount.HasValue)
        {
            stderr.WriteLine("Missing required --seeds <N> flag.");
            return 2;
        }

        if (sides.HasValue && !string.Equals(leagueId, "derelict-scramble", StringComparison.Ordinal))
        {
            stderr.WriteLine($"Flag '--sides' is only valid for league 'derelict-scramble', not '{leagueId}'.");
            return 2;
        }
        if (string.Equals(leagueId, "derelict-scramble", StringComparison.Ordinal))
        {
            int effectiveSides = sides ?? 4;
            if (effectiveSides < 2 || effectiveSides > 6)
            {
                stderr.WriteLine($"--sides for derelict-scramble must be in [2, 6], got {effectiveSides}.");
                return 2;
            }
        }

        if (storeDir != null && !ValidateStoreDirectoryForOpen(storeDir, stderr))
        {
            return 2;
        }
        if (!ValidateOutputPaths(replayDir, jsonOut, ndjsonOut, stderr))
        {
            return 2;
        }

        string resolvedRoot = ResolveRootPath(root, stderr);
        if (resolvedRoot == null)
        {
            return 2;
        }

        if (!ResolveCodeRev(resolvedRoot, codeRevArg, stderr, out string codeRev))
        {
            return 2;
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        string effectiveRunId = runId ?? BuildDefaultRunId("tactical", leagueId, nowUtc);
        if (storeDir != null && IsDuplicateRunId(storeDir, TacticalVerseId, leagueId, effectiveRunId, stderr, out bool probeFailed))
        {
            return probeFailed ? 2 : 7;
        }

        using LoadedBotSet<IEinherjarBrain> bots = ValhallaBotLoader.LoadTacticalForRun(botSpecs, stderr, out int botExitCode);
        if (bots == null)
        {
            return botExitCode;
        }

        using AetheriaArenaAssets assets = AetheriaArenaAssets.Load(resolvedRoot);
        if (loadoutName != null)
        {
            using var probeCache = AetheriaStores.Open(assets.ComposedCatalogPath);
            if (probeCache.Get<Loadout>(Loadouts.KeyOf(loadoutName)) == null)
            {
                stderr.WriteLine($"Unknown --loadout '{loadoutName}': no Loadout with that name exists in the composed catalog.");
                return 2;
            }
        }

        ITacticalLeague league = CreateTacticalLeague(leagueId, sides, maxSimSeconds, loadoutName);
        string effectiveScenario = scenarioId ?? leagueId;
        string variantTag = loadoutName != null ? "loadout:" + loadoutName : string.Empty;
        ScenarioSeedSpec[] seeds = BuildSeeds(effectiveScenario, seedStart, seedCount.Value, variantTag);
        bool effectiveCaptureReplays = captureReplays || replayDir != null;

        VerseConfig config = league.CreateVerseConfig(
            codeRev,
            assets.CatalogRev,
            HostDeterminismClass.Current(),
            cpuBudgetMs,
            cpuPolicy);

        BenchmarkRunResult result = ValhallaTournamentRunner.Run<IEinherjarBrain>(
            runId: effectiveRunId,
            track: track,
            config: config,
            seeds: seeds,
            botIds: bots.BotIds,
            botMetadata: bots.Metadata,
            hostFactory: () => new AetheriaTacticalHost(assets, league, config),
            brainFactory: bots.GetBrain,
            timestampUtc: nowUtc,
            mirrors: mirrors,
            captureReplays: effectiveCaptureReplays,
            maxParallelism: parallel);

        return PersistAndEmitRunResult(result, storeDir, replayDir, format, jsonOut, ndjsonOut, stdout, stderr);
    }

    private static int RunStrategic(string[] args, TextWriter stdout, TextWriter stderr, string root)
    {
        var botSpecs = new List<string>();
        int? seedCount = null;
        int seedStart = 0;
        string scenarioId = StrategicScenarioId;
        long ticks = AetheriaStrategicHost.DefaultMaxTicks;
        int sides = 2;
        int mirrors = 2;
        int parallel = 1;
        string gateArg = "closed";
        long? gateMaxUnits = null;
        BenchmarkTrack track = BenchmarkTrack.Quick;
        double cpuBudgetMs = 0.0;
        CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory;
        string codeRevArg = null;
        string runId = null;
        string storeDir = null;
        bool captureReplays = false;
        string replayDir = null;
        string format = "markdown";
        string jsonOut = null;
        string ndjsonOut = null;

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            switch (flag)
            {
                case "--help":
                case "-h":
                    WriteUsage(stdout);
                    return 0;
                case "--bots":
                {
                    int start = i + 1;
                    while (i + 1 < args.Length &&
                           !args[i + 1].StartsWith("--", StringComparison.Ordinal) &&
                           !string.Equals(args[i + 1], "-h", StringComparison.Ordinal))
                    {
                        i++;
                        botSpecs.Add(args[i]);
                    }
                    if (i + 1 == start)
                    {
                        stderr.WriteLine("Flag '--bots' requires at least one bot specification.");
                        return 2;
                    }
                    break;
                }
                case "--seeds":
                    if (!TryReadPositiveInt(args, ref i, flag, stderr, out int parsedSeeds)) return 2;
                    seedCount = parsedSeeds;
                    break;
                case "--seed-start":
                    if (!TryReadInt(args, ref i, flag, stderr, out seedStart)) return 2;
                    break;
                case "--scenario":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out scenarioId)) return 2;
                    break;
                case "--ticks":
                    if (!TryReadPositiveLong(args, ref i, flag, stderr, out ticks)) return 2;
                    break;
                case "--sides":
                    if (!TryReadPositiveInt(args, ref i, flag, stderr, out sides)) return 2;
                    break;
                case "--mirrors":
                    if (!TryReadPositiveInt(args, ref i, flag, stderr, out mirrors)) return 2;
                    break;
                case "--parallel":
                    if (!TryReadPositiveInt(args, ref i, flag, stderr, out parallel)) return 2;
                    break;
                case "--gate":
                    if (!TryReadFormat(args, ref i, flag, new[] { "closed", "open" }, stderr, out gateArg)) return 2;
                    break;
                case "--gate-max-units":
                    if (!TryReadLong(args, ref i, flag, stderr, out long parsedGateMax)) return 2;
                    gateMaxUnits = parsedGateMax;
                    break;
                case "--track":
                    if (!TryReadEnum(args, ref i, flag, stderr, out track)) return 2;
                    break;
                case "--cpu-budget-ms":
                    if (!TryReadNonNegativeDouble(args, ref i, flag, stderr, out cpuBudgetMs)) return 2;
                    break;
                case "--cpu-policy":
                    if (!TryReadEnum(args, ref i, flag, stderr, out cpuPolicy)) return 2;
                    break;
                case "--code-rev":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out codeRevArg)) return 2;
                    break;
                case "--run-id":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out runId)) return 2;
                    break;
                case "--store":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out storeDir)) return 2;
                    break;
                case "--capture-replays":
                    captureReplays = true;
                    break;
                case "--replay-dir":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out replayDir)) return 2;
                    break;
                case "--format":
                    if (!TryReadFormat(args, ref i, flag, new[] { "markdown", "json", "ndjson" }, stderr, out format)) return 2;
                    break;
                case "--json-out":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out jsonOut)) return 2;
                    break;
                case "--ndjson-out":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out ndjsonOut)) return 2;
                    break;
                default:
                    stderr.WriteLine($"Unknown flag or unexpected argument '{flag}'.");
                    return 2;
            }
        }

        if (botSpecs.Count == 0)
        {
            stderr.WriteLine("Missing required --bots <spec>... flag.");
            return 2;
        }
        if (!seedCount.HasValue)
        {
            stderr.WriteLine("Missing required --seeds <N> flag.");
            return 2;
        }
        if (!IsSupportedStrategicScenario(scenarioId))
        {
            stderr.WriteLine($"Unsupported strategic --scenario '{scenarioId}'. Expected one of: {string.Join(", ", SupportedStrategicScenarios)}.");
            return 2;
        }
        int maxStrategicSides = GetStrategicMaxSides(scenarioId);
        if (sides < 1 || sides > maxStrategicSides)
        {
            stderr.WriteLine($"--sides for strategic scenario '{scenarioId}' must be in [1, {maxStrategicSides}], got {sides}.");
            return 2;
        }
        if (!TryBuildGateConfig(gateArg, gateMaxUnits, stderr, out AetheriaGateConfig gateConfig, out string gateMode))
        {
            return 2;
        }
        if (storeDir != null && !ValidateStoreDirectoryForOpen(storeDir, stderr))
        {
            return 2;
        }
        if (!ValidateOutputPaths(replayDir, jsonOut, ndjsonOut, stderr))
        {
            return 2;
        }

        string resolvedRoot = ResolveRootPath(root, stderr);
        if (resolvedRoot == null)
        {
            return 2;
        }

        if (!ResolveCodeRev(resolvedRoot, codeRevArg, stderr, out string codeRev))
        {
            return 2;
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        string effectiveRunId = runId ?? BuildDefaultRunId("strategic", AetheriaStrategicHost.DefaultLeagueId, nowUtc);
        if (storeDir != null && IsDuplicateRunId(
            storeDir,
            AetheriaStrategicHost.DefaultVerseId,
            AetheriaStrategicHost.DefaultLeagueId,
            effectiveRunId,
            stderr,
            out bool probeFailed))
        {
            return probeFailed ? 2 : 7;
        }

        var lazyQmConfig = new Lazy<QuartermasterConfig>(
            () => AetheriaStrategicHost.CreateCatalogQuartermasterConfig(resolvedRoot),
            System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

        using LoadedBotSet<IStrategicBrain> bots = ValhallaBotLoader.LoadStrategicForRun(
            botSpecs,
            () => lazyQmConfig.Value,
            stderr,
            out int botExitCode);
        if (bots == null)
        {
            return botExitCode;
        }

        string catalogRev = AetheriaStrategicHost.ComputeBootedCatalogSha256(resolvedRoot);
        string ontologyDigest = AetheriaStrategicHost.ComputeOntologyDigest(sides, scenarioId, gateMode);
        double fixedDt = AetheriaStrategicHost.DefaultFixedDt;
        double maxSimSeconds = ticks * fixedDt;

        var config = new VerseConfig(
            verseId: AetheriaStrategicHost.DefaultVerseId,
            revision: AetheriaStrategicHost.DefaultVerseRev,
            leagueId: AetheriaStrategicHost.DefaultLeagueId,
            codeRev: codeRev,
            catalogRev: catalogRev,
            hostClass: HostDeterminismClass.Current(),
            roster: VerseRosterSpec.Symmetric(sides, unitsPerSide: 1, roleId: "contender"),
            maxSimSeconds: maxSimSeconds,
            fixedDt: fixedDt,
            cpuBudgetMs: cpuBudgetMs,
            cpuPolicy: cpuPolicy,
            ontologyDigest: ontologyDigest);

        ScenarioSeedSpec[] seeds = BuildSeeds(scenarioId, seedStart, seedCount.Value);
        bool effectiveCaptureReplays = captureReplays || replayDir != null;

        BenchmarkRunResult result = ValhallaTournamentRunner.Run<IStrategicBrain>(
            runId: effectiveRunId,
            track: track,
            config: config,
            seeds: seeds,
            botIds: bots.BotIds,
            botMetadata: bots.Metadata,
            hostFactory: () => new AetheriaStrategicHost(resolvedRoot, config, gateConfig),
            brainFactory: bots.GetBrain,
            timestampUtc: nowUtc,
            mirrors: mirrors,
            captureReplays: effectiveCaptureReplays,
            maxParallelism: parallel);

        return PersistAndEmitRunResult(result, storeDir, replayDir, format, jsonOut, ndjsonOut, stdout, stderr);
    }

    private static int RunVerify(string[] args, TextWriter stdout, TextWriter stderr, string root)
    {
        string replayPath = null;
        var botBindings = new Dictionary<string, string>(StringComparer.Ordinal);
        string gateArg = "closed";
        bool gateSpecified = false;
        long? gateMaxUnits = null;
        bool gateMaxUnitsSpecified = false;
        string codeRevArg = null;
        string format = "text";

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            switch (flag)
            {
                case "--help":
                case "-h":
                    WriteUsage(stdout);
                    return 0;
                case "--replay":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out replayPath)) return 2;
                    break;
                case "--bot":
                {
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out string mapping)) return 2;
                    int eq = mapping.IndexOf('=');
                    if (eq <= 0 || eq == mapping.Length - 1)
                    {
                        stderr.WriteLine($"Invalid --bot '{mapping}'. Expected <botId>=<spec>.");
                        return 2;
                    }
                    string botId = mapping.Substring(0, eq);
                    string spec = mapping.Substring(eq + 1);
                    if (string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(spec))
                    {
                        stderr.WriteLine($"Invalid --bot '{mapping}'. Expected non-empty <botId>=<spec>.");
                        return 2;
                    }
                    if (botId.StartsWith("builtin:", StringComparison.Ordinal))
                    {
                        stderr.WriteLine($"Cannot override built-in bot '{botId}' via --bot.");
                        return 2;
                    }
                    if (botBindings.ContainsKey(botId))
                    {
                        stderr.WriteLine($"Duplicate --bot binding for '{botId}'.");
                        return 2;
                    }
                    botBindings.Add(botId, spec);
                    break;
                }
                case "--gate":
                    if (!TryReadFormat(args, ref i, flag, new[] { "closed", "open" }, stderr, out gateArg)) return 2;
                    gateSpecified = true;
                    break;
                case "--gate-max-units":
                    if (!TryReadLong(args, ref i, flag, stderr, out long parsedGateMax)) return 2;
                    gateMaxUnits = parsedGateMax;
                    gateMaxUnitsSpecified = true;
                    break;
                case "--code-rev":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out codeRevArg)) return 2;
                    break;
                case "--format":
                    if (!TryReadFormat(args, ref i, flag, new[] { "text", "json" }, stderr, out format)) return 2;
                    break;
                default:
                    stderr.WriteLine($"Unknown flag or unexpected argument '{flag}'.");
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(replayPath))
        {
            stderr.WriteLine("Missing required --replay <file.vhlr> flag.");
            return 2;
        }
        if (!TryBuildGateConfig(gateArg, gateMaxUnits, stderr, out AetheriaGateConfig gateConfig, out string gateMode))
        {
            return 2;
        }

        string fullReplayPath = Path.GetFullPath(replayPath);
        if (!File.Exists(fullReplayPath))
        {
            stderr.WriteLine($"Replay file not found: '{fullReplayPath}'.");
            return 2;
        }

        ValhallaReplayEnvelope expected;
        try
        {
            using var fs = new FileStream(fullReplayPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            expected = ValhallaReplayEnvelope.Read(fs);
        }
        catch (Exception ex) when (ex is InvalidDataException || ex is EndOfStreamException || ex is ArgumentException)
        {
            stderr.WriteLine($"Invalid replay envelope '{fullReplayPath}': {ex.Message}");
            return 2;
        }

        HostDeterminismClass actualHostClass = HostDeterminismClass.Current();
        if (!expected.HostClass.Equals(actualHostClass))
        {
            var hostMismatch = ReplayVerifyResult.HostClassMismatch(expected.HostClass.ToString(), actualHostClass.ToString());
            WriteVerifyResult(stdout, stderr, format, expected, hostMismatch);
            return 4;
        }

        bool isTactical = string.Equals(expected.VerseId, TacticalVerseId, StringComparison.Ordinal);
        bool isStrategic = string.Equals(expected.VerseId, AetheriaStrategicHost.DefaultVerseId, StringComparison.Ordinal);
        if (!isTactical && !isStrategic)
        {
            var unknownVerse = ReplayVerifyResult.HostClassMismatch(
                expected.VerseId,
                $"{TacticalVerseId}|{AetheriaStrategicHost.DefaultVerseId}");
            WriteVerifyResult(stdout, stderr, format, expected, unknownVerse, $"Unsupported VerseId '{expected.VerseId}'.");
            return 4;
        }

        if (isTactical && (gateSpecified || gateMaxUnitsSpecified))
        {
            stderr.WriteLine("Flags '--gate' and '--gate-max-units' are only valid for strategic replays, not tactical replays.");
            return 2;
        }

        if (isTactical && !SupportedTacticalLeagues.Contains(expected.LeagueId, StringComparer.Ordinal))
        {
            var unknownLeague = ReplayVerifyResult.HostClassMismatch(
                expected.LeagueId,
                string.Join("|", SupportedTacticalLeagues));
            WriteVerifyResult(stdout, stderr, format, expected, unknownLeague, $"Unsupported tactical LeagueId '{expected.LeagueId}'.");
            return 4;
        }

        if (isStrategic && !string.Equals(expected.LeagueId, AetheriaStrategicHost.DefaultLeagueId, StringComparison.Ordinal))
        {
            var unknownLeague = ReplayVerifyResult.HostClassMismatch(
                expected.LeagueId,
                AetheriaStrategicHost.DefaultLeagueId);
            WriteVerifyResult(stdout, stderr, format, expected, unknownLeague, $"Unsupported strategic LeagueId '{expected.LeagueId}'.");
            return 4;
        }

        string resolvedRoot = ResolveRootPath(root, stderr);
        if (resolvedRoot == null)
        {
            return 2;
        }

        if (!ResolveCodeRev(resolvedRoot, codeRevArg, stderr, out string codeRev))
        {
            return 2;
        }

        ReplayVerifyResult verifyResult;
        if (isTactical)
        {
            if (TryValidateTacticalEnvelopeRoster(expected, out ReplayVerifyResult preGuardFail))
            {
                WriteVerifyResult(stdout, stderr, format, expected, preGuardFail);
                return 6;
            }

            if (!ValhallaBotLoader.ValidateVerifyBotBindings(expected, botBindings, isTactical: true, stderr, out int bindingExitCode))
            {
                return bindingExitCode;
            }

            using AetheriaArenaAssets assets = AetheriaArenaAssets.Load(resolvedRoot);
            ITacticalLeague league = CreateTacticalLeagueFromEnvelope(expected);
            VerseConfig config = league.CreateVerseConfig(
                codeRev,
                assets.CatalogRev,
                actualHostClass,
                expected.CpuBudgetMs,
                expected.CpuPolicy);

            if (TryValidateEnvelopeConfigPreLoad(expected, config, out ReplayVerifyResult metaFail))
            {
                WriteVerifyResult(stdout, stderr, format, expected, metaFail);
                return 6;
            }

            using VerifyBotResolution<IEinherjarBrain> botRes = ValhallaBotLoader.LoadTacticalForVerify(
                expected,
                botBindings,
                stderr,
                out int botExitCode);
            if (botRes == null)
            {
                return botExitCode;
            }

            var fixture = new MatchFixture(
                0,
                expected.ScenarioId,
                expected.Seed,
                expected.VariantTag,
                expected.Roster.Sides.ToArray(),
                expected.SideBotIds.ToArray());

            using var host = new AetheriaTacticalHost(assets, league, config);
            verifyResult = ValhallaReplayVerifier.Verify(
                expected,
                host,
                fixture,
                botRes.SideBrains,
                botRes.SubmissionHashes);
        }
        else
        {
            if (TryValidateStrategicEnvelope(expected, out ReplayVerifyResult preGuardFail))
            {
                WriteVerifyResult(stdout, stderr, format, expected, preGuardFail);
                return 6;
            }

            if (!ValhallaBotLoader.ValidateVerifyBotBindings(expected, botBindings, isTactical: false, stderr, out int bindingExitCode))
            {
                return bindingExitCode;
            }

            string catalogRev = AetheriaStrategicHost.ComputeBootedCatalogSha256(resolvedRoot);
            string ontologyDigest = AetheriaStrategicHost.ComputeOntologyDigest(
                expected.Roster.SideCount,
                expected.ScenarioId,
                gateMode);

            var config = new VerseConfig(
                verseId: AetheriaStrategicHost.DefaultVerseId,
                revision: AetheriaStrategicHost.DefaultVerseRev,
                leagueId: AetheriaStrategicHost.DefaultLeagueId,
                codeRev: codeRev,
                catalogRev: catalogRev,
                hostClass: actualHostClass,
                roster: expected.Roster,
                maxSimSeconds: expected.MaxSimSeconds,
                fixedDt: expected.FixedDt,
                cpuBudgetMs: expected.CpuBudgetMs,
                cpuPolicy: expected.CpuPolicy,
                ontologyDigest: ontologyDigest);

            if (TryValidateEnvelopeConfigPreLoad(expected, config, out ReplayVerifyResult metaFail))
            {
                WriteVerifyResult(stdout, stderr, format, expected, metaFail);
                return 6;
            }

            var lazyQmConfig = new Lazy<QuartermasterConfig>(
                () => AetheriaStrategicHost.CreateCatalogQuartermasterConfig(resolvedRoot),
                System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

            using VerifyBotResolution<IStrategicBrain> botRes = ValhallaBotLoader.LoadStrategicForVerify(
                expected,
                botBindings,
                () => lazyQmConfig.Value,
                stderr,
                out int botExitCode);
            if (botRes == null)
            {
                return botExitCode;
            }

            var fixture = new MatchFixture(
                0,
                expected.ScenarioId,
                expected.Seed,
                expected.VariantTag,
                expected.Roster.Sides.ToArray(),
                expected.SideBotIds.ToArray());

            using var host = new AetheriaStrategicHost(resolvedRoot, config, gateConfig);
            verifyResult = ValhallaReplayVerifier.Verify(
                expected,
                host,
                fixture,
                botRes.SideBrains,
                botRes.SubmissionHashes);
        }

        WriteVerifyResult(stdout, stderr, format, expected, verifyResult);
        return verifyResult.Status switch
        {
            ReplayVerifyStatus.Match => 0,
            ReplayVerifyStatus.HostClassMismatch => 4,
            ReplayVerifyStatus.Diverged => 5,
            ReplayVerifyStatus.MetadataMismatch => 6,
            _ => 1
        };
    }

    private static int RunLeaderboard(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string storeDir = null;
        string verseId = null;
        string leagueId = null;
        string runId = null;
        string format = "markdown";

        for (int i = 0; i < args.Length; i++)
        {
            string flag = args[i];
            switch (flag)
            {
                case "--help":
                case "-h":
                    WriteUsage(stdout);
                    return 0;
                case "--store":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out storeDir)) return 2;
                    break;
                case "--verse":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out verseId)) return 2;
                    break;
                case "--league":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out leagueId)) return 2;
                    break;
                case "--run":
                    if (!TryReadNonWhitespaceValue(args, ref i, flag, stderr, out runId)) return 2;
                    break;
                case "--format":
                    if (!TryReadFormat(args, ref i, flag, new[] { "markdown", "json" }, stderr, out format)) return 2;
                    break;
                default:
                    stderr.WriteLine($"Unknown flag or unexpected argument '{flag}'.");
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(storeDir))
        {
            stderr.WriteLine("Missing required --store <dir> flag.");
            return 2;
        }
        if (string.IsNullOrWhiteSpace(verseId))
        {
            stderr.WriteLine("Missing required --verse <id> flag.");
            return 2;
        }
        if (string.IsNullOrWhiteSpace(leagueId))
        {
            stderr.WriteLine("Missing required --league <id> flag.");
            return 2;
        }

        if (!ValidateStoreDirectoryForOpen(storeDir, stderr))
        {
            return 2;
        }

        string fullStoreDir = Path.GetFullPath(storeDir);
        if (!Directory.Exists(fullStoreDir))
        {
            stderr.WriteLine($"Store directory does not exist: '{fullStoreDir}'.");
            return 7;
        }

        string manifestPath = Path.Combine(fullStoreDir, "valhalla.cc");
        if (!File.Exists(manifestPath))
        {
            if (runId != null)
            {
                stderr.WriteLine($"Run '{runId}' not found: store '{fullStoreDir}' contains no valhalla.cc.");
                return 7;
            }

            var emptyRoster = new LeagueRosterState(
                verseId,
                leagueId,
                Array.Empty<ChampionSlot>(),
                Array.Empty<BotCandidateSpec>(),
                Array.Empty<HypothesisRecord>());
            WriteLeaderboardOutput(stdout, format, emptyRoster, Array.Empty<BenchmarkRunMetadata>(), null, null);
            return 0;
        }

        using var store = new CultCacheValhallaStore(fullStoreDir, readOnly: true);
        LeagueRosterState roster = store.GetRoster(verseId, leagueId);
        IReadOnlyList<BenchmarkRunMetadata> summaries = store.ListRunSummaries(verseId, leagueId);

        string selectedRunId = null;
        BenchmarkRunResult selectedRun = null;

        if (runId != null)
        {
            selectedRun = store.GetRun(verseId, leagueId, runId, includeReplays: false);
            if (selectedRun == null)
            {
                stderr.WriteLine($"Run '{runId}' not found in ({verseId}, {leagueId}).");
                return 7;
            }
            selectedRunId = selectedRun.Metadata.RunId;
        }
        else if (summaries.Count > 0)
        {
            selectedRunId = summaries[summaries.Count - 1].RunId;
            selectedRun = store.GetRun(verseId, leagueId, selectedRunId, includeReplays: false);
        }

        WriteLeaderboardOutput(stdout, format, roster, summaries, selectedRunId, selectedRun);
        return 0;
    }

    private static bool TryValidateEnvelopeConfigPreLoad(
        ValhallaReplayEnvelope expected,
        VerseConfig config,
        out ReplayVerifyResult failResult)
    {
        if (expected.VerseRev != config.Revision)
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"VerseRev mismatch: expected {expected.VerseRev}, actual {config.Revision}.");
            return true;
        }
        if (!string.Equals(expected.CodeRev, config.CodeRev, StringComparison.Ordinal))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"CodeRev mismatch: expected '{expected.CodeRev}', actual '{config.CodeRev}'.");
            return true;
        }
        if (!string.Equals(expected.CatalogRev, config.CatalogRev, StringComparison.Ordinal))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"CatalogRev mismatch: expected '{expected.CatalogRev}', actual '{config.CatalogRev}'.");
            return true;
        }
        if (!string.Equals(expected.OntologyDigest, config.OntologyDigest, StringComparison.Ordinal))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"OntologyDigest mismatch: expected '{expected.OntologyDigest}', actual '{config.OntologyDigest}'.");
            return true;
        }
        if (!expected.Roster.Equals(config.Roster))
        {
            failResult = ReplayVerifyResult.MetadataMismatch("Roster mismatch.");
            return true;
        }
        if (!expected.FixedDt.Equals(config.FixedDt))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"FixedDt mismatch: expected {expected.FixedDt}, actual {config.FixedDt}.");
            return true;
        }
        if (!expected.MaxSimSeconds.Equals(config.MaxSimSeconds))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"MaxSimSeconds mismatch: expected {expected.MaxSimSeconds}, actual {config.MaxSimSeconds}.");
            return true;
        }
        failResult = default;
        return false;
    }

    private static bool TryValidateTacticalEnvelopeRoster(ValhallaReplayEnvelope expected, out ReplayVerifyResult failResult)
    {
        if (!double.IsFinite(expected.FixedDt) || expected.FixedDt <= 0.0)
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"Tactical replay requires finite FixedDt > 0, found {expected.FixedDt}.");
            return true;
        }
        if (!double.IsFinite(expected.MaxSimSeconds) || expected.MaxSimSeconds <= 0.0 ||
            !double.IsFinite(expected.MaxSimSeconds / expected.FixedDt))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"Tactical replay requires finite MaxSimSeconds > 0, found {expected.MaxSimSeconds}.");
            return true;
        }
        for (int i = 0; i < expected.Roster.SideCount; i++)
        {
            if (expected.Roster.Sides[i].UnitCount < 1)
            {
                failResult = ReplayVerifyResult.MetadataMismatch(
                    $"Tactical replay Sides[{i}] requires UnitCount >= 1, found {expected.Roster.Sides[i].UnitCount}.");
                return true;
            }
        }

        switch (expected.LeagueId)
        {
            case "duelist-1v1":
                if (expected.Roster.SideCount != 2)
                {
                    failResult = ReplayVerifyResult.MetadataMismatch(
                        $"Duelist replay requires SideCount == 2, found {expected.Roster.SideCount}.");
                    return true;
                }
                break;
            case "derelict-scramble":
                if (expected.Roster.SideCount < 2 || expected.Roster.SideCount > 6)
                {
                    failResult = ReplayVerifyResult.MetadataMismatch(
                        $"BattleRoyale replay requires SideCount in [2, 6], found {expected.Roster.SideCount}.");
                    return true;
                }
                break;
            case "escort-convoy":
                if (expected.Roster.SideCount != 2)
                {
                    failResult = ReplayVerifyResult.MetadataMismatch(
                        $"Escort replay requires SideCount == 2, found {expected.Roster.SideCount}.");
                    return true;
                }
                if (expected.Roster.Sides[0].UnitCount < 1 || expected.Roster.Sides[1].UnitCount < 1)
                {
                    failResult = ReplayVerifyResult.MetadataMismatch(
                        "Escort replay requires DefenderShipCount >= 1 and RaiderShipCount >= 1.");
                    return true;
                }
                break;
            case "facility-raid":
                if (expected.Roster.SideCount != 2)
                {
                    failResult = ReplayVerifyResult.MetadataMismatch(
                        $"Raid replay requires SideCount == 2, found {expected.Roster.SideCount}.");
                    return true;
                }
                if (expected.Roster.Sides[0].UnitCount < 1 || expected.Roster.Sides[1].UnitCount < 1)
                {
                    failResult = ReplayVerifyResult.MetadataMismatch(
                        "Raid replay requires AttackerShipCount >= 1 and DefenderShipCount >= 1.");
                    return true;
                }
                break;
        }

        failResult = default;
        return false;
    }

    private static bool TryValidateStrategicEnvelope(ValhallaReplayEnvelope expected, out ReplayVerifyResult failResult)
    {
        if (!expected.FixedDt.Equals(AetheriaStrategicHost.DefaultFixedDt))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"Strategic replay requires FixedDt == {AetheriaStrategicHost.DefaultFixedDt}, found {expected.FixedDt}.");
            return true;
        }
        if (!IsSupportedStrategicScenario(expected.ScenarioId))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"Strategic replay ScenarioId '{expected.ScenarioId}' is unsupported (expected one of: {string.Join(", ", SupportedStrategicScenarios)}).");
            return true;
        }
        if (!expected.Roster.IsSymmetric ||
            expected.Roster.Sides[0].UnitCount != 1 ||
            !string.Equals(expected.Roster.Sides[0].RoleId, "contender", StringComparison.Ordinal))
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                "Strategic replay requires symmetric roster of 1 'contender' unit per side.");
            return true;
        }
        int maxSides = GetStrategicMaxSides(expected.ScenarioId);
        if (expected.Roster.SideCount < 1 || expected.Roster.SideCount > maxSides)
        {
            failResult = ReplayVerifyResult.MetadataMismatch(
                $"Strategic replay SideCount ({expected.Roster.SideCount}) must be in [1, {maxSides}] for scenario '{expected.ScenarioId}'.");
            return true;
        }

        failResult = default;
        return false;
    }

    private static int CountCastFactions(GalaxyCast cast)
    {
        int count = 0;
        if (!string.IsNullOrEmpty(cast.ProtagonistFaction)) count++;
        if (!string.IsNullOrEmpty(cast.AntagonistFaction)) count++;
        if (!string.IsNullOrEmpty(cast.BufferFaction)) count++;
        if (cast.NeutralFactions != null) count += cast.NeutralFactions.Length;
        if (!string.IsNullOrEmpty(cast.QuestFaction)) count++;
        return count;
    }

    internal static int GetStrategicMaxSides(string scenarioId)
    {
        if (string.Equals(scenarioId, "main-galaxy", StringComparison.Ordinal))
        {
            return 6;
        }
        if (string.Equals(scenarioId, StrategicScenarioId, StringComparison.Ordinal) ||
            string.Equals(scenarioId, "profits-rising", StringComparison.Ordinal))
        {
            return CountCastFactions(DemoTerminus.Cast);
        }
        return 0;
    }

    private static ITacticalLeague CreateTacticalLeague(string leagueId, int? sides, double? maxSimSeconds, string loadoutName = null)
    {
        switch (leagueId)
        {
            case "duelist-1v1":
                return new DuelistLeague(new DuelistOptions
                {
                    MaxSimSeconds = maxSimSeconds ?? new DuelistOptions().MaxSimSeconds,
                    LoadoutName = loadoutName,
                });
            case "derelict-scramble":
                return new BattleRoyaleLeague(new BattleRoyaleOptions
                {
                    SideCount = sides ?? 4,
                    MaxSimSeconds = maxSimSeconds ?? new BattleRoyaleOptions().MaxSimSeconds,
                    LoadoutName = loadoutName,
                });
            case "escort-convoy":
                return new EscortLeague(new EscortOptions
                {
                    MaxSimSeconds = maxSimSeconds ?? new EscortOptions().MaxSimSeconds,
                    LoadoutName = loadoutName,
                });
            case "facility-raid":
                return new RaidLeague(new RaidOptions
                {
                    MaxSimSeconds = maxSimSeconds ?? new RaidOptions().MaxSimSeconds,
                    LoadoutName = loadoutName,
                });
            default:
                throw new InvalidOperationException($"Unsupported league '{leagueId}'.");
        }
    }

    private static string DecodeLoadoutFromVariantTag(string variantTag)
    {
        const string prefix = "loadout:";
        if (!string.IsNullOrEmpty(variantTag) && variantTag.StartsWith(prefix, StringComparison.Ordinal))
        {
            string name = variantTag.Substring(prefix.Length);
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        return null;
    }

    private static ITacticalLeague CreateTacticalLeagueFromEnvelope(ValhallaReplayEnvelope expected)
    {
        string loadoutName = DecodeLoadoutFromVariantTag(expected.VariantTag);
        switch (expected.LeagueId)
        {
            case "duelist-1v1":
                return new DuelistLeague(new DuelistOptions
                {
                    MaxSimSeconds = expected.MaxSimSeconds,
                    FixedDt = expected.FixedDt,
                    LoadoutName = loadoutName,
                });
            case "derelict-scramble":
                return new BattleRoyaleLeague(new BattleRoyaleOptions
                {
                    SideCount = expected.Roster.SideCount,
                    MaxSimSeconds = expected.MaxSimSeconds,
                    FixedDt = expected.FixedDt,
                    LoadoutName = loadoutName,
                });
            case "escort-convoy":
                return new EscortLeague(new EscortOptions
                {
                    DefenderShipCount = expected.Roster.Sides[0].UnitCount,
                    RaiderShipCount = expected.Roster.Sides[1].UnitCount,
                    MaxSimSeconds = expected.MaxSimSeconds,
                    FixedDt = expected.FixedDt,
                    LoadoutName = loadoutName,
                });
            case "facility-raid":
                return new RaidLeague(new RaidOptions
                {
                    AttackerShipCount = expected.Roster.Sides[0].UnitCount,
                    DefenderShipCount = expected.Roster.Sides[1].UnitCount,
                    MaxSimSeconds = expected.MaxSimSeconds,
                    FixedDt = expected.FixedDt,
                    LoadoutName = loadoutName,
                });
            default:
                throw new InvalidOperationException($"Unsupported league '{expected.LeagueId}'.");
        }
    }

    private static int PersistAndEmitRunResult(
        BenchmarkRunResult result,
        string storeDir,
        string replayDir,
        string format,
        string jsonOut,
        string ndjsonOut,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (!ValidateOutputPaths(replayDir, jsonOut, ndjsonOut, stderr))
        {
            return 2;
        }

        if (storeDir != null)
        {
            string fullStoreDir = Path.GetFullPath(storeDir);
            if (!ValidateStoreDirectoryForOpen(fullStoreDir, stderr))
            {
                return 2;
            }

            using var store = new CultCacheValhallaStore(fullStoreDir, readOnly: false);
            if (store.GetRun(result.Metadata.VerseId, result.Metadata.LeagueId, result.Metadata.RunId, includeReplays: false) != null)
            {
                stderr.WriteLine($"Duplicate RunId '{result.Metadata.RunId}' in ({result.Metadata.VerseId}, {result.Metadata.LeagueId}).");
                return 7;
            }

            try
            {
                store.SaveRun(result);
            }
            catch (InvalidOperationException ex) when (
                ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase))
            {
                stderr.WriteLine($"Duplicate RunId '{result.Metadata.RunId}': {ex.Message}");
                return 7;
            }
        }

        if (replayDir != null)
        {
            WriteReplaysAtomically(result, replayDir);
        }

        if (jsonOut != null)
        {
            string fullJsonOut = Path.GetFullPath(jsonOut);
            EnsureParentDirectory(fullJsonOut);
            BenchmarkReportWriter.WriteJson(result, fullJsonOut);
        }

        if (ndjsonOut != null)
        {
            string fullNdjsonOut = Path.GetFullPath(ndjsonOut);
            EnsureParentDirectory(fullNdjsonOut);
            BenchmarkReportWriter.WriteTelemetryNdjson(result, fullNdjsonOut);
        }

        switch (format)
        {
            case "json":
                stdout.WriteLine(BenchmarkReportWriter.FormatJson(result));
                break;
            case "ndjson":
                stdout.Write(BenchmarkReportWriter.FormatTelemetryNdjson(result));
                break;
            default:
                stdout.Write(BenchmarkReportWriter.FormatMarkdown(result));
                break;
        }

        for (int i = 0; i < result.Warnings.Count; i++)
        {
            stderr.WriteLine($"warning: {result.Warnings[i]}");
        }

        return 0;
    }

    private static void WriteReplaysAtomically(BenchmarkRunResult result, string replayDir)
    {
        string fullReplayDir = Path.GetFullPath(replayDir);
        Directory.CreateDirectory(fullReplayDir);

        for (int i = 0; i < result.Fixtures.Count; i++)
        {
            MatchFixtureResult fx = result.Fixtures[i];
            if (fx.Replay == null)
            {
                continue;
            }

            string targetName = string.Format(
                CultureInfo.InvariantCulture,
                "fixture-{0:D4}-seed-{1}.vhlr",
                fx.Fixture.FixtureIndex,
                fx.Fixture.Seed);
            string targetPath = Path.Combine(fullReplayDir, targetName);
            string tempPath = Path.Combine(fullReplayDir, $".tmp-{fx.Fixture.FixtureIndex:D4}-{Guid.NewGuid():N}.vhlr");

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fx.Replay.Write(fs);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (IOException)
                {
                }
                throw;
            }
        }
    }

    private static void WriteVerifyResult(
        TextWriter stdout,
        TextWriter stderr,
        string format,
        ValhallaReplayEnvelope expected,
        ReplayVerifyResult verifyResult,
        string overrideReason = null)
    {
        string reason = overrideReason ?? verifyResult.MismatchReason;
        if (string.Equals(format, "json", StringComparison.Ordinal))
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("status", verifyResult.Status.ToString());
                writer.WriteBoolean("isMatch", verifyResult.IsMatch);
                writer.WriteString("verseId", expected.VerseId);
                writer.WriteString("leagueId", expected.LeagueId);
                writer.WriteString("scenarioId", expected.ScenarioId);
                writer.WriteNumber("seed", expected.Seed);
                writer.WriteNumber("tickCount", expected.TickCount);
                writer.WriteString("finalDigestHex", $"0x{expected.FinalDigest:x16}");
                writer.WriteNumber("firstDivergentTick", verifyResult.FirstDivergentTick);
                writer.WriteNumber("expectedDigest", verifyResult.ExpectedDigest);
                writer.WriteString("expectedDigestHex", $"0x{verifyResult.ExpectedDigest:x16}");
                writer.WriteNumber("actualDigest", verifyResult.ActualDigest);
                writer.WriteString("actualDigestHex", $"0x{verifyResult.ActualDigest:x16}");
                if (verifyResult.ExpectedHostClass != null)
                {
                    writer.WriteString("expectedHostClass", verifyResult.ExpectedHostClass);
                }
                else
                {
                    writer.WriteNull("expectedHostClass");
                }
                if (verifyResult.ActualHostClass != null)
                {
                    writer.WriteString("actualHostClass", verifyResult.ActualHostClass);
                }
                else
                {
                    writer.WriteNull("actualHostClass");
                }
                if (reason != null)
                {
                    writer.WriteString("reason", reason);
                }
                else
                {
                    writer.WriteNull("reason");
                }
                writer.WriteEndObject();
            }
            stdout.WriteLine(Utf8NoBom.GetString(ms.ToArray()));
        }
        else
        {
            stdout.WriteLine($"status: {verifyResult.Status}");
            stdout.WriteLine($"verse: {expected.VerseId} | league: {expected.LeagueId} | scenario: {expected.ScenarioId} | seed: {expected.Seed}");
            stdout.WriteLine($"ticks: {expected.TickCount} | finalDigest: 0x{expected.FinalDigest:x16}");
            if (!verifyResult.IsMatch)
            {
                if (verifyResult.Status == ReplayVerifyStatus.Diverged)
                {
                    stdout.WriteLine(
                        $"diverged: tick={verifyResult.FirstDivergentTick} expected=0x{verifyResult.ExpectedDigest:x16} actual=0x{verifyResult.ActualDigest:x16}");
                }
                if (!string.IsNullOrEmpty(reason))
                {
                    stdout.WriteLine($"reason: {reason}");
                }
            }
        }

        if (!verifyResult.IsMatch && !string.IsNullOrEmpty(reason))
        {
            stderr.WriteLine(reason);
        }
    }

    private static void WriteLeaderboardOutput(
        TextWriter stdout,
        string format,
        LeagueRosterState roster,
        IReadOnlyList<BenchmarkRunMetadata> summaries,
        string selectedRunId,
        BenchmarkRunResult selectedRun)
    {
        if (string.Equals(format, "json", StringComparison.Ordinal))
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("verseId", roster.VerseId);
                writer.WriteString("leagueId", roster.LeagueId);
                if (selectedRunId != null)
                {
                    writer.WriteString("selectedRunId", selectedRunId);
                }
                else
                {
                    writer.WriteNull("selectedRunId");
                }

                writer.WritePropertyName("champions");
                writer.WriteStartArray();
                for (int i = 0; i < roster.Champions.Count; i++)
                {
                    ChampionSlot c = roster.Champions[i];
                    writer.WriteStartObject();
                    writer.WriteString("slotKey", c.SlotKey);
                    writer.WriteString("botId", c.BotId);
                    writer.WriteString("architectureId", c.ArchitectureId);
                    writer.WriteString("strategyId", c.StrategyId);
                    writer.WriteString("evalRunId", c.EvalRunId);
                    writer.WriteString("sourceSha256", c.SourceSha256);
                    WriteFiniteNumber(writer, "conservativeScore", c.ConservativeScore);
                    WriteFiniteNumber(writer, "elo", c.Elo);
                    WriteFiniteNumber(writer, "mu", c.Mu);
                    WriteFiniteNumber(writer, "sigma", c.Sigma);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WritePropertyName("candidates");
                writer.WriteStartArray();
                for (int i = 0; i < roster.Candidates.Count; i++)
                {
                    BotCandidateSpec cand = roster.Candidates[i];
                    writer.WriteStartObject();
                    writer.WriteString("botId", cand.BotId);
                    writer.WriteString("architectureId", cand.ArchitectureId);
                    writer.WriteString("strategyId", cand.StrategyId);
                    writer.WriteString("sourceKind", cand.SourceKind.ToString());
                    writer.WriteString("sourceSha256", cand.SourceSha256);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WritePropertyName("runs");
                writer.WriteStartArray();
                for (int i = 0; i < summaries.Count; i++)
                {
                    BenchmarkRunMetadata m = summaries[i];
                    writer.WriteStartObject();
                    writer.WriteString("runId", m.RunId);
                    writer.WriteString("timestampUtc", m.TimestampUtc.ToString("O", CultureInfo.InvariantCulture));
                    writer.WriteString("track", m.Track.ToString());
                    writer.WriteString("codeRev", m.CodeRev);
                    writer.WriteString("catalogRev", m.CatalogRev);
                    writer.WriteNumber("fixtureCount", m.FixtureCount);
                    writer.WriteNumber("seedCount", m.SeedCount);
                    writer.WriteNumber("mirrors", m.Mirrors);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                writer.WritePropertyName("selectedRun");
                if (selectedRun != null)
                {
                    string runJson = BenchmarkReportWriter.FormatJson(selectedRun);
                    using JsonDocument doc = JsonDocument.Parse(runJson);
                    doc.RootElement.WriteTo(writer);
                }
                else
                {
                    writer.WriteNullValue();
                }

                writer.WriteEndObject();
            }
            stdout.WriteLine(Utf8NoBom.GetString(ms.ToArray()));
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# Valhalla Leaderboard: {roster.VerseId} / {roster.LeagueId}");
        sb.AppendLine();
        sb.AppendLine($"- **Champions**: {roster.Champions.Count} | **Candidates**: {roster.Candidates.Count} | **Runs**: {summaries.Count} | **SelectedRun**: `{selectedRunId ?? "(none)"}`");
        if (roster.Champions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Champions");
            sb.AppendLine("| SlotKey | BotId | Conservative | Elo | EvalRunId |");
            sb.AppendLine("| --- | --- | ---: | ---: | --- |");
            for (int i = 0; i < roster.Champions.Count; i++)
            {
                ChampionSlot c = roster.Champions[i];
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2:F3} | {3:F1} | {4} |",
                    c.SlotKey,
                    c.BotId,
                    c.ConservativeScore,
                    c.Elo,
                    c.EvalRunId));
            }
        }
        if (selectedRun != null)
        {
            sb.AppendLine();
            sb.Append(BenchmarkReportWriter.FormatMarkdown(selectedRun));
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("_No recorded runs found._");
        }
        stdout.Write(sb.ToString());
    }

    private static void WriteFiniteNumber(Utf8JsonWriter writer, string propertyName, double value)
    {
        if (double.IsFinite(value))
        {
            writer.WriteNumber(propertyName, value);
        }
        else
        {
            writer.WriteNull(propertyName);
        }
    }

    private static bool ValidateStoreDirectoryForOpen(string storeDir, TextWriter stderr)
    {
        string fullDir = Path.GetFullPath(storeDir);
        if (File.Exists(fullDir))
        {
            stderr.WriteLine($"Store path '{fullDir}' is an existing file, not a directory.");
            return false;
        }

        for (int i = 0; i < ForbiddenStoreMarkers.Length; i++)
        {
            string markerPath = Path.Combine(fullDir, ForbiddenStoreMarkers[i]);
            if (File.Exists(markerPath) || Directory.Exists(markerPath))
            {
                stderr.WriteLine($"Refusing to open Valhalla store in '{fullDir}': forbidden marker '{ForbiddenStoreMarkers[i]}' is present.");
                return false;
            }
        }

        return true;
    }

    private static bool IsDuplicateRunId(
        string storeDir,
        string verseId,
        string leagueId,
        string runId,
        TextWriter stderr,
        out bool markerOrFileFailure)
    {
        markerOrFileFailure = false;
        string fullStoreDir = Path.GetFullPath(storeDir);
        if (!ValidateStoreDirectoryForOpen(fullStoreDir, stderr))
        {
            markerOrFileFailure = true;
            return true;
        }

        if (!Directory.Exists(fullStoreDir) || !File.Exists(Path.Combine(fullStoreDir, "valhalla.cc")))
        {
            return false;
        }

        using var store = new CultCacheValhallaStore(fullStoreDir, readOnly: true);
        if (store.GetRun(verseId, leagueId, runId, includeReplays: false) != null)
        {
            stderr.WriteLine($"RunId '{runId}' already exists in ({verseId}, {leagueId}).");
            return true;
        }

        return false;
    }

    private static bool TryBuildGateConfig(
        string gateArg,
        long? gateMaxUnits,
        TextWriter stderr,
        out AetheriaGateConfig gateConfig,
        out string gateMode)
    {
        if (string.Equals(gateArg, "open", StringComparison.Ordinal))
        {
            if (!gateMaxUnits.HasValue || gateMaxUnits.Value <= 0L)
            {
                stderr.WriteLine("--gate open requires --gate-max-units <N> with N > 0.");
                gateConfig = null;
                gateMode = null;
                return false;
            }
            gateConfig = new AetheriaGateConfig(enabled: true, maxUnitsPerTick: gateMaxUnits.Value);
            gateMode = $"open:{gateMaxUnits.Value.ToString(CultureInfo.InvariantCulture)}";
            return true;
        }

        if (gateMaxUnits.HasValue)
        {
            stderr.WriteLine("--gate-max-units cannot be specified when --gate is closed.");
            gateConfig = null;
            gateMode = null;
            return false;
        }

        gateConfig = AetheriaGateConfig.Closed;
        gateMode = "closed";
        return true;
    }

    private static string ResolveRootPath(string root, TextWriter stderr)
    {
        if (root != null)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                stderr.WriteLine("Repository root cannot be whitespace.");
                return null;
            }
            return Path.GetFullPath(root);
        }

        try
        {
            return AetherDb.FindRoot();
        }
        catch (DirectoryNotFoundException ex)
        {
            stderr.WriteLine(ex.Message);
            return null;
        }
    }

    private static bool ResolveCodeRev(string root, string explicitCodeRev, TextWriter stderr, out string codeRev)
    {
        if (explicitCodeRev != null)
        {
            if (string.IsNullOrWhiteSpace(explicitCodeRev))
            {
                stderr.WriteLine("--code-rev cannot be empty or whitespace.");
                codeRev = null;
                return false;
            }
            codeRev = explicitCodeRev;
            return true;
        }

        if (!TryRunGit(root, new[] { "-C", root, "rev-parse", "HEAD" }, out string headSha, out string headErr))
        {
            stderr.WriteLine($"Failed to resolve git HEAD in '{root}' (pass --code-rev explicitly): {headErr}");
            codeRev = null;
            return false;
        }

        string trimmedHead = headSha.Trim();
        if (string.IsNullOrWhiteSpace(trimmedHead))
        {
            stderr.WriteLine($"git rev-parse HEAD returned empty output in '{root}'.");
            codeRev = null;
            return false;
        }

        if (!TryRunGit(root, new[] { "-C", root, "status", "--porcelain", "--untracked-files=normal" }, out string statusOut, out string statusErr))
        {
            stderr.WriteLine($"Failed to read git status in '{root}' (pass --code-rev explicitly): {statusErr}");
            codeRev = null;
            return false;
        }

        codeRev = string.IsNullOrWhiteSpace(statusOut) ? trimmedHead : trimmedHead + "-dirty";
        return true;
    }

    private static bool TryRunGit(string workingDir, string[] gitArgs, out string stdout, out string error)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = Directory.Exists(workingDir) ? workingDir : Environment.CurrentDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            for (int i = 0; i < gitArgs.Length; i++)
            {
                psi.ArgumentList.Add(gitArgs[i]);
            }

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                stdout = string.Empty;
                error = "git process failed to start.";
                return false;
            }

            stdout = proc.StandardOutput.ReadToEnd();
            string errText = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                error = string.IsNullOrWhiteSpace(errText) ? $"exit code {proc.ExitCode}" : errText.Trim();
                return false;
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception || ex is IOException || ex is InvalidOperationException)
        {
            stdout = string.Empty;
            error = ex.Message;
            return false;
        }
    }

    private static ScenarioSeedSpec[] BuildSeeds(string scenarioId, int seedStart, int count, string variantTag = null)
    {
        var seeds = new ScenarioSeedSpec[count];
        string tag = variantTag ?? string.Empty;
        for (int i = 0; i < count; i++)
        {
            seeds[i] = new ScenarioSeedSpec(scenarioId, unchecked(seedStart + i), tag);
        }
        return seeds;
    }

    private static string BuildDefaultRunId(string verseKind, string leagueId, DateTimeOffset timestampUtc)
    {
        string stamp = timestampUtc.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        return $"{verseKind}-{leagueId}-{stamp}-{suffix}";
    }

    private static bool ValidateOutputPaths(string replayDir, string jsonOut, string ndjsonOut, TextWriter stderr)
    {
        if (replayDir != null)
        {
            try
            {
                string fullReplayDir = Path.GetFullPath(replayDir);
                if (File.Exists(fullReplayDir))
                {
                    stderr.WriteLine($"Replay directory path '{fullReplayDir}' is an existing file, not a directory.");
                    return false;
                }
                Directory.CreateDirectory(fullReplayDir);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                stderr.WriteLine($"Invalid --replay-dir '{replayDir}': {ex.Message}");
                return false;
            }
        }

        return ValidateOutputFilePath(jsonOut, "--json-out", stderr) &&
               ValidateOutputFilePath(ndjsonOut, "--ndjson-out", stderr);
    }

    private static bool ValidateOutputFilePath(string rawPath, string flagName, TextWriter stderr)
    {
        if (rawPath == null)
        {
            return true;
        }

        try
        {
            string fullPath = Path.GetFullPath(rawPath);
            if (Directory.Exists(fullPath))
            {
                stderr.WriteLine($"Path for {flagName} '{fullPath}' is an existing directory.");
                return false;
            }
            EnsureParentDirectory(fullPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
        {
            stderr.WriteLine($"Invalid {flagName} path '{rawPath}': {ex.Message}");
            return false;
        }
    }

    private static void EnsureParentDirectory(string filePath)
    {
        string parent = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }
    }

    private static bool TryReadValue(string[] args, ref int index, string flag, TextWriter stderr, out string value)
    {
        if (index + 1 >= args.Length)
        {
            stderr.WriteLine($"Missing value for flag '{flag}'.");
            value = null;
            return false;
        }
        value = args[++index];
        return true;
    }

    private static bool TryReadNonWhitespaceValue(string[] args, ref int index, string flag, TextWriter stderr, out string value)
    {
        if (!TryReadValue(args, ref index, flag, stderr, out value))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(value))
        {
            stderr.WriteLine($"Value for flag '{flag}' cannot be empty or whitespace.");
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
            stderr.WriteLine($"Invalid integer value for flag '{flag}'.");
            value = 0;
            return false;
        }
        return true;
    }

    private static bool TryReadPositiveInt(string[] args, ref int index, string flag, TextWriter stderr, out int value)
    {
        if (!TryReadInt(args, ref index, flag, stderr, out value) || value <= 0)
        {
            stderr.WriteLine($"Flag '{flag}' must be a positive integer (> 0).");
            value = 0;
            return false;
        }
        return true;
    }

    private static bool TryReadLong(string[] args, ref int index, string flag, TextWriter stderr, out long value)
    {
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out string raw) ||
            !long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            stderr.WriteLine($"Invalid integer value for flag '{flag}'.");
            value = 0L;
            return false;
        }
        return true;
    }

    private static bool TryReadPositiveLong(string[] args, ref int index, string flag, TextWriter stderr, out long value)
    {
        if (!TryReadLong(args, ref index, flag, stderr, out value) || value <= 0L)
        {
            stderr.WriteLine($"Flag '{flag}' must be a positive integer (> 0).");
            value = 0L;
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
            stderr.WriteLine($"Flag '{flag}' must be a finite number > 0.");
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
            stderr.WriteLine($"Flag '{flag}' must be a finite number >= 0.");
            value = 0.0;
            return false;
        }
        return true;
    }

    private static bool TryReadEnum<TEnum>(string[] args, ref int index, string flag, TextWriter stderr, out TEnum value)
        where TEnum : struct, Enum
    {
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out string raw) ||
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
            !Enum.TryParse(raw, ignoreCase: false, out value) ||
            !Enum.IsDefined(typeof(TEnum), value))
        {
            stderr.WriteLine($"Invalid value for flag '{flag}'. Expected one of: {string.Join(", ", Enum.GetNames(typeof(TEnum)))}.");
            value = default;
            return false;
        }
        return true;
    }

    private static bool TryReadFormat(
        string[] args,
        ref int index,
        string flag,
        IReadOnlyList<string> allowed,
        TextWriter stderr,
        out string value)
    {
        if (!TryReadNonWhitespaceValue(args, ref index, flag, stderr, out value))
        {
            return false;
        }
        for (int i = 0; i < allowed.Count; i++)
        {
            if (string.Equals(value, allowed[i], StringComparison.Ordinal))
            {
                return true;
            }
        }
        stderr.WriteLine($"Invalid value '{value}' for flag '{flag}'. Expected: {string.Join("|", allowed)}.");
        value = null;
        return false;
    }
}
