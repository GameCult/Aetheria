using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Aetheria.BrokkrSchematics;
using CultMath;
using GameCult.Caching;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;
using NUnit.Framework;
using UnityEngine;
using static CultMath.math;
using int2 = CultMath.int2;

namespace Aetheria.Thing.Tests
{
    public unsafe class BrokkrSchematicTests
    {
        private sealed class FakeAtlasSink : IThingAtlasSink
        {
            public uint TotalTexels => ThingHostController.DefaultTotalTexels;
            public void Reset(uint totalTexels) { }
            public void WriteChunk(uint dstTexelOffset, uint texelLen, byte* srcBytes, uint byteLen) { }
        }

        private static byte[] LoadKryptonBytes()
        {
            string path = Path.Combine(Application.dataPath, "Fonts", "Krypton.ttf");
            Assert.IsTrue(File.Exists(path), $"Missing Krypton.ttf at {path}");
            return File.ReadAllBytes(path);
        }

        [Test]
        public void AllCatalogEnumsProduceNonZeroFillOnlyPaths()
        {
            Assert.AreEqual(0.0115f, BrokkrPathBuilder.StrokeCells, 1e-6f);

            var drawings = new List<(string name, BrokkrDrawing drawing)>();
            foreach (HardpointType hp in Enum.GetValues(typeof(HardpointType)))
            {
                if (hp == HardpointType.Hull) continue;
                drawings.Add(($"hp:{hp}", BrokkrGearCatalog.Build(hp)));
            }

            foreach (WeaponType wt in Enum.GetValues(typeof(WeaponType)))
            {
                drawings.Add(($"wt:{wt}", BrokkrGearCatalog.Build(wt)));
            }

            BehaviorData[] keyBehaviors =
            {
                new RadiatorData(),
                new ThrusterData(),
                new ReactorData(),
                new ShieldData(),
                new SensorData(),
                new ScannerData(),
                new ResourceScannerData(),
                new ListenerData(),
                new CapacitorData(),
                new HeatStorageData(),
                new VapourDumpData(),
                new CockpitData(),
                new TargetingSystemData(),
                new TurretControllerData(),
                new LaunchSuppressorData(),
                new PickupData(),
                new FacilityData(),
                new ThermotoggleData(),
                new HeatData(),
            };
            foreach (var b in keyBehaviors)
            {
                var gd = new GearData
                {
                    Name = b.GetType().Name,
                    Hardpoint = HardpointType.Tool,
                    Shape = new Shape(1, 1),
                    Behaviors = { b },
                };
                drawings.Add(($"bh:{b.GetType().Name}", BrokkrGearCatalog.Build(gd)));
            }

            using var host = new ThingHostController(new FakeAtlasSink());
            host.RegisterFace(LoadKryptonBytes(), 0u);
            var themeColors = new List<ThingThemeColorEntry>
            {
                new ThingThemeColorEntry(GearTokenGroup.BackgroundCutoutToken, new ThingRgba(6, 16, 28, 255)),
                new ThingThemeColorEntry("brokkr.test.int", new ThingRgba(18, 52, 77, 255)),
                new ThingThemeColorEntry("brokkr.test.fin", new ThingRgba(255, 174, 76, 255)),
                new ThingThemeColorEntry("brokkr.test.stk", new ThingRgba(184, 242, 255, 255)),
                new ThingThemeColorEntry("brokkr.test.fstk", new ThingRgba(184, 242, 255, 255)),
            };
            host.SetThemeColors(themeColors);

            var tokens = new GearTokenGroup("test");
            long version = 1L;
            foreach (var (name, drw) in drawings)
            {
                Assert.AreEqual(BrokkrPathBuilder.StrokeCells, drw.StrokeCells, 1e-6f, name);
                var layers = BrokkrPathBuilder.EmitFillOnlyLayers(drw, 64f);
                Assert.GreaterOrEqual(layers.Count, 1, $"Expected >=1 layer for {name}");

                for (int i = 0; i < layers.Count; i++)
                {
                    bool ok = BrokkrPathBuilder.ValidatePureNonZero(
                        layers[i].Ops,
                        out int subs,
                        out int cwOuters,
                        out int ccwHoles,
                        out string err);
                    Assert.IsTrue(ok, $"{name} layer {i} failed pure nonzero check: {err}");
                    Assert.GreaterOrEqual(subs, 1, $"{name} layer {i} has no subpaths");
                    Assert.GreaterOrEqual(cwOuters, 1, $"{name} layer {i} missing CW outer contour");
                    if (name == "wt:Mine" && layers[i].Group == BrokkrThermalGroup.Stroke && subs == 2)
                    {
                        Assert.AreEqual(1, ccwHoles, "HorseshoeCollar stroke band must retain CCW inner contour without collapse");
                    }
                }
                if (name == "wt:Mine")
                {
                    bool hasHollowArcBandStroke = layers.Any(l =>
                        l.Group == BrokkrThermalGroup.Stroke &&
                        BrokkrPathBuilder.ValidatePureNonZero(l.Ops, out int s, out _, out int h, out _) &&
                        s == 2 && h == 1 && l.Ops.Length > 60);
                    Assert.IsTrue(hasHollowArcBandStroke, "HorseshoeCollar ArcBand stroke layer collapsed its inner contour");
                }

                var surface = ProviderSurface.Define(
                    "aetheria.test.brokkr",
                    "catalog",
                    version++,
                    name,
                    ui => SchematicThermalPalette.EmitFillOnlyGlyph(ui, drw, in tokens, 64f, "glyph"),
                    ThingWire.Default);

                // Verify every PathNode in the document is fill-only (Stroke == null)
                var pathNodes = CollectPathNodes(surface.Document.Root);
                Assert.GreaterOrEqual(pathNodes.Count, 1, $"{name} emitted zero PathNodes");
                foreach (var pn in pathNodes)
                    Assert.IsNull(pn.Stroke, $"{name} PathNode must have Stroke==null");

                host.AdmitSurface(surface.Document, show: true);
                int rc = host.StepAndCompile(version * 10L, 640f, 360f, 1f, host.LastSubmittedFrameId, out ThingFrameView fv, out ThingGpuFrameView gpu, out _);
                Assert.AreEqual(ThingNative.THING_OK, rc, $"{name} compile failed");
                Assert.AreEqual(0u, fv.diagnostics_len, $"{name} produced Thing diagnostics");
                Assert.GreaterOrEqual(gpu.batches_len, 1u, $"{name} emitted zero GPU batches");
            }
        }

        [Test]
        public void FootprintGrowthAndAllThrusterRotations()
        {
            var thrusterData = new GearData
            {
                Name = "TestDrive",
                Hardpoint = HardpointType.Thruster,
                Shape = MakeSolidShape(2, 3),
                Behaviors = { new ThrusterData() },
            };

            // Reversed: exhaust (0,-1) sim -> nozzle DOWN (+Y_thing), no flip, 2x3 bounds, constant stroke
            var rev = BrokkrGearCatalog.Build(thrusterData, ItemRotation.Reversed);
            Assert.AreEqual(2, rev.WCells);
            Assert.AreEqual(3, rev.HCells);
            Assert.AreEqual(0.0115f, rev.StrokeCells, 1e-6f);
            var revBounds = ComputeBounds(rev);
            Assert.Greater(revBounds.maxX, 1.1f);
            Assert.Greater(revBounds.maxY, 2.2f);
            Assert.Greater(ComputeNozzleCentroid(rev).y, 1.5f, "Reversed exhaust should point DOWN (+Y_thing)");

            // None: exhaust (0,+1) sim -> flip_180 nozzle UP (-Y_thing), 2x3 bounds
            var none = BrokkrGearCatalog.Build(thrusterData, ItemRotation.None);
            Assert.AreEqual(2, none.WCells);
            Assert.AreEqual(3, none.HCells);
            Assert.AreEqual(0.0115f, none.StrokeCells, 1e-6f);
            Assert.Less(ComputeNozzleCentroid(none).y, 1.5f, "None exhaust should point UP (-Y_thing)");

            // Clockwise: exhaust (+1,0) sim -> 90/270 swaps W and H (3x2) and points nozzle RIGHT (+X_thing)
            var cw = BrokkrGearCatalog.Build(thrusterData, ItemRotation.Clockwise);
            Assert.AreEqual(3, cw.WCells);
            Assert.AreEqual(2, cw.HCells);
            Assert.AreEqual(0.0115f, cw.StrokeCells, 1e-6f);
            Assert.Greater(ComputeNozzleCentroid(cw).x, 1.5f, "Clockwise exhaust should point RIGHT (+X_thing)");

            // CounterClockwise: exhaust (-1,0) sim -> swaps W and H (3x2) and points nozzle LEFT (-X_thing)
            var ccw = BrokkrGearCatalog.Build(thrusterData, ItemRotation.CounterClockwise);
            Assert.AreEqual(3, ccw.WCells);
            Assert.AreEqual(2, ccw.HCells);
            Assert.AreEqual(0.0115f, ccw.StrokeCells, 1e-6f);
            Assert.Less(ComputeNozzleCentroid(ccw).x, 1.5f, "CounterClockwise exhaust should point LEFT (-X_thing)");

            // Verify emitted stroke layer thickness stays constant at STROKE_CELLS=0.0115f (0.736 px at 64 px/cell) across 1x1 and 2x3
            AssertConstantStrokeThickness(1, 1);
            AssertConstantStrokeThickness(2, 3);
        }

