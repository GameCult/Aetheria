/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using System.Reflection;
using System.Text;
using Aetheria.Client.Input;
using Aetheria.Client.Rendering;
using Aetheria.Client.Session;
using Aetheria.Client.Ui;
using CultMath;
using Fensalir.Contracts.Input;
using Fensalir.D3D12;
using GameCult.Caching;
using Vortice.DXGI;

namespace Aetheria.Client.Tests;

public sealed class SaltyWave2Tests
{
    // P0 #3: Uncompressed SurfaceHeight/PatchHeight formulas preserve full ship/camera clearance
    // across deep gravity wells (-450m) and outer rims (+300m); FoldShaderTime prevents 32Hz stutter at t=10^6s.
    [Theory]
    [InlineData(-4500f)]
    [InlineData(-450f)]
    [InlineData(-250f)]
    [InlineData(0f)]
    [InlineData(300f)]
    public void ZoneEnvironmentMaps_UncompressedHeightsStayStrictlyBelowShipAtAnyWellDepth(float fieldY)
    {
        var surfH = ZoneEnvironmentMaps.ComputeWorldSurfaceHeight(fieldY);
        var patchLow = ZoneEnvironmentMaps.ComputeWorldPatchHeight(fieldY, 0f);
        var patchMid = ZoneEnvironmentMaps.ComputeWorldPatchHeight(fieldY, 0.37f);
        var patchHigh = ZoneEnvironmentMaps.ComputeWorldPatchHeight(fieldY, 1f);

        Assert.Equal(fieldY - ZoneEnvironmentMaps.SurfaceClearance, surfH, 3);
        Assert.Equal(fieldY - ZoneEnvironmentMaps.PatchClearance + 3.7f, patchMid, 3);
        Assert.True(surfH <= fieldY - 90f, $"SurfaceHeight {surfH} must stay >= 90m below fieldY={fieldY}");
        Assert.True(patchLow < fieldY - 10f, $"PatchHeight low {patchLow} too close to fieldY={fieldY}");
        Assert.True(patchHigh <= fieldY - 4f, $"PatchHeight high {patchHigh} must stay strictly below ship deck fieldY={fieldY}");
    }

    [Fact]
    public void AetheriaSkyShader_HasNoFakeSkyboxSun()
    {
        var root = FindAetheriaRoot();
        var hlsl = File.ReadAllText(Path.Combine(root, "client", "Shaders", "AetheriaSky.ps.hlsl"));
        Assert.DoesNotContain("EvalSunGlow", hlsl, StringComparison.Ordinal);
        Assert.DoesNotContain("SunDir0", hlsl, StringComparison.Ordinal);
        Assert.DoesNotContain("SunCount", hlsl, StringComparison.Ordinal);
    }

    [Fact]
    public void FoldShaderTime_Preserves144HzResolutionAtMillionSeconds()
    {
        // At t = 360,000 s (100h), raw (float)t has ULP = 31.25 ms, collapsing four 144Hz (6.94ms) frames together.
        const double baseT = 360_000.0;
        var f0 = AetheriaSceneRenderer.FoldShaderTime(baseT + 0.000);
        var f1 = AetheriaSceneRenderer.FoldShaderTime(baseT + 0.007);
        var f2 = AetheriaSceneRenderer.FoldShaderTime(baseT + 0.014);
        var f3 = AetheriaSceneRenderer.FoldShaderTime(baseT + 0.021);

        Assert.True(f1 > f0 + 0.005f, $"144Hz frame 1 quantized: {f0} -> {f1}");
        Assert.True(f2 > f1 + 0.005f, $"144Hz frame 2 quantized: {f1} -> {f2}");
        Assert.True(f3 > f2 + 0.005f, $"144Hz frame 3 quantized: {f2} -> {f3}");
        Assert.Equal(0f, AetheriaSceneRenderer.FoldShaderTime(double.NaN));
        Assert.Equal(0f, AetheriaSceneRenderer.FoldShaderTime(double.PositiveInfinity));

        // Seamless nebula noise wrap period = 25.0 / noiseSpeed without clamping below one full cycle.
        var period = AetheriaSceneRenderer.ComputeNoiseTimePeriod(0.0025f);
        Assert.Equal(25.0 / 0.0025f, period, 6);
        Assert.True(period > 9999.9 && period < 10000.1, $"Expected ~10000s seamless noise period, got {period}");
        Assert.Equal(0f, AetheriaSceneRenderer.FoldShaderTime(period, period), 5);
        Assert.Equal(4096.0, AetheriaSceneRenderer.ComputeNoiseTimePeriod(0f), 6);
        Assert.Equal(4096.0, AetheriaSceneRenderer.ComputeNoiseTimePeriod(float.NaN), 6);
    }

    // P0 #4: PilotCommand.Aim wired cleanly (cursor ray -> target aim -> forward fallback), enabling LockWeapon lock & fire,
    // KeyCode.F stance toggle, ConstantWeapon hold recovery, 144Hz tap survival, and multi-tap Tab queueing.
    [Fact]
    public void PilotInputDriver_AimCursorRay_AndLockWeaponAcquireAndFire()
    {
        var dataRoot = FindAetheriaRoot();
        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u);
        var zone = session.Zone;
        var ship = session.PlayerShip;

        // 1. Cursor ray projection onto ship deck plane converts screen left/right cleanly into Sim LH Aim.
        var shipPosRh = SimCoord.ToVector3(ship.Position);
        var camTarget = shipPosRh + new Vector3(0f, 1.2f, 0f);
        var camPos = camTarget + new Vector3(0f, 16f, -30f);
        var view = Matrix4x4.CreateLookAt(camPos, camTarget, Vector3.UnitY);
        var proj = PbrMeshPass.CreatePerspectiveFieldOfViewReverseZ(MathF.PI / 3.4f, 1280f / 720f, 0.5f, 1800f);
        Assert.True(Matrix4x4.Invert(view * proj, out var invVp));
        var camCtx = new AimCameraContext(invVp, camPos, 1280u, 720u);

        var driver = new PilotInputDriver(windowHandle: 0);
        driver.Bind(ship);

        var input = new InputState();
        input.SetFocused(true);
        input.SetCursorInside(true);
        // Move cursor to upper-right of screen -> in RH camera looking +Z, screen right is -X RH == +X Sim!
        input.SetMousePosition(new Vector2(960f, 260f));
        driver.FeedCommand(input, camCtx);

        Assert.True(ship.Command.Aim.HasValue, "PilotCommand.Aim was not set from cursor ray.");
        var rightAim = ship.Command.Aim.Value;
        Assert.InRange(MathF.Sqrt(rightAim.x * rightAim.x + rightAim.y * rightAim.y + rightAim.z * rightAim.z), 0.99f, 1.01f);
        Assert.True(rightAim.x > 0.2f, $"Expected screen-right cursor to aim starboard (+X Sim), got ({rightAim.x:F3},{rightAim.y:F3},{rightAim.z:F3})");
        Assert.True(rightAim.z > 0.2f, $"Expected upper-screen cursor to aim forward (+Z Sim), got ({rightAim.x:F3},{rightAim.y:F3},{rightAim.z:F3})");

        // 2. End-to-end LockWeapon lock acquisition and launch driven purely by PilotInputDriver!
        var lockWeaponData = session.Cache.GetAll<WeaponItemData>()
            .FirstOrDefault(w => w.Behaviors.OfType<LockWeaponData>().Any());
        Assert.NotNull(lockWeaponData);

