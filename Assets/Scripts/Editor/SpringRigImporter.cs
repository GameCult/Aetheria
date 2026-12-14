/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Aetheria.FaunaDisplay;
using Newtonsoft.Json.Linq;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Rendering;

namespace Aetheria.EditorTools
{
    /// <summary>
    /// A .springrig file is a rig GLB (Brokkr's recipe export: a mesh, one skin, VRMC_springBone) and the one committed source of a
    /// fauna rig asset (campaign aetheria-fauna, cut whale-rig-leviathan-asset). The importer derives from its bytes, and commits
    /// nothing derived: the mesh in SpringSkin's layout, the base colour as a BC7 texture with mips, a material on Aetheria/FaunaSkinned,
    /// a TextAsset of the GLB with its image bytes zeroed (SpringRig parses it at Awake; the rig reads no image), and a main object with
    /// MeshFilter, MeshRenderer and SpringRig. SpringRigData.FromGlb decides whether the rig is acceptable and adds no rule here; glTFast
    /// supplies the mesh in the same handedness as the rig (SpringRigData's mirror) and is used here and in VerifyGlb only.
    /// </summary>
    // The version is bumped whenever the importer's product changes (a Library keeps what an older importer made); the dependency on this
    // script's own file reimports on any edit of it, so a forgotten bump cannot leave a stale asset behind.
    [ScriptedImporter(2, "springrig")]
    public sealed class SpringRigImporter : ScriptedImporter
    {
        public SwimSettings Swim = new SwimSettings { AmplitudeDegrees = 9f, PeriodSeconds = 3.2f, PhasePerBone = 0.1f, Axis = new float3(1, 0, 0) };
        [Tooltip("The base colour is scaled down to at most this many texels a side before it is compressed.")]
        public int MaxTextureSize = 4096;

        public override void OnImportAsset(AssetImportContext ctx)
        {
            byte[] glb = File.ReadAllBytes(ctx.assetPath);
            try { SpringRigData.FromGlb(glb); }
            catch (Exception e) { ctx.LogImportError($"{ctx.assetPath}: not an acceptable rig: {e.Message}"); return; }

            var (json, binAt) = Chunks(glb);
            var mesh = ImportMesh(glb, out string refusal);
            if (mesh == null) { ctx.LogImportError($"{ctx.assetPath}: {refusal}"); return; }
            mesh.name = "mesh";

            ctx.DependsOnSourceAsset("Assets/Scripts/Editor/SpringRigImporter.cs");
            ctx.DependsOnSourceAsset("Assets/Shaders/FaunaSkinned.shader");   // the material needs the shader imported first, and reimports with it
            var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/FaunaSkinned.shader")
                ?? Shader.Find("Aetheria/FaunaSkinned");
            if (shader == null) { ctx.LogImportError($"{ctx.assetPath}: shader Aetheria/FaunaSkinned not found"); return; }
            var material = new Material(shader) { name = "material" };
            var materialIndex = json["meshes"]?[0]?["primitives"]?[0]?["material"];
            var pbr = materialIndex == null ? null : json["materials"]?[(int)materialIndex]?["pbrMetallicRoughness"];
            material.SetFloat("_Glossiness", 1f - ((float?)pbr?["roughnessFactor"] ?? 1f));
            material.SetFloat("_Metallic", 0f);
            Texture2D albedo = null;
            var image = BaseColorImage(json, binAt, glb);
            if (image != null)
            {
                albedo = Albedo(image, Math.Max(MaxTextureSize, 4));
                albedo.name = "albedo";
                material.SetTexture("_MainTex", albedo);
            }

            // The rig's bytes with every image's bytes zeroed: FromGlb reads JSON and BIN only, and zeros compress.
            var rigBytes = (byte[])glb.Clone();
            foreach (var each in json["images"] as JArray ?? new JArray())
                if (each["bufferView"] != null)
                {
                    var view = json["bufferViews"][(int)each["bufferView"]];
                    Array.Clear(rigBytes, binAt + ((int?)view["byteOffset"] ?? 0), (int)view["byteLength"]);
                }
            var rig = new TextAsset(rigBytes) { name = "rig" };

            var go = new GameObject(Path.GetFileNameWithoutExtension(ctx.assetPath));
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            var spring = go.AddComponent<SpringRig>();
            spring.Renderer = renderer;
            spring.Rig = rig;
            spring.Swim = Swim;

            ctx.AddObjectToAsset("main", go);
            ctx.SetMainObject(go);
            ctx.AddObjectToAsset("mesh", mesh);
            ctx.AddObjectToAsset("material", material);
            ctx.AddObjectToAsset("rig", rig);
            if (albedo != null) ctx.AddObjectToAsset("albedo", albedo);
        }

