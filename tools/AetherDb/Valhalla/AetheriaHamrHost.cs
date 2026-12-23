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

public sealed class AetheriaHamrHost : IHamrHost, IDisposable
{
    private const int MaxBufferedCollisions = 128;
    private const int MaxBufferedEvents = 128;

    private readonly AetheriaTacticalHost _tacticalHost;
    private readonly ITacticalLeague _league;
    private readonly MatchFixture _fixture;
    private readonly int _controlledSide;
    private readonly double _fixedDt;
    private readonly IEinherjarBrain[] _sideBrains;
    private readonly HamrControlledBrain _controlledBrain;
    private readonly HamrActorProxy _actorProxy;

    private readonly List<HamrCollisionEvent> _pendingCollisions = new List<HamrCollisionEvent>();
    private readonly List<string> _pendingEvents = new List<string>();

    private CompositeDisposable _rxSubs;
    private Ship _primaryShip;
    private uint _cachedPrimaryActorId;
    private uint _cachedTeamId;
    private int _cachedMatchSeed;
    private EinheriCapabilities _cachedCapabilities;
    private EinheriSelfState _lastKnownSelf;
    private uint _frozenTick;
    private float _frozenSimTime;

    private bool _isPaused;
    private bool _isMaxSimReached;
    private bool _matchCompletedEmitted;
    private bool _actorDestroyedEmitted;
    private EinheriExecutionFeedback? _terminalFeedback;
    private bool _disposed;

    public IEinheri Actor => _actorProxy;
    public SmartObjectOntology Ontology => AetheriaSmartObjects.Ontology;
    public bool ExitRequested { get; private set; }
    public int ExitCode { get; private set; }
    public bool IsPaused => _isPaused;

    internal AetheriaTacticalHost TacticalHost => _tacticalHost;
    internal int ControlledSide => _controlledSide;
    internal Ship PrimaryShip => _primaryShip;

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

        if (sideBrains.Count != config.Roster.SideCount)
        {
            throw new ArgumentException(
                $"Expected {config.Roster.SideCount} side brains, got {sideBrains.Count}.",
                nameof(sideBrains));
        }

        _controlledSide = controlledSide;
        _fixedDt = league.FixedDt;
        _controlledBrain = new HamrControlledBrain();

        _sideBrains = new IEinherjarBrain[config.Roster.SideCount];
        for (int s = 0; s < _sideBrains.Length; s++)
        {
            if (s == controlledSide)
            {
                _sideBrains[s] = _controlledBrain;
            }
            else
            {
                _sideBrains[s] = sideBrains[s] ?? throw new ArgumentNullException(
                    nameof(sideBrains),
                    $"Opponent side brain at index {s} cannot be null.");
            }
        }

