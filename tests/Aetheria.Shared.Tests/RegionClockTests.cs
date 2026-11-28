/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

// Every zone of a run is live; a test that builds a galaxy by hand and saves it fills the zones it does not care about.
public static class LiveRegion
{
    public static void Fill(ItemManager items, Galaxy galaxy)
    {
        foreach (var zone in galaxy.Zones)
            zone.Contents ??= new Zone(items, RestoredHullsTests.AuthoredPlanetSettings(), zone.PackedContents ?? new ZonePack(), zone, galaxy);
    }
}

// RegionClock (aetheria-living-world, cut region-strategic-tick; ruling demo-chain-spans-the-region): the player's zone
// steps, every other zone's facilities advance by spans, entering settles the zone, and saves and sightings are copies.
public sealed partial class RunStartTests
{
    // The first stack and the first facility unit held by stations of non-entrance zones, with the zone and entity holding each.
    private static IEnumerable<(Zone zone, OrbitalEntity station)> StationsElsewhere(Galaxy galaxy) =>
        galaxy.Zones.Where(zone => zone != galaxy.Entrance)
            .SelectMany(zone => zone.Contents.Entities.OfType<OrbitalEntity>().Select(station => (zone.Contents, station)));

    // A save is a copy of the run as it stood: what the live run does afterwards, in a zone nobody is in, reaches no record.
    [Fact]
    public void ASaveIsASnapshot()
    {
        var (galaxy, arena, staged) = RegionRun(1);
        var (stackZone, stackStation) = StationsElsewhere(galaxy).First(x => x.station.CargoBays.SelectMany(bay => bay.Cargo.Keys).OfType<ICommodityStack>().Any());
        var (facilityZone, facilityStation) = StationsElsewhere(galaxy).First(x => x.station.Equipment.Any(unit => unit.Behaviors.OfType<Facility>().Any()));
        var stack = stackStation.CargoBays.SelectMany(bay => bay.Cargo.Keys).OfType<ICommodityStack>().First();
        var facility = facilityStation.Equipment.First(unit => unit.Behaviors.OfType<Facility>().Any());
        var (game, zones) = RunSave.Capture(_cache, galaxy, arena, staged.Player, new SavedActionBarBinding[0], 0);
        RunSave.Commit(_cache, game, zones, _items.Lots);

        var quantity = stack.Quantity;
        var run = facility.EquippableItem.Run;
        stack.Quantity = quantity + 7;
        facility.EquippableItem.Run = new FacilityRun { Recipe = default, Progress = 41 };

        SavedZone Stored(Zone zone) =>
            _cache.Get(_cache.GetGlobal<SavedGame>().Zones[Array.FindIndex(galaxy.Zones, candidate => candidate.Contents == zone)]);
        var storedStation = (OrbitalEntityPack) Stored(stackZone).Contents.Entities[stackZone.Entities.IndexOf(stackStation)];
        var storedStack = storedStation.CargoContents.SelectMany(bay => bay).Select(c => c.item).OfType<ICommodityStack>().First(s => ((ItemInstance) s).Data.Key.Equals(((ItemInstance) stack).Data.Key));
        Assert.Equal(quantity, storedStack.Quantity);
        var storedFacilityStation = (OrbitalEntityPack) Stored(facilityZone).Contents.Entities[facilityZone.Entities.IndexOf(facilityStation)];
        var storedFacility = storedFacilityStation.Equipment[facilityStation.Equipment.IndexOf(facility)].item;
        Assert.Equal(run?.Progress, storedFacility.Run?.Progress);
    }
}
