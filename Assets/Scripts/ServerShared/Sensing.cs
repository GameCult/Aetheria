/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Linq;
using CultMath;
using MessagePack;
using MessagePack.Formatters;
using Newtonsoft.Json;
using static CultMath.math;

// 7-band spectral basis (ruling signature-is-a-shaped-spectrum): amplitude is visibility, distribution across bands
// is identity. Bands 0..6 fix the Spectrum layout for serialization and later profile matching / fauna blending.
public enum SpectralBand
{
    ThermalLow = 0,
    ThermalHigh = 1,
    Reflected = 2,
    Plume = 3,
    Flash = 4,
    Core = 5,
    Bio = 6
}

// How an observer learned of an item: passive light (carries Spectrum), active emission heard/painted, or scan.
public enum RevealKind
{
    Light,
    Emission,
    Scan
}

[MessagePackObject, MessagePackFormatter(typeof(SpectrumFormatter)), JsonObject(MemberSerialization.OptIn)]
public readonly struct Spectrum : IEquatable<Spectrum>
{
    public static readonly Spectrum Zero = default;

    [JsonProperty("thermalLow"), Key(0)] public readonly float ThermalLow;
    [JsonProperty("thermalHigh"), Key(1)] public readonly float ThermalHigh;
    [JsonProperty("reflected"), Key(2)] public readonly float Reflected;
    [JsonProperty("plume"), Key(3)] public readonly float Plume;
    [JsonProperty("flash"), Key(4)] public readonly float Flash;
    [JsonProperty("core"), Key(5)] public readonly float Core;
    [JsonProperty("bio"), Key(6)] public readonly float Bio;

    [SerializationConstructor, JsonConstructor]
    public Spectrum(float thermalLow, float thermalHigh, float reflected, float plume, float flash, float core, float bio)
    {
        ThermalLow = ClampBand(thermalLow);
        ThermalHigh = ClampBand(thermalHigh);
        Reflected = ClampBand(reflected);
        Plume = ClampBand(plume);
        Flash = ClampBand(flash);
        Core = ClampBand(core);
        Bio = ClampBand(bio);
    }

    private static float ClampBand(float v) => float.IsNaN(v) || float.IsInfinity(v) || v <= 0f ? 0f : v;

    [IgnoreMember]
    public float Total => ThermalLow + ThermalHigh + Reflected + Plume + Flash + Core + Bio;

    [IgnoreMember]
    public bool HasEnergy => Total > 0f;

    [IgnoreMember]
    public float this[SpectralBand band] => band switch
    {
        SpectralBand.ThermalLow => ThermalLow,
        SpectralBand.ThermalHigh => ThermalHigh,
        SpectralBand.Reflected => Reflected,
        SpectralBand.Plume => Plume,
        SpectralBand.Flash => Flash,
        SpectralBand.Core => Core,
        SpectralBand.Bio => Bio,
        _ => throw new ArgumentOutOfRangeException(nameof(band), band, null)
    };

    public static Spectrum Band(SpectralBand band, float value) => band switch
    {
        SpectralBand.ThermalLow => new Spectrum(value, 0f, 0f, 0f, 0f, 0f, 0f),
        SpectralBand.ThermalHigh => new Spectrum(0f, value, 0f, 0f, 0f, 0f, 0f),
        SpectralBand.Reflected => new Spectrum(0f, 0f, value, 0f, 0f, 0f, 0f),
        SpectralBand.Plume => new Spectrum(0f, 0f, 0f, value, 0f, 0f, 0f),
        SpectralBand.Flash => new Spectrum(0f, 0f, 0f, 0f, value, 0f, 0f),
        SpectralBand.Core => new Spectrum(0f, 0f, 0f, 0f, 0f, value, 0f),
        SpectralBand.Bio => new Spectrum(0f, 0f, 0f, 0f, 0f, 0f, value),
        _ => throw new ArgumentOutOfRangeException(nameof(band), band, null)
    };

    public Spectrum WithBand(SpectralBand band, float value) => band switch
    {
        SpectralBand.ThermalLow => new Spectrum(value, ThermalHigh, Reflected, Plume, Flash, Core, Bio),
        SpectralBand.ThermalHigh => new Spectrum(ThermalLow, value, Reflected, Plume, Flash, Core, Bio),
        SpectralBand.Reflected => new Spectrum(ThermalLow, ThermalHigh, value, Plume, Flash, Core, Bio),
        SpectralBand.Plume => new Spectrum(ThermalLow, ThermalHigh, Reflected, value, Flash, Core, Bio),
        SpectralBand.Flash => new Spectrum(ThermalLow, ThermalHigh, Reflected, Plume, value, Core, Bio),
        SpectralBand.Core => new Spectrum(ThermalLow, ThermalHigh, Reflected, Plume, Flash, value, Bio),
        SpectralBand.Bio => new Spectrum(ThermalLow, ThermalHigh, Reflected, Plume, Flash, Core, value),
        _ => throw new ArgumentOutOfRangeException(nameof(band), band, null)
    };

    public Spectrum ScaleBand(SpectralBand band, float factor) => WithBand(band, this[band] * factor);

    public static Spectrum operator +(Spectrum a, Spectrum b) => new Spectrum(
        a.ThermalLow + b.ThermalLow,
        a.ThermalHigh + b.ThermalHigh,
        a.Reflected + b.Reflected,
        a.Plume + b.Plume,
        a.Flash + b.Flash,
        a.Core + b.Core,
        a.Bio + b.Bio);

    public static Spectrum operator *(Spectrum s, float factor) => new Spectrum(
        s.ThermalLow * factor,
        s.ThermalHigh * factor,
        s.Reflected * factor,
        s.Plume * factor,
        s.Flash * factor,
        s.Core * factor,
        s.Bio * factor);

    public static Spectrum operator *(float factor, Spectrum s) => s * factor;

    public Spectrum Decay(float lambda, float dt) => this * exp(-lambda * dt);

    public Spectrum Normalized()
    {
        var total = Total;
        if (total <= 0f) return Zero;
        if (float.IsInfinity(total))
        {
            var peak = max(max(max(ThermalLow, ThermalHigh), max(Reflected, Plume)), max(max(Flash, Core), Bio));
            if (peak <= 0f) return Zero;
            var tl = ThermalLow / peak;
            var th = ThermalHigh / peak;
            var r = Reflected / peak;
            var p = Plume / peak;
            var f = Flash / peak;
            var c = Core / peak;
            var b = Bio / peak;
            var scaledTotal = tl + th + r + p + f + c + b;
            return new Spectrum(
                tl / scaledTotal,
                th / scaledTotal,
                r / scaledTotal,
                p / scaledTotal,
                f / scaledTotal,
                c / scaledTotal,
                b / scaledTotal);
        }
        return new Spectrum(
            ThermalLow / total,
            ThermalHigh / total,
            Reflected / total,
            Plume / total,
            Flash / total,
            Core / total,
            Bio / total);
    }

    public Spectrum ShapeOr(SpectralBand fallback) => HasEnergy ? Normalized() : Band(fallback, 1f);

    public bool Equals(Spectrum other) =>
        ThermalLow == other.ThermalLow
        && ThermalHigh == other.ThermalHigh
        && Reflected == other.Reflected
        && Plume == other.Plume
        && Flash == other.Flash
        && Core == other.Core
        && Bio == other.Bio;

    public override bool Equals(object obj) => obj is Spectrum other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ThermalLow);
        hash.Add(ThermalHigh);
        hash.Add(Reflected);
        hash.Add(Plume);
        hash.Add(Flash);
        hash.Add(Core);
        hash.Add(Bio);
        return hash.ToHashCode();
    }

    public static bool operator ==(Spectrum left, Spectrum right) => left.Equals(right);
    public static bool operator !=(Spectrum left, Spectrum right) => !left.Equals(right);
}

