/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

// The region's zones (aetheria-living-world, cut region-zones-live; ruling demo-chain-spans-the-region): every zone of
// a run exists as a live Zone from the start of the run and on Continue, and RunStart.Materialize owns that.
public sealed partial class RunStartTests
{
    private static readonly uint[] RegionSeeds = { 1, 2, 3, 69, 97 };

    // What MainMenu.Launch does after the arena stages: the demo's galaxy and arena, then every other zone.
    private (Galaxy galaxy, Zone arena, RunStart.Staged staged) RegionRun(uint seed, bool materialize = true)
    {
        var (galaxy, arena, staged, failures) = Launch(new DemoTerminus(), Inputs(() => seed));
        Assert.True(failures.Count == 0, $"seed {seed}: " + string.Join("; ", failures));
        galaxy.Entrance.Contents = arena;
        galaxy.Entrance.PackedContents = null; // the pack is the Zone's construction input, which RunStart.Live clears
        if (materialize) RunStart.Materialize(_items, _zoneSettings, _planetSettings, galaxy);
        return (galaxy, arena, staged);
    }

    // What a zone's generation drew, as a person reads it: each entity's hull, faction, kind, equipment and cargo designs.
    // A lot's workmanship is a draw; its serial counts the run's mints, which no zone's draws decide, so it is left out.
    private string[] Drawn(GalaxyZone zone) => zone.Contents.PackZone().Entities.Select(entity =>
    {
        string Design(ItemInstance item) => _items.GetData(item).Name
            + (item is ICommodityStack stack ? "x" + stack.Quantity : "")
            + (item is CraftedItemInstance crafted && crafted.Lot != 0 ? "@" + _items.Lots[crafted.Lot].EffectiveQuality().ToString("R") : "");
        var kind = entity is OrbitalEntityPack orbital ? orbital.Kind.ToString() : "";
        return string.Join("|", entity.Name, Design(entity.Hull), entity.Faction.ToString(), kind,
            string.Join(",", entity.Equipment.Select(e => Design(e.item))),
            string.Join(",", entity.CargoContents.SelectMany(bay => bay).Select(c => Design(c.item))));
    }).ToArray();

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

    // The real start, as the game runs it: only a staged scenario has the region materialized (RunStart.Begin).
    private (Galaxy galaxy, RunStart.Staged staged, List<string> failures) Begun(Scenario scenario, uint seed)
    {
        var galaxy = RunStart.Generate(scenario, Inputs(() => seed));
        var failures = new List<string>();
        var staged = RunStart.Begin(_items, _zoneSettings, _planetSettings, galaxy, scenario, _startingHull, failures,
            () => RegionClock.Enter(galaxy, null, galaxy.Entrance)); // PopulateLevel's entry
        return (galaxy, staged, failures);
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
}
