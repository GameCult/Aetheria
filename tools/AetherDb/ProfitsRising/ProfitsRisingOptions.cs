using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using CultMath;
using GameCult.Caching;

public enum ProfitsRisingSeatRole : byte
{
    Strategic = 0,
    Tactical = 1
}

public sealed class ProfitsRisingSeatSpec
{
    private static readonly Regex ValidSeatIdRegex = new Regex("^[A-Za-z0-9_-]{1,32}$", RegexOptions.CultureInvariant);

    public string SeatId { get; }
    public int TeamId { get; }
    public ProfitsRisingSeatRole Role { get; }
    public int UnitIndex { get; }

    public ProfitsRisingSeatSpec(string seatId, int teamId, ProfitsRisingSeatRole role, int unitIndex = 0)
    {
        if (string.IsNullOrWhiteSpace(seatId) || !ValidSeatIdRegex.IsMatch(seatId))
            throw new ArgumentException($"SeatId '{seatId}' must match ^[A-Za-z0-9_-]{{1,32}}$.", nameof(seatId));
        if (teamId < 0)
            throw new ArgumentOutOfRangeException(nameof(teamId), teamId, "TeamId must be >= 0.");
        if (!Enum.IsDefined(typeof(ProfitsRisingSeatRole), role))
            throw new ArgumentOutOfRangeException(nameof(role), role, "Invalid ProfitsRisingSeatRole.");
        if (unitIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(unitIndex), unitIndex, "UnitIndex must be >= 0.");

        SeatId = seatId;
        TeamId = teamId;
        Role = role;
        UnitIndex = unitIndex;
    }
}

[Flags]
public enum StrategicAlertMask : uint
{
    None = 0,
    StationUnderAttack = 1u << 0,
    ShipDestroyed = 1u << 1,
    ConvoyRaided = 1u << 2,
    ShortageCritical = 1u << 3,
    EconomyTick = 1u << 4,
    Default = StationUnderAttack | ShipDestroyed | ConvoyRaided | ShortageCritical
}

public sealed class StrategicDirective
{
    public long DirectiveId { get; }
    public string Kind { get; }
    public int? TargetZoneIndex { get; }
    public string TargetStationId { get; }
    public string TargetShipId { get; }
    public float2? TargetPosition { get; }
    public string Note { get; }
    public double IssuedAtSimTime { get; }

    public StrategicDirective(
        long directiveId,
        string kind,
        int? targetZoneIndex,
        string targetStationId,
        string targetShipId,
        float2? targetPosition,
        string note,
        double issuedAtSimTime)
    {
        if (directiveId <= 0)
            throw new ArgumentOutOfRangeException(nameof(directiveId), directiveId, "DirectiveId must be > 0.");
        if (string.IsNullOrWhiteSpace(kind))
            throw new ArgumentException("Directive kind cannot be empty.", nameof(kind));
        if (!double.IsFinite(issuedAtSimTime) || issuedAtSimTime < 0.0)
            throw new ArgumentOutOfRangeException(nameof(issuedAtSimTime), issuedAtSimTime, "IssuedAtSimTime must be finite and >= 0.");

        DirectiveId = directiveId;
        Kind = kind.Trim();
        TargetZoneIndex = targetZoneIndex;
        TargetStationId = string.IsNullOrWhiteSpace(targetStationId) ? null : targetStationId.Trim();
        TargetShipId = string.IsNullOrWhiteSpace(targetShipId) ? null : targetShipId.Trim();
        TargetPosition = targetPosition;
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        IssuedAtSimTime = issuedAtSimTime;
    }
}

public sealed class ProfitsRisingHostOptions
{
    public const string DefaultScenarioId = "demo-terminus";
    public const int DefaultTeamCount = 2;
    public const string DefaultAiStrategicKind = "passive";
    public const double DefaultMaxSimSeconds = AetheriaStrategicHost.DefaultMaxSimSeconds;

