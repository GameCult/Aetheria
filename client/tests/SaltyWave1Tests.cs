/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using Aetheria.Client.Input;
using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using Aetheria.Client.Ui;
using Fensalir.Contracts.Input;

namespace Aetheria.Client.Tests;

public sealed class SaltyWave1Tests
{
    [Fact]
    public void CreateHullFromCells_LargeGrid_NoDecimation_InteriorFacesCulled_OutwardNormals()
    {
        // 20x20 = 400 occupied cells (> old step=2 threshold of 256).
        const int side = 20;
        var cells = new bool[side, side];
        for (var x = 0; x < side; x++)
        for (var y = 0; y < side; y++)
            cells[x, y] = true;

        var hull = new HullData
        {
            Name = "TestPlate",
            Shape = new Shape { Cells = cells },
        };

        var (verts, inds) = ProceduralGlbBuilder.CreateHullFromCells(hull, isStation: true, cellSize: 1.0f);

        // Expected watertight quad count for a solid 20x20 plate:
        //   top (400) + bottom (400) + 4 perimeter walls (4 * 20 = 80) = 880 quads = 3520 verts, 5280 indices.
        Assert.Equal(880 * 4, verts.Length);
        Assert.Equal(880 * 6, inds.Length);

        var minX = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var minZ = float.PositiveInfinity;
        var maxZ = float.NegativeInfinity;
        foreach (var v in verts)
        {
            Assert.True(SimCoord.IsFinite(v.Position));
            Assert.True(SimCoord.IsFinite(v.Normal));
            Assert.InRange(v.Normal.Length(), 0.99f, 1.01f);
            minX = MathF.Min(minX, v.Position.X);
            maxX = MathF.Max(maxX, v.Position.X);
            minZ = MathF.Min(minZ, v.Position.Z);
            maxZ = MathF.Max(maxZ, v.Position.Z);
        }

        // Exact 20m x 20m contiguous span with zero gaps.
        Assert.Equal(20.0f, maxX - minX, 3);
        Assert.Equal(20.0f, maxZ - minZ, 3);

        // Verify triangle geometric normal aligns with vertex normal (outward CCW winding).
        for (var i = 0; i < inds.Length; i += 3)
        {
            var a = verts[inds[i]];
            var b = verts[inds[i + 1]];
            var c = verts[inds[i + 2]];
            var geo = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            Assert.True(Vector3.Dot(geo, a.Normal) > 0f, $"Inward triangle winding at index {i}.");
        }
    }

    [Fact]
    public void HasRenderableHullGeometry_DistinguishesMountOnlyFromAuthoredHulls()
    {
        var dataRoot = FindAetheriaRoot();
        var nagaVayu = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.naga-vayu", "ship.glb");
        var nakovalnya = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.nakovalnya", "ship.glb");
        var arsenal = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.arsenal-depot", "ship.glb");
        var refinery = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.seized-refinery", "ship.glb");

        Assert.False(AetheriaAssetCache.HasRenderableHullGeometry(nagaVayu));
        Assert.True(AetheriaAssetCache.HasRenderableHullGeometry(nakovalnya));
        Assert.True(AetheriaAssetCache.HasRenderableHullGeometry(arsenal));
        Assert.True(AetheriaAssetCache.HasRenderableHullGeometry(refinery));
    }

    [Fact]
    public void GetFactionColor_IsDeterministicAndBounded()
    {
        var faction = new Faction { Name = "Vanguard Syndicate" };
        var c1 = AetheriaAssetCache.GetFactionColor(faction);
        var c2 = AetheriaAssetCache.GetFactionColor(faction);

        Assert.Equal(c1, c2);
        Assert.True(SimCoord.IsFinite(c1));
        Assert.InRange(c1.X, 0f, 1f);
        Assert.InRange(c1.Y, 0f, 1f);
        Assert.InRange(c1.Z, 0f, 1f);
    }

