Shader "UI/MenuHologram3D"
{
    Properties
    {
        [HDR] _HoloTint ("Holo Tint", Color) = (0.35, 0.90, 1.0, 0.85)
        _FresnelPower ("Fresnel Power", Float) = 2.2
        _FresnelStrength ("Fresnel Strength", Float) = 1.35
        _CoreFill ("Core Fill", Float) = 0.35
        _ScanlineFreq ("Scanline Frequency", Float) = 0.35
        _ScanlineSpeed ("Scanline Speed", Float) = 1.5
        _ScanlineDepth ("Scanline Depth", Range(0, 1)) = 0.25
        _FadeParams ("Fade Params", Vector) = (0, 0, 0, 0)
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    struct appdata
    {
        float4 vertex : POSITION;
        float3 normal : NORMAL;
        UNITY_VERTEX_INPUT_INSTANCE_ID
    };

    struct v2f
    {
        float4 pos : SV_POSITION;
        float3 worldPos : TEXCOORD0;
        float3 worldNormal : TEXCOORD1;
        UNITY_VERTEX_INPUT_INSTANCE_ID
        UNITY_VERTEX_OUTPUT_STEREO
    };

    half4 _HoloTint;
    half _FresnelPower;
    half _FresnelStrength;
    half _CoreFill;
    float _ScanlineFreq;
    float _ScanlineSpeed;
    half _ScanlineDepth;
    float4 _FadeParams;

    v2f vertHolo(appdata v)
    {
        v2f o;
        UNITY_SETUP_INSTANCE_ID(v);
        UNITY_TRANSFER_INSTANCE_ID(v, o);
        UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

        float4 worldPos = mul(unity_ObjectToWorld, v.vertex);
        o.worldPos = worldPos.xyz;
        o.worldNormal = UnityObjectToWorldNormal(v.normal);
        o.pos = UnityObjectToClipPos(v.vertex);
        return o;
    }

    half EvalHorizonFade(float3 worldPos)
    {
        if (_FadeParams.w <= _FadeParams.z) return 1.0h;
        float distXZ = length(worldPos.xz - _FadeParams.xy);
        return (half)(1.0 - smoothstep(_FadeParams.z, _FadeParams.w, distXZ));
    }

    half4 fragDepth(v2f IN) : SV_Target
    {
        half horizonFade = EvalHorizonFade(IN.worldPos);
        clip(horizonFade - 1e-2h);
        return 0;
    }

    half4 fragHolo(v2f IN) : SV_Target
    {
        UNITY_SETUP_INSTANCE_ID(IN);
        half horizonFade = EvalHorizonFade(IN.worldPos);
        clip(horizonFade - 1e-2h);

        half4 baseColor = _HoloTint.a > 0.0001h ? _HoloTint : half4(0.35h, 0.90h, 1.0h, 0.85h);
        half fresnelPow = _FresnelPower > 0.01h ? _FresnelPower : 2.2h;
        half fresnelStr = _FresnelStrength > 0.001h ? _FresnelStrength : 1.35h;
        half coreFill = _CoreFill > 0.001h ? _CoreFill : 0.35h;
        float scanFreq = _ScanlineFreq > 0.001 ? _ScanlineFreq : 0.35;
        float scanSpeed = _ScanlineSpeed != 0.0 ? _ScanlineSpeed : 1.5;
        half scanDepth = _ScanlineDepth > 0.001h ? _ScanlineDepth : 0.25h;

        float normLenSq = dot(IN.worldNormal, IN.worldNormal);
        half rim = 1.0h;
        if (normLenSq > 1e-4)
        {
            float3 n = IN.worldNormal * rsqrt(normLenSq);
            float3 viewDir = normalize(_WorldSpaceCameraPos.xyz - IN.worldPos);
            half ndotv = saturate((half)abs(dot(n, viewDir)));
            half fresnel = pow(max(1.0h - ndotv, 1e-4h), max(fresnelPow, 0.1h));
            rim = coreFill + fresnelStr * fresnel;
        }

        float scanPhase = IN.worldPos.y * scanFreq - _Time.y * scanSpeed;
        half scanWave = (half)(0.5 + 0.5 * sin(scanPhase * 6.2831853));
        half scan = 1.0h - scanDepth * (1.0h - scanWave);

        half alpha = saturate(baseColor.a * saturate(rim) * scan) * horizonFade;
        half3 rgb = baseColor.rgb * rim * scan * horizonFade;
        return half4(rgb, alpha);
    }
    ENDCG

    SubShader
    {
        Tags
        {
            "RenderType"="Opaque"
            "IgnoreProjector"="True"
        }

        Pass
        {
            Name "HoloDepthPrepass"
            Cull Back
            ZWrite On
            ZTest LEqual
            ColorMask 0

            CGPROGRAM
            #pragma vertex vertHolo
            #pragma fragment fragDepth
            #pragma target 3.0
            #pragma multi_compile_instancing
            #pragma instancing_options assumeuniformscaling
            ENDCG
        }

        Pass
        {
            Name "HoloColor"
            Cull Back
            Lighting Off
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha

            CGPROGRAM
            #pragma vertex vertHolo
            #pragma fragment fragHolo
            #pragma target 3.0
            #pragma multi_compile_instancing
            #pragma instancing_options assumeuniformscaling
            ENDCG
        }
    }
}
