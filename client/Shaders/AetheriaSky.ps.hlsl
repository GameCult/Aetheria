// SM 6.6 Aetheria luminous lavender/magenta nebula sky dome with subtle stars and glowing sun halo.
// Runs at Reverse-Z depth == 0.0f so only uncovered sky pixels are shaded.

struct AetheriaSkyParams
{
    row_major float4x4 InvViewProj; // 64 bytes

    float3 SunDir0;                 // 12
    float SunIntensity0;            // 4

    float3 SunColor0;               // 12
    float TimeSeconds;              // 4

    float3 SunDir1;                 // 12
    float SunIntensity1;            // 4

    float3 SunColor1;               // 12
    float SunCount;                 // 4

    float3 HorizonTint;             // 12
    float Exposure;                 // 4

    float3 MidSkyTint;              // 12
    float StarIntensity;            // 4

    float3 ZenithTint;              // 12
    float Pad0;                     // 4
};

struct SkyRoot
{
    uint ParamsSrv; // 0
};

ConstantBuffer<SkyRoot> gRoot : register(b0);

float Hash31(float3 p)
{
    p = frac(p * 0.1031f);
    p += dot(p, p.yzx + 33.33f);
    return frac((p.x + p.y) * p.z);
}

float ValueNoise3(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    f = f * f * (3.0f - 2.0f * f);

    float n000 = Hash31(i + float3(0, 0, 0));
    float n100 = Hash31(i + float3(1, 0, 0));
    float n010 = Hash31(i + float3(0, 1, 0));
    float n110 = Hash31(i + float3(1, 1, 0));
    float n001 = Hash31(i + float3(0, 0, 1));
    float n101 = Hash31(i + float3(1, 0, 1));
    float n011 = Hash31(i + float3(0, 1, 1));
    float n111 = Hash31(i + float3(1, 1, 1));

    float nx00 = lerp(n000, n100, f.x);
    float nx10 = lerp(n010, n110, f.x);
    float nx01 = lerp(n001, n101, f.x);
    float nx11 = lerp(n011, n111, f.x);
    float nxy0 = lerp(nx00, nx10, f.y);
    float nxy1 = lerp(nx01, nx11, f.y);
    return lerp(nxy0, nxy1, f.z);
}

float Fbm3(float3 p)
{
    float sum = 0.0f;
    float amp = 0.5f;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        sum += ValueNoise3(p) * amp;
        p = p * 2.07f + float3(17.1f, -9.3f, 5.7f);
        amp *= 0.5f;
    }
    return sum;
}

float3 EvalStarfield(float3 dir, float timeSec)
{
    float3 stars = 0.0f;
    // Two octaves of sparse crisp high-altitude stars.
    [unroll]
    for (int layer = 0; layer < 2; layer++)
    {
        float scale = (layer == 0) ? 140.0f : 260.0f;
        float3 p = dir * scale;
        float3 cell = floor(p);
        float3 local = frac(p) - 0.5f;
        float h = Hash31(cell + float3(layer * 31.7f, layer * 13.3f, 0.0f));
        float thresh = (layer == 0) ? 0.992f : 0.996f;
        if (h > thresh)
        {
            float3 jitter = float3(
                Hash31(cell + float3(1.7f, 2.3f, 3.1f)),
                Hash31(cell + float3(4.1f, 5.7f, 6.3f)),
                Hash31(cell + float3(7.3f, 8.9f, 9.7f))) - 0.5f;
            float dist = length(local - jitter * 0.45f);
            float core = exp(-dist * dist * (layer == 0 ? 48.0f : 72.0f));
            float bright = saturate((h - thresh) / (1.0f - thresh));
            float twinkle = 0.85f + 0.15f * sin(timeSec * (1.2f + bright * 2.5f) + h * 197.0f);
            float3 tint = lerp(float3(0.84f, 0.90f, 1.0f), float3(1.0f, 0.86f, 0.96f), Hash31(cell + 19.3f));
            stars += tint * core * (0.65f + bright * 1.4f) * twinkle;
        }
    }
    return stars;
}

