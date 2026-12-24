/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;
using int2 = CultMath.int2;

[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class Shape
{
    [JsonProperty("name"), Key(0)] public bool[,] Cells;
    
    private bool _dirty = true;

    public Shape()
    {
        Cells = new bool[1,1];
        Cells[0, 0] = true;
    }

    public Shape(int width, int height)
    {
        Cells = new bool[width, height];
    }
    
    [IgnoreMember]
    public int Width
    {
        get { return Cells.GetLength(0); }
        set { Resize(value, Height); }
    }

    [IgnoreMember]
    public int Height
    {
        get { return Cells.GetLength(1); }
        set { Resize(Width, value); }
    }

    public void Resize(int width, int height)
    {
        var newCells = new bool[width, height];
        
        for (int x = 0; x < width; x++)
        {
            for (int y = 0; y < height; y++)
            {
                newCells[x, y] = x >= Width || y >= Height || Cells[x, y];
            }
        }

        Cells = newCells;
        _dirty = true;
    }

    private static int mod(int x, int m) {
        int r = x%m;
        return r<0 ? r+m : r;
    }
    
    public int2 Rotate(int2 position, ItemRotation rotation)
    {
        return rotation switch
        {
            ItemRotation.Clockwise => int2(position.y, Width - 1 - position.x),
            ItemRotation.Reversed => int2(Width - 1 - position.x, Height - 1 - position.y),
            ItemRotation.CounterClockwise => int2(Height - 1 - position.y, position.x),
            _ => int2(position.x, position.y)
        };
    }

    private int2[] _cachedShapeCoordinates;
    
    [IgnoreMember]
    public int2[] Coordinates
    {
        get
        {
            Refresh();
            return _cachedShapeCoordinates;
        }
    }

    private IEnumerable<int2> EnumerateShapeCoordinates()
    {
        for (int y = 0; y < Height; y++)
        {
            for(int x = 0; x < Width; x++)
            {
                if(Cells[x,y]) yield return int2(x, y);
            }
        }
    }

    private int2[] _cachedAllShapeCoordinates;
    
    [IgnoreMember]
    public int2[] AllCoordinates
    {
        get
        {
            Refresh();
            return _cachedAllShapeCoordinates;
        }
    }

    private IEnumerable<int2> EnumerateAllShapeCoordinates()
    {
        for (int y = 0; y < Height; y++)
        {
            for(int x = 0; x < Width; x++)
            {
                yield return int2(x, y);
            }
        }
    }

    private float2 _centerOfMass;

    [IgnoreMember]
    public float2 CenterOfMass
    {
        get
        {
            Refresh();
            return _centerOfMass;
        }
    }

    // One dirty flag: Coordinates, AllCoordinates and CenterOfMass are caches of Cells and recompute together.
    private void Refresh()
    {
        if (!_dirty) return;
        _cachedShapeCoordinates = EnumerateShapeCoordinates().ToArray();
        _cachedAllShapeCoordinates = EnumerateAllShapeCoordinates().ToArray();
        _centerOfMass = _cachedShapeCoordinates.Aggregate(float2.zero, (total, coord) => total + coord) / _cachedShapeCoordinates.Length;
        _dirty = false;
    }

    public bool this[int2 pos] {
        get { return pos.x >= 0 && pos.y >= 0 && pos.x < Width && pos.y < Height && Cells[pos.x, pos.y]; }
        set
        {
            if (pos.x < 0 || pos.y < 0 || pos.x >= Width || pos.y >= Height) return;
            _dirty = true;
            Cells[pos.x, pos.y] = value;
        }
    }

    public Shape Shrink()
    {
        var shape = new Shape(Width, Height);
        foreach(var shapeCoord in Coordinates)
            shape[shapeCoord] = (
                this[shapeCoord + int2(-1,-1)] && this[shapeCoord + int2(0,-1)] && this[shapeCoord + int2(1,-1)] &&
                this[shapeCoord + int2(-1,0)] && this[shapeCoord + int2(1,0)] && 
                this[shapeCoord + int2(-1,1)] && this[shapeCoord + int2(0,1)] && this[shapeCoord + int2(1,1)]
            );
        return shape;
    }

    public Shape Inset(Shape inset, int2 insetPosition, ItemRotation rotation = ItemRotation.None)
    {
        var shape = new Shape(max(Width,insetPosition.x + inset.Width - 1), max(Height, insetPosition.y + inset.Height - 1));
        foreach (var v in inset.Coordinates)
        {
            var insetCoord = inset.Rotate(v, rotation) + insetPosition;
            shape[insetCoord] = true;
        }

        return shape;
    }

    public Shape Expand()
    {
        var shape = new Shape(Width, Height);
        foreach (var shapeCoord in AllCoordinates)
            shape[shapeCoord] = (
                this[shapeCoord + int2(-1,-1)] || this[shapeCoord + int2(0,-1)] || this[shapeCoord + int2(1,-1)] ||
                this[shapeCoord + int2(-1,0)] || this[shapeCoord] || this[shapeCoord + int2(1,0)] || 
                this[shapeCoord + int2(-1,1)] || this[shapeCoord + int2(0,1)] || this[shapeCoord + int2(1,1)]
            );
        return shape;
    }

    // TODO: Use the power of math to optimize this function!
    // Try to find a rotation and position with which a shape can be placed to fit within another shape
    public bool FitsWithin(Shape other, out ItemRotation rotation, out int2 position)
    {
        // Try every item orientation
        foreach(var rot in (ItemRotation[])Enum.GetValues(typeof(ItemRotation)))
        {
            rotation = rot;
            if (FitsWithin(other, rot, out var pos))
            {
                position = pos;
                return true;
            }
        }

        rotation = ItemRotation.None;
        position = int2.zero;
        return false;
    }
    
    // Try to find a position with which a shape can be placed to fit within another shape
    public bool FitsWithin(Shape other, ItemRotation rotation, out int2 position)
    {
        var width = rotation == ItemRotation.Clockwise || rotation == ItemRotation.CounterClockwise ? Height : Width;
        var height = rotation == ItemRotation.Clockwise || rotation == ItemRotation.CounterClockwise ? Width : Height;
        // Try every item position that could possibly fit
        for(int x = 0; x < other.Width - width + 1; x++)
        {
            for (int y = 0; y < other.Height - height + 1; y++)
            {
                position = int2(x, y);
                if (FitsAt(other, rotation, position)) return true;
            }
        }

        position = int2.zero;
        return false;
    }

    // Whether this shape, turned to a rotation and placed at a position, lies wholly within another shape's cells
    public bool FitsAt(Shape other, ItemRotation rotation, int2 position)
    {
        foreach (var v in Coordinates)
            if (!other[Rotate(v, rotation) + position]) return false;
        return true;
    }

    // Set every cell on the line from a to b to true according to Bresenham's Line Algorithm
    public void SetLine(float2 a, float2 b)
    {
        if  (a.Equals(b))            
        {            
            return;
        }
        
        // If line gradient is steep, swap x and y
        bool steep = Math.Abs(b.y - a.y) > Math.Abs(b.x - a.x);
        if (steep)
        {
            a = new float2(a.y, a.x);
            b = new float2(b.y, b.x);
        }

        // If b is closer to the origin than a, swap a and b.
        if (a.x > b.x)
        {
            var temp = a;
            a = b;
            b = temp;
        }
        
        float dx = b.x - a.x;
        float dy = b.y - a.y;
        float derr = Math.Abs(dy / dx); // dx != 0
        
        int y = (int) Math.Round(a.y);
        int xStart = (int) Math.Round(a.x);
        float error = (a.y - y) + (xStart - a.x) * derr;

        for (int x = xStart; x <= (int) Math.Round(b.x); x++)
        {
            if (x >= 0 && x < Width && y >= 0 && y < Height)
            {
                this[int2(steep ? y : x, steep ? x : y)] = true;
            }
            error += derr;
            if (error >= 0.5f)
            {
                y += Math.Sign(dy);
                error -= 1f;
            }
        }

    }

}

[JsonObject(MemberSerialization.OptIn)]
public abstract class ItemData
{
    [Inspectable, CultName, JsonProperty("name"), Key(1)]
    public string Name;
    
    [Inspectable, CultInspectorTextArea, JsonProperty("description"), Key(2)]
    public string Description;

    // MessagePack key 3 belonged to a removed creator/faction reference field; do not reuse it. That provenance
    // now lives on FactionProductData, and branding is derived, never stored on the design.

    [Inspectable, JsonProperty("mass"), Key(4)]
    public float Mass;

    [InspectableSchematicShape, JsonProperty("shape"), Key(5)]
    public Shape Shape;

    // Heat needed to change temperature of 1 gram by 1 degree
    [Inspectable, JsonProperty("specificHeat"), Key(6)]
    public float SpecificHeat = 1;
    
    [Inspectable, JsonProperty("conductivity"), Key(7)]
    public float Conductivity = 1;
    
    [Inspectable, JsonProperty("price"), Key(8)]
    public int Price = 0;
}

[CultDocument("aetheria.simplecommoditydata", "1"), Inspectable, MessagePackObject]
public class SimpleCommodityData : ItemData
{
    // MessagePack keys 6, 7, 8 and 11 belonged to removed resource-distribution fields, and key 10 to the removed stored Category; do not reuse them.

    [Inspectable, JsonProperty("maxStackSize"), Key(9)]
    public int MaxStack = 10;

    // A commodity is one cell unless authored otherwise: crate size is a balance knob, and a cargo bay reads Shape to store the good.
    public SimpleCommodityData() => Shape = new Shape();
}

[JsonObject(MemberSerialization.OptIn)]
public abstract class CraftedItemData : ItemData
{
    // The named slots this design is assembled from. A stat may read the quality of the part filling one.
    [Inspectable, JsonProperty("roles"), Key(9)]  
    public List<ItemRole> Roles = new List<ItemRole>();
}

// One slot in a design: every laser has a focusing array. A role is a named slot with a count: the design takes Count units
// of a part, and any commodity whose recipe Fills the role can be that part. What fills it is a quality, authored per role
// by each manufacturer's product. Records written before Count existed read it as 1.
[MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class ItemRole
{
    [Inspectable, JsonProperty("name"), Key(0)]
    public string Name;

    [Inspectable, JsonProperty("count"), Key(1)]
    public int Count = 1;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(2)] [CultElementId] public string Id = "";
}

[CultDocument("aetheria.compoundcommoditydata", "1"), Inspectable, MessagePackObject]
public class CompoundCommodityData : CraftedItemData
{
    // MessagePack keys 10 and 11 belonged to the removed demand weights and classification; do not reuse them.

    // The most units of one lot a cargo cell holds. A sim-tuned knob; records written before it existed read 10.
    [Inspectable, JsonProperty("maxStackSize"), Key(12)]
    public int MaxStack = 10;

    // A commodity is one cell unless authored otherwise: crate size is a balance knob, and a cargo bay reads Shape to store the good.
    public CompoundCommodityData() => Shape = new Shape();
}

[CultDocument("aetheria.consumableitemdata", "1"), Inspectable, MessagePackObject]
public class ConsumableItemData : CraftedItemData
{
    [Inspectable, JsonProperty("behaviors"), Key(10)]
    public List<BehaviorData> Behaviors = new List<BehaviorData>();

    [Inspectable, JsonProperty("stackable"), Key(11)]
    public bool Stackable;

    [Inspectable, JsonProperty("duration"), Key(12)]
    public float Duration;

    [Inspectable, CultInspectorAssetGuid, JsonProperty("icon"), Key(13)]
    public string Icon;

    [Inspectable, JsonProperty("effectiveness"), Key(14)]
    public BezierCurve Effectiveness = new BezierCurve
    {
        Keys = new[] { float4(0f, 1f, 0f, 0f), float4(1f, 1f, 0f, 0f) }
    };
}

[JsonObject(MemberSerialization.OptIn)]
public abstract class EquippableItemData : CraftedItemData
{
    [Inspectable, CultInspectorAssetGuid, JsonProperty("schematic"), Key(10)]
    public string Schematic;
    
    [Inspectable, JsonProperty("behaviors"), Key(11)]  
    public List<BehaviorData> Behaviors = new List<BehaviorData>();

    [Inspectable, JsonProperty("durability"), Key(12)]
    public float Durability;
    
    // R-heat requires every equippable to carry a coherent heat response (StatValidation.ValidateHeatResponse
    // refuses a zero-span range), so these four fields default to a legal, non-degenerate placeholder rather
    // than to a zero-span trap -- the same shape HeatResponseTests' own fixture authors by hand. A design that
    // cares about its thermal behaviour overrides all four; one that does not (most test fixtures, most gear
    // that predates R-heat and has not been reviewed) still opens and evaluates sanely instead of refusing to
    // load or resolving to a permanently-dead Performance().
    [InspectableTemperature, JsonProperty("minTemp"), Key(13)]
    public float MinimumTemperature = 0;

    [InspectableTemperature, JsonProperty("maxTemp"), Key(14)]
    public float MaximumTemperature = 100;

    // [InspectableField, JsonProperty("durabilityExponent"), Key(15), SimplePerformanceStat]
    // public PerformanceStat DurabilityExponent = new PerformanceStat();
    //
    // [InspectableField, JsonProperty("heatExponent"), Key(16), SimplePerformanceStat]
    // public PerformanceStat HeatExponent = new PerformanceStat();
    
    // MessagePack key 17 belonged to HeatPerformanceCurve, a BezierCurve; R-heat (docs/stats-and-power-cut.md)
    // replaced the authored shape with minimum, maximum, optimum and plateau width. Do not reuse.

    [Inspectable, JsonProperty("resilience"), Key(18)]
    public float ThermalResilience = 1;
    
    // [Inspectable, JsonProperty("sfx"), Key(19)]
    // public string SoundEffectTrigger;
    
    [Inspectable, CultInspectorAssetGuid, JsonProperty("actionIcon"), Key(20)]
    public string ActionBarIcon;

    // Keys 21 (soundBank) and 22 (audioStats) held Wwise ids; audio is native Unity plus AquaSynth now. Retired; never reuse them.
    
    [IgnoreMember]
    public abstract HardpointType HardpointType { get; }

    // R-heat (docs/stats-and-power-cut.md): the authored shape is minimum, maximum (both above), optimum and
    // plateau width. Where the part likes to be, and how forgiving it is. Authored, not derived -- the 100-sample
    // bezier scan that used to infer this from HeatPerformanceCurve is gone, and so is its cache.
    [InspectableTemperature, JsonProperty("optimalTemperature"), Key(30)]
    public float OptimalTemperature = 50;

    // The band, centered on OptimalTemperature, across which performance is 1. Plateau width is the
    // operational-lifespan lever: inside it, Wear's thermal term is zero (Performance() returns exactly 1), so a
    // well-managed item takes wear only from deltaTemp (Entity.cs UpdatePerformance).
    [Inspectable, JsonProperty("plateauWidth"), Key(31)]
    public float PlateauWidth = 20;

    // Performance is 1 across the plateau and falls linearly to 0 at each bound -- asymmetric whenever the
    // optimum is off-centre, which is how most gear behaves and how negent gear inverts. The plateau clamps to
    // the bounds rather than poking past them, defensively, though StatValidation already refuses an authored
    // overshoot at load -- this is redundant, not load-bearing.
    public float Performance(float temperature)
    {
        if (temperature <= MinimumTemperature || temperature >= MaximumTemperature) return 0f;
        var halfPlateau = PlateauWidth * 0.5f;
        var plateauLow = max(MinimumTemperature, OptimalTemperature - halfPlateau);
        var plateauHigh = min(MaximumTemperature, OptimalTemperature + halfPlateau);
        if (temperature >= plateauLow && temperature <= plateauHigh) return 1f;
        if (temperature < plateauLow)
            return saturate(unlerp(MinimumTemperature, plateauLow, temperature));
        return saturate(unlerp(MaximumTemperature, plateauHigh, temperature));
    }
}

[CultDocument("aetheria.geardata", "1"), Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class GearData : EquippableItemData
{
    [Inspectable, JsonProperty("hardpointType"), Key(23)]
    public HardpointType Hardpoint;

    [IgnoreMember] public override HardpointType HardpointType => Hardpoint;
}

[CultDocument("aetheria.cargobaydata", "1"), Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class CargoBayData : EquippableItemData
{
    [Inspectable, JsonProperty("interiorShape"), Key(24)]
    public Shape InteriorShape;
    
    [IgnoreMember] public override HardpointType HardpointType => HardpointType.Tool;

    // What the bay is for, the design's and never an instance's (ruling station-bays-by-category): read from the type, the way HardpointType is.
    // A plain cargo bay is the general hold; the role bays hold commodity stacks only.
    [IgnoreMember] public virtual BayRole Role => BayRole.Stock;
}

// A cargo bay's role (ruling station-bays-by-category): Stock holds anything (ship holds, a station's gear stock), Ingredients holds
// the goods a station's facilities and crew draw, Products the goods it makes and the goods its haul orders name.
public enum BayRole { Stock, Ingredients, Products }

// A bay for what a station's facilities and crew draw (StationWants). Commodity stacks only.
[CultDocument("aetheria.ingredientbaydata", "1"), Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class IngredientBayData : CargoBayData
{
    [IgnoreMember] public override BayRole Role => BayRole.Ingredients;
}

// A bay for what a station's facilities make and what its haul orders name (StationWants). Commodity stacks only.
[CultDocument("aetheria.productbaydata", "1"), Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class ProductBayData : CargoBayData
{
    [IgnoreMember] public override BayRole Role => BayRole.Products;
}

[CultDocument("aetheria.dockingbaydata", "1"), Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class DockingBayData : CargoBayData
{
    [Inspectable, JsonProperty("maxSize"), Key(25)]
    public int2 MaxSize;
}

// A silo: a product bay seated on a Facility row (idea stations-gear-map.one-mount-for-station-gear), listed by the kinds that
// carry it. Commodity stacks only, so gear, consumables and crafted sales never land in it.
[CultDocument("aetheria.silodata", "1"), Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class SiloData : ProductBayData
{
    [IgnoreMember] public override HardpointType HardpointType => HardpointType.Facility;
}

[CultDocument("aetheria.weaponitemdata", "1"), MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class WeaponItemData : GearData
{
    [Inspectable, JsonProperty("range"), Key(24)]
    public WeaponRange WeaponRange;
    
    [Inspectable, JsonProperty("caliber"), Key(25)]
    public WeaponCaliber WeaponCaliber;
    
    [Inspectable, JsonProperty("weaponType"), Key(26)]
    public WeaponType WeaponType;
    
    [Inspectable, JsonProperty("fireTypes"), Key(27)]
    public WeaponFireType WeaponFireTypes;
    
    [Inspectable, JsonProperty("modifiers"), Key(28)]
    public WeaponModifiers WeaponModifiers;

    // Cut 12.4(a) (docs/fire-control-cut.md): the authored blast radius a weapon's shot detonates with, in
    // world units. Renamed from slot 29's old airburst-range field -- the slot and type are unchanged, so
    // CultCache opens the catalog as compatible drift. Null (every shipped record) means no blast; WeaponModifiers
    // no longer decides this (Q12-6, "WeaponModifiers are labels, not behaviour").
    [Inspectable, JsonProperty("blastRadius"), Key(29)]
    public float? BlastRadius;

    // Cut 12.4(a): what kind of blast BlastRadius describes. Nullable under the 7.4 rule -- null means no
    // blast, and every shipped record reads null. FireControl.Fire freezes this from the weapon only when
    // BlastRadius > 0; a fuse without a radius, or a radius without a fuse, is inert and resolves as a direct
    // hit (nothing polices that, per Q12-6). Key 30 and 31 belong to EquippableItemData's OptimalTemperature
    // and PlateauWidth, inherited here -- the next free key across WeaponItemData's own ancestry is 32.
    [Inspectable, JsonProperty("fuse"), Key(32)]
    public WeaponFuse? Fuse;
}

// CompatibleSchemaIds accepts dropping retired Key(34) (Assemblies) when migrating pre-cut-t6a HullData records.
[CultDocument("aetheria.hulldata", "1", CompatibleSchemaIds = new[] { "sha256:eca1f67f4a3d2b682f7c5ff0e250229be856d941b38cdaac9a16bb45e60197a4" }), Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class HullData : EquippableItemData
{
    [Inspectable, JsonProperty("hardpoints"), Key(23)]  
    public List<HardpointData> Hardpoints = new List<HardpointData>();

    [Inspectable, CultInspectorAssetGuid, JsonProperty("prefab"), Key(24)]  
    public string Prefab;

    [Inspectable, JsonProperty("hullType"), Key(25)]
    public HullType HullType;

    // Key(26) retired 2026-10-16 (per-hull GridOffset; the layer is the kind's, GameplaySettings). Do not reuse.

    [Inspectable, JsonProperty("armor"), Key(27)]
    public float Armor;

    [Inspectable, JsonProperty("drag"), Key(28)]
    public float Drag;
    
    [Inspectable, JsonProperty("canTow"), Key(29)]
    public bool CanTow;

    // The hull's visual: a ShipAuthoring record holding its model package, or unset for a Unity-prefab hull. A hull
    // names exactly one of Prefab and Visual. Keys 30 and 31 are EquippableItemData's, so 32 is the next free key.
    [Inspectable, JsonProperty("visual"), Key(32)]
    public CultRecordRef<ShipAuthoring> Visual;

    // What a station hull is built to be (StationKinds): set on every Station hull and on no other. The hull names its kind
    // and the kind names no hull, so a package can add a faction's model of a kind without editing any kind record.
    [Inspectable, JsonProperty("kind"), Key(33)]
    public CultRecordRef<StationKindData> Kind;

    // Key(34) retired 2026-12-13 (subregion-carving assemblies replaced by per-part Parts at Key(35)). Do not reuse.

    // Independently articulated hull parts (ruling cut-t6-posed-3d-parts-per-part-schematics): each part owns its own
    // local schematic grid, hardpoints, armor, and canonical projection basis in part-local mesh space.
    [Inspectable, JsonProperty("parts"), Key(35)]
    public List<HullPartData> Parts = new List<HullPartData>();

    // Optional explicit canonical projection basis for Core (Parts[0]); when null, derived from Shape.CenterOfMass
    // and GameplaySettings.SchematicCellSize (+X starboard, +Z bow, +Y up).
    [Inspectable, JsonProperty("coreBasis"), Key(36)]
    public PartSchematicBasis CoreBasis;

    // Opt-in two-sided schematic armor/mount layers for Core (ruling cut-t6-two-sided-part-schematics).
    // False by default on dorsal ships; true for two-sided coronal/mech Core hulls. Key 38 is the next free key.
    [Inspectable, JsonProperty("coreTwoSided"), Key(37)]
    public bool CoreTwoSided;

    // The farthest corner of any occupied hull cell from the centre of mass the schematic frame uses, in world
    // units: a true bound on how far the hull reaches from its position (the half-diagonal of the bounding box is not,
    // as FireControl.Detonate's comment records). A cell at (x, y) spans x +/- .5 and y +/- .5.
    public float Reach(float cellSize)
    {
        var com = Shape.CenterOfMass;
        var far = 0f;
        foreach (var c in Shape.Coordinates)
            foreach (var (dx, dy) in new[] { (-.5f, -.5f), (.5f, -.5f), (-.5f, .5f), (.5f, .5f) })
                far = max(far, length(float2(c.x + dx, c.y + dy) - com));
        return far * cellSize;
    }

    [IgnoreMember]
    public Shape InteriorCells
    {
        get
        {
            if (_interiorCells == null)
            {
                _interiorCells = Shape.Shrink();
            }

            return _interiorCells;
        }
    }

    private Shape _interiorCells;

    [IgnoreMember] public override HardpointType HardpointType => HardpointType.Hull;
}

// Which face of a two-sided hull part a mount or armor layer belongs to (ruling cut-t6-two-sided-part-schematics).
// Single-sided parts always resolve to Outer (0).
public enum PartFace
{
    Outer = 0,
    Inner = 1
}

[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class HardpointData
{
    [Inspectable, JsonProperty("type"), Key(0)] public HardpointType Type;
    [Inspectable, JsonProperty("position"), Key(1)] public int2 Position;
    [Inspectable, JsonProperty("shape"), Key(2)] public Shape Shape = new Shape();
    [Inspectable, JsonProperty("transform"), Key(3)] public string Transform;
    [Inspectable, JsonProperty("rotation"), Key(4)] public ItemRotation Rotation;
    [Inspectable, JsonProperty("armor"), Key(5)] public float Armor;
    // Full arc width in degrees a weapon on this hardpoint may bear across; 0 means "use
    // GameplaySettings.FiringArc" (docs/fire-control-cut.md R6). Turrets author 360 (Q1).
    // On a Thruster hardpoint it is the full gimbal width: the row swings +-FiringArc/2 about Rotation, 0 is a
    // fixed thruster, and there is no GameplaySettings fallback.
    [Inspectable, JsonProperty("firingArc"), Key(6)] public float FiringArc;
    // Thruster hardpoints sharing a non-empty Row swing as one row; a Thruster hardpoint with FiringArc > 0 and no Row
    // is a row of one. Only a Thruster hardpoint may state one.
    [Inspectable, JsonProperty("row"), Key(7)] public string Row;

    public override string ToString()
    {
        return $"{Enum.GetName(typeof(HardpointType), Type)} Hardpoint {Rotation.Arrow()}";
    }

    // The one fit rule for hardpoint gear (operator, 2026-09-30: "Hardpoint fit is loose: nobody's gonna stop you
    // from putting a small reactor in a large reactor's hardpoint"): gear of this hardpoint's type fits when its shape,
    // laid in at the hardpoint's rotation, lies within the hardpoint's cells. TakesAt is the same rule at one offset
    // from the hardpoint's origin, which is where equipping places it.
    public bool Takes(EquippableItemData design) =>
        design.HardpointType == Type && design.Shape.FitsWithin(Shape, Rotation, out _);

    public bool TakesAt(EquippableItemData design, int2 offset) =>
        design.HardpointType == Type && design.Shape.FitsAt(Shape, Rotation, offset);

    // Generation's placement preference, not a fit rule: gear that fits and fills every cell of the hardpoint.
    public bool IsFilledBy(EquippableItemData design) =>
        Takes(design) && design.Shape.Coordinates.Length == Shape.Coordinates.Length;

    [IgnoreMember]
    public float3 TintColor
    {
        get
        {
            return GetColor(Type);
        }
    }

    public static float3 GetColor(HardpointType type)
    {
        if (_tintColors == null)
        {
            var hardpointTypes = (HardpointType[]) Enum.GetValues(typeof(HardpointType));
            _tintColors = hardpointTypes.ToDictionary(x => x,
                x => ColorMath.HsvToRgb(float3(frac((float)(int)x/hardpointTypes.Length + .25f), 1, 1)));
        }

        return _tintColors.ContainsKey(type) ? _tintColors[type] : _tintColors[HardpointType.Hull];
    }
    
    private static Dictionary<HardpointType, float3> _tintColors;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(8)] [CultElementId] public string Id = "";
    // Which armor/mount face this hardpoint sits on when its host part is two-sided (defaults to Outer = 0).
    [Inspectable, JsonProperty("face"), Key(9)] public PartFace Face;
}

// Canonical schematic projection frame for a hull part (Core or articulated part), defined in part-local Sim mesh
// space independently of any 3D hinge/joint pivot axes so skewed hinge axes never foreshorten or mis-project hits
// onto schematic cells (ruling cut-t6-posed-3d-parts-per-part-schematics).
[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class PartSchematicBasis
{
    [Inspectable, JsonProperty("origin"), Key(0)] public float3 Origin;
    [Inspectable, JsonProperty("axisU"), Key(1)] public float3 AxisU = float3(1f, 0f, 0f);
    [Inspectable, JsonProperty("axisV"), Key(2)] public float3 AxisV = float3(0f, 0f, 1f);
    [Inspectable, JsonProperty("normal"), Key(3)] public float3 Normal = float3(0f, 1f, 0f);
    [Inspectable, JsonProperty("cellSize"), Key(4)] public float CellSize = 1f;
}

// An independently articulated hull part (such as an Orchid petal): owns its own local schematic grid, hardpoints,
// armor, slew rate, and canonical part-local projection basis, driven by a hull-part anchor on a 3D ShipJoint chain.
[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class HullPartData
{
    // The label: unique in the hull, and the Id of the hull-part anchor whose mesh and joint drive this part.
    [Inspectable, JsonProperty("id"), Key(0)] public string Id;
    [Inspectable, JsonProperty("shape"), Key(1)] public Shape Shape = new Shape();
    [Inspectable, JsonProperty("hardpoints"), Key(2)] public List<HardpointData> Hardpoints = new List<HardpointData>();
    [Inspectable, JsonProperty("armor"), Key(3)] public float Armor;
    // Degrees per second for joint actuation, above 0.
    [Inspectable, JsonProperty("slew"), Key(4)] public float Slew = 30f;
    [Inspectable, JsonProperty("schematicBasis"), Key(5)] public PartSchematicBasis SchematicBasis = new PartSchematicBasis();
    // Optional UI unfolded-layout placement hint in schematic cells.
    [Inspectable, JsonProperty("uiOffset"), Key(6)] public int2 UiOffset;
    // Element identity, derived from the part id so it never changes across rewrites.
    [Key(7)] [CultElementId(nameof(Id))] public string ElementId = "";
    // Opt-in two-sided armor/mount layers on this part (ruling cut-t6-two-sided-part-schematics); false by default.
    [Inspectable, JsonProperty("isTwoSided"), Key(8)] public bool IsTwoSided;
}

// What a PerformanceStat reads to resolve one number: the lot it prices quality against, and the per-context
// factors that used to be three separate Evaluate bodies. EquippedItem, ConsumableItemEffect and the
// unequipped case (ItemManager's own private context) are the three implementations; each supplies only the
// sources it has, and says so through what it returns rather than through a second, quietly different formula.
// Cut 1 (docs/stats-and-power-cut.md): each factor now takes the declaring term's own exponent rather than
// reading a fixed field off the stat, because the stat no longer carries one fixed field per source.
public interface IStatContext
{
    Lot Lot { get; }
    float HeatFactor(float exponent);
    float DurabilityFactor(float exponent);
    // Progress through a consumable effect's duration, standing in for "condition" on a consumable the way heat
    // does for equipped gear. Only ConsumableItemEffect has one; every other context is the identity (1).
    float ConsumableProgressFactor(float exponent);
    // Cut 6 (the power bus) wires this to the bus's grant ratio. F1 (docs/stats-and-power-cut.md, operator
    // ruling 2026-09-19): this is not one of the terms blended into the Min/Max interpolation -- PerformanceStat
    // applies it as a separate multiplier on the fully-resolved value, so zero supply always resolves to zero.
    float PowerSupplyFactor(float exponent);
    float ScaleModifier(PerformanceStat stat);
    float ConstantModifier(PerformanceStat stat);
}

// The declared sources a stat term can read. Closed: adding a member is a schema change with a census
// (docs/stats-and-power-cut.md §2).
public enum StatSource
{
    Heat,
    Durability,
    Quality,
    PowerSupply,
    ConsumableProgress
}

// One declared dependency of a stat: a source and the exponent it is raised to inside the stat's Min/Max
// interpolation. Role is meaningful only for Quality; PerformanceStat.Evaluate refuses it elsewhere.
[MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class StatTerm
{
    [JsonProperty("source"), Key(0)] public StatSource Source;
    [JsonProperty("exponent"), Key(1)] public float Exponent;
    // The design role whose part quality this term reads; unset reads the item's effective quality (Lot.EffectiveQuality).
    // Njordr states the same rule as a derivation over dimensions; this is that rule with one dimension.
    [Inspectable, JsonProperty("role"), Key(2)] public string Role;

    // Element identity: minted by the cache on write; "" means unset.
    [Key(3)] [CultElementId] public string Id = "";
}

[MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class PerformanceStat
{
    [JsonProperty("min"), Key(0)]  public float Min;

    [JsonProperty("max"), Key(1)]  public float Max;

    // MessagePack keys 2, 3, 4 and 5 belonged to fixed exponent fields (HeatExponentMultiplier,
    // DurabilityExponentMultiplier, QualityExponent, FromRole) now expressed as declared Terms below; do not
    // reuse them.

    [Inspectable, JsonProperty("terms"), Key(6)]
    public List<StatTerm> Terms = new List<StatTerm>();

    // Cut 2 (docs/stats-and-power-cut.md): this catalog object used to hold two Dictionary<Entity, ...> fields
    // here, keyed by every entity that ever evaluated it, with no removal -- the leak (§0.3). A stat is shared;
    // a resolved value, and the modifiers that shape it, are not. Both now live in the entity's own StatResolver
    // (StatResolver.cs), reachable only from the entity, so they die when the entity does instead of when the
    // process does. Do not reintroduce per-entity state here under any name.

    // The one evaluation path. A stat with no terms resolves to Max (the identity factor, 1, times Min/Max
    // interpolation lands on the top) -- that is the same number a stat with all-zero exponents produced before
    // this cut, because pow(x, 0) == 1 regardless of x. Callers keep their own NaN handling: an unequipped read
    // throws with diagnostic detail, an equipped or consumable read falls back to Min. That disagreement is not
    // named as a defect, so it is not touched here.
    //
    // F1 (docs/stats-and-power-cut.md, operator ruling 2026-09-19): PowerSupply is not folded into the
    // interpolation factor with every other source. Heat, Durability and Quality all describe "how worn/hot/well
    // made is this part" -- a part that is still there, just less good at its job, so blending toward Min is
    // right for them. Power is not a degradation of the part; it is whether the part is receiving anything to
    // work with at all, so it multiplies the fully-interpolated, fully-modified value instead: a PowerSupply term
    // still lives in this stat's own Terms list (it is still authored per stat, still censused in
    // PowerRequestFields below), it is just applied as a separate multiplier rather than contributing to
    // `factor`. Consequences named in the ruling: PowerSupply == 0 makes the whole
    // expression 0 regardless of Min (pow(0, exponent) == 0 for any exponent > 0), and a Min == Max stat still
    // responds to a PowerSupply term because the multiplier no longer has to move a degenerate interpolation.
    public float Evaluate(IStatContext context)
    {
        var factor = 1f;
        var powerMultiplier = 1f;
        foreach (var term in Terms)
        {
            if (term.Source == StatSource.PowerSupply)
            {
                powerMultiplier *= context.PowerSupplyFactor(term.Exponent);
                continue;
            }
            factor *= term.Source switch
            {
                // F6 (docs/stats-and-power-cut.md Cut 2 Soul pass): nothing ever calls Resolver.InvalidateSource
                // for StatSource.Quality. Harmless today because EquippedItem.Lot is set once in the constructor
                // and never reassigned, so the value this reads never actually moves under a live resolver entry.
                // §0b designs an upgrade as a lot swap the resolver must see ("an upgrade mints a new lot and
                // repoints the item, which the resolver sees as a quality-source change") -- that repoint does not
                // exist yet. Whichever cut adds it must also call InvalidateSource(item, StatSource.Quality) at
                // the point EquippedItem.Lot is reassigned, or every Quality-termed stat keeps the pre-upgrade
                // value forever.
                StatSource.Quality => pow(context.Lot.QualityForRole(term.Role), term.Exponent),
                StatSource.Heat => context.HeatFactor(term.Exponent),
                StatSource.Durability => context.DurabilityFactor(term.Exponent),
                StatSource.ConsumableProgress => context.ConsumableProgressFactor(term.Exponent),
                _ => throw new ArgumentOutOfRangeException(nameof(term.Source), term.Source, $"Unknown StatSource on {Min}-{Max} stat")
            };
        }
        // A stat whose span is a single value has nothing to interpolate: an unauthored stat is +infinity at both ends
        // (Tracking, EffectiveRange), and lerp(+inf, +inf, f) is NaN.
        var interpolated = Min == Max ? Min : lerp(Min, Max, factor);
        return (interpolated * context.ScaleModifier(this) + context.ConstantModifier(this)) * powerMultiplier;
    }
}

// Cut 1's loud refusal: the heat-response shape (min, max, optimum, plateau width) must describe a coherent
// range. Runs at catalog load (AetheriaStores.Open) and at every catalog write that goes through
// CultRecordRefs.Upsert (AetheriaStores.cs). That is not, in fact, every catalog write in this repository. F7
// (docs/stats-and-power-cut.md, Soul pass 2026-09-19) found four holes where the two named here left off, not
// one:
// - CultCache Studio's generic document editor writes straight through CultCache, bypassing Upsert, and Studio
//   exposes no per-document validation hook to attach to yet. Still open -- Studio is not this repository's to
//   patch from here.
// - tools/AetherDb/Program.cs's Dangling, ShieldMigrate and BrownoutMigrate commands each repair existing
//   records in place and so cannot go through Upsert (its cache.UpsertAsync(document) does not accept a
//   caller-supplied key -- see AetheriaStores.cs's own Validate comment); each lands its changes through
//   `db.Cache.Commit(batch => batch.Upsert(document.GetType(), document, key))`, CultCache's own batch API,
//   keyed explicitly to preserve the record's existing identity. `brownout-migrate apply` is how the shipped
//   catalog's PowerSupply terms were actually written (Cut 7), and all three now call
//   `AetheriaStores.Validate(document)` immediately before that commit -- the same checks Upsert runs, just
//   invoked directly since the identity-preserving write path cannot call Upsert itself. Closed: a dangling-ref
//   fixup, a shield migration or a brownout migration can no longer land an EquippableItemData or
//   ConsumableItemData with an invalid heat response, an unresolvable stat modifier reference, or a power
//   request that depends on its own supply.
public static class StatValidation
{
    public static void ValidateHeatResponse(EquippableItemData data)
    {
        if (float.IsNaN(data.MinimumTemperature) || float.IsNaN(data.MaximumTemperature) ||
            float.IsNaN(data.OptimalTemperature) || float.IsNaN(data.PlateauWidth))
            throw new InvalidOperationException(
                $"{data.Name}: heat response carries NaN (min {data.MinimumTemperature}, max {data.MaximumTemperature}, " +
                $"optimum {data.OptimalTemperature}, plateau {data.PlateauWidth})");
        if (data.MinimumTemperature == data.MaximumTemperature)
            throw new InvalidOperationException(
                $"{data.Name}: MinimumTemperature and MaximumTemperature are both {data.MinimumTemperature} -- a " +
                "zero-span range is dead at every temperature, which is an authoring error, not an authored immunity");
        if (data.OptimalTemperature < data.MinimumTemperature || data.OptimalTemperature > data.MaximumTemperature)
            throw new InvalidOperationException(
                $"{data.Name}: OptimalTemperature {data.OptimalTemperature} lies outside its bounds " +
                $"[{data.MinimumTemperature}, {data.MaximumTemperature}]");
        if (data.PlateauWidth < 0)
            throw new InvalidOperationException($"{data.Name}: PlateauWidth {data.PlateauWidth} is negative");
        var halfPlateau = data.PlateauWidth * 0.5f;
        var plateauLow = data.OptimalTemperature - halfPlateau;
        var plateauHigh = data.OptimalTemperature + halfPlateau;
        if (plateauLow < data.MinimumTemperature || plateauHigh > data.MaximumTemperature)
            throw new InvalidOperationException(
                $"{data.Name}: plateau [{plateauLow}, {plateauHigh}] pokes past its bounds " +
                $"[{data.MinimumTemperature}, {data.MaximumTemperature}] -- the plateau must clamp to the bounds, " +
                "not exceed them");
    }

    // Reject NaN PerformanceStat bounds on any behavior while allowing descending cost stats (Min > Max)
    // and +PositiveInfinity unauthored fields (e.g. EffectiveRange / Tracking).
    public static void ValidateStatsFinite(string ownerName, IEnumerable<BehaviorData> behaviors)
    {
        foreach (var behavior in behaviors ?? Enumerable.Empty<BehaviorData>())
        {
            if (behavior == null) continue;
            foreach (var field in behavior.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (field.FieldType != typeof(PerformanceStat)) continue;
                if (!(field.GetValue(behavior) is PerformanceStat stat)) continue;
                if (float.IsNaN(stat.Min) || float.IsNaN(stat.Max))
                    throw new InvalidOperationException(
                        $"{ownerName}: {behavior.GetType().Name}.{field.Name} carries NaN (min {stat.Min}, max {stat.Max})");
            }
        }
    }

    public static void ValidateWorkshop(string ownerName, IEnumerable<BehaviorData> behaviors)
    {
        foreach (var workshop in (behaviors ?? Enumerable.Empty<BehaviorData>()).OfType<WorkshopData>())
        {
            if (float.IsNaN(workshop.MaxQuality) || float.IsInfinity(workshop.MaxQuality) ||
                workshop.MaxQuality < 0.01f || workshop.MaxQuality > 1f)
                throw new InvalidOperationException(
                    $"{ownerName}: WorkshopData.MaxQuality {workshop.MaxQuality} must be finite and within [0.01, 1]");
        }
    }

    // Weapon MinRange and Range must be non-negative and never invert (MinRange <= Range at both Min and Max).
    // Descending cost stats such as Guided Missile Launcher MinRange 500..50 <= Range 1650..3500 remain valid.
    public static void ValidateWeaponRanges(string ownerName, IEnumerable<BehaviorData> behaviors)
    {
        foreach (var weapon in (behaviors ?? Enumerable.Empty<BehaviorData>()).OfType<WeaponData>())
        {
            if (weapon.MinRange == null || weapon.Range == null) continue;
            if (weapon.MinRange.Min < 0f || weapon.MinRange.Max < 0f ||
                weapon.Range.Min < 0f || weapon.Range.Max < 0f)
                throw new InvalidOperationException(
                    $"{ownerName}: {weapon.GetType().Name} has negative range bounds " +
                    $"(MinRange [{weapon.MinRange.Min}, {weapon.MinRange.Max}], Range [{weapon.Range.Min}, {weapon.Range.Max}])");
            if (weapon.MinRange.Min > weapon.Range.Min || weapon.MinRange.Max > weapon.Range.Max)
                throw new InvalidOperationException(
                    $"{ownerName}: {weapon.GetType().Name} MinRange [{weapon.MinRange.Min}, {weapon.MinRange.Max}] " +
                    $"exceeds Range [{weapon.Range.Min}, {weapon.Range.Max}]");
        }
    }

    // Validate ConsumableItemData Effectiveness curve shape when present, and require finite Duration > 0 and
    // a valid Effectiveness curve whenever any behavior stat declares StatSource.ConsumableProgress.
    public static void ValidateConsumable(ConsumableItemData consumable)
    {
        if (consumable == null) return;
        if (consumable.Effectiveness != null)
        {
            var keys = consumable.Effectiveness.Keys;
            if (keys == null || keys.Length == 0)
                throw new InvalidOperationException($"{consumable.Name}: Effectiveness curve has no keys");
            for (var i = 0; i < keys.Length; i++)
            {
                var k = keys[i];
                if (float.IsNaN(k.x) || float.IsInfinity(k.x) || float.IsNaN(k.y) || float.IsInfinity(k.y))
                    throw new InvalidOperationException(
                        $"{consumable.Name}: Effectiveness key {i} has non-finite position ({k.x}, {k.y})");
                if (float.IsNaN(k.z) || float.IsNaN(k.w))
                    throw new InvalidOperationException(
                        $"{consumable.Name}: Effectiveness key {i} has NaN tangent ({k.z}, {k.w})");
                if (i > 0 && k.x < keys[i - 1].x)
                    throw new InvalidOperationException(
                        $"{consumable.Name}: Effectiveness key {i} x={k.x} precedes previous key x={keys[i - 1].x}");
            }
        }

        var usesProgress = false;
        foreach (var behavior in consumable.Behaviors ?? Enumerable.Empty<BehaviorData>())
        {
            if (behavior == null) continue;
            foreach (var field in behavior.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (field.FieldType != typeof(PerformanceStat)) continue;
                if (!(field.GetValue(behavior) is PerformanceStat stat) || stat.Terms == null) continue;
                if (stat.Terms.Any(t => t.Source == StatSource.ConsumableProgress))
                {
                    usesProgress = true;
                    break;
                }
            }
            if (usesProgress) break;
        }

        if (usesProgress)
        {
            if (float.IsNaN(consumable.Duration) || float.IsInfinity(consumable.Duration) || consumable.Duration <= 0f)
                throw new InvalidOperationException(
                    $"{consumable.Name}: declares ConsumableProgress but Duration is {consumable.Duration}");
            if (consumable.Effectiveness == null)
                throw new InvalidOperationException(
                    $"{consumable.Name}: declares ConsumableProgress but Effectiveness curve is null");
        }
    }

    // Cut 2 (docs/stats-and-power-cut.md): a StatReference names its target by (type name, field name) so a
    // modifier can point at any design or behaviour without a hard type reference -- but before this cut an
    // unresolvable reference failed silently: StatModifier.Initialize left `_stats` null and the first
    // ApplyModifier threw an unhelpful NullReferenceException at random equip time. Resolving it here, once,
    // memoized, and failing loudly at catalog load or Upsert (through ValidateStatModifiers below) names the
    // record instead of leaving the bug for whoever equips the item first.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Target, string Stat), (Type Type, FieldInfo Field)> _resolvedStatFields =
        new System.Collections.Concurrent.ConcurrentDictionary<(string, string), (Type, FieldInfo)>();

    private static Type[] _statReferenceTypes;
    private static Type[] StatReferenceTypes => _statReferenceTypes ??= typeof(BehaviorData).GetAllChildClasses()
        .Concat(typeof(EquippableItemData).GetAllChildClasses()).ToArray();

    public static (Type Type, FieldInfo Field) ResolveStatField(StatReference reference)
    {
        var key = (reference.Target, reference.Stat);
        if (_resolvedStatFields.TryGetValue(key, out var cached)) return cached;
        var targetType = StatReferenceTypes.FirstOrDefault(t => t.Name == reference.Target);
        var field = targetType?.GetFields().FirstOrDefault(f => f.FieldType == typeof(PerformanceStat) && f.Name == reference.Stat);
        if (targetType == null || field == null)
            throw new InvalidOperationException(
                $"stat modifier targets \"{reference.Target}.{reference.Stat}\", which does not resolve to a PerformanceStat field");
        var resolved = (targetType, field);
        _resolvedStatFields[key] = resolved;
        return resolved;
    }

    // Runs wherever ValidateHeatResponse runs (AetheriaStores.Open, CultRecordRefs.Upsert): every StatModifierData
    // authored on this design must resolve, named here rather than at whichever equip happens to hit it first.
    public static void ValidateStatModifiers(string ownerName, IEnumerable<BehaviorData> behaviors)
    {
        foreach (var behavior in behaviors)
            if (behavior is StatModifierData modifier)
                try
                {
                    ResolveStatField(modifier.Stat);
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"{ownerName}: {ex.Message}");
                }
    }

    // Ruling missile-stats-now-gear-later: a munition design (a LauncherData or GuidedWeaponData behaviour) carries exactly
    // one of each of the five munition parts, and any other design carries none. Runs wherever ValidateStatModifiers runs,
    // so a launcher missing a part is named at catalog load and Upsert rather than at its first launch.
    public static void ValidateMunitionParts(string ownerName, IEnumerable<BehaviorData> behaviors)
    {
        var all = (behaviors ?? Enumerable.Empty<BehaviorData>()).Where(b => b != null).ToArray();
        var isMunition = all.Any(b => b is LauncherData || b is GuidedWeaponData);
        foreach (var part in new[] { typeof(MunitionHullData), typeof(MunitionThrusterData), typeof(MunitionSeekerData), typeof(MunitionControlData), typeof(MunitionFuelData) })
        {
            var count = all.Count(b => b.GetType() == part);
            var expected = isMunition ? 1 : 0;
            if (count != expected)
                throw new InvalidOperationException(
                    $"{ownerName}: carries {count} {part.Name}, but a {(isMunition ? "munition" : "non-munition")} design carries {expected}");
        }
    }

    // Ruling effective-range-authoring-ruled: mines are flat. A mine layer's Range and MinRange gate where it may lay; its
    // damage meets no range, so it carries no falloff authoring, and WeaponData.RangeFactor reads 1 inside the gate for the
    // mine, the AI and the panel alike. Refused here, with the other catalog rules, wherever those run.
    public static void ValidateMineLayerFlat(string ownerName, IEnumerable<BehaviorData> behaviors)
    {
        foreach (var layer in (behaviors ?? Enumerable.Empty<BehaviorData>()).OfType<MineLayerData>())
        {
            var effective = layer.EffectiveRange;
            if (effective == null || !float.IsPositiveInfinity(effective.Min) || !float.IsPositiveInfinity(effective.Max) || (effective.Terms != null && effective.Terms.Count > 0))
                throw new InvalidOperationException($"{ownerName}: {nameof(MineLayerData)}.{nameof(WeaponData.EffectiveRange)} is authored, but a mine layer carries no damage falloff");
            if (layer.DamageAtMaxRange != 0f)
                throw new InvalidOperationException($"{ownerName}: {nameof(MineLayerData)}.{nameof(WeaponData.DamageAtMaxRange)} is authored, but a mine layer carries no damage falloff");
        }
    }

    // Cut 7 (docs/stats-and-power-cut.md): "a stat naming a role its design lacks" must be refused, not silently
    // fall back to the lot's effective quality (Lot.QualityForRole already falls back for a role a lot never rolled
    // -- that is the intended forward-compat path for an old lot meeting a newly-authored role. This is the other
    // direction: a StatTerm naming a role the design itself never declared is an authoring mistake, not a lot
    // predating the role, and must fail loudly rather than silently reading generic quality). Every PerformanceStat
    // field on every behaviour is walked; only StatSource.Quality terms carry a Role at all (Evaluate ignores Role
    // for every other source).
    public static void ValidateRoleUsage(string ownerName, List<ItemRole> roles, IEnumerable<BehaviorData> behaviors)
    {
        var declared = new HashSet<string>((roles ?? new List<ItemRole>()).Select(r => r.Name));
        foreach (var behavior in behaviors ?? Enumerable.Empty<BehaviorData>())
        {
            if (behavior == null) continue;
            foreach (var field in behavior.GetType().GetFields().Where(f => f.FieldType == typeof(PerformanceStat)))
            {
                if (!(field.GetValue(behavior) is PerformanceStat stat) || stat.Terms == null) continue;
                foreach (var term in stat.Terms)
                {
                    if (term.Source != StatSource.Quality || string.IsNullOrEmpty(term.Role)) continue;
                    if (!declared.Contains(term.Role))
                        throw new InvalidOperationException(
                            $"{ownerName}: {behavior.GetType().Name}.{field.Name} names role \"{term.Role}\", " +
                            $"which this design does not declare (declared: {(declared.Count == 0 ? "none" : string.Join(", ", declared))})");
                }
            }
        }
    }

    // Cut 6 (docs/stats-and-power-cut.md): "a stat that decides a power request may not depend on power supply,
    // directly or through a modifier chain, and no stat may depend on itself." IPowerConsumer.PowerRequest(dt)
    // never hands the bus a number it invented on the spot -- each implementation evaluates a fixed set of
    // PerformanceStat fields on its own BehaviorData. Those fields are a compile-time fact about the C# type, not
    // something authored per catalog instance, so they are named here once -- the same (type, field) address
    // ResolveStatField already uses for StatReference -- rather than adding a second reflection idiom or a
    // per-instance flag. Naming it here (not a new interface member on IPowerConsumer) means the check needs no
    // Behavior instance, no EquippedItem and no Entity: TryGetPowerRequestBehaviorName below can run over the
    // catalog's own Data objects with nothing else in hand.
    //
    // F6 (docs/stats-and-power-cut.md, Soul pass 2026-09-19) named every field a PowerRequest implementation
    // actually reads, not just each consumer's top-level request field: Radiator.PowerRequest also reads
    // PumpedHeat and WasteHeat, Shield.PowerRequest (via RefreshReserve) also reads RefillDuration and RestoreDuration,
    // InstantWeapon.PowerRequest (via RefreshInputCapacitor) also reads Cooldown and Count, and Sensor.
    // PowerRequest (via RefreshInputCapacitor) also reads PingCooldown. Audited directly against each
    // PowerRequest method's own body (and RefreshReserve/RefreshInputCapacitor, which PowerRequest calls into)
    // rather than guessed from the behaviour's public surface; still the complete census a modifier chain must
    // be checked against (see TryGetPowerRequestBehaviorName and StatModifier.ValidateNoPowerSupplyChain below).
    //
    // Nominal-request ruling (docs/stats-and-power-cut.md, operator ruling 2026-09-19, superseding F6): F6 also
    // added a static check here -- ValidateNoPowerSupplyOnRequest, refusing any of these fields whose own Terms
    // named PowerSupply outright -- on the premise that PowerRequest reads these stats the same way Execute
    // does. It does not any more: every PowerRequest/RefreshReserve/RefreshInputCapacitor implementation now
    // calls EquippedItem.EvaluateNominalPower (Entity.cs) for a field named here, which pins that stat's own
    // PowerSupplyFactor to 1 regardless of what Terms it declares -- so a direct PowerSupply term on one of
    // these fields can no longer make the request depend on its own answer, and that static check was deleted
    // rather than left enforcing an invariant nominal evaluation had already made false (it would otherwise
    // still refuse the six shipped records this ruling exists to make legal again). The census below still has
    // exactly one live reader: TryGetPowerRequestBehaviorName, for the modifier-chain half of the rule
    // (StatModifier.ValidateNoPowerSupplyChain, StatModifier.cs) -- EvaluateNominalPower forwards
    // ScaleModifier/ConstantModifier unchanged (real, not nominal), so a modifier chain that reaches a
    // power-tainted magnitude stat still corrupts a nominal read too, and that is what remains forbidden.
    public static readonly (Type Type, string Field)[] PowerRequestFields =
    {
        (typeof(EnergyDrawData), nameof(EnergyDrawData.EnergyDraw)),
        (typeof(ThrusterData), nameof(ThrusterData.EnergyUsage)),
        (typeof(ConstantWeaponData), nameof(WeaponData.Energy)),
        (typeof(InstantWeaponData), nameof(WeaponData.Energy)),
        (typeof(InstantWeaponData), nameof(InstantWeaponData.Cooldown)),
        (typeof(InstantWeaponData), nameof(InstantWeaponData.Count)),
        (typeof(SensorData), nameof(SensorData.PingEnergy)),
        (typeof(SensorData), nameof(SensorData.PingCooldown)),
        (typeof(ShieldData), nameof(ShieldData.Capacity)),
        (typeof(ShieldData), nameof(ShieldData.RefillDuration)),
        (typeof(ShieldData), nameof(ShieldData.RestoreDuration)),
        (typeof(RadiatorData), nameof(RadiatorData.EnergyUsage)),
        (typeof(RadiatorData), nameof(RadiatorData.PumpedHeat)),
        (typeof(RadiatorData), nameof(RadiatorData.WasteHeat)),
    };

    // Whether `stat` is the request stat of some IPowerConsumer behaviour on `data` -- used by StatModifier's
    // equip-time chain check to tell "an ordinary modifier target" from "a modifier target that would corrupt a
    // power request." Returns the owning behaviour's type name for the error message.
    public static bool TryGetPowerRequestBehaviorName(EquippableItemData data, PerformanceStat stat, out string behaviorName)
    {
        foreach (var behavior in data.Behaviors)
        foreach (var (type, field) in PowerRequestFields)
        {
            if (!type.IsInstanceOfType(behavior)) continue;
            if (ReferenceEquals(type.GetField(field)?.GetValue(behavior), stat))
            {
                behaviorName = type.Name;
                return true;
            }
        }
        behaviorName = null;
        return false;
    }
}

[CultDocument("aetheria.personalityattribute", "1"), Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class PersonalityAttribute
{
    [Inspectable, CultName, JsonProperty("name"), Key(1)]
    public string Name;
    
    [Inspectable, JsonProperty("low"), Key(2)]
    public string LowName;
    
    [Inspectable, JsonProperty("high"), Key(3)]
    public string HighName;
    
}