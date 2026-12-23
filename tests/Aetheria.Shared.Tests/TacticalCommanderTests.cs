/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class TacticalCommanderTests : IDisposable
{
    private readonly TempDirectory _temp = new TempDirectory("aetheria-apr3-");
    private readonly List<CultCache> _caches = new List<CultCache>();

    public void Dispose()
    {
        foreach (var cache in _caches) cache.Dispose();
        _temp.Dispose();
    }

    private CultCache OpenCache()
    {
        var path = Path.Combine(_temp.Path, "Aetheria.cc");
        var runPath = Path.Combine(_temp.Path, "Aetheria.run.cc");
        var cache = AetheriaStores.Open(path, runPath: runPath, catalogWritable: true, registry: TestCatalog.Registry());
        _caches.Add(cache);
        return cache;
    }

    private static Shape Solid(int w, int h)
    {
        var shape = new Shape(w, h);
        foreach (var c in shape.AllCoordinates) shape[c] = true;
        return shape;
    }

    private static GameplaySettings TestSettings() => TestCatalog.TestSettings(s =>
    {
        s.TargetDetectionInfoThreshold = .5f;
        s.AgentMinHitProbability = 0f;
        s.WeaponGroupCount = 6;
    });

    private static EquippableItem MintHull(ItemManager items, CultRecordKey design)
    {
        var data = items.ItemData.Get<CraftedItemData>(design);
        var lot = items.CreateLot(data, default, 1f);
        return (EquippableItem) items.CreateInstance(lot);
    }

    private static (ItemManager items, Zone zone, CultRecordKey shipHull, CultRecordKey stationHull) SetupFixture(CultCache cache)
    {
        var shipHull = new CultRecordKey("hull:fighter");
        cache.Upsert(typeof(HullData), new HullData
        {
            Name = "Fighter", HullType = HullType.Ship, Shape = Solid(3, 3), Durability = 50, Mass = 50
        }, shipHull);

        var stationHull = new CultRecordKey("hull:station");
        cache.Upsert(typeof(HullData), new HullData
        {
            Name = "Station", HullType = HullType.Station, Shape = Solid(4, 4), Durability = 100, Mass = 100
        }, stationHull);

        var orbitKey = new CultRecordKey("orbit:patrol");
        cache.Upsert(typeof(OrbitData), new OrbitData { Distance = 50 }, orbitKey);

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var pack = new ZonePack { Orbits = { new CultRecordRef<OrbitData>(orbitKey) } };
        var zone = new Zone(items, new PlanetSettings(), pack, new GalaxyZone { Name = "Tactical Zone", Owner = null }, null);
        return (items, zone, shipHull, stationHull);
    }

    private static void See(Entity observer, Entity subject)
    {
        observer.EntityInfoGathered[subject] = 1f;
        if (!observer.VisibleEntities.Contains(subject)) observer.VisibleEntities.Add(subject);
        if (!observer.VisibleEnemies.Contains(subject)) observer.VisibleEnemies.Add(subject);
    }

    private sealed class StubSideDriver : IZoneSideDriver
    {
        public object SideKey { get; }
        public bool IsEmpty => false;
        public StubSideDriver(object sideKey) => SideKey = sideKey;
        public void Step(float deltaTime) { }
        public void OnShipRemoved(Ship ship) { }
    }

    [Fact]
    public void CollectCommandableIncludesPlayerShipsAndOwnedStationsOnly()
    {
        var cache = OpenCache();
        var (items, zone, shipHull, stationHull) = SetupFixture(cache);

        var playerFaction = new Faction { Name = "Blue" };
        var rivalFaction = new Faction { Name = "Red" };

        var flagship = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()); // Faction == null flagship
        var playerFlagged = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { IsPlayerShip = true };
        var allyShip = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = playerFaction };
        var dockedAlly = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = playerFaction, IsPlayerShip = true };
        var rivalShip = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = rivalFaction };
        var neutralNpc = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings());

        var ownedStation = new OrbitalEntity(items, zone, MintHull(items, stationHull), default, new EntitySettings()) { Faction = playerFaction };
        var rivalStation = new OrbitalEntity(items, zone, MintHull(items, stationHull), default, new EntitySettings()) { Faction = rivalFaction };
        var unownedStation = new OrbitalEntity(items, zone, MintHull(items, stationHull), default, new EntitySettings());

        dockedAlly.SetParent(ownedStation);

        zone.Admit(flagship, piloted: false);
        zone.Admit(playerFlagged, piloted: true);
        zone.Admit(allyShip, piloted: true);
        zone.Admit(dockedAlly, piloted: false);
        zone.Admit(rivalShip, piloted: false);
        zone.Admit(neutralNpc, piloted: false);
        zone.Admit(ownedStation, piloted: false);
        zone.Admit(rivalStation, piloted: false);
        zone.Admit(unownedStation, piloted: false);

        var ships = new List<Ship>();
        var stations = new List<OrbitalEntity>();
        TacticalCommander.CollectCommandable(zone, flagship, playerFaction, ships, stations);

        Assert.Equal(3, ships.Count);
        Assert.Contains(flagship, ships);
        Assert.Contains(playerFlagged, ships);
        Assert.Contains(allyShip, ships);
        Assert.DoesNotContain(dockedAlly, ships);
        Assert.DoesNotContain(rivalShip, ships);
        Assert.DoesNotContain(neutralNpc, ships);

        Assert.Single(stations);
        Assert.Contains(ownedStation, stations);
        Assert.DoesNotContain(rivalStation, stations);
        Assert.DoesNotContain(unownedStation, stations);

        // Even when playerFaction is null, Faction==null NPCs and stations stay excluded.
        TacticalCommander.CollectCommandable(zone, flagship, null, ships, stations);
        Assert.Equal(2, ships.Count);
        Assert.Contains(flagship, ships);
        Assert.Contains(playerFlagged, ships);
        Assert.DoesNotContain(neutralNpc, ships);
        Assert.Empty(stations);
    }

    [Fact]
    public void SelectAtAndToggleAndBehindCameraRejection()
    {
        var cache = OpenCache();
        var (items, zone, shipHull, stationHull) = SetupFixture(cache);

        var faction = new Faction { Name = "Blue" };
        var shipA = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = faction, Position = new float3(100, 99f, 0) };
        var shipBehind = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = faction, Position = new float3(900, 0, 0) };
        var station = new OrbitalEntity(items, zone, MintHull(items, stationHull), default, new EntitySettings()) { Faction = faction, Position = new float3(200, -40f, 0) };

        zone.Admit(shipA, piloted: false);
        zone.Admit(shipBehind, piloted: true);
        zone.Admit(station, piloted: false);

        const float planeY = 0f;
        const float shipOffset = 0.2f;
        const float orbitalOffset = 0.1f;

        var seenHeights = new List<float>();
        float2? Project(float3 world)
        {
            seenHeights.Add(world.y);
            if (world.x > 500f) return null; // behind camera
            return new float2(world.x, world.z);
        }

        var commander = new TacticalCommander();

        // Click near shipA (100, 0) with radius 24
        Assert.True(commander.SelectAt(zone, shipA, faction, new float2(108, 0), 24f, false, Project, planeY, shipOffset, orbitalOffset));
        Assert.Single(commander.Selected);
        Assert.Same(shipA, commander.Selected[0]);
        Assert.Contains(planeY + shipOffset, seenHeights);
        Assert.Contains(planeY + orbitalOffset, seenHeights);

        // Behind-camera entity returns null projection and cannot be selected even at its planar coords
        Assert.False(commander.SelectAt(zone, shipA, faction, new float2(900, 0), 50f, false, Project, planeY, shipOffset, orbitalOffset));
        Assert.Empty(commander.Selected);

        // Re-select shipA, then Shift-click station (additive toggle adds station)
        Assert.True(commander.SelectAt(zone, shipA, faction, new float2(100, 0), 24f, false, Project, planeY, shipOffset, orbitalOffset));
        Assert.True(commander.SelectAt(zone, shipA, faction, new float2(205, 0), 24f, true, Project, planeY, shipOffset, orbitalOffset));
        Assert.Equal(2, commander.Selected.Count);
        Assert.Contains(shipA, commander.Selected);
        Assert.Contains(station, commander.Selected);

        // Shift-click shipA again toggles it off, leaving station
        Assert.True(commander.SelectAt(zone, shipA, faction, new float2(100, 0), 24f, true, Project, planeY, shipOffset, orbitalOffset));
        Assert.Single(commander.Selected);
        Assert.Same(station, commander.Selected[0]);

        // Non-additive click on shipA replaces station with shipA
        Assert.True(commander.SelectAt(zone, shipA, faction, new float2(100, 0), 24f, false, Project, planeY, shipOffset, orbitalOffset));
        Assert.Single(commander.Selected);
        Assert.Same(shipA, commander.Selected[0]);
    }

    [Fact]
    public void SelectInRectNormalizesReversedCornersAndSelectsMixedShipsAndStations()
    {
        var cache = OpenCache();
        var (items, zone, shipHull, stationHull) = SetupFixture(cache);

        var faction = new Faction { Name = "Blue" };
        var shipIn = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = faction, Position = new float3(50, 0, 50) };
        var shipOut = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = faction, Position = new float3(300, 0, 300) };
        var stationIn = new OrbitalEntity(items, zone, MintHull(items, stationHull), default, new EntitySettings()) { Faction = faction, Position = new float3(80, 0, 20) };

        zone.Admit(shipIn, piloted: false);
        zone.Admit(shipOut, piloted: true);
        zone.Admit(stationIn, piloted: false);

        float2? Project(float3 world) => new float2(world.x, world.z);
        var commander = new TacticalCommander();

        // Start with shipOut selected
        Assert.True(commander.SelectAt(zone, shipIn, faction, new float2(300, 300), 10f, false, Project, 0f, 0.2f, 0.1f));
        Assert.Single(commander.Selected);

        // Drag from bottom-right (120, 0) to top-left (10, 100) with additive=false replaces shipOut
        var count = commander.SelectInRect(zone, shipIn, faction, new float2(120, 0), new float2(10, 100), false, Project, 0f, 0.2f, 0.1f);
        Assert.Equal(2, count);
        Assert.Equal(2, commander.Selected.Count);
        Assert.Contains(shipIn, commander.Selected);
        Assert.Contains(stationIn, commander.Selected);
        Assert.DoesNotContain(shipOut, commander.Selected);

        // Additive box-select around shipOut keeps shipIn + stationIn and adds shipOut
        var addCount = commander.SelectInRect(zone, shipIn, faction, new float2(350, 350), new float2(250, 250), true, Project, 0f, 0.2f, 0.1f);
        Assert.Equal(1, addCount);
        Assert.Equal(3, commander.Selected.Count);
        Assert.Contains(shipOut, commander.Selected);
    }

    [Fact]
    public void HiddenZoneEntityAndMultiSoloSideshipExclusion()
    {
        var cache = OpenCache();
        var (items, zone, shipHull, _) = SetupFixture(cache);

        var solo1 = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { IsPlayerShip = true, Position = new float3(0, 0, 0) };
        var solo2 = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { IsPlayerShip = true, Position = new float3(40, 0, 0) };
        var hiddenEnemy = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = new Faction { Name = "Red" }, Position = new float3(200, 0, 0) };

        zone.Admit(solo1, piloted: false);
        zone.Admit(solo2, piloted: false);
        zone.Admit(hiddenEnemy, piloted: false);

        // Even if solo1 somehow had solo2 in its VisibleEnemies, solo2 is on the same sideShips list and must be excluded.
        See(solo1, solo2);

        var contacts = new List<HostileContact>();
        var sideShips = new[] { solo1, solo2 };
        TacticalCommander.GetHostileContacts(zone, sideShips, contacts);
        Assert.Empty(contacts);

        // Clicking directly on hiddenEnemy's position issues MoveTo instead of FocusFire.
        var commander = new TacticalCommander();
        commander.SelectAt(zone, solo1, null, new float2(0, 0), 10f, false, w => w.xz, 0f, 0.2f, 0.1f);
        var dispatch = commander.IssueContextOrder(zone, solo1, null, new float2(200, 0), 24f, new float2(200, 0), false, w => w.xz, 0f, 0.2f);
        Assert.Equal(FleetOrderKind.MoveTo, dispatch.Kind);
        Assert.False(TacticalCommander.TryGetContactPosition(zone, solo1, PilotView.Handle(hiddenEnemy), out _, sideShips));
    }

    [Fact]
    public void MixedIffOverrideFlightAndAllOverriddenSuppression()
    {
        var cache = OpenCache();
        var (items, zone, shipHull, _) = SetupFixture(cache);

        var blue = new Faction { Name = "Blue" };
        var red = new Faction { Name = "Red" };
        var shipA = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = blue, Position = new float3(0, 0, 0) };
        var shipB = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = blue, Position = new float3(50, 0, 0) };
        var enemy = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = red, Position = new float3(300, 0, 0) };

        zone.Admit(shipA, piloted: true);
        zone.Admit(shipB, piloted: true);
        zone.Admit(enemy, piloted: false);

        See(shipA, enemy);
        var enemyId = PilotView.Handle(enemy);
        var sideShips = new[] { shipA, shipB };

        // Mixed override: A marks friendly, B does not -> contact remains pickable for B
        shipA.SetIff(enemy, false);
        var contacts = new List<HostileContact>();
        TacticalCommander.GetHostileContacts(zone, sideShips, contacts);
        Assert.Single(contacts);
        Assert.Equal(enemyId, contacts[0].Id);

        Assert.False(TacticalCommander.TryGetContactPosition(zone, shipA, enemyId, out _));
        Assert.True(TacticalCommander.TryGetContactPosition(zone, shipB, enemyId, out var posB));
        Assert.Equal(new float2(300, 0), posB);

        var commander = new TacticalCommander();
        commander.SelectInRect(zone, shipA, blue, new float2(-10, -10), new float2(60, 10), false, w => w.xz, 0f, 0.2f, 0.1f);
        Assert.Equal(2, commander.Selected.Count);

        var dispatch = commander.IssueContextOrder(zone, shipA, blue, new float2(300, 0), 24f, new float2(300, 0), false, w => w.xz, 0f, 0.2f);
        Assert.Equal(FleetOrderKind.FocusFire, dispatch.Kind);
        Assert.Equal(1, dispatch.IssuedCount);
        Assert.Equal(1, dispatch.RefusedCount);
        Assert.Null(zone.OrderOf(shipA));
        Assert.Equal(FleetOrderKind.FocusFire, zone.OrderOf(shipB)?.Kind);

        // All-overridden: B also marks friendly -> contact suppressed completely
        shipB.SetIff(enemy, false);
        TacticalCommander.GetHostileContacts(zone, sideShips, contacts);
        Assert.Empty(contacts);
    }

    [Fact]
    public void TryGetContactPositionMatchesZoneIsValidFocusFireTarget()
    {
        var cache = OpenCache();
        var (items, zone, shipHull, _) = SetupFixture(cache);

        var flightFaction = new Faction { Name = "FlightSide" };
        var driverFaction = new Faction { Name = "DriverSide" };
        var red = new Faction { Name = "Red" };

        var flightLead = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = flightFaction, Position = new float3(0, 0, 0) };
        var flightWing = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = flightFaction, Position = new float3(20, 0, 0) };
        var driverShip = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = driverFaction, Position = new float3(0, 0, 50) };
        var driverMate = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = driverFaction, Position = new float3(20, 0, 50) };
        var neutralShip = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Position = new float3(150, 0, 0) };
        var enemy = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = red, Position = new float3(400, 0, 0) };

        zone.Admit(flightLead, piloted: true);
        zone.Admit(flightWing, piloted: true);
        zone.Admit(driverShip, piloted: false);
        zone.Admit(driverMate, piloted: false);
        zone.Admit(neutralShip, piloted: false);
        zone.Admit(enemy, piloted: false);

        var driver = new StubSideDriver("driver-side");
        zone.ReplaceAgentWithDriver(driverShip, driver);
        zone.ReplaceAgentWithDriver(driverMate, driver);

        // Non-Picture VisibleEntities (SideTrack would return a track, Picture does NOT contain it) must be rejected.
        flightLead.VisibleEntities.Add(neutralShip);
        var neutralId = PilotView.Handle(neutralShip);
        Assert.NotNull(zone.FlightOf(flightLead).View.SideTrack(neutralId));
        Assert.False(TacticalCommander.TryGetContactPosition(zone, flightLead, neutralId, out _));
        Assert.False(zone.IssueOrder(flightLead, FleetOrder.FocusFire(neutralId)));

        // Friendly override on flight ship rejects TryGetContactPosition.
        See(flightWing, enemy);
        var enemyId = PilotView.Handle(enemy);
        Assert.True(TacticalCommander.TryGetContactPosition(zone, flightLead, enemyId, out var flightPos));
        Assert.Equal(new float2(400, 0), flightPos);
        flightLead.SetIff(enemy, false);
        Assert.False(TacticalCommander.TryGetContactPosition(zone, flightLead, enemyId, out _));

        // Driver branch: driverMate sees enemy, driverShip does not -> resolves with driverMates, rejects with friendly override.
        See(driverMate, enemy);
        var driverMates = new[] { driverShip, driverMate };
        Assert.False(TacticalCommander.TryGetContactPosition(zone, driverShip, enemyId, out _)); // solo check fails
        Assert.True(TacticalCommander.TryGetContactPosition(zone, driverShip, enemyId, out var driverPos, driverMates));
        Assert.Equal(new float2(400, 0), driverPos);
        Assert.True(zone.IssueOrder(driverShip, FleetOrder.FocusFire(enemyId)));

        driverShip.SetIff(enemy, false);
        Assert.False(TacticalCommander.TryGetContactPosition(zone, driverShip, enemyId, out _, driverMates));
        driverShip.SetIff(enemy, null);

        // Track loss drops TryGetContactPosition immediately.
        driverMate.VisibleEnemies.Remove(enemy);
        driverMate.VisibleEntities.Remove(enemy);
        Assert.False(TacticalCommander.TryGetContactPosition(zone, driverShip, enemyId, out _, driverMates));
    }

    [Fact]
    public void IssueContextOrderPrecedenceAndMixedSideCounts()
    {
        var cache = OpenCache();
        var (items, zone, shipHull, stationHull) = SetupFixture(cache);

        var blue = new Faction { Name = "Blue" };
        var red = new Faction { Name = "Red" };
        // Flagship admitted piloted:false (solo), wingman admitted piloted:true (Flight), station admitted piloted:false.
        var flagship = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = blue, IsPlayerShip = true, Position = new float3(0, 0, 0) };
        var wingman = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = blue, Position = new float3(30, 0, 0) };
        var station = new OrbitalEntity(items, zone, MintHull(items, stationHull), default, new EntitySettings()) { Faction = blue, Position = new float3(60, 0, 0) };
        var enemy = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = red, Position = new float3(250, 0, 0) };

        zone.Admit(flagship, piloted: false);
        zone.Admit(wingman, piloted: true);
        zone.Admit(station, piloted: false);
        zone.Admit(enemy, piloted: false);

        See(wingman, enemy);

        var commander = new TacticalCommander();
        commander.SelectInRect(zone, flagship, blue, new float2(-10, -10), new float2(100, 10), false, w => w.xz, 0f, 0.2f, 0.1f);
        Assert.Equal(3, commander.Selected.Count);

        // Right-click empty -> MoveTo (stations skipped)
        var move = commander.IssueContextOrder(zone, flagship, blue, new float2(500, 500), 24f, new float2(500, 500), false, w => w.xz, 0f, 0.2f);
        Assert.Equal(FleetOrderKind.MoveTo, move.Kind);
        Assert.Equal(new float2(500, 500), move.Point);
        Assert.Equal(2, move.IssuedCount);
        Assert.Equal(0, move.RefusedCount);
        Assert.Equal(FleetOrderKind.MoveTo, zone.OrderOf(flagship)?.Kind);
        Assert.Equal(FleetOrderKind.MoveTo, zone.OrderOf(wingman)?.Kind);

        // Right-click visible contact -> FocusFire (wingman accepts, solo flagship without vision refuses, station skipped)
        var focus = commander.IssueContextOrder(zone, flagship, blue, new float2(252, 0), 24f, new float2(252, 0), false, w => w.xz, 0f, 0.2f);
        Assert.Equal(FleetOrderKind.FocusFire, focus.Kind);
        Assert.Equal(PilotView.Handle(enemy), focus.Target);
        Assert.Equal(1, focus.IssuedCount);
        Assert.Equal(1, focus.RefusedCount);
        Assert.Equal(FleetOrderKind.FocusFire, zone.OrderOf(wingman)?.Kind);
        Assert.Equal(FleetOrderKind.MoveTo, zone.OrderOf(flagship)?.Kind); // unchanged on refusal

        // forceRetreat -> Retreat even directly over a visible contact
        var retreat = commander.IssueContextOrder(zone, flagship, blue, new float2(250, 0), 24f, new float2(250, 0), true, w => w.xz, 0f, 0.2f);
        Assert.Equal(FleetOrderKind.Retreat, retreat.Kind);
        Assert.Equal(new float2(250, 0), retreat.Point);
        Assert.Equal(2, retreat.IssuedCount);
        Assert.Equal(0, retreat.RefusedCount);
        Assert.Equal(FleetOrderKind.Retreat, zone.OrderOf(flagship)?.Kind);
        Assert.Equal(FleetOrderKind.Retreat, zone.OrderOf(wingman)?.Kind);

        // forceRetreat with retreatFilter skips filtered-out ships without touching their existing orders
        var moveReset = commander.IssueContextOrder(zone, flagship, blue, new float2(100, 100), 24f, new float2(100, 100), false, w => w.xz, 0f, 0.2f);
        Assert.Equal(2, moveReset.IssuedCount);
        var filteredRetreat = commander.IssueContextOrder(
            zone, flagship, blue, new float2(250, 0), 24f, new float2(250, 0), true, w => w.xz, 0f, 0.2f,
            ship => !ReferenceEquals(ship, flagship));
        Assert.Equal(FleetOrderKind.Retreat, filteredRetreat.Kind);
        Assert.Equal(1, filteredRetreat.IssuedCount);
        Assert.Equal(1, filteredRetreat.RefusedCount);
        Assert.Equal(FleetOrderKind.MoveTo, zone.OrderOf(flagship)?.Kind);
        Assert.Equal(FleetOrderKind.Retreat, zone.OrderOf(wingman)?.Kind);
    }

    [Fact]
    public void TryIntersectMapPlaneAndPruneSelection()
    {
        // Ray from (10, 50, -20) aiming along (0, -1, 1) hits planeY=10 at t=40 -> (10, 20)
        Assert.True(TacticalCommander.TryIntersectMapPlane(new float3(10, 50, -20), new float3(0, -1, 1), 10f, out var hit));
        Assert.Equal(10f, hit.x, 3);
        Assert.Equal(20f, hit.y, 3);

        // Rejects parallel ray and behind-origin ray
        Assert.False(TacticalCommander.TryIntersectMapPlane(new float3(0, 50, 0), new float3(1, 0, 0), 0f, out _));
        Assert.False(TacticalCommander.TryIntersectMapPlane(new float3(0, 50, 0), new float3(0, 1, 0), 0f, out _));

        // PruneSelection drops removed and docked entities
        var cache = OpenCache();
        var (items, zone, shipHull, stationHull) = SetupFixture(cache);
        var faction = new Faction { Name = "Blue" };
        var keep = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = faction, Position = new float3(0, 0, 0) };
        var docked = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = faction, Position = new float3(10, 0, 0) };
        var removed = new Ship(items, zone, MintHull(items, shipHull), new EntitySettings()) { Faction = faction, Position = new float3(20, 0, 0) };
        var station = new OrbitalEntity(items, zone, MintHull(items, stationHull), default, new EntitySettings()) { Faction = faction, Position = new float3(100, 0, 0) };

        zone.Admit(keep, piloted: false);
        zone.Admit(docked, piloted: false);
        zone.Admit(removed, piloted: false);
        zone.Admit(station, piloted: false);

        var commander = new TacticalCommander();
        commander.SelectInRect(zone, keep, faction, new float2(-10, -10), new float2(30, 10), false, w => w.xz, 0f, 0.2f, 0.1f);
        Assert.Equal(3, commander.Selected.Count);

        docked.SetParent(station);
        zone.Remove(removed);
        commander.PruneSelection(zone);

        Assert.Single(commander.Selected);
        Assert.Same(keep, commander.Selected[0]);
    }
}
