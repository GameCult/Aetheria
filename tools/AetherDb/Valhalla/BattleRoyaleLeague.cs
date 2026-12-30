using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Einherjar;
using GameCult.Valhalla;
using static CultMath.math;
using float2 = CultMath.float2;
using Vector3 = System.Numerics.Vector3;

public sealed class BattleRoyaleOptions
{
    public int SideCount { get; set; } = 4;
    public double MaxSimSeconds { get; set; } = 120.0;
    public double FixedDt { get; set; } = SimClock.GameStep;
    public float InitialSafeRadius { get; set; } = 900f;
    public float FinalSafeRadius { get; set; } = 50f;
    public double ShrinkStartSec { get; set; } = 15.0;
    public double ShrinkEndSec { get; set; } = 95.0;
    public double StormDeathWindowSec { get; set; } = 25.0;
    public float SpawnRingFraction { get; set; } = 0.85f;
    public int LootCount { get; set; } = 8;
    public int MineCount { get; set; } = 4;
    public float MineArmingDelaySec { get; set; } = 0f;
    public float MineFuseDelaySec { get; set; } = 0.75f;
    public float MineLifetimeSec { get; set; } = 120f;
    public float MineBlastRadius { get; set; } = 35f;
    public float MineDamage { get; set; } = 80f;
    public DamageType MineDamageType { get; set; } = DamageType.Thermal;
    public float MinObstacleClearance { get; set; } = 40f;
    public float StormBaseTempRateKPerSec { get; set; } = 35f;
    public string LoadoutName { get; set; } = null;
    public string[] SideLoadouts { get; set; } = null;
}

public sealed class BattleRoyaleStormRing
{
    private readonly BattleRoyaleOptions _options;

    public BattleRoyaleStormRing(BattleRoyaleOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public float GetSafeRadius(double timeSec)
    {
        if (timeSec <= _options.ShrinkStartSec)
            return _options.InitialSafeRadius;
        if (timeSec >= _options.ShrinkEndSec || _options.ShrinkEndSec <= _options.ShrinkStartSec)
            return _options.FinalSafeRadius;

        double t = (timeSec - _options.ShrinkStartSec) / (_options.ShrinkEndSec - _options.ShrinkStartSec);
        return (float)(_options.InitialSafeRadius + (_options.FinalSafeRadius - _options.InitialSafeRadius) * t);
    }

    public byte GetPhase(double timeSec)
    {
        if (timeSec < _options.ShrinkStartSec) return 0;
        if (timeSec < _options.ShrinkEndSec) return 1;
        return 2;
    }

    public bool IsStormActive(double timeSec) => timeSec >= _options.ShrinkStartSec;

    public EinheriZonePressure GetPressure(double timeSec, Ship ship)
    {
        if (ship == null) return EinheriZonePressure.None;

        float safeRadius = GetSafeRadius(timeSec);
        var safeCenter = new Vector3(0f, ship.LayerHeight, 0f);
        float2 pos = ship.Position.xz;
        float dist = length(pos);
        float signedDist = safeRadius - dist;

        float urgency;
        if (signedDist <= 0f)
        {
            urgency = 1f + Math.Min(1f, (-signedDist) / 100f);
        }
        else if (signedDist < 80f)
        {
            urgency = (80f - signedDist) / 80f * 0.75f;
        }
        else
        {
            urgency = 0f;
        }

        Vector3 escapeDir = dist > 1e-5f
            ? new Vector3(-pos.x / dist, 0f, -pos.y / dist)
            : new Vector3(0f, 0f, 1f);

        return new EinheriZonePressure(
            hasActiveZone: true,
            safeCenter: safeCenter,
            safeRadius: safeRadius,
            signedDistanceToEdge: signedDist,
            urgency: urgency,
            escapeDirection: escapeDir);
    }

    public void StepStormHeat(TacticalLeagueContext ctx, float dt)
    {
        double now = ctx.Zone.ExactTime;
        float safeRadius = GetSafeRadius(now);

        for (int s = 0; s < _options.SideCount; s++)
        {
            var ships = ctx.GetLivingSideShips(s);
            bool anyHeated = false;

            for (int i = 0; i < ships.Count; i++)
            {
                var ship = ships[i];
                float dist = length(ship.Position.xz);
                if (dist <= safeRadius)
                    continue;

                float outsideDist = dist - safeRadius;
                float flux = _options.StormBaseTempRateKPerSec * (1f + clamp(outsideDist / 250f, 0f, 1f));
                ctx.ClearLastAttacker(ship);
                anyHeated = true;

                if (ship.Parts == null) continue;
                for (int partIndex = 0; partIndex < ship.Parts.Length; partIndex++)
                {
                    var part = ship.Parts[partIndex];
                    if (part.Shape == null || part.InteriorCells == null) continue;
                    foreach (var coord in part.Shape.Coordinates)
                    {
                        if (!part.InteriorCells[coord])
                            ship.AddHeat(partIndex, coord, flux * dt, ignoreThermalMass: true);
                    }
                }
            }

            if (anyHeated)
                ctx.RecordStormTick(s);
        }
    }
}

public sealed class BattleRoyaleLeague : ITacticalLeague
{
    public BattleRoyaleOptions Options { get; }

