using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;

// Per-match directed faction standings owner.
// Seeded once from read-only catalog Faction.Relations; never mutates Faction.Relations.
public sealed class RuntimeFactionStandings
{
    public const int MinScore = -100;
    public const int MaxScore = 100;
    public const int MinTrust = 0;
    public const int MaxTrust = 100;
    public const int DefaultTrust = 50;

    public const int AttackVictimDelta = -20;
    public const int KillOrStationVictimDelta = -45;
    public const int AttackWitnessDelta = -5;
    public const int KillOrStationWitnessDelta = -15;
    public const int DefaultMismatchPenalty = -30;
    public const int MismatchTrustDrop = 25;
    public const int AllegationBaseDelta = -12;
    public const int StanceEmbargoScore = -30;
    public const int StanceHostileScore = -55;
    public const int StanceNeutralScore = 0;
    public const int StanceTruceScore = 10;
    public const int StanceAllyScore = 50;

    public readonly struct StandingEntry
    {
        public readonly int Score;
        public readonly int Trust;
        public readonly bool Embargoed;
        public readonly FactionRelationship Relationship;

        public StandingEntry(int score, int trust, bool embargoed)
        {
            Score = ClampScore(score);
            Trust = ClampTrust(trust);
            Embargoed = embargoed;
            Relationship = ScoreToRelationship(Score);
        }
    }

    private sealed class IncidentPenalty
    {
        public readonly Faction Witness;
        public readonly Faction AttributedPerp;
        public readonly int Delta;

        public IncidentPenalty(Faction witness, Faction attributedPerp, int delta)
        {
            Witness = witness;
            AttributedPerp = attributedPerp;
            Delta = delta;
        }
    }

    private readonly Dictionary<(Faction Regarding, Faction Regarded), StandingEntry> _entries =
        new Dictionary<(Faction, Faction), StandingEntry>();
    private readonly Dictionary<string, List<IncidentPenalty>> _incidentPenalties =
        new Dictionary<string, List<IncidentPenalty>>(StringComparer.Ordinal);
    private readonly HashSet<(string IncidentId, Faction Witness, Faction Claimed)> _reconciledIncidents =
        new HashSet<(string, Faction, Faction)>();
    private readonly HashSet<string> _appliedAllegationKeys =
        new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<(Faction Listener, Faction Speaker, Faction Accused), long> _lastFabricatedAllegationMinute =
        new Dictionary<(Faction, Faction, Faction), long>();
    public const long FabricatedAllegationCooldownMinutes = 5;

    public static FactionRelationship ScoreToRelationship(int score)
    {
        if (score <= -60) return FactionRelationship.Hated;
        if (score <= -25) return FactionRelationship.Hostile;
        if (score < 25) return FactionRelationship.Neutral;
        if (score < 60) return FactionRelationship.Friendly;
        return FactionRelationship.Beloved;
    }

    public static int RelationshipToScore(FactionRelationship relationship) => relationship switch
    {
        FactionRelationship.Hated => -80,
        FactionRelationship.Hostile => -40,
        FactionRelationship.Neutral => 0,
        FactionRelationship.Friendly => 40,
        FactionRelationship.Beloved => 80,
        _ => 0,
    };

    private static int ClampScore(int score) =>
        score < MinScore ? MinScore : (score > MaxScore ? MaxScore : score);

    private static int ClampTrust(int trust) =>
        trust < MinTrust ? MinTrust : (trust > MaxTrust ? MaxTrust : trust);

    public static RuntimeFactionStandings SeedFrom(IEnumerable<Faction> factions, CultCache cache)
    {
        var standings = new RuntimeFactionStandings();
        if (factions == null) return standings;

        var byKey = new Dictionary<string, Faction>(StringComparer.Ordinal);
        var factionList = new List<Faction>();
        foreach (var faction in factions)
        {
            if (faction == null) continue;
            factionList.Add(faction);
            if (cache != null)
            {
                var handle = cache.TryGetHandle(faction);
                if (handle.HasValue && handle.Value.Key.IsSet())
                    byKey[handle.Value.Key.Value] = faction;
            }
        }

        foreach (var regarding in factionList)
        {
            if (regarding.Relations == null || regarding.Relations.Count == 0) continue;
            foreach (var kv in regarding.Relations)
            {
                if (!kv.Key.IsSet()) continue;
                Faction regarded = byKey.TryGetValue(kv.Key.Key.Value, out var resolved)
                    ? resolved
                    : (cache != null && cache.TryGet<Faction>(kv.Key.Key, out var cached) ? cached : null);
                if (regarded == null || ReferenceEquals(regarding, regarded)) continue;
                standings._entries[(regarding, regarded)] =
                    new StandingEntry(RelationshipToScore(kv.Value), DefaultTrust, embargoed: false);
            }
        }

        return standings;
    }

