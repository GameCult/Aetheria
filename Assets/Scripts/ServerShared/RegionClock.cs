/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;

// What simulation time does to a run's region (ruling demo-chain-spans-the-region). The player's zone steps every game
// step; every other zone's facilities are advanced to the player's zone's time at each Span boundary, by the span they
// missed, and its haulers fly that span (HaulRun.Fly); entering a zone settles it and records what the player saw of the zone left.
// It is a run's one driver: nothing else steps a zone in play, advances an off-screen zone, writes a visit or writes a sighting. Time
// has no stored state of its own: the player's zone's ExactTime is the region's time, an off-screen zone's span is that time minus its
// own, and both persist in ZonePack.Time. Off screen only facilities run and haulers fly (the tick conjures nothing, ruling
// economy-is-never-faked): thermal, combat and every other ship's flight are on-screen detail.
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
        Advance(current.Galaxy, current, current.ExactTime);
    }

    // Multi-zone game step: each warm zone in `warmZones` steps `delta` (from a snapshot so mid-step changes never
    // invalidate enumeration), and when `simTime + delta` crosses a multiple of Span every cold zone of `galaxy` advances.
    public static void Step(Galaxy galaxy, IReadOnlyList<Zone> warmZones, float delta, double simTime)
    {
        var boundary = Math.Floor(simTime / Span);
        var snapshot = warmZones != null && warmZones.Count > 0 ? warmZones.ToArray() : Array.Empty<Zone>();
        for (var i = 0; i < snapshot.Length; i++)
            snapshot[i].Update(delta);
        var nextSimTime = simTime + delta;
        if (galaxy == null || Math.Floor(nextSimTime / Span) <= boundary) return;
        Advance(galaxy, (IReadOnlyCollection<Zone>) warmZones ?? Array.Empty<Zone>(), nextSimTime);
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
            SettleZone(contents, Array.Empty<Zone>(), leaving.ExactTime);
        }
        galaxy.VisitedZones.Add(entering);
        return contents;
    }

    // Catch a single cold zone up to `time` before warming it into live simulation, honoring `warmZones` for
    // wormhole exit animations on any off-screen hauler that crosses into an already-warm zone.
    public static void SettleZone(Zone zone, IReadOnlyCollection<Zone> warmZones, double time)
    {
        if (zone == null) throw new ArgumentNullException(nameof(zone));
        if (time <= zone.ExactTime) return;
        Advance(new[] { zone }, warmZones ?? Array.Empty<Zone>(), time);
    }

    // Every zone of the galaxy that exists but the player's (`current`, null in a harness where none is) advances to `time`, then the
    // haulers fly. Haulers fly off screen and nothing else does (thermal, flight and combat are on-screen detail).
    public static void Advance(Galaxy galaxy, Zone current, double time) =>
        Advance(galaxy, current != null ? (IReadOnlyCollection<Zone>) new[] { current } : Array.Empty<Zone>(), time);

    // Every materialized zone of `galaxy` not in `warmZones` advances to `time`, then its haulers fly.
    public static void Advance(Galaxy galaxy, IReadOnlyCollection<Zone> warmZones, double time)
    {
        var warm = warmZones ?? Array.Empty<Zone>();
        var warmSet = warm as ISet<Zone> ?? new HashSet<Zone>(warm);
        var cold = galaxy.Zones
            .Where(zone => zone.Contents != null && !warmSet.Contains(zone.Contents))
            .Select(zone => zone.Contents)
            .ToArray();
        Advance(cold, warm, time);
    }

    // The zones advance in the order given, each by the span it missed (time less its own ExactTime, read before it advances); then every
    // hauler (a ship whose Haul is set) of those zones, snapshotted before any flies, in zone and entity order, is flown once by HaulRun.Fly
    // for its starting zone's span. Known skew: a ship that crosses into or out of a warm zone, or out of a zone being entered, is
    // flown by its new zone's next span from that zone's own time, up to one Span (60 s) more than it spent; no per-ship time is kept.
    private static void Advance(IReadOnlyList<Zone> zones, IReadOnlyCollection<Zone> warmZones, double time)
    {
        var spans = zones.Select(zone => time - zone.ExactTime).ToArray();
        foreach (var zone in zones) zone.AdvanceTo(time);
        var advanced = new HashSet<Zone>(zones);
        var flights = new List<(Ship Hauler, double Seconds)>();
        for (var i = 0; i < zones.Count; i++)
            if (spans[i] > 0)
                flights.AddRange(zones[i].Entities.OfType<Ship>().Where(ship => ship.Haul.Key.IsSet()).Select(ship => (ship, spans[i])));
        foreach (var (hauler, seconds) in flights) HaulRun.Fly(hauler, seconds, warmZones, advanced);
    }

    // What the map may say of a zone: the live zone as it stands, a zone left as the player saw it leaving, and null for a
    // zone never seen.
    public static ZonePack Seen(GalaxyZone zone, Zone current) =>
        zone.Contents != null && zone.Contents == current ? current.PackZone() : zone.LastSeen;

    public static ZonePack Seen(GalaxyZone zone, IReadOnlyCollection<Zone> warmZones) =>
        zone.Contents != null && warmZones != null && warmZones.Contains(zone.Contents) ? zone.Contents.PackZone() : zone.LastSeen;

    // The entity's installed plant and populations run `seconds`, gated by live thermal bounds and sustained
    // priority-tier power supply (draining bus capacitors once per station across plant wear-death breakpoints in
    // double precision) and accruing steady-state thermal wear when operating outside the thermal plateau.
    // Entities without active installed plant (e.g., cold-zone ships) exit untouched without draining capacitors.
    public static void AdvanceInstalled(Entity entity, double seconds)
    {
        if (entity == null || !(seconds > 0) || (entity.Hull != null && entity.Hull.IsDestroyed)) return;

        var plantUnits = new List<(EquippedItem unit, float wearRate, double wearLimit, double demandRate)>();
        foreach (var unit in entity.Equipment)
        {
            var hasInstalledWork = false;
            for (var i = 0; i < unit.Behaviors.Length; i++)
            {
                if (unit.Behaviors[i] is Facility || unit.Behaviors[i] is Habitation)
                {
                    hasInstalledWork = true;
                    break;
                }
            }
            if (!hasInstalledWork || !entity.IsItemThermallyOnline(unit)) continue;

            // Use steady-state thermal wear only; never read unit.Wear, which freezes the last on-screen tick's
            // transient deltaTemp cooling shock and would destroy optimal-temperature rim facilities off-screen.
            var wearRate = unit.SteadyThermalWearRate();
            var wearLimit = wearRate > 0f && unit.Data.Durability > 0f
                ? Math.Min(seconds, unit.EquippableItem.Durability / (double) wearRate)
                : seconds;
            var demandRate = entity.GetUnitLiveDemandRate(unit, includeTransientBuffers: false);
            plantUnits.Add((unit, wearRate, wearLimit, demandRate));
        }
        if (plantUnits.Count == 0) return;

        var powerSnapshot = entity.ComputeLivePowerSnapshot(includeTransientBuffers: false);
        var totalPlantDemand = 0.0;
        for (var i = 0; i < plantUnits.Count; i++) totalPlantDemand += plantUnits[i].demandRate;
        var nonPlantDemand = Math.Max(0.0, powerSnapshot.TotalDemandRate - totalPlantDemand);

        var capSeconds = 0.0;
        var capDrainTotal = 0.0;
        if (powerSnapshot.TotalCapCharge > 1e-4d)
        {
            var breakpoints = new List<double> { seconds };
            for (var i = 0; i < plantUnits.Count; i++)
            {
                var w = plantUnits[i].wearLimit;
                if (w > 1e-12 && w < seconds - 1e-12) breakpoints.Add(w);
            }
            breakpoints.Sort();

            var capRemaining = powerSnapshot.TotalCapCharge;
            capSeconds = seconds;
            var tPrev = 0.0;
            for (var b = 0; b < breakpoints.Count; b++)
            {
                var tNext = breakpoints[b];
                var dt = tNext - tPrev;
                if (dt <= 1e-12) continue;

                var activeDemand = nonPlantDemand;
                for (var i = 0; i < plantUnits.Count; i++)
                    if (plantUnits[i].wearLimit > tPrev + 1e-12)
                        activeDemand += plantUnits[i].demandRate;

                var deficit = activeDemand - powerSnapshot.TotalGenRate;
                if (deficit > 0.0)
                {
                    var need = deficit * dt;
                    if (need >= capRemaining)
                    {
                        capSeconds = tPrev + capRemaining / deficit;
                        capRemaining = 0.0;
                        break;
                    }
                    capRemaining -= need;
                }
                tPrev = tNext;
            }
            capDrainTotal = powerSnapshot.TotalCapCharge - capRemaining;
        }

        for (var p = 0; p < plantUnits.Count; p++)
        {
            var (unit, wearRate, wearLimit, _) = plantUnits[p];
            var poweredSeconds = entity.ComputeOffScreenPoweredSeconds(unit, seconds, in powerSnapshot, capSeconds);
            if (!(poweredSeconds > 0.0)) continue;

            var activeSeconds = Math.Min(poweredSeconds, wearLimit);
            if (!(activeSeconds > 0.0)) continue;

            foreach (var behavior in unit.Behaviors)
            {
                if (behavior is Facility facility) facility.Span(activeSeconds);
                else if (behavior is Habitation) behavior.Execute((float) activeSeconds);
            }

            if (wearRate > 0f && unit.Data.Durability > 0f)
            {
                var damage = (float) (wearRate * activeSeconds);
                unit.EquippableItem.Durability = Math.Max(0f, unit.EquippableItem.Durability - damage);
                unit.DurabilityOnline.Value = !unit.EquippableItem.IsDestroyed;
            }
        }

        if (capDrainTotal > 0.0)
            Entity.DrainCapacitorsEvenly(powerSnapshot.Capacitors, (float) capDrainTotal);
    }
}
