using System;
using System.Collections.Generic;
using System.IO;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Valhalla;
using static CultMath.math;
using float2 = CultMath.float2;
using Vector3 = System.Numerics.Vector3;

public enum RaidOutcome : byte
{
    InProgress = 0,
    ObjectiveDestroyed = 1,
    AllAttackersEliminated = 2
}

public sealed class RaidOptions
{
    public int AttackerShipCount { get; set; } = 1;
    public int DefenderShipCount { get; set; } = 1;
    public string StationKindId { get; set; } = "processing";
    public string StationFactionCode { get; set; } = "Pirates";
    public float StationMaxSpawnRadius { get; set; } = 120f;
    public float DefenderSpawnOffset { get; set; } = 70f;
    public float AttackerSpawnDistance { get; set; } = 120f;
    public float DefenderPerimeterRadius { get; set; } = 200f;
    public float MinObstacleClearance { get; set; } = 40f;
    public double TimeoutHpRatioThreshold { get; set; } = 0.5;
    public double MaxSimSeconds { get; set; } = 120.0;
    public double FixedDt { get; set; } = SimClock.GameStep;
    public float? StationHullDurabilityOverride { get; set; } = 800f;
    public float? StationArmorPerCellOverride { get; set; } = 20f;
    public string LoadoutName { get; set; } = null;
    public string AttackerLoadoutName { get; set; } = null;
    public string DefenderLoadoutName { get; set; } = null;
}

public sealed class RaidLeague : ITacticalLeague
{
    public RaidOptions Options { get; }

    public string VerseId => "aetheria.tactical";
    public int Revision => 1;
    public string LeagueId => "facility-raid";
    public VerseRosterSpec Roster { get; }
    public double MaxSimSeconds => Options.MaxSimSeconds;
    public double FixedDt => Options.FixedDt;

