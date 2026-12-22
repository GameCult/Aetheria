using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

// Behavioral invariants for Credits.All, Credits.NounProjectLines, Credits.Validate, and the shipped licence files.
public sealed class CreditsTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Assets")) &&
                File.Exists(Path.Combine(dir.FullName, "GameData", "Aetheria.cc")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate Aetheria repo root from " + AppContext.BaseDirectory);
    }

    private static string ReadAttribution(string repoRoot) =>
        File.ReadAllText(Path.Combine(repoRoot, Credits.NounProjectFile.Replace('/', Path.DirectorySeparatorChar)));

    [Fact]
    public void TwemojiIsFirstWithCcBy4AndNonEditedConversionNotice()
    {
        var repoRoot = FindRepoRoot();
        var credits = Credits.All(ReadAttribution(repoRoot));

        Assert.NotEmpty(credits);
        var first = credits[0];
        Assert.Equal("Twemoji", first.Name);
        Assert.Equal("CC BY 4.0", first.Licence);
        Assert.Contains("artwork itself is not edited", first.Notice, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Credits.TwemojiFile, first.LicenceFile);
    }

    [Fact]
    public void FaustAndEveryDeclaredLicenceFileExistWithNonEmptyUniqueFields()
    {
        var repoRoot = FindRepoRoot();
        var credits = Credits.All(ReadAttribution(repoRoot));

        var faust = Assert.Single(credits, c => c.LicenceFile == Credits.FaustFile);
        Assert.Contains("Faust", faust.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GRAME", faust.Notice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LGPL-2.1", faust.Licence, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LLVM", faust.Notice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("STK", faust.Notice, StringComparison.OrdinalIgnoreCase);

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var credit in credits)
        {
            Assert.False(string.IsNullOrWhiteSpace(credit.Name));
            Assert.False(string.IsNullOrWhiteSpace(credit.Licence));
            Assert.False(string.IsNullOrWhiteSpace(credit.Notice));
            Assert.False(string.IsNullOrWhiteSpace(credit.LicenceFile));
            Assert.True(seenFiles.Add(credit.LicenceFile), $"Duplicate LicenceFile: {credit.LicenceFile}");

            var fullPath = Path.Combine(repoRoot, credit.LicenceFile.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing licence file on disk: {credit.LicenceFile}");
            Assert.False(string.IsNullOrWhiteSpace(File.ReadAllText(fullPath)), $"Empty licence file on disk: {credit.LicenceFile}");
        }
    }

    [Fact]
    public void NounProjectLinesParsesAll82AttributionRowsAndRefusesMissingHeading()
    {
        var repoRoot = FindRepoRoot();
        var lines = Credits.NounProjectLines(ReadAttribution(repoRoot)).ToArray();

        Assert.Equal(82, lines.Length);
        Assert.All(lines, line => Assert.False(string.IsNullOrWhiteSpace(line)));

        Assert.Throws<InvalidOperationException>(() => Credits.NounProjectLines(""));
        Assert.Throws<InvalidOperationException>(() => Credits.NounProjectLines("Noun Project\n"));
        Assert.Throws<InvalidOperationException>(() => Credits.NounProjectLines("Wrong Heading\nIcon by Someone"));
    }

    [Fact]
    public void ValidateRefusesEmptyFieldsAndDuplicateLicenceFiles()
    {
        var valid = new Credit
        {
            Name = "Sample",
            Licence = "MIT",
            Notice = "Copyright Example",
            LicenceFile = "Assets/Sample/LICENSE.txt"
        };

        Credits.Validate(new[] { valid });

        Assert.Throws<InvalidOperationException>(() => Credits.Validate(new[]
        {
            new Credit { Name = "", Licence = "MIT", Notice = "Notice", LicenceFile = "a.txt" }
        }));
        Assert.Throws<InvalidOperationException>(() => Credits.Validate(new[]
        {
            new Credit { Name = "A", Licence = " ", Notice = "Notice", LicenceFile = "a.txt" }
        }));
        Assert.Throws<InvalidOperationException>(() => Credits.Validate(new[]
        {
            new Credit { Name = "A", Licence = "MIT", Notice = "", LicenceFile = "a.txt" }
        }));
        Assert.Throws<InvalidOperationException>(() => Credits.Validate(new[]
        {
            new Credit { Name = "A", Licence = "MIT", Notice = "Notice", LicenceFile = "" }
        }));
        Assert.Throws<InvalidOperationException>(() => Credits.Validate(new[]
        {
            valid,
            new Credit { Name = "Other", Licence = "MIT", Notice = "Other", LicenceFile = valid.LicenceFile }
        }));
    }
}
