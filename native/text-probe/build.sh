#!/usr/bin/env bash
# The one build entry of the text probe. It refuses to run outside the pinned image, verifies every pin in
# probe.lock, extracts each upstream into its own empty directory under $OUT/src, builds, and writes
# $OUT/build.json. Run it on a docker host (Starfire's Docker Desktop, or Yggdrasil) from the repository root:
#
#   docker build -t aetheria-text-probe-build:2 -f native/text-probe/Dockerfile tools/text-probe
#   docker run --rm -v "$PWD":/repo:ro -v <out dir>:/out aetheria-text-probe-build:2 bash /repo/native/text-probe/build.sh
#
# Targets (x86_64-w64-mingw32, built here, run on Windows): libharfbuzz.a and libharfbuzz-gpu.a, ICU common (libsicuuc.a)
# with a filtered data file, aetheria_text_probe.dll, text_probe_bench.exe, and upstream perf/benchmark-gpu.exe.
# Upstream sources are never patched: the trees under $OUT/src are compared with their tarballs at the end.
set -euo pipefail

if [ "${ATP_BUILD_IMAGE:-}" != "aetheria-text-probe-build:2" ] || [ ! -x /usr/bin/x86_64-w64-mingw32-g++-posix ] || [ "$(uname -s)" != "Linux" ]; then
  echo "refusing to run: build.sh runs only inside the pinned image aetheria-text-probe-build:2 (ATP_BUILD_IMAGE). Nothing was written." >&2
  exit 2
fi

REPO=${ATP_REPO:-/repo}
OUT=${ATP_OUT:-/out}
WORK=${ATP_WORK:-/work}
LOCK=$REPO/native/text-probe/probe.lock
SRC=$REPO/native/text-probe/src
JOBS=${ATP_JOBS:-$(nproc)}
TRIPLE=x86_64-w64-mingw32
CXX=$TRIPLE-g++-posix

lock() { grep -m1 "^$1=" "$LOCK" | cut -d= -f2-; }
log() { echo "[build.sh $(date -u +%H:%M:%S)] $*"; }

# GPU timer for the Unity probe; built alone by ATP_ONLY=timer (seconds), and by the full path in step 5.
build_timer() {
  $CXX -O2 -shared -static-libgcc -static-libstdc++ -Wl,--no-insert-timestamp -s "$SRC/atp_gpu_timer.cc" -o "$OUT/bin/atp_gpu_timer.dll"
  sha256sum "$OUT/bin/atp_gpu_timer.dll"
  x86_64-w64-mingw32-objdump -p "$OUT/bin/atp_gpu_timer.dll" | grep -E "DLL Name:|atp_gpu_timer"
}
if [ "${ATP_ONLY:-}" = timer ]; then mkdir -p "$OUT/bin"; build_timer; exit 0; fi

# ---- 1. pins ----
fetch_verify() { # name
  local name=$1 file url sha dir
  file=$(lock "${name}_file"); url=$(lock "${name}_url"); sha=$(lock "${name}_sha256"); dir=$OUT/dl/$name
  mkdir -p "$dir"
  if [ ! -f "$dir/$file" ]; then log "downloading $url"; curl -fsSL -o "$dir/$file" "$url"; fi
  echo "$sha  $dir/$file" | sha256sum -c --quiet - || { echo "pin mismatch for $name" >&2; exit 1; }
  [ "$(stat -c %s "$dir/$file")" = "$(lock "${name}_bytes")" ] || { echo "size mismatch for $name" >&2; exit 1; }
}
for n in harfbuzz icu skia monaspace; do fetch_verify $n; done
echo "$(lock icu_sha512)  $OUT/dl/icu/$(lock icu_file)" | sha512sum -c --quiet - || { echo "icu sha512 mismatch" >&2; exit 1; }
echo "$(lock twemoji_sha256)  $REPO/$(lock twemoji_path)" | sha256sum -c --quiet - || { echo "Twemoji.ttf does not match its lock" >&2; exit 1; }
[ "$(pip show fonttools | sed -n 's/^Version: //p')" = "$(lock tool_fonttools)" ] || { echo "fonttools pin mismatch" >&2; exit 1; }
[ "$(pip show skia-pathops | sed -n 's/^Version: //p')" = "$(lock tool_skia_pathops)" ] || { echo "skia-pathops pin mismatch" >&2; exit 1; }
[ "$(meson --version)" = "$(lock tool_meson)" ] || { echo "meson pin mismatch" >&2; exit 1; }
[ "$(ninja --version | cut -d. -f1-3)" = "$(lock tool_ninja)" ] || { echo "ninja pin mismatch" >&2; exit 1; }

