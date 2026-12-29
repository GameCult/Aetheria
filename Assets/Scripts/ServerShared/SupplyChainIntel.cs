/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using MessagePack;

// Coarse quality band derived from ItemManager.GetTier(float): exposes tier name and floor without exact float or upgrade count.
[MessagePackObject]
public readonly struct QualityBand : IEquatable<QualityBand>
{
    [Key(0)] public readonly string Name;
    [Key(1)] public readonly float Floor;

    [SerializationConstructor]
    public QualityBand(string name, float floor)
    {
        Name = name ?? "";
        Floor = floor;
    }

    [IgnoreMember] public bool IsSet => !string.IsNullOrEmpty(Name);

    public static QualityBand From(ItemManager items, float quality)
    {
        if (items?.GameplaySettings?.Tiers == null || items.GameplaySettings.Tiers.Length == 0)
            return default;
        var (tier, _) = items.GetTier(quality);
        return tier == null ? default : new QualityBand(tier.Name ?? "", tier.Quality);
    }

    public bool Equals(QualityBand other) =>
        string.Equals(Name ?? "", other.Name ?? "", StringComparison.Ordinal) && Floor.Equals(other.Floor);

    public override bool Equals(object obj) => obj is QualityBand other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Name ?? "", Floor);
    public static bool operator ==(QualityBand a, QualityBand b) => a.Equals(b);
    public static bool operator !=(QualityBand a, QualityBand b) => !a.Equals(b);
}

public enum StationShipmentDirection
{
    Unloaded = 0,
    Loaded = 1
}

// Transient one-tick zone pulse posted on live on-screen HaulRun.Call dock transfers.
public readonly struct StationShipmentPulse
{
    public readonly OrbitalEntity Station;
    public readonly ObservedShipmentEntry Entry;

    public StationShipmentPulse(OrbitalEntity station, ObservedShipmentEntry entry)
    {
        Station = station;
        Entry = entry;
    }
}

[MessagePackObject]
public class ObservedRoleBand
{
    [Key(0)] public string Role = "";
    [Key(1)] public QualityBand Band;
    [Key(2)] [CultElementId] public string Id = "";
}

[MessagePackObject]
public class ObservedItemEntry
{
    [Key(0)] public CultRecordRef<ItemData> Design;
    [Key(1)] public CultRecordRef<Faction> Maker;
    [Key(2)] public CultRecordRef<FactionProductData> Product;
    [Key(3)] public string LotTag = "";
    [Key(4)] public QualityBand Band;
    [Key(5)] public int Quantity = 1;
    [Key(6)] public List<ObservedRoleBand> RoleBands = new List<ObservedRoleBand>();
    [Key(7)] [CultElementId] public string Id = "";
}

[MessagePackObject]
public class ObservedHaulOrder
{
    [Key(0)] public CultRecordRef<OrbitData> From;
    [Key(1)] public CultRecordRef<OrbitData> To;
    [Key(2)] public List<CultRecordRef<ItemData>> Goods = new List<CultRecordRef<ItemData>>();
}

[MessagePackObject]
public class ObservedShipRecord
{
    [Key(0)] public CultRecordRef<ItemData> Hull;
    [Key(1)] public CultRecordRef<Faction> Faction;
    [Key(2)] public double ObservedAt;
    [Key(3)] public string Zone = "";
    [Key(4)] public List<ObservedItemEntry> Gear = new List<ObservedItemEntry>();
    [Key(5)] public List<ObservedItemEntry> Cargo = new List<ObservedItemEntry>();
    [Key(6)] public ObservedHaulOrder Haul;
    [Key(7)] [CultElementId] public string Id = "";

    [IgnoreMember] public WeakReference<Entity> LiveEntity;
}

[MessagePackObject]
public class ObservedDockedShipEntry
{
    [Key(0)] public CultRecordRef<ItemData> Hull;
    [Key(1)] public CultRecordRef<Faction> Faction;
    [Key(2)] [CultElementId] public string Id = "";
}

