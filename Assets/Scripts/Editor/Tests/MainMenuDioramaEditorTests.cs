/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;
using Object = UnityEngine.Object;

public class MainMenuDioramaEditorTests
{
    private const string MainMenuScenePath = "Assets/Scenes/Main Menu.unity";
    private const string MainMenuCanvasPrefabPath = "Assets/Prefabs/UI/Main Menu Canvas.prefab";
    private const string LonginusPrefabPath = "Assets/Content/Prefabs/Ships/Longinus.prefab";
    private const string MapGravityLinesPath = "Assets/Materials/UI/Map Gravity Lines.mat";

    private static void RequireGpu()
    {
        Assert.AreNotEqual(GraphicsDeviceType.Null, SystemInfo.graphicsDeviceType,
            "GPU device is required (omit -nographics when running EditMode verification).");
    }

    private static T FindSceneObject<T>() where T : Component
    {
        return Object.FindFirstObjectByType<T>(FindObjectsInactive.Include);
    }

    private sealed class ToggleProgressionSource : IMenuProgressionSource
    {
        public bool ReachedNibu;
        public bool HasReachedNibuShip() => ReachedNibu;
    }

    private static int CountRenderTexturesNamed(string targetName)
    {
        return Resources.FindObjectsOfTypeAll<RenderTexture>()
            .Count(rt => rt != null && rt.name == targetName);
    }