    public string VerseId => "aetheria.tactical";
    public int Revision => 1;
    public string LeagueId => "derelict-scramble";
    public VerseRosterSpec Roster { get; }
    public double MaxSimSeconds => Options.MaxSimSeconds;
    public double FixedDt => Options.FixedDt;

    public BattleRoyaleLeague(BattleRoyaleOptions options = null)
    {
        Options = options ?? new BattleRoyaleOptions();
        if (Options.SideCount < 2 || Options.SideCount > 6)
            throw new ArgumentOutOfRangeException(nameof(options), "SideCount must be in [2, 6].");
        if (!double.IsFinite(Options.MaxSimSeconds) || Options.MaxSimSeconds <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSimSeconds must be finite and > 0.");
        if (!double.IsFinite(Options.FixedDt) || Options.FixedDt <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(options), "FixedDt must be finite and > 0.");
        if (!float.IsFinite(Options.InitialSafeRadius) || Options.InitialSafeRadius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(options), "InitialSafeRadius must be > 0.");
        if (!float.IsFinite(Options.FinalSafeRadius) || Options.FinalSafeRadius <= 0f || Options.FinalSafeRadius > Options.InitialSafeRadius)
            throw new ArgumentOutOfRangeException(nameof(options), "FinalSafeRadius must be in (0, InitialSafeRadius].");

        Roster = VerseRosterSpec.Symmetric(Options.SideCount, 1, "scavenger");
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

    public ITacticalObjective CreateObjective() => new BattleRoyaleObjective(Options);

    private sealed class BattleRoyaleObjective : ITacticalObjective
    {
        private readonly BattleRoyaleOptions _options;
        private readonly BattleRoyaleStormRing _stormRing;
        private double _lastTime;
        private bool _isCompleted;
        private int _winnerSideId = -1;

        public bool IsCompleted => _isCompleted;
        public int WinnerSideId => _winnerSideId;

        public BattleRoyaleObjective(BattleRoyaleOptions options)
        {
            _options = options;
            _stormRing = new BattleRoyaleStormRing(options);
        }

        public void Stage(TacticalLeagueContext ctx)
        {
            _lastTime = ctx.Zone.ExactTime;

            uint rngSeed = ctx.ArenaSeed ^ 0x42524F59u;
            if (rngSeed == 0u) rngSeed = 1u;
            var rng = new CultMath.Random(rngSeed);

            var scratch = new List<TargetCandidate>();
            var shipPositions = new List<float2>(_options.SideCount);
            var ships = new Ship[_options.SideCount];

            float baseAngle = rng.NextFloat(0f, 2f * PI);
            float ringRadius = _options.InitialSafeRadius * _options.SpawnRingFraction;

            for (int s = 0; s < _options.SideCount; s++)
            {
                float slotAngle = baseAngle + (2f * PI * s) / _options.SideCount;
                float2 spawnPos = float2(cos(slotAngle), sin(slotAngle)) * ringRadius;

                const int maxRetries = 64;
                for (int attempt = 0; attempt < maxRetries; attempt++)
                {
                    float jitterAngle = slotAngle + rng.NextFloat(-0.18f, 0.18f);
                    float jitterRadius = ringRadius * rng.NextFloat(0.88f, 1.05f);
                    if (attempt > 16)
                        jitterRadius = _options.InitialSafeRadius * rng.NextFloat(0.35f, 0.90f);

                    float2 candidate = float2(cos(jitterAngle), sin(jitterAngle)) * jitterRadius;
                    if (IsClear(ctx.Zone, candidate, _options.MinObstacleClearance, scratch, shipPositions, _options.MinObstacleClearance))
                    {
                        spawnPos = candidate;
                        break;
                    }
                }

                shipPositions.Add(spawnPos);
                float2 facing = lengthsq(spawnPos) > 1e-6f ? normalize(-spawnPos) : new float2(0f, 1f);
                string sideLoadout = (_options.SideLoadouts != null && s < _options.SideLoadouts.Length ? _options.SideLoadouts[s] : null) ?? _options.LoadoutName;
                var ship = ctx.SpawnShip(sideLoadout, spawnPos, facing);
                ships[s] = ship;
                ctx.RegisterSideShip(s, ship);
            }

            for (int a = 0; a < _options.SideCount; a++)
            {
                for (int b = 0; b < _options.SideCount; b++)
                {
                    if (a != b)
                        ships[a].SetIff(ships[b], true);
                }
            }

            ScatterLoot(ctx, ref rng, scratch);
            LayNeutralMines(ctx, ref rng, scratch, shipPositions);
        }

        public void AfterStep(TacticalLeagueContext ctx, float dt)
        {
            _lastTime = ctx.Zone.ExactTime;
            _stormRing.StepStormHeat(ctx, dt);

            if (_isCompleted) return;

            int livingSides = 0;
            int lastLivingSide = -1;
            for (int s = 0; s < _options.SideCount; s++)
            {
                if (ctx.GetLivingUnitCount(s) > 0)
                {
                    livingSides++;
                    lastLivingSide = s;
                }
            }

            if (livingSides <= 1)
            {
                _isCompleted = true;
                _winnerSideId = livingSides == 1 ? lastLivingSide : -1;
            }
        }

        public EinheriZonePressure GetZonePressure(int sideId, Ship ship) =>
            _stormRing.GetPressure(_lastTime, ship);

        public void WriteDigest(BinaryWriter writer)
        {
            writer.Write(_stormRing.GetSafeRadius(_lastTime));
            writer.Write(_stormRing.GetPhase(_lastTime));
            writer.Write(_stormRing.IsStormActive(_lastTime));
        }

        public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics) =>
            TacticalPlacementHelper.RankSides(sideMetrics);

        private void ScatterLoot(TacticalLeagueContext ctx, ref CultMath.Random rng, List<TargetCandidate> scratch)
        {
            if (_options.LootCount <= 0) return;

            var vapourData = ctx.Cache.GetAll<ConsumableItemData>()
                .Where(c => c.Behaviors != null && c.Behaviors.Any(b => b is VapourDumpData))
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .FirstOrDefault();

            var missilesData = ctx.Cache.GetAll<SimpleCommodityData>()
                .Where(c => string.Equals(c.Name, "Missiles", StringComparison.Ordinal) ||
                            string.Equals(c.Name, "Ammo", StringComparison.Ordinal))
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .FirstOrDefault();

            var salvageData = ctx.Cache.GetAll<SimpleCommodityData>()
                .Where(c => !string.Equals(c.Name, "Missiles", StringComparison.Ordinal) &&
                            !string.Equals(c.Name, "Ammo", StringComparison.Ordinal) &&
                            !string.Equals(c.Name, "Mines", StringComparison.Ordinal))
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .FirstOrDefault();

            float scatterMaxRadius = _options.InitialSafeRadius * 0.78f;

            for (int i = 0; i < _options.LootCount; i++)
            {
                ItemInstance instance = CreateLootItem(ctx, i, vapourData, missilesData, salvageData);
                if (instance == null) continue;

                float2 pos = SampleClearedPosition(ctx.Zone, ref rng, scatterMaxRadius, _options.MinObstacleClearance, scratch, null, 0f);
                var floating = ctx.Zone.Release(instance, pos, float2.zero);
                floating.Lifetime = (float)_options.MaxSimSeconds;
            }
        }

        private static ItemInstance CreateLootItem(
            TacticalLeagueContext ctx,
            int index,
            ConsumableItemData vapourData,
            SimpleCommodityData missilesData,
            SimpleCommodityData salvageData)
        {
            int slot = index % 3;
            if (slot == 0 && vapourData != null)
            {
                int lot = ctx.ItemManager.CreateLot(vapourData, default, DemoTerminus.StarterQuality);
                return ctx.ItemManager.CreateInstance(lot);
            }
            if (slot == 1 && missilesData != null)
            {
                return new SimpleCommodity
                {
                    Data = ctx.Cache.RefOf<ItemData>(missilesData),
                    Quantity = 5
                };
            }
            if (salvageData != null)
            {
                return new SimpleCommodity
                {
                    Data = ctx.Cache.RefOf<ItemData>(salvageData),
                    Quantity = 3
                };
            }
            if (missilesData != null)
            {
                return new SimpleCommodity
                {
                    Data = ctx.Cache.RefOf<ItemData>(missilesData),
                    Quantity = 5
                };
            }
            if (vapourData != null)
            {
                int lot = ctx.ItemManager.CreateLot(vapourData, default, DemoTerminus.StarterQuality);
                return ctx.ItemManager.CreateInstance(lot);
            }
            return null;
        }

        private void LayNeutralMines(
            TacticalLeagueContext ctx,
            ref CultMath.Random rng,
            List<TargetCandidate> scratch,
            IReadOnlyList<float2> shipPositions)
        {
            if (_options.MineCount <= 0) return;

            float mineRingMax = _options.InitialSafeRadius * 0.60f;
            float shipClearance = _options.MineBlastRadius + _options.MinObstacleClearance;
            var minePositions = new List<float2>(_options.MineCount);

            for (int i = 0; i < _options.MineCount; i++)
            {
                float2 pos = SampleClearedPosition(ctx.Zone, ref rng, mineRingMax, _options.MinObstacleClearance, scratch, shipPositions, shipClearance, minePositions, 30f);
                minePositions.Add(pos);

                var mine = new Mine
                {
                    Id = ctx.Zone.NextBodyId(),
                    Body = new KinematicBody
                    {
                        Position = pos,
                        Velocity = float2.zero,
                        Drift = float2.zero
                    },
                    ArmingDelay = _options.MineArmingDelaySec,
                    FuseDelay = _options.MineFuseDelaySec,
                    Lifetime = _options.MineLifetimeSec,
                    BlastRadius = _options.MineBlastRadius,
                    Damage = _options.MineDamage,
                    DamageType = _options.MineDamageType,
                    Layer = null,
                    LayerFaction = null
                };
                ctx.Zone.Lay(mine);
            }
        }

        private static float2 SampleClearedPosition(
            Zone zone,
            ref CultMath.Random rng,
            float maxRadius,
            float obstacleClearance,
            List<TargetCandidate> scratch,
            IReadOnlyList<float2> avoidA,
            float avoidAClearance,
            IReadOnlyList<float2> avoidB = null,
            float avoidBClearance = 0f)
        {
            float2 fallback = float2.zero;
            const int maxRetries = 64;
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                float angle = rng.NextFloat(0f, 2f * PI);
                float r = sqrt(rng.NextFloat(0.02f, 1f)) * maxRadius;
                float2 candidate = float2(cos(angle), sin(angle)) * r;
                if (attempt == 0) fallback = candidate;

                if (IsClear(zone, candidate, obstacleClearance, scratch, avoidA, avoidAClearance, avoidB, avoidBClearance))
                    return candidate;
            }
            return fallback;
        }

        private static bool IsClear(
            Zone zone,
            float2 pos,
            float minClearance,
            List<TargetCandidate> scratch,
            IReadOnlyList<float2> avoidA,
            float avoidAClearance,
            IReadOnlyList<float2> avoidB = null,
            float avoidBClearance = 0f)
        {
            foreach (var planet in zone.PlanetInstances.Values)
            {
                if (length(pos - planet.Orbit.Position) < planet.BodyRadius + minClearance)
                    return false;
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
                        return false;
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
                    return false;
            }

            if (avoidA != null && avoidAClearance > 0f)
            {
                for (int i = 0; i < avoidA.Count; i++)
                {
                    if (length(pos - avoidA[i]) < avoidAClearance)
                        return false;
                }
            }

            if (avoidB != null && avoidBClearance > 0f)
            {
                for (int i = 0; i < avoidB.Count; i++)
                {
                    if (length(pos - avoidB[i]) < avoidBClearance)
                        return false;
                }
            }

            return true;
        }
    }
}
