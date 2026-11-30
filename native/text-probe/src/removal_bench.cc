/* removal_bench: end-to-end cost of overlap removal in the encode path, in process and native (not Python).
 *
 * For every overlapping glyph of a Monaspace family (the set the census wrote to overlap-gids/<Family>.txt) at fresh
 * variation instances it times, as 21 interleaved pairs after 2 warm-up passes:
 *   A  encode only:        hb_gpu_draw_glyph, hb_gpu_draw_encode               (what text-probe's M2 measures)
 *   B  removal and encode: hb_font_draw_glyph into an SkPath, Skia PathOps Simplify (nonzero fill), replay of the
 *                          simplified outline into hb-gpu's draw funcs, hb_gpu_draw_encode
 * B is split into its three phases. A second pair measures the whole font: every glyph encoded (A), against every
 * glyph encoded with removal applied only to the overlapping set (E).
 * Removal library: Skia PathOps (BSD-3-Clause), the skia-pathops 0.9.2 sdist's vendored Skia (milestone 143), linked
 * as libskia.a. Linux x86-64, built by build.sh in the pinned image; the numbers are relative costs inside one process. */
#include <hb.h>
#include <hb-ot.h>
#include <hb-gpu.h>
#include "include/core/SkPath.h"
#include "include/core/SkPathBuilder.h"
#include "include/pathops/SkPathOps.h"
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <set>
#include <string>
#include <vector>

static double now_us() {
  return std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now().time_since_epoch()).count();
}
static double median(std::vector<double> v) { std::sort(v.begin(), v.end()); size_t n = v.size(); return n % 2 ? v[n / 2] : 0.5 * (v[n / 2 - 1] + v[n / 2]); }
static uint64_t splitmix(uint64_t &x) { uint64_t z = (x += 0x9E3779B97F4A7C15ull); z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull; z = (z ^ (z >> 27)) * 0x94D049BB133111EBull; return z ^ (z >> 31); }

/* ---- hb draw funcs that build an SkPath ---- */
struct Sink { SkPathBuilder path; };
static void mv(hb_draw_funcs_t *, void *d, hb_draw_state_t *, float x, float y, void *) { ((Sink *)d)->path.moveTo(x, y); }
static void ln(hb_draw_funcs_t *, void *d, hb_draw_state_t *, float x, float y, void *) { ((Sink *)d)->path.lineTo(x, y); }
static void qd(hb_draw_funcs_t *, void *d, hb_draw_state_t *, float cx, float cy, float x, float y, void *) { ((Sink *)d)->path.quadTo(cx, cy, x, y); }
static void cb(hb_draw_funcs_t *, void *d, hb_draw_state_t *, float c1x, float c1y, float c2x, float c2y, float x, float y, void *) { ((Sink *)d)->path.cubicTo(c1x, c1y, c2x, c2y, x, y); }
static void cl(hb_draw_funcs_t *, void *d, hb_draw_state_t *, void *) { ((Sink *)d)->path.close(); }

static hb_draw_funcs_t *sink_funcs() {
  static hb_draw_funcs_t *f = nullptr;
  if (!f) {
    f = hb_draw_funcs_create();
    hb_draw_funcs_set_move_to_func(f, mv, nullptr, nullptr);
    hb_draw_funcs_set_line_to_func(f, ln, nullptr, nullptr);
    hb_draw_funcs_set_quadratic_to_func(f, qd, nullptr, nullptr);
    hb_draw_funcs_set_cubic_to_func(f, cb, nullptr, nullptr);
    hb_draw_funcs_set_close_path_func(f, cl, nullptr, nullptr);
    hb_draw_funcs_make_immutable(f);
  }
  return f;
}

