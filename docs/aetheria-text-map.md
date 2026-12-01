# Aetheria text: body map

Campaign `aetheria-text`. The target is `docs/aetheria-text-target.md`; typed state
(specs, questions, ideas, research) lives in Nibu's Mind. This file holds the body
facts the cut specs cite, the model page and the consumer order. Pinned to
`origin/master` 8c692862e (Imagination pass `text-map`, 2026-11-29).

## Body facts

Each fact is a probe or a source read, named so specs can cite it.

- **F1 Text components.** A scan of every tracked `.unity` and `.prefab` file by
  script GUID finds 137 `TextMeshProUGUI`, 14 `TextMeshPro` (world space) and 7
  `TMP_InputField`. There are no `TMP_Dropdown`, UGUI `Text`, UGUI `InputField` or
  UGUI `Dropdown` components. Fifty files hold text. `Assets/Scenes/ARPG.unity`
  holds 65 of them (60 UGUI, 1 world, 4 input). The rest sit in 49 prefabs under
  `Assets/Prefabs/UI` (Properties Panel Simple and Fancy, Inventory, Main Menu
  Canvas, Action Slot, Input Display, Context Menu, Choice, Dropdown Option,
  Corporation Selection), `Assets/Prefabs/RTS` (Entity, Planet, Ship: 2 world each)
  and `Assets/Prefabs/RPG/Pickups` (6 world).
  `ProjectSettings/EditorBuildSettings.asset` ships only `Main Menu.unity` and
  `ARPG.unity`.
- **F2 C# consumers.** 53 C# files name TMP types. Four of them are editor tools
  (`EmojiFont`, `EmojiCheck`, `ScenarioPickerVerify`, `ScenarioPickerCapture`). Game
  code touches only basic properties: `.text`, `SetText`, `.color`, `.font`,
  `fontSize` (136 hits). No game code reads `textInfo`, `characterInfo`,
  `GetPreferredValues` or `TMP_TextUtilities`; only the editor tools do. The
  heaviest consumers are `UI/HUD/SchematicDisplay.cs`,
  `Gameplay/ActionGameManager.cs`, `UI/Properties Panel/PropertiesPanel.cs` and
  `UI/HUD/SchematicListElement.cs`. UGUI `Text` appears only in vendored UniRx
  examples (`Assets/Plugins/UniRx/Examples/Sample12`, `Sample13`).
- **F3 UI Toolkit and localisation.** The repo has no `.uxml` or `.uss` files and
  no C# use of `UIElements`. `com.unity.localization` 1.5.8 is in
  `Packages/manifest.json`, but nothing in C#, scenes or prefabs uses it and there
  are no string tables. Localisation has no consumer.
- **F4 Font assets.** Nine TMP SDF assets are static atlases baked at one instance
  (`m_AtlasPopulationMode: 0`): Ubuntu-L, Ubuntu-L Small, Ubuntu-R, Ubuntu-B,
  UbuntuMono-R, UbuntuMono-B, Montserrat-Thin, LRT Oksana and LRT Oksana Bold, at
  512 to 2048 px. LiberationSans SDF (the TMP default) and its fallback are TMP
  Essentials. Live references by `m_fontAsset`: Ubuntu-L Small 84 (37 files),
  UbuntuMono-R 31, Ubuntu-L 14, LiberationSans 8, Ubuntu-R 3, Ubuntu-B 1,
  Montserrat-Thin 1. Nothing references LRT Oksana, UbuntuMono-B or the
  LiberationSans fallback. There are 142 references against 158 components; the
  rest inherit from prefab sources without an override. One source font,
  `Assets/Fonts/ftn_SourceSansPro-Regular.otf`, has no SDF asset.
- **F5 Materials and effects.** Of the 12 TMP materials, five are referenced from
  scenes and prefabs: UbuntuMono-R SDF (19 refs), Ubuntu-L SDF 1 (5), Ubuntu-L Small
  Label (4) and Ubuntu-L Small SDF Stochastic (2), all with `UNDERLAY_ON`. The rest
  use the font assets' embedded default materials. `GLOW_ON` appears only on
  `Ubuntu-L SDF.mat` (0 refs), and `OUTLINE_ON` only on LiberationSans' Outline and
  Drop Shadow materials (0 refs). **The only live text effect is the underlay
  (drop shadow).** `Assets/Shaders/TMP_SDF.shader` ("Distance Field Stochastic") is
  referenced by no material and is dead.
