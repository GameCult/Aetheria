using System;
using UnityEngine;
using UnityEngine.Rendering;
using static IsolineExtractor;

/// <summary>
/// The look of an isoline view (campaign aetheria-release, cut isoline-renderer): per family and shared values, in pixels
/// and world units, so a view's look does not change with its zoom except through Period and the width values the caller
/// chooses. Defaults reproduce the minimap's Minimap Gravity Lines.mat at the default minimap zoom (Settings.asset,
/// MinimapZoomLevels [250 500 1000 2000 4000], DefaultMinimapZoom 3 = 2000 u over 128 texels, so 31.25 u per texel).
/// </summary>
[Serializable]
public struct IsolineLook
{
    [Serializable]
    public struct Family
    {
        public Color Base;          // hue at zero slope, linear HDR
        public float W;             // line width, pixels
        public float Sigma;         // prefilter sigma, pixels
        public float G;             // glow peak
        public float SigmaG;        // glow sigma, pixels
        public float Period;        // dash period along s, world units; 0 is solid
        public float Duty;          // share of the period that is ink
        public float Speed;         // periods per second, toward greater depth
        public float Bloom;         // brightness added per unit of line density above one
        public float SigmaD;        // density kernel sigma, pixels
    }

    public Family Contour, Ray;
    public Color Danger;
    public float DangerSteepness;   // smoothstep upper edge of the danger blend
    public float DangerSlope;       // slope (depth per world unit) at which the danger blend reaches 1: _Scale 10 / 31.25 u per texel
    public float RaySlope;          // slope at which a ray reaches full brightness
    public float Exposure;

    /// <summary>The binning dilation R in pixels: the farthest any family's ink, glow or density reaches.</summary>
    public float Dilation => Mathf.Max(Reach(Contour), Reach(Ray));

    static float Reach(Family f) => Mathf.Max(0.5f * f.W + 3f * f.Sigma, Mathf.Max(3f * f.SigmaG, 3f * f.SigmaD));

    // Values of Minimap Gravity Lines.mat: _Color (0, .4, .6), _AngleColor (1.498, 0, 1.2706) at alpha .5 (so rgb x .5),
    // _DangerColor (2.670, .2237, 0), _DangerSteepness 1.5. The material's widths are in field texels (_LineWidth .15 to
    // _LineWidth * _LineFade = .75 for contours); at the minimap's 2 px per texel that is a core about 0.6 px wide fading out
    // by 3 px, which W 1.5 px with sigma 0.75 px matches. Its ray width is an angle (.05 of pi), so its pixel width grew
    // with the radius: here a ray is as wide as a contour. Glow, bloom, the dash values and the density sigma are new.
    public static IsolineLook Default => new IsolineLook
    {
        Contour = new Family
        {
            Base = new Color(0f, .4f, .6f), W = 1.5f, Sigma = .75f, G = .25f, SigmaG = 2.5f,
            Period = 0f, Duty = 1f, Speed = 0f, Bloom = .5f, SigmaD = 3f
        },
        Ray = new Family
        {
            Base = new Color(.749f, 0f, .635f), W = 1.5f, Sigma = .75f, G = .2f, SigmaG = 2.5f,
            Period = 160f, Duty = .5f, Speed = .35f, Bloom = .25f, SigmaD = 3f
        },
        Danger = new Color(2.670157f, .22367807f, 0f),
        DangerSteepness = 1.5f,
        DangerSlope = 10f / 31.25f,
        RaySlope = 10f / 31.25f,
        Exposure = 1f
    };
}

