using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UniRx;
using UniRx.Triggers;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using static CultMath.math;

public class MainMenu : MonoBehaviour
{
    public VolumeCloudRenderer CloudRenderer;
    public MenuShowcaseController ShowcaseController;
    public GameSettings Settings;
    public ConfirmationDialog Dialog;
    public Prototype PanelPrototype;
    public float FadeTime = .5f;
    public float FadeDistance = 512;
    public float FadeAlphaExponent = 2;
    public float FadePositionExponent = 2;

    private (PropertiesPanel panel, CanvasGroup group, PropertiesPanel detail) _currentMenu, _nextMenu;
    private bool _fadeFromRight;
    private float _fadeLerp;
    private bool _fading;
    private bool _initialized;
    private bool _started;
    // True from the moment a run is being generated or entered until it fails; the scene reload ends it.
    public bool Launching { get; private set; }
    private Vector3 _panelPosition;
    private MenuDioramaMode _homeMode = MenuDioramaMode.Terminus;
    public MenuDioramaMode HomeMode => _homeMode;
    //private Task<DatabaseCache> _databaseLoad;

    private void Awake() => EnsureInitialized();

    private MenuShowcaseController ResolveShowcase() =>
        ShowcaseController != null
            ? ShowcaseController
            : ActionGameManager.Instance != null ? ActionGameManager.Instance.Showcase : null;

    public void ClearLaunching() => Launching = false;

    void OnEnable()
    {
        if (_started && !Launching)
            ShowHome(true);
    }

    private void OnDisable()
    {
        if (!ActionGameManager.RunLive)
            ResolveShowcase()?.EndWipe();
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;

        _panelPosition = PanelPrototype.transform.position;

        var panel1 = PanelPrototype.Instantiate<PropertiesPanel>();
        var detail1 = PanelPrototype.Instantiate<PropertiesPanel>();
        ScenarioPicker.Dock(detail1, panel1);
        _currentMenu = (panel1, panel1.GetComponent<CanvasGroup>(), detail1);

        var panel2 = PanelPrototype.Instantiate<PropertiesPanel>();
        var detail2 = PanelPrototype.Instantiate<PropertiesPanel>();
        ScenarioPicker.Dock(detail2, panel2);
        _nextMenu = (panel2, panel2.GetComponent<CanvasGroup>(), detail2);

        _currentMenu.panel.gameObject.SetActive(false);
        _nextMenu.panel.gameObject.SetActive(false);
        //_saveDirectory = ActionGameManager.GameDataDirectory.CreateSubdirectory("Saves");
        if (Application.isPlaying)
            SfxRouter.EnsureInitialized(ActionGameManager.PlayerSettings.AudioSettings);
        UiSfxBinder.BindTree(this);
        _initialized = true;
    }

    void Start()
    {
        // Start loading the database in the background 'cause it takes a few seconds
        //_databaseLoad = Task.Run(() => ActionGameManager.Database);
        _started = true;
        EnsureInitialized();
        if (!Launching)
            ShowHome(true);
    }

    private void Update()
    {
        if (_fading)
        {
            _fadeLerp += Time.deltaTime / FadeTime;

            _currentMenu.panel.transform.position = 
                _panelPosition + (_fadeFromRight ? Vector3.left : Vector3.right) * (FadeDistance * pow(_fadeLerp, FadePositionExponent));
            _nextMenu.panel.transform.position = 
                _panelPosition + (_fadeFromRight ? Vector3.right : Vector3.left) * (FadeDistance * pow(1-_fadeLerp, FadePositionExponent));
            _currentMenu.group.alpha = pow(1 - _fadeLerp, FadeAlphaExponent);
            _nextMenu.group.alpha = pow(_fadeLerp, FadeAlphaExponent);
            
            if (_fadeLerp > 1)
            {
                _fading = false;
                _currentMenu.panel.gameObject.SetActive(false);
                var temp = _currentMenu;
                _currentMenu = _nextMenu;
                _nextMenu = temp;
            }
        }
    }

