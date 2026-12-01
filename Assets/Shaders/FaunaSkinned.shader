// The fauna look shader: Unity's Standard lighting (Metallic workflow, directional and ambient light, shadows received and cast)
// on a SpringRig mesh. The vertex hook skins position and normal from the rig's bone matrices (SpringSkin.cginc), and addshadow
// makes the shadow caster skin the same way. SpringRigImporter makes the material: _MainTex from the file's base colour,
// _Glossiness as 1 - roughness, _Metallic 0.
Shader "Aetheria/FaunaSkinned"
{
    Properties
    {
        _MainTex ("Base colour", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
        _Glossiness ("Smoothness", Range(0, 1)) = 0.1
        _Metallic ("Metallic", Range(0, 1)) = 0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
    }
    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Cull [_Cull]
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows vertex:vert addshadow
        #pragma target 4.5
        // The surface shader's analysis pass cannot parse SpringSkin.cginc's StructuredBuffer and defines no UNITY_PASS_*: it gets the
        // signature only; every generated pass (forward, forward add, shadow caster, deferred) includes the skinning.
        #if defined(UNITY_PASS_FORWARDBASE) || defined(UNITY_PASS_FORWARDADD) || defined(UNITY_PASS_SHADOWCASTER) || defined(UNITY_PASS_DEFERRED)
        #include "SpringSkin.cginc"
        #else
        void SpringSkin(inout float3 position, inout float3 normal, uint4 indices, float4 weights) { }
        #endif

        sampler2D _MainTex;
        fixed4 _Color;
        half _Glossiness, _Metallic;

        struct appdata
        {
            float4 vertex : POSITION;
            float3 normal : NORMAL;
            float4 texcoord : TEXCOORD0;
            float4 texcoord1 : TEXCOORD1;
            float4 texcoord2 : TEXCOORD2;
            uint4 bones : BLENDINDICES;
            float4 weights : BLENDWEIGHTS;
        };

        struct Input
        {
            float2 uv_MainTex;
        };

        void vert(inout appdata v)
        {
            float3 position = v.vertex.xyz, normal = v.normal;
            SpringSkin(position, normal, v.bones, v.weights);
            v.vertex = float4(position, 1);
            v.normal = normal;
        }

        void surf(Input i, inout SurfaceOutputStandard o)
        {
            fixed4 albedo = tex2D(_MainTex, i.uv_MainTex) * _Color;
            o.Albedo = albedo.rgb;
            o.Metallic = _Metallic;
            o.Smoothness = _Glossiness;
            o.Alpha = 1;
        }
        ENDCG
    }
}
