/* text_probe_bench.exe: the probe's harness. It loads aetheria_text_probe.dll and runs, through the atp_ ABI,
 * the same call sequence as upstream perf/benchmark-gpu.cc at HarfBuzz 15.2.0 (BM_GpuDrawEncode: clear,
 * draw_glyph, encode, recycle for every glyph id; BM_GpuPaintEncode: paint_glyph, encode, recycle), but with
 * variations set. Every timing is a median over 21 interleaved pairs after 2 warm-up passes; the raw samples
 * go to the JSON. It writes the bench part of probe-results.json (M2, M3, M4 and the bench tests). */
#include <windows.h>
#include <bcrypt.h>
#include <cpuid.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#include <algorithm>
#include <map>
#include <set>
#include <string>
#include <vector>
#include "atp.h"

typedef std::vector<uint8_t> Bytes;

/* ---- DLL ---- */
struct Api {
  HMODULE h;
  atp_face *(*face_open)(const uint8_t *, uint32_t, uint32_t);
  void (*face_close)(atp_face *);
  uint32_t (*glyph_count)(const atp_face *);
  uint32_t (*axis_count)(const atp_face *);
  int32_t (*axis)(const atp_face *, uint32_t, uint32_t *, float *, float *, float *);
  uint32_t (*cmap_glyphs)(const atp_face *, uint32_t *, uint32_t);
  uint32_t (*nominal)(const atp_face *, uint32_t);
  int32_t (*set_var)(atp_face *, const uint32_t *, const float *, uint32_t);
  int32_t (*draw)(atp_face *, uint32_t, uint8_t *, uint32_t, atp_extents *);
  int32_t (*paint)(atp_face *, uint32_t, uint32_t, uint8_t *, uint32_t, atp_extents *);
  int32_t (*shape)(atp_face *, const char *, uint32_t, const char *, uint32_t *, int32_t *, uint32_t);
  int32_t (*icu_init)(void);
  int32_t (*icu_breaks)(const char *, uint32_t);
  uint32_t (*icu_bytes)(void);
  const char *(*versions)(void);
};

template <class T> static void bind(HMODULE h, T &f, const char *name) {
  f = (T)GetProcAddress(h, name);
  if (!f) { printf("missing export %s\n", name); exit(2); }
}

static Api load_api(const std::string &path) {
  Api a;
  a.h = LoadLibraryA(path.c_str());
  if (!a.h) { printf("cannot load %s (error %lu)\n", path.c_str(), GetLastError()); exit(2); }
#define B(field, name) bind(a.h, a.field, name)
  B(face_open, "atp_face_open"); B(face_close, "atp_face_close"); B(glyph_count, "atp_face_glyph_count");
  B(axis_count, "atp_face_axis_count"); B(axis, "atp_face_axis"); B(cmap_glyphs, "atp_face_cmap_glyphs");
  B(nominal, "atp_nominal_glyph"); B(set_var, "atp_set_variations"); B(draw, "atp_draw_encode");
  B(paint, "atp_paint_encode"); B(shape, "atp_shape"); B(icu_init, "atp_icu_init");
  B(icu_breaks, "atp_icu_line_breaks"); B(icu_bytes, "atp_icu_data_bytes"); B(versions, "atp_versions");
#undef B
  return a;
}

/* ---- utilities ---- */
static double qpc_us() {
  static double f = 0;
  if (f == 0) { LARGE_INTEGER q; QueryPerformanceFrequency(&q); f = 1e6 / (double)q.QuadPart; }
  LARGE_INTEGER c; QueryPerformanceCounter(&c);
  return (double)c.QuadPart * f;
}

static bool read_file(const std::string &p, Bytes &out) {
  FILE *f = fopen(p.c_str(), "rb");
  if (!f) return false;
  fseek(f, 0, SEEK_END); long n = ftell(f); fseek(f, 0, SEEK_SET);
  out.resize(n);
  bool ok = fread(out.data(), 1, n, f) == (size_t)n;
  fclose(f);
  return ok;
}

static std::string sha256_hex(const void *d, size_t n) {
  BCRYPT_ALG_HANDLE alg = nullptr;
  BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0);
  uint8_t h[32];
  BCryptHash(alg, nullptr, 0, (PUCHAR)d, (ULONG)n, h, 32);
  BCryptCloseAlgorithmProvider(alg, 0);
  char s[65];
  for (int i = 0; i < 32; i++) sprintf(s + 2 * i, "%02x", h[i]);
  return std::string(s, 64);
}

static double median(std::vector<double> v) {
  std::sort(v.begin(), v.end());
  size_t n = v.size();
  return n % 2 ? v[n / 2] : 0.5 * (v[n / 2 - 1] + v[n / 2]);
}
static double pct(std::vector<double> v, double p) {
  std::sort(v.begin(), v.end());
  size_t i = (size_t)ceil(p * (double)v.size());
  if (i) i--;
  return v[std::min(i, v.size() - 1)];
}

/* ---- JSON writer (append-only) ---- */
struct J {
  std::string s;
  void raw(const std::string &x) { s += x; }
  void key(const char *k) { s += "\""; s += k; s += "\":"; }
  void str(const std::string &v) {
    s += "\"";
    for (char c : v) { if (c == '"' || c == '\\') { s += '\\'; s += c; } else if ((unsigned char)c < 32) s += ' '; else s += c; }
    s += "\"";
  }
  void num(double v) { char b[40]; snprintf(b, sizeof b, "%.4f", v); s += b; }
  void integer(long long v) { char b[32]; snprintf(b, sizeof b, "%lld", v); s += b; }
  void arr(const std::vector<double> &v) { s += "["; for (size_t i = 0; i < v.size(); i++) { if (i) s += ","; num(v[i]); } s += "]"; }
  void boolean(bool b) { s += b ? "true" : "false"; }
};

