/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameCult.Caching;
using Random = CultMath.Random;

public static class MenuDioramaZoneBuilder
{
    public const int MaxProbeZones = 12;
    public const int MaxFallbackZones = 3;

    public static CultCache OpenInMemoryCatalog(string catalogPath)
    {
        if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
            return null;

        using var source = AetheriaStores.Open(catalogPath);
        var dest = new CultCache(source.Registry, source.Codec);

        var plainDocs = new List<CultStoredDocument>();
        var variants = new List<CultStoredDocument>();
        foreach (var entry in source.AllStoredDocuments)
        {
            if (entry.Variant != null)
                variants.Add(entry);
            else
                plainDocs.Add(entry);
        }

        if (plainDocs.Count > 0)
        {
            dest.Commit(batch =>
            {
                foreach (var entry in plainDocs)
                    batch.Upsert(entry.Descriptor.DocumentType, entry.Document, entry.Key);
            });
        }

        if (variants.Count > 0)
        {
            dest.Commit(batch =>
            {
                foreach (var entry in variants)
                {
                    var delta = entry.Variant;
                    batch.UpsertVariant(entry.Key, new CultRecordKey(delta.BaseKey), delta.Overrides);
                }
            });
        }

        return dest;
    }

    public static Zone BuildShowcaseZone(
        CultCache catalog,
        SectorGenerationSettings sectorSettings,
        SectorBackgroundSettings sectorBackground,
        SectorBackgroundSettings castBackground,
        ZoneGenerationSettings zoneSettings,
        PlanetSettings planetSettings,
        GameplaySettings gameplaySettings,
        out ItemManager itemManager,
        out Galaxy galaxy,
        Action<string> log = null)
    {
        if (catalog == null ||
            sectorSettings == null ||
            sectorBackground == null ||
            castBackground == null ||
            zoneSettings == null ||
            planetSettings == null ||
            gameplaySettings == null)
        {
            itemManager = null;
            galaxy = null;
            return null;
        }

        var lots = new ProvenanceLedger();
        itemManager = new ItemManager(RunStart.NoRunSeed, catalog, lots, gameplaySettings, log);
        var stage = new GalaxyStage(sectorSettings, sectorBackground, castBackground, catalog, log);
        var builtGalaxy = RunStart.Generate(Scenarios.ProfitsRising, stage);
        galaxy = builtGalaxy;

        var candidates = builtGalaxy.Zones.Where(z => z != null && z != builtGalaxy.Entrance).Take(MaxProbeZones).ToList();
        if (candidates.Count == 0 && builtGalaxy.Entrance != null)
            candidates.Add(builtGalaxy.Entrance);

        if (candidates.Count == 0)
            return null;

        var ranked = new List<(GalaxyZone Zone, int Score, int Order)>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var probePack = ZoneGenerator.GenerateZoneBodies(catalog, zoneSettings, planetSettings, builtGalaxy, candidate);
            int suns = 0, nonBeltPlanets = 0, belts = 0;
            foreach (var bodyRef in probePack.Planets)
            {
                var body = catalog.Get(bodyRef);
                if (body is SunData) suns++;
                else if (body is AsteroidBeltData) belts++;
                else if (body != null) nonBeltPlanets++;
            }

            int score = MenuDioramaRules.ScoreShowcaseZone(suns, nonBeltPlanets, belts, 0, 0);
            foreach (var body in probePack.Planets) catalog.Remove(body.Key);
            foreach (var orbit in probePack.Orbits) catalog.Remove(orbit.Key);
            ranked.Add((candidate, score, i));
        }

        ranked.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        Zone chosenZone = null;
        int maxAttempts = Math.Min(ranked.Count, 1 + MaxFallbackZones);
        for (int i = 0; i < maxAttempts; i++)
        {
            var gz = ranked[i].Zone;
            int zoneIndex = Array.IndexOf(builtGalaxy.Zones, gz);
            uint step = gz == builtGalaxy.Entrance
                ? RunStart.ArenaStep
                : RunStart.RegionStep + (uint)Math.Max(zoneIndex, 0);
            itemManager.Random = new Random(RunStart.ItemSeed(builtGalaxy, step));

            var pack = ZoneGenerator.GenerateZone(itemManager, zoneSettings, planetSettings, builtGalaxy, gz, entranceStations: null, ambient: true);
            var zone = new Zone(itemManager, planetSettings, pack, gz, builtGalaxy);
            int shipCount = zone.Entities.Count(e => e is Ship);
            if (shipCount >= 2 || i == maxAttempts - 1)
            {
                chosenZone = zone;
                break;
            }

            foreach (var body in pack.Planets) catalog.Remove(body.Key);
            foreach (var orbit in pack.Orbits) catalog.Remove(orbit.Key);
        }

        chosenZone?.Update(1f / 60f);
        return chosenZone;
    }
}
