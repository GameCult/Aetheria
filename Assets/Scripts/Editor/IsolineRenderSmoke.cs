using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using float2 = CultMath.float2;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;
using Seg = IsolineExtractor.IsoSegment;

namespace Aetheria.EditorTools
{
    /// <summary>
    /// Batchmode check for campaign aetheria-release, cut isoline-renderer: IsolineRender.compute draws a segment buffer.
    /// Hand-made segments and orthographic or tactical views for the geometry checks (the smoke's raw variant writes
    /// float4(D, h, s, dir) of one family), the real zone for the flow check, captures for the operator and a cost report.
    ///
    /// Needs a graphics device: run WITHOUT -nographics.
    ///   Unity -batchmode -projectPath &lt;repo&gt; -executeMethod Aetheria.EditorTools.IsolineRenderSmoke.Run -logFile &lt;path&gt;
    /// Do not pass -quit: Run exits the Editor itself, 0 on success and 1 on any failure. Captures go to ISOLINE_SMOKE_OUT when
    /// it is set, else to a fresh directory under the temp path; the paths are logged.
    /// </summary>
    public static class IsolineRenderSmoke
    {
        const string Tag = "[IsolineRenderSmoke]";
        const float SlopeEpsilon = 1e-3f;
        // The fixtures' sizes (hand-made segments, stress, tactical and flow): segments the extractor and the screen scratch hold,
        // and tile-list entries the pool holds. The views' own are GameSettings.MapIsolines and MinimapIsolines.
        const int FixtureSegments = 1 << 20;
        const int FixturePool = 1 << 22;

        // Margin rule (lodur:ruling:deterministic-bound-margin): a bound sits at the geometric mean of the shipped reading and
        // the least claimed mutant's reading, at least 1.2 apart on each side. Each constant's comment gives both readings
        // from the run that set it; mutants are emulated on the CPU from the same inputs.
        const float DistanceBound = 0.0049f;
        const float SplitBound = 0.0314f;
        const float SeamBound = 0.0278f;
        const float DensityBound = 0.0053f;
        const float PerspectiveHBound = 3.8f;
        const float PerspectiveSBound = 33.5f;
        const float WrongWayBound = 0.045f;
        const float FlowLagBound = 3.5f;
        // Cost gate (cut isoline-wiring), Extract plus Draw per view at its shipped settings. Map: the median of 7 warm runs of 31 x 8 reps
        // (the first Cost of a session is cold and discarded), shipped 2.237 to 2.400 over four sessions (baseline of 08b1a13cd 2.289),
        // bound 2.75 = 1.2 x baseline. The minimap's absolute reading drifts with the GPU's load, clock and the session (medians 0.347,
        // 0.383, 0.446, 0.487; single runs 0.29 to 0.76), so it is gated on a ratio from one interleaved loop, which cancels the load: the
        // view over the same view at CellPixels 1 (double the sampling density, the regression claimed), paired per iteration. Shipped
        // 0.684 (pairs 0.620 to 0.810; unpaired sessions 0.62 to 0.68, one 0.90 from a clock ramp), the regression 1.0: margin rule
        // sqrt(0.684 x 1.0) = 0.83, taken as 0.82, separation 1.20 and 1.22. Its absolute reading is reported.
        const double MapCostBound = 2.75, MinimapCostRatioBound = 0.82;
        // Pan bound, in steps (margin rule, lodur:ruling:deterministic-bound-margin): shipped worst 0.0024 (the live duel's 31 map poses,
        // the soul pass; this smoke's 31 map poses read 0.0014, the minimap's 0), least claimed mutant 0.934 (the step differenced from two
        // projected points, run on this smoke's map poses; the soul pass read 1.3 live; the no-snap origin reads 27.3);
        // sqrt(0.0024 x 0.934) = 0.047, taken as 0.05: separation 21 and 19.
        internal const double AnchorBound = 0.05;

        static bool _ok = true;
        static string _out;
        static string _wrote = "";

        static void Fail(string check, string detail)
        {
            Debug.LogError($"{Tag} FAIL {check}: {detail}");
            _ok = false;
        }

        static void Info(string message) => Debug.Log($"{Tag} {message}");

        static ComputeShader Load(string name) => AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/" + name)
            ?? throw new InvalidOperationException("No " + name);

        static ComputeShader ExtractShader => Load("IsolineExtract.compute");
        static ComputeShader RenderShader => Load("IsolineRender.compute");

        // ---- views and plumbing -------------------------------------------------------------------------------------------

        sealed class View
        {
            public Camera Camera;
            public GameObject Owner;
            public int W, H;
            public Matrix4x4 ViewProjection => GL.GetGPUProjectionMatrix(Camera.projectionMatrix, true) * Camera.worldToCameraMatrix;
            public void Dispose() => UnityEngine.Object.DestroyImmediate(Owner);
        }

        // A downward orthographic view: world (x, z) lands at pixel ((x - cx) / pp + W / 2, (z - cz) / pp + H / 2), row 0 at the bottom.
        static View Ortho(Vector2 centre, float halfHeight, int w, int h)
        {
            var owner = new GameObject("Isoline Render Smoke View") { hideFlags = HideFlags.HideAndDontSave };
            var camera = owner.AddComponent<Camera>();
            camera.orthographic = true;
            camera.orthographicSize = halfHeight;
            camera.aspect = w / (float)h;
            camera.nearClipPlane = .3f;
            camera.farClipPlane = 1000f;
            owner.transform.SetPositionAndRotation(new Vector3(centre.x, 100f, centre.y), Quaternion.Euler(90f, 0f, 0f));
            return new View { Camera = camera, Owner = owner, W = w, H = h };
        }

        // The tactical pose (ActionGameManager.PoseTactical): pitch GameSettings.TacticalPitch, the chase camera's 60 degree lens.
        static View Tactical(Vector2 target, float distance, float pitch, float yaw, int w, int h)
        {
            var owner = new GameObject("Isoline Render Smoke Tactical") { hideFlags = HideFlags.HideAndDontSave };
            var camera = owner.AddComponent<Camera>();
            camera.orthographic = false;
            camera.fieldOfView = 60f;
            camera.aspect = w / (float)h;
            camera.nearClipPlane = .3f;
            camera.farClipPlane = 6000f;
            var rotation = Quaternion.Euler(pitch, yaw, 0f);
            owner.transform.SetPositionAndRotation(new Vector3(target.x, 0f, target.y) - rotation * Vector3.forward * distance, rotation);
            return new View { Camera = camera, Owner = owner, W = w, H = h };
        }

        static Seg Segment(Vector2 a, Vector2 b, float sA, float sB, float depthA, float depthB, bool ray = false, uint level = 0, float slope = .32f) => new Seg
        {
            a = a, b = b, sA = sA, sB = sB, slopeA = slope, slopeB = slope, depthA = depthA, depthB = depthB,
            key = (level & 0xFFu) | (ray ? 1u << 8 : 0u), cell = 0
        };

        static Seg Contour(Vector2 a, Vector2 b) => Segment(a, b, 0f, (b - a).magnitude, .1f, .1f);

        static IsolineExtractor.IsolineLevels Levels => new IsolineExtractor.IsolineLevels(0f, 1f, SlopeEpsilon);

        sealed class Frame
        {
            public int W, H;
            public Vector4[] Px;
            public uint[] Stats;
            public Vector4 At(int x, int y) => Px[y * W + x];
        }

        // Draws hand-made segments through the renderer's own Draw: raw writes float4(D, h, s, dir) of one family into a float
        // target; otherwise the composite lands in an ARGBHalf target, as in the shipped path.
        static Frame Draw(View view, Seg[] segments, IsolineLook look, bool raw, int family = 0, float time = 0f, int count = -1,
            int pool = 1 << 20, float dilation = -1f, int bufferLength = 0, Action<IsolineRenderer> prepare = null, Action<IsolineRenderer> inspect = null,
            IsolineExtractor.IsolineLevels? levels = null)
        {
            var capacity = Math.Max(Math.Max(segments.Length, bufferLength), 16);
            var renderer = new IsolineRenderer(ExtractShader, RenderShader, capacity, pool) { DilationOverride = dilation };
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 48);
            var counts = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 2, sizeof(uint));
            var target = new RenderTexture(view.W, view.H, 0, raw ? RenderTextureFormat.ARGBFloat : RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                { enableRandomWrite = true, filterMode = FilterMode.Point };
            target.Create();
            var command = new CommandBuffer { name = "IsolineRenderSmoke" };
            try
            {
                var padded = new Seg[capacity];
                Array.Copy(segments, padded, segments.Length);
                buffer.SetData(padded);
                var written = (uint)(count < 0 ? segments.Length : count);
                counts.SetData(new[] { written, written });
                prepare?.Invoke(renderer);
                renderer.Draw(command, buffer, counts, levels ?? Levels, view.ViewProjection, target, look, time, raw, family);
                Graphics.ExecuteCommandBuffer(command);
                var frame = new Frame { W = view.W, H = view.H, Px = Read(target), Stats = new uint[6] };
                renderer.Stats.GetData(frame.Stats);
                inspect?.Invoke(renderer);
                return frame;
            }
            finally
            {
                command.Release();
                target.Release();
                UnityEngine.Object.DestroyImmediate(target);
                buffer.Release();
                counts.Release();
                renderer.Release();
            }
        }

        static Vector4[] Read(RenderTexture target)
        {
            var format = target.format == RenderTextureFormat.ARGBFloat ? TextureFormat.RGBAFloat : TextureFormat.RGBAHalf;
            var texture = new Texture2D(target.width, target.height, format, false, true);
            var previous = RenderTexture.active;
            RenderTexture.active = target;
            texture.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
            texture.Apply();
            RenderTexture.active = previous;
            var colours = texture.GetPixels();
            UnityEngine.Object.DestroyImmediate(texture);
            return colours.Select(c => new Vector4(c.r, c.g, c.b, c.a)).ToArray();
        }

        static double Median(List<double> values)
        {
            values.Sort();
            return values[values.Count / 2];
        }

        // Straight alpha cannot be compared where alpha is near zero: ink over black.
        static Vector4 Premultiplied(Vector4 p) => new Vector4(p.x * p.w, p.y * p.w, p.z * p.w, p.w);

        static float Sgn(float v) => v > 0f ? 1f : v < 0f ? -1f : 0f;

