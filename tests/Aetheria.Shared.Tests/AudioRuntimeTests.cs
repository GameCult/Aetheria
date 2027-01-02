/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AquaSynth.Faust;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Xunit;

public sealed class AudioRuntimeTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) &&
                Directory.Exists(Path.Combine(dir.FullName, "Assets", "StreamingAssets", "AquaSynth")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Aetheria repo root with Assets/StreamingAssets/AquaSynth.");
    }

    private static (string patchesDir, string manifestPath, string faustHome, string faustLib) ResolveRuntimePaths()
    {
        string repoRoot = FindRepoRoot();
        string aquaRoot = Path.Combine(repoRoot, "Assets", "StreamingAssets", "AquaSynth");
        string patchesDir = Path.Combine(aquaRoot, "Patches");
        string manifestPath = Path.Combine(aquaRoot, "cue-patches.json");
        string faustHome = Path.Combine(aquaRoot, "faust");
        string faustLib = Path.Combine(repoRoot, "Assets", "Plugins", "x86_64", "faust.dll");
        return (patchesDir, manifestPath, faustHome, File.Exists(faustLib) ? faustLib : null);
    }

    private static float ComputeRms(float[] samples)
    {
        double sum = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            Assert.True(float.IsFinite(samples[i]), $"Non-finite sample at index {i}: {samples[i]}");
            Assert.InRange(samples[i], -1.0001f, 1.0001f);
            sum += samples[i] * samples[i];
        }
        return (float)Math.Sqrt(sum / Math.Max(1, samples.Length));
    }

    private static string WriteTempManifest(string json)
    {
        string path = Path.Combine(Path.GetTempPath(), "aetheria-audio-test-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void CueManifestReferencesOnlyLiveSfxCuesAndExistingPatches()
    {
        var (patchesDir, manifestPath, _, _) = ResolveRuntimePaths();
        Assert.True(File.Exists(manifestPath), $"Missing cue-patches.json at {manifestPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var cues = doc.RootElement.GetProperty("cues");
        int cueCount = 0;
        foreach (var prop in cues.EnumerateObject())
        {
            Assert.True(Enum.TryParse<SfxCue>(prop.Name, false, out _), $"cue-patches.json contains unknown/dead SfxCue '{prop.Name}'");
            string patchRel = prop.Value.GetProperty("patch").GetString();
            Assert.False(string.IsNullOrWhiteSpace(patchRel));
            string fullPath = Path.Combine(patchesDir, patchRel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Patch '{patchRel}' referenced by '{prop.Name}' does not exist at {fullPath}");
            cueCount++;
        }
        Assert.True(cueCount >= 50, $"Expected core cue mappings, found only {cueCount}");

        var continuous = doc.RootElement.GetProperty("continuous");
        int contCount = 0;
        foreach (var prop in continuous.EnumerateObject())
        {
            Assert.True(Enum.TryParse<AquaSynthVoiceEngine.ContinuousSlot>(prop.Name, false, out _), $"Unknown continuous slot '{prop.Name}'");
            string patchRel = prop.Value.GetProperty("patch").GetString();
            string fullPath = Path.Combine(patchesDir, patchRel.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Continuous patch '{patchRel}' missing at {fullPath}");
            contCount++;
        }
        Assert.Equal(5, contCount);
    }

    [Fact]
    public async Task LiveAquaAndThrusterDspCompileRenderResetSweepAndHotReload()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();

        // Compact manifest for fast test compilation covering real .aqua patches + real thruster.dsp + unauthored cue check.
        string manifestPath = WriteTempManifest(@"{
  ""version"": 1,
  ""cues"": {
    ""WeaponFireLaserPulse"": { ""patch"": ""sfxr/laser.aqua"", ""trim"": 0.8, ""duration"": 0.35, ""polyphony"": 2 },
    ""UiClick"": { ""patch"": ""sfxr/blip.aqua"", ""trim"": 0.7, ""duration"": 0.2, ""polyphony"": 1 }
  },
  ""continuous"": {
    ""Thruster"": { ""patch"": ""thruster/thruster.dsp"", ""trim"": 0.6, ""controlPath"": ""/thruster/rpm"", ""minControl"": 300.0, ""maxControl"": 5400.0 }
  }
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;

            Assert.Equal(0, engine.FailedCompileCount);
            Assert.Equal(2, engine.CompiledCueCount);
            Assert.Equal(1, engine.CompiledContinuousCount);
            Assert.True(engine.IsCueReady(SfxCue.WeaponFireLaserPulse));
            Assert.True(engine.IsCueReady(SfxCue.UiClick));

            // Verify /thruster/rpm resolved to a live Faust control zone (regression against root-module prefix mismatch).
            var thrusterContVoices = (Array)typeof(AquaSynthVoiceEngine).GetField("_continuousVoices", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
            object thrusterVoice = thrusterContVoices.GetValue((int)AquaSynthVoiceEngine.ContinuousSlot.Thruster)!;
            Assert.NotEqual(IntPtr.Zero, (IntPtr)thrusterVoice.GetType().GetField("ControlZone")!.GetValue(thrusterVoice)!);

            // 1. Trigger real .aqua patch (sfxr/laser.aqua) and assert finite, bounded, non-silent stereo PCM.
            engine.Trigger(SfxCue.WeaponFireLaserPulse, SfxChannel.Effects, 1.0f, 0.0f);
            var buf1 = new float[2048 * 2];
            engine.MixFrames(buf1, 2);
            float laserRms = ComputeRms(buf1);
            Assert.True(laserRms > 0.005f, $"Expected audible native Faust PCM from sfxr/laser.aqua, got RMS={laserRms}");

            // Drain remaining tail so voice completes.
            var drain = new float[4096 * 2];
            for (int i = 0; i < 6; i++) engine.MixFrames(drain, 2);

            // 2. Verify Reset() re-triggers the exact same single-instance voice cleanly with repeatable attack energy.
            engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, 1.0f, 0.0f);
            var clickFirst = new float[1024 * 2];
            engine.MixFrames(clickFirst, 2);
            float clickRms1 = ComputeRms(clickFirst);
            Assert.True(clickRms1 > 0.005f, $"First UiClick RMS too low: {clickRms1}");

            for (int i = 0; i < 4; i++) engine.MixFrames(drain, 2);

            engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, 1.0f, 0.0f);
            var clickSecond = new float[1024 * 2];
            engine.MixFrames(clickSecond, 2);
            float clickRms2 = ComputeRms(clickSecond);
            Assert.True(clickRms2 > 0.005f, $"Second Reset() UiClick RMS too low: {clickRms2}");
            Assert.True(Math.Abs(clickRms1 - clickRms2) < 0.05f, $"Reset() attack drifted: {clickRms1} vs {clickRms2}");

            for (int i = 0; i < 4; i++) engine.MixFrames(drain, 2);

            // 3. Verify continuous thruster.dsp /thruster/rpm sweep changes RMS/energy without recompile.
            engine.SetContinuous(new FlightSfxState(0.15f, 0f, 0f, false, false));
            var lowThruster = new float[4096 * 2];
            // Warm up smoother
            engine.MixFrames(lowThruster, 2);
            engine.MixFrames(lowThruster, 2);
            float lowRms = ComputeRms(lowThruster);

            engine.SetContinuous(new FlightSfxState(0.95f, 0f, 0f, false, false));
            var highThruster = new float[4096 * 2];
            engine.MixFrames(highThruster, 2);
            engine.MixFrames(highThruster, 2);
            float highRms = ComputeRms(highThruster);

            Assert.True(lowRms > 0.001f, $"Low thruster RMS too low: {lowRms}");
            Assert.True(highRms > lowRms * 1.5f, $"Expected high RPM thruster RMS ({highRms}) > 1.5x low RPM ({lowRms})");

            // Silence thruster
            engine.SetContinuous(default);
            for (int i = 0; i < 8; i++) engine.MixFrames(drain, 2);

            // 4. Verify ReloadPatchAsync hot-swaps a new .aqua patch at runtime without restarting.
            string replacementAqua = File.ReadAllText(Path.Combine(patchesDir, "sfxr", "explosion.aqua"));
            bool reloaded = await engine.ReloadPatchAsync(SfxCue.UiClick, replacementAqua, trim: 0.8f, durationSeconds: 0.4f, polyphony: 1);
            Assert.True(reloaded, $"ReloadPatchAsync failed: {engine.LastError}");

            engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, 1.0f, 0.0f);
            var swappedBuf = new float[1024 * 2];
            engine.MixFrames(swappedBuf, 2);
            float swappedRms = ComputeRms(swappedBuf);
            Assert.True(swappedRms > 0.005f, $"Hot-reloaded patch produced silent output: RMS={swappedRms}");

            double diffEnergy = 0.0;
            for (int i = 0; i < swappedBuf.Length; i++)
            {
                double d = swappedBuf[i] - clickFirst[i];
                diffEnergy += d * d;
            }
            Assert.True(diffEnergy > 0.5, $"Hot-reloaded .aqua patch did not alter waveform (diffEnergy={diffEnergy})");

            // 5. Verify unauthored cue is a silent no-op and increments UnauthoredCounts.
            for (int i = 0; i < 6; i++) engine.MixFrames(drain, 2);
            engine.Trigger(SfxCue.HypothermiaWarning, SfxChannel.Alerts, 1.0f, 0.0f);
            engine.Trigger(SfxCue.HypothermiaWarning, SfxChannel.Alerts, 1.0f, 0.0f);
            var silentBuf = new float[1024 * 2];
            engine.MixFrames(silentBuf, 2);
            Assert.Equal(0f, ComputeRms(silentBuf));
            var counts = engine.GetUnauthoredCounts();
            Assert.True(counts.TryGetValue(SfxCue.HypothermiaWarning, out int unauthoredCount));
            Assert.Equal(2, unauthoredCount);

            // 6. Verify Mute silences output cleanly.
            engine.ApplyAudioSettings(new PlayerAudioSettings { MasterVolume = 1f, EffectsVolume = 1f, Muted = true });
            engine.Trigger(SfxCue.WeaponFireLaserPulse, SfxChannel.Effects, 1.0f, 0.0f);
            var mutedBuf = new float[1024 * 2];
            engine.MixFrames(mutedBuf, 2);
            Assert.Equal(0f, ComputeRms(mutedBuf));
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public void PlayerAudioSettingsKey7RoundTripAndLegacyPreKey7Compatibility()
    {
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(PlayerSettings).Assembly);

        // Round-trip Key(7)
        var modern = new PlayerSettings
        {
            Name = "AudioPilot",
            AudioSettings = new PlayerAudioSettings
            {
                MasterVolume = 0.8f,
                EffectsVolume = 0.75f,
                UiVolume = 0.6f,
                AlertsVolume = 0.9f,
                AmbienceVolume = 0.5f,
                MusicVolume = 0.4f,
                Muted = true
            }
        };
        byte[] bytes = MessagePackSerializer.Serialize(modern, options);
        var loadedModern = MessagePackSerializer.Deserialize<PlayerSettings>(bytes, options);
        Assert.NotNull(loadedModern.AudioSettings);
        Assert.Equal(0.8f, loadedModern.AudioSettings.MasterVolume, 3);
        Assert.Equal(0.75f, loadedModern.AudioSettings.EffectsVolume, 3);
        Assert.Equal(0.6f, loadedModern.AudioSettings.UiVolume, 3);
        Assert.Equal(0.9f, loadedModern.AudioSettings.AlertsVolume, 3);
        Assert.Equal(0.5f, loadedModern.AudioSettings.AmbienceVolume, 3);
        Assert.Equal(0.4f, loadedModern.AudioSettings.MusicVolume, 3);
        Assert.True(loadedModern.AudioSettings.Muted);
        Assert.Equal(0f, loadedModern.AudioSettings.GainFor(SfxChannel.Effects));

        loadedModern.AudioSettings.Muted = false;
        Assert.Equal(0.8f * 0.75f, loadedModern.AudioSettings.GainFor(SfxChannel.Effects), 4);

        // Legacy pre-Key(7) 7-element MessagePack array loads with default PlayerAudioSettings (1f, Muted=false).
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(7);
        writer.Write("LegacyPilot");
        writer.WriteNil();
        writer.WriteNil();
        MessagePackSerializer.Serialize(ref writer, new Dictionary<string, string>(), options);
        MessagePackSerializer.Serialize(ref writer, new PlayerGameplaySettings(), options);
        MessagePackSerializer.Serialize(ref writer, new PlayerInputSettings(), options);
        MessagePackSerializer.Serialize(ref writer, new PlayerGraphicsSettings(), options);
        writer.Flush();

        var loadedLegacy = MessagePackSerializer.Deserialize<PlayerSettings>(buffer.WrittenMemory, options);
        Assert.Equal("LegacyPilot", loadedLegacy.Name);
        Assert.NotNull(loadedLegacy.AudioSettings);
        Assert.Equal(1f, loadedLegacy.AudioSettings.MasterVolume);
        Assert.Equal(1f, loadedLegacy.AudioSettings.EffectsVolume);
        Assert.Equal(1f, loadedLegacy.AudioSettings.UiVolume);
        Assert.Equal(1f, loadedLegacy.AudioSettings.AlertsVolume);
        Assert.Equal(1f, loadedLegacy.AudioSettings.AmbienceVolume);
        Assert.Equal(1f, loadedLegacy.AudioSettings.MusicVolume);
        Assert.False(loadedLegacy.AudioSettings.Muted);

        // CompatibleSchemaIds contains the pre-Key(7) PlayerSettings schema ID so existing player.cc stores migrate cleanly.
        using var cache = new CultCache();
        var descriptor = cache.Registry.GetRequired(typeof(PlayerSettings));
        Assert.Contains(
            "sha256:f1526b24086c50a8e692146eb094be8ccc1802bd02285491e5648bb79ab42a4c",
            descriptor.CompatibleSchemaIds);
    }

    [Fact]
    public async Task ConcurrentMixFramesAndDisposeStressNeverCrashesOrThrows()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();
        string manifestPath = WriteTempManifest(@"{
  ""version"": 1,
  ""cues"": {
    ""ImpactBlast"": { ""patch"": ""sfxr/explosion.aqua"", ""trim"": 0.85, ""duration"": 0.75, ""polyphony"": 2 }
  },
  ""continuous"": {
    ""Thruster"": { ""patch"": ""thruster/thruster.dsp"", ""trim"": 0.5, ""controlPath"": ""/thruster/rpm"", ""minControl"": 300.0, ""maxControl"": 5400.0 }
  }
}");

        try
        {
            const int iterations = 12;
            for (int iter = 0; iter < iterations; iter++)
            {
                var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
                if (iter % 2 == 0)
                {
                    // Half the iterations wait for compile to finish so MixFrames is actively executing native Faust DSP.
                    await engine.InitialCompilationTask;
                    engine.Trigger(SfxCue.ImpactBlast, SfxChannel.Effects, 1f, 0f);
                    engine.SetContinuous(new FlightSfxState(0.8f, 0f, 0f, false, false));
                }

                int stopAudio = 0;
                Exception audioException = null;
                var audioTask = Task.Run(() =>
                {
                    var buf = new float[1024 * 2];
                    try
                    {
                        while (Volatile.Read(ref stopAudio) == 0)
                        {
                            engine.MixFrames(buf, 2);
                        }
                    }
                    catch (Exception ex)
                    {
                        audioException = ex;
                    }
                });

                // Give the audio loop a moment to be actively inside MixFrames, then dispose concurrently.
                Thread.Sleep(4);
                engine.Dispose();

                Volatile.Write(ref stopAudio, 1);
                await audioTask;

                Assert.Null(audioException);
            }
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task ReloadPatchAsyncWhileLongOneShotVoicePlaysDoesNotDisposeActiveVoice()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();
        string manifestPath = WriteTempManifest(@"{
  ""version"": 1,
  ""cues"": {
    ""ImpactBlast"": { ""patch"": ""sfxr/explosion.aqua"", ""trim"": 0.85, ""duration"": 0.75, ""polyphony"": 2 },
    ""WeaponFireLaserPulse"": { ""patch"": ""sfxr/laser.aqua"", ""trim"": 0.72, ""duration"": 0.35, ""polyphony"": 2 }
  },
  ""continuous"": {}
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;
            Assert.Equal(0, engine.FailedCompileCount);

            // Trigger 0.75s ImpactBlast (~33075 frames, ~64 callbacks of 512 frames).
            engine.Trigger(SfxCue.ImpactBlast, SfxChannel.Effects, 1.0f, 0.0f);
            var buf = new float[512 * 2];
            for (int i = 0; i < 3; i++)
            {
                engine.MixFrames(buf, 2);
            }

            // Reload ImpactBlast while its voice is still actively playing.
            string replacement1 = File.ReadAllText(Path.Combine(patchesDir, "sfxr", "hit.aqua"));
            bool ok1 = await engine.ReloadPatchAsync(SfxCue.ImpactBlast, replacement1, trim: 0.8f, durationSeconds: 0.4f, polyphony: 2);
            Assert.True(ok1, $"First ReloadPatchAsync failed: {engine.LastError}");

            // Advance 4 audio generations (exceeding RetiredAtAudioGeneration + 2), while the 0.75s voice is still active.
            for (int i = 0; i < 4; i++)
            {
                engine.MixFrames(buf, 2);
                ComputeRms(buf);
            }

            // Trigger a second reload (which calls SweepRetiredBanksLocked) while the original ImpactBlast voice is STILL playing!
            string replacement2 = File.ReadAllText(Path.Combine(patchesDir, "sfxr", "blip.aqua"));
            bool ok2 = await engine.ReloadPatchAsync(SfxCue.WeaponFireLaserPulse, replacement2, trim: 0.7f, durationSeconds: 0.25f, polyphony: 2);
            Assert.True(ok2, $"Second ReloadPatchAsync failed: {engine.LastError}");

            // Finish rendering the entire remaining tail of the original 0.75s voice (must not throw ObjectDisposedException).
            float tailPeakRms = 0f;
            for (int i = 0; i < 70; i++)
            {
                engine.MixFrames(buf, 2);
                float rms = ComputeRms(buf);
                if (rms > tailPeakRms) tailPeakRms = rms;
            }
            Assert.True(tailPeakRms > 0.001f, $"Expected active ImpactBlast tail to continue rendering smoothly, got peak RMS={tailPeakRms}");

            // Trigger the new hot-reloaded ImpactBlast and verify it renders cleanly too.
            engine.Trigger(SfxCue.ImpactBlast, SfxChannel.Effects, 1.0f, 0.0f);
            engine.MixFrames(buf, 2);
            Assert.True(ComputeRms(buf) > 0.005f, "Expected hot-reloaded ImpactBlast to render audible PCM");
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task AllFiveContinuousSlotsSustainOverFiveSecondsAndReengageCleanly()
    {
        var (patchesDir, realManifestPath, faustHome, faustLib) = ResolveRuntimePaths();

        // Extract the exact "continuous" section from the real Assets/StreamingAssets/AquaSynth/cue-patches.json.
        string continuousJson;
        using (var doc = JsonDocument.Parse(File.ReadAllText(realManifestPath)))
        {
            continuousJson = doc.RootElement.GetProperty("continuous").GetRawText();
        }

        string manifestPath = WriteTempManifest("{\"version\":1,\"cues\":{},\"continuous\":" + continuousJson + "}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;

            Assert.Equal(0, engine.FailedCompileCount);
            Assert.Equal(5, engine.CompiledContinuousCount);

            var slots = new (string Name, FlightSfxState ActiveState)[]
            {
                ("Thruster", new FlightSfxState(0.85f, 0f, 0f, false, false)),
                ("Rcs",      new FlightSfxState(0f, 0.85f, 0f, false, false)),
                ("Warp",     new FlightSfxState(0f, 0f, 0.85f, false, false)),
                ("Mining",   new FlightSfxState(0f, 0f, 0f, true, false)),
                ("Tractor",  new FlightSfxState(0f, 0f, 0f, false, true)),
            };

            var buf = new float[2048 * 2];
            int blocksForFiveSeconds = (44100 * 5) / 2048 + 2; // > 5.0 seconds

            foreach (var (name, activeState) in slots)
            {
                // Engage
                engine.SetContinuous(activeState);
                engine.MixFrames(buf, 2);
                engine.MixFrames(buf, 2);
                float startRms = ComputeRms(buf);
                Assert.True(startRms > 0.002f, $"Slot '{name}' silent at start: RMS={startRms}");

                // Sustain for > 5 seconds
                for (int b = 0; b < blocksForFiveSeconds; b++)
                {
                    engine.MixFrames(buf, 2);
                }
                float after5sRms = ComputeRms(buf);
                Assert.True(after5sRms > 0.002f, $"Slot '{name}' decayed silent after 5s: RMS={after5sRms}");

                // Disengage -> silence
                engine.SetContinuous(default);
                for (int b = 0; b < 16; b++)
                {
                    engine.MixFrames(buf, 2);
                }
                float disengagedRms = ComputeRms(buf);
                Assert.True(disengagedRms < 0.0005f, $"Slot '{name}' failed to silence after disengage: RMS={disengagedRms}");

                // Re-engage -> non-zero RMS again
                engine.SetContinuous(activeState);
                engine.MixFrames(buf, 2);
                engine.MixFrames(buf, 2);
                float reengageRms = ComputeRms(buf);
                Assert.True(reengageRms > 0.002f, $"Slot '{name}' failed to re-engage: RMS={reengageRms}");

                // Cleanly disengage before next slot
                engine.SetContinuous(default);
                for (int b = 0; b < 16; b++)
                {
                    engine.MixFrames(buf, 2);
                }
            }
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public void ImportPreAttachCountsFiltersOutAuthoredCues()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();
        string manifestPath = WriteTempManifest(@"{
  ""version"": 1,
  ""cues"": {
    ""WeaponFireLaserPulse"": { ""patch"": ""sfxr/laser.aqua"", ""trim"": 0.7, ""duration"": 0.35, ""polyphony"": 2 },
    ""UiClick"": { ""patch"": ""sfxr/blip.aqua"", ""trim"": 0.5, ""duration"": 0.16, ""polyphony"": 2 }
  },
  ""continuous"": {}
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: false);
            var preAttach = new Dictionary<SfxCue, int>
            {
                { SfxCue.WeaponFireLaserPulse, 5 }, // authored -> must be ignored
                { SfxCue.UiClick, 3 },              // authored -> must be ignored
                { SfxCue.HypothermiaWarning, 4 }    // unauthored -> must be kept
            };

            engine.ImportPreAttachCounts(preAttach);

            var unauthored = engine.GetUnauthoredCounts();
            Assert.False(unauthored.ContainsKey(SfxCue.WeaponFireLaserPulse));
            Assert.False(unauthored.ContainsKey(SfxCue.UiClick));
            Assert.True(unauthored.TryGetValue(SfxCue.HypothermiaWarning, out int count));
            Assert.Equal(4, count);
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task DeepFaustGraphCompilesSafelyOnDedicatedSixteenMiBWorkerThread()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();
        string deepPatchPath = Path.Combine(patchesDir, "advanced", "electro-drop-demo.aqua");
        Assert.True(File.Exists(deepPatchPath), $"Expected staged patch at {deepPatchPath}");

        string manifestPath = WriteTempManifest("{\"version\":1,\"cues\":{},\"continuous\":{}}");
        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: false);
            string deepScript = File.ReadAllText(deepPatchPath);
            bool ok = await engine.ReloadPatchAsync(SfxCue.RunStart, deepScript, trim: 0.7f, durationSeconds: 0.5f, polyphony: 1);
            Assert.True(ok, $"electro-drop-demo.aqua failed to compile on 16 MiB worker thread: {engine.LastError}");

            engine.Trigger(SfxCue.RunStart, SfxChannel.Effects, 1.0f, 0.0f);
            var buf = new float[2048 * 2];
            engine.MixFrames(buf, 2);
            ComputeRms(buf);
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public void ClampGuardsNaNAndTriggerQueueBoundsOverflow()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();
        string manifestPath = WriteTempManifest(@"{
  ""version"": 1,
  ""cues"": {
    ""UiClick"": { ""patch"": ""sfxr/blip.aqua"", ""trim"": 0.5, ""duration"": 0.1, ""polyphony"": 1 }
  },
  ""continuous"": {}
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: false);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;

            // Verify manifest parsed "duration" cleanly instead of falling back to 0.45f.
            var manifestCues = (Array)typeof(AquaSynthVoiceEngine).GetField("_manifestCues", flags)!.GetValue(engine)!;
            object uiSpec = manifestCues.GetValue((int)SfxCue.UiClick)!;
            Assert.Equal(0.1f, (float)uiSpec.GetType().GetField("DurationSeconds")!.GetValue(uiSpec)!, 4);

            // NaN and Infinity in ApplyAudioSettings and SetContinuous must clamp to 0 instead of poisoning smoothed gain.
            engine.ApplyAudioSettings(float.NaN, 1f, float.PositiveInfinity, float.NegativeInfinity, 1f, muted: false);
            var channelGains = (float[])typeof(AquaSynthVoiceEngine).GetField("_channelGains", flags)!.GetValue(engine)!;
            Assert.All(channelGains, g => Assert.Equal(0f, g));

            engine.SetContinuous(new FlightSfxState(float.NaN, float.PositiveInfinity, float.NegativeInfinity, miningActive: false, tractorActive: false));
            var continuousTargets = (float[])typeof(AquaSynthVoiceEngine).GetField("_continuousTargets", flags)!.GetValue(engine)!;
            Assert.All(continuousTargets, t => Assert.Equal(0f, t));

            // Install an empty CompiledCueBank for UiClick so Trigger enqueues into the MPSC slot pool without native libfaust.
            var bankType = typeof(AquaSynthVoiceEngine).GetNestedType("CompiledCueBank", BindingFlags.NonPublic)!;
            var emptyBank = Activator.CreateInstance(bankType, null, Array.Empty<AquaSynthStreamingPatch>(), 1f, 64)!;
            var cueBanks = (Array)typeof(AquaSynthVoiceEngine).GetField("_cueBanks", flags)!.GetValue(engine)!;
            cueBanks.SetValue(emptyBank, (int)SfxCue.UiClick);

            // First trigger passes NaN intensity/pan; remaining 199 overflow the 128-slot pool.
            engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, float.NaN, float.NaN);
            for (int i = 1; i < 200; i++)
            {
                engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, 1.5f, 0.75f);
            }

            var pendingField = typeof(AquaSynthVoiceEngine).GetField("_pendingSlotCount", flags)!;
            Assert.Equal(128, (int)pendingField.GetValue(engine)!);
            Assert.Equal(72, engine.DroppedTriggerCount);

            // Slot 0 must still hold the first trigger's NaN-clamped values (0f, 0f), not trigger #128's (1.5f, 0.75f).
            var queue = (Array)typeof(AquaSynthVoiceEngine).GetField("_commandQueue", flags)!.GetValue(engine)!;
            object slot0 = queue.GetValue(0)!;
            var cmdType = slot0.GetType();
            Assert.Equal(0f, (float)cmdType.GetField("Intensity")!.GetValue(slot0)!);
            Assert.Equal(0f, (float)cmdType.GetField("Pan")!.GetValue(slot0)!);

            // Draining via MixFrames clears all 128 queued slots cleanly.
            var buf = new float[64 * 2];
            engine.MixFrames(buf, 2);
            Assert.Equal(0, (int)pendingField.GetValue(engine)!);
            Assert.All(buf, s => Assert.False(float.IsNaN(s)));
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public void SoftClipIsContinuousMonotonicAndBoundedAcrossUnitThreshold()
    {
        const float step = 0.0005f;
        float prev = AquaSynthVoiceEngine.SoftClip(-5f);
        for (float s = -5f + step; s <= 5f; s += step)
        {
            float y = AquaSynthVoiceEngine.SoftClip(s);
            Assert.True(float.IsFinite(y), $"Non-finite SoftClip({s}) = {y}");
            Assert.InRange(y, -1f, 1f);
            Assert.True(y >= prev - 1e-6f, $"SoftClip not monotonic at s={s}: {prev} -> {y}");
            Assert.True(Math.Abs(y - prev) <= step + 1e-5f, $"SoftClip step cliff at s={s}: {prev} -> {y} (delta={y - prev})");
            Assert.Equal(-y, AquaSynthVoiceEngine.SoftClip(-s), 5);
            prev = y;
        }

        // Explicitly pin continuity across +/-1.0 (the old Math.Tanh gate snapped by -0.2383 here).
        float belowOne = AquaSynthVoiceEngine.SoftClip(0.9999f);
        float aboveOne = AquaSynthVoiceEngine.SoftClip(1.0001f);
        Assert.True(aboveOne > belowOne, $"Expected monotonic rise across +1.0: {belowOne} -> {aboveOne}");
        Assert.True(aboveOne - belowOne < 0.001f, $"Discontinuity across +1.0: {belowOne} -> {aboveOne}");

        // Non-finite and extreme finite inputs.
        Assert.Equal(0f, AquaSynthVoiceEngine.SoftClip(float.NaN));
        Assert.Equal(0f, AquaSynthVoiceEngine.SoftClip(float.PositiveInfinity));
        Assert.Equal(0f, AquaSynthVoiceEngine.SoftClip(float.NegativeInfinity));
        Assert.InRange(AquaSynthVoiceEngine.SoftClip(1e10f), 0.9999f, 1f);
        Assert.InRange(AquaSynthVoiceEngine.SoftClip(-1e10f), -1f, -0.9999f);
    }

    [Fact]
    public async Task LiveMixAboveUnityIsContinuousWithoutFoldingStepCliff()
    {
        var (_, _, faustHome, faustLib) = ResolveRuntimePaths();
        string tempDir = Path.Combine(Path.GetTempPath(), "aetheria-clip-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string sineDspPath = Path.Combine(tempDir, "sine.dsp");
        File.WriteAllText(sineDspPath, "import(\"stdfaust.lib\");\nprocess = os.osc(110) * 1.4;\n");
        string manifestPath = Path.Combine(tempDir, "manifest.json");
        File.WriteAllText(manifestPath, @"{
  ""version"": 1,
  ""cues"": {},
  ""continuous"": {
    ""Thruster"": { ""patch"": ""sine.dsp"", ""trim"": 1.2 }
  }
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, tempDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;
            Assert.Equal(0, engine.FailedCompileCount);

            engine.SetContinuous(new FlightSfxState(1f, 0f, 0f, false, false));
            var warmup = new float[4096 * 2];
            for (int i = 0; i < 4; i++) engine.MixFrames(warmup, 2);

            var buf = new float[2048 * 2];
            engine.MixFrames(buf, 2);
            ComputeRms(buf);

            float maxPeak = 0f;
            float maxDelta = 0f;
            for (int f = 1; f < 2048; f++)
            {
                float a = buf[(f - 1) * 2];
                float b = buf[f * 2];
                maxPeak = Math.Max(maxPeak, Math.Abs(b));
                maxDelta = Math.Max(maxDelta, Math.Abs(b - a));
            }

            // Sine reaches well past the 0.75 knee and 1.0 raw threshold, yet sample-to-sample slew remains smooth (< 0.05; old tanh cliff was > 0.23).
            Assert.True(maxPeak > 0.90f, $"Expected signal to drive limiter above knee, peak={maxPeak}");
            Assert.True(maxDelta < 0.05f, $"Limiter injected step discontinuity: maxDelta={maxDelta}");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task NonFiniteVoiceOutputIsQuarantinedResetAndDoesNotPoisonHealthyVoices()
    {
        var (_, _, faustHome, faustLib) = ResolveRuntimePaths();
        string tempDir = Path.Combine(Path.GetTempPath(), "aetheria-nan-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "healthy.dsp"), "import(\"stdfaust.lib\");\nprocess = os.osc(440) * 0.4;\n");
        // Runtime NaN generator: two independent controls defaulting to 0.0 prevent static Faust compile-time fold.
        File.WriteAllText(Path.Combine(tempDir, "nan.dsp"), "x = hslider(\"x\", 0.0, 0.0, 1.0, 0.01);\ny = hslider(\"y\", 0.0, 0.0, 1.0, 0.01);\nprocess = x / y;\n");
        // Delayed non-finite generator: finite for first 260 samples, then divides by 0 -> +Infinity during steal fade-out.
        File.WriteAllText(Path.Combine(tempDir, "delayed_inf.dsp"), "n = +(1) ~ _;\nd = max(0.0, 260.0 - n);\nprocess = 0.25 / d;\n");
        File.WriteAllText(Path.Combine(tempDir, "ctrl.dsp"), "declare name \"ctrl\";\np = hslider(\"lvl\", 0.5, -1e38, 1e38, 0.01);\nprocess = 0.25 * (1.0 + 0.01 * min(1.0, max(-1.0, p)));\n");
        string manifestPath = Path.Combine(tempDir, "manifest.json");
        File.WriteAllText(manifestPath, @"{
  ""version"": 1,
  ""cues"": {
    ""UiClick"": { ""patch"": ""healthy.dsp"", ""trim"": 1.0, ""duration"": 0.4, ""polyphony"": 1 },
    ""ImpactBlast"": { ""patch"": ""nan.dsp"", ""trim"": 1.0, ""duration"": 0.4, ""polyphony"": 1 },
    ""HullCollision"": { ""patch"": ""delayed_inf.dsp"", ""trim"": 1.0, ""duration"": 0.4, ""polyphony"": 1 }
  },
  ""continuous"": {
    ""Thruster"": { ""patch"": ""nan.dsp"", ""trim"": 1.0 },
    ""Rcs"": { ""patch"": ""ctrl.dsp"", ""trim"": 1.0, ""controlPath"": ""/ctrl/lvl"", ""minControl"": -2e38, ""maxControl"": 2e38 }
  }
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, tempDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;
            Assert.Equal(0, engine.FailedCompileCount);

            // Engage healthy one-shot, NaN one-shot, NaN continuous slot, and overflowing control continuous slot (2e38f - (-2e38f) = +Infinity).
            engine.Trigger(SfxCue.UiClick, SfxChannel.Effects, 1f, 0f);
            engine.Trigger(SfxCue.ImpactBlast, SfxChannel.Effects, 1f, 0f);
            engine.SetContinuous(new FlightSfxState(1f, 1f, 0f, false, false));

            var buf = new float[1024 * 2];
            engine.MixFrames(buf, 2);
            float rms = ComputeRms(buf);

            // Healthy voice must survive completely unpoisoned (whether NaN is sanitized at the AquaSynth.Faust
            // ProcessBlock boundary or quarantined by AquaSynthVoiceEngine.HasNonFiniteScratch).
            Assert.True(rms > 0.1f, $"NaN voice poisoned healthy mix bus: RMS={rms}");

            // Verify ctrl.dsp's slider is genuinely bound (not dead-code eliminated) and IsFinite(controlValue) skipped
            // SetControlDirect when (MaxControl - MinControl) overflowed to +Infinity.
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var contVoices = (Array)typeof(AquaSynthVoiceEngine).GetField("_continuousVoices", flags)!.GetValue(engine)!;
            object rcsVoice = contVoices.GetValue((int)AquaSynthVoiceEngine.ContinuousSlot.Rcs)!;
            IntPtr rcsControlZone = (IntPtr)rcsVoice.GetType().GetField("ControlZone")!.GetValue(rcsVoice)!;
            Assert.NotEqual(IntPtr.Zero, rcsControlZone);
            float rcsLastControl = (float)rcsVoice.GetType().GetField("LastControl")!.GetValue(rcsVoice)!;
            Assert.True(float.IsNaN(rcsLastControl), $"Overflowing controlValue (+Infinity) was erroneously written to LastControl={rcsLastControl}");

            // Directly verify AquaSynthVoiceEngine's defense-in-depth HasNonFiniteScratch detector catches NaN/+Inf/-Inf
            // on both mono and stereo scratch buffers even when upstream AquaSynth.Faust sanitizes native outputs.
            var scratchLeft = (float[])typeof(AquaSynthVoiceEngine).GetField("_scratchLeft", flags)!.GetValue(engine)!;
            var scratchRight = (float[])typeof(AquaSynthVoiceEngine).GetField("_scratchRight", flags)!.GetValue(engine)!;
            var hasNonFiniteMethod = typeof(AquaSynthVoiceEngine).GetMethod("HasNonFiniteScratch", flags)!;
            Array.Clear(scratchLeft, 0, 16);
            Array.Clear(scratchRight, 0, 16);
            Assert.False((bool)hasNonFiniteMethod.Invoke(engine, new object[] { 16, true })!);
            scratchLeft[7] = float.NaN;
            Assert.True((bool)hasNonFiniteMethod.Invoke(engine, new object[] { 16, false })!);
            scratchLeft[7] = 0f;
            scratchRight[11] = float.PositiveInfinity;
            Assert.False((bool)hasNonFiniteMethod.Invoke(engine, new object[] { 16, false })!);
            Assert.True((bool)hasNonFiniteMethod.Invoke(engine, new object[] { 16, true })!);
            scratchRight[11] = 0f;

            // Subsequent mix must remain finite and audible.
            engine.MixFrames(buf, 2);
            Assert.True(ComputeRms(buf) > 0.1f);

            // Exercise delayed_inf.dsp across steal fade-out boundary (frame 257..432 crosses 260 -> 0.25/0 = +Inf):
            // mix output must remain strictly finite with zero NaN/Inf leakage.
            engine.SetContinuous(default);
            var drain = new float[2048 * 2];
            for (int i = 0; i < 6; i++) engine.MixFrames(drain, 2);

            engine.Trigger(SfxCue.HullCollision, SfxChannel.Effects, 1f, 0f);
            var preSteal = new float[256 * 2];
            engine.MixFrames(preSteal, 2);
            Assert.True(ComputeRms(preSteal) > 0f);

            engine.Trigger(SfxCue.HullCollision, SfxChannel.Effects, 1f, 0f);
            var postSteal = new float[256 * 2];
            engine.MixFrames(postSteal, 2);
            ComputeRms(postSteal); // Must remain strictly finite even though stolen tail crossed division by zero!
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PreemptedProducerSlotDoesNotHolBlockSubsequentReadyTriggers()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();
        string manifestPath = WriteTempManifest(@"{
  ""version"": 1,
  ""cues"": {
    ""UiClick"": { ""patch"": ""sfxr/blip.aqua"", ""trim"": 0.8, ""duration"": 0.2, ""polyphony"": 2 }
  },
  ""continuous"": {}
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;
            Assert.Equal(0, engine.FailedCompileCount);

            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var queueField = typeof(AquaSynthVoiceEngine).GetField("_commandQueue", flags)!;
            var writeHintField = typeof(AquaSynthVoiceEngine).GetField("_queueWriteHint", flags)!;
            var pendingField = typeof(AquaSynthVoiceEngine).GetField("_pendingSlotCount", flags)!;

            // Simulate Producer A claiming slot 0 (State = 1 Writing) and getting preempted before publishing State = 2 (Ready).
            var queue = (Array)queueField.GetValue(engine)!;
            object slot0 = queue.GetValue(0)!;
            var cmdType = slot0.GetType();
            cmdType.GetField("State")!.SetValue(slot0, 1); // SlotWriting
            cmdType.GetField("CueIndex")!.SetValue(slot0, (int)SfxCue.UiClick);
            cmdType.GetField("ChannelIndex")!.SetValue(slot0, (int)SfxChannel.Ui);
            cmdType.GetField("Intensity")!.SetValue(slot0, 1f);
            cmdType.GetField("Pan")!.SetValue(slot0, 0f);
            queue.SetValue(slot0, 0);
            writeHintField.SetValue(engine, 1);
            pendingField.SetValue(engine, 1);

            // Producer B enqueues trigger into slot 1 while slot 0 is stalled in Writing.
            engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, 1f, 0f);

            var buf = new float[1024 * 2];
            engine.MixFrames(buf, 2);

            // Producer B's trigger MUST drain and play immediately with zero HOL blocking!
            Assert.True(ComputeRms(buf) > 0.005f, "Ready trigger behind preempted producer slot was HOL-blocked");
            Assert.Equal(1, (int)pendingField.GetValue(engine)!); // Only slot 0 remains pending.

            // Drain B's tail, then let Producer A finish publishing slot 0 and verify slot 0 drains cleanly too.
            var drain = new float[4096 * 2];
            for (int i = 0; i < 4; i++) engine.MixFrames(drain, 2);

            slot0 = queue.GetValue(0)!;
            cmdType.GetField("State")!.SetValue(slot0, 2); // SlotReady
            queue.SetValue(slot0, 0);

            engine.MixFrames(buf, 2);
            Assert.True(ComputeRms(buf) > 0.005f, "Resumed Producer A slot failed to drain");
            Assert.Equal(0, (int)pendingField.GetValue(engine)!);
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task MultiThreadedTriggerContentionNeverDeadlocksOrSilentlyDrops()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();
        string manifestPath = WriteTempManifest(@"{
  ""version"": 1,
  ""cues"": {
    ""UiClick"": { ""patch"": ""sfxr/blip.aqua"", ""trim"": 0.5, ""duration"": 0.1, ""polyphony"": 1 }
  },
  ""continuous"": {}
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: false);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;

            // Install an empty CompiledCueBank so we hammer the lock-free MPSC queue at full CPU contention speed.
            var bankType = typeof(AquaSynthVoiceEngine).GetNestedType("CompiledCueBank", BindingFlags.NonPublic)!;
            var emptyBank = Activator.CreateInstance(bankType, null, Array.Empty<AquaSynthStreamingPatch>(), 1f, 64)!;
            var cueBanks = (Array)typeof(AquaSynthVoiceEngine).GetField("_cueBanks", flags)!.GetValue(engine)!;
            cueBanks.SetValue(emptyBank, (int)SfxCue.UiClick);

            const int producerCount = 4;
            const int triggersPerProducer = 2500;
            int producersDone = 0;
            Exception consumerEx = null;

            var consumer = Task.Run(() =>
            {
                var buf = new float[64 * 2];
                try
                {
                    while (Volatile.Read(ref producersDone) == 0)
                    {
                        engine.MixFrames(buf, 2);
                    }
                    // Final drain after all producers finish.
                    for (int i = 0; i < 4; i++) engine.MixFrames(buf, 2);
                }
                catch (Exception ex)
                {
                    consumerEx = ex;
                }
            });

            var producers = new Task[producerCount];
            for (int p = 0; p < producerCount; p++)
            {
                int id = p;
                producers[p] = Task.Run(() =>
                {
                    for (int i = 0; i < triggersPerProducer; i++)
                    {
                        engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, 0.5f + (id * 0.1f), (i % 3) - 1f);
                    }
                });
            }

            await Task.WhenAll(producers);
            Volatile.Write(ref producersDone, 1);
            await consumer;

            Assert.Null(consumerEx);
            var pendingField = typeof(AquaSynthVoiceEngine).GetField("_pendingSlotCount", flags)!;
            Assert.Equal(0, (int)pendingField.GetValue(engine)!);
            long totalTriggered = (long)producerCount * triggersPerProducer;
            Assert.True(engine.ConsumedTriggerCount > 0, "Expected consumer to drain triggers under contention");
            Assert.Equal(totalTriggered, engine.ConsumedTriggerCount + engine.DroppedTriggerCount);
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task DisposeIsBoundedDuringBusyCompileAndGuardsReentrantMixAndSweepsRetiredBanks()
    {
        var (patchesDir, _, faustHome, faustLib) = ResolveRuntimePaths();
        string manifestPath = WriteTempManifest(@"{
  ""version"": 1,
  ""cues"": {
    ""UiClick"": { ""patch"": ""sfxr/blip.aqua"", ""trim"": 0.7, ""duration"": 0.2, ""polyphony"": 1 }
  },
  ""continuous"": {}
}");

        try
        {
            // 1. Bounded Dispose() while compile worker is blocked inside a long task -> must not freeze caller thread.
            var engine1 = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: false);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var enqueueMethod = typeof(AquaSynthVoiceEngine).GetMethod("EnqueueCompileWork", flags)!;
            using var workerEntered = new ManualResetEventSlim(false);
            using var releaseWorker = new ManualResetEventSlim(false);
            enqueueMethod.Invoke(engine1, new object[]
            {
                (Action)(() =>
                {
                    workerEntered.Set();
                    releaseWorker.Wait(TimeSpan.FromSeconds(5));
                }),
                (Action)(() => { })
            });
            Assert.True(workerEntered.Wait(TimeSpan.FromSeconds(2)));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            engine1.Dispose();
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 500, $"Dispose() hung on busy compile worker for {sw.ElapsedMilliseconds} ms");
            Assert.False(engine1.IsCleanupFinalized); // Deferred until worker exits.

            releaseWorker.Set();
            for (int i = 0; i < 100 && !engine1.IsCleanupFinalized; i++) await Task.Delay(10);
            Assert.True(engine1.IsCleanupFinalized, "Deferred native cleanup did not run after compile worker exited");

            // 2. Non-reentrant MixFrames() guard + deterministic retired-bank sweep.
            using var engine2 = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine2.InitialCompilationTask;
            Assert.Equal(0, engine2.FailedCompileCount);

            var mixActiveField = typeof(AquaSynthVoiceEngine).GetField("_mixActive", flags)!;
            var genField = typeof(AquaSynthVoiceEngine).GetField("_audioGeneration", flags)!;
            long genBefore = (long)genField.GetValue(engine2)!;
            mixActiveField.SetValue(engine2, 1);
            var reentrantBuf = new float[64 * 2];
            Array.Fill(reentrantBuf, 0.9f);
            engine2.MixFrames(reentrantBuf, 2);
            mixActiveField.SetValue(engine2, 0);

            Assert.Equal(1, engine2.ReentrantMixDropCount);
            Assert.Equal(genBefore, (long)genField.GetValue(engine2)!);
            Assert.All(reentrantBuf, s => Assert.Equal(0f, s));

            // Reload patch and verify retired bank is swept deterministically after 2 audio generations (explicit SweepRetiredBanks).
            string replacement = File.ReadAllText(Path.Combine(patchesDir, "sfxr", "hit.aqua"));
            Assert.True(await engine2.ReloadPatchAsync(SfxCue.UiClick, replacement, trim: 0.7f, durationSeconds: 0.2f, polyphony: 1));
            Assert.Equal(1, engine2.RetiredBankCount);

            var buf = new float[128 * 2];
            engine2.MixFrames(buf, 2);
            engine2.MixFrames(buf, 2);
            Assert.Equal(0, engine2.SweepRetiredBanks());
            Assert.Equal(0, engine2.RetiredBankCount);

            // Second reload verifies the compile worker's automatic RetiredSweepPollMs background sweep (no manual call).
            string replacement2 = File.ReadAllText(Path.Combine(patchesDir, "sfxr", "blip.aqua"));
            Assert.True(await engine2.ReloadPatchAsync(SfxCue.UiClick, replacement2, trim: 0.7f, durationSeconds: 0.2f, polyphony: 1));
            Assert.Equal(1, engine2.RetiredBankCount);
            engine2.MixFrames(buf, 2);
            engine2.MixFrames(buf, 2);
            for (int i = 0; i < 60 && engine2.RetiredBankCount > 0; i++) await Task.Delay(25);
            Assert.Equal(0, engine2.RetiredBankCount);

            // 3. Audio-thread-initiated deferred cleanup (onAudioThread: true -> ThreadPool finalization) when Dispose() hits active MixFrames.
            var engine3 = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: false);
            var cleanupClaimedField = typeof(AquaSynthVoiceEngine).GetField("_cleanupClaimed", flags)!;
            mixActiveField.SetValue(engine3, 1);
            var swAudio = System.Diagnostics.Stopwatch.StartNew();
            engine3.Dispose();
            swAudio.Stop();
            Assert.True(swAudio.ElapsedMilliseconds < 500, $"Dispose() hung on active MixFrames for {swAudio.ElapsedMilliseconds} ms");
            Assert.Equal(0, (int)cleanupClaimedField.GetValue(engine3)!);
            Assert.False(engine3.IsCleanupFinalized);

            mixActiveField.SetValue(engine3, 0);
            var deferredMethod = typeof(AquaSynthVoiceEngine).GetMethod("TryFinalizeDeferredCleanup", flags)!;
            deferredMethod.Invoke(engine3, new object[] { true });
            for (int i = 0; i < 100 && !engine3.IsCleanupFinalized; i++) await Task.Delay(10);
            Assert.Equal(1, (int)cleanupClaimedField.GetValue(engine3)!);
            Assert.True(engine3.IsCleanupFinalized, "Audio-thread-triggered deferred native cleanup did not finalize");
            // Verify native scratch GCHandles are actually freed once IsCleanupFinalized reports true.
            var leftHandle = (System.Runtime.InteropServices.GCHandle)typeof(AquaSynthVoiceEngine).GetField("_scratchLeftHandle", flags)!.GetValue(engine3)!;
            Assert.False(leftHandle.IsAllocated);
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }

    [Fact]
    public async Task PerSampleGainRampingSmoothMuteResetAndStealFadeOutEliminateClicks()
    {
        var (_, _, faustHome, faustLib) = ResolveRuntimePaths();
        string tempDir = Path.Combine(Path.GetTempPath(), "aetheria-ramp-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "dc.dsp"), "process = 0.5;\n");
        string manifestPath = Path.Combine(tempDir, "manifest.json");
        File.WriteAllText(manifestPath, @"{
  ""version"": 1,
  ""cues"": {
    ""UiClick"": { ""patch"": ""dc.dsp"", ""trim"": 1.0, ""duration"": 0.5, ""polyphony"": 1 }
  },
  ""continuous"": {
    ""Thruster"": { ""patch"": ""dc.dsp"", ""trim"": 1.0 }
  }
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, tempDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;
            Assert.Equal(0, engine.FailedCompileCount);

            // 1. Per-sample continuous gain ramp inside a single 2048-frame chunk (no flat block quantization).
            engine.SetContinuous(new FlightSfxState(1f, 0f, 0f, false, false));
            var rampBuf = new float[2048 * 2];
            engine.MixFrames(rampBuf, 2);
            ComputeRms(rampBuf);

            Assert.True(rampBuf[0] < 0.01f, $"Expected smooth ramp start near 0, got {rampBuf[0]}");
            Assert.True(rampBuf[512 * 2] > rampBuf[0] + 0.05f, "Gain did not ramp smoothly across first quarter");
            Assert.True(rampBuf[1536 * 2] > rampBuf[512 * 2] + 0.05f, "Gain did not ramp smoothly across third quarter");
            for (int f = 1; f < 2048; f++)
            {
                float stepDelta = Math.Abs(rampBuf[f * 2] - rampBuf[(f - 1) * 2]);
                Assert.True(stepDelta < 0.005f, $"Block zipper/step detected at frame {f}: delta={stepDelta}");
            }

            // Settle continuous slot near steady 0.5, then mute -> must ramp smoothly to 0 instead of snapping!
            for (int i = 0; i < 6; i++) engine.MixFrames(rampBuf, 2);
            float preMuteLevel = rampBuf[(2048 - 1) * 2];
            Assert.True(preMuteLevel > 0.45f, $"Expected settled DC level > 0.45, got {preMuteLevel}");

            engine.ApplyAudioSettings(new PlayerAudioSettings { MasterVolume = 1f, EffectsVolume = 1f, Muted = true });
            var muteBuf = new float[2048 * 2];
            engine.MixFrames(muteBuf, 2);
            ComputeRms(muteBuf);

            Assert.True(Math.Abs(muteBuf[0] - preMuteLevel) < 0.01f, $"Hard mute pop at sample 0: {preMuteLevel} -> {muteBuf[0]}");
            Assert.True(muteBuf[(2048 - 1) * 2] < 0.01f, $"Muted signal failed to decay cleanly: end={muteBuf[(2048 - 1) * 2]}");
            for (int f = 1; f < 2048; f++)
            {
                float stepDelta = Math.Abs(muteBuf[f * 2] - muteBuf[(f - 1) * 2]);
                Assert.True(stepDelta < 0.01f, $"Mute ramp discontinuity at frame {f}: delta={stepDelta}");
            }

            // Finish gating off so continuous voice resets cleanly; then unmute and assert smooth ramp-up from 0.
            for (int i = 0; i < 4; i++) engine.MixFrames(muteBuf, 2);
            Assert.Equal(0f, ComputeRms(muteBuf));

            engine.SetContinuous(default);
            engine.ApplyAudioSettings(new PlayerAudioSettings { MasterVolume = 1f, EffectsVolume = 1f, Muted = false });

            // 2. Voice stealing fade-out: trigger polyphony-1 DC cue hard-left, then steal hard-right -> left must fade smoothly!
            engine.Trigger(SfxCue.UiClick, SfxChannel.Effects, 1f, -1f);
            var stealBefore = new float[256 * 2];
            engine.MixFrames(stealBefore, 2);
            float leftBeforeSteal = stealBefore[(256 - 1) * 2];
            Assert.True(leftBeforeSteal > 0.45f, $"Expected hard-left DC level > 0.45, got {leftBeforeSteal}");

            engine.Trigger(SfxCue.UiClick, SfxChannel.Effects, 1f, 1f);
            var stealAfter = new float[512 * 2];
            engine.MixFrames(stealAfter, 2);
            ComputeRms(stealAfter);

            // Sample 0 of left channel continues from pre-steal level instead of snapping to 0, then decays smoothly to 0.
            Assert.True(Math.Abs(stealAfter[0] - leftBeforeSteal) < 0.02f, $"Voice steal hard click on left channel: {leftBeforeSteal} -> {stealAfter[0]}");
            Assert.Equal(0f, stealAfter[(512 - 1) * 2], 4);
            for (int f = 1; f < 512; f++)
            {
                float leftDelta = Math.Abs(stealAfter[f * 2] - stealAfter[(f - 1) * 2]);
                Assert.True(leftDelta < 0.02f, $"Voice steal fade discontinuity at frame {f}: delta={leftDelta}");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    // Salty Wave 2 P1 #5: Continuous Faust DSP voices must ramp smoothly to 0 on Pause and when sim refresh lease expires,
    // never sticking roaring forever, and resume cleanly when unpaused or refreshed.
    [Fact]
    public async Task ContinuousVoicesRampSmoothlyToZeroOnPauseAndLeaseExpiryAndResumeCleanly()
    {
        var (_, _, faustHome, faustLib) = ResolveRuntimePaths();
        string tempDir = Path.Combine(Path.GetTempPath(), "aetheria-pause-lease-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "dc.dsp"), "process = 0.5;\n");
        string manifestPath = Path.Combine(tempDir, "manifest.json");
        File.WriteAllText(manifestPath, @"{
  ""version"": 1,
  ""cues"": {},
  ""continuous"": {
    ""Thruster"": { ""patch"": ""dc.dsp"", ""trim"": 1.0 },
    ""Mining"": { ""patch"": ""dc.dsp"", ""trim"": 0.6 },
    ""Tractor"": { ""patch"": ""dc.dsp"", ""trim"": 0.4 }
  }
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, tempDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;
            Assert.Equal(0, engine.FailedCompileCount);

            var active = new FlightSfxState(1f, 0f, 0f, miningActive: true, tractorActive: true);
            engine.SetContinuous(active);
            var buf = new float[2048 * 2];
            for (int i = 0; i < 6; i++) engine.MixFrames(buf, 2);
            float settled = buf[(2048 - 1) * 2];
            Assert.True(settled > 0.7f, $"Expected settled continuous mix > 0.7, got {settled}");

            // 1. Explicit Pause ramps smoothly to 0 with zero click and reaches full silence.
            engine.SetContinuousPaused(true);
            Assert.True(engine.IsContinuousPaused);
            engine.MixFrames(buf, 2);
            ComputeRms(buf);
            Assert.True(Math.Abs(buf[0] - settled) < 0.02f, $"Pause click at sample 0: {settled} -> {buf[0]}");
            Assert.True(buf[(2048 - 1) * 2] < 0.02f, $"Pause ramp failed to decay: end={buf[(2048 - 1) * 2]}");
            for (int f = 1; f < 2048; f++)
            {
                float delta = Math.Abs(buf[f * 2] - buf[(f - 1) * 2]);
                Assert.True(delta < 0.015f, $"Pause ramp step discontinuity at frame {f}: delta={delta}");
            }
            for (int i = 0; i < 4; i++) engine.MixFrames(buf, 2);
            Assert.Equal(0f, ComputeRms(buf));

            // Unpause resumes smoothly back to audible output.
            engine.SetContinuousPaused(false);
            Assert.False(engine.IsContinuousPaused);
            for (int i = 0; i < 6; i++) engine.MixFrames(buf, 2);
            Assert.True(ComputeRms(buf) > 0.7f, "Expected continuous voices to resume cleanly after unpause");

            // 2. Freshness lease expiry + Tactical View RefreshContinuousLease() non-pulsing + silent when zeroed.
            engine.SetContinuousTimeoutSeconds(0.15f); // ~6615 frames @ 44.1 kHz
            engine.SetContinuous(active);
            // Simulate 0.6s (> 4x lease window) of Tactical View slow-mo where SetContinuous is NOT called
            // but SfxRouter.Update() calls RefreshContinuousLease() each frame -> must stay steady without pulsing!
            for (int i = 0; i < 14; i++)
            {
                engine.RefreshContinuousLease();
                engine.MixFrames(buf, 2); // 2048 frames (~46ms)
                Assert.True(ComputeRms(buf) > 0.7f, $"Tactical RefreshContinuousLease pulsed audio at step {i}: RMS={ComputeRms(buf)}");
            }

            // Stop refreshing and advance past lease + ramp tail -> must ramp smoothly to full silence!
            for (int i = 0; i < 16; i++) engine.MixFrames(buf, 2);
            Assert.Equal(0f, ComputeRms(buf));

            // Soul r2 P1 #1: Calling RefreshContinuousLease() AFTER a lease has already expired must NEVER
            // resurrect silenced voices — only a fresh SetContinuous() may re-arm an expired lease.
            for (int i = 0; i < 10; i++)
            {
                engine.RefreshContinuousLease();
                engine.MixFrames(buf, 2);
                Assert.Equal(0f, ComputeRms(buf));
            }

            // Refreshing SetContinuous re-engages cleanly.
            engine.SetContinuous(active);
            for (int i = 0; i < 2; i++) engine.MixFrames(buf, 2);
            Assert.True(ComputeRms(buf) > 0.25f, "Expected continuous voice to re-engage on fresh SetContinuous");

            // Once zeroed via SetContinuous(default) (e.g. UiMenuOpen / dock / death), RefreshContinuousLease()
            // must NEVER resurrect silenced voices!
            engine.SetContinuous(default);
            for (int i = 0; i < 10; i++)
            {
                engine.RefreshContinuousLease();
                engine.MixFrames(buf, 2);
            }
            Assert.Equal(0f, ComputeRms(buf));

            // 3. Re-enabling timeout from disabled (0 -> 0.15s) after frames have already been mixed must publish
            // a fresh deadline BEFORE enabling timeout so the immediately following MixFrames never falsely expires.
            engine.SetContinuousTimeoutSeconds(0f);
            engine.SetContinuous(active);
            for (int i = 0; i < 6; i++) engine.MixFrames(buf, 2);
            Assert.True(ComputeRms(buf) > 0.7f);
            engine.SetContinuousTimeoutSeconds(0.15f);
            engine.MixFrames(buf, 2);
            Assert.True(ComputeRms(buf) > 0.7f, "Enabling SetContinuousTimeoutSeconds falsely expired active voice on first block");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    // Salty Wave 2 Soul P2 #7: TryResolveControlZone only strips a single root-module segment when controlPath
    // starts with '/', and records a diagnostic in LastError when a manifest controlPath fails to resolve.
    [Fact]
    public async Task ControlPathResolutionRequiresLeadingSlashForRootStripAndRecordsMissingDiagnostic()
    {
        var (_, _, faustHome, faustLib) = ResolveRuntimePaths();
        string tempDir = Path.Combine(Path.GetTempPath(), "aetheria-ctrlpath-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "p.dsp"), "declare name \"p\";\nv = hslider(\"lvl\", 0.5, 0.0, 1.0, 0.01);\nprocess = 0.25 * v;\n");
        string manifestPath = Path.Combine(tempDir, "manifest.json");
        File.WriteAllText(manifestPath, @"{
  ""version"": 1,
  ""cues"": {},
  ""continuous"": {
    ""Thruster"": { ""patch"": ""p.dsp"", ""trim"": 1.0, ""controlPath"": ""/p/lvl"", ""minControl"": 0.0, ""maxControl"": 1.0 },
    ""Rcs"": { ""patch"": ""p.dsp"", ""trim"": 1.0, ""controlPath"": ""wronggroup/lvl"", ""minControl"": 0.0, ""maxControl"": 1.0 }
  }
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, tempDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: true);
            await engine.InitialCompilationTask;
            Assert.Equal(0, engine.FailedCompileCount);

            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var contVoices = (Array)typeof(AquaSynthVoiceEngine).GetField("_continuousVoices", flags)!.GetValue(engine)!;
            object thrusterVoice = contVoices.GetValue((int)AquaSynthVoiceEngine.ContinuousSlot.Thruster)!;
            object rcsVoice = contVoices.GetValue((int)AquaSynthVoiceEngine.ContinuousSlot.Rcs)!;

            // Leading '/' OSC path "/p/lvl" resolves to module-relative "lvl".
            Assert.NotEqual(IntPtr.Zero, (IntPtr)thrusterVoice.GetType().GetField("ControlZone")!.GetValue(thrusterVoice)!);
            // Relative "wronggroup/lvl" (no leading '/') must NOT silently strip "wronggroup" and bind unrelated "lvl",
            // and must record a diagnostic in LastError.
            Assert.Equal(IntPtr.Zero, (IntPtr)rcsVoice.GetType().GetField("ControlZone")!.GetValue(rcsVoice)!);
            Assert.Contains("wronggroup/lvl", engine.LastError, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
