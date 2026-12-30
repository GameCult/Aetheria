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
            if (f.Tick == 5)
            {
                return new[] { MakeDraft(f, 0, new TradeOrder(seller, TradeSide.Sell, wantComm, 2, 1L), "sell-insolv") };
            }
            return Array.Empty<StrategicOrderDraft>();
        });
        ActorKey npcActor = w2.GetAllPlaces().Select(w2.GetStationOwner).First(a => a != s0 && a != s1);
        var b1Multi = new ScriptedBrain("multi-s1", f =>
            f.Cell == multiCell && f.Tick == 1
                ? new[]
                {
                    MakeDraft(f, 0, new TransferOwnershipOrder(seller, s0, AetheriaNjordrWorld.OfficeKeyFor(s0, multiCell)), "a-xfer-seller"),
                    MakeDraft(f, 1, new TransferOwnershipOrder(peerQ2b, npcActor, null), "b-xfer-npc")
                }
                : Array.Empty<StrategicOrderDraft>());
        var map2 = BuildOfficeBrainMap(w2, g2, b0Multi, b1Multi);

        d2.Step(map2); // tick 1 -> side1 admits TransferOwnershipOrder(seller -> side0, peerQ2b -> npcActor)
        d2.Step(map2); // tick 2 -> seller flips to side0, peerQ2b flips to npcActor
        d2.Step(map2); // tick 3 -> gate ingests OwnershipChanged & grants seller to side0; side0 emits Buy(wantComm)
        long q2BeforeBuy = w2.Ledger.GetStock(peerQ2b, wantComm);
        NjordrTickResult buyTick = d2.Step(map2); // tick 4 -> Buy executes! peerQ1b skipped (empty), peerQ2b fills! side0 emits Sell(wantComm)
        Assert.True(w2.Ledger.GetStock(peerQ2b, wantComm) < q2BeforeBuy);
        Assert.Equal(1.0, w2.GetSideMetrics(0)["trades_settled"]);
        DeliveryReceiptRecord tradeReceipt = buyTick.FactsOut
            .Select(r => r.Payload)
            .OfType<DeliveryReceiptRecord>()
            .FirstOrDefault(r => r.Succeeded && r.ReasonCode == "trade-settled");
        Assert.NotNull(tradeReceipt);
        Assert.Equal(wantComm, tradeReceipt.Commodity);
        Assert.Equal(2L, tradeReceipt.DeliveredUnits);
        var buyReports = buyTick.FactsOut
            .Where(r => r.Payload is MarketReportRecord mr && mr.Commodity == wantComm && mr.SettledVolume > 0L)
            .Select(r => (Place: r.Id.IssuerPlace, Report: (MarketReportRecord)r.Payload))
            .ToList();
        Assert.Contains(buyReports, x => x.Place == peerQ2b && x.Report.SettledVolume == 2L);
        Assert.Contains(buyReports, x => x.Place == seller && x.Report.SettledVolume == 2L);

        // Seed seller Products bay right before tick 5 and reconfigure peerQ1b to high Bid (90L) while still full Landing!
        EquippedCargoBay sellerProd = StationWants.RoleBays(sellerEnt, BayRole.Products).First();
        int sellerUnits = Math.Min(4, wantData.MaxStack);
        Assert.True(sellerProd.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(wantRec), Quantity = sellerUnits }));
        Assert.True(w2.Ledger.TryCommit(new LedgerCommit("q1-highbid", new LedgerOp[]
        {
            new IssueStockOp(seller, wantComm, sellerUnits, StockFlowKind.Genesis, "seller-sell-stock"),
            new IssueFundsOp(multiCell, npcActor, AetheriaNjordrWorld.SolCurrency, 100_000L, FundsFlowKind.Genesis, "npc-float"),
            new ConfigureMarketBandOp(peerQ1b, wantComm, s1, AetheriaNjordrWorld.SolCurrency,
                90L, PriceSpreadBps.Symmetric(500), new PriceBand(70L, 120L, 20L), "q1-high-bid")
        })).Succeeded);
        Assert.True(w2.Ledger.TryQuoteBand(peerQ1b, wantComm, out PriceQuote q1HighQ));
        Assert.True(w2.Ledger.TryQuoteBand(peerQ2b, wantComm, out PriceQuote q2SellQ));
        Assert.True(q1HighQ.BidPrice > q2SellQ.BidPrice);

        long s0SolBeforeSell = w2.Ledger.GetBalance(multiCell, s0, AetheriaNjordrWorld.SolCurrency);
        d2.Step(map2); // tick 5 -> Sell executes! peerQ1b skipped (full Landing), peerQ2b fills! side0 emits sell-insolv
        Assert.Equal(2.0, w2.GetSideMetrics(0)["trades_settled"]);
        long s0SolDelta = w2.Ledger.GetBalance(multiCell, s0, AetheriaNjordrWorld.SolCurrency) - s0SolBeforeSell;
        Assert.Equal(2L * q2SellQ.BidPrice, s0SolDelta);

        // Now clear peerQ1b's filler so peerQ1b HAS physical Landing room, BUT drain s1's Sol < BidPrice so peerQ1b is INSOLVENT!
        foreach (var l in StationWants.Landing(q1Ent, wantRec).Where(l => l.Bays.Count > 0))
        {
            foreach (EquippedCargoBay bay in l.Bays)
            {
                foreach (ItemInstance item in bay.Cargo.Keys.Where(k => k.Data.Key.Equals(fillerKey)).ToList())
                {
                    bay.Remove(item);
                }
            }
        }
        long q1FillerLedger = w2.Ledger.GetStock(peerQ1b, fillerComm) - w2.CountTotalBayStock(peerQ1b, fillerComm);
        long s1SolNow = w2.Ledger.GetBalance(multiCell, s1, AetheriaNjordrWorld.SolCurrency);
        var insolvOps = new List<LedgerOp>();
        if (q1FillerLedger > 0L)
        {
            insolvOps.Add(new ConsumeStockOp(peerQ1b, fillerComm, q1FillerLedger, StockSinkKind.Destruction, "clear-q1-filler"));
        }
        if (s1SolNow > 1L)
        {
            insolvOps.Add(new SinkFundsOp(multiCell, s1, AetheriaNjordrWorld.SolCurrency, s1SolNow - 1L, FundsSinkKind.Destruction, "drain-s1-sol"));
        }
        Assert.True(sellerProd.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(wantRec), Quantity = 2 }));
        insolvOps.Add(new IssueStockOp(seller, wantComm, 2L, StockFlowKind.Genesis, "seller-insolv-stock"));
        Assert.True(w2.Ledger.TryCommit(new LedgerCommit("q1-insolvent-prep", insolvOps)).Succeeded);
        Assert.True(AetheriaNjordrWorld.TryDeliverToLanding(q1Ent, wantData, wantRec, 2, allowUnorderedProductsFallback: false, commit: false) >= 2);
        Assert.True(w2.Ledger.GetBalance(multiCell, s1, AetheriaNjordrWorld.SolCurrency) < q1HighQ.BidPrice);

        Assert.True(w2.Ledger.TryQuoteBand(peerQ2b, wantComm, out PriceQuote q2InsolvSellQ));
        long s0SolBeforeInsolvSell = w2.Ledger.GetBalance(multiCell, s0, AetheriaNjordrWorld.SolCurrency);
        d2.Step(map2); // tick 6 -> sell-insolv executes! peerQ1b skipped (insolvent s1), solvent npcActor peerQ2b fills!
        Assert.Equal(3.0, w2.GetSideMetrics(0)["trades_settled"]);
        Assert.Equal(2L * q2InsolvSellQ.BidPrice, w2.Ledger.GetBalance(multiCell, s0, AetheriaNjordrWorld.SolCurrency) - s0SolBeforeInsolvSell);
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

        // Find a contested place owned by side 0 with >= 1 peer in cellA, and a DIFFERENT contested cell for cross-cell rejection test
        CellKey cellA = world.ContestedCells.First(c =>
            world.GetPlacesInCell(c).Any(p => world.GetStationOwner(p) == side0) &&
            world.GetPlacesInCell(c).Any(p => world.GetStationOwner(p) != side0));
        CellKey cellB = world.ContestedCells.First(c => c != cellA);
        PlaceKey targetPlace = world.GetPlacesInCell(cellA).First(p => world.GetStationOwner(p) == side0);
        PlaceKey peerInCellA = world.GetPlacesInCell(cellA).First(p => world.GetStationOwner(p) != side0);
        OfficeKey wrongCellOffice = AetheriaNjordrWorld.OfficeKeyFor(side1, cellB);
        OfficeKey rightCellOffice = AetheriaNjordrWorld.OfficeKeyFor(side1, cellA);
        ActorKey unknownActor = new ActorKey(new ImportKey("aetheria.faction", "non-existent-faction"));

        // Find a configured commodity on targetPlace with Landing room so a post-transfer Buy WOULD fill if owner guard failed
        CommodityKey sampleComm = default;
        CultRecordKey sampleRecKey = default;
        OrbitalEntity targetEnt = world.GetStationEntity(targetPlace);
        foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
        {
            CultRecordKey rk = world.Cache.RefOf(item).Key;
            CommodityKey ck = world.ToNjordrCommodity(rk);
            if (world.Ledger.TryGetMarketConfig(targetPlace, ck, out _) &&
                StationWants.Landing(targetEnt, rk).Any(l => l.Bays.Count > 0 && l.Room >= 1))
            {
                sampleComm = ck;
                sampleRecKey = rk;
                break;
            }
        }
        Assert.False(sampleComm.IsEmpty);

        // Tick 1: submit cross-cell ReceivingOffice and unknown-actor NewOwner -> must NOT mutate ownership
        // Tick 2: submit valid TransferOwnershipOrder with ReceivingOffice == null (ordered FIRST via "a-validnull"),
        //         PLUS duplicate same-tick flip ("b-dupxfer"), PLUS same-tick TradeOrder ("c-postxfertrade") by old owner!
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
                    MakeDraft(facts, 0, new TransferOwnershipOrder(targetPlace, side1, null), "a-validnull"),
                    MakeDraft(facts, 1, new TransferOwnershipOrder(targetPlace, side1, null), "b-dupxfer"),
                    MakeDraft(facts, 2, new TradeOrder(targetPlace, TradeSide.Buy, sampleComm, 1, 999999L), "c-postxfertrade")
                };
            }
            return Array.Empty<StrategicOrderDraft>();
        });

        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { side0Brain, PassiveBaselineBrain.Instance });
        world = host.World;
        gate = host.Gate;

        // Seed a fillable peer for sampleComm in cellA (Owned by NPC/peerInCellA, NOT side0) so postxfertrade would settle if unguarded!
        OrbitalEntity peerEntA = world.GetStationEntity(peerInCellA);
        EquippedCargoBay peerProdA = StationWants.RoleBays(peerEntA, BayRole.Products).FirstOrDefault();
        if (peerProdA != null && peerProdA.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(sampleRecKey), Quantity = 1 }))
        {
            var opsA = new List<LedgerOp> { new IssueStockOp(peerInCellA, sampleComm, 1L, StockFlowKind.Genesis, "peer-a-stock") };
            if (!world.Ledger.TryGetMarketConfig(peerInCellA, sampleComm, out _))
            {
                opsA.Add(new ConfigureMarketBandOp(peerInCellA, sampleComm, world.GetStationOwner(peerInCellA),
                    AetheriaNjordrWorld.SolCurrency, 50L, PriceSpreadBps.Symmetric(500), new PriceBand(20L, 100L, 20L), "peer-a-cfg"));
            }
            Assert.True(world.Ledger.TryCommit(new LedgerCommit("peer-a-prep", opsA)).Succeeded);
        }
        Assert.True(world.CountProductsStock(peerInCellA, sampleComm) >= 1);

        host.Step(RegionClock.Span, null); // Tick 1: emits crosscell & unknown
        host.Step(RegionClock.Span, null); // Tick 2: executes crosscell & unknown -> must NOT flip!
        Assert.Equal(side0, world.GetStationOwner(targetPlace));
        Assert.Equal(world.Cache.RefOf(world.GetStationEntity(targetPlace).Faction).Key, world.Cache.RefOf(world.Galaxy.Factions[0]).Key);

        host.DrainSystemEvents();
        host.Step(RegionClock.Span, null); // Tick 3: executes a-validnull (flips owner, emits OwnershipChanged), skips b-dupxfer & c-postxfertrade!
        Assert.Equal(side1, world.GetStationOwner(targetPlace));
        Assert.Equal(world.Cache.RefOf(world.GetStationEntity(targetPlace).Faction).Key, world.Cache.RefOf(world.Galaxy.Factions[1]).Key);
        Assert.True(world.Ledger.TryGetMarketConfig(targetPlace, sampleComm, out MarketBandConfig reboundCfg));
        Assert.Equal(side1, reboundCfg.Operator);
        Assert.Equal(0.0, world.GetSideMetrics(0)["trades_settled"]);

        // Tick 4: gate ingests OwnershipChangedRecord -> AssignToUniqueAcceptingOffice returns null (multiple offices for side1),
        //         and AetheriaStrategicHost runs guarded gate.GrantPlace(rightCellOffice, targetPlace) and emits evt.v1 kind=1!
        host.Step(RegionClock.Span, null);
        Assert.True(gate.TryGetPlaceOwner(targetPlace, out ActorKey gateOwner));
        Assert.Equal(side1, gateOwner);
        Assert.Contains(targetPlace, gate.GetDelegatedPlaces(rightCellOffice));
        Assert.DoesNotContain(targetPlace, gate.GetDelegatedPlaces(AetheriaNjordrWorld.OfficeKeyFor(side0, cellA)));
        Assert.Equal(1.0, world.GetSideMetrics(1)["transfers_applied"]);

        IReadOnlyList<RecordedSystemEvent> xferEvents = host.DrainSystemEvents();
        RecordedSystemEvent xferEvt = Assert.Single(xferEvents, ev => ev.EventKind == RecordedSystemEventKind.HostDiagnostic);
        using (var ms = new MemoryStream(xferEvt.Payload))
        using (var reader = new BinaryReader(ms, new UTF8Encoding(false), leaveOpen: true))
        {
            Assert.Equal(AetheriaStrategicHost.EvtWireTag, reader.ReadString());
            Assert.Equal((byte)1, reader.ReadByte());
            Assert.Equal(targetPlace.ToString(), reader.ReadString());
            Assert.Equal(side0.ToString(), reader.ReadString());
            Assert.Equal(side1.ToString(), reader.ReadString());
            Assert.Contains("a-validnull", reader.ReadString());
            Assert.Equal(string.Empty, reader.ReadString()); // nullable assignedOffice encoded as ""
            Assert.Equal(ms.Length, ms.Position);
        }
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
        var ckRaceDefault = new CommitmentKey(side0, "ob-racedefault", 0);

        CommodityKey anyComm = default;
        CultRecordKey anyRecKey = default;
        foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
        {
            CultRecordKey rk = world.Cache.RefOf(item).Key;
            CommodityKey ck = world.ToNjordrCommodity(rk);
            if (world.Ledger.TryGetMarketConfig(placeA, ck, out _)) { anyComm = ck; anyRecKey = rk; break; }
        }
        Assert.False(anyComm.IsEmpty);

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
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.SettleFromEscrow, null, anyComm, 1L, 100L, cellA)),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "post3", 0),
                        ckRaceDefault,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.CancelOrDefault, null, anyComm, 999_999L, 0L, null))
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
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, null, 50L, "badparty")),
                    new StrategicOrderDraft(
                        new OrderId(officeA, "settle3-default", 0),
                        ckRaceDefault,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Defaulted, side1, 0L, "defaulted"))
                };
            }
            if (facts.Tick == 4)
            {
                // PaidAmount > escrow.Amount (150 > 100) must fail without releasing escrow!
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "settle2-overpay", 0),
                        ckEscrow,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Discharged, side1, 150L, "overpay"))
                };
            }
            if (facts.Tick == 6)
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
        LocalAuthorityGate gate = host.Gate;

        long side0SolStart = world.Ledger.GetBalance(cellA, side0, AetheriaNjordrWorld.SolCurrency);
        long side1SolStart = world.Ledger.GetBalance(cellA, side1, AetheriaNjordrWorld.SolCurrency);

        host.Step(RegionClock.Span, null); // tick 1: PostObligations emitted
        host.Step(RegionClock.Span, null); // tick 2: PostObligations executed -> escrow locked for ckEscrow (side0 - 100)
        Assert.True(world.Ledger.TryGetEscrow(ckEscrow, out EscrowHold locked) && locked.Amount == 100L);
        Assert.Equal(side0SolStart - 100L, world.Ledger.GetBalance(cellA, side0, AetheriaNjordrWorld.SolCurrency));
        Assert.True(gate.TryGetCommitment(ckNoEscrow, out CommitmentRecord rec1) && rec1.Status == CommitmentStatus.Active);
        Assert.True(gate.TryGetCommitment(ckEscrow, out CommitmentRecord rec2) && rec2.Status == CommitmentStatus.Active);
        Assert.True(gate.TryGetCommitment(ckRaceDefault, out CommitmentRecord rec3) && rec3.Status == CommitmentStatus.Active);

        // Make ckEscrow stock >= Quantity (1) AND test DrainFulfilledObligations does NOT discharge escrowed ckEscrow,
        // AND test same-tick ContractSettlementOrder(Defaulted) on ckRaceDefault is NOT preempted when stock >= Quantity!
        EquippedCargoBay placeAProd = StationWants.RoleBays(world.GetStationEntity(placeA), BayRole.Products).FirstOrDefault()
            ?? world.GetStationEntity(placeA).CargoBays[0];
        Assert.True(placeAProd.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(anyRecKey), Quantity = 1 }));
        Assert.True(world.Ledger.TryCommit(new LedgerCommit("contract-stock", new LedgerOp[]
        {
            new IssueStockOp(placeA, anyComm, 1L, StockFlowKind.Genesis, "contract-stock")
        })).Succeeded);
        // Also ensure ckRaceDefault's Quantity (via fresh world test below) is tested against stock >= Quantity directly!

        host.Step(RegionClock.Span, null); // tick 3: settle1, settle2-bad, settle3-default admitted
        host.Step(RegionClock.Span, null); // tick 4: settle1, settle2-bad, settle3-default executed; settle2-overpay admitted
        Assert.True(world.Ledger.TryGetEscrow(ckEscrow, out _));

        host.Step(RegionClock.Span, null); // tick 5: gate ingests tick 4 receipts -> ckNoEscrow Discharged, ckRaceDefault Defaulted, ckEscrow Active!
        Assert.True(gate.TryGetCommitment(ckNoEscrow, out CommitmentRecord rec1After) && rec1After.Status == CommitmentStatus.Discharged);
        Assert.True(gate.TryGetCommitment(ckRaceDefault, out CommitmentRecord rec3After) && rec3After.Status == CommitmentStatus.Defaulted);
        Assert.True(gate.TryGetCommitment(ckEscrow, out CommitmentRecord rec2After) && rec2After.Status == CommitmentStatus.Active);
        Assert.True(world.Ledger.TryGetEscrow(ckEscrow, out _)); // overpay failed, escrow still locked!

        host.Step(RegionClock.Span, null); // tick 6: settle2-ok admitted
        host.Step(RegionClock.Span, null); // tick 7: settle2-ok executed -> SettleEscrowOp pays 80 to side1, refunds 20 to side0!
        Assert.False(world.Ledger.TryGetEscrow(ckEscrow, out _));
        Assert.Equal(side1SolStart + 80L, world.Ledger.GetBalance(cellA, side1, AetheriaNjordrWorld.SolCurrency));
        Assert.Equal(side0SolStart - 80L, world.Ledger.GetBalance(cellA, side0, AetheriaNjordrWorld.SolCurrency));

        host.Step(RegionClock.Span, null); // tick 8: gate ingests receipt -> ckEscrow Discharged!
        Assert.True(gate.TryGetCommitment(ckEscrow, out CommitmentRecord rec2Final) && rec2Final.Status == CommitmentStatus.Discharged);
        Assert.True(world.Ledger.VerifyConservation());

        // Regression test for cut-n3a.s1.drain-preempts-admitted-settlement:
        // Escrow-free obligation with Quantity=1; stock reaches 1 on tick 3 when ContractSettlementOrder(Defaulted) is admitted.
        // DrainFulfilledObligations MUST skip it so tick 4 executes Defaulted (NOT preempted to Discharged on tick 3)!
        var ckPreempt = new CommitmentKey(side0, "ob-nopreempt", 0);
        var raceBrain = new ScriptedBrain("race-default", facts =>
        {
            if (facts.Cell != cellA) return Array.Empty<StrategicOrderDraft>();
            if (facts.Tick == 1)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "race-post", 0),
                        ckPreempt,
                        new PostObligationOrder(placeA, CommitmentKind.Obligation, side1, new FictionalMinutes(50), null, DormancyPolicy.CancelOrDefault, null, anyComm, 1L, 0L, null))
                };
            }
            if (facts.Tick == 3)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeA, "race-settle", 0),
                        ckPreempt,
                        new ContractSettlementOrder(placeA, CommitmentStatus.Defaulted, side1, 0L, "late"))
                };
            }
            return Array.Empty<StrategicOrderDraft>();
        });
        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[] { raceBrain, PassiveBaselineBrain.Instance });
        world = host.World;
        gate = host.Gate;

        // Ensure placeA starts with 0 of anyComm so tick 2 does not drain ckPreempt
        OrbitalEntity raceEnt = world.GetStationEntity(placeA);
        foreach (EquippedCargoBay bay in raceEnt.CargoBays)
        {
            foreach (ItemInstance item in bay.Cargo.Keys.Where(k => k.Data.Key.Equals(anyRecKey)).ToList())
            {
                bay.Remove(item);
            }
        }
        long raceClear = world.Ledger.GetStock(placeA, anyComm) - world.CountTotalBayStock(placeA, anyComm);
        if (raceClear > 0L)
        {
            Assert.True(world.Ledger.TryCommit(new LedgerCommit("race-clear", new LedgerOp[]
            {
                new ConsumeStockOp(placeA, anyComm, raceClear, StockSinkKind.Destruction, "clear")
            })).Succeeded);
        }

        host.Step(RegionClock.Span, null); // tick 1: post emitted
        host.Step(RegionClock.Span, null); // tick 2: post executed, stock=0 -> stays Active
        Assert.True(gate.TryGetCommitment(ckPreempt, out CommitmentRecord rT2) && rT2.Status == CommitmentStatus.Active);

        // Bring stock >= 1 before tick 3 so DrainFulfilledObligations WOULD discharge if not skipped for admitted ContractSettlementOrder!
        EquippedCargoBay raceProd = StationWants.RoleBays(raceEnt, BayRole.Products).FirstOrDefault() ?? raceEnt.CargoBays[0];
        Assert.True(raceProd.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(anyRecKey), Quantity = 1 }));
        Assert.True(world.Ledger.TryCommit(new LedgerCommit("race-arrive", new LedgerOp[]
        {
            new IssueStockOp(placeA, anyComm, 1L, StockFlowKind.Genesis, "arrive")
        })).Succeeded);

        host.Step(RegionClock.Span, null); // tick 3: ContractSettlementOrder(Defaulted) admitted -> MUST stay Active!
        Assert.True(gate.TryGetCommitment(ckPreempt, out CommitmentRecord rT3) && rT3.Status == CommitmentStatus.Active);

        host.Step(RegionClock.Span, null); // tick 4: Defaulted executed, receipt emitted
        host.Step(RegionClock.Span, null); // tick 5: gate ingests receipt -> Defaulted!
        Assert.True(gate.TryGetCommitment(ckPreempt, out CommitmentRecord rT5) && rT5.Status == CommitmentStatus.Defaulted);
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
            "passive_baseline_score",
            "economic_power_delta",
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
            Assert.Equal(18, m.Count);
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
            Assert.Equal(m["economic_power_score"], m["passive_baseline_score"], precision: 10);
            Assert.Equal(0.0, m["economic_power_delta"], precision: 12);
            Assert.Equal(0.0, m["domination_win"]);
        }

        // Raw score is asymmetric on seed 1, yet passive-vs-passive ties at Rank 1 on both sides.
        Assert.NotEqual(result.SideResults[0].Metrics["economic_power_score"], result.SideResults[1].Metrics["economic_power_score"]);
        Assert.Equal(1, result.SideResults[0].Rank);
        Assert.Equal(1, result.SideResults[1].Rank);
    }

    [Fact]
    public void StrategicHost_GetPlacements_TieSharesRank()
    {
        // Part 1 (BUG-S1): On DemoTerminus seed 1 with 4 sides, transferring sides 2 & 3's stations away on tick 1
        // leaves them with 0 stations on tick 2 -> tick-2 welfare is 0.0 (not 1.0), so 2-tick average welfare_ratio
        // is 0.5 and raw economic_power_score is 150.0 (not 300.0).
        VerseConfig tieCfg = CreateShortConfig(sideCount: 4, maxTicks: 5);
        using var tieHost = new AetheriaStrategicHost(Root, tieCfg);
        var initBrains = new IStrategicBrain[]
        {
            PassiveBaselineBrain.Instance,
            PassiveBaselineBrain.Instance,
            PassiveBaselineBrain.Instance,
            PassiveBaselineBrain.Instance
        };
        tieHost.InitializeForFixture(CreateFixture(4, seed: 1), initBrains);
        AetheriaNjordrWorld tieWorld = tieHost.World;
        ActorKey ts0 = tieWorld.GetSideActor(0);
        ActorKey ts1 = tieWorld.GetSideActor(1);
        ActorKey ts2 = tieWorld.GetSideActor(2);
        ActorKey ts3 = tieWorld.GetSideActor(3);
        var s2Places = tieWorld.GetAllPlaces().Where(p => tieWorld.GetStationOwner(p) == ts2).ToList();
        var s3Places = tieWorld.GetAllPlaces().Where(p => tieWorld.GetStationOwner(p) == ts3).ToList();

        var tieB2 = new ScriptedBrain("tie2", f =>
        {
            if (f.Tick != 1) return Array.Empty<StrategicOrderDraft>();
            var mine = s2Places.Where(p => tieWorld.GetPlaceCell(p) == f.Cell).ToList();
            return mine.Select((p, idx) => MakeDraft(f, (uint)idx, new TransferOwnershipOrder(p, ts0, null), "tie-s2")).ToArray();
        });
        var tieB3 = new ScriptedBrain("tie3", f =>
        {
            if (f.Tick != 1) return Array.Empty<StrategicOrderDraft>();
            var mine = s3Places.Where(p => tieWorld.GetPlaceCell(p) == f.Cell).ToList();
            return mine.Select((p, idx) => MakeDraft(f, (uint)idx, new TransferOwnershipOrder(p, ts1, null), "tie-s3")).ToArray();
        });
        tieHost.InitializeForFixture(
            CreateFixture(4, seed: 1),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance, tieB2, tieB3 });
        tieWorld = tieHost.World;
        tieHost.Step(RegionClock.Span, null); // tick 1: emit transfers (both sides 2 & 3 have welfare=1.0, ind=0)
        tieHost.Step(RegionClock.Span, null); // tick 2: execute transfers (both sides 2 & 3 now own 0 stations -> tick-2 welfare=0.0)
        Assert.False(tieHost.IsCompleted);

        var eqOps = new List<LedgerOp>();
        foreach (CellKey c in tieWorld.AllCells)
        {
            long b2 = tieWorld.Ledger.GetBalance(c, ts2, AetheriaNjordrWorld.SolCurrency);
            long b3 = tieWorld.Ledger.GetBalance(c, ts3, AetheriaNjordrWorld.SolCurrency);
            if (b2 > 0L) eqOps.Add(new SinkFundsOp(c, ts2, AetheriaNjordrWorld.SolCurrency, b2, FundsSinkKind.Destruction, "eq2"));
            if (b3 > 0L) eqOps.Add(new SinkFundsOp(c, ts3, AetheriaNjordrWorld.SolCurrency, b3, FundsSinkKind.Destruction, "eq3"));
        }
        Assert.True(tieWorld.Ledger.TryCommit(new LedgerCommit("tie-eq", eqOps)).Succeeded);

        IReadOnlyDictionary<string, double> m2 = tieWorld.GetSideMetrics(2);
        IReadOnlyDictionary<string, double> m3 = tieWorld.GetSideMetrics(3);
        Assert.Equal(0.5, m2["welfare_ratio"], precision: 12);
        Assert.Equal(0.5, m3["welfare_ratio"], precision: 12);
        Assert.Equal(150.0, m2["economic_power_score"], precision: 12);
        Assert.Equal(150.0, m3["economic_power_score"], precision: 12);

        // Part 2 (BUG-S0): GetPlacements() competition tie-rank sharing on equal economic_power_delta.
        // (a) Two passive sides tie at Rank 1.
        VerseConfig twoCfg = CreateShortConfig(sideCount: 2, maxTicks: 3);
        using (var passiveHost = new AetheriaStrategicHost(Root, twoCfg))
        {
            passiveHost.InitializeForFixture(
                CreateFixture(2, seed: 1, "passive-a", "passive-b"),
                new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
            passiveHost.Step(RegionClock.Span, null);
            passiveHost.Step(RegionClock.Span, null);
            IReadOnlyList<int> passivePlacements = passiveHost.GetPlacements();
            Assert.Equal(1, passivePlacements[0]);
            Assert.Equal(1, passivePlacements[1]);
        }

        // (b) 4-side run where side 0 transfers a station to side 1 while sides 2 & 3 stay passive:
        // side 1 has delta > 0 (Rank 1), sides 2 & 3 share delta == 0.0 (Rank 2, 2), side 0 has delta < 0 (Rank 4).
        tieHost.InitializeForFixture(CreateFixture(4, seed: 1), initBrains);
        AetheriaNjordrWorld probeWorld = tieHost.World;
        ActorKey p0 = probeWorld.GetSideActor(0);
        ActorKey p1 = probeWorld.GetSideActor(1);
        PlaceKey s0Station = probeWorld.GetAllPlaces().First(p => probeWorld.GetStationOwner(p) == p0);
        CellKey s0Cell = probeWorld.GetPlaceCell(s0Station);

        var giveAwayB0 = new ScriptedBrain("give0", f =>
        {
            if (f.Tick != 1 || f.Cell != s0Cell) return Array.Empty<StrategicOrderDraft>();
            return new[] { MakeDraft(f, 0u, new TransferOwnershipOrder(s0Station, p1, null), "give-s0") };
        });
        tieHost.InitializeForFixture(
            CreateFixture(4, seed: 1),
            new IStrategicBrain[] { giveAwayB0, PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
        tieHost.Step(RegionClock.Span, null);
        tieHost.Step(RegionClock.Span, null);
        Assert.False(tieHost.IsCompleted);

        Assert.True(tieHost.ReadMetrics(1)["economic_power_delta"] > 0.0);
        Assert.Equal(0.0, tieHost.ReadMetrics(2)["economic_power_delta"], precision: 12);
        Assert.Equal(0.0, tieHost.ReadMetrics(3)["economic_power_delta"], precision: 12);
        Assert.True(tieHost.ReadMetrics(0)["economic_power_delta"] < 0.0);

        IReadOnlyList<int> placements = tieHost.GetPlacements();
        Assert.Equal(1, placements[1]);
        Assert.Equal(2, placements[2]);
        Assert.Equal(2, placements[3]);
        Assert.Equal(4, placements[0]);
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
        RecordedSystemEvent forfeitEvt = Assert.Single(events, ev => ev.EventKind == RecordedSystemEventKind.SideForfeited);
        using (var ms = new MemoryStream(forfeitEvt.Payload))
        using (var reader = new BinaryReader(ms, new UTF8Encoding(false), leaveOpen: true))
        {
            Assert.Equal(AetheriaStrategicHost.EvtWireTag, reader.ReadString());
            Assert.Equal((byte)3, reader.ReadByte());
            Assert.Equal(0, reader.ReadInt32());
            Assert.Equal(2L, reader.ReadInt64());
            Assert.Equal(ms.Length, ms.Position);
        }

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

    [Fact]
    public void StrategicWorld_OptionalGateFlow_PreservesBayLedgerParity_AndSolBudget()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 6);
        using var host = new AetheriaStrategicHost(Root, cfg, new AetheriaGateConfig(enabled: true, maxUnitsPerTick: 500L));
        host.InitializeForFixture(
            CreateFixture(2, seed: 1),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });

        AetheriaNjordrWorld world = host.World;
        IReadOnlyList<PlaceKey> places = world.GetAllPlaces();
        double treasuryBefore = world.GetSideMetrics(0)["treasury"] + world.GetSideMetrics(1)["treasury"];

        for (int t = 1; t <= 6; t++)
        {
            host.Step(RegionClock.Span, null);
            Assert.True(world.Ledger.VerifyConservation());
            foreach (PlaceKey place in places)
            {
                foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
                {
                    CommodityKey njKey = world.ToNjordrCommodity(world.Cache.RefOf(item).Key);
                    Assert.Equal(world.CountTotalBayStock(place, njKey), world.Ledger.GetStock(place, njKey));
                }
            }
        }

        double treasuryAfter = world.GetSideMetrics(0)["treasury"] + world.GetSideMetrics(1)["treasury"];
        Assert.True(treasuryAfter < treasuryBefore, "Expected enabled gate flow to spend Sol importing under-target commodities.");
    }

    [Fact]
    public void StrategicWorld_TryDeliverToLanding_MultiBayFragmentedFill_AndExactRollback()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 5);
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(
            CreateFixture(2, seed: 1),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
        AetheriaNjordrWorld world = host.World;

        OrbitalEntity targetStation = null;
        CultRecordKey targetRecKey = default;
        SimpleCommodityData targetData = null;
        IReadOnlyList<EquippedCargoBay> twoBays = null;

        foreach (PlaceKey place in world.GetAllPlaces())
        {
            OrbitalEntity ent = world.GetStationEntity(place);
            foreach (CultRecordKey k in StationWants.Of(ent))
            {
                SimpleCommodityData sc = world.Cache.Get<SimpleCommodityData>(k);
                if (sc == null || sc.MaxStack < 5) continue;
                var match = StationWants.Landing(ent, k).FirstOrDefault(l => l.Bays.Count >= 2 && l.Room >= sc.MaxStack * 2);
                if (match.Bays != null)
                {
                    targetStation = ent;
                    targetRecKey = k;
                    targetData = sc;
                    twoBays = match.Bays;
                    break;
                }
            }
            if (targetStation != null) break;
        }

        Assert.NotNull(targetStation);
        Assert.NotNull(twoBays);

        EquippedCargoBay bay0 = twoBays[0];
        EquippedCargoBay bay1 = twoBays[1];
        for (int b = 0; b < twoBays.Count; b++)
        {
            foreach (ItemInstance existing in twoBays[b].Cargo.Keys.ToList())
            {
                twoBays[b].Remove(existing);
            }
        }

        SimpleCommodityData fillerData = world.Cache.GetAll<SimpleCommodityData>()
            .First(d => !world.Cache.RefOf(d).Key.Equals(targetRecKey));
        CultRecordKey fillerKey = world.Cache.RefOf(fillerData).Key;

        // Fragmented multi-bay layout: bay0Free=2, bay1Free=3, all remaining cells across bays filled -> req=5 must fill 5!
        var stack0 = new SimpleCommodity { Data = new CultRecordRef<ItemData>(targetRecKey), Quantity = targetData.MaxStack - 2 };
        var stack1 = new SimpleCommodity { Data = new CultRecordRef<ItemData>(targetRecKey), Quantity = targetData.MaxStack - 3 };
        Assert.True(bay0.TryStore(stack0));
        Assert.True(bay1.TryStore(stack1));
        var origin0 = bay0.Cargo[stack0];
        var origin1 = bay1.Cargo[stack1];

        for (int b = 0; b < twoBays.Count; b++)
        {
            while (twoBays[b].TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(fillerKey), Quantity = 1 })) { }
        }

        float m0 = bay0.Mass;
        float t0 = bay0.ThermalMass;
        float m1 = bay1.Mass;
        float t1 = bay1.ThermalMass;

        int fit = AetheriaNjordrWorld.TryDeliverToLanding(
            targetStation, targetData, targetRecKey, 5, allowUnorderedProductsFallback: false, commit: false);
        Assert.Equal(5, fit);
        Assert.Equal(targetData.MaxStack - 2, stack0.Quantity);
        Assert.Equal(targetData.MaxStack - 3, stack1.Quantity);
        Assert.Equal(origin0, bay0.Cargo[stack0]);
        Assert.Equal(origin1, bay1.Cargo[stack1]);
        Assert.Equal(m0, bay0.Mass);
        Assert.Equal(t0, bay0.ThermalMass);
        Assert.Equal(m1, bay1.Mass);
        Assert.Equal(t1, bay1.ThermalMass);

        int committed = AetheriaNjordrWorld.TryDeliverToLanding(
            targetStation, targetData, targetRecKey, 5, allowUnorderedProductsFallback: false, commit: true);
        Assert.Equal(5, committed);
        Assert.Equal(targetData.MaxStack, stack0.Quantity);
        Assert.Equal(targetData.MaxStack, stack1.Quantity);
    }

    [Fact]
    public void StrategicHost_KnowledgeCapRetainsTwoConsecutiveTicks_AndQuartermasterLowOrderSpam()
    {
        const long Ticks = 60L;
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: Ticks);
        QuartermasterConfig qmCfg = AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root);
        var qm = new QuartermasterBrain(qmCfg);

        var spyQm = new ScriptedBrain(qm.BrainKind, facts =>
        {
            if (facts.Tick >= 3)
            {
                var ticksByMarket = new Dictionary<(PlaceKey Place, CommodityKey Commodity), HashSet<long>>();
                foreach (StrategicRecord rec in facts.Knowledge)
                {
                    if (rec.IsCarriedCopy || rec.OriginCell != facts.Cell) continue;
                    if (rec.Payload is MarketReportRecord mr)
                    {
                        var key = (rec.Id.IssuerPlace, mr.Commodity);
                        if (!ticksByMarket.TryGetValue(key, out HashSet<long> seen))
                        {
                            seen = new HashSet<long>();
                            ticksByMarket[key] = seen;
                        }
                        seen.Add(rec.OriginalIssuedAt.Value);
                    }
                }

                Assert.NotEmpty(ticksByMarket);
                foreach (KeyValuePair<(PlaceKey Place, CommodityKey Commodity), HashSet<long>> kv in ticksByMarket)
                {
                    if (kv.Value.Contains(facts.Tick - 1))
                    {
                        Assert.True(
                            kv.Value.Contains(facts.Tick - 2),
                            $"Cell {facts.Cell} evicted tick {facts.Tick - 2} MarketReport for {kv.Key.Place}/{kv.Key.Commodity} at tick {facts.Tick}.");
                    }
                }
            }

            return qm.Decide(facts);
        });

        MatchFixture activeFixture = CreateFixture(2, seed: 200, "qm", "opp");
        MatchFixtureResult activeResult;
        using (var activeHost = new AetheriaStrategicHost(Root, cfg, new AetheriaGateConfig(enabled: true, maxUnitsPerTick: 50L)))
        {
            activeResult = ValhallaMatchRunner.Run(
                activeHost,
                activeFixture,
                new IStrategicBrain[] { spyQm, new OpportunistBrain(OpportunistConfig.Default) },
                captureReplay: false);
        }

        MatchFixture passiveFixture = CreateFixture(2, seed: 200, "passive-a", "passive-b");
        MatchFixtureResult passiveResult;
        using (var passiveHost = new AetheriaStrategicHost(Root, cfg, new AetheriaGateConfig(enabled: true, maxUnitsPerTick: 50L)))
        {
            passiveResult = ValhallaMatchRunner.Run(
                passiveHost,
                passiveFixture,
                new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance },
                captureReplay: false);
        }

        IReadOnlyDictionary<string, double> qmMetrics = activeResult.SideResults[0].Metrics;
        IReadOnlyDictionary<string, double> passiveMetrics = passiveResult.SideResults[0].Metrics;

        Assert.True(
            qmMetrics["orders_admitted"] > 0 && qmMetrics["orders_admitted"] < 500,
            $"Expected transition-only QuartermasterBrain orders_admitted well below saturation, got {qmMetrics["orders_admitted"]}.");
        Assert.True(
            qmMetrics["industrial_output"] > passiveMetrics["industrial_output"],
            $"Expected QuartermasterBrain industrial_output ({qmMetrics["industrial_output"]}) > passive ({passiveMetrics["industrial_output"]}).");
        Assert.NotEqual(
            passiveMetrics["economic_power_score"],
            qmMetrics["economic_power_score"]);
    }

    [Fact]
    public void StrategicHost_PassiveBaselineDelta_TiesPassiveAndRewardsActiveOnBothSides()
    {
        // BUG-S0: on demo-terminus seeds 0..2, passive-vs-passive yields economic_power_delta == 0.0 and Rank 1 on both sides.
        VerseConfig passiveCfg = CreateShortConfig(sideCount: 2, maxTicks: 10);
        using (var passiveHost = new AetheriaStrategicHost(Root, passiveCfg))
        {
            for (int seed = 0; seed <= 2; seed++)
            {
                MatchFixtureResult res = ValhallaMatchRunner.Run(
                    passiveHost,
                    CreateFixture(2, seed, "passive-0", "passive-1"),
                    new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance },
                    captureReplay: false);

                Assert.Equal(0.0, res.SideResults[0].Metrics["economic_power_delta"], precision: 12);
                Assert.Equal(0.0, res.SideResults[1].Metrics["economic_power_delta"], precision: 12);
                Assert.Equal(1, res.SideResults[0].Rank);
                Assert.Equal(1, res.SideResults[1].Rank);
            }
        }

        // Mirrored active-vs-passive: an active brain improving output/welfare/wealth over passive beats passive
        // (Rank 1 vs Rank 2) on BOTH Side 0 and Side 1.
        VerseConfig activeCfg = CreateShortConfig(sideCount: 2, maxTicks: 30);
        QuartermasterConfig qmCfg = AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root);
        var openGate = new AetheriaGateConfig(enabled: true, maxUnitsPerTick: 50L);

        Func<IStrategicBrain> mkActiveBrain = () =>
        {
            var tuned = new HashSet<(PlaceKey, CommodityKey)>();
            return new ScriptedBrain("active-economy-brain", facts =>
            {
                var drafts = new List<StrategicOrderDraft>();
                uint idx = 0u;
                var ownStock = new Dictionary<(PlaceKey, CommodityKey), long>();
                var peerReports = new List<(PlaceKey Place, MarketReportRecord Report)>();

                for (int i = 0; i < facts.Knowledge.Count; i++)
                {
                    StrategicRecord rec = facts.Knowledge[i];
                    PlaceKey place = rec.Id.IssuerPlace;
                    if (rec.Payload is ShortageRecord shortage &&
                        shortage.SlotOrdinal.HasValue &&
                        facts.DelegatedPlaces.Contains(place) &&
                        tuned.Add((place, shortage.Commodity)))
                    {
                        long anchor = 100L;
                        if (qmCfg.BaseBands.TryGetValue(shortage.Commodity, out PriceBand baseBand))
                        {
                            anchor = Math.Max(1L, baseBand.MaxPrice / 2L);
                        }

                        long tightMid = (anchor * 10000L + 9749L) / 9750L;
                        drafts.Add(MakeDraft(
                            facts,
                            idx++,
                            new PriceBandOrder(place, shortage.Commodity, tightMid, tightMid, 60L),
                            "tune"));
                    }
                    else if (rec.Payload is MarketReportRecord mr)
                    {
                        if (facts.DelegatedPlaces.Contains(place))
                        {
                            ownStock[(place, mr.Commodity)] = mr.ReportedStock;
                        }
                        else
                        {
                            peerReports.Add((place, mr));
                        }
                    }
                }

                // Also execute profitable intra-cell trades (buy below anchor, sell above anchor) to grow wealth.
                if (facts.DelegatedPlaces.Count > 0)
                {
                    PlaceKey home = facts.DelegatedPlaces[0];
                    for (int i = 0; i < peerReports.Count && drafts.Count < 8; i++)
                    {
                        MarketReportRecord peer = peerReports[i].Report;
                        if (!qmCfg.BaseBands.TryGetValue(peer.Commodity, out PriceBand baseBand)) continue;
                        long anchor = Math.Max(1L, baseBand.MaxPrice / 2L);

                        if (peer.ReportedStock > 0L && peer.SellPrice > 0L && peer.SellPrice < anchor)
                        {
                            drafts.Add(MakeDraft(
                                facts,
                                idx++,
                                new TradeOrder(home, TradeSide.Buy, peer.Commodity, Math.Min(10L, peer.ReportedStock), anchor - 1L),
                                "buy"));
                        }
                        else if (peer.BuyPrice > anchor &&
                                 ownStock.TryGetValue((home, peer.Commodity), out long avail) &&
                                 avail > 0L)
                        {
                            drafts.Add(MakeDraft(
                                facts,
                                idx++,
                                new TradeOrder(home, TradeSide.Sell, peer.Commodity, Math.Min(10L, avail), anchor + 1L),
                                "sell"));
                        }
                    }
                }

                return drafts;
            });
        };

        using (var host = new AetheriaStrategicHost(Root, activeCfg, openGate))
        {
            MatchFixtureResult activeOnSide0 = ValhallaMatchRunner.Run(
                host,
                CreateFixture(2, seed: 1, "active", "passive"),
                new IStrategicBrain[] { mkActiveBrain(), PassiveBaselineBrain.Instance },
                captureReplay: false);

            Assert.True(
                activeOnSide0.SideResults[0].Metrics["economic_power_delta"] > 0.0,
                $"Expected active Side 0 delta > 0, got {activeOnSide0.SideResults[0].Metrics["economic_power_delta"]}.");
            Assert.True(
                activeOnSide0.SideResults[0].Metrics["economic_power_delta"] > activeOnSide0.SideResults[1].Metrics["economic_power_delta"],
                $"Expected active Side 0 delta ({activeOnSide0.SideResults[0].Metrics["economic_power_delta"]}) > passive Side 1 delta ({activeOnSide0.SideResults[1].Metrics["economic_power_delta"]}).");
            Assert.Equal(1, activeOnSide0.SideResults[0].Rank);
            Assert.Equal(2, activeOnSide0.SideResults[1].Rank);

            MatchFixtureResult activeOnSide1 = ValhallaMatchRunner.Run(
                host,
                CreateFixture(2, seed: 1, "passive", "active"),
                new IStrategicBrain[] { PassiveBaselineBrain.Instance, mkActiveBrain() },
                captureReplay: false);

            Assert.True(
                activeOnSide1.SideResults[1].Metrics["economic_power_delta"] > 0.0,
                $"Expected active Side 1 delta > 0, got {activeOnSide1.SideResults[1].Metrics["economic_power_delta"]}.");
            Assert.True(
                activeOnSide1.SideResults[1].Metrics["economic_power_delta"] > activeOnSide1.SideResults[0].Metrics["economic_power_delta"],
                $"Expected active Side 1 delta ({activeOnSide1.SideResults[1].Metrics["economic_power_delta"]}) > passive Side 0 delta ({activeOnSide1.SideResults[0].Metrics["economic_power_delta"]}).");
            Assert.Equal(2, activeOnSide1.SideResults[0].Rank);
            Assert.Equal(1, activeOnSide1.SideResults[1].Rank);
        }
    }

    [Fact]
    public void StrategicWorld_WelfareDenominatorFloor_BlocksDemolitionPruning_AndEmitsStallRoomCapacity()
    {
        // BUG-S1 Part A: removing stalled facilities or all facilities/habitations via BuildOrRemoveGearOrder(Remove)
        // yields zero welfare_ratio increase and evaluates to 0.0 (not 1.0) when 0 units remain.
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 40);
        using var hostBaseline = new AetheriaStrategicHost(Root, cfg);
        using var hostDemolish = new AetheriaStrategicHost(Root, cfg);

        hostBaseline.InitializeForFixture(
            CreateFixture(2, seed: 1, "passive-a", "passive-b"),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
        hostDemolish.InitializeForFixture(
            CreateFixture(2, seed: 1, "demo", "passive-b"),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });

        AetheriaNjordrWorld baseWorld = hostBaseline.World;
        AetheriaNjordrWorld demoWorld = hostDemolish.World;
        ActorKey side0Actor = demoWorld.GetSideActor(0);

        // Collect all Facility and Habitation equipment on Side 0 stations in demoWorld and build Remove orders for tick 1.
        var removeTargets = new List<(PlaceKey Place, CellKey Cell, int Ordinal, ImportKey ItemKey)>();
        foreach (PlaceKey place in demoWorld.GetAllPlaces())
        {
            if (demoWorld.GetStationOwner(place) != side0Actor) continue;
            OrbitalEntity station = demoWorld.GetStationEntity(place);
            CellKey cell = demoWorld.GetPlaceCell(place);
            int ord = 0;
            foreach (EquippedItem eq in station.Equipment)
            {
                bool isWelfareUnit = eq.Behaviors.Any(b => b is Facility || b is Habitation);
                if (isWelfareUnit)
                {
                    removeTargets.Add((place, cell, ord, AetheriaNjordrWorld.ToItemImportKey(eq.EquippableItem.Data.Key)));
                }
                ord++;
            }
        }
        Assert.NotEmpty(removeTargets);

        var demolishBrain = new ScriptedBrain("demolish", f =>
        {
            if (f.Tick != 1) return Array.Empty<StrategicOrderDraft>();
            var drafts = new List<StrategicOrderDraft>();
            uint idx = 0u;
            foreach (var group in removeTargets.Where(t => t.Cell == f.Cell).GroupBy(t => t.Place))
            {
                foreach (var target in group.OrderByDescending(t => t.Ordinal))
                {
                    drafts.Add(MakeDraft(
                        f,
                        idx++,
                        new BuildOrRemoveGearOrder(new FacilitySlot(target.Place, target.Ordinal), GearOperation.Remove, target.ItemKey),
                        "demolish"));
                }
            }
            return drafts;
        });

        LocalAuthorityGate baseGate = baseWorld.CreateInitialGate();
        LocalAuthorityGate demoGate = demoWorld.CreateInitialGate();
        var matchRules = new NjordrMatchRules(cfg.MaxTicks, 0.75);
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(CreateFixture(2, seed: 1));
        var baseDriver = new NjordrTickDriver(baseWorld, baseGate, rootSeed, TickMinutes.OneMinute, matchRules);
        var demoDriver = new NjordrTickDriver(demoWorld, demoGate, rootSeed, TickMinutes.OneMinute, matchRules);

        var baseBrains = BuildOfficeBrainMap(baseWorld, baseGate, PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance);
        var demoBrains = BuildOfficeBrainMap(demoWorld, demoGate, demolishBrain, PassiveBaselineBrain.Instance);

        baseDriver.Step(baseBrains); // tick 1
        demoDriver.Step(demoBrains); // tick 1: draft Remove orders
        baseDriver.Step(baseBrains); // tick 2
        demoDriver.Step(demoBrains); // tick 2: execute Remove orders

        double baseWelfareTick2 = baseWorld.GetSideMetrics(0)["welfare_ratio"];
        double demoWelfareTick2 = demoWorld.GetSideMetrics(0)["welfare_ratio"];
        Assert.True(
            demoWelfareTick2 <= baseWelfareTick2 + 1e-12,
            $"Demolishing welfare units must never increase welfare_ratio (demo={demoWelfareTick2}, baseline={baseWelfareTick2}).");

        // Remove every remaining Facility/Habitation from Side 0 stations to verify 0 live units -> tick welfare == 0.0 (not 1.0).
        foreach (PlaceKey place in demoWorld.GetAllPlaces())
        {
            if (demoWorld.GetStationOwner(place) != side0Actor) continue;
            OrbitalEntity station = demoWorld.GetStationEntity(place);
            var toStrip = station.Equipment.Where(eq => eq.Behaviors.Any(b => b is Facility || b is Habitation)).ToList();
            for (int i = 0; i < toStrip.Count; i++)
            {
                // Free non-commodity gear from Stock bays so RemoveStationGear never runs out of Stock bay space.
                foreach (EquippedCargoBay stockBay in StationWants.RoleBays(station, BayRole.Stock))
                {
                    foreach (ItemInstance gear in stockBay.Cargo.Keys.Where(k => !(k is ICommodityStack)).ToList())
                    {
                        stockBay.Remove(gear);
                    }
                }
                StationCommandResult rem = StationCommands.RemoveStationGear(demoWorld.Cache, station, toStrip[i], out _);
                Assert.True(rem.Succeeded, $"Expected RemoveStationGear to succeed on {place}: {rem.Refusal}");
            }
        }

        double beforeZeroUnitsSum = demoWelfareTick2 * 2.0;
        demoDriver.Step(demoBrains); // tick 3
        double afterZeroUnitsWelfare = demoWorld.GetSideMetrics(0)["welfare_ratio"];
        double tick3Contribution = afterZeroUnitsWelfare * 3.0 - beforeZeroUnitsSum;
        Assert.Equal(0.0, tick3Contribution, precision: 12);

        // BUG-S1 Part B: Stall.Room emits CapacityChangedRecord(FacilitySlot, totalCap, totalCap) and zero ShortageRecord for that output.
        PlaceKey roomPlace = default;
        int roomFacilityOrdinal = -1;
        CultRecordKey roomOutputKey = default;
        bool foundFacility = false;

        foreach (PlaceKey place in baseWorld.GetAllPlaces())
        {
            OrbitalEntity station = baseWorld.GetStationEntity(place);
            int fOrd = 0;
            foreach (EquippedItem eq in station.Equipment)
            {
                foreach (Behavior b in eq.Behaviors)
                {
                    if (b is Facility fac)
                    {
                        IReadOnlyList<RecipeData> runList = Tooling.RunList(station, eq.EquippableItem);
                        if (fac.Stall != Stall.Inputs && runList.Count > 0)
                        {
                            // Fill Products bay for EVERY recipe output in this facility's runList so no recipe can start
                            // and Production.Step enters Stall.Room cleanly on the next cycle.
                            bool anyPositiveAlloc = false;
                            var fillOps = new List<LedgerOp>();
                            CultRecordKey firstOutput = default;
                            for (int r = 0; r < runList.Count; r++)
                            {
                                RecipeData recipe = runList[r];
                                CultRecordKey outKey = recipe.Output.Key;
                                int? alloc = StationWants.Allocation(station, outKey);
                                if (!alloc.HasValue || alloc.Value <= 0) continue;
                                if (!StationWants.OutputBays(station, outKey).Any()) continue;

                                anyPositiveAlloc = true;
                                if (!firstOutput.IsSet()) firstOutput = outKey;

                                int fillNeeded = Math.Max(0, StationWants.Room(station, outKey));
                                int added = 0;
                                foreach (EquippedCargoBay bay in StationWants.OutputBays(station, outKey))
                                {
                                    while (added < fillNeeded &&
                                           bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(outKey), Quantity = 1 }))
                                    {
                                        added++;
                                    }
                                }
                                if (added > 0)
                                {
                                    fillOps.Add(new IssueStockOp(place, baseWorld.ToNjordrCommodity(outKey), added, StockFlowKind.Genesis, "test-fill-room"));
                                }
                            }

                            if (fillOps.Count > 0)
                            {
                                Assert.True(baseWorld.Ledger.TryCommit(new LedgerCommit($"room-fill-{fOrd}", fillOps)).Succeeded);
                            }

                            if (anyPositiveAlloc && runList.All(r => !StationWants.CanStart(station, r)))
                            {
                                roomPlace = place;
                                roomFacilityOrdinal = fOrd;
                                roomOutputKey = firstOutput;
                                foundFacility = true;
                                break;
                            }
                        }
                        fOrd++;
                    }
                }
                if (foundFacility) break;
            }
            if (foundFacility) break;
        }
        Assert.True(foundFacility, "Expected at least one recipe facility whose Products bay could be filled to trigger Stall.Room.");

        CommodityKey roomCommodityKey = baseWorld.ToNjordrCommodity(roomOutputKey);
        var expectedSlot = new FacilitySlot(roomPlace, roomFacilityOrdinal);

        // Step until the facility finishes its current cycle and enters Stall.Room.
        CapacityChangedRecord capRec = null;
        NjordrTickResult roomTick = null;
        for (int step = 0; step < 35 && capRec == null; step++)
        {
            roomTick = baseDriver.Step(baseBrains);
            capRec = roomTick.FactsOut
                .Select(r => r.Payload)
                .OfType<CapacityChangedRecord>()
                .FirstOrDefault(c => c.TargetSlot == expectedSlot);
        }

        Assert.NotNull(capRec);
        Assert.True(capRec.TotalCapacity > 0L);
        Assert.Equal(capRec.TotalCapacity, capRec.ReservedCapacity);

        bool hasOutputShortage = roomTick.FactsOut
            .Where(r => r.Id.IssuerPlace == roomPlace)
            .Select(r => r.Payload)
            .OfType<ShortageRecord>()
            .Any(s => s.Commodity == roomCommodityKey);
        Assert.False(hasOutputShortage, "Stall.Room facility must not emit a ShortageRecord for its blocked output.");
    }

    [Fact]
    public void StrategicWorld_PriceBandValidation_AndAnchorFlooredOpenGateImports()
    {
        // BUG-S2: PriceBandOrder(0,0,1_000_000) and TargetStock > 100_000 are rejected with InvalidOrder without mutating the ledger.
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 10);
        var openGate = new AetheriaGateConfig(enabled: true, maxUnitsPerTick: 50L);
        using var host = new AetheriaStrategicHost(Root, cfg, openGate);
        host.InitializeForFixture(
            CreateFixture(2, seed: 1, "p0", "p1"),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });

        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);

        List<(CultRecordKey RecKey, CommodityKey CommKey)> allComms = world.Cache.GetAll<SimpleCommodityData>()
            .OrderBy(c => world.Cache.RefOf(c).Key.Value, StringComparer.Ordinal)
            .Select(c =>
            {
                CultRecordKey rk = world.Cache.RefOf(c).Key;
                return (rk, world.ToNjordrCommodity(rk));
            })
            .ToList();

        // Find a Side 0 station and a configured commodity with CatalogAnchorPrice >= 2 and landing room.
        PlaceKey targetPlace = default;
        CommodityKey targetCommodity = default;
        long anchorPrice = 0L;
        MarketBandConfig origCfg = null;
        bool found = false;

        foreach (PlaceKey place in world.GetAllPlaces())
        {
            if (world.GetStationOwner(place) != side0) continue;
            OrbitalEntity station = world.GetStationEntity(place);
            foreach (var (recKey, c) in allComms)
            {
                if (!world.Ledger.TryGetMarketConfig(place, c, out MarketBandConfig mc) || mc == null) continue;
                if (mc.CatalogAnchorPrice < 2L) continue;
                if (StationWants.Landing(station, recKey).Any(l => l.Room > 0))
                {
                    targetPlace = place;
                    targetCommodity = c;
                    anchorPrice = mc.CatalogAnchorPrice;
                    origCfg = mc;
                    found = true;
                    break;
                }
            }
            if (found) break;
        }
        Assert.True(found, "Expected a Side 0 station with a configured commodity having anchor >= 2 and landing room.");

        CellKey cell = world.GetPlaceCell(targetPlace);
        var badBandBrain = new ScriptedBrain("bad-band", f =>
        {
            if (f.Tick != 1 || f.Cell != cell) return Array.Empty<StrategicOrderDraft>();
            return new[]
            {
                MakeDraft(f, 0u, new PriceBandOrder(targetPlace, targetCommodity, 0L, 0L, 1_000_000L), "bad-zero"),
                MakeDraft(f, 1u, new PriceBandOrder(targetPlace, targetCommodity, anchorPrice, anchorPrice * 2L, 100_001L), "bad-target")
            };
        });

        LocalAuthorityGate gate = world.CreateInitialGate();
        var matchRules = new NjordrMatchRules(cfg.MaxTicks, 0.75);
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(CreateFixture(2, seed: 1));
        var driver = new NjordrTickDriver(world, gate, rootSeed, TickMinutes.OneMinute, matchRules);
        var brains = BuildOfficeBrainMap(world, gate, badBandBrain, PassiveBaselineBrain.Instance);

        driver.Step(brains); // tick 1: admit bad PriceBandOrders
        driver.Step(brains); // tick 2: execute & reject bad PriceBandOrders

        Assert.Equal(2, world.LastTickRejections.Count);
        Assert.All(world.LastTickRejections, r => Assert.Equal(StationCommandRefusal.InvalidOrder, r.Refusal));
        Assert.True(world.Ledger.TryGetMarketConfig(targetPlace, targetCommodity, out MarketBandConfig afterBad));
        Assert.Equal(origCfg.Band.MinPrice, afterBad.Band.MinPrice);
        Assert.Equal(origCfg.Band.MaxPrice, afterBad.Band.MaxPrice);
        Assert.Equal(origCfg.Band.TargetStock, afterBad.Band.TargetStock);

        // Mute all other markets' TargetStock to 0 so open-gate Sol debit is isolated strictly to targetCommodity.
        var zeroOtherOps = new List<LedgerOp>();
        foreach (PlaceKey p in world.GetAllPlaces())
        {
            foreach (var (_, c) in allComms)
            {
                if (p == targetPlace && c == targetCommodity) continue;
                if (world.Ledger.TryGetMarketConfig(p, c, out MarketBandConfig oc) && oc != null)
                {
                    zeroOtherOps.Add(new SetPriceBandOp(p, c, new PriceBand(oc.Band.MinPrice, oc.Band.MaxPrice, 0L), "mute-other"));
                }
            }
        }
        Assert.True(world.Ledger.TryCommit(new LedgerCommit("mute-others", zeroOtherOps)).Succeeded);

        // Manually set a sub-anchor price band directly on the ledger and verify ApplyOptionalGateFlow refuses to import.
        long stockBeforeLow = world.Ledger.GetStock(targetPlace, targetCommodity);
        Assert.True(world.Ledger.TryCommit(new LedgerCommit("low-band-isolated", new LedgerOp[]
        {
            new SetPriceBandOp(targetPlace, targetCommodity, new PriceBand(1L, anchorPrice - 1L, stockBeforeLow + 20L), "test-low-isolated")
        })).Succeeded);
        Assert.True(world.Ledger.TryQuoteBand(targetPlace, targetCommodity, out PriceQuote lowQuote));
        Assert.True(lowQuote.BidPrice < anchorPrice);

        long solBeforeLow = world.Ledger.GetBalance(cell, side0, AetheriaNjordrWorld.SolCurrency);
        driver.Step(brains); // tick 3: gate must refuse sub-anchor import
        long solAfterLow = world.Ledger.GetBalance(cell, side0, AetheriaNjordrWorld.SolCurrency);
        Assert.Equal(solBeforeLow, solAfterLow);

        // Now set a valid anchor-floored band and verify gate imports > 0 units and debits Sol >= anchorPrice per unit.
        long stockBeforeValid = world.Ledger.GetStock(targetPlace, targetCommodity);
        Assert.True(world.Ledger.TryCommit(new LedgerCommit("valid-band-isolated", new LedgerOp[]
        {
            new SetPriceBandOp(targetPlace, targetCommodity, new PriceBand(anchorPrice, anchorPrice * 2L, stockBeforeValid + 20L), "test-valid-isolated")
        })).Succeeded);
        long solBeforeValid = world.Ledger.GetBalance(cell, side0, AetheriaNjordrWorld.SolCurrency);
        driver.Step(brains); // tick 4: gate imports
        long stockAfterValid = world.Ledger.GetStock(targetPlace, targetCommodity);
        long solAfterValid = world.Ledger.GetBalance(cell, side0, AetheriaNjordrWorld.SolCurrency);

        long imported = stockAfterValid - stockBeforeValid;
        long solDebited = solBeforeValid - solAfterValid;
        Assert.True(imported > 0L, $"Expected open gate to import > 0 units at anchor-floored band, got {imported}.");
        Assert.True(
            solDebited >= imported * anchorPrice,
            $"Expected Sol debited ({solDebited}) >= imported ({imported}) * anchorPrice ({anchorPrice}).");
    }

    [Fact]
    public void StrategicWorld_MarketReportPublishesProductsStock_AndEmitsFailedDeliveryReceipts()
    {
        // BUG-S3: MarketReportRecord.ReportedStock equals CountProductsStock (0 when commodity is only in Ingredients bay);
        // unfilled HaulOrder and unfilled TradeOrder emit failed DeliveryReceiptRecord in factsOut without polluting LastTickRejections.
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 10);
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(
            CreateFixture(2, seed: 1, "p0", "p1"),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });

        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);

        List<(CultRecordKey RecKey, CommodityKey CommKey)> allComms = world.Cache.GetAll<SimpleCommodityData>()
            .OrderBy(c => world.Cache.RefOf(c).Key.Value, StringComparer.Ordinal)
            .Select(c =>
            {
                CultRecordKey rk = world.Cache.RefOf(c).Key;
                return (rk, world.ToNjordrCommodity(rk));
            })
            .ToList();

        PlaceKey originPlace = default;
        PlaceKey peerPlace = default;
        CellKey sharedCell = default;
        CommodityKey ingCommodity = default;
        bool found = false;

        foreach (CellKey cell in world.ContestedCells)
        {
            var cellPlaces = world.GetAllPlaces().Where(p => world.GetPlaceCell(p) == cell).ToList();
            if (cellPlaces.Count < 2) continue;
            foreach (PlaceKey p in cellPlaces)
            {
                if (world.GetStationOwner(p) != side0) continue;
                OrbitalEntity st = world.GetStationEntity(p);
                EquippedCargoBay ingBay = StationWants.RoleBays(st, BayRole.Ingredients).FirstOrDefault();
                if (ingBay == null) continue;

                foreach (var (recKey, c) in allComms)
                {
                    if (!world.Ledger.TryGetMarketConfig(p, c, out _)) continue;
                    int prodCount = world.CountProductsStock(p, c);
                    int ingCount = StationWants.RoleBays(st, BayRole.Ingredients).Sum(b => b.Count(recKey));
                    if (prodCount == 0 &&
                        (ingCount > 0 || ingBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(recKey), Quantity = 1 })))
                    {
                        if (ingCount == 0)
                        {
                            Assert.True(world.Ledger.TryCommit(new LedgerCommit("s3-ing-mint", new LedgerOp[]
                            {
                                new IssueStockOp(p, c, 1L, StockFlowKind.Genesis, "test-ing-only")
                            })).Succeeded);
                        }
                        originPlace = p;
                        peerPlace = cellPlaces.First(other => other != p);
                        sharedCell = cell;
                        ingCommodity = c;
                        found = true;
                        break;
                    }
                }
                if (found) break;
            }
            if (found) break;
        }
        Assert.True(found, "Expected a Side 0 station with an Ingredients-only commodity and a same-cell peer.");
        Assert.True(world.Ledger.GetStock(originPlace, ingCommodity) > 0L);

        OrderId haulOrderId = default;
        OrderId sellOrderId = default;
        OrderId buyOrderId = default;

        var s3Brain = new ScriptedBrain("s3", f =>
        {
            if (f.Tick != 1 || f.Cell != sharedCell) return Array.Empty<StrategicOrderDraft>();
            var d0 = MakeDraft(f, 0u, new HaulOrder(originPlace, peerPlace, ingCommodity, 5L, null, Array.Empty<RecordId>()), "s3");
            var d1 = MakeDraft(f, 1u, new TradeOrder(originPlace, TradeSide.Sell, ingCommodity, 5L, 1L), "s3");
            var d2 = MakeDraft(f, 2u, new TradeOrder(originPlace, TradeSide.Buy, ingCommodity, 5L, 1L), "s3");
            haulOrderId = d0.Id;
            sellOrderId = d1.Id;
            buyOrderId = d2.Id;
            return new[] { d0, d1, d2 };
        });

        LocalAuthorityGate gate = world.CreateInitialGate();
        var matchRules = new NjordrMatchRules(cfg.MaxTicks, 0.75);
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(CreateFixture(2, seed: 1));
        var driver = new NjordrTickDriver(world, gate, rootSeed, TickMinutes.OneMinute, matchRules);
        var brains = BuildOfficeBrainMap(world, gate, s3Brain, PassiveBaselineBrain.Instance);

        driver.Step(brains); // tick 1: admit orders
        NjordrTickResult tick2 = driver.Step(brains); // tick 2: execute unfilled orders

        // Unfilled Haul/Trade must NOT pollute LastTickRejections.
        Assert.Empty(world.LastTickRejections);

        // MarketReportRecord.ReportedStock must equal CountProductsStock (0L), even though ledger stock > 0.
        long actualProdStock = world.CountProductsStock(originPlace, ingCommodity);
        MarketReportRecord report = tick2.FactsOut
            .Where(r => r.Id.IssuerPlace == originPlace)
            .Select(r => r.Payload)
            .OfType<MarketReportRecord>()
            .FirstOrDefault(mr => mr.Commodity == ingCommodity);
        Assert.NotNull(report);
        Assert.Equal(actualProdStock, report.ReportedStock);

        // Failed DeliveryReceiptRecord entries emitted for all 3 unfilled orders.
        var receipts = tick2.FactsOut.Select(r => r.Payload).OfType<DeliveryReceiptRecord>().ToList();
        DeliveryReceiptRecord rHaul = receipts.FirstOrDefault(r => r.Order == haulOrderId);
        DeliveryReceiptRecord rSell = receipts.FirstOrDefault(r => r.Order == sellOrderId);
        DeliveryReceiptRecord rBuy = receipts.FirstOrDefault(r => r.Order == buyOrderId);

        Assert.NotNull(rHaul);
        Assert.False(rHaul.Succeeded);
        Assert.Equal("no-products-stock", rHaul.ReasonCode);

        Assert.NotNull(rSell);
        Assert.False(rSell.Succeeded);
        Assert.Equal("no-products-stock", rSell.ReasonCode);

        Assert.NotNull(rBuy);
        Assert.False(rBuy.Succeeded);
        Assert.Equal("no-matching-peer", rBuy.ReasonCode);
    }

    [Fact]
    public void StrategicWorld_CrossCellHaulOrder_IsRejectedWithZeroTransfer()
    {
        // BUG-S4: a HaulOrder whose Destination lies in a different cell than Origin/order.Cell is rejected
        // with OrderExecutionRejection(InvalidOrder) and a 'cross-cell-haul' failed DeliveryReceiptRecord,
        // moving 0 stock and incrementing hauls_settled by 0.
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 10);
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(
            CreateFixture(2, seed: 1, "p0", "p1"),
            new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });

        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);

        List<(CultRecordKey RecKey, CommodityKey CommKey)> allComms = world.Cache.GetAll<SimpleCommodityData>()
            .OrderBy(c => world.Cache.RefOf(c).Key.Value, StringComparer.Ordinal)
            .Select(c =>
            {
                CultRecordKey rk = world.Cache.RefOf(c).Key;
                return (rk, world.ToNjordrCommodity(rk));
            })
            .ToList();

        PlaceKey originPlace = default;
        PlaceKey foreignDest = default;
        CellKey originCell = default;
        CommodityKey haulCommodity = default;
        bool found = false;

        foreach (PlaceKey p in world.GetAllPlaces())
        {
            if (world.GetStationOwner(p) != side0) continue;
            CellKey pCell = world.GetPlaceCell(p);
            PlaceKey otherCellPlace = world.GetAllPlaces().FirstOrDefault(other => world.GetPlaceCell(other) != pCell);
            if (otherCellPlace.IsEmpty) continue;

            OrbitalEntity st = world.GetStationEntity(p);
            EquippedCargoBay prodBay = StationWants.RoleBays(st, BayRole.Products).FirstOrDefault();
            if (prodBay == null) continue;

            foreach (var (recKey, c) in allComms)
            {
                if (!world.Ledger.TryGetMarketConfig(p, c, out _)) continue;
                int prodCount = world.CountProductsStock(p, c);
                if (prodCount > 0 || prodBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(recKey), Quantity = 5 }))
                {
                    if (prodCount == 0)
                    {
                        Assert.True(world.Ledger.TryCommit(new LedgerCommit("s4-prod-mint", new LedgerOp[]
                        {
                            new IssueStockOp(p, c, 5L, StockFlowKind.Genesis, "test-cross-cell-origin")
                        })).Succeeded);
                    }
                    originPlace = p;
                    foreignDest = otherCellPlace;
                    originCell = pCell;
                    haulCommodity = c;
                    found = true;
                    break;
                }
            }
            if (found) break;
        }
        Assert.True(found, "Expected a Side 0 station with Products stock and a destination in another cell.");
        Assert.NotEqual(originCell, world.GetPlaceCell(foreignDest));

        OrderId crossHaulId = default;
        var crossBrain = new ScriptedBrain("s4-cross", f =>
        {
            if (f.Tick != 1 || f.Cell != originCell) return Array.Empty<StrategicOrderDraft>();
            var draft = MakeDraft(f, 0u, new HaulOrder(originPlace, foreignDest, haulCommodity, 2L, null, Array.Empty<RecordId>()), "s4-cross");
            crossHaulId = draft.Id;
            return new[] { draft };
        });

        LocalAuthorityGate gate = world.CreateInitialGate();
        var matchRules = new NjordrMatchRules(cfg.MaxTicks, 0.75);
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(CreateFixture(2, seed: 1));
        var driver = new NjordrTickDriver(world, gate, rootSeed, TickMinutes.OneMinute, matchRules);
        var brains = BuildOfficeBrainMap(world, gate, crossBrain, PassiveBaselineBrain.Instance);

        driver.Step(brains); // tick 1: admit cross-cell haul
        long destStockBefore = world.Ledger.GetStock(foreignDest, haulCommodity);
        double haulsBefore = world.GetSideMetrics(0)["hauls_settled"];

        NjordrTickResult tick2 = driver.Step(brains); // tick 2: reject cross-cell haul

        Assert.Contains(
            world.LastTickRejections,
            r => r.OrderId == crossHaulId && r.Refusal == StationCommandRefusal.InvalidOrder);

        DeliveryReceiptRecord receipt = tick2.FactsOut
            .Select(r => r.Payload)
            .OfType<DeliveryReceiptRecord>()
            .FirstOrDefault(r => r.Order == crossHaulId);
        Assert.NotNull(receipt);
        Assert.False(receipt.Succeeded);
        Assert.Equal("cross-cell-haul", receipt.ReasonCode);

        Assert.Equal(haulsBefore, world.GetSideMetrics(0)["hauls_settled"]);
        Assert.Equal(destStockBefore, world.Ledger.GetStock(foreignDest, haulCommodity));
    }

    [Fact]
    public void StrategicWorld_HaulToUnownedRivalStation_RejectedWithUnownedDestination()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 8);
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[]
        {
            PassiveBaselineBrain.Instance,
            PassiveBaselineBrain.Instance
        });
        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);

        PlaceKey originPlace = default;
        PlaceKey unownedDest = default;
        CellKey cell = default;
        CommodityKey comm = default;
        bool found = false;

        foreach (CellKey c in world.ContestedCells)
        {
            IReadOnlyList<PlaceKey> places = world.GetPlacesInCell(c);
            PlaceKey own = places.FirstOrDefault(p => world.GetStationOwner(p) == side0);
            PlaceKey other = places.FirstOrDefault(p => world.GetStationOwner(p) != side0);
            if (own.IsEmpty || other.IsEmpty) continue;

            OrbitalEntity ownEnt = world.GetStationEntity(own);
            EquippedCargoBay prodBay = StationWants.RoleBays(ownEnt, BayRole.Products).FirstOrDefault();
            if (prodBay == null) continue;

            foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
            {
                CultRecordKey rk = world.Cache.RefOf(item).Key;
                CommodityKey ck = world.ToNjordrCommodity(rk);
                if (world.CountProductsStock(own, ck) == 0 &&
                    prodBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(rk), Quantity = 2 }))
                {
                    Assert.True(world.Ledger.TryCommit(new LedgerCommit("bug02-seed", new LedgerOp[]
                    {
                        new IssueStockOp(own, ck, 2L, StockFlowKind.Genesis, "bug02-seed")
                    })).Succeeded);
                }
                if (world.CountProductsStock(own, ck) > 0 && world.Ledger.GetStock(own, ck) > 0)
                {
                    originPlace = own;
                    unownedDest = other;
                    cell = c;
                    comm = ck;
                    found = true;
                    break;
                }
            }
            if (found) break;
        }
        Assert.True(found, "Expected a shared cell with a Side 0 station holding Products stock and an unowned peer.");

        OrderId haulId = default;
        var haulBrain = new ScriptedBrain("bug02-unowned-haul", f =>
        {
            if (f.Tick != 1 || f.Cell != cell) return Array.Empty<StrategicOrderDraft>();
            var draft = MakeDraft(f, 0u, new HaulOrder(originPlace, unownedDest, comm, 1L, null, Array.Empty<RecordId>()), "bug02");
            haulId = draft.Id;
            return new[] { draft };
        });

        LocalAuthorityGate gate = world.CreateInitialGate();
        var driver = new NjordrTickDriver(world, gate, AetheriaStrategicHost.DeriveRootSeed(CreateFixture(2, seed: 1)), TickMinutes.OneMinute, new NjordrMatchRules(cfg.MaxTicks, 0.75));
        var brains = BuildOfficeBrainMap(world, gate, haulBrain, PassiveBaselineBrain.Instance);

        driver.Step(brains); // tick 1: admit
        long destBefore = world.Ledger.GetStock(unownedDest, comm);
        long origBefore = world.Ledger.GetStock(originPlace, comm);
        double haulsBefore = world.GetSideMetrics(0)["hauls_settled"];

        NjordrTickResult tick2 = driver.Step(brains); // tick 2: reject

        Assert.Contains(world.LastTickRejections, r => r.OrderId == haulId && r.Refusal == StationCommandRefusal.InvalidOrder);
        DeliveryReceiptRecord receipt = tick2.FactsOut
            .Select(r => r.Payload)
            .OfType<DeliveryReceiptRecord>()
            .FirstOrDefault(r => r.Order == haulId);
        Assert.NotNull(receipt);
        Assert.False(receipt.Succeeded);
        Assert.Equal("unowned-destination", receipt.ReasonCode);
        Assert.Equal(origBefore, world.Ledger.GetStock(originPlace, comm));
        Assert.Equal(destBefore, world.Ledger.GetStock(unownedDest, comm));
        Assert.Equal(haulsBefore, world.GetSideMetrics(0)["hauls_settled"]);
    }

    [Fact]
    public void StrategicWorld_StalledTransferToRival_DoesNotDepressReceiverWelfare()
    {
        double RunScenario(bool giftStalledStation)
        {
            VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 8);
            using var host = new AetheriaStrategicHost(Root, cfg);
            host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[]
            {
                PassiveBaselineBrain.Instance,
                PassiveBaselineBrain.Instance
            });
            AetheriaNjordrWorld world = host.World;
            ActorKey side0 = world.GetSideActor(0);
            ActorKey side1 = world.GetSideActor(1);

            // Drain cargo bays on a Side 0 station with a Facility/Habitation so the real sim stalls it.
            PlaceKey stalledPlace = world.GetAllPlaces().First(p =>
                world.GetStationOwner(p) == side0 &&
                world.GetStationEntity(p).Equipment.Any(u => u.Behaviors.Any(b => b is Facility || b is Habitation)));
            CellKey cell = world.GetPlaceCell(stalledPlace);
            OrbitalEntity station = world.GetStationEntity(stalledPlace);
            foreach (EquippedCargoBay bay in station.CargoBays)
            {
                foreach (ItemInstance item in bay.Cargo.Keys.ToList())
                {
                    if (item is ICommodityStack)
                    {
                        bay.Remove(item);
                    }
                }
            }
            foreach (SimpleCommodityData sc in world.Cache.GetAll<SimpleCommodityData>())
            {
                CommodityKey ck = world.ToNjordrCommodity(world.Cache.RefOf(sc).Key);
                long bal = world.Ledger.GetStock(stalledPlace, ck);
                if (bal > 0L)
                {
                    Assert.True(world.Ledger.TryCommit(new LedgerCommit("bug03-drain", new LedgerOp[]
                    {
                        new ConsumeStockOp(stalledPlace, ck, bal, StockSinkKind.Destruction, "bug03-drain")
                    })).Succeeded);
                }
            }

            IStrategicBrain side0Brain = giftStalledStation
                ? new ScriptedBrain("bug03-stalled-xfer", f =>
                {
                    if (f.Tick != 2 || f.Cell != cell) return Array.Empty<StrategicOrderDraft>();
                    return new[] { MakeDraft(f, 0u, new TransferOwnershipOrder(stalledPlace, side1, null), "bug03") };
                })
                : (IStrategicBrain)PassiveBaselineBrain.Instance;

            LocalAuthorityGate gate = world.CreateInitialGate();
            var driver = new NjordrTickDriver(world, gate, AetheriaStrategicHost.DeriveRootSeed(CreateFixture(2, seed: 1)), TickMinutes.OneMinute, new NjordrMatchRules(cfg.MaxTicks, 0.75));
            var brains = BuildOfficeBrainMap(world, gate, side0Brain, PassiveBaselineBrain.Instance);

            driver.Step(brains); // tick 1: sim stalls the drained station
            driver.Step(brains); // tick 2: admit TransferOwnershipOrder (if gift)
            bool isStalledBeforeTransfer = station.Equipment
                .SelectMany(u => u.Behaviors)
                .Any(b => (b is Facility fac && (fac.Stall == Stall.Inputs || fac.Stall == Stall.Room))
                       || (b is Habitation hab && hab.BasicShortfall.Count > 0));
            Assert.True(isStalledBeforeTransfer, "Expected drained station to be genuinely stalled before transfer.");
            driver.Step(brains); // tick 3: transfer succeeds, stalled gift marked immune
            driver.Step(brains); // tick 4: AccumulateWelfareRatios skips immune stalled station

            Assert.Equal(giftStalledStation ? side1 : side0, world.GetStationOwner(stalledPlace));
            return world.GetSideMetrics(1)["welfare_ratio"];
        }

        double controlWelfare = RunScenario(giftStalledStation: false);
        double giftWelfare = RunScenario(giftStalledStation: true);
        Assert.True(
            giftWelfare >= controlWelfare,
            $"Receiver welfare_ratio dropped from control {controlWelfare} to {giftWelfare} after receiving an unbacked stalled station gift.");
    }

    [Fact]
    public void StrategicWorld_HaulSuccess_EmitsDeliveryReceipt()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 8);
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[]
        {
            PassiveBaselineBrain.Instance,
            PassiveBaselineBrain.Instance
        });
        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);

        PlaceKey originPlace = default;
        PlaceKey destPlace = default;
        CellKey cell = default;
        CommodityKey comm = default;
        bool found = false;

        foreach (CellKey c in world.ContestedCells)
        {
            List<PlaceKey> owned = world.GetPlacesInCell(c).Where(p => world.GetStationOwner(p) == side0).ToList();
            if (owned.Count < 2) continue;

            foreach (PlaceKey orig in owned)
            {
                OrbitalEntity origEnt = world.GetStationEntity(orig);
                EquippedCargoBay origProdBay = StationWants.RoleBays(origEnt, BayRole.Products).FirstOrDefault();
                if (origProdBay == null) continue;

                foreach (PlaceKey dst in owned)
                {
                    if (dst == orig) continue;
                    OrbitalEntity dstEnt = world.GetStationEntity(dst);
                    bool allowFallback = StationWants.Makes(dstEnt).Count == 0;
                    foreach (SimpleCommodityData item in world.Cache.GetAll<SimpleCommodityData>())
                    {
                        CultRecordKey rk = world.Cache.RefOf(item).Key;
                        CommodityKey ck = world.ToNjordrCommodity(rk);
                        bool fits = allowFallback
                            ? StationWants.RoleBays(dstEnt, BayRole.Products).Any()
                            : StationWants.Landing(dstEnt, rk).Any(l => l.Bays.Count > 0 && l.Room >= 1);
                        if (!fits) continue;

                        if (world.CountProductsStock(orig, ck) == 0)
                        {
                            if (!origProdBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(rk), Quantity = 1 }))
                                continue;
                            Assert.True(world.Ledger.TryCommit(new LedgerCommit("bug05-seed", new LedgerOp[]
                            {
                                new IssueStockOp(orig, ck, 1L, StockFlowKind.Genesis, "bug05-seed")
                            })).Succeeded);
                        }
                        if (world.CountProductsStock(orig, ck) > 0 && world.Ledger.GetStock(orig, ck) > 0)
                        {
                            originPlace = orig;
                            destPlace = dst;
                            cell = c;
                            comm = ck;
                            found = true;
                            break;
                        }
                    }
                    if (found) break;
                }
                if (found) break;
            }
            if (found) break;
        }
        Assert.True(found, "Expected two own-faction stations in the same cell where a 1-unit haul fits.");

        OrderId haulId = default;
        var haulBrain = new ScriptedBrain("bug05-haul-ok", f =>
        {
            if (f.Tick != 1 || f.Cell != cell) return Array.Empty<StrategicOrderDraft>();
            var draft = MakeDraft(f, 0u, new HaulOrder(originPlace, destPlace, comm, 1L, null, Array.Empty<RecordId>()), "bug05-h");
            haulId = draft.Id;
            return new[] { draft };
        });

        LocalAuthorityGate gate = world.CreateInitialGate();
        var driver = new NjordrTickDriver(world, gate, AetheriaStrategicHost.DeriveRootSeed(CreateFixture(2, seed: 1)), TickMinutes.OneMinute, new NjordrMatchRules(cfg.MaxTicks, 0.75));
        var brains = BuildOfficeBrainMap(world, gate, haulBrain, PassiveBaselineBrain.Instance);

        driver.Step(brains); // tick 1: admit
        NjordrTickResult tick2 = driver.Step(brains); // tick 2: execute haul

        DeliveryReceiptRecord receipt = tick2.FactsOut
            .Select(r => r.Payload)
            .OfType<DeliveryReceiptRecord>()
            .FirstOrDefault(r => r.Order == haulId);
        Assert.NotNull(receipt);
        Assert.True(receipt.Succeeded);
        Assert.Equal("haul-settled", receipt.ReasonCode);
        Assert.Equal(1L, receipt.DeliveredUnits);
        Assert.Equal(comm, receipt.Commodity);
    }

    [Fact]
    public void StrategicWorld_PriceBandOrder_UnconfiguredCommodity_EmitsRejection()
    {
        VerseConfig cfg = CreateShortConfig(sideCount: 2, maxTicks: 8);
        using var host = new AetheriaStrategicHost(Root, cfg);
        host.InitializeForFixture(CreateFixture(2, seed: 1), new IStrategicBrain[]
        {
            PassiveBaselineBrain.Instance,
            PassiveBaselineBrain.Instance
        });
        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);

        PlaceKey targetPlace = world.GetAllPlaces().First(p => world.GetStationOwner(p) == side0);
        CellKey cell = world.GetPlaceCell(targetPlace);
        CommodityKey unconfiguredComm = new CommodityKey(new ImportKey("aetheria.commodity", "definitely-unconfigured-item"));

        OrderId badBandId = default;
        var bandBrain = new ScriptedBrain("bug09-band", f =>
        {
            if (f.Tick != 1 || f.Cell != cell) return Array.Empty<StrategicOrderDraft>();
            var draft = MakeDraft(f, 0u, new PriceBandOrder(targetPlace, unconfiguredComm, 10L, 20L, 5L), "bug09");
            badBandId = draft.Id;
            return new[] { draft };
        });

        LocalAuthorityGate gate = world.CreateInitialGate();
        var driver = new NjordrTickDriver(world, gate, AetheriaStrategicHost.DeriveRootSeed(CreateFixture(2, seed: 1)), TickMinutes.OneMinute, new NjordrMatchRules(cfg.MaxTicks, 0.75));
        var brains = BuildOfficeBrainMap(world, gate, bandBrain, PassiveBaselineBrain.Instance);

        driver.Step(brains); // tick 1: admit
        driver.Step(brains); // tick 2: reject

        Assert.Contains(world.LastTickRejections, r => r.OrderId == badBandId && r.Refusal == StationCommandRefusal.InvalidOrder);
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
