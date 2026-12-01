using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using float2 = CultMath.float2;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Aetheria.EditorTools
{
    /// <summary>
    /// Batchmode check for campaign aetheria-release, cuts isoline-extraction and isoline-chain-arclength:
    /// IsolineExtract.compute evaluates a gravity field in closed form from its lowered wells and writes the segments of its
    /// contours and iso-angle rays into IsolineExtractor's buffer. Each check reads the buffer back (here only; the runtime
    /// never reads back) and compares it with what the field says: the real zone's own lowered terms, judged by Zone.GetHeight,
    /// and synthetic well sets whose answer is a formula over the same records (GravityField on the records read back from
    /// the buffer). It also writes before.png and segments.png (the minimap field through today's line shader, and the
    /// extracted segments over the same frame) and reports the cost of an extraction; neither is gated.
    ///
    /// Renders and dispatches compute, so it needs a graphics device: run WITHOUT -nographics.
    ///   Unity -batchmode -projectPath &lt;repo&gt; -executeMethod Aetheria.EditorTools.IsolineExtractSmoke.Run -logFile &lt;path&gt;
    /// Do not pass -quit: Run exits the Editor itself, 0 on success and 1 on any failure. Captures go to the directory in
    /// the environment variable ISOLINE_SMOKE_OUT when it is set, else to a fresh directory under the temp path; the path is logged.
    /// </summary>
    public static class IsolineExtractSmoke
    {
        const string Tag = "[IsolineExtractSmoke]";
        const float SlopeEpsilon = 1e-3f;
        // Chain bounds, margin rule (readings of the run that set them, real zone at 256 x 256, 1920 x 1080 and 3840 x 2160 and the
        // 60-well stress set; errors are fractions of the chain's length, mutants emulated on the CPU from the same segments).
        // Position (s against the CPU arclength from the tail): shipped worst 2.1e-7; the least claimed mutant, pointer jumping
        // stopped at J = 8, reads 0.853: bound 4.2e-4, separation 4.1e6. Linking through the first start found at a junction reads
        // 6e-15 on every real field (no ray joint of three or more endpoints occurs in them) and 1.75 on the junction fixtures
        // (ChainJunctions, hand-made arms through the real kernels): claimed there, shipped worst 5e-8 on them.
        // Joint (sB_i against sA of the next): shipped worst 2.3e-7; the mutant J = 8 reads 6.5e-3 (stress, moved): bound 3.9e-5,
        // separation 2.8e4.
        // Edge, |sB - sA| against |b - a| over the edge's own scale: shipped worst 5.9e-8; the mutant sB = sA reads 1 by
        // construction: bound 2.4e-4.
        // Ray s on the log wells, ||sB - sA| - radial change| over the edge: shipped worst 9.9e-4; the mutant s from d / |grad d|
        // (the curvature radius this cut deleted) reads 0.996: bound 0.0314, separation 1.0e3.
        const float PositionBound = 4.2e-4f, JointBound = 3.9e-5f, EdgeBound = 2.4e-4f, RaySBound = 0.0314f;
        const int Contours = 21;

        // Margin rule (lodur:ruling:deterministic-bound-margin): a bound sits at the geometric mean of the shipped worst and
        // the least claimed mutant's reading, and the two readings must be at least 1.2 apart. Each constant's comment
        // gives its two readings from the run that set it, and the mutant is emulated from the shipped output on the CPU.
        // Contour endpoint's |-GetHeight - level|, in level spacings, over the real zone: shipped worst 0.0705, least mutant
        // (crossing at the edge midpoint) 0.512, separation 7.25. Re-set on the analytic sample if the run moves them.
        const float LevelErrorBound = 0.19f;
        // Ray endpoint's angle off its level, rad: shipped worst 4.0e-4; least mutant (levels half a step off) 0.262, separation 25.
        const float RayAngleBound = 0.0103f;
        // Endpoint depth |depth / d(r) - 1| and slope |slope / |d'(r)| - 1| on the radial wells: shipped worst 3.5e-4 and 1.1e-3.
        // The bounds are the previous fixtures' (their mutants were read on the texture path and not re-read on the well fixtures).
        const float DepthBound = 0.0049f;
        const float SlopeBound = 0.0133f;
        // The analytic sample against the law: d within GravityFieldParityVerify.Tolerance (0.03 u), the gradient angle within its
        // GradientDegrees (3) where |grad| exceeds its FlatForce (1e-3): the parity verify's own ruled ceilings.

        static bool _ok = true;
        static string _out;

        static void Fail(string check, string detail)
        {
            Debug.LogError($"{Tag} FAIL {check}: {detail}");
            _ok = false;
        }

        static void Info(string message) => Debug.Log($"{Tag} {message}");

        // ---- plumbing ----------------------------------------------------------------------------------------------------

        sealed class Result
        {
            public IsolineExtractor.IsoSegment[] Segments;   // the written ones
            public IsolineExtractor.IsoSegment[] Backing;    // the whole buffer
            public uint Written, Requested;
            public uint[] ChainStats;                        // heads, orientation conflicts, unterminated, table overflow
            public Vector4[] Samples;                        // (gx, gy, d, |g|) per sample, row-major
        }

        static ComputeShader Shader => AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/IsolineExtract.compute")
            ?? throw new InvalidOperationException("No IsolineExtract.compute.");

        sealed class Wells
        {
            public GravityLowering.GravityTerms Terms;
            public GravityLowering.TermRecord[] Records;   // read back from the buffer: CPU and GPU share one input
        }

        static GravityLowering.TermRecord Well(Vector2 at, float strength, float softening, float inner, float outer, float reference = 0f) =>
            new GravityLowering.TermRecord { Position = at, Strength = strength, Softening = softening, Inner = inner, Outer = outer, Reference = reference };

        // Uploads term records straight into a compute buffer: the synthetic fixtures' wells, as GravityLowering.Lower would.
        internal static GravityLowering.GravityTerms WellsFrom(GravityLowering.TermRecord[] records, float exaggeration = 1f)
        {
            var buffer = new ComputeBuffer(records.Length, Marshal.SizeOf<GravityLowering.TermRecord>());
            buffer.SetData(records);
            return new GravityLowering.GravityTerms(buffer, records.Length, exaggeration);
        }

        static void Free(GravityLowering.GravityTerms terms) => terms.Buffer.Release();

        static GravityLowering.TermRecord[] ReadRecords(GravityLowering.GravityTerms terms)
        {
            var records = new GravityLowering.TermRecord[terms.Buffer.count];
            terms.Buffer.GetData(records);
            return records.Take(terms.Count).ToArray();
        }

        // d = -height and grad d at p, in double, from GravityField over the records: the same closed form the shader evaluates.
        internal static void CpuSample(GravityLowering.TermRecord[] records, float exaggeration, Vector2 p, out double d, out double gx, out double gy)
        {
            double height = 0;
            gx = gy = 0;
            foreach (var t in records)
            {
                double ox = p.x - (double)t.Position.x, oy = p.y - (double)t.Position.y;
                var r = Math.Sqrt(ox * ox + oy * oy);
                if (!(r < t.Outer)) continue;
                height += t.Strength * (double)GravityField.Potential(t.Softening, t.Inner, t.Outer, (float)r) - t.Reference;
                if (r < 1e-20) continue;
                var k = -(double)t.Strength / exaggeration * GravityField.Pull(t.Softening, t.Inner, t.Outer, (float)r) / r;
                gx += k * ox;
                gy += k * oy;
            }
            d = -height / exaggeration;
        }

        // The sample grid of a downward orthographic view of half height halfHeight centred on a world point: square samples,
        // sample (0, 0) at the corner's centre, +x east and +y toward +z as the camera sees them.
        internal static void TopFrame(Vector2 centre, float halfHeight, int width, int height, out Vector2 origin, out Vector2 perTexel)
        {
            var step = 2f * halfHeight / height;
            perTexel = new Vector2(step, step);
            origin = centre - new Vector2(width, height) * (.5f * step) + perTexel * .5f;
        }

        static Result Extract(GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel, Vector2Int size,
            IsolineExtractor.IsolineLevels levels, int capacity, int backing = 0)
        {
            var extractor = new IsolineExtractor(Shader, capacity, backing);
            var command = new CommandBuffer { name = "IsolineExtract" };
            try
            {
                var sentinel = new IsolineExtractor.IsoSegment[extractor.Segments.count];
                for (var i = 0; i < sentinel.Length; i++) sentinel[i] = Sentinel();
                extractor.Segments.SetData(sentinel);
                extractor.Extract(command, terms, origin, perTexel, size, levels);
                Graphics.ExecuteCommandBuffer(command);
                var count = new uint[2];
                extractor.Count.GetData(count);
                var chainStats = new uint[4];
                extractor.ChainStats.GetData(chainStats);
                var all = new IsolineExtractor.IsoSegment[extractor.Segments.count];
                extractor.Segments.GetData(all);
                return new Result
                {
                    Segments = all.Take((int)count[0]).ToArray(), Backing = all, Written = count[0], Requested = count[1],
                    ChainStats = chainStats,
                    Samples = ReadSamples(extractor.Samples)
                };
            }
            finally
            {
                command.Release();
                extractor.Release();
            }
        }

        static Vector4[] ReadSamples(RenderTexture samples)
        {
            var texture = new Texture2D(samples.width, samples.height, TextureFormat.RGBAFloat, false, true);
            var previous = RenderTexture.active;
            RenderTexture.active = samples;
            texture.ReadPixels(new Rect(0, 0, samples.width, samples.height), 0, 0);
            RenderTexture.active = previous;
            var read = texture.GetPixelData<Vector4>(0).ToArray();
            UnityEngine.Object.DestroyImmediate(texture);
            return read;
        }

        static IsolineExtractor.IsoSegment Sentinel() => new IsolineExtractor.IsoSegment
        {
            a = new Vector2(-7e7f, -7e7f), b = new Vector2(-7e7f, -7e7f), key = 0xDEADBEEF, cell = 0xFEEDFACE,
            sA = -7e7f, sB = -7e7f, slopeA = -7e7f, slopeB = -7e7f, depthA = -7e7f, depthB = -7e7f
        };

        static bool IsRay(uint key) => ((key >> 8) & 1u) != 0;
        static int LevelOf(uint key) => (int)(key & 0xFFu);
        static float Length(IsolineExtractor.IsoSegment s) => (s.b - s.a).magnitude;

        // ---- orientation ---------------------------------------------------------------------------------------------------

        static (int, int) PointKey(Vector2 p) => (BitConverter.SingleToInt32Bits(p.x), BitConverter.SingleToInt32Bits(p.y));

        // The orientation rule's outcome (cut isoline-chain-arclength): at every point shared by exactly two endpoints of one
        // family, one is a start (a) and the other an end (b). Returns the endpoints that break it (two starts or two ends at one
        // point, counted per endpoint, the unit of the GPU's ChainStats[1]) and the joints it judged. Bound: no conflict at all, so the shipped
        // reading is 0. The mutant (the shader emitting in the order it marches, run on a copy of the project) reads 1558 of the saddle
        // fixture's 2972 joint endpoints, 7704 of the tight radial well's 12662, 8536 of the real zone's 14412 at 256 x 256 and 105058 of its
        // 175652 at 3840 x 2160: a share of 52 to 61 percent.
        static (int conflicts, int joints) Orientation(string what, IsolineExtractor.IsoSegment[] segments)
        {
            int conflicts = 0, joints = 0, rayConflicts = 0;
            foreach (var family in new[] { false, true })
            {
                var points = new Dictionary<(int, int), (int starts, int ends)>();
                foreach (var s in segments.Where(s => IsRay(s.key) == family))
                {
                    var a = PointKey(s.a);
                    var b = PointKey(s.b);
                    points.TryGetValue(a, out var pa); points[a] = (pa.starts + 1, pa.ends);
                    points.TryGetValue(b, out var pb); points[b] = (pb.starts, pb.ends + 1);
                }
                foreach (var (starts, ends) in points.Values)
                {
                    if (starts + ends != 2) continue;
                    joints++;
                    if (starts == 1) continue;
                    conflicts += 2;
                    if (family) rayConflicts += 2;
                }
            }
            Info($"orientation {what}: {joints} joints, {conflicts} endpoints at a joint with two starts or two ends ({rayConflicts} on rays)");
            if (joints < 10) Fail("orientation", $"{what}: only {joints} joints, the check is vacuous");
            if (conflicts != 0) Fail("orientation", $"{what}: {conflicts} endpoints sit at a joint that is not one end and one start");
            return (rayConflicts, joints);
        }

        // ---- chains are arclength -------------------------------------------------------------------------------------------

        // Worst readings over every case, as a fraction of the chain's length: the shipped GPU chains' s against the CPU truth,
        // and the same for two mutants emulated on the CPU from the same segments: linking at a junction through the first
        // segment found (Soul's replica links through any point that has a start) and pointer jumping stopped at J = 8.
        // Position is |s - truth|; joint is |sB_i - sA_next| over the truth's links.
        static double _positionShipped, _positionFirst, _positionJ8, _jointShipped, _jointFirst, _jointJ8;

        // The GPU's chains against IsolineRenderSmoke.BuildChains, the junction rule on the CPU: the same heads (ChainStats[0]),
        // the same conflicts (ChainStats[1], Orientation's count), no unterminated segment and no table overflow, and every ray
        // segment's s the arclength from its chain's tail, taken from the CPU in double: sA = -(length from this segment's start to
        // the tail's start), sB = sA + |b - a|. A chain that BuildChains walks b to a throughout is reversed first; one that mixes
        // directions holds an orientation conflict and is skipped here (Orientation fails it).
        static void ChainsAreArclength(string what, Result result, int rayConflicts, int minCompared = 100)
        {
            var segs = result.Segments;
            var chains = IsolineRenderSmoke.BuildChains(segs, 1u);
            var truth = new double[segs.Length];      // sA of the truth
            var total = new double[segs.Length];      // length of the segment's chain
            var link = new int[segs.Length];          // the segment the truth links this one to, -1 for a tail
            var position8 = new double[segs.Length];  // the J = 8 mutant's error in s, in length
            Array.Fill(truth, double.NaN);
            Array.Fill(link, -1);
            double Len(int i) => Math.Sqrt(Math.Pow((double)segs[i].b.x - segs[i].a.x, 2) + Math.Pow((double)segs[i].b.y - segs[i].a.y, 2));
            int mixed = 0, longest = 0, loops = 0, loopSegments = 0;
            double jointJ8Worst = 0;
            foreach (var chain in chains)
            {
                List<int> order;
                if (chain.Rev.All(r => !r)) order = chain.Seg;
                else if (chain.Rev.All(r => r)) order = chain.Seg.AsEnumerable().Reverse().ToList();
                else { mixed++; continue; }
                var n = order.Count;
                // a closed loop of ray segments has no tail: the GPU ranks it as it can and counts its segments unterminated
                if (n >= 2 && PointKey(segs[order[0]].a) == PointKey(segs[order[n - 1]].b)) { loops++; loopSegments += n; continue; }
                longest = Math.Max(longest, n);
                var prefix = new double[n + 1];
                for (var k = 0; k < n; k++) prefix[k + 1] = prefix[k] + Len(order[k]);
                var length = prefix[n];
                var tailStart = prefix[n - 1];
                for (var k = 0; k < n; k++)
                {
                    truth[order[k]] = prefix[k] - tailStart;
                    total[order[k]] = length;
                    if (k + 1 < n) link[order[k]] = order[k + 1];
                    // J = 8: only 256 segments of the length to the tail are summed
                    var reach = Math.Min(k + 256, n - 1);
                    position8[order[k]] = prefix[n - 1] - prefix[reach];
                    if (k + 256 <= n - 2) jointJ8Worst = Math.Max(jointJ8Worst, Len(order[k + 256]) / length);
                }
            }

            // first-found linking: every ray segment links through the lowest-numbered segment that starts at its end
            var firstStart = new Dictionary<(int, int), int>();
            for (var i = 0; i < segs.Length; i++)
                if (IsRay(segs[i].key) && !firstStart.ContainsKey(PointKey(segs[i].a))) firstStart[PointKey(segs[i].a)] = i;
            var nextFirst = new int[segs.Length];
            for (var i = 0; i < segs.Length; i++)
                nextFirst[i] = IsRay(segs[i].key) && firstStart.TryGetValue(PointKey(segs[i].b), out var j) && j != i ? j : -1;
            var rankFirst = new double[segs.Length];
            var state = new byte[segs.Length];
            var stack = new Stack<int>();
            for (var i = 0; i < segs.Length; i++)
            {
                if (state[i] != 0 || !IsRay(segs[i].key)) continue;
                for (var at = i; at >= 0 && state[at] == 0; at = nextFirst[at]) { state[at] = 1; stack.Push(at); }
                while (stack.Count > 0)
                {
                    var at = stack.Pop();
                    var next = nextFirst[at];
                    rankFirst[at] = next >= 0 && state[next] == 2 ? Len(at) + rankFirst[next] : next >= 0 ? Len(at) : 0;   // a cycle stops where it closes
                    state[at] = 2;
                }
            }

            double positionShipped = 0, positionFirst = 0, positionJ8 = 0, jointShipped = 0, jointFirst = 0, edgeWorst = 0;
            int compared = 0, firstWrong = 0;
            for (var i = 0; i < segs.Length; i++)
            {
                if (!IsRay(segs[i].key) || double.IsNaN(truth[i])) continue;
                compared++;
                var s = segs[i];
                var length = total[i];
                positionShipped = Math.Max(positionShipped, Math.Max(Math.Abs(s.sA - truth[i]), Math.Abs(s.sB - (truth[i] + Len(i)))) / length);
                positionJ8 = Math.Max(positionJ8, position8[i] / length);
                var first = Math.Abs(-rankFirst[i] - truth[i]) / length;
                positionFirst = Math.Max(positionFirst, first);
                if (first > 1e-3) firstWrong++;
                edgeWorst = Math.Max(edgeWorst, Math.Abs(Math.Abs(s.sB - s.sA) - Len(i)) / (Math.Abs(s.sA) + Math.Abs(s.sB) + Len(i)));
                if (link[i] < 0) continue;
                jointShipped = Math.Max(jointShipped, Math.Abs(s.sB - segs[link[i]].sA) / length);
                // the first-found mutant's own s at this joint: its sB of i against its sA of the true next
                jointFirst = Math.Max(jointFirst, Math.Abs((-rankFirst[i] + Len(i)) - (-rankFirst[link[i]])) / length);
            }
            _positionShipped = Math.Max(_positionShipped, positionShipped); _positionFirst = Math.Max(_positionFirst, positionFirst); _positionJ8 = Math.Max(_positionJ8, positionJ8);
            _jointShipped = Math.Max(_jointShipped, jointShipped); _jointFirst = Math.Max(_jointFirst, jointFirst); _jointJ8 = Math.Max(_jointJ8, jointJ8Worst);

            var stats = result.ChainStats;
            Info($"chains {what}: {segs.Count(s => IsRay(s.key))} ray segments, {chains.Count} chains (longest {longest} segments), {loops} closed loops of {loopSegments} segments, {mixed} mixed-direction; GPU stats heads {stats[0]} conflicts {stats[1]} unterminated {stats[2]} overflow {stats[3]}; "
                 + $"s error / chain length: position worst {positionShipped:G3} (mutants first-found {positionFirst:G3} on {firstWrong} segments, J = 8 {positionJ8:G3}), joint worst {jointShipped:G3} (mutants {jointFirst:G3}, {jointJ8Worst:G3}); |sB - sA| = |b - a| worst relative {edgeWorst:G3}");
            if (compared < minCompared) Fail("chains", $"{what}: only {compared} ray segments compared, the check is vacuous");
            if (mixed != 0) Fail("chains", $"{what}: {mixed} chains run both ways");
            if (stats[0] != chains.Count - loops) Fail("chains", $"{what}: the GPU counted {stats[0]} chain heads, the CPU {chains.Count - loops} open chains");
            if (stats[1] != rayConflicts) Fail("chains", $"{what}: the GPU counted {stats[1]} orientation conflicts, the CPU {rayConflicts}");
            if (stats[2] != loopSegments) Fail("chains", $"{what}: the GPU counted {stats[2]} unterminated segments, the CPU {loopSegments} in closed loops");
            if (stats[3] != 0) Fail("chains", $"{what}: the hash table overflowed {stats[3]} times");
            if (edgeWorst > EdgeBound) Fail("chains", $"{what}: |sB - sA| is off |b - a| by {edgeWorst:G3} > {EdgeBound:G3}");
        }

        // Called once, after every case: the readings against the margin-rule bounds (each constant's comment gives the shipped
        // worst, the least claimed mutant and their separation).
        static void ChainBounds()
        {
            Info($"chain readings over every case: position shipped {_positionShipped:G3}, first-found {_positionFirst:G3}, J = 8 {_positionJ8:G3}; joint shipped {_jointShipped:G3}, first-found {_jointFirst:G3}, J = 8 {_jointJ8:G3}");
            if (_positionShipped > PositionBound) Fail("chains", $"s is off the CPU arclength by {_positionShipped:G3} of a chain > {PositionBound:G3}");
            if (_jointShipped > JointBound) Fail("chains", $"s jumps by {_jointShipped:G3} of a chain at a joint > {JointBound:G3}");
        }

        // ---- entry -------------------------------------------------------------------------------------------------------

        public static void Run()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.LogError($"{Tag} FAIL: no graphics device in this session; rerun batchmode without -nographics.");
                EditorApplication.Exit(1);
                return;
            }

            _out = Environment.GetEnvironmentVariable("ISOLINE_SMOKE_OUT");
            if (string.IsNullOrEmpty(_out)) _out = Path.Combine(Path.GetTempPath(), "isoline-smoke-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_out);
            Info($"captures go to {_out}");

            var work = Path.Combine(Path.GetTempPath(), "isoline-smoke-work-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            ComputeBuffer wells = null;
            GameObject field = null;
            try
            {
                Guarded("layout", Layout);
                Guarded("saddle", Saddle);
                Guarded("along-line", AlongLine);
                Guarded("ray window", RayWindow);
                Guarded("overflow", Overflow);

                EditorSceneManager.OpenScene("Assets/Scenes/ARPG.unity", OpenSceneMode.Single);
                var settings = AssetDatabase.LoadAssetAtPath<GameSettings>("Assets/Resources/Settings.asset")
                    ?? throw new InvalidOperationException("No Settings.asset.");
                var material = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Brushes/Gravity Field.mat")
                    ?? throw new InvalidOperationException("No Gravity Field.mat.");
                var zone = GravityFieldParityVerify.BuildZone(settings, work, out var orbits, multiRoot: true);
                var terms = GravityLowering.Lower(zone, 0f, ref wells);
                field = GravityLowering.CreateField(material);
                Guarded("real zone", () => RealZone(zone, orbits, terms));
                Guarded("chain junctions", ChainJunctions);
                Guarded("chains are arclength", () => ChainCases(zone, orbits, terms));
                Guarded("captures and cost", () => CapturesAndCost(zone, orbits, terms));
                Guarded("chain cost", () => ChainCostCases(zone, orbits, terms));
                Info(_ok ? "PASS" : "FAIL: see errors above");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL exception: {e}");
                _ok = false;
            }
            finally
            {
                if (field != null) UnityEngine.Object.DestroyImmediate(field);
                wells?.Release();
                try { Directory.Delete(work, true); } catch { }
            }
            EditorApplication.Exit(_ok ? 0 : 1);
        }

        static void Guarded(string name, Action check)
        {
            try { check(); }
            catch (Exception e) { Fail(name, e.ToString()); }
        }

        // ---- layout ------------------------------------------------------------------------------------------------------

        // A 2 x 2 grid under one well whose single cell holds exactly one contour segment, with every field of it known from the
        // CPU closed form over the same record: the C# struct is 48 bytes and each field the shader wrote lands in the field the
        // C# side reads. s is 0 on a contour.
        static void Layout()
        {
            var size = Marshal.SizeOf<IsolineExtractor.IsoSegment>();
            if (size != 48) Fail("layout", $"IsoSegment is {size} bytes, not 48");
            var records = new[] { Well(new Vector2(11f, 40f), 50f, 4f, 1e4f, 2e4f) };
            var terms = WellsFrom(records);
            try
            {
                var origin = new Vector2(10f, 20f);
                var perTexel = new Vector2(2f, 3f);
                var corners = new[] { Vector2.zero, new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) }
                    .Select(c => origin + new Vector2(c.x * perTexel.x, c.y * perTexel.y)).ToArray();
                var cpu = corners.Select(c => { CpuSample(records, 1f, c, out var d, out var gx, out var gy); return (d, gx, gy); }).ToArray();
                var mean = (float)(cpu[0].d + cpu[3].d) / 2f;
                var spacing = 4f * (float)Math.Abs(cpu[3].d - cpu[0].d);
                var levels = new IsolineExtractor.IsolineLevels(mean - spacing, 20f * spacing, SlopeEpsilon);
                var result = Extract(terms, origin, perTexel, new Vector2Int(2, 2), levels, 16);
                if (result.Written != 1 || result.Requested != 1) { Fail("layout", $"expected one segment, written {result.Written} requested {result.Requested}"); return; }
                var s = result.Segments[0];
                void Near(string what, float got, float want, float tolerance = 1e-3f) { if (Math.Abs(got - want) > tolerance) Fail("layout", $"{what}: {got:G8}, expected {want:G8}"); }
                Near("a.x", s.a.x, 10f); Near("a.y", s.a.y, 21.5f, 2e-3f); Near("b.x", s.b.x, 12f); Near("b.y", s.b.y, 21.5f, 2e-3f);
                // edge 3 joins corners 0 and 3 (a), edge 1 joins corners 1 and 2 (b); the slopes and depths are the corners' halfway
                // along the edge, and s is 0 on a contour
                float Slope(int i) => (float)Math.Sqrt(cpu[i].gx * cpu[i].gx + cpu[i].gy * cpu[i].gy);
                Near("sA", s.sA, 0f); Near("sB", s.sB, 0f);
                Near("slopeA", s.slopeA, (Slope(0) + Slope(3)) / 2f, 1e-4f); Near("slopeB", s.slopeB, (Slope(1) + Slope(2)) / 2f, 1e-4f);
                Near("depthA", s.depthA, mean, 2e-3f); Near("depthB", s.depthB, mean, 2e-3f);
                if (s.key != 0) Fail("layout", $"key {s.key:X}, expected level 0, contour, reserved bits 0");
                if (s.cell != 0) Fail("layout", $"cell {s.cell}, expected 0");
                Info($"layout: {size} bytes, segment a={s.a} b={s.b} s={s.sA:G6}/{s.sB:G6} slope={s.slopeA:G4}/{s.slopeB:G4} depth={s.depthA:G4}/{s.depthB:G4} key={s.key:X} cell={s.cell}");
            }
            finally { Free(terms); }
        }

        // ---- saddle ------------------------------------------------------------------------------------------------------

        // Two equal wells on a diagonal with the saddle between them inside one cell: that cell's corners alternate (the case 5
        // pattern). At a level just below the cell's centre value the high corners connect, so each segment cuts off a low
        // corner; just above, the high corners are cut off instead.
        static void Saddle()
        {
            const int n = 32;
            const int cx = 15;
            var origin = new Vector2(-10f, 5f);
            var perTexel = new Vector2(2f, 2f);
            Vector2 Texel(float x, float y) => origin + new Vector2(x * perTexel.x, y * perTexel.y);
            var records = new[]
            {
                Well(Texel(cx + .5f - 6f, cx + .5f - 6f), 200f, 3f, 1e4f, 2e4f),
                Well(Texel(cx + .5f + 6f, cx + .5f + 6f), 200f, 3f, 1e4f, 2e4f)
            };
            var terms = WellsFrom(records);
            try
            {
                var back = ReadRecords(terms);
                float D(int x, int y) { CpuSample(back, 1f, Texel(x, y), out var d, out _, out _); return (float)d; }
                var corner = new[] { D(cx, cx), D(cx + 1, cx), D(cx + 1, cx + 1), D(cx, cx + 1) };
                var mean = .25f * (corner[0] + corner[1] + corner[2] + corner[3]);
                var high = Math.Min(corner[0], corner[2]);
                var low = Math.Max(corner[1], corner[3]);
                if (!(high > low + .05f)) { Fail("saddle", $"the fixture's cell does not alternate: corners {string.Join(", ", corner)}"); return; }
                var delta = .2f * (Math.Min(corner[0], corner[2]) - Math.Max(corner[1], corner[3]));
                var spacing = 2f * delta;
                var start = mean - 3.5f * spacing;
                var result = Extract(terms, origin, perTexel, new Vector2Int(n, n), new IsolineExtractor.IsolineLevels(start, 20f * spacing, SlopeEpsilon), 1 << 16);
                var cell = (uint)(cx * n + cx);
                // level index 2 is mean - delta (the centre is high), 3 is mean + delta (the centre is low)
                foreach (var (level, connected) in new[] { (2, true), (3, false) })
                {
                    var here = result.Segments.Where(s => !IsRay(s.key) && s.cell == cell && LevelOf(s.key) == level).ToArray();
                    if (here.Length != 2) { Fail("saddle", $"level {level}: {here.Length} segments in the saddle cell, expected 2"); continue; }
                    var cutOff = new HashSet<int>();
                    foreach (var s in here)
                    {
                        var m = (s.a + s.b) * .5f;
                        var tx = (m.x - origin.x) / perTexel.x - cx;
                        var ty = (m.y - origin.y) / perTexel.y - cx;
                        var nearest = tx < .5f ? (ty < .5f ? 0 : 3) : (ty < .5f ? 1 : 2);
                        cutOff.Add(nearest);
                    }
                    var want = connected ? new HashSet<int> { 1, 3 } : new HashSet<int> { 0, 2 };
                    if (!cutOff.SetEquals(want))
                        Fail("saddle", $"level {level} ({(connected ? "centre high" : "centre low")}): segments cut off corners {{{string.Join(",", cutOff)}}}, expected {{{string.Join(",", want)}}}");
                }
                Info($"saddle: corners {string.Join(", ", corner.Select(c => c.ToString("G6")))} centre mean {mean:G6}");
                SamplesMatchTheLaw("saddle", result, terms, origin, perTexel, new Vector2Int(n, n), null);
                Orientation("saddle", result.Segments);
            }
            finally { Free(terms); }
        }

        // ---- along-line parameter, rays ----------------------------------------------------------------------------------

        sealed class Radial
        {
            public string Name;
            public float Softening;
            public Func<double, double> D;   // the profile, d(r)
            public Func<double, double> Slope; // |d'(r)|
        }

        // One softened log well on a 128 x 128 grid at 2 u per texel, its band edges far beyond the grid (inner 1e4, outer 2e4):
        // d(r) = K (P(150) - P(r)) = K/2 ln((150^2 + e^2) / (r^2 + e^2)) up to the potential's float rounding, |d'(r)| = K Pull(r)
        // = K r / (r^2 + e^2). Its level sets are circles, so a contour's curvature radius is r: the along-line parameter is
        // arclength on a contour and distance on a ray. The well centre sits inside a cell.
        const float WellStrength = 60f, WellInner = 1e4f, WellOuter = 2e4f;
        const int GridSize = 128;

        static Radial LogWell(string name, float softening) => new Radial
        {
            Name = name,
            Softening = softening,
            D = r => WellStrength * ((double)GravityField.Potential(softening, WellInner, WellOuter, 150f) - GravityField.Potential(softening, WellInner, WellOuter, (float)r)),
            Slope = r => WellStrength * (double)GravityField.Pull(softening, WellInner, WellOuter, (float)r)
        };

        static (GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel, Vector2 centre, float start, float range) RadialField(Radial profile)
        {
            var origin = new Vector2(-127f, -127f);
            var perTexel = new Vector2(2f, 2f);
            var centre = new Vector2(3.3f, -7.1f);
            // the contour window: from the field's value at r = 150 (near the edge) up to its value at r = 30
            var start = (float)profile.D(150);
            var range = (float)(profile.D(30) - profile.D(150));
            var reference = WellStrength * GravityField.Potential(profile.Softening, WellInner, WellOuter, 150f);
            return (WellsFrom(new[] { Well(centre, WellStrength, profile.Softening, WellInner, WellOuter, reference) }), origin, perTexel, centre, start, range);
        }

        static readonly Radial[] Profiles = { LogWell("tight", 4f), LogWell("soft-core", 15f) };

        // The radii the checks read: far enough from the centre to be off the core and inside the grid (the grid reaches 127 u
        // from the origin; the well sits 3 u off centre).
        static bool InBand(Vector2 fromCentre) => fromCentre.magnitude >= 25f && fromCentre.magnitude <= 110f;

        static void AlongLine()
        {
            foreach (var profile in Profiles)
            {
                var (terms, origin, perTexel, centre, start, range) = RadialField(profile);
                try
                {
                    var result = Extract(terms, origin, perTexel, new Vector2Int(GridSize, GridSize), new IsolineExtractor.IsolineLevels(start, range, SlopeEpsilon), 1 << 18);
                    var contours = result.Segments.Where(s => !IsRay(s.key)).ToArray();
                    var rays = result.Segments.Where(s => IsRay(s.key)).ToArray();
                    if (contours.Length < 200 || rays.Length < 100) { Fail("along-line", $"{profile.Name}: {contours.Length} contour and {rays.Length} ray segments, the check would be vacuous"); continue; }

                    // rays: each endpoint's angle off its level; the mutant puts the levels half a step off
                    double angleWorst = 0, angleMutant = 0;
                    var step = 2 * Math.PI / 12;
                    foreach (var s in rays)
                    foreach (var p in new[] { s.a, s.b })
                    {
                        if (!InBand(p - centre)) continue;
                        var theta = Math.Atan2(p.y - centre.y, p.x - centre.x);
                        double Off(double level) { var diff = Math.Abs(theta - level); return Math.Min(diff, 2 * Math.PI - diff); }
                        angleWorst = Math.Max(angleWorst, Off((LevelOf(s.key) + .5) * step - Math.PI));
                        angleMutant = Math.Max(angleMutant, Off(LevelOf(s.key) * step - Math.PI));
                    }
                    // s: a ray is a radial line, so along an edge s changes by the change of the distance to the centre; the mutant takes
                    // the change of d / |grad d| (the curvature radius this cut deleted) for it. A contour's s is 0.
                    double sWorst = 0, sMutant = 0;
                    foreach (var s in rays)
                    {
                        if (!InBand(s.a - centre) || !InBand(s.b - centre) || Length(s) < 1e-3f) continue;
                        var radial = Math.Abs((s.b - centre).magnitude - (s.a - centre).magnitude);
                        sWorst = Math.Max(sWorst, Math.Abs(Math.Abs(s.sB - s.sA) - radial) / Length(s));
                        sMutant = Math.Max(sMutant, Math.Abs(Math.Abs(s.depthB / s.slopeB - s.depthA / s.slopeA) - radial) / Length(s));
                    }
                    ContoursAreNotRanked(profile.Name, contours);
                    // no ray in the cell that holds the centre
                    var texel = new Vector2((centre.x - origin.x) / perTexel.x, (centre.y - origin.y) / perTexel.y);
                    var holding = (uint)((int)texel.y * GridSize + (int)texel.x);
                    if (rays.Any(s => s.cell == holding)) Fail("rays", $"{profile.Name}: a ray segment lies in the cell holding the well centre");

                    EndpointAttributes(profile, result.Segments, centre, origin, perTexel, GridSize);
                    SamplesMatchTheLaw("radial " + profile.Name, result, terms, origin, perTexel, new Vector2Int(GridSize, GridSize), null);
                    Orientation("radial " + profile.Name, result.Segments);
                    Info($"ray segments per level, {profile.Name}: {string.Join(" ", Enumerable.Range(0, 12).Select(k => rays.Count(r => LevelOf(r.key) == k)))}");
                    Info($"along-line {profile.Name}: {contours.Length} contour / {rays.Length} ray segments; ray angle error worst {angleWorst:G4} rad (mutant levels half a step off {angleMutant:G4}); ray s off the radial distance worst {sWorst:G3} of an edge (mutant d / |g| {sMutant:G3})");
                    if (sWorst > RaySBound) Fail("along-line", $"{profile.Name}: a ray's s changes off the distance to the centre by {sWorst:G3} of an edge > {RaySBound:G3}");
                    if (angleWorst > RayAngleBound) Fail("rays", $"{profile.Name}: a ray endpoint's angle is off its level by {angleWorst:G4} rad > {RayAngleBound:G4}");
                }
                finally { Free(terms); }
            }
        }

        // ---- endpoint attributes, cell, ray window -----------------------------------------------------------------

        // Slope and depth at each endpoint, against the profile's own d(r) and |d'(r)|. A ray's depth runs along its edge, so an
        // end swap or a missing interpolation moves it by far more than the field's sampling error does. Bounds by the margin
        // rule, readings from the shader mutants M21 (depth ends swapped), M22 (slope ends swapped), M15 (slope not interpolated).
        static void EndpointAttributes(Radial profile, IsolineExtractor.IsoSegment[] segments, Vector2 centre, Vector2 origin, Vector2 perTexel, int width)
        {
            double depthWorst = 0, slopeWorst = 0;
            foreach (var s in segments)
            foreach (var (p, slope, depth) in new[] { (s.a, s.slopeA, s.depthA), (s.b, s.slopeB, s.depthB) })
            {
                if (!InBand(p - centre)) continue;
                var r = (p - centre).magnitude;
                depthWorst = Math.Max(depthWorst, Math.Abs(depth / profile.D(r) - 1.0));
                slopeWorst = Math.Max(slopeWorst, Math.Abs(slope / profile.Slope(r) - 1.0));
            }
            Info($"endpoint attributes {profile.Name}: depth error worst {depthWorst:G4}, slope error worst {slopeWorst:G4}");
            if (depthWorst > DepthBound) Fail("endpoint attributes", $"{profile.Name}: depth off its profile by {depthWorst:G4} > {DepthBound:G4}");
            if (slopeWorst > SlopeBound) Fail("endpoint attributes", $"{profile.Name}: slope off its profile by {slopeWorst:G4} > {SlopeBound:G4}");
            CellBoxes(profile.Name, segments, origin, perTexel, width);
        }

        // Each segment's cell holds both its endpoints: cell is y * width + x of the cell's first corner. A transposed index
        // passes on a fixture whose cell sits on the diagonal, so the boxes are read on whole fields.
        static void CellBoxes(string what, IsolineExtractor.IsoSegment[] segments, Vector2 origin, Vector2 perTexel, int width)
        {
            var outside = 0;
            foreach (var s in segments)
            {
                var cx = (int)(s.cell % (uint)width);
                var cy = (int)(s.cell / (uint)width);
                foreach (var p in new[] { s.a, s.b })
                {
                    var tx = (p.x - origin.x) / perTexel.x;
                    var ty = (p.y - origin.y) / perTexel.y;
                    if (tx < cx - 1e-3 || tx > cx + 1 + 1e-3 || ty < cy - 1e-3 || ty > cy + 1 + 1e-3) { outside++; break; }
                }
            }
            if (outside != 0) Fail("cell", $"{what}: {outside} segments have an endpoint outside their cell");
        }

        // Rays exist only where the cell reaches the contour window [Start, Start + Range] (IsolinesUI draws none outside it).
        // Window r 50..90 of the offset well: no ray beyond a cell's reach of it, and rays in the middle of it.
        static void RayWindow()
        {
            var profile = Profiles[0];
            var (terms, origin, perTexel, centre, _, _) = RadialField(profile);
            try
            {
                var start = (float)profile.D(90);
                var range = (float)(profile.D(50) - profile.D(90));
                var result = Extract(terms, origin, perTexel, new Vector2Int(GridSize, GridSize), new IsolineExtractor.IsolineLevels(start, range, SlopeEpsilon), 1 << 18);
                var rays = result.Segments.Where(s => IsRay(s.key)).ToArray();
                var outside = rays.Count(s => new[] { s.a, s.b }.Any(p => (p - centre).magnitude < 44f || (p - centre).magnitude > 96f));
                var inside = rays.Count(s => (((s.a + s.b) * .5f) - centre).magnitude is > 60f and < 80f);
                Info($"ray window: {rays.Length} rays, {outside} outside r 44..96, {inside} inside r 60..80");
                if (outside != 0) Fail("ray depth gate", $"{outside} ray segments lie outside the contour window");
                if (inside < 20) Fail("ray depth gate", $"only {inside} ray segments inside the contour window");
            }
            finally { Free(terms); }
        }

        // ---- overflow ----------------------------------------------------------------------------------------------------

        static void Overflow()
        {
            var (terms, origin, perTexel, _, start, range) = RadialField(Profiles[0]);
            try
            {
                var levels = new IsolineExtractor.IsolineLevels(start, range, SlopeEpsilon);
                var size = new Vector2Int(GridSize, GridSize);
                var full = Extract(terms, origin, perTexel, size, levels, 1 << 18);
                var needed = (int)full.Requested;
                var capacity = needed / 2;
                var guard = 32;
                var small = Extract(terms, origin, perTexel, size, levels, capacity, backing: needed + guard);
                if (small.Written != capacity) Fail("overflow", $"written {small.Written}, expected the capacity {capacity}");
                if (small.Requested != needed) Fail("overflow", $"requested {small.Requested}, expected {needed}");
                var sentinel = Sentinel();
                for (var i = capacity; i < small.Backing.Length; i++)
                {
                    var s = small.Backing[i];
                    if (s.key != sentinel.key || s.cell != sentinel.cell || s.a != sentinel.a || s.sA != sentinel.sA)
                    {
                        Fail("overflow", $"slot {i} past the capacity {capacity} was written");
                        break;
                    }
                }
                Info($"overflow: needed {needed}, capacity {capacity}, written {small.Written}, requested {small.Requested}");
            }
            finally { Free(terms); }
        }

        // ---- the analytic sample ----------------------------------------------------------------------------------------------

        // Per sample of the grid: d against the law (truthD, Zone.GetHeight for the real zone; the CPU closed form over the same
        // records when null), the gradient angle against the CPU closed form.
        static void SamplesMatchTheLaw(string what, Result result, GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel,
            Vector2Int size, Func<Vector2, double> truthD)
        {
            var records = ReadRecords(terms);
            double dWorst = 0, angleWorst = 0;
            for (var y = 0; y < size.y; y++)
            for (var x = 0; x < size.x; x++)
            {
                var sample = result.Samples[y * size.x + x];
                var p = origin + new Vector2(x * perTexel.x, y * perTexel.y);
                CpuSample(records, terms.Exaggeration, p, out var d, out var gx, out var gy);
                dWorst = Math.Max(dWorst, Math.Abs(sample.z - (truthD?.Invoke(p) ?? d)));
                var slope = Math.Sqrt(gx * gx + gy * gy);
                if (slope <= GravityFieldParityVerify.FlatForce) continue;
                var cross = sample.x * gy - sample.y * gx;
                var dot = sample.x * gx + sample.y * gy;
                angleWorst = Math.Max(angleWorst, Math.Abs(Math.Atan2(cross, dot)) * 180 / Math.PI);
            }
            Info($"analytic sample, {what}: {size.x * size.y} samples; d worst {dWorst:G3} u (bound {GravityFieldParityVerify.Tolerance:G3}); gradient angle worst {angleWorst:G3} deg (bound {GravityFieldParityVerify.GradientDegrees:G3})");
            if (dWorst > GravityFieldParityVerify.Tolerance) Fail("analytic sample", $"{what}: d is off the law by {dWorst:G4} u > {GravityFieldParityVerify.Tolerance:G4} (the fallback is a spec revision: stop)");
            if (angleWorst > GravityFieldParityVerify.GradientDegrees) Fail("analytic sample", $"{what}: the gradient angle is off by {angleWorst:G4} degrees > {GravityFieldParityVerify.GradientDegrees:G4} (the fallback is a spec revision: stop)");
        }

        // ---- the real zone -----------------------------------------------------------------------------------------------

        static Vector2 At(Orbit orbit) => new Vector2(orbit.Position.x, orbit.Position.y);

        // Renders the field through a downward orthographic camera that culls layer 9 only; the world frame of the texels is
        // asked of the camera, as GravityFieldParityVerify does.
        static RenderTexture RenderField(Camera camera, int width, int height, out Vector2 origin, out Vector2 perTexel)
        {
            var target = new RenderTexture(width, height, 0, RenderTextureFormat.RFloat) { filterMode = FilterMode.Point };
            target.Create();
            var previousTarget = camera.targetTexture;
            var previousMask = camera.cullingMask;
            var previousClear = camera.clearFlags;
            var previousColor = camera.backgroundColor;
            camera.targetTexture = target;
            camera.cullingMask = 1 << GravityLowering.FieldLayer;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.black;
            camera.allowHDR = false;
            camera.allowMSAA = false;
            camera.Render();
            Vector2 Texel(float x, float y)
            {
                var p = camera.ViewportToWorldPoint(new Vector3((x + .5f) / width, (y + .5f) / height, 100f));
                return new Vector2(p.x, p.z);
            }
            origin = Texel(0, 0);
            perTexel = new Vector2(Texel(1, 0).x - origin.x, Texel(0, 1).y - origin.y);
            camera.targetTexture = previousTarget;
            camera.cullingMask = previousMask;
            camera.clearFlags = previousClear;
            camera.backgroundColor = previousColor;
            return target;
        }

        // The planet's family: sun, planet and planetoid in one 256 x 256 window; contours from depth 0 to the deepest body's
        // depth, as MapPresenter.Draw sets the map's range.
        static readonly Vector2 ZoneCentre = new Vector2(300f, -50f);
        const float ZoneHalf = 1600f;

        static void RealZone(Zone zone, Orbit[] orbits, GravityLowering.GravityTerms terms)
        {
            TopFrame(ZoneCentre, ZoneHalf, 256, 256, out var origin, out var perTexel);
            var range = Math.Max(1f, orbits.Max(o => -zone.GetHeight(new float2(o.Position.x, o.Position.y))));
            var levels = new IsolineExtractor.IsolineLevels(0f, range, SlopeEpsilon);
            var size = new Vector2Int(256, 256);
            var result = Extract(terms, origin, perTexel, size, levels, 1 << 20);
            SamplesMatchTheLaw("real zone", result, terms, origin, perTexel, size, p => -zone.GetHeight(new float2(p.x, p.y)));
            var spacing = range / (Contours - 1);
            var contours = result.Segments.Where(s => !IsRay(s.key)).ToArray();
            if (result.Written != result.Requested) Fail("real zone", $"{result.Requested} requested, only {result.Written} written");
            if (contours.Length < 500) { Fail("real zone", $"only {contours.Length} contour segments: the check is vacuous"); return; }

            // contours lie on their level: judged by the sim's own height
            double shipped = 0, mutant = 0;
            foreach (var s in contours)
            {
                var level = (LevelOf(s.key) + 1) * spacing;
                foreach (var p in new[] { s.a, s.b })
                {
                    shipped = Math.Max(shipped, Math.Abs(-zone.GetHeight(new float2(p.x, p.y)) - level) / spacing);
                    var tx = (p.x - origin.x) / perTexel.x;
                    var ty = (p.y - origin.y) / perTexel.y;
                    var onX = Math.Abs(tx - Math.Round(tx)) < 1e-3;     // on a vertical grid line: the edge runs in y
                    var onY = Math.Abs(ty - Math.Round(ty)) < 1e-3;
                    if (onX == onY) continue;
                    // the mutant: the crossing at the edge's midpoint instead of interpolated
                    var q = onX ? new Vector2(p.x, origin.y + (Mathf.Floor((float)ty) + .5f) * perTexel.y)
                                : new Vector2(origin.x + (Mathf.Floor((float)tx) + .5f) * perTexel.x, p.y);
                    mutant = Math.Max(mutant, Math.Abs(-zone.GetHeight(new float2(q.x, q.y)) - level) / spacing);
                }
            }
            Info($"ray segments per level, real zone: {string.Join(" ", Enumerable.Range(0, 12).Select(k => result.Segments.Count(r => IsRay(r.key) && LevelOf(r.key) == k)))}");
            Info($"real zone: {contours.Length} contours, {result.Segments.Length - contours.Length} rays; level error worst {shipped:G4} spacing (mutant midpoint {mutant:G4}, ratio {mutant / shipped:G3})");
            if (shipped > LevelErrorBound) Fail("contours lie on their level", $"worst {shipped:G4} spacings > {LevelErrorBound:G4}");

            // contours close: every endpoint off the field border is shared by exactly one other endpoint of its level
            var minX = Math.Min(origin.x, origin.x + 255 * perTexel.x);
            var maxX = Math.Max(origin.x, origin.x + 255 * perTexel.x);
            var minY = Math.Min(origin.y, origin.y + 255 * perTexel.y);
            var maxY = Math.Max(origin.y, origin.y + 255 * perTexel.y);
            var tolerance = Math.Abs(perTexel.x) * 1e-3f;
            bool Border(Vector2 p) => Math.Abs(p.x - minX) < tolerance || Math.Abs(p.x - maxX) < tolerance
                                      || Math.Abs(p.y - minY) < tolerance || Math.Abs(p.y - maxY) < tolerance;
            var seen = new Dictionary<(int, int, int), int>();
            foreach (var s in contours)
            foreach (var p in new[] { s.a, s.b })
            {
                var key = (LevelOf(s.key), BitConverter.SingleToInt32Bits(p.x), BitConverter.SingleToInt32Bits(p.y));
                seen[key] = seen.TryGetValue(key, out var c) ? c + 1 : 1;
            }
            var open = 0;
            foreach (var s in contours)
            foreach (var p in new[] { s.a, s.b })
                if (!Border(p) && seen[(LevelOf(s.key), BitConverter.SingleToInt32Bits(p.x), BitConverter.SingleToInt32Bits(p.y))] != 2)
                    open++;
            Info($"real zone: {open} contour endpoints off the border without exactly one partner");
            CellBoxes("real zone", result.Segments, origin, perTexel, 256);
            var (zoneConflicts, _) = Orientation("real zone", result.Segments);
            ChainsAreArclength("real zone 256 x 256", result, zoneConflicts);
            if (open != 0) Fail("contours close", $"{open} endpoints are not shared with exactly one other endpoint");
        }

        // The chain cases the spec names beyond the 256 x 256 real zone: the real zone at the map pose (1920 x 1080 over 2200 u) and at
        // 3840 x 2160, and the 60-well stress set (1920 x 1080 at 1 u per sample). Each runs the extractor as shipped, then the
        // orientation and chain checks; the bounds follow once every case has read.
        const int ChainCapacity = 1 << 20;

        static void ChainCases(Zone zone, Orbit[] orbits, GravityLowering.GravityTerms terms)
        {
            var range = Math.Max(1f, orbits.Max(o => -zone.GetHeight(new float2(o.Position.x, o.Position.y))));
            var levels = new IsolineExtractor.IsolineLevels(0f, range, SlopeEpsilon);
            foreach (var (what, w, h) in new[] { ("real zone 1920 x 1080", 1920, 1080), ("real zone 3840 x 2160", 3840, 2160) })
            {
                TopFrame(ZoneCentre, 1100f, w, h, out var origin, out var perTexel);
                var result = Extract(terms, origin, perTexel, new Vector2Int(w, h), levels, ChainCapacity);
                if (result.Written != result.Requested) Fail("chains", $"{what}: {result.Requested} requested, only {result.Written} written");
                var (conflicts, _) = Orientation(what, result.Segments);
                ChainsAreArclength(what, result, conflicts);
                ContoursAreNotRanked(what, result.Segments);
            }
            var stress = WellsFrom(IsolineRenderSmoke.StressWells(out var stressRange));
            try
            {
                var result = Extract(stress, new Vector2(.5f, .5f), Vector2.one, new Vector2Int(1920, 1080), new IsolineExtractor.IsolineLevels(0f, stressRange, SlopeEpsilon), ChainCapacity);
                if (result.Written != result.Requested) Fail("chains", $"stress: {result.Requested} requested, only {result.Written} written");
                var (conflicts, _) = Orientation("stress 60 wells", result.Segments);
                ChainsAreArclength("stress 60 wells", result, conflicts);
                ContoursAreNotRanked("stress 60 wells", result.Segments);
            }
            finally { Free(stress); }
            ChainFramesReuse(zone, orbits, terms);
            ChainBounds();
        }

        // Contours are not ranked: their s is 0 (they are solid by ruling isoline-rays-flow).
        static void ContoursAreNotRanked(string what, IsolineExtractor.IsoSegment[] segments)
        {
            var ranked = segments.Count(s => !IsRay(s.key) && (s.sA != 0f || s.sB != 0f));
            if (ranked != 0) Fail("contours", $"{what}: {ranked} contour segments carry an s other than 0");
        }

        // ---- chain junctions and frame reuse (verdict cut-isoline-chain-arclength.s1) ----------------------------------------------

        static IsolineExtractor.IsoSegment RaySegment(Vector2 a, Vector2 b) => new IsolineExtractor.IsoSegment
        {
            a = a, b = b, key = 1u << 8, cell = 0, slopeA = 1f, slopeB = 1f, depthA = 0f, depthB = 0f
        };

        // An arm of n segments of vector step meeting the junction P: arriving (the last segment ends at P) or leaving (the first
        // starts at P). Coordinates are small integers, so every shared point is bit-equal.
        static void Arm(List<IsolineExtractor.IsoSegment> into, Vector2 p, Vector2 step, int n, bool arriving)
        {
            for (var k = 0; k < n; k++)
            {
                var a = arriving ? p - step * (n - k) : p + step * k;
                into.Add(RaySegment(a, a + step));
            }
        }

        // Hand-made ray segments through the real chain kernels (RecordFinishAndChains over a buffer the fixture wrote), read back.
        static Result ChainsOver(IsolineExtractor.IsoSegment[] segments)
        {
            var extractor = new IsolineExtractor(Shader, Math.Max(segments.Length, 16));
            var command = new CommandBuffer { name = "IsolineChainFixture" };
            try
            {
                var padded = new IsolineExtractor.IsoSegment[extractor.Segments.count];
                Array.Copy(segments, padded, segments.Length);
                extractor.Segments.SetData(padded);
                extractor.Count.SetData(new[] { (uint)segments.Length, (uint)segments.Length });
                extractor.ChainStats.SetData(new uint[4]);
                extractor.RecordFinishAndChains(command, new Vector2Int(64, 64));
                Graphics.ExecuteCommandBuffer(command);
                var all = new IsolineExtractor.IsoSegment[extractor.Segments.count];
                extractor.Segments.GetData(all);
                var stats = new uint[4];
                extractor.ChainStats.GetData(stats);
                return new Result { Segments = all.Take(segments.Length).ToArray(), ChainStats = stats, Written = (uint)segments.Length, Requested = (uint)segments.Length };
            }
            finally
            {
                command.Release();
                extractor.Release();
            }
        }

        // The junction rule through the real kernels: a point shared by three or more ray endpoints ends every chain touching it, so
        // each arm is its own chain; a point of exactly one end and one start joins its two arms. Arms of different lengths, so a
        // wrong link changes a rank. Every case is compared with the CPU rule (BuildChains) by ChainsAreArclength; linking at a
        // junction through the first start found reads far off here (Soul: 8, 4 and 8 segments of 12, 12 and 16 off).
        static void ChainJunctions()
        {
            var p = Vector2.zero;
            var cases = new (string name, int[] arriving, int[] leaving)[]
            {
                ("Y two ends one start", new[] { 4, 3 }, new[] { 4 }),
                ("Y one end two starts", new[] { 4 }, new[] { 4, 5 }),
                ("X two ends two starts", new[] { 4, 3 }, new[] { 4, 5 }),
                ("control one end one start", new[] { 4 }, new[] { 4 }),
            };
            var arrivingSteps = new[] { new Vector2(1f, 0f), new Vector2(0f, -1f) };
            var leavingSteps = new[] { new Vector2(1f, 1f), new Vector2(1f, -1f) };
            foreach (var (name, arriving, leaving) in cases)
            {
                var list = new List<IsolineExtractor.IsoSegment>();
                for (var i = 0; i < arriving.Length; i++) Arm(list, p, arrivingSteps[i], arriving[i], true);
                for (var i = 0; i < leaving.Length; i++) Arm(list, p, leavingSteps[i], leaving[i], false);
                ChainsAreArclength("junction " + name, ChainsOver(list.ToArray()), 0, list.Count);
            }
        }

        // One extractor over several frames with changing fields, as the renderer drives it: the table, the ping-pong links and the
        // stats are per-frame scratch the kernels must clear or overwrite every frame. Every frame is judged like a fresh one (heads,
        // conflicts, unterminated against the CPU, s against the CPU arclength). A table left uncleared after the first frame reads
        // 63546 of the stress frame's 64573 ray segments off (Soul's probe).
        static void ChainFramesReuse(Zone zone, Orbit[] orbits, GravityLowering.GravityTerms terms)
        {
            var range = Math.Max(1f, orbits.Max(o => -zone.GetHeight(new float2(o.Position.x, o.Position.y))));
            var zoneLevels = new IsolineExtractor.IsolineLevels(0f, range, SlopeEpsilon);
            var stress = WellsFrom(IsolineRenderSmoke.StressWells(out var stressRange));
            var stressLevels = new IsolineExtractor.IsolineLevels(0f, stressRange, SlopeEpsilon);
            var extractor = new IsolineExtractor(Shader, ChainCapacity);
            try
            {
                TopFrame(ZoneCentre, 1100f, 1920, 1080, out var zoneOrigin, out var zonePerTexel);
                var frames = new (string what, GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel, Vector2Int size, IsolineExtractor.IsolineLevels levels)[]
                {
                    ("stress", stress, new Vector2(.5f, .5f), Vector2.one, new Vector2Int(1920, 1080), stressLevels),
                    ("stress moved by (13.3, 7.7)", stress, new Vector2(13.8f, 8.2f), Vector2.one, new Vector2Int(1920, 1080), stressLevels),
                    ("real zone 1920 x 1080", terms, zoneOrigin, zonePerTexel, new Vector2Int(1920, 1080), zoneLevels),
                    ("stress again", stress, new Vector2(.5f, .5f), Vector2.one, new Vector2Int(1920, 1080), stressLevels),
                };
                for (var i = 0; i < frames.Length; i++)
                {
                    var (what, t, origin, perTexel, size, levels) = frames[i];
                    var command = new CommandBuffer { name = "IsolineExtractReuse" };
                    extractor.Extract(command, t, origin, perTexel, size, levels);
                    Graphics.ExecuteCommandBuffer(command);
                    command.Release();
                    var count = new uint[2];
                    extractor.Count.GetData(count);
                    var all = new IsolineExtractor.IsoSegment[extractor.Segments.count];
                    extractor.Segments.GetData(all);
                    var stats = new uint[4];
                    extractor.ChainStats.GetData(stats);
                    var result = new Result { Segments = all.Take((int)count[0]).ToArray(), Written = count[0], Requested = count[1], ChainStats = stats };
                    var (conflicts, _) = Orientation($"reused extractor, frame {i + 1} ({what})", result.Segments);
                    ChainsAreArclength($"reused extractor, frame {i + 1} ({what})", result, conflicts);
                }
            }
            finally
            {
                extractor.Release();
                Free(stress);
            }
        }

        // ---- chain cost (reported, not gated) ---------------------------------------------------------------------------------

        // The chain kernels' cost (ChainClear through ChainEmit, J passes): per iteration, Extract recorded 8 times through Finish and
        // 8 times through the chains, each timed on the wall clock to a fence (the count read back); the chain cost is the median
        // over 31 interleaved iterations of the paired difference (the fence and the extraction cancel), beside the median of Extract
        // alone. Soul's replica (r2, GTX 1070): 0.16-0.18 ms at the map pose, 0.75-0.77 ms on the stress set. This cut's kernels
        // (GTX 1070, Starfire, 2026-12-01): 0.19-0.22 ms at the map pose (Extract through Finish 1.07-1.12), 1.0-1.1 ms on the stress
        // set (2.4-2.5), 0.29-0.33 ms at 3840 x 2160 (3.7-3.8). Link and Insert each probe twice (the heads and conflicts tallies
        // read an endpoint's own point), which the replica did not.
        static void ChainCost(string what, GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel, Vector2Int size, IsolineExtractor.IsolineLevels levels)
        {
            const int reps = 8, iterations = 31;
            var extractor = new IsolineExtractor(Shader, ChainCapacity);
            try
            {
                double Time(IsolineExtractor.Stage stage)
                {
                    var command = new CommandBuffer { name = "IsolineChainCost" };
                    for (var r = 0; r < reps; r++) extractor.Extract(command, terms, origin, perTexel, size, levels, stage);
                    var clock = Stopwatch.StartNew();
                    Graphics.ExecuteCommandBuffer(command);
                    extractor.Count.GetData(new uint[2]);
                    clock.Stop();
                    command.Release();
                    return clock.Elapsed.TotalMilliseconds / reps;
                }
                Time(IsolineExtractor.Stage.Segments); Time(IsolineExtractor.Stage.Chains);   // warm up
                var alone = new List<double>();
                var delta = new List<double>();
                var full = new List<double>();
                for (var i = 0; i < iterations; i++)
                {
                    var a = Time(IsolineExtractor.Stage.Segments);
                    var b = Time(IsolineExtractor.Stage.Chains);
                    alone.Add(a); full.Add(b); delta.Add(b - a);
                }
                double Median(List<double> v) { v.Sort(); return v[v.Count / 2]; }
                var counts = new uint[2];
                extractor.Count.GetData(counts);
                var stats = new uint[4];
                extractor.ChainStats.GetData(stats);
                Info($"chain cost {what}: {counts[0]} segments; Extract through Finish {Median(alone):F3} ms, through the chains {Median(full):F3} ms, chain kernels (paired difference, median of {iterations} x {reps} reps) {Median(delta):F3} ms; ChainStats heads {stats[0]} conflicts {stats[1]} unterminated {stats[2]} overflow {stats[3]}");
            }
            finally { extractor.Release(); }
        }

        static void ChainCostCases(Zone zone, Orbit[] orbits, GravityLowering.GravityTerms terms)
        {
            var levels = new IsolineExtractor.IsolineLevels(0f, Math.Max(1f, orbits.Max(o => -zone.GetHeight(new float2(o.Position.x, o.Position.y)))), SlopeEpsilon);
            TopFrame(ZoneCentre, 1100f, 1920, 1080, out var origin, out var perTexel);
            ChainCost("real zone 1920 x 1080", terms, origin, perTexel, new Vector2Int(1920, 1080), levels);
            var stress = WellsFrom(IsolineRenderSmoke.StressWells(out var stressRange));
            try { ChainCost("stress 60 wells", stress, new Vector2(.5f, .5f), Vector2.one, new Vector2Int(1920, 1080), new IsolineExtractor.IsolineLevels(0f, stressRange, SlopeEpsilon)); }
            finally { Free(stress); }
            TopFrame(ZoneCentre, 1100f, 3840, 2160, out var bigOrigin, out var bigPerTexel);
            ChainCost("real zone 3840 x 2160", terms, bigOrigin, bigPerTexel, new Vector2Int(3840, 2160), levels);
        }

        // ---- captures and cost -------------------------------------------------------------------------------------------

        const int CaptureSize = 512;

        static void CapturesAndCost(Zone zone, Orbit[] orbits, GravityLowering.GravityTerms terms)
        {
            // before.png: the ARPG scene's own Map Gravity camera draws the minimap field (as authored, 128 x 128, here over
            // the fixture zone), and Minimap Gravity Lines.mat draws it as it does today.
            var mapCamera = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .FirstOrDefault(c => c.name == "Map Gravity") ?? throw new InvalidOperationException("No camera named Map Gravity in ARPG.unity.");
            var camera = mapCamera;
            camera.transform.position = new Vector3(ZoneCentre.x, camera.transform.position.y, ZoneCentre.y);
            var field = RenderField(camera, 128, 128, out var origin, out var perTexel);
            var linesAsset = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/UI/Minimap Gravity Lines.mat")
                ?? throw new InvalidOperationException("No Minimap Gravity Lines.mat.");
            var range = Math.Max(1f, orbits.Max(o => -zone.GetHeight(new float2(o.Position.x, o.Position.y))));
            var lines = new Material(linesAsset);
            lines.SetTexture("_DetailTex", field);
            lines.SetFloat("_StartDepth", 0f);
            lines.SetFloat("_DepthRange", range);
            var picture = new RenderTexture(CaptureSize, CaptureSize, 0, RenderTextureFormat.ARGB32);
            var previous = RenderTexture.active;
            RenderTexture.active = picture;
            GL.Clear(true, true, Color.black);
            Graphics.Blit(Texture2D.whiteTexture, picture, lines);
            var before = new Texture2D(CaptureSize, CaptureSize, TextureFormat.RGBA32, false);
            before.ReadPixels(new Rect(0, 0, CaptureSize, CaptureSize), 0, 0);
            before.Apply();
            RenderTexture.active = previous;
            File.WriteAllBytes(Path.Combine(_out, "before.png"), before.EncodeToPNG());

            // segments.png: the extracted segments over the same frame, contours cyan and rays magenta.
            var levels = new IsolineExtractor.IsolineLevels(0f, range, SlopeEpsilon);
            var result = Extract(terms, origin, perTexel, new Vector2Int(128, 128), levels, 1 << 18);
            var raster = new Texture2D(CaptureSize, CaptureSize, TextureFormat.RGBA32, false);
            raster.SetPixels32(Enumerable.Repeat(new Color32(0, 0, 0, 255), CaptureSize * CaptureSize).ToArray());
            Vector2 Pixel(Vector2 p) => new Vector2(((p.x - origin.x) / perTexel.x + .5f) / 128f * CaptureSize, ((p.y - origin.y) / perTexel.y + .5f) / 128f * CaptureSize);
            foreach (var s in result.Segments)
                Line(raster, Pixel(s.a), Pixel(s.b), IsRay(s.key) ? new Color32(255, 0, 220, 255) : new Color32(0, 170, 255, 255));
            raster.Apply();
            File.WriteAllBytes(Path.Combine(_out, "segments.png"), raster.EncodeToPNG());
            Info($"captures: {Path.Combine(_out, "before.png")}, {Path.Combine(_out, "segments.png")}; 128 x 128 field extracted {result.Written} segments (requested {result.Requested}), frame centre {ZoneCentre}, half {camera.orthographicSize}, range {range:G6}");
            UnityEngine.Object.DestroyImmediate(before);
            UnityEngine.Object.DestroyImmediate(raster);
            UnityEngine.Object.DestroyImmediate(lines);
            picture.Release();
            UnityEngine.Object.DestroyImmediate(picture);

            // cost: paired interleaved medians of one Extract at 128 x 128 and at 1920 x 1080, each timed to a fence (the
            // count read back). Wall clock around the recorded dispatches and the fence; the GPU recorder only advances
            // with a frame loop, which batchmode has none of, so its reading is reported as it comes.
            TopFrame(ZoneCentre, ZoneHalf, 1920, 1080, out var bigOrigin, out var bigPerTexel);
            var small = new IsolineExtractor(Shader, 1 << 18);
            var large = new IsolineExtractor(Shader, 1 << 20);
            var recorder = Recorder.Get("IsolineExtract");
            recorder.enabled = true;
            try
            {
                double Measure(IsolineExtractor extractor, Vector2 o, Vector2 p, Vector2Int grid)
                {
                    var command = new CommandBuffer { name = "IsolineExtract" };
                    command.BeginSample("IsolineExtract");
                    extractor.Extract(command, terms, o, p, grid, levels);
                    command.EndSample("IsolineExtract");
                    var clock = Stopwatch.StartNew();
                    Graphics.ExecuteCommandBuffer(command);
                    extractor.Count.GetData(new uint[2]);
                    clock.Stop();
                    command.Release();
                    return clock.Elapsed.TotalMilliseconds;
                }
                Measure(small, origin, perTexel, new Vector2Int(128, 128)); Measure(large, bigOrigin, bigPerTexel, new Vector2Int(1920, 1080)); // warm up
                var a = new List<double>();
                var b = new List<double>();
                for (var i = 0; i < 21; i++)
                {
                    a.Add(Measure(small, origin, perTexel, new Vector2Int(128, 128)));
                    b.Add(Measure(large, bigOrigin, bigPerTexel, new Vector2Int(1920, 1080)));
                }
                a.Sort(); b.Sort();
                var counts = new uint[2];
                large.Count.GetData(counts);
                Info($"cost (wall clock to a fence, median of 21 interleaved pairs): 128 x 128 {a[10]:F3} ms; 1920 x 1080 {b[10]:F3} ms; 1920 x 1080 wrote {counts[0]} of {counts[1]} requested; GPU recorder {(recorder.isValid ? recorder.gpuElapsedNanoseconds / 1e6 + " ms" : "unmeasured (no frame loop)")}");
            }
            finally
            {
                recorder.enabled = false;
                small.Release();
                large.Release();
                field.Release();
                UnityEngine.Object.DestroyImmediate(field);
            }
        }

        static void Line(Texture2D target, Vector2 from, Vector2 to, Color32 colour)
        {
            var steps = Mathf.CeilToInt(Mathf.Max(Mathf.Abs(to.x - from.x), Mathf.Abs(to.y - from.y)));
            for (var i = 0; i <= steps; i++)
            {
                var p = steps == 0 ? from : Vector2.Lerp(from, to, i / (float)steps);
                var x = Mathf.RoundToInt(p.x);
                var y = Mathf.RoundToInt(p.y);
                if (x >= 0 && y >= 0 && x < target.width && y < target.height) target.SetPixel(x, y, colour);
            }
        }
    }
}
