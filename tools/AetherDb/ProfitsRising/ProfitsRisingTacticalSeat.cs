using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using CultMath;
using GameCult.Einherjar;
using GameCult.Hamr;
using static CultMath.math;

// Tactical (Einherjar-class) IHamrSeat piloting an assigned faction Ship via AetheriaEinheriAdapter(livingZone:true)
// and a zone-local PilotView(ship) inside its hard-pinned warm zone ("tactical:" + SeatId).
public sealed class ProfitsRisingTacticalSeat : IHamrSeat
{
    public const string StateEventPrefix = "profits_rising_tactical_state:";
    private const int MaxBufferedEvents = 256;

    private sealed class TacticalActorProxy : IEinheri
    {
        private readonly ProfitsRisingTacticalSeat _seat;

        public TacticalActorProxy(ProfitsRisingTacticalSeat seat)
        {
            _seat = seat;
        }

        public EinheriCapabilities Capabilities =>
            _seat.GetLiveAdapter()?.Capabilities ?? _seat._cachedCapabilities;

        public IEinheriMotionModel MotionModel => _seat.GetLiveAdapter()?.MotionModel;

        public EinheriObservation Observe()
        {
            AetheriaEinheriAdapter live = _seat.GetLiveAdapter();
            if (live != null)
            {
                EinheriObservation obs = live.Observe();
                _seat.FlushScanCompletions();
                _seat._lastKnownSelf = obs.Self;
                _seat._cachedCapabilities = live.Capabilities;
                return obs;
            }

            var tick = new EinheriTickContext(
                _seat._host.TickIndex,
                (float)SimClock.GameStep,
                (float)_seat._host.World.SimTime,
                _seat._actorId,
                (uint)_seat.TeamId,
                _seat._host.Options.Seed);

            EinheriSelfState prev = _seat._lastKnownSelf;
            var self = new EinheriSelfState(
                position: prev.Position,
                velocity: Vector3.Zero,
                forward: prev.Forward == Vector3.Zero ? Vector3.UnitZ : prev.Forward,
                healthRatio: 0f,
                shieldOrArmorRatio: 0f,
                heatOrResourceLoad: prev.HeatOrResourceLoad,
                maxSpeed: prev.MaxSpeed,
                maxAccel: prev.MaxAccel,
                turnRateRadPerSec: prev.TurnRateRadPerSec,
                maxWeaponRange: prev.MaxWeaponRange,
                preferredRange: prev.PreferredRange,
                projectileSpeed: prev.ProjectileSpeed,
                is3D: prev.Is3D,
                canFire: false,
                capabilities: _seat._cachedCapabilities,
                actorTags: prev.ActorTags);

            var fb = EinheriExecutionFeedback.Blocked(
                TacticalIntentKind.Hold,
                0UL,
                failureReason: EinheriFailureReason.InvalidTarget,
                isTerminal: true);

            return new EinheriObservation(
                tick,
                self,
                ReadOnlySpan<EinheriContact>.Empty,
                EinheriZonePressure.None,
                fb,
                motion: null,
                ontology: AetheriaSmartObjects.Ontology);
        }

        public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
        {
            AetheriaEinheriAdapter live = _seat.GetLiveAdapter();
            if (live == null)
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
            return live.EstimateAffordance(in intent);
        }

