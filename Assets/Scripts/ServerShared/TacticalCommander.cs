/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using CultMath;
using static CultMath.math;

public readonly struct HostileContact
{
    public readonly PilotView.ContactId Id;
    public readonly float2 PositionXZ;

    public HostileContact(PilotView.ContactId id, float2 positionXZ)
    {
        Id = id;
        PositionXZ = positionXZ;
    }
}

public readonly struct TacticalOrderDispatch
{
    public readonly FleetOrderKind Kind;
    public readonly float2 Point;
    public readonly PilotView.ContactId Target;
    public readonly int IssuedCount;
    public readonly int RefusedCount;

    public TacticalOrderDispatch(FleetOrderKind kind, float2 point, PilotView.ContactId target, int issuedCount, int refusedCount)
    {
        Kind = kind;
        Point = point;
        Target = target;
        IssuedCount = issuedCount;
        RefusedCount = refusedCount;
    }
}

// Pure simulation-side owner of tactical RTS selection, commandable-side filtering, sensor-only hostile picking,
// and FleetOrder dispatch through Zone.IssueOrder (rulings tactical-input-hands-off, observation-sensors-only).
public sealed class TacticalCommander
{
    [ThreadStatic] private static Ship[] _soloScratch;

    private readonly List<Entity> _selected = new List<Entity>();
    private readonly List<Ship> _scratchShips = new List<Ship>();
    private readonly List<OrbitalEntity> _scratchStations = new List<OrbitalEntity>();
    private readonly List<HostileContact> _scratchContacts = new List<HostileContact>();

    public IReadOnlyList<Entity> Selected => _selected;

    public void Clear() => _selected.Clear();

    public void PruneSelection(Zone zone)
    {
        if (zone == null)
        {
            _selected.Clear();
            return;
        }

        for (var i = _selected.Count - 1; i >= 0; i--)
        {
            var e = _selected[i];
            if (e == null || e.Parent != null || !zone.Entities.Contains(e))
                _selected.RemoveAt(i);
        }
    }

    public static bool TryIntersectMapPlane(float3 origin, float3 direction, float planeY, out float2 groundXZ)
    {
        groundXZ = default;
        if (!float.IsFinite(direction.y) || abs(direction.y) < 1e-5f)
            return false;

        var t = (planeY - origin.y) / direction.y;
        if (!float.IsFinite(t) || t <= 0f)
            return false;

        var hit = float2(origin.x + direction.x * t, origin.z + direction.z * t);
        if (!float.IsFinite(hit.x) || !float.IsFinite(hit.y))
            return false;

        groundXZ = hit;
        return true;
    }

    public static void CollectCommandable(Zone zone, Ship flagship, Faction playerFaction, List<Ship> ships, List<OrbitalEntity> stations)
    {
        ships?.Clear();
        stations?.Clear();
        if (zone == null) return;

        for (var i = 0; i < zone.Entities.Count; i++)
        {
            var e = zone.Entities[i];
            if (e == null || e.Parent != null) continue;

            if (e is Ship ship)
            {
                if (ReferenceEquals(ship, flagship) || ship.IsPlayerShip ||
                    (playerFaction != null && ReferenceEquals(ship.Faction, playerFaction)))
                    ships?.Add(ship);
            }
            else if (e is OrbitalEntity station)
            {
                if (playerFaction != null && ReferenceEquals(station.Faction, playerFaction))
                    stations?.Add(station);
            }
        }
    }

    public static void GetHostileContacts(Zone zone, IReadOnlyList<Ship> sideShips, List<HostileContact> into)
    {
        if (into == null) throw new ArgumentNullException(nameof(into));
        into.Clear();
        if (zone == null || sideShips == null || sideShips.Count == 0) return;

        var seen = new HashSet<PilotView.ContactId>();
        var checkedFlights = new List<Flight>();

        for (var i = 0; i < sideShips.Count; i++)
        {
            var ship = sideShips[i];
            if (ship == null) continue;

            var flight = zone.FlightOf(ship);
            if (flight == null || checkedFlights.Contains(flight)) continue;
            checkedFlights.Add(flight);

            var picture = flight.View.Picture();
            for (var p = 0; p < picture.Count; p++)
            {
                var contact = picture[p];
                var anyAccepts = false;
                for (var m = 0; m < sideShips.Count; m++)
                {
                    var member = sideShips[m];
                    if (member == null || !flight.Contains(member)) continue;
                    if (flight.View.IffOverride(member, contact) != false)
                    {
                        anyAccepts = true;
                        break;
                    }
                }

                if (!anyAccepts) continue;
                var track = flight.View.SideTrack(contact);
                if (track.HasValue && seen.Add(contact))
                    into.Add(new HostileContact(contact, track.Value.Position.xz));
            }
        }

        for (var i = 0; i < sideShips.Count; i++)
        {
            var ship = sideShips[i];
            if (ship == null || zone.FlightOf(ship) != null) continue;

            for (var e = 0; e < ship.VisibleEnemies.Count; e++)
            {
                var enemy = ship.VisibleEnemies[e];
                if (enemy == null) continue;
                var id = PilotView.Handle(enemy);
                if (!PilotView.IsVisibleToSide(sideShips, id) || PilotView.IsFriendlyOverride(ship, id))
                    continue;
                if (seen.Add(id))
                    into.Add(new HostileContact(id, enemy.Position.xz));
            }
        }
    }

