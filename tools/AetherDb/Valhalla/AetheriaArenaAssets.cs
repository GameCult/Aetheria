using System;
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
            CatalogRev = ComputeSha256Hex(ComposedCatalogPath);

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

    private static string ComputeSha256Hex(string filePath)
    {
        byte[] bytes = File.ReadAllBytes(filePath);
        byte[] digest = SHA256.HashData(bytes);
        var sb = new StringBuilder(digest.Length * 2);
        for (int i = 0; i < digest.Length; i++)
            sb.Append(digest[i].ToString("x2"));
        return sb.ToString();
    }
}
