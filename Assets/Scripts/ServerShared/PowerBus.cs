/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using static CultMath.math;

// Cut 3 (docs/stats-and-power-cut.md §1.2): the sole owner of every power grant for one Entity, stepped once per
// tick from Entity.Update, before any equipped item's Behaviors execute. It replaces
// Entity.TryConsumeEnergy/CanConsumeEnergy: at HEAD every draw succeeded as long as one reactor was online, and
// any shortfall was silently taxed onto the reactor as heat instead of ever being refused (§0.5). The bus makes
// the ceiling real: demand beyond what this tick's generation and stored capacitor charge can cover goes unmet.
//
// Cut 5 (docs/stats-and-power-cut.md §1.3) replaces the single shared fraction with priority tiers
// (PowerTiers.cs): the total this tick's supply can cover (TotalGrant, unchanged by tiers -- see below) is
// walked tier by tier, lowest number first. A tier is fed in full before the next tier sees anything left; a
// tier with no demand simply passes its whole share down; within a tier, every consumer's own request is
// rationed by the same fraction, so two requests of unequal size still divide proportionally. This is the death
// of the old "whoever equipped first drains the capacitors first" hidden priority (§0.5), replaced with an
// authored one instead of no priority at all.
//
// Bus capacitors are charged and drained only here (§0b): Reactor no longer touches them, and neither does any
// IPowerConsumer. The four instant draws the cut map names (a burst, a shot, a ping, a hit taken) are
// IPowerConsumers too as of Cut 4: each spends from its own InputCapacitor (InstantWeapon, Sensor, Shield),
// never from these bus capacitors directly. Entity.TrySpendCapacitorCharge/CanSpendCapacitorCharge, Cut 3's
// named, temporary exception, died with their last caller.
public class PowerBus
{
    private readonly Entity _entity;

    public PowerBus(Entity entity) => _entity = entity;

    // Every figure below is this tick's, overwritten wholesale by the next Step -- nothing here is persisted
    // (§0.6); a fresh Entity starts with the defaults below and they read as "fully supplied, nothing drawn"
    // until the first Step runs.
    public float TotalGeneration { get; private set; }
    public float TotalDemand { get; private set; }

    // Energy actually delivered this tick, summed across every tier: generation first, then whatever stored
    // capacitor charge covers the rest, capped at demand. Equal to TotalDemand whenever supply covers it; equal
    // to (generation + available charge) otherwise -- never more, which TryConsumeEnergy could never promise (a
    // reactor always paid the remainder as heat, so overdraw was invisible at this level). Which consumers that
    // total actually reaches is what tiering (below) decides; this figure is unaffected by tiers -- the ceiling
    // is a property of supply, not of priority.
    public float TotalGrant { get; private set; }

    // Aggregate fraction of all demand granted this tick (TotalGrant / TotalDemand) -- a fleet-wide summary, not
    // what any one consumer necessarily received. Still written onto every consuming EquippedItem.PowerSupply
    // when every tier in play happens to land on the same ratio (single-tier loadouts, the common case in the
    // Cut 3/4 test fixtures), but a multi-tier shortfall gives different tiers different ratios -- read
    // TierGrantRatio or the item's own PowerSupply for that.
    public float GrantRatio { get; private set; } = 1f;

    // F3 (docs/stats-and-power-cut.md, Soul pass 2026-09-19): the sentinel AllocateTiers writes for a tier with no
    // consumers equipped in it at all. Distinct from 1f -- an empty tier has not been "fully supplied," there was
    // nothing to supply, and reporting it as 1f is exactly the fully-satisfied signal a UI is meant to read as
    // "this tier is fine," on a ship that may be fully blacked out. A reader must treat NaN as "nothing to report
    // here," not as satisfied or starved.
    public const float NoDemand = float.NaN;

    // Cut 5: this tick's within-tier grant ratio, indexed by PowerTiers.Critical..Utility. 1f means that tier's
    // demand was fully met; NoDemand (NaN) means the tier has no consumers at all (see NoDemand above); anything
    // else below 1f is exactly the "starved" state a future UI (Cut 8) reads instead of reconstructing it from
    // per-item PowerSupply. A tier below a starved one is always 0f -- §1.3's "a tier boundary does not leak".
    public float[] TierGrantRatio { get; } = InitFullTiers();

