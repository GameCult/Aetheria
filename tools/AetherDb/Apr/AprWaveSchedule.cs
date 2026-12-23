using System;
using System.Collections.Generic;
using GameCult.Caching;
using GameCult.Einherjar;

public enum AprMatchStatus : byte
{
    InProgress = 0,
    Victory = 1,
    Defeat = 2
}

public enum AprEndReason : byte
{
    None = 0,
    AllWavesCleared = 1,
    HomeStationDestroyed = 2
}

public sealed class AprWaveDefinition
{
    public string FormationId { get; }
    public int SquadCount { get; }
    public double SpawnTimeSec { get; }

    public AprWaveDefinition(string formationId, int squadCount, double spawnTimeSec)
    {
        if (string.IsNullOrWhiteSpace(formationId))
        {
            throw new ArgumentException("FormationId cannot be null or whitespace.", nameof(formationId));
        }

        if (Formations.ById(formationId) == null)
        {
            throw new ArgumentException($"Unknown formation '{formationId}'.", nameof(formationId));
        }

        if (squadCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(squadCount), squadCount, "SquadCount must be >= 1.");
        }

        if (!double.IsFinite(spawnTimeSec) || spawnTimeSec < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(spawnTimeSec), spawnTimeSec, "SpawnTimeSec must be finite and >= 0.");
        }

        FormationId = formationId;
        SquadCount = squadCount;
        SpawnTimeSec = spawnTimeSec;
    }
}

public sealed class AprWaveSchedule
{
    public IReadOnlyList<AprWaveDefinition> Waves { get; }

    public AprWaveSchedule(IReadOnlyList<AprWaveDefinition> waves)
    {
        if (waves == null)
        {
            throw new ArgumentNullException(nameof(waves));
        }

        if (waves.Count == 0)
        {
            throw new ArgumentException("WaveSchedule must contain at least one wave.", nameof(waves));
        }

        var copy = new AprWaveDefinition[waves.Count];
        double prevTime = -1.0;
        for (int i = 0; i < waves.Count; i++)
        {
            AprWaveDefinition wave = waves[i] ?? throw new ArgumentException($"Wave at index {i} cannot be null.", nameof(waves));
            if (wave.SpawnTimeSec < prevTime)
            {
                throw new ArgumentException(
                    $"Waves must be sorted by SpawnTimeSec ascending (index {i}: {wave.SpawnTimeSec} < {prevTime}).",
                    nameof(waves));
            }

            copy[i] = wave;
            prevTime = wave.SpawnTimeSec;
        }

        Waves = Array.AsReadOnly(copy);
    }

    public static AprWaveSchedule Default => new AprWaveSchedule(new[]
    {
        new AprWaveDefinition("zhestokost-pair", squadCount: 1, spawnTimeSec: 15.0),
        new AprWaveDefinition("zhestokost-pair", squadCount: 2, spawnTimeSec: 75.0),
        new AprWaveDefinition("zhestokost-pair", squadCount: 3, spawnTimeSec: 135.0)
    });
}

public readonly struct AprWaveSnapshot : IEquatable<AprWaveSnapshot>
{
    public AprMatchStatus Status { get; }
    public AprEndReason EndReason { get; }
    public int CurrentWave { get; }
    public int TotalWaves { get; }
    public double? NextWaveAtSec { get; }
    public int LivingAttackers { get; }
    public double HomeStationHpRatio { get; }

    public AprWaveSnapshot(
        AprMatchStatus status,
        AprEndReason endReason,
        int currentWave,
        int totalWaves,
        double? nextWaveAtSec,
        int livingAttackers,
        double homeStationHpRatio)
    {
        Status = status;
        EndReason = endReason;
        CurrentWave = currentWave;
        TotalWaves = totalWaves;
        NextWaveAtSec = nextWaveAtSec;
        LivingAttackers = livingAttackers;
        HomeStationHpRatio = homeStationHpRatio;
    }

    public bool Equals(AprWaveSnapshot other)
    {
        return Status == other.Status &&
               EndReason == other.EndReason &&
               CurrentWave == other.CurrentWave &&
               TotalWaves == other.TotalWaves &&
               Nullable.Equals(NextWaveAtSec, other.NextWaveAtSec) &&
               LivingAttackers == other.LivingAttackers &&
               HomeStationHpRatio.Equals(other.HomeStationHpRatio);
    }

    public override bool Equals(object obj) => obj is AprWaveSnapshot other && Equals(other);

    public override int GetHashCode()
    {
        return HashCode.Combine(
            Status,
            EndReason,
            CurrentWave,
            TotalWaves,
            NextWaveAtSec,
            LivingAttackers,
            HomeStationHpRatio);
    }
}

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
