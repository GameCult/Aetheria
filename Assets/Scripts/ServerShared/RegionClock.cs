/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;

// What simulation time does to a run's region (ruling demo-chain-spans-the-region). The player's zone steps every game
// step; every other zone's facilities are advanced to the player's zone's time at each Span boundary, by the span they
// missed, and entering a zone settles it and records what the player saw of the zone left. It is a run's one driver:
// nothing else steps a zone in play, advances an off-screen zone, writes a visit or writes a sighting. Time has no stored
// state of its own: the player's zone's ExactTime is the region's time, an off-screen zone's span is that time minus its
// own, and both persist in ZonePack.Time. Off screen only facilities run (the tick conjures nothing, ruling
// economy-is-never-faked): thermal, flight and combat are on-screen detail.
public static class RegionClock
{
    // Sim seconds between advances of the zones the player is not in. One advance per Span is about 2.3 ms on a 64-zone
    // region, about 1.3 us per game step amortized (research region-tick-map.cost-probe).
    public const double Span = 60;

    // One game step of the run: the player's zone steps, and when its time crosses a multiple of Span every other zone of
    // its galaxy that exists is advanced to it, in index order.
    public static void Step(Zone current, float delta)
    {
        var boundary = Math.Floor(current.ExactTime / Span);
        current.Update(delta);
        if (current.Galaxy == null || Math.Floor(current.ExactTime / Span) <= boundary) return;
        foreach (var zone in current.Galaxy.Zones)
            if (zone.Contents != null && zone.Contents != current) zone.Contents.AdvanceTo(current.ExactTime);
    }

    // The player goes to `entering`. A zone of this galaxy being left is recorded as the player saw it (LastSeen, a copy
    // that no later step touches), and the entering zone, which lags by less than a Span, is settled to the time of the
    // zone left. Only a zone of this galaxy counts as left: the previous run's zone, or none (a new run, Continue), is no
    // sighting. The visit is written here and nowhere else in play. Returns the zone entered.
    public static Zone Enter(Galaxy galaxy, Zone leaving, GalaxyZone entering)
    {
        var contents = entering.Contents ?? throw new InvalidOperationException($"Zone {entering.Name} has no live contents.");
        if (leaving != null && leaving.Galaxy == galaxy && leaving.GalaxyZone != null && leaving != contents)
        {
            leaving.GalaxyZone.LastSeen = leaving.Snapshot();
            contents.AdvanceTo(leaving.ExactTime);
        }
        galaxy.VisitedZones.Add(entering);
        return contents;
    }

    // What the map may say of a zone: the live zone as it stands, a zone left as the player saw it leaving, and null for a
    // zone never seen.
    public static ZonePack Seen(GalaxyZone zone, Zone current) =>
        zone.Contents != null && zone.Contents == current ? current.PackZone() : zone.LastSeen;

    // The entity's installed plant and populations run `seconds`, as EquippedItem.Update runs them each step: a unit that is enabled
    // and not destroyed (Active also needs ThermalOnline, which only a stepped entity sets, so it is not the off-screen gate). The
    // units in Equipment order, each unit's Facility and Habitation behaviours in order.
    public static void AdvanceInstalled(Entity entity, double seconds)
    {
        foreach (var unit in entity.Equipment)
        {
            if (!unit.Enabled.Value || unit.EquippableItem.IsDestroyed) continue;
            foreach (var behavior in unit.Behaviors)
            {
                if (behavior is Facility facility) facility.Span(seconds);
                else if (behavior is Habitation) behavior.Execute((float) seconds);
            }
        }
    }
}
