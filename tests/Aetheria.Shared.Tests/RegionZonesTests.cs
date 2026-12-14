/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameCult.Caching;
using Xunit;

// The region's zones (aetheria-living-world, cut region-zones-live; ruling demo-chain-spans-the-region): every zone of
// a run exists as a live Zone from the start of the run and on Continue, and RunStart.Materialize owns that.
public sealed class RegionZonesTests : RegionFixture
{
    [Fact]
    public void EveryZoneIsLive()
    {
        foreach (var seed in RegionSeeds)
        {
            var (galaxy, arena, _) = RegionRun(seed);
            Assert.True(galaxy.Zones.Length > 1, $"seed {seed}: one zone");
            for (var i = 0; i < galaxy.Zones.Length; i++)
            {
                Assert.True(galaxy.Zones[i].Contents != null, $"seed {seed}: zone {i} has no Contents");
                Assert.True(galaxy.Zones[i].PackedContents == null, $"seed {seed}: zone {i} still holds its construction pack");
            }
            Assert.Same(arena, galaxy.Entrance.Contents);
            Assert.Contains(galaxy.Zones, zone => zone != galaxy.Entrance && zone.Contents.Entities.Count > 0);
        }
    }

    // A zone draws its items from the run seed and its index, not from what was generated before it.
    [Fact]
    public void GenerationOrderMovesNoZone()
    {
        var (all, _, _) = RegionRun(1);
        var picks = new[] { 1, all.Zones.Length / 2, all.Zones.Length - 1 };
        foreach (var pick in picks)
        {
            var (alone, _, _) = RegionRun(1, materialize: false);
            Assert.NotSame(all.Zones[pick], alone.Zones[pick]);
            // every other zone is already generated (empty), so only `pick` draws; it draws after nothing
            for (var i = 0; i < alone.Zones.Length; i++)
                if (i != pick && alone.Zones[i].PackedContents == null) alone.Zones[i].PackedContents = new ZonePack();
            RunStart.Materialize(_items, _zoneSettings, _planetSettings, alone);
            var expected = Drawn(all.Zones[pick]);
            Assert.NotEmpty(expected);
            Assert.Equal(expected, Drawn(alone.Zones[pick]));
        }
    }

    [Fact]
    public void MaterializeIsIdempotent()
    {
        var (galaxy, _, _) = RegionRun(1);
        var contents = galaxy.Zones.Select(zone => zone.Contents).ToArray();
        _items.Random = new CultMath.Random(12345u); // a canary: any reseed in Materialize replaces it
        RunStart.Materialize(_items, _zoneSettings, _planetSettings, galaxy);
        for (var i = 0; i < galaxy.Zones.Length; i++)
        {
            Assert.Same(contents[i], galaxy.Zones[i].Contents);
        }
        Assert.Equal(new CultMath.Random(12345u).NextUInt(), _items.Random.NextUInt()); // nothing reseeded, so nothing generated
    }

    // A run restored from its save builds every zone from what the save holds; a zone the save never generated draws what
    // a fresh run gives it.
    [Fact]
    public void ContinueBuildsEveryZone()
    {
        var (galaxy, arena, staged) = RegionRun(1);
        var (game, zones) = RunSave.Capture(_cache, galaxy, arena, staged.Player, new SavedActionBarBinding[0], 0);
        RunSave.Commit(_cache, game, zones, _items.Lots);
        var restored = new Galaxy(_cache, _cache.GetGlobal<SavedGame>(), _ => { });
        Assert.True(restored.Zones.All(zone => zone.Contents == null));
        RunStart.Materialize(_items, _zoneSettings, _planetSettings, restored);
        Assert.Equal(galaxy.Zones.Length, restored.Zones.Length);
        for (var i = 0; i < galaxy.Zones.Length; i++)
        {
            Assert.NotNull(restored.Zones[i].Contents);
            Assert.Equal(galaxy.Zones[i].Contents.Entities.Count(entity => entity is OrbitalEntity),
                restored.Zones[i].Contents.Entities.Count(entity => entity is OrbitalEntity));
        }
    }