    [Theory]
    [InlineData(1280, 720, false)]
    [InlineData(1024, 768, false)]
    [InlineData(800, 600, true)]
    [InlineData(640, 360, true)]
    [InlineData(320, 160, true)]
    public void ComputeHudLayout_ZeroOverlapAndInBounds(double w, double h, bool expectStacked)
    {
        var layout = AetheriaHudBuilder.ComputeHudLayout(w, h);
        Assert.Equal(expectStacked, layout.Stacked);

        var rects = new[] { layout.Top, layout.Vitals, layout.Target };
        foreach (var r in rects)
        {
            Assert.True(r.Width > 0 && r.Height > 0);
            Assert.True(r.Left >= -0.001, $"Left {r.Left} < 0 for {w}x{h}");
            Assert.True(r.Top >= -0.001, $"Top {r.Top} < 0 for {w}x{h}");
            Assert.True(r.Left + r.Width <= w + 0.001, $"Right {r.Left + r.Width} > {w}");
            Assert.True(r.Top + r.Height <= h + 0.001, $"Bottom {r.Top + r.Height} > {h}");
        }

        AssertNoOverlap(layout.Top, layout.Vitals, w, h);
        AssertNoOverlap(layout.Top, layout.Target, w, h);
        AssertNoOverlap(layout.Vitals, layout.Target, w, h);
    }

    [Fact]
    public void PilotInputDriver_UnfocusedBlocksWheel_FastTapNotDropped_PausePreservesCommand_EscTogglesPause()
    {
        var dataRoot = FindAetheriaRoot();
        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u);
        var ship = session.PlayerShip;

        // 1. Unfocused window blocks WheelDelta before reading it.
        var focusedGuardDriver = new PilotInputDriver(windowHandle: new nint(0x123456));
        focusedGuardDriver.Bind(ship);
        var unfocusedInput = new InputState();
        unfocusedInput.SetFocused(false);
        unfocusedInput.AddWheelDelta(4.0f);
        focusedGuardDriver.FeedCommand(unfocusedInput);
        Assert.Equal(0f, focusedGuardDriver.ZoomDelta);

        // 2. Active headless driver consumes buffered PendingEvents and held keys without GetAsyncKeyState.
        var driver = new PilotInputDriver(windowHandle: 0);
        driver.Bind(ship);

        var input = new InputState();
        input.SetFocused(true);
        input.SetKey(KeyCode.W, isDown: true);
        input.SetKey(KeyCode.Q, isDown: true);
        input.AddWheelDelta(2.5f);
        driver.FeedCommand(input);
        Assert.Equal(2.5f, driver.ZoomDelta);
        Assert.True(ship.Command.Movement.HasValue);
        Assert.Equal(1.0f, ship.Command.Movement.Value.y, 4);
        Assert.True(ship.Command.Turn.HasValue);
        Assert.Equal(-1.0f, ship.Command.Turn.Value.Resolve(ship), 4);

        // Fast press+release of P inside one frame must toggle Paused AND preserve held ship command.
        input.BeginFrame();
        input.SetKey(KeyCode.P, isDown: true);
        input.SetKey(KeyCode.P, isDown: false);
        driver.FeedCommand(input);
        Assert.True(driver.Paused);
        Assert.False(driver.QuitRequested);
        Assert.Equal(1.0f, ship.Command.Movement.Value.y, 4);
        Assert.Equal(-1.0f, ship.Command.Turn.Value.Resolve(ship), 4);

        // Single Escape resumes from pause instead of hard-quitting.
        input.BeginFrame();
        input.SetKey(KeyCode.Escape, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: false);
        driver.FeedCommand(input);
        Assert.False(driver.Paused);
        Assert.False(driver.QuitRequested);

        // Shift+Escape requests quit cleanly.
        input.BeginFrame();
        input.SetKey(KeyCode.LeftShift, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: false);
        driver.FeedCommand(input);
        Assert.True(driver.QuitRequested);
    }

    private static void AssertNoOverlap(AetheriaHudBuilder.HudCardRect a, AetheriaHudBuilder.HudCardRect b, double w, double h)
    {
        var separated =
            a.Left + a.Width <= b.Left + 0.001 ||
            b.Left + b.Width <= a.Left + 0.001 ||
            a.Top + a.Height <= b.Top + 0.001 ||
            b.Top + b.Height <= a.Top + 0.001;
        Assert.True(separated, $"HUD rects overlap at {w}x{h}: {a} vs {b}");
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
