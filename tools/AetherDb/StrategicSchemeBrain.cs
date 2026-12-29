using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using GameCult.Njordr;

public enum SchemePhase
{
    Idle = 0,
    Prepare = 1,
    Commit = 2,
    Monitor = 3,
    Close = 4,
    Cooldown = 5
}

public sealed class OfficeSchemeSnapshot
{
    public OfficeKey Office { get; }
    public CellKey Cell { get; }
    public StrategicDoctrineAxis DominantAxis { get; }
    public StrategicSchemeKind? ActiveScheme { get; }
    public StrategicSchemeKind? LastCompletedScheme { get; }
    public SchemePhase Phase { get; }
    public long PhaseEnteredTick { get; }
    public CommitmentKey? ActiveCommitment { get; }
    public PlaceKey? TargetPlace { get; }
    public CommodityKey? TargetCommodity { get; }
    public int SettlementAttempts { get; }
    public int ToolingAttempts { get; }
    public int CompletedSchemes { get; }

    public OfficeSchemeSnapshot(
        OfficeKey office,
        CellKey cell,
        StrategicDoctrineAxis dominantAxis,
        StrategicSchemeKind? activeScheme,
        StrategicSchemeKind? lastCompletedScheme,
        SchemePhase phase,
        long phaseEnteredTick,
        CommitmentKey? activeCommitment,
        PlaceKey? targetPlace,
        CommodityKey? targetCommodity,
        int settlementAttempts,
        int toolingAttempts,
        int completedSchemes)
    {
        Office = office;
        Cell = cell;
        DominantAxis = dominantAxis;
        ActiveScheme = activeScheme;
        LastCompletedScheme = lastCompletedScheme;
        Phase = phase;
        PhaseEnteredTick = phaseEnteredTick;
        ActiveCommitment = activeCommitment;
        TargetPlace = targetPlace;
        TargetCommodity = targetCommodity;
        SettlementAttempts = settlementAttempts;
        ToolingAttempts = toolingAttempts;
        CompletedSchemes = completedSchemes;
    }
}

public sealed class StrategicSchemeBrain : IStrategicBrain
{
    private const string BrainKindValue = "strategic-scheme";

    private sealed class OfficeSchemeState
    {
        public OfficeKey Office { get; }
        public CellKey Cell { get; }
        public ulong OfficeHash { get; }
        public string CommitmentPrefix { get; }

        public StrategicSchemeKind? ActiveScheme { get; set; }
        public StrategicSchemeKind? LastCompletedScheme { get; set; }
        public SchemePhase Phase { get; set; }
        public long PhaseEnteredTick { get; set; }
        public CommitmentKey? ActiveCommitment { get; set; }
        public long CommittedEscrowAmount { get; set; }
        public PlaceKey? TargetPlace { get; set; }
        public CommodityKey? TargetCommodity { get; set; }
        public ActorKey? TargetCounterparty { get; set; }
        public int SettlementAttempts { get; set; }
        public int ToolingAttempts { get; set; }
        public int CompletedSchemes { get; set; }
        public bool ConcessionEmitted { get; set; }
        public int ConcessionsEmitted { get; set; }
        public bool MonitorBandAdjusted { get; set; }
        public bool PrepareOrdersEmitted { get; set; }
        public bool ObservedFulfillment { get; set; }
        public ActorKey? FulfilledBy { get; set; }
        public int NextToolingOptionIndex { get; set; }
        public HashSet<(PlaceKey Place, int SlotOrdinal, ImportKey RecipeKey)> AppliedToolingOptions { get; } =
            new HashSet<(PlaceKey, int, ImportKey)>();
        public HashSet<(PlaceKey Place, int SlotOrdinal, ImportKey RecipeKey)> PendingAppliedToolingOptions { get; } =
            new HashSet<(PlaceKey, int, ImportKey)>();

        public OfficeSchemeState(OfficeKey office, CellKey cell)
        {
            Office = office;
            Cell = cell;
            NjordrDigest digest = NjordrDigest.Create("aetheria.scheme-office.v1");
            office.WriteTo(ref digest);
            OfficeHash = digest.Finish();
            CommitmentPrefix = $"schc-{OfficeHash:x16}-t";
            Phase = SchemePhase.Idle;
        }

        public OfficeSchemeSnapshot ToSnapshot(StrategicDoctrineAxis dominantAxis)
        {
            return new OfficeSchemeSnapshot(
                Office,
                Cell,
                dominantAxis,
                ActiveScheme,
                LastCompletedScheme,
                Phase,
                PhaseEnteredTick,
                ActiveCommitment,
                TargetPlace,
                TargetCommodity,
                SettlementAttempts,
                ToolingAttempts,
                CompletedSchemes);
        }
    }

    private readonly struct PlaceCommodityKey : IComparable<PlaceCommodityKey>
    {
        public PlaceKey Place { get; }
        public CommodityKey Commodity { get; }

        public PlaceCommodityKey(PlaceKey place, CommodityKey commodity)
        {
            Place = place;
            Commodity = commodity;
        }

        public int CompareTo(PlaceCommodityKey other)
        {
            int cmp = Place.CompareTo(other.Place);
            return cmp != 0 ? cmp : Commodity.CompareTo(other.Commodity);
        }
    }

    private sealed class ObservedMarketEntry
    {
        public PlaceKey Place { get; }
        public ActorKey? IssuerActor { get; }
        public MarketReportRecord Report { get; }
        public long IssuedAtMinutes { get; }

        public ObservedMarketEntry(PlaceKey place, ActorKey? issuerActor, MarketReportRecord report, long issuedAtMinutes)
        {
            Place = place;
            IssuerActor = issuerActor;
            Report = report;
            IssuedAtMinutes = issuedAtMinutes;
        }
    }