    [Fact]
    public void ASavedRunWithoutAZonePackGeneratesWhatAFreshRunGives()
    {
        var (fresh, _, _) = RegionRun(1);
        var (saved, arena, staged) = RegionRun(1, materialize: false); // a save from before the region was live
        LiveRegion.Fill(_items, saved);
        var (game, zones) = RunSave.Capture(_cache, saved, arena, staged.Player, new SavedActionBarBinding[0], 0);
        for (var i = 0; i < zones.Length; i++) if (saved.Zones[i] != saved.Entrance) zones[i].Contents = null; // as that save held them
        RunSave.Commit(_cache, game, zones, _items.Lots);
        var restored = new Galaxy(_cache, _cache.GetGlobal<SavedGame>(), _ => { });
        var absent = restored.Zones.Select((zone, i) => (zone, i)).Where(x => x.zone.PackedContents == null).Select(x => x.i).ToArray();
        Assert.NotEmpty(absent);
        RunStart.Materialize(_items, _zoneSettings, _planetSettings, restored);
        foreach (var i in absent)
        {
            Assert.NotNull(restored.Zones[i].Contents);
            Assert.Equal(Drawn(fresh.Zones[i]), Drawn(restored.Zones[i]));
        }
    }

    [Fact]
    public void ABegunStartMaterializesTheRegion()
    {
        var (galaxy, staged, failures) = Begun(new DemoTerminus(), 1);
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.NotNull(staged);
        Assert.True(galaxy.Zones.All(zone => zone.Contents != null));
    }

    [Fact]
    public void AFailedStartMaterializesNothing()
    {
        var scenario = new Scripted(true, _ => { }, generate: stage => new DemoTerminus().Generate(stage));
        var (galaxy, staged, failures) = Begun(scenario, 1);
        Assert.Null(staged);
        Assert.NotEmpty(failures);
        // indices and bools: xunit formats a failing zone into its message and a zone drags the galaxy with it
        for (var i = 0; i < galaxy.Zones.Length; i++)
            if (galaxy.Zones[i] != galaxy.Entrance)
                Assert.True(galaxy.Zones[i].Contents == null && galaxy.Zones[i].PackedContents == null, $"a refused start generated zone {i}");
    }

    // Every zone has contents, so contents are no sign of a visit: the player has visited what the run recorded.
    [Fact]
    public void OnlyAZoneThePlayerEnteredIsVisited()
    {
        var (galaxy, staged, _) = Begun(new DemoTerminus(), 1);
        Assert.Equal(new[] { galaxy.Entrance }, galaxy.VisitedZones);
        var neighbour = galaxy.Entrance.AdjacentZones[0];
        RegionClock.Enter(galaxy, galaxy.Entrance.Contents, neighbour);
        var (game, zones) = RunSave.Capture(_cache, galaxy, galaxy.Entrance.Contents, staged.Player, new SavedActionBarBinding[0], 0);
        RunSave.Commit(_cache, game, zones, _items.Lots);
        var restored = new Galaxy(_cache, _cache.GetGlobal<SavedGame>(), _ => { });
        Assert.Equal(new[] { Array.IndexOf(galaxy.Zones, galaxy.Entrance), Array.IndexOf(galaxy.Zones, neighbour) }.OrderBy(i => i),
            restored.VisitedZones.Select(zone => Array.IndexOf(restored.Zones, zone)).OrderBy(i => i));
        Assert.True(restored.Zones.Length > 2);
    }

    // A save from before visits were recorded generated a zone only when entered: its packs are its visits.
    [Fact]
    public void ASaveWithoutVisitsReadsItsPacksAsVisits()
    {
        var (galaxy, arena, staged) = RegionRun(1, materialize: false);
        LiveRegion.Fill(_items, galaxy);
        var (game, zones) = RunSave.Capture(_cache, galaxy, arena, staged.Player, new SavedActionBarBinding[0], 0);
        for (var i = 0; i < zones.Length; i++) if (galaxy.Zones[i] != galaxy.Entrance) zones[i].Contents = null; // as that save held them
        game.VisitedZones = null;
        RunSave.Commit(_cache, game, zones, _items.Lots);
        var restored = new Galaxy(_cache, _cache.GetGlobal<SavedGame>(), _ => { });
        Assert.Equal(new[] { Array.IndexOf(restored.Zones, restored.Entrance) },
            restored.VisitedZones.Select(zone => Array.IndexOf(restored.Zones, zone)));
    }

