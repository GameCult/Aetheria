// SM 6.6 2x2 linear box downsample compute shader for HDR mip chains (e.g. 512x512 -> 1x1 FogTint).

struct MipDownsampleRoot
{
    uint SrcSrv;    // 0
    uint DstUav;    // 1
    uint DstWidth;  // 2
    uint DstHeight; // 3
    uint SrcMip;    // 4
};

ConstantBuffer<MipDownsampleRoot> gRoot : register(b0);

[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= gRoot.DstWidth || id.y >= gRoot.DstHeight)
    {
        return;
    }

    Texture2D<float4> srcTex = ResourceDescriptorHeap[gRoot.SrcSrv];
    RWTexture2D<float4> dstTex = ResourceDescriptorHeap[gRoot.DstUav];

    uint2 baseCoord = id.xy * 2u;
    float4 c00 = srcTex.Load(int3(baseCoord + uint2(0u, 0u), gRoot.SrcMip));
    float4 c10 = srcTex.Load(int3(baseCoord + uint2(1u, 0u), gRoot.SrcMip));
    float4 c01 = srcTex.Load(int3(baseCoord + uint2(0u, 1u), gRoot.SrcMip));
    float4 c11 = srcTex.Load(int3(baseCoord + uint2(1u, 1u), gRoot.SrcMip));

    dstTex[id.xy] = 0.25f * (c00 + c10 + c01 + c11);
}