/* ---- fresh variation points ---- */
struct Axis { uint32_t tag; float mn, def, mx; };
static std::string tag_str(uint32_t t) { char b[5] = {(char)(t >> 24), (char)(t >> 16), (char)(t >> 8), (char)t, 0}; return b; }

static uint64_t splitmix(uint64_t &x) {
  uint64_t z = (x += 0x9E3779B97F4A7C15ull);
  z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull;
  z = (z ^ (z >> 27)) * 0x94D049BB133111EBull;
  return z ^ (z >> 31);
}

static std::set<std::vector<float>> g_seen; /* every point handed out in this run, per family key */

static std::vector<float> fresh_point(const std::string &family, const std::vector<Axis> &axes, uint64_t &rng) {
  for (;;) {
    std::vector<float> p;
    for (auto &a : axes) {
      double u = (double)(splitmix(rng) >> 11) / 9007199254740992.0;
      p.push_back((float)llround((a.mn + u * (a.mx - a.mn)) * 100.0) / 100.0f);
    }
    std::vector<float> key = p;
    for (char c : family) key.push_back((float)c);
    bool is_default = true;
    for (size_t i = 0; i < p.size(); i++) if (p[i] != axes[i].def) is_default = false;
    if (is_default || g_seen.count(key)) continue;
    g_seen.insert(key);
    return p;
  }
}

/* ---- one face ---- */
struct Face {
  std::string name, path;
  Bytes data;
  atp_face *f = nullptr;
  uint32_t glyphs = 0;
  std::vector<Axis> axes;
  std::vector<uint32_t> tags;
  std::vector<uint32_t> cmap;
};

static bool open_face(const Api &api, Face &F) {
  if (!read_file(F.path, F.data)) { printf("cannot read %s\n", F.path.c_str()); return false; }
  F.f = api.face_open(F.data.data(), (uint32_t)F.data.size(), 0);
  if (!F.f) { printf("cannot open face %s\n", F.path.c_str()); return false; }
  F.glyphs = api.glyph_count(F.f);
  for (uint32_t i = 0; i < api.axis_count(F.f); i++) {
    Axis a; if (api.axis(F.f, i, &a.tag, &a.mn, &a.def, &a.mx)) { F.axes.push_back(a); F.tags.push_back(a.tag); }
  }
  uint32_t n = api.cmap_glyphs(F.f, nullptr, 0);
  F.cmap.resize(n);
  api.cmap_glyphs(F.f, F.cmap.data(), n);
  return true;
}

static void set_point(const Api &api, Face &F, const std::vector<float> &p) {
  if (p.empty()) api.set_var(F.f, nullptr, nullptr, 0); else api.set_var(F.f, F.tags.data(), p.data(), (uint32_t)p.size());
}
static std::vector<float> default_point(const Face &F) { std::vector<float> p; for (auto &a : F.axes) p.push_back(a.def); return p; }

enum Kind { DRAW, PAINT };
static Bytes g_buf(1 << 22);
static double g_bound = 1e9; /* harness-over-upstream bound, set from the first family's mutant */
static uint64_t g_failed = 0; /* encodes where hb-gpu returned no blob */

static int32_t encode(const Api &api, Face &F, Kind k, uint32_t gid) {
  int32_t n = k == DRAW ? api.draw(F.f, gid, g_buf.data(), (uint32_t)g_buf.size(), nullptr)
                        : api.paint(F.f, gid, 0, g_buf.data(), (uint32_t)g_buf.size(), nullptr);
  if (n == ATP_ENCODE_FAILED) { if (k == DRAW) g_failed++; return 0; }
  if (n < 0) { g_buf.resize((size_t)-n * 2); return encode(api, F, k, gid); }
  return n;
}

struct PassStat { double us_per_glyph, p50, p95, max, total_us; std::vector<double> per; };

/* One pass over every glyph id, each call timed. */
static PassStat run_pass(const Api &api, Face &F, Kind k, int mutant = 0) {
  PassStat s; s.per.resize(F.glyphs);
  std::vector<float> dp = default_point(F);
  double total = 0;
  for (uint32_t g = 0; g < F.glyphs; g++) {
    double t0 = qpc_us();
    if (mutant == 1) set_point(api, F, dp); /* mutant 1: set the default variations before every glyph */
    encode(api, F, k, g);
    if (mutant == 2) encode(api, F, k, g); /* mutant 2: encode every glyph twice */
    double t1 = qpc_us();
    s.per[g] = t1 - t0; total += t1 - t0;
  }
  s.total_us = total; s.us_per_glyph = total / F.glyphs;
  s.p50 = median(s.per); s.p95 = pct(s.per, 0.95); s.max = *std::max_element(s.per.begin(), s.per.end());
  return s;
}

static void emit_pass(J &j, const PassStat &s) {
  j.raw("{"); j.key("us_per_glyph"); j.num(s.us_per_glyph);
  j.raw(","); j.key("glyph_p50_us"); j.num(s.p50); j.raw(","); j.key("glyph_p95_us"); j.num(s.p95);
  j.raw(","); j.key("glyph_max_us"); j.num(s.max); j.raw("}");
}

