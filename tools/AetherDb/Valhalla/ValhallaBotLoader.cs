using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using GameCult.Einherjar.Policy;
using GameCult.Njordr;
using GameCult.Valhalla;
using GameCult.Valhalla.Host;
using GameCult.Valhalla.Host.Einherjar;

public sealed class LoadedBotSet<TBrain> : IDisposable
{
    private readonly List<string> _botIds;
    private readonly Dictionary<string, BotEntryMeta> _metadata;
    private readonly Dictionary<string, Func<TBrain>> _factories;
    private readonly List<IsolatedSubmissionHandle> _handles;
    private bool _disposed;

    internal LoadedBotSet(
        List<string> botIds,
        Dictionary<string, BotEntryMeta> metadata,
        Dictionary<string, Func<TBrain>> factories,
        List<IsolatedSubmissionHandle> handles)
    {
        _botIds = botIds;
        _metadata = metadata;
        _factories = factories;
        _handles = handles;
    }

    public IReadOnlyList<string> BotIds => _botIds;
    public IReadOnlyDictionary<string, BotEntryMeta> Metadata => _metadata;
    public IReadOnlyList<IsolatedSubmissionHandle> Handles => _handles;

    public TBrain GetBrain(string botId)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(LoadedBotSet<TBrain>));
        }
        if (!_factories.TryGetValue(botId, out Func<TBrain> factory))
        {
            throw new KeyNotFoundException($"Unknown botId '{botId}'.");
        }
        return factory();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ValhallaBotLoader.UnloadHandles(_handles);
    }
}

public sealed class VerifyBotResolution<TBrain> : IDisposable
{
    private readonly List<IsolatedSubmissionHandle> _handles;
    private bool _disposed;

    internal VerifyBotResolution(
        TBrain[] sideBrains,
        string[] submissionHashes,
        List<IsolatedSubmissionHandle> handles)
    {
        SideBrains = sideBrains;
        SubmissionHashes = submissionHashes;
        _handles = handles;
    }

    public TBrain[] SideBrains { get; }
    public string[] SubmissionHashes { get; }
    public IReadOnlyList<IsolatedSubmissionHandle> Handles => _handles;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        ValhallaBotLoader.UnloadHandles(_handles);
    }
}

public static class ValhallaBotLoader
{
    private static readonly UTF8Encoding StrictUtf8NoBom =
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly string[] TacticalForbiddenTypes =
    {
        "GameCult.Einherjar.EinherjarRegistry",
        "GameCult.Einherjar.EinherjarBrains",
        "GameCult.Einherjar.EinherjarBrainDescriptor",
        "GameCult.Einherjar.SmartObjectOntologyBuilder",
        "AetheriaTacticalHost",
        "AetheriaStrategicHost",
        "AetheriaNjordrWorld"
    };

    private static readonly string[] TacticalForbiddenTypePrefixes =
    {
        "GameCult.Einherjar.BuiltinBrains.",
        "GameCult.Einherjar.Policy."
    };

