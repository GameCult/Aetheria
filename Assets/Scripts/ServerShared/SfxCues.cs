/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using CultMath;
using UniRx;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

// Engine-free typed SFX cue taxonomy and Zone observer.
// Simulation entities, zones, weapons, and behaviors remain sole owners of world truths;
// ZoneSfxObserver translates existing observables and state edges into typed SfxEvent values
// strictly in domain terms, free of any engine or asset-path references.
//
// Explicit codebase gaps (no phantom cues invented):
// - Aetheria has no fuel/refuel mechanic (StationServices owns only Buy, Sell, and Repair).
// - Aetheria has no pilot eject mechanic (Entity.Death is terminal).
// - Aetheria has no interactive sector route-plotting UI (SectorMap only highlights Galaxy.ExitPath).

public enum SfxChannel
{
    Effects,
    Ui,
    Alerts,
    Ambience
}

public enum SfxCue
{
    // Combat / Weapons
    WeaponFireLaserPulse,
    WeaponFireRailgun,
    WeaponFireAutocannon,
    WeaponFireLightningArc,
    WeaponFireParticleJet,
    WeaponFireMissile,
    WeaponFireMicroMissile,
    WeaponFireSplitMissile,
    WeaponLayMine,
    WeaponChargeStart,
    WeaponChargeReady,
    WeaponChargeStop,
    WeaponChargeFailed,
    WeaponBeamStart,
    WeaponBeamStop,
    WeaponBeamTick,
    WeaponReloadStart,
    WeaponReloadComplete,
    WeaponCooldownReady,
    ImpactHitscan,
    ImpactProjectile,
    ImpactBlast,
    MineDetonate,

    // Defense / Damage
    ShieldAbsorb,
    ShieldBreak,
    ShieldRestore,
    ShieldToggleOn,
    ShieldToggleOff,
    ShieldToggleFail,
    ArmorHitOuter,
    ArmorHitInner,
    ArmorHitPetal,
    ArmorDepleted,
    ItemDamaged,
    ItemDestroyed,
    WeaponDestroyed,
    ShipDestroyed,

    // Flight / World / Cargo / Mining
    DockSuccess,
    DockFail,
    UndockSuccess,
    UndockFail,
    WormholeEnter,
    WormholeExit,
    JumpGateLocked,
    JumpGateInteractFail,
    TractorGrabStart,
    TractorGrabPull,
    TractorGrabComplete,
    TractorGrabCancel,
    PickupCollected,
    CargoTransferComplete,
    MiningRockHit,
    OreExtracted,
    HullCollision,

    // Sensors / Electronic Warfare
    ContactDetected,
    ContactLost,
    RadarPingStart,
    RadarPingReturn,
    LockOnBegin,
    LockOnAcquired,
    LockOnLost,
    IncomingSearchPaint,
    IncomingLockWarning,
    IncomingScanAlert,

    // Thermal / Power / Consumables / Run State
    OverheatWarning,
    ItemOverheatShutdown,
    ThermalRecovery,
    HypothermiaWarning,
    HeatsinksToggleOn,
    HeatsinksToggleOff,
    OverrideShutdownOn,
    OverrideShutdownOff,
    PowerBrownout,
    PowerRestored,
    CapacitorLow,
    ConsumableActivated,
    ConsumableExpired,
    ConsumableFailed,
    RunStart,
    RunVictory,
    RunDefeat,
    ObjectiveComplete,
    TacticalViewEnter,
    TacticalViewExit,

    // UI / Inventory / Sector / Station
    UiHover,
    UiClick,
    UiToggleOn,
    UiToggleOff,
    UiSliderTick,
    UiIncrement,
    UiDropdownOpen,
    UiDropdownSelect,
    UiMenuOpen,
    UiMenuClose,
    UiTabSwitch,
    UiConfirmOpen,
    UiConfirmAccept,
    UiConfirmCancel,
    UiContextOpen,
    UiContextSelect,
    InventoryPickup,
    InventoryEquip,
    InventoryUnequip,
    InventoryDrop,
    InventoryInvalidDrop,
    InventoryFaceToggleFront,
    InventoryFaceToggleBack,
    InventoryThermalToggle,
    InventoryWeaponGroupAssign,
    InventoryRename,
    SectorZoneSelect,
    StationBuy,
    StationSell,
    StationSellOre,
    StationRepair,
    StationTransactionFail
}

public readonly struct SfxEvent
{
    public readonly SfxCue Cue;
    public readonly SfxChannel Channel;
    public readonly float3 Position;
    public readonly float Intensity;
    public readonly DamageType? DamageType;
    public readonly WeaponType? WeaponType;
    public readonly int PartIndex;
    public readonly PartFace PartFace;
    public readonly Entity Subject;

    public SfxEvent(
        SfxCue cue,
        SfxChannel channel = SfxChannel.Effects,
        float3 position = default,
        float intensity = 1f,
        DamageType? damageType = null,
        WeaponType? weaponType = null,
        int partIndex = -1,
        PartFace partFace = PartFace.Outer,
        Entity subject = null)
    {
        Cue = cue;
        Channel = channel;
        Position = position;
        Intensity = intensity;
        DamageType = damageType;
        WeaponType = weaponType;
        PartIndex = partIndex;
        PartFace = partFace;
        Subject = subject;
    }
}

public readonly struct FlightSfxState
{
    public readonly float ThrustIntensity;
    public readonly float RcsIntensity;
    public readonly float WormholeWarp;
    public readonly bool MiningActive;
    public readonly bool TractorActive;

    public FlightSfxState(
        float thrustIntensity,
        float rcsIntensity,
        float wormholeWarp,
        bool miningActive,
        bool tractorActive)
    {
        ThrustIntensity = thrustIntensity;
        RcsIntensity = rcsIntensity;
        WormholeWarp = wormholeWarp;
        MiningActive = miningActive;
        TractorActive = tractorActive;
    }
}

