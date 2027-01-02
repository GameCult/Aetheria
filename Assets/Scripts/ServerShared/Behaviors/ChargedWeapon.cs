using System;
using System.Collections;
using System.Collections.Generic;
using MessagePack;
using Newtonsoft.Json;
using CultMath;
using static CultMath.math;

[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn), RuntimeInspectable]
public class ChargedWeaponData : InstantWeaponData
{
    [Inspectable, JsonProperty("chargeTime"), Key(21), RuntimeInspectable]
    public PerformanceStat ChargeTime = new PerformanceStat();
    
    [Inspectable, JsonProperty("chargeEnergy"), Key(22), RuntimeInspectable]
    public PerformanceStat ChargeEnergy = new PerformanceStat();
    
    [Inspectable, JsonProperty("chargeHeat"), Key(23), RuntimeInspectable]
    public PerformanceStat ChargeHeat = new PerformanceStat();

    [Inspectable, JsonProperty("canFireEarly"), Key(24)]
    public bool CanFireEarly;

    [Inspectable, JsonProperty("failureCharge"), Key(25)]
    public float FailureCharge;

    [Inspectable, JsonProperty("failureDamage"), Key(26)]
    public float FailureDamage = 1;

    [Inspectable, JsonProperty("chargeDamage"), Key(27)]
    public float ChargeFiringDamageMultiplier = 1;

    [Inspectable, JsonProperty("chargeSpread"), Key(28)]
    public float ChargeFiringSpreadMultiplier = 1;

    [Inspectable, JsonProperty("chargeBurstCount"), Key(29)]
    public float ChargeFiringBurstCountMultiplier = 1;

    [Inspectable, JsonProperty("chargeVisibility"), Key(30)]
    public float ChargeFiringVisibilityMultiplier = 1;

    [Inspectable, JsonProperty("chargeVelocity"), Key(31)]
    public float ChargeFiringVelocityMultiplier = 1;

    [Inspectable, JsonProperty("chargeHeatMul"), Key(32)]
    public float ChargeFiringHeatMultiplier = 1;
    
    public override Behavior CreateInstance(EquippedItem item)
    {
        return new ChargedWeapon(this, item);
    }
    
    public override Behavior CreateInstance(ConsumableItemEffect item)
    {
        return new ChargedWeapon(this, item);
    }

    // The one formula of a charged weapon's damage per second at a range (see InstantWeaponData.RangeDamagePerSecond).
    // Burst scale accounts for the integer round-count increase from ChargeFiringBurstCountMultiplier so DPS matches
    // the full charged burst output.
    internal static float ChargedBurstScale(float baseBurstCount, float burstMultiplier)
    {
        var baseCount = SafeBurstCount(baseBurstCount);
        var mul = float.IsFinite(burstMultiplier) ? max(0f, burstMultiplier) : 1f;
        var chargedCount = SafeBurstCount(baseBurstCount * mul);
        return (float) chargedCount / baseCount;
    }

    internal static float RangeDamagePerSecond(float damage, float chargeFiringDamageMultiplier, float cooldown, float chargeTime,
        float rangeFactor, float burstScale = 1f)
    {
        var safeCooldown = float.IsFinite(cooldown) ? max(0f, cooldown) : 0f;
        var safeChargeTime = float.IsFinite(chargeTime) ? max(0f, chargeTime) : 0f;
        var cycle = max(InstantWeapon.ShortestCycle, safeCooldown + safeChargeTime);
        return damage * chargeFiringDamageMultiplier * burstScale * rangeFactor / cycle;
    }

    public override float RatedRangeDamagePerSecond(float range) =>
        RangeDamagePerSecond(PerRound(Damage.Max, Count.Max), ChargeFiringDamageMultiplier, Cooldown.Max, ChargeTime.Max,
            RatedRangeFactor(range), ChargedBurstScale(Count.Max, ChargeFiringBurstCountMultiplier));
}

public class ChargedWeapon : InstantWeapon
{
    private ChargedWeaponData _data;
    private bool _charging;
    private bool _charged;
    private float _charge;
    private float _releaseCharge;
    
    public float ChargeTime { get; protected set; }
    public float ChargeEnergy { get; protected set; }
    public float ChargeHeat { get; protected set; }

    // Cut 4 (docs/stats-and-power-cut.md, Cut 4): "its charge cycle already is a buffer, and ChargeEnergy
    // should become the fill rate rather than a separate concept." ChargeEnergy was authored but never spent
    // by anything (Trigger() always paid the base Weapon.Energy per shot); it becomes this weapon's input
    // capacitor rate instead of the InstantWeapon default (Capacity / Cooldown), so a charged weapon's own
    // authored charge-up speed IS its sustained rate of fire, not a second, disconnected number.
    protected override float RateOverride => EvaluateNominalPower(_data.ChargeEnergy);

    protected override int MaxBurstCount(float nominalCount)
    {
        var baseCount = InstantWeaponData.SafeBurstCount(nominalCount);
        var mul = float.IsFinite(_data.ChargeFiringBurstCountMultiplier)
            ? max(1f, _data.ChargeFiringBurstCountMultiplier)
            : 1f;
        return max(baseCount, InstantWeaponData.SafeBurstCount(nominalCount * mul));
    }
    
