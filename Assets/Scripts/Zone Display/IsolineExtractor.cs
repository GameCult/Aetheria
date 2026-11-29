using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

/// <summary>
/// The C# side of isoline extraction (campaign aetheria-release, cut isoline-extraction): the one owner of the segment
/// buffer. Extract records the dispatches of Assets/Shaders/IsolineExtract.compute onto a command buffer; the compute
/// shader evaluates d, its gradient and its Hessian in closed form from the lowered well terms (GravityLowering.GravityTerms,
/// bound explicitly) at each sample point of a grid the caller chooses, and decides which segments exist and every attribute they
/// carry. Nothing here reads a result back or edits a segment, and no texture is a source of d.
/// </summary>
public sealed class IsolineExtractor
{
    /// <summary>Mirrors IsoSegment of Assets/Shaders/IsolineSegment.hlsl: 12 words.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct IsoSegment
    {
        public Vector2 a, b;
        public float sA, sB;
        public float slopeA, slopeB;
        public float depthA, depthB;
        public uint key;
        public uint cell;
    }

    /// <summary>The levels to extract and the clamps of the along-line parameter. Contour levels are
    /// Start + i * Range / (ContourCount - 1), i = 1..ContourCount.</summary>
    public readonly struct IsolineLevels
    {
        public readonly float Start, Range, RhoMax, SlopeEpsilon;
        public readonly int ContourCount, RayCount;

        public IsolineLevels(float start, float range, float rhoMax, float slopeEpsilon, int contourCount = 21, int rayCount = 12)
        {
            Start = start;
            Range = range;
            RhoMax = rhoMax;
            SlopeEpsilon = slopeEpsilon;
            ContourCount = contourCount;
            RayCount = rayCount;
        }
    }

    static readonly int SampleOut = Shader.PropertyToID("_SampleOut");
    static readonly int SampleIn = Shader.PropertyToID("_SampleIn");
    static readonly int WellsId = Shader.PropertyToID("_GravityWells");
    static readonly int WellCountId = Shader.PropertyToID("_GravityWellCount");
    static readonly int ExaggerationId = Shader.PropertyToID("_HeightExaggeration");
    static readonly int SegmentsId = Shader.PropertyToID("_Segments");
    static readonly int CountId = Shader.PropertyToID("_Count");
    static readonly uint[] Zero = new uint[2];

    readonly ComputeShader _shader;
    readonly int _sample, _march, _finish;
    RenderTexture _samples;

    /// <summary>The last grid's (gx, gy, d, rho) per sample: per-frame scratch, exposed for the smokes' reads.</summary>
    public RenderTexture Samples => _samples;

    /// <summary>The segment buffer, IsoSegment[backing]; overwritten by each Extract.</summary>
    public GraphicsBuffer Segments { get; }

    /// <summary>uint[2]: [0] segments written (at most Capacity), [1] segments requested (overflow when above Capacity).</summary>
    public GraphicsBuffer Count { get; }

    /// <summary>The most segments Extract writes.</summary>
    public int Capacity { get; }

    /// <param name="backing">Segments the buffer holds, at least capacity; Extract never writes past Capacity.
    /// Larger only where a check needs room past the guard.</param>
    public IsolineExtractor(ComputeShader shader, int capacity, int backing = 0)
    {
        _shader = shader;
        Capacity = capacity;
        _sample = shader.FindKernel("Sample");
        _march = shader.FindKernel("March");
        _finish = shader.FindKernel("Finish");
        Segments = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(capacity, backing), Marshal.SizeOf<IsoSegment>());
        Count = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 2, sizeof(uint));
    }

    /// <summary>
    /// Records the extraction of the zone field on a sample grid of size.x * size.y points: sample (x, y) sits at
    /// worldOrigin + (x, y) * worldPerTexel in world xz, the step signed per axis. The grid is the caller's, chosen per view.
    /// sampleOnly records the Sample kernel alone (cost probes).
    /// </summary>
    public void Extract(CommandBuffer cmd, in GravityLowering.GravityTerms terms, Vector2 worldOrigin, Vector2 worldPerTexel,
        Vector2Int size, IsolineLevels levels, bool sampleOnly = false)
    {
        if (_samples == null || _samples.width != size.x || _samples.height != size.y)
        {
            Release(ref _samples);
            _samples = Scratch(size.x, size.y, GraphicsFormat.R32G32B32A32_SFloat);
        }

        cmd.SetBufferData(Count, Zero);
        cmd.SetComputeIntParams(_shader, "_Size", size.x, size.y);
        cmd.SetComputeVectorParam(_shader, "_Origin", worldOrigin);
        cmd.SetComputeVectorParam(_shader, "_PerTexel", worldPerTexel);
        cmd.SetComputeFloatParam(_shader, "_Start", levels.Start);
        cmd.SetComputeFloatParam(_shader, "_Range", levels.Range);
        cmd.SetComputeIntParam(_shader, "_ContourCount", levels.ContourCount);
        cmd.SetComputeIntParam(_shader, "_RayCount", levels.RayCount);
        cmd.SetComputeFloatParam(_shader, "_RhoMax", levels.RhoMax);
        cmd.SetComputeFloatParam(_shader, "_SlopeEpsilon", levels.SlopeEpsilon);
        cmd.SetComputeIntParam(_shader, "_Capacity", Capacity);

        var groupsX = (size.x + 7) / 8;
        var groupsY = (size.y + 7) / 8;
        cmd.SetComputeBufferParam(_shader, _sample, WellsId, terms.Buffer);
        cmd.SetComputeIntParam(_shader, WellCountId, terms.Count);
        cmd.SetComputeFloatParam(_shader, ExaggerationId, terms.Exaggeration);
        cmd.SetComputeTextureParam(_shader, _sample, SampleOut, _samples);
        cmd.DispatchCompute(_shader, _sample, groupsX, groupsY, 1);
        if (sampleOnly) return;   // cost probes only

        cmd.SetComputeTextureParam(_shader, _march, SampleIn, _samples);
        cmd.SetComputeBufferParam(_shader, _march, SegmentsId, Segments);
        cmd.SetComputeBufferParam(_shader, _march, CountId, Count);
        cmd.DispatchCompute(_shader, _march, groupsX, groupsY, 1);

        cmd.SetComputeBufferParam(_shader, _finish, CountId, Count);
        cmd.DispatchCompute(_shader, _finish, 1, 1, 1);
    }

    public void Release()
    {
        Release(ref _samples);
        Segments.Release();
        Count.Release();
    }

    static RenderTexture Scratch(int width, int height, GraphicsFormat format)
    {
        var texture = new RenderTexture(width, height, 0, format)
            { enableRandomWrite = true, filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
        texture.Create();
        return texture;
    }

    static void Release(ref RenderTexture texture)
    {
        if (texture == null) return;
        texture.Release();
        Object.DestroyImmediate(texture);
        texture = null;
    }
}
