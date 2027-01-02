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

    private const double DestroyedDurabilityThreshold = 0.01d;

    private sealed class PlantState
    {
        public readonly EquippedItem Unit;
        public readonly double WearRate;
        public readonly double[] TierDemand;
        public readonly int LowestPriorityTier;
        public double RemainingDurability;
        public double PoweredSeconds;
        public bool Alive;
        public bool DiedByWear;

        public PlantState(EquippedItem unit, double wearRate, double[] tierDemand, int lowestPriorityTier)
        {
            Unit = unit;
            WearRate = wearRate;
            TierDemand = tierDemand;
            LowestPriorityTier = lowestPriorityTier;
            RemainingDurability = unit.EquippableItem.Durability;
            Alive = true;
        }
    }

    // Largest IEEE-754 double strictly less than `value` (for value > 0).
    private static double StepDownDouble(double value)
    {
        if (!(value > 0.0)) return 0.0;
        var bits = BitConverter.DoubleToInt64Bits(value);
        return BitConverter.Int64BitsToDouble(bits - 1);
    }

    // Nudges `capRemaining` down by ULPs of `(genTickEnergy + capRemaining)` so floating-point absorption
    // (when `capRemaining << genTickEnergy`) never leaves TierGrantRatio stuck above threshold on the next step.
    private static double StepDownBelowCutoff(double capRemaining, double genTickEnergy, double[] busTierDemand, int cutoffTier, double tickDt)
    {
        var cap = Math.Max(0.0, capRemaining);
        for (var nudge = 0; nudge < 8 && cap > 0.0 &&
             Entity.TierGrantRatio(genTickEnergy + cap, busTierDemand, cutoffTier, tickDt) > Entity.PowerGrantRatioThreshold; nudge++)
        {
            var nextTotal = StepDownDouble(genTickEnergy + cap);
            var nextCap = Math.Max(0.0, nextTotal - genTickEnergy);
            cap = nextCap < cap ? nextCap : StepDownDouble(cap);
        }
        return cap;
    }

    // Applies `capDrainTotal` in double-precision water-fill target remainders so float32 `(capInitial - capRemaining)`
    // cancellation never wipes surviving higher-tier reserves, then trims any residual float overshoot above tiers
    // that are unfunded in the final double state (preferring the smallest covering capacitor to protect tight gaps).
    private static void ApplyExactCapacitorDrain(List<Capacitor> capacitors, double capInitial, double capRemaining,
        double genRate, double[] busTierDemand, double tickDt)
    {
        if (capacitors == null || capacitors.Count == 0 || !(capInitial > 0.0)) return;
        if (capRemaining <= 0.0)
        {
            for (var i = 0; i < capacitors.Count; i++)
            {
                var cap = capacitors[i];
                if (cap.Charge > 0f) cap.AddCharge(-cap.Charge);
            }
            return;
        }

        var capDrainTotal = capInitial - capRemaining;
        var n = capacitors.Count;
        if (capDrainTotal > 0.0)
        {
            var rem = new double[n];
            for (var i = 0; i < n; i++) rem[i] = Math.Max(0.0, (double) capacitors[i].Charge);

            var toDrain = capDrainTotal;
            for (var pass = 0; pass < n + 1 && toDrain > 0.0; pass++)
            {
                var chargedCount = 0;
                for (var i = 0; i < n; i++) if (rem[i] > 0.0) chargedCount++;
                if (chargedCount == 0) break;
                var share = toDrain / chargedCount;
                for (var i = 0; i < n; i++)
                {
                    if (rem[i] <= 0.0) continue;
                    var drawn = Math.Min(share, rem[i]);
                    rem[i] -= drawn;
                    toDrain -= drawn;
                }
            }

            for (var i = 0; i < n; i++)
                Entity.DrainCapToTarget(capacitors[i], (float) rem[i]);
        }

        // Check every tier that is unfunded in the final double state; if float rounding pushed liveCap above its
        // cutoff, trim the exact overshoot from the smallest charged capacitor covering it (finest float ULP).
        var genTickEnergy = genRate * tickDt;
        var unfunded = new bool[PowerTiers.Count];
        var anyUnfunded = false;
        for (var tier = 0; tier < PowerTiers.Count; tier++)
        {
            if (!(busTierDemand[tier] > 0.0)) continue;
            var steady = Entity.TierGrantRatio(genRate, busTierDemand, tier) > Entity.PowerGrantRatioThreshold;
            var battery = Entity.TierGrantRatio(genTickEnergy + capRemaining, busTierDemand, tier, tickDt) > Entity.PowerGrantRatioThreshold;
            if (!steady && !battery)
            {
                unfunded[tier] = true;
                anyUnfunded = true;
            }
        }
        if (!anyUnfunded) return;

        var maxTrims = n * 2 + 8;
        for (var trimPass = 0; trimPass < maxTrims; trimPass++)
        {
            var liveCap = 0.0;
            for (var i = 0; i < n; i++)
                if (capacitors[i].Charge > 0f) liveCap += capacitors[i].Charge;
            if (!(liveCap > 0.0)) break;

            var violatedTier = -1;
            var neededOvershoot = 0.0;
            var higherTick = 0.0;
            for (var tier = 0; tier < PowerTiers.Count; tier++)
            {
                var tierTick = busTierDemand[tier] * tickDt;
                if (unfunded[tier] &&
                    Entity.TierGrantRatio(genTickEnergy + liveCap, busTierDemand, tier, tickDt) > Entity.PowerGrantRatioThreshold)
                {
                    violatedTier = tier;
                    var cutoff = Math.Max(0.0, higherTick + Entity.PowerGrantRatioThreshold * tierTick - genTickEnergy);
                    var overshoot = Math.Max(0.0, liveCap - Math.Min(capRemaining, cutoff));
                    if (overshoot > neededOvershoot) neededOvershoot = overshoot;
                }
                higherTick += tierTick;
            }
            if (violatedTier < 0) break;

            // Prefer the smallest charged capacitor whose charge >= neededOvershoot (finest ULP), falling back
            // to the largest charged capacitor if no single capacitor covers the full overshoot.
            Capacitor targetCap = null;
            for (var i = 0; i < n; i++)
            {
                var c = capacitors[i];
                if (c.Charge <= 0f) continue;
                if ((double) c.Charge >= neededOvershoot && (targetCap == null || c.Charge < targetCap.Charge))
                    targetCap = c;
            }
            if (targetCap == null)
            {
                for (var i = 0; i < n; i++)
                {
                    var c = capacitors[i];
                    if (c.Charge > 0f && (targetCap == null || c.Charge > targetCap.Charge))
                        targetCap = c;
                }
            }
            if (targetCap == null) break;

            var prev = targetCap.Charge;
            var desiredTarget = (float) Math.Max(0.0, (double) prev - neededOvershoot);
            if (desiredTarget >= prev)
            {
                var nextTotal = StepDownDouble(genTickEnergy + liveCap);
                var minDrop = Math.Max((double) (prev - Entity.StepDownFloat(prev)), (genTickEnergy + liveCap) - nextTotal);
                desiredTarget = (float) Math.Max(0.0, (double) prev - minDrop);
                if (desiredTarget >= prev) desiredTarget = Entity.StepDownFloat(prev);
            }
            Entity.DrainCapToTarget(targetCap, desiredTarget);
            if (targetCap.Charge >= prev) break;
        }
    }

    // The entity's installed plant and populations run `seconds`, gated by live thermal bounds and sustained
    // priority-tier power supply integrated piecewise across powered wear-death (EquippableItem.IsDestroyed < 0.01f),
    // battery tier-cutoff, and battery-exhaustion events in double precision. Entities without active installed plant
    // (e.g., cold-zone ships) exit untouched without draining capacitors.
    public static void AdvanceInstalled(Entity entity, double seconds)
    {
        if (entity == null || !(seconds > 0) || (entity.Hull != null && entity.Hull.IsDestroyed)) return;

        var plantUnits = new List<PlantState>();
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
            var wearRate = unit.Data.Durability > 0f ? (double) unit.SteadyThermalWearRate() : 0.0;
            var tierDemand = new double[PowerTiers.Count];
            var lowestTier = entity.FillUnitTierDemand(unit, tierDemand, includeTransientBuffers: false);
            plantUnits.Add(new PlantState(unit, wearRate, tierDemand, lowestTier));
        }
        if (plantUnits.Count == 0) return;

        var powerSnapshot = entity.ComputeLivePowerSnapshot(includeTransientBuffers: false);
        var nonPlantTierDemand = new double[PowerTiers.Count];
        for (var tier = 0; tier < PowerTiers.Count; tier++)
        {
            var plantTierSum = 0.0;
            for (var p = 0; p < plantUnits.Count; p++) plantTierSum += plantUnits[p].TierDemand[tier];
            nonPlantTierDemand[tier] = Math.Max(0.0, powerSnapshot.TierDemand[tier] - plantTierSum);
        }

        var capRemaining = powerSnapshot.TotalCapCharge > 0.0 ? powerSnapshot.TotalCapCharge : 0.0;
        var capInitial = capRemaining;
        var genRate = powerSnapshot.TotalGenRate;
        var tickDt = (double) SimClock.GameStep;
        var busTierDemand = new double[PowerTiers.Count];
        var steadyFunded = new bool[PowerTiers.Count];
        var batteryFunded = new bool[PowerTiers.Count];
        var tierFunded = new bool[PowerTiers.Count];
        var powered = new bool[plantUnits.Count];

        var t = 0.0;
        var maxSteps = (plantUnits.Count + 1) * (PowerTiers.Count + 2) + 8;
        for (var step = 0; step < maxSteps && t < seconds - 1e-12; step++)
        {
            // 1. Live bus tier demand from non-plant sustained loads + all currently alive plant units.
            var totalAliveBusDemand = 0.0;
            for (var tier = 0; tier < PowerTiers.Count; tier++)
            {
                var sum = nonPlantTierDemand[tier];
                for (var p = 0; p < plantUnits.Count; p++)
                    if (plantUnits[p].Alive) sum += plantUnits[p].TierDemand[tier];
                busTierDemand[tier] = sum;
                totalAliveBusDemand += sum;
            }

            // 2. Evaluate tier funding against current live tier demands (grant ratio > 1e-4f matching PowerBus/EnergyDraw).
            var hasBattery = capRemaining > 0.0;
            var anyBatteryTierFunded = false;
            for (var tier = 0; tier < PowerTiers.Count; tier++)
            {
                var steady = Entity.TierGrantRatio(genRate, busTierDemand, tier) > Entity.PowerGrantRatioThreshold;
                var battery = hasBattery && Entity.TierGrantRatio(genRate * tickDt + capRemaining, busTierDemand, tier, tickDt) > Entity.PowerGrantRatioThreshold;
                steadyFunded[tier] = steady;
                batteryFunded[tier] = battery;
                tierFunded[tier] = steady || battery;
                if (!steady && battery) anyBatteryTierFunded = true;
            }

            // Bill every funded bus tier uniformly (including higher-tier draws on partially-funded multi-tier plant units).
            var billedDemand = 0.0;
            for (var tier = 0; tier < PowerTiers.Count; tier++)
                if (tierFunded[tier]) billedDemand += busTierDemand[tier];

            // Unusable sub-cutoff battery dust when no battery-dependent tier is funded, no funded tier is actively
            // draining the battery (`billedDemand <= genRate`), and live bus demand exceeds reactor generation is
            // immediately consumed to 0 on-screen; clear it to 0 here so exhausted stations never park dust in
            // PowerBus.DrainEvenly's <= 0.01f zone or leave FindWorkshop stuck operational.
            if (hasBattery && !anyBatteryTierFunded && billedDemand <= genRate && totalAliveBusDemand > genRate)
            {
                capRemaining = 0.0;
                hasBattery = false;
            }

            var anyPowered = false;
            for (var p = 0; p < plantUnits.Count; p++)
            {
                var st = plantUnits[p];
                var isOn = st.Alive && (st.LowestPriorityTier < 0 || tierFunded[st.LowestPriorityTier]);
                powered[p] = isOn;
                if (isOn) anyPowered = true;
            }

            var deficit = billedDemand - genRate;
            var draining = hasBattery && deficit > 0.0;
            if (!anyPowered && !draining) break;

            // 3. Step to the earliest regime-changing event: span end, battery exhaustion, earliest battery tier-cutoff
            //    breakpoint among battery-dependent tiers, or next wear-death among currently powered plant units.
            var dt = seconds - t;
            var capEvent = 0; // 0 = none, 1 = exhaust to 0.0, 2 = tier cutoff
            var capTarget = 0.0;
            var cutoffTier = -1;
            if (draining)
            {
                var dtExhaust = capRemaining / deficit;
                if (dtExhaust <= dt + 1e-12)
                {
                    dt = Math.Max(0.0, Math.Min(dt, dtExhaust));
                    capEvent = 1;
                    capTarget = 0.0;
                }

                var higherTickEnergy = 0.0;
                for (var tier = 0; tier < PowerTiers.Count; tier++)
                {
                    var tierTickEnergy = busTierDemand[tier] * tickDt;
                    if (!steadyFunded[tier] && batteryFunded[tier] && tierTickEnergy > 0.0)
                    {
                        var cutoff = Math.Max(0.0, higherTickEnergy + Entity.PowerGrantRatioThreshold * tierTickEnergy - genRate * tickDt);
                        if (cutoff > 0.0)
                        {
                            var dtCut = Math.Max(0.0, (capRemaining - cutoff) / deficit);
                            if (dtCut <= dt + 1e-12 && (capEvent != 2 || dtCut < dt - 1e-12))
                            {
                                dt = Math.Min(dt, dtCut);
                                capEvent = 2;
                                capTarget = cutoff;
                                cutoffTier = tier;
                            }
                        }
                    }
                    higherTickEnergy += tierTickEnergy;
                }
            }

            for (var p = 0; p < plantUnits.Count; p++)
            {
                if (!powered[p]) continue;
                var st = plantUnits[p];
                if (!(st.WearRate > 0.0)) continue;
                var dtWear = Math.Max(0.0, (st.RemainingDurability - DestroyedDurabilityThreshold) / st.WearRate);
                if (dtWear < dt - 1e-12)
                {
                    dt = dtWear;
                    capEvent = 0;
                    cutoffTier = -1;
                }
            }

            // 4. Credit powered time, apply wear-deaths, and drain bus capacitors across `dt`.
            if (dt > 0.0)
            {
                for (var p = 0; p < plantUnits.Count; p++)
                {
                    if (!powered[p]) continue;
                    var st = plantUnits[p];
                    st.PoweredSeconds += dt;
                    if (st.WearRate > 0.0)
                    {
                        st.RemainingDurability -= st.WearRate * dt;
                        if (st.RemainingDurability <= DestroyedDurabilityThreshold + 1e-12)
                        {
                            st.Alive = false;
                            st.DiedByWear = true;
                        }
                    }
                }

                if (draining)
                {
                    if (capEvent == 1)
                        capRemaining = 0.0;
                    else if (capEvent == 2)
                        capRemaining = StepDownBelowCutoff(capTarget, genRate * tickDt, busTierDemand, cutoffTier, tickDt);
                    else
                        capRemaining = Math.Max(0.0, capRemaining - deficit * dt);
                }
                t += dt;
            }
            else
            {
                var progressed = false;
                for (var p = 0; p < plantUnits.Count; p++)
                {
                    if (!powered[p]) continue;
                    var st = plantUnits[p];
                    if (st.WearRate > 0.0 && st.RemainingDurability <= DestroyedDurabilityThreshold + 1e-12)
                    {
                        st.Alive = false;
                        st.DiedByWear = true;
                        progressed = true;
                    }
                }
                if (capEvent == 1 && capRemaining > 0.0)
                {
                    capRemaining = 0.0;
                    progressed = true;
                }
                else if (capEvent == 2 && cutoffTier >= 0)
                {
                    var before = capRemaining;
                    capRemaining = StepDownBelowCutoff(Math.Min(capRemaining, capTarget), genRate * tickDt, busTierDemand, cutoffTier, tickDt);
                    if (capRemaining < before || Entity.TierGrantRatio(genRate * tickDt + capRemaining, busTierDemand, cutoffTier, tickDt) <= Entity.PowerGrantRatioThreshold)
                        progressed = true;
                }
                if (!progressed) break;
            }
        }

        // Refresh final live bus tier demands and clear unusable sub-cutoff dust if the span ended exactly at a
        // final-tier cutoff (gated on `finalBilledDemand <= genRate` so partial-steady brownout never wipes live caps).
        if (capRemaining > 0.0)
        {
            var finalAliveDemand = 0.0;
            for (var tier = 0; tier < PowerTiers.Count; tier++)
            {
                var sum = nonPlantTierDemand[tier];
                for (var p = 0; p < plantUnits.Count; p++)
                    if (plantUnits[p].Alive) sum += plantUnits[p].TierDemand[tier];
                busTierDemand[tier] = sum;
                finalAliveDemand += sum;
            }
            var anyFinalBatteryTier = false;
            var finalBilledDemand = 0.0;
            for (var tier = 0; tier < PowerTiers.Count; tier++)
            {
                var steady = Entity.TierGrantRatio(genRate, busTierDemand, tier) > Entity.PowerGrantRatioThreshold;
                var battery = Entity.TierGrantRatio(genRate * tickDt + capRemaining, busTierDemand, tier, tickDt) > Entity.PowerGrantRatioThreshold;
                if (!steady && battery) anyFinalBatteryTier = true;
                if (steady || battery) finalBilledDemand += busTierDemand[tier];
            }
            if (!anyFinalBatteryTier && finalBilledDemand <= genRate && finalAliveDemand > genRate)
                capRemaining = 0.0;
        }

        for (var p = 0; p < plantUnits.Count; p++)
        {
            var st = plantUnits[p];
            if (st.PoweredSeconds > 0.0)
            {
                foreach (var behavior in st.Unit.Behaviors)
                {
                    if (behavior is Facility facility) facility.Span(st.PoweredSeconds);
                    else if (behavior is Habitation) behavior.Execute((float) st.PoweredSeconds);
                }
            }

            if (st.WearRate > 0.0 && (st.PoweredSeconds > 0.0 || st.DiedByWear))
            {
                var nextDur = Math.Max(0f, (float) (st.Unit.EquippableItem.Durability - st.WearRate * st.PoweredSeconds));
                if (st.DiedByWear && nextDur >= 0.01f) nextDur = 0.0099f;
                st.Unit.EquippableItem.Durability = nextDur;
                st.Unit.DurabilityOnline.Value = !st.Unit.EquippableItem.IsDestroyed;
            }
        }

        ApplyExactCapacitorDrain(powerSnapshot.Capacitors, capInitial, capRemaining, genRate, busTierDemand, tickDt);
    }
}
