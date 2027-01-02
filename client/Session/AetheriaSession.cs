/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using GameCult.Caching;

namespace Aetheria.Client.Session;

// Owns a single booted Aetheria simulation session (CultCache, composed mods catalog,
// AetheriaSettingsData loaded exclusively from GameData/Aetheria.cc, Galaxy, Zone, PlayerShip, SimClock).
// Zero Unity / Godot / Assets / YamlDotNet coupling.
public sealed class AetheriaSession : IDisposable
{
    public const uint DefaultSeed = 42u;

    public string DataRoot { get; }
    public string ModsRoot { get; }
    public string CatalogPath { get; }
    public string TempRoot { get; }
    public ShipModCatalog.Exclusion[] ExcludedMods { get; }
    public CultCache Cache { get; }
    public AetheriaSettingsData Settings { get; }
    public ItemManager Items { get; }
    public Galaxy Galaxy { get; }
    public Zone Zone { get; }
    public Ship PlayerShip { get; }
    public int Credits { get; set; }
    public SimClock Clock { get; }
    public uint Seed { get; }

    private bool _disposed;

    private AetheriaSession(
        string dataRoot,
        string modsRoot,
        string catalogPath,
        string tempRoot,
        ShipModCatalog.Exclusion[] excludedMods,
        CultCache cache,
        AetheriaSettingsData settings,
        ItemManager items,
        Galaxy galaxy,
        Zone zone,
        Ship playerShip,
        int credits,
        uint seed)
    {
        DataRoot = dataRoot;
        ModsRoot = modsRoot;
        CatalogPath = catalogPath;
        TempRoot = tempRoot;
        ExcludedMods = excludedMods;
        Cache = cache;
        Settings = settings;
        Items = items;
        Galaxy = galaxy;
        Zone = zone;
        PlayerShip = playerShip;
        Credits = credits;
        Clock = SimClock.ForGame();
        Seed = seed;
    }