/// <summary>
/// One view's isoline pass: the one owner of its IsolineExtractor and of the tile buffers. Record puts the extraction and
/// the six kernels of Assets/Shaders/IsolineRender.compute onto the caller's command buffer; nothing is read back and
/// nothing on the CPU draws, bins or edits a line. Nothing in the frame calls it yet.
/// </summary>
public sealed class IsolineRenderer
{
    /// <summary>Words after the pool's capacity, left for a check that the scatter guard holds.</summary>
    public const int PoolGuardWords = 16;
    /// <summary>The plane in front of the eye, in clip w (the game cameras' near clip), that segments are clipped to.
    /// Nearer, the pixel coordinates of a clipped end reach 1e6 and float precision costs a third of a pixel.</summary>
    public const float NearW = 0.3f;
    /// <summary>Most kernels Draw records: Args Clear Bin Scan Scatter Shade.</summary>
    public const int KernelCount = 6;

    static readonly int SegmentsId = Shader.PropertyToID("_Segments");
    static readonly int CountId = Shader.PropertyToID("_Count");
    static readonly int ArgsId = Shader.PropertyToID("_Args");
    static readonly int ScreenId = Shader.PropertyToID("_Screen");
    static readonly int TileCountId = Shader.PropertyToID("_TileCount");
    static readonly int TileOffsetId = Shader.PropertyToID("_TileOffset");
    static readonly int TileCursorId = Shader.PropertyToID("_TileCursor");
    static readonly int PoolId = Shader.PropertyToID("_Pool");
    static readonly int ScreenInId = Shader.PropertyToID("_ScreenIn");
    static readonly int TileCountInId = Shader.PropertyToID("_TileCountIn");
    static readonly int TileOffsetInId = Shader.PropertyToID("_TileOffsetIn");
    static readonly int PoolInId = Shader.PropertyToID("_PoolIn");
    static readonly int StatsId = Shader.PropertyToID("_Stats");
    static readonly int TargetId = Shader.PropertyToID("_Target");

    readonly ComputeShader _shader;
    readonly IsolineExtractor _extractor;
    readonly int _args, _clear, _bin, _scan, _scatter, _shade;
    readonly LocalKeyword _raw;
    readonly int _poolCapacity;
    readonly GraphicsBuffer _screen, _argsBuffer;
    GraphicsBuffer _tileCount, _tileOffset, _tileCursor;
    int _tiles;

    /// <summary>uint[6]: tile entries requested, entries written, truncated entries, segments drawn, extraction Count[0]
    /// (written), extraction Count[1] (requested). Overflow of the extractor shows here without a readback in the
    /// renderer: written below requested means the drawn subset is arbitrary, so capacity must never bind.</summary>
    public GraphicsBuffer Stats { get; }

    /// <summary>The tile lists' pool, poolCapacity entries and PoolGuardWords after them.</summary>
    public GraphicsBuffer Pool { get; }

    /// <summary>This renderer's extractor, the owner of the segments it draws from Record.</summary>
    public IsolineExtractor Extractor => _extractor;

    /// <summary>Smoke-only: a dilation in pixels used in place of the look's, or negative for the look's.</summary>
    public float DilationOverride = -1f;

