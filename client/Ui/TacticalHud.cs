/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using Aetheria.Client.Session;
using Godot;

namespace Aetheria.Client.Ui;

// Read-only CanvasLayer HUD displaying ship vitals, zone name, credits, target readout, FPS, and keybinds.
public partial class TacticalHud : CanvasLayer
{
    private AetheriaSession _session;
    private Label _vitalsLabel;
    private Label _targetLabel;
    private Label _zoneLabel;
    private Label _controlsLabel;

    public override void _Ready()
    {
        var root = new Control
        {
            Name = "HudRoot",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(root);

        _zoneLabel = CreateLabel(new Vector2(18f, 14f), 15, new Color(0.82f, 0.90f, 1.0f));
        root.AddChild(_zoneLabel);

        _vitalsLabel = CreateLabel(new Vector2(18f, 560f), 14, new Color(0.90f, 0.94f, 0.98f));
        root.AddChild(_vitalsLabel);

        _targetLabel = CreateLabel(new Vector2(900f, 14f), 14, new Color(1.0f, 0.85f, 0.55f));
        root.AddChild(_targetLabel);

        _controlsLabel = CreateLabel(new Vector2(900f, 608f), 12, new Color(0.66f, 0.74f, 0.84f));
        _controlsLabel.Text =
            "WASD  Thrust\n" +
            "Q/E   Turn  |  Shift/Caps  Face Aim\n" +
            "LMB/Space  Fire  |  T  Cycle Target\n" +
            "G  Shield  |  Wheel  Zoom  |  P/Esc  Pause";
        root.AddChild(_controlsLabel);
    }

    public void Bind(AetheriaSession session) => _session = session;

    public void Refresh(bool paused)
    {
        if (_session?.PlayerShip == null) return;
        var ship = _session.PlayerShip;
        var zone = _session.Zone;

        var zoneName = zone?.GalaxyZone?.Name ?? "Unknown Zone";
        var fps = Engine.GetFramesPerSecond();
        var pauseTag = paused ? "  [PAUSED]" : "";
        _zoneLabel.Text = $"AETHERIA  |  {zoneName}  |  Seed {_session.Seed}  |  {fps:0} FPS{pauseTag}\n" +
                          $"Hull: {ship.HullData?.Name ?? "?"}  |  Credits: {_session.Credits:N0}  |  Entities: {zone?.Entities.Count ?? 0}";

        var (armorNow, armorMax) = ComputeArmorTotals(ship);
        var armorPct = armorMax > 0.01f ? 100f * armorNow / armorMax : 100f;

        var shieldText = ship.Shield == null
            ? "NONE"
            : ship.Shield.Broken ? "BROKEN" : $"UP (cap {ship.Shield.Capacity:0})";

        var (capNow, capMax) = ComputeCapacitorTotals(ship);
        var heat = ComputeAverageHeat(ship);
        var speed = Mathf.Sqrt(ship.Velocity.x * ship.Velocity.x + ship.Velocity.y * ship.Velocity.y);

        _vitalsLabel.Text =
            $"ARMOR   {armorPct:0.0}% ({armorNow:0}/{armorMax:0})\n" +
            $"SHIELD  {shieldText}\n" +
            $"CAP     {capNow:0}/{capMax:0}\n" +
            $"HEAT    {heat:0.0} K  (max {ship.MaxTemp:0.0})\n" +
            $"SPEED   {speed:0.0} m/s";

        var targetEntity = ship.Target.Value.Entity;
        if (targetEntity != null)
        {
            var dx = targetEntity.Position.x - ship.Position.x;
            var dz = targetEntity.Position.z - ship.Position.z;
            var dist = Mathf.Sqrt(dx * dx + dz * dz);
            _targetLabel.Text =
                $"TARGET  {targetEntity.Name}\n" +
                $"HULL    {targetEntity.HullData?.Name ?? "?"}\n" +
                $"DIST    {dist:0.0} m";
        }
        else
        {
            _targetLabel.Text = "TARGET  None";
        }
    }

    private static (float now, float max) ComputeArmorTotals(Entity entity)
    {
        var maxArmor = entity.MaxArmor;
        var armor = entity.Armor;
        if (maxArmor == null || armor == null) return (0f, 0f);
        var now = 0f;
        var max = 0f;
        var w = maxArmor.GetLength(0);
        var h = maxArmor.GetLength(1);
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
        {
            if (maxArmor[x, y] <= 0f) continue;
            max += maxArmor[x, y];
            now += armor[x, y];
        }
        return (now, max);
    }

    private static (float now, float max) ComputeCapacitorTotals(Entity entity)
    {
        var now = 0f;
        var max = 0f;
        foreach (var cap in entity.GetBehaviors<Capacitor>())
        {
            now += cap.Charge;
            max += cap.Capacity;
        }
        return (now, max);
    }

    private static float ComputeAverageHeat(Entity entity)
    {
        if (entity.Parts == null || entity.Parts.Length == 0) return 0f;
        var part = entity.Parts[0];
        if (part.Temperature == null) return 0f;
        var sum = 0f;
        var count = 0;
        var w = part.Temperature.GetLength(0);
        var h = part.Temperature.GetLength(1);
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
        {
            sum += part.Temperature[x, y];
            count++;
        }
        return count > 0 ? sum / count : 0f;
    }

    private static Label CreateLabel(Vector2 pos, int fontSize, Color color)
    {
        var label = new Label { Position = pos };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_shadow_color", new Color(0f, 0f, 0f, 0.85f));
        label.AddThemeConstantOverride("shadow_offset_x", 1);
        label.AddThemeConstantOverride("shadow_offset_y", 1);
        return label;
    }
}