    public sealed class StrategicPoliticalView
    {
        public Dictionary<ActorKey, (int Score, int Trust, bool Embargoed, FactionRelationship Relationship)> Standings { get; } =
            new Dictionary<ActorKey, (int, int, bool, FactionRelationship)>();
        public List<ActorKey> BlamedTargets { get; } = new List<ActorKey>();
        public List<(ActorKey Issuer, ActorKey Target, long EscrowReward)> OpenBounties { get; } =
            new List<(ActorKey, ActorKey, long)>();

        public bool IsEmbargoedOrHostile(ActorKey actor)
        {
            if (!Standings.TryGetValue(actor, out var row)) return false;
            return row.Embargoed || row.Relationship == FactionRelationship.Hostile || row.Relationship == FactionRelationship.Hated;
        }

        public bool IsTrusted(ActorKey actor)
        {
            return !Standings.TryGetValue(actor, out var row) || row.Trust >= 25;
        }

        public int ScoreOf(ActorKey actor)
        {
            return Standings.TryGetValue(actor, out var row) ? row.Score : 0;
        }
    }

    private sealed class SchemeKnowledgeReader
    {
        public SortedDictionary<PlaceCommodityKey, ObservedMarketEntry> OwnMarkets { get; } =
            new SortedDictionary<PlaceCommodityKey, ObservedMarketEntry>();
        public SortedDictionary<PlaceCommodityKey, ObservedMarketEntry> RivalMarkets { get; } =
            new SortedDictionary<PlaceCommodityKey, ObservedMarketEntry>();
        public SortedDictionary<PlaceCommodityKey, ShortageRecord> OwnShortages { get; } =
            new SortedDictionary<PlaceCommodityKey, ShortageRecord>();
        public SortedDictionary<PlaceCommodityKey, ShortageRecord> RivalShortages { get; } =
            new SortedDictionary<PlaceCommodityKey, ShortageRecord>();
        public SortedSet<ActorKey> ObservedPeers { get; } = new SortedSet<ActorKey>();
        public Dictionary<CommitmentKey, (DeliveryReceiptRecord Receipt, ActorKey? IssuerActor)> FulfilledDeliveries { get; } =
            new Dictionary<CommitmentKey, (DeliveryReceiptRecord, ActorKey?)>();
        private readonly HashSet<PlaceKey> _ownShortagePlaces = new HashSet<PlaceKey>();
        private readonly StrategicPoliticalView _politicalView;

        public SchemeKnowledgeReader(
            StrategicFactsView facts,
            int minConfidenceBps,
            long maxRecordAgeMinutes,
            StrategicPoliticalView politicalView = null)
        {
            _politicalView = politicalView;
            var delegated = new HashSet<PlaceKey>(facts.DelegatedPlaces);
            var ownMarketTimes = new Dictionary<PlaceCommodityKey, long>();
            var rivalMarketTimes = new Dictionary<PlaceCommodityKey, long>();
            var ownShortageTimes = new Dictionary<PlaceCommodityKey, long>();
            var rivalShortageTimes = new Dictionary<PlaceCommodityKey, long>();

            for (int i = 0; i < facts.Knowledge.Count; i++)
            {
                StrategicRecord record = facts.Knowledge[i];
                if (record.IsCarriedCopy ||
                    record.OriginCell != facts.Cell ||
                    record.OriginalIssuedAt > facts.Now)
                {
                    continue;
                }

                long ageMinutes = facts.Now.Value - record.OriginalIssuedAt.Value;
                if (ageMinutes > maxRecordAgeMinutes)
                {
                    continue;
                }

                if (ToBps(record.Confidence) < minConfidenceBps)
                {
                    continue;
                }

                if (record.IssuerActor.HasValue && record.IssuerActor.Value != facts.Actor)
                {
                    ObservedPeers.Add(record.IssuerActor.Value);
                }

                PlaceKey issuerPlace = record.Id.IssuerPlace;
                long issuedAt = record.OriginalIssuedAt.Value;
                bool isOwnPlace = delegated.Contains(issuerPlace);

                if (record.Payload is MarketReportRecord mr)
                {
                    if (mr.BuyPrice > mr.SellPrice)
                    {
                        continue;
                    }

                    var key = new PlaceCommodityKey(issuerPlace, mr.Commodity);
                    if (isOwnPlace)
                    {
                        if (!ownMarketTimes.TryGetValue(key, out long prevAt) || issuedAt >= prevAt)
                        {
                            ownMarketTimes[key] = issuedAt;
                            OwnMarkets[key] = new ObservedMarketEntry(issuerPlace, record.IssuerActor, mr, issuedAt);
                        }
                    }
                    else if (record.IssuerActor.HasValue && record.IssuerActor.Value != facts.Actor)
                    {
                        if (!rivalMarketTimes.TryGetValue(key, out long prevAt) || issuedAt >= prevAt)
                        {
                            rivalMarketTimes[key] = issuedAt;
                            RivalMarkets[key] = new ObservedMarketEntry(issuerPlace, record.IssuerActor, mr, issuedAt);
                        }
                    }
                }
                else if (record.Payload is ShortageRecord sr)
                {
                    var key = new PlaceCommodityKey(issuerPlace, sr.Commodity);
                    if (isOwnPlace)
                    {
                        if (!ownShortageTimes.TryGetValue(key, out long prevAt) || issuedAt >= prevAt)
                        {
                            ownShortageTimes[key] = issuedAt;
                            OwnShortages[key] = sr;
                            _ownShortagePlaces.Add(issuerPlace);
                        }
                    }
                    else if (record.IssuerActor.HasValue && record.IssuerActor.Value != facts.Actor)
                    {
                        if (!rivalShortageTimes.TryGetValue(key, out long prevAt) || issuedAt >= prevAt)
                        {
                            rivalShortageTimes[key] = issuedAt;
                            RivalShortages[key] = sr;
                        }
                    }
                }
                else if (record.Payload is DeliveryReceiptRecord dr &&
                         dr.Commitment.HasValue &&
                         dr.Succeeded &&
                         dr.DeliveredUnits > 0L)
                {
                    FulfilledDeliveries[dr.Commitment.Value] = (dr, record.IssuerActor);
                }
            }
        }

