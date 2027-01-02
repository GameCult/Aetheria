using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using static CultMath.math;

public enum WorkshopRefusal
{
    None = 0,
    NotDocked,
    NoWorkshop,
    TargetNotOwned,
    DonorNotOwned,
    PartNotOwned,
    SameItem,
    DestroyedItem,
    UnsupportedTarget,
    RoleNotOnTarget,
    RoleNotOnDonor,
    PartCannotFillRole,
    NoFillerDesign,
    NoCargoRoom,
    NoImprovement,
    InsufficientParts
}

public readonly struct WorkshopResult
{
    public readonly bool Succeeded;
    public readonly WorkshopRefusal Refusal;
    public readonly string Message;
    public readonly int NewLot;
    public readonly float AssemblyQuality;
    public readonly IReadOnlyList<string> ReplacedRoles;
    public readonly CompoundCommodity StrippedPart;

    private WorkshopResult(bool succeeded, WorkshopRefusal refusal, string message, int newLot,
        float assemblyQuality, IReadOnlyList<string> replacedRoles, CompoundCommodity strippedPart)
    {
        Succeeded = succeeded;
        Refusal = refusal;
        Message = message ?? string.Empty;
        NewLot = newLot;
        AssemblyQuality = assemblyQuality;
        ReplacedRoles = replacedRoles ?? Array.Empty<string>();
        StrippedPart = strippedPart;
    }

    public static WorkshopResult Ok(int newLot, float assemblyQuality, IReadOnlyList<string> replacedRoles = null,
        CompoundCommodity strippedPart = null) =>
        new WorkshopResult(true, WorkshopRefusal.None, string.Empty, newLot, assemblyQuality, replacedRoles, strippedPart);

    public static WorkshopResult Refuse(WorkshopRefusal refusal, string message)
    {
        if (refusal == WorkshopRefusal.None)
            throw new ArgumentOutOfRangeException(nameof(refusal), "Refusal cannot be None.");
        return new WorkshopResult(false, refusal, message, 0, 0f, Array.Empty<string>(), null);
    }
}

// Post-production item disassembly, cross-category role retrofitting, and reassembly on a docked ship at a station carrying
// an operational Workshop unit. Pure server-shared logic: zero Unity types, zero credits/fees in U1.
public static class WorkshopCommands
{
    public static bool IsDockedAt(Entity station, Ship ship) =>
        station != null && ship != null && station.DockingBays.Any(bay => ReferenceEquals(bay.DockedShip, ship));

    // Highest AssemblyQuality among operational, lot-bearing IsWorkshop equipment on an active `station`, ties broken by index.
    public static Workshop FindWorkshop(Entity station)
    {
        if (station == null || !station.Active) return null;
        var itemManager = station.ItemManager;
        if (itemManager == null) return null;
        Workshop best = null;
        foreach (var equipped in station.Equipment)
        {
            if (equipped?.EquippableItem == null) continue;
            if (equipped.EquippableItem.Lot <= 0 || !station.IsUnitOperational(equipped)) continue;
            if (!StationKinds.IsWorkshop(itemManager.GetData(equipped.EquippableItem))) continue;
            var workshop = equipped.GetBehavior<Workshop>();
            if (workshop == null) continue;
            if (best == null || workshop.AssemblyQuality > best.AssemblyQuality)
                best = workshop;
        }
        return best;
    }

    public static bool StationHasWorkshop(Entity station) => FindWorkshop(station) != null;

    // Reads the raw, uncapped RoleFill.Quality for `role`, falling back to EffectiveQuality() if the lot lacks that role.
    public static float RawQualityForRole(Lot lot, string role)
    {
        if (lot == null) throw new ArgumentNullException(nameof(lot));
        if (TryFindRoleFill(lot, role, out var fill)) return fill.Quality;
        return lot.EffectiveQuality();
    }

