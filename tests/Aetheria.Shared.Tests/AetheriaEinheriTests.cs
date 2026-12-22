/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Einherjar.BuiltinBrains;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class AetheriaEinheriTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-einheri-");
    private readonly List<CultCache> _caches = new List<CultCache>();

    public void Dispose()
    {
        foreach (var cache in _caches) cache.Dispose();
        _temp.Dispose();
    }

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private (CultCache cache, ItemManager items, Zone zone) CreateZone(
        Action<CultCache> seedCatalog = null,
        Action<GameplaySettings> configureSettings = null,
        GalaxyZone galaxyZone = null)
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
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(1, 0), Shape = new Shape() }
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
            Durability = 1,
            MinimumTemperature = -100,
            MaximumTemperature = 1000,
            OptimalTemperature = 280,
            PlateauWidth = 500,
            Behaviors =
            {
                new InstantWeaponData
                {
                    Count = new PerformanceStat { Min = 1, Max = 1 },
                    Cooldown = new PerformanceStat { Min = 1, Max = 1 },
                    Range = new PerformanceStat { Min = 500, Max = 500 },
                    Velocity = new PerformanceStat { Min = 200, Max = 200 }
                }
            }
        });
        cache.Upsert(new GearData
        {
            Name = "TestDrive",
            Hardpoint = HardpointType.Thruster,
            Shape = new Shape(),
            Durability = 1,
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
        cache.FlushAsync().Wait();

        var settings = TestCatalog.TestSettings(s =>
        {
            s.TargetDetectionInfoThreshold = 0.5f;
            s.ThrustScale = 1f;
            configureSettings?.Invoke(s);
        });
        var ledger = new ProvenanceLedger();
        ledger.Lots[1] = new Lot { Origin = new Attributed(), Quality = 1f };
        var items = new ItemManager(7u, cache, ledger, settings, _ => { });
        var pack = new ZonePack { Radius = 1000f };
        var gz = galaxyZone ?? new GalaxyZone { Name = "Origin", Position = float2.zero };
        var zone = new Zone(items, new PlanetSettings(), pack, gz, null);
        return (cache, items, zone);
    }

    private static EquippableItem MakeEquippable(ItemManager items, CultCache cache, string name)
    {
        var data = cache.GetByName<EquippableItemData>(name);
        return new EquippableItem
        {
            Data = cache.RefOf<ItemData>(data),
            Durability = data.Durability,
            Lot = 1
        };
    }

    private static Ship SpawnShip(CultCache cache, ItemManager items, Zone zone, Faction faction = null, bool equipGun = true, bool equipCargo = false)
    {
        var ship = new Ship(items, zone, MakeEquippable(items, cache, "TestSkiff"), new EntitySettings())
        {
            Faction = faction,
            Name = "Hauler"
        };
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestDrive"), new int2(1, 0)));
        if (equipGun) Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestGun"), new int2(0, 0)));
        if (equipCargo) Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestCargoBay"), new int2(1, 1)));
        zone.Admit(ship, piloted: false);
        return ship;
    }

    [Fact]
    public void SmartObjectOntology_MatchesVerseGrammar()
    {
        var wireNames = new List<string>();
        AetheriaSmartObjects.Ontology.GetAllAffordanceWireNames(wireNames);
        Assert.Equal(8, wireNames.Count);
        Assert.Equal(wireNames.Count, wireNames.Distinct(StringComparer.Ordinal).Count());

        var verbs = AetheriaSmartObjects.ToVerseVerbs();
        Assert.Equal(wireNames.Count, verbs.Length);
        VerseGrammarValidation.ValidateAll(verbs);

        foreach (var verb in verbs)
        {
            Assert.True(EinheriAffordanceId.IsCanonical(verb.Name), $"Verb '{verb.Name}' failed EinheriAffordanceId.");
            VerseGrammarValidation.Validate(verb);
            foreach (var role in verb.Roles)
            {
                Assert.True(EinheriAffordanceId.IsValidRoleName(role.Name), $"Role '{role.Name}' failed EinheriAffordanceId.");
                Assert.NotEqual(VerseGrammarValidation.ActorRole, role.Name);
            }
        }

        Assert.True(AetheriaSmartObjects.Ontology.TryGetAffordanceRoles(AetheriaSmartObjects.DockStation, out var dockRoles));
        Assert.Equal(1, dockRoles.Length);
        Assert.Equal(AetheriaSmartObjects.StationRoleName, dockRoles[0].Name);
    }

    [Fact]
    public void SmartObjectOntology_PlansFacilityUnblockChain()
    {
        var stalledFacility = AetheriaSmartObjects.SnapshotOf(
            FacilityPower.Offline,
            FacilityTooling.Untooled,
            FacilityStall.Unrunnable);

        Span<AffordanceHandle> plan = stackalloc AffordanceHandle[8];
        var ok = AetheriaSmartObjects.Ontology.TryPlanClearEffect(
            stalledFacility,
            SmartObjectWorldEffects.BlocksNavigation,
            EinheriCapabilities.StandardGround,
            default,
            plan,
            out var len);

        Assert.True(ok);
        Assert.Equal(2, len);
        Assert.Equal(AetheriaSmartObjects.RestorePower.ToHandle(), plan[0]);
        Assert.Equal(AetheriaSmartObjects.RetoolFacility.ToHandle(), plan[1]);

        var blockedBay = AetheriaSmartObjects.SnapshotOf(DockingBayState.BlockedByCargo);
        var bayOk = AetheriaSmartObjects.Ontology.TryPlanClearEffect(
            blockedBay,
            SmartObjectWorldEffects.BlocksNavigation,
            EinheriCapabilities.StandardGround,
            default,
            plan,
            out var bayLen);

        Assert.True(bayOk);
        Assert.Equal(1, bayLen);
        Assert.Equal(AetheriaSmartObjects.ClearBayCargo.ToHandle(), plan[0]);
    }

    [Fact]
    public void OrbitalMotionModel_FlagsWormholeJumpAndCloudLos()
    {
        var origin = new GalaxyZone { Name = "Origin", Position = float2.zero };
        var adjacent = new GalaxyZone { Name = "Adjacent", Position = new float2(100f, 0f) };
        var distant = new GalaxyZone { Name = "Distant", Position = new float2(500f, 500f) };
        origin.AdjacentZones.Add(adjacent);

        var (_, items, zone) = CreateZone(galaxyZone: origin);
        var ship = SpawnShip(items.ItemData, items, zone);
        ship.Position = new float3(0f, ship.LayerHeight, 0f);

        var motion = new AetheriaEinheriMotionModel(ship);

        var hopReach = motion.EstimateReachToZone(adjacent);
        Assert.True(hopReach.IsReachable);
        Assert.True(hopReach.UsesDiscontinuousJump);
        Assert.True(hopReach.EstimatedTimeSec > 0f);

        var badHop = motion.EstimateReachToZone(distant);
        Assert.False(badHop.IsReachable);

        var from = new Vector3(0f, ship.LayerHeight, 0f);
        var to = new Vector3(200f, ship.LayerHeight, 0f);
        Assert.True(motion.HasLineOfSight(from, to));

        zone.Vent(new VapourCloud
        {
            Body = new KinematicBody { Position = new float2(100f, 0f) },
            Radius = 30f,
            Opacity = 0.98f,
            Lifetime = 100f
        });

        Assert.False(motion.HasLineOfSight(from, to));
    }

    [Fact]
    public void Adapter_RespectsPilotViewAndCommandSeam()
    {
        var faction = new Faction { Name = "Wardens" };
        var enemyFaction = new Faction { Name = "Raiders" };
        var (cache, items, zone) = CreateZone();

        var observer = SpawnShip(cache, items, zone, faction: faction);
        var sidemate = SpawnShip(cache, items, zone, faction: faction);
        var ownEnemy = SpawnShip(cache, items, zone, faction: enemyFaction);
        var sidemateEnemy = SpawnShip(cache, items, zone, faction: enemyFaction);
        var hiddenEnemy = SpawnShip(cache, items, zone, faction: enemyFaction);

        observer.Position = new float3(0f, observer.LayerHeight, 0f);
        ownEnemy.Position = new float3(150f, ownEnemy.LayerHeight, 0f);
        sidemateEnemy.Position = new float3(-180f, sidemateEnemy.LayerHeight, 0f);
        hiddenEnemy.Position = new float3(0f, hiddenEnemy.LayerHeight, 400f);

        observer.VisibleEntities.Add(ownEnemy);
        observer.VisibleEnemies.Add(ownEnemy);
        sidemate.VisibleEntities.Add(sidemateEnemy);
        sidemate.VisibleEnemies.Add(sidemateEnemy);

        var view = new PilotView(observer, sidemate);
        var adapter = new AetheriaEinheriAdapter(observer, view);

        var obs = adapter.Observe();
        var ownHandle = view.Picture()[0];
        var sideHandle = view.Picture()[1];
        Assert.True(adapter.TryGetContactHandle(ownHandle, out var ownId));
        Assert.True(adapter.TryGetContactHandle(sideHandle, out var sideId));
        Assert.Equal(2, obs.Contacts.Length);

        EinheriContact ownContact = default;
        EinheriContact sideContact = default;
        for (var i = 0; i < obs.Contacts.Length; i++)
        {
            if (obs.Contacts[i].HandleId == ownId) ownContact = obs.Contacts[i];
            if (obs.Contacts[i].HandleId == sideId) sideContact = obs.Contacts[i];
        }

        Assert.True(ownContact.IsVisible);
        Assert.True(ownContact.HasLineOfSight);
        Assert.True(ownContact.CanEngage);
        Assert.False(ownContact.IsBearingOnly);

        Assert.True(sideContact.IsBearingOnly);
        Assert.False(sideContact.CanEngage);
        Assert.False(sideContact.IsVisible);

        observer.Turn = 7f;
        observer.MovementDirection = new float2(9f, 9f);
        observer.Aim = new float3(0f, 1f, 0f);
        observer.SetTarget(TargetRef.None);

        var intent = TacticalIntent.EngageTarget(
            ownId,
            ownContact.AimPosition,
            new Vector3(80f, observer.LayerHeight, 0f),
            desiredRange: items.GameplaySettings.DockingDistance);

        var feedback = adapter.Execute(in intent);
        Assert.Equal(EinheriIntentStatus.InProgress, feedback.Status);

        Assert.Equal(7f, observer.Turn);
        Assert.Equal(new float2(9f, 9f), observer.MovementDirection);
        Assert.Equal(new float3(0f, 1f, 0f), observer.Aim);
        Assert.Equal(TargetRef.None, observer.Target.Value);
        Assert.NotNull(observer.Command.Movement);
        Assert.NotNull(observer.Command.Turn);
        Assert.NotNull(observer.Command.Aim);
        Assert.Equal(new TargetRef(ownEnemy), observer.Command.Designated);

        PilotApplier.Apply(observer);

        Assert.NotEqual(7f, observer.Turn);
        Assert.NotEqual(new float2(9f, 9f), observer.MovementDirection);
        Assert.Equal(ownContact.AimPosition.X, observer.Aim.x);
        Assert.Equal(new TargetRef(ownEnemy), observer.Target.Value);
    }

    [Fact]
    public void GoapBrain_SensesPlansAndIssuesPilotCommands()
    {
        var (cache, items, zone) = CreateZone();
        var dockingDist = items.GameplaySettings.DockingDistance;

        var fromOrbitKey = new CultRecordKey("orbit:from");
        var toOrbitKey = new CultRecordKey("orbit:to");
        cache.Upsert(typeof(OrbitData), new OrbitData(), fromOrbitKey);
        cache.Upsert(typeof(OrbitData), new OrbitData(), toOrbitKey);

        var ironKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));
        var order = new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(fromOrbitKey),
            To = new CultRecordRef<OrbitData>(toOrbitKey),
            Goods = { ironKey }
        };
        var orderKey = HaulOrderData.KeyOf("test");
        cache.Upsert(typeof(HaulOrderData), order, orderKey);
        cache.FlushAsync().Wait();

        // Part 1: Offline+Untooled stalled facility returns Obstructed BlockerHandle -> GoapEinherjarBrain emits restore_power.
        var facilityStation = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), default, new EntitySettings())
        {
            Name = "StalledYard"
        };
        var facilityItem = MakeEquippable(items, cache, "TestRefinery");
        Assert.True(facilityStation.TryEquip(facilityItem, new int2(0, 0)));
        zone.Admit(facilityStation, piloted: false);
        facilityStation.Position = new float3(300f, facilityStation.LayerHeight, 0f);
        var equippedFacility = facilityStation.Equipment.Single(e => ReferenceEquals(e.EquippableItem, facilityItem));
        equippedFacility.Enabled.Value = false;

        var hauler = SpawnShip(cache, items, zone, equipGun: false, equipCargo: true);
        hauler.Position = new float3(0f, hauler.LayerHeight, 0f);
        hauler.VisibleEntities.Add(facilityStation);

        var adapter = new AetheriaEinheriAdapter(hauler);
        var brain = new GoapEinherjarBrain();
        brain.Reset((int)zone.CombatSeed, 1u, 0u);

        var initialObs = adapter.Observe();
        Assert.True(adapter.TryGetHandle(equippedFacility, out var facHandle));

        var blockedFeedback = adapter.Execute(TacticalIntent.MoveTo(
            new Vector3(facilityStation.Position.x, facilityStation.LayerHeight, facilityStation.Position.z),
            targetHandle: facHandle));
        Assert.Equal(EinheriIntentStatus.Blocked, blockedFeedback.Status);
        Assert.Equal(EinheriFailureReason.Obstructed, blockedFeedback.FailureReason);
        Assert.Equal(facHandle, blockedFeedback.BlockerHandle);

        var unblockObs = adapter.Observe();
        var unblockIntent = brain.Decide(in unblockObs);
        Assert.Equal(TacticalIntentKind.InteractObjective, unblockIntent.Kind);
        Assert.Equal(facHandle, unblockIntent.TargetHandle);
        Assert.Equal(AetheriaSmartObjects.RestorePower.ToHandle(), unblockIntent.Affordance);

        // Part 2: Dockable hauler station emits approach movement outside DockingDistance, then CallVerb inside DockingDistance.
        hauler.VisibleEntities.Clear();
        var dockStation = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), fromOrbitKey, new EntitySettings())
        {
            Name = "HaulDepot"
        };
        var dockBay = MakeEquippable(items, cache, "TestDockBay");
        var productBay = MakeEquippable(items, cache, "TestProductBay");
        Assert.True(dockStation.TryEquip(dockBay, new int2(3, 3)));
        Assert.True(dockStation.TryEquip(productBay, new int2(3, 5)));
        zone.Admit(dockStation, piloted: false);
        dockStation.Position = new float3(dockingDist + 120f, dockStation.LayerHeight, 0f);
        Assert.True(dockStation.CargoBays.Last().TryStore(new SimpleCommodity { Data = ironKey, Quantity = 5 }));

        hauler.Haul = new CultRecordRef<HaulOrderData>(orderKey);
        hauler.VisibleEntities.Add(dockStation);

        // Reset adapter feedback & brain so the dockable station is evaluated cleanly.
        var dockAdapter = new AetheriaEinheriAdapter(hauler);
        var dockBrain = new GoapEinherjarBrain();
        dockBrain.Reset((int)zone.CombatSeed, 1u, 0u);

        var farObs = dockAdapter.Observe();
        var farIntent = dockBrain.Decide(in farObs);
        Assert.Equal(TacticalIntentKind.InteractObjective, farIntent.Kind);
        var farFeedback = dockAdapter.Execute(in farIntent);
        Assert.Equal(EinheriIntentStatus.InProgress, farFeedback.Status);
        Assert.NotNull(hauler.Command.Movement);
        Assert.NotNull(hauler.Command.Turn);
        Assert.False(hauler.Command.CallVerb.IsSet());

        PilotApplier.Apply(hauler);

        // Move inside Settings.DockingDistance (read dynamically) and re-decide.
        hauler.Position = new float3(dockStation.Position.x - dockingDist * 0.5f, hauler.LayerHeight, 0f);
        var nearObs = dockAdapter.Observe();
        var nearIntent = dockBrain.Decide(in nearObs);
        Assert.Equal(TacticalIntentKind.InteractObjective, nearIntent.Kind);
        var nearFeedback = dockAdapter.Execute(in nearIntent);
        Assert.Equal(EinheriIntentStatus.Completed, nearFeedback.Status);
        Assert.Equal(fromOrbitKey, hauler.Command.CallVerb);
    }
}