        public bool HasOwnShortageAt(PlaceKey place) => _ownShortagePlaces.Contains(place);

        public bool HasObservedOwnMarket(PlaceKey place, CommodityKey commodity)
        {
            return OwnMarkets.ContainsKey(new PlaceCommodityKey(place, commodity));
        }

        public bool TryGetOwnMarket(PlaceKey place, CommodityKey commodity, out ObservedMarketEntry entry)
        {
            return OwnMarkets.TryGetValue(new PlaceCommodityKey(place, commodity), out entry);
        }

        public bool TryFindBestRivalMarket(CommodityKey commodity, out ObservedMarketEntry best)
        {
            best = null;
            foreach (var kvp in RivalMarkets)
            {
                if (kvp.Key.Commodity != commodity || kvp.Value.Report.ReportedStock <= 0L)
                {
                    continue;
                }

                if (_politicalView != null &&
                    kvp.Value.IssuerActor.HasValue &&
                    _politicalView.IsEmbargoedOrHostile(kvp.Value.IssuerActor.Value))
                {
                    continue;
                }

                if (best == null || kvp.Value.Report.SellPrice < best.Report.SellPrice)
                {
                    best = kvp.Value;
                }
            }

            return best != null;
        }

        private static int ToBps(double confidence)
        {
            if (double.IsNaN(confidence) || confidence <= 0.0) return 0;
            if (confidence >= 1.0) return 10000;
            return (int)Math.Round(confidence * 10000.0, MidpointRounding.AwayFromZero);
        }
    }

    private readonly Dictionary<OfficeKey, OfficeSchemeState> _officeStates = new Dictionary<OfficeKey, OfficeSchemeState>();
    private StrategicPoliticalView _politicalView;

    public FactionStrategicProfile Profile { get; }
    public SchemeBrainConfig Config { get; }
    public string BrainKind => BrainKindValue;
    public ActorKey? PreferredHostileTarget { get; private set; }

    public void SetPoliticalView(StrategicPoliticalView view)
    {
        _politicalView = view;
    }

    public bool IsTradeAllowedWith(ActorKey actor)
    {
        return _politicalView == null || !_politicalView.IsEmbargoedOrHostile(actor);
    }

    public StrategicSchemeBrain(FactionStrategicProfile profile, SchemeBrainConfig config)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        Config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public bool TryGetOfficeSnapshot(OfficeKey office, out OfficeSchemeSnapshot snapshot)
    {
        if (_officeStates.TryGetValue(office, out OfficeSchemeState state))
        {
            snapshot = state.ToSnapshot(Profile.DominantAxis);
            return true;
        }

        snapshot = null;
        return false;
    }

    public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
    {
        if (facts == null)
        {
            throw new ArgumentNullException(nameof(facts));
        }

        if (!_officeStates.TryGetValue(facts.Office, out OfficeSchemeState state))
        {
            state = new OfficeSchemeState(facts.Office, facts.Cell);
            _officeStates[facts.Office] = state;
        }

        var delegatedSet = new HashSet<PlaceKey>(facts.DelegatedPlaces);
        state.AppliedToolingOptions.RemoveWhere(k => !delegatedSet.Contains(k.Place));
        state.PendingAppliedToolingOptions.RemoveWhere(k => !delegatedSet.Contains(k.Place));

        if (facts.DelegatedPlaces.Count == 0)
        {
            if (state.Phase != SchemePhase.Cooldown)
            {
                state.ActiveScheme = null;
                state.ActiveCommitment = null;
                state.Phase = SchemePhase.Idle;
                state.PhaseEnteredTick = facts.Tick;
            }

            return Array.AsReadOnly(Array.Empty<StrategicOrderDraft>());
        }

        var reader = new SchemeKnowledgeReader(facts, Config.MinConfidenceBps, Config.MaxRecordAgeMinutes, _politicalView);
        PreferredHostileTarget = ComputePreferredHostileTarget(facts.Actor);
        var drafts = new List<StrategicOrderDraft>();

        if (state.Phase == SchemePhase.Cooldown)
        {
            if (facts.Tick - state.PhaseEnteredTick >= Config.CooldownTicks)
            {
                ResetToIdle(state, facts.Tick);
            }
            else
            {
                return Array.AsReadOnly(Array.Empty<StrategicOrderDraft>());
            }
        }

        if (state.Phase == SchemePhase.Idle)
        {
            StartScheme(state, facts, reader);
        }

        if (state.Phase == SchemePhase.Prepare)
        {
            RunPreparePhase(state, facts, reader, drafts);
        }
        else if (state.Phase == SchemePhase.Commit)
        {
            RunCommitPhase(state, facts, reader, drafts);
        }
        else if (state.Phase == SchemePhase.Monitor)
        {
            RunMonitorPhase(state, facts, reader, drafts);
        }
        else if (state.Phase == SchemePhase.Close)
        {
            RunClosePhase(state, facts, reader, drafts);
        }

        return Array.AsReadOnly(drafts.ToArray());
    }