    public FactionRelationship Regard(Faction regarding, Faction regarded)
    {
        if (regarding == null || regarded == null) return FactionRelationship.Neutral;
        if (ReferenceEquals(regarding, regarded)) return FactionRelationship.Beloved;
        return _entries.TryGetValue((regarding, regarded), out var entry)
            ? entry.Relationship
            : FactionRelationship.Neutral;
    }

    public StandingEntry Get(Faction regarding, Faction regarded)
    {
        if (regarding == null || regarded == null)
            return new StandingEntry(0, DefaultTrust, embargoed: false);
        if (ReferenceEquals(regarding, regarded))
            return new StandingEntry(MaxScore, MaxTrust, embargoed: false);
        return _entries.TryGetValue((regarding, regarded), out var entry)
            ? entry
            : new StandingEntry(0, DefaultTrust, embargoed: false);
    }

    public void SetDiplomacy(Faction regarding, Faction regarded, int targetScore, bool embargoed)
    {
        if (regarding == null || regarded == null || ReferenceEquals(regarding, regarded)) return;
        var current = Get(regarding, regarded);
        _entries[(regarding, regarded)] = new StandingEntry(targetScore, current.Trust, embargoed);
    }

    public bool IsEmbargoed(Faction regarding, Faction regarded)
    {
        return Get(regarding, regarded).Embargoed;
    }

    public int ApplyAllegationDelta(
        Faction listener,
        Faction speaker,
        Faction accused,
        bool hasVerifiedBacking,
        string dedupKey = null,
        long? economyMinute = null)
    {
        if (listener == null || speaker == null || accused == null) return 0;
        if (ReferenceEquals(listener, accused) || ReferenceEquals(listener, speaker)) return 0;

        if (!string.IsNullOrEmpty(dedupKey) && !_appliedAllegationKeys.Add(dedupKey))
            return 0;

        if (!hasVerifiedBacking && economyMinute.HasValue)
        {
            var pair = (listener, speaker, accused);
            if (_lastFabricatedAllegationMinute.TryGetValue(pair, out long lastMinute) &&
                economyMinute.Value - lastMinute < FabricatedAllegationCooldownMinutes)
            {
                return 0;
            }
            _lastFabricatedAllegationMinute[pair] = economyMinute.Value;
        }

        int trust = Get(listener, speaker).Trust;
        int delta;
        if (!hasVerifiedBacking)
        {
            if (trust < 25) return 0;
            delta = -(int)Math.Round(Math.Abs(AllegationBaseDelta) * (trust / 100.0), MidpointRounding.AwayFromZero);
        }
        else
        {
            delta = -(int)Math.Round(Math.Abs(AllegationBaseDelta) * 1.5, MidpointRounding.AwayFromZero);
        }

        if (delta == 0) return 0;
        return AdjustScoreAndTrust(listener, accused, delta, trustDelta: 0);
    }

    private int AdjustScoreAndTrust(Faction regarding, Faction regarded, int scoreDelta, int trustDelta)
    {
        if (regarding == null || regarded == null || ReferenceEquals(regarding, regarded)) return 0;
        var current = Get(regarding, regarded);
        var updated = new StandingEntry(
            current.Score + scoreDelta,
            current.Trust + trustDelta,
            current.Embargoed);
        _entries[(regarding, regarded)] = updated;
        return updated.Score - current.Score;
    }

