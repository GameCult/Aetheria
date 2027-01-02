using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
    private readonly object _sync = new object();
    private readonly List<string> _botIds;
    private readonly Dictionary<string, BotEntryMeta> _metadata;
    private readonly Dictionary<string, Func<Action<IDisposable>, Action<IDisposable>, TBrain>> _factories;
    private readonly List<IsolatedSubmissionHandle> _handles;
    private readonly HashSet<IDisposable> _activeInstances = new HashSet<IDisposable>();
    private bool _disposed;

    internal LoadedBotSet(
        List<string> botIds,
        Dictionary<string, BotEntryMeta> metadata,
        Dictionary<string, Func<Action<IDisposable>, Action<IDisposable>, TBrain>> factories,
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
        Func<Action<IDisposable>, Action<IDisposable>, TBrain> factory;
        lock (_sync)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(LoadedBotSet<TBrain>));
            }
            if (!_factories.TryGetValue(botId, out factory))
            {
                throw new KeyNotFoundException($"Unknown botId '{botId}'.");
            }
        }
        return factory(RegisterActiveInstance, UnregisterActiveInstance);
    }

    private void RegisterActiveInstance(IDisposable instance)
    {
        if (instance == null) return;
        bool disposeImmediately = false;
        lock (_sync)
        {
            if (_disposed)
            {
                disposeImmediately = true;
            }
            else
            {
                _activeInstances.Add(instance);
            }
        }
        if (disposeImmediately)
        {
            try { instance.Dispose(); } catch { }
            throw new ObjectDisposedException(nameof(LoadedBotSet<TBrain>));
        }
    }

    private void UnregisterActiveInstance(IDisposable instance)
    {
        if (instance == null) return;
        lock (_sync)
        {
            _activeInstances.Remove(instance);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Dispose()
    {
        IDisposable[] toDispose;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            toDispose = new IDisposable[_activeInstances.Count];
            _activeInstances.CopyTo(toDispose);
            _activeInstances.Clear();
        }
        for (int i = 0; i < toDispose.Length; i++)
        {
            try { toDispose[i].Dispose(); } catch { }
        }
        ValhallaBotLoader.UnloadHandles(_handles);
    }
}

public sealed class VerifyBotResolution<TBrain> : IDisposable
{
    private readonly List<IsolatedSubmissionHandle> _handles;
    private readonly List<IDisposable> _isolatedBrains;
    private bool _disposed;

    internal VerifyBotResolution(
        TBrain[] sideBrains,
        string[] submissionHashes,
        List<IsolatedSubmissionHandle> handles,
        List<IDisposable> isolatedBrains = null)
    {
        SideBrains = sideBrains;
        SubmissionHashes = submissionHashes;
        _handles = handles;
        _isolatedBrains = isolatedBrains ?? new List<IDisposable>();
    }

    public TBrain[] SideBrains { get; }
    public string[] SubmissionHashes { get; }
    public IReadOnlyList<IsolatedSubmissionHandle> Handles => _handles;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        for (int i = 0; i < _isolatedBrains.Count; i++)
        {
            try { _isolatedBrains[i].Dispose(); } catch { }
        }
        _isolatedBrains.Clear();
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
        public Func<Action<IDisposable>, Action<IDisposable>, TBrain> Factory { get; }

        public ResolvedSubmission(
            string botId,
            BotEntryMeta meta,
            Func<Action<IDisposable>, Action<IDisposable>, TBrain> factory)
        {
            BotId = botId;
            Meta = meta;
            Factory = factory;
        }

