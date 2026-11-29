using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

// The haul (aetheria-living-world:ruling:transit-depots-buy-for-onward-haul, demo-zenith-ore-depot, demo-chain-spans-the-region): which ship carries for which
// standing order (Entity.Haul), where it flies (the waypoint, derived from its hold every update), and the one dock call that moves goods:
// the hauler docks (ruling docking-is-enclosed-bays), the From station's output bays load it or the To station takes its cargo through
// StationServices.TryStorePart, and it undocks piloted. Legs join stations of one faction (seeded by RegionLegs) or the staged demo depot and
// refinery in one comms cell, and no station holds an account, so no payment moves (ruling comms-cells-are-zones). A hauler is a member of
// exactly one zone: flown by the full sim and its pilot in the player's zone, and by Fly off screen, which jumps it between zones by wormhole.
// The ship's task, orders and cargo are the ship's own; nothing here is stored.
public static class HaulRun
{
    public static HaulOrderData OrderOf(ItemManager items, CultRecordKey order) =>
        order.IsSet() ? items.ItemData.Get<HaulOrderData>(order) : null;

    // The task a ship carrying a haul order starts on, derived at every admission; null for a ship with no order or whose order is gone.
    public static HaulingTask TaskOf(Ship ship) =>
        ship.Haul.Key.IsSet() && OrderOf(ship.ItemManager, ship.Haul.Key) != null ? new HaulingTask { Order = ship.Haul.Key } : null;

    // The orbit to steer for: the To station's while the hold holds any good of the order, the From station's otherwise.
    public static CultRecordKey Leg(Ship ship, HaulOrderData order) =>
        Carried(ship, order).Any() ? order.To.Key : order.From.Key;

    public static OrbitalEntity Station(Zone zone, CultRecordKey orbit) =>
        zone.Entities.OfType<OrbitalEntity>().FirstOrDefault(station => station.OrbitData.Equals(orbit));

    // Whether a call at this station would move a unit: read-only, stored nowhere. The bay TryDock would take (the first with no docked
    // ship) must exist and hold no cargo, or TryUndock would refuse the ship its way out (finding call-ignores-undock-failure). At the From
    // station the bays its outputs land in hold a good of the order the hold has room for; at the To station the station wants a carried
    // good and has room for a unit of it.
    public static bool CanCall(Ship ship, OrbitalEntity station, HaulOrderData order)
    {
        var dock = station.DockingBays.FirstOrDefault(bay => bay.DockedShip == null);
        if (dock == null || dock.Cargo.Any()) return false;
        var orbit = station.OrbitData;
        if (orbit.Equals(order.From.Key))
            return order.Goods.Select(good => good.Key).Any(good => StationWants.OutputBays(station, good).SelectMany(bay => bay.Cargo.Keys).OfType<ICommodityStack>()
                .Any(stack => ((ItemInstance) stack).Data.Key.Equals(good) && ship.CargoBays.Any(bay => bay.TryFindSpace(stack.Split(1)))));
        if (orbit.Equals(order.To.Key))
            return Carried(ship, order).Any(stack => StationWants.Landing(station, ((ItemInstance) stack).Data.Key).Any(landing => landing.Room > 0 && landing.Bays.Any(bay => bay.TryFindSpace(stack.Split(1)))));
        return false;
    }

    // Docks at the station, loads at the From station or delivers at the To station, and undocks piloted: a ship that cannot
    // move a unit does not dock. The pilot's Call verb is the only caller (PilotApplier).
    public static void Call(Ship ship, Entity station)
    {
        var order = OrderOf(ship.ItemManager, ship.Haul.Key);
        if (order == null || !(station is OrbitalEntity depot) || !CanCall(ship, depot, order) || depot.TryDock(ship) == null) return;
        if (depot.OrbitData.Equals(order.From.Key)) StationServices.Load(depot, Goods(order), ship);
        else
            foreach (var bay in ship.CargoBays.ToArray())
                foreach (var stack in bay.Cargo.Keys.OfType<ICommodityStack>().Where(stack => Goods(order).Contains(((ItemInstance) stack).Data.Key)).ToArray())
                    StationServices.TryStorePart(bay, depot, stack);
        depot.TryUndock(ship, piloted: true);
    }


    // The GalaxyZone whose live contents hold the orbit; null when none does.
    public static GalaxyZone ZoneOf(Galaxy galaxy, CultRecordKey orbit) =>
        galaxy?.Zones.FirstOrDefault(zone => zone.Contents != null && zone.Contents.Orbits.ContainsKey(orbit));

