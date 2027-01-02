/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AquaSynth.Faust;

// Pure netstandard2.1 native-Faust voice engine shared by Unity SfxRouter and headless AudioRuntimeTests.
// Audio-thread contract (MixFrames): ZERO heap allocations, ZERO locks, ZERO libfaust compilation.
public sealed class AquaSynthVoiceEngine : IDisposable
{
    public const int MaxActiveVoices = 32;
    private const int CommandQueueSize = 128; // power of two
    private const int CommandQueueMask = CommandQueueSize - 1;
    private const int MaxScratchFrames = 2048;
    private const int MaxStealFadeFrames = 256; // power of two (~5.8 ms @ 44.1 kHz)
    private const int StealTailMask = MaxStealFadeFrames - 1;
    private const int ContinuousSlotCount = 5;
    private const int DisposeWaitBudgetMs = 40;
    private const int RetiredSweepPollMs = 100;

    private const int SlotEmpty = 0;
    private const int SlotWriting = 1;
    private const int SlotReady = 2;

    public enum ContinuousSlot
    {
        Thruster = 0,
        Rcs = 1,
        Warp = 2,
        Mining = 3,
        Tractor = 4
    }

    private sealed class CueSpec
    {
        public string PatchRelativePath;
        public float Trim;
        public float DurationSeconds;
        public int Polyphony;
    }

    private sealed class ContinuousSpec
    {
        public string PatchRelativePath;
        public float Trim;
        public string ControlPath;
        public float MinControl;
        public float MaxControl;
    }

    private sealed class CompiledCueBank
    {
        public readonly AquaSynthCompiledPatch OwnedPatch; // non-null only for hot-reloaded patches owned exclusively by this bank
        public readonly AquaSynthStreamingPatch[] Instances;
        public readonly float Trim;
        public readonly int DurationFrames;
        public int NextInstanceCursor;
        public long RetiredAtAudioGeneration;
        public int ActiveVoiceCount;

        public CompiledCueBank(AquaSynthCompiledPatch ownedPatch, AquaSynthStreamingPatch[] instances, float trim, int durationFrames)
        {
            OwnedPatch = ownedPatch;
            Instances = instances;
            Trim = trim;
            DurationFrames = durationFrames;
        }

        public void DisposeInstances()
        {
            if (Instances != null)
            {
                for (int i = 0; i < Instances.Length; i++)
                {
                    Instances[i]?.Dispose();
                }
            }
            OwnedPatch?.Dispose();
        }
    }

    private sealed class CompiledContinuousVoice
    {
        public readonly AquaSynthStreamingPatch Instance;
        public readonly IntPtr ControlZone;
        public readonly float Trim;
        public readonly float MinControl;
        public readonly float MaxControl;
        public float SmoothedGain;
        public float LastControl;
        public bool IsRunning;

        public CompiledContinuousVoice(AquaSynthStreamingPatch instance, IntPtr controlZone, float trim, float minControl, float maxControl)
        {
            Instance = instance;
            ControlZone = controlZone;
            Trim = Clamp(SanitizeFinite(trim, 0.4f), 0f, 2f);
            MinControl = SanitizeFinite(minControl, 0f);
            MaxControl = SanitizeFinite(maxControl, 1f);
            LastControl = float.NaN;
        }
    }

    private struct TriggerCommand
    {
        public int State; // 0 = empty, 1 = writing, 2 = ready
        public int CueIndex;
        public int ChannelIndex;
        public float Intensity;
        public float Pan;
    }

    private struct ActiveVoice
    {
        public bool Active;
        public bool HasRendered;
        public CompiledCueBank Bank;
        public AquaSynthStreamingPatch Instance;
        public int RemainingFrames;
        public int ChannelIndex;
        public float LeftGain;
        public float RightGain;
        public float SmoothedChannelGain;
        public long StartOrder;
    }

    private readonly struct QueuedCompileWork
    {
        public readonly Action Work;
        public readonly Action Cancel;

        public QueuedCompileWork(Action work, Action cancel)
        {
            Work = work;
            Cancel = cancel;
        }
    }

    private static readonly int CueCount = Enum.GetValues(typeof(SfxCue)).Length;

    private readonly int _sampleRate;
    private readonly float _continuousSampleAlpha;
    private readonly float _muteSampleAlpha;
    private readonly int _stealFadeFrames;
    private readonly string _patchesDirectory;
    private readonly string _manifestPath;
    private readonly AquaSynthNativeOptions _nativeOptions;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();

    private const int CompileWorkerStackBytes = 16 * 1024 * 1024;

    // Shared compiler & owned factories (accessed ONLY on dedicated 16 MiB compile worker + FinalizeNativeResources).
    private readonly object _compileGate = new object();
    private readonly object _workQueueLock = new object();
    private readonly Queue<QueuedCompileWork> _workQueue = new Queue<QueuedCompileWork>();
    private Thread _compileThread;
    private bool _compileWorkerStop;
    private int _compileWorkerActive;
    private AquaSynthPatchCompiler _compiler;
    private readonly Dictionary<string, AquaSynthCompiledPatch> _sharedFactories = new Dictionary<string, AquaSynthCompiledPatch>(StringComparer.OrdinalIgnoreCase);
    private readonly List<CompiledCueBank> _retiredBanks = new List<CompiledCueBank>();
    private int _retiredBankCount;
    private int _hotReloadRevision;

    // Single-consumer MixFrames guard (0 = idle, 1 = active). Doubles as the Dekker gate against Dispose().
    private int _mixActive;
    private int _cleanupClaimed;
    private int _cleanupFinalized;

    // Lock-free published state read by audio thread.
    private readonly int[] _authoredMask = new int[CueCount];
    private readonly int[] _unauthoredCounts = new int[CueCount];
    private readonly CompiledCueBank[] _cueBanks = new CompiledCueBank[CueCount];
    private readonly CompiledContinuousVoice[] _continuousVoices = new CompiledContinuousVoice[ContinuousSlotCount];

    // Lock-free MPSC slot pool (per-slot state machine: eliminates producer-preemption HOL blocking).
    private readonly TriggerCommand[] _commandQueue = new TriggerCommand[CommandQueueSize];
    private int _queueWriteHint;
    private int _queueReadCursor;
    private int _pendingSlotCount;
    private long _droppedTriggerCount;
    private long _consumedTriggerCount;
    private long _faultedVoiceCount;
    private long _reentrantMixDropCount;

    // Audio-thread-only active voice pool, steal fade-out overlap-add ring, and pre-allocated pinned scratch buffers.
    private readonly ActiveVoice[] _activeVoices = new ActiveVoice[MaxActiveVoices];
    private readonly float[] _stealTailLeft = new float[MaxStealFadeFrames];
    private readonly float[] _stealTailRight = new float[MaxStealFadeFrames];
    private int _stealTailCursor;
    private int _stealTailRemaining;
    private long _voiceStartCounter;
    private long _audioGeneration;

    private readonly float[] _scratchLeft;
    private readonly float[] _scratchRight;
    private readonly IntPtr[] _scratchMonoPtrs;
    private readonly IntPtr[] _scratchStereoPtrs;
    private GCHandle _scratchLeftHandle;
    private GCHandle _scratchRightHandle;
    private GCHandle _scratchMonoPtrsHandle;
    private GCHandle _scratchStereoPtrsHandle;