    public static string TitleSubtitle(string title, string subtitle) => $"{title}\n<smallcaps><size=50%>{subtitle}";

    public void Fade(bool fromRight, MenuDioramaMode? targetMode = null)
    {
        EnsureInitialized();
        if (targetMode.HasValue && !ActionGameManager.RunLive)
            ResolveShowcase()?.RequestMode(targetMode.Value, fromRight, FadeTime, FadePositionExponent);
        _currentMenu.group.interactable = false;
        _nextMenu.group.interactable = true;
        _nextMenu.panel.gameObject.SetActive(true);
        _nextMenu.group.alpha = 0;
        _fading = true;
        _fadeLerp = 0;
        _fadeFromRight = fromRight;
        SfxHooks.EmitUi(SfxCue.UiTabSwitch);
    }

    public void SetDioramaMode(MenuDioramaMode mode, bool fromRight)
    {
        if (ActionGameManager.RunLive) return;
        var showcase = ResolveShowcase();
        if (showcase != null && showcase.ActiveMode != mode)
            showcase.RequestMode(mode, fromRight, FadeTime, FadePositionExponent);
    }

    public void ShowHome(bool fromRight)
    {
        if (_homeMode == MenuDioramaMode.ProfitsRising && ActionGameManager.CurrentGalaxy == null)
        {
            ShowProfitsRising();
            Fade(fromRight, MenuDioramaMode.ProfitsRising);
        }
        else
        {
            _homeMode = MenuDioramaMode.Terminus;
            ShowMain();
            Fade(fromRight, MenuDioramaMode.Terminus);
        }
    }

    private static bool _exclusionsShown;

    // Starts the next screen on an empty panel with a title and its scenario detail pane hidden and empty.
    private void Next(string title)
    {
        EnsureInitialized();
        _nextMenu.panel.Clear();
        _nextMenu.panel.Title.text = title;
        _nextMenu.detail.Clear();
        _nextMenu.detail.Title.color = _nextMenu.panel.Title.color;
        _nextMenu.detail.gameObject.SetActive(false);
    }

    public void ShowMain()
    {
        _homeMode = MenuDioramaMode.Terminus;
        Next(TitleSubtitle("aetheria", "terminus"));
        if (ActionGameManager.CurrentGalaxy == null)
        {
            // No run is live: at the title, after death, or after a new run failed to start. A saved run exists only as
            // the run store's SavedGame global.
            var cache = ActionGameManager.CultCache;
            if (ActionGameManager.ModExclusions.Length > 0 && !_exclusionsShown)
            {
                _exclusionsShown = true;
                RefuseMods("Some mods were not loaded", ActionGameManager.ModExclusions);
            }
            var saved = cache.GetGlobal<SavedGame>();
            if (saved == null && cache.AllStoredDocuments.Any(stored => RunSave.IsRunRecord(stored.Descriptor.DocumentType)))
                Debug.Log("run store has no SavedGame; Continue disabled");
            _nextMenu.panel.AddButton("Continue", saved == null ? (Action) null : () =>
            {
                if (Launching) return;
                Galaxy galaxy;
                try
                {
                    RunSave.RequireDesigns(cache, saved);
                    galaxy = new Galaxy(cache, saved, Debug.Log);
                }
                catch (InvalidOperationException error) { Refuse("Cannot continue this run", error.Message); return; }
                LaunchContinue(saved, galaxy);
            });
        }
        _nextMenu.panel.AddButton("New Game",
            () =>
            {
                if (Debug.isDebugBuild)
                {
                    ShowScenarios();
                    Fade(true);
                }
                else
                {
                    Launch(Scenarios.Terminus);
                }
            });
        if (ActionGameManager.CurrentGalaxy == null)
        {
            _nextMenu.panel.AddButton("Profits Rising",
                () =>
                {
                    ShowProfitsRising();
                    Fade(true, MenuDioramaMode.ProfitsRising);
                });
        }
        _nextMenu.panel.AddButton("Settings",
            () =>
            {
                ShowSettings();
                Fade(true);
            });
        _nextMenu.panel.AddButton("Credits",
            () =>
            {
                if (ShowCredits()) Fade(true);
            });
        _nextMenu.panel.AddButton("Quit", Application.Quit);
    }

