/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using UnityEngine;

public class PlanetObject : MonoBehaviour
{
    private static readonly int AlbedoCubeId = Shader.PropertyToID("_AlbedoCube");
    private static readonly int DisplacementCubeId = Shader.PropertyToID("_DisplacementCube");
    private static readonly int ColorId = Shader.PropertyToID("_Color");
    private static readonly int SeaLevelId = Shader.PropertyToID("_SeaLevel");
    private static readonly int OceanPresenceId = Shader.PropertyToID("_OceanPresence");
    private static readonly int DisplacementStrengthId = Shader.PropertyToID("_DisplacementStrength");
    private static readonly int OceanShallowColorId = Shader.PropertyToID("_OceanShallowColor");
    private static readonly int OceanDeepColorId = Shader.PropertyToID("_OceanDeepColor");
    private static readonly int RimColorId = Shader.PropertyToID("_RimColor");
    private static readonly int RimIntensityId = Shader.PropertyToID("_RimIntensity");

    public MeshRenderer Body;
    public MeshRenderer Icon;

    [Header("Diorama Planet Bake")]
    public Shader BakeShader;
    public Texture2D TerrainBrush;
    public Texture2D CraterBrush;
    public Texture2D RockNormalBrush;

    private static Mesh _cachedQuadSourceMesh;
    private static Mesh _cachedTriangulatedMesh;

    private RenderTexture _albedoCube;
    private RenderTexture _displacementCube;
    private MaterialPropertyBlock _propertyBlock;

    private void Awake()
    {
        EnsureTriangulatedMesh();
    }

    public void EnsureTriangulatedMesh()
    {
        if (Body == null) return;
        var filter = Body.GetComponent<MeshFilter>();
        if (filter == null) return;
        var source = filter.sharedMesh;
        if (source == null) return;

        bool hasQuads = false;
        for (int s = 0; s < source.subMeshCount; s++)
        {
            if (source.GetTopology(s) == MeshTopology.Quads)
            {
                hasQuads = true;
                break;
            }
        }
        if (!hasQuads) return;

        if (_cachedTriangulatedMesh == null || _cachedQuadSourceMesh != source)
        {
            ReleaseCachedTriangulatedMesh();
            _cachedQuadSourceMesh = source;
            _cachedTriangulatedMesh = CanReadMesh(source)
                ? BuildTriangulatedMesh(source)
                : BuildProceduralCubesphereMesh(32);
        }

        filter.sharedMesh = _cachedTriangulatedMesh;
    }

    private static bool CanReadMesh(Mesh mesh)
    {
#if UNITY_EDITOR
        return mesh != null;
#else
        return mesh != null && mesh.isReadable;
#endif
    }

    private static Mesh BuildTriangulatedMesh(Mesh source)
    {
        var tri = new Mesh
        {
            name = source.name + "_Triangulated",
            hideFlags = HideFlags.HideAndDontSave,
            indexFormat = source.indexFormat,
        };

        tri.vertices = source.vertices;

        var normals = source.normals;
        if (normals != null && normals.Length == tri.vertexCount)
            tri.normals = normals;

        var uv = source.uv;
        if (uv != null && uv.Length == tri.vertexCount)
            tri.uv = uv;

        var uv2 = source.uv2;
        if (uv2 != null && uv2.Length == tri.vertexCount)
            tri.uv2 = uv2;

        var tangents = source.tangents;
        if (tangents != null && tangents.Length == tri.vertexCount)
            tri.tangents = tangents;

        var colors = source.colors;
        if (colors != null && colors.Length == tri.vertexCount)
            tri.colors = colors;

        tri.subMeshCount = source.subMeshCount;
        for (int s = 0; s < source.subMeshCount; s++)
        {
            var topo = source.GetTopology(s);
            var indices = source.GetIndices(s);
            if (topo == MeshTopology.Quads)
            {
                int quadCount = indices.Length / 4;
                var triIndices = new int[quadCount * 6];
                for (int q = 0; q < quadCount; q++)
                {
                    int qi = q * 4;
                    int ti = q * 6;
                    int a = indices[qi];
                    int b = indices[qi + 1];
                    int c = indices[qi + 2];
                    int d = indices[qi + 3];
                    triIndices[ti] = a;
                    triIndices[ti + 1] = b;
                    triIndices[ti + 2] = c;
                    triIndices[ti + 3] = a;
                    triIndices[ti + 4] = c;
                    triIndices[ti + 5] = d;
                }
                tri.SetTriangles(triIndices, s, false);
            }
            else
            {
                tri.SetIndices(indices, topo, s, false);
            }
        }

        tri.bounds = source.bounds;
        tri.UploadMeshData(true);
        return tri;
    }

