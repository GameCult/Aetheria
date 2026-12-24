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
        var radialSpeed = dot(ship.Velocity, radial);
        var tangentSpeed = dot(ship.Velocity, tangent);

        // Gentle Keplerian speed-matching: let gravity curve the orbit naturally while matching
        // circular orbital speed along the tangent so the nose never crabs sideways.
        var radiusBias = clamp((_targetRadius - dist) * 0.08f - radialSpeed * 0.25f, -2.5f, 2.5f);
        var targetSpeed = _cruiseSpeed > 0f ? _cruiseSpeed : clamp(circularSpeed + radiusBias, 12f, 40f);

        var forward = lengthsq(ship.Direction) > 1e-8f ? normalize(ship.Direction) : tangent;
        var right = forward.Rotate(ItemRotation.Clockwise);

        var velSq = lengthsq(ship.Velocity);
        var desiredFacing = velSq > 4f
            ? normalize(tangent * 0.85f + (ship.Velocity / sqrt(velSq)) * 0.15f)
            : tangent;

        var headingErr = dot(desiredFacing, right);
        var omega = (_clockwise * tangentSpeed) / max(dist, 1f);
        var yawDemand = -omega + headingErr * 4f;
        var maxYawRate = yawDemand >= 0f ? max(ship.Envelope.Clockwise, 1f) : max(ship.Envelope.CounterClockwise, 1f);
        ship.Command.Turn = TurnCommand.OfRate(clamp(yawDemand / maxYawRate, -1f, 1f));

        var speedError = targetSpeed - tangentSpeed;
        var forwardCmd = speedError > 0f
            ? (tangentSpeed < 1f ? 1f : clamp(speedError / 4f, 0.02f, 1f))
            : 0f;
        ship.Command.Movement = new float2(0f, forwardCmd);
    }
}