[MessagePackObject]
public class ObservedShipmentEntry
{
    [Key(0)] public double At;
    [Key(1)] public StationShipmentDirection Direction;
    [Key(2)] public CultRecordRef<ItemData> ShipHull;
    [Key(3)] public CultRecordRef<Faction> ShipFaction;
    [Key(4)] public CultRecordRef<OrbitData> From;
    [Key(5)] public CultRecordRef<OrbitData> To;
    [Key(6)] public CultRecordRef<ItemData> Good;
    [Key(7)] public string LotTag = "";
    [Key(8)] public QualityBand Band;
    [Key(9)] public int Quantity;
    [Key(10)] [CultElementId] public string Id = "";
}

[MessagePackObject]
public class ObservedStationRecord
{
    [Key(0)] public CultRecordRef<OrbitData> Orbit;
    [Key(1)] public CultRecordRef<ItemData> Hull;
    [Key(2)] public CultRecordRef<Faction> Faction;
    [Key(3)] public CultRecordRef<StationKindData> Kind;
    [Key(4)] public double ObservedAt;
    [Key(5)] public double? LastScannedAt;
    [Key(6)] public string Zone = "";
    [Key(7)] public bool HasOperationalWorkshop;
    [Key(8)] public QualityBand WorkshopQualityBand;
    [Key(9)] public bool HasRecipeFacility;
    [Key(10)] public List<ObservedDockedShipEntry> DockedShips = new List<ObservedDockedShipEntry>();
    [Key(11)] public List<ObservedItemEntry> Offered = new List<ObservedItemEntry>();
    [Key(12)] public List<ObservedShipmentEntry> Shipments = new List<ObservedShipmentEntry>();

    [IgnoreMember] public WeakReference<OrbitalEntity> LiveStation;
}

public readonly struct ObservedRoleBandIntel
{
    public readonly string Role;
    public readonly QualityBand Band;

    public ObservedRoleBandIntel(string role, QualityBand band)
    {
        Role = role ?? "";
        Band = band;
    }
}

public readonly struct ObservedItemIntel
{
    public readonly CultRecordRef<ItemData> Design;
    public readonly CultRecordRef<Faction> Maker;
    public readonly CultRecordRef<FactionProductData> Product;
    public readonly string LotTag;
    public readonly QualityBand Band;
    public readonly int Quantity;
    public readonly IReadOnlyList<ObservedRoleBandIntel> RoleBands;

    public ObservedItemIntel(CultRecordRef<ItemData> design, CultRecordRef<Faction> maker,
        CultRecordRef<FactionProductData> product, string lotTag, QualityBand band, int quantity,
        IReadOnlyList<ObservedRoleBandIntel> roleBands)
    {
        Design = design;
        Maker = maker;
        Product = product;
        LotTag = lotTag ?? "";
        Band = band;
        Quantity = quantity;
        RoleBands = roleBands ?? Array.Empty<ObservedRoleBandIntel>();
    }
}

public readonly struct ObservedHaulOrderIntel
{
    public readonly CultRecordRef<OrbitData> From;
    public readonly CultRecordRef<OrbitData> To;
    public readonly IReadOnlyList<CultRecordRef<ItemData>> Goods;

    public ObservedHaulOrderIntel(CultRecordRef<OrbitData> from, CultRecordRef<OrbitData> to,
        IReadOnlyList<CultRecordRef<ItemData>> goods)
    {
        From = from;
        To = to;
        Goods = goods ?? Array.Empty<CultRecordRef<ItemData>>();
    }
}

public readonly struct ObservedShipIntel
{
    public readonly CultRecordRef<ItemData> Hull;
    public readonly CultRecordRef<Faction> Faction;
    public readonly double ObservedAt;
    public readonly string Zone;
    public readonly IReadOnlyList<ObservedItemIntel> Gear;
    public readonly IReadOnlyList<ObservedItemIntel> Cargo;
    public readonly ObservedHaulOrderIntel? Haul;

    public ObservedShipIntel(CultRecordRef<ItemData> hull, CultRecordRef<Faction> faction, double observedAt, string zone,
        IReadOnlyList<ObservedItemIntel> gear, IReadOnlyList<ObservedItemIntel> cargo, ObservedHaulOrderIntel? haul)
    {
        Hull = hull;
        Faction = faction;
        ObservedAt = observedAt;
        Zone = zone ?? "";
        Gear = gear ?? Array.Empty<ObservedItemIntel>();
        Cargo = cargo ?? Array.Empty<ObservedItemIntel>();
        Haul = haul;
    }
}