    // Lock-free flight continuous targets (written by main/sim thread, read by audio thread).
    private readonly float[] _continuousTargets = new float[ContinuousSlotCount];
    private int _continuousPaused;
    private int _continuousTimeoutFrames;
    private long _continuousLeaseDeadlineFrame;
    private long _mixedFrames;

    // Lock-free channel gain settings (Master * Channel) and mute flag.
    private readonly float[] _channelGains = new float[] { 1f, 1f, 1f, 1f };
    private int _muted;

    private readonly CueSpec[] _manifestCues = new CueSpec[CueCount];
    private readonly ContinuousSpec[] _manifestContinuous = new ContinuousSpec[ContinuousSlotCount];

    private int _compiledCueCount;
    private int _compiledContinuousCount;
    private int _failedCompileCount;
    private string _lastError;
    private int _disposed;

    public Task InitialCompilationTask { get; private set; }
    public int SampleRate => _sampleRate;
    public int CompiledCueCount => Volatile.Read(ref _compiledCueCount);
    public int CompiledContinuousCount => Volatile.Read(ref _compiledContinuousCount);
    public int FailedCompileCount => Volatile.Read(ref _failedCompileCount);
    public string LastError => Volatile.Read(ref _lastError);
    public long DroppedTriggerCount => Interlocked.Read(ref _droppedTriggerCount);
    internal long ConsumedTriggerCount => Interlocked.Read(ref _consumedTriggerCount);
    public long FaultedVoiceCount => Interlocked.Read(ref _faultedVoiceCount);
    public long ReentrantMixDropCount => Interlocked.Read(ref _reentrantMixDropCount);
    internal int RetiredBankCount => Volatile.Read(ref _retiredBankCount);
    internal bool IsCleanupFinalized => Volatile.Read(ref _cleanupFinalized) != 0;
    public bool IsContinuousPaused => Volatile.Read(ref _continuousPaused) != 0;