    // The loading screen hears every step: each zone as Materialize reaches it, and "Done!" once, after the last zone.
    [Fact]
    public void MaterializeReportsEachZoneAndDoneComesLast()
    {
        var heard = new List<string>();
        var scenario = new DemoTerminus();
        var galaxy = RunStart.Generate(scenario, Inputs(() => 1, heard.Add));
        Assert.DoesNotContain("Done!", heard);
        var failures = new List<string>();
        var staged = RunStart.Begin(_items, _zoneSettings, _planetSettings, galaxy, scenario, _startingHull, failures,
            () => RegionClock.Enter(galaxy, null, galaxy.Entrance));
        Assert.NotNull(staged);
        var count = galaxy.Zones.Length;
        var zones = heard.Where(line => line.StartsWith("Materializing zones: ")).ToList();
        Assert.Equal(Enumerable.Range(1, count).Select(k => $"Materializing zones: {k} of {count}"), zones);
        Assert.Equal(1, heard.Count(line => line == "Done!"));
        Assert.Equal("Done!", heard[heard.Count - 1]);
        Assert.True(heard.IndexOf(zones[0]) > heard.Count(line => line != "Done!" && !line.StartsWith("Materializing")) - 1, "generation reports precede materialization");
    }

    [Fact]
    public void AFailedStartReportsNeitherZonesNorDone()
    {
        var heard = new List<string>();
        var scenario = new Scripted(true, _ => { }, generate: stage => new DemoTerminus().Generate(stage));
        var galaxy = RunStart.Generate(scenario, Inputs(() => 1, heard.Add));
        Assert.Null(RunStart.Begin(_items, _zoneSettings, _planetSettings, galaxy, scenario, _startingHull, new List<string>(), () => { }));
        Assert.DoesNotContain(heard, line => line.StartsWith("Materializing") || line == "Done!");
    }

    [Fact]
    public void PrepareRunAndCompleteRunLegsMatchBeginDeterminismAndProgress()
    {
        var scenario = new DemoTerminus();
        var beginHeard = new List<string>();
        var beginGalaxy = RunStart.Generate(scenario, Inputs(() => 1, beginHeard.Add));
        var beginFailures = new List<string>();
        var beginStaged = RunStart.Begin(_items, _zoneSettings, _planetSettings, beginGalaxy, scenario, _startingHull, beginFailures,
            () => RegionClock.Enter(beginGalaxy, null, beginGalaxy.Entrance));
        Assert.NotNull(beginStaged);
        Assert.Empty(beginFailures);

        var prepHeard = new List<string>();
        var prepGalaxy = RunStart.Generate(scenario, Inputs(() => 1, prepHeard.Add));
        var prepFailures = new List<string>();
        var prepStaged = RunStart.PrepareRun(_items, _zoneSettings, _planetSettings, prepGalaxy, scenario, _startingHull, prepFailures);
        Assert.NotNull(prepStaged);
        Assert.Empty(prepFailures);
        Assert.DoesNotContain("Done!", prepHeard);
        RunStart.CompleteRunLegs(_items, prepGalaxy);

        Assert.Equal(beginHeard, prepHeard);
        Assert.Equal(beginStaged.Credits, prepStaged.Credits);
        Assert.Equal(beginGalaxy.Zones.Length, prepGalaxy.Zones.Length);
        for (var i = 0; i < beginGalaxy.Zones.Length; i++)
        {
            Assert.NotNull(prepGalaxy.Zones[i].Contents);
            Assert.Null(prepGalaxy.Zones[i].PackedContents);
            Assert.Equal(Drawn(beginGalaxy.Zones[i]), Drawn(prepGalaxy.Zones[i]));
        }
    }

    [Fact]
    public void PrepareRunAbortsBeforeMaterializeWhenStagingFails()
    {
        var heard = new List<string>();
        var scenario = new Scripted(true, _ => { }, generate: stage => new DemoTerminus().Generate(stage));
        var galaxy = RunStart.Generate(scenario, Inputs(() => 1, heard.Add));
        var failures = new List<string>();
        var staged = RunStart.PrepareRun(_items, _zoneSettings, _planetSettings, galaxy, scenario, _startingHull, failures);

        Assert.Null(staged);
        Assert.NotEmpty(failures);
        Assert.DoesNotContain(heard, line => line.StartsWith("Materializing") || line == "Done!");
        for (var i = 0; i < galaxy.Zones.Length; i++)
            if (galaxy.Zones[i] != galaxy.Entrance)
                Assert.True(galaxy.Zones[i].Contents == null && galaxy.Zones[i].PackedContents == null, $"aborted PrepareRun generated zone {i}");
    }

