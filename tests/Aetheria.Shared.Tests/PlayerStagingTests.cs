using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Xunit;

// A player directory's GameData is exactly the catalog, Narrative/**, Showcase/** and (when the repo has them) Mods/**,
// and Validate gates player builds on native aetherlight plugin provenance.
public sealed class PlayerStagingTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-staging-");
    private string _root => _temp.Path;
    private string Repo => Path.Combine(_root, "repo");
    private string Player => Path.Combine(_root, "player");
    private string Source(string relative) => Path.Combine(Repo, "GameData", relative);
    private string Staged(string relative) => Path.Combine(Player, "GameData", relative);
    private string NativeFile(string relative) => Path.Combine(Repo, "native", "aetherlight", relative.Replace('/', Path.DirectorySeparatorChar));
    private string PluginFile(string name) => Path.Combine(Repo, "Assets", "Plugins", "x86_64", name);

    public PlayerStagingTests()
    {
        Write(Source("Aetheria.cc"), "catalog-bytes");
        Write(Source("Narrative/Main.ink"), "main");
        Write(Source("Narrative/Quests/Deep/First.ink"), "first");
        Write(Source("Showcase/showcase.cc"), "showcase-bytes");
        Write(Source("Stray.json"), "{}");
        Write(Source("run.cc"), "a developer's run");
        Write(Source("player.cc"), "a developer's settings");

        Write(NativeFile("Cargo.toml"), "[package]\nname = \"aetherlight\"\nversion = \"0.1.0\"\n");
        Write(NativeFile("Cargo.lock"), "# lock\n");
        Write(NativeFile("src/lib.rs"), "pub extern \"C\" fn al_abi_version() -> u32 { 1 }\n");
        WriteBytes(PluginFile("aetherlight.dll"), Encoding.ASCII.GetBytes("stub-win64-dll"));
        WriteWin64Stamp();

        Directory.CreateDirectory(Player);
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void StagesTheCatalogAndNarrativeFileForFile()
    {
        PlayerStaging.Stage(Repo, Player);

        Assert.Equal("catalog-bytes", File.ReadAllText(Staged("Aetheria.cc")));
        Assert.Equal("main", File.ReadAllText(Staged("Narrative/Main.ink")));
        Assert.Equal("first", File.ReadAllText(Staged("Narrative/Quests/Deep/First.ink")));
        Assert.Equal("showcase-bytes", File.ReadAllText(Staged("Showcase/showcase.cc")));
    }

    [Fact]
    public void StagesModsWhenTheRepoHasThemAndNoModsFolderWhenItDoesNot()
    {
        PlayerStaging.Stage(Repo, Player);
        Assert.False(Directory.Exists(Staged("Mods")));

        Write(Source("Mods/ship-a/ship.cc"), "ship");
        Write(Source("Mods/ship-a/mesh/hull.glb"), "hull");
        PlayerStaging.Stage(Repo, Player);

        var staged = Directory.GetFileSystemEntries(Path.Combine(Player, "GameData")).Select(Path.GetFileName).OrderBy(name => name).ToArray();
        Assert.Equal(new[] { "Aetheria.cc", "Mods", "Narrative", "Showcase" }, staged);
        Assert.Equal("ship", File.ReadAllText(Staged("Mods/ship-a/ship.cc")));
        Assert.Equal("hull", File.ReadAllText(Staged("Mods/ship-a/mesh/hull.glb")));

        Directory.Delete(Source("Mods/ship-a"), true);
        Write(Source("Mods/ship-b/ship.cc"), "ship-b");
        PlayerStaging.Stage(Repo, Player);

        Assert.False(Directory.Exists(Staged("Mods/ship-a")));
        Assert.Equal("ship-b", File.ReadAllText(Staged("Mods/ship-b/ship.cc")));
    }

    [Fact]
    public void ValidateSucceedsWhenRequiredEntriesExistAndRefusesMissingOnesWithoutTouchingOutput()
    {
        PlayerStaging.Validate(Repo);
        Assert.False(Directory.Exists(Path.Combine(Player, "GameData")));

        File.Delete(Source("Aetheria.cc"));
        var catalogError = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Validate(Repo));
        Assert.Contains("GameData/Aetheria.cc", catalogError.Message);
        Assert.False(Directory.Exists(Path.Combine(Player, "GameData")));

        Write(Source("Aetheria.cc"), "catalog-bytes");
        Directory.Delete(Source("Narrative"), true);
        var narrativeError = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Validate(Repo));
        Assert.Contains("GameData/Narrative", narrativeError.Message);
        Assert.False(Directory.Exists(Path.Combine(Player, "GameData")));

        Write(Source("Narrative/Main.ink"), "main");
        File.Delete(Source("Showcase/showcase.cc"));
        var showcaseError = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Validate(Repo));
        Assert.Contains("GameData/Showcase/showcase.cc", showcaseError.Message);
        Assert.False(Directory.Exists(Path.Combine(Player, "GameData")));
    }

    [Fact]
    public void StagesNothingElseFromGameData()
    {
        PlayerStaging.Stage(Repo, Player);

        var staged = Directory.GetFileSystemEntries(Path.Combine(Player, "GameData")).Select(Path.GetFileName).OrderBy(name => name).ToArray();
        Assert.Equal(new[] { "Aetheria.cc", "Narrative", "Showcase" }, staged);
    }

    [Fact]
    public void ReplacesWhatAnEarlierBuildLeftInGameData()
    {
        Write(Staged("Aetheria.cc"), "stale");
        Write(Staged("run.cc"), "a played run");
        Write(Staged("Mods/gone/ship.cc"), "removed mod");

        PlayerStaging.Stage(Repo, Player);

        Assert.Equal("catalog-bytes", File.ReadAllText(Staged("Aetheria.cc")));
        Assert.False(File.Exists(Staged("run.cc")));
        Assert.False(Directory.Exists(Staged("Mods")));
    }

    [Fact]
    public void RefusesAMissingCatalogNamingItAndLeavesNoGameData()
    {
        File.Delete(Source("Aetheria.cc"));

        var error = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Stage(Repo, Player));

        Assert.Contains("GameData/Aetheria.cc", error.Message);
        Assert.False(Directory.Exists(Path.Combine(Player, "GameData")));
    }

    [Fact]
    public void RefusesMissingNarrative()
    {
        Directory.Delete(Source("Narrative"), true);

        var error = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Stage(Repo, Player));

        Assert.Contains("GameData/Narrative", error.Message);
    }

    [Fact]
    public void RefusesMissingWin64DllWithoutTouchingGameData()
    {
        File.Delete(PluginFile("aetherlight.dll"));

        var error = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Stage(Repo, Player, "win64"));

        Assert.Contains("Assets/Plugins/x86_64/aetherlight.dll", error.Message);
        Assert.False(Directory.Exists(Path.Combine(Player, "GameData")));
    }

    [Fact]
    public void RefusesMissingWin64Stamp()
    {
        File.Delete(NativeFile("staged-win64.stamp"));

        var error = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Validate(Repo, "win64"));

        Assert.Contains("native/aetherlight/staged-win64.stamp", error.Message);
    }

    [Fact]
    public void RefusesStaleSourceHashWhenRustSourceChangesWithoutRestamping()
    {
        Write(NativeFile("src/lib.rs"), "pub extern \"C\" fn al_abi_version() -> u32 { 2 }\n");

        var error = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Validate(Repo, "win64"));

        Assert.Contains("source hash mismatch", error.Message);
        Assert.Contains("native/aetherlight/staged-win64.stamp", error.Message);
    }

    [Fact]
    public void RefusesMutatedBinaryHashWithoutRestamping()
    {
        WriteBytes(PluginFile("aetherlight.dll"), Encoding.ASCII.GetBytes("tampered-win64-dll"));

        var error = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Validate(Repo, "win64"));

        Assert.Contains("Assets/Plugins/x86_64/aetherlight.dll", error.Message);
        Assert.Contains("binary hash mismatch", error.Message);
    }

    [Fact]
    public void RefusesMissingLinux64Plugin()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PlayerStaging.Validate(Repo, "linux64"));

        Assert.Contains("Assets/Plugins/x86_64/libaetherlight.so", error.Message);
    }

    [Fact]
    public void NormalizesCrLfToLfForIdenticalSourceHash()
    {
        string lf = "pub extern \"C\" fn al_abi_version() -> u32 {\n    1\n}\n";
        string crlf = lf.Replace("\n", "\r\n");

        WriteBytes(NativeFile("src/lib.rs"), Encoding.UTF8.GetBytes(lf));
        WriteWin64Stamp();
        PlayerStaging.Validate(Repo, "win64");

        WriteBytes(NativeFile("src/lib.rs"), Encoding.UTF8.GetBytes(crlf));
        PlayerStaging.Validate(Repo, "win64");
    }

    private void WriteWin64Stamp()
    {
        string nativeDir = Path.Combine(Repo, "native", "aetherlight");
        var rels = new List<string> { "Cargo.toml", "Cargo.lock" };
        foreach (var rs in Directory.GetFiles(Path.Combine(nativeDir, "src"), "*.rs", SearchOption.AllDirectories))
        {
            rels.Add(rs.Substring(nativeDir.Length + 1).Replace('\\', '/'));
        }
        rels.Sort(StringComparer.Ordinal);

        string sourceHex;
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            foreach (var rel in rels)
            {
                var raw = File.ReadAllBytes(Path.Combine(nativeDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                var lf = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(raw).Replace("\r\n", "\n"));
                hasher.AppendData(Encoding.UTF8.GetBytes($"{rel}\n{lf.Length.ToString(CultureInfo.InvariantCulture)}\n"));
                hasher.AppendData(lf);
                hasher.AppendData(new byte[] { (byte)'\n' });
            }
            sourceHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        string binaryHex = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(PluginFile("aetherlight.dll")))).ToLowerInvariant();
        WriteBytes(NativeFile("staged-win64.stamp"), Encoding.ASCII.GetBytes($"source={sourceHex}\nbinary={binaryHex}\n"));
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, text);
    }

    private static void WriteBytes(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
    }
}