    public void ShowProfitsRising()
    {
        _homeMode = MenuDioramaMode.ProfitsRising;
        Next(TitleSubtitle("aetheria", "profits rising"));
        _nextMenu.panel.AddButton("Play", () => Launch(Scenarios.ProfitsRising));
        _nextMenu.panel.AddButton("Terminus",
            () =>
            {
                ShowMain();
                Fade(false, MenuDioramaMode.Terminus);
            });
        _nextMenu.panel.AddButton("Settings",
            () =>
            {
                ShowProfitsRisingSettings();
                Fade(true);
            });
        _nextMenu.panel.AddButton("Credits",
            () =>
            {
                if (ShowCredits()) Fade(true);
            });
        _nextMenu.panel.AddButton("Quit", Application.Quit);
    }

    // The third-party attributions the build must show, one button per entry; the selected entry's name, licence and one
    // row per notice line fill the detail pane. The list is Credits.All; this only renders it. The screen follows the
    // New Game screen: list rows are out of automatic navigation, the focused Back button takes Up and Down to step the
    // selection and Cancel to leave, and a click on empty space does not drop that focus.
    // False when the list could not be built and a dialog says why; the menu stays where it was.
    private bool ShowCredits()
    {
        var attribution = Resources.Load<TextAsset>(Credits.NounProjectResource);
        if (attribution == null)
        {
            Refuse("Credits are unavailable", $"{Credits.NounProjectResource} is missing from this build.");
            return false;
        }
        IReadOnlyList<Credit> credits;
        try { credits = Credits.All(attribution.text); }
        catch (InvalidOperationException error)
        {
            Refuse("Credits are unavailable", error.Message);
            return false;
        }
        Next("credits");
        var list = _nextMenu.panel;
        var detail = _nextMenu.detail;
        detail.gameObject.SetActive(true);
        var detailScroll = (detail.Content ?? detail.transform).GetComponentInParent<ScrollRect>(true);
        if (detailScroll != null && detailScroll.verticalScrollbar != null)
        {
            detailScroll.verticalScrollbar.gameObject.SetActive(true);
            detailScroll.verticalScrollbar.navigation = new Navigation { mode = Navigation.Mode.None };
        }
        var focus = new FocusHold();
        var selected = -1;
        Button back = null;
        void Leave()
        {
            FocusHold.Focus(null);
            focus.Release();
            ShowHome(false);
        }
        void Select(int index)
        {
            selected = Mathf.Clamp(index, 0, credits.Count - 1);
            var credit = credits[selected];
            detail.Clear();
            detail.Title.text = list.Title.text;
            detail.Title.color = Color.clear;
            detail.AddProperty(() => credit.Name);
            detail.AddProperty(() => credit.Licence);
            detail.AddSpacer();
            foreach (var line in credit.Notice.Split('\n')) detail.AddProperty(() => line);
            if (detailScroll != null)
            {
                Canvas.ForceUpdateCanvases();
                detailScroll.verticalNormalizedPosition = 1f;
            }
            FocusHold.Focus(back.gameObject);
        }
        for (var i = 0; i < credits.Count; i++)
        {
            var index = i;
            list.AddButton(credits[i].Name, () => Select(index)).Button.navigation = new Navigation { mode = Navigation.Mode.None };
        }
        back = list.AddButton("Back", Leave).Button;
        back.navigation = new Navigation { mode = Navigation.Mode.None };
        back.OnMoveAsObservable().Subscribe(move =>
        {
            if (move.moveDir == MoveDirection.Up) Select(selected - 1);
            else if (move.moveDir == MoveDirection.Down) Select(selected + 1);
        });
        back.OnCancelAsObservable().Subscribe(_ => Leave());
        focus.Hold();
        Select(0);
        return true;
    }