- **F6 Rich text in use.** C# under `Assets/Scripts` uses five tag kinds: `<color>`
  (EventLog, ConsoleView, TradeMenu, PropertiesPanel, ScenarioPicker),
  `<smallcaps>` (MainMenu.TitleSubtitle, PropertiesPanel, ScenarioPicker), `<size=%>`
  (MainMenu, PropertiesPanel), `<pos=%>` (ScenarioPicker, as tab stops) and one
  literal in `Main Menu Canvas.prefab:1622`. `GameData/Narrative/*.ink` holds 93
  `<i>` tags. `StoryProcessor` has no caller, so no Ink text reaches a screen today.
  The TMP Default Style Sheet is configured, but no `<style>` tag is used. Nothing
  uses `<sprite>`, and no sprite asset exists (`m_defaultSpriteAsset` is null).
- **F7 Emoji today.** `tools/emoji/fetch_emoji_font.py` builds
  `Assets/Fonts/Emoji/Twemoji.ttf` from jdecked/twemoji v17.0.3 with nanoemoji
  0.16.0, fonttools 4.66.1, picosvg 0.23.0 and skia-pathops 0.9.2, inside the
  pinned `python:3.13-slim` container. The build is reproducible against
  `emoji-font.lock`: font sha256 `283b775c…`, `color_format=glyf_colr_0` (COLRv0),
  4009 SVGs, 1400 single code points, 2760 sequences and 15 FE0F-less twins.
  `Assets/Fonts/Emoji/Emoji.asset` is a dynamic colour asset: a 2048 atlas with
  multi-atlas on, cleared on build, sampled at 64 pt. `TMP Settings.asset` names
  Emoji.asset in both `m_fallbackFontAssets` and `m_EmojiFallbackTextAssets`, with
  `m_enableEmojiSupport: 1` and `m_GetFontFeaturesAtRuntime: 1`. `EmojiFont.cs` is
  the one writer of the asset and the routing. `EmojiCheck.cs` checks the corpus
  (every single code point and sequence renders as one glyph) through TMP.
- **F8 Icons today.** There are 228 raster PNG icons and one PSD under
  `Assets/Content/Sprites/Icons` (Tech 133, root 42, Weapons 31, Stroked 10,
  Mouse 9, Logos 4). No tracked SVG or other vector source for them exists. Icons
  are named either by an enum index into `GameSettings` sprite arrays
  (`WeaponTypeIcons[(int)type]`, `IconOf(ItemIcons, HardpointType)`) or by an
  asset path string on item data (`data.Icon` and `ActionBarIcon`, loaded through
  `EngineAssets.Load<Texture2D>`).
- **F9 Unity's own HarfBuzz and ICU cannot be reused.** A PE export parse of
  6000.3.24f1's `win64_player_nondevelopment_mono/UnityPlayer.dll` finds 2
  exports, none of them `hb_*`, `u_*`, `ubrk*` or `ubidi*`. The HarfBuzz and ICU 73
  (`icudt73l`) strings show both are statically linked and private. The player's
  `Data/Resources` carries no ICU data file. **We ship our own.**
- **F10 No native plugin precedent in the player.** No game C# outside
  `Assets/Plugins` uses `DllImport`. `native/aetherlight` is a Rust crate used
  outside Unity. Windows uses D3D11 first and D3D12 second
  (`m_APIs: 0200000012000000`), with the Mono backend. The plugin headers
  (`IUnityGraphicsD3D11.h`, `IUnityRenderingExtensions.h`) ship in the editor's
  `Data/PluginAPI`.
- **F11 Starfire's toolchain.** The GPU is a GTX 1070 (driver 582.28). There is no
  MSVC: vswhere finds no Visual Studio. CMake and StrawberryPerl's MinGW gcc are on
  PATH, meson is not, and Docker 29.4.1 is running. F: has 216 GB free.
