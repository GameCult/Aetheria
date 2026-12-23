using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public enum AprSquadPolicy : byte
{
    Minion = 0,
    Goap = 1,
    Utility = 2,
    BehaviorTree = 3
}

public enum AprPolicySwapResult : byte
{
    Applied = 0,
    SkippedFlagship = 1,
    SkippedOther = 2
}

public readonly struct AprPolicySwapSummary
{
    public int Applied { get; }
    public int SkippedFlagship { get; }
    public int SkippedOther { get; }

    public AprPolicySwapSummary(int applied, int skippedFlagship, int skippedOther)
    {
        Applied = applied;
        SkippedFlagship = skippedFlagship;
        SkippedOther = skippedOther;
    }
}

public readonly struct AprFacilityRetoolOption
{
    public CultRecordKey RecipeKey { get; }
    public string OutputName { get; }
    public bool IsSelected { get; }

    public AprFacilityRetoolOption(CultRecordKey recipeKey, string outputName, bool isSelected)
    {
        RecipeKey = recipeKey;
        OutputName = outputName ?? string.Empty;
        IsSelected = isSelected;
    }
}

public sealed class AprFacilityView
{
    public int Ordinal { get; }
    public string Name { get; }
    public bool IsRaw { get; }
    public string CurrentRecipeName { get; }
    public IReadOnlyList<AprFacilityRetoolOption> Options { get; }

    public AprFacilityView(
        int ordinal,
        string name,
        bool isRaw,
        string currentRecipeName,
        IReadOnlyList<AprFacilityRetoolOption> options)
    {
        Ordinal = ordinal;
        Name = name ?? string.Empty;
        IsRaw = isRaw;
        CurrentRecipeName = currentRecipeName ?? string.Empty;
        Options = options ?? Array.Empty<AprFacilityRetoolOption>();
    }
}

public sealed class AprBuildOption
{
    public CultRecordKey DesignKey { get; }
    public string Name { get; }
    public string BillLabel { get; }
    public bool CanAfford { get; }
    public bool CanFit { get; }

    public AprBuildOption(CultRecordKey designKey, string name, string billLabel, bool canAfford, bool canFit)
    {
        DesignKey = designKey;
        Name = name ?? string.Empty;
        BillLabel = billLabel ?? string.Empty;
        CanAfford = canAfford;
        CanFit = canFit;
    }
}

public readonly struct AprStockLine
{
    public CultRecordKey DesignKey { get; }
    public string Name { get; }
    public int Units { get; }

    public AprStockLine(CultRecordKey designKey, string name, int units)
    {
        DesignKey = designKey;
        Name = name ?? string.Empty;
        Units = units;
    }
}

public sealed class AprStationView
{
    public IReadOnlyList<AprFacilityView> Facilities { get; }
    public IReadOnlyList<AprBuildOption> BuildableHulls { get; }
    public IReadOnlyList<AprBuildOption> InstallableGear { get; }
    public IReadOnlyList<AprStockLine> StockLines { get; }

    public AprStationView(
        IReadOnlyList<AprFacilityView> facilities,
        IReadOnlyList<AprBuildOption> buildableHulls,
        IReadOnlyList<AprBuildOption> installableGear,
        IReadOnlyList<AprStockLine> stockLines)
    {
        Facilities = facilities ?? Array.Empty<AprFacilityView>();
        BuildableHulls = buildableHulls ?? Array.Empty<AprBuildOption>();
        InstallableGear = installableGear ?? Array.Empty<AprBuildOption>();
        StockLines = stockLines ?? Array.Empty<AprStockLine>();
    }
}

public static class AprStationActions
{
    public static FactionProductData ChoosePlayerProduct(CultCache catalog, Faction playerFaction, CraftedItemData design)
    {
        if (catalog == null || design == null || playerFaction == null)
        {
            return null;
        }

        CultRecordKey designKey = catalog.RefOf(design).Key;
        FactionProductData[] offered = catalog.GetAll<FactionProductData>()
            .Where(p => p.Design.Key.Equals(designKey) && LoadoutGenerator.IsOffered(catalog, p))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToArray();
        if (offered.Length == 0)
        {
            return null;
        }

        FactionProductData own = offered.FirstOrDefault(p => ReferenceEquals(catalog.Get(p.Manufacturer), playerFaction));
        if (own != null)
        {
            return own;
        }

        if (playerFaction.Allegiance != null && playerFaction.Allegiance.Count > 0)
        {
            FactionProductData allied = offered
                .Where(p => playerFaction.Allegiance.ContainsKey(p.Manufacturer))
                .OrderByDescending(p => playerFaction.Allegiance[p.Manufacturer])
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .FirstOrDefault();
            if (allied != null)
            {
                return allied;
            }
        }

        return null;
    }