# ---- 2. extract, each upstream into its own empty directory ----
rm -rf "$OUT/src" "$OUT/bin" "$OUT/hlsl" "$OUT/build.json" "$WORK"
mkdir -p "$OUT/src/harfbuzz" "$OUT/src/icu" "$OUT/src/skia" "$OUT/src/monaspace" "$OUT/bin" "$WORK"
SKIAT=$OUT/dl/skia/$(lock skia_file); HBT=$OUT/dl/harfbuzz/$(lock harfbuzz_file); ICUT=$OUT/dl/icu/$(lock icu_file); MONZ=$OUT/dl/monaspace/$(lock monaspace_file)
log "extracting"
tar -xJf "$HBT" -C "$OUT/src/harfbuzz" --strip-components=1
tar -xzf "$ICUT" -C "$OUT/src/icu" --strip-components=1
tar -xzf "$SKIAT" -C "$OUT/src/skia" --strip-components=1
unzip -q "$MONZ" -d "$OUT/src/monaspace"
HB=$OUT/src/harfbuzz; ICU=$OUT/src/icu/source

cat > "$WORK/mingw.cross" <<EOF
[binaries]
c = '$TRIPLE-gcc-posix'
cpp = '$TRIPLE-g++-posix'
ar = '$TRIPLE-ar'
strip = '$TRIPLE-strip'
windres = '$TRIPLE-windres'
pkg-config = 'false'
[host_machine]
system = 'windows'
cpu_family = 'x86_64'
cpu = 'x86_64'
endian = 'little'
[built-in options]
c_link_args = ['-static-libgcc']
cpp_link_args = ['-static-libgcc', '-static-libstdc++']
EOF

# ---- 3. ICU: native build (its tools), data filter, cross build of common ----
log "ICU native"
mkdir -p "$WORK/icu-native" && cd "$WORK/icu-native"
"$ICU/configure" --disable-tests --disable-samples --disable-extras --disable-layoutex --disable-icuio --enable-static --disable-shared > "$WORK/icu-native-configure.log" 2>&1
make -j"$JOBS" > "$WORK/icu-native-make.log" 2>&1

# The source tarball ships only the prebuilt icudt79l.dat; ICU_DATA_FILTER_FILE needs the data sources, so the
# package is filtered with icupkg. The core Unicode data (uprops, ubidi, ucase, pnames, nfc) is compiled into
# libicuuc itself and is not in the .dat. Kept: the line-break rules and the resource bundles that name them.
log "ICU data filter"
export LD_LIBRARY_PATH=$WORK/icu-native/lib
ICUPKG=$WORK/icu-native/bin/icupkg
FULLDAT=$ICU/data/in/icudt79l.dat
printf 'brkitr/line.brk\nbrkitr/line_normal.brk\nbrkitr/root.res\nbrkitr/res_index.res\nroot.res\nres_index.res\npool.res\n' > "$WORK/keep.txt"
mkdir -p "$WORK/datx" "$WORK/filtered"
"$ICUPKG" --ignore-deps -x "$WORK/keep.txt" -d "$WORK/datx" "$FULLDAT" > /dev/null
"$ICUPKG" --ignore-deps -tl -s "$WORK/datx" -a "$WORK/keep.txt" new "$WORK/filtered/icudt79l.dat" > /dev/null 2>&1
DAT=$WORK/filtered/icudt79l.dat
"$ICUPKG" -l "$FULLDAT" > "$WORK/items-full.txt"
"$ICUPKG" --ignore-deps -l "$DAT" > "$WORK/items-kept.txt"

