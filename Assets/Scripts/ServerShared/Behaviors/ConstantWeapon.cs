/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using MessagePack;
using Newtonsoft.Json;
using CultMath;
using static CultMath.math;

[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class ConstantWeaponData : WeaponData
{
    [Inspectable, JsonProperty("ammoInterval"), Key(17)]  
    public float AmmoInterval = 1;
    
    public override Behavior CreateInstance(EquippedItem item)
    {
        return new ConstantWeapon(this, item);
    }
    
    public override Behavior CreateInstance(ConsumableItemEffect item)
    {
        return new ConstantWeapon(this, item);
    }

    // The one formula of a beam's damage per second at a range (see InstantWeaponData.RangeDamagePerSecond).
    internal static float RangeDamagePerSecond(float damage, float rangeFactor) => damage * rangeFactor;

    public override float RatedRangeDamagePerSecond(float range) =>
        RangeDamagePerSecond(Damage.Max, RatedRangeFactor(range));
}

public class ConstantWeapon : Weapon, IProgressBehavior, IEventBehavior, IPowerConsumer
{
    private ConstantWeaponData _data;
    private int _ammo;
    private float _ammoInterval;
    private float _reload;
    private bool _reloading;
    // Cut 4 (docs/fire-control-cut.md): accumulates while firing; rolled off every time it reaches
    // GameplaySettings.BeamResolveInterval, through FireControl.Fire/Step exactly like a discrete shot.
    private float _beamTimer;
    
    public override int Ammo
    {
        get => _ammo;
    }
    public override bool HasMagazine => _data.MagazineSize > 1;
    
    public float Progress
    {
        get { return saturate(_reload); }
    }
    
    public override float DamagePerSecond => Damage;
    public override float RangeDamagePerSecond(float range)
    {
        return ConstantWeaponData.RangeDamagePerSecond(Damage, RangeFactor(range));
    }

    public event Action OnReloadBegin;
    public event Action OnReloadComplete;
    public event Action OnStartFiring;
    public event Action OnStopFiring;
    // Cut 4 (docs/fire-control-cut.md): carries the ShotId each beam roll's FireControl.Fire assigned, the
    // same handle InstantWeapon.OnFire gives discrete shots. No presentation binds to it yet -- kept for a
    // future pass, same as Laser.ShotId.
    public event Action<int> OnBeamShot;

    public void ResetEvents()
    {
        OnReloadBegin = null;
        OnReloadComplete = null;
        OnStartFiring = null;
        OnStopFiring = null;
        OnBeamShot = null;
    }

    public ConstantWeapon(ConstantWeaponData data, EquippedItem item) : base(data, item)
    {
        _data = data;
        _ammo = _data.MagazineSize > 1 ? _data.MagazineSize : 0;
    }

    public ConstantWeapon(ConstantWeaponData data, ConsumableItemEffect item) : base(data, item)
    {
        _data = data;
        _ammo = _data.MagazineSize > 1 ? _data.MagazineSize : 0;
    }

    // Cut 3 (docs/stats-and-power-cut.md): the request the bus needs before Execute runs -- what continuing to
    // fire this tick would cost, or nothing when not firing or safed. _firing is set externally (Activate/
    // Deactivate) before Entity.Update calls PowerBus.Step, so it is already current when this runs.
    //
    // Nominal-request ruling (docs/stats-and-power-cut.md, operator ruling 2026-09-19): Energy is a registered
    // request field (StatValidation.PowerRequestFields) -- read nominally, same reasoning as every other
    // IPowerConsumer in this cut. Damage (the field Cut 7 curves) is a separate stat base.Execute reads with the
    // real Evaluate.
    // Cut 5 (docs/fire-control-cut.md, 5.3, Soul finding 9): StanceAllowsFire alone let a side-mounted beam
    // fire forward -- ArcAllowsFire joins it here, matching InstantWeapon.cs's player arc gate (Q2: manual and
    // programmatic are one truth, and a continuous weapon is no exception).
    // Operator ruling 2026-09-30: a refused round is free, and a beam is a stream of rounds, so a fused beam whose
    // arming distance exceeds its Range fires nothing and draws nothing -- no power, ammo, wear, heat or
    // visibility. FireControl.Refuses is the one arming test; it reads the Range Execute last refreshed, the same
    // one-tick lag every PowerRequest reads its stats with.
    private bool MayFire => StanceAllowsFire && ArcAllowsFire && !FireControl.Refuses(this, Entity);

    private bool HasAmmoToFire()
    {
        if (!_data.AmmoType.IsSet()) return true;
        if (_reloading) return false;
        if (!(_data.AmmoInterval > 0f) || !float.IsFinite(_data.AmmoInterval)) return false;
        if (_ammoInterval > 0f) return true;
        if (_data.MagazineSize > 1 && _ammo > 0) return true;
        return Entity.CountItemsInCargo(_data.AmmoType.Key) > 0;
    }

    public float PowerRequest(float dt) => _firing && !_reloading && MayFire && HasAmmoToFire() ? EvaluateNominalPower(_data.Energy) * dt : 0f;

    // Cut 5 (docs/stats-and-power-cut.md §1.3, PowerTiers.cs): Low -- offense, same as InstantWeapon.
    public int DefaultPowerTier => PowerTiers.Low;

    private void StopFiring()
    {
        if (!_firing) return;
        _firing = false;
        OnStopFiring?.Invoke();
    }

    public override bool Execute(float dt)
    {
        base.Execute(dt);
        if (_reloading)
        {
            var reloadTime = _data.ReloadTime;
            if (!(reloadTime > 0f) || !float.IsFinite(reloadTime))
            {
                _reload = 0f;
                _reloading = false;
                _ammo = _data.MagazineSize;
                OnReloadComplete?.Invoke();
            }
            else
            {
                _reload -= dt / reloadTime;
                if (_reload <= 0f)
                {
                    _reload = 0f;
                    _reloading = false;
                    _ammo = _data.MagazineSize;
                    OnReloadComplete?.Invoke();
                }
            }
        }

        if (_firing && (!MayFire || _reloading))
        {
            // Safed: shooter has a target and hasn't declared hostility toward it, or the target no longer
            // bears (5.3: a beam obeys its arc exactly as InstantWeapon's trigger does), or a fused round is
            // refused, or the weapon is reloading.
            StopFiring();
            return false;
        }
        if (_firing)
        {
            // Cut 7 (docs/stats-and-power-target.md): base.Execute(dt) above already re-read Damage through
            // Evaluate(_data.Damage), so a Damage stat carrying a PowerSupply term already fires this tick for
            // less under a partial grant -- the weapon no longer safes itself off (the "flicking off gear" bug
            // the ruling names) just because the grant fell short of 1. Only true zero supply still stops it.
            if (Item != null && Item.PowerSupply <= 1e-4f)
            {
                StopFiring();
                return false;
            }
            if (_data.AmmoType.IsSet())
            {
                var ammoInterval = _data.AmmoInterval;
                if (!(ammoInterval > 0f) || !float.IsFinite(ammoInterval))
                {
                    _ammoInterval = 0f;
                    StopFiring();
                    return false;
                }

                _ammoInterval -= dt / ammoInterval;
                // An interval shorter than the step spends every round it spans.
                // Never advance _ammoInterval before payment succeeds, and never skip firing on a paid tick.
                while (_ammoInterval < 0f)
                {
                    if (_data.MagazineSize > 1 && _ammo > 0)
                    {
                        _ammo--;
                        _ammoInterval += 1f;
                    }
                    else
                    {
                        var cargo = Entity.FindItemInCargo(_data.AmmoType.Key);
                        if (cargo != null &&
                            cargo.ItemsOfType.TryGetValue(_data.AmmoType.Key, out var items) &&
                            items.Count > 0 &&
                            items[0] is SimpleCommodity simpleCommodity)
                        {
                            cargo.Remove(simpleCommodity, 1);
                            if (_data.MagazineSize > 1)
                            {
                                _ammoInterval = 0f;
                                _reloading = true;
                                _reload = 1f;
                                OnReloadBegin?.Invoke();

                                StopFiring();
                                return false;
                            }
                            _ammoInterval += 1f;
                        }
                        else
                        {
                            _ammoInterval = 0f;
                            StopFiring();
                            return false;
                        }
                    }
                }
            }

            CauseWearDamage(dt);
            AddHeat(Evaluate(_data.Heat) * dt);
            Entity.SetSignature(this, Spectrum.Band(SpectralBand.Flash, Evaluate(_data.Visibility)), Item);

            // Cut 4 (docs/fire-control-cut.md): a beam is a sequence of rolls, not a continuous truth -- one
            // FireControl.Fire per BeamResolveInterval, for that interval's worth of Damage, through the same
            // freeze-and-queue path a discrete shot uses (a beam's authored Velocity is 0, so the flight
            // commits and resolves in this same tick, R4's short-flight degradation).
            var interval = Entity.ItemManager.GameplaySettings.BeamResolveInterval;
            if (!(interval > 0f) || !float.IsFinite(interval))
            {
                if (dt > 0f && float.IsFinite(dt))
                {
                    var shotId = FireControl.Fire(this, Item, Entity, Damage * dt);
                    OnBeamShot?.Invoke(shotId);
                }
            }
            else
            {
                _beamTimer += dt;
                while (_beamTimer >= interval)
                {
                    _beamTimer -= interval;
                    // FireControl.Fire must run whether or not anything is listening: `OnBeamShot?.Invoke(FireControl.Fire(...))`
                    // looks equivalent but is not -- C#'s null-conditional short-circuits the whole expression,
                    // argument included, when OnBeamShot has no subscriber (true today, R9's "no design uses it
                    // yet"), so the roll would silently never happen. Evaluate it into a local first.
                    var shotId = FireControl.Fire(this, Item, Entity, Damage * interval);
                    OnBeamShot?.Invoke(shotId);
                }
            }
        }
        return true;
    }

    internal override void Activate()
    {
        // A refused or empty beam never starts (operator ruling 2026-09-30): OnStartFiring drives the beam's visuals and
        // audio, so starting it only for Execute to stop it a tick later would flash a beam that fires nothing.
        if (!_firing && !_reloading && !FireControl.Refuses(this, Entity) && HasAmmoToFire())
        {
            _firing = true;
            OnStartFiring?.Invoke();
        }
    }

    internal override void Deactivate()
    {
        StopFiring();
    }
}