    private static (int Orbits, int Bodies, int Hauls, int SavedZones, int SavedGames, int Ledgers) RunRecordCounts(CultCache cache) =>
        (
            cache.GetAll<OrbitData>().Count(),
            cache.GetAll<BodyData>().Count(),
            cache.GetAll<HaulOrderData>().Count(),
            cache.GetAll<SavedZone>().Count(),
            cache.GetAll<SavedGame>().Count(),
            cache.GetAll<ProvenanceLedger>().Count()
        );

    private (Galaxy Galaxy, RunStart.Staged Staged, RunSave.Simulation Simulation) LaunchViaRunSave(
        Scenario scenario, uint seed, Action beforeComplete = null)
    {
        Galaxy generated = null;
        RunSave.Simulation begunSimulation = null;
        var failures = new List<string>();
        var stage = Inputs(() => seed);
        Func<RunStart.Staged> prepare = () =>
        {
            generated = RunStart.Generate(scenario, stage);
            var staged = RunStart.PrepareRun(_items, _zoneSettings, _planetSettings, generated, scenario, _startingHull, failures);
            if (staged == null) return null;
            beforeComplete?.Invoke();
            RunStart.CompleteRunLegs(_items, generated);
            return staged;
        };
        var committed = RunStart.Launch(() =>
        {
            if (scenario.Saved) return RunSave.Replace(_cache, prepare);
            var (started, begun) = RunSave.Beside(_cache, prepare);
            begunSimulation = begun;
            return started;
        }, failures);
        return (generated, committed, begunSimulation);
    }

    private CultCache ReopenRunStore() =>
        AetheriaStores.Open(Path.Combine(_root, "Aetheria.cc"), Path.Combine(_root, "run.cc"), Path.Combine(_root, "player.cc"));

