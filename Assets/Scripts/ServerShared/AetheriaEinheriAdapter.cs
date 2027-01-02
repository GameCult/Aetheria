/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using CultMath;
using GameCult.Einherjar;
using UniRx;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

// Host-side IEinheri adapter over Aetheria's Ship and PilotView.
// Observe() emits zero-live-ref EinheriObservation; Execute() writes only Ship.Command.
public sealed class AetheriaEinheriAdapter : IEinheri, IDisposable
{
    private const float ArrivalTolerance = 10f;
    private const float ThrustDeltaThreshold = 1f;
    private const float MineSensorSignature = 10f;
    private const float FloatingItemSensorSignature = 50f;
    private const ulong OtherActorClaimId = 0xFFFFFFFFu;

    private enum TargetKind
    {
        None,
        HostileContact,
        NeutralShip,
        AlliedShip,
        Station,
        Facility,
        Loot,
        Mine
    }

    private readonly struct TargetEntry
    {
        public readonly TargetKind Kind;
        public readonly PilotView.ContactId Contact;
        public readonly Ship AlliedShip;
        public readonly OrbitalEntity Station;
        public readonly EquippedItem FacilityItem;
        public readonly Facility Facility;
        public readonly FloatingItem Loot;
        public readonly Mine Mine;

        private TargetEntry(
            TargetKind kind,
            PilotView.ContactId contact = default,
            Ship alliedShip = null,
            OrbitalEntity station = null,
            EquippedItem facilityItem = null,
            Facility facility = null,
            FloatingItem loot = null,
            Mine mine = null)
        {
            Kind = kind;
            Contact = contact;
            AlliedShip = alliedShip;
            Station = station;
            FacilityItem = facilityItem;
            Facility = facility;
            Loot = loot;
            Mine = mine;
        }

        public static TargetEntry ForContact(PilotView.ContactId contact) =>
            new TargetEntry(TargetKind.HostileContact, contact: contact);

        public static TargetEntry ForNeutralShip(PilotView.ContactId contact) =>
            new TargetEntry(TargetKind.NeutralShip, contact: contact);

        public static TargetEntry ForAlliedShip(Ship ship) =>
            new TargetEntry(TargetKind.AlliedShip, alliedShip: ship);

        public static TargetEntry ForStation(OrbitalEntity station, PilotView.ContactId contact = default) =>
            new TargetEntry(TargetKind.Station, contact: contact, station: station);

        public static TargetEntry ForFacility(OrbitalEntity station, EquippedItem item, Facility facility) =>
            new TargetEntry(TargetKind.Facility, station: station, facilityItem: item, facility: facility);

        public static TargetEntry ForLoot(FloatingItem loot) =>
            new TargetEntry(TargetKind.Loot, loot: loot);

        public static TargetEntry ForMine(Mine mine) =>
            new TargetEntry(TargetKind.Mine, mine: mine);
    }

    private sealed class ReferenceIdentityComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceIdentityComparer Instance = new ReferenceIdentityComparer();
        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private readonly Ship _ship;
    private readonly PilotView _view;
    private readonly AetheriaEinheriMotionModel _motionModel;
    private readonly uint _actorId;
    private readonly uint _teamId;

    private readonly Dictionary<PilotView.ContactId, ulong> _contactHandles = new Dictionary<PilotView.ContactId, ulong>();
    private readonly Dictionary<object, ulong> _objectHandles = new Dictionary<object, ulong>(ReferenceIdentityComparer.Instance);
    private readonly Dictionary<ulong, TargetEntry> _targets = new Dictionary<ulong, TargetEntry>();
    private readonly List<EinheriContact> _contacts = new List<EinheriContact>();
    private readonly HashSet<OrbitalEntity> _emittedHostileOrbitals = new HashSet<OrbitalEntity>();
    private readonly Func<EinheriZonePressure> _zonePressureProvider;
    private readonly int? _matchSeedOverride;
    private readonly bool _livingZone;
    private readonly AetheriaNarrativeBinding _narrative;
    private readonly Func<Entity, bool> _isPriorityObjective;
    private readonly IDisposable _grabSub;

    internal readonly struct ScanCompletionReadout
    {
        public readonly ulong TargetHandleId;
        public readonly string ClaimedFaction;
        public readonly IReadOnlyList<string> MakerTells;
        public readonly IReadOnlyList<string> LotTags;
        public readonly bool ForensicVerified;
        public readonly bool Mismatch;
        public readonly double SimTimeS;

        public ScanCompletionReadout(
            ulong targetHandleId,
            string claimedFaction,
            IReadOnlyList<string> makerTells,
            IReadOnlyList<string> lotTags,
            bool forensicVerified,
            bool mismatch,
            double simTimeS)
        {
            TargetHandleId = targetHandleId;
            ClaimedFaction = claimedFaction;
            MakerTells = makerTells ?? Array.Empty<string>();
            LotTags = lotTags ?? Array.Empty<string>();
            ForensicVerified = forensicVerified;
            Mismatch = mismatch;
            SimTimeS = simTimeS;
        }
    }

    private readonly HashSet<PilotView.ContactId> _emittedContacts = new HashSet<PilotView.ContactId>();
    private readonly Queue<ulong> _pendingScanCompleted = new Queue<ulong>();
    private readonly Queue<ScanCompletionReadout> _pendingScanReadouts = new Queue<ScanCompletionReadout>();
    private readonly HashSet<ulong> _mismatchedHandles = new HashSet<ulong>();
    private readonly List<PilotView.ContactId> _staleContacts = new List<PilotView.ContactId>();
    private readonly List<object> _staleObjects = new List<object>();
    private readonly List<ulong> _removedHandles = new List<ulong>();

    private EinheriContact[] _contactBuffer = Array.Empty<EinheriContact>();
    private FloatingBodyId? _activeLootId;
    private ulong _activeLootHandle;
    private EinheriLootFilter _activeLootCategory;
    private bool _activeLootCollected;
    private PilotView.ContactId? _scanTarget;
    private ulong _scanTargetHandle;
    private double? _scanBaselineAt;
    private bool _scanHasBaseline;
    private ulong _nextHandle = 1;
    private EinheriExecutionFeedback _lastFeedback = EinheriExecutionFeedback.None;

    public AetheriaEinheriAdapter(
        Ship ship,
        PilotView view = null,
        uint actorId = 0,
        uint teamId = 0,
        Func<EinheriZonePressure> zonePressureProvider = null,
        int? matchSeedOverride = null,
        bool livingZone = false,
        AetheriaNarrativeBinding narrativeBinding = null,
        Func<Entity, bool> isPriorityObjective = null,
        uint? explicitTeamId = null)
    {
        _ship = ship ?? throw new ArgumentNullException(nameof(ship));
        _view = view ?? new PilotView(ship);
        _motionModel = new AetheriaEinheriMotionModel(ship);
        _zonePressureProvider = zonePressureProvider;
        _matchSeedOverride = matchSeedOverride;
        _livingZone = livingZone;
        _narrative = narrativeBinding;
        _isPriorityObjective = isPriorityObjective;

        if (actorId != 0)
        {
            _actorId = actorId;
        }
        else
        {
            var agent = ship.Zone?.Agents.FirstOrDefault(a => ReferenceEquals(a.Ship, ship));
            _actorId = agent != null && agent.Id > 0 ? agent.Id : 1u;
        }

        _teamId = explicitTeamId ?? (teamId != 0 ? teamId : StableTeamId(ship.Faction));
        _grabSub = _ship.Capabilities.Grab.Subscribe(OnGrabEvent);
    }

    public void Dispose()
    {
        _grabSub?.Dispose();
        _contactHandles.Clear();
        _objectHandles.Clear();
        _contacts.Clear();
        _emittedHostileOrbitals.Clear();
        _emittedContacts.Clear();
        _mismatchedHandles.Clear();
        _pendingScanCompleted.Clear();
        _pendingScanReadouts.Clear();
        _staleContacts.Clear();
        _staleObjects.Clear();
        _removedHandles.Clear();
        ClearScanTarget();
    }

    private void OnGrabEvent(GrabEvent ev)
    {
        if (ev.Phase == GrabPhase.Completed && _activeLootId.HasValue && ev.Target.Equals(_activeLootId.Value))
            _activeLootCollected = true;
    }

    public Ship Ship => _ship;
    public PilotView View => _view;
    public EinheriExecutionFeedback LastFeedback => _lastFeedback;
    public AetheriaNarrativeBinding Narrative => _narrative;

    public EinheriCapabilities Capabilities =>
        EinheriCapabilities.StandardGround |
        (AetheriaEinheriMotionModel.HasWormholes(_ship.Zone)
            ? EinheriCapabilities.DiscontinuousJump
            : EinheriCapabilities.None);

    public IEinheriMotionModel MotionModel => _motionModel;

    public bool TryGetHandle(object target, out ulong handle)
    {
        if (target == null)
        {
            handle = 0;
            return false;
        }
        return _objectHandles.TryGetValue(target, out handle);
    }

    public bool TryGetContactHandle(PilotView.ContactId contact, out ulong handle) =>
        _contactHandles.TryGetValue(contact, out handle);

    public bool TryGetClaimedFactionKey(ulong handleId, out string factionKey)
    {
        factionKey = null;
        if (!TryResolveContact(handleId, out var contact)) return false;
        if (!_view.TryGetClaimedFaction(_ship, contact, out var faction) || faction == null) return false;
        var key = _ship.ItemManager?.ItemData?.TryGetHandle(faction)?.Key;
        if (key == null) return false;
        factionKey = key.Value.Value;
        return true;
    }