    // New Game: every way to set up a run, each with its brief. A release build lists only the modes; the other ways
    // to set up a run and the test arenas are listed only in editor and development builds.
    private void ShowScenarios()
    {
        Next(TitleSubtitle("new game", "scenarios"));
        var groups = new List<(string label, Scenario[] scenarios)> { ("modes", Scenarios.Modes) };
        if (Debug.isDebugBuild)
        {
            groups.Add(("development", Scenarios.Development));
            groups.Add(("test arenas", Scenarios.Tests));
        }
        ScenarioPicker.Show(_nextMenu.panel, _nextMenu.detail, groups, Launch, () => ShowHome(false), Dialog.Confirm,
            onSelected: s =>
            {
                var mode = MenuDioramaRules.ModeForScenarioId(s?.Id);
                SetDioramaMode(mode, fromRight: mode == MenuDioramaMode.ProfitsRising);
            });
    }

    // The only way into a new run: awaits ShipModShips.Loading, discards any live simulation, then generates, stages,
    // materializes, and seeds standing legs off the main thread inside RunSave.Replace/Beside before handing the
    // prepared run to ARPG. A run that cannot generate or stage rolls back inside RunSave with zero scene change or leak.
    public void Launch(Scenario scenario)
    {
        if (Launching) return;
        var wasActive = gameObject.activeSelf;
        Launching = true;
        try
        {
            if (!wasActive) gameObject.SetActive(true);
            EnsureInitialized();
            var generatorState = "Loading Database Contents";

            Fade(true);
            _nextMenu.panel.gameObject.SetActive(false);
            Dialog.EnsureInitialized();
            Dialog.LockDialog = true;
            Dialog.Clear();
            Dialog.Title.text = "Generating Galaxy";
            Dialog.AddProperty(() => generatorState);
            Dialog.Show();

            StartCoroutine(PaceGalaxyLaunch(scenario, state => generatorState = state));
        }
        catch
        {
            Launching = false;
            if (Dialog != null) Dialog.LockDialog = false;
            if (_initialized && gameObject.activeSelf)
            {
                ShowHome(false);
            }
            else if (!wasActive && gameObject.activeSelf)
            {
                gameObject.SetActive(false);
            }
            throw;
        }
    }

    private void LaunchContinue(SavedGame saved, Galaxy galaxy)
    {
        if (Launching) return;
        EnsureInitialized();
        Launching = true;
        try
        {
            var loaderState = "Materializing zones";

            Fade(true);
            _nextMenu.panel.gameObject.SetActive(false);
            Dialog.EnsureInitialized();
            Dialog.LockDialog = true;
            Dialog.Clear();
            Dialog.Title.text = "Loading Saved Run";
            Dialog.AddProperty(() => loaderState);
            Dialog.Show();

            StartCoroutine(PaceContinueLaunch(saved, galaxy, state => loaderState = state));
        }
        catch
        {
            Launching = false;
            if (Dialog != null) Dialog.LockDialog = false;
            throw;
        }
    }

    private void AbortLaunch(Action showRefusal)
    {
        Launching = false;
        if (Dialog != null) Dialog.LockDialog = false;
        if (ActionGameManager.Instance != null && !ActionGameManager.RunLive)
            ActionGameManager.Instance.EnterShowcase();
        ShowHome(false);
        showRefusal?.Invoke();
    }