    // The charge multiplier lives in the formula alone: Damage is lerped by charge for the shot itself (UpdateStats), so the
    // live reads take the uncharged damage, and a nominal weapon reads its design's rated figure at every charge.
    private float _unchargedDamage;
    private float _unchargedBurstCount = 1f;
    private float BurstScale => ChargedWeaponData.ChargedBurstScale(_unchargedBurstCount, _data.ChargeFiringBurstCountMultiplier);
    public override float DamagePerSecond =>
        ChargedWeaponData.RangeDamagePerSecond(_unchargedDamage, _data.ChargeFiringDamageMultiplier, Cooldown, ChargeTime, 1f, BurstScale);
    public override float RangeDamagePerSecond(float range)
    {
        return ChargedWeaponData.RangeDamagePerSecond(_unchargedDamage, _data.ChargeFiringDamageMultiplier, Cooldown, ChargeTime,
            RangeFactor(range), BurstScale);
    }

    public event Action OnStartCharging;
    public event Action OnStopCharging;
    public event Action OnCharged;
    public event Action OnFailed;

    public override void ResetEvents()
    {
        base.ResetEvents();
        OnStartCharging = null;
        OnStopCharging = null;
        OnCharged = null;
        OnFailed = null;
    }

    public override float Progress => saturate(_charging ? _charge : _cooldown);

    public float Charge
    {
        get => _charge;
    }
    
    public ChargedWeapon(ChargedWeaponData data, EquippedItem item) : base(data, item)
    {
        _data = data;
    }
    
    public ChargedWeapon(ChargedWeaponData data, ConsumableItemEffect item) : base(data, item)
    {
        _data = data;
    }

    protected override void UpdateStats()
    {
        base.UpdateStats();
        ChargeTime = Evaluate(_data.ChargeTime);
        ChargeEnergy = Evaluate(_data.ChargeEnergy);
        ChargeHeat = Evaluate(_data.ChargeHeat);
        _unchargedDamage = Damage;
        _unchargedBurstCount = BurstCount;
        var charge = saturate(_charging ? _charge : _burstRemaining > 0 ? _releaseCharge : 0f);
        Damage *= lerp(1, _data.ChargeFiringDamageMultiplier, charge);
        Heat *= lerp(1, _data.ChargeFiringHeatMultiplier, charge);
        Spread *= lerp(1, _data.ChargeFiringSpreadMultiplier, charge);
        BurstCount *= lerp(1, _data.ChargeFiringBurstCountMultiplier, charge);
        Visibility *= lerp(1, _data.ChargeFiringVisibilityMultiplier, charge);
        Velocity *= lerp(1, _data.ChargeFiringVelocityMultiplier, charge);
    }

    private void AbortCharge()
    {
        _charging = false;
        _charged = false;
        _firing = false;
        _charge = 0f;
        _releaseCharge = 0f;
        OnStopCharging?.Invoke();
    }

    // A weapon with a full input capacitor already holds 100% of its shot energy and must not be falsely blocked
    // or aborted if a sibling Tier-Low consumer starves the tier; only true blackout with an undercharged buffer gates it.
    private bool HasChargePower =>
        Item == null ||
        (Item.Active.Value && (Item.PowerSupply > 1e-4f || CanSpendActivationEnergy()));

    public override bool Execute(float dt)
    {
        // Refresh stats (Cooldown, ChargeTime, ChargeHeat) and step any released burst/cooldown first so
        // charging, heat injection, and failure StartCountdown() always read current-tick values.
        var ran = base.Execute(dt);
        if (_charging)
        {
            if (!HasChargePower || !(ChargeTime > 0f) || !float.IsFinite(ChargeTime))
            {
                AbortCharge();
                UpdateStats();
                return ran;
            }

            var safeDt = dt > 0f && float.IsFinite(dt) ? dt : 0f;
            var step = safeDt / ChargeTime;
            if (!float.IsFinite(step) || step < 0f) step = 0f;
            _charge += step;
            if (!_charged)
            {
                var chargeHeat = ChargeHeat * step;
                if (float.IsFinite(chargeHeat) && chargeHeat > 0f)
                    AddHeat(chargeHeat);
                if (_charge >= 1f)
                {
                    _charged = true;
                    // Refresh charge-scaled BurstCount/Damage BEFORE firing OnCharged so a listener calling
                    // Deactivate() -> Trigger() fires with the full-charge BurstCount.
                    UpdateStats();
                    OnCharged?.Invoke();
                }
            }
            if (_charging && _data.FailureCharge > 1f && _charge > _data.FailureCharge)
            {
                _charging = false;
                _charged = false;
                _firing = false;
                _charge = 0f;
                _releaseCharge = 0f;
                StartCountdown();
                OnFailed?.Invoke();
                CauseDamage(_data.FailureDamage);
            }
            // Keep charge-scaled BurstCount/stats synchronized with the updated _charge so a Deactivate() ->
            // Trigger() before the next tick sees the exact charged burst count.
            UpdateStats();
        }
        if (!_charging && _burstRemaining == 0) _releaseCharge = 0;
        return ran;
    }

    internal override void Activate()
    {
        // CanFire holds a weapon before its burst's first round starts the cooldown, and _burstRemaining == 0 holds a
        // released burst whose Cooldown < BurstTime so a new charge cannot clobber _releaseCharge mid-burst.
        // A refused or blacked-out weapon with an undercharged buffer never starts charging.
        if (!_charging && _burstRemaining == 0 && CanFire && HasChargePower && !FireControl.Refuses(this, Entity))
        {
            OnStartCharging?.Invoke();
            _charging = true;
            _charged = false;
            _releaseCharge = 0;
            _firing = true;
        }
    }

    internal override void Deactivate()
    {
        if (_charging)
        {
            if ((Item == null || Item.Active.Value) && (_data.CanFireEarly || _charge >= 1f))
            {
                if (Trigger()) _releaseCharge = saturate(_charge);
            }
            _charge = 0;
            _charged = false;
            OnStopCharging?.Invoke();
            _charging = false;
        }
        _firing = false;
    }
}