    public static WorkshopResult RetrofitFromDonor(Entity station, Ship ship, ItemInstance targetItem, string roleName, ItemInstance donorItem)
    {
        if (!ValidateWorkshopContext(station, ship, out var workshop, out var ctxRefusal)) return ctxRefusal;
        if (!ValidateTarget(ship, targetItem, out var target, out var equippedTarget, out var targetData, out var targetRefusal)) return targetRefusal;
        if (!ValidateDonor(ship, donorItem, target, out var donor, out var donorBay, out var donorRefusal)) return donorRefusal;

        var targetRole = !string.IsNullOrEmpty(roleName)
            ? targetData.Roles?.FirstOrDefault(r => r != null && r.Name == roleName)
            : null;
        if (targetRole == null)
            return WorkshopResult.Refuse(WorkshopRefusal.RoleNotOnTarget, $"Target '{targetData.Name}' has no role '{roleName}'.");

        var lots = station.ItemManager.Lots;
        var oldLot = lots[target.Lot];
        var donorLot = lots[donor.Lot];
        if (!TryFindRoleFill(donorLot, roleName, out var donorFill))
            return WorkshopResult.Refuse(WorkshopRefusal.RoleNotOnDonor, $"Donor lot lacks role '{roleName}'.");

        var donorData = station.ItemManager.GetData(donor) as CraftedItemData;
        var donorRole = donorData?.Roles?.FirstOrDefault(r => r != null && r.Name == roleName);
        var requiredCount = Math.Max(1, targetRole.Count);
        var donorCount = donorRole != null ? Math.Max(1, donorRole.Count) : 1;
        if (donorCount < requiredCount)
            return WorkshopResult.Refuse(WorkshopRefusal.InsufficientParts,
                $"Donor '{donorData?.Name ?? "item"}' supplies {donorCount} unit(s) for role '{roleName}', but target '{targetData.Name}' requires {requiredCount}.");

        if (donorFill.Quality <= RawQualityForRole(oldLot, roleName))
            return WorkshopResult.Refuse(WorkshopRefusal.NoImprovement, $"Donor role '{roleName}' does not exceed the target's current raw role quality.");

        var sourceLot = donorFill.InputLot != 0 ? donorFill.InputLot : donor.Lot;
        var replacement = new Dictionary<string, RoleFill>(StringComparer.Ordinal)
        {
            [roleName] = new RoleFill { Role = roleName, Quality = donorFill.Quality, InputLot = sourceLot, Id = "" }
        };
        if (!MeetsEffectiveImprovement(oldLot, targetData, replacement, workshop.AssemblyQuality))
            return WorkshopResult.Refuse(WorkshopRefusal.NoImprovement, "Merged effective quality at this workshop does not exceed the target's current effective quality.");

        var inputs = CollectDistinctPositive(target.Lot, donor.Lot, sourceLot);
        donorBay.Remove(donor);
        return CommitLotSwap(station, workshop, target, equippedTarget, targetData, replacement, inputs, new[] { roleName });
    }

    public static WorkshopResult RetrofitAllMatchingRoles(Entity station, Ship ship, ItemInstance targetItem, ItemInstance donorItem)
    {
        if (!ValidateWorkshopContext(station, ship, out var workshop, out var ctxRefusal)) return ctxRefusal;
        if (!ValidateTarget(ship, targetItem, out var target, out var equippedTarget, out var targetData, out var targetRefusal)) return targetRefusal;
        if (!ValidateDonor(ship, donorItem, target, out var donor, out var donorBay, out var donorRefusal)) return donorRefusal;

        var lots = station.ItemManager.Lots;
        var oldLot = lots[target.Lot];
        var donorLot = lots[donor.Lot];
        var donorData = station.ItemManager.GetData(donor) as CraftedItemData;
        var replacements = new Dictionary<string, RoleFill>(StringComparer.Ordinal);
        var replacedRoles = new List<string>();
        var sourceLots = new List<int> { target.Lot, donor.Lot };
        var sawInsufficientCount = false;
        var sawImprovingInsufficientCount = false;

        foreach (var declared in targetData.Roles ?? new List<ItemRole>())
        {
            if (declared == null || string.IsNullOrEmpty(declared.Name)) continue;
            if (!TryFindRoleFill(donorLot, declared.Name, out var donorFill)) continue;
            var donorRole = donorData?.Roles?.FirstOrDefault(r => r != null && r.Name == declared.Name);
            var requiredCount = Math.Max(1, declared.Count);
            var donorCount = donorRole != null ? Math.Max(1, donorRole.Count) : 1;
            var targetRaw = RawQualityForRole(oldLot, declared.Name);
            if (donorCount < requiredCount)
            {
                sawInsufficientCount = true;
                if (donorFill.Quality > targetRaw) sawImprovingInsufficientCount = true;
                continue;
            }
            if (donorFill.Quality <= targetRaw) continue;
            var sourceLot = donorFill.InputLot != 0 ? donorFill.InputLot : donor.Lot;
            replacements[declared.Name] = new RoleFill { Role = declared.Name, Quality = donorFill.Quality, InputLot = sourceLot, Id = "" };
            replacedRoles.Add(declared.Name);
            sourceLots.Add(sourceLot);
        }

        if (replacedRoles.Count == 0)
            return sawInsufficientCount
                ? WorkshopResult.Refuse(WorkshopRefusal.InsufficientParts, "Donor does not supply enough units for matching role(s) on target.")
                : WorkshopResult.Refuse(WorkshopRefusal.NoImprovement, "Donor has no matching role with strictly higher raw quality.");

        if (!MeetsEffectiveImprovement(oldLot, targetData, replacements, workshop.AssemblyQuality))
            return sawImprovingInsufficientCount
                ? WorkshopResult.Refuse(WorkshopRefusal.InsufficientParts, "Donor lacks enough units for a higher-quality bottleneck role needed to improve effective quality.")
                : WorkshopResult.Refuse(WorkshopRefusal.NoImprovement, "Merged effective quality at this workshop does not exceed the target's current effective quality.");

        donorBay.Remove(donor);
        return CommitLotSwap(station, workshop, target, equippedTarget, targetData, replacements,
            CollectDistinctPositive(sourceLots.ToArray()), replacedRoles);
    }