- **F12 HarfBuzz pin.** The latest release is 15.2.0 (tag commit `c2bc661c`,
  2026-11-19). 15.0.0 declared `libharfbuzz-gpu` no longer experimental, and 15.1.0
  and 15.2.0 fixed COLR clipping and paint group depth. The meson option `gpu`
  defaults to enabled and `benchmark` defaults to disabled. The public API
  (`src/hb-gpu.h`) has draw and paint encoders, a palette selection, and
  `hb_gpu_*_shader_source(stage, HB_GPU_SHADER_LANG_HLSL)`. Coordinates are
  quantised to 16 bits at 4 units per step, so keep extents within ±8000 units.
- **F13 The hb-gpu HLSL is SM5-shaped.** The 15.2.0 `src/hb-gpu-{vertex,fragment,
  draw-fragment,paint-fragment}.hlsl` (774 lines) read
  `StructuredBuffer<int4> hb_gpu_atlas : register(t0)` and use `fwidth` and plain
  loops, with no `min16`, wave or SM6 intrinsics. That is inferred to compile under
  FXC as `#pragma target 5.0`; the probe confirms it.
- **F14 benchmark-gpu.cc never sets a variation.** `BM_GpuDrawEncode` (clear,
  draw_glyph, encode, recycle_blob for every glyph id) and `BM_GpuPaintEncode`
  (paint_glyph, encode, recycle) run once per font at its default instance. A
  `--font-file` argument replaces the six test fonts. **Encode at a new variation
  needs our own harness around the same calls.**
- **F15 Overlaps.** harfbuzz#5885 was closed as not planned on 2026-04-01.
  Overlapping contours double-count coverage at their edges (darker AA seams), and
  the interior winding stays right. Lengyel: a fix "would require a significant
  change to the shader". The only mitigations offered are gamma and
  `hb_gpu_darken`, which do not remove the seam.
- **F16 Font pins available.** Monaspace v1.400 (2026-03-28, tag commit
  `f31794b6`) ships `monaspace-variable-v1.400.zip` (4,208,172 bytes) with five
  monospace families: Neon, Argon, Xenon, Radon and Krypton. Monaspace is OFL-1.1
  and monospace only. ICU4C 79.1 (2026-10-22) ships source, data and a
  Win64-MSVC2026 binary.
- **F17 Licences.** HarfBuzz is "Old MIT" (`COPYING` at 15.2.0). ICU is Unicode-3.0.
  Monaspace is OFL-1.1. The Twemoji graphics are CC-BY 4.0, and the notice is
  already in `Assets/Fonts/Emoji/LICENSE.txt`. Aetheria itself is MPL-2.0. All of
  these are permissive and compatible; the player build needs one third-party
  notices file.
- **F18 Plugin timestamps work in batchmode (probed 2026-12-01, Imagination).** A
  20-line mingw DLL built in the probe image in 5 s (imports KERNEL32 and msvcrt
  only; D3D11 is reached through COM vtables, no d3d11.dll import), loaded with
  `LoadLibraryW` from an editor script in Unity 6000.3.24f1 `-batchmode
  -force-d3d11`, got the device from `RenderTexture.GetNativeTexturePtr()` and
  `ID3D11DeviceChild::GetDevice`. `CommandBuffer.IssuePluginEventAndData` called it
  in order with the buffer's draws. `SystemInfo.renderingThreadingMode` is
  SingleThreaded: every callback ran on the main thread, so a resolve event can
  spin on `GetData`. Disjoint frequency 1 GHz, disjoint never set. 50 clears of a
  4096² float target read 16.7-17.1 ms and 100 read 34.3 ms (x2.06); an empty
  bracket read 0.000 ms; wall clock to a 1-pixel readback was GPU + about 1 ms.
- **F19 Load 3's key count (CPU simulation, exact, not a timing).** Paragraph text
  in a 266 x 75 grid (15,327 non-space instances, 65 distinct characters), axes as
  sine waves across the grid (wght period 2 s, wdth 3 s, slnt 5 s, 60 fps).
  Snapped keys per frame: 8,800 (double step), 13,200 (wght 25, wdth 2.5, slnt 1),
  14,700 (half step). Median new keys per frame over frames 61-120: 35, 475, 3,524.
  Keys after 120 frames: 28,622, 161,288, 648,615, which at the 2.7 KB median
  blob is about 75 MB, 425 MB and 1.7 GB. An unbounded cache does not fit at the
  half step, so the probe's cache has a budget.

## Probe design