public readonly struct ObservedDockedShipIntel
{
    public readonly CultRecordRef<ItemData> Hull;
    public readonly CultRecordRef<Faction> Faction;

    public ObservedDockedShipIntel(CultRecordRef<ItemData> hull, CultRecordRef<Faction> faction)
    {
        Hull = hull;
        Faction = faction;
    }
}

public readonly struct ObservedShipmentIntel
{
    public readonly double At;
    public readonly StationShipmentDirection Direction;
    public readonly CultRecordRef<ItemData> ShipHull;
    public readonly CultRecordRef<Faction> ShipFaction;
    public readonly CultRecordRef<OrbitData> From;
    public readonly CultRecordRef<OrbitData> To;
    public readonly CultRecordRef<ItemData> Good;
    public readonly string LotTag;
    public readonly QualityBand Band;
    public readonly int Quantity;

    public ObservedShipmentIntel(double at, StationShipmentDirection direction, CultRecordRef<ItemData> shipHull,
        CultRecordRef<Faction> shipFaction, CultRecordRef<OrbitData> from, CultRecordRef<OrbitData> to,
        CultRecordRef<ItemData> good, string lotTag, QualityBand band, int quantity)
    {
        At = at;
        Direction = direction;
        ShipHull = shipHull;
        ShipFaction = shipFaction;
        From = from;
        To = to;
        Good = good;
        LotTag = lotTag ?? "";
        Band = band;
        Quantity = quantity;
    }
}

public readonly struct ObservedStationIntel
{
    public readonly CultRecordRef<OrbitData> Orbit;
    public readonly CultRecordRef<ItemData> Hull;
    public readonly CultRecordRef<Faction> Faction;
    public readonly CultRecordRef<StationKindData> Kind;
    public readonly double ObservedAt;
    public readonly double? LastScannedAt;
    public readonly string Zone;
    public readonly bool HasOperationalWorkshop;
    public readonly QualityBand WorkshopQualityBand;
    public readonly bool HasRecipeFacility;
    public readonly IReadOnlyList<ObservedDockedShipIntel> DockedShips;
    public readonly IReadOnlyList<ObservedItemIntel> Offered;
    public readonly IReadOnlyList<ObservedShipmentIntel> Shipments;

    public ObservedStationIntel(CultRecordRef<OrbitData> orbit, CultRecordRef<ItemData> hull,
        CultRecordRef<Faction> faction, CultRecordRef<StationKindData> kind, double observedAt, double? lastScannedAt,
        string zone, bool hasOperationalWorkshop, QualityBand workshopQualityBand, bool hasRecipeFacility,
        IReadOnlyList<ObservedDockedShipIntel> dockedShips, IReadOnlyList<ObservedItemIntel> offered,
        IReadOnlyList<ObservedShipmentIntel> shipments)
    {
        Orbit = orbit;
        Hull = hull;
        Faction = faction;
        Kind = kind;
        ObservedAt = observedAt;
        LastScannedAt = lastScannedAt;
        Zone = zone ?? "";
        HasOperationalWorkshop = hasOperationalWorkshop;
        WorkshopQualityBand = workshopQualityBand;
        HasRecipeFacility = hasRecipeFacility;
        DockedShips = dockedShips ?? Array.Empty<ObservedDockedShipIntel>();
        Offered = offered ?? Array.Empty<ObservedItemIntel>();
        Shipments = shipments ?? Array.Empty<ObservedShipmentIntel>();
    }
}