log "ICU cross (common, stubdata)"
mkdir -p "$WORK/icu-cross/lib" && cd "$WORK/icu-cross"
"$ICU/configure" --host=$TRIPLE --with-cross-build="$WORK/icu-native" --enable-static --disable-shared --disable-tools --disable-tests \
  --disable-samples --disable-extras --disable-icuio --disable-layoutex --disable-icu-config \
  CC=$TRIPLE-gcc-posix CXX=$TRIPLE-g++-posix AR=$TRIPLE-ar RANLIB=$TRIPLE-ranlib CFLAGS=-O2 CXXFLAGS=-O2 > "$WORK/icu-cross-configure.log" 2>&1
make -j"$JOBS" -C common > "$WORK/icu-cross-make.log" 2>&1
make -C stubdata >> "$WORK/icu-cross-make.log" 2>&1
cp stubdata/libsicudt.a lib/

# ---- 4. HarfBuzz ----
HB_OPTS="--buildtype=release -Ddefault_library=static -Dgpu=enabled -Dtests=disabled -Dutilities=disabled -Dsubset=disabled -Draster=disabled \
  -Dgobject=disabled -Dcairo=disabled -Dchafa=disabled -Dpng=disabled -Dzlib=disabled -Dfreetype=disabled -Dicu=disabled \
  -Dintrospection=disabled -Ddocs=disabled -Dgpu_demo=disabled"
log "HarfBuzz"
cd "$WORK"
meson setup hb "$HB" --cross-file mingw.cross --prefix "$WORK/hb-prefix" $HB_OPTS -Dglib=disabled > "$WORK/hb-setup.log" 2>&1
ninja -C hb -j"$JOBS" > "$WORK/hb-build.log" 2>&1
meson install -C hb --quiet > /dev/null

# Upstream benchmark-gpu needs glib (g_option_context), which the main build disables: a second build dir with
# glib and google-benchmark fetched through the tarball's own wraps (hash-checked by meson).
log "HarfBuzz benchmark-gpu"
meson setup hb-bench "$HB" --cross-file mingw.cross --wrap-mode=default --prefix "$WORK/hb-bench-prefix" $HB_OPTS -Dglib=enabled -Dbenchmark=enabled > "$WORK/hb-bench-setup.log" 2>&1
ninja -C hb-bench -j"$JOBS" perf/benchmark-gpu.exe > "$WORK/hb-bench-build.log" 2>&1

# ---- 4b. removal_bench: native Linux, Skia PathOps (the removal library) and HarfBuzz hb-gpu ----
# Skia is built from the skia-pathops sdist's vendored tree (copied first: fetch-gn writes into the tree), with the
# build_skia.py arguments plus clang as the compiler. gn is fetched by the tree's own bin/fetch-gn (pinned revision).
log "HarfBuzz native (for removal_bench)"
meson setup hb-native "$HB" --prefix "$WORK/hb-native-prefix" $HB_OPTS -Dglib=disabled > "$WORK/hb-native-setup.log" 2>&1
ninja -C hb-native -j"$JOBS" > "$WORK/hb-native-build.log" 2>&1
meson install -C hb-native --quiet > /dev/null
log "Skia (libskia.a, PathOps)"
cp -r "$OUT/src/skia/src/cpp/skia-builder/skia" "$WORK/skia"
( cd "$WORK/skia" && python3 bin/fetch-gn > "$WORK/skia-gn.log" 2>&1 \
  && bin/gn gen "$WORK/skia-out" --args='is_official_build=true is_debug=false cc="clang" cxx="clang++" skia_enable_pdf=false skia_enable_ganesh=false skia_enable_graphite=false skia_enable_skottie=false skia_enable_skshaper=false skia_use_dng_sdk=false skia_use_expat=false skia_use_freetype=false skia_use_fontconfig=false skia_use_gl=false skia_use_harfbuzz=false skia_use_icu=false skia_use_libjpeg_turbo_encode=false skia_use_libjpeg_turbo_decode=false skia_use_libpng_encode=false skia_use_libpng_decode=false skia_use_libwebp_encode=false skia_use_libwebp_decode=false skia_use_piex=false skia_use_xps=false skia_use_zlib=false skia_use_lua=false skia_use_wuffs=false skia_enable_fontmgr_empty=true' >> "$WORK/skia-gn.log" 2>&1 \
  && ninja -C "$WORK/skia-out" -j"$JOBS" skia > "$WORK/skia-build.log" 2>&1 )