    internal bool SetScanTarget(ulong handle)
    {
        if (!_livingZone) return false;
        if (_targets.Count == 0) Observe();
        if (!_targets.TryGetValue(handle, out var entry)) return false;
        if (entry.Kind != TargetKind.HostileContact &&
            entry.Kind != TargetKind.NeutralShip &&
            entry.Kind != TargetKind.Station)
            return false;

        var scanner = _ship.GetBehaviors<Scanner>().FirstOrDefault(s => s.Item != null && s.Item.Active.Value);
        if (scanner == null) return false;

        var contact = entry.Contact;
        _scanTarget = contact;
        _scanTargetHandle = handle;
        _scanBaselineAt = _view.TryGetOrbitalEntity(contact, out _)
            ? _view.ObservedStationIntel(_ship, contact)?.LastScannedAt
            : _view.ObservedShipIntel(_ship, contact)?.ObservedAt;
        _scanHasBaseline = true;
        return true;
    }

    internal void ClearScanTarget()
    {
        _scanTarget = null;
        _scanTargetHandle = 0;
        _scanBaselineAt = null;
        _scanHasBaseline = false;
    }

    internal bool TryGetScanStatus(out ulong targetHandle, out float progress)
    {
        if (!_livingZone || !_scanTarget.HasValue)
        {
            targetHandle = 0;
            progress = 0f;
            return false;
        }

        targetHandle = _scanTargetHandle;
        var scanner = _ship.GetBehaviors<Scanner>().FirstOrDefault(s => s.Item != null && s.Item.Active.Value);
        progress = scanner != null ? scanner.Progress : 0f;
        return true;
    }

    internal bool TryResolveContact(ulong handle, out PilotView.ContactId contact)
    {
        if (_targets.TryGetValue(handle, out var entry) &&
            (entry.Kind == TargetKind.HostileContact ||
             entry.Kind == TargetKind.NeutralShip ||
             entry.Kind == TargetKind.Station))
        {
            contact = entry.Contact;
            return true;
        }

        contact = default;
        return false;
    }

    internal bool TryResolveStation(ulong handle, out OrbitalEntity station)
    {
        if (_targets.TryGetValue(handle, out var entry))
        {
            if (entry.Station != null)
            {
                station = entry.Station;
                return true;
            }
            if (entry.Kind == TargetKind.HostileContact && _view.TryGetOrbitalEntity(entry.Contact, out station))
                return true;
        }

        station = null;
        return false;
    }

    internal void ConsumeScanCompletedHandles(List<ulong> destination)
    {
        if (destination == null || _pendingScanCompleted.Count == 0) return;
        while (_pendingScanCompleted.Count > 0)
            destination.Add(_pendingScanCompleted.Dequeue());
    }

    internal void ConsumeScanReadouts(List<ScanCompletionReadout> destination)
    {
        if (destination == null || _pendingScanReadouts.Count == 0) return;
        while (_pendingScanReadouts.Count > 0)
            destination.Add(_pendingScanReadouts.Dequeue());
    }

    internal ulong MarkMismatchForSubject(Entity subject)
    {
        if (subject == null) return 0UL;
        if (TryGetContactHandle(new PilotView.ContactId(subject), out ulong handle) ||
            TryGetHandle(subject, out handle))
        {
            _mismatchedHandles.Add(handle);
            return handle;
        }
        return 0UL;
    }