/* Replays an SkPath into hb-gpu's draw funcs, as hb_gpu_draw_glyph would have drawn it. */
static void replay(const SkPath &p, hb_gpu_draw_t *g) {
  hb_draw_funcs_t *f = hb_gpu_draw_get_funcs(g);
  hb_draw_state_t st = HB_DRAW_STATE_DEFAULT;
  SkPath::Iter it(p, false);
  SkPoint pts[4];
  for (SkPath::Verb v; (v = it.next(pts)) != SkPath::kDone_Verb;) {
    switch (v) {
      case SkPath::kMove_Verb: hb_draw_move_to(f, g, &st, pts[0].fX, pts[0].fY); break;
      case SkPath::kLine_Verb: hb_draw_line_to(f, g, &st, pts[1].fX, pts[1].fY); break;
      case SkPath::kQuad_Verb: hb_draw_quadratic_to(f, g, &st, pts[1].fX, pts[1].fY, pts[2].fX, pts[2].fY); break;
      case SkPath::kCubic_Verb: hb_draw_cubic_to(f, g, &st, pts[1].fX, pts[1].fY, pts[2].fX, pts[2].fY, pts[3].fX, pts[3].fY); break;
      case SkPath::kClose_Verb: hb_draw_close_path(f, g, &st); break;
      default: break;
    }
  }
  if (st.path_open) hb_draw_close_path(f, g, &st);
}

struct Face { std::string name; std::vector<char> data; hb_blob_t *blob; hb_face_t *face; hb_font_t *font; hb_gpu_draw_t *draw; unsigned glyphs;
              std::vector<hb_ot_var_axis_info_t> axes; std::vector<unsigned> set; };

static size_t encode_only(Face &F, unsigned gid) {
  hb_gpu_draw_clear(F.draw);
  hb_gpu_draw_glyph(F.draw, F.font, gid);
  hb_blob_t *b = hb_gpu_draw_encode(F.draw, nullptr);
  unsigned n = 0; if (b) hb_blob_get_data(b, &n);
  hb_gpu_draw_recycle_blob(F.draw, b);
  return n;
}

struct Phases { double draw = 0, simplify = 0, encode = 0; size_t bytes = 0; };

static void remove_and_encode(Face &F, unsigned gid, Phases *ph) {
  double t0 = now_us();
  Sink s;
  hb_font_draw_glyph(F.font, gid, sink_funcs(), &s);
  SkPath in = s.path.detach();
  double t1 = now_us();
  SkPath out;
  if (!Simplify(in, &out)) out = in;
  double t2 = now_us();
  hb_gpu_draw_clear(F.draw);
  replay(out, F.draw);
  hb_blob_t *b = hb_gpu_draw_encode(F.draw, nullptr);
  unsigned n = 0; if (b) hb_blob_get_data(b, &n);
  hb_gpu_draw_recycle_blob(F.draw, b);
  double t3 = now_us();
  if (ph) { ph->draw += t1 - t0; ph->simplify += t2 - t1; ph->encode += t3 - t2; ph->bytes += n; }
}

static std::string blob_hash_ish(Face &F, bool removal, unsigned gid) { /* size plus FNV of the blob */
  uint64_t h = 1469598103934665603ull; unsigned n = 0;
  hb_blob_t *b;
  if (removal) {
    Sink s; hb_font_draw_glyph(F.font, gid, sink_funcs(), &s);
    SkPath in = s.path.detach(), out; if (!Simplify(in, &out)) out = in;
    hb_gpu_draw_clear(F.draw); replay(out, F.draw); b = hb_gpu_draw_encode(F.draw, nullptr);
  } else { hb_gpu_draw_clear(F.draw); hb_gpu_draw_glyph(F.draw, F.font, gid); b = hb_gpu_draw_encode(F.draw, nullptr); }
  if (b) { const char *d = hb_blob_get_data(b, &n); for (unsigned i = 0; i < n; i++) { h ^= (uint8_t)d[i]; h *= 1099511628211ull; } }
  hb_gpu_draw_recycle_blob(F.draw, b);
  char buf[40]; snprintf(buf, sizeof buf, "%u:%llx", n, (unsigned long long)h);
  return buf;
}

static void arr(std::string &s, const std::vector<double> &v) { s += "["; for (size_t i = 0; i < v.size(); i++) { char b[40]; snprintf(b, sizeof b, "%s%.4f", i ? "," : "", v[i]); s += b; } s += "]"; }
static std::string num(double v) { char b[40]; snprintf(b, sizeof b, "%.4f", v); return b; }