    // Probe 3a: DemoTerminus PrepareRun + CompleteRunLegs inside RunSave.Replace keeps all OrbitData/BodyData/demo-terminus-ore,
    // survives save + reopen + RunStart.Materialize with zero NRE, and preserves demo-terminus-ore when replacing an older DemoTerminus.
    [Fact]
    public void Probe3a_PrepareRunInsideReplacePreservesRecordsAndReopensCleanly()
    {
        var demoOreKey = HaulOrderData.KeyOf("demo-terminus-ore");

        var (galaxy, staged, sim) = LaunchViaRunSave(new DemoTerminus(), 1);
        Assert.Null(sim);
        Assert.NotNull(staged);
        var counts = RunRecordCounts(_cache);
        Assert.True(counts.Orbits > 0, "expected OrbitData after Replace");
        Assert.True(counts.Bodies > 0, "expected BodyData after Replace");
        Assert.True(counts.Hauls > 0, "expected HaulOrderData after Replace");
        Assert.NotNull(_cache.Get<HaulOrderData>(demoOreKey));

        var (game, zones) = RunSave.Capture(_cache, galaxy, galaxy.Entrance.Contents, staged.Player, new SavedActionBarBinding[0], staged.Credits);
        RunSave.Commit(_cache, game, zones, _items.Lots);

        using (var reopened = ReopenRunStore())
        {
            var saved = reopened.GetGlobal<SavedGame>();
            Assert.NotNull(saved);
            var reopenedCounts = RunRecordCounts(reopened);
            Assert.Equal(counts.Orbits, reopenedCounts.Orbits);
            Assert.Equal(counts.Bodies, reopenedCounts.Bodies);
            Assert.Equal(counts.Hauls, reopenedCounts.Hauls);
            Assert.NotNull(reopened.Get<HaulOrderData>(demoOreKey));

            RunSave.RequireDesigns(reopened, saved);
            var restored = new Galaxy(reopened, saved, _ => { });
            var continueItems = new ItemManager(RunStart.ItemSeed(restored, RunStart.ContinueStep), reopened, RunSave.Lots(reopened),
                TestCatalog.PinnedFlight(Authored.Read<GameplaySettings>("GameplaySettings")), _ => { });
            RunStart.Materialize(continueItems, _zoneSettings, _planetSettings, restored);
            Assert.True(restored.Zones.All(z => z.Contents != null));
        }

        // Replacing an existing saved DemoTerminus with a fresh DemoTerminus must keep the new demo-terminus-ore.
        var (galaxy2, staged2, sim2) = LaunchViaRunSave(new DemoTerminus(), 2);
        Assert.Null(sim2);
        Assert.NotNull(staged2);
        Assert.NotNull(_cache.Get<HaulOrderData>(demoOreKey));
        var (game2, zones2) = RunSave.Capture(_cache, galaxy2, galaxy2.Entrance.Contents, staged2.Player, new SavedActionBarBinding[0], staged2.Credits);
        RunSave.Commit(_cache, game2, zones2, _items.Lots);
        string playerHullName;
        CultRecordKey playerHullKey;
        using (var reopened2 = ReopenRunStore())
        {
            var saved2 = reopened2.GetGlobal<SavedGame>();
            Assert.NotNull(saved2);
            Assert.NotNull(reopened2.Get<HaulOrderData>(demoOreKey));
            RunSave.RequireDesigns(reopened2, saved2);
            var playerPack = reopened2.Get(saved2.Zones[saved2.CurrentZone]).Contents.Entities[saved2.CurrentZoneEntity];
            playerHullKey = playerPack.Hull.Data.Key;
            playerHullName = ((HullData) reopened2.Get<ItemData>(playerHullKey)).Name;
            var restored2 = new Galaxy(reopened2, saved2, _ => { });
            var continueItems2 = new ItemManager(RunStart.ItemSeed(restored2, RunStart.ContinueStep), reopened2, RunSave.Lots(reopened2),
                TestCatalog.PinnedFlight(Authored.Read<GameplaySettings>("GameplaySettings")), _ => { });
            RunStart.Materialize(continueItems2, _zoneSettings, _planetSettings, restored2);
            Assert.True(restored2.Zones.All(z => z.Contents != null));
        }

        // Shrinking a hull layout in the catalog under a real saved DemoTerminus must still be rejected by RequireDesigns.
        using (var writableCatalog = AetheriaStores.Open(Path.Combine(_root, "Aetheria.cc"), catalogWritable: true))
        {
            var hull = (HullData) writableCatalog.Get<ItemData>(playerHullKey);
            hull.Shape = new Shape(1, 1);
            hull.Hardpoints = new List<HardpointData>();
            writableCatalog.UpsertAsync(typeof(HullData), hull, playerHullKey).GetAwaiter().GetResult();
            writableCatalog.FlushAsync().Wait();
        }
        using (var shrunk = ReopenRunStore())
        {
            var refusal = Assert.Throws<InvalidOperationException>(() => RunSave.RequireDesigns(shrunk, shrunk.GetGlobal<SavedGame>()));
            Assert.Contains($"changed hulls: {playerHullName}", refusal.Message);
        }
    }

    // Probe 3b: InfiniteFunLand PrepareRun inside RunSave.Beside over a saved DemoTerminus returns to exact baseline on Discard (0 leaks).
    [Fact]
    public void Probe3b_SimulationPrepareRunInsideBesideDiscardsWithZeroLeak()
    {
        var (galaxy, staged, _) = LaunchViaRunSave(new DemoTerminus(), 1);
        Assert.NotNull(staged);
        var (game, zones) = RunSave.Capture(_cache, galaxy, galaxy.Entrance.Contents, staged.Player, new SavedActionBarBinding[0], staged.Credits);
        RunSave.Commit(_cache, game, zones, _items.Lots);
        var baseline = RunRecordCounts(_cache);

        var (_, simStaged, simulation) = LaunchViaRunSave(new InfiniteFunLand(), 2);
        Assert.NotNull(simStaged);
        Assert.NotNull(simulation);
        var duringSim = RunRecordCounts(_cache);
        Assert.True(duringSim.Orbits > baseline.Orbits, "simulation should add OrbitData while live");
        Assert.True(duringSim.Bodies > baseline.Bodies, "simulation should add BodyData while live");

        simulation.Discard(_cache);
        Assert.Equal(baseline, RunRecordCounts(_cache));
        using (var reopened = ReopenRunStore())
        {
            Assert.Equal(baseline, RunRecordCounts(reopened));
            Assert.NotNull(reopened.Get<HaulOrderData>(HaulOrderData.KeyOf("demo-terminus-ore")));
        }
    }

