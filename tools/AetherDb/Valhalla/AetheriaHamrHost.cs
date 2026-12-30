using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using GameCult.Einherjar;
using GameCult.Hamr;
using GameCult.Valhalla;
using UniRx;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class AetheriaHamrSeatSpec
{
    public string SeatId { get; }
    public int SideId { get; }
    public int UnitIndex { get; }

    public AetheriaHamrSeatSpec(string seatId, int sideId, int unitIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(seatId))
            throw new ArgumentException("SeatId cannot be empty.", nameof(seatId));
        SeatId = seatId;
        SideId = sideId;
        UnitIndex = unitIndex;
    }
}

public sealed class AetheriaHamrHost : IHamrHost, IDisposable
{
    private const int MaxBufferedCollisions = 128;
    private const int MaxBufferedEvents = 128;

    private readonly AetheriaTacticalHost _tacticalHost;
    private readonly ITacticalLeague _league;
    private readonly MatchFixture _fixture;
    private readonly double _fixedDt;
    private readonly IEinherjarBrain[] _sideBrains;
    private readonly Dictionary<int, HamrControlledBrain> _sideHamrBrains;
    private readonly List<SeatEntry> _seats;
    private readonly SingleSeatActorProxy _singleSeatActorProxy;
    private readonly MultiSeatHostView _multiSeatHostView;

    private CompositeDisposable _rxSubs;
    private int _cachedMatchSeed;
    private bool _isPaused;
    private bool _isMaxSimReached;
    private bool _matchCompletedEmitted;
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

    internal AetheriaTacticalHost TacticalHost => _tacticalHost;
    internal int ControlledSide => _seats[0].SideId;
    internal Ship PrimaryShip => _seats[0].Ship;
    internal int SeatCount => _seats.Count;
    internal Ship GetSeatShip(int seatIndex) => _seats[seatIndex].Ship;
    internal Ship GetSeatShip(string seatId)
    {
        for (int i = 0; i < _seats.Count; i++)
        {
            if (string.Equals(_seats[i].SeatId, seatId, StringComparison.OrdinalIgnoreCase))
                return _seats[i].Ship;
        }
        return null;
    }

    private bool IsMatchEnded => _tacticalHost.IsCompleted || _isMaxSimReached;

    public AetheriaHamrHost(
        AetheriaArenaAssets assets,
        ITacticalLeague league,
        VerseConfig config,
        MatchFixture fixture,
        int controlledSide,
        IReadOnlyList<IEinherjarBrain> sideBrains)
    {
        if (assets == null) throw new ArgumentNullException(nameof(assets));
        _league = league ?? throw new ArgumentNullException(nameof(league));
        if (config == null) throw new ArgumentNullException(nameof(config));
        _fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
        if (sideBrains == null) throw new ArgumentNullException(nameof(sideBrains));

        if ((uint)controlledSide >= (uint)config.Roster.SideCount)
            throw new ArgumentOutOfRangeException(nameof(controlledSide));

        if (config.Roster.Sides[controlledSide].UnitCount != 1)
        {
            throw new ArgumentException(
                $"Controlled side {controlledSide} must have UnitCount == 1 for HAMR v1, got {config.Roster.Sides[controlledSide].UnitCount}.",
                nameof(config));
        }

        var singleSpec = new[]
        {
            new AetheriaHamrSeatSpec($"side{controlledSide}", controlledSide, unitIndex: 0)
        };

        _fixedDt = league.FixedDt;
        BuildSeatsAndBrains(config, singleSpec, sideBrains, out _seats, out _sideHamrBrains, out _sideBrains);
        _tacticalHost = new AetheriaTacticalHost(assets, league, config);
        _singleSeatActorProxy = new SingleSeatActorProxy(this);
        _multiSeatHostView = new MultiSeatHostView(this);
        InitializeAndBindFixture();
    }

    public AetheriaHamrHost(
        AetheriaArenaAssets assets,
        ITacticalLeague league,
        VerseConfig config,
        MatchFixture fixture,
        IReadOnlyList<AetheriaHamrSeatSpec> seatSpecs,
        IReadOnlyList<IEinherjarBrain> sideBrains)
    {
        if (assets == null) throw new ArgumentNullException(nameof(assets));
        _league = league ?? throw new ArgumentNullException(nameof(league));
        if (config == null) throw new ArgumentNullException(nameof(config));
        _fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
        if (seatSpecs == null) throw new ArgumentNullException(nameof(seatSpecs));
        if (sideBrains == null) throw new ArgumentNullException(nameof(sideBrains));

        _fixedDt = league.FixedDt;
        BuildSeatsAndBrains(config, seatSpecs, sideBrains, out _seats, out _sideHamrBrains, out _sideBrains);
        _tacticalHost = new AetheriaTacticalHost(assets, league, config);
        _singleSeatActorProxy = new SingleSeatActorProxy(this);
        _multiSeatHostView = new MultiSeatHostView(this);
        InitializeAndBindFixture();
    }