        _tacticalHost = new AetheriaTacticalHost(assets, league, config);
        _actorProxy = new HamrActorProxy(this);
        InitializeAndBindFixture();
    }

    public void ApplyDevOp(HamrDevOp op)
    {
        ThrowIfDisposed();
        if (op == null)
            return;

        if (op.Reset)
        {
            _pendingCollisions.Clear();
            _pendingEvents.Clear();
            AddEvent("dev_op:reset");
            _rxSubs?.Dispose();
            _rxSubs = null;
            InitializeAndBindFixture();
        }

        if (op.Teleport != null)
        {
            ApplyTeleport(op.Teleport);
        }

        if (!string.IsNullOrEmpty(op.SwapArchetype))
        {
            AddEvent("dev_op:unsupported_swap_archetype:" + op.SwapArchetype);
        }

        if (!string.IsNullOrEmpty(op.CustomOp))
        {
            AddEvent("dev_op:unsupported_custom_op:" + op.CustomOp);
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
        _tacticalHost.InitializeForFixture(_fixture, _sideBrains);

        _isMaxSimReached = false;
        _matchCompletedEmitted = false;
        _actorDestroyedEmitted = false;
        _terminalFeedback = null;
        _primaryShip = null;

        var adapter = _tacticalHost.GetPrimaryAdapter(_controlledSide)
            ?? throw new InvalidOperationException($"No primary adapter staged for controlled side {_controlledSide}.");
        _primaryShip = adapter.Ship
            ?? throw new InvalidOperationException($"Primary adapter has no ship for controlled side {_controlledSide}.");

        var initialObs = adapter.Observe();
        _cachedPrimaryActorId = initialObs.Tick.ActorId;
        _cachedTeamId = (uint)(_controlledSide + 1);
        _cachedMatchSeed = unchecked((int)_tacticalHost.ArenaSeed);
        _cachedCapabilities = adapter.Capabilities;
        _lastKnownSelf = initialObs.Self;
        _frozenTick = (uint)Math.Max(0L, _tacticalHost.TickCount);
        _frozenSimTime = (float)_tacticalHost.SimTime;

        SubscribeHostEvents();
    }

    private AetheriaEinheriAdapter GetLivePrimaryAdapter()
    {
        var zone = _tacticalHost.Zone;
        if (zone == null || _primaryShip == null || !zone.Entities.Contains(_primaryShip))
            return null;
        var adapter = _tacticalHost.GetPrimaryAdapter(_controlledSide);
        return adapter != null && ReferenceEquals(adapter.Ship, _primaryShip) ? adapter : null;
    }

    private void ApplyTeleport(float[] tp)
    {
        var liveAdapter = GetLivePrimaryAdapter();
        if (liveAdapter == null || (tp.Length != 2 && tp.Length != 3))
        {
            AddEvent("dev_op:invalid_teleport");
            return;
        }

        for (int i = 0; i < tp.Length; i++)
        {
            if (!float.IsFinite(tp[i]))
            {
                AddEvent("dev_op:invalid_teleport");
                return;
            }
        }

        float tx = tp[0];
        float tz = tp.Length == 3 ? tp[2] : tp[1];
        if (tp.Length == 3 && MathF.Abs(tp[1] - _primaryShip.LayerHeight) > 1e-3f)
        {
            AddEvent("dev_op:teleport_y_ignored");
        }

        _primaryShip.Position = new float3(tx, _primaryShip.LayerHeight, tz);
        _primaryShip.Velocity = float2.zero;
        AddEvent(string.Format(CultureInfo.InvariantCulture, "dev_op:teleport:{0:F1},{1:F1}", tx, tz));
    }

    private void SubscribeHostEvents()
    {
        _rxSubs?.Dispose();
        var subs = new CompositeDisposable();
        var zone = _tacticalHost.Zone;
        var ship = _primaryShip;

        if (zone != null && ship != null)
        {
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
                var liveAdapter = GetLivePrimaryAdapter();
                if (liveAdapter != null && other != null)
                {
                    if (liveAdapter.TryGetContactHandle(PilotView.Handle(other), out ulong ch))
                        otherHandle = ch;
                    else if (liveAdapter.TryGetHandle(other, out ulong oh))
                        otherHandle = oh;
                }

                AddCollision(new HamrCollisionEvent
                {
                    OtherHandle = otherHandle,
                    Kind = "ship_contact",
                    ApproachSpeed = float.IsFinite(ev.ClosingSpeed) ? ev.ClosingSpeed : 0f,
                    Impulse = 0f,
                    Point = new[]
                    {
                        float.IsFinite(ev.Point.x) ? ev.Point.x : 0f,
                        0f,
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
                AddEvent(string.Format(CultureInfo.InvariantCulture, "shot_resolved:{0}:{1}", role, outcome.Result));
            }));

            subs.Add(zone.BlastDetonated.Subscribe(det =>
            {
                if (det.AffectedEntities == null)
                    return;
                for (int i = 0; i < det.AffectedEntities.Count; i++)
                {
                    if (ReferenceEquals(det.AffectedEntities[i], ship))
                    {
                        AddEvent(string.Format(CultureInfo.InvariantCulture, "blast_affected:damage={0:F1}", det.Damage));
                        break;
                    }
                }
            }));

            subs.Add(zone.CargoGained.Subscribe(gain =>
            {
                if (gain.Kind == GainKind.Collected && ReferenceEquals(gain.Taker, ship))
                {
                    AddEvent(string.Format(CultureInfo.InvariantCulture, "cargo_collected:stored={0}", gain.Stored));
                }
            }));

            subs.Add(ship.HullDamage.Subscribe(dmg =>
            {
                AddEvent(string.Format(CultureInfo.InvariantCulture, "hull_damage:{0:F2}", dmg));
            }));

            subs.Add(ship.HeatstrokeRisk.Subscribe(_ => AddEvent("heatstroke_risk")));
            subs.Add(ship.HypothermiaRisk.Subscribe(_ => AddEvent("hypothermia_risk")));
            subs.Add(ship.Death.Subscribe(cause =>
            {
                if (!_actorDestroyedEmitted)
                {
                    _actorDestroyedEmitted = true;
                    AddEvent("actor_destroyed:cause=" + cause);
                }
            }));
        }

        _rxSubs = subs;
    }

    private void AddCollision(HamrCollisionEvent ev)
    {
        if (_pendingCollisions.Count < MaxBufferedCollisions)
            _pendingCollisions.Add(ev);
    }

    private void AddEvent(string message)
    {
        if (!string.IsNullOrEmpty(message) && _pendingEvents.Count < MaxBufferedEvents)
            _pendingEvents.Add(message);
    }

    private sealed class HamrControlledBrain : IEinherjarBrain
    {
        private static readonly EinherjarRegistry SentinelRegistry = new EinherjarRegistry();

        public static readonly BrainKey<HamrControlledBrain> BrainKey = SentinelRegistry.Register(
            () => new HamrControlledBrain(),
            EinherjarBrainArchitecture.Custom,
            "aetheria.hamr",
            "HAMR controlled side one-shot intent bridge.");

        private bool _hasPending;
        private uint _pendingActorId;
        private TacticalIntent _pendingIntent = TacticalIntent.Hold();

        public BrainKey Key => BrainKey;

        public void StageIntent(uint actorId, in TacticalIntent intent)
        {
            _hasPending = true;
            _pendingActorId = actorId;
            _pendingIntent = intent;
        }

        public void Reset(int matchSeed, uint actorId, uint teamId)
        {
            _hasPending = false;
            _pendingActorId = 0;
            _pendingIntent = TacticalIntent.Hold();
        }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            if (_hasPending && obs.Tick.ActorId == _pendingActorId)
            {
                _hasPending = false;
                var intent = _pendingIntent;
                _pendingIntent = TacticalIntent.Hold();
                return intent;
            }
            return TacticalIntent.Hold();
        }
    }

    private sealed class HamrActorProxy : IEinheri
    {
        private readonly AetheriaHamrHost _host;

        public HamrActorProxy(AetheriaHamrHost host) => _host = host;

        private bool IsMatchEnded => _host._tacticalHost.IsCompleted || _host._isMaxSimReached;

        public EinheriCapabilities Capabilities =>
            _host.GetLivePrimaryAdapter()?.Capabilities ?? _host._cachedCapabilities;

        public IEinheriMotionModel MotionModel => _host.GetLivePrimaryAdapter()?.MotionModel;

        public EinheriObservation Observe()
        {
            _host.ThrowIfDisposed();
            var liveAdapter = _host.GetLivePrimaryAdapter();
            if (liveAdapter != null)
            {
                var liveObs = liveAdapter.Observe();
                _host._lastKnownSelf = liveObs.Self;
                _host._frozenTick = liveObs.Tick.Tick;
                _host._frozenSimTime = liveObs.Tick.ElapsedTimeSec;
                if (!IsMatchEnded)
                {
                    return liveObs;
                }

                var endedFb = _host._terminalFeedback ?? EinheriExecutionFeedback.Blocked(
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
                _host._frozenTick,
                (float)_host._fixedDt,
                _host._frozenSimTime,
                _host._cachedPrimaryActorId,
                _host._cachedTeamId,
                _host._cachedMatchSeed);
            var prev = _host._lastKnownSelf;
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
                capabilities: _host._cachedCapabilities,
                actorTags: prev.ActorTags);
            var deadFb = _host._terminalFeedback ?? EinheriExecutionFeedback.Blocked(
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
            var liveAdapter = _host.GetLivePrimaryAdapter();
            if (liveAdapter == null)
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.InvalidTarget);
            if (IsMatchEnded)
                return EinheriAffordanceEstimate.Unavailable(EinheriFailureReason.PreconditionNotMet);
            return liveAdapter.EstimateAffordance(in intent);
        }

        public EinheriExecutionFeedback Execute(in TacticalIntent intent)
        {
            _host.ThrowIfDisposed();
            var liveAdapter = _host.GetLivePrimaryAdapter();
            if (liveAdapter == null)
            {
                var deadFb = EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.InvalidTarget,
                    isTerminal: true);
                _host._terminalFeedback = deadFb;
                return deadFb;
            }

            if (IsMatchEnded)
            {
                var endedFb = EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.PreconditionNotMet,
                    isTerminal: true);
                _host._terminalFeedback = endedFb;
                return endedFb;
            }

            _host._controlledBrain.StageIntent(_host._cachedPrimaryActorId, in intent);
            _host._tacticalHost.Step(_host._fixedDt);
            _host._frozenTick = (uint)Math.Max(0L, _host._tacticalHost.TickCount);
            _host._frozenSimTime = (float)_host._tacticalHost.SimTime;

            if (_host._tacticalHost.IsCompleted)
            {
                if (!_host._matchCompletedEmitted)
                {
                    _host._matchCompletedEmitted = true;
                    int winner = _host._tacticalHost.Objective?.WinnerSideId ?? -1;
                    _host.AddEvent(string.Format(CultureInfo.InvariantCulture, "match_completed:winner={0}", winner));
                }
            }
            else if (_host._tacticalHost.SimTime + 1e-6 >= _host._league.MaxSimSeconds)
            {
                if (!_host._isMaxSimReached)
                {
                    _host._isMaxSimReached = true;
                    _host.AddEvent(string.Format(CultureInfo.InvariantCulture, "match_timeout:sim_time_s={0:F2}", _host._tacticalHost.SimTime));
                }
            }

            var afterAdapter = _host.GetLivePrimaryAdapter();
            if (afterAdapter == null)
            {
                var deadFb = EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.InvalidTarget,
                    isTerminal: true);
                _host._terminalFeedback = deadFb;
                return deadFb;
            }

            if (IsMatchEnded)
            {
                var endedFb = EinheriExecutionFeedback.Blocked(
                    intent.Kind,
                    intent.TargetHandle,
                    failureReason: EinheriFailureReason.PreconditionNotMet,
                    isTerminal: true);
                _host._terminalFeedback = endedFb;
                return endedFb;
            }

            return afterAdapter.LastFeedback;
        }
    }
}
