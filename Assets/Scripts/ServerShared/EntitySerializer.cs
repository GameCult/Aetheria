using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using CultMath;

public static class EntitySerializer
{
    private sealed class CultRecordKeyFormatter : MessagePack.Formatters.IMessagePackFormatter<CultRecordKey>
    {
        public void Serialize(ref MessagePackWriter writer, CultRecordKey value, MessagePackSerializerOptions options) =>
            writer.Write(value.Value ?? "");

        public CultRecordKey Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
        {
            if (reader.TryReadNil()) return default;
            var key = reader.ReadString();
            return string.IsNullOrEmpty(key) ? default : new CultRecordKey(key);
        }
    }

    private static readonly MessagePackSerializerOptions Wire = CreateWireOptions();

    private static MessagePackSerializerOptions CreateWireOptions()
    {
        var baseOptions = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
        var resolver = MessagePack.Resolvers.CompositeResolver.Create(
            new MessagePack.Formatters.IMessagePackFormatter[] { new CultRecordKeyFormatter() },
            new[] { baseOptions.Resolver });
        return baseOptions.WithResolver(resolver);
    }

    // A value as the bytes a save would hold, read back: nothing of the copy is the original's. Pack alone shares the live
    // stack objects (a live stack's Quantity is seen through a pack), so a sighting or a save takes this copy instead.
    public static T Copy<T>(T value) => MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(value, Wire), Wire);

    public static EntityPack Pack(Entity entity)
    {
        EntityPack pack;
        if (entity is OrbitalEntity orbital)
            pack = new OrbitalEntityPack
            {
                Orbit = new CultRecordRef<OrbitData>(orbital.OrbitData),
                SecurityLevel = orbital.SecurityLevel,
                SecurityRadius = orbital.SecurityRadius,
                Kind = orbital.Kind
            };
        else if (entity is Ship ship)
            pack = new ShipPack
            {
                Position = ship.Position,
                Direction = ship.Direction,
                IsPlayerShip = ship.IsPlayerShip
            };
        else throw new ArgumentException("Attempted to pack an instance of abstract class Entity!");

        pack.Settings = entity.Settings;
        pack.Boss = entity.IsBoss;
        pack.Haul = entity.Haul;
        pack.HaulSeen = entity.HaulSeen?.Copy();
        pack.SupplyChainIntel = entity.SupplyChainIntel?.Copy();

        pack.Hull = entity.Hull;
        pack.Name = entity.Name;
        pack.Faction = entity.Faction == null ? default : entity.ItemManager.ItemData.RefOf(entity.Faction);
        var packedEquipmentOrder = new List<EquippedItem>(entity.Equipment.Count);
        foreach (var e in entity.Equipment)
            if (e.PartIndex == 0) packedEquipmentOrder.Add(e);
        pack.Equipment = packedEquipmentOrder.Select(e => (e.Position, e.EquippableItem)).ToArray();
        pack.CargoBays = entity.CargoBays.Select(e => (e.Position, e.EquippableItem)).ToArray();
        pack.DockingBays = entity.DockingBays.Select(e => (e.Position, e.EquippableItem)).ToArray();
        if (entity.Parts != null && entity.CargoBays.Any(b => b.PartIndex > 0))
            pack.CargoBayParts = entity.CargoBays.Select(b => b.PartIndex > 0 && b.PartIndex < entity.Parts.Length ? entity.Parts[b.PartIndex].Id : null).ToArray();
        if (entity.Parts != null && entity.DockingBays.Any(b => b.PartIndex > 0))
            pack.DockingBayParts = entity.DockingBays.Select(b => b.PartIndex > 0 && b.PartIndex < entity.Parts.Length ? entity.Parts[b.PartIndex].Id : null).ToArray();
        pack.DockingBayAssignments = entity.DockingBays.Select(x => entity.Children.IndexOf(x.DockedShip)).ToArray();
        pack.CargoContents = entity.CargoBays.Select(b => b.Cargo.Select(i => (i.Value, i.Key)).ToArray()).ToArray();
        pack.DockingBayContents = entity.DockingBays.Select(b => b.Cargo.Select(i => (i.Value, i.Key)).ToArray()).ToArray();
        pack.Armor = entity.Armor;
        if (entity.Parts != null && entity.Parts.Length > 0 && entity.Parts[0].IsTwoSided)
            pack.CoreInnerArmor = entity.Parts[0].InnerArmor;
        pack.Temperature = entity.Temperature;
        pack.Conductivity = entity.HullConductivity;
        if (entity.JointPoses != null && entity.JointPoses.Count > 0)
        {
            pack.JointPoses = new Dictionary<string, float[]>(entity.JointPoses.Count, StringComparer.Ordinal);
            foreach (var kvp in entity.JointPoses)
                pack.JointPoses[kvp.Key] = kvp.Value != null ? (float[])kvp.Value.Clone() : Array.Empty<float>();
        }
        if (entity.Parts != null && entity.Parts.Length > 1)
        {
            pack.PartStates = new List<HullPartPack>(entity.Parts.Length - 1);
            for (var p = 1; p < entity.Parts.Length; p++)
            {
                var part = entity.Parts[p];
                var partEquip = entity.Equipment.Where(e => e.PartIndex == p).ToList();
                packedEquipmentOrder.AddRange(partEquip);
                pack.PartStates.Add(new HullPartPack
                {
                    Id = part.Id,
                    Armor = part.Armor,
                    InnerArmor = part.IsTwoSided ? part.InnerArmor : null,
                    Temperature = part.Temperature,
                    Conductivity = part.HullConductivity,
                    Equipment = partEquip.Select(e => (e.Position, e.EquippableItem)).ToArray()
                });
            }
        }
        pack.Children = entity.Children.Select(Pack).ToArray();
        pack.WeaponGroups = entity.WeaponGroups
            .Select(wg => wg.items.Select(item => packedEquipmentOrder.IndexOf(item)).Where(idx => idx >= 0).ToArray())
            .ToArray();
        return pack;
    }

    // A saved stack goes back where it was. The bay refuses what cannot sit in it, and the refusal is logged, never
    // silent: a stack below one unit (the typed -5 purchase of old saves) is dropped. A stack above its design's MaxStack
    // (an ordinary purchase before the bay capped stacks, or a catalog MaxStack since lowered) is a legitimate save: its
    // first MaxStack units go back where it was and the rest is returned to be placed by SpillOversize once every stack
    // has its own cell, so a spill cannot take a cell a later stack was saved in.
    private static void RestoreStack(ItemManager itemManager, EquippedCargoBay bay, int2 position, ItemInstance item,
        List<(EquippedCargoBay home, ItemInstance rest)> spill)
    {
        if (item is ICommodityStack stack && stack.Quantity > itemManager.MaxStack(item) && itemManager.MaxStack(item) >= 1)
        {
            var maxStack = itemManager.MaxStack(item);
            var first = stack.Split(maxStack);
            var rest = stack.Split(stack.Quantity - maxStack);
            if (!bay.TryStore(first, position)) ((ICommodityStack) rest).Quantity += maxStack;
            spill.Add((bay, rest));
            return;
        }
        if (bay.TryStore(item, position)) return;
        var quantity = item is ICommodityStack c ? $" x{c.Quantity}" : "";
        itemManager.Log($"Dropped a saved item the bay refused at {position}: {itemManager.GetData(item).Name}{quantity}");
    }

    // Places the units an oversize saved stack left over, in stacks of at most MaxStack: the stack's own bay first, then
    // the entity's other bays. Only the units that fit nowhere are dropped, logged with their design and quantity.
    private static void SpillOversize(ItemManager itemManager, IReadOnlyList<EquippedCargoBay> bays,
        List<(EquippedCargoBay home, ItemInstance rest)> spill)
    {
        foreach (var (home, rest) in spill)
        {
            var maxStack = itemManager.MaxStack(rest);
            var remaining = ((ICommodityStack) rest).Quantity;
            while (remaining > 0)
            {
                var chunk = ((ICommodityStack) rest).Split(Math.Min(remaining, maxStack));
                var chunkStack = (ICommodityStack) chunk;
                var placed = home.TryStore(chunk) || bays.Where(b => b != home).Any(b => b.TryStore(chunk));
                // A refused store may still have topped up a stack; what is left in the chunk found no room.
                remaining -= Math.Min(remaining, maxStack) - (placed ? 0 : chunkStack.Quantity);
                if (placed) continue;
                itemManager.Log($"Dropped saved units no bay has room for: {itemManager.GetData(rest).Name} x{remaining}");
                break;
            }
        }
    }

    public static Entity Unpack(ItemManager itemManager, Zone zone, EntityPack pack)
    {
        return pack switch
        {
            ShipPack shipPack => Unpack(itemManager, zone, shipPack),
            OrbitalEntityPack orbitalEntityPack => Unpack(itemManager, zone, orbitalEntityPack),
            _ => null
        };
    }


    private static Ship Unpack(ItemManager itemManager, Zone zone, ShipPack pack)
    {

        var entity = new Ship(itemManager, zone, pack.Hull, pack.Settings);
        Restore(itemManager, zone, pack, entity);
        entity.Position = pack.Position;
        entity.Direction = pack.Direction;
        entity.IsPlayerShip = pack.IsPlayerShip;
        return entity;
    }

    private static OrbitalEntity Unpack(ItemManager itemManager, Zone zone, OrbitalEntityPack pack)
    {
        var entity = new OrbitalEntity(itemManager, zone, pack.Hull, pack.Orbit.Key, pack.Settings);
        Restore(itemManager, zone, pack, entity);
        entity.SecurityLevel = pack.SecurityLevel;
        entity.SecurityRadius = pack.SecurityRadius;
        entity.Kind = pack.Kind;
        if (pack.Story >= 0) entity.Story = zone.GalaxyZone.Locations[pack.Story];
        return entity;
    }

    private static void Restore(ItemManager itemManager, Zone zone, EntityPack pack, Entity entity)
    {
        entity.Name = pack.Name;
        entity.IsBoss = pack.Boss;
        entity.Haul = pack.Haul;
        entity.HaulSeen = pack.HaulSeen?.Copy();
        entity.SupplyChainIntel = pack.SupplyChainIntel?.Copy();
        entity.Faction = itemManager.ItemData.Get(pack.Faction);
        entity.Children = pack.Children.Select(c =>
        {
            var child = Unpack(itemManager, zone, c);
            child.Parent = entity;
            return child;
        }).ToList();
        var restoredEquipment = new List<EquippedItem>(pack.Equipment.Length);
        foreach (var (position, item) in pack.Equipment)
        {
            var countBefore = entity.Equipment.Count;
            restoredEquipment.Add(entity.TryEquip(item, position) && entity.Equipment.Count > countBefore
                ? entity.Equipment[entity.Equipment.Count - 1]
                : null);
        }
        if (pack.PartStates != null && entity.Parts != null)
        {
            foreach (var partPack in pack.PartStates)
            {
                if (partPack?.Equipment == null || partPack.Equipment.Length == 0) continue;
                var partIndex = -1;
                if (!string.IsNullOrEmpty(partPack.Id))
                {
                    for (var p = 1; p < entity.Parts.Length; p++)
                        if (string.Equals(entity.Parts[p].Id, partPack.Id, StringComparison.Ordinal)) { partIndex = p; break; }
                }
                if (partIndex < 0)
                {
                    for (var i = 0; i < partPack.Equipment.Length; i++) restoredEquipment.Add(null);
                    continue;
                }
                foreach (var (position, item) in partPack.Equipment)
                {
                    var countBefore = entity.Equipment.Count;
                    restoredEquipment.Add(entity.TryEquip(item, partIndex, position) && entity.Equipment.Count > countBefore
                        ? entity.Equipment[entity.Equipment.Count - 1]
                        : null);
                }
            }
        }
        int ResolvePartIndex(string partId)
        {
            if (string.IsNullOrEmpty(partId) || entity.Parts == null) return 0;
            for (var p = 1; p < entity.Parts.Length; p++)
                if (string.Equals(entity.Parts[p].Id, partId, StringComparison.Ordinal)) return p;
            return -1;
        }

        for (var i = 0; i < pack.CargoBays.Length; i++)
        {
            var (position, item) = pack.CargoBays[i];
            var partId = pack.CargoBayParts != null && i < pack.CargoBayParts.Length ? pack.CargoBayParts[i] : null;
            var partIndex = ResolvePartIndex(partId);
            if (partIndex >= 0) entity.TryEquip(item, partIndex, position);
        }
        for (var i = 0; i < pack.DockingBays.Length; i++)
        {
            var (position, item) = pack.DockingBays[i];
            var partId = pack.DockingBayParts != null && i < pack.DockingBayParts.Length ? pack.DockingBayParts[i] : null;
            var partIndex = ResolvePartIndex(partId);
            if (partIndex >= 0) entity.TryEquip(item, partIndex, position);
        }

        for (var i = 0; i < pack.DockingBayAssignments.Length; i++)
        {
            if (pack.DockingBayAssignments[i] != -1)
                entity.DockingBays[i].DockedShip = entity.Children[pack.DockingBayAssignments[i]] as Ship;
        }

        var spill = new List<(EquippedCargoBay home, ItemInstance rest)>();
        for (var bayIndex = 0; bayIndex < pack.CargoContents.Length; bayIndex++)
            if(entity.CargoBays.Count >= bayIndex + 1)
                foreach (var (position, item) in pack.CargoContents[bayIndex])
                    RestoreStack(itemManager, entity.CargoBays[bayIndex], position, item, spill);

        for (var bayIndex = 0; bayIndex < pack.DockingBayContents.Length; bayIndex++)
            if(entity.DockingBays.Count >= bayIndex + 1)
                foreach (var (position, item) in pack.DockingBayContents[bayIndex])
                    RestoreStack(itemManager, entity.DockingBays[bayIndex], position, item, spill);

        var bays = entity.CargoBays.Cast<EquippedCargoBay>().Concat(entity.DockingBays).ToList();
        SpillOversize(itemManager, bays, spill);
        // Fragments saved before the bay merged them, and the parts a spill placed, fold into the stacks that take them.
        foreach (var bay in bays) bay.Consolidate();

        entity.Temperature = pack.Temperature;

        entity.Armor = pack.Armor;
        if (entity.Parts != null && entity.Parts.Length > 0 && entity.Parts[0].IsTwoSided &&
            pack.CoreInnerArmor != null &&
            pack.CoreInnerArmor.GetLength(0) == entity.Parts[0].Shape.Width &&
            pack.CoreInnerArmor.GetLength(1) == entity.Parts[0].Shape.Height)
            entity.Parts[0].InnerArmor = pack.CoreInnerArmor;

        var hullData = itemManager.GetData(entity.Hull);

        foreach(var v in hullData.Shape.Coordinates)
            entity.HullConductivity[v.x,v.y] = pack.Conductivity[v.x,v.y];

        if (pack.JointPoses != null)
        {
            foreach (var kvp in pack.JointPoses)
                entity.SetJointPose(kvp.Key, kvp.Value);
        }

        if (pack.PartStates != null && entity.Parts != null)
        {
            foreach (var partPack in pack.PartStates)
            {
                if (partPack == null || string.IsNullOrEmpty(partPack.Id)) continue;
                HullPartState part = null;
                for (var p = 1; p < entity.Parts.Length; p++)
                    if (string.Equals(entity.Parts[p].Id, partPack.Id, StringComparison.Ordinal)) { part = entity.Parts[p]; break; }
                if (part == null) continue;
                if (partPack.Temperature != null &&
                    partPack.Temperature.GetLength(0) == part.Shape.Width &&
                    partPack.Temperature.GetLength(1) == part.Shape.Height)
                    part.Temperature = partPack.Temperature;
                if (partPack.Armor != null &&
                    partPack.Armor.GetLength(0) == part.Shape.Width &&
                    partPack.Armor.GetLength(1) == part.Shape.Height)
                    part.Armor = partPack.Armor;
                if (part.IsTwoSided && partPack.InnerArmor != null &&
                    partPack.InnerArmor.GetLength(0) == part.Shape.Width &&
                    partPack.InnerArmor.GetLength(1) == part.Shape.Height)
                    part.InnerArmor = partPack.InnerArmor;
                if (partPack.Conductivity != null &&
                    partPack.Conductivity.GetLength(0) == part.Shape.Width &&
                    partPack.Conductivity.GetLength(1) == part.Shape.Height)
                {
                    foreach (var v in part.Shape.Coordinates)
                        part.HullConductivity[v.x, v.y] = partPack.Conductivity[v.x, v.y];
                }
            }
        }

        entity.WeaponGroups = pack.WeaponGroups.Select(itemIndices =>
        {
            var items = itemIndices
                .Where(i => i >= 0 && i < restoredEquipment.Count && restoredEquipment[i] != null)
                .Select(i => restoredEquipment[i])
                .ToList();
            return (items.Select(i => i.GetBehavior<Weapon>()).Where(w => w != null).ToList(), items);
        }).ToArray();
    }

    // Every item instance an entity pack carries, recursively through its children: hull, equipment, cargo and
    // docking bay units, and their stored contents. The provenance ledger's GC root walk.
    public static IEnumerable<ItemInstance> Items(EntityPack pack)
    {
        if (pack == null) throw new InvalidOperationException("This run's save is malformed: an entity is null. Start a new game.");
        yield return pack.Hull;
        foreach (var (_, item) in pack.Equipment) yield return item;
        if (pack.PartStates != null)
            foreach (var partPack in pack.PartStates)
                if (partPack?.Equipment != null)
                    foreach (var (_, item) in partPack.Equipment) yield return item;
        foreach (var (_, item) in pack.CargoBays) yield return item;
        foreach (var (_, item) in pack.DockingBays) yield return item;
        foreach (var bay in pack.CargoContents)
            foreach (var (_, item) in bay) yield return item;
        foreach (var bay in pack.DockingBayContents)
            foreach (var (_, item) in bay) yield return item;
        foreach (var child in pack.Children)
            foreach (var item in Items(child)) yield return item;
    }
}

