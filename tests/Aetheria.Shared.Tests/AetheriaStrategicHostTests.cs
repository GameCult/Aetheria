using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using GameCult.Caching;
using GameCult.Njordr;
using GameCult.Valhalla;
using Xunit;

public sealed class AetheriaStrategicHostTests
{
    private static string Root => TestCatalog.FindRepoRoot();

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

    private static VerseConfig CreateShortConfig(
        int sideCount,
        long maxTicks,
        double cpuBudgetMs = 0.0,
        CpuBudgetPolicy cpuPolicy = CpuBudgetPolicy.Advisory,
        string codeRev = "n3a-test")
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
            cpuBudgetMs: cpuBudgetMs,
            cpuPolicy: cpuPolicy,
            ontologyDigest: ontologyDigest);
    }

    private static MatchFixture CreateFixture(int sideCount, int seed, string bot0 = "qm", string bot1 = "opp")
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

    private static StrategicOrderDraft MakeDraft(StrategicFactsView facts, uint index, StrategicOrderPayload payload, string tag = "t")
    {
        var oid = new OrderId(facts.Office, $"{tag}-t{facts.Tick}", index);
        var ck = new CommitmentKey(facts.Actor, $"c-{tag}-t{facts.Tick}", index);
        return new StrategicOrderDraft(oid, ck, payload);
    }

    [Fact]
    public void StrategicWorld_RegionClock60s_ConservationAndBayMirrorParity()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 10);
        MatchFixture fixture = CreateFixture(2, seed: 1);
        using var host = new AetheriaStrategicHost(Root, cfg);

        QuartermasterConfig qmCfg = AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root);
        var brains = new IStrategicBrain[]
        {
            new QuartermasterBrain(qmCfg),
            new OpportunistBrain(OpportunistConfig.Default)
        };

        host.InitializeForFixture(fixture, brains);
        AetheriaNjordrWorld world = host.World;

        // TickSpan != 1m is rejected
        Assert.Throws<ArgumentException>(() =>
            world.Step(1L, new FictionalMinutes(1L), new TickMinutes(2), Array.AsReadOnly(Array.Empty<StrategicOrder>()), 0UL));

        // Zero ships carry Haul.Key.IsSet()
        for (int z = 0; z < world.Galaxy.Zones.Length; z++)
        {
            Zone contents = world.Galaxy.Zones[z].Contents;
            if (contents == null) continue;
            Assert.DoesNotContain(contents.Entities.OfType<Ship>(), s => s.Haul.Key.IsSet());
        }

        IReadOnlyList<PlaceKey> allPlaces = world.GetAllPlaces();
        Assert.NotEmpty(allPlaces);

        for (int t = 1; t <= 10; t++)
        {
            host.Step(RegionClock.Span, null);
            Assert.Equal(t, host.TickCount);
            Assert.Equal(t * RegionClock.Span, host.SimTime);

            for (int z = 0; z < world.Galaxy.Zones.Length; z++)
            {
                Zone contents = world.Galaxy.Zones[z].Contents;
                if (contents == null) continue;
                Assert.Equal(t * RegionClock.Span, contents.ExactTime);
                Assert.DoesNotContain(contents.Entities.OfType<Ship>(), s => s.Haul.Key.IsSet());
            }

            Assert.True(world.Ledger.VerifyConservation());

            foreach (PlaceKey place in allPlaces)
            {
                foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
                {
                    CultRecordKey recKey = world.Cache.RefOf(item).Key;
                    CommodityKey njKey = world.ToNjordrCommodity(recKey);
                    Assert.Equal(world.CountTotalBayStock(place, njKey), world.Ledger.GetStock(place, njKey));
                }
            }
        }
    }

    [Fact]
    public void StrategicWorld_SeedZeroAndOne_AreDistinct()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 5);
        using var host0 = new AetheriaStrategicHost(Root, cfg);
        using var host1 = new AetheriaStrategicHost(Root, cfg);
        var brains = new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance };

        host0.InitializeForFixture(CreateFixture(2, seed: 0), brains);
        host1.InitializeForFixture(CreateFixture(2, seed: 1), brains);

        Assert.NotEqual(host0.World.Galaxy.Seed, host1.World.Galaxy.Seed);
        Assert.Equal(0x9E3779B9u, host0.World.Galaxy.Seed);
        Assert.Equal(1u, host1.World.Galaxy.Seed);
        Assert.NotEqual(host0.ComputeStateDigest(), host1.ComputeStateDigest());
    }

    [Fact]
    public void StrategicWorld_PeerMarketTrade_OwnerEqualsOperator_NoAbsorb_AndNonZeroFill()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 20);
        using var host = new AetheriaStrategicHost(Root, cfg);

        // Pick a fixture where we can inspect peers & set up multi-peer price competition
        PlaceKey buyerPlace = default;
        CellKey tradeCell = default;
        PlaceKey peerQ1 = default;
        CommodityKey tradedComm = default;
        CultRecordKey tradedRecKey = default;
        SimpleCommodityData tradedData = null;

        // First boot to inspect topology and pick Entrance or another multi-station contested cell
        var initBrains = new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance };
        host.InitializeForFixture(CreateFixture(2, seed: 1), initBrains);
        AetheriaNjordrWorld world = host.World;

        // 1. Verify Owner == Operator across EVERY configured market (zero neutralExch)
        foreach (PlaceKey place in world.GetAllPlaces())
        {
            ActorKey owner = world.GetStationOwner(place);
            foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
            {
                CommodityKey ck = world.ToNjordrCommodity(world.Cache.RefOf(item).Key);
                if (world.Ledger.TryGetMarketConfig(place, ck, out MarketBandConfig bandCfg) && bandCfg != null)
                {
                    Assert.Equal(owner, bandCfg.Operator);
                }
            }
        }

        // Find a contested cell where side 0 owns a station P that wants some SimpleCommodityData (Landing.Room > 0)
        // and there is at least one other station Q in the same cell (e.g., Entrance has Pirates + Aero)
        ActorKey side0Actor = world.GetSideActor(0);
        foreach (CellKey cell in world.ContestedCells)
        {
            IReadOnlyList<PlaceKey> places = world.GetPlacesInCell(cell);
            if (places.Count < 2) continue;

            PlaceKey pCandidate = places.FirstOrDefault(p => world.GetStationOwner(p) == side0Actor);
            if (pCandidate.IsEmpty) continue;

            OrbitalEntity pEntity = world.GetStationEntity(pCandidate);
            foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
            {
                CultRecordKey recKey = world.Cache.RefOf(item).Key;
                CommodityKey njKey = world.ToNjordrCommodity(recKey);
                var landing = StationWants.Landing(pEntity, njKey == default ? default : recKey)
                    .Where(l => l.Bays.Count > 0 && l.Room >= 5)
                    .ToList();
                if (landing.Count == 0) continue;
                if (!world.Ledger.TryGetMarketConfig(pCandidate, njKey, out _)) continue;

                PlaceKey other = places.First(p => p != pCandidate);
                if (world.GetStationOwner(other) != side0Actor)
                {
                    buyerPlace = pCandidate;
                    tradeCell = cell;
                    peerQ1 = other;
                    tradedComm = njKey;
                    tradedRecKey = recKey;
                    tradedData = item;
                    break;
                }
            }
            if (!buyerPlace.IsEmpty) break;
        }

        Assert.False(buyerPlace.IsEmpty, "Expected at least one contested cell with a side-0 station wanting a commodity and a peer station.");

        // 2. Test partial-merge rollback directly on a bay with an existing partial stack and tight space
        OrbitalEntity buyerEntity = world.GetStationEntity(buyerPlace);
        EquippedCargoBay[] allIngBays = StationWants.RoleBays(buyerEntity, BayRole.Ingredients).ToArray();
        Assert.NotEmpty(allIngBays);
        foreach (EquippedCargoBay b in allIngBays)
        {
            foreach (ItemInstance existingItem in b.Cargo.Keys.ToList())
            {
                b.Remove(existingItem);
            }
        }

        EquippedCargoBay ingBay = allIngBays[0];
        SimpleCommodityData fillerData = world.Cache.GetAll<SimpleCommodityData>()
            .First(d => !world.Cache.RefOf(d).Key.Equals(tradedRecKey));
        CultRecordKey fillerRecKey = world.Cache.RefOf(fillerData).Key;

        // Place 1 partial stack of tradedRecKey (Qty=1 < MaxStack) in ingBay[0], then fill EVERY remaining cell across all Ingredients bays!
        var partialStack = new SimpleCommodity { Data = new CultRecordRef<ItemData>(tradedRecKey), Quantity = 1 };
        Assert.True(ingBay.TryStore(partialStack));
        var savedOrigin = ingBay.Cargo[partialStack];
        for (int b = 0; b < allIngBays.Length; b++)
        {
            while (allIngBays[b].TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(fillerRecKey), Quantity = 1 })) { }
        }

        float massBeforeTrial = ingBay.Mass;
        float thermalBeforeTrial = ingBay.ThermalMass;
        int qtyBeforeTrial = partialStack.Quantity;

        // Trying to store MaxStack fails in Entity.TryStoreStack AND partially mutates partialStack if not rolled back!
        // Verify TryDeliverToLanding(..., commit: false) rolls back exact (stack, origin, qty), Mass, and ThermalMass.
        int fitPartial = AetheriaNjordrWorld.TryDeliverToLanding(
            buyerEntity, tradedData, tradedRecKey, tradedData.MaxStack, allowUnorderedProductsFallback: false, commit: false);
        Assert.Equal(tradedData.MaxStack - 1, fitPartial);
        Assert.Equal(qtyBeforeTrial, partialStack.Quantity);
        Assert.Equal(savedOrigin, ingBay.Cargo[partialStack]);
        Assert.Equal(massBeforeTrial, ingBay.Mass);
        Assert.Equal(thermalBeforeTrial, ingBay.ThermalMass);

        // Now fill partialStack to MaxStack -> ingBay has 0 space remaining; verify L-no-absorb (fit == 0)
        Assert.True(ingBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(tradedRecKey), Quantity = tradedData.MaxStack - 1 }));
        int fitFull = AetheriaNjordrWorld.TryDeliverToLanding(
            buyerEntity, tradedData, tradedRecKey, 1, allowUnorderedProductsFallback: false, commit: false);
        Assert.Equal(0, fitFull);

        // Re-initialize clean host for deterministic trade tests below
        host.InitializeForFixture(CreateFixture(2, seed: 1), initBrains);
        world = host.World;
        buyerEntity = world.GetStationEntity(buyerPlace);
        OrbitalEntity q1Entity = world.GetStationEntity(peerQ1);

        // Give Q1 Products stock of tradedRecKey and ensure Q1 has MarketBandConfig for tradedComm
        EquippedCargoBay q1ProdBay = StationWants.RoleBays(q1Entity, BayRole.Products).FirstOrDefault();
        Assert.NotNull(q1ProdBay);
        int seedUnits = Math.Min(10, Math.Max(2, tradedData.MaxStack));
        Assert.True(q1ProdBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(tradedRecKey), Quantity = seedUnits }));
        // Sync ledger with seeded Products bay stock (and ensure market config exists on Q1)
        var syncOps = new List<LedgerOp>
        {
            new IssueStockOp(peerQ1, tradedComm, seedUnits, StockFlowKind.Genesis, "test-seed")
        };
        if (!world.Ledger.TryGetMarketConfig(peerQ1, tradedComm, out _))
        {
            syncOps.Add(new ConfigureMarketBandOp(
                peerQ1, tradedComm, world.GetStationOwner(peerQ1), AetheriaNjordrWorld.SolCurrency,
                100L, PriceSpreadBps.Symmetric(500), new PriceBand(50L, 200L, 20L), "test-cfg"));
        }
        Assert.True(world.Ledger.TryCommit(new LedgerCommit("test-seed-q1", syncOps)).Succeeded);

        Assert.True(world.Ledger.TryQuoteBand(peerQ1, tradedComm, out PriceQuote q1Quote));
        Assert.True(q1Quote.AskPrice > q1Quote.BidPrice);

        // Put extra stock of tradedRecKey into buyerEntity's Ingredients bay to prove outbound TradeOrder(Sell) & HaulOrder ONLY read Products bays!
        EquippedCargoBay buyerIngBay = StationWants.RoleBays(buyerEntity, BayRole.Ingredients).First();
        int ingSeedUnits = 3;
        if (buyerIngBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(tradedRecKey), Quantity = ingSeedUnits }))
        {
            Assert.True(world.Ledger.TryCommit(new LedgerCommit("test-seed-ing", new LedgerOp[]
            {
                new IssueStockOp(buyerPlace, tradedComm, ingSeedUnits, StockFlowKind.Genesis, "test-ing")
            })).Succeeded);
        }

        // Verify worse LimitPrice fills 0, and outbound Sell reads Products only (buyerPlace has 0 in Products bay)
        long buyerSolBefore = world.Ledger.GetBalance(tradeCell, side0Actor, AetheriaNjordrWorld.SolCurrency);
        long buyerStockBefore = world.Ledger.GetStock(buyerPlace, tradedComm);
        long q1StockBefore = world.Ledger.GetStock(peerQ1, tradedComm);

        // Step 1: submit worse LimitPrice Buy (AskPrice - 1) and Sell (from Products=0) -> both fill 0
        var probeBrain = new ScriptedBrain("probe", facts =>
        {
            if (facts.Cell != tradeCell) return Array.Empty<StrategicOrderDraft>();
            if (facts.Tick == 1)
            {
                return new[]
                {
                    MakeDraft(facts, 0, new TradeOrder(buyerPlace, TradeSide.Buy, tradedComm, 3, Math.Max(0, q1Quote.AskPrice - 1)), "badlimit"),
                    MakeDraft(facts, 1, new TradeOrder(buyerPlace, TradeSide.Sell, tradedComm, 2, 1L), "prodonly"),
                    MakeDraft(facts, 2, new HaulOrder(buyerPlace, peerQ1, tradedComm, 2, null, Array.Empty<RecordId>()), "haulprodonly")
                };
            }
            if (facts.Tick == 2)
            {
                return new[]
                {
                    MakeDraft(facts, 0, new TradeOrder(buyerPlace, TradeSide.Buy, tradedComm, 4, q1Quote.AskPrice + 100), "goodbuy")
                };
            }
            return Array.Empty<StrategicOrderDraft>();
        });

        // Re-run via driver directly on this prepared world+gate
        LocalAuthorityGate gate = world.CreateInitialGate();
        var driver = new NjordrTickDriver(world, gate, 42UL);
        var officeBrains = BuildOfficeBrainMap(world, gate, probeBrain, PassiveBaselineBrain.Instance);

        driver.Step(officeBrains); // tick 1: brain emits badlimit + prodonly + haulprodonly (executed at tick 2)
        driver.Step(officeBrains); // tick 2: badlimit, prodonly, haulprodonly execute -> 0 trades & 0 hauls! brain emits goodbuy
        Assert.Equal(0.0, world.GetSideMetrics(0)["trades_settled"]);
        Assert.Equal(0.0, world.GetSideMetrics(0)["hauls_settled"]);

        // Wait: buyerPlace might have had RegionClock activity in ticks 1-2, so record stock right before tick 3 execution!
        long buyerSolPreTick3 = world.Ledger.GetBalance(tradeCell, side0Actor, AetheriaNjordrWorld.SolCurrency);
        long q1SolPreTick3 = world.Ledger.GetBalance(tradeCell, world.GetStationOwner(peerQ1), AetheriaNjordrWorld.SolCurrency);

        driver.Step(officeBrains); // tick 3: goodbuy executes!
        Assert.True(world.GetSideMetrics(0)["trades_settled"] >= 1.0, "Expected non-zero peer TradeOrder fill.");
        Assert.True(world.Ledger.GetBalance(tradeCell, side0Actor, AetheriaNjordrWorld.SolCurrency) < buyerSolPreTick3);
        Assert.True(world.Ledger.GetBalance(tradeCell, world.GetStationOwner(peerQ1), AetheriaNjordrWorld.SolCurrency) > q1SolPreTick3);

        // Fresh world for multi-peer skip (empty/full top-price peer skipped, second-best fills)
        using var host2 = new AetheriaStrategicHost(Root, cfg);
        host2.InitializeForFixture(CreateFixture(2, seed: 1), initBrains);
        AetheriaNjordrWorld w2 = host2.World;

        CellKey multiCell = default;
        PlaceKey seller = default;
        PlaceKey peerQ1b = default;
        PlaceKey peerQ2b = default;
        ActorKey s0 = w2.GetSideActor(0);
        ActorKey s1 = w2.GetSideActor(1);

        foreach (CellKey c in w2.ContestedCells)
        {
            IReadOnlyList<PlaceKey> ps = w2.GetPlacesInCell(c);
            if (ps.Count < 3) continue;

            var withProd = ps.Where(p => StationWants.RoleBays(w2.GetStationEntity(p), BayRole.Products).Any()).ToList();
            if (withProd.Count < 2) continue;

            // Pick seller (with Products bay + Landing), peerQ2b (with Products bay + Landing), peerQ1b (remaining station)
            PlaceKey candSeller = withProd[0];
            PlaceKey candQ2 = withProd[1];
            PlaceKey candQ1 = ps.First(p => p != candSeller && p != candQ2);
            if (w2.GetStationOwner(candSeller) == s1 && w2.GetStationOwner(candQ1) == s1 && w2.GetStationOwner(candQ2) == s1)
            {
                multiCell = c;
                seller = candSeller;
                peerQ1b = candQ1;
                peerQ2b = candQ2;
                break;
            }
        }

        Assert.False(multiCell.IsEmpty, "Expected a contested cell with >= 3 stations including >= 2 with Products bays.");

        OrbitalEntity sellerEnt = w2.GetStationEntity(seller);
        OrbitalEntity q1Ent = w2.GetStationEntity(peerQ1b);
        OrbitalEntity q2Ent = w2.GetStationEntity(peerQ2b);

        CultRecordKey wantRec = StationWants.Of(sellerEnt)
            .First(k => w2.Cache.Get<SimpleCommodityData>(k) != null
                     && StationWants.Landing(sellerEnt, k).Any(l => l.Bays.Count > 0 && l.Room >= 4)
                     && StationWants.Landing(q2Ent, k).Any(l => l.Bays.Count > 0 && l.Room >= 4));
        CommodityKey wantComm = w2.ToNjordrCommodity(wantRec);
        SimpleCommodityData wantData = w2.Cache.Get<SimpleCommodityData>(wantRec);

        // Clear any existing Products stock of wantRec on peerQ1b so peerQ1b is guaranteed empty for Buy
        foreach (EquippedCargoBay bay in StationWants.RoleBays(q1Ent, BayRole.Products))
        {
            foreach (ItemInstance item in bay.Cargo.Keys.ToList())
            {
                if (item.Data.Key.Equals(wantRec)) bay.Remove(item);
            }
        }
        long q1StockToDrain = w2.Ledger.GetStock(peerQ1b, wantComm);
        long q1ActualHeld = w2.CountTotalBayStock(peerQ1b, wantComm);
        long q1Drain = q1StockToDrain - q1ActualHeld;

        EquippedCargoBay q2Prod = StationWants.RoleBays(q2Ent, BayRole.Products).First();
        int q2Units = Math.Min(4, wantData.MaxStack);
        Assert.True(q2Prod.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(wantRec), Quantity = q2Units }));

        var prepOps = new List<LedgerOp>();
        if (q1Drain > 0L)
        {
            prepOps.Add(new ConsumeStockOp(peerQ1b, wantComm, q1Drain, StockSinkKind.Destruction, "drain-q1"));
        }
        prepOps.Add(new IssueStockOp(peerQ2b, wantComm, q2Units, StockFlowKind.Genesis, "q2-stock"));
        prepOps.Add(new IssueFundsOp(multiCell, s0, AetheriaNjordrWorld.SolCurrency, 100_000L, FundsFlowKind.Genesis, "s0-float"));
        // Transfer seller from side1 -> side0 on tick 1->2, then side0 buys (tick 2->3) and sells (tick 3->4)!
        // For Buy: peerQ1b has cheaper Ask (around 10) with 0 Products stock; peerQ2b has higher Ask (around 50) with stock.
        // For Sell: peerQ1b has higher Bid (around 90) with full Landing; peerQ2b has lower Bid (around 50) with room.
        prepOps.Add(new ConfigureMarketBandOp(peerQ1b, wantComm, s1, AetheriaNjordrWorld.SolCurrency,
            10L, PriceSpreadBps.Symmetric(500), new PriceBand(5L, 20L, 20L), "q1-cheap"));
        prepOps.Add(new ConfigureMarketBandOp(peerQ2b, wantComm, s1, AetheriaNjordrWorld.SolCurrency,
            50L, PriceSpreadBps.Symmetric(500), new PriceBand(40L, 80L, 20L), "q2-second"));
        Assert.True(w2.Ledger.TryCommit(new LedgerCommit("multi-peer-prep", prepOps)).Succeeded);

        // Fill peerQ1b's Landing bays for wantRec so a Sell in tick 5 skips peerQ1b via pre-commit TryDeliverToLanding trial!
        var fillerItem = w2.Cache.GetAll<SimpleCommodityData>().First(d => !w2.Cache.RefOf(d).Key.Equals(wantRec));
        CultRecordKey fillerKey = w2.Cache.RefOf(fillerItem).Key;
        CommodityKey fillerComm = w2.ToNjordrCommodity(fillerKey);
        long fillerAdded = 0L;
        foreach (var l in StationWants.Landing(q1Ent, wantRec).Where(l => l.Bays.Count > 0))
        {
            foreach (EquippedCargoBay bay in l.Bays)
            {
                while (bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(fillerKey), Quantity = 1 }))
                {
                    fillerAdded++;
                }
            }
        }
        if (fillerAdded > 0L)
        {
            Assert.True(w2.Ledger.TryCommit(new LedgerCommit("fill-q1-ledger", new LedgerOp[]
            {
                new IssueStockOp(peerQ1b, fillerComm, fillerAdded, StockFlowKind.Genesis, "fill-q1-landing")
            })).Succeeded);
        }
        Assert.Equal(0, AetheriaNjordrWorld.TryDeliverToLanding(q1Ent, wantData, wantRec, 1, allowUnorderedProductsFallback: false, commit: false));

        Assert.True(w2.Ledger.TryQuoteBand(peerQ1b, wantComm, out PriceQuote q1Q));
        Assert.True(w2.Ledger.TryQuoteBand(peerQ2b, wantComm, out PriceQuote q2Q));
        Assert.True(q1Q.AskPrice < q2Q.AskPrice);

        LocalAuthorityGate g2 = w2.CreateInitialGate();
        var d2 = new NjordrTickDriver(w2, g2, 99UL);
        var b0Multi = new ScriptedBrain("multi-s0", f =>
        {
            if (f.Cell != multiCell) return Array.Empty<StrategicOrderDraft>();
            if (f.Tick == 3)
            {
                return new[] { MakeDraft(f, 0, new TradeOrder(seller, TradeSide.Buy, wantComm, 2, q2Q.AskPrice + 50), "buy2") };
            }
            if (f.Tick == 4)
            {
                return new[] { MakeDraft(f, 0, new TradeOrder(seller, TradeSide.Sell, wantComm, 2, 1L), "sell2") };
            }
            return Array.Empty<StrategicOrderDraft>();
        });
        var b1Multi = new ScriptedBrain("multi-s1", f =>
            f.Cell == multiCell && f.Tick == 1
                ? new[] { MakeDraft(f, 0, new TransferOwnershipOrder(seller, s0, AetheriaNjordrWorld.OfficeKeyFor(s0, multiCell)), "xfer-seller") }
                : Array.Empty<StrategicOrderDraft>());
        var map2 = BuildOfficeBrainMap(w2, g2, b0Multi, b1Multi);

        d2.Step(map2); // tick 1 -> side1 admits TransferOwnershipOrder(seller -> side0)
        d2.Step(map2); // tick 2 -> seller flips to side0, OwnershipChanged emitted
        d2.Step(map2); // tick 3 -> gate ingests OwnershipChanged & grants seller to side0; side0 emits Buy(wantComm)
        long q2BeforeBuy = w2.Ledger.GetStock(peerQ2b, wantComm);
        d2.Step(map2); // tick 4 -> Buy executes! peerQ1b skipped (empty), peerQ2b fills! side0 emits Sell(wantComm)
        Assert.True(w2.Ledger.GetStock(peerQ2b, wantComm) < q2BeforeBuy);
        Assert.Equal(1.0, w2.GetSideMetrics(0)["trades_settled"]);

        // Seed seller Products bay right before tick 5 and reconfigure peerQ1b to high Bid (90L) while still full Landing!
        EquippedCargoBay sellerProd = StationWants.RoleBays(sellerEnt, BayRole.Products).First();
        int sellerUnits = Math.Min(4, wantData.MaxStack);
        Assert.True(sellerProd.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(wantRec), Quantity = sellerUnits }));
        Assert.True(w2.Ledger.TryCommit(new LedgerCommit("q1-highbid", new LedgerOp[]
        {
            new IssueStockOp(seller, wantComm, sellerUnits, StockFlowKind.Genesis, "seller-sell-stock"),
            new ConfigureMarketBandOp(peerQ1b, wantComm, s1, AetheriaNjordrWorld.SolCurrency,
                90L, PriceSpreadBps.Symmetric(500), new PriceBand(70L, 120L, 20L), "q1-high-bid")
        })).Succeeded);
        Assert.True(w2.Ledger.TryQuoteBand(peerQ1b, wantComm, out PriceQuote q1HighQ));
        Assert.True(w2.Ledger.TryQuoteBand(peerQ2b, wantComm, out PriceQuote q2SellQ));
        Assert.True(q1HighQ.BidPrice > q2SellQ.BidPrice);

        long s0SolBeforeSell = w2.Ledger.GetBalance(multiCell, s0, AetheriaNjordrWorld.SolCurrency);
        d2.Step(map2); // tick 5 -> Sell executes! peerQ1b skipped (full Landing), peerQ2b fills!
        Assert.Equal(2.0, w2.GetSideMetrics(0)["trades_settled"]);
        long s0SolDelta = w2.Ledger.GetBalance(multiCell, s0, AetheriaNjordrWorld.SolCurrency) - s0SolBeforeSell;
        Assert.Equal(2L * q2SellQ.BidPrice, s0SolDelta);
        Assert.True(w2.Ledger.VerifyConservation());
    }

    [Fact]
    public void StrategicWorld_TransferOwnership_RebindsOperator_CellScoped_AndNullGrant()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 10);
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
        AetheriaNjordrWorld world = host.World;
        LocalAuthorityGate gate = host.Gate;

        ActorKey side0 = world.GetSideActor(0);
        ActorKey side1 = world.GetSideActor(1);

        // Find a contested place owned by side 0, and a DIFFERENT contested cell for cross-cell rejection test
        CellKey cellA = world.ContestedCells.First(c => world.GetPlacesInCell(c).Any(p => world.GetStationOwner(p) == side0));
        CellKey cellB = world.ContestedCells.First(c => c != cellA);
        PlaceKey targetPlace = world.GetPlacesInCell(cellA).First(p => world.GetStationOwner(p) == side0);
        OfficeKey wrongCellOffice = AetheriaNjordrWorld.OfficeKeyFor(side1, cellB);
        OfficeKey rightCellOffice = AetheriaNjordrWorld.OfficeKeyFor(side1, cellA);
        ActorKey unknownActor = new ActorKey(new ImportKey("aetheria.faction", "non-existent-faction"));

        // Find a configured commodity on targetPlace to verify atomic MarketBandConfig.Operator rebind & same-tick TradeOrder owner guard
        CommodityKey sampleComm = default;
        foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
        {
            CommodityKey ck = world.ToNjordrCommodity(world.Cache.RefOf(item).Key);
            if (world.Ledger.TryGetMarketConfig(targetPlace, ck, out _))
            {
                sampleComm = ck;
                break;
            }
        }
        Assert.False(sampleComm.IsEmpty);

        // Tick 1: submit cross-cell ReceivingOffice and unknown-actor NewOwner -> must NOT mutate ownership
        // Tick 2: submit valid TransferOwnershipOrder with ReceivingOffice == null (tests guarded GrantPlace!),
        //         PLUS duplicate same-tick flip, PLUS same-tick TradeOrder by old owner after transfer!
        var side0Brain = new ScriptedBrain("xfer-test", facts =>
        {
            if (facts.Cell != cellA) return Array.Empty<StrategicOrderDraft>();
            if (facts.Tick == 1)
            {
                return new[]
                {
                    MakeDraft(facts, 0, new TransferOwnershipOrder(targetPlace, side1, wrongCellOffice), "crosscell"),
                    MakeDraft(facts, 1, new TransferOwnershipOrder(targetPlace, unknownActor, null), "unknown")
                };
            }
            if (facts.Tick == 2)
            {
                return new[]
                {
                    MakeDraft(facts, 0, new TransferOwnershipOrder(targetPlace, side1, null), "validnull"),
                    MakeDraft(facts, 1, new TransferOwnershipOrder(targetPlace, side1, null), "dupxfer"),
                    MakeDraft(facts, 2, new TradeOrder(targetPlace, TradeSide.Buy, sampleComm, 1, 999999L), "postxfertrade")
                };
            }
            return Array.Empty<StrategicOrderDraft>();
        });

        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { side0Brain, PassiveBaselineBrain.Instance });
        world = host.World;
        gate = host.Gate;

        host.Step(RegionClock.Span, null); // Tick 1: emits crosscell & unknown
        host.Step(RegionClock.Span, null); // Tick 2: executes crosscell & unknown -> must NOT flip!
        Assert.Equal(side0, world.GetStationOwner(targetPlace));
        Assert.Equal(world.Cache.RefOf(world.GetStationEntity(targetPlace).Faction).Key, world.Cache.RefOf(world.Galaxy.Factions[0]).Key);

        host.Step(RegionClock.Span, null); // Tick 3: executes validnull (flips owner, emits OwnershipChanged), skips dupxfer & postxfertrade!
        Assert.Equal(side1, world.GetStationOwner(targetPlace));
        Assert.Equal(world.Cache.RefOf(world.GetStationEntity(targetPlace).Faction).Key, world.Cache.RefOf(world.Galaxy.Factions[1]).Key);
        Assert.True(world.Ledger.TryGetMarketConfig(targetPlace, sampleComm, out MarketBandConfig reboundCfg));
        Assert.Equal(side1, reboundCfg.Operator);
        Assert.Equal(0.0, world.GetSideMetrics(0)["trades_settled"]);

        // Tick 4: gate ingests OwnershipChangedRecord -> AssignToUniqueAcceptingOffice returns null (multiple offices for side1),
        //         and AetheriaStrategicHost runs guarded gate.GrantPlace(rightCellOffice, targetPlace)!
        host.Step(RegionClock.Span, null);
        Assert.True(gate.TryGetPlaceOwner(targetPlace, out ActorKey gateOwner));
        Assert.Equal(side1, gateOwner);
        Assert.Contains(targetPlace, gate.GetDelegatedPlaces(rightCellOffice));
        Assert.DoesNotContain(targetPlace, gate.GetDelegatedPlaces(AetheriaNjordrWorld.OfficeKeyFor(side0, cellA)));
        Assert.Equal(1.0, world.GetSideMetrics(1)["transfers_applied"]);
    }

    [Fact]
    public void StrategicWorld_ContractSettlement_EscrowGuards_AndNonCollidingDischarge()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 10);
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
        AetheriaNjordrWorld world = host.World;

        ActorKey side0 = world.GetSideActor(0);
        ActorKey side1 = world.GetSideActor(1);
        CellKey cellA = world.ContestedCells.First(c => world.GetPlacesInCell(c).Any(p => world.GetStationOwner(p) == side0));
        PlaceKey placeA = world.GetPlacesInCell(cellA).First(p => world.GetStationOwner(p) == side0);
        OfficeKey officeA = AetheriaNjordrWorld.OfficeKeyFor(side0, cellA);

        var ckNoEscrow = new CommitmentKey(side0, "ob-noescrow", 0);
        var ckEscrow = new CommitmentKey(side0, "ob-escrow", 0);

        var brain = new ScriptedBrain("contract", facts =>
        {
            if (facts.Cell != cellA) return Array.Empty<StrategicOrderDraft>();

            if (facts.Tick == 1)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "post1", 0),
                        ckNoEscrow,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.CancelOrDefault, null, null, 0L, 0L, null)),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "post2", 0),
                        ckEscrow,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.SettleFromEscrow, null, null, 0L, 100L, cellA))
                };
            }
            if (facts.Tick == 3)
            {
                // Settle ckNoEscrow (escrow-free -> succeeds without SettleEscrowOp),
                // and try settling ckEscrow with PaidAmount>0 & SettledBy==null -> fails with missing-party-actor!
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "settle1", 0),
                        ckNoEscrow,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, side1, 0L, "done")),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "settle2-bad", 0),
                        ckEscrow,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, null, 50L, "badparty"))
                };
            }
            if (facts.Tick == 5)
            {
                // Retry ckEscrow with valid SettledBy -> settles via SettleEscrowOp!
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "settle2-ok", 0),
                        ckEscrow,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, side1, 80L, "settled"))
                };
            }
            return Array.Empty<StrategicOrderDraft>();
        });

        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { brain, PassiveBaselineBrain.Instance });
        world = host.World;
        LocalAuthorityGate gate = host.Gate;

        // Tick 1: posts obligations
        // Tick 2: executes PostObligationOrders (locks escrow for ckEscrow; ckNoEscrow has no escrow and is discharged by DrainFulfilledObligations?
        // Wait: on Tick 2, ckNoEscrow has Quantity=0 and no escrow, so DrainFulfilledObligations would discharge ckNoEscrow if we don't keep it open,
        // OR if we test ckNoEscrow with Quantity=999999 so DrainFulfilledObligations does NOT auto-discharge it before Tick 3!)
        // Let's re-run with Commodity != null and Quantity = 999999 on ckNoEscrow so it stays open for ContractSettlementOrder on Tick 3!
        CommodityKey anyComm = default;
        foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
        {
            CommodityKey ck = world.ToNjordrCommodity(world.Cache.RefOf(item).Key);
            if (world.Ledger.TryGetMarketConfig(placeA, ck, out _)) { anyComm = ck; break; }
        }

        var brain2 = new ScriptedBrain("contract2", facts =>
        {
            if (facts.Cell != cellA) return Array.Empty<StrategicOrderDraft>();
            if (facts.Tick == 1)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "post1", 0),
                        ckNoEscrow,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.CancelOrDefault, null, anyComm, 999_999L, 0L, null)),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "post2", 0),
                        ckEscrow,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.SettleFromEscrow, null, anyComm, 999_999L, 100L, cellA))
                };
            }
            if (facts.Tick == 3)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "settle1", 0),
                        ckNoEscrow,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, side1, 0L, "done")),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "settle2-bad", 0),
                        ckEscrow,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, null, 50L, "badparty"))
                };
            }
            if (facts.Tick == 5)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "settle2-ok", 0),
                        ckEscrow,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, side1, 80L, "settled"))
                };
            }
            return Array.Empty<StrategicOrderDraft>();
        });

        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { brain2, PassiveBaselineBrain.Instance });
        world = host.World;
        gate = host.Gate;

        long side1SolStart = world.Ledger.GetBalance(cellA, side1, AetheriaNjordrWorld.SolCurrency);

        host.Step(RegionClock.Span, null); // tick 1: PostObligations emitted
        host.Step(RegionClock.Span, null); // tick 2: PostObligations executed -> escrow locked for ckEscrow
        Assert.True(world.Ledger.TryGetEscrow(ckEscrow, out EscrowHold locked) && locked.Amount == 100L);
        Assert.True(gate.TryGetCommitment(ckNoEscrow, out CommitmentRecord rec1) && rec1.Status == CommitmentStatus.Active);
        Assert.True(gate.TryGetCommitment(ckEscrow, out CommitmentRecord rec2) && rec2.Status == CommitmentStatus.Active);

        host.Step(RegionClock.Span, null); // tick 3: ContractSettlements emitted
        host.Step(RegionClock.Span, null); // tick 4: settle1 & settle2-bad executed -> receipts emitted; DrainFulfilledObligations skips both!
        // Still escrow locked because settle2-bad failed!
        Assert.True(world.Ledger.TryGetEscrow(ckEscrow, out _));

        host.Step(RegionClock.Span, null); // tick 5: gate ingests tick 4 receipts (ckNoEscrow -> Discharged, ckEscrow stays Active); settle2-ok emitted
        Assert.True(gate.TryGetCommitment(ckNoEscrow, out CommitmentRecord rec1After) && rec1After.Status == CommitmentStatus.Discharged);
        Assert.True(gate.TryGetCommitment(ckEscrow, out CommitmentRecord rec2After) && rec2After.Status == CommitmentStatus.Active);

        host.Step(RegionClock.Span, null); // tick 6: settle2-ok executed -> SettleEscrowOp pays 80 to side1, refunds 20 to side0
        Assert.False(world.Ledger.TryGetEscrow(ckEscrow, out _));
        Assert.Equal(side1SolStart + 80L, world.Ledger.GetBalance(cellA, side1, AetheriaNjordrWorld.SolCurrency));

        host.Step(RegionClock.Span, null); // tick 7: gate ingests receipt -> ckEscrow Discharged!
        Assert.True(gate.TryGetCommitment(ckEscrow, out CommitmentRecord rec2Final) && rec2Final.Status == CommitmentStatus.Discharged);
        Assert.True(world.Ledger.VerifyConservation());
    }

    [Fact]
    public void StrategicWorld_Domination_75PercentZones_RivalCapitals_AndZeroGuards()
    {
        // 1. SideCount > factions.Count throws ArgumentException
        VerseConfig cfg5 = CreateShortConfig(sideCount: 5, maxTicks: 5);
        using (var host5 = new AetheriaStrategicHost(Root, cfg5))
        {
            var brains5 = Enumerable.Repeat<IStrategicBrain>(PassiveBaselineBrain.Instance, 5).ToArray();
            Assert.Throws<ArgumentException>(() => host5.InitializeForFixture(CreateFixture(5, seed: 1), brains5));
        }

        // 2. SideCount == 1 (0 rival capitals) never vacuously dominates!
        VerseConfig cfg1 = CreateShortConfig(sideCount: 1, maxTicks: 5);
        using (var host1 = new AetheriaStrategicHost(Root, cfg1))
        {
            host1.InitializeForFixture(CreateFixture(1, seed: 1), new IStrategicBrain[] { PassiveBaselineBrain.Instance });
            Assert.False(host1.World.CheckDomination(out _));
            host1.Step(RegionClock.Span, null);
            Assert.False(host1.IsCompleted);
        }

        // 3. Rival capital capture -> MatchEndReason.Completed + MatchCompleted(reason=2) + dominator rank 1
        VerseConfig cfg2 = CreateShortConfig(sideCount: 2, maxTicks: 10);
        using (var hostCap = new AetheriaStrategicHost(Root, cfg2))
        {
            // Discover side 1 capital first
            hostCap.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
            ActorKey side0 = hostCap.World.GetSideActor(0);
            ActorKey side1 = hostCap.World.GetSideActor(1);
            PlaceKey cap1 = hostCap.World.GetSideCapital(1).Value;
            CellKey cap1Cell = hostCap.World.GetPlaceCell(cap1);

            var side1TransfersCap = new ScriptedBrain("cap-xfer", facts =>
                facts.Tick == 1 && facts.Cell == cap1Cell
                    ? new[] { MakeDraft(facts, 0, new TransferOwnershipOrder(cap1, side0, AetheriaNjordrWorld.OfficeKeyFor(side0, cap1Cell)), "cap") }
                    : Array.Empty<StrategicOrderDraft>());

            MatchFixtureResult resCap = ValhallaMatchRunner.Run(
                hostCap,
                CreateFixture(2, seed: 1, "passive", "xfer"),
                new IStrategicBrain[] { PassiveBaselineBrain.Instance, side1TransfersCap },
                captureReplay: true);

            Assert.Equal(MatchEndReason.Completed, resCap.EndReason);
            Assert.Equal(1, resCap.SideResults[0].Rank);
            Assert.Equal(2, resCap.SideResults[1].Rank);
            Assert.Equal(1.0, resCap.SideResults[0].Metrics["domination_win"]);
            Assert.Equal(0.0, resCap.SideResults[1].Metrics["domination_win"]);
            Assert.Contains(resCap.Replay.SystemEvents, ev =>
                ev.EventKind == RecordedSystemEventKind.MatchCompleted && ReadEventByteReason(ev.Payload) == 2);
        }

        // 4. >= 75% contested zones -> MatchEndReason.Completed + MatchCompleted(reason=1) + dominator rank 1
        using (var hostZones = new AetheriaStrategicHost(Root, cfg2))
        {
            hostZones.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
            ActorKey side0 = hostZones.World.GetSideActor(0);
            ActorKey side1 = hostZones.World.GetSideActor(1);
            PlaceKey cap1 = hostZones.World.GetSideCapital(1).Value;

            // Collect non-capital stations owned by side 1 in contested cells so we trigger zone domination (reason=1) without touching cap1!
            var toFlipByCell = new Dictionary<CellKey, List<PlaceKey>>();
            foreach (CellKey c in hostZones.World.ContestedCells)
            {
                var list = hostZones.World.GetPlacesInCell(c)
                    .Where(p => p != cap1 && hostZones.World.GetStationOwner(p) == side1)
                    .ToList();
                if (list.Count > 0) toFlipByCell[c] = list;
            }

            var side1TransfersZones = new ScriptedBrain("zone-xfer", facts =>
            {
                if (facts.Tick != 1 || !toFlipByCell.TryGetValue(facts.Cell, out List<PlaceKey> list))
                {
                    return Array.Empty<StrategicOrderDraft>();
                }
                var drafts = new List<StrategicOrderDraft>(list.Count);
                for (int i = 0; i < list.Count; i++)
                {
                    drafts.Add(MakeDraft(facts, (uint)i, new TransferOwnershipOrder(list[i], side0, AetheriaNjordrWorld.OfficeKeyFor(side0, facts.Cell)), "zonexfer"));
                }
                return drafts;
            });

            MatchFixtureResult resZones = ValhallaMatchRunner.Run(
                hostZones,
                CreateFixture(2, seed: 1, "passive", "zonexfer"),
                new IStrategicBrain[] { PassiveBaselineBrain.Instance, side1TransfersZones },
                captureReplay: true);

            Assert.Equal(MatchEndReason.Completed, resZones.EndReason);
            Assert.Equal(1, resZones.SideResults[0].Rank);
            Assert.Equal(1.0, resZones.SideResults[0].Metrics["domination_win"]);
            Assert.Contains(resZones.Replay.SystemEvents, ev =>
                ev.EventKind == RecordedSystemEventKind.MatchCompleted && ReadEventByteReason(ev.Payload) == 1);
        }
    }

    [Fact]
    public void StrategicHost_48Hour2880TickHorizon_Timeout_AndAll16ReadMetrics()
    {
        string catalogRev = AetheriaStrategicHost.ComputeBootedCatalogSha256(Root);
        VerseConfig defaultCfg = AetheriaStrategicHost.CreateDefaultVerseConfig(2, "n3a-test", catalogRev);

        Assert.Equal("aetheria.strategic", defaultCfg.VerseId);
        Assert.Equal(1, defaultCfg.Revision);
        Assert.Equal(172800.0, defaultCfg.MaxSimSeconds);
        Assert.Equal(60.0, defaultCfg.FixedDt);
        Assert.Equal(2880L, defaultCfg.MaxTicks);
        Assert.Equal(16, defaultCfg.OntologyDigest.Length);
        Assert.Equal(AetheriaStrategicHost.ComputeOntologyDigest(2), defaultCfg.OntologyDigest);

        using var host = new AetheriaStrategicHost(Root, defaultCfg);
        MatchFixtureResult result = ValhallaMatchRunner.Run(
            host,
            CreateFixture(2, seed: 1, "passive-a", "passive-b"),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance },
            captureReplay: false);

        Assert.Equal(MatchEndReason.Timeout, result.EndReason);
        Assert.Equal(2880L, result.TickCount);
        Assert.Equal(172800.0, result.SimTime);

        string[] expectedKeys =
        {
            "economic_power_score",
            "territory_ratio",
            "contested_zones_controlled",
            "contested_zones_total",
            "welfare_ratio",
            "industrial_output",
            "stock_value",
            "treasury",
            "stations_owned",
            "capital_held",
            "orders_admitted",
            "orders_denied",
            "trades_settled",
            "hauls_settled",
            "transfers_applied",
            "domination_win"
        };

        for (int s = 0; s < 2; s++)
        {
            IReadOnlyDictionary<string, double> m = result.SideResults[s].Metrics;
            Assert.Equal(16, m.Count);
            foreach (string key in expectedKeys)
            {
                Assert.True(m.ContainsKey(key), $"Missing metric '{key}' on side {s}.");
                Assert.True(double.IsFinite(m[key]), $"Metric '{key}' is not finite.");
            }

            double expectedScore =
                m["territory_ratio"] * 400.0 +
                m["welfare_ratio"] * 300.0 +
                Math.Log10(1.0 + m["industrial_output"]) * 150.0 +
                Math.Log10(1.0 + m["stock_value"] + m["treasury"]) * 100.0 +
                m["capital_held"] * 50.0;
            Assert.Equal(expectedScore, m["economic_power_score"], precision: 10);
            Assert.Equal(0.0, m["domination_win"]);
        }

        // Verify tie-rank sharing when two sides have equal scores
        var tieHost = host;
        if (Math.Abs(result.SideResults[0].Metrics["economic_power_score"] - result.SideResults[1].Metrics["economic_power_score"]) < 1e-12)
        {
            Assert.Equal(1, result.SideResults[0].Rank);
            Assert.Equal(1, result.SideResults[1].Rank);
        }
    }

    [Fact]
    public void StrategicHost_ValhallaTournament_BaselineBrains_Mirrored()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 8);
        var seeds = new[]
        {
            new ScenarioSeedSpec("demo-terminus", 1),
            new ScenarioSeedSpec("demo-terminus", 2)
        };
        var bots = new[] { "qm", "opp", "passive" };
        var meta = bots.ToDictionary(
            id => id,
            id => new BotEntryMeta("builtin", id, SubmissionKind.BuiltIn, BotEntryMeta.ComputeBuiltInHash(id)),
            StringComparer.Ordinal);

        QuartermasterConfig qmCfg = AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root);
        Func<string, IStrategicBrain> mkBrain = id => id switch
        {
            "qm" => new QuartermasterBrain(qmCfg),
            "opp" => new OpportunistBrain(OpportunistConfig.Default),
            _ => PassiveBaselineBrain.Instance
        };

        BenchmarkRunResult runSeq = ValhallaTournamentRunner.Run(
            "strategic-smoke-seq",
            BenchmarkTrack.Quick,
            cfg,
            seeds,
            bots,
            meta,
            () => new AetheriaStrategicHost(Root, cfg),
            mkBrain,
            DateTimeOffset.UnixEpoch,
            mirrors: 2,
            captureReplays: true,
            maxParallelism: 1);

        BenchmarkRunResult runPar = ValhallaTournamentRunner.Run(
            "strategic-smoke-par",
            BenchmarkTrack.Quick,
            cfg,
            seeds,
            bots,
            meta,
            () => new AetheriaStrategicHost(Root, cfg),
            mkBrain,
            DateTimeOffset.UnixEpoch,
            mirrors: 2,
            captureReplays: true,
            maxParallelism: 2);

        Assert.Equal(runSeq.Fixtures.Count, runPar.Fixtures.Count);
        Assert.All(runPar.Fixtures, f => Assert.True(f.EndReason == MatchEndReason.Timeout || f.EndReason == MatchEndReason.Completed));
        Assert.All(runPar.Leaderboard, entry => Assert.Equal(0, entry.Faulted));

        for (int i = 0; i < runSeq.Fixtures.Count; i++)
        {
            Assert.Equal(runSeq.Fixtures[i].FinalDigest, runPar.Fixtures[i].FinalDigest);
            Assert.Equal(runSeq.Fixtures[i].TickCount, runPar.Fixtures[i].TickCount);
            Assert.Equal(runSeq.Fixtures[i].Replay.ToBytes(), runPar.Fixtures[i].Replay.ToBytes());
        }

        Assert.Equal(runSeq.Leaderboard.Count, runPar.Leaderboard.Count);
        for (int i = 0; i < runSeq.Leaderboard.Count; i++)
        {
            Assert.Equal(runSeq.Leaderboard[i].BotId, runPar.Leaderboard[i].BotId);
            Assert.Equal(runSeq.Leaderboard[i].ConservativeScore, runPar.Leaderboard[i].ConservativeScore, precision: 12);
        }
    }

    [Fact]
    public void StrategicHost_ReplayVerifier_RoundTrip_AndMutationDivergence()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 8);
        QuartermasterConfig qmCfg = AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root);
        var brains = new IStrategicBrain[]
        {
            new QuartermasterBrain(qmCfg),
            new OpportunistBrain(OpportunistConfig.Default)
        };
        MatchFixture fixture = CreateFixture(2, seed: 1, "qm", "opp");

        ValhallaReplayEnvelope envelope;
        using (var host1 = new AetheriaStrategicHost(Root, cfg))
        {
            MatchFixtureResult m = ValhallaMatchRunner.Run(host1, fixture, brains, captureReplay: true);
            envelope = m.Replay;
            Assert.NotNull(envelope);
            Assert.NotEmpty(envelope.CommandFrames);
        }

        byte[] wireBytes = envelope.ToBytes();
        ValhallaReplayEnvelope roundTrip = ValhallaReplayEnvelope.Read(wireBytes);

        // Verify canonical cmd.v1 framing on a command frame
        using (var ms = new MemoryStream(roundTrip.CommandFrames[0].Payload))
        using (var reader = new BinaryReader(ms, new UTF8Encoding(false), leaveOpen: true))
        {
            Assert.Equal(AetheriaStrategicHost.CmdWireTag, reader.ReadString());
            long tick = reader.ReadInt64();
            long nowMin = reader.ReadInt64();
            ulong orderDigest = reader.ReadUInt64();
            int orderKind = reader.ReadInt32();
            string oid = reader.ReadString();
            string ck = reader.ReadString();
            Assert.True(tick >= 1L);
            Assert.Equal(tick, nowMin);
            Assert.NotEqual(0UL, orderDigest);
            Assert.True(orderKind >= 1);
            Assert.False(string.IsNullOrEmpty(oid));
            Assert.False(string.IsNullOrEmpty(ck));
        }

        using (var hostVerify = new AetheriaStrategicHost(Root, cfg))
        {
            ReplayVerifyResult ok = ValhallaReplayVerifier.Verify(roundTrip, hostVerify, fixture, brains);
            Assert.True(ok.IsMatch, ok.MismatchReason ?? "Expected round-trip replay match.");

            // Mutate Seed -> MetadataMismatch
            MatchFixture wrongSeedFixture = CreateFixture(2, seed: 2, "qm", "opp");
            ReplayVerifyResult seedMismatch = ValhallaReplayVerifier.Verify(roundTrip, hostVerify, wrongSeedFixture, brains);
            Assert.False(seedMismatch.IsMatch);
            Assert.Equal(ReplayVerifyStatus.MetadataMismatch, seedMismatch.Status);

            // Mutate one RecordedSideCommand payload -> Diverged
            var mutatedCmds = roundTrip.CommandFrames.ToArray();
            byte[] badPayload = mutatedCmds[0].Payload;
            badPayload[badPayload.Length - 1] ^= 0xFF;
            mutatedCmds[0] = new ReplayCommandFrame(mutatedCmds[0].Tick, mutatedCmds[0].SideId, badPayload);

            var mutatedEnv = new ValhallaReplayEnvelope(
                roundTrip.VerseId,
                roundTrip.VerseRev,
                roundTrip.LeagueId,
                roundTrip.CodeRev,
                roundTrip.CatalogRev,
                roundTrip.OntologyDigest,
                roundTrip.ScenarioId,
                roundTrip.Seed,
                roundTrip.VariantTag,
                roundTrip.Roster,
                roundTrip.SideBotIds,
                roundTrip.EndReason,
                roundTrip.MaxSimSeconds,
                roundTrip.SimTime,
                roundTrip.TickCount,
                roundTrip.FixedDt,
                roundTrip.CpuBudgetMs,
                roundTrip.CpuPolicy,
                roundTrip.HostClass,
                roundTrip.SubmissionHashes,
                mutatedCmds,
                roundTrip.DigestFrames,
                roundTrip.SystemEvents,
                roundTrip.FinalDigest);

            ReplayVerifyResult diverged = ValhallaReplayVerifier.Verify(mutatedEnv, hostVerify, fixture, brains);
            Assert.False(diverged.IsMatch);
            Assert.Equal(ReplayVerifyStatus.Diverged, diverged.Status);
        }
    }

    [Fact]
    public void StrategicHost_CpuForfeitUnmetered_AndFaultAttribution()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 5);
        using var host = new AetheriaStrategicHost(Root, cfg);

        int side0Calls = 0;
        int side1Calls = 0;
        var b0 = new ScriptedBrain("b0", f => { side0Calls++; return Array.Empty<StrategicOrderDraft>(); });
        var b1 = new ScriptedBrain("b1", f => { side1Calls++; return Array.Empty<StrategicOrderDraft>(); });

        host.InitializeForFixture(CreateFixture(2, seed: 1, "b0", "b1"), new IStrategicBrain[] { b0, b1 });
        var meter = new SlotDecisionMeter(2, 0.0, CpuBudgetPolicy.Advisory);

        // Tick 1 metered; Tick 2 null meter; then forfeit side 0 and run Tick 3 metered
        host.Step(RegionClock.Span, meter);
        long calls0AfterTick1 = meter.GetCalls(0);
        long calls1AfterTick1 = meter.GetCalls(1);
        Assert.True(calls0AfterTick1 > 0);
        Assert.True(calls1AfterTick1 > 0);

        host.Step(RegionClock.Span, null); // null decisionMeter handled cleanly
        Assert.Equal(calls0AfterTick1, meter.GetCalls(0));

        host.OnSideForfeited(0);
        IReadOnlyList<RecordedSystemEvent> events = host.DrainSystemEvents();
        Assert.Contains(events, ev => ev.EventKind == RecordedSystemEventKind.SideForfeited);

        int side0CallsBeforeTick3 = side0Calls;
        host.Step(RegionClock.Span, meter);
        Assert.Equal(side0CallsBeforeTick3, side0Calls); // forfeited side brain is no longer invoked (swapped to PassiveBaselineBrain)
        Assert.Equal(calls0AfterTick1, meter.GetCalls(0)); // forfeited side is NOT metered
        Assert.True(meter.GetCalls(1) > calls1AfterTick1);

        // Fault attribution test: throwing brain on side 1 sets MatchEndReason.Faulted with exact Faulted SideId
        var throwingBrain = new ScriptedBrain("boom", _ => throw new InvalidOperationException("intentional-fault"));
        MatchFixtureResult faultRes = ValhallaMatchRunner.Run(
            host,
            CreateFixture(2, seed: 1, "passive", "boom"),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, throwingBrain });

        Assert.Equal(MatchEndReason.Faulted, faultRes.EndReason);
        Assert.False(faultRes.SideResults[0].Faulted);
        Assert.True(faultRes.SideResults[1].Faulted);
        Assert.Equal("intentional-fault", faultRes.SideResults[1].FaultMessage);
    }

    [Fact]
    public void StrategicHost_NoOmniscience_MultiCellIsolation()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 5);

        using var hostA = new AetheriaStrategicHost(Root, cfg);
        using var hostB = new AetheriaStrategicHost(Root, cfg);

        var obsA = new Dictionary<CellKey, List<ulong>>();
        var obsB = new Dictionary<CellKey, List<ulong>>();

        IStrategicBrain MakeObserver(Dictionary<CellKey, List<ulong>> sink)
        {
            return new ScriptedBrain("obs", facts =>
            {
                NjordrDigest d = NjordrDigest.Create("obs.facts.v1");
                d.WriteInt64(facts.Tick);
                facts.Cell.WriteTo(ref d);
                d.WriteInt32(facts.DelegatedPlaces.Count);
                for (int i = 0; i < facts.DelegatedPlaces.Count; i++) facts.DelegatedPlaces[i].WriteTo(ref d);
                d.WriteInt32(facts.Knowledge.Count);
                for (int i = 0; i < facts.Knowledge.Count; i++) facts.Knowledge[i].WriteTo(ref d);

                if (!sink.TryGetValue(facts.Cell, out List<ulong> list))
                {
                    list = new List<ulong>();
                    sink[facts.Cell] = list;
                }
                list.Add(d.Finish());
                return Array.Empty<StrategicOrderDraft>();
            });
        }

        hostA.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { MakeObserver(obsA), PassiveBaselineBrain.Instance });
        hostB.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { MakeObserver(obsB), PassiveBaselineBrain.Instance });

        Assert.True(hostA.World.ContestedCells.Count >= 2, "Expected >= 2 contested cells for multi-cell isolation.");

        // Pick two distinct contested cells where side 0 owns stations: cellA (unperturbed) and cellB (perturbed in hostB)
        ActorKey side0 = hostB.World.GetSideActor(0);
        CellKey cellA = hostB.World.ContestedCells.First(c => hostB.World.GetPlacesInCell(c).Any(p => hostB.World.GetStationOwner(p) == side0));
        CellKey cellB = hostB.World.ContestedCells.First(c => c != cellA && hostB.World.GetPlacesInCell(c).Any(p => hostB.World.GetStationOwner(p) == side0));

        // One OfficeKey per (side, contestedCell)
        Assert.NotEqual(
            AetheriaNjordrWorld.OfficeKeyFor(side0, cellA),
            AetheriaNjordrWorld.OfficeKeyFor(side0, cellB));

        // Perturb stock & shortages in cellB in hostB only (consume/empty bays & commit ConsumeStockOp on cellB station)
        PlaceKey placeB = hostB.World.GetPlacesInCell(cellB).First(p => hostB.World.GetStationOwner(p) == side0);
        OrbitalEntity entB = hostB.World.GetStationEntity(placeB);
        var clearOps = new List<LedgerOp>();
        foreach (SimpleCommodityData item in hostB.World.Cache.GetAll<SimpleCommodityData>())
        {
            CultRecordKey recKey = hostB.World.Cache.RefOf(item).Key;
            CommodityKey njKey = hostB.World.ToNjordrCommodity(recKey);
            long held = hostB.World.Ledger.GetStock(placeB, njKey);
            if (held > 0L)
            {
                clearOps.Add(new ConsumeStockOp(placeB, njKey, held, StockSinkKind.Destruction, "test-perturb"));
            }
        }
        foreach (EquippedCargoBay bay in entB.CargoBays)
        {
            foreach (ItemInstance item in bay.Cargo.Keys.ToList())
            {
                if (item is ICommodityStack) bay.Remove(item);
            }
        }
        if (clearOps.Count > 0)
        {
            Assert.True(hostB.World.Ledger.TryCommit(new LedgerCommit("perturb-cell-b", clearOps)).Succeeded);
        }

        for (int t = 1; t <= 4; t++)
        {
            hostA.Step(RegionClock.Span, null);
            hostB.Step(RegionClock.Span, null);
        }

        // Cell A observations must remain bit-identical despite perturbation in Cell B!
        Assert.Equal(obsA[cellA], obsB[cellA]);
    }

    private static Dictionary<OfficeKey, IStrategicBrain> BuildOfficeBrainMap(
        AetheriaNjordrWorld world,
        LocalAuthorityGate gate,
        IStrategicBrain side0Brain,
        IStrategicBrain side1Brain)
    {
        var map = new Dictionary<OfficeKey, IStrategicBrain>();
        ActorKey s0 = world.GetSideActor(0);
        foreach (CellKey cell in world.ContestedCells)
        {
            for (int s = 0; s < world.SideCount; s++)
            {
                ActorKey actor = world.GetSideActor(s);
                OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, cell);
                if (gate.TryGetOffice(office, out _))
                {
                    map[office] = actor == s0 ? side0Brain : side1Brain;
                }
            }
        }
        return map;
    }

    private static byte ReadEventByteReason(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var reader = new BinaryReader(ms, new UTF8Encoding(false), leaveOpen: true);
        Assert.Equal(AetheriaStrategicHost.EvtWireTag, reader.ReadString());
        byte kind = reader.ReadByte();
        Assert.Equal(2, kind);
        reader.ReadInt32(); // winnerSide
        reader.ReadInt64(); // tick
        return reader.ReadByte();
    }
}