    private static Mesh BuildProceduralCubesphereMesh(int segmentsPerFace)
    {
        int vertsPerFace = (segmentsPerFace + 1) * (segmentsPerFace + 1);
        int totalVerts = 6 * vertsPerFace;
        int totalIndices = 6 * segmentsPerFace * segmentsPerFace * 6;

        var vertices = new Vector3[totalVerts];
        var normals = new Vector3[totalVerts];
        var tangents = new Vector4[totalVerts];
        var uvs = new Vector2[totalVerts];
        var indices = new int[totalIndices];

        Vector3[] faceNormals =
        {
            Vector3.right, Vector3.left,
            Vector3.up, Vector3.down,
            Vector3.forward, Vector3.back,
        };
        Vector3[] faceAxisU =
        {
            Vector3.back, Vector3.forward,
            Vector3.right, Vector3.right,
            Vector3.right, Vector3.left,
        };
        Vector3[] faceAxisV =
        {
            Vector3.up, Vector3.up,
            Vector3.back, Vector3.forward,
            Vector3.up, Vector3.up,
        };

        int vOffset = 0;
        int iOffset = 0;
        for (int f = 0; f < 6; f++)
        {
            Vector3 n = faceNormals[f];
            Vector3 uAxis = faceAxisU[f];
            Vector3 vAxis = faceAxisV[f];
            int faceBase = vOffset;

            for (int y = 0; y <= segmentsPerFace; y++)
            {
                float fy = (float)y / segmentsPerFace;
                float py = fy * 2f - 1f;
                for (int x = 0; x <= segmentsPerFace; x++)
                {
                    float fx = (float)x / segmentsPerFace;
                    float px = fx * 2f - 1f;
                    Vector3 dir = (n + uAxis * px + vAxis * py).normalized;
                    vertices[vOffset] = dir;
                    normals[vOffset] = dir;
                    Vector3 t = (uAxis - dir * Vector3.Dot(uAxis, dir)).normalized;
                    tangents[vOffset] = new Vector4(t.x, t.y, t.z, 1f);
                    uvs[vOffset] = new Vector2(fx, fy);
                    vOffset++;
                }
            }

            int stride = segmentsPerFace + 1;
            for (int y = 0; y < segmentsPerFace; y++)
            {
                for (int x = 0; x < segmentsPerFace; x++)
                {
                    int a = faceBase + y * stride + x;
                    int b = a + 1;
                    int c = a + stride + 1;
                    int d = a + stride;
                    indices[iOffset++] = a;
                    indices[iOffset++] = c;
                    indices[iOffset++] = b;
                    indices[iOffset++] = a;
                    indices[iOffset++] = d;
                    indices[iOffset++] = c;
                }
            }
        }

        var mesh = new Mesh
        {
            name = "DioramaCubesphere_Triangulated",
            hideFlags = HideFlags.HideAndDontSave,
        };
        mesh.vertices = vertices;
        mesh.normals = normals;
        mesh.tangents = tangents;
        mesh.uv = uvs;
        mesh.SetTriangles(indices, 0, false);
        mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 2f);
        mesh.UploadMeshData(true);
        return mesh;
    }

    private static void ReleaseCachedTriangulatedMesh()
    {
        if (_cachedTriangulatedMesh == null) return;
        if (Application.isPlaying)
            Destroy(_cachedTriangulatedMesh);
        else
            DestroyImmediate(_cachedTriangulatedMesh);
        _cachedTriangulatedMesh = null;
        _cachedQuadSourceMesh = null;
    }

    public void ApplyMaps(Texture albedoCube, Texture dispCube, Color tint)
    {
        var surface = DioramaPlanetSurfaceParams.Default;
        surface.Tint = tint;
        ApplyMaps(albedoCube, dispCube, surface);
    }

    public void ApplyMaps(Texture albedoCube, Texture dispCube, DioramaPlanetSurfaceParams surface)
    {
        ReleaseResources();
        EnsureTriangulatedMesh();

        _albedoCube = albedoCube as RenderTexture;
        _displacementCube = dispCube as RenderTexture;

        if (Body == null) return;

        if (_propertyBlock == null)
            _propertyBlock = new MaterialPropertyBlock();

        Body.GetPropertyBlock(_propertyBlock);
        if (albedoCube != null) _propertyBlock.SetTexture(AlbedoCubeId, albedoCube);
        if (dispCube != null) _propertyBlock.SetTexture(DisplacementCubeId, dispCube);
        _propertyBlock.SetColor(ColorId, surface.Tint);
        _propertyBlock.SetFloat(SeaLevelId, surface.SeaLevel);
        _propertyBlock.SetFloat(OceanPresenceId, surface.OceanPresence);
        _propertyBlock.SetFloat(DisplacementStrengthId, surface.DisplacementStrength);
        _propertyBlock.SetColor(OceanShallowColorId, surface.OceanShallowColor);
        _propertyBlock.SetColor(OceanDeepColorId, surface.OceanDeepColor);
        _propertyBlock.SetColor(RimColorId, surface.RimColor);
        _propertyBlock.SetFloat(RimIntensityId, surface.RimIntensity);
        Body.SetPropertyBlock(_propertyBlock);
    }

    public void ReleaseResources()
    {
        if (Body != null && _propertyBlock != null)
        {
            _propertyBlock.Clear();
            Body.SetPropertyBlock(null);
        }

        ReleaseRT(ref _albedoCube);
        ReleaseRT(ref _displacementCube);
    }

    private static void ReleaseRT(ref RenderTexture rt)
    {
        if (rt == null) return;
        if (rt.IsCreated())
            rt.Release();
        if (Application.isPlaying)
            Destroy(rt);
        else
            DestroyImmediate(rt);
        rt = null;
    }

    private void OnDestroy()
    {
        ReleaseResources();
    }
}