    private static int CountRenderTexturesStartingWith(string prefix)
    {
        return Resources.FindObjectsOfTypeAll<RenderTexture>()
            .Count(rt => rt != null && rt.name.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static int CountMaterialsNamed(string targetName)
    {
        return Resources.FindObjectsOfTypeAll<Material>()
            .Count(m => m != null && m.name == targetName);
    }

    private static int CountMaterialsEndingWith(string suffix)
    {
        return Resources.FindObjectsOfTypeAll<Material>()
            .Count(m => m != null && m.name.EndsWith(suffix, StringComparison.Ordinal));
    }

    private static int CountMeshesNamed(string targetName)
    {
        return Resources.FindObjectsOfTypeAll<Mesh>()
            .Count(m => m != null && m.name == targetName);
    }

    private static PropertiesPanel FindActiveMenuPanel(MainMenu menu)
    {
        return menu.GetComponentsInChildren<PropertiesPanel>(false)
            .FirstOrDefault(p => p != null && p.gameObject != menu.PanelPrototype.gameObject && p.gameObject != menu.Dialog.gameObject);
    }

    private static Button FindButton(PropertiesPanel panel, string label)
    {
        foreach (var b in panel.GetComponentsInChildren<Button>(true))
        {
            if (!b.gameObject.activeInHierarchy) continue;
            var txt = b.GetComponentInChildren<TMPro.TMP_Text>(true);
            if (txt != null && string.Equals(txt.text.Trim(), label, StringComparison.Ordinal))
                return b;
        }
        return null;
    }

    [Test]
    public void DioramaController_RapidSwitchesAndDestroy_LeakZeroRTsAndMaterials()
    {
        RequireGpu();
        var previousSetup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            EditorSceneManager.OpenScene(MainMenuScenePath, OpenSceneMode.Single);
            var ctrl = FindSceneObject<MainMenuDioramaController>();
            Assert.IsNotNull(ctrl, "MainMenuDioramaController must exist in Main Menu.unity");

            // ResolveShipPrefab + null Nibu fallback check
            var savedNibu = ctrl.NibuShipPrefab;
            Assert.AreSame(ctrl.TutorialShipPrefab, ctrl.ResolveShipPrefab(false));
            Assert.AreEqual(MenuShipKind.Tutorial, ctrl.ActiveShipKind);
            Assert.AreSame(savedNibu, ctrl.ResolveShipPrefab(true));
            Assert.AreEqual(MenuShipKind.Nibu, ctrl.ActiveShipKind);
            ctrl.NibuShipPrefab = null;
            Assert.AreSame(ctrl.TutorialShipPrefab, ctrl.ResolveShipPrefab(true));
            ctrl.NibuShipPrefab = savedNibu;

            // Rapid switches + mid-wipe reversals
            ctrl.RequestMode(MenuDioramaMode.ProfitsRising, true, 0.5f, 2f);
            Assert.AreEqual(MenuDioramaMode.ProfitsRising, ctrl.ActiveMode);
            Assert.IsTrue(ctrl.IsWiping);
            Assert.IsNotNull(ctrl.WipeSnapshotRT);
            Assert.IsNotNull(ctrl.IsolineTargetRT);

            ctrl.AdvanceWipe(0.15f);
            Assert.IsTrue(ctrl.IsWiping);

            ctrl.RequestMode(MenuDioramaMode.Terminus, false, 0.5f, 2f);
            Assert.AreEqual(MenuDioramaMode.Terminus, ctrl.ActiveMode);
            Assert.IsTrue(ctrl.IsWiping);
            Assert.IsNotNull(ctrl.WipeSnapshotRT);

            ctrl.AdvanceWipe(0.1f);
            ctrl.RequestMode(MenuDioramaMode.ProfitsRising, true, 0.5f, 2f);
            ctrl.StepProfitsRising(0.016f);
            Assert.IsNotNull(ctrl.IsolineTargetRT);
            Assert.IsTrue(ctrl.IsolineTargetRT.IsCreated());

            // Verify runtime Layer 14 isolation while ProfitsRising is active
            Assert.AreEqual(1 << 14, ctrl.ProfitsRisingCamera.cullingMask);
            Assert.AreEqual(0, ctrl.MainCamera.cullingMask & (1 << 14), "MainCamera must exclude Layer 14");
            Assert.IsFalse(ctrl.TerminusDiorama.activeSelf);
            Assert.IsFalse(ctrl.MainCamera.enabled);
            Assert.IsTrue(ctrl.ProfitsRisingDiorama.activeSelf);
            Assert.IsTrue(ctrl.ProfitsRisingCamera.enabled);
            foreach (var t in ctrl.ShipPivot.GetComponentsInChildren<Transform>(true))
                Assert.AreNotEqual(14, t.gameObject.layer, $"Ship hull object '{t.name}' must not be on Layer 14");

            var profitsRuntime = ctrl.ProfitsRisingDiorama.transform.Find("ProfitsRisingRuntime");
            Assert.IsNotNull(profitsRuntime);
            foreach (var t in profitsRuntime.GetComponentsInChildren<Transform>(true))
                Assert.AreEqual(14, t.gameObject.layer, $"ProfitsRising runtime object '{t.name}' must be on Layer 14");
            var isolineQuad = ctrl.ProfitsRisingCamera.transform.Find("IsolineBackdropQuad");
            Assert.IsNotNull(isolineQuad);
            Assert.AreEqual(14, isolineQuad.gameObject.layer);

            // Verify SetProgressionSource rebuilds only ship hull without re-baking TerminusPlanetoid cubemaps
            var albedoBefore = Resources.FindObjectsOfTypeAll<RenderTexture>()
                .FirstOrDefault(rt => rt != null && rt.name.StartsWith("PlanetAlbedo_", StringComparison.Ordinal));
            var dispBefore = Resources.FindObjectsOfTypeAll<RenderTexture>()
                .FirstOrDefault(rt => rt != null && rt.name.StartsWith("PlanetDisp_", StringComparison.Ordinal));
            Assert.IsNotNull(albedoBefore, "TerminusPlanetoid albedo cubemap should be baked once");
            Assert.IsNotNull(dispBefore, "TerminusPlanetoid displacement cubemap should be baked once");

            var prog = new ToggleProgressionSource { ReachedNibu = true };
            ctrl.SetProgressionSource(prog);
            Assert.AreEqual(MenuShipKind.Nibu, ctrl.ActiveShipKind);
            Assert.AreEqual(1, ctrl.ShipPivot.childCount);
            prog.ReachedNibu = false;
            ctrl.SetProgressionSource(prog);
            Assert.AreEqual(MenuShipKind.Tutorial, ctrl.ActiveShipKind);
            Assert.AreEqual(1, ctrl.ShipPivot.childCount);

            var albedoAfter = Resources.FindObjectsOfTypeAll<RenderTexture>()
                .FirstOrDefault(rt => rt != null && rt.name.StartsWith("PlanetAlbedo_", StringComparison.Ordinal));
            var dispAfter = Resources.FindObjectsOfTypeAll<RenderTexture>()
                .FirstOrDefault(rt => rt != null && rt.name.StartsWith("PlanetDisp_", StringComparison.Ordinal));
            Assert.AreSame(albedoBefore, albedoAfter, "SetProgressionSource must not re-bake TerminusPlanetoid albedo cubemap");
            Assert.AreSame(dispBefore, dispAfter, "SetProgressionSource must not re-bake TerminusPlanetoid displacement cubemap");
            Assert.AreEqual(1, CountRenderTexturesStartingWith("PlanetAlbedo_"));
            Assert.AreEqual(1, CountRenderTexturesStartingWith("PlanetDisp_"));

            ctrl.EndWipe();
            Assert.IsFalse(ctrl.IsWiping);
            Assert.IsNull(ctrl.WipeSnapshotRT);

            // OnDisable releases RTs/buffers
            ctrl.gameObject.SetActive(false);
            Assert.IsNull(ctrl.WipeSnapshotRT);
            Assert.IsNull(ctrl.IsolineTargetRT);

            // Re-enable, exercise fallback wipe material and another switch, then OnDestroy releases everything
            ctrl.gameObject.SetActive(true);
            var savedWipeMat = ctrl.WipeOpaqueMaterial;
            ctrl.WipeOpaqueMaterial = null;
            ctrl.RequestMode(MenuDioramaMode.Terminus, false, 0.5f, 2f);
            ctrl.RequestMode(MenuDioramaMode.ProfitsRising, true, 0.5f, 2f);
            ctrl.StepProfitsRising(0.016f);
            Assert.AreEqual(1, CountMaterialsNamed("MenuWipeOpaque_Fallback"));
            Assert.GreaterOrEqual(CountMaterialsEndingWith("_Runtime"), 1);
            Assert.AreEqual(1, CountMaterialsNamed("ProfitsRisingOverlay"));
            Assert.AreEqual(1, CountMeshesNamed("DioramaQuad"));
            Assert.AreEqual(1, CountMeshesNamed("DioramaRing"));
            Assert.AreEqual(1, CountMeshesNamed("ProfitsRisingOrders"));
            ctrl.WipeOpaqueMaterial = savedWipeMat;

            Object.DestroyImmediate(ctrl.gameObject);

            Assert.AreEqual(0, CountRenderTexturesNamed("MenuDioramaWipeSnapshot"));
            Assert.AreEqual(0, CountRenderTexturesNamed("ProfitsRisingIsolineTarget"));
            Assert.AreEqual(0, CountRenderTexturesStartingWith("PlanetAlbedo_"));
            Assert.AreEqual(0, CountRenderTexturesStartingWith("PlanetDisp_"));
            Assert.AreEqual(0, CountMaterialsNamed("MenuIsolineComposite_Runtime"));
            Assert.AreEqual(0, CountMaterialsNamed("ProfitsRisingOverlay"));
            Assert.AreEqual(0, CountMaterialsNamed("StationRing_Runtime"));
            Assert.AreEqual(0, CountMaterialsNamed("MenuWipeOpaque_Fallback"));
            Assert.AreEqual(0, CountMaterialsEndingWith("_Runtime"));
            Assert.AreEqual(0, CountMeshesNamed("DioramaQuad"));
            Assert.AreEqual(0, CountMeshesNamed("DioramaRing"));
            Assert.AreEqual(0, CountMeshesNamed("ProfitsRisingOrders"));
        }
        finally
        {
            if (previousSetup != null && previousSetup.Length > 0)
                EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            else
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }
    }

    [Test]
    public void DioramaController_RequestModeSameMode_IsNoOp_AndResetsHistoryOnReentry()
    {
        RequireGpu();
        var previousSetup = EditorSceneManager.GetSceneManagerSetup();
        try
        {
            EditorSceneManager.OpenScene(MainMenuScenePath, OpenSceneMode.Single);
            var ctrl = FindSceneObject<MainMenuDioramaController>();
            Assert.IsNotNull(ctrl);

            Assert.AreEqual(MenuDioramaMode.Terminus, ctrl.ActiveMode);
            int resetsBefore = ctrl.TerminusHistoryResetCount;

            ctrl.RequestMode(MenuDioramaMode.Terminus, true, 0.5f, 2f);
            Assert.IsNull(ctrl.WipeSnapshotRT);
            Assert.IsFalse(ctrl.IsWiping);
            Assert.AreEqual(resetsBefore, ctrl.TerminusHistoryResetCount);

            ctrl.RequestMode(MenuDioramaMode.ProfitsRising, true, 0.5f, 2f);
            Assert.AreEqual(MenuDioramaMode.ProfitsRising, ctrl.ActiveMode);
            ctrl.EndWipe();

            ctrl.RequestMode(MenuDioramaMode.ProfitsRising, false, 0.5f, 2f);
            Assert.IsNull(ctrl.WipeSnapshotRT);
            Assert.IsFalse(ctrl.IsWiping);

            ctrl.RequestMode(MenuDioramaMode.Terminus, false, 0.5f, 2f);
            Assert.AreEqual(MenuDioramaMode.Terminus, ctrl.ActiveMode);
            Assert.AreEqual(resetsBefore + 1, ctrl.TerminusHistoryResetCount);
        }
        finally
        {
            if (previousSetup != null && previousSetup.Length > 0)
                EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            else
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }
    }

    [Test]
    public void MainMenu_WithNullDioramaController_HandlesFadeSetModeAndLoadSafely()
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(MainMenuCanvasPrefabPath);
        Assert.IsNotNull(prefab, "Main Menu Canvas.prefab must exist");

        var prevGalaxy = ActionGameManager.CurrentGalaxy;
        GameObject instance = null;
        try
        {
            ActionGameManager.CurrentGalaxy = (Galaxy)FormatterServices.GetUninitializedObject(typeof(Galaxy));
            instance = Object.Instantiate(prefab);
            var menu = instance.GetComponentInChildren<MainMenu>(true);
            Assert.IsNotNull(menu);
            Assert.IsNull(menu.DioramaController, "Prefab must default DioramaController to null for ARPG pause menu");

            Assert.DoesNotThrow(() =>
            {
                menu.ShowHome(true);
                menu.Fade(true, MenuDioramaMode.ProfitsRising);
                menu.SetDioramaMode(MenuDioramaMode.ProfitsRising, true);
                menu.SetDioramaMode(MenuDioramaMode.Terminus, false);
                menu.ShowSettings();
                menu.Fade(false, MenuDioramaMode.Terminus);
                menu.gameObject.SetActive(false);
                menu.gameObject.SetActive(true);
            });
        }
        finally
        {
            ActionGameManager.CurrentGalaxy = prevGalaxy;
            if (instance != null) Object.DestroyImmediate(instance);
        }
    }

