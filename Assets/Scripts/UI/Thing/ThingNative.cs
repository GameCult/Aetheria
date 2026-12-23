using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Aetheria.Thing
{
    public unsafe struct ThingHostHandle { }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingRgba
    {
        public byte r;
        public byte g;
        public byte b;
        public byte a;

        public ThingRgba(byte r, byte g, byte b, byte a)
        {
            this.r = r;
            this.g = g;
            this.b = b;
            this.a = a;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingSpan
    {
        public uint off;
        public uint len;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingIme
    {
        public uint active;
        public uint multiline;
        public float caret_x;
        public float caret_y;
        public float caret_w;
        public float caret_h;
        public ThingSpan node;
        public ThingSpan text;
        public uint window_start;
        public uint selection_start;
        public uint selection_end;
        public uint has_composition;
        public uint composition_start;
        public uint composition_end;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingEffect
    {
        public uint kind;
        public ThingSpan target;
        public ThingSpan resume_bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingDiagnostic
    {
        public uint code;
        public uint has_node;
        public ThingSpan surface;
        public ThingSpan node;
        public ThingSpan detail;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingConfirming
    {
        public byte* surface_ptr;
        public byte* node_ptr;
        public byte* command_ptr;
        public byte* text_ptr;
        public uint active;
        public uint surface_len;
        public uint node_len;
        public uint command_len;
        public uint text_len;
        public uint _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingInput
    {
        public byte* text_ptr;
        public uint kind;
        public uint text_len;
        public float x;
        public float y;
        public float dx;
        public float dy;
        public uint modifiers;
        public uint button;
        public uint wheel_unit;
        public uint key_kind;
        public uint key_code;
        public uint repeat;
        public uint focused;
        public uint has_cursor;
        public uint cursor_start;
        public uint cursor_end;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingThemeColor
    {
        public byte* name_ptr;
        public uint name_len;
        public ThingRgba color;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingFontAxis
    {
        public uint tag;
        public float value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingFontFeature
    {
        public uint tag;
        public uint value;
        public uint start;
        public uint end;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingFallbackFont
    {
        public ThingFontAxis* axes_ptr;
        public uint face_id;
        public uint inherit_axes;
        public uint axes_len;
        public uint _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingDropShadow
    {
        public float offset_x;
        public float offset_y;
        public float blur_px;
        public ThingRgba color;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingThemeStyle
    {
        public byte* name_ptr;
        public ThingFontAxis* axes_ptr;
        public ThingFontFeature* features_ptr;
        public uint name_len;
        public ThingRgba color;
        public uint has_font;
        public uint font_id;
        public float size;
        public uint bold;
        public uint italic;
        public uint underline;
        public uint axes_len;
        public uint features_len;
        public uint has_palette;
        public uint palette;
        public uint has_shadow;
        public ThingDropShadow shadow;
        public uint _pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingStateMember
    {
        public byte* name_ptr;
        public uint name_len;
        public uint slot;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingAtlasConfig
    {
        public uint total_texels;
        public uint persistent_texels;
        public uint reset_watermark_texels;
        public uint layout;
        public uint tex2d_width;
        public uint texel_format;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingHostConfig
    {
        public byte* client_ptr;
        public uint client_len;
        public uint timeout_ms;
        public ThingAtlasConfig atlas;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingRect
    {
        public float x;
        public float y;
        public float w;
        public float h;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingRadii
    {
        public float tl;
        public float tr;
        public float br;
        public float bl;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingAffine2D
    {
        public float a;
        public float b;
        public float c;
        public float d;
        public float tx;
        public float ty;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingGradientStop
    {
        public float offset;
        public ThingRgba color;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingGpuImage
    {
        public ThingSpan uri;
        public ThingSpan alt;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingGpuEmbed
    {
        public ThingSpan slot_kind;
        public ThingSpan slot_id;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingGpuClipRect
    {
        public ThingRect rect;
        public ThingRadii radii;
        public ThingAffine2D inv_transform;
        public uint has_parent;
        public uint parent;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingGpuBatch
    {
        public ulong atlas_epoch;
        public ThingRect scissor;
        public uint kind;
        public uint start;
        public uint count;
        public uint has_scissor;
        public uint has_clip;
        public uint clip_id;
    }

    /// <summary>
    /// 116 bytes, align 4, matching thing_ffi.h verbatim: gradient at offset 72 BEFORE opacity at 88.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingGpuInstance
    {
        public fixed float bounds[4];
        public fixed float radii[4];
        public ThingAffine2D transform;
        public fixed float color[4];
        public fixed float gradient[4];
        public float opacity;
        public float stroke_width;
        public float shadow_blur_px;
        public uint atlas_offset;
        public uint flags;
        public uint data_offset;
        public uint data_len;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingAtlasChunk
    {
        public uint dst_texel_offset;
        public uint texel_len;
        public uint byte_offset;
        public uint byte_len;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingAtlasDelta
    {
        public ThingAtlasChunk* chunks_ptr;
        public byte* staging_bytes_ptr;
        public ulong epoch;
        public ulong frame_id;
        public uint chunks_len;
        public uint staging_bytes_len;
        public uint full_reset;
        public uint texel_format;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingGpuFrameView
    {
        public ThingGpuBatch* batches_ptr;
        public ThingGpuInstance* instances_ptr;
        public ThingGpuClipRect* clips_ptr;
        public ThingGradientStop* stops_ptr;
        public byte* strings_ptr;
        public ThingGpuImage* images_ptr;
        public ThingGpuEmbed* embeds_ptr;
        public ulong atlas_epoch;
        public uint atlas_layout;
        public uint atlas_tex2d_width;
        public uint batches_len;
        public uint instances_len;
        public uint clips_len;
        public uint stops_len;
        public uint strings_len;
        public uint images_len;
        public uint embeds_len;
        public uint _pad;
        public ThingAtlasDelta atlas_delta;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingCompileError
    {
        public ulong retiring_epoch;
        public ulong wait_for_frame_id;
        public ulong frame_id;
        public ulong completed_frame_id;
        public ulong prev_id;
        public ulong got_id;
        public uint kind;
        public uint font_id;
        public uint needed;
        public uint free_texels;
        public uint texels;
        public uint cap;
        public uint offset;
        public uint total_texels;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct ThingFrameView
    {
        public byte* bytes_ptr;
        public ThingSpan* outbound_ptr;
        public ThingEffect* effects_ptr;
        public ThingDiagnostic* diagnostics_ptr;
        public long next_wake_ms;
        public uint bytes_len;
        public uint outbound_len;
        public uint effects_len;
        public uint diagnostics_len;
        public uint has_next_wake;
        public uint has_clipboard;
        public ThingSpan clipboard;
        public uint wants_pointer;
        public uint wants_keyboard;
        public uint cursor_shape;
        public uint is_confirming;
        public ThingIme ime;
    }

    public static unsafe class ThingNative
    {
        public const string DllName = "thing_ffi";

        public const uint THING_FFI_ABI_VERSION = 2u;

        public const int THING_OK = 0;
        public const int THING_ERR_NULL = -1;
        public const int THING_ERR_INVALID_ARG = -2;
        public const int THING_ERR_INVALID_UTF8 = -3;
        public const int THING_ERR_INVALID_FONT = -4;
        public const int THING_ERR_CODEC = -5;
        public const int THING_ERR_PANIC = -6;
        public const int THING_ERR_INTERNAL = -7;
        public const int THING_ERR_COMPILE = -8;
        public const int THING_ERR_NO_FRAME = -9;

        public const uint THING_SHADER_STAGE_VERTEX = 0u;
        public const uint THING_SHADER_STAGE_FRAGMENT = 1u;

        public const uint THING_SHADER_KIND_SHARED = 0u;
        public const uint THING_SHADER_KIND_DRAW = 1u;
        public const uint THING_SHADER_KIND_PAINT = 2u;

        public const uint THING_SHADER_LANG_GLSL = 0u;
        public const uint THING_SHADER_LANG_HLSL = 1u;
        public const uint THING_SHADER_LANG_MSL = 2u;

        public const uint THING_ATLAS_LAYOUT_LINEAR = 0u;
        public const uint THING_ATLAS_LAYOUT_TEX2D = 1u;

        public const uint THING_ATLAS_FORMAT_RGBA16I = 0u;
        public const uint THING_ATLAS_FORMAT_RGBA32I = 1u;

        public const uint THING_BATCH_SOLID_RECT = 0u;
        public const uint THING_BATCH_GRADIENT_RECT = 1u;
        public const uint THING_BATCH_HBGPU_DRAW = 2u;
        public const uint THING_BATCH_HBGPU_PAINT = 3u;
        public const uint THING_BATCH_IMAGE = 4u;
        public const uint THING_BATCH_EMBED = 5u;

        public const uint THING_GPU_INSTANCE_FLAG_SHADOW = 1u << 0;
        public const uint THING_GPU_INSTANCE_FLAG_RADIAL_GRADIENT = 1u << 1;

        public const uint THING_COMPILE_ERR_NONE = 0u;
        public const uint THING_COMPILE_ERR_INVALID_IR = 1u;
        public const uint THING_COMPILE_ERR_UNSUPPORTED_STROKED = 2u;
        public const uint THING_COMPILE_ERR_UNSUPPORTED_CELLS = 3u;
        public const uint THING_COMPILE_ERR_UNKNOWN_FONT = 4u;
        public const uint THING_COMPILE_ERR_INVALID_GEOMETRY = 5u;
        public const uint THING_COMPILE_ERR_FONT = 6u;
        public const uint THING_COMPILE_ERR_ATLAS_CONFIG = 7u;
        public const uint THING_COMPILE_ERR_FRAME_NOT_STARTED = 8u;
        public const uint THING_COMPILE_ERR_COMPLETED_AHEAD = 9u;
        public const uint THING_COMPILE_ERR_NON_MONOTONIC_FRAME = 10u;
        public const uint THING_COMPILE_ERR_NON_MONOTONIC_DONE = 11u;
        public const uint THING_COMPILE_ERR_RESET_PENDING = 12u;
        public const uint THING_COMPILE_ERR_PERSISTENT_FULL = 13u;
        public const uint THING_COMPILE_ERR_DYNAMIC_RING_FULL = 14u;
        public const uint THING_COMPILE_ERR_BLOB_TOO_LARGE = 15u;
        public const uint THING_COMPILE_ERR_OUT_OF_BOUNDS = 16u;
        public const uint THING_COMPILE_ERR_ENCODE = 17u;

        public const uint THING_EFFECT_OPEN_SURFACE = 0u;
        public const uint THING_EFFECT_OPEN_EXTERNAL = 1u;

        public const uint THING_CURSOR_DEFAULT = 0u;
        public const uint THING_CURSOR_POINTER = 1u;
        public const uint THING_CURSOR_TEXT = 2u;
        public const uint THING_CURSOR_EW_RESIZE = 3u;
        public const uint THING_CURSOR_NS_RESIZE = 4u;

        public const uint THING_INPUT_KEY = 0u;
        public const uint THING_INPUT_TEXT = 1u;
        public const uint THING_INPUT_COMPOSE = 2u;
        public const uint THING_INPUT_POINTER_DOWN = 3u;
        public const uint THING_INPUT_POINTER_MOVE = 4u;
        public const uint THING_INPUT_POINTER_UP = 5u;
        public const uint THING_INPUT_POINTER_CANCEL = 6u;
        public const uint THING_INPUT_WHEEL = 7u;
        public const uint THING_INPUT_FOCUS = 8u;

        public const uint THING_MOD_SHIFT = 1u;
        public const uint THING_MOD_CTRL = 2u;
        public const uint THING_MOD_ALT = 4u;
        public const uint THING_MOD_META = 8u;

        public const uint THING_BUTTON_PRIMARY = 0u;
        public const uint THING_BUTTON_SECONDARY = 1u;
        public const uint THING_BUTTON_MIDDLE = 2u;

        public const uint THING_WHEEL_UNITS = 0u;
        public const uint THING_WHEEL_LINES = 1u;

        public const uint THING_KEY_CHAR = 0u;
        public const uint THING_KEY_ENTER = 1u;
        public const uint THING_KEY_TAB = 2u;
        public const uint THING_KEY_BACKSPACE = 3u;
        public const uint THING_KEY_DELETE = 4u;
        public const uint THING_KEY_ESCAPE = 5u;
        public const uint THING_KEY_LEFT = 6u;
        public const uint THING_KEY_RIGHT = 7u;
        public const uint THING_KEY_UP = 8u;
        public const uint THING_KEY_DOWN = 9u;
        public const uint THING_KEY_HOME = 10u;
        public const uint THING_KEY_END = 11u;
        public const uint THING_KEY_PAGE_UP = 12u;
        public const uint THING_KEY_PAGE_DOWN = 13u;
        public const uint THING_KEY_INSERT = 14u;
        public const uint THING_KEY_F = 15u;

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint thing_ffi_abi_version();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_ffi_harfbuzz_version(byte** out_ptr, uint* out_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_ffi_shader_source(uint stage, uint kind, uint lang, byte** out_ptr, uint* out_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_create(ThingHostConfig* config, ThingHostHandle** out_host);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void thing_host_destroy(ThingHostHandle* host);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_last_error(ThingHostHandle* host, byte** out_ptr, uint* out_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_register_face(
            ThingHostHandle* host,
            byte* bytes_ptr,
            uint bytes_len,
            uint face_index,
            uint* out_face_id,
            uint* out_font_id);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_set_font_fallback(
            ThingHostHandle* host,
            ThingFallbackFont* entries_ptr,
            uint entries_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_set_theme(
            ThingHostHandle* host,
            ThingThemeColor* colors_ptr,
            uint colors_len,
            ThingThemeStyle* styles_ptr,
            uint styles_len,
            float scrollbar);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_register_schema(
            ThingHostHandle* host,
            byte* schema_ptr,
            uint schema_len,
            ThingStateMember* members_ptr,
            uint members_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_admit_contract(
            ThingHostHandle* host,
            byte* provider_ptr,
            uint provider_len,
            byte* schema_ptr,
            uint schema_len,
            byte* key_ptr,
            uint key_len,
            byte* payload_ptr,
            uint payload_len,
            byte* stored_at_ptr,
            uint stored_at_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_admit_state(
            ThingHostHandle* host,
            byte* provider_ptr,
            uint provider_len,
            byte* schema_ptr,
            uint schema_len,
            byte* key_ptr,
            uint key_len,
            byte* payload_ptr,
            uint payload_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_delete_record(
            ThingHostHandle* host,
            byte* provider_ptr,
            uint provider_len,
            byte* schema_ptr,
            uint schema_len,
            byte* key_ptr,
            uint key_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_refuse_record(
            ThingHostHandle* host,
            byte* provider_ptr,
            uint provider_len,
            byte* schema_ptr,
            uint schema_len,
            byte* key_ptr,
            uint key_len,
            byte* detail_ptr,
            uint detail_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_purge_records(
            ThingHostHandle* host,
            byte* provider_ptr,
            uint provider_len,
            byte* schema_ptr,
            uint schema_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_show_surface(
            ThingHostHandle* host,
            byte* provider_ptr,
            uint provider_len,
            byte* key_ptr,
            uint key_len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_clear_surface(ThingHostHandle* host, uint purge_drafts);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_clear_focus(ThingHostHandle* host);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_reset_drafts(
            ThingHostHandle* host,
            byte* surface_ptr,
            uint surface_len,
            uint all_surfaces);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_push_input(ThingHostHandle* host, ThingInput* input);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_confirm(ThingHostHandle* host, uint accept, long now_ms);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_confirming(ThingHostHandle* host, ThingConfirming* out_confirming);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_resume(
            ThingHostHandle* host,
            byte* resume_ptr,
            uint resume_len,
            long now_ms);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_step(
            ThingHostHandle* host,
            long now_ms,
            float viewport_w,
            float viewport_h,
            float scale,
            ThingFrameView** out_frame);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int thing_host_compile_gpu(
            ThingHostHandle* host,
            ulong frame_id,
            ulong completed_frame_id,
            ThingGpuFrameView** out_gpu,
            ThingCompileError* out_err);

        public static string ReadUtf8(byte* ptr, uint len)
        {
            if (ptr == null || len == 0u) return string.Empty;
            return Encoding.UTF8.GetString(ptr, (int)len);
        }

        public static string ReadSpanUtf8(byte* arenaPtr, uint arenaLen, ThingSpan span)
        {
            if (span.len == 0u) return string.Empty;
            if (arenaPtr == null || (ulong)span.off + span.len > arenaLen)
                throw new ArgumentOutOfRangeException(nameof(span));
            return Encoding.UTF8.GetString(arenaPtr + span.off, (int)span.len);
        }

        public static byte[] ReadSpanBytes(byte* arenaPtr, uint arenaLen, ThingSpan span)
        {
            if (span.len == 0u) return Array.Empty<byte>();
            if (arenaPtr == null || (ulong)span.off + span.len > arenaLen)
                throw new ArgumentOutOfRangeException(nameof(span));
            var bytes = new byte[span.len];
            fixed (byte* dst = bytes)
            {
                Buffer.MemoryCopy(arenaPtr + span.off, dst, span.len, span.len);
            }
            return bytes;
        }

        public static string GetLastError(ThingHostHandle* host)
        {
            if (host == null) return string.Empty;
            byte* ptr = null;
            uint len = 0u;
            int rc = thing_host_last_error(host, &ptr, &len);
            return rc == THING_OK ? ReadUtf8(ptr, len) : string.Empty;
        }

        public static byte[] GetShaderSourceBytes(uint stage, uint kind, uint lang)
        {
            byte* ptr = null;
            uint len = 0u;
            int rc = thing_ffi_shader_source(stage, kind, lang, &ptr, &len);
            if (rc != THING_OK)
                throw new InvalidOperationException($"thing_ffi_shader_source({stage}, {kind}, {lang}) failed with status {rc}");
            if (len == 0u || ptr == null)
                return Array.Empty<byte>();
            var bytes = new byte[len];
            fixed (byte* dst = bytes)
            {
                Buffer.MemoryCopy(ptr, dst, len, len);
            }
            return bytes;
        }
    }
}
