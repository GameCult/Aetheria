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
        _NebulaLightStrength ("Nebula Light Strength", Range(0, 20)) = 10.0
    }

    SubShader
    {
        Tags { "RenderType"="Opaque" }
        LOD 300

        CGINCLUDE
        #include "UnityCG.cginc"
        #include "UnityPBSLighting.cginc"
        #include "AutoLight.cginc"
        #if !defined(UNITY_PASS_SHADOWCASTER)
        #include "Volumetric.cginc"
        #endif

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
        half _NebulaLightStrength;

        struct AppData
        {
            float4 vertex : POSITION;
        };

        struct ControlPoint
        {
            float4 vertex : INTERNALTESSPOS;
        };

        struct TessFactors
        {
            float Edges[4] : SV_TessFactor;
            float Inside[2] : SV_InsideTessFactor;
        };

        struct DomainVertInput
        {
            float4 vertex;
            float3 normal;
        };

        ControlPoint vertTess(AppData v)
        {
            ControlPoint cp;
            cp.vertex = v.vertex;
            return cp;
        }

        float TessEdgeFactor(float3 w0, float3 w1)
        {
            float edgeLen = distance(w0, w1);
            float3 edgeCenter = (w0 + w1) * 0.5;
            float viewDist = max(distance(edgeCenter, _WorldSpaceCameraPos), 0.001);
            float factor = edgeLen * _ScreenParams.y / (max(_TessEdgeLength, 1.0) * viewDist);
            return clamp(factor, 1.0, _TessMax);
        }

        TessFactors patchConst(InputPatch<ControlPoint, 4> patch)
        {
            // Symmetric edge factors on unit-normalized sphere positions keep cubesphere seams crack-free.
            float3 p0 = mul(unity_ObjectToWorld, float4(normalize(patch[0].vertex.xyz), 1.0)).xyz;
            float3 p1 = mul(unity_ObjectToWorld, float4(normalize(patch[1].vertex.xyz), 1.0)).xyz;
            float3 p2 = mul(unity_ObjectToWorld, float4(normalize(patch[2].vertex.xyz), 1.0)).xyz;
            float3 p3 = mul(unity_ObjectToWorld, float4(normalize(patch[3].vertex.xyz), 1.0)).xyz;

            TessFactors f;
            f.Edges[0] = TessEdgeFactor(p0, p3); // u = 0
            f.Edges[1] = TessEdgeFactor(p0, p1); // v = 0
            f.Edges[2] = TessEdgeFactor(p1, p2); // u = 1
            f.Edges[3] = TessEdgeFactor(p2, p3); // v = 1
            f.Inside[0] = 0.5 * (f.Edges[1] + f.Edges[3]);
            f.Inside[1] = 0.5 * (f.Edges[0] + f.Edges[2]);
            return f;
        }

        [UNITY_domain("quad")]
        [UNITY_partitioning("fractional_even")]
        [UNITY_outputtopology("triangle_cw")]
        [UNITY_outputcontrolpoints(4)]
        [UNITY_patchconstantfunc("patchConst")]
        ControlPoint hullMain(InputPatch<ControlPoint, 4> patch, uint id : SV_OutputControlPointID)
        {
            return patch[id];
        }

        float3 EvalQuadDir(OutputPatch<ControlPoint, 4> patch, float2 uv)
        {
            float3 p0 = normalize(patch[0].vertex.xyz);
            float3 p1 = normalize(patch[1].vertex.xyz);
            float3 p2 = normalize(patch[2].vertex.xyz);
            float3 p3 = normalize(patch[3].vertex.xyz);
            float3 pos = lerp(lerp(p0, p1, uv.x), lerp(p3, p2, uv.x), uv.y);
            return normalize(pos);
        }

        float3 DisplaceObjectPos(float3 dir)
        {
            float h = texCUBElod(_DisplacementCube, float4(dir, 0.0)).r;
            float effectiveH = lerp(h, max(h, _SeaLevel), _OceanPresence);
            float radius = 1.0 + (effectiveH - _SeaLevel) * _DisplacementStrength;
            return dir * radius;
        }

        #if !defined(UNITY_PASS_SHADOWCASTER)
        struct v2f
        {
            float4 pos : SV_POSITION;
            float3 worldPos : TEXCOORD0;
            float3 objDir : TEXCOORD1;
            half3 sh : TEXCOORD2;
            UNITY_SHADOW_COORDS(3)
            UNITY_FOG_COORDS(4)
        };

        [UNITY_domain("quad")]
        v2f domainMain(
            TessFactors factors,
            OutputPatch<ControlPoint, 4> patch,
            float2 uv : SV_DomainLocation)
        {
            float3 dir = EvalQuadDir(patch, uv);
            float3 objPos = DisplaceObjectPos(dir);

            DomainVertInput v;
            v.vertex = float4(objPos, 1.0);
            v.normal = dir;

            v2f o;
            UNITY_INITIALIZE_OUTPUT(v2f, o);
            o.pos = UnityObjectToClipPos(v.vertex);
            o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
            o.objDir = dir;

            float3 worldNormal = UnityObjectToWorldNormal(dir);
            #if UNITY_SHOULD_SAMPLE_SH
                o.sh = ShadeSHPerVertex(worldNormal, 0);
                #ifdef VERTEXLIGHT_ON
                    o.sh += Shade4PointLights(
                        unity_4LightPosX0, unity_4LightPosY0, unity_4LightPosZ0,
                        unity_LightColor[0].rgb, unity_LightColor[1].rgb, unity_LightColor[2].rgb, unity_LightColor[3].rgb,
                        unity_4LightAtten0, o.worldPos, worldNormal);
                #endif
            #else
                o.sh = 0;
            #endif

            UNITY_TRANSFER_SHADOW(o, float2(0.0, 0.0));
            UNITY_TRANSFER_FOG(o, o.pos);
            return o;
        }

        float SampleSurfaceHeight(float3 dir)
        {
            float h = texCUBE(_DisplacementCube, dir).r;
            return lerp(h, max(h, _SeaLevel), _OceanPresence);
        }

        SurfaceOutputStandard EvalPlanetSurface(v2f IN, float3 viewDir)
        {
            float3 dir = normalize(IN.objDir);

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

            float3 nWorld = normalize(UnityObjectToWorldNormal(nObj));

            SurfaceOutputStandard o;
            UNITY_INITIALIZE_OUTPUT(SurfaceOutputStandard, o);
            fixed3 landAlbedo = albedoSample.rgb * _Color.rgb;
            o.Albedo = lerp(landAlbedo, oceanColor, waterMask);
            o.Normal = nWorld;
            o.Metallic = lerp(metallic, 0.04, waterMask);
            o.Smoothness = lerp(albedoSample.a, _OceanSmoothness, waterMask);
            o.Occlusion = lerp(lerp(0.45, 1.0, cavityAO), 1.0, waterMask);

            float ndotv = saturate(dot(nWorld, viewDir));
            float rim = pow(1.0 - ndotv, _RimPower) * _RimIntensity;
            half3 nebulaLight = VolumeSampleColorSimple(IN.worldPos, nWorld).rgb;
            o.Emission = _RimColor.rgb * rim + nebulaLight * o.Albedo * o.Occlusion * _NebulaLightStrength;
            o.Alpha = 1.0;
            return o;
        }

        UnityGIInput BuildGIInput(float3 worldPos, float3 viewDir, half atten, half3 sh)
        {
            UnityGIInput giInput;
            UNITY_INITIALIZE_OUTPUT(UnityGIInput, giInput);
            giInput.light.color = _LightColor0.rgb;
            giInput.light.dir = normalize(UnityWorldSpaceLightDir(worldPos));
            giInput.worldPos = worldPos;
            giInput.worldViewDir = viewDir;
            giInput.atten = atten;
            giInput.ambient = sh;
            giInput.probeHDR[0] = unity_SpecCube0_HDR;
            giInput.probeHDR[1] = unity_SpecCube1_HDR;
            #if defined(UNITY_SPECCUBE_BLENDING) || defined(UNITY_SPECCUBE_BOX_PROJECTION)
                giInput.boxMin[0] = unity_SpecCube0_BoxMin;
            #endif
            #ifdef UNITY_SPECCUBE_BOX_PROJECTION
                giInput.boxMax[0] = unity_SpecCube0_BoxMax;
                giInput.probePosition[0] = unity_SpecCube0_ProbePosition;
                giInput.boxMax[1] = unity_SpecCube1_BoxMax;
                giInput.boxMin[1] = unity_SpecCube1_BoxMin;
                giInput.probePosition[1] = unity_SpecCube1_ProbePosition;
            #endif
            return giInput;
        }
        #endif
        ENDCG

        Pass
        {
            Name "FORWARD"
            Tags { "LightMode"="ForwardBase" }

            CGPROGRAM
            #pragma target 4.6
            #pragma vertex vertTess
            #pragma hull hullMain
            #pragma domain domainMain
            #pragma fragment fragBase
            #pragma multi_compile_fwdbase
            #pragma multi_compile_fog
            #pragma multi_compile __ FLOW_GLOBAL
            #pragma multi_compile __ FLOW_SLOPE
            #pragma multi_compile __ NOISE_SLOPE

            fixed4 fragBase(v2f IN) : SV_Target
            {
                float3 viewDir = normalize(UnityWorldSpaceViewDir(IN.worldPos));
                SurfaceOutputStandard s = EvalPlanetSurface(IN, viewDir);
                UNITY_LIGHT_ATTENUATION(atten, IN, IN.worldPos);

                UnityGI gi;
                UNITY_INITIALIZE_OUTPUT(UnityGI, gi);
                UnityGIInput giInput = BuildGIInput(IN.worldPos, viewDir, atten, IN.sh);
                LightingStandard_GI(s, giInput, gi);

                fixed4 c = LightingStandard(s, viewDir, gi);
                c.rgb += s.Emission;
                UNITY_APPLY_FOG(IN.fogCoord, c);
                return c;
            }
            ENDCG
        }

        Pass
        {
            Name "FORWARD_ADD"
            Tags { "LightMode"="ForwardAdd" }
            Blend One One
            ZWrite Off

            CGPROGRAM
            #pragma target 4.6
            #pragma vertex vertTess
            #pragma hull hullMain
            #pragma domain domainMain
            #pragma fragment fragAdd
            #pragma multi_compile_fwdadd_fullshadows
            #pragma multi_compile_fog

            fixed4 fragAdd(v2f IN) : SV_Target
            {
                float3 viewDir = normalize(UnityWorldSpaceViewDir(IN.worldPos));
                SurfaceOutputStandard s = EvalPlanetSurface(IN, viewDir);
                UNITY_LIGHT_ATTENUATION(atten, IN, IN.worldPos);

                UnityGI gi;
                UNITY_INITIALIZE_OUTPUT(UnityGI, gi);
                gi.indirect.diffuse = 0;
                gi.indirect.specular = 0;
                gi.light.color = _LightColor0.rgb * atten;
                gi.light.dir = normalize(UnityWorldSpaceLightDir(IN.worldPos));

                fixed4 c = LightingStandard(s, viewDir, gi);
                UNITY_APPLY_FOG_COLOR(IN.fogCoord, c, fixed4(0, 0, 0, 0));
                return c;
            }
            ENDCG
        }

        Pass
        {
            Name "DEFERRED"
            Tags { "LightMode"="Deferred" }

            CGPROGRAM
            #pragma target 4.6
            #pragma exclude_renderers nomrt
            #pragma vertex vertTess
            #pragma hull hullMain
            #pragma domain domainMain
            #pragma fragment fragDeferred
            #pragma multi_compile_prepassfinal
            #pragma multi_compile __ FLOW_GLOBAL
            #pragma multi_compile __ FLOW_SLOPE
            #pragma multi_compile __ NOISE_SLOPE

            void fragDeferred(
                v2f IN,
                out half4 outGBuffer0 : SV_Target0,
                out half4 outGBuffer1 : SV_Target1,
                out half4 outGBuffer2 : SV_Target2,
                out half4 outEmission : SV_Target3)
            {
                float3 viewDir = normalize(UnityWorldSpaceViewDir(IN.worldPos));
                SurfaceOutputStandard s = EvalPlanetSurface(IN, viewDir);

                UnityGI gi;
                UNITY_INITIALIZE_OUTPUT(UnityGI, gi);
                UnityGIInput giInput = BuildGIInput(IN.worldPos, viewDir, 1.0, IN.sh);
                giInput.light.color = 0;
                giInput.light.dir = half3(0.0, 1.0, 0.0);
                LightingStandard_GI(s, giInput, gi);

                outEmission = LightingStandard_Deferred(s, viewDir, gi, outGBuffer0, outGBuffer1, outGBuffer2);
                #ifndef UNITY_HDR_ON
                    outEmission.rgb = exp2(-outEmission.rgb);
                #endif
            }
            ENDCG
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode"="ShadowCaster" }

            CGPROGRAM
            #pragma target 4.6
            #pragma vertex vertTess
            #pragma hull hullMain
            #pragma domain domainShadow
            #pragma fragment fragShadow
            #pragma multi_compile_shadowcaster

            struct v2fShadow
            {
                V2F_SHADOW_CASTER;
            };

            [UNITY_domain("quad")]
            v2fShadow domainShadow(
                TessFactors factors,
                OutputPatch<ControlPoint, 4> patch,
                float2 uv : SV_DomainLocation)
            {
                float3 dir = EvalQuadDir(patch, uv);
                float3 objPos = DisplaceObjectPos(dir);

                DomainVertInput v;
                v.vertex = float4(objPos, 1.0);
                v.normal = dir;

                v2fShadow o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }

            float4 fragShadow(v2fShadow IN) : SV_Target
            {
                SHADOW_CASTER_FRAGMENT(IN)
            }
            ENDCG
        }
    }

    FallBack "Standard"
}
