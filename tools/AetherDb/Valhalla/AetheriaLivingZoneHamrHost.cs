using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Weaver;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Hamr;
using GameCult.Valhalla;
using UniRx;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

// Headless living-zone IHamrHost driving a sandbox zone through unmodified HamrSession, PilotView,
// and AetheriaEinheriAdapter(livingZone: true), with multi-seat co-op support via MultiSeatHost.
public sealed class AetheriaLivingZoneHamrHost : IHamrHost, IDisposable
{
    private const int MaxBufferedCollisions = 128;
    private const int MaxBufferedEvents = 128;

    private sealed class ReferenceIdentityComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceIdentityComparer Instance = new ReferenceIdentityComparer();
        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }

    private static readonly JsonSerializerOptions AsciiJsonOptions = new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.Default,
        WriteIndented = false
    };

    private readonly AetheriaArenaAssets _assets;
    private readonly int _seed;
    private readonly double _fixedDt;
    private readonly int _playerCount;
    private readonly AetherlightRunHost _narrativeHost;
    private readonly SubjectId _playerNarrativeSubject;
    private readonly Action<AetherlightRunHost, LivingZoneSandboxBuilder.SandboxWorld> _narrativeBinder;
    private readonly List<SandboxSeat> _seats;
    private readonly SingleSeatActorProxy _singleSeatActorProxy;
    private readonly MultiSeatHostView _multiSeatHostView;

    private LivingZoneSandboxBuilder.SandboxWorld _world;
    private Zone _zone;
    private ItemManager _itemManager;
    private PilotView _view;
    private CompositeDisposable _rxSubs;

    private int _cachedMatchSeed;
    private long _tickCount;
    private bool _isPaused = true;
    private bool _windowRanTicks;
    private bool _disposed;

    public IEinheri Actor
    {
        get
        {
            GetSingleSeatOrThrow();
            return _singleSeatActorProxy;
        }
    }

    public IMultiSeatHamrHost MultiSeatHost => _multiSeatHostView;
    public SmartObjectOntology Ontology => AetheriaSmartObjects.Ontology;
    public bool ExitRequested { get; private set; }
    public int ExitCode { get; private set; }
    public bool IsPaused => _isPaused;

    internal Zone Zone => _zone;
    internal ItemManager ItemManager => _itemManager;
    internal Ship Player => _seats[0].Player;
    internal IReadOnlyList<Ship> Players => _world?.Players;
    internal int Credits => _seats[0].Credits;
    internal AetheriaEinheriAdapter Adapter => _seats[0].Adapter;
    internal int SeatCount => _seats.Count;
    internal long TickCount => _tickCount;
    internal int GetSeatCredits(int seatIndex) => _seats[seatIndex].Credits;
    internal AetheriaEinheriAdapter GetSeatAdapter(int seatIndex) => _seats[seatIndex].Adapter;

    public AetheriaLivingZoneHamrHost(
        AetheriaArenaAssets assets,
        int seed,
        double? fixedDt = null,
        AetherlightRunHost narrativeHost = null,
        SubjectId playerNarrativeSubject = default,
        Action<AetherlightRunHost, LivingZoneSandboxBuilder.SandboxWorld> narrativeBinder = null,
        int playerCount = 1)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        if (playerCount < 1 || playerCount > 4)
            throw new ArgumentOutOfRangeException(nameof(playerCount), playerCount, "playerCount must be in [1, 4].");
        _seed = seed;
        _fixedDt = fixedDt.HasValue && double.IsFinite(fixedDt.Value) && fixedDt.Value > 0.0
            ? fixedDt.Value
            : SimClock.GameStep;
        _playerCount = playerCount;
        _narrativeHost = narrativeHost;
        _playerNarrativeSubject = playerNarrativeSubject;
        _narrativeBinder = narrativeBinder;

        _seats = new List<SandboxSeat>(_playerCount);
        for (int i = 0; i < _playerCount; i++)
        {
            _seats.Add(new SandboxSeat(this, $"player{i}", i));
        }

        _singleSeatActorProxy = new SingleSeatActorProxy(this);
        _multiSeatHostView = new MultiSeatHostView(this);
        InitializeSandbox();
    }

    private SandboxSeat GetSingleSeatOrThrow()
    {
        if (_seats.Count != 1)
        {
            throw new InvalidOperationException(
                $"Legacy single-seat IHamrHost member cannot be called when {_seats.Count} seats are configured. Use MultiSeatHost instead.");
        }
        return _seats[0];
    }

    private void InitializeSandbox()
    {
        _rxSubs?.Dispose();
        _rxSubs = null;
        if (_narrativeHost != null && _zone != null)
        {
            _narrativeHost.Detach(_zone);
        }

        for (int i = 0; i < _seats.Count; i++)
        {
            _seats[i].DisposeAdapterAndResetState();
        }

        _world?.Dispose();
        _world = null;
        _tickCount = 0;

        _world = LivingZoneSandboxBuilder.Build(_assets, _seed, _playerCount);
        _zone = _world.Zone;
        _itemManager = _world.ItemManager;
        _view = new PilotView(_world.Players.ToArray());

        AetheriaNarrativeBinding seat0Narrative = null;
        if (_narrativeHost != null)
        {
            SubjectId subject = !_playerNarrativeSubject.IsEmpty
                ? _playerNarrativeSubject
                : _narrativeHost.LookupPilot("player");
            _narrativeHost.Attach(_zone);
            _narrativeHost.BindEntity(_world.Players[0], subject);
            _narrativeBinder?.Invoke(_narrativeHost, _world);
            seat0Narrative = new AetheriaNarrativeBinding(subject, _narrativeHost);
        }

        for (int i = 0; i < _seats.Count; i++)
        {
            var seat = _seats[i];
            seat.Player = _world.Players[i];
            seat.Credits = _world.StartingCredits;
            seat.Narrative = i == 0 ? seat0Narrative : null;
            seat.LastNarrativeSurface = DeliverySurface.ContractBoard;

            uint actorId = (uint)(i + 1);
            const uint teamId = 1u;
            seat.Adapter = new AetheriaEinheriAdapter(
                seat.Player,
                _view,
                actorId: actorId,
                teamId: teamId,
                matchSeedOverride: _seed,
                livingZone: true,
                narrativeBinding: seat.Narrative);

            var initialObs = seat.Adapter.Observe();
            seat.CachedActorId = initialObs.Tick.ActorId;
            seat.CachedTeamId = initialObs.Tick.TeamId;
            _cachedMatchSeed = initialObs.Tick.MatchSeed;
            seat.CachedCapabilities = seat.Adapter.Capabilities;
            seat.LastKnownSelf = initialObs.Self;
            seat.FrozenTick = initialObs.Tick.Tick;
            seat.FrozenSimTime = initialObs.Tick.ElapsedTimeSec;
            seat.StateDirty = true;
            seat.LastActionResult = "ready";
        }

        SubscribeHostEvents();
        _windowRanTicks = false;
    }

    private bool IsSeatAlive(SandboxSeat seat) =>
        seat.Player != null &&
        ((_zone != null && _zone.Entities.Contains(seat.Player)) ||
         (seat.Player.Parent is OrbitalEntity && (seat.Player.Hull == null || !seat.Player.Hull.IsDestroyed)));

    private AetheriaEinheriAdapter GetLiveAdapter(SandboxSeat seat) => IsSeatAlive(seat) ? seat.Adapter : null;

    public void ApplyDevOp(HamrDevOp op)
    {
        ApplyDevOp(GetSingleSeatOrThrow(), op);
    }

    private void ApplyDevOp(SandboxSeat seat, HamrDevOp op)
    {
        ThrowIfDisposed();
        if (op == null) return;

        seat.StateDirty = true;

        if (op.Reset)
        {
            if (_seats.Count > 1 && seat.PlayerIndex != 0)
            {
                seat.LastActionResult = "dev_op:reset_forbidden_for_non_host_seat";
                seat.AddEvent("dev_op:reset_forbidden_for_non_host_seat");
                return;
            }

            InitializeSandbox();
            for (int i = 0; i < _seats.Count; i++)
                _seats[i].AddEvent("dev_op:reset");
            return;
        }

        if (op.Teleport != null)
        {
            seat.LastActionResult = "dev_op:forbidden_in_sandbox";
            seat.AddEvent("dev_op:forbidden_in_sandbox");
        }

        if (!string.IsNullOrEmpty(op.SwapArchetype))
        {
            seat.LastActionResult = "dev_op:forbidden_in_sandbox";
            seat.AddEvent("dev_op:forbidden_in_sandbox");
        }

        if (!string.IsNullOrEmpty(op.CustomOp))
        {
            seat.LastActionResult = ApplyCustomOp(seat, op.CustomOp, op.CustomPayload, out bool sharedWorldMutated);
            seat.AddEvent("custom_op:" + seat.LastActionResult);
            if (sharedWorldMutated)
            {
                for (int i = 0; i < _seats.Count; i++)
                    _seats[i].StateDirty = true;
            }
        }
    }

    public void SetCamera(float? yawDeg, float? pitchDeg, string mode)
    {
    }

    public void SyncPauseState(bool paused)
    {
        _isPaused = paused;
        if (paused && _windowRanTicks)
        {
            _windowRanTicks = false;
            for (int i = 0; i < _seats.Count; i++)
                _seats[i].StateDirty = true;
        }
    }

    public string CaptureFramePng(string outPath) => null;

    public void FlushRender()
    {
    }

    public void DrainCollisions(List<HamrCollisionEvent> destination)
    {
        GetSingleSeatOrThrow().DrainCollisions(destination);
    }

    public void DrainEvents(List<string> destination)
    {
        GetSingleSeatOrThrow().DrainEvents(destination);
    }

    public void RequestQuit(int exitCode)
    {
        ExitCode = exitCode;
        ExitRequested = true;
        Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _rxSubs?.Dispose();
        _rxSubs = null;
        if (_narrativeHost != null && _zone != null)
        {
            _narrativeHost.Detach(_zone);
        }
        for (int i = 0; i < _seats.Count; i++)
        {
            _seats[i].DisposeAdapterAndResetState();
        }
        _world?.Dispose();
        _world = null;
        _zone = null;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AetheriaLivingZoneHamrHost));
    }

    private void FlushScanCompletions(SandboxSeat seat)
    {
        if (seat.Adapter == null) return;
        seat.ScanHandleScratch.Clear();
        seat.Adapter.ConsumeScanCompletedHandles(seat.ScanHandleScratch);
        if (seat.ScanHandleScratch.Count == 0) return;

        for (int i = 0; i < seat.ScanHandleScratch.Count; i++)
            seat.PendingScanEvents.Add($"scan_completed:{seat.ScanHandleScratch[i]}");
        seat.StateDirty = true;
    }

    private string ApplyCustomOp(SandboxSeat seat, string raw, string payload, out bool sharedWorldMutated)
    {
        sharedWorldMutated = false;
        if (!IsSeatAlive(seat))
            return "error:player_dead";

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
                verb = opProp.GetString() ?? "";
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

        var player = seat.Player;
        var adapter = seat.Adapter;

        switch (verb)
        {
            case "observe":
                adapter.Observe();
                FlushScanCompletions(seat);
                return "observe:ok";

            case "scan_target":
            {
                if (!hasJson || !TryReadUlong(root, "handle_id", out ulong handleId))
                    return "scan_target:missing_handle_id";
                if (player.Parent is OrbitalEntity)
                    return "scan_target:docked";
                adapter.Observe();
                return adapter.SetScanTarget(handleId) ? "scan_target:ok" : "scan_target:invalid_handle";
            }

            case "declare_hostile":
            {
                if (!hasJson || !TryReadUlong(root, "handle_id", out ulong handleId))
                    return "declare_hostile:missing_handle_id";
                if (player.Parent is OrbitalEntity)
                    return "declare_hostile:docked";
                adapter.Observe();
                if (!adapter.TryResolveContact(handleId, out var contact))
                    return "declare_hostile:invalid_handle";
                _view.SetIff(player, contact, true);
                sharedWorldMutated = true;
                return "declare_hostile:pending_tick";
            }

            case "dock":
            {
                if (player.Parent is OrbitalEntity)
                    return "dock:already_docked";
                if (!hasJson || !TryReadUlong(root, "handle_id", out ulong handleId))
                    return "dock:missing_handle_id";
                adapter.Observe();
                if (!adapter.TryResolveStation(handleId, out var station))
                    return "dock:invalid_handle";

                float dockingDist = _itemManager.GameplaySettings?.DockingDistance ?? 60f;
                float dist = length(station.Position.xz - player.Position.xz);
                if (dist > dockingDist)
                    return "dock:out_of_range";

                var bay = station.TryDock(player);
                if (bay == null)
                    return "dock:no_bay";

                adapter.ClearScanTarget();
                _view.ObserveDockedStation(player);
                sharedWorldMutated = true;
                return "dock:ok";
            }

            case "undock":
            {
                if (!(player.Parent is OrbitalEntity station))
                    return "undock:not_docked";
                if (!HasOperableControlModule(player))
                    return "undock:missing_control_module";
                bool ok = station.TryUndock(player, piloted: false);
                if (ok)
                {
                    seat.DockedFeedback = null;
                    sharedWorldMutated = true;
                }
                return ok ? "undock:ok" : "undock:failed";
            }

            case "buy_item":
            {
                if (!(player.Parent is OrbitalEntity station))
                    return "buy_item:not_docked";
                if (!hasJson || !TryReadString(root, "item_id", out string itemId))
                    return "buy_item:missing_item_id";
                int qty = 1;
                if (TryReadInt(root, "quantity", out int parsedQty))
                    qty = parsedQty;
                if (qty < 1)
                    return "buy_item:invalid_quantity";

                if (!TryResolveOfferedStationItem(seat, station, itemId, out var sourceBay, out var stock))
                    return "buy_item:unknown_item";

                bool Deliver(int moveQty)
                {
                    foreach (var playerBay in player.CargoBays)
                    {
                        if (sourceBay.TryTransferItem(playerBay, stock, moveQty))
                            return true;
                    }
                    return false;
                }

                int credits = seat.Credits;
                BuyResult buyResult = stock is ICommodityStack
                    ? StationServices.TryBuyLots(_itemManager, stock, qty, ref credits, count => Deliver(count))
                    : (qty != 1
                        ? BuyResult.NoRoom
                        : StationServices.TryBuy(_itemManager, stock, 1, ref credits, () => Deliver(1)));
                seat.Credits = credits;

                if (buyResult == BuyResult.Bought)
                    sharedWorldMutated = true;

                return buyResult switch
                {
                    BuyResult.Bought => "buy_item:ok",
                    BuyResult.ShortOfCredits => "buy_item:short_of_credits",
                    BuyResult.NoRoom => "buy_item:no_room",
                    _ => "buy_item:failed"
                };
            }

            case "sell_item":
            {
                if (!(player.Parent is OrbitalEntity station))
                    return "sell_item:not_docked";
                if (!hasJson || !TryReadString(root, "item_id", out string itemId))
                    return "sell_item:missing_item_id";
                if (!TryResolvePlayerCargoItem(seat, itemId, out var playerBay, out var item))
                    return "sell_item:unknown_item";

                int credits = seat.Credits;
                if (item is ICommodityStack stack)
                {
                    var sale = StationServices.TrySellPart(playerBay, station, stack, ref credits);
                    seat.Credits = credits;
                    if (sale.Sold > 0) sharedWorldMutated = true;
                    return sale.Sold > 0
                        ? $"sell_item:ok:sold={sale.Sold}:refusal={sale.Refusal}"
                        : $"sell_item:refused:{sale.Refusal}";
                }

                bool sold = StationServices.TrySell(playerBay, station, item, ref credits);
                seat.Credits = credits;
                if (sold) sharedWorldMutated = true;
                return sold ? "sell_item:ok" : "sell_item:no_room";
            }

            case "strip_part":
            {
                if (!(player.Parent is OrbitalEntity station))
                    return "strip_part:not_docked";
                if (!hasJson || !TryReadString(root, "target_item_id", out string targetId) ||
                    !TryReadString(root, "role", out string role))
                    return "strip_part:missing_args";
                if (!TryResolvePlayerOwnedItem(seat, targetId, out var targetItem))
                    return "strip_part:unknown_target";

                var res = WorkshopCommands.StripPartToCargo(station, player, targetItem, role);
                return res.Succeeded ? "strip_part:ok" : $"strip_part:refused:{res.Refusal}";
            }

            case "retrofit_from_donor":
            {
                if (!(player.Parent is OrbitalEntity station))
                    return "retrofit_from_donor:not_docked";
                if (!hasJson || !TryReadString(root, "target_item_id", out string targetId) ||
                    !TryReadString(root, "role", out string role) ||
                    !TryReadString(root, "donor_item_id", out string donorId))
                    return "retrofit_from_donor:missing_args";
                if (!TryResolvePlayerOwnedItem(seat, targetId, out var targetItem))
                    return "retrofit_from_donor:unknown_target";
                if (!TryResolvePlayerOwnedItem(seat, donorId, out var donorItem))
                    return "retrofit_from_donor:unknown_donor";

                var res = WorkshopCommands.RetrofitFromDonor(station, player, targetItem, role, donorItem);
                return res.Succeeded ? "retrofit_from_donor:ok" : $"retrofit_from_donor:refused:{res.Refusal}";
            }

            case "retrofit_from_part":
            {
                if (!(player.Parent is OrbitalEntity station))
                    return "retrofit_from_part:not_docked";
                if (!hasJson || !TryReadString(root, "target_item_id", out string targetId) ||
                    !TryReadString(root, "role", out string role) ||
                    !TryReadString(root, "part_item_id", out string partId))
                    return "retrofit_from_part:missing_args";
                if (!TryResolvePlayerOwnedItem(seat, targetId, out var targetItem))
                    return "retrofit_from_part:unknown_target";
                if (!TryResolvePlayerOwnedItem(seat, partId, out var partItem))
                    return "retrofit_from_part:unknown_part";

                var res = WorkshopCommands.RetrofitFromPart(station, player, targetItem, role, partItem);
                return res.Succeeded ? "retrofit_from_part:ok" : $"retrofit_from_part:refused:{res.Refusal}";
            }

            case "retrofit_all_matching_roles":
            {
                if (!(player.Parent is OrbitalEntity station))
                    return "retrofit_all_matching_roles:not_docked";
                if (!hasJson || !TryReadString(root, "target_item_id", out string targetId) ||
                    !TryReadString(root, "donor_item_id", out string donorId))
                    return "retrofit_all_matching_roles:missing_args";
                if (!TryResolvePlayerOwnedItem(seat, targetId, out var targetItem))
                    return "retrofit_all_matching_roles:unknown_target";
                if (!TryResolvePlayerOwnedItem(seat, donorId, out var donorItem))
                    return "retrofit_all_matching_roles:unknown_donor";

                var res = WorkshopCommands.RetrofitAllMatchingRoles(station, player, targetItem, donorItem);
                return res.Succeeded ? "retrofit_all_matching_roles:ok" : $"retrofit_all_matching_roles:refused:{res.Refusal}";
            }

            case "reassemble":
            {
                if (!(player.Parent is OrbitalEntity station))
                    return "reassemble:not_docked";
                if (!hasJson || !TryReadString(root, "target_item_id", out string targetId))
                    return "reassemble:missing_args";
                if (!TryResolvePlayerOwnedItem(seat, targetId, out var targetItem))
                    return "reassemble:unknown_target";

                var res = WorkshopCommands.Reassemble(station, player, targetItem);
                return res.Succeeded ? "reassemble:ok" : $"reassemble:refused:{res.Refusal}";
            }

            case "equip":
            {
                if (!(player.Parent is OrbitalEntity))
                    return "equip:not_docked";
                if (!hasJson || !TryReadString(root, "item_id", out string itemId))
                    return "equip:missing_item_id";
                if (!TryResolvePlayerCargoItem(seat, itemId, out var bay, out var item) || !(item is EquippableItem eqItem))
                    return "equip:unknown_item";

                var removed = bay.Remove(eqItem, 1);
                if (!ReferenceEquals(removed, eqItem))
                    return "equip:remove_failed";

                bool equipped;
                if (TryReadPosition(root, out var pos))
                {
                    int partIndex = TryReadInt(root, "part_index", out var pi) ? pi : 0;
                    int rotInt = TryReadInt(root, "rotation", out var ri) ? ri : 0;
                    eqItem.Rotation = (ItemRotation)((rotInt % 4 + 4) % 4);
                    equipped = player.TryEquip(eqItem, partIndex, pos);
                }
                else
                {
                    equipped = TryAutoEquipDocked(player, eqItem);
                }

                if (!equipped)
                {
                    bay.TryStore(eqItem);
                    return "equip:no_fit";
                }
                return "equip:ok";
            }

            case "unequip":
            {
                if (!(player.Parent is OrbitalEntity))
                    return "unequip:not_docked";
                if (!hasJson || !TryReadString(root, "item_id", out string itemId))
                    return "unequip:missing_item_id";
                if (!TryResolvePlayerEquippedItem(seat, itemId, out var equippedItem))
                    return "unequip:unknown_item";

                var targetBay = player.CargoBays.FirstOrDefault(b => b.TryFindSpace(equippedItem.EquippableItem));
                if (targetBay == null)
                    return "unequip:no_cargo_room";

                var prevPart = equippedItem.PartIndex;
                var prevPos = equippedItem.Position;
                var prevRot = equippedItem.EquippableItem.Rotation;
                var removed = player.TryUnequip(equippedItem);
                if (removed == null)
                    return "unequip:refused";

                if (!targetBay.TryStore(removed))
                {
                    removed.Rotation = prevRot;
                    player.TryEquip(removed, prevPart, prevPos);
                    return "unequip:store_failed";
                }
                return "unequip:ok";
            }

            case "narrative_query":
                return HandleNarrativeQuery(seat, hasJson, root);

            case "narrative_act":
            {
                string res = HandleNarrativeAct(seat, hasJson, root);
                if (res.StartsWith("narrative_act:ok:", StringComparison.Ordinal))
                    sharedWorldMutated = true;
                return res;
            }

            case "narrative_hail":
                return HandleNarrativeHail(seat, hasJson, root);

            case "narrative_deliver_hails":
            {
                string res = HandleNarrativeDeliverHails(seat);
                if (res.StartsWith("narrative_deliver_hails:ok:", StringComparison.Ordinal))
                    sharedWorldMutated = true;
                return res;
            }

            default:
                return "error:unknown_op";
        }
    }

    private string HandleNarrativeQuery(SandboxSeat seat, bool hasJson, JsonElement root)
    {
        if (seat.Narrative == null)
            return "narrative_query:unavailable";

        if (hasJson && root.TryGetProperty("surface", out var surfaceEl) && surfaceEl.ValueKind != JsonValueKind.Null)
        {
            if (surfaceEl.ValueKind != JsonValueKind.String ||
                !TryParseDeliverySurface(surfaceEl.GetString(), out DeliverySurface parsedSurface))
            {
                return "narrative_query:invalid_surface";
            }

            seat.LastNarrativeSurface = parsedSurface;
        }

        seat.Narrative.QueryBeats(seat.LastNarrativeSurface);
        return "narrative_query:ok";
    }

    private string HandleNarrativeAct(SandboxSeat seat, bool hasJson, JsonElement root)
    {
        if (seat.Narrative == null)
            return "narrative_act:unavailable";
        if (!hasJson || !TryReadString(root, "thread_id", out string threadIdRaw) || string.IsNullOrWhiteSpace(threadIdRaw))
            return "narrative_act:missing_thread_id";
        if (!TryReadString(root, "action_id", out string actionId) || string.IsNullOrWhiteSpace(actionId))
            return "narrative_act:missing_action_id";
        if (!TryReadUlong(root, "expected_revision", out ulong expectedRevision))
            return "narrative_act:missing_expected_revision";

        DeliverySurface surface = seat.LastNarrativeSurface;
        if (root.TryGetProperty("surface", out var surfaceEl) && surfaceEl.ValueKind != JsonValueKind.Null)
        {
            if (surfaceEl.ValueKind != JsonValueKind.String ||
                !TryParseDeliverySurface(surfaceEl.GetString(), out surface))
            {
                return "narrative_act:invalid_surface";
            }
        }

        bool hasOrderPayloadProp = root.TryGetProperty("order_payload_base64", out var payloadEl) && payloadEl.ValueKind != JsonValueKind.Null;
        byte[] orderPayload = null;
        if (hasOrderPayloadProp)
        {
            if (payloadEl.ValueKind != JsonValueKind.String)
                return "narrative_act:invalid_order_payload";
            string b64 = payloadEl.GetString();
            if (string.IsNullOrWhiteSpace(b64))
                return "narrative_act:invalid_order_payload";
            try
            {
                orderPayload = Convert.FromBase64String(b64);
            }
            catch (FormatException)
            {
                return "narrative_act:invalid_order_payload";
            }

            if (orderPayload.Length == 0)
                return "narrative_act:invalid_order_payload";
        }

        string targetThreadId = threadIdRaw.Trim();
        string targetActionId = actionId.Trim();
        IReadOnlyList<WovenBeat> beats = seat.Narrative.QueryBeats(surface);
        WovenBeat matchedBeat = null;
        ProposedWeaverAction matched = null;
        int matchCount = 0;

        for (int i = 0; i < beats.Count; i++)
        {
            WovenBeat beat = beats[i];
            if (!string.Equals(beat.CausalReceipt.ThreadId.ToString(), targetThreadId, StringComparison.Ordinal))
                continue;

            for (int j = 0; j < beat.ProposedActions.Count; j++)
            {
                ProposedWeaverAction candidate = beat.ProposedActions[j];
                if (string.Equals(candidate.ActionId, targetActionId, StringComparison.Ordinal))
                {
                    matchedBeat = beat;
                    matched = candidate;
                    matchCount++;
                }
            }
        }

        if (matchCount == 0)
            return "narrative_act:not_found";
        if (matchCount > 1)
            return "narrative_act:ambiguous";

        if (matched.RequiresOrderPayload)
        {
            if (orderPayload == null || orderPayload.Length == 0)
                return "narrative_act:invalid_order_payload";
        }
        else
        {
            if (hasOrderPayloadProp)
                return "narrative_act:invalid_order_payload";
        }

        byte[] effectivePayload = matched.RequiresOrderPayload ? orderPayload : null;
        try
        {
            SubmitReceipt receipt = seat.Narrative.ExecuteAction(matched, expectedRevision, effectivePayload);
            if (_narrativeHost != null)
            {
                _narrativeHost.MarkBeatDelivered(matchedBeat);
                _narrativeHost.FlushPendingNarrativeOutcomes();
            }
            return $"narrative_act:ok:rev={receipt.ResultingRevision}";
        }
        catch (AetherlightException ex) when (ex.Status == AlStatus.RevisionMismatch)
        {
            return "narrative_act:revision_mismatch";
        }
        catch (AetherlightException ex)
        {
            return $"narrative_act:rejected:{Ascii(ex.Code)}";
        }
    }

    private string HandleNarrativeHail(SandboxSeat seat, bool hasJson, JsonElement root)
    {
        if (seat.Narrative == null)
            return "narrative_hail:unavailable";
        if (seat.Player.Parent is OrbitalEntity)
            return "narrative_hail:docked";
        if (!hasJson || !root.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
            return "narrative_hail:missing_text";

        string trimmed = (textEl.GetString() ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return "narrative_hail:blank_text";

        seat.Player.Command.Hail(trimmed);
        return "narrative_hail:pending_tick";
    }

    private string HandleNarrativeDeliverHails(SandboxSeat seat)
    {
        if (seat.Narrative == null || _narrativeHost == null)
            return "narrative_deliver_hails:unavailable";
        if (_zone == null)
            return "narrative_deliver_hails:no_zone";

        int deliveredCount = 0;
        foreach (var entity in _zone.Entities)
        {
            if (!(entity is Ship ship) || ReferenceEquals(ship, seat.Player))
                continue;
            if (!_narrativeHost.TryGetBoundSubject(ship, out SubjectId npcSubject))
                continue;

            IReadOnlyList<WovenBeat> delivered = _narrativeHost.DeliverInterceptHails(ship, npcSubject);
            deliveredCount += delivered.Count;
        }

        return $"narrative_deliver_hails:ok:count={deliveredCount}";
    }

    private static bool HasOperableControlModule(Ship player)
    {
        if (player == null || player.Cockpit == null)
            return false;

        for (int i = 0; i < player.Equipment.Count; i++)
        {
            var equipped = player.Equipment[i];
            if (equipped == null || equipped.EquippableItem == null || equipped.EquippableItem.IsDestroyed)
                continue;
            if (equipped.Data is EquippableItemData data && data.HardpointType == HardpointType.ControlModule)
                return true;
            if (equipped.Behaviors != null && equipped.Behaviors.Any(b => b is Cockpit))
                return true;
        }

        return false;
    }

    private static bool TryParseDeliverySurface(string value, out DeliverySurface surface)
    {
        switch (value)
        {
            case "contract_board":
                surface = DeliverySurface.ContractBoard;
                return true;
            case "dock_dialogue":
                surface = DeliverySurface.DockDialogue;
                return true;
            case "zone_radio":
                surface = DeliverySurface.ZoneRadio;
                return true;
            case "intercept_hail":
                surface = DeliverySurface.InterceptHail;
                return true;
            default:
                surface = DeliverySurface.ContractBoard;
                return false;
        }
    }

    private static string SurfaceToWireName(DeliverySurface surface)
    {
        switch (surface)
        {
            case DeliverySurface.ContractBoard: return "contract_board";
            case DeliverySurface.DockDialogue: return "dock_dialogue";
            case DeliverySurface.ZoneRadio: return "zone_radio";
            case DeliverySurface.InterceptHail: return "intercept_hail";
            default: return "contract_board";
        }
    }

    private bool TryAutoEquipDocked(Ship player, EquippableItem eqItem)
    {
        var data = _itemManager.GetData(eqItem);
        if (data == null) return false;
        if (data.HardpointType == HardpointType.Tool)
            return player.TryEquip(eqItem);

        var hullData = _itemManager.GetData(player.Hull) as HullData;
        if (hullData?.Hardpoints != null)
        {
            foreach (var hp in hullData.Hardpoints)
            {
                if (hp.Type != data.HardpointType || !hp.Takes(data)) continue;
                eqItem.Rotation = hp.Rotation;
                var turned = hp.Rotation == ItemRotation.Clockwise || hp.Rotation == ItemRotation.CounterClockwise
                    ? new int2(data.Shape.Height, data.Shape.Width)
                    : new int2(data.Shape.Width, data.Shape.Height);
                for (int x = 1 - turned.x; x < hp.Shape.Width; x++)
                    for (int y = 1 - turned.y; y < hp.Shape.Height; y++)
                    {
                        if (player.TryEquip(eqItem, 0, hp.Position + new int2(x, y)))
                            return true;
                    }
            }
        }
        return false;
    }

    private void RefreshLiveItemRegistry(SandboxSeat seat)
    {
        seat.ItemsById.Clear();
        var player = seat.Player;
        if (player == null) return;

        for (int i = 0; i < player.Equipment.Count; i++)
        {
            var eq = player.Equipment[i];
            if (eq == null || ReferenceEquals(eq, player.EquippedHull) || eq.EquippableItem == null) continue;
            seat.GetOrAssignItemId(eq.EquippableItem);
        }

        for (int b = 0; b < player.CargoBays.Count; b++)
        {
            foreach (var item in player.CargoBays[b].Cargo.Keys)
                seat.GetOrAssignItemId(item);
        }

        if (player.Parent is OrbitalEntity dockedStation)
        {
            foreach (var (_, item) in StationServices.Offered(dockedStation))
                seat.GetOrAssignItemId(item);
        }
    }

    private bool TryResolveOfferedStationItem(SandboxSeat seat, OrbitalEntity station, string itemId, out EquippedCargoBay sourceBay, out ItemInstance stock)
    {
        RefreshLiveItemRegistry(seat);
        if (seat.ItemsById.TryGetValue(itemId, out var obj))
        {
            foreach (var (bay, item) in StationServices.Offered(station))
            {
                if (ReferenceEquals(item, obj))
                {
                    sourceBay = bay;
                    stock = item;
                    return true;
                }
            }
        }

        sourceBay = null;
        stock = null;
        return false;
    }

    private bool TryResolvePlayerCargoItem(SandboxSeat seat, string itemId, out EquippedCargoBay playerBay, out ItemInstance item)
    {
        RefreshLiveItemRegistry(seat);
        var player = seat.Player;
        if (player != null && seat.ItemsById.TryGetValue(itemId, out var obj))
        {
            for (int b = 0; b < player.CargoBays.Count; b++)
            {
                var bay = player.CargoBays[b];
                foreach (var candidate in bay.Cargo.Keys)
                {
                    if (ReferenceEquals(candidate, obj))
                    {
                        playerBay = bay;
                        item = candidate;
                        return true;
                    }
                }
            }
        }

        playerBay = null;
        item = null;
        return false;
    }

    private bool TryResolvePlayerEquippedItem(SandboxSeat seat, string itemId, out EquippedItem equippedItem)
    {
        RefreshLiveItemRegistry(seat);
        var player = seat.Player;
        if (player != null && seat.ItemsById.TryGetValue(itemId, out var obj))
        {
            for (int i = 0; i < player.Equipment.Count; i++)
            {
                var eq = player.Equipment[i];
                if (eq != null && !ReferenceEquals(eq, player.EquippedHull) && eq.EquippableItem != null && ReferenceEquals(eq.EquippableItem, obj))
                {
                    equippedItem = eq;
                    return true;
                }
            }
        }

        equippedItem = null;
        return false;
    }

    private bool TryResolvePlayerOwnedItem(SandboxSeat seat, string itemId, out ItemInstance item)
    {
        if (TryResolvePlayerEquippedItem(seat, itemId, out var eq))
        {
            item = eq.EquippableItem;
            return true;
        }
        if (TryResolvePlayerCargoItem(seat, itemId, out _, out item))
            return true;

        item = null;
        return false;
    }

    private string BuildLivingZoneStateJson(SandboxSeat seat)
    {
        RefreshLiveItemRegistry(seat);
        var player = seat.Player;
        var adapter = seat.Adapter;

        var equippedList = new List<object>();
        if (player != null)
        {
            for (int i = 0; i < player.Equipment.Count; i++)
            {
                var eq = player.Equipment[i];
                if (eq == null || ReferenceEquals(eq, player.EquippedHull) || eq.EquippableItem == null) continue;
                var eqItem = eq.EquippableItem;
                var data = _itemManager.GetData(eqItem);
                var lotTag = _view.OwnLotTag(player, eqItem);
                var qBand = QualityBand.From(_itemManager, eqItem.Lot > 0 ? _itemManager.GetLot(eqItem).EffectiveQuality() : 0f);
                var roleBands = ReadOwnRoleBands(eqItem);
                var weaponStats = ReadWeaponStats(player, eq, eqItem, data);

                equippedList.Add(new
                {
                    item_id = seat.GetOrAssignItemId(eqItem),
                    name = Ascii(data?.Name ?? ""),
                    design_key = Ascii(eqItem.Data.Key.Value ?? ""),
                    hardpoint_type = data != null ? data.HardpointType.ToString() : "",
                    active = eq.Active.Value,
                    lot_tag = Ascii(lotTag),
                    quality_band = Ascii(qBand.Name),
                    role_bands = roleBands,
                    stats = weaponStats
                });
            }
        }

        var cargoList = new List<object>();
        if (player != null)
        {
            for (int b = 0; b < player.CargoBays.Count; b++)
            {
                foreach (var item in player.CargoBays[b].Cargo.Keys)
                {
                    var data = _itemManager.GetData(item);
                    var crafted = item as CraftedItemInstance;
                    var lotTag = crafted != null ? _view.OwnLotTag(player, crafted) : "";
                    var qBand = crafted != null && crafted.Lot > 0
                        ? QualityBand.From(_itemManager, _itemManager.GetLot(crafted).EffectiveQuality())
                        : default;
                    var roleBands = crafted != null ? ReadOwnRoleBands(crafted) : Array.Empty<object>();
                    int qty = item is ICommodityStack stack ? stack.Quantity : 1;
                    int sellPrice = StationServices.SellPrice(_itemManager, item);

                    cargoList.Add(new
                    {
                        item_id = seat.GetOrAssignItemId(item),
                        name = Ascii(data?.Name ?? ""),
                        design_key = Ascii(item.Data.Key.Value ?? ""),
                        quantity = qty,
                        sell_price = sellPrice,
                        is_stack = item is ICommodityStack,
                        is_compound = item is CompoundCommodity,
                        lot_tag = Ascii(lotTag),
                        quality_band = Ascii(qBand.Name),
                        role_bands = roleBands
                    });
                }
            }
        }

        object dockedObj = null;
        if (player?.Parent is OrbitalEntity dockedStation)
        {
            var workshop = WorkshopCommands.FindWorkshop(dockedStation);
            var wsBand = workshop != null ? QualityBand.From(_itemManager, workshop.AssemblyQuality) : default;
            var offeredList = new List<object>();
            foreach (var (_, item) in StationServices.Offered(dockedStation))
            {
                var data = _itemManager.GetData(item);
                var crafted = item as CraftedItemInstance;
                var lotTag = crafted != null && crafted.Lot > 0 ? SupplyChainIntel.FormatLotTag(crafted.Lot) : "";
                var qBand = crafted != null && crafted.Lot > 0
                    ? QualityBand.From(_itemManager, _itemManager.GetLot(crafted).EffectiveQuality())
                    : default;
                var roleBands = crafted != null ? ReadOwnRoleBands(crafted) : Array.Empty<object>();
                int qty = item is ICommodityStack stack ? stack.Quantity : 1;
                int unitPrice = StationServices.BuyPrice(_itemManager, item, 1);

                offeredList.Add(new
                {
                    item_id = seat.GetOrAssignItemId(item),
                    name = Ascii(data?.Name ?? ""),
                    design_key = Ascii(item.Data.Key.Value ?? ""),
                    quantity = qty,
                    buy_price = unitPrice,
                    is_stack = item is ICommodityStack,
                    is_compound = item is CompoundCommodity,
                    lot_tag = Ascii(lotTag),
                    quality_band = Ascii(qBand.Name),
                    role_bands = roleBands
                });
            }

            dockedObj = new
            {
                orbit_key = Ascii(dockedStation.OrbitData.IsSet() ? dockedStation.OrbitData.Value : ""),
                kind_key = Ascii(dockedStation.Kind.IsSet() ? dockedStation.Kind.Key.Value : ""),
                has_workshop = workshop != null,
                workshop_quality_band = Ascii(wsBand.Name),
                offered = offeredList
            };
        }

        var visibleContactsList = new List<object>();
        if (player != null && !(player.Parent is OrbitalEntity) && IsSeatAlive(seat) && adapter != null)
        {
            var obs = adapter.Observe();
            for (int i = 0; i < obs.Contacts.Length; i++)
            {
                ref readonly var c = ref obs.Contacts[i];
                bool isStation = adapter.TryResolveStation(c.HandleId, out var st);
                bool hasContact = adapter.TryResolveContact(c.HandleId, out var cid);
                bool hostile = hasContact && _view.IsHostile(player, cid);
                string orbitKey = isStation && st.OrbitData.IsSet() ? st.OrbitData.Value : "";
                float distM = Vector3.Distance(obs.Self.Position, c.Position);

                visibleContactsList.Add(new
                {
                    handle_id = c.HandleId,
                    entity_kind = isStation ? "station" : "ship",
                    hostile,
                    orbit_key = Ascii(orbitKey),
                    position = new[] { c.Position.X, c.Position.Y, c.Position.Z },
                    distance_m = distM
                });
            }
        }

        var observedShipsList = new List<object>();
        var observedStationsList = new List<object>();
        if (player != null)
        {
            foreach (var shipIntel in _view.ObservedShips(player))
            {
                object haulObj = shipIntel.Haul.HasValue
                    ? new
                    {
                        from_orbit = Ascii(shipIntel.Haul.Value.From.IsSet() ? shipIntel.Haul.Value.From.Key.Value : ""),
                        to_orbit = Ascii(shipIntel.Haul.Value.To.IsSet() ? shipIntel.Haul.Value.To.Key.Value : ""),
                        goods = shipIntel.Haul.Value.Goods.Select(g => Ascii(g.Key.Value ?? "")).ToArray()
                    }
                    : null;

                observedShipsList.Add(new
                {
                    hull_key = Ascii(shipIntel.Hull.Key.Value ?? ""),
                    faction_key = Ascii(shipIntel.Faction.Key.Value ?? ""),
                    observed_at = shipIntel.ObservedAt,
                    zone = Ascii(shipIntel.Zone),
                    haul = haulObj,
                    gear = shipIntel.Gear.Select(ProjectObservedItem).ToArray(),
                    cargo = shipIntel.Cargo.Select(ProjectObservedItem).ToArray()
                });
            }

            foreach (var stIntel in _view.ObservedStations(player))
            {
                observedStationsList.Add(new
                {
                    orbit_key = Ascii(stIntel.Orbit.Key.Value ?? ""),
                    hull_key = Ascii(stIntel.Hull.Key.Value ?? ""),
                    faction_key = Ascii(stIntel.Faction.Key.Value ?? ""),
                    kind_key = Ascii(stIntel.Kind.Key.Value ?? ""),
                    observed_at = stIntel.ObservedAt,
                    last_scanned_at = stIntel.LastScannedAt,
                    zone = Ascii(stIntel.Zone),
                    has_operational_workshop = stIntel.HasOperationalWorkshop,
                    workshop_quality_band = Ascii(stIntel.WorkshopQualityBand.Name),
                    has_recipe_facility = stIntel.HasRecipeFacility,
                    offered = stIntel.Offered.Select(ProjectObservedItem).ToArray()
                });
            }
        }

        ulong activeScanHandle = 0;
        float scanProgress = 0f;
        if (adapter != null && adapter.TryGetScanStatus(out var scanHandle, out var progress))
        {
            activeScanHandle = scanHandle;
            scanProgress = progress;
        }

        var payload = new
        {
            credits = seat.Credits,
            docked_station = dockedObj,
            equipped = equippedList,
            cargo = cargoList,
            visible_contacts = visibleContactsList,
            observed_ships = observedShipsList,
            observed_stations = observedStationsList,
            active_scan_handle = activeScanHandle,
            scan_progress = scanProgress,
            last_action_result = Ascii(seat.LastActionResult),
            narrative = BuildNarrativeStateObject(seat)
        };

        return Ascii(JsonSerializer.Serialize(payload, AsciiJsonOptions));
    }

    private object BuildNarrativeStateObject(SandboxSeat seat)
    {
        if (seat.Narrative == null)
            return null;

        IReadOnlyList<WovenBeat> wovenBeats = seat.Narrative.QueryBeats(seat.LastNarrativeSurface);
        var beatList = new List<object>(wovenBeats.Count);
        for (int i = 0; i < wovenBeats.Count; i++)
        {
            WovenBeat beat = wovenBeats[i];
            var actionList = new List<object>(beat.ProposedActions.Count);
            for (int j = 0; j < beat.ProposedActions.Count; j++)
            {
                ProposedWeaverAction act = beat.ProposedActions[j];
                actionList.Add(new
                {
                    action_id = Ascii(act.ActionId),
                    label = Ascii(act.Label),
                    requires_order_payload = act.RequiresOrderPayload
                });
            }

            object contractOfferObj = null;
            if (beat.ContractOffer != null)
            {
                WovenContractOffer offer = beat.ContractOffer;
                contractOfferObj = new
                {
                    commitment_key = offer.CommitmentKey.HasValue ? Ascii(offer.CommitmentKey.Value.ToString()) : null,
                    is_owed_by_self = offer.IsOwedBySelf,
                    counterparty = offer.Counterparty.HasValue ? Ascii(offer.Counterparty.Value.ToString()) : null,
                    due_minutes = offer.Due.HasValue ? offer.Due.Value.Value : (ulong?)null,
                    past_due = offer.PastDue,
                    statement = offer.Statement.HasValue ? Ascii(offer.Statement.Value.Value) : null,
                    action_id = offer.Action != null ? Ascii(offer.Action.ActionId) : null
                };
            }

            beatList.Add(new
            {
                storylet_id = Ascii(beat.StoryletId.Value),
                surface = SurfaceToWireName(beat.Surface),
                title = Ascii(beat.Title),
                text = Ascii(beat.FormattedText),
                thread_id = Ascii(beat.CausalReceipt.ThreadId.ToString()),
                pattern_id = Ascii(beat.CausalReceipt.PatternId.Value),
                actions = actionList,
                contract_offer = contractOfferObj
            });
        }

        return new
        {
            head_revision = seat.Narrative.HeadRevision,
            last_surface = SurfaceToWireName(seat.LastNarrativeSurface),
            beats = beatList
        };
    }

    private object ProjectObservedItem(ObservedItemIntel entry)
    {
        var designName = entry.Design.IsSet()
            ? _itemManager.ItemData.Get<ItemData>(entry.Design.Key)?.Name ?? ""
            : "";
        return new
        {
            design_key = Ascii(entry.Design.Key.Value ?? ""),
            design_name = Ascii(designName),
            lot_tag = Ascii(entry.LotTag),
            band = Ascii(entry.Band.Name),
            quantity = entry.Quantity,
            role_bands = entry.RoleBands.Select(rb => new
            {
                role = Ascii(rb.Role),
                band = Ascii(rb.Band.Name)
            }).ToArray()
        };
    }

    private object[] ReadOwnRoleBands(CraftedItemInstance crafted)
    {
        if (crafted == null || crafted.Lot <= 0) return Array.Empty<object>();
        var lot = _itemManager.GetLot(crafted);
        if (lot.Roles == null || lot.Roles.Count == 0) return Array.Empty<object>();
        var list = new List<object>(lot.Roles.Count);
        for (int i = 0; i < lot.Roles.Count; i++)
        {
            var rf = lot.Roles[i];
            if (rf == null || string.IsNullOrEmpty(rf.Role)) continue;
            var band = QualityBand.From(_itemManager, rf.Quality);
            list.Add(new
            {
                role = Ascii(rf.Role),
                band = Ascii(band.Name)
            });
        }
        return list.ToArray();
    }

    private object ReadWeaponStats(Ship player, EquippedItem eq, EquippableItem eqItem, ItemData data)
    {
        if (!(data is WeaponItemData)) return null;
        var weapon = eq.GetBehavior<Weapon>();
        if (weapon != null && player.Active)
        {
            weapon.Rate();
            float cd = weapon is InstantWeapon iw ? iw.Cooldown : 0f;
            return new
            {
                damage = weapon.Damage,
                range = weapon.Range,
                effective_range = weapon.EffectiveRange,
                velocity = weapon.Velocity,
                cooldown = cd,
                energy = weapon.Energy,
                heat = weapon.Heat,
                visibility = weapon.Visibility,
                spread = weapon.Spread
            };
        }

        if (data is WeaponItemData wData)
        {
            var wBehavior = wData.Behaviors?.OfType<WeaponData>().FirstOrDefault();
            if (wBehavior != null)
            {
                float cd = wBehavior is InstantWeaponData iwd ? _itemManager.Evaluate(iwd.Cooldown, eqItem) : 0f;
                return new
                {
                    damage = _itemManager.Evaluate(wBehavior.Damage, eqItem),
                    range = _itemManager.Evaluate(wBehavior.Range, eqItem),
                    effective_range = _itemManager.Evaluate(wBehavior.EffectiveRange, eqItem),
                    velocity = _itemManager.Evaluate(wBehavior.Velocity, eqItem),
                    cooldown = cd,
                    energy = _itemManager.Evaluate(wBehavior.Energy, eqItem),
                    heat = _itemManager.Evaluate(wBehavior.Heat, eqItem),
                    visibility = _itemManager.Evaluate(wBehavior.Visibility, eqItem),
                    spread = _itemManager.Evaluate(wBehavior.Spread, eqItem)
                };
            }
        }
        return null;
    }

    private void SubscribeHostEvents()
    {
        _rxSubs?.Dispose();
        var subs = new CompositeDisposable();
        var zone = _zone;

        if (zone != null)
        {
            for (int s = 0; s < _seats.Count; s++)
            {
                var seat = _seats[s];
                var ship = seat.Player;
                if (ship == null)
                    continue;

                subs.Add(zone.Contacted.Subscribe(ev =>
                {
                    Entity other;
                    if (ReferenceEquals(ev.A, ship)) other = ev.B;
                    else if (ReferenceEquals(ev.B, ship)) other = ev.A;
                    else return;

                    ulong otherHandle = 0UL;
                    var liveAdapter = GetLiveAdapter(seat);
                    if (liveAdapter != null && other != null)
                    {
                        if (liveAdapter.TryGetContactHandle(PilotView.Handle(other), out ulong ch))
                            otherHandle = ch;
                        else if (liveAdapter.TryGetHandle(other, out ulong oh))
                            otherHandle = oh;
                    }

                    seat.AddCollision(new HamrCollisionEvent
                    {
                        OtherHandle = otherHandle,
                        Kind = "ship_contact",
                        ApproachSpeed = float.IsFinite(ev.ClosingSpeed) ? ev.ClosingSpeed : 0f,
                        Impulse = 0f,
                        Point = new[]
                        {
                            float.IsFinite(ev.Point.x) ? ev.Point.x : 0f,
                            float.IsFinite(ship.LayerHeight) ? ship.LayerHeight : 0f,
                            float.IsFinite(ev.Point.y) ? ev.Point.y : 0f
                        },
                        SimTimeS = zone.ExactTime
                    });
                }));

                subs.Add(zone.ShotResolved.Subscribe(outcome =>
                {
                    if (outcome == null) return;
                    bool isSource = ReferenceEquals(outcome.Source, ship);
                    bool isTarget = ReferenceEquals(outcome.Target, ship);
                    if (!isSource && !isTarget) return;
                    string role = isSource ? (isTarget ? "self" : "source") : "target";
                    seat.AddEvent(string.Format(CultureInfo.InvariantCulture, "shot_resolved:{0}:{1}", role, outcome.Result));
                }));

                subs.Add(zone.CargoGained.Subscribe(gain =>
                {
                    if (gain.Kind == GainKind.Collected && ReferenceEquals(gain.Taker, ship))
                        seat.AddEvent(string.Format(CultureInfo.InvariantCulture, "cargo_collected:stored={0}", gain.Stored));
                }));

                subs.Add(ship.HullDamage.Subscribe(dmg =>
                    seat.AddEvent(string.Format(CultureInfo.InvariantCulture, "hull_damage:{0:F2}", dmg))));

                subs.Add(ship.HeatstrokeRisk.Subscribe(_ => seat.AddEvent("heatstroke_risk")));
                subs.Add(ship.HypothermiaRisk.Subscribe(_ => seat.AddEvent("hypothermia_risk")));
                subs.Add(ship.Death.Subscribe(cause =>
                {
                    if (!seat.ActorDestroyedEmitted)
                    {
                        seat.ActorDestroyedEmitted = true;
                        seat.StateDirty = true;
                        seat.AddEvent("actor_destroyed:cause=" + cause);
                    }
                }));
            }
        }

        _rxSubs = subs;
    }

    private void AdvanceSimulationTickCore(double simDt)
    {
        ThrowIfDisposed();

        bool anyStaged = false;
        for (int i = 0; i < _seats.Count; i++)
        {
            if (_seats[i].StagedThisTick)
                anyStaged = true;
        }

        if (!anyStaged)
            return;

        _windowRanTicks = true;
        double stepDt = double.IsFinite(simDt) && simDt > 0.0 ? simDt : _fixedDt;
        _zone.Update((float)stepDt);
        _tickCount++;

        uint currentTick = (uint)Math.Max(0L, _tickCount);
        float currentSimTime = (float)(_zone?.ExactTime ?? 0.0);

        for (int i = 0; i < _seats.Count; i++)
        {
            var seat = _seats[i];
            bool wasStaged = seat.StagedThisTick;
            seat.StagedThisTick = false;

            var afterAdapter = GetLiveAdapter(seat);
            if (afterAdapter != null)
            {
                seat.FrozenTick = currentTick;
                seat.FrozenSimTime = currentSimTime;
                afterAdapter.Observe();
                FlushScanCompletions(seat);
            }
            else
            {
                if (wasStaged)
                {
                    seat.FrozenTick = currentTick;
                    seat.FrozenSimTime = currentSimTime;
                }
                if (wasStaged || !seat.TerminalFeedback.HasValue || seat.TerminalFeedback.Value.FailureReason != EinheriFailureReason.InvalidTarget)
                {
                    seat.TerminalFeedback = EinheriExecutionFeedback.Blocked(
                        wasStaged ? seat.LastStagedIntentKind : TacticalIntentKind.Hold,
                        wasStaged ? seat.LastStagedTargetHandle : 0UL,
                        failureReason: EinheriFailureReason.InvalidTarget,
                        isTerminal: true);
                }
            }
        }
    }

    private void OnSeatStatusChangedCore(string seatId, HamrSeatStatus status)
    {
        if (string.IsNullOrEmpty(seatId))
            return;
        for (int i = 0; i < _seats.Count; i++)
        {
            if (string.Equals(_seats[i].SeatId, seatId, StringComparison.OrdinalIgnoreCase))
            {
                _seats[i].AddEvent("seat_status:" + status);
                return;
            }
        }
    }

    private static string Ascii(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x20 || c > 0x7E)
            {
                var sb = new StringBuilder(text.Length);
                for (int j = 0; j < text.Length; j++)
                {
                    char ch = text[j];
                    sb.Append(ch >= 0x20 && ch <= 0x7E ? ch : '?');
                }
                return sb.ToString();
            }
        }
        return text;
    }

    private static bool TryReadString(JsonElement obj, string prop, out string value)
    {
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString();
            return !string.IsNullOrEmpty(value);
        }
        value = null;
        return false;
    }

    private static bool TryReadInt(JsonElement obj, string prop, out int value)
    {
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryReadUlong(JsonElement obj, string prop, out ulong value)
    {
        if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetUInt64(out value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryReadPosition(JsonElement obj, out int2 pos)
    {
        if (obj.TryGetProperty("position", out var el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() == 2)
        {
            var xEl = el[0];
            var yEl = el[1];
            if (xEl.ValueKind == JsonValueKind.Number && yEl.ValueKind == JsonValueKind.Number &&
                xEl.TryGetInt32(out int x) && yEl.TryGetInt32(out int y))
            {
                pos = new int2(x, y);
                return true;
            }
        }
        pos = default;
        return false;
    }

    private sealed class SandboxSeat : IHamrSeat
    {
        private readonly AetheriaLivingZoneHamrHost _host;
        private readonly List<HamrCollisionEvent> _pendingCollisions = new List<HamrCollisionEvent>();
        private readonly List<string> _pendingEvents = new List<string>();
        private readonly Dictionary<object, string> _itemIds = new Dictionary<object, string>(ReferenceIdentityComparer.Instance);
        private int _nextItemId = 1;

        public string SeatId { get; }
        public int PlayerIndex { get; }
        public SeatActorProxy ActorProxy { get; }
        public List<string> PendingScanEvents { get; } = new List<string>();
        public List<ulong> ScanHandleScratch { get; } = new List<ulong>();
        public Dictionary<string, object> ItemsById { get; } = new Dictionary<string, object>(StringComparer.Ordinal);

        public Ship Player;
        public AetheriaEinheriAdapter Adapter;
        public AetheriaNarrativeBinding Narrative;
        public DeliverySurface LastNarrativeSurface = DeliverySurface.ContractBoard;
        public int Credits;
        public uint CachedActorId;
        public uint CachedTeamId;
        public EinheriCapabilities CachedCapabilities;
        public EinheriSelfState LastKnownSelf;
        public uint FrozenTick;
        public float FrozenSimTime;
        public EinheriExecutionFeedback? TerminalFeedback;
        public EinheriExecutionFeedback? DockedFeedback;
        public bool ActorDestroyedEmitted;
        public bool StateDirty = true;
        public string LastActionResult = "ready";
        public bool StagedThisTick;
        public TacticalIntentKind LastStagedIntentKind;
        public ulong LastStagedTargetHandle;

        public IEinheri Actor => ActorProxy;
        public IHamrRichTelemetryHost RichTelemetry => null;

        public SandboxSeat(AetheriaLivingZoneHamrHost host, string seatId, int playerIndex)
        {
            _host = host;
            SeatId = seatId;
            PlayerIndex = playerIndex;
            CachedActorId = (uint)(playerIndex + 1);
            CachedTeamId = 1u;
            ActorProxy = new SeatActorProxy(host, this);
        }

        public void DisposeAdapterAndResetState()
        {
            Narrative = null;
            LastNarrativeSurface = DeliverySurface.ContractBoard;
            Adapter?.Dispose();
            Adapter = null;
            Player = null;
            _itemIds.Clear();
            ItemsById.Clear();
            _nextItemId = 1;
            _pendingCollisions.Clear();
            _pendingEvents.Clear();
            PendingScanEvents.Clear();
            ScanHandleScratch.Clear();
            TerminalFeedback = null;
            DockedFeedback = null;
            ActorDestroyedEmitted = false;
            StagedThisTick = false;
            StateDirty = true;
            LastActionResult = "ready";
        }

        public string GetOrAssignItemId(object obj)
        {
            if (obj == null) return "";
            if (!_itemIds.TryGetValue(obj, out var id))
            {
                id = "item:" + (_nextItemId++);
                _itemIds[obj] = id;
            }
            ItemsById[id] = obj;
            return id;
        }

        public void ApplyDevOp(HamrDevOp op) => _host.ApplyDevOp(this, op);

        public void SetCamera(float? yawDeg, float? pitchDeg, string mode)
        {
        }

        public string CaptureFramePng(string outPath) => null;

        public void DrainCollisions(List<HamrCollisionEvent> destination)
        {
            if (destination == null || _pendingCollisions.Count == 0) return;
            destination.AddRange(_pendingCollisions);
            _pendingCollisions.Clear();
        }

        public void DrainEvents(List<string> destination)
        {
            if (destination == null) return;
            if (PendingScanEvents.Count > 0)
            {
                destination.AddRange(PendingScanEvents);
                PendingScanEvents.Clear();
            }
            if (_pendingEvents.Count > 0)
            {
                destination.AddRange(_pendingEvents);
                _pendingEvents.Clear();
            }
            if (StateDirty && _host._isPaused)
            {
                StateDirty = false;
                destination.Add("living_zone_state:" + _host.BuildLivingZoneStateJson(this));
            }
        }

        public void AddCollision(HamrCollisionEvent ev)
        {
            if (_pendingCollisions.Count < MaxBufferedCollisions)
                _pendingCollisions.Add(ev);
        }

        public void AddEvent(string message)
        {
            if (!string.IsNullOrEmpty(message) && _pendingEvents.Count < MaxBufferedEvents)
                _pendingEvents.Add(Ascii(message));
        }
    }

    private sealed class SeatActorProxy : IEinheri
    {
        private readonly AetheriaLivingZoneHamrHost _host;
        private readonly SandboxSeat _seat;

        public SeatActorProxy(AetheriaLivingZoneHamrHost host, SandboxSeat seat)
        {
            _host = host;
            _seat = seat;
        }

        public EinheriCapabilities Capabilities =>
            _host.GetLiveAdapter(_seat)?.Capabilities ?? _seat.CachedCapabilities;

        public IEinheriMotionModel MotionModel => _host.GetLiveAdapter(_seat)?.MotionModel;

        public EinheriObservation Observe()
        {
            _host.ThrowIfDisposed();
            var liveAdapter = _host.GetLiveAdapter(_seat);
            if (liveAdapter != null)
            {
                var liveObs = liveAdapter.Observe();
                _host.FlushScanCompletions(_seat);
                _seat.LastKnownSelf = liveObs.Self;
                _seat.FrozenTick = liveObs.Tick.Tick;
                _seat.FrozenSimTime = liveObs.Tick.ElapsedTimeSec;
                if (_seat.DockedFeedback.HasValue)
                {
                    if (_seat.Player.Parent is OrbitalEntity)
                    {
                        return new EinheriObservation(
                            liveObs.Tick,
                            liveObs.Self,
                            liveObs.Contacts,
                            liveObs.Zone,
                            _seat.DockedFeedback.Value,
                            liveObs.Motion,
                            liveObs.Ontology);
                    }
                    _seat.DockedFeedback = null;
                }
                return liveObs;
            }

            var deadTick = new EinheriTickContext(
                _seat.FrozenTick,
                (float)_host._fixedDt,
                _seat.FrozenSimTime,
                _seat.CachedActorId,
                _seat.CachedTeamId,
                _host._cachedMatchSeed);
            var prev = _seat.LastKnownSelf;
            var deadSelf = new EinheriSelfState(
                position: prev.Position,
                velocity: Vector3.Zero,
                forward: prev.Forward,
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
                capabilities: _seat.CachedCapabilities,
                actorTags: prev.ActorTags);

            // Dead ship always reports InvalidTarget (never stale PreconditionNotMet).
            var deadFb = _seat.TerminalFeedback.HasValue &&
                         _seat.TerminalFeedback.Value.FailureReason == EinheriFailureReason.InvalidTarget
                ? _seat.TerminalFeedback.Value
                : EinheriExecutionFeedback.Blocked(
                    TacticalIntentKind.Hold,
                    0UL,
                    failureReason: EinheriFailureReason.InvalidTarget,
                    isTerminal: true);
            return new EinheriObservation(
                deadTick,
                deadSelf,
                ReadOnlySpan<EinheriContact>.Empty,
                EinheriZonePressure.None,
                deadFb,
                motion: null,
                ontology: AetheriaSmartObjects.Ontology);
        }

        public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent)
        {
            _host.ThrowIfDisposed();
            var liveAdapter = _host.GetLiveAdapter(_seat);
            if (liveAdapter == null)
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
            if (_seat.Player.Parent is OrbitalEntity && intent.Kind != TacticalIntentKind.Hold)
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.PreconditionNotMet);
            return liveAdapter.EstimateAffordance(in intent);
        }

        public EinheriExecutionFeedback Execute(in TacticalIntent intent)
        {
            _host.ThrowIfDisposed();
            _seat.DockedFeedback = null;
            var liveAdapter = _host.GetLiveAdapter(_seat);
            if (liveAdapter == null)
            {
                var deadFb = EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.InvalidTarget,
                    isTerminal: true);
                _seat.TerminalFeedback = deadFb;
                _seat.StagedThisTick = false;
                return deadFb;
            }

            if (_seat.Player.Parent is OrbitalEntity)
            {
                _seat.StagedThisTick = true;
                _seat.LastStagedIntentKind = intent.Kind;
                _seat.LastStagedTargetHandle = intent.TargetHandle;
                if (intent.Kind != TacticalIntentKind.Hold)
                {
                    var blocked = EinheriExecutionFeedback.Blocked(
                        intent.Kind,
                        intent.TargetHandle,
                        failureReason: EinheriFailureReason.PreconditionNotMet,
                        isTerminal: true);
                    _seat.DockedFeedback = blocked;
                    return blocked;
                }
                var accepted = EinheriExecutionFeedback.Accepted(TacticalIntentKind.Hold);
                _seat.DockedFeedback = accepted;
                return accepted;
            }

            var fb = liveAdapter.Execute(in intent);
            _seat.StagedThisTick = true;
            _seat.LastStagedIntentKind = intent.Kind;
            _seat.LastStagedTargetHandle = intent.TargetHandle;
            return fb;
        }
    }

    private sealed class SingleSeatActorProxy : IEinheri
    {
        private readonly AetheriaLivingZoneHamrHost _host;

        public SingleSeatActorProxy(AetheriaLivingZoneHamrHost host) => _host = host;

        public EinheriCapabilities Capabilities => _host._seats[0].ActorProxy.Capabilities;
        public IEinheriMotionModel MotionModel => _host._seats[0].ActorProxy.MotionModel;
        public EinheriObservation Observe() => _host._seats[0].ActorProxy.Observe();
        public EinheriAffordanceEstimate EstimateAffordance(in TacticalIntent intent) =>
            _host._seats[0].ActorProxy.EstimateAffordance(in intent);

        public EinheriExecutionFeedback Execute(in TacticalIntent intent)
        {
            var seat = _host._seats[0];
            var fb = seat.ActorProxy.Execute(in intent);
            if (!seat.StagedThisTick)
                return fb;

            _host.AdvanceSimulationTickCore(_host._fixedDt);

            var afterAdapter = _host.GetLiveAdapter(seat);
            if (afterAdapter == null)
            {
                return seat.TerminalFeedback ?? EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.InvalidTarget,
                    isTerminal: true);
            }

            return fb;
        }
    }

    private sealed class MultiSeatHostView : IMultiSeatHamrHost
    {
        private readonly AetheriaLivingZoneHamrHost _host;

        public MultiSeatHostView(AetheriaLivingZoneHamrHost host) => _host = host;

        public IReadOnlyList<IHamrSeat> Seats => _host._seats;
        public SmartObjectOntology Ontology => _host.Ontology;
        public void SyncPauseState(bool paused) => _host.SyncPauseState(paused);
        public void FlushRender() => _host.FlushRender();
        public void AdvanceSimulationTick(double simDt) => _host.AdvanceSimulationTickCore(simDt);
        public void OnSeatStatusChanged(string seatId, HamrSeatStatus status) => _host.OnSeatStatusChangedCore(seatId, status);
        public void RequestQuit(int exitCode) => _host.RequestQuit(exitCode);
    }
}