float3 EvalSunGlow(float3 dir, float3 sunDir, float3 sunColor, float intensity)
{
    float sunLenSq = dot(sunDir, sunDir);
    if (sunLenSq <= 1e-8f || !isfinite(sunLenSq))
    {
        return 0.0f;
    }
    float d = dot(dir, sunDir * rsqrt(sunLenSq));
    // Core disc + tight inner aura + wide atmospheric lavender-tinted corona.
    float disc = smoothstep(0.9970f, 0.9993f, d);
    float innerHalo = pow(saturate(d), 220.0f) * 2.2f;
    float midHalo = pow(saturate(d), 26.0f) * 0.42f;
    float wideScatter = pow(saturate(d), 5.0f) * 0.14f;
    float3 coreColor = lerp(sunColor, float3(1.0f, 0.98f, 0.94f), 0.72f);
    return (coreColor * disc * 3.8f + sunColor * (innerHalo + midHalo + wideScatter)) * intensity;
}

struct PsIn
{
    float4 Position : SV_Position;
    float2 Ndc : TEXCOORD0;
};

float4 main(PsIn input) : SV_Target0
{
    StructuredBuffer<AetheriaSkyParams> paramsBuf = ResourceDescriptorHeap[gRoot.ParamsSrv];
    AetheriaSkyParams p = paramsBuf[0];

    float4 pNear = mul(float4(input.Ndc, 1.0f, 1.0f), p.InvViewProj);
    float4 pFar = mul(float4(input.Ndc, 0.01f, 1.0f), p.InvViewProj);
    float3 rayDelta = (pFar.xyz / max(pFar.w, 1e-6f)) - (pNear.xyz / max(pNear.w, 1e-6f));
    float rayLenSq = dot(rayDelta, rayDelta);
    float3 dir = (rayLenSq > 1e-8f && isfinite(rayLenSq)) ? rayDelta * rsqrt(rayLenSq) : float3(0.0f, 0.0f, 1.0f);

    // Below-horizon rays carry the luminous nebula cloud sea glow instead of hard black void.
    float elev = dir.y;
    float upFactor = saturate(elev);
    float dElev = elev - 0.03f;
    float bandFactor = exp(-(dElev * dElev) * 14.0f);

    float3 skyGrad = lerp(p.HorizonTint, p.MidSkyTint, smoothstep(-0.08f, 0.28f, elev));
    skyGrad = lerp(skyGrad, p.ZenithTint, smoothstep(0.22f, 0.92f, upFactor));

    // Below-horizon rays attenuate smoothly into a deep violet-indigo basin so VolumetricPass
    // composites its illuminated nebula cloud sea cleanly without double-brightening into whiteout.
    float aboveHorizon = smoothstep(-0.18f, 0.10f, elev);
    float belowFactor = 1.0f - smoothstep(-0.20f, 0.08f, elev);
    float3 basinColor = p.ZenithTint * 0.65f + float3(0.015f, 0.006f, 0.025f);
    skyGrad = lerp(skyGrad, basinColor, belowFactor);

    // Sweeping luminous nebula wisps across the upper dome.
    float3 wispCoord = float3(dir.x * 2.2f, dir.y * 3.4f, dir.z * 2.2f) + float3(p.TimeSeconds * 0.002f, 0.0f, -p.TimeSeconds * 0.0015f);
    float wispA = Fbm3(wispCoord);
    float wispB = Fbm3(wispCoord * 1.9f + float3(4.2f, -2.1f, 1.7f));
    float wispMask = smoothstep(0.36f, 0.80f, wispA) * (0.45f + 0.55f * wispB);
    float3 wispColor = lerp(p.MidSkyTint * 1.35f, p.HorizonTint * 1.25f, wispB);
    skyGrad += wispColor * wispMask * (0.28f + 0.36f * bandFactor) * aboveHorizon;

    // Horizon glow ribbon (attenuated below the horizon to prevent VolumetricPass whiteout).
    skyGrad += p.HorizonTint * bandFactor * 0.26f * aboveHorizon;

    // Subtle high-altitude stars above the nebula deck.
    float starFade = smoothstep(0.0f, 0.22f, elev) * (1.0f - 0.55f * wispMask);
    skyGrad += EvalStarfield(dir, p.TimeSeconds) * p.StarIntensity * starFade;

    // Glowing sun discs + corona halos matching Zone.Wells / SunData colors.
    float sunHorizonFade = smoothstep(-0.10f, 0.06f, elev);
    if (p.SunCount > 0.5f)
    {
        skyGrad += EvalSunGlow(dir, p.SunDir0, p.SunColor0, p.SunIntensity0) * sunHorizonFade;
    }
    if (p.SunCount > 1.5f)
    {
        skyGrad += EvalSunGlow(dir, p.SunDir1, p.SunColor1, p.SunIntensity1) * sunHorizonFade;
    }

    return float4(max(skyGrad, 0.0f) * p.Exposure, 1.0f);
}
