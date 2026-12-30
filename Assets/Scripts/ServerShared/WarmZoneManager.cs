/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;

// Dematerialization policy for multi-zone warm residency (ruling profits-rising-warm-dematerialization-policy).
// Hard-pinned zones (player or Hamr-possessed tactical seats) never dematerialize; unfocused/vacated zones cool after
// WarmTtlSec or when exceeding the soft LRU cap MaxWarmZones, deferred while combat shots or wormhole dives are active.
public sealed class WarmZonePolicy
{
    public static WarmZonePolicy Default { get; } = new WarmZonePolicy();

    public double WarmTtlSec { get; }
    public int MaxWarmZones { get; }
    public bool DeferCooldownDuringActiveCombatOrJump { get; }

    public WarmZonePolicy(
        double warmTtlSec = 180.0,
        int maxWarmZones = 8,
        bool deferCooldownDuringActiveCombatOrJump = true)
    {
        if (double.IsNaN(warmTtlSec) || double.IsInfinity(warmTtlSec) || warmTtlSec < 0.0)
            throw new ArgumentOutOfRangeException(nameof(warmTtlSec), warmTtlSec, "WarmTtlSec must be finite and >= 0.");
        if (maxWarmZones < 0)
            throw new ArgumentOutOfRangeException(nameof(maxWarmZones), maxWarmZones, "MaxWarmZones must be >= 0.");

        WarmTtlSec = warmTtlSec;
        MaxWarmZones = maxWarmZones;
        DeferCooldownDuringActiveCombatOrJump = deferCooldownDuringActiveCombatOrJump;
    }
}

// Sole owner of multi-zone warm residency for a Galaxy: deterministic ascending warm indices, hard pins, TTL timestamps,
// soft LRU cap eviction, combat/wormhole cooldown guard, re-entrancy-safe stepping, and the single monotonic SimTime clock.
public sealed class WarmZoneManager : IDisposable
{
    private readonly Galaxy _galaxy;
    private readonly WarmZonePolicy _policy;
    private readonly List<int> _warmIndices = new List<int>();
    private readonly List<Zone> _warmZones = new List<Zone>();
    private readonly HashSet<Zone> _warmZoneSet = new HashSet<Zone>();
    private readonly Dictionary<int, HashSet<string>> _pinsByZone = new Dictionary<int, HashSet<string>>();
    private readonly Dictionary<string, int> _zoneByPinId = new Dictionary<string, int>(StringComparer.Ordinal);
    private readonly Dictionary<int, double> _lastTouched = new Dictionary<int, double>();

    private double _simTime;
    private int _stepDepth;
    private bool _disposed;

    public WarmZonePolicy Policy => _policy;
    public double SimTime => _simTime;
    public IReadOnlyList<int> WarmZoneIndices => _warmIndices;
    public IReadOnlyList<Zone> WarmZones => _warmZones;

    public event Action<int, Zone> BeforeZoneWarmed;
    public event Action<int, Zone> ZoneWarmed;
    public event Action<int, Zone> BeforeZoneCooled;
    public event Action<int, Zone> ZoneCooled;

    public WarmZoneManager(Galaxy galaxy, WarmZonePolicy policy = null)
    {
        _galaxy = galaxy ?? throw new ArgumentNullException(nameof(galaxy));
        _policy = policy ?? WarmZonePolicy.Default;

        if (_galaxy.HasWarmZoneHooks)
            throw new InvalidOperationException("Galaxy already has a WarmZoneManager attached.");

        double maxTime = 0.0;
        for (int i = 0; i < _galaxy.Zones.Length; i++)
        {
            Zone contents = _galaxy.Zones[i].Contents;
            if (contents != null && contents.ExactTime > maxTime)
                maxTime = contents.ExactTime;
        }
        _simTime = maxTime;

        _galaxy.PrepareTransferDestination = OnPrepareTransferDestination;
        _galaxy.IsZoneWarm = IsZoneWarm;
    }

    public bool IsWarm(int zoneIndex)
    {
        if (zoneIndex < 0 || zoneIndex >= _galaxy.Zones.Length) return false;
        return _warmIndices.BinarySearch(zoneIndex) >= 0;
    }

    public bool IsZoneWarm(Zone zone) => zone != null && _warmZoneSet.Contains(zone);

    public bool IsPinned(int zoneIndex) =>
        _pinsByZone.TryGetValue(zoneIndex, out var pins) && pins.Count > 0;

    public int? GetPinnedZoneFor(string pinId)
    {
        if (string.IsNullOrWhiteSpace(pinId)) return null;
        return _zoneByPinId.TryGetValue(pinId, out int zoneIndex) ? (int?) zoneIndex : null;
    }

    public void AdvanceClockTo(double targetSimTime)
    {
        ThrowIfDisposed();
        if (double.IsNaN(targetSimTime) || double.IsInfinity(targetSimTime))
            throw new ArgumentOutOfRangeException(nameof(targetSimTime), targetSimTime, "targetSimTime must be finite.");
        if (targetSimTime > _simTime)
            _simTime = targetSimTime;
    }