    public int Seed { get; }
    public string ScenarioId { get; }
    public int TeamCount { get; }
    public IReadOnlyList<ProfitsRisingSeatSpec> SeatSpecs { get; }
    public string AiStrategicKind { get; }
    public WarmZonePolicy WarmZonePolicy { get; }
    public double MaxSimSeconds { get; }
    public IReadOnlyDictionary<CultRecordKey, BuildBill> FallbackBuildBills { get; }

    public ProfitsRisingHostOptions(
        int seed,
        IReadOnlyList<ProfitsRisingSeatSpec> seatSpecs,
        string scenarioId = DefaultScenarioId,
        int teamCount = DefaultTeamCount,
        string aiStrategicKind = DefaultAiStrategicKind,
        WarmZonePolicy warmZonePolicy = null,
        double maxSimSeconds = DefaultMaxSimSeconds,
        IReadOnlyDictionary<CultRecordKey, BuildBill> fallbackBuildBills = null)
    {
        if (string.IsNullOrWhiteSpace(scenarioId))
            throw new ArgumentException("ScenarioId cannot be null or whitespace.", nameof(scenarioId));
        if (teamCount < 1 || teamCount > 6)
            throw new ArgumentOutOfRangeException(nameof(teamCount), teamCount, "TeamCount must be in [1, 6].");
        if (seatSpecs == null || seatSpecs.Count == 0)
            throw new ArgumentException("At least one seat must be specified.", nameof(seatSpecs));
        if (string.IsNullOrWhiteSpace(aiStrategicKind))
            throw new ArgumentException("AiStrategicKind cannot be null or whitespace.", nameof(aiStrategicKind));
        string normalizedAi = aiStrategicKind.Trim().ToLowerInvariant();
        if (normalizedAi != "passive" && normalizedAi != "quartermaster" && normalizedAi != "scheme")
            throw new ArgumentException($"Unsupported AiStrategicKind '{aiStrategicKind}'. Expected 'passive', 'quartermaster', or 'scheme'.", nameof(aiStrategicKind));
        if (!double.IsFinite(maxSimSeconds) || maxSimSeconds < RegionClock.Span)
            throw new ArgumentOutOfRangeException(nameof(maxSimSeconds), maxSimSeconds, $"MaxSimSeconds must be finite and >= {RegionClock.Span}.");

        var seenSeatIds = new HashSet<string>(StringComparer.Ordinal);
        var strategicByTeam = new HashSet<int>();
        var copy = new ProfitsRisingSeatSpec[seatSpecs.Count];
        for (int i = 0; i < seatSpecs.Count; i++)
        {
            ProfitsRisingSeatSpec spec = seatSpecs[i] ?? throw new ArgumentException($"SeatSpec at index {i} is null.", nameof(seatSpecs));
            if (spec.TeamId < 0 || spec.TeamId >= teamCount)
                throw new ArgumentOutOfRangeException(nameof(seatSpecs), spec.TeamId, $"Seat '{spec.SeatId}' TeamId {spec.TeamId} must be in [0, {teamCount - 1}].");
            if (!seenSeatIds.Add(spec.SeatId))
                throw new ArgumentException($"Duplicate SeatId '{spec.SeatId}'.", nameof(seatSpecs));
            if (spec.Role == ProfitsRisingSeatRole.Strategic && !strategicByTeam.Add(spec.TeamId))
                throw new ArgumentException($"Team {spec.TeamId} cannot have more than one Strategic seat.", nameof(seatSpecs));
            copy[i] = spec;
        }

        Seed = seed;
        ScenarioId = scenarioId.Trim();
        TeamCount = teamCount;
        SeatSpecs = Array.AsReadOnly(copy);
        AiStrategicKind = normalizedAi;
        WarmZonePolicy = warmZonePolicy ?? WarmZonePolicy.Default;
        MaxSimSeconds = maxSimSeconds;
        FallbackBuildBills = fallbackBuildBills;
    }
}
