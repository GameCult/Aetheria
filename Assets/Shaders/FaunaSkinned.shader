// Minimal lit built-in-pipeline shader for a SpringRig mesh: base colour texture, one directional light and ambient.
// The leviathan's look shader is later work (follow-up whale-rig-leviathan-asset); it includes SpringSkin.cginc the same way.
Shader "Aetheria/FaunaSkinned"
{
    Properties
    {
        _MainTex ("Base colour", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass
        {
            Tags { "LightMode" = "ForwardBase" }
            Cull [_Cull]
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"
            #include "UnityLightingCommon.cginc"
            #include "SpringSkin.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
                uint4 bones : BLENDINDICES;
                float4 weights : BLENDWEIGHTS;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 normal : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                float3 position = v.vertex.xyz, normal = v.normal;
                SpringSkin(position, normal, v.bones, v.weights);
                v2f o;
                o.pos = UnityObjectToClipPos(float4(position, 1));
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.normal = UnityObjectToWorldNormal(normal);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 albedo = tex2D(_MainTex, i.uv) * _Color;
                float3 n = normalize(i.normal);
                float3 light = _LightColor0.rgb * max(0, dot(n, _WorldSpaceLightPos0.xyz)) + ShadeSH9(float4(n, 1));
                return fixed4(albedo.rgb * light, 1);
            }
            ENDCG
        }
    }
}
