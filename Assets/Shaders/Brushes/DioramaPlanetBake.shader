Shader "Aetheria/DioramaPlanetBake"
{
    Properties
    {
        _TerrainBrush ("Terrain Brush", 2D) = "gray" {}
        _CraterBrush ("Crater Brush", 2D) = "gray" {}
        _RockNormalBrush ("Rock Normal Brush", 2D) = "bump" {}
        _FaceIndex ("Cubemap Face Index", Int) = 0
        _SeedOffset ("Seed Offset", Vector) = (0, 0, 0, 0)
        _MacroParams ("ContinentFreq, WarpAmp, RidgeWeight, CanyonStrength", Vector) = (2.1, 0.45, 0.35, 0.25)
        _CraterParams ("CraterFreq, CraterStrength, PolarCaps, BrushMix", Vector) = (4.2, 0.35, 0.35, 0.32)
        _MaterialParams ("SeaLevel, MetallicBias, SmoothnessBias, BiomeContrast", Vector) = (0.42, 0.12, 0.38, 1.0)
        _DeepColor ("Deep/Basin Color", Color) = (0.18, 0.22, 0.20, 1)
        _LowlandColor ("Lowland Color", Color) = (0.24, 0.42, 0.25, 1)
        _HighlandColor ("Highland Color", Color) = (0.52, 0.44, 0.34, 1)
        _PeakColor ("Peak/Polar Color", Color) = (0.86, 0.88, 0.90, 1)
        _AccentColor ("Vein/Crater Rim Accent", Color) = (0.72, 0.56, 0.36, 1)
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _TerrainBrush;
    sampler2D _CraterBrush;
    sampler2D _RockNormalBrush;

    int _FaceIndex;
    float4 _SeedOffset;
    float4 _MacroParams;
    float4 _CraterParams;
    float4 _MaterialParams;
    float4 _DeepColor;
    float4 _LowlandColor;
    float4 _HighlandColor;
    float4 _PeakColor;
    float4 _AccentColor;

    struct appdata_bake
    {
        float4 vertex : POSITION;
        float2 uv : TEXCOORD0;
    };

    struct v2f_bake
    {
        float4 vertex : SV_POSITION;
        float2 uv : TEXCOORD0;
    };

    v2f_bake vertBake(appdata_bake v)
    {
        v2f_bake o;
        o.vertex = UnityObjectToClipPos(v.vertex);
        o.uv = v.uv;
        return o;
    }

    float3 FaceUVToDir(int face, float2 uv)
    {
        float a = uv.x * 2.0 - 1.0;
        // Cubemap faces are top-down in both D3D11 and OpenGL (v=0 is top, v=1 is bottom).
        // GL.LoadOrtho() maps uv.y=0 to row 0 (top) under both D3D11 RT projection flip and OpenGL,
        // so b=+1 at uv.y=0 and b=-1 at uv.y=1 keeps all 12 cube edges seamless under texCUBE.
        float b = 1.0 - uv.y * 2.0;
        if (face == 0) return normalize(float3( 1.0,  b, -a)); // +X
        if (face == 1) return normalize(float3(-1.0,  b,  a)); // -X
        if (face == 2) return normalize(float3( a,  1.0, -b)); // +Y
        if (face == 3) return normalize(float3( a, -1.0,  b)); // -Y
        if (face == 4) return normalize(float3( a,  b,  1.0)); // +Z
        return normalize(float3(-a,  b, -1.0));                // -Z
    }

    float3 Hash33(float3 p)
    {
        p = frac(p * float3(0.1031, 0.1030, 0.0973));
        p += dot(p, p.yxz + 33.33);
        return frac((p.xxy + p.yxx) * p.zyx);
    }

    float ValueNoise3D(float3 p)
    {
        float3 i = floor(p);
        float3 f = frac(p);
        float3 u = f * f * (3.0 - 2.0 * f);

        float n000 = Hash33(i + float3(0, 0, 0)).x;
        float n100 = Hash33(i + float3(1, 0, 0)).x;
        float n010 = Hash33(i + float3(0, 1, 0)).x;
        float n110 = Hash33(i + float3(1, 1, 0)).x;
        float n001 = Hash33(i + float3(0, 0, 1)).x;
        float n101 = Hash33(i + float3(1, 0, 1)).x;
        float n011 = Hash33(i + float3(0, 1, 1)).x;
        float n111 = Hash33(i + float3(1, 1, 1)).x;

        float nx00 = lerp(n000, n100, u.x);
        float nx10 = lerp(n010, n110, u.x);
        float nx01 = lerp(n001, n101, u.x);
        float nx11 = lerp(n011, n111, u.x);

        float nxy0 = lerp(nx00, nx10, u.y);
        float nxy1 = lerp(nx01, nx11, u.y);
        return lerp(nxy0, nxy1, u.z);
    }

    float Fbm3D(float3 p)
    {
        float sum = 0.0;
        float amp = 0.5;
        float norm = 0.0;
        for (int i = 0; i < 5; i++)
        {
            sum += amp * ValueNoise3D(p);
            norm += amp;
            p = p * 2.03 + float3(17.1, 31.7, 13.4);
            amp *= 0.5;
        }
        return sum / max(norm, 1e-4);
    }

    float Ridged3D(float3 p)
    {
        float sum = 0.0;
        float amp = 0.5;
        float weight = 1.0;
        float norm = 0.0;
        for (int i = 0; i < 4; i++)
        {
            float n = 1.0 - abs(ValueNoise3D(p) * 2.0 - 1.0);
            n = n * n * weight;
            weight = saturate(n * 1.6);
            sum += n * amp;
            norm += amp;
            p = p * 2.11 + float3(9.2, 23.8, 41.3);
            amp *= 0.5;
        }
        return sum / max(norm, 1e-4);
    }

    // Returns (craterHeightDelta, rimMask) for 3D Voronoi impact craters.
    float2 CraterField3D(float3 p)
    {
        float3 cell = floor(p);
        float3 local = frac(p);
        float minDist = 8.0;
        float secondDist = 8.0;

        for (int z = -1; z <= 1; z++)
        {
            for (int y = -1; y <= 1; y++)
            {
                for (int x = -1; x <= 1; x++)
                {
                    float3 offset = float3(x, y, z);
                    float3 rnd = Hash33(cell + offset);
                    float3 diff = offset + (0.18 + 0.64 * rnd) - local;
                    float d = length(diff);
                    if (d < minDist)
                    {
                        secondDist = minDist;
                        minDist = d;
                    }
                    else if (d < secondDist)
                    {
                        secondDist = d;
                    }
                }
            }
        }

        float r = saturate(minDist / 0.58);
        float bowl = (r * r - 1.0) * smoothstep(1.0, 0.52, r);
        float rim = exp(-pow((r - 0.78) * 6.5, 2.0)) * 0.42;
        float delta = bowl * 0.65 + rim;
        return float2(delta, saturate(rim * 2.5));
    }

    float SampleTriplanarLuma(sampler2D tex, float3 p, float3 dir, float scale)
    {
        float3 w = pow(abs(dir), 4.0);
        w /= max(w.x + w.y + w.z, 1e-4);
        float sx = tex2D(tex, p.yz * scale).r;
        float sy = tex2D(tex, p.xz * scale).r;
        float sz = tex2D(tex, p.xy * scale).r;
        return sx * w.x + sy * w.y + sz * w.z;
    }

    float SampleTriplanarRockGrain(sampler2D normalTex, float3 p, float3 dir, float scale)
    {
        float3 w = pow(abs(dir), 4.0);
        w /= max(w.x + w.y + w.z, 1e-4);
        float3 nx = UnpackNormal(tex2D(normalTex, p.yz * scale));
        float3 ny = UnpackNormal(tex2D(normalTex, p.xz * scale));
        float3 nz = UnpackNormal(tex2D(normalTex, p.xy * scale));
        float gx = saturate(0.5 + (nx.x + nx.y) * 0.35);
        float gy = saturate(0.5 + (ny.x + ny.y) * 0.35);
        float gz = saturate(0.5 + (nz.x + nz.y) * 0.35);
        return gx * w.x + gy * w.y + gz * w.z;
    }

    struct PlanetSample
    {
        float3 albedo;
        float smoothness;
        float height;
        float metallic;
        float biomeMask;
        float cavityAO;
    };

    PlanetSample EvaluatePlanet(float3 dir)
    {
        float continentFreq = _MacroParams.x;
        float warpAmp = _MacroParams.y;
        float ridgeWeight = _MacroParams.z;
        float canyonStrength = _MacroParams.w;

        float craterFreq = _CraterParams.x;
        float craterStrength = _CraterParams.y;
        float polarCaps = _CraterParams.z;
        float brushMix = _CraterParams.w;

        float seaLevel = _MaterialParams.x;
        float metallicBias = _MaterialParams.y;
        float smoothnessBias = _MaterialParams.z;
        float biomeContrast = _MaterialParams.w;

        float3 seeded = dir + _SeedOffset.xyz;

        // Domain warp for bold 2-5 diorama continents/basins.
        float3 warp = float3(
            Fbm3D(seeded * (continentFreq * 0.85) + float3(1.7, 9.2, 4.3)),
            Fbm3D(seeded * (continentFreq * 0.85) + float3(8.3, 2.8, 6.1)),
            Fbm3D(seeded * (continentFreq * 0.85) + float3(4.9, 5.4, 1.2))
        ) * 2.0 - 1.0;

        float3 warpedPos = seeded + warp * warpAmp;
        float macroContinents = Fbm3D(warpedPos * continentFreq);
        float ridges = Ridged3D(warpedPos * (continentFreq * 1.9) + float3(11.3, 4.7, 7.9));
        float canyonWave = abs(Fbm3D(warpedPos * (continentFreq * 2.4) + float3(21.4, 3.1, 15.2)) * 2.0 - 1.0);
        float canyonCarve = smoothstep(0.18, 0.0, canyonWave) * canyonStrength;

        // Multi-scale craters (macro + micro).
        float2 macroCrater = CraterField3D(seeded * craterFreq + float3(3.1, 7.4, 2.6));
        float2 microCrater = CraterField3D(seeded * (craterFreq * 2.35) + float3(14.8, 5.2, 19.1));
        float craterDelta = (macroCrater.x * 0.72 + microCrater.x * 0.28) * craterStrength;
        float craterRim = saturate(macroCrater.y + microCrater.y * 0.5);

        // Seamless triplanar PBR brush detail.
        float terrainBrush = SampleTriplanarLuma(_TerrainBrush, warpedPos, dir, 1.85);
        float craterBrush = SampleTriplanarLuma(_CraterBrush, seeded, dir, 2.4);
        float rockGrain = SampleTriplanarRockGrain(_RockNormalBrush, seeded, dir, 4.0);

        float baseH = macroContinents * 0.74 + ridges * ridgeWeight * smoothstep(0.28, 0.82, macroContinents);
        baseH += (terrainBrush - 0.5) * 0.16 * brushMix;
        baseH += (craterBrush - 0.5) * 0.10 * brushMix * saturate(craterStrength + 0.25);
        baseH -= canyonCarve * smoothstep(seaLevel - 0.05, seaLevel + 0.25, baseH);
        baseH += craterDelta * smoothstep(seaLevel - 0.12, seaLevel + 0.18, baseH + 0.15);

        float height = saturate(baseH);

        // Biome & altitude bands.
        float landElev = saturate((height - seaLevel) / max(1.0 - seaLevel, 0.15));
        float moisture = Fbm3D(warpedPos * (continentFreq * 1.35) + float3(31.2, 12.6, 5.8));
        float polarMask = smoothstep(1.0 - polarCaps * 0.55, 1.0 - polarCaps * 0.12, abs(dir.y) + (moisture - 0.5) * 0.22);

        float3 col = lerp(_DeepColor.rgb, _LowlandColor.rgb, smoothstep(0.0, 0.28, landElev));
        col = lerp(col, _HighlandColor.rgb, smoothstep(0.26, 0.68, landElev));
        col = lerp(col, _PeakColor.rgb, smoothstep(0.68, 0.92, landElev));

        // Microbiome moisture & rock grain contrast.
        float microContrast = saturate(lerp(0.78, 1.22, rockGrain) * lerp(0.88, 1.12, moisture));
        col *= lerp(1.0, microContrast, 0.65 * biomeContrast);

        // Crater rims & mineral veins accent.
        float veinMask = saturate(craterRim * craterStrength * 1.4 + smoothstep(0.76, 0.94, ridges) * 0.55);
        col = lerp(col, _AccentColor.rgb, veinMask * 0.52);

        // Polar caps.
        col = lerp(col, _PeakColor.rgb * 1.06, polarMask * step(0.05, polarCaps));

        float metallic = saturate(metallicBias + veinMask * 0.35 - polarMask * 0.25);
        float smoothness = saturate(smoothnessBias + (rockGrain - 0.5) * 0.22 + polarMask * 0.28 - canyonCarve * 0.35);
        float cavityAO = saturate(0.72 + (height - macroContinents) * 1.4 - canyonCarve * 0.8 + (rockGrain - 0.5) * 0.25);

        PlanetSample s;
        s.albedo = saturate(col);
        s.smoothness = smoothness;
        s.height = height;
        s.metallic = metallic;
        s.biomeMask = saturate(landElev);
        s.cavityAO = cavityAO;
        return s;
    }

    fixed4 fragAlbedo(v2f_bake i) : SV_Target
    {
        float3 dir = FaceUVToDir(_FaceIndex, i.uv);
        PlanetSample s = EvaluatePlanet(dir);
        return fixed4(s.albedo, s.smoothness);
    }

    float4 fragDisplacement(v2f_bake i) : SV_Target
    {
        float3 dir = FaceUVToDir(_FaceIndex, i.uv);
        PlanetSample s = EvaluatePlanet(dir);
        return float4(s.height, s.metallic, s.biomeMask, s.cavityAO);
    }
    ENDCG

    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Cull Off ZWrite Off ZTest Always

        // Pass 0: Albedo (RGB) + Smoothness (A)
        Pass
        {
            Name "BakeAlbedo"
            CGPROGRAM
            #pragma vertex vertBake
            #pragma fragment fragAlbedo
            #pragma target 3.0
            ENDCG
        }

        // Pass 1: Displacement Height (R) + Metallic (G) + BiomeMask (B) + CavityAO (A)
        Pass
        {
            Name "BakeDisplacement"
            CGPROGRAM
            #pragma vertex vertBake
            #pragma fragment fragDisplacement
            #pragma target 3.0
            ENDCG
        }
    }
}
