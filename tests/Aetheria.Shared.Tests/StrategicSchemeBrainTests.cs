using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GameCult.Caching;
using GameCult.Njordr;
using GameCult.Valhalla;
using Xunit;

public sealed class StrategicSchemeBrainTests
{
    private static string Root => TestCatalog.FindRepoRoot();

    private sealed class RecordingSchemeBrain : IStrategicBrain
    {
        private readonly StrategicSchemeBrain _inner;

        public List<StrategicFactsView> ObservedFacts { get; } = new List<StrategicFactsView>();
        public List<(long Tick, OfficeKey Office, StrategicOrderDraft Draft)> EmittedDrafts { get; } =
            new List<(long, OfficeKey, StrategicOrderDraft)>();
        public List<DeliveryReceiptRecord> ObservedReceipts { get; } = new List<DeliveryReceiptRecord>();
        public List<OwnershipChangedRecord> ObservedTransfers { get; } = new List<OwnershipChangedRecord>();
        public HashSet<RecordId> SeenRecordIds { get; } = new HashSet<RecordId>();

        public string BrainKind => _inner.BrainKind;
        public StrategicSchemeBrain Inner => _inner;

        public RecordingSchemeBrain(StrategicSchemeBrain inner)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        }

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
        {
            ObservedFacts.Add(facts);
            for (int i = 0; i < facts.Knowledge.Count; i++)
            {
                StrategicRecord rec = facts.Knowledge[i];
                if (!SeenRecordIds.Add(rec.Id))
                {
                    continue;
                }

                if (rec.Payload is DeliveryReceiptRecord receipt)
                {
                    ObservedReceipts.Add(receipt);
                }
                else if (rec.Payload is OwnershipChangedRecord transfer)
                {
                    ObservedTransfers.Add(transfer);
                }
            }

            IReadOnlyList<StrategicOrderDraft> drafts = _inner.Decide(facts);
            for (int i = 0; i < drafts.Count; i++)
            {
                EmittedDrafts.Add((facts.Tick, facts.Office, drafts[i]));
            }

            return drafts;
        }
    }

    private sealed class ScriptedBrain : IStrategicBrain
    {
        private readonly Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> _decide;

        public string BrainKind { get; }

        public ScriptedBrain(string brainKind, Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> decide)
        {
            BrainKind = brainKind;
            _decide = decide;
        }

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts) => _decide(facts);
    }

    private static VerseConfig CreateShortConfig(int sideCount, long maxTicks, string codeRev = "s0-r3-test")
    {
        string catalogRev = AetheriaStrategicHost.ComputeBootedCatalogSha256(Root);
        string ontologyDigest = AetheriaStrategicHost.ComputeOntologyDigest(sideCount);
        return new VerseConfig(
            verseId: AetheriaStrategicHost.DefaultVerseId,
            revision: AetheriaStrategicHost.DefaultVerseRev,
            leagueId: AetheriaStrategicHost.DefaultLeagueId,
            codeRev: codeRev,
            catalogRev: catalogRev,
            hostClass: HostDeterminismClass.Current(),
            roster: VerseRosterSpec.Symmetric(sideCount, unitsPerSide: 1, roleId: "contender"),
            maxSimSeconds: maxTicks * RegionClock.Span,
            fixedDt: RegionClock.Span,
            cpuBudgetMs: 0.0,
            cpuPolicy: CpuBudgetPolicy.Advisory,
            ontologyDigest: ontologyDigest);
    }

    private static MatchFixture CreateFixture(int sideCount, int seed, string bot0 = "scheme-0", string bot1 = "scheme-1")
    {
        var sides = new SideSpec[sideCount];
        var botIds = new string[sideCount];
        for (int s = 0; s < sideCount; s++)
        {
            sides[s] = new SideSpec("contender", 1);
            botIds[s] = s == 0 ? bot0 : (s == 1 ? bot1 : $"bot-{s}");
        }

        return new MatchFixture(0, "demo-terminus", seed, string.Empty, sides, botIds);
    }

    [Fact]
    public void DoctrineWeights_SeparateAllFourArchetypes_AndGuardNullsAndZeroAllegiance()
    {
        var piratesInf2 = new Faction
        {
            InfluenceDistance = 2,
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Detection,
                Grace = 8f,
                ComplySpeed = 0f,
                Combatant = new RoleDoctrine { RangeExponent = 0.50f, MinHitProbability = 0.15f }
            }
        };
        FactionStrategicProfile pInf2 = FactionStrategicProfile.FromFaction(piratesInf2);
        Assert.Equal(StrategicDoctrineAxis.Covert, pInf2.DominantAxis);
        Assert.Equal(6116, pInf2.Weights.CommercialBps);
        Assert.Equal(2637, pInf2.Weights.IndustrialMilitantBps);
        Assert.Equal(4212, pInf2.Weights.ArtisanalBps);
        Assert.Equal(7316, pInf2.Weights.CovertBps);

        var piratesInf4 = new Faction
        {
            InfluenceDistance = 4,
            Doctrine = piratesInf2.Doctrine
        };
        FactionStrategicProfile pInf4 = FactionStrategicProfile.FromFaction(piratesInf4);
        Assert.Equal(StrategicDoctrineAxis.Covert, pInf4.DominantAxis);
        Assert.Equal(6283, pInf4.Weights.CommercialBps);
        Assert.Equal(2804, pInf4.Weights.IndustrialMilitantBps);
        Assert.Equal(4212, pInf4.Weights.ArtisanalBps);
        Assert.Equal(7316, pInf4.Weights.CovertBps);

        var piratesHostile = new Faction
        {
            InfluenceDistance = 4,
            Doctrine = piratesInf2.Doctrine,
            Relations = new Dictionary<CultRecordRef<Faction>, FactionRelationship>
            {
                [new CultRecordRef<Faction>(new CultRecordKey("00000000000000000000000000000001"))] = FactionRelationship.Hostile
            }
        };
        FactionStrategicProfile pHost = FactionStrategicProfile.FromFaction(piratesHostile);
        Assert.Equal(StrategicDoctrineAxis.Covert, pHost.DominantAxis);
        Assert.Equal(4783, pHost.Weights.CommercialBps);
        Assert.Equal(3470, pHost.Weights.IndustrialMilitantBps);
        Assert.Equal(4212, pHost.Weights.ArtisanalBps);
        Assert.Equal(8316, pHost.Weights.CovertBps);

        var zhestokost = new Faction
        {
            InfluenceDistance = 3,
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Trespass,
                Grace = 6f,
                ComplySpeed = 10f,
                Combatant = new RoleDoctrine { RangeExponent = 0.05f, MinHitProbability = 0.05f }
            }
        };
        FactionStrategicProfile pZhe = FactionStrategicProfile.FromFaction(zhestokost);
        Assert.Equal(StrategicDoctrineAxis.IndustrialMilitant, pZhe.DominantAxis);
        Assert.Equal(3566, pZhe.Weights.CommercialBps);
        Assert.Equal(8062, pZhe.Weights.IndustrialMilitantBps);
        Assert.Equal(3837, pZhe.Weights.ArtisanalBps);
        Assert.Equal(1541, pZhe.Weights.CovertBps);

        var lucent = new Faction
        {
            InfluenceDistance = 3,
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Detection,
                Grace = 2f,
                ComplySpeed = 0f,
                Combatant = new RoleDoctrine { RangeExponent = 0.25f, MinHitProbability = 0.30f }
            }
        };
        FactionStrategicProfile pLuc = FactionStrategicProfile.FromFaction(lucent);
        Assert.Equal(StrategicDoctrineAxis.Commercial, pLuc.DominantAxis);
        Assert.Equal(7550, pLuc.Weights.CommercialBps);
        Assert.Equal(2991, pLuc.Weights.IndustrialMilitantBps);
        Assert.Equal(4775, pLuc.Weights.ArtisanalBps);
        Assert.Equal(3458, pLuc.Weights.CovertBps);

        var aero = new Faction
        {
            InfluenceDistance = 3,
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Detection,
                Grace = 0f,
                ComplySpeed = 0f,
                Combatant = new RoleDoctrine { RangeExponent = 0.25f, MinHitProbability = 0.05f }
            }
        };
        FactionStrategicProfile pAero = FactionStrategicProfile.FromFaction(aero);
        Assert.Equal(StrategicDoctrineAxis.Commercial, pAero.DominantAxis);
        Assert.Equal(6500, pAero.Weights.CommercialBps);
        Assert.Equal(3929, pAero.Weights.IndustrialMilitantBps);
        Assert.Equal(3837, pAero.Weights.ArtisanalBps);
        Assert.Equal(2658, pAero.Weights.CovertBps);

        var syndicate = new Faction
        {
            InfluenceDistance = 3,
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Identified,
                Grace = 2f,
                ComplySpeed = 0f,
                Combatant = new RoleDoctrine { RangeExponent = 0.45f, MinHitProbability = 0.25f }
            },
            Allegiance = new Dictionary<CultRecordRef<Faction>, float>
            {
                [new CultRecordRef<Faction>(new CultRecordKey("00000000000000000000000000000002"))] = 0.5f
            }
        };
        FactionStrategicProfile pSyn = FactionStrategicProfile.FromFaction(syndicate);
        Assert.Equal(StrategicDoctrineAxis.Commercial, pSyn.DominantAxis);
        Assert.Equal(8550, pSyn.Weights.CommercialBps);
        Assert.Equal(1612, pSyn.Weights.IndustrialMilitantBps);
        Assert.Equal(5587, pSyn.Weights.ArtisanalBps);
        Assert.Equal(3875, pSyn.Weights.CovertBps);

        var artisanal = new Faction
        {
            InfluenceDistance = 3,
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Provoked,
                Grace = 0f,
                ComplySpeed = 0f,
                Combatant = new RoleDoctrine { RangeExponent = 0.25f, MinHitProbability = 0.35f }
            },
            Assembly = new AssemblyDistribution { Mean = 0.85f, StandardDeviation = 0.05f }
        };
        FactionStrategicProfile pArt = FactionStrategicProfile.FromFaction(artisanal);
        Assert.Equal(StrategicDoctrineAxis.Artisanal, pArt.DominantAxis);
        Assert.Equal(8795, pArt.Weights.ArtisanalBps);
        Assert.Equal(7000, pArt.Weights.CommercialBps);
        Assert.Equal(1904, pArt.Weights.IndustrialMilitantBps);
        Assert.Equal(1758, pArt.Weights.CovertBps);

        // Null Doctrine, Assembly, Relations, Personality, Allegiance with explicit 0f entries
        var k1 = new CultRecordKey("00000000000000000000000000000010");
        var k2 = new CultRecordKey("00000000000000000000000000000011");
        var k3 = new CultRecordKey("00000000000000000000000000000012");
        var megiddo = new Faction
        {
            InfluenceDistance = 4,
            Doctrine = null,
            Assembly = null,
            Relations = null,
            Personality = null,
            Allegiance = new Dictionary<CultRecordRef<Faction>, float>
            {
                [new CultRecordRef<Faction>(k1)] = 0.9f,
                [new CultRecordRef<Faction>(k2)] = 0.0f,
                [new CultRecordRef<Faction>(k3)] = 0.0f
            }
        };
        FactionStrategicProfile pMeg = FactionStrategicProfile.FromFaction(megiddo);
        Assert.Equal(StrategicDoctrineAxis.Commercial, pMeg.DominantAxis);
        Assert.Equal(3000, pMeg.AllegianceBps); // mean(0.9, 0.0, 0.0) = 0.3 -> 3000 bps
        Assert.Equal(6833, pMeg.Weights.CommercialBps);
        Assert.Equal(3824, pMeg.Weights.IndustrialMilitantBps);
        Assert.Equal(4025, pMeg.Weights.ArtisanalBps);
        Assert.Equal(2658, pMeg.Weights.CovertBps);

        // NaN inside Allegiance converts to 0 per entry without poisoning valid entries
        var megiddoWithNaN = new Faction
        {
            InfluenceDistance = 4,
            Allegiance = new Dictionary<CultRecordRef<Faction>, float>
            {
                [new CultRecordRef<Faction>(k1)] = 0.9f,
                [new CultRecordRef<Faction>(k2)] = float.NaN,
                [new CultRecordRef<Faction>(k3)] = 0.0f
            }
        };
        FactionStrategicProfile pMegNaN = FactionStrategicProfile.FromFaction(megiddoWithNaN);
        Assert.Equal(3000, pMegNaN.AllegianceBps);

        // Null Combatant inside non-null Doctrine
        var nullCombatant = new Faction
        {
            InfluenceDistance = 4,
            Doctrine = new FactionDoctrine { EngageOn = EngageOn.Detection, Combatant = null },
            Assembly = null
        };
        FactionStrategicProfile pNullComb = FactionStrategicProfile.FromFaction(nullCombatant);
        Assert.Equal(StrategicDoctrineAxis.Commercial, pNullComb.DominantAxis);

        // F8-safe Personality basis blends deterministically regardless of insertion order
        var attrA = new CultRecordKey("000000000000000000000000000000a1");
        var attrB = new CultRecordKey("000000000000000000000000000000b2");
        var basis = new Dictionary<CultRecordKey, SchemeDoctrineWeights>
        {
            [attrA] = new SchemeDoctrineWeights(0, 0, 5000, 0),
            [attrB] = new SchemeDoctrineWeights(2000, 0, 0, 3000)
        };
        var fOrder1 = new Faction
        {
            InfluenceDistance = 3,
            Personality = new Dictionary<CultRecordRef<PersonalityAttribute>, float>
            {
                [new CultRecordRef<PersonalityAttribute>(attrA)] = 0.8f,
                [new CultRecordRef<PersonalityAttribute>(attrB)] = -0.5f
            }
        };
        var fOrder2 = new Faction
        {
            InfluenceDistance = 3,
            Personality = new Dictionary<CultRecordRef<PersonalityAttribute>, float>
            {
                [new CultRecordRef<PersonalityAttribute>(attrB)] = -0.5f,
                [new CultRecordRef<PersonalityAttribute>(attrA)] = 0.8f
            }
        };
        FactionStrategicProfile p1 = FactionStrategicProfile.FromFaction(fOrder1, basis);
        FactionStrategicProfile p2 = FactionStrategicProfile.FromFaction(fOrder2, basis);
        Assert.Equal(p1.Weights, p2.Weights);
        Assert.True(p1.Weights.ArtisanalBps > pNullComb.Weights.ArtisanalBps);
    }

    [Fact]
    public void DemoTerminus_TwoRealFactions_ChooseDistinctSchemes_ZeroRejections_AndEmitRecords()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 30, codeRev: "s0-demo-proof");
        MatchFixture fixture = CreateFixture(sideCount: 2, seed: 1);
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
            AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root).BaseBands;
        var emptyBasis = new Dictionary<CultRecordKey, SchemeDoctrineWeights>();

        var spies = new RecordingSchemeBrain[2];
        var profiles = new FactionStrategicProfile[2];
        int quoteChanges = 0;

        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(fixture, (sideId, faction, eligiblePeers, protectedPlaces) =>
        {
            profiles[sideId] = FactionStrategicProfile.FromFaction(faction, emptyBasis);
            var schemeCfg = new SchemeBrainConfig(
                baseBands: baseBands,
                minConfidenceBps: 5000,
                maxOrderQuantity: 10L,
                minEscrowReward: 50L,
                maxEscrowReward: 250L,
                phaseTimeoutTicks: 8,
                cooldownTicks: 3,
                maxSettlementRetries: 2,
                maxToolingRetries: 1,
                allowAssetConcession: false,
                eligibleConcessionRecipients: eligiblePeers,
                protectedPlaces: protectedPlaces,
                ownToolingOptions: Array.Empty<FacilityToolingOption>());
            return spies[sideId] = new RecordingSchemeBrain(new StrategicSchemeBrain(profiles[sideId], schemeCfg));
        });

        AetheriaNjordrWorld world = host.World;
        Assert.NotEqual(profiles[0].DominantAxis, profiles[1].DominantAxis);

        world.PriceQuoteChanged += (_, _, _) => quoteChanges++;

        bool sawLockedEscrowSide0 = false;
        bool sawLockedEscrowSide1 = false;
        long maxRunTicks = 24L;
        for (long t = 1; t <= maxRunTicks; t++)
        {
            host.Step(RegionClock.Span, decisionMeter: null);
            Assert.Empty(world.LastTickRejections);
            Assert.True(world.Ledger.VerifyConservation());

            foreach (var emitted in spies[0].EmittedDrafts)
            {
                if (emitted.Draft.Payload is PostObligationOrder &&
                    world.Ledger.TryGetEscrow(emitted.Draft.Commitment, out EscrowHold hold) &&
                    hold != null &&
                    hold.Amount > 0L)
                {
                    sawLockedEscrowSide0 = true;
                }
            }

            foreach (var emitted in spies[1].EmittedDrafts)
            {
                if (emitted.Draft.Payload is PostObligationOrder &&
                    world.Ledger.TryGetEscrow(emitted.Draft.Commitment, out EscrowHold hold) &&
                    hold != null &&
                    hold.Amount > 0L)
                {
                    sawLockedEscrowSide1 = true;
                }
            }

            // Stop cleanly once both sides have completed >= 1 full scheme cycle and released all escrows
            if (t >= 12L &&
                AllOfficesSettled(world, spies[0], 0) &&
                AllOfficesSettled(world, spies[1], 1))
            {
                break;
            }
        }

        Assert.True(sawLockedEscrowSide0, "Expected real Sol escrow to lock for side 0 during scheme Commit/Monitor phases.");
        Assert.True(sawLockedEscrowSide1, "Expected real Sol escrow to lock for side 1 during scheme Commit/Monitor phases.");
        Assert.True(quoteChanges > 0, "Expected PriceBandOrder to move real PriceQuote bids/asks.");

        // Zero leaked escrow at end of completed cycles
        var allPostedCommitments = spies[0].EmittedDrafts
            .Concat(spies[1].EmittedDrafts)
            .Where(d => d.Draft.Payload is PostObligationOrder)
            .Select(d => d.Draft.Commitment)
            .Distinct()
            .ToList();
        Assert.NotEmpty(allPostedCommitments);
        foreach (CommitmentKey ck in allPostedCommitments)
        {
            Assert.False(world.Ledger.TryGetEscrow(ck, out _), $"Escrow leaked for commitment '{ck}'.");
        }

        // Verify distinct initial StrategicSchemeKinds across sides 0 and 1
        StrategicSchemeKind? side0Scheme = GetFirstOfficeScheme(world, spies[0].Inner, 0);
        StrategicSchemeKind? side1Scheme = GetFirstOfficeScheme(world, spies[1].Inner, 1);
        Assert.True(side0Scheme.HasValue && side1Scheme.HasValue);
        Assert.NotEqual(side0Scheme.Value, side1Scheme.Value);

        // Verify real DeliveryReceiptRecords emitted; FacilitySabotageContract cancels with PaidAmount = 0 refund
        var allReceipts = spies[0].ObservedReceipts
            .Concat(spies[1].ObservedReceipts)
            .GroupBy(r => (r.Order, r.Commitment))
            .Select(g => g.First())
            .ToList();
        Assert.NotEmpty(allReceipts);
        Assert.All(allReceipts, r => Assert.True(r.Succeeded));

        var sabotageSettlements = spies[0].EmittedDrafts
            .Concat(spies[1].EmittedDrafts)
            .Where(d => d.Draft.Payload is ContractSettlementOrder cs && cs.ReasonCode == "sabotage-scaffold-cancel")
            .ToList();
        Assert.NotEmpty(sabotageSettlements);

        // Zero fake payouts on unfulfilled commitments (both sabotage and unfulfilled non-sabotage cancel with PaidAmount=0)
        var allSettlementOrders = spies[0].EmittedDrafts
            .Concat(spies[1].EmittedDrafts)
            .Where(d => d.Draft.Payload is ContractSettlementOrder)
            .Select(d => (ContractSettlementOrder)d.Draft.Payload)
            .ToList();
        Assert.NotEmpty(allSettlementOrders);
        Assert.All(allSettlementOrders, cs =>
        {
            Assert.Equal(CommitmentStatus.Cancelled, cs.FinalStatus);
            Assert.Null(cs.SettledBy);
            Assert.Equal(0L, cs.PaidAmount);
        });
        foreach (var item in sabotageSettlements)
        {
            var cs = (ContractSettlementOrder)item.Draft.Payload;
            Assert.Equal(CommitmentStatus.Cancelled, cs.FinalStatus);
            Assert.Null(cs.SettledBy);
            Assert.Equal(0L, cs.PaidAmount);

            Assert.True(host.Gate.TryGetCommitment(item.Draft.Commitment, out CommitmentRecord rec));
            Assert.Equal(CommitmentStatus.Cancelled, rec.Status);

            DeliveryReceiptRecord receipt = Assert.Single(allReceipts, r => r.Commitment == item.Draft.Commitment);
            Assert.True(receipt.Succeeded);
            Assert.Equal(0L, receipt.SettledAmount);
        }

        Assert.Equal(0.0, host.ReadMetrics(0)["orders_denied"]);
        Assert.Equal(0.0, host.ReadMetrics(1)["orders_denied"]);
    }

    [Fact]
    public void ArtisanalScheme_IssuesFacilitySetting_AndConservativeBand()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 20, codeRev: "s0-artisanal");
        MatchFixture fixture = CreateFixture(sideCount: 2, seed: 1);
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
            AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root).BaseBands;

        // First discover an idle non-raw retoolable facility slot owned by side 0 in a contested cell
        PlaceKey targetPlace;
        int targetOrdinal;
        CultRecordKey altRecipeKey;
        using (var probeHost = new AetheriaStrategicHost(Root, cfg))
        {
            probeHost.InitializeForFixture(fixture, new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
            (targetPlace, targetOrdinal, _, altRecipeKey) = FindContestedRetoolableFacility(probeHost.World, probeHost.World.GetSideActor(0));
        }

        var artisanalFaction = new Faction
        {
            InfluenceDistance = 3,
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Provoked,
                Grace = 0f,
                ComplySpeed = 0f,
                Combatant = new RoleDoctrine { RangeExponent = 0.25f, MinHitProbability = 0.35f }
            },
            Assembly = new AssemblyDistribution { Mean = 0.85f, StandardDeviation = 0.05f }
        };
        FactionStrategicProfile artisanalProfile = FactionStrategicProfile.FromFaction(artisanalFaction);
        Assert.Equal(StrategicDoctrineAxis.Artisanal, artisanalProfile.DominantAxis);

        var commercialFaction = new Faction
        {
            InfluenceDistance = 3,
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Identified,
                Grace = 2f,
                ComplySpeed = 0f,
                Combatant = new RoleDoctrine { RangeExponent = 0.45f, MinHitProbability = 0.25f }
            },
            Allegiance = new Dictionary<CultRecordRef<Faction>, float>
            {
                [new CultRecordRef<Faction>(new CultRecordKey("00000000000000000000000000000002"))] = 0.5f
            }
        };
        FactionStrategicProfile commercialProfile = FactionStrategicProfile.FromFaction(commercialFaction);
        Assert.Equal(StrategicDoctrineAxis.Commercial, commercialProfile.DominantAxis);

        RecordingSchemeBrain artisanalSpy = null;
        RecordingSchemeBrain commercialSpy = null;

        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(fixture, (sideId, _, eligiblePeers, protectedPlaces) =>
        {
            if (sideId == 0)
            {
                var artCfg = new SchemeBrainConfig(
                    baseBands: baseBands,
                    minConfidenceBps: 5000,
                    maxOrderQuantity: 10L,
                    minEscrowReward: 50L,
                    maxEscrowReward: 200L,
                    phaseTimeoutTicks: 8,
                    cooldownTicks: 3,
                    maxSettlementRetries: 2,
                    maxToolingRetries: 1,
                    allowAssetConcession: false,
                    eligibleConcessionRecipients: eligiblePeers,
                    protectedPlaces: protectedPlaces,
                    ownToolingOptions: new[]
                    {
                        new FacilityToolingOption(targetPlace, targetOrdinal, AetheriaNjordrWorld.ToRecipeImportKey(altRecipeKey), QualityMode.Good, certifyOutput: false)
                    });
                return artisanalSpy = new RecordingSchemeBrain(new StrategicSchemeBrain(artisanalProfile, artCfg));
            }

            var comCfg = new SchemeBrainConfig(
                baseBands: baseBands,
                minConfidenceBps: 5000,
                maxOrderQuantity: 10L,
                minEscrowReward: 50L,
                maxEscrowReward: 200L,
                phaseTimeoutTicks: 8,
                cooldownTicks: 3,
                maxSettlementRetries: 2,
                maxToolingRetries: 1,
                allowAssetConcession: false,
                eligibleConcessionRecipients: eligiblePeers,
                protectedPlaces: protectedPlaces,
                ownToolingOptions: Array.Empty<FacilityToolingOption>());
            return commercialSpy = new RecordingSchemeBrain(new StrategicSchemeBrain(commercialProfile, comCfg));
        });

        for (long t = 1; t <= 12L; t++)
        {
            host.Step(RegionClock.Span, decisionMeter: null);
            Assert.Empty(host.World.LastTickRejections);
        }

        // Verify FacilitySettingOrder emitted (capped at MaxToolingRetries = 1) and station retooled
        var targetOffice = AetheriaNjordrWorld.OfficeKeyFor(host.World.GetSideActor(0), host.World.GetPlaceCell(targetPlace));
        var facilityOrders = artisanalSpy.EmittedDrafts
            .Where(d => d.Office == targetOffice && d.Draft.Payload is FacilitySettingOrder)
            .ToList();
        Assert.Single(facilityOrders);
        Assert.True(artisanalSpy.Inner.TryGetOfficeSnapshot(targetOffice, out OfficeSchemeSnapshot artSnap));
        Assert.True(artSnap.ToolingAttempts <= 1);

        OrbitalEntity targetStation = host.World.GetStationEntity(targetPlace);
        EquippableItem retooledUnit = GetFacilityAtOrdinal(host.World.Cache, targetStation, targetOrdinal);
        Assert.Equal(altRecipeKey, retooledUnit.Tooling.Key);

        // Verify Artisanal PriceBand lift is strictly narrower than PredatorySupplySqueeze on the same base band
        PriceBandOrder artBand = (PriceBandOrder)artisanalSpy.EmittedDrafts
            .First(d => d.Office == targetOffice && d.Draft.Payload is PriceBandOrder)
            .Draft.Payload;
        PriceBandOrder squeezeBand = (PriceBandOrder)commercialSpy.EmittedDrafts
            .First(d => d.Draft.Payload is PriceBandOrder)
            .Draft.Payload;

        PriceBand artBase = baseBands[artBand.Commodity];
        PriceBand squeezeBase = baseBands[squeezeBand.Commodity];
        Assert.True(artBand.MaxPrice * squeezeBase.MaxPrice < squeezeBand.MaxPrice * artBase.MaxPrice);
        Assert.True(artBand.TargetStock * squeezeBase.TargetStock < squeezeBand.TargetStock * artBase.TargetStock);

        // Verify unfulfilled escrowed replenishment cancelled with PaidAmount=0 refund (no fake payout)
        Assert.Contains(artisanalSpy.EmittedDrafts, d => d.Office == targetOffice && d.Draft.Payload is PostObligationOrder);
        var artSettlement = artisanalSpy.EmittedDrafts
            .Where(d => d.Office == targetOffice && d.Draft.Payload is ContractSettlementOrder)
            .Select(d => (ContractSettlementOrder)d.Draft.Payload)
            .FirstOrDefault();
        Assert.NotNull(artSettlement);
        Assert.Equal(CommitmentStatus.Cancelled, artSettlement.FinalStatus);
        Assert.Null(artSettlement.SettledBy);
        Assert.Equal(0L, artSettlement.PaidAmount);
        Assert.Equal("scheme-expired-unfulfilled", artSettlement.ReasonCode);
        Assert.NotEmpty(artisanalSpy.ObservedReceipts);
        Assert.Equal(0.0, host.ReadMetrics(0)["orders_denied"]);

        // Verify MaxToolingRetries = 2 retries across 2 Prepare ticks, lost-and-recovered place clears AppliedToolingOptions,
        // and ContractSettlementOrder only pays PaidAmount > 0 when a real DeliveryReceiptRecord (DeliveredUnits > 0) is observed.
        var unitActor = new ActorKey(new ImportKey("test.actor", "art-unit"));
        var peerActor = new ActorKey(new ImportKey("test.actor", "supplier"));
        var unitCell = new CellKey("art-cell");
        var unitOffice = new OfficeKey(unitActor, "office-art-cell");
        CommodityKey unitComm = baseBands.Keys.First();

        var retryCfg = new SchemeBrainConfig(
            baseBands: baseBands,
            minEscrowReward: 100L,
            maxEscrowReward: 100L,
            phaseTimeoutTicks: 8,
            cooldownTicks: 1,
            maxToolingRetries: 2,
            ownToolingOptions: new[]
            {
                new FacilityToolingOption(targetPlace, targetOrdinal, AetheriaNjordrWorld.ToRecipeImportKey(altRecipeKey))
            });
        var unitBrain = new StrategicSchemeBrain(artisanalProfile, retryCfg);

        var mrOwn = StrategicRecord.CreateOrigin(
            new RecordId(targetPlace, new FictionalMinutes(1), 0),
            unitActor,
            unitCell,
            1.0,
            KnowledgeSource.Witnessed(),
            new MarketReportRecord(unitComm, 10L, 80L, 100L, 0L));
        var mrPeer = StrategicRecord.CreateOrigin(
            new RecordId(new PlaceKey("peer-place"), new FictionalMinutes(1), 0),
            peerActor,
            unitCell,
            1.0,
            KnowledgeSource.Seen(unitActor),
            new MarketReportRecord(unitComm, 10L, 80L, 100L, 0L));

        // Tick 1 & 2: Prepare stays active across 2 ticks for MaxToolingRetries = 2
        IReadOnlyList<StrategicOrderDraft> t1Drafts = unitBrain.Decide(new StrategicFactsView(
            1, new FictionalMinutes(1), unitActor, unitOffice, unitCell, new[] { targetPlace }, new[] { mrOwn, mrPeer }, Array.Empty<CommitmentRecord>()));
        Assert.Contains(t1Drafts, d => d.Payload is FacilitySettingOrder);
        Assert.True(unitBrain.TryGetOfficeSnapshot(unitOffice, out OfficeSchemeSnapshot snapT1));
        Assert.Equal(SchemePhase.Prepare, snapT1.Phase);

        IReadOnlyList<StrategicOrderDraft> t2Drafts = unitBrain.Decide(new StrategicFactsView(
            2, new FictionalMinutes(2), unitActor, unitOffice, unitCell, new[] { targetPlace }, new[] { mrOwn, mrPeer }, Array.Empty<CommitmentRecord>()));
        Assert.Single(t2Drafts);
        Assert.IsType<FacilitySettingOrder>(t2Drafts[0].Payload);
        Assert.True(unitBrain.TryGetOfficeSnapshot(unitOffice, out OfficeSchemeSnapshot snapT2));
        Assert.Equal(SchemePhase.Commit, snapT2.Phase);
        Assert.Equal(2, snapT2.ToolingAttempts);

        // Tick 3: Commit posts escrowed obligation
        IReadOnlyList<StrategicOrderDraft> t3Drafts = unitBrain.Decide(new StrategicFactsView(
            3, new FictionalMinutes(3), unitActor, unitOffice, unitCell, new[] { targetPlace }, new[] { mrOwn, mrPeer }, Array.Empty<CommitmentRecord>()));
        CommitmentKey postedCk = Assert.Single(t3Drafts, d => d.Payload is PostObligationOrder).Commitment;
        var activeCommitment = new CommitmentRecord(
            postedCk, CommitmentKind.Obligation, peerActor, new FictionalMinutes(60), null, DormancyPolicy.SettleFromEscrow, null, 100L, unitCell, CommitmentStatus.Active);

        // Tick 4..5: Monitor observes real DeliveryReceiptRecord with DeliveredUnits > 0 -> Tick 6 Close pays PaidAmount > 0!
        var fulfillmentReceipt = StrategicRecord.CreateOrigin(
            new RecordId(new PlaceKey("peer-place"), new FictionalMinutes(4), 1),
            peerActor,
            unitCell,
            1.0,
            KnowledgeSource.Evidenced(),
            new DeliveryReceiptRecord(new OrderId(unitOffice, "ext-fill", 0), postedCk, unitComm, 5L, 0L, succeeded: true, "delivered"));
        unitBrain.Decide(new StrategicFactsView(
            4, new FictionalMinutes(4), unitActor, unitOffice, unitCell, new[] { targetPlace }, new[] { mrOwn, mrPeer, fulfillmentReceipt }, new[] { activeCommitment }));
        unitBrain.Decide(new StrategicFactsView(
            5, new FictionalMinutes(5), unitActor, unitOffice, unitCell, new[] { targetPlace }, new[] { mrOwn, mrPeer, fulfillmentReceipt }, new[] { activeCommitment }));
        IReadOnlyList<StrategicOrderDraft> t6Drafts = unitBrain.Decide(new StrategicFactsView(
            6, new FictionalMinutes(6), unitActor, unitOffice, unitCell, new[] { targetPlace }, new[] { mrOwn, mrPeer, fulfillmentReceipt }, new[] { activeCommitment }));
        var paidSettle = (ContractSettlementOrder)Assert.Single(t6Drafts, d => d.Payload is ContractSettlementOrder).Payload;
        Assert.Equal(CommitmentStatus.Discharged, paidSettle.FinalStatus);
        Assert.Equal(peerActor, paidSettle.SettledBy);
        Assert.True(paidSettle.PaidAmount > 0L);

        // Tick 7: Commitment leaves ActiveCommitments -> Cooldown; Tick 8: lose place -> clears AppliedToolingOptions
        unitBrain.Decide(new StrategicFactsView(
            7, new FictionalMinutes(7), unitActor, unitOffice, unitCell, new[] { targetPlace }, new[] { mrOwn, mrPeer }, Array.Empty<CommitmentRecord>()));
        unitBrain.Decide(new StrategicFactsView(
            8, new FictionalMinutes(8), unitActor, unitOffice, unitCell, Array.Empty<PlaceKey>(), Array.Empty<StrategicRecord>(), Array.Empty<CommitmentRecord>()));
        IReadOnlyList<StrategicOrderDraft> recoveredDrafts = unitBrain.Decide(new StrategicFactsView(
            9, new FictionalMinutes(9), unitActor, unitOffice, unitCell, new[] { targetPlace }, new[] { mrOwn, mrPeer }, Array.Empty<CommitmentRecord>()));
        Assert.Contains(recoveredDrafts, d => d.Payload is FacilitySettingOrder);
    }

    [Fact]
    public void DistressedConcession_SharedCellNonCapital_EmitsOwnershipChanged()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 15, codeRev: "s0-concession");
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
            AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root).BaseBands;

        int? foundSeed = null;
        CellKey contestedSharedCell = default;
        PlaceKey capitalPlace = default;
        PlaceKey seedTransferPlace = default;
        PlaceKey distressedCandidatePlace = default;

        using (var scanner = new AetheriaStrategicHost(Root, cfg))
        {
            for (int seed = 1; seed <= 32; seed++)
            {
                scanner.InitializeForFixture(CreateFixture(2, seed), new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
                AetheriaNjordrWorld w = scanner.World;
                ActorKey s0 = w.GetSideActor(0);
                PlaceKey? cap0 = w.GetSideCapital(0);
                if (!cap0.HasValue) continue;

                foreach (CellKey cell in w.ContestedCells)
                {
                    IReadOnlyList<PlaceKey> places = w.GetPlacesInCell(cell);
                    var s0Places = places.Where(p => w.GetStationOwner(p) == s0).ToList();
                    var s0NonCap = s0Places.Where(p => p != cap0.Value).ToList();
                    if (s0Places.Count >= 3 && s0NonCap.Count >= 2)
                    {
                        PlaceKey withDemand = s0NonCap.FirstOrDefault(p =>
                        {
                            OrbitalEntity ent = w.GetStationEntity(p);
                            return ent.Equipment.Any(eq =>
                                eq.Behaviors.Any(b => b is Habitation) ||
                                (!Tooling.IsRawDesign(w.Cache, eq.EquippableItem.Data.Key) && eq.Behaviors.Any(b => b is Facility)));
                        });
                        if (withDemand.IsEmpty) continue;

                        foundSeed = seed;
                        contestedSharedCell = cell;
                        capitalPlace = cap0.Value;
                        distressedCandidatePlace = withDemand;
                        seedTransferPlace = s0NonCap.First(p => p != withDemand);
                        break;
                    }
                }

                if (foundSeed.HasValue) break;
            }
        }

        Assert.True(foundSeed.HasValue, "Expected a DemoTerminus seed in 1..32 with >=3 side-0 stations (>=2 non-capital, one with Facility/Habitation) in one contested cell.");

        var militantProfile = FactionStrategicProfile.FromWeights(
            new SchemeDoctrineWeights(commercialBps: 2000, industrialMilitantBps: 8500, artisanalBps: 2000, covertBps: 2000),
            influenceDistance: 3,
            engageOn: EngageOn.Trespass);

        // Negative check: healthy stations (zero ShortageRecords) must NOT be conceded even with AllowAssetConcession = true
        {
            var actor = new ActorKey(new ImportKey("test.actor", "healthy"));
            var peer = new ActorKey(new ImportKey("test.actor", "peer"));
            var cell = new CellKey("healthy-cell");
            var office = new OfficeKey(actor, "office-healthy-cell");
            var cap = new PlaceKey("cap-place");
            var outpost = new PlaceKey("healthy-outpost");
            CommodityKey comm = baseBands.Keys.First();

            var healthyBrain = new StrategicSchemeBrain(militantProfile, new SchemeBrainConfig(
                baseBands: baseBands,
                allowAssetConcession: true,
                eligibleConcessionRecipients: new[] { peer },
                protectedPlaces: new HashSet<PlaceKey> { cap }));

            var rCap = StrategicRecord.CreateOrigin(new RecordId(cap, new FictionalMinutes(1), 0), actor, cell, 1.0, KnowledgeSource.Witnessed(), new MarketReportRecord(comm, 10L, 90L, 110L, 0L));
            var rOut = StrategicRecord.CreateOrigin(new RecordId(outpost, new FictionalMinutes(1), 0), actor, cell, 1.0, KnowledgeSource.Witnessed(), new MarketReportRecord(comm, 10L, 90L, 110L, 0L));
            var rPeer = StrategicRecord.CreateOrigin(new RecordId(new PlaceKey("peer-p"), new FictionalMinutes(1), 0), peer, cell, 1.0, KnowledgeSource.Seen(actor), new MarketReportRecord(comm, 10L, 90L, 110L, 0L));

            IReadOnlyList<StrategicOrderDraft> healthyDrafts = healthyBrain.Decide(new StrategicFactsView(
                1, new FictionalMinutes(1), actor, office, cell, new[] { cap, outpost }, new[] { rCap, rOut, rPeer }, Array.Empty<CommitmentRecord>()));
            Assert.DoesNotContain(healthyDrafts, d => d.Payload is TransferOwnershipOrder);
        }

        RecordingSchemeBrain side0Spy = null;
        RecordingSchemeBrain side1Spy = null;
        IStrategicBrain side0GateBrain = null;

        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(CreateFixture(2, foundSeed.Value), (sideId, faction, eligiblePeers, protectedPlaces) =>
        {
            if (sideId == 0)
            {
                var schemeCfg = new SchemeBrainConfig(
                    baseBands: baseBands,
                    minConfidenceBps: 5000,
                    maxOrderQuantity: 10L,
                    minEscrowReward: 50L,
                    maxEscrowReward: 150L,
                    phaseTimeoutTicks: 8,
                    cooldownTicks: 3,
                    maxSettlementRetries: 2,
                    maxToolingRetries: 1,
                    allowAssetConcession: true,
                    eligibleConcessionRecipients: eligiblePeers,
                    protectedPlaces: protectedPlaces);
                side0Spy = new RecordingSchemeBrain(new StrategicSchemeBrain(militantProfile, schemeCfg));
                ActorKey recipientSide1 = eligiblePeers[0];
                // StationDeck deals non-entrance zones to a single faction, so seed side 1 into the cell on tick 1
                // via a normal TransferOwnershipOrder before StrategicSchemeBrain starts deciding on tick 2+.
                return side0GateBrain = new ScriptedBrain("seed-then-scheme", facts =>
                {
                    if (facts.Tick == 1 && facts.Cell == contestedSharedCell)
                    {
                        return new[]
                        {
                            new StrategicOrderDraft(
                                new OrderId(facts.Office, "seed-shared-t1", 0),
                                new CommitmentKey(facts.Actor, "seed-shared-c-t1", 0),
                                new TransferOwnershipOrder(seedTransferPlace, recipientSide1))
                        };
                    }

                    return facts.Tick >= 2 ? side0Spy.Decide(facts) : Array.Empty<StrategicOrderDraft>();
                });
            }

            var p1 = FactionStrategicProfile.FromFaction(faction);
            var cfg1 = new SchemeBrainConfig(
                baseBands: baseBands,
                minEscrowReward: 0L,
                maxEscrowReward: 0L,
                eligibleConcessionRecipients: eligiblePeers,
                protectedPlaces: protectedPlaces);
            return side1Spy = new RecordingSchemeBrain(new StrategicSchemeBrain(p1, cfg1));
        });

        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);
        ActorKey side1 = world.GetSideActor(1);
        OfficeKey side0Office = AetheriaNjordrWorld.OfficeKeyFor(side0, contestedSharedCell);
        OfficeKey side1Office = AetheriaNjordrWorld.OfficeKeyFor(side1, contestedSharedCell);
        Assert.NotNull(side0GateBrain);

        // Drain stock on distressedCandidatePlace (preserving bay/ledger parity) so Phase 2/3 emits a genuine ShortageRecord
        OrbitalEntity distressedEntity = world.GetStationEntity(distressedCandidatePlace);
        foreach (EquippedCargoBay bay in distressedEntity.CargoBays)
        {
            foreach (ItemInstance item in bay.Cargo.Keys.ToList())
            {
                if (item is ICommodityStack)
                {
                    bay.Remove(item);
                }
            }
        }
        foreach (CommodityKey ck in baseBands.Keys)
        {
            long stockBal = world.Ledger.GetStock(distressedCandidatePlace, ck);
            if (stockBal > 0L)
            {
                Assert.True(world.Ledger.TryCommit(new LedgerCommit("distress-clear", new LedgerOp[]
                {
                    new ConsumeStockOp(distressedCandidatePlace, ck, stockBal, StockSinkKind.Destruction, "distress-clear")
                })).Succeeded);
            }
        }

        for (long t = 1; t <= 12L; t++)
        {
            host.Step(RegionClock.Span, decisionMeter: null);
            Assert.Empty(world.LastTickRejections);
        }

        // ProtectedPlaces kept capital safe
        Assert.Equal(side0, world.GetStationOwner(capitalPlace));

        // TransferOwnershipOrder emitted by StrategicSchemeBrain itself ONLY for the distressed non-capital station
        var transferOrders = side0Spy.EmittedDrafts
            .Where(d => d.Office == side0Office && d.Draft.Payload is TransferOwnershipOrder)
            .Select(d => (TransferOwnershipOrder)d.Draft.Payload)
            .ToList();
        TransferOwnershipOrder transferOrder = Assert.Single(transferOrders);
        Assert.Equal(distressedCandidatePlace, transferOrder.Place);
        Assert.NotEqual(capitalPlace, transferOrder.Place);
        Assert.NotEqual(seedTransferPlace, transferOrder.Place);
        Assert.Equal(side1, transferOrder.NewOwner);

        PlaceKey concededPlace = transferOrder.Place;
        var ownershipRecord = side0Spy.ObservedTransfers
            .Concat(side1Spy.ObservedTransfers)
            .FirstOrDefault(r => r.Place == concededPlace && r.NewOwner == side1);
        Assert.NotNull(ownershipRecord);

        // Station owner + MarketBandConfig.Operator flipped
        Assert.Equal(side1, world.GetStationOwner(concededPlace));
        CommodityKey sampleComm = baseBands.Keys.First(c => world.Ledger.TryGetMarketConfig(concededPlace, c, out _));
        Assert.True(world.Ledger.TryGetMarketConfig(concededPlace, sampleComm, out MarketBandConfig marketCfg));
        Assert.Equal(side1, marketCfg.Operator);

        // Gate delegation updated (removed from side0Office, granted to side1Office)
        StrategicFactsView latestSide0Facts = side0Spy.ObservedFacts.Last(f => f.Office == side0Office);
        StrategicFactsView latestSide1Facts = side1Spy.ObservedFacts.Last(f => f.Office == side1Office);
        Assert.DoesNotContain(concededPlace, latestSide0Facts.DelegatedPlaces);
        Assert.Contains(concededPlace, latestSide1Facts.DelegatedPlaces);

        Assert.True(host.ReadMetrics(1)["transfers_applied"] >= 2.0);
        Assert.Equal(0.0, host.ReadMetrics(0)["orders_denied"]);
        Assert.Equal(0.0, host.ReadMetrics(1)["orders_denied"]);
    }

    [Fact]
    public void Determinism_AndMultiCellNoOmniscienceIsolation()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 14, codeRev: "s0-det");
        MatchFixture fixture = CreateFixture(sideCount: 2, seed: 3);
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
            AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root).BaseBands;

        var digestsRun1 = new List<ulong>();
        var digestsRun2 = new List<ulong>();

        using (var host1 = new AetheriaStrategicHost(Root, cfg))
        using (var host2 = new AetheriaStrategicHost(Root, cfg))
        {
            host1.InitializeForFixture(fixture, (_, faction, peers, prot) =>
                new StrategicSchemeBrain(FactionStrategicProfile.FromFaction(faction), new SchemeBrainConfig(baseBands, eligibleConcessionRecipients: peers, protectedPlaces: prot)));
            host2.InitializeForFixture(fixture, (_, faction, peers, prot) =>
                new StrategicSchemeBrain(FactionStrategicProfile.FromFaction(faction), new SchemeBrainConfig(baseBands, eligibleConcessionRecipients: peers, protectedPlaces: prot)));

            for (long t = 1; t <= 12L; t++)
            {
                host1.Step(RegionClock.Span, null);
                host2.Step(RegionClock.Span, null);
                digestsRun1.Add(host1.ComputeStateDigest());
                digestsRun2.Add(host2.ComputeStateDigest());
            }

            Assert.Equal(0.0, host1.ReadMetrics(0)["orders_denied"]);
            Assert.Equal(0.0, host1.ReadMetrics(1)["orders_denied"]);
            Assert.Equal(0.0, host2.ReadMetrics(0)["orders_denied"]);
            Assert.Equal(0.0, host2.ReadMetrics(1)["orders_denied"]);
        }

        Assert.Equal(digestsRun1, digestsRun2);

        // Multi-cell isolation on a single shared StrategicSchemeBrain instance
        var actor = new ActorKey(new ImportKey("test.actor", "shared"));
        var rival = new ActorKey(new ImportKey("test.actor", "rival"));
        var cellA = new CellKey("cell-a");
        var cellB = new CellKey("cell-b");
        var officeA = new OfficeKey(actor, "office-cell-a");
        var officeB = new OfficeKey(actor, "office-cell-b");
        var placeA = new PlaceKey("place-a");
        var placeB = new PlaceKey("place-b");
        var rivalPlaceB = new PlaceKey("rival-b");
        CommodityKey comm = baseBands.Keys.First();

        var profile = FactionStrategicProfile.FromWeights(new SchemeDoctrineWeights(8000, 2000, 2000, 2000));
        var schemeCfg = new SchemeBrainConfig(baseBands, cooldownTicks: 2);
        var brainClean = new StrategicSchemeBrain(profile, schemeCfg);
        var brainPerturbed = new StrategicSchemeBrain(profile, schemeCfg);

        var cellAOrderIdsClean = new List<OrderId>();
        var cellAOrderIdsPerturbed = new List<OrderId>();
        var cellASchemesClean = new List<StrategicSchemeKind?>();
        var cellASchemesPerturbed = new List<StrategicSchemeKind?>();

        for (long t = 1; t <= 8L; t++)
        {
            var now = new FictionalMinutes(t);
            var recA = StrategicRecord.CreateOrigin(
                new RecordId(placeA, now, 0),
                actor,
                cellA,
                1.0,
                KnowledgeSource.Witnessed(),
                new MarketReportRecord(comm, 15L, 90L, 110L, 0L));

            var factsAClean = new StrategicFactsView(t, now, actor, officeA, cellA, new[] { placeA }, new[] { recA }, Array.Empty<CommitmentRecord>());
            var factsAPerturbed = new StrategicFactsView(t, now, actor, officeA, cellA, new[] { placeA }, new[] { recA }, Array.Empty<CommitmentRecord>());

            var recBClean = StrategicRecord.CreateOrigin(
                new RecordId(placeB, now, 0),
                actor,
                cellB,
                1.0,
                KnowledgeSource.Witnessed(),
                new MarketReportRecord(comm, 15L, 90L, 110L, 0L));
            var recBRival = StrategicRecord.CreateOrigin(
                new RecordId(rivalPlaceB, now, 0),
                rival,
                cellB,
                1.0,
                KnowledgeSource.Seen(actor),
                new MarketReportRecord(comm, 25L, 80L, 95L, 5L));
            var recBShortage = StrategicRecord.CreateOrigin(
                new RecordId(placeB, now, 1),
                actor,
                cellB,
                1.0,
                KnowledgeSource.Witnessed(),
                new ShortageRecord(comm, null, 10L, "test-shortage"));

            var factsBClean = new StrategicFactsView(t, now, actor, officeB, cellB, new[] { placeB }, new[] { recBClean }, Array.Empty<CommitmentRecord>());
            var factsBPerturbed = new StrategicFactsView(t, now, actor, officeB, cellB, new[] { placeB }, new[] { recBClean, recBRival, recBShortage }, Array.Empty<CommitmentRecord>());

            brainClean.Decide(factsBClean);
            brainPerturbed.Decide(factsBPerturbed);

            IReadOnlyList<StrategicOrderDraft> draftsClean = brainClean.Decide(factsAClean);
            IReadOnlyList<StrategicOrderDraft> draftsPerturbed = brainPerturbed.Decide(factsAPerturbed);

            Assert.Equal(draftsClean.Count, draftsPerturbed.Count);
            for (int i = 0; i < draftsClean.Count; i++)
            {
                cellAOrderIdsClean.Add(draftsClean[i].Id);
                cellAOrderIdsPerturbed.Add(draftsPerturbed[i].Id);
                Assert.Equal(draftsClean[i].Commitment, draftsPerturbed[i].Commitment);
                Assert.Equal(draftsClean[i].Payload.Kind, draftsPerturbed[i].Payload.Kind);
            }

            Assert.True(brainClean.TryGetOfficeSnapshot(officeA, out OfficeSchemeSnapshot snapClean));
            Assert.True(brainPerturbed.TryGetOfficeSnapshot(officeA, out OfficeSchemeSnapshot snapPerturbed));
            Assert.Equal(snapClean.Phase, snapPerturbed.Phase);
            Assert.Equal(snapClean.ActiveScheme, snapPerturbed.ActiveScheme);
            cellASchemesClean.Add(snapClean.ActiveScheme);
            cellASchemesPerturbed.Add(snapPerturbed.ActiveScheme);
        }

        Assert.Equal(cellAOrderIdsClean, cellAOrderIdsPerturbed);
        Assert.Equal(cellASchemesClean, cellASchemesPerturbed);
    }

    [Fact]
    public void PostObligation_AndSettlement_RejectInvalidEscrow_AndFactoryLeak()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 15, codeRev: "s0-neg-escrow");
        MatchFixture fixture = CreateFixture(sideCount: 2, seed: 1);
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
            AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root).BaseBands;

        // 1. Factory throw leaves host cleanly reset (no leaked _world, _gate, or scratch run dir) and cleanly re-initializable
        var beforeDirs = new HashSet<string>(
            Directory.GetDirectories(Path.GetTempPath(), "aetheria-strategic-host-*"),
            StringComparer.OrdinalIgnoreCase);
        using (var leakHost = new AetheriaStrategicHost(Root, cfg))
        {
            var newDirs = Directory.GetDirectories(Path.GetTempPath(), "aetheria-strategic-host-*")
                .Where(d => !beforeDirs.Contains(d))
                .ToList();
            string hostScratch = Assert.Single(newDirs);

            Assert.Throws<InvalidOperationException>(() =>
                leakHost.InitializeForFixture(fixture, (sideId, _, _, _) =>
                {
                    if (sideId == 1) throw new InvalidOperationException("intentional-factory-failure");
                    return PassiveBaselineBrain.Instance;
                }));
            Assert.Throws<InvalidOperationException>(() => leakHost.World);
            Assert.Throws<InvalidOperationException>(() => leakHost.Gate);
            Assert.Empty(Directory.GetDirectories(hostScratch, "run-*"));

            // Host can be cleanly re-initialized after factory failure
            leakHost.InitializeForFixture(fixture, new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
            leakHost.Step(RegionClock.Span, null);
            Assert.Empty(leakHost.World.LastTickRejections);
        }

        // 2. ExecutePostObligationOrder & ExecuteContractSettlementOrder negative guards
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(fixture, new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);
        ActorKey side1 = world.GetSideActor(1);

        CellKey cellA = world.ContestedCells.First(c => world.GetPlacesInCell(c).Any(p => world.GetStationOwner(p) == side0));
        PlaceKey placeA = world.GetPlacesInCell(cellA).First(p => world.GetStationOwner(p) == side0);
        OfficeKey officeA = AetheriaNjordrWorld.OfficeKeyFor(side0, cellA);
        CellKey otherCell = world.ContestedCells.First(c => c != cellA);
        CommodityKey anyComm = baseBands.Keys.First(c => world.Ledger.TryGetMarketConfig(placeA, c, out _));

        var ckCrossCell = new CommitmentKey(side0, "neg-crosscell", 0);
        var ckOverBalance = new CommitmentKey(side0, "neg-overbal", 0);
        var ckNoEscrowPaid = new CommitmentKey(side0, "neg-noescrow-paid", 0);
        var ckNonOwned = new CommitmentKey(side0, "neg-nonowned", 0);
        var ckDeadPlace = new CommitmentKey(side0, "neg-dead", 0);

        var receipts = new List<DeliveryReceiptRecord>();

        var negBrain = new ScriptedBrain("neg-escrow", facts =>
        {
            for (int i = 0; i < facts.Knowledge.Count; i++)
            {
                if (facts.Knowledge[i].Payload is DeliveryReceiptRecord dr)
                {
                    receipts.Add(dr);
                }
            }

            if (facts.Cell != cellA) return Array.Empty<StrategicOrderDraft>();

            if (facts.Tick == 1)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "p-crosscell", 0),
                        ckCrossCell,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.SettleFromEscrow, null, null, 0L, 50L, otherCell)),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "p-overbal", 0),
                        ckOverBalance,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.SettleFromEscrow, null, null, 0L, 10_000_000L, cellA)),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "p-noescrow", 0),
                        ckNoEscrowPaid,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.CancelOrDefault, null, anyComm, 999_999L, 0L, null))
                };
            }

            if (facts.Tick == 3)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "s-crosscell", 0),
                        ckCrossCell,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Cancelled, null, 0L, "missing-escrow-check")),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "s-overbal", 0),
                        ckOverBalance,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Cancelled, null, 0L, "phantom-check")),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "s-noescrow-paid", 0),
                        ckNoEscrowPaid,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, side1, 25L, "paid-without-escrow"))
                };
            }

            // Same-tick ownership transfer ordered BEFORE PostObligationOrder tests non-owned IssuingPlace guard
            if (facts.Tick == 5)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "a-xfer", 0),
                        new CommitmentKey(side0, "neg-xfer", 0),
                        new TransferOwnershipOrder(placeA, side1)),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "b-post-nonowned", 0),
                        ckNonOwned,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, null, new FictionalMinutes(50), null, DormancyPolicy.SettleFromEscrow, null, null, 0L, 10L, cellA))
                };
            }

            return Array.Empty<StrategicOrderDraft>();
        });

        host.InitializeForFixture(fixture, new IStrategicBrain[] { negBrain, PassiveBaselineBrain.Instance });
        world = host.World;

        host.Step(RegionClock.Span, null); // tick 1: emits posts
        host.Step(RegionClock.Span, null); // tick 2: crossCell & overBalance rejected!
        Assert.True(world.LastTickRejections.Count >= 2);
        Assert.False(world.Ledger.TryGetEscrow(ckCrossCell, out _));
        Assert.False(world.Ledger.TryGetEscrow(ckOverBalance, out _));

        host.Step(RegionClock.Span, null); // tick 3: emits settlements for phantom/unbacked commitments
        host.Step(RegionClock.Span, null); // tick 4: executes settlements -> missing-escrow!
        host.Step(RegionClock.Span, null); // tick 5: ingests receipts & emits xfer + nonowned post
        Assert.Contains(receipts, r => r.Commitment == ckCrossCell && !r.Succeeded && r.ReasonCode == "missing-escrow");
        Assert.Contains(receipts, r => r.Commitment == ckOverBalance && !r.Succeeded && r.ReasonCode == "missing-escrow");
        Assert.Contains(receipts, r => r.Commitment == ckNoEscrowPaid && !r.Succeeded && r.ReasonCode == "missing-escrow");

        host.Step(RegionClock.Span, null); // tick 6: executes xfer then rejects non-owned post!
        Assert.Contains(world.LastTickRejections, r => r.OrderKind == OrderKind.PostObligation && r.Refusal == StationCommandRefusal.InvalidOrder);

        // Dead IssuingPlace guard
        CellKey cellDead = world.ContestedCells.First(c => c != cellA && world.GetPlacesInCell(c).Any(p => world.GetStationOwner(p) == side0));
        PlaceKey deadPlace = world.GetPlacesInCell(cellDead).First(p => world.GetStationOwner(p) == side0);
        OfficeKey deadOffice = AetheriaNjordrWorld.OfficeKeyFor(side0, cellDead);

        using (var deadHost = new AetheriaStrategicHost(Root, cfg))
        {
            var deadBrain = new ScriptedBrain("dead-post", facts =>
                facts.Tick == 1 && facts.Office == deadOffice
                    ? new[]
                    {
                        new StrategicOrderDraft(
                            new OrderId(deadOffice, "p-dead", 0),
                            ckDeadPlace,
                            new PostObligationOrder(deadPlace, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.SettleFromEscrow, null, null, 0L, 10L, cellDead))
                    }
                    : Array.Empty<StrategicOrderDraft>());
            deadHost.InitializeForFixture(fixture, new IStrategicBrain[] { deadBrain, PassiveBaselineBrain.Instance });
            deadHost.Step(RegionClock.Span, null); // tick 1: admits post
            OrbitalEntity deadStation = deadHost.World.GetStationEntity(deadPlace);
            deadStation.Hull.Durability = 0f;
            Assert.False(deadHost.World.IsStationLive(deadPlace));
            deadHost.Step(RegionClock.Span, null); // tick 2: rejects dead IssuingPlace
            var deadRejection = Assert.Single(deadHost.World.LastTickRejections, r => r.OrderKind == OrderKind.PostObligation && r.PlaceKey == deadPlace);
            Assert.Equal(StationCommandRefusal.UnsupportedTarget, deadRejection.Refusal);
        }

        // 3. StrategicSchemeBrain caps settlement retries at MaxSettlementRetries when missing-escrow persists
        using (var retryHost = new AetheriaStrategicHost(Root, cfg))
        {
            RecordingSchemeBrain retrySpy = null;
            retryHost.InitializeForFixture(fixture, (sideId, faction, peers, prot) =>
            {
                if (sideId == 0)
                {
                    // Escrow > 100_000 Sol balance causes PostObligationOrder to reject in world while staying Active in gate
                    var retryCfg = new SchemeBrainConfig(
                        baseBands: baseBands,
                        minEscrowReward: 500_000L,
                        maxEscrowReward: 500_000L,
                        phaseTimeoutTicks: 4,
                        cooldownTicks: 2,
                        maxSettlementRetries: 2,
                        eligibleConcessionRecipients: peers,
                        protectedPlaces: prot);
                    return retrySpy = new RecordingSchemeBrain(new StrategicSchemeBrain(FactionStrategicProfile.FromFaction(faction), retryCfg));
                }

                return PassiveBaselineBrain.Instance;
            });

            CellKey sampleCell = retryHost.World.ContestedCells.First(c => retryHost.World.GetPlacesInCell(c).Any(p => retryHost.World.GetStationOwner(p) == retryHost.World.GetSideActor(0)));
            OfficeKey sampleOffice = AetheriaNjordrWorld.OfficeKeyFor(retryHost.World.GetSideActor(0), sampleCell);

            for (long t = 1; t <= 12L; t++)
            {
                retryHost.Step(RegionClock.Span, null);
                if (retrySpy.Inner.TryGetOfficeSnapshot(sampleOffice, out OfficeSchemeSnapshot snap) &&
                    snap.Phase == SchemePhase.Cooldown)
                {
                    break;
                }
            }

            // Capture first cycle's settlement orders for that office
            CommitmentKey? firstCommitment = retrySpy.EmittedDrafts
                .Where(d => d.Office == sampleOffice && d.Draft.Payload is PostObligationOrder)
                .Select(d => (CommitmentKey?)d.Draft.Commitment)
                .FirstOrDefault();
            Assert.True(firstCommitment.HasValue);

            int settlementCount = retrySpy.EmittedDrafts
                .Count(d => d.Office == sampleOffice &&
                            d.Draft.Commitment == firstCommitment.Value &&
                            d.Draft.Payload is ContractSettlementOrder);
            Assert.Equal(3, settlementCount); // 1 initial attempt + 2 retries (MaxSettlementRetries = 2)
            Assert.Contains(retrySpy.ObservedReceipts, r => r.Commitment == firstCommitment.Value && !r.Succeeded && r.ReasonCode == "missing-escrow");
        }
    }

    [Fact]
    public void StaticHygiene_ZeroForbiddenTypes_ZeroHardcodedFactions_ZeroFloats()
    {
        string loaderPath = Path.Combine(Root, "tools", "AetherDb", "Valhalla", "ValhallaBotLoader.cs");
        string doctrinePath = Path.Combine(Root, "tools", "AetherDb", "FactionStrategicDoctrine.cs");
        string brainPath = Path.Combine(Root, "tools", "AetherDb", "StrategicSchemeBrain.cs");

        string loaderText = File.ReadAllText(loaderPath);
        string doctrineText = File.ReadAllText(doctrinePath);
        string brainText = File.ReadAllText(brainPath);

        // Extract exact StrategicForbiddenTypes entries from ValhallaBotLoader.cs
        Match blockMatch = Regex.Match(
            loaderText,
            @"StrategicForbiddenTypes\s*=\s*\{(?<body>.*?)\};",
            RegexOptions.Singleline);
        Assert.True(blockMatch.Success, "Could not locate StrategicForbiddenTypes in ValhallaBotLoader.cs.");

        var forbiddenEntries = Regex.Matches(blockMatch.Groups["body"].Value, @"""([^""]+)""")
            .Select(m => m.Groups[1].Value)
            .ToList();
        Assert.True(forbiddenEntries.Count >= 40, $"Expected >= 40 forbidden entries, found {forbiddenEntries.Count}.");

        forbiddenEntries.AddRange(new[] { "CultCache", "ProvenanceLedger", "Valkyrja", "aetherlight", "DllImport" });

        foreach (string entry in forbiddenEntries)
        {
            string shortName = entry.Contains('.') ? entry.Substring(entry.LastIndexOf('.') + 1) : entry;
            var fullRegex = new Regex($@"\b{Regex.Escape(entry)}\b");
            var shortRegex = new Regex($@"\b{Regex.Escape(shortName)}\b");
            Assert.False(fullRegex.IsMatch(brainText), $"Forbidden type '{entry}' found in StrategicSchemeBrain.cs.");
            Assert.False(shortRegex.IsMatch(brainText), $"Forbidden type '{shortName}' found in StrategicSchemeBrain.cs.");
            Assert.False(fullRegex.IsMatch(doctrineText), $"Forbidden type '{entry}' found in FactionStrategicDoctrine.cs.");
            Assert.False(shortRegex.IsMatch(doctrineText), $"Forbidden type '{shortName}' found in FactionStrategicDoctrine.cs.");
        }

        // Zero hardcoded faction names or schema sniffing
        var factionRegex = new Regex("Pirates|Zhestokost|Lucent|Aeronautics|Megiddo|\"Aero\"|\"Zhe\"|\"Luc\"|aetheria\\.faction");
        Assert.False(factionRegex.IsMatch(doctrineText), "Hardcoded faction name or schema sniff found in FactionStrategicDoctrine.cs.");
        Assert.False(factionRegex.IsMatch(brainText), "Hardcoded faction name or schema sniff found in StrategicSchemeBrain.cs.");

        // Zero float/double/Random/DateTime/Guid.NewGuid outside single ToBps/ToSignedBps conversion helpers
        var numericHygieneRegex = new Regex(@"\b(float|double|Random|DateTime|Guid\.NewGuid)\b");
        string[] brainMatches = numericHygieneRegex.Matches(brainText).Select(m => m.Value).ToArray();
        Assert.Equal(2, brainMatches.Length); // ToBps(double confidence) and double.IsNaN inside SchemeKnowledgeReader

        string[] doctrineMatches = numericHygieneRegex.Matches(doctrineText).Select(m => m.Value).ToArray();
        Assert.Equal(4, doctrineMatches.Length); // ToBps(double), double.IsNaN, ToSignedBps(double), double.IsNaN
        Assert.DoesNotContain("1.0 *", doctrineText, StringComparison.Ordinal);
        Assert.DoesNotContain("sumAllg +=", doctrineText, StringComparison.Ordinal);
    }

    private static bool AllOfficesSettled(AetheriaNjordrWorld world, RecordingSchemeBrain spy, int sideId)
    {
        ActorKey actor = world.GetSideActor(sideId);
        foreach (CellKey cell in world.ContestedCells)
        {
            OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, cell);
            if (spy.Inner.TryGetOfficeSnapshot(office, out OfficeSchemeSnapshot snap))
            {
                if (snap.CompletedSchemes < 1 || snap.ActiveCommitment.HasValue)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static StrategicSchemeKind? GetFirstOfficeScheme(AetheriaNjordrWorld world, StrategicSchemeBrain brain, int sideId)
    {
        ActorKey actor = world.GetSideActor(sideId);
        foreach (CellKey cell in world.ContestedCells)
        {
            OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, cell);
            if (brain.TryGetOfficeSnapshot(office, out OfficeSchemeSnapshot snap) &&
                (snap.ActiveScheme ?? snap.LastCompletedScheme).HasValue)
            {
                return snap.ActiveScheme ?? snap.LastCompletedScheme;
            }
        }

        return null;
    }

    private static (PlaceKey Place, int Ordinal, EquippableItem Unit, CultRecordKey AltRecipeKey) FindContestedRetoolableFacility(
        AetheriaNjordrWorld world,
        ActorKey owner)
    {
        var contested = new HashSet<CellKey>(world.ContestedCells);
        foreach (PlaceKey place in world.GetAllPlaces())
        {
            if (world.GetStationOwner(place) != owner) continue;
            if (!contested.Contains(world.GetPlaceCell(place))) continue;

            OrbitalEntity station = world.GetStationEntity(place);
            int ordinal = 0;
            foreach (EquippedItem equipped in station.Equipment)
            {
                ItemData data = world.Cache.Get<ItemData>(equipped.EquippableItem.Data);
                if (!StationKinds.IsRecipeFacility(data)) continue;

                EquippableItem unit = equipped.EquippableItem;
                if (!Tooling.IsRawDesign(world.Cache, unit.Data.Key) &&
                    (unit.Run == null || unit.Run.Progress <= 0f))
                {
                    IReadOnlyList<RecipeData> book = Production.RunList(world.Cache, unit.Data.Key);
                    RecipeData alt = book.FirstOrDefault(r => !unit.Tooling.IsSet() || !RecipeData.KeyOf(r.Output.Key).Equals(unit.Tooling.Key));
                    if (alt != null)
                    {
                        return (place, ordinal, unit, RecipeData.KeyOf(alt.Output.Key));
                    }
                }

                ordinal++;
            }
        }

        throw new InvalidOperationException("No idle retoolable processing facility found in contested cells.");
    }

    private static EquippableItem GetFacilityAtOrdinal(CultCache cache, OrbitalEntity station, int targetOrdinal)
    {
        int ordinal = 0;
        foreach (EquippedItem equipped in station.Equipment)
        {
            ItemData data = cache.Get<ItemData>(equipped.EquippableItem.Data);
            if (!StationKinds.IsRecipeFacility(data)) continue;
            if (ordinal == targetOrdinal) return equipped.EquippableItem;
            ordinal++;
        }

        throw new InvalidOperationException($"Facility ordinal {targetOrdinal} not found.");
    }
}
