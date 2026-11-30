# Text probe provenance

The probe takes unmodified upstream releases. Nothing here is copied into the repository: `build.sh` downloads each
archive into `<out>/dl/<name>/`, verifies it against `probe.lock`, and extracts it into its own empty directory
under `<out>/src/<name>/`. At the end of the build it compares the HarfBuzz and ICU trees with their tarballs
(`tar --diff`), so a patched upstream fails the build.

- Authority: cut `text-probe` r1 of campaign `aetheria-text`; ruling `text-through-harfbuzz-and-hb-gpu`.
- Taken: 2026-11-29. Branch `eureka/aetheria-text-probe` is never merged and is tagged `parked/aetheria-text-probe`.

| Upstream | Version | Pin | Release asset sha256 | Licence file (sha256) | Licence |
| --- | --- | --- | --- | --- | --- |
| HarfBuzz | 15.2.0 | tag object `c2bc661c`, commit `ed51d202` | `e2ec4909…12cb` (`harfbuzz-15.2.0.tar.xz`, 20,761,992 bytes) | `COPYING` (`ba8f810f…ad64`) | Old MIT |
| ICU4C | 79.1 | tag `release-79.1`, commit `ddc6b669` | `06fa63ec…d99` (`icu4c-79.1-sources.tgz`, 28,162,455 bytes; sha512 matches upstream `SHASUM512.txt`) | `LICENSE` (`e0982766…417d`) | Unicode-3.0 |
| Monaspace | v1.400 | tag `v1.400`, commit `f31794b6` | `b69a7f2a…e0c8` (`monaspace-variable-v1.400.zip`, 4,208,172 bytes) | `LICENSE` at the tag (`0e84e5f7…5fe9`), not in the zip | OFL-1.1, Reserved Font Name "Monaspace" |
| Skia (PathOps), vendored in the skia-pathops sdist | skia-pathops 0.9.2, Skia m143 | PyPI sdist | `4b6d8459�0319` (`skia_pathops-0.9.2.tar.gz`, 65,115,346 bytes) | `src/cpp/skia-builder/skia/LICENSE` (`5f787c1d…dbd`) | BSD-3-Clause |
| Twemoji (font as built) | repo `Assets/Fonts/Emoji/Twemoji.ttf` | `emoji-font.lock` | `283b775c…ef702` | `Assets/Fonts/Emoji/LICENSE.txt` | CC-BY 4.0 (graphics) |
| Google Benchmark | 1.8.4 | via HarfBuzz's `google-benchmark.wrap` | source `3e7059b6…be45`, patch `671ffed6…3957` | n/a (build tool of `benchmark-gpu.exe`, not distributed) | Apache-2.0 |
| glib 2.90.0 and its wraps | via HarfBuzz's `glib.wrap` | meson wrap hashes | n/a | n/a (linked only into `benchmark-gpu.exe`, which is never distributed) | LGPL-2.1+ |

HarfBuzz's release tarball ships no checksum file (`.sum` is a 404). The pin is the sha256 GitHub reports for the
release asset, matched against the downloaded bytes. The tag `15.2.0` is annotated: `c2bc661c` is the tag object and
`ed51d202` is the commit it points at.

Tools: fonttools 4.66.1, skia-pathops 0.9.2 (the emoji toolchain's pins), meson 1.12.1, ninja 1.13.2, in
`python:3.13-slim` pinned by digest (see `probe.lock`), plus Debian's `gcc-mingw-w64-x86-64-posix` (versions are
recorded in `build.json` by every build).

Files of the probe itself (`src/atp.*`, `src/bench.cc`, `tools/text-probe/overlaps.py`) are Aetheria's, MPL-2.0.
