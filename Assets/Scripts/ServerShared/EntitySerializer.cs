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
        if (item == null)
        {
            itemManager.Log($"Dropped null saved item at {position}.");
            return;
        }
        if (item is ICommodityStack stack && stack.Quantity > itemManager.MaxStack(item) && itemManager.MaxStack(item) >= 1)
        {
            var maxStack = itemManager.MaxStack(item);
            var first = stack.Split(maxStack);
            var rest = stack.Split(stack.Quantity - maxStack);
            // A refused TryStore(first, position) may still have partially merged into an existing stack and
            // decremented first.Quantity; only add what actually remained unplaced.
            if (!bay.TryStore(first, position)) ((ICommodityStack) rest).Quantity += ((ICommodityStack) first).Quantity;
            spill.Add((bay, rest));
            return;
        }
        if (bay.TryStore(item, position)) return;
        var name = itemManager.GetData(item)?.Name ?? item.Data.Key.Value ?? "unknown";
        var quantity = item is ICommodityStack c ? $" x{c.Quantity}" : "";
        itemManager.Log($"Dropped a saved item the bay refused at {position}: {name}{quantity}");
    }

    // Places the units an oversize saved stack left over, in stacks of at most MaxStack: the stack's own bay first, then
    // the entity's other bays. Only the units that fit nowhere are dropped, logged with their design and quantity.
    private static void SpillOversize(ItemManager itemManager, IReadOnlyList<EquippedCargoBay> bays,
        List<(EquippedCargoBay home, ItemInstance rest)> spill)
    {
        foreach (var (home, rest) in spill)
        {
            var maxStack = Math.Max(1, itemManager.MaxStack(rest));
            var ordered = new List<EquippedCargoBay>(bays.Count);
            if (home != null) ordered.Add(home);
            for (var i = 0; i < bays.Count; i++)
                if (bays[i] != null && !ReferenceEquals(bays[i], home)) ordered.Add(bays[i]);
            var remaining = SpillCommodityIntoBays(ordered, (ICommodityStack) rest, maxStack);
            if (remaining > 0)
            {
                var name = itemManager.GetData(rest)?.Name ?? rest.Data.Key.Value ?? "unknown";
                itemManager.Log($"Dropped saved units no bay has room for: {name} x{remaining}");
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
        entity.Position = pack.Position;
        entity.Direction = pack.Direction;
        entity.IsPlayerShip = pack.IsPlayerShip;
        Restore(itemManager, zone, pack, entity);
        return entity;
    }

    private static OrbitalEntity Unpack(ItemManager itemManager, Zone zone, OrbitalEntityPack pack)
    {
        var entity = new OrbitalEntity(itemManager, zone, pack.Hull, pack.Orbit.Key, pack.Settings);
        if (zone != null && pack.Orbit.Key.IsSet() && zone.Orbits.ContainsKey(pack.Orbit.Key))
        {
            var xz = zone.GetOrbitPosition(pack.Orbit.Key);
            entity.Position = new float3(xz.x, entity.RideHeight(xz), xz.y);
        }
        entity.SecurityLevel = pack.SecurityLevel;
        entity.SecurityRadius = pack.SecurityRadius;
        entity.Kind = pack.Kind;
        if (pack.Story >= 0) entity.Story = zone.GalaxyZone.Locations[pack.Story];
        Restore(itemManager, zone, pack, entity);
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
        var packChildren = pack.Children ?? Array.Empty<EntityPack>();
        var restoredChildren = new Entity[packChildren.Length];
        entity.Children = new List<Entity>(packChildren.Length);
        for (var i = 0; i < packChildren.Length; i++)
        {
            var child = Unpack(itemManager, zone, packChildren[i]);
            restoredChildren[i] = child;
            if (child != null)
            {
                // Attach via SetParent so host Entity.Mass includes restored children and RemoveParent()
                // during undock or ejection never corrupts host mass below hull+equipment mass.
                child.SetParent(entity);
                // Bubble any unassignable ships from a nested docked carrier up to the enclosing host so they
                // are surfaced to callers or admitted when the root host enters the zone.
                foreach (var nested in child.DrainUnassignedDockedShips())
                    entity.RecordUnassignedDockedShip(nested);
            }
        }
        var packEquipment = pack.Equipment ?? Array.Empty<(int2 position, EquippableItem item)>();
        var restoredEquipment = new List<EquippedItem>(packEquipment.Length);
        foreach (var (position, item) in packEquipment)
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

        var packCargoBays = pack.CargoBays ?? Array.Empty<(int2 position, EquippableItem item)>();
        var restoredCargoBays = new EquippedCargoBay[packCargoBays.Length];
        for (var i = 0; i < packCargoBays.Length; i++)
        {
            var (position, item) = packCargoBays[i];
            var partId = pack.CargoBayParts != null && i < pack.CargoBayParts.Length ? pack.CargoBayParts[i] : null;
            var partIndex = ResolvePartIndex(partId);
            var countBefore = entity.CargoBays.Count;
            if (item != null && partIndex >= 0 && entity.TryEquip(item, partIndex, position) && entity.CargoBays.Count > countBefore)
                restoredCargoBays[i] = entity.CargoBays[entity.CargoBays.Count - 1];
            else
                itemManager.Log($"Failed to equip saved cargo bay {i} ({(item != null ? itemManager.GetData(item)?.Name ?? item.Data.Key.Value : "null")}) at {position} (part '{partId ?? "core"}').");
        }

        var packDockingBays = pack.DockingBays ?? Array.Empty<(int2 position, EquippableItem item)>();
        var restoredDockingBays = new EquippedDockingBay[packDockingBays.Length];
        for (var i = 0; i < packDockingBays.Length; i++)
        {
            var (position, item) = packDockingBays[i];
            var partId = pack.DockingBayParts != null && i < pack.DockingBayParts.Length ? pack.DockingBayParts[i] : null;
            var partIndex = ResolvePartIndex(partId);
            var countBefore = entity.DockingBays.Count;
            if (item != null && partIndex >= 0 && entity.TryEquip(item, partIndex, position) && entity.DockingBays.Count > countBefore)
                restoredDockingBays[i] = entity.DockingBays[entity.DockingBays.Count - 1];
            else
                itemManager.Log($"Failed to equip saved docking bay {i} ({(item != null ? itemManager.GetData(item)?.Name ?? item.Data.Key.Value : "null")}) at {position} (part '{partId ?? "core"}').");
        }

        // Preserve original pack.Children and bay-ordinal indices in pass 1 so a failed child or failed bay
        // cannot shift, duplicate, or steal another bay's docked ship.
        var packAssignments = pack.DockingBayAssignments ?? Array.Empty<int>();
        var assignedShips = new HashSet<Ship>();
        var orphanedDockedShips = new List<(int bayIndex, Ship ship)>();
        for (var i = 0; i < packAssignments.Length; i++)
        {
            var childIndex = packAssignments[i];
            if (childIndex == -1) continue;
            if (childIndex < 0 || childIndex >= restoredChildren.Length)
            {
                itemManager.Log($"Saved docking bay {i} references out-of-range child index {childIndex} (children: {restoredChildren.Length}).");
                continue;
            }
            var ship = restoredChildren[childIndex] as Ship;
            if (ship == null)
            {
                itemManager.Log($"Saved docking bay {i} references child index {childIndex} which could not be restored as a ship.");
                continue;
            }
            if (!assignedShips.Add(ship))
            {
                itemManager.Log($"Saved docking bay {i} references duplicate child index {childIndex} ('{ship.Name}'); ignoring duplicate assignment.");
                continue;
            }
            if (i < restoredDockingBays.Length && restoredDockingBays[i] != null)
                restoredDockingBays[i].DockedShip = ship;
            else
                orphanedDockedShips.Add((i, ship));
        }
        // Any restored child ship not claimed by DockingBayAssignments must not remain stranded in entity.Children.
        foreach (var child in entity.Children.ToArray())
        {
            if (child is Ship unreferenced && assignedShips.Add(unreferenced))
                orphanedDockedShips.Add((-1, unreferenced));
        }
        foreach (var (bayIndex, ship) in orphanedDockedShips)
        {
            var fallback = entity.DockingBays.FirstOrDefault(b => b.DockedShip == null);
            if (fallback != null)
            {
                fallback.DockedShip = ship;
                itemManager.Log($"Saved docking bay {bayIndex} could not be restored; reassigned docked ship '{ship.Name}' to '{fallback.Name}'.");
            }
            else
            {
                // Detach cleanly (keeping host Entity.Mass balanced) and surface on entity.UnassignedDockedShips
                // without prematurely mutating Zone during Unpack; Zone.Admit drains and releases them at the
                // host's final world position (including loot/grandchildren if destroyed), and zone == null
                // callers retain full references without silent deletion.
                ship.RemoveParent();
                ship.Zone = zone;
                entity.RecordUnassignedDockedShip(ship);
                itemManager.Log($"Saved docking bay {bayIndex} could not be restored and no free docking bay is available for docked ship '{ship.Name}'; detached for ejection.");
            }
        }

        var spill = new List<(EquippedCargoBay home, ItemInstance rest)>();
        var orphanedItems = new List<(string source, int bayIndex, ItemInstance item)>();
        var packCargoContents = pack.CargoContents ?? Array.Empty<(int2 position, ItemInstance item)[]>();
        for (var bayIndex = 0; bayIndex < packCargoContents.Length; bayIndex++)
        {
            var entries = packCargoContents[bayIndex];
            if (entries == null) continue;
            var targetBay = bayIndex < restoredCargoBays.Length ? restoredCargoBays[bayIndex] : null;
            if (targetBay != null)
                foreach (var (position, item) in entries)
                    RestoreStack(itemManager, targetBay, position, item, spill);
            else
                foreach (var (_, item) in entries)
                    orphanedItems.Add(("cargo bay", bayIndex, item));
        }

        var packDockingContents = pack.DockingBayContents ?? Array.Empty<(int2 position, ItemInstance item)[]>();
        for (var bayIndex = 0; bayIndex < packDockingContents.Length; bayIndex++)
        {
            var entries = packDockingContents[bayIndex];
            if (entries == null) continue;
            var targetBay = bayIndex < restoredDockingBays.Length ? restoredDockingBays[bayIndex] : null;
            if (targetBay != null)
                foreach (var (position, item) in entries)
                    RestoreStack(itemManager, targetBay, position, item, spill);
            else
                foreach (var (_, item) in entries)
                    orphanedItems.Add(("docking bay", bayIndex, item));
        }

        var bays = entity.CargoBays.Cast<EquippedCargoBay>().Concat(entity.DockingBays).ToList();
        // Consolidate saved fragments BEFORE spilling so freed cells are available to oversize and orphaned items.
        foreach (var bay in bays) bay.Consolidate();
        SpillOversize(itemManager, bays, spill);
        SpillOrphaned(itemManager, bays, orphanedItems);
        // Fold any parts a spill placed into stacks that can take them.
        foreach (var bay in bays) bay.Consolidate();

        var hullData = itemManager.GetData(entity.Hull);
        if (pack.Temperature != null &&
            pack.Temperature.GetLength(0) == hullData.Shape.Width &&
            pack.Temperature.GetLength(1) == hullData.Shape.Height)
            entity.Temperature = pack.Temperature;
        else if (pack.Temperature != null && pack.Temperature.Length > 0)
            itemManager.Log($"Saved core Temperature dimensions ({pack.Temperature.GetLength(0)}x{pack.Temperature.GetLength(1)}) do not match hull '{hullData.Name}' ({hullData.Shape.Width}x{hullData.Shape.Height}); keeping default temperature.");

        if (pack.Armor != null &&
            pack.Armor.GetLength(0) == hullData.Shape.Width &&
            pack.Armor.GetLength(1) == hullData.Shape.Height)
            entity.Armor = pack.Armor;
        else if (pack.Armor != null && pack.Armor.Length > 0)
            itemManager.Log($"Saved core Armor dimensions ({pack.Armor.GetLength(0)}x{pack.Armor.GetLength(1)}) do not match hull '{hullData.Name}' ({hullData.Shape.Width}x{hullData.Shape.Height}); keeping default armor.");

        if (entity.Parts != null && entity.Parts.Length > 0 && entity.Parts[0].IsTwoSided &&
            pack.CoreInnerArmor != null &&
            pack.CoreInnerArmor.GetLength(0) == entity.Parts[0].Shape.Width &&
            pack.CoreInnerArmor.GetLength(1) == entity.Parts[0].Shape.Height)
            entity.Parts[0].InnerArmor = pack.CoreInnerArmor;
        else if (entity.Parts != null && entity.Parts.Length > 0 && entity.Parts[0].IsTwoSided &&
            pack.CoreInnerArmor != null && pack.CoreInnerArmor.Length > 0)
            itemManager.Log($"Saved core InnerArmor dimensions ({pack.CoreInnerArmor.GetLength(0)}x{pack.CoreInnerArmor.GetLength(1)}) do not match hull '{hullData.Name}' ({entity.Parts[0].Shape.Width}x{entity.Parts[0].Shape.Height}); keeping default inner armor.");

        if (pack.Conductivity != null &&
            pack.Conductivity.GetLength(0) == hullData.Shape.Width &&
            pack.Conductivity.GetLength(1) == hullData.Shape.Height)
        {
            foreach (var v in hullData.Shape.Coordinates)
                entity.HullConductivity[v.x, v.y] = pack.Conductivity[v.x, v.y];
        }
        else if (pack.Conductivity != null && pack.Conductivity.Length > 0)
        {
            itemManager.Log($"Saved core Conductivity dimensions ({pack.Conductivity.GetLength(0)}x{pack.Conductivity.GetLength(1)}) do not match hull '{hullData.Name}' ({hullData.Shape.Width}x{hullData.Shape.Height}); keeping default conductivity.");
        }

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
                else if (partPack.Temperature != null && partPack.Temperature.Length > 0)
                    itemManager.Log($"Saved part '{part.Id}' Temperature dimensions ({partPack.Temperature.GetLength(0)}x{partPack.Temperature.GetLength(1)}) do not match ({part.Shape.Width}x{part.Shape.Height}); keeping default temperature.");
                if (partPack.Armor != null &&
                    partPack.Armor.GetLength(0) == part.Shape.Width &&
                    partPack.Armor.GetLength(1) == part.Shape.Height)
                    part.Armor = partPack.Armor;
                else if (partPack.Armor != null && partPack.Armor.Length > 0)
                    itemManager.Log($"Saved part '{part.Id}' Armor dimensions ({partPack.Armor.GetLength(0)}x{partPack.Armor.GetLength(1)}) do not match ({part.Shape.Width}x{part.Shape.Height}); keeping default armor.");
                if (part.IsTwoSided && partPack.InnerArmor != null &&
                    partPack.InnerArmor.GetLength(0) == part.Shape.Width &&
                    partPack.InnerArmor.GetLength(1) == part.Shape.Height)
                    part.InnerArmor = partPack.InnerArmor;
                else if (part.IsTwoSided && partPack.InnerArmor != null && partPack.InnerArmor.Length > 0)
                    itemManager.Log($"Saved part '{part.Id}' InnerArmor dimensions ({partPack.InnerArmor.GetLength(0)}x{partPack.InnerArmor.GetLength(1)}) do not match ({part.Shape.Width}x{part.Shape.Height}); keeping default inner armor.");
                if (partPack.Conductivity != null &&
                    partPack.Conductivity.GetLength(0) == part.Shape.Width &&
                    partPack.Conductivity.GetLength(1) == part.Shape.Height)
                {
                    foreach (var v in part.Shape.Coordinates)
                        part.HullConductivity[v.x, v.y] = partPack.Conductivity[v.x, v.y];
                }
                else if (partPack.Conductivity != null && partPack.Conductivity.Length > 0)
                {
                    itemManager.Log($"Saved part '{part.Id}' Conductivity dimensions ({partPack.Conductivity.GetLength(0)}x{partPack.Conductivity.GetLength(1)}) do not match ({part.Shape.Width}x{part.Shape.Height}); keeping default conductivity.");
                }
            }
        }

        // Sync ThermalOnline/DurabilityOnline to the restored temperature grids before admission or off-screen ticks
        // so direct Unpack -> AdvanceInstalled sees restored temperatures and Zone.Admit emits no spurious cue edges.
        foreach (var item in entity.Equipment) item.RefreshOnlineState();
        foreach (var bay in entity.CargoBays) bay.RefreshOnlineState();
        foreach (var bay in entity.DockingBays) bay.RefreshOnlineState();

        entity.WeaponGroups = (pack.WeaponGroups ?? Array.Empty<int[]>()).Select(itemIndices =>
        {
            var items = (itemIndices ?? Array.Empty<int>())
                .Where(i => i >= 0 && i < restoredEquipment.Count && restoredEquipment[i] != null)
                .Select(i => restoredEquipment[i])
                .ToList();
            return (items.Select(i => i.GetBehavior<Weapon>()).Where(w => w != null).ToList(), items);
        }).ToArray();
    }

    // Tops up partial existing stacks across `bays` first, then places remaining units into empty cells in
    // MaxStack chunks, returning the number of units that could not fit anywhere.
    private static int SpillCommodityIntoBays(IReadOnlyList<EquippedCargoBay> bays, ICommodityStack stack, int maxStack)
    {
        var remaining = stack.Quantity;
        if (remaining < 1) return 0;

        for (var i = 0; i < bays.Count && remaining > 0; i++)
        {
            var bay = bays[i];
            if (bay == null) continue;
            foreach (var held in bay.Cargo.Keys.ToArray())
            {
                if (remaining <= 0) break;
                if (!stack.StacksWith(held) || !(held is ICommodityStack heldStack)) continue;
                var free = maxStack - heldStack.Quantity;
                if (free <= 0) continue;
                var add = Math.Min(remaining, free);
                var part = stack.Split(add);
                if (bay.TryStore(part, bay.Cargo[held])) remaining -= add;
            }
        }

        while (remaining > 0)
        {
            var chunkSize = Math.Min(remaining, maxStack);
            var chunk = stack.Split(chunkSize);
            if (!bays.Any(b => b != null && b.TryStore(chunk))) break;
            remaining -= chunkSize;
        }

        return remaining;
    }

    // Relocates items from any saved bay that failed to equip into surviving bays after surviving bays have
    // claimed their own cells, logging every spill or drop so saved cargo is never silently lost.
    private static void SpillOrphaned(ItemManager itemManager, IReadOnlyList<EquippedCargoBay> bays,
        List<(string source, int bayIndex, ItemInstance item)> orphaned)
    {
        foreach (var (source, bayIndex, item) in orphaned)
        {
            if (item == null) continue;
            var name = itemManager.GetData(item)?.Name ?? item.Data.Key.Value ?? "unknown";
            if (item is ICommodityStack stack)
            {
                if (stack.Quantity < 1)
                {
                    itemManager.Log($"Dropped invalid saved item from unequipped {source} {bayIndex}: {name} x{stack.Quantity}");
                    continue;
                }
                var maxStack = Math.Max(1, itemManager.MaxStack(item));
                var total = stack.Quantity;
                var remaining = SpillCommodityIntoBays(bays, stack, maxStack);
                var spilled = total - remaining;
                if (spilled > 0)
                    itemManager.Log($"Spilled saved item from unequipped {source} {bayIndex} into surviving bays: {name} x{spilled}");
                if (remaining > 0)
                    itemManager.Log($"Dropped saved units from unequipped {source} {bayIndex} with no room: {name} x{remaining}");
            }
            else if (bays.Any(b => b.TryStore(item)))
            {
                itemManager.Log($"Spilled saved item from unequipped {source} {bayIndex} into surviving bays: {name}");
            }
            else
            {
                itemManager.Log($"Dropped saved item from unequipped {source} {bayIndex} with no room: {name}");
            }
        }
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
