using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Njordr;
using GameCult.Valhalla;
using Xunit;
using float2 = CultMath.float2;
using int2 = CultMath.int2;

public sealed class AprSurvivalHostTests
{
    private static string Root => TestCatalog.FindRepoRoot();

    private static string CreateTempDir(string prefix)
    {
        return Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}")).FullName;
    }

    private static AetheriaNjordrWorld CreateStandaloneWorld(
        string dir,
        int seed = 1,
        int? activeZoneIndex = null,
        bool trackEntranceAsActiveZone = false,
        IReadOnlyDictionary<CultRecordKey, BuildBill> fallbackBuildBills = null,
        AetheriaGateConfig gateConfig = null)
    {
        string composed = AetherDb.ComposeBooted(Root, dir);
        string runPath = Path.Combine(dir, "run.cc");
        var sides = new[] { new SideSpec("contender", 1), new SideSpec("contender", 1) };
        var fixture = new MatchFixture(0, "demo-terminus", seed, string.Empty, sides, new[] { "s0", "s1" });
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);
        return new AetheriaNjordrWorld(
            Root,
            composed,
            runPath,
            fixture,
            rootSeed,
            AuthoredSettings.Load(Root),
            AetheriaNjordrWorld.ReadStartingHullName(Root),
            NjordrMatchRules.DefaultStrategic,
            gateConfig ?? AetheriaGateConfig.Closed,
            activeZoneIndex: activeZoneIndex,
            trackEntranceAsActiveZone: trackEntranceAsActiveZone,
            fallbackBuildBills: fallbackBuildBills);
    }

    private static Dictionary<OfficeKey, IStrategicBrain> BuildBrains(
        AetheriaNjordrWorld world,
        params (OfficeKey Office, StrategicOrderPayload Payload)[] orders)
    {
        var grouped = new Dictionary<OfficeKey, List<StrategicOrderPayload>>();
        foreach (var (office, payload) in orders)
        {
            if (!grouped.TryGetValue(office, out var list))
            {
                list = new List<StrategicOrderPayload>();
                grouped[office] = list;
            }
            list.Add(payload);
        }

        var map = new Dictionary<OfficeKey, IStrategicBrain>();
        ActorKey side0 = world.GetSideActor(0);
        foreach (CellKey cell in world.ContestedCells)
        {
            OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(side0, cell);
            map[office] = grouped.TryGetValue(office, out var list)
                ? (IStrategicBrain)new OneShotBrain(list.ToArray())
                : PassiveBaselineBrain.Instance;
        }
        return map;
    }

    private static void AdmitAndExecute(
        NjordrTickDriver driver,
        AetheriaNjordrWorld world,
        params (OfficeKey Office, StrategicOrderPayload Payload)[] orders)
    {
        driver.Step(BuildBrains(world, orders));
        driver.Step(BuildBrains(world));
    }

    private static void DeliverAndSync(
        AetheriaNjordrWorld world,
        PlaceKey place,
        CultRecordKey commodityKey,
        int quantity)
    {
        OrbitalEntity station = world.GetStationEntity(place);
        SimpleCommodityData data = world.Cache.Get<SimpleCommodityData>(commodityKey);
        Assert.NotNull(data);

        int stored = 0;
        int maxStack = Math.Max(1, data.MaxStack);
        while (stored < quantity)
        {
            int chunk = Math.Min(maxStack, quantity - stored);
            var stack = new SimpleCommodity { Data = new CultRecordRef<ItemData>(commodityKey), Quantity = chunk };
            bool put = false;
            for (int b = 0; b < station.CargoBays.Count; b++)
            {
                if (station.CargoBays[b].TryStore(stack))
                {
                    put = true;
                    break;
                }
            }
            Assert.True(put, $"Failed to store {chunk} of {commodityKey.Value} in {place}.");
            stored += chunk;
        }
    }

    private static (PlaceKey Place, int Ordinal, EquippableItem Unit, RecipeData AltRecipe) FindRetoolableFacility(
        AetheriaNjordrWorld world,
        ActorKey owner)
    {
        foreach (PlaceKey place in world.GetAllPlaces())
        {
            if (world.GetStationOwner(place) != owner) continue;
            OrbitalEntity station = world.GetStationEntity(place);
            int ordinal = 0;
            foreach (EquippedItem equipped in station.Equipment)
            {
                ItemData data = world.Cache.Get<ItemData>(equipped.EquippableItem.Data);
                if (!StationKinds.IsRecipeFacility(data)) continue;
                EquippableItem unit = equipped.EquippableItem;
                if (!Tooling.IsRawDesign(world.Cache, unit.Data.Key))
                {
                    IReadOnlyList<RecipeData> book = Production.RunList(world.Cache, unit.Data.Key);
                    RecipeData alt = book.FirstOrDefault(r => !unit.Tooling.IsSet() || !RecipeData.KeyOf(r.Output.Key).Equals(unit.Tooling.Key));
                    if (alt != null)
                    {
                        return (place, ordinal, unit, alt);
                    }
                }
                ordinal++;
            }
        }

        throw new InvalidOperationException("No retoolable processing facility found.");
    }

    private static (PlaceKey Place, int Ordinal) FindRawFacility(AetheriaNjordrWorld world, ActorKey owner)
    {
        foreach (PlaceKey place in world.GetAllPlaces())
        {
            if (world.GetStationOwner(place) != owner) continue;
            OrbitalEntity station = world.GetStationEntity(place);
            int ordinal = 0;
            foreach (EquippedItem equipped in station.Equipment)
            {
                ItemData data = world.Cache.Get<ItemData>(equipped.EquippableItem.Data);
                if (!StationKinds.IsRecipeFacility(data)) continue;
                if (Tooling.IsRawDesign(world.Cache, equipped.EquippableItem.Data.Key))
                {
                    return (place, ordinal);
                }
                ordinal++;
            }
        }

        throw new InvalidOperationException("No raw facility found.");
    }

    private static PlaceKey FindHomePlace(AetheriaNjordrWorld world)
    {
        Assert.True(world.ActiveZoneIndex.HasValue);
        CellKey cell = world.AllCells[world.ActiveZoneIndex.Value];
        ActorKey player = world.GetSideActor(0);
        CultRecordKey processingKey = StationKindData.KeyOf("processing");
        return world.GetPlacesInCell(cell).Single(p =>
            world.GetStationOwner(p) == player &&
            world.GetStationEntity(p).Kind.Key.Equals(processingKey));
    }

    private static PlaceKey FindZenithPlace(AetheriaNjordrWorld world)
    {
        Assert.True(world.ActiveZoneIndex.HasValue);
        CellKey cell = world.AllCells[world.ActiveZoneIndex.Value];
        CultRecordKey tradeHubKey = StationKindData.KeyOf("trade-hub");
        return world.GetPlacesInCell(cell).Single(p =>
            world.GetStationEntity(p).Kind.Key.Equals(tradeHubKey));
    }

    private sealed class OneShotBrain : IStrategicBrain
    {
        private readonly StrategicOrderPayload[] _payloads;
        private bool _sent;

        public string BrainKind => "apr.test-oneshot";

        public OneShotBrain(StrategicOrderPayload[] payloads) => _payloads = payloads;

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
        {
            if (_sent || _payloads.Length == 0) return Array.Empty<StrategicOrderDraft>();
            _sent = true;
            var drafts = new StrategicOrderDraft[_payloads.Length];
            for (int i = 0; i < _payloads.Length; i++)
            {
                drafts[i] = new StrategicOrderDraft(
                    new OrderId(facts.Office, $"test-t{facts.Tick}", (uint)i),
                    new CommitmentKey(facts.Actor, $"test-c-t{facts.Tick}", (uint)i),
                    _payloads[i]);
            }
            return drafts;
        }
    }

    [Fact]
    public void FacilitySettingOrder_RetoolsValidSlot_AndRejectsInvalidWithoutThrow()
    {
        string dir = CreateTempDir("apr-facility-setting");
        try
        {
            using AetheriaNjordrWorld world = CreateStandaloneWorld(dir, seed: 7);
            LocalAuthorityGate gate = world.CreateInitialGate();
            var driver = new NjordrTickDriver(world, gate, 7UL, TickMinutes.OneMinute, NjordrMatchRules.DefaultStrategic);
            ActorKey side0 = world.GetSideActor(0);

            var (place, ordinal, unit, altRecipe) = FindRetoolableFacility(world, side0);
            CultRecordKey altRecipeKey = RecipeData.KeyOf(altRecipe.Output.Key);
            OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(side0, world.GetPlaceCell(place));

            // 1. Valid retool
            var validOrder = new FacilitySettingOrder(
                new FacilitySlot(place, ordinal),
                AetheriaNjordrWorld.ToRecipeImportKey(altRecipeKey),
                QualityMode.Good,
                certifyOutput: false);
            AdmitAndExecute(driver, world, (office, validOrder));

            Assert.Empty(world.LastTickRejections);
            Assert.Equal(altRecipeKey, unit.Tooling.Key);
            Assert.False(world.UnwiredOrderCounts.ContainsKey(OrderKind.FacilitySetting));

            // 2. Wrong schema -> InvalidOrder
            var wrongSchemaOrder = new FacilitySettingOrder(
                new FacilitySlot(place, ordinal),
                new ImportKey("wrong.schema", altRecipeKey.Value),
                QualityMode.Good,
                certifyOutput: false);

            // 3. Unknown facility ordinal -> UnknownFacility
            var badOrdinalOrder = new FacilitySettingOrder(
                new FacilitySlot(place, 99),
                AetheriaNjordrWorld.ToRecipeImportKey(altRecipeKey),
                QualityMode.Good,
                certifyOutput: false);

            // 4. NotInBook -> NotInBook
            RecipeData foreignRecipe = world.Cache.GetAll<RecipeData>()
                .First(r => !Production.RunList(world.Cache, unit.Data.Key).Contains(r));
            var notInBookOrder = new FacilitySettingOrder(
                new FacilitySlot(place, ordinal),
                AetheriaNjordrWorld.ToRecipeImportKey(RecipeData.KeyOf(foreignRecipe.Output.Key)),
                QualityMode.Good,
                certifyOutput: false);

            // 5. RawFacility -> RawFacility
            var (rawPlace, rawOrdinal) = FindRawFacility(world, side0);
            OfficeKey rawOffice = AetheriaNjordrWorld.OfficeKeyFor(side0, world.GetPlaceCell(rawPlace));
            var rawOrder = new FacilitySettingOrder(
                new FacilitySlot(rawPlace, rawOrdinal),
                AetheriaNjordrWorld.ToRecipeImportKey(altRecipeKey),
                QualityMode.Good,
                certifyOutput: false);

            AdmitAndExecute(
                driver,
                world,
                (office, wrongSchemaOrder),
                (office, badOrdinalOrder),
                (office, notInBookOrder),
                (rawOffice, rawOrder));

            Assert.Contains(world.LastTickRejections, r => r.Refusal == StationCommandRefusal.InvalidOrder);
            Assert.Contains(world.LastTickRejections, r => r.Refusal == StationCommandRefusal.UnknownFacility);
            Assert.Contains(world.LastTickRejections, r => r.Refusal == StationCommandRefusal.NotInBook);
            Assert.Contains(world.LastTickRejections, r => r.Refusal == StationCommandRefusal.RawFacility);

            // 6. MidCycle -> MidCycle
            unit.Run = new FacilityRun { Progress = 0.5f, Recipe = new CultRecordRef<RecipeData>(altRecipeKey) };
            var midCycleOrder = new FacilitySettingOrder(
                new FacilitySlot(place, ordinal),
                AetheriaNjordrWorld.ToRecipeImportKey(altRecipeKey),
                QualityMode.Good,
                certifyOutput: false);
            AdmitAndExecute(driver, world, (office, midCycleOrder));

            Assert.Single(world.LastTickRejections);
            Assert.Equal(StationCommandRefusal.MidCycle, world.LastTickRejections[0].Refusal);
            Assert.False(world.UnwiredOrderCounts.ContainsKey(OrderKind.FacilitySetting));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BuildOrRemoveGearOrder_InstallsConsumingBill_RemovesToStock_PreservesParity()
    {
        string dir = CreateTempDir("apr-gear-order");
        try
        {
            string probeDir = CreateTempDir("apr-gear-probe");
            CultRecordKey targetFacKey;
            CultRecordKey materialKey;
            CultRecordKey noBillGearKey;
            CultRecordKey blockedGearKey;
            CultRecordKey hullKey;
            CultRecordKey cargoBayKey;
            try
            {
                using AetheriaNjordrWorld probe = CreateStandaloneWorld(probeDir, seed: 1, trackEntranceAsActiveZone: true);
                PlaceKey homePlace = FindHomePlace(probe);
                OrbitalEntity homeStation = probe.GetStationEntity(homePlace);

                EquippedItem facItem = homeStation.Equipment
                    .First(e => StationKinds.IsRecipeFacility(probe.Cache.Get<ItemData>(e.EquippableItem.Data)) &&
                                !Tooling.IsRawDesign(probe.Cache, e.EquippableItem.Data.Key));
                targetFacKey = facItem.EquippableItem.Data.Key;
                materialKey = probe.Cache.RefOf(probe.Cache.GetAll<SimpleCommodityData>().OrderBy(c => c.Name, StringComparer.Ordinal).First()).Key;

                noBillGearKey = probe.Cache.RefOf(probe.Cache.GetAll<EquippableItemData>()
                    .First(d => !(d is HullData) && !(d is CargoBayData) && StationCommands.ResolveBuildBill(probe.Cache, probe.Cache.RefOf(d).Key) == null)).Key;

                blockedGearKey = probe.Cache.RefOf(probe.Cache.GetAll<EquippableItemData>()
                    .First(d =>
                    {
                        if (d is HullData || d is CargoBayData) return false;
                        CultRecordKey k = probe.Cache.RefOf(d).Key;
                        if (k.Equals(noBillGearKey) || k.Equals(targetFacKey)) return false;
                        var eqProbe = new EquippableItem { Data = new CultRecordRef<ItemData>(k), Durability = d.Durability };
                        for (int p = 0; p < homeStation.Parts.Length; p++)
                        {
                            HullPartState part = homeStation.Parts[p];
                            foreach (int2 c in part.InteriorCells.Coordinates)
                            {
                                if (homeStation.CanFit(eqProbe, p, c)) return false;
                            }
                            foreach (HardpointData hp in part.HardpointList)
                            {
                                if (hp.Type != d.HardpointType) continue;
                                for (int x = -d.Shape.Width; x <= hp.Shape.Width; x++)
                                {
                                    for (int y = -d.Shape.Height; y <= hp.Shape.Height; y++)
                                    {
                                        if (homeStation.CanFit(eqProbe, p, hp.Position + new int2(x, y))) return false;
                                    }
                                }
                            }
                        }
                        return true;
                    })).Key;

                hullKey = probe.Cache.RefOf(probe.Cache.GetAll<HullData>().First()).Key;
                cargoBayKey = probe.Cache.RefOf(probe.Cache.GetAll<CargoBayData>().First()).Key;
            }
            finally
            {
                Directory.Delete(probeDir, recursive: true);
            }

            var fallbackBills = new Dictionary<CultRecordKey, BuildBill>
            {
                [targetFacKey] = new BuildBill(new[] { (materialKey, 3) }),
                [blockedGearKey] = new BuildBill(new[] { (materialKey, 1) })
            };

            using AetheriaNjordrWorld world = CreateStandaloneWorld(
                dir,
                seed: 1,
                trackEntranceAsActiveZone: true,
                fallbackBuildBills: fallbackBills);
            LocalAuthorityGate gate = world.CreateInitialGate();
            var driver = new NjordrTickDriver(world, gate, 1UL, TickMinutes.OneMinute, NjordrMatchRules.DefaultStrategic);
            PlaceKey place = FindHomePlace(world);
            OrbitalEntity station = world.GetStationEntity(place);
            ActorKey side0 = world.GetSideActor(0);
            OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(side0, world.GetPlaceCell(place));

            // Ensure station has a Stock bay for RemoveStationGear and record facility 0 key
            var facilities = station.Equipment
                .Where(e => StationKinds.IsRecipeFacility(world.Cache.Get<ItemData>(e.EquippableItem.Data)))
                .ToList();
            int facOrdinal = facilities.FindIndex(f => f.EquippableItem.Data.Key.Equals(targetFacKey));
            Assert.True(facOrdinal >= 0);

            int stockCountBefore = StationWants.RoleBays(station, BayRole.Stock).Sum(b => b.Cargo.Count);
            int equipCountBefore = station.Equipment.Count;

            // Remove facility ordinal mismatch -> UnsupportedTarget
            int wrongOrdinal = facilities.FindIndex(f => !f.EquippableItem.Data.Key.Equals(targetFacKey));
            if (wrongOrdinal >= 0)
            {
                var mismatchOrder = new BuildOrRemoveGearOrder(
                    new FacilitySlot(place, wrongOrdinal),
                    GearOperation.Remove,
                    AetheriaNjordrWorld.ToItemImportKey(targetFacKey));
                AdmitAndExecute(driver, world, (office, mismatchOrder));
                Assert.Single(world.LastTickRejections);
                Assert.Equal(StationCommandRefusal.UnsupportedTarget, world.LastTickRejections[0].Refusal);
            }

            // Remove CargoBayData -> UnsupportedTarget, Install HullData -> UnsupportedTarget, Install CargoBayData -> UnsupportedTarget, InvalidBill
            var removeCargoBay = new BuildOrRemoveGearOrder(
                new FacilitySlot(place, 0),
                GearOperation.Remove,
                AetheriaNjordrWorld.ToItemImportKey(cargoBayKey));
            var installHull = new BuildOrRemoveGearOrder(
                new FacilitySlot(place, 0),
                GearOperation.Install,
                AetheriaNjordrWorld.ToItemImportKey(hullKey));
            var installCargoBay = new BuildOrRemoveGearOrder(
                new FacilitySlot(place, 0),
                GearOperation.Install,
                AetheriaNjordrWorld.ToItemImportKey(cargoBayKey));
            var installNoBill = new BuildOrRemoveGearOrder(
                new FacilitySlot(place, 0),
                GearOperation.Install,
                AetheriaNjordrWorld.ToItemImportKey(noBillGearKey));

            AdmitAndExecute(
                driver,
                world,
                (office, removeCargoBay),
                (office, installHull),
                (office, installCargoBay),
                (office, installNoBill));
            Assert.Equal(4, world.LastTickRejections.Count);
            Assert.Equal(3, world.LastTickRejections.Count(r => r.Refusal == StationCommandRefusal.UnsupportedTarget));
            Assert.Single(world.LastTickRejections, r => r.Refusal == StationCommandRefusal.InvalidBill);

            // Remove the facility cleanly into BayRole.Stock
            var removeValid = new BuildOrRemoveGearOrder(
                new FacilitySlot(place, facOrdinal),
                GearOperation.Remove,
                AetheriaNjordrWorld.ToItemImportKey(targetFacKey));
            AdmitAndExecute(driver, world, (office, removeValid));
            Assert.Empty(world.LastTickRejections);
            Assert.Equal(equipCountBefore - 1, station.Equipment.Count);
            Assert.Equal(stockCountBefore + 1, StationWants.RoleBays(station, BayRole.Stock).Sum(b => b.Cargo.Count));
            Assert.Equal(0, world.SyncActiveZoneStock());
            Assert.True(world.Ledger.VerifyConservation());

            // Test InsufficientMaterials for targetFacKey when materialKey stock == 0
            CommodityKey njMaterial = world.ToNjordrCommodity(materialKey);
            foreach (EquippedCargoBay bay in station.CargoBays)
            {
                foreach (ItemInstance item in bay.Cargo.Keys.Where(k => k.Data.Key.Equals(materialKey)).ToList())
                {
                    bay.Remove(item);
                }
            }
            Assert.True(world.SyncActiveZoneStock() >= 0);

            var installInsufficient = new BuildOrRemoveGearOrder(
                new FacilitySlot(place, 0),
                GearOperation.Install,
                AetheriaNjordrWorld.ToItemImportKey(targetFacKey));
            AdmitAndExecute(driver, world, (office, installInsufficient));
            Assert.Single(world.LastTickRejections);
            Assert.Equal(StationCommandRefusal.InsufficientMaterials, world.LastTickRejections[0].Refusal);

            // Deliver materials so blockedGearKey is affordable, then verify HardpointBlocked
            DeliverAndSync(world, place, materialKey, 1);
            world.SyncActiveZoneStock();
            var installBlocked = new BuildOrRemoveGearOrder(
                new FacilitySlot(place, 0),
                GearOperation.Install,
                AetheriaNjordrWorld.ToItemImportKey(blockedGearKey));
            AdmitAndExecute(driver, world, (office, installBlocked));
            Assert.Single(world.LastTickRejections);
            Assert.Equal(StationCommandRefusal.HardpointBlocked, world.LastTickRejections[0].Refusal);

            // Deliver enough materials for targetFacKey bill (needs 3; ensure >= 5) and install
            DeliverAndSync(world, place, materialKey, 5);
            world.SyncActiveZoneStock();
            long ledgerBeforeInstall = world.Ledger.GetStock(place, njMaterial);
            int bayBeforeInstall = world.CountTotalBayStock(place, njMaterial);
            Assert.Equal(bayBeforeInstall, ledgerBeforeInstall);

            BuildBill resolvedBill = StationCommands.ResolveBuildBill(world.Cache, targetFacKey, fallbackBills);
            int expectedConsumed = resolvedBill.Lines.Where(l => l.Design.Equals(materialKey)).Sum(l => l.Units);

            var installValid = new BuildOrRemoveGearOrder(
                new FacilitySlot(place, 0),
                GearOperation.Install,
                AetheriaNjordrWorld.ToItemImportKey(targetFacKey));
            AdmitAndExecute(driver, world, (office, installValid));

            Assert.Empty(world.LastTickRejections);
            Assert.Equal(equipCountBefore, station.Equipment.Count);
            Assert.Equal(ledgerBeforeInstall - expectedConsumed, world.Ledger.GetStock(place, njMaterial));
            Assert.Equal(bayBeforeInstall - expectedConsumed, world.CountTotalBayStock(place, njMaterial));
            Assert.True(world.Ledger.VerifyConservation());
            Assert.False(world.UnwiredOrderCounts.ContainsKey(OrderKind.BuildOrRemoveGear));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ActiveZone_ReactiveBandPricing_UpdatesBeforePhase1AndBefore60s()
    {
        string dir = CreateTempDir("apr-reactive-pricing");
        try
        {
            CultRecordKey gearKey;
            CultRecordKey billMaterialKey;
            CultRecordKey extraMaterialKey;
            string probeDir = CreateTempDir("apr-reactive-probe");
            try
            {
                using AetheriaNjordrWorld probe = CreateStandaloneWorld(probeDir, seed: 2, trackEntranceAsActiveZone: true);
                PlaceKey p = FindHomePlace(probe);
                OrbitalEntity st = probe.GetStationEntity(p);
                gearKey = st.Equipment
                    .First(e => StationKinds.IsRecipeFacility(probe.Cache.Get<ItemData>(e.EquippableItem.Data)) &&
                                !Tooling.IsRawDesign(probe.Cache, e.EquippableItem.Data.Key))
                    .EquippableItem.Data.Key;
                var commodities = probe.Cache.GetAll<SimpleCommodityData>().OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
                billMaterialKey = probe.Cache.RefOf(commodities[0]).Key;
                extraMaterialKey = probe.Cache.RefOf(commodities[1]).Key;
            }
            finally
            {
                Directory.Delete(probeDir, recursive: true);
            }

            var fallbackBills = new Dictionary<CultRecordKey, BuildBill>
            {
                [gearKey] = new BuildBill(new[] { (billMaterialKey, 2) })
            };

            using AetheriaNjordrWorld world = CreateStandaloneWorld(
                dir,
                seed: 2,
                trackEntranceAsActiveZone: true,
                fallbackBuildBills: fallbackBills);
            LocalAuthorityGate gate = world.CreateInitialGate();
            var driver = new NjordrTickDriver(world, gate, 2UL, TickMinutes.OneMinute, NjordrMatchRules.DefaultStrategic);
            PlaceKey homePlace = FindHomePlace(world);
            OrbitalEntity homeStation = world.GetStationEntity(homePlace);
            ActorKey side0 = world.GetSideActor(0);
            OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(side0, world.GetPlaceCell(homePlace));

            var events = new List<(PlaceKey Place, CommodityKey Commodity, PriceQuote Quote)>();
            world.PriceQuoteChanged += (p, c, q) => events.Add((p, c, q));

            // Idle call commits zero ops and emits zero events
            Assert.Equal(0, world.SyncActiveZoneStock());
            Assert.Empty(events);

            // Mutate active-zone bay before 60s -> SyncActiveZoneStock updates TryQuoteBand & fires PriceQuoteChanged
            CommodityKey njExtra = world.ToNjordrCommodity(extraMaterialKey);
            long beforeStock = world.Ledger.GetStock(homePlace, njExtra);
            DeliverAndSync(world, homePlace, extraMaterialKey, 12);

            int synced = world.SyncActiveZoneStock();
            Assert.True(synced > 0);
            Assert.True(world.TryQuotePrice(homePlace, njExtra, out PriceQuote quoteAfter));
            Assert.Equal(beforeStock + 12L, quoteAfter.CommittedStock);
            Assert.Contains(events, ev => ev.Place == homePlace && ev.Commodity == njExtra && ev.Quote.Equals(quoteAfter));

            // Idle sync commits zero ops
            events.Clear();
            Assert.Equal(0, world.SyncActiveZoneStock());
            Assert.Empty(events);

            // Remove facility so an install slot is open, then perform an UNSYNCED bay mutation right before World.Step
            var facilities = homeStation.Equipment
                .Where(e => StationKinds.IsRecipeFacility(world.Cache.Get<ItemData>(e.EquippableItem.Data)))
                .ToList();
            int facOrd = facilities.FindIndex(f => f.EquippableItem.Data.Key.Equals(gearKey));
            Assert.True(StationCommands.RemoveStationGear(world.Cache, homeStation, facilities[facOrd], out _).Succeeded);
            world.SyncActiveZoneStock();

            // Clear billMaterialKey from bays and sync to 0 first
            CommodityKey njBillMat = world.ToNjordrCommodity(billMaterialKey);
            foreach (EquippedCargoBay bay in homeStation.CargoBays)
            {
                foreach (ItemInstance item in bay.Cargo.Keys.Where(k => k.Data.Key.Equals(billMaterialKey)).ToList())
                {
                    bay.Remove(item);
                }
            }
            world.SyncActiveZoneStock();
            Assert.Equal(0L, world.Ledger.GetStock(homePlace, njBillMat));

            // Admit the install order on tick 1
            var installOrder = new BuildOrRemoveGearOrder(
                new FacilitySlot(homePlace, 0),
                GearOperation.Install,
                AetheriaNjordrWorld.ToItemImportKey(gearKey));
            driver.Step(BuildBrains(world, (office, installOrder)));

            // Now add billMaterialKey + extraMaterialKey WITHOUT calling SyncActiveZoneStock manually!
            DeliverAndSync(world, homePlace, billMaterialKey, 2);
            DeliverAndSync(world, homePlace, extraMaterialKey, 3);
            long extraBeforeStep = world.Ledger.GetStock(homePlace, njExtra);

            // Next driver.Step calls World.Step which MUST run SyncActiveZoneStock BEFORE Phase 1 so Install sees billMaterialKey=2 and succeeds
            driver.Step(BuildBrains(world));

            Assert.Empty(world.LastTickRejections);
            Assert.Equal(0L, world.Ledger.GetStock(homePlace, njBillMat));
            Assert.Equal(extraBeforeStep + 3L, world.Ledger.GetStock(homePlace, njExtra));
            Assert.True(world.Ledger.VerifyConservation());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ActiveZone_60sBoundary_StepsOffScreenOnly_PreservesHaulers_AndSurvivesDeadZenith()
    {
        using var host = new AprSurvivalHost(
            Root,
            new AprSurvivalOptions
            {
                Seed = 3,
                GateConfig = new AetheriaGateConfig(enabled: true, maxUnitsPerTick: 100L),
                WaveSchedule = new AprWaveSchedule(new[]
                {
                    new AprWaveDefinition("zhestokost-pair", 1, 1000.0)
                })
            });

        // Active-zone autonomous hauler is preserved
        Ship[] initialHaulers = host.ActiveZone.Entities.OfType<Ship>().Where(s => s.Haul.Key.IsSet()).ToArray();
        Assert.NotEmpty(initialHaulers);

        PlaceKey zenithPlace = FindZenithPlace(host.World);
        OrbitalEntity zenith = host.World.GetStationEntity(zenithPlace);
        Assert.NotEqual(host.HomePlace, zenithPlace);
        Assert.True(host.World.IsStationLive(host.HomePlace));
        Assert.True(host.World.IsStationLive(zenithPlace));

        // Pick a configured commodity on HomePlace and queue a PriceBandOrder through LocalAuthorityGate
        CommodityKey homeComm = host.World.Cache.GetAll<SimpleCommodityData>()
            .Select(c => host.World.ToNjordrCommodity(host.World.Cache.RefOf(c).Key))
            .First(ck => host.World.TryQuotePrice(host.HomePlace, ck, out _));
        host.World.Ledger.TryGetMarketConfig(host.HomePlace, homeComm, out MarketBandConfig origCfg);
        var newBandOrder = new PriceBandOrder(
            host.HomePlace,
            homeComm,
            origCfg.Band.MinPrice + 1L,
            origCfg.Band.MaxPrice + 50L,
            origCfg.Band.TargetStock + 10L);
        host.QueuePlayerOrder(newBandOrder);

        // Step to 59.5s (< 60s): off-screen zones still at 0.0
        for (int i = 0; i < 119; i++)
        {
            host.Step(0.5f);
        }
        Assert.True(host.ActiveZone.ExactTime < RegionClock.Span);
        Assert.Equal(0L, host.Driver.LogicalTick);

        // Cross 60.0s boundary -> NjordrTickDriver runs tick 1, drains queued PriceBandOrder through gate, advances off-screen only
        host.Step(1.0f);
        Assert.Equal(1L, host.Driver.LogicalTick);
        Assert.InRange(host.ActiveZone.ExactTime, 60.0, 61.5);
        for (int z = 0; z < host.World.Galaxy.Zones.Length; z++)
        {
            Zone zc = host.World.Galaxy.Zones[z].Contents;
            if (zc == null || ReferenceEquals(zc, host.ActiveZone)) continue;
            Assert.Equal(60.0, zc.ExactTime);
        }
        Assert.Contains(initialHaulers[0], host.ActiveZone.Entities);

        // Snapshot Zenith's ledger stock and destroy Zenith
        var zenithFrozenStock = new Dictionary<CommodityKey, long>();
        foreach (SimpleCommodityData sc in host.World.Cache.GetAll<SimpleCommodityData>())
        {
            CommodityKey ck = host.World.ToNjordrCommodity(host.World.Cache.RefOf(sc).Key);
            zenithFrozenStock[ck] = host.World.Ledger.GetStock(zenithPlace, ck);
        }

        zenith.Hull.Durability = 0f;
        zenith.HullDamage.OnNext(1f);
        Assert.False(host.World.IsStationLive(zenithPlace));
        Assert.True(host.World.IsStationLive(host.HomePlace));

        // Step across 120s and 180s boundaries with dead Zenith and active GateConfig
        for (int i = 0; i < 130; i++)
        {
            host.Step(1.0f);
        }

        Assert.True(host.Driver.LogicalTick >= 3L);
        Assert.False(host.World.IsStationLive(zenithPlace));
        Assert.True(host.World.IsStationLive(host.HomePlace));
        Assert.True(host.World.Ledger.VerifyConservation());

        // Dead Zenith retires its ledger stock to 0 via Destruction sink so dropped loot cannot duplicate inventory
        foreach (KeyValuePair<CommodityKey, long> kvp in zenithFrozenStock)
        {
            Assert.Equal(0L, host.World.Ledger.GetStock(zenithPlace, kvp.Key));
        }

        // Queued PriceBandOrder executed at tick 2
        Assert.True(host.World.Ledger.TryGetMarketConfig(host.HomePlace, homeComm, out MarketBandConfig updatedCfg));
        Assert.Equal(origCfg.Band.TargetStock + 10L, updatedCfg.Band.TargetStock);
    }

    [Fact]
    public void AprSurvivalHost_BuildRetoolDefend_AchievesVictory()
    {
        CultRecordKey hullKey;
        CultRecordKey materialKey;
        string probeDir = CreateTempDir("apr-victory-probe");
        try
        {
            using AetheriaNjordrWorld probe = CreateStandaloneWorld(probeDir, seed: 11, trackEntranceAsActiveZone: true);
            materialKey = probe.Cache.RefOf(probe.Cache.GetAll<SimpleCommodityData>().OrderBy(c => c.Name, StringComparer.Ordinal).First()).Key;
            var probeStage = new ScenarioStage(probe.Items, probe.Galaxy.Zones[probe.ActiveZoneIndex.Value].Contents, null);
            hullKey = DemoTerminus.Starter(probeStage).Loadout.Hull.Key;
        }
        finally
        {
            Directory.Delete(probeDir, recursive: true);
        }

        var fallbackBills = new Dictionary<CultRecordKey, BuildBill>
        {
            [hullKey] = new BuildBill(new[] { (materialKey, 2) })
        };

        var schedule = new AprWaveSchedule(new[]
        {
            new AprWaveDefinition("zhestokost-pair", squadCount: 1, spawnTimeSec: 2.0),
            new AprWaveDefinition("zhestokost-pair", squadCount: 2, spawnTimeSec: 12.0)
        });

        using var host = new AprSurvivalHost(
            Root,
            new AprSurvivalOptions
            {
                Seed = 11,
                WaveSchedule = schedule,
                FallbackBuildBills = fallbackBills
            });

        // HomePlace is resolved in entrance zone as Pirates processing station (not blindly GetSideCapital(0))
        Assert.Equal(host.World.GetSideActor(0), host.World.GetStationOwner(host.HomePlace));
        Assert.Equal(StationKindData.KeyOf("processing"), host.HomeStation.Kind.Key);
        Assert.Equal(host.World.AllCells[host.World.ActiveZoneIndex.Value], host.World.GetPlaceCell(host.HomePlace));

        // 1. Retool a processing facility on HomeStation
        int homeOrdinal = 0;
        CultRecordKey homeAltRecipeKey = default;
        EquippedItem homeFacility = null;
        foreach (EquippedItem eq in host.HomeStation.Equipment)
        {
            if (eq.EquippableItem == null || !StationKinds.IsRecipeFacility(host.World.Cache.Get<ItemData>(eq.EquippableItem.Data))) continue;
            if (!Tooling.IsRawDesign(host.World.Cache, eq.EquippableItem.Data.Key))
            {
                IReadOnlyList<RecipeData> book = Production.RunList(host.World.Cache, eq.EquippableItem.Data.Key);
                RecipeData other = book.FirstOrDefault(r => !eq.EquippableItem.Tooling.IsSet() || !RecipeData.KeyOf(r.Output.Key).Equals(eq.EquippableItem.Tooling.Key));
                if (other != null)
                {
                    homeFacility = eq;
                    homeAltRecipeKey = RecipeData.KeyOf(other.Output.Key);
                    break;
                }
            }
            homeOrdinal++;
        }
        Assert.NotNull(homeFacility);
        Assert.True(homeAltRecipeKey.IsSet());
        StationCommandResult retoolRes = host.RetoolHomeFacility(homeOrdinal, homeAltRecipeKey);
        Assert.True(retoolRes.Succeeded, retoolRes.Message);

        // 1b. Exercise RemoveHomeGear and InstallHomeGear on HomeStation
        DeliverAndSync(host.World, host.HomePlace, materialKey, 20);
        host.World.SyncActiveZoneStock();
        CultRecordKey facDesignKey = homeFacility.EquippableItem.Data.Key;
        int facPartIndex = homeFacility.PartIndex;
        int2 facCoord = homeFacility.Position;
        StationCommandResult removeRes = host.RemoveHomeGear(homeFacility, out EquippableItem removedFac);
        Assert.True(removeRes.Succeeded, removeRes.Message);
        Assert.NotNull(removedFac);
        StationCommandResult installRes = host.InstallHomeGear(
            facDesignKey,
            facPartIndex,
            facCoord,
            bill: new BuildBill(new[] { (materialKey, 1) }));
        Assert.True(installRes.Succeeded, installRes.Message);
        host.World.VerifyBayLedgerParity();

        // 2. Build defense ships using BuildHomeShip with default choose: null (paying BuildBill, stockAmmunition: false)
        var scratchItems = new ItemManager(1u, host.World.Cache, new ProvenanceLedger(), host.World.Items.GameplaySettings, _ => { });
        var scratchStage = new ScenarioStage(scratchItems, host.ActiveZone, null);
        ScenarioFit starterFit = DemoTerminus.Starter(scratchStage);
        Assert.NotNull(starterFit);

        var defenders = new List<Ship>();
        for (int i = 0; i < 6; i++)
        {
            float angle = i * MathF.PI / 3f;
            float2 offset = new float2(MathF.Cos(angle) * 55f, MathF.Sin(angle) * 55f);
            Ship def = host.BuildHomeShip(
                hullKey,
                starterFit.Loadout,
                offset,
                new float2(1f, 0f),
                out StationCommandResult buildRes,
                choose: null,
                piloted: true);
            Assert.True(buildRes.Succeeded, buildRes.Message);
            Assert.NotNull(def);
            defenders.Add(def);
        }

        // 3. Issue Zone.IssueOrder micro on a defense ship and simulate through all waves to Victory
        Assert.True(host.ActiveZone.IssueOrder(defenders[0], FleetOrder.MoveTo(host.HomeStation.Position.xz + new float2(40f, 0f), 15f)));

        float dt = SimClock.GameStep;
        int maxSteps = (int)(120.0 / dt);
        for (int step = 0; step < maxSteps && host.Status == AprMatchStatus.InProgress; step++)
        {
            host.Step(dt);
        }

        Assert.Equal(AprMatchStatus.Victory, host.Status);
        Assert.Equal(AprEndReason.AllWavesCleared, host.EndReason);
        Assert.Equal(0, host.WaveSnapshot.LivingAttackers);
        Assert.Equal(schedule.Waves.Count, host.WaveSnapshot.CurrentWave);
        Assert.True(host.World.IsStationLive(host.HomePlace));
        Assert.NotEmpty(host.CommandLog);
    }

    [Fact]
    public void AprSurvivalHost_UndefendedHomeStation_GenuinelyLoses()
    {
        var schedule = new AprWaveSchedule(new[]
        {
            new AprWaveDefinition("zhestokost-pair", squadCount: 2, spawnTimeSec: 1.0),
            new AprWaveDefinition("zhestokost-pair", squadCount: 2, spawnTimeSec: 12.0)
        });

        using var host = new AprSurvivalHost(
            Root,
            new AprSurvivalOptions
            {
                Seed = 19,
                WaveSchedule = schedule,
                SpawnMinDistance = 120f,
                SpawnMaxDistance = 180f,
                HomeStationHullDurabilityOverride = 350f,
                HomeStationArmorPerCellOverride = 5f
            });

        PlaceKey zenithPlace = FindZenithPlace(host.World);
        OrbitalEntity zenith = host.World.GetStationEntity(zenithPlace);
        Faction zheFaction = host.World.Galaxy.ResolveFaction("Zhe");

        bool sawHomeDetected = false;
        bool sawZenithTargeted = false;
        float dt = SimClock.GameStep;
        int maxSteps = (int)(120.0 / dt);

        for (int step = 0; step < maxSteps && host.Status == AprMatchStatus.InProgress; step++)
        {
            host.Step(dt);

            foreach (Ship raider in host.ActiveZone.Entities.OfType<Ship>().Where(s => s.Faction == zheFaction))
            {
                if (raider.VisibleEnemies.Contains(host.HomeStation))
                {
                    sawHomeDetected = true;
                }
                if (raider.VisibleEnemies.Contains(zenith))
                {
                    sawZenithTargeted = true;
                }
            }
        }

        Assert.True(sawHomeDetected, "Expected zhestokost-pair raiders to detect HomeStation via sensors at 120..180m.");
        Assert.False(sawZenithTargeted, "Raiders should not divert to Aero/Zenith.");
        Assert.Equal(AprMatchStatus.Defeat, host.Status);
        Assert.Equal(AprEndReason.HomeStationDestroyed, host.EndReason);
        Assert.Equal(0.0, host.WaveSnapshot.HomeStationHpRatio);

        // Subsequent Step calls are safe no-ops
        double exactTimeAtDefeat = host.ActiveZone.ExactTime;
        AprWaveSnapshot snapAtDefeat = host.WaveSnapshot;
        host.Step(dt);
        host.Step(dt);
        Assert.Equal(exactTimeAtDefeat, host.ActiveZone.ExactTime);
        Assert.Equal(snapAtDefeat, host.WaveSnapshot);
    }

    [Fact]
    public void AprSurvivalHost_SameSeed_DeterministicSnapshotAndLedgerDigest()
    {
        (AprWaveSnapshot Snapshot, ulong Digest, List<(PlaceKey, CommodityKey, PriceQuote)> Events) RunScripted(int seed)
        {
            var schedule = new AprWaveSchedule(new[]
            {
                new AprWaveDefinition("zhestokost-pair", squadCount: 1, spawnTimeSec: 5.0)
            });

            using var host = new AprSurvivalHost(
                Root,
                new AprSurvivalOptions
                {
                    Seed = seed,
                    WaveSchedule = schedule
                });

            var events = new List<(PlaceKey, CommodityKey, PriceQuote)>();
            host.World.PriceQuoteChanged += (p, c, q) => events.Add((p, c, q));

            // Scripted retool + queued PriceBandOrder + step past 60s boundary
            int homeOrdinal = 0;
            CultRecordKey altRecipeKey = default;
            foreach (EquippedItem eq in host.HomeStation.Equipment)
            {
                if (!StationKinds.IsRecipeFacility(host.World.Cache.Get<ItemData>(eq.EquippableItem.Data))) continue;
                if (!Tooling.IsRawDesign(host.World.Cache, eq.EquippableItem.Data.Key))
                {
                    IReadOnlyList<RecipeData> book = Production.RunList(host.World.Cache, eq.EquippableItem.Data.Key);
                    RecipeData other = book.FirstOrDefault(r => !eq.EquippableItem.Tooling.IsSet() || !RecipeData.KeyOf(r.Output.Key).Equals(eq.EquippableItem.Tooling.Key));
                    if (other != null)
                    {
                        altRecipeKey = RecipeData.KeyOf(other.Output.Key);
                        break;
                    }
                }
                homeOrdinal++;
            }
            Assert.True(homeOrdinal >= 0 && altRecipeKey.IsSet());
            Assert.True(host.RetoolHomeFacility(homeOrdinal, altRecipeKey).Succeeded);

            CommodityKey comm = host.World.Cache.GetAll<SimpleCommodityData>()
                .Select(c => host.World.ToNjordrCommodity(host.World.Cache.RefOf(c).Key))
                .First(ck => host.World.TryQuotePrice(host.HomePlace, ck, out _));
            host.World.Ledger.TryGetMarketConfig(host.HomePlace, comm, out MarketBandConfig cfg);
            host.QueuePlayerOrder(new PriceBandOrder(
                host.HomePlace,
                comm,
                cfg.Band.MinPrice + 2L,
                cfg.Band.MaxPrice + 20L,
                cfg.Band.TargetStock + 5L));

            float dt = SimClock.GameStep;
            int steps = (int)(125.0 / dt);
            for (int i = 0; i < steps && host.Status == AprMatchStatus.InProgress; i++)
            {
                host.Step(dt);
            }

            return (host.WaveSnapshot, host.World.ComputeWorldEconomyDigest(), events);
        }

        var runA = RunScripted(seed: 42);
        var runB = RunScripted(seed: 42);

        Assert.Equal(runA.Snapshot, runB.Snapshot);
        Assert.Equal(runA.Digest, runB.Digest);
        Assert.Equal(runA.Events, runB.Events);
    }

    [Fact]
    public void ActiveZone_UnconfiguredCommodityDropToZero_SyncsAndVerifiesParity_AndDeadStationOrdersNoOp()
    {
        string dir = CreateTempDir("apr-unconfigured-drop");
        try
        {
            using AetheriaNjordrWorld world = CreateStandaloneWorld(dir, seed: 5, trackEntranceAsActiveZone: true);
            LocalAuthorityGate gate = world.CreateInitialGate();
            var driver = new NjordrTickDriver(world, gate, 5UL, TickMinutes.OneMinute, NjordrMatchRules.DefaultStrategic);

            PlaceKey homePlace = FindHomePlace(world);
            OrbitalEntity homeStation = world.GetStationEntity(homePlace);
            PlaceKey zenithPlace = FindZenithPlace(world);
            OrbitalEntity zenithStation = world.GetStationEntity(zenithPlace);
            ActorKey side0 = world.GetSideActor(0);
            OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(side0, world.GetPlaceCell(homePlace));

            Assert.Empty(StationWants.Makes(zenithStation));

            // Find a commodity with NO MarketBandConfig on Zenith and zero stock
            SimpleCommodityData unconfData = world.Cache.GetAll<SimpleCommodityData>()
                .OrderBy(c => c.Name, StringComparer.Ordinal)
                .First(c =>
                {
                    CommodityKey ck = world.ToNjordrCommodity(world.Cache.RefOf(c).Key);
                    return !world.Ledger.TryGetMarketConfig(zenithPlace, ck, out _) &&
                           world.Ledger.GetStock(zenithPlace, ck) == 0L;
                });
            CultRecordKey unconfRecKey = world.Cache.RefOf(unconfData).Key;
            CommodityKey unconfComm = world.ToNjordrCommodity(unconfRecKey);

            // Store 5 units in HomeStation's Products bay so HaulOrder can transfer it to Zenith without configuring a market there
            EquippedCargoBay homeProdBay = StationWants.RoleBays(homeStation, BayRole.Products).First();
            Assert.True(homeProdBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(unconfRecKey), Quantity = 5 }));
            Assert.True(world.SyncActiveZoneStock() > 0);

            var haulOrder = new HaulOrder(homePlace, zenithPlace, unconfComm, 5L, specificBatch: null, carriedRecords: Array.Empty<RecordId>());
            AdmitAndExecute(driver, world, (office, haulOrder));

            Assert.False(world.Ledger.TryGetMarketConfig(zenithPlace, unconfComm, out _));
            Assert.Equal(5L, world.Ledger.GetStock(zenithPlace, unconfComm));
            Assert.Equal(5, world.CountTotalBayStock(zenithPlace, unconfComm));
            world.VerifyBayLedgerParity();

            // Drop Zenith bay stock of the unconfigured commodity to 0 and sync active zone
            foreach (EquippedCargoBay bay in zenithStation.CargoBays)
            {
                foreach (ItemInstance item in bay.Cargo.Keys.Where(k => k.Data.Key.Equals(unconfRecKey)).ToList())
                {
                    bay.Remove(item);
                }
            }

            int synced = world.SyncActiveZoneStock();
            Assert.True(synced > 0);
            Assert.Equal(0L, world.Ledger.GetStock(zenithPlace, unconfComm));
            world.VerifyBayLedgerParity();
            Assert.True(world.Ledger.VerifyConservation());

            // Also verify PriceBandOrder and TransferOwnershipOrder on dead Zenith are safe no-ops
            CommodityKey zenithCfgComm = world.Cache.GetAll<SimpleCommodityData>()
                .Select(c => world.ToNjordrCommodity(world.Cache.RefOf(c).Key))
                .First(ck => world.Ledger.TryGetMarketConfig(zenithPlace, ck, out _));
            world.Ledger.TryGetMarketConfig(zenithPlace, zenithCfgComm, out MarketBandConfig zenithBandBefore);
            ActorKey zenithOwnerBefore = world.GetStationOwner(zenithPlace);
            OfficeKey zenithOwnerOffice = AetheriaNjordrWorld.OfficeKeyFor(zenithOwnerBefore, world.GetPlaceCell(zenithPlace));
            ActorKey newOwner = world.GetSideActor(0);

            zenithStation.Hull.Durability = 0f;
            zenithStation.HullDamage.OnNext(1f);
            Assert.False(world.IsStationLive(zenithPlace));

            if (gate.TryGetOffice(zenithOwnerOffice, out _))
            {
                var deadBand = new PriceBandOrder(
                    zenithPlace,
                    zenithCfgComm,
                    zenithBandBefore.Band.MinPrice + 10L,
                    zenithBandBefore.Band.MaxPrice + 100L,
                    zenithBandBefore.Band.TargetStock + 25L);
                var deadTransfer = new TransferOwnershipOrder(zenithPlace, newOwner, office);
                AdmitAndExecute(driver, world, (zenithOwnerOffice, deadBand), (zenithOwnerOffice, deadTransfer));
            }

            Assert.True(world.Ledger.TryGetMarketConfig(zenithPlace, zenithCfgComm, out MarketBandConfig zenithBandAfter));
            Assert.Equal(zenithBandBefore.Band.TargetStock, zenithBandAfter.Band.TargetStock);
            Assert.Equal(zenithOwnerBefore, world.GetStationOwner(zenithPlace));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class PerActorSpyBrain : IEinherjarBrain
    {
        private static readonly EinherjarRegistry SpyRegistry = new EinherjarRegistry();
        public static readonly BrainKey<PerActorSpyBrain> SpyKey =
            SpyRegistry.Register(() => new PerActorSpyBrain(null), EinherjarBrainArchitecture.Custom, "apr.test.spy", "Per-actor spy brain.");

        private readonly Action<PerActorSpyBrain> _onCreated;
        public uint ResetActorId { get; private set; }
        public int ResetCount { get; private set; }
        public int DecideCalls { get; private set; }
        public uint? SeenOwnActorId { get; private set; }

        public PerActorSpyBrain(Action<PerActorSpyBrain> onCreated)
        {
            _onCreated = onCreated;
            _onCreated?.Invoke(this);
        }

        public BrainKey Key => SpyKey;

        public void Reset(int matchSeed, uint actorId, uint teamId)
        {
            ResetActorId = actorId;
            ResetCount++;
        }

        public TacticalIntent Decide(in EinheriObservation obs)
        {
            DecideCalls++;
            if (SeenOwnActorId.HasValue)
            {
                Assert.Equal(SeenOwnActorId.Value, obs.Tick.ActorId);
            }
            else
            {
                SeenOwnActorId = obs.Tick.ActorId;
            }
            return TacticalIntent.Hold();
        }
    }

    [Fact]
    public void AprSurvivalHost_WaveAttackers_HaveIsolatedPerActorBrains()
    {
        var createdBrains = new List<PerActorSpyBrain>();
        var schedule = new AprWaveSchedule(new[]
        {
            new AprWaveDefinition("zhestokost-pair", squadCount: 1, spawnTimeSec: 1.0)
        });

        using var host = new AprSurvivalHost(
            Root,
            new AprSurvivalOptions
            {
                Seed = 23,
                WaveSchedule = schedule,
                AttackerBrainFactory = () => new PerActorSpyBrain(b => createdBrains.Add(b))
            });

        // Before wave spawn: zero brains created
        host.Step(0.5f);
        Assert.Empty(createdBrains);

        // Cross spawn time (1.0s): zhestokost-pair spawns 2 raiders, each gets its own brain instance
        host.Step(0.6f);
        Assert.Equal(2, createdBrains.Count);
        Assert.NotSame(createdBrains[0], createdBrains[1]);
        Assert.Equal(1, createdBrains[0].ResetCount);
        Assert.Equal(1, createdBrains[1].ResetCount);
        Assert.NotEqual(createdBrains[0].ResetActorId, createdBrains[1].ResetActorId);

        // Step 5 frames: each brain decides strictly for its own actor
        for (int i = 0; i < 5; i++)
        {
            host.Step(SimClock.GameStep);
        }

        Assert.All(createdBrains, b =>
        {
            Assert.Equal(5, b.DecideCalls);
            Assert.Equal(b.ResetActorId, b.SeenOwnActorId);
        });
    }
}