// Pre-Cut-2 BehaviorData arrays pad unused keys before BehaviorData.Id Key(37) with nil, so Spectrum slots on
// existing ReactorData/ThrusterData/RadiatorData/ReflectorData records arrive as nil and map to Zero (ShapeOr fallback).
public sealed class SpectrumFormatter : IMessagePackFormatter<Spectrum>
{
    public void Serialize(ref MessagePackWriter writer, Spectrum value, MessagePackSerializerOptions options)
    {
        writer.WriteArrayHeader(7);
        writer.Write(value.ThermalLow);
        writer.Write(value.ThermalHigh);
        writer.Write(value.Reflected);
        writer.Write(value.Plume);
        writer.Write(value.Flash);
        writer.Write(value.Core);
        writer.Write(value.Bio);
    }

    public Spectrum Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        if (reader.TryReadNil()) return Spectrum.Zero;
        var len = reader.ReadArrayHeader();
        float tl = 0f, th = 0f, r = 0f, p = 0f, f = 0f, c = 0f, b = 0f;
        for (var i = 0; i < len; i++)
        {
            switch (i)
            {
                case 0: tl = reader.ReadSingle(); break;
                case 1: th = reader.ReadSingle(); break;
                case 2: r = reader.ReadSingle(); break;
                case 3: p = reader.ReadSingle(); break;
                case 4: f = reader.ReadSingle(); break;
                case 5: c = reader.ReadSingle(); break;
                case 6: b = reader.ReadSingle(); break;
                default: reader.Skip(); break;
            }
        }
        return new Spectrum(tl, th, r, p, f, c, b);
    }
}

