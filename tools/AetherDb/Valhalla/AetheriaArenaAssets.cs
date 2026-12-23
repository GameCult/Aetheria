using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using GameCult.Caching;

// Immutable thread-safe shared asset bundle for AetheriaTacticalHost workers.
// Composes GameData/Aetheria.cc + GameData/Mods once into a private scratch directory
// and eagerly loads all AuthoredSettings subtrees on construction.
public sealed class AetheriaArenaAssets : IDisposable
{
    private readonly string _scratchDir;
    private int _disposed;

    public string RepoRoot { get; }
    public string ModsRoot { get; }
    public string ComposedCatalogPath { get; }
    public string CatalogRev { get; }
    public AuthoredSettings AuthoredSettings { get; }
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
            ComposedCatalogPath = AetherDb.ComposeBooted(RepoRoot, _scratchDir);
            CatalogRev = ComputeCanonicalCatalogDigest(RepoRoot, catalogPath, ModsRoot);

            AuthoredSettings = AuthoredSettings.Load(RepoRoot);
            GameplaySettings = AuthoredSettings.Read<GameplaySettings>("GameplaySettings");
            ZoneGenerationSettings = AuthoredSettings.Read<ZoneGenerationSettings>("ZoneSettings");
            PlanetSettings = AuthoredSettings.Read<PlanetSettings>("PlanetSettings");
            SectorGenerationSettings = AuthoredSettings.Read<SectorGenerationSettings>("SectorGenerationSettings");
            SectorBackgroundSettings = AuthoredSettings.Read<SectorBackgroundSettings>("SectorBackgroundSettings");
            CastBackgroundSettings = AuthoredSettings.Read<SectorBackgroundSettings>("CastBackgroundSettings");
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

    private static string ComputeCanonicalCatalogDigest(string repoRoot, string catalogPath, string modsRoot)
    {
        var inputs = new List<(string RelPath, string FullPath)>
        {
            ("GameData/Aetheria.cc", catalogPath)
        };

        if (Directory.Exists(modsRoot))
        {
            var modDirs = Directory.GetDirectories(modsRoot);
            Array.Sort(modDirs, StringComparer.Ordinal);
            for (int i = 0; i < modDirs.Length; i++)
            {
                string shipCc = Path.Combine(modDirs[i], "ship.cc");
                if (File.Exists(shipCc))
                {
                    string rel = Path.GetRelativePath(repoRoot, shipCc).Replace('\\', '/');
                    inputs.Add((rel, shipCc));
                }
            }
        }

        inputs.Sort((a, b) => string.CompareOrdinal(a.RelPath, b.RelPath));

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] lenBuf = new byte[8];

        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, inputs.Count);
        sha.AppendData(lenBuf, 0, 4);

        for (int i = 0; i < inputs.Count; i++)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(inputs[i].RelPath);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, pathBytes.Length);
            sha.AppendData(lenBuf, 0, 4);
            sha.AppendData(pathBytes);

            byte[] fileBytes = File.ReadAllBytes(inputs[i].FullPath);
            BinaryPrimitives.WriteInt64LittleEndian(lenBuf, fileBytes.LongLength);
            sha.AppendData(lenBuf, 0, 8);
            sha.AppendData(fileBytes);
        }

        byte[] digest = sha.GetHashAndReset();
        var sb = new StringBuilder(digest.Length * 2);
        for (int i = 0; i < digest.Length; i++)
            sb.Append(digest[i].ToString("x2"));
        return sb.ToString();
    }
}