    // Where a hauler is bound: the orbit of its leg and the hop, the next zone on the way, when that orbit is not in the ship's zone (null
    // hop: it is). Null when no zone holds the orbit or no path reaches it. Derived on every call, stored nowhere.
    public static (CultRecordKey Orbit, GalaxyZone Hop)? Waypoint(Ship ship, HaulOrderData order)
    {
        var orbit = Leg(ship, order);
        var zone = ship.Zone;
        // The ship's own zone first: the leg's orbit there is the common case and needs no search of the region.
        if (zone.Orbits.ContainsKey(orbit)) return (orbit, null);
        if (zone.Galaxy == null || zone.GalaxyZone == null) return null;
        var target = ZoneOf(zone.Galaxy, orbit);
        if (target == null || target == zone.GalaxyZone) return null;
        var path = zone.Galaxy.FindPath(zone.GalaxyZone, target);
        return path != null && path.Length > 1 ? (orbit, path[1]) : ((CultRecordKey, GalaxyZone)?) null;
    }

    // A hauler through its wormhole to `hop`, on screen: it dives, and its zone changes when the dive ends. Off screen Fly transfers
    // at once. The pilot's Jump verb is the only caller (PilotApplier).
    public static void Jump(Ship ship, GalaxyZone hop)
    {
        if (ship.WormholeAnimationInProgress || hop.Contents == null) return;
        ship.EnterWormhole(ship.Zone.WormholeTo(hop));
        ship.OnEnteredWormhole += () => Transfer(ship, hop);
    }

    // The one move between zones: the ship leaves its zone's membership (its agent and flight go with it), is placed at the new zone's
    // wormhole back to the old one and admitted piloted there, on the task its order gives it.
    private static void Transfer(Ship ship, GalaxyZone hop)
    {
        var from = ship.Zone;
        var into = hop.Contents;
        from.Remove(ship);
        ship.Deactivate();
        ship.Zone = into;
        var at = into.WormholeTo(from.GalaxyZone);
        ship.Position = float3(at.x, 0, at.y);
        into.Admit(ship, piloted: true);
    }

    // An off-screen hauler flown `seconds` of sim time: straight at its waypoint at its hull's top speed (Agent.TopSpeedOf), the same
    // speed its pilot flies on screen, then the one cargo move at a station (Call, when CanCall; otherwise it waits there) or the
    // jump at a wormhole. Position and velocity are its only writes besides Call and Jump. It stops when it waits, when a Call leaves it
    // docked, or when it has jumped into a zone that is not being advanced (`advanced`: the player's zone, `current`, where it plays the
    // exit animation and the full sim takes it over, or any zone outside the pass), whose next span flies it from there.
    public static void Fly(Ship ship, double seconds, Zone current, ICollection<Zone> advanced)
    {
        var order = OrderOf(ship.ItemManager, ship.Haul.Key);
        var speed = Agent.TopSpeedOf(ship);
        for (var steps = 0; steps < 256 && order != null && seconds > 0 && ship.Zone != null && ship.Parent == null; steps++)
        {
            var zone = ship.Zone;
            var way = Waypoint(ship, order);
            if (way == null) return;
            var (orbit, hop) = way.Value;
            var target = hop == null ? zone.GetOrbitPosition(orbit) : zone.WormholeTo(hop);
            var offset = target - ship.Position.xz;
            var distance = length(offset);
            if (distance > speed * seconds)
            {
                var direction = normalize(offset);
                ship.Position.xz += direction * (float) (speed * seconds);
                ship.Velocity = direction * speed;
                return;
            }
            seconds -= distance / speed;
            ship.Position.xz = target;
            ship.Velocity = float2.zero;
            if (hop == null)
            {
                var station = Station(zone, orbit);
                if (station == null || !CanCall(ship, station, order)) return;
                Call(ship, station);
                continue;
            }
            var origin = zone.GalaxyZone;
            if (hop.Contents == null) return;
            Transfer(ship, hop);
            if (hop.Contents == current)
            {
                var gate = hop.Contents.WormholeTo(origin);
                ship.ExitWormhole(gate, normalize(gate) * ship.ItemManager.GameplaySettings.WormholeExitVelocity);
            }
            if (!advanced.Contains(hop.Contents)) return;
        }
    }
    private static IReadOnlyCollection<CultRecordKey> Goods(HaulOrderData order) => order.Goods.Select(good => good.Key).ToArray();

    private static IEnumerable<ICommodityStack> Carried(Ship ship, HaulOrderData order)
    {
        var goods = Goods(order);
        return ship.CargoBays.SelectMany(bay => bay.Cargo.Keys).OfType<ICommodityStack>().Where(stack => goods.Contains(((ItemInstance) stack).Data.Key)).ToArray();
    }
}
