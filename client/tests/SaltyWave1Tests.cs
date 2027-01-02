/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Aetheria.Client.Input;
using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using Aetheria.Client.Ui;
using Fensalir.Contracts.Input;
using Fensalir.D3D12;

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
        AssertOutwardFiniteGeometry(verts, inds, ref minX, ref maxX, ref minZ, ref maxZ);

        // Exact 20m x 20m contiguous span with zero gaps.
        Assert.Equal(20.0f, maxX - minX, 3);
        Assert.Equal(20.0f, maxZ - minZ, 3);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(5, 1)]
    [InlineData(1, 5)]
    [InlineData(7, 11)]
    public void CreateHullFromCells_Ship_HandlesSingleRowAndStandardShapes(int w, int h)
    {
        var cells = new bool[w, h];
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
            cells[x, y] = true;

        var hull = new HullData
        {
            Name = $"Ship_{w}x{h}",
            Shape = new Shape { Cells = cells },
        };

        var (verts, inds) = ProceduralGlbBuilder.CreateHullFromCells(hull, isStation: false, cellSize: 1.0f);
        Assert.True(verts.Length > 0);
        Assert.True(inds.Length > 0);

        var minX = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var minZ = float.PositiveInfinity;
        var maxZ = float.NegativeInfinity;
        AssertOutwardFiniteGeometry(verts, inds, ref minX, ref maxX, ref minZ, ref maxZ);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void CreateHullFromCells_RejectsNonPositiveOrNonFiniteCellSize(float badSize)
    {
        var hull = new HullData { Name = "BadScale", Shape = new Shape() };
        Assert.Throws<ArgumentOutOfRangeException>(() => ProceduralGlbBuilder.CreateHullFromCells(hull, isStation: false, badSize));
    }

    [Fact]
    public void ComputeRetireFrameId_NeverRetiresBeforeLastUsedFrame()
    {
        Assert.Equal(50UL, AetheriaAssetCache.ComputeRetireFrameId(currentFrameId: 0UL, lastUsedFrame: 50UL));
        Assert.Equal(52UL, AetheriaAssetCache.ComputeRetireFrameId(currentFrameId: 52UL, lastUsedFrame: 50UL));
        Assert.Equal(10UL, AetheriaAssetCache.ComputeRetireFrameId(currentFrameId: 10UL, lastUsedFrame: 10UL));
    }

    [Fact]
    public void CanonicalizeGlbPath_NormalizesAliasesToSingleKey()
    {
        var dataRoot = FindAetheriaRoot();
        var direct = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.nakovalnya", "ship.glb");
        var aliased = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.naga-vayu", "..", "aetheria.nakovalnya", "ship.glb");
        Assert.Equal(
            AetheriaAssetCache.CanonicalizeGlbPath(direct),
            AetheriaAssetCache.CanonicalizeGlbPath(aliased),
            ignoreCase: true);
    }

    [Fact]
    public void HasRenderableHullGeometry_HandlesSyntheticMalformedAndHelperOnlyGlbs()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "aetheria-glb-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. Truncated 20-byte header claiming 16 MiB JSON chunk must be rejected without allocating.
            var corruptPath = Path.Combine(tmpDir, "corrupt.glb");
            var header = new byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 0x46546C67u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 2u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), 20u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), 16u * 1024u * 1024u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 0x4E4F534Au);
            File.WriteAllBytes(corruptPath, header);
            Assert.False(AetheriaAssetCache.HasRenderableHullGeometry(corruptPath));

            // 2. Null or negative mesh indices must not be classified as renderable hull geometry.
            var badMeshPath = Path.Combine(tmpDir, "badmesh.glb");
            WriteSyntheticGlbJson(badMeshPath, "{\"meshes\":[{}],\"nodes\":[{\"name\":\"primary\",\"mesh\":null},{\"name\":\"secondary\",\"mesh\":-1},{\"name\":\"accent\",\"mesh\":5}]}");
            Assert.False(AetheriaAssetCache.HasRenderableHullGeometry(badMeshPath));

            // 3. Helper/mount-only nodes including Hull Collider.001, shield, tractor.
            var helperOnlyPath = Path.Combine(tmpDir, "helpers.glb");
            WriteSyntheticGlbJson(helperOnlyPath, "{\"meshes\":[{}],\"nodes\":[{\"name\":\"Hull Collider.001\",\"mesh\":0},{\"name\":\"shield\",\"mesh\":0},{\"name\":\"tractor\",\"mesh\":0},{\"name\":\"thruster.main\",\"mesh\":0},{\"name\":\"radiator.dorsal\",\"mesh\":0}]}");
            Assert.False(AetheriaAssetCache.HasRenderableHullGeometry(helperOnlyPath));

            // 4. Real authored hull body node.
            var bodyPath = Path.Combine(tmpDir, "body.glb");
            WriteSyntheticGlbJson(bodyPath, "{\"meshes\":[{}],\"nodes\":[{\"name\":\"Hull Collider\",\"mesh\":0},{\"name\":\"primary\",\"mesh\":0}]}");
            Assert.True(AetheriaAssetCache.HasRenderableHullGeometry(bodyPath));
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void HasRenderableHullGeometry_DistinguishesMountOnlyFromAuthoredHulls()
    {
        var dataRoot = FindAetheriaRoot();
        var barnacleLeech = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.barnacle-leech", "ship.glb");
        var nagaVayu = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.naga-vayu", "ship.glb");
        var nakovalnya = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.nakovalnya", "ship.glb");
        var arsenal = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.arsenal-depot", "ship.glb");
        var refinery = Path.Combine(dataRoot, "GameData", "Mods", "aetheria.seized-refinery", "ship.glb");

        if (IsLfsPointer(barnacleLeech) || IsLfsPointer(nagaVayu) || IsLfsPointer(nakovalnya))
            return;

        Assert.False(AetheriaAssetCache.HasRenderableHullGeometry(barnacleLeech));
        Assert.True(AetheriaAssetCache.HasRenderableHullGeometry(nagaVayu));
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
    [InlineData(640, 14, true)]
    [InlineData(8, 8, true)]
    [InlineData(1, 1, true)]
    public void ComputeHudLayout_ZeroOverlapAndInBounds(double w, double h, bool expectStacked)
    {
        var layout = AetheriaHudBuilder.ComputeHudLayout(w, h);
        Assert.Equal(expectStacked, layout.Stacked);

        var rects = new[] { layout.Top, layout.Vitals, layout.Target };
        foreach (var r in rects)
        {
            Assert.True(double.IsFinite(r.Left) && double.IsFinite(r.Top) && double.IsFinite(r.Width) && double.IsFinite(r.Height));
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
    public void ComputeHudLayout_SanitizesNaNAndInfinity()
    {
        var layout = AetheriaHudBuilder.ComputeHudLayout(double.NaN, double.PositiveInfinity);
        foreach (var r in new[] { layout.Top, layout.Vitals, layout.Target })
        {
            Assert.True(double.IsFinite(r.Left) && double.IsFinite(r.Top) && double.IsFinite(r.Width) && double.IsFinite(r.Height));
            Assert.True(r.Width > 0 && r.Height > 0);
        }
    }

    [Fact]
    public void BootDemoTerminus_HullOverride_PreservesIsPlayerShip()
    {
        var dataRoot = FindAetheriaRoot();
        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u, hullNameOverride: "Naga-Vayu");
        Assert.Equal("Naga-Vayu", session.PlayerShip.HullData?.Name, ignoreCase: true);
        Assert.True(session.PlayerShip.IsPlayerShip);
    }

    [Fact]
    public void PilotInputDriver_FocusLossReleasesControls_DiscreteCounts_PausedNoLeak_BindReleasesOldShip()
    {
        var dataRoot = FindAetheriaRoot();
        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u, hullNameOverride: "Naga-Vayu");
        var ship = session.PlayerShip;
        Assert.NotNull(ship.Shield);

        // 1. Focus loss blocks WheelDelta and releases latched Movement/Turn/Fire even when windowHandle == 0.
        Assert.NotEmpty(ship.Weapons);
        var driver = new PilotInputDriver(windowHandle: 0);
        driver.Bind(ship);

        var input = new InputState();
        input.SetFocused(true);
        input.SetKey(KeyCode.W, isDown: true);
        input.SetKey(KeyCode.Q, isDown: true);
        input.SetKey(KeyCode.Space, isDown: true);
        input.AddWheelDelta(2.5f);
        driver.FeedCommand(input);
        Assert.Equal(2.5f, driver.ZoomDelta);
        Assert.Equal(1.0f, ship.Command.Movement.Value.y, 4);
        Assert.Equal(-1.0f, ship.Command.Turn.Value.Resolve(ship), 4);
        Assert.All(ship.Weapons, w => Assert.True(ship.Command.Pulls(w)));

        // Losing focus resets thrust/turn/zoom and queues weapon releases.
        input.SetFocused(false);
        input.AddWheelDelta(4.0f);
        driver.FeedCommand(input);
        Assert.Equal(0f, driver.ZoomDelta);
        Assert.Equal(0f, ship.Command.Movement.Value.x, 4);
        Assert.Equal(0f, ship.Command.Movement.Value.y, 4);
        Assert.Equal(0f, ship.Command.Turn.Value.Resolve(ship), 4);
        Assert.All(ship.Weapons, w =>
        {
            Assert.True(ship.Command.Commands(w));
            Assert.False(ship.Command.Pulls(w));
        });

        // Apply once to clear one-shots cleanly before counting tests.
        PilotApplier.Apply(ship);

        // 2. Two fast H taps in one frame preserve counting semantics (two flips cancel -> HeatsinksEnabled unchanged).
        var sinksBefore = ship.HeatsinksEnabled;
        input.BeginFrame();
        input.SetFocused(true);
        input.SetKey(KeyCode.H, isDown: true);
        input.SetKey(KeyCode.H, isDown: false);
        input.SetKey(KeyCode.H, isDown: true);
        input.SetKey(KeyCode.H, isDown: false);
        driver.FeedCommand(input);
        PilotApplier.Apply(ship);
        Assert.Equal(sinksBefore, ship.HeatsinksEnabled);

        // 3. Re-entering movement and pausing preserves held ship command; pressing H while paused before P unpauses must not leak.
        input.BeginFrame();
        input.SetKey(KeyCode.W, isDown: true);
        input.SetKey(KeyCode.Q, isDown: true);
        driver.FeedCommand(input);
        Assert.Equal(1.0f, ship.Command.Movement.Value.y, 4);

        input.BeginFrame();
        input.SetKey(KeyCode.P, isDown: true);
        input.SetKey(KeyCode.P, isDown: false);
        driver.FeedCommand(input);
        Assert.True(driver.Paused);
        Assert.Equal(1.0f, ship.Command.Movement.Value.y, 4);
        Assert.Equal(-1.0f, ship.Command.Turn.Value.Resolve(ship), 4);

        // While paused: tap H, THEN tap P to unpause -> H happened while paused so HeatsinksEnabled must stay unchanged.
        sinksBefore = ship.HeatsinksEnabled;
        input.BeginFrame();
        input.SetKey(KeyCode.H, isDown: true);
        input.SetKey(KeyCode.H, isDown: false);
        input.SetKey(KeyCode.P, isDown: true);
        input.SetKey(KeyCode.P, isDown: false);
        driver.FeedCommand(input);
        PilotApplier.Apply(ship);
        Assert.False(driver.Paused);
        Assert.Equal(sinksBefore, ship.HeatsinksEnabled);

        // 4. Bind(otherShip) while firing emits release on previously bound ship.
        input.BeginFrame();
        input.SetKey(KeyCode.Space, isDown: true);
        driver.FeedCommand(input);
        var otherShip = session.Zone.Entities.OfType<Ship>().FirstOrDefault(s => !ReferenceEquals(s, ship));
        Assert.NotNull(otherShip);
        PilotApplier.Apply(ship);
        driver.Bind(otherShip);
        Assert.All(ship.Weapons, w =>
        {
            Assert.True(ship.Command.Commands(w));
            Assert.False(ship.Command.Pulls(w));
        });

        // 5. Single Escape pauses cleanly; Shift+Escape requests quit.
        driver.Bind(ship);
        input.BeginFrame();
        input.SetKey(KeyCode.Escape, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: false);
        driver.FeedCommand(input);
        Assert.True(driver.Paused);
        Assert.False(driver.QuitRequested);

        input.BeginFrame();
        input.SetKey(KeyCode.Escape, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: false);
        driver.FeedCommand(input);
        Assert.False(driver.Paused);
        Assert.False(driver.QuitRequested);

        input.BeginFrame();
        input.SetKey(KeyCode.LeftShift, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: false);
        driver.FeedCommand(input);
        Assert.True(driver.QuitRequested);
    }

    private static void AssertOutwardFiniteGeometry(
        PbrVertex[] verts,
        uint[] inds,
        ref float minX,
        ref float maxX,
        ref float minZ,
        ref float maxZ)
    {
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

        for (var i = 0; i < inds.Length; i += 3)
        {
            var a = verts[inds[i]];
            var b = verts[inds[i + 1]];
            var c = verts[inds[i + 2]];
            var geo = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            Assert.True(Vector3.Dot(geo, a.Normal) > 0f, $"Inward or degenerate triangle winding at index {i}.");
        }
    }

    private static void WriteSyntheticGlbJson(string path, string json)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var paddedLen = (jsonBytes.Length + 3) & ~3;
        var buf = new byte[20 + paddedLen];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), 0x46546C67u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)buf.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)paddedLen);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 0x4E4F534Au);
        jsonBytes.CopyTo(buf, 20);
        for (var i = 20 + jsonBytes.Length; i < buf.Length; i++) buf[i] = 0x20;
        File.WriteAllBytes(path, buf);
    }

    private static bool IsLfsPointer(string path)
    {
        if (!File.Exists(path)) return true;
        var head = File.ReadAllBytes(path).Take(20).ToArray();
        return Encoding.ASCII.GetString(head).StartsWith("version https://", StringComparison.Ordinal);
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
