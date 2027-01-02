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
    private readonly double[] _lastTierDemand = new double[PowerTiers.Count];
    private readonly List<Capacitor> _lastCapacitors = new List<Capacitor>();
    private double _lastTotalGen;
    private double _lastCapFilled;
    private double _offlineGenClaimed;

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
    // one Step.
    private readonly struct Draw
    {
        public readonly EquippedItem Item;
        public readonly int Tier;
        public readonly float Request;
        public Draw(EquippedItem item, int tier, float request) { Item = item; Tier = tier; Request = request; }
    }

    private static bool ClosedByThermostat(EquippedItem item, Behavior consumer)
    {
        foreach (var behavior in item.BehaviorGroups[consumer.Data.Group].Behaviors)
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
            switch (behavior)
            {
                // F2 (docs/stats-and-power-cut.md, Soul pass 2026-09-19): this must agree with the one predicate
                // Entity.Update actually gates Execute on (Active.Value, Entity.cs -- Enabled && Online), in both
                // directions. Gating on Online alone let a reactor the player switched off (Enabled = false, so
                // Active is false but Online stays true) keep generating here even though Reactor.Execute -- the
                // behaviour that produces the heat receipt -- never runs for it: free, heat-free power. Capacitor
                // has no IPowerConsumer/generation role and is unconditionally a store regardless of its own
                // item's state (mirrors pre-existing behaviour; nothing in the ruling asks for that to change).
                case Reactor reactor when item.Active.Value:
                    reactors.Add(reactor);
                    break;
                case Capacitor capacitor:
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
                if (item.Active.Value && !ClosedByThermostat(item, behavior))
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
                }
            }
        }

        var totalGen = 0d;
        for (var i = 0; i < reactors.Count; i++)
        {
            var gen = reactors[i].Generation(dt);
            if (float.IsFinite(gen) && gen > 0f) totalGen += gen;
        }

        var totalDem = 0d;
        for (var i = 0; i < draws.Count; i++)
            totalDem += draws[i].Request;

        // Perform all conservation arithmetic in double precision so extreme demand magnitudes cannot suffer
        // float32 cancellation into phantom energy or black out higher-priority tiers.
        var preCapacitorNet = totalDem - totalGen;

        double overload = 0d, unabsorbedSurplus = 0d, chargeDrawn = 0d, capFilled = 0d;
        if (preCapacitorNet > 0d)
        {
            // Conservation: count only energy actually drained from bus capacitors (no deadband phantom energy).
            var drainNeed = preCapacitorNet <= float.MaxValue ? (float)preCapacitorNet : float.MaxValue;
            chargeDrawn = DrainEvenly(capacitors, drainNeed);
            overload = Math.Max(0d, preCapacitorNet - chargeDrawn);
        }
        else if (preCapacitorNet < 0d)
        {
            var surplus = -preCapacitorNet;
            var fillWant = surplus <= float.MaxValue ? (float)surplus : float.MaxValue;
            unabsorbedSurplus = FillEvenly(capacitors, fillWant);
            capFilled = Math.Max(0d, fillWant - unabsorbedSurplus);
        }

        var totalGrantDouble = Math.Min(totalDem, totalGen + chargeDrawn);
        TotalGeneration = totalGen <= float.MaxValue ? (float)totalGen : float.MaxValue;
        TotalDemand = totalDem <= float.MaxValue ? (float)totalDem : float.MaxValue;
        NetDraw = (float)Math.Clamp(overload - unabsorbedSurplus, -float.MaxValue, float.MaxValue);
        TotalGrant = totalGrantDouble <= float.MaxValue ? (float)totalGrantDouble : float.MaxValue;
        GrantRatio = totalDem <= 0d ? 1f : saturate((float)(totalGrantDouble / totalDem));

        _lastTotalGen = totalGen;
        _lastCapFilled = capFilled;
        _offlineGenClaimed = 0d;
        _lastCapacitors.Clear();
        _lastCapacitors.AddRange(capacitors);

        AllocateTiers(draws, totalGrantDouble);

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
    private void AllocateTiers(List<Draw> draws, double totalGrant)
    {
        Array.Clear(_lastTierDemand, 0, _lastTierDemand.Length);
        // F3 (docs/stats-and-power-cut.md, Soul pass 2026-09-19): demand alone cannot tell "no consumer is
        // equipped in this tier" from "a real consumer is equipped here and its own request happens to be 0 (or
        // effectively 0) this tick" -- both sum to the same tierDemand. Only the first is actually empty; the
        // second still has an item reading this tier's ratio back as its own PowerSupply, and that item is owed
        // a real answer (trivially 1: it asked for nothing, so nothing it could be short of), not NoDemand.
        var tierHasConsumer = new bool[PowerTiers.Count];
        foreach (var draw in draws) { _lastTierDemand[draw.Tier] += draw.Request; tierHasConsumer[draw.Tier] = true; }

        var remaining = double.IsFinite(totalGrant) && totalGrant > 0d ? totalGrant : 0d;
        var ratios = TierGrantRatio;
        for (var tier = 0; tier < PowerTiers.Count; tier++)
        {
            // A tier with genuinely no consumers is not satisfied, it is empty: report NoDemand, not the "fully
            // supplied" signal 1f. Nothing to subtract from `remaining` either way.
            if (!tierHasConsumer[tier]) { ratios[tier] = NoDemand; continue; }
            var demand = _lastTierDemand[tier];
            // This used to short-circuit ANY demand at or below 1e-4 the same way as a genuinely empty tier,
            // which both reported a grant nobody made (an item reading ratio 1 while the ship generates nothing,
            // down to Soul's own probe at 5e-5) and leaked that tier's unsubtracted share to every lower one. A
            // consumer requesting truly nothing (demand <= 0f exactly) is trivially fully met; anything above
            // that, however tiny, is rationed like any other tier.
            if (demand <= 0d) { ratios[tier] = 1f; continue; }
            var grant = Math.Min(demand, remaining);
            ratios[tier] = saturate((float)(grant / demand));
            remaining = Math.Max(0d, remaining - grant);
        }

        foreach (var draw in draws)
        {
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

    // Single-owner accounting for an offline broken Shield's F4 restore lockout at `tier`:
    // - Uses only unbanked generation available at or above `tier` (excluding generation banked into bus capacitors
    //   so the same Joules are never double-counted, and ignoring lower-priority tiers so Tier-Low weapons never
    //   deadlock a Tier-High shield's thermal recovery),
    // - Covers any remaining need by draining real stored energy from bus capacitors (supporting capacitor-powered
    //   ships without free restoration or double-counting).
    internal float ConsumeOfflineRestoreSupply(int tier, float demand)
    {
        if (!float.IsFinite(demand) || demand < 0f) return 0f;
        var clampedTier = clamp(tier, 0, PowerTiers.Count - 1);
        var higherOrEqualDemand = 0d;
        for (var t = 0; t <= clampedTier; t++)
            higherOrEqualDemand += _lastTierDemand[t];

        var unbankedGen = Math.Max(0d, _lastTotalGen - _lastCapFilled - higherOrEqualDemand - _offlineGenClaimed);
        if (demand <= 0f)
        {
            if (unbankedGen > 0d) return 1f;
            for (var i = 0; i < _lastCapacitors.Count; i++)
                if (_lastCapacitors[i].Charge > 0f) return 1f;
            return 0f;
        }

        var fromGen = Math.Min(demand, unbankedGen);
        _offlineGenClaimed += fromGen;
        var rem = demand - fromGen;
        var fromCap = 0d;
        if (rem > 0d && _lastCapacitors.Count > 0)
            fromCap = DrainEvenly(_lastCapacitors, (float)rem);
        return (float)Math.Min(demand, fromGen + fromCap);
    }

    private static float StepDownPositive(float value)
    {
        var bits = BitConverter.SingleToInt32Bits(value);
        return bits > 0 ? BitConverter.Int32BitsToSingle(bits - 1) : 0f;
    }

    // Draws evenly across every capacitor with charge > 0 and returns the exact total energy removed,
    // guaranteeing PowerBus never credits phantom energy from empty capacitors and never starves tiny demands.
    private static float DrainEvenly(List<Capacitor> capacitors, float amount)
    {
        if (!(amount > 0f) || !float.IsFinite(amount) || capacitors.Count == 0) return 0f;
        var totalDrawn = 0f;
        var remaining = amount;
        var maxPasses = capacitors.Count + 4;
        for (var pass = 0; pass < maxPasses && remaining > 0f; pass++)
        {
            var chargedCount = 0;
            for (var i = 0; i < capacitors.Count; i++)
                if (capacitors[i].Charge > 0f) chargedCount++;
            if (chargedCount == 0) break;

            // Prefer capacitors whose float32 charge can represent `share` directly so smaller caps serve tiny
            // draws cleanly without burning 1 ULP from large caps or double-calling AddCharge.
            var share = remaining / chargedCount;
            var representableCount = 0;
            for (var i = 0; i < capacitors.Count; i++)
            {
                var before = capacitors[i].Charge;
                if (before > 0f && before - min(share, before) < before)
                    representableCount++;
            }

            if (representableCount > 0)
            {
                var repShare = remaining / representableCount;
                var passDrawn = 0f;
                for (var i = 0; i < capacitors.Count; i++)
                {
                    var cap = capacitors[i];
                    var before = cap.Charge;
                    if (before <= 0f) continue;
                    var want = min(repShare, before);
                    if (want <= 0f || before - want >= before) continue;
                    cap.AddCharge(-want);
                    var actual = max(0f, before - cap.Charge);
                    passDrawn += min(want, actual);
                }
                if (passDrawn <= 0f) break;
                totalDrawn += passDrawn;
                remaining -= passDrawn;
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
                var actual = max(0f, before - minCap.Charge);
                if (actual <= 0f) break;
                var credited = min(remaining, actual);
                totalDrawn += credited;
                remaining -= credited;
            }
        }
        return min(amount, totalDrawn);
    }

    // Fills every capacitor evenly up to its own capacity and returns whatever would not fit, for Reactor to
    // throttle away -- the same job Reactor.cs used to do to itself (surplus branch), moved here because bus
    // capacitors are charged only by the bus (§0b). Resolves Capacity itself rather than reading each
    // Capacitor's cached property: the bus steps before any behaviour's Execute runs this tick, so that property
    // still holds last tick's value.
    private static float FillEvenly(List<Capacitor> capacitors, float amount)
    {
        if (!(amount > 0f) || !float.IsFinite(amount) || capacitors.Count == 0) return max(0f, amount);
        var remaining = amount;
        var maxPasses = capacitors.Count + 4;
        for (var pass = 0; pass < maxPasses && remaining > 0f; pass++)
        {
            var nonFullCount = 0;
            for (var i = 0; i < capacitors.Count; i++)
            {
                var cap = capacitors[i];
                var limit = min(cap.Capacity, cap.ResolveCapacity());
                if (cap.Charge < limit) nonFullCount++;
            }
            if (nonFullCount == 0) break;

            var share = remaining / nonFullCount;
            var passAdded = 0f;
            for (var i = 0; i < capacitors.Count; i++)
            {
                var cap = capacitors[i];
                var limit = min(cap.Capacity, cap.ResolveCapacity());
                if (cap.Charge >= limit) continue;
                var before = cap.Charge;
                var want = min(share, limit - before);
                if (want <= 0f) continue;
                cap.AddCharge(want);
                var actual = max(0f, cap.Charge - before);
                passAdded += actual;
            }
            if (passAdded <= 0f) break;
            remaining -= passAdded;
        }
        return max(0f, remaining);
    }
}