    public static bool TryFindFitSlot(
        OrbitalEntity station,
        CultRecordKey gearDesign,
        EquippableItemData gearData,
        out int partIndex,
        out int2 hullCoord)
    {
        partIndex = 0;
        hullCoord = int2.zero;
        if (station == null || gearData == null || station.Hull == null || station.Hull.IsDestroyed || station.Parts == null)
        {
            return false;
        }

        var probe = new EquippableItem
        {
            Data = new CultRecordRef<ItemData>(gearDesign),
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
                    if (hardpoint.Type != gearData.HardpointType)
                    {
                        continue;
                    }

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

        return false;
    }

    public static AprStationView BuildView(CultCache catalog, OrbitalEntity station, AprScenarioSpec spec)
    {
        if (catalog == null || station == null || spec == null || station.Hull == null || station.Hull.IsDestroyed)
        {
            return new AprStationView(null, null, null, null);
        }

        var facilities = new List<AprFacilityView>();
        int ordinal = 0;
        foreach (EquippedItem equipped in station.Equipment)
        {
            EquippableItem unit = equipped.EquippableItem;
            if (unit == null) continue;
            ItemData itemData = catalog.Get<ItemData>(unit.Data);
            if (!StationKinds.IsRecipeFacility(itemData)) continue;

            bool isRaw = Tooling.IsRawDesign(catalog, unit.Data.Key);
            IReadOnlyList<RecipeData> book = Tooling.BookOf(catalog, unit.Data.Key);
            var options = new List<AprFacilityRetoolOption>(book.Count);
            string currentName = isRaw ? "Raw (Ground)" : "Untooled";
            for (int r = 0; r < book.Count; r++)
            {
                RecipeData recipe = book[r];
                CultRecordKey recipeKey = RecipeData.KeyOf(recipe.Output.Key);
                string outName = catalog.Get(recipe.Output)?.Name ?? recipe.Output.Key.Value;
                bool selected = unit.Tooling.IsSet() && unit.Tooling.Key.Equals(recipeKey);
                if (selected)
                {
                    currentName = outName;
                }
                if (!isRaw)
                {
                    options.Add(new AprFacilityRetoolOption(recipeKey, outName, selected));
                }
            }

            facilities.Add(new AprFacilityView(ordinal, itemData.Name ?? unit.Data.Key.Value, isRaw, currentName, options));
            ordinal++;
        }

        var hold = new EntityHold(station);
        var hulls = new List<AprBuildOption>(spec.BuildableHulls.Count);
        for (int i = 0; i < spec.BuildableHulls.Count; i++)
        {
            CultRecordKey hullKey = spec.BuildableHulls[i];
            HullData hullData = catalog.Get<HullData>(hullKey);
            if (hullData == null || hullData.HullType != HullType.Ship) continue;
            BuildBill bill = StationCommands.ResolveBuildBill(catalog, hullKey, spec.FallbackBuildBills);
            bool afford = bill != null && StationCommands.CanAfford(hold, bill);
            hulls.Add(new AprBuildOption(hullKey, hullData.Name ?? hullKey.Value, FormatBill(catalog, bill), afford, canFit: true));
        }

        var gear = new List<AprBuildOption>(spec.InstallableGear.Count);
        for (int i = 0; i < spec.InstallableGear.Count; i++)
        {
            CultRecordKey gearKey = spec.InstallableGear[i];
            EquippableItemData gearData = catalog.Get<EquippableItemData>(gearKey);
            if (gearData == null || gearData is HullData) continue;
            BuildBill bill = StationCommands.ResolveBuildBill(catalog, gearKey, spec.FallbackBuildBills);
            bool afford = bill != null && StationCommands.CanAfford(hold, bill);
            bool fit = TryFindFitSlot(station, gearKey, gearData, out _, out _);
            gear.Add(new AprBuildOption(gearKey, gearData.Name ?? gearKey.Value, FormatBill(catalog, bill), afford, fit));
        }

        var stockTotals = new Dictionary<CultRecordKey, int>();
        foreach (EquippedCargoBay bay in StationWants.RoleBays(station, BayRole.Stock))
        {
            foreach (ItemInstance item in bay.Cargo.Keys)
            {
                if (item is ICommodityStack stack)
                {
                    CultRecordKey key = item.Data.Key;
                    stockTotals[key] = (stockTotals.TryGetValue(key, out int existing) ? existing : 0) + stack.Quantity;
                }
            }
        }

        var stockLines = stockTotals
            .OrderBy(kv => catalog.Get<ItemData>(kv.Key)?.Name ?? kv.Key.Value, StringComparer.Ordinal)
            .Select(kv => new AprStockLine(kv.Key, catalog.Get<ItemData>(kv.Key)?.Name ?? kv.Key.Value, kv.Value))
            .ToList();

        return new AprStationView(facilities, hulls, gear, stockLines);
    }

    public static string FormatBill(CultCache catalog, BuildBill bill)
    {
        if (bill == null || bill.Lines == null || bill.Lines.Count == 0)
        {
            return "NO BILL";
        }

        var parts = new string[bill.Lines.Count];
        for (int i = 0; i < bill.Lines.Count; i++)
        {
            (CultRecordKey design, int units) = bill.Lines[i];
            string name = catalog?.Get<ItemData>(design)?.Name ?? design.Value;
            parts[i] = $"{units} {name}";
        }
        return string.Join(", ", parts);
    }
}

public sealed class AprRaiderBrain : IEinherjarBrain
{
    private static readonly EinherjarRegistry SentinelRegistry = new EinherjarRegistry();