[MessagePackObject]
public class HullPartPack
{
    [Key(0)] public string Id;
    [Key(1)] public float[,] Armor;
    [Key(2)] public float[,] Temperature;
    [Key(3)] public bool2[,] Conductivity;
    [Key(4)] public (int2 position, EquippableItem item)[] Equipment;
    [Key(5)] [CultElementId(nameof(Id))] public string ElementId = "";
    [Key(6)] public float[,] InnerArmor;
}

[MessagePackObject]
public class ShipPack : EntityPack
{
    [Key(17)] public float3 Position;
    [Key(18)] public float2 Direction;
    [Key(19)] public bool IsPlayerShip;
}

[MessagePackObject]
public class OrbitalEntityPack : EntityPack
{
    [Key(17)] public CultRecordRef<OrbitData> Orbit;
    [Key(18)] public int Story = -1;
    [Key(19)] public SecurityLevel SecurityLevel;
    [Key(20)] public float SecurityRadius;
    [Key(22)] public CultRecordRef<StationKindData> Kind;
}

[MessagePackObject,
 Union(0, typeof(OrbitalEntityPack)),
 Union(1, typeof(ShipPack))]
public abstract class EntityPack
{
    [Key(0)] public string Name;
    [Key(1)] public EquippableItem Hull;
    [Key(2)] public (int2 position, EquippableItem item)[] Equipment;
    [Key(3)] public (int2 position, EquippableItem item)[] CargoBays;
    [Key(4)] public (int2 position, EquippableItem item)[] DockingBays;
    // Key(5) retired 2026-09-17; a deleted field used it. Do not reuse.
    [Key(6)] public float[,] Temperature;
    [Key(7)] public float[,] Armor;
    [Key(8)] public bool2[,] Conductivity;
    [Key(10)] public int[] DockingBayAssignments;
    [Key(11)] public (int2 position, ItemInstance item)[][] CargoContents;
    [Key(12)] public (int2 position, ItemInstance item)[][] DockingBayContents;
    [Key(13)] public EntityPack[] Children;
    [Key(14)] public EntitySettings Settings;
    [Key(15)] public CultRecordRef<Faction> Faction;
    [Key(16)] public int[][] WeaponGroups;
    // Keys 17-20 belong to the subclasses; the base's next free key is 32 (Haul seen is 25, Id is 23, Haul is 24, Boss is 21, the orbital pack's Kind is 22).
    [Key(21)] public bool Boss;
    [Key(24)] public CultRecordRef<HaulOrderData> Haul;
    [Key(25)] public HaulSeen HaulSeen;
    [Key(26)] public Dictionary<string, float[]> JointPoses;
    [Key(27)] public List<HullPartPack> PartStates;
    [Key(28)] public string[] CargoBayParts;
    [Key(29)] public string[] DockingBayParts;
    [Key(30)] public float[,] CoreInnerArmor;
    [Key(31)] public SupplyChainIntel SupplyChainIntel;

