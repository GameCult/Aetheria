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
    private const float OffStageMaxDistance = 1800f;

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

        var candidates = new List<(uint seed, int zi, string name, int score)>();

        var tempProbeRun = Path.Combine(Path.GetTempPath(), $"aetheria-showcase-probe-{Guid.NewGuid():N}.cc");
        try
        {
            using (var probeCache = AetheriaStores.Open(baseCatalog, runPath: tempProbeRun))
            {
            var probeLedger = new ProvenanceLedger();
            var probeItems = new ItemManager(1u, probeCache, probeLedger, gameplaySettings, _ => { });
            for (uint seed = 1; seed <= 12; seed++)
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

                    if (suns != 1 || gasGiants < 1 || rocky < 2 || belts < 1) continue;
                    if (z.PopulatedRadius < 700f || z.PopulatedRadius > 2600f) continue;

                    int score = Math.Min(gasGiants, 3) * 25 + Math.Min(rocky, 6) * 10 + Math.Min(belts, 3) * 20;
                    candidates.Add((seed, zi, gz.Name, score));
                }
            }
        }
        }
        finally
        {
            try { if (File.Exists(tempProbeRun)) File.Delete(tempProbeRun); } catch { }
        }

        if (candidates.Count == 0)
            throw new InvalidOperationException("No qualifying showcase zone found across probe seeds 1..12.");

        candidates = candidates.OrderByDescending(c => c.score).ThenBy(c => c.seed).ThenBy(c => c.zi).ToList();
        uint chosenSeed = 0;
        int chosenZoneIndex = -1;

        var tempRun = Path.Combine(Path.GetTempPath(), $"aetheria-showcase-{Guid.NewGuid():N}.cc");
        try
        {
            using (var cache = AetheriaStores.Open(baseCatalog, runPath: tempRun))
            {
                Zone zone = null;
                Ship heroShip = null;
                Galaxy chosenGalaxy = null;
                GalaxyZone targetZone = null;
                ItemManager items = null;
                ProvenanceLedger ledger = null;
                float orbitRadius = 0f;
                float chosenAngle = 0f;
                float chosenOrbitSpeed = 0f;
                float verifiedMinDotVel = 0f;
                float verifiedMinDotTan = 0f;
                PruneStats chosenPrune = default;
                int probeCount = 0;

                float[] candidateAngles =
                {
                    0f,
                    0.5f * PI,
                    PI,
                    1.5f * PI,
                    0.25f * PI,
                    0.75f * PI,
                    1.25f * PI,
                    1.75f * PI
                };

                foreach (var cand in candidates.Take(24))
                {
                    var zoneLedger = new ProvenanceLedger();
                    var zoneItems = new ItemManager(cand.seed * 0x9E3779B1u + 1u, cache, zoneLedger, gameplaySettings, _ => { });
                    var stage = new GalaxyStage(sectorSettings, sectorBackground, castBackground, cache, _ => { }, null, () => cand.seed);
                    var galaxy = RunStart.Generate(new MainGalaxy(), stage);
                    var gz = galaxy.Zones[cand.zi];
                    var basePack = ZoneGenerator.GenerateZone(zoneItems, zoneSettings, planetSettings, galaxy, gz, ambient: true);

                    var prePruneItems = new ItemManager(cand.seed * 0x9E3779B1u + 1u, cache, EntitySerializer.Copy(zoneLedger), gameplaySettings, _ => { });
                    var prePruneZone = new Zone(prePruneItems, planetSettings, EntitySerializer.Copy(basePack), gz, galaxy);
                    var pruneStats = PruneOffStageCluster(basePack, cache, prePruneZone, OffStageMaxDistance);

                    var inspectItems = new ItemManager(cand.seed * 0x9E3779B1u + 1u, cache, EntitySerializer.Copy(zoneLedger), gameplaySettings, _ => { });
                    var inspectZone = new Zone(inspectItems, planetSettings, EntitySerializer.Copy(basePack), gz, galaxy);
                    if (inspectZone.Suns().Count != 1 ||
                        inspectZone.PlanetInstances.Values.Count(p => p is GasGiant && !(p is Sun)) < 1 ||
                        inspectZone.PlanetInstances.Values.Count(p => !(p is GasGiant)) < 2 ||
                        inspectZone.AsteroidBelts.Count < 1 ||
                        inspectZone.Entities.OfType<OrbitalEntity>().Count() < 1 ||
                        inspectZone.Entities.OfType<Ship>().Count() < 1)
                    {
                        foreach (var body in basePack.Planets) cache.Remove(body.Key);
                        foreach (var orbit in basePack.Orbits) cache.Remove(orbit.Key);
                        continue;
                    }

                    var sun = inspectZone.Suns().First();
                    var sunPos = inspectZone.GetOrbitPosition(sun.BodyData.Orbit.Key);
                    var candidateRadii = RankHeroOrbitRadii(inspectZone, sun, sunPos);

                    string firstFail = null;
                    int zoneProbes = 0;
                    foreach (float rCandidate in candidateRadii.Take(6))
                    {
                        foreach (float angle in candidateAngles)
                        {
                            probeCount++;
                            zoneProbes++;
                            var candLedger = EntitySerializer.Copy(zoneLedger);
                            var candItems = new ItemManager(cand.seed * 0x9E3779B1u + 1u, cache, candLedger, gameplaySettings, _ => { });
                            var candZone = new Zone(candItems, planetSettings, EntitySerializer.Copy(basePack), gz, galaxy);
                            var candSunPos = MenuOrbitPilot.SunPosition(candZone);
                            var radial = new float2(cos(angle), sin(angle));
                            var heroPos = candSunPos + radial * rCandidate;
                            var heroDir = new float2(-radial.y, radial.x);

                            var candStage = new ScenarioStage(candItems, candZone, startingHull);
                            var fit = DemoTerminus.Starter(candStage);
                            var candHero = candStage.Player(fit, heroPos, heroDir);
                            if (candHero == null)
                                throw new InvalidOperationException($"Failed to stage DemoTerminus.Starter hero ship: {string.Join("; ", candStage.Failures)}");

                            var force = candZone.GetForce(heroPos);
                            float inwardPull = max(0f, -dot(force, radial));
                            float orbitSpeed = sqrt(inwardPull * rCandidate);
                            candHero.Velocity = heroDir * orbitSpeed;
                            candStage.Admit();

                            var snapshotPack = candZone.Snapshot();
                            var verifyItems = new ItemManager(RunStart.ItemSeed(galaxy, RunStart.ContinueStep), cache, EntitySerializer.Copy(candLedger), gameplaySettings, _ => { });
                            if (!Verify300sClearOrbit(verifyItems, planetSettings, snapshotPack, gz, galaxy, candZone.Entities.IndexOf(candHero), rCandidate, out float minDotVel, out float minDotTan, out string failReason))
                            {
                                firstFail ??= $"r={rCandidate:F0},a={angle:F2}: {failReason}";
                                continue;
                            }

                            chosenSeed = cand.seed;
                            chosenZoneIndex = cand.zi;
                            chosenGalaxy = galaxy;
                            targetZone = gz;
                            ledger = zoneLedger;
                            items = zoneItems;
                            zone = new Zone(items, planetSettings, EntitySerializer.Copy(basePack), gz, galaxy);
                            var finalStage = new ScenarioStage(items, zone, startingHull);
                            var finalFit = DemoTerminus.Starter(finalStage);
                            heroShip = finalStage.Player(finalFit, heroPos, heroDir);
                            if (heroShip == null)
                                throw new InvalidOperationException($"Failed to stage DemoTerminus.Starter hero ship: {string.Join("; ", finalStage.Failures)}");
                            heroShip.Velocity = heroDir * orbitSpeed;
                            finalStage.Admit();
                            targetZone.Contents = zone;

                            orbitRadius = rCandidate;
                            chosenAngle = angle;
                            chosenOrbitSpeed = orbitSpeed;
                            verifiedMinDotVel = minDotVel;
                            verifiedMinDotTan = minDotTan;
                            chosenPrune = pruneStats;
                            break;
                        }
                        if (zone != null) break;
                    }

                    if (zone != null) break;
                    output.WriteLine($"Probe miss seed={cand.seed} zone={cand.name} score={cand.score} probes={zoneProbes} sample=[{firstFail}]");
                    foreach (var body in basePack.Planets) cache.Remove(body.Key);
                    foreach (var orbit in basePack.Orbits) cache.Remove(orbit.Key);
                }

                if (zone == null || heroShip == null)
                    throw new InvalidOperationException($"No collision-free 300s hero orbit found across {probeCount} candidates across {candidates.Count} zones.");

                var galaxyForSave = chosenGalaxy;
                var factions = galaxyForSave.Factions;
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
                    Background = galaxyForSave.Background,
                    Factions = factions.Select(f => cache.RefOf(f)).ToArray(),
                    Standings = factions.Select(f => new SavedStanding
                    {
                        Faction = cache.RefOf(f),
                        Relationship = galaxyForSave.FactionRelationships[f]
                    }).ToList(),
                    HomeZones = new Dictionary<int, int>(),
                    BossZones = new Dictionary<int, int>(),
                    CurrentZone = 0,
                    CurrentZoneEntity = zone.Entities.IndexOf(heroShip),
                    Entrance = 0,
                    Exit = -1,
                    InfluenceScale = galaxyForSave.InfluenceScale,
                    Antagonist = default,
                    ActionBarBindings = new SavedActionBarBinding[10],
                    Credits = 0,
                    Seed = galaxyForSave.Seed,
                    Provinces = new List<SavedProvince>
                    {
                        new SavedProvince { Seed = 0, Type = targetZone.Province.Type }
                    }
                };

                RunSave.Commit(cache, savedGame, new[] { savedZone }, ledger);
                cache.FlushAsync().GetAwaiter().GetResult();

                var (maxBodyDist, maxEntityDist) = MaxRemainingDistances(zone);
                output.WriteLine(
                    $"Generated showcase.cc: seed={chosenSeed}, zone={targetZone.Name}, radius={zone.PopulatedRadius:F0}, " +
                    $"heroOrbit={orbitRadius:F0}, angle={chosenAngle:F2}, orbitSpeed={chosenOrbitSpeed:F2}, " +
                    $"probes={probeCount}, minDotVel={verifiedMinDotVel:F4}, minDotTan={verifiedMinDotTan:F4}, " +
                    $"suns={zone.Suns().Count}, gasGiants={zone.PlanetInstances.Values.Count(p => p is GasGiant && !(p is Sun))}, " +
                    $"planets={zone.PlanetInstances.Values.Count(p => !(p is GasGiant))}, belts={zone.AsteroidBelts.Count}, " +
                    $"stations={zone.Entities.OfType<OrbitalEntity>().Count()}, ships={zone.Entities.OfType<Ship>().Count()}, " +
                    $"pruned=(orbits={chosenPrune.OrbitsRemoved},bodies={chosenPrune.BodiesRemoved},stations={chosenPrune.OrbitalEntitiesRemoved},ships={chosenPrune.ShipsRemoved}), " +
                    $"maxDist=(body={maxBodyDist:F1},entity={maxEntityDist:F1}), heroIdx={savedGame.CurrentZoneEntity}");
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

    private static bool Verify300sClearOrbit(
        ItemManager items,
        PlanetSettings planetSettings,
        ZonePack snapshotPack,
        GalaxyZone galaxyZone,
        Galaxy galaxy,
        int heroIdx,
        float orbitRadius,
        out float minDotFwdVel,
        out float minDotFwdTan,
        out string failReason)
    {
        minDotFwdVel = float.PositiveInfinity;
        minDotFwdTan = float.PositiveInfinity;
        failReason = null;

        var simZone = new Zone(items, planetSettings, snapshotPack, galaxyZone, galaxy);
        if (heroIdx < 0 || heroIdx >= simZone.Entities.Count) { failReason = "bad-heroIdx"; return false; }
        if (!(simZone.Entities[heroIdx] is Ship hero)) { failReason = "not-ship"; return false; }

        var pilot = new MenuOrbitPilot(orbitRadius);
        int steps = (int)Math.Ceiling(300f / SimClock.GameStep);
        int thrusters = 0;

        for (int i = 0; i < steps; i++)
        {
            pilot.Step(hero, simZone);
            simZone.Update(SimClock.GameStep);

            if (!simZone.Entities.Contains(hero)) { failReason = $"destroyed@{i}"; return false; }
            if (!float.IsFinite(hero.Position.x) || !float.IsFinite(hero.Position.y) || !float.IsFinite(hero.Position.z) ||
                !float.IsFinite(hero.Velocity.x) || !float.IsFinite(hero.Velocity.y) ||
                !float.IsFinite(hero.Direction.x) || !float.IsFinite(hero.Direction.y))
            { failReason = $"nan@{i}"; return false; }

            var rel = hero.Position.xz - MenuOrbitPilot.SunPosition(simZone);
            float r = length(rel);
            if (r <= orbitRadius * 0.7f || r >= orbitRadius * 1.3f)
            { failReason = $"radius@{i}:{r:F1}/{orbitRadius:F0}"; return false; }

            if (hero.GetBehaviors<Thruster>().Any(t => t.Axis > 0f)) thrusters++;

            var radial = r > 1e-4f ? rel / r : new float2(1f, 0f);
            var tangent = new float2(-radial.y, radial.x);
            var fwd = normalize(hero.Direction);
            var velSq = lengthsq(hero.Velocity);
            if (velSq <= 1e-8f) { failReason = $"zeroVel@{i}"; return false; }
            var vel = hero.Velocity / sqrt(velSq);

            float dotVel = dot(fwd, vel);
            float dotTan = dot(fwd, tangent);
            if (dotVel <= 0.955f || dotTan <= 0.955f)
            { failReason = $"dot@{i}:vel={dotVel:F4},tan={dotTan:F4},r={r:F1}"; return false; }

            minDotFwdVel = min(minDotFwdVel, dotVel);
            minDotFwdTan = min(minDotFwdTan, dotTan);
        }

        if (thrusters <= steps / 2) { failReason = $"thrusters={thrusters}/{steps}"; return false; }
        return true;
    }

    private static List<float> RankHeroOrbitRadii(Zone zone, Sun sun, float2 sunPos)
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

        var ranked = new List<(float r, float score)>();
        for (float r = minR; r <= maxR; r += 15f)
        {
            float clearance = float.PositiveInfinity;
            foreach (var (d, margin) in hazards)
                clearance = min(clearance, abs(r - d) - margin);
            float scenicBonus = -abs(r - 270f) * 0.05f;
            ranked.Add((r, clearance + scenicBonus));
        }

        return ranked.OrderByDescending(x => x.score).Select(x => x.r).ToList();
    }

    private readonly struct PruneStats
    {
        public PruneStats(int orbitsRemoved, int bodiesRemoved, int orbitalEntitiesRemoved, int shipsRemoved)
        {
            OrbitsRemoved = orbitsRemoved;
            BodiesRemoved = bodiesRemoved;
            OrbitalEntitiesRemoved = orbitalEntitiesRemoved;
            ShipsRemoved = shipsRemoved;
        }

        public int OrbitsRemoved { get; }
        public int BodiesRemoved { get; }
        public int OrbitalEntitiesRemoved { get; }
        public int ShipsRemoved { get; }
    }

    private static PruneStats PruneOffStageCluster(ZonePack basePack, CultCache cache, Zone inspectZone, float maxDistance)
    {
        var primarySun = inspectZone.Suns().OrderByDescending(s => s.BodyData.Mass).FirstOrDefault();
        if (primarySun == null)
            return default;

        var primaryOrbitKey = primarySun.BodyData.Orbit.Key;
        var primarySunPos = inspectZone.GetOrbitPosition(primaryOrbitKey);
        var secondarySunOrbits = new HashSet<CultRecordKey>(
            inspectZone.Suns()
                .Where(s => s != primarySun)
                .Select(s => s.BodyData.Orbit.Key));

        var childrenByParent = new Dictionary<CultRecordKey, List<CultRecordKey>>();
        foreach (var orbitRef in basePack.Orbits)
        {
            if (!inspectZone.Orbits.TryGetValue(orbitRef.Key, out var orbit)) continue;
            var parentKey = orbit.Data.Parent.Key;
            if (!parentKey.IsSet()) continue;
            if (!childrenByParent.TryGetValue(parentKey, out var list))
                childrenByParent[parentKey] = list = new List<CultRecordKey>();
            list.Add(orbitRef.Key);
        }

        var keptOrbits = new HashSet<CultRecordKey> { primaryOrbitKey };
        // Keep every ancestor orbit of primarySun (e.g. rosette/binary barycenter) so WellTree.PullAround
        // never hits a dangling parent key when primarySun itself is parented.
        var ancestorCursor = primaryOrbitKey;
        while (inspectZone.Orbits.TryGetValue(ancestorCursor, out var currentOrbit) &&
               currentOrbit.Data.Parent.Key.IsSet())
        {
            var ancestorKey = currentOrbit.Data.Parent.Key;
            if (!keptOrbits.Add(ancestorKey)) break;
            ancestorCursor = ancestorKey;
        }

        var reachFromPrimary = new Dictionary<CultRecordKey, float> { [primaryOrbitKey] = 0f };
        var queue = new Queue<CultRecordKey>();
        queue.Enqueue(primaryOrbitKey);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            if (!childrenByParent.TryGetValue(parent, out var children)) continue;
            float parentReach = reachFromPrimary[parent];
            foreach (var childKey in children)
            {
                if (secondarySunOrbits.Contains(childKey)) continue;
                if (!inspectZone.Orbits.TryGetValue(childKey, out var childOrbit)) continue;
                float childReach = parentReach + childOrbit.Data.Distance;
                if (childReach > maxDistance) continue;
                if (keptOrbits.Add(childKey))
                {
                    reachFromPrimary[childKey] = childReach;
                    queue.Enqueue(childKey);
                }
            }
        }

        var removedOrbitKeys = new HashSet<CultRecordKey>();
        int orbitsRemoved = 0;
        for (int i = basePack.Orbits.Count - 1; i >= 0; i--)
        {
            var key = basePack.Orbits[i].Key;
            if (keptOrbits.Contains(key)) continue;
            basePack.Orbits.RemoveAt(i);
            cache.Remove(key);
            removedOrbitKeys.Add(key);
            orbitsRemoved++;
        }

        var keptBodies = new HashSet<CultRecordKey>();
        int bodiesRemoved = 0;
        for (int i = basePack.Planets.Count - 1; i >= 0; i--)
        {
            var bodyRef = basePack.Planets[i];
            if (inspectZone.Planets.TryGetValue(bodyRef.Key, out var bodyData) && keptOrbits.Contains(bodyData.Orbit.Key))
            {
                keptBodies.Add(bodyRef.Key);
                continue;
            }
            basePack.Planets.RemoveAt(i);
            cache.Remove(bodyRef.Key);
            bodiesRemoved++;
        }
        if (basePack.ChunkWear != null)
            basePack.ChunkWear.RemoveAll(wear => !keptBodies.Contains(wear.Field));

        int orbitalEntitiesRemoved = 0;
        int shipsRemoved = 0;
        for (int i = basePack.Entities.Count - 1; i >= 0; i--)
        {
            var entityPack = basePack.Entities[i];
            if (entityPack is OrbitalEntityPack orbitalPack)
            {
                if (!keptOrbits.Contains(orbitalPack.Orbit.Key))
                {
                    basePack.Entities.RemoveAt(i);
                    orbitalEntitiesRemoved++;
                }
                continue;
            }

            if (entityPack is ShipPack shipPack)
            {
                var inspectShip = i < inspectZone.Entities.Count ? inspectZone.Entities[i] as Ship : null;
                var pos = inspectShip != null ? inspectShip.Position : shipPack.Position;
                if (length(pos.xz - primarySunPos) > maxDistance)
                {
                    basePack.Entities.RemoveAt(i);
                    shipsRemoved++;
                }
                else if (inspectShip != null && lengthsq(shipPack.Position) < 1f)
                {
                    // Bake inspectZone's deterministic scatter position so pruning earlier entities
                    // does not shift ordinal and re-scatter this ship beyond maxDistance.
                    shipPack.Position = inspectShip.Position;
                }
                continue;
            }

            basePack.Entities.RemoveAt(i);
        }

        if (removedOrbitKeys.Count > 0)
        {
            var removedOrderKeys = new HashSet<CultRecordKey>();
            foreach (var order in cache.GetAll<HaulOrderData>().ToArray())
            {
                if (removedOrbitKeys.Contains(order.From.Key) || removedOrbitKeys.Contains(order.To.Key))
                {
                    var orderKey = cache.RefOf(order).Key;
                    removedOrderKeys.Add(orderKey);
                    cache.Remove(orderKey);
                }
            }
            if (removedOrderKeys.Count > 0)
            {
                foreach (var entityPack in basePack.Entities)
                    ClearHaulRefs(entityPack, removedOrderKeys);
            }
        }

        return new PruneStats(orbitsRemoved, bodiesRemoved, orbitalEntitiesRemoved, shipsRemoved);
    }

    private static void ClearHaulRefs(EntityPack pack, HashSet<CultRecordKey> removedOrderKeys)
    {
        if (pack == null) return;
        if (pack.Haul.Key.IsSet() && removedOrderKeys.Contains(pack.Haul.Key))
            pack.Haul = default;
        if (pack.Children == null) return;
        foreach (var child in pack.Children)
            ClearHaulRefs(child, removedOrderKeys);
    }

    private static (float maxBodyDist, float maxEntityDist) MaxRemainingDistances(Zone zone)
    {
        var primarySun = zone.Suns().FirstOrDefault();
        if (primarySun == null) return (0f, 0f);
        var sunPos = zone.GetOrbitPosition(primarySun.BodyData.Orbit.Key);

        float maxBodyDist = 0f;
        foreach (var body in zone.PlanetInstances.Values)
            maxBodyDist = max(maxBodyDist, length(zone.GetOrbitPosition(body.BodyData.Orbit.Key) - sunPos));
        foreach (var beltKey in zone.AsteroidBelts.Keys)
            maxBodyDist = max(maxBodyDist, length(zone.GetOrbitPosition(zone.Planets[beltKey].Orbit.Key) - sunPos));

        float maxEntityDist = 0f;
        foreach (var entity in zone.Entities)
        {
            float d = entity is OrbitalEntity orbital
                ? length(zone.GetOrbitPosition(orbital.OrbitData) - sunPos)
                : length(entity.Position.xz - sunPos);
            maxEntityDist = max(maxEntityDist, d);
        }
        return (maxBodyDist, maxEntityDist);
    }
}
