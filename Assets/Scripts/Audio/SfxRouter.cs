/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

// Persistent Unity ISfxSink backed by AquaSynthVoiceEngine (live .aqua + native libfaust DSP).
// OnAudioFilterRead delegates strictly to AquaSynthVoiceEngine.MixFrames (zero allocs, zero locks, zero compiles).
[RequireComponent(typeof(AudioSource))]
public sealed class SfxRouter : MonoBehaviour, ISfxSink
{
    private const float MaxAudibleDistance = 1200f;
    private const float ReferenceDistance = 90f;

    public static SfxRouter Instance { get; private set; }

    private AquaSynthVoiceEngine _engine;
    private AudioSource _carrierSource;
    private Vector3 _listenerPosition;
    private Vector3 _listenerRight = Vector3.right;

    public AquaSynthVoiceEngine Engine => Volatile.Read(ref _engine);

    public IReadOnlyDictionary<SfxCue, int> UnauthoredCounts
    {
        get
        {
            var engine = Volatile.Read(ref _engine);
            return engine != null ? engine.GetUnauthoredCounts() : SfxHooks.UnauthoredCounts;
        }
    }

    public static SfxRouter EnsureInitialized(PlayerAudioSettings settings = null)
    {
        if (Instance != null)
        {
            if (settings != null) Instance.ApplySettings(settings);
            return Instance;
        }

        var go = new GameObject("SfxRouter");
        if (Application.isPlaying) DontDestroyOnLoad(go);
        var router = go.AddComponent<SfxRouter>();
        if (settings != null)
        {
            router.ApplySettings(settings);
        }
        return router;
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        DontDestroyOnLoad(gameObject);

        _carrierSource = GetComponent<AudioSource>();
        _carrierSource.playOnAwake = true;
        _carrierSource.loop = true;
        _carrierSource.spatialBlend = 0f;
        _carrierSource.volume = 1f;
        _carrierSource.bypassEffects = true;
        _carrierSource.bypassListenerEffects = true;
        _carrierSource.bypassReverbZones = true;
        if (!_carrierSource.isPlaying)
        {
            _carrierSource.Play();
        }

        InitializeEngine();
        EnforceSingleAudioListener();
        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    private void InitializeEngine()
    {
        if (Volatile.Read(ref _engine) != null) return;

        int sampleRate = AudioSettings.outputSampleRate > 0 ? AudioSettings.outputSampleRate : 44100;
        string aquaRoot = Path.Combine(Application.streamingAssetsPath, "AquaSynth");
        string patchesDir = Path.Combine(aquaRoot, "Patches");
        string manifestPath = Path.Combine(aquaRoot, "cue-patches.json");
        string faustHome = Path.Combine(aquaRoot, "faust");
        string faustLibPath = ResolveFaustLibraryPath();

        var engine = new AquaSynthVoiceEngine(
            sampleRate: sampleRate,
            patchesDirectory: patchesDir,
            manifestPath: manifestPath,
            faustHome: Directory.Exists(faustHome) ? faustHome : null,
            faustLibraryPath: faustLibPath,
            startBackgroundCompilation: true);

        engine.ImportPreAttachCounts(SfxHooks.UnauthoredCounts);
        Volatile.Write(ref _engine, engine);
        SfxHooks.SetSink(this);
    }

    private static string ResolveFaustLibraryPath()
    {
        string libFile = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "faust.dll" : "libfaust.so";
        string[] candidates = new string[]
        {
            Path.Combine(Application.dataPath, "Plugins", "x86_64", libFile),
            Path.Combine(Application.dataPath, "Plugins", libFile),
            Path.Combine(Application.streamingAssetsPath, "AquaSynth", "faust", "lib", libFile)
        };

        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return candidates[i];
            }
        }

        // Fall back to AquaSynthNativeCompiler system discovery (e.g. C:\Program Files\Faust\lib\faust.dll).
        return null;
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        EnforceSingleAudioListener();
    }

    public void EnforceSingleAudioListener()
    {
        var listeners = FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
        AudioListener kept = null;

        for (int i = 0; i < listeners.Length; i++)
        {
            var listener = listeners[i];
            if (listener == null || !listener.gameObject.activeInHierarchy) continue;

            if (kept == null && listener.enabled)
            {
                kept = listener;
            }
            else if (listener.enabled)
            {
                listener.enabled = false;
            }
        }

        if (kept == null)
        {
            if (listeners.Length > 0 && listeners[0] != null)
            {
                listeners[0].enabled = true;
            }
            else if (Camera.main != null)
            {
                Camera.main.gameObject.AddComponent<AudioListener>();
            }
            else
            {
                gameObject.AddComponent<AudioListener>();
            }
        }
    }

    public void ApplySettings(PlayerAudioSettings settings)
    {
        var engine = Volatile.Read(ref _engine);
        if (settings == null || engine == null) return;
        engine.ApplyAudioSettings(settings);
    }

    public void UpdateListenerPose(Vector3 position, Vector3 right)
    {
        _listenerPosition = position;
        if (right.sqrMagnitude > 1e-6f)
        {
            _listenerRight = right.normalized;
        }
    }

    public Task<bool> ReloadPatchAsync(SfxCue cue, string aquaScript, float trim = 0.7f, float durationSeconds = 0.5f, int polyphony = 2, CancellationToken ct = default)
    {
        var engine = Volatile.Read(ref _engine);
        if (engine == null) return Task.FromResult(false);
        return engine.ReloadPatchAsync(cue, aquaScript, trim, durationSeconds, polyphony, ct);
    }

    public void Emit(in SfxEvent sfx)
    {
        var engine = Volatile.Read(ref _engine);
        if (engine == null) return;

        float pan = 0f;
        float attenuation = 1f;

        if (sfx.Channel != SfxChannel.Ui)
        {
            var pos = new Vector3(sfx.Position.x, sfx.Position.y, sfx.Position.z);
            if (pos.sqrMagnitude > 1e-6f)
            {
                Vector3 delta = pos - _listenerPosition;
                float dist = delta.magnitude;
                if (dist > 1e-3f)
                {
                    pan = Mathf.Clamp(Vector3.Dot(delta / dist, _listenerRight), -1f, 1f);
                }
                if (dist > ReferenceDistance)
                {
                    float t = Mathf.Clamp01((dist - ReferenceDistance) / (MaxAudibleDistance - ReferenceDistance));
                    attenuation = 1f - t * 0.85f;
                }
            }
        }

        float intensity = Mathf.Clamp(sfx.Intensity * attenuation, 0f, 2f);
        engine.Trigger(sfx.Cue, sfx.Channel, intensity, pan);
    }

    public void UpdateFlight(in FlightSfxState state)
    {
        Volatile.Read(ref _engine)?.SetContinuous(in state);
    }

    // Unity audio thread callback: strictly zero allocations, zero locks, zero compilation.
    private void OnAudioFilterRead(float[] data, int channels)
    {
        Volatile.Read(ref _engine)?.MixFrames(data, channels);
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        if (Instance == this)
        {
            SfxHooks.SetSink(null);
            Instance = null;
        }

        var engine = Interlocked.Exchange(ref _engine, null);
        engine?.Dispose();
    }
}
