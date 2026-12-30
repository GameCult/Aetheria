using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Al = Aetheria.Aetherlight;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Hamr;
using GameCult.Njordr;
using static CultMath.math;
using float2 = CultMath.float2;
using int2 = CultMath.int2;

// Strategic (Valkyrja-class) IHamrSeat + IHamrAlertSeat for a team in Profits Rising.
// Owns 16 ownership-gated custom_op verbs, per-office QueuedOfficeBrain preserving explicit CommitmentKey,
// strict fog-of-war profits_rising_state JSON refreshed on DrainEvents while paused, and prioritized
// per-kind 15s debounced wake alerts.
public sealed class ProfitsRisingStrategicSeat : IHamrSeat, IHamrAlertSeat
{
    public const double AlertDebounceSeconds = 15.0;
    public const string StateEventPrefix = "profits_rising_state:";

    private const int MaxBufferedEvents = 256;

    private static readonly (StrategicAlertMask Mask, string Name)[] AlertPriorityOrder =
    {
        (StrategicAlertMask.StationUnderAttack, "station_under_attack"),
        (StrategicAlertMask.ConvoyRaided, "convoy_raided"),
        (StrategicAlertMask.ShipDestroyed, "ship_destroyed"),
        (StrategicAlertMask.ShortageCritical, "shortage_critical"),
        (StrategicAlertMask.EconomyTick, "economy_tick")
    };

    private sealed class QueuedOfficeBrain : IStrategicBrain
    {
        private readonly Queue<StrategicOrderDraft> _queue = new Queue<StrategicOrderDraft>();

        public string BrainKind => "profits-rising-strategic-seat";

        public void Enqueue(StrategicOrderDraft draft)
        {
            if (draft != null)
                _queue.Enqueue(draft);
        }

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
        {
            if (_queue.Count == 0)
                return Array.Empty<StrategicOrderDraft>();

            var batch = new List<StrategicOrderDraft>(_queue.Count);
            while (_queue.Count > 0)
                batch.Add(_queue.Dequeue());
            return batch;
        }
    }

    private sealed class StrategicActorProxy : IEinheri
    {
        private readonly ProfitsRisingStrategicSeat _seat;
        private EinheriExecutionFeedback _lastFeedback = EinheriExecutionFeedback.Completed(TacticalIntentKind.Hold, 0UL);

        public StrategicActorProxy(ProfitsRisingStrategicSeat seat)
        {
            _seat = seat;
        }

        public EinheriCapabilities Capabilities => EinheriCapabilities.None;
        public IEinheriMotionModel MotionModel => null;

        public EinheriObservation Observe()
        {
            var world = _seat._host.World;
            var tick = new EinheriTickContext(
                _seat._host.TickIndex,
                (float)SimClock.GameStep,
                (float)world.SimTime,
                _seat._actorId,
                (uint)_seat.TeamId,
                _seat._host.Options.Seed);
            var self = new EinheriSelfState(
                position: Vector3.Zero,
                velocity: Vector3.Zero,
                forward: Vector3.UnitZ,
                healthRatio: 1f,
                shieldOrArmorRatio: 1f,
                heatOrResourceLoad: 0f,
                maxSpeed: 0f,
                maxAccel: 0f,
                turnRateRadPerSec: 0f,
                maxWeaponRange: 0f,
                preferredRange: 0f,
                projectileSpeed: 0f,
                is3D: false,
                canFire: false,
                capabilities: EinheriCapabilities.None,
                actorTags: default);
            return new EinheriObservation(
                tick,
                self,
                ReadOnlySpan<EinheriContact>.Empty,
                EinheriZonePressure.None,
                _lastFeedback,
                motion: null,
                ontology: AetheriaSmartObjects.Ontology);
        }

        public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
        {
            return EinheriAffordanceEstimate.Full;
        }

        public EinheriExecutionFeedback Execute(in TacticalIntent intent)
        {
            _lastFeedback = EinheriExecutionFeedback.Completed(intent.Kind, intent.TargetHandle);
            return _lastFeedback;
        }
    }

    private readonly AetheriaProfitsRisingHamrHost _host;
    private readonly ProfitsRisingSeatSpec _spec;
    private readonly uint _actorId;
    private readonly ActorKey _teamActor;
    private readonly Faction _teamFaction;
    private readonly StrategicActorProxy _actorProxy;
    private readonly Dictionary<OfficeKey, QueuedOfficeBrain> _officeBrains = new Dictionary<OfficeKey, QueuedOfficeBrain>();
    private readonly Dictionary<OfficeKey, IStrategicBrain> _officeBrainView = new Dictionary<OfficeKey, IStrategicBrain>();
    private readonly List<string> _pendingEvents = new List<string>();
    private readonly Dictionary<StrategicAlertMask, double> _lastAlertFiredAt = new Dictionary<StrategicAlertMask, double>();
    private readonly Dictionary<StrategicAlertMask, string> _pendingAlerts = new Dictionary<StrategicAlertMask, string>();

    private StrategicAlertMask _alertMask = StrategicAlertMask.Default;
    private int? _focusedZoneIndex;
    private long _orderSeq = 1L;
    private string _lastActionResult = "ready";
    private string _lastAlertName;
    private readonly List<string> _lastAlertNames = new List<string>();

    public string SeatId => _spec.SeatId;
    public int TeamId => _spec.TeamId;
    public IEinheri Actor => _actorProxy;
    public IHamrRichTelemetryHost RichTelemetry => null;
    public StrategicAlertMask AlertMask => _alertMask;
    public int? FocusedZoneIndex => _focusedZoneIndex;
    internal IReadOnlyDictionary<OfficeKey, IStrategicBrain> OfficeBrains => _officeBrainView;

