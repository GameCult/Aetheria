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
}
