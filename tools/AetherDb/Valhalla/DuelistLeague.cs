using System;
using System.Collections.Generic;
using System.IO;
using CultMath;
using GameCult.Einherjar;
using GameCult.Valhalla;
using static CultMath.math;
using float2 = CultMath.float2;

public sealed class DuelistOptions
{
    public double MaxSimSeconds { get; set; } = 90.0;
    public double FixedDt { get; set; } = SimClock.GameStep;
    public float BaseSeparation { get; set; } = 220f;
    public float MinObstacleClearance { get; set; } = 40f;
    public string LoadoutName { get; set; } = null;
    public string[] SideLoadouts { get; set; } = null;
}

public sealed class DuelistLeague : ITacticalLeague
{
    public DuelistOptions Options { get; }

    public string VerseId => "aetheria.tactical";
    public int Revision => 1;
    public string LeagueId => "duelist-1v1";
    public VerseRosterSpec Roster { get; } = VerseRosterSpec.Symmetric(2, 1, "duelist");
    public double MaxSimSeconds => Options.MaxSimSeconds;
    public double FixedDt => Options.FixedDt;

    public DuelistLeague(DuelistOptions options = null)
    {
        Options = options ?? new DuelistOptions();
        if (!double.IsFinite(Options.MaxSimSeconds) || Options.MaxSimSeconds <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSimSeconds must be finite and > 0.");
        if (!double.IsFinite(Options.FixedDt) || Options.FixedDt <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(options), "FixedDt must be finite and > 0.");
        if (!float.IsFinite(Options.BaseSeparation) || Options.BaseSeparation <= 10f)
            throw new ArgumentOutOfRangeException(nameof(options), "BaseSeparation must be > 10.");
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

    public ITacticalObjective CreateObjective() => new DuelistObjective(Options);

    private sealed class DuelistObjective : ITacticalObjective
    {
        private readonly DuelistOptions _options;
        private bool _isCompleted;
        private int _winnerSideId = -1;

        public bool IsCompleted => _isCompleted;
        public int WinnerSideId => _winnerSideId;

        public DuelistObjective(DuelistOptions options) => _options = options;

        public void Stage(TacticalLeagueContext ctx)
        {
            uint rngSeed = ctx.ArenaSeed ^ 0x4455454Cu;
            if (rngSeed == 0u) rngSeed = 1u;
            var rng = new CultMath.Random(rngSeed);

            var targetScratch = new List<TargetCandidate>();
            float2 pos0 = default;
            float2 pos1 = default;
            float2 facing0 = new float2(1f, 0f);
            float2 facing1 = new float2(-1f, 0f);

            const int maxAttempts = 64;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                float angle = rng.NextFloat(0f, 2f * PI);
                float halfDist = _options.BaseSeparation * 0.5f * rng.NextFloat(0.85f, 1.15f);
                float2 axis = float2(cos(angle), sin(angle));
                float2 centerOffset = attempt == 0
                    ? float2.zero
                    : rng.NextFloat(0f, 220f) * float2(cos(rng.NextFloat(0f, 2f * PI)), sin(rng.NextFloat(0f, 2f * PI)));

                float2 c0 = centerOffset - axis * halfDist;
                float2 c1 = centerOffset + axis * halfDist;
                if (IsClear(ctx.Zone, c0, _options.MinObstacleClearance, targetScratch) &&
                    IsClear(ctx.Zone, c1, _options.MinObstacleClearance, targetScratch))
                {
                    pos0 = c0;
                    pos1 = c1;
                    facing0 = normalize(pos1 - pos0);
                    facing1 = -facing0;
                    break;
                }

                if (attempt == maxAttempts - 1)
                {
                    pos0 = c0;
                    pos1 = c1;
                    facing0 = normalize(pos1 - pos0);
                    facing1 = -facing0;
                }
            }

            string loadout0 = (_options.SideLoadouts != null && _options.SideLoadouts.Length > 0 ? _options.SideLoadouts[0] : null) ?? _options.LoadoutName;
            string loadout1 = (_options.SideLoadouts != null && _options.SideLoadouts.Length > 1 ? _options.SideLoadouts[1] : null) ?? _options.LoadoutName;
            var ship0 = ctx.SpawnShip(loadout0, pos0, facing0);
            var ship1 = ctx.SpawnShip(loadout1, pos1, facing1);

            ctx.RegisterSideShip(0, ship0);
            ctx.RegisterSideShip(1, ship1);

            ship0.SetIff(ship1, true);
            ship1.SetIff(ship0, true);
        }

        public void AfterStep(TacticalLeagueContext ctx, float dt)
        {
            if (_isCompleted) return;

            bool alive0 = ctx.GetLivingUnitCount(0) > 0;
            bool alive1 = ctx.GetLivingUnitCount(1) > 0;
            if (!alive0 && !alive1)
            {
                _isCompleted = true;
                _winnerSideId = -1;
            }
            else if (alive0 && !alive1)
            {
                _isCompleted = true;
                _winnerSideId = 0;
            }
            else if (alive1 && !alive0)
            {
                _isCompleted = true;
                _winnerSideId = 1;
            }
        }

        public EinheriZonePressure GetZonePressure(int sideId, Ship ship) => EinheriZonePressure.None;

        public void WriteDigest(BinaryWriter writer)
        {
            writer.Write(_isCompleted);
            writer.Write(_winnerSideId);
        }

        public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics) =>
            TacticalPlacementHelper.RankSides(sideMetrics);

        private static bool IsClear(Zone zone, float2 pos, float minClearance, List<TargetCandidate> scratch)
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

            return true;
        }
    }
}