    public static bool TryGetContactPosition(
        Zone zone,
        Ship orderOwner,
        PilotView.ContactId target,
        out float2 positionXZ,
        IReadOnlyList<Ship> driverMates = null)
    {
        positionXZ = default;
        if (zone == null || orderOwner == null) return false;

        var flight = zone.FlightOf(orderOwner);
        if (flight != null)
        {
            if (!flight.View.Picture().Contains(target) || flight.View.IffOverride(orderOwner, target) == false)
                return false;
            var track = flight.View.SideTrack(target);
            if (!track.HasValue) return false;
            positionXZ = track.Value.Position.xz;
            return true;
        }

        IReadOnlyList<Ship> mates;
        if (driverMates != null && driverMates.Count > 0)
        {
            mates = driverMates;
        }
        else
        {
            var solo = _soloScratch ?? (_soloScratch = new Ship[1]);
            solo[0] = orderOwner;
            mates = solo;
        }

        if (!PilotView.IsVisibleToSide(mates, target) || PilotView.IsFriendlyOverride(orderOwner, target))
            return false;

        for (var i = 0; i < mates.Count; i++)
        {
            var mate = mates[i];
            if (mate == null) continue;
            for (var e = 0; e < mate.VisibleEnemies.Count; e++)
            {
                var enemy = mate.VisibleEnemies[e];
                if (enemy != null && PilotView.Handle(enemy) == target)
                {
                    positionXZ = enemy.Position.xz;
                    return true;
                }
            }
        }

        return false;
    }

    public bool SelectAt(
        Zone zone,
        Ship flagship,
        Faction playerFaction,
        float2 screenPoint,
        float radiusPx,
        bool additive,
        Func<float3, float2?> projectToScreen,
        float planeY,
        float shipOffset,
        float orbitalOffset,
        float lead = 0f)
    {
        PruneSelection(zone);
        if (zone == null || projectToScreen == null)
        {
            if (!additive) _selected.Clear();
            return false;
        }

        CollectCommandable(zone, flagship, playerFaction, _scratchShips, _scratchStations);
        var maxDistSq = radiusPx * radiusPx;
        var bestDistSq = float.MaxValue;
        Entity best = null;

        for (var i = 0; i < _scratchShips.Count; i++)
        {
            var ship = _scratchShips[i];
            var planar = DrawAhead.Position(ship, lead).xz;
            var projected = projectToScreen(float3(planar.x, planeY + shipOffset, planar.y));
            if (!projected.HasValue) continue;
            var distSq = lengthsq(projected.Value - screenPoint);
            if (distSq <= maxDistSq && distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = ship;
            }
        }

        for (var i = 0; i < _scratchStations.Count; i++)
        {
            var station = _scratchStations[i];
            var planar = DrawAhead.Position(station, lead).xz;
            var projected = projectToScreen(float3(planar.x, planeY + orbitalOffset, planar.y));
            if (!projected.HasValue) continue;
            var distSq = lengthsq(projected.Value - screenPoint);
            if (distSq <= maxDistSq && distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = station;
            }
        }

        if (best != null)
        {
            if (additive)
            {
                if (_selected.Contains(best)) _selected.Remove(best);
                else _selected.Add(best);
            }
            else
            {
                _selected.Clear();
                _selected.Add(best);
            }
            return true;
        }

        if (!additive) _selected.Clear();
        return false;
    }