        static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            var d = b - a;
            var l2 = Vector2.Dot(d, d);
            var u = l2 > 1e-12f ? Mathf.Clamp01(Vector2.Dot(p - a, d) / l2) : 0f;
            return (p - (a + d * u)).magnitude;
        }

        // The CPU projection the checks judge by: the camera's own view and projection matrices, the world segment clipped
        // to clip w >= IsolineRenderer.NearW, pixels with row 0 at the bottom. Independent of the shader's matrix handling.
        static bool Project(View view, Vector2 a, Vector2 b, out Vector2 pa, out Vector2 pb, out float t0, out float t1)
        {
            var viewM = view.Camera.worldToCameraMatrix;
            var projM = view.Camera.projectionMatrix;
            Vector4 Clip(Vector2 p) => projM * (viewM * new Vector4(p.x, 0f, p.y, 1f));
            var cA = Clip(a);
            var cB = Clip(b);
            var dA = cA.w - IsolineRenderer.NearW;
            var dB = cB.w - IsolineRenderer.NearW;
            t0 = 0f; t1 = 1f; pa = pb = default;
            if (dA < 0f && dB < 0f) return false;
            if (dA < 0f) t0 = dA / (dA - dB);
            else if (dB < 0f) t1 = dA / (dA - dB);
            Vector2 Pixel(Vector4 c) => new Vector2((c.x / c.w * .5f + .5f) * view.W, (c.y / c.w * .5f + .5f) * view.H);
            pa = Pixel(Vector4.Lerp(cA, cB, t0));
            pb = Pixel(Vector4.Lerp(cA, cB, t1));
            return true;
        }

        static (Vector2, Vector2) UnclippedPixels(View view, Vector2 a, Vector2 b)
        {
            var m = view.Camera.projectionMatrix * view.Camera.worldToCameraMatrix;
            Vector2 Pixel(Vector2 p)
            {
                var c = m * new Vector4(p.x, 0f, p.y, 1f);
                return new Vector2((c.x / c.w * .5f + .5f) * view.W, (c.y / c.w * .5f + .5f) * view.H);
            }
            return (Pixel(a), Pixel(b));
        }

        // The world point on the ground plane under a pixel (bottom-up, fractional), from the camera's matrices.
        static Vector2 Unproject(View view, Vector2 pixel)
        {
            var inverse = (view.Camera.projectionMatrix * view.Camera.worldToCameraMatrix).inverse;
            var ndc = new Vector2(pixel.x / view.W * 2f - 1f, pixel.y / view.H * 2f - 1f);
            var near = inverse.MultiplyPoint(new Vector3(ndc.x, ndc.y, -1f));
            var far = inverse.MultiplyPoint(new Vector3(ndc.x, ndc.y, 1f));
            var k = near.y / (near.y - far.y);
            var hit = Vector3.Lerp(near, far, k);
            return new Vector2(hit.x, hit.z);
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
            if (string.IsNullOrEmpty(_out)) _out = Path.Combine(Path.GetTempPath(), "isoline-render-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_out);
            Info($"captures go to {_out}; device {SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType})");

            var work = Path.Combine(Path.GetTempPath(), "isoline-render-work-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            ComputeBuffer wells = null;
            GameObject field = null;
            try
            {
                Guarded("distance is exact", DistanceExact);
                Guarded("split invariance", SplitInvariance);
                Guarded("union, not sum", UnionNotSum);
                Guarded("density counts lines", DensityCountsLines);
                Guarded("tiles leave no seams", NoSeams);
                Guarded("perspective", Perspective);
                Guarded("composite moves the way raw dir says", CompositeFlow);
                Guarded("count guard", CountGuard);
                Guarded("pool guard", PoolGuard);
                Guarded("crowded tile", CrowdedTile);
                Guarded("per-family look", PerFamilyLook);
                Guarded("dash filter", DashFilter);

                EditorSceneManager.OpenScene("Assets/Scenes/ARPG.unity", OpenSceneMode.Single);
                var settings = AssetDatabase.LoadAssetAtPath<GameSettings>("Assets/Resources/Settings.asset")
                    ?? throw new InvalidOperationException("No Settings.asset.");
                var material = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Brushes/Gravity Field.mat")
                    ?? throw new InvalidOperationException("No Gravity Field.mat.");
                var zone = GravityFieldParityVerify.BuildZone(settings, work, out var orbits, multiRoot: true);
                var terms = GravityLowering.Lower(zone, 0f, ref wells);
                field = GravityLowering.CreateField(material);
                Guarded("flow follows depth near the real-zone saddle", () => FlowOnRealZone(zone, orbits, terms));
                Guarded("dashes match true arclength", () => DashesMatchTrueArclength(zone, orbits, terms));
                Guarded("stress field and the shipped pool", StressAndPool);
                var views = new IsolineExtractor.IsolineLevels(0f, ContourRange(zone, orbits), SlopeEpsilon);
                Guarded("grid is world-anchored", () => GridIsWorldAnchored(settings, terms, views));
                Guarded("shipped capacities hold", () => ShippedCapacitiesHold(settings, terms, views));
                Guarded("overflow message", () => OverflowMessageNamesTheNumbers(settings, terms, views));
                Guarded("captures and cost", () => CapturesAndCost(zone, orbits, terms, settings));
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

        // ---- shader mutants the first smoke missed (verdict cut-isoline-renderer.s1, finding smoke-misses-three-shader-mutants) -----

        // Bounds by the margin rule. CrowdBound: shipped worst |h - cpu| 1.1e-5 px (X1 on ab17b688b), M10 (the chunk loop reads
        // min(63, left) entries, dropping the 64th) reads h 9.5 at the dropped segment: sqrt(1.1e-5 x 9.5), separation 929.
        // FamilyBound: shipped raw D of a SigmaD 6 ray 1.0e-6 off its kernel truth, M19 (the ray reads the contour's sigmaD 3)
        // 0.2102 off: sqrt(1.0e-6 x 0.2102) = 4.6e-4, separation 456. DashSpreadBound: relative spread of the composite along
        // a dash at a 0.4 px period, shipped 0.0047, M17 (filter width 1e-4) emulated 0.455: sqrt = 0.0462, separation 9.8.
        // CrowdDensityBound is a gross gate, not a margin bound: relative |D - cpu| (shipped 0.0143 absolute at the worst
        // pixel) has no claimed mutant; M10's D reading was never measured.
        const float CrowdBound = 0.0102f;
        const float CrowdDensityBound = 0.01f;
        const float FamilyBound = 4.6e-4f;
        const float DashSpreadBound = 0.0462f;

        // Erf in double, Numerical Recipes erfc Chebyshev, 1.2e-7 relative.
        static double Erf64(double x)
        {
            var z = Math.Abs(x);
            var t = 1.0 / (1.0 + 0.5 * z);
            var r = t * Math.Exp(-z * z - 1.26551223 + t * (1.00002368 + t * (0.37409196 + t * (0.09678418 + t * (-0.18628806 + t * (0.27886807 + t * (-1.13520398 + t * (1.48851587 + t * (-0.82215223 + t * 0.17087277)))))))));
            return x >= 0 ? 1 - r : r - 1;
        }

        // n short segments in one 8 x 8 tile (n = 64..400, so the cooperative load runs several chunks): raw h and D at every pixel
        // around them against a CPU brute force; then one unique-nearest segment placed at list index 0, 63, 64, 127, 128 and n - 1
        // must be the one the pixel on it reads. Kills M10, which drops the 64th entry of each chunk.
        static void CrowdedTile()
        {
            var view = Unit256();
            try
            {
                var look = PlainLook();
                var rng = new System.Random(3);
                float worstH = 0f, worstD = 0f, worstUnique = 0f;
                var sigma = look.Contour.SigmaD;
                foreach (var n in new[] { 64, 65, 128, 129, 200, 400 })
                {
                    var list = new List<Seg>();
                    for (var i = 0; i < n; i++)
                    {
                        var c = new Vector2(80f + (float)rng.NextDouble() * 8f, 80f + (float)rng.NextDouble() * 8f);
                        var angle = (float)rng.NextDouble() * Mathf.PI;
                        var half = 1.5f + (float)rng.NextDouble() * 1.5f;
                        var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * half;
                        list.Add(Contour(c - dir, c + dir));
                    }
                    var frame = Draw(view, list.ToArray(), look, true);
                    var pixels = list.Select(s => { Project(view, s.a, s.b, out var pa, out var pb, out _, out _); return (pa, pb); }).ToArray();
                    for (var y = 64; y < 104; y++)
                    for (var x = 64; x < 104; x++)
                    {
                        var p = new Vector2(x + .5f, y + .5f);
                        var nearest = pixels.Min(q => DistanceToSegment(p, q.pa, q.pb));
                        if (nearest <= look.Dilation) worstH = Mathf.Max(worstH, Mathf.Abs(frame.At(x, y).y - nearest));
                        if (nearest > 2f) continue;
                        double density = 0;
                        foreach (var q in pixels)
                        {
                            var e = q.pb - q.pa;
                            var length = e.magnitude;
                            var unit = e / length;
                            var along = Vector2.Dot(p - q.pa, unit);
                            var across = unit.x * (p.y - q.pa.y) - unit.y * (p.x - q.pa.x);
                            density += Math.Exp(-across * across / (2 * sigma * sigma)) * .5 * (Erf64((length - along) / (sigma * Math.Sqrt(2))) - Erf64(-along / (sigma * Math.Sqrt(2))));
                        }
                        worstD = Mathf.Max(worstD, Mathf.Abs(frame.At(x, y).x - (float)density) / Mathf.Max((float)density, 1f));
                    }
                    if (frame.Stats[0] != frame.Stats[1] || frame.Stats[2] != 0)
                        Fail("crowded tile", $"n {n}: tile entries requested {frame.Stats[0]} written {frame.Stats[1]} truncated {frame.Stats[2]}");
                }
                foreach (var n in new[] { 64, 65, 128, 129, 200 })
                foreach (var unique in new[] { 0, 63, 64, 127, 128, n - 1 })
                {
                    if (unique >= n) continue;
                    var list = new List<Seg>();
                    for (var i = 0; i < n; i++)
                    {
                        if (i == unique) list.Add(Contour(new Vector2(80f, 80.5f), new Vector2(80.6f, 80.5f)));
                        else { var c = new Vector2(86f + (float)rng.NextDouble() * 2f, 88f + (float)rng.NextDouble() * 1.5f); list.Add(Contour(c, c + new Vector2(1f, 0f))); }
                    }
                    // pixel (80, 80) has its centre on the unique segment: its distance is 0
                    worstUnique = Mathf.Max(worstUnique, Draw(view, list.ToArray(), look, true).At(80, 80).y);
                }
                Info($"crowded tile: worst |h - cpu| {worstH:G3} px, worst relative |D - cpu| {worstD:G3}, unique-nearest h {worstUnique:G3} px (M10 reads 9.5)");
                if (worstH > CrowdBound) Fail("crowded tile", $"worst |h - cpu| {worstH:G4} > {CrowdBound:G4}");
                if (worstUnique > CrowdBound) Fail("crowded tile", $"the unique nearest segment reads h {worstUnique:G4} > {CrowdBound:G4}: it was dropped from a tile list");
                if (worstD > CrowdDensityBound) Fail("crowded tile", $"worst relative |D - cpu| {worstD:G4} > {CrowdDensityBound:G4}");
            }
            finally { view.Dispose(); }
        }

        // The ray family carries its own SigmaD: a ray of SigmaD 6 beside a contour SigmaD 3 reads the SigmaD 6 kernel in raw D.
        // Kills M19, whose ray reads the contour's sigmaD and so the 3 kernel.
        static void PerFamilyLook()
        {
            var view = Unit256();
            try
            {
                var look = PlainLook();
                look.Ray.SigmaD = 6f; look.Contour.SigmaD = 3f; look.Ray.W = 6f; look.Contour.W = 1f; look.Ray.Period = 0f; look.Ray.Base = Color.white;
                var ray = new[] { Segment(new Vector2(10f, 128f), new Vector2(246f, 128f), 0f, 236f, .1f, .1f, true) };
                var d = Draw(view, ray, look, true, 1).At(128, 125).x;
                var truth = Mathf.Exp(-2.5f * 2.5f / (2f * 36f));
                var mutant = Mathf.Exp(-2.5f * 2.5f / (2f * 9f));
                var wide = Draw(view, ray, look, false).At(128, 125).w;
                var thin = look; thin.Ray.W = 1.5f;
                var narrow = Draw(view, ray, thin, false).At(128, 125).w;
                Info($"per-family look: ray raw D {d:F4} (kernel truth {truth:F4}, mutant reads {mutant:F4}, |error| {Mathf.Abs(d - truth):G3} against mutant {Mathf.Abs(mutant - truth):G3}); composite alpha 2.5 px off the line W 6 {wide:F3}, W 1.5 {narrow:F3}");
                if (Mathf.Abs(d - truth) > FamilyBound) Fail("per-family look", $"ray raw D {d:G4} is not the SigmaD 6 kernel {truth:G4} (bound {FamilyBound:G4})");
                if (wide < .6f || narrow > .4f) Fail("per-family look", $"the ray's width does not follow its family's W: {wide:G3} / {narrow:G3}");
            }
            finally { view.Dispose(); }
        }

        // The dash is box-filtered over the pixel footprint (w = |ds/dp| / Period). A straight ray with s = arclength:
        // (a) Period 0.4 px, the footprint 2.5 periods: the composite along the line is flat at the duty (the sampling phase
        // is set so the two alternating pixel phases see the same ink; M17 samples the unfiltered square wave and alternates
        // between ink and none); (b) Period 40 px: every dash edge has a pixel strictly between its levels (the box filter's
        // edge pixel), where M17 steps. M17 is emulated from two renders of the same ray, solid and duty 0.
        static void DashFilter()
        {
            var view = Unit256();
            try
            {
                var look = PlainLook();
                look.Ray.W = 6f; look.Ray.Base = Color.white; look.Ray.Speed = 0f;
                float Alpha(Frame f, int x) => f.At(x, 128).w;
                Frame Ray(float period, float duty, float x0)
                {
                    var l = look;
                    l.Ray.Period = period;
                    l.Ray.Duty = duty;
                    return Draw(view, new[] { Segment(new Vector2(x0, 128f), new Vector2(246f, 128f), 0f, 246f - x0, .1f, .1f, true) }, l, false);
                }
                float RelativeSpread(Func<int, float> value)
                {
                    var values = Enumerable.Range(12, 232).Select(value).ToList();
                    var mean = values.Average();
                    return Mathf.Sqrt(values.Select(v => (v - mean) * (v - mean)).Average()) / mean;
                }

                // (a) pixel x has s = x + .5 - x0 = (.02 + 2.5 (x - 10)) periods of .4: phase .02 at x = 10, then .52, .02, ...
                var x0a = 10.5f - .008f;
                var dashed = Ray(.4f, .5f, x0a);
                var solid = Ray(0f, 1f, x0a);
                var none = Ray(.4f, 0f, x0a);
                var shipped = RelativeSpread(x => Alpha(dashed, x));
                var mutant = RelativeSpread(x =>
                {
                    var phase = ((x + .5f - x0a) / .4f) % 1f;
                    return phase < .5f ? Alpha(solid, x) : Alpha(none, x);
                });
                Info($"dash filter: relative spread of the composite along a 0.4 px period {shipped:G3} (M17 emulated {mutant:G3}, ratio {mutant / Mathf.Max(shipped, 1e-9f):G3}), bound {DashSpreadBound:G3}");
                if (shipped > DashSpreadBound) Fail("dash filter", $"spread {shipped:G4} > {DashSpreadBound:G4} at the sub-pixel period");

                // (b) edges at s = 20 + 20 k for a 40 px period at duty .5, landing .37 px into a pixel
                var wide = Ray(40f, .5f, 10.37f);
                var peak = Enumerable.Range(12, 232).Max(x => Alpha(wide, x));
                var trough = Enumerable.Range(12, 232).Min(x => Alpha(wide, x));
                int between = 0, steps = 0;
                for (var x = 12; x < 243; x++)
                {
                    var f = (Alpha(wide, x) - trough) / (peak - trough);
                    var g = (Alpha(wide, x + 1) - trough) / (peak - trough);
                    if (f > .1f && f < .9f) between++;
                    if ((f >= .9f && g <= .1f) || (f <= .1f && g >= .9f)) steps++;
                }
                Info($"dash filter: 40 px period, {between} edge pixels between 0.1 and 0.9 of the dash, {steps} hard steps (an unfiltered square wave has no edge pixels: M17 steps at every edge)");
                if (steps > 0 || between < 10) Fail("dash filter", $"edges are not antialiased: {between} pixels between the levels, {steps} hard steps");
            }
            finally { view.Dispose(); }
        }

        // ---- s quality on the map pose (verdict cut-isoline-renderer.s1, findings ray-dashes-alias-from-s-jitter and
        // ray-noise-grows-as-texel-shrinks) --------------------------------------------------------------------------------

        internal sealed class Chain
        {
            public List<int> Seg = new List<int>();
            public List<bool> Rev = new List<bool>();
        }

        internal sealed class Edge
        {
            public Vector2 P0, P1;
            public float S0, S1, L;
            public int Seg;
            public bool Rev;
            public float Ds => S1 - S0;
        }

        static (int, int) PointKey(Vector2 p) => (BitConverter.SingleToInt32Bits(p.x), BitConverter.SingleToInt32Bits(p.y));

        // The polylines of one family: segments joined where exactly two endpoints share a bit-equal point.
        internal static List<Chain> BuildChains(Seg[] segs, uint family)
        {
            var ends = new Dictionary<(int, int), List<(int seg, int end)>>();
            void Add(Vector2 p, int seg, int end)
            {
                var k = PointKey(p);
                if (!ends.TryGetValue(k, out var l)) ends[k] = l = new List<(int, int)>();
                l.Add((seg, end));
            }
            for (var i = 0; i < segs.Length; i++)
            {
                if (((segs[i].key >> 8) & 1u) != family) continue;
                Add(segs[i].a, i, 0);
                Add(segs[i].b, i, 1);
            }
            var used = new bool[segs.Length];
            var chains = new List<Chain>();
            for (var i = 0; i < segs.Length; i++)
            {
                if (((segs[i].key >> 8) & 1u) != family || used[i]) continue;
                var c = new Chain();
                c.Seg.Add(i); c.Rev.Add(false); used[i] = true;
                while (true)
                {
                    var last = c.Seg[c.Seg.Count - 1];
                    var rev = c.Rev[c.Rev.Count - 1];
                    var l = ends[PointKey(rev ? segs[last].a : segs[last].b)];
                    if (l.Count != 2) break;
                    var o = l[0].seg == last ? l[1] : l[0];
                    if (used[o.seg]) break;
                    used[o.seg] = true; c.Seg.Add(o.seg); c.Rev.Add(o.end == 1);
                }
                while (true)
                {
                    var first = c.Seg[0];
                    var rev = c.Rev[0];
                    var l = ends[PointKey(rev ? segs[first].b : segs[first].a)];
                    if (l.Count != 2) break;
                    var o = l[0].seg == first ? l[1] : l[0];
                    if (used[o.seg]) break;
                    used[o.seg] = true; c.Seg.Insert(0, o.seg); c.Rev.Insert(0, o.end == 0);
                }
                chains.Add(c);
            }
            return chains;
        }

        internal static List<Edge> EdgesOf(Seg[] segs, Chain c)
        {
            var list = new List<Edge>();
            for (var i = 0; i < c.Seg.Count; i++)
            {
                var s = segs[c.Seg[i]];
                var r = c.Rev[i];
                var e = new Edge { Seg = c.Seg[i], Rev = r, P0 = r ? s.b : s.a, P1 = r ? s.a : s.b, S0 = r ? s.sB : s.sA, S1 = r ? s.sA : s.sB };
                e.L = (e.P1 - e.P0).magnitude;
                list.Add(e);
            }
            return list;
        }

        static double Pct(List<double> v, double q)
        {
            if (v.Count == 0) return double.NaN;
            var a = v.OrderBy(x => x).ToList();
            return a[Mathf.Clamp((int)(q * (a.Count - 1)), 0, a.Count - 1)];
        }

        static string Pcts(List<double> v) => $"p5 {Pct(v, .05):G3} p25 {Pct(v, .25):G3} p50 {Pct(v, .5):G3} p75 {Pct(v, .75):G3} p95 {Pct(v, .95):G3}";

        // Records the extraction through the terms on the caller grid and the draw into target, saves the PNG and returns the pixels.
        static Frame RecordFrame(in GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel, Vector2Int size,
            IsolineExtractor.IsolineLevels levels, View view, IsolineLook look, string name, float time = 0f)
        {
            var renderer = new IsolineRenderer(ExtractShader, RenderShader, FixtureSegments, FixturePool);
            var target = HalfTarget(view.W, view.H);
            try
            {
                RecordAndSave(renderer, terms, origin, perTexel, size, levels, view.ViewProjection, target, look, name, time);
                return new Frame { W = view.W, H = view.H, Px = Read(target) };
            }
            finally
            {
                renderer.Release();
                target.Release();
                UnityEngine.Object.DestroyImmediate(target);
            }
        }

        static Seg[] ExtractThrough(in GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel, Vector2Int size, IsolineExtractor.IsolineLevels levels)
        {
            var extractor = new IsolineExtractor(ExtractShader, FixtureSegments);
            var command = new CommandBuffer { name = "IsolineSQuality" };
            try
            {
                extractor.Extract(command, terms, origin, perTexel, size, levels);
                Graphics.ExecuteCommandBuffer(command);
                return ReadExtraction(extractor).Item1;
            }
            finally
            {
                command.Release();
                extractor.Release();
            }
        }

        // ---- dashes match true arclength (the look gate; cut isoline-chain-arclength) ---------------------------------------------

        // Dash run lengths along the ray chains: over every chain longer than 150 px, the 3 x 3 maximum of the frame's alpha sampled
        // once per pixel along the chain, taken as on where it exceeds half the chain's peak; the lengths of the runs of on and
        // of off, in px.
        static List<double> DashRuns(Seg[] segs, List<Chain> chains, View view, Frame frame, float ppx, bool withLoops = false)
        {
            var runs = new List<double>();
            foreach (var chain in chains)
            {
                var e = EdgesOf(segs, chain);
                if (!withLoops && IsClosed(e)) continue;
                if (e.Sum(x => x.L) / ppx < 150f) continue;
                var samples = new List<float>();
                foreach (var edge in e)
                {
                    var steps = Mathf.Max(1, Mathf.RoundToInt(edge.L / ppx));
                    for (var q = 0; q < steps; q++)
                    {
                        var p = Vector2.Lerp(edge.P0, edge.P1, (q + .5f) / steps);
                        Project(view, p, p, out var pa, out _, out _, out _);
                        var ix = Mathf.Clamp((int)pa.x, 0, view.W - 1);
                        var iy = Mathf.Clamp((int)pa.y, 0, view.H - 1);
                        var m = 0f;
                        for (var dy = -1; dy <= 1; dy++)
                        for (var dx = -1; dx <= 1; dx++) m = Mathf.Max(m, frame.At(Mathf.Clamp(ix + dx, 0, view.W - 1), Mathf.Clamp(iy + dy, 0, view.H - 1)).w);
                        samples.Add(m);
                    }
                }
                if (samples.Count < 100) continue;
                var threshold = .5f * samples.Max();
                if (threshold < .02f) continue;
                var on = samples.Select(v => v > threshold).ToList();
                var run = 1;
                for (var q = 1; q < on.Count; q++)
                {
                    if (on[q] != on[q - 1]) { runs.Add(run); run = 1; }
                    else run++;
                }
            }
            return runs;
        }

        // A closed loop of ray segments (the iso-angle curve around a local extremum of the gradient angle) has no tail: the junction rule
        // gives it no start for the ranking, so its s is not arclength and its dashes break at every joint. Dash runs are read along open
        // chains; the loops are counted beside them.
        static bool IsClosed(List<Edge> edges) => edges.Count >= 2 && PointKey(edges[0].P0) == PointKey(edges[edges.Count - 1].P1);

        // The reference: the same segments with s replaced, on the CPU, by the cumulative arclength along BuildChains' chain, with its
        // origin where the extractor puts it: s = 0 at the start of the chain's last segment (the tail), negative before it, so
        // sA = -(length from this segment's start to the tail's start) and sB = sA + |b - a|. An origin at the head instead puts a
        // different dash phase at the chain ends: the tail's s runs 0 to its own length, so a dash starts one segment before the
        // chain ends and every chain ends in a fragment of that length (map pose, run length p5 6 px against 36 px from a head
        // origin, the same segments). The spacing is the same; the run-length percentiles are not, because of the ends. A chain that
        // runs b to a in BuildChains is read the other way round; a closed loop, which has no tail, keeps its s.
        static Seg[] WithChainArclength(Seg[] segs, List<Chain> chains)
        {
            var copy = (Seg[])segs.Clone();
            foreach (var chain in chains)
            {
                List<int> order;
                if (chain.Rev.All(r => !r)) order = chain.Seg;
                else if (chain.Rev.All(r => r)) order = chain.Seg.AsEnumerable().Reverse().ToList();
                else continue;
                if (IsClosed(EdgesOf(segs, chain))) continue;
                var prefix = new double[order.Count + 1];
                for (var i = 0; i < order.Count; i++) prefix[i + 1] = prefix[i] + (segs[order[i]].b - segs[order[i]].a).magnitude;
                var tailStart = prefix[order.Count - 1];
                for (var i = 0; i < order.Count; i++)
                {
                    copy[order[i]].sA = (float)(prefix[i] - tailStart);
                    copy[order[i]].sB = (float)(prefix[i + 1] - tailStart);
                }
            }
            return copy;
        }

        // Margin rule against the curvature-radius mutant (s = the level set radius, 3d8a0d1d3: its run lengths at the map pose, measured by this same code, read p5 2,
        // p25 10 and p50 46 px, Soul's unity-mut.log base run). Against this reference (p5 6, p25 44, p50 51 px at the map pose) that
        // is |ln(mutant / reference)| 1.10, 1.48 and 0.103. The shipped frames equal the reference frames to the pixel at both poses
        // (|ln| 0 at every percentile), so the shipped reading is floored at one pixel of run length: ln(7/6) 0.154, ln(45/44) 0.0225,
        // ln(52/51) 0.0194. Bounds at the geometric means: p5 0.412 (separation 7.1), p25 0.182 (66), p50 0.0447 (5.3). The flow
        // Flow pose (verdict cut-isoline-chain-arclength.s1, finding flow-p5-bound-below-its-floor): p5 is 1 px there, so one pixel of
        // quantisation is |ln| 0.693, above any bound a mutant could fall under: the p5 gate is dropped. p25 and p50 take Soul's
        // real-shader mutants (mutA and mutB soul.txt) at the flow pose, those the one-pixel floor separates by 1.2: p25 floor
        // ln(13/12) 0.080 against the least claimed, M8 (the tail has a rank) 0.405, bound 0.180, separation 5.1 (M3 0.734, M5 1.39;
        // M2 J = 8 reads 0.080, unclaimed); p50 floor ln(31/30) 0.0328 against M3 (rank counts segments) 0.105, bound 0.0587,
        // separation 3.2 (M5 2.01; M2 0.0328, M8 0, M4 0 unclaimed).
        const double DashP5Bound = 0.412, DashP25Bound = 0.182, DashP50Bound = 0.0447, FlowP25Bound = 0.180, FlowP50Bound = 0.0587;

        // The map pose (Period 160 u, 78.5 px) and Soul's flow pose (Period 60 u at 1.17 u/px), rays only: the dash run lengths of
        // the frame drawn from the extractor's segments against the frame drawn from the same segments with s replaced by the CPU
        // arclength. Writes e1-after.png (the map pose, rays only), flow-after.png and flow-reference.png (the flow pose in the
        // default look, beside Soul's flow-arclen.png).
        static void DashesMatchTrueArclength(Zone zone, Orbit[] orbits, GravityLowering.GravityTerms terms)
        {
            var levels = new IsolineExtractor.IsolineLevels(0f, ContourRange(zone, orbits), SlopeEpsilon);
            foreach (var (name, centre, half, w, h, period, speed) in new[] { ("map", ZoneCentre, 1100f, 1920, 1080, 160f, .35f), ("flow", Saddle, 300f, 512, 512, 60f, 1f) })
            {
                var view = Ortho(centre, half, w, h);
                try
                {
                    var ppx = 2f * half / h;
                    IsolineExtractSmoke.TopFrame(centre, half, w, h, out var origin, out var perTexel);
                    var segs = ExtractThrough(terms, origin, perTexel, new Vector2Int(w, h), levels);
                    var chains = BuildChains(segs, 1u);
                    var reference = WithChainArclength(segs, chains);
                    var rayLook = IsolineLook.Default;
                    rayLook.Contour.W = 0f; rayLook.Contour.G = 0f; rayLook.Contour.Bloom = 0f; rayLook.Ray.Bloom = 0f;
                    rayLook.Ray.Period = period; rayLook.Ray.Speed = speed;
                    var shippedFrame = Draw(view, segs, rayLook, false, levels: levels, pool: FixturePool);
                    var referenceFrame = Draw(view, reference, rayLook, false, levels: levels, pool: FixturePool);
                    var shippedRuns = DashRuns(segs, chains, view, shippedFrame, ppx);
                    var referenceRuns = DashRuns(segs, chains, view, referenceFrame, ppx);
                    Info($"dashes {name} pose, loops included: run length px shipped {Pcts(DashRuns(segs, chains, view, shippedFrame, ppx, true))}; reference {Pcts(DashRuns(segs, chains, view, referenceFrame, ppx, true))}");
                    if (shippedRuns.Count < 40 || referenceRuns.Count < 40) { Fail("dashes", $"{name}: {shippedRuns.Count} and {referenceRuns.Count} dash runs, the check would be vacuous"); continue; }
                    Info($"dashes {name} pose: {segs.Count(s => ((s.key >> 8) & 1u) != 0)} ray segments, {chains.Count} chains of which {chains.Count(c => IsClosed(EdgesOf(segs, c)))} closed loops of {chains.Where(c => IsClosed(EdgesOf(segs, c))).Sum(c => c.Seg.Count)} segments (not measured); run length px shipped {Pcts(shippedRuns)} ({shippedRuns.Count} runs); reference (CPU arclength) {Pcts(referenceRuns)} ({referenceRuns.Count} runs)");
                    var gates = name == "map"
                        ? new[] { ("p5", .05, DashP5Bound), ("p25", .25, DashP25Bound), ("p50", .5, DashP50Bound) }
                        : new[] { ("p25", .25, FlowP25Bound), ("p50", .5, FlowP50Bound) };
                    foreach (var (label, q, bound) in gates)
                    {
                        var gap = Math.Abs(Math.Log(Pct(shippedRuns, q) / Pct(referenceRuns, q)));
                        Info($"dashes {name} {label}: shipped {Pct(shippedRuns, q):G3} reference {Pct(referenceRuns, q):G3} |ln(shipped/reference)| {gap:G3} (bound {bound:G3})");
                        if (gap > bound) Fail("dashes", $"{name} {label}: shipped run length {Pct(shippedRuns, q):G3} px against the arclength reference's {Pct(referenceRuns, q):G3}: |ln| {gap:G3} > {bound:G3}");
                    }
                    if (name == "map") SaveFrame("e1-after.png", shippedFrame);
                    else
                    {
                        // the operator's pictures: Soul's flow pose in the default look, shipped and reference
                        var flowLook = IsolineLook.Default;
                        flowLook.Ray.Period = period; flowLook.Ray.Speed = speed;
                        SaveFrame("flow-after.png", Draw(view, segs, flowLook, false, levels: levels, pool: FixturePool));
                        SaveFrame("flow-reference.png", Draw(view, reference, flowLook, false, levels: levels, pool: FixturePool));
                    }
                }
                finally { view.Dispose(); }
            }
        }

        static void Guarded(string name, Action check)
        {
            try { check(); }
            catch (Exception e) { Fail(name, e.ToString()); }
        }

        // ---- geometry checks ---------------------------------------------------------------------------------------------

        static readonly Seg[] ExactSet =
        {
            Contour(new Vector2(20.3f, 30.7f), new Vector2(200.1f, 60.2f)),
            Contour(new Vector2(40f, 200f), new Vector2(41.5f, 120f)),
            Contour(new Vector2(100f, 100f), new Vector2(180f, 180f)),
            Contour(new Vector2(10f, 10f), new Vector2(246f, 12f)),
            Contour(new Vector2(128f, 128f), new Vector2(129f, 128.5f)),
            Contour(new Vector2(220f, 230f), new Vector2(150.7f, 210.3f)),
        };

        static IsolineLook PlainLook()
        {
            var look = IsolineLook.Default;
            look.Contour.Bloom = 0f;
            look.Ray.Bloom = 0f;
            return look;
        }

        // The view at one world unit per pixel: world (x, z) is pixel (x, z) up to the half-pixel centre.
        static View Unit256() => Ortho(new Vector2(128f, 128f), 128f, 256, 256);

        // Raw h at every pixel within R of a segment matches the CPU distance from the pixel centre to the projected segment.
        // Mutant: pixel positions without the half-pixel centre offset.
        static void DistanceExact()
        {
            var view = Unit256();
            try
            {
                var look = PlainLook();
                var frame = Draw(view, ExactSet, look, true);
                var r = look.Dilation;
                float shipped = 0f, mutant = 0f; var checkedPixels = 0;
                var pixels = ExactSet.Select(s => { Project(view, s.a, s.b, out var pa, out var pb, out _, out _); return (pa, pb); }).ToArray();
                for (var y = 0; y < view.H; y++)
                for (var x = 0; x < view.W; x++)
                {
                    var p = new Vector2(x + .5f, y + .5f);
                    var truth = pixels.Min(q => DistanceToSegment(p, q.pa, q.pb));
                    if (truth > r) continue;
                    checkedPixels++;
                    shipped = Mathf.Max(shipped, Mathf.Abs(frame.At(x, y).y - truth));
                    var wrong = pixels.Min(q => DistanceToSegment(new Vector2(x, y), q.pa, q.pb));
                    mutant = Mathf.Max(mutant, Mathf.Abs(frame.At(x, y).y - wrong));
                }
                Info($"distance is exact: {checkedPixels} pixels within R {r:G3} px; worst |h - cpu| {shipped:G3} px (mutant without the half-pixel centre {mutant:G3}, ratio {mutant / Mathf.Max(shipped, 1e-9f):G3})");
                if (checkedPixels < 1000) Fail("distance is exact", $"only {checkedPixels} pixels checked");
                if (shipped > DistanceBound) Fail("distance is exact", $"worst {shipped:G4} px > {DistanceBound:G4}");
            }
            finally { view.Dispose(); }
        }

        // One straight line as 1 segment and as 64 collinear segments agree on raw D and raw h.
        static void SplitInvariance()
        {
            var view = Unit256();
            try
            {
                var a = new Vector2(20.2f, 40.4f);
                var b = new Vector2(220.6f, 200.2f);
                var whole = new[] { Contour(a, b) };
                var pieces = Enumerable.Range(0, 64).Select(i => Contour(Vector2.Lerp(a, b, i / 64f), Vector2.Lerp(a, b, (i + 1) / 64f))).ToArray();
                var look = PlainLook();
                var one = Draw(view, whole, look, true);
                var many = Draw(view, pieces, look, true);
                float dD = 0f, dH = 0f, mutantD = 0f; var counted = 0;
                var sigmaD = look.Contour.SigmaD;
                for (var y = 0; y < view.H; y++)
                for (var x = 0; x < view.W; x++)
                {
                    var p = new Vector2(x + .5f, y + .5f);
                    if (DistanceToSegment(p, a, b) > 4f) continue;
                    counted++;
                    dD = Mathf.Max(dD, Mathf.Abs(one.At(x, y).x - many.At(x, y).x));
                    dH = Mathf.Max(dH, Mathf.Abs(one.At(x, y).y - many.At(x, y).y));
                    // the mutant counts segments: each piece adds its own kernel with no share-of-line weight
                    var sumPieces = 0f;
                    for (var i = 0; i < 64; i++)
                    {
                        var h = DistanceToSegment(p, Vector2.Lerp(a, b, i / 64f), Vector2.Lerp(a, b, (i + 1) / 64f));
                        sumPieces += Mathf.Exp(-h * h / (2f * sigmaD * sigmaD));
                    }
                    var single = Mathf.Exp(-DistanceToSegment(p, a, b) * DistanceToSegment(p, a, b) / (2f * sigmaD * sigmaD));
                    mutantD = Mathf.Max(mutantD, Mathf.Abs(sumPieces - single));
                }
                Info($"split invariance: {counted} pixels; worst |D1 - D64| {dD:G3}, |h1 - h64| {dH:G3} (mutant counting segments {mutantD:G3}, ratio {mutantD / Mathf.Max(dD, 1e-9f):G3}); D on the line {one.At(120, 90).x:F4}");
                if (dD > SplitBound || dH > SplitBound) Fail("split invariance", $"D {dD:G4} h {dH:G4} > {SplitBound:G4}");
            }
            finally { view.Dispose(); }
        }

        // Every segment duplicated: raw h and the composite with Bloom 0 equal the single set.
        static void UnionNotSum()
        {
            var view = Unit256();
            try
            {
                var look = PlainLook();
                var set = ExactSet.Concat(new[]
                {
                    Segment(new Vector2(60f, 60f), new Vector2(200f, 140f), 0f, 100f, .1f, .05f, true),
                    Segment(new Vector2(60f, 220f), new Vector2(200f, 80f), 0f, 100f, .1f, .05f, true)
                }).ToArray();
                var doubled = set.Concat(set).ToArray();
                var rawOne = Draw(view, set, look, true);
                var rawTwo = Draw(view, doubled, look, true);
                var compOne = Draw(view, set, look, false);
                var compTwo = Draw(view, doubled, look, false);
                float dH = 0f, dC = 0f;
                for (var i = 0; i < rawOne.Px.Length; i++)
                {
                    dH = Mathf.Max(dH, Mathf.Abs(rawOne.Px[i].y - rawTwo.Px[i].y));
                    dC = Mathf.Max(dC, (compOne.Px[i] - compTwo.Px[i]).magnitude);
                }
                var peak = compOne.Px.Max(p => p.w);
                Info($"union, not sum: worst |h1 - h2| {dH:G3}; worst composite difference {dC:G3} (peak alpha {peak:G3}; an additive core or glow doubles the ink: ~{peak:G3})");
                if (dH > 1e-4f || dC > .01f * peak) Fail("union, not sum", $"h {dH:G4}, composite {dC:G4}");
            }
            finally { view.Dispose(); }
        }

        // One long line through a pixel gives raw D near 1; K parallel lines inside sigmaD give the kernel-weighted count.
        static void DensityCountsLines()
        {
            var view = Unit256();
            try
            {
                var look = PlainLook();
                var sigma = look.Contour.SigmaD;
                var single = Draw(view, new[] { Contour(new Vector2(10f, 128f), new Vector2(246f, 128f)) }, look, true);
                var ys = new[] { 100f, 102f, 104f };
                var parallel = Draw(view, ys.Select(y => Contour(new Vector2(10f, y), new Vector2(246f, y))).ToArray(), look, true);
                float worst = 0f, mutant = 0f;
                for (var x = 60; x < 190; x++)
                {
                    float Truth(float py, float[] lines) => lines.Sum(y => Mathf.Exp(-(py - y) * (py - y) / (2f * sigma * sigma)));
                    var d1 = Truth(128.5f, new[] { 128f });
                    worst = Mathf.Max(worst, Mathf.Abs(single.At(x, 128).x - d1));
                    var dK = Truth(101.5f, ys);
                    worst = Mathf.Max(worst, Mathf.Abs(parallel.At(x, 101).x - dK));
                    // the mutant: the kernel with its mass left in (unnormalised along the normal as well as the line)
                    mutant = Mathf.Max(mutant, Mathf.Abs(parallel.At(x, 101).x * sigma * Mathf.Sqrt(2f * Mathf.PI) - dK));
                }
                Info($"density counts lines: long line D {single.At(128, 128).x:F4}, three lines at 2 px D {parallel.At(128, 101).x:F4}; worst |D - kernel sum| {worst:G3} (mutant unnormalised kernel {mutant:G3}, ratio {mutant / Mathf.Max(worst, 1e-9f):G3})");
                if (worst > DensityBound) Fail("density counts lines", $"worst {worst:G4} > {DensityBound:G4}");
            }
            finally { view.Dispose(); }
        }

        // A synthetic crowd: concentric polylines and spokes around a centre.
        static Seg[] Crowd(Vector2 centre)
        {
            var list = new List<Seg>();
            for (var ring = 0; ring < 7; ring++)
            {
                var radius = 24f + ring * 13f;
                for (var i = 0; i < 72; i++)
                {
                    var a0 = i / 72f * Mathf.PI * 2f;
                    var a1 = (i + 1) / 72f * Mathf.PI * 2f;
                    list.Add(Segment(centre + radius * new Vector2(Mathf.Cos(a0), Mathf.Sin(a0)), centre + radius * new Vector2(Mathf.Cos(a1), Mathf.Sin(a1)),
                        radius * a0, radius * a1, .1f, .1f, false, (uint)ring));
                }
            }
            for (var spoke = 0; spoke < 12; spoke++)
            {
                var angle = (spoke + .5f) / 12f * Mathf.PI * 2f;
                var dir = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
                for (var i = 0; i < 20; i++)
                    list.Add(Segment(centre + dir * (20f + i * 5f), centre + dir * (25f + i * 5f), 20f + i * 5f, 25f + i * 5f, .15f, .05f, true, (uint)spoke));
            }
            return list.ToArray();
        }

        // The same field rendered with the view shifted by 4 pixels (half a tile) agrees with the unshifted one.
        // Mutant: binning dilation 0.
        static void NoSeams()
        {
            var set = Crowd(new Vector2(128f, 128f));
            var look = IsolineLook.Default;
            double Disagreement(float dilation)
            {
                var a = Ortho(new Vector2(128f, 128f), 128f, 256, 256);
                var b = Ortho(new Vector2(132f, 128f), 128f, 256, 256);
                try
                {
                    var fa = Draw(a, set, look, false, dilation: dilation);
                    var fb = Draw(b, set, look, false, dilation: dilation);
                    var worst = 0f; var wx = 0; var wy = 0; var many = 0;
                    for (var y = 0; y < 256; y++)
                    for (var x = 8; x < 240; x++)
                    {
                        var d = (Premultiplied(fa.At(x + 4, y)) - Premultiplied(fb.At(x, y))).magnitude;
                        if (d > .05f) many++;
                        if (d > worst) { worst = d; wx = x; wy = y; }
                    }
                    Info($"seams probe (dilation {dilation}): worst at ({wx},{wy}) A {fa.At(wx + 4, wy)} B {fb.At(wx, wy)}; {many} pixels differ by more than .05 (premultiplied)");
                    return worst;
                }
                finally { a.Dispose(); b.Dispose(); }
            }
            var shipped = Disagreement(-1f);
            var mutant = Disagreement(0f);
            Info($"tiles leave no seams: worst composite difference after a 4 px shift {shipped:G3} (mutant dilation 0 {mutant:G3}, ratio {mutant / Math.Max(shipped, 1e-9):G3}); R {look.Dilation:G3} px");
            if (shipped > SeamBound) Fail("tiles leave no seams", $"worst {shipped:G4} > {SeamBound:G4}");
        }

        // The tactical pose over a world line that runs behind the eye: no NaN or Inf, h as the CPU clipped projection says,
        // s as the unprojected pixel says. Mutant: s interpolated linearly in screen space.
        static void Perspective()
        {
            var view = Tactical(Vector2.zero, 600f, 55f, 0f, 640, 360);
            try
            {
                var a = new Vector2(0f, -1500f);
                var b = new Vector2(30f, 800f);
                var length = (b - a).magnitude;
                var line = Segment(a, b, 0f, length, .1f, .05f, true);
                var look = PlainLook();
                var raw = Draw(view, new[] { line }, look, true, 1);
                var composite = Draw(view, new[] { line, Contour(new Vector2(-300f, -1500f), new Vector2(200f, 600f)) }, look, false);
                var bad = raw.Px.Concat(composite.Px).Count(p => float.IsNaN(p.x + p.y + p.z + p.w) || float.IsInfinity(p.x + p.y + p.z + p.w));
                if (!Project(view, a, b, out var pa, out var pb, out var t0, out var t1)) { Fail("perspective", "the line is entirely behind the eye"); return; }
                if (t0 <= 0f && t1 >= 1f) { Fail("perspective", "the line does not cross the near plane: the fixture is vacuous"); return; }
                float worstH = 0f, worstS = 0f, mutantS = 0f, mutantH = 0f; var hPixels = 0; var sPixels = 0;
                var r = look.Dilation;
                // the mutant without the near clip: both ends projected as they are, the one behind the eye mirrored through the screen
                var unclipped = UnclippedPixels(view, a, b);
                var ua = unclipped.Item1; var ub = unclipped.Item2;
                for (var y = 0; y < view.H; y++)
                for (var x = 0; x < view.W; x++)
                {
                    var p = new Vector2(x + .5f, y + .5f);
                    var truth = DistanceToSegment(p, pa, pb);
                    if (truth > r) continue;
                    var px = raw.At(x, y);
                    hPixels++;
                    worstH = Mathf.Max(worstH, Mathf.Abs(px.y - truth));
                    mutantH = Mathf.Max(mutantH, Mathf.Abs(DistanceToSegment(p, ua, ub) - truth));
                    if (truth > 1.5f) continue;
                    // s: the nearest screen point of the CPU segment, unprojected onto the ground, then onto the line
                    var d = pb - pa;
                    var u = Mathf.Clamp01(Vector2.Dot(p - pa, d) / Vector2.Dot(d, d));
                    var world = Unproject(view, pa + d * u);
                    var sTruth = Mathf.Clamp(Vector2.Dot(world - a, b - a) / length, 0f, length);
                    var sLinear = Mathf.Lerp(t0, t1, u) * length;
                    sPixels++;
                    worstS = Mathf.Max(worstS, Mathf.Abs(px.z - sTruth));
                    mutantS = Mathf.Max(mutantS, Mathf.Abs(sLinear - sTruth));
                }
                Info($"perspective: {bad} NaN/Inf values; clipped t range {t0:F4}..{t1:F4}; {hPixels} pixels, worst |h - cpu| {worstH:G3} px (mutant without the near clip {mutantH:G3}, ratio {mutantH / Mathf.Max(worstH, 1e-9f):G3}); {sPixels} pixels, worst |s - unprojected| {worstS:G3} u (mutant screen-linear s {mutantS:G3}, ratio {mutantS / Mathf.Max(worstS, 1e-9f):G3})");
                if (bad != 0) Fail("perspective", $"{bad} NaN or Inf values in the targets");
                if (hPixels < 100 || sPixels < 50) Fail("perspective", $"only {hPixels} h pixels and {sPixels} s pixels");
                if (worstH > PerspectiveHBound) Fail("perspective", $"h off by {worstH:G4} px > {PerspectiveHBound:G4}");
                if (worstS > PerspectiveSBound) Fail("perspective", $"s off by {worstS:G4} u > {PerspectiveSBound:G4}");
            }
            finally { view.Dispose(); }
        }

        // ---- flow --------------------------------------------------------------------------------------------------------

        // Six axis-aligned rays, each with the expected motion toward its deeper end: composite at time 0 and dt, the
        // along-segment shift of the intensity profile (cross-correlation) points toward greater depth on every ray.
        static void CompositeFlow()
        {
            var view = Unit256();
            try
            {
                var look = PlainLook();
                look.Contour.W = 0f;
                look.Ray.Base = Color.white; look.Ray.W = 3f; look.Ray.Sigma = .75f; look.Ray.G = 0f;
                look.Ray.Period = 24f; look.Ray.Duty = .5f; look.Ray.Speed = 1f;
                // (a, b, sA, sB, depthA, depthB); the deeper end is the one with the larger depth
                var rays = new (Vector2 a, Vector2 b, float sA, float sB, float dA, float dB)[]
                {
                    (new Vector2(128f, 128.5f), new Vector2(228f, 128.5f), 0f, 100f, .15f, .05f),   // s rises outward, deeper inward
                    (new Vector2(128f, 148.5f), new Vector2(28f, 148.5f), 0f, 100f, .15f, .05f),
                    (new Vector2(60.5f, 60f), new Vector2(60.5f, 160f), 0f, 100f, .15f, .05f),
                    (new Vector2(30f, 40.5f), new Vector2(130f, 40.5f), 0f, 100f, .05f, .15f),      // reversed: s rises toward the deeper end
                    (new Vector2(130f, 200.5f), new Vector2(230f, 200.5f), 100f, 0f, .05f, .15f),   // s falls toward the deeper end
                    (new Vector2(200.5f, 40f), new Vector2(200.5f, 140f), 0f, 100f, .05f, .15f),    // reversed, vertical
                };
                var segments = rays.Select(r => Segment(r.a, r.b, r.sA, r.sB, r.dA, r.dB, true)).ToArray();
                var shift = look.Ray.Speed * look.Ray.Period * .25f;     // quarter of a second: 6 px
                var f0 = Draw(view, segments, look, false, time: 0f);
                var f1 = Draw(view, segments, look, false, time: .25f);
                var worstError = 0f;
                var line = new List<string>();
                foreach (var r in rays)
                {
                    var delta = r.b - r.a;
                    var n = (int)delta.magnitude;
                    var step = delta.normalized;
                    float Intensity(Frame f, int i)
                    {
                        var p = r.a + step * (i + .5f);
                        var px = f.At(Mathf.Clamp((int)p.x, 0, 255), Mathf.Clamp((int)p.y, 0, 255));
                        return px.w * (px.x + px.y + px.z);
                    }
                    var best = 0; var bestScore = float.NegativeInfinity;
                    for (var lag = -12; lag <= 12; lag++)
                    {
                        var score = 0f;
                        for (var i = 14; i < n - 14; i++) score += Intensity(f0, i) * Intensity(f1, i + lag);
                        if (score > bestScore) { bestScore = score; best = lag; }
                    }
                    // along the ray's own direction a to b the pattern moves toward its deeper end
                    var expected = r.dB > r.dA ? shift : -shift;
                    var error = Mathf.Abs(best - expected);
                    worstError = Mathf.Max(worstError, error);
                    line.Add($"{best:+0;-0;0}/{expected:+0;-0;0}");
                }
                Info($"the composite moves the way raw dir says: lag/expected px per ray [{string.Join(" ", line)}], worst error {worstError:G3} px (a flipped sign reads {2 * shift:G3})");
                if (worstError > FlowLagBound) Fail("composite flow", $"worst lag error {worstError:G4} px > {FlowLagBound:G4}");
            }
            finally { view.Dispose(); }
        }

        // ---- guards ------------------------------------------------------------------------------------------------------

        // A full-screen sentinel written past Count[0] is absent from raw h.
        static void CountGuard()
        {
            var view = Unit256();
            try
            {
                var real = new[] { Contour(new Vector2(20f, 30f), new Vector2(60f, 30f)) };
                var withSentinel = real.Concat(new[] { Contour(new Vector2(0f, 128f), new Vector2(256f, 128f)) }).ToArray();
                var frame = Draw(view, withSentinel, PlainLook(), true, count: 1);
                var onSentinel = frame.At(128, 128).y;
                var near = frame.At(40, 30).y;
                Info($"count guard: h on the sentinel's line {onSentinel:G3} (no hit reads 1e9), h on the real segment {near:G3}; drawn {frame.Stats[3]}");
                if (onSentinel < 1e8f) Fail("count guard", $"the sentinel past Count[0] was drawn: h {onSentinel}");
                if (near > 1f) Fail("count guard", "the real segment is missing");
            }
            finally { view.Dispose(); }
        }

        // A pool below need truncates and leaves the words past it alone.
        static void PoolGuard()
        {
            var view = Unit256();
            try
            {
                var rng = new System.Random(7);
                var set = Enumerable.Range(0, 4000).Select(_ =>
                {
                    var a = new Vector2((float)rng.NextDouble() * 256f, (float)rng.NextDouble() * 256f);
                    return Contour(a, a + new Vector2((float)rng.NextDouble() - .5f, (float)rng.NextDouble() - .5f) * 20f);
                }).ToArray();
                var guardWords = new uint[IsolineRenderer.PoolGuardWords];
                const uint Sentinel = 0xABCD1234u;
                const int Pool = 100;
                var frame = Draw(view, set, PlainLook(), true, pool: Pool,
                    prepare: r => r.Pool.SetData(Enumerable.Repeat(Sentinel, Pool + guardWords.Length).ToArray()),
                    inspect: r =>
                    {
                        var all = new uint[Pool + guardWords.Length];
                        r.Pool.GetData(all);
                        Array.Copy(all, Pool, guardWords, 0, guardWords.Length);
                    });
                var touched = guardWords.Count(w => w != Sentinel);
                Info($"pool guard: pool {Pool}, requested {frame.Stats[0]}, written {frame.Stats[1]}, truncated {frame.Stats[2]}; guard words changed: {touched} of {guardWords.Length}");
                if (frame.Stats[2] == 0) Fail("pool guard", "nothing was truncated: the fixture is vacuous");
                if (frame.Stats[1] != Pool) Fail("pool guard", $"written {frame.Stats[1]}, expected the pool's {Pool}");
                if (frame.Stats[1] + frame.Stats[2] != frame.Stats[0]) Fail("pool guard", "written + truncated != requested");
                if (touched != 0) Fail("pool guard", "a scatter wrote past the pool");
            }
            finally { view.Dispose(); }
        }

        // ---- the real zone -----------------------------------------------------------------------------------------------

        static readonly Vector2 ZoneCentre = new Vector2(300f, -50f);
        const float ZoneHalf = 1600f;
        static readonly Vector2 Saddle = new Vector2(381f, -144f);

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

        static (Seg[] segments, uint[] counts) ReadExtraction(IsolineExtractor extractor)
        {
            var counts = new uint[2];
            extractor.Count.GetData(counts);
            var all = new Seg[extractor.Segments.count];
            extractor.Segments.GetData(all);
            return (all.Take((int)counts[0]).ToArray(), counts);
        }

        static float ContourRange(Zone zone, Orbit[] orbits) => Math.Max(1f, orbits.Max(o => -zone.GetHeight(new float2(o.Position.x, o.Position.y))));

        // Rays only, over the real zone's saddle: raw dir against the depth change along +s judged by Zone.GetHeight.
        static void FlowOnRealZone(Zone zone, Orbit[] orbits, GravityLowering.GravityTerms terms)
        {
            var renderer = new IsolineRenderer(ExtractShader, RenderShader, FixtureSegments, FixturePool);
            var view = Ortho(Saddle, 240f, 512, 512);
            var target = new RenderTexture(512, 512, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear) { enableRandomWrite = true, filterMode = FilterMode.Point };
            target.Create();
            var command = new CommandBuffer { name = "IsolineFlowProbe" };
            try
            {
                IsolineExtractSmoke.TopFrame(ZoneCentre, ZoneHalf, 256, 256, out var origin, out var perTexel);
                // the contour window is the zone's: from 0 to the deepest body's depth, as MapPresenter.Draw sets it
                var levels = new IsolineExtractor.IsolineLevels(0f, ContourRange(zone, orbits), SlopeEpsilon);
                renderer.Extractor.Extract(command, terms, origin, perTexel, new Vector2Int(256, 256), levels);
                renderer.Draw(command, renderer.Extractor.Segments, renderer.Extractor.Count, levels, view.ViewProjection, target, IsolineLook.Default, 0f, true, 1);
                Graphics.ExecuteCommandBuffer(command);
                var (segments, _) = ReadExtraction(renderer.Extractor);
                var frame = new Frame { W = 512, H = 512, Px = Read(target) };

                var rays = segments.Where(s => ((s.key >> 8) & 1u) != 0).ToArray();
                var bestH = new float[512 * 512];
                var bestI = new int[512 * 512];
                for (var i = 0; i < bestH.Length; i++) { bestH[i] = float.MaxValue; bestI[i] = -1; }
                for (var i = 0; i < rays.Length; i++)
                {
                    Project(view, rays[i].a, rays[i].b, out var pa, out var pb, out _, out _);
                    var lo = Vector2.Min(pa, pb) - Vector2.one * 2f;
                    var hi = Vector2.Max(pa, pb) + Vector2.one * 2f;
                    for (var y = Mathf.Max(0, (int)lo.y); y <= Mathf.Min(511, (int)hi.y); y++)
                    for (var x = Mathf.Max(0, (int)lo.x); x <= Mathf.Min(511, (int)hi.x); x++)
                    {
                        var h = DistanceToSegment(new Vector2(x + .5f, y + .5f), pa, pb);
                        if (h < bestH[y * 512 + x]) { bestH[y * 512 + x] = h; bestI[y * 512 + x] = i; }
                    }
                }
                float Depth(Vector2 p) => -zone.GetHeight(new float2(p.x, p.y));
                int judged = 0, wrong = 0, wrongMutant = 0;
                var covered = new HashSet<int>();
                var reversed = new HashSet<int>();
                for (var k = 0; k < bestH.Length; k++)
                {
                    var i = bestI[k];
                    if (i < 0 || bestH[k] > 1f) continue;
                    var s = rays[i];
                    if (((s.a + s.b) * .5f - Saddle).magnitude > 200f) continue;
                    var dChange = Depth(s.b) - Depth(s.a);
                    if (Mathf.Abs(dChange) < 1e-4f) continue;
                    var alongS = Sgn(s.sB - s.sA) * Sgn(dChange);                  // the depth change along +s
                    if (alongS == 0f) continue;
                    judged++;
                    covered.Add(i);
                    if (alongS > 0f) reversed.Add(i);                              // s rises with depth: the reversed rays
                    if (frame.Px[k].w * alongS <= 0f) wrong++;
                    if (Sgn(s.sA - s.sB) * alongS <= 0f) wrongMutant++;
                }
                var shipped = judged == 0 ? 1f : wrong / (float)judged;
                var mutant = judged == 0 ? 0f : wrongMutant / (float)judged;
                Info($"flow near the saddle: {judged} pixels over {covered.Count} rays, {reversed.Count} reversed-s rays covered; wrong-way share {shipped:P2} (mutant dir = sign(sA - sB) {mutant:P2}, ratio {mutant / Mathf.Max(shipped, 1e-9f):G3})");
                if (reversed.Count == 0) Fail("flow", "no reversed-s ray is covered: the fixture drifted off the saddle");
                if (judged < 200) Fail("flow", $"only {judged} pixels judged");
                if (shipped > WrongWayBound) Fail("flow", $"wrong-way share {shipped:P2} > {WrongWayBound:P0}");
            }
            finally
            {
                command.Release();
                target.Release();
                UnityEngine.Object.DestroyImmediate(target);
                renderer.Release();
                view.Dispose();
            }
        }

        // ---- stress, captures and cost ------------------------------------------------------------------------------------

        // 60 deep, close wells over 1920 x 1080 units at 1 u per sample, steep enough that the contour levels crowd below a pixel:
        // band terms (inner 15..40, outer 120..260) of strength 300..1200 and softening 6..20, summed.
        internal static GravityLowering.TermRecord[] StressWells(out float range)
        {
            var rng = new System.Random(11);
            var wells = Enumerable.Range(0, 60).Select(_ =>
            {
                var at = new Vector2((float)rng.NextDouble() * 1920f, (float)rng.NextDouble() * 1080f);
                var strength = 300f + (float)rng.NextDouble() * 900f;
                var softening = 6f + (float)rng.NextDouble() * 14f;
                var inner = 15f + (float)rng.NextDouble() * 25f;
                var outer = 120f + (float)rng.NextDouble() * 140f;
                return new GravityLowering.TermRecord { Position = at, Strength = strength, Softening = softening, Inner = inner, Outer = outer, Reference = 0f };
            }).ToArray();
            range = 900f;
            return wells;
        }

        static void StressAndPool()
        {
            var terms = IsolineExtractSmoke.WellsFrom(StressWells(out var range));
            var view = Ortho(new Vector2(960f, 540f), 540f, 1920, 1080);
            var renderer = new IsolineRenderer(ExtractShader, RenderShader, FixtureSegments, FixturePool);
            var target = new RenderTexture(1920, 1080, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { enableRandomWrite = true };
            target.Create();
            var command = new CommandBuffer { name = "IsolineStress" };
            try
            {
                var levels = new IsolineExtractor.IsolineLevels(0f, range, SlopeEpsilon);
                // texel (x, y) sits at world (x, y) + .5: origin (.5, .5), step 1
                renderer.Record(command, terms, new Vector2(.5f, .5f), Vector2.one, new Vector2Int(1920, 1080), levels, view.ViewProjection, target, IsolineLook.Default, 0f);
                Graphics.ExecuteCommandBuffer(command);
                var stats = new uint[6];
                renderer.Stats.GetData(stats);
                var (_, counts) = ReadExtraction(renderer.Extractor);
                Info($"stress 1920 x 1080: Stats [{string.Join(", ", stats)}], extraction Count [{counts[0]}, {counts[1]}] (capacity {FixtureSegments}), pool use {stats[1]} of {FixturePool} ({stats[1] / (double)FixturePool:P1})");
                if (stats[2] != 0) Fail("pool guard", $"the shipped pool truncated {stats[2]} entries at the stress field");
                if (stats[4] != counts[0] || stats[5] != counts[1]) Fail("pool guard", $"Stats[4..5] {stats[4]},{stats[5]} differ from the extractor's {counts[0]},{counts[1]}");
                if (counts[1] > FixtureSegments) Fail("pool guard", $"the stress field requests {counts[1]} segments > capacity {FixtureSegments}");
                Save("stress.png", target, 1920, 1080);
            }
            finally
            {
                command.Release();
                target.Release();
                UnityEngine.Object.DestroyImmediate(target);
                renderer.Release();
                terms.Buffer.Release();
                view.Dispose();
            }
        }

        // The target as an sRGB PNG over black (straight alpha, linear colour).
        static void Save(string name, RenderTexture target, int w, int h) => SaveFrame(name, new Frame { W = w, H = h, Px = Read(target) });

        static void SaveFrame(string name, Frame frame)
        {
            var w = frame.W;
            var h = frame.H;
            var pixels = frame.Px;
            var png = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            var colours = new Color32[w * h];
            for (var i = 0; i < colours.Length; i++)
            {
                var p = pixels[i];
                float E(float v) => Mathf.LinearToGammaSpace(Mathf.Clamp01(v * p.w));
                colours[i] = new Color(E(p.x), E(p.y), E(p.z), 1f);
            }
            png.SetPixels32(colours);
            png.Apply();
            var path = Path.Combine(_out, name);
            File.WriteAllBytes(path, png.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(png);
            _wrote += path + "\n";
            Info($"wrote {path}");
        }

        static RenderTexture HalfTarget(int w, int h)
        {
            var t = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { enableRandomWrite = true };
            t.Create();
            return t;
        }

        // The pose cameras are ARPG.unity's own (cut isoline-wiring): the map screen's MapOverlayCamera and the minimap camera whose
        // target is Minimap. A pose is a position over a world point, a half height and an aspect; everything else is the scene's.
        static Camera MapPoseCamera() => UnityEngine.Object.FindFirstObjectByType<MapRenderer>(FindObjectsInactive.Include)?.MapOverlayCamera
            ?? throw new InvalidOperationException("No MapRenderer.MapOverlayCamera in ARPG.unity.");

        static Camera MinimapPoseCamera() => UnityEngine.Object.FindFirstObjectByType<ZoneRenderer>(FindObjectsInactive.Include)?.MinimapCameras
            .FirstOrDefault(c => c.targetTexture != null && c.targetTexture.name == "Minimap")
            ?? throw new InvalidOperationException("No minimap camera targeting Minimap in ARPG.unity.");

        static Camera Pose(Camera camera, Vector2 centre, float halfHeight, float aspect)
        {
            camera.transform.position = new Vector3(centre.x, camera.transform.position.y, centre.y);
            camera.orthographicSize = halfHeight;
            camera.aspect = aspect;
            return camera;
        }

        static Matrix4x4 ViewProjection(Camera camera) => GL.GetGPUProjectionMatrix(camera.projectionMatrix, true) * camera.worldToCameraMatrix;

        // One view's frame as IsolineView draws it: the pose camera's grid at the view's CellPixels and its view-projection.
        sealed class ViewFrame
        {
            public Vector2 Origin, PerTexel;
            public Vector2Int Size;
            public Matrix4x4 ViewProjection;
        }

        static ViewFrame FrameOf(Camera camera, Vector2Int target, int cellPixels)
        {
            IsolineView.Grid(camera, target, cellPixels, out var origin, out var perTexel, out var size);
            return new ViewFrame { Origin = origin, PerTexel = perTexel, Size = size, ViewProjection = ViewProjection(camera) };
        }

        static void RecordFrame(IsolineRenderer renderer, in GravityLowering.GravityTerms terms, ViewFrame frame, IsolineExtractor.IsolineLevels levels,
            RenderTexture target, IsolineLook look, float time = 0f)
        {
            var command = new CommandBuffer { name = "IsolineFrame" };
            renderer.Record(command, terms, frame.Origin, frame.PerTexel, frame.Size, levels, frame.ViewProjection, target, look, time);
            Graphics.ExecuteCommandBuffer(command);
            command.Release();
        }

        // Stats of a view's frame at a pose on a renderer of the given capacities. Requested counts (Stats[5] segments, Stats[0] tile
        // entries) keep counting past a capacity, so any capacity reads them.
        static uint[] PoseStats(Camera camera, Vector2Int target, GameSettings.IsolineViewSettings view, in GravityLowering.GravityTerms terms,
            IsolineExtractor.IsolineLevels levels, int segmentCapacity, int poolCapacity)
        {
            var renderer = new IsolineRenderer(ExtractShader, RenderShader, segmentCapacity, poolCapacity);
            var picture = HalfTarget(target.x, target.y);
            try
            {
                RecordFrame(renderer, terms, FrameOf(camera, target, view.CellPixels), levels, picture, view.Look);
                var stats = new uint[6];
                renderer.Stats.GetData(stats);
                return stats;
            }
            finally
            {
                renderer.Release();
                picture.Release();
                UnityEngine.Object.DestroyImmediate(picture);
            }
        }

        // Per view at its largest pose (map 3840 x 2160, minimap 256 x 256) on the real zone: the requested segments and tile entries
        // fit within half of the capacities Settings.asset ships, so a pan or a zoom never reaches them. Logs the readings the
        // capacities were sized from (the next power of two at or above twice each).
        static void ShippedCapacitiesHold(GameSettings settings, GravityLowering.GravityTerms terms, IsolineExtractor.IsolineLevels levels)
        {
            var map = settings.MapIsolines;
            var mini = settings.MinimapIsolines;
            var mapStats = PoseStats(Pose(MapPoseCamera(), ZoneCentre, 1100f, 16f / 9f), new Vector2Int(3840, 2160), map, terms, levels, map.SegmentCapacity, map.PoolCapacity);
            var miniStats = PoseStats(Pose(MinimapPoseCamera(), ZoneCentre, 1000f, 1f), new Vector2Int(256, 256), mini, terms, levels, mini.SegmentCapacity, mini.PoolCapacity);
            static long Pow2(uint v) { long p = 1; while (p < 2L * v) p <<= 1; return p; }
            Info($"shipped capacities: map 3840 x 2160 requested segments {mapStats[5]} (capacity {map.SegmentCapacity}, sizing rule gives {Pow2(mapStats[5])}), tile entries {mapStats[0]} (pool {map.PoolCapacity}, rule {Pow2(mapStats[0])}); " +
                 $"minimap 256 x 256 requested segments {miniStats[5]} (capacity {mini.SegmentCapacity}, rule {Pow2(miniStats[5])}), tile entries {miniStats[0]} (pool {mini.PoolCapacity}, rule {Pow2(miniStats[0])})");
            void Hold(string view, uint[] stats, GameSettings.IsolineViewSettings v)
            {
                if (stats[5] > v.SegmentCapacity / 2) Fail("shipped capacities hold", $"{view}: {stats[5]} requested segments exceed half the segment capacity {v.SegmentCapacity}");
                if (stats[0] > v.PoolCapacity / 2) Fail("shipped capacities hold", $"{view}: {stats[0]} tile entries exceed half the pool {v.PoolCapacity}");
                var message = IsolineView.OverflowMessage(stats, v.SegmentCapacity, v.PoolCapacity);
                if (message != null) Fail("overflow message", $"{view}: a shipped reading overflowed: {message}");
            }
            Hold("map", mapStats, map);
            Hold("minimap", miniStats, mini);
        }

        // OverflowMessage over the real zone, once with a renderer of segment capacity 100 (pool ample, so only the extraction overflows) and
        // once with a pool of 100 (segments ample): each names requested, written, truncated and both capacities. A message that
        // compared written to the segment capacity (written never passes it) would read null for the first.
        static void OverflowMessageNamesTheNumbers(GameSettings settings, GravityLowering.GravityTerms terms, IsolineExtractor.IsolineLevels levels)
        {
            var camera = Pose(MinimapPoseCamera(), ZoneCentre, 1000f, 1f);
            var target = new Vector2Int(256, 256);
            var view = settings.MinimapIsolines;
            var segments = PoseStats(camera, target, view, terms, levels, 100, 1 << 20);
            var segmentMessage = IsolineView.OverflowMessage(segments, 100, 1 << 20);
            Info($"overflow message at segment capacity 100: Stats [{string.Join(", ", segments)}]: {segmentMessage ?? "(null)"}");
            if (segments[2] != 0 || segments[4] != 100) Fail("overflow message", $"the segment fixture is vacuous: truncated {segments[2]}, written {segments[4]}");
            if (segmentMessage == null) Fail("overflow message", "a renderer of segment capacity 100 over the real zone read as no overflow");
            else foreach (var number in new uint[] { segments[5], segments[4], 100 })
                if (!segmentMessage.Contains(number.ToString())) Fail("overflow message", $"the segment message does not name {number}: {segmentMessage}");
            var pool = PoseStats(camera, target, view, terms, levels, 1 << 18, 100);
            var poolMessage = IsolineView.OverflowMessage(pool, 1 << 18, 100);
            Info($"overflow message at pool 100: Stats [{string.Join(", ", pool)}]: {poolMessage ?? "(null)"}");
            if (pool[2] == 0) Fail("overflow message", "the pool fixture is vacuous: nothing was truncated");
            if (poolMessage == null) Fail("overflow message", "a pool of 100 over the real zone read as no overflow");
            else foreach (var number in new uint[] { pool[0], pool[1], pool[2], 100 })
                if (!poolMessage.Contains(number.ToString())) Fail("overflow message", $"the pool message does not name {number}: {poolMessage}");
        }

        // A pan moves no contour: over many poses of each pose camera, the grid at a pose and at the pose moved by (0.37, 0.61) of a
        // step give vertices that lie on the same contours. Bit-equality cannot hold (origin + n x step rounds differently per n), so
        // the pin is geometric: the worst distance, in steps, of a moved grid's interior vertex from the first grid's polyline of the
        // same key. The mutant takes its origin from the camera frame's first pixel centre without the snap and reads far more.
        static double PanDeviation(Camera camera, Vector2Int target, int cellPixels, GravityLowering.GravityTerms terms, IsolineExtractor.IsolineLevels levels,
            int poses, bool snap, int seed, out int usable)
        {
            var extractor = new IsolineExtractor(ExtractShader, FixtureSegments);
            var rng = new System.Random(seed);
            var aspect = target.x / (float)target.y;
            var halfHeight = camera.orthographicSize;
            usable = 0;
            double worst = 0;
            try
            {
                (Seg[] segments, Vector2 origin, Vector2 perTexel, Vector2Int size) Frame(Vector2 centre)
                {
                    Pose(camera, centre, halfHeight, aspect);
                    IsolineView.Grid(camera, target, cellPixels, out var o, out var p, out var n);
                    if (!snap)
                    {
                        var first = camera.ViewportToWorldPoint(new Vector3(.5f / target.x, .5f / target.y, 100f));
                        o = new Vector2(first.x, first.z);
                    }
                    var command = new CommandBuffer { name = "IsolinePan" };
                    extractor.Extract(command, terms, o, p, n, levels);
                    Graphics.ExecuteCommandBuffer(command);
                    command.Release();
                    return (ReadExtraction(extractor).segments, o, p, n);
                }
                for (var i = 0; i < poses; i++)
                {
                    var at = ZoneCentre + new Vector2((float)(rng.NextDouble() * 2 - 1) * 1500f, (float)(rng.NextDouble() * 2 - 1) * 1500f);
                    var a = Frame(at);
                    var b = Frame(at + new Vector2(.37f * Mathf.Abs(a.perTexel.x), .61f * Mathf.Abs(a.perTexel.y)));
                    var step = Mathf.Abs(a.perTexel.x);
                    Vector2 End(Vector2 o, Vector2 p, Vector2Int n) => o + new Vector2((n.x - 1) * p.x, (n.y - 1) * p.y);
                    var lo = Vector2.Max(Vector2.Min(a.origin, End(a.origin, a.perTexel, a.size)), Vector2.Min(b.origin, End(b.origin, b.perTexel, b.size))) + Vector2.one * (2 * step);
                    var hi = Vector2.Min(Vector2.Max(a.origin, End(a.origin, a.perTexel, a.size)), Vector2.Max(b.origin, End(b.origin, b.perTexel, b.size))) - Vector2.one * (2 * step);
                    bool In(Vector2 q) => q.x >= lo.x && q.x <= hi.x && q.y >= lo.y && q.y <= hi.y;
                    var byKey = a.segments.Where(s => In(s.a) || In(s.b)).GroupBy(s => s.key).ToDictionary(g => g.Key, g => g.ToArray());
                    var vertices = b.segments.Where(s => In(s.a) && In(s.b)).Where((_, k) => k % 6 == 0).ToArray();
                    if (vertices.Length < 30) continue;
                    usable++;
                    foreach (var s in vertices)
                    {
                        if (!byKey.TryGetValue(s.key, out var list)) { worst = Math.Max(worst, 1e3); continue; }
                        var best = float.MaxValue;
                        foreach (var t in list) best = Mathf.Min(best, DistanceToSegment(s.a, t.a, t.b));
                        worst = Math.Max(worst, best / step);
                    }
                }
            }
            finally { extractor.Release(); }
            return worst;
        }

        static void GridIsWorldAnchored(GameSettings settings, GravityLowering.GravityTerms terms, IsolineExtractor.IsolineLevels levels)
        {
            foreach (var (name, camera, target, view, poses) in new[]
            {
                ("map", MapPoseCamera(), new Vector2Int(1920, 1080), settings.MapIsolines, 31),
                ("minimap", MinimapPoseCamera(), new Vector2Int(256, 256), settings.MinimapIsolines, 20),
            })
            {
                var half = name == "map" ? 1100f : 1000f;
                Pose(camera, ZoneCentre, half, target.x / (float)target.y);
                var shipped = PanDeviation(camera, target, view.CellPixels, terms, levels, poses, true, 5, out var usable);
                var mutant = PanDeviation(camera, target, view.CellPixels, terms, levels, poses, false, 5, out _);
                Info($"grid anchor {name}: {usable} usable poses of {poses}; worst vertex deviation of a 0.37-step pan {shipped:G3} step (bound {AnchorBound}); no-snap mutant {mutant:G3}");
                if (usable < poses / 2) Fail("grid is world-anchored", $"{name}: only {usable} of {poses} poses hold enough segments: the fixture is vacuous");
                if (shipped > AnchorBound) Fail("grid is world-anchored", $"{name}: a pan moved a vertex {shipped:G3} step off its contour (> {AnchorBound})");
                if (mutant <= AnchorBound) Fail("grid is world-anchored", $"{name}: the no-snap mutant reads {mutant:G3}, inside the bound: the fixture does not separate it");
            }
        }

        static void CapturesAndCost(Zone zone, Orbit[] orbits, GravityLowering.GravityTerms terms, GameSettings settings)
        {
            var range = ContourRange(zone, orbits);
            var levels = new IsolineExtractor.IsolineLevels(0f, range, SlopeEpsilon);
            var map = settings.MapIsolines;
            var mini = settings.MinimapIsolines;

            // minimap: the ARPG scene's own minimap pose over the fixture zone, a 256 x 256 target at the shipped settings
            var miniFrame = FrameOf(Pose(MinimapPoseCamera(), ZoneCentre, 1000f, 1f), new Vector2Int(256, 256), mini.CellPixels);
            var miniRenderer = new IsolineRenderer(ExtractShader, RenderShader, mini.SegmentCapacity, mini.PoolCapacity);
            var miniTarget = HalfTarget(256, 256);
            RecordFrame(miniRenderer, terms, miniFrame, levels, miniTarget, mini.Look);
            Save("minimap-after.png", miniTarget, 256, 256);

            // map screen: a 1920 x 1080 target at the shipped settings, 2200 u over the height
            var mapFrame = FrameOf(Pose(MapPoseCamera(), ZoneCentre, 1100f, 1920f / 1080f), new Vector2Int(1920, 1080), map.CellPixels);
            var mapRenderer = new IsolineRenderer(ExtractShader, RenderShader, map.SegmentCapacity, map.PoolCapacity);
            var mapTarget = HalfTarget(1920, 1080);
            RecordFrame(mapRenderer, terms, mapFrame, levels, mapTarget, map.Look);
            Save("map-after.png", mapTarget, 1920, 1080);
            var (_, mapCounts) = ReadExtraction(mapRenderer.Extractor);
            var mapStats = new uint[6];
            mapRenderer.Stats.GetData(mapStats);
            Info($"map 1920 x 1080 real zone: Stats [{string.Join(", ", mapStats)}], extraction Count [{mapCounts[0]}, {mapCounts[1]}] (capacity {map.SegmentCapacity}); pool use {mapStats[1]} of {map.PoolCapacity}");
            if (mapStats[2] != 0 || mapCounts[1] > map.SegmentCapacity) Fail("pool guard", $"map: truncated {mapStats[2]}, requested {mapCounts[1]}");
            if (mapStats[4] != mapCounts[0] || mapStats[5] != mapCounts[1]) Fail("pool guard", "map: Stats[4..5] differ from the extractor's Count");

            // tactical: the follow lens at pitch 55 over the zone, from a 1024 x 1024 field of it (a fixture renderer: not a shipped view yet)
            var fixture = new IsolineRenderer(ExtractShader, RenderShader, FixtureSegments, FixturePool);
            var tacticalCamera = Ortho(ZoneCentre, ZoneHalf, 1024, 1024);
            var tacticalField = RenderField(tacticalCamera.Camera, 1024, 1024, out var tOrigin, out var tPerTexel);
            var tacticalView = Tactical(new Vector2(380f, -100f), 900f, 55f, 20f, 1280, 720);
            var tacticalTarget = HalfTarget(1280, 720);
            RecordAndSave(fixture, terms, tOrigin, tPerTexel, new Vector2Int(1024, 1024), levels, tacticalView.ViewProjection, tacticalTarget, IsolineLook.Default, "tactical.png");

            // flowing rays: six phases of one dash period around the saddle, from a 512 x 512 field
            var flowView = Ortho(Saddle, 300f, 512, 512);
            var flowField = RenderField(flowView.Camera, 512, 512, out var fOrigin, out var fPerTexel);
            var flowLook = mini.Look;
            flowLook.Ray.Period = 60f;
            flowLook.Ray.Speed = 1f;
            var flowTarget = HalfTarget(512, 512);
            for (var phase = 0; phase < 6; phase++)
                RecordAndSave(fixture, terms, fOrigin, fPerTexel, new Vector2Int(512, 512), levels, flowView.ViewProjection, flowTarget, flowLook, $"flow-{phase}.png", phase / 6f);

            Info("old path at 08b1a13cd (F:\\aeth-wt\\isoline-chain-g.IsolineRenderSmoke.log, GTX 1070 D3D11): map camera field 1.188 + blit 0.378 = 1.566 ms; minimap 0.383 + 0.079 = 0.462 ms; new path at that commit: map Extract 1.234 + renderer 1.055 = 2.289 ms, minimap 0.167 + 0.162 = 0.329 ms");
            // The first Cost of a session is cold (the GPU clock ramps: 0.4 to 0.8 ms on the minimap), so each view is warmed by one
            // logged Cost and gated on the median of CostRepeats further ones; the distribution is reported. The minimap's claimed
            // regression is double the sampling density (CellPixels 1), timed the same way in the same process: the gate is the ratio.
            Cost("256 x 256 (minimap, warm-up)", miniRenderer, terms, miniFrame, levels, miniTarget, mini.Look);
            var denseFrame = FrameOf(MinimapPoseCamera(), new Vector2Int(256, 256), 1);
            var denseRenderer = new IsolineRenderer(ExtractShader, RenderShader, mini.SegmentCapacity, mini.PoolCapacity);
            var denseTarget = HalfTarget(256, 256);
            var miniRatio = PairedRatio("minimap 256 x 256 over the same view at CellPixels 1", miniRenderer, miniFrame, mini.Look, miniTarget, denseRenderer, denseFrame, denseTarget, terms, levels);
            Cost("1920 x 1080 (map, warm-up)", mapRenderer, terms, mapFrame, levels, mapTarget, map.Look);
            var mapCost = CostRepeats("map 1920 x 1080", mapRenderer, terms, mapFrame, levels, mapTarget, map.Look);
            if (mapCost > MapCostBound) Fail("cost gate", $"map Extract plus Draw {mapCost:F3} ms > {MapCostBound} ms");
            if (miniRatio > MinimapCostRatioBound) Fail("cost gate", $"minimap Extract plus Draw is {miniRatio:F3} of the same view at CellPixels 1, over {MinimapCostRatioBound}");
            denseRenderer.Release();
            denseTarget.Release();
            UnityEngine.Object.DestroyImmediate(denseTarget);
            var stressTerms = IsolineExtractSmoke.WellsFrom(StressWells(out var stressRange));
            var stressView = Ortho(new Vector2(960f, 540f), 540f, 1920, 1080);
            var stressFrame = new ViewFrame { Origin = new Vector2(.5f, .5f), PerTexel = Vector2.one, Size = new Vector2Int(1920, 1080), ViewProjection = stressView.ViewProjection };
            Cost("1920 x 1080 (stress, reported not gated)", fixture, stressTerms, stressFrame, new IsolineExtractor.IsolineLevels(0f, stressRange, SlopeEpsilon), mapTarget, IsolineLook.Default);
            stressTerms.Buffer.Release();
            Info("captures:\n" + _wrote);

            foreach (var r in new[] { miniRenderer, mapRenderer, fixture }) r.Release();
            foreach (var t in new[] { miniTarget, mapTarget, tacticalTarget, flowTarget, tacticalField, flowField })
            {
                t.Release();
                UnityEngine.Object.DestroyImmediate(t);
            }
            tacticalCamera.Dispose(); tacticalView.Dispose(); flowView.Dispose(); stressView.Dispose();
        }

        static void RecordAndSave(IsolineRenderer renderer, in GravityLowering.GravityTerms terms, Vector2 origin, Vector2 perTexel, Vector2Int size,
            IsolineExtractor.IsolineLevels levels, Matrix4x4 viewProjection, RenderTexture target, IsolineLook look, string name, float time = 0f)
        {
            var command = new CommandBuffer { name = "IsolineCapture" };
            renderer.Record(command, terms, origin, perTexel, size, levels, viewProjection, target, look, time);
            Graphics.ExecuteCommandBuffer(command);
            command.Release();
            Save(name, target, target.width, target.height);
        }

        // GPU time per kernel, Extract and Extract plus Draw at a view's shipped settings. The recorder reads 0 in batchmode (no frame
        // loop), so each pass is timed to a fence (a Stats readback) on the wall clock: the kernels are recorded as prefixes (0..6 of
        // Args Clear Bin Scan Scatter Shade), each prefix repeated Reps times in one command buffer, and a kernel's cost is the paired
        // difference of two neighbouring prefixes in the same iteration. Median of 31 interleaved iterations, ms per pass. Returns the
        // Extract median plus the renderer total, the definition of the 08b1a13cd readings the gate is set from (each one fenced);
        // the same two recorded in one pass (renderer.Record, one fence) are reported beside it.
        const int CostRepeats_ = 7;

        // Extract plus Draw of view A over view B, paired and interleaved in one loop so the GPU's clock and load are the same for both:
        // per iteration one run of 8 passes of each (A then B, B then A on odd iterations), the ratio of the pair, the median of 31 pair
        // ratios after 5 discarded. Reports both medians and the ratio's spread.
        static double PairedRatio(string label, IsolineRenderer a, ViewFrame frameA, IsolineLook lookA, RenderTexture targetA, IsolineRenderer b, ViewFrame frameB,
            RenderTexture targetB, GravityLowering.GravityTerms terms, IsolineExtractor.IsolineLevels levels)
        {
            const int Reps = 8, Iterations = 31, Discard = 5;
            var scratch = new uint[6];
            double Time(IsolineRenderer renderer, ViewFrame frame, RenderTexture target)
            {
                var command = new CommandBuffer { name = "IsolinePaired" };
                for (var i = 0; i < Reps; i++) renderer.Record(command, terms, frame.Origin, frame.PerTexel, frame.Size, levels, frame.ViewProjection, target, lookA, 0f);
                var clock = Stopwatch.StartNew();
                Graphics.ExecuteCommandBuffer(command);
                renderer.Stats.GetData(scratch);
                clock.Stop();
                command.Release();
                return clock.Elapsed.TotalMilliseconds / Reps;
            }
            var ratios = new List<double>();
            var timesA = new List<double>();
            var timesB = new List<double>();
            for (var i = -Discard; i < Iterations; i++)
            {
                double ta, tb;
                if (i % 2 == 0) { ta = Time(a, frameA, targetA); tb = Time(b, frameB, targetB); }
                else { tb = Time(b, frameB, targetB); ta = Time(a, frameA, targetA); }
                if (i < 0) continue;
                ratios.Add(ta / tb); timesA.Add(ta); timesB.Add(tb);
            }
            var median = Median(ratios);
            Info($"cost gate {label}: paired interleaved ratio median {median:F3} (min {ratios.Min():F3}, max {ratios.Max():F3}) of {Iterations} pairs x {Reps} reps; A median {Median(timesA):F3} ms, B median {Median(timesB):F3} ms");
            return median;
        }

        // Median of CostRepeats_ further Cost runs (each its own median of 31), after a warm-up the caller ran; reports the spread.
        static double CostRepeats(string label, IsolineRenderer renderer, GravityLowering.GravityTerms terms, ViewFrame frame, IsolineExtractor.IsolineLevels levels,
            RenderTexture target, IsolineLook look)
        {
            var readings = new List<double>();
            for (var i = 0; i < CostRepeats_; i++) readings.Add(Cost(null, renderer, terms, frame, levels, target, look));
            var text = string.Join(" ", readings.Select(v => v.ToString("F3")));
            var median = Median(readings);
            Info($"cost gate {label}: Extract plus Draw median of {CostRepeats_} runs {median:F3} ms (min {readings.Min():F3}, max {readings.Max():F3}); runs {text}");
            return median;
        }

        static double Cost(string label, IsolineRenderer renderer, GravityLowering.GravityTerms terms, ViewFrame frame, IsolineExtractor.IsolineLevels levels,
            RenderTexture target, IsolineLook look)
        {
            const int Reps = 8, Iterations = 31;
            var recorder = Recorder.Get("IsolineRender");
            recorder.enabled = true;
            var scratch = new uint[6];
            // fill the buffers once so the kernel prefixes have segments
            var fill = new CommandBuffer();
            renderer.Extractor.Extract(fill, terms, frame.Origin, frame.PerTexel, frame.Size, levels);
            Graphics.ExecuteCommandBuffer(fill);
            fill.Release();

            double Time(Action<CommandBuffer> record, Action fence)
            {
                var command = new CommandBuffer { name = "IsolineRender" };
                for (var i = 0; i < Reps; i++) record(command);
                var clock = Stopwatch.StartNew();
                Graphics.ExecuteCommandBuffer(command);
                fence();
                clock.Stop();
                command.Release();
                return clock.Elapsed.TotalMilliseconds / Reps;
            }
            void StatsFence() => renderer.Stats.GetData(scratch);
            var prefixes = Enumerable.Range(0, 7).Select(_ => new List<double>()).ToArray();
            var extract = new List<double>();
            var full = new List<double>();
            var sampleAlone = new List<double>();
            for (var iteration = -2; iteration < Iterations; iteration++)
            {
                for (var k = 0; k <= 6; k++)
                {
                    var stop = k;
                    var t = Time(c => renderer.Draw(c, renderer.Extractor.Segments, renderer.Extractor.Count, levels, frame.ViewProjection, target, look, 0f, false, 0, stop), StatsFence);
                    if (iteration >= 0) prefixes[k].Add(t);
                }
                // Sample alone first: it clears Count, so the full Extract after it leaves the segments the next prefixes draw
                var sa = Time(c => renderer.Extractor.Extract(c, terms, frame.Origin, frame.PerTexel, frame.Size, levels, IsolineExtractor.Stage.Sample), () => renderer.Extractor.Count.GetData(new uint[2]));
                var e = Time(c => renderer.Extractor.Extract(c, terms, frame.Origin, frame.PerTexel, frame.Size, levels), () => renderer.Extractor.Count.GetData(new uint[2]));
                var f = Time(c => renderer.Record(c, terms, frame.Origin, frame.PerTexel, frame.Size, levels, frame.ViewProjection, target, look, 0f), StatsFence);
                if (iteration >= 0) { extract.Add(e); full.Add(f); sampleAlone.Add(sa); }
            }
            var names = new[] { "Args", "Clear", "Bin", "Scan", "Scatter", "Shade" };
            var parts = new List<string>();
            double sum = 0;
            for (var k = 1; k <= 6; k++)
            {
                var deltas = prefixes[k].Select((v, i) => v - prefixes[k - 1][i]).ToList();
                var m = Median(deltas);
                sum += m;
                parts.Add($"{names[k - 1]} {m:F3}");
            }
            var total = Median(prefixes[6].Select((v, i) => v - prefixes[0][i]).ToList());
            var recordMs = Median(full);
            var extractMs = Median(extract);
            if (label != null) Info($"cost {label}: ms per pass, median of {Iterations} interleaved iterations x {Reps} reps, wall clock to a fence, kernel = paired difference of prefixes: {string.Join(", ", parts)}; renderer total {total:F3} (kernel sum {sum:F3}); Extract {Median(extract):F3} (Sample alone {Median(sampleAlone):F3}); Extract plus Draw {extractMs + total:F3} (sum of the two medians, the definition of the 08b1a13cd readings), recorded in one pass {recordMs:F3}; fence alone {Median(prefixes[0]):F3}; recorder {(recorder.isValid ? recorder.gpuElapsedNanoseconds / 1e6 + " ms" : "unmeasured (no frame loop)")}");
            recorder.enabled = false;
            return extractMs + total;
        }
    }
}
