/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;

// The catalog the game boots, for tests: ShipModCatalog.ResolveCatalog over GameData/Mods, the call ActionGameManager
// makes. The game skips a broken package so a player still boots; a test never does, so an exclusion throws here and
// a broken first-party package fails the suite instead of vanishing from it.
internal static class TestCatalog
{
    private static readonly Lazy<string> Shared = new Lazy<string>(() => ForRepo(FindRepoRoot()));

    // The repo's catalog with its first-party packages composed in, resolved once per test process.
    public static string Repo => Shared.Value;

    private static readonly Lazy<string> SharedWithFixtures = new Lazy<string>(() => ForRepoWithFixtures(FindRepoRoot()));

    // The repo's catalog with its first-party packages and the test fixture packages (tests/fixtures/mods) composed in. For a
    // test whose subject is a fixture package; Repo is the catalog the game ships.
    public static string RepoWithFixtures => SharedWithFixtures.Value;

    public static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Aetheria.Shared", "Aetheria.Shared.csproj")))
                return dir.FullName;
        throw new DirectoryNotFoundException("Run from inside the Aetheria repository.");
    }

    public static CultCache OpenReadOnly(string catalogPath = null) => OpenReadOnly(catalogPath ?? Repo, out _);

    public static CultCache OpenReadOnly(string catalogPath, out SingleFileMessagePackBackingStore store)
    {
        var cache = new CultCache(Registry());
        store = new SingleFileMessagePackBackingStore(catalogPath, true);
        cache.AddBackingStore(store, AetheriaStores.CatalogTypes);
        return cache;
    }

    public static CultCache OpenCopy(string dir, bool withRunStore = true, string sourceCatalog = null)
    {
        Directory.CreateDirectory(dir);
        var catalog = Path.Combine(dir, "Aetheria.cc");
        File.Copy(sourceCatalog ?? Repo, catalog, true);
        var cache = new CultCache(Registry());
        cache.AddBackingStore(new SingleFileMessagePackBackingStore(catalog), AetheriaStores.CatalogTypes);
        if (withRunStore)
            cache.AddBackingStore(new SingleFileMessagePackBackingStore(Path.Combine(dir, "run.cc")), AetheriaStores.RunTypes);
        return cache;
    }

    public static GameplaySettings AuthoredGameplaySettings() => AuthoredSettings.Load(FindRepoRoot()).Read<GameplaySettings>("GameplaySettings");

    public static GameplaySettings Settings() => PinnedFlight(AuthoredGameplaySettings());

    public static GameplaySettings TestSettings(Action<GameplaySettings> configure = null)
    {
        var settings = new GameplaySettings
        {
            DefaultEntitySettings = new EntitySettings(),
            Tiers = new[] { new RarityTier { Name = "Common", Quality = .5f, Color = new float3(1, 1, 1) } },
            QualityPriceModifier = new ExponentialLerp()
        };
        configure?.Invoke(settings);
        return settings;
    }

    public static GameplaySettings PinnedFlight(GameplaySettings settings)
    {
        settings.ThrustScale = 1f;
        return settings;
    }

    public static PlanetSettings AuthoredPlanetSettings() => AuthoredSettings.Load(FindRepoRoot()).Read<PlanetSettings>("PlanetSettings");

    public static ZoneGenerationSettings TutorialZoneSettings() => new ZoneGenerationSettings
    {
        MassFloor = 1, SunMass = 5000, GasGiantMass = 1000, PlanetMass = 100,
        SatellitePasses = 5, SatelliteCreationMassFloor = 100, SatelliteCreationProbability = .25f,
        BinaryCreationProbability = .1f, RosetteProbability = .1f,
        ZoneRadius = new ExponentialLerp { Exponent = 1.5f, Minimum = 1000, Maximum = 10000 },
        ZoneMass = new ExponentialLerp { Exponent = 1.5f, Minimum = 10000, Maximum = 500000 },
        SubZoneCount = new ExponentialLerp { Exponent = 1.5f, Minimum = 0, Maximum = 8 },
        ZoneBoundaryRadius = .9f, BeltProbability = .25f, BeltMassCeiling = 500,
        AsteroidBeltWidth = new ExponentialCurve { Exponent = .666f, Multiplier = 5, Constant = 50 },
        AsteroidCount = new ExponentialCurve { Exponent = .5f, Multiplier = 1, Constant = 11 },
        AsteroidRotationSpeed = new ExponentialLerp { Exponent = 2, Minimum = .1f, Maximum = .5f },
        SunColorSaturation = .85f, SunSecondaryColorDistance = .33f, SunLightSaturation = .5f, SunFogTintSaturation = .55f,
        GasGiantBandCount = new ExponentialLerp { Exponent = 2, Minimum = 5, Maximum = 8 },
        GasGiantBandColorSeparation = .25f, GasGiantBandAltColorChance = .25f,
        GasGiantBandSaturation = new ExponentialLerp { Exponent = .5f, Minimum = 0, Maximum = .8f },
        GasGiantBandBrightness = new ExponentialLerp { Exponent = .25f, Minimum = .25f, Maximum = 1 },
        NameData = new string[0],
    };

    // The shipped assembly's own [CultDocument] types and nothing the test assembly registers (CultDocumentRegistry.ForTypes
    // does not re-scan the AppDomain), so this assembly's fixture documents never become catalog globals the real catalog
    // must hold. The one registry every test that opens a real catalog, and the composition behind Repo, uses.
    public static CultDocumentRegistry Registry() => CultDocumentRegistry.ForTypes(typeof(ItemData).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false })
        .Where(t => t.GetCustomAttribute<CultDocumentAttribute>() != null));

    // The catalog of the repository at repoRoot: <root>/GameData/Aetheria.cc plus <root>/GameData/Mods, composed into a
    // per-call temp directory that goes away with the process.
    public static string ForRepo(string repoRoot)
    {
        var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "aetheria-testcatalog-" + Guid.NewGuid().ToString("N"))).FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(work, true); } catch (IOException) { } };
        return Resolve(Path.Combine(repoRoot, "GameData", "Aetheria.cc"), Path.Combine(repoRoot, "GameData", "Mods"), work);
    }

    // ForRepo over a mods root assembled from GameData/Mods and tests/fixtures/mods, copied into the per-call temp directory.
    public static string ForRepoWithFixtures(string repoRoot)
    {
        var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "aetheria-testcatalog-" + Guid.NewGuid().ToString("N"))).FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(work, true); } catch (IOException) { } };
        var mods = Path.Combine(work, "Mods");
        foreach (var root in new[] { Path.Combine(repoRoot, "GameData", "Mods"), Path.Combine(repoRoot, "tests", "fixtures", "mods") })
            foreach (var package in Directory.GetDirectories(root))
            {
                var target = Directory.CreateDirectory(Path.Combine(mods, Path.GetFileName(package))).FullName;
                foreach (var file in Directory.GetFiles(package)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
        return Resolve(Path.Combine(repoRoot, "GameData", "Aetheria.cc"), mods, work);
    }

    public static string Resolve(string shippedCatalog, string modsRoot, string workDir)
    {
        // Every directory under the first-party tree is a package. The game treats a directory without a ship.cc as not a
        // package (a stray folder is not an error for a player), so the compose never names it; a first-party package whose
        // ship.cc is gone must not vanish from the catalog the suite stages from.
        var lost = Directory.Exists(modsRoot)
            ? Directory.GetDirectories(modsRoot).Where(directory => !File.Exists(Path.Combine(directory, "ship.cc"))).Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();
        if (lost.Length > 0)
            throw new InvalidOperationException("First-party packages hold no ship.cc: " + string.Join(", ", lost));
        var (catalog, excluded) = ShipModCatalog.ResolveCatalog(shippedCatalog, Path.Combine(workDir, "derived.cc"), modsRoot, Registry());
        if (excluded.Length > 0)
            throw new InvalidOperationException("First-party packages were excluded from the catalog: " +
                string.Join("; ", excluded.Select(entry => entry.Package + ": " + entry.Reason)));
        return catalog;
    }
}