    // Before the bus has ever run a Step, there is no grant information at all yet -- not "fully supplied,"
    // "nothing to report" (NoDemand), same as an empty tier reads once Step does run.
    private static float[] InitFullTiers()
    {
        var ratios = new float[PowerTiers.Count];
        for (var i = 0; i < ratios.Length; i++) ratios[i] = NoDemand;
        return ratios;
    }

    // What Reactor.Execute reads to run its own heat/throttle arithmetic (Cut 3: "the arithmetic survives, moved
    // under the bus's numbers"). Positive: demand left unmet after generation AND stored charge, split evenly
    // across online reactors for overload heat. Negative: generation left over after demand and after topping up
    // every capacitor, split evenly for the throttling arithmetic. Reactor.Draw no longer feeds this -- it is now
    // a reported total, not a sink (§1.2).
    public float NetDraw { get; private set; }

    // One equipped item's power request for this tick, captured once so PowerRequest -- which some behaviours
    // (Shield, InstantWeapon, Sensor) implement by refreshing their own cached stats -- is never called twice in
    // one Step. When OfflineShield is non-null, the entry represents an offline broken shield's F4 restore draw,
    // which is budgeted at its priority tier inside Step/AllocateTiers without writing Item.PowerSupply.
    private readonly struct Draw
    {
        public readonly EquippedItem Item;
        public readonly int Tier;
        public readonly float Request;
        public readonly Shield OfflineShield;
        public Draw(EquippedItem item, int tier, float request, Shield offlineShield = null)
        {
            Item = item;
            Tier = tier;
            Request = request;
            OfflineShield = offlineShield;
        }
    }

    internal static bool IsClosedByThermostat(EquippedItem item, Behavior consumer)
    {
        if (item == null || consumer == null) return false;
        if (!item.BehaviorGroups.TryGetValue(consumer.Data.Group, out var group)) return false;
        foreach (var behavior in group.Behaviors)
        {
            if (behavior == consumer) return false;
            if (behavior is Thermotoggle { Open: false }) return true;
        }
        return false;
    }