    public EinheriObservation Observe()
    {
        var zone = _ship.Zone;
        var dt = SimClock.GameStep;
        var elapsed = zone != null ? (float)zone.ExactTime : 0f;
        var tickNumber = CurrentTickNumber();
        var matchSeed = _matchSeedOverride ?? (zone != null ? unchecked((int)zone.CombatSeed) : 0);

        var tick = new EinheriTickContext(tickNumber, dt, elapsed, _actorId, _teamId, matchSeed);
        var selfPos = new Vector3(_ship.Position.x, _ship.LayerHeight, _ship.Position.z);
        var selfVel = new Vector3(_ship.Velocity.x, 0f, _ship.Velocity.y);
        var fwd2 = SafeNormalize(_ship.Direction);
        var selfFwd = new Vector3(fwd2.x, 0f, fwd2.y);

        var topSpeed = Agent.TopSpeedOf(_ship);
        var maxAccel = _ship.Envelope.Forward > 0f && float.IsFinite(_ship.Envelope.Forward) ? _ship.Envelope.Forward : 0f;
        var turnRate = max(_ship.Envelope.Clockwise, _ship.Envelope.CounterClockwise);
        if (!float.IsFinite(turnRate) || turnRate <= 1e-4f) turnRate = MathF.PI;

        ComputeWeaponEnvelope(out var maxRange, out var preferredRange, out var projectileSpeed, out var canFire);

        var hullRatio = HullRatioOf(_ship);
        var shieldRatio = _ship.Shield == null || _ship.Shield.Broken ? 0f : 1f;
        var heatLoad = clamp(_ship.Heatstroke, 0f, 1f);
        var caps = Capabilities;

        var self = new EinheriSelfState(
            position: selfPos,
            velocity: selfVel,
            forward: selfFwd,
            healthRatio: hullRatio,
            shieldOrArmorRatio: shieldRatio,
            heatOrResourceLoad: heatLoad,
            maxSpeed: topSpeed,
            maxAccel: maxAccel,
            turnRateRadPerSec: turnRate,
            maxWeaponRange: maxRange,
            preferredRange: preferredRange,
            projectileSpeed: projectileSpeed,
            is3D: false,
            canFire: canFire,
            capabilities: caps);

        _contacts.Clear();
        _targets.Clear();
        _emittedHostileOrbitals.Clear();
        _emittedContacts.Clear();

        if (_livingZone)
            TryCompleteActiveScan(out _);

        if (!(_livingZone && _ship.Parent is OrbitalEntity))
        {
            var picture = _view.Picture();
            for (var i = 0; i < picture.Count; i++)
            {
                var contactId = picture[i];
                var ownTrack = _view.TrackOf(_ship, contactId);
                var sideTrack = ownTrack ?? _view.SideTrack(contactId);
                if (sideTrack == null) continue;

                var track = sideTrack.Value;
                var pos = AetheriaEinheriMotionModel.ToVector3(track.Position.xz, _ship.LayerHeight);
                var vel = new Vector3(track.Velocity.x, 0f, track.Velocity.y);

                EinheriContactFlags flags;
                float uncertainty;
                if (ownTrack != null)
                {
                    var hasLos = _motionModel.HasLineOfSight(selfPos, pos);
                    var canEngage = _view.Sees(_ship, contactId);
                    flags = EinheriContactFlags.Visible | EinheriContactFlags.IsThreatening |
                            (canEngage ? EinheriContactFlags.CanEngage : EinheriContactFlags.None) |
                            (hasLos ? EinheriContactFlags.HasLineOfSight : EinheriContactFlags.None);
                    uncertainty = 0f;
                }
                else
                {
                    flags = EinheriContactFlags.BearingOnly | EinheriContactFlags.IsThreatening;
                    uncertainty = float.PositiveInfinity;
                }

                var isPriority = _isPriorityObjective != null && _view.Matches(contactId, _isPriorityObjective);
                if (isPriority)
                    flags |= EinheriContactFlags.IsPriority;

                var isStation = _view.TryGetOrbitalEntity(contactId, out var orbital);
                if (isStation && orbital != null)
                    _emittedHostileOrbitals.Add(orbital);
                var handle = _livingZone && isStation && orbital != null
                    ? RecordStationContactHandle(orbital, contactId)
                    : GetOrAddContactHandle(contactId);
                _emittedContacts.Add(contactId);
                _targets[handle] = TargetEntry.ForContact(contactId);
                _contacts.Add(new EinheriContact(
                    handleId: handle,
                    kind: isStation ? EinheriContactKind.Structure : EinheriContactKind.HostileCombatant,
                    flags: flags,
                    position: pos,
                    velocity: vel,
                    aimPosition: pos,
                    // Unknown-until-scanned sentinel: Pass 1 never leaks ground-truth enemy hull/facility state.
                    healthRatio: 1f,
                    threatScore: 0.75f,
                    valueScore: isPriority ? 2.0f : 0.5f,
                    smartObject: SmartObjectSnapshot.Empty,
                    positionUncertaintyM: uncertainty,
                    isLiveSensed: true));
            }

            var haulOrder = _ship.Haul.IsSet() && _ship.ItemManager != null
                ? HaulRun.OrderOf(_ship.ItemManager, _ship.Haul.Key)
                : null;
            var haulWaypoint = haulOrder != null && zone != null
                ? HaulRun.Waypoint(_ship, haulOrder)
                : default;

            if (_livingZone)
            {
                var visible = _view.VisibleContacts();
                for (var i = 0; i < visible.Count; i++)
                {
                    var contactId = visible[i];
                    if (_emittedContacts.Contains(contactId)) continue;

                    var track = _view.TrackOf(_ship, contactId);
                    if (track == null) continue;

                    var pos = AetheriaEinheriMotionModel.ToVector3(track.Value.Position.xz, _ship.LayerHeight);
                    var vel = new Vector3(track.Value.Velocity.x, 0f, track.Value.Velocity.y);
                    var hasLos = _motionModel.HasLineOfSight(selfPos, pos);
                    var baseFlags = EinheriContactFlags.Visible | (hasLos ? EinheriContactFlags.HasLineOfSight : EinheriContactFlags.None);

                    if (_view.TryGetOrbitalEntity(contactId, out var station))
                    {
                        if (_emittedHostileOrbitals.Contains(station)) continue;
                        var isHaulTarget = haulWaypoint is { Hop: null } wp && wp.Orbit.Equals(station.OrbitData);
                        var stationHandle = RecordStationContactHandle(station, contactId);
                        var stationFlags = baseFlags | (isHaulTarget ? EinheriContactFlags.IsPriority : EinheriContactFlags.None);
                        // Unscanned living-zone stations must not leak docking-bay presence or route-target metadata via valueScore.
                        const float valueScore = 1.0f;

                        _targets[stationHandle] = TargetEntry.ForStation(station, contactId);
                        _contacts.Add(new EinheriContact(
                            handleId: stationHandle,
                            kind: EinheriContactKind.Objective,
                            flags: stationFlags,
                            position: pos,
                            velocity: vel,
                            aimPosition: pos,
                            healthRatio: 1f,
                            valueScore: valueScore,
                            smartObject: SmartObjectSnapshot.Empty));
                    }
                    else
                    {
                        var shipHandle = GetOrAddContactHandle(contactId);
                        _targets[shipHandle] = TargetEntry.ForNeutralShip(contactId);
                        _contacts.Add(new EinheriContact(
                            handleId: shipHandle,
                            kind: EinheriContactKind.Unknown,
                            flags: baseFlags,
                            position: pos,
                            velocity: vel,
                            aimPosition: pos,
                            healthRatio: 1f,
                            threatScore: 0f,
                            valueScore: 0.4f,
                            smartObject: SmartObjectSnapshot.Empty,
                            positionUncertaintyM: 0f,
                            isLiveSensed: true));
                    }
                }
            }
            else
            {
                for (var i = 0; i < _ship.VisibleEntities.Count; i++)
                {
                    if (_ship.VisibleEntities[i] is Ship otherShip)
                    {
                        if (ReferenceEquals(otherShip, _ship) || _ship.VisibleEnemies.Contains(otherShip)) continue;
                        var isPriority = _isPriorityObjective != null && _isPriorityObjective(otherShip);
                        var isAllied = isPriority ||
                                       (_ship.Faction != null && ReferenceEquals(_ship.Faction, otherShip.Faction)) ||
                                       _ship.IffOverride(otherShip) == false;
                        if (!isAllied) continue;

                        var allyPos = new Vector3(otherShip.Position.x, _ship.LayerHeight, otherShip.Position.z);
                        var allyVel = new Vector3(otherShip.Velocity.x, 0f, otherShip.Velocity.y);
                        var allyHasLos = _motionModel.HasLineOfSight(selfPos, allyPos);
                        var allyFlags = EinheriContactFlags.Visible |
                                        (allyHasLos ? EinheriContactFlags.HasLineOfSight : EinheriContactFlags.None) |
                                        (isPriority ? EinheriContactFlags.IsPriority : EinheriContactFlags.None);
                        var allyHandle = GetOrAddObjectHandle(otherShip);
                        _targets[allyHandle] = TargetEntry.ForAlliedShip(otherShip);
                        _contacts.Add(new EinheriContact(
                            handleId: allyHandle,
                            kind: EinheriContactKind.AlliedCombatant,
                            flags: allyFlags,
                            position: allyPos,
                            velocity: allyVel,
                            aimPosition: allyPos,
                            healthRatio: HullRatioOf(otherShip),
                            valueScore: isPriority ? 2.0f : 0.5f,
                            smartObject: SmartObjectSnapshot.Empty));
                        continue;
                    }

                    if (!(_ship.VisibleEntities[i] is OrbitalEntity station)) continue;
                    if (_ship.VisibleEnemies.Contains(station) || _emittedHostileOrbitals.Contains(station)) continue;

                    var pos = new Vector3(station.Position.x, _ship.LayerHeight, station.Position.z);
                    var vel = new Vector3(station.Velocity.x, 0f, station.Velocity.y);
                    var hasLos = _motionModel.HasLineOfSight(selfPos, pos);
                    var baseFlags = EinheriContactFlags.Visible | (hasLos ? EinheriContactFlags.HasLineOfSight : EinheriContactFlags.None);
                    var isHaulTarget = haulWaypoint is { Hop: null } wp && wp.Orbit.Equals(station.OrbitData);
                    var isPriorityStation = isHaulTarget || (_isPriorityObjective != null && _isPriorityObjective(station));

                    var hasFacilities = false;
                    for (var e = 0; e < station.Equipment.Count; e++)
                    {
                        var eq = station.Equipment[e];
                        var facility = eq.Behaviors?.OfType<Facility>().FirstOrDefault();
                        if (facility == null) continue;
                        hasFacilities = true;

                        var facHandle = GetOrAddObjectHandle(eq);
                        var facSnap = AetheriaSmartObjects.SnapshotOf(eq, facility);
                        _targets[facHandle] = TargetEntry.ForFacility(station, eq, facility);
                        _contacts.Add(new EinheriContact(
                            handleId: facHandle,
                            kind: EinheriContactKind.Objective,
                            flags: baseFlags,
                            position: pos,
                            velocity: vel,
                            aimPosition: pos,
                            healthRatio: ArmorRatioOf(station),
                            valueScore: 0.5f,
                            smartObject: facSnap));
                    }

                    if (station.DockingBays.Count > 0 || !hasFacilities)
                    {
                        var stationHandle = GetOrAddObjectHandle(station);
                        var stationSnap = station.DockingBays.Count > 0
                            ? AetheriaSmartObjects.SnapshotOf(station)
                            : SmartObjectSnapshot.Empty;
                        var stationFlags = baseFlags | (isPriorityStation ? EinheriContactFlags.IsPriority : EinheriContactFlags.None);
                        var valueScore = isPriorityStation ? 2.0f : (station.DockingBays.Count > 0 ? 1.0f : 0.4f);

                        _targets[stationHandle] = TargetEntry.ForStation(station);
                        _contacts.Add(new EinheriContact(
                            handleId: stationHandle,
                            kind: EinheriContactKind.Objective,
                            flags: stationFlags,
                            position: pos,
                            velocity: vel,
                            aimPosition: pos,
                            healthRatio: ArmorRatioOf(station),
                            valueScore: valueScore,
                            smartObject: stationSnap));
                    }
                }
            }
        }

        if (zone != null)
        {
            var layerY = _ship.LayerHeight;
            var detectThreshold = _ship.ItemManager?.GameplaySettings?.TargetDetectionInfoThreshold ?? 0.5f;

            for (var i = 0; i < zone.FloatingItems.Count; i++)
            {
                var floating = zone.FloatingItems[i];
                var pos = new Vector3(floating.Body.Position.x, layerY, floating.Body.Position.y);
                if (!CanDetectFloatingItem(selfPos, pos, floating.Body.Position, detectThreshold)) continue;

                var handle = GetOrAddObjectHandle(floating);
                var vel = new Vector3(floating.Body.TotalVelocity.x, 0f, floating.Body.TotalVelocity.y);
                var claimed = floating.Holder == null
                    ? 0ul
                    : (ReferenceEquals(floating.Holder, _ship) ? _actorId : OtherActorClaimId);

                _targets[handle] = TargetEntry.ForLoot(floating);
                _contacts.Add(new EinheriContact(
                    handleId: handle,
                    kind: EinheriContactKind.LootDrop,
                    flags: EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight,
                    position: pos,
                    velocity: vel,
                    aimPosition: pos,
                    valueScore: 0.6f,
                    lootCategory: ClassifyLoot(floating.Item),
                    claimedByActorId: claimed));
            }

            for (var i = 0; i < zone.Mines.Count; i++)
            {
                var mine = zone.Mines[i];
                var pos = new Vector3(mine.Body.Position.x, layerY, mine.Body.Position.y);
                if (!_motionModel.HasLineOfSight(selfPos, pos)) continue;
                if (_ship.PassiveInfo(mine.Body.Position, MineSensorSignature) <= detectThreshold) continue;

                var handle = GetOrAddObjectHandle(mine);
                var vel = new Vector3(mine.Body.TotalVelocity.x, 0f, mine.Body.TotalVelocity.y);
                var flags = EinheriContactFlags.Visible | EinheriContactFlags.HasLineOfSight | EinheriContactFlags.IsThreatening;

                _targets[handle] = TargetEntry.ForMine(mine);
                _contacts.Add(new EinheriContact(
                    handleId: handle,
                    kind: EinheriContactKind.OrdnanceThreat,
                    flags: flags,
                    position: pos,
                    velocity: vel,
                    aimPosition: pos,
                    threatScore: 1.0f));
            }
        }

        PruneDeadHandles(zone);

        var zonePressure = BuildZonePressure();
        ReadOnlySpan<EinheriContact> span;
        if (_contacts.Count == 0)
        {
            span = ReadOnlySpan<EinheriContact>.Empty;
        }
        else
        {
            if (_contactBuffer.Length < _contacts.Count)
                _contactBuffer = new EinheriContact[_contacts.Count];
            _contacts.CopyTo(_contactBuffer, 0);
            span = new ReadOnlySpan<EinheriContact>(_contactBuffer, 0, _contacts.Count);
        }

        return new EinheriObservation(tick, self, span, zonePressure, _lastFeedback, _motionModel, AetheriaSmartObjects.Ontology);
    }