        private static void AssertConstantStrokeThickness(int wCells, int hCells)
        {
            var drw = new BrokkrDrawing(wCells, hCells);
            drw.AddChamferedRect(wCells * 0.5f, hCells * 0.5f, wCells * 0.7f, hCells * 0.7f, chamfer: 0.05f);
            var layers = BrokkrPathBuilder.EmitFillOnlyLayers(drw, 64f);
            var strokeLayer = layers.First(l => l.Group == BrokkrThermalGroup.Stroke);
            var subs = BrokkrPathBuilder.FlattenSubpaths(strokeLayer.Ops, 8);
            Assert.AreEqual(2, subs.Count, "Expected CW outer and CCW inner stroke subpaths");
            float outerMaxX = subs[0].pts.Max(p => p.X);
            float innerMaxX = subs[1].pts.Max(p => p.X);
            float thicknessPx = outerMaxX - innerMaxX;
            Assert.AreEqual(BrokkrPathBuilder.StrokeCells * 64f, thicknessPx, 1e-3f, $"Stroke thickness changed for {wCells}x{hCells}");
        }

        [Test]
        public void RadiatorSplitAndSingleBlackbodyRampParity()
        {
            float[] knotTemps = { 300f, 700f, 1000f, 1400f, 1800f, 2000f, 2400f };
            foreach (float t in knotTemps)
            {
                Rgba srgb = RadiatorBlackbodyRamp.EvaluateSrgb(t);
                BlackbodyLinearRgb fromSrgb = RadiatorBlackbodyRamp.SrgbToLinear(srgb);
                BlackbodyLinearRgb directLinear = RadiatorBlackbodyRamp.EvaluateLinear(t);
                Assert.LessOrEqual(MathF.Abs(fromSrgb.R - directLinear.R), 1f / 255f, $"R parity mismatch at {t}K");
                Assert.LessOrEqual(MathF.Abs(fromSrgb.G - directLinear.G), 1f / 255f, $"G parity mismatch at {t}K");
                Assert.LessOrEqual(MathF.Abs(fromSrgb.B - directLinear.B), 1f / 255f, $"B parity mismatch at {t}K");
            }

            float[] intermediateTemps = { 550f, 1200f, 1780f };
            foreach (float t in intermediateTemps)
            {
                Rgba srgb = RadiatorBlackbodyRamp.EvaluateSrgb(t);
                BlackbodyLinearRgb fromSrgb = RadiatorBlackbodyRamp.SrgbToLinear(srgb);
                BlackbodyLinearRgb directLinear = RadiatorBlackbodyRamp.EvaluateLinear(t);
                Assert.LessOrEqual(MathF.Abs(fromSrgb.R - directLinear.R), 2f / 255f, $"R parity mismatch at intermediate {t}K");
                Assert.LessOrEqual(MathF.Abs(fromSrgb.G - directLinear.G), 2f / 255f, $"G parity mismatch at intermediate {t}K");
                Assert.LessOrEqual(MathF.Abs(fromSrgb.B - directLinear.B), 2f / 255f, $"B parity mismatch at intermediate {t}K");
            }

            using var fixture = new SimFixture();
            var ship = fixture.BuildShip(withRadiator: true, withReactor: true);
            var radItem = ship.Equipment.First(e => e.Behaviors.Any(b => b is Radiator));
            var reactorItem = ship.Equipment.First(e => e.Behaviors.Any(b => b is Reactor));
            var rad = radItem.Behaviors.OfType<Radiator>().First();

            // Step once so MinTemp/MaxTemp are established on hull cells, then heat radiator fins to ~2,000 K
            ship.Temperature[1, 1] = 400f;
            ship.Update(0.05f);
            var reactorBefore = SchematicThermalPalette.EvaluateOwnColors(reactorItem, ship);

            // Pump radiator up to ~2,000 K through real Execute steps without altering Entity.MinTemp/MaxTemp
            for (int i = 0; i < 60 && rad.RadiatorTemperature < 2000f; i++)
            {
                ship.Temperature[2, 1] = 500f;
                rad.Execute(0.05f);
            }
            Assert.GreaterOrEqual(rad.RadiatorTemperature, 1900f);
            Assert.LessOrEqual(rad.RadiatorTemperature, 2200f);

            var radColors = SchematicThermalPalette.EvaluateOwnColors(radItem, ship);
            var reactorAfter = SchematicThermalPalette.EvaluateOwnColors(reactorItem, ship);

            AssertRgbaEqual(RadiatorBlackbodyRamp.EvaluateSrgb(rad.RadiatorTemperature), radColors.RadiatorFinFill);
            AssertRgbaEqual(reactorBefore.InternalFill, reactorAfter.InternalFill, "RadiatorTemperature must not flatten sibling Internal gear fill");
            AssertRgbaNotEqual(RadiatorBlackbodyRamp.EvaluateSrgb(300f), radColors.RadiatorFinFill);
        }

