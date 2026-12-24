using System;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;
using static CultMath.math;

// Workshop gear a station carries to disassemble, retrofit, or reassemble items on docked ships: a GearData of HardpointType
// Facility whose Behaviors hold one of these. Installed gear, never a consumable's effect.
[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class WorkshopData : BehaviorData
{
    [Inspectable, JsonProperty("maxQuality"), Key(1)]
    public float MaxQuality = 1f;

    public override Behavior CreateInstance(EquippedItem item) => new Workshop(this, item);

    public override Behavior CreateInstance(ConsumableItemEffect item) =>
        throw new InvalidOperationException($"{item.Data.Name} cannot carry a workshop: a workshop is installed gear, never a consumable effect.");
}

public class Workshop : Behavior
{
    public Workshop(WorkshopData data, EquippedItem item) : base(data, item) { }

    public float AssemblyQuality => clamp(Math.Min(Item.Lot.EffectiveQuality(), ((WorkshopData) Data).MaxQuality), 0.01f, 1f);
}
