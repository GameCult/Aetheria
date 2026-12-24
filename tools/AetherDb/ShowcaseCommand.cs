/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CultMath;
using GameCult.Caching;
using static CultMath.math;
using float2 = CultMath.float2;

/// <summary>
/// Deterministic headless generator for GameData/Showcase/showcase.cc using only the base
/// GameData/Aetheria.cc catalog (no Mods). Picks a visually rich zone (sun + gas giant +
/// rocky planets + asteroid belt + station + ships), stages the hero ship on a clear
/// circular orbit, and writes a single-zone SavedGame via RunSave.Commit.
/// </summary>
public static class ShowcaseCommand
{
    public static int Run(string[] args, TextWriter output)
    {
        var root = AetherDb.FindRoot();
        var baseCatalog = Path.Combine(root, "GameData", "Aetheria.cc");
        var showcaseDir = Path.Combine(root, "GameData", "Showcase");
        var showcasePath = Path.Combine(showcaseDir, "showcase.cc");
        Directory.CreateDirectory(showcaseDir);

        var authored = AuthoredSettings.Load(root);
        var gameplaySettings = authored.Read<GameplaySettings>("GameplaySettings");
        var zoneSettings = authored.Read<ZoneGenerationSettings>("ZoneSettings");
        var planetSettings = authored.Read<PlanetSettings>("PlanetSettings");
        var sectorSettings = authored.Read<SectorGenerationSettings>("SectorGenerationSettings");
        var sectorBackground = authored.Read<SectorBackgroundSettings>("SectorBackgroundSettings");
        var castBackground = authored.Read<SectorBackgroundSettings>("CastBackgroundSettings");
        var startingHull = File.ReadLines(Path.Combine(root, "Assets", "Resources", "Settings.asset"))
            .Select(line => Regex.Match(line, @"^  StartingHullName: (.+)$"))
            .First(match => match.Success).Groups[1].Value.Trim();

        uint chosenSeed = 0;
        int chosenZoneIndex = -1;
        int bestScore = int.MinValue;

        var tempProbeRun = Path.Combine(Path.GetTempPath(), $"aetheria-showcase-probe-{Guid.NewGuid():N}.cc");
        try
        {
            using (var probeCache = AetheriaStores.Open(baseCatalog, runPath: tempProbeRun))
            {
            var probeLedger = new ProvenanceLedger();
            var probeItems = new ItemManager(1u, probeCache, probeLedger, gameplaySettings, _ => { });
            for (uint seed = 1; seed <= 4; seed++)
            {
                var stage = new GalaxyStage(sectorSettings, sectorBackground, castBackground, probeCache, _ => { }, null, () => seed);
                var galaxy = RunStart.Generate(new MainGalaxy(), stage);
                for (int zi = 0; zi < galaxy.Zones.Length; zi++)
                {
                    var gz = galaxy.Zones[zi];
                    if (gz.Owner == null) continue;
                    var pack = ZoneGenerator.GenerateZoneBodies(probeCache, zoneSettings, planetSettings, galaxy, gz);
                    var z = new Zone(probeItems, planetSettings, pack, gz, galaxy);
                    int suns = z.Suns().Count;
                    int gasGiants = z.PlanetInstances.Values.Count(p => p is GasGiant && !(p is Sun));
                    int rocky = z.PlanetInstances.Values.Count(p => !(p is GasGiant));
                    int belts = z.AsteroidBelts.Count;

                    foreach (var body in pack.Planets) probeCache.Remove(body.Key);
                    foreach (var orbit in pack.Orbits) probeCache.Remove(orbit.Key);

                    if (suns < 1 || gasGiants < 1 || rocky < 2 || belts < 1) continue;
                    if (z.PopulatedRadius < 700f || z.PopulatedRadius > 2600f) continue;

                    int score = suns * 20 + Math.Min(gasGiants, 3) * 25 + Math.Min(rocky, 6) * 10 + Math.Min(belts, 3) * 20;
                    if (score > bestScore)
                    {
                        chosenSeed = seed;
                        chosenZoneIndex = zi;
                        bestScore = score;
                    }
                    if (bestScore >= 130) break;
                }
                if (bestScore >= 130) break;
            }
        }
        }
        finally
        {
            try { if (File.Exists(tempProbeRun)) File.Delete(tempProbeRun); } catch { }
        }

        if (chosenZoneIndex < 0)
            throw new InvalidOperationException("No qualifying showcase zone found across probe seeds 1..12.");

        var tempRun = Path.Combine(Path.GetTempPath(), $"aetheria-showcase-{Guid.NewGuid():N}.cc");
        try
        {
            using (var cache = AetheriaStores.Open(baseCatalog, runPath: tempRun))
            {
                var ledger = new ProvenanceLedger();
                var items = new ItemManager(chosenSeed * 0x9E3779B1u + 1u, cache, ledger, gameplaySettings, _ => { });
                var stage = new GalaxyStage(sectorSettings, sectorBackground, castBackground, cache, _ => { }, null, () => chosenSeed);
                var galaxy = RunStart.Generate(new MainGalaxy(), stage);
                var targetZone = galaxy.Zones[chosenZoneIndex];

                targetZone.PackedContents = ZoneGenerator.GenerateZone(items, zoneSettings, planetSettings, galaxy, targetZone, ambient: true);
                var zone = new Zone(items, planetSettings, targetZone.PackedContents, targetZone, galaxy);
                targetZone.Contents = zone;
                targetZone.PackedContents = null;

                var sun = zone.Suns().First();
                var sunPos = zone.GetOrbitPosition(sun.BodyData.Orbit.Key);
                float orbitRadius = ChooseSafeHeroOrbitRadius(zone, sun, sunPos);
                var heroPos = sunPos + new float2(orbitRadius, 0f);
                var heroDir = new float2(0f, 1f);

                var scenarioStage = new ScenarioStage(items, zone, startingHull);
                var fit = DemoTerminus.Starter(scenarioStage);
                var heroShip = scenarioStage.Player(fit, heroPos, heroDir);
                if (heroShip == null)
                    throw new InvalidOperationException($"Failed to stage DemoTerminus.Starter hero ship: {string.Join("; ", scenarioStage.Failures)}");

                if (!zone.Entities.OfType<Ship>().Any())
                {
                    var fallbackFaction = targetZone.Owner ?? galaxy.Factions.First();
                    scenarioStage.Place(
                        scenarioStage.Generated(startingHull, fallbackFaction),
                        sunPos + new float2(-orbitRadius * 0.85f, orbitRadius * 0.65f),
                        new float2(1f, 0f),
                        piloted: true);
                }

                var force = zone.GetForce(heroPos);
                var radial = normalize(heroPos - sunPos);
                float inwardPull = max(0f, -dot(force, radial));
                float orbitSpeed = max(sqrt(inwardPull * orbitRadius), 38f);
                heroShip.Velocity = heroDir * orbitSpeed;
                scenarioStage.Admit();

                var pilot = new MenuOrbitPilot(orbitRadius);
                for (int i = 0; i < 10; i++)
                {
                    pilot.Step(heroShip, zone);
                    zone.Update(SimClock.GameStep);
                }

                var factions = galaxy.Factions;
                var savedZone = new SavedZone
                {
                    Name = targetZone.Name,
                    Position = targetZone.Position,
                    AdjacentZones = Array.Empty<int>(),
                    Factions = targetZone.Factions.Select(f => Array.IndexOf(factions, f)).Where(idx => idx >= 0).ToArray(),
                    Contents = zone.Snapshot(),
                    Owner = targetZone.Owner == null ? -1 : Array.IndexOf(factions, targetZone.Owner),
                    LastSeen = targetZone.LastSeen,
                    Province = 0
                };

                var savedGame = new SavedGame
                {
                    DiscoveredZones = new[] { 0 },
                    VisitedZones = new[] { 0 },
                    Background = galaxy.Background,
                    Factions = factions.Select(f => cache.RefOf(f)).ToArray(),
                    Standings = factions.Select(f => new SavedStanding
                    {
                        Faction = cache.RefOf(f),
                        Relationship = galaxy.FactionRelationships[f]
                    }).ToList(),
                    HomeZones = new Dictionary<int, int>(),
                    BossZones = new Dictionary<int, int>(),
                    CurrentZone = 0,
                    CurrentZoneEntity = zone.Entities.IndexOf(heroShip),
                    Entrance = 0,
                    Exit = -1,
                    InfluenceScale = galaxy.InfluenceScale,
                    Antagonist = default,
                    ActionBarBindings = new SavedActionBarBinding[10],
                    Credits = 0,
                    Seed = galaxy.Seed,
                    Provinces = new List<SavedProvince>
                    {
                        new SavedProvince { Seed = 0, Type = targetZone.Province.Type }
                    }
                };

                RunSave.Commit(cache, savedGame, new[] { savedZone }, ledger);
                cache.FlushAsync().GetAwaiter().GetResult();

                output.WriteLine(
                    $"Generated showcase.cc: seed={chosenSeed}, zone={targetZone.Name}, radius={zone.PopulatedRadius:F0}, " +
                    $"heroOrbit={orbitRadius:F0}, suns={zone.Suns().Count}, gasGiants={zone.PlanetInstances.Values.Count(p => p is GasGiant && !(p is Sun))}, " +
                    $"planets={zone.PlanetInstances.Values.Count(p => !(p is GasGiant))}, belts={zone.AsteroidBelts.Count}, " +
                    $"stations={zone.Entities.OfType<OrbitalEntity>().Count()}, ships={zone.Entities.OfType<Ship>().Count()}, " +
                    $"heroIdx={savedGame.CurrentZoneEntity}");
            }

            if (File.Exists(showcasePath)) File.Delete(showcasePath);
            File.Copy(tempRun, showcasePath);
            output.WriteLine($"Wrote {showcasePath} ({new FileInfo(showcasePath).Length} bytes)");
            return 0;
        }
        finally
        {
            try { if (File.Exists(tempRun)) File.Delete(tempRun); } catch { }
        }
    }

