using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Einherjar.Policy;
using GameCult.Njordr;
using GameCult.Valhalla;
using GameCult.Valhalla.Host.Einherjar;
using static CultMath.math;
using float2 = CultMath.float2;
using int2 = CultMath.int2;
using Vector3 = System.Numerics.Vector3;

public sealed class AprSurvivalOptions
{
    public int Seed { get; set; } = 1;
    public string ScenarioId { get; set; } = "demo-terminus";
    public AprWaveSchedule WaveSchedule { get; set; }
    public float SpawnMinDistance { get; set; } = 120f;
    public float SpawnMaxDistance { get; set; } = 180f;
    public float MinObstacleClearance { get; set; } = 40f;
    public IReadOnlyDictionary<CultRecordKey, BuildBill> FallbackBuildBills { get; set; }
    public Func<IEinherjarBrain> AttackerBrainFactory { get; set; }
    public float? HomeStationHullDurabilityOverride { get; set; }
    public float? HomeStationArmorPerCellOverride { get; set; }
    public AetheriaGateConfig GateConfig { get; set; }
}

public readonly struct AprCommandRecord
{
    public double TimeSec { get; }
    public string Kind { get; }
    public string Detail { get; }
    public bool Succeeded { get; }
    public StationCommandRefusal Refusal { get; }

    public AprCommandRecord(
        double timeSec,
        string kind,
        string detail,
        bool succeeded,
        StationCommandRefusal refusal = StationCommandRefusal.None)
    {
        TimeSec = timeSec;
        Kind = kind ?? string.Empty;
        Detail = detail ?? string.Empty;
        Succeeded = succeeded;
        Refusal = refusal;
    }
}

public sealed class AprSurvivalHost : IDisposable
{
    private const string RaidAttackerDslSource = @"
policy ""raid_attacker_v3b"":
    rule siege_station(when=nearest_structure.exists):
        attack_structure(nearest_structure, 65.0, fire_at_will, 0.7, 10)
    rule fight_defender(when=best_hostile.exists):
        engage_target(best_hostile, 80.0, fire_at_will, 0.9, 1.0, 20)
    rule hold_pos:
        hold(fire_policy=hold_fire, reason_code=30)
";

    private static long s_scratchCounter;

    private readonly string _root;
    private readonly AprSurvivalOptions _options;
    private readonly AprWaveSchedule _schedule;
    private readonly string _hostScratchDir;
    private readonly double _homeStationMaxHull;
    private readonly double _homeStationMaxArmor;

    private readonly QueuedPlayerBrain _playerBrain;
    private readonly SortedDictionary<OfficeKey, IStrategicBrain> _brainsByOffice;
    private readonly RaidAttackerSideDriver _attackerDriver;
    private readonly WaveDirector _waveDirector;
    private readonly List<Ship> _playerShips = new List<Ship>();
    private readonly List<AprCommandRecord> _commandLog = new List<AprCommandRecord>();

    private bool _disposed;

    public AetheriaNjordrWorld World { get; }
    public LocalAuthorityGate Gate { get; }
    public NjordrTickDriver Driver { get; }
    public Zone ActiveZone { get; }
    public PlaceKey HomePlace { get; }
    public OrbitalEntity HomeStation { get; }
    public Faction PlayerFaction { get; }

    public AprMatchStatus Status { get; private set; }
    public AprEndReason EndReason { get; private set; }
    public IReadOnlyList<AprCommandRecord> CommandLog => _commandLog;

    public AprWaveSnapshot WaveSnapshot
    {
        get
        {
            int currentWave = _waveDirector.NextWaveIndex;
            double? nextWaveAt = Status == AprMatchStatus.InProgress && currentWave < _schedule.Waves.Count
                ? _schedule.Waves[currentWave].SpawnTimeSec
                : (double?)null;

            return new AprWaveSnapshot(
                Status,
                EndReason,
                currentWave,
                _schedule.Waves.Count,
                nextWaveAt,
                _waveDirector.CountLivingAttackers(),
                ComputeHomeStationHpRatio());
        }
    }