public readonly struct Signature
{
    public readonly Spectrum Spectrum;
    public readonly EquippedItem Item;
    // The class this act claims: the true item's Data unless its ship's EW claims otherwise (aetheria-ew,
    // classify-from-belief). Stamped by Entity.SetSignature from the ship's claim.
    public readonly EquippableItemData Claimed;

    public Signature(Spectrum spectrum, EquippedItem item, EquippableItemData claimed)
    {
        Spectrum = spectrum;
        Item = item;
        Claimed = claimed;
    }

    public Signature WithSpectrum(Spectrum spectrum) => new Signature(spectrum, Item, Claimed);
}

// What a painted ship learns of a beam on it (ruling sensor-stat-set item 4): a Search paint is a ping sweeping
// it (Strength 0); a Track paint is a lock (Strength is the emitter's own lock progress, 0..1, ruling
// lock-warning-strength). A Scan paint is a held scanner: Strength is its scan progress 0..1 (ruling scan-is-an-act).
// Never summed.
public enum PaintMode
{
    Search,
    Track,
    Scan
}

// An ally's ping crossed `Subject` at `IlluminatedRange` through `IlluminatedObscuration`; `MaxRange` is that
// sensor's PingRange. Posted on the crossing tick and read for one tick by the receiving ship's own sensors.
public readonly struct PingReturn
{
    public readonly Entity Subject;
    public readonly float IlluminatedRange;
    public readonly float IlluminatedObscuration;
    public readonly float MaxRange;

    public PingReturn(Entity subject, float illuminatedRange, float illuminatedObscuration, float maxRange)
    {
        Subject = subject;
        IlluminatedRange = illuminatedRange;
        IlluminatedObscuration = illuminatedObscuration;
        MaxRange = maxRange;
    }
}

// An item's emission this tick, heard by another ship's Sense within `HearRange` x its HearingMultiple x obscuration;
// it decides nothing by itself.
public readonly struct ActiveEmission
{
    public readonly EquippedItem Item;
    public readonly float HearRange;
    // The class this emission claims (see Signature.Claimed); stamped by Entity.Emit.
    public readonly EquippableItemData Claimed;

    public ActiveEmission(EquippedItem item, float hearRange, EquippableItemData claimed)
    {
        Item = item;
        HearRange = hearRange;
        Claimed = claimed;
    }
}

public readonly struct PaintWarning
{
    public readonly float2 Bearing;
    public readonly EquippableItemData EmitterClass;
    public readonly PaintMode Mode;
    public readonly float Strength;

    public PaintWarning(float2 bearing, EquippableItemData emitterClass, PaintMode mode, float strength)
    {
        Bearing = bearing;
        EmitterClass = emitterClass;
        Mode = mode;
        Strength = strength;
    }
}

// What an observer has seen `Item` do (ruling visibility-per-capability-reveal): how it revealed (`Kind`: passive
// Light with its `Spectrum`, active `Emission`, or `Scan`), the bearing at that act and the zone clock then. Held per
// (subject, item) in the observer's Entity; the latest act replaces the earlier one. Position is never carried: only the
// track gives it. `Item` stays the true item: it is the book's key and what aim reads. `Claimed` is the class the act
// claimed, and is what every classifying reader reads (aetheria-ew, classify-from-belief).
public readonly struct Reveal
{
    public readonly EquippedItem Item;
    public readonly EquippableItemData Claimed;
    public readonly RevealKind Kind;
    public readonly Spectrum Spectrum;
    public readonly float2 Bearing;
    public readonly float Time;

    public Reveal(EquippedItem item, RevealKind kind, Spectrum spectrum, float2 bearing, float time, EquippableItemData claimed)
    {
        Item = item;
        Claimed = claimed;
        Kind = kind;
        Spectrum = spectrum;
        Bearing = bearing;
        Time = time;
    }
}

