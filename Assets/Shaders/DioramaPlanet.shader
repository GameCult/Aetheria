Shader "Aetheria/DioramaPlanet"
{
    Properties
    {
        _Color ("Tint", Color) = (1,1,1,1)
        _AlbedoCube ("Albedo (RGB) Smoothness (A)", CUBE) = "gray" {}
        _DisplacementCube ("Height (R) Metallic (G) Mask (B) AO (A)", CUBE) = "gray" {}
        _TessEdgeLength ("Tessellation Edge Length (px)", Range(4, 64)) = 16
        _TessMax ("Max Tessellation Factor", Range(1, 32)) = 16
        _DisplacementStrength ("Displacement Strength", Range(0, 0.35)) = 0.12
        _NormalStrength ("Normal Strength", Range(0, 6)) = 2.2
        _NormalSampleStep ("Normal Sample Step", Range(0.001, 0.03)) = 0.006
        _SeaLevel ("Sea Level", Range(0, 1)) = 0.42
        _OceanPresence ("Ocean Presence", Range(0, 1)) = 1.0
        _OceanDepthRange ("Ocean Depth Range", Range(0.02, 0.5)) = 0.18
        _OceanShallowColor ("Ocean Shallow Color", Color) = (0.14, 0.56, 0.62, 1)
        _OceanDeepColor ("Ocean Deep Color", Color) = (0.04, 0.16, 0.32, 1)
        _OceanSmoothness ("Ocean Smoothness", Range(0, 1)) = 0.84
        _RimColor ("Atmosphere Rim Color", Color) = (0.45, 0.72, 1.0, 1)
        _RimPower ("Atmosphere Rim Power", Range(1, 8)) = 3.2
        _RimIntensity ("Atmosphere Rim Intensity", Range(0, 2)) = 0.42
    }

    SubShader
    {
        Tags { "RenderType"="Opaque" }
        LOD 300

        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows addshadow vertex:disp tessellate:tessEdge
        #pragma target 4.6
        #include "UnityCG.cginc"

        struct appdata
        {
            float4 vertex : POSITION;
            float4 tangent : TANGENT;
            float3 normal : NORMAL;
            float4 texcoord : TEXCOORD0;
            float4 texcoord1 : TEXCOORD1;
            float4 texcoord2 : TEXCOORD2;
        };

        samplerCUBE _AlbedoCube;
        samplerCUBE _DisplacementCube;

        fixed4 _Color;
        float _TessEdgeLength;
        float _TessMax;
        float _DisplacementStrength;
        float _NormalStrength;
        float _NormalSampleStep;
        float _SeaLevel;
        float _OceanPresence;
        float _OceanDepthRange;
        fixed4 _OceanShallowColor;
        fixed4 _OceanDeepColor;
        half _OceanSmoothness;
        fixed4 _RimColor;
        half _RimPower;
        half _RimIntensity;

        float TessEdgeFactor(float3 w0, float3 w1)
        {
            float edgeLen = distance(w0, w1);
            float3 edgeCenter = (w0 + w1) * 0.5;
            float viewDist = max(distance(edgeCenter, _WorldSpaceCameraPos), 0.001);
            float factor = edgeLen * _ScreenParams.y / (max(_TessEdgeLength, 1.0) * viewDist);
            return clamp(factor, 1.0, _TessMax);
        }

        float4 tessEdge(appdata v0, appdata v1, appdata v2)
        {
            // Symmetric edge factors on unit-normalized sphere positions keep cubesphere seams crack-free.
            float3 p0 = mul(unity_ObjectToWorld, float4(normalize(v0.vertex.xyz), 1.0)).xyz;
            float3 p1 = mul(unity_ObjectToWorld, float4(normalize(v1.vertex.xyz), 1.0)).xyz;
            float3 p2 = mul(unity_ObjectToWorld, float4(normalize(v2.vertex.xyz), 1.0)).xyz;

            float4 tess;
            tess.x = TessEdgeFactor(p1, p2);
            tess.y = TessEdgeFactor(p2, p0);
            tess.z = TessEdgeFactor(p0, p1);
            tess.w = (tess.x + tess.y + tess.z) / 3.0;
            return tess;
        }

        void disp(inout appdata v)
        {
            float3 dir = normalize(v.vertex.xyz);
            float4 dispSample = texCUBElod(_DisplacementCube, float4(dir, 0.0));
            float h = dispSample.r;
            float effectiveH = lerp(h, max(h, _SeaLevel), _OceanPresence);
            float radius = 1.0 + (effectiveH - _SeaLevel) * _DisplacementStrength;

            v.vertex.xyz = dir * radius;
            v.normal = dir;

            // Keep tangent orthonormal to sphere normal so tangent-space normal reconstruction is exact.
            float3 rawT = v.tangent.xyz;
            if (dot(rawT, rawT) < 1e-4)
            {
                rawT = abs(dir.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
                v.tangent.w = 1.0;
            }
            v.tangent.xyz = normalize(rawT - dir * dot(rawT, dir));
        }

        struct Input
        {
            float3 worldPos;
            float3 viewDir;
            float3 worldNormal;
            INTERNAL_DATA
        };

        float SampleSurfaceHeight(float3 dir)
        {
            float h = texCUBE(_DisplacementCube, dir).r;
            return lerp(h, max(h, _SeaLevel), _OceanPresence);
        }

        void surf(Input IN, inout SurfaceOutputStandard o)
        {
            float3 objPos = mul(unity_WorldToObject, float4(IN.worldPos, 1.0)).xyz;
            float3 dir = normalize(objPos);

            float4 albedoSample = texCUBE(_AlbedoCube, dir);
            float4 dispSample = texCUBE(_DisplacementCube, dir);

            float rawHeight = dispSample.r;
            float metallic = dispSample.g;
            float cavityAO = saturate(dispSample.a);

            // 3D tangent-plane finite differences strictly along unit sphere direction (zero cube seam derivatives).
            float3 refAxis = abs(dir.y) < 0.98 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
            float3 tAxis = normalize(cross(refAxis, dir));
            float3 bAxis = cross(dir, tAxis);
            float eps = _NormalSampleStep;

            float hPosT = SampleSurfaceHeight(normalize(dir + tAxis * eps));
            float hNegT = SampleSurfaceHeight(normalize(dir - tAxis * eps));
            float hPosB = SampleSurfaceHeight(normalize(dir + bAxis * eps));
            float hNegB = SampleSurfaceHeight(normalize(dir - bAxis * eps));

            float slopeScale = (_DisplacementStrength * _NormalStrength) / max(2.0 * eps, 1e-4);
            float dhdt = (hPosT - hNegT) * slopeScale;
            float dhdb = (hPosB - hNegB) * slopeScale;
            float3 nObj = normalize(dir - tAxis * dhdt - bAxis * dhdb);

            // Shallow diorama ocean shell when height sits below _SeaLevel.
            float waterMask = _OceanPresence * smoothstep(_SeaLevel + 0.012, _SeaLevel - 0.008, rawHeight);
            float depth = saturate((_SeaLevel - rawHeight) / max(_OceanDepthRange, 0.01));
            float shoreFoam = smoothstep(0.08, 0.0, depth) * waterMask * 0.45;
            fixed3 oceanColor = lerp(_OceanShallowColor.rgb, _OceanDeepColor.rgb, pow(depth, 0.65));
            oceanColor = lerp(oceanColor, fixed3(0.86, 0.94, 0.97), shoreFoam);

            // Ocean surface stays smoothly spherical with subtle micro-ripple.
            nObj = normalize(lerp(nObj, dir, waterMask * 0.92));

            // Project seamless world-space normal into the face's exact interpolated TBN so face tangents cancel out.
            float3 nWorld = normalize(UnityObjectToWorldNormal(nObj));
            float3 wT = normalize(WorldNormalVector(IN, float3(1.0, 0.0, 0.0)));
            float3 wB = normalize(WorldNormalVector(IN, float3(0.0, 1.0, 0.0)));
            float3 wN = normalize(WorldNormalVector(IN, float3(0.0, 0.0, 1.0)));
            o.Normal = normalize(float3(dot(nWorld, wT), dot(nWorld, wB), dot(nWorld, wN)));

            fixed3 landAlbedo = albedoSample.rgb * _Color.rgb;
            o.Albedo = lerp(landAlbedo, oceanColor, waterMask);
            o.Metallic = lerp(metallic, 0.04, waterMask);
            o.Smoothness = lerp(albedoSample.a, _OceanSmoothness, waterMask);
            o.Occlusion = lerp(lerp(0.45, 1.0, cavityAO), 1.0, waterMask);

            float ndotv = saturate(dot(o.Normal, normalize(IN.viewDir)));
            float rim = pow(1.0 - ndotv, _RimPower) * _RimIntensity;
            o.Emission = _RimColor.rgb * rim;
            o.Alpha = 1.0;
        }
        ENDCG
    }

    FallBack "Standard"
}
