using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using GameCult.Njordr;
using GameCult.Valhalla;
using MessagePack;
using Xunit;
using Random = CultMath.Random;

public sealed class ConsumerDemandTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-consumer-demand-");
    private readonly List<CultCache> _caches = new List<CultCache>();
    private int _dirs;

    public void Dispose()
    {
        foreach (var cache in _caches) cache.Dispose();
        _temp.Dispose();
    }

    private string NextDir(string tag) => Path.Combine(_temp.Path, $"{tag}-{_dirs++}");

    private static Shape Solid(int width, int height)
    {
        var shape = new Shape(width, height);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private static CultRecordRef<ItemData> AddCommodity(CultCache cache, string name, int price = 10)
    {
        var item = new SimpleCommodityData
        {
            Name = name,
            Shape = new Shape(),
            Price = price,
            MaxStack = 100
        };
        return new CultRecordRef<ItemData>(cache.Upsert(item).Key);
    }

    private static (GearData Module, CultRecordRef<ItemData> Ref) AddHabitationModule(
        CultCache cache,
        Faction maker,
        string name,
        Shape shape,
        int capacity,
        params (CultRecordRef<ItemData> Commodity, float PerOccupantHour, bool Basic)[] rows)
    {
        var hab = new HabitationData { Capacity = capacity };
        foreach (var (commodity, rate, basic) in rows)
        {
            hab.Table.Add(new HabitationRow
            {
                Commodity = commodity,
                PerOccupantHour = rate,
                Basic = basic
            });
        }

        var module = new GearData
        {
            Name = name,
            Shape = shape,
            Price = 100,
            Durability = 100,
            Hardpoint = HardpointType.Facility,
            MinimumTemperature = -1,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 560,
            Behaviors = { hab }
        };
        var moduleKey = cache.Upsert(module).Key;
        var product = new FactionProductData
        {
            Name = name,
            Description = name,
            Manufacturer = cache.RefOf(maker),
            Design = new CultRecordRef<CraftedItemData>(moduleKey),
            NotOffered = true
        };
        cache.Upsert(product);
        return (module, new CultRecordRef<ItemData>(moduleKey));
    }

    private static HullData AddStationHull(
        CultCache cache,
        Faction maker,
        string name,
        CultRecordRef<StationKindData> kind,
        Shape facilityShape,
        int facilityRows = 1)
    {
        var hull = new HullData
        {
            Name = name,
            HullType = HullType.Station,
            Kind = kind,
            Shape = Solid(12, 12),
            Price = 1000,
            Durability = 500,
            Mass = 10000
        };
        for (var i = 0; i < facilityRows; i++)
        {
            hull.Hardpoints.Add(new HardpointData
            {
                Type = HardpointType.Facility,
                Position = new int2(i * facilityShape.Width, 0),
                Shape = facilityShape,
                Transform = $"Fa.{i + 1}"
            });
        }

        var hullKey = cache.Upsert(hull).Key;
        cache.Upsert(new FactionProductData
        {
            Name = name,
            Description = name,
            Manufacturer = cache.RefOf(maker),
            Design = new CultRecordRef<CraftedItemData>(hullKey),
            NotOffered = false
        });
        return hull;
    }

    private static void StockStation(OrbitalEntity station, CultRecordKey design, int qty)
    {
        var part = new SimpleCommodity { Data = new CultRecordRef<ItemData>(design), Quantity = qty };
        Assert.True(StationWants.Bays(station, design).Any(bay => bay.TryStore(part)));
    }

    private static OrbitalEntity GenerateStation(CultCache cache, Faction maker, CultRecordRef<StationKindData> kind, uint seed = 1)
    {
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var random = new Random(seed);
        var generator = new LoadoutGenerator(ref random, items, null, null, maker, .5f);
        var pack = generator.GenerateStationLoadout(kind);
        Assert.NotNull(pack);
        var station = (OrbitalEntity) EntitySerializer.Unpack(items, null, pack);
        generator.FitRoleBays(station);
        return station;
    }

    private sealed class LedgerHold : IProductionHold
    {
        public readonly Dictionary<CultRecordKey, int> Units = new Dictionary<CultRecordKey, int>();

        public int Held(CultRecordKey design) => Units.TryGetValue(design, out var held) ? held : 0;

        public bool TryTake(IReadOnlyList<(CultRecordKey design, int units)> units)
        {
            if (units.Any(entry => Held(entry.design) < entry.units)) return false;
            foreach (var (design, count) in units) Units[design] = Held(design) - count;
            return true;
        }

        public bool TryPut(CultRecordKey design, int units)
        {
            Units[design] = Held(design) + units;
            return true;
        }

        public int Room(CultRecordKey design) => int.MaxValue;
        public float Deposit(CultRecordKey design) => 0f;
    }

    private static byte[] CutShort(byte[] record, int slots)
    {
        var reader = new MessagePackReader(record);
        var count = reader.ReadArrayHeader();
        Assert.True(count > slots);
        var start = reader.Consumed;
        for (var i = 0; i < slots; i++) reader.Skip();
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        var write = new MessagePackWriter(writer);
        write.WriteArrayHeader(slots);
        write.Flush();
        return writer.WrittenSpan.ToArray().Concat(record.Skip((int) start).Take((int) (reader.Consumed - start))).ToArray();
    }

    [Fact]
    public void DistinctModulesProduceDistinctWantsAndDrain()
    {
        var cache = TestCatalog.OpenCopy(NextDir("distinct"), withRunStore: false);
        _caches.Add(cache);

        var zhestokost = cache.GetAll<Faction>().Single(f => f.Name == "Zhestokost");
        var finch = new Faction { Name = "Finch", ShortName = "Finch" };
        cache.Upsert(finch);
        var wayfarer = new Faction { Name = "Wayfarer", ShortName = "Way" };
        cache.Upsert(wayfarer);

        var water = AddCommodity(cache, "Test Basic Water");
        var oxygen = AddCommodity(cache, "Test Basic Oxygen");
        var ration = AddCommodity(cache, "Transient Ration");
        var finchTea = AddCommodity(cache, "Finch Leaf Tea");
        var bloomSpice = AddCommodity(cache, "Zhestokost Bloom Spice");

        var (_, transientBerthsRef) = AddHabitationModule(
            cache, wayfarer, "Transient Berths", Solid(1, 1), capacity: 10,
            (water, 2.0f, true),
            (ration, 3.0f, false));
        var (_, finchHabitatRef) = AddHabitationModule(
            cache, finch, "Finch Habitat", Solid(1, 1), capacity: 15,
            (water, 2.0f, true),
            (oxygen, 2.0f, true),
            (finchTea, 4.0f, false));
        var (_, zhestokostBloomRef) = AddHabitationModule(
            cache, zhestokost, "Zhestokost Bloom Block", Solid(1, 1), capacity: 20,
            (water, 3.0f, true),
            (bloomSpice, 6.0f, false));

        var waystationKind = new StationKindData
        {
            Name = "Waystation",
            Facilities = new List<CultRecordRef<ItemData>> { transientBerthsRef }
        };
        var waystationRef = new CultRecordRef<StationKindData>(cache.Upsert(waystationKind).Key);

        var residentialKind = new StationKindData
        {
            Name = "Residential Habitat",
            HabitationDefaults = new List<StationKindHabitation>
            {
                new StationKindHabitation { Faction = cache.RefOf(finch), Module = finchHabitatRef },
                new StationKindHabitation { Faction = cache.RefOf(zhestokost), Module = zhestokostBloomRef }
            }
        };
        var residentialRef = new CultRecordRef<StationKindData>(cache.Upsert(residentialKind).Key);

        AddStationHull(cache, wayfarer, "Waystation Hull", waystationRef, Solid(1, 1));
        AddStationHull(cache, finch, "Finch Residential Hull", residentialRef, Solid(1, 1));
        AddStationHull(cache, zhestokost, "Zhestokost Residential Hull", residentialRef, Solid(1, 1));

        var waystation = GenerateStation(cache, wayfarer, waystationRef, seed: 1);
        var finchStation = GenerateStation(cache, finch, residentialRef, seed: 2);
        var zhStation = GenerateStation(cache, zhestokost, residentialRef, seed: 3);

        var wayWants = StationWants.Of(waystation);
        var finchWants = StationWants.Of(finchStation);
        var zhWants = StationWants.Of(zhStation);

        Assert.Contains(ration.Key, wayWants);
        Assert.DoesNotContain(finchTea.Key, wayWants);
        Assert.DoesNotContain(bloomSpice.Key, wayWants);

        Assert.Contains(finchTea.Key, finchWants);
        Assert.Contains(oxygen.Key, finchWants);
        Assert.DoesNotContain(ration.Key, finchWants);
        Assert.DoesNotContain(bloomSpice.Key, finchWants);

        Assert.Contains(bloomSpice.Key, zhWants);
        Assert.DoesNotContain(ration.Key, zhWants);
        Assert.DoesNotContain(finchTea.Key, zhWants);
        Assert.DoesNotContain(oxygen.Key, zhWants);

        // Equal 300s step drains each module's consumer good at Capacity * PerOccupantHour * 300 / 3600:
        // Waystation: 10 * 3 * 300 / 3600 = 2.5 -> 2; Finch: 15 * 4 * 300 / 3600 = 5; Zhestokost: 20 * 6 * 300 / 3600 = 10.
        StockStation(waystation, water.Key, 50);
        StockStation(waystation, ration.Key, 50);
        StockStation(finchStation, water.Key, 50);
        StockStation(finchStation, oxygen.Key, 50);
        StockStation(finchStation, finchTea.Key, 50);
        StockStation(zhStation, water.Key, 50);
        StockStation(zhStation, bloomSpice.Key, 50);

        var wayHold = new EntityHold(waystation);
        var finchHold = new EntityHold(finchStation);
        var zhHold = new EntityHold(zhStation);

        RegionClock.AdvanceInstalled(waystation, 300);
        RegionClock.AdvanceInstalled(finchStation, 300);
        RegionClock.AdvanceInstalled(zhStation, 300);

        Assert.Equal(50 - 2, wayHold.Held(ration.Key));
        Assert.Equal(50 - 5, finchHold.Held(finchTea.Key));
        Assert.Equal(50 - 10, zhHold.Held(bloomSpice.Key));

        // Unequipping the installed habitation module removes all of its consumer goods from StationWants.
        var zhHabUnit = zhStation.Equipment.Single(unit => unit.Behaviors.OfType<Habitation>().Any());
        Assert.NotNull(zhStation.TryUnequip(zhHabUnit));
        var afterUnequipWants = StationWants.Of(zhStation);
        Assert.DoesNotContain(bloomSpice.Key, afterUnequipWants);
        Assert.DoesNotContain(water.Key, afterUnequipWants);
    }

    [Fact]
    public void DiscretionaryShortfallDoesNotFailSurvival()
    {
        var cache = TestCatalog.OpenCopy(NextDir("discretionary"), withRunStore: false);
        _caches.Add(cache);

        var water = AddCommodity(cache, "Basic Water");
        var oxygen = AddCommodity(cache, "Basic Oxygen");
        var algae = AddCommodity(cache, "Basic Algae");
        var coffee = AddCommodity(cache, "Discretionary Coffee");
        var wine = AddCommodity(cache, "Discretionary Wine");

        var habData = new HabitationData
        {
            Capacity = 10,
            Table =
            {
                new HabitationRow { Commodity = water, PerOccupantHour = 4.0f, Basic = true },
                new HabitationRow { Commodity = oxygen, PerOccupantHour = 4.0f, Basic = true },
                new HabitationRow { Commodity = algae, PerOccupantHour = 4.0f, Basic = true },
                new HabitationRow { Commodity = coffee, PerOccupantHour = 4.0f, Basic = false },
                new HabitationRow { Commodity = wine, PerOccupantHour = 4.0f, Basic = false }
            }
        };

        // 10 occupants at 4.0/hr over 90s -> 1 whole unit per row (900s -> 10 whole units per row).
        // Case 1: Basic stocked, discretionary completely empty -> BasicShortfall empty, DiscretionarySatisfaction == 0.0, Size intact.
        var dryDiscHold = new LedgerHold();
        dryDiscHold.TryPut(water.Key, 20);
        dryDiscHold.TryPut(oxygen.Key, 20);
        dryDiscHold.TryPut(algae.Key, 20);
        var stepDry = Upkeep.AdvanceDetailed(habData, null, 90, dryDiscHold);
        Assert.Empty(stepDry.BasicShortfall);
        Assert.Equal(new[] { coffee.Key, wine.Key }, stepDry.DiscretionaryShortfall);
        Assert.Equal(new[] { coffee.Key, wine.Key }, stepDry.Shortfall);
        Assert.Equal(0.0, stepDry.DiscretionarySatisfaction, 6);
        Assert.Equal(10, stepDry.State.Size);

        // Case 2: Partial discretionary stock (10 coffee + 10 wine demanded = 20 whole; 6 coffee + 2 wine held -> 8 / 20 = 0.4).
        var partialHold = new LedgerHold();
        partialHold.TryPut(water.Key, 50);
        partialHold.TryPut(oxygen.Key, 50);
        partialHold.TryPut(algae.Key, 50);
        partialHold.TryPut(coffee.Key, 6);
        partialHold.TryPut(wine.Key, 2);
        var stepPartial = Upkeep.AdvanceDetailed(habData, null, 900, partialHold);
        Assert.Empty(stepPartial.BasicShortfall);
        Assert.Equal(new[] { coffee.Key, wine.Key }, stepPartial.DiscretionaryShortfall);
        Assert.Equal(0.4, stepPartial.DiscretionarySatisfaction, 6);
        Assert.Equal(10, stepPartial.State.Size);

        // Case 3: All discretionary rows met -> DiscretionarySatisfaction == 1.0, Shortfall empty.
        var fullHold = new LedgerHold();
        fullHold.TryPut(water.Key, 20);
        fullHold.TryPut(oxygen.Key, 20);
        fullHold.TryPut(algae.Key, 20);
        fullHold.TryPut(coffee.Key, 20);
        fullHold.TryPut(wine.Key, 20);
        var stepFull = Upkeep.AdvanceDetailed(habData, null, 90, fullHold);
        Assert.Empty(stepFull.Shortfall);
        Assert.Empty(stepFull.BasicShortfall);
        Assert.Empty(stepFull.DiscretionaryShortfall);
        Assert.Equal(1.0, stepFull.DiscretionarySatisfaction, 6);

        // Case 4: Small dt (zero whole discretionary units demanded) or no discretionary rows -> DiscretionarySatisfaction == 1.0,
        // and a Basic shortfall does not pollute DiscretionaryShortfall or DiscretionarySatisfaction.
        var basicOnlyDry = new LedgerHold();
        var stepSmall = Upkeep.AdvanceDetailed(habData, null, 9, basicOnlyDry);
        Assert.Empty(stepSmall.Shortfall);
        Assert.Equal(1.0, stepSmall.DiscretionarySatisfaction, 6);

        var basicOnlyData = new HabitationData
        {
            Capacity = 10,
            Table = { new HabitationRow { Commodity = water, PerOccupantHour = 4.0f, Basic = true } }
        };
        var stepBasicShort = Upkeep.AdvanceDetailed(basicOnlyData, null, 90, basicOnlyDry);
        Assert.Equal(new[] { water.Key }, stepBasicShort.BasicShortfall);
        Assert.Empty(stepBasicShort.DiscretionaryShortfall);
        Assert.Equal(new[] { water.Key }, stepBasicShort.Shortfall);
        Assert.Equal(1.0, stepBasicShort.DiscretionarySatisfaction, 6);

        // Case 5: Verify Habitation.Execute exposes BasicShortfall, DiscretionaryShortfall, and DiscretionarySatisfaction on an Entity.
        var hull = new HullData { Name = "Test Hull", HullType = HullType.Station, Shape = Solid(8, 8), Price = 1, Durability = 10, Mass = 1000 };
        cache.Upsert(hull);
        var crate = new CargoBayData { Name = "Test Crate", Shape = new Shape(), InteriorShape = Solid(4, 4), Price = 10, Durability = 10 };
        cache.Upsert(crate);
        var gear = new GearData
        {
            Name = "Test Habitat", Shape = Solid(1, 1), Price = 10, Durability = 100, Hardpoint = HardpointType.Tool,
            MinimumTemperature = -1, MaximumTemperature = 1000, OptimalTemperature = 280, PlateauWidth = 560,
            Behaviors = { habData }
        };
        cache.Upsert(gear);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        EquippableItem Mint(EquippableItemData data) => new EquippableItem
        {
            Data = cache.RefOf<ItemData>(data),
            Durability = data.Durability,
            Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(data), Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
        };
        var station = new OrbitalEntity(items, null, Mint(hull), default, items.GameplaySettings.DefaultEntitySettings);
        Assert.True(station.TryEquip(Mint(crate)));
        var unit = Mint(gear);
        Assert.True(station.TryEquip(unit));
        Assert.True(station.CargoBays[0].TryStore(new SimpleCommodity { Data = water, Quantity = 10 }));
        Assert.True(station.CargoBays[0].TryStore(new SimpleCommodity { Data = oxygen, Quantity = 10 }));
        Assert.True(station.CargoBays[0].TryStore(new SimpleCommodity { Data = algae, Quantity = 10 }));
        Assert.True(station.CargoBays[0].TryStore(new SimpleCommodity { Data = coffee, Quantity = 4 }));
        var habBehavior = station.Equipment.Single(e => e.EquippableItem == unit).Behaviors.OfType<Habitation>().Single();
        habBehavior.Execute(900f);
        Assert.Empty(habBehavior.BasicShortfall);
        Assert.Equal(new[] { coffee.Key, wine.Key }, habBehavior.DiscretionaryShortfall);
        Assert.Equal(0.2, habBehavior.DiscretionarySatisfaction, 6);
        Assert.Equal(10, unit.Habitants.Size);
    }

    [Fact]
    public void UnclaimedFallbackPreservesCrewQuarters()
    {
        var cache = TestCatalog.OpenCopy(NextDir("fallback"), withRunStore: false);
        _caches.Add(cache);

        var zhestokost = cache.GetAll<Faction>().Single(f => f.Name == "Zhestokost");
        var water = AddCommodity(cache, "Fallback Water");
        var (_, bloomBlockRef) = AddHabitationModule(
            cache, zhestokost, "Bloom Housing Block", Solid(1, 1), capacity: 30,
            (water, 1.0f, true));

        // Claim "Bloom Housing Block" in a kind's HabitationDefaults so it cannot hijack unclaimed default stations even though
        // "Bloom Housing Block" sorts alphabetically before "Crew Quarters".
        var claimedKind = new StationKindData
        {
            Name = "Claimed Residential",
            HabitationDefaults = new List<StationKindHabitation>
            {
                new StationKindHabitation { Faction = cache.RefOf(zhestokost), Module = bloomBlockRef }
            }
        };
        cache.Upsert(claimedKind);

        var defaultKind = new StationKindData { Name = "Plain Outpost" };
        cache.Upsert(defaultKind);

        var installed = StationKinds.InstalledDesigns(cache, defaultKind);
        var quarters = Assert.Single(installed, StationKinds.IsCrewQuarters);
        Assert.Equal("Crew Quarters", quarters.Name);
    }

    [Fact]
    public void HabitationDefaultsValidationAndRoundTrip()
    {
        var cache = TestCatalog.OpenCopy(NextDir("validate"), withRunStore: false);
        _caches.Add(cache);

        var zhestokost = cache.GetAll<Faction>().Single(f => f.Name == "Zhestokost");
        var water = AddCommodity(cache, "Validate Water");
        var (_, validModuleRef) = AddHabitationModule(
            cache, zhestokost, "Valid Habitat", Solid(1, 1), capacity: 10,
            (water, 1.0f, true));
        var nonHabGear = new GearData { Name = "Non Habitation Tool", Shape = Solid(1, 1), Price = 10, Hardpoint = HardpointType.Facility };
        var nonHabRef = new CultRecordRef<ItemData>(cache.Upsert(nonHabGear).Key);

        void ExpectRefusal(string expectedFragment, Action<StationKindData, CultRecordRef<Faction>, CultRecordRef<ItemData>, CultRecordRef<ItemData>> shape)
        {
            var dir = NextDir("validate-refusal");
            using (var c = TestCatalog.OpenCopy(dir, withRunStore: false))
            {
                var f = c.GetAll<Faction>().Single(x => x.Name == "Zhestokost");
                var w = AddCommodity(c, "Inner Validate Water");
                var (_, modRef) = AddHabitationModule(c, f, "Inner Valid Habitat", Solid(1, 1), capacity: 10, (w, 1.0f, true));
                var nonHab = new GearData { Name = "Inner Non Habitation", Shape = Solid(1, 1), Price = 10, Hardpoint = HardpointType.Facility };
                var nonHabInnerRef = new CultRecordRef<ItemData>(c.Upsert(nonHab).Key);
                var kind = new StationKindData { Name = "Broken Kind" };
                shape(kind, c.RefOf(f), modRef, nonHabInnerRef);
                c.Upsert(kind);
                c.FlushAsync().Wait();
            }

            var ex = Assert.Throws<InvalidOperationException>(() => AetheriaStores.Open(Path.Combine(dir, "Aetheria.cc")));
            Assert.Contains("HabitationDefaults", ex.Message);
            Assert.Contains(expectedFragment, ex.Message);
        }

        // Unknown faction
        ExpectRefusal(".Faction", (k, _, modRef, _) => k.HabitationDefaults.Add(new StationKindHabitation
        {
            Faction = new CultRecordRef<Faction>(new CultRecordKey("faction:missing")),
            Module = modRef
        }));

        // Duplicate faction within one kind
        ExpectRefusal(".Faction", (k, fRef, modRef, _) =>
        {
            k.HabitationDefaults.Add(new StationKindHabitation { Faction = fRef, Module = modRef });
            k.HabitationDefaults.Add(new StationKindHabitation { Faction = fRef, Module = modRef });
        });

        // Unknown module
        ExpectRefusal(".Module", (k, fRef, _, _) => k.HabitationDefaults.Add(new StationKindHabitation
        {
            Faction = fRef,
            Module = new CultRecordRef<ItemData>(new CultRecordKey("gear:missing-module"))
        }));

        // Non-habitation module
        ExpectRefusal(".Module", (k, fRef, _, nonHabInnerRef) => k.HabitationDefaults.Add(new StationKindHabitation
        {
            Faction = fRef,
            Module = nonHabInnerRef
        }));

        var zhRef = cache.RefOf(zhestokost);

        // MessagePack round-trip preserves HabitationDefaults, and pre-Key(5) records read HabitationDefaults empty.
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(StationKindData).Assembly);
        var roundKind = new StationKindData
        {
            Name = "Hab Kind",
            Ring = 2,
            HabitationDefaults = new List<StationKindHabitation>
            {
                new StationKindHabitation { Faction = zhRef, Module = validModuleRef, Id = "elem-1" }
            }
        };
        var bytes = MessagePackSerializer.Serialize(roundKind, options);
        var restored = MessagePackSerializer.Deserialize<StationKindData>(bytes, options);
        var restoredEntry = Assert.Single(restored.HabitationDefaults);
        Assert.Equal(zhRef.Key, restoredEntry.Faction.Key);
        Assert.Equal(validModuleRef.Key, restoredEntry.Module.Key);
        Assert.Equal("elem-1", restoredEntry.Id);

        var preKey5 = MessagePackSerializer.Deserialize<StationKindData>(CutShort(bytes, 5), options);
        Assert.Equal("Hab Kind", preKey5.Name);
        Assert.Equal(2, preKey5.Ring);
        Assert.NotNull(preKey5.HabitationDefaults);
        Assert.Empty(preKey5.HabitationDefaults);
    }

    [Fact]
    public void FacilityRoomFaultsChecksFactionHabitationDefaults()
    {
        var cache = TestCatalog.OpenCopy(NextDir("room-faults"), withRunStore: false);
        _caches.Add(cache);

        var zhestokost = cache.GetAll<Faction>().Single(f => f.Name == "Zhestokost");
        var water = AddCommodity(cache, "Room Fault Water");
        var (_, largeModuleRef) = AddHabitationModule(
            cache, zhestokost, "Oversized Bloom Habitat", Solid(2, 2), capacity: 30,
            (water, 1.0f, true));

        var smallKind = new StationKindData
        {
            Name = "Small Habitat Kind",
            HabitationDefaults = new List<StationKindHabitation>
            {
                new StationKindHabitation { Faction = cache.RefOf(zhestokost), Module = largeModuleRef }
            }
        };
        var smallKindRef = new CultRecordRef<StationKindData>(cache.Upsert(smallKind).Key);

        // 1x1 Facility row fits Crew Quarters fallback (1x1) but NOT Oversized Bloom Habitat (2x2).
        AddStationHull(cache, zhestokost, "Tight Habitat Hull", smallKindRef, Solid(1, 1));

        var faults = StationKinds.FacilityRoomFaults(cache);
        Assert.Contains(faults, line =>
            line.Contains("Tight Habitat Hull") &&
            line.Contains("Small Habitat Kind") &&
            line.Contains("Oversized Bloom Habitat"));
    }

    [Fact]
    public void NjordrSeparatesBasicFromDiscretionaryShortfall()
    {
        var dir = NextDir("njordr-split");
        var cache = TestCatalog.OpenCopy(dir, withRunStore: false);
        var catalogPath = Path.Combine(dir, "Aetheria.cc");

        var water = cache.GetAll<SimpleCommodityData>().Single(c => c.Name == "Water");
        var waterRef = new CultRecordRef<ItemData>(cache.RefOf(water).Key);
        var discGood = AddCommodity(cache, "Consumer Luxury Ration", price: 15);

        // Replace Crew Quarters' table in the isolated catalog copy so every DemoTerminus station demands
        // 1 Water (Basic==true) and 1 Consumer Luxury Ration (Basic==false) per 60s tick (20 * 3.0 * 60 / 3600 = 1).
        var crewQuarters = cache.GetAll<GearData>().Single(g => g.Name == "Crew Quarters");
        var hab = crewQuarters.Behaviors.OfType<HabitationData>().Single();
        hab.Table.Clear();
        hab.Table.Add(new HabitationRow { Commodity = waterRef, PerOccupantHour = 3.0f, Basic = true });
        hab.Table.Add(new HabitationRow { Commodity = discGood, PerOccupantHour = 3.0f, Basic = false });
        cache.Upsert(crewQuarters);
        cache.FlushAsync().Wait();
        cache.Dispose();

        var root = TestCatalog.FindRepoRoot();
        var runPath = Path.Combine(dir, "run.cc");
        var fixture = new MatchFixture(
            0,
            "demo-terminus",
            1,
            string.Empty,
            new[]
            {
                new SideSpec("contender", 1),
                new SideSpec("contender", 1),
                new SideSpec("contender", 1),
                new SideSpec("contender", 1)
            },
            new[] { "p0", "p1", "p2", "p3" });

        // Part A: Stock Basic Water on side 2's stations (Lucent, which has no stalled facilities on tick 1) while leaving
        // Consumer Luxury Ration dry. Welfare must remain 1.0 (not stalled) and ShortageRecord must emit "consumer-shortfall"
        // (not "habitation-shortfall").
        using (var world = new AetheriaNjordrWorld(root, catalogPath, runPath, fixture, 1UL))
        {
            var side2 = world.GetSideActor(2);
            var side2Places = world.GetAllPlaces().Where(p => world.GetStationOwner(p) == side2).ToArray();
            Assert.NotEmpty(side2Places);

            var waterNjordr = world.ToNjordrCommodity(waterRef.Key);
            var discNjordr = world.ToNjordrCommodity(discGood.Key);
            var seedOps = new List<LedgerOp>();
            for (var i = 0; i < side2Places.Length; i++)
            {
                var place = side2Places[i];
                var station = world.GetStationEntity(place);
                var delivered = AetheriaNjordrWorld.TryDeliverToLanding(
                    station, water, waterRef.Key, 5, allowUnorderedProductsFallback: false, commit: true);
                Assert.True(delivered >= 1, $"Expected Water delivery room on station {place}.");
                if (!world.Ledger.TryGetMarketConfig(place, waterNjordr, out _))
                {
                    seedOps.Add(new ConfigureMarketBandOp(
                        place, waterNjordr, side2, AetheriaNjordrWorld.SolCurrency, 100,
                        PriceSpreadBps.Symmetric(500), new PriceBand(50, 200, 20), "test-init"));
                }
                seedOps.Add(new IssueStockOp(place, waterNjordr, delivered, StockFlowKind.EntityInflow, "test-seed"));
            }
            Assert.True(world.Ledger.TryCommit(new LedgerCommit("seed-basic-water", seedOps)).Succeeded);

            var tick1 = world.Step(1L, new FictionalMinutes(1L), new TickMinutes(1), Array.AsReadOnly(Array.Empty<StrategicOrder>()), 0UL);
            Assert.Equal(1.0, world.GetSideMetrics(2)["welfare_ratio"], 6);

            var side2Shortages = tick1.FactsOut
                .Where(r => side2Places.Contains(r.Id.IssuerPlace) && r.Payload is ShortageRecord)
                .Select(r => (Place: r.Id.IssuerPlace, Record: (ShortageRecord) r.Payload))
                .ToArray();
            Assert.Contains(side2Shortages, s => s.Record.Commodity == discNjordr && s.Record.ReasonCode == "consumer-shortfall");
            Assert.DoesNotContain(side2Shortages, s => s.Record.ReasonCode == "habitation-shortfall");
        }

        // Part B & C: Leave Basic Water dry AND have a second row on Water with Basic==false before Basic==true
        // to prove Basic==true failure drops welfare, emits "habitation-shortfall", and Basic takes precedence over discretionary
        // for the same commodity.
        var dirB = NextDir("njordr-precedence");
        var cacheB = TestCatalog.OpenCopy(dirB, withRunStore: false);
        var catalogPathB = Path.Combine(dirB, "Aetheria.cc");
        var cqB = cacheB.GetAll<GearData>().Single(g => g.Name == "Crew Quarters");
        var habB = cqB.Behaviors.OfType<HabitationData>().Single();
        habB.Table.Clear();
        habB.Table.Add(new HabitationRow { Commodity = waterRef, PerOccupantHour = 3.0f, Basic = false });
        habB.Table.Add(new HabitationRow { Commodity = waterRef, PerOccupantHour = 3.0f, Basic = true });
        cacheB.Upsert(cqB);
        cacheB.FlushAsync().Wait();
        cacheB.Dispose();

        using (var worldB = new AetheriaNjordrWorld(root, catalogPathB, Path.Combine(dirB, "run.cc"), fixture, 1UL))
        {
            var side2 = worldB.GetSideActor(2);
            var side2Places = worldB.GetAllPlaces().Where(p => worldB.GetStationOwner(p) == side2).ToArray();
            Assert.NotEmpty(side2Places);
            var waterNjordr = worldB.ToNjordrCommodity(waterRef.Key);

            var tick1 = worldB.Step(1L, new FictionalMinutes(1L), new TickMinutes(1), Array.AsReadOnly(Array.Empty<StrategicOrder>()), 0UL);
            Assert.True(worldB.GetSideMetrics(2)["welfare_ratio"] < 1.0);

            var waterShortages = tick1.FactsOut
                .Where(r => side2Places.Contains(r.Id.IssuerPlace) && r.Payload is ShortageRecord sr && sr.Commodity == waterNjordr)
                .Select(r => (ShortageRecord) r.Payload)
                .ToArray();
            Assert.NotEmpty(waterShortages);
            Assert.All(waterShortages, sr => Assert.Equal("habitation-shortfall", sr.ReasonCode));
        }
    }

    [Fact]
    public void NjordrPrecedenceHoldsWhenHabitationPrecedesStalledFacility()
    {
        var dir = NextDir("njordr-hab-before-fac");
        var cache = TestCatalog.OpenCopy(dir, withRunStore: false);
        var catalogPath = Path.Combine(dir, "Aetheria.cc");

        var procKind = cache.Get<StationKindData>(StationKindData.KeyOf("processing"));
        var procFacilityKey = procKind.Facilities.First(f => StationKinds.IsRecipeFacility(cache.Get(f))).Key;
        var ironOre = cache.GetAll<SimpleCommodityData>()
            .First(c => c.Name.Contains("Iron", StringComparison.OrdinalIgnoreCase) &&
                        Tooling.BookOf(cache, procFacilityKey).Any(r => Production.Draws(cache, r).Contains(cache.RefOf<ItemData>(c).Key)));
        var oreRef = new CultRecordRef<ItemData>(cache.RefOf<ItemData>(ironOre).Key);

        var crewQuarters = cache.GetAll<GearData>().Single(g => g.Name == "Crew Quarters");
        var hab = crewQuarters.Behaviors.OfType<HabitationData>().Single();
        hab.Table.Clear();
        hab.Table.Add(new HabitationRow { Commodity = oreRef, PerOccupantHour = 3.0f, Basic = false });
        hab.Table.Add(new HabitationRow { Commodity = oreRef, PerOccupantHour = 3.0f, Basic = true });
        cache.Upsert(crewQuarters);
        cache.FlushAsync().Wait();
        cache.Dispose();

        var root = TestCatalog.FindRepoRoot();
        var fixture = new MatchFixture(
            0,
            "demo-terminus",
            1,
            string.Empty,
            new[] { new SideSpec("contender", 1) },
            new[] { "p0" });

        using var world = new AetheriaNjordrWorld(root, catalogPath, Path.Combine(dir, "run.cc"), fixture, 1UL);
        var drawnKey = oreRef.Key;
        var procPlace = world.GetAllPlaces().First(p =>
        {
            var s = world.GetStationEntity(p);
            return s.Kind.Key.Equals(StationKindData.KeyOf("processing")) &&
                   s.Equipment.Any(e => e.Behaviors.OfType<Facility>().Any() &&
                       Tooling.RunList(s, e.EquippableItem).Any(r => Production.Draws(world.Cache, r).Contains(drawnKey)));
        });
        var procStation = world.GetStationEntity(procPlace);

        var facUnit = procStation.Equipment.First(e =>
            e.Behaviors.OfType<Facility>().Any() &&
            Tooling.RunList(procStation, e.EquippableItem).Any(r => Production.Draws(world.Cache, r).Contains(drawnKey)));
        var partIndex = facUnit.PartIndex;
        var pos = facUnit.Position;
        var live = procStation.Active;
        if (live) procStation.Deactivate();
        var facItem = procStation.TryUnequip(facUnit);
        Assert.NotNull(facItem);
        Assert.True(procStation.TryEquip(facItem, partIndex, pos));
        if (live) procStation.Activate();

        var equipment = procStation.Equipment.ToList();
        var habIndex = equipment.FindIndex(e => e.Behaviors.OfType<Habitation>().Any());
        var facIndex = equipment.FindIndex(e => ReferenceEquals(e.EquippableItem, facItem));
        Assert.True(habIndex >= 0 && facIndex > habIndex, "Expected Habitation before Facility in station.Equipment.");

        var reEquippedFac = equipment[facIndex];
        var drawnNjordr = world.ToNjordrCommodity(drawnKey);

        var tick1 = world.Step(1L, new FictionalMinutes(1L), new TickMinutes(1), Array.AsReadOnly(Array.Empty<StrategicOrder>()), 0UL);

        var habBehavior = equipment[habIndex].Behaviors.OfType<Habitation>().Single();
        var facBehavior = reEquippedFac.Behaviors.OfType<Facility>().Single();
        Assert.Equal(Stall.Inputs, facBehavior.Stall);
        Assert.Contains(drawnKey, habBehavior.BasicShortfall);
        Assert.Contains(drawnKey, habBehavior.DiscretionaryShortfall);

        var shortages = tick1.FactsOut
            .Where(r => r.Id.IssuerPlace == procPlace && r.Payload is ShortageRecord sr && sr.Commodity == drawnNjordr)
            .Select(r => (ShortageRecord) r.Payload)
            .ToArray();
        var only = Assert.Single(shortages);
        Assert.Equal("facility-inputs", only.ReasonCode);
    }

    [Fact]
    public void SubUnitBasicHabitationShortfallDoesNotOscillateAcrossTicks()
    {
        var dir = NextDir("njordr-subunit-oscillation");
        var cache = TestCatalog.OpenCopy(dir, withRunStore: false);
        var catalogPath = Path.Combine(dir, "Aetheria.cc");
        var runPath = Path.Combine(dir, "run.cc");

        var oxygen = cache.GetAll<SimpleCommodityData>().First(c => c.Name == "Oxygen");
        var oxygenRef = new CultRecordRef<ItemData>(cache.RefOf<ItemData>(oxygen).Key);

        var cq = cache.GetAll<GearData>().Single(g => g.Name == "Crew Quarters");
        var hab = cq.Behaviors.OfType<HabitationData>().Single();
        hab.Capacity = 20;
        hab.Table.Clear();
        // 20 * 1.5 * 60 / 3600 = 0.5 units/min: Upkeep.AdvanceDetailed only crosses a whole unit on even ticks.
        hab.Table.Add(new HabitationRow { Commodity = oxygenRef, PerOccupantHour = 1.5f, Basic = true });
        cache.Upsert(cq);
        cache.FlushAsync().Wait();
        cache.Dispose();

        var root = TestCatalog.FindRepoRoot();
        var fixture = new MatchFixture(
            0,
            "demo-terminus",
            1,
            string.Empty,
            new[]
            {
                new SideSpec("contender", 1),
                new SideSpec("contender", 1),
                new SideSpec("contender", 1),
                new SideSpec("contender", 1)
            },
            new[] { "p0", "p1", "p2", "p3" });

        using var world = new AetheriaNjordrWorld(root, catalogPath, runPath, fixture, 1UL);
        var side2 = world.GetSideActor(2);
        var side2Places = world.GetAllPlaces().Where(p => world.GetStationOwner(p) == side2).ToArray();
        Assert.NotEmpty(side2Places);
        var oxygenNjordr = world.ToNjordrCommodity(oxygenRef.Key);

        double? firstWelfare = null;
        for (var tick = 1L; tick <= 4L; tick++)
        {
            var result = world.Step(
                tick,
                new FictionalMinutes(tick),
                new TickMinutes(1),
                Array.AsReadOnly(Array.Empty<StrategicOrder>()),
                0UL);
            var welfare = world.GetSideMetrics(2)["welfare_ratio"];
            Assert.True(welfare < 1.0, $"Tick {tick}: dry sub-unit Crew Quarters must stay stalled in welfare_ratio (got {welfare}).");
            firstWelfare ??= welfare;
            Assert.Equal(firstWelfare.Value, welfare, 6);

            var shortagePlaces = result.FactsOut
                .Where(r => side2Places.Contains(r.Id.IssuerPlace)
                            && r.Payload is ShortageRecord sr
                            && sr.Commodity == oxygenNjordr
                            && sr.ReasonCode == "habitation-shortfall")
                .Select(r => r.Id.IssuerPlace)
                .ToHashSet();
            Assert.Equal(side2Places.Length, shortagePlaces.Count);

            foreach (var place in side2Places)
            {
                Assert.True(world.IsStationStalled(place), $"Tick {tick}: dry sub-unit Crew Quarters must keep IsStationStalled true at {place}.");
            }
        }
    }
}