public interface ISfxSink
{
    void Emit(in SfxEvent sfx);
    void UpdateFlight(in FlightSfxState state);
}

// Default silent sink that records per-cue counts with zero logging spam and zero static globals.
public sealed class CountingNullSfxSink : ISfxSink
{
    private readonly ConcurrentDictionary<SfxCue, int> _counts = new ConcurrentDictionary<SfxCue, int>();

    public IReadOnlyDictionary<SfxCue, int> Counts => _counts;
    public FlightSfxState LastFlightState { get; private set; }

    public void Emit(in SfxEvent sfx)
    {
        _counts.AddOrUpdate(sfx.Cue, 1, (_, current) => current + 1);
    }

    public void UpdateFlight(in FlightSfxState state)
    {
        LastFlightState = state;
    }

    public void Reset()
    {
        _counts.Clear();
        LastFlightState = default;
    }
}

// Forwarding sink that delegates dynamically to whichever ISfxSink is currently active.
public sealed class DelegatingSfxSink : ISfxSink
{
    private readonly Func<ISfxSink> _getSink;

    public DelegatingSfxSink(Func<ISfxSink> getSink)
    {
        _getSink = getSink ?? throw new ArgumentNullException(nameof(getSink));
    }

    public void Emit(in SfxEvent sfx) => _getSink()?.Emit(in sfx);
    public void UpdateFlight(in FlightSfxState state) => _getSink()?.UpdateFlight(in state);
}

public sealed class ZoneSfxObserver : IDisposable
{
    private const float CapacitorLowThreshold = 0.2f;
    private const float CapacitorRecoveryThreshold = 0.3f;
    private const float ContactCooldownSeconds = 0.25f;
    private const float MinContactClosingSpeed = 1f;
    private const float FullContactClosingSpeed = 25f;

    private readonly struct ContactPair : IEquatable<ContactPair>
    {
        public readonly Entity First;
        public readonly Entity Second;

        public ContactPair(Entity a, Entity b)
        {
            if (RuntimeHelpers.GetHashCode(a) <= RuntimeHelpers.GetHashCode(b))
            {
                First = a;
                Second = b;
            }
            else
            {
                First = b;
                Second = a;
            }
        }

        public bool Equals(ContactPair other) =>
            (ReferenceEquals(First, other.First) && ReferenceEquals(Second, other.Second)) ||
            (ReferenceEquals(First, other.Second) && ReferenceEquals(Second, other.First));

        public override bool Equals(object obj) => obj is ContactPair other && Equals(other);

        public override int GetHashCode() =>
            RuntimeHelpers.GetHashCode(First) ^ RuntimeHelpers.GetHashCode(Second);
    }

    private readonly Zone _zone;
    private readonly ISfxSink _sink;
    private readonly Func<Entity> _getListener;
    private readonly Func<Entity, bool> _canHearWorldEntity;
    private readonly CompositeDisposable _zoneSubs = new CompositeDisposable();
    private readonly Dictionary<Entity, List<Action>> _entityDetachActions = new Dictionary<Entity, List<Action>>();
    private readonly Dictionary<Entity, IDisposable> _dockSubs = new Dictionary<Entity, IDisposable>();
    private readonly HashSet<Entity> _lostVisibleThisTick = new HashSet<Entity>();
    private readonly HashSet<ChunkId> _visibleChunksThisTick = new HashSet<ChunkId>();
    private readonly Dictionary<ContactPair, double> _contactCooldowns = new Dictionary<ContactPair, double>();
    private readonly List<ContactPair> _staleContactPairs = new List<ContactPair>();

    private bool _disposed;
    private bool _paused;
    private double _lostVisibleTime = double.NaN;
    private Entity _lostVisibleListener;
    private double _visibleChunksTime = double.NaN;
    private Entity _visibleChunksListener;
    private Entity _contactCooldownsListener;

    // Listener edge-tracking state (derived from existing owners on SampleState).
    private Entity _trackedListener;
    private bool _prevHeatsinksEnabled;
    private bool _prevOverrideShutdown;
    private bool _prevBrownout;
    private bool _prevCapacitorLow;
    private bool _prevSearchPaint;
    private bool _prevTrackPaint;
    private bool _prevScanPaint;
    private bool _prevExitOpen;
    private bool _prevWormholeEntering;
    private bool _prevWormholeExiting;
    private bool _pingActive;
    private bool _pingReturnEmitted;
    private double _pingEndTime = double.NegativeInfinity;
    private int _prevPingReturnCount;

    public FlightSfxState CurrentFlightState { get; private set; }
    public bool IsPaused => _paused;

    public void SetPaused(bool paused)
    {
        if (_disposed) return;
        _paused = paused;
        if (paused)
            ZeroFlightState();
    }

    private void ZeroFlightState()
    {
        CurrentFlightState = default;
        _sink.UpdateFlight(CurrentFlightState);
    }

    private bool IsActiveFlightListener(Entity listener) =>
        listener != null
        && listener.Active
        && listener.Parent == null
        && ReferenceEquals(listener.Zone, _zone)
        && _entityDetachActions.ContainsKey(listener);

    public ZoneSfxObserver(
        Zone zone,
        ISfxSink sink,
        Func<Entity> getListener,
        Func<Entity, bool> canHearWorldEntity = null)
    {
        _zone = zone ?? throw new ArgumentNullException(nameof(zone));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _getListener = getListener;
        _canHearWorldEntity = canHearWorldEntity ?? DefaultCanHear;

        _prevExitOpen = RunGoal.ExitOpen(_zone);
        SyncListenerBaseline(_getListener?.Invoke());

        var zoneEntities = _zone.Entities;
        for (var i = 0; i < zoneEntities.Count; i++)
            AttachEntity(zoneEntities[i]);

        _zoneSubs.Add(_zone.Entities.ObserveAdd().Subscribe(add => AttachEntity(add.Value)));
        _zoneSubs.Add(_zone.Entities.ObserveRemove().Subscribe(remove => DetachEntity(remove.Value)));

        _zoneSubs.Add(_zone.ShotResolved.Subscribe(OnShotResolved));
        _zoneSubs.Add(_zone.ChunkCapabilities.Absorb.Subscribe(OnChunkAbsorb));
        _zoneSubs.Add(_zone.BlastDetonated.Subscribe(OnBlastDetonated));
        _zoneSubs.Add(_zone.Contacted.Subscribe(OnContacted));
        _zoneSubs.Add(_zone.CargoGained.Subscribe(OnCargoGained));
        _zoneSubs.Add(_zone.CargoTransferred.Subscribe(OnCargoTransferred));
    }

