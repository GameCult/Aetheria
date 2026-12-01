// Skinning for meshes driven by SpringRig: bone matrices (skin = rootInverse x boneWorld x bindPose, object space) in a
// structured buffer, indices and weights from the mesh's BLENDINDICES and BLENDWEIGHTS. Include it in any look shader.
#ifndef SPRING_SKIN_INCLUDED
#define SPRING_SKIN_INCLUDED

StructuredBuffer<float4x4> _SpringBones;

// Object-space position and normal after up to four weighted bones. Uniform bone scale only (normals are not re-inverted).
void SpringSkin(inout float3 position, inout float3 normal, uint4 indices, float4 weights)
{
    float3 p = 0, n = 0;
    [unroll] for (int k = 0; k < 4; k++)
    {
        float4x4 m = _SpringBones[indices[k]];
        p += weights[k] * mul(m, float4(position, 1)).xyz;
        n += weights[k] * mul((float3x3)m, normal);
    }
    position = p;
    normal = normalize(n);
}

#endif
