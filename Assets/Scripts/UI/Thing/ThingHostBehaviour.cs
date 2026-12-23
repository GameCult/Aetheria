using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
#if UNITY_EDITOR
using UnityEditor;
#endif

[assembly: InternalsVisibleTo("Aetheria.Thing.Tests")]

namespace Aetheria.Thing
{
    public readonly struct ThingThemeColorEntry
    {
        public readonly string Name;
        public readonly ThingRgba Color;

        public ThingThemeColorEntry(string name, ThingRgba color)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Color = color;
        }
    }

    /// <summary>
    /// Pure C# Thing ABI v2 host controller managing ThingHost lifetime, monotonic frame_id progression
    /// (even across THING_ERR_COMPILE), completed_frame_id, and ThingAtlasState sync.
    /// </summary>
    public sealed unsafe class ThingHostController : IDisposable
    {
        public const uint DefaultTotalTexels = 262_144u;
        public const uint DefaultPersistentTexels = 196_608u;
        public const uint DefaultResetWatermarkTexels = 163_840u;

        private readonly IThingAtlasSink _atlasSink;
        private ThingHostHandle* _host;
        private bool _disposed;

        public ThingHostController(
            IThingAtlasSink atlasSink,
            string clientName = "aetheria.unity",
            uint timeoutMs = 5000u,
            uint persistentTexels = DefaultPersistentTexels,
            uint resetWatermarkTexels = DefaultResetWatermarkTexels)
        {
            _atlasSink = atlasSink ?? throw new ArgumentNullException(nameof(atlasSink));
            AtlasState = new ThingAtlasState(_atlasSink);

            byte[] clientBytes = string.IsNullOrEmpty(clientName)
                ? Array.Empty<byte>()
                : Encoding.UTF8.GetBytes(clientName);

            fixed (byte* clientPtr = clientBytes)
            {
                var cfg = new ThingHostConfig
                {
                    client_ptr = clientBytes.Length > 0 ? clientPtr : null,
                    client_len = (uint)clientBytes.Length,
                    timeout_ms = timeoutMs,
                    atlas = new ThingAtlasConfig
                    {
                        total_texels = _atlasSink.TotalTexels,
                        persistent_texels = persistentTexels,
                        reset_watermark_texels = resetWatermarkTexels,
                        layout = ThingNative.THING_ATLAS_LAYOUT_LINEAR,
                        tex2d_width = 0u,
                        texel_format = ThingNative.THING_ATLAS_FORMAT_RGBA32I,
                    }
                };

                ThingHostHandle* created = null;
                int rc = ThingNative.thing_host_create(&cfg, &created);
                if (rc != ThingNative.THING_OK || created == null)
                    throw new InvalidOperationException($"thing_host_create failed with status {rc}");

                _host = created;
            }
        }

        public ThingHostHandle* RawHost => _host;
        public ThingAtlasState AtlasState { get; }
        public ulong NextFrameId { get; private set; } = 1UL;
        public ulong LastSubmittedFrameId { get; private set; }
        public ulong CompletedFrameId { get; private set; }
        public uint PrimaryFaceId { get; private set; }
        public uint PrimaryFontId { get; private set; }
        public bool HasRegisteredFont { get; private set; }

        public (uint faceId, uint fontId) RegisterFace(byte[] fontBytes, uint faceIndex = 0u)
        {
            ThrowIfDisposed();
            if (fontBytes == null || fontBytes.Length == 0)
                throw new ArgumentException("Font bytes must be non-empty.", nameof(fontBytes));

            uint faceId = 0u;
            uint fontId = 0u;
            fixed (byte* ptr = fontBytes)
            {
                int rc = ThingNative.thing_host_register_face(_host, ptr, (uint)fontBytes.Length, faceIndex, &faceId, &fontId);
                ThrowOnFfiError(rc, nameof(ThingNative.thing_host_register_face));
            }

            if (!HasRegisteredFont)
            {
                PrimaryFaceId = faceId;
                PrimaryFontId = fontId;
                HasRegisteredFont = true;
            }
            return (faceId, fontId);
        }

        public void SetThemeColors(IReadOnlyList<ThingThemeColorEntry> colors, float scrollbar = -1f)
        {
            ThrowIfDisposed();
            if (colors == null || colors.Count == 0)
            {
                int rcEmpty = ThingNative.thing_host_set_theme(_host, null, 0u, null, 0u, scrollbar);
                ThrowOnFfiError(rcEmpty, nameof(ThingNative.thing_host_set_theme));
                return;
            }

            var pinnedNames = new GCHandle[colors.Count];
            var nativeColors = new ThingThemeColor[colors.Count];
            try
            {
                for (int i = 0; i < colors.Count; i++)
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(colors[i].Name);
                    pinnedNames[i] = GCHandle.Alloc(utf8, GCHandleType.Pinned);
                    nativeColors[i] = new ThingThemeColor
                    {
                        name_ptr = (byte*)pinnedNames[i].AddrOfPinnedObject(),
                        name_len = (uint)utf8.Length,
                        color = colors[i].Color,
                    };
                }

                fixed (ThingThemeColor* colorsPtr = nativeColors)
                {
                    int rc = ThingNative.thing_host_set_theme(_host, colorsPtr, (uint)nativeColors.Length, null, 0u, scrollbar);
                    ThrowOnFfiError(rc, nameof(ThingNative.thing_host_set_theme));
                }
            }
            finally
            {
                for (int i = 0; i < pinnedNames.Length; i++)
                {
                    if (pinnedNames[i].IsAllocated)
                        pinnedNames[i].Free();
                }
            }
        }

        public void AdmitSurface(SurfaceDocument document, bool show = true, string storedAt = "2026-01-01T00:00:00Z")
        {
            ThrowIfDisposed();
            if (document == null) throw new ArgumentNullException(nameof(document));

            byte[] payload = ThingWire.Default.EncodeSurface(document);
            AdmitContract(document.ProviderId, "gamecult.thing.surface", document.RecordKey, payload, storedAt);

            if (show)
                ShowSurface(document.ProviderId, document.RecordKey);
        }

        public void AdmitResult(string providerId, string recordKey, byte[] payload, string storedAt = "2026-01-01T00:00:00Z")
        {
            ThrowIfDisposed();
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            AdmitContract(providerId, "gamecult.thing.command_result.v1", recordKey, payload, storedAt);
        }

        private void AdmitContract(string providerId, string schema, string recordKey, byte[] payload, string storedAt)
        {
            byte[] providerBytes = Encoding.UTF8.GetBytes(providerId ?? throw new ArgumentNullException(nameof(providerId)));
            byte[] schemaBytes = Encoding.UTF8.GetBytes(schema ?? throw new ArgumentNullException(nameof(schema)));
            byte[] keyBytes = Encoding.UTF8.GetBytes(recordKey ?? throw new ArgumentNullException(nameof(recordKey)));
            byte[] storedAtBytes = Encoding.UTF8.GetBytes(storedAt ?? "2026-01-01T00:00:00Z");

            fixed (byte* providerPtr = providerBytes)
            fixed (byte* schemaPtr = schemaBytes)
            fixed (byte* keyPtr = keyBytes)
            fixed (byte* payloadPtr = payload)
            fixed (byte* storedAtPtr = storedAtBytes)
            {
                int rc = ThingNative.thing_host_admit_contract(
                    _host,
                    providerPtr, (uint)providerBytes.Length,
                    schemaPtr, (uint)schemaBytes.Length,
                    keyPtr, (uint)keyBytes.Length,
                    payloadPtr, (uint)payload.Length,
                    storedAtPtr, (uint)storedAtBytes.Length);
                ThrowOnFfiError(rc, nameof(ThingNative.thing_host_admit_contract));
            }
        }

        public void ShowSurface(string providerId, string recordKey)
        {
            ThrowIfDisposed();
            byte[] providerBytes = Encoding.UTF8.GetBytes(providerId ?? throw new ArgumentNullException(nameof(providerId)));
            byte[] keyBytes = Encoding.UTF8.GetBytes(recordKey ?? throw new ArgumentNullException(nameof(recordKey)));

            fixed (byte* providerPtr = providerBytes)
            fixed (byte* keyPtr = keyBytes)
            {
                int rc = ThingNative.thing_host_show_surface(
                    _host,
                    providerPtr, (uint)providerBytes.Length,
                    keyPtr, (uint)keyBytes.Length);
                ThrowOnFfiError(rc, nameof(ThingNative.thing_host_show_surface));
            }
        }

        public void PushInput(in ThingInput input)
        {
            ThrowIfDisposed();
            ThingInput copy = input;
            int rc = ThingNative.thing_host_push_input(_host, &copy);
            ThrowOnFfiError(rc, nameof(ThingNative.thing_host_push_input));
        }

        public void PushTextInput(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            ThrowIfDisposed();
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            fixed (byte* ptr = utf8)
            {
                var input = new ThingInput
                {
                    kind = ThingNative.THING_INPUT_TEXT,
                    text_ptr = ptr,
                    text_len = (uint)utf8.Length,
                };
                int rc = ThingNative.thing_host_push_input(_host, &input);
                ThrowOnFfiError(rc, nameof(ThingNative.thing_host_push_input));
            }
        }

        public void Step(long nowMs, float viewportW, float viewportH, float scale, out ThingFrameView frameView)
        {
            ThrowIfDisposed();
            ThingFrameView* ptr = null;
            int rc = ThingNative.thing_host_step(_host, nowMs, viewportW, viewportH, scale, &ptr);
            ThrowOnFfiError(rc, nameof(ThingNative.thing_host_step));
            frameView = ptr != null ? *ptr : default;
        }

        /// <summary>
        /// Compiles the last stepped RenderIr. Always advances <see cref="NextFrameId"/> monotonically,
        /// even when thing_host_compile_gpu returns THING_ERR_COMPILE (e.g. ResetPending).
        /// </summary>
        public int CompileGpu(ulong completedFrameId, out ThingGpuFrameView gpuFrame, out ThingCompileError compileError)
        {
            ThrowIfDisposed();
            ulong frameId = NextFrameId;
            NextFrameId++;

            ulong monotonicCompleted = completedFrameId < CompletedFrameId ? CompletedFrameId : completedFrameId;
            monotonicCompleted = Math.Min(monotonicCompleted, frameId);
            CompletedFrameId = monotonicCompleted;

            ThingGpuFrameView* outGpu = null;
            ThingCompileError err = default;
            int rc = ThingNative.thing_host_compile_gpu(_host, frameId, monotonicCompleted, &outGpu, &err);
            compileError = err;

            if (rc == ThingNative.THING_OK && outGpu != null)
            {
                LastSubmittedFrameId = frameId;
                gpuFrame = *outGpu;
                AtlasState.Apply(in gpuFrame.atlas_delta);
                return rc;
            }

            gpuFrame = default;
            return rc;
        }

        public int StepAndCompile(
            long nowMs,
            float viewportW,
            float viewportH,
            float scale,
            ulong completedFrameId,
            out ThingFrameView frameView,
            out ThingGpuFrameView gpuFrame,
            out ThingCompileError compileError)
        {
            Step(nowMs, viewportW, viewportH, scale, out frameView);
            return CompileGpu(completedFrameId, out gpuFrame, out compileError);
        }

        public int StepAndCompile(
            long nowMs,
            float viewportW,
            float viewportH,
            float scale,
            out ThingGpuFrameView gpuFrame,
            out ThingCompileError compileError)
        {
            Step(nowMs, viewportW, viewportH, scale, out _);
            return CompileGpu(CompletedFrameId, out gpuFrame, out compileError);
        }

        public string GetLastError() => ThingNative.GetLastError(_host);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_host != null)
            {
                ThingNative.thing_host_destroy(_host);
                _host = null;
            }
            GC.SuppressFinalize(this);
        }

        ~ThingHostController()
        {
            if (_host != null)
            {
                ThingNative.thing_host_destroy(_host);
                _host = null;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed || _host == null)
                throw new ObjectDisposedException(nameof(ThingHostController));
        }

        private void ThrowOnFfiError(int status, string callName)
        {
            if (status == ThingNative.THING_OK) return;
            string detail = ThingNative.GetLastError(_host);
            throw new InvalidOperationException($"{callName} failed ({status}): {detail}");
        }
    }

    /// <summary>
    /// Tracks submitted GPU fences alongside empty (zero-draw) frames so completed_frame_id
    /// never deadlocks across ResetPending when a frame emits batches_len == 0.
    /// </summary>
    public sealed class ThingFrameCompletionTracker
    {
        private readonly struct PendingEntry
        {
            public readonly ulong FrameId;
            public readonly bool HasFence;
            public readonly GraphicsFence Fence;

            public PendingEntry(ulong frameId, bool hasFence, GraphicsFence fence)
            {
                FrameId = frameId;
                HasFence = hasFence;
                Fence = fence;
            }
        }

        private readonly Queue<PendingEntry> _pending = new();

        public ulong CompletedFrameId { get; private set; }
        public int PendingCount => _pending.Count;

        public void RecordSubmittedFence(ulong frameId, GraphicsFence fence)
        {
            if (frameId == 0UL) return;
            _pending.Enqueue(new PendingEntry(frameId, true, fence));
        }

        public void RecordEmptyFrame(ulong frameId)
        {
            if (frameId == 0UL) return;
            if (_pending.Count == 0)
            {
                if (frameId > CompletedFrameId)
                    CompletedFrameId = frameId;
                return;
            }
            _pending.Enqueue(new PendingEntry(frameId, false, default));
        }

        public ulong Poll(Func<GraphicsFence, bool> isPassed = null)
        {
            isPassed ??= (f => f.passed);
            while (_pending.Count > 0)
            {
                var head = _pending.Peek();
                if (head.HasFence && !isPassed(head.Fence))
                    break;
                _pending.Dequeue();
                if (head.FrameId > CompletedFrameId)
                    CompletedFrameId = head.FrameId;
            }
            return CompletedFrameId;
        }

        public void Reset()
        {
            _pending.Clear();
            CompletedFrameId = 0UL;
        }
    }

    /// <summary>
    /// Built-in RP MonoBehaviour host driving <see cref="ThingHostController"/>,
    /// <see cref="UnityThingAtlasSink"/>, Camera CommandBuffer.DrawProcedural emission, and UnityEngine.InputSystem forwarding.
    /// </summary>
    public sealed class ThingHostBehaviour : MonoBehaviour
    {
        private static readonly int AtlasBufferId = Shader.PropertyToID("hb_gpu_atlas");
        private static readonly int InstancesBufferId = Shader.PropertyToID("_Instances");
        private static readonly int ClipsBufferId = Shader.PropertyToID("_Clips");
        private static readonly int StopsBufferId = Shader.PropertyToID("_Stops");
        private static readonly int ViewportSizeId = Shader.PropertyToID("_ViewportSize");
        private static readonly int ViewportPhysicalSizeId = Shader.PropertyToID("_ViewportPhysicalSize");
        private static readonly int BatchStartId = Shader.PropertyToID("_BatchStart");
        private static readonly int HasClipId = Shader.PropertyToID("_HasClip");
        private static readonly int ClipIdId = Shader.PropertyToID("_ClipId");

        private const int InstanceStride = 116;
        private const int ClipStride = 64;
        private const int StopStride = 8;

        [SerializeField] private Shader _gpuFrameShader;
        [SerializeField] private Font _kryptonFont;
        [SerializeField, HideInInspector] private byte[] _cachedFontBytes;
        [SerializeField] private Camera _targetCamera;
        [SerializeField] private float _uiScale = 1f;

        private UnityThingAtlasSink _atlasSink;
        private ThingHostController _controller;
        private Material _material;
        private MaterialPropertyBlock _props;
        private CommandBuffer _cmd;
        private Camera _attachedCamera;

        private GraphicsBuffer _instanceBuffer;
        private GraphicsBuffer _clipBuffer;
        private GraphicsBuffer _stopBuffer;

        private readonly ThingFrameCompletionTracker _completionTracker = new();
        private readonly List<byte[]> _outboundCopy = new();
        private uint _currentModifiers;
        private bool _warnedUnsupportedBatch;
        private bool _warnedBlurredPaintShadow;
        private Keyboard _subscribedKeyboard;

        public ThingHostController Controller => _controller;
        public bool IsReady => _controller != null;
        public bool WantsPointer { get; private set; }
        public event Action<byte[]> OutboundCommand;

#if UNITY_EDITOR
        void OnValidate()
        {
            CacheFontBytesInEditor();
        }

        private void CacheFontBytesInEditor()
        {
            string path = _kryptonFont != null ? AssetDatabase.GetAssetPath(_kryptonFont) : "Assets/Fonts/Krypton.ttf";
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                _cachedFontBytes = File.ReadAllBytes(path);
            }
        }
