/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using CultMath;
using GameCult.Caching;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

// Salty Wave 1 — Combat, Thermal & Power regression suite pinning P0 #1–#5, P1 #6–#9, P2 #10, and held PR fixes.
public sealed class SaltyCombatWave1Tests : CombatFixture
{
    private static EquippableItem Mint(CultCache cache, ItemManager items, ItemData design) => new EquippableItem
    {
        Data = cache.RefOf<ItemData>(design),
        Durability = design is EquippableItemData eq ? eq.Durability : 0,
        Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(design), Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
    };

    private static GearData ToolGear(string name, params BehaviorData[] behaviors)
    {
        var g = new GearData
        {
            Name = name,
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 100,
            MinimumTemperature = 0,
            MaximumTemperature = 10000,
            OptimalTemperature = 280,
            PlateauWidth = 400
        };
        foreach (var b in behaviors) g.Behaviors.Add(b);
        return g;
    }

    // ---- P0 #1: Shield commit-horizon freeze + unequip NRE + zero Efficiency guard ----

    [Fact]
    public void P0_1_AlphaVolleyInsideCommitHorizonCannotVanishIntoDepletedShield()
    {
        // Shield holds 100 reserve (1 shot of 90 dmg). Fire 10 direct shots inside CommitHorizon (0.5s):
        // Shot 1 is absorbed (reserve 100 -> 10), Shot 2 breaks the shield and hits hull (90),
        // Shots 3..10 hit hull (720) -> exact 810 total hull damage, zero vanished damage.
        var e = Build(TestSettings(commitHorizon: 0.5f, cellSize: 1f), SolidShape(5, 5),
            damage: 90f, velocity: 100f, targetRange: 100f,
            equipShield: true, shieldCapacity: 100f, chargeShield: true);

        // Make recharge negligible during flight so reserve stays at 100 until arrival.
        var shieldData = (ShieldData)e.Target.Shield.Data;
        shieldData.RefillDuration = Constant(100000f);
        shieldData.RestoreDuration = Constant(100000f);
        e.Zone.Update(0.01f);

        var resolved = new List<ShotOutcome>();
        using var sub = e.Zone.ShotResolved.Subscribe(resolved.Add);

        var hullBefore = e.Target.Hull.Durability;
        const int volleyCount = 10;
        for (var i = 0; i < volleyCount; i++)
            FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);

        // Step past commit (t = 0.5) and arrival (t = 1.0).
        for (var i = 0; i < 30; i++) e.Zone.Update(0.05f);

