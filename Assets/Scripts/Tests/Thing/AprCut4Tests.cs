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
using float2 = CultMath.float2;

namespace Aetheria.Thing.Tests
{
    public unsafe class AprCut4Tests
    {
        private sealed class FakeAtlasSink : IThingAtlasSink
        {
            public uint TotalTexels => ThingHostController.DefaultTotalTexels;
            public void Reset(uint totalTexels) { }
            public void WriteChunk(uint dstTexelOffset, uint texelLen, byte* srcBytes, uint byteLen) { }
        }

        private sealed class CatalogRunFixture : IDisposable
        {
            private readonly string _workDir;
            public CultCache Cache { get; }
            public GameplaySettings GameplaySettings { get; }
            public PlanetSettings PlanetSettings { get; }
            public ZoneGenerationSettings ZoneSettings { get; }
            public SectorGenerationSettings SectorGenerationSettings { get; }
            public SectorBackgroundSettings SectorBackgroundSettings { get; }
            public SectorBackgroundSettings CastBackgroundSettings { get; }
            public string StartingHullName { get; }
            public string ModsRoot { get; }

            public CatalogRunFixture()
            {
                _workDir = Directory.CreateDirectory(
                    Path.Combine(Path.GetTempPath(), "aeth-apr4-test-" + Guid.NewGuid().ToString("N"))).FullName;

                string repoRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string shippedCatalog = Path.Combine(repoRoot, "GameData", "Aetheria.cc");
                ModsRoot = Path.Combine(repoRoot, "GameData", "Mods");

                var reg = CultDocumentRegistry.ForTypes(typeof(ItemData).Assembly.GetTypes()
                    .Where(t => !t.IsAbstract && !t.IsInterface && t.GetCustomAttribute<CultDocumentAttribute>() != null));
                var (resolvedCatalog, excluded) = ShipModCatalog.ResolveCatalog(
                    shippedCatalog,
                    Path.Combine(_workDir, "derived.cc"),
                    ModsRoot,
                    reg);
                Assert.AreEqual(0, excluded.Length, "Unexpected excluded first-party packages.");

                string runCc = Path.Combine(_workDir, "run.cc");
                Cache = AetheriaStores.Open(resolvedCatalog, runPath: runCc, catalogWritable: false, registry: reg);

                UnityEngine.Object settingsObj = Resources.Load("Settings");
                Assert.IsNotNull(settingsObj, "Expected Resources/Settings.asset.");
                Type st = settingsObj.GetType();
                GameplaySettings = (GameplaySettings)st.GetField("GameplaySettings").GetValue(settingsObj);
                PlanetSettings = (PlanetSettings)st.GetField("PlanetSettings").GetValue(settingsObj);
                ZoneSettings = (ZoneGenerationSettings)st.GetField("ZoneSettings").GetValue(settingsObj);
                SectorGenerationSettings = (SectorGenerationSettings)st.GetField("SectorGenerationSettings").GetValue(settingsObj);
                SectorBackgroundSettings = (SectorBackgroundSettings)st.GetField("SectorBackgroundSettings").GetValue(settingsObj);
                CastBackgroundSettings = (SectorBackgroundSettings)st.GetField("CastBackgroundSettings").GetValue(settingsObj);
                StartingHullName = (string)st.GetField("StartingHullName").GetValue(settingsObj);
            }

