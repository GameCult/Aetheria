/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Linq;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;

/// <summary>
/// Gentle orbital-tangent pilot for the menu showcase hero ship. Steers Ship.Command.Turn and
/// Ship.Command.Movement so the hero ship coasts smoothly around the primary sun indefinitely
/// with thrusters visibly firing and zero teleportation.
/// </summary>
public sealed class MenuOrbitPilot
{
    private readonly float _targetRadius;
    private readonly float _clockwise; // +1 for CCW, -1 for CW
    private readonly float _cruiseSpeed;

    public MenuOrbitPilot(float targetRadius, bool clockwise = false, float cruiseSpeed = 0f)
    {
        _targetRadius = max(targetRadius, 60f);
        _clockwise = clockwise ? -1f : 1f;
        _cruiseSpeed = cruiseSpeed;
    }

    public static float2 SunPosition(Zone zone)
    {
        if (zone == null) return float2.zero;
        var sun = zone.Suns().FirstOrDefault();
        if (sun != null) return zone.GetOrbitPosition(sun.BodyData.Orbit.Key);
        return zone.Wells?.Centre ?? float2.zero;
    }

    public void Step(Ship ship, Zone zone)
    {
        if (ship == null || zone == null || ship.Zone != zone || !zone.Entities.Contains(ship)) return;

        var sunPos = SunPosition(zone);
        var rel = ship.Position.xz - sunPos;
        var dist = length(rel);
        var radial = dist > 1e-4f ? rel / dist : new float2(1f, 0f);
        var tangent = new float2(-radial.y, radial.x) * _clockwise;

        var force = zone.GetForce(ship.Position.xz);
        var inwardPull = max(0f, -dot(force, radial));
        var circularSpeed = sqrt(inwardPull * max(dist, 1f));
        var targetSpeed = _cruiseSpeed > 0f ? _cruiseSpeed : clamp(max(circularSpeed, 28f), 20f, 50f);

        var radialSpeed = dot(ship.Velocity, radial);
        var radialError = _targetRadius - dist;
        var desiredRadialSpeed = clamp(
            radialError * 0.35f - radialSpeed * 0.45f,
            -targetSpeed * 0.5f,
            targetSpeed * 0.5f);
        var desiredVelocity = tangent * targetSpeed + radial * desiredRadialSpeed;

        var dv = desiredVelocity - ship.Velocity;
        var dvMag = length(dv);
        var forward = lengthsq(ship.Direction) > 1e-8f ? normalize(ship.Direction) : tangent;
        var right = forward.Rotate(ItemRotation.Clockwise);

        if (dvMag > 1.5f)
        {
            var dvDir = dv / dvMag;
            // Align nose toward delta-v so main drives supply centripetal + orbital cruise thrust cleanly.
            ship.Command.Turn = TurnCommand.Toward(dvDir);
            var align = max(0f, dot(forward, dvDir));
            var throttle = clamp(dvMag / 12f, 0.10f, 0.85f);
            ship.Command.Movement = new float2(0f, throttle * align * align);
        }
        else if (dvMag > 0.2f)
        {
            var dvDir = dv / dvMag;
            ship.Command.Turn = TurnCommand.Toward(tangent);
            var throttle = clamp(dvMag / 8f, 0.08f, 0.35f);
            ship.Command.Movement = new float2(dot(right, dvDir), dot(forward, dvDir)) * throttle;
        }
        else
        {
            ship.Command.Turn = TurnCommand.Toward(tangent);
            var align = max(0f, dot(forward, tangent));
            ship.Command.Movement = new float2(0f, 0.10f * align);
        }
    }
}