        // glTFast loads the GLB and instantiates it once; the one skinned mesh is repacked into SpringSkin's layout.
        static Mesh ImportMesh(byte[] glb, out string refusal)
        {
            refusal = null;
            var gltf = new GLTFast.GltfImport(deferAgent: new GLTFast.UninterruptedDeferAgent());
            var root = new GameObject("springrig-import");
            try
            {
                bool ok = RunSync(async () => await gltf.Load(glb) && await gltf.InstantiateMainSceneAsync(root.transform));
                var skinned = root.GetComponentsInChildren<SkinnedMeshRenderer>();
                if (!ok || skinned.Length != 1) { refusal = ok ? $"expected one skinned mesh, glTFast made {skinned.Length}" : "glTFast did not import the GLB"; return null; }
                var src = skinned[0].sharedMesh;
                var weights = src.boneWeights;
                var uv = src.uv;
                return Pack(src.vertices, src.normals, uv.Length == src.vertexCount ? uv : new Vector2[src.vertexCount],
                    weights.Select(w => new Vector4(w.weight0, w.weight1, w.weight2, w.weight3)).ToArray(),
                    weights.SelectMany(w => new[] { (uint)w.boneIndex0, (uint)w.boneIndex1, (uint)w.boneIndex2, (uint)w.boneIndex3 }).ToArray(),
                    src.triangles);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                gltf.Dispose();
            }
        }