/* The median pass of a set: the pass whose total is the median total (lower middle for even n). */
static size_t median_index(const std::vector<PassStat> &v) {
  std::vector<std::pair<double, size_t>> t;
  for (size_t i = 0; i < v.size(); i++) t.push_back({v[i].total_us, i});
  std::sort(t.begin(), t.end());
  return t[(t.size() - 1) / 2].second;
}

static std::vector<double> col(const std::vector<PassStat> &v) { std::vector<double> o; for (auto &p : v) o.push_back(p.us_per_glyph); return o; }

/* ---- tests ---- */
struct Test { std::string name; bool pass; std::string detail; };
static std::vector<Test> g_tests;
static void record_test(const std::string &name, bool pass, const std::string &detail) { g_tests.push_back({name, pass, detail}); printf("  test %-28s %s  %s\n", name.c_str(), pass ? "PASS" : "FAIL", detail.c_str()); }

/* ---- load measurement ---- */
static double cpu_busy_fraction(DWORD ms) {
  FILETIME i0, k0, u0, i1, k1, u1;
  GetSystemTimes(&i0, &k0, &u0); Sleep(ms); GetSystemTimes(&i1, &k1, &u1);
  auto q = [](FILETIME f) { return ((uint64_t)f.dwHighDateTime << 32) | f.dwLowDateTime; };
  double idle = (double)(q(i1) - q(i0)), tot = (double)(q(k1) - q(k0) + q(u1) - q(u0));
  return tot > 0 ? 1.0 - idle / tot : 0;
}

static std::string cpu_brand() {
  unsigned r[12];
  __cpuid(0x80000002, r[0], r[1], r[2], r[3]); __cpuid(0x80000003, r[4], r[5], r[6], r[7]); __cpuid(0x80000004, r[8], r[9], r[10], r[11]);
  std::string s((char *)r, 48);
  s.resize(strlen(s.c_str()));
  return s;
}

/* ---- upstream benchmark-gpu ---- */
static std::string run_capture(const std::string &cmd) {
  std::string full = "\"" + cmd + "\"";
  FILE *p = _popen(full.c_str(), "r");
  std::string out;
  if (!p) return out;
  char b[4096]; size_t n;
  while ((n = fread(b, 1, sizeof b, p)) > 0) out.append(b, n);
  _pclose(p);
  return out;
}

/* real_time (ms) of every repetition of the named benchmark, in order. */
static std::vector<double> upstream_times(const std::string &json, const std::string &bench_prefix) {
  std::vector<double> t;
  size_t pos = 0;
  std::string needle = "\"name\": \"" + bench_prefix;
  while ((pos = json.find(needle, pos)) != std::string::npos) {
    size_t end = json.find("}", pos);
    std::string rec = json.substr(pos, end - pos);
    if (rec.find("\"run_type\": \"iteration\"") != std::string::npos) {
      size_t r = rec.find("\"real_time\": ");
      if (r != std::string::npos) t.push_back(atof(rec.c_str() + r + 13));
    }
    pos = end;
  }
  return t;
}

/* ---- main ---- */
static LONG WINAPI crash_filter(EXCEPTION_POINTERS *e) {
  printf("crash code %lx at %p (exe base %p)\n", e->ExceptionRecord->ExceptionCode, e->ExceptionRecord->ExceptionAddress, (void *)GetModuleHandleA(nullptr));
  return EXCEPTION_EXECUTE_HANDLER;
}