    private void StartScheme(OfficeSchemeState state, StrategicFactsView facts, SchemeKnowledgeReader reader)
    {
        StrategicSchemeKind scheme = SelectScheme(state, reader);
        ResolveTarget(scheme, facts, reader, out PlaceKey targetPlace, out CommodityKey? targetCommodity, out ActorKey? counterparty);

        state.ActiveScheme = scheme;
        state.Phase = SchemePhase.Prepare;
        state.PhaseEnteredTick = facts.Tick;
        state.TargetPlace = targetPlace;
        state.TargetCommodity = targetCommodity;
        state.TargetCounterparty = counterparty;
        state.ActiveCommitment = null;
        state.CommittedEscrowAmount = 0L;
        state.SettlementAttempts = 0;
        state.ToolingAttempts = 0;
        state.ConcessionEmitted = false;
        state.MonitorBandAdjusted = false;
        state.PrepareOrdersEmitted = false;
        state.ObservedFulfillment = false;
        state.FulfilledBy = null;
        state.NextToolingOptionIndex = 0;
        state.PendingAppliedToolingOptions.Clear();
    }

    private ActorKey? ComputePreferredHostileTarget(ActorKey selfActor)
    {
        if (_politicalView == null)
        {
            return null;
        }

        // 1. Lowest-standing embargoed or hostile peer takes top priority.
        ActorKey? worstHostile = null;
        int worstScore = int.MaxValue;
        foreach (var kv in _politicalView.Standings)
        {
            if (kv.Key == selfActor) continue;
            if (!kv.Value.Embargoed &&
                kv.Value.Relationship != FactionRelationship.Hostile &&
                kv.Value.Relationship != FactionRelationship.Hated)
            {
                continue;
            }

            if (kv.Value.Score < worstScore ||
                (kv.Value.Score == worstScore && worstHostile.HasValue && kv.Key.CompareTo(worstHostile.Value) < 0))
            {
                worstScore = kv.Value.Score;
                worstHostile = kv.Key;
            }
        }
        if (worstHostile.HasValue)
        {
            return worstHostile.Value;
        }

        // 2. Highest-priority blamed target from Aetherlight facts (verified proof sorted ahead of trusted rumor).
        for (int i = 0; i < _politicalView.BlamedTargets.Count; i++)
        {
            ActorKey blamed = _politicalView.BlamedTargets[i];
            if (blamed != selfActor)
            {
                return blamed;
            }
        }

        // 3. Qualifying open bounty against a non-friendly actor (Score <= 0 or high reward >= 2 * MinEscrowReward).
        long highRewardThreshold = Math.Max(1L, Config.MinEscrowReward) * 2L;
        ActorKey? bestBountyTarget = null;
        long bestBountyReward = -1L;
        for (int i = 0; i < _politicalView.OpenBounties.Count; i++)
        {
            var bounty = _politicalView.OpenBounties[i];
            if (bounty.Target == selfActor || bounty.Issuer == selfActor) continue;
            if (bounty.EscrowReward < Config.MinEscrowReward) continue;
            int score = _politicalView.ScoreOf(bounty.Target);
            if (score <= 0 || bounty.EscrowReward >= highRewardThreshold)
            {
                if (bounty.EscrowReward > bestBountyReward)
                {
                    bestBountyReward = bounty.EscrowReward;
                    bestBountyTarget = bounty.Target;
                }
            }
        }

        return bestBountyTarget;
    }

    private StrategicSchemeKind SelectScheme(OfficeSchemeState state, SchemeKnowledgeReader reader)
    {
        if (_politicalView != null && PreferredHostileTarget.HasValue)
        {
            return Profile.DominantAxis == StrategicDoctrineAxis.Covert
                ? StrategicSchemeKind.FacilitySabotageContract
                : StrategicSchemeKind.ReclamationRetaliation;
        }

        return Profile.DominantAxis switch
        {
            StrategicDoctrineAxis.IndustrialMilitant => StrategicSchemeKind.ReclamationRetaliation,
            StrategicDoctrineAxis.Covert => StrategicSchemeKind.FacilitySabotageContract,
            StrategicDoctrineAxis.Artisanal => StrategicSchemeKind.QualityToolingProtection,
            _ => SelectCommercialScheme(state, reader)
        };
    }

    private static StrategicSchemeKind SelectCommercialScheme(OfficeSchemeState state, SchemeKnowledgeReader reader)
    {
        if (state.LastCompletedScheme == StrategicSchemeKind.PredatorySupplySqueeze)
        {
            return StrategicSchemeKind.SupplierLockIn;
        }

        if (reader.RivalMarkets.Count > 0)
        {
            return StrategicSchemeKind.PredatorySupplySqueeze;
        }

        return StrategicSchemeKind.SupplierLockIn;
    }

