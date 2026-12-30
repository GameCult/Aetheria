# Unity Client Frozen

The Unity client under `Assets/` is frozen by operator decision (Meta). Do not build new client features, scenes, or asset-pipeline dependencies against Unity or `Assets/Resources/Settings.asset`.

The active client is the Godot 4.7.2 C# shell under `client/`, built directly over:
- `Aetheria.Shared` (simulation, headless, no Unity types)
- `GameData/Aetheria.cc` (catalog and authored `AetheriaSettingsData` singleton)
- `GameData/Mods/*/ship.glb` (mod hull 3D models)

Use `scripts/open-godot.ps1` to launch the editor and `scripts/verify-godot.ps1` to run the build, headless smoke test, and visual probe.
