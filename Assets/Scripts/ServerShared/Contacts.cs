/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

// A ship touching a ship (aetheria-release cut sim-contact; ruling unity-presents-only-r3): the simulation owns
// contact between ships. Orbital entities (stations, turrets) sit on the orbital layer above the ship plane and floaters
// below it, so neither touches a ship (ruling aetheria-gravity:orbitals-above-floaters-below). Each hull is a disc about its centre of mass that bounds every occupied cell, and
// two discs that touch while closing along the line between their centres take the normal impulse
// j = -(1 + e)(v_rel . n) / (1/m1 + 1/m2) (ruling ship-bounce-restitution-setting): momentum is conserved, the
// result is frame-independent, and a pair that has separated is not bounced again. e is
// GameplaySettings.ContactRestitution.
// Presentations read Zone.Contacted; no Unity collision callback writes an Entity.
public readonly struct ContactEvent
{
    public readonly Entity A;
    public readonly Entity B;
    public readonly float2 Point;
    // Unit vector from A to B.
    public readonly float2 Normal;
    public readonly float ClosingSpeed;

    public ContactEvent(Entity a, Entity b, float2 point, float2 normal, float closingSpeed = 0f)
    {
        A = a;
        B = b;
        Point = point;
        Normal = normal;
        ClosingSpeed = closingSpeed;
    }
}

public static class Contacts
{
    [ThreadStatic] private static List<Ship> _shipsScratch;
    [ThreadStatic] private static List<float> _radiiScratch;

    public static float Radius(Entity e)
    {
        var shape = e.HullData.Shape;
        var com = shape.CenterOfMass;
        var coords = shape.Coordinates;
        var farSq = 0f;
        for (var i = 0; i < coords.Length; i++)
        {
            var c = coords[i];
            var dx = abs(c.x - com.x) + .5f;
            var dy = abs(c.y - com.y) + .5f;
            var dSq = dx * dx + dy * dy;
            if (dSq > farSq) farSq = dSq;
        }
        return sqrt(farSq) * e.ItemManager.GameplaySettings.SchematicCellSize;
    }

    // For each unordered pair of the zone's ships, in list order: if their discs overlap, inverse-mass-weighted
    // positional separation pushes them apart along the normal so ships cannot pass through each other (coincident
    // centres within 1e-4f fall back deterministically to +X). If closing along the normal, the impulse moves each
    // one's velocity along the normal only (the tangent components are untouched), and the contact is published.
    // Pairs resolve one after another in list order, each from the poses and velocities the earlier pairs left, so a
    // body touching two others in one tick depends on that order; the total momentum does not. A docked entity (it
    // has a Parent and takes its parent's pose) and an inactive one are not hulls in the zone.
    public static void Step(Zone zone)
    {
        var ships = _shipsScratch;
        var radii = _radiiScratch;
        _shipsScratch = null;
        _radiiScratch = null;
        if (ships == null) ships = new List<Ship>();
        if (radii == null) radii = new List<float>();
        ships.Clear();
        radii.Clear();
        try
        {
            var zoneEntities = zone.Entities;
            var entityCount = zoneEntities.Count;
            for (var i = 0; i < entityCount; i++)
            {
                if (zoneEntities[i] is Ship ship && ship.Active && ship.Parent == null)
                {
                    ships.Add(ship);
                    radii.Add(Radius(ship));
                }
            }

            var shipCount = ships.Count;
            for (var i = 0; i < shipCount; i++)
                for (var j = i + 1; j < shipCount; j++)
                {
                    var a = ships[i];
                    var b = ships[j];
                    var offset = b.Position.xz - a.Position.xz;
                    var distance = length(offset);
                    var sumRadii = radii[i] + radii[j];
                    if (distance >= sumRadii) continue;

                    var n = distance < 1e-4f ? float2(1f, 0f) : offset / distance;
                    var penetration = sumRadii - distance;
                    float shareA, shareB;
                    var positiveMasses = a.Mass > 0f && b.Mass > 0f;
                    var invMassA = 0f;
                    var invMassB = 0f;
                    var invMassSum = 0f;
                    if (positiveMasses)
                    {
                        invMassA = 1f / a.Mass;
                        invMassB = 1f / b.Mass;
                        invMassSum = invMassA + invMassB;
                        shareA = invMassA / invMassSum;
                        shareB = invMassB / invMassSum;
                    }
                    else if (a.Mass <= 0f && b.Mass <= 0f)
                    {
                        shareA = 0.5f;
                        shareB = 0.5f;
                    }
                    else
                    {
                        shareA = a.Mass <= 0f ? 1f : 0f;
                        shareB = 1f - shareA;
                    }

                    var posA = a.Position.xz - n * (penetration * shareA);
                    var posB = b.Position.xz + n * (penetration * shareB);
                    a.Position = float3(posA.x, a.RideHeight(posA), posA.y);
                    b.Position = float3(posB.x, b.RideHeight(posB), posB.y);

                    if (!positiveMasses) continue;
                    var closing = dot(n, b.Velocity - a.Velocity);
                    if (closing >= 0f) continue;

                    var impulse = -(1f + a.ItemManager.GameplaySettings.ContactRestitution) * closing / invMassSum;
                    a.Velocity -= n * (impulse * invMassA);
                    b.Velocity += n * (impulse * invMassB);
                    zone.Contacted.OnNext(new ContactEvent(a, b, a.Position.xz + n * radii[i], n, -closing));
                }
        }
        finally
        {
            ships.Clear();
            radii.Clear();
            _shipsScratch = ships;
            _radiiScratch = radii;
        }
    }
}