    private void ResolveTarget(
        StrategicSchemeKind scheme,
        StrategicFactsView facts,
        SchemeKnowledgeReader reader,
        out PlaceKey targetPlace,
        out CommodityKey? targetCommodity,
        out ActorKey? counterparty)
    {
        targetPlace = facts.DelegatedPlaces[0];
        targetCommodity = null;
        counterparty = reader.ObservedPeers.Count > 0 ? reader.ObservedPeers.Min : (ActorKey?)null;
        if ((scheme == StrategicSchemeKind.ReclamationRetaliation || scheme == StrategicSchemeKind.FacilitySabotageContract) &&
            PreferredHostileTarget.HasValue)
        {
            counterparty = PreferredHostileTarget.Value;
        }

        var delegatedSet = new HashSet<PlaceKey>(facts.DelegatedPlaces);

        if (scheme == StrategicSchemeKind.QualityToolingProtection)
        {
            for (int i = 0; i < Config.OwnToolingOptions.Count; i++)
            {
                FacilityToolingOption opt = Config.OwnToolingOptions[i];
                if (delegatedSet.Contains(opt.Place))
                {
                    targetPlace = opt.Place;
                    break;
                }
            }
        }

        if (scheme == StrategicSchemeKind.PredatorySupplySqueeze)
        {
            foreach (var kvp in reader.OwnMarkets)
            {
                if (kvp.Key.Place == targetPlace || delegatedSet.Contains(kvp.Key.Place))
                {
                    if (Config.BaseBands.ContainsKey(kvp.Key.Commodity) &&
                        reader.TryFindBestRivalMarket(kvp.Key.Commodity, out ObservedMarketEntry rival))
                    {
                        targetPlace = kvp.Key.Place;
                        targetCommodity = kvp.Key.Commodity;
                        if (rival.IssuerActor.HasValue && rival.IssuerActor.Value != facts.Actor)
                        {
                            counterparty = rival.IssuerActor.Value;
                        }
                        return;
                    }
                }
            }
        }

        // Prefer a delegated market matching targetPlace first, especially one with a shortage
        foreach (var kvp in reader.OwnShortages)
        {
            if (delegatedSet.Contains(kvp.Key.Place) &&
                Config.BaseBands.ContainsKey(kvp.Key.Commodity) &&
                reader.HasObservedOwnMarket(kvp.Key.Place, kvp.Key.Commodity))
            {
                targetPlace = kvp.Key.Place;
                targetCommodity = kvp.Key.Commodity;
                return;
            }
        }

        foreach (var kvp in reader.OwnMarkets)
        {
            if (kvp.Key.Place == targetPlace && Config.BaseBands.ContainsKey(kvp.Key.Commodity))
            {
                targetCommodity = kvp.Key.Commodity;
                return;
            }
        }

        foreach (var kvp in reader.OwnMarkets)
        {
            if (delegatedSet.Contains(kvp.Key.Place) && Config.BaseBands.ContainsKey(kvp.Key.Commodity))
            {
                targetPlace = kvp.Key.Place;
                targetCommodity = kvp.Key.Commodity;
                return;
            }
        }
    }

    private void RunPreparePhase(
        OfficeSchemeState state,
        StrategicFactsView facts,
        SchemeKnowledgeReader reader,
        List<StrategicOrderDraft> drafts)
    {
        PlaceKey place = ResolveLiveDelegatedPlace(state, facts);
        CommodityKey? commodity = state.TargetCommodity;
        StrategicSchemeKind scheme = state.ActiveScheme ?? StrategicSchemeKind.SupplierLockIn;
        bool stayInPrepareForTooling = false;

        if (scheme == StrategicSchemeKind.QualityToolingProtection)
        {
            if (!state.PrepareOrdersEmitted)
            {
                TryEmitObservedPriceBand(state, facts, reader, place, commodity, liftBps: 1000, targetLiftBps: 1500, drafts);
                state.PrepareOrdersEmitted = true;
            }

            stayInPrepareForTooling = TryEmitToolingOption(state, facts, drafts);
        }
        else if (!state.PrepareOrdersEmitted)
        {
            state.PrepareOrdersEmitted = true;
            if (scheme == StrategicSchemeKind.PredatorySupplySqueeze)
            {
                TryEmitObservedPriceBand(state, facts, reader, place, commodity, liftBps: 3000, targetLiftBps: 5000, drafts);
                if (commodity.HasValue &&
                    drafts.Count < Config.MaxOrdersPerTick &&
                    reader.TryFindBestRivalMarket(commodity.Value, out ObservedMarketEntry rival))
                {
                    long qty = Math.Min(Config.MaxOrderQuantity, rival.Report.ReportedStock);
                    if (qty > 0L)
                    {
                        long limitPrice = Math.Max(rival.Report.SellPrice, Config.BaseBands[commodity.Value].MaxPrice);
                        AddDraft(state, facts, drafts, new TradeOrder(place, TradeSide.Buy, commodity.Value, qty, limitPrice));
                    }
                }
            }
            else if (scheme == StrategicSchemeKind.SupplierLockIn)
            {
                TryEmitObservedPriceBand(state, facts, reader, place, commodity, liftBps: 1500, targetLiftBps: 3000, drafts);
                TryEmitConsolidationHaul(state, facts, reader, place, commodity, drafts);
            }
            else if (scheme == StrategicSchemeKind.ReclamationRetaliation)
            {
                TryEmitObservedPriceBand(state, facts, reader, place, commodity, liftBps: 2000, targetLiftBps: 4000, drafts);
                TryEmitConsolidationHaul(state, facts, reader, place, commodity, drafts);
                TryEmitDistressedConcession(state, facts, reader, drafts);
            }
            else if (scheme == StrategicSchemeKind.FacilitySabotageContract)
            {
                int lift = reader.RivalShortages.Count > 0 ? 1500 : 500;
                int targetLift = reader.RivalShortages.Count > 0 ? 2000 : 500;
                TryEmitObservedPriceBand(state, facts, reader, place, commodity, liftBps: lift, targetLiftBps: targetLift, drafts);
            }
        }

        if (stayInPrepareForTooling && (facts.Tick - state.PhaseEnteredTick + 1L) < Config.PhaseTimeoutTicks)
        {
            return;
        }

        foreach (var appliedKey in state.PendingAppliedToolingOptions)
        {
            state.AppliedToolingOptions.Add(appliedKey);
        }
        state.PendingAppliedToolingOptions.Clear();

        state.Phase = SchemePhase.Commit;
        state.PhaseEnteredTick = facts.Tick;
    }