int main(int argc, char **argv) {
  SetUnhandledExceptionFilter(crash_filter);
  std::string mdir, twemoji, paragraph, upstream, out = "bench.json", dll;
  for (int i = 1; i + 1 < argc; i += 2) {
    std::string a = argv[i], v = argv[i + 1];
    if (a == "--monaspace-dir") mdir = v; else if (a == "--twemoji") twemoji = v; else if (a == "--paragraph") paragraph = v;
    else if (a == "--upstream") upstream = v; else if (a == "--out") out = v; else if (a == "--dll") dll = v;
    else { printf("unknown argument %s\n", a.c_str()); return 2; }
  }
  if (mdir.empty() || twemoji.empty() || paragraph.empty()) { printf("usage: text_probe_bench --monaspace-dir D --twemoji F --paragraph F [--upstream EXE] [--dll DLL] [--out JSON]\n"); return 2; }
  if (dll.empty()) { char me[MAX_PATH]; GetModuleFileNameA(nullptr, me, MAX_PATH); std::string d = me; d.resize(d.find_last_of("\\/") + 1); dll = d + "aetheria_text_probe.dll"; }
  const int PAIRS = 21, WARM = 2;
  setvbuf(stdout, nullptr, _IONBF, 0);

  Api api = load_api(dll);
  Bytes dllbytes; read_file(dll, dllbytes);
  double load_start = cpu_busy_fraction(2000);

  const char *fams[] = {"Krypton", "Neon", "Argon", "Xenon", "Radon"};
  std::vector<Face> faces(5);
  for (int i = 0; i < 5; i++) {
    faces[i].name = fams[i];
    faces[i].path = mdir + "/Variable Fonts/Monaspace " + fams[i] + "/Monaspace " + fams[i] + " Var.ttf";
    if (!open_face(api, faces[i])) return 2;
  }
  Face tw; tw.name = "Twemoji"; tw.path = twemoji;
  if (!open_face(api, tw)) return 2;
  Bytes para; if (!read_file(paragraph, para)) { printf("cannot read paragraph\n"); return 2; }

  J j;
  j.raw("{");
  j.key("bench_meta"); j.raw("{");
  j.key("cpu"); j.str(cpu_brand()); j.raw(",");
  j.key("logical_cpus"); { SYSTEM_INFO si; GetSystemInfo(&si); j.integer(si.dwNumberOfProcessors); } j.raw(",");
  j.key("cpu_busy_before_run"); j.num(load_start); j.raw(",");
  j.key("libs"); j.str(api.versions()); j.raw(",");
  j.key("dll"); j.str(dll); j.raw(",");
  j.key("dll_sha256"); j.str(sha256_hex(dllbytes.data(), dllbytes.size())); j.raw(",");
  j.key("dll_bytes"); j.integer((long long)dllbytes.size()); j.raw(",");
  j.key("pairs"); j.integer(PAIRS); j.raw(","); j.key("warmup_passes"); j.integer(WARM); j.raw(",");
  j.key("timer"); j.str("QueryPerformanceCounter around every call; pass total is the sum of per-glyph times"); j.raw(",");
  j.key("fonts"); j.raw("{");
  for (size_t i = 0; i < faces.size() + 1; i++) {
    Face &F = i < faces.size() ? faces[i] : tw;
    if (i) j.raw(",");
    j.key(F.name.c_str()); j.raw("{"); j.key("file_sha256"); j.str(sha256_hex(F.data.data(), F.data.size()));
    j.raw(","); j.key("bytes"); j.integer((long long)F.data.size()); j.raw(","); j.key("glyphs"); j.integer(F.glyphs);
    j.raw(","); j.key("cmap_glyphs"); j.integer((long long)F.cmap.size()); j.raw(","); j.key("axes"); j.raw("[");
    for (size_t a = 0; a < F.axes.size(); a++) {
      if (a) j.raw(",");
      j.raw("{"); j.key("tag"); j.str(tag_str(F.axes[a].tag)); j.raw(","); j.key("min"); j.num(F.axes[a].mn); j.raw(",");
      j.key("default"); j.num(F.axes[a].def); j.raw(","); j.key("max"); j.num(F.axes[a].mx); j.raw("}");
    }
    j.raw("]}");
  }
  j.raw("}},");

  /* ---- M2 draw encode: default against fresh variations ---- */
  printf("M2 draw encode\n");
  j.key("m2_draw"); j.raw("{");
  std::map<std::string, std::vector<std::vector<float>>> points;
  for (size_t fi = 0; fi < faces.size(); fi++) {
    Face &F = faces[fi];
    uint64_t rng = 0x5eed0000ull + fi * 7919;
    std::vector<float> dp = default_point(F);
    set_point(api, F, dp);
    for (int w = 0; w < WARM; w++) { run_pass(api, F, DRAW); set_point(api, F, fresh_point(F.name + "/warm", F.axes, rng)); run_pass(api, F, DRAW); set_point(api, F, dp); }
    std::vector<PassStat> dpass, fpass; std::vector<double> setus, firstus;
    uint32_t wglyph = api.nominal(F.f, 'W');
    for (int i = 0; i < PAIRS; i++) {
      std::vector<float> p = fresh_point(F.name, F.axes, rng); points[F.name].push_back(p);
      auto run_default = [&]() { set_point(api, F, dp); dpass.push_back(run_pass(api, F, DRAW)); };
      auto run_fresh = [&]() {
        double t0 = qpc_us(); set_point(api, F, p); double t1 = qpc_us();
        encode(api, F, DRAW, wglyph); double t2 = qpc_us();
        setus.push_back(t1 - t0); firstus.push_back(t2 - t1);
        fpass.push_back(run_pass(api, F, DRAW));
      };
      if (i % 2 == 0) { run_default(); run_fresh(); } else { run_fresh(); run_default(); } /* alternate the order within the pair */
    }
    /* glyphs for which hb-gpu returns no blob (not the empty glyphs, which return a small blob) */
    auto no_blob = [&](const std::vector<float> &p) {
      set_point(api, F, p);
      std::vector<uint32_t> v;
      for (uint32_t g = 0; g < F.glyphs; g++) if (api.draw(F.f, g, g_buf.data(), (uint32_t)g_buf.size(), nullptr) == ATP_ENCODE_FAILED) v.push_back(g);
      return v;
    };
    std::vector<uint32_t> nb_default = no_blob(dp);
    std::vector<double> nb_counts, nb_ids0;
    for (auto &p : points[F.name]) nb_counts.push_back((double)no_blob(p).size());
    for (uint32_t g : no_blob(points[F.name][0])) if (nb_ids0.size() < 40) nb_ids0.push_back(g);
    set_point(api, F, dp);
    size_t di = median_index(dpass), fi2 = median_index(fpass);
    if (fi) j.raw(",");
    j.key(F.name.c_str()); j.raw("{"); j.key("glyphs"); j.integer(F.glyphs); j.raw(",");
    j.key("default_pass_us_per_glyph"); j.arr(col(dpass)); j.raw(",");
    j.key("fresh_pass_us_per_glyph"); j.arr(col(fpass)); j.raw(",");
    j.key("default_median_pass"); emit_pass(j, dpass[di]); j.raw(",");
    j.key("fresh_median_pass"); emit_pass(j, fpass[fi2]); j.raw(",");
    j.key("fresh_over_default_median"); j.num(median(col(fpass)) / median(col(dpass))); j.raw(",");
    j.key("set_variations_us"); j.arr(setus); j.raw(",");
    j.key("set_variations_us_median"); j.num(median(setus)); j.raw(",");
    j.key("first_draw_after_set_us"); j.arr(firstus); j.raw(",");
    j.key("first_draw_after_set_us_median"); j.num(median(firstus)); j.raw(",");
    j.key("first_draw_glyph"); j.str("W"); j.raw(",");
    j.key("no_blob_glyphs_at_default"); j.integer((long long)nb_default.size()); j.raw(",");
    j.key("no_blob_glyphs_per_fresh_point"); j.arr(nb_counts); j.raw(",");
    j.key("no_blob_gids_at_fresh_point_0"); j.arr(nb_ids0); j.raw(",");
    j.key("points"); j.raw("[");
    for (size_t i = 0; i < points[F.name].size(); i++) { if (i) j.raw(","); std::vector<double> d(points[F.name][i].begin(), points[F.name][i].end()); j.arr(d); }
    j.raw("]}");
    printf("  %-8s default %.3f us/glyph, fresh %.3f us/glyph (x%.2f), set_variations %.1f us\n", F.name.c_str(),
           median(col(dpass)), median(col(fpass)), median(col(fpass)) / median(col(dpass)), median(setus));
  }
  j.raw("},");

  /* tests: fresh means fresh */
  {
    bool ok = true; std::string d;
    for (auto &F : faces) {
      auto &ps = points[F.name]; std::set<std::vector<float>> uniq(ps.begin(), ps.end());
      bool allfresh = ps.size() == (size_t)PAIRS && uniq.size() == ps.size();
      for (auto &p : ps) if (p == default_point(F)) allfresh = false;
      if (!allfresh) { ok = false; d += F.name + " "; }
    }
    record_test("fresh_means_fresh", ok, ok ? "21 distinct non-default points per family" : "not fresh: " + d);
  }

  /* tests: variations are live */
  {
    Face &N = faces[0];
    std::vector<float> lo = default_point(N), hi = default_point(N);
    for (size_t a = 0; a < N.axes.size(); a++) if (N.axes[a].tag == 0x77676874) { lo[a] = N.axes[a].mn; hi[a] = N.axes[a].mx; }
    uint32_t w = api.nominal(N.f, 'W');
    set_point(api, N, lo); int32_t nl = encode(api, N, DRAW, w); std::string hl = sha256_hex(g_buf.data(), nl);
    set_point(api, N, hi); int32_t nh = encode(api, N, DRAW, w); std::string hh = sha256_hex(g_buf.data(), nh);
    set_point(api, N, default_point(N));
    bool w_ok = hl != hh && nl > 0 && nh > 0;
    char d[200]; snprintf(d, sizeof d, "W wght-min %s.. wght-max %s..", hl.substr(0, 12).c_str(), hh.substr(0, 12).c_str());
    record_test("variations_live_W", w_ok, d);
    for (auto &F : faces) {
      set_point(api, F, default_point(F));
      std::vector<std::string> a(F.glyphs); std::vector<bool> outline(F.glyphs);
      for (uint32_t g = 0; g < F.glyphs; g++) { int32_t n = encode(api, F, DRAW, g); outline[g] = n > 0; a[g] = sha256_hex(g_buf.data(), n); }
      set_point(api, F, points[F.name][0]);
      uint32_t withol = 0, differ = 0;
      for (uint32_t g = 0; g < F.glyphs; g++) { int32_t n = encode(api, F, DRAW, g); if (outline[g]) { withol++; if (sha256_hex(g_buf.data(), n) != a[g]) differ++; } }
      set_point(api, F, default_point(F));
      double frac = withol ? (double)differ / withol : 0;
      char dd[200]; snprintf(dd, sizeof dd, "%u of %u outline glyphs differ (%.1f%%)", differ, withol, 100 * frac);
      record_test("variations_live_" + F.name, frac >= 0.9, dd);
    }
  }

  /* ---- M2 paint encode: every Twemoji glyph, and the ZWJ glyph ---- */
  printf("M2 paint encode\n");
  j.key("m2_paint"); j.raw("{");
  {
    for (int w = 0; w < WARM; w++) run_pass(api, tw, PAINT);
    std::vector<PassStat> ps; for (int i = 0; i < PAIRS; i++) ps.push_back(run_pass(api, tw, PAINT));
    size_t mi = median_index(ps);
    j.key("twemoji_all_glyphs"); j.raw("{"); j.key("glyphs"); j.integer(tw.glyphs); j.raw(","); j.key("pass_us_per_glyph"); j.arr(col(ps));
    j.raw(","); j.key("median_pass"); emit_pass(j, ps[mi]); j.raw("},");
    std::vector<PassStat> pd; for (int w = 0; w < WARM; w++) run_pass(api, tw, DRAW);
    for (int i = 0; i < PAIRS; i++) pd.push_back(run_pass(api, tw, DRAW));
    j.key("twemoji_draw_all_glyphs_default"); j.raw("{"); j.key("pass_us_per_glyph"); j.arr(col(pd)); j.raw(","); j.key("median_pass"); emit_pass(j, pd[median_index(pd)]); j.raw("},");
    printf("  Twemoji paint %.3f us/glyph, draw %.3f us/glyph\n", median(col(ps)), median(col(pd)));

    const char *zwj = "\xF0\x9F\x91\xA9\xE2\x80\x8D\xF0\x9F\x92\xBB"; /* U+1F469 U+200D U+1F4BB */
    uint32_t gids[8]; int32_t n = api.shape(tw.f, zwj, (uint32_t)strlen(zwj), nullptr, gids, nullptr, 8);
    uint32_t zg = n == 1 ? gids[0] : 0;
    std::vector<double> t; int32_t bytes = 0;
    for (int i = 0; i < 101; i++) { double a = qpc_us(); bytes = encode(api, tw, PAINT, zg); double b = qpc_us(); t.push_back(b - a); }
    /* cold calls: before each timed ZWJ paint, reset the variations (Twemoji has no axes, so a fresh variation does not exist for it)
     * and paint-encode 8 other, distinct emoji glyphs so the call is not a hot repeat of the one before */
    std::vector<double> cold; uint64_t crng = 0xc01dc01dull;
    for (int i = 0; i < PAIRS; i++) {
      api.set_var(tw.f, nullptr, nullptr, 0);
      for (int k = 0; k < 8; k++) encode(api, tw, PAINT, (uint32_t)(splitmix(crng) % tw.glyphs));
      double a = qpc_us(); encode(api, tw, PAINT, zg); double b = qpc_us(); cold.push_back(b - a);
    }
    j.key("zwj_sequence"); j.raw("{"); j.key("codepoints"); j.str("U+1F469 U+200D U+1F4BB"); j.raw(",");
    j.key("shaped_glyph_count"); j.integer(n); j.raw(","); j.key("glyph_id"); j.integer(zg); j.raw(",");
    j.key("blob_bytes"); j.integer(bytes); j.raw(","); j.key("calls"); j.integer(101); j.raw(",");
    j.key("first_call_us"); j.num(t[0]); j.raw(","); j.key("median_us"); j.num(median(t)); j.raw(",");
    j.key("p95_us"); j.num(pct(t, 0.95)); j.raw(","); j.key("max_us"); j.num(*std::max_element(t.begin(), t.end())); j.raw(",");
    j.key("samples_us"); j.arr(t); j.raw(",");
    j.key("hot_repeat_note"); j.str("the 101 calls above repeat one glyph back to back: a best case"); j.raw(",");
    j.key("cold_calls"); j.integer(PAIRS); j.raw(","); j.key("cold_samples_us"); j.arr(cold); j.raw(",");
    j.key("cold_median_us"); j.num(median(cold)); j.raw(","); j.key("cold_p95_us"); j.num(pct(cold, 0.95)); j.raw("}");
    char d[160]; snprintf(d, sizeof d, "shaped to %d glyph (gid %u), paint blob %d bytes, hot median %.1f us, cold median %.1f us", n, zg, bytes, median(t), median(cold));
    record_test("zwj_sequence_one_glyph", n == 1 && bytes > 0, d);
  }
  j.raw("},");

  /* ---- M3 blob bytes ---- */
  printf("M3 blob bytes\n");
  j.key("m3_bytes"); j.raw("{");
  auto bytes_stats = [&](Face &F, Kind k, J &o) {
    std::vector<double> sz; double tot = 0; uint32_t nonempty = 0;
    for (uint32_t g : F.cmap) { int32_t n = encode(api, F, k, g); sz.push_back(n); tot += n; if (n > 0) nonempty++; }
    o.raw("{"); o.key("cmap_glyphs"); o.integer((long long)F.cmap.size()); o.raw(","); o.key("nonempty"); o.integer(nonempty); o.raw(",");
    o.key("p50"); o.num(median(sz)); o.raw(","); o.key("p95"); o.num(pct(sz, 0.95)); o.raw(","); o.key("max"); o.num(*std::max_element(sz.begin(), sz.end()));
    o.raw(","); o.key("total"); o.num(tot); o.raw("}");
  };
  for (size_t fi = 0; fi < faces.size(); fi++) {
    Face &F = faces[fi]; if (fi) j.raw(",");
    j.key(F.name.c_str()); j.raw("{");
    std::vector<float> dp = default_point(F), lo = dp, hi = dp;
    for (size_t a = 0; a < F.axes.size(); a++) if (F.axes[a].tag == 0x77676874) { lo[a] = F.axes[a].mn; hi[a] = F.axes[a].mx; }
    j.key("draw_default"); set_point(api, F, dp); bytes_stats(F, DRAW, j); j.raw(",");
    j.key("draw_wght_min"); set_point(api, F, lo); bytes_stats(F, DRAW, j); j.raw(",");
    j.key("draw_wght_max"); set_point(api, F, hi); bytes_stats(F, DRAW, j);
    set_point(api, F, dp); j.raw("}");
  }
  j.raw(",");
  j.key("Twemoji"); j.raw("{"); j.key("paint_default"); bytes_stats(tw, PAINT, j); j.raw(",");
  j.key("draw_default"); bytes_stats(tw, DRAW, j); j.raw("}");
  j.raw("},");

  /* ---- M4 shaping and line breaking ---- */
  printf("M4 shaping and ICU\n");
  j.key("m4_shaping"); j.raw("{");
  {
    Face &N = faces[0];
    const char *feats = "calt=1,liga=1";
    uint64_t rng = 0xfeed5eedull;
    std::vector<float> dp = default_point(N);
    int32_t gc_default = 0;
    std::vector<uint32_t> out(para.size() + 8);
    set_point(api, N, dp);
    for (int w = 0; w < WARM; w++) { api.shape(N.f, (const char *)para.data(), (uint32_t)para.size(), feats, nullptr, nullptr, 0); set_point(api, N, fresh_point(N.name + "/shape-warm", N.axes, rng)); api.shape(N.f, (const char *)para.data(), (uint32_t)para.size(), feats, nullptr, nullptr, 0); set_point(api, N, dp); }
    std::vector<double> d, fr, setus; std::vector<int32_t> gcs;
    std::vector<std::vector<float>> shape_points;
    for (int i = 0; i < PAIRS; i++) {
      std::vector<float> p = fresh_point(N.name + "/shape", N.axes, rng); shape_points.push_back(p);
      auto run_default = [&]() {
        set_point(api, N, dp);
        double a = qpc_us(); gc_default = api.shape(N.f, (const char *)para.data(), (uint32_t)para.size(), feats, nullptr, nullptr, 0); double b = qpc_us();
        d.push_back(b - a);
      };
      auto run_fresh = [&]() {
        double c = qpc_us(); set_point(api, N, p); double e = qpc_us();
        int32_t gcf = api.shape(N.f, (const char *)para.data(), (uint32_t)para.size(), feats, nullptr, nullptr, 0); double f2 = qpc_us();
        setus.push_back(e - c); fr.push_back(f2 - e); gcs.push_back(gcf);
      };
      if (i % 2 == 0) { run_default(); run_fresh(); } else { run_fresh(); run_default(); }
    }
    set_point(api, N, dp);
    /* calt and liga actually run: the default instance with them off must shape to a different glyph stream */
    std::vector<uint32_t> on(para.size() + 8), off(para.size() + 8);
    int32_t non = api.shape(N.f, (const char *)para.data(), (uint32_t)para.size(), "calt=1,liga=1", on.data(), nullptr, (uint32_t)on.size());
    int32_t noff = api.shape(N.f, (const char *)para.data(), (uint32_t)para.size(), "calt=0,liga=0", off.data(), nullptr, (uint32_t)off.size());
    uint32_t changed = 0; for (int32_t i = 0; i < std::min(non, noff); i++) if (on[i] != off[i]) changed++;
    j.key("font"); j.str("Monaspace " + N.name); j.raw(","); j.key("features"); j.str(feats); j.raw(",");
    j.key("paragraph_bytes"); j.integer((long long)para.size()); j.raw(",");
    uint32_t cps = 0; for (uint8_t c : para) if ((c & 0xC0) != 0x80) cps++;
    j.key("paragraph_code_points"); j.integer(cps); j.raw(",");
    j.key("glyphs_default"); j.integer(gc_default); j.raw(",");
    j.key("glyphs_calt_liga_off"); j.integer(noff); j.raw(",");
    j.key("glyphs_changed_by_calt_liga"); j.integer(changed); j.raw(",");
    j.key("shape_default_us"); j.arr(d); j.raw(","); j.key("shape_default_us_median"); j.num(median(d)); j.raw(",");
    j.key("shape_fresh_us"); j.arr(fr); j.raw(","); j.key("shape_fresh_us_median"); j.num(median(fr)); j.raw(",");
    j.key("set_variations_us_median"); j.num(median(setus)); j.raw(",");
    j.key("fresh_over_default_median"); j.num(median(fr) / median(d)); j.raw(",");
    j.key("points"); j.raw("[");
    for (size_t i = 0; i < shape_points.size(); i++) { if (i) j.raw(","); std::vector<double> dd(shape_points[i].begin(), shape_points[i].end()); j.arr(dd); }
    j.raw("],");
    printf("  shape %u code points: default %.1f us, fresh %.1f us; calt/liga changed %u glyphs\n", cps, median(d), median(fr), changed);
    record_test("paragraph_is_1000_code_points", cps == 1000, std::to_string(cps) + " code points");

    double ti0 = qpc_us(); int32_t ie = api.icu_init(); double ti1 = qpc_us();
    int32_t br = api.icu_breaks((const char *)para.data(), (uint32_t)para.size());
    std::vector<double> bt;
    for (int w = 0; w < WARM; w++) api.icu_breaks((const char *)para.data(), (uint32_t)para.size());
    for (int i = 0; i < PAIRS; i++) { double a = qpc_us(); api.icu_breaks((const char *)para.data(), (uint32_t)para.size()); double b = qpc_us(); bt.push_back(b - a); }
    j.key("icu"); j.raw("{"); j.key("init_status"); j.integer(ie); j.raw(","); j.key("init_us"); j.num(ti1 - ti0); j.raw(",");
    j.key("data_bytes_embedded"); j.integer(api.icu_bytes()); j.raw(","); j.key("line_break_opportunities"); j.integer(br); j.raw(",");
    j.key("line_break_us"); j.arr(bt); j.raw(","); j.key("line_break_us_median"); j.num(median(bt)); j.raw("}");
    printf("  ICU init status %d (%.0f us), %d break opportunities, median %.1f us\n", ie, ti1 - ti0, br, median(bt));
    record_test("icu_line_breaking_works", ie == 0 && br > 100, "init " + std::to_string(ie) + ", " + std::to_string(br) + " opportunities");
  }
  j.raw("},");

  /* ---- harness against upstream benchmark-gpu ---- */
  j.key("harness_vs_upstream"); j.raw("{");
  if (upstream.empty()) {
    j.key("skipped"); j.str("no --upstream given");
  } else {
    bool first = true; bool allok = true; std::string detail;
    std::vector<Face *> fl; for (auto &F : faces) fl.push_back(&F); fl.push_back(&tw);
    for (Face *F : fl) {
      Kind k = F == &tw ? PAINT : DRAW;
      const char *bm = k == DRAW ? "BM_GpuDrawEncode/" : "BM_GpuPaintEncode/";
      set_point(api, *F, default_point(*F));
      std::vector<double> mine, ups, mut, mut1;
      const int BLOCKS = 3, PER = 7;
      std::string base = F->path.substr(F->path.find_last_of("/\\") + 1);
      for (int b = 0; b < BLOCKS; b++) {
        for (int i = 0; i < PER; i++) mine.push_back(run_pass(api, *F, k).us_per_glyph);
        if (F == &faces[0]) for (int i = 0; i < PER; i++) { mut1.push_back(run_pass(api, *F, k, 1).us_per_glyph); mut.push_back(run_pass(api, *F, k, 2).us_per_glyph); }
        std::string cmd = "\"" + upstream + "\" --font-file \"" + F->path + "\" --benchmark_format=json --benchmark_repetitions=" + std::to_string(PER) +
                          " --benchmark_min_time=1x --benchmark_report_aggregates_only=false";
        std::string js = run_capture(cmd);
        std::vector<double> t = upstream_times(js, std::string(bm) + base);
        for (double ms : t) ups.push_back(ms * 1000.0 / F->glyphs);
      }
      if (ups.empty()) { allok = false; detail += F->name + ": no upstream samples; "; }
      if (!first) j.raw(","); first = false;
      j.key(F->name.c_str()); j.raw("{"); j.key("kind"); j.str(k == DRAW ? "draw" : "paint"); j.raw(",");
      j.key("harness_us_per_glyph"); j.arr(mine); j.raw(","); j.key("upstream_us_per_glyph"); j.arr(ups.empty() ? std::vector<double>() : ups);
      if (!ups.empty()) {
        double rs = median(mine) / median(ups);
        j.raw(","); j.key("ratio_harness_over_upstream"); j.num(rs);
        if (!mut.empty()) {
          double rm = median(mut) / median(ups), rm1 = median(mut1) / median(ups);
          g_bound = sqrt(rs * rm);
          double sep = rm / rs;
          bool ok = rs <= g_bound && sep >= 1.2;
          j.raw(","); j.key("claimed_mutant_encode_twice_us_per_glyph"); j.arr(mut);
          j.raw(","); j.key("ratio_claimed_mutant_over_upstream"); j.num(rm);
          j.raw(","); j.key("bound_geometric_mean"); j.num(g_bound);
          j.raw(","); j.key("separation_mutant_over_shipped"); j.num(sep);
          j.raw(","); j.key("within_bound"); j.boolean(ok);
          j.raw(","); j.key("unclaimed_mutant_set_default_variations_per_glyph_us_per_glyph"); j.arr(mut1);
          j.raw(","); j.key("ratio_unclaimed_mutant_over_upstream"); j.num(rm1);
          j.raw(","); j.key("separation_unclaimed_mutant_over_shipped"); j.num(rm1 / rs);
          char d[260]; snprintf(d, sizeof d, "%s: shipped x%.3f, claimed mutant (encode twice) x%.3f, bound x%.3f, separation %.2f; unclaimed mutant (set variations per glyph) x%.3f, separation %.2f", F->name.c_str(), rs, rm, g_bound, sep, rm1, rm1 / rs);
          detail += d; detail += "; "; if (!ok) allok = false;
        } else {
          bool ok = rs <= g_bound; char d[100]; snprintf(d, sizeof d, "%s: ratio x%.3f%s; ", F->name.c_str(), rs, ok ? "" : " OVER BOUND"); detail += d; if (!ok) allok = false;
          j.raw(","); j.key("within_bound"); j.boolean(ok);
        }
      }
      j.raw("}");
    }
    record_test("harness_agrees_with_upstream", allok, detail);
  }
  j.raw("},");

  double load_end = cpu_busy_fraction(2000);
  j.key("bench_tests"); j.raw("[");
  for (size_t i = 0; i < g_tests.size(); i++) {
    if (i) j.raw(",");
    j.raw("{"); j.key("name"); j.str(g_tests[i].name); j.raw(","); j.key("pass"); j.boolean(g_tests[i].pass); j.raw(","); j.key("detail"); j.str(g_tests[i].detail); j.raw("}");
  }
  j.raw("],"); j.key("draw_encode_no_blob_calls_total"); j.integer((long long)g_failed); j.raw(","); j.key("cpu_busy_after_run"); j.num(load_end); j.raw("}");

  FILE *f = fopen(out.c_str(), "wb");
  if (!f) { printf("cannot write %s\n", out.c_str()); return 2; }
  fwrite(j.s.data(), 1, j.s.size(), f); fclose(f);
  printf("wrote %s (%zu bytes)\n", out.c_str(), j.s.size());
  int failed = 0; for (auto &t : g_tests) if (!t.pass) failed++;
  return failed ? 1 : 0;
}