The probe is **throwaway**. It runs on branch `eureka/aetheria-text-probe`, which
is never merged. When Soul holds, Self tags the head
`parked/aetheria-text-probe`, and the numbers become research records and body
facts here. Its ABI uses the prefix `atp_`, which no product code may name.
`text-native` takes the build recipe from the tag in a cherry-pick its own spec
names. That keeps the probe's code from becoming a consumer path by accident:
nothing on master can reach it.

- **`text-probe` (offline).** It pins its inputs (HarfBuzz 15.2.0, ICU 79.1,
  Monaspace v1.400, the repo's Twemoji), builds them in a pinned container, and
  counts overlaps per instance. It measures encode time per glyph at fresh
  variations (paired against the default instance and checked against upstream
  `benchmark-gpu`), blob bytes, shaping and line-break cost, and an upper bound on
  overlap removal. It records DLL exports, imports, sizes and licences.
- **`text-probe-gpu` (Unity, follow-up).** An editor `-executeMethod` probe in the
  same parked branch, run in `-batchmode` **with** a graphics device (never
  `-nographics`) and `-force-d3d11`, draws three loads into a 1920x1080 target with
  hb-gpu's HLSL as shipped, wrapped in one `#pragma target 5.0` shader:
  1. a full screen of 12 px Monaspace text (about 240 x 90 glyphs), static, with
     the same text through TMP as the baseline;
  2. eight display glyphs, each about 1000 px tall;
  3. load 1 with every glyph animating wght, wdth and slnt each frame, which also
     reports unique re-encodes per frame and their CPU time at a candidate axis
     quantisation.

  **GPU time** comes from D3D11 timestamp queries (`TIMESTAMP_DISJOINT` around two
  `TIMESTAMP`s) issued by a separate `atp_gpu_timer.dll`, through
  `CommandBuffer.IssuePluginEventAndData` before and after each load's draws, with
  the device from `GetNativeTexturePtr` and `GetDevice` (F18). They are read back after a fence
  (`GetData` on a buffer), and disjoint samples are dropped. This works without a
  frame loop, which is why Unity's `Recorder.gpuElapsedNanoseconds` reads 0 in
  batchmode (the isoline cut's finding). The figure is the median of 21 interleaved
  pairs (load against an empty bracket). A calibration pass (a fullscreen quad
  running N and then 2N ALU iterations) must scale with a ratio inside the margin
  rule's band, or the method is reported broken. Wall clock to the fence, as in
  `IsolineExtractSmoke` on `nibu/isoline-extraction`, is reported beside it as a
  cross-check. Captures of loads 1 and 2, plus an overlap crop, go to scratch for
  the operator to look at.

  Part 1 (`cut-text-probe-gpu-overlap`) answered the overlap question; ruling
  `no-overlap-removal-for-text` encodes glyphs as shipped, so part 2
  (`cut-text-probe-gpu-loads`) has no removal anywhere in its encode path. Part 2
  adds a fourth load, a Twemoji line through the paint shader, and pairs load 1
  with TMP twice (plain and with the game's live underlay) against hb-gpu twice
  (plain and with a shadow pass), per ruling `text-effects-parity-shadow`. Load 3
  runs at three axis steps with a budgeted encode cache (F19).

## Rulings in force that bear on text

| Ruling | How it bears |
| --- | --- |
| `aetheria-text:ruling:text-through-harfbuzz-and-hb-gpu` | The campaign's root: HarfBuzz shaping, ICU layout, hb-gpu coverage, live axes, and a probe first. |
| `aetheria-release:ruling:pirates-record-content` (full emoji support) | Every migrated screen must render the full Twemoji set from its first cut. Emoji belongs in the presenter core, not in a later cut. |
| `aetheria-release:ruling:emoji-art-set` (Twemoji) | Holds. Twemoji stays the art, now drawn by hb-gpu paint encode of the COLRv0 font. |
| `aetheria-release:ruling:emoji-one-route-global-fallback`, `emoji-fallback-route` | These are TMP routing mechanics. When the last TMP text dies, the routing they govern stops existing; Self resolves both as superseded by the presenter's font-stack ruling in that cut. Until then they stay in force for the TMP screens that remain. |
| `aetheria-release:ruling:fe0f-less-ligatures-in-font-build` | A workaround for TMP stripping FE0F before ligature matching. HarfBuzz shapes FE0F normally, so the 15 twins are harmless but unneeded. Removing them is a subtraction cut after TMP is gone (follow-up). |
| `aetheria-release:ruling:shaders-own-every-pixel` | The text shader is ours around hb-gpu's HLSL as shipped. Built-in RP only hosts it. |
| `aetheria-release:ruling:isoline-renderer-goes-way-too-far` | Strokes and glow for lines belong to the isoline renderer (target: no stroking in hb-gpu). Its glow work is prior art for text glow, if text glow is wanted. |
| `aetheria-release:ruling:map-icons-placed-in-2d`, `contact-icons-yaw-for-all`, `caliber-is-presentation` | These name icon consumers (map icons with yaw, caliber icons) that vector icons will serve. They constrain placement, not rendering. |
| `aetheria-release:ruling:dialogue-docked-face-radio-undocked` | A future text consumer (portraits and choices). It is not built today. |
| `lodur:ruling:bds-hallucination-shown` (emoji thought bubble) | Bad Day Simulator. It is out of scope here (Godot's own HarfBuzz text server). |
| `lodur:ruling:deterministic-bound-margin` | Sets every deterministic bound in this campaign's checks. |

## Model page

One row per persistent kind. "Today" is what is live; "target" is the end state
this campaign is driving towards. A cell marked *open* is a finding: no cut that
touches that kind is mapped until the cell is filled.

| Kind | What names it | Lifecycle | Who decides (forbidden writers) |
| --- | --- | --- | --- |
| Source font file | Today: a Unity asset path and GUID under `Assets/Fonts`; Twemoji also by its lock's `font_sha256`. Target: family plus a lock line (release URL, sha256), like `emoji-font.lock`. Face identity in the native glue is `sha256 + face index`, which is injective across releases. | Created by a fetch script, replaced only by a new lock and never edited in place. A superseded file is deleted in the cut that moves the lock. | The operator chooses the family (question `body-typeface`). The fetch script writes the bytes. Forbidden: hand-placed TTFs and Unity re-import. |
| TMP SDF font asset | A GUID. | Today: static atlases baked once at one instance; Emoji.asset is dynamic and cleared on build. Target: **dead**. Each asset is deleted in the cut that migrates its last consumer, and the TMP Essentials folder goes in the last cut. | Today: the TMP Font Asset Creator, and `EmojiFont.cs` for Emoji. Target: none. |
| Encoded glyph blob (hb-gpu RGBA16I) | Key: (face id, glyph id, quantised axis coordinates, encoder draw/paint, palette index for paint, HarfBuzz version). *Open: the quantisation step per axis*, which probe `text-probe` and its GPU follow-up set from measured encode cost against visible step. | **Cache only.** Created on a miss, evicted by a byte budget, and never persisted unless the probe shows cold encode is too slow (then a build-time warm set, same key). | The native encoder owns the content and the presenter's cache owns residency. Forbidden: any consumer writing blobs, and any key that leaves out the axes (the `axes-are-live` invariant). |
| GPU glyph atlas (`StructuredBuffer<int4>`) | One per presenter instance. Blob offsets are derived. | Per session; blobs are appended and compacted by the cache. | The presenter. It is derived from the blob cache and holds no authority of its own. |
| Shaped run | Key: (text, style, font stack, the axes that change shaping or advance). | Cache only; reshaped when any key part changes. Live axes can change advances (HVAR), so animated axes can mean reshaping; the probe measures that cost. | The presenter's layout step. Forbidden: consumers positioning glyphs themselves. |
| Text style | Today: implicit, a TMP material preset (4 live), a font asset per component and inline tags. Target: *open: home and name*. The style is family, axes, size, OpenType features, colour and effect parameters, and the effect set waits on question `text-effects`. | (Target) authored and revised in place; consumers reference it by name. | *Open*, settled in the presenter cut's map: a CultCache store or a Unity asset. |
| Markup in strings | Inline in C# string literals (`color`, `smallcaps`, `size`, `pos`) and Ink sources (`i`). | Lives in code; changes with code. | Today: every call site writes TMP tags. Target: one parser in the presenter accepting exactly the tags in use (F6), with smallcaps as OpenType `smcp` and `c2sc`. Forbidden: a second parser, and TMP tags reaching the presenter unparsed. |
| Icon shape data | Today: a PNG asset path, or an enum index into `GameSettings` sprite arrays (F8). Target: *open: source and name* (question `icon-source`). | Today: imported PNGs. Target: authored path records encoded through hb-gpu draw and paint funcs. | *Open* until `icon-source` is answered. |
| Emoji corpus and lock | The `tools/emoji/*.txt` files and `emoji-font.lock`. | Rebuilt reproducibly in the container. The FE0F twins are demoted to obsolete when TMP leaves. | `fetch_emoji_font.py`. The corpus check moves from `EmojiCheck` (TMP) to a presenter check in the presenter cut. |
| TMP Settings routing | `TMP Settings.asset` (default font, global fallback, emoji fallback, `liga`). | Target: **dead**. The font stack (body, then Twemoji, then the last-resort font) becomes one record owned by the presenter, and font itemisation per cluster moves into the native glue. | `EmojiFont.cs` today; the presenter's font stack after. |
| Localisation tables | None exist (F3). | Not applicable. | No consumer. Whether `com.unity.localization` stays is outside this campaign. |

## Authority map (target)

- **Owner.** The native glue (`aetheria_text`, C ABI) owns shaping (HarfBuzz),
  font itemisation across the stack, line breaking and bidi (ICU), overlap removal
  and encoding (hb-gpu). The C# presenter, a `MaskableGraphic` for canvases and a
  `MeshRenderer` path for world space, owns layout boxes, markup parsing, the blob
  cache, the atlas buffer and draw submission.
- **Inputs.** Text, style, the font stack, axis values per glyph instance, and the
  rect or transform.
- **Outputs.** Quads with blob offsets, and the atlas buffer, drawn by hb-gpu's
  HLSL wrapped in one Unity shader.
- **Derived.** The blob cache, the atlas, shaped runs and glyph positions.
- **Forbidden writers.** TMP components, TMP Settings, Emoji.asset and SDF atlases
  for any screen that has migrated. Consumers may not position glyphs themselves.
- **Shared paths.** UGUI canvases, world-space labels and input fields all go
  through the same shape, encode and draw path.
- **Deletion line.** Each consumer cut deletes its TMP components and any font
  asset or material left unreferenced. The last cut deletes TMP Settings,
  `EmojiFont.cs`, `EmojiCheck.cs`, `Assets/TextMesh Pro` and
  `Assets/Shaders/TMP_SDF.shader`. The FE0F twins go in a separate subtraction cut.

## Consumer migration order (recommended)

0. **`text-probe`** measures and builds, offline. **`text-probe-gpu`** measures the
   three Unity loads. Both run on a parked branch, so nothing merges.
1. **`text-native`**: the `aetheria_text` plugin and its container build recipe
   (taken deliberately from the parked probe), with notices. No consumer.
2. **`text-presenter`**: the canvas presenter, font stack, markup parser, blob cache
   and emoji paint path, plus the corpus check ported from `EmojiCheck`. Nothing
   migrates yet. The style home and the effect set are settled here.
3. **Main Menu Canvas and ScenarioPicker** (4 prefab texts plus the picker's built texts; 2 editor tools re-pointed). A
   small leaf on the shipped scene path that exercises `smallcaps`, `size`, `pos`
   and `color`.
4. **Properties Panel family** (25 prefabs, `PropertiesPanel.cs` and its field
   classes). The widest reuse, covering tier colours and smallcaps.
5. **HUD** (`SchematicDisplay`, `SchematicListElement`, `VisibleTargetIndicator`,
   Action Slot, Input Display). Per-frame updates, where live axes earn their keep.
6. **Menus** (Inventory, TradeMenu, MapRenderer, Spreadsheet, Legend, SectorZoneUI,
   ConfirmationDialog, Context Menu, Choice).
7. **World-space labels** (14 `TextMeshPro`: RTS Entity, Planet and Ship, the
   Pickups, Scan Label, ZoneObject) through the `MeshRenderer` path. This is the
   exact-at-any-transform case.
8. **Input fields** (7 `TMP_InputField`, `ConsoleView`, `EventLog`). Last, because
   carets, selection, hit testing and IME are the heaviest new surface.
9. **TMP removal**: delete everything on the deletion line, and Self resolves the
   two emoji routing rulings.
10. **FE0F twin removal** in the emoji font build (a subtraction cut).
11. **Vector icons**, once `icon-source` is answered.
