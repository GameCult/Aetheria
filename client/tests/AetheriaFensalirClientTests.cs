/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using Aetheria.Client.Input;
using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using CultMath;
using Fensalir.D3D12;

namespace Aetheria.Client.Tests;

[Collection("D3D12Gpu")]
public sealed class AetheriaFensalirClientTests
{
    private const uint Width = 1280;
    private const uint Height = 720;

    [Fact]
    public void DemoTerminus_Renders8FramesWithFensalirV2_ZeroGbvErrors_SavesProofPng()
    {
        var dataRoot = FindAetheriaRoot();
        var proofPath = Path.Combine(dataRoot, "artifacts", "fensalir-aetheria", "aetheria_fensalir_c5b.png");
        Directory.CreateDirectory(Path.GetDirectoryName(proofPath)!);

        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u);
        Assert.NotNull(session.PlayerShip);
        Assert.NotNull(session.Settings);
        Assert.NotNull(session.Zone);
        Assert.True(session.Zone.Entities.Count > 0, "Expected live entities in DemoTerminus entrance zone.");

        using var device = FensalirDevice.CreateHeadless(
            Width,
            Height,
            enableDebugLayer: true,
            enableGpuBasedValidation: true);
        using var renderer = new AetheriaSceneRenderer(device, session, Width, Height);

        // Verify at least one real .glb hull loads cleanly from GameData/Mods/*/ship.glb.
        var availableMods = renderer.Assets.AvailableModIds().ToList();
        Assert.NotEmpty(availableMods);
        var loadedAnyRealGlb = false;
        foreach (var modId in availableMods)
        {
            if (renderer.Assets.TryGetOrLoadGlb(modId, out var glb) && glb.SubMeshes.Count > 0)
            {
                loadedAnyRealGlb = true;
                break;
            }
        }
        Assert.True(loadedAnyRealGlb, "Expected >= 1 real .glb hull loaded from GameData/Mods/*/ship.glb.");

        var pilot = new PilotInputDriver();
        pilot.Bind(session.PlayerShip);
        pilot.SetScriptedInput(new float2(0.0f, 0.85f), 0.25f, fire: false);

        // Step 24 sim ticks and render 8 Halton-jittered frames (3 ticks per frame).
        ulong ticks = 0;
        for (var frame = 0; frame < 8; frame++)
        {
            pilot.FeedCommand();
            for (var t = 0; t < 3; t++)
            {
                session.Zone.Update(session.Clock.Step);
                ticks++;
            }

            renderer.RenderFrame(
                session,
                lead: 0f,
                tickCount: ticks,
                fps: 60f,
                paused: false,
                captureReadback: frame == 7,
                presentSwapchain: false);
        }

        device.WaitForIdle();

        var validationErrors = device.DrainValidationErrors();
        Assert.True(
            validationErrors.Count == 0,
            $"Expected 0 D3D12 GBV validation errors, got {validationErrors.Count}:\n{string.Join("\n", validationErrors)}");

        var bgra = device.ReadHeadlessBgraPixels();
        PngImageWriter.WriteBgra(proofPath, (int)Width, (int)Height, bgra);
        Assert.True(File.Exists(proofPath), $"Proof PNG not written: {proofPath}");

        // Verify non-black luminance and HUD pixels present.
        double lumaSum = 0.0;
        var hudBrightPixels = 0;
        for (var y = 0; y < (int)Height; y++)
        {
            var row = y * (int)Width * 4;
            for (var x = 0; x < (int)Width; x++)
            {
                var off = row + x * 4;
                var b = bgra[off];
                var g = bgra[off + 1];
                var r = bgra[off + 2];
                var luma = (r * 0.299 + g * 0.587 + b * 0.114) / 255.0;
                Assert.True(double.IsFinite(luma));
                lumaSum += luma;

                if (y < 140 && x < 620 && luma > 0.45)
                    hudBrightPixels++;
            }
        }

        var meanLuma = lumaSum / (Width * Height);
        Assert.True(meanLuma > 0.01, $"Expected mean luminance > 0.01, got {meanLuma:F4}.");
        Assert.True(renderer.LastThingBatchCount >= 2, $"Expected >= 2 Thing HUD batches, got {renderer.LastThingBatchCount}.");
        Assert.True(hudBrightPixels > 120, $"Expected visible Thing HUD pixels in top bar, got {hudBrightPixels}.");
    }

    [Fact]
    public void Resize_MidSession_AndSwapchainBarrierTransition_ZeroGbvErrors()
    {
        var dataRoot = FindAetheriaRoot();
        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u);
        using var device = FensalirDevice.CreateHeadless(
            Width,
            Height,
            enableDebugLayer: true,
            enableGpuBasedValidation: true);
        using var renderer = new AetheriaSceneRenderer(device, session, Width, Height);

        // Render initial frame at 1280x720.
        renderer.RenderFrame(session, lead: 0f, tickCount: 1, fps: 60f, paused: false);

        // Ignore minimized dimensions.
        renderer.Resize(0, 0);
        Assert.Equal(Width, renderer.Width);
        Assert.Equal(Height, renderer.Height);

        // Resize mid-session to 640x360 and render another frame cleanly.
        renderer.Resize(640, 360);
        Assert.Equal(640u, renderer.Width);
        Assert.Equal(360u, renderer.Height);
        renderer.RenderFrame(session, lead: 0f, tickCount: 2, fps: 60f, paused: false);
        device.WaitForIdle();

        // Exercise Present -> RenderTarget -> Present barrier helper on a Present-initialized RT.
        using var presentRt = device.Device.CreateCommittedResource(
            Vortice.Direct3D12.HeapType.Default,
            Vortice.Direct3D12.ResourceDescription.Texture2D(
                FensalirDevice.BackBufferFormat,
                64,
                64,
                arraySize: 1,
                mipLevels: 1,
                sampleCount: 1,
                sampleQuality: 0,
                flags: Vortice.Direct3D12.ResourceFlags.AllowRenderTarget),
            Vortice.Direct3D12.ResourceStates.Present);
        var slot = renderer.FrameRing.BeginFrame();
        using (var cmd = device.Device.CreateCommandList<Vortice.Direct3D12.ID3D12GraphicsCommandList>(
            Vortice.Direct3D12.CommandListType.Direct, slot.DirectAllocator))
        {
            AetheriaSceneRenderer.TransitionPresentToRenderTarget(cmd, presentRt);
            AetheriaSceneRenderer.TransitionRenderTargetToPresent(cmd, presentRt);
            cmd.Close();
            device.DirectQueue.ExecuteCommandList(cmd);
        }
        renderer.FrameRing.EndFrame(device.DirectQueue);
        device.WaitForIdle();

        var validationErrors = device.DrainValidationErrors();
        Assert.True(
            validationErrors.Count == 0,
            $"Expected 0 D3D12 GBV validation errors after resize & barrier test, got {validationErrors.Count}:\n{string.Join("\n", validationErrors)}");
    }

    private static string FindAetheriaRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GameData", "Aetheria.cc")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException($"Could not locate GameData/Aetheria.cc above '{AppContext.BaseDirectory}'.");
    }
}
