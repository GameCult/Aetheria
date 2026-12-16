using System;
using System.IO;
using GameCult.Caching;
using UnityEditor;
using UnityEngine;

namespace Aetheria.EditorTools
{
    /// <summary>
    /// Batchmode check for flow-shader-parity (campaign aetheria-fauna, cut fauna-flow-field): the HLSL globalFlow and
    /// slopeFlow of Assets/Shaders/Volumetric.cginc give the values of FlowField (ServerShared) for the same position,
    /// scroll, settings and gradient. It drives the real lowering: a Zone is stepped, VolumeSampling.LowerFlow sets the
    /// shader globals from the zone's Settings.Flow and FlowScroll, FlowParity.compute reads those globals, and the
    /// results are compared with FlowField. It also checks that Settings.asset carries the authored flow under
    /// PlanetSettings and that the shader got the zone's scroll (speed times zone time).
    ///
    /// Dispatches a compute kernel, so it needs a graphics device: run WITHOUT -nographics (as ShieldPanelCut3Verify).
    ///   Unity -batchmode -projectPath &lt;repo&gt; -executeMethod Aetheria.EditorTools.FlowFieldParityVerify.Run -logFile &lt;path&gt;
    /// Do not pass -quit: Run exits the Editor itself, 0 on success and 1 on any failure.
    /// </summary>
    public static class FlowFieldParityVerify
    {
        const string Tag = "[FlowFieldParityVerify]";
        // Measured disagreement between the HLSL and the C# on this tree (float32 on both sides, positions to 10000,
        // scrolls to 100, through the keyword-gated flow()): max 2.9e-5 of amplitude (the "max error" line this run
        // prints). The tolerance is 5x that noise, so constant errors of 0.05% (y factor .501, swirl or amplitude
        // x1.0005: 4e-4 to 8e-4) fail; a 0.01% error is at the noise floor and unresolvable.
        const float RelativeTolerance = 1.5e-4f;
        // Central-difference discretization of the rendered RFloat _NebulaSurfaceHeight over 2 texels (~1.95 u) at
        // >= 50 u from well centres is < 1e-3 of slope amplitude; 5e-3 catches any sign, axis, swirl or slide error.
        const float RenderedSlopeTolerance = 5e-3f;
        static float _maxError;
        static float _maxRenderedError;
        static bool _ok = true;

        static void OnLog(string message, string stack, LogType type)
        {
            if ((type == LogType.Error || type == LogType.Exception || type == LogType.Assert) && !message.StartsWith(Tag))
                Fail("logged-error", message.Split('\n')[0]);
        }

        static void Fail(string check, string detail)
        {
            Debug.LogError($"{Tag} FAIL {check}: {detail}");
            _ok = false;
        }

        public static void Run()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                Debug.LogError($"{Tag} FAIL: no graphics device in this session; rerun batchmode without -nographics.");
                EditorApplication.Exit(1);
                return;
            }

