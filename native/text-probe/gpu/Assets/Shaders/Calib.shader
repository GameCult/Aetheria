// Timer calibration: a full-screen triangle whose fragment runs a dependent ALU chain of _Iters steps. The result goes to an
// RFloat target and depends on every step, so nothing folds away; [loop] keeps the count a runtime value.
Shader "Probe/Calib"
{
    Properties { _Iters ("iterations", Int) = 64 }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always Blend Off
        Pass
        {
            HLSLPROGRAM
            #pragma target 5.0
            #pragma only_renderers d3d11
            #pragma vertex vert
            #pragma fragment frag
            int _Iters;
            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            v2f vert(uint vid : SV_VertexID)
            {
                v2f o;
                float2 p = float2((vid << 1) & 2, vid & 2);
                o.pos = float4(p * 2 - 1, 0, 1);
                o.uv = p;
                return o;
            }
            float4 frag(v2f i) : SV_Target
            {
                float x = i.uv.x + i.uv.y;
                [loop] for (int k = 0; k < _Iters; k++) x = frac(x * 1.618034 + 0.381966);
                return float4(x, 0, 0, 0);
            }
            ENDHLSL
        }
    }
}