    public static WorkshopResult StripPartToCargo(Entity station, Ship ship, ItemInstance donorItem, string roleName,
        CultRecordKey fillerDesign = default)
    {
        if (!ValidateWorkshopContext(station, ship, out var workshop, out var ctxRefusal)) return ctxRefusal;
        if (!ValidateDonor(ship, donorItem, null, out var donor, out var donorBay, out var donorRefusal)) return donorRefusal;

        var catalog = station.ItemManager.ItemData;
        var lots = station.ItemManager.Lots;
        var donorLot = lots[donor.Lot];
        if (!TryFindRoleFill(donorLot, roleName, out var donorFill))
            return WorkshopResult.Refuse(WorkshopRefusal.RoleNotOnDonor, $"Donor lot lacks role '{roleName}'.");

        var fillers = Recipes.Fillers(catalog, roleName);
        CultRecordKey chosenFiller = default;
        if (fillerDesign.IsSet())
        {
            if (fillers.Contains(fillerDesign) && catalog.Get<ItemData>(fillerDesign) is CompoundCommodityData)
                chosenFiller = fillerDesign;
        }
        else if (donorFill.InputLot != 0 && lots.Lots.TryGetValue(donorFill.InputLot, out var inputLot)
            && fillers.Contains(inputLot.Design.Key) && catalog.Get<ItemData>(inputLot.Design.Key) is CompoundCommodityData)
        {
            chosenFiller = inputLot.Design.Key;
        }
        else
        {
            foreach (var filler in fillers)
            {
                if (catalog.Get<ItemData>(filler) is CompoundCommodityData)
                {
                    chosenFiller = filler;
                    break;
                }
            }
        }
        if (!chosenFiller.IsSet())
            return WorkshopResult.Refuse(WorkshopRefusal.NoFillerDesign, $"No compound filler design exists for role '{roleName}'.");

        var donorPos = donorBay.Cargo[donor];
        var mark = ship.ItemManager.Mark();
        var sourceLot = donorFill.InputLot != 0 ? donorFill.InputLot : donor.Lot;
        var partLot = new Lot
        {
            Design = new CultRecordRef<ItemData>(chosenFiller),
            Origin = new Produced
            {
                Faction = station.Faction != null ? catalog.RefOf(station.Faction) : default,
                Station = station.Hull.Lot,
                Facility = workshop.Item.EquippableItem.Lot,
                Inputs = CollectDistinctPositive(sourceLot)
            },
            Quality = clamp(donorFill.Quality, 0.01f, 1f),
            Roles = new List<RoleFill>()
        };
        var partLotId = lots.Add(partLot);
        var strippedPart = (CompoundCommodity) ship.ItemManager.CreateInstance(partLotId);

        donorBay.Remove(donor);
        var stored = donorBay.TryStore(strippedPart)
            || ship.CargoBays.Any(bay => !ReferenceEquals(bay, donorBay) && bay.TryStore(strippedPart));
        if (!stored)
        {
            donorBay.TryStore(donor, donorPos);
            ship.ItemManager.Rewind(mark);
            return WorkshopResult.Refuse(WorkshopRefusal.NoCargoRoom, "No cargo room to store stripped part.");
        }

        return WorkshopResult.Ok(partLotId, workshop.AssemblyQuality, new[] { roleName }, strippedPart);
    }

