/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using MessagePack;
using Newtonsoft.Json;
using CultMath;
using static CultMath.math;

[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn), RuntimeInspectable]
public class RadiatorData : BehaviorData
{
    [Inspectable, JsonProperty("emissivity"), Key(1), RuntimeInspectable]  
    public PerformanceStat Emissivity = new PerformanceStat();
    
    [Inspectable, JsonProperty("pumpedHeat"), Key(2), RuntimeInspectable]  
    public PerformanceStat PumpedHeat = new PerformanceStat();
    
    [InspectableTemperature, JsonProperty("temperatureFloor"), Key(3), RuntimeInspectable]  
    public float TemperatureFloor;
    
    [Inspectable, JsonProperty("wasteHeat"), Key(4), RuntimeInspectable]  
    public PerformanceStat WasteHeat = new PerformanceStat();
    
    [Inspectable, JsonProperty("energyUsage"), Key(5), RuntimeInspectable]  
    public PerformanceStat EnergyUsage = new PerformanceStat();
    
    [Inspectable, JsonProperty("thermalMass"), Key(6), RuntimeInspectable]  
    public PerformanceStat ThermalMass = new PerformanceStat();
    
    public override Behavior CreateInstance(EquippedItem item)
    {
        return new Radiator(this, item);
    }
    
    public override Behavior CreateInstance(ConsumableItemEffect item)
    {
        return new Radiator(this, item);
    }
}

public class Radiator : Behavior, IAlwaysUpdatedBehavior, IInitializableBehavior, IPowerConsumer
{
    public float RadiatorTemperature { get; private set; }

    public float Emissivity { get; private set; }
    public float PumpedHeat { get; private set; }
    public float WasteHeat { get; private set; }
    public float EnergyUsage { get; private set; }

    private RadiatorData _data;

    public Radiator(RadiatorData data, EquippedItem item) : base(data, item)
    {
        _data = data;
    }
    public Radiator(RadiatorData data, ConsumableItemEffect item) : base(data, item)
    {
        _data = data;
    }

    // Cut 3 (docs/stats-and-power-cut.md): mirrors Execute's own early-out below -- a radiator that would not
    // even try to pump this tick (waste would outrun pump capacity) requests nothing, exactly like before.
    //
    // Nominal-request ruling (docs/stats-and-power-cut.md, operator ruling 2026-09-19): PumpedHeat, WasteHeat and
    // EnergyUsage are all registered request fields (StatValidation.PowerRequestFields) -- read nominally (what
    // full power would pump) so PumpedHeat carrying its own PowerSupply term (Cut 7's brownout curve) no longer
    // makes this tick's request depend on this tick's own grant. Execute below is unchanged: it calls the real,
    // curved Evaluate, so the actual pumping still degrades with whatever the bus actually grants.
    private float MaxCellPumpedEnergy(float floorTemp)
    {
        if (Item == null || Entity.Parts == null || Item.PartIndex < 0 || Item.PartIndex >= Entity.Parts.Length)
            return float.PositiveInfinity;
        var part = Entity.Parts[Item.PartIndex];
        var coords = Item.InsetShape.Coordinates;
        if (coords.Length == 0) return float.PositiveInfinity;

        var minCellHeadroom = float.PositiveInfinity;
        for (var i = 0; i < coords.Length; i++)
        {
            var c = coords[i];
            var cellTemp = part.Temperature[c.x, c.y];
            var cellMass = part.ThermalMass[c.x, c.y];
            if (!float.IsFinite(cellTemp) || !float.IsFinite(cellMass)) return 0f;
            var headroom = max(0f, cellTemp - floorTemp) * max(0f, cellMass);
            if (headroom < minCellHeadroom) minCellHeadroom = headroom;
        }
        return minCellHeadroom * coords.Length;
    }