    public ProfitsRisingStrategicSeat(AetheriaProfitsRisingHamrHost host, ProfitsRisingSeatSpec spec, uint actorId)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));
        _actorId = actorId;
        _teamActor = _host.World.GetSideActor(spec.TeamId);
        _teamFaction = _host.World.GetSideFaction(spec.TeamId);
        _actorProxy = new StrategicActorProxy(this);

        foreach (var (mask, _) in AlertPriorityOrder)
        {
            _lastAlertFiredAt[mask] = double.NegativeInfinity;
        }

        for (int c = 0; c < _host.World.ContestedCells.Count; c++)
        {
            OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(_teamActor, _host.World.ContestedCells[c]);
            var brain = new QueuedOfficeBrain();
            _officeBrains[office] = brain;
            _officeBrainView[office] = brain;
        }
    }

    internal void RaiseAlert(StrategicAlertMask kind, string name, double simTime)
    {
        if ((_alertMask & kind) == 0)
            return;

        if (!_lastAlertFiredAt.TryGetValue(kind, out double lastFired))
            lastFired = double.NegativeInfinity;

        if (simTime - lastFired < AlertDebounceSeconds)
            return;

        _lastAlertFiredAt[kind] = simTime;
        _pendingAlerts[kind] = name;
    }

    public bool TryConsumeWakeAlert(out string alertName)
    {
        if (_pendingAlerts.Count > 0)
        {
            _lastAlertNames.Clear();
            for (int i = 0; i < AlertPriorityOrder.Length; i++)
            {
                StrategicAlertMask mask = AlertPriorityOrder[i].Mask;
                if (_pendingAlerts.TryGetValue(mask, out string name))
                {
                    _lastAlertNames.Add(string.IsNullOrWhiteSpace(name) ? AlertPriorityOrder[i].Name : name);
                }
            }

            if (_lastAlertNames.Count > 0)
            {
                // Drain all pending alerts queued up to this wake so lower-priority same-tick alerts
                // do not trigger a redundant 1-tick-later wake after the seat handles this wake.
                // All drained names are preserved in _lastAlertNames (priority-ordered) for profits_rising_state.
                _pendingAlerts.Clear();
                alertName = _lastAlertNames[0];
                _lastAlertName = alertName;
                return true;
            }
        }

        alertName = null;
        return false;
    }

    internal void RecordHostEvent(string message)
    {
        AddEvent(message);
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
                BuildStrategicStateJson());
            _lastAlertName = null;
            _lastAlertNames.Clear();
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

        switch (verb)
        {
            case "focus_zone": return HandleFocusZone(hasJson, root);
            case "unfocus_zone": return HandleUnfocusZone();
            case "set_price_band": return HandleSetPriceBand(hasJson, root);
            case "retool_facility": return HandleRetoolFacility(hasJson, root);
            case "install_gear": return HandleInstallGear(hasJson, root);
            case "remove_gear": return HandleRemoveGear(hasJson, root);
            case "trade": return HandleTrade(hasJson, root);
            case "post_obligation": return HandlePostObligation(hasJson, root);
            case "settle_contract": return HandleSettleContract(hasJson, root);
            case "build_ship": return HandleBuildShip(hasJson, root);
            case "set_haul_order": return HandleSetHaulOrder(hasJson, root);
            case "cancel_haul_order": return HandleCancelHaulOrder(hasJson, root);
            case "assign_ship_haul": return HandleAssignShipHaul(hasJson, root);
            case "issue_fleet_order": return HandleIssueFleetOrder(hasJson, root);
            case "assign_tactical_seat": return HandleAssignTacticalSeat(hasJson, root);
            case "set_alerts": return HandleSetAlerts(hasJson, root);
            case "share_intel": return HandleShareIntel(hasJson, root);
            case "broadcast_allegation": return HandleBroadcastAllegation(hasJson, root);
            case "set_diplomacy": return HandleSetDiplomacy(hasJson, root);
            case "post_bounty": return HandlePostBounty(hasJson, root);
            default:
                return $"error:unknown_op:{verb}";
        }
    }

    private string HandleFocusZone(bool hasJson, JsonElement root)
    {
        if (!hasJson || !TryReadInt(root, "zone_index", out int zoneIdx))
            return "focus_zone:missing_zone_index";
        if (zoneIdx < 0 || zoneIdx >= _host.World.Galaxy.Zones.Length)
            return "focus_zone:invalid_zone_index";

        // Touch only (never hard-pin): Strategic focus warms the zone via TTL/LRU policy.
        _host.World.WarmZones.Touch(zoneIdx);
        _focusedZoneIndex = zoneIdx;
        return $"focus_zone:ok:{zoneIdx}";
    }

    private string HandleUnfocusZone()
    {
        _focusedZoneIndex = null;
        return "unfocus_zone:ok";
    }

    private string HandleSetPriceBand(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "station_id", out string stationId) ||
            !TryReadString(root, "commodity", out string commodityRaw) ||
            !TryReadLong(root, "min_price", out long minPrice) ||
            !TryReadLong(root, "max_price", out long maxPrice) ||
            !TryReadLong(root, "target_stock", out long targetStock))
            return "set_price_band:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out _))
            return "set_price_band:refused:unauthorized_or_unknown_station";
        if (!TryResolveCommodity(commodityRaw, out CommodityKey commodity))
            return "set_price_band:invalid_commodity";
        if (minPrice < 0 || maxPrice < minPrice || targetStock < 0)
            return "set_price_band:invalid_band";

        var payload = new PriceBandOrder(place, commodity, minPrice, maxPrice, targetStock);
        return EnqueueNjordrOrder("set_price_band", place, root, payload, requireExplicitCommitment: false);
    }

    private string HandleRetoolFacility(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "station_id", out string stationId) ||
            !TryReadInt(root, "facility_ordinal", out int facilityOrdinal) ||
            !TryReadString(root, "recipe_key", out string recipeKeyRaw))
            return "retool_facility:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out OrbitalEntity station))
            return "retool_facility:refused:unauthorized_or_unknown_station";

        int zoneIdx = _host.FindZoneIndex(station.Zone);
        if (zoneIdx < 0)
            return "retool_facility:invalid_zone";

        _host.World.WarmZones.Touch(zoneIdx);
        var res = StationCommands.RetoolFacility(_host.World.Cache, station, facilityOrdinal, new CultRecordKey(recipeKeyRaw));
        if (res.Succeeded)
            _host.World.SyncWarmZoneStock(zoneIdx);
        return res.Succeeded ? "retool_facility:ok" : $"retool_facility:refused:{res.Refusal}";
    }

    private string HandleInstallGear(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "station_id", out string stationId) ||
            !TryReadString(root, "gear_design", out string gearDesignRaw) ||
            !TryReadInt(root, "part_index", out int partIndex) ||
            !TryReadInt(root, "x", out int x) ||
            !TryReadInt(root, "y", out int y))
            return "install_gear:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out OrbitalEntity station))
            return "install_gear:refused:unauthorized_or_unknown_station";

        int zoneIdx = _host.FindZoneIndex(station.Zone);
        if (zoneIdx < 0)
            return "install_gear:invalid_zone";

        var gearKey = new CultRecordKey(gearDesignRaw);
        BuildBill bill = StationCommands.ResolveBuildBill(_host.World.Cache, gearKey, _host.Options.FallbackBuildBills);
        if (bill == null)
            return "install_gear:refused:InvalidBill";

        _host.World.WarmZones.Touch(zoneIdx);
        var res = StationCommands.InstallStationGear(
            _host.World.Cache,
            _host.World.Items,
            station,
            gearKey,
            partIndex,
            new int2(x, y),
            new EntityHold(station),
            bill);
        if (res.Succeeded)
            _host.World.SyncWarmZoneStock(zoneIdx);
        return res.Succeeded ? "install_gear:ok" : $"install_gear:refused:{res.Refusal}";
    }

    private string HandleRemoveGear(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "station_id", out string stationId) ||
            !TryReadInt(root, "equipment_ordinal", out int equipmentOrdinal))
            return "remove_gear:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out OrbitalEntity station))
            return "remove_gear:refused:unauthorized_or_unknown_station";

        if (equipmentOrdinal < 0 || equipmentOrdinal >= station.Equipment.Count)
            return "remove_gear:refused:UnsupportedTarget";

        int zoneIdx = _host.FindZoneIndex(station.Zone);
        if (zoneIdx < 0)
            return "remove_gear:invalid_zone";

        _host.World.WarmZones.Touch(zoneIdx);
        var res = StationCommands.RemoveStationGear(_host.World.Cache, station, station.Equipment[equipmentOrdinal], out _);
        if (res.Succeeded)
            _host.World.SyncWarmZoneStock(zoneIdx);
        return res.Succeeded ? "remove_gear:ok" : $"remove_gear:refused:{res.Refusal}";
    }

    private string HandleTrade(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "station_id", out string stationId) ||
            !TryReadString(root, "side", out string sideRaw) ||
            !TryReadString(root, "commodity", out string commodityRaw) ||
            !TryReadLong(root, "quantity", out long quantity) ||
            !TryReadLong(root, "limit_price", out long limitPrice))
            return "trade:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out _))
            return "trade:refused:unauthorized_or_unknown_station";
        if (!TryResolveCommodity(commodityRaw, out CommodityKey commodity))
            return "trade:invalid_commodity";
        if (quantity <= 0 || limitPrice < 0)
            return "trade:invalid_args";

        TradeSide tradeSide;
        if (string.Equals(sideRaw, "buy", StringComparison.OrdinalIgnoreCase))
            tradeSide = TradeSide.Buy;
        else if (string.Equals(sideRaw, "sell", StringComparison.OrdinalIgnoreCase))
            tradeSide = TradeSide.Sell;
        else
            return "trade:invalid_side";

        var payload = new TradeOrder(place, tradeSide, commodity, quantity, limitPrice);
        return EnqueueNjordrOrder("trade", place, root, payload, requireExplicitCommitment: false);
    }

    private string HandleShareIntel(bool hasJson, JsonElement root)
    {
        if (!hasJson || !TryReadInt(root, "target_team_id", out int targetTeam))
            return "share_intel:refused:missing_target_team_id";

        TryReadString(root, "fact_id", out string factIdStr);
        int? aboutTeam = TryReadInt(root, "about_team_id", out int parsedAbout) ? parsedAbout : (int?)null;
        TryReadString(root, "claim_kind", out string claimKind);
        TryReadString(root, "note", out string note);

        return _host.ShareIntel(TeamId, targetTeam, factIdStr, aboutTeam, claimKind, note);
    }

    private string HandleBroadcastAllegation(bool hasJson, JsonElement root)
    {
        if (!hasJson || !TryReadInt(root, "about_team_id", out int aboutTeam))
            return "broadcast_allegation:refused:missing_about_team_id";

        TryReadString(root, "claim_kind", out string claimKind);
        TryReadString(root, "note", out string note);
        TryReadString(root, "fact_id", out string optionalFactId);

        return _host.BroadcastAllegation(TeamId, aboutTeam, claimKind, note, optionalFactId);
    }

    private string HandleSetDiplomacy(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadInt(root, "target_team_id", out int targetTeam) ||
            !TryReadString(root, "stance", out string stance))
            return "set_diplomacy:refused:missing_args";

        bool? explicitEmbargo = TryReadBool(root, "embargo", out bool parsedEmbargo) ? parsedEmbargo : (bool?)null;
        return _host.SetDiplomacy(TeamId, targetTeam, stance, explicitEmbargo);
    }

    private string HandlePostBounty(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            (!TryReadString(root, "station_id", out string stationId) &&
             !TryReadString(root, "place_key", out stationId) &&
             !TryReadString(root, "orbit_key", out stationId)) ||
            !TryReadInt(root, "target_team_id", out int targetTeam) ||
            !TryReadLong(root, "escrow_reward", out long escrowReward))
            return "post_bounty:refused:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out _))
            return "post_bounty:refused:unauthorized_or_unknown_station";
        if (targetTeam < 0 || targetTeam >= _host.Options.TeamCount || targetTeam == TeamId)
            return "post_bounty:refused:invalid_target";
        if (escrowReward <= 0L)
            return "post_bounty:refused:invalid_escrow_reward";

        long currentMinute = _host.Driver.Now.Value;
        long dueMinute = currentMinute + 15L;
        if (TryReadLong(root, "due_at_minute", out long explicitDue))
            dueMinute = explicitDue;
        else if (TryReadLong(root, "due_in_minutes", out long dueIn))
            dueMinute = currentMinute + Math.Max(1L, dueIn);
        if (dueMinute < 0)
            return "post_bounty:refused:invalid_due";

        ActorKey? counterparty = null;
        if (TryReadInt(root, "counterparty_team_id", out int cpTeam))
        {
            if (cpTeam < 0 || cpTeam >= _host.Options.TeamCount || cpTeam == TeamId)
                return "post_bounty:refused:invalid_counterparty";
            counterparty = _host.World.GetSideActor(cpTeam);
        }

        TryReadString(root, "note", out string note);
        string safeNote = string.IsNullOrWhiteSpace(note) ? $"bounty-team-{targetTeam}" : note.Trim();

        CellKey placeCell = _host.World.GetPlaceCell(place);
        var payload = new PostObligationOrder(
            issuingPlace: place,
            commitmentKind: CommitmentKind.Obligation,
            counterparty: counterparty,
            dueAt: new FictionalMinutes(dueMinute),
            period: null,
            dormancy: DormancyPolicy.CancelOrDefault,
            dormancyRecipient: null,
            commodity: null,
            quantity: 0L,
            escrowReward: escrowReward,
            escrowCell: placeCell);

        string enqueueResult = EnqueueNjordrOrder("post_bounty", place, root, payload, requireExplicitCommitment: false, out OrderId? queuedOrderId);
        if (!enqueueResult.StartsWith("post_bounty:queued:", StringComparison.Ordinal))
            return enqueueResult;

        string commitmentTag = enqueueResult.Substring("post_bounty:queued:".Length);
        int lastColon = commitmentTag.LastIndexOf(':');
        string cmdId = lastColon > 0 ? commitmentTag.Substring(0, lastColon) : commitmentTag;
        uint idx = (lastColon > 0 && uint.TryParse(commitmentTag.Substring(lastColon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint parsedIdx))
            ? parsedIdx
            : 0u;

        _host.StagePendingBounty(new AetheriaProfitsRisingHamrHost.OpenBountyEntry
        {
            OrderId = queuedOrderId,
            CommitmentKey = new CommitmentKey(_teamActor, cmdId, idx),
            IssuerTeamId = TeamId,
            TargetTeamId = targetTeam,
            EscrowReward = escrowReward,
            DueAtMinute = dueMinute,
            SubmittedAtMinute = currentMinute,
            Note = safeNote,
        });

        return enqueueResult;
    }

    private string HandlePostObligation(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "station_id", out string stationId) ||
            !TryReadLong(root, "quantity", out long quantity) ||
            !TryReadLong(root, "escrow_reward", out long escrowReward))
            return "post_obligation:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out _))
            return "post_obligation:refused:unauthorized_or_unknown_station";
        if (quantity < 0 || escrowReward < 0)
            return "post_obligation:invalid_args";

        CommitmentKind kind = CommitmentKind.Obligation;
        if (TryReadString(root, "commitment_kind", out string kindRaw) &&
            (!Enum.TryParse(kindRaw, ignoreCase: true, out kind) || !Enum.IsDefined(typeof(CommitmentKind), kind)))
            return "post_obligation:invalid_commitment_kind";

        CommodityKey? commodity = null;
        if (TryReadString(root, "commodity", out string commodityRaw))
        {
            if (!TryResolveCommodity(commodityRaw, out CommodityKey resolved))
                return "post_obligation:invalid_commodity";
            commodity = resolved;
        }

        long currentMinute = _host.Driver.Now.Value;
        long dueMinute = currentMinute + 10L;
        if (TryReadLong(root, "due_at_minute", out long explicitDue))
            dueMinute = explicitDue;
        else if (TryReadLong(root, "due_in_minutes", out long dueIn))
            dueMinute = currentMinute + Math.Max(1L, dueIn);
        if (dueMinute < 0)
            return "post_obligation:invalid_due";

        ActorKey? counterparty = null;
        if (root.TryGetProperty("counterparty_team_id", out JsonElement cpElem) && cpElem.ValueKind != JsonValueKind.Null)
        {
            if (cpElem.ValueKind != JsonValueKind.Number || !cpElem.TryGetInt32(out int cpTeam) ||
                cpTeam < 0 || cpTeam >= _host.Options.TeamCount || cpTeam == TeamId)
                return "post_obligation:invalid_counterparty";
            counterparty = _host.World.GetSideActor(cpTeam);
        }

        CellKey placeCell = _host.World.GetPlaceCell(place);
        var payload = new PostObligationOrder(
            issuingPlace: place,
            commitmentKind: kind,
            counterparty: counterparty,
            dueAt: new FictionalMinutes(dueMinute),
            period: null,
            dormancy: DormancyPolicy.CancelOrDefault,
            dormancyRecipient: null,
            commodity: commodity,
            quantity: quantity,
            escrowReward: escrowReward,
            escrowCell: escrowReward > 0 ? (CellKey?)placeCell : null);

        return EnqueueNjordrOrder("post_obligation", place, root, payload, requireExplicitCommitment: false);
    }

    private string HandleSettleContract(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "station_id", out string stationId) ||
            !TryReadString(root, "final_status", out string statusRaw) ||
            !TryReadLong(root, "paid_amount", out long paidAmount))
            return "settle_contract:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out _))
            return "settle_contract:refused:unauthorized_or_unknown_station";
        if (!Enum.TryParse(statusRaw, ignoreCase: true, out CommitmentStatus finalStatus) ||
            !Enum.IsDefined(typeof(CommitmentStatus), finalStatus) ||
            finalStatus == CommitmentStatus.Active)
            return "settle_contract:invalid_status";
        if (paidAmount < 0)
            return "settle_contract:invalid_paid_amount";

        string reasonCode = TryReadString(root, "reason_code", out string rc) ? rc : "manual-settle";

        ActorKey? settledBy = null;
        if (root.TryGetProperty("settled_by_team_id", out JsonElement sbElem) && sbElem.ValueKind != JsonValueKind.Null)
        {
            if (sbElem.ValueKind != JsonValueKind.Number || !sbElem.TryGetInt32(out int settledTeam) ||
                settledTeam < 0 || settledTeam >= _host.Options.TeamCount)
                return "settle_contract:invalid_settled_by";
            settledBy = _host.World.GetSideActor(settledTeam);
        }

        var payload = new ContractSettlementOrder(place, finalStatus, settledBy, paidAmount, reasonCode);
        return EnqueueNjordrOrder("settle_contract", place, root, payload, requireExplicitCommitment: true);
    }

    private string HandleBuildShip(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "station_id", out string stationId) ||
            !TryReadString(root, "hull_design", out string hullDesignRaw))
            return "build_ship:missing_args";

        if (!TryResolveOwnedPlace(stationId, out PlaceKey place, out OrbitalEntity station))
            return "build_ship:refused:unauthorized_or_unknown_station";

        int zoneIdx = _host.FindZoneIndex(station.Zone);
        if (zoneIdx < 0)
            return "build_ship:invalid_zone";

        CultCache cache = _host.World.Cache;
        ItemManager items = _host.World.Items;
        var hullKey = new CultRecordKey(hullDesignRaw);
        HullData hullData = cache.Get<HullData>(hullKey);
        if (hullData == null || hullData.HullType == HullType.Station || hullData.HullType == HullType.Turret)
            return "build_ship:refused:InvalidHull";

        BuildBill bill = StationCommands.ResolveBuildBill(cache, hullKey, _host.Options.FallbackBuildBills);
        if (bill == null)
            return "build_ship:refused:InvalidBill";

        _host.World.WarmZones.Touch(zoneIdx);
        Zone zone = station.Zone;

        Loadout loadout = ResolveBuildShipLoadout(cache, items, zone, zoneIdx, hullKey, root);
        if (loadout == null)
            return "build_ship:refused:LoadoutMismatch";

        float spawnX = TryReadFloat(root, "spawn_x", out float sx) ? sx : 80f;
        float spawnY = TryReadFloat(root, "spawn_y", out float sy) ? sy : 0f;
        bool piloted = !TryReadBool(root, "piloted", out bool p) || p;

        Func<CraftedItemData, FactionProductData> choose = design =>
        {
            if (design == null) return null;
            CultRecordKey designKey = cache.RefOf(design).Key;
            return cache.GetAll<FactionProductData>()
                .Where(fp => fp.Design.Key.Equals(designKey) && LoadoutGenerator.IsOffered(cache, fp))
                .OrderByDescending(fp => ReferenceEquals(cache.Get(fp.Manufacturer), _teamFaction) ? 1 : 0)
                .ThenBy(fp => fp.Name, StringComparer.Ordinal)
                .FirstOrDefault();
        };

        Ship built = StationCommands.BuildShip(
            items,
            zone,
            station,
            hullKey,
            _teamFaction,
            loadout,
            new EntityHold(station),
            bill,
            choose,
            new float2(spawnX, spawnY),
            new float2(1f, 0f),
            piloted,
            out StationCommandResult res);

        if (!res.Succeeded || built == null)
            return $"build_ship:refused:{res.Refusal}";

        _host.World.SyncWarmZoneStock(zoneIdx);
        string shipId = _host.GetOrAssignShipId(built);
        return $"build_ship:ok:{shipId}";
    }

    private Loadout ResolveBuildShipLoadout(
        CultCache cache,
        ItemManager items,
        Zone zone,
        int zoneIdx,
        CultRecordKey hullKey,
        JsonElement root)
    {
        if (TryReadString(root, "loadout_name", out string loadoutName))
        {
            Loadout named = cache.Get<Loadout>(Loadouts.KeyOf(loadoutName));
            if (named != null && named.Hull.IsSet() && named.Hull.Key.Equals(hullKey))
                return named;
            return null;
        }

        // 1. Existing catalog loadout matching hullKey.
        Loadout existing = cache.GetAll<Loadout>()
            .Where(l => l != null && l.Hull.IsSet() && l.Hull.Key.Equals(hullKey))
            .OrderBy(l => l.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        if (existing != null)
            return existing;

        // 2. Fallback: Mark -> LoadoutGenerator.GenerateShipLoadout -> EntitySerializer.Unpack -> Loadouts.Capture -> Rewind (zero leaked instances).
        var mark = items.Mark();
        var savedRandom = items.Random;
        try
        {
            GalaxyZone gz = _host.World.Galaxy.Zones[zoneIdx];
            var generator = new LoadoutGenerator(ref items.Random, items, _host.World.Galaxy, gz, _teamFaction, 2);
            var pack = generator.GenerateShipLoadout(h => cache.RefOf(h).Key.Equals(hullKey));
            if (pack != null && EntitySerializer.Unpack(items, zone, pack) is Ship tempShip)
            {
                Loadout captured = Loadouts.Capture(items, tempShip, $"pr-fallback:{hullKey.Value}");
                if (captured != null && captured.Hull.IsSet() && captured.Hull.Key.Equals(hullKey))
                    return captured;
            }
        }
        finally
        {
            items.Rewind(mark);
            items.Random = savedRandom;
        }

        return null;
    }

    private static bool TryNormalizeHaulOrderId(string raw, out string normalizedId, out CultRecordKey orderKey)
    {
        normalizedId = null;
        orderKey = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        const string prefix = "haul-order:";
        if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            trimmed = trimmed.Substring(prefix.Length);
        if (string.IsNullOrWhiteSpace(trimmed))
            return false;

        normalizedId = trimmed;
        orderKey = HaulOrderData.KeyOf(normalizedId);
        return true;
    }

    private string HandleSetHaulOrder(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadStringOrNumber(root, "order_id", out string rawOrderId) ||
            !TryReadString(root, "from_station_id", out string fromId) ||
            !TryReadString(root, "to_station_id", out string toId) ||
            !root.TryGetProperty("goods", out JsonElement goodsElem) ||
            goodsElem.ValueKind != JsonValueKind.Array)
            return "set_haul_order:missing_args";

        if (!TryNormalizeHaulOrderId(rawOrderId, out string orderId, out CultRecordKey orderKey))
            return "set_haul_order:refused:invalid_order_id";

        // FoW non-oracle refusal: do not distinguish unknown vs enemy-owned stations or orders.
        if (!TryResolveOwnedPlace(fromId, out _, out OrbitalEntity fromStation) ||
            !TryResolveOwnedPlace(toId, out _, out OrbitalEntity toStation))
            return "set_haul_order:refused:unauthorized_or_invalid_station";

        CultCache cache = _host.World.Cache;
        HaulOrderData existingOrder = cache.Get<HaulOrderData>(orderKey);
        if (existingOrder != null && !IsHaulOrderOwnedByTeam(existingOrder))
            return "set_haul_order:refused:unauthorized_or_invalid_order";

        var goods = new List<CultRecordKey>();
        foreach (JsonElement elem in goodsElem.EnumerateArray())
        {
            string commodityRaw = null;
            if (elem.ValueKind == JsonValueKind.String)
            {
                commodityRaw = elem.GetString();
            }
            else if (elem.ValueKind == JsonValueKind.Object)
            {
                if (elem.TryGetProperty("quantity", out _) ||
                    elem.TryGetProperty("amount", out _) ||
                    elem.TryGetProperty("units", out _))
                    return "set_haul_order:refused:quantity_unsupported";

                if (!TryReadString(elem, "commodity", out commodityRaw) &&
                    !TryReadString(elem, "commodity_key", out commodityRaw))
                    return "set_haul_order:refused:invalid_goods";
            }
            else
            {
                return "set_haul_order:refused:invalid_goods";
            }

            if (string.IsNullOrWhiteSpace(commodityRaw))
                return "set_haul_order:refused:invalid_goods";

            var goodKey = new CultRecordKey(commodityRaw.Trim());
            var item = cache.Get<ItemData>(goodKey);
            if (item == null || !Recipes.IsCommodity(item))
                return $"set_haul_order:refused:unknown_commodity:{goodKey.Value}";
            goods.Add(goodKey);
        }

        if (goods.Count == 0)
            return "set_haul_order:refused:invalid_goods";

        string commitment = TryReadString(root, "commitment", out string c) ? c : $"seat:{SeatId}";
        var res = StationCommands.SetHaulOrder(cache, fromStation, toStation, goods, orderId, commitment);
        return res.Succeeded ? $"set_haul_order:ok:{orderId}" : $"set_haul_order:refused:{res.Refusal}";
    }

    private string HandleCancelHaulOrder(bool hasJson, JsonElement root)
    {
        if (!hasJson || !TryReadStringOrNumber(root, "order_id", out string rawOrderId))
            return "cancel_haul_order:missing_args";

        if (!TryNormalizeHaulOrderId(rawOrderId, out string orderId, out CultRecordKey orderKey))
            return "cancel_haul_order:refused:unauthorized_or_unknown";

        CultCache cache = _host.World.Cache;
        HaulOrderData existingOrder = cache.Get<HaulOrderData>(orderKey);
        if (existingOrder == null || !IsHaulOrderOwnedByTeam(existingOrder))
            return "cancel_haul_order:refused:unauthorized_or_unknown";

        var res = StationCommands.CancelHaulOrder(cache, orderId);
        return res.Succeeded ? $"cancel_haul_order:ok:{orderId}" : $"cancel_haul_order:refused:{res.Refusal}";
    }

    private string HandleAssignShipHaul(bool hasJson, JsonElement root)
    {
        if (!hasJson || !TryReadString(root, "ship_id", out string shipId))
            return "assign_ship_haul:missing_args";

        if (!_host.TryResolveShipById(shipId, out Ship ship) ||
            !ReferenceEquals(ship.Faction, _teamFaction) ||
            !_host.IsShipAlive(ship) ||
            ship.Parent is OrbitalEntity ||
            ship.Zone == null)
            return "assign_ship_haul:refused:unauthorized_or_invalid";

        CultRecordKey orderKey = default;
        if (root.TryGetProperty("order_id", out JsonElement orderElem) && orderElem.ValueKind != JsonValueKind.Null)
        {
            if (!TryReadStringOrNumber(root, "order_id", out string rawOrderId) ||
                !TryNormalizeHaulOrderId(rawOrderId, out _, out orderKey))
                return "assign_ship_haul:refused:invalid_order_id";

            HaulOrderData orderData = _host.World.Cache.Get<HaulOrderData>(orderKey);
            if (orderData == null || !IsHaulOrderOwnedByTeam(orderData))
                return "assign_ship_haul:refused:unauthorized_or_unknown_order";
        }

        var res = StationCommands.AssignShipHaul(_host.World.Cache, ship.Zone, ship, orderKey);
        return res.Succeeded ? "assign_ship_haul:ok" : $"assign_ship_haul:refused:{res.Refusal}";
    }

    private string HandleIssueFleetOrder(bool hasJson, JsonElement root)
    {
        if (!hasJson ||
            !TryReadString(root, "ship_id", out string shipId) ||
            !TryReadString(root, "kind", out string kindRaw))
            return "issue_fleet_order:missing_args";

        if (!_host.TryResolveShipById(shipId, out Ship ship) ||
            !ReferenceEquals(ship.Faction, _teamFaction) ||
            !_host.IsShipAlive(ship) ||
            ship.Parent is OrbitalEntity ||
            ship.Zone == null)
            return "issue_fleet_order:refused:unauthorized_or_invalid";

        if (_host.IsShipAssignedToAnyTacticalSeat(ship))
            return "issue_fleet_order:refused:ship_possessed_by_tactical_seat";

        int zoneIdx = _host.FindZoneIndex(ship.Zone);
        if (zoneIdx >= 0)
            _host.World.WarmZones.Touch(zoneIdx);

        FleetOrder order;
        switch (kindRaw.Trim().ToLowerInvariant())
        {
            case "clear":
            case "none":
                ship.Zone.ClearOrder(ship);
                return "issue_fleet_order:ok:clear";
            case "move_to":
            {
                if (!TryReadFloat(root, "x", out float x) || !TryReadFloat(root, "y", out float y))
                    return "issue_fleet_order:missing_point";
                float arrival = TryReadFloat(root, "arrival_radius", out float r) ? r : 0f;
                order = FleetOrder.MoveTo(new float2(x, y), arrival);
                break;
            }
            case "retreat":
            {
                if (!TryReadFloat(root, "x", out float x) || !TryReadFloat(root, "y", out float y))
                    return "issue_fleet_order:missing_point";
                float arrival = TryReadFloat(root, "arrival_radius", out float r) ? r : 0f;
                order = FleetOrder.Retreat(new float2(x, y), arrival);
                break;
            }
            case "focus_fire":
            {
                if (!TryReadString(root, "target_ship_id", out string targetId) ||
                    !_host.TryResolveShipById(targetId, out Ship targetShip) ||
                    targetShip.Zone != ship.Zone)
                    return "issue_fleet_order:refused:invalid_target";
                order = FleetOrder.FocusFire(new PilotView.ContactId(targetShip));
                break;
            }
            default:
                return "issue_fleet_order:invalid_kind";
        }

        bool ok = ship.Zone.IssueOrder(ship, in order);
        return ok ? $"issue_fleet_order:ok:{kindRaw}" : "issue_fleet_order:refused:zone_rejected";
    }

    private string HandleAssignTacticalSeat(bool hasJson, JsonElement root)
    {
        if (!hasJson || !TryReadString(root, "seat_id", out string targetSeatId))
            return "assign_tactical_seat:missing_seat_id";

        if (!_host.TryGetTacticalSeat(targetSeatId, out ProfitsRisingTacticalSeat tacticalSeat) ||
            tacticalSeat.TeamId != TeamId)
            return "assign_tactical_seat:refused:unauthorized_or_unknown_seat";

        if (root.TryGetProperty("ship_id", out JsonElement shipProp))
        {
            Ship targetShip = null;
            if (shipProp.ValueKind != JsonValueKind.Null)
            {
                if (shipProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(shipProp.GetString()))
                    return "assign_tactical_seat:refused:invalid_ship_id";

                if (!_host.TryResolveShipById(shipProp.GetString().Trim(), out targetShip))
                    return "assign_tactical_seat:refused:unknown_ship";
            }

            if (!_host.TryBindTacticalSeat(tacticalSeat, targetShip, out string error))
                return $"assign_tactical_seat:refused:{error}";
        }

        if (root.TryGetProperty("directive", out JsonElement dirElem) && dirElem.ValueKind != JsonValueKind.Null)
        {
            if (dirElem.ValueKind != JsonValueKind.Object)
                return "assign_tactical_seat:refused:invalid_directive";

            string kind = TryReadString(dirElem, "kind", out string k) ? k : "task";
            int? targetZone = TryReadInt(dirElem, "target_zone_index", out int tz) ? (int?)tz : null;
            string targetStation = TryReadString(dirElem, "target_station_id", out string ts) ? ts : null;
            string targetShipId = TryReadString(dirElem, "target_ship_id", out string tsh) ? tsh : null;
            float2? targetPos = (TryReadFloat(dirElem, "x", out float dx) && TryReadFloat(dirElem, "y", out float dy))
                ? (float2?)new float2(dx, dy)
                : null;
            string note = TryReadString(dirElem, "note", out string n) ? n : null;

            var directive = new StrategicDirective(
                _host.NextDirectiveId(),
                kind,
                targetZone,
                targetStation,
                targetShipId,
                targetPos,
                note,
                _host.World.SimTime);
            tacticalSeat.SetDirective(directive);
        }

        return $"assign_tactical_seat:ok:{tacticalSeat.SeatId}:{tacticalSeat.AssignedShipId ?? "unassigned"}";
    }

    private string HandleSetAlerts(bool hasJson, JsonElement root)
    {
        if (!hasJson)
            return "set_alerts:missing_args";

        StrategicAlertMask mask = _alertMask;
        bool hasRecognized = false;
        foreach (JsonProperty prop in root.EnumerateObject())
        {
            if (prop.Name == "op")
                continue;

            switch (prop.Name)
            {
                case "mask":
                    if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt32(out _))
                        return "set_alerts:invalid_value:mask";
                    hasRecognized = true;
                    break;
                case "station_under_attack":
                case "ship_destroyed":
                case "convoy_raided":
                case "shortage_critical":
                case "economy_tick":
                    if (prop.Value.ValueKind != JsonValueKind.True && prop.Value.ValueKind != JsonValueKind.False)
                        return $"set_alerts:invalid_value:{prop.Name}";
                    hasRecognized = true;
                    break;
                default:
                    return $"set_alerts:unknown_field:{prop.Name}";
            }
        }

        if (!hasRecognized)
            return "set_alerts:missing_args";

        if (TryReadInt(root, "mask", out int explicitMask))
        {
            mask = (StrategicAlertMask)(uint)explicitMask;
        }
        else
        {
            ApplyAlertFlag(root, "station_under_attack", StrategicAlertMask.StationUnderAttack, ref mask);
            ApplyAlertFlag(root, "ship_destroyed", StrategicAlertMask.ShipDestroyed, ref mask);
            ApplyAlertFlag(root, "convoy_raided", StrategicAlertMask.ConvoyRaided, ref mask);
            ApplyAlertFlag(root, "shortage_critical", StrategicAlertMask.ShortageCritical, ref mask);
            ApplyAlertFlag(root, "economy_tick", StrategicAlertMask.EconomyTick, ref mask);
        }

        _alertMask = mask;
        return $"set_alerts:ok:{(uint)_alertMask}";
    }

    private static void ApplyAlertFlag(JsonElement root, string name, StrategicAlertMask bit, ref StrategicAlertMask mask)
    {
        if (TryReadBool(root, name, out bool enabled))
        {
            if (enabled) mask |= bit;
            else mask &= ~bit;
        }
    }

    private string EnqueueNjordrOrder(
        string verb,
        PlaceKey place,
        JsonElement root,
        StrategicOrderPayload payload,
        bool requireExplicitCommitment)
    {
        return EnqueueNjordrOrder(verb, place, root, payload, requireExplicitCommitment, out _);
    }

    private string EnqueueNjordrOrder(
        string verb,
        PlaceKey place,
        JsonElement root,
        StrategicOrderPayload payload,
        bool requireExplicitCommitment,
        out OrderId? queuedOrderId)
    {
        queuedOrderId = null;
        CellKey cell = _host.World.GetPlaceCell(place);
        OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(_teamActor, cell);
        if (!_officeBrains.TryGetValue(office, out QueuedOfficeBrain brain))
            return $"{verb}:refused:no_office_for_cell";

        CommitmentKey commitment;
        if (TryReadCommitmentKey(root, out CommitmentKey explicitCommitment))
        {
            if (explicitCommitment.Promisor != _teamActor)
                return $"{verb}:refused:commitment_promisor_mismatch";
            commitment = explicitCommitment;
        }
        else if (requireExplicitCommitment)
        {
            return $"{verb}:missing_commitment_key";
        }
        else
        {
            long seq = _orderSeq++;
            commitment = new CommitmentKey(_teamActor, $"{SeatId}-{verb}-{seq}", 0u);
        }

        long orderSeq = _orderSeq++;
        var orderId = new OrderId(office, $"{SeatId}-{verb}-{orderSeq}", 0u);
        try
        {
            var draft = new StrategicOrderDraft(orderId, commitment, payload);
            brain.Enqueue(draft);
            queuedOrderId = orderId;
            return $"{verb}:queued:{commitment.CommandId}:{commitment.Index}";
        }
        catch (ArgumentException ex)
        {
            return $"{verb}:refused:{AetheriaProfitsRisingHamrHost.SanitizeAscii(ex.Message)}";
        }
    }

    private bool TryReadCommitmentKey(JsonElement root, out CommitmentKey key)
    {
        key = default;
        if (TryReadString(root, "commitment_command_id", out string cmdId))
        {
            uint idx = TryReadInt(root, "commitment_index", out int parsedIdx) && parsedIdx >= 0 ? (uint)parsedIdx : 0u;
            key = new CommitmentKey(_teamActor, cmdId, idx);
            return true;
        }
        if (TryReadString(root, "commitment_key", out string rawKey))
        {
            // Accept "<commandId>:<index>" or "<commandId>".
            int lastColon = rawKey.LastIndexOf(':');
            if (lastColon > 0 && uint.TryParse(rawKey.Substring(lastColon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint idx))
            {
                key = new CommitmentKey(_teamActor, rawKey.Substring(0, lastColon), idx);
                return true;
            }
            key = new CommitmentKey(_teamActor, rawKey, 0u);
            return true;
        }
        return false;
    }

    private bool TryResolveOwnedPlace(string stationId, out PlaceKey place, out OrbitalEntity station)
    {
        station = null;
        if (!_host.World.TryGetPlaceById(stationId, out place))
            return false;
        if (_host.World.GetStationOwner(place) != _teamActor)
            return false;
        station = _host.World.GetStationEntity(place);
        return station != null;
    }

    private bool IsHaulOrderOwnedByTeam(HaulOrderData order)
    {
        if (order == null || !order.From.IsSet() || !order.To.IsSet())
            return false;
        return TryResolveOwnedPlace(order.From.Key.Value, out _, out _) &&
               TryResolveOwnedPlace(order.To.Key.Value, out _, out _);
    }

    private bool TryResolveCommodity(string raw, out CommodityKey commodity)
    {
        commodity = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (_host.World.TryGetCommodityByRecord(new CultRecordKey(trimmed), out commodity))
            return true;

        // Also accept "aetheria.item:<record>" format.
        const string prefix = AetheriaNjordrWorld.ItemSchema + ":";
        if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
        {
            return _host.World.TryGetCommodityByRecord(new CultRecordKey(trimmed.Substring(prefix.Length)), out commodity);
        }
        return false;
    }

    private bool HasTeamPresenceInCell(CellKey cell)
    {
        IReadOnlyList<PlaceKey> places = _host.World.GetPlacesInCell(cell);
        for (int i = 0; i < places.Count; i++)
        {
            PlaceKey p = places[i];
            if (_host.World.GetStationOwner(p) == _teamActor && _host.World.IsStationLive(p))
                return true;
        }

        int zoneIdx = _host.World.GetCellZoneIndex(cell);
        if (zoneIdx >= 0 && zoneIdx < _host.World.Galaxy.Zones.Length)
        {
            Zone z = _host.World.Galaxy.Zones[zoneIdx].Contents;
            if (z != null)
            {
                foreach (Entity e in z.Entities)
                {
                    if (e is Ship s && ReferenceEquals(s.Faction, _teamFaction) && _host.IsShipAlive(s))
                        return true;
                    if (e is OrbitalEntity station && station.Children != null)
                    {
                        for (int c = 0; c < station.Children.Count; c++)
                        {
                            if (station.Children[c] is Ship docked &&
                                ReferenceEquals(docked.Faction, _teamFaction) &&
                                _host.IsShipAlive(docked))
                                return true;
                        }
                    }
                }
            }
        }
        return false;
    }

    private string BuildStrategicStateJson()
    {
        AetheriaNjordrWorld world = _host.World;
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = AetheriaProfitsRisingHamrHost.AsciiJsonOptions.Encoder }))
        {
            w.WriteStartObject();
            w.WriteNumber("sim_time_s", world.SimTime);
            w.WriteNumber("economy_tick", world.TickCount);
            w.WriteNumber("team_id", TeamId);
            w.WriteString("actor", _teamActor.ToString());
            w.WriteBoolean("match_ended", _host.MatchEnded);
            if (_host.WinnerTeamId.HasValue)
                w.WriteNumber("winner_team_id", _host.WinnerTeamId.Value);
            else
                w.WriteNull("winner_team_id");
            w.WriteString("last_action_result", _lastActionResult ?? string.Empty);
            w.WriteNumber("alert_mask", (uint)_alertMask);
            if (!string.IsNullOrWhiteSpace(_lastAlertName))
                w.WriteString("alert_name", _lastAlertName);
            else
                w.WriteNull("alert_name");

            w.WriteStartArray("alert_names");
            for (int i = 0; i < _lastAlertNames.Count; i++)
                w.WriteStringValue(_lastAlertNames[i]);
            w.WriteEndArray();

            // Warm-zone telemetry: strictly own focused_zone_index and own team's tactical_pins only.
            if (_focusedZoneIndex.HasValue)
                w.WriteNumber("focused_zone_index", _focusedZoneIndex.Value);
            else
                w.WriteNull("focused_zone_index");

            w.WriteStartArray("tactical_pins");
            IReadOnlyList<ProfitsRisingTacticalSeat> teamTactical = _host.GetTeamTacticalSeats(TeamId);
            for (int i = 0; i < teamTactical.Count; i++)
            {
                ProfitsRisingTacticalSeat ts = teamTactical[i];
                int? pinnedZone = world.WarmZones.GetPinnedZoneFor(ts.PinId);
                w.WriteStartObject();
                w.WriteString("seat_id", ts.SeatId);
                if (ts.AssignedShipId != null)
                    w.WriteString("ship_id", ts.AssignedShipId);
                else
                    w.WriteNull("ship_id");
                if (pinnedZone.HasValue)
                    w.WriteNumber("pinned_zone_index", pinnedZone.Value);
                else
                    w.WriteNull("pinned_zone_index");
                w.WriteBoolean("alive", ts.AssignedShip != null && _host.IsShipAlive(ts.AssignedShip));
                w.WriteBoolean("docked", ts.AssignedShip != null && ts.AssignedShip.Parent is OrbitalEntity);
                if (ts.CurrentDirective != null)
                    w.WriteNumber("directive_id", ts.CurrentDirective.DirectiveId);
                else
                    w.WriteNull("directive_id");
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // Own stations only.
            w.WriteStartArray("stations");
            IReadOnlyList<PlaceKey> allPlaces = world.GetAllPlaces();
            for (int i = 0; i < allPlaces.Count; i++)
            {
                PlaceKey place = allPlaces[i];
                if (world.GetStationOwner(place) != _teamActor)
                    continue;
                OrbitalEntity station = world.GetStationEntity(place);
                int zoneIdx = world.GetCellZoneIndex(world.GetPlaceCell(place));
                bool live = world.IsStationLive(place);

                w.WriteStartObject();
                w.WriteString("station_id", place.Import.Record);
                w.WriteString("orbit_key", station.OrbitData.Value ?? string.Empty);
                w.WriteNumber("zone_index", zoneIdx);
                w.WriteBoolean("live", live);
                w.WriteNumber("equipment_count", station.Equipment.Count);
                w.WriteNumber("market_count", world.GetConfiguredMarkets(place).Count);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // Own live ships only (free-flying in zone.Entities + docked in station.Children).
            w.WriteStartArray("ships");
            var emittedShips = new HashSet<Ship>();
            for (int z = 0; z < world.Galaxy.Zones.Length; z++)
            {
                Zone zone = world.Galaxy.Zones[z].Contents;
                if (zone == null) continue;
                foreach (Entity e in zone.Entities)
                {
                    if (e is Ship ship &&
                        ReferenceEquals(ship.Faction, _teamFaction) &&
                        _host.IsShipAlive(ship) &&
                        emittedShips.Add(ship))
                    {
                        WriteShipJson(w, ship, zone, z, ship.Parent as OrbitalEntity, teamTactical);
                    }
                    else if (e is OrbitalEntity station && station.Children != null)
                    {
                        for (int c = 0; c < station.Children.Count; c++)
                        {
                            if (station.Children[c] is Ship dockedShip &&
                                ReferenceEquals(dockedShip.Faction, _teamFaction) &&
                                _host.IsShipAlive(dockedShip) &&
                                emittedShips.Add(dockedShip))
                            {
                                WriteShipJson(w, dockedShip, zone, z, station, teamTactical);
                            }
                        }
                    }
                }
            }
            w.WriteEndArray();

            // Own haul orders only.
            w.WriteStartArray("haul_orders");
            foreach (HaulOrderData order in world.Cache.GetAll<HaulOrderData>()
                .OrderBy(o => world.Cache.RefOf(o).Key.Value, StringComparer.Ordinal))
            {
                if (!IsHaulOrderOwnedByTeam(order))
                    continue;
                w.WriteStartObject();
                w.WriteString("order_key", world.Cache.RefOf(order).Key.Value);
                w.WriteString("from_orbit", order.From.Key.Value ?? string.Empty);
                w.WriteString("to_orbit", order.To.Key.Value ?? string.Empty);
                w.WriteNumber("goods_count", order.Goods?.Count ?? 0);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // Actor-scoped open obligations only.
            w.WriteStartArray("open_obligations");
            IReadOnlyList<AetheriaNjordrWorld.TrackedObligation> obs = world.GetOpenObligations(_teamActor);
            for (int i = 0; i < obs.Count; i++)
            {
                var ob = obs[i];
                w.WriteStartObject();
                w.WriteString("commitment_command_id", ob.Key.CommandId);
                w.WriteNumber("commitment_index", ob.Key.Index);
                w.WriteString("issuing_station_id", ob.IssuingPlace.Import.Record);
                w.WriteNumber("quantity", ob.Quantity);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // Strictly fog-of-war filtered LastTickFacts.
            w.WriteStartArray("last_tick_facts");
            IReadOnlyList<StrategicRecord> facts = world.LastTickFacts;
            for (int i = 0; i < facts.Count; i++)
            {
                StrategicRecord rec = facts[i];
                if (rec == null) continue;

                bool visible;
                if (rec.Payload is MarketReportRecord)
                {
                    visible = HasTeamPresenceInCell(rec.Cell);
                }
                else
                {
                    visible = rec.IssuerActor == _teamActor;
                }

                if (!visible) continue;

                w.WriteStartObject();
                w.WriteString("kind", rec.Payload.Kind.ToString());
                w.WriteString("place", rec.Id.IssuerPlace.ToString());
                w.WriteString("cell", rec.Cell.Value);
                w.WriteString("issuer", rec.IssuerActor.ToString());
                if (rec.Payload is MarketReportRecord mr)
                {
                    w.WriteString("commodity", mr.Commodity.IsImport ? mr.Commodity.Import.Record : mr.Commodity.ToString());
                    w.WriteNumber("reported_stock", mr.ReportedStock);
                    w.WriteNumber("buy_price", mr.BuyPrice);
                    w.WriteNumber("sell_price", mr.SellPrice);
                    w.WriteNumber("settled_volume", mr.SettledVolume);
                }
                else if (rec.Payload is ShortageRecord sr)
                {
                    w.WriteString("commodity", sr.Commodity.IsImport ? sr.Commodity.Import.Record : sr.Commodity.ToString());
                    if (sr.SlotOrdinal.HasValue)
                        w.WriteNumber("slot_ordinal", sr.SlotOrdinal.Value);
                    else
                        w.WriteNull("slot_ordinal");
                    w.WriteNumber("missing_units", sr.MissingUnits);
                    w.WriteString("reason_code", sr.ReasonCode);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();

            // Directed standings & diplomacy state (own row + incoming stance only).
            var embargoedIds = new List<int>();
            var hostileIds = new List<int>();
            var alliedIds = new List<int>();
            w.WriteStartArray("standings");
            if (world.Galaxy.Standings != null)
            {
                for (int other = 0; other < _host.Options.TeamCount; other++)
                {
                    if (other == TeamId) continue;
                    Faction otherFaction = world.GetSideFaction(other);
                    var outgoing = world.Galaxy.Standings.Get(_teamFaction, otherFaction);
                    var incoming = world.Galaxy.Standings.Get(otherFaction, _teamFaction);
                    var otherHandle = world.Cache.TryGetHandle(otherFaction);
                    string otherKey = otherHandle.HasValue && otherHandle.Value.Key.IsSet()
                        ? otherHandle.Value.Key.Value
                        : (otherFaction?.Name ?? $"team-{other}");

                    if (outgoing.Embargoed) embargoedIds.Add(other);
                    if (outgoing.Relationship == FactionRelationship.Hostile || outgoing.Relationship == FactionRelationship.Hated)
                        hostileIds.Add(other);
                    if (outgoing.Relationship == FactionRelationship.Beloved || outgoing.Score >= RuntimeFactionStandings.StanceAllyScore)
                        alliedIds.Add(other);

                    w.WriteStartObject();
                    w.WriteNumber("team_id", other);
                    w.WriteString("faction_key", otherKey);
                    w.WriteNumber("score", outgoing.Score);
                    w.WriteNumber("trust", outgoing.Trust);
                    w.WriteString("relationship", outgoing.Relationship.ToString());
                    w.WriteBoolean("embargoed", outgoing.Embargoed);
                    w.WriteString("incoming_relationship", incoming.Relationship.ToString());
                    w.WriteBoolean("incoming_embargoed", incoming.Embargoed);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();

            w.WriteStartObject("diplomacy");
            w.WriteStartArray("embargoed_team_ids");
            for (int i = 0; i < embargoedIds.Count; i++) w.WriteNumberValue(embargoedIds[i]);
            w.WriteEndArray();
            w.WriteStartArray("hostile_team_ids");
            for (int i = 0; i < hostileIds.Count; i++) w.WriteNumberValue(hostileIds[i]);
            w.WriteEndArray();
            w.WriteStartArray("allied_team_ids");
            for (int i = 0; i < alliedIds.Count; i++) w.WriteNumberValue(alliedIds[i]);
            w.WriteEndArray();
            w.WriteEndObject();

            // Fog-of-war held Aetherlight evidence (scandal:/scan:/bounty: facts known to own faction).
            w.WriteStartArray("held_evidence");
            if (_host.RunHost != null)
            {
                Al.SubjectId ownSubj = _host.RunHost.LookupFaction(world.Cache, _teamFaction);
                if (!ownSubj.IsEmpty)
                {
                    Al.ObserverSnapshot snap = _host.RunHost.Observer.GetKnowledge(ownSubj);
                    for (int i = 0; i < snap.Knowledge.Count; i++)
                    {
                        Al.KnowledgeView kv = snap.Knowledge[i];
                        if (!_host.RunHost.TryGetFactStanding(kv.Fact, out Al.SubjectId? authorSubj, out _, out string recKey))
                            continue;
                        if (string.IsNullOrEmpty(recKey)) continue;
                        if (!recKey.StartsWith("scandal:", StringComparison.Ordinal) &&
                            !recKey.StartsWith("scan:", StringComparison.Ordinal) &&
                            !recKey.StartsWith("bounty:", StringComparison.Ordinal))
                            continue;

                        int? aboutTeam = null;
                        if (Al.Sifter.ParsedFactKey.TryParseAboutSubject(recKey, out Al.SubjectId aboutSubj) &&
                            _host.TryGetTeamIdForSubject(aboutSubj, out int parsedAboutTeam))
                        {
                            aboutTeam = parsedAboutTeam;
                        }

                        w.WriteStartObject();
                        w.WriteString("fact_id", kv.Fact.Value.ToString("D"));
                        w.WriteString("record_key", recKey);
                        w.WriteString("confidence", kv.Confidence.ToString());
                        if (authorSubj.HasValue)
                            w.WriteString("author_subject", authorSubj.Value.Value.ToString("D"));
                        else
                            w.WriteNull("author_subject");
                        if (aboutTeam.HasValue)
                            w.WriteNumber("about_team_id", aboutTeam.Value);
                        else
                            w.WriteNull("about_team_id");
                        w.WriteBoolean("verified", _host.IsVerifiedMismatchFact(kv.Fact));
                        w.WriteString("statement", AetheriaProfitsRisingHamrHost.SanitizeAscii(kv.Statement.Value ?? string.Empty));
                        w.WriteEndObject();
                    }
                }
            }
            w.WriteEndArray();

            // Open bounties backed by real Njordr PostObligationOrder escrow.
            w.WriteStartArray("open_bounties");
            IReadOnlyList<AetheriaProfitsRisingHamrHost.OpenBountyEntry> bounties = _host.GetOpenBounties();
            for (int i = 0; i < bounties.Count; i++)
            {
                var b = bounties[i];
                w.WriteStartObject();
                w.WriteString("commitment_command_id", b.CommitmentKey.CommandId);
                w.WriteNumber("commitment_index", b.CommitmentKey.Index);
                w.WriteNumber("issuer_team_id", b.IssuerTeamId);
                w.WriteNumber("target_team_id", b.TargetTeamId);
                w.WriteNumber("escrow_reward", b.EscrowReward);
                w.WriteNumber("due_at_minute", b.DueAtMinute);
                w.WriteString("note", AetheriaProfitsRisingHamrHost.SanitizeAscii(b.Note ?? string.Empty));
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private void WriteShipJson(
        Utf8JsonWriter w,
        Ship ship,
        Zone zone,
        int zoneIndex,
        OrbitalEntity dockedStation,
        IReadOnlyList<ProfitsRisingTacticalSeat> teamTactical)
    {
        string shipId = _host.GetOrAssignShipId(ship);
        string assignedSeatId = null;
        for (int t = 0; t < teamTactical.Count; t++)
        {
            if (ReferenceEquals(teamTactical[t].AssignedShip, ship))
            {
                assignedSeatId = teamTactical[t].SeatId;
                break;
            }
        }

        bool canFire = false;
        float maxWeaponRange = 0f;
        if (ship.Weapons != null)
        {
            foreach (var weapon in ship.Weapons)
            {
                if (weapon.Item == null || !weapon.Item.Enabled.Value || weapon.Item.EquippableItem.IsDestroyed) continue;
                float range = AetheriaEinheriAdapter.ReadEffectiveWeaponRange(weapon, ship.ItemManager);
                canFire = true;
                if (range > maxWeaponRange) maxWeaponRange = range;
            }
        }

        string hullName = (ship.EquippedHull?.Data as EquippableItemData)?.Name
            ?? ship.EquippedHull?.Data?.Name
            ?? ship.Name
            ?? string.Empty;
        float maxSpeed = Agent.TopSpeedOf(ship);

        w.WriteStartObject();
        w.WriteString("ship_id", shipId);
        w.WriteString("hull_name", hullName);
        w.WriteBoolean("can_fire", canFire);
        w.WriteNumber("max_weapon_range", maxWeaponRange);
        w.WriteNumber("max_speed", float.IsFinite(maxSpeed) ? maxSpeed : 0f);
        w.WriteNumber("zone_index", zoneIndex);
        w.WriteBoolean("docked", dockedStation != null);
        if (dockedStation != null && !string.IsNullOrEmpty(dockedStation.OrbitData.Value))
            w.WriteString("docked_station_id", dockedStation.OrbitData.Value);
        else
            w.WriteNull("docked_station_id");
        w.WriteBoolean("is_minion", zone.HasMinionAgent(ship));
        if (ship.Haul.Key.IsSet())
            w.WriteString("haul_order_id", ship.Haul.Key.Value);
        else
            w.WriteNull("haul_order_id");
        if (assignedSeatId != null)
            w.WriteString("tactical_seat_id", assignedSeatId);
        else
            w.WriteNull("tactical_seat_id");
        w.WriteEndObject();
    }

    private static bool TryReadString(JsonElement root, string name, out string value)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
            return false;
        string s = prop.GetString();
        if (string.IsNullOrWhiteSpace(s)) return false;
        value = s.Trim();
        return true;
    }

    private static bool TryReadStringOrNumber(JsonElement root, string name, out string value)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement prop))
            return false;
        if (prop.ValueKind == JsonValueKind.String)
        {
            string s = prop.GetString();
            if (string.IsNullOrWhiteSpace(s)) return false;
            value = s.Trim();
            return true;
        }
        if (prop.ValueKind == JsonValueKind.Number)
        {
            value = prop.GetRawText().Trim();
            return !string.IsNullOrWhiteSpace(value);
        }
        return false;
    }

    private static bool TryReadInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out JsonElement prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetInt32(out value);
    }

    private static bool TryReadLong(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out JsonElement prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetInt64(out value);
    }

    private static bool TryReadFloat(JsonElement root, string name, out float value)
    {
        value = 0f;
        if (!root.TryGetProperty(name, out JsonElement prop) || prop.ValueKind != JsonValueKind.Number)
            return false;
        if (!prop.TryGetSingle(out value) || !float.IsFinite(value))
            return false;
        return true;
    }

    private static bool TryReadBool(JsonElement root, string name, out bool value)
    {
        value = false;
        if (!root.TryGetProperty(name, out JsonElement prop))
            return false;
        if (prop.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (prop.ValueKind == JsonValueKind.False) { value = false; return true; }
        return false;
    }
}
