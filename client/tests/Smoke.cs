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

        // 3. Verify real GameData/Mods/*/ship.glb loading via HullVisualFactory (non-empty mesh + AABB).
        var factory = new HullVisualFactory(session.ModsRoot, session.Cache);
        var loadedMod = factory.InstantiateModGlb("halcyon-cutwater");
        Assert(loadedMod != null, "Failed to load GameData/Mods/aetheria.halcyon-cutwater/ship.glb.");
        var (meshCount, maxExtent) = InspectMeshBounds(loadedMod);
        loadedMod.Free();
        Assert(meshCount >= 1, $"Expected >= 1 MeshInstance3D in halcyon-cutwater GLB, got {meshCount}.");
        Assert(maxExtent > 0.01f, $"Expected non-zero AABB in halcyon-cutwater GLB, got {maxExtent:F4}.");
        Assert(factory.LoadedGlbCount >= 1, $"Expected LoadedGlbCount >= 1, got {factory.LoadedGlbCount}.");

        // 4. Verify LH Sim <-> RH Godot/glTF chirality contract non-tautologically:
        //    - Sim +X (starboard) -> Godot -X (screen-right)
        //    - Sim +Z (bow)       -> Godot +Z (forward)
        //    - ToBasis(dir) has det == +1
        //    - ToQuaternion(q) conjugates F * R_sim * F (det == +1) and matches ToBasis on pure yaw.
        var starboard = SimCoord.ToVector3(new CultMath.float3(1f, 0f, 0f));
        Assert(Mathf.Abs(starboard.X + 1f) < 1e-5f && Mathf.Abs(starboard.Y) < 1e-5f && Mathf.Abs(starboard.Z) < 1e-5f,
            $"Expected Sim +X (starboard) -> Godot (-1, 0, 0), got {starboard}");
        var bow = SimCoord.ToVector3(new CultMath.float3(0f, 0f, 1f));
        Assert(Mathf.Abs(bow.X) < 1e-5f && Mathf.Abs(bow.Y) < 1e-5f && Mathf.Abs(bow.Z - 1f) < 1e-5f,
            $"Expected Sim +Z (bow) -> Godot (0, 0, 1), got {bow}");
        var roundTrip = SimCoord.ToFloat3(starboard);
        Assert(Mathf.Abs(roundTrip.x - 1f) < 1e-5f && Mathf.Abs(roundTrip.z) < 1e-5f,
            $"SimCoord.ToFloat3 round-trip failed: {roundTrip}");

        var testDir = new CultMath.float2(0.6f, 0.8f); // starboard-leaning bow in Sim LH
        var basis = SimCoord.ToBasis(testDir);
        var fwd = basis.Z;
        Assert(Mathf.Abs(fwd.X + 0.6f) < 1e-4f && Mathf.Abs(fwd.Z - 0.8f) < 1e-4f && Mathf.Abs(fwd.Y) < 1e-4f,
            $"SimCoord.ToBasis Z axis mismatch: expected (-0.6, 0, 0.8), got {fwd}");
        Assert(Mathf.Abs(basis.Determinant() - 1f) < 1e-4f,
            $"SimCoord.ToBasis must be right-handed orthonormal (det=+1), got {basis.Determinant()}");

        // Pure Sim CW yaw +90 deg maps +Z (0,0,1) -> Sim +X (1,0,0) -> Godot -X (-1,0,0).
        var yaw90Cw = new CultMath.quaternion(0f, Mathf.Sin(Mathf.Pi * 0.25f), 0f, Mathf.Cos(Mathf.Pi * 0.25f));
        var godotQ = SimCoord.ToQuaternion(yaw90Cw);
        var godotQBasis = new Basis(godotQ);
        Assert(Mathf.Abs(godotQBasis.Determinant() - 1f) < 1e-4f,
            $"ToQuaternion basis det must be +1, got {godotQBasis.Determinant()}");
        Assert(godotQBasis.Z.DistanceTo(new Vector3(-1f, 0f, 0f)) < 1e-4f,
            $"Sim CW +90 yaw must point Godot +Z to (-1, 0, 0), got {godotQBasis.Z}");

        // 5. Mount ZoneView + PilotInputDriver and verify lateral D thrust (Sim +X -> Godot -X) and Q CCW turn.
        var zoneView = new ZoneView { Name = "ZoneView" };
        AddChild(zoneView);
        zoneView.Bind(session.Zone, session.Settings, factory);

        var driver = new PilotInputDriver { Name = "PilotInputDriver" };
        AddChild(driver);
        driver.Bind(session.PlayerShip, null);

        // 5a. Lateral starboard thrust (D => move.X = +1, no turn) must move toward Godot -X (screen-right).
        var latStartSim = session.PlayerShip.Position;
        var latStartGodot = SimCoord.ToVector3(latStartSim);
        driver.SetScriptedInput(new Vector2(1f, 0f), turn: 0f, fire: false);
        var dt = SimClock.GameStep;
        for (var tick = 0; tick < 30; tick++)
        {
            driver.FeedCommand();
            RegionClock.Step(session.Zone, dt);
        }
        var latEndGodot = SimCoord.ToVector3(session.PlayerShip.Position);
        var latDeltaX = latEndGodot.X - latStartGodot.X;
        var latDeltaZ = latEndGodot.Z - latStartGodot.Z;
        // Commanded Sim +X (starboard) must never push toward Godot +X (screen-left); Longinus may have minimal lateral thrust.
        Assert(session.PlayerShip.MovementDirection.x > 0.5f,
            $"Expected PilotCommand D to set Sim MovementDirection.x > 0.5, got {session.PlayerShip.MovementDirection}");
        Assert(latDeltaX <= 1e-4f,
            $"Expected lateral starboard (D) thrust not to move toward Godot +X (screen-left), got deltaX={latDeltaX:F6}, deltaZ={latDeltaZ:F6}");

        // 5b. Scripted forward + Q CCW turn (turn = -1 in Sim CW convention) + fire for 90 ticks.
        var startPos = session.PlayerShip.Position;
        var startDir = session.PlayerShip.Direction;
        driver.SetScriptedInput(new Vector2(0f, 1f), turn: -0.6f, fire: true);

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

        // 2D cross product (startDir x endDir) > 0 means CCW in Sim XZ (port / left turn).
        var turnCross = startDir.x * endDir.y - startDir.y * endDir.x;
        Assert(turnCross > 0.01f,
            $"Expected Q (turn=-0.6) to turn CCW (cross > 0), got cross={turnCross:F4}");

        // 6. Verify rendered node forward alignment & zero NaN poses across every entity.
        foreach (var (entity, node) in zoneView.EntityNodes)
        {
            Assert(SimCoord.IsFinite(node.GlobalTransform),
                $"Non-finite transform on entity '{entity.Name}': {node.GlobalTransform}");
        }

        var playerNode = zoneView.EntityNodes[session.PlayerShip];
        var expectedGodotFwd = SimCoord.ToVector3(new CultMath.float3(session.PlayerShip.Direction.x, 0f, session.PlayerShip.Direction.y)).Normalized();
        var actualFwd = playerNode.GlobalBasis.Z;
        var flatDot = actualFwd.X * expectedGodotFwd.X + actualFwd.Z * expectedGodotFwd.Z;
        var actualPlanarLen = Mathf.Sqrt(actualFwd.X * actualFwd.X + actualFwd.Z * actualFwd.Z);
        var cosAngle = actualPlanarLen > 1e-4f ? flatDot / actualPlanarLen : 0f;
        Assert(cosAngle > 0.95f,
            $"Player visual forward {actualFwd} diverged from SimCoord(Entity.Direction) {expectedGodotFwd}, cos={cosAngle:F4}");

        var basisFwd = SimCoord.ToBasis(session.PlayerShip.Direction).Z;
        var basisErr = basisFwd.DistanceTo(expectedGodotFwd);
        Assert(basisErr < 1e-4f,
            $"SimCoord.ToBasis forward {basisFwd} diverged from SimCoord(Entity.Direction) {expectedGodotFwd}, err={basisErr:F6}");

        GD.Print($"[Smoke] seed={session.Seed} hull={session.Settings.StartingHullName} " +
                 $"stations={stations} entities={session.Zone.Entities.Count} " +
                 $"glbs={factory.LoadedGlbCount} latDeltaX={latDeltaX:F2}m disp={displacement:F2}m turnCross={turnCross:F3}");
    }

    private static (int meshCount, float maxExtent) InspectMeshBounds(Node root)
    {
        var count = 0;
        var hasBounds = false;
        var bounds = new Aabb();
        void Visit(Node n, Transform3D parentTransform)
        {
            var t = n is Node3D n3 ? parentTransform * n3.Transform : parentTransform;
            if (n is MeshInstance3D mi && mi.Mesh != null)
            {
                count++;
                var world = t * mi.GetAabb();
                bounds = hasBounds ? bounds.Merge(world) : world;
                hasBounds = true;
            }
            foreach (var child in n.GetChildren())
                Visit(child, t);
        }
        Visit(root, Transform3D.Identity);
        var maxDim = hasBounds ? Mathf.Max(bounds.Size.X, Mathf.Max(bounds.Size.Y, bounds.Size.Z)) : 0f;
        return (count, maxDim);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
