/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using CultMath;
using static CultMath.math;

public enum MenuDioramaMode
{
    Terminus = 0,
    ProfitsRising = 1,
}

public enum MenuShipKind
{
    Tutorial = 0,
    Nibu = 1,
}

public readonly struct WipeSlice
{
    public float AnchorMinX { get; }
    public float AnchorMaxX { get; }
    public float UvX { get; }
    public float UvWidth { get; }
    public float AnchorSpan => AnchorMaxX - AnchorMinX;

    public WipeSlice(float anchorMinX, float anchorMaxX, float uvX, float uvWidth)
    {
        AnchorMinX = anchorMinX;
        AnchorMaxX = anchorMaxX;
        UvX = uvX;
        UvWidth = uvWidth;
    }
}

public readonly struct TerminusCameraPose
{
    public float3 CameraPosition { get; }
    public float3 CameraForward { get; }
    public float3 CameraUp { get; }
    public float3 CameraRight { get; }
    public float3 ShipPosition { get; }
    public float3 ShipForward { get; }
    public float3 ShipUp { get; }
    public float3 SunPosition { get; }
    public float3 PlanetoidPosition { get; }

    public TerminusCameraPose(
        float3 cameraPosition,
        float3 cameraForward,
        float3 cameraUp,
        float3 cameraRight,
        float3 shipPosition,
        float3 shipForward,
        float3 shipUp,
        float3 sunPosition,
        float3 planetoidPosition)
    {
        CameraPosition = cameraPosition;
        CameraForward = cameraForward;
        CameraUp = cameraUp;
        CameraRight = cameraRight;
        ShipPosition = shipPosition;
        ShipForward = shipForward;
        ShipUp = shipUp;
        SunPosition = sunPosition;
        PlanetoidPosition = planetoidPosition;
    }
}

public static class MenuDioramaRules
{
    public const float DefaultTerminusFovDegrees = 35f;
    public const float DefaultTerminusAspect = 16f / 9f;
    public const float DefaultTerminusNearClip = 1f;
    public const float DefaultTerminusFarClip = 1024f;
    public const float DefaultSunRadius = 35f;
    public const float DefaultShipRadius = 18f;

    public static MenuShipKind ResolveShip(bool hasReachedNibuShip) =>
        hasReachedNibuShip ? MenuShipKind.Nibu : MenuShipKind.Tutorial;

    public static MenuDioramaMode ModeForScenarioId(string scenarioId) =>
        string.Equals(scenarioId, "profits-rising", StringComparison.OrdinalIgnoreCase)
            ? MenuDioramaMode.ProfitsRising
            : MenuDioramaMode.Terminus;

    public static WipeSlice EvaluateWipe(float lerp, float exponent, bool fromRight)
    {
        float t = clamp(lerp, 0f, 1f);
        float exp = max(exponent, 0.001f);
        float edgeX = t <= 0f ? 1f : t >= 1f ? 0f : pow(1f - t, exp);
        return fromRight
            ? new WipeSlice(0f, edgeX, 0f, edgeX)
            : new WipeSlice(1f - edgeX, 1f, 1f - edgeX, edgeX);
    }

    public static TerminusCameraPose ComputeTerminusRig(
        float orbitAngleRadians,
        float fovDegrees = DefaultTerminusFovDegrees,
        float aspect = DefaultTerminusAspect,
        float nearClip = DefaultTerminusNearClip,
        float farClip = DefaultTerminusFarClip,
        float sunRadius = DefaultSunRadius,
        float shipRadius = DefaultShipRadius)
    {
        var sunPos = float3(0f, 0f, 0f);
        const float camOrbitRadius = 290f;
        const float camHeight = 76f;

        var radial = float3(cos(orbitAngleRadians), 0f, sin(orbitAngleRadians));
        var camPos = sunPos + radial * camOrbitRadius + float3(0f, camHeight, 0f);

        var toSun = normalize(sunPos - camPos);
        float sunDist = length(sunPos - camPos);
        var worldUp = float3(0f, 1f, 0f);
        var baseRight = normalize(cross(worldUp, toSun));
        var baseUp = cross(toSun, baseRight);

        // Aim camera slightly right and slightly below the sun so the sun sits on the left horizon.
        var aimTarget = sunPos + baseRight * (sunDist * 0.30f) - baseUp * (sunDist * 0.025f);
        var camForward = normalize(aimTarget - camPos);
        var camRight = normalize(cross(worldUp, camForward));
        var camUp = cross(camForward, camRight);

        float tanHalfY = tan(radians(fovDegrees * 0.5f));
        float tanHalfX = tanHalfY * aspect;

        float minShipZ = nearClip + shipRadius + 10f;
        float maxShipZ = farClip - shipRadius - 10f;
        float shipEyeZ = clamp(52f, minShipZ, maxShipZ);
        float shipEyeX = (0.72f - 0.5f) * 2f * shipEyeZ * tanHalfX;
        float shipEyeY = (0.28f - 0.5f) * 2f * shipEyeZ * tanHalfY;
        var shipPos = camPos + camForward * shipEyeZ + camRight * shipEyeX + camUp * shipEyeY;

        var shipForward = normalize(-camRight * 0.78f + camForward * 0.58f + float3(0f, 0.23f, 0f));
        var rawShipUp = normalize(worldUp + camForward * 0.12f - camRight * 0.18f);
        var shipRight = normalize(cross(rawShipUp, shipForward));
        var shipUp = cross(shipForward, shipRight);

        var planetoidPos = sunPos + baseRight * 34f - toSun * 125f + float3(0f, -8f, 0f);

        return new TerminusCameraPose(
            camPos,
            camForward,
            camUp,
            camRight,
            shipPos,
            shipForward,
            shipUp,
            sunPos,
            planetoidPos);
    }

    public static void ProjectViewport(
        float3 worldPosition,
        in TerminusCameraPose pose,
        float fovDegrees,
        float aspect,
        out float viewportX,
        out float viewportY,
        out float eyeZ)
    {
        var delta = worldPosition - pose.CameraPosition;
        eyeZ = dot(delta, pose.CameraForward);
        float eyeX = dot(delta, pose.CameraRight);
        float eyeY = dot(delta, pose.CameraUp);
        float tanHalfY = tan(radians(fovDegrees * 0.5f));
        float tanHalfX = tanHalfY * aspect;
        viewportX = 0.5f + eyeX / (2f * eyeZ * tanHalfX);
        viewportY = 0.5f + eyeY / (2f * eyeZ * tanHalfY);
    }
}
