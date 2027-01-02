using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using GameCult.Caching;
using GameCult.Njordr;
using GameCult.Valhalla;

public sealed class AetheriaStrategicHost : IVerseHost<IStrategicBrain>, IDisposable
{
    public const string DefaultVerseId = "aetheria.strategic";
    public const int DefaultVerseRev = 1;
    public const string DefaultLeagueId = "strategic";
    public const double DefaultMaxSimSeconds = 172800.0; // 48 hours
    public const double DefaultFixedDt = RegionClock.Span; // 60s
    public const long DefaultMaxTicks = 2880L;

    public const string OntologyDomainTag = "aetheria.strategic.ontology.v2";
    public const string CmdWireTag = "aetheria.strategic.cmd.v1";
    public const string EvtWireTag = "aetheria.strategic.evt.v1";

    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private sealed class MeteredBrainProxy : IStrategicBrain
    {
        private readonly AetheriaStrategicHost _host;
        private readonly int _sideId;
        private readonly SlotDecisionMeter _meter;

        public MeteredBrainProxy(AetheriaStrategicHost host, int sideId, SlotDecisionMeter meter)
        {
            _host = host;
            _sideId = sideId;
            _meter = meter;
        }

        public string BrainKind => _host._forfeited[_sideId]
            ? PassiveBaselineBrain.Instance.BrainKind
            : _host._activeBrains[_sideId].BrainKind;

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
        {
            if (_host._forfeited[_sideId])
            {
                return PassiveBaselineBrain.Instance.Decide(facts);
            }

            IStrategicBrain brain = _host._activeBrains[_sideId];
            if (_meter == null)
            {
                return brain.Decide(facts);
            }

            return _meter.Measure(_sideId, () => brain.Decide(facts));
        }
    }

    private readonly string _root;
    private readonly VerseConfig _config;
    private readonly AetheriaGateConfig _gateConfig;
    private readonly string _hostScratchDir;
    private readonly string _composedCatalogPath;
    private readonly AetheriaSettingsData _settings;
    private readonly string _startingHull;

    private AetheriaNjordrWorld _world;
    private LocalAuthorityGate _gate;
    private NjordrTickDriver _driver;
    private IStrategicBrain[] _activeBrains = Array.Empty<IStrategicBrain>();
    private bool[] _forfeited = Array.Empty<bool>();
    private readonly Dictionary<ActorKey, int> _actorToSide = new Dictionary<ActorKey, int>();
    private readonly List<OfficeKey> _allOffices = new List<OfficeKey>();
    private readonly Dictionary<OfficeKey, int> _officeToSide = new Dictionary<OfficeKey, int>();
    private readonly List<RecordedSideCommand> _recordedCommands = new List<RecordedSideCommand>();
    private readonly List<RecordedSystemEvent> _systemEvents = new List<RecordedSystemEvent>();