    public static readonly BrainKey<AprRaiderBrain> BrainKey = SentinelRegistry.Register(
        () => new AprRaiderBrain(),
        EinherjarBrainArchitecture.Custom,
        "aetheria.apr.raider",
        "Sensor-only APR raider brain prioritizing Structure then HostileCombatant.");

    public BrainKey Key => BrainKey;

    public void Reset(int matchSeed, uint actorId, uint teamId)
    {
    }

    public TacticalIntent Decide(in EinheriObservation obs)
    {
        EinheriContact? bestStructure = null;
        float bestStructureDistSq = float.PositiveInfinity;
        EinheriContact? bestCombatant = null;
        float bestCombatantDistSq = float.PositiveInfinity;

        ReadOnlySpan<EinheriContact> contacts = obs.Contacts;
        for (int i = 0; i < contacts.Length; i++)
        {
            ref readonly EinheriContact contact = ref contacts[i];
            if ((contact.Flags & EinheriContactFlags.IsDisabled) != 0)
            {
                continue;
            }

            float dSq = Vector3.DistanceSquared(obs.Self.Position, contact.Position);
            if (contact.Kind == EinheriContactKind.Structure)
            {
                if (dSq < bestStructureDistSq)
                {
                    bestStructureDistSq = dSq;
                    bestStructure = contact;
                }
            }
            else if (contact.Kind == EinheriContactKind.HostileCombatant)
            {
                if (dSq < bestCombatantDistSq)
                {
                    bestCombatantDistSq = dSq;
                    bestCombatant = contact;
                }
            }
        }

        if (bestStructure.HasValue)
        {
            EinheriContact target = bestStructure.Value;
            Vector3 aim = target.AimPosition.LengthSquared() > 0f ? target.AimPosition : target.Position;
            Vector3 goal = ComputeStandoffGoal(obs.Self.Position, target.Position, 65f);
            return TacticalIntent.AttackStructure(
                target.HandleId,
                aim,
                goal,
                desiredRange: 65f,
                firePolicy: EinheriFirePolicy.FireAtWill,
                speedScale: 0.7f,
                reasonCode: 10u);
        }

        if (bestCombatant.HasValue)
        {
            EinheriContact target = bestCombatant.Value;
            Vector3 aim = target.AimPosition.LengthSquared() > 0f ? target.AimPosition : target.Position;
            Vector3 goal = ComputeStandoffGoal(obs.Self.Position, target.Position, 80f);
            return TacticalIntent.EngageTarget(
                target.HandleId,
                aim,
                goal,
                desiredRange: 80f,
                firePolicy: EinheriFirePolicy.FireAtWill,
                speedScale: 0.9f,
                reasonCode: 20u);
        }

        return TacticalIntent.Hold(obs.Self.Position + obs.Self.Forward * 20f, EinheriFirePolicy.HoldFire, reasonCode: 30u);
    }

    private static Vector3 ComputeStandoffGoal(Vector3 selfPos, Vector3 targetPos, float range)
    {
        Vector3 delta = selfPos - targetPos;
        delta.Y = 0f;
        float lenSq = delta.LengthSquared();
        if (lenSq <= 1e-4f)
        {
            return targetPos + new Vector3(range, 0f, 0f);
        }
        return targetPos + (delta / MathF.Sqrt(lenSq)) * range;
    }
}

public sealed class AprWaveMatch : IDisposable
{
    private readonly Zone _zone;
    private readonly OrbitalEntity _homeStation;
    private readonly ItemManager _items;
    private readonly Ship _flagship;
    private readonly AprScenarioSpec _spec;
    private readonly AprWaveSchedule _schedule;
    private readonly int _seed;
    private readonly double _homeStationMaxHull;
    private readonly double _homeStationMaxArmor;

    private readonly List<Ship> _playerShips = new List<Ship>();
    private readonly List<Ship> _attackers = new List<Ship>();
    private readonly AprPolicySideDriver _attackerDriver;
    private readonly AprPolicySideDriver _defenderDriver;

    private CultMath.Random _rng;
    private int _nextWaveIndex;
    private bool _disposed;