    private void BuildSeatsAndBrains(
        VerseConfig config,
        IReadOnlyList<AetheriaHamrSeatSpec> seatSpecs,
        IReadOnlyList<IEinherjarBrain> sideBrains,
        out List<SeatEntry> seats,
        out Dictionary<int, HamrControlledBrain> sideHamrBrains,
        out IEinherjarBrain[] resolvedSideBrains)
    {
        int sideCount = config.Roster.SideCount;
        if (seatSpecs.Count == 0)
            throw new ArgumentException("At least one HAMR seat spec is required.", nameof(seatSpecs));

        if (sideBrains.Count != sideCount)
        {
            throw new ArgumentException(
                $"Expected {sideCount} side brains, got {sideBrains.Count}.",
                nameof(sideBrains));
        }

        var seenSeatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenUnits = new HashSet<(int SideId, int UnitIndex)>();
        var seatsPerSide = new Dictionary<int, int>();

        for (int i = 0; i < seatSpecs.Count; i++)
        {
            var spec = seatSpecs[i] ?? throw new ArgumentNullException(nameof(seatSpecs), $"Seat spec at index {i} cannot be null.");
            if (!HamrSession.IsValidSeatId(spec.SeatId))
            {
                throw new ArgumentException(
                    $"Invalid seat ID '{spec.SeatId}'. Must match ^[A-Za-z0-9_-]{{1,32}}$.",
                    nameof(seatSpecs));
            }
            if (!seenSeatIds.Add(spec.SeatId))
            {
                throw new ArgumentException(
                    $"Duplicate seat ID '{spec.SeatId}' (seat IDs must be unique case-insensitively).",
                    nameof(seatSpecs));
            }
            if ((uint)spec.SideId >= (uint)sideCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(seatSpecs),
                    $"Seat '{spec.SeatId}' references side {spec.SideId}, out of range [0, {sideCount - 1}].");
            }
            int unitCount = config.Roster.Sides[spec.SideId].UnitCount;
            if ((uint)spec.UnitIndex >= (uint)unitCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(seatSpecs),
                    $"Seat '{spec.SeatId}' references unit {spec.UnitIndex} on side {spec.SideId}, out of range [0, {unitCount - 1}].");
            }
            if (!seenUnits.Add((spec.SideId, spec.UnitIndex)))
            {
                throw new ArgumentException(
                    $"Duplicate seat assignment for (SideId={spec.SideId}, UnitIndex={spec.UnitIndex}).",
                    nameof(seatSpecs));
            }