    private IEnumerator PaceGalaxyLaunch(
        Scenario scenario,
        Action<string> setState)
    {
        var handedOff = false;
        try
        {
            var loading = ShipModShips.Loading;
            while (!loading.IsCompleted) yield return null;
            if (loading.IsFaulted)
            {
                AbortLaunch(() =>
                {
                    if (loading.Exception.GetBaseException() is ShipModShips.ImportFault fault) RefuseMods("Mod ships failed to load", fault.Faults);
                    else Refuse("Mod ships failed to load", loading.Exception.GetBaseException().Message);
                });
                yield break;
            }

            if (ActionGameManager.DiscardLiveSimulation())
                ActionGameManager.Instance?.DetachDiscardedSimulation();

            var cache = ActionGameManager.CultCache;
            var zoneSettings = Settings.ZoneSettings;
            var planetSettings = Settings.PlanetSettings;
            var startingHull = Settings.StartingHullName;
            var itemManager = new ItemManager(
                RunStart.NoRunSeed,
                cache, new ProvenanceLedger(),
                Settings.GameplaySettings, Debug.Log, modsRoot: ActionGameManager.ModsPath);

            string latestState = null;
            string shownState = null;
            var stage = new GalaxyStage(
                Settings.SectorGenerationSettings,
                Settings.SectorBackgroundSettings,
                Settings.CastBackgroundSettings,
                cache,
                Debug.Log,
                state =>
                {
                    if (!string.IsNullOrEmpty(state)) Volatile.Write(ref latestState, state);
                });
            var failures = new List<string>();
            var preparation = Task.Run(() =>
            {
                Galaxy generated = null;
                RunSave.Simulation begunSimulation = null;
                Func<RunStart.Staged> prepare = () =>
                {
                    generated = RunStart.Generate(scenario, stage);
                    var staged = RunStart.PrepareRun(itemManager, zoneSettings, planetSettings, generated, scenario, startingHull, failures);
                    if (staged == null) return null;
                    RunStart.CompleteRunLegs(itemManager, generated);
                    return staged;
                };
                var prepared = RunStart.Launch(() =>
                {
                    if (scenario.Saved) return RunSave.Replace(cache, prepare);
                    var (started, begun) = RunSave.Beside(cache, prepare);
                    begunSimulation = begun;
                    return started;
                }, failures, Debug.LogException);
                return (generated, prepared, begunSimulation);
            });

            while (!preparation.IsCompleted)
            {
                var next = Volatile.Read(ref latestState);
                if (next != null && !string.Equals(next, shownState, StringComparison.Ordinal))
                {
                    shownState = next;
                    setState(next);
                }
                yield return null;
            }

            if (preparation.IsFaulted)
            {
                Debug.LogException(preparation.Exception);
                AbortLaunch(() => Refuse($"{scenario.Name} could not generate its galaxy", preparation.Exception.GetBaseException().Message));
                yield break;
            }

            var (galaxy, committed, simulation) = preparation.Result;
            if (committed == null)
            {
                if (failures.Count == 0) failures.Add("the start produced no run");
                AbortLaunch(() => Refuse($"{scenario.Name} could not start", string.Join("\n", failures)));
                yield break;
            }

            setState("Done!");
            var preparedRun = new ActionGameManager.PreparedRun
            {
                Galaxy = galaxy,
                ItemManager = itemManager,
                Staged = committed,
                Simulation = simulation,
                Scenario = scenario
            };
            if (ActionGameManager.Instance != null)
            {
                ActionGameManager.Instance.StartPreparedGame(preparedRun);
            }
            else
            {
                ActionGameManager.CurrentGalaxy = galaxy;
                ActionGameManager.PendingRun = preparedRun;
                SceneManager.LoadScene("ARPG");
            }
            handedOff = true;
        }
        finally
        {
            if (!handedOff)
            {
                Launching = false;
                if (Dialog != null) Dialog.LockDialog = false;
            }
        }
    }