    private Entity Listener => _getListener?.Invoke();

    private bool DefaultCanHear(Entity entity)
    {
        if (entity == null) return false;
        var listener = Listener;
        return listener == null || ReferenceEquals(entity, listener) || listener.VisibleEntities.Contains(entity);
    }

    private bool CanHear(Entity entity)
    {
        if (entity == null) return false;
        var listener = Listener;
        if (listener != null && ReferenceEquals(entity, listener)) return true;
        return _canHearWorldEntity(entity);
    }

    private void RecordLostVisible(Entity entity)
    {
        if (entity == null) return;
        var listener = Listener;
        if (_lostVisibleTime != _zone.ExactTime || !ReferenceEquals(_lostVisibleListener, listener))
        {
            _lostVisibleThisTick.Clear();
            _lostVisibleTime = _zone.ExactTime;
            _lostVisibleListener = listener;
        }
        _lostVisibleThisTick.Add(entity);
    }

    private bool WasLostVisibleThisTick(Entity entity)
    {
        if (entity == null) return false;
        var listener = Listener;
        if (_lostVisibleTime != _zone.ExactTime || !ReferenceEquals(_lostVisibleListener, listener))
        {
            _lostVisibleThisTick.Clear();
            _lostVisibleTime = _zone.ExactTime;
            _lostVisibleListener = listener;
            return false;
        }
        return _lostVisibleThisTick.Contains(entity);
    }

    private bool CanHearOrRecentlyLost(Entity entity) =>
        entity != null && (CanHear(entity) || WasLostVisibleThisTick(entity));

    private void RecordVisibleChunk(ChunkId chunk)
    {
        var listener = Listener;
        if (_visibleChunksTime != _zone.ExactTime || !ReferenceEquals(_visibleChunksListener, listener))
        {
            _visibleChunksThisTick.Clear();
            _visibleChunksTime = _zone.ExactTime;
            _visibleChunksListener = listener;
        }
        _visibleChunksThisTick.Add(chunk);
    }

    private bool WasChunkVisibleThisTick(ChunkId chunk)
    {
        var listener = Listener;
        if (_visibleChunksTime != _zone.ExactTime || !ReferenceEquals(_visibleChunksListener, listener))
        {
            _visibleChunksThisTick.Clear();
            _visibleChunksTime = _zone.ExactTime;
            _visibleChunksListener = listener;
            return false;
        }
        return _visibleChunksThisTick.Contains(chunk);
    }

    private void DisposeDockSub(Entity entity)
    {
        if (entity == null) return;
        if (_dockSubs.TryGetValue(entity, out var dockSub))
        {
            dockSub.Dispose();
            _dockSubs.Remove(entity);
        }
    }

    private bool IsListener(Entity entity)
    {
        var listener = Listener;
        return listener != null && ReferenceEquals(entity, listener);
    }

    private void Emit(
        SfxCue cue,
        SfxChannel channel = SfxChannel.Effects,
        float3 position = default,
        float intensity = 1f,
        DamageType? damageType = null,
        WeaponType? weaponType = null,
        int partIndex = -1,
        PartFace partFace = PartFace.Outer,
        Entity subject = null)
    {
        if (_disposed) return;
        var sfx = new SfxEvent(cue, channel, position, intensity, damageType, weaponType, partIndex, partFace, subject);
        _sink.Emit(in sfx);
    }

    private void SyncListenerBaseline(Entity listener)
    {
        _trackedListener = listener;
        _lostVisibleThisTick.Clear();
        _lostVisibleListener = listener;
        _visibleChunksThisTick.Clear();
        _visibleChunksListener = listener;
        _contactCooldowns.Clear();
        _contactCooldownsListener = listener;
        if (listener == null)
        {
            _prevHeatsinksEnabled = true;
            _prevOverrideShutdown = false;
            _prevBrownout = false;
            _prevCapacitorLow = false;
            _prevSearchPaint = false;
            _prevTrackPaint = false;
            _prevScanPaint = false;
            _prevWormholeEntering = false;
            _prevWormholeExiting = false;
            _pingActive = false;
            _pingReturnEmitted = false;
            _prevPingReturnCount = 0;
            return;
        }

        _prevHeatsinksEnabled = listener.HeatsinksEnabled;
        _prevOverrideShutdown = listener.OverrideShutdown;
        _prevBrownout = IsBrownout(listener);
        _prevCapacitorLow = ComputeCapacitorRatio(listener, out var hasCap) < CapacitorLowThreshold && hasCap;
        ReadPaints(listener, out _prevSearchPaint, out _prevTrackPaint, out _prevScanPaint);
        _prevWormholeEntering = false;
        _prevWormholeExiting = false;
        _pingActive = false;
        _pingReturnEmitted = false;
        _prevPingReturnCount = listener.PingReturns.Count;
    }