    private int _price;

    public int Price(ItemManager itemManager)
    {
        if (_price != 0) return _price;

        var hullData = itemManager.GetData(Hull);
        _price = hullData.Price;

        for (var i = 0; i < Equipment.Length; i++)
        {
            var itemData = itemManager.GetData(Equipment[i].item);
            // Entity.Equipment[0] is EquippedHull, already priced via Hull above.
            if (i == 0 && itemData is HullData) continue;
            _price += itemData.Price;
        }
        if (PartStates != null)
        {
            foreach (var partPack in PartStates)
            {
                if (partPack?.Equipment == null) continue;
                foreach (var (_, item) in partPack.Equipment)
                {
                    var itemData = itemManager.GetData(item);
                    _price += itemData.Price;
                }
            }
        }
        foreach (var (_, item) in CargoBays)
        {
            var itemData = itemManager.GetData(item);
            _price += itemData.Price;
        }
        foreach (var (_, item) in DockingBays)
        {
            var itemData = itemManager.GetData(item);
            _price += itemData.Price;
        }

        foreach (var t in CargoContents)
        {
            foreach (var (_, item) in t)
            {
                var itemData = itemManager.GetData(item);
                _price += item is ICommodityStack s ? itemData.Price * s.Quantity : itemData.Price;
            }
        }

        foreach (var t in DockingBayContents)
        {
            foreach (var (_, item) in t)
            {
                var itemData = itemManager.GetData(item);
                _price += item is ICommodityStack s ? itemData.Price * s.Quantity : itemData.Price;
            }
        }

        return _price;
    }

    // Element identity: minted by the cache on write; "" means unset.
    [Key(23)] [CultElementId] public string Id = "";
}