    public IsolineRenderer(ComputeShader extract, ComputeShader render, int segmentCapacity, int poolCapacity)
    {
        _shader = render;
        _poolCapacity = poolCapacity;
        _extractor = new IsolineExtractor(extract, segmentCapacity);
        _args = render.FindKernel("Args");
        _clear = render.FindKernel("Clear");
        _bin = render.FindKernel("Bin");
        _scan = render.FindKernel("Scan");
        _scatter = render.FindKernel("Scatter");
        _shade = render.FindKernel("Shade");
        _raw = new LocalKeyword(render, "ISOLINE_RAW");
        _screen = new GraphicsBuffer(GraphicsBuffer.Target.Structured, segmentCapacity, 8 * sizeof(float));
        _argsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 3, sizeof(uint));
        Pool = new GraphicsBuffer(GraphicsBuffer.Target.Structured, poolCapacity + PoolGuardWords, sizeof(uint));
        Stats = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 6, sizeof(uint));
    }

    /// <summary>
    /// Records the extraction of the zone field on the caller sample grid (terms, origin, step, size) and the drawing of its segments. viewProjection is
    /// GL.GetGPUProjectionMatrix(camera.projectionMatrix, true) * camera.worldToCameraMatrix; target is an ARGBHalf
    /// enableRandomWrite texture in linear colour. Camera-general: orthographic or perspective.
    /// </summary>
    public void Record(CommandBuffer cmd, in GravityLowering.GravityTerms terms, Vector2 worldOrigin, Vector2 worldPerTexel, Vector2Int size,
        IsolineLevels levels, Matrix4x4 viewProjection, RenderTexture target, in IsolineLook look, float time,
        float depthScale = 0f, Vector4 fadeParams = default)
    {
        _extractor.Extract(cmd, terms, worldOrigin, worldPerTexel, size, levels);
        Draw(cmd, _extractor.Segments, _extractor.Count, levels, viewProjection, target, look, time,
            depthScale: depthScale, fadeParams: fadeParams);
    }

    /// <summary>
    /// Records the six kernels over a segment buffer and its Count (Count[0] drawn); Record calls it after Extract. Public
    /// because the Editor assembly's smoke calls it with hand-made buffers. levels carries the contour depth range
    /// the fades read. raw writes float4(D, h, s, dir) of rawFamily in place of the composite (smoke only: needs a float
    /// target). stopAfter records only the first kernels (cost probes).
    /// </summary>
    public void Draw(CommandBuffer cmd, GraphicsBuffer segments, GraphicsBuffer count, IsolineLevels levels,
        Matrix4x4 viewProjection, RenderTexture target, in IsolineLook look, float time, bool raw = false, int rawFamily = 0,
        int stopAfter = KernelCount, float depthScale = 0f, Vector4 fadeParams = default)
    {
        var tilesX = (target.width + 7) / 8;
        var tilesY = (target.height + 7) / 8;
        EnsureTiles(tilesX * tilesY);
        var r = DilationOverride >= 0f ? DilationOverride : look.Dilation;

        cmd.SetKeyword(_shader, _raw, raw);
        cmd.SetComputeIntParams(_shader, "_Size", target.width, target.height);
        cmd.SetComputeIntParams(_shader, "_Tiles", tilesX, tilesY);
        cmd.SetComputeMatrixParam(_shader, "_ViewProj", viewProjection);
        cmd.SetComputeFloatParam(_shader, "_YSign", SystemInfo.graphicsUVStartsAtTop ? -1f : 1f);
        cmd.SetComputeFloatParam(_shader, "_NearW", NearW);
        cmd.SetComputeIntParam(_shader, "_PoolCapacity", _poolCapacity);
        cmd.SetComputeFloatParam(_shader, "_R", r);
        cmd.SetComputeFloatParam(_shader, "_Time", time);
        cmd.SetComputeIntParam(_shader, "_RawFamily", rawFamily);
        cmd.SetComputeVectorArrayParam(_shader, "_Fam", new[]
        {
            Pack(look.Contour.Base, look.Contour.SigmaD), new Vector4(look.Contour.W, look.Contour.Sigma, look.Contour.G, look.Contour.SigmaG),
            new Vector4(look.Contour.Period, look.Contour.Duty, look.Contour.Speed, look.Contour.Bloom),
            Pack(look.Ray.Base, look.Ray.SigmaD), new Vector4(look.Ray.W, look.Ray.Sigma, look.Ray.G, look.Ray.SigmaG),
            new Vector4(look.Ray.Period, look.Ray.Duty, look.Ray.Speed, look.Ray.Bloom)
        });
        cmd.SetComputeVectorParam(_shader, "_Shared", new Vector4(look.DangerSteepness, look.DangerSlope, look.RaySlope, look.Exposure));
        cmd.SetComputeVectorParam(_shader, "_Danger", look.Danger);
        cmd.SetComputeVectorParam(_shader, "_Levels", new Vector4(levels.Start, levels.Range, 0f, 0f));
        cmd.SetComputeFloatParam(_shader, "_DepthScale", depthScale);
        cmd.SetComputeVectorParam(_shader, "_FadeParams", fadeParams);

        var recorded = 0;
        bool More() => ++recorded <= stopAfter;

        if (More())
        {
            cmd.SetComputeBufferParam(_shader, _args, CountId, count);
            cmd.SetComputeBufferParam(_shader, _args, ArgsId, _argsBuffer);
            cmd.SetComputeBufferParam(_shader, _args, StatsId, Stats);
            cmd.DispatchCompute(_shader, _args, 1, 1, 1);
        }
        if (More())
        {
            cmd.SetComputeBufferParam(_shader, _clear, TileCountId, _tileCount);
            cmd.SetComputeBufferParam(_shader, _clear, TileCursorId, _tileCursor);
            cmd.SetComputeBufferParam(_shader, _clear, StatsId, Stats);
            cmd.DispatchCompute(_shader, _clear, (_tiles + 63) / 64, 1, 1);
        }
        if (More())
        {
            cmd.SetComputeBufferParam(_shader, _bin, SegmentsId, segments);
            cmd.SetComputeBufferParam(_shader, _bin, CountId, count);
            cmd.SetComputeBufferParam(_shader, _bin, ScreenId, _screen);
            cmd.SetComputeBufferParam(_shader, _bin, TileCountId, _tileCount);
            cmd.DispatchCompute(_shader, _bin, _argsBuffer, 0);
        }
        if (More())
        {
            cmd.SetComputeBufferParam(_shader, _scan, TileCountId, _tileCount);
            cmd.SetComputeBufferParam(_shader, _scan, TileOffsetId, _tileOffset);
            cmd.SetComputeBufferParam(_shader, _scan, StatsId, Stats);
            cmd.DispatchCompute(_shader, _scan, 1, 1, 1);
        }
        if (More())
        {
            cmd.SetComputeBufferParam(_shader, _scatter, CountId, count);
            cmd.SetComputeBufferParam(_shader, _scatter, ScreenId, _screen);
            cmd.SetComputeBufferParam(_shader, _scatter, TileOffsetId, _tileOffset);
            cmd.SetComputeBufferParam(_shader, _scatter, TileCursorId, _tileCursor);
            cmd.SetComputeBufferParam(_shader, _scatter, PoolId, Pool);
            cmd.SetComputeBufferParam(_shader, _scatter, StatsId, Stats);
            cmd.DispatchCompute(_shader, _scatter, _argsBuffer, 0);
        }
        if (More())
        {
            cmd.SetComputeBufferParam(_shader, _shade, SegmentsId, segments);
            cmd.SetComputeBufferParam(_shader, _shade, ScreenInId, _screen);
            cmd.SetComputeBufferParam(_shader, _shade, TileCountInId, _tileCount);
            cmd.SetComputeBufferParam(_shader, _shade, TileOffsetInId, _tileOffset);
            cmd.SetComputeBufferParam(_shader, _shade, PoolInId, Pool);
            cmd.SetComputeTextureParam(_shader, _shade, TargetId, target);
            cmd.DispatchCompute(_shader, _shade, tilesX, tilesY, 1);
        }
    }

    public void Release()
    {
        _extractor.Release();
        _screen.Release();
        _argsBuffer.Release();
        Pool.Release();
        Stats.Release();
        _tileCount?.Release();
        _tileOffset?.Release();
        _tileCursor?.Release();
    }

    static Vector4 Pack(Color colour, float w) => new Vector4(colour.r, colour.g, colour.b, w);

    void EnsureTiles(int tiles)
    {
        if (_tileCount != null && _tiles == tiles) return;
        _tileCount?.Release();
        _tileOffset?.Release();
        _tileCursor?.Release();
        _tiles = tiles;
        _tileCount = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tiles, sizeof(uint));
        _tileOffset = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tiles, sizeof(uint));
        _tileCursor = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tiles, sizeof(uint));
    }
}
