/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
}
