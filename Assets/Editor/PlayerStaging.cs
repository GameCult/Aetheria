using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

// What a player directory holds beside the executable's data: GameData/Aetheria.cc, GameData/Narrative/**,
// GameData/Showcase/** and, when the repo has one, GameData/Mods/**. Nothing else under GameData ships
// (run.cc and player.cc are the player's own). Also gates player builds/tests on native aetherlight plugin provenance.
// Unity-free so the headless suite can prove the rules; AetheriaBuild is the only caller.
internal static class PlayerStaging
{
    public const string Catalog = "Aetheria.cc";
    public const string Narrative = "Narrative";
    public const string Showcase = "Showcase";
    public const string ShowcaseFile = "showcase.cc";
    public const string Mods = "Mods";

    // Verifies that the required shipped GameData entries and staged native aetherlight plugin/stamp exist
    // and match native/aetherlight sources in <repoRoot> before any build or staging work.
    // Throws InvalidOperationException naming the missing or mismatched entry.
    public static void Validate(string repoRoot, string target = "win64")
    {
        var source = Path.Combine(repoRoot, "GameData");
        var catalog = Path.Combine(source, Catalog);
        var narrative = Path.Combine(source, Narrative);
        var showcase = Path.Combine(source, Showcase, ShowcaseFile);

        if (!File.Exists(catalog)) throw new InvalidOperationException($"GameData/{Catalog} is missing; a player never ships without its catalog.");
        if (!Directory.Exists(narrative)) throw new InvalidOperationException($"GameData/{Narrative} is missing.");
        if (!File.Exists(showcase)) throw new InvalidOperationException($"GameData/{Showcase}/{ShowcaseFile} is missing; a player never ships without its showcase.");

        ValidateAetherlightPlugin(repoRoot, target);
    }