    private IEnumerator PaceContinueLaunch(
        SavedGame saved,
        Galaxy galaxy,
        Action<string> setState)
    {
        var handedOff = false;
        try
        {
            var loading = ShipModShips.Loading;
            while (!loading.IsCompleted) yield return null;
            if (loading.IsFaulted)
            {
                AbortLaunch(() =>
                {
                    if (loading.Exception.GetBaseException() is ShipModShips.ImportFault fault) RefuseMods("Mod ships failed to load", fault.Faults);
                    else Refuse("Mod ships failed to load", loading.Exception.GetBaseException().Message);
                });
                yield break;
            }

            if (ActionGameManager.DiscardLiveSimulation())
                ActionGameManager.Instance?.DetachDiscardedSimulation();

            var cache = ActionGameManager.CultCache;
            var zoneSettings = Settings.ZoneSettings;
            var planetSettings = Settings.PlanetSettings;
            var itemManager = new ItemManager(
                RunStart.ItemSeed(galaxy, RunStart.ContinueStep),
                cache, RunSave.Lots(cache),
                Settings.GameplaySettings, Debug.Log, modsRoot: ActionGameManager.ModsPath);

            string latestState = null;
            string shownState = null;
            var materialize = Task.Run(() =>
                RunStart.Materialize(itemManager, zoneSettings, planetSettings, galaxy, state =>
                {
                    if (!string.IsNullOrEmpty(state)) Volatile.Write(ref latestState, state);
                }));

            while (!materialize.IsCompleted)
            {
                var next = Volatile.Read(ref latestState);
                if (next != null && !string.Equals(next, shownState, StringComparison.Ordinal))
                {
                    shownState = next;
                    setState(next);
                }
                yield return null;
            }

            if (materialize.IsFaulted)
            {
                Debug.LogException(materialize.Exception);
                AbortLaunch(() => Refuse("Cannot continue this run", materialize.Exception.GetBaseException().Message));
                yield break;
            }

            setState("Done!");
            var preparedRun = new ActionGameManager.PreparedRun
            {
                Galaxy = galaxy,
                ItemManager = itemManager,
                Saved = saved
            };
            if (ActionGameManager.Instance != null)
            {
                ActionGameManager.Instance.StartPreparedGame(preparedRun);
            }
            else
            {
                ActionGameManager.CurrentGalaxy = galaxy;
                ActionGameManager.PendingRun = preparedRun;
                SceneManager.LoadScene("ARPG");
            }
            handedOff = true;
        }
        finally
        {
            if (!handedOff)
            {
                Launching = false;
                if (Dialog != null) Dialog.LockDialog = false;
            }
        }
    }

    public void Refuse(string title, string reason)
    {
        Debug.LogError($"{title}: {reason}");
        Dialog.EnsureInitialized();
        Dialog.Clear();
        Dialog.Title.text = title;
        Dialog.AddProperty(() => reason);
        Dialog.Show(onCancel: () => { }, cancelText: "OK");
    }

    // Refuse for faults that name mod packages: each distinct package gets a Remove button, the one RemovePackage. The catalog
    // stays as this boot opened it, so the dialog says that removal takes effect at the next launch.
    private readonly HashSet<string> _removedPackages = new();

    public void RefuseMods(string title, ShipModCatalog.Exclusion[] faults)
    {
        // A package moved aside this session stays named but loses its button: this boot's catalog still holds it.
        var open = faults.Where(fault => !_removedPackages.Contains(fault.Package)).ToArray();
        var reason = string.Join("\n", faults.Select(fault => fault.ToString()));
        Debug.LogError($"{title}: {reason}");
        Dialog.EnsureInitialized();
        Dialog.Clear();
        Dialog.Title.text = title;
        Dialog.AddProperty(() => reason);
        foreach (var package in open.Select(fault => fault.Package).Where(package => package != "(all mods)").Distinct())
            Dialog.AddButton($"Remove {package}", () => Remove(title, faults, package));
        Dialog.Show(onCancel: () => { }, cancelText: "OK");
    }