// Observer-bounded covert supply-chain intel owned by Entity.SupplyChainIntel (persisted on EntityPack Key 31).
// Never traverses ProvenanceLedger lineage, private facility tooling/runs, or ingredient-role bays.
[MessagePackObject]
public class SupplyChainIntel
{
    public const int MaxShipRecords = 64;
    public const int MaxRecentShipments = 16;
    public const double RecentShipmentWindow = 600.0;

    [Key(0)] public List<ObservedShipRecord> Ships = new List<ObservedShipRecord>();
    [Key(1)] public Dictionary<string, ObservedStationRecord> Stations = new Dictionary<string, ObservedStationRecord>();

    [IgnoreMember] private readonly List<ObservedStationRecord> _ephemeralStations = new List<ObservedStationRecord>();

    public static string FormatLotTag(int lotId) => "lot:" + $"lot:{lotId}".StableHash().ToString("x8");

    public SupplyChainIntel Copy() => EntitySerializer.Copy(this);

    internal static CultRecordRef<T> RefOfOrDefault<T>(CultCache cache, T document) where T : class =>
        document == null || cache == null
            ? default
            : cache.TryGetHandle(document) is { } handle
                ? new CultRecordRef<T>(handle.Key)
                : default;

    internal static CultRecordRef<ItemData> HullRefOf(Entity entity)
    {
        if (entity == null) return default;
        var claimed = entity.ClaimedHull;
        if (claimed != null && entity.ItemManager?.ItemData != null && entity.ItemManager.ItemData.TryGetHandle(claimed) is { } handle)
            return new CultRecordRef<ItemData>(handle.Key);
        return entity.Hull?.Data ?? default;
    }

    internal static bool ShipmentKeyEquals(ObservedShipmentEntry a, ObservedShipmentEntry b) =>
        a != null && b != null &&
        a.At == b.At &&
        a.Direction == b.Direction &&
        string.Equals(a.ShipHull.Key.Value ?? "", b.ShipHull.Key.Value ?? "", StringComparison.Ordinal) &&
        string.Equals(a.ShipFaction.Key.Value ?? "", b.ShipFaction.Key.Value ?? "", StringComparison.Ordinal) &&
        string.Equals(a.From.Key.Value ?? "", b.From.Key.Value ?? "", StringComparison.Ordinal) &&
        string.Equals(a.To.Key.Value ?? "", b.To.Key.Value ?? "", StringComparison.Ordinal) &&
        string.Equals(a.Good.Key.Value ?? "", b.Good.Key.Value ?? "", StringComparison.Ordinal) &&
        string.Equals(a.LotTag ?? "", b.LotTag ?? "", StringComparison.Ordinal);

    internal static ObservedShipmentEntry CloneShipment(ObservedShipmentEntry e) => e == null ? null : new ObservedShipmentEntry
    {
        At = e.At,
        Direction = e.Direction,
        ShipHull = e.ShipHull,
        ShipFaction = e.ShipFaction,
        From = e.From,
        To = e.To,
        Good = e.Good,
        LotTag = e.LotTag ?? "",
        Band = e.Band,
        Quantity = e.Quantity,
        Id = e.Id ?? ""
    };

    internal void RecordShip(Entity observer, Entity subject)
    {
        if (observer == null || subject == null) return;
        PruneDeadShipRefs();

        ObservedShipRecord existing = null;
        for (var i = 0; i < Ships.Count; i++)
        {
            var candidate = Ships[i];
            if (candidate.LiveEntity != null && candidate.LiveEntity.TryGetTarget(out var live) && ReferenceEquals(live, subject))
            {
                existing = candidate;
                break;
            }
        }

        var snapshot = CaptureShip(observer, subject);
        if (existing != null)
        {
            existing.Hull = snapshot.Hull;
            existing.Faction = snapshot.Faction;
            existing.ObservedAt = snapshot.ObservedAt;
            existing.Zone = snapshot.Zone;
            existing.Gear = snapshot.Gear;
            existing.Cargo = snapshot.Cargo;
            existing.Haul = snapshot.Haul;
            return;
        }

        snapshot.LiveEntity = new WeakReference<Entity>(subject);
        Ships.Add(snapshot);
        while (Ships.Count > MaxShipRecords)
        {
            var oldestIndex = 0;
            for (var i = 1; i < Ships.Count; i++)
                if (Ships[i].ObservedAt < Ships[oldestIndex].ObservedAt)
                    oldestIndex = i;
            Ships.RemoveAt(oldestIndex);
        }
    }

