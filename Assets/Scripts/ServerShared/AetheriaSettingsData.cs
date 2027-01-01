/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using GameCult.Caching;
using MessagePack;

// Global singleton record holding the authored gameplay and generation settings migrated from
// Assets/Resources/Settings.asset into the primary catalog store (GameData/Aetheria.cc).
[CultDocument("aetheria.settings", "1"), MessagePackObject]
public class AetheriaSettingsData
{
    public static readonly CultRecordKey SingletonKey = new CultRecordKey("aetheria.settings");

    [Key(1)] public string StartingHullName;
    [Key(2)] public GameplaySettings GameplaySettings;
    [Key(3)] public ZoneGenerationSettings ZoneSettings;
    [Key(4)] public PlanetSettings PlanetSettings;
    [Key(5)] public SectorGenerationSettings SectorGenerationSettings;
    [Key(6)] public SectorBackgroundSettings SectorBackgroundSettings;
    [Key(7)] public SectorBackgroundSettings CastBackgroundSettings;
    [Key(8)] public ZoneEnvironment DefaultEnvironment;

    // Reads the authored settings singleton from the primary catalog store.
    // Throws clearly when missing so callers never silently invent numbers.
    public static AetheriaSettingsData Load(CultCache cache)
    {
        if (cache == null) throw new ArgumentNullException(nameof(cache));
        var settings = cache.Get<AetheriaSettingsData>(SingletonKey);
        if (settings == null)
            throw new InvalidOperationException(
                $"Catalog has no {SingletonKey.Value} record (AetheriaSettingsData); authored settings are stored in the primary store, never invented.");
        return settings;
    }
}