#endif

        void OnEnable()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return;

            EnsureInitialized();
            AttachCommandBuffer(ResolveTargetCamera());
            HookTextInput(true);
        }

        void OnDisable()
        {
            HookTextInput(false);
            ReleaseResources();
        }

        void OnDestroy()
        {
            HookTextInput(false);
            ReleaseResources();
        }

        public void AdmitSurface(SurfaceDocument document, bool show = true)
        {
            EnsureInitialized();
            _controller?.AdmitSurface(document, show);
        }

        public void AdmitResult(string providerId, string recordKey, byte[] payload)
        {
            _controller?.AdmitResult(providerId, recordKey, payload);
        }

        public void UpdateThemeColors(IReadOnlyList<ThingThemeColorEntry> colors)
        {
            EnsureInitialized();
            _controller?.SetThemeColors(colors);
        }

        void Update()
        {
            if (_controller == null) return;
            HookTextInput(true);
            ForwardInputSystem();
        }

        void LateUpdate()
        {
            if (_controller == null || _material == null) return;

            Camera targetCam = ResolveTargetCamera();
            AttachCommandBuffer(targetCam);
            if (targetCam == null)
            {
                _cmd?.Clear();
                return;
            }

            ulong fenceCompleted = _completionTracker.Poll();

            int targetW = Mathf.Max(1, targetCam.pixelWidth);
            int targetH = Mathf.Max(1, targetCam.pixelHeight);
            float scale = Mathf.Max(0.25f, _uiScale);
            float logicalW = targetW / scale;
            float logicalH = targetH / scale;
            long nowMs = (long)(Time.unscaledTimeAsDouble * 1000.0);

            ulong fallbackLag = _controller.LastSubmittedFrameId > 3UL ? _controller.LastSubmittedFrameId - 3UL : 0UL;
            ulong completed = SystemInfo.supportsGraphicsFence
                ? fenceCompleted
                : Math.Max(fenceCompleted, fallbackLag);

            StepCompileAndDispatch(nowMs, logicalW, logicalH, scale, targetW, targetH, completed, renderGpu: true, out _, out _, out _);
        }

        internal void AttachControllerForTest(ThingHostController controller)
        {
            _controller = controller;
        }

        internal int StepCompileAndDispatch(
            long nowMs,
            float logicalW,
            float logicalH,
            float scale,
            int targetW,
            int targetH,
            ulong completed,
            bool renderGpu,
            out ThingFrameView frameView,
            out ThingGpuFrameView gpu,
            out ThingCompileError compileError)
        {
            _controller.Step(nowMs, logicalW, logicalH, scale, out frameView);
            WantsPointer = frameView.wants_pointer != 0u;

            if (frameView.diagnostics_len > 0u)
                LogDiagnostics(in frameView);

            CopyOutbound(in frameView);

            int rc = _controller.CompileGpu(completed, out gpu, out compileError);
            if (rc != ThingNative.THING_OK)
            {
                DispatchOutboundCommands();
                if (rc == ThingNative.THING_ERR_COMPILE && compileError.kind == ThingNative.THING_COMPILE_ERR_RESET_PENDING)
                    return rc;

                Debug.LogWarning($"Thing compile returned {rc} (kind={compileError.kind}): {_controller.GetLastError()}", this);
                return rc;
            }

            if (renderGpu)
                RenderGpuFrame(in gpu, targetW, targetH, logicalW, logicalH, scale);

            DispatchOutboundCommands();
            return rc;
        }

        private void DispatchOutboundCommands()
        {
            if (_outboundCopy.Count == 0)
                return;

            byte[][] snapshot = _outboundCopy.ToArray();
            _outboundCopy.Clear();
            Action<byte[]> handler = OutboundCommand;
            if (handler != null)
            {
                for (int i = 0; i < snapshot.Length; i++)
                    handler(snapshot[i]);
            }
        }

        private unsafe void RenderGpuFrame(
            in ThingGpuFrameView gpu,
            int targetW,
            int targetH,
            float logicalW,
            float logicalH,
            float scale)
        {
            _cmd.Clear();

            if (gpu.batches_len == 0u || gpu.instances_len == 0u)
            {
                _completionTracker.RecordEmptyFrame(_controller.LastSubmittedFrameId);
                return;
            }

            EnsureStructuredBuffer(ref _instanceBuffer, (int)gpu.instances_len, InstanceStride);
            EnsureStructuredBuffer(ref _clipBuffer, Mathf.Max(1, (int)gpu.clips_len), ClipStride);
            EnsureStructuredBuffer(ref _stopBuffer, Mathf.Max(1, (int)gpu.stops_len), StopStride);

            UploadRawBytes(_instanceBuffer, gpu.instances_ptr, (int)gpu.instances_len * InstanceStride);
            if (gpu.clips_len > 0u && gpu.clips_ptr != null)
                UploadRawBytes(_clipBuffer, gpu.clips_ptr, (int)gpu.clips_len * ClipStride);
            if (gpu.stops_len > 0u && gpu.stops_ptr != null)
                UploadRawBytes(_stopBuffer, gpu.stops_ptr, (int)gpu.stops_len * StopStride);

            _material.SetBuffer(AtlasBufferId, _atlasSink.BufferHandle);
            _material.SetBuffer(InstancesBufferId, _instanceBuffer);
            _material.SetBuffer(ClipsBufferId, _clipBuffer);
            _material.SetBuffer(StopsBufferId, _stopBuffer);
            _material.SetVector(ViewportSizeId, new Vector4(logicalW, logicalH, 1f / logicalW, 1f / logicalH));
            _material.SetVector(ViewportPhysicalSizeId, new Vector4(targetW, targetH, 1f / targetW, 1f / targetH));

            bool submittedDraw = false;
            for (uint bi = 0u; bi < gpu.batches_len; bi++)
            {
                ThingGpuBatch batch = gpu.batches_ptr[bi];
                if (batch.count == 0u)
                    continue;

                if (batch.kind == ThingNative.THING_BATCH_IMAGE || batch.kind == ThingNative.THING_BATCH_EMBED)
                {
                    if (!_warnedUnsupportedBatch)
                    {
                        _warnedUnsupportedBatch = true;
                        Debug.LogWarning($"Thing Cut 1 skips batch kind {batch.kind} (Image/Embed deferred).", this);
                    }
                    continue;
                }

                int passIndex;
                if (batch.kind == ThingNative.THING_BATCH_SOLID_RECT || batch.kind == ThingNative.THING_BATCH_GRADIENT_RECT)
                {
                    passIndex = 0;
                }
                else if (batch.kind == ThingNative.THING_BATCH_HBGPU_DRAW)
                {
                    passIndex = 1;
                }
                else if (batch.kind == ThingNative.THING_BATCH_HBGPU_PAINT)
                {
                    passIndex = 2;
                    CheckBlurredPaintShadow(in gpu, in batch);
                }
                else
                {
                    continue;
                }

                bool hasScissor = batch.has_scissor != 0u;
                if (hasScissor)
                {
                    float sx = batch.scissor.x * scale;
                    float sy = targetH - (batch.scissor.y + batch.scissor.h) * scale;
                    float sw = batch.scissor.w * scale;
                    float sh = batch.scissor.h * scale;
                    float x0 = Mathf.Clamp(sx, 0f, targetW);
                    float y0 = Mathf.Clamp(sy, 0f, targetH);
                    float x1 = Mathf.Clamp(sx + sw, 0f, targetW);
                    float y1 = Mathf.Clamp(sy + sh, 0f, targetH);
                    if (x1 <= x0 || y1 <= y0)
                        continue;

                    _cmd.EnableScissorRect(new Rect(x0, y0, x1 - x0, y1 - y0));
                }

                _props.Clear();
                _props.SetInteger(BatchStartId, (int)batch.start);
                _props.SetInteger(HasClipId, (int)batch.has_clip);
                _props.SetInteger(ClipIdId, (int)batch.clip_id);

                _cmd.DrawProcedural(Matrix4x4.identity, _material, passIndex, MeshTopology.Triangles, 6, (int)batch.count, _props);
                submittedDraw = true;

                if (hasScissor)
                    _cmd.DisableScissorRect();
            }

            if (!submittedDraw)
            {
                _completionTracker.RecordEmptyFrame(_controller.LastSubmittedFrameId);
                return;
            }

            if (SystemInfo.supportsGraphicsFence)
            {
                var fence = _cmd.CreateGraphicsFence(GraphicsFenceType.AsyncQueueSynchronisation, SynchronisationStageFlags.AllGPUOperations);
                _completionTracker.RecordSubmittedFence(_controller.LastSubmittedFrameId, fence);
            }
        }

        private Camera ResolveTargetCamera()
        {
            if (_targetCamera != null && _targetCamera.isActiveAndEnabled)
                return _targetCamera;

            var main = Camera.main;
            if (main != null && main.isActiveAndEnabled)
                return main;

            var selfCam = GetComponent<Camera>();
            if (selfCam != null && selfCam.isActiveAndEnabled)
                return selfCam;

            Camera best = null;
            float bestDepth = float.NegativeInfinity;
            var all = Camera.allCameras;
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i];
                if (c != null && c.isActiveAndEnabled && c.depth >= bestDepth)
                {
                    best = c;
                    bestDepth = c.depth;
                }
            }
            return best;
        }

        private void AttachCommandBuffer(Camera targetCam)
        {
            if (_attachedCamera == targetCam)
                return;

            DetachCommandBuffer();
            if (targetCam != null && _cmd != null)
            {
                targetCam.AddCommandBuffer(CameraEvent.AfterEverything, _cmd);
                _attachedCamera = targetCam;
            }
        }

        private void DetachCommandBuffer()
        {
            if (_attachedCamera != null && _cmd != null)
            {
                _attachedCamera.RemoveCommandBuffer(CameraEvent.AfterEverything, _cmd);
            }
            _attachedCamera = null;
        }

        private unsafe void CheckBlurredPaintShadow(in ThingGpuFrameView gpu, in ThingGpuBatch batch)
        {
            if (_warnedBlurredPaintShadow || gpu.instances_ptr == null)
                return;

            uint end = batch.start + batch.count;
            for (uint i = batch.start; i < end && i < gpu.instances_len; i++)
            {
                ThingGpuInstance inst = gpu.instances_ptr[i];
                if ((inst.flags & ThingNative.THING_GPU_INSTANCE_FLAG_SHADOW) != 0u && inst.shadow_blur_px > 0f)
                {
                    _warnedBlurredPaintShadow = true;
                    Debug.LogWarning("Thing Cut 1 skips blurred HbGpuPaint shadows (blur_px > 0 deferred).", this);
                    return;
                }
            }
        }

        private void EnsureInitialized()
        {
            if (_controller != null)
                return;

            if (_gpuFrameShader == null)
                _gpuFrameShader = Shader.Find("Aetheria/Thing/GpuFrame");
            if (_gpuFrameShader == null)
                throw new InvalidOperationException("Missing shader 'Aetheria/Thing/GpuFrame'.");

            _material = new Material(_gpuFrameShader) { hideFlags = HideFlags.HideAndDontSave };
            _props = new MaterialPropertyBlock();
            _cmd = new CommandBuffer { name = "ThingGpuFrame" };

            _atlasSink = new UnityThingAtlasSink(ThingHostController.DefaultTotalTexels);
            _controller = new ThingHostController(_atlasSink);

            byte[] fontBytes = ResolveKryptonBytes();
            _controller.RegisterFace(fontBytes, 0u);
        }

        private byte[] ResolveKryptonBytes()
        {
            if (_cachedFontBytes != null && _cachedFontBytes.Length > 0)
                return _cachedFontBytes;

#if UNITY_EDITOR
            CacheFontBytesInEditor();
            if (_cachedFontBytes != null && _cachedFontBytes.Length > 0)
                return _cachedFontBytes;
#endif
            string fallbackPath = Path.Combine(Application.dataPath, "Fonts", "Krypton.ttf");
            if (File.Exists(fallbackPath))
            {
                _cachedFontBytes = File.ReadAllBytes(fallbackPath);
                return _cachedFontBytes;
            }

            throw new FileNotFoundException("Could not load Krypton.ttf bytes for ThingHostBehaviour.", fallbackPath);
        }

        private void HookTextInput(bool hook)
        {
            if (!hook)
            {
                if (_subscribedKeyboard != null)
                {
                    _subscribedKeyboard.onTextInput -= OnTextInput;
                    _subscribedKeyboard = null;
                }
                return;
            }

            var current = Keyboard.current;
            if (_subscribedKeyboard == current)
                return;

            if (_subscribedKeyboard != null)
            {
                _subscribedKeyboard.onTextInput -= OnTextInput;
                _subscribedKeyboard = null;
            }

            if (current != null)
            {
                current.onTextInput += OnTextInput;
                _subscribedKeyboard = current;
            }
        }

        private void OnTextInput(char ch)
        {
            if (_controller == null || char.IsControl(ch))
                return;
            _controller.PushTextInput(ch.ToString());
        }

        private void ForwardInputSystem()
        {
            float scale = Mathf.Max(0.25f, _uiScale);
            float targetH = Mathf.Max(1, _attachedCamera != null ? _attachedCamera.pixelHeight : Screen.height);

            var kb = Keyboard.current;
            _currentModifiers = 0u;
            if (kb != null)
            {
                if (kb.shiftKey.isPressed) _currentModifiers |= ThingNative.THING_MOD_SHIFT;
                if (kb.ctrlKey.isPressed) _currentModifiers |= ThingNative.THING_MOD_CTRL;
                if (kb.altKey.isPressed) _currentModifiers |= ThingNative.THING_MOD_ALT;
                if (kb.leftMetaKey.isPressed || kb.rightMetaKey.isPressed) _currentModifiers |= ThingNative.THING_MOD_META;

                ForwardSpecialKey(kb.enterKey, ThingNative.THING_KEY_ENTER);
                ForwardSpecialKey(kb.numpadEnterKey, ThingNative.THING_KEY_ENTER);
                ForwardSpecialKey(kb.tabKey, ThingNative.THING_KEY_TAB);
                ForwardSpecialKey(kb.backspaceKey, ThingNative.THING_KEY_BACKSPACE);
                ForwardSpecialKey(kb.deleteKey, ThingNative.THING_KEY_DELETE);
                ForwardSpecialKey(kb.escapeKey, ThingNative.THING_KEY_ESCAPE);
                ForwardSpecialKey(kb.leftArrowKey, ThingNative.THING_KEY_LEFT);
                ForwardSpecialKey(kb.rightArrowKey, ThingNative.THING_KEY_RIGHT);
                ForwardSpecialKey(kb.upArrowKey, ThingNative.THING_KEY_UP);
                ForwardSpecialKey(kb.downArrowKey, ThingNative.THING_KEY_DOWN);
                ForwardSpecialKey(kb.homeKey, ThingNative.THING_KEY_HOME);
                ForwardSpecialKey(kb.endKey, ThingNative.THING_KEY_END);
                ForwardSpecialKey(kb.pageUpKey, ThingNative.THING_KEY_PAGE_UP);
                ForwardSpecialKey(kb.pageDownKey, ThingNative.THING_KEY_PAGE_DOWN);
                ForwardSpecialKey(kb.insertKey, ThingNative.THING_KEY_INSERT);
            }

            var mouse = Mouse.current;
            if (mouse != null)
            {
                Vector2 raw = mouse.position.ReadValue();
                float lx = raw.x / scale;
                float ly = (targetH - raw.y) / scale;

                if (mouse.delta.ReadValue().sqrMagnitude > 0f)
                {
                    _controller.PushInput(new ThingInput
                    {
                        kind = ThingNative.THING_INPUT_POINTER_MOVE,
                        x = lx,
                        y = ly,
                        modifiers = _currentModifiers,
                    });
                }

                ForwardMouseButton(mouse.leftButton, ThingNative.THING_BUTTON_PRIMARY, lx, ly);
                ForwardMouseButton(mouse.rightButton, ThingNative.THING_BUTTON_SECONDARY, lx, ly);
                ForwardMouseButton(mouse.middleButton, ThingNative.THING_BUTTON_MIDDLE, lx, ly);

                Vector2 scroll = mouse.scroll.ReadValue();
                if (Mathf.Abs(scroll.x) > 0.001f || Mathf.Abs(scroll.y) > 0.001f)
                {
                    _controller.PushInput(new ThingInput
                    {
                        kind = ThingNative.THING_INPUT_WHEEL,
                        x = lx,
                        y = ly,
                        dx = scroll.x,
                        dy = -scroll.y,
                        wheel_unit = ThingNative.THING_WHEEL_UNITS,
                        modifiers = _currentModifiers,
                    });
                }
            }
        }

        private void ForwardSpecialKey(UnityEngine.InputSystem.Controls.KeyControl key, uint thingKeyKind)
        {
            if (key == null || !key.wasPressedThisFrame) return;
            _controller.PushInput(new ThingInput
            {
                kind = ThingNative.THING_INPUT_KEY,
                key_kind = thingKeyKind,
                modifiers = _currentModifiers,
            });
        }

        private void ForwardMouseButton(UnityEngine.InputSystem.Controls.ButtonControl btn, uint thingButton, float lx, float ly)
        {
            if (btn == null) return;
            if (btn.wasPressedThisFrame)
            {
                _controller.PushInput(new ThingInput
                {
                    kind = ThingNative.THING_INPUT_POINTER_DOWN,
                    x = lx,
                    y = ly,
                    button = thingButton,
                    modifiers = _currentModifiers,
                });
            }
            if (btn.wasReleasedThisFrame)
            {
                _controller.PushInput(new ThingInput
                {
                    kind = ThingNative.THING_INPUT_POINTER_UP,
                    x = lx,
                    y = ly,
                    button = thingButton,
                    modifiers = _currentModifiers,
                });
            }
        }

        private unsafe void CopyOutbound(in ThingFrameView view)
        {
            _outboundCopy.Clear();
            if (view.outbound_len == 0u || view.outbound_ptr == null)
                return;

            for (uint i = 0u; i < view.outbound_len; i++)
            {
                ThingSpan span = view.outbound_ptr[i];
                _outboundCopy.Add(ThingNative.ReadSpanBytes(view.bytes_ptr, view.bytes_len, span));
            }
        }

        private unsafe void LogDiagnostics(in ThingFrameView view)
        {
            for (uint i = 0u; i < view.diagnostics_len; i++)
            {
                ThingDiagnostic d = view.diagnostics_ptr[i];
                string surf = ThingNative.ReadSpanUtf8(view.bytes_ptr, view.bytes_len, d.surface);
                string detail = ThingNative.ReadSpanUtf8(view.bytes_ptr, view.bytes_len, d.detail);
                Debug.LogWarning($"Thing diagnostic [{d.code}] surface={surf}: {detail}", this);
            }
        }

        private static void EnsureStructuredBuffer(ref GraphicsBuffer buffer, int requiredCount, int stride)
        {
            if (buffer != null && buffer.count >= requiredCount)
                return;

            int newCount = Mathf.NextPowerOfTwo(Mathf.Max(16, requiredCount));
            buffer?.Dispose();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, newCount, stride);
        }

        private static unsafe void UploadRawBytes(GraphicsBuffer buffer, void* srcPtr, int byteCount)
        {
            if (byteCount <= 0 || srcPtr == null) return;
            var view = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<byte>(srcPtr, byteCount, Allocator.None);
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            var safety = AtomicSafetyHandle.Create();
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref view, safety);
            try
            {
                buffer.SetData(view, 0, 0, byteCount);
            }
            finally
            {
                AtomicSafetyHandle.Release(safety);
            }
#else
            buffer.SetData(view, 0, 0, byteCount);
#endif
        }

        private void ReleaseResources()
        {
            WantsPointer = false;
            _outboundCopy.Clear();
            DetachCommandBuffer();
            _completionTracker.Reset();
            _instanceBuffer?.Dispose();
            _instanceBuffer = null;
            _clipBuffer?.Dispose();
            _clipBuffer = null;
            _stopBuffer?.Dispose();
            _stopBuffer = null;
            _cmd?.Dispose();
            _cmd = null;
            if (_material != null)
            {
                DestroyImmediate(_material);
                _material = null;
            }
            _controller?.Dispose();
            _controller = null;
            _atlasSink?.Dispose();
            _atlasSink = null;
        }
    }
}