    // Replaces <playerDir>/GameData with a copy of the shipped entries of <repoRoot>/GameData.
    // Throws InvalidOperationException naming the entry when GameData or native plugin provenance fails.
    public static void Stage(string repoRoot, string playerDir, string target = "win64")
    {
        Validate(repoRoot, target);

        var source = Path.Combine(repoRoot, "GameData");
        var destination = Path.Combine(playerDir, "GameData");
        var catalog = Path.Combine(source, Catalog);
        var narrative = Path.Combine(source, Narrative);
        var showcase = Path.Combine(source, Showcase);
        var mods = Path.Combine(source, Mods);

        if (Directory.Exists(destination)) Directory.Delete(destination, true);
        Directory.CreateDirectory(destination);
        File.Copy(catalog, Path.Combine(destination, Catalog));
        CopyTree(narrative, Path.Combine(destination, Narrative));
        CopyTree(showcase, Path.Combine(destination, Showcase));
        if (Directory.Exists(mods)) CopyTree(mods, Path.Combine(destination, Mods));
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var directory in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, directory.Substring(from.Length + 1)));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, file.Substring(from.Length + 1)));
    }

    private static void ValidateAetherlightPlugin(string repoRoot, string target)
    {
        string pluginFile;
        string stampFile;
        string rebuildHint;
        switch (target)
        {
            case "win64":
                pluginFile = "aetherlight.dll";
                stampFile = "staged-win64.stamp";
                rebuildHint = "Run native/aetherlight/build.ps1 to rebuild and restage.";
                break;
            case "linux64":
                pluginFile = "libaetherlight.so";
                stampFile = "staged-linux64.stamp";
                rebuildHint = "Run the Yggdrasil Linux build to produce and stage the Linux plugin and stamp.";
                break;
            default:
                throw new InvalidOperationException($"Unsupported staging target '{target}'; expected win64 or linux64.");
        }

        var pluginRelPath = $"Assets/Plugins/x86_64/{pluginFile}";
        var pluginPath = Path.Combine(repoRoot, "Assets", "Plugins", "x86_64", pluginFile);
        if (!File.Exists(pluginPath))
            throw new InvalidOperationException($"{pluginRelPath} is missing for target '{target}'. {rebuildHint}");

        var nativeDir = Path.Combine(repoRoot, "native", "aetherlight");
        var stampRelPath = $"native/aetherlight/{stampFile}";
        var stampPath = Path.Combine(nativeDir, stampFile);
        if (!File.Exists(stampPath))
            throw new InvalidOperationException($"{stampRelPath} is missing for target '{target}'. {rebuildHint}");

        var cargoTomlPath = Path.Combine(nativeDir, "Cargo.toml");
        if (!File.Exists(cargoTomlPath))
            throw new InvalidOperationException($"native/aetherlight/Cargo.toml is missing; cannot verify {stampRelPath}.");

        var cargoLockPath = Path.Combine(nativeDir, "Cargo.lock");
        if (!File.Exists(cargoLockPath))
            throw new InvalidOperationException($"native/aetherlight/Cargo.lock is missing; cannot verify {stampRelPath}.");

        var srcDir = Path.Combine(nativeDir, "src");
        if (!Directory.Exists(srcDir))
            throw new InvalidOperationException($"native/aetherlight/src is missing; cannot verify {stampRelPath}.");

        var (expectedSource, expectedBinary) = ParseStamp(stampPath, stampRelPath, rebuildHint);
        var actualSource = ComputeSourceSha256(nativeDir, srcDir, stampRelPath);
        if (!string.Equals(expectedSource, actualSource, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{stampRelPath} source hash mismatch for native/aetherlight (expected {expectedSource}, actual {actualSource}). {rebuildHint}");
        }

        var actualBinary = ComputeFileSha256(pluginPath);
        if (!string.Equals(expectedBinary, actualBinary, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{pluginRelPath} binary hash mismatch against {stampRelPath} (expected {expectedBinary}, actual {actualBinary}). {rebuildHint}");
        }
    }

    private static (string Source, string Binary) ParseStamp(string stampPath, string stampRelPath, string rebuildHint)
    {
        string source = null;
        string binary = null;
        foreach (var line in File.ReadAllLines(stampPath))
        {
            if (string.IsNullOrEmpty(line))
                throw new InvalidOperationException($"{stampRelPath} contains an invalid blank line. {rebuildHint}");

            var eq = line.IndexOf('=');
            if (eq <= 0)
                throw new InvalidOperationException($"{stampRelPath} contains malformed line '{line}'. {rebuildHint}");

            var key = line.Substring(0, eq);
            var value = line.Substring(eq + 1);
            if (!IsLowerHexSha256(value))
                throw new InvalidOperationException($"{stampRelPath} has invalid SHA-256 value for '{key}'. {rebuildHint}");

            if (key == "source")
            {
                if (source != null)
                    throw new InvalidOperationException($"{stampRelPath} contains duplicate key 'source'. {rebuildHint}");
                source = value;
            }
            else if (key == "binary")
            {
                if (binary != null)
                    throw new InvalidOperationException($"{stampRelPath} contains duplicate key 'binary'. {rebuildHint}");
                binary = value;
            }
            else
            {
                throw new InvalidOperationException($"{stampRelPath} contains unknown key '{key}'. {rebuildHint}");
            }
        }

        if (source == null || binary == null)
            throw new InvalidOperationException($"{stampRelPath} must define both source= and binary=. {rebuildHint}");

        return (source, binary);
    }

    private static bool IsLowerHexSha256(string value)
    {
        if (value == null || value.Length != 64) return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!ok) return false;
        }
        return true;
    }

    private static string ComputeSourceSha256(string nativeDir, string srcDir, string stampRelPath)
    {
        var relPaths = new List<string> { "Cargo.toml", "Cargo.lock" };
        var rsFiles = Directory.GetFiles(srcDir, "*.rs", SearchOption.AllDirectories);
        if (rsFiles.Length == 0)
            throw new InvalidOperationException($"native/aetherlight/src contains no .rs files; cannot verify {stampRelPath}.");

        var prefixLen = nativeDir.TrimEnd('\\', '/').Length + 1;
        foreach (var file in rsFiles)
        {
            relPaths.Add(file.Substring(prefixLen).Replace('\\', '/'));
        }
        relPaths.Sort(StringComparer.Ordinal);

        using (var sha = SHA256.Create())
        {
            var lf = new byte[] { (byte)'\n' };
            foreach (var rel in relPaths)
            {
                var full = Path.Combine(nativeDir, rel.Replace('/', Path.DirectorySeparatorChar));
                var normalized = NormalizeLf(File.ReadAllBytes(full));
                var header = Encoding.UTF8.GetBytes($"{rel}\n{normalized.Length.ToString(CultureInfo.InvariantCulture)}\n");
                sha.TransformBlock(header, 0, header.Length, null, 0);
                if (normalized.Length > 0)
                    sha.TransformBlock(normalized, 0, normalized.Length, null, 0);
                sha.TransformBlock(lf, 0, lf.Length, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return ToLowerHex(sha.Hash);
        }
    }

    private static byte[] NormalizeLf(byte[] bytes)
    {
        using (var ms = new MemoryStream(bytes.Length))
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')
                    continue;
                ms.WriteByte(bytes[i]);
            }
            return ms.ToArray();
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(path))
        {
            return ToLowerHex(sha.ComputeHash(stream));
        }
    }

    private static string ToLowerHex(byte[] bytes)
    {
        var chars = new char[bytes.Length * 2];
        const string Hex = "0123456789abcdef";
        for (int i = 0; i < bytes.Length; i++)
        {
            chars[i * 2] = Hex[bytes[i] >> 4];
            chars[(i * 2) + 1] = Hex[bytes[i] & 0xF];
        }
        return new string(chars);
    }
}
