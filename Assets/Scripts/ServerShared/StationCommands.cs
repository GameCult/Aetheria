using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public enum StationCommandRefusal
{
    None = 0,
    UnknownFacility,
    RawFacility,
    NotInBook,
    MidCycle,
    UnknownOrder,
    InvalidOrder,
    InvalidBill,
    InsufficientMaterials,
    HardpointBlocked,
    CannotRemoveHull,
    UnsupportedTarget,
    NoStockBayRoom,
    InvalidHull,
    InvalidShipyard,
    LoadoutMismatch,
    MaterializeFailed,
    NotZoneMember
}

public readonly struct StationCommandResult
{
    public readonly bool Succeeded;
    public readonly StationCommandRefusal Refusal;
    public readonly string Message;

    private StationCommandResult(bool succeeded, StationCommandRefusal refusal, string message)
    {
        Succeeded = succeeded;
        Refusal = refusal;
        Message = message ?? string.Empty;
    }

    public static StationCommandResult Ok => new StationCommandResult(true, StationCommandRefusal.None, string.Empty);

    public static StationCommandResult Refuse(StationCommandRefusal refusal, string message)
    {
        if (refusal == StationCommandRefusal.None)
            throw new ArgumentOutOfRangeException(nameof(refusal), "Refusal cannot be None.");
        return new StationCommandResult(false, refusal, message);
    }
}

public sealed class BuildBill
{
    public IReadOnlyList<(CultRecordKey Design, int Units)> Lines { get; }

    public BuildBill(IEnumerable<(CultRecordKey Design, int Units)> lines)
    {
        if (lines == null) throw new ArgumentNullException(nameof(lines));
        var order = new List<CultRecordKey>();
        var sums = new Dictionary<CultRecordKey, int>();
        foreach (var (design, units) in lines)
        {
            if (!design.IsSet())
                throw new ArgumentException("BuildBill line requires a set CultRecordKey.", nameof(lines));
            if (units <= 0)
                throw new ArgumentOutOfRangeException(nameof(lines), "BuildBill line units must be positive.");
            if (sums.TryGetValue(design, out var existing))
                sums[design] = checked(existing + units);
            else
            {
                sums[design] = units;
                order.Add(design);
            }
        }
        if (order.Count == 0)
            throw new ArgumentException("BuildBill must contain at least one line.", nameof(lines));

        var merged = new (CultRecordKey Design, int Units)[order.Count];
        for (var i = 0; i < order.Count; i++)
            merged[i] = (order[i], sums[order[i]]);
        Lines = merged;
    }

    public bool ValidateAgainst(CultCache catalog) => ValidateAgainst(catalog, out _);

    public bool ValidateAgainst(CultCache catalog, out string reason)
    {
        if (catalog == null)
        {
            reason = "Catalog is required.";
            return false;
        }
        foreach (var (design, units) in Lines)
        {
            if (!design.IsSet() || units <= 0)
            {
                reason = "BuildBill contains an invalid line.";
                return false;
            }
            if (!(catalog.Get<ItemData>(design) is SimpleCommodityData))
            {
                reason = $"BuildBill design '{design.Value}' is not a SimpleCommodityData.";
                return false;
            }
        }
        reason = string.Empty;
        return true;
    }
}

