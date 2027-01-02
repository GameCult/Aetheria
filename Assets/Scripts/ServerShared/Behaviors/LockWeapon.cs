using System;
using System.Collections;
using System.Collections.Generic;
using MessagePack;
using Newtonsoft.Json;
using CultMath;
using static CultMath.math;

[Inspectable, MessagePackObject, JsonObject(MemberSerialization.OptIn), RuntimeInspectable]
public class LockWeaponData : InstantWeaponData
{
    [Inspectable, JsonProperty("speed"), Key(21), RuntimeInspectable]
    public PerformanceStat LockSpeed = new PerformanceStat();

    [Inspectable, JsonProperty("sensorImpact"), Key(22)]
    public PerformanceStat SensorImpact = new PerformanceStat();

    [Inspectable, JsonProperty("threshold"), Key(23), RuntimeInspectable]
    public PerformanceStat LockAngle = new PerformanceStat();

    [Inspectable, JsonProperty("directionImpact"), Key(24)]
    public PerformanceStat DirectionImpact = new PerformanceStat();

    [Inspectable, JsonProperty("decay"), Key(25)]
    public PerformanceStat Decay = new PerformanceStat();

    // The ratio of how far this lock sees to how far others hear it (ruling sensor-stat-set); a design without it
    // reads as 1.
    [Inspectable, JsonProperty("interceptFactor"), Key(34)]
    public PerformanceStat InterceptFactor;
    
    public override Behavior CreateInstance(EquippedItem item)
    {
        return new LockWeapon(this, item);
    }
    public override Behavior CreateInstance(ConsumableItemEffect item)
    {
        return new LockWeapon(this, item);
    }
}

public class LockWeapon : InstantWeapon
{
    private LockWeaponData _data;
    private float _lock;
    private bool _locking;
    private bool _wasLocked;
    private Entity _target;

    public event Action OnLocked;
    public event Action OnBeginLocking;
    public event Action OnLockLost;

    public override void ResetEvents()
    {
        base.ResetEvents();
        OnLocked = null;
        OnBeginLocking = null;
        OnLockLost = null;
    }

    internal void ResetLock()
    {
        _lock = 0f;
        _locking = false;
        _wasLocked = false;
        _target = null;
    }

    public float LockSpeed { get; private set; }
    public float SensorImpact { get; private set; }
    public float LockAngle { get; private set; }
    public float DirectionImpact { get; private set; }
    public float Decay { get; private set; }
    public float InterceptFactor => _data.InterceptFactor == null ? 1f : Evaluate(_data.InterceptFactor);

    public override float Progress => saturate(_cooldown > 0 ? _cooldown : _lock);

    public override bool CanFire => base.CanFire && FireControl.Designated(this, Entity, Entity.Target.Value, out _);

    public float Lock
    {
        get => saturate(_lock);
    }

    // Cut 3 (docs/fire-control-cut.md): the same threshold CanFire above already gates firing on, exposed so
    // FireControl.HitProbability can zero an unlocked LockWeapon's probability for AI/HUD decisions made
    // before a shot is ever attempted.
    public bool IsLocked => _lock > .99f;

    // Q12 A: a launcher cannot mine.
    public override bool CanMine => false;


    public LockWeapon(LockWeaponData data, EquippedItem item) : base(data, item)
    {
        _data = data;
    }
    public LockWeapon(LockWeaponData data, ConsumableItemEffect item) : base(data, item)
    {
        _data = data;
    }

    public override bool Execute(float dt)
    {
        // Refresh MinRange/Range/stats before lock evaluation so Emit and CanFire read current-tick stats.
        UpdateStats();

        // Mining Cut 3 (Q12 A): lock builds on an entity only. A chunk target reads as no target here, so a
        // launcher never locks a rock.
        var target = Entity.Target.Value.Entity;
        if (_target != target)
        {
            if (_locking || _wasLocked || _lock > 0f)
            {
                _lock = 0;
                _locking = false;
                _wasLocked = false;
                OnLockLost?.Invoke();
            }
            else
            {
                _lock = 0;
            }
            _target = target;
        }

        if (target != null && Entity.IsHostileTo(target))
        {
            LockSpeed = Evaluate(_data.LockSpeed);
            SensorImpact = Evaluate(_data.SensorImpact);
            LockAngle = Evaluate(_data.LockAngle);
            DirectionImpact = Evaluate(_data.DirectionImpact);
            Decay = Evaluate(_data.Decay);

            var safeLockSpeed = float.IsFinite(LockSpeed) ? max(0f, LockSpeed) : 0f;
            var safeSensorImpact = float.IsFinite(SensorImpact) ? max(0f, SensorImpact) : 0f;
            var safeDirectionImpact = float.IsFinite(DirectionImpact) ? max(0f, DirectionImpact) : 0f;
            var safeDecay = float.IsFinite(Decay) ? max(0f, Decay) : 0f;
            var safeDt = dt > 0f && float.IsFinite(dt) ? dt : 0f;

            var toTarget = target.Position - Entity.Position;
            var toTargetLenSq = lengthsq(toTarget);
            var aimLenSq = lengthsq(Entity.Aim);
            var degrees = toTargetLenSq < 1e-6f
                ? 0f
                : aimLenSq < 1e-6f
                    ? 180f
                    : acos(clamp(dot(toTarget / sqrt(toTargetLenSq), Entity.Aim / sqrt(aimLenSq)), -1f, 1f)) * 57.2958f;
            if (degrees < LockAngle && Entity.EntityInfoGathered.TryGetValue(target, out var info))
            {
                var directionBase = saturate(1f - unlerp(0f, 90f, degrees));
                var safeInfo = float.IsFinite(info) ? saturate(info) : 0f;
                var deltaLock = pow(directionBase, safeDirectionImpact) * safeDt * safeLockSpeed * pow(safeInfo, safeSensorImpact);
                if (float.IsFinite(deltaLock))
                    _lock = saturate(_lock + deltaLock);
                target.ReceivePaint(Entity, Item, PaintMode.Track, Lock);
                var interceptFactor = InterceptFactor;
                if (interceptFactor > 0f && float.IsFinite(interceptFactor))
                    Entity.Emit(Item, Range / interceptFactor);
                if (!_locking && _lock > 0f)
                {
                    _locking = true;
                    OnBeginLocking?.Invoke();
                }
                if (!_wasLocked && IsLocked)
                {
                    _wasLocked = true;
                    OnLocked?.Invoke();
                }
            }
            else
            {
                _lock = saturate(_lock - safeDt * safeDecay);
                if (_wasLocked && !IsLocked)
                {
                    _wasLocked = false;
                    _locking = false;
                    OnLockLost?.Invoke();
                }
                else if (_locking && _lock <= 0f)
                {
                    _locking = false;
                    OnLockLost?.Invoke();
                }
            }
        }
        else if (_locking || _wasLocked || _lock > 0f)
        {
            _lock = 0;
            _locking = false;
            _wasLocked = false;
            OnLockLost?.Invoke();
        }

        return base.Execute(dt);
    }
}