    private readonly struct PassiveBaselineKey : IEquatable<PassiveBaselineKey>
    {
        public string CatalogRev { get; }
        public string ScenarioId { get; }
        public int Seed { get; }
        public string VariantTag { get; }
        public int SideCount { get; }
        public bool GateEnabled { get; }
        public long GateMaxUnitsPerTick { get; }
        public long TickCount { get; }
        public long MaxTicks { get; }
        public string StartingHull { get; }

        public PassiveBaselineKey(
            string catalogRev,
            string scenarioId,
            int seed,
            string variantTag,
            int sideCount,
            bool gateEnabled,
            long gateMaxUnitsPerTick,
            long tickCount,
            long maxTicks,
            string startingHull)
        {
            CatalogRev = catalogRev ?? string.Empty;
            ScenarioId = scenarioId ?? string.Empty;
            Seed = seed;
            VariantTag = variantTag ?? string.Empty;
            SideCount = sideCount;
            GateEnabled = gateEnabled;
            GateMaxUnitsPerTick = gateMaxUnitsPerTick;
            TickCount = tickCount;
            MaxTicks = maxTicks;
            StartingHull = startingHull ?? string.Empty;
        }

        public bool Equals(PassiveBaselineKey other) =>
            Seed == other.Seed &&
            SideCount == other.SideCount &&
            GateEnabled == other.GateEnabled &&
            GateMaxUnitsPerTick == other.GateMaxUnitsPerTick &&
            TickCount == other.TickCount &&
            MaxTicks == other.MaxTicks &&
            string.Equals(CatalogRev, other.CatalogRev, StringComparison.Ordinal) &&
            string.Equals(ScenarioId, other.ScenarioId, StringComparison.Ordinal) &&
            string.Equals(VariantTag, other.VariantTag, StringComparison.Ordinal) &&
            string.Equals(StartingHull, other.StartingHull, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is PassiveBaselineKey other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(CatalogRev, StringComparer.Ordinal);
            hc.Add(ScenarioId, StringComparer.Ordinal);
            hc.Add(Seed);
            hc.Add(VariantTag, StringComparer.Ordinal);
            hc.Add(SideCount);
            hc.Add(GateEnabled);
            hc.Add(GateMaxUnitsPerTick);
            hc.Add(TickCount);
            hc.Add(MaxTicks);
            hc.Add(StartingHull, StringComparer.Ordinal);
            return hc.ToHashCode();
        }
    }

    private static readonly ConcurrentDictionary<PassiveBaselineKey, double[]> s_passiveBaselineCache =
        new ConcurrentDictionary<PassiveBaselineKey, double[]>();

    private MatchFixture _currentFixture;
    private string _currentRunDir;
    private int _fixtureCounter;
    private int? _dominator;
    private double _simTime;
    private long _tickCount;
    private bool _disposed;

    public VerseConfig Config => _config;
    public bool IsCompleted => _dominator.HasValue;
    public double SimTime => _simTime;
    public long TickCount => _tickCount;

    public AetheriaNjordrWorld World => _world ?? throw new InvalidOperationException("Host has not been initialized for a fixture.");
    public LocalAuthorityGate Gate => _gate ?? throw new InvalidOperationException("Host has not been initialized for a fixture.");

    public AetheriaStrategicHost(string root, VerseConfig config, AetheriaGateConfig gateConfig = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("Root cannot be null or whitespace.", nameof(root));
        }

