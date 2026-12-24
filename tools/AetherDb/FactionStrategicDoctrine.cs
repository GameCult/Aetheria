using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using GameCult.Caching;
using GameCult.Njordr;

public enum StrategicDoctrineAxis
{
    Commercial = 0,
    IndustrialMilitant = 1,
    Artisanal = 2,
    Covert = 3
}

public enum StrategicSchemeKind
{
    PredatorySupplySqueeze = 0,
    SupplierLockIn = 1,
    ReclamationRetaliation = 2,
    QualityToolingProtection = 3,
    FacilitySabotageContract = 4
}

public readonly struct SchemeDoctrineWeights : IEquatable<SchemeDoctrineWeights>
{
    public int CommercialBps { get; }
    public int IndustrialMilitantBps { get; }
    public int ArtisanalBps { get; }
    public int CovertBps { get; }

    public SchemeDoctrineWeights(
        int commercialBps,
        int industrialMilitantBps,
        int artisanalBps,
        int covertBps)
    {
        CommercialBps = ValidateBps(commercialBps, nameof(commercialBps));
        IndustrialMilitantBps = ValidateBps(industrialMilitantBps, nameof(industrialMilitantBps));
        ArtisanalBps = ValidateBps(artisanalBps, nameof(artisanalBps));
        CovertBps = ValidateBps(covertBps, nameof(covertBps));
    }

    public StrategicDoctrineAxis DominantAxis
    {
        get
        {
            var best = StrategicDoctrineAxis.Commercial;
            int bestVal = CommercialBps;

            if (IndustrialMilitantBps > bestVal)
            {
                best = StrategicDoctrineAxis.IndustrialMilitant;
                bestVal = IndustrialMilitantBps;
            }

            if (ArtisanalBps > bestVal)
            {
                best = StrategicDoctrineAxis.Artisanal;
                bestVal = ArtisanalBps;
            }

            if (CovertBps > bestVal)
            {
                best = StrategicDoctrineAxis.Covert;
            }

            return best;
        }
    }

    public bool Equals(SchemeDoctrineWeights other)
    {
        return CommercialBps == other.CommercialBps &&
               IndustrialMilitantBps == other.IndustrialMilitantBps &&
               ArtisanalBps == other.ArtisanalBps &&
               CovertBps == other.CovertBps;
    }

    public override bool Equals(object obj) => obj is SchemeDoctrineWeights other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(CommercialBps, IndustrialMilitantBps, ArtisanalBps, CovertBps);

    public static bool operator ==(SchemeDoctrineWeights left, SchemeDoctrineWeights right) => left.Equals(right);

    public static bool operator !=(SchemeDoctrineWeights left, SchemeDoctrineWeights right) => !left.Equals(right);

    public override string ToString()
    {
        return $"SchemeDoctrineWeights(Com={CommercialBps}, Ind={IndustrialMilitantBps}, Art={ArtisanalBps}, Cov={CovertBps})";
    }

    private static int ValidateBps(int value, string paramName)
    {
        if (value < 0 || value > 10000)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Weight must lie within [0, 10000] bps.");
        }

        return value;
    }
}

public sealed class FacilityToolingOption
{
    public PlaceKey Place { get; }
    public int SlotOrdinal { get; }
    public ImportKey RecipeKey { get; }
    public QualityMode Mode { get; }
    public bool CertifyOutput { get; }

    public FacilityToolingOption(
        PlaceKey place,
        int slotOrdinal,
        ImportKey recipeKey,
        QualityMode mode = QualityMode.Good,
        bool certifyOutput = false)
    {
        if (place.IsEmpty)
        {
            throw new ArgumentException("Place cannot be empty.", nameof(place));
        }

        if (slotOrdinal < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(slotOrdinal), slotOrdinal, "SlotOrdinal must be non-negative.");
        }

        if (recipeKey.IsEmpty)
        {
            throw new ArgumentException("RecipeKey cannot be empty.", nameof(recipeKey));
        }

        if (!Enum.IsDefined(typeof(QualityMode), mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "QualityMode is invalid.");
        }

        Place = place;
        SlotOrdinal = slotOrdinal;
        RecipeKey = recipeKey;
        Mode = mode;
        CertifyOutput = certifyOutput;
    }
}

public sealed class FactionStrategicProfile
{
    public SchemeDoctrineWeights Weights { get; }
    public StrategicDoctrineAxis DominantAxis => Weights.DominantAxis;
    public int InfluenceDistance { get; }
    public int HostilityBps { get; }
    public int AllegianceBps { get; }
    public EngageOn EngageOn { get; }