    public void Step(float dt)
    {
        var reactors = new List<Reactor>();
        var capacitors = new List<Capacitor>();
        var draws = new List<Draw>();
        HashSet<EquippedItem> drawnItems = null;
        HashSet<EquippedItem> skippedConsumerItems = null;
        foreach (var item in _entity.Equipment)
        foreach (var behavior in item.Behaviors)
        {
            if (behavior is Shield shieldBehavior)
                shieldBehavior.SetOfflineRestoreGrant(0f, 0f);

            switch (behavior)
            {
                // F2 (docs/stats-and-power-cut.md, Soul pass 2026-09-19): this must agree with the exact predicate
                // Entity.Update / EquippedItem.Update actually gates Execute on (Active.Value && !IsClosedByThermostat)
                // in both directions. Skipping ClosedByThermostat here let a thermostat-closed Reactor keep generating
                // power while Reactor.Execute (which emits the heat receipt) never ran: free, zero-heat power.
                // Likewise, destroyed, disabled, thermally shut down, or thermostat-closed Capacitors must not remain
                // operational stores on the bus.
                case Reactor reactor when item.Active.Value && !item.EquippableItem.IsDestroyed && !IsClosedByThermostat(item, behavior):
                    reactors.Add(reactor);
                    break;
                case Capacitor capacitor when item.Active.Value && !item.EquippableItem.IsDestroyed && !IsClosedByThermostat(item, behavior):
                    capacitors.Add(capacitor);
                    break;
            }
            // The other direction of the same rule: a consumer switched off or shut down (Active.Value false)
            // never runs its Execute, so it must never be billed either -- otherwise a disabled item's demand
            // starves every live consumer and drains the capacitors for energy nobody spends.
            // And a consumer whose group a thermostat has closed ahead of it does not run this tick either, so it is
            // not billed: a heater above its target draws nothing.
            if (behavior is IPowerConsumer consumer)
            {
                if (item.Active.Value && !IsClosedByThermostat(item, behavior))
                {
                    // Cut 5 (docs/stats-and-power-cut.md §1.3): the item's own stored choice wins once it has one;
                    // PowerTiers.Unassigned only survives past EquippedItem's constructor for a consumer added to
                    // the game after this unit was minted, which the constructor never saw -- fall back to the
                    // behaviour's own default rather than stranding it at an invalid tier.
                    var tier = item.EquippableItem.PowerTier;
                    if (tier == PowerTiers.Unassigned) tier = consumer.DefaultPowerTier;
                    tier = clamp(tier, 0, PowerTiers.Count - 1);
                    var rawReq = consumer.PowerRequest(dt);
                    var req = float.IsFinite(rawReq) && rawReq > 0f ? rawReq : 0f;
                    draws.Add(new Draw(item, tier, req));
                    (drawnItems ??= new HashSet<EquippedItem>()).Add(item);
                }
                else
                {
                    (skippedConsumerItems ??= new HashSet<EquippedItem>()).Add(item);
                    // F4 offline broken-shield recovery: account for non-destroyed offline broken shields directly
                    // inside the bus budget at their priority tier (without granting Item.PowerSupply, so ReserveCharge
                    // stays 0 while offline). This preserves exact energy conservation across active consumers,
                    // reactors, multi-tier priorities, same-tier proportional splits, and bus capacitors.
                    if (!item.Active.Value &&
                        behavior is Shield brokenShield &&
                        brokenShield.Broken &&
                        !item.EquippableItem.IsDestroyed)
                    {
                        var tier = item.EquippableItem.PowerTier;
                        if (tier == PowerTiers.Unassigned) tier = consumer.DefaultPowerTier;
                        tier = clamp(tier, 0, PowerTiers.Count - 1);
                        var rawReq = brokenShield.OfflineRestorePowerRequest(dt);
                        var req = float.IsFinite(rawReq) && rawReq > 0f ? rawReq : 0f;
                        draws.Add(new Draw(item, tier, req, brokenShield));
                    }
                }
            }
        }

        var totalGen = 0d;
        for (var i = 0; i < reactors.Count; i++)
        {
            var gen = reactors[i].Generation(dt);
            if (float.IsFinite(gen) && gen > 0f) totalGen += gen;
        }

        var totalCapCharge = 0d;
        for (var i = 0; i < capacitors.Count; i++)
        {
            var c = capacitors[i].Charge;
            if (float.IsFinite(c) && c > 0f) totalCapCharge += c;
        }

        var totalDem = 0d;
        for (var i = 0; i < draws.Count; i++)
            totalDem += draws[i].Request;

        // Perform all conservation arithmetic in double precision end-to-end so high demand/generation
        // magnitudes never suffer float32 cancellation into phantom charge or false overload.
        var preCapacitorNet = totalDem - totalGen;

        double overload = 0d, unabsorbedSurplus = 0d, chargeDrawn = 0d;
        if (preCapacitorNet > 0d)
        {
            // Conservation: count only energy actually drained from bus capacitors (no deadband phantom energy).
            chargeDrawn = DrainEvenly(capacitors, preCapacitorNet);
            overload = Math.Max(0d, preCapacitorNet - chargeDrawn);
        }
        else if (preCapacitorNet < 0d)
        {
            var surplus = -preCapacitorNet;
            var capFilled = FillEvenly(capacitors, surplus);
            unabsorbedSurplus = Math.Max(0d, surplus - capFilled);
        }

        var totalGrantDouble = Math.Min(totalDem, totalGen + chargeDrawn);
        TotalGeneration = totalGen <= float.MaxValue ? (float)totalGen : float.MaxValue;
        TotalDemand = totalDem <= float.MaxValue ? (float)totalDem : float.MaxValue;
        NetDraw = (float)Math.Clamp(overload - unabsorbedSurplus, -float.MaxValue, float.MaxValue);
        TotalGrant = totalGrantDouble <= float.MaxValue ? (float)totalGrantDouble : float.MaxValue;
        GrantRatio = totalDem <= 0d ? 1f : saturate((float)(totalGrantDouble / totalDem));

        AllocateTiers(draws, totalGrantDouble, totalGen + totalCapCharge);

        // Reset stale PowerSupply on consumers skipped because the item is inactive or closed by thermostat,
        // so always-updated behaviors (e.g. Shield.Update) cannot read a stale 1f grant for free energy.
        if (skippedConsumerItems != null)
        {
            foreach (var item in skippedConsumerItems)
            {
                if (drawnItems != null && drawnItems.Contains(item)) continue;
                item.PowerSupply = 0f;
                _entity.Resolver.InvalidateSource(item, StatSource.PowerSupply);
            }
        }
    }

