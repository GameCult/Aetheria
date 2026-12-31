# Unity Client Frozen

The Unity client under `Assets/` is frozen by operator decision (Meta). Do not build new client features, scenes, or asset-pipeline dependencies against Unity or `Assets/Resources/Settings.asset`.

The active client is the Fensalir v2 D3D12 client under `client/` (`client/Aetheria.Client.csproj`), built directly over:
- `Aetheria.Shared` (simulation, headless, no Unity types)
- `Fensalir.Contracts`, `Fensalir.D3D12`, and `Fensalir.Host` (from `FensalirRoot`)
- `GameData/Aetheria.cc` (catalog and authored `AetheriaSettingsData` singleton)
- `GameData/Mods/*/ship.glb` (mod hull 3D models)

Build and run tests with `dotnet build client/Aetheria.Client.csproj` and `dotnet test client/tests/Aetheria.Client.Tests.csproj` (supplying `FensalirRoot`, `CultMathRoot`, `CultLibRoot`, `NjordrRoot`, and `AquaSynthRoot` as needed). The former Godot 4.7.2 prototype and its helper scripts (`scripts/open-godot.ps1`, `scripts/verify-godot.ps1`) were retired in Cut 5b (`46c420e`).
