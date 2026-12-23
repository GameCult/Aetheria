using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;
using NUnit.Framework;
using UnityEngine;

namespace Aetheria.Thing.Tests
{
    public unsafe class ThingHostSmokeTests
    {
        private sealed class FakeAtlasSink : IThingAtlasSink
        {
            public uint TotalTexels { get; }
            public int ResetCalls { get; private set; }
            public int WriteCalls { get; private set; }
            public ulong TotalBytesWritten { get; private set; }

            public FakeAtlasSink(uint totalTexels = ThingHostController.DefaultTotalTexels)
            {
                TotalTexels = totalTexels;
            }

            public void Reset(uint totalTexels)
            {
                Assert.AreEqual(TotalTexels, totalTexels);
                ResetCalls++;
            }

            public void WriteChunk(uint dstTexelOffset, uint texelLen, byte* srcBytes, uint byteLen)
            {
                Assert.IsTrue(srcBytes != null);
                Assert.AreEqual(texelLen * ThingAtlasState.BytesPerTexel, byteLen);
                Assert.LessOrEqual((ulong)dstTexelOffset + texelLen, TotalTexels);
                WriteCalls++;
                TotalBytesWritten += byteLen;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string lpLibFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        private static string ProjectRoot => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

        private static byte[] LoadKryptonBytes()
        {
            string path = Path.Combine(Application.dataPath, "Fonts", "Krypton.ttf");
            Assert.IsTrue(File.Exists(path), $"Missing Krypton.ttf at {path}");
            return File.ReadAllBytes(path);
        }

        [Test]
        public void AbiAndStructLayout()
        {
            Assert.AreEqual(ThingNative.THING_FFI_ABI_VERSION, ThingNative.thing_ffi_abi_version());

            var dllImportMethods = typeof(ThingNative)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.GetCustomAttribute<DllImportAttribute>() != null)
                .ToArray();
            Assert.AreEqual(25, dllImportMethods.Length, "Expected exactly 25 thing_ffi entry points.");

            string dllPath = Path.Combine(Application.dataPath, "Plugins", "x86_64", "thing_ffi.dll");
            IntPtr hModule = LoadLibraryW(dllPath);
            Assert.AreNotEqual(IntPtr.Zero, hModule, $"Failed to load {dllPath}");
            foreach (var m in dllImportMethods)
            {
                IntPtr proc = GetProcAddress(hModule, m.Name);
                Assert.AreNotEqual(IntPtr.Zero, proc, $"Missing native export {m.Name} in thing_ffi.dll");
            }

            Assert.AreEqual(116, Marshal.SizeOf<ThingGpuInstance>());
            Assert.AreEqual(72, Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.gradient)).ToInt32());
            Assert.AreEqual(88, Marshal.OffsetOf<ThingGpuInstance>(nameof(ThingGpuInstance.opacity)).ToInt32());

            Assert.AreEqual(80, Marshal.SizeOf<ThingCompileError>());
            Assert.AreEqual(40, Marshal.SizeOf<ThingHostConfig>());
            Assert.AreEqual(24, Marshal.SizeOf<ThingAtlasConfig>());
            Assert.AreEqual(16, Marshal.SizeOf<ThingAtlasChunk>());
            Assert.AreEqual(48, Marshal.SizeOf<ThingAtlasDelta>());
            Assert.AreEqual(152, Marshal.SizeOf<ThingGpuFrameView>());
            Assert.AreEqual(48, Marshal.SizeOf<ThingGpuBatch>());
            Assert.AreEqual(64, Marshal.SizeOf<ThingGpuClipRect>());
            Assert.AreEqual(8, Marshal.SizeOf<ThingGradientStop>());
        }