    public int SelectInRect(
        Zone zone,
        Ship flagship,
        Faction playerFaction,
        float2 cornerA,
        float2 cornerB,
        bool additive,
        Func<float3, float2?> projectToScreen,
        float planeY,
        float shipOffset,
        float orbitalOffset,
        float lead = 0f)
    {
        PruneSelection(zone);
        if (!additive) _selected.Clear();
        if (zone == null || projectToScreen == null) return 0;

        var minX = min(cornerA.x, cornerB.x);
        var maxX = max(cornerA.x, cornerB.x);
        var minY = min(cornerA.y, cornerB.y);
        var maxY = max(cornerA.y, cornerB.y);

        CollectCommandable(zone, flagship, playerFaction, _scratchShips, _scratchStations);
        var count = 0;

        for (var i = 0; i < _scratchShips.Count; i++)
        {
            var ship = _scratchShips[i];
            var planar = DrawAhead.Position(ship, lead).xz;
            var projected = projectToScreen(float3(planar.x, planeY + shipOffset, planar.y));
            if (!projected.HasValue) continue;
            var p = projected.Value;
            if (p.x >= minX && p.x <= maxX && p.y >= minY && p.y <= maxY)
            {
                if (!_selected.Contains(ship)) _selected.Add(ship);
                count++;
            }
        }

        for (var i = 0; i < _scratchStations.Count; i++)
        {
            var station = _scratchStations[i];
            var planar = DrawAhead.Position(station, lead).xz;
            var projected = projectToScreen(float3(planar.x, planeY + orbitalOffset, planar.y));
            if (!projected.HasValue) continue;
            var p = projected.Value;
            if (p.x >= minX && p.x <= maxX && p.y >= minY && p.y <= maxY)
            {
                if (!_selected.Contains(station)) _selected.Add(station);
                count++;
            }
        }

        return count;
    }

    public TacticalOrderDispatch IssueContextOrder(
        Zone zone,
        Ship flagship,
        Faction playerFaction,
        float2 screenPoint,
        float contactRadiusPx,
        float2 groundXZ,
        bool forceRetreat,
        Func<float3, float2?> projectToScreen,
        float planeY,
        float shipOffset,
        Func<Ship, bool> retreatFilter = null)
    {
        if (forceRetreat)
            return IssueRetreatOrder(zone, groundXZ, retreatFilter);

        PruneSelection(zone);
        if (zone == null)
            return new TacticalOrderDispatch(FleetOrderKind.MoveTo, groundXZ, default, 0, 0);

        HostileContact? hitContact = null;
        if (projectToScreen != null)
        {
            CollectCommandable(zone, flagship, playerFaction, _scratchShips, null);
            GetHostileContacts(zone, _scratchShips, _scratchContacts);
            var maxDistSq = contactRadiusPx * contactRadiusPx;
            var bestDistSq = float.MaxValue;
            for (var i = 0; i < _scratchContacts.Count; i++)
            {
                var contact = _scratchContacts[i];
                var projected = projectToScreen(float3(contact.PositionXZ.x, planeY + shipOffset, contact.PositionXZ.y));
                if (!projected.HasValue) continue;
                var distSq = lengthsq(projected.Value - screenPoint);
                if (distSq <= maxDistSq && distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    hitContact = contact;
                }
            }
        }

        var issued = 0;
        var refused = 0;
        if (hitContact.HasValue)
        {
            var contact = hitContact.Value;
            var order = FleetOrder.FocusFire(contact.Id);
            for (var i = 0; i < _selected.Count; i++)
            {
                if (!(_selected[i] is Ship ship)) continue;
                if (zone.IssueOrder(ship, in order)) issued++;
                else refused++;
            }
            return new TacticalOrderDispatch(FleetOrderKind.FocusFire, contact.PositionXZ, contact.Id, issued, refused);
        }
        else
        {
            var order = FleetOrder.MoveTo(groundXZ);
            for (var i = 0; i < _selected.Count; i++)
            {
                if (!(_selected[i] is Ship ship)) continue;
                if (zone.IssueOrder(ship, in order)) issued++;
                else refused++;
            }
            return new TacticalOrderDispatch(FleetOrderKind.MoveTo, groundXZ, default, issued, refused);
        }
    }

    public TacticalOrderDispatch IssueRetreatOrder(Zone zone, float2 groundXZ, Func<Ship, bool> filter = null)
    {
        PruneSelection(zone);
        if (zone == null)
            return new TacticalOrderDispatch(FleetOrderKind.Retreat, groundXZ, default, 0, 0);

        var order = FleetOrder.Retreat(groundXZ);
        var issued = 0;
        var refused = 0;
        for (var i = 0; i < _selected.Count; i++)
        {
            if (!(_selected[i] is Ship ship)) continue;
            if (filter != null && !filter(ship))
            {
                refused++;
                continue;
            }
            if (zone.IssueOrder(ship, in order)) issued++;
            else refused++;
        }
        return new TacticalOrderDispatch(FleetOrderKind.Retreat, groundXZ, default, issued, refused);
    }
}