    public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
    {
        var obs = Observe();
        if (intent.Kind == TacticalIntentKind.InteractObjective)
        {
            if (intent.TargetHandle == 0 || !_targets.TryGetValue(intent.TargetHandle, out var entry))
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);

            if (entry.Kind != TargetKind.Station && entry.Kind != TargetKind.Facility)
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);

            if (!_livingZone)
            {
                var snap = SnapshotOfEntry(entry);
                var worldEffects = snap.HasArchetype ? AetheriaSmartObjects.Ontology.GetWorldEffects(snap) : SmartObjectWorldEffects.None;

                if (intent.Affordance.IsValid)
                {
                    var reason = EinheriFailureReason.InvalidTarget;
                    if (!snap.HasArchetype || !AetheriaSmartObjects.Ontology.CanExecute(snap, intent.Affordance, Capabilities, default, out reason))
                    {
                        if ((worldEffects & SmartObjectWorldEffects.BlocksNavigation) != 0)
                            return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Obstructed);
                        return EinheriAffordanceEstimate.Unavailable(reason);
                    }
                }
                else if ((worldEffects & SmartObjectWorldEffects.BlocksNavigation) != 0)
                {
                    return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Obstructed);
                }
            }

            if (entry.Kind != TargetKind.Station ||
                (intent.Affordance.IsValid && intent.Affordance != AetheriaSmartObjects.DockStation.ToHandle()))
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.UnsupportedCapability);

            var station = entry.Station;
            var selfPos = new Vector3(_ship.Position.x, _ship.LayerHeight, _ship.Position.z);
            var stationPos = new Vector3(station.Position.x, _ship.LayerHeight, station.Position.z);
            if (!_motionModel.EstimateReach(selfPos, stationPos).IsReachable)
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.Unreachable);

            var dockingDist = _ship.ItemManager?.GameplaySettings?.DockingDistance ?? 60f;
            var dist = length(station.Position.xz - _ship.Position.xz);
            if (dist > dockingDist)
                return EinheriAffordanceEstimate.Of(0.35f, EinheriFailureReason.OutOfRange);

            var order = _ship.Haul.IsSet() && _ship.ItemManager != null
                ? HaulRun.OrderOf(_ship.ItemManager, _ship.Haul.Key)
                : null;
            return order != null && HaulRun.CanCall(_ship, station, order)
                ? EinheriAffordanceEstimate.Full
                : EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.PreconditionNotMet);
        }

        if (intent.Kind == TacticalIntentKind.OrbitOrFlank &&
            intent.TargetHandle != 0 &&
            _targets.TryGetValue(intent.TargetHandle, out var orbitEntry) &&
            (orbitEntry.Kind == TargetKind.NeutralShip ||
             orbitEntry.Kind == TargetKind.AlliedShip ||
             orbitEntry.Kind == TargetKind.Station))
        {
            return TryResolveNonHostileOrbitTarget(in orbitEntry, out _, out _)
                ? EinheriAffordanceEstimate.Full
                : EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
        }

        return EinheriAffordance.Estimate(Capabilities, in intent, in obs);
    }

    public EinheriExecutionFeedback Execute(in TacticalIntent intent)
    {
        _lastFeedback = ExecuteCore(in intent);
        return _lastFeedback;
    }

    private EinheriExecutionFeedback ExecuteCore(in TacticalIntent intent)
    {
        if (_targets.Count == 0) Observe();

        if (intent.Kind != TacticalIntentKind.LootNearest)
        {
            _ship.Command.Tractor = 0f;
            ResetActiveLootState();
        }

        switch (intent.Kind)
        {
            case TacticalIntentKind.Hold:
                if (_livingZone && _scanTarget.HasValue)
                    return ExecuteScanHold(in intent);
                _ship.Command.Movement = float2.zero;
                _ship.Command.Turn = IsFinite(intent.TargetPosition) && lengthsq(XzOf(intent.TargetPosition) - _ship.Position.xz) > 1e-4f
                    ? TurnCommand.Toward(XzOf(intent.TargetPosition) - _ship.Position.xz)
                    : TurnCommand.OfRate(0f);
                ApplyManeuverFirePolicy(intent.FirePolicy, allowAimOverride: true);
                return EinheriExecutionFeedback.Accepted(TacticalIntentKind.Hold);

            case TacticalIntentKind.MoveTo:
                if (_livingZone && _scanTarget.HasValue && intent.TargetHandle == _scanTargetHandle)
                    return ExecuteScanHold(in intent);
                return ExecuteMoveTo(in intent);

            case TacticalIntentKind.RetreatAndRepair:
                return ExecuteRetreatAndRepair(in intent);

            case TacticalIntentKind.EngageTarget:
            case TacticalIntentKind.AttackStructure:
            case TacticalIntentKind.OrbitOrFlank:
                return ExecuteCombat(in intent);

            case TacticalIntentKind.LootNearest:
                return ExecuteLoot(in intent);

            case TacticalIntentKind.InteractObjective:
                return ExecuteInteractObjective(in intent);

            case TacticalIntentKind.RawOverride:
                ApplyRawOverride(in intent.RawInput);
                return EinheriExecutionFeedback.Accepted(TacticalIntentKind.RawOverride);

            default:
                StopAllActuators();
                return new EinheriExecutionFeedback(
                    intent.Kind,
                    EinheriIntentStatus.Unsupported,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.UnsupportedCapability,
                    isTerminal: true);
        }
    }

    private EinheriExecutionFeedback ExecuteMoveTo(in TacticalIntent intent)
    {
        var selfPos = new Vector3(_ship.Position.x, _ship.LayerHeight, _ship.Position.z);
        var reach = _motionModel.EstimateReach(selfPos, intent.TargetPosition);
        if (!reach.IsReachable)
        {
            StopAllActuators();
            return EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.MoveTo,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.Unreachable,
                isTerminal: true);
        }

        if (intent.TargetHandle != 0 && _targets.TryGetValue(intent.TargetHandle, out var entry))
        {
            if (!_livingZone)
            {
                var snap = SnapshotOfEntry(entry);
                if (snap.HasArchetype && (AetheriaSmartObjects.Ontology.GetWorldEffects(snap) & SmartObjectWorldEffects.BlocksNavigation) != 0)
                {
                    StopAllActuators();
                    return BlockedByObstacle(TacticalIntentKind.MoveTo, intent.TargetHandle, intent.TargetHandle, intent.TargetPosition);
                }
            }
        }

        var targetXz = XzOf(intent.TargetPosition);
        if (TryCommandWormholeJumpIfTarget(targetXz, out var blockedNullContents))
        {
            ReleaseAllWeapons();
            return EinheriExecutionFeedback.Completed(TacticalIntentKind.MoveTo, intent.TargetHandle);
        }

        if (blockedNullContents)
        {
            StopAllActuators();
            return EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.MoveTo,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.PreconditionNotMet,
                isTerminal: true);
        }

        CommandOrbitalVelocity(targetXz, float2.zero, intent.SpeedScale, matchTargetVelocity: true);
        ApplyManeuverFirePolicy(intent.FirePolicy, allowAimOverride: true);
        var dist = length(targetXz - _ship.Position.xz);
        return dist <= ArrivalTolerance
            ? EinheriExecutionFeedback.Completed(TacticalIntentKind.MoveTo, intent.TargetHandle)
            : new EinheriExecutionFeedback(TacticalIntentKind.MoveTo, EinheriIntentStatus.InProgress, intent.TargetHandle);
    }

    private EinheriExecutionFeedback ExecuteRetreatAndRepair(in TacticalIntent intent)
    {
        var selfPos = new Vector3(_ship.Position.x, _ship.LayerHeight, _ship.Position.z);
        if (!_motionModel.EstimateReach(selfPos, intent.TargetPosition).IsReachable)
        {
            StopAllActuators();
            return EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.RetreatAndRepair,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.Unreachable,
                isTerminal: true);
        }

        if (_ship.Heatstroke > 0.1f && !_ship.HasActiveConsumable(b => b is VapourDumpData))
        {
            var vent = _ship.FirstCarriedConsumable(b => b is VapourDumpData);
            if (vent != null) _ship.Command.Use(vent);
        }

        var targetXz = XzOf(intent.TargetPosition);
        CommandOrbitalVelocity(targetXz, float2.zero, intent.SpeedScale, matchTargetVelocity: true);
        ApplyManeuverFirePolicy(intent.FirePolicy, allowAimOverride: true);
        var dist = length(targetXz - _ship.Position.xz);
        return dist <= ArrivalTolerance
            ? EinheriExecutionFeedback.Completed(TacticalIntentKind.RetreatAndRepair, intent.TargetHandle)
            : new EinheriExecutionFeedback(TacticalIntentKind.RetreatAndRepair, EinheriIntentStatus.InProgress, intent.TargetHandle);
    }

    private EinheriExecutionFeedback ExecuteCombat(in TacticalIntent intent)
    {
        _ship.Command.Tractor = 0f;
        ResetActiveLootState();

        if (intent.TargetHandle == 0 || !_targets.TryGetValue(intent.TargetHandle, out var entry))
        {
            StopAllActuators();
            return EinheriExecutionFeedback.InvalidHandle(intent.Kind, intent.TargetHandle);
        }

        bool isOrbitOrFlank = intent.Kind == TacticalIntentKind.OrbitOrFlank;
        if (entry.Kind != TargetKind.HostileContact)
        {
            if (!isOrbitOrFlank ||
                (entry.Kind != TargetKind.NeutralShip &&
                 entry.Kind != TargetKind.AlliedShip &&
                 entry.Kind != TargetKind.Station))
            {
                StopAllActuators();
                return EinheriExecutionFeedback.InvalidHandle(intent.Kind, intent.TargetHandle);
            }

            if (!TryResolveNonHostileOrbitTarget(in entry, out var targetPos, out var targetVel))
            {
                StopAllActuators();
                return EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.InvalidTarget,
                    isTerminal: true);
            }

            var nhMoveGoal = intent.TargetPosition;
            var nhAimPos = intent.SecondaryPosition;
            if (!IsFinite(nhMoveGoal)) nhMoveGoal = AetheriaEinheriMotionModel.ToVector3(targetPos.xz, _ship.LayerHeight);
            if (!IsFinite(nhAimPos)) nhAimPos = AetheriaEinheriMotionModel.ToVector3(targetPos.xz, _ship.LayerHeight);

            CommandOrbitalVelocity(XzOf(nhMoveGoal), targetVel, intent.SpeedScale, matchTargetVelocity: false, faceTarget: XzOf(nhAimPos));

            var nhToAim = new float3(nhAimPos.X - _ship.Position.x, targetPos.y - _ship.Position.y, nhAimPos.Z - _ship.Position.z);
            if (TryNormalize(nhToAim, out var nhUnitAim))
                _ship.Command.Aim = nhUnitAim;

            ReleaseAllWeapons();
            return new EinheriExecutionFeedback(intent.Kind, EinheriIntentStatus.InProgress, intent.TargetHandle);
        }

        if (!_view.Sees(_ship, entry.Contact))
        {
            StopAllActuators();
            return EinheriExecutionFeedback.Blocked(
                intent.Kind,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.InvalidTarget,
                isTerminal: true);
        }

        var track = _view.TrackOf(_ship, entry.Contact);
        if (track == null)
        {
            StopAllActuators();
            return EinheriExecutionFeedback.Blocked(
                intent.Kind,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.InvalidTarget,
                isTerminal: true);
        }

        _view.Designate(_ship, entry.Contact);

        var moveGoal = intent.Kind == TacticalIntentKind.OrbitOrFlank
            ? intent.TargetPosition
            : intent.SecondaryPosition;
        var aimPos = intent.Kind == TacticalIntentKind.OrbitOrFlank
            ? intent.SecondaryPosition
            : intent.TargetPosition;

        if (!IsFinite(moveGoal)) moveGoal = AetheriaEinheriMotionModel.ToVector3(track.Value.Position.xz, _ship.LayerHeight);
        if (!IsFinite(aimPos)) aimPos = AetheriaEinheriMotionModel.ToVector3(track.Value.Position.xz, _ship.LayerHeight);

        var goalXz = XzOf(moveGoal);
        CommandOrbitalVelocity(goalXz, track.Value.Velocity, intent.SpeedScale, matchTargetVelocity: false, faceTarget: XzOf(aimPos));

        var toAim = new float3(aimPos.X - _ship.Position.x, track.Value.Position.y - _ship.Position.y, aimPos.Z - _ship.Position.z);
        if (TryNormalize(toAim, out var unitAim))
            _ship.Command.Aim = unitAim;

        ApplyWeaponFirePolicy(entry.Contact, intent.FirePolicy);

        return new EinheriExecutionFeedback(intent.Kind, EinheriIntentStatus.InProgress, intent.TargetHandle);
    }

    private bool TryResolveNonHostileOrbitTarget(in TargetEntry entry, out float3 targetPos, out float2 targetVel)
    {
        if (entry.Kind == TargetKind.AlliedShip)
        {
            if (entry.AlliedShip != null && _ship.VisibleEntities.Contains(entry.AlliedShip))
            {
                targetPos = entry.AlliedShip.Position;
                targetVel = entry.AlliedShip.Velocity;
                return true;
            }
            targetPos = default;
            targetVel = default;
            return false;
        }

        var nonHostileTrack = _view.TrackOf(_ship, entry.Contact);
        if (nonHostileTrack.HasValue)
        {
            targetPos = nonHostileTrack.Value.Position;
            targetVel = nonHostileTrack.Value.Velocity;
            return true;
        }

        if (entry.Station != null && _ship.VisibleEntities.Contains(entry.Station))
        {
            targetPos = entry.Station.Position;
            targetVel = entry.Station.Velocity;
            return true;
        }

        targetPos = default;
        targetVel = default;
        return false;
    }

    private EinheriExecutionFeedback ExecuteLoot(in TacticalIntent intent)
    {
        if (_activeLootCollected && _activeLootId.HasValue)
        {
            var matchesCollected = intent.TargetHandle != 0
                ? intent.TargetHandle == _activeLootHandle
                : (intent.LootFilter & _activeLootCategory) != 0;
            if (matchesCollected)
            {
                _ship.Command.Tractor = 0f;
                ResetActiveLootState();
                return EinheriExecutionFeedback.Completed(TacticalIntentKind.LootNearest, intent.TargetHandle);
            }

            if (intent.TargetHandle == 0)
                ResetActiveLootState();
        }

        var zone = _ship.Zone;
        FloatingItem loot = null;
        if (intent.TargetHandle != 0)
        {
            if (!_targets.TryGetValue(intent.TargetHandle, out var entry) || entry.Kind != TargetKind.Loot)
            {
                StopAllActuators();
                ResetActiveLootState();
                return EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.LootNearest, intent.TargetHandle);
            }

            loot = entry.Loot;
            if (zone == null || !zone.FloatingItems.Contains(loot))
            {
                StopAllActuators();
                ResetActiveLootState();
                return EinheriExecutionFeedback.Blocked(
                    TacticalIntentKind.LootNearest,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.InvalidTarget,
                    isTerminal: true);
            }
        }
        else if (zone != null)
        {
            var selfPos = new Vector3(_ship.Position.x, _ship.LayerHeight, _ship.Position.z);
            var layerY = _ship.LayerHeight;
            var detectThreshold = _ship.ItemManager?.GameplaySettings?.TargetDetectionInfoThreshold ?? 0.5f;
            var bestDistSq = float.PositiveInfinity;
            foreach (var item in zone.FloatingItems)
            {
                if (item.Holder != null && !ReferenceEquals(item.Holder, _ship)) continue;
                if (intent.LootFilter != EinheriLootFilter.Any && (ClassifyLoot(item.Item) & intent.LootFilter) == 0) continue;
                var itemPos = new Vector3(item.Body.Position.x, layerY, item.Body.Position.y);
                if (!CanDetectFloatingItem(selfPos, itemPos, item.Body.Position, detectThreshold)) continue;
                var dSq = lengthsq(item.Body.Position - _ship.Position.xz);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    loot = item;
                }
            }
        }

        if (loot == null)
        {
            StopAllActuators();
            ResetActiveLootState();
            return EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.LootNearest,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.InvalidTarget,
                isTerminal: true);
        }

        if (loot.Holder != null && !ReferenceEquals(loot.Holder, _ship))
        {
            StopAllActuators();
            ResetActiveLootState();
            return EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.LootNearest,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.ClaimedByOther);
        }

        var hasActivePickup = _ship.GetBehaviors<Pickup>().Any(p => p.Item != null && p.Item.Active.Value);
        var hasCargoSpace = loot.Item != null && _ship.CargoBays.Any(bay => bay.TryFindSpace(loot.Item));
        if (!hasActivePickup || !hasCargoSpace)
        {
            StopAllActuators();
            ResetActiveLootState();
            return EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.LootNearest,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.PreconditionNotMet,
                isTerminal: true);
        }

        if (!_activeLootId.HasValue || !_activeLootId.Value.Equals(loot.Id))
        {
            _activeLootId = loot.Id;
            _activeLootHandle = intent.TargetHandle;
            _activeLootCategory = ClassifyLoot(loot.Item);
            _activeLootCollected = false;
        }
        else if (intent.TargetHandle != 0)
        {
            _activeLootHandle = intent.TargetHandle;
        }

        CommandOrbitalVelocity(loot.Body.Position, loot.Body.TotalVelocity, intent.SpeedScale, matchTargetVelocity: true, faceTarget: loot.Body.Position);

        var toAimXz = loot.Body.Position - _ship.Position.xz;
        if (TryNormalize(toAimXz, out var aimDir))
        {
            _ship.Command.Aim = new float3(aimDir.x, 0f, aimDir.y);
        }
        else
        {
            var fwd = SafeNormalize(_ship.Direction);
            _ship.Command.Aim = new float3(fwd.x, 0f, fwd.y);
        }
        _ship.Command.Tractor = 1f;
        ApplyManeuverFirePolicy(intent.FirePolicy, allowAimOverride: false);

        return new EinheriExecutionFeedback(TacticalIntentKind.LootNearest, EinheriIntentStatus.InProgress, intent.TargetHandle);
    }

    private EinheriExecutionFeedback ExecuteInteractObjective(in TacticalIntent intent)
    {
        if (intent.TargetHandle == 0 || !_targets.TryGetValue(intent.TargetHandle, out var entry))
        {
            StopAllActuators();
            return EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.InteractObjective, intent.TargetHandle);
        }

        if (entry.Kind != TargetKind.Station && entry.Kind != TargetKind.Facility)
        {
            StopAllActuators();
            return EinheriExecutionFeedback.InvalidHandle(TacticalIntentKind.InteractObjective, intent.TargetHandle);
        }

        var station = entry.Station;
        if (!_livingZone)
        {
            var snap = SnapshotOfEntry(entry);
            var worldEffects = snap.HasArchetype ? AetheriaSmartObjects.Ontology.GetWorldEffects(snap) : SmartObjectWorldEffects.None;

            if (intent.Affordance.IsValid)
            {
                var reason = EinheriFailureReason.InvalidTarget;
                if (!snap.HasArchetype || !AetheriaSmartObjects.Ontology.CanExecute(snap, intent.Affordance, Capabilities, default, out reason))
                {
                    StopAllActuators();
                    if ((worldEffects & SmartObjectWorldEffects.BlocksNavigation) != 0)
                        return BlockedByObstacle(TacticalIntentKind.InteractObjective, intent.TargetHandle, intent.TargetHandle, AetheriaEinheriMotionModel.ToVector3(station.Position.xz, _ship.LayerHeight));

                    return EinheriExecutionFeedback.Blocked(
                        TacticalIntentKind.InteractObjective,
                        intent.TargetHandle,
                        failureReason: reason,
                        isTerminal: true);
                }
            }
            else if ((worldEffects & SmartObjectWorldEffects.BlocksNavigation) != 0)
            {
                StopAllActuators();
                return BlockedByObstacle(TacticalIntentKind.InteractObjective, intent.TargetHandle, intent.TargetHandle, AetheriaEinheriMotionModel.ToVector3(station.Position.xz, _ship.LayerHeight));
            }
        }

        if (entry.Kind != TargetKind.Station ||
            (intent.Affordance.IsValid && intent.Affordance != AetheriaSmartObjects.DockStation.ToHandle()))
        {
            StopAllActuators();
            return new EinheriExecutionFeedback(
                TacticalIntentKind.InteractObjective,
                EinheriIntentStatus.Unsupported,
                intent.TargetHandle,
                failureReason: EinheriFailureReason.UnsupportedCapability,
                isTerminal: true);
        }

        var stationXz = station.Position.xz;
        var dockingDist = _ship.ItemManager?.GameplaySettings?.DockingDistance ?? 60f;
        var dist = length(stationXz - _ship.Position.xz);

        if (dist > dockingDist)
        {
            CommandOrbitalVelocity(stationXz, station.Velocity, intent.SpeedScale, matchTargetVelocity: true);
            ApplyManeuverFirePolicy(intent.FirePolicy, allowAimOverride: true);
            return new EinheriExecutionFeedback(TacticalIntentKind.InteractObjective, EinheriIntentStatus.InProgress, intent.TargetHandle);
        }

        var order = _ship.Haul.IsSet() && _ship.ItemManager != null
            ? HaulRun.OrderOf(_ship.ItemManager, _ship.Haul.Key)
            : null;
        if (order != null && HaulRun.CanCall(_ship, station, order))
        {
            StopAllActuators();
            _ship.Command.Call(station.OrbitData);
            return EinheriExecutionFeedback.Completed(TacticalIntentKind.InteractObjective, intent.TargetHandle);
        }

        StopAllActuators();
        return EinheriExecutionFeedback.Blocked(
            TacticalIntentKind.InteractObjective,
            intent.TargetHandle,
            failureReason: EinheriFailureReason.PreconditionNotMet,
            isTerminal: true);
    }

    private void ApplyRawOverride(in EinheriRawInput raw)
    {
        _ship.Command.Tractor = 0f;
        _ship.Command.Movement = new float2(clamp(raw.MoveAxis.X, -1f, 1f), clamp(raw.MoveAxis.Z, -1f, 1f));
        if (raw.HasAimDirection && IsFinite(raw.AimDirection))
        {
            var aimDir = new float2(raw.AimDirection.X, raw.AimDirection.Z);
            if (TryNormalize(aimDir, out var unitDir2))
                _ship.Command.Turn = TurnCommand.Toward(unitDir2);

            var aim3 = new float3(raw.AimDirection.X, raw.AimDirection.Y, raw.AimDirection.Z);
            if (TryNormalize(aim3, out var unitAim3))
                _ship.Command.Aim = unitAim3;
        }

        foreach (var weapon in _ship.Weapons)
        {
            if (raw.PrimaryFire > 0.5f && weapon.Item != null && weapon.Item.Active.Value)
                _ship.Command.Pull(weapon);
            else
                _ship.Command.Release(weapon);
        }
    }

    private bool TryCommandWormholeJumpIfTarget(float2 targetXz, out bool blockedNullContents)
    {
        blockedNullContents = false;
        var zone = _ship.Zone;
        if (zone == null || zone.GalaxyZone == null || _ship.WormholeAnimationInProgress)
            return false;

        var exitRadius = _ship.ItemManager?.GameplaySettings?.WormholeExitRadius ?? 50f;
        var ratio = _ship.ItemManager?.GameplaySettings?.WormholeDistanceRatio;
        foreach (var adjacent in zone.GalaxyZone.AdjacentZones)
        {
            if (!AetheriaEinheriMotionModel.TryGetWormholePosition(zone, adjacent, out var gatePos, ratio))
                continue;
            if (length(targetXz - gatePos) > 5f)
                continue;
            if (length(_ship.Position.xz - gatePos) >= exitRadius)
                continue;

            if (adjacent.Contents == null)
            {
                blockedNullContents = true;
                return false;
            }

            var reach = _motionModel.EstimateReachToZone(adjacent);
            if (reach.IsReachable && reach.UsesDiscontinuousJump)
            {
                _ship.Command.Jump(adjacent);
                return true;
            }
        }

        return false;
    }

    private void CommandOrbitalVelocity(float2 targetXz, float2 targetVelXz, float speedScale, bool matchTargetVelocity, float2? faceTarget = null)
    {
        var topSpeed = Agent.TopSpeedOf(_ship) * clamp(float.IsFinite(speedScale) ? speedScale : 1f, 0f, 1f);
        var desiredVelocity = OrbitalNavigation.DesiredVelocity(_ship, targetXz, targetVelXz, topSpeed, matchTargetVelocity);
        var deltaV = desiredVelocity - _ship.Velocity;
        var deltaVMag = length(deltaV);

        if (deltaVMag <= ThrustDeltaThreshold)
        {
            _ship.Command.Movement = float2.zero;
            if (faceTarget is float2 face && lengthsq(face - _ship.Position.xz) > 1e-4f)
                _ship.Command.Turn = TurnCommand.Toward(face - _ship.Position.xz);
            else
                _ship.Command.Turn = TurnCommand.OfRate(0f);
            return;
        }

        var deltaDir = deltaV / deltaVMag;
        var forward = SafeNormalize(_ship.Direction);
        var right = forward.Rotate(ItemRotation.Clockwise);
        _ship.Command.Movement = new float2(dot(right, deltaDir), dot(forward, deltaDir));
        _ship.Command.Turn = TurnCommand.Toward(faceTarget is float2 look && lengthsq(look - _ship.Position.xz) > 1e-4f
            ? look - _ship.Position.xz
            : deltaDir);
    }

    private void ReleaseAllWeapons()
    {
        foreach (var weapon in _ship.Weapons)
            _ship.Command.Release(weapon);
    }

    private void StopAllActuators()
    {
        ReleaseAllWeapons();
        _ship.Command.Movement = float2.zero;
        _ship.Command.Turn = TurnCommand.OfRate(0f);
        _ship.Command.Tractor = 0f;
    }

    private uint CurrentTickNumber()
    {
        var dt = SimClock.GameStep;
        var zone = _ship.Zone;
        return dt > 0f ? (uint)Math.Max(0L, (long)Math.Round((zone?.ExactTime ?? 0.0) / dt)) : 0u;
    }

    private void ApplyWeaponFirePolicy(PilotView.ContactId contact, EinheriFirePolicy policy)
    {
        if (policy == EinheriFirePolicy.HoldFire)
        {
            ReleaseAllWeapons();
            return;
        }

        var minHitProb = _ship.ItemManager?.GameplaySettings?.AgentMinHitProbability ?? 0.2f;
        var burstWindowOpen = (CurrentTickNumber() % 6u) < 3u;
        foreach (var weapon in _ship.Weapons)
        {
            if (weapon.Item == null || !weapon.Item.Active.Value)
            {
                _ship.Command.Release(weapon);
                continue;
            }

            if (!_view.Designated(_ship, weapon, contact) || _view.Refuses(_ship, weapon, contact))
            {
                _ship.Command.Release(weapon);
                continue;
            }

            bool shouldFire;
            switch (policy)
            {
                case EinheriFirePolicy.FireAtWill:
                    shouldFire = true;
                    break;
                case EinheriFirePolicy.FireWhenAligned:
                    shouldFire = _view.Fires(_ship, weapon, contact, minHitProb, null);
                    break;
                case EinheriFirePolicy.Burst:
                    shouldFire = burstWindowOpen && _ship.Heatstroke < 0.88f && _view.Fires(_ship, weapon, contact, minHitProb, null);
                    break;
                case EinheriFirePolicy.Opportunistic:
                    shouldFire = _ship.Heatstroke < 0.80f && _view.Fires(_ship, weapon, contact, minHitProb, null);
                    break;
                default:
                    shouldFire = false;
                    break;
            }

            if (shouldFire)
                _ship.Command.Pull(weapon);
            else
                _ship.Command.Release(weapon);
        }
    }

    private void ApplyManeuverFirePolicy(EinheriFirePolicy policy, bool allowAimOverride)
    {
        if (policy == EinheriFirePolicy.HoldFire)
        {
            ReleaseAllWeapons();
            return;
        }

        var maxRange = 0f;
        foreach (var weapon in _ship.Weapons)
        {
            if (weapon.Item != null && weapon.Item.Active.Value && weapon.Range > maxRange)
                maxRange = weapon.Range;
        }

        if (maxRange <= 0f)
        {
            ReleaseAllWeapons();
            return;
        }

        var picture = _view.Picture();
        PilotView.ContactId? bestContact = null;
        PilotView.Track bestTrack = default;
        var bestDistSq = maxRange * maxRange;
        for (var i = 0; i < picture.Count; i++)
        {
            var contactId = picture[i];
            if (!_view.Sees(_ship, contactId)) continue;
            var track = _view.TrackOf(_ship, contactId);
            if (track == null) continue;
            var distSq = lengthsq(track.Value.Position.xz - _ship.Position.xz);
            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                bestContact = contactId;
                bestTrack = track.Value;
            }
        }

        if (!bestContact.HasValue)
        {
            ReleaseAllWeapons();
            return;
        }

        _view.Designate(_ship, bestContact.Value);
        if (allowAimOverride)
        {
            var toAim = bestTrack.Position - _ship.Position;
            if (TryNormalize(toAim, out var unitAim))
                _ship.Command.Aim = unitAim;
        }

        ApplyWeaponFirePolicy(bestContact.Value, policy);
    }

    private EinheriExecutionFeedback BlockedByObstacle(TacticalIntentKind kind, ulong targetHandle, ulong blockerHandle, Vector3 blockerPos)
    {
        var selfPos = new Vector3(_ship.Position.x, _ship.LayerHeight, _ship.Position.z);
        var delta = blockerPos - selfPos;
        delta.Y = 0f;
        var dist = delta.Length();
        var dir = dist > 1e-4f ? delta / dist : Vector3.UnitX;
        return EinheriExecutionFeedback.Blocked(
            kind,
            targetHandle,
            failureReason: EinheriFailureReason.Obstructed,
            blockerDirection: dir,
            blockerDistanceM: dist,
            blockerHandle: blockerHandle);
    }

    private static SmartObjectSnapshot SnapshotOfEntry(in TargetEntry entry)
    {
        switch (entry.Kind)
        {
            case TargetKind.Facility:
                return AetheriaSmartObjects.SnapshotOf(entry.FacilityItem, entry.Facility);
            case TargetKind.Station:
                return entry.Station.DockingBays.Count > 0
                    ? AetheriaSmartObjects.SnapshotOf(entry.Station)
                    : SmartObjectSnapshot.Empty;
            default:
                return SmartObjectSnapshot.Empty;
        }
    }

    private void ResetActiveLootState()
    {
        _activeLootId = null;
        _activeLootHandle = 0;
        _activeLootCategory = EinheriLootFilter.None;
        _activeLootCollected = false;
    }

    private bool CanDetectFloatingItem(Vector3 selfPos, Vector3 itemPos, float2 itemXz, float detectThreshold)
    {
        // Guard against Sensor.PassiveRate 0/0 NaN when co-located with the target,
        // while still requiring at least one active sensor.
        if (lengthsq(itemXz - _ship.Position.xz) <= 1e-6f)
            return _ship.GetBehaviors<Sensor>().Any(s => s.Item != null && s.Item.Active.Value);
        return _motionModel.HasLineOfSight(selfPos, itemPos) &&
               _ship.PassiveInfo(itemXz, FloatingItemSensorSignature) > detectThreshold;
    }

    private EinheriZonePressure BuildZonePressure() =>
        _zonePressureProvider != null ? _zonePressureProvider() : EinheriZonePressure.None;

    private void ComputeWeaponEnvelope(out float maxRange, out float preferredRange, out float projectileSpeed, out bool canFire)
    {
        maxRange = 0f;
        var speedSum = 0f;
        var speedCount = 0;
        canFire = false;

        foreach (var weapon in _ship.Weapons)
        {
            if (weapon.Item == null || !weapon.Item.Enabled.Value || weapon.Item.EquippableItem.IsDestroyed) continue;
            float range = ReadEffectiveWeaponRange(weapon, _ship.ItemManager);
            canFire = true;
            if (range > maxRange) maxRange = range;
            if (weapon.Velocity > 0f && float.IsFinite(weapon.Velocity))
            {
                speedSum += weapon.Velocity;
                speedCount++;
            }
        }

        preferredRange = maxRange > 0f ? maxRange * 0.65f : 0f;
        projectileSpeed = speedCount > 0 ? speedSum / speedCount : 250f;
    }

    /// <summary>
    /// Single read-only owner for a weapon's effective range: uses the live tick-evaluated
    /// <see cref="Weapon.Range"/> when available, otherwise evaluates <see cref="WeaponData.Range"/>
    /// against the equipped item's lot quality and durability without mutating state.
    /// </summary>
    public static float ReadEffectiveWeaponRange(Weapon weapon, ItemManager itemManager)
    {
        if (weapon == null) return 0f;
        if (weapon.Range > 0f) return weapon.Range;

        var rangeStat = weapon.WeaponData?.Range;
        var equipped = weapon.Item;
        var item = equipped?.EquippableItem;
        if (rangeStat != null && item != null && itemManager != null &&
            equipped.Data is EquippableItemData eqData && eqData.Durability > 0f && item.Durability > 0f)
        {
            return itemManager.Evaluate(rangeStat, item);
        }

        return weapon.WeaponData?.RatedRange ?? 0f;
    }

    private static float HullRatioOf(Entity entity)
    {
        if (entity?.Hull == null) return ArmorRatioOf(entity);
        if (entity.Hull.IsDestroyed) return 0f;

        var maxDurability = (entity.EquippedHull?.Data as EquippableItemData)?.Durability
            ?? (entity.ItemManager?.GetData(entity.Hull) as EquippableItemData)?.Durability
            ?? 0f;
        if (!float.IsFinite(maxDurability) || maxDurability <= 0f)
            return ArmorRatioOf(entity);

        return clamp(entity.Hull.Durability / maxDurability, 0f, 1f);
    }

    private static float ArmorRatioOf(Entity entity)
    {
        if (entity?.Parts == null) return 1f;
        double current = 0;
        double maxTotal = 0;
        for (var p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.MaxOuterArmor != null && part.OuterArmor != null)
            {
                for (var x = 0; x < part.MaxOuterArmor.GetLength(0); x++)
                    for (var y = 0; y < part.MaxOuterArmor.GetLength(1); y++)
                    {
                        maxTotal += part.MaxOuterArmor[x, y];
                        current += Math.Max(0f, part.OuterArmor[x, y]);
                    }
            }
            if (part.IsTwoSided && part.MaxInnerArmor != null && part.InnerArmor != null)
            {
                for (var x = 0; x < part.MaxInnerArmor.GetLength(0); x++)
                    for (var y = 0; y < part.MaxInnerArmor.GetLength(1); y++)
                    {
                        maxTotal += part.MaxInnerArmor[x, y];
                        current += Math.Max(0f, part.InnerArmor[x, y]);
                    }
            }
        }
        return maxTotal > 0 ? clamp((float)(current / maxTotal), 0f, 1f) : 1f;
    }

    private EinheriLootFilter ClassifyLoot(ItemInstance item)
    {
        if (item == null || _ship.ItemManager?.ItemData == null || !item.Data.IsSet())
            return EinheriLootFilter.Salvage;

        var data = _ship.ItemManager.GetData(item);
        if (data == null)
            return EinheriLootFilter.Salvage;

        switch (item)
        {
            case SimpleCommodity _:
                if (string.Equals(data.Name, "Ammo", StringComparison.Ordinal) ||
                    string.Equals(data.Name, "Missiles", StringComparison.Ordinal) ||
                    string.Equals(data.Name, "Mines", StringComparison.Ordinal))
                    return EinheriLootFilter.AmmoOrEnergy;
                return EinheriLootFilter.Salvage;

            case CompoundCommodity _:
                return EinheriLootFilter.Salvage;

            case ConsumableItem _:
                if (data is ConsumableItemData consumable &&
                    consumable.Behaviors != null &&
                    consumable.Behaviors.Any(b => b is VapourDumpData))
                    return EinheriLootFilter.Repair;
                return EinheriLootFilter.Module;

            case EquippableItem _:
                if (data is WeaponItemData) return EinheriLootFilter.Weapon;
                if (data is HullData) return EinheriLootFilter.ChassisOrHull;
                return EinheriLootFilter.Module;

            default:
                return EinheriLootFilter.Salvage;
        }
    }

    private ulong RecordStationContactHandle(OrbitalEntity station, PilotView.ContactId contact)
    {
        var handle = GetOrAddObjectHandle(station);
        _contactHandles[contact] = handle;
        return handle;
    }

    private bool TryCompleteActiveScan(out ulong completedHandle)
    {
        completedHandle = 0;
        if (!_scanTarget.HasValue || !_scanHasBaseline)
            return false;

        var contact = _scanTarget.Value;
        var currentAt = _view.TryGetOrbitalEntity(contact, out _)
            ? _view.ObservedStationIntel(_ship, contact)?.LastScannedAt
            : _view.ObservedShipIntel(_ship, contact)?.ObservedAt;
        var completed = _scanBaselineAt == null
            ? currentAt.HasValue
            : (currentAt.HasValue && currentAt.Value > _scanBaselineAt.Value);
        if (!completed)
            return false;

        completedHandle = _scanTargetHandle;
        _pendingScanCompleted.Enqueue(completedHandle);
        _pendingScanReadouts.Enqueue(BuildScanReadout(completedHandle, contact));
        ClearScanTarget();
        return true;
    }

    private ScanCompletionReadout BuildScanReadout(ulong handle, PilotView.ContactId contact)
    {
        string claimedKey = null;
        if (_view.TryGetClaimedFaction(_ship, contact, out var claimedFaction) && claimedFaction != null)
        {
            var key = _ship.ItemManager?.ItemData?.TryGetHandle(claimedFaction)?.Key;
            claimedKey = key.HasValue && key.Value.IsSet() ? key.Value.Value : claimedFaction.Name;
        }

        var makerTells = new List<string>();
        var lotTags = new List<string>();
        var seenMakers = new HashSet<string>(StringComparer.Ordinal);
        var seenLots = new HashSet<string>(StringComparer.Ordinal);

        void CollectItems(IReadOnlyList<ObservedItemIntel> items)
        {
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.Maker.IsSet() && !string.IsNullOrWhiteSpace(item.Maker.Key.Value) && seenMakers.Add(item.Maker.Key.Value))
                    makerTells.Add(item.Maker.Key.Value);
                if (!string.IsNullOrWhiteSpace(item.LotTag) && seenLots.Add(item.LotTag))
                    lotTags.Add(item.LotTag);
            }
        }

        bool isStation = _view.TryGetOrbitalEntity(contact, out _);
        bool forensicVerified = false;
        if (isStation)
        {
            var stIntel = _view.ObservedStationIntel(_ship, contact);
            if (stIntel.HasValue)
            {
                CollectItems(stIntel.Value.Offered);
                forensicVerified = stIntel.Value.LastScannedAt.HasValue;
            }
        }
        else
        {
            var shIntel = _view.ObservedShipIntel(_ship, contact);
            if (shIntel.HasValue)
            {
                CollectItems(shIntel.Value.Gear);
                CollectItems(shIntel.Value.Cargo);
                forensicVerified = shIntel.Value.ObservedAt > 0.0;
            }
        }

        bool isMismatch = _mismatchedHandles.Contains(handle);
        double simTime = _ship.Zone != null ? _ship.Zone.ExactTime : 0.0;
        return new ScanCompletionReadout(handle, claimedKey, makerTells, lotTags, forensicVerified, mismatch: isMismatch, simTime);
    }

    private EinheriExecutionFeedback ExecuteScanHold(in TacticalIntent intent)
    {
        ReleaseAllWeapons();

        var scanner = _ship.GetBehaviors<Scanner>().FirstOrDefault(s => s.Item != null && s.Item.Active.Value);
        if (scanner == null)
        {
            var failedHandle = _scanTargetHandle;
            ClearScanTarget();
            StopAllActuators();
            return EinheriExecutionFeedback.Blocked(
                intent.Kind,
                failedHandle,
                failureReason: EinheriFailureReason.PreconditionNotMet,
                isTerminal: true);
        }

        if (TryCompleteActiveScan(out var completedHandle))
            return EinheriExecutionFeedback.Completed(intent.Kind, intent.TargetHandle != 0 ? intent.TargetHandle : completedHandle);

        if (!_scanTarget.HasValue)
            return EinheriExecutionFeedback.Accepted(intent.Kind);

        var contact = _scanTarget.Value;
        var handle = _scanTargetHandle;
        var track = _view.TrackOf(_ship, contact);
        if (track == null)
        {
            ClearScanTarget();
            StopAllActuators();
            return EinheriExecutionFeedback.Blocked(
                intent.Kind,
                handle,
                failureReason: EinheriFailureReason.InvalidTarget,
                isTerminal: true);
        }

        _view.Designate(_ship, contact);

        var scannerRange = scanner.Data is ScannerData sData ? scanner.Evaluate(sData.Range) : 200f;
        var holdRange = max(0f, min(scannerRange * 0.75f, scannerRange - 10f));
        var toShip = _ship.Position.xz - track.Value.Position.xz;
        var dir = TryNormalize(toShip, out var unitDir) ? unitDir : SafeNormalize(-_ship.Direction);
        var holdXz = track.Value.Position.xz + dir * holdRange;
        var speedScale = intent.Kind == TacticalIntentKind.MoveTo ? intent.SpeedScale : 1f;
        CommandOrbitalVelocity(holdXz, track.Value.Velocity, speedScale, matchTargetVelocity: true, faceTarget: track.Value.Position.xz);

        return new EinheriExecutionFeedback(intent.Kind, EinheriIntentStatus.InProgress, handle);
    }

    private void PruneDeadHandles(Zone zone)
    {
        _removedHandles.Clear();

        if (_contactHandles.Count > _emittedContacts.Count)
        {
            _staleContacts.Clear();
            foreach (var kv in _contactHandles)
            {
                var contact = kv.Key;
                if (_emittedContacts.Contains(contact)) continue;
                if (_scanTarget.HasValue && _scanTarget.Value == contact) continue;
                if (zone != null && _view.Matches(contact, e => zone.Entities.Contains(e))) continue;
                _staleContacts.Add(contact);
            }

            for (var i = 0; i < _staleContacts.Count; i++)
            {
                var stale = _staleContacts[i];
                if (_contactHandles.Remove(stale, out var handle))
                    _removedHandles.Add(handle);
            }
            _staleContacts.Clear();
        }

        if (_objectHandles.Count > 0)
        {
            _staleObjects.Clear();
            foreach (var kv in _objectHandles)
            {
                var handle = kv.Value;
                if (_targets.ContainsKey(handle)) continue;
                var obj = kv.Key;
                if (zone != null)
                {
                    if (obj is Entity entity && zone.Entities.Contains(entity)) continue;
                    if (obj is EquippedItem eq && eq.Entity != null && zone.Entities.Contains(eq.Entity) && eq.Entity.Equipment.Contains(eq)) continue;
                    if (obj is FloatingItem floating && zone.FloatingItems.Contains(floating)) continue;
                    if (obj is Mine mine && zone.Mines.Contains(mine)) continue;
                }
                _staleObjects.Add(obj);
            }

            for (var i = 0; i < _staleObjects.Count; i++)
            {
                var stale = _staleObjects[i];
                if (_objectHandles.Remove(stale, out var handle))
                    _removedHandles.Add(handle);
            }
            _staleObjects.Clear();
        }

        if (_mismatchedHandles.Count > 0 && _removedHandles.Count > 0)
        {
            for (var i = 0; i < _removedHandles.Count; i++)
            {
                var handle = _removedHandles[i];
                if (!_targets.ContainsKey(handle) &&
                    !_contactHandles.ContainsValue(handle) &&
                    !_objectHandles.ContainsValue(handle))
                {
                    _mismatchedHandles.Remove(handle);
                }
            }
        }
        _removedHandles.Clear();
    }

    private ulong GetOrAddContactHandle(PilotView.ContactId contact)
    {
        if (!_contactHandles.TryGetValue(contact, out var handle))
        {
            handle = _nextHandle++;
            _contactHandles[contact] = handle;
        }
        return handle;
    }

    private ulong GetOrAddObjectHandle(object obj)
    {
        if (!_objectHandles.TryGetValue(obj, out var handle))
        {
            handle = _nextHandle++;
            _objectHandles[obj] = handle;
        }
        return handle;
    }

    private static uint StableTeamId(Faction faction)
    {
        if (faction == null || string.IsNullOrEmpty(faction.Name)) return 0u;
        return EinheriAffordanceId.ComputeFnv1a(faction.Name);
    }

    private static float2 SafeNormalize(float2 v) =>
        TryNormalize(v, out var unit, 1e-8f) ? unit : new float2(0f, 1f);

    private static bool TryNormalize(float2 v, out float2 unit, float minLenSq = 1e-6f)
    {
        var maxComp = max(abs(v.x), abs(v.y));
        if (!float.IsFinite(maxComp) || maxComp <= 0f || lengthsq(v) <= minLenSq)
        {
            unit = default;
            return false;
        }

        var scaled = v / maxComp;
        var scaledLenSq = lengthsq(scaled);
        if (!float.IsFinite(scaledLenSq) || scaledLenSq <= 1e-12f)
        {
            unit = default;
            return false;
        }

        unit = normalize(scaled);
        return float.IsFinite(unit.x) && float.IsFinite(unit.y);
    }

    private static bool TryNormalize(float3 v, out float3 unit, float minLenSq = 1e-6f)
    {
        var maxComp = max(abs(v.x), max(abs(v.y), abs(v.z)));
        if (!float.IsFinite(maxComp) || maxComp <= 0f || lengthsq(v) <= minLenSq)
        {
            unit = default;
            return false;
        }

        var scaled = v / maxComp;
        var scaledLenSq = lengthsq(scaled);
        if (!float.IsFinite(scaledLenSq) || scaledLenSq <= 1e-12f)
        {
            unit = default;
            return false;
        }

        unit = normalize(scaled);
        return float.IsFinite(unit.x) && float.IsFinite(unit.y) && float.IsFinite(unit.z);
    }

    private static float2 XzOf(Vector3 v) => new float2(v.X, v.Z);

    private static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