        var launcherShip = CreateArmedTestShip(session, lockWeaponData, new float3(0f, 0f, 0f), new float2(0f, 1f));
        var targetShip = CreateArmedTestShip(session, null, new float3(40f, 0f, 60f), new float2(0f, -1f));
        zone.Admit(launcherShip, piloted: false);
        zone.Admit(targetShip, piloted: false);

        // Give launcher sensor detection & hostile stance via KeyCode.F toggle.
        launcherShip.Command.Designate(new TargetRef(targetShip));
        PilotApplier.Apply(launcherShip);
        launcherShip.EntityInfoGathered[targetShip] = 1f;
        launcherShip.VisibleEntities.Add(targetShip);

        driver.Bind(launcherShip);
        input.BeginFrame();
        input.SetCursorInside(false);
        // Reset pointer flag via fresh driver for target-aim fallback test.
        var lockDriver = new PilotInputDriver(windowHandle: 0);
        lockDriver.Bind(launcherShip);

        var lockInput = new InputState();
        lockInput.SetFocused(true);
        // Toggle IFF stance via KeyCode.F so neutral target becomes hostile!
        Assert.False(launcherShip.IsHostileTo(targetShip));
        lockInput.SetKey(KeyCode.F, isDown: true);
        lockInput.SetKey(KeyCode.F, isDown: false);
        lockDriver.FeedCommand(lockInput);
        zone.Update(1f / 30f);
        Assert.True(launcherShip.IsHostileTo(targetShip), "KeyCode.F did not toggle hostile stance on target.");

        var lockWeapon = launcherShip.Weapons.OfType<LockWeapon>().First();
        var firedShots = 0;
        lockWeapon.OnFire += _ => firedShots++;

        // Step sim with PilotInputDriver feeding Aim every tick (without manually touching ship.Aim!).
        // Keep target cleanly along mount forward inside [MinRange, Range] so gravity drift does not carry it out of arc/arming range.
        for (var tick = 0; tick < 600 && !lockWeapon.IsLocked; tick++)
        {
            var mountDir = FireControl.MountDirection(lockWeapon.Item).xz;
            var mLen = MathF.Sqrt(mountDir.x * mountDir.x + mountDir.y * mountDir.y);
            var mUnit = mLen > 1e-4f ? new float2(mountDir.x / mLen, mountDir.y / mLen) : new float2(0f, 1f);
            var desiredRange = Math.Clamp(MathF.Max(lockWeapon.MinRange + 30f, 80f), 40f, MathF.Max(60f, lockWeapon.Range * 0.65f));
            var tPlanar = launcherShip.Position.xz + mUnit * desiredRange;
            targetShip.Position = new float3(tPlanar.x, targetShip.RideHeight(tPlanar), tPlanar.y);
            targetShip.Velocity = float2.zero;
            launcherShip.Velocity = float2.zero;
            launcherShip.EntityInfoGathered[targetShip] = 1f;
            lockInput.BeginFrame();
            lockDriver.FeedCommand(lockInput);
            zone.Update(1f / 30f);
        }

        Assert.True(launcherShip.Aim.x * launcherShip.Aim.x + launcherShip.Aim.y * launcherShip.Aim.y + launcherShip.Aim.z * launcherShip.Aim.z > 0.98f);
        Assert.True(lockWeapon.IsLocked, $"LockWeapon failed to acquire lock with PilotInputDriver.Aim (Lock={lockWeapon.Lock:F3}).");