    internal void RecordStation(Entity observer, OrbitalEntity station, bool fromScan)
    {
        if (observer == null || station == null) return;
        var items = observer.ItemManager;
        var now = station.Zone?.ExactTime ?? observer.Zone?.ExactTime ?? 0;

        ObservedStationRecord record;
        if (station.OrbitData.IsSet())
        {
            var orbitKey = station.OrbitData.Value;
            if (!Stations.TryGetValue(orbitKey, out record))
            {
                record = new ObservedStationRecord { Orbit = new CultRecordRef<OrbitData>(station.OrbitData) };
                Stations[orbitKey] = record;
            }
            record.LiveStation = new WeakReference<OrbitalEntity>(station);
        }
        else
        {
            PruneDeadEphemeralStations();
            record = null;
            for (var i = 0; i < _ephemeralStations.Count; i++)
            {
                var candidate = _ephemeralStations[i];
                if (candidate.LiveStation != null && candidate.LiveStation.TryGetTarget(out var live) && ReferenceEquals(live, station))
                {
                    record = candidate;
                    break;
                }
            }
            if (record == null)
            {
                record = new ObservedStationRecord { LiveStation = new WeakReference<OrbitalEntity>(station) };
                _ephemeralStations.Add(record);
            }
        }

        CaptureStation(observer, items, station, record, now, fromScan);
    }

    internal void RecordLiveShipment(StationShipmentPulse pulse, double now)
    {
        if (pulse.Station == null || pulse.Entry == null || pulse.Entry.Quantity <= 0) return;
        if (!TryGetStationRecord(pulse.Station, out var record) || !record.LastScannedAt.HasValue) return;

        ObservedShipmentEntry existing = null;
        for (var i = 0; i < record.Shipments.Count; i++)
        {
            if (ShipmentKeyEquals(record.Shipments[i], pulse.Entry))
            {
                existing = record.Shipments[i];
                break;
            }
        }

        if (existing != null)
        {
            existing.Quantity += pulse.Entry.Quantity;
            existing.Band = pulse.Entry.Band;
        }
        else
        {
            record.Shipments.Add(CloneShipment(pulse.Entry));
            while (record.Shipments.Count > MaxRecentShipments)
                record.Shipments.RemoveAt(0);
        }

        if (now > record.ObservedAt)
            record.ObservedAt = now;
    }

    public ObservedShipIntel? GetShipIntel(Entity subject)
    {
        if (subject == null) return null;
        for (var i = 0; i < Ships.Count; i++)
        {
            var record = Ships[i];
            if (record.LiveEntity != null && record.LiveEntity.TryGetTarget(out var live) && ReferenceEquals(live, subject))
                return ToShipIntel(record);
        }
        return null;
    }

    public IReadOnlyList<ObservedShipIntel> GetShips()
    {
        if (Ships.Count == 0) return Array.Empty<ObservedShipIntel>();
        var result = new ObservedShipIntel[Ships.Count];
        for (var i = 0; i < Ships.Count; i++)
            result[i] = ToShipIntel(Ships[i]);
        return Array.AsReadOnly(result);
    }

    public ObservedStationIntel? GetStationIntel(OrbitalEntity station)
    {
        if (station == null) return null;
        return TryGetStationRecord(station, out var record) ? ToStationIntel(record) : (ObservedStationIntel?) null;
    }

    public ObservedStationIntel? GetStationIntel(string orbitKey)
    {
        if (string.IsNullOrEmpty(orbitKey)) return null;
        return Stations.TryGetValue(orbitKey, out var record) ? ToStationIntel(record) : (ObservedStationIntel?) null;
    }

