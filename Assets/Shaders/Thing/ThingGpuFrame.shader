Shader "Aetheria/Thing/GpuFrame"
{
    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Overlay" "IgnoreProjector"="True" }
        Cull Off
        ZWrite Off
        ZTest Always
        Blend One OneMinusSrcAlpha

        HLSLINCLUDE
        struct ThingAffine2D
        {
            float a;
            float b;
            float c;
            float d;
            float tx;
            float ty;
        };

        struct ThingGpuInstance
        {
            float4 bounds;
            float4 radii;
            ThingAffine2D transform;
            float4 color;
            float4 gradient;
            float opacity;
            float stroke_width;
            float shadow_blur_px;
            uint atlas_offset;
            uint flags;
            uint data_offset;
            uint data_len;
        };

        struct ThingGpuClipRect
        {
            float4 rect;
            float4 radii;
            ThingAffine2D inv_transform;
            uint has_parent;
            uint parent;
        };

        struct ThingGradientStop
        {
            float offset;
            uint rgba;
        };

        StructuredBuffer<int4> hb_gpu_atlas : register(t0);
        StructuredBuffer<ThingGpuInstance> _Instances : register(t1);
        StructuredBuffer<ThingGpuClipRect> _Clips : register(t2);
        StructuredBuffer<ThingGradientStop> _Stops : register(t3);

        float4 _ProjectionParams;
        float4 _ViewportSize;
        float4 _ViewportPhysicalSize;
        int _BatchStart;
        int _HasClip;
        int _ClipId;

        static const float2 kThingQuad[6] = {
            float2(0.0, 0.0), float2(1.0, 0.0), float2(1.0, 1.0),
            float2(0.0, 0.0), float2(1.0, 1.0), float2(0.0, 1.0)
        };

        float2 thingApplyAffine(ThingAffine2D m, float2 p)
        {
            return float2(m.a * p.x + m.c * p.y + m.tx, m.b * p.x + m.d * p.y + m.ty);
        }

        float4x4 thingAffineToMatrix(ThingAffine2D m)
        {
            return float4x4(
                m.a, m.c, 0.0, m.tx,
                m.b, m.d, 0.0, m.ty,
                0.0, 0.0, 1.0, 0.0,
                0.0, 0.0, 0.0, 1.0
            );
        }

        float4x4 thingMakeOrtho()
        {
            float flip = _ProjectionParams.x;
            float sx = 2.0 / max(_ViewportSize.x, 1.0);
            float sy = -2.0 / max(_ViewportSize.y, 1.0);
            return float4x4(
                sx, 0.0, 0.0, -1.0,
                0.0, flip * sy, 0.0, flip * 1.0,
                0.0, 0.0, 1.0, 0.0,
                0.0, 0.0, 0.0, 1.0
            );
        }

        float3 thingSrgbToLinear(float3 c)
        {
            float3 lo = c / 12.92;
            float3 hi = pow(max((c + 0.055) / 1.055, 0.0), 2.4);
            return (c <= 0.04045) ? lo : hi;
        }

        float4 thingUnpackRgbaLinear(uint rgba)
        {
            float4 srgb = float4(
                (float)(rgba & 0xffu) / 255.0,
                (float)((rgba >> 8) & 0xffu) / 255.0,
                (float)((rgba >> 16) & 0xffu) / 255.0,
                (float)((rgba >> 24) & 0xffu) / 255.0
            );
            return float4(thingSrgbToLinear(srgb.rgb), srgb.a);
        }

        float4 thingClampCssRadii(float w, float h, float4 r)
        {
            float f = 1.0;
            float s0 = r.x + r.y;
            float s1 = r.w + r.z;
            float s2 = r.x + r.w;
            float s3 = r.y + r.z;
            if (s0 > w && s0 > 0.0) f = min(f, w / s0);
            if (s1 > w && s1 > 0.0) f = min(f, w / s1);
            if (s2 > h && s2 > 0.0) f = min(f, h / s2);
            if (s3 > h && s3 > 0.0) f = min(f, h / s3);
            return r * f;
        }

        float thingSdRoundedBox(float2 p, float2 halfSize, float4 radii)
        {
            float2 rSide = (p.x > 0.0) ? float2(radii.y, radii.z) : float2(radii.x, radii.w);
            float r = (p.y > 0.0) ? rSide.y : rSide.x;
            float2 q = abs(p) - halfSize + r;
            return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
        }

        float thingEvalClipCoverage(float2 screenPos)
        {
            if (_HasClip == 0)
                return 1.0;

            float cov = 1.0;
            uint cid = (uint)_ClipId;
            [loop]
            for (int step = 0; step < 16; step++)
            {
                ThingGpuClipRect c = _Clips[cid];
                float2 lp = thingApplyAffine(c.inv_transform, screenPos);
                float2 halfSize = 0.5 * c.rect.zw;
                float2 center = c.rect.xy + halfSize;
                float4 radii = thingClampCssRadii(c.rect.z, c.rect.w, c.radii);
                float sd = thingSdRoundedBox(lp - center, halfSize, radii);
                float aa = max(length(float2(ddx(sd), ddy(sd))), 1e-4);
                cov *= saturate(0.5 - sd / aa);
                if (c.has_parent == 0u)
                    break;
                cid = c.parent;
            }
            return cov;
        }

        float4 thingEvalFillLinearPremul(ThingGpuInstance inst, float2 samplePos)
        {
            if (inst.data_len == 0u)
            {
                float3 lin = thingSrgbToLinear(inst.color.rgb);
                return float4(lin * inst.color.a, inst.color.a);
            }

            float t = 0.0;
            if ((inst.flags & 2u) != 0u)
            {
                float rad = max(inst.gradient.z, 1e-6);
                t = length(samplePos - inst.gradient.xy) / rad;
            }
            else
            {
                float2 d = inst.gradient.zw - inst.gradient.xy;
                float denom = dot(d, d);
                t = (denom > 1e-6) ? dot(samplePos - inst.gradient.xy, d) / denom : 0.0;
            }
            t = saturate(t);

            ThingGradientStop s0 = _Stops[inst.data_offset];
            float4 c0 = thingUnpackRgbaLinear(s0.rgba);
            float4 p0 = float4(c0.rgb * c0.a, c0.a);
            if (t <= s0.offset || inst.data_len == 1u)
                return p0;

            float offPrev = s0.offset;
            float4 pPrev = p0;
            [loop]
            for (uint i = 1u; i < inst.data_len; i++)
            {
                ThingGradientStop s1 = _Stops[inst.data_offset + i];
                float4 c1 = thingUnpackRgbaLinear(s1.rgba);
                float4 p1 = float4(c1.rgb * c1.a, c1.a);
                if (t <= s1.offset)
                {
                    float span = s1.offset - offPrev;
                    float f = (span > 1e-6) ? (t - offPrev) / span : 0.0;
                    return lerp(pPrev, p1, f);
                }
                offPrev = s1.offset;
                pPrev = p1;
            }
            return pPrev;
        }
        ENDHLSL

        Pass
        {
            Name "SdfRect"
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 localPos : TEXCOORD0;
                float2 screenPos : TEXCOORD1;
                nointerpolation uint instIdx : TEXCOORD2;
            };

            v2f vert(uint vid : SV_VertexID, uint iid : SV_InstanceID)
            {
                uint idx = (uint)_BatchStart + iid;
                ThingGpuInstance inst = _Instances[idx];
                float sx = length(float2(inst.transform.a, inst.transform.b));
                float sy = length(float2(inst.transform.c, inst.transform.d));
                float2 pad = float2(2.0 / max(sx, 1e-4), 2.0 / max(sy, 1e-4));
                float2 localPos = lerp(inst.bounds.xy - pad, inst.bounds.zw + pad, kThingQuad[vid]);
                float2 screenPos = thingApplyAffine(inst.transform, localPos);

                v2f o;
                o.pos = mul(thingMakeOrtho(), float4(screenPos, 0.0, 1.0));
                o.localPos = localPos;
                o.screenPos = screenPos;
                o.instIdx = idx;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                ThingGpuInstance inst = _Instances[i.instIdx];
                float2 halfSize = 0.5 * (inst.bounds.zw - inst.bounds.xy);
                float2 center = inst.bounds.xy + halfSize;
                float4 radii = thingClampCssRadii(halfSize.x * 2.0, halfSize.y * 2.0, inst.radii);

                float sdDilated = thingSdRoundedBox(i.localPos - center, halfSize, radii);
                float sdOrig = sdDilated + inst.shadow_blur_px;
                float sdShape = (inst.stroke_width > 0.0) ? (abs(sdOrig) - 0.5 * inst.stroke_width) : sdOrig;

                float cov;
                if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0)
                {
                    cov = smoothstep(inst.shadow_blur_px, -inst.shadow_blur_px, sdShape);
                }
                else
                {
                    float aa = max(length(float2(ddx(sdShape), ddy(sdShape))), 1e-4);
                    cov = saturate(0.5 - sdShape / aa);
                }

                float clipCov = thingEvalClipCoverage(i.screenPos);
                float4 fillPremul = thingEvalFillLinearPremul(inst, i.localPos);
                return fillPremul * (cov * clipCov * inst.opacity);
            }
            ENDHLSL
        }

        Pass
        {
            Name "HbGpuDraw"
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            #define HB_GPU_NO_MSAA
            #define HB_GPU_UNITS_PER_EM 4
            #include "hb_gpu_vertex_shared.hlsl"
            #include "hb_gpu_fragment_shared.hlsl"
            #include "hb_gpu_fragment_draw.hlsl"

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 texcoord : TEXCOORD0;
                float2 screenPos : TEXCOORD1;
                nointerpolation uint instIdx : TEXCOORD2;
            };

            v2f vert(uint vid : SV_VertexID, uint iid : SV_InstanceID)
            {
                uint idx = (uint)_BatchStart + iid;
                ThingGpuInstance inst = _Instances[idx];
                float2 c01 = kThingQuad[vid];
                float2 pos = lerp(inst.bounds.xy, inst.bounds.zw, c01);
                float2 normal = c01 * 2.0 - 1.0;

                if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0)
                {
                    float det = inst.transform.a * inst.transform.d - inst.transform.b * inst.transform.c;
                    float invDet = abs(det) > 1e-6 ? (1.0 / abs(det)) : 0.0;
                    float2 emPad = float2(
                        abs(inst.transform.d) + abs(inst.transform.c),
                        abs(inst.transform.b) + abs(inst.transform.a)
                    ) * (inst.shadow_blur_px * invDet);
                    pos += normal * emPad;
                }

                float2 texcoord = pos;
                float4x4 m = mul(thingMakeOrtho(), thingAffineToMatrix(inst.transform));
                hb_gpu_dilate(pos, texcoord, normal, float4(1.0, 0.0, 0.0, 1.0), m, _ViewportPhysicalSize.xy);

                v2f o;
                o.pos = mul(m, float4(pos, 0.0, 1.0));
                o.texcoord = texcoord;
                o.screenPos = thingApplyAffine(inst.transform, pos);
                o.instIdx = idx;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                ThingGpuInstance inst = _Instances[i.instIdx];
                float2 basePixelsPerEm = 1.0 / max(fwidth(i.texcoord), float2(1e-6, 1e-6));
                float cov;
                if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0)
                {
                    float scaleX = _ViewportPhysicalSize.x / max(_ViewportSize.x, 1.0);
                    float blurPhysicalPx = inst.shadow_blur_px * scaleX;
                    float2 blurPixelsPerEm = basePixelsPerEm / max(1.0, 2.0 * blurPhysicalPx);
                    cov = _hb_gpu_slug(i.texcoord, blurPixelsPerEm, inst.atlas_offset);
                }
                else
                {
                    cov = _hb_gpu_slug(i.texcoord, basePixelsPerEm, inst.atlas_offset);
                }

                float clipCov = thingEvalClipCoverage(i.screenPos);
                float4 fillPremul = thingEvalFillLinearPremul(inst, i.texcoord);
                return fillPremul * (cov * clipCov * inst.opacity);
            }
            ENDHLSL
        }

        Pass
        {
            Name "HbGpuPaint"
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            #define HB_GPU_NO_MSAA
            #define HB_GPU_UNITS_PER_EM 4
            #include "hb_gpu_vertex_shared.hlsl"
            #include "hb_gpu_fragment_shared.hlsl"
            #include "hb_gpu_fragment_draw.hlsl"
            #include "hb_gpu_fragment_paint.hlsl"

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 texcoord : TEXCOORD0;
                float2 screenPos : TEXCOORD1;
                nointerpolation uint instIdx : TEXCOORD2;
            };

            v2f vert(uint vid : SV_VertexID, uint iid : SV_InstanceID)
            {
                uint idx = (uint)_BatchStart + iid;
                ThingGpuInstance inst = _Instances[idx];
                v2f o;
                if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0)
                {
                    o.pos = float4(0.0, 0.0, 0.0, 1.0);
                    o.texcoord = float2(0.0, 0.0);
                    o.screenPos = float2(0.0, 0.0);
                    o.instIdx = idx;
                    return o;
                }

                float2 c01 = kThingQuad[vid];
                float2 pos = lerp(inst.bounds.xy, inst.bounds.zw, c01);
                float2 texcoord = pos;
                float2 normal = c01 * 2.0 - 1.0;

                float4x4 m = mul(thingMakeOrtho(), thingAffineToMatrix(inst.transform));
                hb_gpu_dilate(pos, texcoord, normal, float4(1.0, 0.0, 0.0, 1.0), m, _ViewportPhysicalSize.xy);

                o.pos = mul(m, float4(pos, 0.0, 1.0));
                o.texcoord = texcoord;
                o.screenPos = thingApplyAffine(inst.transform, pos);
                o.instIdx = idx;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                ThingGpuInstance inst = _Instances[i.instIdx];
                if ((inst.flags & 1u) != 0u && inst.shadow_blur_px > 0.0)
                    discard;

                float covUnused = 0.0;
                float4 acc = hb_gpu_paint(i.texcoord, inst.atlas_offset, inst.color, covUnused);
                if (acc.a > 1e-6)
                {
                    acc.rgb = thingSrgbToLinear(acc.rgb / acc.a) * acc.a;
                }
                else
                {
                    acc = float4(0.0, 0.0, 0.0, 0.0);
                }

                float clipCov = thingEvalClipCoverage(i.screenPos);
                return acc * (clipCov * inst.opacity);
            }
            ENDHLSL
        }
    }
}
