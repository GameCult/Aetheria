using System;
using System.Collections.Generic;
using System.IO;
using CultMath;
using GameCult.Einherjar;
using GameCult.Valhalla;
using static CultMath.math;
using float2 = CultMath.float2;
using Vector3 = System.Numerics.Vector3;

public enum EscortOutcome : byte
{
    InProgress = 0,
    ConvoyReachedExtraction = 1,
    ConvoyDestroyed = 2,
    AllRaidersEliminated = 3
}

public sealed class EscortOptions
{
    public int DefenderShipCount { get; set; } = 1;
    public int RaiderShipCount { get; set; } = 1;
    public int ConvoyCount { get; set; } = 1;
    public int RequiredExtractedCount { get; set; } = 1;
    public float RouteLength { get; set; } = 1500f;
    public float ExtractionRadius { get; set; } = 55f;
    public float ConvoySpeedScale { get; set; } = 0.25f;
    public bool ConvoyArmed { get; set; } = false;
    public float ConvoyFormationSpacing { get; set; } = 45f;
    public float DefenderEscortOffset { get; set; } = 45f;
    public float RaiderInterceptDistance { get; set; } = 120f;
    public float DefenderLeashRadius { get; set; } = 180f;
    public double TimeoutProgressThreshold { get; set; } = 0.5;
    public float MinObstacleClearance { get; set; } = 40f;
    public double MaxSimSeconds { get; set; } = 120.0;
    public double FixedDt { get; set; } = SimClock.GameStep;
    public float? ConvoyHullDurabilityOverride { get; set; } = null;
    public string LoadoutName { get; set; } = null;
    public string DefenderLoadoutName { get; set; } = null;
    public string RaiderLoadoutName { get; set; } = null;
    public string ConvoyLoadoutName { get; set; } = null;
}

public sealed class ConvoyAutopilotDriver : IZoneSideDriver
{
    private const float ThrustDeltaThreshold = 0.1f;

    private readonly Zone _zone;
    private readonly float2 _extractionXz;
    private readonly float _speedScale;
    private readonly List<Ship> _ships = new List<Ship>();

    public object SideKey { get; }
    public bool IsEmpty => _ships.Count == 0;

    public ConvoyAutopilotDriver(Zone zone, object sideKey, float2 extractionXz, float speedScale)
    {
        _zone = zone ?? throw new ArgumentNullException(nameof(zone));
        SideKey = sideKey ?? throw new ArgumentNullException(nameof(sideKey));
        _extractionXz = extractionXz;
        _speedScale = clamp(float.IsFinite(speedScale) ? speedScale : 0.25f, 0.01f, 1f);
    }

    public void AddShip(Ship ship)
    {
        if (ship != null && !_ships.Contains(ship))
            _ships.Add(ship);
    }

    public void Step(float deltaTime)
    {
        for (int i = 0; i < _ships.Count; i++)
        {
            var ship = _ships[i];
            if (!_zone.Entities.Contains(ship))
                continue;

            float topSpeed = Agent.TopSpeedOf(ship) * _speedScale;
            float2 desiredVelocity = OrbitalNavigation.DesiredVelocity(
                ship,
                _extractionXz,
                float2.zero,
                topSpeed,
                matchTargetVelocity: false);

            float2 deltaV = desiredVelocity - ship.Velocity;
            float deltaVMag = length(deltaV);

            if (deltaVMag <= ThrustDeltaThreshold)
            {
                ship.Command.Movement = float2.zero;
                float2 toExit = _extractionXz - ship.Position.xz;
                ship.Command.Turn = lengthsq(toExit) > 1e-4f
                    ? TurnCommand.Toward(toExit)
                    : TurnCommand.OfRate(0f);
            }
            else
            {
                float2 deltaDir = deltaV / deltaVMag;
                float2 forward = lengthsq(ship.Direction) > 1e-8f ? normalize(ship.Direction) : new float2(0f, 1f);
                float2 right = forward.Rotate(ItemRotation.Clockwise);
                ship.Command.Movement = new float2(dot(right, deltaDir), dot(forward, deltaDir));
                ship.Command.Turn = TurnCommand.Toward(deltaDir);
            }

            ship.Command.Tractor = 0f;
            foreach (var weapon in ship.Weapons)
                ship.Command.Release(weapon);
        }
    }

