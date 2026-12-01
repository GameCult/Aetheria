# Text probe (parked, never merged)

Offline measurements for campaign `aetheria-text`, cut `text-probe` r1 and its fix batch. This branch
(`eureka/aetheria-text-probe`) is tagged `parked/aetheria-text-probe` and never merged; nothing on master may name
`atp_` or `text-probe`. The ABI (`src/atp.h`) is throwaway. The numbers are in `results/probe-results.json` (raw
samples included); they are not interpreted into a design here.

Build: `build.sh` (its header comment has the docker commands; image `aetheria-text-probe-build:2`). It refuses to run
outside the image, verifies `probe.lock`, and builds HarfBuzz 15.2.0 (hb-gpu), ICU4C 79.1 common, Skia PathOps (from the
skia-pathops 0.9.2 sdist's vendored Skia), `aetheria_text_probe.dll`, `text_probe_bench.exe` (x86_64-w64-mingw32, run
on Windows), upstream `benchmark-gpu.exe`, and `removal_bench` (native Linux x86-64: Skia does not build under mingw).
A clean build takes about an hour on Starfire's Docker Desktop VM (8 CPUs); Skia is about 12 minutes of it.

Run: `text_probe_bench.exe --monaspace-dir <out>/src/monaspace --twemoji Assets/Fonts/Emoji/Twemoji.ttf --paragraph
native/text-probe/data/paragraph.txt --upstream <out>/bin/benchmark-gpu.exe --out bench.json`; in the image,
`overlaps.py census` (writes `overlaps.json` and `overlap-gids/`), then `removal_bench --monaspace-dir ... --gids-dir
overlap-gids --out removal.json`, then `overlaps.py merge`.

Conditions: Ryzen 3 3100, 8 logical CPUs, the operator's workstation, busy with other work (48% before the bench run
kept here, 77% after; an earlier run at 100% is kept in the out dir's logs). Absolute microseconds are noisy; the paired
interleaved ratios are the stable figures. Timings are medians of 21 samples: 21 interleaved pairs after 2 warm-ups for
draw encode, paint encode, shaping, ICU breaking and removal (pair order alternates); the ZWJ paint is 101 hot repeats
plus 21 cold calls; the upstream agreement is 21 repetitions in 3 alternating blocks of 7.

## Headline numbers (Monaspace Krypton leads, per ruling `monaspace-krypton-everywhere`)

Overlap census (M1). A glyph overlaps when the even, nonzero winding area (the nonzero-fill simplified area minus the
even-odd-fill one) exceeds 1 unit squared; this does not depend on contour orientation (an Aacute-like composite with an opposite-wound accent
is flagged). Totals / cmap-reachable at the default, wght max (other axes default) and one seeded fresh point; 43
instances per family (default, every named instance, every corner, wght max, fresh):

| Family | Glyphs | cmap-reachable | Default | wght max | Fresh point | Range over 43 instances (total) |
| --- | --- | --- | --- | --- | --- | --- |
| Krypton | 3490 | 2459 | 2269 / 1423 | 2271 / 1425 | 2269 / 1423 | 2269-2277 |
| Neon | 3606 | 2460 | 2315 / 1391 | 2317 / 1393 | 2316 / 1392 | 2315-2317 |
| Argon | 3570 | 2460 | 2281 / 1390 | 2283 / 1392 | 2281 / 1390 | 2280-2283 |
| Xenon | 3818 | 2460 | 2578 / 1438 | 2580 / 1440 | 2586 / 1444 | 2576-2587 |
| Radon | 3552 | 2460 | 2364 / 1475 | 2366 / 1477 | 2365 / 1476 | 2364-2366 |
| Twemoji (COLRv0 layers) | 23036 layer glyphs of 27072 | | 13 | static | static | |

The census at the default is 2269 for Krypton against Soul's independent raster count of 2268 (cmap 1423 vs 1422).

Draw encode (M2), microseconds per glyph over every glyph id, median pass; "fresh" is a seeded random point in the axis
box, new for every pair:

| Family | Default | Fresh variation | Fresh / default | Fresh glyph p50 / p95 / max | set_variations | First draw after it (W) |
| --- | --- | --- | --- | --- | --- | --- |
| Krypton | 9.40 | 12.39 | 1.32 | 10.7 / 25.2 / 207.1 | 2.7 | 17.8 |
| Neon | 9.25 | 12.96 | 1.40 | 11.4 / 25.1 / 353.4 | 2.7 | 14.8 |
| Argon | 9.36 | 12.53 | 1.34 | 11.1 / 24.6 / 393.0 | 2.5 | 19.0 |
| Xenon | 10.35 | 13.97 | 1.35 | 12.8 / 27.5 / 197.2 | 2.5 | 19.4 |
| Radon | 13.57 | 18.13 | 1.34 | 15.8 / 36.8 / 1027.4 | 3.1 | 30.0 |