        _config = config ?? throw new ArgumentNullException(nameof(config));
        if (!string.Equals(_config.VerseId, DefaultVerseId, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Expected VerseId '{DefaultVerseId}', got '{_config.VerseId}'.", nameof(config));
        }

        if (_config.FixedDt != DefaultFixedDt)
        {
            throw new ArgumentException($"Expected FixedDt {DefaultFixedDt}, got {_config.FixedDt}.", nameof(config));
        }

        _root = root;
        _gateConfig = gateConfig ?? AetheriaGateConfig.Closed;

        _hostScratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aetheria-strategic-host-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            _composedCatalogPath = AetherDb.ComposeBooted(_root, _hostScratchDir);
            using var probeCache = AetheriaStores.Open(_composedCatalogPath, catalogWritable: false, kindlessStation: _ => { });
            _settings = AetherDb.LoadSettings(probeCache, _root);
            _startingHull = !string.IsNullOrWhiteSpace(_settings.StartingHullName)
                ? _settings.StartingHullName.Trim()
                : AetheriaNjordrWorld.ReadStartingHullName(probeCache, _root);
        }
        catch
        {
            try { Directory.Delete(_hostScratchDir, recursive: true); } catch (IOException) { }
            throw;
        }
    }

    public static string ComputeOntologyDigest(
        int sideCount,
        string scenarioId = "demo-terminus",
        string gateMode = "closed")
    {
        if (sideCount < 1) throw new ArgumentOutOfRangeException(nameof(sideCount), "SideCount must be >= 1.");
        if (string.IsNullOrWhiteSpace(scenarioId)) throw new ArgumentException("ScenarioId cannot be null or whitespace.", nameof(scenarioId));
        if (string.IsNullOrWhiteSpace(gateMode)) throw new ArgumentException("GateMode cannot be null or whitespace.", nameof(gateMode));

        NjordrDigest digest = NjordrDigest.Create(OntologyDomainTag);
        digest.WriteInt32(DefaultVerseRev);
        digest.WriteInt64(DefaultMaxTicks);
        digest.WriteInt32(7500); // dominationZoneBps
        digest.WriteInt64(100_000L); // initialCreditsPerCell
        digest.WriteInt32(500); // spreadBps
        digest.WriteInt32(400); // weightTerritory
        digest.WriteInt32(300); // weightWelfare
        digest.WriteInt32(150); // weightOutput
        digest.WriteInt32(100); // weightWealth
        digest.WriteInt32(50); // weightCapital
        digest.WriteInt32(sideCount);
        digest.WriteString(scenarioId);
        digest.WriteString(gateMode);
        digest.WriteString("passive-delta");
        return $"{digest.Finish():x16}";
    }

    public static VerseConfig CreateDefaultVerseConfig(
        int sideCount,
        string codeRev,
        string catalogRev,
        double cpuBudgetMs = 0.0,
        CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory,
        string leagueId = DefaultLeagueId,
        string gateMode = "closed",
        string scenarioId = "demo-terminus")
    {
        string ontologyDigest = ComputeOntologyDigest(sideCount, scenarioId, gateMode);
        return new VerseConfig(
            verseId: DefaultVerseId,
            revision: DefaultVerseRev,
            leagueId: leagueId,
            codeRev: codeRev,
            catalogRev: catalogRev,
            hostClass: HostDeterminismClass.Current(),
            roster: VerseRosterSpec.Symmetric(sideCount, unitsPerSide: 1, roleId: "contender"),
            maxSimSeconds: DefaultMaxSimSeconds,
            fixedDt: DefaultFixedDt,
            cpuBudgetMs: cpuBudgetMs,
            cpuPolicy: cpuPolicy,
            ontologyDigest: ontologyDigest);
    }

    public static string ComputeBootedCatalogSha256(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("Root cannot be null or whitespace.", nameof(root));
        }

        using var assets = AetheriaArenaAssets.Load(root);
        return assets.CatalogRev;
    }

    public static QuartermasterConfig CreateCatalogQuartermasterConfig(
        string root,
        QuartermasterActions actions = QuartermasterActions.All,
        TickMinutes? cadence = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("Root cannot be null or whitespace.", nameof(root));
        }

        using var db = AetherDb.OpenBooted(root: root);
        CultCache cache = db.Cache;

        var outsidePrices = new Dictionary<CultRecordKey, long>();
        foreach (OutsideMarketData market in cache.GetAll<OutsideMarketData>()
            .OrderBy(m => cache.RefOf(m).Key.Value, StringComparer.Ordinal))
        {
            if (market.Rows == null) continue;
            for (int i = 0; i < market.Rows.Count; i++)
            {
                OutsideMarketRow row = market.Rows[i];
                if (row != null && row.Commodity.IsSet() && row.Price > 0 && !outsidePrices.ContainsKey(row.Commodity.Key))
                {
                    outsidePrices[row.Commodity.Key] = row.Price;
                }
            }
        }

        var baseBands = new SortedDictionary<CommodityKey, PriceBand>();
        foreach (SimpleCommodityData commodity in cache.GetAll<SimpleCommodityData>()
            .OrderBy(c => cache.RefOf(c).Key.Value, StringComparer.Ordinal))
        {
            CultRecordKey recKey = cache.RefOf(commodity).Key;
            long rawPrice = outsidePrices.TryGetValue(recKey, out long extPrice) && extPrice > 0L
                ? extPrice
                : commodity.Price;
            long anchor = Math.Max(1L, rawPrice);
            long minPrice = Math.Max(1L, anchor / 2L);
            long maxPrice = Math.Max(minPrice, anchor * 2L);
            var key = new CommodityKey(new ImportKey("aetheria.item", recKey.Value));
            baseBands[key] = new PriceBand(minPrice, maxPrice, 20L);
        }

        return new QuartermasterConfig(baseBands, actions: actions, cadence: cadence ?? TickMinutes.OneMinute);
    }

    public static ulong DeriveRootSeed(MatchFixture fixture)
    {
        if (fixture == null) throw new ArgumentNullException(nameof(fixture));
        NjordrDigest digest = NjordrDigest.Create("aetheria.strategic.root-seed.v1");
        digest.WriteInt32(fixture.Seed);
        digest.WriteString(fixture.ScenarioId);
        digest.WriteString(fixture.VariantTag);
        return digest.Finish();
    }

    public void InitializeForFixture(MatchFixture fixture, IReadOnlyList<IStrategicBrain> sideBrains)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaStrategicHost));
        if (fixture == null) throw new ArgumentNullException(nameof(fixture));
        if (sideBrains == null) throw new ArgumentNullException(nameof(sideBrains));

        int sideCount = _config.Roster.SideCount;
        if (fixture.Sides.Length != sideCount)
        {
            throw new ArgumentException($"Fixture side count {fixture.Sides.Length} does not match Roster.SideCount {sideCount}.", nameof(fixture));
        }

        if (sideBrains.Count != sideCount)
        {
            throw new ArgumentException($"Expected {sideCount} side brains, got {sideBrains.Count}.", nameof(sideBrains));
        }

        InitializeForFixtureCore(
            fixture,
            (sideId, _, _, _) => sideBrains[sideId] ?? throw new ArgumentException($"Side brain at index {sideId} is null.", nameof(sideBrains)));
    }

    public void InitializeForFixture(
        MatchFixture fixture,
        Func<int, Faction, IReadOnlyList<ActorKey>, IReadOnlySet<PlaceKey>, IStrategicBrain> sideBrainFactory)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaStrategicHost));
        if (fixture == null) throw new ArgumentNullException(nameof(fixture));
        if (sideBrainFactory == null) throw new ArgumentNullException(nameof(sideBrainFactory));

        int sideCount = _config.Roster.SideCount;
        if (fixture.Sides.Length != sideCount)
        {
            throw new ArgumentException($"Fixture side count {fixture.Sides.Length} does not match Roster.SideCount {sideCount}.", nameof(fixture));
        }

        InitializeForFixtureCore(fixture, sideBrainFactory);
    }

    private void InitializeForFixtureCore(
        MatchFixture fixture,
        Func<int, Faction, IReadOnlyList<ActorKey>, IReadOnlySet<PlaceKey>, IStrategicBrain> sideBrainFactory)
    {
        int sideCount = _config.Roster.SideCount;
        ResetCurrentWorld();
        _currentFixture = fixture;

        try
        {
            _fixtureCounter++;
            _currentRunDir = Directory.CreateDirectory(Path.Combine(_hostScratchDir, $"run-{_fixtureCounter}")).FullName;
            string runCcPath = Path.Combine(_currentRunDir, "run.cc");

            ulong rootSeed = DeriveRootSeed(fixture);
            var matchRules = new NjordrMatchRules(_config.MaxTicks, 0.75);

            _world = new AetheriaNjordrWorld(
                _root,
                _composedCatalogPath,
                runCcPath,
                fixture,
                rootSeed,
                authored: null,
                startingHull: _startingHull,
                matchRules: matchRules,
                gateConfig: _gateConfig,
                settings: _settings);

            _gate = _world.CreateInitialGate();
            _driver = new NjordrTickDriver(_world, _gate, rootSeed, TickMinutes.OneMinute, matchRules);

            _activeBrains = new IStrategicBrain[sideCount];
            _forfeited = new bool[sideCount];
            _actorToSide.Clear();
            _allOffices.Clear();
            _officeToSide.Clear();
            _recordedCommands.Clear();
            _systemEvents.Clear();

            var sideActors = new ActorKey[sideCount];
            for (int s = 0; s < sideCount; s++)
            {
                sideActors[s] = _world.GetSideActor(s);
            }

            for (int s = 0; s < sideCount; s++)
            {
                ActorKey actor = sideActors[s];
                Faction faction = _world.GetSideFaction(s);

                var peerActors = new List<ActorKey>(Math.Max(0, sideCount - 1));
                for (int other = 0; other < sideCount; other++)
                {
                    if (other != s)
                    {
                        peerActors.Add(sideActors[other]);
                    }
                }
                peerActors.Sort();

                var protectedSet = new HashSet<PlaceKey>();
                PlaceKey? capital = _world.GetSideCapital(s);
                if (capital.HasValue)
                {
                    protectedSet.Add(capital.Value);
                }

                IStrategicBrain brain = sideBrainFactory(
                    s,
                    faction,
                    Array.AsReadOnly(peerActors.ToArray()),
                    new ReadOnlySet<PlaceKey>(protectedSet));
                _activeBrains[s] = brain ?? throw new ArgumentException($"Side brain factory returned null at index {s}.", nameof(sideBrainFactory));

                _actorToSide[actor] = s;

                for (int c = 0; c < _world.ContestedCells.Count; c++)
                {
                    OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, _world.ContestedCells[c]);
                    _allOffices.Add(office);
                    _officeToSide[office] = s;
                }
            }

            _dominator = null;
            _simTime = 0.0;
            _tickCount = 0L;
        }
        catch
        {
            ResetCurrentWorld();
            _activeBrains = Array.Empty<IStrategicBrain>();
            _forfeited = Array.Empty<bool>();
            _actorToSide.Clear();
            _allOffices.Clear();
            _officeToSide.Clear();
            _recordedCommands.Clear();
            _systemEvents.Clear();
            _dominator = null;
            _simTime = 0.0;
            _tickCount = 0L;
            throw;
        }
    }

    public void Step(double fixedDt, SlotDecisionMeter decisionMeter = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaStrategicHost));
        if (_world == null || _gate == null || _driver == null)
        {
            throw new InvalidOperationException("Host must be initialized via InitializeForFixture before Step.");
        }

        if (fixedDt != _config.FixedDt)
        {
            throw new ArgumentException($"Expected fixedDt == {_config.FixedDt}, got {fixedDt}.", nameof(fixedDt));
        }

        var brainsByOffice = new Dictionary<OfficeKey, IStrategicBrain>(_allOffices.Count);
        var sideProxies = new MeteredBrainProxy[_config.Roster.SideCount];
        for (int s = 0; s < sideProxies.Length; s++)
        {
            sideProxies[s] = new MeteredBrainProxy(this, s, decisionMeter);
        }

        for (int i = 0; i < _allOffices.Count; i++)
        {
            OfficeKey office = _allOffices[i];
            int sideId = _officeToSide[office];
            brainsByOffice[office] = sideProxies[sideId];
        }

        NjordrTickResult tickResult = _driver.Step(brainsByOffice);
        _tickCount = tickResult.Tick;
        _simTime = _tickCount * _config.FixedDt;

        for (int i = 0; i < tickResult.AdmittedOrders.Count; i++)
        {
            StrategicOrder order = tickResult.AdmittedOrders[i];
            if (_actorToSide.TryGetValue(order.Actor, out int sideId))
            {
                _world.RecordOrderAdmitted(sideId);
                _recordedCommands.Add(new RecordedSideCommand(
                    sideId,
                    EncodeCommand(tickResult.Tick, tickResult.Now.Value, order)));
            }
        }

        for (int i = 0; i < tickResult.DeniedOrders.Count; i++)
        {
            DeniedOrder denied = tickResult.DeniedOrders[i];
            if (denied.Actor.HasValue && _actorToSide.TryGetValue(denied.Actor.Value, out int sideId))
            {
                _world.RecordOrderDenied(sideId);
            }
        }

        for (int i = 0; i < tickResult.AppliedTransfers.Count; i++)
        {
            OwnershipTransferApplied transfer = tickResult.AppliedTransfers[i];
            if (_actorToSide.TryGetValue(transfer.NewOwner, out int sideId))
            {
                _world.RecordTransferApplied(sideId);

                if (!transfer.AssignedOffice.HasValue)
                {
                    CellKey placeCell = _world.GetPlaceCell(transfer.Place);
                    OfficeKey officeKey = AetheriaNjordrWorld.OfficeKeyFor(transfer.NewOwner, placeCell);
                    if (_gate.TryGetOffice(officeKey, out _))
                    {
                        _gate.GrantPlace(officeKey, transfer.Place);
                    }
                }
            }

            _systemEvents.Add(new RecordedSystemEvent(
                tickResult.Tick,
                RecordedSystemEventKind.HostDiagnostic,
                EncodeOwnershipTransferEvent(transfer)));
        }

        HashSet<CommitmentKey> admittedSettlementCommitments = null;
        for (int i = 0; i < tickResult.AdmittedOrders.Count; i++)
        {
            StrategicOrder admitted = tickResult.AdmittedOrders[i];
            if (admitted.Payload is ContractSettlementOrder)
            {
                admittedSettlementCommitments ??= new HashSet<CommitmentKey>();
                admittedSettlementCommitments.Add(admitted.Commitment);
            }
        }

        IReadOnlyList<CommitmentKey> fulfilled = _world.DrainFulfilledObligations(admittedSettlementCommitments);
        for (int i = 0; i < fulfilled.Count; i++)
        {
            CommitmentKey ck = fulfilled[i];
            if (_gate.TryGetCommitment(ck, out CommitmentRecord rec) &&
                rec != null &&
                rec.Status == CommitmentStatus.Active)
            {
                _gate.DischargeCommitment(ck, CommitmentStatus.Discharged);
            }
        }

        if (!_dominator.HasValue && _world.CheckDomination(out int? winnerSide, out byte domReason) && winnerSide.HasValue)
        {
            _dominator = winnerSide.Value;
            _world.SetDominator(winnerSide.Value);
            _systemEvents.Add(new RecordedSystemEvent(
                tickResult.Tick,
                RecordedSystemEventKind.MatchCompleted,
                EncodeMatchCompletedEvent(winnerSide.Value, tickResult.Tick, domReason)));
        }
    }

    public void OnSideForfeited(int sideId)
    {
        if (_world == null)
        {
            throw new InvalidOperationException("Host must be initialized before OnSideForfeited.");
        }

        if ((uint)sideId >= (uint)_forfeited.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(sideId));
        }

        if (!_forfeited[sideId])
        {
            _forfeited[sideId] = true;
            _activeBrains[sideId] = PassiveBaselineBrain.Instance;
            _systemEvents.Add(new RecordedSystemEvent(
                _tickCount,
                RecordedSystemEventKind.SideForfeited,
                EncodeSideForfeitedEvent(sideId, _tickCount)));
        }
    }

    private double[] GetOrComputePassiveBaselineScores()
    {
        int sideCount = _config.Roster.SideCount;
        var currentScores = new double[sideCount];
        bool allPassive = !_dominator.HasValue;
        for (int s = 0; s < sideCount; s++)
        {
            IReadOnlyDictionary<string, double> metrics = _world.GetSideMetrics(s);
            currentScores[s] = metrics["economic_power_score"];
            if (_forfeited[s] ||
                metrics["orders_admitted"] > 0.0 ||
                metrics["orders_denied"] > 0.0)
            {
                allPassive = false;
            }
        }

        if (_tickCount == 0L || allPassive)
        {
            return currentScores;
        }

        var key = new PassiveBaselineKey(
            _config.CatalogRev ?? string.Empty,
            _currentFixture.ScenarioId ?? string.Empty,
            _currentFixture.Seed,
            _currentFixture.VariantTag ?? string.Empty,
            sideCount,
            _gateConfig.Enabled,
            _gateConfig.MaxUnitsPerTick,
            _tickCount,
            _config.MaxTicks,
            _startingHull ?? string.Empty);

        return s_passiveBaselineCache.GetOrAdd(key, ComputePassiveBaselineScores);
    }

    private double[] ComputePassiveBaselineScores(PassiveBaselineKey key)
    {
        string baselineDir = Directory.CreateDirectory(
            Path.Combine(_hostScratchDir, "baseline-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string runCcPath = Path.Combine(baselineDir, "run.cc");
            ulong rootSeed = DeriveRootSeed(_currentFixture);
            var matchRules = new NjordrMatchRules(_config.MaxTicks, 0.75);

            using var baselineWorld = new AetheriaNjordrWorld(
                _root,
                _composedCatalogPath,
                runCcPath,
                _currentFixture,
                rootSeed,
                authored: null,
                startingHull: _startingHull,
                matchRules: matchRules,
                gateConfig: _gateConfig,
                settings: _settings);

            LocalAuthorityGate baselineGate = baselineWorld.CreateInitialGate();
            var baselineDriver = new NjordrTickDriver(
                baselineWorld,
                baselineGate,
                rootSeed,
                TickMinutes.OneMinute,
                matchRules);

            var brainsByOffice = new Dictionary<OfficeKey, IStrategicBrain>();
            for (int s = 0; s < key.SideCount; s++)
            {
                ActorKey actor = baselineWorld.GetSideActor(s);
                for (int c = 0; c < baselineWorld.ContestedCells.Count; c++)
                {
                    OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, baselineWorld.ContestedCells[c]);
                    brainsByOffice[office] = PassiveBaselineBrain.Instance;
                }
            }

            for (long t = 0L; t < key.TickCount; t++)
            {
                baselineDriver.Step(brainsByOffice);
            }

            var scores = new double[key.SideCount];
            for (int s = 0; s < key.SideCount; s++)
            {
                scores[s] = baselineWorld.GetSideMetrics(s)["economic_power_score"];
            }
            return scores;
        }
        finally
        {
            try { Directory.Delete(baselineDir, recursive: true); } catch (IOException) { }
        }
    }

    public IReadOnlyList<int> GetPlacements()
    {
        if (_world == null)
        {
            throw new InvalidOperationException("Host must be initialized before GetPlacements.");
        }

        int sideCount = _config.Roster.SideCount;
        var scores = new double[sideCount];
        for (int s = 0; s < sideCount; s++)
        {
            scores[s] = _world.GetSideMetrics(s)["economic_power_score"];
        }

        double[] passiveScores = GetOrComputePassiveBaselineScores();
        var deltas = new double[sideCount];
        for (int s = 0; s < sideCount; s++)
        {
            deltas[s] = scores[s] - passiveScores[s];
        }

        var order = Enumerable.Range(0, sideCount)
            .OrderByDescending(s => _dominator.HasValue && _dominator.Value == s ? 1 : 0)
            .ThenByDescending(s => deltas[s])
            .ThenBy(s => s)
            .ToArray();

        var placements = new int[sideCount];
        for (int i = 0; i < order.Length; i++)
        {
            int side = order[i];
            if (_dominator.HasValue && side == _dominator.Value)
            {
                placements[side] = 1;
                continue;
            }

            if (i == 0)
            {
                placements[side] = 1;
            }
            else
            {
                int prevSide = order[i - 1];
                bool prevIsDom = _dominator.HasValue && prevSide == _dominator.Value;
                if (!prevIsDom && deltas[side] == deltas[prevSide])
                {
                    placements[side] = placements[prevSide];
                }
                else
                {
                    placements[side] = i + 1;
                }
            }
        }

        return placements;
    }

    public ulong ComputeStateDigest()
    {
        if (_world == null || _gate == null)
        {
            throw new InvalidOperationException("Host must be initialized before ComputeStateDigest.");
        }

        NjordrDigest digest = NjordrDigest.Create("aetheria.strategic.host.v1");
        digest.WriteInt64(_tickCount);
        digest.WriteUInt64(_world.ComputeWorldEconomyDigest());
        digest.WriteUInt64(_gate.ComputeStateDigest());
        digest.WriteInt32(_forfeited.Length);
        for (int i = 0; i < _forfeited.Length; i++)
        {
            digest.WriteBool(_forfeited[i]);
        }

        digest.WriteBool(_dominator.HasValue);
        if (_dominator.HasValue)
        {
            digest.WriteInt32(_dominator.Value);
        }

        return digest.Finish();
    }

    public IReadOnlyDictionary<string, double> ReadMetrics(int sideId)
    {
        if (_world == null)
        {
            throw new InvalidOperationException("Host must be initialized before ReadMetrics.");
        }

        IReadOnlyDictionary<string, double> raw = _world.GetSideMetrics(sideId);
        double[] passiveScores = GetOrComputePassiveBaselineScores();
        double score = raw["economic_power_score"];
        double passiveScore = passiveScores[sideId];

        var merged = new Dictionary<string, double>(raw.Count + 2, StringComparer.Ordinal);
        foreach (KeyValuePair<string, double> kvp in raw)
        {
            merged[kvp.Key] = kvp.Value;
        }
        merged["passive_baseline_score"] = passiveScore;
        merged["economic_power_delta"] = score - passiveScore;
        return merged;
    }

    public IReadOnlyList<RecordedSideCommand> DrainRecordedCommands()
    {
        if (_recordedCommands.Count == 0)
        {
            return Array.Empty<RecordedSideCommand>();
        }

        RecordedSideCommand[] copy = _recordedCommands.ToArray();
        _recordedCommands.Clear();
        return copy;
    }

    public IReadOnlyList<RecordedSystemEvent> DrainSystemEvents()
    {
        if (_systemEvents.Count == 0)
        {
            return Array.Empty<RecordedSystemEvent>();
        }

        RecordedSystemEvent[] copy = _systemEvents.ToArray();
        _systemEvents.Clear();
        return copy;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetCurrentWorld();
        try { Directory.Delete(_hostScratchDir, recursive: true); } catch (IOException) { }
    }

    private void ResetCurrentWorld()
    {
        _currentFixture = null;
        _driver = null;
        _gate = null;
        if (_world != null)
        {
            _world.Dispose();
            _world = null;
        }

        if (_currentRunDir != null)
        {
            try { Directory.Delete(_currentRunDir, recursive: true); } catch (IOException) { }
            _currentRunDir = null;
        }
    }

    private static byte[] EncodeCommand(long tick, long nowMinutes, StrategicOrder order)
    {
        NjordrDigest d = NjordrDigest.Create();
        order.WriteTo(ref d);
        ulong orderDigest = d.Finish();

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Utf8NoBom, leaveOpen: true);
        writer.Write(CmdWireTag);
        writer.Write(tick);
        writer.Write(nowMinutes);
        writer.Write(orderDigest);
        writer.Write((int)order.Payload.Kind);
        writer.Write(order.Id.ToString());
        writer.Write(order.Commitment.ToString());
        writer.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeOwnershipTransferEvent(OwnershipTransferApplied transfer)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Utf8NoBom, leaveOpen: true);
        writer.Write(EvtWireTag);
        writer.Write((byte)1);
        writer.Write(transfer.Place.ToString());
        writer.Write(transfer.PreviousOwner?.ToString() ?? string.Empty);
        writer.Write(transfer.NewOwner.ToString());
        writer.Write(transfer.CauseOrder?.ToString() ?? string.Empty);
        writer.Write(transfer.AssignedOffice?.ToString() ?? string.Empty);
        writer.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeMatchCompletedEvent(int winnerSide, long tick, byte reason)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Utf8NoBom, leaveOpen: true);
        writer.Write(EvtWireTag);
        writer.Write((byte)2);
        writer.Write(winnerSide);
        writer.Write(tick);
        writer.Write(reason);
        writer.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeSideForfeitedEvent(int sideId, long tick)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Utf8NoBom, leaveOpen: true);
        writer.Write(EvtWireTag);
        writer.Write((byte)3);
        writer.Write(sideId);
        writer.Write(tick);
        writer.Flush();
        return ms.ToArray();
    }
}