    private void Remove(string title, ShipModCatalog.Exclusion[] faults, string package)
    {
        string destination;
        try { destination = ShipModCatalog.RemovePackage(ActionGameManager.ModsPath, package); }
        catch (Exception error)
        {
            Refuse($"Could not remove {package}", $"{error.Message} Remove it by hand from {ActionGameManager.ModsPath}.");
            return;
        }
        _removedPackages.Add(package);
        var done = $"{package} moved to {destination}. Mods load at launch: restart Aetheria to play without it, or move it back into Mods to reinstall.";
        Debug.Log(done);
        Dialog.Clear();
        Dialog.Title.text = $"Removed {package}";
        Dialog.AddProperty(() => done);
        Dialog.Show(onConfirm: Application.Quit, onCancel: () => { if (faults.Any(fault => fault.Package != "(all mods)" && !_removedPackages.Contains(fault.Package))) RefuseMods(title, faults); }, confirmText: "Quit", cancelText: "OK");
    }

    public void ShowSettings()
    {
        Next("settings");
        _nextMenu.panel.AddButton("Gameplay",
            () =>
            {
                ShowGameplaySettings(() => { ShowSettings(); Fade(false); });
                Fade(true);
            });
        _nextMenu.panel.AddButton("Graphics",
            () =>
            {
                ShowGraphicsSettings(() => { ShowSettings(); Fade(false); });
                Fade(true);
            });
        _nextMenu.panel.AddButton("Input",
            () =>
            {
                ShowInputSettings(() => { ShowSettings(); Fade(false); });
                Fade(true);
            });
        _nextMenu.panel.AddButton("Audio",
            () =>
            {
                ShowAudioSettings(() => { ShowSettings(); Fade(false); });
                Fade(true);
            });
        _nextMenu.panel.AddButton("Back",
            () =>
            {
                ShowMain();
                Fade(false, MenuDioramaMode.Terminus);
            });
    }

    public void ShowProfitsRisingSettings()
    {
        Next(TitleSubtitle("profits rising", "settings"));
        _nextMenu.panel.AddButton("Gameplay",
            () =>
            {
                ShowGameplaySettings(() => { ShowProfitsRisingSettings(); Fade(false); });
                Fade(true);
            });
        _nextMenu.panel.AddButton("Graphics",
            () =>
            {
                ShowGraphicsSettings(() => { ShowProfitsRisingSettings(); Fade(false); });
                Fade(true);
            });
        _nextMenu.panel.AddButton("Input",
            () =>
            {
                ShowInputSettings(() => { ShowProfitsRisingSettings(); Fade(false); });
                Fade(true);
            });
        _nextMenu.panel.AddButton("Audio",
            () =>
            {
                ShowAudioSettings(() => { ShowProfitsRisingSettings(); Fade(false); });
                Fade(true);
            });
        _nextMenu.panel.AddButton("Back",
            () =>
            {
                ShowProfitsRising();
                Fade(false, MenuDioramaMode.ProfitsRising);
            });
    }
    
    private void ShowGameplaySettings(Action onBack)
    {
        Next(TitleSubtitle("gameplay", "settings"));
        _nextMenu.panel.AddField("Name", 
            () => ActionGameManager.PlayerSettings.Name,
            s => ActionGameManager.PlayerSettings.Name = s);
        _nextMenu.panel.AddField("Temperature Unit", 
            () => (int) ActionGameManager.PlayerSettings.GameplaySettings.TemperatureUnit,
            i => ActionGameManager.PlayerSettings.GameplaySettings.TemperatureUnit = (TemperatureUnit) i,
            Enum.GetNames(typeof(TemperatureUnit)));
        _nextMenu.panel.AddField("Significant Digits", 
            () => ActionGameManager.PlayerSettings.GameplaySettings.SignificantDigits,
            i => ActionGameManager.PlayerSettings.GameplaySettings.SignificantDigits = i);
        _nextMenu.panel.AddButton("Back",
            () =>
            {
                ActionGameManager.SavePlayerSettings();
                onBack();
            });
    }

