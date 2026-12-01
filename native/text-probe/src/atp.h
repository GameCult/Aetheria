/* Throwaway C ABI of the text probe (prefix atp_). Product code must never name it;
 * text-native designs the product ABI. Every function is a thin call into HarfBuzz,
 * hb-gpu or ICU, so a timing taken through this ABI is the library's timing plus one call. */
#ifndef ATP_H
#define ATP_H
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
#if defined(_WIN32) && defined(ATP_BUILD_DLL)
#define ATP_API __declspec(dllexport)
#else
#define ATP_API
#endif

typedef struct atp_face atp_face;
typedef struct { int32_t x_bearing, y_bearing, width, height; } atp_extents;
#define ATP_NO_GLYPH 0xFFFFFFFFu
#define ATP_ENCODE_FAILED ((int32_t)0x80000000) /* hb-gpu returned no blob */

/* The caller keeps `data` alive until atp_face_close. */
ATP_API atp_face *atp_face_open(const uint8_t *data, uint32_t len, uint32_t index);
ATP_API void atp_face_close(atp_face *f);
ATP_API uint32_t atp_face_glyph_count(const atp_face *f);
ATP_API uint32_t atp_face_upem(const atp_face *f);
ATP_API uint32_t atp_face_axis_count(const atp_face *f);
ATP_API int32_t atp_face_axis(const atp_face *f, uint32_t i, uint32_t *tag, float *min, float *def, float *max);
/* Unique glyph ids reachable from the cmap, ascending; returns the count (writes at most cap). */
ATP_API uint32_t atp_face_cmap_glyphs(const atp_face *f, uint32_t *gids, uint32_t cap);
ATP_API uint32_t atp_nominal_glyph(const atp_face *f, uint32_t codepoint);
/* n == 0 restores the default instance. */
ATP_API int32_t atp_set_variations(atp_face *f, const uint32_t *tags, const float *values, uint32_t n);

/* hb_gpu_draw_clear, hb_gpu_draw_glyph, hb_gpu_draw_encode, copy, hb_gpu_draw_recycle_blob.
 * Returns the blob size in bytes (0: empty glyph), -needed when cap is too small, or ATP_ENCODE_FAILED. */
ATP_API int32_t atp_draw_encode(atp_face *f, uint32_t gid, uint8_t *out, uint32_t cap, atp_extents *ext);
/* hb_gpu_paint_glyph, hb_gpu_paint_encode, copy, hb_gpu_paint_recycle_blob; same returns. */
ATP_API int32_t atp_paint_encode(atp_face *f, uint32_t gid, uint32_t palette, uint8_t *out, uint32_t cap, atp_extents *ext);
/* An outline given as verbs (0 move, 1 line, 2 quad, 3 cubic, 4 close) and points (x, y pairs) in font units at the
 * face's scale (move/line take 1 point, quad 2, cubic 3, close 0), fed through hb_gpu_draw_get_funcs and hb_draw_*,
 * then encoded as atp_draw_encode does; same returns. ATP_ENCODE_FAILED when verbs and points disagree. */
ATP_API int32_t atp_draw_encode_path(atp_face *f, const uint8_t *verbs, uint32_t nverbs, const float *pts, uint32_t npts, uint8_t *out, uint32_t cap, atp_extents *ext);

/* hb_shape over UTF-8 with comma-separated features ("calt=1,liga=1"; NULL: none).
 * Returns the glyph count; writes at most cap glyph ids and advances (either may be NULL). */
ATP_API int32_t atp_shape(atp_face *f, const char *utf8, uint32_t len, const char *features, uint32_t *gids, int32_t *advances, uint32_t cap);

/* Installs the embedded filtered ICU data; 0 on success. */
ATP_API int32_t atp_icu_init(void);
/* Number of line-break opportunities (UAX #14) in the text, per ubrk; negative on ICU error. */
ATP_API int32_t atp_icu_line_breaks(const char *utf8, uint32_t len);
ATP_API uint32_t atp_icu_data_bytes(void);
ATP_API const char *atp_versions(void);
#ifdef __cplusplus
}
#endif
#endif