        public ResolvedSubmission(string botId, BotEntryMeta meta, Func<TBrain> factory)
            : this(botId, meta, (_, _) => factory())
        {
        }
    }

    private sealed class PreHashedDllBundle
    {
        public string FullPath { get; }
        public string MainFileName { get; }
        public string MainAssemblyName { get; }
        public byte[] MainBytes { get; }
        public Dictionary<string, byte[]> SiblingsByName { get; }
        public Dictionary<string, string> SiblingExactNames { get; }
        public string SourceSha256 { get; }

        public PreHashedDllBundle(
            string fullPath,
            string mainFileName,
            string mainAssemblyName,
            byte[] mainBytes,
            Dictionary<string, byte[]> siblingsByName,
            Dictionary<string, string> siblingExactNames,
            string sourceSha256)
        {
            FullPath = fullPath;
            MainFileName = mainFileName;
            MainAssemblyName = mainAssemblyName;
            MainBytes = mainBytes;
            SiblingsByName = siblingsByName;
            SiblingExactNames = siblingExactNames;
            SourceSha256 = sourceSha256;
        }
    }

    private sealed class IsolatedEinherjarBrainProxy : IEinherjarBrain, IDisposable
    {
        private IEinherjarBrain _inner;
        private IsolatedBotLoadContext _alc;
        private Action<IDisposable> _onDisposed;
        private bool _disposed;

        public IsolatedEinherjarBrainProxy(
            IEinherjarBrain inner,
            IsolatedBotLoadContext alc,
            Action<IDisposable> onDisposed)
        {
            _inner = inner;
            _alc = alc;
            _onDisposed = onDisposed;
        }

        public BrainKey Key
        {
            get
            {
                if (_disposed || _inner == null) throw new ObjectDisposedException(nameof(IsolatedEinherjarBrainProxy));
                return _inner.Key;
            }
        }

        public void Reset(int matchSeed, uint actorId, uint teamId)
        {
            if (_disposed || _inner == null) throw new ObjectDisposedException(nameof(IsolatedEinherjarBrainProxy));
            _inner.Reset(matchSeed, actorId, teamId);
        }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            if (_disposed || _inner == null) throw new ObjectDisposedException(nameof(IsolatedEinherjarBrainProxy));
            return _inner.Decide(in obs);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            IEinherjarBrain inner = _inner;
            IsolatedBotLoadContext alc = _alc;
            Action<IDisposable> onDisposed = _onDisposed;
            _inner = null;
            _alc = null;
            _onDisposed = null;
            try { (inner as IDisposable)?.Dispose(); } catch { }
            try { alc?.Unload(); } catch { }
            try { onDisposed?.Invoke(this); } catch { }
        }
    }

    private sealed class IsolatedStrategicBrainProxy : IStrategicBrain, IDisposable
    {
        private IStrategicBrain _inner;
        private IsolatedBotLoadContext _alc;
        private Action<IDisposable> _onDisposed;
        private bool _disposed;

        public IsolatedStrategicBrainProxy(
            IStrategicBrain inner,
            IsolatedBotLoadContext alc,
            Action<IDisposable> onDisposed)
        {
            _inner = inner;
            _alc = alc;
            _onDisposed = onDisposed;
        }

        public string BrainKind
        {
            get
            {
                if (_disposed || _inner == null) throw new ObjectDisposedException(nameof(IsolatedStrategicBrainProxy));
                return _inner.BrainKind;
            }
        }

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
        {
            if (_disposed || _inner == null) throw new ObjectDisposedException(nameof(IsolatedStrategicBrainProxy));
            return _inner.Decide(facts);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            IStrategicBrain inner = _inner;
            IsolatedBotLoadContext alc = _alc;
            Action<IDisposable> onDisposed = _onDisposed;
            _inner = null;
            _alc = null;
            _onDisposed = null;
            try { (inner as IDisposable)?.Dispose(); } catch { }
            try { alc?.Unload(); } catch { }
            try { onDisposed?.Invoke(this); } catch { }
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
            PreHashTacticalExternalSpec,
            LoadTacticalExternalSpecForVerify,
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
            PreHashStrategicExternalSpec,
            LoadStrategicExternalSpecForVerify,
            stderr,
            out errorExitCode);
    }

    internal static bool ValidateVerifyBotBindings(
        ValhallaReplayEnvelope expected,
        IReadOnlyDictionary<string, string> botBindings,
        bool isTactical,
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
                return false;
            }
            if (!expectedBotSet.Contains(kv.Key))
            {
                stderr.WriteLine($"Unused --bot binding '{kv.Key}': not present in replay SideBotIds.");
                errorExitCode = 2;
                return false;
            }
        }

        bool hasSubmissionHashes = expected.SubmissionHashes.Count > 0;
        for (int i = 0; i < expected.SideBotIds.Count; i++)
        {
            string sideBotId = expected.SideBotIds[i];
            if (IsKnownBuiltIn(sideBotId, isTactical))
            {
                continue;
            }
            if (sideBotId.StartsWith("builtin:", StringComparison.Ordinal))
            {
                stderr.WriteLine($"Unknown built-in bot '{sideBotId}' for verse '{expected.VerseId}'.");
                errorExitCode = 2;
                return false;
            }
            if (!hasSubmissionHashes)
            {
                stderr.WriteLine($"Replay contains non-builtin bot '{sideBotId}' but has empty SubmissionHashes.");
                errorExitCode = 2;
                return false;
            }
            if (!botBindings.ContainsKey(sideBotId))
            {
                stderr.WriteLine($"Missing --bot '{sideBotId}=<spec>' binding required by replay.");
                errorExitCode = 2;
                return false;
            }
        }

        return true;
    }

    private static bool IsKnownBuiltIn(string botId, bool isTactical)
    {
        if (isTactical)
        {
            return botId == "builtin:goap" ||
                   botId == "builtin:utility" ||
                   botId == "builtin:bt" ||
                   botId == "builtin:minion";
        }
        return botId == "builtin:quartermaster" ||
               botId == "builtin:opportunist" ||
               botId == "builtin:passive";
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

    private static void DisposeIsolatedBrains(List<IDisposable> isolatedBrains)
    {
        for (int i = 0; i < isolatedBrains.Count; i++)
        {
            try
            {
                isolatedBrains[i].Dispose();
            }
            catch
            {
                // Best-effort cleanup across all remaining isolated brain instances.
            }
        }
        isolatedBrains.Clear();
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
        var factories = new Dictionary<string, Func<Action<IDisposable>, Action<IDisposable>, TBrain>>(specs.Count, StringComparer.Ordinal);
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

    private delegate bool ExternalPreHasher(
        string spec,
        out string sourceSha256,
        out PreHashedDllBundle dllBundle,
        TextWriter stderr,
        out int exitCode);

    private delegate ResolvedSubmission<TBrain> VerifyVerifiedExternalLoader<TBrain>(
        string spec,
        PreHashedDllBundle preHashedDll,
        TextWriter stderr,
        out int exitCode);

    private static VerifyBotResolution<TBrain> LoadForVerify<TBrain>(
        ValhallaReplayEnvelope expected,
        IReadOnlyDictionary<string, string> botBindings,
        BuiltInResolver<TBrain> builtInResolver,
        ExternalPreHasher preHasher,
        VerifyVerifiedExternalLoader<TBrain> externalLoader,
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
        var builtInFactories = new Func<TBrain>[sideCount];
        var sideExternalSpecs = new string[sideCount];
        string[] actualHashes = hasSubmissionHashes ? new string[sideCount] : null;
        var preHashedByBotId = new Dictionary<string, (string Sha256, PreHashedDllBundle DllBundle)>(StringComparer.Ordinal);

        // Pass 1 (ZERO CLR assembly load / ZERO untrusted code execution):
        // validate every side's binding and verify every submission's SHA-256 against expected.SubmissionHashes
        // BEFORE auditing, loading into any AssemblyLoadContext, or executing any .cctor/.ctor on ANY side.
        for (int i = 0; i < sideCount; i++)
        {
            string sideBotId = expected.SideBotIds[i];
            if (builtInResolver(sideBotId, out string builtInSha, out Func<TBrain> builtInFactory))
            {
                if (hasSubmissionHashes)
                {
                    string expectedBuiltInHash = expected.SubmissionHashes[i];
                    if (!string.Equals(builtInSha, expectedBuiltInHash, StringComparison.Ordinal))
                    {
                        stderr.WriteLine(
                            $"Submission SHA-256 mismatch for '{sideBotId}' at side {i}: expected '{expectedBuiltInHash}', got '{builtInSha}'.");
                        errorExitCode = 3;
                        return null;
                    }
                    actualHashes[i] = builtInSha;
                }
                builtInFactories[i] = builtInFactory;
                continue;
            }

            if (sideBotId.StartsWith("builtin:", StringComparison.Ordinal))
            {
                stderr.WriteLine($"Unknown built-in bot '{sideBotId}' for verse '{expected.VerseId}'.");
                errorExitCode = 2;
                return null;
            }

            if (!hasSubmissionHashes)
            {
                stderr.WriteLine($"Replay contains non-builtin bot '{sideBotId}' but has empty SubmissionHashes.");
                errorExitCode = 2;
                return null;
            }

            if (!botBindings.TryGetValue(sideBotId, out string spec))
            {
                stderr.WriteLine($"Missing --bot '{sideBotId}=<spec>' binding required by replay.");
                errorExitCode = 2;
                return null;
            }

            if (!preHashedByBotId.TryGetValue(sideBotId, out var preHashed))
            {
                if (!preHasher(spec, out string computedSha, out PreHashedDllBundle dllBundle, stderr, out int hashCode))
                {
                    errorExitCode = hashCode;
                    return null;
                }
                preHashed = (computedSha, dllBundle);
                preHashedByBotId.Add(sideBotId, preHashed);
            }

            string expectedHash = expected.SubmissionHashes[i];
            if (!string.Equals(preHashed.Sha256, expectedHash, StringComparison.Ordinal))
            {
                stderr.WriteLine(
                    $"Submission SHA-256 mismatch for '{sideBotId}' at side {i}: expected '{expectedHash}', got '{preHashed.Sha256}'.");
                errorExitCode = 3;
                return null;
            }

            actualHashes[i] = preHashed.Sha256;
            sideExternalSpecs[i] = spec;
        }

        // Pass 2: all hashes verified. Audit each unique external submission from its exact pre-hashed bytes,
        // and instantiate EVERY side in its OWN fresh isolated AssemblyLoadContext (even in self-play replays).
        var sideBrains = new TBrain[sideCount];
        var loadedNonBuiltIns = new Dictionary<string, ResolvedSubmission<TBrain>>(StringComparer.Ordinal);
        var handles = new List<IsolatedSubmissionHandle>();
        var isolatedBrains = new List<IDisposable>();

        try
        {
            for (int i = 0; i < sideCount; i++)
            {
                if (builtInFactories[i] != null)
                {
                    sideBrains[i] = builtInFactories[i]();
                    continue;
                }

                string sideBotId = expected.SideBotIds[i];
                if (!loadedNonBuiltIns.TryGetValue(sideBotId, out ResolvedSubmission<TBrain> resolved))
                {
                    var pre = preHashedByBotId[sideBotId];
                    resolved = externalLoader(sideExternalSpecs[i], pre.DllBundle, stderr, out int loadCode);
                    if (resolved == null)
                    {
                        DisposeIsolatedBrains(isolatedBrains);
                        UnloadHandles(handles);
                        errorExitCode = loadCode;
                        return null;
                    }
                    if (!string.Equals(resolved.Meta.SourceSha256, expected.SubmissionHashes[i], StringComparison.Ordinal))
                    {
                        DisposeIsolatedBrains(isolatedBrains);
                        UnloadHandles(handles);
                        stderr.WriteLine(
                            $"Submission SHA-256 mismatch for '{sideBotId}' at side {i}: expected '{expected.SubmissionHashes[i]}', got '{resolved.Meta.SourceSha256}'.");
                        errorExitCode = 3;
                        return null;
                    }
                    loadedNonBuiltIns.Add(sideBotId, resolved);
                }

                sideBrains[i] = resolved.Factory(
                    instance => { if (instance != null) isolatedBrains.Add(instance); },
                    null);
            }

            return new VerifyBotResolution<TBrain>(sideBrains, actualHashes, handles, isolatedBrains);
        }
        catch (ValhallaBotInstantiationException ex)
        {
            DisposeIsolatedBrains(isolatedBrains);
            UnloadHandles(handles);
            stderr.WriteLine(ex.Message);
            errorExitCode = 3;
            return null;
        }
        catch
        {
            DisposeIsolatedBrains(isolatedBrains);
            UnloadHandles(handles);
            throw;
        }
    }

    private static bool PreHashTacticalExternalSpec(
        string spec,
        out string sourceSha256,
        out PreHashedDllBundle dllBundle,
        TextWriter stderr,
        out int exitCode)
    {
        sourceSha256 = null;
        dllBundle = null;
        if (string.IsNullOrWhiteSpace(spec))
        {
            stderr.WriteLine("Empty bot specification.");
            exitCode = 2;
            return false;
        }

        if (spec.StartsWith("dsl:", StringComparison.Ordinal))
        {
            if (!TryCompileDslSpec(spec, stderr, out PolicySubmissionResult compiled, out _, out exitCode))
            {
                return false;
            }
            sourceSha256 = compiled.SourceSha256;
            exitCode = 0;
            return true;
        }

        if (spec.StartsWith("dll:", StringComparison.Ordinal))
        {
            dllBundle = ReadDllBundleMetadataOnly(spec, CreateTacticalDllPolicy(), stderr, out exitCode);
            if (dllBundle == null) return false;
            sourceSha256 = dllBundle.SourceSha256;
            exitCode = 0;
            return true;
        }

        stderr.WriteLine($"Unsupported tactical bot specification '{spec}'. Expected builtin:*, dsl:<path>, or dll:<path>.");
        exitCode = 2;
        return false;
    }

    private static bool PreHashStrategicExternalSpec(
        string spec,
        out string sourceSha256,
        out PreHashedDllBundle dllBundle,
        TextWriter stderr,
        out int exitCode)
    {
        sourceSha256 = null;
        dllBundle = null;
        if (string.IsNullOrWhiteSpace(spec))
        {
            stderr.WriteLine("Empty bot specification.");
            exitCode = 2;
            return false;
        }

        if (spec.StartsWith("dsl:", StringComparison.Ordinal))
        {
            stderr.WriteLine("Pythonic Policy DSL submissions ('dsl:') are not supported in aetheria.strategic.");
            exitCode = 2;
            return false;
        }

        if (spec.StartsWith("dll:", StringComparison.Ordinal))
        {
            dllBundle = ReadDllBundleMetadataOnly(spec, CreateStrategicDllPolicy(), stderr, out exitCode);
            if (dllBundle == null) return false;
            sourceSha256 = dllBundle.SourceSha256;
            exitCode = 0;
            return true;
        }

        stderr.WriteLine($"Unsupported strategic bot specification '{spec}'. Expected builtin:* or dll:<path>.");
        exitCode = 2;
        return false;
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

        return LoadTacticalExternalSpec(spec, preHashedDll: null, retainProbeHandle: true, probeCtor: true, handles, stderr, out exitCode);
    }

    private static ResolvedSubmission<IEinherjarBrain> LoadTacticalExternalSpecForVerify(
        string spec,
        PreHashedDllBundle preHashedDll,
        TextWriter stderr,
        out int exitCode)
    {
        return LoadTacticalExternalSpec(spec, preHashedDll, retainProbeHandle: false, probeCtor: false, handles: null, stderr, out exitCode);
    }

    private static ResolvedSubmission<IEinherjarBrain> LoadTacticalExternalSpec(
        string spec,
        PreHashedDllBundle preHashedDll,
        bool retainProbeHandle,
        bool probeCtor,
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
            if (!TryCompileDslSpec(spec, stderr, out PolicySubmissionResult compiled, out string fullPath, out exitCode))
            {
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
            return LoadDllSpec<IEinherjarBrain>(spec, CreateTacticalDllPolicy(), preHashedDll, retainProbeHandle, probeCtor, handles, stderr, out exitCode);
        }

        stderr.WriteLine($"Unsupported tactical bot specification '{spec}'. Expected builtin:*, dsl:<path>, or dll:<path>.");
        exitCode = 2;
        return null;
    }

    private static bool TryCompileDslSpec(
        string spec,
        TextWriter stderr,
        out PolicySubmissionResult compiled,
        out string fullPath,
        out int exitCode)
    {
        compiled = null;
        fullPath = null;
        string rawPath = spec.Substring("dsl:".Length);
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            stderr.WriteLine("Missing path in 'dsl:<path>' specification.");
            exitCode = 2;
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is NotSupportedException)
        {
            stderr.WriteLine($"Invalid DSL path '{rawPath}': {ex.Message}");
            exitCode = 2;
            return false;
        }
        if (!File.Exists(fullPath))
        {
            stderr.WriteLine($"DSL policy file not found: '{fullPath}'.");
            exitCode = 2;
            return false;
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
            return false;
        }
        if ((rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF) ||
            (rawBytes.Length >= 2 && ((rawBytes[0] == 0xFF && rawBytes[1] == 0xFE) || (rawBytes[0] == 0xFE && rawBytes[1] == 0xFF))))
        {
            stderr.WriteLine($"DSL policy '{fullPath}' must be UTF-8 without BOM.");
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
            stderr.WriteLine($"Invalid UTF-8 in DSL policy '{fullPath}': {ex.Message}");
            exitCode = 3;
            return false;
        }

        if (!ValhallaPolicyDslCompiler.TryCompilePolicyDsl(
            source,
            out compiled,
            out PolicyCompileError compileError,
            AetheriaSmartObjects.Ontology))
        {
            stderr.WriteLine($"PolicyCompileError in '{fullPath}': {compileError}");
            exitCode = 3;
            return false;
        }

        exitCode = 0;
        return true;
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

        return LoadStrategicExternalSpec(spec, preHashedDll: null, retainProbeHandle: true, probeCtor: true, handles, stderr, out exitCode);
    }

    private static ResolvedSubmission<IStrategicBrain> LoadStrategicExternalSpecForVerify(
        string spec,
        PreHashedDllBundle preHashedDll,
        TextWriter stderr,
        out int exitCode)
    {
        return LoadStrategicExternalSpec(spec, preHashedDll, retainProbeHandle: false, probeCtor: false, handles: null, stderr, out exitCode);
    }

    private static ResolvedSubmission<IStrategicBrain> LoadStrategicExternalSpec(
        string spec,
        PreHashedDllBundle preHashedDll,
        bool retainProbeHandle,
        bool probeCtor,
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
            return LoadDllSpec<IStrategicBrain>(spec, CreateStrategicDllPolicy(), preHashedDll, retainProbeHandle, probeCtor, handles, stderr, out exitCode);
        }

        stderr.WriteLine($"Unsupported strategic bot specification '{spec}'. Expected builtin:* or dll:<path>.");
        exitCode = 2;
        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ResolvedSubmission<TBrain> LoadDllSpec<TBrain>(
        string spec,
        ValhallaAuditPolicy policy,
        PreHashedDllBundle preHashedDll,
        bool retainProbeHandle,
        bool probeCtor,
        List<IsolatedSubmissionHandle> handles,
        TextWriter stderr,
        out int exitCode)
    {
        PreHashedDllBundle bundle = preHashedDll;
        if (bundle == null)
        {
            bundle = ReadDllBundleMetadataOnly(spec, policy, stderr, out exitCode);
            if (bundle == null)
            {
                return null;
            }
        }

        string fullPath = bundle.FullPath;
        IsolatedSubmissionHandle<TBrain> handle;
        string snapshotDir = null;
        try
        {
            // Audit the exact pre-hashed bytes from an isolated private snapshot directory to eliminate disk TOCTOU.
            snapshotDir = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), "aeth-valhalla-audit-" + Guid.NewGuid().ToString("N"))).FullName;
            string snapshotMainPath = Path.Combine(snapshotDir, bundle.MainAssemblyName + ".dll");
            File.WriteAllBytes(snapshotMainPath, bundle.MainBytes);
            foreach (KeyValuePair<string, byte[]> kv in bundle.SiblingsByName)
            {
                string exactName = bundle.SiblingExactNames[kv.Key];
                File.WriteAllBytes(Path.Combine(snapshotDir, exactName + ".dll"), kv.Value);
            }

            handle = ValhallaSubmissionAuditor.LoadIsolatedBrain<TBrain>(snapshotMainPath, policy);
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
        finally
        {
            if (snapshotDir != null)
            {
                try
                {
                    if (Directory.Exists(snapshotDir))
                        Directory.Delete(snapshotDir, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        if (!string.Equals(handle.SourceSha256, bundle.SourceSha256, StringComparison.Ordinal))
        {
            handle.Unload();
            stderr.WriteLine(
                $"Submission SHA-256 mismatch during audit for '{fullPath}': pre-hash '{bundle.SourceSha256}', audited '{handle.SourceSha256}'.");
            exitCode = 3;
            return null;
        }

        string resolvedTypeFullName = handle.ResolvedType.FullName;
        string resolvedTypeName = handle.ResolvedType.Name;
        string sourceSha256 = handle.SourceSha256;

        if (probeCtor)
        {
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
        }

        if (retainProbeHandle && handles != null)
        {
            handles.Add(handle);
        }
        else
        {
            handle.Unload();
        }

        string stem = SanitizeStem(Path.GetFileNameWithoutExtension(fullPath), "bot");
        string botId = $"dll:{stem}-{sourceSha256.Substring(0, 8)}";
        string strategyId = string.IsNullOrWhiteSpace(resolvedTypeName) ? stem : resolvedTypeName;
        var meta = new BotEntryMeta("compiled-dll", strategyId, SubmissionKind.CompiledDll, sourceSha256);
        exitCode = 0;
        return new ResolvedSubmission<TBrain>(
            botId,
            meta,
            (registerInstance, unregisterInstance) =>
                CreateIsolatedInstanceSafe<TBrain>(
                    bundle,
                    policy,
                    resolvedTypeFullName,
                    fullPath,
                    registerInstance,
                    unregisterInstance));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TBrain CreateIsolatedInstanceSafe<TBrain>(
        PreHashedDllBundle bundle,
        ValhallaAuditPolicy policy,
        string resolvedTypeFullName,
        string fullPath,
        Action<IDisposable> registerInstance,
        Action<IDisposable> unregisterInstance)
    {
        var alc = new IsolatedBotLoadContext(bundle.SiblingsByName, policy);
        try
        {
            Assembly loadedAssembly;
            using (var mainStream = new MemoryStream(bundle.MainBytes, writable: false))
            {
                loadedAssembly = alc.LoadFromStream(mainStream);
            }
            foreach (string siblingName in bundle.SiblingsByName.Keys)
            {
                alc.LoadFromAssemblyName(new AssemblyName(siblingName));
            }

            Type isolatedType = loadedAssembly.GetType(resolvedTypeFullName, throwOnError: true, ignoreCase: false);
            object raw = Activator.CreateInstance(isolatedType);
            if (!(raw is TBrain typed))
            {
                throw new InvalidOperationException(
                    $"Activation of '{resolvedTypeFullName}' produced null or incompatible instance for '{typeof(TBrain).FullName}'.");
            }

            IDisposable proxy;
            if (typed is IEinherjarBrain tactical)
            {
                proxy = new IsolatedEinherjarBrainProxy(tactical, alc, unregisterInstance);
            }
            else if (typed is IStrategicBrain strategic)
            {
                proxy = new IsolatedStrategicBrainProxy(strategic, alc, unregisterInstance);
            }
            else
            {
                throw new NotSupportedException($"Unsupported isolated brain interface '{typeof(TBrain).FullName}'.");
            }

            try
            {
                registerInstance?.Invoke(proxy);
            }
            catch
            {
                proxy.Dispose();
                throw;
            }

            return (TBrain)(object)proxy;
        }
        catch (ObjectDisposedException)
        {
            alc.Unload();
            throw;
        }
        catch (Exception ex)
        {
            alc.Unload();
            throw new ValhallaBotInstantiationException($"DLL instantiation failed for '{fullPath}': {ex.Message}", ex);
        }
    }

    private sealed class MetadataParsedAssembly : IDisposable
    {
        public string Name { get; }
        public byte[] Bytes { get; }
        public PEReader PeReader { get; }
        public MetadataReader MetadataReader { get; }
        public string Sha256 { get; }

        public MetadataParsedAssembly(string name, byte[] bytes, PEReader peReader, MetadataReader md, string sha256)
        {
            Name = name;
            Bytes = bytes;
            PeReader = peReader;
            MetadataReader = md;
            Sha256 = sha256;
        }

        public void Dispose() => PeReader.Dispose();
    }

    // Pure PE/metadata bundle discovery and canonical SHA-256 computation matching ValhallaSubmissionAuditor.BuildAndAuditBundle
    // without loading any assembly into CLR or executing any user code (.cctor/.ctor).
    private static PreHashedDllBundle ReadDllBundleMetadataOnly(
        string spec,
        ValhallaAuditPolicy policy,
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

        string baseDir = Path.GetFullPath(Path.GetDirectoryName(fullPath) ?? ".");
        var parsedAssemblies = new Dictionary<string, MetadataParsedAssembly>(StringComparer.OrdinalIgnoreCase);
        try
        {
            byte[] mainBytes = ReadFileBoundedForPreHash(fullPath, policy.MaxAssemblyBytes);
            MetadataParsedAssembly mainAsm = ParseAssemblyMetadataOnly(mainBytes, expectedExactName: null, pathForError: fullPath);
            parsedAssemblies.Add(mainAsm.Name, mainAsm);

            if (policy.AllowedAssemblyReferences.Contains(mainAsm.Name) ||
                policy.HostAssemblyBindings.ContainsKey(mainAsm.Name))
            {
                throw new ValhallaAuditViolationException(
                    $"Submission main assembly name '{mainAsm.Name}' collides with a reserved host or framework assembly name.");
            }

            Dictionary<string, List<string>> diskDllIndex = null;
            int totalBundleBytes = mainBytes.Length;
            var siblingsByName = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var siblingExactNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<MetadataParsedAssembly>();
            queue.Enqueue(mainAsm);

            while (queue.Count > 0)
            {
                MetadataParsedAssembly current = queue.Dequeue();
                MetadataReader md = current.MetadataReader;
                var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (AssemblyReferenceHandle refHandle in md.AssemblyReferences)
                {
                    AssemblyReference asmRef = md.GetAssemblyReference(refHandle);
                    string refName = md.GetString(asmRef.Name);

                    if (string.IsNullOrWhiteSpace(refName) || IsInvalidAssemblyNameForPreHash(refName))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{current.Name}' contains invalid AssemblyReference name '{refName}'.");
                    }

                    if (!seenRefs.Add(refName))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{current.Name}' contains duplicate case-insensitive AssemblyReference '{refName}'.");
                    }

                    if (policy.AllowedAssemblyReferences.Contains(refName) ||
                        policy.HostAssemblyBindings.ContainsKey(refName))
                    {
                        continue;
                    }

                    if (string.Equals(refName, mainAsm.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ValhallaAuditViolationException(
                            $"Assembly '{current.Name}' cannot reference main assembly '{refName}' as a sibling dependency.");
                    }

                    if (siblingExactNames.TryGetValue(refName, out string existingExactName))
                    {
                        if (!string.Equals(existingExactName, refName, StringComparison.Ordinal))
                        {
                            throw new ValhallaAuditViolationException(
                                $"Sibling assembly reference casing mismatch: '{existingExactName}' vs '{refName}'.");
                        }
                        continue;
                    }

                    if (siblingsByName.Count >= policy.MaxSiblingAssemblies)
                    {
                        throw new ValhallaAuditViolationException(
                            $"Submission exceeds MaxSiblingAssemblies ({policy.MaxSiblingAssemblies}).");
                    }

                    diskDllIndex ??= BuildDiskDllIndexForPreHash(baseDir);
                    string siblingPath = ResolveSafeSiblingPathForPreHash(baseDir, refName, diskDllIndex);

                    byte[] siblingBytes = ReadFileBoundedForPreHash(siblingPath, policy.MaxAssemblyBytes);
                    totalBundleBytes += siblingBytes.Length;
                    if (totalBundleBytes > policy.MaxTotalBundleBytes)
                    {
                        throw new ValhallaAuditViolationException(
                            $"Submission bundle exceeds MaxTotalBundleBytes ({policy.MaxTotalBundleBytes} bytes).");
                    }

                    MetadataParsedAssembly siblingAsm = ParseAssemblyMetadataOnly(siblingBytes, expectedExactName: refName, pathForError: siblingPath);
                    siblingsByName.Add(refName, siblingBytes);
                    siblingExactNames.Add(refName, siblingAsm.Name);
                    parsedAssemblies.Add(siblingAsm.Name, siblingAsm);
                    queue.Enqueue(siblingAsm);
                }
            }

            var sortedSiblings = new List<MetadataParsedAssembly>(siblingsByName.Count);
            foreach (KeyValuePair<string, byte[]> kv in siblingsByName)
            {
                sortedSiblings.Add(parsedAssemblies[kv.Key]);
            }
            sortedSiblings.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));

            string sourceSha256 = ComputeBundleSourceSha256(mainAsm, sortedSiblings);
            exitCode = 0;
            return new PreHashedDllBundle(
                fullPath,
                Path.GetFileName(fullPath),
                mainAsm.Name,
                mainAsm.Bytes,
                siblingsByName,
                siblingExactNames,
                sourceSha256);
        }
        catch (ValhallaAuditViolationException ex)
        {
            stderr.WriteLine($"DLL audit failed for '{fullPath}': {ex.Message}");
            exitCode = 3;
            return null;
        }
        catch (BadImageFormatException ex)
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
        finally
        {
            foreach (MetadataParsedAssembly asm in parsedAssemblies.Values)
            {
                asm.Dispose();
            }
        }
    }

    private static byte[] ReadFileBoundedForPreHash(string path, int maxBytes)
    {
        if (!File.Exists(path))
        {
            throw new ValhallaAuditViolationException($"Assembly file not found: '{path}'.");
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.CanSeek && stream.Length > maxBytes)
        {
            throw new ValhallaAuditViolationException(
                $"Assembly '{Path.GetFileName(path)}' ({stream.Length} bytes) exceeds MaxAssemblyBytes ({maxBytes} bytes).");
        }

        using var ms = new MemoryStream(stream.CanSeek ? (int)Math.Min(stream.Length, maxBytes) : 4096);
        byte[] buffer = new byte[16384];
        int totalRead = 0;
        while (true)
        {
            int remainingAllowed = (maxBytes + 1) - totalRead;
            int toRead = Math.Min(buffer.Length, remainingAllowed);
            int read = stream.Read(buffer, 0, toRead);
            if (read <= 0) break;
            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new ValhallaAuditViolationException(
                    $"Assembly '{Path.GetFileName(path)}' exceeds MaxAssemblyBytes ({maxBytes} bytes).");
            }
            ms.Write(buffer, 0, read);
        }

        if (totalRead == 0)
        {
            throw new ValhallaAuditViolationException($"Assembly '{Path.GetFileName(path)}' is empty.");
        }

        return ms.ToArray();
    }

    private static MetadataParsedAssembly ParseAssemblyMetadataOnly(byte[] bytes, string expectedExactName, string pathForError)
    {
        PEReader peReader = null;
        try
        {
            peReader = new PEReader(ImmutableArray.Create(bytes));
            if (!peReader.HasMetadata)
            {
                throw new ValhallaAuditViolationException($"File '{Path.GetFileName(pathForError)}' does not contain CLI metadata.");
            }
            MetadataReader md = peReader.GetMetadataReader();
            if (!md.IsAssembly)
            {
                throw new ValhallaAuditViolationException($"File '{Path.GetFileName(pathForError)}' is a module, not a CLI assembly.");
            }
            string actualName = md.GetString(md.GetAssemblyDefinition().Name);
            if (string.IsNullOrWhiteSpace(actualName) || IsInvalidAssemblyNameForPreHash(actualName))
            {
                throw new ValhallaAuditViolationException(
                    $"Assembly '{Path.GetFileName(pathForError)}' has an invalid or empty AssemblyDefinition name '{actualName}'.");
            }
            if (expectedExactName != null && !string.Equals(actualName, expectedExactName, StringComparison.Ordinal))
            {
                throw new ValhallaAuditViolationException(
                    $"Sibling assembly '{Path.GetFileName(pathForError)}' has internal AssemblyDefinition name '{actualName}', expected '{expectedExactName}'.");
            }
            string sha256 = ComputeSha256Hex(bytes);
            return new MetadataParsedAssembly(actualName, bytes, peReader, md, sha256);
        }
        catch (BadImageFormatException ex)
        {
            peReader?.Dispose();
            throw new ValhallaAuditViolationException(
                $"Malformed PE/CLI image in '{Path.GetFileName(pathForError)}': {ex.Message}", ex);
        }
        catch
        {
            peReader?.Dispose();
            throw;
        }
    }

    private static Dictionary<string, List<string>> BuildDiskDllIndexForPreHash(string baseDir)
    {
        var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(baseDir, "*.dll", SearchOption.TopDirectoryOnly))
        {
            string stem = Path.GetFileNameWithoutExtension(file);
            if (!index.TryGetValue(stem, out List<string> list))
            {
                list = new List<string>(1);
                index.Add(stem, list);
            }
            list.Add(stem);
        }
        return index;
    }

    private static string ResolveSafeSiblingPathForPreHash(
        string baseDir,
        string refName,
        Dictionary<string, List<string>> diskDllIndex)
    {
        if (IsInvalidAssemblyNameForPreHash(refName))
        {
            throw new ValhallaAuditViolationException($"Sibling assembly name '{refName}' contains invalid characters.");
        }

        string candidate = Path.GetFullPath(Path.Combine(baseDir, refName + ".dll"));
        string candidateDir = Path.GetFullPath(Path.GetDirectoryName(candidate) ?? string.Empty);
        if (!string.Equals(candidateDir, baseDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new ValhallaAuditViolationException($"Sibling assembly '{refName}' escaped base directory.");
        }

        if (!diskDllIndex.TryGetValue(refName, out List<string> matches) || matches.Count == 0)
        {
            throw new ValhallaAuditViolationException($"Missing sibling assembly '{refName}.dll' in submission directory.");
        }

        if (matches.Count > 1)
        {
            throw new ValhallaAuditViolationException(
                $"Multiple sibling DLL files on disk collide case-insensitively with '{refName}.dll'.");
        }

        if (!string.Equals(matches[0], refName, StringComparison.Ordinal))
        {
            throw new ValhallaAuditViolationException(
                $"Sibling DLL filename on disk '{matches[0]}.dll' does not match AssemblyReference '{refName}' by exact Ordinal casing.");
        }

        return candidate;
    }

    private static bool IsInvalidAssemblyNameForPreHash(string name)
    {
        return name.IndexOf('/') >= 0 ||
               name.IndexOf('\\') >= 0 ||
               name.IndexOf(':') >= 0 ||
               name.IndexOf('\0') >= 0 ||
               name.IndexOf(',') >= 0 ||
               name.IndexOf('=') >= 0 ||
               name.IndexOf('"') >= 0 ||
               name.IndexOf('\'') >= 0 ||
               name.Contains("..", StringComparison.Ordinal);
    }

    private static string ComputeBundleSourceSha256(MetadataParsedAssembly mainAsm, List<MetadataParsedAssembly> sortedSiblings)
    {
        if (sortedSiblings.Count == 0)
        {
            return mainAsm.Sha256;
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(Encoding.ASCII.GetBytes("valhalla.bundle.v1\0"));
        AppendAssemblyFrame(hasher, mainAsm);
        for (int i = 0; i < sortedSiblings.Count; i++)
        {
            AppendAssemblyFrame(hasher, sortedSiblings[i]);
        }
        return ToLowerHex(hasher.GetHashAndReset());
    }

    private static void AppendAssemblyFrame(IncrementalHash hasher, MetadataParsedAssembly asm)
    {
        int utf8NameLen = Encoding.UTF8.GetByteCount(asm.Name);
        string frame = string.Format(
            CultureInfo.InvariantCulture,
            "{0}:{1}:{2}:{3}\n",
            utf8NameLen,
            asm.Name,
            asm.Bytes.Length,
            asm.Sha256);
        hasher.AppendData(Encoding.UTF8.GetBytes(frame));
    }

    private static string ComputeSha256Hex(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return ToLowerHex(sha.ComputeHash(bytes));
    }

    private static string ToLowerHex(byte[] hash)
    {
        var sb = new StringBuilder(hash.Length * 2);
        for (int i = 0; i < hash.Length; i++)
        {
            sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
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
