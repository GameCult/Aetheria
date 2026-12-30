# Unity Client Frozen

The Unity client under `Assets/` is frozen by operator decision (Meta). Do not build new client features, scenes, or asset-pipeline dependencies against Unity or `Assets/Resources/Settings.asset`.

The active client is the Fensalir v2 D3D12 shell under `client/`, built directly over:
- `Aetheria.Shared` (simulation, headless, no Unity types)
- `GameData/Aetheria.cc` (catalog and authored `AetheriaSettingsData` singleton)
- `GameData/Mods/*/ship.glb` (mod hull 3D models)

Build and test with `dotnet build client/Aetheria.Client.csproj` and `dotnet test client/tests/Aetheria.Client.Tests.csproj` (passing `-p:FensalirRoot=... -p:CultMathRoot=...` as needed).
