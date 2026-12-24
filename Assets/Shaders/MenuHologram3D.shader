Shader "UI/MenuHologram3D"
{
    Properties
    {
        [HDR] _Color ("Color", Color) = (0.35, 0.90, 1.0, 0.85)
        _FresnelPower ("Fresnel Power", Float) = 2.2
        _FresnelStrength ("Fresnel Strength", Float) = 1.35
        _CoreFill ("Core Fill", Float) = 0.35
        _ScanlineFreq ("Scanline Frequency", Float) = 0.35
        _ScanlineSpeed ("Scanline Speed", Float) = 1.5
        _ScanlineDepth ("Scanline Depth", Range(0, 1)) = 0.25
        _FadeParams ("Fade Params", Vector) = (0, 0, 0, 0)
    }

    SubShader
    {
        Tags
        {
            "Queue"="Transparent"
            "IgnoreProjector"="True"
            "RenderType"="Transparent"
        }

        Cull Back
        Lighting Off
        ZWrite Off
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing
            #pragma instancing_options assumeuniformscaling

            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                half4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                float3 worldNormal : TEXCOORD1;
                half4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            UNITY_INSTANCING_BUFFER_START(Props)
                UNITY_DEFINE_INSTANCED_PROP(half4, _Color)
            UNITY_INSTANCING_BUFFER_END(Props)

            half _FresnelPower;
            half _FresnelStrength;
            half _CoreFill;
            float _ScanlineFreq;
            float _ScanlineSpeed;
            half _ScanlineDepth;
            float4 _FadeParams;

            v2f vert(appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float4 worldPos = mul(unity_ObjectToWorld, v.vertex);
                o.worldPos = worldPos.xyz;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color;
                return o;
            }

            half4 frag(v2f IN) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(IN);
                half4 instColor = UNITY_ACCESS_INSTANCED_PROP(Props, _Color);
                half4 baseColor = instColor * IN.color;

                float normLenSq = dot(IN.worldNormal, IN.worldNormal);
                half rim = 1.0h;
                if (normLenSq > 1e-4)
                {
                    float3 n = IN.worldNormal * rsqrt(normLenSq);
                    float3 viewDir = normalize(_WorldSpaceCameraPos.xyz - IN.worldPos);
                    half ndotv = saturate((half)abs(dot(n, viewDir)));
                    half fresnel = pow(max(1.0h - ndotv, 1e-4h), max(_FresnelPower, 0.1h));
                    rim = _CoreFill + _FresnelStrength * fresnel;
                }

                float scanPhase = IN.worldPos.y * _ScanlineFreq - _Time.y * _ScanlineSpeed;
                half scanWave = (half)(0.5 + 0.5 * sin(scanPhase * 6.2831853));
                half scan = 1.0h - _ScanlineDepth * (1.0h - scanWave);

                half horizonFade = 1.0h;
                if (_FadeParams.w > _FadeParams.z)
                {
                    float distXZ = length(IN.worldPos.xz - _FadeParams.xy);
                    horizonFade = (half)(1.0 - smoothstep(_FadeParams.z, _FadeParams.w, distXZ));
                }

                half alpha = saturate(baseColor.a * saturate(rim) * scan) * horizonFade;
                half3 rgb = baseColor.rgb * rim * scan * horizonFade;
                return half4(rgb, alpha);
            }
            ENDCG
        }
    }
}
