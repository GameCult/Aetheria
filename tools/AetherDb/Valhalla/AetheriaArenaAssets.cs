using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;

// Immutable thread-safe shared asset bundle for AetheriaTacticalHost workers.
// Composes GameData/Aetheria.cc + GameData/Mods once into a private scratch directory
// and eagerly loads AetheriaSettingsData from the catalog (falling back to Settings.asset only if absent).
public sealed class AetheriaArenaAssets : IDisposable
{
    private readonly string _scratchDir;
    private int _disposed;

    public string RepoRoot { get; }
    public string ModsRoot { get; }
    public string ComposedCatalogPath { get; }
    public string CatalogRev { get; }
    public AetheriaSettingsData Settings { get; }
    public string StartingHullName { get; }
    public GameplaySettings GameplaySettings { get; }
    public ZoneGenerationSettings ZoneGenerationSettings { get; }
    public PlanetSettings PlanetSettings { get; }
    public SectorGenerationSettings SectorGenerationSettings { get; }
    public SectorBackgroundSettings SectorBackgroundSettings { get; }
    public SectorBackgroundSettings CastBackgroundSettings { get; }

    private AetheriaArenaAssets(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot))
            throw new ArgumentException("Repository root cannot be null or whitespace.", nameof(repoRoot));

        RepoRoot = Path.GetFullPath(repoRoot);
        var catalogPath = Path.Combine(RepoRoot, "GameData", "Aetheria.cc");
        if (!File.Exists(catalogPath))
            throw new FileNotFoundException($"Missing shipped catalog at {catalogPath}.", catalogPath);

        ModsRoot = Path.Combine(RepoRoot, "GameData", "Mods");
        _scratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aeth-arena-assets-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            ComposedCatalogPath = AetherDb.ComposeBooted(RepoRoot, _scratchDir, out var includedModIds, out _);
            var includedIdSet = new HashSet<string>(includedModIds ?? Array.Empty<string>(), StringComparer.Ordinal);

            ShipAuthoring[] includedShips;
            using (var cache = AetheriaStores.Open(ComposedCatalogPath, catalogWritable: false, kindlessStation: _ => { }))
            {
                Settings = AetherDb.LoadSettings(cache, RepoRoot);
                StartingHullName = Settings.StartingHullName;
                GameplaySettings = Settings.GameplaySettings;
                ZoneGenerationSettings = Settings.ZoneSettings;
                PlanetSettings = Settings.PlanetSettings;
                SectorGenerationSettings = Settings.SectorGenerationSettings;
                SectorBackgroundSettings = Settings.SectorBackgroundSettings;
                CastBackgroundSettings = Settings.CastBackgroundSettings;

                includedShips = cache.GetAll<ShipAuthoring>()
                    .Where(ship =>
                        !string.IsNullOrWhiteSpace(ship.Id) &&
                        ShipModCatalog.IsModKey(cache.RefOf(ship).Key) &&
                        includedIdSet.Contains(ship.Id))
                    .OrderBy(ship => ship.Id, StringComparer.Ordinal)
                    .ToArray();
            }

            if (includedShips.Length != includedIdSet.Count)
                throw new InvalidOperationException(
                    $"Composed catalog ShipAuthoring mismatch: expected {includedIdSet.Count} included mod records, found {includedShips.Length}.");

            CatalogRev = ComputeCanonicalCatalogDigest(catalogPath, ModsRoot, includedShips, Settings);
        }
        catch
        {
            TryDeleteScratch();
            throw;
        }
    }

    public static AetheriaArenaAssets Load(string repoRoot = null) =>
        new AetheriaArenaAssets(repoRoot ?? AetherDb.FindRoot());

    public CultCache OpenMatchCache(string runPath)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(AetheriaArenaAssets));
        if (string.IsNullOrWhiteSpace(runPath))
            throw new ArgumentException("Run path cannot be null or whitespace.", nameof(runPath));

        return AetheriaStores.Open(
            ComposedCatalogPath,
            runPath: runPath,
            catalogWritable: false,
            kindlessStation: _ => { });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        TryDeleteScratch();
    }

    private void TryDeleteScratch()
    {
        if (string.IsNullOrEmpty(_scratchDir))
            return;
        try
        {
            if (Directory.Exists(_scratchDir))
                Directory.Delete(_scratchDir, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string ComputeCanonicalCatalogDigest(
        string catalogPath,
        string modsRoot,
        ShipAuthoring[] includedShips,
        AetheriaSettingsData settings)
    {
        var inputs = new List<(string Key, byte[] Bytes)>
        {
            ("GameData/Aetheria.cc", File.ReadAllBytes(catalogPath))
        };

        var settingsOptions = CultDocumentMessagePackSerialization.OptionsFor(typeof(AetheriaSettingsData).Assembly);
        inputs.Add(("Settings/AetheriaSettingsData", MessagePackSerializer.Serialize(settings, settingsOptions)));

        if (includedShips != null && includedShips.Length > 0)
        {
            if (!Directory.Exists(modsRoot))
                throw new DirectoryNotFoundException($"Missing Mods root at '{modsRoot}' for {includedShips.Length} included mod package(s).");

            var fullModsRoot = Path.GetFullPath(modsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var seenRelPaths = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < includedShips.Length; i++)
            {
                var ship = includedShips[i];
                string shipCc = ShipModCatalog.ResolveModAssetPath(fullModsRoot, ship.Id, "ship.cc");
                if (!File.Exists(shipCc))
                    throw new FileNotFoundException($"Included mod '{ship.Id}' is missing ship.cc at '{shipCc}'.", shipCc);

                string relCc = $"GameData/Mods/{ship.Id}/ship.cc";
                if (seenRelPaths.Add(relCc))
                    inputs.Add((relCc, File.ReadAllBytes(shipCc)));

                if (string.IsNullOrWhiteSpace(ship.ModelAsset))
                    throw new InvalidOperationException($"Included mod '{ship.Id}' has empty ModelAsset.");

                string modelPath = ShipModCatalog.ResolveModAssetPath(fullModsRoot, ship.Id, ship.ModelAsset);
                if (!File.Exists(modelPath))
                    throw new FileNotFoundException($"Included mod '{ship.Id}' is missing model asset at '{modelPath}'.", modelPath);

                string modDir = Path.Combine(fullModsRoot, ship.Id);
                string relInsideMod = Path.GetRelativePath(modDir, modelPath).Replace('\\', '/');
                string relModel = $"GameData/Mods/{ship.Id}/{relInsideMod}";
                if (seenRelPaths.Add(relModel))
                    inputs.Add((relModel, File.ReadAllBytes(modelPath)));
            }
        }

        inputs.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] lenBuf = new byte[8];

        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, inputs.Count);
        sha.AppendData(lenBuf, 0, 4);

        for (int i = 0; i < inputs.Count; i++)
        {
            byte[] keyBytes = Encoding.UTF8.GetBytes(inputs[i].Key);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, keyBytes.Length);
            sha.AppendData(lenBuf, 0, 4);
            sha.AppendData(keyBytes);

            byte[] contentBytes = inputs[i].Bytes;
            BinaryPrimitives.WriteInt64LittleEndian(lenBuf, contentBytes.LongLength);
            sha.AppendData(lenBuf, 0, 8);
            sha.AppendData(contentBytes);
        }

        byte[] digest = sha.GetHashAndReset();
        var sb = new StringBuilder(digest.Length * 2);
        for (int i = 0; i < digest.Length; i++)
            sb.Append(digest[i].ToString("x2"));
        return sb.ToString();
    }
}
