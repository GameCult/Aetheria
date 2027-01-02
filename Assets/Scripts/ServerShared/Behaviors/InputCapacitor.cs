/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using static CultMath.math;

// Cut 4 (docs/stats-and-power-cut.md §1.2, §0b "An input capacitor"): the input-only buffer that lets an
// instant activation (a shot, a ping, a shield's damage reserve) draw from the PowerBus continuously instead
// of spending stored charge directly -- closing Cut 3's named, temporary exception
// (Entity.TrySpendCapacitorCharge/CanSpendCapacitorCharge, both deleted with their last caller this cut).
//
// Not a Behavior of its own: per §0b, an input capacitor is identified by the Behavior instance that owns it
// (InstantWeapon, Sensor, Shield), which holds one of these as a plain field. Two writers, disjoint signs,
// named: the bus fills it, through AddCharge, called only from the owning behaviour's own Execute after it
// reads back its granted fraction from Item.PowerSupply; the owning behaviour drains it, through TrySpend,
// called only when it actually activates. Nothing else may touch Charge.
public class InputCapacitor
{
    private double _charge;

    public float Capacity { get; private set; }
    public float Rate { get; private set; }
    public float Charge => (float)_charge;

    // Cut 4 (§7 Q4, operator ruling): "derived from the item's Energy and Cooldown ... with an authored
    // override" so burst capacity and sustained rate stay separate levers. capacityOverride/rateOverride of 0
    // mean "not authored, use the derived default" -- the same identity-when-absent convention PerformanceStat
    // itself already uses (a term-less stat resolves to its identity factor). Cutting Charge down here (rather
    // than only clamping in AddCharge) is what lets a Capacity that shrinks under a stat change immediately
    // stop promising a shot it can no longer pay for.
    public void UpdateStats(float energy, float cooldown, float capacityOverride = 0f, float rateOverride = 0f)
    {
        var safeCapOverride = float.IsFinite(capacityOverride) && capacityOverride > 0f ? capacityOverride : 0f;
        var safeEnergy = float.IsFinite(energy) && energy > 0f ? energy : 0f;
        var safeCooldown = float.IsFinite(cooldown) && cooldown > 0f ? cooldown : 0f;
        var safeRateOverride = float.IsFinite(rateOverride) && rateOverride > 0f ? rateOverride : 0f;

        Capacity = safeCapOverride > 0f ? safeCapOverride : safeEnergy;
        Rate = safeRateOverride > 0f ? safeRateOverride : (safeCooldown > 0f ? Capacity / safeCooldown : Capacity);
        if (!float.IsFinite(Rate) || Rate < 0f) Rate = 0f;
        _charge = Math.Clamp(_charge, 0d, Capacity);
    }

    // What PowerBus should count as this consumer's demand this tick (via the owning behaviour's
    // IPowerConsumer.PowerRequest), and what that behaviour should scale by its own Item.PowerSupply and pass
    // to AddCharge once its own Execute runs. The two calls must agree on dt and must not have let Charge move
    // in between, because PowerBus.Step calls this before any behaviour's Execute runs this tick (§1.2:
    // "computable from state that is already current at that point").
    public float RequestedFill(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0f) return 0f;
        var req = Math.Min((double)Rate * dt, Math.Max(0d, (double)Capacity - _charge));
        return double.IsFinite(req) && req > 0d ? (float)Math.Min(req, (double)float.MaxValue) : 0f;
    }

    public void AddCharge(float amount)
    {
        if (!float.IsFinite(amount)) return;
        _charge = Math.Clamp(_charge + amount, 0d, Capacity);
    }

    public void Clear() => _charge = 0d;

    // A weapon held through a step may fire several rounds in it (ruling rounds-per-step): the charge it holds and what flows in
    // during the step pay for them, so for that step its buffer is a full activation plus the step's inflow; Settle trims what
    // the step did not spend back to Capacity. The fill rate is unchanged, so the energy a gun draws is still exactly its
    // rounds' cost. A sensor or a shield, and a weapon not held, keep the one-activation buffer above.
    private double StepReach(float dt) => (double)Capacity + (double)Rate * dt;

    public float RequestedStepFill(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0f) return 0f;
        var req = Math.Min((double)Rate * dt, Math.Max(0d, StepReach(dt) - _charge));
        return double.IsFinite(req) && req > 0d ? (float)Math.Min(req, (double)float.MaxValue) : 0f;
    }

    public void AddStepCharge(float amount, float dt)
    {
        if (!float.IsFinite(amount)) return;
        var safeDt = float.IsFinite(dt) && dt > 0f ? dt : 0f;
        _charge = Math.Clamp(_charge + amount, 0d, StepReach(safeDt));
    }

    public void Settle() => _charge = Math.Min(_charge, Capacity);

    public bool CanSpend(float cost) => CanSpend((double)cost);

    internal bool CanSpend(double cost)
    {
        if (!double.IsFinite(cost) || cost < 0d) return false;
        return cost == 0d || _charge >= cost;
    }

    // Atomic and whole-or-nothing, scoped to this behaviour's own buffer: either the cost is covered in full
    // and deducted exactly (including sub-0.01 J micro-hits and exact double-precision multi-round bursts), or
    // nothing moves.
    public bool TrySpend(float cost) => TrySpend((double)cost);

    internal bool TrySpend(double cost)
    {
        if (!CanSpend(cost)) return false;
        if (cost == 0d) return true;
        _charge = Math.Max(0d, _charge - cost);
        return true;
    }
}
