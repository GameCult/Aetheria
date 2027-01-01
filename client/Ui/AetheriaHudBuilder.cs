/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Buffers.Binary;
using System.Text;
using Aetheria.Client.Session;
using Fensalir.D3D12.Thing;

namespace Aetheria.Client.Ui;

// Builds Thing 2.1 gamecult.thing.surface.v2 MessagePack documents for the live tactical HUD.
// Read-only view over AetheriaSession state.
public static class AetheriaHudBuilder
{
    public const string ProviderId = "aetheria.client";
    public const string SurfaceKey = "thing:surface:aetheria.client.hud";

    public static IReadOnlyList<(string Name, ThingRgba Color)> DefaultThemeColors { get; } =
    [
        ("hud.panel", new ThingRgba(10, 16, 26, 212)),
        ("hud.border", new ThingRgba(82, 184, 240, 232)),
        ("hud.text", new ThingRgba(236, 244, 255, 255)),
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
        var topLine1 = $"AETHERIA // FENSALIR v2{pauseTag}";
        var topLine2 = $"{zoneName}  |  {session.Credits:N0} CR  |  {entityCount} ENT  |  T{tickCount}  {fps:0} FPS";

        var vitalsLine1 = $"{hullName.ToUpperInvariant()}  |  HDG {headingDeg:000} DEG  |  {speed:0.0} m/s";
        var vitalsLine2 = $"ARMOR {armorPct:0.0}% ({armorNow:0}/{armorMax:0})  |  SHD {shieldText}  |  CAP {capNow:0}/{capMax:0}";

        var targetEntity = ship?.Target.Value.Entity;
        string targetLine1;
        string targetLine2;
        if (targetEntity != null)
        {
            var dx = targetEntity.Position.x - ship.Position.x;
            var dz = targetEntity.Position.z - ship.Position.z;
            var dist = MathF.Sqrt(dx * dx + dz * dz);
            targetLine1 = $"TGT: {targetEntity.Name} ({targetEntity.HullData?.Name ?? "?"})  {dist:0} m";
            targetLine2 = "WASD THRUST | Q/E TURN | SPACE FIRE | TAB TGT | ESC QUIT";
        }
        else
        {
            targetLine1 = "TGT: NONE";
            targetLine2 = "WASD THRUST | Q/E TURN | SPACE FIRE | TAB TGT | ESC QUIT";
        }

        var w = new MsgPackWriter();

        void WriteDimPx(double px)
        {
            w.Array(2);
            w.UInt(0); // Dimension::Px
            w.Array(1); w.Double(px);
        }
        void WriteDimAuto()
        {
            w.Array(2);
            w.UInt(3); // Dimension::Auto
            w.Array(0);
        }
        void WriteSize2(double width, double height, bool auto)
        {
            w.Array(2);
            if (auto) { WriteDimAuto(); WriteDimAuto(); }
            else { WriteDimPx(width); WriteDimPx(height); }
        }
        void WriteEdgesUniform(double px)
        {
            w.Array(4);
            WriteDimPx(px); WriteDimPx(px); WriteDimPx(px); WriteDimPx(px);
        }
        void WriteEdgesZero() => WriteEdgesUniform(0.0);
        void WriteColorToken(string name)
        {
            w.Array(2);
            w.UInt(0); // ColorRef::Token
            w.Array(1); w.Str(name);
        }
        void WriteColorRgba(byte r, byte g, byte b, byte a)
        {
            w.Array(2);
            w.UInt(1); // ColorRef::Rgba
            w.Array(4); w.UInt(r); w.UInt(g); w.UInt(b); w.UInt(a);
        }
        void WriteBoolLiteral(bool v)
        {
            w.Array(2);
            w.UInt(0); // BoolSource::Literal
            w.Array(1); w.Bool(v);
        }
        void WriteTextLiteral(string text)
        {
            w.Array(2);
            w.UInt(0); // TextSource::Literal
            w.Array(1); w.Str(text);
        }
        void WriteCommon(string id)
        {
            w.Array(3);
            w.Str(id);
            WriteBoolLiteral(true);
            w.Nil();
        }
        void WriteBoxStyle(double pad, double gap, double margin = 0.0, double width = 0, double height = 0, bool fixedSize = false, int direction = 1, int justify = 0)
        {
            // Match the 21-slot BoxStyle declared by the shipped thing_ffi.dll (keys 0..20)
            // so CultCache does not mark the live HUD surface read-only on subsequent updates.
            w.Array(21);
            w.Array(2); w.UInt(0); w.Array(0); // Display::Flex
            w.Array(2); w.UInt((ulong)direction); w.Array(0); // Direction: 0=Row, 1=Column
            w.Array(2); w.UInt(0); w.Array(0); // Wrap::NoWrap
            WriteSize2(gap, gap, auto: false);
            WriteEdgesUniform(pad);
            WriteEdgesUniform(margin);
            WriteSize2(width, height, auto: !fixedSize);
            WriteSize2(0, 0, auto: true);
            WriteSize2(0, 0, auto: true);
            w.Array(2); w.UInt(0); w.Array(0); // Position::Relative
            WriteEdgesZero();
            w.Array(2); w.UInt(0); w.Array(0); // Overflow::Visible
            w.Array(2); w.UInt(0); w.Array(0); // align_items
            w.Array(2); w.UInt(0); w.Array(0); // align_self
            w.Array(2); w.UInt(0); w.Array(0); // align_content
            w.Array(2); w.UInt((ulong)justify); w.Array(0); // justify_content: 0=Auto, 5=SpaceBetween
            w.Double(0.0);
            w.Double(0.0);
            WriteDimAuto();
            w.Array(0); // grid_columns
            w.Array(0); // grid_rows
        }
        void WriteEmptyPaint()
        {
            w.Array(4);
            w.Nil();
            w.Nil();
            w.Array(4); w.Double(0); w.Double(0); w.Double(0); w.Double(0);
            w.Nil();
        }
        void WriteCardPaint(double gradW, double gradH)
        {
            w.Array(4);
            // Linear gradient background
            w.Array(2);
            w.UInt(1); // FillPaint::Gradient
            w.Array(2);
            w.Array(2);
            w.UInt(0); // GradientKind::Linear
            w.Array(4); w.Double(0.0); w.Double(0.0); w.Double(gradW); w.Double(gradH);
            w.Array(2);
            w.Array(2); w.Double(0.0); WriteColorRgba(10, 18, 30, 224);
            w.Array(2); w.Double(1.0); WriteColorRgba(22, 38, 62, 206);
            // Border
            w.Array(2);
            w.Array(2); w.UInt(0); w.Array(1); WriteColorToken("hud.border");
            w.Double(1.5);
            // Radii
            w.Array(4); w.Double(8.0); w.Double(8.0); w.Double(8.0); w.Double(8.0);
            // Shadow = None
            w.Nil();
        }
        void WriteTextNode(string id, string text)
        {
            w.Array(2);
            w.UInt(1); // Node::Text
            w.Array(9);
            WriteCommon(id);
            WriteTextLiteral(text);
            w.Str("body");
            w.Bool(false);
            w.Nil();
            w.Bool(false);
            w.Array(0);
            w.Array(0);
            w.Nil();
        }
        void WriteCard(string id, double gradW, double gradH, params (string Id, string Text)[] lines)
        {
            w.Array(2);
            w.UInt(0); // Node::Box
            w.Array(5);
            WriteCommon(id);
            WriteBoxStyle(pad: 12.0, gap: 4.0, margin: 0.0);
            WriteCardPaint(gradW, gradH);
            w.Array(2); w.UInt(1); w.Array(0); // Role::Region
            w.Array(lines.Length);
            foreach (var (lid, text) in lines)
                WriteTextNode(lid, text);
        }

        // SurfaceDocument (6 slots)
        w.Array(6);
        w.Str(ProviderId);
        w.Str("hud");
        w.Int(version);
        w.Str("Aetheria HUD");

        // Root column filling viewport with SpaceBetween (top bar at top, bottom row at bottom).
        w.Array(2);
        w.UInt(0); // Node::Box
        w.Array(5);
        WriteCommon("hud-root");
        WriteBoxStyle(
            pad: 16.0,
            gap: 12.0,
            margin: 0.0,
            width: viewportWidth,
            height: viewportHeight,
            fixedSize: true,
            direction: 1,
            justify: 5); // ContentAlign::SpaceBetween
        WriteEmptyPaint();
        w.Array(2); w.UInt(1); w.Array(0);
        w.Array(2); // top bar + bottom row

        // Top bar card
        WriteCard("hud-top", 640.0, 62.0,
            ("hud-title", topLine1),
            ("hud-meta", topLine2));

        // Bottom row (horizontal SpaceBetween)
        w.Array(2);
        w.UInt(0);
        w.Array(5);
        WriteCommon("hud-bottom-row");
        WriteBoxStyle(pad: 0.0, gap: 12.0, margin: 0.0, direction: 0, justify: 5);
        WriteEmptyPaint();
        w.Array(2); w.UInt(1); w.Array(0);
        w.Array(2);

        WriteCard("hud-vitals", 520.0, 62.0,
            ("hud-ship", vitalsLine1),
            ("hud-stats", vitalsLine2));

        WriteCard("hud-target-card", 480.0, 62.0,
            ("hud-target", targetLine1),
            ("hud-controls", targetLine2));

        // commands (0)
        w.Array(0);
        return w.ToArray();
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

    private sealed class MsgPackWriter
    {
        private readonly List<byte> _buf = new(1024);

        public void Nil() => _buf.Add(0xC0);
        public void Bool(bool v) => _buf.Add(v ? (byte)0xC3 : (byte)0xC2);

        public void UInt(ulong v)
        {
            if (v <= 0x7F) { _buf.Add((byte)v); }
            else if (v <= 0xFF) { _buf.Add(0xCC); _buf.Add((byte)v); }
            else if (v <= 0xFFFF) { _buf.Add(0xCD); WriteU16((ushort)v); }
            else if (v <= 0xFFFFFFFF) { _buf.Add(0xCE); WriteU32((uint)v); }
            else { _buf.Add(0xCF); WriteU64(v); }
        }

        public void Int(long v)
        {
            if (v >= 0) { UInt((ulong)v); }
            else { _buf.Add(0xD3); WriteI64(v); }
        }

        public void Double(double v)
        {
            _buf.Add(0xCB);
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(b, v);
            _buf.AddRange(b);
        }

        public void Array(int count)
        {
            if (count < 16) { _buf.Add((byte)(0x90 | count)); }
            else { _buf.Add(0xDC); WriteU16((ushort)count); }
        }

        public void Str(string s)
        {
            s ??= string.Empty;
            var bytes = Encoding.UTF8.GetBytes(s);
            if (bytes.Length < 32) { _buf.Add((byte)(0xA0 | bytes.Length)); }
            else if (bytes.Length <= 255) { _buf.Add(0xD9); _buf.Add((byte)bytes.Length); }
            else { _buf.Add(0xDA); WriteU16((ushort)bytes.Length); }
            _buf.AddRange(bytes);
        }

        private void WriteU16(ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(b, v);
            _buf.AddRange(b);
        }

        private void WriteU32(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            _buf.AddRange(b);
        }

        private void WriteU64(ulong v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, v);
            _buf.AddRange(b);
        }

        private void WriteI64(long v)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(b, v);
            _buf.AddRange(b);
        }

        public byte[] ToArray() => _buf.ToArray();
    }
}