    public IReadOnlyList<ObservedStationIntel> GetStations()
    {
        PruneDeadEphemeralStations();
        var count = Stations.Count + _ephemeralStations.Count;
        if (count == 0) return Array.Empty<ObservedStationIntel>();
        var result = new ObservedStationIntel[count];
        var index = 0;
        foreach (var record in Stations.Values)
            result[index++] = ToStationIntel(record);
        for (var i = 0; i < _ephemeralStations.Count; i++)
            result[index++] = ToStationIntel(_ephemeralStations[i]);
        return Array.AsReadOnly(result);
    }

    private void PruneDeadShipRefs()
    {
        for (var i = 0; i < Ships.Count; i++)
        {
            var record = Ships[i];
            if (record.LiveEntity != null && !record.LiveEntity.TryGetTarget(out _))
                record.LiveEntity = null;
        }
    }

    private void PruneDeadEphemeralStations()
    {
        for (var i = _ephemeralStations.Count - 1; i >= 0; i--)
        {
            var liveRef = _ephemeralStations[i].LiveStation;
            if (liveRef == null || !liveRef.TryGetTarget(out _))
                _ephemeralStations.RemoveAt(i);
        }
    }

    private bool TryGetStationRecord(OrbitalEntity station, out ObservedStationRecord record)
    {
        if (station.OrbitData.IsSet())
            return Stations.TryGetValue(station.OrbitData.Value, out record);

        PruneDeadEphemeralStations();
        for (var i = 0; i < _ephemeralStations.Count; i++)
        {
            var candidate = _ephemeralStations[i];
            if (candidate.LiveStation != null && candidate.LiveStation.TryGetTarget(out var live) && ReferenceEquals(live, station))
            {
                record = candidate;
                return true;
            }
        }
        record = null;
        return false;
    }

    private static ObservedShipRecord CaptureShip(Entity observer, Entity subject)
    {
        var items = observer.ItemManager;
        var now = subject.Zone?.ExactTime ?? observer.Zone?.ExactTime ?? 0;

        var gear = new List<ObservedItemEntry>();
        foreach (var equipped in subject.Equipment)
        {
            if (equipped == null || equipped == subject.EquippedHull || equipped.EquippableItem == null || equipped.EquippableItem.IsDestroyed)
                continue;

            var claimed = subject.ClaimOf(equipped);
            if (!ReferenceEquals(claimed, equipped.Data))
            {
                gear.Add(new ObservedItemEntry
                {
                    Design = claimed != null ? RefOfOrDefault<ItemData>(items.ItemData, claimed) : equipped.EquippableItem.Data,
                    Quantity = 1
                });
            }
            else
            {
                gear.Add(CaptureCraftedItem(items, equipped.EquippableItem, 1));
            }
        }

        var cargo = new List<ObservedItemEntry>();
        var cargoIndex = new Dictionary<(string Design, string LotTag), int>();
        foreach (var bay in subject.CargoBays)
        {
            if (bay == null) continue;
            foreach (var item in bay.Cargo.Keys)
                MergeItemEntry(cargo, cargoIndex, CaptureItem(items, item));
        }

        ObservedHaulOrder haul = null;
        var order = subject.Haul.Key.IsSet() ? HaulRun.OrderOf(items, subject.Haul.Key) : null;
        if (order != null)
        {
            haul = new ObservedHaulOrder
            {
                From = order.From,
                To = order.To,
                Goods = order.Goods != null ? new List<CultRecordRef<ItemData>>(order.Goods) : new List<CultRecordRef<ItemData>>()
            };
        }

        return new ObservedShipRecord
        {
            Hull = HullRefOf(subject),
            Faction = observer.TryGetTelemetry(subject, out var claimedFaction)
                ? RefOfOrDefault(items.ItemData, claimedFaction)
                : default,
            ObservedAt = now,
            Zone = observer.Zone?.GalaxyZone?.Name ?? subject.Zone?.GalaxyZone?.Name ?? "",
            Gear = gear,
            Cargo = cargo,
            Haul = haul
        };
    }