    public Zone Zone => _zone;
    public OrbitalEntity HomeStation => _homeStation;
    public Ship Flagship => _flagship;
    public Faction PlayerFaction => _homeStation?.Faction;
    public AprScenarioSpec Spec => _spec;
    public AprMatchStatus Status { get; private set; }
    public AprEndReason EndReason { get; private set; }
    public int ActiveDefenderDriverUnitCount => _defenderDriver.UnitCount;
    public int ActiveAttackerDriverUnitCount => _attackerDriver.UnitCount;

    public AprWaveSnapshot WaveSnapshot
    {
        get
        {
            double? nextWaveAt = Status == AprMatchStatus.InProgress && _nextWaveIndex < _schedule.Waves.Count
                ? _schedule.Waves[_nextWaveIndex].SpawnTimeSec
                : (double?)null;

            return new AprWaveSnapshot(
                Status,
                EndReason,
                _nextWaveIndex,
                _schedule.Waves.Count,
                nextWaveAt,
                CountLivingAttackers(),
                ComputeHomeStationHpRatio());
        }
    }

    public AprWaveMatch(
        Zone zone,
        OrbitalEntity homeStation,
        Ship flagship,
        AprScenarioSpec spec,
        IReadOnlyList<Ship> initialDefenders = null,
        Func<IEinherjarBrain> attackerBrainFactory = null,
        int seed = 1,
        ItemManager items = null)
    {
        _zone = zone ?? throw new ArgumentNullException(nameof(zone));
        _homeStation = homeStation ?? throw new ArgumentNullException(nameof(homeStation));
        _items = items ?? _homeStation.ItemManager ?? throw new ArgumentNullException(nameof(items));
        _flagship = flagship;
        _spec = spec ?? throw new ArgumentNullException(nameof(spec));
        _schedule = _spec.WaveSchedule;
        _seed = seed;

        uint waveSeed = unchecked((uint)seed) ^ 0x57415645u;
        if (waveSeed == 0u) waveSeed = 1u;
        _rng = new CultMath.Random(waveSeed);

        _homeStationMaxHull = _homeStation.Hull != null ? Math.Max(0.0, _homeStation.Hull.Durability) : 0.0;
        _homeStationMaxArmor = ComputeEntityArmor(_homeStation);

        Func<IEinherjarBrain> raiderFactory = attackerBrainFactory ?? (() => new AprRaiderBrain());
        _attackerDriver = new AprPolicySideDriver("apr-raid-attackers", _zone, _seed, teamId: 2u, raiderFactory, GetZonePressure);
        _defenderDriver = new AprPolicySideDriver("apr-squad-defenders", _zone, _seed, teamId: 1u, null, GetZonePressure);

        if (initialDefenders != null)
        {
            for (int i = 0; i < initialDefenders.Count; i++)
            {
                Ship def = initialDefenders[i];
                if (def == null || ReferenceEquals(def, _flagship) || def.IsPlayerShip) continue;
                _playerShips.Add(def);
                def.SetIff(_homeStation, false);
                _homeStation.SetIff(def, false);
            }
        }

        if (_flagship != null)
        {
            _flagship.SetIff(_homeStation, false);
            _homeStation.SetIff(_flagship, false);
        }

        Status = AprMatchStatus.InProgress;
        EndReason = AprEndReason.None;
    }

