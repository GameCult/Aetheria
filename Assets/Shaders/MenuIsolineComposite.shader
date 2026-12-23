Shader "UI/MenuIsolineComposite"
{
    Properties
    {
        _DetailTex ("Detail Texture", 2D) = "black" {}
        [HDR] _Color ("Color", Color) = (1,1,1,1)
        _DetailGamma ("Detail Gamma", Float) = 1
    }

    SubShader
    {
        Tags
        {
            "Queue"="Transparent"
            "IgnoreProjector"="True"
            "RenderType"="Transparent"
            "PreviewType"="Plane"
        }

        Cull Off
        Lighting Off
        ZWrite Off
        ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            Name "Default"
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0

            #include "UnityCG.cginc"

            struct appdata_t
            {
                float4 vertex   : POSITION;
                float2 texcoord : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex    : SV_POSITION;
                float4 screenPos : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _DetailTex;
            float4 _DetailTex_ST;
            fixed4 _Color;
            float _DetailGamma;

            v2f vert(appdata_t v)
            {
                v2f OUT;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                OUT.vertex = UnityObjectToClipPos(v.vertex);
                OUT.screenPos = ComputeScreenPos(OUT.vertex);
                return OUT;
            }

            half4 frag(v2f IN) : SV_Target
            {
                float2 screenUv = IN.screenPos.xy / IN.screenPos.w;
                float2 uv = TRANSFORM_TEX(screenUv, _DetailTex);
                half4 col = tex2D(_DetailTex, uv);
                return pow(max(col, 0.0), _DetailGamma) * _Color;
            }
            ENDCG
        }
    }
}
