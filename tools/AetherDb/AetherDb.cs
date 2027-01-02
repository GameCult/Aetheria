using System;
using System.IO;
using System.Linq;
using GameCult.Caching;

// Opens the catalog through AetheriaStores, the game's own store composition: OpenBooted for a read tool (the catalog the game boots),
// OpenShipped for the shipped GameData/Aetheria.cc alone, which attaches read-only unless a command writes it, so a command that only reads cannot write. A station hull with no kind does not lock the
// catalog: it is named to warn (stderr by default) and the commands that repair it stay reachable.
public sealed class AetherDb : IDisposable
{
    public string Root { get; }
    public CultCache Cache { get; }

    // The compose directory withMods made, owned by this instance: the derived catalog is read from it until Dispose.
    private readonly string _composed;

    public void Dispose()
    {
        Cache.Dispose();
        if (_composed != null) try { Directory.Delete(_composed, true); } catch (IOException) { }
    }

    private AetherDb(string root, bool booted, bool withRun, Action<string> warn, bool catalogWritable)
    {
        Root = root;
        var gameData = Path.Combine(root, "GameData");
        var catalog = Path.Combine(gameData, "Aetheria.cc");
        if (booted)
        {
            // Derived and read-only, so a write through it would land in a temp file, never in Aetheria.cc: a write opens the shipped file alone.
            _composed = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "aetherdb-mods-" + Guid.NewGuid().ToString("N"))).FullName;
            try { catalog = ComposeBooted(root, _composed, warn); }
            catch { try { Directory.Delete(_composed, true); } catch (IOException) { } throw; }
        }
        try
        {
            Cache = AetheriaStores.Open(
                catalog,
                runPath: withRun ? Path.Combine(gameData, "run.cc") : null,
                catalogWritable: catalogWritable,
                kindlessStation: warn ?? Console.Error.WriteLine);
        }
        catch { if (_composed != null) try { Directory.Delete(_composed, true); } catch (IOException) { } throw; }
    }

    // The one owner of "the catalog the game boots": packages in GameData/Mods composed (ShipModCatalog.ResolveCatalog)
    // over a scratch copy of GameData/Aetheria.cc, inside the caller's scratch directory, which the caller owns and removes.
    // Returns the path of the composed catalog to open read-only; the shipped file is never written. Broken packages are
    // quarantined (matching ResolveCatalog) and reported as warnings so one WIP mod never disables the CLI or bots.
    public static string ComposeBooted(string root, string scratch, Action<string> warn = null) =>
        ComposeBooted(root, scratch, out _, out _, warn);

    public static string ComposeBooted(string root, string scratch, out ShipModCatalog.Exclusion[] excluded, Action<string> warn = null) =>
        ComposeBooted(root, scratch, out _, out excluded, warn);

    public static string ComposeBooted(
        string root,
        string scratch,
        out string[] included,
        out ShipModCatalog.Exclusion[] excluded,
        Action<string> warn = null)
    {
        var copy = Path.Combine(scratch, "Aetheria.cc");
        File.Copy(Path.Combine(root, "GameData", "Aetheria.cc"), copy);
        new FileInfo(copy).IsReadOnly = false;
        var (composed, includedIds, exclusions) = ShipModCatalog.ResolveCatalogWithIncluded(copy, Path.Combine(scratch, "derived.cc"), Path.Combine(root, "GameData", "Mods"));
        included = includedIds;
        excluded = exclusions;
        if (exclusions.Length > 0)
        {
            var sink = warn ?? Console.Error.WriteLine;
            foreach (var entry in exclusions)
                sink($"warning: excluded mod package '{entry.Package}': {entry.Reason}");
        }
        return composed;
    }

    // Loads authored settings from the catalog singleton (`AetheriaSettingsData.Load`), falling back explicitly to
    // Assets/Resources/Settings.asset only when the catalog holds no aetheria.settings record. Standalone installs with
    // only GameData/ never touch Assets/.
    public static AetheriaSettingsData LoadSettings(CultCache cache, string root, out bool usedAssetFallback)
    {
        if (cache == null) throw new ArgumentNullException(nameof(cache));
        var fromStore = cache.Get<AetheriaSettingsData>(AetheriaSettingsData.SingletonKey);
        if (fromStore != null)
        {
            usedAssetFallback = false;
            return fromStore;
        }

        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException(
                $"Catalog has no {AetheriaSettingsData.SingletonKey.Value} record (AetheriaSettingsData) and no root path was provided for Settings.asset fallback.");

        var settingsAssetPath = Path.Combine(root, "Assets", "Resources", "Settings.asset");
        if (!File.Exists(settingsAssetPath))
            throw new InvalidOperationException(
                $"Catalog has no {AetheriaSettingsData.SingletonKey.Value} record (AetheriaSettingsData) and fallback settings asset is missing at '{settingsAssetPath}'.");

        usedAssetFallback = true;
        var fallback = SettingsImportCommand.ReadFromAuthoredAsset(root, out var unplaced);
        if (unplaced.Length > 0)
            throw new InvalidDataException($"Fallback Settings.asset at '{settingsAssetPath}' contains unplaced or invalid fields: {string.Join(", ", unplaced)}");
        return fallback;
    }

    public static AetheriaSettingsData LoadSettings(CultCache cache, string root) =>
        LoadSettings(cache, root, out _);

    // The shipped GameData/Aetheria.cc alone, which is what an apply path (and its dry run) reads and writes. With no root given, walks up
    // from the working directory to the game folder: the first folder whose GameData holds Aetheria.cc.
    public static AetherDb OpenShipped(bool catalogWritable = false, bool withRun = false, string root = null, Action<string> warn = null) =>
        new AetherDb(root ?? FindRoot(), false, withRun, warn, catalogWritable);

    // The catalog the game boots (see ComposeBooted), read-only: every read tool opens this.
    public static AetherDb OpenBooted(bool withRun = false, string root = null, Action<string> warn = null) =>
        new AetherDb(root ?? FindRoot(), true, withRun, warn, false);

    public static bool TryFindRoot(out string root, string startDirectory = null)
    {
        var start = string.IsNullOrWhiteSpace(startDirectory) ? Environment.CurrentDirectory : Path.GetFullPath(startDirectory);
        for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GameData", "Aetheria.cc")))
            {
                root = dir.FullName;
                return true;
            }
        }
        root = null;
        return false;
    }

    public static string FindRoot()
    {
        if (TryFindRoot(out var root)) return root;
        throw new DirectoryNotFoundException("Run from a folder whose GameData holds Aetheria.cc.");
    }
}
