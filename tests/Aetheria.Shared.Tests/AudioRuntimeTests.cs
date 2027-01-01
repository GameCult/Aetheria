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
    ""UiClick"": { ""patch"": ""sfx/ui-click.aqua"", ""trim"": 0.5, ""durationSeconds"": 0.1, ""polyphony"": 1 }
  },
  ""continuous"": {}
}");

        try
        {
            using var engine = new AquaSynthVoiceEngine(44100, patchesDir, manifestPath, faustHome, faustLib, startBackgroundCompilation: false);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;

            // NaN in ApplyAudioSettings and SetContinuous must clamp to 0 instead of poisoning smoothed gain.
            engine.ApplyAudioSettings(float.NaN, 1f, float.NaN, 1f, 1f, muted: false);
            var channelGains = (float[])typeof(AquaSynthVoiceEngine).GetField("_channelGains", flags)!.GetValue(engine)!;
            Assert.All(channelGains, g => Assert.Equal(0f, g));

            engine.SetContinuous(new FlightSfxState(float.NaN, float.NaN, float.NaN, miningActive: false, tractorActive: false));
            var continuousTargets = (float[])typeof(AquaSynthVoiceEngine).GetField("_continuousTargets", flags)!.GetValue(engine)!;
            Assert.All(continuousTargets, t => Assert.Equal(0f, t));

            // Install an empty CompiledCueBank for UiClick so Trigger enqueues into the MPSC ring buffer without native libfaust.
            var bankType = typeof(AquaSynthVoiceEngine).GetNestedType("CompiledCueBank", BindingFlags.NonPublic)!;
            var emptyBank = Activator.CreateInstance(bankType, null, Array.Empty<AquaSynthStreamingPatch>(), 1f, 64)!;
            var cueBanks = (Array)typeof(AquaSynthVoiceEngine).GetField("_cueBanks", flags)!.GetValue(engine)!;
            cueBanks.SetValue(emptyBank, (int)SfxCue.UiClick);

            // First trigger passes NaN intensity/pan; remaining 199 overflow the 128-slot ring buffer.
            engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, float.NaN, float.NaN);
            for (int i = 1; i < 200; i++)
            {
                engine.Trigger(SfxCue.UiClick, SfxChannel.Ui, 1.5f, 0.75f);
            }

            var writeField = typeof(AquaSynthVoiceEngine).GetField("_queueWriteIndex", flags)!;
            var readField = typeof(AquaSynthVoiceEngine).GetField("_queueReadIndex", flags)!;
            Assert.Equal(128, (int)writeField.GetValue(engine)!);
            Assert.Equal(0, (int)readField.GetValue(engine)!);

            // Slot 0 must still hold the first trigger's NaN-clamped values (0f, 0f), not trigger #128's (1.5f, 0.75f).
            var queue = (Array)typeof(AquaSynthVoiceEngine).GetField("_commandQueue", flags)!.GetValue(engine)!;
            object slot0 = queue.GetValue(0)!;
            var cmdType = slot0.GetType();
            Assert.Equal(0f, (float)cmdType.GetField("Intensity")!.GetValue(slot0)!);
            Assert.Equal(0f, (float)cmdType.GetField("Pan")!.GetValue(slot0)!);

            // Draining via MixFrames advances _queueReadIndex cleanly to 128.
            var buf = new float[64 * 2];
            engine.MixFrames(buf, 2);
            Assert.Equal(128, (int)readField.GetValue(engine)!);
            Assert.All(buf, s => Assert.False(float.IsNaN(s)));
        }
        finally
        {
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
        }
    }
}