    // Cut 5 (docs/stats-and-power-cut.md §1.3): walks tiers lowest-number-first, feeding each in full before the
    // next sees anything. remaining only ever shrinks, and once it hits 0 every later tier's ratio is 0 by the
    // same division -- a lower tier can never take from a higher one (§1.3 "a tier boundary does not leak"),
    // because a higher tier's share is committed (remaining -= grant) before a lower tier is even considered.
    // Within a tier every consumer shares that tier's one ratio against its own request, so two unequal requests
    // still divide proportionally -- the same property Cut 3 proved for the whole ship, now proved per tier.
    private void AllocateTiers(List<Draw> draws, double totalGrant, double totalAvailableSupply)
    {
        var tierDemand = new double[PowerTiers.Count];
        // F3 (docs/stats-and-power-cut.md, Soul pass 2026-09-19): demand alone cannot tell "no consumer is
        // equipped in this tier" from "a real consumer is equipped here and its own request happens to be 0 (or
        // effectively 0) this tick" -- both sum to the same tierDemand. Only the first is actually empty; the
        // second still has an item reading this tier's ratio back as its own PowerSupply, and that item is owed
        // a real answer (trivially 1: it asked for nothing, so nothing it could be short of), not NoDemand.
        var tierHasConsumer = new bool[PowerTiers.Count];
        var tierHasResidualSupply = new bool[PowerTiers.Count];
        foreach (var draw in draws) { tierDemand[draw.Tier] += draw.Request; tierHasConsumer[draw.Tier] = true; }

        var remaining = double.IsFinite(totalGrant) && totalGrant > 0d ? totalGrant : 0d;
        var uncommittedSupply = double.IsFinite(totalAvailableSupply) && totalAvailableSupply > 0d ? totalAvailableSupply : 0d;
        var ratios = TierGrantRatio;
        for (var tier = 0; tier < PowerTiers.Count; tier++)
        {
            tierHasResidualSupply[tier] = uncommittedSupply > 0d;
            // A tier with genuinely no consumers is not satisfied, it is empty: report NoDemand, not the "fully
            // supplied" signal 1f. Nothing to subtract from `remaining` either way.
            if (!tierHasConsumer[tier]) { ratios[tier] = NoDemand; continue; }
            var demand = tierDemand[tier];
            // This used to short-circuit ANY demand at or below 1e-4 the same way as a genuinely empty tier,
            // which both reported a grant nobody made (an item reading ratio 1 while the ship generates nothing,
            // down to Soul's own probe at 5e-5) and leaked that tier's unsubtracted share to every lower one. A
            // consumer requesting truly nothing (demand <= 0f exactly) is trivially fully met; anything above
            // that, however tiny, is rationed like any other tier.
            if (demand <= 0d) { ratios[tier] = 1f; continue; }
            var grant = Math.Min(demand, remaining);
            ratios[tier] = saturate((float)(grant / demand));
            remaining = Math.Max(0d, remaining - grant);
            uncommittedSupply = Math.Max(0d, uncommittedSupply - grant);
        }

        foreach (var draw in draws)
        {
            if (draw.OfflineShield != null)
            {
                var grantRatio = draw.Request > 0f
                    ? ratios[draw.Tier]
                    : (tierHasResidualSupply[draw.Tier] ? 1f : 0f);
                draw.OfflineShield.SetOfflineRestoreGrant(draw.Request, grantRatio);
                continue;
            }

            draw.Item.PowerSupply = ratios[draw.Tier];
            // Cut 6 (docs/stats-and-power-cut.md): the missing half of the wiring -- a stat with a PowerSupply
            // term must recompute when the grant actually moves. Called unconditionally, once per draw per tick,
            // the same shape as EquippedItem.UpdatePerformance's own Heat/Durability invalidation: "recomputes at
            // most once per tick per (item, stat)," not "only when the value moved." An item with no PowerSupply
            // term pays nothing extra -- the resolver's per-source generation bookkeeping (StatResolver.Resolve)
            // only ever looks at sources a stat's own Terms declared.
            _entity.Resolver.InvalidateSource(draw.Item, StatSource.PowerSupply);
        }
    }

    private static float StepDownPositive(float value)
    {
        var bits = BitConverter.SingleToInt32Bits(value);
        return bits > 0 ? BitConverter.Int32BitsToSingle(bits - 1) : 0f;
    }

    // Largest finite float32 <= value (for value >= 0). Never rounds upward past `value`.
    private static float ToFloatFloor(double value)
    {
        if (!(value > 0d)) return 0f;
        if (value >= float.MaxValue) return float.MaxValue;
        var f = (float)value;
        return (double)f > value ? StepDownPositive(f) : f;
    }

