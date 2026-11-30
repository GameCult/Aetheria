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

    // The orbit to steer for: the To station's while the hold holds a good of the order the To station would take now, the From
    // station's otherwise (empty, or holding only what To refuses: ruling leftover-unloads-at-from). A To that is not live takes the
    // order as written.
    public static CultRecordKey Leg(Ship ship, HaulOrderData order)
    {
        var carried = Carried(ship, order).ToArray();
        if (carried.Length == 0) return order.From.Key;
        var taken = Taken(ToStation(ship, order), Goods(order));
        return carried.Any(stack => taken.Contains(((ItemInstance) stack).Data.Key)) ? order.To.Key : order.From.Key;
    }

    // The order's To station wherever it stands in the region; null when no live zone holds it.
    private static OrbitalEntity ToStation(Ship ship, HaulOrderData order)
    {
        var zone = ship.Zone;
        if (zone == null) return null;
        if (!zone.Orbits.ContainsKey(order.To.Key)) zone = ZoneOf(zone.Galaxy, order.To.Key)?.Contents;
        return zone == null ? null : Station(zone, order.To.Key);
    }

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
        {
            var to = ToStation(ship, order);
            // A call here returns what the hold carries that To refuses, if the output bays have a place for a unit of it, and loads what To
            // would take, if the hold has a place for a unit of it.
            var taken = Taken(to, Goods(order));
            return Carried(ship, order).Any(stack => !taken.Contains(((ItemInstance) stack).Data.Key)
                    && StationWants.OutputBays(station, ((ItemInstance) stack).Data.Key).Any(bay => bay.TryFindSpace(stack.Split(1))))
                || taken.Any(good => StationWants.OutputBays(station, good).SelectMany(bay => bay.Cargo.Keys).OfType<ICommodityStack>()
                    .Any(stack => ((ItemInstance) stack).Data.Key.Equals(good) && ship.CargoBays.Any(bay => bay.TryFindSpace(stack.Split(1)))));
        }
        if (orbit.Equals(order.To.Key))
            return Carried(ship, order).Any(stack => StationWants.Landing(station, ((ItemInstance) stack).Data.Key).Any(landing => landing.Room > 0 && landing.Bays.Any(bay => bay.TryFindSpace(stack.Split(1)))));
        return false;
    }

    // Which of the goods the To station would take now (all of them when it is not live): StationWants.Takable, which derives what the
    // station wants once for all the goods, because this runs on every call, update and pass of every hauler.
    private static HashSet<CultRecordKey> Taken(OrbitalEntity to, IReadOnlyCollection<CultRecordKey> goods) =>
        to == null ? goods.ToHashSet() : StationWants.Takable(to, goods);
    // Docks at the station, loads at the From station or delivers at the To station, and undocks piloted: a ship that cannot
    // move a unit does not dock. At the From station it first returns what To refuses, then loads what To takes. The pilot's Call verb and
    // Fly are the callers. Returns the units moved.
    public static int Call(Ship ship, Entity station)
    {
        var order = OrderOf(ship.ItemManager, ship.Haul.Key);
        if (order == null || !(station is OrbitalEntity depot) || !CanCall(ship, depot, order) || depot.TryDock(ship) == null) return 0;
        var moved = 0;
        if (depot.OrbitData.Equals(order.From.Key))
        {
            var to = ToStation(ship, order);
            var taken = Taken(to, Goods(order));
            moved = StationServices.Return(depot, Goods(order).Where(good => !taken.Contains(good)).ToArray(), ship) + StationServices.Load(depot, taken.ToArray(), ship);
        }
        else
            foreach (var bay in ship.CargoBays.ToArray())
                foreach (var stack in bay.Cargo.Keys.OfType<ICommodityStack>().Where(stack => Goods(order).Contains(((ItemInstance) stack).Data.Key)).ToArray())
                    moved += StationServices.TryStorePart(bay, depot, stack).Sold;
        depot.TryUndock(ship, piloted: true);
        return moved;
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
        ship.EndWormholeAnimation(); // a dive or exit parked on the ship by another path (the pilot's Jump) is over: nothing may finish it in the new zone
        ship.Zone = into;
        var at = into.WormholeTo(from.GalaxyZone);
        ship.Position = float3(at.x, 0, at.y);
        into.Admit(ship, piloted: true);
    }

    // An off-screen hauler flown `seconds` of sim time, paced as the pilot paces it on screen: straight at its waypoint at its hull's top
    // speed (Agent.TopSpeedOf) plus one dive (WormholeAnimationDuration) at each jump, charged to the seconds that remain. Measured on
    // seeds 1 to 3 (18 on-screen first crossings, 150 s cap): 12 completed, 8 of them at 0.93 to 0.99 of top speed once the dive is taken
    // off, the rest slower; 2 haulers were shot by Lucent Media patrols and 4 did not finish in the cap, held by gravity wells. Then the
    // one cargo move at a station (Call, when CanCall; otherwise it waits there) or the
    // jump at a wormhole. Position and velocity are its only writes besides Call and Jump. It stops when it waits, when a Call leaves it
    // docked, or when it has jumped into a zone that is not being advanced (`advanced`: the player's zone, `current`, where it plays the
    // exit animation and the full sim takes it over, or any zone outside the pass), whose next span flies it from there. Returns the seconds
    // left, below zero when the last dive was begun with less than a dive in hand (the jump is early, never late).
    public static double Fly(Ship ship, double seconds, Zone current, ICollection<Zone> advanced)
    {
        var order = OrderOf(ship.ItemManager, ship.Haul.Key);
        var speed = Agent.TopSpeedOf(ship);
        for (var steps = 0; steps < 256 && order != null && seconds > 0 && ship.Zone != null && ship.Parent == null; steps++)
        {
            var zone = ship.Zone;
            var way = Waypoint(ship, order);
            if (way == null) return seconds;
            var (orbit, hop) = way.Value;
            var target = hop == null ? zone.GetOrbitPosition(orbit) : zone.WormholeTo(hop);
            var offset = target - ship.Position.xz;
            var distance = length(offset);
            if (distance > speed * seconds)
            {
                var direction = normalize(offset);
                ship.Position.xz += direction * (float) (speed * seconds);
                ship.Velocity = direction * speed;
                return seconds;
            }
            seconds -= distance / speed;
            ship.Position.xz = target;
            ship.Velocity = float2.zero;
            if (hop == null)
            {
                var station = Station(zone, orbit);
                if (station == null || !CanCall(ship, station, order)) return seconds;
                if (Call(ship, station) == 0) return seconds; // a call that moved nothing would repeat until the step guard
                continue;
            }
            var origin = zone.GalaxyZone;
            if (hop.Contents == null) return seconds;
            Transfer(ship, hop);
            seconds -= ship.ItemManager.GameplaySettings.WormholeAnimationDuration; // the pilot's dive, which a jump takes on screen
            if (hop.Contents == current)
            {
                var gate = hop.Contents.WormholeTo(origin);
                ship.ExitWormhole(gate, -normalize(gate) * ship.ItemManager.GameplaySettings.WormholeExitVelocity); // into the zone, not out of it
            }
            if (!advanced.Contains(hop.Contents)) return seconds;
        }
        return seconds;
    }

    private static IReadOnlyCollection<CultRecordKey> Goods(HaulOrderData order) => order.Goods.Select(good => good.Key).ToArray();

    private static IEnumerable<ICommodityStack> Carried(Ship ship, HaulOrderData order)
    {
        var goods = Goods(order);
        return ship.CargoBays.SelectMany(bay => bay.Cargo.Keys).OfType<ICommodityStack>().Where(stack => goods.Contains(((ItemInstance) stack).Data.Key)).ToArray();
    }
}
