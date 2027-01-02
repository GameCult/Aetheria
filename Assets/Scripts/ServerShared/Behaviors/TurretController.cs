/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using MessagePack;
using Newtonsoft.Json;
using UniRx;
using CultMath;
using static CultMath.math;
using float3 = CultMath.float3;

[MessagePackObject, JsonObject(MemberSerialization.OptIn), RuntimeInspectable]
public class TurretControllerData : BehaviorData
{
    public override Behavior CreateInstance(EquippedItem item)
    {
        return new TurretController(this, item);
    }
    public override Behavior CreateInstance(ConsumableItemEffect item)
    {
        return new TurretController(this, item);
    }
}

public class TurretController : Behavior, IInitializableBehavior
{
    private TurretControllerData _data;
    private readonly List<Weapon> _weapons = new List<Weapon>();

    public TurretController(TurretControllerData data, EquippedItem item) : base(data, item)
    {
        _data = data;
    }

    public TurretController(TurretControllerData data, ConsumableItemEffect item) : base(data, item)
    {
        _data = data;
    }

    private void SyncWeapons()
    {
        _weapons.Clear();
        if (Entity?.Weapons != null)
            _weapons.AddRange(Entity.Weapons);
    }

    public void Initialize()
    {
        SyncWeapons();
    }

    public override bool Execute(float dt)
    {
        SyncWeapons();
        // Mining Cut 3: a turret engages entities only; it never picks a chunk, and reads one as no target.
        var target = Entity.Target.Value.Entity;
        if (target != null)
        {
            Weapon leadWeapon = null;
            foreach (var weapon in _weapons)
            {
                if (weapon.Item != null &&
                    (!weapon.Item.Enabled.Value ||
                     weapon.Item.EquippableItem.IsDestroyed ||
                     (weapon.Item.DurabilityOnline.Value && !weapon.Item.Active.Value) ||
                     (!weapon.Item.DurabilityOnline.Value &&
                      !(weapon.Item.Data.Performance(weapon.Item.Temperature) > Entity.Settings.ShutdownPerformance ||
                        (Entity.OverrideShutdown && weapon.Item.EquippableItem.OverrideShutdown)))))
                    continue;
                var liveVel = weapon.Evaluate(weapon.WeaponData.Velocity);
                if (float.IsFinite(liveVel) && abs(weapon.Velocity - liveVel) > 1e-4f)
                    weapon.Rate();
                if (weapon.Velocity > .01f)
                    leadWeapon = weapon;
            }

            var aimDir = target.Position - Entity.Position;
            if (leadWeapon != null)
            {
                var predictedPosition = FireControl.PredictedIntercept(leadWeapon, Entity, target);
                predictedPosition.y = target.RideHeight(predictedPosition.xz);
                aimDir = predictedPosition - Entity.Position;
            }
            var aimLenSq = lengthsq(aimDir);
            if (aimLenSq > 1e-6f)
                Entity.Aim = aimDir / sqrt(aimLenSq);

            foreach (var x in _weapons)
            {
                // The same per-weapon decision Combat.cs makes; the range test is part of it (a shot out of range
                // is not designated and prices at zero).
                if (FireControl.AgentFires(x, Entity, target, Entity.ItemManager.GameplaySettings.AgentMinHitProbability))
                {
                    x.Activate();
                }
                else if (x.Firing)
                    x.Deactivate();
            }
        }
        else
        {
            foreach (var x in _weapons)
            {
                if (x.Firing)
                    x.Deactivate();
            }
            Entity.SetTarget(Entity.VisibleEnemies.FirstOrDefault(e => e is Ship));
        }
        return true;
    }
}