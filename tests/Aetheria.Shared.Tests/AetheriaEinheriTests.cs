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
            Name = "TestSensor",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 1,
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
            s.TargetInfoDecay = 0.5f;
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

    private static Ship SpawnShip(CultCache cache, ItemManager items, Zone zone, Faction faction = null, bool equipGun = true, bool equipCargo = false, bool equipSensor = false)
    {
        var ship = new Ship(items, zone, MakeEquippable(items, cache, "TestSkiff"), new EntitySettings())
        {
            Faction = faction,
            Name = "Hauler"
        };
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestDrive"), new int2(1, 0)));
        if (equipGun) Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestGun"), new int2(0, 0)));
        if (equipCargo) Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestCargoBay"), new int2(1, 1)));
        if (equipSensor) Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestSensor")));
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

        // RetoolFacility must NOT clear Inputs, Room, or Barren stalls, nor run while Offline (kills P5_RetoolWithoutOnline).
        foreach (var nonUnrunnable in new[] { FacilityStall.Inputs, FacilityStall.Room, FacilityStall.Barren })
        {
            var snap = AetheriaSmartObjects.SnapshotOf(FacilityPower.Online, FacilityTooling.Untooled, nonUnrunnable);
            var cleared = AetheriaSmartObjects.Ontology.TryPlanClearEffect(
                snap,
                SmartObjectWorldEffects.BlocksNavigation,
                EinheriCapabilities.StandardGround,
                default,
                plan,
                out var nonUnrunnableLen);
            for (var i = 0; i < (cleared ? nonUnrunnableLen : 0); i++)
                Assert.NotEqual(AetheriaSmartObjects.RetoolFacility.ToHandle(), plan[i]);
        }

        Assert.False(AetheriaSmartObjects.Ontology.CanExecute(
            stalledFacility,
            AetheriaSmartObjects.RetoolFacility,
            EinheriCapabilities.StandardGround,
            default,
            out var retoolReason));
        Assert.Equal(EinheriFailureReason.PreconditionNotMet, retoolReason);
    }

    [Fact]
    public void OrbitalMotionModel_FlagsWormholeJumpAndCloudLos()
    {
        var origin = new GalaxyZone { Name = "Origin", Position = float2.zero };
        var adjacent = new GalaxyZone { Name = "Adjacent", Position = new float2(100f, 0f) };
        var uninstantiated = new GalaxyZone { Name = "Uninstantiated", Position = new float2(0f, 100f) };
        var distant = new GalaxyZone { Name = "Distant", Position = new float2(500f, 500f) };
        origin.AdjacentZones.Add(adjacent);
        origin.AdjacentZones.Add(uninstantiated);

        var (cache, items, zone) = CreateZone(galaxyZone: origin);
        adjacent.Contents = new Zone(items, new PlanetSettings(), new ZonePack { Radius = 1000f }, adjacent, null);
        var ship = SpawnShip(cache, items, zone);
        ship.Position = new float3(0f, ship.LayerHeight, 0f);

        var motion = new AetheriaEinheriMotionModel(ship);

        var hopReach = motion.EstimateReachToZone(adjacent);
        Assert.True(hopReach.IsReachable);
        Assert.True(hopReach.UsesDiscontinuousJump);
        Assert.True(hopReach.EstimatedTimeSec > 0f);

        Assert.False(motion.EstimateReachToZone(uninstantiated).IsReachable);

        var badHop = motion.EstimateReachToZone(distant);
        Assert.False(badHop.IsReachable);

        // Moving to a gate whose target GalaxyZone.Contents is null must block with PreconditionNotMet, never Completed.
        Assert.True(AetheriaEinheriMotionModel.TryGetWormholePosition(zone, uninstantiated, out var badGatePos, items.GameplaySettings.WormholeDistanceRatio));
        ship.Position = new float3(badGatePos.x, ship.LayerHeight, badGatePos.y);
        var jumpAdapter = new AetheriaEinheriAdapter(ship);
        var nullJumpFb = jumpAdapter.Execute(TacticalIntent.MoveTo(new Vector3(badGatePos.x, ship.LayerHeight, badGatePos.y)));
        Assert.Equal(EinheriIntentStatus.Blocked, nullJumpFb.Status);
        Assert.Equal(EinheriFailureReason.PreconditionNotMet, nullJumpFb.FailureReason);
        Assert.Null(ship.Command.JumpVerb);
        ship.Position = new float3(0f, ship.LayerHeight, 0f);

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
        var aimLen = math.length(observer.Aim);
        Assert.InRange(aimLen, 0.999f, 1.001f);
        var expectedDir = math.normalize(new float3(ownContact.AimPosition.X, ownContact.AimPosition.Y, ownContact.AimPosition.Z) - observer.Position);
        Assert.True(math.dot(expectedDir, observer.Aim) > 0.999f);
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

        // Unimplemented affordance returns Unsupported (never Accepted), breaking any infinite replan loop.
        var unblockFeedback = adapter.Execute(in unblockIntent);
        Assert.Equal(EinheriIntentStatus.Unsupported, unblockFeedback.Status);
        Assert.Equal(EinheriFailureReason.UnsupportedCapability, unblockFeedback.FailureReason);
        Assert.True(unblockFeedback.IsTerminal);

        var postUnblockObs = adapter.Observe();
        var postUnblockIntent = brain.Decide(in postUnblockObs);
        Assert.False(postUnblockIntent.Kind == TacticalIntentKind.InteractObjective && postUnblockIntent.TargetHandle == facHandle);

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

        hauler.VisibleEntities.Add(dockStation);

        // Without a HaulOrderData, HaulRun.CanCall is false so docking inside range returns Blocked/PreconditionNotMet (kills P4_BypassHaulRunCanCall).
        var savedHaulerPos = hauler.Position;
        hauler.Position = new float3(dockStation.Position.x - dockingDist * 0.5f, hauler.LayerHeight, 0f);
        var noOrderAdapter = new AetheriaEinheriAdapter(hauler);
        noOrderAdapter.Observe();
        Assert.True(noOrderAdapter.TryGetHandle(dockStation, out var dockHandle));
        var noOrderDockFb = noOrderAdapter.Execute(TacticalIntent.InteractObjective(
            dockHandle,
            new Vector3(dockStation.Position.x, dockStation.LayerHeight, dockStation.Position.z),
            affordance: AetheriaSmartObjects.DockStation.ToHandle(),
            desiredRange: dockingDist));
        Assert.Equal(EinheriIntentStatus.Blocked, noOrderDockFb.Status);
        Assert.Equal(EinheriFailureReason.PreconditionNotMet, noOrderDockFb.FailureReason);
        Assert.False(hauler.Command.CallVerb.IsSet());
        hauler.Position = savedHaulerPos;

        hauler.Haul = new CultRecordRef<HaulOrderData>(orderKey);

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

    [Fact]
    public void Adapter_GatesMinesBySensorAndObscurationAndChecksWeaponActiveAndShield()
    {
        var (cache, items, zone) = CreateZone();
        var ship = SpawnShip(cache, items, zone, equipGun: true, equipSensor: true);
        ship.Position = new float3(0f, ship.LayerHeight, 0f);

        // Tick once so Equipment items settle Online.Value = true.
        zone.Update(SimClock.GameStep);

        var adapter = new AetheriaEinheriAdapter(ship);

        // Unshielded ship reports ShieldOrArmorRatio = 0f.
        var baseObs = adapter.Observe();
        Assert.Equal(0f, baseObs.Self.ShieldOrArmorRatio);
        Assert.True(baseObs.Self.CanFire);
        Assert.True(baseObs.Self.MaxWeaponRange > 0f);

        // Disabled-but-online weapon is neither advertised as fireable nor pulled.
        var gunEquipped = ship.Weapons.Single().Item;
        Assert.True(gunEquipped.Online.Value);
        gunEquipped.Enabled.Value = false;
        Assert.False(gunEquipped.Active.Value);

        var enemy = SpawnShip(cache, items, zone, faction: new Faction { Name = "Raiders" }, equipGun: false);
        enemy.Position = new float3(100f, enemy.LayerHeight, 0f);
        ship.VisibleEntities.Add(enemy);
        ship.VisibleEnemies.Add(enemy);

        var disabledWeaponObs = adapter.Observe();
        Assert.False(disabledWeaponObs.Self.CanFire);
        Assert.Equal(0f, disabledWeaponObs.Self.MaxWeaponRange);
        Assert.True(adapter.TryGetContactHandle(adapter.View.Picture()[0], out var enemyHandle));
        adapter.Execute(TacticalIntent.EngageTarget(enemyHandle, new Vector3(100f, enemy.LayerHeight, 0f), new Vector3(60f, ship.LayerHeight, 0f)));
        Assert.False(ship.Command.Pulls(ship.Weapons.Single()));
        adapter.Execute(TacticalIntent.RawOverride(new EinheriRawInput(Vector3.UnitX, primaryFire: 1f)));
        Assert.False(ship.Command.Pulls(ship.Weapons.Single()));

        // Mine detection is sensor + LOS gated: close unobstructed mine is detected; far mine behind 0.99 VapourCloud is hidden;
        // clear-LOS mine beyond passive sensor range is also hidden (isolates PassiveInfo gating, kills M_S2_MineDropsLosAndSensor).
        var visibleMine = new Mine
        {
            Id = new FloatingBodyId(1),
            Body = new KinematicBody { Position = new float2(15f, 0f) },
            ArmingDelay = 0f,
            FuseDelay = 1f,
            Lifetime = 100f
        };
        var obscuredMine = new Mine
        {
            Id = new FloatingBodyId(2),
            Body = new KinematicBody { Position = new float2(3000f, 0f) },
            ArmingDelay = 0f,
            FuseDelay = 1f,
            Lifetime = 100f
        };
        var outOfRangeMine = new Mine
        {
            Id = new FloatingBodyId(3),
            Body = new KinematicBody { Position = new float2(0f, 100f) },
            ArmingDelay = 0f,
            FuseDelay = 1f,
            Lifetime = 100f
        };
        zone.Lay(visibleMine);
        zone.Lay(obscuredMine);
        zone.Lay(outOfRangeMine);
        zone.Vent(new VapourCloud
        {
            Body = new KinematicBody { Position = new float2(1500f, 0f) },
            Radius = 500f,
            Opacity = 0.99f,
            Lifetime = 100f
        });

        var floaterY = items.GameplaySettings.FloaterLayerHeight;
        Assert.True(adapter.MotionModel.HasLineOfSight(
            new Vector3(ship.Position.x, ship.LayerHeight, ship.Position.z),
            new Vector3(outOfRangeMine.Body.Position.x, floaterY, outOfRangeMine.Body.Position.y)));
        Assert.True(ship.PassiveInfo(outOfRangeMine.Body.Position, 10f) <= items.GameplaySettings.TargetDetectionInfoThreshold);

        var mineObs = adapter.Observe();
        var mines = new List<EinheriContact>();
        for (var i = 0; i < mineObs.Contacts.Length; i++)
            if (mineObs.Contacts[i].Kind == EinheriContactKind.OrdnanceThreat)
                mines.Add(mineObs.Contacts[i]);

        Assert.Single(mines);
        Assert.Equal(15f, mines[0].Position.X);
    }

    [Fact]
    public void DockStation_BlocksWhenOrderSetButHaulRunCanCallIsFalse()
    {
        var (cache, items, zone) = CreateZone();
        var dockingDist = items.GameplaySettings.DockingDistance;

        var fromOrbitKey = new CultRecordKey("orbit:from-empty");
        var toOrbitKey = new CultRecordKey("orbit:to-empty");
        cache.Upsert(typeof(OrbitData), new OrbitData(), fromOrbitKey);
        cache.Upsert(typeof(OrbitData), new OrbitData(), toOrbitKey);

        var ironKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));
        var order = new HaulOrderData
        {
            From = new CultRecordRef<OrbitData>(fromOrbitKey),
            To = new CultRecordRef<OrbitData>(toOrbitKey),
            Goods = { ironKey }
        };
        var orderKey = HaulOrderData.KeyOf("test-cancall-false");
        cache.Upsert(typeof(HaulOrderData), order, orderKey);
        cache.FlushAsync().Wait();

        var emptyStation = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), fromOrbitKey, new EntitySettings())
        {
            Name = "EmptyDepot"
        };
        Assert.True(emptyStation.TryEquip(MakeEquippable(items, cache, "TestDockBay"), new int2(3, 3)));
        Assert.True(emptyStation.TryEquip(MakeEquippable(items, cache, "TestProductBay"), new int2(3, 5)));
        zone.Admit(emptyStation, piloted: false);
        emptyStation.Position = new float3(dockingDist + 120f, emptyStation.LayerHeight, 0f);

        var hauler = SpawnShip(cache, items, zone, equipGun: false, equipCargo: true);
        hauler.Haul = new CultRecordRef<HaulOrderData>(orderKey);
        hauler.Position = new float3(emptyStation.Position.x - dockingDist * 0.5f, hauler.LayerHeight, 0f);
        hauler.VisibleEntities.Add(emptyStation);

        var loadedOrder = HaulRun.OrderOf(items, hauler.Haul.Key);
        Assert.NotNull(loadedOrder);
        Assert.False(HaulRun.CanCall(hauler, emptyStation, loadedOrder));

        var adapter = new AetheriaEinheriAdapter(hauler);
        adapter.Observe();
        Assert.True(adapter.TryGetHandle(emptyStation, out var stationHandle));

        var feedback = adapter.Execute(TacticalIntent.InteractObjective(
            stationHandle,
            new Vector3(emptyStation.Position.x, emptyStation.LayerHeight, emptyStation.Position.z),
            affordance: AetheriaSmartObjects.DockStation.ToHandle(),
            desiredRange: dockingDist));

        Assert.Equal(EinheriIntentStatus.Blocked, feedback.Status);
        Assert.Equal(EinheriFailureReason.PreconditionNotMet, feedback.FailureReason);
        Assert.False(hauler.Command.CallVerb.IsSet());
    }

    [Fact]
    public void Adapter_WritesNormalizedAimAndClearsTractorOnNonLootIntents()
    {
        var faction = new Faction { Name = "Wardens" };
        var enemyFaction = new Faction { Name = "Raiders" };
        var (cache, items, zone) = CreateZone();

        var ship = SpawnShip(cache, items, zone, faction: faction);
        var sidemate = SpawnShip(cache, items, zone, faction: faction);
        var ownEnemy = SpawnShip(cache, items, zone, faction: enemyFaction);
        var sideEnemy = SpawnShip(cache, items, zone, faction: enemyFaction);

        ship.Position = new float3(0f, ship.LayerHeight, 0f);
        ownEnemy.Position = new float3(120f, ownEnemy.LayerHeight, 90f);
        sideEnemy.Position = new float3(-200f, sideEnemy.LayerHeight, 0f);

        ship.VisibleEntities.Add(ownEnemy);
        ship.VisibleEnemies.Add(ownEnemy);
        sidemate.VisibleEntities.Add(sideEnemy);
        sidemate.VisibleEnemies.Add(sideEnemy);

        var view = new PilotView(ship, sidemate);
        using var adapter = new AetheriaEinheriAdapter(ship, view);
        var obs = adapter.Observe();
        var picture = view.Picture();
        Assert.True(adapter.TryGetContactHandle(picture[0], out var ownHandle));
        Assert.True(adapter.TryGetContactHandle(picture[1], out var sideHandle));

        // ExecuteCombat writes normalized direction vector to Command.Aim and clears Tractor.
        ship.Command.Tractor = 1f;
        var combatFb = adapter.Execute(TacticalIntent.EngageTarget(
            ownHandle,
            new Vector3(ownEnemy.Position.x, ownEnemy.LayerHeight, ownEnemy.Position.z),
            new Vector3(50f, ship.LayerHeight, 0f)));
        Assert.Equal(EinheriIntentStatus.InProgress, combatFb.Status);
        Assert.Equal(0f, ship.Command.Tractor);
        Assert.NotNull(ship.Command.Aim);
        Assert.InRange(math.length(ship.Command.Aim.Value), 0.999f, 1.001f);
        var expectedCombatDir = math.normalize(ownEnemy.Position - ship.Position);
        Assert.True(math.dot(expectedCombatDir, ship.Command.Aim.Value) > 0.999f);

        // Zero-distance ExecuteCombat preserves existing Command.Aim (never writes NaN/zero).
        var sentinelAim = new float3(0f, 0f, 1f);
        ship.Command.Aim = sentinelAim;
        ship.Position = ownEnemy.Position;
        adapter.Execute(TacticalIntent.EngageTarget(
            ownHandle,
            new Vector3(ownEnemy.Position.x, ownEnemy.LayerHeight, ownEnemy.Position.z),
            new Vector3(ownEnemy.Position.x, ship.LayerHeight, ownEnemy.Position.z)));
        Assert.Equal(sentinelAim, ship.Command.Aim);
        ship.Position = new float3(0f, ship.LayerHeight, 0f);

        // ExecuteCombat clears Tractor even when track == null (sidemate-only contact).
        ship.Command.Tractor = 1f;
        var sideFb = adapter.Execute(TacticalIntent.EngageTarget(sideHandle, new Vector3(-200f, ship.LayerHeight, 0f), Vector3.Zero));
        Assert.Equal(EinheriIntentStatus.Blocked, sideFb.Status);
        Assert.Equal(0f, ship.Command.Tractor);

        // ApplyRawOverride normalizes AimDirection, guards zero-length, and clears Tractor.
        ship.Command.Tractor = 1f;
        adapter.Execute(TacticalIntent.RawOverride(new EinheriRawInput(Vector3.Zero, new Vector3(3f, 0f, 4f), hasAimDirection: true)));
        Assert.Equal(0f, ship.Command.Tractor);
        Assert.InRange(math.length(ship.Command.Aim.Value), 0.999f, 1.001f);
        Assert.True(math.dot(new float3(0.6f, 0f, 0.8f), ship.Command.Aim.Value) > 0.999f);

        var prevAim = ship.Command.Aim.Value;
        ship.Command.Tractor = 1f;
        adapter.Execute(TacticalIntent.RawOverride(new EinheriRawInput(Vector3.Zero, Vector3.Zero, hasAimDirection: true)));
        Assert.Equal(0f, ship.Command.Tractor);
        Assert.Equal(prevAim, ship.Command.Aim.Value);

        // Non-loot intents clear Tractor = 0f.
        ship.Command.Tractor = 1f;
        adapter.Execute(TacticalIntent.Hold());
        Assert.Equal(0f, ship.Command.Tractor);

        ship.Command.Tractor = 1f;
        adapter.Execute(TacticalIntent.MoveTo(new Vector3(25f, ship.LayerHeight, 0f)));
        Assert.Equal(0f, ship.Command.Tractor);

        ship.Command.Tractor = 1f;
        adapter.Execute(TacticalIntent.RetreatAndRepair(new Vector3(-25f, ship.LayerHeight, 0f)));
        Assert.Equal(0f, ship.Command.Tractor);

        ship.Command.Tractor = 1f;
        adapter.Execute(TacticalIntent.InteractObjective(ownHandle, Vector3.Zero));
        Assert.Equal(0f, ship.Command.Tractor);
    }

    [Fact]
    public void ExecuteLoot_UsesTractorAndPlanarAimAndCompletesOnlyViaExactGrabEvent()
    {
        var (cache, items, zone) = CreateZone(seedCatalog: c =>
        {
            c.Upsert(new GearData
            {
                Name = "TestTractor",
                Hardpoint = HardpointType.Tool,
                Shape = new Shape(),
                Durability = 10,
                MinimumTemperature = -100,
                MaximumTemperature = 1000,
                OptimalTemperature = 280,
                PlateauWidth = 500,
                Behaviors =
                {
                    new PickupData
                    {
                        Range = new PerformanceStat { Min = 100f, Max = 100f },
                        BeamRadius = new PerformanceStat { Min = 20f, Max = 20f },
                        GrabPower = new PerformanceStat { Min = 0.5f, Max = 0.5f },
                        ExtendTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        EnvelopTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        PullTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        SpinRate = new PerformanceStat { Min = 30f, Max = 30f }
                    }
                }
            });
        });

        var oreKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));

        // Missing Pickup or cargo space -> Blocked(PreconditionNotMet, isTerminal: true) and Tractor = 0f.
        var noPickupShip = SpawnShip(cache, items, zone, equipGun: false, equipCargo: true, equipSensor: true);
        noPickupShip.Position = new float3(0f, noPickupShip.LayerHeight, 0f);
        var oreNoPickup = zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(5f, 0f), float2.zero);
        zone.Update(SimClock.GameStep);
        using (var noPickupAdapter = new AetheriaEinheriAdapter(noPickupShip))
        {
            noPickupAdapter.Observe();
            Assert.True(noPickupAdapter.TryGetHandle(oreNoPickup, out var h));
            noPickupShip.Command.Tractor = 1f;
            var fb = noPickupAdapter.Execute(TacticalIntent.LootNearest(preferredHandle: h));
            Assert.Equal(EinheriIntentStatus.Blocked, fb.Status);
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, fb.FailureReason);
            Assert.True(fb.IsTerminal);
            Assert.Equal(0f, noPickupShip.Command.Tractor);
        }

        // Ship with Pickup + CargoBay + Sensor.
        var ship = new Ship(items, zone, MakeEquippable(items, cache, "TestSkiff"), new EntitySettings()) { Name = "Looter" };
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestDrive"), new int2(1, 0)));
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestCargoBay"), new int2(1, 1)));
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestSensor")));
        var tractorItem = MakeEquippable(items, cache, "TestTractor");
        Assert.True(ship.TryEquip(tractorItem));
        zone.Admit(ship, piloted: false);
        ship.Position = new float3(0f, ship.LayerHeight, 0f);
        ship.Direction = new float2(0f, 1f);
        zone.Update(SimClock.GameStep);

        // Disabled Pickup -> Blocked(PreconditionNotMet).
        var pickupEquipped = ship.GetBehaviors<Pickup>().Single().Item;
        pickupEquipped.Enabled.Value = false;
        using (var disabledAdapter = new AetheriaEinheriAdapter(ship))
        {
            disabledAdapter.Observe();
            Assert.True(disabledAdapter.TryGetHandle(oreNoPickup, out var h));
            var fb = disabledAdapter.Execute(TacticalIntent.LootNearest(preferredHandle: h));
            Assert.Equal(EinheriIntentStatus.Blocked, fb.Status);
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, fb.FailureReason);
        }
        pickupEquipped.Enabled.Value = true;

        // No cargo space -> Blocked(PreconditionNotMet).
        var fullShip = new Ship(items, zone, MakeEquippable(items, cache, "TestSkiff"), new EntitySettings()) { Name = "NoCargo" };
        Assert.True(fullShip.TryEquip(MakeEquippable(items, cache, "TestDrive"), new int2(1, 0)));
        Assert.True(fullShip.TryEquip(MakeEquippable(items, cache, "TestSensor")));
        Assert.True(fullShip.TryEquip(MakeEquippable(items, cache, "TestTractor")));
        zone.Admit(fullShip, piloted: false);
        zone.Update(SimClock.GameStep);
        using (var noCargoAdapter = new AetheriaEinheriAdapter(fullShip))
        {
            noCargoAdapter.Observe();
            Assert.True(noCargoAdapter.TryGetHandle(oreNoPickup, out var h));
            var fb = noCargoAdapter.Execute(TacticalIntent.LootNearest(preferredHandle: h));
            Assert.Equal(EinheriIntentStatus.Blocked, fb.Status);
            Assert.Equal(EinheriFailureReason.PreconditionNotMet, fb.FailureReason);
        }

        // Co-located floating item falls back to ship forward vector (never float3.zero) and stays InProgress within ArrivalTolerance.
        using (var adapter = new AetheriaEinheriAdapter(ship))
        {
            ship.Position = new float3(oreNoPickup.Body.Position.x, ship.LayerHeight, oreNoPickup.Body.Position.y);
            ship.Direction = new float2(0f, 1f);
            adapter.Observe();
            Assert.True(adapter.TryGetHandle(oreNoPickup, out var h));
            var fb = adapter.Execute(TacticalIntent.LootNearest(preferredHandle: h));
            Assert.Equal(EinheriIntentStatus.InProgress, fb.Status);
            Assert.Equal(1f, ship.Command.Tractor);
            Assert.Equal(new float3(0f, 0f, 1f), ship.Command.Aim);

            // Wrong FloatingBodyId Grab(Completed) does not complete the loot.
            ship.Capabilities.PublishGrab(new GrabEvent(new FloatingBodyId(999999u), GrabPhase.Completed, float3.zero, 0f));
            var stillFb = adapter.Execute(TacticalIntent.LootNearest(preferredHandle: h));
            Assert.Equal(EinheriIntentStatus.InProgress, stillFb.Status);

            // If removed from zone without Grab(Completed), returns Blocked(InvalidTarget) and Tractor = 0f.
            zone.FloatingItems.Remove(oreNoPickup);
            var missingFb = adapter.Execute(TacticalIntent.LootNearest(preferredHandle: h));
            Assert.Equal(EinheriIntentStatus.Blocked, missingFb.Status);
            Assert.Equal(EinheriFailureReason.InvalidTarget, missingFb.FailureReason);
            Assert.Equal(0f, ship.Command.Tractor);
        }

        // Full Pickup + Grab(Completed) flow on a fresh floating item 8m away (inside ArrivalTolerance=10m).
        ship.Position = new float3(0f, ship.LayerHeight, 0f);
        var ore = zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 2 }, new float2(8f, 0f), float2.zero);
        using var lootAdapter = new AetheriaEinheriAdapter(ship);
        lootAdapter.Observe();
        Assert.True(lootAdapter.TryGetHandle(ore, out var oreHandle));

        var startFb = lootAdapter.Execute(TacticalIntent.LootNearest(preferredHandle: oreHandle));
        Assert.Equal(EinheriIntentStatus.InProgress, startFb.Status);
        Assert.Equal(1f, ship.Command.Tractor);
        Assert.NotNull(ship.Command.Aim);
        Assert.Equal(0f, ship.Command.Aim.Value.y);
        Assert.True(math.dot(new float3(1f, 0f, 0f), ship.Command.Aim.Value) > 0.999f);

        // Step zone until Pickup completes Grab(Completed).
        for (var tick = 0; tick < 15 && zone.FloatingItems.Contains(ore); tick++)
        {
            lootAdapter.Observe();
            var tickFb = lootAdapter.Execute(TacticalIntent.LootNearest(preferredHandle: oreHandle));
            if (tickFb.Status == EinheriIntentStatus.Completed) break;
            zone.Update(SimClock.GameStep);
        }

        Assert.False(zone.FloatingItems.Contains(ore));
        // Even after Observe() no longer includes ore in _targets, ExecuteLoot completes once via Grab(Completed).
        lootAdapter.Observe();
        var doneFb = lootAdapter.Execute(TacticalIntent.LootNearest(preferredHandle: oreHandle));
        Assert.Equal(EinheriIntentStatus.Completed, doneFb.Status);
        Assert.Equal(0f, ship.Command.Tractor);

        // Dispose unsubscribes _grabSub so later Grab(Completed) events are ignored.
        var ore2 = zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(20f, 0f), float2.zero);
        lootAdapter.Observe();
        Assert.True(lootAdapter.TryGetHandle(ore2, out var ore2Handle));
        Assert.Equal(EinheriIntentStatus.InProgress, lootAdapter.Execute(TacticalIntent.LootNearest(preferredHandle: ore2Handle)).Status);
        lootAdapter.Dispose();
        ship.Capabilities.PublishGrab(new GrabEvent(ore2.Id, GrabPhase.Completed, float3.zero, 0f));
        zone.FloatingItems.Remove(ore2);
        var postDisposeFb = lootAdapter.Execute(TacticalIntent.LootNearest(preferredHandle: ore2Handle));
        Assert.Equal(EinheriIntentStatus.Blocked, postDisposeFb.Status);
        Assert.Equal(EinheriFailureReason.InvalidTarget, postDisposeFb.FailureReason);
    }

    [Fact]
    public void Observe_GatesFloatingItemsByK9LosPassiveInfoAndCoLocatedGuard()
    {
        // Shipped catalog probe: Longinus with first Sensors-hardpoint sensor detects loot at >= 400m (K9 sig=50f -> ~475m).
        using (var shippedCache = TestCatalog.OpenReadOnly())
        {
            var longinus = RestoredHullsTests.BuildThrustedShip(shippedCache, "Longinus", HardpointType.Sensors);
            Assert.True(longinus.GetBehaviors<Sensor>().Any());
            var oreKey = shippedCache.RefOf<ItemData>(shippedCache.GetAll<SimpleCommodityData>().First());
            var nearLoot = longinus.Zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(400f, 0f), float2.zero);
            var farLoot = longinus.Zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(600f, 0f), float2.zero);

            using var longinusAdapter = new AetheriaEinheriAdapter(longinus);
            var obs = longinusAdapter.Observe();
            Assert.True(longinusAdapter.TryGetHandle(nearLoot, out var nearHandle));
            Assert.False(longinusAdapter.TryGetHandle(farLoot, out _));

            var nearContact = FindContact(obs.Contacts, nearHandle);
            Assert.Equal(EinheriContactKind.LootDrop, nearContact.Kind);
            Assert.True(nearContact.IsVisible);
            Assert.True(nearContact.HasLineOfSight);
        }

        // Synthetic zone: co-located dist==0 NaN guard, VapourCloud LOS gating, and handleless ExecuteLoot gating.
        var (cache, items, zone) = CreateZone();
        var ship = SpawnShip(cache, items, zone, equipGun: false, equipCargo: true, equipSensor: true);
        ship.Position = new float3(0f, ship.LayerHeight, 0f);
        var ironKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));

        var colocated = zone.Release(new SimpleCommodity { Data = ironKey, Quantity = 1 }, new float2(0f, 0f), float2.zero);
        var obscured = zone.Release(new SimpleCommodity { Data = ironKey, Quantity = 1 }, new float2(120f, 0f), float2.zero);
        var outOfRange = zone.Release(new SimpleCommodity { Data = ironKey, Quantity = 1 }, new float2(0f, 500f), float2.zero);
        zone.Vent(new VapourCloud
        {
            Body = new KinematicBody { Position = new float2(60f, 0f) },
            Radius = 20f,
            Opacity = 0.99f,
            Lifetime = 100f
        });
        zone.Update(SimClock.GameStep);

        using var adapter = new AetheriaEinheriAdapter(ship);
        var synthObs = adapter.Observe();
        var lootContacts = new List<EinheriContact>();
        for (var i = 0; i < synthObs.Contacts.Length; i++)
            if (synthObs.Contacts[i].Kind == EinheriContactKind.LootDrop)
                lootContacts.Add(synthObs.Contacts[i]);

        Assert.Single(lootContacts);
        Assert.True(adapter.TryGetHandle(colocated, out var colocatedHandle));
        Assert.Equal(colocatedHandle, lootContacts[0].HandleId);
        Assert.True(lootContacts[0].HasLineOfSight);
        Assert.False(adapter.TryGetHandle(obscured, out _));
        Assert.False(adapter.TryGetHandle(outOfRange, out _));

        // Handleless LootNearest ignores undetected (obscured/out-of-range) loot when colocated is gone.
        zone.FloatingItems.Remove(colocated);
        adapter.Observe();
        var noneFb = adapter.Execute(TacticalIntent.LootNearest());
        Assert.Equal(EinheriIntentStatus.Blocked, noneFb.Status);
        Assert.Equal(EinheriFailureReason.InvalidTarget, noneFb.FailureReason);
    }

    [Fact]
    public void Observe_EmitsHostileOrbitalEntityOnceAsStructureAndGuardsCombatWithSees()
    {
        var faction = new Faction { Name = "Wardens" };
        var enemyFaction = new Faction { Name = "Raiders" };
        var (cache, items, zone) = CreateZone();

        var observer = SpawnShip(cache, items, zone, faction: faction);
        var sidemate = SpawnShip(cache, items, zone, faction: faction);
        observer.Position = new float3(0f, observer.LayerHeight, 0f);
        sidemate.Position = new float3(50f, sidemate.LayerHeight, 0f);

        var ownHostileStation = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), default, new EntitySettings())
        {
            Name = "EnemyFort",
            Faction = enemyFaction
        };
        Assert.True(ownHostileStation.TryEquip(MakeEquippable(items, cache, "TestDockBay"), new int2(3, 3)));
        Assert.True(ownHostileStation.TryEquip(MakeEquippable(items, cache, "TestRefinery"), new int2(0, 0)));
        zone.Admit(ownHostileStation, piloted: false);
        ownHostileStation.Position = new float3(250f, ownHostileStation.LayerHeight, 0f);

        var sideHostileStation = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), default, new EntitySettings())
        {
            Name = "SideFort",
            Faction = enemyFaction
        };
        zone.Admit(sideHostileStation, piloted: false);
        sideHostileStation.Position = new float3(-300f, sideHostileStation.LayerHeight, 0f);

        observer.VisibleEntities.Add(ownHostileStation);
        observer.VisibleEnemies.Add(ownHostileStation);
        sidemate.VisibleEntities.Add(sideHostileStation);
        sidemate.VisibleEnemies.Add(sideHostileStation);

        var view = new PilotView(observer, sidemate);
        using var adapter = new AetheriaEinheriAdapter(observer, view);
        var obs = adapter.Observe();

        Assert.Equal(2, obs.Contacts.Length);
        var ownHandle = view.Picture()[0];
        var sideHandle = view.Picture()[1];
        Assert.True(adapter.TryGetContactHandle(ownHandle, out var ownId));
        Assert.True(adapter.TryGetContactHandle(sideHandle, out var sideId));

        var ownContact = FindContact(obs.Contacts, ownId);
        Assert.Equal(EinheriContactKind.Structure, ownContact.Kind);
        Assert.False(ownContact.SmartObject.HasArchetype);
        Assert.True(ownContact.CanEngage);

        var sideContact = FindContact(obs.Contacts, sideId);
        Assert.Equal(EinheriContactKind.Structure, sideContact.Kind);
        Assert.False(sideContact.SmartObject.HasArchetype);
        Assert.True(sideContact.IsBearingOnly);
        Assert.True(float.IsPositiveInfinity(sideContact.PositionUncertaintyM));

        // MoveTo allows approaching a hostile OrbitalEntity (never blocked by SmartObject BlocksNavigation).
        var approachFb = adapter.Execute(TacticalIntent.MoveTo(ownContact.Position, targetHandle: ownId));
        Assert.Equal(EinheriIntentStatus.InProgress, approachFb.Status);

        // If the station ceases to be hostile (removed from VisibleEnemies while kept in VisibleEntities),
        // ExecuteCombat rejects it via _view.Sees even before the next Observe().
        observer.VisibleEnemies.Remove(ownHostileStation);
        var combatNeutralFb = adapter.Execute(TacticalIntent.AttackStructure(ownId, ownContact.Position, ownContact.Position));
        Assert.Equal(EinheriIntentStatus.Blocked, combatNeutralFb.Status);
        Assert.Equal(EinheriFailureReason.InvalidTarget, combatNeutralFb.FailureReason);
        Assert.True(combatNeutralFb.IsTerminal);
    }

    [Fact]
    public void Adapter_ProvidesZonePressureOverrideMatchSeedClassifyLootAndReusableBuffer()
    {
        var (cache, items, zone) = CreateZone(seedCatalog: c =>
        {
            c.Upsert(new SimpleCommodityData { Name = "Ammo", Shape = new Shape(), MaxStack = 100 });
            c.Upsert(new SimpleCommodityData { Name = "Missiles", Shape = new Shape(), MaxStack = 50 });
            c.Upsert(new SimpleCommodityData { Name = "Mines", Shape = new Shape(), MaxStack = 20 });
            c.Upsert(new CompoundCommodityData { Name = "Alloy", Shape = new Shape(), MaxStack = 20 });
            c.Upsert(new ConsumableItemData
            {
                Name = "CoolantFlush",
                Shape = new Shape(),
                Behaviors = { new VapourDumpData() }
            });
            c.Upsert(new ConsumableItemData
            {
                Name = "send it",
                Shape = new Shape(),
                Behaviors = { new ThrusterData { Thrust = new PerformanceStat { Min = 10f, Max = 10f } } }
            });
            c.Upsert(new WeaponItemData
            {
                Name = "TestCannon",
                Hardpoint = HardpointType.Sensors,
                Shape = new Shape(),
                Durability = 10,
                MinimumTemperature = -100,
                MaximumTemperature = 1000,
                OptimalTemperature = 280,
                PlateauWidth = 500
            });
        });

        var ship = SpawnShip(cache, items, zone, equipGun: false, equipSensor: true);
        // Outside zone.Pack.Radius (1000f) to prove BuildZonePressure ignores Pack.Radius.
        ship.Position = new float3(5000f, ship.LayerHeight, 0f);

        using var defaultAdapter = new AetheriaEinheriAdapter(ship);
        var defaultObs = defaultAdapter.Observe();
        Assert.Equal(EinheriZonePressure.None, defaultObs.Zone);
        Assert.Equal(unchecked((int)zone.CombatSeed), defaultObs.Tick.MatchSeed);

        var customPressure = new EinheriZonePressure(true, Vector3.Zero, 400f, -50f, 0.8f, -Vector3.UnitX);
        using var overrideAdapter = new AetheriaEinheriAdapter(ship, zonePressureProvider: () => customPressure, matchSeedOverride: 98765);
        var overrideObs = overrideAdapter.Observe();
        Assert.Equal(customPressure, overrideObs.Zone);
        Assert.Equal(98765, overrideObs.Tick.MatchSeed);

        // Reset ship to origin, step once so equipped sensors activate, and test all ClassifyLoot branches + reusable _contactBuffer shrink.
        ship.Position = new float3(0f, ship.LayerHeight, 0f);
        zone.Update(SimClock.GameStep);
        var fAmmo = zone.Release(new SimpleCommodity { Data = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Ammo")), Quantity = 1 }, float2.zero, float2.zero);
        var fMissiles = zone.Release(new SimpleCommodity { Data = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Missiles")), Quantity = 1 }, float2.zero, float2.zero);
        var fMines = zone.Release(new SimpleCommodity { Data = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Mines")), Quantity = 1 }, float2.zero, float2.zero);
        var fOre = zone.Release(new SimpleCommodity { Data = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore")), Quantity = 1 }, float2.zero, float2.zero);
        var fCompound = zone.Release(new CompoundCommodity { Data = cache.RefOf<ItemData>(cache.GetByName<CompoundCommodityData>("Alloy")), Quantity = 1, Lot = 1 }, float2.zero, float2.zero);
        var fRepair = zone.Release(new ConsumableItem { Data = cache.RefOf<ItemData>(cache.GetByName<ConsumableItemData>("CoolantFlush")), Lot = 1 }, float2.zero, float2.zero);
        var fSendIt = zone.Release(new ConsumableItem { Data = cache.RefOf<ItemData>(cache.GetByName<ConsumableItemData>("send it")), Lot = 1 }, float2.zero, float2.zero);
        var fWeapon = zone.Release(new EquippableItem { Data = cache.RefOf<ItemData>(cache.GetByName<WeaponItemData>("TestCannon")), Durability = 10, Lot = 1 }, float2.zero, float2.zero);
        var fHull = zone.Release(new EquippableItem { Data = cache.RefOf<ItemData>(cache.GetByName<HullData>("TestSkiff")), Durability = 100, Lot = 1 }, float2.zero, float2.zero);
        var fModule = zone.Release(new EquippableItem { Data = cache.RefOf<ItemData>(cache.GetByName<GearData>("TestDrive")), Durability = 1, Lot = 1 }, float2.zero, float2.zero);
        var fUnset = zone.Release(new SimpleCommodity { Quantity = 1 }, float2.zero, float2.zero);
        var fMissingData = zone.Release(new SimpleCommodity { Data = new CultRecordRef<ItemData>(new CultRecordKey("missing:item")), Quantity = 1 }, float2.zero, float2.zero);

        var lootObs = defaultAdapter.Observe();
        Assert.Equal(12, lootObs.Contacts.Length);
        Assert.Equal(EinheriLootFilter.AmmoOrEnergy, FindLootCategory(defaultAdapter, lootObs.Contacts, fAmmo));
        Assert.Equal(EinheriLootFilter.AmmoOrEnergy, FindLootCategory(defaultAdapter, lootObs.Contacts, fMissiles));
        Assert.Equal(EinheriLootFilter.AmmoOrEnergy, FindLootCategory(defaultAdapter, lootObs.Contacts, fMines));
        Assert.Equal(EinheriLootFilter.Salvage, FindLootCategory(defaultAdapter, lootObs.Contacts, fOre));
        Assert.Equal(EinheriLootFilter.Salvage, FindLootCategory(defaultAdapter, lootObs.Contacts, fCompound));
        Assert.Equal(EinheriLootFilter.Repair, FindLootCategory(defaultAdapter, lootObs.Contacts, fRepair));
        Assert.Equal(EinheriLootFilter.Module, FindLootCategory(defaultAdapter, lootObs.Contacts, fSendIt));
        Assert.Equal(EinheriLootFilter.Weapon, FindLootCategory(defaultAdapter, lootObs.Contacts, fWeapon));
        Assert.Equal(EinheriLootFilter.ChassisOrHull, FindLootCategory(defaultAdapter, lootObs.Contacts, fHull));
        Assert.Equal(EinheriLootFilter.Module, FindLootCategory(defaultAdapter, lootObs.Contacts, fModule));
        Assert.Equal(EinheriLootFilter.Salvage, FindLootCategory(defaultAdapter, lootObs.Contacts, fUnset));
        Assert.Equal(EinheriLootFilter.Salvage, FindLootCategory(defaultAdapter, lootObs.Contacts, fMissingData));

        // Shrink contacts and confirm reusable _contactBuffer emits exact Span length without stale entries.
        zone.FloatingItems.Clear();
        zone.FloatingItems.Add(fAmmo);
        var shrunkObs = defaultAdapter.Observe();
        Assert.Single(shrunkObs.Contacts.ToArray());
    }

    [Fact]
    public void Zone_RebindSideObserveRemoveAndSideDriversPreserveSingleApply()
    {
        var (cache, items, zone) = CreateZone();
        var factionA = new Faction
        {
            Name = "Alpha",
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Detection,
                Combatant = new RoleDoctrine { RangeExponent = 1f, MinHitProbability = 0.25f }
            }
        };
        var factionB = new Faction
        {
            Name = "Beta",
            Doctrine = new FactionDoctrine
            {
                EngageOn = EngageOn.Identified,
                Combatant = new RoleDoctrine { RangeExponent = 2f, MinHitProbability = 0.75f }
            }
        };

        var orbitKey = new CultRecordKey("orbit:rebind-test");
        zone.Orbits[orbitKey] = new Orbit(new OrbitData { Distance = 200f });
        var pilotedShip = new Ship(items, zone, MakeEquippable(items, cache, "TestSkiff"), new EntitySettings()) { Faction = factionA, Name = "PilotA" };
        Assert.True(pilotedShip.TryEquip(MakeEquippable(items, cache, "TestDrive"), new int2(1, 0)));
        var customTask = new PatrolOrbitsTask { Circuit = new[] { orbitKey } };
        zone.Admit(pilotedShip, piloted: true, task: customTask);

        var originalAgent = Assert.Single(zone.Agents);
        var originalId = originalAgent.Id;
        Assert.Single(zone.Flights);

        // RebindSide migrates Faction, cleans empty old _flights entry, recreates Minion preserving Id/Task and updating RoleDoctrine.
        zone.RebindSide(pilotedShip, factionB, factionB.Doctrine);
        Assert.Same(factionB, pilotedShip.Faction);
        var reboundAgent = Assert.Single(zone.Agents);
        Assert.NotSame(originalAgent, reboundAgent);
        Assert.Equal(originalId, reboundAgent.Id);
        Assert.Same(customTask, reboundAgent.Task);
        Assert.Equal(0.75f, reboundAgent.Doctrine.MinHitProbability);
        Assert.Single(zone.Flights);

        // No-agent ship RebindSide updates Faction cleanly without creating an agent.
        var unpilotedShip = SpawnShip(cache, items, zone, faction: factionA, equipGun: false);
        zone.RebindSide(unpilotedShip, factionB);
        Assert.Same(factionB, unpilotedShip.Faction);
        Assert.Single(zone.Agents);

        // EnsureAgent attaches an agent to an unpiloted ship.
        var ensured = zone.EnsureAgent(unpilotedShip, factionB.Doctrine);
        Assert.Equal(2, zone.Agents.Count);
        Assert.Same(ensured, zone.EnsureAgent(unpilotedShip, factionB.Doctrine));

        // ReplaceAgentWithDriver removes Minion from Agents and Flights while preserving seeded VisibleEntities.
        var dummyTarget = SpawnShip(cache, items, zone, equipGun: false);
        unpilotedShip.VisibleEntities.Add(dummyTarget);
        var driver = new TestSideDriver(factionB, unpilotedShip, () =>
        {
            // Verify unpiloted loop did NOT clear one-shot CycleAim prematurely before driver stepped.
            Assert.Equal(1, unpilotedShip.Command.AimCycles);
            unpilotedShip.Command.Turn = TurnCommand.OfRate(0.42f);
            unpilotedShip.Command.Designate(new TargetRef(dummyTarget));
        });
        zone.ReplaceAgentWithDriver(unpilotedShip, driver);
        // Calling twice does not duplicate _sideDrivers.
        zone.ReplaceAgentWithDriver(unpilotedShip, driver);

        Assert.Single(zone.Agents); // only pilotedShip remains
        Assert.Contains(dummyTarget, unpilotedShip.VisibleEntities);

        var hookCalls = new List<object>();
        zone.SideAgentStepHook = (sideKey, step) =>
        {
            hookCalls.Add(sideKey);
            step();
        };

        unpilotedShip.Command.CycleAim();
        zone.Update(SimClock.GameStep);

        Assert.Equal(1, driver.Steps);
        Assert.Equal(new TargetRef(dummyTarget), unpilotedShip.Target.Value);
        Assert.Empty(unpilotedShip.Command.Designations);
        Assert.Equal(0, unpilotedShip.Command.AimCycles);
        Assert.Equal(2, hookCalls.Count); // once for Agents side factionB, once for driver side factionB

        // Unconditional ObserveRemove cleans up driver when agent == null and cleans empty _flights.
        zone.Remove(unpilotedShip);
        Assert.True(driver.RemovedShips.Contains(unpilotedShip));
        Assert.True(driver.IsEmpty);
        zone.Update(SimClock.GameStep);
        Assert.Equal(1, driver.Steps); // no longer stepped after removal

        zone.Remove(pilotedShip);
        Assert.Empty(zone.Agents);
        Assert.Empty(zone.Flights);
    }

    [Fact]
    public void Observe_DeduplicatesSidemateHostileOrbitalAndGatesCanEngageOnSees()
    {
        var faction = new Faction { Name = "Wardens" };
        var enemyFaction = new Faction { Name = "Raiders" };
        var (cache, items, zone) = CreateZone();

        var observer = SpawnShip(cache, items, zone, faction: faction);
        var sidemate = SpawnShip(cache, items, zone, faction: faction);
        observer.Position = new float3(0f, observer.LayerHeight, 0f);
        sidemate.Position = new float3(50f, sidemate.LayerHeight, 0f);

        var enemyFort = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), default, new EntitySettings())
        {
            Name = "EnemyFort",
            Faction = enemyFaction
        };
        Assert.True(enemyFort.TryEquip(MakeEquippable(items, cache, "TestDockBay"), new int2(3, 3)));
        Assert.True(enemyFort.TryEquip(MakeEquippable(items, cache, "TestRefinery"), new int2(0, 0)));
        zone.Admit(enemyFort, piloted: false);
        enemyFort.Position = new float3(250f, enemyFort.LayerHeight, 0f);

        // Observer tracks enemyFort in VisibleEntities (not yet in observer.VisibleEnemies),
        // while sidemate reports it in VisibleEnemies.
        observer.VisibleEntities.Add(enemyFort);
        sidemate.VisibleEntities.Add(enemyFort);
        sidemate.VisibleEnemies.Add(enemyFort);

        var view = new PilotView(observer, sidemate);
        using var adapter = new AetheriaEinheriAdapter(observer, view);
        var obs = adapter.Observe();

        var contact = Assert.Single(obs.Contacts.ToArray());
        Assert.Equal(EinheriContactKind.Structure, contact.Kind);
        Assert.False(contact.SmartObject.HasArchetype);
        Assert.True(contact.IsVisible);
        Assert.False(contact.CanEngage);

        var blockedFb = adapter.Execute(TacticalIntent.AttackStructure(contact.HandleId, contact.Position, contact.Position));
        Assert.Equal(EinheriIntentStatus.Blocked, blockedFb.Status);
        Assert.Equal(EinheriFailureReason.InvalidTarget, blockedFb.FailureReason);
        Assert.True(blockedFb.IsTerminal);

        // Once observer.VisibleEnemies includes enemyFort, Observe() advertises CanEngage and AttackStructure succeeds.
        observer.VisibleEnemies.Add(enemyFort);
        obs = adapter.Observe();
        contact = Assert.Single(obs.Contacts.ToArray());
        Assert.True(contact.CanEngage);
        var engageFb = adapter.Execute(TacticalIntent.AttackStructure(contact.HandleId, contact.Position, contact.Position));
        Assert.Equal(EinheriIntentStatus.InProgress, engageFb.Status);
    }

    [Fact]
    public void ExecuteLoot_RespectsLootFilterOnCompletionAndPreservesHandleAcrossHandlelessTick()
    {
        var (cache, items, zone) = CreateZone(seedCatalog: c =>
        {
            c.Upsert(new GearData
            {
                Name = "TestTractor",
                Hardpoint = HardpointType.Tool,
                Shape = new Shape(),
                Durability = 10,
                MinimumTemperature = -100,
                MaximumTemperature = 1000,
                OptimalTemperature = 280,
                PlateauWidth = 500,
                Behaviors =
                {
                    new PickupData
                    {
                        Range = new PerformanceStat { Min = 100f, Max = 100f },
                        BeamRadius = new PerformanceStat { Min = 20f, Max = 20f },
                        GrabPower = new PerformanceStat { Min = 0.5f, Max = 0.5f },
                        ExtendTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        EnvelopTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        PullTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        SpinRate = new PerformanceStat { Min = 30f, Max = 30f }
                    }
                }
            });
            c.Upsert(new WeaponItemData
            {
                Name = "LootCannon",
                Hardpoint = HardpointType.Sensors,
                Shape = new Shape(),
                Durability = 10,
                MinimumTemperature = -100,
                MaximumTemperature = 1000,
                OptimalTemperature = 280,
                PlateauWidth = 500
            });
        });

        var ship = new Ship(items, zone, MakeEquippable(items, cache, "TestSkiff"), new EntitySettings()) { Name = "Looter" };
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestDrive"), new int2(1, 0)));
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestCargoBay"), new int2(1, 1)));
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestSensor")));
        Assert.True(ship.TryEquip(MakeEquippable(items, cache, "TestTractor")));
        zone.Admit(ship, piloted: false);
        ship.Position = new float3(0f, ship.LayerHeight, 0f);
        zone.Update(SimClock.GameStep);

        var oreKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));
        var weaponKey = cache.RefOf<ItemData>(cache.GetByName<WeaponItemData>("LootCannon"));
        var ore1 = zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(5f, 0f), float2.zero);
        var weapon = zone.Release(new EquippableItem { Data = weaponKey, Durability = 10, Lot = 1 }, new float2(25f, 0f), float2.zero);

        using var adapter = new AetheriaEinheriAdapter(ship);
        adapter.Observe();
        Assert.True(adapter.TryGetHandle(ore1, out var hOre1));
        Assert.Equal(EinheriIntentStatus.InProgress, adapter.Execute(TacticalIntent.LootNearest(preferredHandle: hOre1)).Status);

        // Complete Grab on ore1 (Salvage).
        ship.Capabilities.PublishGrab(new GrabEvent(ore1.Id, GrabPhase.Completed, float3.zero, 0f));
        zone.FloatingItems.Remove(ore1);

        // Cross-filter handleless LootNearest(Weapon) must NOT return Completed for ore1; it must target the floating weapon.
        var weaponFb = adapter.Execute(TacticalIntent.LootNearest(filter: EinheriLootFilter.Weapon, preferredHandle: 0));
        Assert.Equal(EinheriIntentStatus.InProgress, weaponFb.Status);
        Assert.Equal(1f, ship.Command.Tractor);

        // Complete Grab on weapon, then verify matching filter handleless LootNearest(Weapon) completes.
        ship.Capabilities.PublishGrab(new GrabEvent(weapon.Id, GrabPhase.Completed, float3.zero, 0f));
        zone.FloatingItems.Remove(weapon);
        var weaponDone = adapter.Execute(TacticalIntent.LootNearest(filter: EinheriLootFilter.Weapon, preferredHandle: 0));
        Assert.Equal(EinheriIntentStatus.Completed, weaponDone.Status);
        Assert.Equal(0f, ship.Command.Tractor);

        // Starting with an explicit handle, polling handleless (0) in the middle, then finishing with the explicit handle must complete.
        var ore2 = zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(6f, 0f), float2.zero);
        adapter.Observe();
        Assert.True(adapter.TryGetHandle(ore2, out var hOre2));
        Assert.Equal(EinheriIntentStatus.InProgress, adapter.Execute(TacticalIntent.LootNearest(preferredHandle: hOre2)).Status);
        Assert.Equal(EinheriIntentStatus.InProgress, adapter.Execute(TacticalIntent.LootNearest(preferredHandle: 0)).Status);

        ship.Capabilities.PublishGrab(new GrabEvent(ore2.Id, GrabPhase.Completed, float3.zero, 0f));
        zone.FloatingItems.Remove(ore2);
        var hOre2Done = adapter.Execute(TacticalIntent.LootNearest(preferredHandle: hOre2));
        Assert.Equal(EinheriIntentStatus.Completed, hOre2Done.Status);
        Assert.Equal(0f, ship.Command.Tractor);
    }

    [Fact]
    public void Adapter_HandlesOverflowingAimAndRequiresActiveSensorForColocatedLoot()
    {
        var enemyFaction = new Faction { Name = "Raiders" };
        var (cache, items, zone) = CreateZone();
        var blindShip = SpawnShip(cache, items, zone, equipGun: true, equipCargo: true, equipSensor: false);
        blindShip.Position = new float3(0f, blindShip.LayerHeight, 0f);
        var enemy = SpawnShip(cache, items, zone, faction: enemyFaction, equipGun: false);
        enemy.Position = new float3(100f, enemy.LayerHeight, 0f);
        blindShip.VisibleEntities.Add(enemy);
        blindShip.VisibleEnemies.Add(enemy);

        var oreKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));
        zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(0f, 0f), float2.zero);
        zone.Update(SimClock.GameStep);

        using var adapter = new AetheriaEinheriAdapter(blindShip);
        var obs = adapter.Observe();
        Assert.DoesNotContain(obs.Contacts.ToArray(), c => c.Kind == EinheriContactKind.LootDrop);

        var lootBlocked = adapter.Execute(TacticalIntent.LootNearest());
        Assert.Equal(EinheriIntentStatus.Blocked, lootBlocked.Status);
        Assert.Equal(EinheriFailureReason.InvalidTarget, lootBlocked.FailureReason);

        // Disabled sensor also must not detect co-located loot.
        var sensorShip = SpawnShip(cache, items, zone, equipGun: false, equipCargo: true, equipSensor: true);
        sensorShip.Position = new float3(0f, sensorShip.LayerHeight, 0f);
        zone.Update(SimClock.GameStep);
        using (var sensorAdapter = new AetheriaEinheriAdapter(sensorShip))
        {
            Assert.Contains(sensorAdapter.Observe().Contacts.ToArray(), c => c.Kind == EinheriContactKind.LootDrop);
            sensorShip.GetBehaviors<Sensor>().Single().Item.Enabled.Value = false;
            Assert.DoesNotContain(sensorAdapter.Observe().Contacts.ToArray(), c => c.Kind == EinheriContactKind.LootDrop);
        }

        // Overflowing RawOverride AimDirection scales without writing float3.zero or NaN.
        var sentinel = new float3(0f, 0f, 1f);
        blindShip.Command.Aim = sentinel;
        adapter.Execute(TacticalIntent.RawOverride(new EinheriRawInput(Vector3.Zero, new Vector3(1e30f, 0f, 0f), hasAimDirection: true)));
        Assert.NotNull(blindShip.Command.Aim);
        Assert.InRange(math.length(blindShip.Command.Aim.Value), 0.999f, 1.001f);
        Assert.True(math.dot(new float3(1f, 0f, 0f), blindShip.Command.Aim.Value) > 0.999f);

        // Overflowing ExecuteCombat target position also normalizes cleanly.
        Assert.True(adapter.TryGetContactHandle(adapter.View.Picture()[0], out var enemyHandle));
        blindShip.Command.Aim = sentinel;
        adapter.Execute(TacticalIntent.EngageTarget(enemyHandle, new Vector3(1e30f, blindShip.LayerHeight, 0f), Vector3.Zero));
        Assert.NotNull(blindShip.Command.Aim);
        Assert.InRange(math.length(blindShip.Command.Aim.Value), 0.999f, 1.001f);
        Assert.True(math.dot(new float3(1f, 0f, 0f), blindShip.Command.Aim.Value) > 0.999f);
    }

    [Fact]
    public void Adapter_PlanarObservationAndRideHeightAimInGravityWell()
    {
        var enemyFaction = new Faction { Name = "Raiders" };
        var (cache, items, zone) = CreateZone();
        var self = SpawnShip(cache, items, zone, equipGun: true, equipSensor: true);
        var enemy = SpawnShip(cache, items, zone, faction: enemyFaction, equipGun: false);
        var station = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), default, new EntitySettings())
        {
            Name = "GravityDepot",
            Position = new float3(0f, -500f, 120f)
        };
        zone.Admit(station, piloted: false);

        // Simulate distinct deep negative gravity-well RideHeights (non-zero 3D vertical slope delta = +92m).
        self.Position = new float3(0f, -492f, 0f);
        enemy.Position = new float3(100f, -400f, 0f);
        self.VisibleEntities.Add(enemy);
        self.VisibleEnemies.Add(enemy);
        self.VisibleEntities.Add(station);

        var oreKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));
        zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(20f, 0f), float2.zero);

        using var adapter = new AetheriaEinheriAdapter(self);
        var obs = adapter.Observe();

        Assert.False(obs.Self.Is3D);
        Assert.Equal(self.LayerHeight, obs.Self.Position.Y, precision: 4);
        Assert.NotEmpty(obs.Contacts.ToArray());

        foreach (var contact in obs.Contacts.ToArray())
        {
            Assert.Equal(self.LayerHeight, contact.Position.Y, precision: 4);
            Assert.Equal(self.LayerHeight, contact.AimPosition.Y, precision: 4);
        }

        var hostileContact = obs.Contacts.ToArray().Single(c => c.Kind == EinheriContactKind.HostileCombatant);
        var dist3d = Vector3.Distance(obs.Self.Position, hostileContact.Position);
        Assert.InRange(dist3d, 99.9f, 100.1f);

        // ExecuteCombat must aim along the 3D vertical slope enemy.Position - self.Position (not flattened to Y=0 and not +492m skyward).
        var fb = adapter.Execute(TacticalIntent.EngageTarget(
            hostileContact.HandleId,
            hostileContact.AimPosition,
            obs.Self.Position,
            firePolicy: EinheriFirePolicy.FireAtWill));
        Assert.Equal(EinheriIntentStatus.InProgress, fb.Status);
        Assert.NotNull(self.Command.Aim);
        var aim = self.Command.Aim.Value;
        var expectedAim = math.normalize(enemy.Position - self.Position);
        Assert.InRange(math.length(aim), 0.999f, 1.001f);
        Assert.True(aim.y > 0.6f, $"Expected non-zero upward slope aim along +92m vertical delta, got {aim}");
        Assert.True(
            math.dot(aim, expectedAim) > 0.999f,
            $"Expected 3D slope aim {expectedAim}, got {aim}");

        // Overflowing planar aimPos in a gravity well must still normalize cleanly without NaN.
        var overflowFb = adapter.Execute(TacticalIntent.EngageTarget(
            hostileContact.HandleId,
            new Vector3(1e30f, self.LayerHeight, 0f),
            obs.Self.Position,
            firePolicy: EinheriFirePolicy.FireAtWill));
        Assert.Equal(EinheriIntentStatus.InProgress, overflowFb.Status);
        Assert.NotNull(self.Command.Aim);
        Assert.InRange(math.length(self.Command.Aim.Value), 0.999f, 1.001f);
        Assert.True(math.dot(new float3(1f, 0f, 0f), self.Command.Aim.Value) > 0.999f);

        // Living-zone path must also project visible contacts onto self.LayerHeight.
        using var lzAdapter = new AetheriaEinheriAdapter(self, livingZone: true);
        var lzObs = lzAdapter.Observe();
        foreach (var contact in lzObs.Contacts.ToArray())
            Assert.Equal(self.LayerHeight, contact.Position.Y, precision: 4);
    }

    [Fact]
    public void Adapter_RejectedIntentsClearWeaponsMovementTurnAndTractor()
    {
        var enemyFaction = new Faction { Name = "Raiders" };
        var (cache, items, zone) = CreateZone();
        var self = SpawnShip(cache, items, zone, equipGun: true, equipCargo: true, equipSensor: true);
        self.Position = new float3(0f, self.LayerHeight, 0f);
        self.Direction = new float2(1f, 0f);

        var enemy = SpawnShip(cache, items, zone, faction: enemyFaction, equipGun: false);
        enemy.Position = new float3(80f, enemy.LayerHeight, 0f);
        zone.Update(SimClock.GameStep);
        self.Position = new float3(0f, self.LayerHeight, 0f);
        self.Direction = new float2(1f, 0f);
        enemy.Position = new float3(80f, enemy.LayerHeight, 0f);
        if (!self.VisibleEntities.Contains(enemy)) self.VisibleEntities.Add(enemy);
        if (!self.VisibleEnemies.Contains(enemy)) self.VisibleEnemies.Add(enemy);

        using var adapter = new AetheriaEinheriAdapter(self);
        var obs = adapter.Observe();
        var hostile = obs.Contacts.ToArray().Single(c => c.Kind == EinheriContactKind.HostileCombatant);

        static bool HasAnyPulledWeapon(Ship s)
        {
            foreach (var w in s.Weapons)
            {
                bool pulled = false;
                for (int i = 0; i < s.Command.Triggers.Count; i++)
                {
                    if (ReferenceEquals(s.Command.Triggers[i].Behavior, w))
                        pulled = s.Command.Triggers[i].Pull;
                }
                if (pulled) return true;
            }
            return false;
        }

        void PrimeActiveActuators()
        {
            self.Command.Triggers.Clear();
            var fb = adapter.Execute(TacticalIntent.EngageTarget(
                hostile.HandleId,
                hostile.AimPosition,
                new Vector3(200f, self.LayerHeight, 50f),
                firePolicy: EinheriFirePolicy.FireAtWill));
            Assert.Equal(EinheriIntentStatus.InProgress, fb.Status);
            self.Command.Tractor = 1f;
            Assert.True(self.Command.Movement.HasValue && math.lengthsq(self.Command.Movement.Value) > 0.01f);
            Assert.True(HasAnyPulledWeapon(self));
        }

        void AssertActuatorsStopped()
        {
            Assert.Equal(float2.zero, self.Command.Movement);
            Assert.True(self.Command.Turn.HasValue && self.Command.Turn.Value.Resolve(self) == 0f);
            Assert.Equal(0f, self.Command.Tractor);
            Assert.False(HasAnyPulledWeapon(self));
        }

        // 1. InvalidHandle on EngageTarget
        PrimeActiveActuators();
        var inv = adapter.Execute(TacticalIntent.EngageTarget(999999UL, Vector3.Zero, Vector3.Zero));
        Assert.Equal(EinheriIntentStatus.InvalidHandle, inv.Status);
        AssertActuatorsStopped();

        // 2. Blocked on MoveTo (NaN unreachable)
        PrimeActiveActuators();
        var blocked = adapter.Execute(TacticalIntent.MoveTo(new Vector3(float.NaN, 0f, 0f)));
        Assert.Equal(EinheriIntentStatus.Blocked, blocked.Status);
        AssertActuatorsStopped();

        // 3. Unsupported intent kind
        PrimeActiveActuators();
        var unsupported = adapter.Execute(new TacticalIntent((TacticalIntentKind)250));
        Assert.Equal(EinheriIntentStatus.Unsupported, unsupported.Status);
        AssertActuatorsStopped();

        // 4. InvalidHandle on LootNearest and InteractObjective
        PrimeActiveActuators();
        Assert.Equal(EinheriIntentStatus.InvalidHandle, adapter.Execute(TacticalIntent.LootNearest(preferredHandle: 999999UL)).Status);
        AssertActuatorsStopped();

        PrimeActiveActuators();
        Assert.Equal(EinheriIntentStatus.InvalidHandle, adapter.Execute(TacticalIntent.InteractObjective(999999UL, Vector3.Zero)).Status);
        AssertActuatorsStopped();
    }

    [Fact]
    public void Adapter_HealthRatioTracksHullDurabilityNotJustArmor()
    {
        var (cache, items, zone) = CreateZone();
        var self = SpawnShip(cache, items, zone, equipGun: false, equipSensor: false);
        using var adapter = new AetheriaEinheriAdapter(self);

        // Full hull (100/100) and unshielded => HealthRatio == 1, ShieldOrArmorRatio == 0.
        var full = adapter.Observe();
        Assert.Equal(1f, full.Self.HealthRatio, precision: 4);
        Assert.Equal(0f, full.Self.ShieldOrArmorRatio, precision: 4);

        // Reduce Hull.Durability to 40/100 while leaving armor untouched (>99%).
        self.Hull.Durability = 40f;
        var damaged = adapter.Observe();
        Assert.Equal(0.4f, damaged.Self.HealthRatio, precision: 4);
        Assert.Equal(0f, damaged.Self.ShieldOrArmorRatio, precision: 4);

        // Hull destruction => HealthRatio == 0.
        self.Hull.Durability = 0f;
        Assert.True(self.Hull.IsDestroyed);
        var destroyed = adapter.Observe();
        Assert.Equal(0f, destroyed.Self.HealthRatio, precision: 4);
        Assert.Equal(0f, destroyed.Self.ShieldOrArmorRatio, precision: 4);
    }

    [Fact]
    public void Adapter_HonorsFirePolicyAcrossCombatAndManeuverIntents()
    {
        var enemyFaction = new Faction { Name = "Raiders" };
        var (cache, items, zone) = CreateZone(
            configureSettings: s => { s.UnaidedAccuracy = 1f; s.UnaidedPrecision = 1f; },
            seedCatalog: c =>
        {
            c.Upsert(new GearData
            {
                Name = "TestTractor",
                Hardpoint = HardpointType.Tool,
                Shape = new Shape(),
                Durability = 1,
                MinimumTemperature = -100,
                MaximumTemperature = 1000,
                OptimalTemperature = 280,
                PlateauWidth = 500,
                Behaviors =
                {
                    new PickupData
                    {
                        Range = new PerformanceStat { Min = 100f, Max = 100f },
                        BeamRadius = new PerformanceStat { Min = 20f, Max = 20f },
                        GrabPower = new PerformanceStat { Min = 0.5f, Max = 0.5f },
                        ExtendTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        EnvelopTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        PullTime = new PerformanceStat { Min = 0.02f, Max = 0.02f },
                        SpinRate = new PerformanceStat { Min = 30f, Max = 30f }
                    }
                }
            });
        });
        var self = new Ship(items, zone, MakeEquippable(items, cache, "TestSkiff"), new EntitySettings()) { Name = "FirePolicyShip" };
        Assert.True(self.TryEquip(MakeEquippable(items, cache, "TestDrive"), new int2(1, 0)));
        Assert.True(self.TryEquip(MakeEquippable(items, cache, "TestGun"), new int2(0, 0)));
        Assert.True(self.TryEquip(MakeEquippable(items, cache, "TestCargoBay"), new int2(1, 1)));
        Assert.True(self.TryEquip(MakeEquippable(items, cache, "TestSensor")));
        Assert.True(self.TryEquip(MakeEquippable(items, cache, "TestTractor")));
        zone.Admit(self, piloted: false);
        self.Position = new float3(0f, self.LayerHeight, 0f);
        self.Direction = new float2(1f, 0f);

        var enemy = SpawnShip(cache, items, zone, faction: enemyFaction, equipGun: false);
        enemy.Position = new float3(15f, enemy.LayerHeight, 0f);
        self.SetIff(enemy, true);
        self.VisibleEntities.Add(enemy);
        self.VisibleEnemies.Add(enemy);

        var station = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), default, new EntitySettings())
        {
            Name = "ObjectiveDepot",
            Position = new float3(0f, self.LayerHeight, 300f)
        };
        Assert.True(station.TryEquip(MakeEquippable(items, cache, "TestDockBay")));
        zone.Admit(station, piloted: false);
        self.VisibleEntities.Add(station);

        var oreKey = cache.RefOf<ItemData>(cache.GetByName<SimpleCommodityData>("Iron Ore"));
        var floating = zone.Release(new SimpleCommodity { Data = oreKey, Quantity = 1 }, new float2(0f, 30f), float2.zero);

        for (int t = 0; t < 20; t++)
        {
            self.Position = new float3(0f, self.LayerHeight, 0f);
            self.Velocity = float2.zero;
            self.Direction = new float2(1f, 0f);
            enemy.Position = new float3(15f, enemy.LayerHeight, 0f);
            enemy.Velocity = float2.zero;
            zone.Update(SimClock.GameStep);
        }

        // Re-assert positions and visibility after sensor lock steps.
        self.Position = new float3(0f, self.LayerHeight, 0f);
        self.Velocity = float2.zero;
        self.Direction = new float2(1f, 0f);
        enemy.Position = new float3(15f, enemy.LayerHeight, 0f);
        enemy.Velocity = float2.zero;
        if (!self.VisibleEntities.Contains(enemy)) self.VisibleEntities.Add(enemy);
        if (!self.VisibleEnemies.Contains(enemy)) self.VisibleEnemies.Add(enemy);
        if (!self.VisibleEntities.Contains(station)) self.VisibleEntities.Add(station);
        self.EntityInfoGathered[enemy] = 1f;

        using var adapter = new AetheriaEinheriAdapter(self);
        var obs = adapter.Observe();
        var hostile = obs.Contacts.ToArray().Single(c => c.Kind == EinheriContactKind.HostileCombatant);
        Assert.True(adapter.TryGetHandle(station, out var stationHandle));
        Assert.True(adapter.TryGetHandle(floating, out var lootHandle));

        static bool HasAnyPulledWeapon(Ship s)
        {
            foreach (var w in s.Weapons)
            {
                bool pulled = false;
                for (int i = 0; i < s.Command.Triggers.Count; i++)
                {
                    if (ReferenceEquals(s.Command.Triggers[i].Behavior, w))
                        pulled = s.Command.Triggers[i].Pull;
                }
                if (pulled) return true;
            }
            return false;
        }

        var heatProp = typeof(Entity).GetProperty("Heatstroke");
        Assert.NotNull(heatProp);

        // 1. Non-combat intents honor Opportunistic vs HoldFire.
        // Hold
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.Hold(firePolicy: EinheriFirePolicy.Opportunistic));
        Assert.True(HasAnyPulledWeapon(self));
        adapter.Execute(TacticalIntent.Hold(firePolicy: EinheriFirePolicy.HoldFire));
        Assert.False(HasAnyPulledWeapon(self));

        // MoveTo
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.MoveTo(new Vector3(100f, self.LayerHeight, 0f), firePolicy: EinheriFirePolicy.Opportunistic));
        Assert.True(HasAnyPulledWeapon(self));
        adapter.Execute(TacticalIntent.MoveTo(new Vector3(100f, self.LayerHeight, 0f), firePolicy: EinheriFirePolicy.HoldFire));
        Assert.False(HasAnyPulledWeapon(self));

        // RetreatAndRepair
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.RetreatAndRepair(new Vector3(-100f, self.LayerHeight, 0f), firePolicy: EinheriFirePolicy.Opportunistic));
        Assert.True(HasAnyPulledWeapon(self));
        adapter.Execute(TacticalIntent.RetreatAndRepair(new Vector3(-100f, self.LayerHeight, 0f), firePolicy: EinheriFirePolicy.HoldFire));
        Assert.False(HasAnyPulledWeapon(self));

        // LootNearest: preserves tractor Aim toward loot (+Z) while firing opportunistically on aligned enemy (+X).
        self.Command.Triggers.Clear();
        var lootFb = adapter.Execute(TacticalIntent.LootNearest(preferredHandle: lootHandle, firePolicy: EinheriFirePolicy.Opportunistic));
        Assert.Equal(EinheriIntentStatus.InProgress, lootFb.Status);
        Assert.True(HasAnyPulledWeapon(self));
        Assert.NotNull(self.Command.Aim);
        Assert.True(self.Command.Aim.Value.z > 0.9f, $"Expected LootNearest to preserve tractor aim toward +Z, got {self.Command.Aim.Value}");
        adapter.Execute(TacticalIntent.LootNearest(preferredHandle: lootHandle, firePolicy: EinheriFirePolicy.HoldFire));
        Assert.False(HasAnyPulledWeapon(self));

        // InteractObjective (approach branch > dockingDist)
        var stationPos = new Vector3(station.Position.x, self.LayerHeight, station.Position.z);
        self.Command.Triggers.Clear();
        var objFb = adapter.Execute(TacticalIntent.InteractObjective(stationHandle, stationPos, firePolicy: EinheriFirePolicy.Opportunistic, affordance: AetheriaSmartObjects.DockStation.ToHandle()));
        Assert.Equal(EinheriIntentStatus.InProgress, objFb.Status);
        Assert.True(HasAnyPulledWeapon(self));
        adapter.Execute(TacticalIntent.InteractObjective(stationHandle, stationPos, firePolicy: EinheriFirePolicy.HoldFire, affordance: AetheriaSmartObjects.DockStation.ToHandle()));
        Assert.False(HasAnyPulledWeapon(self));

        // 2. ExecuteCombat distinguishes HoldFire, FireAtWill, FireWhenAligned, Burst, Opportunistic.
        // HoldFire never pulls.
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.EngageTarget(hostile.HandleId, hostile.AimPosition, obs.Self.Position, firePolicy: EinheriFirePolicy.HoldFire));
        Assert.False(HasAnyPulledWeapon(self));

        // FireAtWill pulls even at high heatstroke.
        heatProp.SetValue(self, 0.95f);
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.EngageTarget(hostile.HandleId, hostile.AimPosition, obs.Self.Position, firePolicy: EinheriFirePolicy.FireAtWill));
        Assert.True(HasAnyPulledWeapon(self));

        // Opportunistic holds at heatstroke >= 0.80, pulls below 0.80.
        heatProp.SetValue(self, 0.85f);
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.EngageTarget(hostile.HandleId, hostile.AimPosition, obs.Self.Position, firePolicy: EinheriFirePolicy.Opportunistic));
        Assert.False(HasAnyPulledWeapon(self));

        heatProp.SetValue(self, 0.2f);
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.EngageTarget(hostile.HandleId, hostile.AimPosition, obs.Self.Position, firePolicy: EinheriFirePolicy.Opportunistic));
        Assert.True(HasAnyPulledWeapon(self));

        // Burst obeys deterministic (tickNumber % 6) < 3 window and heatstroke < 0.88.
        heatProp.SetValue(self, 0.90f);
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.EngageTarget(hostile.HandleId, hostile.AimPosition, obs.Self.Position, firePolicy: EinheriFirePolicy.Burst));
        Assert.False(HasAnyPulledWeapon(self));

        heatProp.SetValue(self, 0.2f);
        bool sawBurstOn = false;
        bool sawBurstOff = false;
        for (int step = 0; step < 6; step++)
        {
            self.Position = new float3(0f, self.LayerHeight, 0f);
            self.Velocity = float2.zero;
            self.Direction = new float2(1f, 0f);
            enemy.Position = new float3(15f, enemy.LayerHeight, 0f);
            enemy.Velocity = float2.zero;
            if (!self.VisibleEntities.Contains(enemy)) self.VisibleEntities.Add(enemy);
            if (!self.VisibleEnemies.Contains(enemy)) self.VisibleEnemies.Add(enemy);
            self.EntityInfoGathered[enemy] = 1f;
            adapter.Observe();
            self.Command.Triggers.Clear();
            adapter.Execute(TacticalIntent.EngageTarget(hostile.HandleId, hostile.AimPosition, obs.Self.Position, firePolicy: EinheriFirePolicy.Burst));
            if (HasAnyPulledWeapon(self)) sawBurstOn = true;
            else sawBurstOff = true;
            zone.Update(SimClock.GameStep);
        }
        Assert.True(sawBurstOn && sawBurstOff, "Expected Burst policy to alternate on/off across 6-tick window.");

        // FireWhenAligned pulls when aligned.
        self.Position = new float3(0f, self.LayerHeight, 0f);
        self.Velocity = float2.zero;
        self.Direction = new float2(1f, 0f);
        enemy.Position = new float3(15f, enemy.LayerHeight, 0f);
        enemy.Velocity = float2.zero;
        if (!self.VisibleEntities.Contains(enemy)) self.VisibleEntities.Add(enemy);
        if (!self.VisibleEnemies.Contains(enemy)) self.VisibleEnemies.Add(enemy);
        self.EntityInfoGathered[enemy] = 1f;
        adapter.Observe();
        self.Command.Triggers.Clear();
        adapter.Execute(TacticalIntent.EngageTarget(hostile.HandleId, hostile.AimPosition, obs.Self.Position, firePolicy: EinheriFirePolicy.FireWhenAligned));
        Assert.True(HasAnyPulledWeapon(self));
    }

    [Fact]
    public void LivingZone_DockStationEstimateMatchesExecuteWithoutBayLeak()
    {
        var (cache, items, zone) = CreateZone();
        var self = SpawnShip(cache, items, zone, equipGun: false, equipSensor: true);
        self.Position = new float3(0f, self.LayerHeight, 0f);

        var bayedStation = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), default, new EntitySettings())
        {
            Name = "BayedStation",
            Position = new float3(200f, self.LayerHeight, 0f)
        };
        Assert.True(bayedStation.TryEquip(MakeEquippable(items, cache, "TestDockBay")));
        zone.Admit(bayedStation, piloted: false);

        var baylessStation = new OrbitalEntity(items, zone, MakeEquippable(items, cache, "TestDepot"), default, new EntitySettings())
        {
            Name = "BaylessStation",
            Position = new float3(-200f, self.LayerHeight, 0f)
        };
        zone.Admit(baylessStation, piloted: false);

        self.VisibleEntities.Add(bayedStation);
        self.VisibleEntities.Add(baylessStation);

        using var adapter = new AetheriaEinheriAdapter(self, livingZone: true);
        var obs = adapter.Observe();
        Assert.True(adapter.TryGetHandle(bayedStation, out var bayedHandle));
        Assert.True(adapter.TryGetHandle(baylessStation, out var baylessHandle));

        var bayedContact = obs.Contacts.ToArray().Single(c => c.HandleId == bayedHandle);
        var baylessContact = obs.Contacts.ToArray().Single(c => c.HandleId == baylessHandle);

        // Both unscanned stations emit SmartObjectSnapshot.Empty (zero bay-presence leak).
        Assert.Equal(SmartObjectSnapshot.Empty, bayedContact.SmartObject);
        Assert.Equal(SmartObjectSnapshot.Empty, baylessContact.SmartObject);

        // EstimateAffordance(InteractObjective(DockStation)) is identical and executable for both, matching Execute InProgress.
        var dockAff = AetheriaSmartObjects.DockStation.ToHandle();
        var bayedEst = adapter.EstimateAffordance(TacticalIntent.InteractObjective(bayedHandle, bayedContact.Position, affordance: dockAff));
        var baylessEst = adapter.EstimateAffordance(TacticalIntent.InteractObjective(baylessHandle, baylessContact.Position, affordance: dockAff));

        Assert.Equal(bayedEst, baylessEst);
        Assert.True(bayedEst.IsExecutable);
        Assert.Equal(EinheriFailureReason.OutOfRange, bayedEst.Reason);

        var bayedExec = adapter.Execute(TacticalIntent.InteractObjective(bayedHandle, bayedContact.Position, affordance: dockAff));
        var baylessExec = adapter.Execute(TacticalIntent.InteractObjective(baylessHandle, baylessContact.Position, affordance: dockAff));
        Assert.Equal(EinheriIntentStatus.InProgress, bayedExec.Status);
        Assert.Equal(EinheriIntentStatus.InProgress, baylessExec.Status);

        // Non-DockStation affordances return UnsupportedCapability in both EstimateAffordance and Execute.
        var otherAff = AetheriaSmartObjects.RestorePower.ToHandle();
        var bayedUnsupportedEst = adapter.EstimateAffordance(TacticalIntent.InteractObjective(bayedHandle, bayedContact.Position, affordance: otherAff));
        var baylessUnsupportedEst = adapter.EstimateAffordance(TacticalIntent.InteractObjective(baylessHandle, baylessContact.Position, affordance: otherAff));
        Assert.False(bayedUnsupportedEst.IsExecutable);
        Assert.Equal(EinheriFailureReason.UnsupportedCapability, bayedUnsupportedEst.Reason);
        Assert.Equal(bayedUnsupportedEst, baylessUnsupportedEst);

        var bayedUnsupportedExec = adapter.Execute(TacticalIntent.InteractObjective(bayedHandle, bayedContact.Position, affordance: otherAff));
        var baylessUnsupportedExec = adapter.Execute(TacticalIntent.InteractObjective(baylessHandle, baylessContact.Position, affordance: otherAff));
        Assert.Equal(EinheriIntentStatus.Unsupported, bayedUnsupportedExec.Status);
        Assert.Equal(EinheriFailureReason.UnsupportedCapability, bayedUnsupportedExec.FailureReason);
        Assert.Equal(EinheriIntentStatus.Unsupported, baylessUnsupportedExec.Status);
        Assert.Equal(EinheriFailureReason.UnsupportedCapability, baylessUnsupportedExec.FailureReason);
    }

    [Fact]
    public void Zone_EnforcesRebindAndDriverMembershipSeamInvariants()
    {
        var (cache, items, zone) = CreateZone();
        var factionA = new Faction { Name = "Alpha" };
        var factionB = new Faction { Name = "Beta" };

        var ship1 = SpawnShip(cache, items, zone, faction: factionA, equipGun: false);
        var ship2 = SpawnShip(cache, items, zone, faction: factionA, equipGun: false);
        var unadmitted = new Ship(items, zone, MakeEquippable(items, cache, "TestSkiff"), new EntitySettings()) { Faction = factionA };

        var driver1 = new ValueEqualSideDriver(factionA, ship1);
        var driver2 = new ValueEqualSideDriver(factionA, ship2);
        Assert.True(driver1.Equals(driver2));

        // Unadmitted ship cannot attach a driver.
        Assert.Throws<InvalidOperationException>(() => zone.ReplaceAgentWithDriver(unadmitted, driver1));

        zone.ReplaceAgentWithDriver(ship1, driver1);
        zone.ReplaceAgentWithDriver(ship2, driver2);

        // RebindSide after attaching a driver is rejected.
        Assert.Throws<InvalidOperationException>(() => zone.RebindSide(ship1, factionB));

        // ReferenceEquals deduplication keeps both Equals-equal drivers active, and removing one leaves the other active.
        zone.Update(SimClock.GameStep);
        Assert.Equal(1, driver1.Steps);
        Assert.Equal(1, driver2.Steps);

        zone.Remove(ship1);
        zone.Update(SimClock.GameStep);
        Assert.Equal(1, driver1.Steps);
        Assert.Equal(2, driver2.Steps);

        // If an agent's ship is removed during SideAgentStepHook, Zone.Update skips PilotApplier.Apply for that removed ship.
        var agentShip = SpawnShip(cache, items, zone, faction: factionB, equipGun: false);
        zone.EnsureAgent(agentShip);
        agentShip.Command.CycleAim();
        zone.SideAgentStepHook = (sideKey, step) =>
        {
            if (ReferenceEquals(sideKey, factionB))
                zone.Remove(agentShip);
            step();
        };
        zone.Update(SimClock.GameStep);
        Assert.Equal(1, agentShip.Command.AimCycles);
    }

    [Fact]
    public void GalaxyStage_SeedFromEvaluatesClockLazily()
    {
        var sector = new SectorGenerationSettings();
        var background = new SectorBackgroundSettings();
        using var cache = TestCatalog.OpenReadOnly();

        var throwingStage = new GalaxyStage(
            sector,
            background,
            background,
            cache,
            _ => { },
            clock: () => throw new InvalidOperationException("clock must not be called for non-zero seed"));

        var seededScenario = new Duel();
        Assert.NotEqual(0u, seededScenario.Seed);
        throwingStage.SeedFrom(seededScenario);
        Assert.Equal(seededScenario.Seed, throwingStage.Seed);

        var clockCalls = 0;
        var zeroSeedStage = new GalaxyStage(
            sector,
            background,
            background,
            cache,
            _ => { },
            clock: () =>
            {
                clockCalls++;
                return 777u;
            });
        var zeroScenario = new DemoTerminus();
        Assert.Equal(0u, zeroScenario.Seed);
        zeroSeedStage.SeedFrom(zeroScenario);
        Assert.Equal(1, clockCalls);
        Assert.Equal(777u, zeroSeedStage.Seed);
    }

    private static EinheriContact FindContact(ReadOnlySpan<EinheriContact> contacts, ulong handle)
    {
        for (var i = 0; i < contacts.Length; i++)
            if (contacts[i].HandleId == handle)
                return contacts[i];
        throw new Xunit.Sdk.XunitException($"Contact handle {handle} not found.");
    }

    private static EinheriLootFilter FindLootCategory(AetheriaEinheriAdapter adapter, ReadOnlySpan<EinheriContact> contacts, FloatingItem item)
    {
        Assert.True(adapter.TryGetHandle(item, out var handle));
        return FindContact(contacts, handle).LootCategory;
    }

    private sealed class TestSideDriver : IZoneSideDriver
    {
        private readonly HashSet<Ship> _ships = new HashSet<Ship>();
        private readonly Action _onStep;

        public readonly List<Ship> RemovedShips = new List<Ship>();
        public int Steps { get; private set; }

        public TestSideDriver(object sideKey, Ship initialShip, Action onStep)
        {
            SideKey = sideKey;
            _ships.Add(initialShip);
            _onStep = onStep;
        }

        public object SideKey { get; }
        public bool IsEmpty => _ships.Count == 0;

        public void Step(float deltaTime)
        {
            Steps++;
            _onStep?.Invoke();
        }

        public void OnShipRemoved(Ship ship)
        {
            _ships.Remove(ship);
            RemovedShips.Add(ship);
        }
    }

    private sealed class ValueEqualSideDriver : IZoneSideDriver
    {
        private readonly HashSet<Ship> _ships = new HashSet<Ship>();

        public ValueEqualSideDriver(object sideKey, Ship initialShip)
        {
            SideKey = sideKey;
            _ships.Add(initialShip);
        }

        public object SideKey { get; }
        public bool IsEmpty => _ships.Count == 0;
        public int Steps { get; private set; }

        public void Step(float deltaTime) => Steps++;
        public void OnShipRemoved(Ship ship) => _ships.Remove(ship);

        public override bool Equals(object obj) => obj is ValueEqualSideDriver other && ReferenceEquals(SideKey, other.SideKey);
        public override int GetHashCode() => SideKey?.GetHashCode() ?? 0;
    }
}