        [Test]
        public void PumpStallGuardAndDualChannelStroke()
        {
            using var fixture = new SimFixture();
            var ship = fixture.BuildShip(withRadiator: true, withReactor: true);
            var radItem = ship.Equipment.First(e => e.Behaviors.Any(b => b is Radiator));
            var reactorItem = ship.Equipment.First(e => e.Behaviors.Any(b => b is Reactor));
            var rad = radItem.Behaviors.OfType<Radiator>().First();

            // 1. Unstepped / zero-waste / zero-temp guard: no NaN/Inf, no false stall
            Assert.AreEqual(0f, rad.WasteHeat);
            Assert.AreEqual(0f, rad.PumpedHeat);
            ship.Temperature[2, 1] = 0f;
            Assert.IsFalse(SchematicThermalPalette.IsPumpStalled(rad));
            var unsteppedColors = SchematicThermalPalette.EvaluateOwnColors(radItem, ship);
            AssertRgbaNotEqual(SchematicThermalPalette.PumpStallStrokeColor, unsteppedColors.RadiatorFinStroke);

            // 2. Active pump stall: WasteHeat > 0, Temperature > 0, RadiatorTemperature/Temperature > PumpedHeat/WasteHeat
            for (int i = 0; i < 80; i++)
            {
                ship.Temperature[2, 1] = 500f;
                rad.Execute(0.05f);
            }
            ship.Temperature[2, 1] = 300f;
            rad.Execute(0.01f);
            Assert.Greater(rad.WasteHeat, 0f);
            Assert.Greater(rad.RadiatorTemperature / rad.Temperature, rad.PumpedHeat / rad.WasteHeat);
            Assert.IsTrue(SchematicThermalPalette.IsPumpStalled(rad));

            var stalledLayers = BrokkrPathBuilder.EmitFillOnlyLayers(BrokkrGearCatalog.Build(radItem.Data), 64f);
            radItem.ThermalOnline.Value = true;
            radItem.DurabilityOnline.Value = true;
            var stalledColors = SchematicThermalPalette.EvaluateOwnColors(radItem, ship);
            AssertRgbaEqual(SchematicThermalPalette.PumpStallStrokeColor, stalledColors.RadiatorFinStroke);
            AssertRgbaEqual(RadiatorBlackbodyRamp.EvaluateSrgb(rad.RadiatorTemperature), stalledColors.RadiatorFinFill);

            // CacheKey stability across thermal/stall transitions
            var freshLayers = BrokkrPathBuilder.EmitFillOnlyLayers(BrokkrGearCatalog.Build(radItem.Data), 64f);
            Assert.AreEqual(freshLayers.Count, stalledLayers.Count);
            for (int i = 0; i < freshLayers.Count; i++)
                Assert.AreEqual(freshLayers[i].CacheKey, stalledLayers[i].CacheKey);

            // 3. PowerSupply < 1 shifts fin stroke when not stalled (including 0.995f < 1f)
            var shipBrownout = fixture.BuildShip(withRadiator: true, withReactor: false);
            var brownRadItem = shipBrownout.Equipment.First(e => e.Behaviors.Any(b => b is Radiator));
            brownRadItem.ThermalOnline.Value = true;
            brownRadItem.DurabilityOnline.Value = true;
            SetPowerSupply(brownRadItem, 0.995f);
            var brownColors = SchematicThermalPalette.EvaluateOwnColors(brownRadItem, shipBrownout);
            AssertRgbaEqual(SchematicThermalPalette.BrownoutStrokeColor, brownColors.Stroke);
            AssertRgbaEqual(SchematicThermalPalette.BrownoutStrokeColor, brownColors.RadiatorFinStroke);

            // 3b. Destroyed / Thermal-offline / Durability-offline override PumpStall and Brownout on radiator fins
            radItem.ThermalOnline.Value = false;
            radItem.DurabilityOnline.Value = true;
            AssertRgbaEqual(SchematicThermalPalette.ThermalTripStrokeColor, SchematicThermalPalette.EvaluateOwnColors(radItem, ship).RadiatorFinStroke);

            radItem.ThermalOnline.Value = true;
            radItem.DurabilityOnline.Value = false;
            AssertRgbaEqual(SchematicThermalPalette.DamagedStrokeColor, SchematicThermalPalette.EvaluateOwnColors(radItem, ship).RadiatorFinStroke);

            radItem.DurabilityOnline.Value = true;
            radItem.EquippableItem.Durability = 0f;
            Assert.IsTrue(radItem.EquippableItem.IsDestroyed);
            AssertRgbaEqual(SchematicThermalPalette.DestroyedStrokeColor, SchematicThermalPalette.EvaluateOwnColors(radItem, ship).RadiatorFinStroke);

            // 4. ThermalOnline.Value and EquippableItem.Durability/IsDestroyed shift gear stroke
            reactorItem.ThermalOnline.Value = true;
            reactorItem.DurabilityOnline.Value = true;
            SetPowerSupply(reactorItem, 1f);
            AssertRgbaEqual(SchematicThermalPalette.NominalStrokeColor, SchematicThermalPalette.EvaluateOwnColors(reactorItem, ship).Stroke);

            reactorItem.ThermalOnline.Value = false;
            AssertRgbaEqual(SchematicThermalPalette.ThermalTripStrokeColor, SchematicThermalPalette.EvaluateOwnColors(reactorItem, ship).Stroke);

            reactorItem.ThermalOnline.Value = true;
            reactorItem.EquippableItem.Durability = 2f; // < 65% of 10
            AssertRgbaEqual(SchematicThermalPalette.DamagedStrokeColor, SchematicThermalPalette.EvaluateOwnColors(reactorItem, ship).Stroke);

            reactorItem.EquippableItem.Durability = 0f;
            Assert.IsTrue(reactorItem.EquippableItem.IsDestroyed);
            AssertRgbaEqual(SchematicThermalPalette.DestroyedStrokeColor, SchematicThermalPalette.EvaluateOwnColors(reactorItem, ship).Stroke);
        }

