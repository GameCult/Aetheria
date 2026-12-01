// Draws hb-gpu paint blobs (COLR layers) with the shipped HarfBuzz 15.2.0 HLSL, included unmodified from Assets/Generated/hlsl.
// hb_gpu_paint returns a premultiplied colour (the layers are composited as src + dst * (1 - src.a)), so the display
// pass blends One OneMinusSrcAlpha. The foreground colour is white; Twemoji (COLRv0) uses its palette colours.
Shader "Probe/HbGpuPaint"
{
    Properties
    {
        _Geom ("pixels per unit, cos, sin", Vector) = (1, 1, 0, 0)
        _View ("target size", Vector) = (1, 1, 0, 0)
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
        #include "../Generated/hlsl/hb-gpu-paint-fragment.hlsl"
        #include "../Generated/hlsl/hb-gpu-vertex.hlsl"

        #include "HbGpuQuad.hlsl"
        ENDHLSL

        Pass
        {
            Blend One OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma fragment fragDisplay
            float4 fragDisplay(v2f i) : SV_Target
            {
                float coverage;
                return hb_gpu_paint(i.em, i.loc, float4(1, 1, 1, 1), coverage);
            }
            ENDHLSL
        }
    }
}