Overlap removal plus encode (M5), native and in process (`removal_bench`, Skia PathOps `Simplify`, BSD-3-Clause), over
the census' default-instance overlap set, 21 interleaved pairs at fresh variations, microseconds per glyph:

| Family | Overlap set | Encode only | Removal + encode | Ratio | draw to path / simplify / replay + encode | Whole font, removal on the set | Set blob bytes: encode only -> after removal |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Krypton | 2269 | 11.93 | 47.98 | x4.02 | 4.2 / 34.3 / 9.1 | x3.25 | 6,744,008 -> 5,840,456 |
| Neon | 2315 | 15.23 | 62.26 | x4.09 | 5.1 / 45.2 / 10.3 | x3.04 | 7,136,608 -> 6,347,512 |
| Argon | 2281 | 11.26 | 45.72 | x4.06 | 4.1 / 33.0 / 8.6 | x3.36 | 7,099,672 -> 6,198,792 |
| Xenon | 2578 | 14.78 | 57.54 | x3.89 | 5.2 / 41.5 / 10.1 | x3.20 | 8,757,864 -> 7,514,144 |
| Radon | 2364 | 15.82 | 79.73 | x5.04 | 6.2 / 60.4 / 12.4 | x3.82 | 9,125,760 -> 8,321,152 |

Absolutes come from the Linux VM and are not comparable with the Windows table above; the ratios are. For all five
families removal changed the encoded outline of all but one overlapping glyph.

Paint encode (M2), Twemoji.ttf: every glyph (27072) at the default, 17.63 us per glyph (glyph p50 6.2, p95 85.3, max 1721).
The ZWJ sequence U+1F469 U+200D U+1F4BB shapes to one glyph (gid 1546), blob 24,224 bytes. Twemoji has no axes, so no
fresh variation exists for it: 101 hot repeats take a median of 75.7 us (p95 128.9); 21 cold calls, each after a variation
reset and eight other distinct emoji paints, take a median of 92.9 us (p95 229.2).

Blob bytes (M3), over cmap glyphs: Krypton draw at default p50 2736 / p95 4608 / max 20048 / total 6,589,872; at wght max
p50 2720 / p95 4544 / max 20048 / total 6,549,488 (Krypton's wght minimum is its default). Twemoji paint p50 10,152 /
p95 28,496 / max 116,552 / total 17,905,176.

Shaping (M4), Krypton, 1000 code points, calt and liga on: 186.3 us at default, 260.9 us at a fresh variation (x1.40);
51 glyphs differ from calt and liga off. ICU line breaking over the same text: 24.7 us, 201 opportunities.

Artifacts (M6): DLL 3,761,152 bytes (ICU data embedded: 337,328 bytes filtered of 33,558,160 full), imports only
ADVAPI32, KERNEL32 and msvcrt, exports only `atp_*`; the DLL sha256 was identical in five clean builds (`eda2acc7…2738`).
`removal_bench` 3,343,248 bytes plus a 10,903,488-byte `libskia.a`.

Encode failure: hb-gpu returns no blob for a glyph whose extents pass about 8192 font units. Krypton gid 3486 (uniE123,
upem 2000) fails at fresh points where its xMax is 8215 or more (one glyph, at 16 of 21 points); no glyph fails at the
default.

## Findings against the spec

See the cut_report's `deviations`; the machine-readable record is `results/probe-results.json` (`build_repro`,
`gpu_encode_limit`, `harness_vs_upstream`).

## GPU overlap probe (`gpu/`, part 1)

`gpu/` is a standalone Unity 6000.3.24f1 project (only `com.unity.ugui`, Built-in RP, linear colour space, D3D11), separate
from the game: nothing under the repository's Assets, Packages or ProjectSettings changes. It draws every Krypton glyph
through the shipped hb-gpu HLSL (`hb-gpu-fragment.hlsl`, `hb-gpu-draw-fragment.hlsl`, `hb-gpu-vertex.hlsl`, copied by
`build.sh` to `$OUT/hlsl` with their sha256 in `build.json`) three ways at the same subpixel origin: the shipped outline
(`atp_draw_encode`), the original outline through `atp_draw_encode_path`, and the overlap-removed outline
(`overlaps.simplified`, nonzero fill) through `atp_draw_encode_path`. Raw coverage goes to an RFloat target (no blending,
gamma or stem darkening); the captures use the display pass (white over a dark ground, linear blending, sRGB target).