    private void AttachEntity(Entity entity)
    {
        if (entity == null || _entityDetachActions.ContainsKey(entity)) return;

        var detach = new List<Action>();
        _entityDetachActions[entity] = detach;

        // Weapons
        foreach (var weapon in entity.Weapons)
        {
            var capturedWeapon = weapon;
            var weaponData = capturedWeapon.Item?.Data as WeaponItemData;
            var weaponType = weaponData?.WeaponType;
            var damageType = capturedWeapon.WeaponData?.DamageType;

            if (capturedWeapon is InstantWeapon instant)
            {
                Action<int> onFire = _ =>
                {
                    if (!CanHear(entity)) return;
                    var cue = ClassifyWeaponFire(capturedWeapon, weaponType);
                    Emit(cue, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onReloadBegin = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponReloadStart, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onReloadComplete = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponReloadComplete, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onCooldownComplete = () =>
                {
                    if (!IsListener(entity)) return;
                    Emit(SfxCue.WeaponCooldownReady, SfxChannel.Ui, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };

                instant.OnFire += onFire;
                instant.OnReloadBegin += onReloadBegin;
                instant.OnReloadComplete += onReloadComplete;
                instant.OnCooldownComplete += onCooldownComplete;
                detach.Add(() =>
                {
                    instant.OnFire -= onFire;
                    instant.OnReloadBegin -= onReloadBegin;
                    instant.OnReloadComplete -= onReloadComplete;
                    instant.OnCooldownComplete -= onCooldownComplete;
                });
            }

            if (capturedWeapon is ChargedWeapon charged)
            {
                Action onStart = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponChargeStart, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onReady = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponChargeReady, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onStop = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponChargeStop, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onFailed = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponChargeFailed, SfxChannel.Alerts, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };

                charged.OnStartCharging += onStart;
                charged.OnCharged += onReady;
                charged.OnStopCharging += onStop;
                charged.OnFailed += onFailed;
                detach.Add(() =>
                {
                    charged.OnStartCharging -= onStart;
                    charged.OnCharged -= onReady;
                    charged.OnStopCharging -= onStop;
                    charged.OnFailed -= onFailed;
                });
            }

            if (capturedWeapon is LockWeapon lockWeapon)
            {
                Action onBeginLock = () =>
                {
                    if (!IsListener(entity)) return;
                    Emit(SfxCue.LockOnBegin, SfxChannel.Alerts, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onLocked = () =>
                {
                    if (!IsListener(entity)) return;
                    Emit(SfxCue.LockOnAcquired, SfxChannel.Alerts, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onLockLost = () =>
                {
                    if (!IsListener(entity)) return;
                    Emit(SfxCue.LockOnLost, SfxChannel.Alerts, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };

                lockWeapon.OnBeginLocking += onBeginLock;
                lockWeapon.OnLocked += onLocked;
                lockWeapon.OnLockLost += onLockLost;
                detach.Add(() =>
                {
                    lockWeapon.OnBeginLocking -= onBeginLock;
                    lockWeapon.OnLocked -= onLocked;
                    lockWeapon.OnLockLost -= onLockLost;
                });
            }

            if (capturedWeapon is ConstantWeapon constant)
            {
                Action onStartFiring = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponBeamStart, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onStopFiring = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponBeamStop, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action<int> onBeamShot = _ =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponBeamTick, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onReloadBegin = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponReloadStart, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };
                Action onReloadComplete = () =>
                {
                    if (!CanHear(entity)) return;
                    Emit(SfxCue.WeaponReloadComplete, SfxChannel.Effects, entity.Position, 1f, damageType, weaponType, capturedWeapon.Item?.PartIndex ?? -1, PartFace.Outer, entity);
                };

                constant.OnStartFiring += onStartFiring;
                constant.OnStopFiring += onStopFiring;
                constant.OnBeamShot += onBeamShot;
                constant.OnReloadBegin += onReloadBegin;
                constant.OnReloadComplete += onReloadComplete;
                detach.Add(() =>
                {
                    constant.OnStartFiring -= onStartFiring;
                    constant.OnStopFiring -= onStopFiring;
                    constant.OnBeamShot -= onBeamShot;
                    constant.OnReloadBegin -= onReloadBegin;
                    constant.OnReloadComplete -= onReloadComplete;
                });
            }
        }

        // Shield
        if (entity.Shield != null)
        {
            var shield = entity.Shield;
            Action onBroken = () =>
            {
                if (!CanHear(entity)) return;
                Emit(SfxCue.ShieldBreak, SfxChannel.Effects, entity.Position, 1f, null, null, shield.Item?.PartIndex ?? -1, PartFace.Outer, entity);
            };
            Action onRestored = () =>
            {
                if (!CanHear(entity)) return;
                Emit(SfxCue.ShieldRestore, SfxChannel.Effects, entity.Position, 1f, null, null, shield.Item?.PartIndex ?? -1, PartFace.Outer, entity);
            };
            shield.OnBroken += onBroken;
            shield.OnRestored += onRestored;
            detach.Add(() =>
            {
                shield.OnBroken -= onBroken;
                shield.OnRestored -= onRestored;
            });

            if (shield.Item != null)
            {
                var sub = shield.Item.Enabled.Skip(1).Subscribe(enabled =>
                {
                    if (!CanHear(entity)) return;
                    Emit(enabled ? SfxCue.ShieldToggleOn : SfxCue.ShieldToggleOff, SfxChannel.Effects, entity.Position, 1f, null, null, shield.Item.PartIndex, PartFace.Outer, entity);
                });
                detach.Add(sub.Dispose);
            }
        }

        AddSub(detach, entity.ShieldToggleFailed.Subscribe(_ =>
        {
            if (!IsListener(entity)) return;
            Emit(SfxCue.ShieldToggleFail, SfxChannel.Alerts, entity.Position, 1f, subject: entity);
        }));

        // Capabilities: Shield absorb & Tractor grab
        AddSub(detach, entity.Capabilities.Absorb.Subscribe(absorb =>
        {
            if (absorb.Layer != AbsorbLayer.Shield || !CanHear(entity)) return;
            Emit(SfxCue.ShieldAbsorb, SfxChannel.Effects, absorb.Position, saturate(absorb.Magnitude / 25f), absorb.DamageType, subject: entity);
        }));

        AddSub(detach, entity.Capabilities.Grab.Subscribe(grab =>
        {
            if (!CanHear(entity)) return;
            SfxCue cue;
            switch (grab.Phase)
            {
                case GrabPhase.Started: cue = SfxCue.TractorGrabStart; break;
                case GrabPhase.Pull: cue = SfxCue.TractorGrabPull; break;
                case GrabPhase.Completed: cue = SfxCue.TractorGrabComplete; break;
                case GrabPhase.Cancelled: cue = SfxCue.TractorGrabCancel; break;
                default: return;
            }
            Emit(cue, SfxChannel.Effects, grab.TargetPosition, 1f, subject: entity);
        }));

        // Armor / Items / Death
        AddSub(detach, entity.PartArmorFaceDamage.Subscribe(hit =>
        {
            if (!CanHear(entity)) return;
            var cue = hit.partIndex > 0
                ? SfxCue.ArmorHitPetal
                : hit.face == PartFace.Inner ? SfxCue.ArmorHitInner : SfxCue.ArmorHitOuter;
            Emit(cue, SfxChannel.Effects, entity.Position, saturate(hit.damage / 20f), partIndex: hit.partIndex, partFace: hit.face, subject: entity);
        }));

        AddSub(detach, entity.PartArmorDepleted.Subscribe(dep =>
        {
            if (!CanHear(entity)) return;
            Emit(SfxCue.ArmorDepleted, SfxChannel.Effects, entity.Position, 1f, partIndex: dep.partIndex, partFace: dep.face, subject: entity);
        }));

        AddSub(detach, entity.ItemDamage.Subscribe(dmg =>
        {
            if (!CanHear(entity)) return;
            Emit(SfxCue.ItemDamaged, SfxChannel.Effects, entity.Position, saturate(dmg.damage / 15f), partIndex: dmg.item?.PartIndex ?? -1, subject: entity);
        }));

        AddSub(detach, entity.ItemDestroyed.Subscribe(item =>
        {
            if (!CanHear(entity)) return;
            Emit(SfxCue.ItemDestroyed, SfxChannel.Effects, entity.Position, 1f, partIndex: item?.PartIndex ?? -1, subject: entity);
        }));

        AddSub(detach, entity.WeaponDestroyed.Subscribe(weapon =>
        {
            if (!CanHear(entity)) return;
            var wd = weapon?.Item?.Data as WeaponItemData;
            Emit(SfxCue.WeaponDestroyed, SfxChannel.Alerts, entity.Position, 1f, weapon?.WeaponData?.DamageType, wd?.WeaponType, weapon?.Item?.PartIndex ?? -1, subject: entity);
        }));

        AddSub(detach, entity.Death.Subscribe(_ =>
        {
            DisposeDockSub(entity);
            if (!CanHearOrRecentlyLost(entity)) return;
            Emit(SfxCue.ShipDestroyed, SfxChannel.Effects, entity.Position, 1f, subject: entity);
        }));

        // Thermal shutdown / recovery per equipped item (listener only)
        foreach (var item in entity.Equipment)
        {
            var capturedItem = item;
            AddSub(detach, capturedItem.ThermalOnline.Skip(1).Subscribe(online =>
            {
                if (!IsListener(entity)) return;
                Emit(online ? SfxCue.ThermalRecovery : SfxCue.ItemOverheatShutdown, SfxChannel.Alerts, entity.Position, 1f, partIndex: capturedItem.PartIndex, subject: entity);
            }));
        }

        AddSub(detach, entity.HeatstrokeRisk.Subscribe(_ =>
        {
            if (!IsListener(entity)) return;
            Emit(SfxCue.OverheatWarning, SfxChannel.Alerts, entity.Position, 1f, subject: entity);
        }));

        AddSub(detach, entity.HypothermiaRisk.Subscribe(_ =>
        {
            if (!IsListener(entity)) return;
            Emit(SfxCue.HypothermiaWarning, SfxChannel.Alerts, entity.Position, 1f, subject: entity);
        }));

        // Dock / Undock / Wormhole
        // Entity.TryDock sets ship.Parent and calls Zone.Remove(ship) before ship.Docked.OnNext(this),
        // so keep _dockSubs[entity] alive across a TryDock-triggered Zone.Remove (entity.Parent != null)
        // and dispose it immediately once Docked fires, or on any non-dock Zone.Remove / Death / Dispose.
        if (entity is Ship && !_dockSubs.ContainsKey(entity))
        {
            _dockSubs[entity] = entity.Docked.Subscribe(station =>
            {
                var isListener = IsListener(entity);
                var audible = CanHearOrRecentlyLost(entity) || (station != null && CanHearOrRecentlyLost(station));
                DisposeDockSub(entity);
                if (isListener)
                    ZeroFlightState();
                if (!audible) return;
                Emit(SfxCue.DockSuccess, SfxChannel.Effects, entity.Position, 1f, subject: entity);
            });
        }

        AddSub(detach, entity.Undocked.Subscribe(_ =>
        {
            if (!CanHear(entity)) return;
            Emit(SfxCue.UndockSuccess, SfxChannel.Effects, entity.Position, 1f, subject: entity);
        }));

        if (entity is Ship ship)
        {
            Action onEntered = () =>
            {
                if (!CanHear(ship)) return;
                if (IsListener(ship) && _prevWormholeEntering) return;
                if (IsListener(ship)) _prevWormholeEntering = true;
                Emit(SfxCue.WormholeEnter, SfxChannel.Effects, ship.Position, 1f, subject: ship);
            };
            Action onExited = () =>
            {
                if (!CanHear(ship)) return;
                if (IsListener(ship) && _prevWormholeExiting) return;
                if (IsListener(ship)) _prevWormholeExiting = true;
                Emit(SfxCue.WormholeExit, SfxChannel.Effects, ship.Position, 1f, subject: ship);
            };
            ship.OnEnteredWormhole += onEntered;
            ship.OnExitedWormhole += onExited;
            detach.Add(() =>
            {
                ship.OnEnteredWormhole -= onEntered;
                ship.OnExitedWormhole -= onExited;
            });
        }

        // Sensor
        if (entity.Sensor != null)
        {
            var sensor = entity.Sensor;
            Action onPingStart = () =>
            {
                if (IsListener(entity))
                {
                    _pingActive = true;
                    _pingReturnEmitted = false;
                }
                if (!CanHear(entity)) return;
                Emit(SfxCue.RadarPingStart, SfxChannel.Effects, entity.Position, 1f, subject: entity);
            };
            Action onPingEnd = () =>
            {
                if (IsListener(entity))
                {
                    _pingActive = false;
                    _pingEndTime = _zone.ExactTime;
                }
            };
            sensor.OnPingStart += onPingStart;
            sensor.OnPingEnd += onPingEnd;
            detach.Add(() =>
            {
                sensor.OnPingStart -= onPingStart;
                sensor.OnPingEnd -= onPingEnd;
            });
        }

        // Visible contacts (listener only)
        AddSub(detach, entity.VisibleEntities.ObserveAdd().Subscribe(add =>
        {
            if (!IsListener(entity)) return;
            Emit(SfxCue.ContactDetected, SfxChannel.Alerts, add.Value.Position, 1f, subject: add.Value);
            if ((_pingActive || _pingEndTime == _zone.ExactTime) && !_pingReturnEmitted)
            {
                _pingReturnEmitted = true;
                Emit(SfxCue.RadarPingReturn, SfxChannel.Alerts, add.Value.Position, 1f, subject: add.Value);
            }
        }));

        AddSub(detach, entity.VisibleEntities.ObserveRemove().Subscribe(remove =>
        {
            if (!IsListener(entity)) return;
            RecordLostVisible(remove.Value);
            Emit(SfxCue.ContactLost, SfxChannel.Alerts, remove.Value.Position, 1f, subject: remove.Value);
        }));

        // Consumables
        AddSub(detach, entity.ConsumableActivated.Subscribe(_ =>
        {
            if (!CanHear(entity)) return;
            Emit(SfxCue.ConsumableActivated, SfxChannel.Effects, entity.Position, 1f, subject: entity);
        }));

        AddSub(detach, entity.ConsumableExpired.Subscribe(_ =>
        {
            if (!IsListener(entity)) return;
            Emit(SfxCue.ConsumableExpired, SfxChannel.Alerts, entity.Position, 1f, subject: entity);
        }));

        AddSub(detach, entity.ConsumableFailed.Subscribe(_ =>
        {
            if (!IsListener(entity)) return;
            Emit(SfxCue.ConsumableFailed, SfxChannel.Ui, entity.Position, 1f, subject: entity);
        }));
    }

    private void DetachEntity(Entity entity)
    {
        if (entity == null) return;
        if (IsListener(entity))
            ZeroFlightState();
        if (_entityDetachActions.TryGetValue(entity, out var actions))
        {
            foreach (var action in actions) action();
            _entityDetachActions.Remove(entity);
        }
        // Only preserve _dockSubs across TryDock's synchronous Zone.Remove (which calls SetParent first).
        if (entity.Parent == null)
            DisposeDockSub(entity);
        if (_contactCooldowns.Count > 0)
        {
            _staleContactPairs.Clear();
            foreach (var pair in _contactCooldowns.Keys)
                if (ReferenceEquals(pair.First, entity) || ReferenceEquals(pair.Second, entity))
                    _staleContactPairs.Add(pair);
            for (var i = 0; i < _staleContactPairs.Count; i++)
                _contactCooldowns.Remove(_staleContactPairs[i]);
            _staleContactPairs.Clear();
        }
    }

    private void OnShotResolved(ShotOutcome outcome)
    {
        if (outcome == null || !outcome.Hit || outcome.Target == null) return;
        if (!CanHearOrRecentlyLost(outcome.Target)) return;

        var weaponData = outcome.Weapon?.Data as WeaponItemData;
        var isHitscan = outcome.ArrivalIn <= 1e-4f
            || (weaponData != null && weaponData.WeaponFireTypes.HasFlag(WeaponFireType.Continuous));
        var cue = isHitscan ? SfxCue.ImpactHitscan : SfxCue.ImpactProjectile;
        Emit(cue, SfxChannel.Effects, outcome.Target.Position, 1f, outcome.DamageType, weaponData?.WeaponType, outcome.HitPartIndex, PartFace.Outer, outcome.Target);
    }

    private void OnChunkAbsorb(AbsorbEvent absorb)
    {
        var listener = Listener;
        if (listener != null)
        {
            var heardSource = CanHearOrRecentlyLost(absorb.Source);
            var visibleChunk = false;
            if (absorb.Chunk is ChunkId chunk && listener.ChunkVisible(chunk))
            {
                visibleChunk = true;
                RecordVisibleChunk(chunk);
            }
            if (!heardSource && !visibleChunk) return;
        }
        Emit(SfxCue.MiningRockHit, SfxChannel.Effects, absorb.Position, saturate(absorb.Magnitude / 20f), absorb.DamageType);
    }

    private bool CanHearBlast(in BlastDetonation blast)
    {
        var listener = Listener;
        if (listener == null) return true;
        if (!blast.IsMine && CanHearOrRecentlyLost(blast.Source)) return true;
        if (CanHearOrRecentlyLost(blast.Target)) return true;
        if (blast.AffectedEntities != null)
        {
            for (var i = 0; i < blast.AffectedEntities.Count; i++)
                if (CanHearOrRecentlyLost(blast.AffectedEntities[i])) return true;
        }
        if (blast.AffectedChunks != null)
        {
            for (var i = 0; i < blast.AffectedChunks.Count; i++)
            {
                var chunk = blast.AffectedChunks[i];
                if (listener.ChunkVisible(chunk) || WasChunkVisibleThisTick(chunk)) return true;
            }
        }
        return false;
    }

    private void OnBlastDetonated(BlastDetonation blast)
    {
        if (!CanHearBlast(in blast)) return;
        var pos = float3(blast.Center.x, 0f, blast.Center.y);
        var cue = blast.IsMine ? SfxCue.MineDetonate : SfxCue.ImpactBlast;
        Emit(cue, SfxChannel.Effects, pos, saturate(blast.Damage / 50f), blast.DamageType, subject: blast.Source);
    }

    private void OnContacted(ContactEvent contact)
    {
        if (contact.A == null || contact.B == null) return;
        if (!CanHear(contact.A) && !CanHear(contact.B)) return;
        if (contact.ClosingSpeed < MinContactClosingSpeed) return;

        var listener = Listener;
        if (!ReferenceEquals(listener, _contactCooldownsListener))
        {
            _contactCooldowns.Clear();
            _contactCooldownsListener = listener;
        }

        var pair = new ContactPair(contact.A, contact.B);
        var now = _zone.ExactTime;
        if (_contactCooldowns.TryGetValue(pair, out var lastTime) && now >= lastTime && now - lastTime < ContactCooldownSeconds)
            return;
        _contactCooldowns[pair] = now;

        var intensity = saturate(contact.ClosingSpeed / FullContactClosingSpeed);
        Emit(SfxCue.HullCollision, SfxChannel.Effects, float3(contact.Point.x, 0f, contact.Point.y), intensity, DamageType.Kinetic, subject: contact.A);
    }

    private void OnCargoGained(CargoGain gain)
    {
        if (gain.Taker == null || !CanHear(gain.Taker)) return;
        var cue = gain.Kind == GainKind.Mined ? SfxCue.OreExtracted : SfxCue.PickupCollected;
        Emit(cue, SfxChannel.Effects, gain.Taker.Position, 1f, subject: gain.Taker);
    }

    private void OnCargoTransferred((Entity giver, Entity receiver, ItemData design, int moved, GiveEnd? endReason) transfer)
    {
        if (transfer.endReason != GiveEnd.Done) return;
        if (!CanHear(transfer.giver) && !CanHear(transfer.receiver)) return;
        var pos = transfer.receiver != null ? transfer.receiver.Position : transfer.giver != null ? transfer.giver.Position : default;
        Emit(SfxCue.CargoTransferComplete, SfxChannel.Effects, pos, 1f, subject: transfer.receiver ?? transfer.giver);
    }

    // Called once per zone step/frame to derive state-edge cues and continuous flight parameters
    // from existing PowerBus, Capacitor, Entity, Ship, and RunGoal owners.
    public FlightSfxState SampleState()
    {
        if (_disposed) return CurrentFlightState;

        var exitOpen = RunGoal.ExitOpen(_zone);
        if (!_prevExitOpen && exitOpen)
            Emit(SfxCue.ObjectiveComplete, SfxChannel.Alerts, Listener?.Position ?? default, 1f, subject: Listener);
        _prevExitOpen = exitOpen;

        var listener = Listener;
        if (!ReferenceEquals(listener, _trackedListener))
            SyncListenerBaseline(listener);

        if (_paused || !IsActiveFlightListener(listener))
        {
            ZeroFlightState();
            return CurrentFlightState;
        }

        // Heatsinks & OverrideShutdown edges
        if (listener.HeatsinksEnabled != _prevHeatsinksEnabled)
        {
            _prevHeatsinksEnabled = listener.HeatsinksEnabled;
            Emit(listener.HeatsinksEnabled ? SfxCue.HeatsinksToggleOn : SfxCue.HeatsinksToggleOff, SfxChannel.Ui, listener.Position, 1f, subject: listener);
        }

        if (listener.OverrideShutdown != _prevOverrideShutdown)
        {
            _prevOverrideShutdown = listener.OverrideShutdown;
            Emit(listener.OverrideShutdown ? SfxCue.OverrideShutdownOn : SfxCue.OverrideShutdownOff, SfxChannel.Alerts, listener.Position, 1f, subject: listener);
        }

        // Power brownout / restored
        var brownout = IsBrownout(listener);
        if (brownout != _prevBrownout)
        {
            _prevBrownout = brownout;
            Emit(brownout ? SfxCue.PowerBrownout : SfxCue.PowerRestored, SfxChannel.Alerts, listener.Position, 1f, subject: listener);
        }

        // Capacitor low (with hysteresis)
        var capRatio = ComputeCapacitorRatio(listener, out var hasCapacitor);
        if (hasCapacitor)
        {
            if (!_prevCapacitorLow && capRatio < CapacitorLowThreshold)
            {
                _prevCapacitorLow = true;
                Emit(SfxCue.CapacitorLow, SfxChannel.Alerts, listener.Position, 1f - capRatio, subject: listener);
            }
            else if (_prevCapacitorLow && capRatio >= CapacitorRecoveryThreshold)
            {
                _prevCapacitorLow = false;
            }
        }

        // Incoming electronic warfare paints
        ReadPaints(listener, out var searchPaint, out var trackPaint, out var scanPaint);
        if (searchPaint && !_prevSearchPaint)
            Emit(SfxCue.IncomingSearchPaint, SfxChannel.Alerts, listener.Position, 1f, subject: listener);
        if (trackPaint && !_prevTrackPaint)
            Emit(SfxCue.IncomingLockWarning, SfxChannel.Alerts, listener.Position, 1f, subject: listener);
        if (scanPaint && !_prevScanPaint)
            Emit(SfxCue.IncomingScanAlert, SfxChannel.Alerts, listener.Position, 1f, subject: listener);
        _prevSearchPaint = searchPaint;
        _prevTrackPaint = trackPaint;
        _prevScanPaint = scanPaint;

        // Ally ping returns
        var pingReturnCount = listener.PingReturns.Count;
        if (pingReturnCount > 0 && _prevPingReturnCount == 0)
            Emit(SfxCue.RadarPingReturn, SfxChannel.Alerts, listener.Position, 1f, subject: listener);
        _prevPingReturnCount = pingReturnCount;

        // Wormhole enter / exit edges (derived from Ship.WormholeAnimationInProgress & WormholeWarp)
        var thrust = 0f;
        var rcs = 0f;
        var warp = 0f;
        if (listener is Ship ship)
        {
            warp = saturate(ship.WormholeWarp);
            var entering = ship.WormholeAnimationInProgress && ship.WormholeWarp > 0f && !_prevWormholeExiting && ship.WormholeWarp < 0.5f;
            var exiting = ship.WormholeAnimationInProgress && ship.WormholeWarp > 0.5f && !_prevWormholeEntering;
            if (entering && !_prevWormholeEntering)
            {
                _prevWormholeEntering = true;
                Emit(SfxCue.WormholeEnter, SfxChannel.Effects, ship.Position, 1f, subject: ship);
            }
            else if (exiting && !_prevWormholeExiting)
            {
                _prevWormholeExiting = true;
                Emit(SfxCue.WormholeExit, SfxChannel.Effects, ship.Position, 1f, subject: ship);
            }
            if (!ship.WormholeAnimationInProgress)
            {
                _prevWormholeEntering = false;
                _prevWormholeExiting = false;
            }

            thrust = saturate(length(ship.MovementDirection));
            rcs = saturate(abs(ship.Turn));
        }

        var miningActive = listener.Target.Value.Chunk.HasValue && HasActiveConstantWeapon(listener);
        var tractorActive = ReadTractorPower(listener) > 0.01f;

        var state = new FlightSfxState(thrust, rcs, warp, miningActive, tractorActive);
        CurrentFlightState = state;
        _sink.UpdateFlight(in state);
        return state;
    }

    public static SfxCue ClassifyWeaponFire(Weapon weapon, WeaponType? weaponType)
    {
        if (weapon != null && FireControl.IsMineLayer(weapon))
            return SfxCue.WeaponLayMine;

        switch (weaponType)
        {
            case WeaponType.Laser: return SfxCue.WeaponFireLaserPulse;
            case WeaponType.ElectromagneticallyPropelled: return SfxCue.WeaponFireRailgun;
            case WeaponType.ExplosivelyPropelled: return SfxCue.WeaponFireAutocannon;
            case WeaponType.Electrostatic: return SfxCue.WeaponFireLightningArc;
            case WeaponType.ParticleProjection:
            case WeaponType.Jet: return SfxCue.WeaponFireParticleJet;
            case WeaponType.Missile: return SfxCue.WeaponFireMissile;
            case WeaponType.MicroMissile: return SfxCue.WeaponFireMicroMissile;
            case WeaponType.SplitMissile: return SfxCue.WeaponFireSplitMissile;
            case WeaponType.Mine: return SfxCue.WeaponLayMine;
            default: return SfxCue.WeaponFireAutocannon;
        }
    }

    private static bool IsBrownout(Entity entity)
    {
        var bus = entity.PowerBus;
        return bus != null && bus.TotalDemand > 1e-4f && bus.GrantRatio < 0.99f;
    }

    private static bool HasActiveConstantWeapon(Entity listener)
    {
        if (listener.Weapons is IReadOnlyList<Weapon> weapons)
        {
            for (var i = 0; i < weapons.Count; i++)
                if (weapons[i] is ConstantWeapon && weapons[i].Firing)
                    return true;
            return false;
        }

        foreach (var w in listener.Weapons)
            if (w is ConstantWeapon && w.Firing)
                return true;
        return false;
    }

    private static float ReadTractorPower(Entity entity)
    {
        var equipment = entity.Equipment;
        var equipCount = equipment.Count;
        for (var i = 0; i < equipCount; i++)
        {
            var behaviors = equipment[i].Behaviors;
            if (behaviors == null) continue;
            for (var j = 0; j < behaviors.Length; j++)
                if (behaviors[j] is Pickup pickup)
                    return pickup.Power;
        }
        return 0f;
    }

    private static float ComputeCapacitorRatio(Entity entity, out bool hasCapacitor)
    {
        float charge = 0f;
        float capacity = 0f;
        var equipment = entity.Equipment;
        var equipCount = equipment.Count;
        for (var i = 0; i < equipCount; i++)
        {
            var behaviors = equipment[i].Behaviors;
            if (behaviors == null) continue;
            for (var j = 0; j < behaviors.Length; j++)
            {
                if (behaviors[j] is Capacitor cap)
                {
                    var capMax = cap.Capacity > 0f ? cap.Capacity : cap.ResolveCapacity();
                    capacity += capMax;
                    charge += cap.Charge;
                }
            }
        }
        hasCapacitor = capacity > 1e-4f;
        return hasCapacitor ? saturate(charge / capacity) : 1f;
    }

    private static void ReadPaints(Entity entity, out bool search, out bool track, out bool scan)
    {
        search = false;
        track = false;
        scan = false;
        var paints = entity.IncomingPaints;
        for (var i = 0; i < paints.Count; i++)
        {
            switch (paints[i].Mode)
            {
                case PaintMode.Search: search = true; break;
                case PaintMode.Track: track = true; break;
                case PaintMode.Scan: scan = true; break;
            }
        }
    }

    private static void AddSub(List<Action> detach, IDisposable sub)
    {
        if (sub != null) detach.Add(sub.Dispose);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sink.UpdateFlight(default);
        _zoneSubs.Dispose();
        foreach (var actions in _entityDetachActions.Values)
            foreach (var action in actions)
                action();
        _entityDetachActions.Clear();
        foreach (var dockSub in _dockSubs.Values)
            dockSub.Dispose();
        _dockSubs.Clear();
        _lostVisibleThisTick.Clear();
        _lostVisibleListener = null;
        _visibleChunksThisTick.Clear();
        _visibleChunksListener = null;
        _contactCooldowns.Clear();
        _staleContactPairs.Clear();
        _contactCooldownsListener = null;
    }
}
