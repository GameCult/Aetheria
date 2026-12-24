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

public readonly struct ProfitsRisingCameraPose
{
    public float3 CameraPosition { get; }
    public float3 CameraForward { get; }
    public float3 CameraUp { get; }
    public float3 CameraRight { get; }
    public float3 FocusPosition { get; }
    public float2 FadeCenter { get; }
    public float FadeStart { get; }
    public float FadeEnd { get; }
    public float HorizonViewportY { get; }

    public ProfitsRisingCameraPose(
        float3 cameraPosition,
        float3 cameraForward,
        float3 cameraUp,
        float3 cameraRight,
        float3 focusPosition,
        float2 fadeCenter,
        float fadeStart,
        float fadeEnd,
        float horizonViewportY)
    {
        CameraPosition = cameraPosition;
        CameraForward = cameraForward;
        CameraUp = cameraUp;
        CameraRight = cameraRight;
        FocusPosition = focusPosition;
        FadeCenter = fadeCenter;
        FadeStart = fadeStart;
        FadeEnd = fadeEnd;
        HorizonViewportY = horizonViewportY;
    }
}

public static class MenuDioramaRules
{
    public const float DefaultTerminusFovDegrees = 35f;
    public const float DefaultTerminusAspect = 16f / 9f;
    public const float DefaultTerminusNearClip = 1f;
    public const float DefaultTerminusFarClip = 1024f;
    public const float DefaultSunRadius = 12f;
    public const float DefaultShipRadius = 8.5f;
    public const float DefaultProfitsFovDegrees = 38f;
    public const float DefaultProfitsPitchDegrees = 14f;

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
        const float orbitRadius = 720f;
        const float shipHeight = 0f;
        const float back = 18f;
        const float outDist = 48f;
        const float up = 7.5f;
        const float aimSvx = 0.72f;
        const float aimSvy = 0.27f;

        var worldUp = float3(0f, 1f, 0f);
        var radial = float3(cos(orbitAngleRadians), 0f, sin(orbitAngleRadians));
        var shipForward = float3(-sin(orbitAngleRadians), 0f, cos(orbitAngleRadians));
        var shipUp = worldUp;
        var shipPos = sunPos + radial * orbitRadius + float3(0f, shipHeight, 0f);
        var camPos = shipPos - shipForward * back + radial * outDist + worldUp * up;

        float tanHalfY = tan(radians(fovDegrees * 0.5f));
        float tanHalfX = tanHalfY * aspect;
        float ux = (aimSvx - 0.5f) * 2f * tanHalfX;
        float uy = (aimSvy - 0.5f) * 2f * tanHalfY;

        var d = shipPos - camPos;
        float dLen = length(d);
        float minShipZ = nearClip + shipRadius + 10f;
        float maxShipZ = farClip - shipRadius - 10f;
        float eyeZ = clamp(dLen / sqrt(1f + ux * ux + uy * uy), minShipZ, maxShipZ);
        float uyDenom = sqrt(1f + uy * uy);
        float s = clamp(d.y / (eyeZ * uyDenom), -1f, 1f);
        float el = asin(s) - atan2(uy, 1f);
        float cosEl = cos(el);
        float sinEl = sin(el);

        var dXZ = float3(d.x, 0f, d.z);
        float dXZLen = length(dXZ);
        var u = dXZLen > 1e-6f ? dXZ / dXZLen : float3(-radial.x, 0f, -radial.z);
        var uRight = cross(worldUp, u);
        float cFwd = cosEl - uy * sinEl;
        float cRight = ux;
        var h = normalize(cFwd * u - cRight * uRight);

        var camForward = normalize(float3(h.x * cosEl, sinEl, h.z * cosEl));
        var camRight = normalize(cross(worldUp, camForward));
        var camUp = cross(camForward, camRight);

        float az = radians(16f);
        float elP = radians(5.5f);
        const float planetoidDist = 620f;
        var planetoidDir = camForward * (cos(elP) * cos(az)) + camRight * (cos(elP) * sin(az)) + camUp * sin(elP);
        var planetoidPos = camPos + planetoidDir * planetoidDist;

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

