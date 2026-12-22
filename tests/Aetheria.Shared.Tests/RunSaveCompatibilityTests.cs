using System;
using System.IO;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using Xunit;

// tests/vectors/cultlib-1.0.60/run.cc is a run.cc written by Aetheria on CultLib 1.0.60 (64 zones, factions, one entity).
// A player's save outlives the runtime that wrote it, so the current runtime must open it as compatible drift.
public sealed class RunSaveCompatibilityTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-runcompat-");
    private string _root => _temp.Path;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void ARunWrittenByCultLib1060OpensWithEveryZoneAndFactionResolving()
    {
        var run = Path.Combine(_root, "run.cc");
        File.Copy(Path.Combine(TestCatalog.FindRepoRoot(), "tests", "vectors", "cultlib-1.0.60", "run.cc"), run);
        using var cache = TestCatalog.OpenReadOnly();
        cache.AddBackingStore(new SingleFileMessagePackBackingStore(run), AetheriaStores.RunTypes);
        var saved = cache.GetGlobal<SavedGame>();
        Assert.NotNull(saved);
        Assert.NotEmpty(saved.Zones);
        Assert.NotEmpty(saved.Factions);
        Assert.All(saved.Zones, zone => Assert.NotNull(cache.Get(zone)));
        Assert.All(saved.Factions, faction => Assert.NotNull(cache.Get(faction)));
    }

    [Fact]
    public void ClearAndReplaceSucceedOnARunWrittenByCultLib1060()
    {
        var source = Path.Combine(TestCatalog.FindRepoRoot(), "tests", "vectors", "cultlib-1.0.60", "run.cc");

        var clearPath = Path.Combine(_root, "clear-run.cc");
        File.Copy(source, clearPath);
        using (var cache = TestCatalog.OpenReadOnly())
        {
            cache.AddBackingStore(new SingleFileMessagePackBackingStore(clearPath), AetheriaStores.RunTypes);
            RunSave.Clear(cache);
            Assert.Null(cache.GetGlobal<SavedGame>());
            Assert.Empty(cache.AllStoredDocuments.Where(stored => RunSave.IsRunRecord(stored.Descriptor.DocumentType)));
        }

        var replacePath = Path.Combine(_root, "replace-run.cc");
        File.Copy(source, replacePath);
        using (var cache = TestCatalog.OpenReadOnly())
        {
            cache.AddBackingStore(new SingleFileMessagePackBackingStore(replacePath), AetheriaStores.RunTypes);
            var replacement = RunSave.Replace(cache, () => new ZonePack { Orbits = { cache.Upsert(new OrbitData()) } });
            Assert.NotNull(replacement);
            Assert.Null(cache.GetGlobal<SavedGame>());
            Assert.NotNull(cache.Get(replacement.Orbits[0]));
        }
    }
}