    private static bool CanRepresentDrain(float before, double step)
    {
        if (!(before > 0f) || !(step > 0d)) return false;
        var wantF = (float)Math.Min(step, (double)before);
        if (wantF > before) wantF = before;
        return wantF > 0f && before - wantF < before;
    }

    private static bool TryComputeSafeFill(float before, float limit, double capWant, double capBudget, out float wantF)
    {
        wantF = 0f;
        if (!(before < limit) || !(capWant > 0d) || !(capBudget > 0d)) return false;
        var bounded = Math.Min(capWant, Math.Min(capBudget, (double)limit - before));
        var candidate = ToFloatFloor(bounded);
        if (candidate <= 0f) return false;
        var predicted = min(before + candidate, limit);
        if ((double)predicted - before > capBudget)
        {
            // Float32 addition rounded UP past capBudget (by at most 1 ULP): step down 1 ULP and floor
            // in double so float32 subtraction cannot round candidate back up to the overflowing step.
            var safeNext = StepDownPositive(predicted);
            if (safeNext <= before) return false;
            candidate = ToFloatFloor((double)safeNext - before);
            if (candidate <= 0f) return false;
            predicted = min(before + candidate, limit);
            if ((double)predicted - before > capBudget) return false;
        }
        if (predicted <= before) return false;
        var exactStep = ToFloatFloor((double)predicted - before);
        if (exactStep > 0f && min(before + exactStep, limit) == predicted)
            candidate = exactStep;
        wantF = candidate;
        return true;
    }

    // Draws evenly across every capacitor with charge > 0 in double precision and returns the exact total
    // energy removed, guaranteeing PowerBus never credits phantom energy, never over-drains mixed capacitor
    // banks past the requested amount, and never starves tiny demands.
    private static double DrainEvenly(List<Capacitor> capacitors, double amount)
    {
        if (!(amount > 0d) || !double.IsFinite(amount) || capacitors.Count == 0) return 0d;
        var totalDrawn = 0d;
        var remaining = amount;
        var maxPasses = capacitors.Count * 2 + 8;
        for (var pass = 0; pass < maxPasses && remaining > 0d; pass++)
        {
            var chargedCount = 0;
            for (var i = 0; i < capacitors.Count; i++)
                if (capacitors[i].Charge > 0f) chargedCount++;
            if (chargedCount == 0) break;

            // Prefer capacitors whose float32 charge can represent `share` directly so smaller caps serve tiny
            // draws cleanly without burning 1 ULP from large caps. Pass 2 strictly filters to the exact same
            // Pass-1 predicate and bounds each draw by `remaining - passDrawn` so total removal never explodes.
            var share = remaining / chargedCount;
            var representableCount = 0;
            for (var i = 0; i < capacitors.Count; i++)
            {
                if (CanRepresentDrain(capacitors[i].Charge, share))
                    representableCount++;
            }

            if (representableCount > 0)
            {
                var repShare = remaining / representableCount;
                var passDrawn = 0d;
                for (var i = 0; i < capacitors.Count; i++)
                {
                    var capBudget = remaining - passDrawn;
                    if (capBudget <= 0d) break;
                    var cap = capacitors[i];
                    var before = cap.Charge;
                    if (!CanRepresentDrain(before, share)) continue;

                    var capWant = Math.Min(repShare, Math.Min(capBudget, (double)before));
                    var wantF = (float)capWant;
                    if (wantF > before) wantF = before;
                    if (wantF <= 0f) continue;

                    var nextCharge = before - wantF;
                    if (nextCharge >= before) continue;
                    var exactDelta = before - nextCharge;
                    var drawF = exactDelta > 0f && before - exactDelta == nextCharge ? exactDelta : wantF;
                    cap.AddCharge(-drawF);
                    var actual = Math.Min((double)drawF, Math.Max(0d, (double)before - cap.Charge));
                    if (actual <= 0d) continue;
                    passDrawn += Math.Min(capBudget, actual);
                }
                if (passDrawn <= 0d) break;
                totalDrawn += passDrawn;
                remaining = Math.Max(0d, amount - totalDrawn);
            }
            else
            {
                // Sub-ULP demand against every charged capacitor: step down ONLY the single smallest-charge
                // capacitor by 1 ULP in a single AddCharge call (no O(N*ULP) burn, no double-billed heat).
                Capacitor minCap = null;
                var minCharge = float.PositiveInfinity;
                for (var i = 0; i < capacitors.Count; i++)
                {
                    var c = capacitors[i];
                    if (c.Charge > 0f && c.Charge < minCharge)
                    {
                        minCharge = c.Charge;
                        minCap = c;
                    }
                }
                if (minCap == null) break;
                var before = minCap.Charge;
                var ulpStep = before - StepDownPositive(before);
                if (ulpStep <= 0f) break;
                minCap.AddCharge(-ulpStep);
                var actual = Math.Min((double)ulpStep, Math.Max(0d, (double)before - minCap.Charge));
                if (actual <= 0d) break;
                var credited = Math.Min(remaining, actual);
                totalDrawn += credited;
                remaining = Math.Max(0d, amount - totalDrawn);
            }
        }
        return Math.Min(amount, totalDrawn);
    }