        [Test]
        public void HlslVerbatimParity()
        {
            string shaderDir = Path.Combine(Application.dataPath, "Shaders", "Thing");
            var expected = new[]
            {
                (ThingNative.THING_SHADER_STAGE_VERTEX, ThingNative.THING_SHADER_KIND_SHARED, "hb_gpu_vertex_shared.hlsl"),
                (ThingNative.THING_SHADER_STAGE_FRAGMENT, ThingNative.THING_SHADER_KIND_SHARED, "hb_gpu_fragment_shared.hlsl"),
                (ThingNative.THING_SHADER_STAGE_FRAGMENT, ThingNative.THING_SHADER_KIND_DRAW, "hb_gpu_fragment_draw.hlsl"),
                (ThingNative.THING_SHADER_STAGE_FRAGMENT, ThingNative.THING_SHADER_KIND_PAINT, "hb_gpu_fragment_paint.hlsl"),
            };

            foreach (var (stage, kind, fileName) in expected)
            {
                string filePath = Path.Combine(shaderDir, fileName);
                Assert.IsTrue(File.Exists(filePath), $"Missing shader include {filePath}");
                byte[] diskBytes = File.ReadAllBytes(filePath);
                byte[] ffiBytes = ThingNative.GetShaderSourceBytes(stage, kind, ThingNative.THING_SHADER_LANG_HLSL);
                CollectionAssert.AreEqual(ffiBytes, diskBytes, $"{fileName} differs from thing_ffi_shader_source");
            }

            string fragShared = File.ReadAllText(Path.Combine(shaderDir, "hb_gpu_fragment_shared.hlsl"));
            StringAssert.DoesNotContain("#define HB_GPU_NO_MSAA", fragShared);
            StringAssert.Contains("#ifndef HB_GPU_UNITS_PER_EM", fragShared);

            string hostShader = File.ReadAllText(Path.Combine(shaderDir, "ThingGpuFrame.shader"));
            StringAssert.Contains("#define HB_GPU_NO_MSAA", hostShader);
            StringAssert.Contains("#define HB_GPU_UNITS_PER_EM 4", hostShader);
        }

        [Test]
        public void ContractV2WireAndThemePersistence()
        {
            var doc = ThingSmokeSurface.BuildDocument(1L);
            byte[] encoded = ThingWire.Default.EncodeSurface(doc);
            SurfaceDocument decoded = ThingWire.Default.DecodeSurface(encoded);
            Assert.AreEqual(doc.RecordKey, decoded.RecordKey);

            var sink = new FakeAtlasSink();
            using var host = new ThingHostController(sink);
            host.RegisterFace(LoadKryptonBytes(), 0u);

            var initialAccent = new ThingRgba(255, 132, 48, 255);
            host.SetThemeColors(ThingSmokeSurface.MakeThemePalette(initialAccent));
            host.AdmitSurface(doc, show: true);

            int rc1 = host.StepAndCompile(10L, 640f, 360f, 1f, 0UL, out ThingFrameView fv1, out ThingGpuFrameView gpu1, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc1);
            Assert.AreEqual(0u, fv1.diagnostics_len, "Expected zero Thing diagnostics on smoke surface.");
            Assert.GreaterOrEqual(gpu1.batches_len, 1u);

            bool foundDrawBatch = false;
            int accentIdx = -1;
            uint cachedAtlasOffset = 0u;

            for (uint bi = 0u; bi < gpu1.batches_len; bi++)
            {
                ThingGpuBatch b = gpu1.batches_ptr[bi];
                if (b.kind != ThingNative.THING_BATCH_HBGPU_DRAW || b.count == 0u)
                    continue;
                foundDrawBatch = true;
                for (uint ii = b.start; ii < b.start + b.count; ii++)
                {
                    ThingGpuInstance inst = gpu1.instances_ptr[ii];
                    if (Mathf.Abs(inst.color[0] - initialAccent.r / 255f) < 0.01f
                        && Mathf.Abs(inst.color[1] - initialAccent.g / 255f) < 0.01f
                        && Mathf.Abs(inst.color[2] - initialAccent.b / 255f) < 0.01f)
                    {
                        accentIdx = (int)ii;
                        cachedAtlasOffset = inst.atlas_offset;
                        break;
                    }
                }
            }
            Assert.IsTrue(foundDrawBatch, "Expected at least one HbGpuDraw batch.");
            Assert.GreaterOrEqual(accentIdx, 0, "Expected to locate cached PathNode HbGpuDraw instance.");

            var updatedAccent = new ThingRgba(40, 220, 120, 255);
            host.SetThemeColors(ThingSmokeSurface.MakeThemePalette(updatedAccent));

            int rc2 = host.StepAndCompile(26L, 640f, 360f, 1f, 1UL, out ThingFrameView fv2, out ThingGpuFrameView gpu2, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc2);
            Assert.AreEqual(0u, fv2.diagnostics_len);
            Assert.AreEqual(0u, gpu2.atlas_delta.chunks_len, "Theme update must not re-encode cached glyphs/paths.");
            Assert.AreEqual(gpu1.instances_len, gpu2.instances_len);

            ThingGpuInstance updatedInst = gpu2.instances_ptr[accentIdx];
            Assert.AreEqual(cachedAtlasOffset, updatedInst.atlas_offset, "Cached PathNode atlas_offset must stay unchanged.");
            Assert.AreEqual(updatedAccent.r / 255f, updatedInst.color[0], 0.005f);
            Assert.AreEqual(updatedAccent.g / 255f, updatedInst.color[1], 0.005f);
            Assert.AreEqual(updatedAccent.b / 255f, updatedInst.color[2], 0.005f);
        }