// What an observer aims at on its target (Entity.AimedAt): exactly one of a revealed item or a mount of the hull the observer
// believes the target to be (Entity.LayoutOf), or nothing. A mount is a believed position, never the true item on it.
public readonly struct AimTarget
{
    public readonly EquippedItem Item;
    public readonly HardpointData Mount;

    private AimTarget(EquippedItem item, HardpointData mount)
    {
        Item = item;
        Mount = mount;
    }

    public static AimTarget None => default;
    public static AimTarget OfItem(EquippedItem item) => new AimTarget(item, null);
    public static AimTarget OfMount(HardpointData mount) => new AimTarget(null, mount);
}

// One weapon or gear row of a ship's schematic as its viewer is entitled to read it (aetheria-ew, classify-from-belief; ruling
// ew-claim-weapon-measure-ruled). Made only by Entity.SchematicRows. `Item` is the true item: the selection mark's key and,
// on the viewer's own ship, the live gear. `Claimed` is the class the row shows. The range label is the live range on
// the viewer's own ship and the claimed design's rated range on any other; a row whose claimed class is not a weapon has
// no range. The viewer never sees a target item's quality, wear or power. A renderer shows these and decides nothing.
// A mount row (`Mount` set, `Item` and `Claimed` null) is a hardpoint of the hull the viewer believes the ship to be, with
// nothing of the ship's claimed on it: where something is, not what.
public readonly struct SchematicRow
{
    public readonly EquippedItem Item;
    public readonly EquippableItemData Claimed;
    public readonly HardpointData Mount;
    private readonly bool _own;

    internal SchematicRow(EquippedItem item, EquippableItemData claimed, bool own)
    {
        Item = item;
        Claimed = claimed;
        Mount = null;
        _own = own;
    }

    internal SchematicRow(HardpointData mount) : this()
    {
        Mount = mount;
    }

    // What a renderer compares to know the rows changed. Range is a reading, not part of the key.
    public (EquippedItem, EquippableItemData, HardpointData) Key => (Item, Claimed, Mount);

    // Whether this row is the one `aim` points at: a claimed-item row by its item, a mount row by its mount.
    public bool Marks(AimTarget aim) => Item != null ? aim.Item == Item : aim.Mount != null && aim.Mount == Mount;

    public float? Range => _own
        ? Item.Behaviors.OfType<Weapon>().First().Range
        : Claimed?.Behaviors.OfType<WeaponData>().FirstOrDefault()?.RatedRange;
}

// A subject's removal from a zone as the zone recorded it (death, dock, warp, any removal): where it was and how
// bright its light was (its Visibility at removal). Judged by each observer's Sense under the
// light-act gate; notification only, one tick long, it decides nothing.
public readonly struct Departure
{
    public readonly Entity Subject;
    public readonly float2 Position;
    public readonly float Signature;

    public Departure(Entity subject, float2 position, float signature)
    {
        Subject = subject;
        Position = position;
        Signature = signature;
    }
}

// How much an observer holds of one subject, derived on read by Entity.ContactOf from its track, its reveals and
// the zone clock. Detected: tracked, or a reveal younger than GameplaySettings.BearingMemory. Tracked: exactly
// membership of VisibleEntities. Classified: detected, with any reveal in the book. Identified: the track has reached
// TargetGearInfoThreshold, and holds a hull belief: Profile, the hull class this observer believes the subject is (null
// below Identified; aetheria-ew, classify-from-belief; seen-through arrives with the judge). Bearing is the true
// bearing while tracked, else the freshest reveal's.
public readonly struct Contact
{
    public readonly bool Detected;
    public readonly bool Tracked;
    public readonly bool Classified;
    public readonly bool Identified;
    public readonly float2 Bearing;
    public readonly float Info;
    public readonly HullData Profile;

    public Contact(bool detected, bool tracked, bool classified, bool identified, float2 bearing, float info, HullData profile)
    {
        Profile = profile;
        Detected = detected;
        Tracked = tracked;
        Classified = classified;
        Identified = identified;
        Bearing = bearing;
        Info = info;
    }
}
