// The quad vertex stage shared by HbGpuDraw.shader and HbGpuPaint.shader: one instanced quad per glyph, placed in object space
// (pixels, y down), em coordinates for the hb-gpu fragment, hb_gpu_dilate for the antialiasing margin. Requires the hb-gpu includes first.
float4 _Geom;   // x: pixels per font unit, y: cos, z: sin (em to object: scale, rotate, flip y)
float4 _View;   // target size in pixels

struct Quad
{
    float4 box;     // x0, y_bottom, x1, y_top in font units
    float4 anc;     // anchor in em space (zw: anchor in object space, pixels, y down)
    uint4  loc;     // x: glyph blob offset in the atlas, texels, exact
};
StructuredBuffer<Quad> _Quads;

struct v2f
{
    float4 pos : SV_POSITION;
    float2 em  : TEXCOORD0;
    nointerpolation uint loc : TEXCOORD1;
};

float2 rot(float2 d) { return float2(_Geom.y * d.x - _Geom.z * d.y, _Geom.z * d.x + _Geom.y * d.y); }

v2f vert(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    Quad q = _Quads[iid];
    uint c = vid == 0 ? 0 : vid == 1 ? 1 : vid == 2 ? 2 : vid == 3 ? 0 : vid == 4 ? 2 : 3;
    float2 sgn = float2((c == 1 || c == 2) ? 1 : -1, (c >= 2) ? 1 : -1);
    float2 e = float2(sgn.x > 0 ? q.box.z : q.box.x, sgn.y > 0 ? q.box.w : q.box.y);
    float k = _Geom.x;
    float2 obj = q.anc.zw + rot((e - q.anc.xy) * float2(1, -1) * k);
    float2 nobj = rot(sgn * float2(1, -1));
    float2 em = e;
    float4 jac = float4(_Geom.y, _Geom.z, _Geom.z, -_Geom.y) / k;
    float4x4 m = float4x4(2 / _View.x, 0, 0, -1,
                          0, -2 / _View.y, 0, 1,
                          0, 0, 0, 0.5,
                          0, 0, 0, 1);
    hb_gpu_dilate(obj, em, nobj, jac, m, _View.xy);
    v2f o;
    o.pos = mul(m, float4(obj, 0, 1));
    o.em = em;
    o.loc = q.loc.x;
    return o;
}
