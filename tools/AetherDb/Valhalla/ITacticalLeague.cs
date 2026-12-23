using System;
using System.Collections.Generic;
using System.IO;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Valhalla;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public interface ITacticalLeague
{
    string VerseId { get; }
    int Revision { get; }
    string LeagueId { get; }
    VerseRosterSpec Roster { get; }
    double MaxSimSeconds { get; }
    double FixedDt { get; }

    VerseConfig CreateVerseConfig(
        string codeRev,
        string catalogRev,
        HostDeterminismClass hostClass,
        double cpuBudgetMs = 0.0,
        CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory);

    ITacticalObjective CreateObjective();
}

public interface ITacticalObjective
{
    void Stage(TacticalLeagueContext ctx);
    void AfterStep(TacticalLeagueContext ctx, float dt);
    bool IsCompleted { get; }
    int WinnerSideId { get; }
    EinheriZonePressure GetZonePressure(int sideId, Ship ship);
    void WriteDigest(BinaryWriter writer);
    IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics);
}

public readonly struct TacticalSideMetricsSnapshot
{
    public readonly int SideId;
    public readonly int AliveUnits;
    public readonly double SurvivalTimeSec;
    public readonly int Eliminations;
    public readonly int LootCollected;
    public readonly double RawDamageDealt;
    public readonly double RemainingArmorRatio;
    public readonly bool Forfeited;

    public TacticalSideMetricsSnapshot(
        int sideId,
        int aliveUnits,
        double survivalTimeSec,
        int eliminations,
        int lootCollected,
        double rawDamageDealt,
        double remainingArmorRatio,
        bool forfeited)
    {
        SideId = sideId;
        AliveUnits = aliveUnits;
        SurvivalTimeSec = survivalTimeSec;
        Eliminations = eliminations;
        LootCollected = lootCollected;
        RawDamageDealt = rawDamageDealt;
        RemainingArmorRatio = remainingArmorRatio;
        Forfeited = forfeited;
    }
}

public sealed class TacticalLeagueContext
{
    private readonly Func<int, Faction> _getSideFaction;
    private readonly Func<int, int> _getLivingUnitCount;
    private readonly Func<int, IReadOnlyList<Ship>> _getLivingSideShips;
    private readonly Action<int, Ship> _registerSideShip;
    private readonly Action<int, Ship> _assignShipToSide;
    private readonly Func<Entity, int> _registerEntityOrdinal;
    private readonly Action<Entity> _clearLastAttacker;
    private readonly Action<int> _recordStormTick;

    public MatchFixture Fixture { get; }
    public Zone Zone { get; }
    public ItemManager ItemManager { get; }
    public CultCache Cache { get; }
    public uint ArenaSeed { get; }

    internal TacticalLeagueContext(
        MatchFixture fixture,
        Zone zone,
        ItemManager itemManager,
        CultCache cache,
        uint arenaSeed,
        Func<int, Faction> getSideFaction,
        Func<int, int> getLivingUnitCount,
        Func<int, IReadOnlyList<Ship>> getLivingSideShips,
        Action<int, Ship> registerSideShip,
        Action<int, Ship> assignShipToSide,
        Func<Entity, int> registerEntityOrdinal,
        Action<Entity> clearLastAttacker,
        Action<int> recordStormTick)
    {
        Fixture = fixture;
        Zone = zone;
        ItemManager = itemManager;
        Cache = cache;
        ArenaSeed = arenaSeed != 0u ? arenaSeed : 0x9E3779B9u;
        _getSideFaction = getSideFaction;
        _getLivingUnitCount = getLivingUnitCount;
        _getLivingSideShips = getLivingSideShips;
        _registerSideShip = registerSideShip;
        _assignShipToSide = assignShipToSide;
        _registerEntityOrdinal = registerEntityOrdinal;
        _clearLastAttacker = clearLastAttacker;
        _recordStormTick = recordStormTick;
    }

    public Faction GetSideFaction(int sideId) => _getSideFaction(sideId);
    public int GetLivingUnitCount(int sideId) => _getLivingUnitCount(sideId);
    public IReadOnlyList<Ship> GetLivingSideShips(int sideId) => _getLivingSideShips(sideId);
    public void RegisterSideShip(int sideId, Ship ship) => _registerSideShip(sideId, ship);
    public void AssignShipToSide(int sideId, Ship ship) => _assignShipToSide(sideId, ship);
    public int RegisterEntityOrdinal(Entity entity) => _registerEntityOrdinal(entity);
    public void ClearLastAttacker(Entity entity) => _clearLastAttacker(entity);
    public void RecordStormTick(int sideId) => _recordStormTick(sideId);

