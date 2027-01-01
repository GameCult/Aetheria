/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.IO;
using System.Linq;
using GameCult.Caching;

// settings-import [apply]: imports the authored ServerShared settings subtrees (and StartingHullName)
// from Assets/Resources/Settings.asset into GameData/Aetheria.cc under AetheriaSettingsData.SingletonKey.
// Dry run unless passed "apply".
public static class SettingsImportCommand
{
    public static AetheriaSettingsData ReadFromAuthoredAsset(string repoRoot, out string[] unplaced)
    {
        var authored = AuthoredSettings.Load(repoRoot);
        var settingsAssetPath = Path.Combine(repoRoot, "Assets", "Resources", "Settings.asset");
        var startingHull = File.ReadLines(settingsAssetPath)
            .FirstOrDefault(line => line.TrimStart().StartsWith("StartingHullName:", StringComparison.Ordinal))
            ?.Split(':', 2)[1].Trim();

        var record = new AetheriaSettingsData
        {
            StartingHullName = startingHull,
            GameplaySettings = authored.Read<GameplaySettings>("GameplaySettings"),
            ZoneSettings = authored.Read<ZoneGenerationSettings>("ZoneSettings"),
            PlanetSettings = authored.Read<PlanetSettings>("PlanetSettings"),
            SectorGenerationSettings = authored.Read<SectorGenerationSettings>("SectorGenerationSettings"),
            SectorBackgroundSettings = authored.Read<SectorBackgroundSettings>("SectorBackgroundSettings"),
            CastBackgroundSettings = authored.Read<SectorBackgroundSettings>("CastBackgroundSettings"),
            DefaultEnvironment = authored.Read<ZoneEnvironment>("DefaultEnvironment"),
        };

        unplaced = authored.Unplaced.ToArray();
        return record;
    }

    public static int Run(bool apply, string root = null)
    {
        var repoRoot = root ?? AetherDb.FindRoot();
        var record = ReadFromAuthoredAsset(repoRoot, out var unplaced);

        Console.WriteLine($"StartingHullName: {record.StartingHullName}");
        Console.WriteLine($"GameplaySettings: {record.GameplaySettings.Tiers?.Length ?? 0} tiers, {record.GameplaySettings.WeaponGroupCount} weapon groups, StartingCredits={record.GameplaySettings.StartingCredits}");
        Console.WriteLine($"ZoneSettings: SunMass={record.ZoneSettings.SunMass}, PlanetMass={record.ZoneSettings.PlanetMass}, NameData={record.ZoneSettings.NameData?.Length ?? 0} entries");
        Console.WriteLine($"PlanetSettings: HeightExaggeration={record.PlanetSettings.HeightExaggeration}, SecureAreaRadiusMultiplier={record.PlanetSettings.SecureAreaRadiusMultiplier}");
        Console.WriteLine($"SectorGenerationSettings: ZoneCount={record.SectorGenerationSettings.ZoneCount}, LinkDensity={record.SectorGenerationSettings.LinkDensity}");
        Console.WriteLine($"SectorBackgroundSettings: CloudExponent={record.SectorBackgroundSettings.CloudExponent}, NoiseFrequency={record.SectorBackgroundSettings.NoiseFrequency}");
        Console.WriteLine($"CastBackgroundSettings: CloudExponent={record.CastBackgroundSettings.CloudExponent}, NoiseFrequency={record.CastBackgroundSettings.NoiseFrequency}");
        Console.WriteLine($"DefaultEnvironment: TintLodExponent={record.DefaultEnvironment.Nebula.TintLodExponent}, NoiseScale={record.DefaultEnvironment.Noise.Scale}, NoiseAmplitude={record.DefaultEnvironment.Noise.Amplitude}, DynamicLodLow={record.DefaultEnvironment.Lighting.DynamicLodLow}, DynamicLodHigh={record.DefaultEnvironment.Lighting.DynamicLodHigh}, DynamicSkyBoost={record.DefaultEnvironment.Lighting.DynamicSkyBoost}");

        if (unplaced.Length > 0)
        {
            Console.WriteLine($"\nUnplaced fields ({unplaced.Length}):");
            foreach (var entry in unplaced)
                Console.WriteLine($"  {entry}");
        }

        if (!apply)
        {
            Console.WriteLine($"\nDry run. Pass \"apply\" to upsert {AetheriaSettingsData.SingletonKey.Value} into GameData/Aetheria.cc.");
            return 0;
        }

        using var db = AetherDb.OpenShipped(catalogWritable: true);
        db.Cache.Upsert(record, AetheriaSettingsData.SingletonKey);
        db.Cache.FlushAsync().GetAwaiter().GetResult();
        Console.WriteLine($"\nUpserted {AetheriaSettingsData.SingletonKey.Value} into GameData/Aetheria.cc.");
        return 0;
    }
}