    private void RunCommitPhase(
        OfficeSchemeState state,
        StrategicFactsView facts,
        SchemeKnowledgeReader reader,
        List<StrategicOrderDraft> drafts)
    {
        PlaceKey place = ResolveLiveDelegatedPlace(state, facts);
        StrategicSchemeKind scheme = state.ActiveScheme ?? StrategicSchemeKind.SupplierLockIn;

        if (Config.MaxEscrowReward > 0L && drafts.Count < Config.MaxOrdersPerTick)
        {
            long escrowReward = ComputeEscrowReward(scheme);
            if (escrowReward > 0L)
            {
                ActorKey? counterparty = state.TargetCounterparty.HasValue && state.TargetCounterparty.Value != facts.Actor
                    ? state.TargetCounterparty.Value
                    : (ActorKey?)null;
                FictionalMinutes dueAt = facts.Now.Add(new TickMinutes(Config.ObligationHorizonMinutes));

                CommodityKey? obCommodity = null;
                long obQuantity = 0L;
                if (scheme != StrategicSchemeKind.FacilitySabotageContract && state.TargetCommodity.HasValue)
                {
                    obCommodity = state.TargetCommodity.Value;
                    obQuantity = Math.Max(1L, Math.Min(Config.MaxOrderQuantity, 5L));
                }

                var post = new PostObligationOrder(
                    issuingPlace: place,
                    commitmentKind: CommitmentKind.Obligation,
                    counterparty: counterparty,
                    dueAt: dueAt,
                    period: null,
                    dormancy: DormancyPolicy.SettleFromEscrow,
                    dormancyRecipient: null,
                    commodity: obCommodity,
                    quantity: obQuantity,
                    escrowReward: escrowReward,
                    escrowCell: facts.Cell);

                StrategicOrderDraft draft = AddDraft(state, facts, drafts, post);
                state.ActiveCommitment = draft.Commitment;
                state.CommittedEscrowAmount = escrowReward;
                state.SettlementAttempts = 0;
            }
        }

        state.Phase = SchemePhase.Monitor;
        state.PhaseEnteredTick = facts.Tick;
    }

    private void RunMonitorPhase(
        OfficeSchemeState state,
        StrategicFactsView facts,
        SchemeKnowledgeReader reader,
        List<StrategicOrderDraft> drafts)
    {
        PlaceKey place = ResolveLiveDelegatedPlace(state, facts);
        long ticksInPhase = facts.Tick - state.PhaseEnteredTick;

        if (state.ActiveScheme == StrategicSchemeKind.FacilitySabotageContract &&
            !state.MonitorBandAdjusted &&
            reader.RivalShortages.Count > 0 &&
            state.TargetCommodity.HasValue)
        {
            if (TryEmitObservedPriceBand(state, facts, reader, place, state.TargetCommodity, liftBps: 2000, targetLiftBps: 2500, drafts))
            {
                state.MonitorBandAdjusted = true;
            }
        }

        if (state.ActiveCommitment.HasValue &&
            reader.FulfilledDeliveries.TryGetValue(state.ActiveCommitment.Value, out var fulfilled))
        {
            state.ObservedFulfillment = true;
            if (fulfilled.IssuerActor.HasValue && fulfilled.IssuerActor.Value != facts.Actor)
            {
                state.FulfilledBy = fulfilled.IssuerActor.Value;
            }
        }

        int monitorDuration = Math.Min(2, Config.PhaseTimeoutTicks);
        if (ticksInPhase >= monitorDuration)
        {
            if (state.ActiveCommitment.HasValue)
            {
                state.Phase = SchemePhase.Close;
                state.PhaseEnteredTick = facts.Tick;
            }
            else
            {
                CompleteSchemeToCooldown(state, facts.Tick);
            }
        }
    }

    private void RunClosePhase(
        OfficeSchemeState state,
        StrategicFactsView facts,
        SchemeKnowledgeReader reader,
        List<StrategicOrderDraft> drafts)
    {
        if (!state.ActiveCommitment.HasValue)
        {
            CompleteSchemeToCooldown(state, facts.Tick);
            return;
        }

        CommitmentKey activeKey = state.ActiveCommitment.Value;
        bool stillActive = IsCommitmentActiveForOffice(state, facts, activeKey);
        if (!stillActive)
        {
            CompleteSchemeToCooldown(state, facts.Tick);
            return;
        }

        if (reader.FulfilledDeliveries.TryGetValue(activeKey, out var fulfilled))
        {
            state.ObservedFulfillment = true;
            if (fulfilled.IssuerActor.HasValue && fulfilled.IssuerActor.Value != facts.Actor)
            {
                state.FulfilledBy = fulfilled.IssuerActor.Value;
            }
        }

        int retriesUsed = Math.Max(0, state.SettlementAttempts - 1);
        if (state.SettlementAttempts > 0 && retriesUsed >= Config.MaxSettlementRetries)
        {
            CompleteSchemeToCooldown(state, facts.Tick);
            return;
        }

        if (drafts.Count >= Config.MaxOrdersPerTick)
        {
            return;
        }

        PlaceKey place = ResolveLiveDelegatedPlace(state, facts);
        StrategicSchemeKind scheme = state.ActiveScheme ?? StrategicSchemeKind.SupplierLockIn;

        CommitmentStatus finalStatus;
        ActorKey? settledBy;
        long paidAmount;
        string reasonCode;

        if (scheme == StrategicSchemeKind.FacilitySabotageContract)
        {
            finalStatus = CommitmentStatus.Cancelled;
            settledBy = null;
            paidAmount = 0L;
            reasonCode = "sabotage-scaffold-cancel";
        }
        else if (state.ObservedFulfillment)
        {
            ActorKey? payee = state.FulfilledBy ?? state.TargetCounterparty;
            if (payee.HasValue && payee.Value != facts.Actor && state.CommittedEscrowAmount > 0L)
            {
                finalStatus = CommitmentStatus.Discharged;
                settledBy = payee.Value;
                paidAmount = Math.Max(1L, state.CommittedEscrowAmount / 2L);
                reasonCode = "scheme-settled";
            }
            else
            {
                finalStatus = CommitmentStatus.Cancelled;
                settledBy = null;
                paidAmount = 0L;
                reasonCode = "scheme-closed-refund";
            }
        }
        else
        {
            finalStatus = CommitmentStatus.Cancelled;
            settledBy = null;
            paidAmount = 0L;
            reasonCode = "scheme-expired-unfulfilled";
        }

        var settle = new ContractSettlementOrder(place, finalStatus, settledBy, paidAmount, reasonCode);
        AddDraftWithCommitment(state, facts, drafts, activeKey, settle);
        state.SettlementAttempts++;
    }