            // The flow's error lines (a shader keyword that does not exist, a missing property) fail the check.
            Application.logMessageReceived += OnLog;
            var work = Path.Combine(Path.GetTempPath(), "flow-parity-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var settings = AssetDatabase.LoadAssetAtPath<GameSettings>("Assets/Resources/Settings.asset")
                    ?? throw new InvalidOperationException("No Settings.asset.");
                var compute = AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/Compute/FlowParity.compute")
                    ?? throw new InvalidOperationException("No FlowParity.compute.");
                var gravityMaterial = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Brushes/Gravity Field.mat")
                    ?? throw new InvalidOperationException("No Gravity Field.mat.");

                CheckAuthoredFlow(settings.PlanetSettings.Flow);

                // The authored flow (global term only: its slope amplitudes are authored zero), then wide, swirl-only,
                // and slide-only flows through both analytic slopeFlow(grad) and rendered GravityField -> gravGradient.
                var authored = settings.PlanetSettings.Flow;
                CheckParity("authored", settings, work, compute, gravityMaterial, authored, new[] { 0.0, 3.1, 40.0, 100.0 });
                var wide = new FlowSettings
                {
                    GlobalScale = authored.GlobalScale, GlobalAmplitude = authored.GlobalAmplitude, Period = authored.Period,
                    GlobalScrollSpeed = 1f, SlopeAmplitude = 3f, SwirlAmplitude = 5f
                };
                CheckParity("wide", settings, work, compute, gravityMaterial, wide, new[] { 0.0, 1.0, 17.0, 60.0, 100.0 });
                var swirlOnly = new FlowSettings
                {
                    GlobalScale = authored.GlobalScale, GlobalAmplitude = 0f, Period = authored.Period,
                    GlobalScrollSpeed = 1f, SlopeAmplitude = 0f, SwirlAmplitude = 5f
                };
                CheckParity("swirl-only", settings, work, compute, gravityMaterial, swirlOnly, new[] { 0.0, 17.0 });
                var slideOnly = new FlowSettings
                {
                    GlobalScale = authored.GlobalScale, GlobalAmplitude = 0f, Period = authored.Period,
                    GlobalScrollSpeed = 1f, SlopeAmplitude = 3f, SwirlAmplitude = 0f
                };
                CheckParity("slide-only", settings, work, compute, gravityMaterial, slideOnly, new[] { 0.0, 17.0 });
                CheckNoiseParity(compute);

                Debug.Log($"{Tag} max error {_maxError:G4} of amplitude (tolerance {RelativeTolerance:G4}); max rendered error {_maxRenderedError:G4} (tolerance {RenderedSlopeTolerance:G4})");
                Debug.Log(_ok ? $"{Tag} PASS" : $"{Tag} FAIL: see errors above");
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL exception: {e}");
                _ok = false;
            }
            finally
            {
                Application.logMessageReceived -= OnLog;
                try { Directory.Delete(work, true); } catch { }
            }
            EditorApplication.Exit(_ok ? 0 : 1);
        }

        // Settings.asset carries the authored flow under PlanetSettings (it moved from DefaultEnvironment unchanged).
        static void CheckAuthoredFlow(FlowSettings flow)
        {
            if (flow == null) { Fail("authored-flow", "PlanetSettings.Flow is null"); return; }
            if (flow.GlobalScale != 512f || flow.GlobalAmplitude != 15f || flow.GlobalScrollSpeed != .025f ||
                flow.Period != 8f || flow.SlopeAmplitude != 0f || flow.SwirlAmplitude != 0f)
                Fail("authored-flow", $"PlanetSettings.Flow is {flow.GlobalScale}/{flow.GlobalAmplitude}/{flow.GlobalScrollSpeed}/" +
                                       $"{flow.Period}/{flow.SlopeAmplitude}/{flow.SwirlAmplitude}, authored 512/15/0.025/8/0/0");
        }

        internal static Zone BuildZone(GameSettings settings, string work, FlowSettings flow, double time = 0)
        {
            var cache = AetheriaStores.Open(Path.Combine(work, Guid.NewGuid().ToString("N") + ".cc"), catalogWritable: true);
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.FlushAsync().Wait();
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings.GameplaySettings, _ => { });
            return new Zone(items, new PlanetSettings { Flow = flow }, new ZonePack { Time = time }, new GalaxyZone { Name = "Parity", Owner = null }, null);
        }

        static void CheckParity(string label, GameSettings settings, string work, ComputeShader compute,
            Material gravityMaterial, FlowSettings flow, double[] zoneTimes)
        {
            var zoneDir = Path.Combine(work, "grav-" + label);
            Directory.CreateDirectory(zoneDir);
            var zone = GravityFieldParityVerify.BuildZone(settings, zoneDir, out var orbits, multiRoot: true);
            zone.Settings = new PlanetSettings
            {
                LightRadius = settings.PlanetSettings.LightRadius,
                BodyRadius = settings.PlanetSettings.BodyRadius,
                RocheLimit = settings.PlanetSettings.RocheLimit,
                WellStrength = settings.PlanetSettings.WellStrength,
                HeightExaggeration = settings.PlanetSettings.HeightExaggeration,
                AsteroidSize = settings.PlanetSettings.AsteroidSize,
                AsteroidHitpoints = settings.PlanetSettings.AsteroidHitpoints,
                AsteroidRespawnTime = settings.PlanetSettings.AsteroidRespawnTime,
                AsteroidYield = settings.PlanetSettings.AsteroidYield,
                ChunkCompositionVariance = settings.PlanetSettings.ChunkCompositionVariance,
                SecureAreaRadiusMultiplier = settings.PlanetSettings.SecureAreaRadiusMultiplier,
                Flow = flow
            };
            var kernel = compute.FindKernel("Evaluate");
            var rng = new System.Random(label.Length * 7919);
            const int positionCount = 256, renderedCount = 128, gradientCount = 64;
            const int count = positionCount;
            const int rtSize = 2048;
            const float orthoSize = 1000f;

            var positions = new Vector3[count];
            // Off-axis probes within 50 u of zone origin, then interior probes inside the (90,180,0) camera footprint
            // away from well cusps, then wide probes out to 10000 u for globalFlow.
            positions[0] = new Vector3(11f, 7f, -19f);
            positions[1] = new Vector3(-23f, -5f, 17f);
            for (var i = 2; i < renderedCount; i++)
            {
                while (true)
                {
                    var px = (float) (rng.NextDouble() * 1700 - 850);
                    var py = (float) (rng.NextDouble() * 200 - 100);
                    var pz = (float) (rng.NextDouble() * 1700 - 850);
                    var nearWell = false;
                    foreach (var orbit in orbits)
                    {
                        var dx = px - orbit.Position.x;
                        var dz = pz - orbit.Position.y;
                        if (dx * dx + dz * dz < 60f * 60f) { nearWell = true; break; }
                    }
                    if (!nearWell) { positions[i] = new Vector3(px, py, pz); break; }
                }
            }
            for (var i = renderedCount; i < positionCount; i++)
                positions[i] = new Vector3((float) (rng.NextDouble() * 20000 - 10000), (float) (rng.NextDouble() * 200 - 100),
                    (float) (rng.NextDouble() * 20000 - 10000));
            // Gradients of any direction and magnitude, plus one zero gradient.
            var gradients = new Vector2[count];
            for (var i = 1; i < gradientCount; i++)
            {
                var angle = rng.NextDouble() * Math.PI * 2;
                var magnitude = (float) Math.Exp(rng.NextDouble() * 8 - 4);
                gradients[i] = new Vector2((float) Math.Cos(angle) * magnitude, (float) Math.Sin(angle) * magnitude);
            }
            gradients[0] = Vector2.zero;

            var positionBuffer = new ComputeBuffer(count, 12);
            var gradientBuffer = new ComputeBuffer(count, 8);
            var globalBuffer = new ComputeBuffer(count, 12);
            var slopeBuffer = new ComputeBuffer(count, 12);
            var gatedBuffer = new ComputeBuffer(count, 12);
            ComputeBuffer noiseBuffer = null;
            ComputeBuffer wells = null;
            var surfaceRt = new RenderTexture(rtSize, rtSize, 0, RenderTextureFormat.RFloat)
                { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var fieldObject = GravityLowering.CreateField(gravityMaterial);
            var cameraObject = new GameObject("Flow Parity Surface Camera");
            try
            {
                var camera = cameraObject.AddComponent<Camera>();
                camera.orthographic = true;
                camera.orthographicSize = orthoSize;
                camera.aspect = 1f;
                camera.nearClipPlane = .3f;
                camera.farClipPlane = 1000f;
                camera.cullingMask = 1 << GravityLowering.FieldLayer;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                camera.allowHDR = false;
                camera.allowMSAA = false;
                camera.targetTexture = surfaceRt;
                // Matches ARPG.unity, Main Menu.unity, and TestScene.unity Surface Displacement camera orientation.
                cameraObject.transform.SetPositionAndRotation(new Vector3(0f, 10f, 0f), Quaternion.Euler(90f, 180f, 0f));

                positionBuffer.SetData(positions);
                gradientBuffer.SetData(gradients);
                compute.SetBuffer(kernel, "positions", positionBuffer);
                compute.SetBuffer(kernel, "gradients", gradientBuffer);
                compute.SetBuffer(kernel, "globalOut", globalBuffer);
                compute.SetBuffer(kernel, "slopeOut", slopeBuffer);
                compute.SetBuffer(kernel, "gatedOut", gatedBuffer);
                compute.SetTexture(kernel, "_NebulaSurfaceHeight", surfaceRt);
                compute.SetVector("_NebulaSurfaceHeight_TexelSize", new Vector4(1f / rtSize, 1f / rtSize, rtSize, rtSize));
                Shader.SetGlobalVector("_GridTransform", new Vector4(0f, 0f, orthoSize * 2f, 0f));
                noiseBuffer = new ComputeBuffer(count, 4);
                compute.SetBuffer(kernel, "noiseOut", noiseBuffer);
                compute.SetInt("count", count);

                var elapsed = 0.0;
                foreach (var target in zoneTimes)
                {
                    // Step the zone to the target by an awkward step; the sum is the zone's time.
                    while (elapsed < target - 1e-9)
                    {
                        var dt = (float) Math.Min(0.37, target - elapsed);
                        zone.Update(dt);
                        elapsed += dt;
                    }
                    GravityLowering.Lower(zone, 0f, ref wells);
                    camera.Render();
                    VolumeSampling.LowerFlow(zone.Settings.Flow, zone.ExactTime);

                    // The shader got the zone's scroll and cycle: the same zone time Zone.Flow evaluates at.
                    var zoneScroll = zone.FlowScroll;
                    var lowered = Shader.GetGlobalVector("_FlowScroll");
                    if (Math.Abs(lowered.x - zoneScroll.x) > 1e-6 || Math.Abs(lowered.y - zoneScroll.y) > 1e-6)
                        Fail($"{label}-lowered-scroll", $"at zone time {elapsed:F3} the shader got _FlowScroll ({lowered.x}, {lowered.y}), the zone's is ({zoneScroll.x}, {zoneScroll.y})");
                    if (Math.Abs(Shader.GetGlobalFloat("_FlowCycle") - zone.CyclePhase(flow.Period)) > 1e-6)
                        Fail($"{label}-lowered-cycle", $"at zone time {elapsed:F3} the shader got _FlowCycle {Shader.GetGlobalFloat("_FlowCycle")}, the zone's phase is {zone.CyclePhase(flow.Period)}");
                    if (Shader.GetGlobalFloat("_FlowScale") != flow.GlobalScale || Shader.GetGlobalFloat("_FlowAmplitude") != flow.GlobalAmplitude ||
                        Shader.GetGlobalFloat("_FlowSlopeAmplitude") != flow.SlopeAmplitude ||
                        Shader.GetGlobalFloat("_FlowSwirlAmplitude") != flow.SwirlAmplitude || Shader.GetGlobalFloat("_FlowPeriod") != flow.Period)
                        Fail($"{label}-lowered-settings", "a flow uniform does not equal the zone's FlowSettings");

                    compute.Dispatch(kernel, (count + 63) / 64, 1, 1);
                    var globalOut = new Vector3[count];
                    var slopeOut = new Vector3[count];
                    var gatedOut = new Vector3[count];
                    globalBuffer.GetData(globalOut);
                    slopeBuffer.GetData(slopeOut);
                    gatedBuffer.GetData(gatedOut);

                    var at = $"{label} zone time {elapsed:F2} scroll {zoneScroll.x:F4}";
                    for (var i = 0; i < positionCount; i++)
                    {
                        var p = positions[i];
                        var expected = FlowField.Global(flow, new CultMath.float3(p.x, p.y, p.z), zoneScroll);
                        Compare($"{label}-global", at, i, new Vector3(expected.x, expected.y, expected.z), globalOut[i], flow.GlobalAmplitude);
                    }
                    // flow() is the keyword-gated function the nebula and stardust call: global term plus, under FLOW_SLOPE,
                    // slopeFlow(gravGradient(getUV(pos.xz))) reading the rendered GravityField surface RT through the (90,180,0) camera.
                    var live = 0;
                    var gatedScale = Math.Max(Math.Abs(flow.GlobalAmplitude), Math.Max(Math.Abs(flow.SlopeAmplitude), Math.Abs(flow.SwirlAmplitude)));
                    for (var i = 0; i < renderedCount; i++)
                    {
                        var p = positions[i];
                        var expected = zone.Flow(new CultMath.float3(p.x, p.y, p.z));
                        var e = new Vector3(expected.x, expected.y, expected.z);
                        if (e.magnitude > .1f * gatedScale) live++;
                        Compare($"{label}-flow-keywords", at, i, e, gatedOut[i], gatedScale,
                            flow.SlopeAmplitude == 0f && flow.SwirlAmplitude == 0f ? RelativeTolerance : RenderedSlopeTolerance, rendered: true);
                    }
                    if (gatedScale != 0f && live < renderedCount / 4)
                        Fail($"{label}-flow-keywords", $"{at}: only {live} of {renderedCount} zone flows are live; the check is vacuous");
                    var slopeScale = Math.Max(Math.Abs(flow.SlopeAmplitude), Math.Abs(flow.SwirlAmplitude));
                    for (var i = 0; i < gradientCount; i++)
                    {
                        var g = gradients[i];
                        var expected = FlowField.Slope(flow, new CultMath.float2(g.x, g.y));
                        Compare($"{label}-slope", at, i, new Vector3(expected.x, expected.y, expected.z), slopeOut[i], slopeScale);
                    }
                }
            }
            finally
            {
                wells?.Release();
                UnityEngine.Object.DestroyImmediate(cameraObject);
                UnityEngine.Object.DestroyImmediate(fieldObject);
                surfaceRt.Release();
                UnityEngine.Object.DestroyImmediate(surfaceRt);
                positionBuffer.Release(); gradientBuffer.Release(); globalBuffer.Release(); slopeBuffer.Release(); gatedBuffer.Release(); noiseBuffer?.Release();
            }
        }

        static float MirrorTri(float x) => Mathf.Abs(x - Mathf.Floor(x) - .5f);
        static Vector3 MirrorTri3(Vector3 p) => new Vector3(MirrorTri(p.z + MirrorTri(p.y)), MirrorTri(p.z + MirrorTri(p.x)), MirrorTri(p.y + MirrorTri(p.x)));

        static float MirrorTriNoise3d(Vector3 p, float phase)
        {
            var z = 1.4f;
            var rz = 0.001f;
            var bp = p;
            for (var i = 0; i <= 1; i++)
            {
                var dg = MirrorTri3(bp * 2f);
                p += dg + Vector3.one * phase;
                bp *= 1.8f;
                z *= 1.5f;
                p *= 1.2f;
                rz += MirrorTri(p.z + MirrorTri(p.x + MirrorTri(p.y))) / z;
                bp += Vector3.one * 0.14f;
            }
            return rz;
        }

        // The nebula noise the flow advects evolves on the flow clock via VolumeSampling.LowerNoise -> _NebulaNoisePhase
        // (speed * zoneTime mod 25), never on _Time and never as an unfolded float time.
        static void CheckNoiseParity(ComputeShader compute)
        {
            const int count = 64;
            var kernel = compute.FindKernel("Evaluate");
            var rng = new System.Random(4217);
            var positions = new Vector3[count];
            positions[0] = new Vector3(11f, 7f, -19f);
            positions[1] = new Vector3(-23f, -5f, 17f);
            for (var i = 2; i < count; i++)
                positions[i] = new Vector3((float) (rng.NextDouble() * 4000 - 2000), (float) (rng.NextDouble() * 100 - 50), (float) (rng.NextDouble() * 4000 - 2000));
            var buffers = new[] { new ComputeBuffer(count, 12), new ComputeBuffer(count, 8), new ComputeBuffer(count, 12), new ComputeBuffer(count, 12), new ComputeBuffer(count, 12), new ComputeBuffer(count, 4) };
            var height = new Texture2D(1, 1, TextureFormat.RFloat, false);
            try
            {
                buffers[0].SetData(positions);
                buffers[1].SetData(new Vector2[count]);
                compute.SetBuffer(kernel, "positions", buffers[0]);
                compute.SetBuffer(kernel, "gradients", buffers[1]);
                compute.SetBuffer(kernel, "globalOut", buffers[2]);
                compute.SetBuffer(kernel, "slopeOut", buffers[3]);
                compute.SetBuffer(kernel, "gatedOut", buffers[4]);
                compute.SetBuffer(kernel, "noiseOut", buffers[5]);
                compute.SetTexture(kernel, "_NebulaSurfaceHeight", height);
                compute.SetInt("count", count);

                float[] Sample(float speed, double clock)
                {
                    VolumeSampling.LowerNoise(new NoiseSettings { Scale = 512f, Amplitude = 1f, Exponent = 1f, Speed = speed }, clock);
                    var expectedPhase = FlowField.NoisePhase(clock, speed);
                    var actualPhase = Shader.GetGlobalFloat("_NebulaNoisePhase");
                    if (Math.Abs(actualPhase - expectedPhase) > 1e-6f || actualPhase < 0f || actualPhase >= FlowField.NoisePhasePeriod)
                        Fail("nebula-noise-clock", $"at speed={speed} t={clock} _NebulaNoisePhase was {actualPhase}, expected {expectedPhase}");
                    compute.Dispatch(kernel, 1, 1, 1);
                    var result = new float[count];
                    buffers[5].GetData(result);
                    for (var i = 0; i < count; i++)
                    {
                        var mirror = MirrorTriNoise3d(positions[i] / 512f, expectedPhase);
                        if (Math.Abs(result[i] - mirror) > 1e-4f)
                        {
                            Fail("nebula-noise-parity", $"at speed={speed} t={clock} sample {i}: shader {result[i]} != C# mirror {mirror}");
                            break;
                        }
                    }
                    return result;
                }

                // Speed 0 must keep noise frozen across 100 days.
                var z0 = Sample(0f, 0.0);
                var z100 = Sample(0f, 8640000.3);
                for (var i = 0; i < count; i++)
                    if (z0[i] != z100[i]) { Fail("nebula-noise-clock", "noise changed with Speed == 0"); break; }

                // Speeds 0.2 and 1: straddle period-25 wraps and advance smoothly at 100 days on a 1/60 s step.
                foreach (var speed in new[] { 0.2f, 1f })
                {
                    var periodTime = 25.0 / speed;
                    var probes = new[]
                    {
                        0.0, 3.1, periodTime - 0.01, periodTime, periodTime + 0.01,
                        8640000.3, 8640000.3 + 1.0 / 60.0, 8640000.3 + 3.0
                    };
                    foreach (var t in probes) Sample(speed, t);

                    var a = Sample(speed, 0.0);
                    var wrap = Sample(speed, periodTime);
                    var b = Sample(speed, 3.1);
                    var again = Sample(speed, 3.1);
                    var d0 = Sample(speed, 8640000.3);
                    var d1 = Sample(speed, 8640000.3 + 1.0 / 60.0);

                    int moved = 0, repeated = 0, dayStepMoved = 0, wrapped = 0;
                    for (var i = 0; i < count; i++)
                    {
                        if (Math.Abs(a[i] - b[i]) > 1e-4f) moved++;
                        if (b[i] == again[i]) repeated++;
                        if (Math.Abs(d0[i] - d1[i]) > 1e-5f) dayStepMoved++;
                        if (Math.Abs(a[i] - wrap[i]) <= 1e-4f) wrapped++;
                    }
                    if (moved < count / 2) Fail("nebula-noise-clock", $"speed={speed}: only {moved} of {count} noise samples follow _NebulaNoisePhase");
                    if (repeated != count) Fail("nebula-noise-clock", $"speed={speed}: {count - repeated} of {count} noise samples changed with clock held");
                    if (dayStepMoved < count / 2) Fail("nebula-noise-clock", $"speed={speed}: only {dayStepMoved} of {count} noise samples moved over 1/60s at 100 days");
                    if (wrapped != count) Fail("nebula-noise-period", $"speed={speed}: {count - wrapped} of {count} noise samples broke period-25 invariance");
                }
            }
            finally
            {
                foreach (var buffer in buffers) buffer.Release();
                UnityEngine.Object.DestroyImmediate(height);
            }
        }

        // Error is measured against the term's amplitude; a term with no amplitude must be exactly zero and never NaN.
        static void Compare(string check, string at, int index, Vector3 expected, Vector3 actual, float amplitude,
            float toleranceScale = RelativeTolerance, bool rendered = false)
        {
            var error = (expected - actual).magnitude;
            if (float.IsNaN(error)) { Fail(check, $"{at} sample {index}: NaN (expected {expected}, shader {actual})"); return; }
            if (amplitude != 0f)
            {
                if (rendered) _maxRenderedError = Math.Max(_maxRenderedError, error / Math.Abs(amplitude));
                else _maxError = Math.Max(_maxError, error / Math.Abs(amplitude));
            }
            var tolerance = toleranceScale * Math.Abs(amplitude);
            if (error > tolerance)
                Fail(check, $"{at} sample {index}: expected {expected}, shader {actual}, error {error:G4} > {tolerance:G4}");
        }
    }
}