    private static void CaptureStation(Entity observer, ItemManager items, OrbitalEntity station,
        ObservedStationRecord record, double now, bool fromScan)
    {
        record.Hull = HullRefOf(station);
        record.Faction = RefOfOrDefault(items.ItemData, station.Faction);
        record.Kind = station.Kind;
        record.ObservedAt = now;
        if (fromScan)
            record.LastScannedAt = now;
        record.Zone = observer.Zone?.GalaxyZone?.Name ?? station.Zone?.GalaxyZone?.Name ?? "";

        var workshop = WorkshopCommands.FindWorkshop(station);
        record.HasOperationalWorkshop = workshop != null;
        record.WorkshopQualityBand = workshop != null ? QualityBand.From(items, workshop.AssemblyQuality) : default;

        var hasRecipeFacility = false;
        foreach (var equipped in station.Equipment)
        {
            if (equipped?.EquippableItem == null || equipped.EquippableItem.IsDestroyed) continue;
            if (StationKinds.IsRecipeFacility(items.GetData(equipped.EquippableItem)))
            {
                hasRecipeFacility = true;
                break;
            }
        }
        record.HasRecipeFacility = hasRecipeFacility;

        var docked = new List<ObservedDockedShipEntry>();
        foreach (var bay in station.DockingBays)
        {
            var ship = bay?.DockedShip;
            if (ship == null) continue;
            docked.Add(new ObservedDockedShipEntry
            {
                Hull = HullRefOf(ship),
                Faction = RefOfOrDefault(items.ItemData, ship.BroadcastFaction)
            });
        }
        record.DockedShips = docked;

        var offered = new List<ObservedItemEntry>();
        var offeredIndex = new Dictionary<(string Design, string LotTag), int>();
        foreach (var (_, item) in StationServices.Offered(station))
            MergeItemEntry(offered, offeredIndex, CaptureItem(items, item));
        record.Offered = offered;

        if (fromScan)
            MergeShipments(record.Shipments, station.ReadRecentShipments(now));
    }

    private static ObservedItemEntry CaptureItem(ItemManager items, ItemInstance item)
    {
        var qty = item is ICommodityStack stack ? stack.Quantity : 1;
        if (item is CraftedItemInstance crafted)
            return CaptureCraftedItem(items, crafted, qty);
        return new ObservedItemEntry
        {
            Design = item.Data,
            Quantity = qty
        };
    }

    private static ObservedItemEntry CaptureCraftedItem(ItemManager items, CraftedItemInstance crafted, int quantity)
    {
        var lot = items.GetLot(crafted);
        var (maker, product) = items.Brand(crafted);
        var roleBands = new List<ObservedRoleBand>();
        if (lot.Roles != null)
        {
            foreach (var fill in lot.Roles)
            {
                if (fill == null || string.IsNullOrEmpty(fill.Role)) continue;
                roleBands.Add(new ObservedRoleBand
                {
                    Role = fill.Role,
                    Band = QualityBand.From(items, fill.Quality)
                });
            }
        }

        return new ObservedItemEntry
        {
            Design = crafted.Data,
            Maker = RefOfOrDefault(items.ItemData, maker),
            Product = RefOfOrDefault(items.ItemData, product),
            LotTag = FormatLotTag(crafted.Lot),
            Band = QualityBand.From(items, lot.EffectiveQuality()),
            Quantity = quantity,
            RoleBands = roleBands
        };
    }

    private static void MergeItemEntry(List<ObservedItemEntry> target,
        Dictionary<(string Design, string LotTag), int> index, ObservedItemEntry entry)
    {
        if (entry == null || entry.Quantity <= 0) return;
        var key = (entry.Design.Key.Value ?? "", entry.LotTag ?? "");
        if (index.TryGetValue(key, out var existingIdx))
        {
            target[existingIdx].Quantity += entry.Quantity;
            return;
        }
        index[key] = target.Count;
        target.Add(entry);
    }