    public static WorkshopResult RetrofitFromPart(Entity station, Ship ship, ItemInstance targetItem, string roleName, ItemInstance partItem)
    {
        if (!ValidateWorkshopContext(station, ship, out var workshop, out var ctxRefusal)) return ctxRefusal;
        if (!ValidateTarget(ship, targetItem, out var target, out var equippedTarget, out var targetData, out var targetRefusal)) return targetRefusal;
        if (ReferenceEquals(partItem, target))
            return WorkshopResult.Refuse(WorkshopRefusal.SameItem, "Part cannot be the target item itself.");

        var partBay = FindCargoBayHolding(ship, partItem);
        if (partBay == null)
            return WorkshopResult.Refuse(WorkshopRefusal.PartNotOwned, "Part is not in the docked ship's cargo.");

        var declaredRole = !string.IsNullOrEmpty(roleName)
            ? targetData.Roles?.FirstOrDefault(r => r != null && r.Name == roleName)
            : null;
        if (declaredRole == null)
            return WorkshopResult.Refuse(WorkshopRefusal.RoleNotOnTarget, $"Target '{targetData.Name}' has no role '{roleName}'.");

        var catalog = station.ItemManager.ItemData;
        if (!(partItem is CompoundCommodity part) || part.Lot <= 0 || !Recipes.Fillers(catalog, roleName).Contains(part.Data.Key))
            return WorkshopResult.Refuse(WorkshopRefusal.PartCannotFillRole, $"Part cannot fill role '{roleName}' per Recipes.Fillers.");

        var requiredCount = Math.Max(1, declaredRole.Count);
        var matchingStacks = new List<(EquippedCargoBay bay, CompoundCommodity stack)> { (partBay, part) };
        var availableCount = part.Quantity;
        if (availableCount < requiredCount)
        {
            foreach (var bay in ship.CargoBays)
            {
                foreach (var held in bay.Cargo.Keys)
                {
                    if (held is CompoundCommodity other && !ReferenceEquals(other, part) && other.Lot == part.Lot && other.Data.Key.Equals(part.Data.Key))
                    {
                        matchingStacks.Add((bay, other));
                        availableCount += other.Quantity;
                    }
                }
            }
        }
        if (availableCount < requiredCount)
            return WorkshopResult.Refuse(WorkshopRefusal.InsufficientParts, $"Role '{roleName}' requires {requiredCount} units of matching lot {part.Lot}, but cargo holds only {availableCount}.");

        var lots = station.ItemManager.Lots;
        var oldLot = lots[target.Lot];
        var partLot = lots[part.Lot];
        var partQuality = partLot.EffectiveQuality();
        if (partQuality <= RawQualityForRole(oldLot, roleName))
            return WorkshopResult.Refuse(WorkshopRefusal.NoImprovement, $"Part quality does not exceed the target's current raw quality for role '{roleName}'.");

        var replacement = new Dictionary<string, RoleFill>(StringComparer.Ordinal)
        {
            [roleName] = new RoleFill { Role = roleName, Quality = partQuality, InputLot = part.Lot, Id = "" }
        };
        if (!MeetsEffectiveImprovement(oldLot, targetData, replacement, workshop.AssemblyQuality))
            return WorkshopResult.Refuse(WorkshopRefusal.NoImprovement, "Merged effective quality at this workshop does not exceed the target's current effective quality.");

        var inputs = CollectDistinctPositive(target.Lot, part.Lot);
        var remaining = requiredCount;
        foreach (var (bay, stack) in matchingStacks)
        {
            if (remaining <= 0) break;
            var take = Math.Min(remaining, stack.Quantity);
            bay.Remove(stack, take);
            remaining -= take;
        }
        return CommitLotSwap(station, workshop, target, equippedTarget, targetData, replacement, inputs, new[] { roleName });
    }