Rerun, from the repository root, with `$OUT` the `build.sh` output directory and `$RUN` an output directory:

1. `docker run --rm -v "$PWD":/repo:ro -v $RUN:/o aetheria-text-probe-build:2 python -I /repo/tools/text-probe/outlines.py --font /o/inputs/Krypton.ttf --out /o/inputs`
   (Krypton.ttf is `Variable Fonts/Monaspace Krypton/Monaspace Krypton Var.ttf` from the pinned zip): the outline files for
   the default and wght-max instances and the three controls.
2. Take `F:\aeth-wt\unity.lock.d`, then `Unity -batchmode -force-d3d11 -projectPath native/text-probe/gpu -executeMethod Setup.Configure -atpHlsl $OUT/hlsl -atpData <dir with aetheria_text_probe.dll and the outline files>`
   (copies the inputs in, pins linear colour space, checks D3D11 and the shader).
3. The same Unity command with `-executeMethod OverlapHarm.Run -harmOut $RUN`: writes `$RUN/gpu-overlap.json` and
   `$RUN/captures/*.png`. The committed copy of the numbers is `results/gpu-overlap.json`; captures are not committed.

The cut reports the numbers without deciding whether overlap removal is needed; that question is admitted from these
numbers and captures after review.
Captures: `F:\aeth-wt\text-probe-gpu-out\captures` (worst24, named, worst8 at 400 px, paragraph pairs; each sheet has a .txt naming its glyphs).

## GPU loads (`gpu/`, part 2)

Same project and shaders as part 1, plus a GPU timer. `HbGpuPaint.shader` draws paint blobs (`hb_gpu_paint` returns a premultiplied
colour, blended `One OneMinusSrcAlpha`), `Calib.shader` is a dependent ALU loop of `_Iters` steps, and `HbGpuQuad.hlsl` holds the
quad vertex stage that `HbGpuDraw.shader` and `HbGpuPaint.shader` share. `ProbeKit.cs` holds the native-ABI wrapper, the PNG writer and
the `nvidia-smi` reading that `OverlapHarm.cs` and `GpuLoads.cs` use.

Inputs: `data/paragraph.txt`, `data/emoji-line.txt` (40 clusters that `atp_shape` on Twemoji.ttf returns as 40 glyphs), the part 1 DLL,
`Krypton.ttf`, `Twemoji.ttf` (`Assets/Fonts/Emoji/Twemoji.ttf` in the repository, an LFS file; smudge it first) and
`atp_gpu_timer.dll`.

1. Build the timer alone (seconds, same pinned image; the full `build.sh` path calls the same `build_timer`):
   `docker run --rm -e ATP_BUILD_IMAGE=aetheria-text-probe-build:2 -e ATP_ONLY=timer -v "$PWD":/repo:ro -v $TIMER_OUT:/out aetheria-text-probe-build:2 bash /repo/native/text-probe/build.sh`
   writes `$TIMER_OUT/bin/atp_gpu_timer.dll` and prints its sha256, exports and imports.
2. Put `aetheria_text_probe.dll`, `atp_gpu_timer.dll`, `Krypton.ttf` and `Twemoji.ttf` in one directory `$DATA`. Take
   `F:\aeth-wt\unity.lock.d`, then `Unity -batchmode -force-d3d11 -projectPath native/text-probe/gpu -executeMethod Setup.Configure -atpHlsl $OUT/hlsl -atpData $DATA`
   (copies the inputs in, imports TMP Essential Resources into the probe project only, checks the three shaders).
3. The same Unity command with `-executeMethod GpuLoads.Run -loadsOut $RUN` (optionally `-loadsOnly calibration,load1,load2,load4,load3,aetheria`).
   Calibration runs first; a failing bound writes `$RUN/gpu-loads.json` and stops before the loads. Output: `$RUN/gpu-loads.json`
   (also per phase in `$RUN/parts`), `$RUN/captures/*.png`, and frame PNGs in `$RUN/sequences/<name>/f001.png...f120.png`.
4. Encode each sequence with ffmpeg: `ffmpeg -framerate 60 -i $RUN/sequences/<name>/f%03d.png -c:v libx264 -pix_fmt yuv420p -crf 18 $RUN/sequences/<name>.mp4`.

Where things are: the committed numbers are `results/gpu-loads.json`; captures and MP4s are not committed (`F:\aeth-wt\text-probe-gpu-loads-out\captures`
and `...\sequences`).
