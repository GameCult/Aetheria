/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using GameCult.Caching;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;

/// <summary>
/// Pure gravity-aware navigation helper for AI pilots. Reads Zone.Wells, Zone.Orbits, and Zone.GetForce
/// without adding a second velocity integrator or artificial drag below TopSpeed:
/// - Finds the dominant enclosing gravity well and checks specific orbital energy against escape.
/// - Commands a prograde orbital spiral burn when local gravity pull exceeds forward thrust authority.
/// - Detours transit paths around deep intermediate well cores.
/// - Matches destination orbit tangent velocity within capture range on arrival.
/// </summary>
public static class OrbitalNavigation
{
    private const float GravityTrapThrustRatio = 0.85f;
    private const float CaptureRadius = 150f;
    private const float SpiralDeltaVLead = 25f;
    private const float MinCoreClearance = 40f;
    private const float CoreClearanceSofteningFactor = 2.5f;

    public readonly struct WellSample
    {
        public readonly CultRecordKey Node;
        public readonly float2 Center;
        public readonly float2 Velocity;
        public readonly float Pull;
        public readonly float Potential;
        public readonly float TargetPotential;
        public readonly float Softening;
        public readonly float PeakPull;

        public WellSample(CultRecordKey node, float2 center, float2 velocity, float pull, float potential, float targetPotential, float softening, float peakPull)
        {
            Node = node;
            Center = center;
            Velocity = velocity;
            Pull = pull;
            Potential = potential;
            TargetPotential = targetPotential;
            Softening = softening;
            PeakPull = peakPull;
        }
    }

    public static float2 DesiredVelocity(Ship ship, float2 targetPosition, float2 targetVelocity, float topSpeed, bool matchTargetVelocity)
    {
        var pos = ship.Position.xz;
        var diff = targetPosition - pos;
        var dist = length(diff);
        var dir = dist > 1e-4f
            ? diff / dist
            : (lengthsq(ship.Direction) > 1e-8f ? normalize(ship.Direction) : float2(0f, 1f));

        var zone = ship.Zone;
        var maxForwardAccel = ship.Envelope.Forward;
        if (zone == null || zone.Wells == null || zone.Wells.Terms.Count == 0 || maxForwardAccel <= 1e-4f)
            return ArrivalVelocity(dir, dist, targetVelocity, topSpeed, matchTargetVelocity);

        var terms = zone.Wells.Terms;
        var hasDominant = false;
        WellSample dominant = default;

        var hasBlocker = false;
        var blockerProj = float.PositiveInfinity;
        var blockerCenter = float2.zero;
        var blockerClearance = 0f;

        var i = 0;
        while (i < terms.Count)
        {
            var node = terms[i].Node;
            var center = node.IsSet() ? zone.GetOrbitPosition(node) : zone.Wells.Centre;
            var wellVel = node.IsSet() && zone.Orbits.TryGetValue(node, out var orbit) ? orbit.Velocity : float2.zero;
            var r = length(pos - center);
            var rTarget = length(targetPosition - center);

            var pull = 0f;
            var pot = 0f;
            var targetPot = 0f;
            var softening = 0f;
            var peakPull = 0f;

            while (i < terms.Count && terms[i].Node.Equals(node))
            {
                var term = terms[i];
                pull += term.Strength * GravityField.Pull(term.Softening, term.Inner, term.Outer, r);
                pot += term.Strength * GravityField.Potential(term.Softening, term.Inner, term.Outer, r) - term.Reference;
                targetPot += term.Strength * GravityField.Potential(term.Softening, term.Inner, term.Outer, rTarget) - term.Reference;
                if (term.Strength > 0f)
                {
                    if (term.Softening > softening) softening = term.Softening;
                    peakPull += term.Strength / (2f * max(term.Softening, 1f));
                }
                i++;
            }

            if (pull > 0f && (!hasDominant || pull > dominant.Pull))
            {
                hasDominant = true;
                dominant = new WellSample(node, center, wellVel, pull, pot, targetPot, softening, peakPull);
            }

            if (dist > 1f && node.IsSet() && peakPull > maxForwardAccel)
            {
                var clearance = max(softening * CoreClearanceSofteningFactor, MinCoreClearance);
                if (rTarget > clearance * 1.1f && r > softening * 0.5f)
                {
                    var proj = dot(center - pos, dir);
                    if (proj > 0f && proj < dist && proj < blockerProj)
                    {
                        var closest = pos + dir * proj;
                        if (length(closest - center) < clearance)
                        {
                            hasBlocker = true;
                            blockerProj = proj;
                            blockerCenter = center;
                            blockerClearance = clearance;
                        }
                    }
                }
            }
        }

        // Prograde spiral escape when gravity-trapped inside a well whose local pull exceeds forward drive authority
        // and the destination sits higher out of the well.
        if (hasDominant && dominant.Pull > maxForwardAccel * GravityTrapThrustRatio && dominant.TargetPotential > dominant.Potential)
        {
            var localForce = length(zone.GetForce(pos));
            if (localForce > maxForwardAccel * GravityTrapThrustRatio)
            {
                var relPos = pos - dominant.Center;
                var r = length(relPos);
                var relVel = ship.Velocity - dominant.Velocity;
                var specificEnergy = 0.5f * lengthsq(relVel) + dominant.Potential - dominant.TargetPotential;
                var escapeMargin = 0.05f * topSpeed * topSpeed;
                if (specificEnergy < escapeMargin)
                {
                    var radial = r > 1e-4f ? relPos / r : dir;
                    var ccw = float2(-radial.y, radial.x);
                    var vTan = dot(relVel, ccw);
                    float2 tangent;
                    if (abs(vTan) > 2f)
                        tangent = vTan >= 0f ? ccw : -ccw;
                    else
                        tangent = dot(dir, ccw) >= 0f ? ccw : -ccw;

                    var vRad = dot(relVel, radial);
                    var outwardBias = r < dominant.Softening * 1.8f ? 0.35f : (vRad < -2f ? 0.25f : 0.1f);
                    var spiralDir = normalize(tangent + radial * outwardBias);
                    var spiralSpeed = max(topSpeed, length(relVel) + SpiralDeltaVLead);
                    return dominant.Velocity + spiralDir * spiralSpeed;
                }
            }
        }

        // Core-clearance detour around a deep intermediate well between ship and destination.
        if (hasBlocker)
        {
            var perp = (pos + dir * blockerProj) - blockerCenter;
            var side = lengthsq(perp) > 1e-4f ? normalize(perp) : float2(-dir.y, dir.x);
            var waypoint = blockerCenter + side * (blockerClearance * 1.15f);
            var detourDelta = waypoint - pos;
            var detourDir = lengthsq(detourDelta) > 1e-8f ? normalize(detourDelta) : dir;
            return detourDir * topSpeed;
        }

        return ArrivalVelocity(dir, dist, targetVelocity, topSpeed, matchTargetVelocity);
    }

    private static float2 ArrivalVelocity(float2 dir, float dist, float2 targetVelocity, float topSpeed, bool matchTargetVelocity)
    {
        if (matchTargetVelocity && dist < CaptureRadius)
        {
            var approachSpeed = topSpeed * saturate(dist / CaptureRadius);
            return targetVelocity + dir * approachSpeed;
        }
        return dir * topSpeed;
    }
}