    public static AetheriaSession BootDemoTerminus(
        string dataRootOverride = null,
        uint? seedOverride = null,
        Action<string> log = null,
        string hullNameOverride = null)
    {
        log ??= Console.WriteLine;
        var dataRoot = ResolveDataRoot(dataRootOverride);
        var seed = seedOverride ?? ParseSeedArg() ?? DefaultSeed;
        if (seed == 0u) seed = DefaultSeed;

        var shippedCatalog = Path.Combine(dataRoot, "GameData", "Aetheria.cc");
        var modsRoot = Path.Combine(dataRoot, "GameData", "Mods");
        if (!File.Exists(shippedCatalog))
            throw new FileNotFoundException($"Shipped catalog not found at '{shippedCatalog}'.", shippedCatalog);

        var tempRoot = Path.Combine(Path.GetTempPath(), "aetheria-fensalir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        CultCache cache = null;
        try
        {
            var derivedCatalog = Path.Combine(tempRoot, "derived.cc");
            var runPath = Path.Combine(tempRoot, "run.cc");

            var (composedCatalog, excluded) = ShipModCatalog.ResolveCatalog(
                shippedCatalog, derivedCatalog, modsRoot);

            cache = AetheriaStores.Open(
                composedCatalog,
                runPath: runPath,
                playerPath: null,
                catalogWritable: false);

            var settings = AetheriaSettingsData.Load(cache);
            var lots = new ProvenanceLedger();
            var items = new ItemManager(seed, cache, lots, settings.GameplaySettings, msg => log($"[Items] {msg}"), modsRoot);

            var scenario = Scenarios.Terminus;
            var stage = new GalaxyStage(
                settings.SectorGenerationSettings,
                settings.SectorBackgroundSettings,
                settings.CastBackgroundSettings,
                cache,
                msg => log($"[Galaxy] {msg}"),
                progress: null,
                clock: () => seed);

            var galaxy = RunStart.Generate(scenario, stage);
            var failures = new List<string>();
            Zone entranceZone = null;
            var startingHull = string.IsNullOrWhiteSpace(hullNameOverride)
                ? settings.StartingHullName
                : hullNameOverride;
            var staged = RunStart.Begin(
                items,
                settings.ZoneSettings,
                settings.PlanetSettings,
                galaxy,
                scenario,
                startingHull,
                failures,
                enter: () => entranceZone = galaxy.Entrance.Contents);

            if (staged == null)
            {
                var detail = failures.Count > 0 ? string.Join("; ", failures) : "unknown failure";
                throw new InvalidOperationException($"DemoTerminus failed to start: {detail}");
            }

            entranceZone ??= galaxy.Entrance.Contents;
            if (entranceZone == null)
                throw new InvalidOperationException("DemoTerminus produced no live entrance Zone.");

            var playerShip = staged.Player;
            if (!string.IsNullOrWhiteSpace(hullNameOverride) &&
                !string.Equals(playerShip.HullData?.Name, hullNameOverride, StringComparison.OrdinalIgnoreCase))
            {
                var altName = hullNameOverride.Replace(' ', '-');
                HullData matchedHull = null;
                foreach (var hull in cache.GetAll<HullData>())
                {
                    if (string.Equals(hull.Name, hullNameOverride, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(hull.Name, altName, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedHull = hull;
                        break;
                    }
                }

                if (matchedHull == null)
                    throw new InvalidOperationException($"Hull override '{hullNameOverride}' was not found in the composed catalog.");

                var spawnPos = new CultMath.float2(playerShip.Position.x, playerShip.Position.z);
                var spawnFacing = playerShip.Direction;
                var summonFailures = new List<string>();
                var spawned = ZoneStage.Summon(
                    items,
                    entranceZone,
                    stage => stage.Place(stage.Generated(matchedHull.Name, playerShip.Faction) ?? stage.Bare(matchedHull.Name), spawnPos, facing: spawnFacing, piloted: false),
                    summonFailures);

                if (spawned == null || spawned.Count == 0 || spawned[0] is not Ship replacement)
                {
                    summonFailures.Clear();
                    spawned = ZoneStage.Summon(
                        items,
                        entranceZone,
                        stage => stage.Place(stage.Bare(matchedHull.Name), spawnPos, facing: spawnFacing, piloted: false),
                        summonFailures);
                }

                if (spawned == null || spawned.Count == 0 || spawned[0] is not Ship nextShip)
                {
                    var detail = summonFailures.Count > 0 ? string.Join("; ", summonFailures) : "unknown failure";
                    throw new InvalidOperationException($"Failed to spawn hull override '{matchedHull.Name}': {detail}");
                }

                playerShip.IsPlayerShip = false;
                nextShip.IsPlayerShip = true;
                entranceZone.Remove(playerShip);
                playerShip.Deactivate();
                playerShip = nextShip;
                log($"[AetheriaSession] Starter hull overridden to '{playerShip.HullData?.Name}' (from '{staged.Player.HullData?.Name}', IsPlayerShip={playerShip.IsPlayerShip}).");
            }

            return new AetheriaSession(
                dataRoot,
                modsRoot,
                composedCatalog,
                tempRoot,
                excluded ?? Array.Empty<ShipModCatalog.Exclusion>(),
                cache,
                settings,
                items,
                galaxy,
                entranceZone,
                playerShip,
                staged.Credits,
                seed);
        }
        catch
        {
            cache?.Dispose();
            TryDeleteDirectory(tempRoot);
            throw;
        }
    }

    public static string ResolveDataRoot(string explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            var full = Path.GetFullPath(explicitRoot);
            if (File.Exists(Path.Combine(full, "GameData", "Aetheria.cc")))
                return full;
            throw new DirectoryNotFoundException($"--data-root='{explicitRoot}' does not contain GameData/Aetheria.cc.");
        }

        var argRoot = ParseStringArg("--data-root=");
        if (!string.IsNullOrWhiteSpace(argRoot))
        {
            var full = Path.GetFullPath(argRoot);
            if (File.Exists(Path.Combine(full, "GameData", "Aetheria.cc")))
                return full;
            throw new DirectoryNotFoundException($"--data-root='{argRoot}' does not contain GameData/Aetheria.cc.");
        }

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "GameData", "Aetheria.cc")))
                    return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not locate GameData/Aetheria.cc walking up from '{Directory.GetCurrentDirectory()}' or '{AppContext.BaseDirectory}'. Pass --data-root=<path>.");
    }

    private static string ParseStringArg(string prefix)
    {
        foreach (var arg in Environment.GetCommandLineArgs())
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return arg.Substring(prefix.Length).Trim('"');
        }
        return null;
    }

    private static uint? ParseSeedArg()
    {
        var raw = ParseStringArg("--seed=");
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return uint.TryParse(raw, out var value) && value != 0u ? value : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Cache?.Dispose(); } catch { /* ignore on shutdown */ }
        TryDeleteDirectory(TempRoot);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup; never block exit.
        }
    }
}