    private static void MergeShipments(List<ObservedShipmentEntry> target, ObservedShipmentEntry[] incoming)
    {
        if (incoming == null || incoming.Length == 0) return;
        for (var i = 0; i < incoming.Length; i++)
        {
            var entry = incoming[i];
            if (entry == null || entry.Quantity <= 0) continue;
            ObservedShipmentEntry existing = null;
            for (var j = 0; j < target.Count; j++)
            {
                if (ShipmentKeyEquals(target[j], entry))
                {
                    existing = target[j];
                    break;
                }
            }
            if (existing != null)
            {
                if (entry.Quantity > existing.Quantity)
                    existing.Quantity = entry.Quantity;
                existing.Band = entry.Band;
            }
            else
            {
                target.Add(CloneShipment(entry));
            }
        }

        while (target.Count > MaxRecentShipments)
            target.RemoveAt(0);
    }

    private static ObservedItemIntel ToItemIntel(ObservedItemEntry entry)
    {
        IReadOnlyList<ObservedRoleBandIntel> roleBands = Array.Empty<ObservedRoleBandIntel>();
        if (entry.RoleBands != null && entry.RoleBands.Count > 0)
        {
            var arr = new ObservedRoleBandIntel[entry.RoleBands.Count];
            for (var i = 0; i < entry.RoleBands.Count; i++)
                arr[i] = new ObservedRoleBandIntel(entry.RoleBands[i].Role, entry.RoleBands[i].Band);
            roleBands = Array.AsReadOnly(arr);
        }
        return new ObservedItemIntel(entry.Design, entry.Maker, entry.Product, entry.LotTag, entry.Band, entry.Quantity, roleBands);
    }

    private static IReadOnlyList<ObservedItemIntel> ToItemList(List<ObservedItemEntry> entries)
    {
        if (entries == null || entries.Count == 0) return Array.Empty<ObservedItemIntel>();
        var arr = new ObservedItemIntel[entries.Count];
        for (var i = 0; i < entries.Count; i++)
            arr[i] = ToItemIntel(entries[i]);
        return Array.AsReadOnly(arr);
    }

    private static ObservedShipIntel ToShipIntel(ObservedShipRecord record)
    {
        ObservedHaulOrderIntel? haul = null;
        if (record.Haul != null)
        {
            IReadOnlyList<CultRecordRef<ItemData>> goods = record.Haul.Goods != null && record.Haul.Goods.Count > 0
                ? Array.AsReadOnly(record.Haul.Goods.ToArray())
                : Array.Empty<CultRecordRef<ItemData>>();
            haul = new ObservedHaulOrderIntel(record.Haul.From, record.Haul.To, goods);
        }
        return new ObservedShipIntel(record.Hull, record.Faction, record.ObservedAt, record.Zone,
            ToItemList(record.Gear), ToItemList(record.Cargo), haul);
    }

    private static ObservedStationIntel ToStationIntel(ObservedStationRecord record)
    {
        IReadOnlyList<ObservedDockedShipIntel> docked = Array.Empty<ObservedDockedShipIntel>();
        if (record.DockedShips != null && record.DockedShips.Count > 0)
        {
            var arr = new ObservedDockedShipIntel[record.DockedShips.Count];
            for (var i = 0; i < record.DockedShips.Count; i++)
                arr[i] = new ObservedDockedShipIntel(record.DockedShips[i].Hull, record.DockedShips[i].Faction);
            docked = Array.AsReadOnly(arr);
        }

        IReadOnlyList<ObservedShipmentIntel> shipments = Array.Empty<ObservedShipmentIntel>();
        if (record.Shipments != null && record.Shipments.Count > 0)
        {
            var arr = new ObservedShipmentIntel[record.Shipments.Count];
            for (var i = 0; i < record.Shipments.Count; i++)
            {
                var s = record.Shipments[i];
                arr[i] = new ObservedShipmentIntel(s.At, s.Direction, s.ShipHull, s.ShipFaction, s.From, s.To, s.Good,
                    s.LotTag, s.Band, s.Quantity);
            }
            shipments = Array.AsReadOnly(arr);
        }

        return new ObservedStationIntel(record.Orbit, record.Hull, record.Faction, record.Kind, record.ObservedAt,
            record.LastScannedAt, record.Zone, record.HasOperationalWorkshop, record.WorkshopQualityBand,
            record.HasRecipeFacility, docked, ToItemList(record.Offered), shipments);
    }
}
