/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using CultMath;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public abstract class EvasionFixture : RunStartFixture
{
    protected const float EvDt = 1f / 60f;
    protected const float SeamDt = 1f / 60f;
    protected const float TwoAiSeconds = 60f;

    // The quality the hand-fitted ships are staged at, so their measured constants do not ride the item stream.
    protected const float EvStagedQuality = .6f;

    // The Longinus's drive train, fitted by name: its cockpit and power and the generated Longinus's thrusters (two Large Drive
    // forward, two Rugged Drive on the flanks).
    protected static readonly (string design, int2 cell, ItemRotation rotation)[] EvLonginusDrive =
    {
        ("Cockpit 2x2", int2(2, 6), ItemRotation.None), ("Compact Reactor", int2(2, 4), ItemRotation.None),
        ("Large Drive", int2(1, 0), ItemRotation.Reversed), ("Large Drive", int2(3, 0), ItemRotation.Reversed),
        ("Rugged Drive", int2(2, 14), ItemRotation.CounterClockwise), ("Rugged Drive", int2(3, 14), ItemRotation.Clockwise),
    };

    // The Duel's guns on a Longinus: the drive train above, its Targeting Computer, and the Duel's guns, launchers and sensor.
    protected static ScenarioFit EvLonginus(ScenarioStage stage, string gun = "Cell Blaster", string second = null) => stage.Fit("Longinus", EvStagedQuality,
        EvLonginusDrive.Concat(new (string design, int2 cell, ItemRotation rotation)[]
        {
            ("Guided Missile Launcher", int2(0, 5), ItemRotation.None), ("Guided Missile Launcher", int2(5, 5), ItemRotation.None), (gun, int2(1, 8), ItemRotation.None),
            (second ?? gun, int2(4, 8), ItemRotation.None), ("Radiator", int2(2, 2), ItemRotation.CounterClockwise), ("Radiator", int2(3, 2), ItemRotation.Clockwise),
            ("Compact Sensor", int2(3, 10), ItemRotation.None), ("Capacitor", int2(1, 6), ItemRotation.None),
            ("Targeting Computer", int2(1, 7), ItemRotation.None), ("Cargo Bay", int2(2, 8), ItemRotation.None)
        }).ToArray());

    // The catalog's two generated ships, far apart in the fixture arena, at the fixture seed.
    protected (Zone arena, Ship longinus, Ship djinni) EvFleet()
    {
        Ship longinus = null, djinni = null;
        var scenario = new Scripted(false, stage =>
        {
            stage.Player(stage.Bare("Djinni"), float2(-50000, -50000));
            // The draw order is part of the fixture: the generator draws from the run's item stream, so the Djinni is fitted
            // first, then the Longinus, as the map's probe did (M23).
            djinni = stage.Place(stage.Generated("Djinni"), float2(-10000, -30000), facing: float2(0, 1)) as Ship;
            longinus = stage.Place(stage.Generated("Longinus"), float2(-30000, -30000), facing: float2(0, 1)) as Ship;
        });
        var (_, arena, _, failures) = Launch(scenario, Inputs(() => GalaxySeed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.NotNull(longinus);
        Assert.NotNull(djinni);
        return (arena, longinus, djinni);
    }

    // The two ships the flight tests measure, fitted by name and far apart in the fixture arena: EvDjinni's eight Talaria
    // and the Longinus's drive train (EvLonginusDrive: two Large Drives and two Talaria). Neither follows the catalog's census: the generator
    // draws from the run's item stream, so a catalog cut would change which gear a generated hull carried (sensor-catalog h1).
    protected (Zone arena, Ship longinus, Ship djinni) EvFitted()
    {
        Ship longinus = null, djinni = null;
        var scenario = new Scripted(false, stage =>
        {
            stage.Player(stage.Bare("Djinni"), float2(-50000, -50000));
            djinni = stage.Place(EvDjinni(stage), float2(-10000, -30000), facing: float2(0, 1)) as Ship;
            longinus = stage.Place(stage.Fit("Longinus", EvStagedQuality, EvLonginusDrive), float2(-30000, -30000), facing: float2(0, 1)) as Ship;
        });
        var (_, arena, _, failures) = Launch(scenario, Inputs(() => GalaxySeed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.NotNull(longinus);
        Assert.NotNull(djinni);
        return (arena, longinus, djinni);
    }

    // Idle long enough for stats and power to reach their idle state, then at rest, facing +y,
    // and, after three seconds of coasting, with nothing observed: the track forgets on its own.
    // The ship is stepped alone, so the zone's wells pull it while it idles; settling is about stats and power, so
    // it comes back to where it stood.
    protected static void EvSettle(Ship ship)
    {
        var stood = ship.Position.xz;
        ship.MovementDirection = float2(0, 0);
        EvFace(ship, float3(0, 0, 1));
        for (var step = 0; step < 180; step++) ship.Update(EvDt);
        ship.Position.xz = stood;
        ship.Velocity = float2(0, 0);
        ship.Direction = float2(0, 1);
    }

    // One of the fixed jinks, from rest facing +y: a square wave across the heading (the jink that crosses a shooter
    // nose-on) or along it (the one that crosses a shooter broadside), a new random direction each half-period, or a
    // turn-and-burn weave of +-60 degrees. Flown in Ship.Update; what the ship does is its own motion.
    protected enum EvJink { Lateral, Longitudinal, Random, Weave }

    protected static void EvFly(Ship ship, EvJink jink, float halfPeriod, float seconds)
    {
        var random = new System.Random(7);
        var steps = (int) Math.Round(seconds / EvDt);
        var phaseSteps = Math.Max(1, (int) Math.Round(halfPeriod / EvDt));
        float2 movement = float2(0, 0);
        float3 look = float3(0, 0, 1);
        for (var step = 0; step < steps; step++)
        {
            if (step % phaseSteps == 0)
            {
                var phase = step / phaseSteps;
                var side = phase % 2 == 0 ? 1f : -1f;
                switch (jink)
                {
                    case EvJink.Lateral:
                        movement = float2(side, 0);
                        break;
                    case EvJink.Longitudinal:
                        movement = float2(0, side);
                        break;
                    case EvJink.Random:
                        var angle = (float) (random.NextDouble() * 2 * Math.PI);
                        movement = float2(sin(angle), cos(angle));
                        break;
                    case EvJink.Weave:
                        movement = float2(0, 1);
                        look = float3(side * sin(radians(60)), 0, cos(radians(60)));
                        break;
                }
            }
            ship.MovementDirection = movement;
            EvFace(ship, look);
            ship.Update(EvDt);
        }
        ship.MovementDirection = float2(0, 0);
        EvFace(ship, float3(0, 0, 1));
    }

    // Ship.Update reads only Turn: facing a look direction is the aim plus the heading-to-demand law, asked each tick
    // (what Ship.Update's own steering pass did before the helm split).
    protected static void EvFace(Ship ship, float3 look)
    {
        ship.Aim = look;
        ship.Turn = Steering.Toward(ship, look.xz);
    }

    protected static float2 EvRight(Ship ship) => normalize(ship.Direction).Rotate(ItemRotation.Clockwise);

    // The best evasion a ship shows over the fixed jink set, against a shooter nose-on (along its heading) and one
    // broadside, at the authored window.
    protected static (float noseOn, float broadside) EvBest(Func<Ship> flightShip)
    {
        float noseOn = 0, broadside = 0;
        foreach (var jink in new[] { EvJink.Lateral, EvJink.Longitudinal, EvJink.Random, EvJink.Weave })
            foreach (var halfPeriod in new[] { .5f, 1f })
            {
                // A fresh ship each flight where the caller wants one: a ship keeps the track its last flight left.
                var ship = flightShip();
                EvSettle(ship);
                EvFly(ship, jink, halfPeriod, 4f);
                var flightNose = FireControl.Evasion(ship, normalize(ship.Direction));
                var flightSide = FireControl.Evasion(ship, EvRight(ship));
                var e = ship.Envelope;
                Console.WriteLine($"EVASION flight {ship.HullData.Name} {jink} {halfPeriod}: nose-on {flightNose:F2} broadside {flightSide:F2} rms x {ship.Manoeuvre.LateralRms(float2(1, 0)):F1} y {ship.Manoeuvre.LateralRms(float2(0, 1)):F1} envelope F{e.Forward:F0} R{e.Reverse:F0} L{e.Left:F0} Rt{e.Right:F0} CW{e.Clockwise:F2} CCW{e.CounterClockwise:F2} speed {length(ship.Velocity):F0}");
                noseOn = max(noseOn, flightNose);
                broadside = max(broadside, flightSide);
            }
        return (noseOn, broadside);
    }

    // Two shooters on opposite sides of the same target, 200 m away: one with a projectile gun and one with a laser
    // (a beam's authored velocity is 0, a flight time of zero). The target is the fitted Djinni, the catalog's one ship that strafes.
    protected sealed class EvRange
    {
        public Zone Arena;
        public Ship Gunner, Lasing, Target;
        public Weapon Gun, Laser, GunnerLaser;
    }

    // The target's fit, written out: the Djinni's own hardpoints filled with the Rugged Drive it is generated with, its
    // reactor, cockpit and radiators. What the evasion tests price is this ship's strafing, not whatever the generator
    // rolls for it from the galaxy.
    protected static ScenarioFit EvDjinni(ScenarioStage stage) => stage.Fit("Djinni", EvStagedQuality,
        ("Cockpit 2x2", int2(6, 3), ItemRotation.None), ("Compact Reactor", int2(6, 11), ItemRotation.None),
        ("Rugged Drive", int2(6, 0), ItemRotation.Reversed), ("Rugged Drive", int2(5, 1), ItemRotation.Reversed), ("Rugged Drive", int2(7, 1), ItemRotation.Reversed),
        ("Rugged Drive", int2(4, 4), ItemRotation.CounterClockwise), ("Rugged Drive", int2(4, 11), ItemRotation.CounterClockwise),
        ("Rugged Drive", int2(9, 4), ItemRotation.Clockwise), ("Rugged Drive", int2(9, 11), ItemRotation.Clockwise),
        ("Rugged Drive", int2(6, 14), ItemRotation.None),
        ("Radiator", int2(1, 4), ItemRotation.Reversed), ("Radiator", int2(3, 1), ItemRotation.Reversed),
        ("Radiator", int2(9, 1), ItemRotation.Reversed), ("Radiator", int2(11, 4), ItemRotation.Reversed));

    protected EvRange EvRangeLaunch()
    {
        Ship gunner = null, lasing = null, target = null;
        var scenario = new Scripted(false, stage =>
        {
            stage.Player(stage.Bare("Djinni"), float2(-50000, -50000));
            gunner = stage.Place(EvLonginus(stage, "Cell Blaster", "Long Laser"), float2(0, 0), facing: float2(0, 1)) as Ship;
            target = stage.Place(EvDjinni(stage), float2(0, 200), facing: float2(0, 1)) as Ship;
            lasing = stage.Place(EvLonginus(stage, "Long Laser"), float2(0, 400), facing: float2(0, -1)) as Ship;
        });
        var (_, arena, _, failures) = Launch(scenario, Inputs(() => GalaxySeed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        foreach (var shooter in new[] { gunner, lasing })
        {
            shooter.SetTarget(target);
            shooter.EntityInfoGathered[target] = 1f;
            // These tests price evasion, not the mount: the catalog's authored rates would price a 150 m/s crosser at 200 m
            // at nothing, so the guns follow anything here. EvasionTrackingTests sets the rates it means (EvMountRange).
            foreach (var weapon in shooter.GetBehaviors<Weapon>())
                weapon.WeaponData.Tracking = new PerformanceStat { Min = float.PositiveInfinity, Max = float.PositiveInfinity };
        }
        arena.Update(1f);
        Assert.True(gunner.VisibleEntities.Contains(target) && lasing.VisibleEntities.Contains(target), "fixture: the shooters see the target");
        var gun = gunner.GetBehaviors<Weapon>().First(weapon => weapon is AutoWeapon && weapon.Velocity > 100f);
        var laser = lasing.GetBehaviors<Weapon>().First(weapon => weapon is AutoWeapon && weapon.Velocity <= .01f);
        var gunnerLaser = gunner.GetBehaviors<Weapon>().First(weapon => weapon is AutoWeapon && weapon.Velocity <= .01f);
        return new EvRange { Arena = arena, Gunner = gunner, Lasing = lasing, Target = target, Gun = gun, Laser = laser, GunnerLaser = gunnerLaser };
    }

    // The target crossing at 150 m/s (or at the velocity given), either coasting or after two seconds of jinking, at the
    // same velocity, heading and place.
    protected static void EvCross(EvRange range, bool jinking, float2? velocity = null)
    {
        var target = range.Target;
        EvSettle(target);
        if (jinking) EvFly(target, EvJink.Lateral, .5f, 2f);
        target.Velocity = velocity ?? float2(150, 0);
        target.Direction = float2(0, 1);
        target.Position = float3(0, target.Position.y, 200);
    }

    // Two Longinus 2 * half apart (200 by default), facing each other, the bare player far away. Piloted ones get the
    // zone's pilot.
    protected (Zone arena, Ship east, Ship west) SeamPair(bool piloted, Action<ScenarioStage, Ship, Ship> more = null, float half = 100)
    {
        Ship east = null, west = null;
        var (_, arena, _, failures) = Launch(new Scripted(false, stage =>
        {
            stage.Player(stage.Bare("Djinni"), float2(-50000, -50000));
            east = stage.Place(EvLonginus(stage), float2(half, 0), facing: float2(-1, 0), piloted: piloted) as Ship;
            west = stage.Place(EvLonginus(stage), float2(-half, 0), facing: float2(1, 0), piloted: piloted) as Ship;
            more?.Invoke(stage, east, west);
        }));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        return (arena, east, west);
    }

    protected static object SeamState(Agent agent) =>
        typeof(Agent).GetField("_currentState", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(agent);

    protected static InstantWeapon SeamGun(Ship ship) =>
        Assert.IsAssignableFrom<InstantWeapon>(ship.Weapons.First(w => w.Item.Data.Name == "Cell Blaster"));

    protected static string R(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    // Everything the step decides, as text: the zone clock, each entity's pose and condition, and each shot resolved.
    protected static string Snapshot(Zone zone, List<string> shots)
    {
        var text = new StringBuilder(R(zone.Time));
        foreach (var entity in zone.Entities)
        {
            text.Append($"|{entity.Name} {R(entity.Position.x)},{R(entity.Position.z)} v{R(entity.Velocity.x)},{R(entity.Velocity.y)} " +
                        $"d{R(entity.Direction.x)},{R(entity.Direction.y)} w{R(entity.TurnRate)} h{R(entity.Hull.Durability)}");
            if (entity.Shield != null) text.Append($" s{R(entity.Shield.Progress)}");
            if (entity.Temperature != null)
            {
                var heat = 0f;
                foreach (var cell in entity.Temperature) heat += cell;
                text.Append($" t{R(heat)}");
            }
        }
        text.Append($"|shots {string.Join(",", shots)}");
        shots.Clear();
        return text.ToString();
    }

    protected static float SignedTurn(float2 before, float2 after) =>
        atan2(before.x * after.y - before.y * after.x, dot(before, after));

    // Two piloted fighters about 900 apart, each approaching the other, hostile both ways; the player bare, unpiloted
    // and far from the fight. Steps TwoAiSeconds at `dt` (the game's step by default) and returns the SHA-256 of the joined
    // snapshots, the hull each fighter ends with and the sim time a hull first reaches zero (TwoAiSeconds when none does).
    protected (string digest, bool bothPiloted, int hits, bool hullLost, float eastHull, float westHull, float firstKill, double stepSeconds) TwoAiFight(uint seed = GalaxySeed, float dt = SimClock.GameStep)
    {
        Ship east = null, west = null;
        var (_, arena, _, failures) = Launch(new Scripted(false, stage =>
        {
            stage.Player(stage.Bare("Djinni"), float2(-50000, -50000));
            east = stage.Place(EvLonginus(stage), float2(450, 0), facing: float2(-1, 0), piloted: true) as Ship;
            west = stage.Place(EvLonginus(stage), float2(-450, 0), facing: float2(1, 0), piloted: true) as Ship;
            stage.Approach(east, west);
            stage.Approach(west, east);
        }, seed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        east.SetIff(west, true);
        west.SetIff(east, true);
        var hullAtStart = east.Hull.Durability + west.Hull.Durability;
        var bothPiloted = arena.Agents.Any(agent => agent.Ship == east) && arena.Agents.Any(agent => agent.Ship == west);

        var shots = new List<string>();
        var hits = 0;
        using var _ = arena.ShotResolved.Subscribe(outcome =>
        {
            shots.Add($"{outcome.ShotId}:{outcome.Result}");
            if (outcome.Hit) hits++;
        });
        var history = new StringBuilder();
        var firstKill = TwoAiSeconds;
        var steps = (int) MathF.Round(TwoAiSeconds / dt);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var step = 0; step < steps; step++)
        {
            arena.Update(dt);
            history.Append(Snapshot(arena, shots)).Append('\n');
            if (firstKill == TwoAiSeconds && (east.Hull.Durability <= 0 || west.Hull.Durability <= 0)) firstKill = (step + 1) * dt;
        }
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(history.ToString()))).ToLowerInvariant();
        return (digest, bothPiloted, hits, east.Hull.Durability + west.Hull.Durability < hullAtStart, east.Hull.Durability, west.Hull.Durability, firstKill, clock.Elapsed.TotalSeconds);
    }

    protected static bool Bears(EquippedItem mount, Entity player, Entity target) => FireControl.InArc(mount, target.Position - player.Position);

    protected static List<EquippedItem> WeaponMounts(Entity ship) =>
        ship.Equipment.Where(item => item.Behaviors.OfType<Weapon>().Any()).ToList();

    protected static EquippedItem Carried(Entity ship, string design) => Assert.Single(ship.Equipment, item => item.Data.Name == design);

    protected static Weapon WeaponOf(EquippedItem mount) => mount.Behaviors.OfType<Weapon>().Single();

    protected static FireOutcome OutcomeOn(Entity shooter, EquippedItem mount, Entity target) => FireControl.Solve(WeaponOf(mount), mount, shooter, target).Outcome;
}
