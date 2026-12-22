using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace Aetheria.EditorTools
{
    /// <summary>
    /// Batchmode PlayMode check for the flow and brush clocks as the game runs them (campaign aetheria-fauna, cut
    /// flow-slope-and-residuals; target invariants flow-one-owner and flow-shader-parity).
    /// Boots Main Menu -> duel via IsolinePlayCheck's InitializeOnLoad/SessionState pattern and verifies:
    ///  - Surface Displacement camera rotation matches Volumetric.cginc:getUV (Euler(90, 180, 0));
    ///  - VolumeSampling lowers _Flow*, _NebulaNoisePhase, _BrushTime, and FLOW_GLOBAL/FLOW_SLOPE cleanly;
    ///  - ActionGameManager pause freezes _FlowScroll, _FlowCycle, _NebulaNoisePhase, _BrushTime, Fog Patch Displacement RT,
    ///    Fog Surface Displacement RT, and Stardust buffer over real Play frames while _Time.y advances; unpause moves all;
    ///  - Stardust advects at 1x FlowClock rate and compiles/runs live FLOW_SLOPE (swirl-only and slide-only);
    ///  - SimplexBrush and CellBrush freeze under held _BrushTime while _Time.y runs and step smoothly at 100 days;
    ///  - Stardust remains uncullable and attenuated under fog.
    ///
    /// Dispatches compute and renders in PlayMode, so run WITHOUT -nographics and without -quit:
    ///   Unity -batchmode -projectPath &lt;repo&gt; -executeMethod Aetheria.EditorTools.FlowFieldSceneVerify.Run -logFile &lt;path&gt;
    /// </summary>
    [InitializeOnLoad]
    public static class FlowFieldSceneVerify
    {
        const string Tag = "[FlowFieldSceneVerify]";
        const string Flag = "FlowFieldSceneVerify.running";
        const double Budget = 540;
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        static readonly Stack<IEnumerator> Steps = new Stack<IEnumerator>();
        static bool _ok = true;
        static double _started;
        static int _externalErrors;
        static readonly string[] SubsystemTokens =
        {
            "FlowField", "VolumeSampling", "Stardust", "SimplexBrush", "Simplex Brush",
            "CellBrush", "Cell Brush", "BrushTime", "Volumetric", "CloudShader",
            "VolumeCloudRenderer", "GravityField", "GravityLowering", "DrawAhead"
        };

        static FlowFieldSceneVerify()
        {
            if (SessionState.GetBool(Flag, false)) EditorApplication.playModeStateChanged += OnPlayMode;
        }

        // Other systems' errors (such as Editor Search indexing) are counted, not failed; only flow/volume/stardust/brush errors fail.
        static void OnLog(string message, string stack, LogType type)
        {
            if ((type == LogType.Error || type == LogType.Exception || type == LogType.Assert) && !message.StartsWith(Tag))
            {
                if (message.Contains("TypeInitializationException") || message.Contains("GlobalKeyword") || stack.Contains("VolumeSampling"))
                    Fail("scene-presenter-exception", message.Split('\n')[0]);
                else if (SubsystemTokens.Any(t => message.Contains(t, StringComparison.OrdinalIgnoreCase) || stack.Contains(t, StringComparison.OrdinalIgnoreCase)))
                    Fail("logged-error", message.Split('\n')[0]);
                else
                    _externalErrors++;
            }
        }

        static void Fail(string check, string detail)
        {
            Debug.LogError($"{Tag} FAIL {check}: {detail}");
            _ok = false;
        }

        public static void Run()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.LogError($"{Tag} FAIL: no graphics device in this session; rerun batchmode without -nographics.");
                EditorApplication.Exit(1);
                return;
            }

            try
            {
                EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>("Assets/Scenes/Main Menu.unity")
                    ?? throw new InvalidOperationException("No Main Menu scene.");
                SessionState.SetBool(Flag, true);
                EditorApplication.EnterPlaymode();
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL exception: {e}");
                SessionState.SetBool(Flag, false);
                EditorSceneManager.playModeStartScene = null;
                EditorApplication.Exit(1);
            }
        }

        static void OnPlayMode(PlayModeStateChange change)
        {
            if (change != PlayModeStateChange.EnteredPlayMode) return;
            _started = Time.realtimeSinceStartupAsDouble;
            _ok = true;
            _externalErrors = 0;
            Steps.Clear();
            Application.logMessageReceived += OnLog;
            Steps.Push(Play());
            EditorApplication.update += Step;
        }

        static void Step()
        {
            try
            {
                if (Time.realtimeSinceStartupAsDouble - _started > Budget)
                    throw new InvalidOperationException($"did not finish in {Budget} s");
                while (Steps.Count > 0)
                {
                    var top = Steps.Peek();
                    if (!top.MoveNext()) { Steps.Pop(); continue; }
                    if (top.Current is IEnumerator nested) { Steps.Push(nested); continue; }
                    return;
                }
                Finish();
            }
            catch (Exception e)
            {
                Debug.LogError($"{Tag} FAIL exception: {e}");
                _ok = false;
                Finish();
            }
        }

        static void Finish()
        {
            EditorApplication.update -= Step;
            Application.logMessageReceived -= OnLog;
            SessionState.SetBool(Flag, false);
            EditorSceneManager.playModeStartScene = null;
            Debug.Log($"{Tag} external errors ignored: {_externalErrors}");
            Debug.Log(_ok ? $"{Tag} PASS" : $"{Tag} FAIL: see errors above");
            EditorApplication.Exit(_ok ? 0 : 1);
        }

        static IEnumerator Play()
        {
            MainMenu menu = null;
            while (!(menu = UnityEngine.Object.FindFirstObjectByType<MainMenu>())) yield return null;
            for (var i = 0; i < 30; i++) yield return null;

            var scenario = Scenarios.Tests.First(s => s.Id == "duel");
            Debug.Log($"{Tag} launching {scenario.Name} ({Screen.width}x{Screen.height}, {SystemInfo.graphicsDeviceName})");
            menu.Launch(scenario);

            ActionGameManager agm = null;
            VolumeSampling volume = null;
            Stardust dust = null;
            while (!((agm = ActionGameManager.Instance) && agm.CurrentEntity != null && ActionGameManager.RunLive &&
                     (volume = UnityEngine.Object.FindFirstObjectByType<VolumeSampling>()) &&
                     (dust = UnityEngine.Object.FindFirstObjectByType<Stardust>())))
                yield return null;
            for (var i = 0; i < 20; i++) yield return null;

            var zone = agm.Zone;
            if (zone == null) { Fail("scene-objects", "ActionGameManager.Zone is null in PlayMode"); yield break; }

            // Surface Displacement camera must match Volumetric.cginc:getUV (-X right, -Z up).
            if (volume.GridCamera == null)
                Fail("scene-camera", "VolumeSampling.GridCamera is null");
            else
            {
                var rot = volume.GridCamera.transform.rotation;
                if (Quaternion.Angle(rot, Quaternion.Euler(90f, 180f, 0f)) > 1e-2f ||
                    Vector3.Dot(volume.GridCamera.transform.right, Vector3.left) < 0.999f ||
                    Vector3.Dot(volume.GridCamera.transform.up, Vector3.back) < 0.999f)
                    Fail("scene-camera", $"Surface Displacement camera rotation {rot.eulerAngles} does not match Euler(90, 180, 0)");
            }

            CheckCloudKeywords();

            var originalFlow = zone.Settings.Flow;
            var on = new FlowSettings
            {
                GlobalScale = 512f, GlobalAmplitude = 15f, GlobalScrollSpeed = .025f, Period = 8f, SlopeAmplitude = 3f, SwirlAmplitude = 5f
            };
            var off = new FlowSettings { GlobalScale = on.GlobalScale, GlobalScrollSpeed = on.GlobalScrollSpeed, Period = on.Period };
            var bufferField = typeof(Stardust).GetField("_particlesBuffer", Any);
            var pausedField = typeof(ActionGameManager).GetField("_paused", Any);
            var toggleMenu = typeof(ActionGameManager).GetMethod("ToggleFullscreenMenu", Any);

            try
            {
                zone.Settings.Flow = on;
                yield return null;

                if (!Shader.IsKeywordEnabled("FLOW_GLOBAL")) Fail("scene-keywords", "FLOW_GLOBAL is not enabled after VolumeSampling.Update");
                if (!Shader.IsKeywordEnabled("FLOW_SLOPE")) Fail("scene-keywords", "FLOW_SLOPE is not enabled after VolumeSampling.Update");
                if (Shader.GetGlobalFloat("_FlowAmplitude") != on.GlobalAmplitude)
                    Fail("scene-amplitude", $"_FlowAmplitude is {Shader.GetGlobalFloat("_FlowAmplitude")}, zone has {on.GlobalAmplitude}");
                var expectedScroll = FlowField.Scroll(on, VolumeSampling.FlowClock);
                var scroll = Shader.GetGlobalVector("_FlowScroll");
                if (Mathf.Abs(scroll.x - expectedScroll.x) > 1e-5f || Mathf.Abs(scroll.y - expectedScroll.y) > 1e-5f)
                    Fail("scene-scroll", $"_FlowScroll ({scroll.x}, {scroll.y}) != expected ({expectedScroll.x}, {expectedScroll.y})");
                var expectedNoise = FlowField.NoisePhase(VolumeSampling.FlowClock, agm.CurrentEnvironment.Noise.Speed);
                var noisePhase = Shader.GetGlobalFloat("_NebulaNoisePhase");
                if (Mathf.Abs(noisePhase - expectedNoise) > 1e-5f)
                    Fail("scene-noise-clock", $"_NebulaNoisePhase {noisePhase} != expected {expectedNoise}");

                // Pause via the real game menu toggle and verify everything freezes across real Play frames.
                toggleMenu.Invoke(agm, new object[] { agm.MainMenu.gameObject });
                if (!(bool) pausedField.GetValue(agm)) Fail("scene-pause", "ToggleFullscreenMenu did not set _paused");
                yield return null;
                yield return null;

                var clock0 = VolumeSampling.FlowClock;
                var scroll0 = Shader.GetGlobalVector("_FlowScroll");
                var cycle0 = Shader.GetGlobalFloat("_FlowCycle");
                var noise0 = Shader.GetGlobalFloat("_NebulaNoisePhase");
                var brush0 = Shader.GetGlobalVector("_BrushTime");
                var patch0 = ReadRT(volume.NebulaPatchHeight);
                var surface0 = ReadRT(volume.NebulaSurfaceHeight);
                var dust0 = ReadParticles(dust, bufferField);
                var level0 = Time.timeSinceLevelLoad;

                for (var i = 0; i < 15; i++) yield return null;
                if (Time.timeSinceLevelLoad <= level0 + 0.02f)
                    Fail("scene-time-guard", "Unity level time did not advance across paused frames");

                if (VolumeSampling.FlowClock != clock0) Fail("scene-pause-clock", $"FlowClock moved while paused: {clock0} -> {VolumeSampling.FlowClock}");
                if (Shader.GetGlobalVector("_FlowScroll") != scroll0) Fail("scene-flow-clock", "_FlowScroll moved while paused");
                if (Shader.GetGlobalFloat("_FlowCycle") != cycle0) Fail("scene-flow-clock", "_FlowCycle moved while paused");
                if (Shader.GetGlobalFloat("_NebulaNoisePhase") != noise0) Fail("scene-noise-clock", "_NebulaNoisePhase moved while paused");
                if (Shader.GetGlobalVector("_BrushTime") != brush0) Fail("scene-brush-clock", "_BrushTime moved while paused");
                if (Differing(patch0, ReadRT(volume.NebulaPatchHeight), 0f) != 0)
                    Fail("scene-patch-pause", "Fog Patch Displacement RT changed while paused");
                if (Differing(surface0, ReadRT(volume.NebulaSurfaceHeight), 0f) != 0)
                    Fail("scene-surface-pause", "Fog Surface Displacement RT changed while paused");
                if (Differing(dust0, ReadParticles(dust, bufferField), 0f) != 0)
                    Fail("scene-stardust-pause", "Stardust particle buffer changed while paused");

                // Unpause via the real game menu toggle and verify all clocks, RTs, and Stardust advance.
                toggleMenu.Invoke(agm, new object[] { agm.MainMenu.gameObject });
                if ((bool) pausedField.GetValue(agm)) Fail("scene-pause", "ToggleFullscreenMenu did not clear _paused");
                for (var i = 0; i < 25; i++) yield return null;

                if (VolumeSampling.FlowClock <= clock0) Fail("scene-flow-clock-run", "FlowClock did not advance after unpause");
                if (Shader.GetGlobalVector("_FlowScroll") == scroll0) Fail("scene-scroll-run", "_FlowScroll did not advance after unpause");
                if (Shader.GetGlobalFloat("_FlowCycle") == cycle0) Fail("scene-cycle-run", "_FlowCycle did not advance after unpause");
                if (Shader.GetGlobalFloat("_NebulaNoisePhase") == noise0) Fail("scene-noise-run", "_NebulaNoisePhase did not advance after unpause");
                if (Shader.GetGlobalVector("_BrushTime") == brush0) Fail("scene-brush-run", "_BrushTime did not advance after unpause");
                if (Differing(patch0, ReadRT(volume.NebulaPatchHeight), 1e-4f) == 0)
                    Fail("scene-patch-run", "Fog Patch Displacement RT did not advance after unpause");
                if (Differing(surface0, ReadRT(volume.NebulaSurfaceHeight), 0f) == 0)
                    Fail("scene-surface-run", "Fog Surface Displacement RT did not advance after unpause");
                if (Differing(dust0, ReadParticles(dust, bufferField), 1e-4f) == 0)
                    Fail("scene-stardust-run", "Stardust particle buffer did not advance after unpause");

                // Pause again for controlled Stardust slope, 1x advection rate, and brush 100-day checks.
                toggleMenu.Invoke(agm, new object[] { agm.MainMenu.gameObject });
                yield return null;

                CheckStardustFlowAndSlope(dust, bufferField, on, off);
                CheckStardustRate(agm, zone, volume, dust, bufferField);
                yield return CheckBrushes();
                CheckStardustUncullable(dust, bufferField);
                CheckStardustUnderFog(dust, bufferField);
            }
            finally
            {
                zone.Settings.Flow = originalFlow;
            }
        }

        static void CheckStardustFlowAndSlope(Stardust dust, FieldInfo bufferField, FlowSettings on, FlowSettings off)
        {
            float[] DispatchWith(FlowSettings flow)
            {
                VolumeSampling.LowerFlow(flow, VolumeSampling.FlowClock);
                Call(dust, "Update");
                return ReadParticles(dust, bufferField);
            }

            var still = DispatchWith(off);
            var flowing = DispatchWith(on);
            if (Differing(flowing, still, 1e-4f) == 0)
                Fail("scene-stardust", "Stardust particle buffer is the same with global flow on and off");

            var swirlOnly = new FlowSettings { GlobalScale = 512f, GlobalAmplitude = 0f, GlobalScrollSpeed = 0f, Period = 8f, SlopeAmplitude = 0f, SwirlAmplitude = 5f };
            var slideOnly = new FlowSettings { GlobalScale = 512f, GlobalAmplitude = 0f, GlobalScrollSpeed = 0f, Period = 8f, SlopeAmplitude = 3f, SwirlAmplitude = 0f };
            var swirl = DispatchWith(swirlOnly);
            var slide = DispatchWith(slideOnly);
            if (Differing(swirl, still, 1e-4f) == 0)
                Fail("scene-stardust-slope", "Stardust.compute FLOW_SLOPE swirl-only moved no particles");
            if (Differing(slide, still, 1e-4f) == 0)
                Fail("scene-stardust-slope", "Stardust.compute FLOW_SLOPE slide-only moved no particles");
            if (Differing(swirl, slide, 1e-4f) == 0)
                Fail("scene-stardust-slope", "Stardust.compute FLOW_SLOPE swirl-only and slide-only produced identical buffers");
        }

        // With GlobalScrollSpeed = 0 and Slope = 0, flowVec at each slot is constant in time; stepping the zone by dt
        // advects every non-wrapping particle by -flowVec * dt (1x FlowClock rate).
        static void CheckStardustRate(ActionGameManager agm, Zone zone, VolumeSampling volume, Stardust dust, FieldInfo bufferField)
        {
            var steady = new FlowSettings
            {
                GlobalScale = 512f, GlobalAmplitude = 15f, GlobalScrollSpeed = 0f, Period = dust.Period, SlopeAmplitude = 0f, SwirlAmplitude = 0f
            };
            zone.Settings.Flow = steady;
            Call(volume, "Update");
            var t0 = VolumeSampling.FlowClock;
            Call(dust, "Update");
            var p0 = ReadParticles(dust, bufferField);

            const float step = 0.02f;
            zone.Update(step);
            Call(volume, "Update");
            var dt = (float) (VolumeSampling.FlowClock - t0);
            Call(dust, "Update");
            var p1 = ReadParticles(dust, bufferField);

            var ratios = new List<float>();
            var count = p0.Length / 7;
            for (var i = 0; i < count; i += 8)
            {
                var pos0 = new Vector3(p0[i * 7 + 0], p0[i * 7 + 1], p0[i * 7 + 2]);
                var pos1 = new Vector3(p1[i * 7 + 0], p1[i * 7 + 1], p1[i * 7 + 2]);
                var dp = pos1 - pos0;
                var f = FlowField.Global(steady, new CultMath.float3(pos0.x, pos0.y, pos0.z), CultMath.float2.zero);
                var expected = new Vector3(f.x, f.y, f.z);
                if (expected.magnitude < 2f) continue;
                // Ignore particles that wrapped frac(phase + r) across 1 -> 0 (those jump opposite to -flowVec).
                if (Vector3.Dot(dp, -expected) <= 0f) continue;
                var ratio = dp.magnitude / (expected.magnitude * dt);
                if (ratio < 3f) ratios.Add(ratio);
            }
            if (ratios.Count < 100)
            {
                Fail("scene-stardust-rate", $"only {ratios.Count} non-wrapping particles sampled for advection rate");
                return;
            }
            ratios.Sort();
            var median = ratios[ratios.Count / 2];
            Debug.Log($"{Tag} stardust advection rate median={median:F4} (samples={ratios.Count})");
            if (Mathf.Abs(median - 1f) > 0.05f)
                Fail("scene-stardust-rate", $"Stardust advection rate {median:F4} != 1.0");
        }

        static IEnumerator CheckBrushes()
        {
            var simplexMat = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Brushes/Sector Waves Small.mat")
                ?? throw new InvalidOperationException("No Sector Waves Small.mat");
            var cellMat = AssetDatabase.LoadAssetAtPath<Material>("Assets/Materials/Brushes/Sector Patch Depth Large.mat")
                ?? throw new InvalidOperationException("No Sector Patch Depth Large.mat");

            const int size = 128;
            var rt = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGBHalf);
            var camGo = new GameObject("Brush Verify Camera");
            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            var renderer = quad.GetComponent<MeshRenderer>();
            UnityEngine.Object.DestroyImmediate(quad.GetComponent<Collider>());
            const int layer = 30;
            quad.layer = layer;
            quad.transform.SetPositionAndRotation(Vector3.zero, Quaternion.Euler(90f, 0f, 0f));
            quad.transform.localScale = new Vector3(1000f, 1000f, 1f);

            var cam = camGo.AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = 500f;
            cam.aspect = 1f;
            cam.nearClipPlane = 0.3f;
            cam.farClipPlane = 100f;
            cam.cullingMask = 1 << layer;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;
            cam.allowHDR = true;
            cam.targetTexture = rt;
            camGo.transform.SetPositionAndRotation(new Vector3(0f, 10f, 0f), Quaternion.Euler(90f, 0f, 0f));

            float[] RenderBrush(Material mat, double clock)
            {
                VolumeSampling.LowerBrushTime(clock);
                renderer.sharedMaterial = mat;
                cam.Render();
                return ReadRT(rt);
            }

            try
            {
                // Held _BrushTime while real PlayMode frames advance _Time.y: neither brush may move.
                var simplexHeld0 = RenderBrush(simplexMat, 10.0);
                var cellHeld0 = RenderBrush(cellMat, 10.0);
                for (var i = 0; i < 4; i++) yield return null;
                var simplexHeld1 = RenderBrush(simplexMat, 10.0);
                var cellHeld1 = RenderBrush(cellMat, 10.0);
                if (Differing(simplexHeld0, simplexHeld1, 0f) != 0)
                    Fail("scene-simplex-brush-pause", "SimplexBrush changed under held _BrushTime while _Time.y advanced");
                if (Differing(cellHeld0, cellHeld1, 0f) != 0)
                    Fail("scene-cell-brush-pause", "CellBrush changed under held _BrushTime while _Time.y advanced");

                // At 100 days (8640000.3 s), a 0.05 s step must advance both brushes (a float clock loses 0.05 s there).
                var s100a = RenderBrush(simplexMat, 8640000.3);
                var s100b = RenderBrush(simplexMat, 8640000.3 + 0.05);
                if (Differing(s100a, s100b, 1e-4f) < 100)
                    Fail("scene-simplex-brush-100d", "SimplexBrush failed to step cleanly at 100 days");

                var c100a = RenderBrush(cellMat, 8640000.3);
                var c100b = RenderBrush(cellMat, 8640000.3 + 0.05);
                if (Differing(c100a, c100b, 1e-4f) < 100)
                    Fail("scene-cell-brush-100d", "CellBrush failed to step cleanly at 100 days");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(quad);
                UnityEngine.Object.DestroyImmediate(camGo);
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        static float[] ReadParticles(Stardust dust, FieldInfo bufferField)
        {
            var buffer = (ComputeBuffer) bufferField.GetValue(dust);
            var data = new float[buffer.count * 7];
            buffer.GetData(data);
            return data;
        }

        static float[] ReadRT(RenderTexture rt)
        {
            var previous = RenderTexture.active;
            RenderTexture.active = rt;
            try
            {
                if (rt.format == RenderTextureFormat.RFloat)
                {
                    var tex = new Texture2D(rt.width, rt.height, TextureFormat.RFloat, false);
                    tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                    tex.Apply();
                    var data = tex.GetPixelData<float>(0).ToArray();
                    UnityEngine.Object.DestroyImmediate(tex);
                    return data;
                }
                else
                {
                    var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false);
                    tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                    tex.Apply();
                    var data = tex.GetPixels().Select(p => p.r).ToArray();
                    UnityEngine.Object.DestroyImmediate(tex);
                    return data;
                }
            }
            finally
            {
                RenderTexture.active = previous;
            }
        }

        // The event Stardust itself attaches its draw at, read from the class so the verifier cannot agree with a copy of it.
        static CameraEvent DrawEvent() =>
            (CameraEvent) typeof(Stardust).GetField("DrawEvent", BindingFlags.NonPublic | BindingFlags.Static).GetRawConstantValue();

        // The dust is a command buffer on the target camera, which no culling sees: with every particle 10000 below the
        // camera (far past any box a hand could inflate round it) a render still shows dust, and shows none when the
        // same particles have no size.
        static void CheckStardustUncullable(Stardust dust, FieldInfo bufferField)
        {
            var camera = dust.TargetCamera;
            if (camera == null) { Fail("scene-stardust-uncullable", "Stardust has no TargetCamera"); return; }
            var drawEvent = DrawEvent();
            var attached = camera.GetCommandBuffers(drawEvent).Count(buffer => buffer.name == "Stardust");
            if (attached != 1) Fail("scene-stardust-uncullable", $"{attached} Stardust command buffers at {drawEvent} on the target camera, expected 1");
            foreach (var other in Enum.GetValues(typeof(CameraEvent)).Cast<CameraEvent>().Where(other => other != drawEvent))
            {
                var stray = camera.GetCommandBuffers(other).Count(buffer => buffer.name == "Stardust");
                if (stray != 0) Fail("scene-stardust-uncullable", $"{stray} Stardust command buffers at {other}, expected 0");
            }

            var particles = (ComputeBuffer) bufferField.GetValue(dust);
            float[] Layout(float size, Vector3 centre, float below) => DustLayout(particles.count, size, centre, below);

            var transform = camera.transform;
            var (position, rotation) = (transform.position, transform.rotation);
            var (far, flags, background, mask, target) = (camera.farClipPlane, camera.clearFlags, camera.backgroundColor, camera.cullingMask, camera.targetTexture);
            var texture = RenderTexture.GetTemporary(64, 64, 24, RenderTextureFormat.ARGB32);
            var readback = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            var previous = RenderTexture.active;
            // Image effects on the camera would write their own frame over the dust; only the dust draw is under test.
            var effects = camera.GetComponents<MonoBehaviour>().Where(behaviour => behaviour.enabled).ToArray();
            Color32[] Render(float size, Vector3 centre, float below)
            {
                Call(dust, "Update"); // on a bounded draw this queues the draw for the camera; here it dispatches the compute
                particles.SetData(Layout(size, centre, below));
                camera.Render();
                RenderTexture.active = texture;
                readback.ReadPixels(new Rect(0, 0, 64, 64), 0, 0);
                readback.Apply();
                return readback.GetPixels32();
            }
            try
            {
                foreach (var effect in effects) effect.enabled = false;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                camera.cullingMask = 1;
                camera.targetTexture = texture;
                // control: the camera where the scene put it, dust 100 below, inside any box a hand-set extent would give
                transform.SetPositionAndRotation(position, Quaternion.Euler(90f, 0f, 0f));
                camera.farClipPlane = 1000f;
                var nearWith = Render(5f, position, 100f); var nearWithout = Render(0f, position, 100f);
                var nearDiff = 0; for (var i = 0; i < nearWith.Length; i++) if (!nearWith[i].Equals(nearWithout[i])) nearDiff++;
                Debug.Log($"{Tag} stardust near-control differing pixels={nearDiff}");
                if (nearDiff == 0) Fail("scene-stardust-uncullable", "control: dust 100 below the camera drew no pixels");
                transform.SetPositionAndRotation(new Vector3(0f, -40000f, 0f), Quaternion.Euler(90f, 0f, 0f));
                camera.farClipPlane = 30000f;
                var withDust = Render(400f, transform.position, 10000f); // the material scales a quad by distance^.33, so at this range it needs this size to cover pixels
                var without = Render(0f, transform.position, 10000f);
                var differing = 0;
                for (var i = 0; i < withDust.Length; i++)
                    if (!withDust[i].Equals(without[i])) differing++;
                if (differing == 0) Fail("scene-stardust-uncullable", "the dust 10000 below the camera drew no pixels");
            }
            finally
            {
                RenderTexture.active = previous;
                foreach (var effect in effects) effect.enabled = true;
                camera.targetTexture = target;
                camera.cullingMask = mask;
                camera.backgroundColor = background;
                camera.clearFlags = flags;
                camera.farClipPlane = far;
                transform.SetPositionAndRotation(position, rotation);
                RenderTexture.ReleaseTemporary(texture);
                UnityEngine.Object.DestroyImmediate(readback);
            }
        }

        // The nebula is an [ImageEffectOpaque] that fogs the whole ray to a depth the dust never writes (B49): dust drawn
        // before it is attenuated by the fog, dust drawn after it sits on top at full strength. The dust's contribution to a
        // pixel (render with dust minus render without) is read with the cloud renderer off and on, in an HDR target.
        static void CheckStardustUnderFog(Stardust dust, FieldInfo bufferField)
        {
            const int Size = 128;
            var camera = dust.TargetCamera;
            var cloud = camera == null ? null : camera.GetComponent<VolumeCloudRenderer>();
            if (cloud == null) { Fail("scene-stardust-under-fog", "the target camera has no VolumeCloudRenderer"); return; }
            var particles = (ComputeBuffer) bufferField.GetValue(dust);

            var transform = camera.transform;
            var (position, rotation) = (transform.position, transform.rotation);
            var (far, flags, background, mask, target, hdr) = (camera.farClipPlane, camera.clearFlags, camera.backgroundColor, camera.cullingMask, camera.targetTexture, camera.allowHDR);
            var texture = RenderTexture.GetTemporary(Size, Size, 24, RenderTextureFormat.ARGBHalf);
            var readback = new Texture2D(Size, Size, TextureFormat.RGBAHalf, false);
            var previous = RenderTexture.active;
            var effects = camera.GetComponents<MonoBehaviour>().Where(behaviour => behaviour.enabled).ToArray();
            var fields = new List<Texture2D>();
            GameObject floor = null;
            float[] Render(bool fog, float size)
            {
                cloud.enabled = fog;
                for (var frame = 0; frame < 2; frame++) // the cloud's first frame forces ULTRA and fills its history; the second is the settled one
                {
                    Call(dust, "Update");
                    particles.SetData(DustLayout(particles.count, size, position, 100f));
                    camera.Render();
                }
                RenderTexture.active = texture;
                readback.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                readback.Apply();
                return readback.GetPixels().Select(pixel => pixel.r * .2126f + pixel.g * .7152f + pixel.b * .0722f).ToArray();
            }
            try
            {
                foreach (var effect in effects) effect.enabled = false;
                camera.allowHDR = true;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                camera.cullingMask = 1;
                camera.targetTexture = texture;
                camera.farClipPlane = 1000f;
                transform.SetPositionAndRotation(position, Quaternion.Euler(90f, 0f, 0f));
                // The fog only measures a partial density where depth is written: a pixel with no depth is fogged whole (CloudShader sets
                // density 1 past the far plane). A floor under the dust gives the march a finite ray.
                floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
                floor.transform.position = position + Vector3.down * 200f;
                floor.transform.localScale = Vector3.one * 100f;
                UnityEngine.Object.DestroyImmediate(floor.GetComponent<Collider>());

                // The scene's own nebula fields are textures the game renders; here a uniform fill of white fog stands in for them.
                foreach (var (name, format) in new[] { ("_NebulaSurfaceHeight", TextureFormat.RFloat), ("_NebulaPatchHeight", TextureFormat.RHalf), ("_NebulaPatch", TextureFormat.RHalf) })
                    Shader.SetGlobalTexture(name, Uniform(format, Color.black, fields));
                Shader.SetGlobalTexture("_NebulaTint", Uniform(TextureFormat.RGBA32, Color.white, fields));
                Shader.DisableKeyword("NOISE_SLOPE");
                Shader.SetGlobalFloat("_NebulaFillDensity", .01f);
                Shader.SetGlobalFloat("_NebulaFillDistance", 120f);
                Shader.SetGlobalFloat("_NebulaFillExponent", 0f);
                Shader.SetGlobalFloat("_NebulaFillOffset", 0f);
                Shader.SetGlobalFloat("_NebulaPatchDensity", 0f);
                Shader.SetGlobalFloat("_NebulaLuminance", .01f); // a fog dimmer than the dust: dust drawn over it would otherwise read as a negative contribution
                Shader.SetGlobalFloat("_ExtinctionCoefficient", .25f); // with the fill density, about 40% of the light to the floor is fogged away
                Shader.SetGlobalFloat("_SafetyDistance", -1e6f); // below every sample: only the uniform fill, none of the zone's noise
                Shader.SetGlobalFloat("_TintLodExponent", 0f);

                var clearBare = Render(false, 0f);
                var clearDust = Render(false, 5f);
                var fogBare = Render(true, 0f);
                var fogDust = Render(true, 5f);

                var fogShown = 0f;
                var (clearSum, fogSum, drawn) = (0f, 0f, 0);
                for (var i = 0; i < clearBare.Length; i++)
                {
                    fogShown += Mathf.Abs(fogBare[i] - clearBare[i]) / clearBare.Length;
                    if (clearDust[i] == clearBare[i]) continue;
                    drawn++; clearSum += clearDust[i] - clearBare[i]; fogSum += fogDust[i] - fogBare[i];
                }
                var (clearMean, fogMean) = (drawn == 0 ? 0f : clearSum / drawn, drawn == 0 ? 0f : fogSum / drawn);
                Debug.Log($"{Tag} stardust under fog: fog control mean |difference|={fogShown}, dust pixels={drawn}, dust contribution cloud off={clearMean}, cloud on={fogMean}, ratio={(clearMean == 0f ? 0f : fogMean / clearMean)}");
                if (drawn == 0 || clearMean <= 0f) Fail("scene-stardust-under-fog", "control: the dust drew no pixels with the cloud renderer off");
                else if (fogShown < 1e-3f) Fail("scene-stardust-under-fog", "control: the cloud renderer changed no pixels, so no fog is in view");
                else if (fogMean > .9f * clearMean) Fail("scene-stardust-under-fog", "the dust is not attenuated by the fog in front of it: it was drawn after the nebula composites");
                else if (fogMean < .1f * clearMean) Fail("scene-stardust-under-fog", "the dust is erased, not dimmed, by a partial fog");
            }
            finally
            {
                RenderTexture.active = previous;
                foreach (var effect in effects) effect.enabled = true;
                camera.allowHDR = hdr;
                camera.targetTexture = target;
                camera.cullingMask = mask;
                camera.backgroundColor = background;
                camera.clearFlags = flags;
                camera.farClipPlane = far;
                transform.SetPositionAndRotation(position, rotation);
                RenderTexture.ReleaseTemporary(texture);
                UnityEngine.Object.DestroyImmediate(readback);
                foreach (var field in fields) UnityEngine.Object.DestroyImmediate(field);
                if (floor != null) UnityEngine.Object.DestroyImmediate(floor);
            }
        }

        static Texture2D Uniform(TextureFormat format, Color colour, List<Texture2D> owner)
        {
            var texture = new Texture2D(1, 1, format, false) { wrapMode = TextureWrapMode.Clamp };
            texture.SetPixel(0, 0, colour);
            texture.Apply();
            owner.Add(texture);
            return texture;
        }

        // A square patch of particles 4 apart, `below` under `centre`.
        static float[] DustLayout(int count, float size, Vector3 centre, float below)
        {
            var side = Mathf.RoundToInt(Mathf.Sqrt(count));
            var data = new float[count * 7];
            for (var i = 0; i < count; i++)
            {
                data[i * 7 + 0] = centre.x + ((i % side) - side / 2f) * 4f;
                data[i * 7 + 1] = centre.y - below;
                data[i * 7 + 2] = centre.z + ((i / side) - side / 2f) * 4f;
                data[i * 7 + 3] = data[i * 7 + 4] = data[i * 7 + 5] = 1f;
                data[i * 7 + 6] = size;
            }
            return data;
        }

        // CloudShader's pass 0 compiles with the flow keywords (it must #include_with_pragmas the shared include).
        static void CheckCloudKeywords()
        {
            var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/Raymarching/CloudShader.shader");
            if (shader == null) { Fail("scene-cloud-keywords", "No CloudShader.shader."); return; }
            var keywords = ShaderUtil.GetPassKeywords(shader, new PassIdentifier(0, 0), UnityEditor.Rendering.ShaderType.Fragment)
                .Select(keyword => keyword.name).ToArray();
            foreach (var name in new[] { "FLOW_GLOBAL", "FLOW_SLOPE" })
                if (!keywords.Contains(name)) Fail("scene-cloud-keywords", $"CloudShader pass 0 does not carry {name}");
        }

        static int Differing(float[] a, float[] b, float tolerance)
        {
            var count = 0;
            for (var i = 0; i < a.Length; i++)
                if (Math.Abs(a[i] - b[i]) > tolerance) count++;
            return count;
        }

        // The presenters' own Start and Update, as the game calls them; an exception is a failure that names the type.
        static void Call(object target, string method)
        {
            var info = target.GetType().GetMethod(method, Any);
            if (info == null) { Fail("scene-presenter-exception", $"{target.GetType().Name}.{method} not found"); return; }
            try { info.Invoke(target, null); }
            catch (TargetInvocationException e)
            {
                Fail("scene-presenter-exception", $"{target.GetType().Name}.{method} threw {e.InnerException?.GetType().Name}");
            }
        }
    }
}
