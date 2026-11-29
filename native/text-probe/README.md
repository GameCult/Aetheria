# Text probe (parked, never merged)

Offline measurements for campaign `aetheria-text`, cut `text-probe` r1. This branch (`eureka/aetheria-text-probe`) is
tagged `parked/aetheria-text-probe` and never merged; nothing on master may name `atp_` or `text-probe`. The ABI
(`src/atp.h`) is throwaway. The numbers are in `results/probe-results.json` (raw samples included); they are not
interpreted into a design here.

Build: `build.sh` (header comment has the two docker commands). It refuses to run outside the pinned image, verifies
`probe.lock`, builds HarfBuzz 15.2.0 (hb-gpu), ICU4C 79.1 common, `aetheria_text_probe.dll`, `text_probe_bench.exe` and
upstream `benchmark-gpu.exe`. Run on Starfire's Docker Desktop (Linux VM, 8 CPUs), target `x86_64-w64-mingw32`.
Run: `text_probe_bench.exe --monaspace-dir <out>/src/monaspace --twemoji Assets/Fonts/Emoji/Twemoji.ttf
--paragraph native/text-probe/data/paragraph.txt --upstream <out>/bin/benchmark-gpu.exe --out bench.json`, then
`tools/text-probe/overlaps.py census` and `merge` (inside the image).

Measurement conditions: Ryzen 3 3100, 8 logical CPUs; Starfire was about 50% busy with other work during the runs
(`bench_meta.cpu_busy_before_run` 0.51), so absolute microseconds are noisy and the ratios are the stable figures.
Every timing is the median of 21 interleaved pairs after 2 warm-up passes (raw samples kept).

## Headline numbers (Monaspace Krypton leads, per ruling `monaspace-krypton-everywhere`)

Overlap census (M1), glyphs whose contours overlap (criterion in `overlaps.py`), 42 instances per family (default, every
named instance, every corner of the axis box):

| Family | Glyphs | cmap-reachable | Overlapping at default (total / cmap) | Range over 42 instances (total / cmap) | glyf OVERLAP_SIMPLE flags |
| --- | --- | --- | --- | --- | --- |
| Krypton | 3490 | 2459 | 2166 / 1369 | 2164-2181 / 1367-1380 | 3483 |
| Neon | 3606 | 2460 | 2209 / 1338 | 2207-2222 / 1336-1345 | 3599 |
| Argon | 3570 | 2460 | 2175 / 1337 | 2173-2187 / 1335-1343 | 3563 |
| Xenon | 3818 | 2460 | 2448 / 1380 | 2446-2457 / 1378-1387 | 3811 |
| Radon | 3552 | 2460 | 2252 / 1417 | 2250-2260 / 1415-1422 | 3545 |
| Twemoji (COLRv0 layers) | 23036 layer glyphs of 27072 | | 12 | | 0 |

Draw encode (M2), microseconds per glyph over every glyph id, median pass; "fresh" is a seeded random point in the axis
box, new for every pair:

| Family | Default | Fresh variation | Fresh / default | Fresh glyph p50 / p95 / max | set_variations | First draw after it (W) |
| --- | --- | --- | --- | --- | --- | --- |
| Krypton | 8.34 | 11.41 | 1.37 | 9.7 / 23.4 / 396.6 | 2.4 | 17.1 |
| Neon | 8.80 | 12.47 | 1.42 | 10.9 / 23.9 / 319.6 | 2.4 | 12.6 |
| Argon | 8.69 | 11.70 | 1.35 | 10.6 / 21.9 / 171.6 | 2.5 | 17.9 |
| Xenon | 10.14 | 13.18 | 1.30 | 12.3 / 24.9 / 189.0 | 2.5 | 18.6 |
| Radon | 12.03 | 16.22 | 1.35 | 14.3 / 33.3 / 400.9 | 2.4 | 27.2 |

Paint encode (M2), Twemoji.ttf: every glyph (27072) at the default, 16.90 us per glyph (glyph p50 5.3, p95 89.5, max 1247.3).
The ZWJ sequence U+1F469 U+200D U+1F4BB shapes to one glyph (gid 1546); 101 paint encodes: median 72.3 us, p95 97.9 us, blob 24,224 bytes.

Blob bytes (M3), over cmap glyphs: Krypton draw at default p50 2736 / p95 4608 / max 20048 / total 6,589,872; at wght max
p50 2720 / p95 4544 / max 20048 / total 6,549,488 (Krypton's wght minimum is its default). Twemoji paint p50 10,152 /
p95 28,496 / max 116,552 / total 17,905,176.

Shaping (M4), Krypton, 1000 code points, calt and liga on: 131.1 us at default, 175.6 us at a fresh variation (x1.34);
51 glyphs differ from calt and liga off. ICU line breaking over the same text: 18.1 us, 201 opportunities.

Overlap removal (M5), upper bound (includes Python call overhead, minus a 2.1 us no-op simplify): Krypton, 2166 overlapping
glyphs at the default, pathops.simplify median 22.4 us per glyph, p95 71.9, max 896.5, total 64.3 ms. Twemoji: 12 layer
glyphs, median 161 us, max 8835 us.

Encode failure: hb-gpu returns no blob for a glyph whose extents pass about 8192 font units. Krypton gid 3486 (uniE123,
upem 2000) fails at fresh points where its xMax is 8215 or more (one glyph, at 16 of 21 points); no glyph fails at the default.

Artifacts (M6): DLL 3,761,152 bytes (ICU data embedded: 337,328 bytes filtered of 33,558,160 full), imports only
ADVAPI32, KERNEL32 and msvcrt, exports only `atp_*`; the DLL sha256 was identical in four clean builds
(`eda2acc7…2738`).

## Findings against the spec

See the cut_report's `deviations`; the machine-readable record is `results/probe-results.json` (`build_repro`,
`gpu_encode_limit`, `harness_vs_upstream`).