    private FactionStrategicProfile(
        SchemeDoctrineWeights weights,
        int influenceDistance,
        int hostilityBps,
        int allegianceBps,
        EngageOn engageOn)
    {
        Weights = weights;
        InfluenceDistance = influenceDistance;
        HostilityBps = hostilityBps;
        AllegianceBps = allegianceBps;
        EngageOn = engageOn;
    }

    /// <summary>
    /// Projects a read-by-convention catalog <see cref="Faction"/> into pure integer-bps strategic weights.
    /// Converts floating-point catalog fields once via <see cref="ToBps"/> / <see cref="ToSignedBps"/>,
    /// then performs all remaining scoring in pure int/long arithmetic.
    /// </summary>
    public static FactionStrategicProfile FromFaction(
        Faction faction,
        IReadOnlyDictionary<CultRecordKey, SchemeDoctrineWeights> personalityBasis = null)
    {
        if (faction == null)
        {
            throw new ArgumentNullException(nameof(faction));
        }

        FactionDoctrine doctrine = faction.Doctrine;
        EngageOn engageOn = doctrine != null ? doctrine.EngageOn : EngageOn.Detection;
        int graceBps = doctrine != null ? ToBps(doctrine.Grace / 10.0) : 0;
        int complyBps = doctrine != null ? ToBps(doctrine.ComplySpeed / 15.0) : 0;

        RoleDoctrine combatant = doctrine?.Combatant;
        int rangeBps = combatant != null ? ToBps(combatant.RangeExponent / 0.6) : ToBps(0.25 / 0.6);
        int hitBps = combatant != null ? ToBps(combatant.MinHitProbability / 0.4) : 2500;

        AssemblyDistribution assembly = faction.Assembly;
        int asmMeanBps = assembly != null ? ToBps(assembly.Mean) : 5000;
        int asmTightBps = 10000 - (assembly != null ? ToBps(assembly.StandardDeviation / 0.30) : 5000);

        int hostBps = 0;
        if (faction.Relations != null && faction.Relations.Count > 0)
        {
            int hostileCount = 0;
            foreach (FactionRelationship rel in faction.Relations.Values)
            {
                if (rel == FactionRelationship.Hated || rel == FactionRelationship.Hostile)
                {
                    hostileCount++;
                }
            }

            hostBps = (int)(((long)hostileCount * 10000L) / faction.Relations.Count);
        }

        int allgBps = 0;
        if (faction.Allegiance != null && faction.Allegiance.Count > 0)
        {
            long sumAllgBps = 0L;
            foreach (var entry in faction.Allegiance.OrderBy(e => e.Key.Key.Value, StringComparer.Ordinal))
            {
                sumAllgBps += ToBps(entry.Value);
            }

            allgBps = (int)(sumAllgBps / faction.Allegiance.Count);
        }

        int infBps = ToBps(faction.InfluenceDistance / 6.0);

        int eInd = engageOn switch
        {
            EngageOn.Trespass => 10000,
            EngageOn.Detection => 4000,
            _ => 1000
        };

        int eCom = engageOn switch
        {
            EngageOn.Identified => 10000,
            EngageOn.Detection => 6000,
            _ => 2000
        };

        int eCov = engageOn switch
        {
            EngageOn.Detection => 8000,
            EngageOn.Provoked => 2000,
            _ => 3000
        };

        int eArt = engageOn switch
        {
            EngageOn.Provoked => 10000,
            EngageOn.Never => 10000,
            EngageOn.Identified => 7000,
            _ => 2000
        };

        long graceNoComply = (long)graceBps * (10000 - complyBps) / 10000L;
        int indGeo = Math.Max(hostBps, infBps / 2);
        int comGeo = Math.Max(allgBps, infBps / 2);

        long indScore = (3000L * eInd +
                         2500L * complyBps +
                         2000L * (10000 - rangeBps) +
                         1500L * (10000 - hitBps) +
                         1000L * indGeo) / 10000L;

        long comScore = (2000L * (10000 - complyBps) +
                         2500L * eCom +
                         2000L * hitBps +
                         1500L * (10000 - hostBps) +
                         1000L * comGeo +
                         1000L * (10000 - graceBps)) / 10000L;

        long covScore = (4000L * graceNoComply +
                         3500L * rangeBps +
                         1500L * eCov +
                         1000L * hostBps) / 10000L;

        long artScore = (4000L * asmMeanBps +
                         2500L * asmTightBps +
                         2000L * eArt +
                         1500L * hitBps) / 10000L;

        if (faction.Personality != null && faction.Personality.Count > 0 &&
            personalityBasis != null && personalityBasis.Count > 0)
        {
            foreach (var kvp in faction.Personality.OrderBy(entry => entry.Key.Key.Value, StringComparer.Ordinal))
            {
                if (personalityBasis.TryGetValue(kvp.Key.Key, out SchemeDoctrineWeights basis))
                {
                    int signedBps = ToSignedBps(kvp.Value);
                    comScore += ((long)signedBps * basis.CommercialBps) / 10000L;
                    indScore += ((long)signedBps * basis.IndustrialMilitantBps) / 10000L;
                    artScore += ((long)signedBps * basis.ArtisanalBps) / 10000L;
                    covScore += ((long)signedBps * basis.CovertBps) / 10000L;
                }
            }
        }

        var weights = new SchemeDoctrineWeights(
            ClampBps(comScore),
            ClampBps(indScore),
            ClampBps(artScore),
            ClampBps(covScore));

        return new FactionStrategicProfile(
            weights,
            Math.Max(0, faction.InfluenceDistance),
            hostBps,
            allgBps,
            engageOn);
    }

