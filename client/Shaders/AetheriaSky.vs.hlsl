// SM 6.6 Fullscreen Reverse-Z sky triangle vertex shader (z = 0.0f so only uncovered sky pixels draw).

struct VsOut
{
    float4 Position : SV_Position;
    float2 Ndc : TEXCOORD0;
};

VsOut main(uint vertexId : SV_VertexID)
{
    VsOut o;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    float2 ndc = uv * float2(2.0f, -2.0f) + float2(-1.0f, 1.0f);
    o.Position = float4(ndc, 0.0f, 1.0f);
    o.Ndc = ndc;
    return o;
}