    private static readonly string[] StrategicForbiddenTypes =
    {
        "GameCult.Njordr.NjordrLedger",
        "GameCult.Njordr.LocalAuthorityGate",
        "GameCult.Njordr.IAuthorityGate",
        "GameCult.Njordr.NjordrTickDriver",
        "GameCult.Njordr.INjordrWorld",
        "GameCult.Njordr.WorldTickResult",
        "GameCult.Njordr.NjordrTickResult",
        "GameCult.Njordr.OrderAdmitter",
        "GameCult.Njordr.AuthorityTickResult",
        "GameCult.Njordr.OfficeRegistration",
        "GameCult.Njordr.OwnershipTransferApplied",
        "GameCult.Njordr.CommitmentTransitionApplied",
        "GameCult.Njordr.DeniedOrder",
        "GameCult.Njordr.StrategicOrder",
        "GameCult.Njordr.LedgerCommit",
        "GameCult.Njordr.LedgerCommitResult",
        "GameCult.Njordr.LedgerOpReceipt",
        "GameCult.Njordr.LedgerOp",
        "GameCult.Njordr.EscrowHold",
        "GameCult.Njordr.OpenInstrumentState",
        "GameCult.Njordr.IssueStockOp",
        "GameCult.Njordr.ConsumeStockOp",
        "GameCult.Njordr.TransferStockOp",
        "GameCult.Njordr.IssueFundsOp",
        "GameCult.Njordr.SinkFundsOp",
        "GameCult.Njordr.TransferFundsOp",
        "GameCult.Njordr.ConfigureMarketBandOp",
        "GameCult.Njordr.SetPriceBandOp",
        "GameCult.Njordr.SettleBandTradeOp",
        "GameCult.Njordr.LockEscrowOp",
        "GameCult.Njordr.SettleEscrowOp",
        "GameCult.Njordr.MintInstrumentOp",
        "GameCult.Njordr.TransferInstrumentBearerOp",
        "GameCult.Njordr.SettleInstrumentOp",
        "GameCult.Njordr.RetireLostInstrumentOp",
        "GameCult.Njordr.PassiveBaselineBrain",
        "GameCult.Njordr.QuartermasterBrain",
        "GameCult.Njordr.OpportunistBrain",
        "AetheriaNjordrWorld",
        "AetheriaStrategicHost",
        "AetheriaTacticalHost"
    };

    private sealed class ValhallaBotInstantiationException : Exception
    {
        public ValhallaBotInstantiationException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed class ResolvedSubmission<TBrain>
    {
        public string BotId { get; }
        public BotEntryMeta Meta { get; }
        public Func<TBrain> Factory { get; }

        public ResolvedSubmission(string botId, BotEntryMeta meta, Func<TBrain> factory)
        {
            BotId = botId;
            Meta = meta;
            Factory = factory;
        }
    }

    private delegate ResolvedSubmission<TBrain> SpecLoader<TBrain>(
        string spec,
        List<IsolatedSubmissionHandle> handles,
        TextWriter stderr,
        out int exitCode);

    private delegate bool BuiltInResolver<TBrain>(
        string botId,
        out string sourceSha256,
        out Func<TBrain> factory);

    public static ValhallaAuditPolicy CreateTacticalDllPolicy()
    {
        var bindings = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase)
        {
            ["GameCult.Einherjar"] = typeof(IEinherjarBrain).Assembly
        };

        return new ValhallaAuditPolicy(
            extraAllowedNamespaces: new[] { "GameCult.Einherjar" },
            extraForbiddenTypes: TacticalForbiddenTypes,
            extraForbiddenTypePrefixes: TacticalForbiddenTypePrefixes,
            hostAssemblyBindings: bindings);
    }

    public static ValhallaAuditPolicy CreateStrategicDllPolicy()
    {
        var bindings = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase)
        {
            ["GameCult.Njordr"] = typeof(IStrategicBrain).Assembly
        };