    public void OnShipRemoved(Ship ship) => _ships.Remove(ship);
}

public sealed class EscortLeague : ITacticalLeague
{
    public EscortOptions Options { get; }

    public string VerseId => "aetheria.tactical";
    public int Revision => 1;
    public string LeagueId => "escort-convoy";
    public VerseRosterSpec Roster { get; }
    public double MaxSimSeconds => Options.MaxSimSeconds;
    public double FixedDt => Options.FixedDt;

    public EscortLeague(EscortOptions options = null)
    {
        Options = options ?? new EscortOptions();
        if (Options.DefenderShipCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "DefenderShipCount must be >= 1.");
        if (Options.RaiderShipCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "RaiderShipCount must be >= 1.");
        if (Options.ConvoyCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "ConvoyCount must be >= 1.");
        if (Options.RequiredExtractedCount < 1 || Options.RequiredExtractedCount > Options.ConvoyCount)
            throw new ArgumentOutOfRangeException(nameof(options), "RequiredExtractedCount must be in [1, ConvoyCount].");
        if (!float.IsFinite(Options.ExtractionRadius) || Options.ExtractionRadius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(options), "ExtractionRadius must be finite and > 0.");
        if (!float.IsFinite(Options.RouteLength) || Options.RouteLength <= Options.ExtractionRadius)
            throw new ArgumentOutOfRangeException(nameof(options), "RouteLength must be finite and > ExtractionRadius.");
        if (!float.IsFinite(Options.ConvoySpeedScale) || Options.ConvoySpeedScale <= 0f || Options.ConvoySpeedScale > 1f)
            throw new ArgumentOutOfRangeException(nameof(options), "ConvoySpeedScale must be in (0, 1].");
        if (!float.IsFinite(Options.DefenderLeashRadius) || Options.DefenderLeashRadius <= 0f)
            throw new ArgumentOutOfRangeException(nameof(options), "DefenderLeashRadius must be finite and > 0.");
        if (!double.IsFinite(Options.TimeoutProgressThreshold) || Options.TimeoutProgressThreshold < 0.0 || Options.TimeoutProgressThreshold > 1.0)
            throw new ArgumentOutOfRangeException(nameof(options), "TimeoutProgressThreshold must be in [0, 1].");
        if (!double.IsFinite(Options.MaxSimSeconds) || Options.MaxSimSeconds <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSimSeconds must be finite and > 0.");
        if (!double.IsFinite(Options.FixedDt) || Options.FixedDt <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(options), "FixedDt must be finite and > 0.");
        if (Options.ConvoyHullDurabilityOverride.HasValue &&
            (!float.IsFinite(Options.ConvoyHullDurabilityOverride.Value) || Options.ConvoyHullDurabilityOverride.Value <= 0f))
            throw new ArgumentOutOfRangeException(nameof(options), "ConvoyHullDurabilityOverride must be finite and > 0.");

        Roster = VerseRosterSpec.Asymmetric(
            new SideSpec("defender", Options.DefenderShipCount),
            new SideSpec("raider", Options.RaiderShipCount));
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

    public ITacticalObjective CreateObjective() => new EscortObjective(Options);

    private sealed class EscortObjective : ITacticalObjective
    {
        private readonly EscortOptions _options;
        private readonly int _convoyCount;
        private readonly Ship[] _convoys;
        private readonly int[] _convoyOrdinals;
        private readonly bool[] _extracted;
        private readonly bool[] _destroyed;
        private readonly float[] _convoyMaxHull;
        private readonly double[] _convoyProgress;
        private readonly double[] _convoyHpRatio;
        private readonly float[] _convoyDistanceToExit;

        private ConvoyAutopilotDriver _convoyDriver;
        private float2 _originXz;
        private float2 _extractionXz;
        private int _extractedCount;
        private bool _isCompleted;
        private int _winnerSideId = -1;
        private EscortOutcome _outcome = EscortOutcome.InProgress;

        public bool IsCompleted => _isCompleted;
        public int WinnerSideId => _winnerSideId;

        public EscortObjective(EscortOptions options)
        {
            _options = options;
            _convoyCount = options.ConvoyCount;
            _convoys = new Ship[_convoyCount];
            _convoyOrdinals = new int[_convoyCount];
            _extracted = new bool[_convoyCount];
            _destroyed = new bool[_convoyCount];
            _convoyMaxHull = new float[_convoyCount];
            _convoyProgress = new double[_convoyCount];
            _convoyHpRatio = new double[_convoyCount];
            _convoyDistanceToExit = new float[_convoyCount];
        }

        private const float ShipClearanceMargin = 12f;

        public void Stage(TacticalLeagueContext ctx)
        {
            uint rngSeed = ctx.ArenaSeed ^ 0x45534354u;
            if (rngSeed == 0u) rngSeed = 1u;
            var rng = new CultMath.Random(rngSeed);
            var scratch = new List<TargetCandidate>();

            // Materialize the first convoy ship up front to derive spawn spacing and flank offsets
            // from the real hull contact radius instead of hardcoded magic distances.
            var firstConvoy = ctx.SpawnShip(_options.ConvoyLoadoutName, float2.zero, new float2(1f, 0f));
            float convoyRadius = Contacts.Radius(firstConvoy);
            float minShipClearance = convoyRadius * 2f + ShipClearanceMargin;
            float convoySpacing = max(_options.ConvoyFormationSpacing, minShipClearance);
            float convoyHalfSpan = (_convoyCount > 1)
                ? (_convoyCount - 1) * 0.5f * convoySpacing
                : 0f;
            float rank1FlankOffset = convoyHalfSpan + minShipClearance;

            float halfRoute = _options.RouteLength * 0.5f;
            float2 bestAxis = new float2(1f, 0f);

            const int maxRouteAttempts = 64;
            for (int attempt = 0; attempt < maxRouteAttempts; attempt++)
            {
                float angle = rng.NextFloat(0f, 2f * PI);
                float2 axis = float2(cos(angle), sin(angle));
                float2 perpAxis = float2(-axis.y, axis.x);
                float2 origin = -axis * halfRoute;
                float2 exit = axis * halfRoute;
                float2 defAnchorRight = origin + axis * _options.DefenderEscortOffset + perpAxis * rank1FlankOffset;
                float2 defAnchorLeft = origin + axis * _options.DefenderEscortOffset - perpAxis * rank1FlankOffset;
                float2 raidAnchor = origin + axis * _options.RaiderInterceptDistance;

                bool outerConvoysClear = _convoyCount <= 1 ||
                    (TacticalArenaClearance.IsClear(ctx.Zone, origin + perpAxis * convoyHalfSpan, _options.MinObstacleClearance, scratch) &&
                     TacticalArenaClearance.IsClear(ctx.Zone, origin - perpAxis * convoyHalfSpan, _options.MinObstacleClearance, scratch));

                if (outerConvoysClear &&
                    TacticalArenaClearance.IsClear(ctx.Zone, origin, _options.MinObstacleClearance, scratch) &&
                    TacticalArenaClearance.IsClear(ctx.Zone, exit, _options.MinObstacleClearance, scratch) &&
                    TacticalArenaClearance.IsClear(ctx.Zone, defAnchorRight, _options.MinObstacleClearance, scratch) &&
                    TacticalArenaClearance.IsClear(ctx.Zone, defAnchorLeft, _options.MinObstacleClearance, scratch) &&
                    TacticalArenaClearance.IsClear(ctx.Zone, raidAnchor, _options.MinObstacleClearance, scratch))
                {
                    bestAxis = axis;
                    break;
                }

                if (attempt == 0)
                    bestAxis = axis;
            }

            _originXz = -bestAxis * halfRoute;
            _extractionXz = bestAxis * halfRoute;
            float2 perp = float2(-bestAxis.y, bestAxis.x);

            var convoyFaction = new Faction
            {
                Name = "EscortConvoy",
                ShortName = "CV",
                Doctrine = FactionDoctrine.Default(ctx.ItemManager.GameplaySettings)
            };
            _convoyDriver = new ConvoyAutopilotDriver(ctx.Zone, convoyFaction, _extractionXz, _options.ConvoySpeedScale);

            var occupied = new List<float2>(_convoyCount + _options.DefenderShipCount + _options.RaiderShipCount);
            float2 normalizedAxis = lengthsq(bestAxis) > 1e-8f ? normalize(bestAxis) : new float2(0f, 1f);

            for (int i = 0; i < _convoyCount; i++)
            {
                float lateralOffset = (_convoyCount > 1)
                    ? (i - (_convoyCount - 1) * 0.5f) * convoySpacing
                    : 0f;
                float2 candidate = _originXz + perp * lateralOffset;
                if (!TacticalArenaClearance.IsClear(ctx.Zone, candidate, _options.MinObstacleClearance, scratch, occupied, minShipClearance))
                {
                    candidate = TacticalArenaClearance.SampleClearedPosition(
                        ctx.Zone,
                        ref rng,
                        maxRadius: max(30f, convoySpacing),
                        obstacleClearance: _options.MinObstacleClearance,
                        scratch: scratch,
                        avoidA: occupied,
                        avoidAClearance: minShipClearance,
                        center: candidate);
                }

                occupied.Add(candidate);
                Ship convoy;
                if (i == 0)
                {
                    convoy = firstConvoy;
                    convoy.Position = float3(candidate.x, 0f, candidate.y);
                    convoy.Direction = normalizedAxis;
                }
                else
                {
                    convoy = ctx.SpawnShip(_options.ConvoyLoadoutName, candidate, bestAxis);
                }
                if (_options.ConvoyHullDurabilityOverride.HasValue && convoy.Hull != null)
                    convoy.Hull.Durability = _options.ConvoyHullDurabilityOverride.Value;

                _convoyMaxHull[i] = convoy.Hull != null ? Math.Max(0f, convoy.Hull.Durability) : 0f;

                if (!_options.ConvoyArmed)
                {
                    foreach (var w in convoy.Weapons)
                    {
                        if (w.Item != null)
                            w.Item.Enabled.Value = false;
                    }
                }

                convoy.Faction = convoyFaction;
                ctx.Zone.Admit(convoy, piloted: false);
                ctx.RegisterObjectiveEntity(0, convoy);
                _convoyDriver.AddShip(convoy);
                ctx.Zone.ReplaceAgentWithDriver(convoy, _convoyDriver);

                _convoys[i] = convoy;
                _convoyOrdinals[i] = ctx.RegisterEntityOrdinal(convoy);
                _convoyHpRatio[i] = _convoyMaxHull[i] > 0f ? 1.0 : 0.0;
                float dist = length(_extractionXz - convoy.Position.xz);
                _convoyDistanceToExit[i] = dist;
                _convoyProgress[i] = Clamp01(1.0 - (double)dist / _options.RouteLength);
            }

            for (int a = 0; a < _convoyCount; a++)
            {
                for (int b = a + 1; b < _convoyCount; b++)
                {
                    _convoys[a].SetIff(_convoys[b], false);
                    _convoys[b].SetIff(_convoys[a], false);
                }
            }

            float placedConvoyMaxLat = float.NegativeInfinity;
            float placedConvoyMinLat = float.PositiveInfinity;
            for (int i = 0; i < _convoyCount; i++)
            {
                float lat = dot(_convoys[i].Position.xz - _originXz, perp);
                if (lat > placedConvoyMaxLat) placedConvoyMaxLat = lat;
                if (lat < placedConvoyMinLat) placedConvoyMinLat = lat;
            }

            var defenders = new Ship[_options.DefenderShipCount];
            float2 defenderBase = _originXz + bestAxis * _options.DefenderEscortOffset;
            for (int i = 0; i < _options.DefenderShipCount; i++)
            {
                var ship = ctx.SpawnShip(_options.DefenderLoadoutName ?? _options.LoadoutName, float2.zero, bestAxis);
                float defenderClearance = convoyRadius + Contacts.Radius(ship) + ShipClearanceMargin;
                int rank = (i / 2) + 1;
                float sign = (i % 2 == 0) ? 1f : -1f;
                float flankBaseLat = sign > 0f ? placedConvoyMaxLat : placedConvoyMinLat;
                float lateralOffset = flankBaseLat + sign * (rank * defenderClearance);
                float2 pos = defenderBase + perp * lateralOffset;
                bool isClear =
                    TacticalArenaClearance.IsClear(ctx.Zone, pos, _options.MinObstacleClearance, scratch, occupied, defenderClearance) &&
                    IsClearOfConvoyCorridors(pos, normalizedAxis, defenderClearance);
                if (!isClear)
                {
                    pos = SampleClearedDefenderPosition(
                        ctx.Zone,
                        ref rng,
                        center: pos,
                        baseRadius: max(30f, defenderClearance),
                        obstacleClearance: _options.MinObstacleClearance,
                        scratch: scratch,
                        occupied: occupied,
                        defenderClearance: defenderClearance,
                        normalizedAxis: normalizedAxis,
                        outwardPerp: perp * sign);
                }

                occupied.Add(pos);
                ship.Position = float3(pos.x, 0f, pos.y);
                ctx.RegisterSideShip(0, ship);
                defenders[i] = ship;
            }

            var raiders = new Ship[_options.RaiderShipCount];
            float2 raiderBase = _originXz + bestAxis * _options.RaiderInterceptDistance;
            for (int i = 0; i < _options.RaiderShipCount; i++)
            {
                var ship = ctx.SpawnShip(_options.RaiderLoadoutName ?? _options.LoadoutName, float2.zero, -bestAxis);
                float raiderClearance = Contacts.Radius(ship) * 2f + ShipClearanceMargin;
                float lateralOffset = (_options.RaiderShipCount > 1)
                    ? (i - (_options.RaiderShipCount - 1) * 0.5f) * raiderClearance
                    : 0f;
                float2 pos = raiderBase + perp * lateralOffset;
                if (!TacticalArenaClearance.IsClear(ctx.Zone, pos, _options.MinObstacleClearance, scratch, occupied, raiderClearance))
                {
                    pos = TacticalArenaClearance.SampleClearedPosition(
                        ctx.Zone,
                        ref rng,
                        maxRadius: max(30f, raiderClearance),
                        obstacleClearance: _options.MinObstacleClearance,
                        scratch: scratch,
                        avoidA: occupied,
                        avoidAClearance: raiderClearance,
                        center: pos);
                }

                occupied.Add(pos);
                float2 toConvoy = lengthsq(_originXz - pos) > 1e-6f ? normalize(_originXz - pos) : -bestAxis;
                ship.Position = float3(pos.x, 0f, pos.y);
                ship.Direction = toConvoy;
                ctx.RegisterSideShip(1, ship);
                raiders[i] = ship;
            }

            for (int d = 0; d < defenders.Length; d++)
            {
                for (int c = 0; c < _convoys.Length; c++)
                {
                    defenders[d].SetIff(_convoys[c], false);
                    _convoys[c].SetIff(defenders[d], false);
                }
                for (int r = 0; r < raiders.Length; r++)
                {
                    defenders[d].SetIff(raiders[r], true);
                    raiders[r].SetIff(defenders[d], true);
                }
            }

            for (int r = 0; r < raiders.Length; r++)
            {
                for (int c = 0; c < _convoys.Length; c++)
                {
                    raiders[r].SetIff(_convoys[c], true);
                    _convoys[c].SetIff(raiders[r], true);
                }
            }
        }

        private bool IsClearOfConvoyCorridors(float2 pos, float2 normalizedAxis, float clearance)
        {
            float corridorLength = max(_options.RouteLength, _options.DefenderEscortOffset + clearance * 4f);
            for (int c = 0; c < _convoyCount; c++)
            {
                float2 start = _convoys[c].Position.xz;
                float2 axisEnd = start + normalizedAxis * corridorLength;
                if (DistanceToSegment(pos, start, axisEnd) < clearance)
                    return false;
                if (DistanceToSegment(pos, start, _extractionXz) < clearance)
                    return false;
            }
            return true;
        }

        private float2 SampleClearedDefenderPosition(
            Zone zone,
            ref CultMath.Random rng,
            float2 center,
            float baseRadius,
            float obstacleClearance,
            List<TargetCandidate> scratch,
            IReadOnlyList<float2> occupied,
            float defenderClearance,
            float2 normalizedAxis,
            float2 outwardPerp)
        {
            float2 safeFallback = IsClearOfConvoyCorridors(center, normalizedAxis, defenderClearance)
                ? center
                : center + outwardPerp * defenderClearance;
            bool hasCorridorAndShipSafeFallback = false;

            const int retriesPerRing = 64;
            for (int ring = 0; ring < 2; ring++)
            {
                float2 ringCenter = ring == 0 ? center : center + outwardPerp * baseRadius;
                float maxRadius = ring == 0 ? baseRadius : baseRadius * 2.5f;

                for (int attempt = 0; attempt < retriesPerRing; attempt++)
                {
                    float angle = rng.NextFloat(0f, 2f * PI);
                    float r = sqrt(rng.NextFloat(0.02f, 1f)) * maxRadius;
                    float2 candidate = ringCenter + float2(cos(angle), sin(angle)) * r;

                    if (!IsClearOfConvoyCorridors(candidate, normalizedAxis, defenderClearance))
                        continue;

                    if (TacticalArenaClearance.IsClear(zone, candidate, obstacleClearance, scratch, occupied, defenderClearance))
                        return candidate;

                    if (!hasCorridorAndShipSafeFallback && IsClearOfOccupied(candidate, occupied, defenderClearance))
                    {
                        safeFallback = candidate;
                        hasCorridorAndShipSafeFallback = true;
                    }
                }
            }

            return safeFallback;
        }

        private static bool IsClearOfOccupied(float2 pos, IReadOnlyList<float2> occupied, float clearance)
        {
            for (int i = 0; i < occupied.Count; i++)
            {
                if (length(pos - occupied[i]) < clearance)
                    return false;
            }
            return true;
        }

        private static float DistanceToSegment(float2 p, float2 a, float2 b)
        {
            float2 ab = b - a;
            float lenSq = lengthsq(ab);
            if (lenSq <= 1e-8f)
                return length(p - a);
            float t = clamp(dot(p - a, ab) / lenSq, 0f, 1f);
            return length(p - (a + ab * t));
        }

        public void AfterStep(TacticalLeagueContext ctx, float dt)
        {
            int aliveConvoys = 0;

            for (int i = 0; i < _convoyCount; i++)
            {
                if (_extracted[i] || _destroyed[i])
                    continue;

                var convoy = _convoys[i];
                if (!ctx.Zone.Entities.Contains(convoy))
                {
                    _destroyed[i] = true;
                    _convoyHpRatio[i] = 0.0;
                    _convoyDistanceToExit[i] = _options.RouteLength;
                    _convoyProgress[i] = 0.0;
                    continue;
                }

                double hpRatio = (_convoyMaxHull[i] > 0f && convoy.Hull != null)
                    ? Clamp01((double)convoy.Hull.Durability / _convoyMaxHull[i])
                    : 0.0;
                _convoyHpRatio[i] = hpRatio;

                float dist = length(_extractionXz - convoy.Position.xz);
                if (dist <= _options.ExtractionRadius)
                {
                    _extracted[i] = true;
                    _extractedCount++;
                    _convoyDistanceToExit[i] = 0f;
                    _convoyProgress[i] = 1.0;
                    ctx.Zone.Remove(convoy);
                    convoy.Deactivate();
                }
                else
                {
                    aliveConvoys++;
                    _convoyDistanceToExit[i] = dist;
                    _convoyProgress[i] = Clamp01(1.0 - (double)dist / _options.RouteLength);
                }
            }

            if (_isCompleted)
                return;

            int raidersAlive = ctx.GetLivingUnitCount(1);
            if (_extractedCount >= _options.RequiredExtractedCount)
            {
                _isCompleted = true;
                _outcome = EscortOutcome.ConvoyReachedExtraction;
                _winnerSideId = 0;
            }
            else if (_extractedCount + aliveConvoys < _options.RequiredExtractedCount)
            {
                _isCompleted = true;
                _outcome = EscortOutcome.ConvoyDestroyed;
                _winnerSideId = 1;
            }
            else if (raidersAlive == 0)
            {
                _isCompleted = true;
                _outcome = EscortOutcome.AllRaidersEliminated;
                _winnerSideId = 0;
            }
        }

        public EinheriZonePressure GetZonePressure(int sideId, Ship ship)
        {
            if (sideId != 0 || ship == null)
                return EinheriZonePressure.None;

            Ship nearest = null;
            float bestDistSq = float.MaxValue;
            for (int i = 0; i < _convoyCount; i++)
            {
                if (_extracted[i] || _destroyed[i])
                    continue;
                var c = _convoys[i];
                if (c.Zone == null || !c.Zone.Entities.Contains(c))
                    continue;

                float dSq = lengthsq(c.Position.xz - ship.Position.xz);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    nearest = c;
                }
            }

            if (nearest == null)
                return EinheriZonePressure.None;

            var safeCenter = new Vector3(nearest.Position.x, ship.LayerHeight, nearest.Position.z);
            float2 delta = nearest.Position.xz - ship.Position.xz;
            float dist = length(delta);
            float safeRadius = _options.DefenderLeashRadius;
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
            writer.Write(_originXz.x);
            writer.Write(_originXz.y);
            writer.Write(_extractionXz.x);
            writer.Write(_extractionXz.y);
            writer.Write(_options.RouteLength);
            writer.Write(_options.ExtractionRadius);
            writer.Write(_convoyCount);
            for (int i = 0; i < _convoyCount; i++)
            {
                writer.Write(_convoyOrdinals[i]);
                writer.Write(_extracted[i]);
                writer.Write(_destroyed[i]);
                writer.Write(_convoyProgress[i]);
                writer.Write(_convoyHpRatio[i]);
                writer.Write(_convoyDistanceToExit[i]);
            }
        }

        public IReadOnlyList<int> ComputePlacements(IReadOnlyList<TacticalSideMetricsSnapshot> sideMetrics)
        {
            if (sideMetrics == null) throw new ArgumentNullException(nameof(sideMetrics));
            if (sideMetrics.Count != 2) throw new ArgumentException("Escort requires exactly 2 sides.", nameof(sideMetrics));

            bool f0 = sideMetrics[0].Forfeited;
            bool f1 = sideMetrics[1].Forfeited;
            if (f0 && f1) return new[] { 1, 1 };
            if (f0 != f1) return f0 ? new[] { 2, 1 } : new[] { 1, 2 };

            if (_isCompleted && (_winnerSideId == 0 || _winnerSideId == 1))
                return _winnerSideId == 0 ? new[] { 1, 2 } : new[] { 2, 1 };

            double avgProgress = ComputeAvgProgress();
            double diff = avgProgress - _options.TimeoutProgressThreshold;
            if (Math.Abs(diff) <= 1e-4)
                return new[] { 1, 1 };
            return diff > 0.0 ? new[] { 1, 2 } : new[] { 2, 1 };
        }

        public void AppendMetrics(int sideId, IDictionary<string, double> metrics)
        {
            if (metrics == null) return;

            int alive = 0;
            double sumProgress = 0.0;
            double sumHpRatio = 0.0;
            double sumDist = 0.0;
            for (int i = 0; i < _convoyCount; i++)
            {
                if (!_extracted[i] && !_destroyed[i])
                    alive++;
                sumProgress += _convoyProgress[i];
                sumHpRatio += _convoyHpRatio[i];
                sumDist += _convoyDistanceToExit[i];
            }

            double inv = _convoyCount > 0 ? 1.0 / _convoyCount : 0.0;
            metrics["objective_progress"] = SanitizeFinite(sumProgress * inv);
            metrics["objective_won"] = (_isCompleted && _winnerSideId == sideId) ? 1.0 : 0.0;
            metrics["convoy_alive"] = alive;
            metrics["convoy_extracted"] = _extractedCount;
            metrics["convoy_hp_ratio"] = SanitizeFinite(sumHpRatio * inv);
            metrics["convoy_distance_to_exit"] = SanitizeFinite(sumDist * inv);
            metrics["objective_outcome"] = (double)(byte)_outcome;
        }

        private double ComputeAvgProgress()
        {
            if (_convoyCount <= 0) return 0.0;
            double sum = 0.0;
            for (int i = 0; i < _convoyCount; i++)
                sum += _convoyProgress[i];
            return SanitizeFinite(sum / _convoyCount);
        }

        private static double Clamp01(double v)
        {
            if (!double.IsFinite(v) || v <= 0.0) return 0.0;
            if (v >= 1.0) return 1.0;
            return v;
        }

        private static double SanitizeFinite(double v) => double.IsFinite(v) ? v : 0.0;
    }
}