    private static void CompleteSchemeToCooldown(OfficeSchemeState state, long tick)
    {
        if (state.ActiveScheme.HasValue)
        {
            state.LastCompletedScheme = state.ActiveScheme;
            state.CompletedSchemes++;
        }

        state.ActiveCommitment = null;
        state.Phase = SchemePhase.Cooldown;
        state.PhaseEnteredTick = tick;
    }

    private static void ResetToIdle(OfficeSchemeState state, long tick)
    {
        state.ActiveScheme = null;
        state.TargetPlace = null;
        state.TargetCommodity = null;
        state.TargetCounterparty = null;
        state.ActiveCommitment = null;
        state.CommittedEscrowAmount = 0L;
        state.SettlementAttempts = 0;
        state.ToolingAttempts = 0;
        state.ConcessionEmitted = false;
        state.MonitorBandAdjusted = false;
        state.PrepareOrdersEmitted = false;
        state.ObservedFulfillment = false;
        state.FulfilledBy = null;
        state.NextToolingOptionIndex = 0;
        state.PendingAppliedToolingOptions.Clear();
        state.Phase = SchemePhase.Idle;
        state.PhaseEnteredTick = tick;
    }

    private static PlaceKey ResolveLiveDelegatedPlace(OfficeSchemeState state, StrategicFactsView facts)
    {
        if (state.TargetPlace.HasValue)
        {
            for (int i = 0; i < facts.DelegatedPlaces.Count; i++)
            {
                if (facts.DelegatedPlaces[i] == state.TargetPlace.Value)
                {
                    return state.TargetPlace.Value;
                }
            }
        }

        PlaceKey fallback = facts.DelegatedPlaces[0];
        state.TargetPlace = fallback;
        return fallback;
    }

    private bool TryEmitObservedPriceBand(
        OfficeSchemeState state,
        StrategicFactsView facts,
        SchemeKnowledgeReader reader,
        PlaceKey place,
        CommodityKey? commodity,
        int liftBps,
        int targetLiftBps,
        List<StrategicOrderDraft> drafts)
    {
        if (!commodity.HasValue || drafts.Count >= Config.MaxOrdersPerTick)
        {
            return false;
        }

        if (!reader.HasObservedOwnMarket(place, commodity.Value) ||
            !Config.BaseBands.TryGetValue(commodity.Value, out PriceBand baseBand))
        {
            return false;
        }

        long minPrice = LiftBps(baseBand.MinPrice, liftBps);
        long maxPrice = Math.Max(minPrice, LiftBps(baseBand.MaxPrice, liftBps));
        long targetStock = LiftBps(baseBand.TargetStock, targetLiftBps);
        AddDraft(state, facts, drafts, new PriceBandOrder(place, commodity.Value, minPrice, maxPrice, targetStock));
        return true;
    }

    private bool TryEmitToolingOption(
        OfficeSchemeState state,
        StrategicFactsView facts,
        List<StrategicOrderDraft> drafts)
    {
        if (state.ToolingAttempts >= Config.MaxToolingRetries || drafts.Count >= Config.MaxOrdersPerTick)
        {
            return false;
        }

        var delegated = new HashSet<PlaceKey>(facts.DelegatedPlaces);
        var eligible = new List<FacilityToolingOption>();
        for (int i = 0; i < Config.OwnToolingOptions.Count; i++)
        {
            FacilityToolingOption candidate = Config.OwnToolingOptions[i];
            if (!delegated.Contains(candidate.Place))
            {
                continue;
            }

            var key = (candidate.Place, candidate.SlotOrdinal, candidate.RecipeKey);
            if (!state.AppliedToolingOptions.Contains(key))
            {
                eligible.Add(candidate);
            }
        }

        if (eligible.Count == 0)
        {
            return false;
        }

        FacilityToolingOption opt = eligible[state.NextToolingOptionIndex % eligible.Count];
        state.NextToolingOptionIndex++;

        var order = new FacilitySettingOrder(
            new FacilitySlot(opt.Place, opt.SlotOrdinal),
            opt.RecipeKey,
            opt.Mode,
            opt.CertifyOutput);
        AddDraft(state, facts, drafts, order);
        state.ToolingAttempts++;
        state.PendingAppliedToolingOptions.Add((opt.Place, opt.SlotOrdinal, opt.RecipeKey));

        return state.ToolingAttempts < Config.MaxToolingRetries;
    }