    public static WorkshopResult Reassemble(Entity station, Ship ship, ItemInstance targetItem)
    {
        if (!ValidateWorkshopContext(station, ship, out var workshop, out var ctxRefusal)) return ctxRefusal;
        if (!ValidateTarget(ship, targetItem, out var target, out var equippedTarget, out var targetData, out var targetRefusal)) return targetRefusal;

        var oldLot = station.ItemManager.Lots[target.Lot];
        if (workshop.AssemblyQuality <= oldLot.Quality)
            return WorkshopResult.Refuse(WorkshopRefusal.NoImprovement, "Workshop assembly quality does not exceed the target's current assembly quality.");

        return CommitLotSwap(station, workshop, target, equippedTarget, targetData, null, CollectDistinctPositive(target.Lot), Array.Empty<string>());
    }

    private static bool ValidateWorkshopContext(Entity station, Ship ship, out Workshop workshop, out WorkshopResult refusal)
    {
        workshop = null;
        if (!IsDockedAt(station, ship))
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.NotDocked, "Ship is not docked at this station.");
            return false;
        }
        if (station.Hull == null || station.Hull.IsDestroyed || ship.Hull == null || ship.Hull.IsDestroyed)
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.DestroyedItem, "Station or ship hull is destroyed.");
            return false;
        }
        workshop = FindWorkshop(station);
        if (workshop == null)
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.NoWorkshop, "Station has no operational workshop.");
            return false;
        }
        if (!ReferenceEquals(station.ItemManager.Lots, ship.ItemManager.Lots))
            throw new InvalidOperationException("Station and ship must share the same ProvenanceLedger.");
        refusal = default;
        return true;
    }

    private static bool ValidateTarget(Ship ship, ItemInstance targetItem, out EquippableItem target,
        out EquippedItem equippedTarget, out CraftedItemData targetData, out WorkshopResult refusal)
    {
        target = null;
        equippedTarget = null;
        targetData = null;
        if (targetItem is ConsumableItem || targetItem is ICommodityStack)
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.UnsupportedTarget, "Consumables and commodities cannot be retrofitted or reassembled as targets.");
            return false;
        }
        if (!(targetItem is EquippableItem equippable))
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.TargetNotOwned, "Target item is not owned by the docked ship.");
            return false;
        }
        equippedTarget = ship.Equipment.FirstOrDefault(e => ReferenceEquals(e.EquippableItem, equippable))
            ?? (EquippedItem) ship.CargoBays.FirstOrDefault(b => ReferenceEquals(b.EquippableItem, equippable))
            ?? ship.DockingBays.FirstOrDefault(b => ReferenceEquals(b.EquippableItem, equippable));
        var cargoBay = equippedTarget == null ? FindCargoBayHolding(ship, equippable) : null;
        if (equippedTarget == null && cargoBay == null)
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.TargetNotOwned, "Target item is not owned by the docked ship.");
            return false;
        }
        if (equippable.IsDestroyed)
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.DestroyedItem, "Target item is destroyed.");
            return false;
        }
        target = equippable;
        targetData = ship.ItemManager.GetData(equippable) as CraftedItemData;
        refusal = default;
        return true;
    }

    private static bool ValidateDonor(Ship ship, ItemInstance donorItem, EquippableItem target,
        out EquippableItem donor, out EquippedCargoBay donorBay, out WorkshopResult refusal)
    {
        donor = null;
        donorBay = null;
        if (target != null && ReferenceEquals(donorItem, target))
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.SameItem, "Donor cannot be the target item itself.");
            return false;
        }
        if (donorItem is ConsumableItem || donorItem is ICommodityStack)
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.UnsupportedTarget, "Consumables and commodities cannot be used as equippable donors.");
            return false;
        }
        if (!(donorItem is EquippableItem equippable))
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.DonorNotOwned, "Donor item is not in the docked ship's cargo.");
            return false;
        }
        donorBay = FindCargoBayHolding(ship, equippable);
        if (donorBay == null)
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.DonorNotOwned, "Donor item must be unequipped in the docked ship's cargo.");
            return false;
        }
        if (equippable.IsDestroyed)
        {
            refusal = WorkshopResult.Refuse(WorkshopRefusal.DestroyedItem, "Donor item is destroyed.");
            return false;
        }
        donor = equippable;
        refusal = default;
        return true;
    }

    private static WorkshopResult CommitLotSwap(Entity station, Workshop workshop, EquippableItem target, EquippedItem equippedTarget,
        CraftedItemData targetData, IReadOnlyDictionary<string, RoleFill> replacements, int[] inputs, IReadOnlyList<string> replacedRoles)
    {
        var catalog = station.ItemManager.ItemData;
        var lots = station.ItemManager.Lots;
        if (!ReferenceEquals(lots, equippedTarget?.Entity.ItemManager.Lots ?? lots))
            throw new InvalidOperationException("Target entity and station must share the same ProvenanceLedger.");

        var oldLot = lots[target.Lot];
        var roles = BuildMergedRoles(oldLot, targetData, replacements);
        var newLot = new Lot
        {
            Design = oldLot.Design,
            Origin = new Produced
            {
                Faction = station.Faction != null ? catalog.RefOf(station.Faction) : default,
                Station = station.Hull.Lot,
                Facility = workshop.Item.EquippableItem.Lot,
                Inputs = inputs
            },
            Quality = workshop.AssemblyQuality,
            Roles = roles,
            Product = oldLot.Product
        };
        var newLotId = lots.Add(newLot);
        target.Lot = newLotId;
        equippedTarget?.RefreshLot();
        return WorkshopResult.Ok(newLotId, workshop.AssemblyQuality, replacedRoles);
    }

    private static bool MeetsEffectiveImprovement(Lot oldLot, CraftedItemData targetData,
        IReadOnlyDictionary<string, RoleFill> replacements, float workshopAssemblyQuality)
    {
        var candidatePreview = new Lot
        {
            Design = oldLot.Design,
            Origin = oldLot.Origin,
            Quality = workshopAssemblyQuality,
            Roles = BuildMergedRoles(oldLot, targetData, replacements),
            Product = oldLot.Product
        };
        return candidatePreview.EffectiveQuality() > oldLot.EffectiveQuality();
    }

    private static List<RoleFill> BuildMergedRoles(Lot oldLot, CraftedItemData targetData, IReadOnlyDictionary<string, RoleFill> replacements)
    {
        var roles = new List<RoleFill>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (oldLot.Roles != null)
        {
            foreach (var fill in oldLot.Roles)
            {
                if (fill == null) continue;
                seen.Add(fill.Role);
                if (replacements != null && replacements.TryGetValue(fill.Role, out var rep))
                    roles.Add(new RoleFill { Role = rep.Role, Quality = rep.Quality, InputLot = rep.InputLot, Id = "" });
                else
                    roles.Add(new RoleFill { Role = fill.Role, Quality = fill.Quality, InputLot = fill.InputLot, Id = "" });
            }
        }
        var seedQuality = oldLot.EffectiveQuality();
        foreach (var declared in targetData?.Roles ?? new List<ItemRole>())
        {
            if (declared == null || string.IsNullOrEmpty(declared.Name) || seen.Contains(declared.Name)) continue;
            seen.Add(declared.Name);
            if (replacements != null && replacements.TryGetValue(declared.Name, out var rep))
                roles.Add(new RoleFill { Role = rep.Role, Quality = rep.Quality, InputLot = rep.InputLot, Id = "" });
            else
                roles.Add(new RoleFill { Role = declared.Name, Quality = seedQuality, InputLot = 0, Id = "" });
        }
        return roles;
    }

    private static bool TryFindRoleFill(Lot lot, string role, out RoleFill found)
    {
        if (!string.IsNullOrEmpty(role) && lot?.Roles != null)
        {
            foreach (var fill in lot.Roles)
            {
                if (fill != null && fill.Role == role)
                {
                    found = fill;
                    return true;
                }
            }
        }
        found = null;
        return false;
    }

    private static EquippedCargoBay FindCargoBayHolding(Ship ship, ItemInstance item)
    {
        if (item == null) return null;
        foreach (var bay in ship.CargoBays)
            if (bay.Cargo.ContainsKey(item)) return bay;
        return null;
    }

    private static int[] CollectDistinctPositive(params int[] ids) =>
        ids.Where(id => id > 0).Distinct().ToArray();
}
