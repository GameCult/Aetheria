#include "atp.h"
#include <hb.h>
#include <hb-ot.h>
#include <hb-gpu.h>
#include <unicode/ubrk.h>
#include <unicode/udata.h>
#include <unicode/ustring.h>
#include <unicode/uversion.h>
#include <string.h>
#include <stdio.h>
#include <vector>
#include <string>

/* The filtered ICU data file, embedded by build.sh (path in ATP_ICU_DAT). */
__asm__(".section .rdata,\"dr\"\n.balign 16\n.globl atp_icu_data_begin\natp_icu_data_begin:\n"
        ".incbin \"" ATP_ICU_DAT "\"\n.globl atp_icu_data_end\natp_icu_data_end:\n.byte 0\n.text\n");
extern "C" const char atp_icu_data_begin[], atp_icu_data_end[];

struct atp_face {
  hb_blob_t *blob = nullptr;
  hb_face_t *face = nullptr;
  hb_font_t *font = nullptr;
  hb_gpu_draw_t *draw = nullptr;
  hb_gpu_paint_t *paint = nullptr;
  hb_buffer_t *buf = nullptr;
};

static int32_t copy_blob(hb_blob_t *blob, uint8_t *out, uint32_t cap) {
  if (!blob) return ATP_ENCODE_FAILED;
  unsigned n = 0;
  const char *d = hb_blob_get_data(blob, &n);
  if (n > cap) return -(int32_t)n;
  if (n) memcpy(out, d, n);
  return (int32_t)n;
}

