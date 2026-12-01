// Draws hb-gpu blobs with the shipped HarfBuzz 15.2.0 HLSL, included unmodified from Assets/Generated/hlsl.
// Pass 0 writes raw coverage (hb_gpu_draw, MSAA below 16 ppem as shipped; no blending, no gamma, no stem darkening)
// to a float target. Pass 1 is the display pass: white over the cleared ground with alpha blending, which the sRGB
// target resolves in linear space.
Shader "Probe/HbGpuDraw"
{
    Properties
    {
        _Geom ("pixels per unit, cos, sin", Vector) = (1, 1, 0, 0)
        _View ("target size", Vector) = (1, 1, 0, 0)
        _Tint ("display colour and alpha", Vector) = (1, 1, 1, 1)
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        HLSLINCLUDE
        #pragma target 5.0
        #pragma only_renderers d3d11
        #pragma vertex vert

        StructuredBuffer<int4> hb_gpu_atlas : register(t0);

        #include "../Generated/hlsl/hb-gpu-fragment.hlsl"
        #include "../Generated/hlsl/hb-gpu-draw-fragment.hlsl"
        #include "../Generated/hlsl/hb-gpu-vertex.hlsl"

        #include "HbGpuQuad.hlsl"
        ENDHLSL

        Pass
        {
            Blend Off
            HLSLPROGRAM
            #pragma fragment fragRaw
            float4 fragRaw(v2f i) : SV_Target
            {
                return float4(hb_gpu_draw(i.em, i.loc), 0, 0, 0);
            }
            ENDHLSL
        }

        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma fragment fragDisplay
            float4 _Tint;
            float4 fragDisplay(v2f i) : SV_Target
            {
                return float4(_Tint.rgb, _Tint.a * hb_gpu_draw(i.em, i.loc));
            }
            ENDHLSL
        }
    }
}