        return new ValhallaAuditPolicy(
            extraAllowedAssemblies: new[] { "System.ObjectModel" },
            extraAllowedNamespaces: new[] { "GameCult.Njordr", "System.Collections.ObjectModel" },
            extraForbiddenTypes: StrategicForbiddenTypes,
            hostAssemblyBindings: bindings);
    }

    public static LoadedBotSet<IEinherjarBrain> LoadTacticalForRun(
        IReadOnlyList<string> specs,
        TextWriter stderr,
        out int errorExitCode)
    {
        return LoadForRun<IEinherjarBrain>(specs, LoadTacticalSpec, stderr, out errorExitCode);
    }

    public static LoadedBotSet<IStrategicBrain> LoadStrategicForRun(
        IReadOnlyList<string> specs,
        Func<QuartermasterConfig> quartermasterConfigFactory,
        TextWriter stderr,
        out int errorExitCode)
    {
        if (quartermasterConfigFactory == null)
        {
            throw new ArgumentNullException(nameof(quartermasterConfigFactory));
        }

        return LoadForRun<IStrategicBrain>(
            specs,
            (string spec, List<IsolatedSubmissionHandle> handles, TextWriter err, out int code) =>
                LoadStrategicSpec(spec, quartermasterConfigFactory, handles, err, out code),
            stderr,
            out errorExitCode);
    }

    public static VerifyBotResolution<IEinherjarBrain> LoadTacticalForVerify(
        ValhallaReplayEnvelope expected,
        IReadOnlyDictionary<string, string> botBindings,
        TextWriter stderr,
        out int errorExitCode)
    {
        return LoadForVerify<IEinherjarBrain>(
            expected,
            botBindings,
            TryResolveTacticalBuiltIn,
            LoadTacticalExternalSpec,
            stderr,
            out errorExitCode);
    }

    public static VerifyBotResolution<IStrategicBrain> LoadStrategicForVerify(
        ValhallaReplayEnvelope expected,
        IReadOnlyDictionary<string, string> botBindings,
        Func<QuartermasterConfig> quartermasterConfigFactory,
        TextWriter stderr,
        out int errorExitCode)
    {
        if (quartermasterConfigFactory == null)
        {
            throw new ArgumentNullException(nameof(quartermasterConfigFactory));
        }

        return LoadForVerify<IStrategicBrain>(
            expected,
            botBindings,
            (string botId, out string sha, out Func<IStrategicBrain> factory) =>
                TryResolveStrategicBuiltIn(botId, quartermasterConfigFactory, out sha, out factory),
            LoadStrategicExternalSpec,
            stderr,
            out errorExitCode);
    }

    internal static void UnloadHandles(IReadOnlyList<IsolatedSubmissionHandle> handles)
    {
        for (int i = 0; i < handles.Count; i++)
        {
            try
            {
                handles[i].Unload();
            }
            catch
            {
                // Best-effort unload across all remaining handles.
            }
        }
    }

    private static LoadedBotSet<TBrain> LoadForRun<TBrain>(
        IReadOnlyList<string> specs,
        SpecLoader<TBrain> loader,
        TextWriter stderr,
        out int errorExitCode)
    {
        errorExitCode = 0;
        if (specs == null || specs.Count == 0)
        {
            stderr.WriteLine("At least one --bots specification is required.");
            errorExitCode = 2;
            return null;
        }

        var botIds = new List<string>(specs.Count);
        var metadata = new Dictionary<string, BotEntryMeta>(specs.Count, StringComparer.Ordinal);
        var factories = new Dictionary<string, Func<TBrain>>(specs.Count, StringComparer.Ordinal);
        var handles = new List<IsolatedSubmissionHandle>();

        try
        {
            for (int i = 0; i < specs.Count; i++)
            {
                ResolvedSubmission<TBrain> entry = loader(specs[i], handles, stderr, out int code);
                if (entry == null)
                {
                    UnloadHandles(handles);
                    errorExitCode = code;
                    return null;
                }

                if (metadata.ContainsKey(entry.BotId))
                {
                    UnloadHandles(handles);
                    stderr.WriteLine($"Duplicate botId '{entry.BotId}' from --bots '{specs[i]}'.");
                    errorExitCode = 2;
                    return null;
                }

                botIds.Add(entry.BotId);
                metadata.Add(entry.BotId, entry.Meta);
                factories.Add(entry.BotId, entry.Factory);
            }

            return new LoadedBotSet<TBrain>(botIds, metadata, factories, handles);
        }
        catch
        {
            UnloadHandles(handles);
            throw;
        }
    }

    private static VerifyBotResolution<TBrain> LoadForVerify<TBrain>(
        ValhallaReplayEnvelope expected,
        IReadOnlyDictionary<string, string> botBindings,
        BuiltInResolver<TBrain> builtInResolver,
        SpecLoader<TBrain> externalLoader,
        TextWriter stderr,
        out int errorExitCode)
    {
        errorExitCode = 0;
        if (expected == null) throw new ArgumentNullException(nameof(expected));
        if (botBindings == null) throw new ArgumentNullException(nameof(botBindings));

        var expectedBotSet = new HashSet<string>(expected.SideBotIds, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in botBindings)
        {
            if (kv.Key.StartsWith("builtin:", StringComparison.Ordinal))
            {
                stderr.WriteLine($"Cannot override built-in bot '{kv.Key}' via --bot.");
                errorExitCode = 2;
                return null;
            }
            if (!expectedBotSet.Contains(kv.Key))
            {
                stderr.WriteLine($"Unused --bot binding '{kv.Key}': not present in replay SideBotIds.");
                errorExitCode = 2;
                return null;
            }
        }

        int sideCount = expected.SideBotIds.Count;
        bool hasSubmissionHashes = expected.SubmissionHashes.Count > 0;
        var sideBrains = new TBrain[sideCount];
        string[] actualHashes = hasSubmissionHashes ? new string[sideCount] : null;
        var loadedNonBuiltIns = new Dictionary<string, ResolvedSubmission<TBrain>>(StringComparer.Ordinal);
        var handles = new List<IsolatedSubmissionHandle>();

        try
        {
            for (int i = 0; i < sideCount; i++)
            {
                string sideBotId = expected.SideBotIds[i];
                if (builtInResolver(sideBotId, out string builtInSha, out Func<TBrain> builtInFactory))
                {
                    if (actualHashes != null)
                    {
                        actualHashes[i] = builtInSha;
                    }
                    sideBrains[i] = builtInFactory();
                    continue;
                }

                if (sideBotId.StartsWith("builtin:", StringComparison.Ordinal))
                {
                    UnloadHandles(handles);
                    stderr.WriteLine($"Unknown built-in bot '{sideBotId}' for verse '{expected.VerseId}'.");
                    errorExitCode = 2;
                    return null;
                }

                if (!hasSubmissionHashes)
                {
                    UnloadHandles(handles);
                    stderr.WriteLine($"Replay contains non-builtin bot '{sideBotId}' but has empty SubmissionHashes.");
                    errorExitCode = 2;
                    return null;
                }

                if (!botBindings.TryGetValue(sideBotId, out string spec))
                {
                    UnloadHandles(handles);
                    stderr.WriteLine($"Missing --bot '{sideBotId}=<spec>' binding required by replay.");
                    errorExitCode = 2;
                    return null;
                }

                if (!loadedNonBuiltIns.TryGetValue(sideBotId, out ResolvedSubmission<TBrain> resolved))
                {
                    resolved = externalLoader(spec, handles, stderr, out int loadCode);
                    if (resolved == null)
                    {
                        UnloadHandles(handles);
                        errorExitCode = loadCode;
                        return null;
                    }
                    loadedNonBuiltIns.Add(sideBotId, resolved);
                }

                string expectedHash = expected.SubmissionHashes[i];
                if (!string.Equals(resolved.Meta.SourceSha256, expectedHash, StringComparison.Ordinal))
                {
                    UnloadHandles(handles);
                    stderr.WriteLine(
                        $"Submission SHA-256 mismatch for '{sideBotId}' at side {i}: expected '{expectedHash}', got '{resolved.Meta.SourceSha256}'.");
                    errorExitCode = 3;
                    return null;
                }

                actualHashes[i] = resolved.Meta.SourceSha256;
                sideBrains[i] = resolved.Factory();
            }

            return new VerifyBotResolution<TBrain>(sideBrains, actualHashes, handles);
        }
        catch (ValhallaBotInstantiationException ex)
        {
            UnloadHandles(handles);
            stderr.WriteLine(ex.Message);
            errorExitCode = 3;
            return null;
        }
        catch
        {
            UnloadHandles(handles);
            throw;
        }
    }

    private static ResolvedSubmission<IEinherjarBrain> LoadTacticalSpec(
        string spec,
        List<IsolatedSubmissionHandle> handles,
        TextWriter stderr,
        out int exitCode)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            stderr.WriteLine("Empty --bots specification.");
            exitCode = 2;
            return null;
        }

        if (spec.StartsWith("builtin:", StringComparison.Ordinal))
        {
            if (TryResolveTacticalBuiltIn(spec, out string sha, out Func<IEinherjarBrain> factory))
            {
                string builtInId = spec.Substring("builtin:".Length);
                var meta = new BotEntryMeta(builtInId, "builtin", SubmissionKind.BuiltIn, sha);
                exitCode = 0;
                return new ResolvedSubmission<IEinherjarBrain>(spec, meta, factory);
            }
            stderr.WriteLine($"Unknown tactical built-in bot '{spec}'. Expected builtin:goap|utility|bt|minion.");
            exitCode = 2;
            return null;
        }

        return LoadTacticalExternalSpec(spec, handles, stderr, out exitCode);
    }

    private static ResolvedSubmission<IEinherjarBrain> LoadTacticalExternalSpec(
        string spec,
        List<IsolatedSubmissionHandle> handles,
        TextWriter stderr,
        out int exitCode)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            stderr.WriteLine("Empty bot specification.");
            exitCode = 2;
            return null;
        }

        if (spec.StartsWith("dsl:", StringComparison.Ordinal))
        {
            string rawPath = spec.Substring("dsl:".Length);
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                stderr.WriteLine("Missing path in 'dsl:<path>' specification.");
                exitCode = 2;
                return null;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is NotSupportedException)
            {
                stderr.WriteLine($"Invalid DSL path '{rawPath}': {ex.Message}");
                exitCode = 2;
                return null;
            }
            if (!File.Exists(fullPath))
            {
                stderr.WriteLine($"DSL policy file not found: '{fullPath}'.");
                exitCode = 2;
                return null;
            }

            byte[] rawBytes;
            try
            {
                rawBytes = File.ReadAllBytes(fullPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                stderr.WriteLine($"Failed to read DSL policy '{fullPath}': {ex.Message}");
                exitCode = 2;
                return null;
            }
            if ((rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF) ||
                (rawBytes.Length >= 2 && ((rawBytes[0] == 0xFF && rawBytes[1] == 0xFE) || (rawBytes[0] == 0xFE && rawBytes[1] == 0xFF))))
            {
                stderr.WriteLine($"DSL policy '{fullPath}' must be UTF-8 without BOM.");
                exitCode = 3;
                return null;
            }

            string source;
            try
            {
                source = StrictUtf8NoBom.GetString(rawBytes);
            }
            catch (DecoderFallbackException ex)
            {
                stderr.WriteLine($"Invalid UTF-8 in DSL policy '{fullPath}': {ex.Message}");
                exitCode = 3;
                return null;
            }

            if (!ValhallaPolicyDslCompiler.TryCompilePolicyDsl(
                source,
                out PolicySubmissionResult compiled,
                out PolicyCompileError compileError,
                AetheriaSmartObjects.Ontology))
            {
                stderr.WriteLine($"PolicyCompileError in '{fullPath}': {compileError}");
                exitCode = 3;
                return null;
            }

            string stem = SanitizeStem(Path.GetFileNameWithoutExtension(fullPath), "policy");
            string botId = $"dsl:{stem}-{compiled.SourceSha256.Substring(0, 8)}";
            var meta = new BotEntryMeta("pythonic-dsl", stem, SubmissionKind.PolicyDsl, compiled.SourceSha256);
            CompiledPolicy policy = compiled.Policy;
            exitCode = 0;
            return new ResolvedSubmission<IEinherjarBrain>(botId, meta, () => new EinherjarPolicyBrain(policy));
        }

        if (spec.StartsWith("dll:", StringComparison.Ordinal))
        {
            return LoadDllSpec<IEinherjarBrain>(spec, CreateTacticalDllPolicy(), handles, stderr, out exitCode);
        }

        stderr.WriteLine($"Unsupported tactical bot specification '{spec}'. Expected builtin:*, dsl:<path>, or dll:<path>.");
        exitCode = 2;
        return null;
    }

    private static ResolvedSubmission<IStrategicBrain> LoadStrategicSpec(
        string spec,
        Func<QuartermasterConfig> quartermasterConfigFactory,
        List<IsolatedSubmissionHandle> handles,
        TextWriter stderr,
        out int exitCode)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            stderr.WriteLine("Empty --bots specification.");
            exitCode = 2;
            return null;
        }

        if (spec.StartsWith("builtin:", StringComparison.Ordinal))
        {
            if (TryResolveStrategicBuiltIn(spec, quartermasterConfigFactory, out string sha, out Func<IStrategicBrain> factory))
            {
                string builtInId = spec.Substring("builtin:".Length);
                var meta = new BotEntryMeta(builtInId, "builtin", SubmissionKind.BuiltIn, sha);
                exitCode = 0;
                return new ResolvedSubmission<IStrategicBrain>(spec, meta, factory);
            }
            stderr.WriteLine($"Unknown strategic built-in bot '{spec}'. Expected builtin:quartermaster|opportunist|passive.");
            exitCode = 2;
            return null;
        }

        return LoadStrategicExternalSpec(spec, handles, stderr, out exitCode);
    }

    private static ResolvedSubmission<IStrategicBrain> LoadStrategicExternalSpec(
        string spec,
        List<IsolatedSubmissionHandle> handles,
        TextWriter stderr,
        out int exitCode)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            stderr.WriteLine("Empty bot specification.");
            exitCode = 2;
            return null;
        }

        if (spec.StartsWith("dsl:", StringComparison.Ordinal))
        {
            stderr.WriteLine("Pythonic Policy DSL submissions ('dsl:') are not supported in aetheria.strategic.");
            exitCode = 2;
            return null;
        }

        if (spec.StartsWith("dll:", StringComparison.Ordinal))
        {
            return LoadDllSpec<IStrategicBrain>(spec, CreateStrategicDllPolicy(), handles, stderr, out exitCode);
        }

        stderr.WriteLine($"Unsupported strategic bot specification '{spec}'. Expected builtin:* or dll:<path>.");
        exitCode = 2;
        return null;
    }

    private static ResolvedSubmission<TBrain> LoadDllSpec<TBrain>(
        string spec,
        ValhallaAuditPolicy policy,
        List<IsolatedSubmissionHandle> handles,
        TextWriter stderr,
        out int exitCode)
    {
        string rawPath = spec.Substring("dll:".Length);
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            stderr.WriteLine("Missing path in 'dll:<path>' specification.");
            exitCode = 2;
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is NotSupportedException)
        {
            stderr.WriteLine($"Invalid DLL path '{rawPath}': {ex.Message}");
            exitCode = 2;
            return null;
        }
        if (!File.Exists(fullPath))
        {
            stderr.WriteLine($"DLL submission file not found: '{fullPath}'.");
            exitCode = 2;
            return null;
        }

        IsolatedSubmissionHandle<TBrain> handle;
        try
        {
            handle = ValhallaSubmissionAuditor.LoadIsolatedBrain<TBrain>(fullPath, policy);
        }
        catch (ValhallaAuditViolationException ex)
        {
            stderr.WriteLine($"DLL audit failed for '{fullPath}': {ex.Message}");
            exitCode = 3;
            return null;
        }
        catch (Exception ex) when (ex is BadImageFormatException || ex is FileLoadException || ex is TypeLoadException || ex is ReflectionTypeLoadException)
        {
            stderr.WriteLine($"DLL load failed for '{fullPath}': {ex.Message}");
            exitCode = 3;
            return null;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            stderr.WriteLine($"Failed to read DLL submission '{fullPath}': {ex.Message}");
            exitCode = 2;
            return null;
        }

        try
        {
            TBrain probe = handle.CreateInstance();
            (probe as IDisposable)?.Dispose();
        }
        catch (Exception ex)
        {
            handle.Unload();
            stderr.WriteLine($"DLL instantiation failed for '{fullPath}': {ex.Message}");
            exitCode = 3;
            return null;
        }

        handles.Add(handle);
        string stem = SanitizeStem(Path.GetFileNameWithoutExtension(fullPath), "bot");
        string botId = $"dll:{stem}-{handle.SourceSha256.Substring(0, 8)}";
        string strategyId = string.IsNullOrWhiteSpace(handle.ResolvedType.Name) ? stem : handle.ResolvedType.Name;
        var meta = new BotEntryMeta("compiled-dll", strategyId, SubmissionKind.CompiledDll, handle.SourceSha256);
        exitCode = 0;
        return new ResolvedSubmission<TBrain>(botId, meta, () => CreateInstanceSafe(handle, fullPath));
    }

    private static TBrain CreateInstanceSafe<TBrain>(IsolatedSubmissionHandle<TBrain> handle, string fullPath)
    {
        try
        {
            return handle.CreateInstance();
        }
        catch (Exception ex)
        {
            throw new ValhallaBotInstantiationException($"DLL instantiation failed for '{fullPath}': {ex.Message}", ex);
        }
    }

    private static string SanitizeStem(string rawStem, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawStem))
        {
            return fallback;
        }
        string sanitized = rawStem.Replace('=', '_');
        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    private static bool TryResolveTacticalBuiltIn(
        string botId,
        out string sourceSha256,
        out Func<IEinherjarBrain> factory)
    {
        switch (botId)
        {
            case "builtin:goap":
                sourceSha256 = BotEntryMeta.ComputeBuiltInHash("goap");
                factory = static () => new GoapEinherjarBrain();
                return true;
            case "builtin:utility":
                sourceSha256 = BotEntryMeta.ComputeBuiltInHash("utility");
                factory = static () => new UtilityEinherjarBrain();
                return true;
            case "builtin:bt":
                sourceSha256 = BotEntryMeta.ComputeBuiltInHash("bt");
                factory = static () => new BehaviorTreeEinherjarBrain();
                return true;
            case "builtin:minion":
                sourceSha256 = BotEntryMeta.ComputeBuiltInHash("minion");
                factory = static () => AetheriaMinionBrain.Instance;
                return true;
            default:
                sourceSha256 = null;
                factory = null;
                return false;
        }
    }

    private static bool TryResolveStrategicBuiltIn(
        string botId,
        Func<QuartermasterConfig> quartermasterConfigFactory,
        out string sourceSha256,
        out Func<IStrategicBrain> factory)
    {
        switch (botId)
        {
            case "builtin:quartermaster":
            {
                QuartermasterConfig qmConfig = quartermasterConfigFactory();
                sourceSha256 = BotEntryMeta.ComputeBuiltInHash("quartermaster");
                factory = () => new QuartermasterBrain(qmConfig);
                return true;
            }
            case "builtin:opportunist":
                sourceSha256 = BotEntryMeta.ComputeBuiltInHash("opportunist");
                factory = static () => new OpportunistBrain(OpportunistConfig.Default);
                return true;
            case "builtin:passive":
                sourceSha256 = BotEntryMeta.ComputeBuiltInHash("passive");
                factory = static () => PassiveBaselineBrain.Instance;
                return true;
            default:
                sourceSha256 = null;
                factory = null;
                return false;
        }
    }
}
