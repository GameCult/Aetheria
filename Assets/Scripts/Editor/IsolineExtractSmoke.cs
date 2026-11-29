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
    /// Batchmode check for campaign aetheria-release, cuts isoline-extraction and isoline-s-from-exact-curvature:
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
        const float RhoMax = 500f;
        const float SlopeEpsilon = 1e-3f;
        const int Contours = 21;

        // Margin rule (lodur:ruling:deterministic-bound-margin): a bound sits at the geometric mean of the shipped worst and
        // the least claimed mutant's reading, and the two readings must be at least 1.2 apart. Each constant's comment
        // gives its two readings from the run that set it, and the mutant is emulated from the shipped output on the CPU.
        // Contour endpoint's |-GetHeight - level|, in level spacings, over the real zone: shipped worst 0.0705, least mutant
        // (crossing at the edge midpoint) 0.512, separation 7.25. Re-set on the analytic sample if the run moves them.
        const float LevelErrorBound = 0.19f;
        // Ring ratio sum|ds| / sum(length) minus 1, worst over a profile's rings, on the softened log wells (rho = r exactly):
        // shipped worst 5.3e-4; least mutant (rho = d / |grad d|, tight well) 0.715, separation 37; the raw-theta mutant reads 0.99.
        const float ArcRatioBound = 0.0195f;
        // Ray endpoint |s / r - 1| on the same wells: shipped worst 5.4e-4; least mutant (rho = d / |grad d|) 0.697, separation 36.
        const float RayRhoBound = 0.0194f;
        // Ray endpoint's angle off its level, rad: shipped worst 4.0e-4; least mutant (levels half a step off) 0.262, separation 25.
        const float RayAngleBound = 0.0103f;
        // Endpoint depth |depth / d(r) - 1| and slope |slope / |d'(r)| - 1| on the radial wells: shipped worst 3.5e-4 and 1.1e-3.
        // The bounds are the previous fixtures' (their mutants were read on the texture path and not re-read on the well fixtures).
        const float DepthBound = 0.0049f;
        const float SlopeBound = 0.0133f;
        // Share of the real zone's rays or contours carrying the rho-clamp bit at RhoMax = the zone's radius.
        const float ClampedBound = 0.13f;
        // Share of unclamped real-zone rays whose s rises with depth.
        const float WrongWayBound = 0.226f;
        // The analytic sample against the law: d within GravityFieldParityVerify.Tolerance (0.03 u), the gradient angle within its
        // GradientDegrees (3) where |grad| exceeds its FlatForce (1e-3): the parity verify's own ruled ceilings. kappa through rho
        // = 1 / |kappa| against the CPU closed form in double over the same records, worst relative error over unclamped samples
        // where |grad| > FlatForce: shipped worst 0.0023 (real zone), least mutant PullSlope = 0 13.1 (the saddle fixture; the
        // real zone reads 150), sqrt(0.0023 x 13.1) = 0.174, separation 75. On a radial well kappa does not depend on PullSlope,
        // so the radial fixtures cannot claim that mutant.
        const float AnalyticRhoBound = 0.174f;
        static float _zoneRhoMax;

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
            public Vector4[] Samples;                        // (gx, gy, d, rho) per sample, row-major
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

        // d = -height, grad d and the Hessian of d at p, in double, from GravityField over the records: the same closed form the
        // shader evaluates. mutantSlope replaces PullSlope by 0 (the mutant the kappa bound is set against).
        internal static void CpuSample(GravityLowering.TermRecord[] records, float exaggeration, Vector2 p, bool mutantSlope,
            out double d, out double gx, out double gy, out double hxx, out double hxy, out double hyy)
        {
            double height = 0;
            gx = gy = hxx = hxy = hyy = 0;
            foreach (var t in records)
            {
                double ox = p.x - (double)t.Position.x, oy = p.y - (double)t.Position.y;
                var r = Math.Sqrt(ox * ox + oy * oy);
                if (!(r < t.Outer)) continue;
                height += t.Strength * (double)GravityField.Potential(t.Softening, t.Inner, t.Outer, (float)r) - t.Reference;
                var k = -(double)t.Strength / exaggeration;
                var slope = mutantSlope ? 0.0 : GravityField.PullSlope(t.Softening, t.Inner, t.Outer, (float)r);
                if (r < 1e-6 * t.Softening || r < 1e-20) { hxx += k * slope; hyy += k * slope; continue; }
                var pull = (double)GravityField.Pull(t.Softening, t.Inner, t.Outer, (float)r);
                double ux = ox / r, uy = oy / r, turn = pull / r;
                gx += k * pull * ux;
                gy += k * pull * uy;
                hxx += k * (slope * ux * ux + turn * (1 - ux * ux));
                hxy += k * (slope - turn) * ux * uy;
                hyy += k * (slope * uy * uy + turn * (1 - uy * uy));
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
                var all = new IsolineExtractor.IsoSegment[extractor.Segments.count];
                extractor.Segments.GetData(all);
                return new Result
                {
                    Segments = all.Take((int)count[0]).ToArray(), Backing = all, Written = count[0], Requested = count[1],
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
        static bool Seam(uint key) => (key & (1u << 9)) != 0;
        static bool Clamped(uint key) => (key & (1u << 10)) != 0;
        static float Length(IsolineExtractor.IsoSegment s) => (s.b - s.a).magnitude;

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
                Guarded("captures and cost", () => CapturesAndCost(zone, orbits, terms));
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
        // C# side reads. RhoMax 10 sits below the contour's radius (17 to 20 u), so the rho-clamp bit is set.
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
                var cpu = corners.Select(c => { CpuSample(records, 1f, c, false, out var d, out var gx, out var gy, out _, out _, out _); return (d, gx, gy); }).ToArray();
                var mean = (float)(cpu[0].d + cpu[3].d) / 2f;
                var spacing = 4f * (float)Math.Abs(cpu[3].d - cpu[0].d);
                var levels = new IsolineExtractor.IsolineLevels(mean - spacing, 20f * spacing, 10f, SlopeEpsilon);
                var result = Extract(terms, origin, perTexel, new Vector2Int(2, 2), levels, 16);
                if (result.Written != 1 || result.Requested != 1) { Fail("layout", $"expected one segment, written {result.Written} requested {result.Requested}"); return; }
                var s = result.Segments[0];
                void Near(string what, float got, float want, float tolerance = 1e-3f) { if (Math.Abs(got - want) > tolerance) Fail("layout", $"{what}: {got:G8}, expected {want:G8}"); }
                Near("a.x", s.a.x, 10f); Near("a.y", s.a.y, 21.5f, 2e-3f); Near("b.x", s.b.x, 12f); Near("b.y", s.b.y, 21.5f, 2e-3f);
                // edge 3 joins corners 0 and 3 (a), edge 1 joins corners 1 and 2 (b); every value is the clamped rho (10) times the
                // corner's angle, unwrapped to corner 0, halfway along the edge
                float Theta(int i) => (float)Math.Atan2(-cpu[i].gy, -cpu[i].gx);
                float Unwrapped(int i) => Theta(0) + Mathf.DeltaAngle(Theta(0) * Mathf.Rad2Deg, Theta(i) * Mathf.Rad2Deg) * Mathf.Deg2Rad;
                float Slope(int i) => (float)Math.Sqrt(cpu[i].gx * cpu[i].gx + cpu[i].gy * cpu[i].gy);
                Near("sA", s.sA, 10f * (Unwrapped(0) + Unwrapped(3)) / 2f); Near("sB", s.sB, 10f * (Unwrapped(1) + Unwrapped(2)) / 2f);
                Near("slopeA", s.slopeA, (Slope(0) + Slope(3)) / 2f, 1e-4f); Near("slopeB", s.slopeB, (Slope(1) + Slope(2)) / 2f, 1e-4f);
                Near("depthA", s.depthA, mean, 2e-3f); Near("depthB", s.depthB, mean, 2e-3f);
                if (s.key != (1u << 10)) Fail("layout", $"key {s.key:X}, expected level 0, contour, no seam, rho clamped (0x400)");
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
                float D(int x, int y) { CpuSample(back, 1f, Texel(x, y), false, out var d, out _, out _, out _, out _, out _); return (float)d; }
                var corner = new[] { D(cx, cx), D(cx + 1, cx), D(cx + 1, cx + 1), D(cx, cx + 1) };
                var mean = .25f * (corner[0] + corner[1] + corner[2] + corner[3]);
                var high = Math.Min(corner[0], corner[2]);
                var low = Math.Max(corner[1], corner[3]);
                if (!(high > low + .05f)) { Fail("saddle", $"the fixture's cell does not alternate: corners {string.Join(", ", corner)}"); return; }
                var delta = .2f * (Math.Min(corner[0], corner[2]) - Math.Max(corner[1], corner[3]));
                var spacing = 2f * delta;
                var start = mean - 3.5f * spacing;
                var result = Extract(terms, origin, perTexel, new Vector2Int(n, n), new IsolineExtractor.IsolineLevels(start, 20f * spacing, RhoMax, SlopeEpsilon), 1 << 16);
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
                SamplesMatchTheLaw("saddle", result, terms, origin, perTexel, new Vector2Int(n, n), RhoMax, null);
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
                    var result = Extract(terms, origin, perTexel, new Vector2Int(GridSize, GridSize), new IsolineExtractor.IsolineLevels(start, range, RhoMax, SlopeEpsilon), 1 << 18);
                    var contours = result.Segments.Where(s => !IsRay(s.key)).ToArray();
                    var rays = result.Segments.Where(s => IsRay(s.key)).ToArray();
                    if (contours.Length < 200 || rays.Length < 100) { Fail("along-line", $"{profile.Name}: {contours.Length} contour and {rays.Length} ray segments, the check would be vacuous"); continue; }

                    // contours: summed over a level's ring, the change of s over segment length is 1 where s does not wrap (a single
                    // short segment is dominated by the endpoint interpolation, so the ratio is taken over the ring)
                    double arcWorst = 0, arcMutant = 0, arcMutantRho = 0;
                    var arcLevels = 0;
                    foreach (var ring in contours.Where(s => !Seam(s.key) && !Clamped(s.key) && InBand((s.a + s.b) * .5f - centre)).GroupBy(s => LevelOf(s.key)))
                    {
                        double ds = 0, length = 0, rawTheta = 0, dsRho = 0;
                        foreach (var s in ring)
                        {
                            ds += Math.Abs(s.sB - s.sA);
                            length += Length(s);
                            // mutant: s = raw theta (the angle itself, no radius): it grows by 1 / r per unit of length
                            // mutant: rho = d / |grad d|
                            var thA = Math.Atan2(s.a.y - centre.y, s.a.x - centre.x);
                            var thB = thA + Mathf.DeltaAngle((float)(thA * Mathf.Rad2Deg), Mathf.Atan2(s.b.y - centre.y, s.b.x - centre.x) * Mathf.Rad2Deg) * Mathf.Deg2Rad;
                            dsRho += Math.Abs(thB * s.depthB / s.slopeB - thA * s.depthA / s.slopeA);
                            rawTheta += Math.Abs(Mathf.DeltaAngle(Mathf.Atan2(s.a.y - centre.y, s.a.x - centre.x) * Mathf.Rad2Deg, Mathf.Atan2(s.b.y - centre.y, s.b.x - centre.x) * Mathf.Rad2Deg)) * Mathf.Deg2Rad;
                        }
                        arcWorst = Math.Max(arcWorst, Math.Abs(ds / length - 1.0));
                        arcMutant = Math.Max(arcMutant, Math.Abs(rawTheta / length - 1.0));
                        arcMutantRho = Math.Max(arcMutantRho, Math.Abs(dsRho / length - 1.0));
                        arcLevels++;
                    }

                    // rays: s is the distance to the centre; the mutants take rho = d / |grad d|, and levels half a step off
                    double rhoWorst = 0, rhoMutant = 0, angleWorst = 0, angleMutant = 0, worstAt = 0;
                    var rayCount = 0;
                    var step = 2 * Math.PI / 12;
                    foreach (var s in rays)
                    {
                        if (Clamped(s.key)) continue;
                        foreach (var (p, sv, slope, depth) in new[] { (s.a, s.sA, s.slopeA, s.depthA), (s.b, s.sB, s.slopeB, s.depthB) })
                        {
                            var r = (p - centre).magnitude;
                            if (!InBand(p - centre)) continue;
                            var error = Math.Abs(sv / r - 1.0);
                            if (error > rhoWorst) { rhoWorst = error; worstAt = r; }
                            rhoMutant = Math.Max(rhoMutant, Math.Abs(depth / slope / r - 1.0));
                            var theta = Math.Atan2(p.y - centre.y, p.x - centre.x);
                            double Off(double level) { var diff = Math.Abs(theta - level); return Math.Min(diff, 2 * Math.PI - diff); }
                            angleWorst = Math.Max(angleWorst, Off((LevelOf(s.key) + .5) * step - Math.PI));
                            angleMutant = Math.Max(angleMutant, Off(LevelOf(s.key) * step - Math.PI));
                            rayCount++;
                        }
                    }
                    // no ray in the cell that holds the centre
                    var texel = new Vector2((centre.x - origin.x) / perTexel.x, (centre.y - origin.y) / perTexel.y);
                    var holding = (uint)((int)texel.y * GridSize + (int)texel.x);
                    if (rays.Any(s => s.cell == holding)) Fail("rays", $"{profile.Name}: a ray segment lies in the cell holding the well centre");

                    EndpointAttributes(profile, result.Segments, centre, origin, perTexel, GridSize);
                    SamplesMatchTheLaw("radial " + profile.Name, result, terms, origin, perTexel, new Vector2Int(GridSize, GridSize), RhoMax, null);
                    Continuity("radial " + profile.Name, contours, perTexel);
                    Info($"ray segments per level, {profile.Name}: {string.Join(" ", Enumerable.Range(0, 12).Select(k => rays.Count(r => LevelOf(r.key) == k)))}");
                    Info($"along-line {profile.Name}: {contours.Length} contour / {rays.Length} ray segments; arc ratio error worst over {arcLevels} rings {arcWorst:G4} (mutants: raw theta {arcMutant:G4}, rho = d/|g| {arcMutantRho:G4}); ray rho error worst {rhoWorst:G4} at r={worstAt:F1} (mutant d/|g| worst {rhoMutant:G4}, {rayCount} endpoints); ray angle error worst {angleWorst:G4} rad (mutant half-step levels {angleMutant:G4})");
                    {
                        if (arcWorst > ArcRatioBound) Fail("along-line", $"{profile.Name}: contour |ds|/length is off by {arcWorst:G4} > {ArcRatioBound:G4}");
                        if (rhoWorst > RayRhoBound) Fail("along-line", $"{profile.Name}: ray s is off the distance by {rhoWorst:G4} > {RayRhoBound:G4}");
                        if (angleWorst > RayAngleBound) Fail("rays", $"{profile.Name}: a ray endpoint's angle is off its level by {angleWorst:G4} rad > {RayAngleBound:G4}");
                    }
                }
                finally { Free(terms); }
            }
        }

        // ---- endpoint attributes, continuity, cell, ray window -----------------------------------------------------------------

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

        // The seam bit says s jumps by a full turn between a straddling cell and its neighbour. At every pair of bitwise-equal
        // contour endpoints where s jumps, one side must carry the bit; and the field must have jumps (else the check is vacuous).
        static void Continuity(string what, IsolineExtractor.IsoSegment[] contours, Vector2 perTexel)
        {
            var jump = .5f * Math.Max(Math.Abs(perTexel.x), Math.Abs(perTexel.y));
            var seen = new Dictionary<(int, int, int), (float s, bool seam)>();
            int jumps = 0, unflagged = 0;
            foreach (var seg in contours)
            foreach (var (p, sv) in new[] { (seg.a, seg.sA), (seg.b, seg.sB) })
            {
                var key = (LevelOf(seg.key), BitConverter.SingleToInt32Bits(p.x), BitConverter.SingleToInt32Bits(p.y));
                if (seen.TryGetValue(key, out var other))
                {
                    if (Math.Abs(other.s - sv) > jump)
                    {
                        jumps++;
                        if (!other.seam && !Seam(seg.key)) unflagged++;
                    }
                    seen.Remove(key);
                }
                else seen[key] = (sv, Seam(seg.key));
            }
            Info($"continuity {what}: {jumps} jumps in s between shared endpoints, {unflagged} without a seam bit");
            if (jumps == 0) Fail("seam", $"{what}: no jump in s anywhere; the check is vacuous");
            if (unflagged != 0) Fail("seam", $"{what}: {unflagged} jumps in s have no seam-flagged side");
        }

        // s on the real zone: how much of it the rho clamp spoils, and whether it runs the way the flowing dashes need (a
        // ray's s falls as it descends toward a well). The mutant (s negated) reads the complement.
        static void RealZoneS(IsolineExtractor.IsoSegment[] segments)
        {
            var rays = segments.Where(s => IsRay(s.key)).ToArray();
            var contours = segments.Where(s => !IsRay(s.key)).ToArray();
            double rayClamped = rays.Count(s => Clamped(s.key)) / (double)rays.Length;
            double contourClamped = contours.Count(s => Clamped(s.key)) / (double)contours.Length;
            var live = rays.Where(s => !Clamped(s.key) && Math.Abs(s.depthB - s.depthA) > 1e-4f).ToArray();
            var wrong = live.Count(s => (s.sB - s.sA) * (s.depthB - s.depthA) > 0) / (double)live.Length;
            Info($"real zone s: rho clamped on {rayClamped:P1} of rays, {contourClamped:P1} of contours (RhoMax {_zoneRhoMax:G5}); {live.Length} unclamped rays, s rises with depth on {wrong:P1} (mutant s negated {1 - wrong:P1})");
            if (rayClamped > ClampedBound || contourClamped > ClampedBound) Fail("real zone s", $"rho is clamped on {rayClamped:P1} of rays, {contourClamped:P1} of contours > {ClampedBound:P0}");
            if (wrong > WrongWayBound) Fail("real zone s", $"s rises with depth on {wrong:P1} of unclamped rays > {WrongWayBound:P0}");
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
                var result = Extract(terms, origin, perTexel, new Vector2Int(GridSize, GridSize), new IsolineExtractor.IsolineLevels(start, range, RhoMax, SlopeEpsilon), 1 << 18);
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
                var levels = new IsolineExtractor.IsolineLevels(start, range, RhoMax, SlopeEpsilon);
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
        // records when null), the gradient angle against the CPU closed form, and rho = 1 / |kappa| against the CPU closed form in
        // double, with the mutant PullSlope = 0 (the Hessian's radial part dropped) read beside it.
        static void SamplesMatchTheLaw(string what, Result result, GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel,
            Vector2Int size, float rhoMax, Func<Vector2, double> truthD)
        {
            var records = ReadRecords(terms);
            var texel = Math.Max(Math.Abs(perTexel.x), Math.Abs(perTexel.y));
            double dWorst = 0, angleWorst = 0, rhoWorst = 0, rhoMutant = 0;
            var rhoCount = 0;
            for (var y = 0; y < size.y; y++)
            for (var x = 0; x < size.x; x++)
            {
                var sample = result.Samples[y * size.x + x];
                var p = origin + new Vector2(x * perTexel.x, y * perTexel.y);
                CpuSample(records, terms.Exaggeration, p, false, out var d, out var gx, out var gy, out var hxx, out var hxy, out var hyy);
                dWorst = Math.Max(dWorst, Math.Abs(sample.z - (truthD?.Invoke(p) ?? d)));
                var slope = Math.Sqrt(gx * gx + gy * gy);
                if (slope <= GravityFieldParityVerify.FlatForce) continue;
                var cross = sample.x * gy - sample.y * gx;
                var dot = sample.x * gx + sample.y * gy;
                angleWorst = Math.Max(angleWorst, Math.Abs(Math.Atan2(cross, dot)) * 180 / Math.PI);
                double Rho(double hxx_, double hxy_, double hyy_)
                {
                    var kappa = (gy * gy * hxx_ - 2 * gx * gy * hxy_ + gx * gx * hyy_) / (slope * slope * slope);
                    return Math.Abs(kappa) > 1e-12 ? 1.0 / Math.Abs(kappa) : double.PositiveInfinity;
                }
                var rho = Rho(hxx, hxy, hyy);
                if (!(rho > texel * 1.01 && rho < rhoMax * .99)) continue;
                CpuSample(records, terms.Exaggeration, p, true, out _, out _, out _, out var mxx, out var mxy, out var myy);
                rhoWorst = Math.Max(rhoWorst, Math.Abs(sample.w / rho - 1));
                rhoMutant = Math.Max(rhoMutant, Math.Abs(Rho(mxx, mxy, myy) / rho - 1));
                rhoCount++;
            }
            Info($"analytic sample, {what}: {size.x * size.y} samples; d worst {dWorst:G3} u (bound {GravityFieldParityVerify.Tolerance:G3}); gradient angle worst {angleWorst:G3} deg (bound {GravityFieldParityVerify.GradientDegrees:G3}); rho worst relative error {rhoWorst:G3} over {rhoCount} unclamped samples (mutant PullSlope = 0 {rhoMutant:G3}, bound {AnalyticRhoBound:G3})");
            if (dWorst > GravityFieldParityVerify.Tolerance) Fail("analytic sample", $"{what}: d is off the law by {dWorst:G4} u > {GravityFieldParityVerify.Tolerance:G4} (the fallback is a spec revision: stop)");
            if (angleWorst > GravityFieldParityVerify.GradientDegrees) Fail("analytic sample", $"{what}: the gradient angle is off by {angleWorst:G4} degrees > {GravityFieldParityVerify.GradientDegrees:G4} (the fallback is a spec revision: stop)");
            if (rhoCount < 50) Fail("analytic sample", $"{what}: only {rhoCount} samples carry a kappa reading, the check is vacuous");
            if (rhoWorst > AnalyticRhoBound) Fail("analytic sample", $"{what}: rho is off the closed form by {rhoWorst:G4} > {AnalyticRhoBound:G4}");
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
            // RhoMax from the zone: its radius, the largest curvature radius a contour can have inside it.
            _zoneRhoMax = zone.Pack.Radius;
            var levels = new IsolineExtractor.IsolineLevels(0f, range, _zoneRhoMax, SlopeEpsilon);
            var size = new Vector2Int(256, 256);
            var result = Extract(terms, origin, perTexel, size, levels, 1 << 20);
            SamplesMatchTheLaw("real zone", result, terms, origin, perTexel, size, _zoneRhoMax, p => -zone.GetHeight(new float2(p.x, p.y)));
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
            Continuity("real zone", contours, perTexel);
            CellBoxes("real zone", result.Segments, origin, perTexel, 256);
            RealZoneS(result.Segments);
            if (open != 0) Fail("contours close", $"{open} endpoints are not shared with exactly one other endpoint");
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
            var levels = new IsolineExtractor.IsolineLevels(0f, range, zone.Pack.Radius, SlopeEpsilon);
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