public static class StationCommands
{
    public static BuildBill ResolveBuildBill(CultCache catalog, CultRecordKey designKey,
        IReadOnlyDictionary<CultRecordKey, BuildBill> fallback = null)
    {
        if (catalog == null || !designKey.IsSet()) return null;
        var recipe = catalog.Get<RecipeData>(RecipeData.KeyOf(designKey));
        if (recipe != null)
        {
            var totals = new Dictionary<CultRecordKey, long>();
            var order = new List<CultRecordKey>();
            void AddLine(CultRecordKey key, int count)
            {
                if (totals.TryGetValue(key, out var existing))
                    totals[key] = checked(existing + count);
                else
                {
                    totals[key] = count;
                    order.Add(key);
                }
            }

            if (recipe.Inputs != null)
            {
                foreach (var input in recipe.Inputs)
                {
                    if (!input.Commodity.IsSet() || input.Count <= 0) return null;
                    if (!(catalog.Get<ItemData>(input.Commodity.Key) is SimpleCommodityData)) return null;
                    AddLine(input.Commodity.Key, input.Count);
                }
            }

            if (recipe.Upkeep != null)
            {
                foreach (var upkeep in recipe.Upkeep)
                {
                    if (!upkeep.Commodity.IsSet() || upkeep.Count <= 0) return null;
                    if (!(catalog.Get<ItemData>(upkeep.Commodity.Key) is SimpleCommodityData)) return null;
                    AddLine(upkeep.Commodity.Key, upkeep.Count);
                }
            }

            var roles = Recipes.RoleInputsOf(catalog, recipe);
            if (roles != null && roles.Count > 0)
            {
                foreach (var role in roles)
                {
                    if (string.IsNullOrEmpty(role.Name) || role.Count <= 0)
                    {
                        if (totals.Count == 0 && (recipe.Inputs == null || recipe.Inputs.Count == 0) && (recipe.Upkeep == null || recipe.Upkeep.Count == 0))
                            break;
                        return null;
                    }
                    var filler = Recipes.Fillers(catalog, role.Name)
                        .FirstOrDefault(key => catalog.Get<ItemData>(key) is SimpleCommodityData);
                    if (!filler.IsSet())
                    {
                        if (totals.Count == 0 && (recipe.Inputs == null || recipe.Inputs.Count == 0) && (recipe.Upkeep == null || recipe.Upkeep.Count == 0))
                            goto TryFallback;
                        return null;
                    }
                    AddLine(filler, role.Count);
                }
            }

            if (order.Count > 0)
            {
                var outCount = Math.Max(1, recipe.OutputCount);
                var lines = new List<(CultRecordKey Design, int Units)>(order.Count);
                foreach (var key in order)
                {
                    var scaled = (totals[key] + outCount - 1) / outCount;
                    var units = checked((int) Math.Max(1L, scaled));
                    lines.Add((key, units));
                }
                return new BuildBill(lines);
            }
        }

    TryFallback:
        if (fallback != null && fallback.TryGetValue(designKey, out var bill))
            return bill;
        return null;
    }

    public static bool CanAfford(IProductionHold hold, BuildBill bill)
    {
        if (hold == null || bill == null) return false;
        foreach (var (design, units) in bill.Lines)
        {
            if (hold.Held(design) < units) return false;
        }
        return true;
    }

    public static StationCommandResult RetoolFacility(CultCache catalog, OrbitalEntity station, int facilityOrdinal,
        CultRecordKey recipeKey)
    {
        if (catalog == null || station == null || station.Hull == null || station.Hull.IsDestroyed)
            return StationCommandResult.Refuse(StationCommandRefusal.UnknownFacility, "Station is missing or destroyed.");

        var facilities = station.Equipment
            .Where(equipped => StationKinds.IsRecipeFacility(catalog.Get<ItemData>(equipped.EquippableItem.Data)))
            .ToList();
        if (facilityOrdinal < 0 || facilityOrdinal >= facilities.Count)
            return StationCommandResult.Refuse(StationCommandRefusal.UnknownFacility,
                $"Facility ordinal {facilityOrdinal} is out of range (0..{facilities.Count - 1}).");

        var unit = facilities[facilityOrdinal].EquippableItem;
        if (Tooling.IsRawDesign(catalog, unit.Data.Key))
            return StationCommandResult.Refuse(StationCommandRefusal.RawFacility,
                "Raw extraction facilities run what their ground holds and cannot be retooled.");

        if (unit.Run != null && unit.Run.Progress > 0)
            return StationCommandResult.Refuse(StationCommandRefusal.MidCycle,
                "Facility is mid-cycle and can only be retooled between cycles.");

        if (!recipeKey.IsSet())
            return StationCommandResult.Refuse(StationCommandRefusal.NotInBook, "Recipe key is unset.");

        var recipe = catalog.Get<RecipeData>(recipeKey);
        var book = Production.RunList(catalog, unit.Data.Key);
        if (recipe == null || !book.Contains(recipe))
            return StationCommandResult.Refuse(StationCommandRefusal.NotInBook,
                $"Recipe '{recipeKey.Value}' is not in this facility's book.");

        Tooling.Tool(catalog, unit, recipe);
        return StationCommandResult.Ok;
    }