    public static FactionStrategicProfile FromWeights(
        SchemeDoctrineWeights weights,
        int influenceDistance = 4,
        int hostilityBps = 0,
        int allegianceBps = 0,
        EngageOn engageOn = EngageOn.Detection)
    {
        if (hostilityBps < 0 || hostilityBps > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(hostilityBps), hostilityBps, "HostilityBps must lie within [0, 10000].");
        }

        if (allegianceBps < 0 || allegianceBps > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(allegianceBps), allegianceBps, "AllegianceBps must lie within [0, 10000].");
        }

        return new FactionStrategicProfile(
            weights,
            Math.Max(0, influenceDistance),
            hostilityBps,
            allegianceBps,
            engageOn);
    }

    private static int ClampBps(long value)
    {
        if (value <= 0L) return 0;
        if (value >= 10000L) return 10000;
        return (int)value;
    }

    private static int ToBps(double value)
    {
        if (double.IsNaN(value) || value <= 0.0) return 0;
        if (value >= 1.0) return 10000;
        return (int)Math.Round(value * 10000.0, MidpointRounding.AwayFromZero);
    }

    private static int ToSignedBps(double value)
    {
        if (double.IsNaN(value)) return 0;
        if (value <= -1.0) return -10000;
        if (value >= 1.0) return 10000;
        return (int)Math.Round(value * 10000.0, MidpointRounding.AwayFromZero);
    }
}

public sealed class SchemeBrainConfig
{
    public IReadOnlyDictionary<CommodityKey, PriceBand> BaseBands { get; }
    public int MinConfidenceBps { get; }
    public long MaxRecordAgeMinutes { get; }
    public long MaxOrderQuantity { get; }
    public long MinEscrowReward { get; }
    public long MaxEscrowReward { get; }
    public int PhaseTimeoutTicks { get; }
    public int CooldownTicks { get; }
    public int MaxSettlementRetries { get; }
    public int MaxToolingRetries { get; }
    public bool AllowAssetConcession { get; }
    public int MaxConcessionsPerOffice { get; }
    public IReadOnlyList<ActorKey> EligibleConcessionRecipients { get; }
    public IReadOnlySet<PlaceKey> ProtectedPlaces { get; }
    public IReadOnlyList<FacilityToolingOption> OwnToolingOptions { get; }
    public int ObligationHorizonMinutes { get; }
    public int MaxOrdersPerTick { get; }

    public SchemeBrainConfig(
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands,
        int minConfidenceBps = 5000,
        long maxRecordAgeMinutes = 180L,
        long maxOrderQuantity = 10L,
        long minEscrowReward = 50L,
        long maxEscrowReward = 250L,
        int phaseTimeoutTicks = 8,
        int cooldownTicks = 3,
        int maxSettlementRetries = 2,
        int maxToolingRetries = 1,
        bool allowAssetConcession = false,
        IReadOnlyList<ActorKey> eligibleConcessionRecipients = null,
        IReadOnlySet<PlaceKey> protectedPlaces = null,
        IReadOnlyList<FacilityToolingOption> ownToolingOptions = null,
        int obligationHorizonMinutes = 60,
        int maxOrdersPerTick = 8,
        int maxConcessionsPerOffice = 1)
    {
        if (baseBands == null)
        {
            throw new ArgumentNullException(nameof(baseBands));
        }

        if (baseBands.Count == 0)
        {
            throw new ArgumentException("BaseBands must contain at least one commodity band.", nameof(baseBands));
        }

        var bandsCopy = new SortedDictionary<CommodityKey, PriceBand>();
        foreach (var kvp in baseBands)
        {
            if (kvp.Key.IsEmpty)
            {
                throw new ArgumentException("BaseBands cannot contain an empty CommodityKey.", nameof(baseBands));
            }

            if (kvp.Value.IsEmpty)
            {
                throw new ArgumentException("BaseBands cannot contain an empty PriceBand.", nameof(baseBands));
            }

            bandsCopy.Add(kvp.Key, kvp.Value);
        }

        if (minConfidenceBps < 0 || minConfidenceBps > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(minConfidenceBps), minConfidenceBps, "MinConfidenceBps must lie within [0, 10000].");
        }

