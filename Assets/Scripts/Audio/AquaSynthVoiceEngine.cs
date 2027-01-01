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
    private const int ContinuousSlotCount = 5;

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

        public CompiledContinuousVoice(AquaSynthStreamingPatch instance, IntPtr controlZone, float trim, float minControl, float maxControl)
        {
            Instance = instance;
            ControlZone = controlZone;
            Trim = trim;
            MinControl = minControl;
            MaxControl = maxControl;
            LastControl = float.NaN;
        }
    }

    private struct TriggerCommand
    {
        public int Ready; // 0 = empty, 1 = populated
        public int CueIndex;
        public int ChannelIndex;
        public float Intensity;
        public float Pan;
    }

    private struct ActiveVoice
    {
        public bool Active;
        public CompiledCueBank Bank;
        public AquaSynthStreamingPatch Instance;
        public int RemainingFrames;
        public int ChannelIndex;
        public float LeftGain;
        public float RightGain;
        public long StartOrder;
    }

    private static readonly int CueCount = Enum.GetValues(typeof(SfxCue)).Length;

    private readonly int _sampleRate;
    private readonly string _patchesDirectory;
    private readonly string _manifestPath;
    private readonly AquaSynthNativeOptions _nativeOptions;
    private readonly CancellationTokenSource _cts = new CancellationTokenSource();

    private const int CompileWorkerStackBytes = 16 * 1024 * 1024;

    // Shared compiler & owned factories (accessed ONLY on dedicated 16 MiB compile worker + Dispose after Join).
    private readonly object _compileGate = new object();
    private readonly object _workQueueLock = new object();
    private readonly Queue<Action> _workQueue = new Queue<Action>();
    private Thread _compileThread;
    private bool _compileWorkerStop;
    private AquaSynthPatchCompiler _compiler;
    private readonly Dictionary<string, AquaSynthCompiledPatch> _sharedFactories = new Dictionary<string, AquaSynthCompiledPatch>(StringComparer.OrdinalIgnoreCase);
    private readonly List<CompiledCueBank> _retiredBanks = new List<CompiledCueBank>();
    private int _hotReloadRevision;
    private int _inFlightMixCount;

    // Lock-free published state read by audio thread.
    private readonly int[] _authoredMask = new int[CueCount];
    private readonly int[] _unauthoredCounts = new int[CueCount];
    private readonly CompiledCueBank[] _cueBanks = new CompiledCueBank[CueCount];
    private readonly CompiledContinuousVoice[] _continuousVoices = new CompiledContinuousVoice[ContinuousSlotCount];

    // Lock-free MPSC ring buffer for one-shot triggers.
    private readonly TriggerCommand[] _commandQueue = new TriggerCommand[CommandQueueSize];
    private int _queueWriteIndex;
    private int _queueReadIndex;

    // Audio-thread-only active voice pool and pre-allocated pinned scratch buffers.
    private readonly ActiveVoice[] _activeVoices = new ActiveVoice[MaxActiveVoices];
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

    // Lock-free channel gain settings (Master * Channel, or 0 if Muted).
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

    public AquaSynthVoiceEngine(
        int sampleRate,
        string patchesDirectory,
        string manifestPath,
        string faustHome = null,
        string faustLibraryPath = null,
        bool startBackgroundCompilation = true)
    {
        _sampleRate = sampleRate > 0 ? sampleRate : 44100;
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
            if (!EnqueueCompileWork(() =>
            {
                try
                {
                    CompileAllManifestPatches(_cts.Token);
                }
                finally
                {
                    tcs.TrySetResult(true);
                }
            }))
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

        int write;
        do
        {
            write = Volatile.Read(ref _queueWriteIndex);
            int read = Volatile.Read(ref _queueReadIndex);
            if ((uint)(write - read) >= CommandQueueSize)
            {
                return; // Queue full; drop trigger rather than overwriting or tearing an unconsumed slot.
            }
        }
        while (Interlocked.CompareExchange(ref _queueWriteIndex, write + 1, write) != write);

        int slot = write & CommandQueueMask;
        _commandQueue[slot].CueIndex = idx;
        _commandQueue[slot].ChannelIndex = ClampChannel((int)channel);
        _commandQueue[slot].Intensity = Clamp(intensity, 0f, 2f);
        _commandQueue[slot].Pan = Clamp(pan, -1f, 1f);
        Volatile.Write(ref _commandQueue[slot].Ready, 1);
    }

    public void SetContinuous(in FlightSfxState state)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Thruster], Clamp01(state.ThrustIntensity));
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Rcs], Clamp01(state.RcsIntensity));
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Warp], Clamp01(state.WormholeWarp));
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Mining], state.MiningActive ? 1f : 0f);
        Volatile.Write(ref _continuousTargets[(int)ContinuousSlot.Tractor], state.TractorActive ? 1f : 0f);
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

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool enqueued = EnqueueCompileWork(() =>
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

                    int durationFrames = Math.Max(1, (int)(Math.Max(0.05f, durationSeconds) * _sampleRate));
                    newBank = new CompiledCueBank(compiled, instances, Clamp(trim, 0f, 2f), durationFrames);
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
                }

                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, ex.Message);
                tcs.TrySetResult(false);
            }
        });

        if (!enqueued)
        {
            tcs.TrySetResult(false);
        }

        return tcs.Task;
    }

    private bool EnqueueCompileWork(Action work)
    {
        lock (_workQueueLock)
        {
            if (_compileWorkerStop || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (_compileThread == null)
            {
                _compileThread = new Thread(CompileWorkerLoop, CompileWorkerStackBytes)
                {
                    IsBackground = true,
                    Name = "AquaSynthCompileWorker"
                };
                _compileThread.Start();
            }

            _workQueue.Enqueue(work);
            Monitor.Pulse(_workQueueLock);
            return true;
        }
    }

    private void CompileWorkerLoop()
    {
        while (true)
        {
            Action work;
            lock (_workQueueLock)
            {
                while (_workQueue.Count == 0 && !_compileWorkerStop)
                {
                    Monitor.Wait(_workQueueLock);
                }

                if (_workQueue.Count == 0 && _compileWorkerStop)
                {
                    return;
                }

                work = _workQueue.Dequeue();
            }

            try
            {
                work();
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, ex.Message);
            }
        }
    }

    // Audio-thread render entry point. Strictly ZERO allocations, ZERO locks, ZERO compilation.
    public void MixFrames(float[] interleaved, int channels)
    {
        if (interleaved == null || channels <= 0) return;
        int totalFrames = interleaved.Length / channels;
        if (totalFrames <= 0) return;

        // Clear buffer first so Unity's OnAudioFilterRead never leaks stale data.
        Array.Clear(interleaved, 0, interleaved.Length);

        Interlocked.Increment(ref _inFlightMixCount);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Decrement(ref _inFlightMixCount);
            return;
        }

        try
        {
            DrainTriggerCommands();

            if (Volatile.Read(ref _muted) != 0)
            {
                AdvanceSilentVoices(totalFrames);
                Interlocked.Increment(ref _audioGeneration);
                return;
            }

            int frameOffset = 0;
            while (frameOffset < totalFrames)
            {
                int chunk = totalFrames - frameOffset;
                if (chunk > MaxScratchFrames) chunk = MaxScratchFrames;

                MixOneShotVoices(interleaved, channels, frameOffset, chunk);
                MixContinuousVoices(interleaved, channels, frameOffset, chunk);

                frameOffset += chunk;
            }

            // Soft limiter to guarantee finite, bounded [-1, 1] PCM output.
            for (int i = 0; i < interleaved.Length; i++)
            {
                float s = interleaved[i];
                if (float.IsNaN(s) || float.IsInfinity(s))
                {
                    interleaved[i] = 0f;
                }
                else if (s > 1f || s < -1f)
                {
                    interleaved[i] = (float)Math.Tanh(s);
                }
            }

            Interlocked.Increment(ref _audioGeneration);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightMixCount);
        }
    }

    private void DrainTriggerCommands()
    {
        int processed = 0;
        while (processed < CommandQueueSize)
        {
            int slot = _queueReadIndex & CommandQueueMask;
            if (Volatile.Read(ref _commandQueue[slot].Ready) == 0)
            {
                break;
            }

            int cueIndex = _commandQueue[slot].CueIndex;
            int channelIndex = _commandQueue[slot].ChannelIndex;
            float intensity = _commandQueue[slot].Intensity;
            float pan = _commandQueue[slot].Pan;
            Volatile.Write(ref _commandQueue[slot].Ready, 0);
            Volatile.Write(ref _queueReadIndex, _queueReadIndex + 1);
            processed++;

            var bank = Volatile.Read(ref _cueBanks[cueIndex]);
            if (bank == null || bank.Instances == null || bank.Instances.Length == 0)
            {
                continue;
            }

            int instanceIdx = bank.NextInstanceCursor;
            bank.NextInstanceCursor = (instanceIdx + 1) % bank.Instances.Length;
            var instance = bank.Instances[instanceIdx];
            if (instance == null) continue;

            // Ensure no other active voice slot currently references this same streaming instance.
            int voiceSlot = -1;
            int oldestSlot = 0;
            long oldestOrder = long.MaxValue;
            for (int v = 0; v < MaxActiveVoices; v++)
            {
                if (_activeVoices[v].Active && ReferenceEquals(_activeVoices[v].Instance, instance))
                {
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
                    ReleaseActiveVoice(voiceSlot);
                }
            }

            Interlocked.Increment(ref bank.ActiveVoiceCount);
            instance.Reset();

            float angle = (pan + 1f) * 0.25f * (float)Math.PI;
            float baseGain = intensity * bank.Trim;
            _activeVoices[voiceSlot].Active = true;
            _activeVoices[voiceSlot].Bank = bank;
            _activeVoices[voiceSlot].Instance = instance;
            _activeVoices[voiceSlot].RemainingFrames = bank.DurationFrames;
            _activeVoices[voiceSlot].ChannelIndex = channelIndex;
            _activeVoices[voiceSlot].LeftGain = baseGain * (float)Math.Cos(angle);
            _activeVoices[voiceSlot].RightGain = baseGain * (float)Math.Sin(angle);
            _activeVoices[voiceSlot].StartOrder = ++_voiceStartCounter;
        }
    }

    private void ReleaseActiveVoice(int voiceSlot)
    {
        var oldBank = _activeVoices[voiceSlot].Bank;
        _activeVoices[voiceSlot].Active = false;
        _activeVoices[voiceSlot].Instance = null;
        _activeVoices[voiceSlot].Bank = null;
        if (oldBank != null)
        {
            Interlocked.Decrement(ref oldBank.ActiveVoiceCount);
        }
    }

    private void AdvanceSilentVoices(int frames)
    {
        for (int v = 0; v < MaxActiveVoices; v++)
        {
            if (!_activeVoices[v].Active) continue;
            _activeVoices[v].RemainingFrames -= frames;
            if (_activeVoices[v].RemainingFrames <= 0)
            {
                ReleaseActiveVoice(v);
            }
        }
    }

    private void MixOneShotVoices(float[] interleaved, int channels, int frameOffset, int chunkFrames)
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

            bool isStereo = instance.OutputCount >= 2;
            IntPtr outPtrs = isStereo
                ? _scratchStereoPtrsHandle.AddrOfPinnedObject()
                : _scratchMonoPtrsHandle.AddrOfPinnedObject();

            instance.ProcessBlock(framesToRender, IntPtr.Zero, outPtrs);

            float channelGain = Volatile.Read(ref _channelGains[_activeVoices[v].ChannelIndex]);
            float lGain = _activeVoices[v].LeftGain * channelGain;
            float rGain = _activeVoices[v].RightGain * channelGain;

            AccumulateScratch(interleaved, channels, frameOffset, framesToRender, isStereo, lGain, rGain);

            _activeVoices[v].RemainingFrames -= framesToRender;
            if (_activeVoices[v].RemainingFrames <= 0)
            {
                ReleaseActiveVoice(v);
            }
        }
    }

    private void MixContinuousVoices(float[] interleaved, int channels, int frameOffset, int chunkFrames)
    {
        float effectsGain = Volatile.Read(ref _channelGains[(int)SfxChannel.Effects]);
        float alpha = 1f - (float)Math.Exp(-chunkFrames / (0.04f * _sampleRate));

        for (int s = 0; s < ContinuousSlotCount; s++)
        {
            var voice = Volatile.Read(ref _continuousVoices[s]);
            if (voice == null || voice.Instance == null) continue;

            float targetIntensity = Volatile.Read(ref _continuousTargets[s]);
            float targetGain = targetIntensity * voice.Trim * effectsGain;
            voice.SmoothedGain += (targetGain - voice.SmoothedGain) * alpha;

            if (voice.SmoothedGain < 1e-4f && targetGain < 1e-4f)
            {
                voice.SmoothedGain = 0f;
                continue;
            }

            if (voice.ControlZone != IntPtr.Zero)
            {
                float controlValue = voice.MinControl + (voice.MaxControl - voice.MinControl) * targetIntensity;
                if (controlValue != voice.LastControl)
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
            AccumulateScratch(interleaved, channels, frameOffset, chunkFrames, isStereo, voice.SmoothedGain, voice.SmoothedGain);
        }
    }

    private void AccumulateScratch(float[] interleaved, int channels, int frameOffset, int frames, bool isStereo, float leftGain, float rightGain)
    {
        if (channels == 1)
        {
            float monoGain = 0.5f * (leftGain + rightGain);
            for (int f = 0; f < frames; f++)
            {
                float s = isStereo ? 0.5f * (_scratchLeft[f] + _scratchRight[f]) : _scratchLeft[f];
                interleaved[frameOffset + f] += s * monoGain;
            }
            return;
        }

        int baseIdx = frameOffset * channels;
        for (int f = 0; f < frames; f++)
        {
            float l = _scratchLeft[f];
            float r = isStereo ? _scratchRight[f] : l;
            interleaved[baseIdx] += l * leftGain;
            interleaved[baseIdx + 1] += r * rightGain;
            baseIdx += channels;
        }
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

                        float trim = el.TryGetProperty("trim", out var t) ? (float)t.GetDouble() : 0.7f;
                        float dur = el.TryGetProperty("duration", out var d) ? (float)d.GetDouble() : 0.45f;
                        int poly = el.TryGetProperty("polyphony", out var po) ? po.GetInt32() : 2;

                        _manifestCues[idx] = new CueSpec
                        {
                            PatchRelativePath = patch,
                            Trim = trim,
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

                        _manifestContinuous[(int)slot] = new ContinuousSpec
                        {
                            PatchRelativePath = patch,
                            Trim = el.TryGetProperty("trim", out var t) ? (float)t.GetDouble() : 0.4f,
                            ControlPath = el.TryGetProperty("controlPath", out var cp) ? (cp.GetString() ?? string.Empty) : string.Empty,
                            MinControl = el.TryGetProperty("minControl", out var mn) ? (float)mn.GetDouble() : 0f,
                            MaxControl = el.TryGetProperty("maxControl", out var mx) ? (float)mx.GetDouble() : 1f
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

            try
            {
                var instance = factory.CreateStreamingPatch();
                IntPtr controlZone = IntPtr.Zero;
                if (!string.IsNullOrEmpty(spec.ControlPath))
                {
                    instance.TryGetControlZone(spec.ControlPath, out controlZone);
                }

                var voice = new CompiledContinuousVoice(instance, controlZone, Clamp(spec.Trim, 0f, 2f), spec.MinControl, spec.MaxControl);
                Volatile.Write(ref _continuousVoices[s], voice);
                Interlocked.Increment(ref _compiledContinuousCount);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, ex.Message);
                Interlocked.Increment(ref _failedCompileCount);
            }
        }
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
    }

    private static int ClampChannel(int ch)
    {
        if (ch < 0) return 0;
        if (ch >= 4) return 0;
        return ch;
    }

    private static float Clamp01(float v) => float.IsNaN(v) ? 0f : (v < 0f ? 0f : (v > 1f ? 1f : v));
    private static float Clamp(float v, float min, float max) => float.IsNaN(v) ? (min <= 0f && max >= 0f ? 0f : min) : (v < min ? min : (v > max ? max : v));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _cts.Cancel(); } catch { }

        Thread workerToJoin;
        lock (_workQueueLock)
        {
            _compileWorkerStop = true;
            workerToJoin = _compileThread;
            Monitor.PulseAll(_workQueueLock);
        }

        if (workerToJoin != null && workerToJoin != Thread.CurrentThread)
        {
            workerToJoin.Join();
        }

        // Wait until all in-flight MixFrames audio callbacks have exited before freeing native DSP or pinned buffers.
        var spin = new SpinWait();
        while (Volatile.Read(ref _inFlightMixCount) > 0)
        {
            spin.SpinOnce();
        }

        lock (_compileGate)
        {
            for (int v = 0; v < MaxActiveVoices; v++)
            {
                _activeVoices[v] = default;
            }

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

        _cts.Dispose();
    }
}
