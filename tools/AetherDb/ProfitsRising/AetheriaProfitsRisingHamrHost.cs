using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Hamr;
using GameCult.Njordr;
using GameCult.Valhalla;
using UniRx;
using Al = Aetheria.Aetherlight;
using Alw = Aetheria.Aetherlight.Weaver;

// Pure IMultiSeatHamrHost running ONE unified AetheriaNjordrWorld with multi-zone warm residency,
// native Einherjar Minions, physical faction ships, and mixed Strategic/Tactical Hamr seats.
public sealed class AetheriaProfitsRisingHamrHost : IMultiSeatHamrHost, IDisposable
{
    internal sealed class ReferenceIdentityComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceIdentityComparer Instance = new ReferenceIdentityComparer();
        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }

    internal static readonly JsonSerializerOptions AsciiJsonOptions = new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.Default,
        WriteIndented = false
    };

    private sealed class ZoneRxBundle : IDisposable
    {
        public readonly CompositeDisposable ZoneSubs = new CompositeDisposable();
        public readonly Dictionary<Entity, CompositeDisposable> EntitySubs =
            new Dictionary<Entity, CompositeDisposable>(ReferenceIdentityComparer.Instance);

        public void Dispose()
        {
            foreach (CompositeDisposable sub in EntitySubs.Values)
            {
                sub.Dispose();
            }
            EntitySubs.Clear();
            ZoneSubs.Dispose();
        }
    }

    private readonly string _root;
    private readonly ProfitsRisingHostOptions _options;
    private readonly string _scratchDir;
    private readonly string _composedCatalogPath;
    private readonly string _runCcPath;

    private readonly AetheriaNjordrWorld _world;
    private readonly Al.AetherlightRunHost _runHost;
    private readonly AetherlightTickBridge _bridge;
    private readonly NjordrTickDriver _driver;

    private readonly List<IHamrSeat> _seats = new List<IHamrSeat>();
    private readonly Dictionary<int, ProfitsRisingStrategicSeat> _strategicSeatByTeam = new Dictionary<int, ProfitsRisingStrategicSeat>();
    private readonly List<ProfitsRisingTacticalSeat> _tacticalSeats = new List<ProfitsRisingTacticalSeat>();
    private readonly Dictionary<string, ProfitsRisingTacticalSeat> _tacticalSeatById =
        new Dictionary<string, ProfitsRisingTacticalSeat>(StringComparer.Ordinal);
    private readonly Dictionary<OfficeKey, IStrategicBrain> _aiOfficeBrains = new Dictionary<OfficeKey, IStrategicBrain>();
    private readonly Dictionary<OfficeKey, IStrategicBrain> _stepBrainsScratch = new Dictionary<OfficeKey, IStrategicBrain>();

    private readonly Dictionary<Ship, string> _shipToId = new Dictionary<Ship, string>(ReferenceIdentityComparer.Instance);
    private readonly Dictionary<string, Ship> _idToShip = new Dictionary<string, Ship>(StringComparer.Ordinal);
    private readonly HashSet<Entity> _deadEntities = new HashSet<Entity>(ReferenceIdentityComparer.Instance);
    private readonly HashSet<Ship> _deadShips = new HashSet<Ship>(ReferenceIdentityComparer.Instance);
    private readonly Dictionary<int, ZoneRxBundle> _zoneRxBundles = new Dictionary<int, ZoneRxBundle>();
    private readonly Dictionary<Entity, Entity> _lastAttackerByEntity =
        new Dictionary<Entity, Entity>(ReferenceIdentityComparer.Instance);
    private readonly List<IncidentCorrelation> _incidentCorrelations = new List<IncidentCorrelation>();
    private readonly Dictionary<Al.EntityId, (Entity Subject, Faction Claimed, Faction TrueFaction)> _verifiedMismatchFacts =
        new Dictionary<Al.EntityId, (Entity, Faction, Faction)>();
    private readonly List<OpenBountyEntry> _openBounties = new List<OpenBountyEntry>();
    private readonly List<OpenBountyEntry> _pendingBounties = new List<OpenBountyEntry>();
    private readonly HashSet<(Faction AttributedFaction, Entity Victim, long EconomyMinute)> _coalescedHitIncidents =
        new HashSet<(Faction AttributedFaction, Entity Victim, long EconomyMinute)>();
    private long _coalescedHitMinute = long.MinValue;
    private IReadOnlyList<DeniedOrder> _lastDeniedOrders = Array.Empty<DeniedOrder>();

    internal sealed class OpenBountyEntry
    {
        public OrderId? OrderId;
        public CommitmentKey CommitmentKey;
        public int IssuerTeamId;
        public int TargetTeamId;
        public long EscrowReward;
        public long DueAtMinute;
        public long SubmittedAtMinute;
        public string Note;
        public Al.EntityId FactId;
    }

    private sealed class IncidentCorrelation
    {
        public string IncidentId;
        public Entity Attacker;
        public Faction VictimFaction;
        public Faction AttributedFaction;
    }

    private long _nextShipId = 1L;
    private long _nextDirectiveId = 1L;
    private long _nextIncidentSeq = 1L;
    private long _nextScandalSeq = 1L;
    private long _lastEconomyMinute;
    private uint _tickIndex;
    private bool _isPaused = true;
    private bool _disposed;

    public IReadOnlyList<IHamrSeat> Seats => _seats;
    public SmartObjectOntology Ontology => AetheriaSmartObjects.Ontology;
    public bool IsPaused => _isPaused;
    public bool ExitRequested { get; private set; }
    public int ExitCode { get; private set; }
    public bool MatchEnded { get; private set; }
    public int? WinnerTeamId { get; private set; }
    public uint TickIndex => _tickIndex;

    public AetheriaNjordrWorld World => _world;
    public Al.AetherlightRunHost RunHost => _runHost;
    public AetherlightTickBridge Bridge => _bridge;
    public NjordrTickDriver Driver => _driver;
    public ProfitsRisingHostOptions Options => _options;

    public AetheriaProfitsRisingHamrHost(string root, ProfitsRisingHostOptions options)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("Root cannot be null or whitespace.", nameof(root));
        _root = root;
        _options = options ?? throw new ArgumentNullException(nameof(options));

        _scratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aetheria-pr-hamr-" + Guid.NewGuid().ToString("N"))).FullName;

        try
        {
            _composedCatalogPath = AetherDb.ComposeBooted(_root, _scratchDir);
            _runCcPath = Path.Combine(_scratchDir, "run.cc");

            var sides = new SideSpec[_options.TeamCount];
            var bots = new string[_options.TeamCount];
            for (int s = 0; s < _options.TeamCount; s++)
            {
                sides[s] = new SideSpec("contender", 1);
                bots[s] = $"team-{s}";
            }

            var fixture = new MatchFixture(
                fixtureIndex: 0,
                scenarioId: _options.ScenarioId,
                seed: _options.Seed,
                variantTag: "profits-rising",
                sides: sides,
                sideBotIds: bots);

            ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);
            long horizonMinutes = Math.Max(1L, (long)Math.Ceiling(_options.MaxSimSeconds / RegionClock.Span));
            var matchRules = new NjordrMatchRules(horizonMinutes, 0.75);
            AuthoredSettings authored = AuthoredSettings.Load(_root);
            string startingHull = AetheriaNjordrWorld.ReadStartingHullName(_root);

            _world = new AetheriaNjordrWorld(
                root: _root,
                composedCatalogPath: _composedCatalogPath,
                runPath: _runCcPath,
                fixture: fixture,
                rootSeed: rootSeed,
                authored: authored,
                startingHull: startingHull,
                matchRules: matchRules,
                gateConfig: AetheriaGateConfig.Closed,
                activeZoneIndex: null,
                trackEntranceAsActiveZone: false,
                fallbackBuildBills: _options.FallbackBuildBills,
                initialWarmZoneIndices: null,
                warmZonePolicy: _options.WarmZonePolicy,
                keepAutonomousHaulers: true,
                seedRegionLegs: true,
                allowInstantHaulOrders: false);

            _world.Galaxy.SeedStandings(_world.Cache);

            if (!NarrativeCiCommand.EnsureNativeResolverRegistered(_root, out string nativeErr))
                throw new InvalidOperationException(nativeErr);

            var voicesByImportKey = NarrativeCiCommand.BuildFactionVoicesByImportKey(_world);
            _runHost = Al.AetherlightRunHost.CreateForRun(
                _world.Cache,
                _world.Galaxy,
                owner: new Al.PrincipalId("profits-rising@aetheria.local"),
                title: $"ProfitsRising Seed {_options.Seed}",
                defaultImportKeyVoices: voicesByImportKey,
                storylets: Alw.StarterStorylets.CreateDefault(),
                extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());

            _bridge = AetherlightTickBridge.AttachToRunHost(
                _runHost,
                _world,
                NarrativeCiCommand.VoiceForFaction);

            _driver = new NjordrTickDriver(_world, _bridge, rootSeed, TickMinutes.OneMinute, matchRules);

            RegisterExistingShipsInDeterministicOrder();

            // Subscribe warm-zone lifecycle and cross-zone ship transfer hooks BEFORE any initial pins.
            _world.WarmZones.ZoneWarmed += OnZoneWarmed;
            _world.WarmZones.ZoneCooled += OnZoneCooled;
            _world.Galaxy.ShipTransferred += OnShipTransferred;

            // Construct seats in deterministic registration order.
            uint nextActorId = 1u;
            for (int i = 0; i < _options.SeatSpecs.Count; i++)
            {
                ProfitsRisingSeatSpec spec = _options.SeatSpecs[i];
                if (spec.Role == ProfitsRisingSeatRole.Strategic)
                {
                    var seat = new ProfitsRisingStrategicSeat(this, spec, nextActorId++);
                    _seats.Add(seat);
                    _strategicSeatByTeam[spec.TeamId] = seat;
                }
                else
                {
                    var seat = new ProfitsRisingTacticalSeat(this, spec, nextActorId++);
                    _seats.Add(seat);
                    _tacticalSeats.Add(seat);
                    _tacticalSeatById[spec.SeatId] = seat;
                }
            }

            // Build AI strategic brains for teams that do not have a human/agent Strategic seat.
            InitializeAiStrategicBrains();

            // Bind initial ships to Tactical seats deterministically per team.
            BindInitialTacticalSeats();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void RegisterExistingShipsInDeterministicOrder()
    {
        for (int z = 0; z < _world.Galaxy.Zones.Length; z++)
        {
            Zone zone = _world.Galaxy.Zones[z].Contents;
            if (zone == null) continue;
            foreach (Entity entity in zone.Entities)
            {
                if (entity is Ship ship)
                {
                    GetOrAssignShipId(ship);
                }
            }
        }
    }

    private void InitializeAiStrategicBrains()
    {
        QuartermasterConfig qmConfig = null;
        for (int teamId = 0; teamId < _options.TeamCount; teamId++)
        {
            if (_strategicSeatByTeam.ContainsKey(teamId))
                continue;

            ActorKey actor = _world.GetSideActor(teamId);
            IStrategicBrain brain;
            if (_options.AiStrategicKind == "quartermaster")
            {
                qmConfig ??= AetheriaStrategicHost.CreateCatalogQuartermasterConfig(_root);
                brain = new QuartermasterBrain(qmConfig);
            }
            else if (_options.AiStrategicKind == "scheme")
            {
                qmConfig ??= AetheriaStrategicHost.CreateCatalogQuartermasterConfig(_root);
                Faction faction = _world.GetSideFaction(teamId);
                FactionStrategicProfile profile = FactionStrategicProfile.FromFaction(faction);

                var peers = new List<ActorKey>();
                for (int other = 0; other < _options.TeamCount; other++)
                {
                    if (other != teamId)
                        peers.Add(_world.GetSideActor(other));
                }
                peers.Sort();

                var protectedPlaces = new HashSet<PlaceKey>();
                PlaceKey? capital = _world.GetSideCapital(teamId);
                if (capital.HasValue)
                    protectedPlaces.Add(capital.Value);

                var cfg = new SchemeBrainConfig(
                    baseBands: qmConfig.BaseBands,
                    minEscrowReward: 50L,
                    maxEscrowReward: 150L,
                    phaseTimeoutTicks: 8,
                    eligibleConcessionRecipients: peers,
                    protectedPlaces: protectedPlaces,
                    obligationHorizonMinutes: 1);
                brain = new StrategicSchemeBrain(profile, cfg);
            }
            else
            {
                brain = PassiveBaselineBrain.Instance;
            }

            for (int c = 0; c < _world.ContestedCells.Count; c++)
            {
                OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, _world.ContestedCells[c]);
                _aiOfficeBrains[office] = brain;
            }
        }
    }

    private void BindInitialTacticalSeats()
    {
        for (int i = 0; i < _tacticalSeats.Count; i++)
        {
            ProfitsRisingTacticalSeat seat = _tacticalSeats[i];
            Faction teamFaction = _world.GetSideFaction(seat.TeamId);
            var candidates = CollectAvailableTeamShips(teamFaction);
            if (candidates.Count == 0)
                continue;

            int pickIdx = seat.UnitIndex < candidates.Count ? seat.UnitIndex : 0;
            Ship target = candidates[pickIdx];
            if (!TryBindTacticalSeat(seat, target, out _))
            {
                // Try any remaining candidate if the preferred index could not bind.
                for (int c = 0; c < candidates.Count; c++)
                {
                    if (c == pickIdx) continue;
                    if (TryBindTacticalSeat(seat, candidates[c], out _))
                        break;
                }
            }
        }
    }

    private List<Ship> CollectAvailableTeamShips(Faction faction)
    {
        var result = new List<Ship>();
        for (int z = 0; z < _world.Galaxy.Zones.Length; z++)
        {
            Zone zone = _world.Galaxy.Zones[z].Contents;
            if (zone == null) continue;
            foreach (Entity entity in zone.Entities)
            {
                if (entity is Ship ship &&
                    ReferenceEquals(ship.Faction, faction) &&
                    IsShipAlive(ship) &&
                    !(ship.Parent is OrbitalEntity) &&
                    !IsShipAssignedToAnyTacticalSeat(ship))
                {
                    result.Add(ship);
                }
            }
        }
        return result;
    }

    internal string GetOrAssignShipId(Ship ship)
    {
        if (ship == null) return null;
        if (_shipToId.TryGetValue(ship, out string existing))
            return existing;
        string id = $"ship:{_nextShipId++}";
        _shipToId[ship] = id;
        _idToShip[id] = ship;
        return id;
    }

    internal bool TryResolveShipById(string shipId, out Ship ship)
    {
        ship = null;
        if (string.IsNullOrWhiteSpace(shipId)) return false;
        return _idToShip.TryGetValue(shipId.Trim(), out ship) && ship != null;
    }

    internal long NextDirectiveId() => _nextDirectiveId++;

    internal int FindZoneIndex(Zone zone)
    {
        if (zone == null) return -1;
        for (int i = 0; i < _world.Galaxy.Zones.Length; i++)
        {
            if (ReferenceEquals(_world.Galaxy.Zones[i].Contents, zone))
                return i;
        }
        return -1;
    }

    internal bool TryGetTeamIdForSubject(Al.SubjectId subject, out int teamId)
    {
        if (!subject.IsEmpty && _runHost != null)
        {
            for (int s = 0; s < _options.TeamCount; s++)
            {
                Faction faction = _world.GetSideFaction(s);
                if (faction != null && _runHost.LookupFaction(_world.Cache, faction) == subject)
                {
                    teamId = s;
                    return true;
                }
            }
        }
        teamId = -1;
        return false;
    }

    internal bool IsVerifiedMismatchFact(Al.EntityId factId)
    {
        return !factId.IsEmpty && _verifiedMismatchFacts.ContainsKey(factId);
    }

    internal void StagePendingBounty(OpenBountyEntry entry)
    {
        if (entry != null)
            _pendingBounties.Add(entry);
    }

    internal IReadOnlyList<OpenBountyEntry> GetOpenBounties()
    {
        PromoteAndPruneBounties();
        return _openBounties;
    }

    private void PromoteAndPruneBounties()
    {
        long nowMinute = _driver.Now.Value;

        // 1. Promote pending bounties ONLY once Njordr has locked them into GetOpenObligations.
        for (int i = _pendingBounties.Count - 1; i >= 0; i--)
        {
            OpenBountyEntry p = _pendingBounties[i];
            if (p.IssuerTeamId < 0 || p.IssuerTeamId >= _options.TeamCount)
            {
                _pendingBounties.RemoveAt(i);
                continue;
            }

            ActorKey issuerActor = _world.GetSideActor(p.IssuerTeamId);
            IReadOnlyList<AetheriaNjordrWorld.TrackedObligation> obs = _world.GetOpenObligations(issuerActor);
            bool committed = false;
            for (int j = 0; j < obs.Count; j++)
            {
                if (obs[j].Key == p.CommitmentKey)
                {
                    committed = true;
                    break;
                }
            }

            if (committed)
            {
                _pendingBounties.RemoveAt(i);
                if (_runHost != null)
                {
                    Faction issuerFaction = _world.GetSideFaction(p.IssuerTeamId);
                    Faction targetFaction = _world.GetSideFaction(p.TargetTeamId);
                    Al.SubjectId issuerSubj = _runHost.LookupFaction(_world.Cache, issuerFaction);
                    Al.SubjectId targetSubj = _runHost.LookupFaction(_world.Cache, targetFaction);
                    if (!issuerSubj.IsEmpty && !targetSubj.IsEmpty)
                    {
                        var allFactions = new List<Al.SubjectId>(_options.TeamCount);
                        for (int s = 0; s < _options.TeamCount; s++)
                        {
                            Al.SubjectId subj = _runHost.LookupFaction(_world.Cache, _world.GetSideFaction(s));
                            if (!subj.IsEmpty) allFactions.Add(subj);
                        }

                        string commitmentTag = $"{p.CommitmentKey.CommandId}:{p.CommitmentKey.Index}";
                        p.FactId = _runHost.DeclareBountyAnnouncement(
                            issuerSubj,
                            targetSubj,
                            commitmentTag,
                            p.EscrowReward,
                            p.Note,
                            allFactions);
                    }
                }
                _openBounties.Add(p);
            }
            else
            {
                string deniedReason = null;
                string deniedDetail = null;
                for (int d = 0; d < _lastDeniedOrders.Count; d++)
                {
                    DeniedOrder denied = _lastDeniedOrders[d];
                    if (denied != null && p.OrderId.HasValue && denied.OrderId.HasValue &&
                        denied.OrderId.Value == p.OrderId.Value)
                    {
                        deniedReason = denied.Reason.ToString();
                        deniedDetail = denied.Detail;
                        break;
                    }
                }
                if (deniedReason == null)
                {
                    IReadOnlyList<OrderExecutionRejection> rejs = _world.LastTickRejections;
                    for (int r = 0; r < rejs.Count; r++)
                    {
                        OrderExecutionRejection rej = rejs[r];
                        if (p.OrderId.HasValue && rej.OrderId == p.OrderId.Value)
                        {
                            deniedReason = rej.Refusal.ToString();
                            deniedDetail = rej.Detail;
                            break;
                        }
                    }
                }

                if (deniedReason != null)
                {
                    _pendingBounties.RemoveAt(i);
                    NotifyBountyFailed(p.IssuerTeamId, p.CommitmentKey, deniedReason, deniedDetail);
                }
                else if (nowMinute > p.SubmittedAtMinute + 1)
                {
                    // Njordr stepped without locking this obligation (unfunded/rejected).
                    _pendingBounties.RemoveAt(i);
                    NotifyBountyFailed(p.IssuerTeamId, p.CommitmentKey, "expired_uncommitted", "Obligation was not locked before expiry.");
                }
            }
        }

        // 2. Immediately prune any open bounty whose Njordr obligation is no longer open (regardless of DueAtMinute).
        for (int i = _openBounties.Count - 1; i >= 0; i--)
        {
            OpenBountyEntry b = _openBounties[i];
            if (b.IssuerTeamId < 0 || b.IssuerTeamId >= _options.TeamCount)
            {
                _openBounties.RemoveAt(i);
                continue;
            }

            ActorKey issuerActor = _world.GetSideActor(b.IssuerTeamId);
            IReadOnlyList<AetheriaNjordrWorld.TrackedObligation> obs = _world.GetOpenObligations(issuerActor);
            bool stillOpen = false;
            for (int j = 0; j < obs.Count; j++)
            {
                if (obs[j].Key == b.CommitmentKey)
                {
                    stillOpen = true;
                    break;
                }
            }

            if (!stillOpen)
            {
                _openBounties.RemoveAt(i);
            }
        }
    }

    internal StrategicSchemeBrain GetAiSchemeBrainForTeam(int teamId)
    {
        if (teamId < 0 || teamId >= _options.TeamCount) return null;
        ActorKey sideActor = _world.GetSideActor(teamId);
        foreach (KeyValuePair<OfficeKey, IStrategicBrain> kv in _aiOfficeBrains)
        {
            if (kv.Key.Institution == sideActor && kv.Value is StrategicSchemeBrain schemeBrain)
                return schemeBrain;
        }
        return null;
    }

    internal bool TryGetTeamIdForFaction(Faction faction, out int teamId)
    {
        if (faction != null)
        {
            for (int s = 0; s < _options.TeamCount; s++)
            {
                if (ReferenceEquals(_world.GetSideFaction(s), faction))
                {
                    teamId = s;
                    return true;
                }
            }
        }
        teamId = -1;
        return false;
    }

    internal bool IsShipAlive(Ship ship)
    {
        if (ship == null) return false;
        if (_deadShips.Contains(ship) || _deadEntities.Contains(ship)) return false;
        if (ship.Hull == null || ship.Hull.IsDestroyed) return false;

        if (ship.Parent is OrbitalEntity dockedStation)
        {
            return IsEntityLiveStation(dockedStation);
        }

        return ship.Zone != null && ship.Zone.Entities.Contains(ship);
    }

    private bool IsEntityLiveStation(OrbitalEntity station)
    {
        if (station == null) return false;
        if (_deadEntities.Contains(station)) return false;
        if (station.Hull == null || station.Hull.IsDestroyed) return false;
        return station.Zone != null && station.Zone.Entities.Contains(station);
    }

    internal bool IsShipAssignedToAnyTacticalSeat(Ship ship, ProfitsRisingTacticalSeat ignoreSeat = null)
    {
        if (ship == null) return false;
        for (int i = 0; i < _tacticalSeats.Count; i++)
        {
            ProfitsRisingTacticalSeat s = _tacticalSeats[i];
            if (ReferenceEquals(s, ignoreSeat)) continue;
            if (ReferenceEquals(s.AssignedShip, ship))
                return true;
        }
        return false;
    }

    internal bool TryGetTacticalSeat(string seatId, out ProfitsRisingTacticalSeat seat)
    {
        seat = null;
        if (string.IsNullOrWhiteSpace(seatId)) return false;
        return _tacticalSeatById.TryGetValue(seatId.Trim(), out seat);
    }

    internal IReadOnlyList<ProfitsRisingTacticalSeat> GetTeamTacticalSeats(int teamId)
    {
        var list = new List<ProfitsRisingTacticalSeat>();
        for (int i = 0; i < _tacticalSeats.Count; i++)
        {
            if (_tacticalSeats[i].TeamId == teamId)
                list.Add(_tacticalSeats[i]);
        }
        return list;
    }

    internal bool TryBindTacticalSeat(ProfitsRisingTacticalSeat seat, Ship targetShip, out string error)
    {
        error = null;
        if (seat == null)
        {
            error = "invalid_seat";
            return false;
        }

        Faction teamFaction = _world.GetSideFaction(seat.TeamId);

        // Validate target ship BEFORE mutating oldShip so rejections leave existing binding intact.
        if (targetShip != null)
        {
            if (!ReferenceEquals(targetShip.Faction, teamFaction))
            {
                error = "not_team_ship";
                return false;
            }
            if (!IsShipAlive(targetShip))
            {
                error = "target_ship_dead";
                return false;
            }
            if (targetShip.Parent is OrbitalEntity)
            {
                error = "target_ship_docked";
                return false;
            }
            if (IsShipAssignedToAnyTacticalSeat(targetShip, ignoreSeat: seat))
            {
                error = "target_ship_already_assigned";
                return false;
            }
            if (ReferenceEquals(seat.AssignedShip, targetShip))
            {
                return true;
            }
        }

        // Release old ship first (if any).
        Ship oldShip = seat.AssignedShip;
        if (oldShip != null)
        {
            if (oldShip.Parent is OrbitalEntity dockedStation)
            {
                if (!dockedStation.TryUndock(oldShip, piloted: true))
                {
                    error = "old_ship_undock_blocked";
                    return false;
                }
            }

            seat.DisposeAdapterOnly();

            if (IsShipAlive(oldShip) && oldShip.Zone != null && oldShip.Zone.Entities.Contains(oldShip))
            {
                if (!oldShip.Zone.HasMinionAgent(oldShip))
                {
                    oldShip.Zone.EnsureAgent(oldShip);
                }
            }

            int? prevPinnedZone = _world.WarmZones.GetPinnedZoneFor(seat.PinId);
            if (prevPinnedZone.HasValue)
            {
                _world.WarmZones.Unpin(prevPinnedZone.Value, seat.PinId);
            }

            seat.ClearShipReference();
        }

        // Clean unassign path (ship_id: null).
        if (targetShip == null)
        {
            return true;
        }

        // Pin target ship's zone with bounded settle-jump re-pin loop (max 8 iterations).
        int targetZoneIdx = FindZoneIndex(targetShip.Zone);
        if (targetZoneIdx < 0)
        {
            error = "target_zone_not_found";
            return false;
        }

        const int maxSettleRepinAttempts = 8;
        int pinnedZoneIdx = targetZoneIdx;
        for (int attempt = 0; attempt < maxSettleRepinAttempts; attempt++)
        {
            _world.WarmZones.Pin(pinnedZoneIdx, seat.PinId);
            int currentZoneIdx = FindZoneIndex(targetShip.Zone);
            if (currentZoneIdx == pinnedZoneIdx || currentZoneIdx < 0)
            {
                pinnedZoneIdx = currentZoneIdx;
                break;
            }
            pinnedZoneIdx = currentZoneIdx;
        }

        // Re-verify liveness and undocked status after settle.
        if (pinnedZoneIdx < 0 || !IsShipAlive(targetShip) || targetShip.Parent is OrbitalEntity)
        {
            int? activePin = _world.WarmZones.GetPinnedZoneFor(seat.PinId);
            if (activePin.HasValue)
                _world.WarmZones.Unpin(activePin.Value, seat.PinId);
            error = !IsShipAlive(targetShip) ? "target_ship_dead_after_settle" : "target_ship_docked_after_settle";
            return false;
        }

        // Detach Einherjar Minion/driver authority so the tactical seat has sole command.
        targetShip.Zone.DetachAgent(targetShip);
        EnsureShipHasScanner(targetShip);
        GetOrAssignShipId(targetShip);
        seat.AttachShip(targetShip, _options.Seed);
        return true;
    }

    private void EnsureShipHasScanner(Ship ship)
    {
        if (ship == null || _world?.Cache == null || _world.Items == null)
            return;

        // P1a: If the ship already carries a Scanner, ensure enabled non-destroyed scanners
        // are hydrated at t=0 (before Entity.Update's first UpdatePerformance tick).
        bool hasScanner = false;
        foreach (Scanner existing in ship.GetBehaviors<Scanner>())
        {
            hasScanner = true;
            if (existing.Item != null && existing.Item.Enabled.Value && !existing.Item.EquippableItem.IsDestroyed && !existing.Item.Active.Value)
            {
                existing.Item.UpdatePerformance();
            }
        }
        if (hasScanner)
            return;

        GearData scannerDesign = _world.Cache.GetAll<GearData>()
            .FirstOrDefault(g => g.Name == "Inspection Scanner")
            ?? _world.Cache.GetAll<GearData>()
                .FirstOrDefault(g => g.Behaviors != null && g.Behaviors.Any(b => b is ScannerData));
        if (scannerDesign == null)
            return;

        // Pre-check grid availability before allocating a lot in ItemManager or deactivating a live ship.
        if (!HasPotentialScannerSpace(ship, scannerDesign))
            return;

        var designKey = _world.Cache.RefOf(scannerDesign).Key;
        var products = _world.Cache.GetAll<FactionProductData>()
            .Where(p => p.Design.Key.Equals(designKey))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray();
        var product = products.FirstOrDefault(p => _world.Cache.Get(p.Manufacturer) == ship.Faction)
            ?? products.FirstOrDefault();
        if (product == null)
            return;

        if (_world.Items.CreateInstance(product) is EquippableItem scannerItem)
        {
            if (!CanFitAnywhereWhileActive(ship, scannerDesign, scannerItem))
                return;

            bool wasActive = ship.Active;
            TransponderMode prevMode = ship.TransponderMode;
            Faction prevClaimed = ship.ClaimedFaction;
            if (wasActive)
                ship.Deactivate();
            try
            {
                if (ship.TryEquip(scannerItem))
                {
                    var equipped = ship.Equipment.FirstOrDefault(e => ReferenceEquals(e.EquippableItem, scannerItem));
                    if (equipped != null)
                    {
                        equipped.Enabled.Value = true;
                        equipped.UpdatePerformance();
                    }
                }
            }
            finally
            {
                if (wasActive)
                {
                    ship.Activate();
                    if (prevMode != TransponderMode.Normal)
                        ship.SetTransponder(prevMode, prevClaimed);
                }
            }
        }
    }

    private static bool HasPotentialScannerSpace(Ship ship, GearData design)
    {
        if (ship.Parts == null) return false;
        for (int p = 0; p < ship.Parts.Length; p++)
        {
            var part = ship.Parts[p];
            var occ = part.GearOccupancy;
            if (occ == null) continue;
            int w = occ.GetLength(0);
            int h = occ.GetLength(1);
            if (design.HardpointType == HardpointType.Tool)
            {
                foreach (var coord in part.InteriorCells.Coordinates)
                {
                    if (coord.x >= 0 && coord.x < w && coord.y >= 0 && coord.y < h && occ[coord.x, coord.y] == null)
                        return true;
                }
            }
            else
            {
                foreach (var hp in part.HardpointList)
                {
                    if (hp.Type != design.HardpointType) continue;
                    foreach (var local in hp.Shape.Coordinates)
                    {
                        int gx = hp.Position.x + local.x;
                        int gy = hp.Position.y + local.y;
                        if (gx >= 0 && gx < w && gy >= 0 && gy < h && occ[gx, gy] == null)
                            return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool CanFitAnywhereWhileActive(Ship ship, GearData design, EquippableItem item)
    {
        if (ship.Parts == null) return false;
        for (int p = 0; p < ship.Parts.Length; p++)
        {
            var part = ship.Parts[p];
            if (design.HardpointType == HardpointType.Tool)
            {
                foreach (var coord in part.InteriorCells.Coordinates)
                {
                    if (ship.CanFit(item, p, coord)) return true;
                }
            }
            else
            {
                foreach (var hp in part.HardpointList)
                {
                    if (hp.Type != design.HardpointType) continue;
                    var turned = hp.Rotation == ItemRotation.Clockwise || hp.Rotation == ItemRotation.CounterClockwise
                        ? new int2(design.Shape.Height, design.Shape.Width)
                        : new int2(design.Shape.Width, design.Shape.Height);
                    for (int x = 1 - turned.x; x < hp.Shape.Width; x++)
                    for (int y = 1 - turned.y; y < hp.Shape.Height; y++)
                    {
                        if (ship.CanFit(item, p, hp.Position + new int2(x, y)))
                            return true;
                    }
                }
            }
        }
        return false;
    }

    private void OnZoneWarmed(int zoneIndex, Zone zone)
    {
        if (_disposed || zone == null) return;
        if (_zoneRxBundles.TryGetValue(zoneIndex, out ZoneRxBundle existing))
        {
            existing.Dispose();
            _zoneRxBundles.Remove(zoneIndex);
        }

        var bundle = new ZoneRxBundle();
        _zoneRxBundles[zoneIndex] = bundle;

        _runHost.Attach(zone);

        bundle.ZoneSubs.Add(zone.ShotResolved.Subscribe(outcome => OnShotResolved(zoneIndex, outcome)));
        bundle.ZoneSubs.Add(zone.BlastDetonated.Subscribe(blast => OnBlastDetonated(zoneIndex, blast)));
        bundle.ZoneSubs.Add(zone.TransponderMismatchDetected.Subscribe(OnTransponderMismatch));
        bundle.ZoneSubs.Add(zone.EntityDying.Subscribe(entity => OnEntityDying(entity, zoneIndex)));

        foreach (Entity entity in zone.Entities)
        {
            BindEntityToFaction(entity);
            AttachEntityRx(zoneIndex, bundle, entity);
        }

        bundle.ZoneSubs.Add(zone.Entities.ObserveAdd().Subscribe(ev =>
        {
            if (ev.Value != null)
            {
                if (ev.Value is Ship s) GetOrAssignShipId(s);
                BindEntityToFaction(ev.Value);
                AttachEntityRx(zoneIndex, bundle, ev.Value);
            }
        }));

        bundle.ZoneSubs.Add(zone.Entities.ObserveRemove().Subscribe(ev =>
        {
            if (ev.Value != null && bundle.EntitySubs.TryGetValue(ev.Value, out CompositeDisposable sub))
            {
                sub.Dispose();
                bundle.EntitySubs.Remove(ev.Value);
            }
        }));
    }

    private void OnZoneCooled(int zoneIndex, Zone zone)
    {
        if (zone != null)
            _runHost?.Detach(zone);
        if (_zoneRxBundles.TryGetValue(zoneIndex, out ZoneRxBundle bundle))
        {
            bundle.Dispose();
            _zoneRxBundles.Remove(zoneIndex);
        }
    }

    private void BindEntityToFaction(Entity entity)
    {
        if (_runHost == null || entity == null || entity.Faction == null) return;
        if (!(entity is Ship) && !(entity is OrbitalEntity)) return;
        var factionSubject = _runHost.LookupFaction(_world.Cache, entity.Faction);
        if (!factionSubject.IsEmpty)
            _runHost.BindEntity(entity, factionSubject);
    }

    private void AttachEntityRx(int zoneIndex, ZoneRxBundle bundle, Entity entity)
    {
        if (entity == null || bundle.EntitySubs.ContainsKey(entity)) return;
        var entitySub = new CompositeDisposable();
        bundle.EntitySubs[entity] = entitySub;

        entitySub.Add(entity.HullDamage.Subscribe(damage =>
        {
            if (damage > 0f)
            {
                EmitDamageAlertForEntity(entity, zoneIndex);
            }
        }));

        entitySub.Add(entity.Death.Subscribe(_ =>
        {
            OnEntityDeath(entity, zoneIndex);
        }));
    }

    private void OnShotResolved(int zoneIndex, ShotOutcome outcome)
    {
        if (_disposed || outcome == null || !outcome.Hit || outcome.Target == null)
            return;
        if (outcome.Source != null && !ReferenceEquals(outcome.Source, outcome.Target))
        {
            _lastAttackerByEntity[outcome.Target] = outcome.Source;
            RecordWitnessedIncident(outcome.Source, outcome.Target, isKillOrStation: outcome.Target is OrbitalEntity);
        }
        EmitDamageAlertForEntity(outcome.Target, zoneIndex);
    }

    private void OnBlastDetonated(int zoneIndex, BlastDetonation blast)
    {
        if (_disposed || blast.AffectedEntities == null)
            return;
        for (int i = 0; i < blast.AffectedEntities.Count; i++)
        {
            Entity affected = blast.AffectedEntities[i];
            if (affected != null)
            {
                if (blast.Source != null && !ReferenceEquals(blast.Source, affected))
                {
                    _lastAttackerByEntity[affected] = blast.Source;
                    RecordWitnessedIncident(blast.Source, affected, isKillOrStation: affected is OrbitalEntity);
                }
                EmitDamageAlertForEntity(affected, zoneIndex);
            }
        }
    }

    private void NotifyBountyFailed(int teamId, CommitmentKey key, string reason, string detail)
    {
        if (_strategicSeatByTeam.TryGetValue(teamId, out ProfitsRisingStrategicSeat seat))
        {
            string safeDetail = string.IsNullOrWhiteSpace(detail) ? string.Empty : $":{SanitizeAscii(detail)}";
            seat.RecordHostEvent($"post_bounty:failed:{key.CommandId}:{key.Index}:{reason}{safeDetail}");
        }
    }

    internal void RecordWitnessedIncident(Entity attacker, Entity victim, bool isKillOrStation)
    {
        if (_disposed || _runHost == null || attacker == null || victim == null) return;
        Zone zone = victim.Zone ?? attacker.Zone;
        if (zone == null) return;
        Faction victimFaction = victim.Faction;
        if (victimFaction == null) return;

        // Collect believing witnesses with attributed telemetry FIRST so unwitnessed/silent hits
        // never poison the per-minute coalescing bucket for a later witnessed hit.
        var validWitnesses = new List<(Faction WitnessFaction, Faction AttributedFaction)>();
        var seenWitnessFactions = new HashSet<Faction>(ReferenceIdentityComparer.Instance);
        for (int i = 0; i < zone.Entities.Count; i++)
        {
            Entity candidate = zone.Entities[i];
            if (candidate == null || candidate.Faction == null || ReferenceEquals(candidate, attacker)) continue;
            if (seenWitnessFactions.Contains(candidate.Faction)) continue;

            bool tracksAttacker = candidate.VisibleEntities.Contains(attacker);
            bool revealsAttacker = false;
            if (!tracksAttacker)
            {
                foreach (var revealed in candidate.RevealedSubjects)
                {
                    if (ReferenceEquals(revealed, attacker))
                    {
                        revealsAttacker = true;
                        break;
                    }
                }
            }
            if (!tracksAttacker && !revealsAttacker) continue;
            if (!candidate.TryGetTelemetry(attacker, out Faction attributed) || attributed == null)
                continue; // Silent or unidentified contact: zero faction blame.
            if (ReferenceEquals(attributed, victimFaction) || ReferenceEquals(attributed, candidate.Faction))
                continue;

            seenWitnessFactions.Add(candidate.Faction);
            validWitnesses.Add((candidate.Faction, attributed));
        }

        if (validWitnesses.Count == 0) return;

        // Coalesce non-kill / non-station hits per (attributedFaction, victim, economyMinute) so
        // rapid-fire turrets and multi-ship attacks from the same attributed faction do not flood held_evidence.
        long econMinute = _driver.Now.Value;
        if (econMinute != _coalescedHitMinute)
        {
            _coalescedHitIncidents.Clear();
            _coalescedHitMinute = econMinute;
        }
        if (!isKillOrStation)
        {
            var newlyEmitted = new HashSet<Faction>(ReferenceIdentityComparer.Instance);
            validWitnesses.RemoveAll(v =>
            {
                if (newlyEmitted.Contains(v.AttributedFaction))
                    return false;
                if (_coalescedHitIncidents.Add((v.AttributedFaction, victim, econMinute)))
                {
                    newlyEmitted.Add(v.AttributedFaction);
                    return false;
                }
                return true;
            });
            if (validWitnesses.Count == 0)
                return;
        }

        string incidentId = $"inc-{_nextIncidentSeq++}";
        string victimLabel = victim is Ship vs ? GetOrAssignShipId(vs) : victim.Name ?? "station";
        string actLabel = isKillOrStation ? "Witnessed Strike" : "Witnessed Attack";

        for (int w = 0; w < validWitnesses.Count; w++)
        {
            Faction witnessFaction = validWitnesses[w].WitnessFaction;
            Faction attributed = validWitnesses[w].AttributedFaction;

            _world.Galaxy.Standings?.RecordIncident(incidentId, victimFaction, witnessFaction, attributed, isKillOrStation);

            Al.SubjectId witnessSubj = _runHost.LookupFaction(_world.Cache, witnessFaction);
            Al.SubjectId attributedSubj = _runHost.LookupFaction(_world.Cache, attributed);
            if (!witnessSubj.IsEmpty && !attributedSubj.IsEmpty && witnessSubj != attributedSubj)
            {
                // Unique eventRef per witness avoids duplicate scandal ImportKeys when multiple
                // witness factions observe the same incident with the same attributed faction.
                _runHost.DeclareScandalFact(
                    author: witnessSubj,
                    implicated: attributedSubj,
                    eventRef: $"{incidentId}-w{w}",
                    label: actLabel,
                    statement: new Al.Statement($"{witnessFaction.Name} witnessed {attributed.Name}-transponder craft attack {victimLabel}."),
                    deliverTo: new[] { witnessSubj },
                    confidence: Al.Confidence.Believed);
            }

            _incidentCorrelations.Add(new IncidentCorrelation
            {
                IncidentId = incidentId,
                Attacker = attacker,
                VictimFaction = victimFaction,
                AttributedFaction = attributed,
            });
        }
    }

    private void OnTransponderMismatch(TransponderMismatchEvent ev)
    {
        if (_disposed || _runHost == null || ev.Observer == null || ev.Subject == null) return;
        Faction observerFaction = ev.Observer.Faction;
        Faction claimed = ev.ClaimedFaction;
        Faction trueFaction = ev.TrueFaction;
        if (observerFaction == null || trueFaction == null) return;

        string shipId = ev.Subject is Ship s ? GetOrAssignShipId(s) : (ev.Subject.Name ?? "unknown");
        var claimedHandle = claimed != null ? _world.Cache.TryGetHandle(claimed) : null;
        string claimedKey = claimedHandle.HasValue && claimedHandle.Value.Key.IsSet() ? claimedHandle.Value.Key.Value : null;
        var trueHandle = _world.Cache.TryGetHandle(trueFaction);
        string trueKey = trueHandle.HasValue && trueHandle.Value.Key.IsSet() ? trueHandle.Value.Key.Value : null;
        string factIdStr = null;

        if (!ReferenceEquals(observerFaction, trueFaction))
        {
            Al.SubjectId observerSubj = _runHost.LookupFaction(_world.Cache, observerFaction);
            Al.SubjectId trueSubj = _runHost.LookupFaction(_world.Cache, trueFaction);
            if (!observerSubj.IsEmpty && !trueSubj.IsEmpty && observerSubj != trueSubj)
            {
                string eventRef = $"mismatch-{_nextScandalSeq++}";
                Al.EntityId factId = _runHost.DeclareScandalFact(
                    author: observerSubj,
                    implicated: trueSubj,
                    eventRef: eventRef,
                    label: "Verified Transponder Mismatch",
                    statement: new Al.Statement(
                        $"Forensic scan caught {shipId} claiming {claimed?.Name ?? "SILENT"} while registered to {trueFaction.Name}."),
                    deliverTo: new[] { observerSubj },
                    confidence: Al.Confidence.Certain);
                factIdStr = factId.Value.ToString("D");
                _verifiedMismatchFacts[factId] = (ev.Subject, claimed, trueFaction);
            }
        }

        // Reconcile correlated incidents for observer's own faction ONLY when the caught spoof matches the incident's attributed faction.
        if (claimed != null)
        {
            for (int i = 0; i < _incidentCorrelations.Count; i++)
            {
                IncidentCorrelation corr = _incidentCorrelations[i];
                if (ReferenceEquals(corr.Attacker, ev.Subject) &&
                    ReferenceEquals(corr.AttributedFaction, claimed))
                {
                    ApplyVerifiedMismatchToFaction(corr.IncidentId, observerFaction, claimed, trueFaction);
                }
            }
        }

        for (int i = 0; i < _tacticalSeats.Count; i++)
        {
            if (ReferenceEquals(_tacticalSeats[i].AssignedShip, ev.Observer))
            {
                _tacticalSeats[i].RecordMismatchNotice(shipId, claimedKey, trueKey, factIdStr, ev.Subject);
                break;
            }
        }
    }

    internal bool TryApplyVerifiedMismatchFact(Al.EntityId factId, Faction recipient)
    {
        if (_world?.Galaxy?.Standings == null || recipient == null || factId.IsEmpty) return false;
        if (!_verifiedMismatchFacts.TryGetValue(factId, out var info)) return false;

        bool matchedCorrelation = false;
        bool changed = false;
        if (info.Claimed != null)
        {
            for (int i = 0; i < _incidentCorrelations.Count; i++)
            {
                IncidentCorrelation corr = _incidentCorrelations[i];
                if (ReferenceEquals(corr.Attacker, info.Subject) &&
                    ReferenceEquals(corr.AttributedFaction, info.Claimed))
                {
                    matchedCorrelation = true;
                    if (ApplyVerifiedMismatchToFaction(corr.IncidentId, recipient, info.Claimed, info.TrueFaction))
                        changed = true;
                }
            }
        }

        if (!matchedCorrelation)
        {
            changed = _world.Galaxy.Standings.ApplyVerifiedMismatch(
                $"fact:{factId.Value:N}",
                recipient,
                info.Claimed,
                info.TrueFaction);
        }

        return changed;
    }

    internal string ShareIntel(
        int senderTeam,
        int targetTeam,
        string factIdStr,
        int? aboutTeam,
        string claimKind,
        string note)
    {
        if (_runHost == null || _world?.Galaxy?.Standings == null)
            return "share_intel:refused:no_run_host";
        if (senderTeam < 0 || senderTeam >= _options.TeamCount ||
            targetTeam < 0 || targetTeam >= _options.TeamCount ||
            senderTeam == targetTeam)
            return "share_intel:refused:invalid_target";

        Faction senderFaction = _world.GetSideFaction(senderTeam);
        Faction targetFaction = _world.GetSideFaction(targetTeam);
        Al.SubjectId senderSubj = _runHost.LookupFaction(_world.Cache, senderFaction);
        Al.SubjectId targetSubj = _runHost.LookupFaction(_world.Cache, targetFaction);
        if (senderSubj.IsEmpty || targetSubj.IsEmpty)
            return "share_intel:refused:missing_subject";

        if (!string.IsNullOrWhiteSpace(factIdStr))
        {
            if (!Guid.TryParse(factIdStr, out Guid factGuid))
                return "share_intel:refused:invalid_fact_id";

            var factId = new Al.EntityId(factGuid);
            if (!_runHost.ShareDiplomaticFact(senderSubj, factId, targetSubj))
                return "share_intel:refused:fact_not_held";

            if (_verifiedMismatchFacts.ContainsKey(factId))
            {
                TryApplyVerifiedMismatchFact(factId, targetFaction);
                return $"share_intel:ok:verified:{factGuid:D}";
            }

            if (_runHost.TryGetFactStanding(factId, out _, out _, out string recKey) &&
                !string.IsNullOrEmpty(recKey) &&
                recKey.StartsWith("scandal:", StringComparison.Ordinal) &&
                Al.Sifter.ParsedFactKey.TryParseAboutSubject(recKey, out Al.SubjectId aboutSubj) &&
                TryGetTeamIdForSubject(aboutSubj, out int implicatedTeam))
            {
                Faction accusedFaction = _world.GetSideFaction(implicatedTeam);
                _world.Galaxy.Standings.ApplyAllegationDelta(
                    targetFaction,
                    senderFaction,
                    accusedFaction,
                    hasVerifiedBacking: false,
                    dedupKey: $"{senderTeam}->{targetTeam}:{factGuid:D}");
            }

            return $"share_intel:ok:shared:{factGuid:D}";
        }

        if (!aboutTeam.HasValue ||
            aboutTeam.Value < 0 || aboutTeam.Value >= _options.TeamCount ||
            aboutTeam.Value == senderTeam)
            return "share_intel:refused:invalid_about_team";

        Faction aboutFaction = _world.GetSideFaction(aboutTeam.Value);
        Al.SubjectId aboutSubjNew = _runHost.LookupFaction(_world.Cache, aboutFaction);
        if (aboutSubjNew.IsEmpty)
            return "share_intel:refused:missing_about_subject";

        string safeKind = string.IsNullOrWhiteSpace(claimKind) ? "allegation" : claimKind.Trim();
        string safeNote = string.IsNullOrWhiteSpace(note) ? $"{safeKind} report" : note.Trim();
        Al.EntityId mintedFactId = _runHost.DeclareScandalFact(
            author: senderSubj,
            implicated: aboutSubjNew,
            eventRef: $"alleg-{_nextScandalSeq++}",
            label: $"Allegation ({safeKind})",
            statement: new Al.Statement($"{senderFaction.Name} alleges {aboutFaction.Name}: {safeNote}"),
            deliverTo: new[] { senderSubj, targetSubj },
            confidence: Al.Confidence.Doubted);

        _world.Galaxy.Standings.ApplyAllegationDelta(
            targetFaction,
            senderFaction,
            aboutFaction,
            hasVerifiedBacking: false,
            dedupKey: $"{senderTeam}->{targetTeam}:{mintedFactId.Value:D}",
            economyMinute: _driver.Now.Value);

        return $"share_intel:ok:alleged:{mintedFactId.Value:D}";
    }

    internal string BroadcastAllegation(
        int senderTeam,
        int aboutTeam,
        string claimKind,
        string note,
        string optionalFactIdStr)
    {
        if (_runHost == null || _world?.Galaxy?.Standings == null)
            return "broadcast_allegation:refused:no_run_host";
        if (senderTeam < 0 || senderTeam >= _options.TeamCount ||
            aboutTeam < 0 || aboutTeam >= _options.TeamCount ||
            senderTeam == aboutTeam)
            return "broadcast_allegation:refused:invalid_team";

        Faction senderFaction = _world.GetSideFaction(senderTeam);
        Faction aboutFaction = _world.GetSideFaction(aboutTeam);
        Al.SubjectId senderSubj = _runHost.LookupFaction(_world.Cache, senderFaction);
        Al.SubjectId aboutSubj = _runHost.LookupFaction(_world.Cache, aboutFaction);
        if (senderSubj.IsEmpty || aboutSubj.IsEmpty)
            return "broadcast_allegation:refused:missing_subject";

        var allFactionSubjs = new List<Al.SubjectId>(_options.TeamCount);
        for (int s = 0; s < _options.TeamCount; s++)
        {
            Al.SubjectId subj = _runHost.LookupFaction(_world.Cache, _world.GetSideFaction(s));
            if (!subj.IsEmpty) allFactionSubjs.Add(subj);
        }

        Al.EntityId channel = _runHost.EnsureDiplomaticBroadcastChannel(allFactionSubjs);

        if (!string.IsNullOrWhiteSpace(optionalFactIdStr))
        {
            if (!Guid.TryParse(optionalFactIdStr, out Guid factGuid))
                return "broadcast_allegation:refused:invalid_fact_id";

            var existingFactId = new Al.EntityId(factGuid);
            bool isVerified = _verifiedMismatchFacts.ContainsKey(existingFactId);
            if (!_runHost.Observer.GetKnowledge(senderSubj).Knowledge.Any(k => k.Fact == existingFactId))
                return "broadcast_allegation:refused:fact_not_held";

            if (!isVerified)
            {
                if (!_runHost.TryGetFactStanding(existingFactId, out _, out _, out string recKey) ||
                    string.IsNullOrEmpty(recKey) ||
                    !recKey.StartsWith("scandal:", StringComparison.Ordinal) ||
                    !Al.Sifter.ParsedFactKey.TryParseAboutSubject(recKey, out Al.SubjectId factAboutSubj) ||
                    factAboutSubj != aboutSubj)
                {
                    return "broadcast_allegation:refused:fact_about_mismatch";
                }
            }

            _runHost.SubmitPlay(Al.NarrativeCommand.CommunicateFact(senderSubj, existingFactId, Al.Audience.Channel(channel)));
            for (int s = 0; s < _options.TeamCount; s++)
            {
                if (s == senderTeam) continue;
                Faction listener = _world.GetSideFaction(s);
                if (isVerified)
                    TryApplyVerifiedMismatchFact(existingFactId, listener);
                else
                    _world.Galaxy.Standings.ApplyAllegationDelta(
                        listener,
                        senderFaction,
                        aboutFaction,
                        hasVerifiedBacking: false,
                        dedupKey: $"{senderTeam}->{s}:{factGuid:D}");
            }

            return isVerified
                ? $"broadcast_allegation:ok:verified:{factGuid:D}"
                : $"broadcast_allegation:ok:shared:{factGuid:D}";
        }

        string safeKind = string.IsNullOrWhiteSpace(claimKind) ? "allegation" : claimKind.Trim();
        string safeNote = string.IsNullOrWhiteSpace(note) ? $"{safeKind} broadcast" : note.Trim();
        Al.EntityId mintedFactId = _runHost.DeclareScandalFact(
            author: senderSubj,
            implicated: aboutSubj,
            eventRef: $"bcast-{_nextScandalSeq++}",
            label: $"Broadcast Allegation ({safeKind})",
            statement: new Al.Statement($"{senderFaction.Name} broadcasts against {aboutFaction.Name}: {safeNote}"),
            deliverTo: allFactionSubjs,
            confidence: Al.Confidence.Doubted);

        for (int s = 0; s < _options.TeamCount; s++)
        {
            if (s == senderTeam) continue;
            _world.Galaxy.Standings.ApplyAllegationDelta(
                _world.GetSideFaction(s),
                senderFaction,
                aboutFaction,
                hasVerifiedBacking: false,
                dedupKey: $"{senderTeam}->{s}:{mintedFactId.Value:D}",
                economyMinute: _driver.Now.Value);
        }

        return $"broadcast_allegation:ok:doubted:{mintedFactId.Value:D}";
    }

    internal string SetDiplomacy(int senderTeam, int targetTeam, string stance, bool? explicitEmbargo)
    {
        if (_world?.Galaxy?.Standings == null)
            return "set_diplomacy:refused:no_standings";
        if (senderTeam < 0 || senderTeam >= _options.TeamCount ||
            targetTeam < 0 || targetTeam >= _options.TeamCount ||
            senderTeam == targetTeam)
            return "set_diplomacy:refused:invalid_target";
        if (string.IsNullOrWhiteSpace(stance))
            return "set_diplomacy:refused:missing_stance";

        Faction senderFaction = _world.GetSideFaction(senderTeam);
        Faction targetFaction = _world.GetSideFaction(targetTeam);
        var current = _world.Galaxy.Standings.Get(senderFaction, targetFaction);

        string normalized = stance.Trim().ToLowerInvariant();
        int targetScore;
        bool embargoed;
        switch (normalized)
        {
            case "embargo":
                targetScore = Math.Min(current.Score, RuntimeFactionStandings.StanceEmbargoScore);
                embargoed = explicitEmbargo ?? true;
                break;
            case "hostile":
                targetScore = Math.Min(current.Score, RuntimeFactionStandings.StanceHostileScore);
                embargoed = explicitEmbargo ?? true;
                break;
            case "neutral":
                targetScore = RuntimeFactionStandings.StanceNeutralScore;
                embargoed = explicitEmbargo ?? false;
                break;
            case "truce":
                targetScore = Math.Max(current.Score, RuntimeFactionStandings.StanceTruceScore);
                embargoed = false;
                break;
            case "ally":
                targetScore = Math.Max(current.Score, RuntimeFactionStandings.StanceAllyScore);
                embargoed = false;
                break;
            default:
                return $"set_diplomacy:refused:invalid_stance:{normalized}";
        }

        _world.Galaxy.Standings.SetDiplomacy(senderFaction, targetFaction, targetScore, embargoed);

        // Refresh warm-zone fleet orders for sender's AI ships when stance changes.
        if (!embargoed &&
            targetScore >= 0 &&
            _world.Galaxy.Zones != null)
        {
            for (int z = 0; z < _world.Galaxy.Zones.Length; z++)
            {
                Zone zone = _world.Galaxy.Zones[z].Contents;
                if (zone == null) continue;
                foreach (Entity e in zone.Entities)
                {
                    if (e is Ship s &&
                        ReferenceEquals(s.Faction, senderFaction) &&
                        !IsShipControlledByTacticalSeat(s))
                    {
                        zone.ClearOrder(s);
                    }
                }
            }
        }

        return $"set_diplomacy:ok:{targetTeam}:{normalized}:embargo={(embargoed ? "true" : "false")}";
    }

    internal bool ApplyVerifiedMismatchToFaction(string incidentId, Faction recipient, Faction claimed, Faction trueFaction)
    {
        if (_world?.Galaxy?.Standings == null) return false;
        return _world.Galaxy.Standings.ApplyVerifiedMismatch(incidentId, recipient, claimed, trueFaction);
    }

    internal IReadOnlyList<string> GetIncidentIdsForAttacker(Entity attacker)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < _incidentCorrelations.Count; i++)
        {
            if (ReferenceEquals(_incidentCorrelations[i].Attacker, attacker) &&
                seen.Add(_incidentCorrelations[i].IncidentId))
            {
                ids.Add(_incidentCorrelations[i].IncidentId);
            }
        }
        return ids;
    }

    private void EmitDamageAlertForEntity(Entity entity, int zoneIndex)
    {
        if (entity == null) return;
        if (!TryGetTeamIdForFaction(entity.Faction, out int teamId))
            return;
        if (!_strategicSeatByTeam.TryGetValue(teamId, out ProfitsRisingStrategicSeat seat))
            return;

        if (entity is OrbitalEntity)
        {
            seat.RaiseAlert(StrategicAlertMask.StationUnderAttack, "station_under_attack", _world.SimTime);
        }
        else if (entity is Ship ship && ship.Haul.Key.IsSet())
        {
            seat.RaiseAlert(StrategicAlertMask.ConvoyRaided, "convoy_raided", _world.SimTime);
        }
    }

    internal void SetLastAttackerForTest(Entity victim, Entity attacker)
    {
        if (victim != null && attacker != null)
            _lastAttackerByEntity[victim] = attacker;
    }

    private void OnEntityDying(Entity entity, int zoneIndex)
    {
        if (_disposed || entity == null) return;
        if (entity is Ship deadShip && _lastAttackerByEntity.TryGetValue(deadShip, out Entity killer))
        {
            RecordWitnessedIncident(killer, deadShip, isKillOrStation: true);
            _lastAttackerByEntity.Remove(deadShip);
        }
    }

    private void OnEntityDeath(Entity entity, int zoneIndex)
    {
        if (entity == null) return;
        _deadEntities.Add(entity);

        if (entity is Ship deadShip)
        {
            _deadShips.Add(deadShip);
            _lastAttackerByEntity.Remove(deadShip);
            if (TryGetTeamIdForFaction(deadShip.Faction, out int teamId) &&
                _strategicSeatByTeam.TryGetValue(teamId, out ProfitsRisingStrategicSeat seat))
            {
                seat.RaiseAlert(StrategicAlertMask.ShipDestroyed, "ship_destroyed", _world.SimTime);
            }
        }
        else if (entity is OrbitalEntity deadStation)
        {
            // Latch all ships docked inside the destroyed station (tactical and non-tactical) as dead as well.
            if (deadStation.Children != null)
            {
                for (int i = 0; i < deadStation.Children.Count; i++)
                {
                    if (deadStation.Children[i] is Ship docked && _deadShips.Add(docked))
                    {
                        _deadEntities.Add(docked);
                        if (TryGetTeamIdForFaction(docked.Faction, out int teamId) &&
                            _strategicSeatByTeam.TryGetValue(teamId, out ProfitsRisingStrategicSeat seat))
                        {
                            seat.RaiseAlert(StrategicAlertMask.ShipDestroyed, "ship_destroyed", _world.SimTime);
                        }
                    }
                }
            }

            for (int i = 0; i < _tacticalSeats.Count; i++)
            {
                Ship docked = _tacticalSeats[i].AssignedShip;
                if (docked != null && ReferenceEquals(docked.Parent, deadStation) && _deadShips.Add(docked))
                {
                    _deadEntities.Add(docked);
                    if (TryGetTeamIdForFaction(docked.Faction, out int teamId) &&
                        _strategicSeatByTeam.TryGetValue(teamId, out ProfitsRisingStrategicSeat seat))
                    {
                        seat.RaiseAlert(StrategicAlertMask.ShipDestroyed, "ship_destroyed", _world.SimTime);
                    }
                }
            }
        }
    }

    private void OnShipTransferred(Ship ship, Zone from, Zone into)
    {
        if (_disposed || ship == null || into == null) return;
        GetOrAssignShipId(ship);

        for (int i = 0; i < _tacticalSeats.Count; i++)
        {
            ProfitsRisingTacticalSeat seat = _tacticalSeats[i];
            if (!ReferenceEquals(seat.AssignedShip, ship))
                continue;

            int intoIdx = FindZoneIndex(into);
            if (intoIdx >= 0)
            {
                _world.WarmZones.Pin(intoIdx, seat.PinId);
            }
            seat.OnShipTransferred(from, into);
        }
    }

    public void SyncPauseState(bool paused)
    {
        _isPaused = paused;
    }

    public void FlushRender()
    {
    }

    public void AdvanceSimulationTick(double simDt)
    {
        ThrowIfDisposed();
        if (!double.IsFinite(simDt) || simDt <= 0.0)
            return;

        _tickIndex++;
        _world.StepWarmZones((float)simDt);

        long targetMinute = (long)Math.Floor(_world.SimTime / RegionClock.Span);
        while (_lastEconomyMinute < targetMinute)
        {
            _lastEconomyMinute++;
            if (!_driver.IsCompleted)
            {
                StepEconomyMinute();
            }
        }

        // Unpin tactical seats ONLY when their assigned ship is genuinely dead (!IsShipAlive).
        for (int i = 0; i < _tacticalSeats.Count; i++)
        {
            ProfitsRisingTacticalSeat seat = _tacticalSeats[i];
            if (seat.AssignedShip != null && !IsShipAlive(seat.AssignedShip))
            {
                int? pinnedZone = _world.WarmZones.GetPinnedZoneFor(seat.PinId);
                if (pinnedZone.HasValue)
                {
                    _world.WarmZones.Unpin(pinnedZone.Value, seat.PinId);
                }
                seat.OnAssignedShipDestroyed();
            }
        }
    }

    private void StepEconomyMinute()
    {
        _stepBrainsScratch.Clear();
        foreach (KeyValuePair<OfficeKey, IStrategicBrain> kv in _aiOfficeBrains)
        {
            _stepBrainsScratch[kv.Key] = kv.Value;
        }
        foreach (ProfitsRisingStrategicSeat seat in _strategicSeatByTeam.Values)
        {
            foreach (KeyValuePair<OfficeKey, IStrategicBrain> kv in seat.OfficeBrains)
            {
                _stepBrainsScratch[kv.Key] = kv.Value;
            }
        }

        RefreshPoliticalViews();
        var tickResult = _driver.Step(_stepBrainsScratch);
        _lastDeniedOrders = tickResult.DeniedOrders;
        PromoteAndPruneBounties();
        ApplyAiHostileTargetOrders();
        _runHost?.FlushPendingNarrativeOutcomes();

        // Inspect LastTickFacts for team-scoped shortage_critical alerts.
        IReadOnlyList<StrategicRecord> facts = _world.LastTickFacts;
        for (int i = 0; i < facts.Count; i++)
        {
            StrategicRecord rec = facts[i];
            if (rec?.Payload is ShortageRecord)
            {
                for (int teamId = 0; teamId < _options.TeamCount; teamId++)
                {
                    if (_world.GetSideActor(teamId) == rec.IssuerActor &&
                        _strategicSeatByTeam.TryGetValue(teamId, out ProfitsRisingStrategicSeat seat))
                    {
                        seat.RaiseAlert(StrategicAlertMask.ShortageCritical, "shortage_critical", _world.SimTime);
                        break;
                    }
                }
            }
        }

        // Opt-in economy_tick alert for Strategic seats that subscribed to it.
        foreach (ProfitsRisingStrategicSeat seat in _strategicSeatByTeam.Values)
        {
            seat.RaiseAlert(StrategicAlertMask.EconomyTick, "economy_tick", _world.SimTime);
        }

        if (!MatchEnded && _world.CheckDomination(out int? winnerSide))
        {
            MatchEnded = true;
            WinnerTeamId = winnerSide;
        }
    }

    private void RefreshPoliticalViews()
    {
        if (_world?.Galaxy?.Standings == null || _aiOfficeBrains.Count == 0)
            return;

        PromoteAndPruneBounties();

        foreach (KeyValuePair<OfficeKey, IStrategicBrain> kv in _aiOfficeBrains)
        {
            if (!(kv.Value is StrategicSchemeBrain schemeBrain))
                continue;

            int teamId = -1;
            for (int s = 0; s < _options.TeamCount; s++)
            {
                if (_world.GetSideActor(s) == kv.Key.Institution)
                {
                    teamId = s;
                    break;
                }
            }
            if (teamId < 0) continue;

            Faction teamFaction = _world.GetSideFaction(teamId);
            var view = new StrategicSchemeBrain.StrategicPoliticalView();
            for (int other = 0; other < _options.TeamCount; other++)
            {
                if (other == teamId) continue;
                Faction otherFaction = _world.GetSideFaction(other);
                ActorKey otherActor = _world.GetSideActor(other);
                var entry = _world.Galaxy.Standings.Get(teamFaction, otherFaction);
                view.Standings[otherActor] = (entry.Score, entry.Trust, entry.Embargoed, entry.Relationship);
            }

            if (_runHost != null)
            {
                Al.SubjectId teamSubj = _runHost.LookupFaction(_world.Cache, teamFaction);
                if (!teamSubj.IsEmpty)
                {
                    var verifiedBlamed = new List<ActorKey>();
                    var rumorBlamed = new List<ActorKey>();
                    Al.ObserverSnapshot snap = _runHost.Observer.GetKnowledge(teamSubj);
                    for (int i = 0; i < snap.Knowledge.Count; i++)
                    {
                        Al.KnowledgeView k = snap.Knowledge[i];
                        if (!_runHost.TryGetFactStanding(k.Fact, out Al.SubjectId? author, out _, out string recKey))
                            continue;
                        if (string.IsNullOrEmpty(recKey) || !recKey.StartsWith("scandal:", StringComparison.Ordinal))
                            continue;
                        if (!Al.Sifter.ParsedFactKey.TryParseAboutSubject(recKey, out Al.SubjectId aboutSubj))
                            continue;
                        if (!TryGetTeamIdForSubject(aboutSubj, out int aboutTeam) || aboutTeam == teamId)
                            continue;

                        ActorKey aboutActor = _world.GetSideActor(aboutTeam);
                        if (_verifiedMismatchFacts.ContainsKey(k.Fact))
                        {
                            if (!verifiedBlamed.Contains(aboutActor))
                                verifiedBlamed.Add(aboutActor);
                        }
                        else if (k.Confidence >= Al.Confidence.Believed &&
                                 author.HasValue &&
                                 TryGetTeamIdForSubject(author.Value, out int authorTeam))
                        {
                            Faction authorFaction = _world.GetSideFaction(authorTeam);
                            if (authorTeam == teamId || _world.Galaxy.Standings.Get(teamFaction, authorFaction).Trust >= 25)
                            {
                                if (!rumorBlamed.Contains(aboutActor))
                                    rumorBlamed.Add(aboutActor);
                            }
                        }
                    }

                    view.BlamedTargets.AddRange(verifiedBlamed);
                    for (int i = 0; i < rumorBlamed.Count; i++)
                    {
                        if (!view.BlamedTargets.Contains(rumorBlamed[i]))
                            view.BlamedTargets.Add(rumorBlamed[i]);
                    }
                }
            }

            for (int b = 0; b < _openBounties.Count; b++)
            {
                OpenBountyEntry bounty = _openBounties[b];
                if (bounty.IssuerTeamId == teamId || bounty.TargetTeamId == teamId) continue;
                view.OpenBounties.Add((
                    _world.GetSideActor(bounty.IssuerTeamId),
                    _world.GetSideActor(bounty.TargetTeamId),
                    bounty.EscrowReward));
            }

            schemeBrain.SetPoliticalView(view);
        }
    }

    private void ApplyAiHostileTargetOrders()
    {
        for (int teamId = 0; teamId < _options.TeamCount; teamId++)
        {
            StrategicSchemeBrain schemeBrain = GetAiSchemeBrainForTeam(teamId);
            if (schemeBrain?.PreferredHostileTarget == null)
                continue;

            int targetTeam = -1;
            for (int s = 0; s < _options.TeamCount; s++)
            {
                if (_world.GetSideActor(s) == schemeBrain.PreferredHostileTarget.Value)
                {
                    targetTeam = s;
                    break;
                }
            }
            if (targetTeam < 0 || targetTeam == teamId) continue;

            Faction myFaction = _world.GetSideFaction(teamId);
            Faction targetFaction = _world.GetSideFaction(targetTeam);

            for (int z = 0; z < _world.Galaxy.Zones.Length; z++)
            {
                Zone zone = _world.Galaxy.Zones[z].Contents;
                if (zone == null) continue;

                foreach (Entity e in zone.Entities)
                {
                    if (!(e is Ship aiShip) || !IsShipAlive(aiShip)) continue;
                    if (!ReferenceEquals(aiShip.Faction, myFaction) || IsShipControlledByTacticalSeat(aiShip)) continue;

                    // Strictly perceive target ships through aiShip's own VisibleEntities + telemetry (no raw Faction leak).
                    Ship perceivedTarget = null;
                    float bestDistSq = float.MaxValue;
                    for (int v = 0; v < aiShip.VisibleEntities.Count; v++)
                    {
                        if (!(aiShip.VisibleEntities[v] is Ship candidate) || !IsShipAlive(candidate))
                            continue;
                        if (ReferenceEquals(candidate, aiShip)) continue;
                        if (!aiShip.TryGetTelemetry(candidate, out Faction believed) || !ReferenceEquals(believed, targetFaction))
                            continue;

                        float dx = candidate.Position.x - aiShip.Position.x;
                        float dy = candidate.Position.y - aiShip.Position.y;
                        float dz = candidate.Position.z - aiShip.Position.z;
                        float distSq = dx * dx + dy * dy + dz * dz;
                        if (distSq < bestDistSq)
                        {
                            bestDistSq = distSq;
                            perceivedTarget = candidate;
                        }
                    }

                    if (perceivedTarget != null)
                    {
                        var order = FleetOrder.FocusFire(new PilotView.ContactId(perceivedTarget));
                        zone.IssueOrder(aiShip, in order);
                    }
                }
            }
        }
    }

    private bool IsShipControlledByTacticalSeat(Ship ship)
    {
        for (int i = 0; i < _tacticalSeats.Count; i++)
        {
            if (ReferenceEquals(_tacticalSeats[i].AssignedShip, ship))
                return true;
        }
        return false;
    }

    public void OnSeatStatusChanged(string seatId, HamrSeatStatus status)
    {
        if (string.IsNullOrWhiteSpace(seatId)) return;
        if (status == HamrSeatStatus.Forfeited || status == HamrSeatStatus.Quit)
        {
            if (_tacticalSeatById.TryGetValue(seatId, out ProfitsRisingTacticalSeat seat) && seat.AssignedShip != null)
            {
                // Release ship back to native Einherjar Minion and unpin if seat left permanently.
                TryBindTacticalSeat(seat, null, out _);
            }
        }
    }

    public void RequestQuit(int exitCode)
    {
        ExitCode = exitCode;
        ExitRequested = true;
        Dispose();
    }

    internal static string SanitizeAscii(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            sb.Append((c >= 0x20 && c <= 0x7E) ? c : '?');
        }
        return sb.ToString();
    }

    internal static void ReplaceOrAppendPrefixedEvent(List<string> destination, string prefix, string payload)
    {
        if (destination == null) return;
        string full = prefix + payload;
        for (int i = destination.Count - 1; i >= 0; i--)
        {
            if (destination[i] != null && destination[i].StartsWith(prefix, StringComparison.Ordinal))
            {
                destination[i] = full;
                return;
            }
        }
        destination.Add(full);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AetheriaProfitsRisingHamrHost));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_world != null)
        {
            _world.WarmZones.ZoneWarmed -= OnZoneWarmed;
            _world.WarmZones.ZoneCooled -= OnZoneCooled;
            _world.Galaxy.ShipTransferred -= OnShipTransferred;
        }

        foreach (ZoneRxBundle bundle in _zoneRxBundles.Values)
        {
            bundle.Dispose();
        }
        _zoneRxBundles.Clear();

        for (int i = 0; i < _tacticalSeats.Count; i++)
        {
            _tacticalSeats[i].DisposeAdapterOnly();
        }

        _bridge?.Dispose();
        _runHost?.Dispose();
        _world?.Dispose();

        try
        {
            if (Directory.Exists(_scratchDir))
                Directory.Delete(_scratchDir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