    public Ship SpawnStarterShip(float2 position, float2 facing)
    {
        var stage = new ScenarioStage(ItemManager, Zone, null);
        var fit = DemoTerminus.Starter(stage);
        if (fit == null || fit.Loadout == null)
            throw new InvalidOperationException("DemoTerminus.Starter returned no Loadout.");

        var chooser = new LoadoutGenerator(ref ItemManager.Random, ItemManager, Zone.Galaxy, Zone.GalaxyZone, null, 2);
        var failures = new List<string>();
        var entity = Loadouts.Materialize(
            ItemManager,
            Zone,
            fit.Loadout,
            chooser.ChooseProduct,
            failures,
            quality: DemoTerminus.StarterQuality,
            stockAmmunition: true);
        if (entity == null || failures.Count > 0 || !(entity is Ship ship))
        {
            throw new InvalidOperationException(
                "Failed to materialize DemoTerminus.Starter ship: " + string.Join("; ", failures));
        }

        ship.Position = float3(position.x, 0f, position.y);
        ship.Direction = lengthsq(facing) > 1e-8f ? normalize(facing) : new float2(0f, 1f);
        return ship;
    }
}

// Sentinel IEinherjarBrain selecting Aetheria's native Zone.EnsureAgent (Minion) baseline.
public sealed class AetheriaMinionBrain : IEinherjarBrain
{
    private static readonly EinherjarRegistry SentinelRegistry = CreateRegistry();

    public static readonly AetheriaMinionBrain Instance = new AetheriaMinionBrain();
    public static readonly BrainKey<AetheriaMinionBrain> MinionKey =
        SentinelRegistry.Register(() => Instance, EinherjarBrainArchitecture.Custom, "aetheria.minion", "Native Zone.EnsureAgent Minion baseline.");

    private static EinherjarRegistry CreateRegistry() => new EinherjarRegistry();

    private AetheriaMinionBrain() { }

    public BrainKey Key => MinionKey;

    public void Reset(int matchSeed, uint actorId, uint teamId) { }

    public TacticalIntent Decide(in EinheriObservation obs) => TacticalIntent.Hold();
}

public static class TacticalPlacementHelper
{
    public static IReadOnlyList<int> RankSides(IReadOnlyList<TacticalSideMetricsSnapshot> sides)
    {
        if (sides == null) throw new ArgumentNullException(nameof(sides));
        int count = sides.Count;
        var ranks = new int[count];
        if (count == 0) return ranks;

        var order = new List<int>(count);
        for (int i = 0; i < count; i++) order.Add(i);

        order.Sort((aIdx, bIdx) => CompareDescending(sides[aIdx], sides[bIdx]));

        int currentRank = 1;
        for (int pos = 0; pos < count; pos++)
        {
            if (pos > 0 && CompareDescending(sides[order[pos - 1]], sides[order[pos]]) != 0)
                currentRank = pos + 1;
            ranks[order[pos]] = currentRank;
        }
        return ranks;
    }

    private static int CompareDescending(in TacticalSideMetricsSnapshot a, in TacticalSideMetricsSnapshot b)
    {
        int cmp = a.Forfeited.CompareTo(b.Forfeited);
        if (cmp != 0) return cmp;
        cmp = b.AliveUnits.CompareTo(a.AliveUnits);
        if (cmp != 0) return cmp;
        cmp = b.SurvivalTimeSec.CompareTo(a.SurvivalTimeSec);
        if (cmp != 0) return cmp;
        cmp = b.Eliminations.CompareTo(a.Eliminations);
        if (cmp != 0) return cmp;
        cmp = b.LootCollected.CompareTo(a.LootCollected);
        if (cmp != 0) return cmp;
        cmp = b.RawDamageDealt.CompareTo(a.RawDamageDealt);
        if (cmp != 0) return cmp;
        return b.RemainingArmorRatio.CompareTo(a.RemainingArmorRatio);
    }
}
