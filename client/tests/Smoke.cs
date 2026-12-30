/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Linq;
using Aetheria.Client.Input;
using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using Godot;

namespace Aetheria.Client.Tests;

// Headless verification harness for the Godot 4.7.2 C# client shell.
// Runs DemoTerminus (seed 42), checks physics settings, AetheriaSettingsData loaded from .cc,
// real GameData/Mods/*/ship.glb loading via HullVisualFactory, 90 scripted ticks (thrust+turn+fire),
// displacement > 0, SimCoord nose/forward alignment, and zero NaN poses.
public partial class Smoke : Node3D
{
    public override void _Ready()
    {
        try
        {
            RunChecks();
            GD.Print("AETHERIA_SMOKE PASS");
            GetTree().Quit(0);
        }
        catch (Exception ex)
        {
            GD.PushError($"AETHERIA_SMOKE FAIL: {ex}");
            GD.PrintErr($"AETHERIA_SMOKE FAIL: {ex.Message}");
            GetTree().Quit(1);
        }
    }

    private void RunChecks()
    {
        // 1. Engine configuration checks.
        Assert(Engine.PhysicsTicksPerSecond == 30,
            $"Expected PhysicsTicksPerSecond == 30, got {Engine.PhysicsTicksPerSecond}");
        var physicsEngine = ProjectSettings.GetSetting("physics/3d/physics_engine").AsString();
        Assert(physicsEngine == "Dummy",
            $"Expected physics/3d/physics_engine == 'Dummy', got '{physicsEngine}'");

        // 2. Boot DemoTerminus with deterministic seed 42 and settings from GameData/Aetheria.cc.
        using var session = AetheriaSession.BootDemoTerminus(seedOverride: 42u);
        Assert(session.Settings != null, "AetheriaSettingsData was null.");
        Assert(!string.IsNullOrWhiteSpace(session.Settings.StartingHullName),
            "AetheriaSettingsData.StartingHullName was empty.");
        Assert(session.PlayerShip != null, "PlayerShip was null.");
        Assert(session.Zone != null, "Zone was null.");
        var stations = session.Zone.Entities.OfType<OrbitalEntity>().Count();
        Assert(stations >= 1, $"Expected >= 1 station in DemoTerminus, got {stations}.");

        // 3. Verify real GameData/Mods/*/ship.glb loading via HullVisualFactory.
        var factory = new HullVisualFactory(session.ModsRoot, session.Cache);
        var loadedMod = factory.InstantiateModGlb("halcyon-cutwater");
        Assert(loadedMod != null, "Failed to load GameData/Mods/aetheria.halcyon-cutwater/ship.glb.");
        loadedMod.Free();
        Assert(factory.LoadedGlbCount >= 1, $"Expected LoadedGlbCount >= 1, got {factory.LoadedGlbCount}.");

        // 4. Verify SimCoord forward/nose alignment matches Entity.Direction & GlbFrame.
        var testDir = new CultMath.float2(0.6f, 0.8f);
        var basis = SimCoord.ToBasis(testDir);
        var fwd = basis.Z;
        Assert(Mathf.Abs(fwd.X - 0.6f) < 1e-4f && Mathf.Abs(fwd.Z - 0.8f) < 1e-4f && Mathf.Abs(fwd.Y) < 1e-4f,
            $"SimCoord.ToBasis Z axis mismatch: expected (0.6, 0, 0.8), got {fwd}");
        Assert(Mathf.Abs(basis.Determinant() - 1f) < 1e-4f,
            $"SimCoord.ToBasis must be right-handed orthonormal (det=+1), got {basis.Determinant()}");

        // 5. Mount ZoneView + PilotInputDriver and run 90 scripted ticks (thrust + turn + fire).
        var zoneView = new ZoneView { Name = "ZoneView" };
        AddChild(zoneView);
        zoneView.Bind(session.Zone, session.Settings, factory);

        var driver = new PilotInputDriver { Name = "PilotInputDriver" };
        AddChild(driver);
        driver.Bind(session.PlayerShip, null);
        driver.SetScriptedInput(new Vector2(0f, 1f), turn: 0.6f, fire: true);

        var startPos = session.PlayerShip.Position;
        var startDir = session.PlayerShip.Direction;
        var dt = SimClock.GameStep;

        for (var tick = 0; tick < 90; tick++)
        {
            driver.FeedCommand();
            RegionClock.Step(session.Zone, dt);
        }
        zoneView.UpdatePoses(0f);

        var endPos = session.PlayerShip.Position;
        var endDir = session.PlayerShip.Direction;
        var dx = endPos.x - startPos.x;
        var dz = endPos.z - startPos.z;
        var displacement = Mathf.Sqrt(dx * dx + dz * dz);

        Assert(displacement > 0.5f,
            $"Expected player ship displacement > 0.5 after 90 ticks, got {displacement:F3}");

        var dot = startDir.x * endDir.x + startDir.y * endDir.y;
        Assert(dot < 0.9999f,
            $"Expected player ship heading to rotate after 90 ticks of turn input, dot={dot:F6}");

        // 6. Verify rendered node forward alignment & zero NaN poses across every entity.
        foreach (var (entity, node) in zoneView.EntityNodes)
        {
            Assert(SimCoord.IsFinite(node.GlobalTransform),
                $"Non-finite transform on entity '{entity.Name}': {node.GlobalTransform}");
        }

        var playerNode = zoneView.EntityNodes[session.PlayerShip];
        var expectedFwd = SimCoord.SafeNormalize(session.PlayerShip.Direction);
        var actualFwd = playerNode.GlobalBasis.Z;
        var flatDot = actualFwd.X * expectedFwd.X + actualFwd.Z * expectedFwd.Y;
        var actualPlanarLen = Mathf.Sqrt(actualFwd.X * actualFwd.X + actualFwd.Z * actualFwd.Z);
        var cosAngle = actualPlanarLen > 1e-4f ? flatDot / actualPlanarLen : 0f;
        Assert(cosAngle > 0.95f,
            $"Player visual forward {actualFwd} diverged from Entity.Direction ({expectedFwd.X}, 0, {expectedFwd.Y}), cos={cosAngle:F4}");

        var basisFwd = SimCoord.ToBasis(session.PlayerShip.Direction).Z;
        var basisErr = Mathf.Sqrt(
            Mathf.Pow(basisFwd.X - expectedFwd.X, 2) +
            Mathf.Pow(basisFwd.Z - expectedFwd.Y, 2));
        Assert(basisErr < 1e-4f,
            $"SimCoord.ToBasis forward {basisFwd} diverged from Entity.Direction ({expectedFwd.X}, 0, {expectedFwd.Y}), err={basisErr:F6}");

        GD.Print($"[Smoke] seed={session.Seed} hull={session.Settings.StartingHullName} " +
                 $"stations={stations} entities={session.Zone.Entities.Count} " +
                 $"glbs={factory.LoadedGlbCount} disp={displacement:F2}m");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