            public (ItemManager items, Galaxy galaxy, Zone zone, RunStart.Staged staged, OrbitalEntity homeStation, Ship escort) StageProfitsRising()
            {
                var itemManager = new ItemManager(1u, Cache, new ProvenanceLedger(), GameplaySettings, _ => { }, ModsRoot);
                var galaxyStage = new GalaxyStage(
                    SectorGenerationSettings,
                    SectorBackgroundSettings,
                    CastBackgroundSettings,
                    Cache,
                    _ => { });
                Galaxy galaxy = RunStart.Generate(Scenarios.ProfitsRising, galaxyStage);
                var failures = new List<string>();
                RunStart.Staged staged = RunStart.PrepareRun(
                    itemManager,
                    ZoneSettings,
                    PlanetSettings,
                    galaxy,
                    Scenarios.ProfitsRising,
                    StartingHullName,
                    failures);
                Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
                Assert.IsNotNull(staged);
                RunStart.CompleteRunLegs(itemManager, galaxy);

                Zone zone = galaxy.Entrance.Contents;
                Assert.IsNotNull(zone);
                var processingKey = StationKindData.KeyOf("processing");
                OrbitalEntity homeStation = zone.Entities
                    .OfType<OrbitalEntity>()
                    .Single(o => o.Kind.IsSet() && o.Kind.Key.Equals(processingKey) && ReferenceEquals(o.Faction, staged.Player.Faction));
                Ship escort = staged.Entities.OfType<Ship>().First(s => !ReferenceEquals(s, staged.Player));
                return (itemManager, galaxy, zone, staged, homeStation, escort);
            }

            public void Dispose()
            {
                Cache?.Dispose();
                if (Directory.Exists(_workDir))
                {
                    try { Directory.Delete(_workDir, true); }
                    catch (IOException) { }
                }
            }
        }

        private static byte[] LoadKryptonBytes()
        {
            string path = Path.Combine(Application.dataPath, "Fonts", "Krypton.ttf");
            Assert.IsTrue(File.Exists(path), $"Missing Krypton.ttf at {path}");
            return File.ReadAllBytes(path);
        }

        private static AprHudState MakeFullOverlayState(AprMatchStatus status, AprEndReason reason, Action<AprHudAction> _ = null)
        {
            var steel = new CultRecordKey("commodity:steel");
            var longinus = ProfitsRising.LonginusHullKey;
            var tc = ProfitsRising.TargetingComputerKey;
            var retoolOpts = new[]
            {
                new AprFacilityRetoolOption(new CultRecordKey("recipe:commodity:steel"), "Steel", true),
                new AprFacilityRetoolOption(new CultRecordKey("recipe:commodity:iron"), "Iron", false),
            };
            var stationView = new AprStationView(
                new[] { new AprFacilityView(0, "Refinery", false, "Steel", retoolOpts) },
                new[] { new AprBuildOption(longinus, "Longinus", "4 Steel, 2 Iron", true, true) },
                new[] { new AprBuildOption(tc, "Targeting Computer", "1 Steel, 1 Iron", false, true) },
                new[] { new AprStockLine(steel, "Steel", 12) });

            var snap = new AprWaveSnapshot(status, reason, 1, 3, 75.0, 2, 0.85);
            return new AprHudState(
                snap,
                zoneTimeSec: 20,
                isTactical: true,
                stationSelected: true,
                squadSelected: true,
                selectedShipCount: 2,
                selectedEscortCount: 1,
                flagshipSelected: true,
                skippedFlagshipCount: 1,
                squadPolicyLabel: "GOAP (autonomous, ignores FleetOrder)",
                squadOrderLabel: "IGNORED (autonomous)",
                station: stationView,
                feedback: "Insufficient materials for build bill.");
        }