        public EinheriExecutionFeedback Execute(in TacticalIntent intent)
        {
            AetheriaEinheriAdapter live = _seat.GetLiveAdapter();
            if (live == null)
            {
                return EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.InvalidTarget,
                    isTerminal: true);
            }
            return live.Execute(in intent);
        }
    }

    private readonly AetheriaProfitsRisingHamrHost _host;
    private readonly ProfitsRisingSeatSpec _spec;
    private readonly uint _actorId;
    private readonly TacticalActorProxy _actorProxy;
    private readonly List<string> _pendingEvents = new List<string>();
    private readonly List<ulong> _scanHandleScratch = new List<ulong>();
    private readonly List<AetheriaEinheriAdapter.ScanCompletionReadout> _scanReadoutScratch = new List<AetheriaEinheriAdapter.ScanCompletionReadout>();

    private Ship _assignedShip;
    private PilotView _view;
    private AetheriaEinheriAdapter _adapter;
    private EinheriSelfState _lastKnownSelf;
    private EinheriCapabilities _cachedCapabilities = EinheriCapabilities.StandardGround;
    private StrategicDirective _currentDirective;
    private long _ackedDirectiveId;
    private string _lastActionResult = "ready";
    private MismatchNotice _lastMismatch;
    private AetheriaEinheriAdapter.ScanCompletionReadout? _lastScan;

    private sealed class MismatchNotice
    {
        public string ShipId;
        public string ClaimedFactionKey;
        public string TrueFactionKey;
        public string FactId;
    }

    public string SeatId => _spec.SeatId;
    public int TeamId => _spec.TeamId;
    public int UnitIndex => _spec.UnitIndex;
    public string PinId => "tactical:" + _spec.SeatId;
    public IEinheri Actor => _actorProxy;
    public IHamrRichTelemetryHost RichTelemetry => null;

    public Ship AssignedShip => _assignedShip;
    public string AssignedShipId => _assignedShip != null ? _host.GetOrAssignShipId(_assignedShip) : null;
    public StrategicDirective CurrentDirective => _currentDirective;
    public long AckedDirectiveId => _ackedDirectiveId;
    internal AetheriaEinheriAdapter Adapter => _adapter;

    public ProfitsRisingTacticalSeat(AetheriaProfitsRisingHamrHost host, ProfitsRisingSeatSpec spec, uint actorId)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));
        _actorId = actorId;
        _actorProxy = new TacticalActorProxy(this);
    }

    internal void AttachShip(Ship ship, int matchSeed)
    {
        DisposeAdapterOnly();
        _assignedShip = ship ?? throw new ArgumentNullException(nameof(ship));
        _view = new PilotView(ship);
        _adapter = new AetheriaEinheriAdapter(
            ship,
            _view,
            actorId: _actorId,
            teamId: (uint)TeamId,
            matchSeedOverride: matchSeed,
            livingZone: true,
            explicitTeamId: (uint)TeamId);
        EinheriObservation initial = _adapter.Observe();
        _lastKnownSelf = initial.Self;
        _cachedCapabilities = _adapter.Capabilities;
        AddEvent($"ship_assigned:{_host.GetOrAssignShipId(ship)}");
    }

    internal void DisposeAdapterOnly()
    {
        _adapter?.Dispose();
        _adapter = null;
        _view = null;
    }

    internal void ClearShipReference()
    {
        _assignedShip = null;
    }

    internal void OnAssignedShipDestroyed()
    {
        string deadId = _assignedShip != null ? _host.GetOrAssignShipId(_assignedShip) : "unknown";
        DisposeAdapterOnly();
        _assignedShip = null;
        AddEvent($"ship_destroyed:{deadId}");
    }

    internal void OnShipTransferred(Zone from, Zone into)
    {
        _adapter?.ClearScanTarget();
        int fromIdx = _host.FindZoneIndex(from);
        int intoIdx = _host.FindZoneIndex(into);
        AddEvent($"ship_transferred:{fromIdx}->{intoIdx}");
    }

    internal void SetDirective(StrategicDirective directive)
    {
        _currentDirective = directive;
        if (directive != null)
            AddEvent($"directive_received:{directive.DirectiveId}:{directive.Kind}");
    }

    internal void RecordMismatchNotice(string shipId, string claimedFactionKey, string trueFactionKey, string factId, Entity subject = null)
    {
        _lastMismatch = new MismatchNotice
        {
            ShipId = shipId,
            ClaimedFactionKey = claimedFactionKey,
            TrueFactionKey = trueFactionKey,
            FactId = factId,
        };
        ulong mismatchedHandle = subject != null ? (_adapter?.MarkMismatchForSubject(subject) ?? 0UL) : 0UL;
        if (mismatchedHandle != 0UL && _lastScan.HasValue && _lastScan.Value.TargetHandleId == mismatchedHandle)
        {
            var ls = _lastScan.Value;
            _lastScan = new AetheriaEinheriAdapter.ScanCompletionReadout(
                ls.TargetHandleId,
                ls.ClaimedFaction,
                ls.MakerTells,
                ls.LotTags,
                ls.ForensicVerified,
                mismatch: true,
                ls.SimTimeS);
        }
        AddEvent($"mismatch_detected:{shipId}:{trueFactionKey}:{factId}");
    }

    private AetheriaEinheriAdapter GetLiveAdapter()
    {
        if (_adapter == null || _assignedShip == null) return null;
        if (!_host.IsShipAlive(_assignedShip)) return null;
        return _adapter;
    }

    private void FlushScanCompletions()
    {
        if (_adapter == null) return;
        _scanHandleScratch.Clear();
        _adapter.ConsumeScanCompletedHandles(_scanHandleScratch);
        for (int i = 0; i < _scanHandleScratch.Count; i++)
            AddEvent($"scan_completed:{_scanHandleScratch[i]}");

        _scanReadoutScratch.Clear();
        _adapter.ConsumeScanReadouts(_scanReadoutScratch);
        for (int i = 0; i < _scanReadoutScratch.Count; i++)
            _lastScan = _scanReadoutScratch[i];
    }

    public void ApplyDevOp(HamrDevOp op)
    {
        if (op == null) return;

        if (op.Reset || op.Teleport != null || !string.IsNullOrEmpty(op.SwapArchetype))
        {
            _lastActionResult = "dev_op:forbidden_in_profits_rising";
            AddEvent("dev_op:forbidden_in_profits_rising");
        }

        if (!string.IsNullOrEmpty(op.CustomOp))
        {
            _lastActionResult = ApplyCustomOp(op.CustomOp, op.CustomPayload);
            AddEvent("custom_op:" + _lastActionResult);
        }
    }

    public void SetCamera(float? yawDeg, float? pitchDeg, string mode)
    {
    }

    public string CaptureFramePng(string outPath) => null;

    public void DrainCollisions(List<HamrCollisionEvent> destination)
    {
    }

    public void DrainEvents(List<string> destination)
    {
        if (destination == null) return;
        if (_pendingEvents.Count > 0)
        {
            destination.AddRange(_pendingEvents);
            _pendingEvents.Clear();
        }
        if (_host.IsPaused)
        {
            AetheriaProfitsRisingHamrHost.ReplaceOrAppendPrefixedEvent(
                destination,
                StateEventPrefix,
                BuildTacticalStateJson());
        }
    }

    private void AddEvent(string message)
    {
        if (!string.IsNullOrEmpty(message) && _pendingEvents.Count < MaxBufferedEvents)
            _pendingEvents.Add(AetheriaProfitsRisingHamrHost.SanitizeAscii(message));
    }

    private string ApplyCustomOp(string raw, string payload)
    {
        string verb;
        JsonElement root = default;
        bool hasJson = false;

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return "error:invalid_json_object";
                root = doc.RootElement.Clone();
                hasJson = true;
                if (!root.TryGetProperty("op", out var opProp) || opProp.ValueKind != JsonValueKind.String)
                    return "error:missing_op";
                verb = opProp.GetString() ?? string.Empty;
            }
            catch (JsonException)
            {
                return "error:malformed_json";
            }
        }
        else
        {
            verb = trimmed;
            if (!string.IsNullOrWhiteSpace(payload))
            {
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                        return "error:invalid_json_object";
                    root = doc.RootElement.Clone();
                    hasJson = true;
                }
                catch (JsonException)
                {
                    return "error:malformed_json";
                }
            }
        }

        if (verb == "ack_directive")
        {
            if (_currentDirective == null)
                return "ack_directive:no_directive";
            if (hasJson && root.TryGetProperty("directive_id", out JsonElement idProp))
            {
                if (idProp.ValueKind != JsonValueKind.Number || !idProp.TryGetInt64(out long id))
                    return "ack_directive:invalid_directive_id";
                if (id != _currentDirective.DirectiveId)
                    return "ack_directive:id_mismatch";
            }
            _ackedDirectiveId = _currentDirective.DirectiveId;
            return $"ack_directive:ok:{_ackedDirectiveId}";
        }

        AetheriaEinheriAdapter adapter = GetLiveAdapter();
        if (adapter == null || _assignedShip == null)
            return "error:unassigned_or_dead";

        Ship ship = _assignedShip;

        switch (verb)
        {
            case "observe":
                adapter.Observe();
                FlushScanCompletions();
                return "observe:ok";

            case "scan_target":
            {
                if (!hasJson || !TryReadUlong(root, "handle_id", out ulong handleId))
                    return "scan_target:missing_handle_id";
                if (ship.Parent is OrbitalEntity)
                    return "scan_target:docked";
                if (!ship.GetBehaviors<Scanner>().Any(s => s.Item != null && s.Item.Active.Value))
                    return "scan_target:no_scanner";
                adapter.Observe();
                return adapter.SetScanTarget(handleId) ? "scan_target:ok" : "scan_target:invalid_handle";
            }

            case "declare_hostile":
            {
                if (!hasJson || !TryReadUlong(root, "handle_id", out ulong handleId))
                    return "declare_hostile:missing_handle_id";
                if (ship.Parent is OrbitalEntity)
                    return "declare_hostile:docked";
                adapter.Observe();
                if (!adapter.TryResolveContact(handleId, out var contact))
                    return "declare_hostile:invalid_handle";
                _view.SetIff(ship, contact, true);
                return "declare_hostile:ok";
            }

            case "dock":
            {
                if (ship.Parent is OrbitalEntity)
                    return "dock:already_docked";
                if (!hasJson || !TryReadUlong(root, "handle_id", out ulong handleId))
                    return "dock:missing_handle_id";
                adapter.Observe();
                if (!adapter.TryResolveStation(handleId, out OrbitalEntity station))
                    return "dock:invalid_handle";

                float dockingDist = _host.World.Items.GameplaySettings?.DockingDistance ?? 60f;
                float dist = length(station.Position.xz - ship.Position.xz);
                if (dist > dockingDist)
                    return "dock:out_of_range";

                var bay = station.TryDock(ship);
                if (bay == null)
                    return "dock:no_bay";

                adapter.ClearScanTarget();
                _view.ObserveDockedStation(ship);
                return "dock:ok";
            }

            case "undock":
            {
                if (!(ship.Parent is OrbitalEntity station))
                    return "undock:not_docked";
                // Crucial: piloted:false so tactical seat never spawns a competing Einherjar Minion on undock.
                bool ok = station.TryUndock(ship, piloted: false);
                return ok ? "undock:ok" : "undock:failed";
            }

            case "set_transponder":
            {
                if (!hasJson || !root.TryGetProperty("mode", out var modeProp) || modeProp.ValueKind != JsonValueKind.String)
                    return "set_transponder:missing_mode";
                string modeStr = (modeProp.GetString() ?? string.Empty).Trim().ToLowerInvariant();
                TransponderMode mode;
                Faction claimed = null;
                switch (modeStr)
                {
                    case "normal":
                        mode = TransponderMode.Normal;
                        break;
                    case "silent":
                        mode = TransponderMode.Silent;
                        break;
                    case "spoof":
                        mode = TransponderMode.Spoof;
                        if (!root.TryGetProperty("faction_key", out var fkProp) || fkProp.ValueKind != JsonValueKind.String)
                            return "set_transponder:missing_faction_key";
                        string fk = (fkProp.GetString() ?? string.Empty).Trim();
                        claimed = ResolveFactionByKey(fk);
                        if (claimed == null)
                            return $"set_transponder:refused:unknown_faction:{fk}";
                        if (ReferenceEquals(claimed, ship.Faction))
                            return "set_transponder:refused:own_faction";
                        break;
                    default:
                        return $"set_transponder:refused:invalid_mode:{modeStr}";
                }
                return ship.SetTransponder(mode, claimed)
                    ? $"set_transponder:ok:{modeStr}"
                    : $"set_transponder:refused:{modeStr}";
            }

            default:
                return $"error:unknown_op:{verb}";
        }
    }

    private Faction ResolveFactionByKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var galaxy = _host.World.Galaxy;
        var cache = _host.World.Cache;
        for (int i = 0; i < galaxy.Factions.Length; i++)
        {
            var f = galaxy.Factions[i];
            if (f == null) continue;
            var handle = cache.TryGetHandle(f);
            if (handle.HasValue && handle.Value.Key.IsSet() && string.Equals(handle.Value.Key.Value, key, StringComparison.Ordinal))
                return f;
        }
        return null;
    }

    private string BuildTacticalStateJson()
    {
        AetheriaNjordrWorld world = _host.World;
        bool alive = _assignedShip != null && _host.IsShipAlive(_assignedShip);
        bool docked = alive && _assignedShip.Parent is OrbitalEntity;
        int? pinnedZone = world.WarmZones.GetPinnedZoneFor(PinId);
        int currentZone = _assignedShip != null
            ? _host.FindZoneIndex(docked ? ((OrbitalEntity)_assignedShip.Parent).Zone : _assignedShip.Zone)
            : -1;

        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = AetheriaProfitsRisingHamrHost.AsciiJsonOptions.Encoder }))
        {
            w.WriteStartObject();
            w.WriteNumber("sim_time_s", world.SimTime);
            w.WriteNumber("tick_index", _host.TickIndex);
            w.WriteNumber("team_id", TeamId);
            w.WriteString("seat_id", SeatId);
            if (AssignedShipId != null)
                w.WriteString("ship_id", AssignedShipId);
            else
                w.WriteNull("ship_id");
            w.WriteBoolean("alive", alive);
            w.WriteBoolean("docked", docked);
            if (currentZone >= 0)
                w.WriteNumber("zone_index", currentZone);
            else
                w.WriteNull("zone_index");
            if (pinnedZone.HasValue)
                w.WriteNumber("pinned_zone_index", pinnedZone.Value);
            else
                w.WriteNull("pinned_zone_index");

            if (_assignedShip != null && _assignedShip.Haul.Key.IsSet())
                w.WriteString("haul_order_id", _assignedShip.Haul.Key.Value);
            else
                w.WriteNull("haul_order_id");

            w.WriteString("last_action_result", _lastActionResult ?? string.Empty);

            if (_assignedShip != null)
            {
                string modeName = _assignedShip.TransponderMode switch
                {
                    TransponderMode.Silent => "silent",
                    TransponderMode.Spoof => "spoof",
                    _ => "normal",
                };
                w.WriteString("transponder_mode", modeName);
                string claimedKey = null;
                if (_assignedShip.TransponderMode == TransponderMode.Spoof && _assignedShip.ClaimedFaction != null)
                {
                    var handle = world.Cache.TryGetHandle(_assignedShip.ClaimedFaction);
                    claimedKey = handle.HasValue && handle.Value.Key.IsSet() ? handle.Value.Key.Value : null;
                }
                if (claimedKey != null)
                    w.WriteString("claimed_faction_key", claimedKey);
                else
                    w.WriteNull("claimed_faction_key");
            }
            else
            {
                w.WriteString("transponder_mode", "normal");
                w.WriteNull("claimed_faction_key");
            }

            if (_lastMismatch != null)
            {
                w.WriteStartObject("last_mismatch");
                if (_lastMismatch.ShipId != null) w.WriteString("ship_id", _lastMismatch.ShipId); else w.WriteNull("ship_id");
                if (_lastMismatch.ClaimedFactionKey != null) w.WriteString("claimed_faction_key", _lastMismatch.ClaimedFactionKey); else w.WriteNull("claimed_faction_key");
                if (_lastMismatch.TrueFactionKey != null) w.WriteString("true_faction_key", _lastMismatch.TrueFactionKey); else w.WriteNull("true_faction_key");
                if (_lastMismatch.FactId != null) w.WriteString("aetherlight_fact_id", _lastMismatch.FactId); else w.WriteNull("aetherlight_fact_id");
                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("last_mismatch");
            }

            if (_lastScan.HasValue)
            {
                var ls = _lastScan.Value;
                w.WriteStartObject("last_scan");
                w.WriteNumber("target_handle_id", ls.TargetHandleId);
                if (ls.ClaimedFaction != null) w.WriteString("claimed_faction", ls.ClaimedFaction); else w.WriteNull("claimed_faction");
                w.WriteStartArray("maker_tells");
                for (int i = 0; i < ls.MakerTells.Count; i++) w.WriteStringValue(ls.MakerTells[i]);
                w.WriteEndArray();
                w.WriteStartArray("lot_tags");
                for (int i = 0; i < ls.LotTags.Count; i++) w.WriteStringValue(ls.LotTags[i]);
                w.WriteEndArray();
                w.WriteBoolean("forensic_verified", ls.ForensicVerified);
                w.WriteBoolean("mismatch", ls.Mismatch);
                w.WriteNumber("sim_time_s", ls.SimTimeS);
                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("last_scan");
            }

            if (_currentDirective != null)
            {
                w.WriteStartObject("directive");
                w.WriteNumber("directive_id", _currentDirective.DirectiveId);
                w.WriteString("kind", _currentDirective.Kind);
                w.WriteBoolean("acked", _ackedDirectiveId == _currentDirective.DirectiveId);
                if (_currentDirective.TargetZoneIndex.HasValue)
                    w.WriteNumber("target_zone_index", _currentDirective.TargetZoneIndex.Value);
                else
                    w.WriteNull("target_zone_index");
                if (_currentDirective.TargetStationId != null)
                    w.WriteString("target_station_id", _currentDirective.TargetStationId);
                else
                    w.WriteNull("target_station_id");
                if (_currentDirective.TargetShipId != null)
                    w.WriteString("target_ship_id", _currentDirective.TargetShipId);
                else
                    w.WriteNull("target_ship_id");
                if (_currentDirective.Note != null)
                    w.WriteString("note", _currentDirective.Note);
                else
                    w.WriteNull("note");
                w.WriteNumber("issued_at_sim_time", _currentDirective.IssuedAtSimTime);
                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("directive");
            }

            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool TryReadUlong(JsonElement root, string name, out ulong value)
    {
        value = 0;
        return root.TryGetProperty(name, out JsonElement prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetUInt64(out value);
    }
}
