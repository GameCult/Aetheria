/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Linq;
using MessagePack;
using Newtonsoft.Json;
using CultMath;
using static CultMath.math;

[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn), RuntimeInspectable]
public class ReactorData : BehaviorData
{
    [Inspectable, JsonProperty("charge"), Key(1), RuntimeInspectable]  
    public PerformanceStat Charge = new PerformanceStat();

    [Inspectable, JsonProperty("efficiency"), Key(2), RuntimeInspectable]  
    public PerformanceStat Efficiency = new PerformanceStat();

    [Inspectable, JsonProperty("overload"), Key(3), RuntimeInspectable]  
    public PerformanceStat OverloadEfficiency = new PerformanceStat();

    [Inspectable, JsonProperty("underload"), Key(4), RuntimeInspectable]  
    public PerformanceStat ThrottlingFactor = new PerformanceStat();
    
    public override Behavior CreateInstance(EquippedItem item)
    {
        return new Reactor(this, item);
    }
    
    public override Behavior CreateInstance(ConsumableItemEffect item)
    {
        return new Reactor(this, item);
    }
}

public class Reactor : Behavior
{
    private ReactorData _data;

    // Cut 3 (docs/stats-and-power-cut.md §1.2): reported total, not a sink. Nothing writes into this from
    // outside any more -- PowerBus.NetDraw is the only input Execute reads to decide overload/throttle.
    public float Draw { get; private set; }

    public float CurrentLoadRatio { get; private set; }

    // Cut 5 (docs/stats-and-power-cut.md §1.3): IOrderedBehavior/Order (was 100, the highest, so Reactor always
    // ran last) is deleted -- the bus now steps before any equipment's Execute regardless of order, and nothing
    // else claimed IOrderedBehavior, so the whole interface goes with its only implementer (§7 O3).
    public Reactor(ReactorData data, EquippedItem item) : base(data, item)
    {
        _data = data;
    }
    public Reactor(ReactorData data, ConsumableItemEffect item) : base(data, item)
    {
        _data = data;
    }

    private const float MinEfficiency = 1e-4f;

    // Cut 3: the resolved generation PowerBus.Step needs before this behaviour's own Execute runs this tick.
    public float Generation(float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return 0f;
        var rate = Evaluate(_data.Charge);
        return float.IsFinite(rate) && rate > 0f ? rate * dt : 0f;
    }

    public override bool Execute(float dt)
    {
        var charge = Generation(dt);
        var rawEfficiency = Evaluate(_data.Efficiency);
        var efficiency = float.IsFinite(rawEfficiency) ? max(MinEfficiency, rawEfficiency) : MinEfficiency;
        var heat = charge / efficiency;

        // Cut 3 / F2 + proportional share: PowerBus already decided, for the whole entity, how much demand
        // generation and stored charge could not cover (positive) or how much generation was left over after
        // demand and after topping up every capacitor (negative). Allocate proportionally by each active
        // reactor's own generation share (charge / TotalGeneration) so mixed-size reactors share the same load
        // ratio under deficit and never get share < -charge (cryo-cooling) under surplus.
        var totalGeneration = Entity.PowerBus.TotalGeneration;
        var netDraw = Entity.PowerBus.NetDraw;
        var share = totalGeneration > 0f && charge > 0f && float.IsFinite(netDraw)
            ? netDraw * (charge / totalGeneration)
            : 0f;
        if (share < -charge) share = -charge;

        var deadband = max(1e-6f, charge * 1e-5f);
        if (share > deadband)
        {
            // Deficit: the bus already drained every capacitor it could; this is what is left. Overload power
            // always neutralizes it, at overload efficiency.
            CurrentLoadRatio = (share + charge) / charge;
            var rawOverloadEfficiency = Evaluate(_data.OverloadEfficiency);
            var overloadEfficiency = float.IsFinite(rawOverloadEfficiency) ? max(MinEfficiency, rawOverloadEfficiency) : MinEfficiency;
            heat += share / overloadEfficiency;
            Draw = share;
        }
        else if (share < -deadband)
        {
            // Surplus the bus could not absorb into any capacitor (all full): throttle to reduce heat generation.
            CurrentLoadRatio = (share + charge) / charge;
            var rawThrottle = Evaluate(_data.ThrottlingFactor);
            var throttle = float.IsFinite(rawThrottle) ? max(1f, rawThrottle) : 1f;
            heat += share / efficiency * (1f - 1f / throttle);
            Draw = 0;
        }
        else
        {
            CurrentLoadRatio = 1;
            Draw = 0;
        }

        if (float.IsFinite(heat) && heat > 0f)
            AddHeat(heat);
        return true;
    }
}