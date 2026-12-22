/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Numerics;
using CultMath;
using GameCult.Einherjar;
using static CultMath.math;
using float2 = CultMath.float2;

// Planar XZ orbital motion model for Einherjar brains over Aetheria's Ship, Zone.Wormholes, and Zone.Obscuration.
public sealed class AetheriaEinheriMotionModel : IEinheriMotionModel
{
    public const float ObscurationLosThreshold = 0.05f;

    private readonly Ship _ship;

    public AetheriaEinheriMotionModel(Ship ship)
    {
        _ship = ship ?? throw new ArgumentNullException(nameof(ship));
    }

    public EinheriReachEstimate EstimateReach(Vector3 from, Vector3 to)
    {
        if (!IsFinite(from) || !IsFinite(to))
            return EinheriReachEstimate.Unreachable;

        var layerY = _ship.LayerHeight;
        var planarFrom = new Vector3(from.X, layerY, from.Z);
        var planarTo = new Vector3(to.X, layerY, to.Z);

        var topSpeed = Agent.TopSpeedOf(_ship);
        if (!float.IsFinite(topSpeed) || topSpeed <= 0.01f)
            topSpeed = 100f;

        var maxAccel = _ship.Envelope.Forward;
        if (!float.IsFinite(maxAccel) || maxAccel < 0f)
            maxAccel = 0f;

        var turnRate = max(_ship.Envelope.Clockwise, _ship.Envelope.CounterClockwise);
        if (!float.IsFinite(turnRate) || turnRate <= 1e-4f)
            turnRate = MathF.PI;

        var currentVel = ToVector3(_ship.Velocity, 0f);
        var currentFwd = ToVector3(SafeNormalize(_ship.Direction), 0f);

        var model = new KinematicMotionModel(
            maxSpeed: topSpeed,
            maxAccel: maxAccel,
            turnRateRadPerSec: turnRate,
            currentVelocity: currentVel,
            currentForward: currentFwd);

        return model.EstimateReach(planarFrom, planarTo);
    }

    public EinheriReachEstimate EstimateReachToZone(GalaxyZone targetZone)
    {
        if (targetZone == null)
            return EinheriReachEstimate.Unreachable;

        var zone = _ship.Zone;
        if (zone == null || zone.GalaxyZone == null)
            return EinheriReachEstimate.Unreachable;

        if (ReferenceEquals(targetZone, zone.GalaxyZone))
            return EinheriReachEstimate.Reachable(0f, riskCost: 0f, usesDiscontinuousJump: false);

        if (targetZone.Contents == null)
            return EinheriReachEstimate.Unreachable;

        if (!TryGetWormholePosition(zone, targetZone, out var gatePos2, _ship.ItemManager?.GameplaySettings?.WormholeDistanceRatio))
            return EinheriReachEstimate.Unreachable;

        var layerY = _ship.LayerHeight;
        var selfPos = new Vector3(_ship.Position.x, layerY, _ship.Position.z);
        var gatePos = new Vector3(gatePos2.x, layerY, gatePos2.y);
        var approach = EstimateReach(selfPos, gatePos);
        if (!approach.IsReachable)
            return EinheriReachEstimate.Unreachable;

        var jumpDuration = _ship.ItemManager?.GameplaySettings?.WormholeAnimationDuration ?? 4f;
        if (!float.IsFinite(jumpDuration) || jumpDuration < 0f)
            jumpDuration = 0f;

        return EinheriReachEstimate.Reachable(
            approach.EstimatedTimeSec + jumpDuration,
            riskCost: approach.RiskCost,
            usesDiscontinuousJump: true);
    }

    public static bool HasWormholes(Zone zone)
    {
        if (zone == null || zone.GalaxyZone == null)
            return false;
        return zone.Galaxy != null
            ? System.Linq.Enumerable.Any(zone.Wormholes)
            : zone.GalaxyZone.AdjacentZones.Count > 0;
    }

    public static bool TryGetWormholePosition(Zone zone, GalaxyZone targetZone, out float2 position, float? ratioOverride = null)
    {
        position = default;
        if (zone == null || zone.GalaxyZone == null || targetZone == null)
            return false;

        if (zone.Galaxy != null)
        {
            foreach (var wormhole in zone.Wormholes)
            {
                if (!wormhole.Exit && ReferenceEquals(wormhole.Target, targetZone))
                {
                    position = wormhole.Position;
                    return true;
                }
            }
            return false;
        }

        if (zone.Pack == null || !zone.GalaxyZone.AdjacentZones.Contains(targetZone))
            return false;

        var ratio = ratioOverride ?? new GameplaySettings().WormholeDistanceRatio;
        var delta = targetZone.Position - zone.GalaxyZone.Position;
        position = lengthsq(delta) > 1e-8f
            ? normalize(delta) * zone.Pack.Radius * ratio
            : float2.zero;
        return true;
    }

    public bool HasLineOfSight(Vector3 from, Vector3 to)
    {
        if (!IsFinite(from) || !IsFinite(to))
            return false;

        var zone = _ship.Zone;
        if (zone == null)
            return true;

        var through = zone.Obscuration(new float2(from.X, from.Z), new float2(to.X, to.Z));
        return float.IsFinite(through) && through >= ObscurationLosThreshold;
    }

    public static Vector3 ToVector3(float2 xz, float y = 0f) => new Vector3(xz.x, y, xz.y);

    public static Vector3 ToVector3(float3 v) => new Vector3(v.x, v.y, v.z);

    private static float2 SafeNormalize(float2 v) =>
        lengthsq(v) > 1e-8f ? normalize(v) : new float2(0f, 1f);

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
