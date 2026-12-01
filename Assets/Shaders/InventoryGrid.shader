// The inventory grid as one shader. One quad covers a panel's cells; each fragment finds its cell, reads the cell's three
// record texels from _MainTex, and evaluates the cell's two layers (the background and the icon) as signed shapes.
//
// The shapes are the grammar of the old nine-sliced cell sheets (docs/aetheria-release-map.md IG-B3), evaluated as texel boxes
// through Unity's nine-slice remap (IG-G). A texel box [lo, hi] of texel centres, sampled at texel coordinate u by a bilinear
// filter, weighs saturate(1 - dist(u, [lo, hi]) / soft) with soft = 1 texel; a pixel is the product of one such profile per axis,
// summed over the grammar's boxes. The shader owns no match rule: the 8-bit edge mask arrives in the record (IG-R).
//
// Record texels, per cell x: 3x icon colour (gamma bytes, as a Graphic's vertex colour), 3x+1 background colour (same),
// 3x+2 R = edge mask (_offsets order), G = flags (bit 0 present, bit 1 item), B = conductivity bits (up, right, down, left).
Shader "UI/Inventory Grid"
{
    Properties
    {
        [PerRendererData] _MainTex ("Cell records", 2D) = "black" {}
        _Color ("Tint", Color) = (1,1,1,1)

        _StencilComp ("Stencil Comparison", Float) = 8
        _Stencil ("Stencil ID", Float) = 0
        _StencilOp ("Stencil Operation", Float) = 0
        _StencilWriteMask ("Stencil Write Mask", Float) = 255
        _StencilReadMask ("Stencil Read Mask", Float) = 255
        _ColorMask ("Color Mask", Float) = 15
        [Toggle(UNITY_UI_ALPHACLIP)] _UseUIAlphaClip ("Use Alpha Clip", Float) = 0

        // Layout: (columns, rows), the cell edge in canvas units, 1 when the grid starts UpperRight, 1 in thermal mode.
        _GridCells ("Grid cells", Vector) = (1,1,0,0)
        _CellSize ("Cell size", Float) = 32
        _Flip ("Flip", Float) = 0
        _Thermal ("Thermal", Float) = 0
        // One texel of the sheet sprite in canvas units, per layer: 100 / (the sheet's pixels per unit x the layer's multiplier).
        _IconTexel ("Icon texel", Float) = 1.51515
        _BgTexel ("Background texel", Float) = 1

        // Look, in texels of the sheet sprite.
        _RuleInset ("Rule inset", Float) = 1.5
        _RuleWidth ("Rule width", Float) = 1
        _ArmTexels ("Bracket arm", Float) = 1
        _FillInset ("Fill inset", Float) = 3
        _Softness ("Softness", Float) = 1
        _RuleAlpha ("Rule alpha", Float) = 0.2
        _BracketAlpha ("Bracket alpha", Float) = 1
        _FillAlpha ("Fill alpha", Float) = 0.050980392
        // Look of the thermal pipes: radii and half width as fractions of the cell, the edge ramp in canvas units.
        _BlobRadius ("Blob radius", Float) = 0.1272
        _PipeHalfWidth ("Pipe half width", Float) = 0.1261
        _Fillet ("Fillet", Float) = 0.1172
        _PipeSoft ("Pipe softness", Float) = 1.212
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

        Stencil
        {
            Ref [_Stencil]
            Comp [_StencilComp]
            Pass [_StencilOp]
            ReadMask [_StencilReadMask]
            WriteMask [_StencilWriteMask]
        }

        Cull Off
        Lighting Off
        ZWrite Off
        ZTest [unity_GUIZTestMode]
        Blend One OneMinusSrcAlpha
        ColorMask [_ColorMask]

        Pass
        {
            Name "Default"
        CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0

            #include "UnityCG.cginc"
            #include "UnityUI.cginc"

            #pragma multi_compile_local _ UNITY_UI_CLIP_RECT
            #pragma multi_compile_local _ UNITY_UI_ALPHACLIP

            struct appdata_t
            {
                float4 vertex   : POSITION;
                float4 color    : COLOR;
                float2 texcoord : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex   : SV_POSITION;
                fixed4 color    : COLOR;
                float2 texcoord : TEXCOORD0;
                float4 worldPosition : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            fixed4 _Color;
            float4 _ClipRect;
            sampler2D _MainTex;
            float4 _GridCells;
            float _CellSize, _Flip, _Thermal, _IconTexel, _BgTexel;
            float _RuleInset, _RuleWidth, _ArmTexels, _FillInset, _Softness, _RuleAlpha, _BracketAlpha, _FillAlpha;
            float _BlobRadius, _PipeHalfWidth, _Fillet, _PipeSoft;

            v2f vert(appdata_t IN)
            {
                v2f OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                OUT.worldPosition = IN.vertex;
                OUT.vertex = UnityObjectToClipPos(OUT.worldPosition);
                OUT.texcoord = IN.texcoord;
                OUT.color = IN.color * _Color;
                return OUT;
            }

            static const float Far = 1000.0;

            // The profile of a texel box [lo, hi] (texel centres) at texel coordinate x. An empty box (hi < lo) weighs nothing.
            float Box(float x, float lo, float hi)
            {
                float outside = max(max(lo - x, x - hi), 0.0);
                return hi < lo ? 0.0 : saturate(1.0 - outside / _Softness);
            }

            // What a Graphic's vertex colour goes through in a linear project: bytes read as sRGB (probe P1). The exact curve,
            // not UnityCG's polynomial, which reads 2 to 3 levels away from the Graphic's vertex path.
            float3 Decode(float3 c)
            {
                return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4);
            }

            // One layer of one cell: alpha in 0..1. p is the position in the cell, screen-aligned, y up, canvas units.
            // The quadrant is the one nearest the point; x and y count texels from that quadrant's outer corner (IG-B3, IG-G).
            float Layer(float2 p, float texel, uint mask, bool item, bool icon)
            {
                float S = _CellSize;
                float t = min(texel, S / 8.0);
                bool left = p.x < S * 0.5;
                bool top = p.y >= S * 0.5;
                float x = max(min((left ? p.x : S - p.x) / t, 4.0), 0.5);
                float y = max(min((top ? S - p.y : p.y) / t, 4.0), 0.5);
                bool v = (mask >> (top ? 0 : 2)) & 1u;
                bool h = (mask >> (left ? 3 : 1)) & 1u;
                bool d = (mask >> (top ? (left ? 7 : 4) : (left ? 6 : 5))) & 1u;
                bool concave = !v && !h && d;

                float fillLo = _FillInset + 0.5;
                float Fx = h ? Box(x, fillLo, Far) : 1.0;
                float Fy = v ? Box(y, fillLo, Far) : 1.0;
                float F = Fx * Fy;
                if (concave) F -= Box(x, -Far, _FillInset - 0.5) * Box(y, -Far, _FillInset - 0.5);
                if (!icon) return F;

                float a = item ? _FillAlpha * F : 0.0;
                float ri = _RuleInset;
                float rlo = ri - (_RuleWidth - 1.0) * 0.5, rhi = ri + (_RuleWidth - 1.0) * 0.5;
                float Rx = Box(x, rlo, rhi);
                float Ry = Box(y, rlo, rhi);
                float arms = _ArmTexels >= 1.0 ? 1.0 : 0.0;
                if (v) a += _RuleAlpha * Ry * (h ? Box(x, ri, Far) : 1.0);
                if (h) a += _RuleAlpha * Rx * (v ? Box(y, ri + 1.0, Far) : 1.0);
                if (v && h)
                    a += (_BracketAlpha - _RuleAlpha) * (Ry * Box(x, ri, ri + _ArmTexels) + arms * Rx * Box(y, ri + 1.0, ri + _ArmTexels));
                else if (concave)
                    a += _BracketAlpha * (Ry * Box(x, ri - _ArmTexels, ri) + arms * Rx * Box(y, ri - _ArmTexels, ri - 1.0));
                return a;
            }

            // A quarter-circle fillet of radius r where two distance fields meet at a concave corner (a round union).
            float RoundUnion(float a, float b, float r)
            {
                float2 u = max(float2(r - a, r - b), 0.0);
                return max(r, min(a, b)) - length(u);
            }

            // The pipes of the thermal view (IG-B4), in cell fractions: a blob and a bar from the centre to each conducting edge, as a
            // plain union, with a round fillet only between each perpendicular pair of bars (a smooth union everywhere put a bump on straight bars and chamfered
            // the inner corners). The edge ramp is PipeSoft canvas units wide whatever the cell size, as the sprites' one-pixel edge is.
            float Pipes(float2 p, uint cond)
            {
                float2 q = p / _CellSize - 0.5;
                float d = length(q) - _BlobRadius;
                float2 dirs[4] = { float2(0, 1), float2(1, 0), float2(0, -1), float2(-1, 0) };
                float bars[4];
                [unroll] for (int b = 0; b < 4; b++)
                {
                    float along = dot(q, dirs[b]);
                    float perp = abs(dot(q, float2(dirs[b].y, -dirs[b].x)));
                    bars[b] = ((cond >> b) & 1u) == 0u ? Far : (along >= 0.0 ? perp - _PipeHalfWidth : length(float2(perp, along)) - _PipeHalfWidth);
                    d = min(d, bars[b]);
                }
                [unroll] for (int c = 0; c < 4; c++)
                {
                    int n = (c + 1) % 4;
                    if (bars[c] < Far && bars[n] < Far && dot(q, dirs[c] + dirs[n]) > 0.0)
                        d = min(d, RoundUnion(bars[c], bars[n], _Fillet));
                }
                return saturate(0.5 - d * _CellSize / _PipeSoft);
            }

            fixed4 frag(v2f IN) : SV_Target
            {
                float S = _CellSize;
                float2 cellf = floor(IN.texcoord / S);
                if (any(cellf < 0.0) || any(cellf >= _GridCells.xy)) return 0;
                float2 p = IN.texcoord - cellf * S;
                if (_Flip > 0.5) p = S - p;

                float3 grid = float3(_GridCells.x * 3.0, _GridCells.y, 0);
                float ty = (cellf.y + 0.5) / grid.y;
                float4 icon = tex2Dlod(_MainTex, float4((cellf.x * 3.0 + 0.5) / grid.x, ty, 0, 0));
                float4 bg = tex2Dlod(_MainTex, float4((cellf.x * 3.0 + 1.5) / grid.x, ty, 0, 0));
                float4 data = tex2Dlod(_MainTex, float4((cellf.x * 3.0 + 2.5) / grid.x, ty, 0, 0));
                uint mask = (uint)round(data.r * 255.0);
                uint flags = (uint)round(data.g * 255.0);
                uint cond = (uint)round(data.b * 255.0);
                if ((flags & 1u) == 0u) return 0;

                float aBg = Layer(p, _BgTexel, mask, false, false) * bg.a;
                float aIcon = _Thermal > 0.5 ? Pipes(p, cond) : Layer(p, _IconTexel, mask, (flags & 2u) != 0u, true);
                aIcon *= icon.a;
                float4 color = float4(Decode(bg.rgb) * aBg + Decode(icon.rgb) * aIcon, aBg);
                color *= IN.color.a;

                #ifdef UNITY_UI_CLIP_RECT
                color *= UnityGet2DClipping(IN.worldPosition.xy, _ClipRect);
                #endif
                #ifdef UNITY_UI_ALPHACLIP
                clip(color.a + max(color.r, max(color.g, color.b)) - 0.001);
                #endif
                return color;
            }
        ENDCG
        }
    }
}