        [Test]
        public void AtlasStateAndFrameIdDriver()
        {
            // 1. Frame 1 invariants + empty-chunks full_reset handling on pure ThingAtlasState
            var pureSink = new FakeAtlasSink(1024u);
            var atlasState = new ThingAtlasState(pureSink);
            var frame1Delta = new ThingAtlasDelta
            {
                epoch = 1UL,
                frame_id = 1UL,
                chunks_len = 0u,
                staging_bytes_len = 0u,
                full_reset = 0u,
                texel_format = ThingNative.THING_ATLAS_FORMAT_RGBA32I,
            };
            atlasState.Apply(in frame1Delta);
            Assert.AreEqual(1UL, atlasState.CurrentEpoch);
            Assert.AreEqual(0u, atlasState.ResetCount);

            var emptyResetDelta = new ThingAtlasDelta
            {
                epoch = 2UL,
                frame_id = 2UL,
                chunks_len = 0u,
                staging_bytes_len = 0u,
                full_reset = 1u,
                texel_format = ThingNative.THING_ATLAS_FORMAT_RGBA32I,
            };
            atlasState.Apply(in emptyResetDelta);
            Assert.AreEqual(2UL, atlasState.CurrentEpoch);
            Assert.AreEqual(1u, atlasState.ResetCount);
            Assert.AreEqual(1, pureSink.ResetCalls);

            // 2. ThingHostController monotonic frame_id advancement across THING_ERR_COMPILE
            var tightSink = new FakeAtlasSink(16384u);
            using var host = new ThingHostController(
                tightSink,
                persistentTexels: 12288u,
                resetWatermarkTexels: 512u);
            host.RegisterFace(LoadKryptonBytes(), 0u);
            host.SetThemeColors(ThingSmokeSurface.MakeThemePalette(new ThingRgba(255, 132, 48, 255)));
            host.AdmitSurface(ThingSmokeSurface.BuildDocument(1L), show: true);

            // Frame 1 (frame_id=1, completed=0): Frame 1 has epoch==1, full_reset==0, and exceeds watermark=64
            int rc1 = host.StepAndCompile(10L, 640f, 360f, 1f, 0UL, out _, out ThingGpuFrameView gpu1, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc1);
            Assert.AreEqual(1UL, gpu1.atlas_epoch);
            Assert.AreEqual(1UL, gpu1.atlas_delta.epoch);
            Assert.AreEqual(0u, gpu1.atlas_delta.full_reset);
            Assert.AreEqual(2UL, host.NextFrameId);

            // Frame 2 (frame_id=2, completed=0): watermark tripped so PendingReset rejects with THING_ERR_COMPILE
            int rc2 = host.StepAndCompile(20L, 640f, 360f, 1f, 0UL, out _, out _, out ThingCompileError err2);
            Assert.AreEqual(ThingNative.THING_ERR_COMPILE, rc2);
            Assert.AreEqual(ThingNative.THING_COMPILE_ERR_RESET_PENDING, err2.kind);
            Assert.AreEqual(3UL, host.NextFrameId, "frame_id must advance monotonically even on THING_ERR_COMPILE.");

            // Frame 3 (frame_id=3, completed=1): retiring frame 1 completed -> reset succeeds cleanly on epoch 2
            int rc3 = host.StepAndCompile(30L, 640f, 360f, 1f, 1UL, out _, out ThingGpuFrameView gpu3, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc3);
            Assert.AreEqual(2UL, gpu3.atlas_epoch);
            Assert.AreEqual(1u, gpu3.atlas_delta.full_reset);
            Assert.AreEqual(4UL, host.NextFrameId);
        }