    public float PowerRequest(float dt)
    {
        if (!(dt > 0f) || !float.IsFinite(dt)) return 0f;
        var itemTemperature = Temperature;
        if (!(itemTemperature > 0f) || !float.IsFinite(itemTemperature)) return 0f;
        var pumpedHeat = EvaluateNominalPower(_data.PumpedHeat);
        var wasteHeat = EvaluateNominalPower(_data.WasteHeat);
        if (!(pumpedHeat > 0f) || !float.IsFinite(pumpedHeat) || wasteHeat < 0f || !float.IsFinite(wasteHeat)) return 0f;
        var radTemp = float.IsFinite(RadiatorTemperature) ? max(0f, RadiatorTemperature) : 0f;
        var tempRatio = max(radTemp / itemTemperature, 1f);
        if (!float.IsFinite(tempRatio)) return 0f;
        var thermalMass = EvaluateNominalPower(_data.ThermalMass);
        if (!(thermalMass > 0f) || !float.IsFinite(thermalMass)) return 0f;
        var floorTemp = max(0f, _data.TemperatureFloor);
        var effectivePumpedHeat = pumpedHeat * max(itemTemperature - floorTemp, 0f);
        if (!(effectivePumpedHeat >= 0.01f) || !float.IsFinite(effectivePumpedHeat)) return 0f;
        var wasteRate = tempRatio * wasteHeat;
        if (!float.IsFinite(wasteRate) || wasteRate > pumpedHeat || wasteRate > effectivePumpedHeat) return 0f;
        var unclampedPumpedEnergy = effectivePumpedHeat * dt;
        if (!(unclampedPumpedEnergy > 0f) || !float.IsFinite(unclampedPumpedEnergy)) return 0f;
        var pumpedEnergy = min(unclampedPumpedEnergy, MaxCellPumpedEnergy(floorTemp));
        if (!(pumpedEnergy > 0f) || !float.IsFinite(pumpedEnergy)) return 0f;
        var energyUsage = EvaluateNominalPower(_data.EnergyUsage);
        if (!(energyUsage > 0f) || !float.IsFinite(energyUsage)) return 0f;
        var request = energyUsage * tempRatio * dt;
        return float.IsFinite(request) && request > 0f ? request : 0f;
    }

    // Cut 5 (docs/stats-and-power-cut.md §1.3, PowerTiers.cs): Critical -- the closest thing this game has to
    // life support. A starved radiator cascades into wear and shutdown across every other item on the hull.
    public int DefaultPowerTier => PowerTiers.Critical;

    public override bool Execute(float dt)
    {
        PumpedHeat = Evaluate(_data.PumpedHeat);
        WasteHeat = Evaluate(_data.WasteHeat);
        EnergyUsage = Evaluate(_data.EnergyUsage);

        if (!(dt > 0f) || !float.IsFinite(dt)) return true;
        var itemTemperature = Temperature;
        if (!(itemTemperature > 0f) || !float.IsFinite(itemTemperature)) return true;
        if (!(PumpedHeat > 0f) || !float.IsFinite(PumpedHeat) || WasteHeat < 0f || !float.IsFinite(WasteHeat)) return true;

        var radTemp = float.IsFinite(RadiatorTemperature) ? max(0f, RadiatorTemperature) : 0f;
        var tempRatio = max(radTemp / itemTemperature, 1f);
        if (!float.IsFinite(tempRatio)) return true;

        var thermalMass = Evaluate(_data.ThermalMass);
        if (!(thermalMass > 0f) || !float.IsFinite(thermalMass)) return true;

        // Cut 7 (docs/stats-and-power-target.md): no separate power gate at all. PumpedHeat above is already a
        // plain Evaluate() read, so a PumpedHeat stat carrying a PowerSupply term already pumps less under a
        // partial grant -- waste heat below is unaffected by the curve, so a starved radiator falls behind and
        // the ship heats up, which is the reduced-performance failure the ruling asks for instead of the pump
        // simply refusing to run. F1 (docs/stats-and-power-cut.md, operator ruling 2026-09-19): PowerSupply is a
        // multiplier PerformanceStat.Evaluate applies to the whole resolved value, not a term blended into the
        // Min/Max interpolation, so at true zero supply PumpedHeat resolves to exactly 0 regardless of Min -- so
        // "produces nothing" already falls out of Evaluate() without a special case here.
        var floorTemp = max(0f, _data.TemperatureFloor);
        var pumpedHeat = PumpedHeat * max(itemTemperature - floorTemp, 0f);
        
        // Radiator temperature is below temperature floor (or non-finite), stop executing.
        if (!(pumpedHeat >= 0.01f) || !float.IsFinite(pumpedHeat)) return true;

        // Temperature ratio would cause more waste heat than nominal or effective pump capacity, stop executing
        // (including when 0 < itemTemperature - floorTemp < 1 K so floor clamping can never net-heat the hull).
        var wasteRate = tempRatio * WasteHeat;
        if (!float.IsFinite(wasteRate) || wasteRate > PumpedHeat || wasteRate > pumpedHeat) return true;

        var unclampedPumpedEnergy = pumpedHeat * dt;
        if (!(unclampedPumpedEnergy > 0f) || !float.IsFinite(unclampedPumpedEnergy)) return true;

        var maxPumpedEnergy = MaxCellPumpedEnergy(floorTemp);
        var pumpedEnergy = min(unclampedPumpedEnergy, maxPumpedEnergy);
        if (!(pumpedEnergy > 0f) || !float.IsFinite(pumpedEnergy)) return true;

        // Scale waste heat proportionally when floor-clamped so a radiator operating at reduced/zero pump headroom
        // can never net-heat the hull while pumping 0 J.
        var pumpScale = pumpedEnergy / unclampedPumpedEnergy;
        var wasteEnergy = wasteRate * dt * pumpScale;
        if (!float.IsFinite(wasteEnergy) || wasteEnergy < 0f) return true;

        AddHeat(wasteEnergy - pumpedEnergy);
        var nextRadTemp = radTemp + pumpedEnergy / thermalMass;
        RadiatorTemperature = float.IsFinite(nextRadTemp) ? nextRadTemp : float.MaxValue;

        return true;
    }

