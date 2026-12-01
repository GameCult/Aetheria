using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

/// <summary>
/// The C# side of isoline extraction (campaign aetheria-release, cuts isoline-extraction and isoline-chain-arclength): the one owner of the segment
/// buffer. Extract records the dispatches of Assets/Shaders/IsolineExtract.compute onto a command buffer; the compute
/// shader evaluates d and its gradient in closed form from the lowered well terms (GravityLowering.GravityTerms,
/// bound explicitly) at each sample point of a grid the caller chooses, and decides which segments exist and every attribute they
/// carry. The chain kernels, recorded after Finish, rank each ray chain in place and leave s as arclength from its tail. Nothing here reads a result back or edits a segment, and no texture is a source of d.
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

    /// <summary>The levels to extract. Contour levels are
    /// Start + i * Range / (ContourCount - 1), i = 1..ContourCount.</summary>
    public readonly struct IsolineLevels
    {
        public readonly float Start, Range, SlopeEpsilon;
        public readonly int ContourCount, RayCount;

        public IsolineLevels(float start, float range, float slopeEpsilon, int contourCount = 21, int rayCount = 12)
        {
            Start = start;
            Range = range;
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
    static readonly int ArgsId = Shader.PropertyToID("_Args");
    static readonly int TableId = Shader.PropertyToID("_Table");
    static readonly int ChainStatsId = Shader.PropertyToID("_ChainStats");
    static readonly int LinkInId = Shader.PropertyToID("_LinkIn");
    static readonly int LinkOutId = Shader.PropertyToID("_LinkOut");
    static readonly uint[] Zero = new uint[2];
    static readonly uint[] ZeroStats = new uint[4];

    /// <summary>How far Extract records: the Sample kernel alone, through the segments (March and Finish), or through the chains
    /// (the shipped path). The shorter ones are cost probes.</summary>
    public enum Stage { Sample, Segments, Chains }

    readonly ComputeShader _shader;
    readonly int _sample, _march, _finish, _chainClear, _chainInsert, _chainLink, _chainJump, _chainEmit;
    readonly GraphicsBuffer _table, _linkA, _linkB, _args;
    RenderTexture _samples;

    /// <summary>The last grid's (gx, gy, d, |g|) per sample: per-frame scratch, exposed for the smokes' reads.</summary>
    public RenderTexture Samples => _samples;

    /// <summary>The segment buffer, IsoSegment[backing]; overwritten by each Extract.</summary>
    public GraphicsBuffer Segments { get; }

    /// <summary>uint[2]: [0] segments written (at most Capacity), [1] segments requested (overflow when above Capacity).</summary>
    public GraphicsBuffer Count { get; }

    /// <summary>uint[4]: [0] chain heads, [1] orientation conflicts, [2] unterminated segments, [3] hash table overflows. Never read
    /// back by runtime code.</summary>
    public GraphicsBuffer ChainStats { get; }

    /// <summary>The most segments Extract writes.</summary>
    public int Capacity { get; }

    /// <param name="backing">Segments the buffer holds, at least capacity; Extract never writes past Capacity.
    /// Larger only where a check needs room past the guard.</param>
    public IsolineExtractor(ComputeShader shader, int capacity, int backing = 0)
    {
        // Finish sizes the table at the next power of two of 4 x count and ChainClear runs 256 slots to a group, at most 65535 groups:
        // the table may not pass 2^23 slots, so the count (at most Capacity) may not pass 2^21. Per-segment dispatches, 64 to a group,
        // then stay under 32768 groups.
        if (capacity > 1 << 21) throw new System.ArgumentOutOfRangeException(nameof(capacity), capacity, "ChainClear would need more than 65535 groups");
        _shader = shader;
        Capacity = capacity;
        _sample = shader.FindKernel("Sample");
        _march = shader.FindKernel("March");
        _finish = shader.FindKernel("Finish");
        _chainClear = shader.FindKernel("ChainClear");
        _chainInsert = shader.FindKernel("ChainInsert");
        _chainLink = shader.FindKernel("ChainLink");
        _chainJump = shader.FindKernel("ChainJump");
        _chainEmit = shader.FindKernel("ChainEmit");
        Segments = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(capacity, backing), Marshal.SizeOf<IsoSegment>());
        Count = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 2, sizeof(uint));
        ChainStats = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 4, sizeof(uint));
        // per-frame scratch of the chain kernels: a table of at least four slots per segment, three words each; ping-pong links; args
        var slots = 64;
        while (slots < 4L * Capacity) slots *= 2;
        _table = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 3 * slots, sizeof(uint));
        _linkA = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(capacity, 1), 2 * sizeof(uint));
        _linkB = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(capacity, 1), 2 * sizeof(uint));
        _args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 8, sizeof(uint));
    }

    /// <summary>
    /// Records the extraction of the zone field on a sample grid of size.x * size.y points: sample (x, y) sits at
    /// worldOrigin + (x, y) * worldPerTexel in world xz, the step signed per axis. The grid is the caller's, chosen per view.
    /// upTo cuts the recording short for cost probes.
    /// </summary>
    public void Extract(CommandBuffer cmd, in GravityLowering.GravityTerms terms, Vector2 worldOrigin, Vector2 worldPerTexel,
        Vector2Int size, IsolineLevels levels, Stage upTo = Stage.Chains)
    {
        if (_samples == null || _samples.width != size.x || _samples.height != size.y)
        {
            Release(ref _samples);
            _samples = Scratch(size.x, size.y, GraphicsFormat.R32G32B32A32_SFloat);
        }

        cmd.SetBufferData(Count, Zero);
        cmd.SetBufferData(ChainStats, ZeroStats);
        cmd.SetComputeIntParams(_shader, "_Size", size.x, size.y);
        cmd.SetComputeVectorParam(_shader, "_Origin", worldOrigin);
        cmd.SetComputeVectorParam(_shader, "_PerTexel", worldPerTexel);
        cmd.SetComputeFloatParam(_shader, "_Start", levels.Start);
        cmd.SetComputeFloatParam(_shader, "_Range", levels.Range);
        cmd.SetComputeIntParam(_shader, "_ContourCount", levels.ContourCount);
        cmd.SetComputeIntParam(_shader, "_RayCount", levels.RayCount);
        cmd.SetComputeFloatParam(_shader, "_SlopeEpsilon", levels.SlopeEpsilon);
        cmd.SetComputeIntParam(_shader, "_Capacity", Capacity);

        var groupsX = (size.x + 7) / 8;
        var groupsY = (size.y + 7) / 8;
        cmd.SetComputeBufferParam(_shader, _sample, WellsId, terms.Buffer);
        cmd.SetComputeIntParam(_shader, WellCountId, terms.Count);
        cmd.SetComputeFloatParam(_shader, ExaggerationId, terms.Exaggeration);
        cmd.SetComputeTextureParam(_shader, _sample, SampleOut, _samples);
        cmd.DispatchCompute(_shader, _sample, groupsX, groupsY, 1);
        if (upTo == Stage.Sample) return;

        cmd.SetComputeTextureParam(_shader, _march, SampleIn, _samples);
        cmd.SetComputeBufferParam(_shader, _march, SegmentsId, Segments);
        cmd.SetComputeBufferParam(_shader, _march, CountId, Count);
        cmd.DispatchCompute(_shader, _march, groupsX, groupsY, 1);

        RecordFinishAndChains(cmd, size, upTo);
    }

    /// <summary>Records Finish and, unless upTo stops short, the chain kernels over the segments and Count already in the buffers: what
    /// Extract appends after March. Fixtures call it over segments they wrote themselves (Count[0] and [1] set).</summary>
    public void RecordFinishAndChains(CommandBuffer cmd, Vector2Int size, Stage upTo = Stage.Chains)
    {
        cmd.SetComputeIntParam(_shader, "_Capacity", Capacity);
        cmd.SetComputeBufferParam(_shader, _finish, CountId, Count);
        cmd.SetComputeBufferParam(_shader, _finish, ArgsId, _args);
        cmd.DispatchCompute(_shader, _finish, 1, 1, 1);
        if (upTo == Stage.Segments) return;

        // Chains: s on the rays is the arclength from each chain's tail, J passes of pointer jumping reaching 2^J segments.
        var jumps = Mathf.Clamp(Mathf.CeilToInt(Mathf.Log(4f * (size.x + size.y), 2f)), 8, 20);
        void Bind(int kernel)
        {
            cmd.SetComputeBufferParam(_shader, kernel, SegmentsId, Segments);
            cmd.SetComputeBufferParam(_shader, kernel, CountId, Count);
            cmd.SetComputeBufferParam(_shader, kernel, ArgsId, _args);
            cmd.SetComputeBufferParam(_shader, kernel, TableId, _table);
            cmd.SetComputeBufferParam(_shader, kernel, ChainStatsId, ChainStats);
        }
        Bind(_chainClear);
        cmd.DispatchCompute(_shader, _chainClear, _args, 12);
        Bind(_chainInsert);
        cmd.DispatchCompute(_shader, _chainInsert, _args, 0);
        Bind(_chainLink);
        cmd.SetComputeBufferParam(_shader, _chainLink, LinkOutId, _linkA);
        cmd.DispatchCompute(_shader, _chainLink, _args, 0);
        for (var pass = 0; pass < jumps; pass++)
        {
            Bind(_chainJump);
            cmd.SetComputeBufferParam(_shader, _chainJump, LinkInId, pass % 2 == 0 ? _linkA : _linkB);
            cmd.SetComputeBufferParam(_shader, _chainJump, LinkOutId, pass % 2 == 0 ? _linkB : _linkA);
            cmd.DispatchCompute(_shader, _chainJump, _args, 0);
        }
        Bind(_chainEmit);
        cmd.SetComputeBufferParam(_shader, _chainEmit, LinkInId, jumps % 2 == 0 ? _linkA : _linkB);
        cmd.DispatchCompute(_shader, _chainEmit, _args, 0);
    }

    public void Release()
    {
        Release(ref _samples);
        Segments.Release();
        Count.Release();
        ChainStats.Release();
        _table.Release();
        _linkA.Release();
        _linkB.Release();
        _args.Release();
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