    private void ShowGraphicsSettings(Action onBack)
    {
        Next(TitleSubtitle("graphics", "settings"));
        _nextMenu.panel.AddField("Nebula Quality",
            () => (int)ActionGameManager.PlayerSettings.GraphicsSettings.NebulaQuality,
            i =>
            {
                ActionGameManager.PlayerSettings.GraphicsSettings.NebulaQuality = (Quality)i;
                if (CloudRenderer != null)
                    CloudRenderer.quality = ActionGameManager.PlayerSettings.GraphicsSettings.NebulaQuality;
            },
            Enum.GetNames(typeof(Quality)));
        _nextMenu.panel.AddField("Screen Shake",
            () => ActionGameManager.PlayerSettings.GraphicsSettings.ScreenShake,
            f => ActionGameManager.PlayerSettings.GraphicsSettings.ScreenShake = f,
            0, 1);
        _nextMenu.panel.AddButton("Back",
            () =>
            {
                ActionGameManager.SavePlayerSettings();
                onBack();
            });
    }

    private void ShowInputSettings(Action onBack)
    {
        Next(TitleSubtitle("input", "settings"));
        _nextMenu.panel.AddButton("Back", () => onBack());
    }

    private float _lastAudioPreviewTime = -1f;

    private void PreviewAudioChirp(SfxCue cue, SfxChannel channel)
    {
        float now = Time.unscaledTime;
        if (now - _lastAudioPreviewTime < 0.12f) return;
        _lastAudioPreviewTime = now;
        var sfx = new SfxEvent(cue, channel, default, 0.85f);
        SfxHooks.Emit(in sfx);
    }

    private void ShowAudioSettings(Action onBack)
    {
        Next(TitleSubtitle("audio", "settings"));
        var audio = ActionGameManager.PlayerSettings.AudioSettings;
        if (Application.isPlaying)
            SfxRouter.EnsureInitialized(audio);

        _nextMenu.panel.AddField("Master Volume",
            () => audio.MasterVolume,
            f =>
            {
                audio.MasterVolume = f;
                SfxRouter.Instance?.ApplySettings(audio);
                PreviewAudioChirp(SfxCue.UiSliderTick, SfxChannel.Ui);
            },
            0f, 1f);
        _nextMenu.panel.AddField("Effects Volume",
            () => audio.EffectsVolume,
            f =>
            {
                audio.EffectsVolume = f;
                SfxRouter.Instance?.ApplySettings(audio);
                PreviewAudioChirp(SfxCue.WeaponFireLaserPulse, SfxChannel.Effects);
            },
            0f, 1f);
        _nextMenu.panel.AddField("UI Volume",
            () => audio.UiVolume,
            f =>
            {
                audio.UiVolume = f;
                SfxRouter.Instance?.ApplySettings(audio);
                PreviewAudioChirp(SfxCue.UiClick, SfxChannel.Ui);
            },
            0f, 1f);
        _nextMenu.panel.AddField("Alerts Volume",
            () => audio.AlertsVolume,
            f =>
            {
                audio.AlertsVolume = f;
                SfxRouter.Instance?.ApplySettings(audio);
                PreviewAudioChirp(SfxCue.RadarPingReturn, SfxChannel.Alerts);
            },
            0f, 1f);
        _nextMenu.panel.AddField("Ambience Volume",
            () => audio.AmbienceVolume,
            f =>
            {
                audio.AmbienceVolume = f;
                SfxRouter.Instance?.ApplySettings(audio);
            },
            0f, 1f);
        _nextMenu.panel.AddField("Music Volume",
            () => audio.MusicVolume,
            f =>
            {
                audio.MusicVolume = f;
                SfxRouter.Instance?.ApplySettings(audio);
            },
            0f, 1f);
        _nextMenu.panel.AddField("Mute",
            () => audio.Muted,
            b =>
            {
                audio.Muted = b;
                SfxRouter.Instance?.ApplySettings(audio);
                if (!b) PreviewAudioChirp(SfxCue.UiToggleOn, SfxChannel.Ui);
            });
        _nextMenu.panel.AddButton("Back",
            () =>
            {
                ActionGameManager.SavePlayerSettings();
                onBack();
            });
    }
}
