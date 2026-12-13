# Campaign aetheria-teardown: burn down Claude-era code liability while preserving real invariants

## Why

Two read-only audits of `GameCult/Aetheria` (`origin/master` @ `84c6980f8`,
2026-12-13) found ~45–60 KLOC of dead carrying cost:

- `tests/Aetheria.Shared.Tests/`: 82.4 KLOC across 242 files / 2,700 tests (2.55×
  the size of `ServerShared/`'s 32.3 KLOC) — cut-chronology copy-paste fixtures,
  14 dead one-shot migration tests, tombstone scanners, source-text regexes, and
  hardcoded balance/count pins.
- `Assets/Scripts/Editor/`: 11.8 KLOC (87% of folder) of one-off `*Verify.cs` /
  `*Smoke.cs` cut probes with 0 CI references.
- `tools/AetherDb/`: 3.4 KLOC (39% of tool) of 18 already-applied one-shot
  migrations kept alive only by those 14 migration tests.
- `Assets/Plugins/Ink/` (20.0 KLOC) + runtime Ink wiring: legacy narrative engine
  replaced by `aetherlight`, with `DemoTerminus` setting `QuestFaction = null`.
- `ServerShared/NIH/` (2.25 KLOC for 2 call sites), 962 LOC of authoring/codegen
  shipped in game runtime `ServerShared/`, and 745 LOC of zero-caller runtime files.

## Design truths this campaign produces

- **zero-dead-editor-debris**: one-off `*Verify.cs` / `*Smoke.cs` probes with no
  CI or runtime consumer are deleted (`Fauna Display/` and `SpringRigImporter`
  stay intact per operator ruling).
- **ink-engine-removed**: `Assets/Plugins/Ink/` and all C# runtime Ink wiring
  are removed; Emily Harvey's authored `GameData/Narrative/*.ink` archive files
  stay untouched per `aetheria-release:ruling:emily-whimsy-not-impersonation`.
- **completed-migrations-deleted**: already-applied one-shot `AetherDb` migrations
  and their 14 migration-rerun tests are deleted.
- **lean-runtime-shared**: `ServerShared/NIH/` collapses to its 2 live call sites,
  zero-caller runtime files are deleted, and authoring/lint/codegen files move out
  of shipped `ServerShared/`.
- **behavioral-tests-only**: dead tombstones, source-text regexes, brittle golden
  digests, hardcoded count/price pins, and cut-chronology fixture duplication are
  deleted/collapsed while keeping all real math, sim, wire, and structural invariants green.
- **fauna-preserved**: `Assets/Scripts/Fauna Display/` (`SpringRig*`, `SwimPose`,
  `SpringRigImporter`, `leviathan.springrig`, `tools/blender/fauna/`) remains intact.
- **demo-builds-and-passes**: `Aetheria.Shared`, `AetherDb`, and all surviving
  tests build and pass cleanly with zero gameplay regression.
