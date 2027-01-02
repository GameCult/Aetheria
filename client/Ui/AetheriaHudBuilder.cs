/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using Aetheria.Client.Session;
using Fensalir.D3D12.Thing;
using static Fensalir.D3D12.Thing.ThingSurfaceBuilder;

namespace Aetheria.Client.Ui;

// Builds Thing 3.0 gamecult.thing3.surface (ABI v7, 8-slot doc) documents for the live tactical HUD
// using Fensalir's canonical ThingSurfaceBuilder. Read-only view over AetheriaSession state.
public static class AetheriaHudBuilder
{
    public const string ProviderId = "aetheria.client";
    public const string SurfaceKey = "thing:surface:aetheria.client.hud";

    public static IReadOnlyList<(string Name, ThingRgba Color)> DefaultThemeColors { get; } =
    [
        ("hud.border", new ThingRgba(150, 178, 255, 232)),
        ("hud.text", new ThingRgba(238, 244, 255, 255)),
        ("hud.accent", new ThingRgba(255, 198, 96, 255)),
    ];

    public static byte[] BuildHudSurface(
        AetheriaSession session,
        long version,
        float fps,
        ulong tickCount,
        bool paused,
        float viewportWidth,
        float viewportHeight)
    {
        var ship = session.PlayerShip;
        var zone = session.Zone;
        var zoneName = zone?.GalaxyZone?.Name ?? "Unknown Zone";
        var entityCount = zone?.Entities.Count ?? 0;
        var hullName = ship?.HullData?.Name ?? "?";

        var (armorNow, armorMax) = ComputeArmorTotals(ship);
        var armorPct = armorMax > 0.01f ? 100f * armorNow / armorMax : 100f;
        var shieldText = ship?.Shield == null
            ? "NONE"
            : ship.Shield.Broken ? "BROKEN" : $"UP {ship.Shield.ReserveCharge:0}/{ship.Shield.ReserveCapacity:0}";
        var (capNow, capMax) = ComputeCapacitorTotals(ship);
        var speed = ship != null
            ? MathF.Sqrt(ship.Velocity.x * ship.Velocity.x + ship.Velocity.y * ship.Velocity.y)
            : 0f;
        var headingDeg = 0f;
        if (ship != null)
        {
            headingDeg = MathF.Atan2(ship.Direction.x, ship.Direction.y) * (180f / MathF.PI);
            if (headingDeg < 0f) headingDeg += 360f;
        }

        var pauseTag = paused ? " [PAUSED]" : "";
        var topLine1 = $"AETHERIA // FENSALIR{pauseTag}";
        var topLine2 = $"{zoneName}  |  {session.Credits:N0} CR  |  {entityCount} ENT  |  T{tickCount}  {fps:0} FPS";

        var vitalsLine1 = $"{hullName.ToUpperInvariant()}  |  HDG {headingDeg:000} DEG  |  {speed:0.0} m/s";
        var vitalsLine2 = $"ARMOR {armorPct:0.0}% ({armorNow:0}/{armorMax:0})  |  SHD {shieldText}  |  CAP {capNow:0}/{capMax:0}";

        var targetEntity = ship?.Target.Value.Entity;
        string targetLine1;
        const string targetLine2 = "WASD THRUST | Q/E TURN | SPACE FIRE | TAB TGT | ESC QUIT";
        if (targetEntity != null)
        {
            var dx = targetEntity.Position.x - ship.Position.x;
            var dz = targetEntity.Position.z - ship.Position.z;
            var dist = MathF.Sqrt(dx * dx + dz * dz);
            targetLine1 = $"TGT: {targetEntity.Name} ({targetEntity.HullData?.Name ?? "?"})  {dist:0} m";
        }
        else
        {
            targetLine1 = "TGT: NONE";
        }

        const double margin = 16.0;
        const double gap = 12.0;
        const double cardHeight = 68.0;
        var maxTopWidth = Math.Max(220.0, viewportWidth - margin * 2.0);
        var topWidth = Math.Min(600.0, maxTopWidth);
        var availableBottom = Math.Max(320.0, viewportWidth - margin * 2.0 - gap);
        var halfBottom = availableBottom * 0.5;
        var vitalsWidth = Math.Min(500.0, halfBottom);
        var targetWidth = Math.Min(490.0, halfBottom);
        var bottomTop = Math.Max(margin + cardHeight + 8.0, viewportHeight - margin - cardHeight);
        var targetLeft = Math.Max(margin + vitalsWidth + gap, viewportWidth - margin - targetWidth);

        var root = new BoxSpec
        {
            Id = "hud-root",
            HitMode = HitMode.Ignore,
            Display = Display.Block,
            Width = viewportWidth,
            Height = viewportHeight,
            Role = Role.Region,
        };

        root.Children.Add(PlaceAbsolute(
            "hud-top-anchor",
            margin,
            margin,
            topWidth,
            cardHeight,
            CreateCard("hud-top", topWidth, cardHeight,
                ("hud-title", topLine1),
                ("hud-meta", topLine2))));

        root.Children.Add(PlaceAbsolute(
            "hud-vitals-anchor",
            margin,
            bottomTop,
            vitalsWidth,
            cardHeight,
            CreateCard("hud-vitals", vitalsWidth, cardHeight,
                ("hud-ship", vitalsLine1),
                ("hud-stats", vitalsLine2))));

        root.Children.Add(PlaceAbsolute(
            "hud-target-anchor",
            targetLeft,
            bottomTop,
            targetWidth,
            cardHeight,
            CreateCard("hud-target-card", targetWidth, cardHeight,
                ("hud-target", targetLine1),
                ("hud-controls", targetLine2))));

        return BuildSurface(ProviderId, "hud", version, "Aetheria HUD", root);
    }

    private static BoxSpec CreateCard(string id, double gradW, double gradH, params (string Id, string Text)[] lines)
    {
        var card = new BoxSpec
        {
            Id = id,
            HitMode = HitMode.Ignore,
            Display = Display.Flex,
            Direction = Direction.Column,
            Gap = 4.0,
            Padding = Edges.Uniform(12.0),
            Background = FillPaint.LinearGradient(
                0.0, 0.0, gradW, gradH,
                new GradientStop(0.0, ColorRef.FromRgba(12, 16, 30, 218)),
                new GradientStop(1.0, ColorRef.FromRgba(28, 30, 56, 198))),
            Border = new BorderSpec(FillPaint.Solid(ColorRef.FromToken("hud.border")), 1.5),
            Radii = CornerRadii.Uniform(8.0),
            Role = Role.Region,
        };

        foreach (var (lineId, text) in lines)
        {
            card.Children.Add(new TextSpec
            {
                Id = lineId,
                Text = text,
                StyleToken = "body",
            });
        }

        return card;
    }

    private static (float now, float max) ComputeArmorTotals(Entity entity)
    {
        var maxArmor = entity?.MaxArmor;
        var armor = entity?.Armor;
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
        if (entity == null) return (0f, 0f);
        var now = 0f;
        var max = 0f;
        foreach (var cap in entity.GetBehaviors<Capacitor>())
        {
            now += cap.Charge;
            max += cap.Capacity;
        }
        return (now, max);
    }
}