        [Test]
        public void EmptyFrameFenceAndClampedCompletedDriver()
        {
            // 1. ThingFrameCompletionTracker waits for prior GPU fence before advancing across empty frames
            var tracker = new ThingFrameCompletionTracker();
            tracker.RecordEmptyFrame(1UL);
            Assert.AreEqual(1UL, tracker.CompletedFrameId);

            tracker.RecordSubmittedFence(2UL, default);
            tracker.RecordEmptyFrame(3UL);
            Assert.AreEqual(1UL, tracker.Poll(_ => false), "Empty frame 3 must not retire in-flight frame 2.");
            Assert.AreEqual(3UL, tracker.Poll(_ => true), "Once frame 2 fence passes, empty frame 3 also completes.");

            // 2. Empty-frame completion after PendingReset + clamped completedFrameId > frameId
            var sink = new FakeAtlasSink(16384u);
            using var host = new ThingHostController(
                sink,
                persistentTexels: 12288u,
                resetWatermarkTexels: 512u);
            host.RegisterFace(LoadKryptonBytes(), 0u);
            host.SetThemeColors(ThingSmokeSurface.MakeThemePalette(new ThingRgba(255, 132, 48, 255)));
            host.AdmitSurface(ThingSmokeSurface.BuildDocument(1L), show: true);

            // Frame 1 draws smoke surface (arms PendingReset at watermark=512)
            int rc1 = host.StepAndCompile(10L, 640f, 360f, 1f, 0UL, out _, out ThingGpuFrameView gpu1, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc1);
            Assert.Greater(gpu1.batches_len, 0u);
            var hostTracker = new ThingFrameCompletionTracker();
            hostTracker.RecordSubmittedFence(host.LastSubmittedFrameId, default);

            // Frame 2 with completed=0 hits RESET_PENDING; NextFrameId advances to 3
            int rc2 = host.StepAndCompile(20L, 640f, 360f, 1f, 0UL, out _, out _, out ThingCompileError err2);
            Assert.AreEqual(ThingNative.THING_ERR_COMPILE, rc2);
            Assert.AreEqual(ThingNative.THING_COMPILE_ERR_RESET_PENDING, err2.kind);
            Assert.AreEqual(3UL, host.NextFrameId);

            // Retire frame 1 fence and switch to an empty surface (batches_len == 0)
            ulong completed = hostTracker.Poll(_ => true);
            Assert.AreEqual(1UL, completed);

            var emptySurface = ProviderSurface.Define(
                ThingSmokeSurface.ProviderId,
                "empty",
                1L,
                "Empty",
                ui => ui.Box(_ => { }, new LayoutStyle()),
                ThingWire.Default);
            host.AdmitSurface(emptySurface.Document, show: true);

            // Frame 3 compiles empty surface cleanly (epoch=2, full_reset=1, batches_len=0)
            int rc3 = host.StepAndCompile(30L, 640f, 360f, 1f, completed, out _, out ThingGpuFrameView gpu3, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc3);
            Assert.AreEqual(2UL, gpu3.atlas_epoch);
            Assert.AreEqual(1u, gpu3.atlas_delta.full_reset);
            Assert.AreEqual(0u, gpu3.batches_len);
            hostTracker.RecordEmptyFrame(host.LastSubmittedFrameId);
            Assert.AreEqual(3UL, hostTracker.CompletedFrameId, "Empty frame must immediately advance completion.");

            // 3. Clamped completed_frame_id when caller passes completedFrameId > NextFrameId
            int rc4 = host.StepAndCompile(40L, 640f, 360f, 1f, 99999UL, out _, out _, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc4);
            Assert.AreEqual(4UL, host.CompletedFrameId, "CompileGpu must clamp completedFrameId to frameId.");
        }
    }
}