    private void TryEmitConsolidationHaul(
        OfficeSchemeState state,
        StrategicFactsView facts,
        SchemeKnowledgeReader reader,
        PlaceKey destination,
        CommodityKey? commodity,
        List<StrategicOrderDraft> drafts)
    {
        if (!commodity.HasValue || facts.DelegatedPlaces.Count < 2 || drafts.Count >= Config.MaxOrdersPerTick)
        {
            return;
        }

        if (!Config.BaseBands.TryGetValue(commodity.Value, out PriceBand baseBand))
        {
            return;
        }

        for (int i = 0; i < facts.DelegatedPlaces.Count; i++)
        {
            PlaceKey donor = facts.DelegatedPlaces[i];
            if (donor == destination)
            {
                continue;
            }

            if (!reader.TryGetOwnMarket(donor, commodity.Value, out ObservedMarketEntry donorMarket))
            {
                continue;
            }

            long surplus = donorMarket.Report.ReportedStock - baseBand.TargetStock;
            if (surplus <= 0L)
            {
                continue;
            }

            long qty = Math.Min(Config.MaxOrderQuantity, surplus);
            if (qty > 0L)
            {
                AddDraft(
                    state,
                    facts,
                    drafts,
                    new HaulOrder(donor, destination, commodity.Value, qty, null, Array.Empty<RecordId>()));
                return;
            }
        }
    }

    private void TryEmitDistressedConcession(
        OfficeSchemeState state,
        StrategicFactsView facts,
        SchemeKnowledgeReader reader,
        List<StrategicOrderDraft> drafts)
    {
        if (!Config.AllowAssetConcession ||
            state.ConcessionEmitted ||
            state.ConcessionsEmitted >= Config.MaxConcessionsPerOffice ||
            facts.DelegatedPlaces.Count <= 1 ||
            drafts.Count >= Config.MaxOrdersPerTick)
        {
            return;
        }

        PlaceKey? concedePlace = null;
        for (int i = 0; i < facts.DelegatedPlaces.Count; i++)
        {
            PlaceKey candidate = facts.DelegatedPlaces[i];
            if (!Config.ProtectedPlaces.Contains(candidate) && reader.HasOwnShortageAt(candidate))
            {
                concedePlace = candidate;
                break;
            }
        }

        if (!concedePlace.HasValue)
        {
            return;
        }

        ActorKey? recipient = null;
        for (int i = 0; i < Config.EligibleConcessionRecipients.Count; i++)
        {
            ActorKey peer = Config.EligibleConcessionRecipients[i];
            if (peer != facts.Actor &&
                reader.ObservedPeers.Contains(peer) &&
                (_politicalView == null || !_politicalView.IsEmbargoedOrHostile(peer)))
            {
                recipient = peer;
                break;
            }
        }

        if (!recipient.HasValue)
        {
            return;
        }

        AddDraft(state, facts, drafts, new TransferOwnershipOrder(concedePlace.Value, recipient.Value, receivingOffice: null));
        state.ConcessionEmitted = true;
        state.ConcessionsEmitted++;

        if (state.TargetPlace == concedePlace.Value)
        {
            for (int i = 0; i < facts.DelegatedPlaces.Count; i++)
            {
                if (facts.DelegatedPlaces[i] != concedePlace.Value)
                {
                    state.TargetPlace = facts.DelegatedPlaces[i];
                    break;
                }
            }
        }
    }

    private long ComputeEscrowReward(StrategicSchemeKind scheme)
    {
        if (Config.MaxEscrowReward <= 0L)
        {
            return 0L;
        }

        long min = Math.Max(1L, Config.MinEscrowReward);
        long max = Config.MaxEscrowReward;
        if (min >= max)
        {
            return max;
        }

        int weightBps = scheme switch
        {
            StrategicSchemeKind.PredatorySupplySqueeze => Profile.Weights.CommercialBps,
            StrategicSchemeKind.SupplierLockIn => Profile.Weights.CommercialBps,
            StrategicSchemeKind.ReclamationRetaliation => Profile.Weights.IndustrialMilitantBps,
            StrategicSchemeKind.QualityToolingProtection => Profile.Weights.ArtisanalBps,
            StrategicSchemeKind.FacilitySabotageContract => Profile.Weights.CovertBps,
            _ => 5000
        };

        return min + ((max - min) * weightBps) / 10000L;
    }

    private static bool IsCommitmentActiveForOffice(OfficeSchemeState state, StrategicFactsView facts, CommitmentKey key)
    {
        for (int i = 0; i < facts.ActiveCommitments.Count; i++)
        {
            CommitmentRecord c = facts.ActiveCommitments[i];
            if (c.Key == key &&
                c.Status == CommitmentStatus.Active &&
                c.Key.CommandId.StartsWith(state.CommitmentPrefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static StrategicOrderDraft AddDraft(
        OfficeSchemeState state,
        StrategicFactsView facts,
        List<StrategicOrderDraft> drafts,
        StrategicOrderPayload payload)
    {
        uint index = (uint)drafts.Count;
        var orderId = new OrderId(facts.Office, $"sch-{state.OfficeHash:x16}-t{facts.Tick}", index);
        var commitment = new CommitmentKey(facts.Actor, $"{state.CommitmentPrefix}{facts.Tick}", index);
        var draft = new StrategicOrderDraft(orderId, commitment, payload);
        drafts.Add(draft);
        return draft;
    }

    private static StrategicOrderDraft AddDraftWithCommitment(
        OfficeSchemeState state,
        StrategicFactsView facts,
        List<StrategicOrderDraft> drafts,
        CommitmentKey commitment,
        StrategicOrderPayload payload)
    {
        uint index = (uint)drafts.Count;
        var orderId = new OrderId(facts.Office, $"sch-{state.OfficeHash:x16}-t{facts.Tick}", index);
        var draft = new StrategicOrderDraft(orderId, commitment, payload);
        drafts.Add(draft);
        return draft;
    }

    private static long LiftBps(long value, int bps)
    {
        if (value <= 0L)
        {
            return 0L;
        }

        return (value * (10000L + bps) + 9999L) / 10000L;
    }
}
