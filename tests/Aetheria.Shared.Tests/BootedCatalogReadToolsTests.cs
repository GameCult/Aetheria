using System;
using System.IO;
using Xunit;

// Every AetherDb read tool answers for the catalog the game boots (campaign aetheria-living-world, follow-up aetherdb-booted-catalog):
// the shipped GameData/Aetheria.cc with the first-party packages in GameData/Mods composed, through the one AetherDb.ComposeBooted.
// The station hulls besides Zenith are packages', so a tool that opened the shipped file alone answered wrong with exit 0.
[Collection("process working directory")]
public sealed class BootedCatalogReadToolsTests : IDisposable
{
    private readonly string _previous = Environment.CurrentDirectory;
    private readonly TempDirectory _broken = new TempDirectory();
    private readonly string _repo = AetherDb.FindRoot();

    public void Dispose()
    {
        Environment.CurrentDirectory = _previous;
        _broken.Dispose();
    }

    // The Seized Refinery's hull, read from its package: a hull the shipped catalog does not hold.
    private string SeizedRefineryHull()
    {
        var (hull, _, _) = ShipAuthoringStore.Load(Path.Combine(_repo, "GameData", "Mods", "aetheria.seized-refinery", "ship.cc"));
        return hull.Name;
    }

    private string Run(params string[] args)
    {
        Environment.CurrentDirectory = _repo;
        // The exit code counts the tool's own findings (loadout's hulls with no loadout), not whether it ran; the answer is the text.
        return ConsoleProbe.WrittenBy(() => Program.Main(args));
    }

    // A game folder with the shipped catalog, one valid mod package, and one broken package that ComposeBooted quarantines.
    private string BrokenRoot(bool corruptRunFile = false)
    {
        Directory.CreateDirectory(Path.Combine(_broken.Path, "GameData", "Mods", "mod.broken"));
        var shipped = Path.Combine(_broken.Path, "GameData", "Aetheria.cc");
        File.Copy(Path.Combine(_repo, "GameData", "Aetheria.cc"), shipped, overwrite: true);
        File.WriteAllBytes(Path.Combine(_broken.Path, "GameData", "Mods", "mod.broken", "ship.cc"), new byte[] { 1, 2, 3 });
        var runPath = Path.Combine(_broken.Path, "GameData", "run.cc");
        if (corruptRunFile)
        {
            File.WriteAllBytes(runPath, new byte[] { 1, 2, 3 });
        }
        else if (!File.Exists(runPath))
        {
            using var seed = AetheriaStores.Open(shipped, runPath: runPath);
            seed.Upsert(new SavedGame());
            seed.FlushAsync().GetAwaiter().GetResult();
        }
        return _broken.Path;
    }

    // Zenith, plus the Pirates' and Zhestokost's package hulls: three station hulls, not the shipped one.
    [Fact]
    public void CensusCountsThePackageStationHulls() => Assert.Matches(@"Hull/Station\s+3\b", Run("census"));

    [Fact]
    public void StationFitChecksThePackageHulls()
    {
        var output = Run("station-fit");
        Assert.Contains("Arsenal Depot:", output);
        Assert.Contains(SeizedRefineryHull() + ":", output);
    }

    [Fact]
    public void LoadoutListsThePackageStationHulls()
    {
        var output = Run("loadout", "2");
        Assert.Contains("Arsenal Depot", output);
        Assert.Contains(SeizedRefineryHull(), output);
    }

    // One broken WIP mod is quarantined with a stderr warning naming it instead of turning into a global CLI outage.
    [Theory]
    [InlineData("census")]
    [InlineData("station-fit")]
    [InlineData("loadout", "2")]
    [InlineData("hardpoint-fit")]
    [InlineData("factions")]
    [InlineData("weapon-ammo")]
    [InlineData("save")]
    [InlineData("economy", "report")]
    [InlineData("economy", "balance")]
    public void AReadToolQuarantinesBrokenModAndWarnsWithoutCrashing(params string[] args)
    {
        Environment.CurrentDirectory = BrokenRoot();
        ConsoleProbe.Capture(() => Program.Main(args), out var output, out var error);
        Assert.Contains("mod.broken", error);
        Assert.False(string.IsNullOrWhiteSpace(output));
    }

    // A read tool's composed scratch (aetherdb-mods-*) is removed when the tool returns or throws. This class runs alone (its collection
    // disables parallelization), so no other test is making one meanwhile.
    [Theory]
    [InlineData("census")]
    [InlineData("station-fit")]
    [InlineData("loadout", "2")]
    [InlineData("hardpoint-fit")]
    [InlineData("factions")]
    [InlineData("weapon-ammo")]
    [InlineData("economy", "report")]
    public void AReadToolLeavesNoScratchBehind(params string[] args)
    {
        var before = Scratches();
        Run(args);
        Assert.Equal(before, Scratches());
    }

    [Fact]
    public void TheSaveViewerLeavesNoScratchBehindWhenItThrows()
    {
        var before = Scratches();
        Environment.CurrentDirectory = BrokenRoot(corruptRunFile: true);
        Assert.ThrowsAny<Exception>(() => ConsoleProbe.Capture(() => Program.Main(new[] { "save" }), out _, out _));
        Assert.Equal(before, Scratches());
    }

    private static string[] Scratches() => Directory.GetDirectories(Path.GetTempPath(), "aetherdb-mods-*");

    [Fact]
    public void ComposeBootedQuarantinesBrokenModAndKeepsValidSiblings()
    {
        var root = BrokenRoot();
        ShipFixture.WritePackage(Path.Combine(root, "GameData", "Mods"), "mod.valid", hullName: "QuarantineSurvivor");
        var scratch = Directory.CreateDirectory(Path.Combine(_broken.Path, "scratch")).FullName;
        var warnings = new System.Collections.Generic.List<string>();

        var composed = AetherDb.ComposeBooted(root, scratch, out var excluded, warnings.Add);

        var entry = Assert.Single(excluded);
        Assert.Equal("mod.broken", entry.Package);
        Assert.Contains(warnings, w => w.Contains("mod.broken", StringComparison.Ordinal));
        using var cache = AetheriaStores.Open(composed);
        Assert.Contains(cache.GetAll<HullData>(), h => h.Name == "QuarantineSurvivor");
    }
}
