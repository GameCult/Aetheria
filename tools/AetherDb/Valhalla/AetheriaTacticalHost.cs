using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Valhalla;
using UniRx;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class AetheriaTacticalHost : IVerseHost<IEinherjarBrain>, IDisposable
{
    private const uint ZeroSeedFallback = 0x9E3779B9u;
    private const ulong FnvOffsetBasis64 = 14695981039346656037UL;
    private const ulong FnvPrime64 = 1099511628211UL;

    private readonly AetheriaArenaAssets _assets;
    private readonly ITacticalLeague _league;
    private readonly int _sideCount;

    private string _matchScratchDir;
    private CultCache _matchCache;
    private ItemManager _itemManager;
    private Zone _zone;
    private ITacticalObjective _objective;
    private TacticalLeagueContext _leagueContext;

    private uint _arenaSeed;
    private int _nextEntityOrdinal;
    private long _tickCount;
    private bool _isCompleted;
    private bool _completionEventEmitted;
    private SlotDecisionMeter _currentMeter;
    private bool _disposed;

    private Faction[] _sideFactions;
    private Dictionary<object, int> _factionToSideId;
    private IEinherjarBrain[] _sideBrains;
    private bool[] _forfeited;
    private bool[] _isMinionSide;
    private List<Ship>[] _sideShips;
    private EinheriSideDriver[] _sideDrivers;
    private PassiveHoldSideDriver[] _passiveDrivers;

    private readonly Dictionary<Entity, int> _entitySides = new Dictionary<Entity, int>();
    private readonly Dictionary<Entity, int> _entityOrdinals = new Dictionary<Entity, int>();
    private readonly HashSet<Ship> _trackedShips = new HashSet<Ship>();
    private readonly Dictionary<Entity, int> _objectiveEntities = new Dictionary<Entity, int>();
    private readonly Dictionary<Entity, int> _lastAttacker = new Dictionary<Entity, int>();
    private readonly Dictionary<int, PendingShotRecord> _pendingShotLedger = new Dictionary<int, PendingShotRecord>();
    private readonly List<PendingDeathRecord> _pendingDeaths = new List<PendingDeathRecord>();
    private readonly Dictionary<Entity, float[]> _lastArmorSnapshots = new Dictionary<Entity, float[]>();
    private readonly HashSet<Entity> _armorFinalizedOnDeath = new HashSet<Entity>();
    private readonly HashSet<Entity> _blastSeenEntities = new HashSet<Entity>();
    private CompositeDisposable _rxSubs;

    private double[] _survivalTimeSec;
    private int[] _eliminations;
    private int[] _lootCollected;
    private double[] _rawDamageDealt;
    private double[] _hullDamageTaken;
    private double[] _armorDeltaTaken;
    private int[] _shotsHit;
    private double[] _heatstrokeMax;
    private int[] _stormTicks;
    private double[] _initialSideMaxArmor;

    private readonly List<RecordedSideCommand> _recordedCommands = new List<RecordedSideCommand>();
    private readonly List<RecordedSystemEvent> _recordedEvents = new List<RecordedSystemEvent>();
    private List<RecordedUnitIntent>[] _lastExecutedIntents;

    private readonly MemoryStream _digestStream = new MemoryStream(4096);
    private readonly MemoryStream _frameStream = new MemoryStream(512);

    public VerseConfig Config { get; }
    public bool IsCompleted => _isCompleted;
    public double SimTime => _zone != null ? _zone.ExactTime : 0.0;
    public long TickCount => _tickCount;

    // Exposed internally for targeted host diagnostics & tests.
    internal Zone Zone => _zone;
    internal ItemManager ItemManager => _itemManager;
    internal uint ArenaSeed => _arenaSeed;
    internal ITacticalObjective Objective => _objective;
    internal string MatchScratchDir => _matchScratchDir;
    internal IReadOnlyDictionary<Entity, int> EntityOrdinals => _entityOrdinals;
    internal double GetInitialSideMaxArmor(int sideId) => _initialSideMaxArmor[sideId];
    internal AetheriaEinheriAdapter GetPrimaryAdapter(int sideId) =>
        (uint)sideId < (uint)_sideCount ? _sideDrivers[sideId]?.GetPrimaryAdapter() : null;
    internal AetheriaEinheriAdapter GetUnitAdapter(int sideId, int unitIndex) =>
        (uint)sideId < (uint)_sideCount ? _sideDrivers[sideId]?.GetUnitAdapter(unitIndex) : null;
    internal AetheriaEinheriAdapter GetAdapterForShip(int sideId, Ship ship) =>
        (uint)sideId < (uint)_sideCount ? _sideDrivers[sideId]?.GetAdapterForShip(ship) : null;

    private readonly struct PendingShotRecord
    {
        public readonly int SourceSide;
        public readonly float Damage;
        public readonly bool IsFused;

        public PendingShotRecord(int sourceSide, float damage, bool isFused)
        {
            SourceSide = sourceSide;
            Damage = damage;
            IsFused = isFused;
        }
    }

    private readonly struct PendingDeathRecord
    {
        public readonly Entity Victim;
        public readonly CauseOfDeath Cause;

        public PendingDeathRecord(Entity victim, CauseOfDeath cause)
        {
            Victim = victim;
            Cause = cause;
        }
    }

    private readonly struct RecordedUnitIntent
    {
        public readonly int ActorOrdinal;
        public readonly TacticalIntent Intent;
        public readonly int TargetOrdinal;

        public RecordedUnitIntent(int actorOrdinal, TacticalIntent intent, int targetOrdinal)
        {
            ActorOrdinal = actorOrdinal;
            Intent = intent;
            TargetOrdinal = targetOrdinal;
        }
    }

    public AetheriaTacticalHost(AetheriaArenaAssets assets, ITacticalLeague league, VerseConfig config)
    {
        _assets = assets ?? throw new ArgumentNullException(nameof(assets));
        _league = league ?? throw new ArgumentNullException(nameof(league));
        Config = config ?? throw new ArgumentNullException(nameof(config));

        string expectedOntology = AetheriaSmartObjects.Ontology.ComputeCanonicalDigest();
        if (!string.Equals(config.OntologyDigest, expectedOntology, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"VerseConfig.OntologyDigest '{config.OntologyDigest}' does not match AetheriaSmartObjects.Ontology '{expectedOntology}'.",
                nameof(config));
        }

        if (!string.Equals(config.VerseId, league.VerseId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"VerseConfig.VerseId '{config.VerseId}' does not match league '{league.VerseId}'.",
                nameof(config));
        }

        if (!string.Equals(config.LeagueId, league.LeagueId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"VerseConfig.LeagueId '{config.LeagueId}' does not match league '{league.LeagueId}'.",
                nameof(config));
        }

        if (!config.Roster.Equals(league.Roster))
        {
            throw new ArgumentException("VerseConfig.Roster does not match league.Roster.", nameof(config));
        }

        _sideCount = config.Roster.SideCount;
    }

    public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<IEinherjarBrain> sideBrains)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaTacticalHost));
        if (fixture == null) throw new ArgumentNullException(nameof(fixture));
        if (sideBrains == null) throw new ArgumentNullException(nameof(sideBrains));
        if (sideBrains.Count != _sideCount)
            throw new ArgumentException($"Expected {_sideCount} side brains, got {sideBrains.Count}.", nameof(sideBrains));
        if (fixture.Sides.Length != _sideCount || fixture.SideBotIds.Length != _sideCount)
            throw new ArgumentException("Fixture side arrays do not match Roster.SideCount.", nameof(fixture));

        for (int s = 0; s < _sideCount; s++)
        {
            if (sideBrains[s] == null)
                throw new ArgumentNullException(nameof(sideBrains), $"Side brain {s} cannot be null.");
            if (!fixture.Sides[s].Equals(Config.Roster.Sides[s]))
                throw new ArgumentException($"Fixture Sides[{s}] does not match VerseConfig.Roster.Sides[{s}].", nameof(fixture));
        }

        DisposeFixtureResources();

        _arenaSeed = DeriveArenaSeed(fixture);
        _nextEntityOrdinal = 1;
        _tickCount = 0;
        _isCompleted = false;
        _completionEventEmitted = false;
        _currentMeter = null;

        _sideFactions = new Faction[_sideCount];
        _factionToSideId = new Dictionary<object, int>(_sideCount);
        _sideBrains = new IEinherjarBrain[_sideCount];
        _forfeited = new bool[_sideCount];
        _isMinionSide = new bool[_sideCount];
        _sideShips = new List<Ship>[_sideCount];
        _sideDrivers = new EinheriSideDriver[_sideCount];
        _passiveDrivers = new PassiveHoldSideDriver[_sideCount];
        _lastExecutedIntents = new List<RecordedUnitIntent>[_sideCount];

        _survivalTimeSec = new double[_sideCount];
        _eliminations = new int[_sideCount];
        _lootCollected = new int[_sideCount];
        _rawDamageDealt = new double[_sideCount];
        _hullDamageTaken = new double[_sideCount];
        _armorDeltaTaken = new double[_sideCount];
        _shotsHit = new int[_sideCount];
        _heatstrokeMax = new double[_sideCount];
        _stormTicks = new int[_sideCount];
        _initialSideMaxArmor = new double[_sideCount];

        for (int s = 0; s < _sideCount; s++)
        {
            var faction = new Faction
            {
                Name = $"TacticalSide-{s}",
                ShortName = $"S{s}",
                Doctrine = FactionDoctrine.Default(_assets.GameplaySettings)
            };
            _sideFactions[s] = faction;
            _factionToSideId[faction] = s;
            _sideBrains[s] = sideBrains[s];
            _isMinionSide[s] = ReferenceEquals(sideBrains[s], AetheriaMinionBrain.Instance);
            _sideShips[s] = new List<Ship>();
            _lastExecutedIntents[s] = new List<RecordedUnitIntent>();
        }

        _matchScratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aeth-valhalla-match-" + Guid.NewGuid().ToString("N"))).FullName;
        _matchCache = _assets.OpenMatchCache(Path.Combine(_matchScratchDir, "run.cc"));
        _itemManager = new ItemManager(
            _arenaSeed,
            _matchCache,
            new ProvenanceLedger(),
            _assets.GameplaySettings,
            _ => { },
            _assets.ModsRoot);

        var galaxyStage = new GalaxyStage(
            _assets.SectorGenerationSettings,
            _assets.SectorBackgroundSettings,
            _assets.CastBackgroundSettings,
            _matchCache,
            _ => { },
            clock: () => throw new InvalidOperationException("Wall clock access is forbidden inside AetheriaTacticalHost."));

        var arenaScenario = new TacticalArenaScenario(_arenaSeed);
        var galaxy = RunStart.Generate(arenaScenario, galaxyStage);
        RunStart.GenerateArena(_itemManager, _assets.ZoneGenerationSettings, _assets.PlanetSettings, galaxy, arenaScenario);
        _zone = RunStart.BuildArena(_itemManager, _assets.PlanetSettings, galaxy);
        _zone.SideAgentStepHook = OnSideAgentStep;

        // Seed itemManager.Random with arenaSeed right before staging loadouts so arena generation
        // stream perturbations never leak into fixture loadout draws.
        _itemManager.Random = new CultMath.Random(_arenaSeed);

        _rxSubs = new CompositeDisposable();
        SubscribeZoneEvents();

        _leagueContext = new TacticalLeagueContext(
            fixture: fixture,
            zone: _zone,
            itemManager: _itemManager,
            cache: _matchCache,
            arenaSeed: _arenaSeed,
            getSideFaction: s => _sideFactions[s],
            getLivingUnitCount: CountLivingShips,
            getLivingSideShips: GetLivingShipsSnapshot,
            registerSideShip: RegisterSideShip,
            assignShipToSide: AssignShipToSide,
            registerObjectiveEntity: RegisterObjectiveEntity,
            registerEntityOrdinal: RegisterEntityOrdinalCore,
            clearLastAttacker: entity =>
            {
                if (entity != null) _lastAttacker[entity] = -1;
            },
            recordStormTick: s =>
            {
                if ((uint)s < (uint)_sideCount) _stormTicks[s]++;
            });

        _objective = _league.CreateObjective() ?? throw new InvalidOperationException("League returned null objective.");
        _objective.Stage(_leagueContext);

        // Ensure all zone entities have a deterministic unique ordinal.
        for (int i = 0; i < _zone.Entities.Count; i++)
            RegisterEntityOrdinalCore(_zone.Entities[i]);

        // Attach side drivers (or native Minion agents) after Stage/AssignShipToSide completes.
        for (int s = 0; s < _sideCount; s++)
        {
            var ships = _sideShips[s];
            ships.Sort((a, b) => _entityOrdinals[a].CompareTo(_entityOrdinals[b]));

            uint firstActorId = ships.Count > 0 ? (uint)_entityOrdinals[ships[0]] : (uint)(s + 1);
            _sideBrains[s].Reset(unchecked((int)_arenaSeed), firstActorId, (uint)(s + 1));

            if (_isMinionSide[s])
            {
                for (int i = 0; i < ships.Count; i++)
                {
                    var ship = ships[i];
                    if (_zone.Entities.Contains(ship))
                        _zone.EnsureAgent(ship, _sideFactions[s].Doctrine);
                }
            }
            else
            {
                var living = GetLivingShipsSnapshot(s);
                var view = new PilotView(living);
                var sideIndex = s;
                var driver = new EinheriSideDriver(
                    this,
                    sideIndex,
                    _sideFactions[s],
                    view,
                    _sideBrains[s],
                    _lastExecutedIntents[s]);

                for (int i = 0; i < living.Length; i++)
                {
                    var ship = living[i];
                    foreach (var item in ship.Equipment)
                        item.UpdatePerformance();
                    int ord = _entityOrdinals[ship];
                    var adapter = new AetheriaEinheriAdapter(
                        ship,
                        view: view,
                        actorId: (uint)ord,
                        teamId: (uint)(s + 1),
                        zonePressureProvider: () => _objective.GetZonePressure(sideIndex, ship),
                        matchSeedOverride: unchecked((int)_arenaSeed),
                        isPriorityObjective: entity => entity != null && _objectiveEntities.ContainsKey(entity));
                    driver.AddUnit(ship, adapter, ord);
                    _zone.ReplaceAgentWithDriver(ship, driver);
                }

                _sideDrivers[s] = driver;
            }
        }
    }

    public void Step(double fixedDt, SlotDecisionMeter decisionMeter = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaTacticalHost));
        if (_zone == null || _objective == null)
            throw new InvalidOperationException("InitializeForFixture must be called before Step.");
        if (!double.IsFinite(fixedDt) || fixedDt <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(fixedDt), "fixedDt must be finite and > 0.");

        if (_isCompleted)
            return;

        _recordedCommands.Clear();
        for (int s = 0; s < _sideCount; s++)
            _lastExecutedIntents[s].Clear();

        var aliveBeforeStep = new bool[_sideCount];
        for (int s = 0; s < _sideCount; s++)
            aliveBeforeStep[s] = CountLivingShips(s) > 0;

        _currentMeter = decisionMeter;
        try
        {
            _zone.Update((float)fixedDt);
        }
        finally
        {
            _currentMeter = null;
        }

        FlushRemainingPendingDeaths();

        for (int s = 0; s < _sideCount; s++)
        {
            if (aliveBeforeStep[s])
                _survivalTimeSec[s] = _zone.ExactTime;

            var ships = _sideShips[s];
            for (int i = 0; i < ships.Count; i++)
            {
                var ship = ships[i];
                _heatstrokeMax[s] = Math.Max(_heatstrokeMax[s], ship.Heatstroke);

                bool isAlive = _zone.Entities.Contains(ship);
                if (isAlive || !_armorFinalizedOnDeath.Contains(ship))
                {
                    if (_lastArmorSnapshots.TryGetValue(ship, out var prevCells))
                    {
                        double delta = DiffAndUpdateArmorSnapshot(ship, prevCells);
                        _armorDeltaTaken[s] += delta;
                    }
                    if (!isAlive)
                        _armorFinalizedOnDeath.Add(ship);
                }
            }
        }

        _objective.AfterStep(_leagueContext, (float)fixedDt);
        _tickCount++;

        EmitSideCommandFrames();

        if (_objective.IsCompleted && !_completionEventEmitted)
        {
            _isCompleted = true;
            _completionEventEmitted = true;
            EmitSystemEvent(RecordedSystemEventKind.MatchCompleted, w =>
            {
                w.Write("aetheria.tactical.evt.v1");
                w.Write((byte)1);
                w.Write(_objective.WinnerSideId);
                w.Write(_tickCount);
            });
        }
    }

    public void OnSideForfeited(int sideId)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaTacticalHost));
        if ((uint)sideId >= (uint)_sideCount)
            throw new ArgumentOutOfRangeException(nameof(sideId));

        if (_forfeited[sideId])
            return;

        _forfeited[sideId] = true;

        if (_sideDrivers[sideId] != null)
        {
            _sideDrivers[sideId].DisposeAllAdapters();
            _sideDrivers[sideId] = null;
        }

        var living = GetLivingShipsSnapshot(sideId);
        var passive = new PassiveHoldSideDriver(_sideFactions[sideId]);
        _passiveDrivers[sideId] = passive;
        for (int i = 0; i < living.Length; i++)
        {
            var ship = living[i];
            passive.AddShip(ship);
            _zone.ReplaceAgentWithDriver(ship, passive);
        }

        EmitSystemEvent(RecordedSystemEventKind.SideForfeited, w =>
        {
            w.Write("aetheria.tactical.evt.v1");
            w.Write((byte)0);
            w.Write(sideId);
        });
    }

    public IReadOnlyList<int> GetPlacements()
    {
        if (_zone == null || _objective == null)
            throw new InvalidOperationException("InitializeForFixture must be called before GetPlacements.");

        var snapshots = new TacticalSideMetricsSnapshot[_sideCount];
        for (int s = 0; s < _sideCount; s++)
        {
            snapshots[s] = new TacticalSideMetricsSnapshot(
                sideId: s,
                aliveUnits: CountLivingShips(s),
                survivalTimeSec: _survivalTimeSec[s],
                eliminations: _eliminations[s],
                lootCollected: _lootCollected[s],
                rawDamageDealt: _rawDamageDealt[s],
                remainingArmorRatio: ComputeRemainingArmorRatio(s),
                forfeited: _forfeited[s]);
        }
        return _objective.ComputePlacements(snapshots);
    }

    public ulong ComputeStateDigest()
    {
        if (_zone == null || _objective == null)
            throw new InvalidOperationException("InitializeForFixture must be called before ComputeStateDigest.");

        _digestStream.SetLength(0);
        using (var w = new BinaryWriter(_digestStream, new UTF8Encoding(false), leaveOpen: true))
        {
            w.Write(_tickCount);
            w.Write(_zone.ExactTime);
            w.Write(_isCompleted);

            w.Write(_sideCount);
            for (int s = 0; s < _sideCount; s++)
                w.Write(_forfeited[s]);

            _objective.WriteDigest(w);

            var entities = new List<Entity>(_zone.Entities.Count);
            for (int i = 0; i < _zone.Entities.Count; i++)
                entities.Add(_zone.Entities[i]);
            entities.Sort((a, b) =>
            {
                int ordA = _entityOrdinals.TryGetValue(a, out int oa) ? oa : int.MaxValue;
                int ordB = _entityOrdinals.TryGetValue(b, out int ob) ? ob : int.MaxValue;
                int cmp = ordA.CompareTo(ordB);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Name, b.Name);
            });

            w.Write(entities.Count);
            for (int i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                int ord = _entityOrdinals.TryGetValue(e, out int eo) ? eo : 0;
                int side = _entitySides.TryGetValue(e, out int es) ? es : -1;
                w.Write(ord);
                w.Write(side);
                WriteFloat3(w, e.Position);
                WriteFloat2(w, e.Velocity);
                WriteFloat2(w, e.Direction);
                WriteFloat3(w, e.Aim);
                w.Write(e.Heatstroke);
                w.Write(e.Hypothermia);

                bool hasCockpit = e.Cockpit != null;
                w.Write(hasCockpit);
                if (hasCockpit)
                    w.Write(e.Cockpit.Temperature);

                w.Write(ComputeEntityCurrentArmor(e));
                WritePartTemperatures(w, e);

                w.Write(e.Hull != null ? e.Hull.Durability : 0f);
                bool hasShield = e.Shield != null;
                w.Write(hasShield);
                if (hasShield)
                    w.Write(e.Shield.Broken);

                w.Write(ComputeCargoUnits(e));
            }

            var floaters = new List<FloatingItem>(_zone.FloatingItems.Count);
            for (int i = 0; i < _zone.FloatingItems.Count; i++)
                floaters.Add(_zone.FloatingItems[i]);
            floaters.Sort((a, b) => a.Id.Value.CompareTo(b.Id.Value));

            w.Write(floaters.Count);
            for (int i = 0; i < floaters.Count; i++)
            {
                var f = floaters[i];
                w.Write(f.Id.Value);
                WriteFloat2(w, f.Body.Position);
                WriteFloat2(w, f.Body.TotalVelocity);
                WriteFloat2(w, f.Body.Drift);
                w.Write(f.ReleasedAt);
                w.Write(f.Lifetime);
                int holderOrd = f.Holder != null && _entityOrdinals.TryGetValue(f.Holder, out int ho) ? ho : 0;
                w.Write(holderOrd);
                WriteFloat2(w, f.HeldFrom);
                w.Write(f.HeldProgress);
            }

            var mines = new List<Mine>(_zone.Mines.Count);
            for (int i = 0; i < _zone.Mines.Count; i++)
                mines.Add(_zone.Mines[i]);
            mines.Sort((a, b) => a.Id.Value.CompareTo(b.Id.Value));

            w.Write(mines.Count);
            for (int i = 0; i < mines.Count; i++)
            {
                var m = mines[i];
                w.Write(m.Id.Value);
                WriteFloat2(w, m.Body.Position);
                WriteFloat2(w, m.Body.TotalVelocity);
                WriteFloat2(w, m.Body.Drift);
                w.Write(m.LaidAt);
                w.Write(m.ArmingDelay);
                w.Write(m.FuseDelay);
                w.Write(m.Lifetime);
                w.Write(m.BlastRadius);
                w.Write(m.Damage);
                w.Write((byte)m.DamageType);
                w.Write(m.TriggeredAt.HasValue);
                if (m.TriggeredAt.HasValue)
                    w.Write(m.TriggeredAt.Value);
            }

            var shots = new List<PendingShot>(_zone.PendingShots.Count);
            for (int i = 0; i < _zone.PendingShots.Count; i++)
                shots.Add(_zone.PendingShots[i]);
            shots.Sort((a, b) => a.ShotId.CompareTo(b.ShotId));

            w.Write(shots.Count);
            for (int i = 0; i < shots.Count; i++)
            {
                var s = shots[i];
                int srcOrd = s.Source != null && _entityOrdinals.TryGetValue(s.Source, out int so) ? so : 0;
                int tgtOrd = s.Target != null && _entityOrdinals.TryGetValue(s.Target, out int to) ? to : 0;
                w.Write(s.ShotId);
                w.Write(srcOrd);
                w.Write(tgtOrd);
                w.Write(s.Committed);
                w.Write(s.FireTime);
                w.Write(s.CommitTime);
                w.Write(s.ArrivalTime);
                WriteFloat3(w, s.FireOrigin);
                WriteFloat3(w, s.BurstPosition);
                w.Write(s.Damage);
                w.Write((byte)s.DamageType);
                w.Write(s.Fuse.HasValue);
                if (s.Fuse.HasValue)
                    w.Write((byte)s.Fuse.Value);
                w.Write(s.BlastRadius);
                w.Write(s.Penetration);
                WriteFloat2(w, s.TravelDirection);
                w.Write(s.Spread);
                w.Write(s.FireRange);
                w.Write(s.Speed);
                w.Write(s.MaxRange);

                bool hasOutcome = s.Outcome != null;
                w.Write(hasOutcome);
                if (hasOutcome)
                {
                    var o = s.Outcome;
                    w.Write((byte)o.Result);
                    w.Write(o.Shielded);
                    w.Write(o.ShieldBroken);
                    w.Write(o.Cell.x);
                    w.Write(o.Cell.y);
                    w.Write(o.HitPartIndex);
                    w.Write(o.HasBurstPoint);
                    WriteFloat2(w, o.BurstPoint);
                    w.Write(o.ArrivalIn);
                }
            }

            w.Flush();
        }

        byte[] buffer = _digestStream.GetBuffer();
        int len = (int)_digestStream.Length;
        ulong hash = FnvOffsetBasis64;
        for (int i = 0; i < len; i++)
        {
            hash ^= buffer[i];
            hash *= FnvPrime64;
        }
        return hash;
    }

    public IReadOnlyDictionary<string, double> ReadMetrics(int sideId)
    {
        if ((uint)sideId >= (uint)_sideCount)
            throw new ArgumentOutOfRangeException(nameof(sideId));

        var metrics = new Dictionary<string, double>(16, StringComparer.Ordinal)
        {
            ["alive_units"] = CountLivingShips(sideId),
            ["survival_time_s"] = _survivalTimeSec[sideId],
            ["eliminations"] = _eliminations[sideId],
            ["loot_collected"] = _lootCollected[sideId],
            ["raw_damage_dealt"] = _rawDamageDealt[sideId],
            ["hull_damage_taken"] = _hullDamageTaken[sideId],
            ["armor_delta_taken"] = _armorDeltaTaken[sideId],
            ["shots_hit"] = _shotsHit[sideId],
            ["remaining_armor_ratio"] = ComputeRemainingArmorRatio(sideId),
            ["heatstroke_max"] = _heatstrokeMax[sideId],
            ["storm_ticks"] = _stormTicks[sideId],
            ["forfeited"] = _forfeited[sideId] ? 1.0 : 0.0
        };
        _objective?.AppendMetrics(sideId, metrics);
        return metrics;
    }

    public IReadOnlyList<RecordedSideCommand> DrainRecordedCommands()
    {
        if (_recordedCommands.Count == 0)
            return Array.Empty<RecordedSideCommand>();
        var copy = _recordedCommands.ToArray();
        _recordedCommands.Clear();
        return copy;
    }

    public IReadOnlyList<RecordedSystemEvent> DrainSystemEvents()
    {
        if (_recordedEvents.Count == 0)
            return Array.Empty<RecordedSystemEvent>();
        var copy = _recordedEvents.ToArray();
        _recordedEvents.Clear();
        return copy;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeFixtureResources();
        _digestStream.Dispose();
        _frameStream.Dispose();
    }

    private void DisposeFixtureResources()
    {
        if (_sideDrivers != null)
        {
            for (int i = 0; i < _sideDrivers.Length; i++)
            {
                _sideDrivers[i]?.DisposeAllAdapters();
                _sideDrivers[i] = null;
            }
        }
        _passiveDrivers = null;

        if (_rxSubs != null)
        {
            _rxSubs.Dispose();
            _rxSubs = null;
        }

        if (_zone != null)
        {
            _zone.SideAgentStepHook = null;
            _zone = null;
        }

        if (_matchCache != null)
        {
            _matchCache.Dispose();
            _matchCache = null;
        }

        if (!string.IsNullOrEmpty(_matchScratchDir))
        {
            try
            {
                if (Directory.Exists(_matchScratchDir))
                    Directory.Delete(_matchScratchDir, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            _matchScratchDir = null;
        }

        _itemManager = null;
        _objective = null;
        _leagueContext = null;

        _entitySides.Clear();
        _entityOrdinals.Clear();
        _nextEntityOrdinal = 1;
        _trackedShips.Clear();
        _objectiveEntities.Clear();
        _lastAttacker.Clear();
        _pendingShotLedger.Clear();
        _pendingDeaths.Clear();
        _lastArmorSnapshots.Clear();
        _armorFinalizedOnDeath.Clear();
        _blastSeenEntities.Clear();
        _recordedCommands.Clear();
        _recordedEvents.Clear();
    }

    private void SubscribeZoneEvents()
    {
        _rxSubs.Add(_zone.ShotCommitted.Subscribe(OnShotCommitted));
        _rxSubs.Add(_zone.ShotResolved.Subscribe(OnShotResolved));
        _rxSubs.Add(_zone.BlastDetonated.Subscribe(OnBlastDetonated));
        _rxSubs.Add(_zone.CargoGained.Subscribe(OnCargoGained));
    }

    private void OnShotCommitted(ShotOutcome outcome)
    {
        if (outcome == null) return;
        int sourceSide = outcome.Source != null && _entitySides.TryGetValue(outcome.Source, out int s) ? s : -1;
        bool hasShot = _zone.TryGetShot(outcome.ShotId, out PendingShot pending);
        float damage = hasShot ? pending.Damage : 0f;
        bool isFused = hasShot && pending.Fuse != null;
        _pendingShotLedger[outcome.ShotId] = new PendingShotRecord(sourceSide, damage, isFused);
    }

    private void OnShotResolved(ShotOutcome outcome)
    {
        if (outcome == null) return;

        bool hadLedger = _pendingShotLedger.TryGetValue(outcome.ShotId, out PendingShotRecord ledger);
        _pendingShotLedger.Remove(outcome.ShotId);

        if (outcome.Result == ShotResult.Hit &&
            outcome.Source != null &&
            _entitySides.TryGetValue(outcome.Source, out int hitSide) &&
            !ReferenceEquals(outcome.Target, outcome.Source))
        {
            _shotsHit[hitSide]++;
        }

        if (!hadLedger || ledger.IsFused || outcome.Result != ShotResult.Hit)
            return;

        if (outcome.Target == null || !_entitySides.TryGetValue(outcome.Target, out int victimSide))
            return;

        if (ledger.SourceSide >= 0 && ledger.SourceSide != victimSide)
        {
            _rawDamageDealt[ledger.SourceSide] += ledger.Damage;
            _lastAttacker[outcome.Target] = ledger.SourceSide;
            ResolvePendingDeathForVictim(outcome.Target, ledger.SourceSide);
        }
        else
        {
            _lastAttacker[outcome.Target] = -1;
            ResolvePendingDeathForVictim(outcome.Target, -1);
        }
    }

    private void OnBlastDetonated(BlastDetonation det)
    {
        if (det.AffectedEntities == null || det.AffectedEntities.Count == 0)
            return;

        int sourceSide = det.Source != null && _entitySides.TryGetValue(det.Source, out int s) ? s : -1;
        _blastSeenEntities.Clear();

        for (int i = 0; i < det.AffectedEntities.Count; i++)
        {
            var victim = det.AffectedEntities[i];
            if (victim == null || !_blastSeenEntities.Add(victim))
                continue;
            if (!_entitySides.TryGetValue(victim, out int victimSide))
                continue;

            if (det.Source != null && sourceSide >= 0 && sourceSide != victimSide)
            {
                _rawDamageDealt[sourceSide] += det.Damage;
                _lastAttacker[victim] = sourceSide;
                ResolvePendingDeathForVictim(victim, sourceSide);
            }
            else
            {
                // Neutral mine (Source == null) or same-side/self blast clears last attacker and credits 0.
                _lastAttacker[victim] = -1;
                ResolvePendingDeathForVictim(victim, -1);
            }
        }
    }

    private void OnCargoGained(CargoGain gain)
    {
        if (gain.Kind != GainKind.Collected || gain.Taker == null)
            return;
        if (_entitySides.TryGetValue(gain.Taker, out int sideId))
            _lootCollected[sideId] += gain.Stored;
    }

    private void ResolvePendingDeathForVictim(Entity victim, int creditSide)
    {
        for (int i = _pendingDeaths.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(_pendingDeaths[i].Victim, victim))
                continue;

            var cause = _pendingDeaths[i].Cause;
            _pendingDeaths.RemoveAt(i);

            if (creditSide >= 0 && cause != CauseOfDeath.Heatstroke && cause != CauseOfDeath.Hypothermia)
                _eliminations[creditSide]++;

            _lastAttacker[victim] = -1;
        }
    }

    private void FlushRemainingPendingDeaths()
    {
        for (int i = 0; i < _pendingDeaths.Count; i++)
        {
            var rec = _pendingDeaths[i];
            if (rec.Cause == CauseOfDeath.Heatstroke || rec.Cause == CauseOfDeath.Hypothermia)
            {
                _lastAttacker[rec.Victim] = -1;
                continue;
            }

            if (_lastAttacker.TryGetValue(rec.Victim, out int attackerSide) &&
                attackerSide >= 0 &&
                _entitySides.TryGetValue(rec.Victim, out int victimSide) &&
                attackerSide != victimSide)
            {
                _eliminations[attackerSide]++;
            }
            _lastAttacker[rec.Victim] = -1;
        }
        _pendingDeaths.Clear();
    }

    private void RegisterSideShip(int sideId, Ship ship)
    {
        if ((uint)sideId >= (uint)_sideCount) throw new ArgumentOutOfRangeException(nameof(sideId));
        if (ship == null) throw new ArgumentNullException(nameof(ship));
        if (_objectiveEntities.ContainsKey(ship))
            throw new InvalidOperationException("Objective entity cannot be registered as a side ship.");

        if (!_zone.Entities.Contains(ship))
        {
            ship.Faction = _sideFactions[sideId];
            _zone.Admit(ship, piloted: false);
        }
        else if (!ReferenceEquals(ship.Faction, _sideFactions[sideId]))
        {
            _zone.RebindSide(ship, _sideFactions[sideId]);
        }

        TrackShipForSide(sideId, ship);
    }

    private void AssignShipToSide(int sideId, Ship ship)
    {
        if ((uint)sideId >= (uint)_sideCount) throw new ArgumentOutOfRangeException(nameof(sideId));
        if (ship == null) throw new ArgumentNullException(nameof(ship));
        if (_objectiveEntities.ContainsKey(ship))
            throw new InvalidOperationException("Objective entity cannot be assigned as a side ship.");

        _zone.RebindSide(ship, _sideFactions[sideId]);
        TrackShipForSide(sideId, ship);
    }

    private void RegisterObjectiveEntity(int ownerSideId, Entity entity)
    {
        if ((uint)ownerSideId >= (uint)_sideCount)
            throw new ArgumentOutOfRangeException(nameof(ownerSideId));
        if (entity == null)
            throw new ArgumentNullException(nameof(entity));
        if (!_zone.Entities.Contains(entity))
            throw new InvalidOperationException("Objective entity must be admitted to the Zone before registration.");
        if (entity is Ship ship && _trackedShips.Contains(ship))
            throw new InvalidOperationException("Tracked side ship cannot be registered as an objective entity.");
        if (_objectiveEntities.TryGetValue(entity, out int prevOwner) && prevOwner != ownerSideId)
            throw new InvalidOperationException($"Objective entity is already registered to side {prevOwner}.");

        _objectiveEntities[entity] = ownerSideId;
        _entitySides[entity] = ownerSideId;
        RegisterEntityOrdinalCore(entity);
    }

    private int RegisterEntityOrdinalCore(Entity entity)
    {
        if (entity == null) return 0;
        if (!_entityOrdinals.TryGetValue(entity, out int ord))
        {
            ord = _nextEntityOrdinal++;
            _entityOrdinals[entity] = ord;
        }
        return ord;
    }

    private void TrackShipForSide(int sideId, Ship ship)
    {
        if (_objectiveEntities.ContainsKey(ship))
            throw new InvalidOperationException("Objective entity cannot be tracked as a side ship.");

        bool wasPreviouslyAssigned = _entitySides.TryGetValue(ship, out int prevSide);
        if (wasPreviouslyAssigned && prevSide != sideId)
            _sideShips[prevSide].Remove(ship);

        if (!_sideShips[sideId].Contains(ship))
            _sideShips[sideId].Add(ship);

        _entitySides[ship] = sideId;
        RegisterEntityOrdinalCore(ship);

        if (_trackedShips.Add(ship))
        {
            _lastAttacker[ship] = -1;
            _initialSideMaxArmor[sideId] += ComputeEntityMaxArmor(ship);
            _lastArmorSnapshots[ship] = CaptureArmorCells(ship);

            _rxSubs.Add(ship.HullDamage.Subscribe(dmg =>
            {
                if (_entitySides.TryGetValue(ship, out int s))
                    _hullDamageTaken[s] += dmg;
            }));
            _rxSubs.Add(ship.Death.Subscribe(cause => _pendingDeaths.Add(new PendingDeathRecord(ship, cause))));
        }
        else if (wasPreviouslyAssigned && prevSide != sideId)
        {
            double shipMaxArmor = ComputeEntityMaxArmor(ship);
            _initialSideMaxArmor[prevSide] = Math.Max(0.0, _initialSideMaxArmor[prevSide] - shipMaxArmor);
            _initialSideMaxArmor[sideId] += shipMaxArmor;
        }
    }

    private void OnSideAgentStep(object sideKey, Action stepAction)
    {
        if (!_factionToSideId.TryGetValue(sideKey, out int sideId))
        {
            stepAction();
            return;
        }

        if (_forfeited[sideId])
        {
            stepAction();
            return;
        }

        if (_currentMeter != null)
        {
            _currentMeter.Measure(sideId, () =>
            {
                stepAction();
                return 0;
            });
        }
        else
        {
            stepAction();
        }
    }

    private void EmitSideCommandFrames()
    {
        for (int s = 0; s < _sideCount; s++)
        {
            if (_forfeited[s]) continue;

            var living = GetLivingShipsSnapshot(s);
            if (living.Length == 0) continue;

            Array.Sort(living, (a, b) => _entityOrdinals[a].CompareTo(_entityOrdinals[b]));

            _frameStream.SetLength(0);
            using (var w = new BinaryWriter(_frameStream, new UTF8Encoding(false), leaveOpen: true))
            {
                w.Write("aetheria.tactical.cmd.v1");
                w.Write(s);
                w.Write(living.Length);

                if (_isMinionSide[s])
                {
                    for (int i = 0; i < living.Length; i++)
                    {
                        var ship = living[i];
                        w.Write(_entityOrdinals[ship]);
                        w.Write((byte)1);
                        WriteFloat2(w, ship.MovementDirection);
                        w.Write(ship.Turn);
                        WriteFloat3(w, ship.Aim);
                        w.Write(ship.TractorCommand);
                        int targetOrd = ship.Target.Value.Entity != null &&
                                        _entityOrdinals.TryGetValue(ship.Target.Value.Entity, out int to)
                            ? to
                            : 0;
                        w.Write(targetOrd);
                    }
                }
                else
                {
                    var intents = _lastExecutedIntents[s];
                    for (int i = 0; i < living.Length; i++)
                    {
                        int ord = _entityOrdinals[living[i]];
                        w.Write(ord);

                        bool found = false;
                        for (int k = 0; k < intents.Count; k++)
                        {
                            if (intents[k].ActorOrdinal != ord) continue;
                            var rec = intents[k];
                            found = true;
                            w.Write((byte)0);
                            w.Write((byte)rec.Intent.Kind);
                            w.Write(rec.TargetOrdinal);
                            w.Write(rec.Intent.TargetPosition.X);
                            w.Write(rec.Intent.TargetPosition.Y);
                            w.Write(rec.Intent.TargetPosition.Z);
                            w.Write(rec.Intent.SecondaryPosition.X);
                            w.Write(rec.Intent.SecondaryPosition.Y);
                            w.Write(rec.Intent.SecondaryPosition.Z);
                            ulong affRaw = rec.Intent.Affordance.IsValid
                                ? (((ulong)rec.Intent.Affordance.OntologyId << 32)
                                   | ((ulong)rec.Intent.Affordance.ArchetypeId << 16)
                                   | rec.Intent.Affordance.AffordanceIndex)
                                : 0UL;
                            w.Write(affRaw);
                            w.Write((byte)rec.Intent.FirePolicy);
                            w.Write((uint)rec.Intent.LootFilter);
                            w.Write(rec.Intent.SpeedScale);
                            w.Write(unchecked((int)rec.Intent.ReasonCode));
                            if (rec.Intent.Kind == TacticalIntentKind.RawOverride)
                            {
                                var raw = rec.Intent.RawInput;
                                w.Write(raw.MoveAxis.X);
                                w.Write(raw.MoveAxis.Y);
                                w.Write(raw.MoveAxis.Z);
                                w.Write(raw.HasAimDirection);
                                w.Write(raw.AimDirection.X);
                                w.Write(raw.AimDirection.Y);
                                w.Write(raw.AimDirection.Z);
                                w.Write(raw.PrimaryFire);
                                w.Write(raw.SecondaryFire);
                                w.Write(raw.ActionMask);
                            }
                            break;
                        }

                        if (!found)
                            w.Write((byte)2);
                    }
                }

                w.Flush();
            }

            _recordedCommands.Add(new RecordedSideCommand(s, _frameStream.ToArray()));
        }
    }

    private void EmitSystemEvent(RecordedSystemEventKind kind, Action<BinaryWriter> writePayload)
    {
        _frameStream.SetLength(0);
        using (var w = new BinaryWriter(_frameStream, new UTF8Encoding(false), leaveOpen: true))
        {
            writePayload(w);
            w.Flush();
        }
        _recordedEvents.Add(new RecordedSystemEvent(_tickCount, kind, _frameStream.ToArray()));
    }

    private int ResolveTargetOrdinal(AetheriaEinheriAdapter adapter, ulong targetHandle)
    {
        if (targetHandle == 0) return 0;

        foreach (var kvp in _entityOrdinals)
        {
            var entity = kvp.Key;
            if (adapter.TryGetContactHandle(PilotView.Handle(entity), out ulong ch) && ch == targetHandle)
                return kvp.Value;
            if (adapter.TryGetHandle(entity, out ulong oh) && oh == targetHandle)
                return kvp.Value;
        }
        return 0;
    }

    private int CountLivingShips(int sideId)
    {
        var ships = _sideShips[sideId];
        int count = 0;
        for (int i = 0; i < ships.Count; i++)
        {
            if (_zone.Entities.Contains(ships[i]))
                count++;
        }
        return count;
    }

    private Ship[] GetLivingShipsSnapshot(int sideId)
    {
        var ships = _sideShips[sideId];
        var list = new List<Ship>(ships.Count);
        for (int i = 0; i < ships.Count; i++)
        {
            if (_zone.Entities.Contains(ships[i]))
                list.Add(ships[i]);
        }
        return list.ToArray();
    }

    private double ComputeRemainingArmorRatio(int sideId)
    {
        double maxTotal = _initialSideMaxArmor[sideId];
        if (maxTotal <= 0.0) return 1.0;

        double current = 0.0;
        var ships = _sideShips[sideId];
        for (int i = 0; i < ships.Count; i++)
        {
            if (_zone.Entities.Contains(ships[i]))
                current += ComputeEntityCurrentArmor(ships[i]);
        }

        double ratio = current / maxTotal;
        if (ratio < 0.0) return 0.0;
        if (ratio > 1.0) return 1.0;
        return ratio;
    }

    internal static double ComputeEntityMaxArmor(Entity entity)
    {
        if (entity?.Parts == null) return 0.0;
        double sum = 0.0;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.MaxOuterArmor != null)
            {
                int w = part.MaxOuterArmor.GetLength(0);
                int h = part.MaxOuterArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        sum += Math.Max(0f, part.MaxOuterArmor[x, y]);
            }
            if (part.IsTwoSided && part.MaxInnerArmor != null)
            {
                int w = part.MaxInnerArmor.GetLength(0);
                int h = part.MaxInnerArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        sum += Math.Max(0f, part.MaxInnerArmor[x, y]);
            }
        }
        return sum;
    }

    internal static double ComputeEntityCurrentArmor(Entity entity)
    {
        if (entity?.Parts == null) return 0.0;
        double sum = 0.0;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.OuterArmor != null)
            {
                int w = part.OuterArmor.GetLength(0);
                int h = part.OuterArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        sum += Math.Max(0f, part.OuterArmor[x, y]);
            }
            if (part.IsTwoSided && part.InnerArmor != null)
            {
                int w = part.InnerArmor.GetLength(0);
                int h = part.InnerArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        sum += Math.Max(0f, part.InnerArmor[x, y]);
            }
        }
        return sum;
    }

    private static float[] CaptureArmorCells(Entity entity)
    {
        if (entity?.Parts == null) return Array.Empty<float>();
        int count = 0;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.OuterArmor != null)
                count += part.OuterArmor.GetLength(0) * part.OuterArmor.GetLength(1);
            if (part.IsTwoSided && part.InnerArmor != null)
                count += part.InnerArmor.GetLength(0) * part.InnerArmor.GetLength(1);
        }

        var cells = new float[count];
        int idx = 0;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.OuterArmor != null)
            {
                int w = part.OuterArmor.GetLength(0);
                int h = part.OuterArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        cells[idx++] = Math.Max(0f, part.OuterArmor[x, y]);
            }
            if (part.IsTwoSided && part.InnerArmor != null)
            {
                int w = part.InnerArmor.GetLength(0);
                int h = part.InnerArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        cells[idx++] = Math.Max(0f, part.InnerArmor[x, y]);
            }
        }
        return cells;
    }

    private static double DiffAndUpdateArmorSnapshot(Entity entity, float[] prevCells)
    {
        if (entity?.Parts == null || prevCells.Length == 0) return 0.0;
        double delta = 0.0;
        int idx = 0;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var part = entity.Parts[p];
            if (part.OuterArmor != null)
            {
                int w = part.OuterArmor.GetLength(0);
                int h = part.OuterArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                    {
                        float curr = Math.Max(0f, part.OuterArmor[x, y]);
                        if (prevCells[idx] > curr)
                            delta += prevCells[idx] - curr;
                        prevCells[idx++] = curr;
                    }
            }
            if (part.IsTwoSided && part.InnerArmor != null)
            {
                int w = part.InnerArmor.GetLength(0);
                int h = part.InnerArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                    {
                        float curr = Math.Max(0f, part.InnerArmor[x, y]);
                        if (prevCells[idx] > curr)
                            delta += prevCells[idx] - curr;
                        prevCells[idx++] = curr;
                    }
            }
        }
        return delta;
    }

    private static void WritePartTemperatures(BinaryWriter w, Entity entity)
    {
        if (entity?.Parts == null)
        {
            w.Write(0);
            return;
        }
        w.Write(entity.Parts.Length);
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            var grid = entity.Parts[p].Temperature;
            if (grid == null)
            {
                w.Write(0);
                w.Write(0);
                continue;
            }
            int gx = grid.GetLength(0);
            int gy = grid.GetLength(1);
            w.Write(gx);
            w.Write(gy);
            for (int x = 0; x < gx; x++)
                for (int y = 0; y < gy; y++)
                    w.Write(grid[x, y]);
        }
    }

    private static int ComputeCargoUnits(Entity entity)
    {
        if (entity?.CargoBays == null) return 0;
        int total = 0;
        for (int b = 0; b < entity.CargoBays.Count; b++)
        {
            var bay = entity.CargoBays[b];
            foreach (var item in bay.Cargo.Keys)
                total += item is ICommodityStack stack ? stack.Quantity : 1;
        }
        return total;
    }

    private static void WriteFloat2(BinaryWriter w, float2 v)
    {
        w.Write(v.x);
        w.Write(v.y);
    }

    private static void WriteFloat3(BinaryWriter w, float3 v)
    {
        w.Write(v.x);
        w.Write(v.y);
        w.Write(v.z);
    }

    private static uint DeriveArenaSeed(MatchFixture fixture)
    {
        string payload = $"{fixture.Seed}|{fixture.ScenarioId}|{fixture.VariantTag}";
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        uint seed = BinaryPrimitives.ReadUInt32LittleEndian(digest);
        return seed != 0u ? seed : ZeroSeedFallback;
    }

    private sealed class TacticalArenaScenario : Scenario
    {
        private readonly uint _seed;

        public TacticalArenaScenario(uint seed) => _seed = seed != 0u ? seed : ZeroSeedFallback;

        public override string Name => "Aetheria Tactical Arena";
        public override string Id => "aetheria-tactical-arena";
        public override string Brief => "Headless Valhalla tactical arena.";
        public override uint Seed => _seed;
        public override bool Ambient => false;
        public override bool Saved => false;
        public override bool HasEntrancePreference => false;

        public override Galaxy Generate(GalaxyStage stage)
        {
            var galaxy = stage.Cast(DemoTerminus.Cast);
            galaxy.PlaceGate(galaxy.ResolveFaction(DemoTerminus.Cast.AntagonistFaction));
            return galaxy;
        }

        public override void Stage(ScenarioStage stage) { }
    }

    private sealed class EinheriSideDriver : IZoneSideDriver
    {
        private readonly AetheriaTacticalHost _host;
        private readonly int _sideId;
        private readonly PilotView _view;
        private readonly IEinherjarBrain _brain;
        private readonly List<RecordedUnitIntent> _recordedIntents;
        private readonly List<UnitEntry> _units = new List<UnitEntry>();

        private sealed class UnitEntry
        {
            public readonly Ship Ship;
            public readonly AetheriaEinheriAdapter Adapter;
            public readonly int Ordinal;

            public UnitEntry(Ship ship, AetheriaEinheriAdapter adapter, int ordinal)
            {
                Ship = ship;
                Adapter = adapter;
                Ordinal = ordinal;
            }
        }

        public object SideKey { get; }
        public bool IsEmpty => _units.Count == 0;

        public EinheriSideDriver(
            AetheriaTacticalHost host,
            int sideId,
            object sideKey,
            PilotView view,
            IEinherjarBrain brain,
            List<RecordedUnitIntent> recordedIntents)
        {
            _host = host;
            _sideId = sideId;
            SideKey = sideKey;
            _view = view;
            _brain = brain;
            _recordedIntents = recordedIntents;
        }

        public void AddUnit(Ship ship, AetheriaEinheriAdapter adapter, int ordinal)
        {
            _units.Add(new UnitEntry(ship, adapter, ordinal));
            _units.Sort((a, b) => a.Ordinal.CompareTo(b.Ordinal));
        }

        public void Step(float deltaTime)
        {
            _recordedIntents.Clear();
            for (int i = 0; i < _units.Count; i++)
            {
                var unit = _units[i];
                if (!_host._zone.Entities.Contains(unit.Ship))
                    continue;

                var obs = unit.Adapter.Observe();
                var intent = _brain.Decide(in obs);
                var sanitized = SanitizeBotIntent(in intent, unit.Ship, out bool clearTurnBeforeExecute);
                if (clearTurnBeforeExecute)
                    unit.Ship.Command.Turn = TurnCommand.OfRate(0f);
                unit.Adapter.Execute(in sanitized);
                int targetOrd = _host.ResolveTargetOrdinal(unit.Adapter, intent.TargetHandle);
                _recordedIntents.Add(new RecordedUnitIntent(unit.Ordinal, intent, targetOrd));
            }
        }

        private const float MaxSafeGoalCoordinate = 1_000_000f;

        private static TacticalIntent SanitizeBotIntent(in TacticalIntent intent, Ship ship, out bool clearTurnBeforeExecute)
        {
            clearTurnBeforeExecute = false;
            var shipPos = ship.Position;
            var targetPos = SanitizeWorldCoordinate(intent.TargetPosition, shipPos);
            var secondaryPos = SanitizeWorldCoordinate(intent.SecondaryPosition, shipPos);
            var desiredRange = float.IsFinite(intent.DesiredRange) && intent.DesiredRange >= 0f
                ? Math.Min(intent.DesiredRange, MaxSafeGoalCoordinate)
                : 0f;
            var speedScale = float.IsFinite(intent.SpeedScale)
                ? Math.Clamp(intent.SpeedScale, 0f, 1f)
                : 1f;

            var raw = intent.RawInput;
            if (intent.Kind == TacticalIntentKind.RawOverride)
            {
                var mx = float.IsFinite(raw.MoveAxis.X) ? Math.Clamp(raw.MoveAxis.X, -1f, 1f) : 0f;
                var my = float.IsFinite(raw.MoveAxis.Y) ? Math.Clamp(raw.MoveAxis.Y, -1f, 1f) : 0f;
                var mz = float.IsFinite(raw.MoveAxis.Z) ? Math.Clamp(raw.MoveAxis.Z, -1f, 1f) : 0f;

                var hasValidPlanarAim = false;
                var safeAim = System.Numerics.Vector3.Zero;
                if (raw.HasAimDirection &&
                    float.IsFinite(raw.AimDirection.X) &&
                    float.IsFinite(raw.AimDirection.Y) &&
                    float.IsFinite(raw.AimDirection.Z))
                {
                    var ax = (double)raw.AimDirection.X;
                    var az = (double)raw.AimDirection.Z;
                    var planarLenSq = ax * ax + az * az;
                    if (double.IsFinite(planarLenSq) && planarLenSq >= 1e-12)
                    {
                        var planarLen = Math.Sqrt(planarLenSq);
                        safeAim = new System.Numerics.Vector3((float)(ax / planarLen), 0f, (float)(az / planarLen));
                        hasValidPlanarAim = true;
                    }
                }

                if (!hasValidPlanarAim)
                    clearTurnBeforeExecute = true;

                var primaryFire = float.IsFinite(raw.PrimaryFire) ? Math.Clamp(raw.PrimaryFire, 0f, 1f) : 0f;
                var secondaryFire = float.IsFinite(raw.SecondaryFire) ? Math.Clamp(raw.SecondaryFire, 0f, 1f) : 0f;
                raw = new EinheriRawInput(
                    moveAxis: new System.Numerics.Vector3(mx, my, mz),
                    aimDirection: safeAim,
                    primaryFire: primaryFire,
                    secondaryFire: secondaryFire,
                    actionMask: raw.ActionMask,
                    hasAimDirection: hasValidPlanarAim);
            }

            return new TacticalIntent(
                kind: intent.Kind,
                targetHandle: intent.TargetHandle,
                targetPosition: targetPos,
                secondaryPosition: secondaryPos,
                desiredRange: desiredRange,
                speedScale: speedScale,
                firePolicy: intent.FirePolicy,
                lootFilter: intent.LootFilter,
                rawInput: raw,
                affordance: intent.Affordance,
                reasonCode: intent.ReasonCode);
        }

        private static System.Numerics.Vector3 SanitizeWorldCoordinate(System.Numerics.Vector3 pos, float3 shipPos)
        {
            if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z))
                return pos;

            var maxAbs = Math.Max(Math.Abs(pos.X), Math.Max(Math.Abs(pos.Y), Math.Abs(pos.Z)));
            if (maxAbs <= MaxSafeGoalCoordinate)
                return pos;

            // Project huge finite coordinates (e.g. 3.4e38f) in double precision onto a bounded world point
            // along the same planar direction so downstream float32 subtraction/length cannot overflow to Inf/NaN.
            var dx = (double)pos.X - shipPos.x;
            var dz = (double)pos.Z - shipPos.z;
            var dist = Math.Sqrt(dx * dx + dz * dz);
            var safeY = Math.Clamp(pos.Y, -MaxSafeGoalCoordinate, MaxSafeGoalCoordinate);
            if (!double.IsFinite(dist) || !(dist > 1e-6))
                return new System.Numerics.Vector3(shipPos.x, safeY, shipPos.z);

            var clampedDist = Math.Min(dist, MaxSafeGoalCoordinate);
            return new System.Numerics.Vector3(
                (float)(shipPos.x + (dx / dist) * clampedDist),
                safeY,
                (float)(shipPos.z + (dz / dist) * clampedDist));
        }

        public void OnShipRemoved(Ship ship)
        {
            _view.Remove(ship);
            for (int i = _units.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_units[i].Ship, ship))
                {
                    _units[i].Adapter.Dispose();
                    _units.RemoveAt(i);
                }
            }
        }

        public AetheriaEinheriAdapter GetPrimaryAdapter() => _units.Count > 0 ? _units[0].Adapter : null;

        public AetheriaEinheriAdapter GetUnitAdapter(int unitIndex) =>
            (uint)unitIndex < (uint)_units.Count ? _units[unitIndex].Adapter : null;

        public AetheriaEinheriAdapter GetAdapterForShip(Ship ship)
        {
            if (ship == null)
                return null;
            for (int i = 0; i < _units.Count; i++)
            {
                if (ReferenceEquals(_units[i].Ship, ship))
                    return _units[i].Adapter;
            }
            return null;
        }

        public void DisposeAllAdapters()
        {
            for (int i = 0; i < _units.Count; i++)
                _units[i].Adapter.Dispose();
            _units.Clear();
        }
    }

    private sealed class PassiveHoldSideDriver : IZoneSideDriver
    {
        private readonly List<Ship> _ships = new List<Ship>();

        public object SideKey { get; }
        public bool IsEmpty => _ships.Count == 0;

        public PassiveHoldSideDriver(object sideKey) => SideKey = sideKey;

        public void AddShip(Ship ship)
        {
            if (!_ships.Contains(ship))
                _ships.Add(ship);
        }

        public void Step(float deltaTime)
        {
            for (int i = 0; i < _ships.Count; i++)
            {
                var ship = _ships[i];
                ship.Command.Movement = float2.zero;
                ship.Command.Turn = TurnCommand.OfRate(0f);
                ship.Command.Tractor = 0f;
                foreach (var weapon in ship.Weapons)
                    ship.Command.Release(weapon);
            }
        }

        public void OnShipRemoved(Ship ship) => _ships.Remove(ship);
    }
}
