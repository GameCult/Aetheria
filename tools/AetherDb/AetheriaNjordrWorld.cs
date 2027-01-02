using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Numerics;
using CultMath;
using GameCult.Caching;
using GameCult.Njordr;
using GameCult.Valhalla;
using UniRx;

public sealed class AetheriaGateConfig
{
    public bool Enabled { get; }
    public long MaxUnitsPerTick { get; }

    public AetheriaGateConfig(bool enabled = false, long maxUnitsPerTick = 0L)
    {
        if (maxUnitsPerTick < 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUnitsPerTick), "MaxUnitsPerTick must be >= 0.");
        }

        Enabled = enabled;
        MaxUnitsPerTick = maxUnitsPerTick;
    }

    public static readonly AetheriaGateConfig Closed = new AetheriaGateConfig(false, 0L);
}

public readonly struct OrderExecutionRejection
{
    public OrderId OrderId { get; }
    public OrderKind OrderKind { get; }
    public PlaceKey PlaceKey { get; }
    public StationCommandRefusal Refusal { get; }
    public string Detail { get; }

    public OrderExecutionRejection(
        OrderId orderId,
        OrderKind orderKind,
        PlaceKey placeKey,
        StationCommandRefusal refusal,
        string detail)
    {
        OrderId = orderId;
        OrderKind = orderKind;
        PlaceKey = placeKey;
        Refusal = refusal;
        Detail = detail ?? string.Empty;
    }
}

public sealed class AetheriaNjordrWorld : INjordrWorld, IDisposable
{
    public const string ItemSchema = "aetheria.item";
    public const string RecipeSchema = "aetheria.recipe";
    public static readonly ImportKey SolCurrency = new ImportKey("aetheria.currency", "sol");

    public static ImportKey ToItemImportKey(CultRecordKey recordKey) => new ImportKey(ItemSchema, recordKey.Value);
    public static ImportKey ToRecipeImportKey(CultRecordKey recordKey) => new ImportKey(RecipeSchema, recordKey.Value);

    private const long InitialCreditsPerCell = 100_000L;
    private const int DefaultSpreadBps = 500;
    private const long DefaultTargetStock = 20L;
    private const long MaxPriceBandTargetStock = 100_000L;

    private static readonly OrderKind[] AllPermittedOrderKinds =
    {
        OrderKind.FacilitySetting,
        OrderKind.PopulationRation,
        OrderKind.BuildOrRemoveGear,
        OrderKind.PriceBand,
        OrderKind.PostObligation,
        OrderKind.Haul,
        OrderKind.LaborAction,
        OrderKind.Trade,
        OrderKind.TransferOwnership,
        OrderKind.CapacityReservation,
        OrderKind.ContractSettlement
    };

    private sealed class CommodityEntry
    {
        public CultRecordKey RecordKey { get; }
        public CommodityKey Key { get; }
        public SimpleCommodityData Data { get; }
        public long CatalogAnchorPrice { get; }

        public CommodityEntry(CultRecordKey recordKey, CommodityKey key, SimpleCommodityData data, long catalogAnchorPrice)
        {
            RecordKey = recordKey;
            Key = key;
            Data = data;
            CatalogAnchorPrice = catalogAnchorPrice;
        }
    }

    private readonly struct PlaceCommodityKey : IComparable<PlaceCommodityKey>
    {
        public PlaceKey Place { get; }
        public CommodityKey Commodity { get; }

        public PlaceCommodityKey(PlaceKey place, CommodityKey commodity)
        {
            Place = place;
            Commodity = commodity;
        }

        public int CompareTo(PlaceCommodityKey other)
        {
            int cmp = Place.CompareTo(other.Place);
            return cmp != 0 ? cmp : Commodity.CompareTo(other.Commodity);
        }
    }

    internal sealed class TrackedObligation
    {
        public CommitmentKey Key { get; }
        public PlaceKey IssuingPlace { get; }
        public CommodityKey? Commodity { get; }
        public long Quantity { get; }
        public long BaselineStock { get; }

        public TrackedObligation(CommitmentKey key, PlaceKey issuingPlace, CommodityKey? commodity, long quantity, long baselineStock)
        {
            Key = key;
            IssuingPlace = issuingPlace;
            Commodity = commodity;
            Quantity = quantity;
            BaselineStock = baselineStock;
        }
    }

    private readonly CultCache _cache;
    private readonly ItemManager _items;
    private readonly Galaxy _galaxy;
    private readonly NjordrLedger _ledger;
    private readonly NjordrMatchRules _matchRules;
    private readonly AetheriaGateConfig _gateConfig;
    private readonly int _sideCount;
    private readonly int _dominationZoneBps;

    private readonly ActorKey[] _sideActors;
    private readonly PlaceKey?[] _sideCapitals;
    private readonly Dictionary<ActorKey, int> _actorToSide = new Dictionary<ActorKey, int>();
    private readonly Dictionary<ActorKey, Faction> _actorToFaction = new Dictionary<ActorKey, Faction>();

    private readonly SortedDictionary<PlaceKey, CellKey> _placeCells = new SortedDictionary<PlaceKey, CellKey>();
    private readonly SortedDictionary<PlaceKey, OrbitalEntity> _stationEntities = new SortedDictionary<PlaceKey, OrbitalEntity>();
    private readonly Dictionary<OrbitalEntity, PlaceKey> _entityToPlace = new Dictionary<OrbitalEntity, PlaceKey>();
    private readonly Dictionary<PlaceKey, Zone> _stationZones = new Dictionary<PlaceKey, Zone>();
    private readonly List<IDisposable> _stationRemovalSubs = new List<IDisposable>();
    private readonly SortedDictionary<PlaceKey, ActorKey> _stationOwners = new SortedDictionary<PlaceKey, ActorKey>();
    private readonly SortedDictionary<CellKey, List<PlaceKey>> _placesByCell = new SortedDictionary<CellKey, List<PlaceKey>>();
    private readonly List<CellKey> _allCells = new List<CellKey>();
    private readonly List<CellKey> _contestedCells = new List<CellKey>();
    public const long StalledGiftGraceTicks = 5L;

    private readonly struct StalledGiftImmunity
    {
        public readonly ActorKey Owner;
        public readonly long GraceUntilTick;
        public readonly bool StalledDuringGrace;

        public StalledGiftImmunity(ActorKey owner, long graceUntilTick, bool stalledDuringGrace)
        {
            Owner = owner;
            GraceUntilTick = graceUntilTick;
            StalledDuringGrace = stalledDuringGrace;
        }
    }

    private readonly bool[] _genesisContestedDominanceSides;
    private readonly int[] _genesisContestedZones;
    private readonly bool[] _sideGainedStation;

    private readonly List<CommodityEntry> _commodities = new List<CommodityEntry>();
    private readonly Dictionary<CultRecordKey, CommodityEntry> _commodityByRecord = new Dictionary<CultRecordKey, CommodityEntry>();
    private readonly Dictionary<CommodityKey, CommodityEntry> _commodityByNjordr = new Dictionary<CommodityKey, CommodityEntry>();
    private readonly SortedDictionary<PlaceKey, SortedSet<CommodityKey>> _configuredMarketsByPlace =
        new SortedDictionary<PlaceKey, SortedSet<CommodityKey>>();

    private readonly long[] _industrialOutputBySide;
    private readonly double[] _welfareSumBySide;
    private readonly int[] _genesisWelfareUnitsBySide;
    private readonly Dictionary<PlaceKey, int> _stationGenesisWelfareUnits = new Dictionary<PlaceKey, int>();
    private readonly long[] _ordersAdmittedBySide;
    private readonly long[] _ordersDeniedBySide;
    private readonly long[] _tradesSettledBySide;
    private readonly long[] _haulsSettledBySide;
    private readonly long[] _transfersAppliedBySide;
    private readonly SortedDictionary<OrderKind, long> _unwiredOrderCounts = new SortedDictionary<OrderKind, long>();

    public const string LegacyActiveZonePinId = "host:active-zone";

    private readonly WarmZoneManager _warmZones;
    private readonly Dictionary<PlaceKey, long> _lastAccountedProducedUnits = new Dictionary<PlaceKey, long>();
    private readonly IReadOnlyDictionary<CultRecordKey, BuildBill> _fallbackBuildBills;
    private readonly Dictionary<PlaceKey, long> _lastSyncedCargoRevision = new Dictionary<PlaceKey, long>();
    private readonly Dictionary<PlaceCommodityKey, PriceQuote> _lastPublishedQuotes = new Dictionary<PlaceCommodityKey, PriceQuote>();
    private readonly List<OrderExecutionRejection> _lastTickRejections = new List<OrderExecutionRejection>();
    private long _reactiveSyncSeq;

    private readonly SortedDictionary<CommitmentKey, TrackedObligation> _openObligations =
        new SortedDictionary<CommitmentKey, TrackedObligation>();
    private readonly SortedSet<CommitmentKey> _pendingContractSettlements = new SortedSet<CommitmentKey>();
    private readonly HashSet<PlaceKey> _sameTickOwnershipFlipped = new HashSet<PlaceKey>();
    private readonly SortedDictionary<PlaceKey, StalledGiftImmunity> _stalledGiftImmune = new SortedDictionary<PlaceKey, StalledGiftImmunity>();
    private readonly Dictionary<PlaceKey, uint> _tickRecordOrdinals = new Dictionary<PlaceKey, uint>();

    private readonly bool _allowInstantHaulOrders;
    private IReadOnlyList<StrategicRecord> _lastTickFacts = Array.Empty<StrategicRecord>();
    private LocalAuthorityGate _gate;
    private Func<CommitmentKey, long?> _commitmentEscrowLookup;
    private long _tickCount;
    private int? _dominatorSide;
    private bool _disposed;

    public NjordrLedger Ledger => _ledger;
    public Galaxy Galaxy => _galaxy;
    public WarmZoneManager WarmZones => _warmZones;
    public double SimTime => _warmZones.SimTime;
    public int SideCount => _sideCount;
    public long TickCount => _tickCount;
    public int? ActiveZoneIndex =>
        _warmZones.GetPinnedZoneFor(LegacyActiveZonePinId)
        ?? (_warmZones.WarmZoneIndices.Count > 0 ? (int?)_warmZones.WarmZoneIndices[0] : null);
    public int ContestedZoneCount => _contestedCells.Count;
    public IReadOnlyList<CellKey> ContestedCells => _contestedCells;
    public IReadOnlyDictionary<OrderKind, long> UnwiredOrderCounts => _unwiredOrderCounts;
    public IReadOnlyList<OrderExecutionRejection> LastTickRejections => _lastTickRejections;
    internal IReadOnlyList<StrategicRecord> LastTickFacts => _lastTickFacts;
    public event Action<PlaceKey, CommodityKey, PriceQuote> PriceQuoteChanged;
    internal CultCache Cache => _cache;
    internal ItemManager Items => _items;
    internal IReadOnlyList<CellKey> AllCells => _allCells;
    internal OrbitalEntity GetStationEntity(PlaceKey place) => _stationEntities[place];

    internal IReadOnlyList<ActorKey> GetAllActors()
    {
        var actors = _actorToFaction.Keys.ToArray();
        Array.Sort(actors);
        return actors;
    }

    internal int GetCellZoneIndex(CellKey cell)
    {
        int idx = _allCells.IndexOf(cell);
        if (idx < 0)
        {
            throw new KeyNotFoundException($"Cell '{cell}' is not in this world.");
        }

        return idx;
    }

    internal string GetStationOrbitKey(PlaceKey place)
    {
        OrbitalEntity station = _stationEntities[place];
        if (!station.OrbitData.IsSet())
        {
            throw new InvalidOperationException($"Station '{place}' has unset OrbitData.");
        }

        return station.OrbitData.Value;
    }

    internal bool TryGetPlaceById(string placeId, out PlaceKey place)
    {
        place = default;
        if (string.IsNullOrWhiteSpace(placeId)) return false;
        string trimmed = placeId.Trim();
        foreach (KeyValuePair<PlaceKey, OrbitalEntity> kv in _stationEntities)
        {
            if (string.Equals(kv.Key.Import.Record, trimmed, StringComparison.Ordinal) ||
                string.Equals(kv.Key.ToString(), trimmed, StringComparison.Ordinal) ||
                (kv.Value != null && kv.Value.OrbitData.IsSet() &&
                 string.Equals(kv.Value.OrbitData.Value, trimmed, StringComparison.Ordinal)))
            {
                place = kv.Key;
                return true;
            }
        }
        return false;
    }

    internal bool TryGetCommodityByRecord(CultRecordKey recordKey, out CommodityKey commodity)
    {
        if (recordKey.IsSet() && _commodityByRecord.TryGetValue(recordKey, out CommodityEntry entry))
        {
            commodity = entry.Key;
            return true;
        }
        commodity = default;
        return false;
    }

    internal IReadOnlyCollection<CommodityKey> GetConfiguredMarkets(PlaceKey place)
    {
        return _configuredMarketsByPlace.TryGetValue(place, out SortedSet<CommodityKey> markets)
            ? markets
            : (IReadOnlyCollection<CommodityKey>)Array.Empty<CommodityKey>();
    }

    internal IReadOnlyList<TrackedObligation> GetOpenObligations(ActorKey ownerActor)
    {
        if (_openObligations.Count == 0)
            return Array.Empty<TrackedObligation>();

        var result = new List<TrackedObligation>();
        foreach (TrackedObligation ob in _openObligations.Values)
        {
            if (!IsStationLive(ob.IssuingPlace)) continue;
            if (_stationOwners.TryGetValue(ob.IssuingPlace, out ActorKey owner) && owner == ownerActor)
                result.Add(ob);
        }
        return result;
    }

    internal Faction GetActorFaction(ActorKey actor)
    {
        return _actorToFaction[actor];
    }

    internal bool IsSideActor(ActorKey actor)
    {
        return _actorToSide.ContainsKey(actor);
    }

    internal string GetActorDisplayName(ActorKey actor)
    {
        Faction faction = _actorToFaction[actor];
        if (!string.IsNullOrWhiteSpace(faction.ShortName))
        {
            return faction.ShortName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(faction.Name))
        {
            return faction.Name.Trim();
        }

        return actor.ToString();
    }

    internal void AttachCommitmentEscrowLookup(Func<CommitmentKey, long?> lookup)
    {
        _commitmentEscrowLookup = lookup;
    }

    public bool IsStationLive(PlaceKey place)
    {
        return _stationEntities.TryGetValue(place, out OrbitalEntity station) &&
               _stationZones.TryGetValue(place, out Zone zone) &&
               station != null &&
               zone != null &&
               zone.Entities.Contains(station) &&
               station.Hull != null &&
               !station.Hull.IsDestroyed;
    }

    public bool TryQuotePrice(PlaceKey place, CommodityKey commodity, out PriceQuote quote)
    {
        return _ledger.TryQuoteBand(place, commodity, out quote);
    }

    public AetheriaNjordrWorld(
        string root,
        string composedCatalogPath,
        string runPath,
        MatchFixture fixture,
        ulong rootSeed,
        AuthoredSettings authored = null,
        string startingHull = null,
        NjordrMatchRules matchRules = null,
        AetheriaGateConfig gateConfig = null,
        int? activeZoneIndex = null,
        bool trackEntranceAsActiveZone = false,
        IReadOnlyDictionary<CultRecordKey, BuildBill> fallbackBuildBills = null,
        IEnumerable<int> initialWarmZoneIndices = null,
        WarmZonePolicy warmZonePolicy = null,
        bool keepAutonomousHaulers = false,
        bool seedRegionLegs = false,
        bool allowInstantHaulOrders = true,
        AetheriaSettingsData settings = null,
        string modsRoot = null)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("Root cannot be null or whitespace.", nameof(root));
        if (string.IsNullOrWhiteSpace(composedCatalogPath)) throw new ArgumentException("ComposedCatalogPath cannot be null or whitespace.", nameof(composedCatalogPath));
        if (string.IsNullOrWhiteSpace(runPath)) throw new ArgumentException("RunPath cannot be null or whitespace.", nameof(runPath));
        if (fixture == null) throw new ArgumentNullException(nameof(fixture));
        if (activeZoneIndex.HasValue && trackEntranceAsActiveZone)
        {
            throw new ArgumentException("Cannot specify both activeZoneIndex and trackEntranceAsActiveZone.", nameof(activeZoneIndex));
        }
        if (seedRegionLegs && !keepAutonomousHaulers)
        {
            throw new ArgumentException("seedRegionLegs requires keepAutonomousHaulers=true.", nameof(seedRegionLegs));
        }

        _allowInstantHaulOrders = allowInstantHaulOrders;
        _fallbackBuildBills = fallbackBuildBills;