    // Probe 3c: LeaveSimulation discards the active IFL simulation BEFORE PrepareRun runs inside RunSave.Replace, leaving DemoTerminus intact.
    [Fact]
    public void Probe3c_LeaveSimulationDiscardsBeforePrepareRunAndKeepsTerminusRecords()
    {
        var demoOreKey = HaulOrderData.KeyOf("demo-terminus-ore");
        var (_, simStaged, simulation) = LaunchViaRunSave(new InfiniteFunLand(), 2);
        Assert.NotNull(simStaged);
        Assert.NotNull(simulation);

        // LeaveSimulation order: DiscardLiveSimulation() BEFORE PrepareRun + RunSave.Replace.
        simulation.Discard(_cache);
        Assert.Equal((0, 0, 0, 0, 0, 0), RunRecordCounts(_cache));

        var (galaxy, staged, nextSim) = LaunchViaRunSave(new DemoTerminus(), 1);
        Assert.Null(nextSim);
        Assert.NotNull(staged);
        var counts = RunRecordCounts(_cache);
        Assert.True(counts.Orbits > 0);
        Assert.True(counts.Bodies > 0);
        Assert.True(counts.Hauls > 0);
        Assert.NotNull(_cache.Get<HaulOrderData>(demoOreKey));

        var (game, zones) = RunSave.Capture(_cache, galaxy, galaxy.Entrance.Contents, staged.Player, new SavedActionBarBinding[0], staged.Credits);
        RunSave.Commit(_cache, game, zones, _items.Lots);
        using (var reopened = ReopenRunStore())
        {
            Assert.Equal(counts.Orbits, RunRecordCounts(reopened).Orbits);
            Assert.Equal(counts.Bodies, RunRecordCounts(reopened).Bodies);
            Assert.NotNull(reopened.Get<HaulOrderData>(demoOreKey));
        }
    }

    // Probe 3d: Abort/exception after PrepareRun (before commit) inside RunSave.Replace leaks zero OrbitData/BodyData/HaulOrderData to cache or run.cc.
    [Fact]
    public void Probe3d_AbortedLaunchInsideRunSaveLeaksZeroRecords()
    {
        var demoOreKey = HaulOrderData.KeyOf("demo-terminus-ore");

        // Abort against an empty run store.
        var (_, aborted, _) = LaunchViaRunSave(new DemoTerminus(), 1, beforeComplete: () => throw new InvalidOperationException("simulated abort"));
        Assert.Null(aborted);
        Assert.Equal((0, 0, 0, 0, 0, 0), RunRecordCounts(_cache));
        Assert.Null(_cache.Get<HaulOrderData>(demoOreKey));
        using (var reopenedEmpty = ReopenRunStore())
        {
            Assert.Equal((0, 0, 0, 0, 0, 0), RunRecordCounts(reopenedEmpty));
            Assert.Null(reopenedEmpty.Get<HaulOrderData>(demoOreKey));
        }

        // Abort over an existing saved DemoTerminus: baseline counts and original demo-terminus-ore stay intact.
        var (galaxy, staged, _) = LaunchViaRunSave(new DemoTerminus(), 1);
        Assert.NotNull(staged);
        var (game, zones) = RunSave.Capture(_cache, galaxy, galaxy.Entrance.Contents, staged.Player, new SavedActionBarBinding[0], staged.Credits);
        RunSave.Commit(_cache, game, zones, _items.Lots);
        var baseline = RunRecordCounts(_cache);
        var originalFrom = _cache.Get<HaulOrderData>(demoOreKey).From;

        var (_, abortedOverSave, _) = LaunchViaRunSave(new DemoTerminus(), 2, beforeComplete: () => throw new InvalidOperationException("simulated abort over save"));
        Assert.Null(abortedOverSave);
        Assert.Equal(baseline, RunRecordCounts(_cache));
        Assert.Equal(originalFrom, _cache.Get<HaulOrderData>(demoOreKey).From);
        using (var reopenedSaved = ReopenRunStore())
        {
            Assert.Equal(baseline, RunRecordCounts(reopenedSaved));
            Assert.Equal(originalFrom, reopenedSaved.Get<HaulOrderData>(demoOreKey).From);
        }
    }
}
