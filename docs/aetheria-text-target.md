# Aetheria text: target

Campaign `aetheria-text`. Typed state (the campaign, the target's invariants,
rulings, cut specs) lives in Nibu's Mind; this file keeps the rationale the
invariants rest on.

## Why

TextMeshPro bakes each glyph into an SDF atlas at one fixed font instance. A
variable font has continuous axes, so every distinct axis setting is a new bake,
and animating axes per glyph per frame is a rebake per frame. TMP also shapes
almost nothing: no contextual alternates, no stylistic sets, no bidi, no real
line breaking. The operator wants text that uses variable fonts fully and
dynamically (Monaspace is the reference: weight 200 to 800, slant 0 to -11
degrees, width 100 to 125, and texture healing, which is OpenType `calt`), and
vector icons drawn by the same machine ("wingdings").

## The shape

- **Shaping and variation: HarfBuzz**, pinned upstream. `hb_font_set_variations`
  applies axes; shaping runs GSUB/GPOS, so `calt`, `liga`, `ss01`..`ss10` and
  `cv01`..`cv62` work. Unity 6's own Advanced Text Generator already ships
  HarfBuzz and ICU, so the native dependency is not new to the player build.
- **Layout: ICU4C** line breaking (UAX #14) and bidi (UAX #9) beside HarfBuzz.
- **Coverage: `hb-gpu`** (HarfBuzz 14+, Slug-based, graduated in 15.0). Each
  glyph or shape is encoded to an RGBA16I blob in a StructuredBuffer and drawn
  with HarfBuzz's own HLSL. Dilation is dynamic and perspective-correct, so
  text stays exact at any size, angle and projection with no atlas.
- **Icons are shapes**, encoded through hb-gpu's draw and paint funcs from
  authored path data: fills, gradients, clips, groups. No font file is needed
  for them.
- **A native plugin** owns the HarfBuzz and ICU calls; C# owns presentation.

## Known limits that shape the cuts

- hb-gpu double-counts overlapping contours (harfbuzz#5885, closed as an
  algorithm limit). Variable fonts often keep overlaps for interpolation, so
  each instance may need overlap removal before encoding.
- A blob is encoded from drawn outlines, so a new variation instance is a
  re-encode. Its cost is unmeasured; HarfBuzz ships `perf/benchmark-gpu.cc`.
- Coverage only: no distance field, so outlines, glow and shadow need their
  own method.
- No stroking: strokes come from the isoline renderer or from stroke-to-fill.
- Paint: palette colours are baked at encode time; several blend modes fall
  back (overlay, burns and dodges approximate; difference, exclusion and HSL
  fall to src-over); no bitmap glyphs.

## Not consumers

AetheriaEve (taxidermy). Bad Day Simulator's Godot client, which has its own
HarfBuzz text server. Unity's UI Toolkit ATG is not extended; it is replaced
where this campaign reaches.

## Prior art

Eyes passes of 2026-11-29 for Nibu: HarfBuzz NEWS and source at 1f6736b
(`src/hb-gpu*`, `hb-limits.hh`), the hb-gpu docs, Lengyel's "A Decade of Slug",
Monaspace's texture-healing doc, the Unity 6 ATG manual, the Parley, skrifa,
swash and cosmic-text repos, Ultralight, and the Gameface font docs.
