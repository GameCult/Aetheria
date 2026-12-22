using System;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

/// <summary>
/// The global flow law: the one definition of the drift that stardust and nebula follow and that the sim knows.
/// A pure function of the zone's FlowSettings, a position, a scroll and a downhill gradient; nothing here keeps
/// a clock. Zone.Flow evaluates it at zone time. Assets/Shaders/Volumetric.cginc (globalFlow, slopeFlow) is its
/// HLSL lowering, driven by VolumeSampling.LowerFlow and pinned to it by Aetheria.EditorTools.FlowFieldParityVerify.
/// </summary>
public static class FlowField
{
    /// <summary>
    /// Unmanaged blittable snapshot of <see cref="FlowSettings"/> so Burst jobs (such as SpringSolveJob)
    /// execute the exact single-owner FlowField math without duplicating Tri3D or scroll logic.
    /// </summary>
    public readonly struct FlowParameters
    {
        public readonly float GlobalScale;
        public readonly float GlobalAmplitude;
        public readonly float GlobalScrollSpeed;
        public readonly float Period;
        public readonly float SlopeAmplitude;
        public readonly float SwirlAmplitude;

        public FlowParameters(
            float globalScale,
            float globalAmplitude,
            float globalScrollSpeed,
            float period,
            float slopeAmplitude,
            float swirlAmplitude)
        {
            GlobalScale = globalScale;
            GlobalAmplitude = globalAmplitude;
            GlobalScrollSpeed = globalScrollSpeed;
            Period = period;
            SlopeAmplitude = slopeAmplitude;
            SwirlAmplitude = swirlAmplitude;
        }

        public static FlowParameters From(FlowSettings settings) =>
            settings == null
                ? default
                : new FlowParameters(
                    settings.GlobalScale,
                    settings.GlobalAmplitude,
                    settings.GlobalScrollSpeed,
                    settings.Period,
                    settings.SlopeAmplitude,
                    settings.SwirlAmplitude);
    }

    // The second octave of the noise samples at position * Golden (Volumetric.cginc Tri3D).
    const float Golden = 1.61803398875f;

    // The scroll of the noise field, in field units: speed times zone time, for each of the two octaves, as a phase.
    // Every term of Tri3D reaches the scrolled axis through frac, so a phase is only meaningful modulo 1: the fold
    // happens here in double, where zone time is exact, and the float that reaches the shaders is in [0, 1) however
    // old the zone is. x is the first octave's phase, y the second's (the second octave's axis is scaled by Golden).
    public static float2 Scroll(FlowParameters settings, double zoneTime)
    {
        var scroll = (double) settings.GlobalScrollSpeed * zoneTime;
        return float2(Phase(scroll), Phase(scroll * Golden));
    }

    public static float2 Scroll(FlowSettings settings, double zoneTime) =>
        Scroll(FlowParameters.From(settings), zoneTime);

    // A phase in [0, 1) strictly: a double just below an integer rounds up to 1f in the cast, and 1 is 0 modulo 1.
    static float Phase(double value)
    {
        var phase = (float) frac(value);
        return phase < 1f ? phase : 0f;
    }

    // The phase of a cycle of `period` seconds at zone time, in [0, 1). The nebula's flow-advected noise cycles and
    // Stardust's particle lifetimes take their phase from here, so drift follows sim time and stops with the sim.
    public static float Cycle(double zoneTime, float period) => period == 0f ? 0f : Phase(zoneTime / period);

    // The procedural term (Volumetric.cginc globalFlow): a Tri3D field of position / scale, scrolled along y.
    // Skipped when its amplitude is zero or scale is non-positive, as the shader's FLOW_GLOBAL keyword skips it.
    // Uses System.Math.Floor/Sqrt rather than CultMath's System.MathF so Burst jobs can call Global directly.
    public static float3 Global(FlowParameters settings, float3 position, float2 scroll)
    {
        if (settings.GlobalAmplitude == 0f || settings.GlobalScale <= 0f) return default;
        var scale = settings.GlobalScale;
        var field = new float3(position.x / scale, position.y / scale, position.z / scale);
        var sample = Tri3D(
            new float3(field.x, field.y - scroll.x, field.z),
            new float3(field.x * Golden, field.y * Golden - scroll.y, field.z * Golden));
        var amp = settings.GlobalAmplitude;
        return new float3(sample.x * amp, sample.y * amp * .5f, sample.z * amp);
    }

    public static float3 Global(FlowSettings settings, float3 position, float2 scroll) =>
        Global(FlowParameters.From(settings), position, scroll);

    // The slope term (Volumetric.cginc slopeFlow): swirl around and slide along the gravity gradient.
    // `downhill` is the DOWNHILL gradient, -grad(height) in world xz. The shader's texel gradient is that same
    // vector (getUV negates the world x and z axes), and Zone.GetNormal's xz is proportional to it.
    // Skipped when both amplitudes are zero (the FLOW_SLOPE keyword), and zero for a zero gradient.
    public static float3 Slope(FlowParameters settings, float2 downhill)
    {
        if (settings.SlopeAmplitude == 0f && settings.SwirlAmplitude == 0f) return default;
        if (dot(downhill, downhill) == 0f) return default;
        var direction = normalize(downhill);
        return float3(direction.y, 0f, -direction.x) * settings.SwirlAmplitude
             + float3(direction.x, 0f, direction.y) * settings.SlopeAmplitude;
    }

    public static float3 Slope(FlowSettings settings, float2 downhill) =>
        Slope(FlowParameters.From(settings), downhill);

    public static float3 At(FlowParameters settings, float3 position, float2 scroll, float2 downhill) =>
        Global(settings, position, scroll) + Slope(settings, downhill);

    public static float3 At(FlowSettings settings, float3 position, float2 scroll, float2 downhill) =>
        At(FlowParameters.From(settings), position, scroll, downhill);

    // Volumetric.cginc tri / tri3 / Tri3D, term for term (Burst-safe: no System.MathF externs, zero-length guarded).
    static float Frac(float x) => (float)(x - Math.Floor(x));

    static float Tri(float x)
    {
        var d = Frac(x) - .5f;
        return d < 0f ? -d : d;
    }

    static float3 Tri3(float3 p) =>
        new float3(Tri(p.z + Tri(p.y)), Tri(p.z + Tri(p.x)), Tri(p.y + Tri(p.x)));

    static bool TryNormalize(float3 v, out float3 normalized)
    {
        var lenSq = v.x * v.x + v.y * v.y + v.z * v.z;
        if (lenSq <= 1e-12f)
        {
            normalized = default;
            return false;
        }
        var invLen = (float)(1.0 / Math.Sqrt(lenSq));
        normalized = new float3(v.x * invLen, v.y * invLen, v.z * invLen);
        return true;
    }

    // The two octaves' positions are given already scrolled (see Scroll).
    static float3 Tri3D(float3 p, float3 pGolden)
    {
        if (!TryNormalize(Tri3(p), out var t1) || !TryNormalize(Tri3(pGolden), out var t2))
            return default;
        return new float3(
            t1.y * t2.z - t1.z * t2.y,
            t1.z * t2.x - t1.x * t2.z,
            t1.x * t2.y - t1.y * t2.x);
    }
}