    public Zone EnsureWarm(int zoneIndex, double? targetSimTime = null)
    {
        ThrowIfDisposed();
        if (targetSimTime.HasValue && (double.IsNaN(targetSimTime.Value) || double.IsInfinity(targetSimTime.Value)))
            throw new ArgumentOutOfRangeException(nameof(targetSimTime), targetSimTime.Value, "targetSimTime must be finite.");
        Zone zone = ValidateZoneIndex(zoneIndex);

        if (targetSimTime.HasValue && targetSimTime.Value > _simTime)
            _simTime = targetSimTime.Value;

        if (_warmIndices.BinarySearch(zoneIndex) >= 0)
        {
            _lastTouched[zoneIndex] = _simTime;
            return zone;
        }

        BeforeZoneWarmed?.Invoke(zoneIndex, zone);

        // Re-check after BeforeZoneWarmed: a listener may have warmed another zone (shifting insertion index) or this zone.
        if (_warmIndices.BinarySearch(zoneIndex) >= 0)
        {
            _lastTouched[zoneIndex] = _simTime;
            return zone;
        }

        if (_simTime > zone.ExactTime)
            RegionClock.SettleZone(zone, _warmZones, _simTime);

        int insertPos = _warmIndices.BinarySearch(zoneIndex);
        if (insertPos >= 0)
        {
            _lastTouched[zoneIndex] = _simTime;
            return zone;
        }

        int insertAt = ~insertPos;
        _warmIndices.Insert(insertAt, zoneIndex);
        _warmZones.Insert(insertAt, zone);
        _warmZoneSet.Add(zone);
        _lastTouched[zoneIndex] = _simTime;

        ZoneWarmed?.Invoke(zoneIndex, zone);
        return zone;
    }