    public void Update(float delta)
    {
        Emissivity = Evaluate(_data.Emissivity);
        var t0 = float.IsFinite(RadiatorTemperature) ? max(0f, RadiatorTemperature) : 0f;
        var exp = ItemManager.GameplaySettings.HeatRadiationExponent;
        var mult = ItemManager.GameplaySettings.HeatRadiationMultiplier;
        var k = float.IsFinite(mult) && float.IsFinite(Emissivity) ? max(0f, mult * Emissivity) : 0f;

        // Instantaneous thermal signature sampled at start-of-tick temperature (radiator-sampling-instant-pin).
        double radDouble = (t0 == 0f && exp < 0f) || !float.IsFinite(exp) ? 0.0 : Math.Pow(t0, exp) * k;
        if (!double.IsFinite(radDouble) || radDouble < 0.0) radDouble = radDouble > 0.0 ? float.MaxValue : 0.0;
        var rad = (float)Math.Min(radDouble, float.MaxValue);

        var dt = delta > 0f && float.IsFinite(delta) ? delta : 0f;
        if (dt > 0f && t0 > 0f && k > 0f && float.IsFinite(exp))
        {
            if (exp > 1f)
            {
                // Exact solution to dT/dt = -k * T^p (p > 1): unconditionally stable, non-negative, finite.
                var pm1 = (double)exp - 1.0;
                var scale = pm1 * k * Math.Pow(t0, pm1) * dt;
                RadiatorTemperature = double.IsFinite(scale) && scale >= 0.0
                    ? (float)(t0 / Math.Pow(1.0 + scale, 1.0 / pm1))
                    : 0f;
            }
            else if (exp == 1f)
            {
                RadiatorTemperature = (float)(t0 * Math.Exp(-(double)k * dt));
            }
            else if (exp > 0f)
            {
                var om = 1.0 - (double)exp;
                var rem = Math.Pow(t0, om) - om * k * dt;
                RadiatorTemperature = rem > 0.0 ? (float)Math.Pow(rem, 1.0 / om) : 0f;
            }
            else
            {
                RadiatorTemperature = max(0f, t0 - rad * dt);
            }
        }
        else
        {
            RadiatorTemperature = t0;
        }

        Entity.SetSignature(this, Spectrum.Band(SpectralBand.ThermalHigh, rad), Item);
    }

    public void Initialize()
    {
        RadiatorTemperature = float.IsFinite(Temperature) ? max(0f, Temperature) : 0f;
    }
}