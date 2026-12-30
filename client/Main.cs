/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using Aetheria.Client.Input;
using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using Aetheria.Client.Ui;
using Godot;

namespace Aetheria.Client;

// Bootstraps the Godot 4.7.2 C# client shell: opens AetheriaSession (GameData/Aetheria.cc + Mods),
// mounts SpaceEnvironment, ZoneView, CombatFxView, PilotInputDriver, TacticalHud, and drives
// SimClock.Advance -> RegionClock.Step.
public partial class Main : Node3D
{
    public AetheriaSession Session { get; private set; }
    public HullVisualFactory VisualFactory { get; private set; }
    public SpaceEnvironment Environment { get; private set; }
    public ZoneView ZoneView { get; private set; }
    public CombatFxView CombatFx { get; private set; }
    public PilotInputDriver InputDriver { get; private set; }
    public TacticalHud Hud { get; private set; }

    public override void _Ready()
    {
        Session = AetheriaSession.BootDemoTerminus();
        VisualFactory = new HullVisualFactory(Session.ModsRoot, Session.Cache);

        Environment = new SpaceEnvironment { Name = "SpaceEnvironment" };
        AddChild(Environment);
        Environment.SetFollowTarget(Session.PlayerShip, snapImmediately: true);

        ZoneView = new ZoneView { Name = "ZoneView" };
        AddChild(ZoneView);
        ZoneView.Bind(Session.Zone, Session.Settings, VisualFactory);

        CombatFx = new CombatFxView { Name = "CombatFxView" };
        AddChild(CombatFx);
        CombatFx.Bind(Session.Zone);

        InputDriver = new PilotInputDriver { Name = "PilotInputDriver" };
        AddChild(InputDriver);
        InputDriver.Bind(Session.PlayerShip, Environment);

        Hud = new TacticalHud { Name = "TacticalHud" };
        AddChild(Hud);
        Hud.Bind(Session);

        GD.Print($"[Main] Booted DemoTerminus (seed={Session.Seed}, zone={Session.Zone.GalaxyZone?.Name}, " +
                 $"entities={Session.Zone.Entities.Count}, excludedMods={Session.ExcludedMods.Length}, " +
                 $"startingHull={Session.Settings.StartingHullName})");
    }

    public override void _Process(double delta)
    {
        if (Session == null) return;
        var dt = (float)delta;

        InputDriver.FeedCommand();

        if (!InputDriver.Paused)
            Session.Clock.Advance(dt, d => RegionClock.Step(Session.Zone, d));

        var lead = Session.Clock.Lead;
        ZoneView.UpdatePoses(lead);
        CombatFx.UpdateFx(dt, lead);
        Environment.UpdateView(dt, lead);
        Hud.Refresh(InputDriver.Paused);
    }

    public override void _ExitTree()
    {
        Session?.Dispose();
        Session = null;
    }
}
