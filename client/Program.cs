/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Diagnostics;
using System.Runtime.InteropServices;
using Aetheria.Client.Input;
using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using CultMath;
using Fensalir.Contracts.Input;
using Fensalir.D3D12;
using Fensalir.D3D12.Platform;

namespace Aetheria.Client;

public static class Program
{
    public const uint DefaultWidth = 1280;
    public const uint DefaultHeight = 720;
    public const string DefaultHullName = "Naga-Vayu";

    public static int Main(string[] args)
    {
        var headless = false;
        var enableGbv = false;
        var frames = 8;
        string capturePath = null;
        string dataRoot = null;
        string hullName = DefaultHullName;
        uint? seed = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase))
                headless = true;
            else if (string.Equals(arg, "--gbv", StringComparison.OrdinalIgnoreCase))
                enableGbv = true;
            else if (string.Equals(arg, "--frames", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out var f))
                frames = Math.Max(1, f);
            else if (string.Equals(arg, "--capture", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                capturePath = args[++i];
            else if (arg.StartsWith("--data-root=", StringComparison.OrdinalIgnoreCase))
                dataRoot = arg.Substring("--data-root=".Length).Trim('"');
            else if (arg.StartsWith("--hull=", StringComparison.OrdinalIgnoreCase))
                hullName = arg.Substring("--hull=".Length).Trim('"');
            else if (arg.StartsWith("--seed=", StringComparison.OrdinalIgnoreCase) && uint.TryParse(arg.Substring("--seed=".Length), out var s) && s != 0u)
                seed = s;
        }

        if (headless)
            return RunHeadless(dataRoot, seed, frames, capturePath, enableGbv, hullName);

        return RunInteractive(dataRoot, seed, hullName);
    }

    private static int RunHeadless(string dataRoot, uint? seed, int frames, string capturePath, bool enableGbv, string hullName)
    {
        Console.WriteLine($"[Aetheria] Headless Fensalir v2 boot (frames={frames}, gbv={enableGbv}, hull='{hullName}')...");
        using var session = AetheriaSession.BootDemoTerminus(dataRoot, seed, hullNameOverride: hullName);
        using var device = FensalirDevice.CreateHeadless(
            DefaultWidth,
            DefaultHeight,
            enableDebugLayer: enableGbv,
            enableGpuBasedValidation: enableGbv);
        using var renderer = new AetheriaSceneRenderer(device, session, DefaultWidth, DefaultHeight);

        var pilot = new PilotInputDriver();
        pilot.Bind(session.PlayerShip);
        // Gentle forward thrust + slight yaw so ships move and write non-zero motion vectors.
        pilot.SetScriptedInput(new float2(0.0f, 0.85f), 0.25f, fire: false);

        const float fixedDt = 1f / 30f;
        ulong ticks = 0;
        var wallClock = Stopwatch.StartNew();
        var lastSec = wallClock.Elapsed.TotalSeconds;
        var fpsSmoothed = 0f;
        for (var i = 0; i < frames; i++)
        {
            pilot.FeedCommand();
            var ran = session.Clock.Advance(fixedDt, dt => session.Zone.Update(dt));
            if (ran == 0)
            {
                session.Zone.Update(session.Clock.Step);
                ticks++;
            }
            else
            {
                ticks += (ulong)ran;
            }

            var nowSec = wallClock.Elapsed.TotalSeconds;
            var frameWallDt = nowSec - lastSec;
            lastSec = nowSec;
            if (frameWallDt > 1e-4)
            {
                var instFps = (float)(1.0 / frameWallDt);
                fpsSmoothed = fpsSmoothed <= 0f ? instFps : fpsSmoothed * 0.8f + instFps * 0.2f;
            }

            var isLast = i == frames - 1;
            renderer.RenderFrame(
                session,
                session.Clock.Lead,
                ticks,
                fps: fpsSmoothed,
                paused: false,
                captureReadback: isLast && !string.IsNullOrWhiteSpace(capturePath),
                presentSwapchain: false,
                dpiScale: 1.0f,
                wallTimeMs: wallClock.ElapsedMilliseconds);
        }

        device.WaitForIdle();

        if (!string.IsNullOrWhiteSpace(capturePath))
        {
            var fullPath = Path.GetFullPath(capturePath);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var bgra = device.ReadHeadlessBgraPixels();
            PngImageWriter.WriteBgra(fullPath, (int)DefaultWidth, (int)DefaultHeight, bgra);
            Console.WriteLine($"[Aetheria] Captured frame: {fullPath}");
        }

        if (enableGbv)
        {
            var errors = device.DrainValidationErrors();
            if (errors.Count > 0)
            {
                foreach (var err in errors)
                    Console.Error.WriteLine($"[D3D12 GBV] {err}");
                return 2;
            }
            Console.WriteLine("[Aetheria] D3D12 GBV validation errors: 0");
        }

        Console.WriteLine($"[Aetheria] Done. DrawItems={renderer.LastDrawItemCount}, Lights={renderer.LastLightCount}, RealGlbs={renderer.Assets.LoadedGlbCount}, ThingBatches={renderer.LastThingBatchCount}");
        return 0;
    }

    private static int RunInteractive(string dataRoot, uint? seed, string hullName)
    {
        Console.WriteLine($"[Aetheria] Booting DemoTerminus on Fensalir v2 (hull='{hullName}')...");
        using var session = AetheriaSession.BootDemoTerminus(dataRoot, seed, hullNameOverride: hullName);

        var input = new InputState();
        using var window = Win32Window.Create("Aetheria // Fensalir v2", (int)DefaultWidth, (int)DefaultHeight, input);
        using var device = FensalirDevice.CreateWindowed(window.Handle, DefaultWidth, DefaultHeight, enableDebugLayer: false);
        using var renderer = new AetheriaSceneRenderer(device, session, DefaultWidth, DefaultHeight);

        var pilot = new PilotInputDriver(window.Handle);
        pilot.Bind(session.PlayerShip);

        var clock = Stopwatch.StartNew();
        var lastSeconds = clock.Elapsed.TotalSeconds;
        var fpsSmoothed = 60f;
        ulong ticks = 0;
        var pendingW = (int)renderer.Width;
        var pendingH = (int)renderer.Height;
        var lastResizeChangeSec = 0.0;
        const double ResizeDebounceSeconds = 0.12;

        while (window.PumpMessages())
        {
            var now = clock.Elapsed.TotalSeconds;
            var dt = (float)Math.Clamp(now - lastSeconds, 0.0, 0.1);
            lastSeconds = now;
            if (dt > 1e-4f)
                fpsSmoothed = fpsSmoothed * 0.90f + (1f / dt) * 0.10f;

            // Win32Window clamps ClientWidth/Height to >= 1, so check IsMinimized and actual Win32 iconic/client rect state
            // BEFORE feeding input or advancing the sim clock so minimized windows release controls and pause cleanly.
            if (window.IsMinimized || IsWindowMinimizedOrEmpty(window.Handle))
            {
                pilot.ReleaseControls();
                input.BeginFrame();
                Thread.Sleep(16);
                continue;
            }

            pilot.FeedCommand(input, renderer.GetAimCameraContext());
            if (pilot.QuitRequested) break;

            if (MathF.Abs(pilot.ZoomDelta) > 0.01f)
                renderer.CameraDistance = Math.Clamp(renderer.CameraDistance - pilot.ZoomDelta * 3.0f, 14f, 160f);

            // Preserve session.Clock.Lead while paused so ships/orbits never snap backward on pause or forward on resume.
            if (!pilot.Paused)
            {
                var ran = session.Clock.Advance(dt, stepDt => session.Zone.Update(stepDt));
                ticks += (ulong)ran;
            }
            var lead = session.Clock.Lead;

            // Debounce interactive border-drag resize so dragging doesn't tear down & recompile all 6 passes per pixel.
            var clientW = window.ClientWidth;
            var clientH = window.ClientHeight;
            if (clientW != pendingW || clientH != pendingH)
            {
                pendingW = clientW;
                pendingH = clientH;
                lastResizeChangeSec = now;
            }
            else if (((uint)pendingW != renderer.Width || (uint)pendingH != renderer.Height) &&
                     (now - lastResizeChangeSec) >= ResizeDebounceSeconds)
            {
                renderer.Resize(pendingW, pendingH);
            }

            var dpiScale = QueryWindowDpiScale(window.Handle);
            renderer.RenderFrame(
                session,
                lead,
                ticks,
                fpsSmoothed,
                pilot.Paused,
                captureReadback: false,
                presentSwapchain: true,
                dpiScale: dpiScale,
                wallTimeMs: clock.ElapsedMilliseconds);

            input.BeginFrame();
        }

        device.WaitForIdle();
        return 0;
    }

    internal static bool IsWindowMinimizedOrEmpty(nint hwnd)
    {
        if (hwnd == 0) return false;
        if (IsIconic(hwnd)) return true;
        return GetClientRect(hwnd, out var rect) && ((rect.Right - rect.Left) <= 0 || (rect.Bottom - rect.Top) <= 0);
    }

    internal static float QueryWindowDpiScale(nint hwnd)
    {
        if (hwnd == 0) return 1.0f;
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            if (dpi > 0)
                return Math.Clamp(dpi / 96.0f, 0.5f, 4.0f);
        }
        catch
        {
            // Fallback to 1.0f on older hosts lacking GetDpiForWindow.
        }
        return 1.0f;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hWnd, out Win32Rect lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hWnd);
}