    // Fills every capacitor evenly up to its own capacity in double precision and returns the exact total
    // energy deposited (never rounding upward past available surplus so zero phantom charge is ever created).
    // Resolves Capacity itself rather than reading each Capacitor's cached property: the bus steps before any
    // behaviour's Execute runs this tick, so that property still holds last tick's value.
    private static double FillEvenly(List<Capacitor> capacitors, double amount)
    {
        if (!(amount > 0d) || !double.IsFinite(amount) || capacitors.Count == 0) return 0d;
        var totalFilled = 0d;
        var remaining = amount;
        var maxPasses = capacitors.Count * 2 + 8;
        for (var pass = 0; pass < maxPasses && remaining > 0d; pass++)
        {
            var nonFullCount = 0;
            for (var i = 0; i < capacitors.Count; i++)
            {
                var cap = capacitors[i];
                var limit = min(cap.Capacity, cap.ResolveCapacity());
                if (float.IsFinite(limit) && cap.Charge < limit) nonFullCount++;
            }
            if (nonFullCount == 0) break;

            var share = remaining / nonFullCount;
            var eligibleCount = 0;
            for (var i = 0; i < capacitors.Count; i++)
            {
                var cap = capacitors[i];
                var limit = min(cap.Capacity, cap.ResolveCapacity());
                if (float.IsFinite(limit) && TryComputeSafeFill(cap.Charge, limit, share, remaining, out _))
                    eligibleCount++;
            }
            if (eligibleCount > 0)
            {
                var eligShare = remaining / eligibleCount;
                var passAdded = 0d;
                for (var i = 0; i < capacitors.Count; i++)
                {
                    var capBudget = remaining - passAdded;
                    if (capBudget <= 0d) break;
                    var cap = capacitors[i];
                    var limit = min(cap.Capacity, cap.ResolveCapacity());
                    var before = cap.Charge;
                    if (!float.IsFinite(limit) || !TryComputeSafeFill(before, limit, share, remaining, out _))
                        continue;
                    if (!TryComputeSafeFill(before, limit, eligShare, capBudget, out var wantF))
                        continue;
                    cap.AddCharge(wantF);
                    var actual = Math.Max(0d, (double)cap.Charge - before);
                    passAdded += actual;
                }
                if (passAdded <= 0d) break;
                totalFilled += passAdded;
                remaining = Math.Max(0d, amount - totalFilled);
            }
            else
            {
                // Sub-ULP share against every non-full capacitor: deposit safely into the smallest-charge
                // non-full capacitor that can absorb remaining without exceeding capBudget.
                Capacitor minCap = null;
                var minCharge = float.PositiveInfinity;
                var minWant = 0f;
                for (var i = 0; i < capacitors.Count; i++)
                {
                    var c = capacitors[i];
                    var limit = min(c.Capacity, c.ResolveCapacity());
                    if (!float.IsFinite(limit) || !(c.Charge < limit)) continue;
                    if (c.Charge >= minCharge) continue;
                    if (TryComputeSafeFill(c.Charge, limit, remaining, remaining, out var wantF))
                    {
                        minCharge = c.Charge;
                        minCap = c;
                        minWant = wantF;
                    }
                }
                if (minCap == null) break;
                var before = minCap.Charge;
                minCap.AddCharge(minWant);
                var actual = Math.Max(0d, (double)minCap.Charge - before);
                if (actual <= 0d) break;
                totalFilled += actual;
                remaining = Math.Max(0d, amount - totalFilled);
            }
        }
        return totalFilled;
    }
}