int main(int argc, char **argv) {
  std::string mdir, gids_dir, out = "removal.json";
  for (int i = 1; i + 1 < argc; i += 2) {
    std::string a = argv[i], v = argv[i + 1];
    if (a == "--monaspace-dir") mdir = v; else if (a == "--gids-dir") gids_dir = v; else if (a == "--out") out = v;
  }
  if (mdir.empty() || gids_dir.empty()) { fprintf(stderr, "usage: removal_bench --monaspace-dir D --gids-dir D [--out F]\n"); return 2; }
  const int PAIRS = 21, WARM = 2;
  const char *fams[] = {"Krypton", "Neon", "Argon", "Xenon", "Radon"};
  std::string j = "{";
  auto loadavg = []() { double a = 0; FILE *f = fopen("/proc/loadavg", "r"); if (f) { if (fscanf(f, "%lf", &a) != 1) a = -1; fclose(f); } return a; };
  j += "\"method\":\"native Linux x86-64 in the build image on Starfire's Docker Desktop VM; Skia PathOps Simplify (BSD-3-Clause, skia-pathops 0.9.2 sdist, Skia m143) over the census' default-instance overlap set; "
       "21 interleaved pairs after 2 warm-up passes at a fresh seeded variation per pair; times are steady_clock around every glyph\",";
  j += "\"loadavg_before\":" + num(loadavg()) + ",\"families\":{";
  bool all_tests_ok = true; std::string tests = "[";
  for (int fi = 0; fi < 5; fi++) {
    Face F; F.name = fams[fi];
    std::string path = mdir + "/Variable Fonts/Monaspace " + F.name + "/Monaspace " + F.name + " Var.ttf";
    std::ifstream in(path, std::ios::binary); F.data.assign(std::istreambuf_iterator<char>(in), {});
    if (F.data.empty()) { fprintf(stderr, "cannot read %s\n", path.c_str()); return 2; }
    F.blob = hb_blob_create(F.data.data(), F.data.size(), HB_MEMORY_MODE_READONLY, nullptr, nullptr);
    F.face = hb_face_create(F.blob, 0); F.font = hb_font_create(F.face); F.draw = hb_gpu_draw_create_or_fail();
    F.glyphs = hb_face_get_glyph_count(F.face);
    unsigned na = 16; F.axes.resize(na); hb_ot_var_get_axis_infos(F.face, 0, &na, F.axes.data()); F.axes.resize(na);
    std::ifstream gl(gids_dir + "/" + F.name + ".txt"); unsigned g; while (gl >> g) F.set.push_back(g);
    std::set<unsigned> inset(F.set.begin(), F.set.end());
    uint64_t rng = 0xabcdef00ull + fi * 104729;
    auto fresh = [&]() {
      std::vector<hb_variation_t> v;
      for (auto &a : F.axes) { double u = (double)(splitmix(rng) >> 11) / 9007199254740992.0; v.push_back({a.tag, (float)(std::llround((a.min_value + u * (a.max_value - a.min_value)) * 100.0) / 100.0)}); }
      hb_font_set_variations(F.font, v.data(), (unsigned)v.size());
    };
    std::vector<double> setA, setB, pd, ps, pe, fullA, fullE, ratio_bytes;
    size_t bytesA = 0, bytesB = 0;
    auto pass_set_A = [&]() { double t0 = now_us(); size_t b = 0; for (unsigned g : F.set) b += encode_only(F, g); double t = now_us() - t0; bytesA = b; return t / F.set.size(); };
    auto pass_set_B = [&](Phases *ph) { double t0 = now_us(); for (unsigned g : F.set) remove_and_encode(F, g, ph); double t = now_us() - t0; return t / F.set.size(); };
    auto pass_full_A = [&]() { double t0 = now_us(); for (unsigned g = 0; g < F.glyphs; g++) encode_only(F, g); return now_us() - t0; };
    auto pass_full_E = [&]() { double t0 = now_us(); for (unsigned g = 0; g < F.glyphs; g++) { if (inset.count(g)) remove_and_encode(F, g, nullptr); else encode_only(F, g); } return now_us() - t0; };
    for (int w = 0; w < WARM; w++) { fresh(); pass_set_A(); pass_set_B(nullptr); pass_full_A(); pass_full_E(); }
    for (int i = 0; i < PAIRS; i++) {
      fresh();
      Phases ph;
      if (i % 2 == 0) { setA.push_back(pass_set_A()); setB.push_back(pass_set_B(&ph)); } else { setB.push_back(pass_set_B(&ph)); setA.push_back(pass_set_A()); }
      pd.push_back(ph.draw / F.set.size()); ps.push_back(ph.simplify / F.set.size()); pe.push_back(ph.encode / F.set.size());
      bytesB = ph.bytes;
      if (i % 2 == 0) { fullA.push_back(pass_full_A()); fullE.push_back(pass_full_E()); } else { fullE.push_back(pass_full_E()); fullA.push_back(pass_full_A()); }
    }
    /* behaviour: removal changes the encoded outline of nearly every overlapping glyph (kills a removal that does nothing) */
    fresh();
    size_t changed = 0;
    for (unsigned g : F.set) if (blob_hash_ish(F, false, g) != blob_hash_ish(F, true, g)) changed++;
    double changed_frac = F.set.empty() ? 0 : (double)changed / F.set.size();
    bool ok = changed_frac >= 0.9; all_tests_ok &= ok;
    char tb[300]; snprintf(tb, sizeof tb, "%s{\"name\":\"removal_changes_outline_%s\",\"pass\":%s,\"detail\":\"%zu of %zu overlapping glyphs encode differently after removal\"}", fi ? "," : "", F.name.c_str(), ok ? "true" : "false", changed, F.set.size());
    tests += tb;
    printf("%-8s set %zu glyphs: encode %.2f us, removal+encode %.2f us (x%.2f; draw %.2f, simplify %.2f, encode %.2f); whole font %.0f -> %.0f us (x%.2f); blob bytes %zu -> %zu; changed %zu/%zu\n",
           F.name.c_str(), F.set.size(), median(setA), median(setB), median(setB) / median(setA), median(pd), median(ps), median(pe), median(fullA), median(fullE), median(fullE) / median(fullA), bytesA, bytesB, changed, F.set.size());
    if (fi) j += ",";
    j += "\"" + F.name + "\":{\"overlap_set_glyphs\":" + std::to_string(F.set.size()) + ",\"font_glyphs\":" + std::to_string(F.glyphs) +
         ",\"set_encode_only_us_per_glyph\":"; arr(j, setA);
    j += ",\"set_removal_plus_encode_us_per_glyph\":"; arr(j, setB);
    j += ",\"set_encode_only_median\":" + num(median(setA)) + ",\"set_removal_plus_encode_median\":" + num(median(setB)) +
         ",\"set_ratio_median\":" + num(median(setB) / median(setA));
    j += ",\"phase_draw_to_skpath_us_per_glyph\":"; arr(j, pd);
    j += ",\"phase_simplify_us_per_glyph\":"; arr(j, ps);
    j += ",\"phase_replay_and_encode_us_per_glyph\":"; arr(j, pe);
    j += ",\"phase_medians_us\":{\"draw_to_skpath\":" + num(median(pd)) + ",\"simplify\":" + num(median(ps)) + ",\"replay_and_encode\":" + num(median(pe)) + "}";
    j += ",\"whole_font_encode_all_us\":"; arr(j, fullA);
    j += ",\"whole_font_removal_on_overlap_set_us\":"; arr(j, fullE);
    j += ",\"whole_font_ratio_median\":" + num(median(fullE) / median(fullA));
    j += ",\"set_blob_bytes_encode_only\":" + std::to_string(bytesA) + ",\"set_blob_bytes_after_removal\":" + std::to_string(bytesB);
    j += ",\"outline_changed_by_removal\":" + std::to_string(changed) + "}";
    hb_gpu_draw_destroy(F.draw); hb_font_destroy(F.font); hb_face_destroy(F.face); hb_blob_destroy(F.blob);
  }
  j += "},\"loadavg_after\":" + num(loadavg()) + ",\"tests\":" + tests + "]}";
  FILE *f = fopen(out.c_str(), "wb"); if (!f) return 2; fwrite(j.data(), 1, j.size(), f); fclose(f);
  printf("wrote %s\n", out.c_str());
  return all_tests_ok ? 0 : 1;
}