    public AprSurvivalHost(string root, AprSurvivalOptions options = null)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("Root cannot be null or whitespace.", nameof(root));
        }

        _root = root;
        _options = options ?? new AprSurvivalOptions();
        ValidateOptions(_options);
        _schedule = _options.WaveSchedule ?? AprWaveSchedule.Default;

        long seq = Interlocked.Increment(ref s_scratchCounter);
        _hostScratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"aetheria-apr-host-{Environment.ProcessId}-{seq}")).FullName;

        try
        {
            string composedCatalogPath = AetherDb.ComposeBooted(_root, _hostScratchDir);
            string runCcPath = Path.Combine(_hostScratchDir, "run.cc");
            AuthoredSettings authored = AuthoredSettings.Load(_root);
            string startingHull = AetheriaNjordrWorld.ReadStartingHullName(_root);

            var fixture = new MatchFixture(
                0,
                _options.ScenarioId,
                _options.Seed,
                "apr-survival",
                new[] { new SideSpec("player", 1) },
                new[] { "player" });
            ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);

            World = new AetheriaNjordrWorld(
                _root,
                composedCatalogPath,
                runCcPath,
                fixture,
                rootSeed,
                authored,
                startingHull,
                NjordrMatchRules.DefaultStrategic,
                _options.GateConfig ?? AetheriaGateConfig.Closed,
                activeZoneIndex: null,
                trackEntranceAsActiveZone: true,
                fallbackBuildBills: _options.FallbackBuildBills);

            if (!World.ActiveZoneIndex.HasValue)
            {
                throw new InvalidOperationException("ActiveZoneIndex was not resolved for entrance zone.");
            }

            int activeIdx = World.ActiveZoneIndex.Value;
            ActiveZone = World.Galaxy.Zones[activeIdx].Contents
                ?? throw new InvalidOperationException($"Active zone at index {activeIdx} has null contents.");

            CellKey activeCell = World.AllCells[activeIdx];
            ActorKey playerActor = World.GetSideActor(0);
            CultRecordKey processingKindKey = StationKindData.KeyOf("processing");

            var homeCandidates = new List<PlaceKey>();
            IReadOnlyList<PlaceKey> activePlaces = World.GetPlacesInCell(activeCell);
            for (int i = 0; i < activePlaces.Count; i++)
            {
                PlaceKey candidate = activePlaces[i];
                if (World.GetStationOwner(candidate) == playerActor &&
                    World.GetStationEntity(candidate).Kind.Key.Equals(processingKindKey))
                {
                    homeCandidates.Add(candidate);
                }
            }

            if (homeCandidates.Count != 1)
            {
                throw new InvalidOperationException(
                    $"Expected unique processing HomePlace in active cell '{activeCell}' for '{playerActor}', found {homeCandidates.Count}.");
            }

            HomePlace = homeCandidates[0];
            HomeStation = World.GetStationEntity(HomePlace);
            PlayerFaction = HomeStation.Faction
                ?? throw new InvalidOperationException("HomeStation has null Faction.");

            if (_options.HomeStationHullDurabilityOverride.HasValue && HomeStation.Hull != null)
            {
                HomeStation.Hull.Durability = _options.HomeStationHullDurabilityOverride.Value;
            }

            if (_options.HomeStationArmorPerCellOverride.HasValue && HomeStation.Parts != null)
            {
                ApplyStationArmorOverride(HomeStation, _options.HomeStationArmorPerCellOverride.Value);
            }

            _homeStationMaxHull = HomeStation.Hull != null ? Math.Max(0.0, HomeStation.Hull.Durability) : 0.0;
            _homeStationMaxArmor = AetheriaTacticalHost.ComputeEntityMaxArmor(HomeStation);

            Gate = World.CreateInitialGate();
            Driver = new NjordrTickDriver(World, Gate, rootSeed, TickMinutes.OneMinute, NjordrMatchRules.DefaultStrategic);

            _playerBrain = new QueuedPlayerBrain();
            _brainsByOffice = new SortedDictionary<OfficeKey, IStrategicBrain>();
            OfficeKey activeOffice = AetheriaNjordrWorld.OfficeKeyFor(playerActor, activeCell);
            for (int c = 0; c < World.ContestedCells.Count; c++)
            {
                OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(playerActor, World.ContestedCells[c]);
                _brainsByOffice[office] = office == activeOffice
                    ? (IStrategicBrain)_playerBrain
                    : PassiveBaselineBrain.Instance;
            }

            Func<IEinherjarBrain> brainFactory = _options.AttackerBrainFactory ?? CreateDefaultAttackerBrain;
            _attackerDriver = new RaidAttackerSideDriver(this, brainFactory);
            _waveDirector = new WaveDirector(this, _schedule, _options.Seed);

            Status = AprMatchStatus.InProgress;
            EndReason = AprEndReason.None;
        }
        catch
        {
            World?.Dispose();
            CleanupScratchDir();
            throw;
        }
    }

    public void QueuePlayerOrder(StrategicOrderPayload payload)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprSurvivalHost));
        if (payload == null) throw new ArgumentNullException(nameof(payload));

        _playerBrain.Enqueue(payload);
        _commandLog.Add(new AprCommandRecord(
            ActiveZone.ExactTime,
            "QueueOrder",
            payload.Kind.ToString(),
            succeeded: true));
    }

    public StationCommandResult RetoolHomeFacility(int facilityOrdinal, CultRecordKey recipeKey)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprSurvivalHost));
        if (!World.IsStationLive(HomePlace))
        {
            var deadRes = StationCommandResult.Refuse(StationCommandRefusal.UnknownFacility, "Home station is missing or destroyed.");
            _commandLog.Add(new AprCommandRecord(ActiveZone.ExactTime, "RetoolFacility", recipeKey.Value, false, deadRes.Refusal));
            return deadRes;
        }

        StationCommandResult res = StationCommands.RetoolFacility(
            World.Cache,
            World.GetStationEntity(HomePlace),
            facilityOrdinal,
            recipeKey);
        World.SyncActiveZoneStock();
        _commandLog.Add(new AprCommandRecord(ActiveZone.ExactTime, "RetoolFacility", $"{facilityOrdinal}:{recipeKey.Value}", res.Succeeded, res.Refusal));
        return res;
    }

    public StationCommandResult InstallHomeGear(
        CultRecordKey gearDesign,
        int partIndex,
        int2 hullCoord,
        BuildBill bill = null,
        Func<CraftedItemData, FactionProductData> choose = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprSurvivalHost));
        if (!World.IsStationLive(HomePlace))
        {
            var deadRes = StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget, "Home station is missing or destroyed.");
            _commandLog.Add(new AprCommandRecord(ActiveZone.ExactTime, "InstallGear", gearDesign.Value, false, deadRes.Refusal));
            return deadRes;
        }

        OrbitalEntity station = World.GetStationEntity(HomePlace);
        BuildBill effectiveBill = bill ?? StationCommands.ResolveBuildBill(World.Cache, gearDesign, _options.FallbackBuildBills);
        var hold = new EntityHold(station);

        StationCommandResult res = StationCommands.InstallStationGear(
            World.Cache,
            World.Items,
            station,
            gearDesign,
            partIndex,
            hullCoord,
            hold,
            effectiveBill,
            choose);
        World.SyncActiveZoneStock();
        _commandLog.Add(new AprCommandRecord(ActiveZone.ExactTime, "InstallGear", gearDesign.Value, res.Succeeded, res.Refusal));
        return res;
    }

    public StationCommandResult RemoveHomeGear(EquippedItem target, out EquippableItem removed)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprSurvivalHost));
        if (!World.IsStationLive(HomePlace))
        {
            removed = null;
            var deadRes = StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget, "Home station is missing or destroyed.");
            _commandLog.Add(new AprCommandRecord(ActiveZone.ExactTime, "RemoveGear", string.Empty, false, deadRes.Refusal));
            return deadRes;
        }

        StationCommandResult res = StationCommands.RemoveStationGear(
            World.Cache,
            World.GetStationEntity(HomePlace),
            target,
            out removed);
        World.SyncActiveZoneStock();
        string detail = target?.EquippableItem != null ? target.EquippableItem.Data.Key.Value : string.Empty;
        _commandLog.Add(new AprCommandRecord(ActiveZone.ExactTime, "RemoveGear", detail, res.Succeeded, res.Refusal));
        return res;
    }

    public Ship BuildHomeShip(
        CultRecordKey hullDesign,
        Loadout loadout,
        float2 spawnOffset,
        float2 facing,
        out StationCommandResult result,
        BuildBill bill = null,
        Func<CraftedItemData, FactionProductData> choose = null,
        bool piloted = true)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprSurvivalHost));
        if (!World.IsStationLive(HomePlace))
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.InvalidShipyard, "Home station is missing or destroyed.");
            _commandLog.Add(new AprCommandRecord(ActiveZone.ExactTime, "BuildShip", hullDesign.Value, false, result.Refusal));
            return null;
        }

        OrbitalEntity station = World.GetStationEntity(HomePlace);
        BuildBill effectiveBill = bill ?? StationCommands.ResolveBuildBill(World.Cache, hullDesign, _options.FallbackBuildBills);
        Func<CraftedItemData, FactionProductData> effectiveChoose = choose ?? ChoosePlayerFactionProduct;
        var hold = new EntityHold(station);

        Ship ship = StationCommands.BuildShip(
            World.Items,
            ActiveZone,
            station,
            hullDesign,
            PlayerFaction,
            loadout,
            hold,
            effectiveBill,
            effectiveChoose,
            spawnOffset,
            facing,
            piloted,
            out result);

        if (ship != null)
        {
            _playerShips.Add(ship);
            ship.SetIff(HomeStation, false);
            HomeStation.SetIff(ship, false);
            _waveDirector.WireDefenderIff(ship);
            World.SyncActiveZoneStock();
        }

        _commandLog.Add(new AprCommandRecord(ActiveZone.ExactTime, "BuildShip", hullDesign.Value, result.Succeeded, result.Refusal));
        return ship;
    }

    public void Step(float deltaTime)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprSurvivalHost));
        if (!float.IsFinite(deltaTime) || deltaTime <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaTime), deltaTime, "deltaTime must be finite and > 0.");
        }

        if (Status != AprMatchStatus.InProgress)
        {
            return;
        }

        double prevBoundary = Math.Floor(ActiveZone.ExactTime / RegionClock.Span);
        ActiveZone.Update(deltaTime);

        if (!World.IsStationLive(HomePlace))
        {
            Status = AprMatchStatus.Defeat;
            EndReason = AprEndReason.HomeStationDestroyed;
            return;
        }

        World.SyncActiveZoneStock();

        double nextBoundary = Math.Floor(ActiveZone.ExactTime / RegionClock.Span);
        while (prevBoundary < nextBoundary && !Driver.IsCompleted)
        {
            prevBoundary += 1.0;
            Driver.Step(_brainsByOffice);
        }

        _waveDirector.Tick(ActiveZone.ExactTime);

        if (_waveDirector.AllWavesSpawned && _waveDirector.CountLivingAttackers() == 0 && World.IsStationLive(HomePlace))
        {
            Status = AprMatchStatus.Victory;
            EndReason = AprEndReason.AllWavesCleared;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _attackerDriver.DisposeAllAdapters();
        World.Dispose();
        CleanupScratchDir();
    }

    private FactionProductData ChoosePlayerFactionProduct(CraftedItemData design)
    {
        if (design == null) return null;
        CultRecordKey designKey = World.Cache.RefOf(design).Key;
        var offered = World.Cache.GetAll<FactionProductData>()
            .Where(p => p.Design.Key.Equals(designKey) && LoadoutGenerator.IsOffered(World.Cache, p))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray();
        if (offered.Length == 0) return null;

        FactionProductData own = offered.FirstOrDefault(p => World.Cache.Get(p.Manufacturer) == PlayerFaction);
        if (own != null) return own;

        if (PlayerFaction.Allegiance != null && PlayerFaction.Allegiance.Count > 0)
        {
            FactionProductData allied = offered
                .Where(p => PlayerFaction.Allegiance.ContainsKey(p.Manufacturer))
                .OrderByDescending(p => PlayerFaction.Allegiance[p.Manufacturer])
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            if (allied != null) return allied;
        }

        return offered[0];
    }

    private double ComputeHomeStationHpRatio()
    {
        if (!World.IsStationLive(HomePlace))
        {
            return 0.0;
        }

        double currentHull = HomeStation.Hull != null ? Math.Max(0.0, HomeStation.Hull.Durability) : 0.0;
        double currentArmor = AetheriaTacticalHost.ComputeEntityCurrentArmor(HomeStation);
        double totalMax = _homeStationMaxHull + _homeStationMaxArmor;
        return totalMax > 0.0
            ? Math.Clamp((currentHull + currentArmor) / totalMax, 0.0, 1.0)
            : 0.0;
    }

    private EinheriZonePressure GetAttackerZonePressure(Ship ship)
    {
        if (ship == null || !World.IsStationLive(HomePlace))
        {
            return EinheriZonePressure.None;
        }

        float2 center = HomeStation.Position.xz;
        var safeCenter = new Vector3(center.x, ship.LayerHeight, center.y);
        float2 delta = center - ship.Position.xz;
        float dist = length(delta);
        float safeRadius = Math.Max(_options.SpawnMaxDistance + 60f, 220f);
        float signedDist = safeRadius - dist;

        float urgency;
        if (signedDist <= 0f)
        {
            urgency = 1f + Math.Min(1f, (-signedDist) / 100f);
        }
        else if (signedDist < 60f)
        {
            urgency = (60f - signedDist) / 60f * 0.5f;
        }
        else
        {
            urgency = 0f;
        }

        Vector3 escapeDir = dist > 1e-5f
            ? new Vector3(delta.x / dist, 0f, delta.y / dist)
            : new Vector3(0f, 0f, 1f);

        return new EinheriZonePressure(
            hasActiveZone: true,
            safeCenter: safeCenter,
            safeRadius: safeRadius,
            signedDistanceToEdge: signedDist,
            urgency: urgency,
            escapeDirection: escapeDir);
    }

    private static IEinherjarBrain CreateDefaultAttackerBrain()
    {
        PolicySubmissionResult compiled = ValhallaPolicyDslCompiler.CompilePolicyDsl(
            RaidAttackerDslSource,
            AetheriaSmartObjects.Ontology);
        return new EinherjarPolicyBrain(compiled.Policy);
    }

    private static void ValidateOptions(AprSurvivalOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ScenarioId))
        {
            throw new ArgumentException("ScenarioId cannot be null or whitespace.", nameof(options));
        }

        if (!float.IsFinite(options.SpawnMinDistance) || options.SpawnMinDistance <= 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "SpawnMinDistance must be finite and > 0.");
        }

        if (!float.IsFinite(options.SpawnMaxDistance) || options.SpawnMaxDistance < options.SpawnMinDistance)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "SpawnMaxDistance must be finite and >= SpawnMinDistance.");
        }

        if (!float.IsFinite(options.MinObstacleClearance) || options.MinObstacleClearance < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MinObstacleClearance must be finite and >= 0.");
        }

        if (options.HomeStationHullDurabilityOverride.HasValue &&
            (!float.IsFinite(options.HomeStationHullDurabilityOverride.Value) || options.HomeStationHullDurabilityOverride.Value <= 0f))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HomeStationHullDurabilityOverride must be finite and > 0.");
        }

        if (options.HomeStationArmorPerCellOverride.HasValue &&
            (!float.IsFinite(options.HomeStationArmorPerCellOverride.Value) || options.HomeStationArmorPerCellOverride.Value < 0f))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HomeStationArmorPerCellOverride must be finite and >= 0.");
        }
    }

    private static void ApplyStationArmorOverride(OrbitalEntity station, float armorPerCell)
    {
        for (int p = 0; p < station.Parts.Length; p++)
        {
            HullPartState part = station.Parts[p];
            if (part.OuterArmor != null)
            {
                int w = part.OuterArmor.GetLength(0);
                int h = part.OuterArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        if (part.OuterArmor[x, y] > 0f)
                        {
                            part.OuterArmor[x, y] = armorPerCell;
                        }
                    }
                }
            }

            if (part.IsTwoSided && part.InnerArmor != null)
            {
                int w = part.InnerArmor.GetLength(0);
                int h = part.InnerArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                {
                    for (int y = 0; y < h; y++)
                    {
                        if (part.InnerArmor[x, y] > 0f)
                        {
                            part.InnerArmor[x, y] = armorPerCell;
                        }
                    }
                }
            }
        }
    }

    private void CleanupScratchDir()
    {
        if (string.IsNullOrEmpty(_hostScratchDir) || !Directory.Exists(_hostScratchDir))
        {
            return;
        }

        try
        {
            Directory.Delete(_hostScratchDir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class QueuedPlayerBrain : IStrategicBrain
    {
        private readonly Queue<StrategicOrderPayload> _pending = new Queue<StrategicOrderPayload>();

        public string BrainKind => "apr.queued-player";

        public void Enqueue(StrategicOrderPayload payload)
        {
            _pending.Enqueue(payload);
        }

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
        {
            if (_pending.Count == 0)
            {
                return Array.Empty<StrategicOrderDraft>();
            }

            var drafts = new List<StrategicOrderDraft>(_pending.Count);
            uint index = 0u;
            while (_pending.Count > 0)
            {
                StrategicOrderPayload payload = _pending.Dequeue();
                var oid = new OrderId(facts.Office, $"apr-t{facts.Tick}", index);
                var ck = new CommitmentKey(facts.Actor, $"apr-c-t{facts.Tick}", index);
                drafts.Add(new StrategicOrderDraft(oid, ck, payload));
                index++;
            }

            return drafts;
        }
    }

    private sealed class WaveDirector
    {
        private readonly AprSurvivalHost _host;
        private readonly AprWaveSchedule _schedule;
        private readonly List<Ship> _attackers = new List<Ship>();
        private CultMath.Random _rng;
        private int _nextWaveIndex;

        public int NextWaveIndex => _nextWaveIndex;
        public bool AllWavesSpawned => _nextWaveIndex >= _schedule.Waves.Count;

        public WaveDirector(AprSurvivalHost host, AprWaveSchedule schedule, int seed)
        {
            _host = host;
            _schedule = schedule;
            uint waveSeed = unchecked((uint)seed) ^ 0x57415645u;
            if (waveSeed == 0u) waveSeed = 1u;
            _rng = new CultMath.Random(waveSeed);
        }

        public void Tick(double exactTimeSec)
        {
            PruneDeadAttackers();

            while (_nextWaveIndex < _schedule.Waves.Count &&
                   exactTimeSec >= _schedule.Waves[_nextWaveIndex].SpawnTimeSec)
            {
                SpawnWave(_schedule.Waves[_nextWaveIndex], _nextWaveIndex);
                _nextWaveIndex++;
            }
        }

        public int CountLivingAttackers()
        {
            PruneDeadAttackers();
            return _attackers.Count;
        }

        public void WireDefenderIff(Ship defender)
        {
            PruneDeadAttackers();
            for (int i = 0; i < _attackers.Count; i++)
            {
                Ship attacker = _attackers[i];
                attacker.SetIff(defender, true);
                defender.SetIff(attacker, true);
            }
        }

        private void PruneDeadAttackers()
        {
            for (int i = _attackers.Count - 1; i >= 0; i--)
            {
                Ship ship = _attackers[i];
                if (!_host.ActiveZone.Entities.Contains(ship) || (ship.Hull != null && ship.Hull.IsDestroyed))
                {
                    _attackers.RemoveAt(i);
                }
            }
        }

        private void SpawnWave(AprWaveDefinition wave, int waveIndex)
        {
            Formation formation = Formations.ById(wave.FormationId)
                ?? throw new InvalidOperationException($"Unknown formation '{wave.FormationId}'.");

            float2 homePos = _host.HomeStation.Position.xz;
            var scratch = new List<TargetCandidate>();
            var occupied = new List<float2> { homePos };
            for (int i = 0; i < _host.ActiveZone.Entities.Count; i++)
            {
                Entity ent = _host.ActiveZone.Entities[i];
                if (ent is OrbitalEntity)
                {
                    occupied.Add(ent.Position.xz);
                }
            }

            for (int s = 0; s < wave.SquadCount; s++)
            {
                float2 spawnPos = SampleSquadSpawnPosition(homePos, scratch, occupied);
                occupied.Add(spawnPos);

                float2 facing = lengthsq(homePos - spawnPos) > 1e-6f
                    ? normalize(homePos - spawnPos)
                    : new float2(0f, -1f);

                var failures = new List<string>();
                IReadOnlyList<Entity> summoned = formation.Summon(
                    _host.World.Items,
                    _host.ActiveZone,
                    spawnPos,
                    facing,
                    failures);
                if (summoned == null || failures.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Wave {waveIndex} squad {s} summon '{wave.FormationId}' failed: {string.Join("; ", failures)}");
                }

                for (int e = 0; e < summoned.Count; e++)
                {
                    if (!(summoned[e] is Ship attacker)) continue;
                    _attackers.Add(attacker);
                    attacker.SetIff(_host.HomeStation, true);
                    _host.HomeStation.SetIff(attacker, true);

                    for (int p = _host._playerShips.Count - 1; p >= 0; p--)
                    {
                        Ship defender = _host._playerShips[p];
                        if (!_host.ActiveZone.Entities.Contains(defender) || (defender.Hull != null && defender.Hull.IsDestroyed))
                        {
                            _host._playerShips.RemoveAt(p);
                            continue;
                        }

                        attacker.SetIff(defender, true);
                        defender.SetIff(attacker, true);
                    }

                    _host._attackerDriver.AttachAttacker(attacker);
                }
            }
        }

        private float2 SampleSquadSpawnPosition(
            float2 homePos,
            List<TargetCandidate> scratch,
            List<float2> occupied)
        {
            float minDist = _host._options.SpawnMinDistance;
            float maxDist = _host._options.SpawnMaxDistance;
            float clearance = _host._options.MinObstacleClearance;

            float2 firstCandidate = default;
            for (int attempt = 0; attempt < 24; attempt++)
            {
                float angle = _rng.NextFloat(0f, 2f * PI);
                float dist = _rng.NextFloat(minDist, maxDist);
                float2 candidate = homePos + float2(cos(angle), sin(angle)) * dist;
                if (attempt == 0)
                {
                    firstCandidate = candidate;
                }

                if (TacticalArenaClearance.IsClear(_host.ActiveZone, candidate, clearance, scratch, occupied, 45f))
                {
                    return candidate;
                }
            }

            return TacticalArenaClearance.SampleClearedPosition(
                _host.ActiveZone,
                ref _rng,
                maxRadius: Math.Max(15f, (maxDist - minDist) * 0.5f),
                obstacleClearance: clearance,
                scratch: scratch,
                avoidA: occupied,
                avoidAClearance: 35f,
                center: firstCandidate);
        }
    }

    private sealed class RaidAttackerSideDriver : IZoneSideDriver
    {
        private readonly AprSurvivalHost _host;
        private readonly PilotView _view = new PilotView();
        private readonly Func<IEinherjarBrain> _brainFactory;
        private readonly List<UnitEntry> _units = new List<UnitEntry>();
        private int _nextOrdinal = 1;

        private sealed class UnitEntry
        {
            public readonly Ship Ship;
            public readonly AetheriaEinheriAdapter Adapter;
            public readonly IEinherjarBrain Brain;
            public readonly int Ordinal;

            public UnitEntry(Ship ship, AetheriaEinheriAdapter adapter, IEinherjarBrain brain, int ordinal)
            {
                Ship = ship;
                Adapter = adapter;
                Brain = brain;
                Ordinal = ordinal;
            }
        }

        public object SideKey { get; } = "apr-raid-attackers";
        public bool IsEmpty => _units.Count == 0;

        public RaidAttackerSideDriver(AprSurvivalHost host, Func<IEinherjarBrain> brainFactory)
        {
            _host = host;
            _brainFactory = brainFactory ?? throw new ArgumentNullException(nameof(brainFactory));
        }

        public void AttachAttacker(Ship ship)
        {
            int ord = _nextOrdinal++;
            IEinherjarBrain brain = _brainFactory()
                ?? throw new InvalidOperationException("AttackerBrainFactory returned null.");
            brain.Reset(_host._options.Seed, (uint)ord, 2u);

            _view.Add(ship);
            var adapter = new AetheriaEinheriAdapter(
                ship,
                view: _view,
                actorId: (uint)ord,
                teamId: 2u,
                zonePressureProvider: () => _host.GetAttackerZonePressure(ship),
                matchSeedOverride: _host._options.Seed);
            _units.Add(new UnitEntry(ship, adapter, brain, ord));
            _host.ActiveZone.ReplaceAgentWithDriver(ship, this);
        }

        public void Step(float deltaTime)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                UnitEntry unit = _units[i];
                if (!_host.ActiveZone.Entities.Contains(unit.Ship))
                {
                    continue;
                }

                EinheriObservation obs = unit.Adapter.Observe();
                TacticalIntent intent = unit.Brain.Decide(in obs);
                unit.Adapter.Execute(in intent);
            }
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

        public void DisposeAllAdapters()
        {
            for (int i = 0; i < _units.Count; i++)
            {
                _units[i].Adapter.Dispose();
            }
            _units.Clear();
        }
    }
}