        // Now pull fire -> missile launches!
        lockInput.BeginFrame();
        lockInput.SetKey(KeyCode.Space, isDown: true);
        lockDriver.FeedCommand(lockInput);
        zone.Update(1f / 30f);
        zone.Update(1f / 30f);
        Assert.True(firedShots > 0, $"Locked LockWeapon did not fire when Space was pressed (CanFire={lockWeapon.CanFire}, MinRange={lockWeapon.MinRange}, Range={lockWeapon.Range}, Ammo={lockWeapon.Ammo}).");
    }

    // P0 #4: ConstantWeapon recovers when held across out-of-arc -> in-arc; 144Hz click+release survives to sim tick;
    // multi-tap Tab steps multiple targets across sim ticks instead of collapsing into 1 step.
    [Fact]
    public void PilotInputDriver_ConstantWeaponHoldRecovery_144HzTapSurvival_AndMultiTapTab()
    {
        var dataRoot = FindAetheriaRoot();
        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u);
        var zone = session.Zone;

        var beamData = session.Cache.GetAll<WeaponItemData>()
            .FirstOrDefault(w => w.Hardpoint != HardpointType.Tool && w.Behaviors.OfType<ConstantWeaponData>().Any() && !w.Behaviors.OfType<ConstantWeaponData>().First().AmmoType.IsSet());
        beamData ??= session.Cache.GetAll<WeaponItemData>()
            .FirstOrDefault(w => w.Hardpoint != HardpointType.Tool && w.Behaviors.OfType<ConstantWeaponData>().Any());
        Assert.NotNull(beamData);

        var shooter = CreateArmedTestShip(session, beamData, new float3(0f, 0f, 0f), new float2(0f, 1f), requireLimitedArc: true);
        var beam = shooter.Weapons.OfType<ConstantWeapon>().First();
        var mountFwd = FireControl.MountDirection(beam.Item).xz;
        var mountLen = MathF.Sqrt(mountFwd.x * mountFwd.x + mountFwd.y * mountFwd.y);
        var mountUnit = mountLen > 1e-4f ? new float2(mountFwd.x / mountLen, mountFwd.y / mountLen) : new float2(0f, 1f);
        var shooterPos = shooter.Position;
        // Place foeA directly behind the mount (guaranteed outside limited firing arc, same gravity-well Y).
        var foeA = CreateArmedTestShip(session, null, new float3(shooterPos.x - mountUnit.x * 35f, shooterPos.y, shooterPos.z - mountUnit.y * 35f), new float2(0f, 1f));
        var foeB = CreateArmedTestShip(session, null, new float3(shooterPos.x + mountUnit.y * 30f, shooterPos.y, shooterPos.z + mountUnit.x * 30f), new float2(0f, -1f));
        zone.Admit(shooter, piloted: false);
        zone.Admit(foeA, piloted: false);
        zone.Admit(foeB, piloted: false);

        // Prime reactor/capacitor so beam has full power, then pin relative geometry on the local gravity plane.
        for (var i = 0; i < 6; i++) zone.Update(0.05f);
        shooter.Velocity = float2.zero;
        foeA.Velocity = float2.zero;
        foeB.Velocity = float2.zero;
        var sPos = shooter.Position;
        var backPlanar = sPos.xz - mountUnit * 35f;
        foeA.Position = new float3(backPlanar.x, foeA.RideHeight(backPlanar), backPlanar.y);
        var sidePlanar = sPos.xz + new float2(mountUnit.y, -mountUnit.x) * 35f;
        foeB.Position = new float3(sidePlanar.x, foeB.RideHeight(sidePlanar), sidePlanar.y);

        shooter.VisibleEntities.Add(foeA);
        shooter.VisibleEntities.Add(foeB);
        shooter.EntityInfoGathered[foeA] = 1f;
        shooter.EntityInfoGathered[foeB] = 1f;
        shooter.Command.Iff(foeA, true);
        shooter.Command.Iff(foeB, true);
        shooter.Command.Designate(new TargetRef(foeA));
        PilotApplier.Apply(shooter);
        var driver = new PilotInputDriver(windowHandle: 0);
        driver.Bind(shooter);
        var input = new InputState();
        input.SetFocused(true);

        // Apply one aim tick before pressing fire so shooter.Aim tracks foeA behind the mount (making both Bears and Free false).
        driver.FeedCommand(input);
        zone.Update(1f / 30f);
        var postAimBack = shooter.Position.xz - mountUnit * 35f;
        foeA.Position = new float3(postAimBack.x, foeA.RideHeight(postAimBack), postAimBack.y);
        foeA.Velocity = float2.zero;
        shooter.Velocity = float2.zero;
        shooter.VisibleEntities.Add(foeA);
        shooter.EntityInfoGathered[foeA] = 1f;
        Assert.Same(foeA, shooter.Target.Value.Entity);
        Assert.False(beam.ArcAllowsFire, "Expected foeA behind mount to be out of firing arc.");

        var startEdges = 0;
        var stopEdges = 0;
        beam.OnStartFiring += () => startEdges++;
        beam.OnStopFiring += () => stopEdges++;

        // 1a. Hold Space for 20 ticks while foeA is BEHIND shooter (out-of-arc) -> initial press stops once, ZERO 30 Hz oscillation across held ticks!
        input.SetKey(KeyCode.Space, isDown: true);
        for (var t = 0; t < 20; t++)
        {
            var curPos = shooter.Position;
            var keepBack = curPos.xz - mountUnit * 35f;
            foeA.Position = new float3(keepBack.x, foeA.RideHeight(keepBack), keepBack.y);
            foeA.Velocity = float2.zero;
            shooter.Velocity = float2.zero;
            shooter.VisibleEntities.Add(foeA);
            shooter.EntityInfoGathered[foeA] = 1f;
            input.BeginFrame();
            driver.FeedCommand(input);
            zone.Update(1f / 30f);
        }
        Assert.False(beam.Firing, "Expected out-of-arc ConstantWeapon not to fire.");
        Assert.Equal(1, startEdges);
        Assert.Equal(1, stopEdges);

        // 1b. Move foeA directly IN FRONT of mount on the same gravity surface while Space STAYS HELD -> must engage cleanly!
        var frontPlanar = shooter.Position.xz + mountUnit * 35f;
        foeA.Position = new float3(frontPlanar.x, foeA.RideHeight(frontPlanar), frontPlanar.y);
        foeA.Velocity = float2.zero;
        shooter.VisibleEntities.Add(foeA);
        shooter.EntityInfoGathered[foeA] = 1f;
        input.BeginFrame();
        driver.FeedCommand(input);
        zone.Update(1f / 30f);
        Assert.True(beam.Firing, "Held ConstantWeapon failed to engage when target entered arc.");
        Assert.Equal(2, startEdges);
        Assert.Equal(1, stopEdges);

        // 1c. Target a NEUTRAL ship (safed) while Space STAYS HELD for 20 ticks -> stops once, ZERO oscillation!
        // (Flipping an active enemy to neutral clears Target via VisibleEnemies.ObserveRemove, so re-designate neutral foeA.)
        Assert.True(foeA.Active, "Target dummy foeA should survive single tick in 1b.");
        shooter.Command.Iff(foeA, false);
        PilotApplier.Apply(shooter);
        shooter.Command.Designate(new TargetRef(foeA));
        PilotApplier.Apply(shooter);
        Assert.Same(foeA, shooter.Target.Value.Entity);
        Assert.False(beam.StanceAllowsFire, "Expected neutral foeA to safe beam.");
        for (var t = 0; t < 20; t++)
        {
            var keepFront = shooter.Position.xz + mountUnit * 35f;
            foeA.Position = new float3(keepFront.x, foeA.RideHeight(keepFront), keepFront.y);
            foeA.Velocity = float2.zero;
            shooter.Velocity = float2.zero;
            shooter.VisibleEntities.Add(foeA);
            shooter.EntityInfoGathered[foeA] = 1f;
            input.BeginFrame();
            driver.FeedCommand(input);
            zone.Update(1f / 30f);
        }
        Assert.False(beam.Firing);
        Assert.Equal(2, startEdges);
        Assert.Equal(2, stopEdges);

        // Restore hostile stance while still held -> resumes cleanly once.
        shooter.Command.Iff(foeA, true);
        PilotApplier.Apply(shooter);
        input.BeginFrame();
        driver.FeedCommand(input);
        zone.Update(1f / 30f);
        Assert.True(beam.Firing);
        Assert.Equal(3, startEdges);

        // 1d. Blackout ship (disable reactors + drain capacitors) while Space STAYS HELD for 20 ticks -> stops once, ZERO 15Hz/30Hz oscillation!
        static void SetItemEnabled(EquippedItem eq, bool enabled)
        {
            var prop = typeof(EquippedItem).GetProperty("Enabled", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(eq)!;
            prop.GetType().GetProperty("Value")!.SetValue(prop, enabled);
        }

        foreach (var eq in shooter.Equipment)
        {
            if (eq?.Behaviors == null) continue;
            foreach (var b in eq.Behaviors)
            {
                if (b is Reactor) SetItemEnabled(eq, false);
                else if (b is Capacitor cap) cap.AddCharge(-cap.Charge);
            }
        }
        for (var t = 0; t < 20; t++)
        {
            var keepFront = shooter.Position.xz + mountUnit * 35f;
            foeA.Position = new float3(keepFront.x, foeA.RideHeight(keepFront), keepFront.y);
            foeA.Velocity = float2.zero;
            shooter.Velocity = float2.zero;
            shooter.VisibleEntities.Add(foeA);
            shooter.EntityInfoGathered[foeA] = 1f;
            input.BeginFrame();
            driver.FeedCommand(input);
            zone.Update(1f / 30f);
        }
        Assert.False(beam.Firing, "Blacked-out ConstantWeapon should stay off.");
        Assert.Equal(3, startEdges);
        Assert.Equal(3, stopEdges);

        // Restore reactor power while Space STAYS HELD -> resumes cleanly!
        foreach (var eq in shooter.Equipment)
        {
            if (eq?.Behaviors != null && eq.Behaviors.OfType<Reactor>().Any())
                SetItemEnabled(eq, true);
        }
        for (var t = 0; t < 4 && !beam.Firing; t++)
        {
            input.BeginFrame();
            driver.FeedCommand(input);
            zone.Update(1f / 30f);
        }
        Assert.True(beam.Firing, "Held ConstantWeapon failed to resume after power restored.");

        // Release fire cleanly.
        input.BeginFrame();
        input.SetKey(KeyCode.Space, isDown: false);
        driver.FeedCommand(input);
        zone.Update(1f / 30f);
        Assert.False(beam.Firing);

        // 2. 144Hz click-and-release (<33ms): Frame 1 presses Space, Frame 2 releases Space BEFORE Zone.Update runs!
        var beamStartsBeforeTap = startEdges;
        input.BeginFrame();
        input.SetKey(KeyCode.Space, isDown: true);
        driver.FeedCommand(input); // Render frame 1 (t=0ms): Pull queued
        input.BeginFrame();
        input.SetKey(KeyCode.Space, isDown: false);
        driver.FeedCommand(input); // Render frame 2 (t=7ms): Release deferred until sim tick consumes Pull!
        zone.Update(1f / 30f);     // Sim tick 1 (t=33ms): Weapon MUST activate and execute!
        Assert.True(startEdges > beamStartsBeforeTap && beam.Firing, "144Hz click-and-release cancelled weapon before Execute(dt) ran!");

        // Next render frame after sim tick -> deferred Release now dispatches and stops weapon on tick 2.
        input.BeginFrame();
        driver.FeedCommand(input);
        zone.Update(1f / 30f);
        Assert.False(beam.Firing, "Deferred release failed to deactivate weapon on the following tick.");

        // 3. Multi-tap Tab in a single frame queues 2 distinct target steps across 2 sim ticks!
        shooter.Command.Designate(TargetRef.None);
        PilotApplier.Apply(shooter);
        input.BeginFrame();
        input.SetKey(KeyCode.Tab, isDown: true);
        input.SetKey(KeyCode.Tab, isDown: false);
        input.SetKey(KeyCode.Tab, isDown: true);
        input.SetKey(KeyCode.Tab, isDown: false);
        driver.FeedCommand(input);
        Assert.Equal(1, driver.QueuedTargetVerbCount); // 1 dispatched this tick, 1 queued for next tick.
        zone.Update(1f / 30f);
        var firstTarget = shooter.Target.Value;
        Assert.False(firstTarget.Equals(TargetRef.None));

        input.BeginFrame();
        driver.FeedCommand(input);
        Assert.Equal(0, driver.QueuedTargetVerbCount);
        zone.Update(1f / 30f);
        var secondTarget = shooter.Target.Value;
        Assert.False(secondTarget.Equals(TargetRef.None));
        Assert.False(secondTarget.Equals(firstTarget), "Double-tap Tab collapsed to a single target step!");
    }

    // Soul r2 P1 #2:
    // (a) 0-energy magazine-fed AutoWeapon reloading on a starved Tier-Low ship MUST re-pull while trigger stays held;
    // (b) ConstantWeapon under exact higher-tier saturation AND trickle reactor (5e-5 J/tick vs 1 J/tick) MUST NOT
    //     oscillate at 15 Hz/30 Hz, and MUST resume once higher-tier load drops while trigger stays held.
    [Fact]
    public void PilotInputDriver_ZeroEnergyAutoWeaponReloadsOnStarvedTierLow_AndBeamNoOscillationOnSaturationOrTrickle()
    {
        static PerformanceStat ConstStat(float v) => new PerformanceStat { Min = v, Max = v };
        static Shape Solid(int w, int h)
        {
            var s = new Shape(w, h);
            foreach (var c in s.AllCoordinates) s[c] = true;
            return s;
        }
        static void SetItemEnabled(EquippedItem eq, bool enabled)
        {
            var prop = typeof(EquippedItem).GetProperty("Enabled", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(eq)!;
            prop.GetType().GetProperty("Value")!.SetValue(prop, enabled);
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "aetheria-w2r2-power-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var cache = AetheriaStores.Open(Path.Combine(tempDir, "test.cc"), catalogWritable: true);
            cache.Upsert(new VerseGrammar { Revision = 1 });
            var gameplaySettings = new GameplaySettings { HeatRadiationMultiplier = 0f };
            var items = new ItemManager(1u, cache, new ProvenanceLedger(), gameplaySettings, _ => { });

            EquippableItem Mint(EquippableItemData data, int powerTier = PowerTiers.Unassigned) => new EquippableItem
            {
                Data = cache.RefOf<ItemData>(data),
                Durability = MathF.Max(50f, data.Durability),
                PowerTier = powerTier,
                Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(data), Origin = new Attributed(), Quality = 0.5f, Roles = new List<RoleFill>() }),
            };

            var hull = new HullData
            {
                Name = "PowerTestHull",
                HullType = HullType.Ship,
                Shape = Solid(6, 6),
                Durability = 200,
                Mass = 1000,
                Hardpoints =
                {
                    new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = Solid(1, 1), FiringArc = 360 },
                    new HardpointData { Type = HardpointType.Energy, Position = new int2(1, 0), Shape = Solid(1, 1), FiringArc = 360 },
                },
            };
            var ammoData = new SimpleCommodityData { Name = "Slug", Shape = Solid(1, 1), MaxStack = 100, Price = 1 };
            cache.Upsert(ammoData);
            var bayData = new CargoBayData { Name = "AmmoBay", Shape = Solid(1, 1), InteriorShape = Solid(4, 4), Durability = 50 };
            var reactor10 = new GearData
            {
                Name = "Reactor10",
                Hardpoint = HardpointType.Tool,
                Shape = Solid(1, 1),
                Durability = 100,
                MinimumTemperature = -1000,
                MaximumTemperature = 1000,
                OptimalTemperature = 0,
                PlateauWidth = 2000,
                Behaviors = { new ReactorData { Charge = ConstStat(10f), Efficiency = ConstStat(1f) } },
            };
            var trickleReactor = new GearData
            {
                Name = "TrickleReactor",
                Hardpoint = HardpointType.Tool,
                Shape = Solid(1, 1),
                Durability = 100,
                MinimumTemperature = -1000,
                MaximumTemperature = 1000,
                OptimalTemperature = 0,
                PlateauWidth = 2000,
                // 5e-5 J/tick at 30 Hz = 1.5e-3 J/s (< 1e-4 of the 1 J/tick beam!)
                Behaviors = { new ReactorData { Charge = ConstStat(5e-5f * SimClock.TickRate), Efficiency = ConstStat(1f) } },
            };
            // High-tier constant drain that draws exactly 10 J/s (exact saturation of Reactor10 -> TierGrantRatio[High]=1, Low=0).
            var highDrainData = new GearData
            {
                Name = "HighDrain",
                Hardpoint = HardpointType.Tool,
                Shape = Solid(1, 1),
                Durability = 100,
                MinimumTemperature = -1000,
                MaximumTemperature = 1000,
                OptimalTemperature = 0,
                PlateauWidth = 2000,
                Behaviors = { new EnergyDrawData { EnergyDraw = ConstStat(10f), PerSecond = true } },
            };
            var beamData = new WeaponItemData
            {
                Name = "Beam30",
                Hardpoint = HardpointType.Energy,
                Shape = Solid(1, 1),
                Durability = 100,
                MinimumTemperature = -1000,
                MaximumTemperature = 1000,
                OptimalTemperature = 0,
                PlateauWidth = 2000,
                WeaponType = WeaponType.Laser,
                WeaponFireTypes = WeaponFireType.Continuous,
                // 30 J/s = 1.0 J/tick at 30 Hz.
                Behaviors = { new ConstantWeaponData { Damage = ConstStat(5f), Range = ConstStat(200f), Energy = ConstStat(30f), Heat = ConstStat(0f) } },
            };
            var autoData = new WeaponItemData
            {
                Name = "ZeroEnergyAutocannon",
                Hardpoint = HardpointType.Energy,
                Shape = Solid(1, 1),
                Durability = 100,
                MinimumTemperature = -1000,
                MaximumTemperature = 1000,
                OptimalTemperature = 0,
                PlateauWidth = 2000,
                WeaponType = WeaponType.Laser,
                WeaponFireTypes = WeaponFireType.Continuous,
                Behaviors =
                {
                    new AutoWeaponData
                    {
                        Damage = ConstStat(5f),
                        Range = ConstStat(200f),
                        Energy = ConstStat(0f),
                        Heat = ConstStat(0f),
                        Count = ConstStat(1f),
                        BurstTime = ConstStat(0f),
                        Cooldown = ConstStat(0.05f),
                        ReloadTime = 0.1f,
                        MagazineSize = 2,
                        AmmoType = cache.RefOf<SimpleCommodityData>(ammoData),
                    },
                },
            };
            cache.Upsert(hull);
            cache.Upsert(ammoData);
            cache.Upsert(bayData);
            cache.Upsert(reactor10);
            cache.Upsert(trickleReactor);
            cache.Upsert(highDrainData);
            cache.Upsert(beamData);
            cache.Upsert(autoData);
            cache.FlushAsync().Wait();

            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "PowerZone" }, null);

            // (a) + (b1) Exact higher-tier saturation + 0-energy AutoWeapon reloading on starved Tier Low!
            var ship = new Ship(items, zone, Mint(hull), new EntitySettings()) { Direction = new float2(0f, 1f) };
            Assert.True(ship.TryEquip(Mint(reactor10)));
            Assert.True(ship.TryEquip(Mint(highDrainData, PowerTiers.High)));
            Assert.True(ship.TryEquip(Mint(beamData, PowerTiers.Low), 0, new int2(0, 0)));
            Assert.True(ship.TryEquip(Mint(autoData, PowerTiers.Low), 0, new int2(1, 0)));
            var ammoBay = new EquippedCargoBay(items, Mint(bayData), new int2(2, 0), ship, "ammo");
            ammoBay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ammoData), Quantity = 20 });
            ship.CargoBays.Add(ammoBay);
            zone.Admit(ship, piloted: false);

            var beam = ship.Weapons.OfType<ConstantWeapon>().Single();
            var autoGun = ship.Weapons.OfType<AutoWeapon>().Single();
            var highDrainItem = ship.Equipment.Single(e => e.Behaviors.OfType<EnergyDraw>().Any());

            // Warm up bus: High tier saturates 100% of Reactor10 (ratio[High] == 1.0, totalGen == totalDemand == 10*dt).
            zone.Update(SimClock.GameStep);
            Assert.Equal(1f, ship.PowerBus.TierGrantRatio[PowerTiers.High], 4);

            var beamStarts = 0;
            var beamStops = 0;
            var autoShots = 0;
            var autoReloads = 0;
            beam.OnStartFiring += () => beamStarts++;
            beam.OnStopFiring += () => beamStops++;
            autoGun.OnFire += _ => autoShots++;
            autoGun.OnReloadComplete += () => autoReloads++;

            var driver = new PilotInputDriver(windowHandle: 0);
            driver.Bind(ship);
            var input = new InputState();
            input.SetFocused(true);
            input.SetKey(KeyCode.Space, isDown: true);

            // Hold fire across 30 sim ticks under exact higher-tier saturation:
            // - ConstantWeapon stops once on tick 0 with ZERO 15 Hz / 30 Hz oscillation!
            // - 0-energy AutoWeapon empties magazine 1, reloads, re-pulls while trigger stays held, and fires magazine 2+!
            for (var t = 0; t < 30; t++)
            {
                input.BeginFrame();
                driver.FeedCommand(input);
                zone.Update(SimClock.GameStep);
            }
            Assert.False(beam.Firing, "Saturated ConstantWeapon must stay off.");
            Assert.Equal(1, beamStarts);
            Assert.Equal(1, beamStops);
            Assert.True(autoReloads >= 1, $"0-energy AutoWeapon failed to complete reload while held on starved Tier Low (shots={autoShots}, reloads={autoReloads}).");
            Assert.True(autoShots >= 4, $"0-energy AutoWeapon failed to re-pull and keep firing after reload on starved Tier Low (shots={autoShots}, reloads={autoReloads}).");

            // Now disable the High-tier drain while trigger STAYS HELD -> beam must automatically unlatch and resume!
            SetItemEnabled(highDrainItem, false);
            for (var t = 0; t < 4 && !beam.Firing; t++)
            {
                input.BeginFrame();
                driver.FeedCommand(input);
                zone.Update(SimClock.GameStep);
            }
            Assert.True(beam.Firing, "Latched ConstantWeapon failed to resume when higher-tier load dropped while trigger stayed held.");
            Assert.Equal(2, beamStarts);

            // (b2) Trickle reactor (5e-5 J/tick vs 1 J/tick beam -> PowerSupply == 5e-5f <= 1e-4f): ZERO 15 Hz oscillation!
            var trickleShip = new Ship(items, zone, Mint(hull), new EntitySettings()) { Direction = new float2(0f, 1f) };
            Assert.True(trickleShip.TryEquip(Mint(trickleReactor)));
            Assert.True(trickleShip.TryEquip(Mint(beamData, PowerTiers.Low), 0, new int2(0, 0)));
            zone.Admit(trickleShip, piloted: false);
            zone.Update(SimClock.GameStep);

            var trickleBeam = trickleShip.Weapons.OfType<ConstantWeapon>().Single();
            var trickleStarts = 0;
            var trickleStops = 0;
            trickleBeam.OnStartFiring += () => trickleStarts++;
            trickleBeam.OnStopFiring += () => trickleStops++;

            driver.Bind(trickleShip);
            var trickleInput = new InputState();
            trickleInput.SetFocused(true);
            trickleInput.SetKey(KeyCode.Space, isDown: true);
            for (var t = 0; t < 30; t++)
            {
                trickleInput.BeginFrame();
                driver.FeedCommand(trickleInput);
                zone.Update(SimClock.GameStep);
            }
            Assert.False(trickleBeam.Firing, "Trickle-powered ConstantWeapon must stay off.");
            Assert.Equal(1, trickleStarts);
            Assert.Equal(1, trickleStops);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    // P1 #10: Default-boot Naga-Vayu override deactivates replaced starter Longinus (no active ghost ship rooted on Zone);
    // post-death camera anchor freezes without 30Hz sawtooth jitter; dead ship does not leak Command.Triggers;
    // Bind(otherShip) releases Movement & Turn even when not firing; HUD sanitizes NaN/+Inf and formats asteroid targets.
    [Fact]
    public void SessionGhostShipDeactivated_PostDeathNoSawtoothOrTriggerLeak_HudSanitizesAndFormatsRockTarget()
    {
        var dataRoot = FindAetheriaRoot();
        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u, hullNameOverride: "Naga-Vayu");
        var zone = session.Zone;
        var player = session.PlayerShip;

        // 1. Default-boot hull override must leave only Naga-Vayu active/player-owned and zero Longinus ghost observers rooted on Zone.Entities.
        Assert.Single(zone.Entities.OfType<Ship>(), s => s.IsPlayerShip);
        Assert.DoesNotContain(zone.Entities, e => string.Equals(e.HullData?.Name, "Longinus", StringComparison.OrdinalIgnoreCase));
        // Inspect UniRx ReactiveCollection<Entity>.collectionAdd observer graph to prove replaced Longinus was deactivated.
        AssertNoGhostLonginusSubscribed(zone);

        // 2. Bind(otherShip) while thrusting/turning (without firing) must release Movement & Turn on old ship.
        var driver = new PilotInputDriver(windowHandle: 0);
        driver.Bind(player);
        var input = new InputState();
        input.SetFocused(true);
        input.SetKey(KeyCode.W, isDown: true);
        input.SetKey(KeyCode.Q, isDown: true);
        driver.FeedCommand(input);
        Assert.Equal(1f, player.Command.Movement.Value.y, 4);
        Assert.Equal(-1f, player.Command.Turn.Value.Resolve(player), 4);

        var otherShip = zone.Entities.OfType<Ship>().First(s => !ReferenceEquals(s, player));
        driver.Bind(otherShip);
        Assert.Equal(0f, player.Command.Movement.Value.y, 4);
        Assert.Equal(0f, player.Command.Turn.Value.Resolve(player), 4);

        // 3. HUD NaN/+Inf sanitization, asteroid TargetRef.Chunk display, and heatsink thermal readout.
        var hudNaNBytes = AetheriaHudBuilder.BuildHudSurface(
            session, version: 1, fps: float.NaN, tickCount: 1, paused: false,
            viewportWidth: float.NaN, viewportHeight: float.PositiveInfinity);
        var hudNaNText = Encoding.UTF8.GetString(hudNaNBytes);
        Assert.DoesNotContain("NaN", hudNaNText, StringComparison.Ordinal);
        Assert.DoesNotContain("Infinity", hudNaNText, StringComparison.Ordinal);
        Assert.Equal(1.0, AetheriaHudBuilder.SanitizeViewportDimension(double.NaN));
        Assert.Equal(1.0, AetheriaHudBuilder.SanitizeViewportDimension(double.PositiveInfinity));

        // Target a visible asteroid chunk in DemoTerminus and toggle heatsinks off.
        // Step one sim tick so player sensors evaluate passive info, then position next to a sunlit rock.
        zone.Update(1f / 30f);
        ChunkId? visibleChunk = null;
        foreach (var (beltKey, belt) in zone.AsteroidBelts)
        {
            var count = belt.Data.Asteroids?.Length ?? 0;
            for (var idx = 0; idx < count; idx++)
            {
                var candidate = new ChunkId(beltKey, idx);
                if (!(zone.ChunkVisibility(candidate) > 0f)) continue;
                var rockPose = zone.ChunkPose(beltKey, idx);
                var nearRock = rockPose.xy + new float2(12f, 0f);
                player.Position = new float3(nearRock.x, player.RideHeight(nearRock), nearRock.y);
                player.Velocity = float2.zero;
                if (player.ChunkVisible(candidate))
                {
                    visibleChunk = candidate;
                    break;
                }
            }
            if (visibleChunk.HasValue) break;
        }
        Assert.True(visibleChunk.HasValue, "Expected at least one sensor-visible asteroid chunk in DemoTerminus.");
        player.Command.Designate(new TargetRef(visibleChunk.Value));
        player.Command.ToggleHeatsinks();
        PilotApplier.Apply(player);
        Assert.True(player.Target.Value.Chunk.HasValue, "Expected player to hold asteroid chunk target.");

        var hudRockBytes = AetheriaHudBuilder.BuildHudSurface(session, 2, 60f, 2, false, 1280f, 720f);
        var hudRockText = Encoding.UTF8.GetString(hudRockBytes);
        Assert.Contains($"ASTEROID #{visibleChunk.Value.Index + 1}", hudRockText, StringComparison.Ordinal);
        Assert.Contains("SINK OFF", hudRockText, StringComparison.Ordinal);
        Assert.DoesNotContain("TGT: NONE", hudRockText, StringComparison.Ordinal);

        // 3b. Destroyed AND cross-zone TargetRef.Chunk must NOT throw KeyNotFoundException in ComputeFallbackAim or HUD!
        zone.Wear(visibleChunk.Value, 1e9f);
        Assert.False(zone.ChunkExists(visibleChunk.Value), "Expected worn asteroid chunk to break.");
        var fallbackAimBroken = PilotInputDriver.ComputeFallbackAim(player);
        Assert.InRange(MathF.Sqrt(fallbackAimBroken.x * fallbackAimBroken.x + fallbackAimBroken.y * fallbackAimBroken.y + fallbackAimBroken.z * fallbackAimBroken.z), 0.99f, 1.01f);
        var hudBrokenChunkText = Encoding.UTF8.GetString(AetheriaHudBuilder.BuildHudSurface(session, 3, 60f, 3, false, 1280f, 720f));
        Assert.Contains("TGT: NONE", hudBrokenChunkText, StringComparison.Ordinal);

        var staleChunk = new ChunkId(new CultRecordKey("stale-belt-other-zone"), 0);
        Assert.False(zone.ChunkExists(staleChunk));
        var targetProp = typeof(Entity).GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        targetProp.GetType().GetProperty("Value")!.SetValue(targetProp, new TargetRef(staleChunk));
        var fallbackAimStale = PilotInputDriver.ComputeFallbackAim(player);
        Assert.InRange(MathF.Sqrt(fallbackAimStale.x * fallbackAimStale.x + fallbackAimStale.y * fallbackAimStale.y + fallbackAimStale.z * fallbackAimStale.z), 0.99f, 1.01f);
        var hudStaleChunkText = Encoding.UTF8.GetString(AetheriaHudBuilder.BuildHudSurface(session, 4, 60f, 4, false, 1280f, 720f));
        Assert.Contains("TGT: NONE", hudStaleChunkText, StringComparison.Ordinal);

        // 3c. Docked player ship must display [DOCKED], never [DESTROYED]!
        var station = zone.Entities.OfType<OrbitalEntity>().FirstOrDefault(e => e.DockingBays.Count > 0);
        if (station != null)
        {
            var bay = station.TryDock(player);
            Assert.NotNull(bay);
            var hudDockedText = Encoding.UTF8.GetString(AetheriaHudBuilder.BuildHudSurface(session, 5, 60f, 5, false, 1280f, 720f));
            Assert.Contains("[DOCKED]", hudDockedText, StringComparison.Ordinal);
            Assert.DoesNotContain("[DESTROYED]", hudDockedText, StringComparison.Ordinal);
            Assert.True(station.TryUndock(player, piloted: true));
        }

        // 4. Post-death camera stability & trigger leak prevention.
        driver.Bind(player);
        player.Velocity = new float2(30f, 15f);
        var liveAnchor = AetheriaSceneRenderer.ComputePlayerCameraAnchor(player, zone, lead: 0f, lastLivePos: null, out var liveBefore);
        Assert.True(liveBefore);

        // Simulate death: remove from zone and deactivate while retaining non-zero dead velocity.
        zone.Remove(player);
        player.Deactivate();
        player.Velocity = new float2(30f, 15f);

        var deadAnchor0 = AetheriaSceneRenderer.ComputePlayerCameraAnchor(player, zone, lead: 0.000f, lastLivePos: liveAnchor, out var live0);
        var deadAnchor1 = AetheriaSceneRenderer.ComputePlayerCameraAnchor(player, zone, lead: 0.015f, lastLivePos: liveAnchor, out var live1);
        var deadAnchor2 = AetheriaSceneRenderer.ComputePlayerCameraAnchor(player, zone, lead: 0.032f, lastLivePos: liveAnchor, out var live2);
        Assert.False(live0);
        Assert.False(live1);
        Assert.False(live2);
        Assert.Equal(liveAnchor, deadAnchor0);
        Assert.Equal(deadAnchor0, deadAnchor1);
        Assert.Equal(deadAnchor0, deadAnchor2);

        // Feed 50 frames of Space taps on dead ship -> Triggers must stay bounded (single release, never growing unboundedly!),
        // and Shift+Escape must still allow quitting cleanly!
        var triggersField = typeof(PilotCommand).GetField("Triggers", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (var i = 0; i < 50; i++)
        {
            input.BeginFrame();
            input.SetKey(KeyCode.Space, isDown: (i % 2) == 0);
            input.SetKey(KeyCode.W, isDown: true);
            driver.FeedCommand(input);
        }
        var triggerCount = ((System.Collections.ICollection)triggersField.GetValue(player.Command)!).Count;
        Assert.True(triggerCount <= player.Weapons.Count(), $"Dead ship leaked Command.Triggers: count={triggerCount}");
        Assert.Equal(0f, player.Command.Movement.Value.y, 4);

        input.BeginFrame();
        input.SetKey(KeyCode.LeftShift, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: true);
        input.SetKey(KeyCode.Escape, isDown: false);
        driver.FeedCommand(input);
        Assert.True(driver.QuitRequested, "Shift+Escape failed to quit after player ship death.");
    }

    private static Ship CreateArmedTestShip(
        AetheriaSession session,
        WeaponItemData weaponData,
        float3 pos,
        float2 dir,
        bool requireLimitedArc = false)
    {
        var cache = session.Cache;
        var items = session.Items;
        var zone = session.Zone;

        EquippableItem Mint(EquippableItemData data) => new EquippableItem
        {
            Data = cache.RefOf<ItemData>(data),
            Durability = MathF.Max(50f, data.Durability),
            Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(data), Origin = new Attributed(), Quality = 0.5f, Roles = new List<RoleFill>() })
        };

        var reactors = cache.GetAll<GearData>().Where(g => g.Behaviors.OfType<ReactorData>().Any()).ToList();
        var caps = cache.GetAll<GearData>().Where(g => g.Behaviors.OfType<CapacitorData>().Any()).ToList();
        var bays = cache.GetAll<CargoBayData>().ToList();

        // Pick a real shipped hull where the requested weapon actually fits (matching hardpoint type + shape).
        // Prefer durable hulls so target dummies survive brief test fire without dying mid-assertion.
        Ship ship = null;
        foreach (var candidate in cache.GetAll<HullData>().OrderByDescending(h => h.Durability))
        {
            if (candidate.HullType != HullType.Ship) continue;
            if (weaponData != null && !candidate.Hardpoints.Any(h => h.Type == weaponData.Hardpoint))
                continue;

            var trial = new Ship(items, zone, Mint(candidate), new EntitySettings())
            {
                Position = new float3(pos.x, zone.GetHeight(pos.xz), pos.z),
                Direction = dir,
            };

            if (weaponData != null)
            {
                var equippedWeapon = false;
                HardpointData mountedHp = null;
                foreach (var hp in candidate.Hardpoints)
                {
                    if (hp.Type != weaponData.Hardpoint) continue;
                    if (trial.TryEquip(Mint(weaponData), 0, hp.Position))
                    {
                        equippedWeapon = true;
                        mountedHp = hp;
                        break;
                    }
                }
                if (!equippedWeapon) continue;
                if (requireLimitedArc && mountedHp != null && (mountedHp.FiringArc <= 0f || mountedHp.FiringArc >= 180f))
                    mountedHp.FiringArc = 40f;
            }

            foreach (var r in reactors)
                if (trial.TryEquip(Mint(r))) break;
            foreach (var c in caps)
                if (trial.TryEquip(Mint(c))) break;

            // If weapon requires cargo ammo, mount a cargo bay and load ammo stacks.
            var ammoRef = weaponData?.Behaviors.OfType<WeaponData>().FirstOrDefault()?.AmmoType ?? default;
            if (ammoRef.IsSet() && cache.TryGet(ammoRef.Key, out ItemData ammoItemData) && ammoItemData is SimpleCommodityData ammoComm && bays.Count > 0)
            {
                var bay = new EquippedCargoBay(items, Mint(bays[0]), new int2(0, 0), trial, "ammo");
                bay.TryStore(new SimpleCommodity { Data = cache.RefOf<ItemData>(ammoComm), Quantity = Math.Max(10, ammoComm.MaxStack) });
                trial.CargoBays.Add(bay);
            }

            ship = trial;
            break;
        }

        Assert.NotNull(ship);
        return ship;
    }

    private static void AssertNoGhostLonginusSubscribed(Zone zone)
    {
        var collAddField = zone.Entities.GetType().GetField("collectionAdd", BindingFlags.Instance | BindingFlags.NonPublic);
        var subject = collAddField?.GetValue(zone.Entities);
        if (subject == null) return;

        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<object>();
        stack.Push(subject);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur == null || !visited.Add(cur)) continue;
            if (cur is Ship s && string.Equals(s.HullData?.Name, "Longinus", StringComparison.OrdinalIgnoreCase) && !zone.Entities.Contains(s))
                Assert.Fail($"Replaced starter ghost ship '{s.HullData?.Name}' is still rooted on Zone.Entities observers (Deactivate() missing).");

            var type = cur.GetType();
            if (type.IsPrimitive || type == typeof(string) || cur is Zone || cur is Galaxy) continue;
            if (cur is Array arr)
            {
                foreach (var elem in arr)
                    if (elem != null) stack.Push(elem);
                continue;
            }

            foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (f.FieldType.IsPrimitive || f.FieldType == typeof(string)) continue;
                var val = f.GetValue(cur);
                if (val != null) stack.Push(val);
            }
        }
    }

    internal static string FindAetheriaRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GameData", "Aetheria.cc")))
                return dir.FullName;
        }
        throw new DirectoryNotFoundException($"Could not locate GameData/Aetheria.cc above '{AppContext.BaseDirectory}'.");
    }
}