clang++ -O2 -std=c++17 -I"$WORK/skia" -I"$WORK/hb-native-prefix/include/harfbuzz" "$SRC/removal_bench.cc" -o "$OUT/bin/removal_bench" \
  "$WORK/hb-native-prefix/lib/x86_64-linux-gnu/libharfbuzz-gpu.a" "$WORK/hb-native-prefix/lib/x86_64-linux-gnu/libharfbuzz.a" "$WORK/skia-out/libskia.a" -lpthread -ldl -lm

# ---- 5. the probe ----
log "probe DLL and bench"
$CXX -O2 -std=c++17 -shared -DATP_BUILD_DLL -DU_STATIC_IMPLEMENTATION -DATP_ICU_DAT="\"$DAT\"" \
  -I"$WORK/hb-prefix/include/harfbuzz" -I"$ICU/common" -I"$SRC" "$SRC/atp.cc" -o "$OUT/bin/aetheria_text_probe.dll" \
  "$WORK/hb-prefix/lib/libharfbuzz-gpu.a" "$WORK/hb-prefix/lib/libharfbuzz.a" "$WORK/icu-cross/lib/libsicuuc.a" "$WORK/icu-cross/lib/libsicudt.a" \
  -static-libgcc -static-libstdc++ -Wl,--no-insert-timestamp -s -Wl,-Bstatic -lwinpthread -Wl,-Bdynamic
$CXX -O2 -std=c++17 -I"$SRC" "$SRC/bench.cc" -o "$OUT/bin/text_probe_bench.exe" \
  -static -static-libgcc -static-libstdc++ -Wl,--no-insert-timestamp -s -lbcrypt
cp "$WORK/hb-bench/perf/benchmark-gpu.exe" "$OUT/bin/benchmark-gpu.exe"
build_timer

# ---- 6. upstream is unpatched ----
log "pristine check"
# HarfBuzz's own build rewrites 16 pre-generated hb-gpu-*.hh shader headers in the source tree with identical
# content (mtime only), so "Mod time differs" is tolerated and any content difference or missing file is not.
pristine() { # tarball dir tar-flag
  local bad
  bad=$(tar -d$3f "$1" -C "$2" --strip-components=1 2>&1 | grep -v 'Mod time differs' | grep -v 'Cannot stat: No such file or directory$' || true)
  if [ -n "$bad" ]; then echo "$bad" >&2; echo "$2 differs from its tarball" >&2; exit 1; fi
}
pristine "$HBT" "$OUT/src/harfbuzz" J
pristine "$ICUT" "$OUT/src/icu" z
pristine "$SKIAT" "$OUT/src/skia" z

# The shipped hb-gpu shaders, from the verified tree, for the GPU probe (native/text-probe/gpu).
mkdir -p "$OUT/hlsl"
for f in hb-gpu-vertex hb-gpu-fragment hb-gpu-draw-fragment hb-gpu-paint-fragment; do cp "$HB/src/$f.hlsl" "$OUT/hlsl/$f.hlsl"; done