    public void RecordIncident(
        string incidentId,
        Faction victim,
        Faction witness,
        Faction attributedPerp,
        bool isKillOrStation)
    {
        if (string.IsNullOrWhiteSpace(incidentId)) return;
        if (victim == null || witness == null || attributedPerp == null) return;
        if (ReferenceEquals(attributedPerp, victim) || ReferenceEquals(attributedPerp, witness)) return;

        int delta;
        if (ReferenceEquals(witness, victim))
        {
            delta = isKillOrStation ? KillOrStationVictimDelta : AttackVictimDelta;
        }
        else
        {
            var witnessRegardForVictim = Regard(witness, victim);
            if (witnessRegardForVictim == FactionRelationship.Hated ||
                witnessRegardForVictim == FactionRelationship.Hostile)
            {
                return;
            }
            delta = isKillOrStation ? KillOrStationWitnessDelta : AttackWitnessDelta;
        }

        int appliedDelta = AdjustScoreAndTrust(witness, attributedPerp, delta, trustDelta: 0);

        if (!_incidentPenalties.TryGetValue(incidentId, out var list))
        {
            list = new List<IncidentPenalty>();
            _incidentPenalties[incidentId] = list;
        }
        list.Add(new IncidentPenalty(witness, attributedPerp, appliedDelta));
    }

    public bool ApplyVerifiedMismatch(
        string incidentId,
        Faction witness,
        Faction claimedFaction,
        Faction trueFaction)
    {
        if (string.IsNullOrWhiteSpace(incidentId) || witness == null || trueFaction == null)
            return false;
        if (claimedFaction != null && ReferenceEquals(claimedFaction, trueFaction))
            return false;

        int matchedCount = 0;
        int reversedDelta = 0;
        List<IncidentPenalty> matchingPenalties = null;
        if (claimedFaction != null && _incidentPenalties.TryGetValue(incidentId, out var penalties))
        {
            for (int i = 0; i < penalties.Count; i++)
            {
                var p = penalties[i];
                if (!ReferenceEquals(p.Witness, witness)) continue;
                if (ReferenceEquals(p.AttributedPerp, claimedFaction))
                {
                    matchingPenalties ??= new List<IncidentPenalty>();
                    matchingPenalties.Add(p);
                    matchedCount++;
                }
            }
        }

        // Do not let a Silent (null claim) or mismatched spoof lock out or reconcile unrelated penalties.
        if (claimedFaction == null && _incidentPenalties.ContainsKey(incidentId))
            return false;
        if (claimedFaction != null && _incidentPenalties.ContainsKey(incidentId) && matchedCount == 0)
            return false;

        if (!_reconciledIncidents.Add((incidentId, witness, claimedFaction)))
            return false;

        if (matchingPenalties != null)
        {
            for (int i = 0; i < matchingPenalties.Count; i++)
            {
                var p = matchingPenalties[i];
                AdjustScoreAndTrust(witness, p.AttributedPerp, -p.Delta, trustDelta: 0);
                reversedDelta += Math.Abs(p.Delta);
            }
        }

        if (!ReferenceEquals(witness, trueFaction))
        {
            int truePenalty = reversedDelta > 0
                ? -(int)Math.Round(reversedDelta * 1.5, MidpointRounding.AwayFromZero)
                : DefaultMismatchPenalty;
            AdjustScoreAndTrust(witness, trueFaction, truePenalty, -MismatchTrustDrop);
        }

        return true;
    }

    public IEnumerable<(string RegardingKey, string RegardedKey, StandingEntry Entry)> EnumerateSorted(CultCache cache)
    {
        if (cache == null) yield break;
        string KeyOf(Faction f)
        {
            var handle = cache.TryGetHandle(f);
            return handle.HasValue && handle.Value.Key.IsSet() ? handle.Value.Key.Value : (f?.Name ?? string.Empty);
        }

        var rows = new List<(string RegardingKey, string RegardedKey, StandingEntry Entry)>(_entries.Count);
        foreach (var kv in _entries)
            rows.Add((KeyOf(kv.Key.Regarding), KeyOf(kv.Key.Regarded), kv.Value));

        rows.Sort((a, b) =>
        {
            int cmp = StringComparer.Ordinal.Compare(a.RegardingKey, b.RegardingKey);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.RegardedKey, b.RegardedKey);
        });

        for (int i = 0; i < rows.Count; i++)
            yield return rows[i];
    }
}