    public static float HorizonViewportY(float pitchDegrees, float fovDegrees)
    {
        float tanHalfY = tan(radians(fovDegrees * 0.5f));
        return 0.5f + tan(radians(pitchDegrees)) / (2f * tanHalfY);
    }

    public static ProfitsRisingCameraPose ComputeProfitsRisingCamera(
        float populatedRadius,
        float maxWellDepth,
        float time,
        float fovDegrees = DefaultProfitsFovDegrees,
        float aspect = DefaultTerminusAspect,
        float pitchDegrees = DefaultProfitsPitchDegrees)
    {
        float viewRadius = clamp(populatedRadius, 900f, 2200f);
        float dist = 1.12f * viewRadius;
        float fadeStart = 0.50f * viewRadius;
        float fadeEnd = 0.87f * viewRadius;

        float pitchRad = radians(pitchDegrees);
        float yawRad = -0.32f + time * 0.025f;
        var worldUp = float3(0f, 1f, 0f);
        var fwdXZ = float3(sin(yawRad), 0f, cos(yawRad));
        var camRight = normalize(cross(worldUp, fwdXZ));
        var camForward = normalize(fwdXZ * cos(pitchRad) - worldUp * sin(pitchRad));
        var camUp = cross(camForward, camRight);

        // Shift focus slightly left so the zone frames right of the left Properties menu column.
        var focus = -camRight * (viewRadius * 0.22f);
        var camPos = focus - camForward * dist;
        var fadeCenter = float2(0f, 0f);
        float horizonVy = HorizonViewportY(pitchDegrees, fovDegrees);

        return new ProfitsRisingCameraPose(
            camPos,
            camForward,
            camUp,
            camRight,
            focus,
            fadeCenter,
            fadeStart,
            fadeEnd,
            horizonVy);
    }

    public static int ScoreShowcaseZone(int suns, int nonBeltPlanets, int belts, int stations, int ships)
    {
        int score = 0;
        if (suns > 0) score += 20;
        score += min(nonBeltPlanets, 8) * 10;
        score += min(belts, 4) * 18;
        score += min(stations, 4) * 12;
        score += min(ships, 6) * 8;
        if (belts > 0 && nonBeltPlanets >= 2) score += 15;
        return score;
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
        ProjectViewport(
            worldPosition,
            pose.CameraPosition,
            pose.CameraForward,
            pose.CameraUp,
            pose.CameraRight,
            fovDegrees,
            aspect,
            out viewportX,
            out viewportY,
            out eyeZ);
    }

    public static void ProjectViewport(
        float3 worldPosition,
        in ProfitsRisingCameraPose pose,
        float fovDegrees,
        float aspect,
        out float viewportX,
        out float viewportY,
        out float eyeZ)
    {
        ProjectViewport(
            worldPosition,
            pose.CameraPosition,
            pose.CameraForward,
            pose.CameraUp,
            pose.CameraRight,
            fovDegrees,
            aspect,
            out viewportX,
            out viewportY,
            out eyeZ);
    }

    private static void ProjectViewport(
        float3 worldPosition,
        float3 cameraPosition,
        float3 cameraForward,
        float3 cameraUp,
        float3 cameraRight,
        float fovDegrees,
        float aspect,
        out float viewportX,
        out float viewportY,
        out float eyeZ)
    {
        var delta = worldPosition - cameraPosition;
        eyeZ = dot(delta, cameraForward);
        float eyeX = dot(delta, cameraRight);
        float eyeY = dot(delta, cameraUp);
        float tanHalfY = tan(radians(fovDegrees * 0.5f));
        float tanHalfX = tanHalfY * aspect;
        viewportX = 0.5f + eyeX / (2f * eyeZ * tanHalfX);
        viewportY = 0.5f + eyeY / (2f * eyeZ * tanHalfY);
    }
}