    public AquaSynthVoiceEngine(
        int sampleRate,
        string patchesDirectory,
        string manifestPath,
        string faustHome = null,
        string faustLibraryPath = null,
        bool startBackgroundCompilation = true,
        float continuousTimeoutSeconds = 0f)
    {
        _sampleRate = sampleRate > 0 ? sampleRate : 44100;
        SetContinuousTimeoutSeconds(continuousTimeoutSeconds);
        _continuousSampleAlpha = 1f - (float)Math.Exp(-1.0 / (0.04 * _sampleRate));
        _muteSampleAlpha = 1f - (float)Math.Exp(-1.0 / (0.008 * _sampleRate));
        int targetStealFrames = (int)(0.004f * _sampleRate);
        _stealFadeFrames = targetStealFrames < 32 ? 32 : (targetStealFrames > MaxStealFadeFrames ? MaxStealFadeFrames : targetStealFrames);

        _patchesDirectory = patchesDirectory ?? string.Empty;
        _manifestPath = manifestPath ?? string.Empty;
        _nativeOptions = new AquaSynthNativeOptions(
            SampleRate: _sampleRate,
            FaustHome: string.IsNullOrEmpty(faustHome) ? null : faustHome,
            FaustLibraryPath: string.IsNullOrEmpty(faustLibraryPath) ? null : faustLibraryPath);

        _scratchLeft = new float[MaxScratchFrames];
        _scratchRight = new float[MaxScratchFrames];
        _scratchLeftHandle = GCHandle.Alloc(_scratchLeft, GCHandleType.Pinned);
        _scratchRightHandle = GCHandle.Alloc(_scratchRight, GCHandleType.Pinned);

        _scratchMonoPtrs = new IntPtr[] { _scratchLeftHandle.AddrOfPinnedObject() };
        _scratchStereoPtrs = new IntPtr[] { _scratchLeftHandle.AddrOfPinnedObject(), _scratchRightHandle.AddrOfPinnedObject() };
        _scratchMonoPtrsHandle = GCHandle.Alloc(_scratchMonoPtrs, GCHandleType.Pinned);
        _scratchStereoPtrsHandle = GCHandle.Alloc(_scratchStereoPtrs, GCHandleType.Pinned);

        LoadManifest();

        if (startBackgroundCompilation)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            InitialCompilationTask = tcs.Task;
            if (!EnqueueCompileWork(
                () =>
                {
                    try
                    {
                        CompileAllManifestPatches(_cts.Token);
                    }
                    finally
                    {
                        tcs.TrySetResult(true);
                    }
                },
                () => tcs.TrySetResult(true)))
            {
                tcs.TrySetResult(true);
            }
        }
        else
        {
            InitialCompilationTask = Task.CompletedTask;
        }
    }

    public void ApplyAudioSettings(PlayerAudioSettings settings)
    {
        if (settings == null) return;
        ApplyAudioSettings(
            settings.MasterVolume,
            settings.EffectsVolume,
            settings.UiVolume,
            settings.AlertsVolume,
            settings.AmbienceVolume,
            settings.Muted);
    }

    public void ApplyAudioSettings(float master, float effects, float ui, float alerts, float ambience, bool muted)
    {
        float m = Clamp01(master);
        Volatile.Write(ref _channelGains[(int)SfxChannel.Effects], m * Clamp01(effects));
        Volatile.Write(ref _channelGains[(int)SfxChannel.Ui], m * Clamp01(ui));
        Volatile.Write(ref _channelGains[(int)SfxChannel.Alerts], m * Clamp01(alerts));
        Volatile.Write(ref _channelGains[(int)SfxChannel.Ambience], m * Clamp01(ambience));
        Volatile.Write(ref _muted, muted ? 1 : 0);
    }

    public void ImportPreAttachCounts(IReadOnlyDictionary<SfxCue, int> counts)
    {
        if (counts == null) return;
        foreach (var pair in counts)
        {
            int idx = (int)pair.Key;
            if (idx >= 0 && idx < CueCount && pair.Value > 0 && Volatile.Read(ref _authoredMask[idx]) == 0)
            {
                Interlocked.Add(ref _unauthoredCounts[idx], pair.Value);
            }
        }
    }

    public IReadOnlyDictionary<SfxCue, int> GetUnauthoredCounts()
    {
        var result = new Dictionary<SfxCue, int>();
        for (int i = 0; i < CueCount; i++)
        {
            int count = Volatile.Read(ref _unauthoredCounts[i]);
            if (count > 0)
            {
                result[(SfxCue)i] = count;
            }
        }
        return result;
    }

    public bool IsCueAuthored(SfxCue cue)
    {
        int idx = (int)cue;
        return idx >= 0 && idx < CueCount && Volatile.Read(ref _authoredMask[idx]) != 0;
    }

    public bool IsCueReady(SfxCue cue)
    {
        int idx = (int)cue;
        return idx >= 0 && idx < CueCount && Volatile.Read(ref _cueBanks[idx]) != null;
    }

    public void Trigger(SfxCue cue, SfxChannel channel = SfxChannel.Effects, float intensity = 1f, float pan = 0f)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        int idx = (int)cue;
        if (idx < 0 || idx >= CueCount) return;

        if (Volatile.Read(ref _authoredMask[idx]) == 0)
        {
            Interlocked.Increment(ref _unauthoredCounts[idx]);
            return;
        }

        // Still compiling in background: silent no-op without logging or polluting UnauthoredCounts.
        if (Volatile.Read(ref _cueBanks[idx]) == null)
        {
            return;
        }

        int start = (Interlocked.Increment(ref _queueWriteHint) - 1) & CommandQueueMask;
        int claimedSlot = -1;
        for (int probe = 0; probe < CommandQueueSize; probe++)
        {
            int slot = (start + probe) & CommandQueueMask;
            if (Interlocked.CompareExchange(ref _commandQueue[slot].State, SlotWriting, SlotEmpty) == SlotEmpty)
            {
                claimedSlot = slot;
                break;
            }
        }

        if (claimedSlot < 0)
        {
            Interlocked.Increment(ref _droppedTriggerCount);
            return;
        }

        // Increment pending count strictly BEFORE publishing SlotReady so the consumer never skips a ready slot.
        Interlocked.Increment(ref _pendingSlotCount);
        _commandQueue[claimedSlot].CueIndex = idx;
        _commandQueue[claimedSlot].ChannelIndex = ClampChannel((int)channel);
        _commandQueue[claimedSlot].Intensity = Clamp(intensity, 0f, 2f);
        _commandQueue[claimedSlot].Pan = Clamp(pan, -1f, 1f);
        Volatile.Write(ref _commandQueue[claimedSlot].State, SlotReady);
    }

    public void SetContinuousPaused(bool paused)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Volatile.Write(ref _continuousPaused, paused ? 1 : 0);
    }

    public void SetContinuousTimeoutSeconds(float seconds)
    {
        if (!IsFinite(seconds) || seconds <= 0f)
        {
            Volatile.Write(ref _continuousTimeoutFrames, 0);
            Interlocked.Exchange(ref _continuousLeaseDeadlineFrame, long.MaxValue);
            return;
        }

        double frames = Math.Min((double)seconds * _sampleRate, int.MaxValue / 2);
        int clamped = frames < 1.0 ? 1 : (int)Math.Ceiling(frames);
        // Publish the fresh deadline BEFORE enabling _continuousTimeoutFrames so a concurrent audio thread
        // transitioning from disabled (0) -> enabled (>0) cannot observe a stale expired deadline.
        Interlocked.Exchange(ref _continuousLeaseDeadlineFrame, Interlocked.Read(ref _mixedFrames) + clamped);
        Volatile.Write(ref _continuousTimeoutFrames, clamped);
    }

    // Extends an active, non-expired continuous flight lease without altering voice targets, so slow-motion
    // modes (e.g. Tactical View where SimClock.Rate < 1 slows ticks) never pulse off and back on, while an
    // already-expired lease or zeroed voice stays strictly silent until a fresh SetContinuous() re-arms it.
    public void RefreshContinuousLease()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        int timeoutFrames = Volatile.Read(ref _continuousTimeoutFrames);
        if (timeoutFrames <= 0) return;
        bool anyActive = false;
        for (int s = 0; s < ContinuousSlotCount; s++)
        {
            if (Volatile.Read(ref _continuousTargets[s]) > 0f)
            {
                anyActive = true;
                break;
            }
        }
        if (!anyActive) return;

        while (true)
        {
            long now = Interlocked.Read(ref _mixedFrames);
            long cur = Interlocked.Read(ref _continuousLeaseDeadlineFrame);
            // Refuse to resurrect an already-expired lease; only a fresh SetContinuous() may re-arm it.
            if (now >= cur) return;
            long next = now + timeoutFrames;
            if (next <= cur) return;
            if (Interlocked.CompareExchange(ref _continuousLeaseDeadlineFrame, next, cur) == cur)
                return;
        }
    }

    public void SetContinuous(in FlightSfxState state)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        float thrust = Clamp01(state.ThrustIntensity);
        float rcs = Clamp01(state.RcsIntensity);
        float warp = Clamp01(state.WormholeWarp);
        float mining = state.MiningActive ? 1f : 0f;
        float tractor = state.TractorActive ? 1f : 0f;

        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Thruster], thrust);
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Rcs], rcs);
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Warp], warp);
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Mining], mining);
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Tractor], tractor);

        int timeoutFrames = Volatile.Read(ref _continuousTimeoutFrames);
        if (timeoutFrames > 0)
        {
            long nowFrames = Interlocked.Read(ref _mixedFrames);
            bool anyActive = thrust > 0f || rcs > 0f || warp > 0f || mining > 0f || tractor > 0f;
            Interlocked.Exchange(ref _continuousLeaseDeadlineFrame, anyActive ? nowFrames + timeoutFrames : nowFrames);
        }
    }

    // Compiles a new .aqua script off the audio thread (on the 16 MiB compile worker) and hot-swaps the cue atomically.
    public Task<bool> ReloadPatchAsync(
        SfxCue cue,
        string aquaScript,
        float trim = 0.7f,
        float durationSeconds = 0.5f,
        int polyphony = 2,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(aquaScript))
        {
            return Task.FromResult(false);
        }

        if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        int idx = (int)cue;
        if (idx < 0 || idx >= CueCount)
        {
            return Task.FromResult(false);
        }

        float safeTrim = Clamp(SanitizeFinite(trim, 0.7f), 0f, 2f);
        float safeDuration = SanitizeFinite(durationSeconds, 0.5f);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued = EnqueueCompileWork(
            () =>
            {
                try
                {
                    if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
                    {
                        tcs.TrySetResult(false);
                        return;
                    }

                    int revision = Interlocked.Increment(ref _hotReloadRevision);
                    string id = "hot_" + cue.ToString() + "_" + revision;
                    int voiceCount = polyphony < 1 ? 1 : (polyphony > 8 ? 8 : polyphony);

                    CompiledCueBank newBank;
                    lock (_compileGate)
                    {
                        if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
                        {
                            tcs.TrySetResult(false);
                            return;
                        }

                        if (_compiler == null) _compiler = new AquaSynthPatchCompiler(_nativeOptions);

                        if (!_compiler.TryCompileScript(new AquaSynthCompileIdentity(id, id, aquaScript, revision), out var compiled, out var error) || compiled == null)
                        {
                            Volatile.Write(ref _lastError, error ?? "Hot-reload compilation failed.");
                            Interlocked.Increment(ref _failedCompileCount);
                            tcs.TrySetResult(false);
                            return;
                        }

                        var instances = new AquaSynthStreamingPatch[voiceCount];
                        try
                        {
                            for (int i = 0; i < voiceCount; i++)
                            {
                                instances[i] = compiled.CreateStreamingPatch();
                            }
                        }
                        catch (Exception ex)
                        {
                            for (int i = 0; i < voiceCount; i++) instances[i]?.Dispose();
                            compiled.Dispose();
                            Volatile.Write(ref _lastError, ex.Message);
                            tcs.TrySetResult(false);
                            return;
                        }

                        int durationFrames = Math.Max(1, (int)(Math.Max(0.05f, safeDuration) * _sampleRate));
                        newBank = new CompiledCueBank(compiled, instances, safeTrim, durationFrames);
                    }

                    if (Volatile.Read(ref _disposed) != 0 || cancellationToken.IsCancellationRequested)
                    {
                        newBank.DisposeInstances();
                        tcs.TrySetResult(false);
                        return;
                    }

                    Volatile.Write(ref _authoredMask[idx], 1);
                    var previous = Interlocked.Exchange(ref _cueBanks[idx], newBank);
                    if (previous == null)
                    {
                        Interlocked.Increment(ref _compiledCueCount);
                    }
                    else
                    {
                        previous.RetiredAtAudioGeneration = Volatile.Read(ref _audioGeneration);
                        lock (_compileGate)
                        {
                            _retiredBanks.Add(previous);
                            SweepRetiredBanksLocked();
                        }
                        PulseCompileWorker();
                    }

                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _lastError, ex.Message);
                    tcs.TrySetResult(false);
                }
            },
            () => tcs.TrySetResult(false));

        if (!enqueued)
        {
            tcs.TrySetResult(false);
        }

        return tcs.Task;
    }

    // Deterministically sweeps any retired banks whose active voices have drained and whose audio generation passed.
    public int SweepRetiredBanks()
    {
        if (Volatile.Read(ref _disposed) != 0) return 0;
        lock (_compileGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return 0;
            SweepRetiredBanksLocked();
            return _retiredBanks.Count;
        }
    }

    private void PulseCompileWorker()
    {
        lock (_workQueueLock)
        {
            Monitor.Pulse(_workQueueLock);
        }
    }

    private bool EnqueueCompileWork(Action work, Action onCancel)
    {
        lock (_workQueueLock)
        {
            if (_compileWorkerStop || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (_compileThread == null)
            {
                Interlocked.Exchange(ref _compileWorkerActive, 1);
                _compileThread = new Thread(CompileWorkerLoop, CompileWorkerStackBytes)
                {
                    IsBackground = true,
                    Name = "AquaSynthCompileWorker"
                };
                _compileThread.Start();
            }

            _workQueue.Enqueue(new QueuedCompileWork(work, onCancel));
            Monitor.Pulse(_workQueueLock);
            return true;
        }
    }

    private void CompileWorkerLoop()
    {
        try
        {
            while (true)
            {
                QueuedCompileWork item = default;
                bool hasWork = false;
                bool shouldSweep = false;

                lock (_workQueueLock)
                {
                    while (_workQueue.Count == 0 && !_compileWorkerStop)
                    {
                        if (Volatile.Read(ref _retiredBankCount) > 0)
                        {
                            Monitor.Wait(_workQueueLock, RetiredSweepPollMs);
                            if (_workQueue.Count == 0 && !_compileWorkerStop)
                            {
                                shouldSweep = true;
                                break;
                            }
                        }
                        else
                        {
                            Monitor.Wait(_workQueueLock);
                        }
                    }

                    if (_workQueue.Count > 0)
                    {
                        item = _workQueue.Dequeue();
                        hasWork = true;
                    }
                    else if (_compileWorkerStop)
                    {
                        return;
                    }
                }

                if (shouldSweep)
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        lock (_compileGate)
                        {
                            if (Volatile.Read(ref _disposed) == 0)
                            {
                                SweepRetiredBanksLocked();
                            }
                        }
                    }
                    continue;
                }

                if (hasWork)
                {
                    try
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                        {
                            item.Cancel?.Invoke();
                        }
                        else
                        {
                            item.Work();
                        }
                    }
                    catch (Exception ex)
                    {
                        Volatile.Write(ref _lastError, ex.Message);
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _compileWorkerActive, 0);
            TryFinalizeDeferredCleanup(onAudioThread: false);
        }
    }

    // C2-continuous odd-symmetric 1-Lipschitz soft clipper: linear below knee (0.75), smooth rational saturation to +/-1.
    // Eliminates the -0.238 full-scale step discontinuity of gating Math.Tanh(s) at +/-1.0 and uses pure float math.
    internal static float SoftClip(float s)
    {
        if (!IsFinite(s)) return 0f;
        const float knee = 0.75f;
        const float headroom = 1f - knee;
        const float invHeadroom = 1f / headroom;
        float abs = s < 0f ? -s : s;
        if (abs <= knee) return s;
        float u = (abs - knee) * invHeadroom;
        float shaped = u >= 1e4f ? 1f : u / (float)Math.Sqrt(1f + u * u);
        float limited = knee + headroom * shaped;
        if (limited > 1f) limited = 1f;
        return s < 0f ? -limited : limited;
    }

    // Audio-thread render entry point. Strictly ZERO allocations, ZERO locks, ZERO compilation, single-consumer only.
    public void MixFrames(float[] interleaved, int channels)
    {
        if (interleaved == null || channels <= 0) return;
        int totalFrames = interleaved.Length / channels;
        if (totalFrames <= 0) return;

        // Clear buffer first so Unity's OnAudioFilterRead never leaks stale data.
        Array.Clear(interleaved, 0, interleaved.Length);

        // Enforce non-reentrant single-consumer ownership (protects scratch buffers, voice pool, and _audioGeneration UAF fence).
        if (Interlocked.CompareExchange(ref _mixActive, 1, 0) != 0)
        {
            Interlocked.Increment(ref _reentrantMixDropCount);
            return;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            bool muted = Volatile.Read(ref _muted) != 0;
            DrainTriggerCommands(muted);

            int frameOffset = 0;
            while (frameOffset < totalFrames)
            {
                int chunk = totalFrames - frameOffset;
                if (chunk > MaxScratchFrames) chunk = MaxScratchFrames;

                MixStealTail(interleaved, channels, frameOffset, chunk);
                MixOneShotVoices(interleaved, channels, frameOffset, chunk, muted);
                MixContinuousVoices(interleaved, channels, frameOffset, chunk, muted);

                Interlocked.Add(ref _mixedFrames, chunk);
                frameOffset += chunk;
            }

            // C2-continuous soft limiter guaranteeing finite, bounded [-1, 1] PCM with no cliff at +/-1.0.
            for (int i = 0; i < interleaved.Length; i++)
            {
                interleaved[i] = SoftClip(interleaved[i]);
            }

            Interlocked.Increment(ref _audioGeneration);
        }
        finally
        {
            Interlocked.Exchange(ref _mixActive, 0);
            TryFinalizeDeferredCleanup(onAudioThread: true);
        }
    }

    private void DrainTriggerCommands(bool muted)
    {
        if (Volatile.Read(ref _pendingSlotCount) <= 0)
        {
            return;
        }

        int startCursor = _queueReadCursor;
        int lastConsumedSlot = -1;

        for (int i = 0; i < CommandQueueSize; i++)
        {
            int slot = (startCursor + i) & CommandQueueMask;
            if (Volatile.Read(ref _commandQueue[slot].State) != SlotReady)
            {
                // Slot is either Empty or Writing (preempted producer): skip without HOL-blocking ready slots behind it.
                continue;
            }

            int cueIndex = _commandQueue[slot].CueIndex;
            int channelIndex = _commandQueue[slot].ChannelIndex;
            float intensity = _commandQueue[slot].Intensity;
            float pan = _commandQueue[slot].Pan;
            Volatile.Write(ref _commandQueue[slot].State, SlotEmpty);
            int remainingPending = Interlocked.Decrement(ref _pendingSlotCount);
            Interlocked.Increment(ref _consumedTriggerCount);
            lastConsumedSlot = slot;

            var bank = Volatile.Read(ref _cueBanks[cueIndex]);
            if (bank != null && bank.Instances != null && bank.Instances.Length > 0)
            {
                StartOneShotVoice(bank, channelIndex, intensity, pan, muted);
            }

            if (remainingPending <= 0)
            {
                break;
            }
        }

        if (lastConsumedSlot >= 0)
        {
            _queueReadCursor = (lastConsumedSlot + 1) & CommandQueueMask;
        }
    }

    private void StartOneShotVoice(CompiledCueBank bank, int channelIndex, float intensity, float pan, bool muted)
    {
        int instanceIdx = bank.NextInstanceCursor;
        bank.NextInstanceCursor = (instanceIdx + 1) % bank.Instances.Length;
        var instance = bank.Instances[instanceIdx];
        if (instance == null) return;

        // Ensure no other active voice slot currently references this same streaming instance.
        int voiceSlot = -1;
        int oldestSlot = 0;
        long oldestOrder = long.MaxValue;
        for (int v = 0; v < MaxActiveVoices; v++)
        {
            if (_activeVoices[v].Active && ReferenceEquals(_activeVoices[v].Instance, instance))
            {
                CaptureStealFadeOut(in _activeVoices[v]);
                ReleaseActiveVoice(v);
                voiceSlot = v;
            }
            else if (!_activeVoices[v].Active && voiceSlot < 0)
            {
                voiceSlot = v;
            }

            if (_activeVoices[v].Active && _activeVoices[v].StartOrder < oldestOrder)
            {
                oldestOrder = _activeVoices[v].StartOrder;
                oldestSlot = v;
            }
        }

        if (voiceSlot < 0)
        {
            voiceSlot = oldestSlot;
            if (_activeVoices[voiceSlot].Active)
            {
                CaptureStealFadeOut(in _activeVoices[voiceSlot]);
                ReleaseActiveVoice(voiceSlot);
            }
        }

        Interlocked.Increment(ref bank.ActiveVoiceCount);
        instance.Reset();

        float angle = (pan + 1f) * 0.25f * (float)Math.PI;
        float baseGain = intensity * bank.Trim;
        float initialChannelGain = muted ? 0f : Volatile.Read(ref _channelGains[channelIndex]);
        _activeVoices[voiceSlot].Active = true;
        _activeVoices[voiceSlot].HasRendered = false;
        _activeVoices[voiceSlot].Bank = bank;
        _activeVoices[voiceSlot].Instance = instance;
        _activeVoices[voiceSlot].RemainingFrames = bank.DurationFrames;
        _activeVoices[voiceSlot].ChannelIndex = channelIndex;
        _activeVoices[voiceSlot].LeftGain = baseGain * (float)Math.Cos(angle);
        _activeVoices[voiceSlot].RightGain = baseGain * (float)Math.Sin(angle);
        _activeVoices[voiceSlot].SmoothedChannelGain = initialChannelGain;
        _activeVoices[voiceSlot].StartOrder = ++_voiceStartCounter;
    }

    private void CaptureStealFadeOut(in ActiveVoice stolen)
    {
        if (!stolen.Active || !stolen.HasRendered || stolen.Instance == null || stolen.RemainingFrames <= 0)
        {
            return;
        }

        float chGain = stolen.SmoothedChannelGain;
        if (!IsFinite(chGain) || chGain <= 1e-5f)
        {
            return;
        }

        int fadeFrames = stolen.RemainingFrames < _stealFadeFrames ? stolen.RemainingFrames : _stealFadeFrames;
        if (fadeFrames <= 0) return;

        bool isStereo = stolen.Instance.OutputCount >= 2;
        IntPtr outPtrs = isStereo
            ? _scratchStereoPtrsHandle.AddrOfPinnedObject()
            : _scratchMonoPtrsHandle.AddrOfPinnedObject();

        stolen.Instance.ProcessBlock(fadeFrames, IntPtr.Zero, outPtrs);
        if (HasNonFiniteScratch(fadeFrames, isStereo))
        {
            Interlocked.Increment(ref _faultedVoiceCount);
            stolen.Instance.Reset();
            return;
        }

        float lGain = stolen.LeftGain * chGain;
        float rGain = stolen.RightGain * chGain;
        if (!IsFinite(lGain) || !IsFinite(rGain)) return;

        float invFade = 1f / fadeFrames;
        for (int f = 0; f < fadeFrames; f++)
        {
            float env = (fadeFrames - f) * invFade;
            float l = _scratchLeft[f];
            float r = isStereo ? _scratchRight[f] : l;
            int idx = (_stealTailCursor + f) & StealTailMask;
            _stealTailLeft[idx] += l * lGain * env;
            _stealTailRight[idx] += r * rGain * env;
        }

        if (fadeFrames > _stealTailRemaining)
        {
            _stealTailRemaining = fadeFrames;
        }
    }

    private void MixStealTail(float[] interleaved, int channels, int frameOffset, int chunkFrames)
    {
        if (_stealTailRemaining <= 0) return;
        int count = _stealTailRemaining < chunkFrames ? _stealTailRemaining : chunkFrames;
        if (channels == 1)
        {
            for (int f = 0; f < count; f++)
            {
                int idx = (_stealTailCursor + f) & StealTailMask;
                interleaved[frameOffset + f] += 0.5f * (_stealTailLeft[idx] + _stealTailRight[idx]);
                _stealTailLeft[idx] = 0f;
                _stealTailRight[idx] = 0f;
            }
        }
        else
        {
            int baseIdx = frameOffset * channels;
            for (int f = 0; f < count; f++)
            {
                int idx = (_stealTailCursor + f) & StealTailMask;
                interleaved[baseIdx] += _stealTailLeft[idx];
                interleaved[baseIdx + 1] += _stealTailRight[idx];
                _stealTailLeft[idx] = 0f;
                _stealTailRight[idx] = 0f;
                baseIdx += channels;
            }
        }

        _stealTailCursor = (_stealTailCursor + count) & StealTailMask;
        _stealTailRemaining -= count;
    }

    private void ReleaseActiveVoice(int voiceSlot)
    {
        var oldBank = _activeVoices[voiceSlot].Bank;
        _activeVoices[voiceSlot].Active = false;
        _activeVoices[voiceSlot].HasRendered = false;
        _activeVoices[voiceSlot].Instance = null;
        _activeVoices[voiceSlot].Bank = null;
        if (oldBank != null)
        {
            Interlocked.Decrement(ref oldBank.ActiveVoiceCount);
        }
    }

    private void MixOneShotVoices(float[] interleaved, int channels, int frameOffset, int chunkFrames, bool muted)
    {
        for (int v = 0; v < MaxActiveVoices; v++)
        {
            if (!_activeVoices[v].Active) continue;

            var instance = _activeVoices[v].Instance;
            if (instance == null)
            {
                ReleaseActiveVoice(v);
                continue;
            }

            int framesToRender = _activeVoices[v].RemainingFrames < chunkFrames
                ? _activeVoices[v].RemainingFrames
                : chunkFrames;

            if (framesToRender <= 0)
            {
                ReleaseActiveVoice(v);
                continue;
            }

            float targetChannelGain = muted ? 0f : Volatile.Read(ref _channelGains[_activeVoices[v].ChannelIndex]);
            float curChannelGain = _activeVoices[v].SmoothedChannelGain;

            // Voice is already completely silent (e.g. triggered while muted or faded down to zero): advance timer without DSP cost.
            if (curChannelGain < 1e-5f && targetChannelGain < 1e-5f)
            {
                _activeVoices[v].SmoothedChannelGain = 0f;
                _activeVoices[v].RemainingFrames -= framesToRender;
                if (_activeVoices[v].RemainingFrames <= 0)
                {
                    ReleaseActiveVoice(v);
                }
                continue;
            }

            bool isStereo = instance.OutputCount >= 2;
            IntPtr outPtrs = isStereo
                ? _scratchStereoPtrsHandle.AddrOfPinnedObject()
                : _scratchMonoPtrsHandle.AddrOfPinnedObject();

            instance.ProcessBlock(framesToRender, IntPtr.Zero, outPtrs);

            if (HasNonFiniteScratch(framesToRender, isStereo))
            {
                Interlocked.Increment(ref _faultedVoiceCount);
                instance.Reset();
                ReleaseActiveVoice(v);
                continue;
            }

            float lBase = _activeVoices[v].LeftGain;
            float rBase = _activeVoices[v].RightGain;
            if (IsFinite(lBase) && IsFinite(rBase))
            {
                AccumulateScratchRamped(
                    interleaved,
                    channels,
                    frameOffset,
                    framesToRender,
                    isStereo,
                    lBase,
                    rBase,
                    ref _activeVoices[v].SmoothedChannelGain,
                    targetChannelGain,
                    _muteSampleAlpha);
                _activeVoices[v].HasRendered = true;
            }

            if (_activeVoices[v].SmoothedChannelGain < 1e-5f && targetChannelGain < 1e-5f)
            {
                _activeVoices[v].SmoothedChannelGain = 0f;
            }

            _activeVoices[v].RemainingFrames -= framesToRender;
            if (_activeVoices[v].RemainingFrames <= 0)
            {
                ReleaseActiveVoice(v);
            }
        }
    }

    private void MixContinuousVoices(float[] interleaved, int channels, int frameOffset, int chunkFrames, bool muted)
    {
        bool continuousPaused = Volatile.Read(ref _continuousPaused) != 0;
        bool continuousExpired = false;
        int timeoutFrames = Volatile.Read(ref _continuousTimeoutFrames);
        if (timeoutFrames > 0)
        {
            long mixedFrames = Interlocked.Read(ref _mixedFrames);
            long deadline = Interlocked.Read(ref _continuousLeaseDeadlineFrame);
            if (mixedFrames >= deadline)
            {
                continuousExpired = true;
            }
        }

        bool silenced = muted || continuousPaused || continuousExpired;
        float effectsGain = silenced ? 0f : Volatile.Read(ref _channelGains[(int)SfxChannel.Effects]);
        float sampleAlpha = (muted || continuousPaused) ? _muteSampleAlpha : _continuousSampleAlpha;

        for (int s = 0; s < ContinuousSlotCount; s++)
        {
            var voice = Volatile.Read(ref _continuousVoices[s]);
            if (voice == null || voice.Instance == null) continue;

            float targetIntensity = silenced ? 0f : Volatile.Read(ref _continuousTargets[s]);
            float targetGain = targetIntensity * voice.Trim * effectsGain;
            if (!IsFinite(targetGain)) targetGain = 0f;

            if (voice.SmoothedGain < 1e-4f && targetGain < 1e-4f)
            {
                voice.SmoothedGain = 0f;
                if (voice.IsRunning)
                {
                    voice.Instance.Reset();
                    voice.LastControl = float.NaN;
                    voice.IsRunning = false;
                }
                continue;
            }

            if (voice.ControlZone != IntPtr.Zero)
            {
                float controlValue = voice.MinControl + (voice.MaxControl - voice.MinControl) * targetIntensity;
                if (IsFinite(controlValue) && controlValue != voice.LastControl)
                {
                    voice.Instance.SetControlDirect(voice.ControlZone, controlValue);
                    voice.LastControl = controlValue;
                }
            }

            bool isStereo = voice.Instance.OutputCount >= 2;
            IntPtr outPtrs = isStereo
                ? _scratchStereoPtrsHandle.AddrOfPinnedObject()
                : _scratchMonoPtrsHandle.AddrOfPinnedObject();

            voice.Instance.ProcessBlock(chunkFrames, IntPtr.Zero, outPtrs);

            if (HasNonFiniteScratch(chunkFrames, isStereo))
            {
                Interlocked.Increment(ref _faultedVoiceCount);
                voice.Instance.Reset();
                voice.SmoothedGain = 0f;
                voice.LastControl = float.NaN;
                voice.IsRunning = false;
                continue;
            }

            voice.IsRunning = true;
            AccumulateScratchRamped(
                interleaved,
                channels,
                frameOffset,
                chunkFrames,
                isStereo,
                1f,
                1f,
                ref voice.SmoothedGain,
                targetGain,
                sampleAlpha);

            if (voice.SmoothedGain < 1e-4f && targetGain < 1e-4f)
            {
                voice.SmoothedGain = 0f;
                voice.Instance.Reset();
                voice.LastControl = float.NaN;
                voice.IsRunning = false;
            }
        }
    }

    private bool HasNonFiniteScratch(int frames, bool isStereo)
    {
        for (int f = 0; f < frames; f++)
        {
            if (!IsFinite(_scratchLeft[f])) return true;
        }
        if (isStereo)
        {
            for (int f = 0; f < frames; f++)
            {
                if (!IsFinite(_scratchRight[f])) return true;
            }
        }
        return false;
    }

    private void AccumulateScratchRamped(
        float[] interleaved,
        int channels,
        int frameOffset,
        int frames,
        bool isStereo,
        float leftScale,
        float rightScale,
        ref float smoothedGain,
        float targetGain,
        float sampleAlpha)
    {
        float g = IsFinite(smoothedGain) ? smoothedGain : 0f;
        bool constant = Math.Abs(targetGain - g) <= 1e-7f;

        if (channels == 1)
        {
            float monoScale = 0.5f * (leftScale + rightScale);
            if (constant)
            {
                g = targetGain;
                float gain = g * monoScale;
                for (int f = 0; f < frames; f++)
                {
                    float s = isStereo ? 0.5f * (_scratchLeft[f] + _scratchRight[f]) : _scratchLeft[f];
                    interleaved[frameOffset + f] += s * gain;
                }
            }
            else
            {
                for (int f = 0; f < frames; f++)
                {
                    g += (targetGain - g) * sampleAlpha;
                    float s = isStereo ? 0.5f * (_scratchLeft[f] + _scratchRight[f]) : _scratchLeft[f];
                    interleaved[frameOffset + f] += s * (g * monoScale);
                }
            }
            smoothedGain = g;
            return;
        }

        int baseIdx = frameOffset * channels;
        if (constant)
        {
            g = targetGain;
            float lGain = g * leftScale;
            float rGain = g * rightScale;
            for (int f = 0; f < frames; f++)
            {
                float l = _scratchLeft[f];
                float r = isStereo ? _scratchRight[f] : l;
                interleaved[baseIdx] += l * lGain;
                interleaved[baseIdx + 1] += r * rGain;
                baseIdx += channels;
            }
        }
        else
        {
            for (int f = 0; f < frames; f++)
            {
                g += (targetGain - g) * sampleAlpha;
                float l = _scratchLeft[f];
                float r = isStereo ? _scratchRight[f] : l;
                interleaved[baseIdx] += l * (g * leftScale);
                interleaved[baseIdx + 1] += r * (g * rightScale);
                baseIdx += channels;
            }
        }

        smoothedGain = g;
    }

    private void LoadManifest()
    {
        if (string.IsNullOrEmpty(_manifestPath) || !File.Exists(_manifestPath))
        {
            return;
        }

        try
        {
            string json = File.ReadAllText(_manifestPath);
            using (JsonDocument doc = JsonDocument.Parse(json))
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("cues", out var cuesObj) && cuesObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in cuesObj.EnumerateObject())
                    {
                        if (!Enum.TryParse<SfxCue>(prop.Name, false, out var cue))
                        {
                            continue;
                        }
                        int idx = (int)cue;
                        if (idx < 0 || idx >= CueCount) continue;

                        var el = prop.Value;
                        string patch = el.TryGetProperty("patch", out var p) ? p.GetString() : null;
                        if (string.IsNullOrEmpty(patch)) continue;

                        float trim = el.TryGetProperty("trim", out var t) ? SanitizeFinite((float)t.GetDouble(), 0.7f) : 0.7f;
                        float dur = el.TryGetProperty("duration", out var d) ? SanitizeFinite((float)d.GetDouble(), 0.45f) : 0.45f;
                        int poly = el.TryGetProperty("polyphony", out var po) ? po.GetInt32() : 2;

                        _manifestCues[idx] = new CueSpec
                        {
                            PatchRelativePath = patch,
                            Trim = Clamp(trim, 0f, 2f),
                            DurationSeconds = dur,
                            Polyphony = poly < 1 ? 1 : (poly > 8 ? 8 : poly)
                        };
                        Volatile.Write(ref _authoredMask[idx], 1);
                    }
                }

                if (root.TryGetProperty("continuous", out var contObj) && contObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in contObj.EnumerateObject())
                    {
                        if (!Enum.TryParse<ContinuousSlot>(prop.Name, false, out var slot))
                        {
                            continue;
                        }
                        var el = prop.Value;
                        string patch = el.TryGetProperty("patch", out var p) ? p.GetString() : null;
                        if (string.IsNullOrEmpty(patch)) continue;

                        float trim = el.TryGetProperty("trim", out var t) ? SanitizeFinite((float)t.GetDouble(), 0.4f) : 0.4f;
                        float minControl = el.TryGetProperty("minControl", out var mn) ? SanitizeFinite((float)mn.GetDouble(), 0f) : 0f;
                        float maxControl = el.TryGetProperty("maxControl", out var mx) ? SanitizeFinite((float)mx.GetDouble(), 1f) : 1f;

                        _manifestContinuous[(int)slot] = new ContinuousSpec
                        {
                            PatchRelativePath = patch,
                            Trim = Clamp(trim, 0f, 2f),
                            ControlPath = el.TryGetProperty("controlPath", out var cp) ? (cp.GetString() ?? string.Empty) : string.Empty,
                            MinControl = minControl,
                            MaxControl = maxControl
                        };
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastError, "Manifest load failed: " + ex.Message);
        }
    }

    private void CompileAllManifestPatches(CancellationToken ct)
    {
        for (int i = 0; i < CueCount; i++)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
            var spec = _manifestCues[i];
            if (spec == null) continue;

            AquaSynthCompiledPatch factory = GetOrCompilePatchFile(spec.PatchRelativePath, spec.DurationSeconds);
            if (factory == null) continue;

            var instances = new AquaSynthStreamingPatch[spec.Polyphony];
            try
            {
                for (int p = 0; p < spec.Polyphony; p++)
                {
                    instances[p] = factory.CreateStreamingPatch();
                }
            }
            catch (Exception ex)
            {
                for (int p = 0; p < spec.Polyphony; p++) instances[p]?.Dispose();
                Volatile.Write(ref _lastError, ex.Message);
                Interlocked.Increment(ref _failedCompileCount);
                continue;
            }

            int durationFrames = Math.Max(1, (int)(Math.Max(0.05f, spec.DurationSeconds) * _sampleRate));
            var bank = new CompiledCueBank(null, instances, Clamp(spec.Trim, 0f, 2f), durationFrames);
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                bank.DisposeInstances();
                return;
            }

            Volatile.Write(ref _cueBanks[i], bank);
            Interlocked.Increment(ref _compiledCueCount);
        }

        for (int s = 0; s < ContinuousSlotCount; s++)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
            var spec = _manifestContinuous[s];
            if (spec == null) continue;

            AquaSynthCompiledPatch factory = GetOrCompilePatchFile(spec.PatchRelativePath, 1.0f);
            if (factory == null) continue;

            AquaSynthStreamingPatch instance = null;
            try
            {
                instance = factory.CreateStreamingPatch();
                IntPtr controlZone = IntPtr.Zero;
                if (!string.IsNullOrEmpty(spec.ControlPath) &&
                    !TryResolveControlZone(instance, spec.ControlPath, out controlZone))
                {
                    Volatile.Write(
                        ref _lastError,
                        $"Continuous slot {(ContinuousSlot)s} ('{spec.PatchRelativePath}') failed to resolve controlPath '{spec.ControlPath}'.");
                }

                var voice = new CompiledContinuousVoice(instance, controlZone, Clamp(spec.Trim, 0f, 2f), spec.MinControl, spec.MaxControl);
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    instance.Dispose();
                    return;
                }

                Volatile.Write(ref _continuousVoices[s], voice);
                instance = null; // Ownership transferred to _continuousVoices[s].
                Interlocked.Increment(ref _compiledContinuousCount);
            }
            catch (Exception ex)
            {
                instance?.Dispose();
                Volatile.Write(ref _lastError, ex.Message);
                Interlocked.Increment(ref _failedCompileCount);
            }
        }
    }

    // Standard Faust OSC control paths start with '/' and include the root module box (e.g. "/thruster/rpm"),
    // whereas AquaSynth.Faust's FaustControlCollector strips boxStack[0] and registers module-relative paths ("rpm").
    // Try exact path first; only strip a single leading root-module segment when controlPath starts with '/'.
    private static bool TryResolveControlZone(AquaSynthStreamingPatch instance, string controlPath, out IntPtr controlZone)
    {
        if (instance.TryGetControlZone(controlPath, out controlZone) && controlZone != IntPtr.Zero)
        {
            return true;
        }

        if (controlPath.Length > 1 && controlPath[0] == '/')
        {
            string trimmed = controlPath.TrimStart('/');
            int slash = trimmed.IndexOf('/');
            if (slash > 0 && slash + 1 < trimmed.Length)
            {
                string withoutRoot = trimmed.Substring(slash + 1);
                if (instance.TryGetControlZone(withoutRoot, out controlZone) && controlZone != IntPtr.Zero)
                {
                    return true;
                }
            }
        }

        controlZone = IntPtr.Zero;
        return false;
    }

    private AquaSynthCompiledPatch GetOrCompilePatchFile(string relativePath, float durationSeconds)
    {
        lock (_compileGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return null;
            if (_sharedFactories.TryGetValue(relativePath, out var existing))
            {
                return existing;
            }

            string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.Combine(_patchesDirectory, normalized);
            if (!File.Exists(fullPath))
            {
                Volatile.Write(ref _lastError, "Patch file missing: " + fullPath);
                Interlocked.Increment(ref _failedCompileCount);
                return null;
            }

            if (_compiler == null) _compiler = new AquaSynthPatchCompiler(_nativeOptions);

            string text = File.ReadAllText(fullPath);
            string name = Path.GetFileNameWithoutExtension(fullPath);
            var identity = new AquaSynthCompileIdentity(relativePath, name, text, 0);

            AquaSynthCompiledPatch compiled;
            string error;
            bool ok;
            if (fullPath.EndsWith(".dsp", StringComparison.OrdinalIgnoreCase))
            {
                ok = _compiler.TryCompileSource(identity, text, Math.Max(0.25f, durationSeconds), out compiled, out error);
            }
            else
            {
                ok = _compiler.TryCompileScript(identity, out compiled, out error);
            }

            if (!ok || compiled == null)
            {
                Volatile.Write(ref _lastError, error ?? ("Failed to compile " + relativePath));
                Interlocked.Increment(ref _failedCompileCount);
                return null;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                compiled.Dispose();
                return null;
            }

            _sharedFactories[relativePath] = compiled;
            return compiled;
        }
    }

    private void SweepRetiredBanksLocked()
    {
        long currentGen = Volatile.Read(ref _audioGeneration);
        for (int i = _retiredBanks.Count - 1; i >= 0; i--)
        {
            var bank = _retiredBanks[i];
            if (Volatile.Read(ref bank.ActiveVoiceCount) == 0 &&
                currentGen >= bank.RetiredAtAudioGeneration + 2)
            {
                bank.DisposeInstances();
                _retiredBanks.RemoveAt(i);
            }
        }
        Volatile.Write(ref _retiredBankCount, _retiredBanks.Count);
    }

    private static int ClampChannel(int ch)
    {
        if (ch < 0) return 0;
        if (ch >= 4) return 0;
        return ch;
    }

    private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
    private static float SanitizeFinite(float v, float fallback) => IsFinite(v) ? v : fallback;
    private static float Clamp01(float v) => !IsFinite(v) ? 0f : (v < 0f ? 0f : (v > 1f ? 1f : v));
    private static float Clamp(float v, float min, float max) => !IsFinite(v) ? (min <= 0f && max >= 0f ? 0f : min) : (v < min ? min : (v > max ? max : v));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _cts.Cancel(); } catch { }

        Thread workerToJoin;
        List<Action> cancelledItems = null;
        lock (_workQueueLock)
        {
            _compileWorkerStop = true;
            while (_workQueue.Count > 0)
            {
                var queued = _workQueue.Dequeue();
                if (queued.Cancel != null)
                {
                    if (cancelledItems == null) cancelledItems = new List<Action>();
                    cancelledItems.Add(queued.Cancel);
                }
            }
            workerToJoin = _compileThread;
            Monitor.PulseAll(_workQueueLock);
        }

        if (cancelledItems != null)
        {
            for (int i = 0; i < cancelledItems.Count; i++)
            {
                try { cancelledItems[i](); } catch { }
            }
        }

        // Bounded wait so main-thread shutdown/OnDestroy never hangs indefinitely on native libfaust compiles or stuck audio.
        // If either the compile worker or an audio callback is still active after the budget, the last active participant
        // runs FinalizeNativeResources() automatically via TryFinalizeDeferredCleanup().
        int deadline = Environment.TickCount + DisposeWaitBudgetMs;
        if (workerToJoin != null && workerToJoin != Thread.CurrentThread)
        {
            int remaining = deadline - Environment.TickCount;
            if (remaining > 0)
            {
                workerToJoin.Join(remaining);
            }
        }

        var spin = new SpinWait();
        while (Volatile.Read(ref _mixActive) != 0 && (deadline - Environment.TickCount) > 0)
        {
            spin.SpinOnce();
        }

        TryFinalizeDeferredCleanup(onAudioThread: false);
    }

    private void TryFinalizeDeferredCleanup(bool onAudioThread)
    {
        if (Volatile.Read(ref _disposed) == 0) return;
        if (Volatile.Read(ref _compileWorkerActive) != 0) return;
        if (Volatile.Read(ref _mixActive) != 0) return;
        if (Interlocked.CompareExchange(ref _cleanupClaimed, 1, 0) != 0) return;

        if (onAudioThread)
        {
            ThreadPool.QueueUserWorkItem(_ => FinalizeNativeResources());
        }
        else
        {
            FinalizeNativeResources();
        }
    }

    private void FinalizeNativeResources()
    {
        try
        {
            lock (_compileGate)
            {
                for (int v = 0; v < MaxActiveVoices; v++)
                {
                    _activeVoices[v] = default;
                }

                Array.Clear(_stealTailLeft, 0, _stealTailLeft.Length);
                Array.Clear(_stealTailRight, 0, _stealTailRight.Length);
                _stealTailRemaining = 0;
                _stealTailCursor = 0;

                for (int i = 0; i < CueCount; i++)
                {
                    var bank = Interlocked.Exchange(ref _cueBanks[i], null);
                    bank?.DisposeInstances();
                }

                for (int s = 0; s < ContinuousSlotCount; s++)
                {
                    var voice = Interlocked.Exchange(ref _continuousVoices[s], null);
                    voice?.Instance?.Dispose();
                }

                for (int i = 0; i < _retiredBanks.Count; i++)
                {
                    _retiredBanks[i]?.DisposeInstances();
                }
                _retiredBanks.Clear();
                Volatile.Write(ref _retiredBankCount, 0);

                foreach (var factory in _sharedFactories.Values)
                {
                    factory?.Dispose();
                }
                _sharedFactories.Clear();

                _compiler?.Dispose();
                _compiler = null;
            }

            if (_scratchMonoPtrsHandle.IsAllocated) _scratchMonoPtrsHandle.Free();
            if (_scratchStereoPtrsHandle.IsAllocated) _scratchStereoPtrsHandle.Free();
            if (_scratchLeftHandle.IsAllocated) _scratchLeftHandle.Free();
            if (_scratchRightHandle.IsAllocated) _scratchRightHandle.Free();

            try { _cts.Dispose(); } catch { }
        }
        finally
        {
            Volatile.Write(ref _cleanupFinalized, 1);
        }
    }
}
