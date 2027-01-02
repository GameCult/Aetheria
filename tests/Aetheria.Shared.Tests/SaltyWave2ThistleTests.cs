/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Njordr;
using GameCult.Valhalla;
using UniRx;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using float4 = CultMath.float4;
using int2 = CultMath.int2;

// Regression pins for Salty Wave 2 — Thistle (Seed #91337) Findings #2, #3, #5, #6, #7, #8, #9, #10.
public sealed class SaltyWave2ThistleTests : IDisposable
{
    private static string RepoRoot => TestCatalog.FindRepoRoot();

    private readonly TempDirectory _temp = new TempDirectory("aetheria-salty-w2-thistle-");
    private readonly List<CultCache> _caches = new List<CultCache>();

    public void Dispose()
    {
        for (int i = 0; i < _caches.Count; i++)
            _caches[i].Dispose();
        _temp.Dispose();
    }

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private async Task<(CultCache cache, ItemManager items, Zone zone)> CreateTestZoneAsync(
        Action<CultCache> seedCatalog = null,
        Action<GameplaySettings> configureSettings = null,
        ZonePack pack = null,
        GalaxyZone galaxyZone = null,
        Galaxy galaxy = null)
    {
        var catalogPath = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N") + "-catalog.cc");
        var runPath = Path.Combine(_temp.Path, Guid.NewGuid().ToString("N") + "-run.cc");
        var cache = AetheriaStores.Open(catalogPath, runPath: runPath, catalogWritable: true, registry: TestCatalog.Registry());
        _caches.Add(cache);

        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData
        {
            Name = "TestSkiff",
            HullType = HullType.Ship,
            Shape = Solid(4, 4),
            Durability = 100,
            Mass = 100,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(1, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Tool, Position = new int2(2, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Tool, Position = new int2(3, 0), Shape = new Shape() }
            }
        });
        cache.Upsert(new HullData
        {
            Name = "TestDepot",
            HullType = HullType.Station,
            Shape = Solid(8, 8),
            Durability = 1000,
            Mass = 5000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Facility, Position = new int2(0, 0), Shape = Solid(2, 2), Transform = "Fa.1" }
            }
        });
        cache.Upsert(new GearData
        {
            Name = "TestGun",
            Hardpoint = HardpointType.Sensors,
            Shape = new Shape(),
            Durability = 10,
            MinimumTemperature = -100,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 500,
            Behaviors =
            {
                new InstantWeaponData
                {
                    Count = new PerformanceStat { Min = 1, Max = 1 },
                    Cooldown = new PerformanceStat { Min = 0.5f, Max = 0.5f },
                    Range = new PerformanceStat { Min = 500, Max = 500 },
                    Velocity = new PerformanceStat { Min = 200, Max = 200 },
                    Damage = new PerformanceStat { Min = 5, Max = 5 }
                }
            }
        });
        cache.Upsert(new GearData
        {
            Name = "TestSensor",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 10,
            MinimumTemperature = -100,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 500,
            Behaviors =
            {
                new SensorData
                {
                    Sensitivity = new PerformanceStat { Min = 1f, Max = 1f },
                    SensitivityCurve = new BezierCurve { Keys = new[] { new float4(0f, 1f, 0f, 0f), new float4(1f, 1f, 0f, 0f) } },
                    PingBoost = new PerformanceStat { Min = 1f, Max = 1f },
                    PingEnergy = new PerformanceStat { Min = 0f, Max = 0f },
                    PingRange = new PerformanceStat { Min = 300f, Max = 300f },
                    PingCooldown = new PerformanceStat { Min = 4f, Max = 4f }
                }
            }
        });
        cache.Upsert(new GearData
        {
            Name = "TestDrive",
            Hardpoint = HardpointType.Thruster,
            Shape = new Shape(),
            Durability = 10,
            MinimumTemperature = -100,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 500,
            Behaviors =
            {
                new ThrusterData
                {
                    Thrust = new PerformanceStat { Min = 40, Max = 40 }
                }
            }
        });
        cache.Upsert(new GearData
        {
            Name = "TestLimiter",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 10,
            MinimumTemperature = -100,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 500,
            Behaviors =
            {
                new VelocityLimitData
                {
                    TopSpeed = new PerformanceStat { Min = 100f, Max = 100f }
                }
            }
        });
        cache.Upsert(new GearData
        {
            Name = "TestZeroLimiter",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 10,
            MinimumTemperature = -100,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 500,
            Behaviors =
            {
                new VelocityLimitData
                {
                    TopSpeed = new PerformanceStat { Min = 0f, Max = 0f }
                }
            }
        });
        cache.Upsert(new GearData
        {
            Name = "TestRefinery",
            Hardpoint = HardpointType.Facility,
            Shape = Solid(2, 2),
            Durability = 10,
            MinimumTemperature = -100,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 500,
            Behaviors = { new FacilityData() }
        });
        cache.Upsert(new DockingBayData
        {
            Name = "TestDockBay",
            Shape = new Shape(),
            InteriorShape = Solid(4, 4),
            MaxSize = new int2(4, 4),
            Durability = 10
        });
        cache.Upsert(new ProductBayData
        {
            Name = "TestProductBay",
            Shape = new Shape(),
            InteriorShape = Solid(4, 4),
            Durability = 10
        });
        cache.Upsert(new CargoBayData
        {
            Name = "TestCargoBay",
            Shape = new Shape(),
            InteriorShape = Solid(4, 4),
            Durability = 10
        });
        cache.Upsert(new SimpleCommodityData
        {
            Name = "Iron Ore",
            Shape = new Shape(),
            Price = 10,
            MaxStack = 100
        });

        seedCatalog?.Invoke(cache);
        await cache.FlushAsync();

        var settings = TestCatalog.TestSettings(s =>
        {
            s.TargetDetectionInfoThreshold = 0.5f;
            s.TargetInfoDecay = 0.5f;
            s.ThrustScale = 1f;
            configureSettings?.Invoke(s);
        });
        var ledger = new ProvenanceLedger();
        ledger.Lots[1] = new Lot { Origin = new Attributed(), Quality = 1f };
        var items = new ItemManager(7u, cache, ledger, settings, _ => { });
        var zonePack = pack ?? new ZonePack { Radius = 1000f };
        var gz = galaxyZone ?? new GalaxyZone { Name = "Origin", Position = float2.zero };
        var zone = new Zone(items, new PlanetSettings(), zonePack, gz, galaxy);
        return (cache, items, zone);
    }

    private static EquippableItem MakeEquippable(CultCache cache, string name)
    {
        var data = cache.GetByName<EquippableItemData>(name);
        return new EquippableItem
        {
            Data = cache.RefOf<ItemData>(data),
            Durability = data.Durability,
            Lot = 1
        };
    }

    private static Ship SpawnShip(
        CultCache cache,
        ItemManager items,
        Zone zone,
        Faction faction = null,
        bool equipGun = true,
        bool equipCargo = false,
        bool equipSensor = false,
        bool equipLimiter = false,
        bool zeroSpeedLimiter = false,
        bool piloted = false,
        string name = "Ship")
    {
        var ship = new Ship(items, zone, MakeEquippable(cache, "TestSkiff"), new EntitySettings())
        {
            Faction = faction,
            Name = name
        };
        Assert.True(ship.TryEquip(MakeEquippable(cache, "TestDrive"), new int2(1, 0)));
        if (equipGun) Assert.True(ship.TryEquip(MakeEquippable(cache, "TestGun"), new int2(0, 0)));
        if (equipSensor) Assert.True(ship.TryEquip(MakeEquippable(cache, "TestSensor")));
        if (equipCargo) Assert.True(ship.TryEquip(MakeEquippable(cache, "TestCargoBay")));
        if (zeroSpeedLimiter) Assert.True(ship.TryEquip(MakeEquippable(cache, "TestZeroLimiter")));
        else if (equipLimiter) Assert.True(ship.TryEquip(MakeEquippable(cache, "TestLimiter")));
        zone.Admit(ship, piloted: piloted);
        return ship;
    }

    private sealed class TestEinheriSideDriver : IZoneSideDriver
    {
        private readonly Zone _zone;
        private readonly PilotView _view;
        private readonly Func<int, AetheriaEinheriAdapter, EinheriObservation, TacticalIntent> _decide;
        private readonly List<(Ship Ship, AetheriaEinheriAdapter Adapter)> _units = new List<(Ship, AetheriaEinheriAdapter)>();

        public object SideKey { get; }
        public bool IsEmpty => _units.Count == 0;
        public int StepCount { get; private set; }
        public int OnShipRemovedCount { get; private set; }
        public List<EinheriExecutionFeedback> Feedbacks { get; } = new List<EinheriExecutionFeedback>();

        public TestEinheriSideDriver(
            Zone zone,
            object sideKey,
            Ship ship,
            Func<int, AetheriaEinheriAdapter, EinheriObservation, TacticalIntent> decide)
        {
            _zone = zone;
            SideKey = sideKey;
            _decide = decide;
            _view = new PilotView(ship);
            var adapter = new AetheriaEinheriAdapter(ship, _view);
            _units.Add((ship, adapter));
        }

        public void Step(float deltaTime)
        {
            StepCount++;
            for (int i = 0; i < _units.Count; i++)
            {
                var unit = _units[i];
                if (!_zone.Entities.Contains(unit.Ship)) continue;
                var obs = unit.Adapter.Observe();
                var intent = _decide(StepCount, unit.Adapter, obs);
                Feedbacks.Add(unit.Adapter.Execute(in intent));
            }
        }

        // Mirrors AetheriaTacticalHost / AprSurvivalHost / AprWaveMatch drivers verbatim.
        public void OnShipRemoved(Ship ship)
        {
            OnShipRemovedCount++;
            _view.Remove(ship);
            for (int i = _units.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_units[i].Ship, ship))
                {
                    _units[i].Adapter.Dispose();
                    _units.RemoveAt(i);
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // P0 #2: Side-driver Einheri ship survives InteractObjective(DockStation)
    // -------------------------------------------------------------------------
    [Fact]
    public async Task P0_2_SideDriver_EinheriDockStation_PreservesDriverAndContinuesExecuting()
    {
        var fromOrbitKey = new CultRecordKey("orbit:from-depot");
        var toOrbitKey = new CultRecordKey("orbit:to-depot");
        var orderKey = HaulOrderData.KeyOf("side-driver-haul");
        CultRecordKey ironKey = default;

        var pack = new ZonePack
        {
            Radius = 1000f,
            Orbits =
            {
                new CultRecordRef<OrbitData>(fromOrbitKey),
                new CultRecordRef<OrbitData>(toOrbitKey)
            }
        };

        var (cache, items, zone) = await CreateTestZoneAsync(
            seedCatalog: c =>
            {
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(0f, 0f) }, fromOrbitKey);
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(500f, 0f) }, toOrbitKey);
                var ironRef = c.RefOf<ItemData>(c.GetByName<SimpleCommodityData>("Iron Ore"));
                ironKey = ironRef.Key;
                c.Upsert(typeof(HaulOrderData), new HaulOrderData
                {
                    From = new CultRecordRef<OrbitData>(fromOrbitKey),
                    To = new CultRecordRef<OrbitData>(toOrbitKey),
                    Goods = { ironRef }
                }, orderKey);
            },
            pack: pack);

        var fromStation = new OrbitalEntity(items, zone, MakeEquippable(cache, "TestDepot"), fromOrbitKey, new EntitySettings())
        {
            Name = "FromDepot"
        };
        Assert.True(fromStation.TryEquip(MakeEquippable(cache, "TestDockBay"), new int2(3, 3)));
        Assert.True(fromStation.TryEquip(MakeEquippable(cache, "TestProductBay"), new int2(3, 5)));
        zone.Admit(fromStation, piloted: false);
        fromStation.Position = new float3(0f, fromStation.LayerHeight, 0f);
        Assert.True(fromStation.CargoBays.Last().TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ironKey), Quantity = 8 }));

        var faction = new Faction { Name = "Haulers" };
        var hauler = SpawnShip(cache, items, zone, faction: faction, equipGun: false, equipCargo: true, equipSensor: true, piloted: false, name: "SideHauler");
        hauler.Haul = new CultRecordRef<HaulOrderData>(orderKey);
        hauler.Position = new float3(10f, hauler.LayerHeight, 0f);
        hauler.VisibleEntities.Add(fromStation);
        // Seed stale movement before docking to prove Call zeroes stale actuators.
        hauler.Command.Movement = new float2(0.8f, 0.2f);

        int dockEvents = 0;
        int undockEvents = 0;
        hauler.Docked.Subscribe(_ => dockEvents++);
        hauler.Undocked.Subscribe(_ => undockEvents++);

        var driver = new TestEinheriSideDriver(zone, faction, hauler, (step, adapter, obs) =>
        {
            if (step == 1)
            {
                Assert.True(adapter.TryGetHandle(fromStation, out var stHandle));
                return TacticalIntent.InteractObjective(
                    stHandle,
                    new Vector3(fromStation.Position.x, hauler.LayerHeight, fromStation.Position.z),
                    affordance: AetheriaSmartObjects.DockStation.ToHandle(),
                    desiredRange: items.GameplaySettings.DockingDistance);
            }

            return TacticalIntent.MoveTo(new Vector3(500f, hauler.LayerHeight, 0f));
        });

        zone.ReplaceAgentWithDriver(hauler, driver);
        Assert.True(zone.HasSideDriver(hauler));

        // Tick 1: InteractObjective(DockStation) executes HaulRun.Call via PilotApplier.
        zone.Update(SimClock.GameStep);

        Assert.Contains(hauler, zone.Entities);
        Assert.True(zone.HasSideDriver(hauler), "Side driver must remain attached after DockStation haul call.");
        Assert.False(zone.HasMinionAgent(hauler));
        Assert.False(driver.IsEmpty, "Driver must not be emptied/lobotomized by DockStation.");
        Assert.Equal(0, driver.OnShipRemovedCount);
        Assert.Equal(1, dockEvents);
        Assert.Equal(1, undockEvents);
        Assert.Null(hauler.Parent);
        Assert.All(fromStation.DockingBays, b => Assert.Null(b.DockedShip));
        Assert.True(hauler.CargoBays.Sum(b => b.Count(ironKey)) > 0, "Hauler must have loaded cargo during DockStation.");
        Assert.Equal(float2.zero, hauler.MovementDirection);

        // Tick 2: Side driver must continue executing fresh intents on the undocked ship.
        zone.Update(SimClock.GameStep);

        Assert.Equal(2, driver.StepCount);
        Assert.True(zone.HasSideDriver(hauler));
        Assert.Equal(EinheriIntentStatus.InProgress, driver.Feedbacks[1].Status);
        Assert.True(math.length(hauler.MovementDirection) > 0.1f, "Side driver must actively steer/thrust on tick 2.");
    }

    // -------------------------------------------------------------------------
    // P0 #3: Destroyed stations in AetheriaNjordrWorld
    // -------------------------------------------------------------------------
    [Fact]
    public void P0_3_NjordrWorld_DestroyedStation_UpdatesMetricsDominationObligationsAndRetiresStock()
    {
        string dir = Directory.CreateDirectory(Path.Combine(_temp.Path, "njordr-p0-3-" + Guid.NewGuid().ToString("N"))).FullName;
        string composed = AetherDb.ComposeBooted(RepoRoot, dir);
        string runPath = Path.Combine(dir, "run.cc");
        var sides = new[] { new SideSpec("contender", 1), new SideSpec("contender", 1) };
        var fixture = new MatchFixture(0, "demo-terminus", seed: 1, string.Empty, sides, new[] { "s0", "s1" });
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);

        using var world = new AetheriaNjordrWorld(
            RepoRoot,
            composed,
            runPath,
            fixture,
            rootSeed,
            authored: null,
            startingHull: AetheriaNjordrWorld.ReadStartingHullName(RepoRoot),
            matchRules: NjordrMatchRules.DefaultStrategic,
            gateConfig: AetheriaGateConfig.Closed,
            trackEntranceAsActiveZone: true);

        LocalAuthorityGate gate = world.CreateInitialGate();
        var driver = new NjordrTickDriver(world, gate, rootSeed, TickMinutes.OneMinute, NjordrMatchRules.DefaultStrategic);

        int activeIdx = world.ActiveZoneIndex!.Value;
        Zone activeZone = world.Galaxy.Zones[activeIdx].Contents;
        CellKey activeCell = world.AllCells[activeIdx];
        IReadOnlyList<PlaceKey> activePlaces = world.GetPlacesInCell(activeCell);
        Assert.True(activePlaces.Count >= 2, "Expected at least 2 stations in entrance zone.");

        // Pick a side-owned station P in the active entrance zone and a second live station Q in the same zone.
        PlaceKey placeP = activePlaces.First(p => world.IsSideActor(world.GetStationOwner(p)));
        PlaceKey placeQ = activePlaces.First(p => p != placeP);

        OrbitalEntity stationP = world.GetStationEntity(placeP);
        OrbitalEntity stationQ = world.GetStationEntity(placeQ);
        ActorKey ownerP = world.GetStationOwner(placeP);
        int sideP = Enumerable.Range(0, world.SideCount).Single(s => world.GetSideActor(s) == ownerP);
        int rivalSide = 1 - sideP;
        ActorKey rivalActor = world.GetSideActor(rivalSide);
        OfficeKey officeP = AetheriaNjordrWorld.OfficeKeyFor(ownerP, activeCell);

        // Ensure station P holds physical + ledger commodity stock so destruction drops real loot and reduces stock_value.
        SimpleCommodityData stockedItem = world.Cache.GetAll<SimpleCommodityData>()
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .First(c => world.Ledger.TryGetMarketConfig(placeP, world.ToNjordrCommodity(world.Cache.RefOf(c).Key), out _));
        CultRecordKey stockedRecKey = world.Cache.RefOf(stockedItem).Key;
        CommodityKey stockedComm = world.ToNjordrCommodity(stockedRecKey);
        if (world.Ledger.GetStock(placeP, stockedComm) < 10L)
        {
            bool seeded = false;
            foreach (var bay in stationP.CargoBays)
            {
                if (bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(stockedRecKey), Quantity = 10 }))
                {
                    seeded = true;
                    break;
                }
            }
            Assert.True(seeded, "Failed to seed initial commodity stock on station P.");
            world.SyncWarmZoneStock();
        }
        Assert.True(world.Ledger.GetStock(placeP, stockedComm) >= 10L);

        // Post both an unescrowed obligation and an escrowed obligation on P via tick 1 -> executed on tick 2.
        var ckFree = new CommitmentKey(ownerP, "p03-free", 0);
        var ckEscrow = new CommitmentKey(ownerP, "p03-escrow", 0);
        const long escrowReward = 250L;
        long solBeforeEscrow = world.Ledger.GetBalance(activeCell, ownerP, AetheriaNjordrWorld.SolCurrency);

        var postBrain = new SimpleScriptedBrain(facts =>
            facts.Tick == 1 && facts.Office == officeP
                ? new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(officeP, "post-free", 0),
                        ckFree,
                        new PostObligationOrder(placeP, CommitmentKind.Obligation, rivalActor, new FictionalMinutes(50), null, DormancyPolicy.CancelOrDefault, null, null, 0L, 0L, null)),
                    new StrategicOrderDraft(
                        new OrderId(officeP, "post-escrow", 0),
                        ckEscrow,
                        new PostObligationOrder(placeP, CommitmentKind.Obligation, rivalActor, new FictionalMinutes(50), null, DormancyPolicy.SettleFromEscrow, null, stockedComm, 100L, escrowReward, activeCell))
                }
                : Array.Empty<StrategicOrderDraft>());

        var brains = new Dictionary<OfficeKey, IStrategicBrain>();
        for (int s = 0; s < world.SideCount; s++)
        {
            ActorKey act = world.GetSideActor(s);
            for (int c = 0; c < world.ContestedCells.Count; c++)
            {
                OfficeKey off = AetheriaNjordrWorld.OfficeKeyFor(act, world.ContestedCells[c]);
                brains[off] = off == officeP ? (IStrategicBrain)postBrain : PassiveBaselineBrain.Instance;
            }
        }

        driver.Step(brains); // tick 1: admit obligations
        driver.Step(brains); // tick 2: execute obligations (locks escrow and opens both obligations)

        Assert.True(world.Ledger.TryGetEscrow(ckEscrow, out EscrowHold lockedEscrow) && lockedEscrow != null);
        Assert.Equal(solBeforeEscrow - escrowReward, world.Ledger.GetBalance(activeCell, ownerP, AetheriaNjordrWorld.SolCurrency));
        Assert.Contains(world.GetOpenObligations(ownerP), o => o.Key == ckFree);
        Assert.Contains(world.GetOpenObligations(ownerP), o => o.Key == ckEscrow);

        IReadOnlyDictionary<string, double> metricsBefore = world.GetSideMetrics(sideP);
        long qStockBefore = world.Ledger.GetStock(placeQ, stockedComm);

        // Destroy station P in the warm zone.
        stationP.Hull.Durability = 0f;
        stationP.HullDamage.OnNext(1f);

        Assert.False(world.IsStationLive(placeP));

        // 1. Dead station's ledger stock is retired to 0 immediately.
        foreach (SimpleCommodityData sc in world.Cache.GetAll<SimpleCommodityData>())
        {
            CommodityKey ck = world.ToNjordrCommodity(world.Cache.RefOf(sc).Key);
            Assert.Equal(0L, world.Ledger.GetStock(placeP, ck));
        }

        // 2. Metrics immediately exclude the destroyed station (stations_owned & stock_value drop).
        IReadOnlyDictionary<string, double> metricsAfter = world.GetSideMetrics(sideP);
        Assert.Equal(metricsBefore["stations_owned"] - 1.0, metricsAfter["stations_owned"]);
        Assert.True(metricsAfter["stock_value"] < metricsBefore["stock_value"],
            $"Expected stock_value to drop after destroying stocked station P (before={metricsBefore["stock_value"]}, after={metricsAfter["stock_value"]}).");

        // 3. Obligations on P are defaulted (not fulfilled), removed from open obligations, and escrow is refunded.
        IReadOnlyList<CommitmentKey> fulfilled = world.DrainFulfilledObligations();
        Assert.DoesNotContain(ckFree, fulfilled);
        Assert.DoesNotContain(ckEscrow, fulfilled);
        Assert.DoesNotContain(world.GetOpenObligations(ownerP), o => o.IssuingPlace == placeP);
        Assert.False(world.Ledger.TryGetEscrow(ckEscrow, out _));
        Assert.Equal(solBeforeEscrow, world.Ledger.GetBalance(activeCell, ownerP, AetheriaNjordrWorld.SolCurrency));
        Assert.True(gate.TryGetCommitment(ckEscrow, out CommitmentRecord recEscrow));
        Assert.Equal(CommitmentStatus.Defaulted, recEscrow.Status);
        Assert.True(gate.TryGetCommitment(ckFree, out CommitmentRecord recFree));
        Assert.Equal(CommitmentStatus.Defaulted, recFree.Status);

        // 4. Scooping P's dropped FloatingItems into live station Q does NOT duplicate ledger stock (P is 0, Q gets moved units).
        int movedUnits = 0;
        foreach (FloatingItem floating in activeZone.FloatingItems.ToArray())
        {
            if (floating.Item is SimpleCommodity sc && sc.Data.Key.Equals(stockedRecKey) && sc.Quantity > 0)
            {
                int q = sc.Quantity;
                if (stationQ.CargoBays.Any(bay => bay.TryStore(new SimpleCommodity { Data = sc.Data, Quantity = q })))
                {
                    activeZone.FloatingItems.Remove(floating);
                    movedUnits += q;
                }
            }
        }
        Assert.True(movedUnits > 0, "Expected destroyed station P to drop scoopable commodity loot.");
        world.SyncWarmZoneStock();
        Assert.Equal(0L, world.Ledger.GetStock(placeP, stockedComm));
        Assert.Equal(qStockBefore + movedUnits, world.Ledger.GetStock(placeQ, stockedComm));
        Assert.True(world.Ledger.VerifyConservation());
        world.VerifyBayLedgerParity();

        // 5. Destroying a side's capital immediately clears capital_held and prevents dead-capital domination.
        PlaceKey? side0Cap = world.GetSideCapital(0);
        Assert.True(side0Cap.HasValue);
        if (world.IsStationLive(side0Cap.Value))
        {
            Assert.Equal(1.0, world.GetSideMetrics(0)["capital_held"]);
            OrbitalEntity capStation = world.GetStationEntity(side0Cap.Value);
            capStation.Hull.Durability = 0f;
            capStation.HullDamage.OnNext(1f);
        }
        Assert.False(world.IsStationLive(side0Cap.Value));
        Assert.Equal(0.0, world.GetSideMetrics(0)["capital_held"]);
    }

    // -------------------------------------------------------------------------
    // P1 #5: CombatState unarmed -Infinity underflow & coincident-XZ NaN guard
    // -------------------------------------------------------------------------
    [Fact]
    public async Task P1_5_CombatState_UnarmedAndCoincidentXz_ProduceFiniteCommands()
    {
        var (cache, items, zone) = await CreateTestZoneAsync();
        var fA = new Faction { Name = "Alpha" };
        var fB = new Faction { Name = "Beta" };

        // Part A: Unarmed piloted ship provoked into CombatState must not throw or produce NaN.
        var unarmed = SpawnShip(cache, items, zone, faction: fA, equipGun: false, equipSensor: true, piloted: true, name: "Unarmed");
        var hostile = SpawnShip(cache, items, zone, faction: fB, equipGun: true, equipSensor: true, piloted: false, name: "Hostile");
        unarmed.Position = new float3(0f, unarmed.LayerHeight, 0f);
        hostile.Position = new float3(120f, hostile.LayerHeight, 0f);
        unarmed.EntityInfoGathered[hostile] = 1f;
        unarmed.VisibleEntities.Add(hostile);
        unarmed.VisibleEnemies.Add(hostile);
        unarmed.Provoke(hostile);

        for (int i = 0; i < 6; i++)
            zone.Update(SimClock.GameStep);

        Assert.True(float.IsFinite(unarmed.MovementDirection.x) && float.IsFinite(unarmed.MovementDirection.y));
        Assert.True(float.IsFinite(unarmed.Aim.x) && float.IsFinite(unarmed.Aim.y) && float.IsFinite(unarmed.Aim.z));
        Assert.True(float.IsFinite(unarmed.Turn));
        Assert.True(float.IsFinite(unarmed.Position.x) && float.IsFinite(unarmed.Position.z));
        Assert.True(float.IsFinite(unarmed.Velocity.x) && float.IsFinite(unarmed.Velocity.y));

        // Part B: Armed piloted ship directly over a hostile OrbitalEntity (coincident XZ, different Y).
        var attacker = SpawnShip(cache, items, zone, faction: fA, equipGun: true, equipSensor: true, piloted: true, name: "Attacker");
        var orbital = new OrbitalEntity(items, zone, MakeEquippable(cache, "TestDepot"), default, new EntitySettings())
        {
            Faction = fB,
            Name = "HostileStation"
        };
        zone.Admit(orbital, piloted: false);
        orbital.Position = new float3(300f, orbital.LayerHeight, 0f);
        attacker.Position = new float3(300f, attacker.LayerHeight, 0f);
        attacker.Velocity = float2.zero;
        attacker.EntityInfoGathered[orbital] = 1f;
        attacker.VisibleEntities.Add(orbital);
        attacker.VisibleEnemies.Add(orbital);
        attacker.SetIff(orbital, true);

        for (int i = 0; i < 6; i++)
            zone.Update(SimClock.GameStep);

        Assert.True(float.IsFinite(attacker.MovementDirection.x) && float.IsFinite(attacker.MovementDirection.y));
        Assert.True(float.IsFinite(attacker.Aim.x) && float.IsFinite(attacker.Aim.y) && float.IsFinite(attacker.Aim.z));
        Assert.True(float.IsFinite(attacker.Turn));
        Assert.True(float.IsFinite(attacker.Position.x) && float.IsFinite(attacker.Position.z));
        Assert.True(float.IsFinite(attacker.Velocity.x) && float.IsFinite(attacker.Velocity.y));

        // Part C: Agent.Accelerate refuses non-finite target velocities cleanly.
        var agent = zone.Agents.First(a => ReferenceEquals(a.Ship, attacker));
        agent.Accelerate(new float2(float.NaN, float.PositiveInfinity));
        Assert.Equal(float2.zero, attacker.Command.Movement);
    }

    // -------------------------------------------------------------------------
    // P1 #6a: HaulRun.Fly zero-speed 0/0 NaN guard & mid-zone return value
    // -------------------------------------------------------------------------
    [Fact]
    public async Task P1_6_HaulRunFly_ZeroSpeedGuard_AndMidZoneReturnValue()
    {
        var fromOrbitKey = new CultRecordKey("orbit:fly-from");
        var toOrbitKey = new CultRecordKey("orbit:fly-to");
        var orderKey = HaulOrderData.KeyOf("fly-order");
        CultRecordKey ironKey = default;

        var pack = new ZonePack
        {
            Radius = 10000f,
            Orbits =
            {
                new CultRecordRef<OrbitData>(fromOrbitKey),
                new CultRecordRef<OrbitData>(toOrbitKey)
            }
        };

        var (cache, items, zone) = await CreateTestZoneAsync(
            seedCatalog: c =>
            {
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(0f, 0f) }, fromOrbitKey);
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(5000f, 0f) }, toOrbitKey);
                var ironRef = c.RefOf<ItemData>(c.GetByName<SimpleCommodityData>("Iron Ore"));
                ironKey = ironRef.Key;
                c.Upsert(typeof(HaulOrderData), new HaulOrderData
                {
                    From = new CultRecordRef<OrbitData>(fromOrbitKey),
                    To = new CultRecordRef<OrbitData>(toOrbitKey),
                    Goods = { ironRef }
                }, orderKey);
            },
            pack: pack);

        var fromStation = new OrbitalEntity(items, zone, MakeEquippable(cache, "TestDepot"), fromOrbitKey, new EntitySettings())
        {
            Name = "FromStation"
        };
        Assert.True(fromStation.TryEquip(MakeEquippable(cache, "TestDockBay"), new int2(3, 3)));
        Assert.True(fromStation.TryEquip(MakeEquippable(cache, "TestProductBay"), new int2(3, 5)));
        zone.Admit(fromStation, piloted: false);
        Assert.True(fromStation.CargoBays.Last().TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ironKey), Quantity = 10 }));

        var disabledHauler = SpawnShip(cache, items, zone, equipGun: false, equipCargo: true, zeroSpeedLimiter: true, piloted: false, name: "DisabledHauler");
        disabledHauler.Haul = new CultRecordRef<HaulOrderData>(orderKey);
        disabledHauler.Position = new float3(0f, disabledHauler.LayerHeight, 0f); // distance == 0 from FromStation
        Assert.Equal(0f, Agent.TopSpeedOf(disabledHauler));

        var advanced = new HashSet<Zone> { zone };
        double remDisabled = HaulRun.Fly(disabledHauler, 60.0, (Zone)null, advanced);
        Assert.True(double.IsFinite(remDisabled), "HaulRun.Fly must never return NaN on zero-speed hauler.");
        Assert.Equal(60.0, remDisabled);
        Assert.Equal(0, disabledHauler.CargoBays.Sum(b => b.Count(ironKey)));

        // Healthy hauler at 100 m/s flying mid-zone toward FromStation from 5000m away with 10s budget -> must return 0.0.
        var healthyHauler = SpawnShip(cache, items, zone, equipGun: false, equipCargo: true, equipLimiter: true, piloted: false, name: "HealthyHauler");
        healthyHauler.Haul = new CultRecordRef<HaulOrderData>(orderKey);
        float topSpeed = Agent.TopSpeedOf(healthyHauler);
        Assert.Equal(100f, topSpeed);
        healthyHauler.Position = new float3(5000f, healthyHauler.LayerHeight, 0f);

        double remMidZone = HaulRun.Fly(healthyHauler, 10.0, (Zone)null, advanced);
        Assert.Equal(0.0, remMidZone, precision: 6);
        Assert.InRange(healthyHauler.Position.x, 5000f - topSpeed * 10f - 1f, 5000f - topSpeed * 10f + 1f);
    }

    // -------------------------------------------------------------------------
    // P1 #6b: HaulState unmaterialized hop does not oscillate or starve combat
    // -------------------------------------------------------------------------
    [Fact]
    public async Task P1_6_HaulState_UnmaterializedHop_DoesNotOscillateOrStarveCombat()
    {
        var fromOrbitKey = new CultRecordKey("orbit:hop-from");
        var toOrbitKey = new CultRecordKey("orbit:hop-to");
        var orderKey = HaulOrderData.KeyOf("hop-order");
        CultRecordKey ironKey = default;

        var pack0 = new ZonePack { Radius = 1000f, Orbits = { new CultRecordRef<OrbitData>(fromOrbitKey) } };
        var pack2 = new ZonePack { Radius = 1000f, Orbits = { new CultRecordRef<OrbitData>(toOrbitKey) } };
        CultRecordRef<SavedZone> sz0Ref = default, sz1Ref = default, sz2Ref = default;
        var (cache, items, _) = await CreateTestZoneAsync(
            seedCatalog: c =>
            {
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(0f, 0f) }, fromOrbitKey);
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(0f, 0f) }, toOrbitKey);
                var ironRef = c.RefOf<ItemData>(c.GetByName<SimpleCommodityData>("Iron Ore"));
                ironKey = ironRef.Key;
                c.Upsert(typeof(HaulOrderData), new HaulOrderData
                {
                    From = new CultRecordRef<OrbitData>(fromOrbitKey),
                    To = new CultRecordRef<OrbitData>(toOrbitKey),
                    Goods = { ironRef }
                }, orderKey);
                sz0Ref = c.Upsert(new SavedZone { Name = "Zone0", Position = new float2(0f, 0f), AdjacentZones = new[] { 1 }, Factions = Array.Empty<int>(), Owner = -1 });
                sz1Ref = c.Upsert(new SavedZone { Name = "Zone1Unmaterialized", Position = new float2(100f, 0f), AdjacentZones = new[] { 0, 2 }, Factions = Array.Empty<int>(), Owner = -1 });
                sz2Ref = c.Upsert(new SavedZone { Name = "Zone2Dest", Position = new float2(200f, 0f), AdjacentZones = new[] { 1 }, Factions = Array.Empty<int>(), Owner = -1 });
            },
            pack: pack0);

        var savedGame = new SavedGame
        {
            InfluenceScale = 1f,
            Seed = 1u,
            Factions = Array.Empty<CultRecordRef<Faction>>(),
            Relationships = Array.Empty<FactionRelationship>(),
            Zones = new[] { sz0Ref, sz1Ref, sz2Ref },
            DiscoveredZones = new[] { 0, 1, 2 },
            VisitedZones = new[] { 0, 2 },
            HomeZones = new Dictionary<int, int>(),
            BossZones = new Dictionary<int, int>(),
            Entrance = 0,
            Exit = -1,
            CurrentZone = 0
        };
        var galaxy = new Galaxy(cache, savedGame, _ => { });
        var gz0 = galaxy.Zones[0];
        var gz1 = galaxy.Zones[1];
        var gz2 = galaxy.Zones[2];
        var zone0 = new Zone(items, new PlanetSettings(), pack0, gz0, galaxy);
        var zone2 = new Zone(items, new PlanetSettings(), pack2, gz2, galaxy);
        gz0.Contents = zone0;
        gz1.Contents = null; // Intermediate hop is intentionally unmaterialized!
        gz2.Contents = zone2;

        var fHauler = new Faction { Name = "Merchants" };
        var fRaider = new Faction { Name = "Raiders" };
        var hauler = SpawnShip(cache, items, zone0, faction: fHauler, equipGun: true, equipCargo: true, equipSensor: true, piloted: false, name: "HopHauler");
        hauler.Haul = new CultRecordRef<HaulOrderData>(orderKey);
        Assert.True(hauler.CargoBays[0].TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ironKey), Quantity = 5 }));
        // Re-admit piloted so Zone builds a Minion with HaulingTask.
        zone0.Remove(hauler);
        zone0.Admit(hauler, piloted: true);

        float2 gatePos = zone0.WormholeTo(gz1);
        hauler.Position = new float3(gatePos.x, hauler.LayerHeight, gatePos.y);
        hauler.Velocity = float2.zero;

        // Verify waypoint routes through unmaterialized gz1.
        var way = HaulRun.Waypoint(hauler, HaulRun.OrderOf(items, orderKey));
        Assert.NotNull(way);
        Assert.Same(gz1, way.Value.Hop);
        Assert.Null(way.Value.Hop.Contents);

        // Step 15 ticks at the unmaterialized gate: must not issue Jump or oscillate.
        for (int i = 0; i < 15; i++)
        {
            zone0.Update(SimClock.GameStep);
            Assert.False(hauler.WormholeAnimationInProgress);
        }

        // Now provoke with a hostile ship in range: CombatState must NOT be starved!
        var raider = SpawnShip(cache, items, zone0, faction: fRaider, equipGun: false, piloted: false, name: "Raider");
        raider.Position = new float3(gatePos.x + 120f, raider.LayerHeight, gatePos.y);
        hauler.EntityInfoGathered[raider] = 1f;
        hauler.VisibleEntities.Add(raider);
        hauler.VisibleEnemies.Add(raider);
        hauler.Provoke(raider);

        bool engagedAndFiring = false;
        var pilot = zone0.Agents.Single(a => ReferenceEquals(a.Ship, hauler));
        for (int i = 0; i < 15; i++)
        {
            zone0.Update(SimClock.GameStep);
            if (pilot.View.TargetOf(hauler) != null &&
                (hauler.Weapons.Any(w => w.Firing) || math.dot(math.normalize(hauler.Aim), new float3(1f, 0f, 0f)) > 0.5f))
            {
                engagedAndFiring = true;
                break;
            }
        }

        Assert.True(engagedAndFiring, "Hauler at an unmaterialized wormhole hop must enter CombatState when provoked.");
    }

    // -------------------------------------------------------------------------
    // P1 #7a: CombatState UniRx leak fixed on dock/remove
    // -------------------------------------------------------------------------
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CaptureAndCycleMinion(Zone zone, Ship hauler, OrbitalEntity depot, CultRecordKey ironKey)
    {
        var initialMinion = zone.Agents.Single(a => ReferenceEquals(a.Ship, hauler));
        var weak = new WeakReference(initialMinion);

        for (int i = 0; i < 30; i++)
        {
            // Keep depot stocked and hauler emptied so HaulRun.Call executes full dock/undock cycles.
            foreach (var bay in hauler.CargoBays)
                foreach (var stack in bay.Cargo.Keys.ToArray())
                    bay.Remove(stack);
            if (depot.CargoBays.Sum(b => b.Count(ironKey)) == 0)
                depot.CargoBays.Last().TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ironKey), Quantity = 5 });

            Assert.True(HaulRun.Call(hauler, depot));
        }

        return weak;
    }

    [Fact]
    public async Task P1_7_CombatState_DisposedOnDockAndRemove_DoesNotLeakMinions()
    {
        var fromOrbitKey = new CultRecordKey("orbit:leak-from");
        var toOrbitKey = new CultRecordKey("orbit:leak-to");
        var orderKey = HaulOrderData.KeyOf("leak-order");
        CultRecordKey ironKey = default;

        var pack = new ZonePack
        {
            Radius = 1000f,
            Orbits =
            {
                new CultRecordRef<OrbitData>(fromOrbitKey),
                new CultRecordRef<OrbitData>(toOrbitKey)
            }
        };

        var (cache, items, zone) = await CreateTestZoneAsync(
            seedCatalog: c =>
            {
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = float2.zero }, fromOrbitKey);
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(300f, 0f) }, toOrbitKey);
                var ironRef = c.RefOf<ItemData>(c.GetByName<SimpleCommodityData>("Iron Ore"));
                ironKey = ironRef.Key;
                c.Upsert(typeof(HaulOrderData), new HaulOrderData
                {
                    From = new CultRecordRef<OrbitData>(fromOrbitKey),
                    To = new CultRecordRef<OrbitData>(toOrbitKey),
                    Goods = { ironRef }
                }, orderKey);
            },
            pack: pack);

        var depot = new OrbitalEntity(items, zone, MakeEquippable(cache, "TestDepot"), fromOrbitKey, new EntitySettings())
        {
            Name = "LeakDepot"
        };
        Assert.True(depot.TryEquip(MakeEquippable(cache, "TestDockBay"), new int2(3, 3)));
        Assert.True(depot.TryEquip(MakeEquippable(cache, "TestProductBay"), new int2(3, 5)));
        zone.Admit(depot, piloted: false);

        var hauler = SpawnShip(cache, items, zone, equipGun: true, equipCargo: true, piloted: false, name: "ArmedHauler");
        hauler.Haul = new CultRecordRef<HaulOrderData>(orderKey);
        zone.Remove(hauler);
        zone.Admit(hauler, piloted: true);

        WeakReference weakFirstMinion = CaptureAndCycleMinion(zone, hauler, depot, ironKey);

        for (int gc = 0; gc < 5 && weakFirstMinion.IsAlive; gc++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(weakFirstMinion.IsAlive, "Dead Minion / CombatState must be GC-collectible after HaulRun.Call dock/undock cycles.");
    }

    // -------------------------------------------------------------------------
    // P1 #7b: AetheriaEinheriAdapter prunes dead handles while keeping occluded live contacts
    // -------------------------------------------------------------------------
    [Fact]
    public async Task P1_7_EinheriAdapter_PrunesDeadHandles_WhilePreservingLiveOccludedContacts()
    {
        var (cache, items, zone) = await CreateTestZoneAsync();
        var fA = new Faction { Name = "Observers" };
        var fB = new Faction { Name = "Targets" };
        var ironKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));

        var observer = SpawnShip(cache, items, zone, faction: fA, equipGun: false, equipSensor: true, piloted: false, name: "Observer");
        observer.Position = new float3(0f, observer.LayerHeight, 0f);
        zone.Update(SimClock.GameStep);

        using var adapter = new AetheriaEinheriAdapter(observer);

        // Live enemy that becomes occluded (not visible, still in zone.Entities) must keep its stable handle.
        var occluded = SpawnShip(cache, items, zone, faction: fB, equipGun: false, piloted: false, name: "Occluded");
        occluded.Position = new float3(40f, occluded.LayerHeight, 0f);
        observer.VisibleEntities.Add(occluded);
        observer.VisibleEnemies.Add(occluded);
        adapter.Observe();
        var occludedCid = PilotView.Handle(occluded);
        Assert.True(adapter.TryGetContactHandle(occludedCid, out ulong occludedHandle));

        // Hide occluded enemy while keeping it alive in zone.Entities.
        observer.VisibleEntities.Remove(occluded);
        observer.VisibleEnemies.Remove(occluded);

        for (int i = 0; i < 25; i++)
        {
            var transient = SpawnShip(cache, items, zone, faction: fB, equipGun: false, piloted: false, name: $"Transient-{i}");
            transient.Position = new float3(25f, transient.LayerHeight, 0f);
            observer.VisibleEntities.Add(transient);
            observer.VisibleEnemies.Add(transient);

            var loot = zone.Release(new SimpleCommodity { Data = ironKey, Quantity = 1 }, new float2(10f, 0f), float2.zero);
            var mine = new Mine
            {
                Id = new FloatingBodyId((uint)(100 + i)),
                Body = new KinematicBody { Position = new float2(15f, 0f) },
                ArmingDelay = 0f,
                FuseDelay = 1f,
                Lifetime = 100f
            };
            zone.Mines.Add(mine);

            adapter.Observe();
            var transientCid = PilotView.Handle(transient);
            Assert.True(adapter.TryGetContactHandle(transientCid, out ulong tHandle));
            Assert.True(adapter.TryGetHandle(loot, out _));
            Assert.True(adapter.TryGetHandle(mine, out _));
            Assert.Equal(tHandle, adapter.MarkMismatchForSubject(transient));

            // Kill/remove all three transient objects and observe again -> handles must be pruned.
            transient.Hull.Durability = 0f;
            transient.HullDamage.OnNext(1f);
            zone.FloatingItems.Remove(loot);
            zone.Mines.Remove(mine);

            adapter.Observe();
            Assert.False(adapter.TryGetContactHandle(transientCid, out _), "Dead enemy ContactId handle must be pruned.");
            Assert.False(adapter.TryGetHandle(loot, out _), "Removed FloatingItem handle must be pruned.");
            Assert.False(adapter.TryGetHandle(mine, out _), "Removed Mine handle must be pruned.");
        }

        // Occluded live enemy kept its exact original handle across all 25 soak cycles.
        Assert.True(adapter.TryGetContactHandle(occludedCid, out ulong preservedHandle));
        Assert.Equal(occludedHandle, preservedHandle);
    }

    // -------------------------------------------------------------------------
    // P1 #8: AetheriaStrategicHost baseline cache isolation & O(T) incremental polling
    // -------------------------------------------------------------------------
    [Fact]
    public void P1_8_StrategicHost_BaselineIsolation_LinearMidMatchPolling_AndBoundedCache()
    {
        // Build two temp roots with identical caller-supplied CatalogRev="local" but different AetheriaSettingsData.
        string rootA = CreateTempRepoCopy("root-a", mutateSettings: false);
        string rootB = CreateTempRepoCopy("root-b", mutateSettings: true);

        VerseConfig MakeSharedTagConfig(long maxTicks) => new VerseConfig(
            verseId: AetheriaStrategicHost.DefaultVerseId,
            revision: AetheriaStrategicHost.DefaultVerseRev,
            leagueId: AetheriaStrategicHost.DefaultLeagueId,
            codeRev: "w2-test",
            catalogRev: "local", // Deliberately identical unverified caller tag!
            hostClass: HostDeterminismClass.Current(),
            roster: VerseRosterSpec.Symmetric(2, unitsPerSide: 1, roleId: "contender"),
            maxSimSeconds: maxTicks * RegionClock.Span,
            fixedDt: RegionClock.Span,
            cpuBudgetMs: 0.0,
            cpuPolicy: CpuBudgetPolicy.Advisory,
            ontologyDigest: AetheriaStrategicHost.ComputeOntologyDigest(2));

        var fixture = new MatchFixture(
            0,
            "demo-terminus",
            seed: 2,
            string.Empty,
            new[] { new SideSpec("contender", 1), new SideSpec("contender", 1) },
            new[] { "active", "passive" });

        // First measure independent ground-truth passive scores on rootA and rootB.
        double passiveScoreA, passiveScoreB;
        using (var pureA = new AetheriaStrategicHost(rootA, MakeSharedTagConfig(6)))
        {
            pureA.InitializeForFixture(fixture, new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
            for (int t = 1; t <= 4; t++) pureA.Step(RegionClock.Span);
            passiveScoreA = pureA.ReadMetrics(0)["economic_power_score"];
        }
        using (var pureB = new AetheriaStrategicHost(rootB, MakeSharedTagConfig(6)))
        {
            pureB.InitializeForFixture(fixture, new IStrategicBrain[] { PassiveBaselineBrain.Instance, PassiveBaselineBrain.Instance });
            for (int t = 1; t <= 4; t++) pureB.Step(RegionClock.Span);
            passiveScoreB = pureB.ReadMetrics(0)["economic_power_score"];
        }

        // Now run active hosts with identical CatalogRev="local" and Seed=2 on rootA and rootB, polling EVERY tick.
        QuartermasterConfig qmCfgA = AetheriaStrategicHost.CreateCatalogQuartermasterConfig(rootA);
        QuartermasterConfig qmCfgB = AetheriaStrategicHost.CreateCatalogQuartermasterConfig(rootB);

        using var hostA = new AetheriaStrategicHost(rootA, MakeSharedTagConfig(6));
        using var hostB = new AetheriaStrategicHost(rootB, MakeSharedTagConfig(6));
        hostA.InitializeForFixture(fixture, new IStrategicBrain[] { new QuartermasterBrain(qmCfgA), PassiveBaselineBrain.Instance });
        hostB.InitializeForFixture(fixture, new IStrategicBrain[] { new QuartermasterBrain(qmCfgB), PassiveBaselineBrain.Instance });

        double hostABaselineAt4 = 0.0;
        double hostBBaselineAt4 = 0.0;
        for (int t = 1; t <= 6; t++)
        {
            hostA.Step(RegionClock.Span);
            hostB.Step(RegionClock.Span);
            var mA = hostA.ReadMetrics(0);
            var mB = hostB.ReadMetrics(0);
            _ = hostA.GetPlacements();
            _ = hostB.GetPlacements();
            if (t == 4)
            {
                hostABaselineAt4 = mA["passive_baseline_score"];
                hostBBaselineAt4 = mB["passive_baseline_score"];
            }
        }

        // No cross-host poisoning: substrates produce distinct passive scores and each host gets its own substrate's baseline.
        Assert.NotEqual(passiveScoreA, passiveScoreB);
        Assert.Equal(passiveScoreA, hostABaselineAt4, precision: 9);
        Assert.Equal(passiveScoreB, hostBBaselineAt4, precision: 9);

        // O(T) incremental polling: polling every tick 1..6 executes at most 6 baseline ticks (NOT 1+2+3+4+5+6 = 21!).
        Assert.InRange(hostA.PassiveBaselineTicksExecuted, 1L, 6L);
        Assert.InRange(hostB.PassiveBaselineTicksExecuted, 1L, 6L);

        // Cache stays bounded.
        Assert.InRange(AetheriaStrategicHost.PassiveBaselineCacheCount, 1, 256);
    }

    private string CreateTempRepoCopy(string name, bool mutateSettings)
    {
        string dst = Directory.CreateDirectory(Path.Combine(_temp.Path, name + "-" + Guid.NewGuid().ToString("N"))).FullName;
        string dstGameData = Directory.CreateDirectory(Path.Combine(dst, "GameData")).FullName;
        string dstCatalog = Path.Combine(dstGameData, "Aetheria.cc");
        File.Copy(Path.Combine(RepoRoot, "GameData", "Aetheria.cc"), dstCatalog);

        string srcMods = Path.Combine(RepoRoot, "GameData", "Mods");
        if (Directory.Exists(srcMods))
        {
            CopyDirectory(srcMods, Path.Combine(dstGameData, "Mods"));
        }

        if (mutateSettings)
        {
            using var cache = AetheriaStores.Open(dstCatalog, catalogWritable: true, kindlessStation: _ => { });
            var settings = AetheriaSettingsData.Load(cache);
            settings.ZoneSettings.BeltProbability = 0.05f;
            cache.Upsert(settings, AetheriaSettingsData.SingletonKey);

            // Mutate faction InfluenceDistance so territory_ratio & treasury (and therefore passive economic_power_score) diverge cleanly.
            foreach (var faction in cache.GetAll<Faction>().ToArray())
            {
                var key = cache.RefOf(faction).Key;
                faction.InfluenceDistance = Math.Max(1, faction.InfluenceDistance + 2);
                cache.Upsert(faction, key);
            }
            cache.FlushAsync().GetAwaiter().GetResult();
        }

        return dst;
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)));
        foreach (string sub in Directory.GetDirectories(sourceDir))
            CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
    }

    // -------------------------------------------------------------------------
    // P2 #9: ZoneGenerator runaway-expansion cap, zero-seed, and empty-belt guards
    // -------------------------------------------------------------------------
    [Fact]
    public void P2_9_ZoneGenerator_ZeroSeedEmptyBeltAndPathologicalExpansion_AreSafe()
    {
        // 1. Zero-seed guard never passes 0 to CultMath.Random.
        Assert.Equal(1u, ZoneGenerator.NonZeroSeed(0u));
        Assert.Equal(42u, ZoneGenerator.NonZeroSeed(42u));

        // 2. Pathological zero-floor + 100%-binary settings terminate cleanly (no live-LINQ OOM / infinite recursion).
        var pathological = new ZoneGenerationSettings
        {
            SatellitePasses = 2,
            SatelliteCreationMassFloor = 0f,
            SatelliteCreationProbability = 1f,
            BinaryCreationProbability = 1f,
            RosetteProbability = 0f,
            MassFloor = 0f,
            GasGiantMass = 5000f,
            BeltMassCeiling = 10f,
            BeltProbability = 0f,
            AsteroidBeltWidth = new ExponentialCurve { Constant = 40f }
        };
        var planetSettings = new PlanetSettings
        {
            BodyRadius = new ExponentialCurve { Constant = 10f },
            WellStrength = new ExponentialCurve { Constant = 50f },
            RocheLimit = new ExponentialCurve { Constant = 15f },
            LightRadius = new ExponentialCurve { Constant = 1000f }
        };
        var rng = new CultMath.Random(7u);
        var generated = ZoneGenerator.GenerateEntities(pathological, planetSettings, ref rng, 10000f, 5000f, float2.zero, float.PositiveInfinity);
        Assert.NotEmpty(generated);
        Assert.True(generated.Length < 4096, $"Expected bounded entity count, got {generated.Length}.");

        // 3. Empty-belt curves (< 1 rock) clamp to >= 1 rock in TrojanRocks & LaneRocks and construct valid AsteroidBelts.
        var tinyBeltSettings = new ZoneGenerationSettings
        {
            TrojanCount = new ExponentialCurve { Constant = 0.2f },
            TrojanHalfWidth = 0.05f,
            TrojanArc = 0.1f,
            AsteroidCount = new ExponentialCurve { Constant = 0.3f },
            AsteroidRotationSpeed = new ExponentialLerp { Minimum = 1f, Maximum = 1f, Exponent = 1f }
        };
        var trojanRng = new CultMath.Random(13u);
        var trojanRocks = ZoneGenerator.TrojanRocks(tinyBeltSettings, ref trojanRng, 400f, 0f);
        Assert.True(trojanRocks.Length >= 2);
        var trojanBelt = new AsteroidBelt(new AsteroidBeltData { Asteroids = trojanRocks, RidesRail = true });
        Assert.True(AsteroidBelt.Extent(trojanBelt.Data, 400f) >= 400f);

        var laneRng = new CultMath.Random(17u);
        var laneRocks = ZoneGenerator.LaneRocks(tinyBeltSettings, ref laneRng, 100f, 400f, 20f, 200f, 600f);
        Assert.True(laneRocks.Length >= 1);
        var laneBelt = new AsteroidBelt(new AsteroidBeltData { Asteroids = laneRocks });
        Assert.True(AsteroidBelt.Extent(laneBelt.Data, 400f) >= 400f);
    }

    // -------------------------------------------------------------------------
    // P2 #10: SimClock +Infinity, PatrolOrbitsState empty/rebind, & non-livingZone affordance parity
    // -------------------------------------------------------------------------
    [Fact]
    public async Task P2_10_SimClock_PatrolOrbits_AndNonLivingZoneAffordanceParity()
    {
        // 1. SimClock refuses +Infinity / NaN on both parameters instead of hanging in Advance().
        Assert.Equal("stepsPerRealSecond", Assert.Throws<ArgumentOutOfRangeException>(() => new SimClock(SimClock.GameStep, float.PositiveInfinity)).ParamName);
        Assert.Equal("step", Assert.Throws<ArgumentOutOfRangeException>(() => new SimClock(float.PositiveInfinity, 30f)).ParamName);
        Assert.Equal("stepsPerRealSecond", Assert.Throws<ArgumentOutOfRangeException>(() => new SimClock(SimClock.GameStep, float.NaN)).ParamName);
        Assert.Equal("step", Assert.Throws<ArgumentOutOfRangeException>(() => new SimClock(float.NaN, 30f)).ParamName);

        // 2. PatrolOrbitsState in an orbitless zone does not throw IndexOutOfRangeException.
        var (emptyCache, emptyItems, emptyZone) = await CreateTestZoneAsync(pack: new ZonePack { Radius = 1000f });
        Assert.Empty(emptyZone.Orbits);
        var orbitlessShip = SpawnShip(emptyCache, emptyItems, emptyZone, equipGun: false, piloted: true, name: "Orbitless");
        for (int i = 0; i < 5; i++)
            emptyZone.Update(SimClock.GameStep);
        Assert.Contains(orbitlessShip, emptyZone.Entities);

        // 3. PatrolOrbitsState survives shrinking circuit via Flight.SetBaseline without IndexOutOfRangeException.
        var o0 = new CultRecordKey("orbit:p0");
        var o1 = new CultRecordKey("orbit:p1");
        var o2 = new CultRecordKey("orbit:p2");
        var o3 = new CultRecordKey("orbit:p3");
        var patrolPack = new ZonePack
        {
            Radius = 1000f,
            Orbits =
            {
                new CultRecordRef<OrbitData>(o0),
                new CultRecordRef<OrbitData>(o1),
                new CultRecordRef<OrbitData>(o2),
                new CultRecordRef<OrbitData>(o3)
            }
        };
        var (pCache, pItems, pZone) = await CreateTestZoneAsync(
            seedCatalog: c =>
            {
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(100f, 0f) }, o0);
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(200f, 0f) }, o1);
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(300f, 0f) }, o2);
                c.Upsert(typeof(OrbitData), new OrbitData { FixedPosition = new float2(400f, 0f) }, o3);
            },
            pack: patrolPack);

        var patroller = SpawnShip(pCache, pItems, pZone, equipGun: false, piloted: true, name: "Patroller");
        var patrolFlight = pZone.FlightOf(patroller);
        Assert.NotNull(patrolFlight);
        // Move ship onto each waypoint and step to advance _currentTargetIndex to 3.
        var patrolState = new PatrolOrbitsState(pZone.Agents.Single(a => ReferenceEquals(a.Ship, patroller)))
        {
            Task = new PatrolOrbitsTask { Circuit = new[] { o0, o1, o2, o3 } }
        };
        patrolState.NextTarget();
        patrolState.NextTarget();
        patrolState.NextTarget();
        Assert.Equal(o3, patrolState.CurrentTarget);
        // Shrink circuit to length 1: index must reset cleanly instead of throwing IndexOutOfRangeException.
        patrolState.Task = new PatrolOrbitsTask { Circuit = new[] { o0 } };
        Assert.Equal(o0, patrolState.CurrentTarget);

        // Also test live Flight.SetBaseline rebind to a 1-orbit circuit and an empty circuit.
        Assert.True(patrolFlight.SetBaseline(patroller, new PatrolOrbitsTask { Circuit = new[] { o0 } }));
        for (int i = 0; i < 4; i++) pZone.Update(SimClock.GameStep);
        Assert.True(patrolFlight.SetBaseline(patroller, new PatrolOrbitsTask { Circuit = Array.Empty<CultRecordKey>() }));
        for (int i = 0; i < 4; i++) pZone.Update(SimClock.GameStep);

        // 4. Non-livingZone EstimateAffordance matches Execute on unsupported facility & station verbs.
        var (eCache, eItems, eZone) = await CreateTestZoneAsync();
        var station = new OrbitalEntity(eItems, eZone, MakeEquippable(eCache, "TestDepot"), default, new EntitySettings())
        {
            Name = "NonLivingYard"
        };
        var facItem = MakeEquippable(eCache, "TestRefinery");
        var dockBayItem = MakeEquippable(eCache, "TestDockBay");
        Assert.True(station.TryEquip(facItem, new int2(0, 0)));
        Assert.True(station.TryEquip(dockBayItem, new int2(3, 3)));
        eZone.Admit(station, piloted: false);
        station.Position = new float3(30f, station.LayerHeight, 0f);
        var equippedFac = station.Equipment.Single(e => ReferenceEquals(e.EquippableItem, facItem));
        equippedFac.Enabled.Value = false; // Offline facility -> ontology says RestorePower is executable, adapter says Unsupported!

        var ironRef2 = eCache.RefOf<ItemData>(eCache.GetByName<SimpleCommodityData>("Iron Ore"));
        Assert.True(station.DockingBays[0].TryStore(new SimpleCommodity { Data = ironRef2, Quantity = 1 })); // BlockedByCargo -> ontology says ClearBayCargo!

        var probe = SpawnShip(eCache, eItems, eZone, equipGun: false, equipSensor: true, piloted: false, name: "Probe");
        probe.Position = new float3(0f, probe.LayerHeight, 0f);
        probe.VisibleEntities.Add(station);

        using var adapter = new AetheriaEinheriAdapter(probe, livingZone: false);
        adapter.Observe();
        Assert.True(adapter.TryGetHandle(equippedFac, out ulong facHandle));
        Assert.True(adapter.TryGetHandle(station, out ulong stHandle));

        var restoreIntent = TacticalIntent.InteractObjective(
            facHandle,
            new Vector3(station.Position.x, probe.LayerHeight, station.Position.z),
            affordance: AetheriaSmartObjects.RestorePower.ToHandle());
        var restoreEst = adapter.EstimateAffordance(in restoreIntent);
        var restoreExec = adapter.Execute(in restoreIntent);
        Assert.False(restoreEst.IsExecutable);
        Assert.Equal(EinheriFailureReason.UnsupportedCapability, restoreEst.Reason);
        Assert.Equal(EinheriIntentStatus.Unsupported, restoreExec.Status);
        Assert.Equal(EinheriFailureReason.UnsupportedCapability, restoreExec.FailureReason);

        var clearBayIntent = TacticalIntent.InteractObjective(
            stHandle,
            new Vector3(station.Position.x, probe.LayerHeight, station.Position.z),
            affordance: AetheriaSmartObjects.ClearBayCargo.ToHandle());
        var clearEst = adapter.EstimateAffordance(in clearBayIntent);
        var clearExec = adapter.Execute(in clearBayIntent);
        Assert.False(clearEst.IsExecutable);
        Assert.Equal(EinheriFailureReason.UnsupportedCapability, clearEst.Reason);
        Assert.Equal(EinheriIntentStatus.Unsupported, clearExec.Status);
        Assert.Equal(EinheriFailureReason.UnsupportedCapability, clearExec.FailureReason);
    }

    private sealed class SimpleScriptedBrain : IStrategicBrain
    {
        private readonly Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> _decide;
        public string BrainKind => "salty-w2-scripted";
        public SimpleScriptedBrain(Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> decide) => _decide = decide;
        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts) => _decide(facts);
    }
}