    public RaidLeague(RaidOptions options = null)
    {
        Options = options ?? new RaidOptions();
        if (Options.AttackerShipCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "AttackerShipCount must be >= 1.");
        if (Options.DefenderShipCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "DefenderShipCount must be >= 1.");
        if (string.IsNullOrWhiteSpace(Options.StationKindId))
            throw new ArgumentException("StationKindId cannot be null or whitespace.", nameof(options));
        if (string.IsNullOrWhiteSpace(Options.StationFactionCode))
            throw new ArgumentException("StationFactionCode cannot be null or whitespace.", nameof(options));
        if (!float.IsFinite(Options.StationMaxSpawnRadius) || Options.StationMaxSpawnRadius < 0f)
            throw new ArgumentOutOfRangeException(nameof(options), "StationMaxSpawnRadius must be finite and >= 0.");
        if (!float.IsFinite(Options.AttackerSpawnDistance) || Options.AttackerSpawnDistance <= 0f)
            throw new ArgumentOutOfRangeException(nameof(options), "AttackerSpawnDistance must be finite and > 0.");
        if (!float.IsFinite(Options.DefenderPerimeterRadius) || Options.DefenderPerimeterRadius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(options), "DefenderPerimeterRadius must be finite and > 0.");
        if (!double.IsFinite(Options.TimeoutHpRatioThreshold) || Options.TimeoutHpRatioThreshold < 0.0 || Options.TimeoutHpRatioThreshold > 1.0)
            throw new ArgumentOutOfRangeException(nameof(options), "TimeoutHpRatioThreshold must be in [0, 1].");
        if (!double.IsFinite(Options.MaxSimSeconds) || Options.MaxSimSeconds <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSimSeconds must be finite and > 0.");
        if (!double.IsFinite(Options.FixedDt) || Options.FixedDt <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(options), "FixedDt must be finite and > 0.");
        if (Options.StationHullDurabilityOverride.HasValue &&
            (!float.IsFinite(Options.StationHullDurabilityOverride.Value) || Options.StationHullDurabilityOverride.Value <= 0f))
            throw new ArgumentOutOfRangeException(nameof(options), "StationHullDurabilityOverride must be finite and > 0.");
        if (Options.StationArmorPerCellOverride.HasValue &&
            (!float.IsFinite(Options.StationArmorPerCellOverride.Value) || Options.StationArmorPerCellOverride.Value < 0f))
            throw new ArgumentOutOfRangeException(nameof(options), "StationArmorPerCellOverride must be finite and >= 0.");

        Roster = VerseRosterSpec.Asymmetric(
            new SideSpec("attacker", Options.AttackerShipCount),
            new SideSpec("defender", Options.DefenderShipCount));
    }

    public VerseConfig CreateVerseConfig(
        string codeRev,
        string catalogRev,
        HostDeterminismClass hostClass,
        double cpuBudgetMs = 0.0,
        CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory)
    {
        return new VerseConfig(
            verseId: VerseId,
            revision: Revision,
            leagueId: LeagueId,
            codeRev: codeRev ?? string.Empty,
            catalogRev: catalogRev ?? string.Empty,
            hostClass: hostClass ?? HostDeterminismClass.Current(),
            roster: Roster,
            maxSimSeconds: MaxSimSeconds,
            fixedDt: FixedDt,
            cpuBudgetMs: cpuBudgetMs,
            cpuPolicy: cpuPolicy,
            ontologyDigest: AetheriaSmartObjects.Ontology.ComputeCanonicalDigest());
    }

    public ITacticalObjective CreateObjective() => new RaidObjective(Options);

    private sealed class RaidObjective : ITacticalObjective
    {
        private readonly RaidOptions _options;

        private OrbitalEntity _station;
        private int _stationOrdinal;
        private float2 _stationPosXz;
        private bool _stationDestroyed;
        private double _stationCurrentHull;
        private double _stationMaxHull;
        private double _stationCurrentArmor;
        private double _stationMaxArmor;
        private double _objectiveHpRatio = 1.0;
        private bool _objectiveShieldUp;

        private bool _isCompleted;
        private int _winnerSideId = -1;
        private RaidOutcome _outcome = RaidOutcome.InProgress;

        public bool IsCompleted => _isCompleted;
        public int WinnerSideId => _winnerSideId;

        public RaidObjective(RaidOptions options) => _options = options;

        public void Stage(TacticalLeagueContext ctx)
        {
            uint rngSeed = ctx.ArenaSeed ^ 0x52414944u;
            if (rngSeed == 0u) rngSeed = 1u;
            var rng = new CultMath.Random(rngSeed);
            var scratch = new List<TargetCandidate>();

            Faction stationFaction = ResolveStationFaction(ctx, _options.StationFactionCode);
            var kindRef = new CultRecordRef<StationKindData>(StationKindData.KeyOf(_options.StationKindId));
            var stationGen = new LoadoutGenerator(
                ref ctx.ItemManager.Random,
                ctx.ItemManager,
                ctx.Zone.Galaxy,
                ctx.Zone.GalaxyZone,
                stationFaction,
                2);

            OrbitalEntityPack pack = stationGen.GenerateStationLoadout(kindRef);
            if (pack == null)
                throw new InvalidOperationException($"Failed to generate station loadout for kind '{_options.StationKindId}' and faction '{_options.StationFactionCode}'.");

            pack.Orbit = default;
            var station = EntitySerializer.Unpack(ctx.ItemManager, ctx.Zone, pack) as OrbitalEntity;
            if (station == null)
                throw new InvalidOperationException("EntitySerializer.Unpack did not produce an OrbitalEntity.");

            station.Faction = ctx.GetSideFaction(1);

            if (_options.StationHullDurabilityOverride.HasValue && station.Hull != null)
                station.Hull.Durability = _options.StationHullDurabilityOverride.Value;

            if (_options.StationArmorPerCellOverride.HasValue && station.Parts != null)
                ApplyStationArmorOverride(station, _options.StationArmorPerCellOverride.Value);

            _stationMaxHull = station.Hull != null ? Math.Max(0.0, station.Hull.Durability) : 0.0;
            _stationMaxArmor = AetheriaTacticalHost.ComputeEntityMaxArmor(station);

            _stationPosXz = _options.StationMaxSpawnRadius > 0f
                ? TacticalArenaClearance.SampleClearedPosition(
                    ctx.Zone,
                    ref rng,
                    _options.StationMaxSpawnRadius,
                    _options.MinObstacleClearance,
                    scratch)
                : float2.zero;

            station.Position = float3(_stationPosXz.x, station.LayerHeight, _stationPosXz.y);
            ctx.Zone.Admit(station, piloted: false);

            _station = station;
            _stationOrdinal = ctx.RegisterEntityOrdinal(station);
            ctx.RegisterObjectiveEntity(1, station);

            _stationDestroyed = false;
            _stationCurrentHull = _stationMaxHull;
            _stationCurrentArmor = _stationMaxArmor;
            _objectiveHpRatio = (_stationMaxHull + _stationMaxArmor) > 0.0 ? 1.0 : 0.0;
            _objectiveShieldUp = station.Shield != null && !station.Shield.Broken;

            float angle = rng.NextFloat(0f, 2f * PI);
            float2 attackAxis = float2(cos(angle), sin(angle));
            float2 perp = float2(-attackAxis.y, attackAxis.x);

            var occupied = new List<float2>(_options.AttackerShipCount + _options.DefenderShipCount + 1)
            {
                _stationPosXz
            };

            var attackers = new Ship[_options.AttackerShipCount];
            float2 attackerAnchor = _stationPosXz + attackAxis * _options.AttackerSpawnDistance;
            float2 midpoint = _stationPosXz + attackAxis * (_options.AttackerSpawnDistance * 0.5f);

            var defenders = new Ship[_options.DefenderShipCount];
            float attackAngle = atan2(attackAxis.y, attackAxis.x);
            float[] flankOffsetsDeg = { 60f, -60f, 50f, -50f, 70f, -70f, 40f, -40f, 80f, -80f, 30f, -30f };
            for (int i = 0; i < _options.DefenderShipCount; i++)
            {
                float lateral = _options.DefenderShipCount > 1
                    ? (i - (_options.DefenderShipCount - 1) * 0.5f) * 35f
                    : 0f;

                float2 primaryFlank = float2(cos(attackAngle + radians(60f)), sin(attackAngle + radians(60f)));
                float2 primaryTangential = float2(-primaryFlank.y, primaryFlank.x);
                float2 pos = _stationPosXz + primaryFlank * _options.DefenderSpawnOffset + primaryTangential * lateral;

                bool foundRing = false;
                for (int k = 0; k < flankOffsetsDeg.Length; k++)
                {
                    float rad = attackAngle + radians(flankOffsetsDeg[k]);
                    float2 candFlank = float2(cos(rad), sin(rad));
                    float2 candTangential = float2(-candFlank.y, candFlank.x);
                    float2 ringCandidate = _stationPosXz + candFlank * _options.DefenderSpawnOffset + candTangential * lateral;
                    if (TacticalArenaClearance.IsClear(ctx.Zone, ringCandidate, _options.MinObstacleClearance, scratch, occupied, 28f))
                    {
                        pos = ringCandidate;
                        foundRing = true;
                        break;
                    }
                }

                if (!foundRing)
                {
                    pos = TacticalArenaClearance.SampleClearedPosition(
                        ctx.Zone,
                        ref rng,
                        maxRadius: 30f,
                        obstacleClearance: _options.MinObstacleClearance,
                        scratch: scratch,
                        avoidA: occupied,
                        avoidAClearance: 28f,
                        center: pos);
                }

                occupied.Add(pos);
                float2 defFacing = lengthsq(midpoint - pos) > 1e-6f ? normalize(midpoint - pos) : -primaryFlank;
                var ship = ctx.SpawnShip(_options.DefenderLoadoutName ?? _options.LoadoutName, pos, defFacing);
                ctx.RegisterSideShip(1, ship);
                defenders[i] = ship;
            }

            for (int i = 0; i < _options.AttackerShipCount; i++)
            {
                float lateral = _options.AttackerShipCount > 1
                    ? (i - (_options.AttackerShipCount - 1) * 0.5f) * 35f
                    : 0f;
                float2 pos = attackerAnchor + perp * lateral;
                if (!TacticalArenaClearance.IsClear(ctx.Zone, pos, _options.MinObstacleClearance, scratch, occupied, 28f))
                {
                    pos = TacticalArenaClearance.SampleClearedPosition(
                        ctx.Zone,
                        ref rng,
                        maxRadius: 15f,
                        obstacleClearance: _options.MinObstacleClearance,
                        scratch: scratch,
                        avoidA: occupied,
                        avoidAClearance: 28f,
                        center: pos);
                }

                occupied.Add(pos);
                float2 toStation = lengthsq(_stationPosXz - pos) > 1e-6f ? normalize(_stationPosXz - pos) : -attackAxis;
                var ship = ctx.SpawnShip(_options.AttackerLoadoutName ?? _options.LoadoutName, pos, toStation);
                ctx.RegisterSideShip(0, ship);
                attackers[i] = ship;
            }

            for (int a = 0; a < attackers.Length; a++)
            {
                attackers[a].SetIff(station, true);
                station.SetIff(attackers[a], true);
                for (int d = 0; d < defenders.Length; d++)
                {
                    attackers[a].SetIff(defenders[d], true);
                    defenders[d].SetIff(attackers[a], true);
                }
            }

            for (int d = 0; d < defenders.Length; d++)
            {
                defenders[d].SetIff(station, false);
                station.SetIff(defenders[d], false);
            }
        }

        public void AfterStep(TacticalLeagueContext ctx, float dt)
        {
            if (_stationDestroyed || _station == null || !ctx.Zone.Entities.Contains(_station) ||
                (_station.Hull != null && _station.Hull.IsDestroyed))
            {
                _stationDestroyed = true;
                _stationCurrentHull = 0.0;
                _stationCurrentArmor = 0.0;
                _objectiveHpRatio = 0.0;
                _objectiveShieldUp = false;
            }
            else
            {
                _stationCurrentHull = _station.Hull != null ? Math.Max(0.0, _station.Hull.Durability) : 0.0;
                _stationCurrentArmor = AetheriaTacticalHost.ComputeEntityCurrentArmor(_station);
                double totalMax = _stationMaxHull + _stationMaxArmor;
                _objectiveHpRatio = totalMax > 0.0
                    ? Clamp01((_stationCurrentHull + _stationCurrentArmor) / totalMax)
                    : 0.0;
                _objectiveShieldUp = _station.Shield != null && !_station.Shield.Broken;
            }

            if (_isCompleted)
                return;

            if (_stationDestroyed)
            {
                _isCompleted = true;
                _outcome = RaidOutcome.ObjectiveDestroyed;
                _winnerSideId = 0;
            }
            else if (ctx.GetLivingUnitCount(0) == 0)
            {
                _isCompleted = true;
                _outcome = RaidOutcome.AllAttackersEliminated;
                _winnerSideId = 1;
            }
        }

        public EinheriZonePressure GetZonePressure(int sideId, Ship ship)
        {
            if (sideId != 1 || ship == null || _stationDestroyed)
                return EinheriZonePressure.None;

            var safeCenter = new Vector3(_stationPosXz.x, ship.LayerHeight, _stationPosXz.y);
            float2 delta = _stationPosXz - ship.Position.xz;
            float dist = length(delta);
            float safeRadius = _options.DefenderPerimeterRadius;
            float signedDist = safeRadius - dist;

            float urgency;
            if (signedDist <= 0f)
                urgency = 1f + Math.Min(1f, (-signedDist) / 100f);
            else if (signedDist < 60f)
                urgency = (60f - signedDist) / 60f * 0.5f;
            else
                urgency = 0f;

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

        public void WriteDigest(BinaryWriter writer)
        {
            writer.Write(_isCompleted);
            writer.Write(_winnerSideId);
            writer.Write((byte)_outcome);
            writer.Write(_stationOrdinal);
            writer.Write(_stationPosXz.x);
            writer.Write(_stationPosXz.y);
            writer.Write(_stationDestroyed);
            writer.Write(_stationCurrentHull);
            writer.Write(_stationMaxHull);
            writer.Write(_stationCurrentArmor);
            writer.Write(_stationMaxArmor);
            writer.Write(_objectiveHpRatio);
            writer.Write(_objectiveShieldUp);
        }

        public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics)
        {
            if (sideMetrics == null) throw new ArgumentNullException(nameof(sideMetrics));
            if (sideMetrics.Count != 2) throw new ArgumentException("Raid requires exactly 2 sides.", nameof(sideMetrics));

            bool f0 = sideMetrics[0].Forfeited;
            bool f1 = sideMetrics[1].Forfeited;
            if (f0 && f1) return new[] { 1, 1 };
            if (f0 != f1) return f0 ? new[] { 2, 1 } : new[] { 1, 2 };

            if (_isCompleted && (_winnerSideId == 0 || _winnerSideId == 1))
                return _winnerSideId == 0 ? new[] { 1, 2 } : new[] { 2, 1 };

            double diff = _objectiveHpRatio - _options.TimeoutHpRatioThreshold;
            if (Math.Abs(diff) <= 1e-4)
                return new[] { 1, 1 };
            return diff > 0.0 ? new[] { 2, 1 } : new[] { 1, 2 };
        }

        public void AppendMetrics(int sideId, IDictionary<string, double> metrics)
        {
            if (metrics == null) return;

            double hpRatio = Clamp01(_objectiveHpRatio);
            metrics["objective_progress"] = Clamp01(1.0 - hpRatio);
            metrics["objective_won"] = (_isCompleted && _winnerSideId == sideId) ? 1.0 : 0.0;
            metrics["objective_hp_ratio"] = hpRatio;
            metrics["objective_shield_up"] = _objectiveShieldUp ? 1.0 : 0.0;
            metrics["objective_destroyed"] = _stationDestroyed ? 1.0 : 0.0;
            metrics["objective_outcome"] = (double)(byte)_outcome;
        }

        private static Faction ResolveStationFaction(TacticalLeagueContext ctx, string code)
        {
            foreach (var f in ctx.Cache.GetAll<Faction>())
            {
                if (string.Equals(f.ShortName, code, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(f.Name, code, StringComparison.OrdinalIgnoreCase))
                    return f;
            }

            var resolved = ctx.Zone.Galaxy?.ResolveFaction(code);
            if (resolved != null)
                return resolved;

            throw new InvalidOperationException($"Station faction '{code}' not found in catalog.");
        }

        private static void ApplyStationArmorOverride(OrbitalEntity station, float armorPerCell)
        {
            for (int p = 0; p < station.Parts.Length; p++)
            {
                var part = station.Parts[p];
                if (part.MaxOuterArmor != null && part.OuterArmor != null)
                {
                    int w = part.MaxOuterArmor.GetLength(0);
                    int h = part.MaxOuterArmor.GetLength(1);
                    for (int x = 0; x < w; x++)
                    {
                        for (int y = 0; y < h; y++)
                        {
                            if (part.MaxOuterArmor[x, y] > 0f)
                            {
                                part.MaxOuterArmor[x, y] = armorPerCell;
                                part.OuterArmor[x, y] = armorPerCell;
                            }
                        }
                    }
                }

                if (part.IsTwoSided && part.MaxInnerArmor != null && part.InnerArmor != null)
                {
                    int w = part.MaxInnerArmor.GetLength(0);
                    int h = part.MaxInnerArmor.GetLength(1);
                    for (int x = 0; x < w; x++)
                    {
                        for (int y = 0; y < h; y++)
                        {
                            if (part.MaxInnerArmor[x, y] > 0f)
                            {
                                part.MaxInnerArmor[x, y] = armorPerCell;
                                part.InnerArmor[x, y] = armorPerCell;
                            }
                        }
                    }
                }
            }
        }

        private static double Clamp01(double v)
        {
            if (!double.IsFinite(v) || v <= 0.0) return 0.0;
            if (v >= 1.0) return 1.0;
            return v;
        }
    }
}
