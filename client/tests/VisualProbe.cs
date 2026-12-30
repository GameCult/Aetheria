/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.IO;
using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using Aetheria.Client.Ui;
using Godot;

namespace Aetheria.Client.Tests;

// Vulkan Forward+ visual probe: boots DemoTerminus, stages 3 real GameData/Mods/*/ship.glb hulls
// (halcyon-cutwater, scarab-corvette, nakovalnya) alongside the player ship, waits 8 frames,
// writes artifacts/godot-cut1/preview.png (1280x720), and exits 0.
public partial class VisualProbe : Node3D
{
    private AetheriaSession _session;
    private SpaceEnvironment _env;
    private ZoneView _zoneView;
    private TacticalHud _hud;
    private int _framesWaited;
    private bool _captured;
    private string _outputPath;

    public override void _Ready()
    {
        try
        {
            _session = AetheriaSession.BootDemoTerminus(seedOverride: 42u);
            var factory = new HullVisualFactory(_session.ModsRoot, _session.Cache);

            _outputPath = Path.Combine(_session.DataRoot, "artifacts", "godot-cut1", "preview.png");
            Directory.CreateDirectory(Path.GetDirectoryName(_outputPath));

            _env = new SpaceEnvironment { Name = "SpaceEnvironment" };
            AddChild(_env);

            _zoneView = new ZoneView { Name = "ZoneView" };
            AddChild(_zoneView);
            _zoneView.Bind(_session.Zone, _session.Settings, factory);

            // Place player at a clean hero framing near the camera focus while keeping real ZoneView alive.
            var focus = SimCoord.ToVector3(DrawAhead.Position(_session.PlayerShip, 0f));

            // Stage real mod GLB showcase hulls via SimCoord so:
            //   - halcyon-cutwater (Sim -28 port)      -> Godot +28 (screen-left)
            //   - scarab-corvette  (Sim +28 starboard) -> Godot -28 (screen-right)
            //   - nakovalnya       (Sim   0 ahead)     -> Godot   0 (center ahead)
            var simFocus = DrawAhead.Position(_session.PlayerShip, 0f);
            var showcaseRoot = new Node3D { Name = "ModGlbShowcase" };
            AddChild(showcaseRoot);
            StageShowcaseShip(factory, showcaseRoot, "halcyon-cutwater",
                SimCoord.ToVector3(simFocus + new CultMath.float3(-28f, 1f, 12f)), 0.45f, new Color(0.32f, 0.78f, 0.96f), 14f);
            StageShowcaseShip(factory, showcaseRoot, "scarab-corvette",
                SimCoord.ToVector3(simFocus + new CultMath.float3(28f, 1f, 12f)), -0.5f, new Color(0.96f, 0.48f, 0.26f), 14f);
            StageShowcaseShip(factory, showcaseRoot, "nakovalnya",
                SimCoord.ToVector3(simFocus + new CultMath.float3(0f, -1f, 42f)), 0.25f, new Color(0.92f, 0.74f, 0.30f), 22f);

            // Frame hero view from port-stern-above looking toward bow so port is screen-left and starboard is screen-right.
            _env.SetFixedView(
                SimCoord.ToVector3(simFocus + new CultMath.float3(0f, 0f, 14f)),
                SimCoord.ToVector3(new CultMath.float3(-34f, 44f, -54f)));

            _hud = new TacticalHud { Name = "TacticalHud" };
            AddChild(_hud);
            _hud.Bind(_session);
            _hud.Refresh(paused: false);

            var adapter = RenderingServer.GetVideoAdapterName();
            var renderer = ProjectSettings.GetSetting("rendering/renderer/rendering_method").AsString();
            GD.Print($"[VisualProbe] renderer={renderer} adapter='{adapter}' loadedGlbs={factory.LoadedGlbCount} output='{_outputPath}'");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"AETHERIA_VISUAL_PROBE FAIL: {ex.Message}");
            GetTree().Quit(1);
        }
    }

    private static void StageShowcaseShip(
        HullVisualFactory factory,
        Node3D parent,
        string modId,
        Vector3 position,
        float yawRad,
        Color tint,
        float targetExtent)
    {
        var node = factory.InstantiateModGlb(modId, targetScale: 1f, tint: tint);
        if (node == null)
        {
            GD.PushWarning($"[VisualProbe] Could not stage mod GLB '{modId}'");
            return;
        }

        // Normalize visual scale using combined mesh AABB so every showcase hull reads clearly in frame.
        var aabb = ComputeBounds(node);
        var maxDim = Mathf.Max(aabb.Size.X, Mathf.Max(aabb.Size.Y, aabb.Size.Z));
        if (maxDim > 0.01f && float.IsFinite(maxDim))
            node.Scale = Vector3.One * (targetExtent / maxDim);

        node.Position = position;
        node.Rotation = new Vector3(0f, yawRad, 0f);
        parent.AddChild(node);
    }

    private static Aabb ComputeBounds(Node node)
    {
        var hasBounds = false;
        var bounds = new Aabb();
        void Visit(Node n, Transform3D parentTransform)
        {
            var t = parentTransform;
            if (n is Node3D n3) t = parentTransform * n3.Transform;
            if (n is MeshInstance3D mi && mi.Mesh != null)
            {
                var local = mi.GetAabb();
                var world = t * local;
                bounds = hasBounds ? bounds.Merge(world) : world;
                hasBounds = true;
            }
            foreach (var child in n.GetChildren())
                Visit(child, t);
        }
        Visit(node, Transform3D.Identity);
        return bounds;
    }

    public override void _Process(double delta)
    {
        if (_captured || _session == null) return;

        _session.Clock.Advance((float)delta, d => RegionClock.Step(_session.Zone, d));
        _zoneView.UpdatePoses(_session.Clock.Lead);
        _hud.Refresh(paused: false);

        _framesWaited++;
        if (_framesWaited < 8) return;

        _captured = true;
        try
        {
            var img = GetViewport().GetTexture().GetImage();
            if (img == null || img.IsEmpty())
                throw new InvalidOperationException("Viewport texture returned an empty image.");

            var err = img.SavePng(_outputPath);
            if (err != Error.Ok)
                throw new InvalidOperationException($"SavePng failed with {err}");

            GD.Print($"AETHERIA_VISUAL_PROBE PASS ({img.GetWidth()}x{img.GetHeight()}) -> {_outputPath}");
            _zoneView.ClearAll();
            _session.Dispose();
            _session = null;
            GetTree().Quit(0);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"AETHERIA_VISUAL_PROBE FAIL: {ex.Message}");
            GetTree().Quit(1);
        }
    }

    public override void _ExitTree()
    {
        _session?.Dispose();
        _session = null;
    }
}