            seatsPerSide.TryGetValue(spec.SideId, out int count);
            seatsPerSide[spec.SideId] = count + 1;
        }

        foreach (var kv in seatsPerSide)
        {
            int expectedUnits = config.Roster.Sides[kv.Key].UnitCount;
            if (kv.Value != expectedUnits)
            {
                throw new ArgumentException(
                    $"HAMR-controlled side {kv.Key} has {expectedUnits} units in roster, but {kv.Value} seat(s) were assigned. All units on a HAMR-controlled side must be assigned to seats.",
                    nameof(seatSpecs));
            }
        }

        sideHamrBrains = new Dictionary<int, HamrControlledBrain>(seatsPerSide.Count);
        resolvedSideBrains = new IEinherjarBrain[sideCount];
        for (int s = 0; s < sideCount; s++)
        {
            if (seatsPerSide.ContainsKey(s))
            {
                var hamrBrain = new HamrControlledBrain();
                sideHamrBrains[s] = hamrBrain;
                resolvedSideBrains[s] = hamrBrain;
            }
            else
            {
                resolvedSideBrains[s] = sideBrains[s] ?? throw new ArgumentNullException(
                    nameof(sideBrains),
                    $"Opponent side brain at index {s} cannot be null.");
            }
        }

        seats = new List<SeatEntry>(seatSpecs.Count);
        for (int i = 0; i < seatSpecs.Count; i++)
        {
            var spec = seatSpecs[i];
            seats.Add(new SeatEntry(this, spec.SeatId, spec.SideId, spec.UnitIndex, sideHamrBrains[spec.SideId]));
        }
    }

    private SeatEntry GetSingleSeatOrThrow()
    {
        if (_seats.Count != 1)
        {
            throw new InvalidOperationException(
                $"Legacy single-seat IHamrHost member cannot be called when {_seats.Count} seats are configured. Use MultiSeatHost instead.");
        }
        return _seats[0];
    }

    public void ApplyDevOp(HamrDevOp op)
    {
        ApplyDevOp(GetSingleSeatOrThrow(), op);
    }

    private void ApplyDevOp(SeatEntry seat, HamrDevOp op)
    {
        ThrowIfDisposed();
        if (op == null)
            return;

        if (op.Reset)
        {
            for (int i = 0; i < _seats.Count; i++)
            {
                _seats[i].ClearBuffers();
                _seats[i].AddEvent("dev_op:reset");
            }
            _rxSubs?.Dispose();
            _rxSubs = null;
            InitializeAndBindFixture();
        }

        if (op.Teleport != null)
        {
            ApplyTeleport(seat, op.Teleport);
        }

        if (!string.IsNullOrEmpty(op.SwapArchetype))
        {
            seat.AddEvent("dev_op:unsupported_swap_archetype:" + op.SwapArchetype);
        }

        if (!string.IsNullOrEmpty(op.CustomOp))
        {
            seat.AddEvent("dev_op:unsupported_custom_op:" + op.CustomOp);
        }
    }

    public void SetCamera(float? yawDeg, float? pitchDeg, string mode)
    {
        // Headless host: camera overrides are a no-op.
    }

    public void SyncPauseState(bool paused)
    {
        _isPaused = paused;
    }

    public string CaptureFramePng(string outPath) => null;

    public void FlushRender()
    {
        // Headless host: render flush is a no-op.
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
        if (_disposed)
            return;
        _disposed = true;
        _rxSubs?.Dispose();
        _rxSubs = null;
        _tacticalHost.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AetheriaHamrHost));
    }

    private void InitializeAndBindFixture()
    {
        foreach (var brain in _sideHamrBrains.Values)
            brain.ClearStaged();

        _tacticalHost.InitializeForFixture(_fixture, _sideBrains);

        _isMaxSimReached = false;
        _matchCompletedEmitted = false;
        _cachedMatchSeed = unchecked((int)_tacticalHost.ArenaSeed);

        uint initialTick = (uint)Math.Max(0L, _tacticalHost.TickCount);
        float initialSimTime = (float)_tacticalHost.SimTime;

        for (int i = 0; i < _seats.Count; i++)
        {
            var seat = _seats[i];
            seat.ActorDestroyedEmitted = false;
            seat.TerminalFeedback = null;
            seat.StagedThisTick = false;
            seat.Ship = null;

            var adapter = _tacticalHost.GetUnitAdapter(seat.SideId, seat.UnitIndex)
                ?? throw new InvalidOperationException(
                    $"No adapter staged for seat '{seat.SeatId}' (side {seat.SideId}, unit {seat.UnitIndex}).");
            seat.Ship = adapter.Ship
                ?? throw new InvalidOperationException(
                    $"Adapter has no ship for seat '{seat.SeatId}' (side {seat.SideId}, unit {seat.UnitIndex}).");

            var initialObs = adapter.Observe();
            seat.CachedActorId = initialObs.Tick.ActorId;
            seat.CachedTeamId = (uint)(seat.SideId + 1);
            seat.CachedCapabilities = adapter.Capabilities;
            seat.LastKnownSelf = initialObs.Self;
            seat.FrozenTick = initialTick;
            seat.FrozenSimTime = initialSimTime;
        }

        SubscribeHostEvents();
    }

    private AetheriaEinheriAdapter GetLiveAdapter(SeatEntry seat)
    {
        var zone = _tacticalHost.Zone;
        if (zone == null || seat.Ship == null || !zone.Entities.Contains(seat.Ship))
            return null;
        return _tacticalHost.GetAdapterForShip(seat.SideId, seat.Ship);
    }

    private void ApplyTeleport(SeatEntry seat, float[] tp)
    {
        var liveAdapter = GetLiveAdapter(seat);
        if (liveAdapter == null || (tp.Length != 2 && tp.Length != 3))
        {
            seat.AddEvent("dev_op:invalid_teleport");
            return;
        }

        for (int i = 0; i < tp.Length; i++)
        {
            if (!float.IsFinite(tp[i]))
            {
                seat.AddEvent("dev_op:invalid_teleport");
                return;
            }
        }

        float tx = tp[0];
        float tz = tp.Length == 3 ? tp[2] : tp[1];
        if (tp.Length == 3 && MathF.Abs(tp[1] - seat.Ship.LayerHeight) > 1e-3f)
        {
            seat.AddEvent("dev_op:teleport_y_ignored");
        }

        seat.Ship.Position = new float3(tx, seat.Ship.LayerHeight, tz);
        seat.Ship.Velocity = float2.zero;
        seat.AddEvent(string.Format(CultureInfo.InvariantCulture, "dev_op:teleport:{0:F1},{1:F1}", tx, tz));
    }

    private void SubscribeHostEvents()
    {
        _rxSubs?.Dispose();
        var subs = new CompositeDisposable();
        var zone = _tacticalHost.Zone;

        if (zone != null)
        {
            for (int s = 0; s < _seats.Count; s++)
            {
                var seat = _seats[s];
                var ship = seat.Ship;
                if (ship == null)
                    continue;

                subs.Add(zone.Contacted.Subscribe(ev =>
                {
                    Entity other;
                    if (ReferenceEquals(ev.A, ship))
                        other = ev.B;
                    else if (ReferenceEquals(ev.B, ship))
                        other = ev.A;
                    else
                        return;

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
                        SimTimeS = _tacticalHost.SimTime
                    });
                }));

                subs.Add(zone.ShotResolved.Subscribe(outcome =>
                {
                    if (outcome == null)
                        return;
                    bool isSource = ReferenceEquals(outcome.Source, ship);
                    bool isTarget = ReferenceEquals(outcome.Target, ship);
                    if (!isSource && !isTarget)
                        return;

                    string role = isSource ? (isTarget ? "self" : "source") : "target";
                    seat.AddEvent(string.Format(CultureInfo.InvariantCulture, "shot_resolved:{0}:{1}", role, outcome.Result));
                }));

                subs.Add(zone.BlastDetonated.Subscribe(det =>
                {
                    if (det.AffectedEntities == null)
                        return;
                    for (int i = 0; i < det.AffectedEntities.Count; i++)
                    {
                        if (ReferenceEquals(det.AffectedEntities[i], ship))
                        {
                            seat.AddEvent(string.Format(CultureInfo.InvariantCulture, "blast_affected:damage={0:F1}", det.Damage));
                            break;
                        }
                    }
                }));

                subs.Add(zone.CargoGained.Subscribe(gain =>
                {
                    if (gain.Kind == GainKind.Collected && ReferenceEquals(gain.Taker, ship))
                    {
                        seat.AddEvent(string.Format(CultureInfo.InvariantCulture, "cargo_collected:stored={0}", gain.Stored));
                    }
                }));

                subs.Add(ship.HullDamage.Subscribe(dmg =>
                {
                    seat.AddEvent(string.Format(CultureInfo.InvariantCulture, "hull_damage:{0:F2}", dmg));
                }));

                subs.Add(ship.HeatstrokeRisk.Subscribe(_ => seat.AddEvent("heatstroke_risk")));
                subs.Add(ship.HypothermiaRisk.Subscribe(_ => seat.AddEvent("hypothermia_risk")));
                subs.Add(ship.Death.Subscribe(cause =>
                {
                    if (!seat.ActorDestroyedEmitted)
                    {
                        seat.ActorDestroyedEmitted = true;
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

        if (IsMatchEnded || !anyStaged)
        {
            for (int i = 0; i < _seats.Count; i++)
                _seats[i].StagedThisTick = false;
            return;
        }

        double stepDt = double.IsFinite(simDt) && simDt > 0.0 ? simDt : _fixedDt;
        _tacticalHost.Step(stepDt);

        uint currentTick = (uint)Math.Max(0L, _tacticalHost.TickCount);
        float currentSimTime = (float)_tacticalHost.SimTime;

        if (_tacticalHost.IsCompleted)
        {
            if (!_matchCompletedEmitted)
            {
                _matchCompletedEmitted = true;
                int winnerSide = _tacticalHost.Objective?.WinnerSideId ?? -1;
                string winnerText = winnerSide >= 0
                    ? (winnerSide + 1).ToString(CultureInfo.InvariantCulture)
                    : "none";
                for (int i = 0; i < _seats.Count; i++)
                {
                    string outcome = winnerSide < 0
                        ? "draw"
                        : (winnerSide == _seats[i].SideId ? "victory" : "defeat");
                    string completedMsg = string.Format(
                        CultureInfo.InvariantCulture,
                        "match_completed:winner={0},outcome={1}",
                        winnerText,
                        outcome);
                    _seats[i].AddEvent(completedMsg);
                }
            }
        }
        else if (_tacticalHost.SimTime + 1e-6 >= _league.MaxSimSeconds)
        {
            if (!_isMaxSimReached)
            {
                _isMaxSimReached = true;
                string timeoutMsg = string.Format(CultureInfo.InvariantCulture, "match_timeout:sim_time_s={0:F2}", _tacticalHost.SimTime);
                for (int i = 0; i < _seats.Count; i++)
                    _seats[i].AddEvent(timeoutMsg);
            }
        }

        bool matchEnded = IsMatchEnded;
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
                if (matchEnded)
                {
                    seat.TerminalFeedback = EinheriExecutionFeedback.Blocked(
                        wasStaged ? seat.LastStagedIntentKind : TacticalIntentKind.Hold,
                        wasStaged ? seat.LastStagedTargetHandle : 0UL,
                        failureReason: EinheriFailureReason.PreconditionNotMet,
                        isTerminal: true);
                }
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

    private sealed class HamrControlledBrain : IEinherjarBrain
    {
        private static readonly EinherjarRegistry SentinelRegistry = new EinherjarRegistry();

        public static readonly BrainKey<HamrControlledBrain> BrainKey = SentinelRegistry.Register(
            () => new HamrControlledBrain(),
            EinherjarBrainArchitecture.Custom,
            "aetheria.hamr",
            "HAMR controlled side one-shot intent bridge.");

        private readonly Dictionary<uint, TacticalIntent> _stagedIntents = new Dictionary<uint, TacticalIntent>();

        public BrainKey Key => BrainKey;

        public void StageIntent(uint actorId, in TacticalIntent intent)
        {
            _stagedIntents[actorId] = intent;
        }

        public void ClearStaged()
        {
            _stagedIntents.Clear();
        }

        public void Reset(int matchSeed, uint actorId, uint teamId)
        {
            _stagedIntents.Clear();
        }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            if (_stagedIntents.TryGetValue(obs.Tick.ActorId, out TacticalIntent intent))
            {
                _stagedIntents.Remove(obs.Tick.ActorId);
                return intent;
            }
            return TacticalIntent.Hold();
        }
    }

    private sealed class SeatEntry : IHamrSeat
    {
        private readonly AetheriaHamrHost _host;
        private readonly List<HamrCollisionEvent> _pendingCollisions = new List<HamrCollisionEvent>();
        private readonly List<string> _pendingEvents = new List<string>();

        public string SeatId { get; }
        public int SideId { get; }
        public int UnitIndex { get; }
        public HamrControlledBrain SideBrain { get; }
        public SeatActorProxy ActorProxy { get; }

        public Ship Ship;
        public uint CachedActorId;
        public uint CachedTeamId;
        public EinheriCapabilities CachedCapabilities;
        public EinheriSelfState LastKnownSelf;
        public uint FrozenTick;
        public float FrozenSimTime;
        public bool ActorDestroyedEmitted;
        public EinheriExecutionFeedback? TerminalFeedback;
        public bool StagedThisTick;
        public TacticalIntentKind LastStagedIntentKind;
        public ulong LastStagedTargetHandle;

        public IEinheri Actor => ActorProxy;
        public IHamrRichTelemetryHost RichTelemetry => null;

        public SeatEntry(
            AetheriaHamrHost host,
            string seatId,
            int sideId,
            int unitIndex,
            HamrControlledBrain sideBrain)
        {
            _host = host;
            SeatId = seatId;
            SideId = sideId;
            UnitIndex = unitIndex;
            SideBrain = sideBrain;
            ActorProxy = new SeatActorProxy(host, this);
        }

        public void ApplyDevOp(HamrDevOp op) => _host.ApplyDevOp(this, op);

        public void SetCamera(float? yawDeg, float? pitchDeg, string mode)
        {
            // Headless host: camera overrides are a no-op.
        }

        public string CaptureFramePng(string outPath) => null;

        public void DrainCollisions(List<HamrCollisionEvent> destination)
        {
            if (destination == null || _pendingCollisions.Count == 0)
                return;
            destination.AddRange(_pendingCollisions);
            _pendingCollisions.Clear();
        }

        public void DrainEvents(List<string> destination)
        {
            if (destination == null || _pendingEvents.Count == 0)
                return;
            destination.AddRange(_pendingEvents);
            _pendingEvents.Clear();
        }

        public void AddCollision(HamrCollisionEvent ev)
        {
            if (_pendingCollisions.Count < MaxBufferedCollisions)
                _pendingCollisions.Add(ev);
        }

        public void AddEvent(string message)
        {
            if (!string.IsNullOrEmpty(message) && _pendingEvents.Count < MaxBufferedEvents)
                _pendingEvents.Add(message);
        }

        public void ClearBuffers()
        {
            _pendingCollisions.Clear();
            _pendingEvents.Clear();
        }
    }

    private sealed class SeatActorProxy : IEinheri
    {
        private readonly AetheriaHamrHost _host;
        private readonly SeatEntry _seat;

        public SeatActorProxy(AetheriaHamrHost host, SeatEntry seat)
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
                _seat.LastKnownSelf = liveObs.Self;
                _seat.FrozenTick = liveObs.Tick.Tick;
                _seat.FrozenSimTime = liveObs.Tick.ElapsedTimeSec;
                if (!_host.IsMatchEnded)
                {
                    return liveObs;
                }

                var endedFb = _seat.TerminalFeedback.HasValue &&
                              _seat.TerminalFeedback.Value.FailureReason == EinheriFailureReason.PreconditionNotMet
                    ? _seat.TerminalFeedback.Value
                    : EinheriExecutionFeedback.Blocked(
                        liveObs.LastFeedback.LastIntentKind,
                        liveObs.LastFeedback.TargetHandle,
                        failureReason: EinheriFailureReason.PreconditionNotMet,
                        isTerminal: true);
                return new EinheriObservation(
                    liveObs.Tick,
                    liveObs.Self,
                    liveObs.Contacts,
                    liveObs.Zone,
                    endedFb,
                    liveObs.Motion,
                    liveObs.Ontology);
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
            if (_host.IsMatchEnded)
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.PreconditionNotMet);
            return liveAdapter.EstimateAffordance(in intent);
        }

        public EinheriExecutionFeedback Execute(in TacticalIntent intent)
        {
            _host.ThrowIfDisposed();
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

            if (_host.IsMatchEnded)
            {
                var endedFb = EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.PreconditionNotMet,
                    isTerminal: true);
                _seat.TerminalFeedback = endedFb;
                _seat.StagedThisTick = false;
                return endedFb;
            }

            _seat.SideBrain.StageIntent(_seat.CachedActorId, in intent);
            _seat.StagedThisTick = true;
            _seat.LastStagedIntentKind = intent.Kind;
            _seat.LastStagedTargetHandle = intent.TargetHandle;
            return EinheriExecutionFeedback.Accepted(intent.Kind, intent.TargetHandle);
        }
    }

    private sealed class SingleSeatActorProxy : IEinheri
    {
        private readonly AetheriaHamrHost _host;

        public SingleSeatActorProxy(AetheriaHamrHost host) => _host = host;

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

            if (_host.IsMatchEnded)
            {
                return seat.TerminalFeedback ?? EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.PreconditionNotMet,
                    isTerminal: true);
            }

            return afterAdapter.LastFeedback;
        }
    }

    private sealed class MultiSeatHostView : IMultiSeatHamrHost
    {
        private readonly AetheriaHamrHost _host;

        public MultiSeatHostView(AetheriaHamrHost host) => _host = host;

        public IReadOnlyList<IHamrSeat> Seats => _host._seats;
        public SmartObjectOntology Ontology => _host.Ontology;
        public void SyncPauseState(bool paused) => _host.SyncPauseState(paused);
        public void FlushRender() => _host.FlushRender();
        public void AdvanceSimulationTick(double simDt) => _host.AdvanceSimulationTickCore(simDt);
        public void OnSeatStatusChanged(string seatId, HamrSeatStatus status) => _host.OnSeatStatusChangedCore(seatId, status);
        public void RequestQuit(int exitCode) => _host.RequestQuit(exitCode);
    }
}