    public void AfterZoneStep()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprWaveMatch));
        if (Status != AprMatchStatus.InProgress)
        {
            return;
        }

        if (!IsHomeStationLive())
        {
            Status = AprMatchStatus.Defeat;
            EndReason = AprEndReason.HomeStationDestroyed;
            return;
        }

        PruneDeadAttackers();
        while (_nextWaveIndex < _schedule.Waves.Count &&
               _zone.ExactTime >= _schedule.Waves[_nextWaveIndex].SpawnTimeSec)
        {
            SpawnWave(_schedule.Waves[_nextWaveIndex], _nextWaveIndex);
            _nextWaveIndex++;
        }

        if (_nextWaveIndex >= _schedule.Waves.Count && CountLivingAttackers() == 0 && IsHomeStationLive())
        {
            Status = AprMatchStatus.Victory;
            EndReason = AprEndReason.AllWavesCleared;
        }
    }

    public StationCommandResult RetoolHomeFacility(int facilityOrdinal, CultRecordKey recipeKey)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprWaveMatch));
        if (!IsHomeStationLive())
        {
            return StationCommandResult.Refuse(StationCommandRefusal.UnknownFacility, "Home station is missing or destroyed.");
        }

        return StationCommands.RetoolFacility(_items.ItemData, _homeStation, facilityOrdinal, recipeKey);
    }

    public StationCommandResult InstallHomeGear(
        CultRecordKey gearDesign,
        BuildBill bill = null,
        Func<CraftedItemData, FactionProductData> choose = null)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprWaveMatch));
        if (!IsHomeStationLive())
        {
            return StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget, "Home station is missing or destroyed.");
        }

        CultCache cache = _items.ItemData;
        EquippableItemData gearData = gearDesign.IsSet() ? cache.Get<EquippableItemData>(gearDesign) : null;
        if (gearData == null || gearData is HullData)
        {
            return StationCommandResult.Refuse(StationCommandRefusal.UnsupportedTarget, $"Design '{gearDesign.Value}' is not installable equipment.");
        }

        if (!AprStationActions.TryFindFitSlot(_homeStation, gearDesign, gearData, out int partIndex, out int2 hullCoord))
        {
            return StationCommandResult.Refuse(StationCommandRefusal.HardpointBlocked, "No open slot fits this gear on the active station.");
        }

        BuildBill effectiveBill = bill ?? StationCommands.ResolveBuildBill(cache, gearDesign, _spec.FallbackBuildBills);
        return StationCommands.InstallStationGear(
            cache,
            _items,
            _homeStation,
            gearDesign,
            partIndex,
            hullCoord,
            new EntityHold(_homeStation),
            effectiveBill,
            choose);
    }

    public Ship BuildHomeShip(
        CultRecordKey hullDesign,
        out StationCommandResult result,
        Loadout loadout = null,
        BuildBill bill = null,
        Func<CraftedItemData, FactionProductData> choose = null,
        bool piloted = true)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprWaveMatch));
        if (!IsHomeStationLive())
        {
            result = StationCommandResult.Refuse(StationCommandRefusal.InvalidShipyard, "Home station is missing or destroyed.");
            return null;
        }

        CultCache cache = _items.ItemData;
        Loadout effectiveLoadout = loadout ?? BuildDefaultLoadout(hullDesign);
        BuildBill effectiveBill = bill ?? StationCommands.ResolveBuildBill(cache, hullDesign, _spec.FallbackBuildBills);
        Func<CraftedItemData, FactionProductData> effectiveChoose = choose ?? ChoosePlayerProduct;

        float angle = _rng.NextFloat(0f, 2f * PI);
        float2 spawnOffset = float2(cos(angle), sin(angle)) * 60f;
        float2 facing = lengthsq(spawnOffset) > 1e-6f ? normalize(spawnOffset) : float2(0f, 1f);

        Ship ship = StationCommands.BuildShip(
            _items,
            _zone,
            _homeStation,
            hullDesign,
            PlayerFaction,
            effectiveLoadout,
            new EntityHold(_homeStation),
            effectiveBill,
            effectiveChoose,
            spawnOffset,
            facing,
            piloted,
            out result);

        if (ship != null)
        {
            _playerShips.Add(ship);
            ship.SetIff(_homeStation, false);
            _homeStation.SetIff(ship, false);
            if (_flagship != null)
            {
                ship.SetIff(_flagship, false);
                _flagship.SetIff(ship, false);
            }
            PruneDeadAttackers();
            for (int i = 0; i < _attackers.Count; i++)
            {
                Ship attacker = _attackers[i];
                attacker.SetIff(ship, true);
                ship.SetIff(attacker, true);
            }
        }

        return ship;
    }

    public FactionProductData ChoosePlayerProduct(CraftedItemData design) =>
        AprStationActions.ChoosePlayerProduct(_items.ItemData, PlayerFaction, design);

    public AprStationView BuildStationView() =>
        AprStationActions.BuildView(_items.ItemData, _homeStation, _spec);

    public AprPolicySwapSummary SetSquadPolicy(IEnumerable<Entity> selected, AprSquadPolicy policy)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprWaveMatch));
        if (selected == null)
        {
            return new AprPolicySwapSummary(0, 0, 0);
        }

        int applied = 0;
        int skippedFlagship = 0;
        int skippedOther = 0;
        foreach (Entity entity in selected)
        {
            AprPolicySwapResult res = SetShipPolicy(entity as Ship, policy);
            if (res == AprPolicySwapResult.Applied) applied++;
            else if (res == AprPolicySwapResult.SkippedFlagship) skippedFlagship++;
            else skippedOther++;
        }

        return new AprPolicySwapSummary(applied, skippedFlagship, skippedOther);
    }

    public AprPolicySwapResult SetShipPolicy(Ship ship, AprSquadPolicy policy)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AprWaveMatch));
        if (ship == null || !_zone.Entities.Contains(ship) || (ship.Hull != null && ship.Hull.IsDestroyed))
        {
            return AprPolicySwapResult.SkippedOther;
        }

        if (ReferenceEquals(ship, _flagship) || ship.IsPlayerShip)
        {
            return AprPolicySwapResult.SkippedFlagship;
        }

        if (!IsPlayerDefender(ship))
        {
            return AprPolicySwapResult.SkippedOther;
        }

        if (policy == AprSquadPolicy.Minion)
        {
            _zone.EnsureAgent(ship);
            return AprPolicySwapResult.Applied;
        }

        IEinherjarBrain brain = CreateDefenderBrain(policy);
        _defenderDriver.AttachOrSwap(ship, policy, brain);
        return AprPolicySwapResult.Applied;
    }

    public AprSquadPolicy GetShipPolicy(Ship ship)
    {
        if (ship == null) return AprSquadPolicy.Minion;
        return _defenderDriver.TryGetPolicy(ship, out AprSquadPolicy policy) ? policy : AprSquadPolicy.Minion;
    }

    public bool IsFlagship(Entity entity) =>
        entity is Ship ship && (ReferenceEquals(ship, _flagship) || ship.IsPlayerShip);

    public bool IsPlayerDefender(Ship ship)
    {
        if (ship == null || ReferenceEquals(ship, _flagship) || ship.IsPlayerShip)
        {
            return false;
        }

        return _playerShips.Contains(ship) ||
               (PlayerFaction != null && ReferenceEquals(ship.Faction, PlayerFaction));
    }

    public bool IsMinionEscort(Ship ship) =>
        IsPlayerDefender(ship) &&
        GetShipPolicy(ship) == AprSquadPolicy.Minion &&
        !_zone.HasSideDriver(ship) &&
        _zone.HasMinionAgent(ship);

    public static string FormatRetreatFeedback(int issued) =>
        issued > 0 ? $"Retreat ordered ({issued})." : "No Minion escort selected.";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _attackerDriver.DetachAndDisposeAll();
        _defenderDriver.DetachAndDisposeAll();
    }

    private static IEinherjarBrain CreateDefenderBrain(AprSquadPolicy policy)
    {
        switch (policy)
        {
            case AprSquadPolicy.Goap:
                return new GoapEinherjarBrain();
            case AprSquadPolicy.Utility:
                return new UtilityEinherjarBrain();
            case AprSquadPolicy.BehaviorTree:
                return new BehaviorTreeEinherjarBrain();
            default:
                throw new ArgumentOutOfRangeException(nameof(policy), policy, "Expected non-Minion policy.");
        }
    }

    private Loadout BuildDefaultLoadout(CultRecordKey hullDesign)
    {
        CultCache cache = _items.ItemData;
        var scratchItems = new ItemManager(1u, cache, new ProvenanceLedger(), _items.GameplaySettings, _ => { }, _items.ModsRoot);
        var generator = new LoadoutGenerator(ref scratchItems.Random, scratchItems, _zone.Galaxy, _zone.GalaxyZone, PlayerFaction, 2f);
        EntityPack pack = generator.GenerateShipLoadout(h => cache.RefOf(h).Key.Equals(hullDesign));
        if (pack != null && EntitySerializer.Unpack(scratchItems, null, pack) is Ship unpacked)
        {
            Loadout captured = Loadouts.Capture(scratchItems, unpacked, hullDesign.Value);
            captured.HullProduct = default;
            for (int i = 0; i < captured.Slots.Count; i++)
            {
                captured.Slots[i].Product = default;
            }
            return captured;
        }

        return new Loadout
        {
            Name = hullDesign.Value,
            Hull = new CultRecordRef<HullData>(hullDesign),
            WeaponGroups = new int[0][]
        };
    }

    private bool IsHomeStationLive() =>
        _homeStation != null &&
        _zone.Entities.Contains(_homeStation) &&
        (_homeStation.Hull == null || !_homeStation.Hull.IsDestroyed);

    private int CountLivingAttackers()
    {
        PruneDeadAttackers();
        return _attackers.Count;
    }

    private void PruneDeadAttackers()
    {
        for (int i = _attackers.Count - 1; i >= 0; i--)
        {
            Ship ship = _attackers[i];
            if (!_zone.Entities.Contains(ship) || (ship.Hull != null && ship.Hull.IsDestroyed))
            {
                _attackers.RemoveAt(i);
            }
        }
    }

    private void SpawnWave(AprWaveDefinition wave, int waveIndex)
    {
        Formation formation = Formations.ById(wave.FormationId)
            ?? throw new InvalidOperationException($"Unknown formation '{wave.FormationId}'.");

        float2 homePos = _homeStation.Position.xz;
        var scratch = new List<TargetCandidate>();
        var occupied = new List<float2> { homePos };
        for (int i = 0; i < _zone.Entities.Count; i++)
        {
            if (_zone.Entities[i] is OrbitalEntity orbital)
            {
                occupied.Add(orbital.Position.xz);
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
                _items,
                _zone,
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
                attacker.SetIff(_homeStation, true);
                _homeStation.SetIff(attacker, true);

                if (_flagship != null && _zone.Entities.Contains(_flagship))
                {
                    attacker.SetIff(_flagship, true);
                    _flagship.SetIff(attacker, true);
                }

                for (int p = _playerShips.Count - 1; p >= 0; p--)
                {
                    Ship defender = _playerShips[p];
                    if (!_zone.Entities.Contains(defender) || (defender.Hull != null && defender.Hull.IsDestroyed))
                    {
                        _playerShips.RemoveAt(p);
                        continue;
                    }

                    attacker.SetIff(defender, true);
                    defender.SetIff(attacker, true);
                }

                _attackerDriver.AttachDefault(attacker);
            }
        }
    }

    private float2 SampleSquadSpawnPosition(float2 homePos, List<TargetCandidate> scratch, List<float2> occupied)
    {
        float minDist = _spec.SpawnMinDistance;
        float maxDist = _spec.SpawnMaxDistance;
        float clearance = _spec.MinObstacleClearance;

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

            if (AprClearance.IsClear(_zone, candidate, clearance, scratch, occupied, 45f))
            {
                return candidate;
            }
        }

        return AprClearance.SampleClearedPosition(
            _zone,
            ref _rng,
            maxRadius: Math.Max(15f, (maxDist - minDist) * 0.5f),
            obstacleClearance: clearance,
            scratch: scratch,
            avoid: occupied,
            avoidClearance: 35f,
            center: firstCandidate);
    }

    private EinheriZonePressure GetZonePressure(Ship ship)
    {
        if (ship == null || !IsHomeStationLive())
        {
            return EinheriZonePressure.None;
        }

        float2 center = _homeStation.Position.xz;
        var safeCenter = new Vector3(center.x, ship.LayerHeight, center.y);
        float2 delta = center - ship.Position.xz;
        float dist = length(delta);
        float safeRadius = Math.Max(_spec.SpawnMaxDistance + 60f, 220f);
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

    private double ComputeHomeStationHpRatio()
    {
        if (!IsHomeStationLive())
        {
            return 0.0;
        }

        double currentHull = _homeStation.Hull != null ? Math.Max(0.0, _homeStation.Hull.Durability) : 0.0;
        double currentArmor = ComputeEntityArmor(_homeStation);
        double totalMax = _homeStationMaxHull + _homeStationMaxArmor;
        return totalMax > 0.0
            ? Math.Clamp((currentHull + currentArmor) / totalMax, 0.0, 1.0)
            : 0.0;
    }

    private static double ComputeEntityArmor(OrbitalEntity entity)
    {
        if (entity?.Parts == null) return 0.0;
        double sum = 0.0;
        for (int p = 0; p < entity.Parts.Length; p++)
        {
            HullPartState part = entity.Parts[p];
            if (part.OuterArmor != null)
            {
                int w = part.OuterArmor.GetLength(0);
                int h = part.OuterArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        if (part.OuterArmor[x, y] > 0f) sum += part.OuterArmor[x, y];
            }
            if (part.IsTwoSided && part.InnerArmor != null)
            {
                int w = part.InnerArmor.GetLength(0);
                int h = part.InnerArmor.GetLength(1);
                for (int x = 0; x < w; x++)
                    for (int y = 0; y < h; y++)
                        if (part.InnerArmor[x, y] > 0f) sum += part.InnerArmor[x, y];
            }
        }
        return sum;
    }

    private sealed class AprPolicySideDriver : IZoneSideDriver
    {
        private readonly Zone _zone;
        private readonly int _seed;
        private readonly uint _teamId;
        private readonly Func<IEinherjarBrain> _defaultBrainFactory;
        private readonly Func<Ship, EinheriZonePressure> _zonePressureProvider;
        private readonly PilotView _view = new PilotView();
        private readonly List<UnitEntry> _units = new List<UnitEntry>();
        private int _nextOrdinal = 1;

        private sealed class UnitEntry
        {
            public readonly Ship Ship;
            public readonly AetheriaEinheriAdapter Adapter;
            public readonly IEinherjarBrain Brain;
            public readonly AprSquadPolicy Policy;
            public readonly int Ordinal;

            public UnitEntry(Ship ship, AetheriaEinheriAdapter adapter, IEinherjarBrain brain, AprSquadPolicy policy, int ordinal)
            {
                Ship = ship;
                Adapter = adapter;
                Brain = brain;
                Policy = policy;
                Ordinal = ordinal;
            }
        }

        public object SideKey { get; }
        public bool IsEmpty => _units.Count == 0;
        public int UnitCount => _units.Count;

        public AprPolicySideDriver(
            object sideKey,
            Zone zone,
            int seed,
            uint teamId,
            Func<IEinherjarBrain> defaultBrainFactory,
            Func<Ship, EinheriZonePressure> zonePressureProvider)
        {
            SideKey = sideKey;
            _zone = zone;
            _seed = seed;
            _teamId = teamId;
            _defaultBrainFactory = defaultBrainFactory;
            _zonePressureProvider = zonePressureProvider;
        }

        public void AttachDefault(Ship ship)
        {
            IEinherjarBrain brain = _defaultBrainFactory?.Invoke()
                ?? throw new InvalidOperationException("Default brain factory is missing.");
            AttachOrSwap(ship, AprSquadPolicy.Minion, brain);
        }

        public void AttachOrSwap(Ship ship, AprSquadPolicy policy, IEinherjarBrain brain)
        {
            if (ship == null) throw new ArgumentNullException(nameof(ship));
            if (brain == null) throw new ArgumentNullException(nameof(brain));

            int ord = _nextOrdinal++;
            bool replaced = false;
            for (int i = _units.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_units[i].Ship, ship))
                {
                    ord = _units[i].Ordinal;
                    _units[i].Adapter.Dispose();
                    _units.RemoveAt(i);
                    replaced = true;
                }
            }
            if (!replaced)
            {
                _view.Add(ship);
            }

            brain.Reset(_seed, (uint)ord, _teamId);
            var adapter = new AetheriaEinheriAdapter(
                ship,
                view: _view,
                actorId: (uint)ord,
                teamId: _teamId,
                zonePressureProvider: () => _zonePressureProvider(ship),
                matchSeedOverride: _seed);
            _units.Add(new UnitEntry(ship, adapter, brain, policy, ord));
            _zone.ReplaceAgentWithDriver(ship, this);
        }

        public bool TryGetPolicy(Ship ship, out AprSquadPolicy policy)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                if (ReferenceEquals(_units[i].Ship, ship))
                {
                    policy = _units[i].Policy;
                    return true;
                }
            }
            policy = AprSquadPolicy.Minion;
            return false;
        }

        public void Step(float deltaTime)
        {
            for (int i = 0; i < _units.Count; i++)
            {
                UnitEntry unit = _units[i];
                if (!_zone.Entities.Contains(unit.Ship))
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

        public void DetachAndDisposeAll()
        {
            for (int i = _units.Count - 1; i >= 0; i--)
            {
                Ship ship = _units[i].Ship;
                if (_zone.Entities.Contains(ship))
                {
                    // EnsureAgent detaches this driver from Zone._shipDrivers and Zone._sideDrivers
                    // and invokes OnShipRemoved(ship) to dispose the adapter safely.
                    _zone.EnsureAgent(ship);
                }
                else
                {
                    _view.Remove(ship);
                    _units[i].Adapter.Dispose();
                    _units.RemoveAt(i);
                }
            }
            _units.Clear();
        }
    }

    private static class AprClearance
    {
        public static bool IsClear(
            Zone zone,
            float2 pos,
            float minClearance,
            List<TargetCandidate> scratch,
            IReadOnlyList<float2> avoid,
            float avoidClearance)
        {
            foreach (var planet in zone.PlanetInstances.Values)
            {
                if (length(pos - planet.Orbit.Position) < planet.BodyRadius + minClearance)
                {
                    return false;
                }
            }

            for (int i = 0; i < zone.Entities.Count; i++)
            {
                if (zone.Entities[i] is OrbitalEntity orbital)
                {
                    float r = orbital.HullData != null
                        ? max(orbital.HullData.Shape.Width, orbital.HullData.Shape.Height) *
                          orbital.ItemManager.GameplaySettings.SchematicCellSize * 0.5f
                        : 20f;
                    if (length(pos - orbital.Position.xz) < r + minClearance)
                    {
                        return false;
                    }
                }
            }

            scratch.Clear();
            zone.Targets.Within(new TargetSearch(pos, minClearance + 25f), scratch);
            for (int i = 0; i < scratch.Count; i++)
            {
                if (!scratch[i].Target.Chunk.HasValue) continue;
                var chunk = scratch[i].Target.Chunk.Value;
                if (!zone.ChunkExists(chunk)) continue;
                float2 rockPos = zone.ChunkPose(chunk.Field, chunk.Index).xy;
                if (length(pos - rockPos) < zone.ChunkRadius(chunk) + minClearance)
                {
                    return false;
                }
            }

            if (avoid != null && avoidClearance > 0f)
            {
                for (int i = 0; i < avoid.Count; i++)
                {
                    if (length(pos - avoid[i]) < avoidClearance)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        public static float2 SampleClearedPosition(
            Zone zone,
            ref CultMath.Random rng,
            float maxRadius,
            float obstacleClearance,
            List<TargetCandidate> scratch,
            IReadOnlyList<float2> avoid,
            float avoidClearance,
            float2 center)
        {
            float2 fallback = center;
            for (int attempt = 0; attempt < 64; attempt++)
            {
                float angle = rng.NextFloat(0f, 2f * PI);
                float r = sqrt(rng.NextFloat(0.02f, 1f)) * maxRadius;
                float2 candidate = center + float2(cos(angle), sin(angle)) * r;
                if (IsClear(zone, candidate, obstacleClearance, scratch, avoid, avoidClearance))
                {
                    return candidate;
                }
            }
            return fallback;
        }
    }
}