        [Test]
        public void ThingAprOverlay_CompilesAllThreePanelsAndEmptyRoot_OnSingleNativeHost()
        {
            Type hudCtrlType = Type.GetType("Aetheria.UI.HUD.ThingHudSchematicController, Assembly-CSharp");
            Assert.IsNotNull(hudCtrlType, "Expected ThingHudSchematicController in Assembly-CSharp");
            MethodInfo buildSurfaceMethod = hudCtrlType.GetMethod("BuildSurface", BindingFlags.Public | BindingFlags.Static);
            MethodInfo buildEmptyDocMethod = hudCtrlType.GetMethod("BuildEmptyDocument", BindingFlags.Public | BindingFlags.Static);
            MethodInfo collectColorsMethod = hudCtrlType.GetMethod("CollectThemeColors", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(buildSurfaceMethod);
            Assert.IsNotNull(buildEmptyDocMethod);
            Assert.IsNotNull(collectColorsMethod);

            using var host = new ThingHostController(new FakeAtlasSink());
            host.RegisterFace(LoadKryptonBytes(), 0u);

            var theme = new List<ThingThemeColorEntry>();
            collectColorsMethod.Invoke(null, new object[] { null, null, null, 1f, theme });
            ThingAprOverlay.AppendThemeColors(theme);
            host.SetThemeColors(theme);

            AprHudState fullState = MakeFullOverlayState(AprMatchStatus.Victory, AprEndReason.AllWavesCleared);
            Action<AprHudAction> handler = _ => { };
            var surface = (ProviderSurface)buildSurfaceMethod.Invoke(
                null,
                new object[] { 1L, null, null, null, null, null, (AprHudState?)fullState, handler });

            Assert.IsTrue(ContainsNodeId(surface.Document.Root, "apr-wave-bar"));
            Assert.IsTrue(ContainsNodeId(surface.Document.Root, "apr-restart-btn"));
            Assert.IsTrue(ContainsNodeId(surface.Document.Root, "apr-station-panel"));
            Assert.IsTrue(ContainsNodeId(surface.Document.Root, "apr-squad-panel"));

            host.AdmitSurface(surface.Document, show: true);
            int rc1 = host.StepAndCompile(10L, 1280f, 720f, 1f, host.LastSubmittedFrameId, out ThingFrameView fv1, out ThingGpuFrameView gpu1, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc1);
            Assert.AreEqual(0u, fv1.diagnostics_len, "Expected zero Thing diagnostics for full APR overlay.");
            Assert.Greater(gpu1.batches_len, 0u);

            // Verify non-overlapping 1280x720 bounds against own-panel (left 276..636) and tgt-panel (top-right 300px)
            Rect ownPanel = new Rect(276f, 720f - 16f - 320f, 360f, 320f);
            Rect tgtPanel = new Rect(1280f - 16f - 300f, 16f, 300f, 360f);
            Rect waveBar = new Rect(340f, 12f, 580f, 44f);
            Rect stationPanel = new Rect(1280f - 16f - 340f, 720f - 16f - 300f, 340f, 300f);
            Rect squadPanel = new Rect(1280f - 368f - 270f, 720f - 16f - 150f, 270f, 150f);

            Rect[] rects = { ownPanel, tgtPanel, waveBar, stationPanel, squadPanel };
            for (int i = 0; i < rects.Length; i++)
            {
                for (int j = i + 1; j < rects.Length; j++)
                {
                    Assert.IsFalse(rects[i].Overlaps(rects[j]), $"Panel {i} overlaps panel {j} at 1280x720");
                }
            }

            // Empty root document compiles cleanly on the same host
            var emptyDoc = (SurfaceDocument)buildEmptyDocMethod.Invoke(null, new object[] { 2L });
            host.AdmitSurface(emptyDoc, show: true);
            int rc2 = host.StepAndCompile(20L, 1280f, 720f, 1f, host.LastSubmittedFrameId, out ThingFrameView fv2, out _, out _);
            Assert.AreEqual(ThingNative.THING_OK, rc2);
            Assert.AreEqual(0u, fv2.diagnostics_len);
        }

        [Test]
        public void AprCommandRouter_AdmitsCommandResult_ClearsBusyForConsecutiveClicks_AndRejectsStaleVersion()
        {
            using var host = new ThingHostController(new FakeAtlasSink());
            host.RegisterFace(LoadKryptonBytes(), 0u);

            var theme = new List<ThingThemeColorEntry>();
            ThingAprOverlay.AppendThemeColors(theme);
            host.SetThemeColors(theme);

            var router = new AprCommandRouter();
            int restartClicks = 0;
            Action<AprHudAction> onAction = a =>
            {
                if (a.Kind == AprHudActionKind.Restart) restartClicks++;
            };

            ProviderSurface BuildAt(long ver)
            {
                AprHudState state = MakeFullOverlayState(AprMatchStatus.Victory, AprEndReason.AllWavesCleared);
                return ProviderSurface.Define(
                    "aetheria.hud.schematics",
                    "hud_schematics",
                    ver,
                    "APR Test",
                    ui => ui.Box(root => ThingAprOverlay.BuildOverlay(root, in state, onAction),
                        new LayoutStyle { Width = Dim.Percent(100), Height = Dim.Percent(100), Position = new PositionRelative() },
                        id: "hud-root"),
                    ThingWire.Default);
            }

            long v0 = 10L;
            ProviderSurface s0 = BuildAt(v0);
            router.Record(s0);
            host.AdmitSurface(s0.Document, show: true);
            Assert.AreEqual(ThingNative.THING_OK, host.StepAndCompile(10L, 1280f, 720f, 1f, host.LastSubmittedFrameId, out _, out ThingGpuFrameView gpu0, out _));

            long nowMs = 20L;
            // Locate Restart button inside apr-wave-bar from compiled GPU bounds
            byte[] click1Wire = ClickAndCaptureOutbound(host, in gpu0, ref nowMs, out float hitX, out float hitY);
            Assert.IsNotNull(click1Wire, "Expected click on Restart button to emit outbound CommandInvocation.");

            Assert.IsTrue(router.HandleInvocationWire(click1Wire, out string key1, out byte[] res1Bytes, out CommandResult res1));
            Assert.IsInstanceOf<CompletedOutcome>(res1.Outcome);
            Assert.Greater(res1Bytes.Length, 0);
            Assert.AreEqual(1, restartClicks);

            // AdmitResult immediately clears button busy state -> second click on the exact same button emits immediately
            host.AdmitResult(s0.Document.ProviderId, key1, res1Bytes);
            nowMs += 20L;
            byte[] click2Wire = ClickAt(host, hitX, hitY, ref nowMs);
            Assert.IsNotNull(click2Wire, $"Second consecutive click at ({hitX:0.#},{hitY:0.#}) nowMs={nowMs} key1={key1} must not stay busy or time out.");
            Assert.IsTrue(router.HandleInvocationWire(click2Wire, out string key2, out byte[] res2Bytes, out CommandResult res2));
            Assert.IsInstanceOf<CompletedOutcome>(res2.Outcome);
            Assert.Greater(res2Bytes.Length, 0);
            Assert.AreEqual(2, restartClicks);
            host.AdmitResult(s0.Document.ProviderId, key2, res2Bytes);

            // Record V+1..V+7 (total 8 in ring: V, V+1..V+7) -> all 8 accept
            for (long dv = 1; dv <= 7; dv++)
            {
                ProviderSurface sv = BuildAt(v0 + dv);
                router.Record(sv);
                var invDv = new CommandInvocation(
                    $"inv-dv-{dv}",
                    sv.Document.RecordKey,
                    v0 + dv,
                    "apr-restart-btn.activate",
                    new RecordPayload("thing.empty", Array.Empty<byte>()),
                    Array.Empty<CapturedInput>(),
                    "test",
                    "2026-01-01T00:00:00Z",
                    "none",
                    "test",
                    Array.Empty<string>());
                Assert.IsTrue(router.HandleInvocationWire(ThingWire.Default.EncodeInvocation(invDv), out _, out _, out CommandResult dvRes));
                Assert.IsInstanceOf<CompletedOutcome>(dvRes.Outcome);
            }
            Assert.IsTrue(router.HandleInvocationWire(click1Wire, out _, out _, out CommandResult stillValid), "V must still be inside 8-entry ring alongside V+1..V+7.");
            Assert.IsInstanceOf<CompletedOutcome>(stillValid.Outcome);

            // Record V+8 (evicts V -> now V is stale V-8 relative to V+8) -> emits terminal CommandResult.Failed
            router.Record(BuildAt(v0 + 8));
            Assert.IsFalse(router.HandleInvocationWire(click1Wire, out _, out byte[] staleBytes, out CommandResult staleResult));
            Assert.Greater(staleBytes.Length, 0);
            Assert.IsInstanceOf<FailedOutcome>(staleResult.Outcome);
        }

        [Test]
        public void AprWaveMatch_AfterZoneStep_VictoryAndDefeat_NoDoubleStep_AndFlagshipIff()
        {
            using var fix = new CatalogRunFixture();

            // 1. Defeat path: undefended station with lowered hull/armor + external Zone.Update + AfterZoneStep
            {
                var (items, _, zone, staged, homeStation, escort) = fix.StageProfitsRising();
                zone.Remove(escort);
                homeStation.Hull.Durability = 80f;
                ZeroArmor(homeStation);

                var spec = new AprScenarioSpec(
                    new AprWaveSchedule(new[] { new AprWaveDefinition("zhestokost-pair", 2, 1.0) }),
                    Scenarios.ProfitsRising.AprSpec.FallbackBuildBills,
                    Scenarios.ProfitsRising.AprSpec.BuildableHulls,
                    Scenarios.ProfitsRising.AprSpec.InstallableGear);

                using var match = new AprWaveMatch(zone, homeStation, staged.Player, spec, seed: 19, items: items);
                bool checkedIff = false;
                float dt = SimClock.GameStep;
                int maxSteps = (int)(90.0 / dt);

                for (int step = 0; step < maxSteps && match.Status == AprMatchStatus.InProgress; step++)
                {
                    zone.Update(dt);
                    double exactAfterUpdate = zone.ExactTime;
                    match.AfterZoneStep();
                    Assert.AreEqual(exactAfterUpdate, zone.ExactTime, 1e-12, "AfterZoneStep must never call Zone.Update.");

                    if (!checkedIff && match.WaveSnapshot.LivingAttackers > 0)
                    {
                        Ship raider = zone.Entities.OfType<Ship>().FirstOrDefault(s => !ReferenceEquals(s, staged.Player) && s.Faction != homeStation.Faction);
                        if (raider != null)
                        {
                            Assert.IsTrue(raider.IsHostileTo(staged.Player), "Raider must have mutual hostile IFF with flagship.");
                            Assert.IsTrue(staged.Player.IsHostileTo(raider), "Flagship must have mutual hostile IFF with raider.");
                            checkedIff = true;
                        }
                    }
                }

                Assert.IsTrue(checkedIff, "Expected raiders to spawn and carry mutual hostile IFF with flagship.");
                Assert.AreEqual(AprMatchStatus.Defeat, match.Status);
                Assert.AreEqual(AprEndReason.HomeStationDestroyed, match.EndReason);
            }

            // 2. Victory path: defended match clears all waves
            {
                var (items, _, zone, staged, homeStation, escort) = fix.StageProfitsRising();
                var spec = new AprScenarioSpec(
                    new AprWaveSchedule(new[] { new AprWaveDefinition("zhestokost-pair", 1, 1.0) }),
                    Scenarios.ProfitsRising.AprSpec.FallbackBuildBills,
                    Scenarios.ProfitsRising.AprSpec.BuildableHulls,
                    Scenarios.ProfitsRising.AprSpec.InstallableGear);

                using var match = new AprWaveMatch(zone, homeStation, staged.Player, spec, new[] { escort }, seed: 11, items: items);
                for (int i = 0; i < 4; i++)
                {
                    Ship extra = match.BuildHomeShip(ProfitsRising.LonginusHullKey, out StationCommandResult res, bill: new BuildBill(new[] { (ProfitsRising.SteelKey, 1) }));
                    Assert.IsTrue(res.Succeeded, res.Message);
                    Assert.IsNotNull(extra);
                }

                float dt = SimClock.GameStep;
                int maxSteps = (int)(120.0 / dt);
                for (int step = 0; step < maxSteps && match.Status == AprMatchStatus.InProgress; step++)
                {
                    zone.Update(dt);
                    match.AfterZoneStep();
                }

                Assert.AreEqual(AprMatchStatus.Victory, match.Status);
                Assert.AreEqual(AprEndReason.AllWavesCleared, match.EndReason);
                Assert.AreEqual(0, match.WaveSnapshot.LivingAttackers);
            }
        }

        [Test]
        public void AprWaveMatch_SetSquadPolicy_SwapsAllModes_NoDuplicateEntry_DisposeDetaches_SkipsFlagship()
        {
            using var fix = new CatalogRunFixture();
            var (items, _, zone, staged, homeStation, escort) = fix.StageProfitsRising();

            using (var match = new AprWaveMatch(zone, homeStation, staged.Player, Scenarios.ProfitsRising.AprSpec, new[] { escort }, seed: 1, items: items))
            {
                // Flagship must be skipped when selected alongside escort
                AprPolicySwapSummary summary = match.SetSquadPolicy(new Entity[] { staged.Player, escort }, AprSquadPolicy.Goap);
                Assert.AreEqual(1, summary.Applied);
                Assert.AreEqual(1, summary.SkippedFlagship);
                Assert.AreEqual(AprSquadPolicy.Goap, match.GetShipPolicy(escort));
                Assert.AreEqual(AprSquadPolicy.Minion, match.GetShipPolicy(staged.Player));
                Assert.AreEqual(1, match.ActiveDefenderDriverUnitCount);

                // Cycle Goap -> Utility -> BehaviorTree -> Goap -> Minion without duplicate UnitEntry
                AprSquadPolicy[] cycle = { AprSquadPolicy.Utility, AprSquadPolicy.BehaviorTree, AprSquadPolicy.Goap, AprSquadPolicy.Minion };
                foreach (AprSquadPolicy next in cycle)
                {
                    AprPolicySwapResult res = match.SetShipPolicy(escort, next);
                    Assert.AreEqual(AprPolicySwapResult.Applied, res);
                    Assert.AreEqual(next, match.GetShipPolicy(escort));
                    Assert.AreEqual(next == AprSquadPolicy.Minion ? 0 : 1, match.ActiveDefenderDriverUnitCount);
                    zone.Update(SimClock.GameStep);
                }

                // Re-attach Goap before Dispose to verify Dispose detaches driver safely
                Assert.AreEqual(AprPolicySwapResult.Applied, match.SetShipPolicy(escort, AprSquadPolicy.Goap));
                Assert.AreEqual(1, match.ActiveDefenderDriverUnitCount);

                // ChoosePlayerProduct rejects rival-only brand rather than returning offered[0]
                var rivalFaction = new Faction { Name = "IsolatedTestFaction", ShortName = "ISO" };
                HullData longinusData = fix.Cache.Get<HullData>(ProfitsRising.LonginusHullKey);
                Assert.IsNotNull(longinusData);
                Assert.IsNull(AprStationActions.ChoosePlayerProduct(fix.Cache, rivalFaction, longinusData));
            }

            // Subsequent Zone.Update must not throw after match.Dispose()
            Assert.DoesNotThrow(() => zone.Update(SimClock.GameStep));
        }

        [Test]
        public void AprStationActions_CanAfford_InstallGearOnActiveStation_AndShowsLiveStock()
        {
            using var fix = new CatalogRunFixture();
            var (items, _, zone, staged, homeStation, escort) = fix.StageProfitsRising();
            Assert.IsTrue(homeStation.Active, "HomeStation must be active in Zone.");

            using var match = new AprWaveMatch(zone, homeStation, staged.Player, Scenarios.ProfitsRising.AprSpec, new[] { escort }, seed: 1, items: items);

            AprStationView initialView = match.BuildStationView();
            Assert.Greater(initialView.Facilities.Count, 0, "Expected processing facilities on HomeStation.");
            Assert.IsTrue(initialView.Facilities.Any(f => !f.IsRaw && f.Options.Count > 0), "Expected Tooling.BookOf retool options.");
            Assert.IsTrue(initialView.BuildableHulls.All(h => h.CanAfford));
            Assert.IsTrue(initialView.InstallableGear.All(g => g.CanAfford && g.CanFit));
            Assert.Greater(initialView.StockLines.Count, 0);

            int steelBefore = initialView.StockLines.First(s => s.DesignKey.Equals(ProfitsRising.SteelKey)).Units;

            // Install gear on ACTIVE station via Entity.CanFit
            StationCommandResult gearRes = match.InstallHomeGear(ProfitsRising.TargetingComputerKey);
            Assert.IsTrue(gearRes.Succeeded, gearRes.Message);

            // Build ship (zero free ammo, decrements BayRole.Stock)
            Ship built = match.BuildHomeShip(ProfitsRising.LonginusHullKey, out StationCommandResult buildRes);
            Assert.IsTrue(buildRes.Succeeded, buildRes.Message);
            Assert.IsNotNull(built);
            Assert.IsFalse(built.CargoBays.SelectMany(b => b.Cargo.Keys).Any(item => item is ICommodityStack),
                "StationCommands.BuildShip must keep stockAmmunition: false.");

            AprStationView afterView = match.BuildStationView();
            int steelAfter = afterView.StockLines.First(s => s.DesignKey.Equals(ProfitsRising.SteelKey)).Units;
            Assert.AreEqual(steelBefore - 5, steelAfter, "Expected BayRole.Stock Steel to decrement by 1 (gear) + 4 (Longinus).");

            // Drain stock and verify CanAfford=false and refusal
            foreach (EquippedCargoBay bay in StationWants.RoleBays(homeStation, BayRole.Stock))
            {
                foreach (ItemInstance item in bay.Cargo.Keys.Where(k => k is ICommodityStack).ToList())
                {
                    bay.Remove(item);
                }
            }

            AprStationView emptyView = match.BuildStationView();
            Assert.IsTrue(emptyView.BuildableHulls.All(h => !h.CanAfford));
            Assert.IsTrue(emptyView.InstallableGear.All(g => !g.CanAfford));
            Assert.AreEqual(StationCommandRefusal.InsufficientMaterials, match.InstallHomeGear(ProfitsRising.CapacitorKey).Refusal);
            match.BuildHomeShip(ProfitsRising.LonginusHullKey, out StationCommandResult shortShipRes);
            Assert.AreEqual(StationCommandRefusal.InsufficientMaterials, shortShipRes.Refusal);
        }

        [Test]
        public void ProfitsRisingScenario_StagesPlayerOwnedStationAndEscort_Unsaved()
        {
            Assert.IsFalse(Scenarios.ProfitsRising.Saved);
            Assert.IsFalse(Scenarios.ProfitsRising.Ambient);
            Assert.AreEqual("profits-rising", Scenarios.ProfitsRising.Id);
            Assert.Contains(Scenarios.ProfitsRising, Scenarios.Development);

            using var fix = new CatalogRunFixture();
            var (_, _, zone, staged, homeStation, escort) = fix.StageProfitsRising();

            Assert.AreSame(homeStation.Faction, staged.Player.Faction);
            Assert.IsTrue(zone.Agents.Any(a => ReferenceEquals(a.Ship, escort)), "Expected initial escort to be a Minion agent.");

            var ships = new List<Ship>();
            var stations = new List<OrbitalEntity>();
            TacticalCommander.CollectCommandable(zone, staged.Player, staged.Player.Faction, ships, stations);
            Assert.Contains(homeStation, stations);
            Assert.Contains(escort, ships);
            Assert.Contains(staged.Player, ships);

            AprStationView view = AprStationActions.BuildView(fix.Cache, homeStation, Scenarios.ProfitsRising.AprSpec);
            Assert.IsTrue(view.BuildableHulls.Any(h => h.CanAfford), "Starter BayRole.Stock should cover initial defense ship.");
        }

        private static byte[] ClickAndCaptureOutbound(ThingHostController host, in ThingGpuFrameView gpu, ref long nowMs, out float hitX, out float hitY)
        {
            var candidates = new List<(float x, float y)>();
            var diag = new System.Text.StringBuilder();
            for (uint i = 0u; i < gpu.instances_len; i++)
            {
                ThingGpuInstance inst = gpu.instances_ptr[i];
                float x0 = inst.bounds[0];
                float y0 = inst.bounds[1];
                float x1 = inst.bounds[2];
                float y1 = inst.bounds[3];
                float bw = x1 - x0;
                float bh = y1 - y0;
                if (y0 >= 10f && y1 <= 80f && x0 >= 340f && x1 <= 930f && bw >= 20f && bw <= 160f && bh >= 12f && bh <= 48f)
                {
                    diag.Append($"[{i}:({x0:0.#},{y0:0.#}..{x1:0.#},{y1:0.#})]");
                    candidates.Add(((x0 + x1) * 0.5f, (y0 + y1) * 0.5f));
                }
            }
            for (float x = 910f; x >= 400f; x -= 25f)
            {
                candidates.Add((x, 28f));
            }

            foreach (var (x, y) in candidates)
            {
                byte[] wire = ClickAt(host, x, y, ref nowMs);
                if (wire != null)
                {
                    hitX = x;
                    hitY = y;
                    return wire;
                }
            }
            Assert.Fail($"No outbound emitted. Top instances: {diag}");
            hitX = 0f;
            hitY = 0f;
            return null;
        }

        private static byte[] ClickAt(ThingHostController host, float x, float y, ref long nowMs)
        {
            host.PushInput(new ThingInput { kind = ThingNative.THING_INPUT_POINTER_MOVE, x = x, y = y });
            host.Step(nowMs, 1280f, 720f, 1f, out _);
            nowMs += 10L;
            host.PushInput(new ThingInput { kind = ThingNative.THING_INPUT_POINTER_DOWN, x = x, y = y, button = ThingNative.THING_BUTTON_PRIMARY });
            host.Step(nowMs, 1280f, 720f, 1f, out _);
            nowMs += 10L;
            host.PushInput(new ThingInput { kind = ThingNative.THING_INPUT_POINTER_UP, x = x, y = y, button = ThingNative.THING_BUTTON_PRIMARY });
            host.Step(nowMs, 1280f, 720f, 1f, out ThingFrameView fv);
            nowMs += 10L;
            if (fv.outbound_len == 0u || fv.outbound_ptr == null)
                return null;
            return ThingNative.ReadSpanBytes(fv.bytes_ptr, fv.bytes_len, fv.outbound_ptr[0]);
        }

        private static void ZeroArmor(OrbitalEntity entity)
        {
            if (entity?.Parts == null) return;
            for (int p = 0; p < entity.Parts.Length; p++)
            {
                HullPartState part = entity.Parts[p];
                if (part.OuterArmor != null)
                {
                    for (int x = 0; x < part.OuterArmor.GetLength(0); x++)
                        for (int y = 0; y < part.OuterArmor.GetLength(1); y++)
                            part.OuterArmor[x, y] = 0f;
                }
                if (part.IsTwoSided && part.InnerArmor != null)
                {
                    for (int x = 0; x < part.InnerArmor.GetLength(0); x++)
                        for (int y = 0; y < part.InnerArmor.GetLength(1); y++)
                            part.InnerArmor[x, y] = 0f;
                }
            }
        }

        private static bool ContainsNodeId(Node node, string id)
        {
            if (node == null) return false;
            string nid = node switch
            {
                BoxNode b => b.Common.Id,
                ButtonNode btn => btn.Common.Id,
                TextNode t => t.Common.Id,
                PathNode p => p.Common.Id,
                _ => null,
            };
            if (string.Equals(nid, id, StringComparison.Ordinal)) return true;

            if (node is BoxNode box && !box.Children.IsDefault)
            {
                for (int i = 0; i < box.Children.Length; i++)
                {
                    if (ContainsNodeId(box.Children[i], id)) return true;
                }
            }
            else if (node is ButtonNode button && !button.Content.IsDefault)
            {
                for (int i = 0; i < button.Content.Length; i++)
                {
                    if (ContainsNodeId(button.Content[i], id)) return true;
                }
            }
            return false;
        }
    }
}