    private static float ChooseSafeHeroOrbitRadius(Zone zone, Sun sun, float2 sunPos)
    {
        float minR = max(max(sun.RocheLimit * 1.6f, sun.BodyRadius * 3.5f), 180f);
        float maxR = clamp(zone.PopulatedRadius * 0.45f, minR + 80f, 520f);

        var hazards = new List<(float dist, float margin)>();
        foreach (var kv in zone.PlanetInstances)
        {
            if (kv.Value is Sun) continue;
            var pPos = zone.GetOrbitPosition(kv.Value.BodyData.Orbit.Key);
            hazards.Add((length(pPos - sunPos), max(kv.Value.RocheLimit, kv.Value.BodyRadius * 2f) + 55f));
        }
        foreach (var belt in zone.AsteroidBelts.Values)
        {
            var orbit = zone.Orbits[belt.Data.Orbit.Key];
            if (orbit.Data.Parent.Key.Equals(sun.BodyData.Orbit.Key))
                hazards.Add((orbit.Data.Distance, 70f));
        }
        foreach (var entity in zone.Entities)
        {
            if (entity is OrbitalEntity)
                hazards.Add((length(entity.Position.xz - sunPos), 75f));
        }

        float bestR = (minR + maxR) * 0.5f;
        float bestClearance = float.NegativeInfinity;
        for (float r = minR; r <= maxR; r += 15f)
        {
            float clearance = float.PositiveInfinity;
            foreach (var (d, margin) in hazards)
                clearance = min(clearance, abs(r - d) - margin);
            float scenicBonus = -abs(r - 270f) * 0.05f;
            float score = clearance + scenicBonus;
            if (score > bestClearance)
            {
                bestClearance = score;
                bestR = r;
            }
        }
        return bestR;
    }
}