    public Zone Pin(int zoneIndex, string pinId)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(pinId))
            throw new ArgumentException("pinId cannot be null or whitespace.", nameof(pinId));

        // Validate and warm the target zone BEFORE mutating pin maps so an invalid zoneIndex never splits pin truth.
        Zone zone = EnsureWarm(zoneIndex);

        if (_zoneByPinId.TryGetValue(pinId, out int prevZoneIndex) && prevZoneIndex != zoneIndex)
        {
            if (_pinsByZone.TryGetValue(prevZoneIndex, out var prevPins))
            {
                prevPins.Remove(pinId);
                if (prevPins.Count == 0)
                    _pinsByZone.Remove(prevZoneIndex);
            }
            if (IsWarm(prevZoneIndex))
                _lastTouched[prevZoneIndex] = _simTime;
        }

        if (!_pinsByZone.TryGetValue(zoneIndex, out var pins))
        {
            pins = new HashSet<string>(StringComparer.Ordinal);
            _pinsByZone[zoneIndex] = pins;
        }
        pins.Add(pinId);
        _zoneByPinId[pinId] = zoneIndex;
        _lastTouched[zoneIndex] = _simTime;
        return zone;
    }

    public bool Unpin(int zoneIndex, string pinId)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(pinId)) return false;
        if (!_pinsByZone.TryGetValue(zoneIndex, out var pins) || !pins.Remove(pinId))
            return false;

        if (pins.Count == 0)
            _pinsByZone.Remove(zoneIndex);

        if (_zoneByPinId.TryGetValue(pinId, out int mapped) && mapped == zoneIndex)
            _zoneByPinId.Remove(pinId);

        if (IsWarm(zoneIndex))
            _lastTouched[zoneIndex] = _simTime;

        return true;
    }

    public Zone Touch(int zoneIndex) => EnsureWarm(zoneIndex);

    public bool CanCool(Zone zone)
    {
        if (zone == null) return true;
        if (!_policy.DeferCooldownDuringActiveCombatOrJump) return true;
        if (zone.PendingShots.Count > 0) return false;
        return !zone.Entities.OfType<Ship>().Any(s => s.WormholeAnimationInProgress);
    }

    public void StepWarmZonesOnly(float deltaTime)
    {
        ThrowIfDisposed();
        if (float.IsNaN(deltaTime) || float.IsInfinity(deltaTime) || deltaTime <= 0f)
            throw new ArgumentOutOfRangeException(nameof(deltaTime), deltaTime, "deltaTime must be finite and > 0.");

        _simTime += deltaTime;
        int[] snapshot = _warmIndices.Count > 0 ? _warmIndices.ToArray() : Array.Empty<int>();

        _stepDepth++;
        try
        {
            for (int i = 0; i < snapshot.Length; i++)
            {
                int idx = snapshot[i];
                if (!IsWarm(idx)) continue;
                Zone zone = _galaxy.Zones[idx].Contents;
                if (zone != null)
                    zone.Update(deltaTime);
            }
        }
        finally
        {
            _stepDepth--;
        }

        if (_stepDepth == 0)
            SweepCooldowns();
    }

    public void Step(float deltaTime)
    {
        ThrowIfDisposed();
        double prevBoundary = Math.Floor(_simTime / RegionClock.Span);
        StepWarmZonesOnly(deltaTime);
        if (Math.Floor(_simTime / RegionClock.Span) > prevBoundary)
            RegionClock.Advance(_galaxy, _warmZones, _simTime);
    }

    public int SweepCooldowns()
    {
        ThrowIfDisposed();
        if (_stepDepth > 0) return 0;

        int cooledCount = 0;

        // Pass 1: TTL expiry on unpinned, coolable zones (deterministic ascending index order).
        List<int> expired = null;
        for (int i = 0; i < _warmIndices.Count; i++)
        {
            int idx = _warmIndices[i];
            if (IsPinned(idx)) continue;
            double touchedAt = _lastTouched.TryGetValue(idx, out double t) ? t : 0.0;
            if (_simTime - touchedAt < _policy.WarmTtlSec) continue;
            Zone zone = _galaxy.Zones[idx].Contents;
            if (!CanCool(zone)) continue;
            expired ??= new List<int>();
            expired.Add(idx);
        }

        if (expired != null)
        {
            for (int i = 0; i < expired.Count; i++)
            {
                int idx = expired[i];
                if (!IsWarm(idx) || IsPinned(idx)) continue;
                double touchedAt = _lastTouched.TryGetValue(idx, out double t) ? t : 0.0;
                if (_simTime - touchedAt < _policy.WarmTtlSec) continue;
                Zone zone = _galaxy.Zones[idx].Contents;
                if (!CanCool(zone)) continue;
                if (CoolZone(idx))
                    cooledCount++;
            }
        }

        // Pass 2: Soft LRU cap eviction among unpinned, coolable zones (hard-pinned / deferred zones may exceed cap).
        HashSet<int> aborted = null;
        while (_warmIndices.Count > _policy.MaxWarmZones)
        {
            int victimIdx = -1;
            double oldestTouch = double.PositiveInfinity;
            for (int i = 0; i < _warmIndices.Count; i++)
            {
                int idx = _warmIndices[i];
                if (IsPinned(idx) || (aborted != null && aborted.Contains(idx))) continue;
                Zone zone = _galaxy.Zones[idx].Contents;
                if (!CanCool(zone)) continue;
                double touchedAt = _lastTouched.TryGetValue(idx, out double t) ? t : 0.0;
                if (touchedAt < oldestTouch || (touchedAt == oldestTouch && (victimIdx < 0 || idx < victimIdx)))
                {
                    oldestTouch = touchedAt;
                    victimIdx = idx;
                }
            }

            if (victimIdx < 0) break;
            if (!CoolZone(victimIdx))
            {
                aborted ??= new HashSet<int>();
                aborted.Add(victimIdx);
                continue;
            }
            cooledCount++;
        }

        return cooledCount;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _galaxy.PrepareTransferDestination = null;
        _galaxy.IsZoneWarm = null;
    }

    private bool CoolZone(int zoneIndex)
    {
        int pos = _warmIndices.BinarySearch(zoneIndex);
        if (pos < 0) return false;

        GalaxyZone gz = _galaxy.Zones[zoneIndex];
        Zone zone = gz.Contents;

        BeforeZoneCooled?.Invoke(zoneIndex, zone);

        // Re-check after BeforeZoneCooled: a listener may have pinned the zone or warmed/cooled another zone (shifting pos).
        if (IsPinned(zoneIndex) || !CanCool(zone)) return false;
        pos = _warmIndices.BinarySearch(zoneIndex);
        if (pos < 0) return false;

        if (zone != null)
            gz.LastSeen = zone.Snapshot();

        _warmIndices.RemoveAt(pos);
        _warmZones.RemoveAt(pos);
        if (zone != null)
            _warmZoneSet.Remove(zone);
        _lastTouched.Remove(zoneIndex);

        ZoneCooled?.Invoke(zoneIndex, zone);
        return true;
    }

    private void OnPrepareTransferDestination(Ship ship, Zone from, GalaxyZone hop)
    {
        if (_disposed || hop == null || hop.Contents == null) return;
        int targetIndex = Array.IndexOf(_galaxy.Zones, hop);
        if (targetIndex < 0) return;
        EnsureWarm(targetIndex, _simTime);
    }

    private Zone ValidateZoneIndex(int zoneIndex)
    {
        if (zoneIndex < 0 || zoneIndex >= _galaxy.Zones.Length)
            throw new ArgumentOutOfRangeException(nameof(zoneIndex), zoneIndex, $"zoneIndex must be in [0, {_galaxy.Zones.Length - 1}].");
        Zone zone = _galaxy.Zones[zoneIndex].Contents;
        if (zone == null)
            throw new InvalidOperationException($"Zone index {zoneIndex} has no materialized Contents.");
        return zone;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WarmZoneManager));
    }
}