extern "C" {

atp_face *atp_face_open(const uint8_t *data, uint32_t len, uint32_t index) {
  atp_face *f = new atp_face();
  f->blob = hb_blob_create((const char *)data, len, HB_MEMORY_MODE_READONLY, nullptr, nullptr);
  f->face = hb_face_create(f->blob, index);
  f->font = hb_font_create(f->face);
  f->draw = hb_gpu_draw_create_or_fail();
  f->paint = hb_gpu_paint_create_or_fail();
  f->buf = hb_buffer_create();
  if (!f->draw || !f->paint || !hb_face_get_glyph_count(f->face)) { atp_face_close(f); return nullptr; }
  return f;
}

void atp_face_close(atp_face *f) {
  if (!f) return;
  hb_buffer_destroy(f->buf);
  hb_gpu_paint_destroy(f->paint);
  hb_gpu_draw_destroy(f->draw);
  hb_font_destroy(f->font);
  hb_face_destroy(f->face);
  hb_blob_destroy(f->blob);
  delete f;
}

uint32_t atp_face_glyph_count(const atp_face *f) { return hb_face_get_glyph_count(f->face); }
uint32_t atp_face_upem(const atp_face *f) { return hb_face_get_upem(f->face); }
uint32_t atp_face_axis_count(const atp_face *f) { return hb_ot_var_get_axis_count(f->face); }

int32_t atp_face_axis(const atp_face *f, uint32_t i, uint32_t *tag, float *mn, float *def, float *mx) {
  hb_ot_var_axis_info_t infos[16];
  unsigned n = 16;
  hb_ot_var_get_axis_infos(f->face, 0, &n, infos);
  if (i >= n) return 0;
  *tag = infos[i].tag; *mn = infos[i].min_value; *def = infos[i].default_value; *mx = infos[i].max_value;
  return 1;
}

uint32_t atp_face_cmap_glyphs(const atp_face *f, uint32_t *gids, uint32_t cap) {
  hb_set_t *cps = hb_set_create();
  hb_set_t *gl = hb_set_create();
  hb_face_collect_unicodes(f->face, cps);
  hb_codepoint_t cp = HB_SET_VALUE_INVALID;
  while (hb_set_next(cps, &cp)) {
    hb_codepoint_t g;
    if (hb_font_get_nominal_glyph(f->font, cp, &g)) hb_set_add(gl, g);
  }
  uint32_t n = 0;
  hb_codepoint_t g = HB_SET_VALUE_INVALID;
  while (hb_set_next(gl, &g)) { if (n < cap) gids[n] = g; n++; }
  hb_set_destroy(cps); hb_set_destroy(gl);
  return n;
}

uint32_t atp_nominal_glyph(const atp_face *f, uint32_t cp) {
  hb_codepoint_t g;
  return hb_font_get_nominal_glyph(f->font, cp, &g) ? g : ATP_NO_GLYPH;
}

int32_t atp_set_variations(atp_face *f, const uint32_t *tags, const float *values, uint32_t n) {
  std::vector<hb_variation_t> v(n);
  for (uint32_t i = 0; i < n; i++) { v[i].tag = tags[i]; v[i].value = values[i]; }
  hb_font_set_variations(f->font, n ? v.data() : nullptr, n);
  return 1;
}

int32_t atp_draw_encode(atp_face *f, uint32_t gid, uint8_t *out, uint32_t cap, atp_extents *ext) {
  hb_gpu_draw_clear(f->draw);
  hb_gpu_draw_glyph(f->draw, f->font, gid);
  hb_glyph_extents_t e = {};
  hb_blob_t *blob = hb_gpu_draw_encode(f->draw, ext ? &e : nullptr);
  int32_t r = copy_blob(blob, out, cap);
  hb_gpu_draw_recycle_blob(f->draw, blob);
  if (ext) { ext->x_bearing = e.x_bearing; ext->y_bearing = e.y_bearing; ext->width = e.width; ext->height = e.height; }
  return r;
}

int32_t atp_paint_encode(atp_face *f, uint32_t gid, uint32_t palette, uint8_t *out, uint32_t cap, atp_extents *ext) {
  if (hb_gpu_paint_get_palette(f->paint) != palette) hb_gpu_paint_set_palette(f->paint, palette);
  hb_gpu_paint_glyph(f->paint, f->font, gid);
  hb_glyph_extents_t e = {};
  hb_blob_t *blob = hb_gpu_paint_encode(f->paint, ext ? &e : nullptr);
  int32_t r = copy_blob(blob, out, cap);
  if (blob) hb_gpu_paint_recycle_blob(f->paint, blob);
  if (ext) { ext->x_bearing = e.x_bearing; ext->y_bearing = e.y_bearing; ext->width = e.width; ext->height = e.height; }
  return r;
}

int32_t atp_draw_encode_path(atp_face *f, const uint8_t *verbs, uint32_t nverbs, const float *pts, uint32_t npts, uint8_t *out, uint32_t cap, atp_extents *ext) {
  hb_gpu_draw_clear(f->draw);
  int xs, ys;
  hb_font_get_scale(f->font, &xs, &ys);
  hb_gpu_draw_set_scale(f->draw, xs, ys);
  hb_draw_funcs_t *funcs = hb_gpu_draw_get_funcs(f->draw);
  hb_draw_state_t st = HB_DRAW_STATE_DEFAULT;
  uint32_t p = 0;
  bool ok = true;
  for (uint32_t i = 0; i < nverbs && ok; i++) {
    uint32_t need = verbs[i] == 0 || verbs[i] == 1 ? 1 : verbs[i] == 2 ? 2 : verbs[i] == 3 ? 3 : 0;
    if (verbs[i] > 4 || p + need > npts) { ok = false; break; }
    const float *q = pts + 2 * p;
    switch (verbs[i]) {
      case 0: hb_draw_move_to(funcs, f->draw, &st, q[0], q[1]); break;
      case 1: hb_draw_line_to(funcs, f->draw, &st, q[0], q[1]); break;
      case 2: hb_draw_quadratic_to(funcs, f->draw, &st, q[0], q[1], q[2], q[3]); break;
      case 3: hb_draw_cubic_to(funcs, f->draw, &st, q[0], q[1], q[2], q[3], q[4], q[5]); break;
      case 4: hb_draw_close_path(funcs, f->draw, &st); break;
    }
    p += need;
  }
  if (!ok || p != npts) { hb_gpu_draw_clear(f->draw); return ATP_ENCODE_FAILED; }
  hb_glyph_extents_t e = {};
  hb_blob_t *blob = hb_gpu_draw_encode(f->draw, ext ? &e : nullptr);
  int32_t r = copy_blob(blob, out, cap);
  hb_gpu_draw_recycle_blob(f->draw, blob);
  if (ext) { ext->x_bearing = e.x_bearing; ext->y_bearing = e.y_bearing; ext->width = e.width; ext->height = e.height; }
  return r;
}

int32_t atp_shape(atp_face *f, const char *utf8, uint32_t len, const char *features, uint32_t *gids, int32_t *adv, uint32_t cap) {
  hb_feature_t feats[32];
  unsigned nf = 0;
  if (features) {
    std::string s(features);
    size_t p = 0;
    while (p <= s.size() && nf < 32) {
      size_t q = s.find(',', p);
      if (q == std::string::npos) q = s.size();
      if (q > p && hb_feature_from_string(s.c_str() + p, (int)(q - p), &feats[nf])) nf++;
      p = q + 1;
    }
  }
  hb_buffer_reset(f->buf);
  hb_buffer_add_utf8(f->buf, utf8, (int)len, 0, (int)len);
  hb_buffer_guess_segment_properties(f->buf);
  hb_shape(f->font, f->buf, feats, nf);
  unsigned n = 0;
  hb_glyph_info_t *info = hb_buffer_get_glyph_infos(f->buf, &n);
  hb_glyph_position_t *pos = hb_buffer_get_glyph_positions(f->buf, nullptr);
  for (unsigned i = 0; i < n && i < cap; i++) {
    if (gids) gids[i] = info[i].codepoint;
    if (adv) adv[i] = pos[i].x_advance;
  }
  return (int32_t)n;
}

int32_t atp_icu_init(void) {
  UErrorCode e = U_ZERO_ERROR;
  udata_setCommonData(atp_icu_data_begin, &e);
  if (U_FAILURE(e)) return (int32_t)e;
  return 0;
}

int32_t atp_icu_line_breaks(const char *utf8, uint32_t len) {
  UErrorCode e = U_ZERO_ERROR;
  std::vector<UChar> u(len + 1);
  int32_t n16 = 0;
  u_strFromUTF8(u.data(), (int32_t)u.size(), &n16, utf8, (int32_t)len, &e);
  if (U_FAILURE(e)) return -1;
  UBreakIterator *it = ubrk_open(UBRK_LINE, "", u.data(), n16, &e);
  if (U_FAILURE(e)) return -100 - (int32_t)e;
  int32_t count = 0;
  while (ubrk_next(it) != UBRK_DONE) count++;
  ubrk_close(it);
  return count;
}

uint32_t atp_icu_data_bytes(void) { return (uint32_t)(atp_icu_data_end - atp_icu_data_begin); }

const char *atp_versions(void) {
  static std::string s;
  if (s.empty()) {
    char b[160];
    snprintf(b, sizeof b, "harfbuzz %s; icu %s", hb_version_string(), U_ICU_VERSION);
    s = b;
  }
  return s.c_str();
}

}