    [UnityTest]
    public IEnumerator MainMenu_SeparateSettingsHubs_AndHomeModeReturns()
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(MainMenuCanvasPrefabPath);
        Assert.IsNotNull(prefab);

        var prevGalaxy = ActionGameManager.CurrentGalaxy;
        GameObject instance = null;
        GameObject ctrlGo = null;
        try
        {
            instance = Object.Instantiate(prefab);
            var menu = instance.GetComponentInChildren<MainMenu>(true);
            Assert.IsNotNull(menu);

            ctrlGo = new GameObject("TestDioramaController");
            var ctrl = ctrlGo.AddComponent<MainMenuDioramaController>();
            menu.DioramaController = ctrl;

            // Pause menu mode (CurrentGalaxy != null) hides Profits Rising button
            ActionGameManager.CurrentGalaxy = (Galaxy)FormatterServices.GetUninitializedObject(typeof(Galaxy));
            menu.ShowMain();
            menu.Fade(true);
            var pausePanel = FindActiveMenuPanel(menu);
            Assert.IsNotNull(pausePanel);
            Assert.IsNull(FindButton(pausePanel, "Profits Rising"), "Profits Rising button must be hidden in ARPG pause menu");

            // Title menu mode (CurrentGalaxy == null)
            ActionGameManager.CurrentGalaxy = null;
            menu.ShowHome(true);
            var mainPanel = FindActiveMenuPanel(menu);
            Assert.IsNotNull(mainPanel);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "terminus"), mainPanel.Title.text);
            var profitsBtn = FindButton(mainPanel, "Profits Rising");
            Assert.IsNotNull(profitsBtn, "Profits Rising button must appear on title menu");

            // Terminus Settings hub -> sub-panels -> Back returns to Terminus Settings -> Back returns to Terminus
            FindButton(mainPanel, "Settings").onClick.Invoke();
            var termSettingsPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual("settings", termSettingsPanel.Title.text);
            foreach (string sub in new[] { "Gameplay", "Graphics", "Input", "Audio" })
            {
                FindButton(termSettingsPanel, sub).onClick.Invoke();
                var subPanel = FindActiveMenuPanel(menu);
                Assert.IsTrue(subPanel.Title.text.Contains(sub.ToLowerInvariant(), StringComparison.Ordinal));
                FindButton(subPanel, "Back").onClick.Invoke();
                termSettingsPanel = FindActiveMenuPanel(menu);
                Assert.AreEqual("settings", termSettingsPanel.Title.text, $"Back from {sub} under Terminus must return to Terminus Settings");
            }
            FindButton(termSettingsPanel, "Back").onClick.Invoke();
            mainPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "terminus"), mainPanel.Title.text);
            Assert.AreEqual(MenuDioramaMode.Terminus, menu.HomeMode);

            // Switch to Profits Rising top-level screen
            FindButton(mainPanel, "Profits Rising").onClick.Invoke();
            var prPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "profits rising"), prPanel.Title.text);
            Assert.AreEqual(MenuDioramaMode.ProfitsRising, menu.HomeMode);
            Assert.AreEqual(MenuDioramaMode.ProfitsRising, ctrl.ActiveMode);
            Assert.IsNotNull(FindButton(prPanel, "Play"));
            Assert.IsNotNull(FindButton(prPanel, "Terminus"));
            Assert.IsNotNull(FindButton(prPanel, "Settings"));
            Assert.IsNotNull(FindButton(prPanel, "Credits"));
            Assert.IsNotNull(FindButton(prPanel, "Quit"));

            // Profits Rising Settings hub -> sub-panels -> Back returns to Profits Rising Settings -> Back returns to Profits Rising
            FindButton(prPanel, "Settings").onClick.Invoke();
            var prSettingsPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("profits rising", "settings"), prSettingsPanel.Title.text);
            foreach (string sub in new[] { "Gameplay", "Graphics", "Input", "Audio" })
            {
                FindButton(prSettingsPanel, sub).onClick.Invoke();
                var subPanel = FindActiveMenuPanel(menu);
                Assert.IsTrue(subPanel.Title.text.Contains(sub.ToLowerInvariant(), StringComparison.Ordinal));
                FindButton(subPanel, "Back").onClick.Invoke();
                prSettingsPanel = FindActiveMenuPanel(menu);
                Assert.AreEqual(MainMenu.TitleSubtitle("profits rising", "settings"), prSettingsPanel.Title.text,
                    $"Back from {sub} under Profits Rising must return to Profits Rising Settings");
            }
            FindButton(prSettingsPanel, "Back").onClick.Invoke();
            prPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "profits rising"), prPanel.Title.text);

            // Credits Back honors _homeMode == ProfitsRising
            FindButton(prPanel, "Credits").onClick.Invoke();
            var creditsPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual("credits", creditsPanel.Title.text);
            FindButton(creditsPanel, "Back").onClick.Invoke();
            prPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "profits rising"), prPanel.Title.text);

            // Launch catch rollback honors _homeMode == ProfitsRising
            var savedDialog = menu.Dialog;
            menu.Dialog = null;
            Assert.Throws<NullReferenceException>(() => menu.Launch(Scenarios.ProfitsRising));
            menu.Dialog = savedDialog;
            prPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "profits rising"), prPanel.Title.text);

            // Switch back to Terminus via Terminus button -> Credits Back returns to Terminus
            FindButton(prPanel, "Terminus").onClick.Invoke();
            mainPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "terminus"), mainPanel.Title.text);
            Assert.AreEqual(MenuDioramaMode.Terminus, menu.HomeMode);
            Assert.AreEqual(MenuDioramaMode.Terminus, ctrl.ActiveMode);

            FindButton(mainPanel, "Credits").onClick.Invoke();
            creditsPanel = FindActiveMenuPanel(menu);
            FindButton(creditsPanel, "Back").onClick.Invoke();
            mainPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "terminus"), mainPanel.Title.text);
        }
        finally
        {
            ActionGameManager.CurrentGalaxy = prevGalaxy;
            if (instance != null) Object.DestroyImmediate(instance);
            if (ctrlGo != null) Object.DestroyImmediate(ctrlGo);
        }

        // Wait for async ShipModShips.Preload triggered by ActionGameManager.CultCache before the next test opens a scene.
        while (!ShipModShips.Loading.IsCompleted)
            yield return null;
    }

    [UnityTest]
    public IEnumerator MainMenu_ScenarioPickerOnSelected_SwitchesDioramaAndShowHomeReturns()
    {
        RequireGpu();
        var previousSetup = EditorSceneManager.GetSceneManagerSetup();
        var prevGalaxy = ActionGameManager.CurrentGalaxy;
        MainMenuDioramaController ctrl = null;
        Exception failure = null;
        try
        {
            EditorSceneManager.OpenScene(MainMenuScenePath, OpenSceneMode.Single);
            var menu = FindSceneObject<MainMenu>();
            ctrl = FindSceneObject<MainMenuDioramaController>();
            Assert.IsNotNull(menu, "MainMenu must exist in Main Menu.unity");
            Assert.IsNotNull(ctrl, "MainMenuDioramaController must exist in Main Menu.unity");
            Assert.IsNotNull(ctrl.WipeOverlay, "WipeOverlay must be wired in Main Menu.unity");
            Assert.IsNotNull(ctrl.MainCamera, "MainCamera must be wired in Main Menu.unity");
            Assert.IsNotNull(ctrl.ProfitsRisingCamera, "ProfitsRisingCamera must be wired in Main Menu.unity");

            ActionGameManager.CurrentGalaxy = null;
            menu.ShowHome(true);
            Assert.AreEqual(MenuDioramaMode.Terminus, menu.HomeMode);
            Assert.AreEqual(MenuDioramaMode.Terminus, ctrl.ActiveMode);

            var mainPanel = FindActiveMenuPanel(menu);
            Assert.IsNotNull(mainPanel);
            var newGameBtn = FindButton(mainPanel, "New Game");
            Assert.IsNotNull(newGameBtn);
            newGameBtn.onClick.Invoke();

            var pickerPanel = FindActiveMenuPanel(menu);
            Assert.IsNotNull(pickerPanel);
            Assert.AreEqual(MainMenu.TitleSubtitle("new game", "scenarios"), pickerPanel.Title.text);
            Assert.AreEqual(MenuDioramaMode.Terminus, ctrl.ActiveMode);

            // Selecting Profits Rising in ScenarioPicker drives onSelected -> SetDioramaMode -> Wipe
            var profitsRow = FindButton(pickerPanel, Scenarios.ProfitsRising.Name);
            Assert.IsNotNull(profitsRow, "Profits Rising scenario row must exist in ScenarioPicker");
            profitsRow.onClick.Invoke();
            Assert.AreEqual(MenuDioramaMode.ProfitsRising, ctrl.ActiveMode);
            Assert.AreEqual(MenuDioramaMode.Terminus, menu.HomeMode, "Scenario preview must not mutate HomeMode");
            Assert.IsTrue(ctrl.IsWiping);
            Assert.IsTrue(ctrl.WipeOverlay.enabled);
            Assert.IsNotNull(ctrl.WipeSnapshotRT);
            Assert.IsNotNull(ctrl.IsolineTargetRT);

            // Selecting Terminus switches diorama back via SetDioramaMode
            var terminusRow = FindButton(pickerPanel, Scenarios.Terminus.Name);
            Assert.IsNotNull(terminusRow);
            terminusRow.onClick.Invoke();
            Assert.AreEqual(MenuDioramaMode.Terminus, ctrl.ActiveMode);
            Assert.IsTrue(ctrl.IsWiping);

            // Re-select Profits Rising, then Back -> ShowHome(false) restores Terminus home & diorama
            profitsRow.onClick.Invoke();
            Assert.AreEqual(MenuDioramaMode.ProfitsRising, ctrl.ActiveMode);
            var backBtn = FindButton(pickerPanel, "Back");
            Assert.IsNotNull(backBtn);
            backBtn.onClick.Invoke();

            mainPanel = FindActiveMenuPanel(menu);
            Assert.AreEqual(MainMenu.TitleSubtitle("aetheria", "terminus"), mainPanel.Title.text);
            Assert.AreEqual(MenuDioramaMode.Terminus, menu.HomeMode);
            Assert.AreEqual(MenuDioramaMode.Terminus, ctrl.ActiveMode);
            Assert.IsTrue(ctrl.IsWiping);

            ctrl.EndWipe();
            Assert.IsFalse(ctrl.IsWiping);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            ActionGameManager.CurrentGalaxy = prevGalaxy;
            if (ctrl != null)
            {
                ctrl.EndWipe();
                Object.DestroyImmediate(ctrl.gameObject);
            }
        }

        while (!ShipModShips.Loading.IsCompleted)
            yield return null;

        if (previousSetup != null && previousSetup.Length > 0)
            EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
        else
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        if (failure != null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Test]
    public void BuildVisualHull_Longinus_PreservesNestedPodsAndSkipsInactive()
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(LonginusPrefabPath);
        Assert.IsNotNull(prefab, "Longinus.prefab must exist");

        GameObject hull = null;
        try
        {
            hull = MainMenuDioramaController.BuildVisualHull(prefab);
            Assert.IsNotNull(hull);
            Assert.AreEqual(Vector3.zero, hull.transform.localPosition);
            Assert.AreEqual(Quaternion.identity, hull.transform.localRotation);

            var allTransforms = hull.GetComponentsInChildren<Transform>(true);
            var podA = allTransforms.FirstOrDefault(t => t.name == "Cube.052");
            var podB = allTransforms.FirstOrDefault(t => t.name == "Cube.052 (1)");
            Assert.IsNotNull(podA, "Cube.052 turret pod must be preserved");
            Assert.IsNotNull(podB, "Cube.052 (1) turret pod must be preserved");

            Assert.Greater(podA.position.sqrMagnitude, 0.1f, "Cube.052 must keep non-origin offset");
            Assert.Greater(podB.position.sqrMagnitude, 0.1f, "Cube.052 (1) must keep non-origin offset");
            Assert.AreEqual(100f, podA.lossyScale.x, 0.5f, "Cube.052 must inherit Energy scale (~100)");
            Assert.AreEqual(100f, podB.lossyScale.x, 0.5f, "Cube.052 (1) must inherit Energy scale (~100)");

            foreach (string excluded in new[] { "Cube.054", "Cube.055", "Cube.056", "Cube.057", "Icon", "Shield" })
                Assert.IsNull(allTransforms.FirstOrDefault(t => t.name == excluded), $"{excluded} must be excluded from visual hull");

            Assert.IsNull(hull.GetComponentInChildren<EntityInstance>(true));
            Assert.IsNull(hull.GetComponentInChildren<ShipInstance>(true));
            Assert.IsNull(hull.GetComponentInChildren<Collider>(true));
        }
        finally
        {
            if (hull != null) Object.DestroyImmediate(hull);
        }
    }

    [Test]
    public void WipeOverlay_UsesOpaqueMaterial_AndIsolineQuadUsesRenderQueue2990()
    {
        RequireGpu();
        var previousSetup = EditorSceneManager.GetSceneManagerSetup();
        Texture2D transparentSrc = null;
        RenderTexture dst = null;
        try
        {
            EditorSceneManager.OpenScene(MainMenuScenePath, OpenSceneMode.Single);
            var ctrl = FindSceneObject<MainMenuDioramaController>();
            Assert.IsNotNull(ctrl);

            ctrl.RequestMode(MenuDioramaMode.ProfitsRising, true, 0.5f, 2f);
            Assert.IsNotNull(ctrl.WipeOverlay);
            Assert.IsNotNull(ctrl.WipeOverlay.material);
            Assert.AreEqual("UI/MenuWipeOpaque", ctrl.WipeOverlay.material.shader.name);

            // Prove MenuWipeOpaque forces alpha=1 even when source alpha=0 (zero bleed-through)
            transparentSrc = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var clearPixels = Enumerable.Repeat(new Color(0.4f, 0.6f, 0.8f, 0f), 16).ToArray();
            transparentSrc.SetPixels(clearPixels);
            transparentSrc.Apply();

            dst = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32);
            dst.Create();
            var prevActive = RenderTexture.active;
            Texture2D readTex = null;
            try
            {
                Graphics.Blit(transparentSrc, dst, ctrl.WipeOverlay.material);

                RenderTexture.active = dst;
                readTex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
                readTex.ReadPixels(new Rect(0, 0, 4, 4), 0, 0);
                readTex.Apply();
                var pixel = readTex.GetPixel(2, 2);
                Assert.AreEqual(1f, pixel.a, 0.01f, "MenuWipeOpaque must force alpha to 1.0");
            }
            finally
            {
                RenderTexture.active = prevActive;
                if (readTex != null) Object.DestroyImmediate(readTex);
            }

            ctrl.StepProfitsRising(0.016f);
            Assert.IsNotNull(ctrl.RuntimeIsolineMaterial);
            Assert.AreEqual(2990, ctrl.RuntimeIsolineMaterial.renderQueue);

            // Verify IsolineRenderer GPU extraction/rasterization stats and non-zero contour pixels
            Assert.IsNotNull(ctrl.RuntimeIsolineRenderer);
            var stats = new uint[6];
            ctrl.RuntimeIsolineRenderer.Stats.GetData(stats);
            Assert.Greater(stats[4], 0u, "IsolineExtractor must emit non-zero segments for ProfitsRising");
            Assert.Greater(stats[3], 0u, "IsolineRenderer must draw non-zero segments for ProfitsRising");
            Assert.AreEqual(stats[5], stats[4], "IsolineExtractor must not overflow segment capacity");
            Assert.AreEqual(0u, stats[2], "IsolineRenderer must not truncate tile pool entries");

            var isoRt = ctrl.IsolineTargetRT;
            Assert.IsNotNull(isoRt);
            Assert.IsTrue(isoRt.IsCreated());
            var isoPrevActive = RenderTexture.active;
            Texture2D readIso = null;
            int nonZeroPixels = 0;
            try
            {
                RenderTexture.active = isoRt;
                readIso = new Texture2D(isoRt.width, isoRt.height, TextureFormat.RGBAHalf, false, true);
                readIso.ReadPixels(new Rect(0, 0, isoRt.width, isoRt.height), 0, 0);
                readIso.Apply(false, false);
                var pixels = readIso.GetPixels();
                for (int i = 0; i < pixels.Length; i++)
                {
                    var p = pixels[i];
                    if (p.a > 0.001f && (p.r > 0.001f || p.g > 0.001f || p.b > 0.001f))
                        nonZeroPixels++;
                }
            }
            finally
            {
                RenderTexture.active = isoPrevActive;
                if (readIso != null) Object.DestroyImmediate(readIso);
            }
            Debug.Log($"[MainMenuDioramaEditorTests] ProfitsRisingIsolineTarget {isoRt.width}x{isoRt.height}: nonZeroPixels={nonZeroPixels}, stats=[{string.Join(", ", stats)}]");
            Assert.Greater(nonZeroPixels, 0, "ProfitsRisingIsolineTarget must contain rendered isoline contour pixels");

            var mapGravityMat = AssetDatabase.LoadAssetAtPath<Material>(MapGravityLinesPath);
            Assert.IsNotNull(mapGravityMat);
            Assert.AreEqual("UI/MaskedWorldSpaceUI", mapGravityMat.shader.name);
            Assert.AreNotEqual(2990, mapGravityMat.renderQueue);
        }
        finally
        {
            if (transparentSrc != null) Object.DestroyImmediate(transparentSrc);
            if (dst != null) { dst.Release(); Object.DestroyImmediate(dst); }
            if (previousSetup != null && previousSetup.Length > 0)
                EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            else
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }
    }
}