        // The mesh as SpringSkin reads it: position and normal in stream 0, uv in 1, blend weights (Float32x4) and indices (UInt32x4)
        // in 2. bones holds four indices per vertex. Also the layout of every synthetic mesh the checks build.
        public static Mesh Pack(Vector3[] position, Vector3[] normal, Vector2[] uv, Vector4[] weight, uint[] bones, int[] triangles)
        {
            int n = position.Length;
            var mesh = new Mesh { indexFormat = IndexFormat.UInt32 };
            mesh.SetVertexBufferParams(n,
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
                new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3, 0),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 1),
                new VertexAttributeDescriptor(VertexAttribute.BlendWeight, VertexAttributeFormat.Float32, 4, 2),
                new VertexAttributeDescriptor(VertexAttribute.BlendIndices, VertexAttributeFormat.UInt32, 4, 2));
            // Unity wants position and normal, texcoords and the blend pair in streams 0, 1, 2 for a skinned mesh, and warns otherwise.
            var stream0 = new float[n * 6]; var stream2 = new byte[n * 32];
            for (int i = 0; i < n; i++)
            {
                Buffer.BlockCopy(new[] { position[i].x, position[i].y, position[i].z, normal[i].x, normal[i].y, normal[i].z }, 0, stream0, i * 24, 24);
                Buffer.BlockCopy(new[] { weight[i].x, weight[i].y, weight[i].z, weight[i].w }, 0, stream2, i * 32, 16);
                Buffer.BlockCopy(bones, i * 16, stream2, i * 32 + 16, 16);
            }
            mesh.SetVertexBufferData(stream0, 0, 0, n * 6, 0);
            mesh.SetVertexBufferData(uv, 0, 0, n, 1);
            mesh.SetVertexBufferData(stream2, 0, 0, stream2.Length, 2);
            mesh.SetIndexBufferParams(triangles.Length, IndexFormat.UInt32);
            mesh.SetIndexBufferData(triangles, 0, 0, triangles.Length);
            mesh.subMeshCount = 1;
            mesh.SetSubMesh(0, new SubMeshDescriptor(0, triangles.Length));
            mesh.RecalculateBounds();
            return mesh;
        }

        // The bytes of the image the first primitive's material names as its base colour, or null.
        static byte[] BaseColorImage(JObject json, int binAt, byte[] glb)
        {
            var material = json["meshes"]?[0]?["primitives"]?[0]?["material"];
            var index = material == null ? null : json["materials"]?[(int)material]?["pbrMetallicRoughness"]?["baseColorTexture"]?["index"];
            var source = index == null ? null : json["textures"]?[(int)index]?["source"];
            var view = source == null ? null : json["images"]?[(int)source]?["bufferView"];
            if (view == null) return null;
            var v = json["bufferViews"][(int)view];
            var bytes = new byte[(int)v["byteLength"]];
            Buffer.BlockCopy(glb, binAt + ((int?)v["byteOffset"] ?? 0), bytes, 0, bytes.Length);
            return bytes;
        }

        // sRGB, mips, BC7. Scaled down first when larger than max. Every step is CPU work on the image's pixels (decode, area average,
        // mip chain, BC7), so the product is the same with or without a graphics device (-nographics batch imports, CI, cache producers).
        static Texture2D Albedo(byte[] image, int max)
        {
            var decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false, false);
            if (!decoded.LoadImage(image, false)) { UnityEngine.Object.DestroyImmediate(decoded); return null; }
            int w = decoded.width, h = decoded.height, side = Math.Max(w, h);
            var pixels = decoded.GetPixels32();
            UnityEngine.Object.DestroyImmediate(decoded);
            if (side > max)
            {
                int tw = Math.Max(1, w * max / side), th = Math.Max(1, h * max / side);
                pixels = AreaAverage(pixels, w, h, tw, th);
                w = tw; h = th;
            }
            var texture = new Texture2D(w, h, TextureFormat.RGBA32, true, false);
            texture.SetPixels32(pixels);
            texture.Apply(true);
            EditorUtility.CompressTexture(texture, TextureFormat.BC7, TextureCompressionQuality.Normal);
            return texture;
        }

        // Each target pixel is the mean of the source pixels it covers (box filter by source index ranges).
        static Color32[] AreaAverage(Color32[] src, int w, int h, int tw, int th)
        {
            var dst = new Color32[tw * th];
            for (int y = 0; y < th; y++)
            {
                int y0 = y * h / th, y1 = Math.Max(y0 + 1, (y + 1) * h / th);
                for (int x = 0; x < tw; x++)
                {
                    int x0 = x * w / tw, x1 = Math.Max(x0 + 1, (x + 1) * w / tw);
                    int r = 0, g = 0, bl = 0, a = 0, n = 0;
                    for (int sy = y0; sy < y1; sy++)
                        for (int sx = x0; sx < x1; sx++) { var p = src[sy * w + sx]; r += p.r; g += p.g; bl += p.b; a += p.a; n++; }
                    dst[y * tw + x] = new Color32((byte)((r + n / 2) / n), (byte)((g + n / 2) / n), (byte)((bl + n / 2) / n), (byte)((a + n / 2) / n));
                }
            }
            return dst;
        }

        // The JSON chunk and the offset of the BIN chunk's data (the container SpringRigData.FromGlb reads).
        static (JObject json, int binAt) Chunks(byte[] glb)
        {
            JObject json = null; int binAt = -1;
            for (int at = 12; at + 8 <= glb.Length;)
            {
                int length = (int)BitConverter.ToUInt32(glb, at);
                uint type = BitConverter.ToUInt32(glb, at + 4);
                if (type == 0x4E4F534A) json = JObject.Parse(Encoding.UTF8.GetString(glb, at + 8, length));
                else if (type == 0x004E4942 && binAt < 0) binAt = at + 8;
                at += 8 + length;
            }
            return (json, binAt);
        }

        // glTFast's own importer drives its loader to completion this way (its AsyncHelpers.RunSync is internal): a context that runs
        // every continuation on this thread, so Unity's API is only touched from it.
        static bool RunSync(Func<Task<bool>> work)
        {
            var previous = SynchronizationContext.Current;
            var loop = new Loop();
            SynchronizationContext.SetSynchronizationContext(loop);
            try { return loop.Run(work); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }

        sealed class Loop : SynchronizationContext
        {
            readonly Queue<(SendOrPostCallback, object)> _queue = new Queue<(SendOrPostCallback, object)>();
            readonly AutoResetEvent _wake = new AutoResetEvent(false);

            public override void Post(SendOrPostCallback d, object state) { lock (_queue) _queue.Enqueue((d, state)); _wake.Set(); }

            public bool Run(Func<Task<bool>> work)
            {
                var task = work();
                task.ContinueWith(_ => _wake.Set(), TaskScheduler.Default);
                while (!task.IsCompleted)
                {
                    (SendOrPostCallback, object) item = default; bool any;
                    lock (_queue) { any = _queue.Count > 0; if (any) item = _queue.Dequeue(); }
                    if (any) item.Item1(item.Item2); else _wake.WaitOne(50);
                }
                return task.GetAwaiter().GetResult();
            }
        }
    }
}
