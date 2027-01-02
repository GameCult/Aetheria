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

    public readonly record struct HudCardRect(double Left, double Top, double Width, double Height);

    public readonly record struct HudLayout(
        HudCardRect Top,
        HudCardRect Vitals,
        HudCardRect Target,
        bool Stacked);

    public static double SanitizeViewportDimension(double value) =>
        double.IsFinite(value) && value > 0.0 ? Math.Max(1.0, value) : 1.0;

    private static float SanitizeFinite(float value, float fallback = 0f) =>
        float.IsFinite(value) ? value : fallback;

    public static HudLayout ComputeHudLayout(double viewportWidth, double viewportHeight)
    {
        var w = double.IsFinite(viewportWidth) && viewportWidth > 0.0 ? viewportWidth : 1.0;
        var h = double.IsFinite(viewportHeight) && viewportHeight > 0.0 ? viewportHeight : 1.0;
        var margin = Math.Min(16.0, Math.Max(0.0, Math.Min(w, h) * 0.04));
        var gap = Math.Min(12.0, Math.Max(0.0, Math.Min(w, h) * 0.025));

        // Collapse margin/gap cleanly on ultra-tiny viewports so 3 cards strictly partition [0, w] x [0, h].
        if (h <= 18.0 || w <= 12.0)
        {
            var third = h / 3.0;
            return new HudLayout(
                new HudCardRect(0.0, 0.0, w, third),
                new HudCardRect(0.0, third, w, third),
                new HudCardRect(0.0, third * 2.0, w, third),
                Stacked: true);
        }

        var innerW = Math.Max(1.0, w - margin * 2.0);
        var innerH = Math.Max(1.0, h - margin * 2.0);

        // Stack bottom cards vertically on narrow viewports so cards never overlap or clip off-screen.
        var stacked = innerW < 920.0;
        var minCardCount = stacked ? 3 : 2;
        var maxCardHeight = Math.Max(1.0, (innerH - gap * (minCardCount - 1)) / minCardCount);
        var preferredHeight = stacked ? Math.Min(72.0, Math.Max(52.0, innerH * 0.21)) : 88.0;
        var cardHeight = Math.Min(preferredHeight, maxCardHeight);

        var topWidth = Math.Min(620.0, innerW);
        var topRect = new HudCardRect(margin, margin, topWidth, cardHeight);

        if (stacked)
        {
            var targetTop = h - margin - cardHeight;
            var vitalsTop = targetTop - gap - cardHeight;
            var vitalsRect = new HudCardRect(margin, vitalsTop, innerW, cardHeight);
            var targetRect = new HudCardRect(margin, targetTop, innerW, cardHeight);
            return new HudLayout(topRect, vitalsRect, targetRect, Stacked: true);
        }

        var availableBottom = Math.Max(1.0, innerW - gap);
        var vitalsWidth = Math.Min(520.0, availableBottom * 0.50);
        var targetWidth = Math.Min(580.0, availableBottom - vitalsWidth);
        var bottomTop = h - margin - cardHeight;
        var targetLeft = w - margin - targetWidth;
        return new HudLayout(
            topRect,
            new HudCardRect(margin, bottomTop, vitalsWidth, cardHeight),
            new HudCardRect(targetLeft, bottomTop, targetWidth, cardHeight),
            Stacked: false);
    }

    public static byte[] BuildHudSurface(
        AetheriaSession session,
        long version,
        float fps,
        ulong tickCount,
        bool paused,
        float viewportWidth,
        float viewportHeight)
    {
        var ship = session?.PlayerShip;
        var zone = session?.Zone;
        var zoneName = zone?.GalaxyZone?.Name ?? "Unknown Zone";
        var entityCount = zone?.Entities.Count ?? 0;
        var hullName = ship?.HullData?.Name ?? "?";

        var (armorNow, armorMax) = ComputeArmorTotals(ship);
        var armorPct = armorMax > 0.01f ? Math.Clamp(100f * armorNow / armorMax, 0f, 100f) : 100f;
        var shieldText = ship?.Shield == null
            ? "NONE"
            : ship.Shield.Broken
                ? "BROKEN"
                : $"UP {SanitizeFinite(ship.Shield.ReserveCharge):0}/{SanitizeFinite(ship.Shield.ReserveCapacity):0}";
        var (capNow, capMax) = ComputeCapacitorTotals(ship);
        var rawSpeed = ship != null
            ? MathF.Sqrt(ship.Velocity.x * ship.Velocity.x + ship.Velocity.y * ship.Velocity.y)
            : 0f;
        var speed = SanitizeFinite(rawSpeed);

        var headingDeg = 0f;
        if (ship != null && float.IsFinite(ship.Direction.x) && float.IsFinite(ship.Direction.y))
        {
            headingDeg = MathF.Atan2(ship.Direction.x, ship.Direction.y) * (180f / MathF.PI);
            if (!float.IsFinite(headingDeg)) headingDeg = 0f;
            else if (headingDeg < 0f) headingDeg += 360f;
        }

        var shipDocked = ship != null && ship.Parent != null;
        var shipLive = ship != null && ship.Active && (zone == null || zone.Entities.Contains(ship));
        var sinkTag = ship == null ? "" : (ship.HeatsinksEnabled ? "SINK ON" : "SINK OFF");
        var heatstroke = ship != null ? Math.Clamp(SanitizeFinite(ship.Heatstroke), 0f, 1f) : 0f;
        var thermalTag = heatstroke > 0.05f ? $"{sinkTag} HEAT {heatstroke * 100f:0}%" : sinkTag;

        var pauseTag = paused
            ? " [PAUSED]"
            : (shipDocked ? " [DOCKED]" : (!shipLive && ship != null ? " [DESTROYED]" : ""));
        var fpsText = fps > 0f && float.IsFinite(fps) ? $"{fps:0} FPS" : "-- FPS";
        var topLine1 = $"AETHERIA // FENSALIR{pauseTag}";
        var topLine2 = $"{zoneName}  |  {(session?.Credits ?? 0):N0} CR  |  {entityCount} ENT  |  T{tickCount}  {fpsText}";

        var vitalsLine1 = $"{hullName.ToUpperInvariant()}  |  HDG {headingDeg:000} DEG  |  {speed:0.0} m/s  |  {thermalTag}";
        var vitalsLine2 = $"ARMOR {armorPct:0.0}% ({armorNow:0}/{armorMax:0})  |  SHD {shieldText}  |  CAP {capNow:0}/{capMax:0}";

        var targetRef = ship != null ? ship.Target.Value : TargetRef.None;
        var targetEntity = targetRef.Entity;
        string targetLine1;
        var targetLine2 = paused
            ? "PAUSED | P/ESC RESUME | SHIFT+ESC QUIT"
            : "WASD MOVE | Q/E TURN | LMB/SPC FIRE | TAB TGT | F IFF | G SHD | H SINK | P PAUSE";

        if (targetEntity != null && ship != null)
        {
            var dx = SanitizeFinite(targetEntity.Position.x - ship.Position.x);
            var dz = SanitizeFinite(targetEntity.Position.z - ship.Position.z);
            var dist = SanitizeFinite(MathF.Sqrt(dx * dx + dz * dz));
            var stanceTag = ship.IsHostileTo(targetEntity) ? "HOSTILE" : "NEUTRAL";
            var maxLock = ReadMaxMissileLock(ship);
            var lockTag = maxLock > 0.01f ? $"  LOCK {maxLock * 100f:0}%" : "";
            targetLine1 = $"TGT: {targetEntity.Name} ({targetEntity.HullData?.Name ?? "?"}) [{stanceTag}] {dist:0} m{lockTag}";
        }
        else if (targetRef.Chunk is ChunkId chunk &&
                 ship != null &&
                 zone != null &&
                 session?.Settings?.GameplaySettings != null &&
                 zone.ChunkExists(chunk))
        {
            var rockPos = DrawAhead.Chunk(zone, session.Settings.GameplaySettings, chunk, 0f);
            var dx = SanitizeFinite(rockPos.x - ship.Position.x);
            var dz = SanitizeFinite(rockPos.z - ship.Position.z);
            var dist = SanitizeFinite(MathF.Sqrt(dx * dx + dz * dz));
            targetLine1 = $"TGT: ASTEROID #{chunk.Index + 1}  {dist:0} m";
        }
        else
        {
            targetLine1 = "TGT: NONE";
        }

        var safeWidth = SanitizeViewportDimension(viewportWidth);
        var safeHeight = SanitizeViewportDimension(viewportHeight);
        var layout = ComputeHudLayout(safeWidth, safeHeight);

        var root = new BoxSpec
        {
            Id = "hud-root",
            HitMode = HitMode.Ignore,
            Display = Display.Block,
            Width = safeWidth,
            Height = safeHeight,
            Role = Role.Region,
        };

        root.Children.Add(PlaceAbsolute(
            "hud-top-anchor",
            layout.Top.Left,
            layout.Top.Top,
            layout.Top.Width,
            layout.Top.Height,
            CreateCard("hud-top", layout.Top.Width, layout.Top.Height,
                ("hud-title", topLine1),
                ("hud-meta", topLine2))));

        root.Children.Add(PlaceAbsolute(
            "hud-vitals-anchor",
            layout.Vitals.Left,
            layout.Vitals.Top,
            layout.Vitals.Width,
            layout.Vitals.Height,
            CreateCard("hud-vitals", layout.Vitals.Width, layout.Vitals.Height,
                ("hud-ship", vitalsLine1),
                ("hud-stats", vitalsLine2))));

        root.Children.Add(PlaceAbsolute(
            "hud-target-anchor",
            layout.Target.Left,
            layout.Target.Top,
            layout.Target.Width,
            layout.Target.Height,
            CreateCard("hud-target-card", layout.Target.Width, layout.Target.Height,
                ("hud-target", targetLine1),
                ("hud-controls", targetLine2))));

        return BuildSurface(ProviderId, "hud", version, "Aetheria HUD", root);
    }

    private static float ReadMaxMissileLock(Ship ship)
    {
        var best = 0f;
        foreach (var w in ship.Weapons)
        {
            if (w is LockWeapon lw)
            {
                var l = SanitizeFinite(lw.Lock);
                if (l > best) best = l;
            }
        }
        return Math.Clamp(best, 0f, 1f);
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
            Padding = Edges.Uniform(10.0),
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
                Wrap = true,
            });
        }

        return card;
    }

    private static void AccumulateArmorGrid(float[,] armor, float[,] maxArmor, ref float now, ref float max)
    {
        if (armor == null || maxArmor == null) return;
        var w = Math.Min(armor.GetLength(0), maxArmor.GetLength(0));
        var h = Math.Min(armor.GetLength(1), maxArmor.GetLength(1));
        for (var x = 0; x < w; x++)
        for (var y = 0; y < h; y++)
        {
            var m = maxArmor[x, y];
            if (!float.IsFinite(m) || m <= 0f) continue;
            var cur = armor[x, y];
            max += m;
            if (float.IsFinite(cur) && cur > 0f)
                now += MathF.Min(cur, m);
        }
    }

    private static (float now, float max) ComputeArmorTotals(Entity entity)
    {
        if (entity == null) return (0f, 0f);
        var now = 0f;
        var max = 0f;
        var parts = entity.Parts;
        if (parts != null && parts.Length > 0)
        {
            for (var i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part == null) continue;
                AccumulateArmorGrid(part.OuterArmor, part.MaxOuterArmor, ref now, ref max);
                if (part.IsTwoSided)
                    AccumulateArmorGrid(part.InnerArmor, part.MaxInnerArmor, ref now, ref max);
            }
            return (now, max);
        }

        AccumulateArmorGrid(entity.Armor, entity.MaxArmor, ref now, ref max);
        return (now, max);
    }

    private static (float now, float max) ComputeCapacitorTotals(Entity entity)
    {
        if (entity == null) return (0f, 0f);
        var now = 0f;
        var max = 0f;
        foreach (var cap in entity.GetBehaviors<Capacitor>())
        {
            now += MathF.Max(0f, SanitizeFinite(cap.Charge));
            max += MathF.Max(0f, SanitizeFinite(cap.Capacity));
        }
        return (now, max);
    }
}