[Collection("D3D12Gpu")]
public sealed class SaltyWave2GpuTests
{
    private const uint Width = 640;
    private const uint Height = 360;

    // P0 #3 + P1 #10 GPU proof: live ReferenceWorldY tracks gravity-well descent with zero bake churn,
    // SurfaceHeight/PatchHeight stay below the ship in deep wells, orbiting drift triggers targeted rebake,
    // zone-swap TrimUnused evicts departing meshes, AetheriaAssetCache enforces _disposed & _failedProcKeys,
    // and rendering live shots/loot/clouds/wormholes produces 0 D3D12 GBV errors.
    [Fact]
    public void GravityWellDatumTracksLive_OrbitDriftRebakes_TrimUnusedEvicts_DisposedGuards_ZeroGbvErrors()
    {
        var dataRoot = SaltyWave2Tests.FindAetheriaRoot();
        using var session = AetheriaSession.BootDemoTerminus(dataRootOverride: dataRoot, seedOverride: 42u);
        using var device = FensalirDevice.CreateHeadless(Width, Height, enableDebugLayer: true, enableGpuBasedValidation: true);
        using var renderer = new AetheriaSceneRenderer(device, session, Width, Height);

        // Frame 1: initial zone bake + verify PatchHeightTex uses R32_Float (eliminating R16F deep-well terracing).
        renderer.RenderFrame(session, lead: 0f, tickCount: 1, fps: 60f, paused: false);
        Assert.Equal(1, renderer.EnvironmentMaps.HeightBakeCount);
        Assert.Equal(1, renderer.EnvironmentMaps.FogTintBakeCount);
        Assert.Equal(Format.R32_Float, renderer.EnvironmentMaps.SurfaceHeightTex.Resource.Description.Format);
        Assert.Equal(Format.R32_Float, renderer.EnvironmentMaps.PatchHeightTex.Resource.Description.Format);
        var initialRefY = renderer.EnvironmentMaps.ReferenceWorldY;

        // Frame 2: descend ship deep into a gravity well (e.g. near the deepest well / sun) ->
        // ReferenceWorldY MUST update live with ZERO CPU texture re-bake churn, and baked surface/patch maps
        // at that deep well coordinate MUST remain strictly below the ship deck!
        var sunEntry = session.Zone.Planets.FirstOrDefault(p => p.Value is SunData);
        if (sunEntry.Value != null && sunEntry.Value.Orbit.IsSet())
        {
            var sunPos = DrawAhead.Orbit(session.Zone, sunEntry.Value.Orbit.Key, 0f);
            var deepPos = sunPos + new float2(35f, 0f);
            var deepFieldY = session.Zone.GetHeight(deepPos);
            session.PlayerShip.Position = new float3(deepPos.x, session.PlayerShip.RideHeight(deepPos), deepPos.y);
            renderer.RenderFrame(session, lead: 0f, tickCount: 2, fps: 60f, paused: false);

            Assert.Equal(1, renderer.EnvironmentMaps.HeightBakeCount); // Zero bake churn on player motion!
            Assert.True(
                MathF.Abs(renderer.EnvironmentMaps.ReferenceWorldY - session.PlayerShip.Position.y) < 0.5f,
                $"ReferenceWorldY ({renderer.EnvironmentMaps.ReferenceWorldY:F1}) stayed frozen at spawn ({initialRefY:F1}) instead of tracking deep well ({session.PlayerShip.Position.y:F1}).");

            var deepRh = SimCoord.ToVector3(session.PlayerShip.Position);
            Assert.True(renderer.EnvironmentMaps.TrySampleLastBakedHeights(new Vector2(deepRh.X, deepRh.Z), out var sampledSurfH, out var sampledPatchH));
            Assert.True(sampledSurfH < deepFieldY - 60f, $"Deep well SurfaceHeight ({sampledSurfH:F1}) buried ship at fieldY={deepFieldY:F1}");
            Assert.True(sampledPatchH < deepFieldY + 2f, $"Deep well PatchHeight ({sampledPatchH:F1}) buried ship at fieldY={deepFieldY:F1}");
        }

        // Frame 3: render with live vapour cloud, floating loot, and wormholes present -> 0 GBV errors.
        session.Zone.Vent(new VapourCloud
        {
            Venter = session.PlayerShip,
            Body = new KinematicBody { Position = session.PlayerShip.Position.xz + new float2(15f, 15f) },
            Radius = 14f,
            Opacity = 0.7f,
            Lifetime = 30f,
        });
        var oreData = session.Cache.GetAll<SimpleCommodityData>().FirstOrDefault();
        if (oreData != null)
        {
            session.Zone.Release(
                new SimpleCommodity { Data = session.Cache.RefOf<ItemData>(oreData), Quantity = 3 },
                session.PlayerShip.Position.xz + new float2(-12f, 10f),
                float2.zero);
        }
        renderer.RenderFrame(session, lead: 0f, tickCount: 3, fps: 60f, paused: false);

        // Frame 4: advance sim time far enough for orbiting planets/wells to drift past texel threshold -> triggers orbit rebake!
        var heightBakesBeforeOrbit = renderer.EnvironmentMaps.HeightBakeCount;
        var hasOrbitingWell = session.Zone.Wells.Terms.Any(t => t.Node.IsSet() && session.Zone.Orbits.TryGetValue(t.Node, out var o) && o.Data.Parent.IsSet());
        if (hasOrbitingWell)
        {
            // Advance lead far enough to move orbiting wells cleanly past texel threshold without looping 10,000 ticks.
            renderer.RenderFrame(session, lead: 600f, tickCount: 4, fps: 60f, paused: false);
            Assert.True(renderer.EnvironmentMaps.HeightBakeCount > heightBakesBeforeOrbit, "Orbiting gravity wells drifted without triggering a height map rebake.");
        }

        // Test zone-swap TrimUnused(maxIdleFrames: 1) actually evicts idle meshes from the previous frame!
        var loadedProcBeforeTrim = renderer.Assets.LoadedProcCount;
        var retiredBeforeTrim = renderer.Assets.RetiredMeshCount;
        Assert.True(loadedProcBeforeTrim > 0);
        // Frame 1000 with maxIdleFrames: 1 evicts all non-pinned procedural hulls idle since frame 4.
        renderer.Assets.TrimUnused(currentFrameId: 1000UL, completedFrameId: 0UL, maxIdleFrames: 1UL);
        Assert.True(renderer.Assets.RetiredMeshCount > retiredBeforeTrim, "TrimUnused(maxIdleFrames: 1) failed to retire departing-zone meshes.");

        device.WaitForIdle();
        var validationErrors = device.DrainValidationErrors();
        Assert.True(
            validationErrors.Count == 0,
            $"Expected 0 D3D12 GBV validation errors, got {validationErrors.Count}:\n{string.Join("\n", validationErrors)}");

        // Test _failedProcKeys prevents infinite retry loops when a procedural mesh upload fails.
        var assets = renderer.Assets;
        var badProcKey = "hull:__w2_forced_fail:0.00,0.00,0.00:0";
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pendingProcType = typeof(AetheriaAssetCache).GetNestedType("PendingProcUpload", BindingFlags.NonPublic)!;
        var badPending = Activator.CreateInstance(
            pendingProcType,
            badProcKey,
            Array.Empty<PbrVertex>(),
            Array.Empty<uint>(),
            Vector4.One,
            0.5f,
            0.5f,
            Vector3.Zero)!;
        var readyProcQueue = typeof(AetheriaAssetCache).GetField("_readyProcUploads", flags)!.GetValue(assets)!;
        readyProcQueue.GetType().GetMethod("Enqueue")!.Invoke(readyProcQueue, new[] { badPending });
        var failedBefore = assets.FailedProcCount;
        assets.ServiceUploadsAndRetirements(frameId: 1001UL, completedFrameId: 0UL, maxUploadsPerFrame: 4);
        Assert.Equal(failedBefore + 1, assets.FailedProcCount);

        // Test ClearPendingUploads drains departing-zone queued uploads and discards late stale-generation GLB decodes.
        readyProcQueue.GetType().GetMethod("Enqueue")!.Invoke(readyProcQueue, new[] { badPending });
        Assert.True(assets.PendingUploadCount > 0);
        assets.ClearPendingUploads();
        Assert.Equal(0, assets.PendingUploadCount);

        var pendingGlbType = typeof(AetheriaAssetCache).GetNestedType("PendingGlbUpload", BindingFlags.NonPublic)!;
        var staleGlb = Activator.CreateInstance(pendingGlbType, "C:\\stale\\departing.glb", null!, 0)!;
        var readyGlbQueue = typeof(AetheriaAssetCache).GetField("_readyUploads", flags)!.GetValue(assets)!;
        readyGlbQueue.GetType().GetMethod("Enqueue")!.Invoke(readyGlbQueue, new[] { staleGlb });
        var loadedGlbsBefore = assets.LoadedGlbCount;
        assets.ServiceUploadsAndRetirements(frameId: 1002UL, completedFrameId: 0UL, maxUploadsPerFrame: 4);
        Assert.Equal(0, assets.PendingUploadCount);
        Assert.Equal(loadedGlbsBefore, assets.LoadedGlbCount);

        // Test AetheriaAssetCache _disposed guards after renderer/cache disposal.
        assets.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = assets.AsteroidMesh);
        Assert.Throws<ObjectDisposedException>(() => _ = assets.ProjectileMesh);
        Assert.Throws<ObjectDisposedException>(() => assets.GetMeshForEntity(session.PlayerShip, out _));
    }
}