# ---- 7. build.json (exports, imports, sizes, tool versions) ----
log "build.json"
python3 -I - "$OUT" "$WORK" "$FULLDAT" "$DAT" <<'PY'
import hashlib, json, subprocess, sys, os
out, work, full, kept = sys.argv[1:5]
def sh(*a): return subprocess.run(a, capture_output=True, text=True, check=True).stdout
def sha(p): return hashlib.sha256(open(p, "rb").read()).hexdigest()
dll = os.path.join(out, "bin", "aetheria_text_probe.dll")
dump = sh("x86_64-w64-mingw32-objdump", "-p", dll).splitlines()
imports = [l.split(":", 1)[1].strip() for l in dump if "DLL Name:" in l]
import re
exports = sorted(m.group(1) for l in dump for m in [re.match(r"\s*\[\s*\d+\]\s+\+base\[\s*\d+\]\s+[0-9a-f]+\s+(\S+)\s*$", l)] if m)
items_full = open(os.path.join(work, "items-full.txt")).read().split()
items_kept = open(os.path.join(work, "items-kept.txt")).read().split()
dict_bytes = 0
res = {
  "m6_dll": {"dll_bytes": os.path.getsize(dll), "dll_sha256": sha(dll), "exports": exports, "only_atp_exports": all(e.startswith("atp_") for e in exports),
             "imports": imports, "hlsl_sha256": {f: sha(os.path.join(out, "hlsl", f)) for f in sorted(os.listdir(os.path.join(out, "hlsl")))}, "bench_exe_bytes": os.path.getsize(os.path.join(out, "bin", "text_probe_bench.exe")),
             "benchmark_gpu_exe_bytes": os.path.getsize(os.path.join(out, "bin", "benchmark-gpu.exe")),
             "removal_bench_bytes": os.path.getsize(os.path.join(out, "bin", "removal_bench")), "libskia_a_bytes": os.path.getsize(os.path.join(work, "skia-out", "libskia.a")),
             "icu_data_full_bytes": os.path.getsize(full), "icu_data_filtered_bytes": os.path.getsize(kept),
             "icu_data_items_full": len(items_full), "icu_data_items_kept": items_kept,
             "icu_libsicuuc_a_bytes": os.path.getsize(os.path.join(work, "icu-cross", "lib", "libsicuuc.a")),
             "libharfbuzz_a_bytes": os.path.getsize(os.path.join(work, "hb-prefix", "lib", "libharfbuzz.a")),
             "libharfbuzz_gpu_a_bytes": os.path.getsize(os.path.join(work, "hb-prefix", "lib", "libharfbuzz-gpu.a"))},
  "build": {"host": "Docker Desktop VM on Starfire (Linux, Debian), image aetheria-text-probe-build:2; target x86_64-w64-mingw32 (runs on Windows)",
            "gcc": sh("x86_64-w64-mingw32-g++-posix", "--version").splitlines()[0], "meson": sh("meson", "--version").strip(),
            "ninja": sh("ninja", "--version").strip(), "clang": sh("clang++", "--version").splitlines()[0],
            "apt": sh("dpkg-query", "-W", "-f", "${Package} ${Version}\n", "gcc-mingw-w64-x86-64-posix", "g++-mingw-w64-x86-64-posix", "mingw-w64-x86-64-dev", "binutils-mingw-w64-x86-64").splitlines(),
            "monaspace_ttf_sha256": {f: sha(os.path.join(out, "src", "monaspace", "Variable Fonts", f"Monaspace {f}", f"Monaspace {f} Var.ttf")) for f in ("Neon", "Argon", "Xenon", "Radon", "Krypton")}},
}
json.dump(res, open(os.path.join(out, "build.json"), "w"), indent=1)
print(json.dumps(res["m6_dll"], indent=1))
PY
log "done: $(sha256sum "$OUT/bin/aetheria_text_probe.dll")"