        _matchRules = matchRules ?? NjordrMatchRules.DefaultStrategic;
        _gateConfig = gateConfig ?? AetheriaGateConfig.Closed;
        _dominationZoneBps = (int)Math.Round(_matchRules.DominationZoneFraction * 10000.0);

        _sideCount = fixture.Sides.Length;
        if (_sideCount < 1)
        {
            throw new ArgumentException("MatchFixture must define at least 1 side.", nameof(fixture));
        }

        _industrialOutputBySide = new long[_sideCount];
        _welfareSumBySide = new double[_sideCount];
        _genesisWelfareUnitsBySide = new int[_sideCount];
        _ordersAdmittedBySide = new long[_sideCount];
        _ordersDeniedBySide = new long[_sideCount];
        _tradesSettledBySide = new long[_sideCount];
        _haulsSettledBySide = new long[_sideCount];
        _transfersAppliedBySide = new long[_sideCount];

        _cache = AetheriaStores.Open(composedCatalogPath, runPath: runPath);
        try
        {
            GameplaySettings gameplaySettings;
            ZoneGenerationSettings zoneSettings;
            PlanetSettings planetSettings;
            SectorGenerationSettings sectorGenerationSettings;
            SectorBackgroundSettings sectorBackgroundSettings;
            SectorBackgroundSettings castBackgroundSettings;

            if (settings != null)
            {
                gameplaySettings = settings.GameplaySettings;
                zoneSettings = settings.ZoneSettings;
                planetSettings = settings.PlanetSettings;
                sectorGenerationSettings = settings.SectorGenerationSettings;
                sectorBackgroundSettings = settings.SectorBackgroundSettings;
                castBackgroundSettings = settings.CastBackgroundSettings;
                startingHull ??= settings.StartingHullName;
            }
            else if (authored != null)
            {
                gameplaySettings = authored.Read<GameplaySettings>("GameplaySettings");
                zoneSettings = authored.Read<ZoneGenerationSettings>("ZoneSettings");
                planetSettings = authored.Read<PlanetSettings>("PlanetSettings");
                sectorGenerationSettings = authored.Read<SectorGenerationSettings>("SectorGenerationSettings");
                sectorBackgroundSettings = authored.Read<SectorBackgroundSettings>("SectorBackgroundSettings");
                castBackgroundSettings = authored.Read<SectorBackgroundSettings>("CastBackgroundSettings");
                startingHull ??= authored.ReadString("StartingHullName");
            }
            else
            {
                var loaded = AetherDb.LoadSettings(_cache, root);
                gameplaySettings = loaded.GameplaySettings;
                zoneSettings = loaded.ZoneSettings;
                planetSettings = loaded.PlanetSettings;
                sectorGenerationSettings = loaded.SectorGenerationSettings;
                sectorBackgroundSettings = loaded.SectorBackgroundSettings;
                castBackgroundSettings = loaded.CastBackgroundSettings;
                startingHull ??= loaded.StartingHullName;
            }

            if (string.IsNullOrWhiteSpace(startingHull))
            {
                startingHull = ReadStartingHullName(_cache, root);
            }

            uint galaxySeed = unchecked((uint)fixture.Seed);
            if (galaxySeed == 0u)
            {
                galaxySeed = 0x9E3779B9u;
            }

            string effectiveModsRoot = modsRoot ?? System.IO.Path.Combine(root, "GameData", "Mods");
            _items = new ItemManager(galaxySeed, _cache, new ProvenanceLedger(), gameplaySettings, _ => { }, effectiveModsRoot);

            Scenario scenario = ResolveScenario(fixture.ScenarioId);
            var stage = new GalaxyStage(
                sectorGenerationSettings,
                sectorBackgroundSettings,
                castBackgroundSettings,
                _cache,
                _ => { },
                null,
                () => galaxySeed);

            _galaxy = RunStart.Generate(scenario, stage);
            if (_sideCount > _galaxy.Factions.Length)
            {
                throw new ArgumentException(
                    $"SideCount ({_sideCount}) exceeds available factions ({_galaxy.Factions.Length}) for scenario '{fixture.ScenarioId}'.",
                    nameof(fixture));
            }

            RunStart.GenerateArena(_items, zoneSettings, planetSettings, _galaxy, scenario);
            int? legacyActiveZoneIndex = null;
            if (trackEntranceAsActiveZone)
            {
                int entranceIdx = _galaxy.Entrance != null ? Array.IndexOf(_galaxy.Zones, _galaxy.Entrance) : -1;
                if (entranceIdx < 0)
                {
                    throw new InvalidOperationException("Galaxy entrance zone could not be resolved.");
                }
                legacyActiveZoneIndex = entranceIdx;
            }
            else if (activeZoneIndex.HasValue)
            {
                if (activeZoneIndex.Value < 0 || activeZoneIndex.Value >= _galaxy.Zones.Length)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(activeZoneIndex),
                        activeZoneIndex.Value,
                        $"activeZoneIndex must be in [0, {_galaxy.Zones.Length - 1}].");
                }
                legacyActiveZoneIndex = activeZoneIndex.Value;
            }

            var initialWarmSet = new HashSet<int>();
            var validatedInitialWarm = new List<int>();
            if (legacyActiveZoneIndex.HasValue)
            {
                initialWarmSet.Add(legacyActiveZoneIndex.Value);
            }
            if (initialWarmZoneIndices != null)
            {
                foreach (int idx in initialWarmZoneIndices)
                {
                    if (idx < 0 || idx >= _galaxy.Zones.Length)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(initialWarmZoneIndices),
                            idx,
                            $"initialWarmZoneIndices entry must be in [0, {_galaxy.Zones.Length - 1}].");
                    }
                    if (initialWarmSet.Add(idx))
                    {
                        validatedInitialWarm.Add(idx);
                    }
                }
            }

            var arena = RunStart.BuildArena(_items, planetSettings, _galaxy);
            var failures = new List<string>();
            var staged = RunStart.Stage(_items, arena, scenario, startingHull, failures);
            if (failures.Count > 0 || staged == null)
            {
                throw new InvalidOperationException($"Seed {galaxySeed}: staging failed: {string.Join("; ", failures)}");
            }

            RunStart.Materialize(_items, zoneSettings, planetSettings, _galaxy);
            Tooling.Deal(_items, _galaxy);
            if (seedRegionLegs)
            {
                RegionLegs.Seed(_items, _galaxy);
            }

            // Remove any Ship carrying an autonomous Haul order in off-screen zones unless keepAutonomousHaulers is set.
            if (!keepAutonomousHaulers)
            {
                for (int z = 0; z < _galaxy.Zones.Length; z++)
                {
                    if (initialWarmSet.Contains(z)) continue;
                    Zone contents = _galaxy.Zones[z].Contents;
                    if (contents == null) continue;
                    var haulers = contents.Entities.OfType<Ship>().Where(ship => ship.Haul.Key.IsSet()).ToList();
                    for (int h = 0; h < haulers.Count; h++)
                    {
                        contents.Remove(haulers[h]);
                    }
                }
            }

            _sideActors = new ActorKey[_sideCount];
            _sideCapitals = new PlaceKey?[_sideCount];
            var factionToActor = new Dictionary<Faction, ActorKey>();
            for (int i = 0; i < _galaxy.Factions.Length; i++)
            {
                Faction faction = _galaxy.Factions[i];
                string factionKey = _cache.RefOf(faction).Key.Value;
                ActorKey actor = i < _sideCount
                    ? new ActorKey(new ImportKey("aetheria.faction", factionKey))
                    : new ActorKey(new ImportKey("aetheria.npc", factionKey));
                factionToActor[faction] = actor;
                _actorToFaction[actor] = faction;
                if (i < _sideCount)
                {
                    _sideActors[i] = actor;
                    _actorToSide[actor] = i;
                }
            }

            var outsidePrices = BuildOutsideMarketPrices(_cache);
            foreach (SimpleCommodityData commodity in _cache.GetAll<SimpleCommodityData>()
                .OrderBy(c => _cache.RefOf(c).Key.Value, StringComparer.Ordinal))
            {
                CultRecordKey recKey = _cache.RefOf(commodity).Key;
                long anchor = outsidePrices.TryGetValue(recKey, out long extPrice) && extPrice > 0L
                    ? extPrice
                    : commodity.Price;
                anchor = Math.Max(1L, anchor);
                var njKey = new CommodityKey(ToItemImportKey(recKey));
                var entry = new CommodityEntry(recKey, njKey, commodity, anchor);
                _commodities.Add(entry);
                _commodityByRecord[recKey] = entry;
                _commodityByNjordr[njKey] = entry;
            }

            var capitalBestScore = new (int FacilityCount, int NegZone, int NegEntity)?[_sideCount];
            var contestedCellSet = new HashSet<CellKey>();

            for (int z = 0; z < _galaxy.Zones.Length; z++)
            {
                var cellKey = new CellKey($"zone-{z:D4}");
                _allCells.Add(cellKey);
                var cellPlaces = new List<PlaceKey>();
                _placesByCell[cellKey] = cellPlaces;

                Zone contents = _galaxy.Zones[z].Contents;
                if (contents == null) continue;

                int stationOrdinal = 0;
                foreach (OrbitalEntity station in contents.Entities.OfType<OrbitalEntity>())
                {
                    if (!station.Kind.IsSet() || station.Faction == null) continue;
                    var placeKey = new PlaceKey(new ImportKey("aetheria.station", $"z{z:D4}-s{stationOrdinal:D4}"));
                    ActorKey ownerActor = factionToActor[station.Faction];

                    _placeCells[placeKey] = cellKey;
                    _stationEntities[placeKey] = station;
                    _entityToPlace[station] = placeKey;
                    _stationZones[placeKey] = contents;
                    _stationOwners[placeKey] = ownerActor;
                    cellPlaces.Add(placeKey);

                    int welfareUnits = CountStationWelfareUnits(station);
                    _stationGenesisWelfareUnits[placeKey] = welfareUnits;

                    if (_actorToSide.TryGetValue(ownerActor, out int ownerSide))
                    {
                        _genesisWelfareUnitsBySide[ownerSide] += welfareUnits;
                        contestedCellSet.Add(cellKey);
                        int facilityCount = CountStationFacilities(station);
                        var candidateRank = (FacilityCount: facilityCount, NegZone: -z, NegEntity: -stationOrdinal);
                        if (!capitalBestScore[ownerSide].HasValue ||
                            CompareCapitalRank(candidateRank, capitalBestScore[ownerSide]!.Value) > 0)
                        {
                            capitalBestScore[ownerSide] = candidateRank;
                            _sideCapitals[ownerSide] = placeKey;
                        }
                    }

                    stationOrdinal++;
                }
            }

            for (int z = 0; z < _allCells.Count; z++)
            {
                if (contestedCellSet.Contains(_allCells[z]))
                {
                    _contestedCells.Add(_allCells[z]);
                }
            }

            _genesisContestedDominanceSides = new bool[_sideCount];
            _genesisContestedZones = new int[_sideCount];
            _sideGainedStation = new bool[_sideCount];
            long genesisRequiredZones = (_contestedCells.Count > 0 && _sideCount >= 2)
                ? (_contestedCells.Count * (long)_dominationZoneBps + 9999L) / 10000L
                : long.MaxValue;
            for (int s = 0; s < _sideCount; s++)
            {
                _genesisContestedZones[s] = CountControlledContestedZones(s);
                if (_contestedCells.Count > 0 && _sideCount >= 2 &&
                    CountRivalCapitals(s) > 0 && _genesisContestedZones[s] >= genesisRequiredZones)
                {
                    _genesisContestedDominanceSides[s] = true;
                }
            }

            _ledger = new NjordrLedger(_placeCells, _allCells);
            InitializeGenesisLedger();

            if (!_ledger.VerifyConservation())
            {
                throw new InvalidOperationException("Genesis ledger failed VerifyConservation().");
            }
            VerifyBayLedgerParity();

            foreach (KeyValuePair<PlaceKey, OrbitalEntity> kvp in _stationEntities)
            {
                _lastAccountedProducedUnits[kvp.Key] = kvp.Value.ProducedCommodityUnits;
            }

            _warmZones = new WarmZoneManager(_galaxy, warmZonePolicy);
            if (legacyActiveZoneIndex.HasValue)
            {
                _warmZones.Pin(legacyActiveZoneIndex.Value, LegacyActiveZonePinId);
            }
            for (int i = 0; i < validatedInitialWarm.Count; i++)
            {
                _warmZones.Touch(validatedInitialWarm[i]);
            }
            _warmZones.ZoneWarmed += OnWarmZoneLifecycleSync;
            _warmZones.BeforeZoneCooled += OnWarmZoneLifecycleSync;

            var watchedZones = new HashSet<Zone>();
            foreach (Zone stationZone in _stationZones.Values)
            {
                if (stationZone == null || !watchedZones.Add(stationZone)) continue;
                _stationRemovalSubs.Add(stationZone.Entities.ObserveRemove().Subscribe(remove =>
                {
                    if (_disposed) return;
                    if (remove.Value is OrbitalEntity removedStation &&
                        _entityToPlace.TryGetValue(removedStation, out PlaceKey removedPlace) &&
                        !IsStationLive(removedPlace))
                    {
                        RetireDeadStations(new[] { removedPlace });
                    }
                }));
            }
        }
        catch
        {
            for (int i = 0; i < _stationRemovalSubs.Count; i++)
                _stationRemovalSubs[i].Dispose();
            _stationRemovalSubs.Clear();
            if (_warmZones != null)
            {
                _warmZones.ZoneWarmed -= OnWarmZoneLifecycleSync;
                _warmZones.BeforeZoneCooled -= OnWarmZoneLifecycleSync;
                _warmZones.Dispose();
            }
            _cache.Dispose();
            throw;
        }
    }

    public static string ReadStartingHullName(CultCache cache, string root = null)
    {
        var settings = AetherDb.LoadSettings(cache, root);
        if (string.IsNullOrWhiteSpace(settings.StartingHullName))
            throw new InvalidOperationException("AetheriaSettingsData.StartingHullName is empty.");
        return settings.StartingHullName.Trim();
    }

    public static string ReadStartingHullName(string root)
    {
        string catalogPath = System.IO.Path.Combine(root, "GameData", "Aetheria.cc");
        if (System.IO.File.Exists(catalogPath))
        {
            using var cache = AetheriaStores.Open(catalogPath);
            var fromStore = cache.Get<AetheriaSettingsData>(AetheriaSettingsData.SingletonKey);
            if (fromStore != null)
            {
                if (string.IsNullOrWhiteSpace(fromStore.StartingHullName))
                    throw new InvalidOperationException("AetheriaSettingsData.StartingHullName is empty.");
                return fromStore.StartingHullName.Trim();
            }
        }
        return AuthoredSettings.Load(root).ReadString("StartingHullName");
    }

    public static OfficeKey OfficeKeyFor(ActorKey actor, CellKey cell)
    {
        return new OfficeKey(actor, $"office-{cell.Value}");
    }

    public ActorKey GetSideActor(int sideId)
    {
        if ((uint)sideId >= (uint)_sideCount)
        {
            throw new ArgumentOutOfRangeException(nameof(sideId));
        }

        return _sideActors[sideId];
    }

    /// <summary>
    /// Returns the catalog <see cref="Faction"/> for <paramref name="sideId"/>.
    /// Read-by-convention only: callers must not mutate the returned object.
    /// </summary>
    public Faction GetSideFaction(int sideId)
    {
        if ((uint)sideId >= (uint)_sideCount)
        {
            throw new ArgumentOutOfRangeException(nameof(sideId));
        }

        return _actorToFaction[_sideActors[sideId]];
    }

    public PlaceKey? GetSideCapital(int sideId)
    {
        if ((uint)sideId >= (uint)_sideCount)
        {
            throw new ArgumentOutOfRangeException(nameof(sideId));
        }

        return _sideCapitals[sideId];
    }

    public CellKey GetPlaceCell(PlaceKey place)
    {
        return _placeCells[place];
    }

    public ActorKey GetStationOwner(PlaceKey place)
    {
        return _stationOwners[place];
    }

    public IReadOnlyList<PlaceKey> GetAllPlaces()
    {
        return _stationEntities.Keys.ToArray();
    }

    public IReadOnlyList<PlaceKey> GetPlacesInCell(CellKey cell)
    {
        return _placesByCell.TryGetValue(cell, out List<PlaceKey> list) ? list : Array.Empty<PlaceKey>();
    }

    public CommodityKey ToNjordrCommodity(CultRecordKey recordKey)
    {
        return _commodityByRecord[recordKey].Key;
    }

    public int CountProductsStock(PlaceKey place, CommodityKey commodity)
    {
        OrbitalEntity station = _stationEntities[place];
        CultRecordKey recKey = _commodityByNjordr[commodity].RecordKey;
        return CountProductsStock(station, recKey);
    }

    public int CountTotalBayStock(PlaceKey place, CommodityKey commodity)
    {
        OrbitalEntity station = _stationEntities[place];
        CultRecordKey recKey = _commodityByNjordr[commodity].RecordKey;
        return CountStationStock(station, recKey);
    }

    /// <summary>
    /// Creates and attaches a <see cref="LocalAuthorityGate"/> for the FFI-free Valhalla and unit-test
    /// authority path pending AL6 plugin staging. Aetherlight-backed strategic runs use
    /// <see cref="AetherlightTickBridge"/> instead.
    /// </summary>
    public LocalAuthorityGate CreateInitialGate()
    {
        var registrations = new List<OfficeRegistration>(_sideCount * _contestedCells.Count);
        for (int s = 0; s < _sideCount; s++)
        {
            ActorKey sideActor = _sideActors[s];
            for (int c = 0; c < _contestedCells.Count; c++)
            {
                CellKey cell = _contestedCells[c];
                OfficeKey office = OfficeKeyFor(sideActor, cell);
                var delegated = new List<PlaceKey>();
                if (_placesByCell.TryGetValue(cell, out List<PlaceKey> cellPlaces))
                {
                    for (int p = 0; p < cellPlaces.Count; p++)
                    {
                        PlaceKey place = cellPlaces[p];
                        if (_stationOwners[place] == sideActor)
                        {
                            delegated.Add(place);
                        }
                    }
                }

                registrations.Add(new OfficeRegistration(
                    office,
                    cell,
                    delegated,
                    AllPermittedOrderKinds,
                    isInstitutional: true,
                    acceptsTransferredPlaces: true));
            }
        }

        int maxCellMarkets = 0;
        int maxCellFacilities = 0;
        foreach (List<PlaceKey> cellPlaces in _placesByCell.Values)
        {
            int cellMarkets = 0;
            int cellFacilities = 0;
            for (int p = 0; p < cellPlaces.Count; p++)
            {
                PlaceKey place = cellPlaces[p];
                if (_configuredMarketsByPlace.TryGetValue(place, out SortedSet<CommodityKey> markets))
                {
                    cellMarkets += markets.Count;
                }
                if (IsStationLive(place) && _stationEntities.TryGetValue(place, out OrbitalEntity station))
                {
                    foreach (EquippedItem unit in station.Equipment)
                    {
                        foreach (Behavior behavior in unit.Behaviors)
                        {
                            if (behavior is Facility)
                            {
                                cellFacilities++;
                            }
                        }
                    }
                }
            }
            if (cellMarkets > maxCellMarkets)
            {
                maxCellMarkets = cellMarkets;
            }
            if (cellFacilities > maxCellFacilities)
            {
                maxCellFacilities = cellFacilities;
            }
        }

        _gate = new LocalAuthorityGate(
            registrations,
            _placeCells,
            maxKnowledgeEntriesPerCell: Math.Max(128, (maxCellMarkets + maxCellFacilities) * 6 + 32));
        return _gate;
    }

    public void AttachGate(LocalAuthorityGate gate)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
    }

    public void StepWarmZones(float deltaTime)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaNjordrWorld));
        _warmZones.StepWarmZonesOnly(deltaTime);
        SyncWarmZoneStock();
    }

    public WorldTickResult Step(
        long tick,
        FictionalMinutes now,
        TickMinutes tickSpan,
        ReadOnlyCollection<StrategicOrder> admittedOrders,
        ulong tickSeed)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaNjordrWorld));
        if (tickSpan != TickMinutes.OneMinute)
        {
            throw new ArgumentException($"AetheriaNjordrWorld requires 1m TickSpan, got {tickSpan}.", nameof(tickSpan));
        }
        if (tick <= 0L || now.Value != tick)
        {
            throw new ArgumentException($"Expected tick > 0 and now == tick ({tick}), got now={now.Value}.", nameof(now));
        }
        if (admittedOrders == null) throw new ArgumentNullException(nameof(admittedOrders));

        _tickCount = tick;
        _pendingContractSettlements.Clear();
        _sameTickOwnershipFlipped.Clear();
        _tickRecordOrdinals.Clear();
        _lastTickRejections.Clear();

        // Sync any live warm-zone bay changes and retire any dead stations BEFORE Phase 1 so Phase 1 orders
        // see current stock and never bundle unrelated bay mutations into Phase 1 gear-build commits.
        SyncWarmZoneStock();
        RetireDeadStations(_stationEntities.Keys);

        var tickSettledVolume = new Dictionary<PlaceCommodityKey, long>();
        var factsOut = new List<StrategicRecord>();

        // Phase 1: Execute O_{k-1} sorted admitted orders
        for (int i = 0; i < admittedOrders.Count; i++)
        {
            StrategicOrder order = admittedOrders[i];
            string commitPrefix = $"t{tick}-o{i}";
            switch (order.Payload)
            {
                case FacilitySettingOrder facilitySetting:
                    ExecuteFacilitySettingOrder(commitPrefix, order, facilitySetting);
                    break;

                case BuildOrRemoveGearOrder buildOrRemove:
                    ExecuteBuildOrRemoveGearOrder(commitPrefix, order, buildOrRemove);
                    break;

                case PriceBandOrder priceBand:
                    ExecutePriceBandOrder(commitPrefix, order, priceBand);
                    break;

                case HaulOrder haul:
                    ExecuteHaulOrder(commitPrefix, now, order, haul, factsOut);
                    break;

                case TradeOrder trade:
                    ExecuteTradeOrder(commitPrefix, now, order, trade, tickSettledVolume, factsOut);
                    break;

                case PostObligationOrder post:
                    ExecutePostObligationOrder(commitPrefix, order, post);
                    break;

                case ContractSettlementOrder settle:
                    ExecuteContractSettlementOrder(commitPrefix, now, order, settle, factsOut);
                    break;

                case TransferOwnershipOrder transfer:
                    ExecuteTransferOwnershipOrder(commitPrefix, now, order, transfer, factsOut);
                    break;

                default:
                    _unwiredOrderCounts.TryGetValue(order.Payload.Kind, out long count);
                    _unwiredOrderCounts[order.Payload.Kind] = count + 1L;
                    break;
            }
        }

        // Phase 2: Snapshot stock, advance RegionClock(60s) on cold zones only, commit net deltas, and drain gross production
        var beforeStock = SnapshotAllStationStock();
        double targetSimTime = tick * RegionClock.Span;
        _warmZones.AdvanceClockTo(targetSimTime);
        RegionClock.Advance(_galaxy, _warmZones.WarmZones, targetSimTime);
        var afterStock = SnapshotAllStationStock();

        CommitNetSimulationDeltas(tick, beforeStock, afterStock);
        AccountAllProducedCommodityUnits();
        bool gateMoved = ApplyOptionalGateFlow(tick);
        int retiredAfter = RetireDeadStations(_stationEntities.Keys);
        RefreshAllLiveCargoRevisions();

        if (!_ledger.VerifyConservation())
        {
            throw new InvalidOperationException($"Ledger conservation failed at tick {tick}.");
        }
        VerifyBayLedgerParity(gateMoved || retiredAfter > 0 ? null : afterStock);
        AccumulateWelfareRatios();

        // Phase 3: Emit MarketReport and Shortage records
        EmitPhase3Records(now, tickSettledVolume, factsOut);

        factsOut.Sort((a, b) => a.Id.CompareTo(b.Id));
        _lastTickFacts = factsOut.ToArray();
        return new WorldTickResult(factsOut, ComputeWorldEconomyDigest());
    }

    public IReadOnlyList<CommitmentKey> DrainFulfilledObligations()
    {
        return DrainFulfilledObligations(null);
    }

    public IReadOnlyList<CommitmentKey> DrainFulfilledObligations(ISet<CommitmentKey> skipCommitments)
    {
        if (_openObligations.Count == 0)
        {
            return Array.Empty<CommitmentKey>();
        }

        DefaultDeadStationObligations();

        var fulfilled = new List<CommitmentKey>();
        foreach (KeyValuePair<CommitmentKey, TrackedObligation> kvp in _openObligations)
        {
            CommitmentKey key = kvp.Key;
            TrackedObligation ob = kvp.Value;

            if ((skipCommitments != null && skipCommitments.Contains(key)) || _pendingContractSettlements.Contains(key))
            {
                continue;
            }

            if (_ledger.TryGetEscrow(key, out EscrowHold escrow) && escrow != null)
            {
                continue;
            }

            bool ready;
            if (!ob.Commodity.HasValue)
            {
                ready = true;
            }
            else
            {
                long currentStock = _ledger.GetStock(ob.IssuingPlace, ob.Commodity.Value);
                ready = currentStock >= ob.BaselineStock && (currentStock - ob.BaselineStock) >= ob.Quantity;
            }
            if (ready)
            {
                fulfilled.Add(key);
            }
        }

        for (int i = 0; i < fulfilled.Count; i++)
        {
            _openObligations.Remove(fulfilled[i]);
        }

        return fulfilled;
    }

    public void RecordOrderAdmitted(int sideId)
    {
        _ordersAdmittedBySide[sideId]++;
    }

    public void RecordOrderDenied(int sideId)
    {
        _ordersDeniedBySide[sideId]++;
    }

    public void RecordTransferApplied(int sideId)
    {
        _transfersAppliedBySide[sideId]++;
    }

    public void SetDominator(int sideId)
    {
        _dominatorSide = sideId;
    }

    public bool CheckDomination(out int? winnerSide)
    {
        return CheckDomination(out winnerSide, out _);
    }

    public bool CheckDomination(out int? winnerSide, out byte reasonCode)
    {
        int contested = _contestedCells.Count;
        if (contested <= 0 || _sideCount < 2)
        {
            winnerSide = null;
            reasonCode = 0;
            return false;
        }

        long requiredZones = (contested * (long)_dominationZoneBps + 9999L) / 10000L;

        // Reason 1: >= 75% contested zones controlled with strict plurality.
        // BUG-14 & BUG-16 guards: a side that started at/above threshold at genesis (tick 0)
        // cannot win Reason 1 until it receives a non-stalled station AND strictly increases
        // its contested-zone count beyond its genesis contested-zone count. A non-genesis-dominant
        // side on tick 1 still requires gaining a station via ExecuteTransferOwnershipOrder.
        for (int s = 0; s < _sideCount; s++)
        {
            if (CountRivalCapitals(s) <= 0) continue;
            bool gainedStation = _sideGainedStation != null
                && s < _sideGainedStation.Length
                && _sideGainedStation[s];
            bool genesisDominant = _genesisContestedDominanceSides != null
                && s < _genesisContestedDominanceSides.Length
                && _genesisContestedDominanceSides[s];

            int controlled = CountControlledContestedZones(s, excludeStalledImmune: true);
            if (genesisDominant)
            {
                int genesisZones = (_genesisContestedZones != null && s < _genesisContestedZones.Length)
                    ? _genesisContestedZones[s]
                    : 0;
                if (!gainedStation || controlled <= genesisZones)
                    continue;
            }
            else if (!gainedStation && _tickCount <= 1)
            {
                continue;
            }

            if (controlled >= requiredZones)
            {
                winnerSide = s;
                reasonCode = 1;
                return true;
            }
        }

        // Reason 2: all rival genesis capitals owned
        for (int s = 0; s < _sideCount; s++)
        {
            ActorKey sideActor = _sideActors[s];
            int rivalCaps = 0;
            int ownedRivalCaps = 0;
            for (int other = 0; other < _sideCount; other++)
            {
                if (other == s) continue;
                PlaceKey? cap = _sideCapitals[other];
                if (!cap.HasValue) continue;
                rivalCaps++;
                if (IsStationLive(cap.Value) && _stationOwners[cap.Value] == sideActor)
                {
                    ownedRivalCaps++;
                }
            }

            if (rivalCaps > 0 && ownedRivalCaps == rivalCaps)
            {
                winnerSide = s;
                reasonCode = 2;
                return true;
            }
        }

        winnerSide = null;
        reasonCode = 0;
        return false;
    }

    public ulong ComputeWorldEconomyDigest()
    {
        NjordrDigest digest = NjordrDigest.Create("aetheria.njordr-world.v1");
        digest.WriteInt64(_tickCount);
        digest.WriteUInt64(_ledger.ComputeStateDigest());

        digest.WriteInt32(_stationOwners.Count);
        foreach (KeyValuePair<PlaceKey, ActorKey> kvp in _stationOwners)
        {
            kvp.Key.WriteTo(ref digest);
            kvp.Value.WriteTo(ref digest);
        }

        digest.WriteInt32(_sideCount);
        for (int s = 0; s < _sideCount; s++)
        {
            digest.WriteInt64(_industrialOutputBySide[s]);
            digest.WriteDouble(_welfareSumBySide[s]);
            digest.WriteInt64(_tradesSettledBySide[s]);
            digest.WriteInt64(_haulsSettledBySide[s]);
        }

        digest.WriteInt32(_openObligations.Count);
        foreach (CommitmentKey ck in _openObligations.Keys)
        {
            ck.WriteTo(ref digest);
        }

        digest.WriteInt32(_stalledGiftImmune.Count);
        foreach (KeyValuePair<PlaceKey, StalledGiftImmunity> kvp in _stalledGiftImmune)
        {
            kvp.Key.WriteTo(ref digest);
            kvp.Value.Owner.WriteTo(ref digest);
            digest.WriteInt64(kvp.Value.GraceUntilTick);
            digest.WriteBool(kvp.Value.StalledDuringGrace);
        }

        return digest.Finish();
    }

    public IReadOnlyDictionary<string, double> GetSideMetrics(int sideId)
    {
        if ((uint)sideId >= (uint)_sideCount)
        {
            throw new ArgumentOutOfRangeException(nameof(sideId));
        }

        ActorKey sideActor = _sideActors[sideId];
        int contestedTotal = _contestedCells.Count;
        int contestedControlled = CountControlledContestedZones(sideId);
        double territoryRatio = (double)contestedControlled / Math.Max(1, contestedTotal);
        double welfareRatio = _tickCount == 0L ? 1.0 : _welfareSumBySide[sideId] / _tickCount;
        double industrialOutput = _industrialOutputBySide[sideId];

        BigInteger stockValueBig = BigInteger.Zero;
        int stationsOwned = 0;
        foreach (KeyValuePair<PlaceKey, ActorKey> kvp in _stationOwners)
        {
            if (kvp.Value != sideActor) continue;
            PlaceKey place = kvp.Key;
            if (!IsStationLive(place)) continue;
            stationsOwned++;
            if (_configuredMarketsByPlace.TryGetValue(place, out SortedSet<CommodityKey> mkts))
            {
                foreach (CommodityKey c in mkts)
                {
                    long stock = _ledger.GetStock(place, c);
                    if (stock > 0L)
                    {
                        stockValueBig += (BigInteger)stock * _commodityByNjordr[c].CatalogAnchorPrice;
                    }
                }
            }
        }

        BigInteger treasuryBig = BigInteger.Zero;
        for (int c = 0; c < _allCells.Count; c++)
        {
            long bal = _ledger.GetBalance(_allCells[c], sideActor, SolCurrency);
            if (bal > 0L)
            {
                treasuryBig += bal;
            }
        }

        double stockValue = (double)stockValueBig;
        double treasury = (double)treasuryBig;
        double capitalHeld = _sideCapitals[sideId].HasValue &&
            IsStationLive(_sideCapitals[sideId]!.Value) &&
            _stationOwners[_sideCapitals[sideId]!.Value] == sideActor ? 1.0 : 0.0;
        double dominationWin = _dominatorSide == sideId ? 1.0 : 0.0;

        double economicPowerScore =
            territoryRatio * 400.0 +
            welfareRatio * 300.0 +
            Math.Log10(1.0 + industrialOutput) * 150.0 +
            Math.Log10(1.0 + stockValue + treasury) * 100.0 +
            capitalHeld * 50.0;

        return new Dictionary<string, double>(16, StringComparer.Ordinal)
        {
            ["economic_power_score"] = economicPowerScore,
            ["territory_ratio"] = territoryRatio,
            ["contested_zones_controlled"] = contestedControlled,
            ["contested_zones_total"] = contestedTotal,
            ["welfare_ratio"] = welfareRatio,
            ["industrial_output"] = industrialOutput,
            ["stock_value"] = stockValue,
            ["treasury"] = treasury,
            ["stations_owned"] = stationsOwned,
            ["capital_held"] = capitalHeld,
            ["orders_admitted"] = _ordersAdmittedBySide[sideId],
            ["orders_denied"] = _ordersDeniedBySide[sideId],
            ["trades_settled"] = _tradesSettledBySide[sideId],
            ["hauls_settled"] = _haulsSettledBySide[sideId],
            ["transfers_applied"] = _transfersAppliedBySide[sideId],
            ["domination_win"] = dominationWin
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < _stationRemovalSubs.Count; i++)
            _stationRemovalSubs[i].Dispose();
        _stationRemovalSubs.Clear();
        if (_warmZones != null)
        {
            _warmZones.ZoneWarmed -= OnWarmZoneLifecycleSync;
            _warmZones.BeforeZoneCooled -= OnWarmZoneLifecycleSync;
            _warmZones.Dispose();
        }
        _cache.Dispose();
    }

    private void InitializeGenesisLedger()
    {
        var ops = new List<LedgerOp>();

        // Sol float per owning actor in each cell where that actor owns >= 1 station
        for (int z = 0; z < _allCells.Count; z++)
        {
            CellKey cell = _allCells[z];
            List<PlaceKey> places = _placesByCell[cell];
            if (places.Count == 0) continue;

            var cellOwners = new SortedSet<ActorKey>();
            for (int p = 0; p < places.Count; p++)
            {
                cellOwners.Add(_stationOwners[places[p]]);
            }

            foreach (ActorKey owner in cellOwners)
            {
                ops.Add(new IssueFundsOp(cell, owner, SolCurrency, InitialCreditsPerCell, FundsFlowKind.Genesis, "genesis-float"));
            }
        }

        // Genesis stock + MarketBandConfig for every (station, commodity) held, consumed, made, or HabitationData.Table
        foreach (KeyValuePair<PlaceKey, OrbitalEntity> kvp in _stationEntities)
        {
            PlaceKey place = kvp.Key;
            OrbitalEntity station = kvp.Value;
            ActorKey owner = _stationOwners[place];

            IReadOnlyDictionary<CultRecordKey, int> holding = StationWants.Holding(station);
            var configuredKeys = new SortedSet<CultRecordKey>(Comparer<CultRecordKey>.Create((a, b) => string.CompareOrdinal(a.Value, b.Value)));

            foreach (CultRecordKey consumed in StationWants.Consumed(station))
            {
                if (_commodityByRecord.ContainsKey(consumed)) configuredKeys.Add(consumed);
            }

            foreach (CultRecordKey made in StationWants.Makes(station))
            {
                if (_commodityByRecord.ContainsKey(made)) configuredKeys.Add(made);
            }

            foreach (EquippedItem unit in station.Equipment)
            {
                if (!unit.Enabled.Value || unit.EquippableItem.IsDestroyed) continue;
                foreach (Behavior behavior in unit.Behaviors)
                {
                    if (behavior.Data is HabitationData hab)
                    {
                        foreach (HabitationRow row in hab.Table)
                        {
                            if (row.Commodity.IsSet() && _commodityByRecord.ContainsKey(row.Commodity.Key))
                            {
                                configuredKeys.Add(row.Commodity.Key);
                            }
                        }
                    }
                }
            }

            for (int c = 0; c < _commodities.Count; c++)
            {
                CommodityEntry entry = _commodities[c];
                long heldQty = CountStationStock(station, entry.RecordKey);
                if (heldQty > 0L)
                {
                    ops.Add(new IssueStockOp(place, entry.Key, heldQty, StockFlowKind.Genesis, "genesis-stock"));
                    configuredKeys.Add(entry.RecordKey);
                }
            }

            var configuredForPlace = new SortedSet<CommodityKey>();
            _configuredMarketsByPlace[place] = configuredForPlace;

            foreach (CultRecordKey recKey in configuredKeys)
            {
                CommodityEntry entry = _commodityByRecord[recKey];
                long anchor = entry.CatalogAnchorPrice;
                long minPrice = Math.Max(1L, anchor / 2L);
                long maxPrice = Math.Max(minPrice, anchor * 2L);
                long targetStock = holding.TryGetValue(recKey, out int h) && h > 0 ? h : DefaultTargetStock;
                targetStock = Math.Max(1L, targetStock);

                ops.Add(new ConfigureMarketBandOp(
                    place,
                    entry.Key,
                    owner,
                    SolCurrency,
                    anchor,
                    PriceSpreadBps.Symmetric(DefaultSpreadBps),
                    new PriceBand(minPrice, maxPrice, targetStock),
                    "genesis-market"));
                configuredForPlace.Add(entry.Key);
            }
        }

        if (ops.Count > 0)
        {
            LedgerCommitResult res = _ledger.TryCommit(new LedgerCommit("genesis", ops));
            if (!res.Succeeded)
            {
                throw new InvalidOperationException($"Genesis ledger commit failed ({res.FailureReason}): {res.Detail}");
            }
        }

        foreach (KeyValuePair<PlaceKey, OrbitalEntity> kvp in _stationEntities)
        {
            _lastSyncedCargoRevision[kvp.Key] = kvp.Value.CargoRevision;
        }

        foreach (KeyValuePair<PlaceKey, SortedSet<CommodityKey>> kvp in _configuredMarketsByPlace)
        {
            PlaceKey place = kvp.Key;
            foreach (CommodityKey commodity in kvp.Value)
            {
                if (_ledger.TryQuoteBand(place, commodity, out PriceQuote quote))
                {
                    _lastPublishedQuotes[new PlaceCommodityKey(place, commodity)] = quote;
                }
            }
        }
    }

    private void ExecuteFacilitySettingOrder(string commitPrefix, StrategicOrder order, FacilitySettingOrder facilitySetting)
    {
        PlaceKey place = facilitySetting.TargetSlot.Place;
        if (!_stationEntities.TryGetValue(place, out OrbitalEntity station) ||
            !_stationOwners.TryGetValue(place, out ActorKey currentOwner) ||
            currentOwner != order.Actor)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                StationCommandRefusal.InvalidOrder,
                "Target place is unknown or not owned by the order actor."));
            return;
        }

        if (!string.Equals(facilitySetting.RecipeKey.Schema, RecipeSchema, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(facilitySetting.RecipeKey.Record))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                StationCommandRefusal.InvalidOrder,
                $"Expected recipe import schema '{RecipeSchema}', got '{facilitySetting.RecipeKey.Schema}'."));
            return;
        }

        if (!IsStationLive(place))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                StationCommandRefusal.UnknownFacility,
                "Target station is not live."));
            return;
        }

        var recipeKey = new CultRecordKey(facilitySetting.RecipeKey.Record);
        StationCommandResult res = StationCommands.RetoolFacility(_cache, station, facilitySetting.TargetSlot.SlotOrdinal, recipeKey);
        if (!res.Succeeded)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                res.Refusal,
                res.Message));
        }
    }

    private void ExecuteBuildOrRemoveGearOrder(string commitPrefix, StrategicOrder order, BuildOrRemoveGearOrder gearOrder)
    {
        PlaceKey place = gearOrder.TargetSlot.Place;
        if (!_stationEntities.TryGetValue(place, out OrbitalEntity station) ||
            !_stationOwners.TryGetValue(place, out ActorKey currentOwner) ||
            currentOwner != order.Actor)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                StationCommandRefusal.InvalidOrder,
                "Target place is unknown or not owned by the order actor."));
            return;
        }

        if (!string.Equals(gearOrder.GearDesign.Schema, ItemSchema, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(gearOrder.GearDesign.Record))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                StationCommandRefusal.InvalidOrder,
                $"Expected item import schema '{ItemSchema}', got '{gearOrder.GearDesign.Schema}'."));
            return;
        }

        if (!IsStationLive(place))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                StationCommandRefusal.UnsupportedTarget,
                "Target station is not live."));
            return;
        }

        var gearKey = new CultRecordKey(gearOrder.GearDesign.Record);
        ItemData itemData = _cache.Get<ItemData>(gearKey);
        if (itemData == null || itemData is HullData || itemData is CargoBayData || !(itemData is EquippableItemData gearData))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                StationCommandRefusal.UnsupportedTarget,
                $"Design '{gearKey.Value}' is not supported station gear."));
            return;
        }

        if (gearOrder.Operation == GearOperation.Install)
        {
            BuildBill bill = StationCommands.ResolveBuildBill(_cache, gearKey, _fallbackBuildBills);
            string billReason = null;
            if (bill == null || !bill.ValidateAgainst(_cache, out billReason))
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    place,
                    StationCommandRefusal.InvalidBill,
                    billReason ?? $"No valid build bill for '{gearKey.Value}'."));
                return;
            }

            var hold = new EntityHold(station);
            if (!StationCommands.CanAfford(hold, bill))
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    place,
                    StationCommandRefusal.InsufficientMaterials,
                    "Insufficient materials for build bill."));
                return;
            }

            if (!TryFindGearSlot(station, gearKey, gearData, out int partIndex, out int2 hullCoord))
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    place,
                    StationCommandRefusal.HardpointBlocked,
                    $"No compatible hardpoint or interior slot available for '{gearKey.Value}'."));
                return;
            }

            StationCommandResult res = StationCommands.InstallStationGear(_cache, _items, station, gearKey, partIndex, hullCoord, hold, bill);
            if (!res.Succeeded)
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    place,
                    res.Refusal,
                    res.Message));
                return;
            }

            var commitOps = new List<LedgerOp>(bill.Lines.Count);
            for (int i = 0; i < bill.Lines.Count; i++)
            {
                var (design, units) = bill.Lines[i];
                if (_commodityByRecord.TryGetValue(design, out CommodityEntry commEntry))
                {
                    commitOps.Add(new ConsumeStockOp(place, commEntry.Key, units, StockSinkKind.EntityOutflow, "gear-build"));
                }
            }

            if (commitOps.Count > 0)
            {
                LedgerCommitResult commit = _ledger.TryCommit(new LedgerCommit(commitPrefix + "-gear", commitOps));
                if (!commit.Succeeded)
                {
                    throw new InvalidOperationException(
                        $"Bay/Ledger divergence committing gear-build at {place} ({commit.FailureReason}): {commit.Detail}");
                }

                for (int i = 0; i < bill.Lines.Count; i++)
                {
                    if (_commodityByRecord.TryGetValue(bill.Lines[i].Design, out CommodityEntry commEntry))
                    {
                        PublishChangedQuotes(place, commEntry.Key);
                    }
                }
            }

            _lastSyncedCargoRevision[place] = station.CargoRevision;
        }
        else if (gearOrder.Operation == GearOperation.Remove)
        {
            EquippedItem target = null;
            int slotOrdinal = gearOrder.TargetSlot.SlotOrdinal;
            if (StationKinds.IsRecipeFacility(gearData))
            {
                var facilities = station.Equipment
                    .Where(equipped => equipped.EquippableItem != null &&
                                       StationKinds.IsRecipeFacility(_cache.Get<ItemData>(equipped.EquippableItem.Data)))
                    .ToList();
                if (slotOrdinal >= 0 && slotOrdinal < facilities.Count)
                {
                    EquippedItem candidate = facilities[slotOrdinal];
                    if (candidate.EquippableItem != null && candidate.EquippableItem.Data.Key.Equals(gearKey))
                    {
                        target = candidate;
                    }
                }
            }
            else if (slotOrdinal >= 0 && slotOrdinal < station.Equipment.Count)
            {
                EquippedItem candidate = station.Equipment[slotOrdinal];
                if (candidate.EquippableItem != null && candidate.EquippableItem.Data.Key.Equals(gearKey))
                {
                    target = candidate;
                }
            }

            if (target == null)
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    place,
                    StationCommandRefusal.UnsupportedTarget,
                    $"No equipped '{gearKey.Value}' matches slot ordinal {slotOrdinal}."));
                return;
            }

            StationCommandResult res = StationCommands.RemoveStationGear(_cache, station, target, out _);
            if (!res.Succeeded)
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    place,
                    res.Refusal,
                    res.Message));
                return;
            }

            _lastSyncedCargoRevision[place] = station.CargoRevision;
        }
        else
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                place,
                StationCommandRefusal.InvalidOrder,
                $"Unsupported gear operation '{gearOrder.Operation}'."));
        }
    }

    private static bool TryFindGearSlot(
        OrbitalEntity station,
        CultRecordKey gearKey,
        EquippableItemData gearData,
        out int partIndex,
        out int2 hullCoord)
    {
        var probe = new EquippableItem
        {
            Data = new CultRecordRef<ItemData>(gearKey),
            Durability = gearData.Durability
        };

        for (int p = 0; p < station.Parts.Length; p++)
        {
            HullPartState part = station.Parts[p];
            if (gearData.HardpointType == HardpointType.Tool)
            {
                foreach (int2 coord in part.InteriorCells.Coordinates)
                {
                    if (station.CanFit(probe, p, coord))
                    {
                        partIndex = p;
                        hullCoord = coord;
                        return true;
                    }
                }
            }
            else
            {
                foreach (HardpointData hardpoint in part.HardpointList)
                {
                    if (hardpoint.Type != gearData.HardpointType) continue;
                    int2 turned = hardpoint.Rotation == ItemRotation.Clockwise || hardpoint.Rotation == ItemRotation.CounterClockwise
                        ? new int2(gearData.Shape.Height, gearData.Shape.Width)
                        : new int2(gearData.Shape.Width, gearData.Shape.Height);
                    for (int x = 1 - turned.x; x < hardpoint.Shape.Width; x++)
                    {
                        for (int y = 1 - turned.y; y < hardpoint.Shape.Height; y++)
                        {
                            int2 coord = hardpoint.Position + new int2(x, y);
                            if (station.CanFit(probe, p, coord))
                            {
                                partIndex = p;
                                hullCoord = coord;
                                return true;
                            }
                        }
                    }
                }
            }
        }

        partIndex = 0;
        hullCoord = default;
        return false;
    }

    private void ExecutePriceBandOrder(string commitPrefix, StrategicOrder order, PriceBandOrder bandOrder)
    {
        if (!_stationOwners.TryGetValue(bandOrder.Place, out ActorKey currentOwner) || currentOwner != order.Actor)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                bandOrder.Place,
                StationCommandRefusal.InvalidOrder,
                $"PriceBandOrder target {bandOrder.Place} is unknown or not owned by {order.Actor}."));
            return;
        }

        if (!IsStationLive(bandOrder.Place))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                bandOrder.Place,
                StationCommandRefusal.UnsupportedTarget,
                $"PriceBandOrder target {bandOrder.Place} is not live."));
            return;
        }

        if (!_ledger.TryGetMarketConfig(bandOrder.Place, bandOrder.Commodity, out _))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                bandOrder.Place,
                StationCommandRefusal.InvalidOrder,
                $"PriceBandOrder target {bandOrder.Place} has no market config for {bandOrder.Commodity}."));
            return;
        }

        if (bandOrder.MinPrice <= 0L ||
            bandOrder.MaxPrice < bandOrder.MinPrice ||
            bandOrder.TargetStock < 0L ||
            bandOrder.TargetStock > MaxPriceBandTargetStock)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                bandOrder.Place,
                StationCommandRefusal.InvalidOrder,
                $"Invalid price band (MinPrice={bandOrder.MinPrice}, MaxPrice={bandOrder.MaxPrice}, TargetStock={bandOrder.TargetStock}, MaxTargetStock={MaxPriceBandTargetStock})."));
            return;
        }

        LedgerCommitResult commit = _ledger.TryCommit(new LedgerCommit(commitPrefix, new LedgerOp[]
        {
            new SetPriceBandOp(bandOrder.Place, bandOrder.Commodity, PriceBand.FromOrder(bandOrder), "order-price-band")
        }));
        if (commit.Succeeded)
        {
            PublishChangedQuotes(bandOrder.Place, bandOrder.Commodity);
        }
    }

    private void ExecuteHaulOrder(
        string commitPrefix,
        FictionalMinutes now,
        StrategicOrder order,
        HaulOrder haul,
        List<StrategicRecord> factsOut)
    {
        if (!_allowInstantHaulOrders)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                haul.Origin,
                StationCommandRefusal.UnsupportedTarget,
                "Instant HaulOrder disabled in physical-ship Profits Rising mode."));
            return;
        }

        if (!haul.Commodity.HasValue || haul.Quantity <= 0L)
        {
            return;
        }

        if (!_stationOwners.TryGetValue(haul.Origin, out ActorKey originOwner) || originOwner != order.Actor)
        {
            return;
        }

        bool originLive = IsStationLive(haul.Origin);
        if (haul.Origin == haul.Destination)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                haul.Origin,
                StationCommandRefusal.InvalidOrder,
                $"Haul origin and destination are identical ({haul.Origin})."));
            if (originLive && _placeCells.TryGetValue(haul.Origin, out CellKey sameCell))
            {
                factsOut.Add(CreateOriginRecord(
                    haul.Origin,
                    now,
                    order.Actor,
                    sameCell,
                    new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "same-place-haul")));
            }
            return;
        }

        if (!_placeCells.TryGetValue(haul.Origin, out CellKey originCell) ||
            !_placeCells.TryGetValue(haul.Destination, out CellKey destCell) ||
            originCell != order.Cell ||
            originCell != destCell)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                haul.Origin,
                StationCommandRefusal.InvalidOrder,
                $"Cross-cell haul rejected (orderCell={order.Cell}, origin={haul.Origin}, dest={haul.Destination})."));
            if (originLive && _placeCells.TryGetValue(haul.Origin, out CellKey receiptCell))
            {
                factsOut.Add(CreateOriginRecord(
                    haul.Origin,
                    now,
                    order.Actor,
                    receiptCell,
                    new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "cross-cell-haul")));
            }
            return;
        }

        if (!originLive || !IsStationLive(haul.Destination))
        {
            return;
        }

        if (!_stationOwners.TryGetValue(haul.Destination, out ActorKey destOwner))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                haul.Destination,
                StationCommandRefusal.InvalidOrder,
                $"Haul destination {haul.Destination} is unknown."));
            factsOut.Add(CreateOriginRecord(
                haul.Origin,
                now,
                order.Actor,
                originCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "unowned-destination")));
            return;
        }

        if (destOwner != order.Actor)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                haul.Destination,
                StationCommandRefusal.InvalidOrder,
                $"Haul destination {haul.Destination} is not owned by {order.Actor}."));
            factsOut.Add(CreateOriginRecord(
                haul.Origin,
                now,
                order.Actor,
                originCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "unowned-destination")));
            return;
        }

        if (!_stationEntities.TryGetValue(haul.Origin, out OrbitalEntity originStation) ||
            !_stationEntities.TryGetValue(haul.Destination, out OrbitalEntity destStation) ||
            !_commodityByNjordr.TryGetValue(haul.Commodity.Value, out CommodityEntry entry))
        {
            return;
        }

        long prodAvail = CountProductsStock(originStation, entry.RecordKey);
        long ledgerAvail = _ledger.GetStock(haul.Origin, haul.Commodity.Value);
        long maxSend = Math.Min(haul.Quantity, Math.Min(prodAvail, ledgerAvail));
        if (maxSend <= 0L)
        {
            factsOut.Add(CreateOriginRecord(
                haul.Origin,
                now,
                order.Actor,
                originCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "no-products-stock")));
            return;
        }

        bool allowUnorderedProductsFallback = StationWants.Makes(destStation).Count == 0;
        int requestedCap = (int)Math.Min(int.MaxValue, maxSend);
        int fitQty = TryDeliverToLanding(destStation, entry, requestedCap, allowUnorderedProductsFallback, commit: false);
        long moveQty = Math.Min(maxSend, fitQty);
        if (moveQty <= 0L)
        {
            factsOut.Add(CreateOriginRecord(
                haul.Origin,
                now,
                order.Actor,
                originCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "destination-full")));
            return;
        }

        LedgerCommitResult commit = _ledger.TryCommit(new LedgerCommit(commitPrefix, new LedgerOp[]
        {
            new TransferStockOp(haul.Origin, haul.Destination, haul.Commodity.Value, moveQty, "haul")
        }));

        if (!commit.Succeeded)
        {
            factsOut.Add(CreateOriginRecord(
                haul.Origin,
                now,
                order.Actor,
                originCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "ledger-commit-failed")));
            return;
        }

        if (!TryTakeFromProductsBays(originStation, entry.RecordKey, (int)moveQty))
        {
            throw new InvalidOperationException($"Bay/Ledger divergence withdrawing {moveQty} of {entry.RecordKey} from {haul.Origin}.");
        }

        int delivered = TryDeliverToLanding(destStation, entry, (int)moveQty, allowUnorderedProductsFallback, commit: true);
        if (delivered != (int)moveQty)
        {
            throw new InvalidOperationException($"Bay/Ledger divergence delivering {moveQty} of {entry.RecordKey} to {haul.Destination}: delivered {delivered}.");
        }

        _lastSyncedCargoRevision[haul.Origin] = originStation.CargoRevision;
        _lastSyncedCargoRevision[haul.Destination] = destStation.CargoRevision;
        PublishChangedQuotes(haul.Origin, haul.Commodity.Value);
        PublishChangedQuotes(haul.Destination, haul.Commodity.Value);

        factsOut.Add(CreateOriginRecord(
            haul.Origin,
            now,
            order.Actor,
            originCell,
            new DeliveryReceiptRecord(order.Id, order.Commitment, haul.Commodity.Value, moveQty, 0L, succeeded: true, "haul-settled")));

        if (_actorToSide.TryGetValue(order.Actor, out int sideId))
        {
            _haulsSettledBySide[sideId]++;
        }
    }

    private void ExecuteTradeOrder(
        string commitPrefix,
        FictionalMinutes now,
        StrategicOrder order,
        TradeOrder trade,
        Dictionary<PlaceCommodityKey, long> tickSettledVolume,
        List<StrategicRecord> factsOut)
    {
        if (!_stationOwners.TryGetValue(trade.Place, out ActorKey placeOwner) || placeOwner != order.Actor)
        {
            return;
        }

        if (!IsStationLive(trade.Place))
        {
            return;
        }

        if (!_stationEntities.TryGetValue(trade.Place, out OrbitalEntity placeStation) ||
            !_commodityByNjordr.TryGetValue(trade.Commodity, out CommodityEntry entry))
        {
            return;
        }

        CellKey placeCell = _placeCells[trade.Place];
        List<PlaceKey> peers = _placesByCell[placeCell];

        PlaceKey bestPeer = default;
        long bestPrice = trade.Side == TradeSide.Buy ? long.MaxValue : long.MinValue;
        long bestFillQty = 0L;
        bool found = false;

        bool IsEmbargoedBetween(ActorKey a, ActorKey b)
        {
            if (_galaxy?.Standings == null) return false;
            if (!_actorToFaction.TryGetValue(a, out Faction fa) || !_actorToFaction.TryGetValue(b, out Faction fb))
                return false;
            return _galaxy.Standings.IsEmbargoed(fa, fb) || _galaxy.Standings.IsEmbargoed(fb, fa);
        }

        if (trade.Side == TradeSide.Buy)
        {
            long buyerSol = _ledger.GetBalance(placeCell, order.Actor, SolCurrency);

            for (int i = 0; i < peers.Count; i++)
            {
                PlaceKey q = peers[i];
                if (q == trade.Place) continue;
                if (!IsStationLive(q)) continue;
                if (!_ledger.TryGetMarketConfig(q, trade.Commodity, out MarketBandConfig qConfig) || qConfig == null) continue;
                if (qConfig.Operator == order.Actor) continue;
                if (IsEmbargoedBetween(order.Actor, qConfig.Operator)) continue;
                if (!_ledger.TryQuoteBand(q, trade.Commodity, out PriceQuote qQuote)) continue;
                if (qQuote.AskPrice <= 0L) continue;
                if (qQuote.AskPrice > trade.LimitPrice) continue;

                OrbitalEntity qStation = _stationEntities[q];
                long qProd = CountProductsStock(qStation, entry.RecordKey);
                long qLedger = _ledger.GetStock(q, trade.Commodity);
                long qAvail = Math.Min(qProd, qLedger);
                if (qAvail <= 0L) continue;

                long affordCap = Math.Min(buyerSol / qQuote.AskPrice, long.MaxValue / qQuote.AskPrice);
                if (affordCap <= 0L) continue;

                int wantCap = (int)Math.Min(int.MaxValue, Math.Min(trade.Quantity, Math.Min(qAvail, affordCap)));
                if (wantCap <= 0) continue;

                int fitQty = TryDeliverToLanding(placeStation, entry, wantCap, allowUnorderedProductsFallback: false, commit: false);
                if (fitQty <= 0) continue;

                long fillQty = Math.Min(wantCap, fitQty);
                if (!found || qQuote.AskPrice < bestPrice || (qQuote.AskPrice == bestPrice && q.CompareTo(bestPeer) < 0))
                {
                    found = true;
                    bestPeer = q;
                    bestPrice = qQuote.AskPrice;
                    bestFillQty = fillQty;
                }
            }
        }
        else
        {
            long srcProd = CountProductsStock(placeStation, entry.RecordKey);
            long srcLedger = _ledger.GetStock(trade.Place, trade.Commodity);
            long srcAvail = Math.Min(srcProd, srcLedger);
            if (srcAvail <= 0L)
            {
                factsOut.Add(CreateOriginRecord(
                    trade.Place,
                    now,
                    order.Actor,
                    placeCell,
                    new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "no-products-stock")));
                return;
            }

            for (int i = 0; i < peers.Count; i++)
            {
                PlaceKey q = peers[i];
                if (q == trade.Place) continue;
                if (!IsStationLive(q)) continue;
                if (!_ledger.TryGetMarketConfig(q, trade.Commodity, out MarketBandConfig qConfig) || qConfig == null) continue;
                if (qConfig.Operator == order.Actor) continue;
                if (IsEmbargoedBetween(order.Actor, qConfig.Operator)) continue;
                if (!_ledger.TryQuoteBand(q, trade.Commodity, out PriceQuote qQuote)) continue;
                if (qQuote.BidPrice <= 0L) continue;
                if (qQuote.BidPrice < trade.LimitPrice) continue;

                long qOwnerSol = _ledger.GetBalance(placeCell, qConfig.Operator, SolCurrency);
                long affordCap = Math.Min(qOwnerSol / qQuote.BidPrice, long.MaxValue / qQuote.BidPrice);
                if (affordCap <= 0L) continue;

                int wantCap = (int)Math.Min(int.MaxValue, Math.Min(trade.Quantity, Math.Min(srcAvail, affordCap)));
                if (wantCap <= 0) continue;

                OrbitalEntity qStation = _stationEntities[q];
                int fitQty = TryDeliverToLanding(qStation, entry, wantCap, allowUnorderedProductsFallback: false, commit: false);
                if (fitQty <= 0) continue;

                long fillQty = Math.Min(wantCap, fitQty);
                if (!found || qQuote.BidPrice > bestPrice || (qQuote.BidPrice == bestPrice && q.CompareTo(bestPeer) < 0))
                {
                    found = true;
                    bestPeer = q;
                    bestPrice = qQuote.BidPrice;
                    bestFillQty = fillQty;
                }
            }
        }

        if (!found || bestFillQty <= 0L)
        {
            factsOut.Add(CreateOriginRecord(
                trade.Place,
                now,
                order.Actor,
                placeCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "no-matching-peer")));
            return;
        }

        LedgerCommitResult commit = _ledger.TryCommit(new LedgerCommit(commitPrefix, new LedgerOp[]
        {
            new SettleBandTradeOp(
                bestPeer,
                order.Actor,
                trade.Place,
                trade.Side,
                trade.Commodity,
                bestFillQty,
                trade.LimitPrice,
                "peer-trade")
        }));

        if (!commit.Succeeded)
        {
            factsOut.Add(CreateOriginRecord(
                trade.Place,
                now,
                order.Actor,
                placeCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "ledger-commit-failed")));
            return;
        }

        OrbitalEntity srcEntity = trade.Side == TradeSide.Buy ? _stationEntities[bestPeer] : placeStation;
        OrbitalEntity dstEntity = trade.Side == TradeSide.Buy ? placeStation : _stationEntities[bestPeer];

        if (!TryTakeFromProductsBays(srcEntity, entry.RecordKey, (int)bestFillQty))
        {
            throw new InvalidOperationException($"Bay/Ledger divergence withdrawing {bestFillQty} of {entry.RecordKey} for trade.");
        }

        int delivered = TryDeliverToLanding(dstEntity, entry, (int)bestFillQty, allowUnorderedProductsFallback: false, commit: true);
        if (delivered != (int)bestFillQty)
        {
            throw new InvalidOperationException($"Bay/Ledger divergence delivering {bestFillQty} of {entry.RecordKey} for trade: delivered {delivered}.");
        }

        _lastSyncedCargoRevision[trade.Place] = placeStation.CargoRevision;
        _lastSyncedCargoRevision[bestPeer] = _stationEntities[bestPeer].CargoRevision;
        PublishChangedQuotes(bestPeer, trade.Commodity);
        PublishChangedQuotes(trade.Place, trade.Commodity);

        var peerPc = new PlaceCommodityKey(bestPeer, trade.Commodity);
        tickSettledVolume.TryGetValue(peerPc, out long prevPeerVol);
        tickSettledVolume[peerPc] = prevPeerVol + bestFillQty;

        var placePc = new PlaceCommodityKey(trade.Place, trade.Commodity);
        tickSettledVolume.TryGetValue(placePc, out long prevPlaceVol);
        tickSettledVolume[placePc] = prevPlaceVol + bestFillQty;

        long settledPrice = bestPrice * bestFillQty;
        factsOut.Add(CreateOriginRecord(
            trade.Place,
            now,
            order.Actor,
            placeCell,
            new DeliveryReceiptRecord(order.Id, order.Commitment, trade.Commodity, bestFillQty, settledPrice, succeeded: true, "trade-settled")));

        if (_actorToSide.TryGetValue(order.Actor, out int sideId))
        {
            _tradesSettledBySide[sideId]++;
        }
    }

    private void ExecutePostObligationOrder(string commitPrefix, StrategicOrder order, PostObligationOrder post)
    {
        if (!_stationOwners.TryGetValue(post.IssuingPlace, out ActorKey issuingOwner) || issuingOwner != order.Actor)
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                post.IssuingPlace,
                StationCommandRefusal.InvalidOrder,
                "Issuing place is unknown or not owned by the order actor."));
            return;
        }

        if (!IsStationLive(post.IssuingPlace))
        {
            _lastTickRejections.Add(new OrderExecutionRejection(
                order.Id,
                order.Payload.Kind,
                post.IssuingPlace,
                StationCommandRefusal.UnsupportedTarget,
                "Issuing station is not live."));
            return;
        }

        CellKey placeCell = _placeCells[post.IssuingPlace];
        if (post.EscrowReward > 0L)
        {
            if (!post.EscrowCell.HasValue || post.EscrowCell.Value != placeCell)
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    post.IssuingPlace,
                    StationCommandRefusal.InvalidOrder,
                    $"EscrowCell '{post.EscrowCell}' does not match issuing place cell '{placeCell}'."));
                return;
            }

            long balance = _ledger.GetBalance(post.EscrowCell.Value, order.Actor, SolCurrency);
            if (balance < post.EscrowReward)
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    post.IssuingPlace,
                    StationCommandRefusal.InsufficientMaterials,
                    $"Insufficient Sol balance {balance} for escrow reward {post.EscrowReward}."));
                return;
            }

            LedgerCommitResult lockCommit = _ledger.TryCommit(new LedgerCommit(commitPrefix, new LedgerOp[]
            {
                new LockEscrowOp(order.Commitment, post.EscrowCell.Value, order.Actor, SolCurrency, post.EscrowReward, "lock-escrow")
            }));
            if (!lockCommit.Succeeded)
            {
                _lastTickRejections.Add(new OrderExecutionRejection(
                    order.Id,
                    order.Payload.Kind,
                    post.IssuingPlace,
                    StationCommandRefusal.InvalidOrder,
                    $"Failed to lock escrow: {lockCommit.FailureReason} ({lockCommit.Detail})."));
                return;
            }
        }

        long baselineStock = post.Commodity.HasValue
            ? _ledger.GetStock(post.IssuingPlace, post.Commodity.Value)
            : 0L;
        _openObligations[order.Commitment] = new TrackedObligation(
            order.Commitment,
            post.IssuingPlace,
            post.Commodity,
            post.Quantity,
            baselineStock);
    }

    private void ExecuteContractSettlementOrder(
        string commitPrefix,
        FictionalMinutes now,
        StrategicOrder order,
        ContractSettlementOrder settle,
        List<StrategicRecord> factsOut)
    {
        if (!IsStationLive(settle.Place))
        {
            return;
        }

        _pendingContractSettlements.Add(order.Commitment);
        CellKey placeCell = _placeCells[settle.Place];

        if (!_ledger.TryGetEscrow(order.Commitment, out EscrowHold escrow) || escrow == null)
        {
            bool expectsEscrow = _gate != null
                ? _gate.TryGetCommitment(order.Commitment, out CommitmentRecord rec) && rec != null && rec.EscrowAmount > 0L
                : (_commitmentEscrowLookup?.Invoke(order.Commitment) ?? 0L) > 0L;
            if (expectsEscrow || settle.PaidAmount > 0L)
            {
                factsOut.Add(CreateOriginRecord(
                    settle.Place,
                    now,
                    order.Actor,
                    placeCell,
                    new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "missing-escrow")));
                return;
            }

            factsOut.Add(CreateOriginRecord(
                settle.Place,
                now,
                order.Actor,
                placeCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: true, "no-escrow-settled")));
            return;
        }

        if (settle.PaidAmount > 0L && !settle.SettledBy.HasValue)
        {
            factsOut.Add(CreateOriginRecord(
                settle.Place,
                now,
                order.Actor,
                placeCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "missing-party-actor")));
            return;
        }

        LedgerCommitResult commit = _ledger.TryCommit(new LedgerCommit(commitPrefix, new LedgerOp[]
        {
            new SettleEscrowOp(order.Commitment, settle.SettledBy, settle.PaidAmount, "contract-settlement")
        }));

        if (commit.Succeeded)
        {
            _openObligations.Remove(order.Commitment);
            factsOut.Add(CreateOriginRecord(
                settle.Place,
                now,
                order.Actor,
                placeCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, settle.PaidAmount, succeeded: true, "escrow-settled")));
        }
        else
        {
            factsOut.Add(CreateOriginRecord(
                settle.Place,
                now,
                order.Actor,
                placeCell,
                new DeliveryReceiptRecord(order.Id, order.Commitment, null, 0L, 0L, succeeded: false, "escrow-settle-failed")));
        }
    }

    private void ExecuteTransferOwnershipOrder(
        string commitPrefix,
        FictionalMinutes now,
        StrategicOrder order,
        TransferOwnershipOrder transfer,
        List<StrategicRecord> factsOut)
    {
        if (_sameTickOwnershipFlipped.Contains(transfer.Place))
        {
            return;
        }

        if (!_stationOwners.TryGetValue(transfer.Place, out ActorKey currentOwner) || currentOwner != order.Actor)
        {
            return;
        }

        if (!IsStationLive(transfer.Place))
        {
            return;
        }

        if (transfer.NewOwner == order.Actor)
        {
            return;
        }

        if (!_actorToFaction.TryGetValue(transfer.NewOwner, out Faction targetFaction))
        {
            return;
        }

        CellKey placeCell = _placeCells[transfer.Place];

        if (transfer.ReceivingOffice.HasValue)
        {
            if (_gate != null &&
                (!_gate.TryGetOffice(transfer.ReceivingOffice.Value, out OfficeRegistration reg) ||
                 reg == null ||
                 reg.Cell != placeCell ||
                 reg.Office.Institution != transfer.NewOwner))
            {
                return;
            }
        }

        bool stalledOnTransfer = IsStationStalled(transfer.Place);

        if (_configuredMarketsByPlace.TryGetValue(transfer.Place, out SortedSet<CommodityKey> configured) && configured.Count > 0)
        {
            var ops = new List<LedgerOp>(configured.Count);
            foreach (CommodityKey commodity in configured)
            {
                if (_ledger.TryGetMarketConfig(transfer.Place, commodity, out MarketBandConfig existing) && existing != null)
                {
                    ops.Add(new ConfigureMarketBandOp(
                        transfer.Place,
                        commodity,
                        transfer.NewOwner,
                        existing.Currency,
                        existing.CatalogAnchorPrice,
                        existing.Spread,
                        existing.Band,
                        "transfer-operator"));
                }
            }

            if (ops.Count > 0)
            {
                LedgerCommitResult commit = _ledger.TryCommit(new LedgerCommit(commitPrefix, ops));
                if (!commit.Succeeded)
                {
                    return;
                }
            }
        }

        int newOwnerControlledBefore = -1;
        bool hasNewOwnerSide = _actorToSide.TryGetValue(transfer.NewOwner, out int newOwnerSide) &&
            newOwnerSide >= 0 && newOwnerSide < _sideGainedStation.Length;
        if (hasNewOwnerSide)
        {
            newOwnerControlledBefore = CountControlledContestedZones(newOwnerSide, excludeStalledImmune: true);
        }

        _stationOwners[transfer.Place] = transfer.NewOwner;
        _stationEntities[transfer.Place].Faction = targetFaction;
        _sameTickOwnershipFlipped.Add(transfer.Place);

        // BUG-15 guard: any unsolicited incoming transfer carries a bounded grace window so
        // near-stalled poison gifts (1 tick of inputs remaining) cannot bypass immunity and
        // depress the receiver's welfare_ratio on the following tick.
        _stalledGiftImmune[transfer.Place] = new StalledGiftImmunity(
            transfer.NewOwner,
            _tickCount + StalledGiftGraceTicks,
            stalledOnTransfer);

        if (!stalledOnTransfer && hasNewOwnerSide)
        {
            bool genesisDominant = _genesisContestedDominanceSides != null
                && newOwnerSide < _genesisContestedDominanceSides.Length
                && _genesisContestedDominanceSides[newOwnerSide];
            if (genesisDominant)
            {
                int controlledAfter = CountControlledContestedZones(newOwnerSide, excludeStalledImmune: true);
                if (controlledAfter > newOwnerControlledBefore &&
                    controlledAfter > _genesisContestedZones[newOwnerSide])
                {
                    _sideGainedStation[newOwnerSide] = true;
                }
            }
            else
            {
                _sideGainedStation[newOwnerSide] = true;
            }
        }

        factsOut.Add(CreateOriginRecord(
            transfer.Place,
            now,
            currentOwner,
            placeCell,
            new OwnershipChangedRecord(transfer.Place, currentOwner, transfer.NewOwner, order.Id)));
    }

    private void OnWarmZoneLifecycleSync(int zoneIndex, Zone zone)
    {
        if (_disposed) return;
        SyncWarmZoneStock(zoneIndex);
    }

    public int SyncActiveZoneStock() => SyncWarmZoneStock(null);

    public int SyncWarmZoneStock(int? onlyZoneIndex = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AetheriaNjordrWorld));

        var places = new List<PlaceKey>();
        if (onlyZoneIndex.HasValue)
        {
            int idx = onlyZoneIndex.Value;
            if (idx < 0 || idx >= _allCells.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(onlyZoneIndex), idx, $"onlyZoneIndex must be in [0, {_allCells.Count - 1}].");
            }
            places.AddRange(_placesByCell[_allCells[idx]]);
        }
        else
        {
            IReadOnlyList<int> warmIndices = _warmZones.WarmZoneIndices;
            for (int w = 0; w < warmIndices.Count; w++)
            {
                places.AddRange(_placesByCell[_allCells[warmIndices[w]]]);
            }
        }

        if (places.Count == 0)
        {
            return 0;
        }

        int retiredDeltas = RetireDeadStations(places);

        var changedPlaces = new List<(PlaceKey Place, OrbitalEntity Station)>();
        for (int i = 0; i < places.Count; i++)
        {
            PlaceKey place = places[i];
            if (!IsStationLive(place)) continue;
            OrbitalEntity station = _stationEntities[place];
            if (!_lastSyncedCargoRevision.TryGetValue(place, out long lastRev) || lastRev != station.CargoRevision)
            {
                changedPlaces.Add((place, station));
            }
        }

        int committedDeltas = retiredDeltas;
        if (changedPlaces.Count > 0)
        {
            var before = new SortedDictionary<PlaceCommodityKey, long>();
            var after = new SortedDictionary<PlaceCommodityKey, long>();

            for (int p = 0; p < changedPlaces.Count; p++)
            {
                (PlaceKey place, OrbitalEntity station) = changedPlaces[p];
                var seenCommodities = new HashSet<CommodityKey>();

                for (int b = 0; b < station.CargoBays.Count; b++)
                {
                    foreach (KeyValuePair<CultRecordKey, List<ItemInstance>> itemKvp in station.CargoBays[b].ItemsOfType)
                    {
                        if (!_commodityByRecord.TryGetValue(itemKvp.Key, out CommodityEntry entry)) continue;
                        int qty = 0;
                        List<ItemInstance> items = itemKvp.Value;
                        for (int i = 0; i < items.Count; i++)
                        {
                            qty += items[i] is ICommodityStack stack ? stack.Quantity : 1;
                        }
                        if (qty > 0)
                        {
                            var pc = new PlaceCommodityKey(place, entry.Key);
                            after.TryGetValue(pc, out long cur);
                            after[pc] = cur + qty;
                            seenCommodities.Add(entry.Key);
                        }
                    }
                }

                if (_configuredMarketsByPlace.TryGetValue(place, out SortedSet<CommodityKey> configured))
                {
                    foreach (CommodityKey commodity in configured)
                    {
                        seenCommodities.Add(commodity);
                    }
                }

                for (int c = 0; c < _commodities.Count; c++)
                {
                    CommodityKey commodity = _commodities[c].Key;
                    if (_ledger.GetStock(place, commodity) != 0L)
                    {
                        seenCommodities.Add(commodity);
                    }
                }

                foreach (CommodityKey commodity in seenCommodities)
                {
                    var pc = new PlaceCommodityKey(place, commodity);
                    before[pc] = _ledger.GetStock(place, commodity);
                }
            }

            committedDeltas += CommitStockDeltas(
                $"rz-{_tickCount}-{_reactiveSyncSeq}",
                before,
                after,
                StockFlowKind.EntityInflow,
                StockSinkKind.EntityOutflow,
                "zone-sync",
                "zone-sync",
                incrementSeqOnCommit: true);

            for (int p = 0; p < changedPlaces.Count; p++)
            {
                _lastSyncedCargoRevision[changedPlaces[p].Place] = changedPlaces[p].Station.CargoRevision;
            }
        }

        // Always drain gross Entity.ProducedCommodityUnits independently of changedPlaces / delta == 0L.
        AccountProducedCommodityUnits(places);

        return committedDeltas;
    }

    private int RetireDeadStations(IEnumerable<PlaceKey> places)
    {
        var ops = new List<LedgerOp>();
        var changedKeys = new List<PlaceCommodityKey>();
        HashSet<PlaceKey> retiredSet = null;

        foreach (PlaceKey place in places)
        {
            if (IsStationLive(place)) continue;
            retiredSet ??= new HashSet<PlaceKey>();
            if (!retiredSet.Add(place)) continue;

            _stalledGiftImmune.Remove(place);
            for (int c = 0; c < _commodities.Count; c++)
            {
                CommodityKey commodity = _commodities[c].Key;
                long stock = _ledger.GetStock(place, commodity);
                if (stock > 0L)
                {
                    ops.Add(new ConsumeStockOp(place, commodity, stock, StockSinkKind.Destruction, "station-destroyed"));
                    changedKeys.Add(new PlaceCommodityKey(place, commodity));
                }
            }
        }

        if (ops.Count > 0)
        {
            string commitId = $"destroy-{_tickCount}-{++_reactiveSyncSeq}";
            LedgerCommitResult res = _ledger.TryCommit(new LedgerCommit(commitId, ops));
            if (!res.Succeeded)
            {
                throw new InvalidOperationException($"Commit '{commitId}' dead-station stock retirement failed ({res.FailureReason}): {res.Detail}");
            }

            for (int i = 0; i < changedKeys.Count; i++)
            {
                PublishChangedQuotes(changedKeys[i].Place, changedKeys[i].Commodity);
            }
        }

        if (retiredSet != null && _openObligations.Count > 0)
        {
            DefaultDeadStationObligations(retiredSet);
        }

        return changedKeys.Count;
    }

    private void DefaultDeadStationObligations(ISet<PlaceKey> deadPlaces = null)
    {
        if (_openObligations.Count == 0) return;

        var toDefault = new List<CommitmentKey>();
        foreach (KeyValuePair<CommitmentKey, TrackedObligation> kvp in _openObligations)
        {
            bool isDead = deadPlaces != null
                ? deadPlaces.Contains(kvp.Value.IssuingPlace)
                : !IsStationLive(kvp.Value.IssuingPlace);
            if (isDead)
            {
                toDefault.Add(kvp.Key);
            }
        }

        if (toDefault.Count == 0) return;

        var refundOps = new List<LedgerOp>();
        for (int i = 0; i < toDefault.Count; i++)
        {
            CommitmentKey ck = toDefault[i];
            if (_ledger.TryGetEscrow(ck, out EscrowHold escrow) && escrow != null)
            {
                refundOps.Add(new SettleEscrowOp(ck, null, 0L, "station-destroyed"));
            }
        }

        if (refundOps.Count > 0)
        {
            string commitId = $"destroy-escrow-{_tickCount}-{++_reactiveSyncSeq}";
            LedgerCommitResult res = _ledger.TryCommit(new LedgerCommit(commitId, refundOps));
            if (!res.Succeeded)
            {
                throw new InvalidOperationException($"Commit '{commitId}' dead-station escrow refund failed ({res.FailureReason}): {res.Detail}");
            }
        }

        for (int i = 0; i < toDefault.Count; i++)
        {
            CommitmentKey ck = toDefault[i];
            _openObligations.Remove(ck);
            if (_gate != null &&
                _gate.TryGetCommitment(ck, out CommitmentRecord rec) &&
                rec != null &&
                rec.Status == CommitmentStatus.Active)
            {
                _gate.DischargeCommitment(ck, CommitmentStatus.Defaulted);
            }
        }
    }

    private void AccountAllProducedCommodityUnits()
    {
        AccountProducedCommodityUnits(_stationEntities.Keys);
    }

    private void AccountProducedCommodityUnits(IEnumerable<PlaceKey> places)
    {
        foreach (PlaceKey place in places)
        {
            if (!_stationEntities.TryGetValue(place, out OrbitalEntity station)) continue;
            long current = station.ProducedCommodityUnits;
            _lastAccountedProducedUnits.TryGetValue(place, out long previous);
            long delta = current - previous;
            if (delta > 0L)
            {
                _lastAccountedProducedUnits[place] = current;
                if (_actorToSide.TryGetValue(_stationOwners[place], out int sideId))
                {
                    _industrialOutputBySide[sideId] += delta;
                }
            }
        }
    }

    private void RefreshAllLiveCargoRevisions()
    {
        foreach (KeyValuePair<PlaceKey, OrbitalEntity> kvp in _stationEntities)
        {
            if (IsStationLive(kvp.Key))
            {
                _lastSyncedCargoRevision[kvp.Key] = kvp.Value.CargoRevision;
            }
        }
    }

    private void PublishChangedQuotes(PlaceKey place, CommodityKey commodity)
    {
        if (!_ledger.TryQuoteBand(place, commodity, out PriceQuote quote))
        {
            return;
        }

        var key = new PlaceCommodityKey(place, commodity);
        if (_lastPublishedQuotes.TryGetValue(key, out PriceQuote prev) && prev.Equals(quote))
        {
            return;
        }

        _lastPublishedQuotes[key] = quote;
        PriceQuoteChanged?.Invoke(place, commodity, quote);
    }

    private SortedDictionary<PlaceCommodityKey, long> SnapshotAllStationStock()
    {
        var snapshot = new SortedDictionary<PlaceCommodityKey, long>();
        foreach (KeyValuePair<PlaceKey, OrbitalEntity> kvp in _stationEntities)
        {
            PlaceKey place = kvp.Key;
            if (!IsStationLive(place)) continue;
            OrbitalEntity station = kvp.Value;

            for (int b = 0; b < station.CargoBays.Count; b++)
            {
                foreach (KeyValuePair<CultRecordKey, List<ItemInstance>> itemKvp in station.CargoBays[b].ItemsOfType)
                {
                    if (!_commodityByRecord.TryGetValue(itemKvp.Key, out CommodityEntry entry)) continue;
                    int qty = 0;
                    List<ItemInstance> items = itemKvp.Value;
                    for (int i = 0; i < items.Count; i++)
                    {
                        qty += items[i] is ICommodityStack stack ? stack.Quantity : 1;
                    }
                    if (qty > 0)
                    {
                        var pc = new PlaceCommodityKey(place, entry.Key);
                        snapshot.TryGetValue(pc, out long cur);
                        snapshot[pc] = cur + qty;
                    }
                }
            }
        }

        return snapshot;
    }

    private void CommitNetSimulationDeltas(
        long tick,
        SortedDictionary<PlaceCommodityKey, long> before,
        SortedDictionary<PlaceCommodityKey, long> after)
    {
        CommitStockDeltas(
            $"t{tick}-sim",
            before,
            after,
            StockFlowKind.ProductionOutput,
            StockSinkKind.ProductionInput,
            "sim-output",
            "sim-input",
            incrementSeqOnCommit: false);
    }

    private int CommitStockDeltas(
        string commitId,
        SortedDictionary<PlaceCommodityKey, long> before,
        SortedDictionary<PlaceCommodityKey, long> after,
        StockFlowKind flowKind,
        StockSinkKind sinkKind,
        string inflowReasonCode,
        string outflowReasonCode,
        bool incrementSeqOnCommit)
    {
        var keys = new SortedSet<PlaceCommodityKey>();
        foreach (PlaceCommodityKey k in before.Keys) keys.Add(k);
        foreach (PlaceCommodityKey k in after.Keys) keys.Add(k);

        var ops = new List<LedgerOp>();
        var changedKeys = new List<PlaceCommodityKey>();
        foreach (PlaceCommodityKey pc in keys)
        {
            before.TryGetValue(pc, out long prevQty);
            after.TryGetValue(pc, out long nextQty);
            long delta = nextQty - prevQty;
            if (delta == 0L) continue;

            changedKeys.Add(pc);
            if (delta > 0L)
            {
                if (!_ledger.TryGetMarketConfig(pc.Place, pc.Commodity, out _))
                {
                    CommodityEntry entry = _commodityByNjordr[pc.Commodity];
                    long anchor = entry.CatalogAnchorPrice;
                    long minPrice = Math.Max(1L, anchor / 2L);
                    long maxPrice = Math.Max(minPrice, anchor * 2L);
                    ops.Add(new ConfigureMarketBandOp(
                        pc.Place,
                        pc.Commodity,
                        _stationOwners[pc.Place],
                        SolCurrency,
                        anchor,
                        PriceSpreadBps.Symmetric(DefaultSpreadBps),
                        new PriceBand(minPrice, maxPrice, DefaultTargetStock),
                        "sim-market-init"));
                    _configuredMarketsByPlace[pc.Place].Add(pc.Commodity);
                }

                ops.Add(new IssueStockOp(pc.Place, pc.Commodity, delta, flowKind, inflowReasonCode));
            }
            else
            {
                ops.Add(new ConsumeStockOp(pc.Place, pc.Commodity, -delta, sinkKind, outflowReasonCode));
            }
        }

        if (ops.Count > 0)
        {
            if (incrementSeqOnCommit)
            {
                _reactiveSyncSeq++;
            }

            LedgerCommitResult res = _ledger.TryCommit(new LedgerCommit(commitId, ops));
            if (!res.Succeeded)
            {
                throw new InvalidOperationException($"Commit '{commitId}' stock delta failed ({res.FailureReason}): {res.Detail}");
            }

            for (int i = 0; i < changedKeys.Count; i++)
            {
                PublishChangedQuotes(changedKeys[i].Place, changedKeys[i].Commodity);
            }
        }

        return changedKeys.Count;
    }

    private bool ApplyOptionalGateFlow(long tick)
    {
        if (!_gateConfig.Enabled || _gateConfig.MaxUnitsPerTick <= 0L)
        {
            return false;
        }

        long remaining = _gateConfig.MaxUnitsPerTick;
        int opIndex = 0;
        bool anyCommitted = false;

        foreach (KeyValuePair<PlaceKey, SortedSet<CommodityKey>> kvp in _configuredMarketsByPlace)
        {
            if (remaining <= 0L) break;
            PlaceKey place = kvp.Key;
            if (!IsStationLive(place)) continue;
            OrbitalEntity station = _stationEntities[place];
            CellKey cell = _placeCells[place];
            ActorKey owner = _stationOwners[place];

            foreach (CommodityKey commodity in kvp.Value)
            {
                if (remaining <= 0L) break;
                if (!_ledger.TryGetMarketConfig(place, commodity, out MarketBandConfig cfg) || cfg == null) continue;
                if (!_ledger.TryQuoteBand(place, commodity, out PriceQuote quote)) continue;

                long stock = _ledger.GetStock(place, commodity);
                if (stock >= cfg.Band.TargetStock) continue;

                long gateFloorPrice = Math.Max(1L, cfg.CatalogAnchorPrice);
                if (quote.BidPrice < gateFloorPrice) continue;

                CommodityEntry entry = _commodityByNjordr[commodity];
                long deficit = Math.Min(remaining, cfg.Band.TargetStock - stock);
                long ownerSol = _ledger.GetBalance(cell, owner, SolCurrency);
                long afford = Math.Min(deficit, ownerSol / quote.BidPrice);
                if (afford <= 0L) continue;

                int fit = TryDeliverToLanding(station, entry, (int)Math.Min(int.MaxValue, afford), allowUnorderedProductsFallback: false, commit: false);
                if (fit <= 0) continue;

                LedgerCommitResult res = _ledger.TryCommit(new LedgerCommit(
                    $"t{tick}-gate-{opIndex++}",
                    new LedgerOp[]
                    {
                        new SettleBandTradeOp(place, null, null, TradeSide.Sell, commodity, fit, gateFloorPrice, "gate-import")
                    }));
                if (!res.Succeeded) continue;

                int delivered = TryDeliverToLanding(station, entry, fit, allowUnorderedProductsFallback: false, commit: true);
                if (delivered != fit)
                {
                    throw new InvalidOperationException(
                        $"Gate flow bay/ledger divergence delivering {fit} of {entry.RecordKey} to {place}: delivered {delivered}.");
                }

                _lastSyncedCargoRevision[place] = station.CargoRevision;
                PublishChangedQuotes(place, commodity);

                remaining -= delivered;
                anyCommitted = true;
            }
        }

        return anyCommitted;
    }

    internal bool IsStationStalled(PlaceKey place)
    {
        if (!_stationEntities.TryGetValue(place, out OrbitalEntity station))
            return false;

        foreach (EquippedItem unit in station.Equipment)
        {
            foreach (Behavior behavior in unit.Behaviors)
            {
                if (behavior is Facility facility &&
                    (facility.Stall == Stall.Inputs || facility.Stall == Stall.Room))
                {
                    return true;
                }
                if (behavior is Habitation habitation && HasBasicHabitationShortfall(station, unit, habitation))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void AccumulateWelfareRatios()
    {
        var nonStalled = new int[_sideCount];
        var total = new int[_sideCount];

        foreach (KeyValuePair<PlaceKey, ActorKey> kvp in _stationOwners)
        {
            if (!IsStationLive(kvp.Key)) continue;
            if (!_actorToSide.TryGetValue(kvp.Value, out int sideId)) continue;
            OrbitalEntity station = _stationEntities[kvp.Key];

            int stationTotal = 0;
            int stationNonStalled = 0;
            foreach (EquippedItem unit in station.Equipment)
            {
                foreach (Behavior behavior in unit.Behaviors)
                {
                    if (behavior is Facility facility)
                    {
                        stationTotal++;
                        if (facility.Stall != Stall.Inputs && facility.Stall != Stall.Room)
                        {
                            stationNonStalled++;
                        }
                    }
                    else if (behavior is Habitation habitation)
                    {
                        stationTotal++;
                        if (!HasBasicHabitationShortfall(station, unit, habitation))
                        {
                            stationNonStalled++;
                        }
                    }
                }
            }

            if (_stalledGiftImmune.TryGetValue(kvp.Key, out StalledGiftImmunity immunity) && immunity.Owner == kvp.Value)
            {
                bool isStalled = stationTotal > stationNonStalled;
                if (_tickCount <= immunity.GraceUntilTick)
                {
                    if (isStalled)
                    {
                        if (!immunity.StalledDuringGrace)
                        {
                            _stalledGiftImmune[kvp.Key] = new StalledGiftImmunity(
                                immunity.Owner,
                                immunity.GraceUntilTick,
                                stalledDuringGrace: true);
                        }
                        // Immune poison-gifted or near-stalled station: do not depress receiver's welfare_ratio.
                        continue;
                    }
                }
                else if (!immunity.StalledDuringGrace)
                {
                    // Expiry-before-skip: station ran healthy through T..T+5, so a first stall on T+6 is NOT immune.
                    _stalledGiftImmune.Remove(kvp.Key);
                }
                else if (isStalled)
                {
                    // Stalled during grace and still stalled: keep immune until it runs unstalled.
                    continue;
                }
                else
                {
                    _stalledGiftImmune.Remove(kvp.Key);
                }
            }

            nonStalled[sideId] += stationNonStalled;
            int stationFloor = _stationGenesisWelfareUnits.TryGetValue(kvp.Key, out int genesisUnits)
                ? genesisUnits
                : 0;
            total[sideId] += Math.Max(stationTotal, stationFloor);
        }

        for (int s = 0; s < _sideCount; s++)
        {
            int effectiveDenominator = Math.Max(total[s], _genesisWelfareUnitsBySide[s]);
            double ratio = effectiveDenominator == 0 ? 0.0 : (double)nonStalled[s] / effectiveDenominator;
            _welfareSumBySide[s] += ratio;
        }
    }

    private void EmitPhase3Records(
        FictionalMinutes now,
        Dictionary<PlaceCommodityKey, long> tickSettledVolume,
        List<StrategicRecord> factsOut)
    {
        foreach (KeyValuePair<PlaceKey, SortedSet<CommodityKey>> kvp in _configuredMarketsByPlace)
        {
            PlaceKey place = kvp.Key;
            if (!IsStationLive(place)) continue;
            CellKey cell = _placeCells[place];
            ActorKey owner = _stationOwners[place];
            OrbitalEntity station = _stationEntities[place];

            foreach (CommodityKey commodity in kvp.Value)
            {
                if (_ledger.TryQuoteBand(place, commodity, out PriceQuote quote))
                {
                    tickSettledVolume.TryGetValue(new PlaceCommodityKey(place, commodity), out long settledVol);
                    long withdrawableStock = Math.Min(
                        quote.CommittedStock,
                        CountProductsStock(station, _commodityByNjordr[commodity].RecordKey));
                    factsOut.Add(CreateOriginRecord(
                        place,
                        now,
                        owner,
                        cell,
                        new MarketReportRecord(commodity, withdrawableStock, quote.BidPrice, quote.AskPrice, settledVol)));
                }
            }

            EmitStationShortages(place, cell, owner, station, now, factsOut);
        }
    }

    private void EmitStationShortages(
        PlaceKey place,
        CellKey cell,
        ActorKey owner,
        OrbitalEntity station,
        FictionalMinutes now,
        List<StrategicRecord> factsOut)
    {
        var facilityShortages = new SortedDictionary<CommodityKey, (int SlotOrdinal, long MissingUnits)>();
        var basicHabShortages = new SortedDictionary<CommodityKey, long>();
        var discretionaryShortages = new SortedDictionary<CommodityKey, long>();

        long MissingUnitsFor(CommodityKey commodityKey)
        {
            long stock = _ledger.GetStock(place, commodityKey);
            long target = _ledger.TryGetMarketConfig(place, commodityKey, out MarketBandConfig cfg) && cfg != null
                ? cfg.Band.TargetStock
                : DefaultTargetStock;
            return Math.Max(1L, target - stock);
        }

        int facilityOrdinal = 0;
        foreach (EquippedItem unit in station.Equipment)
        {
            foreach (Behavior behavior in unit.Behaviors)
            {
                if (behavior is Facility facility)
                {
                    if (facility.Stall == Stall.Inputs)
                    {
                        IReadOnlyList<RecipeData> runList = Tooling.RunList(station, unit.EquippableItem);
                        for (int r = 0; r < runList.Count; r++)
                        {
                            RecipeData recipe = runList[r];
                            Dictionary<CultRecordKey, int> cycleNeeds = ComputeRecipeCycleNeeds(recipe);
                            IReadOnlyList<CultRecordKey> draws = Production.Draws(_cache, recipe);
                            for (int d = 0; d < draws.Count; d++)
                            {
                                CultRecordKey drawKey = draws[d];
                                if (!_commodityByRecord.TryGetValue(drawKey, out CommodityEntry entry)) continue;

                                long stock = _ledger.GetStock(place, entry.Key);
                                long target = _ledger.TryGetMarketConfig(place, entry.Key, out MarketBandConfig cfg) && cfg != null
                                    ? cfg.Band.TargetStock
                                    : DefaultTargetStock;
                                long cycleNeed = cycleNeeds.TryGetValue(drawKey, out int cn) ? cn : 1;
                                long threshold = Math.Max(cycleNeed, target);
                                if (stock < threshold)
                                {
                                    long missing = threshold - stock;
                                    if (!facilityShortages.TryGetValue(entry.Key, out var existing) ||
                                        missing > existing.MissingUnits ||
                                        (missing == existing.MissingUnits && facilityOrdinal < existing.SlotOrdinal))
                                    {
                                        basicHabShortages.Remove(entry.Key);
                                        discretionaryShortages.Remove(entry.Key);
                                        facilityShortages[entry.Key] = (facilityOrdinal, missing);
                                    }
                                }
                            }
                        }
                    }
                    else if (facility.Stall == Stall.Room)
                    {
                        IReadOnlyList<RecipeData> runList = Tooling.RunList(station, unit.EquippableItem);
                        long totalCap = 0L;
                        for (int r = 0; r < runList.Count; r++)
                        {
                            RecipeData recipe = runList[r];
                            if (!StationWants.CanStart(station, recipe))
                            {
                                int? alloc = StationWants.Allocation(station, recipe.Output.Key);
                                if (alloc.HasValue && alloc.Value > totalCap)
                                {
                                    totalCap = alloc.Value;
                                }
                            }
                        }

                        if (totalCap == 0L)
                        {
                            for (int r = 0; r < runList.Count; r++)
                            {
                                int? alloc = StationWants.Allocation(station, runList[r].Output.Key);
                                if (alloc.HasValue && alloc.Value > totalCap)
                                {
                                    totalCap = alloc.Value;
                                }
                            }
                        }

                        totalCap = Math.Max(0L, totalCap);
                        factsOut.Add(CreateOriginRecord(
                            place,
                            now,
                            owner,
                            cell,
                            new CapacityChangedRecord(new FacilitySlot(place, facilityOrdinal), totalCap, totalCap)));
                    }

                    facilityOrdinal++;
                }
                else if (behavior is Habitation habitation)
                {
                    for (int i = 0; i < habitation.BasicShortfall.Count; i++)
                    {
                        CultRecordKey shortKey = habitation.BasicShortfall[i];
                        if (!_commodityByRecord.TryGetValue(shortKey, out CommodityEntry entry)) continue;
                        if (facilityShortages.ContainsKey(entry.Key) || basicHabShortages.ContainsKey(entry.Key)) continue;

                        discretionaryShortages.Remove(entry.Key);
                        basicHabShortages[entry.Key] = MissingUnitsFor(entry.Key);
                    }

                    for (int i = 0; i < habitation.DiscretionaryShortfall.Count; i++)
                    {
                        CultRecordKey shortKey = habitation.DiscretionaryShortfall[i];
                        if (!_commodityByRecord.TryGetValue(shortKey, out CommodityEntry entry)) continue;
                        if (facilityShortages.ContainsKey(entry.Key) ||
                            basicHabShortages.ContainsKey(entry.Key) ||
                            discretionaryShortages.ContainsKey(entry.Key)) continue;

                        discretionaryShortages[entry.Key] = MissingUnitsFor(entry.Key);
                    }

                    // Upkeep.AdvanceDetailed only flags shortfalls on ticks where accrued demand crosses a whole unit.
                    // At sub-unit per-tick rates (e.g. Crew Quarters Oxygen at 0.5/min), a dry station would otherwise
                    // oscillate between starved and healthy every other minute in both welfare and ShortageRecords.
                    if (habitation.Data is HabitationData habData && habData.Table != null)
                    {
                        for (int i = 0; i < habData.Table.Count; i++)
                        {
                            HabitationRow row = habData.Table[i];
                            if (!IsActiveHabitationRowShort(station, unit, habitation, row)) continue;
                            if (!_commodityByRecord.TryGetValue(row.Commodity.Key, out CommodityEntry entry)) continue;
                            if (facilityShortages.ContainsKey(entry.Key) || basicHabShortages.ContainsKey(entry.Key)) continue;

                            if (row.Basic)
                            {
                                discretionaryShortages.Remove(entry.Key);
                                basicHabShortages[entry.Key] = MissingUnitsFor(entry.Key);
                            }
                            else if (!discretionaryShortages.ContainsKey(entry.Key))
                            {
                                discretionaryShortages[entry.Key] = MissingUnitsFor(entry.Key);
                            }
                        }
                    }
                }
            }
        }

        foreach (KeyValuePair<CommodityKey, (int SlotOrdinal, long MissingUnits)> kvp in facilityShortages)
        {
            factsOut.Add(CreateOriginRecord(
                place,
                now,
                owner,
                cell,
                new ShortageRecord(kvp.Key, kvp.Value.SlotOrdinal, kvp.Value.MissingUnits, "facility-inputs")));
        }

        foreach (KeyValuePair<CommodityKey, long> kvp in basicHabShortages)
        {
            factsOut.Add(CreateOriginRecord(
                place,
                now,
                owner,
                cell,
                new ShortageRecord(kvp.Key, null, kvp.Value, "habitation-shortfall")));
        }

        foreach (KeyValuePair<CommodityKey, long> kvp in discretionaryShortages)
        {
            factsOut.Add(CreateOriginRecord(
                place,
                now,
                owner,
                cell,
                new ShortageRecord(kvp.Key, null, kvp.Value, "consumer-shortfall")));
        }
    }

    private Dictionary<CultRecordKey, int> ComputeRecipeCycleNeeds(RecipeData recipe)
    {
        var needs = new Dictionary<CultRecordKey, int>();

        foreach (CommodityCount input in recipe.Inputs)
        {
            needs.TryGetValue(input.Commodity.Key, out int cur);
            needs[input.Commodity.Key] = cur + input.Count;
        }

        foreach (CommodityCount upkeep in recipe.Upkeep)
        {
            needs.TryGetValue(upkeep.Commodity.Key, out int cur);
            needs[upkeep.Commodity.Key] = cur + upkeep.Count;
        }

        foreach (ItemRole role in Recipes.RoleInputsOf(_cache, recipe))
        {
            foreach (CultRecordKey filler in Recipes.Fillers(_cache, role.Name))
            {
                needs.TryGetValue(filler, out int cur);
                needs[filler] = Math.Max(cur, role.Count);
            }
        }

        return needs;
    }

    private StrategicRecord CreateOriginRecord(
        PlaceKey issuerPlace,
        FictionalMinutes now,
        ActorKey issuerActor,
        CellKey originCell,
        StrategicRecordPayload payload)
    {
        _tickRecordOrdinals.TryGetValue(issuerPlace, out uint ordinal);
        _tickRecordOrdinals[issuerPlace] = ordinal + 1u;

        return StrategicRecord.CreateOrigin(
            new RecordId(issuerPlace, now, ordinal),
            issuerActor,
            originCell,
            1.0,
            KnowledgeSource.Witnessed(),
            payload);
    }

    internal void VerifyBayLedgerParity() => VerifyBayLedgerParity(null);

    private void VerifyBayLedgerParity(SortedDictionary<PlaceCommodityKey, long> currentStock)
    {
        if (currentStock == null)
        {
            currentStock = SnapshotAllStationStock();
        }

        foreach (KeyValuePair<PlaceCommodityKey, long> kvp in currentStock)
        {
            long ledgerHeld = _ledger.GetStock(kvp.Key.Place, kvp.Key.Commodity);
            if (kvp.Value != ledgerHeld)
            {
                throw new InvalidOperationException(
                    $"Bay/Ledger parity violation at ({kvp.Key.Place}, {kvp.Key.Commodity}) on tick {_tickCount}: EntityHold.Held={kvp.Value}, Ledger.GetStock={ledgerHeld}.");
            }
        }

        foreach (KeyValuePair<PlaceKey, SortedSet<CommodityKey>> kvp in _configuredMarketsByPlace)
        {
            PlaceKey place = kvp.Key;
            foreach (CommodityKey commodity in kvp.Value)
            {
                var pc = new PlaceCommodityKey(place, commodity);
                currentStock.TryGetValue(pc, out long bayHeld);
                long ledgerHeld = _ledger.GetStock(place, commodity);
                if (bayHeld != ledgerHeld)
                {
                    throw new InvalidOperationException(
                        $"Bay/Ledger parity violation at ({place}, {commodity}) on tick {_tickCount}: EntityHold.Held={bayHeld}, Ledger.GetStock={ledgerHeld}.");
                }
            }
        }

        foreach (PlaceKey place in _stationEntities.Keys)
        {
            for (int c = 0; c < _commodities.Count; c++)
            {
                CommodityKey commodity = _commodities[c].Key;
                long ledgerHeld = _ledger.GetStock(place, commodity);
                if (ledgerHeld == 0L) continue;
                currentStock.TryGetValue(new PlaceCommodityKey(place, commodity), out long bayHeld);
                if (bayHeld != ledgerHeld)
                {
                    throw new InvalidOperationException(
                        $"Bay/Ledger parity violation at ({place}, {commodity}) on tick {_tickCount}: EntityHold.Held={bayHeld}, Ledger.GetStock={ledgerHeld}.");
                }
            }
        }
    }

    private int CountControlledContestedZones(int sideId, bool excludeStalledImmune = false)
    {
        int controlled = 0;
        var counts = new int[_sideCount];

        for (int z = 0; z < _contestedCells.Count; z++)
        {
            Array.Clear(counts, 0, counts.Length);
            List<PlaceKey> places = _placesByCell[_contestedCells[z]];
            for (int p = 0; p < places.Count; p++)
            {
                PlaceKey place = places[p];
                if (!IsStationLive(place)) continue;
                ActorKey owner = _stationOwners[place];
                if (excludeStalledImmune &&
                    _stalledGiftImmune.TryGetValue(place, out StalledGiftImmunity immunity) &&
                    immunity.Owner == owner &&
                    (immunity.StalledDuringGrace || IsStationStalled(place)))
                {
                    continue;
                }
                if (_actorToSide.TryGetValue(owner, out int ownerSide))
                {
                    counts[ownerSide]++;
                }
            }

            int mine = counts[sideId];
            if (mine <= 0) continue;

            bool strictPlurality = true;
            for (int other = 0; other < _sideCount; other++)
            {
                if (other != sideId && counts[other] >= mine)
                {
                    strictPlurality = false;
                    break;
                }
            }

            if (strictPlurality)
            {
                controlled++;
            }
        }

        return controlled;
    }

    private int CountRivalCapitals(int candidateSide)
    {
        int count = 0;
        for (int s = 0; s < _sideCount; s++)
        {
            if (s != candidateSide && _sideCapitals[s].HasValue)
            {
                count++;
            }
        }
        return count;
    }

    private static int CountStationFacilities(OrbitalEntity station)
    {
        int count = 0;
        foreach (EquippedItem unit in station.Equipment)
        {
            if (StationKinds.IsRecipeFacility(station.ItemManager.GetData(unit.EquippableItem)))
            {
                count++;
            }
        }
        return count;
    }

    private static int CountStationWelfareUnits(OrbitalEntity station)
    {
        int count = 0;
        foreach (EquippedItem unit in station.Equipment)
        {
            foreach (Behavior behavior in unit.Behaviors)
            {
                if (behavior is Facility || behavior is Habitation)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static int CompareCapitalRank((int FacilityCount, int NegZone, int NegEntity) a, (int FacilityCount, int NegZone, int NegEntity) b)
    {
        int cmp = a.FacilityCount.CompareTo(b.FacilityCount);
        if (cmp != 0) return cmp;
        cmp = a.NegZone.CompareTo(b.NegZone);
        if (cmp != 0) return cmp;
        return a.NegEntity.CompareTo(b.NegEntity);
    }

    private static int CountStationStock(Entity station, CultRecordKey commodityKey)
    {
        int total = 0;
        for (int i = 0; i < station.CargoBays.Count; i++)
        {
            total += station.CargoBays[i].Count(commodityKey);
        }
        return total;
    }

    private static bool IsActiveHabitationRowShort(
        OrbitalEntity station,
        EquippedItem unit,
        Habitation habitation,
        HabitationRow row)
    {
        if (!row.Commodity.IsSet() || !(row.PerOccupantHour > 0f)) return false;
        if (!unit.Enabled.Value || unit.EquippableItem == null || unit.EquippableItem.IsDestroyed) return false;
        if (!(habitation.Data is HabitationData data)) return false;
        double size = unit.EquippableItem.Habitants?.Size ?? data.Capacity;
        return size > 0 && CountStationStock(station, row.Commodity.Key) <= 0;
    }

    private static bool HasBasicHabitationShortfall(
        OrbitalEntity station,
        EquippedItem unit,
        Habitation habitation)
    {
        if (habitation.BasicShortfall.Count > 0) return true;
        if (!(habitation.Data is HabitationData data) || data.Table == null) return false;
        for (int i = 0; i < data.Table.Count; i++)
        {
            HabitationRow row = data.Table[i];
            if (row.Basic && IsActiveHabitationRowShort(station, unit, habitation, row))
            {
                return true;
            }
        }
        return false;
    }

    private static int CountProductsStock(Entity station, CultRecordKey commodityKey)
    {
        int total = 0;
        foreach (EquippedCargoBay bay in StationWants.RoleBays(station, BayRole.Products))
        {
            total += bay.Count(commodityKey);
        }
        return total;
    }

    private static bool TryTakeFromProductsBays(Entity origin, CultRecordKey commodityKey, int quantity)
    {
        if (quantity <= 0) return true;

        var taken = new List<(EquippedCargoBay Bay, ItemInstance Part, int2 Origin)>();
        int left = quantity;

        foreach (EquippedCargoBay bay in StationWants.RoleBays(origin, BayRole.Products))
        {
            if (left == 0) break;

            var stacks = new List<ItemInstance>();
            foreach (var cell in bay.Data.InteriorShape.Coordinates)
            {
                ItemInstance held = bay.Occupancy[cell.x, cell.y];
                if (held is ICommodityStack && held.Data.Key.Equals(commodityKey) && !stacks.Contains(held))
                {
                    stacks.Add(held);
                }
            }

            for (int i = 0; i < stacks.Count && left > 0; i++)
            {
                ItemInstance stack = stacks[i];
                int2 orig = bay.Cargo[stack];
                int takeQty = Math.Min(left, ((ICommodityStack)stack).Quantity);
                ItemInstance part = bay.Remove(stack, takeQty);
                taken.Add((bay, part, orig));
                left -= ((ICommodityStack)part).Quantity;
            }
        }

        if (left == 0)
        {
            return true;
        }

        for (int i = taken.Count - 1; i >= 0; i--)
        {
            taken[i].Bay.TryStore(taken[i].Part, taken[i].Origin);
        }

        return false;
    }

    internal static int TryDeliverToLanding(
        Entity dest,
        SimpleCommodityData data,
        CultRecordKey recordKey,
        int requestedQty,
        bool allowUnorderedProductsFallback,
        bool commit)
    {
        return TryDeliverToLanding(dest, new CommodityEntry(recordKey, default, data, 1L), requestedQty, allowUnorderedProductsFallback, commit);
    }

    private static int TryDeliverToLanding(
        Entity dest,
        CommodityEntry entry,
        int requestedQty,
        bool allowUnorderedProductsFallback,
        bool commit)
    {
        if (requestedQty <= 0) return 0;

        var landings = StationWants.Landing(dest, entry.RecordKey)
            .Where(l => l.Bays.Count > 0 && l.Room > 0)
            .OrderBy(l => l.Bays[0].Data.Role == BayRole.Products ? 0 : 1)
            .ThenBy(l => (int)l.Bays[0].Data.Role)
            .ToList();

        if (landings.Count == 0 && allowUnorderedProductsFallback)
        {
            EquippedCargoBay[] prodBays = StationWants.RoleBays(dest, BayRole.Products).ToArray();
            if (prodBays.Length > 0)
            {
                landings.Add((prodBays, int.MaxValue));
            }
        }

        if (landings.Count == 0) return 0;

        var allBays = new List<EquippedCargoBay>();
        for (int i = 0; i < landings.Count; i++)
        {
            for (int b = 0; b < landings[i].Bays.Count; b++)
            {
                if (!allBays.Contains(landings[i].Bays[b]))
                {
                    allBays.Add(landings[i].Bays[b]);
                }
            }
        }

        Dictionary<EquippedCargoBay, Dictionary<ItemInstance, int>> snapshot = commit
            ? null
            : SnapshotBayCommodity(allBays, entry.RecordKey);

        int maxStack = Math.Max(1, entry.Data.MaxStack);
        int remaining = requestedQty;
        int totalStored = 0;

        for (int l = 0; l < landings.Count && remaining > 0; l++)
        {
            IReadOnlyList<EquippedCargoBay> bays = landings[l].Bays;
            int landingCap = Math.Min(remaining, landings[l].Room);
            int landingLeft = landingCap;

            while (landingLeft > 0)
            {
                int attempt = Math.Min(landingLeft, maxStack);
                var preAttemptSnap = SnapshotBayCommodity(bays, entry.RecordKey);
                if (TryStoreChunkAcrossBays(bays, entry.RecordKey, attempt))
                {
                    totalStored += attempt;
                    landingLeft -= attempt;
                    remaining -= attempt;
                    continue;
                }

                // TryStoreStack can partially fill existing stacks before returning false: restore pre-attempt state first.
                RestoreBayCommodity(preAttemptSnap, entry.RecordKey);

                int maxProbe = attempt - 1;
                if (maxProbe > 0)
                {
                    int lo = 1;
                    int hi = maxProbe;
                    int bestRem = 0;

                    while (lo <= hi)
                    {
                        int mid = lo + (hi - lo) / 2;
                        if (TryStoreChunkAcrossBays(bays, entry.RecordKey, mid))
                        {
                            bestRem = mid;
                            lo = mid + 1;
                        }
                        else
                        {
                            hi = mid - 1;
                        }

                        RestoreBayCommodity(preAttemptSnap, entry.RecordKey);
                    }

                    if (bestRem > 0)
                    {
                        TryStoreChunkAcrossBays(bays, entry.RecordKey, bestRem);
                        totalStored += bestRem;
                        landingLeft -= bestRem;
                        remaining -= bestRem;
                        continue;
                    }
                }

                break;
            }
        }

        if (!commit)
        {
            RestoreBayCommodity(snapshot!, entry.RecordKey);
        }

        return totalStored;
    }

    private static bool TryStoreChunkAcrossBays(IReadOnlyList<EquippedCargoBay> bays, CultRecordKey recordKey, int qty)
    {
        for (int b = 0; b < bays.Count; b++)
        {
            EquippedCargoBay bay = bays[b];
            var baySnap = SnapshotBayCommodity(new[] { bay }, recordKey);
            var part = new SimpleCommodity
            {
                Data = new CultRecordRef<ItemData>(recordKey),
                Quantity = qty
            };
            if (bay.TryStore(part))
            {
                return true;
            }

            RestoreBayCommodity(baySnap, recordKey);
        }

        return false;
    }

    private static Dictionary<EquippedCargoBay, Dictionary<ItemInstance, int>> SnapshotBayCommodity(
        IReadOnlyList<EquippedCargoBay> bays,
        CultRecordKey recordKey)
    {
        var result = new Dictionary<EquippedCargoBay, Dictionary<ItemInstance, int>>(bays.Count);
        for (int b = 0; b < bays.Count; b++)
        {
            EquippedCargoBay bay = bays[b];
            var map = new Dictionary<ItemInstance, int>();
            foreach (KeyValuePair<ItemInstance, int2> kvp in bay.Cargo)
            {
                if (kvp.Key is ICommodityStack stack && kvp.Key.Data.Key.Equals(recordKey))
                {
                    map[kvp.Key] = stack.Quantity;
                }
            }
            result[bay] = map;
        }
        return result;
    }

    private static void RestoreBayCommodity(
        Dictionary<EquippedCargoBay, Dictionary<ItemInstance, int>> snapshot,
        CultRecordKey recordKey)
    {
        foreach (KeyValuePair<EquippedCargoBay, Dictionary<ItemInstance, int>> kvp in snapshot)
        {
            EquippedCargoBay bay = kvp.Key;
            Dictionary<ItemInstance, int> saved = kvp.Value;
            var currentItems = bay.Cargo.Keys.Where(item => item.Data.Key.Equals(recordKey)).ToList();

            for (int i = 0; i < currentItems.Count; i++)
            {
                ItemInstance item = currentItems[i];
                if (saved.TryGetValue(item, out int savedQty))
                {
                    if (item is ICommodityStack stack && stack.Quantity > savedQty)
                    {
                        bay.Remove(item, stack.Quantity - savedQty);
                    }
                }
                else
                {
                    bay.Remove(item);
                }
            }
        }
    }

    private static Scenario ResolveScenario(string scenarioId)
    {
        if (string.IsNullOrWhiteSpace(scenarioId) ||
            string.Equals(scenarioId, "demo-terminus", StringComparison.OrdinalIgnoreCase))
        {
            return new DemoTerminus();
        }
        if (string.Equals(scenarioId, "main-galaxy", StringComparison.OrdinalIgnoreCase))
        {
            return new MainGalaxy();
        }
        if (string.Equals(scenarioId, "profits-rising", StringComparison.OrdinalIgnoreCase))
        {
            return new ProfitsRising();
        }

        throw new ArgumentException($"Unsupported strategic scenario '{scenarioId}'.", nameof(scenarioId));
    }

    private static Dictionary<CultRecordKey, long> BuildOutsideMarketPrices(CultCache cache)
    {
        var prices = new Dictionary<CultRecordKey, long>();
        foreach (OutsideMarketData market in cache.GetAll<OutsideMarketData>()
            .OrderBy(m => cache.RefOf(m).Key.Value, StringComparer.Ordinal))
        {
            if (market.Rows == null) continue;
            for (int i = 0; i < market.Rows.Count; i++)
            {
                OutsideMarketRow row = market.Rows[i];
                if (row != null && row.Commodity.IsSet() && row.Price > 0 && !prices.ContainsKey(row.Commodity.Key))
                {
                    prices[row.Commodity.Key] = row.Price;
                }
            }
        }
        return prices;
    }
}