        Assert.Equal(volleyCount, resolved.Count);
        Assert.All(resolved, o => Assert.True(o.Hit));
        Assert.Equal(1, resolved.Count(o => o.Shielded));
        Assert.Equal(1, resolved.Count(o => o.ShieldBroken));
        Assert.True(e.Target.Shield.Broken);
        Assert.Equal(90f * (volleyCount - 1), hullBefore - e.Target.Hull.Durability, 2);
    }

    [Fact]
    public void P0_1_UnequippingShieldBetweenCommitAndArrivalNeverThrowsAndHitsHull()
    {
        var e = Build(TestSettings(commitHorizon: 0.5f, cellSize: 1f), SolidShape(5, 5),
            damage: 50f, velocity: 50f, targetRange: 100f,
            equipShield: true, shieldCapacity: 1000f, chargeShield: true);

        ShotOutcome resolved = null;
        using var sub = e.Zone.ShotResolved.Subscribe(o => resolved = o);
        var hullBefore = e.Target.Hull.Durability;

        var shotId = FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        while (!e.Zone.PendingShots.Any(s => s.ShotId == shotId && s.Committed))
            e.Zone.Update(0.05f);

        // Unequip the shield mid-flight between Commit and Arrival.
        var shieldItem = e.Target.Shield.Item;
        e.Target.Deactivate();
        Assert.NotNull(e.Target.TryUnequip(shieldItem));
        Assert.Null(e.Target.Shield);
        e.Target.Activate();

        var ex = Record.Exception(() =>
        {
            for (var i = 0; i < 20 && resolved == null; i++) e.Zone.Update(0.05f);
        });

        Assert.Null(ex);
        Assert.NotNull(resolved);
        Assert.True(resolved.Hit);
        Assert.False(resolved.Shielded);
        Assert.False(resolved.ShieldBroken);
        Assert.Equal(50f, hullBefore - e.Target.Hull.Durability, 2);
    }

    [Fact]
    public void P0_1_ShieldTakeHitWithZeroEfficiencyNeverInjectsNonFiniteHeat()
    {
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 5),
            damage: 25f, velocity: 0f, equipShield: true, shieldCapacity: 1000f, chargeShield: true);
        var shieldData = (ShieldData)e.Target.Shield.Data;
        shieldData.Efficiency = Constant(0f);
        e.Zone.Update(0.05f);

        e.Target.Shield.TakeHit(DamageType.Kinetic, 25f);

        Assert.True(float.IsFinite(e.Target.Shield.Item.Temperature), $"Shield temperature became non-finite: {e.Target.Shield.Item.Temperature}");
    }

    // ---- P0 #2: ConstantWeapon triple ammo bug + held PR #63/#82 ----

    [Fact]
    public void P0_2_ConstantWeaponWithEmptyCargoNeverFreeFiresOrBillsEnergy()
    {
        var r = BuildRig(beam: true, damage: 100f, range: 200f, energy: 50f, magazine: 0, crates: 0, beamResolveInterval: 0.1f);
        var beam = (ConstantWeapon)r.Gun.Weapon;
        var shots = 0;
        r.Zone.ShotResolved.Subscribe(_ => shots++);
        var hullBefore = r.Target.Hull.Durability;

        for (var i = 0; i < 60; i++)
        {
            beam.Activate();
            Assert.Equal(0f, beam.PowerRequest(1f / 30f));
            r.Zone.Update(1f / 30f);
        }

        Assert.False(beam.Firing);
        Assert.Equal(0, shots);
        Assert.Equal(hullBefore, r.Target.Hull.Durability);
    }

    [Fact]
    public void P0_2_ConstantWeaponStopsCleanlyWhenCargoDepletesMidStream()
    {
        var r = BuildRig(beam: true, damage: 100f, range: 200f, energy: 10f, magazine: 0, crates: 1, beamResolveInterval: 0.1f);
        var beam = (ConstantWeapon)r.Gun.Weapon;
        var shots = 0;
        var stops = 0;
        r.Zone.ShotResolved.Subscribe(_ => shots++);
        beam.OnStopFiring += () => stops++;

        beam.Activate();
        // 1 crate with default AmmoInterval=1s lasts 1.0s (30 ticks at 1/30s). Run 90 ticks (3.0s).
        for (var i = 0; i < 90; i++) r.Zone.Update(1f / 30f);

        Assert.False(beam.Firing);
        Assert.Equal(0, beam.Reserve);
        Assert.Equal(1, stops);
        Assert.InRange(shots, 9, 11);

        var shotsAtStop = shots;
        for (var i = 0; i < 60; i++) r.Zone.Update(1f / 30f);
        Assert.Equal(shotsAtStop, shots);
    }

    [Fact]
    public void P0_2_ConstantWeaponMagazineReloadCompletesAndRefillsAmmo()
    {
        var r = BuildRig(beam: true, damage: 100f, range: 200f, magazine: 3, crates: 1, reload: 1f, beamResolveInterval: 0.1f);
        var beam = (ConstantWeapon)r.Gun.Weapon;
        ((ConstantWeaponData)beam.WeaponData).AmmoInterval = 0.5f;

        Assert.True(beam.HasMagazine);
        Assert.Equal(3, beam.Ammo);

        var reloadBegins = 0;
        var reloadCompletes = 0;
        beam.OnReloadBegin += () => reloadBegins++;
        beam.OnReloadComplete += () => reloadCompletes++;

        beam.Activate();
        // 3 rounds * 0.5s = 1.5s, then tick past 1.5s triggers reload.
        for (var i = 0; i < 20 && reloadBegins == 0; i++) r.Zone.Update(0.1f);
        Assert.Equal(1, reloadBegins);
        Assert.Equal(0, beam.Ammo);
        Assert.Equal(0, beam.Reserve);
        Assert.False(beam.Firing);

        // Advance past ReloadTime (1.0s) while NOT firing — previously deadlocked forever!
        for (var i = 0; i < 15; i++) r.Zone.Update(0.1f);
        Assert.Equal(1, reloadCompletes);
        Assert.Equal(3, beam.Ammo);

        // Re-activate and confirm it fires again using the refilled magazine.
        var shotsAfterReload = 0;
        using var sub = r.Zone.ShotResolved.Subscribe(_ => shotsAfterReload++);
        beam.Activate();
        for (var i = 0; i < 5; i++) r.Zone.Update(0.1f);
        Assert.True(shotsAfterReload >= 4, $"expected beam shots after reload refill, got {shotsAfterReload}");
    }

    [Fact]
    public void P0_2_ConstantWeaponConsumeTickDealsDamageWhenAmmoIntervalLeqDt()
    {
        var r = BuildRig(beam: true, damage: 100f, range: 200f, magazine: 0, crates: 10, beamResolveInterval: 0.1f);
        var beam = (ConstantWeapon)r.Gun.Weapon;
        ((ConstantWeaponData)beam.WeaponData).AmmoInterval = 0.05f;

        var shots = 0;
        r.Zone.ShotResolved.Subscribe(_ => shots++);
        var hullBefore = r.Target.Hull.Durability;

        beam.Activate();
        for (var i = 0; i < 3; i++) r.Zone.Update(0.1f);

        Assert.Equal(3, shots);
        Assert.Equal(4, beam.Reserve); // 6 crates consumed across 0.3s at 0.05s/crate
        Assert.True(r.Target.Hull.Durability < hullBefore);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-0.1f)]
    public void P0_2_ConstantWeaponNonPositiveBeamResolveIntervalNeverHangs(float interval)
    {
        var r = BuildRig(beam: true, damage: 100f, range: 200f, beamResolveInterval: interval);
        var beam = (ConstantWeapon)r.Gun.Weapon;
        var shots = 0;
        r.Zone.ShotResolved.Subscribe(_ => shots++);

        beam.Activate();
        r.Zone.Update(0.1f);

        Assert.Equal(1, shots);
    }

    // ---- P0 #3: Radiator cubic Euler explosion + 0/0 NaN bypass + ThermalMass/floor guards ----

    [Fact]
    public void P0_3_RadiatorHighTempCubicCoolingNeverOvershootsNegativeOrExplodesToInfNaN()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Rad", new RadiatorData
        {
            Emissivity = Constant(100f),
            PumpedHeat = Constant(0f),
            TemperatureFloor = 0f,
            WasteHeat = Constant(0f),
            EnergyUsage = Constant(0f),
            ThermalMass = Constant(1f)
        }));
        cache.FlushAsync().Wait();

        var settings = TestSettings();
        settings.HeatRadiationExponent = 3f;
        settings.HeatRadiationMultiplier = 1e-8f;
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "RadTest", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Rad"))));
        zone.Admit(ship, piloted: false);

        var radiator = ship.GetBehavior<Radiator>();
        // Set temperature well above explicit-Euler blowup threshold (~5,477 K at Emissivity=100, dt=1/30).
        typeof(Radiator).GetProperty(nameof(Radiator.RadiatorTemperature))!
            .GetSetMethod(nonPublic: true)!.Invoke(radiator, new object[] { 100000f });

        var prev = radiator.RadiatorTemperature;
        for (var i = 0; i < 10; i++)
        {
            radiator.Update(0.1f);
            var cur = radiator.RadiatorTemperature;
            Assert.True(float.IsFinite(cur), $"step {i}: RadiatorTemperature became non-finite ({cur})");
            Assert.True(cur >= 0f, $"step {i}: RadiatorTemperature overshot negative ({cur})");
            Assert.True(cur < prev, $"step {i}: RadiatorTemperature failed to decrease monotonically ({prev} -> {cur})");
            prev = cur;

            Assert.True(ship.VisibilitySources.TryGetValue(radiator, out var sig));
            Assert.True(float.IsFinite(sig.Spectrum[SpectralBand.ThermalHigh]));
        }
    }

    [Fact]
    public void P0_3_RadiatorGuardsZeroOverZeroNanBypassThermalMassAndFloorClamp()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Reactor", new ReactorData { Charge = Constant(1000f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f) }));
        cache.Upsert(ToolGear("ZeroRad", new RadiatorData
        {
            Emissivity = Constant(1f),
            PumpedHeat = Constant(0f),
            WasteHeat = Constant(0f),
            EnergyUsage = Constant(50f),
            ThermalMass = Constant(0f),
            TemperatureFloor = 0f
        }));
        cache.Upsert(ToolGear("HugePumpRad", new RadiatorData
        {
            Emissivity = Constant(0f),
            PumpedHeat = Constant(10000f),
            WasteHeat = Constant(0f),
            EnergyUsage = Constant(10f),
            ThermalMass = Constant(1000f),
            TemperatureFloor = 250f
        }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "RadGuard", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("ZeroRad"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("HugePumpRad"))));
        zone.Admit(ship, piloted: false);

        var zeroRad = ship.Equipment.Single(e => e.Data.Name == "ZeroRad").GetBehavior<Radiator>();
        var hugeRad = ship.Equipment.Single(e => e.Data.Name == "HugePumpRad").GetBehavior<Radiator>();

        // 0/0 NaN bypass: PumpedHeat == 0 && WasteHeat == 0 must request 0 power and not produce NaN.
        Assert.Equal(0f, zeroRad.PowerRequest(1f));
        ship.Update(1f);
        Assert.True(float.IsFinite(zeroRad.RadiatorTemperature));
        Assert.True(float.IsFinite(zeroRad.Item.Temperature));

        // Huge pump must never refrigerate hull cells below TemperatureFloor (250 K) or 0 K.
        Assert.True(hugeRad.Item.Temperature >= 250f - 1e-2f, $"Huge pump cooled item below floor 250 K: {hugeRad.Item.Temperature}");
        Assert.True(float.IsFinite(hugeRad.RadiatorTemperature));
    }

    // ---- P0 #4: Unguarded BurstCount, ChargeTime, AutoWeapon.Cooldown + held PR #65 ----

    [Fact]
    public void P0_4_InstantAndAutoWeaponsGuardZeroBurstCountAndZeroCooldown()
    {
        var instantData = new InstantWeaponData
        {
            Damage = Constant(50f),
            Heat = Constant(10f),
            Energy = Constant(20f),
            Count = Constant(0f),
            BurstTime = Constant(1f),
            Cooldown = Constant(0f),
            Range = Constant(100f)
        };
        Assert.Equal(50f, InstantWeaponData.PerRound(50f, 0f));
        Assert.True(float.IsFinite(instantData.RatedRangeDamagePerSecond(50f)));

        var rAuto = BuildRig(auto: true, damage: 50f, cooldown: 0f, burstCount: 0, burstTime: 1f, range: 100f);
        var auto = (AutoWeapon)rAuto.Gun.Weapon;
        rAuto.Zone.Update(0.05f);

        Assert.True(float.IsFinite(auto.Damage));
        Assert.True(float.IsFinite(auto.Heat));
        Assert.True(float.IsFinite(auto.Energy));
        Assert.Equal(InstantWeapon.ShortestCycle, auto.Cooldown, 6);
        Assert.True(float.IsFinite(auto.DamagePerSecond));

        // Trigger on BurstCount == 0 must return cleanly without NaN _burstInterval.
        auto.Activate();
        rAuto.Zone.Update(0.05f);
        var burstInterval = (float)typeof(InstantWeapon).GetField("_burstInterval", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(auto)!;
        Assert.True(float.IsFinite(burstInterval));
    }

    [Fact]
    public void P0_4_ChargedWeaponGuardsZeroChargeTimeExactBoundaryAndFailureCooldownRefresh()
    {
        // 1. ChargeTime <= 0 must not inject +Inf/NaN heat.
        var rZero = BuildRig(charged: true, chargeTime: 0f, chargeHeat: 500f, range: 100f);
        var wZero = (ChargedWeapon)rZero.Gun.Weapon;
        var tempBefore = rZero.Gun.Item.Temperature;
        wZero.Activate();
        rZero.Zone.Update(0.1f);
        Assert.True(float.IsFinite(rZero.Gun.Item.Temperature));
        Assert.True(float.IsFinite(wZero.Charge));
        Assert.Equal(0f, wZero.Charge);
        Assert.Equal(tempBefore, rZero.Gun.Item.Temperature, 1);

        // 2. Exact boundary _charge == 1f fires cleanly on Deactivate() even when CanFireEarly == false (held PR #65).
        var rExact = BuildRig(charged: true, canFireEarly: false, chargeTime: 1f, chargeHeat: 0f, damage: 100f, range: 100f);
        var wExact = (ChargedWeapon)rExact.Gun.Weapon;
        var chargedEvents = 0;
        var firedShots = 0;
        wExact.OnCharged += () => chargedEvents++;
        wExact.OnFire += _ => firedShots++;

        wExact.Activate();
        rExact.Zone.Update(1f); // _charge == 1.0f exactly
        Assert.Equal(1f, wExact.Charge, 5);
        Assert.Equal(1, chargedEvents);
        wExact.Deactivate();
        rExact.Zone.Update(0.05f);
        Assert.Equal(1, firedShots);

        // 3. FailureCharge calls StartCountdown() after Cooldown refresh so the real Cooldown applies.
        var rFail = BuildRig(charged: true, chargeTime: 1f, chargeHeat: 0f, cooldown: 2f, failureCharge: 1.5f, failureDamage: 0.1f, range: 100f);
        var wFail = (ChargedWeapon)rFail.Gun.Weapon;
        var failed = false;
        wFail.OnFailed += () => failed = true;

        // Change cooldown right before the failure tick to verify refreshed cooldown is used.
        ((ChargedWeaponData)wFail.WeaponData).Cooldown = Constant(4f);
        wFail.Activate();
        rFail.Zone.Update(1.6f); // exceeds FailureCharge=1.5 in one tick
        Assert.True(failed);
        Assert.False(wFail.CanFire);

        // Still cooling down after 2.0s (proves refreshed 4s cooldown was used, not stale 2s or 0.0005s).
        rFail.Zone.Update(2.0f);
        Assert.False(wFail.CanFire);
        rFail.Zone.Update(2.1f);
        Assert.True(wFail.CanFire);
    }

    // ---- P0 #5: MeshBvh skewed > 64 depth never drops subtrees ----

    [Fact]
    public void P0_5_MeshBvhSkewedExponentialMeshNeverDropsTrianglesInRaycastOrRaycastAll()
    {
        // Exponentially spaced parallel triangles along +Z: spatial midpoint splits peel 1 triangle per level
        // (depth ~196 > 64), previously overflowing the fixed stackalloc[64] and silently dropping deep triangles.
        const int count = 160;
        var tris = new MeshBvh.Triangle[count];
        for (var i = 0; i < count; i++)
        {
            var z = MathF.Pow(1.15f, i);
            tris[i] = new MeshBvh.Triangle(
                float3(-1f, -1f, z),
                float3(1f, -1f, z),
                float3(0f, 1f, z));
        }

        var bvh = MeshBvh.FromTriangles(tris);

        // Raycast from +Z looking back toward origin must hit the farthest (index count-1) first,
        // and from origin looking toward +Z must hit the deepest clustered triangle (index 0) first.
        Assert.True(bvh.Raycast(float3(0f, 0f, 0f), float3(0f, 0f, 1f), 0f, 1e12f, out var nearHit));
        Assert.Equal(1f, nearHit.T, 3);

        var allHits = new List<MeshBvh.RayHit>();
        var total = bvh.RaycastAll(float3(0f, 0f, 0f), float3(0f, 0f, 1f), 0f, 1e12f, allHits);
        Assert.Equal(count, total);
        Assert.Equal(count, allHits.Count);
        for (var i = 1; i < allHits.Count; i++)
            Assert.True(allHits[i].T >= allHits[i - 1].T);
    }

    // ---- P1 #6: Reactor proportional NetDraw split + divisor guards ----

    [Fact]
    public void P1_6_MixedReactorsSplitNetDrawProportionallyWithNoCryoCoolingOrAuxOverload()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("MainReactor", new ReactorData
        {
            Charge = Constant(100f), Efficiency = Constant(0.5f), OverloadEfficiency = Constant(0.5f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("AuxReactor", new ReactorData
        {
            Charge = Constant(1f), Efficiency = Constant(0.5f), OverloadEfficiency = Constant(0.5f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("BigDrain", new EnergyDrawData { EnergyDraw = Constant(121f), PerSecond = true }));
        cache.FlushAsync().Wait();

        // 1. Surplus test (0 demand, no capacitors): aux reactor must NOT cryo-cool below starting temperature.
        var items1 = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone1 = new Zone(items1, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Surplus", Owner = null }, null);
        var ship1 = new Ship(items1, zone1, Mint(cache, items1, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship1.TryEquip(Mint(cache, items1, cache.GetByName<GearData>("MainReactor"))));
        Assert.True(ship1.TryEquip(Mint(cache, items1, cache.GetByName<GearData>("AuxReactor"))));
        zone1.Admit(ship1, piloted: false);

        var main1 = ship1.Equipment.Single(e => e.Data.Name == "MainReactor").GetBehavior<Reactor>();
        var aux1 = ship1.Equipment.Single(e => e.Data.Name == "AuxReactor").GetBehavior<Reactor>();
        var auxTempBefore = aux1.Item.Temperature;
        var mainTempBefore = main1.Item.Temperature;

        ship1.Update(1f);

        Assert.Equal(0f, main1.CurrentLoadRatio, 3);
        Assert.Equal(0f, aux1.CurrentLoadRatio, 3);
        Assert.True(main1.Item.Temperature > mainTempBefore, "Main reactor should add positive throttled heat");
        Assert.True(aux1.Item.Temperature >= auxTempBefore, $"Aux reactor cryo-cooled under surplus ({auxTempBefore} -> {aux1.Item.Temperature})");

        // 2. Deficit test (121 MW demand vs 101 MW generation = 20 MW deficit): both share identical load ratio 121/101.
        var items2 = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone2 = new Zone(items2, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Deficit", Owner = null }, null);
        var ship2 = new Ship(items2, zone2, Mint(cache, items2, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship2.TryEquip(Mint(cache, items2, cache.GetByName<GearData>("MainReactor"))));
        Assert.True(ship2.TryEquip(Mint(cache, items2, cache.GetByName<GearData>("AuxReactor"))));
        Assert.True(ship2.TryEquip(Mint(cache, items2, cache.GetByName<GearData>("BigDrain"))));
        zone2.Admit(ship2, piloted: false);

        var main2 = ship2.Equipment.Single(e => e.Data.Name == "MainReactor").GetBehavior<Reactor>();
        var aux2 = ship2.Equipment.Single(e => e.Data.Name == "AuxReactor").GetBehavior<Reactor>();

        ship2.Update(1f);

        var expectedRatio = 121f / 101f;
        Assert.Equal(expectedRatio, main2.CurrentLoadRatio, 3);
        Assert.Equal(expectedRatio, aux2.CurrentLoadRatio, 3);
        Assert.Equal(20f * (100f / 101f), main2.Draw, 2);
        Assert.Equal(20f * (1f / 101f), aux2.Draw, 2);
    }

    [Fact]
    public void P1_6_ReactorZeroDivisorsNeverProduceNonFiniteHeat()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("BadReactor", new ReactorData
        {
            Charge = Constant(10f), Efficiency = Constant(0f), OverloadEfficiency = Constant(0f), ThrottlingFactor = Constant(0f)
        }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "BadReactor", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("BadReactor"))));
        zone.Admit(ship, piloted: false);

        var reactor = ship.GetBehavior<Reactor>();
        ship.Update(1f);
        Assert.True(float.IsFinite(reactor.Item.Temperature), $"Reactor temp became non-finite: {reactor.Item.Temperature}");
    }

    // ---- P1 #7: PowerBus phantom capacitor energy + stale Item.PowerSupply on skipped consumers ----

    [Fact]
    public void P1_7_PowerBusDrainsSubDeadbandCapacitorsWithoutPhantomEnergy()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Big", HullType = HullType.Ship, Shape = SolidShape(7, 7), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Cap", new CapacitorData { Capacity = Constant(100f), Efficiency = Constant(1f) }));
        cache.Upsert(ToolGear("Drain", new EnergyDrawData { EnergyDraw = Constant(10f), PerSecond = true }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "PhantomCap", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Big")), new EntitySettings());

        const int capCount = 5;
        for (var i = 0; i < capCount; i++)
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Cap"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Drain"))));
        zone.Admit(ship, piloted: false);

        ship.Update(0f); // initialize Capacitor.Capacity
        var caps = ship.GetBehaviors<Capacitor>().ToArray();
        Assert.Equal(capCount, caps.Length);
        foreach (var cap in caps) cap.AddCharge(0.005f); // below old .01f deadband

        // Tick 1: drains exact real stored 0.025 J and empties every capacitor to 0.
        ship.Update(1f);
        Assert.Equal(0.005f * capCount, ship.PowerBus.TotalGrant, 4);
        Assert.All(caps, c => Assert.Equal(0f, c.Charge, 6));

        // Tick 2: zero real charge left -> must grant exactly 0 (no phantom energy).
        ship.Update(1f);
        Assert.Equal(0f, ship.PowerBus.TotalGrant, 6);
    }

    [Fact]
    public void P1_7_PowerBusClearsPowerSupplyOnOfflineAndThermostatSkippedConsumersAndBlocksFreeShieldRecharge()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Reactor", new ReactorData
        {
            Charge = Constant(100f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("Shield", new ShieldData
        {
            Efficiency = Constant(1f), EnergyUsage = Constant(1f), Capacity = Constant(10f),
            RefillDuration = Constant(2f), RestoreDuration = Constant(5f)
        }));
        cache.Upsert(ToolGear("ThermoDrain",
            new ThermotoggleData { Group = 0, TargetTemperature = 100f, HighPass = false }, // closed at 280 K
            new EnergyDrawData { Group = 0, EnergyDraw = Constant(10f), PerSecond = true }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "PowerSkip", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Shield"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("ThermoDrain"))));
        zone.Admit(ship, piloted: false);

        var shield = ship.GetBehavior<Shield>();
        var thermoItem = ship.Equipment.Single(e => e.Data.Name == "ThermoDrain");

        // Tick 1: shield active -> banks 5/10; thermo-closed consumer must have PowerSupply cleared to 0.
        ship.Update(1f);
        Assert.Equal(5f, shield.ReserveCharge, 3);
        Assert.Equal(0f, thermoItem.PowerSupply, 4);

        // Disable shield while partially charged -> PowerSupply cleared to 0 and reserve must NOT recharge for free.
        shield.Item.Enabled.Value = false;
        ship.Update(5f);
        Assert.Equal(0f, shield.Item.PowerSupply, 4);
        Assert.Equal(5f, shield.ReserveCharge, 3);

        // Break shield while disabled -> punish window clears Broken after RestoreDuration, but ReserveCharge stays 0 (no free energy).
        shield.Item.Enabled.Value = true;
        shield.Break();
        Assert.True(shield.Broken);
        Assert.Equal(0f, shield.ReserveCharge, 3);
        shield.Item.Enabled.Value = false;
        ship.Update(5f);
        Assert.False(shield.Broken);
        Assert.Equal(0f, shield.ReserveCharge, 3);
    }

    // ---- P1 #8: LockWeapon negative-base pow NaN + 2D inclusive CanFire parity ----

    [Theory]
    [InlineData(0.5f)] // fractional exponent -> negative base produced NaN
    [InlineData(2.0f)] // even exponent -> negative base accelerated backwards!
    public void P1_8_LockWeaponPast90DegreesNeverProducesNanOrBackwardsLock(float directionImpact)
    {
        var r = BuildRig(lockWeapon: true, range: 200f, targetRange: 60f);
        var lw = (LockWeapon)r.Gun.Weapon;
        var data = (LockWeaponData)lw.WeaponData;
        data.LockAngle = Constant(150f);
        data.LockSpeed = Constant(1f);
        data.DirectionImpact = Constant(directionImpact);
        data.SensorImpact = Constant(1f);

        // Aim 120 degrees off target (> 90 deg, < LockAngle=150 deg).
        r.Shooter.Position = float3.zero;
        r.Target.Position = float3(0f, 0f, 60f);
        r.Shooter.Aim = float3(sin(radians(120f)), 0f, cos(radians(120f)));

        r.Zone.Update(0.5f);

        Assert.True(float.IsFinite(lw.Lock), $"Lock became non-finite at 120 deg with DirectionImpact={directionImpact}: {lw.Lock}");
        Assert.Equal(0f, lw.Lock, 5);
    }

    [Fact]
    public void P1_8_LockWeaponCanFireMatchesFireControlDesignatedPlanarInclusiveRange()
    {
        var r = BuildRig(lockWeapon: true, range: 100f, targetRange: 95f, targetLayerHeight: 40f);
        var lw = (LockWeapon)r.Gun.Weapon;
        var data = (LockWeaponData)lw.WeaponData;
        data.MinRange = Constant(10f);
        data.LockAngle = Constant(180f);
        data.LockSpeed = Constant(100f);

        r.Shooter.Aim = normalize(r.Target.Position - r.Shooter.Position);
        r.Zone.Update(0.1f);
        Assert.True(lw.IsLocked, "fixture: launcher locked");

        // Planar distance 95 <= 100, but 3D distance sqrt(95^2 + 40^2) = 103.08 > 100.
        Assert.True(length(r.Target.Position - r.Shooter.Position) > 100f);
        Assert.True(FireControl.Designated(lw, r.Shooter, r.Target, out _));
        Assert.True(lw.CanFire, "CanFire must use planar range matching FireControl.Designated");

        // Exact inclusive boundary: planar distance == Range (100) and == MinRange (10).
        r.Target.Position = float3(r.Shooter.Position.x, r.Target.Position.y, r.Shooter.Position.z + 100f);
        Assert.True(FireControl.Designated(lw, r.Shooter, r.Target, out _));
        Assert.True(lw.CanFire, "CanFire must be inclusive at exact Range");

        r.Target.Position = float3(r.Shooter.Position.x, r.Target.Position.y, r.Shooter.Position.z + 10f);
        Assert.True(FireControl.Designated(lw, r.Shooter, r.Target, out _));
        Assert.True(lw.CanFire, "CanFire must be inclusive at exact MinRange");

        r.Target.Position = float3(r.Shooter.Position.x, r.Target.Position.y, r.Shooter.Position.z + 101f);
        Assert.False(FireControl.Designated(lw, r.Shooter, r.Target, out _));
        Assert.False(lw.CanFire);
    }

    // ---- P1 #9: ChargedWeapon burst DPS + blackout gate & InstantWeapon atomic ammo/energy spend ----

    [Fact]
    public void P1_9_ChargedWeaponDpsReflectsBurstCountMultiplierAndBlackoutBlocksCharging()
    {
        // 1. Burst DPS matches full charged burst scaling (baseCount=2, mul=2 -> 4/2 = 2x burst scale).
        var r = BuildRig(charged: true, burstCount: 2, damage: 100f, cooldown: 1f, chargeTime: 1f,
            chargeDamageMul: 3f, chargeBurstMul: 2f, range: 100f);
        var cw = (ChargedWeapon)r.Gun.Weapon;
        var cwData = (ChargedWeaponData)cw.WeaponData;

        // Per-round uncharged damage = 100/2 = 50, chargeDamageMul = 3, burstScale = 4/2 = 2, cycle = 1+1 = 2 -> DPS = 150.
        Assert.Equal(150f, cw.DamagePerSecond, 3);
        Assert.Equal(cwData.RatedRangeDamagePerSecond(50f), cw.RangeDamagePerSecond(50f), 3);
        Assert.Equal(150f, cwData.RatedRangeDamagePerSecond(50f), 3);

        // 2. Blackout (PowerSupply == 0) prevents charging, charge heat, OnCharged, and FailureDamage.
        var rBlack = BuildRig(charged: true, energy: 20f, chargeTime: 1f, chargeHeat: 5000f,
            failureCharge: 1.5f, failureDamage: 0.5f, range: 100f);
        var rControl = BuildRig(charged: true, energy: 20f, chargeTime: 1f, chargeHeat: 5000f,
            failureCharge: 1.5f, failureDamage: 0.5f, range: 100f);
        var cwBlack = (ChargedWeapon)rBlack.Gun.Weapon;
        var cwControl = (ChargedWeapon)rControl.Gun.Weapon;
        // Disable reactor and drain the pre-filled input capacitor so the weapon requests power under blackout.
        rBlack.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;
        rControl.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;
        var capField = typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var blackCap = (InputCapacitor)capField.GetValue(cwBlack)!;
        var controlCap = (InputCapacitor)capField.GetValue(cwControl)!;
        blackCap.TrySpend(blackCap.Charge);
        controlCap.TrySpend(controlCap.Charge);
        rBlack.Zone.Update(0.1f); // PowerBus.Step sees demand > 0 with 0 generation -> PowerSupply = 0
        rControl.Zone.Update(0.1f);
        Assert.Equal(0f, rBlack.Gun.Item.PowerSupply, 4);

        var startEvents = 0;
        var chargedEvents = 0;
        var failEvents = 0;
        cwBlack.OnStartCharging += () => startEvents++;
        cwBlack.OnCharged += () => chargedEvents++;
        cwBlack.OnFailed += () => failEvents++;
        var durBefore = rBlack.Gun.Item.EquippableItem.Durability;

        cwBlack.Activate();
        for (var i = 0; i < 30; i++)
        {
            rBlack.Zone.Update(0.1f);
            rControl.Zone.Update(0.1f);
        }

        Assert.Equal(0, startEvents);
        Assert.Equal(0f, cwBlack.Charge);
        Assert.Equal(0, chargedEvents);
        Assert.Equal(0, failEvents);
        Assert.Equal(durBefore, rBlack.Gun.Item.EquippableItem.Durability, 4);
        Assert.Equal(rControl.Gun.Item.Temperature, rBlack.Gun.Item.Temperature, 3);

        // 3. Mid-charge blackout: weapon begins charging under power, then loses reactor -> aborts cleanly
        // without reaching OnCharged or triggering FailureDamage.
        var rMid = BuildRig(charged: true, energy: 20f, chargeTime: 1f, chargeHeat: 0f,
            failureCharge: 1.5f, failureDamage: 0.5f, range: 100f);
        var cwMid = (ChargedWeapon)rMid.Gun.Weapon;
        var midCharged = 0;
        var midFailed = 0;
        cwMid.OnCharged += () => midCharged++;
        cwMid.OnFailed += () => midFailed++;
        var midDurBefore = rMid.Gun.Item.EquippableItem.Durability;

        cwMid.Activate();
        rMid.Zone.Update(0.3f);
        Assert.Equal(0.3f, cwMid.Charge, 3);

        // Cut power mid-charge and drain capacitor so PowerBus reports 0 supply.
        rMid.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;
        var midCap = (InputCapacitor)capField.GetValue(cwMid)!;
        midCap.TrySpend(midCap.Charge);
        for (var i = 0; i < 30; i++) rMid.Zone.Update(0.1f);

        Assert.Equal(0f, cwMid.Charge);
        Assert.False(cwMid.Firing);
        Assert.Equal(0, midCharged);
        Assert.Equal(0, midFailed);
        Assert.Equal(midDurBefore, rMid.Gun.Item.EquippableItem.Durability, 4);
    }

    [Fact]
    public void P1_9_InstantWeaponEmptyMagReloadDoesNotBurnInputCapacitorEnergy()
    {
        // Start with 0 crates so firing the 1-round magazine leaves _ammo == 0 after the post-shot cycle completes.
        var r = BuildRig(energy: 50f, magazine: 1, crates: 0, reload: 0.5f, cooldown: 0.2f, range: 200f);
        var gun = (InstantWeapon)r.Gun.Weapon;
        var cap = (InputCapacitor)typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gun)!;

        // Fill capacitor and fire shot 1, emptying the 1-round magazine.
        r.Zone.Update(1f);
        Assert.Equal(50f, cap.Charge, 3);
        Assert.Equal(1, gun.Ammo);
        gun.Activate();
        gun.Deactivate();
        r.Zone.Update(0.05f);
        Assert.Equal(0, gun.Ammo);

        // Wait past post-shot countdown (0.5s) and capacitor refill; with 0 crates, _ammo remains 0 and gun is ready.
        r.Zone.Update(1f);
        Assert.True(gun.CanFire);
        Assert.Equal(0, gun.Ammo);
        Assert.Equal(50f, cap.Charge, 3);

        // 1. Pulling trigger with empty mag and 0 crates must NOT drain the 50 J capacitor.
        gun.Activate();
        gun.Deactivate();
        r.Zone.Update(0.05f);
        Assert.Equal(50f, cap.Charge, 3);

        // 2. Add 1 crate to cargo and pull trigger: starts reload WITHOUT draining the 50 J capacitor.
        var ammoDesign = r.Items.ItemData.GetByName<SimpleCommodityData>("Missiles");
        Assert.True(r.Shooter.CargoBays[0].TryStore(new SimpleCommodity
        {
            Data = r.Items.ItemData.RefOf<ItemData>(ammoDesign),
            Quantity = 1
        }));
        var reloadBegun = false;
        gun.OnReloadBegin += () => reloadBegun = true;
        gun.Activate();
        gun.Deactivate();
        r.Zone.Update(0.05f);

        Assert.True(reloadBegun);
        Assert.Equal(50f, cap.Charge, 3);
    }

    // ---- P2 #10: TurretController live weapons + FireControl 3D non-convex lobe gap ----

    [Fact]
    public void P2_10_TurretControllerUsesLiveWeaponsAfterUnequipAndEquip()
    {
        var r = BuildRig(turret: true, velocity: 200f, range: 200f, targetRange: 60f);
        var oldItem = r.Gun.Item;
        var oldWeapon = r.Gun.Weapon;
        r.Zone.Update(0.1f);
        Assert.True(oldWeapon.Firing, "fixture: turret fires initial weapon");

        // Unequip old weapon and equip a fresh weapon.
        r.Shooter.Deactivate();
        Assert.NotNull(r.Shooter.TryUnequip(oldItem));
        oldWeapon.Deactivate();

        var freshDesign = r.Items.ItemData.GetByName<WeaponItemData>("Gun");
        var freshUnit = new EquippableItem
        {
            Data = r.Items.ItemData.RefOf<ItemData>(freshDesign),
            Durability = 1f,
            Lot = 1
        };
        Assert.True(r.Shooter.TryEquip(freshUnit, new int2(0, 0)));
        var newWeapon = r.Shooter.Equipment.Single(i => i.EquippableItem == freshUnit).GetBehavior<Weapon>();
        r.Shooter.Activate();

        // Restore tracking after Deactivate()/Activate() cleared contacts, and create a fresh TurretController
        // without calling Initialize() to verify Execute reads live Entity.Weapons directly.
        r.Shooter.SetTarget(r.Target);
        r.Shooter.EntityInfoGathered[r.Target] = 1f;
        r.Shooter.SetIff(r.Target, true);
        r.Target.Velocity = float2(20f, 0f);
        r.Zone.Update(0.1f);
        r.Zone.Update(0.1f);

        Assert.False(oldWeapon.Firing, "unequipped zombie weapon must not be activated by TurretController");
        Assert.True(newWeapon.Firing, "newly equipped weapon must be activated by TurretController");

        var expectedIntercept = FireControl.PredictedIntercept(newWeapon, r.Shooter, r.Target);
        expectedIntercept.y = r.Target.RideHeight(expectedIntercept.xz);
        var expectedAim = normalize(expectedIntercept - r.Shooter.Position);
        Assert.True(dot(normalize(r.Shooter.Aim), expectedAim) > 0.999f);
    }

    [Fact]
    public void P2_10_TraceShot3DPairedLobesSkipEmptyGapBetweenDisconnectedNonConvexLobes()
    {
        // Build a 5x1 Core shape where cells (0,0) and (4,0) correspond to two disconnected 3D box lobes at
        // x in [-2.5, -1.5] and x in [1.5, 2.5], with an empty air gap over x in (-1.5, 1.5) (cell (2,0)).
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 1), damage: 10f, velocity: 0f);
        var shape = e.HullData.Shape;
        var frame = PartSchematicFrame.DefaultCore(shape, 1f);

        var lobe1 = MeshBvh.FromBox(float3(-2.5f, -0.5f, -0.5f), float3(-1.5f, 0.5f, 0.5f));
        var lobe2 = MeshBvh.FromBox(float3(1.5f, -0.5f, -0.5f), float3(2.5f, 0.5f, 0.5f));
        var combined = new MeshBvh.Triangle[lobe1.TriangleCount + lobe2.TriangleCount];
        lobe1.Triangles.CopyTo(combined.AsSpan(0, lobe1.TriangleCount));
        lobe2.Triangles.CopyTo(combined.AsSpan(lobe1.TriangleCount, lobe2.TriangleCount));
        var nonConvexBvh = MeshBvh.FromTriangles(combined);

        var part = new HullHitModel.PartVolume(0, "core", nonConvexBvh, frame, shape, null, -1, Matrix4x4.Identity, Matrix4x4.Identity);
        var model = new HullHitModel(true, new[] { part }, Array.Empty<HullHitModel.MountVolume>(), Array.Empty<HullHitModel.JointNode>());
        typeof(Entity).GetProperty(nameof(Entity.HitModel))!.GetSetMethod(nonPublic: true)!.Invoke(e.Target, new object[] { model });

        var traceMethod = typeof(FireControl).GetMethod("TraceShot3D", BindingFlags.Static | BindingFlags.NonPublic)!;
        var rayOrigin = e.Target.Position + float3(-5f, 0f, 0f);
        var rayDir = float3(1f, 0f, 0f);
        var args = new object[] { e.Target, rayOrigin, rayDir, 20f, 0, int2.zero, float3.zero, float3.zero };
        var hits = (Array)traceMethod.Invoke(null, args)!;

        var cells = new List<int2>();
        foreach (var h in hits)
            cells.Add((int2)h.GetType().GetField("Cell")!.GetValue(h)!);

        Assert.Contains(new int2(0, 0), cells);
        Assert.Contains(new int2(4, 0), cells);
        Assert.DoesNotContain(new int2(2, 0), cells);
    }

    // ---- Soul HOLD Counterexample Regressions (Findings #1–#7) ----

    private static MeshBvh BuildMultiBoxWithSharedInteriorWalls(Shape shape, PartSchematicFrame frame, float halfThickness)
    {
        var tris = new List<MeshBvh.Triangle>(shape.Coordinates.Length * 12);
        var halfU = frame.AxisU * (frame.CellSize * 0.5f);
        var halfV = frame.AxisV * (frame.CellSize * 0.5f);
        var halfN = frame.Normal * halfThickness;
        foreach (var c in shape.Coordinates)
        {
            var center = frame.CellCenterLocal(c);
            var p000 = center - halfU - halfV - halfN;
            var p100 = center + halfU - halfV - halfN;
            var p010 = center - halfU + halfV - halfN;
            var p110 = center + halfU + halfV - halfN;
            var p001 = center - halfU - halfV + halfN;
            var p101 = center + halfU - halfV + halfN;
            var p011 = center - halfU + halfV + halfN;
            var p111 = center + halfU + halfV + halfN;

            tris.Add(new MeshBvh.Triangle(p000, p010, p110)); tris.Add(new MeshBvh.Triangle(p000, p110, p100));
            tris.Add(new MeshBvh.Triangle(p001, p111, p011)); tris.Add(new MeshBvh.Triangle(p001, p101, p111));
            tris.Add(new MeshBvh.Triangle(p000, p001, p011)); tris.Add(new MeshBvh.Triangle(p000, p011, p010));
            tris.Add(new MeshBvh.Triangle(p100, p111, p101)); tris.Add(new MeshBvh.Triangle(p100, p110, p111));
            tris.Add(new MeshBvh.Triangle(p000, p100, p101)); tris.Add(new MeshBvh.Triangle(p000, p101, p001));
            tris.Add(new MeshBvh.Triangle(p010, p111, p110)); tris.Add(new MeshBvh.Triangle(p010, p011, p111));
        }
        return MeshBvh.FromTriangles(tris.ToArray());
    }

    private static List<(int2 Cell, float Entry, float Exit)> InvokeTraceShot3D(Entity target, float3 rayOrigin, float3 rayDir, float maxDist)
    {
        var traceMethod = typeof(FireControl).GetMethod("TraceShot3D", BindingFlags.Static | BindingFlags.NonPublic)!;
        var args = new object[] { target, rayOrigin, rayDir, maxDist, 0, int2.zero, float3.zero, float3.zero };
        var hits = (Array)traceMethod.Invoke(null, args)!;
        var result = new List<(int2, float, float)>(hits.Length);
        foreach (var h in hits)
        {
            var t = h.GetType();
            result.Add((
                (int2)t.GetField("Cell")!.GetValue(h)!,
                (float)t.GetField("Entry")!.GetValue(h)!,
                (float)t.GetField("Exit")!.GetValue(h)!));
        }
        return result;
    }

    private static void SetTargetHitModel(Entity target, MeshBvh bvh, PartSchematicFrame frame, Shape shape)
    {
        var part = new HullHitModel.PartVolume(0, "core", bvh, frame, shape, null, -1, Matrix4x4.Identity, Matrix4x4.Identity);
        var model = new HullHitModel(true, new[] { part }, Array.Empty<HullHitModel.MountVolume>(), Array.Empty<HullHitModel.JointNode>());
        typeof(Entity).GetProperty(nameof(Entity.HitModel))!.GetSetMethod(nonPublic: true)!.Invoke(target, new object[] { model });
    }

    [Fact]
    public void Soul_1_TraceShot3D_5x5FromShapeSlabAndSharedWallMeshNeverSkipInteriorCells()
    {
        var e = Build(TestSettings(cellSize: 2f), SolidShape(5, 5), damage: 10f, velocity: 0f);
        var shape = e.HullData.Shape;
        var frame = PartSchematicFrame.DefaultCore(shape, 2f);
        var bvhs = new[]
        {
            MeshBvh.FromShapeSlab(shape, frame, 0.5f),
            BuildMultiBoxWithSharedInteriorWalls(shape, frame, 0.5f)
        };
        var outerBox = MeshBvh.FromBox(float3(-5f, -0.5f, -5f), float3(5f, 0.5f, 5f));

        var rayHits = new List<MeshBvh.RayHit>();
        var expectedSeg = new List<(int2 Cell, float TEntry, float TExit)>();

        foreach (var bvh in bvhs)
        {
            SetTargetHitModel(e.Target, bvh, frame, shape);

            // Pin Soul's exact failing ray (dist=20, deg=49, off=2.3) plus a multi-angle/offset sweep.
            var testRays = new List<(float Dist, float Deg, float Off)> { (20f, 49f, 2.3f) };
            for (var deg = 0; deg < 360; deg += 17)
            for (var off = -4.0f; off <= 4.0f; off += 1.3f)
                testRays.Add((20f, deg, off));

            foreach (var (dist, deg, off) in testRays)
            {
                var rad = deg * (MathF.PI / 180f);
                var dir = float3(MathF.Cos(rad), 0f, MathF.Sin(rad));
                var right = float3(-dir.z, 0f, dir.x);
                var localOrigin = -dir * dist + right * off;
                var worldOrigin = e.Target.Position + localOrigin;

                rayHits.Clear();
                if (outerBox.RaycastAll(localOrigin, dir, 0f, 200f, rayHits) < 2) continue;
                var outerEnter = rayHits[0].LocalPoint;
                var outerExit = rayHits[rayHits.Count - 1].LocalPoint;
                expectedSeg.Clear();
                frame.WalkSegmentCells(outerEnter, outerExit, shape, expectedSeg);

                var traced = InvokeTraceShot3D(e.Target, worldOrigin, dir, 200f);
                var tracedCells = new HashSet<int2>(traced.Select(x => x.Cell));
                foreach (var sc in expectedSeg)
                {
                    if (sc.TExit - sc.TEntry > 0.05f)
                        Assert.True(tracedCells.Contains(sc.Cell),
                            $"Ray dist={dist}, deg={deg}, off={off} skipped solidly traversed cell {sc.Cell}");
                }
            }
        }
    }

    [Fact]
    public void Soul_1_TraceShot3D_2x1FromShapeSlabPreservesFullDelayedFusePenetrationDepth()
    {
        var e = Build(TestSettings(cellSize: 2f), SolidShape(2, 1), damage: 10f, velocity: 0f);
        var shape = e.HullData.Shape;
        var frame = PartSchematicFrame.DefaultCore(shape, 2f);
        var bvhs = new[]
        {
            MeshBvh.FromShapeSlab(shape, frame, 0.5f),
            BuildMultiBoxWithSharedInteriorWalls(shape, frame, 0.5f)
        };

        foreach (var bvh in bvhs)
        {
            SetTargetHitModel(e.Target, bvh, frame, shape);
            for (var i = 0; i < 30; i++)
            {
                var zOff = -0.8f + i * (1.6f / 29f);
                var yOff = -0.3f + (i % 5) * 0.15f;
                var worldOrigin = e.Target.Position + float3(-12f, yOff, zOff);
                var hits = InvokeTraceShot3D(e.Target, worldOrigin, float3(1f, 0f, 0f), 40f);

                Assert.Equal(2, hits.Count);
                Assert.Contains(hits, h => h.Cell.Equals(new int2(0, 0)));
                Assert.Contains(hits, h => h.Cell.Equals(new int2(1, 0)));
                var firstEntry = hits[0].Entry;
                var maxExit = hits.Max(h => h.Exit);
                Assert.Equal(4f, maxExit - firstEntry, 2);
            }
        }
    }

    [Fact]
    public void Soul_1_TraceShot3D_MultiCellNonConvexLobesSkipAirGapAcrossSlabSharedWallAndMirroredMeshes()
    {
        // 5x1 full Shape so WalkSegmentCells WOULD include cell (2,0) if any segment bridged the gap.
        var e = Build(TestSettings(cellSize: 1f), SolidShape(5, 1), damage: 10f, velocity: 0f);
        var fullShape = e.HullData.Shape;
        var frame = PartSchematicFrame.DefaultCore(fullShape, 1f);

        // Two 2-cell lobes: (0,0),(1,0) and (3,0),(4,0), separated by an air gap over (2,0).
        var lobeShape = HoledShape(5, 1);
        var slabBvh = MeshBvh.FromShapeSlab(lobeShape, frame, 0.5f);
        var sharedWallBvh = BuildMultiBoxWithSharedInteriorWalls(lobeShape, frame, 0.5f);

        // Reversed-winding (X-mirrored GLB equivalent, SignedVolume < 0) copy of sharedWallBvh.
        var flippedTris = new MeshBvh.Triangle[sharedWallBvh.TriangleCount];
        for (var i = 0; i < sharedWallBvh.TriangleCount; i++)
        {
            var t = sharedWallBvh.Triangles[i];
            flippedTris[i] = new MeshBvh.Triangle(t.V0, t.V2, t.V1);
        }
        var mirroredBvh = MeshBvh.FromTriangles(flippedTris);
        Assert.True(MathF.Abs(sharedWallBvh.SignedVolume) > 1e-3f, "fixture: closed slab must have non-zero signed volume");
        Assert.Equal(-MathF.Sign(sharedWallBvh.SignedVolume), MathF.Sign(mirroredBvh.SignedVolume));

        e.Target.Position = float3.zero;
        e.Target.Direction = float2(0f, 1f);
        foreach (var bvh in new[] { slabBvh, sharedWallBvh, mirroredBvh })
        {
            SetTargetHitModel(e.Target, bvh, frame, fullShape);
            var hits = InvokeTraceShot3D(e.Target, float3(-5f, 0f, 0f), float3(1f, 0f, 0f), 20f);
            var cells = hits.Select(h => h.Cell).ToList();

            Assert.Contains(new int2(0, 0), cells);
            Assert.Contains(new int2(1, 0), cells);
            Assert.Contains(new int2(3, 0), cells);
            Assert.Contains(new int2(4, 0), cells);
            Assert.DoesNotContain(new int2(2, 0), cells);

            // Non-vacuous top-back corner silhouette graze: aim directly through Lobe 1's top-back edge
            // (-0.5, +0.5, 0) from 5 m out so Lobe 1's edge is grazed at T ~ 5 before entering Lobe 2 at T ~ 6.
            var grazeDir = normalize(float3(6f, -0.25f, 0f));
            var edgeLocal = float3(-0.5f, 0.5f, 0f);
            var grazeLocalOrigin = edgeLocal - grazeDir * 5f;
            var rawGraze = new List<MeshBvh.RayHit>();
            Assert.True(bvh.RaycastAll(grazeLocalOrigin, grazeDir, 0f, 20f, rawGraze) >= 3,
                "fixture: silhouette graze must hit Lobe 1 edge plus Lobe 2 entry/exit");
            Assert.InRange(rawGraze[0].T, 4.99f, 5.01f);
            var grazeHits = InvokeTraceShot3D(e.Target, grazeLocalOrigin, grazeDir, 20f);
            var grazeCells = grazeHits.Select(h => h.Cell).ToList();
            Assert.All(grazeHits, h => Assert.True(h.Entry > 4.5f, $"Phantom T=0 hit emitted on silhouette graze: {h.Entry}"));
            Assert.DoesNotContain(new int2(0, 0), grazeCells);
            Assert.DoesNotContain(new int2(2, 0), grazeCells);
            Assert.Contains(new int2(3, 0), grazeCells);
            Assert.Contains(new int2(4, 0), grazeCells);
        }
    }

    [Fact]
    public void Soul_2_ConstantWeaponGuardsNonFiniteDtAndPaysPartialDepletionStepAndCleanEmptyMagReload()
    {
        // 1. Non-finite / negative dt guard in Execute; dt == 0f refreshes stats without short-circuiting BehaviorGroup.
        var rGuard = BuildRig(beam: true, damage: 100f, range: 200f, magazine: 3, crates: 2, reload: 1f, beamResolveInterval: 0.1f);
        var beamGuard = (ConstantWeapon)rGuard.Gun.Weapon;
        beamGuard.Activate();
        Assert.False(beamGuard.Execute(float.NaN));
        Assert.False(beamGuard.Execute(float.PositiveInfinity));
        Assert.True(beamGuard.Execute(0f));
        Assert.False(beamGuard.Execute(-0.5f));
        Assert.Equal(0f, beamGuard.PowerRequest(float.NaN));
        Assert.Equal(0f, beamGuard.PowerRequest(-1f));
        var shotsGuard = 0;
        rGuard.Zone.ShotResolved.Subscribe(_ => shotsGuard++);
        rGuard.Zone.Update(0.1f);
        Assert.True(shotsGuard >= 1, "weapon should still fire cleanly after invalid dt calls");

        // 2. Direct-cargo multi-round depletion (MagazineSize=0, AmmoInterval=0.05, crates=1, dt=0.1):
        // must deal paid beam damage for the final crate instead of destroying it with 0 damage.
        var rDirect = BuildRig(beam: true, damage: 100f, range: 200f, magazine: 0, crates: 1, beamResolveInterval: 0.25f);
        var beamDirect = (ConstantWeapon)rDirect.Gun.Weapon;
        ((ConstantWeaponData)beamDirect.WeaponData).AmmoInterval = 0.05f;
        var hullBeforeDirect = rDirect.Target.Hull.Durability;
        var directShots = 0;
        rDirect.Zone.ShotResolved.Subscribe(_ => directShots++);

        beamDirect.Activate();
        rDirect.Zone.Update(0.1f);
        Assert.Equal(0, beamDirect.Reserve);
        Assert.False(beamDirect.Firing);
        Assert.True(directShots >= 1, "final crate must deliver paid beam damage before stopping");
        Assert.Equal(5f, hullBeforeDirect - rDirect.Target.Hull.Durability, 2); // 100 DPS * 0.05s = 5 dmg

        // 2b. Magazine multi-round depletion (MagazineSize=3, _ammo=1, AmmoInterval=0.05, crates=1, dt=0.1):
        // must deal paid beam damage for the final mag round before starting reload.
        var rMagPart = BuildRig(beam: true, damage: 100f, range: 200f, magazine: 3, crates: 1, reload: 1f, beamResolveInterval: 0.25f);
        var beamMagPart = (ConstantWeapon)rMagPart.Gun.Weapon;
        ((ConstantWeaponData)beamMagPart.WeaponData).AmmoInterval = 0.05f;
        var magPartReloads = 0;
        beamMagPart.OnReloadBegin += () => magPartReloads++;
        beamMagPart.Activate();
        rMagPart.Zone.Update(0.1f); // spends 2 of 3 rounds -> _ammo == 1
        Assert.Equal(1, beamMagPart.Ammo);
        var hullBeforeLastMagRound = rMagPart.Target.Hull.Durability;
        var lastMagShots = 0;
        using var magPartSub = rMagPart.Zone.ShotResolved.Subscribe(_ => lastMagShots++);
        rMagPart.Zone.Update(0.1f); // spends final mag round (0.05s), flushes paid beam damage, then begins reload
        Assert.Equal(0, beamMagPart.Ammo);
        Assert.Equal(0, beamMagPart.Reserve);
        Assert.Equal(1, magPartReloads);
        Assert.False(beamMagPart.Firing);
        Assert.True(lastMagShots >= 1, "final magazine round must deliver paid beam damage before reload");
        Assert.True(rMagPart.Target.Hull.Durability < hullBeforeLastMagRound);

        // 3. Magazine empty reload without phantom power billing or OnStartFiring/OnStopFiring flash.
        var rMag = BuildRig(beam: true, damage: 100f, range: 200f, energy: 40f, magazine: 3, crates: 0, reload: 1f, beamResolveInterval: 0.1f);
        var beamMag = (ConstantWeapon)rMag.Gun.Weapon;
        ((ConstantWeaponData)beamMag.WeaponData).AmmoInterval = 0.1f;

        // Fire all 3 magazine rounds with 0 cargo crates -> magazine empty, weapon stopped.
        beamMag.Activate();
        rMag.Zone.Update(0.3f);
        Assert.Equal(0, beamMag.Ammo);
        Assert.False(beamMag.Firing);

        // Add 1 cargo crate and press Activate(): must start reload cleanly with 0 firing power and 0 VFX flash.
        var ammoDesign = rMag.Items.ItemData.GetByName<SimpleCommodityData>("Missiles");
        Assert.True(rMag.Shooter.CargoBays[0].TryStore(new SimpleCommodity
        {
            Data = rMag.Items.ItemData.RefOf<ItemData>(ammoDesign),
            Quantity = 1
        }));
        var startFlashes = 0;
        var stopFlashes = 0;
        var reloadBegins = 0;
        beamMag.OnStartFiring += () => startFlashes++;
        beamMag.OnStopFiring += () => stopFlashes++;
        beamMag.OnReloadBegin += () => reloadBegins++;

        Assert.Equal(0f, beamMag.PowerRequest(0.1f));
        beamMag.Activate();
        Assert.Equal(0, startFlashes);
        Assert.Equal(0, stopFlashes);
        Assert.Equal(1, reloadBegins);
        Assert.Equal(0f, beamMag.PowerRequest(0.1f));
        rMag.Zone.Update(0.1f);
        Assert.Equal(0f, rMag.Shooter.PowerBus.TotalDemand);
    }

    [Fact]
    public void Soul_3_RadiatorOverflowTempRatioCannotInjectNaNOrGrantFreePowerBusPower()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("OverflowRad", new RadiatorData
        {
            Emissivity = Constant(0f),
            PumpedHeat = Constant(10f),
            WasteHeat = Constant(0f),
            EnergyUsage = Constant(10f),
            ThermalMass = Constant(1f),
            TemperatureFloor = 0f
        }));
        cache.Upsert(ToolGear("LowConsumer", new EnergyDrawData { EnergyDraw = Constant(100f), PerSecond = true }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "RadOverflow", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("OverflowRad"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("LowConsumer"))));
        zone.Admit(ship, piloted: false);

        var rad = ship.GetBehavior<Radiator>();
        var lowItem = ship.Equipment.Single(e => e.Data.Name == "LowConsumer");

        // Force radTemp / itemTemperature to overflow to +Inf with WasteHeat = 0 (+Inf * 0 = NaN previously bypassed guard).
        var radPart = ship.Parts[rad.Item.PartIndex];
        foreach (var c in rad.Item.InsetShape.Coordinates)
            radPart.Temperature[c.x, c.y] = 1e-10f;
        typeof(Radiator).GetProperty(nameof(Radiator.RadiatorTemperature))!
            .GetSetMethod(nonPublic: true)!.Invoke(rad, new object[] { 1e38f });

        Assert.Equal(0f, rad.PowerRequest(1f));
        ship.Update(1f);

        Assert.True(float.IsFinite(ship.PowerBus.TotalDemand));
        Assert.True(float.IsFinite(ship.PowerBus.TotalGrant));
        Assert.Equal(0f, ship.PowerBus.TotalGrant);
        Assert.Equal(0f, lowItem.PowerSupply, 4);
        foreach (var c in rad.Item.InsetShape.Coordinates)
            Assert.True(float.IsFinite(radPart.Temperature[c.x, c.y]), $"Hull cell {c} became non-finite");
    }

    [Fact]
    public void Soul_3_RadiatorFloorClampScalesWasteHeatAndNeverNetHeatsHull()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Reactor", new ReactorData
        {
            Charge = Constant(1000f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
        }));
        var twoCellRadGear = ToolGear("TwoCellRad", new RadiatorData
        {
            Emissivity = Constant(0f),
            PumpedHeat = Constant(100f),
            WasteHeat = Constant(50f),
            EnergyUsage = Constant(10f),
            ThermalMass = Constant(1000f),
            TemperatureFloor = 250f
        });
        twoCellRadGear.Shape = SolidShape(2, 1);
        cache.Upsert(twoCellRadGear);
        cache.Upsert(ToolGear("NearFloorRad", new RadiatorData
        {
            Emissivity = Constant(0f),
            PumpedHeat = Constant(100f),
            WasteHeat = Constant(50f),
            EnergyUsage = Constant(10f),
            ThermalMass = Constant(1000f),
            TemperatureFloor = 250f
        }));
        cache.FlushAsync().Wait();

        // 1. 2-cell radiator with Cell A = 500 K, Cell B = 250 K (floor = 250 K): must pump 0 J, request 0 power, and never heat either cell.
        var items1 = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone1 = new Zone(items1, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TwoCellFloor", Owner = null }, null);
        var ship1 = new Ship(items1, zone1, Mint(cache, items1, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship1.TryEquip(Mint(cache, items1, cache.GetByName<GearData>("TwoCellRad"))));
        zone1.Admit(ship1, piloted: false);

        var rad2 = ship1.GetBehavior<Radiator>();
        var part1 = ship1.Parts[rad2.Item.PartIndex];
        var coords2 = rad2.Item.InsetShape.Coordinates;
        Assert.Equal(2, coords2.Length);
        part1.Temperature[coords2[0].x, coords2[0].y] = 500f;
        part1.Temperature[coords2[1].x, coords2[1].y] = 250f;
        typeof(Radiator).GetProperty(nameof(Radiator.RadiatorTemperature))!
            .GetSetMethod(nonPublic: true)!.Invoke(rad2, new object[] { 250f });

        Assert.Equal(0f, rad2.PowerRequest(1f));
        rad2.Execute(1f);
        Assert.Equal(500f, part1.Temperature[coords2[0].x, coords2[0].y], 3);
        Assert.Equal(250f, part1.Temperature[coords2[1].x, coords2[1].y], 3);

        // 2. 1-cell radiator at 251 K above floor 250 K (PumpedHeat=100, WasteHeat=50, dt=10): must cool cleanly without net-heating.
        var items2 = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone2 = new Zone(items2, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "OneCellFloor", Owner = null }, null);
        var ship2 = new Ship(items2, zone2, Mint(cache, items2, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship2.TryEquip(Mint(cache, items2, cache.GetByName<GearData>("NearFloorRad"))));
        zone2.Admit(ship2, piloted: false);

        var rad1 = ship2.GetBehavior<Radiator>();
        var part2 = ship2.Parts[rad1.Item.PartIndex];
        var c0 = rad1.Item.InsetShape.Coordinates[0];
        part2.Temperature[c0.x, c0.y] = 251f;
        part2.ThermalMass[c0.x, c0.y] = 10f;
        typeof(Radiator).GetProperty(nameof(Radiator.RadiatorTemperature))!
            .GetSetMethod(nonPublic: true)!.Invoke(rad1, new object[] { 251f });

        rad1.Execute(10f);
        var afterTemp = part2.Temperature[c0.x, c0.y];
        Assert.True(afterTemp < 251f, $"Floor-clamped radiator net-heated hull cell from 251 K to {afterTemp} K");
        Assert.True(afterTemp >= 250f - 1e-3f, $"Floor-clamped radiator cooled below floor 250 K to {afterTemp} K");
    }

    [Fact]
    public void Soul_4_ChargedWeaponFullCapacitorSurvivesSiblingStarvationAndOnChargedUsesFreshBurstCount()
    {
        // 1. Sibling Tier-Low starvation must NOT block or abort a ChargedWeapon whose own _capacitor is 100% full.
        var r = BuildRig(charged: true, energy: 20f, chargeTime: 0.5f, chargeHeat: 0f, damage: 100f, range: 100f);
        var cw = (ChargedWeapon)r.Gun.Weapon;
        var cap = (InputCapacitor)typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cw)!;
        r.Zone.Update(1f); // fill _capacitor to 100%
        Assert.Equal(20f, cap.Charge, 3);

        // Equip a sibling Tier-Low consumer and shut off the reactor so Tier Low starves (PowerSupply == 0).
        var siblingDesign = ToolGear("Starver", new EnergyDrawData { EnergyDraw = Constant(500f), PerSecond = true });
        r.Items.ItemData.Upsert(siblingDesign);
        r.Items.ItemData.FlushAsync().Wait();
        var siblingUnit = Mint(r.Items.ItemData, r.Items, siblingDesign);
        siblingUnit.PowerTier = PowerTiers.Low;
        r.Shooter.Deactivate();
        Assert.True(r.Shooter.TryEquip(siblingUnit));
        r.Shooter.Activate();
        r.Shooter.SetTarget(r.Target);
        r.Shooter.EntityInfoGathered[r.Target] = 1f;
        r.Shooter.SetIff(r.Target, true);
        r.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;

        r.Zone.Update(0.05f);
        Assert.Equal(0f, r.Gun.Item.PowerSupply, 4);

        var fired = 0;
        cw.OnFire += _ => fired++;
        cw.Activate();
        r.Zone.Update(0.55f);
        Assert.True(cw.Charge >= 1f, $"Full-capacitor ChargedWeapon was falsely aborted on sibling starvation (Charge={cw.Charge})");
        cw.Deactivate();
        r.Zone.Update(0.05f);
        Assert.Equal(1, fired);

        // Second charge with empty capacitor and starved tier IS blocked.
        Assert.Equal(0f, cap.Charge, 3);
        r.Zone.Update(0.05f);
        cw.Activate();
        r.Zone.Update(0.55f);
        Assert.Equal(0f, cw.Charge);

        // 2. OnCharged listener calling Deactivate() -> Trigger() must fire the full-charge BurstCount (4, not stale 2).
        var rBurst = BuildRig(charged: true, burstCount: 2, burstTime: 0.2f, cooldown: 1f, chargeTime: 1f,
            chargeBurstMul: 2f, chargeDamageMul: 3f, damage: 100f, range: 100f);
        var cwBurst = (ChargedWeapon)rBurst.Gun.Weapon;
        var burstFired = 0;
        cwBurst.OnFire += _ => burstFired++;
        cwBurst.OnCharged += () => cwBurst.Deactivate();

        cwBurst.Activate();
        rBurst.Zone.Update(1.0f); // hits _charge == 1 -> OnCharged -> Deactivate() -> Trigger()
        for (var i = 0; i < 10; i++) rBurst.Zone.Update(0.05f);
        Assert.Equal(4, burstFired);
    }

    [Fact]
    public void Soul_5_PowerBusServesSubMicrojouleDemandFromFullCapacitorAndShieldOfflineCannotBeatBrownoutOrLoseFlicker()
    {
        // 1. DrainEvenly must serve 5e-7 J demand on a 1000 J reactorless capacitor ship without deadband starvation.
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("BigCap", new CapacitorData { Capacity = Constant(1000f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("TinyDrain", new EnergyDrawData { EnergyDraw = Constant(5e-5f), PerSecond = true }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TinyCap", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("BigCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("TinyDrain"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var cap = ship.GetBehavior<Capacitor>();
            var drainItem = ship.Equipment.Single(e => e.Data.Name == "TinyDrain");
            cap.AddCharge(1000f);

            ship.Update(0.01f); // demand = 5e-7 J
            Assert.Equal(1f, drainItem.PowerSupply, 4);
            Assert.Equal(ship.PowerBus.TotalDemand, ship.PowerBus.TotalGrant, 9);
            Assert.True(cap.Charge < 1000f, "Real capacitor charge must strictly decrease");
        }

        // 2. Shield offline restore cannot beat blackout/brownout and preserves progress across 1-tick thermal flicker.
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("ZeroReactor", new ReactorData
            {
                Charge = Constant(0f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
            }));
            cache.Upsert(ToolGear("BrownoutReactor", new ReactorData
            {
                Charge = Constant(0.5f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
            }));
            cache.Upsert(ToolGear("FullReactor", new ReactorData
            {
                Charge = Constant(20f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
            }));
            cache.Upsert(ToolGear("Shield", new ShieldData
            {
                Efficiency = Constant(1f), EnergyUsage = Constant(1f), Capacity = Constant(10f),
                RefillDuration = Constant(2f), RestoreDuration = Constant(5f)
            }));
            cache.FlushAsync().Wait();

            // 2a. Blackout: disabling a broken shield must NOT unbreak it.
            var shieldSettings = TestSettings();
            shieldSettings.HeatRadiationMultiplier = 0f;
            var items0 = new ItemManager(1u, cache, new ProvenanceLedger(), shieldSettings, _ => { });
            var zone0 = new Zone(items0, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ShieldBlack", Owner = null }, null);
            var ship0 = new Ship(items0, zone0, Mint(cache, items0, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship0.TryEquip(Mint(cache, items0, cache.GetByName<GearData>("ZeroReactor"))));
            Assert.True(ship0.TryEquip(Mint(cache, items0, cache.GetByName<GearData>("Shield"))));
            zone0.Admit(ship0, piloted: false);
            var s0 = ship0.GetBehavior<Shield>();
            s0.Break();
            s0.Item.Enabled.Value = false;
            for (var i = 0; i < 100; i++) ship0.Update(0.1f);
            Assert.True(s0.Broken);
            Assert.Equal(0f, s0.ReserveCharge);

            // 2b. Brownout (0.5 W vs 2 W restore = 0.25x -> 20s): disabling must NOT unbreak in 5s or 10s.
            var itemsB = new ItemManager(1u, cache, new ProvenanceLedger(), shieldSettings, _ => { });
            var zoneB = new Zone(itemsB, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ShieldBrown", Owner = null }, null);
            var shipB = new Ship(itemsB, zoneB, Mint(cache, itemsB, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(shipB.TryEquip(Mint(cache, itemsB, cache.GetByName<GearData>("BrownoutReactor"))));
            Assert.True(shipB.TryEquip(Mint(cache, itemsB, cache.GetByName<GearData>("Shield"))));
            zoneB.Admit(shipB, piloted: false);
            var sB = shipB.GetBehavior<Shield>();
            sB.Break();
            sB.Item.Enabled.Value = false;
            for (var i = 0; i < 100; i++) shipB.Update(0.1f); // 10s (half of 20s brownout restore)
            Assert.True(sB.Broken, "Disabled shield under 0.25x brownout must not unbreak faster than enabled");
            Assert.Equal(0f, sB.ReserveCharge);
            for (var i = 0; i < 100; i++) shipB.Update(0.1f); // total 20s
            Assert.False(sB.Broken);
            Assert.Equal(0f, sB.ReserveCharge);

            // 2c. 1-tick thermal flicker at 4.9s / 5.0s must NOT wipe accumulated restore progress.
            var itemsF = new ItemManager(1u, cache, new ProvenanceLedger(), shieldSettings, _ => { });
            var zoneF = new Zone(itemsF, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ShieldFlicker", Owner = null }, null);
            var shipF = new Ship(itemsF, zoneF, Mint(cache, itemsF, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(shipF.TryEquip(Mint(cache, itemsF, cache.GetByName<GearData>("FullReactor"))));
            Assert.True(shipF.TryEquip(Mint(cache, itemsF, cache.GetByName<GearData>("Shield"))));
            zoneF.Admit(shipF, piloted: false);
            var sF = shipF.GetBehavior<Shield>();
            sF.Break();
            sF.Item.Enabled.Value = false;
            for (var i = 0; i < 49; i++) shipF.Update(0.1f); // 4.9s
            Assert.True(sF.Broken);
            sF.Item.Enabled.Value = true;
            shipF.Update(0.05f); // 1 active tick
            sF.Item.Enabled.Value = false;
            shipF.Update(0.1f); // finishes final 0.05s without restarting from 0
            Assert.False(sF.Broken);
        }
    }

    [Fact]
    public void Soul_6_MixedReactorsSplitDeficitProportionallyAt30HzTickRate()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("MainReactor", new ReactorData
        {
            Charge = Constant(100f), Efficiency = Constant(0.5f), OverloadEfficiency = Constant(0.5f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("AuxReactor", new ReactorData
        {
            Charge = Constant(1f), Efficiency = Constant(0.5f), OverloadEfficiency = Constant(0.5f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("BigDrain", new EnergyDrawData { EnergyDraw = Constant(121f), PerSecond = true }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Mix30Hz", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MainReactor"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("AuxReactor"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("BigDrain"))));
        zone.Admit(ship, piloted: false);

        var main = ship.Equipment.Single(e => e.Data.Name == "MainReactor").GetBehavior<Reactor>();
        var aux = ship.Equipment.Single(e => e.Data.Name == "AuxReactor").GetBehavior<Reactor>();

        const float dt = 1f / 30f;
        ship.Update(dt);

        var expectedRatio = 121f / 101f;
        Assert.Equal(expectedRatio, main.CurrentLoadRatio, 3);
        Assert.Equal(expectedRatio, aux.CurrentLoadRatio, 3);
        Assert.Equal((20f * dt) * (1f / 101f), aux.Draw, 4);
    }

    [Fact]
    public void Soul_7_ShotCommittedOutcomeRemainsImmutableWhenArrivalShieldStateDiverges()
    {
        var e = Build(TestSettings(commitHorizon: 0.5f, cellSize: 1f), SolidShape(5, 5),
            damage: 90f, velocity: 100f, targetRange: 100f,
            equipShield: true, shieldCapacity: 100f, chargeShield: true);
        var shieldData = (ShieldData)e.Target.Shield.Data;
        shieldData.RefillDuration = Constant(100000f);
        shieldData.RestoreDuration = Constant(100000f);
        e.Zone.Update(0.01f);

        var committed = new Dictionary<int, ShotOutcome>();
        var resolved = new Dictionary<int, ShotOutcome>();
        using var subC = e.Zone.ShotCommitted.Subscribe(o => committed[o.ShotId] = o);
        using var subR = e.Zone.ShotResolved.Subscribe(o => resolved[o.ShotId] = o);

        var id1 = FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);
        var id2 = FireControl.Fire(e.Weapon, e.WeaponItem, e.Shooter);

        for (var i = 0; i < 30; i++) e.Zone.Update(0.05f);

        // Commit does not freeze shield state; ApplyDirectHit clones ShotOutcome when arrival resolves Shielded/ShieldBroken
        // so the ShotCommitted reference held by subscribers is never retroactively mutated.
        Assert.False(committed[id1].Shielded, "Committed outcome for shot 1 must remain unmutated after arrival absorption");
        Assert.False(committed[id1].ShieldBroken);
        Assert.True(resolved[id1].Shielded);
        Assert.False(resolved[id1].ShieldBroken);
        Assert.NotSame(committed[id1], resolved[id1]);

        Assert.False(committed[id2].Shielded);
        Assert.False(committed[id2].ShieldBroken, "Committed outcome for shot 2 must remain unmutated after arrival shield break");
        Assert.False(resolved[id2].Shielded);
        Assert.True(resolved[id2].ShieldBroken);
        Assert.NotSame(committed[id2], resolved[id2]);
    }

    // ---- Soul r2 Counterexample Regressions (Findings #1–#8) ----

    [Fact]
    public void SoulR2_1_PureExitBoxGrazeAndOpenBentPetalsNeverEmitPhantomOriginOrBridgeCavity()
    {
        // 1a. Plain FromBox((-1,-1,-1),(1,1,1)) pure-exit horizontal graze from 20 m out must NEVER emit T = 0.
        var eBox = Build(TestSettings(cellSize: 1f), SolidShape(3, 3), damage: 10f, velocity: 0f);
        eBox.Target.Position = float3.zero;
        eBox.Target.Direction = float2(0f, 1f);
        var boxFrame = PartSchematicFrame.DefaultCore(eBox.HullData.Shape, 1f);
        var boxBvh = MeshBvh.FromBox(float3(-1f, -1f, -1f), float3(1f, 1f, 1f));
        Assert.True(boxBvh.IsTopologicallyClosed);
        Assert.True(boxBvh.HasClosedVolume);
        SetTargetHitModel(eBox.Target, boxBvh, boxFrame, eBox.HullData.Shape);

        // Aim through exact (-1, 0, -1) edge from 20 m out: verify non-vacuously that RaycastAll returns hit(s) at
        // T ~ 20 and TraceShot3D never emits a phantom T = 0 segment.
        var localDir = normalize(float3(0.05f, 0f, -1f));
        var localOrigin = float3(-1f, 0f, -1f) - localDir * 20f;
        var rawBoxHits = new List<MeshBvh.RayHit>();
        Assert.True(boxBvh.RaycastAll(localOrigin, localDir, 0f, 40f, rawBoxHits) > 0, "fixture: box edge graze must produce raw hits");
        var boxHits = InvokeTraceShot3D(eBox.Target, localOrigin, localDir, 40f);
        Assert.NotEmpty(boxHits);
        Assert.All(boxHits, h =>
        {
            Assert.True(h.Entry > 19f, $"Box edge graze emitted phantom T=0 entry ({h.Entry})");
            Assert.True(h.Exit > 19f, $"Box edge graze emitted invalid exit ({h.Exit})");
        });

        // Verify a ray genuinely originating INSIDE the closed box DOES emit T = 0 -> exit, proving ContainsPoint works both ways.
        var insideHits = InvokeTraceShot3D(eBox.Target, float3.zero, float3(1f, 0f, 0f), 10f);
        Assert.NotEmpty(insideHits);
        Assert.Equal(0f, insideHits[0].Entry, 4);

        // Stepped closed hull outer corner graze: must never emit phantom T = 0 entry.
        var steppedShape = new Shape(3, 2);
        steppedShape[new int2(0, 0)] = true; steppedShape[new int2(1, 0)] = true; steppedShape[new int2(2, 0)] = true;
        steppedShape[new int2(1, 1)] = true; steppedShape[new int2(2, 1)] = true;
        var steppedFrame = PartSchematicFrame.DefaultCore(steppedShape, 1f);
        var steppedBvh = MeshBvh.FromShapeSlab(steppedShape, steppedFrame, 0.5f);
        Assert.True(steppedBvh.HasClosedVolume);
        SetTargetHitModel(eBox.Target, steppedBvh, steppedFrame, steppedShape);
        var corner11 = steppedFrame.Origin + float3(0.5f, 0f, 1.5f);
        var pureExitDir = normalize(float3(0.05f, 0f, 1f));
        var steppedOrigin = corner11 - pureExitDir * 20f;
        rawBoxHits.Clear();
        Assert.True(steppedBvh.RaycastAll(steppedOrigin, pureExitDir, 0f, 40f, rawBoxHits) > 0,
            "fixture: stepped hull outer corner graze must produce raw hits");
        var steppedHits = InvokeTraceShot3D(eBox.Target, steppedOrigin, pureExitDir, 40f);
        Assert.NotEmpty(steppedHits);
        Assert.All(steppedHits, h => Assert.True(h.Entry > 15f, $"Stepped corner graze emitted phantom T=0 entry ({h.Entry})"));

        // 1b. Open bent 2-quad armor petal & open C-bent plate must report IsTopologicallyClosed == false and
        // HasClosedVolume == false (never emit T = 0 or bridge empty interior cavity over cell (2,0)).
        var bentPetal = MeshBvh.FromTriangles(new[]
        {
            new MeshBvh.Triangle(float3(-1f, -0.5f, 0f), float3(0f, -0.5f, 0.5f), float3(0f, 0.5f, 0.5f)),
            new MeshBvh.Triangle(float3(-1f, -0.5f, 0f), float3(0f, 0.5f, 0.5f), float3(-1f, 0.5f, 0f)),
            new MeshBvh.Triangle(float3(0f, -0.5f, 0.5f), float3(1f, -0.5f, 0f), float3(1f, 0.5f, 0f)),
            new MeshBvh.Triangle(float3(0f, -0.5f, 0.5f), float3(1f, 0.5f, 0f), float3(0f, 0.5f, 0.5f)),
        });
        Assert.False(bentPetal.IsTopologicallyClosed, "Open 2-quad bent petal must not be classified as topologically closed");
        Assert.False(bentPetal.HasClosedVolume, "Open 2-quad bent petal must not be classified as a closed volume");
        SetTargetHitModel(eBox.Target, bentPetal, boxFrame, eBox.HullData.Shape);
        var petalHits = InvokeTraceShot3D(eBox.Target, float3(0f, 0f, -10f), float3(0f, 0f, 1f), 20f);
        Assert.NotEmpty(petalHits);
        Assert.All(petalHits, h => Assert.True(h.Entry > 9f, $"Concave side of open bent petal emitted phantom T=0 ({h.Entry})"));
        var eOpen = Build(TestSettings(cellSize: 1f), SolidShape(5, 1), damage: 10f, velocity: 0f);
        var openFrame = PartSchematicFrame.DefaultCore(eOpen.HullData.Shape, 1f);

        // Open C-bent plate: left wall at x = -2, back wall at z = +0.5, right wall at x = +2 (open cavity over (2,0)).
        var cPlate = MeshBvh.FromTriangles(new[]
        {
            // Left wall at x = -2
            new MeshBvh.Triangle(float3(-2f, -0.5f, -0.5f), float3(-2f, -0.5f, 0.5f), float3(-2f, 0.5f, 0.5f)),
            new MeshBvh.Triangle(float3(-2f, -0.5f, -0.5f), float3(-2f, 0.5f, 0.5f), float3(-2f, 0.5f, -0.5f)),
            // Back wall at z = +0.5
            new MeshBvh.Triangle(float3(-2f, -0.5f, 0.5f), float3(2f, -0.5f, 0.5f), float3(2f, 0.5f, 0.5f)),
            new MeshBvh.Triangle(float3(-2f, -0.5f, 0.5f), float3(2f, 0.5f, 0.5f), float3(-2f, 0.5f, 0.5f)),
            // Right wall at x = +2
            new MeshBvh.Triangle(float3(2f, -0.5f, 0.5f), float3(2f, -0.5f, -0.5f), float3(2f, 0.5f, -0.5f)),
            new MeshBvh.Triangle(float3(2f, -0.5f, 0.5f), float3(2f, 0.5f, -0.5f), float3(2f, 0.5f, 0.5f)),
        });
        Assert.False(cPlate.IsTopologicallyClosed, "Open C-bent plate must not be classified as topologically closed");
        Assert.False(cPlate.HasClosedVolume, "Open C-bent plate must not be classified as a closed volume");

        SetTargetHitModel(eOpen.Target, cPlate, openFrame, eOpen.HullData.Shape);
        var cHits = InvokeTraceShot3D(eOpen.Target, eOpen.Target.Position + float3(-5f, 0f, 0f), float3(1f, 0f, 0f), 20f);
        Assert.NotEmpty(cHits);
        Assert.All(cHits, h => Assert.True(h.Entry > 2f, $"Open plate emitted phantom T=0 entry ({h.Entry})"));
        var cCells = cHits.Select(h => h.Cell).ToList();
        Assert.Contains(new int2(0, 0), cCells);
        Assert.Contains(new int2(4, 0), cCells);
        Assert.DoesNotContain(new int2(2, 0), cCells);
    }

    [Fact]
    public void SoulR2_2_ConcaveUShapeFromShapeSlabAndStaggeredLobeGrazesNeverSkipCellsOrBridgeGaps()
    {
        // 2a. 5x2 concave U-shape: solid bar (0,0)..(4,0) plus towers (0,1) and (4,1).
        var uShape = new Shape(5, 2);
        for (var x = 0; x < 5; x++) uShape[new int2(x, 0)] = true;
        uShape[new int2(0, 1)] = true;
        uShape[new int2(4, 1)] = true;

        var eU = Build(TestSettings(cellSize: 1f), uShape, damage: 10f, velocity: 0f);
        eU.Target.Direction = float2(0f, 1f);
        var uFrame = PartSchematicFrame.DefaultCore(uShape, 1f);
        var uBvh = MeshBvh.FromShapeSlab(uShape, uFrame, 0.5f);
        Assert.True(uBvh.IsTopologicallyClosed);
        Assert.True(uBvh.HasClosedVolume);
        SetTargetHitModel(eU.Target, uBvh, uFrame, uShape);

        // Exact +X ray strictly inside row y = 0 at z = z_seam - 5e-7 (catches tower (0,1)'s +U wall via overhang).
        var zSeam = uFrame.Origin.z + 0.5f * uFrame.CellSize;
        var uOrigin = eU.Target.Position + float3(-10f, 0f, zSeam - 5e-7f);
        var uHits = InvokeTraceShot3D(eU.Target, uOrigin, float3(1f, 0f, 0f), 30f);
        var uCells = uHits.Select(h => h.Cell).ToList();
        for (var x = 0; x < 5; x++)
            Assert.Contains(new int2(x, 0), uCells);
        Assert.All(uHits, h => Assert.True(h.Entry > 5f, $"Unexpected near-origin hit at T={h.Entry}"));

        // 2b. Staggered 2-lobe FromShapeSlab: (0,0),(1,0) and (3,0),(4,0),(3,1),(4,1) over full 5x2 Shape so
        // bridging across empty gap (2,0)/(2,1) would register those cells.
        var full5x2 = SolidShape(5, 2);
        var stagShape = new Shape(5, 2);
        stagShape[new int2(0, 0)] = true; stagShape[new int2(1, 0)] = true;
        stagShape[new int2(3, 0)] = true; stagShape[new int2(4, 0)] = true;
        stagShape[new int2(3, 1)] = true; stagShape[new int2(4, 1)] = true;

        var eStag = Build(TestSettings(cellSize: 1f), full5x2, damage: 10f, velocity: 0f);
        eStag.Target.Position = float3.zero;
        eStag.Target.Direction = float2(0f, 1f);
        var stagFrame = PartSchematicFrame.DefaultCore(full5x2, 1f);
        var stagBvh = MeshBvh.FromShapeSlab(stagShape, stagFrame, 0.5f);
        Assert.True(stagBvh.IsTopologicallyClosed);
        SetTargetHitModel(eStag.Target, stagBvh, stagFrame, full5x2);

        // Non-vacuous staggered graze: aim along du=+3, dv=+1 across exact (-U/+V) corners of Lobe 1 (u=-0.5, v=0.5)
        // at T=5.0 and Lobe 2 (u=2.5, v=1.5) at T=8.1623 across empty space over (2,1).
        var p1 = stagFrame.Origin + float3(-0.5f, 0f, 0.5f);
        var p2 = stagFrame.Origin + float3(2.5f, 0f, 1.5f);
        var stagDir = normalize(p2 - p1);
        var stagLocalOrigin = p1 - stagDir * 5f;
        var rawStagHits = new List<MeshBvh.RayHit>();
        Assert.True(stagBvh.RaycastAll(stagLocalOrigin, stagDir, 0f, 30f, rawStagHits) >= 2,
            "fixture: staggered corner graze must hit both lobe corners");
        var stagHits = InvokeTraceShot3D(eStag.Target, stagLocalOrigin, stagDir, 30f);
        var stagCells = stagHits.Select(h => h.Cell).ToList();
        Assert.DoesNotContain(new int2(2, 0), stagCells);
        Assert.DoesNotContain(new int2(2, 1), stagCells);
        Assert.All(stagHits, h => Assert.True(h.Entry > 4.5f, $"Staggered graze emitted phantom T=0 entry ({h.Entry})"));
    }

    [Fact]
    public void SoulR2_3_ShieldOfflineRestoreSucceedsUnderTierLowWeaponsAndCapacitorShipsWithoutDoubleCounting()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Reactor100", new ReactorData
        {
            Charge = Constant(100f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("Reactor20", new ReactorData
        {
            Charge = Constant(20f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("LowWeaponDrain120", new EnergyDrawData { EnergyDraw = Constant(120f), PerSecond = true }));
        cache.Upsert(ToolGear("BigCap", new CapacitorData { Capacity = Constant(1000f), Efficiency = Constant(1f) }));
        cache.Upsert(ToolGear("Shield100", new ShieldData
        {
            Efficiency = Constant(1f), EnergyUsage = Constant(1f), Capacity = Constant(100f),
            RefillDuration = Constant(2f), RestoreDuration = Constant(5f)
        }));
        cache.Upsert(ToolGear("Shield10", new ShieldData
        {
            Efficiency = Constant(1f), EnergyUsage = Constant(1f), Capacity = Constant(10f),
            RefillDuration = Constant(2f), RestoreDuration = Constant(5f)
        }));
        cache.FlushAsync().Wait();

        var settings = TestSettings();
        settings.HeatRadiationMultiplier = 0f;

        // 3a. Tier-Low weapons (120 W) exceeding 100 W reactor must NOT deadlock Tier-High Shield (20 W restore) F4 recovery.
        var itemsA = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zoneA = new Zone(itemsA, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TierLowNoDeadlock", Owner = null }, null);
        var shipA = new Ship(itemsA, zoneA, Mint(cache, itemsA, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(shipA.TryEquip(Mint(cache, itemsA, cache.GetByName<GearData>("Reactor100"))));
        Assert.True(shipA.TryEquip(Mint(cache, itemsA, cache.GetByName<GearData>("Shield100"))));
        var lowUnit = Mint(cache, itemsA, cache.GetByName<GearData>("LowWeaponDrain120"));
        lowUnit.PowerTier = PowerTiers.Low;
        Assert.True(shipA.TryEquip(lowUnit));
        zoneA.Admit(shipA, piloted: false);

        var sA = shipA.GetBehavior<Shield>();
        var lowItemA = shipA.Equipment.Single(e => e.Data.Name == "LowWeaponDrain120");
        sA.Break();
        sA.Item.Enabled.Value = false;
        for (var i = 0; i < 50; i++)
        {
            shipA.Update(0.1f); // 5.0s == RestoreDuration
            if (i < 49) Assert.Equal(80f / 120f, lowItemA.PowerSupply, 3); // exact conservation: 20 W shield + 80 W low = 100 W
        }
        Assert.False(sA.Broken, "Tier-High shield offline F4 recovery must not deadlock behind Tier-Low weapons");
        Assert.Equal(0f, sA.ReserveCharge);

        // 3b. Capacitor-powered ship (0 W reactor, 1000 J bus cap) recovers offline broken shield by paying real 10 J.
        var itemsB = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zoneB = new Zone(itemsB, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "CapShipRestore", Owner = null }, null);
        var shipB = new Ship(itemsB, zoneB, Mint(cache, itemsB, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(shipB.TryEquip(Mint(cache, itemsB, cache.GetByName<GearData>("BigCap"))));
        Assert.True(shipB.TryEquip(Mint(cache, itemsB, cache.GetByName<GearData>("Shield10"))));
        zoneB.Admit(shipB, piloted: false);
        shipB.Update(0f);
        var capB = shipB.GetBehavior<Capacitor>();
        capB.AddCharge(1000f);

        var sB = shipB.GetBehavior<Shield>();
        sB.Break();
        sB.Item.Enabled.Value = false;
        for (var i = 0; i < 50; i++) shipB.Update(0.1f); // 5.0s
        Assert.False(sB.Broken, "Capacitor-powered ship must not permanently deadlock offline broken shield");
        Assert.Equal(0f, sB.ReserveCharge);
        Assert.Equal(990f, capB.Charge, 1);

        // 3c. Reactor (20 W) + empty bus capacitor (0/1000 J) must NOT double-count generation into both cap and shield.
        var itemsC = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zoneC = new Zone(itemsC, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "NoDoubleCount", Owner = null }, null);
        var shipC = new Ship(itemsC, zoneC, Mint(cache, itemsC, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(shipC.TryEquip(Mint(cache, itemsC, cache.GetByName<GearData>("Reactor20"))));
        Assert.True(shipC.TryEquip(Mint(cache, itemsC, cache.GetByName<GearData>("BigCap"))));
        Assert.True(shipC.TryEquip(Mint(cache, itemsC, cache.GetByName<GearData>("Shield10"))));
        zoneC.Admit(shipC, piloted: false);
        shipC.Update(0f);
        var capC = shipC.GetBehavior<Capacitor>();

        var sC = shipC.GetBehavior<Shield>();
        sC.Break();
        sC.Item.Enabled.Value = false;
        for (var i = 0; i < 50; i++) shipC.Update(0.1f); // 5.0s: 100 J generated, 10 J spent on shield restore -> 90 J banked
        Assert.False(sC.Broken);
        Assert.Equal(0f, sC.ReserveCharge);
        Assert.Equal(90f, capC.Charge, 1);
    }

    [Theory]
    [InlineData(2e7f, 0.99f, 0.99f, 1f)]
    [InlineData(2e7f, 1.0001f, 1.0001f, 1f)]
    [InlineData(1e8f, 5.0f, 5.0f, 1f)]
    public void SoulR2_4_PowerBusDoublePrecisionPreventsFloat32CancellationPhantomEnergyAndCriticalBlackout(
        float totalDemand, float generation, float expectedGrant, float expectedCriticalSupply)
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Reactor", new ReactorData
        {
            Charge = Constant(generation), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("CritDrain", new EnergyDrawData { EnergyDraw = Constant(0.5f), PerSecond = true }));
        cache.Upsert(ToolGear("HugeLowDrain", new EnergyDrawData { EnergyDraw = Constant(totalDemand - 0.5f), PerSecond = true }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "CancelTest", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor"))));
        var critUnit = Mint(cache, items, cache.GetByName<GearData>("CritDrain"));
        critUnit.PowerTier = PowerTiers.Critical;
        var lowUnit = Mint(cache, items, cache.GetByName<GearData>("HugeLowDrain"));
        lowUnit.PowerTier = PowerTiers.Low;
        Assert.True(ship.TryEquip(critUnit));
        Assert.True(ship.TryEquip(lowUnit));
        zone.Admit(ship, piloted: false);

        ship.Update(1f);

        var critItem = ship.Equipment.Single(e => e.Data.Name == "CritDrain");
        Assert.Equal(expectedGrant, ship.PowerBus.TotalGrant, 3);
        Assert.Equal(expectedCriticalSupply, critItem.PowerSupply, 4);
    }

    [Fact]
    public void SoulR2_5_ConstantWeaponInactiveActivateNeverConsumesCargoOrEmitsStuckStart()
    {
        // Empty-mag disabled beam with cargo crates must NOT consume cargo or start reload on Activate().
        var r = BuildRig(beam: true, damage: 100f, range: 200f, energy: 40f, magazine: 3, crates: 0, reload: 1f, beamResolveInterval: 0.1f);
        var beam = (ConstantWeapon)r.Gun.Weapon;
        ((ConstantWeaponData)beam.WeaponData).AmmoInterval = 0.1f;

        beam.Activate();
        r.Zone.Update(0.3f); // drain all 3 rounds
        Assert.Equal(0, beam.Ammo);
        Assert.False(beam.Firing);

        var ammoDesign = r.Items.ItemData.GetByName<SimpleCommodityData>("Missiles");
        Assert.True(r.Shooter.CargoBays[0].TryStore(new SimpleCommodity
        {
            Data = r.Items.ItemData.RefOf<ItemData>(ammoDesign),
            Quantity = 2
        }));

        var starts = 0;
        var reloads = 0;
        beam.OnStartFiring += () => starts++;
        beam.OnReloadBegin += () => reloads++;

        beam.Item.Enabled.Value = false;
        Assert.False(beam.Item.Active.Value);
        beam.Activate();

        Assert.Equal(2, beam.Reserve);
        Assert.Equal(0, starts);
        Assert.Equal(0, reloads);
        Assert.False(beam.Firing);

        // Full-ammo disabled, destroyed, and thermally-shut-down beams must also refuse Activate() without
        // consuming cargo or emitting stuck OnStartFiring.
        var rFull = BuildRig(beam: true, damage: 100f, range: 200f, magazine: 3, crates: 1, beamResolveInterval: 0.1f);
        var beamFull = (ConstantWeapon)rFull.Gun.Weapon;
        rFull.Shooter.Update(0f); // run initial UpdatePerformance so DurabilityOnline/ThermalOnline are live
        var fullStarts = 0;
        beamFull.OnStartFiring += () => fullStarts++;
        beamFull.Item.Enabled.Value = false;
        beamFull.Activate();
        Assert.False(beamFull.Firing);
        Assert.Equal(0, fullStarts);

        // Thermally shut down (cooked above MaximumTemperature, Enabled still true):
        beamFull.Item.Enabled.Value = true;
        var part = rFull.Shooter.Parts[beamFull.Item.PartIndex];
        foreach (var c in part.Shape.Coordinates)
        {
            part.Temperature[c.x, c.y] = beamFull.Item.Data.MaximumTemperature + 500f;
            part.NewTemperature[c.x, c.y] = beamFull.Item.Data.MaximumTemperature + 500f;
        }
        rFull.Shooter.Update(0f);
        Assert.False(beamFull.Item.ThermalOnline.Value);
        Assert.True(beamFull.Item.DurabilityOnline.Value);
        beamFull.Activate();
        Assert.False(beamFull.Firing);
        Assert.Equal(0, fullStarts);

        // Destroyed (Durability == 0):
        foreach (var c in part.Shape.Coordinates)
        {
            part.Temperature[c.x, c.y] = beamFull.Item.Data.OptimalTemperature;
            part.NewTemperature[c.x, c.y] = beamFull.Item.Data.OptimalTemperature;
        }
        beamFull.Item.EquippableItem.Durability = 0f;
        rFull.Shooter.Update(0f);
        Assert.True(beamFull.Item.EquippableItem.IsDestroyed);
        beamFull.Activate();
        Assert.False(beamFull.Firing);
        Assert.Equal(0, fullStarts);
    }

    [Fact]
    public void SoulR2_6_RadiatorSubOneKelvinAboveFloorNeverNetHeatsAndPowerRequestGuardsOverflow()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("SubKelvinRad", new RadiatorData
        {
            Emissivity = Constant(0f),
            PumpedHeat = Constant(100f),
            WasteHeat = Constant(50f),
            EnergyUsage = Constant(10f),
            ThermalMass = Constant(1000f),
            TemperatureFloor = 250f
        }));
        cache.Upsert(ToolGear("OverflowPumpRad", new RadiatorData
        {
            Emissivity = Constant(0f),
            PumpedHeat = Constant(1e37f),
            WasteHeat = Constant(0f),
            EnergyUsage = Constant(10f),
            ThermalMass = Constant(1000f),
            TemperatureFloor = 0f
        }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "SubKelvin", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("SubKelvinRad"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("OverflowPumpRad"))));
        zone.Admit(ship, piloted: false);

        // 0 < itemTemp - floorTemp = 0.2 K < 1 K: effective pump is 20 W < wasteRate 50 W -> must refuse both request & execute.
        var subRad = ship.Equipment.Single(e => e.Data.Name == "SubKelvinRad").GetBehavior<Radiator>();
        var part = ship.Parts[subRad.Item.PartIndex];
        var c0 = subRad.Item.InsetShape.Coordinates[0];
        part.Temperature[c0.x, c0.y] = 250.2f;
        part.ThermalMass[c0.x, c0.y] = 10f;
        typeof(Radiator).GetProperty(nameof(Radiator.RadiatorTemperature))!
            .GetSetMethod(nonPublic: true)!.Invoke(subRad, new object[] { 250.2f });

        Assert.Equal(0f, subRad.PowerRequest(10f));
        subRad.Execute(10f);
        Assert.Equal(250.2f, part.Temperature[c0.x, c0.y], 3);

        // Overflowing pumpedHeat * dT must return 0 from PowerRequest (matching Execute).
        var overRad = ship.Equipment.Single(e => e.Data.Name == "OverflowPumpRad").GetBehavior<Radiator>();
        var c1 = overRad.Item.InsetShape.Coordinates[0];
        part.Temperature[c1.x, c1.y] = 1000f;
        Assert.Equal(0f, overRad.PowerRequest(1f));
    }

    [Fact]
    public void SoulR2_7_PowerBusDrainEvenlyStepsAtMostOneCapOnSubUlpAndUsesSmallerCapWithoutUlpWaste()
    {
        // 1. 10 x 1e6 J caps serving 0.1 W at 30 Hz (0.003333 J): must step ONLY 1 capacitor by 1 ULP (not all 10).
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Big", HullType = HullType.Ship, Shape = SolidShape(7, 7), Durability = 100, Mass = 1000 });
            var megaCapGear = ToolGear("MegaCap", new CapacitorData { Capacity = Constant(1e6f), Efficiency = Constant(0.5f) });
            megaCapGear.MaximumTemperature = 1e6f; // pre-charging 1e6 J @ 0.5 eff heats cell past 10k K; keep thermally online for DrainEvenly test
            cache.Upsert(megaCapGear);
            cache.Upsert(ToolGear("SmallDrain", new EnergyDrawData { EnergyDraw = Constant(0.1f), PerSecond = true }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "SubUlp10", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Big")), new EntitySettings());
            for (var i = 0; i < 10; i++)
                Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MegaCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("SmallDrain"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var caps = ship.GetBehaviors<Capacitor>().ToArray();
            foreach (var c in caps) c.AddCharge(1e6f);

            ship.Update(1f / 30f);

            var drainItem = ship.Equipment.Single(e => e.Data.Name == "SmallDrain");
            Assert.Equal(1f, drainItem.PowerSupply, 4);
            Assert.Equal(1, caps.Count(c => c.Charge < 1e6f));
            Assert.Equal(9, caps.Count(c => c.Charge == 1e6f));
            var totalDropped = caps.Sum(c => 1e6f - c.Charge);
            Assert.Equal(0.0625f, totalDropped, 5); // exactly 1 ULP on 1 cap, not 0.625f across 10 caps
        }

        // 2. Mixed caps (1 x 10 J + 9 x 1e6 J) serving 0.003333 J: small cap serves exact draw; large caps untouched.
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Big", HullType = HullType.Ship, Shape = SolidShape(7, 7), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("MegaCap", new CapacitorData { Capacity = Constant(1e6f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("MiniCap", new CapacitorData { Capacity = Constant(10f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("SmallDrain", new EnergyDrawData { EnergyDraw = Constant(0.1f), PerSecond = true }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "SubUlpMix", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Big")), new EntitySettings());
            for (var i = 0; i < 9; i++)
                Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MegaCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MiniCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("SmallDrain"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var megaCaps = ship.Equipment.Where(e => e.Data.Name == "MegaCap").Select(e => e.GetBehavior<Capacitor>()).ToArray();
            var miniCap = ship.Equipment.Single(e => e.Data.Name == "MiniCap").GetBehavior<Capacitor>();
            foreach (var c in megaCaps) c.AddCharge(1e6f);
            miniCap.AddCharge(10f);

            const float dt = 1f / 30f;
            ship.Update(dt);

            Assert.Equal(1f, ship.Equipment.Single(e => e.Data.Name == "SmallDrain").PowerSupply, 4);
            Assert.All(megaCaps, c => Assert.Equal(1e6f, c.Charge));
            Assert.Equal(10f - 0.1f * dt, miniCap.Charge, 5);
        }
    }

    // ---- Soul r3 regression pins (Findings #1-#7) ----

    [Fact]
    public void SoulR3_1_ContainsPointSkipsCoplanarBranchCutOnXMirroredSharedWallsAndExteriorFaces()
    {
        static MeshBvh.Triangle[] BoxTris(float3 lo, float3 hi) => MeshBvh.FromBox(lo, hi).Triangles.ToArray();
        static MeshBvh.Triangle[] MirrorX(MeshBvh.Triangle[] src) =>
            src.Select(t => new MeshBvh.Triangle(
                float3(-t.V0.x, t.V0.y, t.V0.z),
                float3(-t.V1.x, t.V1.y, t.V1.z),
                float3(-t.V2.x, t.V2.y, t.V2.z))).ToArray();

        // 1a. X-mirrored 2-box hull sharing the y = 0 midplane (SignedVolume < 0, OutwardFrontFace == false).
        // Horizontal ray along y = 0 from (-5, 0, 0.1) in (+1, 0, 0) must classify midPt (0, 0, 0.1) as inside
        // and TraceShot3D must hit ALL 4 interior cells along the ray (never cancel -2π + π + π = 0).
        var stackedRaw = BoxTris(float3(-2f, -1f, -0.5f), float3(2f, 0f, 0.5f))
            .Concat(BoxTris(float3(-2f, 0f, -0.5f), float3(2f, 1f, 0.5f)))
            .ToArray();
        var mirroredStacked = MeshBvh.FromTriangles(MirrorX(stackedRaw));
        Assert.True(mirroredStacked.IsTopologicallyClosed);
        Assert.True(mirroredStacked.HasClosedVolume);
        Assert.True(mirroredStacked.SignedVolume < -1f, "fixture: X-mirrored 2-box hull must have negative signed volume");
        Assert.True(mirroredStacked.ContainsPoint(float3(0f, 0f, 0.1f)), "Interior point on shared y=0 wall must classify inside");
        Assert.True(mirroredStacked.ContainsPoint(float3(0f, 0f, 0f)), "Origin on shared y=0 wall must classify inside");

        var eHull = Build(TestSettings(cellSize: 1f), SolidShape(4, 1), damage: 10f, velocity: 0f);
        eHull.Target.Position = float3.zero;
        eHull.Target.Direction = float2(0f, 1f);
        var frame = PartSchematicFrame.DefaultCore(eHull.HullData.Shape, 1f);
        SetTargetHitModel(eHull.Target, mirroredStacked, frame, eHull.HullData.Shape);

        var hits = InvokeTraceShot3D(eHull.Target, float3(-5f, 0f, 0.1f), float3(1f, 0f, 0f), 20f);
        var hitCells = hits.Select(h => h.Cell).Distinct().ToHashSet();
        for (var x = 0; x < 4; x++)
            Assert.Contains(new int2(x, 0), hitCells);

        // 1b. Plain and X-mirrored FromBox((-1,-1,-1),(1,1,1)): ContainsPoint must return false uniformly on all 6
        // exterior faces regardless of triangle diagonal / IEEE-754 signed-zero bit, and true at interior points.
        var plainBox = MeshBvh.FromBox(float3(-1f, -1f, -1f), float3(1f, 1f, 1f));
        var mirroredBox = MeshBvh.FromTriangles(MirrorX(plainBox.Triangles.ToArray()));
        float3[] exteriorFaceProbes =
        {
            float3(1f, 0.2f, -0.3f), float3(-1f, 0.2f, -0.3f),
            float3(0.2f, 1f, -0.3f), float3(0.2f, -1f, -0.3f),
            float3(0.3f, -0.2f, 1f), float3(-0.3f, 0.2f, 1f),
            float3(0.3f, -0.2f, -1f), float3(-0.3f, 0.2f, -1f),
        };
        foreach (var pt in exteriorFaceProbes)
        {
            Assert.False(plainBox.ContainsPoint(pt), $"Plain box exterior face {pt} must return false");
            Assert.False(mirroredBox.ContainsPoint(pt), $"X-mirrored box exterior face {pt} must return false");
        }
        Assert.True(plainBox.ContainsPoint(float3(0f, 0f, 0f)));
        Assert.True(mirroredBox.ContainsPoint(float3(0f, 0f, 0f)));
    }

    [Fact]
    public void SoulR3_2_OfflineBrokenShieldConservesEnergyHonorsPrioritySplitsSameTierAndBlocksDestroyed()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(7, 7), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Reactor100", new ReactorData
        {
            Charge = Constant(100f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("BigCap", new CapacitorData { Capacity = Constant(1000f), Efficiency = Constant(1f) }));
        cache.Upsert(ToolGear("Drain100", new EnergyDrawData { EnergyDraw = Constant(100f), PerSecond = true }));
        cache.Upsert(ToolGear("Drain40", new EnergyDrawData { EnergyDraw = Constant(40f), PerSecond = true }));
        cache.Upsert(ToolGear("Drain30", new EnergyDrawData { EnergyDraw = Constant(30f), PerSecond = true }));
        cache.Upsert(ToolGear("Shield100", new ShieldData
        {
            Efficiency = Constant(1f), EnergyUsage = Constant(1f), Capacity = Constant(100f),
            RefillDuration = Constant(1f), RestoreDuration = Constant(1f)
        }));
        cache.Upsert(ToolGear("Shield50", new ShieldData
        {
            Efficiency = Constant(1f), EnergyUsage = Constant(1f), Capacity = Constant(50f),
            RefillDuration = Constant(1f), RestoreDuration = Constant(1f)
        }));
        cache.FlushAsync().Wait();

        var settings = TestSettings();
        settings.HeatRadiationMultiplier = 0f;

        // 2a. Zero-cap conservation: 100 W reactor + 100 W Tier-Low consumer + 100 W offline broken Tier-High shield.
        // Tier-High shield takes all 100 J and restores; Tier-Low MUST get PowerSupply == 0 (never 200 J from 100 W!).
        {
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ConserveZeroCap", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor100"))));
            var lowUnit = Mint(cache, items, cache.GetByName<GearData>("Drain100"));
            lowUnit.PowerTier = PowerTiers.Low;
            Assert.True(ship.TryEquip(lowUnit));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Shield100"))));
            zone.Admit(ship, piloted: false);

            var shield = ship.GetBehavior<Shield>();
            var lowItem = ship.Equipment.Single(e => e.Data.Name == "Drain100");
            shield.Break();
            shield.Item.Enabled.Value = false;

            ship.Update(1f);
            Assert.False(shield.Broken);
            Assert.Equal(0f, shield.ReserveCharge);
            Assert.Equal(0f, shield.Item.PowerSupply, 4);
            Assert.Equal(0f, lowItem.PowerSupply, 4);
            Assert.Equal(100f, ship.PowerBus.TotalGrant, 3);
        }

        // 2b. Reactor load honesty: 100 W reactor supplying ONLY a 100 W offline broken shield must run at 100% load (not throttled 0%).
        {
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ReactorLoadHonest", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor100"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Shield100"))));
            zone.Admit(ship, piloted: false);

            var reactor = ship.GetBehavior<Reactor>();
            var shield = ship.GetBehavior<Shield>();
            shield.Break();
            shield.Item.Enabled.Value = false;

            ship.Update(0.5f); // half restored -> reactor supplying full 50 J of 50 J generated
            Assert.True(shield.Broken);
            Assert.Equal(0f, ship.PowerBus.NetDraw, 3);
            Assert.Equal(1f, reactor.CurrentLoadRatio, 3);
        }

        // 2c. With bus capacitor: 100 W reactor + empty 1000 J cap + 40 W High + 30 W Low + 50 W offline High shield (dt=1s).
        // Total demand 120 J, generation 100 J -> cap stays 0 J, High (40 + 50) fully met, Low gets 10/30 -> exact 100 J total.
        {
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ConserveWithCap", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor100"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("BigCap"))));
            var highUnit = Mint(cache, items, cache.GetByName<GearData>("Drain40"));
            highUnit.PowerTier = PowerTiers.High;
            var lowUnit = Mint(cache, items, cache.GetByName<GearData>("Drain30"));
            lowUnit.PowerTier = PowerTiers.Low;
            Assert.True(ship.TryEquip(highUnit));
            Assert.True(ship.TryEquip(lowUnit));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Shield50"))));
            zone.Admit(ship, piloted: false);

            var cap = ship.GetBehavior<Capacitor>();
            var shield = ship.GetBehavior<Shield>();
            var highItem = ship.Equipment.Single(e => e.Data.Name == "Drain40");
            var lowItem = ship.Equipment.Single(e => e.Data.Name == "Drain30");
            shield.Break();
            shield.Item.Enabled.Value = false;

            ship.Update(1f);
            Assert.Equal(0f, cap.Charge, 3);
            Assert.False(shield.Broken);
            Assert.Equal(1f, highItem.PowerSupply, 4);
            Assert.Equal(10f / 30f, lowItem.PowerSupply, 4);
            Assert.Equal(100f, ship.PowerBus.TotalGrant, 3);
        }

        // 2d. Multi-shield priority (Tier-Low equipped BEFORE Tier-High) and same-tier 50%/50% split.
        {
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "MultiShieldPrio", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor100"))));
            var lowShieldUnit = Mint(cache, items, cache.GetByName<GearData>("Shield100"));
            lowShieldUnit.PowerTier = PowerTiers.Low;
            var highShieldUnit = Mint(cache, items, cache.GetByName<GearData>("Shield100"));
            highShieldUnit.PowerTier = PowerTiers.High;
            Assert.True(ship.TryEquip(lowShieldUnit));  // equipped FIRST
            Assert.True(ship.TryEquip(highShieldUnit)); // equipped SECOND
            zone.Admit(ship, piloted: false);

            var shields = ship.GetBehaviors<Shield>().ToArray();
            var lowShield = shields[0];
            var highShield = shields[1];
            lowShield.Break(); lowShield.Item.Enabled.Value = false;
            highShield.Break(); highShield.Item.Enabled.Value = false;

            ship.Update(1f);
            Assert.False(highShield.Broken, "Tier-High offline broken shield must beat earlier-equipped Tier-Low shield");
            Assert.True(lowShield.Broken, "Tier-Low offline broken shield must starve when Tier-High takes all 100 J");

            // Same-tier split: two Tier-High 100 W offline broken shields on 100 W reactor split 50%/50% -> both take 2s.
            lowShieldUnit.PowerTier = PowerTiers.High;
            highShield.Break();
            ship.Update(1f); // 50% each
            Assert.True(lowShield.Broken, "Same-tier shield 1 must not claim 100% and starve shield 2");
            Assert.True(highShield.Broken, "Same-tier shield 2 must split 50%/50%");
            ship.Update(1f); // 100% each
            Assert.False(lowShield.Broken);
            Assert.False(highShield.Broken);
        }

        // 2e. Destroyed broken shield (Durability == 0) must drain 0 J from bus capacitors and never fire OnRestored.
        {
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "DestroyedShield", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("BigCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Shield100"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var cap = ship.GetBehavior<Capacitor>();
            cap.AddCharge(1000f);
            var shield = ship.GetBehavior<Shield>();
            var restoredEvents = 0;
            shield.OnRestored += () => restoredEvents++;
            shield.Break();
            shield.Item.EquippableItem.Durability = 0f; // destroyed

            for (var i = 0; i < 20; i++) ship.Update(0.1f);
            Assert.True(shield.Broken);
            Assert.Equal(0, restoredEvents);
            Assert.Equal(1000f, cap.Charge, 3);
        }
    }

    [Fact]
    public void SoulR3_3_DrainEvenlyMixedCapacitorBanksNeverOverDrain()
    {
        // Counterexample 1: 1 x 10 J + 9 x 1e6 J, draw = 0.2 J -> must remove ~0.2 J (not 1.8875 J across all 10 caps!).
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Big", HullType = HullType.Ship, Shape = SolidShape(7, 7), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("MegaCap", new CapacitorData { Capacity = Constant(1e6f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("MiniCap", new CapacitorData { Capacity = Constant(10f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("Drain", new EnergyDrawData { EnergyDraw = Constant(0.2f), PerSecond = true }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "MixOver1", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Big")), new EntitySettings());
            for (var i = 0; i < 9; i++)
                Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MegaCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MiniCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Drain"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var megaCaps = ship.Equipment.Where(e => e.Data.Name == "MegaCap").Select(e => e.GetBehavior<Capacitor>()).ToArray();
            var miniCap = ship.Equipment.Single(e => e.Data.Name == "MiniCap").GetBehavior<Capacitor>();
            foreach (var c in megaCaps) c.AddCharge(1e6f);
            miniCap.AddCharge(10f);

            ship.Update(1f);
            Assert.Equal(1f, ship.Equipment.Single(e => e.Data.Name == "Drain").PowerSupply, 4);
            Assert.All(megaCaps, c => Assert.Equal(1e6f, c.Charge));
            var totalRemoved = (10d - miniCap.Charge) + megaCaps.Sum(c => 1e6d - c.Charge);
            Assert.InRange(totalRemoved, 0.2d, 0.20001d);
        }

        // Counterexample 2: 1 x 1e6 J + 9 x 2e6 J, draw = 0.5 J -> must remove exact 0.5 J (not 5.0 J!).
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Big", HullType = HullType.Ship, Shape = SolidShape(7, 7), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("Cap2M", new CapacitorData { Capacity = Constant(2e6f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("Cap1M", new CapacitorData { Capacity = Constant(1e6f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("Drain", new EnergyDrawData { EnergyDraw = Constant(0.5f), PerSecond = true }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "MixOver2", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Big")), new EntitySettings());
            for (var i = 0; i < 9; i++)
                Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Cap2M"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Cap1M"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Drain"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var caps2M = ship.Equipment.Where(e => e.Data.Name == "Cap2M").Select(e => e.GetBehavior<Capacitor>()).ToArray();
            var cap1M = ship.Equipment.Single(e => e.Data.Name == "Cap1M").GetBehavior<Capacitor>();
            foreach (var c in caps2M) c.AddCharge(2e6f);
            cap1M.AddCharge(1e6f);

            ship.Update(1f);
            Assert.Equal(1f, ship.Equipment.Single(e => e.Data.Name == "Drain").PowerSupply, 4);
            Assert.All(caps2M, c => Assert.Equal(2e6f, c.Charge));
            Assert.Equal(999999.5f, cap1M.Charge);
        }
    }

    [Fact]
    public void SoulR3_4_PowerBusDoubleCapacitorConservationAtHighScale()
    {
        // 4a. False overload prevention: totalDem = 1e8, totalGen = 4.1, 2e8 J cap -> NetDraw == 0, GrantRatio == 1.
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("Reactor", new ReactorData
            {
                Charge = Constant(4.1f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
            }));
            cache.Upsert(ToolGear("HugeCap", new CapacitorData { Capacity = Constant(2e8f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("HugeDrain", new EnergyDrawData { EnergyDraw = Constant(1e8f), PerSecond = true }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "HighScaleDrain", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("HugeCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("HugeDrain"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var cap = ship.GetBehavior<Capacitor>();
            cap.AddCharge(2e8f);

            ship.Update(1f);
            Assert.Equal(0f, ship.PowerBus.NetDraw, 4);
            Assert.Equal(1f, ship.PowerBus.GrantRatio, 5);
            Assert.Equal(1e8f, ship.PowerBus.TotalGrant, 1);
            Assert.Equal(1f, ship.Equipment.Single(e => e.Data.Name == "HugeDrain").PowerSupply, 5);
        }

        // 4b. Phantom capacitor charge prevention: totalGen = 1e8, totalDem = 3.9, empty 2e8 J cap.
        // Deposited charge + consumer grant must NEVER exceed totalGen (no +3.9 J phantom energy).
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("Reactor", new ReactorData
            {
                Charge = Constant(1e8f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
            }));
            cache.Upsert(ToolGear("HugeCap", new CapacitorData { Capacity = Constant(2e8f), Efficiency = Constant(1f) }));
            cache.Upsert(ToolGear("SmallDrain", new EnergyDrawData { EnergyDraw = Constant(3.9f), PerSecond = true }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "HighScaleFill", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("HugeCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("SmallDrain"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var cap = ship.GetBehavior<Capacitor>();
            ship.Update(1f);

            Assert.Equal(1f, ship.Equipment.Single(e => e.Data.Name == "SmallDrain").PowerSupply, 5);
            Assert.True((double)cap.Charge + 3.9d <= 1e8d, $"Phantom capacitor energy created: cap={cap.Charge}, dem=3.9, gen=1e8");
            Assert.Equal(99999992f, cap.Charge);
            Assert.Equal(-4.1f, ship.PowerBus.NetDraw, 3);
        }

        // 4c. Surplus > float.MaxValue (two 2e38 reactors + 1e38 cap): NetDraw must report full -3e38 unabsorbed surplus.
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("MegaReactor", new ReactorData
            {
                Charge = Constant(2e38f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
            }));
            cache.Upsert(ToolGear("MegaCap", new CapacitorData { Capacity = Constant(1e38f), Efficiency = Constant(1f) }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "OverflowSurplus", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MegaReactor"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MegaReactor"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MegaCap"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            ship.Update(1f);
            Assert.True(ship.PowerBus.NetDraw <= -2.9e38f && float.IsFinite(ship.PowerBus.NetDraw),
                $"Expected unabsorbed surplus ~ -3e38, got {ship.PowerBus.NetDraw}");
        }
    }

    [Fact]
    public void SoulR3_5_DuplicatedOpenCPlateRejectedAndMixedWindingClosedLobesBothHit()
    {
        // 5a. Duplicated same-winding open C-plate (every rim edge has undirected count 2, directed balance ±2)
        // AND double-sided zero-thickness C-plate (opposite winding) must BOTH report IsTopologicallyClosed == false
        // and never bridge the open cavity at (2,0).
        var cTris = new[]
        {
            new MeshBvh.Triangle(float3(-2f, -0.5f, -0.5f), float3(-2f, -0.5f, 0.5f), float3(-2f, 0.5f, 0.5f)),
            new MeshBvh.Triangle(float3(-2f, -0.5f, -0.5f), float3(-2f, 0.5f, 0.5f), float3(-2f, 0.5f, -0.5f)),
            new MeshBvh.Triangle(float3(-2f, -0.5f, 0.5f), float3(2f, -0.5f, 0.5f), float3(2f, 0.5f, 0.5f)),
            new MeshBvh.Triangle(float3(-2f, -0.5f, 0.5f), float3(2f, 0.5f, 0.5f), float3(-2f, 0.5f, 0.5f)),
            new MeshBvh.Triangle(float3(2f, -0.5f, 0.5f), float3(2f, -0.5f, -0.5f), float3(2f, 0.5f, -0.5f)),
            new MeshBvh.Triangle(float3(2f, -0.5f, 0.5f), float3(2f, 0.5f, -0.5f), float3(2f, 0.5f, 0.5f)),
        };
        var duplicatedC = MeshBvh.FromTriangles(cTris.Concat(cTris).ToArray());
        Assert.False(duplicatedC.IsTopologicallyClosed, "Duplicated same-winding open C-plate must fail directed half-edge closure");
        Assert.False(duplicatedC.HasClosedVolume);
        Assert.False(duplicatedC.ContainsPoint(float3.zero));

        var doubleSidedC = MeshBvh.FromTriangles(cTris.Concat(cTris.Select(t => new MeshBvh.Triangle(t.V0, t.V2, t.V1))).ToArray());
        Assert.False(doubleSidedC.IsTopologicallyClosed, "Double-sided zero-thickness open C-plate must not be classified as closed volume");
        Assert.False(doubleSidedC.HasClosedVolume);
        Assert.False(doubleSidedC.ContainsPoint(float3.zero));

        var eOpen = Build(TestSettings(cellSize: 1f), SolidShape(5, 1), damage: 10f, velocity: 0f);
        eOpen.Target.Position = float3.zero;
        eOpen.Target.Direction = float2(0f, 1f);
        var openFrame = PartSchematicFrame.DefaultCore(eOpen.HullData.Shape, 1f);
        SetTargetHitModel(eOpen.Target, duplicatedC, openFrame, eOpen.HullData.Shape);
        var dupHits = InvokeTraceShot3D(eOpen.Target, float3(-5f, 0f, 0f), float3(1f, 0f, 0f), 20f);
        var dupCells = dupHits.Select(h => h.Cell).ToHashSet();
        Assert.Contains(new int2(0, 0), dupCells);
        Assert.Contains(new int2(4, 0), dupCells);
        Assert.DoesNotContain(new int2(2, 0), dupCells);

        // 5b. Closed 2-lobe mesh combining an outward lobe [-2.5,-0.5] (V1 = +2) and an equal-volume X-mirrored
        // inward lobe [0.5,2.5] (V2 = -2, total SignedVolume == 0) separated by an air gap [-0.5, 0.5]:
        // BOTH lobes must classify inside, gap outside, and TraceShot3D must hit cells (0,0),(1,0),(3,0),(4,0) while skipping (2,0).
        var leftLobe = MeshBvh.FromBox(float3(-2.5f, -0.5f, -0.5f), float3(-0.5f, 0.5f, 0.5f)).Triangles.ToArray();
        var rightMirroredLobe = leftLobe.Select(t => new MeshBvh.Triangle(
            float3(-t.V0.x, t.V0.y, t.V0.z),
            float3(-t.V1.x, t.V1.y, t.V1.z),
            float3(-t.V2.x, t.V2.y, t.V2.z))).ToArray();
        var mixedBvh = MeshBvh.FromTriangles(leftLobe.Concat(rightMirroredLobe).ToArray());
        Assert.True(mixedBvh.IsTopologicallyClosed);
        Assert.True(mixedBvh.HasClosedVolume, "Equal-volume oppositely-wound closed pods must remain closed volumes");
        Assert.True(MathF.Abs(mixedBvh.SignedVolume) < 1e-4f, "fixture: equal opposite lobes cancel global SignedVolume to 0");
        Assert.True(mixedBvh.ContainsPoint(float3(-1.5f, 0f, 0f)), "Outward left lobe interior must classify inside");
        Assert.True(mixedBvh.ContainsPoint(float3(1.5f, 0f, 0f)), "Mirrored inward right lobe interior must classify inside");
        Assert.False(mixedBvh.ContainsPoint(float3(0f, 0f, 0f)), "Air gap between lobes must classify outside");

        SetTargetHitModel(eOpen.Target, mixedBvh, openFrame, eOpen.HullData.Shape);
        var mixedHits = InvokeTraceShot3D(eOpen.Target, float3(-5f, 0f, 0f), float3(1f, 0f, 0f), 20f);
        var mixedCells = mixedHits.Select(h => h.Cell).ToHashSet();
        Assert.Contains(new int2(0, 0), mixedCells);
        Assert.Contains(new int2(1, 0), mixedCells);
        Assert.DoesNotContain(new int2(2, 0), mixedCells);
        Assert.Contains(new int2(3, 0), mixedCells);
        Assert.Contains(new int2(4, 0), mixedCells);
    }

    [Fact]
    public void SoulR3_6_ConstantWeaponRejectsNewlyEquippedAndRepairedOverheatedBeamsBeforeTick()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData
        {
            Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000,
            Hardpoints = { new HardpointData { Type = HardpointType.Sensors, Position = new int2(2, 2), Shape = new Shape() } }
        });
        var ammoKey = new CultRecordKey("ammo:r3beam");
        cache.Upsert(typeof(SimpleCommodityData), new SimpleCommodityData { Name = "R3Cell" }, ammoKey);
        cache.Upsert(typeof(CargoBayData), new CargoBayData
        {
            Name = "Cargo", Shape = new Shape(), Durability = 10,
            MinimumTemperature = 0, MaximumTemperature = 1000, OptimalTemperature = 280, PlateauWidth = 400,
            InteriorShape = SolidShape(4, 4)
        }, new CultRecordKey("gear:r3cargo"));
        var beamData = new WeaponItemData
        {
            Name = "OverheatBeam",
            Hardpoint = HardpointType.Sensors,
            Shape = new Shape(),
            Durability = 10f,
            MinimumTemperature = 0f,
            MaximumTemperature = 400f,
            OptimalTemperature = 280f,
            PlateauWidth = 100f,
            Behaviors =
            {
                new ConstantWeaponData
                {
                    Damage = Constant(10f),
                    Range = Constant(100f),
                    AmmoType = new CultRecordRef<SimpleCommodityData>(ammoKey),
                    MagazineSize = 2,
                    AmmoInterval = 0.5f,
                    ReloadTime = 1f
                }
            }
        };
        cache.Upsert(typeof(WeaponItemData), beamData, new CultRecordKey("gear:overheatbeam"));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "OverheatAct", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<CargoBayData>("Cargo"))));

        // Pre-heat the entire hull well past MaximumTemperature = 400 K before equipping the beam & admitting.
        for (var x = 0; x < 5; x++)
        for (var y = 0; y < 5; y++)
        {
            ship.Parts[0].Temperature[x, y] = 900f;
            ship.Parts[0].NewTemperature[x, y] = 900f;
        }

        Assert.True(ship.CargoBays[0].TryStore(new SimpleCommodity
        {
            Data = new CultRecordRef<ItemData>(ammoKey),
            Quantity = 3
        }));

        // 6a. Newly-equipped beam on already-overheated hull before any Entity.Update() must refuse Activate().
        var beamUnit = Mint(cache, items, beamData);
        Assert.True(ship.TryEquip(beamUnit));
        zone.Admit(ship, piloted: false);
        var beam = ship.GetBehavior<ConstantWeapon>();
        var startFires = 0;
        beam.OnStartFiring += () => startFires++;

        Assert.False(beam.Item.DurabilityOnline.Value);
        beam.Activate();
        Assert.False(beam.Firing);
        Assert.Equal(0, startFires);
        Assert.Equal(3, ship.CountItemsInCargo(ammoKey));

        // 6b. Destroyed + overheated beam repaired (Durability > 0) while still overheated must refuse Activate() before next tick.
        beam.Item.EquippableItem.Durability = 0f;
        ship.Update(0.1f); // UpdatePerformance sets DurabilityOnline = false, ThermalOnline = false
        Assert.False(beam.Item.DurabilityOnline.Value);
        Assert.False(beam.Item.ThermalOnline.Value);
        beam.Item.EquippableItem.Durability = 10f; // repaired while hull is still overheated (> 400 K)

        beam.Activate();
        Assert.False(beam.Firing);
        Assert.Equal(0, startFires);
        Assert.Equal(3, ship.CountItemsInCargo(ammoKey));

        // 6c. Empty-mag beam that is destroyed + overheated and then repaired while still overheated must not spend cargo via TryBeginReload().
        var reloads = 0;
        beam.OnReloadBegin += () => reloads++;
        typeof(ConstantWeapon).GetField("_ammo", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(beam, 0);
        beam.Activate();
        Assert.False(beam.Firing);
        Assert.Equal(0, reloads);
        Assert.Equal(3, ship.CountItemsInCargo(ammoKey));
    }

    [Fact]
    public void SoulR3_7_RadiatorPowerRequestGuardsEffectivePumpedEnergyOverflowAndZeroThermalMass()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("DtOverflowRad", new RadiatorData
        {
            Emissivity = Constant(0f),
            PumpedHeat = Constant(1e35f),
            WasteHeat = Constant(0f),
            EnergyUsage = Constant(10f),
            ThermalMass = Constant(1000f),
            TemperatureFloor = 0f
        }));
        cache.Upsert(ToolGear("ZeroMassRad", new RadiatorData
        {
            Emissivity = Constant(0f),
            PumpedHeat = Constant(100f),
            WasteHeat = Constant(0f),
            EnergyUsage = Constant(10f),
            ThermalMass = Constant(0f),
            TemperatureFloor = 0f
        }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "RadParity", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("DtOverflowRad"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("ZeroMassRad"))));
        zone.Admit(ship, piloted: false);

        // 7a. effectivePumpedHeat = 1e35 * 1000 = 1e38 (finite), but effectivePumpedHeat * 10f = +Inf -> PowerRequest must return 0.
        var dtOverRad = ship.Equipment.Single(e => e.Data.Name == "DtOverflowRad").GetBehavior<Radiator>();
        var part = ship.Parts[dtOverRad.Item.PartIndex];
        var c0 = dtOverRad.Item.InsetShape.Coordinates[0];
        part.Temperature[c0.x, c0.y] = 1000f;
        part.ThermalMass[c0.x, c0.y] = 10f;
        Assert.Equal(0f, dtOverRad.PowerRequest(10f));

        // 7b. ThermalMass == 0 -> Execute early-outs without pumping, so PowerRequest must also return 0.
        var zeroMassRad = ship.Equipment.Single(e => e.Data.Name == "ZeroMassRad").GetBehavior<Radiator>();
        var c1 = zeroMassRad.Item.InsetShape.Coordinates[0];
        part.Temperature[c1.x, c1.y] = 500f;
        part.ThermalMass[c1.x, c1.y] = 10f;
        Assert.Equal(0f, zeroMassRad.PowerRequest(1f));
    }

    // ---- Soul r4 regression pins (Findings #1-#3) ----

    [Theory]
    [InlineData(2.1f, 100f, 0.1f, 1000f)]   // bit-exact Charge=2.1f, surplus=10.0f deadlock
    [InlineData(16.3f, 100f, 1f, 1000f)]    // Charge=16.3f, surplus=100.0f
    [InlineData(50.1f, 128.1f, 1f, 1000f)]  // Charge=50.1f, surplus=128.1f
    public void SoulR4_1_TryComputeSafeFillNeverDeadlocksWhenSafeNextMinusBeforeRoundsUp(
        float initialCharge, float reactorWatts, float dt, float capacity)
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Reactor", new ReactorData
        {
            Charge = Constant(reactorWatts), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(ToolGear("Cap", new CapacitorData { Capacity = Constant(capacity), Efficiency = Constant(1f) }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "FillDeadlock", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Cap"))));
        zone.Admit(ship, piloted: false);

        ship.Update(0f);
        var cap = ship.GetBehavior<Capacitor>();
        cap.AddCharge(initialCharge);
        Assert.Equal(initialCharge, cap.Charge);

        var expectedSurplus = (double)reactorWatts * dt;
        ship.Update(dt);

        var deposited = (double)cap.Charge - initialCharge;
        Assert.True(deposited >= expectedSurplus * 0.9999d,
            $"Capacitor froze or dropped surplus at Charge={initialCharge}, surplus={expectedSurplus}: deposited={deposited}");
        Assert.True(deposited <= expectedSurplus,
            $"Phantom energy created: deposited={deposited} > surplus={expectedSurplus}");
        // Multi-tick charging must continue progressing smoothly without stalling.
        var afterFirst = cap.Charge;
        ship.Update(dt);
        Assert.True(cap.Charge > afterFirst + (float)(expectedSurplus * 0.999d));
    }

    [Fact]
    public void SoulR4_2_FillEvenlyFallsBackToSmallestCapWhenPerCapShareIsSubUlp()
    {
        // 2a. 2 x 1e8f caps (Capacity = 2e8f, ulp = 8.0f), surplus = 8.0 J: share = 4.0f rounds to 0,
        // so fallback must deposit exact 8.0 J into one cap with NetDraw == 0 (never drop all 8 J).
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("Reactor8", new ReactorData
            {
                Charge = Constant(8f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
            }));
            cache.Upsert(ToolGear("HugeCap", new CapacitorData { Capacity = Constant(2e8f), Efficiency = Constant(1f) }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "FillFallback2x1e8", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor8"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("HugeCap"))));
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("HugeCap"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var caps = ship.GetBehaviors<Capacitor>().ToArray();
            foreach (var c in caps) c.AddCharge(1e8f);

            ship.Update(1f);
            var gained = caps.Sum(c => (double)c.Charge - 1e8d);
            Assert.Equal(8.0d, gained, 5);
            Assert.Equal(0f, ship.PowerBus.NetDraw, 4);
        }

        // 2b. 4 x 1e6f caps (Capacity = 2e6f, ulp = 0.0625f), surplus = 0.12 J/tick: share = 0.03 < 0.03125f,
        // so fallback must deposit 0.0625 J per tick (no stall, zero phantom charge, rotating across caps).
        using (var cache = OpenTempCatalog())
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
            cache.Upsert(ToolGear("Reactor012", new ReactorData
            {
                Charge = Constant(0.12f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
            }));
            cache.Upsert(ToolGear("MegaCap", new CapacitorData { Capacity = Constant(2e6f), Efficiency = Constant(1f) }));
            cache.FlushAsync().Wait();

            var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "FillFallback4x1e6", Owner = null }, null);
            var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
            Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor012"))));
            for (var i = 0; i < 4; i++)
                Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("MegaCap"))));
            zone.Admit(ship, piloted: false);

            ship.Update(0f);
            var caps = ship.GetBehaviors<Capacitor>().ToArray();
            foreach (var c in caps) c.AddCharge(1e6f);

            for (var t = 0; t < 4; t++)
                ship.Update(1f);

            var totalGained = caps.Sum(c => (double)c.Charge - 1e6d);
            Assert.Equal(0.25d, totalGained, 5); // 4 ticks * 0.0625 J = 0.25 J
            Assert.All(caps, c => Assert.Equal(1000000.0625f, c.Charge));
        }
    }

    [Fact]
    public void SoulR4_3_TurretControllerSkipsOverheatedPreTickWeaponForLeadCalculation()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData
        {
            Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(4, 0), Shape = new Shape() }
            }
        });
        cache.Upsert(ToolGear("TurretCtrl", new TurretControllerData()));
        var slowHealthy = new WeaponItemData
        {
            Name = "HealthySlow", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 10f,
            MinimumTemperature = 0f, MaximumTemperature = 1000f, OptimalTemperature = 280f, PlateauWidth = 400f,
            Behaviors =
            {
                new InstantWeaponData
                {
                    Damage = Constant(10f), Velocity = Constant(200f), Range = Constant(1000f),
                    MinRange = Constant(0f), Cooldown = Constant(0.5f), Count = Constant(1f)
                }
            }
        };
        var fastOverheated = new WeaponItemData
        {
            Name = "OverheatedFast", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 10f,
            MinimumTemperature = 0f, MaximumTemperature = 400f, OptimalTemperature = 280f, PlateauWidth = 100f,
            Behaviors =
            {
                new InstantWeaponData
                {
                    Damage = Constant(10f), Velocity = Constant(2000f), Range = Constant(1000f),
                    MinRange = Constant(0f), Cooldown = Constant(0.5f), Count = Constant(1f)
                }
            }
        };
        cache.Upsert(typeof(WeaponItemData), slowHealthy, new CultRecordKey("gear:r4slow"));
        cache.Upsert(typeof(WeaponItemData), fastOverheated, new CultRecordKey("gear:r4fast"));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TurretOverheatLead", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        var target = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("TurretCtrl"))));
        Assert.True(ship.TryEquip(Mint(cache, items, slowHealthy), new int2(0, 0)));
        Assert.True(ship.TryEquip(Mint(cache, items, fastOverheated), new int2(4, 0)));

        // Overheat ONLY cell (4,0) under the fast weapon before any UpdatePerformance() tick runs.
        ship.Parts[0].Temperature[4, 0] = 900f;
        ship.Parts[0].NewTemperature[4, 0] = 900f;

        ship.Position = float3.zero;
        target.Position = float3(200f, 0f, 0f);
        target.Velocity = float2(0f, 50f);
        zone.Admit(ship, piloted: false);
        zone.Admit(target, piloted: false);
        ship.SetTarget(target);

        var turret = ship.GetBehavior<TurretController>();
        turret.Execute(0.02f);

        // Healthy weapon has Velocity=200 -> intercept lead z ~ 50/200 = 0.25 (vs overheated Velocity=2000 -> ~0.025).
        Assert.InRange(ship.Aim.z, 0.20f, 0.30f);
    }
}