    public static StationCommandResult SetHaulOrder(CultCache catalog, OrbitalEntity from, OrbitalEntity to,
        IReadOnlyList<CultRecordKey> goods, string orderId, string commitment)
    {
        if (catalog == null)
            return StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder, "Catalog is required.");
        if (string.IsNullOrWhiteSpace(orderId))
            return StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder, "Order id must be non-empty.");
        if (from == null || to == null || !from.OrbitData.IsSet() || !to.OrbitData.IsSet() || from.OrbitData.Equals(to.OrbitData))
            return StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder,
                "Origin and destination stations must have distinct set OrbitData.");
        if (goods == null || goods.Count == 0)
            return StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder, "Haul order must name at least one good.");

        var resolvedGoods = new List<CultRecordRef<ItemData>>(goods.Count);
        var seen = new HashSet<CultRecordKey>();
        foreach (var goodKey in goods)
        {
            if (!goodKey.IsSet())
                return StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder, "Haul order good key is unset.");
            var item = catalog.Get<ItemData>(goodKey);
            if (item == null || !Recipes.IsCommodity(item))
                return StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder,
                    $"Haul order good '{goodKey.Value}' does not resolve to a commodity.");
            if (seen.Add(goodKey))
                resolvedGoods.Add(new CultRecordRef<ItemData>(goodKey));
        }

        var orderKey = HaulOrderData.KeyOf(orderId);
        var committed = catalog.Commit(batch =>
        {
            batch.Upsert(typeof(HaulOrderData), new HaulOrderData
            {
                From = new CultRecordRef<OrbitData>(from.OrbitData),
                To = new CultRecordRef<OrbitData>(to.OrbitData),
                Goods = resolvedGoods,
                Commitment = commitment ?? string.Empty
            }, orderKey);
        });
        return committed
            ? StationCommandResult.Ok
            : StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder, "Failed to commit haul order.");
    }

    public static StationCommandResult CancelHaulOrder(CultCache catalog, string orderId)
    {
        if (string.IsNullOrWhiteSpace(orderId))
            return StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder, "Order id must be non-empty.");
        if (catalog == null)
            return StationCommandResult.Refuse(StationCommandRefusal.UnknownOrder, "Catalog is required.");

        var key = HaulOrderData.KeyOf(orderId);
        if (catalog.Get<HaulOrderData>(key) == null)
            return StationCommandResult.Refuse(StationCommandRefusal.UnknownOrder, $"Haul order '{orderId}' does not exist.");

        var committed = catalog.Commit(batch => batch.Remove(key));
        return committed
            ? StationCommandResult.Ok
            : StationCommandResult.Refuse(StationCommandRefusal.InvalidOrder, "Failed to remove haul order.");
    }

    public static StationCommandResult AssignShipHaul(CultCache catalog, Zone zone, Ship ship, CultRecordKey orderKey)
    {
        if (zone == null || ship == null || !zone.Entities.Contains(ship))
            return StationCommandResult.Refuse(StationCommandRefusal.NotZoneMember, "Ship is not a member of the zone.");

        if (!orderKey.IsSet())
        {
            ship.Haul = default;
            zone.FlightOf(ship)?.SetBaseline(ship, null);
            return StationCommandResult.Ok;
        }

        if (catalog == null || catalog.Get<HaulOrderData>(orderKey) == null)
            return StationCommandResult.Refuse(StationCommandRefusal.UnknownOrder, $"Haul order '{orderKey.Value}' does not exist.");

        ship.Haul = new CultRecordRef<HaulOrderData>(orderKey);
        var task = HaulRun.TaskOf(ship);
        zone.FlightOf(ship)?.SetBaseline(ship, task);
        return StationCommandResult.Ok;
    }

    public static StationCommandResult InstallStationGear(CultCache catalog, ItemManager itemManager,
        OrbitalEntity station, CultRecordKey gearDesign, int partIndex, int2 hullCoord,
        IProductionHold costHold, BuildBill bill, Func<CraftedItemData, FactionProductData> choose = null)
    {
        if (catalog == null || itemManager == null || station == null || station.Hull == null || station.Hull.IsDestroyed)
            return StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget, "Station is missing or destroyed.");

        if (!gearDesign.IsSet() || !(catalog.Get<ItemData>(gearDesign) is EquippableItemData gearData) || gearData is HullData)
            return StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget,
                $"Design '{gearDesign.Value}' is not installable equipment.");

        if (bill == null)
            return StationCommandResult.Refuse(StationCommandRefusal.InvalidBill, "Build bill is required.");
        if (!bill.ValidateAgainst(catalog, out var billReason))
            return StationCommandResult.Refuse(StationCommandRefusal.InvalidBill, billReason);

        if (costHold == null || !CanAfford(costHold, bill))
            return StationCommandResult.Refuse(StationCommandRefusal.InsufficientMaterials,
                "Insufficient materials for build bill.");

        var probe = new EquippableItem
        {
            Data = new CultRecordRef<ItemData>(gearDesign),
            Durability = gearData.Durability
        };
        if (!station.CanFit(probe, partIndex, hullCoord))
            return StationCommandResult.Refuse(StationCommandRefusal.HardpointBlocked,
                "Gear does not fit at the target hardpoint or hull coordinate.");

        var mark = itemManager.Mark();
        var instance = CreateEquipmentInstance(catalog, itemManager, station.Faction, gearDesign, gearData, choose);
        if (instance == null)
        {
            itemManager.Rewind(mark);
            return StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget, "Failed to mint gear instance.");
        }

        var live = station.Active;
        if (live) station.Deactivate();
        if (!station.TryEquip(instance, partIndex, hullCoord))
        {
            itemManager.Rewind(mark);
            if (live) station.Activate();
            return StationCommandResult.Refuse(StationCommandRefusal.HardpointBlocked,
                "Gear could not be equipped at the target hardpoint or hull coordinate.");
        }

        void RollbackInstall()
        {
            if (station.Active) station.Deactivate();
            try
            {
                var equipped = FindEquipped(station, instance);
                if (equipped != null) station.TryUnequip(equipped);
                itemManager.Rewind(mark);
            }
            finally
            {
                if (live) station.Activate();
            }
        }

        if (live)
        {
            try
            {
                station.Activate();
            }
            catch
            {
                RollbackInstall();
                throw;
            }
        }

        bool took;
        try
        {
            took = costHold.TryTake(bill.Lines);
        }
        catch
        {
            RollbackInstall();
            throw;
        }

        if (!took)
        {
            RollbackInstall();
            return StationCommandResult.Refuse(StationCommandRefusal.InsufficientMaterials,
                "Insufficient materials for build bill.");
        }

        return StationCommandResult.Ok;
    }

    public static StationCommandResult RemoveStationGear(CultCache catalog, OrbitalEntity station,
        EquippedItem target, out EquippableItem removed)
    {
        removed = null;
        if (catalog == null || station == null || station.Hull == null || station.Hull.IsDestroyed || target == null)
            return StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget, "Station or target gear is invalid.");

        if (ReferenceEquals(target, station.EquippedHull))
            return StationCommandResult.Refuse(StationCommandRefusal.CannotRemoveHull, "Cannot remove station hull.");

        if (!station.Equipment.Contains(target) || target.EquippableItem == null)
            return StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget,
                "Target item is not removable equipment on this station.");

        var stockBay = StationWants.RoleBays(station, BayRole.Stock)
            .FirstOrDefault(bay => bay.TryFindSpace(target.EquippableItem));
        if (stockBay == null)
            return StationCommandResult.Refuse(StationCommandRefusal.NoStockBayRoom,
                "No room in station Stock bays for removed gear.");

        var live = station.Active;
        if (live) station.Deactivate();
        try
        {
            var item = station.TryUnequip(target);
            if (item == null)
                return StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget, "Failed to unequip gear.");

            foreach (var behavior in target.Behaviors)
                if (behavior is ActivatedBehavior activated)
                    activated.Deactivate();

            if (!stockBay.TryStore(item))
            {
                station.TryEquip(item, target.PartIndex, target.Position);
                return StationCommandResult.Refuse(StationCommandRefusal.NoStockBayRoom,
                    "Failed to store removed gear in Stock bay.");
            }

            removed = item;
            return StationCommandResult.Ok;
        }
        finally
        {
            if (live) station.Activate();
        }
    }

    public static Ship BuildShip(ItemManager itemManager, Zone zone, OrbitalEntity shipyard,
        CultRecordKey hullDesign, Faction faction, Loadout loadout, IProductionHold costHold, BuildBill bill,
        Func<CraftedItemData, FactionProductData> choose, float2 spawnOffset, float2 facing, bool piloted,
        out StationCommandResult result)
    {
        if (itemManager == null || zone == null || shipyard == null || !zone.Entities.Contains(shipyard) ||
            shipyard.Hull == null || shipyard.Hull.IsDestroyed)
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.InvalidShipyard,
                "Shipyard must be a live member of the zone.");
            return null;
        }

        var cache = itemManager.ItemData;
        var hullData = hullDesign.IsSet() ? cache.Get<HullData>(hullDesign) : null;
        if (hullData == null || hullData.HullType == HullType.Station || hullData.HullType == HullType.Turret)
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.InvalidHull,
                "Hull design must be a ship hull.");
            return null;
        }

        if (loadout == null || !loadout.Hull.IsSet() || !loadout.Hull.Key.Equals(hullDesign))
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.LoadoutMismatch,
                "Loadout hull does not match requested hull design.");
            return null;
        }

        if (choose == null)
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.MaterializeFailed,
                "Product chooser is required.");
            return null;
        }

        if (bill == null)
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.InvalidBill, "Build bill is required.");
            return null;
        }
        if (!bill.ValidateAgainst(cache, out var billReason))
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.InvalidBill, billReason);
            return null;
        }

        if (costHold == null || !CanAfford(costHold, bill))
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.InsufficientMaterials,
                "Insufficient materials for build bill.");
            return null;
        }

        var mark = itemManager.Mark();
        var failures = new List<string>();
        var entity = Loadouts.Materialize(itemManager, zone, loadout, choose, failures, quality: null, stockAmmunition: false);
        if (!(entity is Ship ship) || failures.Count > 0)
        {
            itemManager.Rewind(mark);
            result = StationCommandResult.Refuse(StationCommandRefusal.MaterializeFailed,
                failures.Count > 0 ? string.Join("; ", failures) : "Failed to materialize ship loadout.");
            return null;
        }

        bool took;
        try
        {
            took = costHold.TryTake(bill.Lines);
        }
        catch
        {
            itemManager.Rewind(mark);
            throw;
        }

        if (!took)
        {
            itemManager.Rewind(mark);
            result = StationCommandResult.Refuse(StationCommandRefusal.InsufficientMaterials,
                "Insufficient materials for build bill.");
            return null;
        }

        ship.Faction = faction;
        ship.Position = float3(shipyard.Position.x + spawnOffset.x, 0f, shipyard.Position.z + spawnOffset.y);
        if (lengthsq(facing) > 1e-6f)
            ship.Direction = normalize(facing);

        zone.Admit(ship, piloted);
        result = StationCommandResult.Ok;
        return ship;
    }

    private static EquippableItem CreateEquipmentInstance(CultCache catalog, ItemManager itemManager, Faction faction,
        CultRecordKey gearDesign, EquippableItemData gearData, Func<CraftedItemData, FactionProductData> choose)
    {
        if (choose != null)
        {
            var chosen = choose(gearData);
            if (chosen == null || !chosen.Design.Key.Equals(gearDesign)) return null;
            return itemManager.CreateInstance(chosen) as EquippableItem;
        }

        if (faction != null)
        {
            var product = catalog.GetAll<FactionProductData>()
                .Where(p => p.Design.Key.Equals(gearDesign)
                            && catalog.Get(p.Manufacturer) == faction
                            && LoadoutGenerator.IsOffered(catalog, p))
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            if (product != null)
                return itemManager.CreateInstance(product) as EquippableItem;
        }

        var maker = faction != null && catalog.TryGetHandle(faction) != null ? catalog.RefOf(faction) : default;
        var lot = itemManager.CreateLot(gearData, maker, Loadouts.UnbrandedQuality);
        return itemManager.CreateInstance(lot) as EquippableItem;
    }

    private static EquippedItem FindEquipped(Entity entity, EquippableItem item)
    {
        return entity.Equipment
            .Concat<EquippedItem>(entity.CargoBays)
            .Concat(entity.DockingBays)
            .FirstOrDefault(equipped => ReferenceEquals(equipped.EquippableItem, item));
    }
}