        [Test]
        public void TargetSchematicNeverReadsEnemyTruth()
        {
            // Verify signature accepts SchematicRow only (never EquippedItem / Entity truth)
            var beliefMethod = typeof(SchematicThermalPalette).GetMethod(
                nameof(SchematicThermalPalette.EvaluateBeliefColors),
                BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(beliefMethod);
            var parms = beliefMethod.GetParameters();
            Assert.AreEqual(2, parms.Length);
            Assert.AreEqual(typeof(SchematicRow), parms[0].ParameterType);
            Assert.AreEqual(typeof(bool), parms[1].ParameterType);

            using var fixture = new SimFixture();
            var player = fixture.BuildShip(withRadiator: false, withReactor: true);
            var enemy = fixture.BuildShip(withRadiator: true, withReactor: true, withWeapon: true);
            enemy.Position = float3(20f, 0f, 0f);

            // Grant identification + a reveal on enemy's weapon via observer APIs
            player.EntityInfoGathered[enemy] = 100f;
            var enemyWeapon = enemy.Equipment.First(e => e.Behaviors.Any(b => b is Weapon));
            var recordReveal = typeof(Entity).GetMethod("RecordReveal", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsNotNull(recordReveal, "Expected Entity.RecordReveal");
            recordReveal.Invoke(player, new object[] { enemy, enemyWeapon, RevealKind.Emission, Spectrum.Zero, enemyWeapon.Data });

            var rowsBefore = player.SchematicRows(enemy).ToList();
            Assert.GreaterOrEqual(rowsBefore.Count, 2, "Expected revealed row + mount row(s)");
            var beforeColors = rowsBefore.Select(r => SchematicThermalPalette.EvaluateBeliefColors(r, false)).ToArray();

            // Mutate enemy live truth: part temperature, durability, PowerSupply, RadiatorTemperature
            enemy.Parts[0].Temperature[2, 1] = 2200f;
            foreach (var eq in enemy.Equipment)
            {
                eq.EquippableItem.Durability = 0f;
                SetPowerSupply(eq, 0.1f);
                foreach (var r in eq.Behaviors.OfType<Radiator>())
                    r.Execute(1f);
            }

            var rowsAfter = player.SchematicRows(enemy).ToList();
            Assert.AreEqual(rowsBefore.Count, rowsAfter.Count);
            for (int i = 0; i < rowsAfter.Count; i++)
            {
                var afterColor = SchematicThermalPalette.EvaluateBeliefColors(rowsAfter[i], false);
                AssertRgbaEqual(beforeColors[i].InternalFill, afterColor.InternalFill, $"Enemy truth leaked into target belief row {i}");
                AssertRgbaEqual(beforeColors[i].RadiatorFinFill, afterColor.RadiatorFinFill, $"Enemy truth leaked into target belief row {i}");
                AssertRgbaEqual(beforeColors[i].Stroke, afterColor.Stroke, $"Enemy truth leaked into target belief row {i}");
                AssertRgbaEqual(beforeColors[i].RadiatorFinStroke, afterColor.RadiatorFinStroke, $"Enemy truth leaked into target belief row {i}");
            }

            // Also verify ThingHudSchematicController.BuildDocument compiles with target and omits target panel when cleared, using one host
            var hudCtrlType = Type.GetType("Aetheria.UI.HUD.ThingHudSchematicController, Assembly-CSharp");
            Assert.IsNotNull(hudCtrlType, "Expected ThingHudSchematicController in Assembly-CSharp");
            var buildDocMethod = hudCtrlType.GetMethod("BuildDocument", BindingFlags.Public | BindingFlags.Static);
            var collectColorsMethod = hudCtrlType.GetMethod("CollectThemeColors", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(buildDocMethod);
            Assert.IsNotNull(collectColorsMethod);

            var ownList = player.Equipment.Select((e, i) => (e, new GearTokenGroup($"own.{i}"))).ToList();
            var tgtList = rowsAfter.Select((r, i) => (r, new GearTokenGroup($"tgt.{i}"))).ToList();
            var themeEntries = new List<ThingThemeColorEntry>();

            using var host = new ThingHostController(new FakeAtlasSink());
            host.RegisterFace(LoadKryptonBytes(), 0u);

            collectColorsMethod.Invoke(null, new object[] { player, ownList, tgtList, 1f, themeEntries });
            host.SetThemeColors(themeEntries);
            var docWithTarget = (SurfaceDocument)buildDocMethod.Invoke(null, new object[] { 1L, player, ownList, enemy, tgtList, null });
            Assert.IsTrue(ContainsNodeId(docWithTarget.Root, "tgt-panel"));
            host.AdmitSurface(docWithTarget, show: true);
            Assert.AreEqual(ThingNative.THING_OK, host.StepAndCompile(10L, 1920f, 1080f, 1f, host.LastSubmittedFrameId, out ThingFrameView fv1, out _, out _));
            Assert.AreEqual(0u, fv1.diagnostics_len);

            // Clear target: same host, zero target panel
            collectColorsMethod.Invoke(null, new object[] { player, ownList, null, 2f, themeEntries });
            host.SetThemeColors(themeEntries);
            var docNoTarget = (SurfaceDocument)buildDocMethod.Invoke(null, new object[] { 2L, player, ownList, null, null, null });
            Assert.IsFalse(ContainsNodeId(docNoTarget.Root, "tgt-panel"));
            Assert.IsTrue(ContainsNodeId(docNoTarget.Root, "own-panel"));
            host.AdmitSurface(docNoTarget, show: true);
            Assert.AreEqual(ThingNative.THING_OK, host.StepAndCompile(20L, 1920f, 1080f, 1f, host.LastSubmittedFrameId, out ThingFrameView fv2, out _, out _));
            Assert.AreEqual(0u, fv2.diagnostics_len);

            // Non-WeaponItemData claimed row carrying WeaponData preserves Range on target panel
            var gearWeaponData = new GearData
            {
                Name = "PodLauncher",
                Hardpoint = HardpointType.Launcher,
                Shape = MakeSolidShape(1, 1),
                Behaviors = { new InstantWeaponData { Range = new PerformanceStat { Min = 240f, Max = 240f } } },
            };
            var rowCtor = typeof(SchematicRow).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(EquippedItem), typeof(EquippableItemData), typeof(bool) }, null);
            Assert.IsNotNull(rowCtor);
            var nonWeaponRow = (SchematicRow)rowCtor.Invoke(new object[] { null, gearWeaponData, false });
            var customTgtList = new List<(SchematicRow, GearTokenGroup)> { (nonWeaponRow, new GearTokenGroup("tgt.0")) };
            var docCustomTarget = (SurfaceDocument)buildDocMethod.Invoke(null, new object[] { 3L, player, ownList, enemy, customTgtList, null });
            Assert.IsTrue(ContainsTextSubstring(docCustomTarget.Root, "PodLauncher 240m"), "Non-WeaponItemData claimed row should preserve rated Range");
        }

        [Test]
        public void AllDesignCollisionGroupsHaveDistinctLayerSignatures()
        {
            static string Sig(BrokkrDrawing d)
            {
                var layers = BrokkrPathBuilder.EmitFillOnlyLayers(d, 64f);
                return $"{layers.Count}:{string.Join(",", layers.Select(l => $"{(int)l.Group}:{l.CacheKey}"))}";
            }

            static void AssertPairwiseDistinct(string groupName, (string label, EquippableItemData data)[] items)
            {
                var seen = new Dictionary<string, string>();
                foreach (var (label, data) in items)
                {
                    var d = BrokkrGearCatalog.Build(data);
                    AssertPureNonZeroDrawing(label, d);
                    string s = Sig(d);
                    if (seen.TryGetValue(s, out string prev))
                        Assert.Fail($"[{groupName}] Design collision between '{prev}' and '{label}': {s}");
                    seen[s] = label;
                }
            }

            // 1. Ballistic 1x2
            AssertPairwiseDistinct("Ballistic 1x2", new (string, EquippableItemData)[]
            {
                ("Light Machine Gun", MakeWeapon("Light Machine Gun", HardpointType.Ballistic, 1, 2, WeaponType.ExplosivelyPropelled, WeaponCaliber.Small, WeaponRange.Short)),
                ("Slug Rifle", MakeWeapon("Slug Rifle", HardpointType.Ballistic, 1, 2, WeaponType.ExplosivelyPropelled, WeaponCaliber.Medium, WeaponRange.Medium)),
                ("Long Slug Rifle", MakeWeapon("Long Slug Rifle", HardpointType.Ballistic, 1, 2, WeaponType.ExplosivelyPropelled, WeaponCaliber.Medium, WeaponRange.Long)),
                ("Flak Gun", MakeWeapon("Flak Gun", HardpointType.Ballistic, 1, 2, WeaponType.ExplosivelyPropelled, WeaponCaliber.Medium, WeaponRange.Short)),
            });

            // 2. Ballistic 2x2
            AssertPairwiseDistinct("Ballistic 2x2", new (string, EquippableItemData)[]
            {
                ("Autocannon", MakeWeapon("Autocannon", HardpointType.Ballistic, 2, 2, WeaponType.ExplosivelyPropelled, WeaponCaliber.Large, WeaponRange.Medium)),
                ("Cluster Cannon", MakeWeapon("Cluster Cannon", HardpointType.Ballistic, 2, 2, WeaponType.ExplosivelyPropelled, WeaponCaliber.Large, WeaponRange.Medium, WeaponFireType.Direct, WeaponModifiers.Cluster)),
                ("Charged Scattergun", MakeWeapon("Charged Scattergun", HardpointType.Ballistic, 2, 2, WeaponType.ExplosivelyPropelled, WeaponCaliber.Medium, WeaponRange.Short, WeaponFireType.Charged, WeaponModifiers.None)),
            });

            // 3. Lasers
            AssertPairwiseDistinct("Lasers", new (string, EquippableItemData)[]
            {
                ("Light Laser", MakeWeapon("Light Laser", HardpointType.Energy, 1, 2, WeaponType.Laser, WeaponCaliber.Small, WeaponRange.Short)),
                ("Long Laser", MakeWeapon("Long Laser", HardpointType.Energy, 1, 2, WeaponType.Laser, WeaponCaliber.Medium, WeaponRange.Long)),
                ("Heavy Beam Laser", MakeWeapon("Heavy Beam Laser", HardpointType.Energy, 1, 2, WeaponType.Laser, WeaponCaliber.Large, WeaponRange.Long)),
            });

            // 4. Particle
            AssertPairwiseDistinct("Particle", new (string, EquippableItemData)[]
            {
                ("Charged Blaster", MakeWeapon("Charged Blaster", HardpointType.Energy, 2, 2, WeaponType.ParticleProjection, WeaponCaliber.Medium, WeaponRange.Medium, WeaponFireType.Charged, WeaponModifiers.None)),
                ("Charged Scatter Blaster", MakeWeapon("Charged Scatter Blaster", HardpointType.Energy, 2, 2, WeaponType.ParticleProjection, WeaponCaliber.Medium, WeaponRange.Short, WeaponFireType.Charged, WeaponModifiers.Cluster)),
            });

            // 5. MicroMissile 3x2
            AssertPairwiseDistinct("MicroMissile 3x2", new (string, EquippableItemData)[]
            {
                ("Long-Range Missile Rack", MakeWeapon("Long-Range Missile Rack", HardpointType.Launcher, 3, 2, WeaponType.MicroMissile, WeaponCaliber.Medium, WeaponRange.Long, WeaponFireType.Seeking, WeaponModifiers.None)),
                ("Short-Range Missile Rack", MakeWeapon("Short-Range Missile Rack", HardpointType.Launcher, 3, 2, WeaponType.MicroMissile, WeaponCaliber.Medium, WeaponRange.Short, WeaponFireType.Direct, WeaponModifiers.None)),
            });

            // 6. Radiators 2x1 (all must retain RadiatorFin group)
            var radItems = new (string, EquippableItemData)[]
            {
                ("Radiator", MakeGear("Radiator", HardpointType.Radiator, 2, 1, new ThermotoggleData(), new RadiatorData())),
                ("Adaptive Radiator", MakeGear("Adaptive Radiator", HardpointType.Radiator, 2, 1, new ThermotoggleData(), new RadiatorData())),
                ("Cryogenic Heat Pump", MakeGear("Cryogenic Heat Pump", HardpointType.Radiator, 2, 1, new ThermotoggleData(), new RadiatorData())),
                ("Heat Pump", MakeGear("Heat Pump", HardpointType.Radiator, 2, 1, new ThermotoggleData(), new RadiatorData())),
            };
            AssertPairwiseDistinct("Radiators 2x1", radItems);
            foreach (var (label, data) in radItems)
            {
                var layers = BrokkrPathBuilder.EmitFillOnlyLayers(BrokkrGearCatalog.Build(data), 64f);
                Assert.IsTrue(layers.Any(l => l.Group == BrokkrThermalGroup.RadiatorFin), $"{label} must retain RadiatorFin layer");
            }

            // 7. Reactors 2x2 and 3x3
            AssertPairwiseDistinct("Reactors 2x2", new (string, EquippableItemData)[]
            {
                ("Compact Reactor", MakeGear("Compact Reactor", HardpointType.Reactor, 2, 2, new ReactorData())),
                ("Muon Fusion Reactor", MakeGear("Muon Fusion Reactor", HardpointType.Reactor, 2, 2, new ReactorData(), new StatModifierData())),
            });
            AssertPairwiseDistinct("Reactors 3x3", new (string, EquippableItemData)[]
            {
                ("Heavy Reactor", MakeGear("Heavy Reactor", HardpointType.Reactor, 3, 3, new ReactorData())),
                ("High-Yield Reactor", MakeGear("High-Yield Reactor", HardpointType.Reactor, 3, 3, new ReactorData())),
            });

            // 8. Thrusters 2x1 and 2x2
            AssertPairwiseDistinct("Thrusters 2x1", new (string, EquippableItemData)[]
            {
                ("Medium Drive", MakeGear("Medium Drive", HardpointType.Thruster, 2, 1, new ThrusterData())),
                ("Rugged Drive", MakeGear("Rugged Drive", HardpointType.Thruster, 2, 1, new ThrusterData())),
                ("Racing Drive", MakeGear("Racing Drive", HardpointType.Thruster, 2, 1, new ThrusterData())),
            });
            AssertPairwiseDistinct("Thrusters 2x2", new (string, EquippableItemData)[]
            {
                ("Large Drive", MakeGear("Large Drive", HardpointType.Thruster, 2, 2, new ThrusterData())),
                ("High-Thrust Drive", MakeGear("High-Thrust Drive", HardpointType.Thruster, 2, 2, new ThrusterData())),
                ("Burn Drive", MakeGear("Burn Drive", HardpointType.Thruster, 2, 2, new ThrusterData())),
            });

            // 9. 1x1 Tools
            AssertPairwiseDistinct("1x1 Tools", new (string, EquippableItemData)[]
            {
                ("Turret Control Module", MakeGear("Turret Control Module", HardpointType.ControlModule, 1, 1, new TurretControllerData())),
                ("Targeting Computer", MakeGear("Targeting Computer", HardpointType.ControlModule, 1, 1, new TargetingSystemData())),
                ("Launch Baffle", MakeGear("Launch Baffle", HardpointType.ControlModule, 1, 1, new LaunchSuppressorData())),
                ("Launch Suppressor", MakeGear("Launch Suppressor", HardpointType.ControlModule, 1, 1, new LaunchSuppressorData())),
            });
        }

        [Test]
        public void IndustrialThermostaticHeaterUsesThermalCoilNotMiningClaws()
        {
            static string Sig(BrokkrDrawing d)
            {
                var layers = BrokkrPathBuilder.EmitFillOnlyLayers(d, 64f);
                return $"{layers.Count}:{string.Join(",", layers.Select(l => $"{(int)l.Group}:{l.CacheKey}"))}";
            }

            var heater = MakeGear(
                "Industrial Thermostatic Heater",
                HardpointType.Tool,
                4, 4,
                new ThermotoggleData(), new EnergyDrawData(), new HeatData());
            var heaterRecipe = BrokkrGearCatalog.ResolveRecipe(heater);
            Assert.AreNotEqual(BrokkrChassisTopology.BoomGantry, heaterRecipe.Chassis);
            Assert.AreNotEqual(BrokkrHeadOrNozzleType.MiningShears, heaterRecipe.HeadOrNozzle);
            Assert.IsFalse(heaterRecipe.IsRadiator);

            var heaterDrawing = BrokkrGearCatalog.Build(heater);
            AssertPureNonZeroDrawing("Industrial Thermostatic Heater", heaterDrawing);
            var heaterLayers = BrokkrPathBuilder.EmitFillOnlyLayers(heaterDrawing, 64f);
            Assert.IsFalse(heaterLayers.Any(l => l.Group == BrokkrThermalGroup.RadiatorFin), "Heater must emit 0 RadiatorFin layers");

            var genericToolDrawing = BrokkrGearCatalog.Build(HardpointType.Tool, 4, 4);
            Assert.AreNotEqual(Sig(genericToolDrawing), Sig(heaterDrawing), "Heater must differ from HardpointType.Tool mining claws");

            // ThermotoggleData listed FIRST in Behaviors must never hijack Radiator or Cockpit 2x2
            var radiator = MakeGear("Radiator", HardpointType.Radiator, 2, 1, new ThermotoggleData(), new RadiatorData());
            var radRecipe = BrokkrGearCatalog.ResolveRecipe(radiator);
            Assert.IsTrue(radRecipe.IsRadiator);
            Assert.AreEqual(BrokkrChassisTopology.TwinSpineLadder, radRecipe.Chassis);
            Assert.AreNotEqual(Sig(BrokkrGearCatalog.Build(radiator)), Sig(heaterDrawing));

            var cockpit = MakeGear("Cockpit 2x2", HardpointType.ControlModule, 2, 2, new ThermotoggleData(), new CockpitData());
            var ckpRecipe = BrokkrGearCatalog.ResolveRecipe(cockpit);
            Assert.AreEqual(BrokkrChassisTopology.DiamondStealth, ckpRecipe.Chassis);
            Assert.AreEqual(BrokkrHeadOrNozzleType.CrescentDish, ckpRecipe.HeadOrNozzle);
            Assert.AreNotEqual(Sig(BrokkrGearCatalog.Build(cockpit)), Sig(heaterDrawing));
        }

        [Test]
        public void ManufacturerEraAndBrandVariantsDifferVisibly()
        {
            static string Sig(BrokkrDrawing d)
            {
                var layers = BrokkrPathBuilder.EmitFillOnlyLayers(d, 64f);
                return $"{layers.Count}:{string.Join(",", layers.Select(l => $"{(int)l.Group}:{l.CacheKey}"))}";
            }

            // All 16 Aetheria factions (ShortName + key full/curly-apostrophe aliases)
            var expectedEras = new (string name, BrokkrEra era)[]
            {
                ("Zhestokost", BrokkrEra.EarlyIndustrial),
                ("Forge", BrokkrEra.EarlyIndustrial),
                ("Orbital Forge", BrokkrEra.EarlyIndustrial),
                ("Pirates", BrokkrEra.EarlyIndustrial),
                ("DME", BrokkrEra.EarlyIndustrial),
                ("Death Monkey Explosives", BrokkrEra.EarlyIndustrial),
                ("AU", BrokkrEra.CorporateModular),
                ("Aeronautics Unlimited", BrokkrEra.CorporateModular),
                ("Lightsail", BrokkrEra.CorporateModular),
                ("Lightsail Express", BrokkrEra.CorporateModular),
                ("R&D", BrokkrEra.CorporateModular),
                ("Rossum & Douglas", BrokkrEra.CorporateModular),
                ("Aya", BrokkrEra.CorporateModular),
                ("Aya Collective", BrokkrEra.CorporateModular),
                ("Ewan Hart", BrokkrEra.CorporateModular),
                ("Ewan Hart Inc", BrokkrEra.CorporateModular),
                ("Miss Terri's", BrokkrEra.CorporateModular),
                ("Miss Terri\u2019s", BrokkrEra.CorporateModular),
                ("Miss Terri\u2019s Sugariffic Snack Company", BrokkrEra.CorporateModular),
                ("Alakrita", BrokkrEra.LateExotic),
                ("Lucent", BrokkrEra.LateExotic),
                ("Lucent Media", BrokkrEra.LateExotic),
                ("NiteLife", BrokkrEra.LateExotic),
                ("NiteLife Energy", BrokkrEra.LateExotic),
                ("Finch", BrokkrEra.LateExotic),
                ("Finch Cybernetics", BrokkrEra.LateExotic),
                ("Adrasteia", BrokkrEra.LateExotic),
                ("Megiddo", BrokkrEra.LateExotic),
            };
            foreach (var (name, era) in expectedEras)
                Assert.AreEqual(era, BrokkrGearCatalog.ResolveManufacturerEra(name), $"Mismatch for {name}");

            Assert.IsNull(BrokkrGearCatalog.ResolveManufacturerEra(null));
            Assert.IsNull(BrokkrGearCatalog.ResolveManufacturerEra(""));
            Assert.IsNull(BrokkrGearCatalog.ResolveManufacturerEra("UnknownMaker"));

            Assert.AreEqual(-1, BrokkrGearCatalog.ResolveBrandVariant("Miss Terri's"));
            Assert.AreEqual(-1, BrokkrGearCatalog.ResolveBrandVariant("Miss Terri\u2019s"));
            Assert.AreEqual(-1, BrokkrGearCatalog.ResolveBrandVariant(null));

            var lmg = MakeWeapon("Light Machine Gun", HardpointType.Ballistic, 1, 2, WeaponType.ExplosivelyPropelled, WeaponCaliber.Small, WeaponRange.Short);
            Assert.AreEqual(Sig(BrokkrGearCatalog.Build(lmg, ItemRotation.None)), Sig(BrokkrGearCatalog.Build(lmg, ItemRotation.None, (string)null)));
            string lmgForge = Sig(BrokkrGearCatalog.Build(lmg, ItemRotation.None, "Forge"));
            string lmgAu = Sig(BrokkrGearCatalog.Build(lmg, ItemRotation.None, "AU"));
            string lmgUnbranded = Sig(BrokkrGearCatalog.Build(lmg, ItemRotation.None));
            Assert.AreNotEqual(lmgForge, lmgAu);
            Assert.AreNotEqual(lmgForge, lmgUnbranded);
            Assert.AreNotEqual(lmgAu, lmgUnbranded);

            var lightLaser = MakeWeapon("Light Laser", HardpointType.Energy, 1, 2, WeaponType.Laser, WeaponCaliber.Small, WeaponRange.Short);
            string llAlakrita = Sig(BrokkrGearCatalog.Build(lightLaser, ItemRotation.None, "Alakrita"));
            string llLucent = Sig(BrokkrGearCatalog.Build(lightLaser, ItemRotation.None, "Lucent"));
            string llForge = Sig(BrokkrGearCatalog.Build(lightLaser, ItemRotation.None, "Forge"));
            string llAu = Sig(BrokkrGearCatalog.Build(lightLaser, ItemRotation.None, "AU"));
            Assert.AreEqual(4, new HashSet<string> { llAlakrita, llLucent, llForge, llAu }.Count, "Intra-era and cross-era branded Light Lasers must all differ");

            // All 12 non-None chassis topologies must differ across all 3 BrokkrEra values and pass ValidatePureNonZero
            foreach (BrokkrChassisTopology chassis in Enum.GetValues(typeof(BrokkrChassisTopology)))
            {
                if (chassis == BrokkrChassisTopology.None) continue;
                var eraSigs = new HashSet<string>();
                foreach (BrokkrEra era in Enum.GetValues(typeof(BrokkrEra)))
                {
                    var d = BrokkrGearCatalog.ComposeCustom(chassis, BrokkrCoreType.None, BrokkrHeadOrNozzleType.None, null, 2, 2, era);
                    AssertPureNonZeroDrawing($"{chassis}:{era}", d);
                    Assert.IsTrue(eraSigs.Add(Sig(d)), $"Chassis {chassis} did not differentiate era {era}");
                }
            }
        }

        [Test]
        public void NewWeaponTypesAndThrusterNozzleRotationsStayValid()
        {
            static string Sig(BrokkrDrawing d)
            {
                var layers = BrokkrPathBuilder.EmitFillOnlyLayers(d, 64f);
                return $"{layers.Count}:{string.Join(",", layers.Select(l => $"{(int)l.Group}:{l.CacheKey}"))}";
            }

            var weaponSigs = new HashSet<string>();
            foreach (WeaponType wt in Enum.GetValues(typeof(WeaponType)))
            {
                var d = BrokkrGearCatalog.Build(wt, 2, 2);
                AssertPureNonZeroDrawing($"wt:{wt}", d);
                Assert.IsTrue(weaponSigs.Add(Sig(d)), $"Duplicate WeaponType layer signature for {wt}");
            }

            var emMed = BrokkrGearCatalog.Build(WeaponType.ElectromagneticallyPropelled, 1, 2, range: WeaponRange.Medium);
            var emLong = BrokkrGearCatalog.Build(WeaponType.ElectromagneticallyPropelled, 1, 2, range: WeaponRange.Long);
            Assert.AreNotEqual(Sig(emMed), Sig(emLong), "EM Medium vs Long must differ");

            var drives = new (string name, int w, int h)[]
            {
                ("Racing Drive", 2, 1),
                ("Burn Drive", 2, 2),
                ("Rugged Drive", 2, 1),
                ("Large Drive", 2, 2),
                ("High-Thrust Drive", 2, 2),
            };
            foreach (var (name, w, h) in drives)
            {
                var data = MakeGear(name, HardpointType.Thruster, w, h, new ThrusterData());

                var rev = BrokkrGearCatalog.Build(data, ItemRotation.Reversed);
                Assert.AreEqual(w, rev.WCells, name);
                Assert.AreEqual(h, rev.HCells, name);
                AssertPureNonZeroDrawing($"{name}:Reversed", rev);
                Assert.Greater(ComputeNozzleCentroid(rev).y, rev.HCells * 0.5f, $"{name} Reversed must point DOWN (+Y_thing)");

                var none = BrokkrGearCatalog.Build(data, ItemRotation.None);
                Assert.AreEqual(w, none.WCells, name);
                Assert.AreEqual(h, none.HCells, name);
                AssertPureNonZeroDrawing($"{name}:None", none);
                Assert.Less(ComputeNozzleCentroid(none).y, none.HCells * 0.5f, $"{name} None must point UP (-Y_thing)");

                var cw = BrokkrGearCatalog.Build(data, ItemRotation.Clockwise);
                Assert.AreEqual(h, cw.WCells, name);
                Assert.AreEqual(w, cw.HCells, name);
                AssertPureNonZeroDrawing($"{name}:Clockwise", cw);
                Assert.Greater(ComputeNozzleCentroid(cw).x, cw.WCells * 0.5f, $"{name} Clockwise must point RIGHT (+X_thing)");

                var ccw = BrokkrGearCatalog.Build(data, ItemRotation.CounterClockwise);
                Assert.AreEqual(h, ccw.WCells, name);
                Assert.AreEqual(w, ccw.HCells, name);
                AssertPureNonZeroDrawing($"{name}:CounterClockwise", ccw);
                Assert.Less(ComputeNozzleCentroid(ccw).x, ccw.WCells * 0.5f, $"{name} CounterClockwise must point LEFT (-X_thing)");
            }
        }

        [Test]
        public void HudOwnShipThreadsBrandWhileTargetNeverReadsEnemyMaker()
        {
            var hudCtrlType = Type.GetType("Aetheria.UI.HUD.ThingHudSchematicController, Assembly-CSharp");
            Assert.IsNotNull(hudCtrlType, "Expected ThingHudSchematicController in Assembly-CSharp");
            var buildDocMethod = hudCtrlType.GetMethod("BuildDocument", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(buildDocMethod);

            using var fixture = new SimFixture();
            var forge = fixture.UpsertFaction("Orbital Forge", "Forge");
            var au = fixture.UpsertFaction("Aeronautics Unlimited", "AU");

            var playerForge = fixture.BuildShip(withRadiator: false, withReactor: true, withWeapon: true, weaponMaker: forge);
            var playerAu = fixture.BuildShip(withRadiator: false, withReactor: true, withWeapon: true, weaponMaker: au);

            var ownListForge = playerForge.Equipment.Select((e, i) => (e, new GearTokenGroup($"own.{i}"))).ToList();
            var ownListAu = playerAu.Equipment.Select((e, i) => (e, new GearTokenGroup($"own.{i}"))).ToList();

            var docOwnForge = (SurfaceDocument)buildDocMethod.Invoke(null, new object[] { 1L, playerForge, ownListForge, null, null, null });
            var docOwnAu = (SurfaceDocument)buildDocMethod.Invoke(null, new object[] { 2L, playerAu, ownListAu, null, null, null });

            var ownKeysForge = CollectPathNodes(docOwnForge.Root)
                .Where(p => p.Common.Id != null && p.Common.Id.StartsWith("own-g", StringComparison.Ordinal))
                .Select(p => p.CacheKey)
                .ToArray();
            var ownKeysAu = CollectPathNodes(docOwnAu.Root)
                .Where(p => p.Common.Id != null && p.Common.Id.StartsWith("own-g", StringComparison.Ordinal))
                .Select(p => p.CacheKey)
                .ToArray();
            Assert.IsFalse(ownKeysForge.SequenceEqual(ownKeysAu), "Own-ship LMG attributed to Forge vs AU must emit distinct CacheKeys");

            // Enemy targets with identical revealed design attributed to Forge vs AU must emit identical unbranded CacheKeys
            var enemyForge = fixture.BuildShip(withRadiator: false, withReactor: true, withWeapon: true, weaponMaker: forge);
            var enemyAu = fixture.BuildShip(withRadiator: false, withReactor: true, withWeapon: true, weaponMaker: au);
            enemyForge.Position = float3(20f, 0f, 0f);
            enemyAu.Position = float3(30f, 0f, 0f);

            var recordReveal = typeof(Entity).GetMethod("RecordReveal", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsNotNull(recordReveal);

            playerForge.EntityInfoGathered[enemyForge] = 100f;
            var wpnForge = enemyForge.Equipment.First(e => e.Behaviors.Any(b => b is Weapon));
            recordReveal.Invoke(playerForge, new object[] { enemyForge, wpnForge, RevealKind.Emission, Spectrum.Zero, wpnForge.Data });
            var tgtListForge = playerForge.SchematicRows(enemyForge).Select((r, i) => (r, new GearTokenGroup($"tgt.{i}"))).ToList();

            playerForge.EntityInfoGathered[enemyAu] = 100f;
            var wpnAu = enemyAu.Equipment.First(e => e.Behaviors.Any(b => b is Weapon));
            recordReveal.Invoke(playerForge, new object[] { enemyAu, wpnAu, RevealKind.Emission, Spectrum.Zero, wpnAu.Data });
            var tgtListAu = playerForge.SchematicRows(enemyAu).Select((r, i) => (r, new GearTokenGroup($"tgt.{i}"))).ToList();

            var docTgtForge = (SurfaceDocument)buildDocMethod.Invoke(null, new object[] { 3L, playerForge, ownListForge, enemyForge, tgtListForge, null });
            var docTgtAu = (SurfaceDocument)buildDocMethod.Invoke(null, new object[] { 4L, playerForge, ownListForge, enemyAu, tgtListAu, null });

            var tgtKeysForge = CollectPathNodes(docTgtForge.Root)
                .Where(p => p.Common.Id != null && p.Common.Id.StartsWith("tgt-g", StringComparison.Ordinal))
                .Select(p => p.CacheKey)
                .ToArray();
            var tgtKeysAu = CollectPathNodes(docTgtAu.Root)
                .Where(p => p.Common.Id != null && p.Common.Id.StartsWith("tgt-g", StringComparison.Ordinal))
                .Select(p => p.CacheKey)
                .ToArray();
            Assert.Greater(tgtKeysForge.Length, 0);
            Assert.IsTrue(tgtKeysForge.SequenceEqual(tgtKeysAu), "Target panel must stay unbranded regardless of enemy lot manufacturer");

            var unbrandedWeaponKeys = BrokkrPathBuilder.EmitFillOnlyLayers(BrokkrGearCatalog.Build(wpnForge.Data, ItemRotation.None), 64f)
                .Select(l => (long?)l.CacheKey)
                .ToArray();
            foreach (var k in unbrandedWeaponKeys)
                Assert.Contains(k, tgtKeysForge, "Target weapon CacheKeys must match unbranded Build(row.Claimed, ItemRotation.None)");
        }

        private static GearData MakeGear(string name, HardpointType hp, int w, int h, params BehaviorData[] behaviors)
        {
            var gd = new GearData
            {
                Name = name,
                Hardpoint = hp,
                Shape = MakeSolidShape(w, h),
            };
            foreach (var b in behaviors)
                gd.Behaviors.Add(b);
            return gd;
        }

        private static WeaponItemData MakeWeapon(
            string name,
            HardpointType hp,
            int w,
            int h,
            WeaponType wt,
            WeaponCaliber caliber,
            WeaponRange range,
            WeaponFireType fireTypes = WeaponFireType.None,
            WeaponModifiers modifiers = WeaponModifiers.None) => new WeaponItemData
        {
            Name = name,
            Hardpoint = hp,
            Shape = MakeSolidShape(w, h),
            WeaponType = wt,
            WeaponCaliber = caliber,
            WeaponRange = range,
            WeaponFireTypes = fireTypes,
            WeaponModifiers = modifiers,
        };

        private static void AssertPureNonZeroDrawing(string name, BrokkrDrawing d)
        {
            var layers = BrokkrPathBuilder.EmitFillOnlyLayers(d, 64f);
            Assert.GreaterOrEqual(layers.Count, 1, $"Expected >=1 layer for {name}");
            for (int i = 0; i < layers.Count; i++)
            {
                bool ok = BrokkrPathBuilder.ValidatePureNonZero(layers[i].Ops, out int subs, out int cwOuters, out _, out string err);
                Assert.IsTrue(ok, $"{name} layer {i} failed pure nonzero check: {err}");
                Assert.GreaterOrEqual(subs, 1, $"{name} layer {i} has no subpaths");
                Assert.GreaterOrEqual(cwOuters, 1, $"{name} layer {i} missing CW outer contour");
            }
        }

        [Test]
        public void ArpgSceneCachesKryptonFontBytes()
        {
            string scenePath = Path.Combine(Application.dataPath, "Scenes", "ARPG.unity");
            string cachedLine = File.ReadLines(scenePath).FirstOrDefault(l => l.StartsWith("  _cachedFontBytes:"));
            Assert.IsNotNull(cachedLine, "Missing _cachedFontBytes in ARPG.unity");
            string hex = cachedLine.Substring("  _cachedFontBytes:".Length).Trim();
            Assert.AreEqual(LoadKryptonBytes().Length * 2, hex.Length, "_cachedFontBytes must embed full Krypton.ttf for standalone builds");
        }

        private static bool ContainsTextSubstring(Node root, string substr)
        {
            bool found = false;
            WalkNodes(root, n =>
            {
                if (n is TextNode t && t.Content is TextLiteral lit && lit.Value != null && lit.Value.Contains(substr))
                    found = true;
            });
            return found;
        }

        private static void AssertRgbaEqual(Rgba expected, Rgba actual, string message = null)
        {
            Assert.IsNotNull(expected, message);
            Assert.IsNotNull(actual, message);
            Assert.AreEqual((expected.R, expected.G, expected.B, expected.A), (actual.R, actual.G, actual.B, actual.A), message);
        }

        private static void AssertRgbaNotEqual(Rgba unexpected, Rgba actual, string message = null)
        {
            Assert.IsNotNull(unexpected, message);
            Assert.IsNotNull(actual, message);
            Assert.AreNotEqual((unexpected.R, unexpected.G, unexpected.B, unexpected.A), (actual.R, actual.G, actual.B, actual.A), message);
        }

        private static Shape MakeSolidShape(int w, int h)
        {
            var s = new Shape(w, h);
            foreach (var c in s.AllCoordinates) s[c] = true;
            return s;
        }

        private static (float minX, float minY, float maxX, float maxY) ComputeBounds(BrokkrDrawing d)
        {
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var sh in d.Shapes)
            {
                foreach (var (pts, _) in BrokkrPathBuilder.FlattenSubpaths(sh.Ops, 8))
                {
                    foreach (var p in pts)
                    {
                        if (p.X < minX) minX = p.X;
                        if (p.Y < minY) minY = p.Y;
                        if (p.X > maxX) maxX = p.X;
                        if (p.Y > maxY) maxY = p.Y;
                    }
                }
            }
            return (minX, minY, maxX, maxY);
        }

        private static (float x, float y) ComputeNozzleCentroid(BrokkrDrawing d)
        {
            // Nozzle bell lip is the widest shape in the exhaust direction; inspect shapes containing a CubicTo (nozzle bell)
            // or fall back to the tail shapes (Aerospike louver vents/trapezoid emitted at the exhaust end).
            double sumX = 0, sumY = 0;
            int count = 0;
            foreach (var sh in d.Shapes)
            {
                bool hasCubic = sh.Ops.Any(o => o is PathCubicTo);
                bool isRing = sh.Ops.Count(o => o is PathCubicTo) == 4 || sh.Ops.Count(o => o is PathCubicTo) == 8;
                if (!hasCubic || isRing) continue;
                foreach (var (pts, _) in BrokkrPathBuilder.FlattenSubpaths(sh.Ops, 8))
                {
                    foreach (var p in pts) { sumX += p.X; sumY += p.Y; count++; }
                }
            }
            if (count == 0 && d.Shapes.Count >= 2)
            {
                for (int si = d.Shapes.Count - 2; si < d.Shapes.Count; si++)
                {
                    foreach (var (pts, _) in BrokkrPathBuilder.FlattenSubpaths(d.Shapes[si].Ops, 8))
                    {
                        foreach (var p in pts) { sumX += p.X; sumY += p.Y; count++; }
                    }
                }
            }
            Assert.Greater(count, 0, "Expected nozzle bell curve points");
            return ((float)(sumX / count), (float)(sumY / count));
        }

        private static List<PathNode> CollectPathNodes(Node root)
        {
            var list = new List<PathNode>();
            WalkNodes(root, n => { if (n is PathNode p) list.Add(p); });
            return list;
        }

        private static bool ContainsNodeId(Node root, string id)
        {
            bool found = false;
            WalkNodes(root, n =>
            {
                string nid = n switch
                {
                    BoxNode b => b.Common.Id,
                    TextNode t => t.Common.Id,
                    PathNode p => p.Common.Id,
                    _ => null,
                };
                if (nid == id) found = true;
            });
            return found;
        }

        private static void WalkNodes(Node node, Action<Node> visit)
        {
            if (node == null) return;
            visit(node);
            if (node is BoxNode b)
            {
                for (int i = 0; i < b.Children.Length; i++)
                    WalkNodes(b.Children[i], visit);
            }
        }

        private static void SetPowerSupply(EquippedItem item, float value)
        {
            var prop = typeof(EquippedItem).GetProperty(nameof(EquippedItem.PowerSupply), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            prop.SetValue(item, value);
        }

        private sealed class SimFixture : IDisposable
        {
            private readonly string _dir;
            private readonly CultCache _cache;
            private readonly ItemManager _items;
            private readonly Zone _zone;

            public SimFixture()
            {
                _dir = Path.Combine(Path.GetTempPath(), "aeth-brokkr-test-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_dir);
                _cache = AetheriaStores.Open(Path.Combine(_dir, "Aetheria.cc"), catalogWritable: true);
                _cache.Upsert(new VerseGrammar { Revision = 1 });

                var hullShape = MakeSolidShape(5, 5);
                var hull = new HullData
                {
                    Name = "TestHull",
                    HullType = HullType.Ship,
                    Shape = hullShape,
                    Durability = 100f,
                    Mass = 1000f,
                    MinimumTemperature = 0f,
                    MaximumTemperature = 3000f,
                    OptimalTemperature = 300f,
                    PlateauWidth = 400f,
                    Hardpoints =
                    {
                        new HardpointData { Position = new int2(1, 1), Type = HardpointType.Reactor },
                        new HardpointData { Position = new int2(2, 1), Type = HardpointType.Radiator },
                        new HardpointData { Position = new int2(3, 1), Type = HardpointType.Ballistic },
                    },
                };
                _cache.Upsert(hull);

                _cache.Upsert(new GearData
                {
                    Name = "TestReactor",
                    Hardpoint = HardpointType.Reactor,
                    Shape = MakeSolidShape(1, 1),
                    Durability = 10f,
                    MinimumTemperature = 0f,
                    MaximumTemperature = 3000f,
                    OptimalTemperature = 300f,
                    PlateauWidth = 400f,
                    Behaviors =
                    {
                        new ReactorData
                        {
                            Charge = new PerformanceStat { Min = 200f, Max = 200f },
                            Efficiency = new PerformanceStat { Min = 1f, Max = 1f },
                            OverloadEfficiency = new PerformanceStat { Min = 1f, Max = 1f },
                            ThrottlingFactor = new PerformanceStat { Min = 2f, Max = 2f },
                        },
                    },
                });

                _cache.Upsert(new GearData
                {
                    Name = "TestRadiator",
                    Hardpoint = HardpointType.Radiator,
                    Shape = MakeSolidShape(1, 1),
                    Durability = 10f,
                    MinimumTemperature = 0f,
                    MaximumTemperature = 3000f,
                    OptimalTemperature = 300f,
                    PlateauWidth = 400f,
                    Behaviors =
                    {
                        new RadiatorData
                        {
                            Emissivity = new PerformanceStat { Min = 0f, Max = 0f },
                            PumpedHeat = new PerformanceStat { Min = 2f, Max = 2f },
                            WasteHeat = new PerformanceStat { Min = 0.4f, Max = 0.4f },
                            EnergyUsage = new PerformanceStat { Min = 1f, Max = 1f },
                            ThermalMass = new PerformanceStat { Min = 1f, Max = 1f },
                            TemperatureFloor = 0f,
                        },
                    },
                });

                _cache.Upsert(new WeaponItemData
                {
                    Name = "TestAutocannon",
                    Hardpoint = HardpointType.Ballistic,
                    WeaponType = WeaponType.ExplosivelyPropelled,
                    WeaponCaliber = WeaponCaliber.Medium,
                    WeaponRange = WeaponRange.Medium,
                    Shape = MakeSolidShape(1, 1),
                    Durability = 10f,
                    MinimumTemperature = 0f,
                    MaximumTemperature = 3000f,
                    OptimalTemperature = 300f,
                    PlateauWidth = 400f,
                    Behaviors =
                    {
                        new InstantWeaponData
                        {
                            Damage = new PerformanceStat { Min = 10f, Max = 10f },
                            Range = new PerformanceStat { Min = 150f, Max = 150f },
                            Energy = new PerformanceStat { Min = 1f, Max = 1f },
                            Heat = new PerformanceStat { Min = 1f, Max = 1f },
                            Spread = new PerformanceStat { Min = 0.01f, Max = 0.01f },
                            Velocity = new PerformanceStat { Min = 100f, Max = 100f },
                            ReloadTime = 1f,
                        },
                    },
                });

                _cache.FlushAsync().Wait();
                var settings = new GameplaySettings
                {
                    HeatRadiationExponent = 1f,
                    HeatRadiationMultiplier = 0.001f,
                    HeatConductionMultiplier = 0.1f,
                    TargetGearInfoThreshold = 50f,
                    TargetDetectionInfoThreshold = 10f,
                    BearingMemory = 10f,
                };
                _items = new ItemManager(1u, _cache, new ProvenanceLedger(), settings, _ => { });
                _zone = new Zone(_items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TestZone" }, null);
            }

            public Faction UpsertFaction(string name, string shortName)
            {
                var faction = new Faction { Name = name, ShortName = shortName };
                _cache.Upsert(faction);
                _cache.FlushAsync().Wait();
                return faction;
            }

            public Ship BuildShip(bool withRadiator, bool withReactor, bool withWeapon = false, Faction weaponMaker = null)
            {
                var hullData = _cache.GetByName<HullData>("TestHull");
                var hull = Mint(hullData);
                var ship = new Ship(_items, _zone, hull, new EntitySettings()) { Name = "TestShip" };
                for (int x = 0; x < 5; x++)
                for (int y = 0; y < 5; y++)
                    ship.Temperature[x, y] = 300f;

                if (withReactor)
                    Assert.IsTrue(ship.TryEquip(Mint(_cache.GetByName<GearData>("TestReactor")), new int2(1, 1)));
                if (withRadiator)
                    Assert.IsTrue(ship.TryEquip(Mint(_cache.GetByName<GearData>("TestRadiator")), new int2(2, 1)));
                if (withWeapon)
                    Assert.IsTrue(ship.TryEquip(Mint(_cache.GetByName<WeaponItemData>("TestAutocannon"), weaponMaker), new int2(3, 1)));

                _zone.Admit(ship, piloted: false);
                ship.Activate();
                return ship;
            }

            private EquippableItem Mint(EquippableItemData design, Faction maker = null) => new EquippableItem
            {
                Data = _cache.RefOf<ItemData>(design),
                Durability = design.Durability,
                Lot = _items.Lots.Add(new Lot
                {
                    Design = _cache.RefOf<ItemData>(design),
                    Origin = maker != null ? new Attributed { Faction = _cache.RefOf(maker) } : new Attributed(),
                    Quality = 0.5f,
                    Roles = new List<RoleFill>(),
                }),
            };

            public void Dispose()
            {
                _cache?.Dispose();
                try { Directory.Delete(_dir, recursive: true); } catch { }
            }
        }
    }
}
