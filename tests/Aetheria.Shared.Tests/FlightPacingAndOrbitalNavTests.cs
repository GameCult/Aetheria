/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using UniRx;
using Xunit;
using Xunit.Abstractions;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class FlightPacingAndOrbitalNavTests
{
    private readonly ITestOutputHelper _output;

    public FlightPacingAndOrbitalNavTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void AccelerateNeverThrustsForwardWhenFacingAwayFromDeltaV()
    {
        using var cache = TestCatalog.OpenReadOnly();
        var ship = RestoredHullsTests.BuildThrustedShip(cache, "Longinus");
        var agent = new Agent(ship, FactionDoctrine.Default(ship.ItemManager.GameplaySettings).Combatant);
        ship.Direction = float2(0, 1);
        ship.Velocity = float2.zero;

        foreach (var targetVel in new[] { float2(0, -100), float2(40, -90), float2(-40, -90), float2(100, -1) })
        {
            agent.Accelerate(targetVel, noTurn: false);
            PilotApplier.Apply(ship);
            Assert.Equal(0f, ship.MovementDirection.y);
            Assert.Equal(0f, ship.MovementDirection.x);
        }

        // Facing within 90 deg of deltaV applies max(0, dot)^2 forward thrust.
        agent.Accelerate(normalize(float2(1, 1)) * 100f, noTurn: false);
        PilotApplier.Apply(ship);
        var expected = pow(dot(float2(0, 1), normalize(float2(1, 1))), 2f);
        Assert.Equal(expected, ship.MovementDirection.y, 4);

        // Hysteresis keeps main-drive burn active across the 20 u/s boundary down to 8 u/s
        // so MoveTo/Accelerate do not snap Turn 180 deg back and forth.
        ship.Command.Turn = TurnCommand.OfRate(.12f);
        agent.Accelerate(float2(19, 0), noTurn: false);
        PilotApplier.Apply(ship);
        Assert.NotEqual(.12f, ship.Turn);

        // Dropping at or below 8 u/s releases main-drive burn back to caller Turn.
        ship.Command.Turn = TurnCommand.OfRate(.12f);
        agent.Accelerate(float2(8, 0), noTurn: false);
        PilotApplier.Apply(ship);
        Assert.Equal(.12f, ship.Turn);
    }

    [Fact]
    public void HeavyHullTurnsHeavierThanLightHullAndSettlesWithoutOvershoot()
    {
        using var cache = TestCatalog.OpenReadOnly();
        var light = RestoredHullsTests.BuildThrustedShip(cache, "Longinus");
        var heavy = RestoredHullsTests.BuildThrustedShip(cache, "Djinni");
        light.Update(.02f);
        heavy.Update(.02f);

        Assert.True(heavy.Mass > 10000f, $"expected heavy Djinni mass, got {heavy.Mass}");
        Assert.True(Thruster.HullTorqueScale(heavy) < 0.6f, $"expected heavy torque scale < 0.6, got {Thruster.HullTorqueScale(heavy)}");
        Assert.True(heavy.Envelope.Clockwise < light.Envelope.Clockwise * 0.7f,
            $"heavy yaw {heavy.Envelope.Clockwise:0.###} rad/s should be noticeably lower than light {light.Envelope.Clockwise:0.###} rad/s");

        // Turn heavy hull 60 deg clockwise and verify monotonic settling with zero overshoot oscillation.
        var targetHeading = normalize(float2(sin(radians(60f)), cos(radians(60f))));
        heavy.Direction = float2(0, 1);
        var overshoots = 0;
        var prevSigned = 0f;
        for (var i = 0; i < 250; i++)
        {
            var dir = normalize(heavy.Direction);
            var signed = atan2(dot(targetHeading, dir.Rotate(ItemRotation.Clockwise)), dot(targetHeading, dir));
            if (i > 0 && prevSigned > 0.002f && signed < -0.002f) overshoots++;
            if (i > 0 && prevSigned < -0.002f && signed > 0.002f) overshoots++;
            prevSigned = signed;

            heavy.Command.Turn = TurnCommand.Toward(targetHeading);
            PilotApplier.Apply(heavy);
            heavy.Update(.02f);
        }

        var finalErrorDeg = degrees(acos(clamp(dot(normalize(heavy.Direction), targetHeading), -1f, 1f)));
        Assert.Equal(0, overshoots);
        Assert.True(finalErrorDeg < 1.0f, $"expected < 1 deg error, got {finalErrorDeg:0.###} deg");
    }

    [Fact]
    public void DjinniEscapesDeepPlanetWellByProgradeSpiralAtShippedThrustScale()
    {
        using var cache = TestCatalog.OpenReadOnly();
        var settings = TestCatalog.AuthoredGameplaySettings();
        Assert.InRange(settings.ThrustScale, 0.09f, 0.16f);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var planetSettings = TestCatalog.AuthoredPlanetSettings();
        // Steep planetary well (~8.3 u/s^2 peak pull at r=60, matching deep rocky worlds up to 9.65 u/s^2).
        planetSettings.WellStrength = new ExponentialCurve { Exponent = 1f, Multiplier = 0f, Constant = 1000f };
        planetSettings.RocheLimit = new ExponentialCurve { Exponent = 1f, Multiplier = 0f, Constant = 60f };

        var planetOrbitKey = new CultRecordKey("planet-orbit");
        var planetBodyKey = new CultRecordKey("planet-body");
        var pack = new ZonePack
        {
            Radius = 4000f,
            Orbits = new List<CultRecordRef<OrbitData>> { new CultRecordRef<OrbitData>(planetOrbitKey) },
            Planets = new List<CultRecordRef<BodyData>> { new CultRecordRef<BodyData>(planetBodyKey) },
        };
        var orbitData = new OrbitData { Distance = 0f, FixedPosition = float2.zero };
        var bodyData = new PlanetData { Mass = 4000f, Orbit = new CultRecordRef<OrbitData>(planetOrbitKey) };

        using var dir = new TempDirectory();
        using var localCache = TestCatalog.OpenCopy(dir.Path, withRunStore: true);
        localCache.UpsertAsync(typeof(OrbitData), orbitData, planetOrbitKey).GetAwaiter().GetResult();
        localCache.UpsertAsync(typeof(BodyData), bodyData, planetBodyKey).GetAwaiter().GetResult();
        localCache.FlushAsync().GetAwaiter().GetResult();

        var ledger = new ProvenanceLedger();
        for (var i = 1; i <= 64; i++) ledger.Lots[i] = new Lot { Origin = new Attributed(), Quality = .5f };
        var localItems = new ItemManager(1u, localCache, ledger, settings, _ => { });
        var zone = new Zone(localItems, planetSettings, pack, new GalaxyZone { Name = "WellTest" }, null);

        var djinni = BuildHaulerInZone(localCache, localItems, zone, settings, "Djinni");
        zone.Admit(djinni, piloted: true);
        djinni.Position = float3(90f, 0f, 0f);
        djinni.Velocity = float2(0f, 25f);
        djinni.Direction = float2(0f, 1f);
        djinni.Update(0.02f);

        var localPull = length(zone.GetForce(djinni.Position.xz));
        var forwardAccel = djinni.Envelope.Forward;
        _output.WriteLine($"Djinni well start: r={length(djinni.Position.xz):0.#} pull={localPull:0.###} u/s^2, forwardAccel={forwardAccel:0.###} u/s^2, mass={djinni.Mass:0.#}");
        Assert.True(localPull > forwardAccel, $"fixture must trap Djinni: pull={localPull:0.###} <= accel={forwardAccel:0.###}");

        var agent = zone.Agents.Single(a => ReferenceEquals(a.Ship, djinni));
        var move = new MoveToPointState(agent) { Point = float2(2500f, 0f) };
        agent.Transition(move);

        // First tick should command a prograde tangential spiral, not pure radial thrust.
        var initialDesired = OrbitalNavigation.DesiredVelocity(djinni, move.Point, float2.zero, agent.TopSpeed, false);
        var radial = normalize(djinni.Position.xz);
        var tangentDot = abs(dot(normalize(initialDesired), float2(-radial.y, radial.x)));
        Assert.True(tangentDot > 0.7f, $"expected tangential prograde spiral, got tangentDot={tangentDot:0.###}");

        var minRadius = float.MaxValue;
        var maxRadius = 0f;
        for (var i = 0; i < 6000; i++) // up to 120s sim time
        {
            zone.Update(0.02f);
            var r = length(djinni.Position.xz);
            if (r < minRadius) minRadius = r;
            if (r > maxRadius) maxRadius = r;
            if (r > 900f) break;
        }
        _output.WriteLine($"Djinni well flight: minR={minRadius:0.#}, maxR={maxRadius:0.#}, endR={length(djinni.Position.xz):0.#}");
        Assert.True(maxRadius > 900f, $"Djinni failed to spiral out of deep well: maxR={maxRadius:0.#}");
    }

    private static Ship BuildHaulerInZone(CultCache cache, ItemManager items, Zone zone, GameplaySettings settings, string hullName)
    {
        var hull = cache.GetByName<HullData>(hullName);
        var thrusterDesigns = cache.GetAll<GearData>()
            .Where(g => g.Hardpoint == HardpointType.Thruster)
            .OrderBy(g => g.Behaviors.OfType<ThrusterData>().First().Thrust.Max)
            .ToArray();
        var hullItem = new EquippableItem { Data = cache.RefOf<ItemData>(hull), Durability = hull.Durability, Lot = 1 };
        var ship = new Ship(items, zone, hullItem, settings.DefaultEntitySettings);
        var lot = 2;
        var forwardCount = 0;
        foreach (var hardpoint in hull.Hardpoints.Where(h => h.Type == HardpointType.Thruster))
        {
            if (hardpoint.Rotation == ItemRotation.None && forwardCount >= 1) continue;
            var design = thrusterDesigns.First(hardpoint.IsFilledBy);
            Assert.True(ship.TryEquip(new EquippableItem { Data = cache.RefOf<ItemData>(design), Durability = design.Durability, Lot = lot++ }, hardpoint.Position));
            if (hardpoint.Rotation == ItemRotation.None) forwardCount++;
        }
        var reactorHp = hull.Hardpoints.FirstOrDefault(h => h.Type == HardpointType.Reactor);
        if (reactorHp != null)
        {
            var reactor = cache.GetAll<GearData>().First(reactorHp.IsFilledBy);
            Assert.True(ship.TryEquip(new EquippableItem { Data = cache.RefOf<ItemData>(reactor), Durability = reactor.Durability, Lot = lot++ }, reactorHp.Position));
        }
        return ship;
    }

    [Fact]
    public void CombatPacingShieldReservesAndWeaponOutliersAreWithinBand()
    {
        using var cache = TestCatalog.OpenReadOnly();
        var lightShield = cache.GetByName<GearData>(ShieldCatalog.Light).Behaviors.OfType<ShieldData>().Single();
        var heavyShield = cache.GetByName<GearData>(ShieldCatalog.Heavy).Behaviors.OfType<ShieldData>().Single();

        // Ruling cut-t13a-combat-pace-levers: Light/Heavy shield reserves boosted ~2.5-3x (from 45/173 eff dmg).
        var lightEffMax = lightShield.Capacity.Max / lightShield.EnergyUsage.Max;
        var heavyEffMax = heavyShield.Capacity.Max / heavyShield.EnergyUsage.Max;
        _output.WriteLine($"Shield effective dmg max: Light={lightEffMax:0.#}, Heavy={heavyEffMax:0.#}");
        Assert.InRange(lightEffMax, 110f, 150f);
        Assert.InRange(heavyEffMax, 430f, 540f);

        // Ruling cut-t13a-combat-pace-levers: weapon maxDPS outliers clamped (Autocannon & Guided Missile raised,
        // Slug Rifle / Long Slug Rifle / Cell Blaster / Cluster Cannon / Heavy Beam / Light Laser reined in).
        foreach (var item in cache.GetAll<GearData>())
        {
            var w = item.Behaviors.OfType<WeaponData>().FirstOrDefault();
            if (w == null || item.Name.StartsWith("Smoke ")) continue;
            var midRange = (w.MinRange.Max + w.Range.Max) * 0.5f;
            var ratedDps = w.RatedRangeDamagePerSecond(midRange);
            Assert.True(ratedDps <= 350f, $"{item.Name} rated DPS {ratedDps:0.#} exceeds 350 DPS cap");
            if (w is InstantWeaponData iw && iw.Cooldown.Max > 0f)
            {
                var cycle = iw is ChargedWeaponData cw ? iw.Cooldown.Max + cw.ChargeTime.Max : iw.Cooldown.Max;
                var burstDps = iw.Damage.Max / cycle;
                Assert.True(burstDps <= 350f, $"{item.Name} burst DPS {burstDps:0.#} exceeds 350 DPS cap");
            }
        }

        var autocannon = cache.GetByName<GearData>("Autocannon").Behaviors.OfType<InstantWeaponData>().Single();
        var gml = cache.GetByName<GearData>("Guided Missile Launcher").Behaviors.OfType<InstantWeaponData>().Single();
        Assert.True(autocannon.Damage.Max / autocannon.Cooldown.Max >= 100f, "Autocannon raised out of 9 DPS floor");
        Assert.True(gml.Damage.Max / gml.Cooldown.Max >= 35f, "Guided Missile Launcher raised out of 6 DPS floor");
    }

    private sealed class HeadlessDuelScenario : Scenario
    {
        public override string Name => "HeadlessDuel";
        public override string Id => "headless-duel";
        public override string Brief => "Two piloted shielded Longinus fighters in a headless duel.";
        public override uint Seed => 104;
        public override bool Ambient => false;
        public Ship Red, Blue;

        public override Galaxy Generate(GalaxyStage stage) => stage.Cast(DemoTerminus.Cast);

        public override void Stage(ScenarioStage stage)
        {
            var fighter = stage.Fit("Longinus",
                ("Cockpit 2x2", int2(2, 6), ItemRotation.None),
                ("Large Drive", int2(1, 0), ItemRotation.Reversed),
                ("Large Drive", int2(3, 0), ItemRotation.Reversed),
                ("Rugged Drive", int2(2, 14), ItemRotation.CounterClockwise),
                ("Rugged Drive", int2(3, 14), ItemRotation.Clockwise),
                ("Compact Reactor", int2(2, 4), ItemRotation.None),
                ("Light Laser", int2(1, 8), ItemRotation.None),
                ("Light Laser", int2(4, 8), ItemRotation.None),
                ("Radiator", int2(2, 2), ItemRotation.CounterClockwise),
                ("Radiator", int2(3, 2), ItemRotation.Clockwise),
                ("Compact Sensor", int2(3, 10), ItemRotation.None),
                ("Capacitor", int2(1, 5), ItemRotation.None),
                ("Fire Control Array", int2(1, 6), ItemRotation.Clockwise));

            stage.Player(stage.Bare("Djinni"), float2(-50000, -50000));
            Red = stage.Place(fighter, float2(-450, 0), facing: float2(1, 0), stance: ScenarioStance.Neutral, piloted: true) as Ship;
            Blue = stage.Place(fighter, float2(450, 0), facing: float2(-1, 0), stance: ScenarioStance.Hostile, piloted: true) as Ship;
        }
    }

    [Fact]
    public void HeadlessDuelTtkStaysInTacticalBand()
    {
        using var dir = new TempDirectory();
        using var cache = TestCatalog.OpenCopy(dir.Path, withRunStore: true);
        var settings = TestCatalog.AuthoredGameplaySettings();
        var planetSettings = TestCatalog.AuthoredPlanetSettings();
        var zoneSettings = TestCatalog.TutorialZoneSettings();
        var scenario = new HeadlessDuelScenario();
        var authored = AuthoredSettings.Load(TestCatalog.FindRepoRoot());
        var galaxy = RunStart.Generate(scenario, new GalaxyStage(
            authored.Read<SectorGenerationSettings>("SectorGenerationSettings"),
            authored.Read<SectorBackgroundSettings>("SectorBackgroundSettings"),
            authored.Read<SectorBackgroundSettings>("CastBackgroundSettings"),
            cache, _ => { }, null, () => scenario.Seed));
        var items = new ItemManager(RunStart.ItemSeed(galaxy, 0), cache, new ProvenanceLedger(), settings, _ => { });
        RunStart.GenerateArena(items, zoneSettings, planetSettings, galaxy, scenario);
        var zone = RunStart.BuildArena(items, planetSettings, galaxy);
        var failures = new List<string>();
        var staged = RunStart.Stage(items, zone, scenario, null, failures);
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.NotNull(staged);
        var a = scenario.Red;
        var b = scenario.Blue;
        a.Faction = new Faction { Name = "Red" };
        b.Faction = new Faction { Name = "Blue" };
        a.SetIff(b, true);
        b.SetIff(a, true);

        var ttk = 0f;
        const float dt = 0.05f;
        var shotsFired = 0;
        zone.ShotCommitted.Subscribe(_ => shotsFired++);
        while (ttk < 90f && a.Hull.Durability > 0f && b.Hull.Durability > 0f)
        {
            if (!a.VisibleEntities.Contains(b)) a.VisibleEntities.Add(b);
            if (!a.VisibleEnemies.Contains(b)) a.VisibleEnemies.Add(b);
            a.EntityInfoGathered[b] = 1f;
            if (!b.VisibleEntities.Contains(a)) b.VisibleEntities.Add(a);
            if (!b.VisibleEnemies.Contains(a)) b.VisibleEnemies.Add(a);
            b.EntityInfoGathered[a] = 1f;

            zone.Update(dt);
            ttk += dt;
        }
        var aDead = a.Hull.Durability <= 0f;
        var bDead = b.Hull.Durability <= 0f;
        _output.WriteLine($"Longinus vs Longinus (2x Light Laser) TTK={ttk:0.##}s shots={shotsFired} (aDead={aDead}, bDead={bDead}, aHP={a.Hull.Durability:0.#}, bHP={b.Hull.Durability:0.#})");
        Assert.True(shotsFired > 0, "ships must exchange fire");
        Assert.True(aDead || bDead, "duel did not conclude within 90s");
        Assert.InRange(ttk, 10f, 30f);
    }
}
