/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CultMath;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class WeaponAndPilotControlTests : CombatFixture
{
    // ---- PilotSeamPlayer shield toggle ----

    [Fact]
    public void TheShieldSwitchIsAPressAtTheStep()
    {
        var e = Build(TestSettings(), SolidShape(21, 3), equipShield: true);
        var shield = e.Target.Shield;
        Assert.NotNull(shield);
        Assert.True(shield.Item.Enabled.Value);

        e.Target.Command.ToggleShield();
        Assert.True(shield.Item.Enabled.Value, "nothing lands before the step");
        e.Zone.Update(.1f);
        Assert.False(shield.Item.Enabled.Value);
        e.Zone.Update(.1f);
        Assert.False(shield.Item.Enabled.Value, "the press is not replayed");

        e.Target.Command.ToggleShield();
        e.Target.Command.ToggleShield();
        e.Zone.Update(.1f);
        Assert.False(shield.Item.Enabled.Value, "two presses in a step cancel");
        e.Target.Command.ToggleShield();
        e.Zone.Update(.1f);
        Assert.True(shield.Item.Enabled.Value);
    }

    // ---- Beam cadence, headless OnFire, arc gates, deactivation & death ----

    [Fact]
    public void BeamRollsPerInterval()
    {
        var r = BuildRig(beam: true, damage: 10f, range: 1000f, beamResolveInterval: .25f);
        var outcomes = new List<ShotOutcome>();
        r.Zone.ShotResolved.Subscribe(outcomes.Add);

        r.Gun.Weapon.Activate();
        for (var i = 0; i < 8; i++) r.Zone.Update(.125f);

        Assert.Equal(4, outcomes.Count);
        Assert.All(outcomes, o => Assert.True(o.Hit));
    }

    [Fact]
    public void CargoAmmoBeamFiresOnTickThatConsumesRound()
    {
        var r = BuildRig(beam: true, crates: 1, magazine: 1, damage: 10f, range: 1000f, beamResolveInterval: .25f);
        var outcomes = new List<ShotOutcome>();
        r.Zone.ShotResolved.Subscribe(outcomes.Add);

        r.Gun.Weapon.Activate();
        // _ammoInterval starts at 0 and AmmoInterval defaults to 1s: tick 1 (0.25s) consumes the sole crate and must still fire;
        // ticks 2-4 run on the remaining interval.
        for (var i = 0; i < 4; i++) r.Zone.Update(.25f);

        Assert.Equal(4, outcomes.Count);
        Assert.All(outcomes, o => Assert.True(o.Hit));
        Assert.Null(r.Shooter.FindItemInCargo(((WeaponData) r.Gun.Weapon.Data).AmmoType.Key));

        // Tick 5 (1.25s) finds no cargo and skips firing.
        r.Zone.Update(.25f);
        Assert.Equal(4, outcomes.Count);
    }

    [Fact]
    public void InstantWeaponFiresWithoutAnyOnFireSubscriber()
    {
        var e = Build(TestSettings(), SolidShape(5, 5), damage: 10, velocity: 0);
        e.Shooter.SetTarget(TargetRef.None);
        Aim(e, float2(0, 1));

        var resolved = 0;
        e.Zone.ShotResolved.Subscribe(_ => resolved++);
        e.Weapon.Activate();
        e.Zone.Update(.016f);

        Assert.Equal(1, resolved);
    }

    [Fact]
    public void ConstantWeaponObeysArc()
    {
        var r = BuildRig(beam: true, firingArc: 60f, range: 1000f);
        r.Shooter.Position = float3.zero;
        r.Target.Position = float3(100, 0, 0);
        r.Shooter.Aim = float3(0, 0, -1);

        var beam = (ConstantWeapon) r.Gun.Weapon;
        beam.Activate();
        Assert.True(beam.Firing);
        Assert.Equal(0f, beam.PowerRequest(.1f));

        var resolved = 0;
        r.Zone.ShotResolved.Subscribe(_ => resolved++);
        r.Zone.Update(.1f);

        Assert.False(beam.Firing);
        Assert.Equal(0f, beam.PowerRequest(.1f));
        Assert.Equal(0, resolved);
    }

    [Fact]
    public void PlayerTriggerObeysArcGate()
    {
        var e = Build(TestSettings(firingArc: 60), SolidShape(5, 5), damage: 10, velocity: 0, shooterPosition: float3.zero);
        e.Target.Position = float3(100, 0, 0);
        e.Shooter.Aim = float3(0, 0, -1);

        var resolved = 0;
        e.Zone.ShotResolved.Subscribe(_ => resolved++);
        e.Weapon.Activate();
        e.Zone.Update(.1f);

        Assert.Equal(0, resolved);
    }

    [Fact]
    public void DeathRemovesShipFromSimulation()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), damage: 10000, velocity: 0, hullDurability: 5);
        SafeAssert.In(e.Zone, e.Target);
        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        e.Zone.Update(.1f);

        Assert.True(e.Target.Hull.Durability < .01f);
        SafeAssert.NotIn(e.Zone, e.Target);
    }

    [Fact]
    public void DeadEntityDoesNotUpdate()
    {
        var e = Build(TestSettings(), SolidShape(5, 5));
        e.Target.SetTarget(e.Shooter);
        e.Zone.Update(.1f);
        var rangeBeforeDeath = e.Target.TargetRange;

        e.Target.Deactivate();
        Assert.False(e.Target.Active);

        e.Shooter.Position += float3(1000, 0, 0);
        e.Target.Update(.1f);
        Assert.Equal(rangeBeforeDeath, e.Target.TargetRange);
    }

    [Fact]
    public void LockWeaponOnDeactivatedEntityDoesNotThrow()
    {
        var r = BuildRig(lockWeapon: true, range: 1000f);
        r.Shooter.Update(.1f);

        r.Shooter.Deactivate();
        Assert.False(r.Shooter.Active);
        Assert.False(r.Shooter.EntityInfoGathered.Keys.Any(k => ReferenceEquals(k, r.Target)));
        Assert.True(ReferenceEquals(r.Target, r.Shooter.Target.Value.Entity));

        Assert.Null(Record.Exception(() => r.Shooter.Update(.1f)));
    }

    [Fact]
    public void DeathDeactivates()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5), damage: 10000, hullDurability: 5);
        Assert.True(e.Target.Active);

        FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        e.Zone.Update(.1f);

        Assert.True(e.Target.Hull.Durability < .01f);
        SafeAssert.NotIn(e.Zone, e.Target);
        Assert.False(e.Target.Active);
        Assert.Empty(e.Target.EntityInfoGathered);
        Assert.True(e.Target.VisibleEntities.Count == 0);
    }

    [Fact]
    public void TargetSurvivingDockDieUndockDoesNotCrashLockWeapon()
    {
        var r = BuildRig(lockWeapon: true, range: 1000f);
        r.Shooter.Update(.1f);

        r.Shooter.Deactivate();
        Assert.False(r.Shooter.Active);

        r.Zone.Remove(r.Target);

        r.Shooter.Activate();
        Assert.True(r.Shooter.Active);
        Assert.True(r.Shooter.Target.Value.IsNone);
        Assert.Null(Record.Exception(() => r.Shooter.Update(.1f)));
    }

    // ---- Refused rounds, charged/burst/auto triggers, Combat release, ammunition reload ----

    private sealed class Costs
    {
        public int Ammo;
        public float ChargeSpent;
        public int Wears;
        public float Heat;
        public bool Visible;
        public int Announced;
        public int Shots;
        public bool CanFire;
    }

    private Costs Pull(float range, bool single, bool viaTrigger, bool staleRange = false, bool auto = false)
    {
        var r = BuildRig(fuse: WeaponFuse.Proximity, blast: 30f, range: range, energy: 50f, heat: 5000f, visibility: 100f,
            magazine: 5, singleAmmoBurst: single, auto: auto);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var weapon = (InstantWeapon) r.Gun.Weapon;
        var capacitor = (InputCapacitor) typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(weapon);
        var costs = new Costs();
        r.Zone.ShotCommitted.Subscribe(_ => costs.Shots++);
        r.Shooter.ItemDamage.Subscribe(t => { if (t.Item1 == r.Gun.Item) costs.Wears++; });
        weapon.OnFire += _ => costs.Announced++;
        capacitor.AddCharge(1000f);
        var chargeBefore = capacitor.Charge;
        var heatBefore = r.Gun.Item.Temperature;
        var ammoBefore = weapon.Ammo;
        Assert.True(chargeBefore > 0f && ammoBefore == 5);

        if (staleRange) typeof(Weapon).GetProperty("Range").GetSetMethod(true).Invoke(weapon, new object[] { 100f });
        if (auto)
        {
            typeof(Weapon).GetField("_firing", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(weapon, true);
            typeof(InstantWeapon).GetField("_cooldown", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(weapon, -1f);
        }
        else if (viaTrigger) weapon.Activate();
        else typeof(InstantWeapon).GetField("_burstRemaining", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(weapon, 1);
        r.Zone.Update(.01f);

        costs.Ammo = ammoBefore - weapon.Ammo;
        costs.ChargeSpent = chargeBefore - capacitor.Charge;
        costs.Heat = r.Gun.Item.Temperature - heatBefore;
        costs.Visible = r.Shooter.VisibilitySources.TryGetValue(weapon, out var v) && v.Spectrum.Total > 1f;
        costs.CanFire = weapon.CanFire;
        return costs;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void ARefusedDiscreteRoundCostsNothing(bool single, bool viaTrigger)
    {
        var fired = Pull(40f, single, viaTrigger);
        Assert.Equal(1, fired.Shots);
        Assert.Equal(1, fired.Ammo);
        Assert.True(fired.ChargeSpent > 1f && fired.Wears > 0 && fired.Heat > 0f && fired.Visible && fired.Announced == 1);

        var refused = Pull(29.5f, single, viaTrigger);
        Assert.Equal(0, refused.Shots);
        Assert.Equal(0, refused.Ammo);
        Assert.Equal(0f, refused.ChargeSpent);
        Assert.Equal(0, refused.Wears);
        Assert.True(fired.Heat - refused.Heat > 5f);
        Assert.False(refused.Visible);
        Assert.Equal(0, refused.Announced);
    }

    private (int Shots, int Wears, float Request, bool Visible, float Heat, int Stops, bool Firing) Burn(float range)
    {
        var r = BuildRig(beam: true, fuse: WeaponFuse.Proximity, blast: 30f, range: range, energy: 50f, heat: 5000f, visibility: 100f);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var weapon = (ConstantWeapon) r.Gun.Weapon;
        int wears = 0, stops = 0, shots = 0;
        r.Zone.ShotResolved.Subscribe(_ => shots++);
        r.Shooter.ItemDamage.Subscribe(t => { if (t.Item1 == r.Gun.Item) wears++; });
        weapon.OnStopFiring += () => stops++;
        var heatBefore = r.Gun.Item.Temperature;

        weapon.Activate();
        var request = weapon.PowerRequest(.1f);
        for (var i = 0; i < 5; i++) r.Zone.Update(.1f);

        var visible = r.Shooter.VisibilitySources.TryGetValue(weapon, out var v) && v.Spectrum.Total > 1f;
        return (shots, wears, request, visible, r.Gun.Item.Temperature - heatBefore, stops, weapon.Firing);
    }

    [Fact]
    public void ARefusedBeamCostsNothing()
    {
        var fired = Burn(40f);
        Assert.True(fired.Shots > 0 && fired.Wears > 0 && fired.Request > 0f && fired.Visible && fired.Heat > 0f);

        var refused = Burn(29.5f);
        Assert.Equal(0, refused.Shots);
        Assert.Equal(0, refused.Wears);
        Assert.Equal(0f, refused.Request);
        Assert.False(refused.Visible);
        Assert.True(fired.Heat - refused.Heat > 5f);
        Assert.True(refused.Stops == 0 && !refused.Firing);
    }

    [Theory]
    [InlineData(40f, 1)]
    [InlineData(29.5f, 0)]
    public void ARefusedBeamNeverStarts(float range, int starts)
    {
        var r = BuildRig(beam: true, fuse: WeaponFuse.Proximity, blast: 30f, range: range);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var weapon = (ConstantWeapon) r.Gun.Weapon;
        var started = 0;
        weapon.OnStartFiring += () => started++;

        weapon.Activate();
        for (var i = 0; i < 5; i++) r.Zone.Update(.1f);

        Assert.Equal(starts, started);
        Assert.Equal(starts == 1, weapon.Firing);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void ARefusedBurstThatPassedTheTriggerOnAStaleRangeCostsNothing(bool single, bool auto)
    {
        var fired = Pull(40f, single, viaTrigger: true, staleRange: true, auto: auto);
        Assert.Equal(1, fired.Shots);
        Assert.False(fired.CanFire);

        var refused = Pull(29.5f, single, viaTrigger: true, staleRange: true, auto: auto);
        Assert.Equal(0, refused.Shots);
        Assert.Equal(0, refused.Ammo);
        Assert.Equal(0f, refused.ChargeSpent);
        Assert.Equal(0, refused.Announced);
        Assert.True(refused.CanFire);
    }

    private (int Starts, float Heat, bool Charging) Charge(float range)
    {
        var r = BuildRig(charged: true, fuse: WeaponFuse.Proximity, blast: 30f, range: range);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var starts = 0;
        weapon.OnStartCharging += () => starts++;
        var heatBefore = r.Gun.Item.Temperature;

        weapon.Activate();
        for (var i = 0; i < 3; i++) r.Zone.Update(.1f);
        return (starts, r.Gun.Item.Temperature - heatBefore, weapon.Progress > 0f);
    }

    [Fact]
    public void ARefusedChargedWeaponNeverStartsCharging()
    {
        var fired = Charge(40f);
        Assert.Equal(1, fired.Starts);
        Assert.True(fired.Heat > 0f);

        var refused = Charge(29.5f);
        Assert.Equal(0, refused.Starts);
        Assert.True(fired.Heat - refused.Heat > 5f);
    }

    [Fact]
    public void ATriggeredBurstIsNotReadyBeforeItsFirstRound()
    {
        var r = BuildRig(range: 100f);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var weapon = (InstantWeapon) r.Gun.Weapon;
        r.Zone.Update(.01f);
        Assert.True(weapon.CanFire);
        weapon.Activate();
        Assert.False(weapon.CanFire);
    }

    [Fact]
    public void AChargedWeaponPressedAgainBeforeItsReleasedRoundFliesStartsNoSecondCharge()
    {
        var r = BuildRig(charged: true, range: 100f);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var starts = 0;
        weapon.OnStartCharging += () => starts++;
        r.Zone.Update(.01f);
        weapon.Activate();
        for (var i = 0; i < 15; i++) r.Zone.Update(.1f);
        Assert.Equal(1, starts);

        weapon.Deactivate();
        weapon.Activate();
        r.Zone.Update(.1f);

        Assert.Equal(1, starts);
        Assert.False((bool) typeof(ChargedWeapon).GetField("_charging", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(weapon));
    }

    [Theory]
    [InlineData(100f, 15)]
    [InlineData(29.5f, 0)]
    public void AHeldTriggerFiresOncePerCooldownAndARefusedBurstLeavesNone(float range, int shots)
    {
        var r = BuildRig(fuse: WeaponFuse.Proximity, blast: 30f, range: range);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var weapon = (InstantWeapon) r.Gun.Weapon;
        var fired = 0;
        weapon.OnFire += _ => fired++;
        r.Zone.Update(.25f);
        var readyTicks = 0;

        for (var i = 0; i < 60; i++)
        {
            weapon.Activate();
            r.Zone.Update(.25f);
            if (weapon.CanFire) readyTicks++;
        }

        if (shots == 0) { Assert.Equal(0, fired); Assert.Equal(60, readyTicks); }
        else Assert.InRange(fired, shots - 1, shots + 1);
    }

    public enum Loss { NoTarget, Untracked }

    private static void LoseTheTarget(Rig r, Loss loss)
    {
        if (loss == Loss.NoTarget) r.Shooter.SetTarget(TargetRef.None);
        else r.Shooter.VisibleEntities.Remove(r.Target);
    }

    private static CombatState CombatOf(Rig r) =>
        new CombatState(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));

    [Theory]
    [InlineData(Loss.NoTarget)]
    [InlineData(Loss.Untracked)]
    public void ACombatPilotThatLosesItsTargetReleasesItsHeldAutoWeaponAndItFiresNoMore(Loss loss)
    {
        var r = BuildRig(auto: true);
        var gun = (InstantWeapon) r.Gun.Weapon;
        var rounds = 0;
        gun.OnFire += _ => rounds++;
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        const float dt = 1f / 30f;
        for (var i = 0; i < 90; i++) r.Zone.Update(dt);
        Assert.True(gun.Firing && rounds >= 2);

        LoseTheTarget(r, loss);
        r.Zone.Update(dt);
        var after = rounds;
        Assert.False(gun.Firing);
        for (var i = 0; i < 90; i++) r.Zone.Update(dt);
        Assert.Equal(after, rounds);
    }

    [Theory]
    [InlineData(Loss.NoTarget)]
    [InlineData(Loss.Untracked)]
    public void CombatUpdateReleasesAHeldAutoWeaponWhenItHasNoTargetOrNoTrack(Loss loss)
    {
        var r = BuildRig(auto: true);
        var gun = (InstantWeapon) r.Gun.Weapon;
        var combat = CombatOf(r);
        gun.Activate();
        Assert.True(gun.Firing);
        LoseTheTarget(r, loss);

        combat.Update(.1f);
        r.Zone.Update(.1f);
        Assert.False(gun.Firing);
    }

    [Fact]
    public void CombatExitReleasesAHeldAutoWeapon()
    {
        var r = BuildRig(auto: true);
        var gun = (InstantWeapon) r.Gun.Weapon;
        var combat = CombatOf(r);
        gun.Activate();
        Assert.True(gun.Firing);

        combat.OnExitState();
        r.Zone.Update(.1f);
        Assert.False(gun.Firing);
    }

    [Fact]
    public void CombatReleasesAHeldAutoWeaponWhoseTargetMovesOutOfReach()
    {
        var r = BuildRig(auto: true);
        var gun = (InstantWeapon) r.Gun.Weapon;
        var rounds = 0;
        gun.OnFire += _ => rounds++;
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        const float dt = 1f / 30f;
        for (var i = 0; i < 90; i++) r.Zone.Update(dt);
        Assert.True(gun.Firing);

        r.Target.Position = r.Shooter.Position + float3(0, 0, 500);
        r.Zone.Update(dt);
        var after = rounds;

        Assert.False(gun.Firing);
        for (var i = 0; i < 30; i++) r.Zone.Update(dt);
        Assert.Equal(after, rounds);
    }

    [Fact]
    public void CombatKeepsAnAutoWeaponHeldThroughItsCooldownWhileTheTargetStands()
    {
        var r = BuildRig(auto: true);
        var gun = (InstantWeapon) r.Gun.Weapon;
        var rounds = 0;
        gun.OnFire += _ => rounds++;
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        const float dt = 1f / 30f;
        for (var i = 0; i < 60; i++) r.Zone.Update(dt);
        var cooling = 0;
        for (var i = 0; i < 240; i++)
        {
            r.Zone.Update(dt);
            Assert.True(gun.Firing);
            if (!gun.CanFire) cooling++;
        }
        Assert.True(cooling > 100);
        Assert.InRange(rounds, 8, 10);
    }

    [Theory]
    [InlineData(Loss.NoTarget)]
    [InlineData(Loss.Untracked)]
    public void ACombatPilotThatLosesItsTargetReleasesItsHeldBeam(Loss loss)
    {
        var r = BuildRig(beam: true);
        var beam = (ConstantWeapon) r.Gun.Weapon;
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        const float dt = 1f / 30f;
        for (var i = 0; i < 30; i++) r.Zone.Update(dt);
        Assert.True(beam.Firing);

        LoseTheTarget(r, loss);
        r.Zone.Update(dt);
        Assert.False(beam.Firing);
        for (var i = 0; i < 30; i++) r.Zone.Update(dt);
        Assert.False(beam.Firing);
    }

    [Fact]
    public void CombatUpdateReleasesAHeldLockWeaponWhenItHasNoTarget()
    {
        var r = BuildRig(lockWeapon: true);
        var launcher = r.Gun.Weapon;
        var combat = CombatOf(r);
        launcher.Activate();
        Assert.True(launcher.Firing);
        LoseTheTarget(r, Loss.NoTarget);

        combat.Update(.1f);
        r.Zone.Update(.1f);
        Assert.False(launcher.Firing);
    }

    [Fact]
    public void CombatReleasesAHeldAutoWeaponWhoseGroupIsNotThePick()
    {
        var r = BuildRig(auto: true, damage: 40f, decoy: true);
        var gun = (InstantWeapon) r.Gun.Weapon;
        var combat = CombatOf(r);
        gun.Activate();
        Assert.True(gun.Firing);

        combat.Update(.1f);
        Assert.True(r.Shooter.Command.Pulls(r.Decoy.Weapon));
        Assert.False(r.Shooter.Command.Pulls(gun));
        r.Zone.Update(.1f);
        Assert.False(gun.Firing);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void ACoolingGunIsACandidateOnlyWhileAnAutoWeaponIsHeld(bool auto, bool held, bool gunIsThePick)
    {
        var r = BuildRig(auto: auto, decoy: true);
        var gun = (InstantWeapon) r.Gun.Weapon;
        Aim(r, float2(0, 1));
        gun.Activate();
        r.Zone.Update(.1f);
        if (!held) gun.Deactivate();
        Assert.False(gun.CanFire);
        Assert.Equal(held, gun.Firing);

        CombatOf(r).Update(.1f);
        Assert.Equal(gunIsThePick, r.Shooter.Command.Pulls(gun));
        Assert.Equal(!gunIsThePick, r.Shooter.Command.Pulls(r.Decoy.Weapon));
    }

    [Fact]
    public void CombatExitReleasesAWeaponItPulledInTheSameStep()
    {
        var r = BuildRig(auto: true);
        var gun = (InstantWeapon) r.Gun.Weapon;
        var combat = CombatOf(r);

        combat.Update(.1f);
        Assert.True(r.Shooter.Command.Pulls(gun));
        combat.OnExitState();
        r.Zone.Update(.1f);
        Assert.False(gun.Firing);
    }

    // A plain InstantWeapon is tapped once per burst: when the pilot loses its target mid-burst, ReleaseUnwanted clears
    // Firing the same step while the already-triggered 5-round burst finishes cleanly. Kills: an exit/loss sweep that
    // skips non-Auto InstantWeapons.
    [Theory]
    [InlineData(Loss.NoTarget)]
    [InlineData(Loss.Untracked)]
    public void ACombatPilotThatLosesItsTargetReleasesItsPlainWeaponAndFinishesItsBurst(Loss loss)
    {
        var r = BuildRig(auto: false, burstCount: 5, burstTime: 1f, cooldown: 1f);
        var gun = (InstantWeapon) r.Gun.Weapon;
        var rounds = 0;
        gun.OnFire += _ => rounds++;
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        const float dt = 1f / 30f;

        for (var i = 0; i < 60 && !gun.Firing; i++) r.Zone.Update(dt);
        Assert.True(gun.Firing, "control: the pilot pulled the plain gun");
        Assert.InRange(rounds, 1, 4);

        LoseTheTarget(r, loss);
        r.Zone.Update(dt);
        Assert.False(gun.Firing, "the trigger is let go the step the target is lost");

        for (var i = 0; i < 60; i++) r.Zone.Update(dt);
        Assert.Equal(5, rounds);
    }

    // CombatState.OnExitState on an idle ship (!Firing, !Pulls) adds no triggers and leaves every weapon uncommanded.
    // Kills: an exit sweep that emits Release unconditionally on every weapon.
    [Fact]
    public void CombatExitLeavesIdleWeaponsUncommanded()
    {
        var r = BuildRig(auto: true, decoy: true);
        var combat = CombatOf(r);
        Assert.False(r.Gun.Weapon.Firing);
        Assert.False(r.Decoy.Weapon.Firing);

        combat.OnExitState();

        Assert.False(r.Shooter.Command.Commands(r.Gun.Weapon));
        Assert.False(r.Shooter.Command.Commands(r.Decoy.Weapon));
        Assert.Empty(r.Shooter.Command.Triggers);
    }

    public enum ChargedReleaseReason { NoTarget, Untracked, OutOfReach, DecoyGroupSwitch, OnExitState }

    public static IEnumerable<object[]> ChargedReleaseCases()
    {
        foreach (var canFireEarly in new[] { false, true })
            foreach (ChargedReleaseReason reason in Enum.GetValues(typeof(ChargedReleaseReason)))
                yield return new object[] { canFireEarly, reason };
    }

    private static bool IsCharging(ChargedWeapon weapon) =>
        (bool) typeof(ChargedWeapon).GetField("_charging", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(weapon);

    // A held ChargedWeapon syncs Weapon.Firing with active charging, so target loss, decoy group switch, or Combat exit
    // stops the charge without ever hitting FailureCharge. Kills: ChargedWeapon leaving _firing permanently false.
    [Theory, MemberData(nameof(ChargedReleaseCases))]
    public void ACombatPilotReleasesAHeldChargedWeaponWhenTargetIsLostOrNotPicked(bool canFireEarly, ChargedReleaseReason reason)
    {
        var r = BuildRig(
            charged: true, canFireEarly: canFireEarly, failureCharge: 2f, failureDamage: 100f,
            decoy: reason == ChargedReleaseReason.DecoyGroupSwitch, damage: 200f, effective: 50f, range: 100f, targetRange: 40f);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var failed = false;
        weapon.OnFailed += () => failed = true;
        var hullBefore = r.Shooter.Hull.Durability;
        var minion = new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant);
        r.Zone.Agents.Add(minion);
        const float dt = 1f / 30f;

        for (var i = 0; i < 60 && !weapon.Firing; i++) r.Zone.Update(dt);
        for (var i = 0; i < 5; i++) r.Zone.Update(dt);
        Assert.True(weapon.Firing, "control: ChargedWeapon reports Firing while charging");
        Assert.True(IsCharging(weapon), "control: ChargedWeapon is actively charging");
        Assert.True(weapon.Charge < 1f, "control: still below full charge before release");

        switch (reason)
        {
            case ChargedReleaseReason.NoTarget:
                LoseTheTarget(r, Loss.NoTarget);
                break;
            case ChargedReleaseReason.Untracked:
                LoseTheTarget(r, Loss.Untracked);
                break;
            case ChargedReleaseReason.OutOfReach:
                r.Target.Position = r.Shooter.Position + float3(0, 0, 500);
                break;
            case ChargedReleaseReason.DecoyGroupSwitch:
                r.Target.Position = r.Shooter.Position + float3(0, 0, 90);
                break;
            case ChargedReleaseReason.OnExitState:
                r.Zone.Agents.Remove(minion);
                CombatOf(r).OnExitState();
                break;
        }

        r.Zone.Update(dt);
        Assert.False(weapon.Firing, $"ChargedWeapon should release on {reason}");
        Assert.False(IsCharging(weapon), $"ChargedWeapon should stop charging on {reason}");

        for (var i = 0; i < 90; i++) r.Zone.Update(dt);
        Assert.False(failed);
        Assert.Equal(hullBefore, r.Shooter.Hull.Durability);
        Assert.False(weapon.Firing);
        Assert.False(IsCharging(weapon));
    }

    // Combat releases a held ChargedWeapon once Charge > 1f so the AI actually fires instead of holding into FailureCharge.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACombatPilotReleasesAFullyChargedWeaponToFire(bool canFireEarly)
    {
        var r = BuildRig(charged: true, canFireEarly: canFireEarly, failureCharge: 2.5f, failureDamage: 100f);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var rounds = 0;
        var failed = false;
        weapon.OnFire += _ => rounds++;
        weapon.OnFailed += () => failed = true;
        var hullBefore = r.Shooter.Hull.Durability;
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        const float dt = 1f / 30f;

        for (var i = 0; i < 90; i++) r.Zone.Update(dt);

        Assert.True(rounds >= 1, $"expected full-charge release to fire (fired {rounds})");
        Assert.False(failed);
        Assert.Equal(hullBefore, r.Shooter.Hull.Durability);
    }

    // Direct Combat.Update (pulling a CanFireEarly ChargedWeapon) followed by Combat.OnExitState retracts the unapplied pull
    // via CancelTriggers rather than appending Release, firing 0 rounds and 0 OnStartCharging events. Kills: OnExitState
    // appending Release after an unapplied same-step Pull (same-step Activate+Deactivate).
    [Fact]
    public void ChargedGunPulledInTheExitStepFiresNothingAtExit()
    {
        var r = BuildRig(charged: true, canFireEarly: true);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var combat = CombatOf(r);
        var starts = 0;
        var rounds = 0;
        weapon.OnStartCharging += () => starts++;
        weapon.OnFire += _ => rounds++;

        combat.Update(.1f);
        Assert.True(r.Shooter.Command.Pulls(weapon), "control: Combat pulled the charged gun this step");
        combat.OnExitState();
        r.Zone.Update(.1f);

        Assert.Equal(0, starts);
        Assert.Equal(0, rounds);
        Assert.False(weapon.Firing);
        Assert.False(IsCharging(weapon));
    }

    // Releasing a ChargedWeapon latches saturate(_charge) across Deactivate() -> UpdateStats() so the fired shot
    // carries scaled damage, heat, spread, visibility, and velocity while Charge resets immediately and DamagePerSecond
    // stays uncharged. Kills: Deactivate() zeroing _charge before UpdateStats() runs.
    [Theory]
    [InlineData(0.5f)]
    [InlineData(1.2f)]
    public void ReleasedChargedWeaponScalesShotPayloadAndHeatAtPartialAndFullCharge(float releaseCharge)
    {
        var baseline = BuildRig(
            charged: true, targetRange: 60f, damage: 100f, heat: 100f, spread: 4f, visibility: 10f, velocity: 200f,
            chargeTime: 1f, chargeHeat: 0f, chargeDamageMul: 3f, chargeHeatMul: 4f, chargeSpreadMul: 0.25f,
            chargeBurstMul: 1.5f, chargeVisMul: 5f, chargeVelMul: 2f);
        baseline.Zone.Update(releaseCharge);
        baseline.Zone.Update(0.05f);

        var control = BuildRig(
            charged: true, targetRange: 60f, damage: 100f, heat: 100f, spread: 4f, visibility: 10f, velocity: 200f,
            chargeTime: 1f, chargeHeat: 0f, chargeDamageMul: 3f, chargeHeatMul: 4f, chargeSpreadMul: 0.25f,
            chargeBurstMul: 1.5f, chargeVisMul: 5f, chargeVelMul: 2f);
        var controlWeapon = (ChargedWeapon) control.Gun.Weapon;
        control.Zone.Update(releaseCharge);
        controlWeapon.Activate();
        controlWeapon.Deactivate();
        control.Zone.Update(0.05f);
        var controlTempDelta = control.Gun.Item.Temperature - baseline.Gun.Item.Temperature;
        Assert.True(controlTempDelta > 0f, "control: uncharged firing heats the weapon item");

        var r = BuildRig(
            charged: true, targetRange: 60f, damage: 100f, heat: 100f, spread: 4f, visibility: 10f, velocity: 200f,
            chargeTime: 1f, chargeHeat: 0f, chargeDamageMul: 3f, chargeHeatMul: 4f, chargeSpreadMul: 0.25f,
            chargeBurstMul: 1.5f, chargeVisMul: 5f, chargeVelMul: 2f);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var shotId = -1;
        weapon.OnFire += id => shotId = id;

        weapon.Activate();
        r.Zone.Update(releaseCharge);
        Assert.Equal(releaseCharge, weapon.Charge, 4);

        var hullBefore = r.Target.Hull.Durability;
        weapon.Deactivate();
        r.Zone.Update(0.05f);

        var scale = saturate(releaseCharge);
        var expectedDamage = 100f * lerp(1f, 3f, scale);
        var expectedSpread = 4f * lerp(1f, 0.25f, scale);
        var expectedVel = 200f * lerp(1f, 2f, scale);
        var expectedVis = 10f * lerp(1f, 5f, scale);
        var expectedDps = 100f * 3f / (1f + 1f);

        Assert.Equal(0f, weapon.Charge);
        Assert.True(shotId > 0, "released charged weapon should fire a shot");
        Assert.True(r.Zone.TryGetShot(shotId, out var shot));
        Assert.Equal(expectedDamage, shot.Damage, 3);
        Assert.Equal(expectedSpread, shot.Spread, 3);
        Assert.Equal(expectedVel, shot.Speed, 3);
        Assert.Equal(controlTempDelta * lerp(1f, 4f, scale), r.Gun.Item.Temperature - baseline.Gun.Item.Temperature, 3);
        Assert.True(r.Shooter.VisibilitySources.TryGetValue(weapon, out var sig));
        Assert.Equal(expectedVis, sig.Spectrum[SpectralBand.Flash], 3);
        Assert.Equal(expectedDps, weapon.DamagePerSecond, 3);

        // Next tick restores uncharged weapon stats.
        r.Zone.Update(0.05f);
        Assert.Equal(100f, weapon.Damage, 3);
        Assert.Equal(100f, weapon.Heat, 3);
        Assert.Equal(4f, weapon.Spread, 3);
        Assert.Equal(1f, weapon.BurstCount, 3);
        Assert.Equal(10f, weapon.Visibility, 3);
        Assert.Equal(200f, weapon.Velocity, 3);
        Assert.Equal(expectedDps, weapon.DamagePerSecond, 3);

        // Step through arrival so the shot commits and resolves hull damage.
        r.Zone.Update(0.5f);
        Assert.Equal(expectedDamage, hullBefore - r.Target.Hull.Durability, 3);
    }

    // A multi-tick burst released at full charge retains _releaseCharge across every round of the burst, then clears
    // back to uncharged stats on the tick after _burstRemaining reaches zero.
    [Fact]
    public void ReleasedChargedWeaponMultiTickBurstKeepsScalingAcrossAllRounds()
    {
        var r = BuildRig(
            charged: true, burstCount: 2, burstTime: 0.4f, damage: 100f, spread: 4f, velocity: 200f, targetRange: 60f,
            chargeTime: 1f, chargeHeat: 0f, chargeDamageMul: 3f, chargeSpreadMul: 0.25f, chargeBurstMul: 2f, chargeVelMul: 2f);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var shots = new List<PendingShot>();
        weapon.OnFire += id =>
        {
            Assert.True(r.Zone.TryGetShot(id, out var shot));
            shots.Add(shot);
        };

        weapon.Activate();
        for (var i = 0; i < 11; i++) r.Zone.Update(0.1f);
        Assert.True(weapon.Charge > 1f, "fixture: weapon reached full charge");

        weapon.Deactivate();
        for (var i = 0; i < 4; i++) r.Zone.Update(0.1f);

        Assert.Equal(4, shots.Count);
        Assert.Equal(0f, weapon.Charge);
        foreach (var shot in shots)
        {
            Assert.Equal(150f, shot.Damage, 3);
            Assert.Equal(1f, shot.Spread, 3);
            Assert.Equal(400f, shot.Speed, 3);
        }

        // Next tick after _burstRemaining == 0 restores uncharged stats.
        r.Zone.Update(0.1f);
        Assert.Equal(50f, weapon.Damage, 3);
        Assert.Equal(4f, weapon.Spread, 3);
        Assert.Equal(200f, weapon.Velocity, 3);
        Assert.Equal(2f, weapon.BurstCount, 3);
    }

    // When Cooldown < BurstTime, CanFire turns true while rounds of the released burst are still pending.
    // Re-activating mid-burst (manually or via AI CombatState) must not start a new charge or zero _releaseCharge;
    // all 4 rounds of the burst preserve full charge-scaled damage (150.00).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleasedChargedWeaponIgnoresMidBurstReactivationWhenCooldownIsShorterThanBurstTime(bool combatAi)
    {
        var r = BuildRig(
            charged: true, burstCount: 2, burstTime: 0.6f, cooldown: 0.1f, damage: 100f, targetRange: 60f,
            chargeTime: 1f, chargeHeat: 0f, chargeDamageMul: 3f, chargeBurstMul: 2f,
            canFireEarly: true, failureCharge: 2.5f);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var shots = new List<PendingShot>();
        var starts = 0;
        weapon.OnStartCharging += () => starts++;
        weapon.OnFire += id =>
        {
            Assert.True(r.Zone.TryGetShot(id, out var shot));
            shots.Add(shot);
        };

        var sawMidBurstReady = false;
        if (combatAi)
        {
            r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
            const float dt = 1f / 30f;
            for (var i = 0; i < 120 && shots.Count < 4; i++)
            {
                r.Zone.Update(dt);
                if (shots.Count >= 1 && shots.Count < 4 && weapon.CanFire)
                {
                    sawMidBurstReady = true;
                    Assert.False(IsCharging(weapon));
                    Assert.Equal(1, starts);
                }
            }
        }
        else
        {
            weapon.Activate();
            for (var i = 0; i < 11; i++) r.Zone.Update(0.1f);
            Assert.True(weapon.Charge > 1f, "fixture: weapon reached full charge");
            weapon.Deactivate();

            for (var i = 0; i < 30 && shots.Count < 4; i++)
            {
                r.Zone.Update(0.05f);
                if (shots.Count >= 1 && shots.Count < 4 && weapon.CanFire)
                {
                    sawMidBurstReady = true;
                    weapon.Activate();
                    Assert.False(IsCharging(weapon));
                    Assert.Equal(1, starts);
                }
            }
        }

        Assert.True(sawMidBurstReady, "fixture: Cooldown < BurstTime must open CanFire mid-burst");
        Assert.Equal(4, shots.Count);
        foreach (var shot in shots)
            Assert.Equal(150f, shot.Damage, 3);

        // Once the burst finishes, manual control returns to uncharged idle before a new charge starts,
        // while CombatState immediately begins the next charge cycle.
        r.Zone.Update(0.05f);
        if (combatAi)
        {
            Assert.True(IsCharging(weapon));
            Assert.Equal(2, starts);
        }
        else
        {
            Assert.Equal(50f, weapon.Damage, 3);
            weapon.Activate();
            Assert.True(IsCharging(weapon));
            Assert.Equal(2, starts);
        }
    }

    // Minion CombatState releasing a ChargedWeapon at Charge > 1f drives the full release path and fires a PendingShot
    // carrying full charge-scaled damage, spread, and velocity while weapon.Charge is 0f.
    [Fact]
    public void ACombatPilotFiringAChargedWeaponDealsChargeScaledDamageAndUsesChargeVelocity()
    {
        var r = BuildRig(
            charged: true, damage: 100f, spread: 4f, velocity: 200f, targetRange: 60f,
            chargeTime: 1f, chargeHeat: 0f, chargeDamageMul: 3f, chargeSpreadMul: 0.25f, chargeVelMul: 2f,
            canFireEarly: true, failureCharge: 2.5f);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var fired = new List<(PendingShot Shot, float Charge)>();
        weapon.OnFire += id =>
        {
            Assert.True(r.Zone.TryGetShot(id, out var shot));
            fired.Add((shot, weapon.Charge));
        };
        r.Zone.Agents.Add(new Minion(r.Shooter, FactionDoctrine.Default(r.Items.GameplaySettings).Combatant));
        const float dt = 1f / 30f;

        for (var i = 0; i < 90 && fired.Count == 0; i++) r.Zone.Update(dt);

        Assert.Single(fired);
        Assert.Equal(300f, fired[0].Shot.Damage, 3);
        Assert.Equal(1f, fired[0].Shot.Spread, 3);
        Assert.Equal(400f, fired[0].Shot.Speed, 3);
        Assert.Equal(0f, fired[0].Charge);
    }

    // Refused Deactivate() (Trigger returns false) and aborted early Deactivate() on CanFireEarly = false fire 0 rounds
    // and leak no _releaseCharge onto idle weapon stats.
    [Fact]
    public void RefusedOrCanceledChargedReleaseLeaksNoReleaseCharge()
    {
        var r1 = BuildRig(
            charged: true, canFireEarly: true, damage: 100f, heat: 100f, spread: 4f, velocity: 200f,
            chargeTime: 1f, chargeHeat: 0f, chargeDamageMul: 3f, chargeHeatMul: 4f, chargeSpreadMul: 0.25f, chargeVelMul: 2f);
        var w1 = (ChargedWeapon) r1.Gun.Weapon;
        var rounds1 = 0;
        w1.OnFire += _ => rounds1++;
        w1.Activate();
        r1.Zone.Update(0.5f);
        r1.Shooter.SetIff(r1.Target, false);
        r1.Shooter.SetTarget(r1.Target);
        Assert.Same(r1.Target, r1.Shooter.Target.Value.Entity);
        Assert.False(r1.Shooter.IsHostileTo(r1.Target));
        w1.Deactivate();
        r1.Zone.Update(0.1f);

        Assert.Equal(0, rounds1);
        Assert.Equal(0f, w1.Charge);
        Assert.Equal(100f, w1.Damage, 3);
        Assert.Equal(100f, w1.Heat, 3);
        Assert.Equal(4f, w1.Spread, 3);
        Assert.Equal(200f, w1.Velocity, 3);

        var r2 = BuildRig(
            charged: true, canFireEarly: false, damage: 100f, heat: 100f, spread: 4f, velocity: 200f,
            chargeTime: 1f, chargeHeat: 0f, chargeDamageMul: 3f, chargeHeatMul: 4f, chargeSpreadMul: 0.25f, chargeVelMul: 2f);
        var w2 = (ChargedWeapon) r2.Gun.Weapon;
        var rounds2 = 0;
        w2.OnFire += _ => rounds2++;
        w2.Activate();
        r2.Zone.Update(0.5f);
        w2.Deactivate();
        r2.Zone.Update(0.1f);

        Assert.Equal(0, rounds2);
        Assert.Equal(100f, w2.Damage, 3);
        Assert.Equal(100f, w2.Heat, 3);
        Assert.Equal(4f, w2.Spread, 3);
        Assert.Equal(200f, w2.Velocity, 3);
    }

    [Fact]
    public void ACommandNamesEveryWeaponAnyOfItsTriggersNamed()
    {
        var r = BuildRig(mounts: new[] { (ItemRotation.None, 0f), (ItemRotation.None, 0f) }, decoy: true);
        var command = r.Shooter.Command;
        var pulled = r.Guns[0].Weapon;
        var released = r.Guns[1].Weapon;
        var untouched = r.Decoy.Weapon;
        Assert.False(command.Commands(pulled));

        command.Pull(pulled);
        command.Release(released);

        Assert.True(command.Commands(pulled) && command.Commands(released) && !command.Commands(untouched));
        Assert.True(command.Pulls(pulled) && !command.Pulls(released));
    }

    [Fact]
    public void ABurstTriggeredAfterAFiredOneIsNotReadyBeforeItsFirstRound()
    {
        var r = BuildRig(range: 100f);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var weapon = (InstantWeapon) r.Gun.Weapon;
        r.Zone.Update(.25f);
        weapon.Activate();
        weapon.Deactivate();
        r.Zone.Update(.25f);
        Assert.False(weapon.CanFire);
        for (var i = 0; i < 10 && !weapon.CanFire; i++) r.Zone.Update(.25f);
        Assert.True(weapon.CanFire);

        weapon.Activate();
        Assert.False(weapon.CanFire);
    }

    private (Rig Rig, Func<int> Shots) AmmoRig(int crates, int magazine = 2)
    {
        var r = BuildRig(fuse: WeaponFuse.Proximity, blast: 30f, range: 40f, magazine: magazine, auto: true, crates: crates, reload: 3f);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var shots = 0;
        r.Zone.ShotCommitted.Subscribe(_ => shots++);
        r.Gun.Weapon.Activate();
        return (r, () => shots);
    }

    [Fact]
    public void AnAmmunitionFedWeaponWithNoCratesFiresItsMagazineAndNoMore()
    {
        var (r, shots) = AmmoRig(crates: 0);
        Run(r, 30f);
        Assert.Equal(2, shots());
        Assert.Equal(0, r.Gun.Weapon.Ammo);
    }

    [Fact]
    public void OneCrateReloadsTheWholeMagazineOnceAfterTheReloadTime()
    {
        var (r, shots) = AmmoRig(crates: 1);
        Run(r, 2f);
        Assert.Equal(2, shots());
        Assert.Equal(1, r.Gun.Weapon.Reserve);
        Run(r, 30f);
        Assert.Equal(4, shots());
        Assert.Equal(0, r.Gun.Weapon.Reserve);
        Assert.Equal(0, r.Gun.Weapon.Ammo);
    }

    [Fact]
    public void TheReserveIsTheCargoCountOfTheAmmunitionAndFallsByOnePerReload()
    {
        var (r, shots) = AmmoRig(crates: 3);
        Assert.Equal(3, r.Gun.Weapon.Reserve);
        Assert.Equal(3, r.Shooter.CountItemsInCargo(r.Gun.Weapon.WeaponData.AmmoType.Key));
        Run(r, 2f);
        Assert.Equal(2, shots());
        Assert.Equal(3, r.Gun.Weapon.Reserve);
        Run(r, 3.5f);
        Assert.Equal(2, r.Gun.Weapon.Reserve);
    }

    [Fact]
    public void AWeaponThatDrawsNoAmmunitionHasNoReserve()
    {
        var r = BuildRig(magazine: 2);
        Assert.Equal(0, r.Gun.Weapon.Reserve);
    }

    [Fact]
    public void AMagazineWeaponWithNoAmmunitionTypeStillReloadsFree()
    {
        var r = BuildRig(fuse: WeaponFuse.Proximity, blast: 30f, range: 40f, magazine: 2, auto: true, reload: 3f);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var shots = 0;
        r.Zone.ShotCommitted.Subscribe(_ => shots++);
        Run(r, 30f);
        Assert.True(shots > 4);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ASingleRoundAmmunitionFedWeaponFiresOnePerCrateAndNoMore(int magazine)
    {
        var (r, shots) = AmmoRig(crates: 2, magazine: magazine);
        Assert.Equal(1, r.Gun.Weapon.Ammo);
        Run(r, 2f);
        Assert.Equal(1, shots());
        Assert.Equal(2, r.Gun.Weapon.Reserve);
        Run(r, 30f);
        Assert.Equal(3, shots());
        Assert.Equal(0, r.Gun.Weapon.Reserve);
        Assert.Equal(0, r.Gun.Weapon.Ammo);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ASingleRoundAmmunitionFedWeaponWithNoCrateFiresOnceAndNoMore(int magazine)
    {
        var (r, shots) = AmmoRig(crates: 0, magazine: magazine);
        Run(r, 30f);
        Assert.Equal(1, shots());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AWeaponWithNoAmmunitionTypeAndNoRealMagazineFiresFree(int magazine)
    {
        var r = BuildRig(fuse: WeaponFuse.Proximity, blast: 30f, range: 40f, magazine: magazine, auto: true, reload: 3f);
        r.Shooter.SetTarget(TargetRef.None);
        Aim(r, float2(0, 1));
        var shots = 0;
        r.Zone.ShotCommitted.Subscribe(_ => shots++);
        Run(r, 30f);
        Assert.True(shots > 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeactivateOnOfflineOrOverheatedChargingWeaponClearsChargeAndQueuesNoShots(bool overheat)
    {
        var r = BuildRig(charged: true, canFireEarly: true, chargeTime: 1f, chargeHeat: 0f, damage: 100f, targetRange: 60f);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var rounds = 0;
        weapon.OnFire += _ => rounds++;
        var burstField = typeof(InstantWeapon).GetField("_burstRemaining", BindingFlags.Instance | BindingFlags.NonPublic);

        if (overheat)
        {
            var combat = CombatOf(r);
            combat.Update(0.1f);
            r.Zone.Update(0.4f);
            Assert.True(IsCharging(weapon));
            Assert.True(weapon.Charge > 0.3f);

            r.Gun.Item.AddHeat(50000f, ignoreThermalMass: true);
            r.Zone.Update(0.05f);
            Assert.False(r.Gun.Item.Active.Value);

            combat.OnExitState();
            r.Zone.Update(0.05f);
            Assert.Equal(0f, weapon.Charge);
            Assert.False(IsCharging(weapon));
            Assert.False(weapon.Firing);
            Assert.Equal(0, (int) burstField.GetValue(weapon));

            var temps = r.Shooter.Parts[0].Temperature;
            for (var x = 0; x < temps.GetLength(0); x++)
                for (var y = 0; y < temps.GetLength(1); y++)
                    temps[x, y] = Entity.StartingCellTemperature;
            r.Zone.Update(0.2f);
            Assert.True(r.Gun.Item.Active.Value);
            Assert.Equal(0, rounds);
        }
        else
        {
            weapon.Activate();
            r.Zone.Update(0.5f);
            Assert.True(IsCharging(weapon));
            Assert.Equal(0.5f, weapon.Charge, 3);

            r.Gun.Item.Enabled.Value = false;
            Assert.False(r.Gun.Item.Active.Value);
            weapon.Deactivate();

            Assert.Equal(0f, weapon.Charge);
            Assert.False(IsCharging(weapon));
            Assert.False(weapon.Firing);
            Assert.Equal(0, (int) burstField.GetValue(weapon));

            r.Gun.Item.Enabled.Value = true;
            r.Zone.Update(0.2f);
            Assert.True(r.Gun.Item.Active.Value);
            Assert.Equal(0, rounds);
        }
    }

    [Fact]
    public void TriggerRejectsOfflineAndCoolingDownAndChargedActivateRefusesOfflineItem()
    {
        var triggerMethod = typeof(InstantWeapon).GetMethod("Trigger", BindingFlags.Instance | BindingFlags.NonPublic);
        var burstField = typeof(InstantWeapon).GetField("_burstRemaining", BindingFlags.Instance | BindingFlags.NonPublic);

        var rInstant = BuildRig(cooldown: 1f, targetRange: 60f);
        var instant = (InstantWeapon) rInstant.Gun.Weapon;
        var instantRounds = 0;
        instant.OnFire += _ => instantRounds++;

        rInstant.Gun.Item.Enabled.Value = false;
        Assert.False(rInstant.Gun.Item.Active.Value);
        Assert.False((bool) triggerMethod.Invoke(instant, null));
        Assert.Equal(0, (int) burstField.GetValue(instant));

        // Activate while offline still sets level-button _firing = true without latching a burst.
        instant.Activate();
        Assert.True(instant.Firing);
        Assert.Equal(0, (int) burstField.GetValue(instant));
        rInstant.Gun.Item.Enabled.Value = true;
        rInstant.Zone.Update(0.1f);
        Assert.Equal(0, instantRounds);
        instant.Deactivate();

        // Fire once so _coolingDown == true, then Trigger() must return false.
        instant.Activate();
        instant.Deactivate();
        rInstant.Zone.Update(0.05f);
        Assert.Equal(1, instantRounds);
        Assert.False(instant.CanFire);
        Assert.False((bool) triggerMethod.Invoke(instant, null));
        Assert.Equal(0, (int) burstField.GetValue(instant));

        // ChargedWeapon.Activate() refuses to charge while !Item.Active.Value.
        var rCharged = BuildRig(charged: true, chargeTime: 1f, chargeHeat: 0f, targetRange: 60f);
        var charged = (ChargedWeapon) rCharged.Gun.Weapon;
        var starts = 0;
        charged.OnStartCharging += () => starts++;

        rCharged.Gun.Item.Enabled.Value = false;
        Assert.False(rCharged.Gun.Item.Active.Value);
        charged.Activate();
        rCharged.Zone.Update(0.2f);
        Assert.Equal(0, starts);
        Assert.False(IsCharging(charged));
        Assert.False(charged.Firing);
        Assert.Equal(0f, charged.Charge);
    }

    [Fact]
    public void ChargedWeaponWithCanFireEarlyFalseResetsPartialChargeOnDeactivate()
    {
        var r = BuildRig(charged: true, canFireEarly: false, chargeTime: 1f, chargeHeat: 0f, targetRange: 60f);
        var weapon = (ChargedWeapon) r.Gun.Weapon;
        var rounds = 0;
        weapon.OnFire += _ => rounds++;

        weapon.Activate();
        r.Zone.Update(0.5f);
        Assert.Equal(0.5f, weapon.Charge, 3);

        weapon.Deactivate();
        Assert.Equal(0f, weapon.Charge);
        r.Zone.Update(0.05f);

        weapon.Activate();
        r.Zone.Update(0.6f);
        Assert.True(weapon.Charge < 1f, $"expected fresh partial charge < 1.0, got {weapon.Charge}");
        Assert.Equal(0.6f, weapon.Charge, 3);

        weapon.Deactivate();
        r.Zone.Update(0.1f);
        Assert.Equal(0, rounds);
        Assert.Equal(0f, weapon.Charge);
    }

    [Fact]
    public void TurretControllerCoLocatedTargetKeepsAimFinite()
    {
        var e = Build(TestSettings(), SolidShape(21, 3));
        e.Shooter.Position = float3(10f, 0f, 10f);
        e.Target.Position = float3(10f, 0f, 10f);
        e.Shooter.Aim = float3(0f, 0f, 1f);
        e.Shooter.SetTarget(e.Target);

        var turret = new TurretController(new TurretControllerData(), e.Shooter.Equipment.First());
        turret.Initialize();
        turret.Execute(0.1f);

        Assert.True(float.IsFinite(e.Shooter.Aim.x) && float.IsFinite(e.Shooter.Aim.y) && float.IsFinite(e.Shooter.Aim.z),
            $"co-located turret aim became non-finite: {e.Shooter.Aim}");
        Assert.Equal(float3(0f, 0f, 1f), e.Shooter.Aim);
    }
}