        if (maxRecordAgeMinutes < 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRecordAgeMinutes), maxRecordAgeMinutes, "MaxRecordAgeMinutes must be non-negative.");
        }

        if (maxOrderQuantity <= 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOrderQuantity), maxOrderQuantity, "MaxOrderQuantity must be positive.");
        }

        if (minEscrowReward < 0L)
        {
            throw new ArgumentOutOfRangeException(nameof(minEscrowReward), minEscrowReward, "MinEscrowReward must be non-negative.");
        }

        if (maxEscrowReward < minEscrowReward)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEscrowReward), maxEscrowReward, "MaxEscrowReward cannot be less than MinEscrowReward.");
        }

        if (phaseTimeoutTicks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(phaseTimeoutTicks), phaseTimeoutTicks, "PhaseTimeoutTicks must be positive.");
        }

        if (cooldownTicks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldownTicks), cooldownTicks, "CooldownTicks must be non-negative.");
        }

        if (maxSettlementRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSettlementRetries), maxSettlementRetries, "MaxSettlementRetries must be non-negative.");
        }

        if (maxToolingRetries < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxToolingRetries), maxToolingRetries, "MaxToolingRetries must be non-negative.");
        }

        if (obligationHorizonMinutes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(obligationHorizonMinutes), obligationHorizonMinutes, "ObligationHorizonMinutes must be positive.");
        }

        if (maxOrdersPerTick <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOrdersPerTick), maxOrdersPerTick, "MaxOrdersPerTick must be positive.");
        }

        if (maxConcessionsPerOffice < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcessionsPerOffice), maxConcessionsPerOffice, "MaxConcessionsPerOffice must be non-negative.");
        }

        var recipients = new SortedSet<ActorKey>();
        if (eligibleConcessionRecipients != null)
        {
            for (int i = 0; i < eligibleConcessionRecipients.Count; i++)
            {
                ActorKey peer = eligibleConcessionRecipients[i];
                if (peer.IsEmpty)
                {
                    throw new ArgumentException("EligibleConcessionRecipients cannot contain an empty ActorKey.", nameof(eligibleConcessionRecipients));
                }

                recipients.Add(peer);
            }
        }

        var protectedSet = new HashSet<PlaceKey>();
        if (protectedPlaces != null)
        {
            foreach (PlaceKey place in protectedPlaces)
            {
                if (place.IsEmpty)
                {
                    throw new ArgumentException("ProtectedPlaces cannot contain an empty PlaceKey.", nameof(protectedPlaces));
                }

                protectedSet.Add(place);
            }
        }

        var toolingList = new List<FacilityToolingOption>();
        if (ownToolingOptions != null)
        {
            for (int i = 0; i < ownToolingOptions.Count; i++)
            {
                FacilityToolingOption opt = ownToolingOptions[i]
                    ?? throw new ArgumentException("OwnToolingOptions cannot contain null elements.", nameof(ownToolingOptions));
                toolingList.Add(opt);
            }

            toolingList.Sort((a, b) =>
            {
                int cmp = a.Place.CompareTo(b.Place);
                if (cmp != 0) return cmp;
                cmp = a.SlotOrdinal.CompareTo(b.SlotOrdinal);
                if (cmp != 0) return cmp;
                return a.RecipeKey.CompareTo(b.RecipeKey);
            });
        }

        BaseBands = new ReadOnlyDictionary<CommodityKey, PriceBand>(bandsCopy);
        MinConfidenceBps = minConfidenceBps;
        MaxRecordAgeMinutes = maxRecordAgeMinutes;
        MaxOrderQuantity = maxOrderQuantity;
        MinEscrowReward = minEscrowReward;
        MaxEscrowReward = maxEscrowReward;
        PhaseTimeoutTicks = phaseTimeoutTicks;
        CooldownTicks = cooldownTicks;
        MaxSettlementRetries = maxSettlementRetries;
        MaxToolingRetries = maxToolingRetries;
        AllowAssetConcession = allowAssetConcession;
        MaxConcessionsPerOffice = maxConcessionsPerOffice;
        EligibleConcessionRecipients = Array.AsReadOnly(recipients.ToArray());
        ProtectedPlaces = new ReadOnlySet<PlaceKey>(protectedSet);
        OwnToolingOptions = Array.AsReadOnly(toolingList.ToArray());
        ObligationHorizonMinutes = obligationHorizonMinutes;
        MaxOrdersPerTick = maxOrdersPerTick;
    }
}
