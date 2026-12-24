/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class CovertObservationTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-covert-obs-");
    private string _root => _temp.Path;
    private string CatalogPath => Path.Combine(_root, "Aetheria.cc");
    private string RunPath => Path.Combine(_root, "run.cc");

    public void Dispose() => _temp.Dispose();

    private static Shape Solid(int w, int h)
    {
        var s = new Shape(w, h);
        foreach (var c in s.AllCoordinates) s[c] = true;
        return s;
    }

    private static PerformanceStat Const(float v) => new PerformanceStat { Min = v, Max = v };

    private sealed class World : IDisposable
    {
        public CultCache Cache;
        public ItemManager Items;
        public Zone Zone;
        public Galaxy Galaxy;
        public Faction Maker;
        public Faction Rival;
        public HullData ShipHull;
        public HullData DecoyHull;
        public HullData StationHull;
        public StationKindData StationKind;
        public GearData Reactor;
        public GearData Scanner;
        public GearData Listener;
        public GearData Weapon;
        public GearData DecoyGear;
        public GearData Workshop;
        public GearData Facility;
        public GearData Habitation;
        public CargoBayData CargoBay;
        public CargoBayData SmallBay;
        public ProductBayData ProductBay;
        public IngredientBayData IngredientBay;
        public DockingBayData DockingBay;
        public SimpleCommodityData SimpleOre;
        public CompoundCommodityData CompoundPart;
        public FactionProductData CompoundProduct;
        public FactionProductData WeaponProduct;

        public void Dispose() => Cache?.Dispose();
    }

    private World CreateWorld(bool withRunStore = false)
    {
        var w = new World();
        w.Cache = AetheriaStores.Open(CatalogPath, withRunStore ? RunPath : null, catalogWritable: true);
        w.Cache.Upsert(new VerseGrammar { Revision = 1 });

        w.Maker = new Faction { Name = "Vanguard Works", ShortName = "VW" };
        w.Rival = new Faction { Name = "Iron Syndicate", ShortName = "IS" };
        w.Cache.Upsert(w.Maker);
        w.Cache.Upsert(w.Rival);

        w.ShipHull = new HullData
        {
            Name = "Scout", HullType = HullType.Ship, Shape = Solid(6, 6), Durability = 1000, Mass = 1000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Energy, Position = new int2(1, 0), Shape = Solid(1, 1) }
            }
        };
        w.DecoyHull = new HullData
        {
            Name = "Courier", HullType = HullType.Ship, Shape = Solid(6, 6), Durability = 1000, Mass = 1000
        };
        w.StationKind = new StationKindData { Name = "Hub" };
        w.Cache.Upsert(w.StationKind);

        w.StationHull = new HullData
        {
            Name = "Outpost", HullType = HullType.Station, Shape = Solid(8, 8), Durability = 5000, Mass = 10000,
            Kind = w.Cache.RefOf(w.StationKind),
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(1, 0), Shape = Solid(1, 1) },
                new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 0), Shape = Solid(1, 1) }
            }
        };
        w.Cache.Upsert(w.ShipHull);
        w.Cache.Upsert(w.DecoyHull);
        w.Cache.Upsert(w.StationHull);

        w.Reactor = new GearData
        {
            Name = "Reactor", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = { new ReactorData { Charge = Const(1000), Efficiency = Const(1), OverloadEfficiency = Const(1), ThrottlingFactor = Const(2) } }
        };
        w.Scanner = new GearData
        {
            Name = "Scanner", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = { new ScannerData { Range = Const(300f), ScanTime = Const(2f), InterceptFactor = Const(1f) } }
        };
        w.Listener = new GearData
        {
            Name = "Listener", Hardpoint = HardpointType.Tool, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = { new ListenerData { Multiple = Const(3f) } }
        };
        w.Weapon = new GearData
        {
            Name = "SleeperLance", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Roles = { new ItemRole { Name = "focus-crystal", Count = 1 }, new ItemRole { Name = "housing", Count = 1 } },
            Behaviors =
            {
                new InstantWeaponData
                {
                    Damage = Const(10), Range = Const(100), MinRange = Const(0), Velocity = Const(0),
                    Spread = Const(0), DamageSpread = Const(0), Penetration = Const(0), Count = Const(1),
                    BurstTime = Const(0), Cooldown = Const(1), Energy = Const(0), Heat = Const(0),
                    Visibility = Const(1), MagazineSize = 5
                }
            }
        };
        w.DecoyGear = new GearData
        {
            Name = "CargoRadiator", Hardpoint = HardpointType.Energy, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors =
            {
                new RadiatorData
                {
                    Emissivity = Const(1), PumpedHeat = Const(0), TemperatureFloor = 0, WasteHeat = Const(0),
                    EnergyUsage = Const(0), ThermalMass = Const(100)
                }
            }
        };
        w.Workshop = new GearData
        {
            Name = "PrecisionWorkshop", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = { new WorkshopData { MaxQuality = 1f } }
        };
        w.Facility = new GearData
        {
            Name = "Smelter", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = { new FacilityData() }
        };

        w.SimpleOre = new SimpleCommodityData { Name = "IronOre", Shape = Solid(1, 1), Price = 10, MaxStack = 50 };
        w.CompoundPart = new CompoundCommodityData { Name = "PowerCell", Shape = Solid(1, 1), Price = 40, MaxStack = 10 };
        w.Cache.Upsert(w.SimpleOre);
        w.Cache.Upsert(w.CompoundPart);

        w.Habitation = new GearData
        {
            Name = "Quarters", Hardpoint = HardpointType.Facility, Shape = Solid(1, 1), Durability = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors =
            {
                new HabitationData
                {
                    Capacity = 10,
                    Table =
                    {
                        new HabitationRow { Commodity = w.Cache.RefOf<ItemData>(w.SimpleOre), PerOccupantHour = 1f, Basic = true },
                        new HabitationRow { Commodity = w.Cache.RefOf<ItemData>(w.CompoundPart), PerOccupantHour = 1f, Basic = true }
                    }
                }
            }
        };

        w.CargoBay = new CargoBayData { Name = "Hold", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 100 };
        w.SmallBay = new CargoBayData { Name = "SmallHold", Shape = Solid(1, 1), InteriorShape = Solid(1, 1), Durability = 100 };
        w.ProductBay = new ProductBayData { Name = "Products", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 100 };
        w.IngredientBay = new IngredientBayData { Name = "Ingredients", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 100 };
        w.DockingBay = new DockingBayData { Name = "Dock", Shape = Solid(1, 1), InteriorShape = Solid(2, 2), MaxSize = new int2(6, 6), Durability = 100 };

        w.Cache.Upsert(w.Reactor);
        w.Cache.Upsert(w.Scanner);
        w.Cache.Upsert(w.Listener);
        w.Cache.Upsert(w.Weapon);
        w.Cache.Upsert(w.DecoyGear);
        w.Cache.Upsert(w.Workshop);
        w.Cache.Upsert(w.Facility);
        w.Cache.Upsert(w.Habitation);
        w.Cache.Upsert(w.CargoBay);
        w.Cache.Upsert(w.SmallBay);
        w.Cache.Upsert(w.ProductBay);
        w.Cache.Upsert(w.IngredientBay);
        w.Cache.Upsert(w.DockingBay);

        w.CompoundProduct = new FactionProductData
        {
            Name = "VW PowerCell Mk2",
            Manufacturer = w.Cache.RefOf(w.Maker),
            Design = w.Cache.RefOf<CraftedItemData>(w.CompoundPart)
        };
        w.WeaponProduct = new FactionProductData
        {
            Name = "VW Lance Mk1",
            Manufacturer = w.Cache.RefOf(w.Maker),
            Design = w.Cache.RefOf<CraftedItemData>(w.Weapon)
        };
        w.Cache.Upsert(w.CompoundProduct);
        w.Cache.Upsert(w.WeaponProduct);

        var settings = TestCatalog.Settings();
        settings.HeatRadiationMultiplier = 0f;
        settings.HeatRadiationExponent = 1f;
        settings.TargetDetectionInfoThreshold = 0.1f;

        var savedGame = new SavedGame
        {
            InfluenceScale = 1,
            Factions = new[] { w.Cache.RefOf(w.Maker), w.Cache.RefOf(w.Rival) },
            Relationships = new[] { FactionRelationship.Neutral, FactionRelationship.Neutral },
            HomeZones = new Dictionary<int, int> { { 0, 0 }, { 1, 0 } },
            BossZones = new Dictionary<int, int>(),
            DiscoveredZones = new[] { 0 },
            ActionBarBindings = Array.Empty<SavedActionBarBinding>(),
            Exit = -1
        };

        if (withRunStore)
        {
            var initialZones = new[]
            {
                new SavedZone { Name = "Alpha", Position = float2(0, 0), AdjacentZones = new[] { 1 }, Factions = new[] { 0 }, Owner = 0 },
                new SavedZone { Name = "Beta", Position = float2(10, 0), AdjacentZones = new[] { 0 }, Factions = new[] { 1 }, Owner = 1 }
            };
            RunSave.Commit(w.Cache, savedGame, initialZones, new ProvenanceLedger());
            w.Galaxy = new Galaxy(w.Cache, w.Cache.GetGlobal<SavedGame>(), _ => { });
        }
        else
        {
            w.Galaxy = new Galaxy(w.Cache, savedGame, _ => { });
        }

        w.Items = new ItemManager(1u, w.Cache, new ProvenanceLedger(), settings, _ => { });
        w.Cache.FlushAsync().Wait();

        var rootOrbit = w.Cache.Upsert(new OrbitData { Distance = 50 });
        var zonePack = new ZonePack { Orbits = { rootOrbit } };

        var gZone = w.Galaxy.Zones.Length > 0 ? w.Galaxy.Zones[0] : new GalaxyZone { Name = "Alpha" };
        w.Zone = new Zone(w.Items, new PlanetSettings(), zonePack, gZone, w.Galaxy);
        if (w.Galaxy.Zones.Length > 0) w.Galaxy.Zones[0].Contents = w.Zone;
        return w;
    }

    private Ship SpawnShip(World w, Zone zone, HullData hull, Faction faction, float quality = 0.5f, bool piloted = false, float3? pos = null, Action<Ship> equip = null)
    {
        var lot = w.Items.CreateLot(hull, faction == null ? default : w.Cache.RefOf(faction), quality);
        var hullItem = (EquippableItem) w.Items.CreateInstance(lot);
        var ship = new Ship(w.Items, zone, hullItem, w.Items.GameplaySettings.DefaultEntitySettings)
        {
            Faction = faction,
            Position = pos ?? float3.zero
        };
        equip?.Invoke(ship);
        zone.Admit(ship, piloted: piloted);
        return ship;
    }

    private EquippableItem MakeGear(World w, EquippableItemData design, Faction maker, float quality)
    {
        var lot = w.Items.CreateLot(design, maker == null ? default : w.Cache.RefOf(maker), quality);
        return (EquippableItem) w.Items.CreateInstance(lot);
    }

    private static PilotView ViewOf(Zone zone, Ship ship) =>
        zone.Agents.FirstOrDefault(a => ReferenceEquals(a.Ship, ship))?.View ?? new PilotView(ship);

    private static void HoldScan(Zone zone, Ship scanner, Entity target, int ticks, float dt = 0.125f)
    {
        for (var i = 0; i < ticks; i++)
        {
            scanner.EntityInfoGathered[target] = 0.5f;
            scanner.SetTarget(target);
            zone.Update(dt);
        }
    }

    [Fact]
    public void ScanningHaulerRevealsCargoBandsRouteAndEmitsDetectableScan()
    {
        using var w = CreateWorld(withRunStore: true);
        Assert.True(w.Items.GameplaySettings.Tiers.Length >= 3);

        var fromOrbit = w.Cache.Upsert(new OrbitData { Distance = 100 });
        var toOrbit = w.Cache.Upsert(new OrbitData { Distance = 200 });
        var order = new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(fromOrbit.Key),
            To = new CultRecordRef<OrbitData>(toOrbit.Key),
            Goods = { w.Cache.RefOf<ItemData>(w.SimpleOre), w.Cache.RefOf<ItemData>(w.CompoundPart) },
            Commitment = "scenario:secret-commitment"
        };
        w.Cache.Upsert(typeof(HaulOrderData), order, HaulOrderData.KeyOf("test-route"));

        var observer = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(0, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Maker, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.Scanner, w.Maker, 0.5f)));
        });

        var listener = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, piloted: false, pos: float3(50, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Rival, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.Listener, w.Rival, 0.5f)));
        });

        var hauler = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, pos: float3(0, 0, 100), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.CargoBay, w.Rival, 0.5f)));
        });
        hauler.Haul = w.Cache.RefOf(order);
        hauler.HaulSeen = new HaulSeen { Sights = { new HaulSight { Good = w.Cache.RefOf<ItemData>(w.SimpleOre), At = 1.0, Left = 2 } } };

        var simple = new SimpleCommodity { Data = w.Cache.RefOf<ItemData>(w.SimpleOre), Quantity = 7 };
        var compoundLot = w.Items.CreateLot(w.CompoundProduct, 0.78f);
        var compound = new CompoundCommodity { Data = w.Cache.RefOf<ItemData>(w.CompoundPart), Lot = compoundLot, Quantity = 3 };
        Assert.True(hauler.CargoBays[0].TryStore(simple));
        Assert.True(hauler.CargoBays[0].TryStore(compound));

        var observerView = ViewOf(w.Zone, observer);
        var haulerView = ViewOf(w.Zone, hauler);
        var haulerContact = PilotView.Handle(hauler);

        // Partial scan (15/16 ticks): emits Scan paint + detectable emission, but SupplyChainIntel stays empty.
        HoldScan(w.Zone, observer, hauler, 15);
        Assert.Contains(hauler.IncomingPaints, p => p.Mode == PaintMode.Scan);
        Assert.Contains(listener.RevealsOf(observer), r => r.Kind == RevealKind.Emission);
        Assert.Null(observerView.ObservedShipIntel(observer, haulerContact));

        // 16th tick finishes ScanTime = 2.0s.
        HoldScan(w.Zone, observer, hauler, 1);

        var intel = observerView.ObservedShipIntel(observer, haulerContact);
        Assert.NotNull(intel);
        var shipIntel = intel.Value;
        Assert.Equal(w.Zone.ExactTime, shipIntel.ObservedAt);
        Assert.Equal(w.Zone.GalaxyZone.Name, shipIntel.Zone);
        Assert.Equal(w.Rival.Name, w.Cache.Get(shipIntel.Faction).Name);

        var simpleObserved = Assert.Single(shipIntel.Cargo, c => c.Design.Key.Equals(simple.Data.Key));
        Assert.Equal(7, simpleObserved.Quantity);
        Assert.Equal("", simpleObserved.LotTag);
        Assert.False(simpleObserved.Band.IsSet);

        var expectedBand = QualityBand.From(w.Items, 0.78f);
        var compoundObserved = Assert.Single(shipIntel.Cargo, c => c.Design.Key.Equals(compound.Data.Key));
        Assert.Equal(3, compoundObserved.Quantity);
        Assert.Equal(expectedBand, compoundObserved.Band);
        Assert.StartsWith("lot:", compoundObserved.LotTag);
        Assert.Equal(haulerView.OwnLotTag(hauler, compound), compoundObserved.LotTag);
        Assert.Equal(w.Maker.Name, w.Cache.Get(compoundObserved.Maker).Name);
        Assert.Equal(w.CompoundProduct.Name, w.Cache.Get(compoundObserved.Product).Name);

        Assert.NotNull(shipIntel.Haul);
        Assert.Equal(fromOrbit.Key, shipIntel.Haul.Value.From.Key);
        Assert.Equal(toOrbit.Key, shipIntel.Haul.Value.To.Key);
        Assert.Equal(2, shipIntel.Haul.Value.Goods.Count);

        // No exact float quality, upgrade count, Commitment, or HaulSeen leaked on view structs.
        var haulFields = typeof(ObservedHaulOrderIntel).GetFields().Select(f => f.Name).ToArray();
        Assert.DoesNotContain("Commitment", haulFields);
        Assert.DoesNotContain("HaulSeen", haulFields);
        var itemFields = typeof(ObservedItemIntel).GetFields().Select(f => f.Name).ToArray();
        Assert.DoesNotContain("Quality", itemFields);
        Assert.DoesNotContain("Upgrades", itemFields);
        Assert.DoesNotContain("Lot", itemFields);
    }

    [Fact]
    public void ScanningSleeperGearRevealsRawRoleBandAndMasqueradeSuppressesAllLotMetadata()
    {
        using var w = CreateWorld(withRunStore: true);

        var fromOrbit = w.Cache.Upsert(new OrbitData { Distance = 100 });
        var toOrbit = w.Cache.Upsert(new OrbitData { Distance = 200 });
        var order = new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(fromOrbit.Key),
            To = new CultRecordRef<OrbitData>(toOrbit.Key),
            Goods = { w.Cache.RefOf<ItemData>(w.SimpleOre) }
        };
        w.Cache.Upsert(typeof(HaulOrderData), order, HaulOrderData.KeyOf("masquerade-route"));

        var station = new OrbitalEntity(w.Items, w.Zone, (EquippableItem) w.Items.CreateInstance(w.Items.CreateLot(w.StationHull, w.Cache.RefOf(w.Maker), 0.5f)),
            toOrbit.Key, w.Items.GameplaySettings.DefaultEntitySettings)
        {
            Faction = w.Maker,
            Position = float3(250, 0, 0)
        };
        Assert.True(station.TryEquip(MakeGear(w, w.DockingBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.IngredientBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.Habitation, w.Maker, 0.5f)));
        w.Zone.Admit(station, piloted: false);

        var observer = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(0, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Maker, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.Scanner, w.Maker, 0.5f)));
        });

        // Honest sleeper weapon: low assembly quality (0.32 -> Common), high raw focus-crystal role fill (0.95 -> Legendary),
        // and Produced.Inputs pointing to an unrecorded lot id (999999) to prove RecordInspection never traverses Inputs!
        var sleeperLotId = w.Items.Lots.Add(new Lot
        {
            Design = w.Cache.RefOf<ItemData>(w.Weapon),
            Origin = new Produced { Faction = w.Cache.RefOf(w.Maker), Inputs = new[] { 999999 } },
            Product = w.Cache.RefOf(w.WeaponProduct),
            Quality = 0.32f,
            Roles = new List<RoleFill>
            {
                new RoleFill { Role = "focus-crystal", Quality = 0.95f },
                new RoleFill { Role = "housing", Quality = 0.32f }
            }
        });
        var sleeperItem = (EquippableItem) w.Items.CreateInstance(sleeperLotId);
        var hiddenReactor = MakeGear(w, w.Reactor, w.Maker, 0.80f);
        var target = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, pos: float3(0, 0, 100), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.CargoBay, w.Rival, 0.5f)));
            Assert.True(s.TryEquip(sleeperItem));
            Assert.True(s.TryEquip(hiddenReactor));
        });
        target.Haul = w.Cache.RefOf(order);
        Assert.True(target.CargoBays[0].TryStore(new SimpleCommodity { Data = w.Cache.RefOf<ItemData>(w.SimpleOre), Quantity = 4 }));

        var equippedReactor = target.Equipment.Single(e => ReferenceEquals(e.EquippableItem, hiddenReactor));
        target.Claim(equippedReactor, w.DecoyGear);
        target.Claim(w.DecoyHull);

        HoldScan(w.Zone, observer, target, 16);

        var view = ViewOf(w.Zone, observer);
        var intel = view.ObservedShipIntel(observer, PilotView.Handle(target)).Value;

        Assert.Equal(w.Cache.RefOf<ItemData>(w.DecoyHull).Key, intel.Hull.Key);

        var sleeperObserved = Assert.Single(intel.Gear, g => g.Design.Key.Equals(sleeperItem.Data.Key));
        var lowBand = QualityBand.From(w.Items, 0.32f);
        var highBand = QualityBand.From(w.Items, 0.95f);
        Assert.NotEqual(lowBand, highBand);
        Assert.Equal(lowBand, sleeperObserved.Band);
        var crystalBand = Assert.Single(sleeperObserved.RoleBands, rb => rb.Role == "focus-crystal");
        Assert.Equal(highBand, crystalBand.Band);
        Assert.StartsWith("lot:", sleeperObserved.LotTag);

        var masqueradeObserved = Assert.Single(intel.Gear, g => g.Design.Key.Equals(w.Cache.RefOf<ItemData>(w.DecoyGear).Key));
        Assert.False(masqueradeObserved.Maker.IsSet());
        Assert.False(masqueradeObserved.Product.IsSet());
        Assert.Equal("", masqueradeObserved.LotTag);
        Assert.False(masqueradeObserved.Band.IsSet);
        Assert.Empty(masqueradeObserved.RoleBands);

        // Scan station first so Sense tracks live shipment pulses, then run HaulRun.Call while target claims DecoyHull.
        HoldScan(w.Zone, observer, station, 16);
        observer.EntityInfoGathered[station] = 0.5f;
        Assert.True(HaulRun.Call(target, station));
        w.Zone.Update(0.125f);

        var stationIntel = view.ObservedStationIntel(observer, PilotView.Handle(station)).Value;
        var pulse = Assert.Single(stationIntel.Shipments);
        Assert.Equal(w.Cache.RefOf<ItemData>(w.DecoyHull).Key, pulse.ShipHull.Key);

        // Physical dock calls Deactivate, clearing _itemClaims: scanning station while docked reports honest ShipHull.
        Assert.NotNull(station.TryDock(target));
        HoldScan(w.Zone, observer, station, 16);
        var dockedStationIntel = view.ObservedStationIntel(observer, PilotView.Handle(station)).Value;
        var docked = Assert.Single(dockedStationIntel.DockedShips);
        Assert.Equal(w.Cache.RefOf<ItemData>(w.ShipHull).Key, docked.Hull.Key);
    }

    [Fact]
    public void UnscannedShipsAndStationsRevealNothingAndSnapshotsDoNotLiveTrack()
    {
        using var w = CreateWorld(withRunStore: true);

        var fromOrbit = w.Cache.Upsert(new OrbitData { Distance = 100 });
        var toOrbit = w.Cache.Upsert(new OrbitData { Distance = 200 });
        var order = new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(fromOrbit.Key),
            To = new CultRecordRef<OrbitData>(toOrbit.Key),
            Goods = { w.Cache.RefOf<ItemData>(w.SimpleOre) }
        };
        w.Cache.Upsert(typeof(HaulOrderData), order, HaulOrderData.KeyOf("snapshot-route"));

        var station = new OrbitalEntity(w.Items, w.Zone, (EquippableItem) w.Items.CreateInstance(w.Items.CreateLot(w.StationHull, w.Cache.RefOf(w.Maker), 0.5f)),
            toOrbit.Key, w.Items.GameplaySettings.DefaultEntitySettings)
        {
            Faction = w.Maker,
            Position = float3(200, 0, 0)
        };
        Assert.True(station.TryEquip(MakeGear(w, w.DockingBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.IngredientBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.Habitation, w.Maker, 0.5f)));
        w.Zone.Admit(station, piloted: false);

        var observer = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(0, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Maker, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.Scanner, w.Maker, 0.5f)));
        });

        var hauler = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, pos: float3(0, 0, 80), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.CargoBay, w.Rival, 0.5f)));
        });
        hauler.Haul = w.Cache.RefOf(order);
        Assert.True(hauler.CargoBays[0].TryStore(new SimpleCommodity { Data = w.Cache.RefOf<ItemData>(w.SimpleOre), Quantity = 5 }));

        // Track both on sensors and fire HaulRun.Call without scanning.
        observer.EntityInfoGathered[hauler] = 0.9f;
        observer.EntityInfoGathered[station] = 0.9f;
        Assert.True(HaulRun.Call(hauler, station));
        w.Zone.Update(0.125f);

        var view = ViewOf(w.Zone, observer);
        Assert.Null(view.ObservedShipIntel(observer, PilotView.Handle(hauler)));
        Assert.Empty(view.ObservedShips(observer));
        Assert.Null(view.ObservedStationIntel(observer, PilotView.Handle(station)));
        Assert.Null(view.ObservedStationIntel(observer, toOrbit.Key));
        Assert.Empty(view.ObservedStations(observer));

        // Scan hauler, then mutate hauler's cargo and haul order: snapshot must stay frozen until rescanned.
        HoldScan(w.Zone, observer, hauler, 16);
        var snap1 = view.ObservedShipIntel(observer, PilotView.Handle(hauler)).Value;
        Assert.Empty(snap1.Cargo); // hauler unloaded all 5 ore at station above
        Assert.NotNull(snap1.Haul);

        Assert.True(hauler.CargoBays[0].TryStore(new SimpleCommodity { Data = w.Cache.RefOf<ItemData>(w.SimpleOre), Quantity = 9 }));
        hauler.Haul = default;

        var snapStillFrozen = view.ObservedShipIntel(observer, PilotView.Handle(hauler)).Value;
        Assert.Empty(snapStillFrozen.Cargo);
        Assert.NotNull(snapStillFrozen.Haul);

        // Rescanning updates the same WeakReference record without duplicating.
        HoldScan(w.Zone, observer, hauler, 16);
        Assert.Single(view.ObservedShips(observer));
        var snap2 = view.ObservedShipIntel(observer, PilotView.Handle(hauler)).Value;
        Assert.Equal(9, Assert.Single(snap2.Cargo).Quantity);
        Assert.Null(snap2.Haul);
    }

    [Fact]
    public void ScanningStationRevealsWorkshopOfferedAndCoalescedShipmentsWithoutTooling()
    {
        using var w = CreateWorld(withRunStore: true);

        var fromOrbit = w.Cache.Upsert(new OrbitData { Distance = 100 });
        var toOrbit = w.Cache.Upsert(new OrbitData { Distance = 200 });
        var order = new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(fromOrbit.Key),
            To = new CultRecordRef<OrbitData>(toOrbit.Key),
            Goods = { w.Cache.RefOf<ItemData>(w.CompoundPart) }
        };
        w.Cache.Upsert(typeof(HaulOrderData), order, HaulOrderData.KeyOf("coalesce-route"));

        var station = new OrbitalEntity(w.Items, w.Zone, (EquippableItem) w.Items.CreateInstance(w.Items.CreateLot(w.StationHull, w.Cache.RefOf(w.Maker), 0.5f)),
            fromOrbit.Key, w.Items.GameplaySettings.DefaultEntitySettings)
        {
            Faction = w.Maker,
            Kind = w.Cache.RefOf(w.StationKind),
            Position = float3(0, 0, 100)
        };
        var workshopGear = MakeGear(w, w.Workshop, w.Maker, 0.65f); // Rare band
        var facilityGear = MakeGear(w, w.Facility, w.Maker, 0.5f);
        facilityGear.Run = new FacilityRun { Progress = 0.5f }; // Private pending run
        Assert.True(station.TryEquip(workshopGear));
        Assert.True(station.TryEquip(facilityGear));
        Assert.True(station.TryEquip(MakeGear(w, w.CargoBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.ProductBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.IngredientBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.DockingBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.DockingBay, w.Maker, 0.5f)));
        w.Zone.Admit(station, piloted: false);

        // Stock holds a gear item, Products holds two stacks of CompoundPart (total 12), Ingredients holds private SimpleOre.
        var stockWeapon = MakeGear(w, w.Weapon, w.Maker, 0.78f);
        var partLot = w.Items.CreateLot(w.CompoundProduct, 0.62f);
        var prodA = new CompoundCommodity { Data = w.Cache.RefOf<ItemData>(w.CompoundPart), Lot = partLot, Quantity = 6 };
        var prodB = new CompoundCommodity { Data = w.Cache.RefOf<ItemData>(w.CompoundPart), Lot = partLot, Quantity = 6 };
        var privateIngredient = new SimpleCommodity { Data = w.Cache.RefOf<ItemData>(w.SimpleOre), Quantity = 25 };

        Assert.True(station.CargoBays.Single(b => b.Data.Role == BayRole.Stock && !(b is EquippedDockingBay)).TryStore(stockWeapon));
        var prodBay = station.CargoBays.Single(b => b.Data.Role == BayRole.Products);
        Assert.True(prodBay.TryStore(prodA));
        Assert.True(prodBay.TryStore(prodB));
        Assert.True(station.CargoBays.Single(b => b.Data.Role == BayRole.Ingredients).TryStore(privateIngredient));

        // Docked ship stays docked to appear in DockedShips.
        var visitor = SpawnShip(w, w.Zone, w.DecoyHull, w.Rival, piloted: false, pos: float3(10, 0, 100));
        Assert.NotNull(station.TryDock(visitor));

        // Hauler with two 1x1 SmallBays forces MoveParts to split load into multiple chunks inside one HaulRun.Call.
        var hauler = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, piloted: false, pos: float3(0, 0, 110), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.SmallBay, w.Rival, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.SmallBay, w.Rival, 0.5f)));
        });
        hauler.Haul = w.Cache.RefOf(order);
        Assert.True(HaulRun.Call(hauler, station));

        var observer = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(0, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Maker, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.Scanner, w.Maker, 0.5f)));
        });
        HoldScan(w.Zone, observer, station, 16);

        var view = ViewOf(w.Zone, observer);
        var intel = view.ObservedStationIntel(observer, PilotView.Handle(station)).Value;

        Assert.True(intel.HasOperationalWorkshop);
        Assert.Equal(QualityBand.From(w.Items, WorkshopCommands.FindWorkshop(station).AssemblyQuality), intel.WorkshopQualityBand);
        Assert.True(intel.HasRecipeFacility);

        var docked = Assert.Single(intel.DockedShips);
        Assert.Equal(w.Cache.RefOf<ItemData>(w.DecoyHull).Key, docked.Hull.Key);
        Assert.Equal(w.Rival.Name, w.Cache.Get(docked.Faction).Name);

        // Offered includes Stock (stockWeapon) and Products (remaining 2 CompoundPart), never Ingredients (SimpleOre).
        Assert.Contains(intel.Offered, o => o.Design.Key.Equals(stockWeapon.Data.Key));
        Assert.DoesNotContain(intel.Offered, o => o.Design.Key.Equals(privateIngredient.Data.Key));

        // Multi-bay split chunks (2x 1x1 bays, MaxStack 10 -> 10 + 2 = 12? Actually 1x1 holds 1 cell -> 10 per bay = 10 loaded, wait: prodA(6) + prodB(6) = 12 total, 2x 1x1 bays hold 10 each -> 12 loaded across 2 bays!).
        var shipment = Assert.Single(intel.Shipments);
        Assert.Equal(StationShipmentDirection.Loaded, shipment.Direction);
        Assert.Equal(w.Cache.RefOf<ItemData>(w.CompoundPart).Key, shipment.Good.Key);
        Assert.Equal(SupplyChainIntel.FormatLotTag(partLot), shipment.LotTag);
        Assert.Equal(12, shipment.Quantity);

        var stationFields = typeof(ObservedStationIntel).GetFields().Select(f => f.Name).ToArray();
        Assert.DoesNotContain("Tooling", stationFields);
        Assert.DoesNotContain("Run", stationFields);
        Assert.DoesNotContain("Ingredients", stationFields);
    }

    [Fact]
    public void SenseLivePulseRequiresVisibilityAndScanAndOffScreenFlyNeverReplays()
    {
        using var w = CreateWorld(withRunStore: true);

        var fromOrbit = w.Cache.Upsert(new OrbitData { Distance = 100 });
        var toOrbit = w.Cache.Upsert(new OrbitData { Distance = 200 });
        var order = new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(fromOrbit.Key),
            To = new CultRecordRef<OrbitData>(toOrbit.Key),
            Goods = { w.Cache.RefOf<ItemData>(w.SimpleOre) }
        };
        w.Cache.Upsert(typeof(HaulOrderData), order, HaulOrderData.KeyOf("sense-route"));

        var station = new OrbitalEntity(w.Items, w.Zone, (EquippableItem) w.Items.CreateInstance(w.Items.CreateLot(w.StationHull, w.Cache.RefOf(w.Maker), 0.5f)),
            toOrbit.Key, w.Items.GameplaySettings.DefaultEntitySettings)
        {
            Faction = w.Maker,
            Position = float3(0, 0, 100)
        };
        Assert.True(station.TryEquip(MakeGear(w, w.DockingBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.IngredientBay, w.Maker, 0.5f)));
        Assert.True(station.TryEquip(MakeGear(w, w.Habitation, w.Maker, 0.5f)));
        w.Zone.Admit(station, piloted: false);

        var unscanned = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(10, 0, 0));
        var dockedOnly = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(20, 0, 0));
        var scannedVisible = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(0, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Maker, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.Scanner, w.Maker, 0.5f)));
        });
        var scannedHidden = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(30, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Maker, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.Scanner, w.Maker, 0.5f)));
        });

        foreach (var obs in new[] { scannedVisible, scannedHidden })
            HoldScan(w.Zone, obs, station, 16);

        // dockedOnly observes while docked (fromScan: false -> LastScannedAt remains null).
        Assert.NotNull(station.TryDock(dockedOnly));
        Assert.True(dockedOnly.ObserveDockedStation());
        Assert.True(station.TryUndock(dockedOnly, piloted: true));

        var dockedIntel = ViewOf(w.Zone, dockedOnly).ObservedStationIntel(dockedOnly, PilotView.Handle(station)).Value;
        Assert.Null(dockedIntel.LastScannedAt);
        Assert.Empty(dockedIntel.Shipments);

        // Live visibility gate: scannedVisible sees station, scannedHidden loses sight, unscanned & dockedOnly see station.
        unscanned.EntityInfoGathered[station] = 0.5f;
        dockedOnly.EntityInfoGathered[station] = 0.5f;
        scannedVisible.EntityInfoGathered[station] = 0.5f;
        scannedHidden.EntityInfoGathered[station] = 0f;
        Assert.DoesNotContain(station, scannedHidden.VisibleEntities);

        var hauler = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, piloted: false, pos: float3(0, 0, 110), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.CargoBay, w.Rival, 0.5f)));
        });
        hauler.Haul = w.Cache.RefOf(order);
        Assert.True(hauler.CargoBays[0].TryStore(new SimpleCommodity { Data = w.Cache.RefOf<ItemData>(w.SimpleOre), Quantity = 6 }));

        Assert.True(HaulRun.Call(hauler, station));
        Assert.Single(w.Zone.Shipments);
        w.Zone.Update(0.125f);
        Assert.Empty(w.Zone.Shipments); // cleared at end of Update

        Assert.Null(ViewOf(w.Zone, unscanned).ObservedStationIntel(unscanned, PilotView.Handle(station)));
        Assert.Empty(ViewOf(w.Zone, dockedOnly).ObservedStationIntel(dockedOnly, PilotView.Handle(station)).Value.Shipments);
        Assert.Empty(ViewOf(w.Zone, scannedHidden).ObservedStationIntel(scannedHidden, PilotView.Handle(station)).Value.Shipments);
        var seen = Assert.Single(ViewOf(w.Zone, scannedVisible).ObservedStationIntel(scannedVisible, PilotView.Handle(station)).Value.Shipments);
        Assert.Equal(6, seen.Quantity);

        // Off-screen zone: HaulRun.Fly + Zone.AdvanceTo records in _recentShipments without leaving pulses in Zone.Shipments.
        var offOrbit = w.Cache.Upsert(new OrbitData { Distance = 150 });
        var offZone = new Zone(w.Items, new PlanetSettings(), new ZonePack { Orbits = { offOrbit } }, w.Galaxy.Zones[1], w.Galaxy);
        w.Galaxy.Zones[1].Contents = offZone;
        var offOrder = new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(fromOrbit.Key),
            To = new CultRecordRef<OrbitData>(offOrbit.Key),
            Goods = { w.Cache.RefOf<ItemData>(w.SimpleOre) }
        };
        w.Cache.Upsert(typeof(HaulOrderData), offOrder, HaulOrderData.KeyOf("offscreen-route"));
        var offStation = new OrbitalEntity(w.Items, offZone, (EquippableItem) w.Items.CreateInstance(w.Items.CreateLot(w.StationHull, w.Cache.RefOf(w.Maker), 0.5f)),
            offOrbit.Key, w.Items.GameplaySettings.DefaultEntitySettings)
        {
            Faction = w.Maker,
            Position = float3(50, 0, 0)
        };
        Assert.True(offStation.TryEquip(MakeGear(w, w.DockingBay, w.Maker, 0.5f)));
        Assert.True(offStation.TryEquip(MakeGear(w, w.IngredientBay, w.Maker, 0.5f)));
        Assert.True(offStation.TryEquip(MakeGear(w, w.Habitation, w.Maker, 0.5f)));
        offZone.Admit(offStation, piloted: false);

        var offHauler = SpawnShip(w, offZone, w.ShipHull, w.Rival, piloted: false, pos: float3(40, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.CargoBay, w.Rival, 0.5f)));
        });
        offHauler.Haul = w.Cache.RefOf(offOrder);
        Assert.True(offHauler.CargoBays[0].TryStore(new SimpleCommodity { Data = w.Cache.RefOf<ItemData>(w.SimpleOre), Quantity = 8 }));

        // Pre-seed a stale pulse on offZone to verify AdvanceTo clears it.
        offZone.PostShipment(offStation, new ObservedShipmentEntry { Good = w.Cache.RefOf<ItemData>(w.SimpleOre), Quantity = 1 });
        Assert.Single(offZone.Shipments);

        RegionClock.Advance(w.Galaxy, w.Zone, w.Zone.ExactTime + 60.0);
        Assert.Empty(offZone.Shipments); // cleared by AdvanceTo and never appended by off-screen HaulRun.Fly

        // Observer enters offZone and ticks without scanning offStation -> zero replay; scanning offStation reveals the off-screen transfer.
        var entrant = SpawnShip(w, offZone, w.ShipHull, w.Maker, pos: float3(0, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Maker, 0.5f)));
            Assert.True(s.TryEquip(MakeGear(w, w.Scanner, w.Maker, 0.5f)));
        });
        entrant.EntityInfoGathered[offStation] = 0.5f;
        offZone.Update(0.125f);
        Assert.Null(ViewOf(offZone, entrant).ObservedStationIntel(entrant, PilotView.Handle(offStation)));

        HoldScan(offZone, entrant, offStation, 16);
        var revealed = Assert.Single(ViewOf(offZone, entrant).ObservedStationIntel(entrant, PilotView.Handle(offStation)).Value.Shipments);
        Assert.Equal(8, revealed.Quantity);
    }

    [Fact]
    public void PopulatedIntelRoundTripsCopyPackAndRunSaveWithoutLotRoots()
    {
        using (var w = CreateWorld(withRunStore: true))
        {
            var fromOrbit = w.Cache.Upsert(new OrbitData { Distance = 100 });
            var toOrbit = w.Cache.Upsert(new OrbitData { Distance = 200 });
            w.Zone.Pack.Orbits.Add(fromOrbit);
            w.Zone.Pack.Orbits.Add(toOrbit);
            var order = new HaulOrderData
            {
                From = new CultRecordRef<OrbitData>(fromOrbit.Key),
                To = new CultRecordRef<OrbitData>(toOrbit.Key),
                Goods = { w.Cache.RefOf<ItemData>(w.CompoundPart) }
            };
            w.Cache.Upsert(typeof(HaulOrderData), order, HaulOrderData.KeyOf("save-route"));

            var station = new OrbitalEntity(w.Items, w.Zone, (EquippableItem) w.Items.CreateInstance(w.Items.CreateLot(w.StationHull, w.Cache.RefOf(w.Maker), 0.5f)),
                fromOrbit.Key, w.Items.GameplaySettings.DefaultEntitySettings)
            {
                Faction = w.Maker,
                Kind = w.Cache.RefOf(w.StationKind),
                Position = float3(0, 0, 120)
            };
            Assert.True(station.TryEquip(MakeGear(w, w.Workshop, w.Maker, 0.78f)));
            Assert.True(station.TryEquip(MakeGear(w, w.Facility, w.Maker, 0.5f)));
            Assert.True(station.TryEquip(MakeGear(w, w.ProductBay, w.Maker, 0.5f)));
            Assert.True(station.TryEquip(MakeGear(w, w.CargoBay, w.Maker, 0.5f)));
            Assert.True(station.TryEquip(MakeGear(w, w.DockingBay, w.Maker, 0.5f)));
            w.Zone.Admit(station, piloted: false);

            var partLot = w.Items.CreateLot(w.CompoundProduct, 0.62f);
            Assert.True(station.CargoBays.Single(b => b.Data.Role == BayRole.Products).TryStore(
                new CompoundCommodity { Data = w.Cache.RefOf<ItemData>(w.CompoundPart), Lot = partLot, Quantity = 5 }));

            var player = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(0, 0, 0), equip: s =>
            {
                Assert.True(s.TryEquip(MakeGear(w, w.Reactor, w.Maker, 0.5f)));
                Assert.True(s.TryEquip(MakeGear(w, w.Scanner, w.Maker, 0.5f)));
            });

            var enemyWeaponLot = w.Items.Lots.Add(new Lot
            {
                Design = w.Cache.RefOf<ItemData>(w.Weapon),
                Origin = new Attributed { Faction = w.Cache.RefOf(w.Rival) },
                Product = w.Cache.RefOf(w.WeaponProduct),
                Quality = 0.48f,
                Roles = new List<RoleFill> { new RoleFill { Role = "focus-crystal", Quality = 0.80f } }
            });
            var enemy = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, pos: float3(0, 0, 80), equip: s =>
            {
                Assert.True(s.TryEquip(MakeGear(w, w.CargoBay, w.Rival, 0.5f)));
                Assert.True(s.TryEquip((EquippableItem) w.Items.CreateInstance(enemyWeaponLot)));
            });
            var enemyCargoLot = w.Items.CreateLot(w.CompoundProduct, 0.62f);
            Assert.True(enemy.CargoBays[0].TryStore(new CompoundCommodity { Data = w.Cache.RefOf<ItemData>(w.CompoundPart), Lot = enemyCargoLot, Quantity = 2 }));
            enemy.Haul = w.Cache.RefOf(order);

            // Hauler call creates a shipment record on station.
            Assert.True(HaulRun.Call(enemy, station));

            HoldScan(w.Zone, player, enemy, 16);
            HoldScan(w.Zone, player, station, 16);

            // Verify Deactivate (dock/undock) keeps SupplyChainIntel intact.
            Assert.NotNull(station.TryDock(player));
            Assert.Single(player.SupplyChainIntel.GetShips());
            Assert.True(station.TryUndock(player, piloted: true));

            // Verify EntitySerializer.Copy and EntityPack Key(31) round-trip.
            var copiedIntel = player.SupplyChainIntel.Copy();
            Assert.Single(copiedIntel.GetShips());
            Assert.Single(copiedIntel.GetStations());

            var pack = EntitySerializer.Pack(player);
            var wire = CultDocumentMessagePackSerialization.OptionsFor(typeof(HullData).Assembly);
            var roundTrippedPack = MessagePackSerializer.Deserialize<EntityPack>(MessagePackSerializer.Serialize(pack, wire), wire);
            Assert.NotNull(roundTrippedPack.SupplyChainIntel);
            Assert.Single(roundTrippedPack.SupplyChainIntel.Ships);
            Assert.Single(roundTrippedPack.SupplyChainIntel.Stations);

            // Destroy/remove the scanned enemy before RunSave.Commit so enemyCargoLot is NOT rooted in EntitySerializer.Items!
            w.Zone.Remove(enemy);
            w.Galaxy.Zones[1].Contents = new Zone(w.Items, new PlanetSettings(), new ZonePack(), w.Galaxy.Zones[1], w.Galaxy);

            var (game, zones) = RunSave.Capture(w.Cache, w.Galaxy, w.Zone, player, Array.Empty<SavedActionBarBinding>(), 100);
            RunSave.Commit(w.Cache, game, zones, w.Items.Lots);
            Assert.DoesNotContain(enemyCargoLot, RunSave.Lots(w.Cache).Lots.Keys);
        }

        // Reopen run store and verify RequireDesigns, Zone restore, CultElementId minting, and PilotView post-reload behavior.
        using (var cache = AetheriaStores.Open(CatalogPath, RunPath))
        {
            var saved = cache.GetGlobal<SavedGame>();
            RunSave.RequireDesigns(cache, saved);

            var reloadedGalaxy = new Galaxy(cache, saved, _ => { });
            var reloadedLots = RunSave.Lots(cache);
            var reloadedItems = new ItemManager(1u, cache, reloadedLots, TestCatalog.Settings(), _ => { });
            var savedZone = cache.Get(saved.Zones[saved.CurrentZone]);
            var reloadedZone = new Zone(reloadedItems, new PlanetSettings(), savedZone.Contents, reloadedGalaxy.Zones[saved.CurrentZone], reloadedGalaxy);
            var reloadedPlayer = (Ship) reloadedZone.Entities[saved.CurrentZoneEntity];
            var reloadedStation = reloadedZone.Entities.OfType<OrbitalEntity>().Single();
            var view = ViewOf(reloadedZone, reloadedPlayer);

            // Minted CultElementIds on all persisted list elements.
            var rawShip = Assert.Single(reloadedPlayer.SupplyChainIntel.Ships);
            Assert.False(string.IsNullOrEmpty(rawShip.Id));
            Assert.All(rawShip.Gear, g => Assert.False(string.IsNullOrEmpty(g.Id)));
            Assert.All(rawShip.Gear.SelectMany(g => g.RoleBands), rb => Assert.False(string.IsNullOrEmpty(rb.Id)));
            Assert.All(rawShip.Cargo, c => Assert.False(string.IsNullOrEmpty(c.Id)));
            var rawStation = reloadedPlayer.SupplyChainIntel.Stations.Values.Single();
            Assert.All(rawStation.Offered, o => Assert.False(string.IsNullOrEmpty(o.Id)));
            Assert.All(rawStation.Shipments, s => Assert.False(string.IsNullOrEmpty(s.Id)));

            // Dated ship observations survive reload, while live ContactId returns null until rescanned.
            var datedShip = Assert.Single(view.ObservedShips(reloadedPlayer));
            Assert.Equal(2, datedShip.Cargo.Count);
            Assert.NotNull(datedShip.Haul);
            Assert.Null(view.ObservedShipIntel(reloadedPlayer, PilotView.Handle(reloadedPlayer)));

            // Station resolves both by OrbitData key and by ContactId after reload.
            var byOrbit = view.ObservedStationIntel(reloadedPlayer, reloadedStation.OrbitData);
            var byContact = view.ObservedStationIntel(reloadedPlayer, PilotView.Handle(reloadedStation));
            Assert.NotNull(byOrbit);
            Assert.NotNull(byContact);
            Assert.True(byOrbit.Value.HasOperationalWorkshop);
            Assert.Single(byOrbit.Value.Shipments);
        }
    }

    [Fact]
    public void PilotViewEnforcesMemberIsolationImmutabilityAndOwnBayLotTags()
    {
        using var w = CreateWorld(withRunStore: true);

        var orbit = w.Cache.Upsert(new OrbitData { Distance = 100 });
        var station = new OrbitalEntity(w.Items, w.Zone, (EquippableItem) w.Items.CreateInstance(w.Items.CreateLot(w.StationHull, w.Cache.RefOf(w.Maker), 0.5f)),
            orbit.Key, w.Items.GameplaySettings.DefaultEntitySettings)
        {
            Faction = w.Maker,
            Position = float3(0, 0, 100)
        };
        Assert.True(station.TryEquip(MakeGear(w, w.DockingBay, w.Maker, 0.5f)));
        w.Zone.Admit(station, piloted: false);

        var reactorItem = MakeGear(w, w.Reactor, w.Maker, 0.5f);
        var scannerItem = MakeGear(w, w.Scanner, w.Maker, 0.5f);
        var cargoBayItem = MakeGear(w, w.CargoBay, w.Maker, 0.5f);
        var dockBayItem = MakeGear(w, w.DockingBay, w.Maker, 0.5f);
        var member = SpawnShip(w, w.Zone, w.ShipHull, w.Maker, pos: float3(0, 0, 0), equip: s =>
        {
            Assert.True(s.TryEquip(reactorItem));
            Assert.True(s.TryEquip(scannerItem));
            Assert.True(s.TryEquip(cargoBayItem));
            Assert.True(s.TryEquip(dockBayItem));
        });

        var cargoCompound = new CompoundCommodity { Data = w.Cache.RefOf<ItemData>(w.CompoundPart), Lot = w.Items.CreateLot(w.CompoundProduct, 0.65f), Quantity = 2 };
        var dockCompound = new CompoundCommodity { Data = w.Cache.RefOf<ItemData>(w.CompoundPart), Lot = w.Items.CreateLot(w.CompoundProduct, 0.78f), Quantity = 1 };
        Assert.True(member.CargoBays[0].TryStore(cargoCompound));
        Assert.True(member.DockingBays[0].TryStore(dockCompound));

        var targetCompound = new CompoundCommodity { Data = w.Cache.RefOf<ItemData>(w.CompoundPart), Lot = w.Items.CreateLot(w.CompoundProduct, 0.65f), Quantity = 1 };
        var target = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, pos: float3(0, 0, 80), equip: s =>
        {
            Assert.True(s.TryEquip(MakeGear(w, w.CargoBay, w.Rival, 0.5f)));
        });
        Assert.True(target.CargoBays[0].TryStore(targetCompound));

        HoldScan(w.Zone, member, target, 16);
        HoldScan(w.Zone, member, station, 16);

        var view = ViewOf(w.Zone, member);
        var outsider = SpawnShip(w, w.Zone, w.ShipHull, w.Rival, piloted: false, pos: float3(50, 0, 0));

        // Outsider isolation on all 7 PilotView methods.
        Assert.Null(view.ObservedShipIntel(outsider, PilotView.Handle(target)));
        Assert.Empty(view.ObservedShips(outsider));
        Assert.Null(view.ObservedStationIntel(outsider, PilotView.Handle(station)));
        Assert.Null(view.ObservedStationIntel(outsider, orbit.Key));
        Assert.Empty(view.ObservedStations(outsider));
        Assert.False(view.ObserveDockedStation(outsider));
        Assert.Equal("", view.OwnLotTag(outsider, member.Hull));

        // OwnLotTag covers Hull, Equipment, CargoBays (bay + contents), DockingBays (bay + contents), and rejects other ships' items.
        Assert.Equal(SupplyChainIntel.FormatLotTag(member.Hull.Lot), view.OwnLotTag(member, member.Hull));
        Assert.Equal(SupplyChainIntel.FormatLotTag(reactorItem.Lot), view.OwnLotTag(member, reactorItem));
        Assert.Equal(SupplyChainIntel.FormatLotTag(cargoBayItem.Lot), view.OwnLotTag(member, cargoBayItem));
        Assert.Equal(SupplyChainIntel.FormatLotTag(dockBayItem.Lot), view.OwnLotTag(member, dockBayItem));
        Assert.Equal(SupplyChainIntel.FormatLotTag(cargoCompound.Lot), view.OwnLotTag(member, cargoCompound));
        Assert.Equal(SupplyChainIntel.FormatLotTag(dockCompound.Lot), view.OwnLotTag(member, dockCompound));
        Assert.Equal("", view.OwnLotTag(member, targetCompound));

        // Returned IReadOnlyList snapshots are read-only and cannot mutate stored SupplyChainIntel.
        var shipsSnapshot = view.ObservedShips(member);
        Assert.Throws<NotSupportedException>(() => ((IList<ObservedShipIntel>) shipsSnapshot).Clear());
        var stationsSnapshot = view.ObservedStations(member);
        Assert.Throws<NotSupportedException>(() => ((IList<ObservedStationIntel>) stationsSnapshot).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<ObservedItemIntel>) shipsSnapshot[0].Gear).Clear());
    }
}
