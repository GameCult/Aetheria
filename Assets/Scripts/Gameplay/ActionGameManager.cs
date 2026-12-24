/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using GameCult.Caching;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Aetheria.Thing;
using Aetheria.UI.HUD;
using Cinemachine;
using MessagePack;
using Newtonsoft.Json;
using TMPro;
using UniRx;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.Serialization;
using UnityEngine.UI;
using CultMath;
using CultMath.UnityBridge;
using UnityEngine.EventSystems;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using Path = System.IO.Path;
using quaternion = CultMath.quaternion;
using Random = UnityEngine.Random;

public class ActionGameManager : MonoBehaviour
{
    // Always check for null if accessing from anywhere that might not be in-game (e.g. menu UI)
    public static ActionGameManager Instance { get; private set; }
    private static DirectoryInfo _gameDataDirectory;
    public static DirectoryInfo GameDataDirectory
    {
        get => _gameDataDirectory ??= new DirectoryInfo(Application.dataPath).Parent.CreateSubdirectory("GameData");
    }

    private static CultCache _cultCache;

    // Mod packages left out of this boot (a bad package, or a name collision), for the main menu to name.
    public static ShipModCatalog.Exclusion[] ModExclusions { get; private set; } = Array.Empty<ShipModCatalog.Exclusion>();

    private static string CatalogPath => Path.Combine(GameDataDirectory.FullName, "Aetheria.cc");
    public static string ModsPath => Path.Combine(GameDataDirectory.FullName, "Mods");
    // Disposable: composed at every boot from the shipped catalog and the mod packages, never authored.
    private static string DerivedCatalogPath => Path.Combine(Application.persistentDataPath, "Aetheria.modded.cc");

    public static CultCache CultCache
    {
        get
        {
            if (_cultCache != null) return _cultCache;

            // All three stores attach once and stay attached until the process exits. The run lifecycle is record-level
            // inside this cache; reopening would replace the catalog instances the galaxy and live entities hold.
            // The catalog is read-only in every build; capturepreset writes through its own cache (Loadouts.Commit) to the
            // shipped file. With mod packages installed the game reads the derived catalog instead.
            var (catalog, excluded) = ShipModCatalog.ResolveCatalog(CatalogPath, DerivedCatalogPath, ModsPath);
            ModExclusions = excluded;
            _cultCache = AetheriaStores.Open(
                catalog,
                runPath: Path.Combine(GameDataDirectory.FullName, "run.cc"),
                playerPath: Path.Combine(GameDataDirectory.FullName, "player.cc"));

            // Mod ship prototypes import asynchronously from here; entering a game waits on ShipModShips.Loading.
            ShipModShips.Preload(_cultCache, ModsPath);

            return _cultCache;
        }
    }

    // The only creator of PlayerSettings: an absent global means first launch, and the defaults are committed.
    public static PlayerSettings PlayerSettings
    {
        get
        {
            var settings = CultCache.GetGlobal<PlayerSettings>();
            if (settings != null) return settings;
            settings = GetDefaultPlayerSettings();
            CultCache.Commit(batch => batch.Upsert(settings));
            return settings;
        }
    }

    public static void SavePlayerSettings()
    {
        var settings = PlayerSettings;
        SfxRouter.Instance?.ApplySettings(settings.AudioSettings);
        CultCache.Commit(batch => batch.Upsert(settings));
    }

    private static PlayerSettings GetDefaultPlayerSettings()
    {
        var settings = new PlayerSettings();
        settings.Name = Environment.UserName;
        settings.InputSettings.ActionBarInputs.Add("<Keyboard>/leftShift");
        settings.InputSettings.ActionBarInputs.Add("<Mouse>/leftButton");
        settings.InputSettings.ActionBarInputs.Add("<Mouse>/rightButton");
        settings.InputSettings.ActionBarInputs.Add("<Mouse>/middleButton");
        for (int i = 1; i < 6; i++) settings.InputSettings.ActionBarInputs.Add($"<Keyboard>/{i}");
        return settings;
    }

    public static Galaxy CurrentGalaxy;
    // Whether a run is live: a failed start and a finished run both clear the galaxy, and the scene's update paths (this
    // manager's, the renderer's) step and draw nothing without one.
    public static bool RunLive => CurrentGalaxy != null;

    // Prepared run handoff built off-main-thread by MainMenu before SceneManager.LoadScene("ARPG") and consumed once
    // by ActionGameManager.Start(). Either Staged (new run) or Saved (Continue) is set, never both.
    public sealed class PreparedRun
    {
        public Galaxy Galaxy;
        public ItemManager ItemManager;
        public RunStart.Staged Staged;
        public SavedGame Saved;
        public RunSave.Simulation Simulation;
        public Scenario Scenario;
    }

    public static PreparedRun PendingRun;

    public GameSettings Settings;
    //public string StarterShipTemplate = "Longinus";
    // The run's credits: seeded from the scenario stage on a new game and from SavedGame on Continue, written by SaveRun.
    [NonSerialized] public int Credits;
    // Presentation scale: the player's own Visibility at which the target panel's VisibilityToTargetFill reads full.
    public float OwnSignatureFullScale = 10;
    // The music last asked for: Update decides it each frame from what the player's own instruments hold and calls
    // PlayMusic only when it changes.
    private MusicType? _music;
    
    [Header("Postprocessing")]
    public float DeathPostTransitionTime;
    public PostProcessVolume DeathPost;
    public PostProcessVolume HeatstrokePost;
    public PostProcessVolume HypothermiaPost;
    public PostProcessVolume SevereHeatstrokePost;
    public PostProcessVolume SevereHypothermiaPost;

    [Header("Scene Links")]
    public GameObject UiRoot;
    public GameObject HelpScreen;
    public InputDisplayLayout InputDisplayLayout;
    public Transform ActionBar;
    public ActionBarSlot ActionBarSlot;
    public Transform EffectManagerParent;
    public ZoneRenderer ZoneRenderer;
    public MenuShowcaseController Showcase;
    public CinemachineVirtualCamera DockCamera;
    public CinemachineVirtualCamera FollowCamera;
    //public SectorRenderer SectorRenderer;
    public SectorMap SectorMap;
    
    [Header("Menu UI")]
    public MainMenu MainMenu;
    public MenuPanel Menu;
    public MapRenderer MenuMap;
    public TradeMenu TradeMenu;
    public InventoryMenu Inventory;
    public InventoryPanel ShipPanel;
    public InventoryPanel TargetShipPanel;
    public ConfirmationDialog Dialog;
    public ContextMenu Context;
    public DropdownMenu Dropdown;
    
    [Header("Gameplay UI")]
    public CanvasGroup GameplayUI;
    public EventLog EventLog;
    public Prototype HostileTargetIndicator;
    public Prototype FriendlyTargetIndicator;
    public PlaceUIElementWorldspace ViewDot;
    public Prototype LockIndicator;
    // Presentation tuning: how far from the ship, toward the locker, the incoming-lock indicator sits.
    public float IncomingLockIndicatorDistance = 30;
    // Presentation tuning: how far from the ship, toward a remembered hostile's bearing, its marker sits; how long a
    // sweep flash takes to fade.
    public float BearingMarkerDistance = 40;
    public float SearchFlashSeconds = .6f;
    public PlaceUIElementWorldspace[] Crosshairs;
    public GameObject HitMarker;
    public float HitMarkerDuration;
    public ThingHudSchematicController HudSchematics;
    public TextMeshProUGUI DebugInfoText;
    
    [Header("Target Indicator")]
    public PlaceUIElementWorldspace TargetIndicator;
    public Image TargetHitpointsFill;
    public Image TargetVisibilityFill;
    public Image VisibilityToTargetFill;
    public Image TargetShieldsBackground;
    public Image TargetShieldsFill;
    public Image TargetShieldsIcon;
    public Color ShieldColor;
    public Color NoShieldColor;
    public Sprite ShieldIcon;
    public Sprite NoShieldIcon;

    //public PlayerInput Input;
    
    private bool _paused;
    private float _time;
    private int _zoomLevelIndex;
    private Entity _currentEntity;

    // private ShipInput _shipInput;
    private float2 _entityYawPitch;
    private float3 _viewDirection;
    // The player's face-the-aim state (Left Shift held, Caps Lock latched); Ship.Turn is its only output.
    private readonly HelmInput _helm = new HelmInput();
    // Seconds a held turn key takes to reach full turn rate.
    public float KeyboardTurnRampTime = .4f;
    // Whether the turn axis was last driven by keys; kept while released so the ramp down still applies.
    private bool _turnDigital;
    private TextMeshProUGUI _faceAimMark;
    private TextMeshProUGUI _targetRockLabel;
    private (HardpointData[] hardpoints, Transform[] barrels, PlaceUIElementWorldspace crosshair)[] _articulationGroups;
    // The outgoing progress indicators on the player's target: one per lock weapon (its Lock, shown only on a hostile target)
    // and one per scanner (its scan Progress, shown on any target: a scan reads no stance).
    private (Func<float> progress, bool hostileOnly, PlaceUIElementWorldspace indicator, Rotate spin)[] _progressIndicators;
    private (PlaceUIElementWorldspace indicator, Rotate spin) _incomingLockIndicator;
    private Dictionary<Entity, VisibleTargetIndicator> _visibleHostileIndicators = new Dictionary<Entity, VisibleTargetIndicator>();
    private Dictionary<Entity, VisibleTargetIndicator> _visibleFriendlyIndicators = new Dictionary<Entity, VisibleTargetIndicator>();
    // Display-only: a marker per remembered hostile (shares HostileTargetIndicator's pool), the Search warnings the last
    // ticks delivered (bearing, zone time; a per-tick buffer), and the sweep flashes drawn from them.
    private readonly Dictionary<Entity, VisibleTargetIndicator> _bearingMarkers = new Dictionary<Entity, VisibleTargetIndicator>();
    private readonly List<(float2 bearing, float time)> _pendingSweeps = new List<(float2, float)>();
    private readonly List<(PlaceUIElementWorldspace indicator, Image image, float2 bearing, float time)> _sweepFlashes =
        new List<(PlaceUIElementWorldspace, Image, float2, float)>();
    private readonly List<Entity> _markerScratch = new List<Entity>();
    private List<IDisposable> _shipSubscriptions = new List<IDisposable>();
    private List<IDisposable> _targetSubscriptions = new List<IDisposable>();
    private readonly Dictionary<EquippedItem, ShotOutcome> _debugLastShots = new Dictionary<EquippedItem, ShotOutcome>();
    private float _severeHeatstrokePhase;
    private bool _uiHidden;
    private bool _menuShown;
    private List<ActionBarSlot> _actionBarSlots = new List<ActionBarSlot>();
    private List<InputAction> _actionBarActions = new List<InputAction>();
    // Each action bar slot's control path, index for index with _actionBarSlots.
    private List<string> _actionBarPaths = new List<string>();
    // Ships whose action bar has been set up: the default weapon-group binding runs once per ship, then the bar is the player's.
    private HashSet<Entity> _actionBarSetUp = new HashSet<Entity>();
    private float _hitMarkerTime;
    private TacticalCommanderInput _commanderInput;
    private Zone _commanderZone;
    private bool _gameplayInitialized;
    private IDisposable _deathFadeSubscription;
    public bool GameplayInitialized => _gameplayInitialized;
    
    public AetheriaInput Input { get; private set; }
    public EquippedDockingBay DockingBay { get; private set; }
    public Entity DockedEntity { get; private set; }
    //if better place, please move
    public Entity TowingStation { get; private set; }

    public ZoneEnvironment CurrentEnvironment
    {
        get
        {
            return Settings.DefaultEnvironment;
        }
    }

    public Entity CurrentEntity
    {
        get => _currentEntity;
        set => _currentEntity = value;
    }
    
    public ItemManager ItemManager { get; private set; }
    public Zone Zone { get; private set; }
    public static SimClock Clock { get; } = SimClock.ForGame();
    private bool _zoneEntered;

    private readonly (float2 direction, string name)[] _directions = {
        (float2(0, 1), "Front"),
        (float2(1, 0), "Right"),
        (float2(-1, 0), "Left"),
        (float2(0, -1), "Rear")
    };

    public DragObject DragObject { get; private set; }
    private Func<DragObject, bool> _endDragCallback;

    private bool IsLaunching => MainMenu != null && MainMenu.Launching;

    private void OnApplicationQuit()
    {
        if (!IsLaunching)
        {
            SaveRun();
            DiscardSimulation();
        }
        SavePlayerSettings();
    }

    // The live simulation (Scenario.Saved false), or null while a saved run or nothing is live. Whether the session is
    // saved is derived from it alone: StartGame consumes the prepared handoff and DiscardLiveSimulation clears it.
    public static RunSave.Simulation Simulation { get; private set; }

    // Removes what the simulation wrote to the run store, so the saved run and the next run never see it.
    // Returns true if a live simulation was discarded.
    public static bool DiscardLiveSimulation()
    {
        if (Simulation == null) return false;
        Simulation.Discard(CultCache);
        Simulation = null;
        return true;
    }

    // Detaches a live simulation whose run-store records were already discarded, leaving Main Menu cleanly in control
    // if the launch that replaced it later aborts.
    public void DetachDiscardedSimulation(bool enterShowcase = false)
    {
        _paused = true;
        ClearAprMatchState();
        HudSchematics?.Clear();
        _commanderInput?.Clear();
        _commanderZone = null;
        _zoneSfxObserver?.Dispose();
        _zoneSfxObserver = null;
        SfxHooks.UpdateFlight(default);
        if (CurrentEntity != null)
        {
            UnbindEntity();
            CurrentEntity = null;
        }
        else if (Input != null)
        {
            DisablePlayerInput();
        }
        DockedEntity = null;
        Zone = null;
        CurrentGalaxy = null;
        if (Menu != null) Menu.gameObject.SetActive(false);
        if (SectorMap != null)
        {
            SectorMap.ClearMap();
            SectorMap.gameObject.SetActive(false);
        }
        if (UiRoot != null) UiRoot.SetActive(false);
        if (MainMenu != null) MainMenu.gameObject.SetActive(true);
        if (enterShowcase) EnterShowcase();
    }

    private void DiscardSimulation() => DiscardLiveSimulation();

    // Wormhole arrival and quit save the run; a dead run has no galaxy, so it is not saved, and a simulation never is.
    public void SaveRun()
    {
        if (IsLaunching) return;
        if (Simulation == null && CurrentGalaxy != null && Zone != null && (DockedEntity ?? CurrentEntity) != null)
        {
            var (game, zones) = RunSave.Capture(CultCache, CurrentGalaxy, Zone, DockedEntity ?? CurrentEntity,
                _actionBarSlots.Select(s => s.Save()).ToArray(), Credits);
            RunSave.Commit(CultCache, game, zones, ItemManager.Lots);
        }
    }

    private ZoneSfxObserver _zoneSfxObserver;
    private AprWaveMatch _aprMatch;
    private string _aprFeedback = string.Empty;
    private int _aprSkippedFlagshipCount;

    private void ClearAprMatchState()
    {
        _aprMatch?.Dispose();
        _aprMatch = null;
        _aprFeedback = string.Empty;
        _aprSkippedFlagshipCount = 0;
        if (_commanderInput != null)
            _commanderInput.RetreatFilter = null;
        HudSchematics?.ClearAprState();
    }

    private void OnDestroy()
    {
        _deathFadeSubscription?.Dispose();
        _deathFadeSubscription = null;
        _aprMatch?.Dispose();
        _aprMatch = null;
    }

    private void OnDisable()
    {
        _deathFadeSubscription?.Dispose();
        _deathFadeSubscription = null;
        _zoneSfxObserver?.Dispose();
        _zoneSfxObserver = null;
        SfxHooks.UpdateFlight(default);
        Input?.Dispose();
        ConsoleController.ClearCommands();
        EntityInstance.ClearWeaponManagers();
    }

    private MenuShowcaseController ResolveShowcase() =>
        Showcase != null ? Showcase : (Showcase = FindFirstObjectByType<MenuShowcaseController>(FindObjectsInactive.Include));

    public void EnterShowcase()
    {
        if (RunLive) return;
        _paused = false;
        if (UiRoot != null) UiRoot.SetActive(false);
        if (MainMenu != null) MainMenu.gameObject.SetActive(true);
        ResolveShowcase()?.EnterShowcase();
    }

    public void StartPreparedGame(PreparedRun prepared)
    {
        if (prepared == null) return;
        ResolveShowcase()?.ExitShowcase();
        _deathFadeSubscription?.Dispose();
        _deathFadeSubscription = null;

        _paused = false;
        Clock.Rate = 1f;
        Clock.Reset();
        ZeroPostProcessWeights();
        if (Dialog != null) Dialog.LockDialog = false;
        MainMenu?.ClearLaunching();
        if (MainMenu != null) MainMenu.gameObject.SetActive(false);
        if (UiRoot != null) UiRoot.SetActive(true);

        CurrentGalaxy = prepared.Galaxy;
        ItemManager = prepared.ItemManager;
        EnsureGameplayInitialized();
        if (ZoneRenderer != null) ZoneRenderer.ItemManager = ItemManager;
        if (SectorMap != null) SectorMap.EnsureInitialized(CurrentGalaxy);
        StartGame(prepared);
    }

    private void ZeroPostProcessWeights()
    {
        if (DeathPost != null) DeathPost.weight = 0f;
        if (HeatstrokePost != null) HeatstrokePost.weight = 0f;
        if (HypothermiaPost != null) HypothermiaPost.weight = 0f;
        if (SevereHeatstrokePost != null) SevereHeatstrokePost.weight = 0f;
        if (SevereHypothermiaPost != null) SevereHypothermiaPost.weight = 0f;
    }

    void Start()
    {
        Instance = this;
        SfxRouter.EnsureInitialized(PlayerSettings.AudioSettings);
        EntityInstance.EffectManagerParent = EffectManagerParent;
        ConsoleController.MessageReceiver = this;

        Input = new AetheriaInput();
        foreach (var action in PlayerSettings.InputSettings.InputActionMap)
            foreach (var binding in action.Value)
                Input.asset[action.Key].ApplyBindingOverride(binding.Key, binding.Value);

        if (InputDisplayLayout != null) InputDisplayLayout.Input = Input.asset;
        Input.Global.Enable();

        Bind(Input.Global.ZoneMap, context =>
        {
            if (!RunLive || CurrentEntity == null) return;
            ToggleMenuTab(MenuTab.Map);
            MenuMap.Position = DrawAhead.Position(CurrentEntity, Clock.Lead).xz;
        });

        Bind(Input.Global.Inventory, context =>
        {
            if (!RunLive) return;
            ToggleMenuTab(MenuTab.Inventory);
        });

        Bind(Input.Global.GalaxyMap, context =>
        {
            if (!RunLive) return;
            ToggleMenuTab(MenuTab.Galaxy);
        });

        Bind(Input.Global.Interact, context =>
        {
            if (!RunLive) return;
            if (EventSystem.current != null && EventSystem.current.currentSelectedGameObject != null && EventSystem.current.currentSelectedGameObject.GetComponent<TMP_InputField>() != null) return;
            if (MainMenu != null && MainMenu.gameObject.activeSelf) return;
            if (CurrentEntity == null)
            {
                SfxHooks.EmitUi(SfxCue.JumpGateInteractFail);
                Dialog.Clear();
                Dialog.Title.text = "Can't undock. You dont have a ship!";
                Dialog.Show();
                Dialog.MoveToCursor();
            }
            else if (CurrentEntity.Parent == null)
            {
                foreach (var wormhole in ZoneRenderer.WormholeInstances.Keys)
                {
                    if (!(length(wormhole.Position - CurrentEntity.Position.xz) < Settings.GameplaySettings.WormholeExitRadius)) continue;
                    if (Simulation != null)
                    {
                        Dialog.Clear();
                        Dialog.Title.text = "Leave the simulation and start a run?";
                        Dialog.Show(onConfirm: LeaveSimulation, onCancel: () => { }, confirmText: "Leave", cancelText: "Stay");
                        Dialog.MoveToCursor();
                        return;
                    }
                    if (wormhole.Exit)
                    {
                        if (!TryWin())
                        {
                            SfxHooks.EmitUi(SfxCue.JumpGateLocked);
                            Dialog.Clear();
                            Dialog.Title.text = $"The exit gate is sealed. {RunGoal.Boss(Zone)?.Name ?? "Its guardian"} holds it shut.";
                            Dialog.Show();
                            Dialog.MoveToCursor();
                        }
                        return;
                    }
                    EnterWormhole(wormhole);
                    return;
                }
                Dock();
            }
            else Undock();
        });

        Bind(Input.Global.MainMenu, context =>
        {
            if (!RunLive) return;
            if (Menu.gameObject.activeSelf)
                ToggleMenuTab(Menu.CurrentTab);
            else
                ToggleFullscreenMenu(MainMenu.gameObject);
        });

        Bind(Input.Global.InputScreen, context =>
        {
            if (!RunLive) return;
            ToggleFullscreenMenu(HelpScreen);
        });

        if (Application.isEditor)
        {
            ConsoleController.AddCommand("captureshowcase", args =>
            {
                var console = ConsoleController.Instance;
                var name = args.Length == 1 ? args[0] : "";
                if (string.IsNullOrWhiteSpace(name) ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    name.Contains("..") || name.Contains("/") || name.Contains("\\"))
                {
                    console.AppendLogLine("usage: captureshowcase <name>");
                    return;
                }
                if (!RunLive || CurrentGalaxy == null || Zone == null || (DockedEntity ?? CurrentEntity) == null)
                {
                    console.AppendLogLine("captureshowcase: enter a live run first");
                    return;
                }
                var showcaseDir = Path.Combine(GameDataDirectory.FullName, "Showcase");
                Directory.CreateDirectory(showcaseDir);
                var targetPath = Path.Combine(showcaseDir, $"{name}.cc");
                var tempPath = Path.Combine(Path.GetTempPath(), $"aetheria-captureshowcase-{Guid.NewGuid():N}.cc");
                try
                {
                    using (var cache = AetheriaStores.Open(CatalogPath, runPath: tempPath))
                    {
                        var (game, zones) = RunSave.Capture(
                            CultCache, CurrentGalaxy, Zone, DockedEntity ?? CurrentEntity,
                            _actionBarSlots.Select(s => s.Save()).ToArray(), Credits);
                        cache.Commit(batch =>
                        {
                            foreach (var z in zones)
                            {
                                if (z.Contents == null) continue;
                                foreach (var orbitRef in z.Contents.Orbits)
                                    if (CultCache.Get(orbitRef) is { } orbitDoc) batch.Upsert(typeof(OrbitData), orbitDoc, orbitRef.Key);
                                foreach (var bodyRef in z.Contents.Planets)
                                    if (CultCache.Get(bodyRef) is { } bodyDoc) batch.Upsert(typeof(BodyData), bodyDoc, bodyRef.Key);
                            }
                        });
                        RunSave.Commit(cache, game, zones, ItemManager.Lots);
                        cache.FlushAsync().GetAwaiter().GetResult();
                    }
                    if (File.Exists(targetPath)) File.Delete(targetPath);
                    File.Move(tempPath, targetPath);
                    console.AppendLogLine($"Showcase '{name}' written to {targetPath}.");
                }
                catch (Exception e)
                {
                    console.AppendLogLine($"captureshowcase failed: {e.Message}");
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            });
        }

        var prepared = PendingRun;
        PendingRun = null;
        if (prepared != null)
            StartPreparedGame(prepared);
        else
            EnterShowcase();
    }

    public void EnsureGameplayInitialized()
    {
        if (_gameplayInitialized) return;
        _gameplayInitialized = true;

        if (HudSchematics != null) HudSchematics.gameObject.SetActive(true);
        if (ActionBar != null) ActionBar.gameObject.SetActive(true);
        if (FollowCamera != null) FollowCamera.gameObject.SetActive(true);
        if (DockCamera != null) DockCamera.gameObject.SetActive(true);
        if (ZoneRenderer != null && ZoneRenderer.MinimapCameras != null)
            foreach (var cam in ZoneRenderer.MinimapCameras)
                if (cam != null && cam.transform.parent != null)
                    cam.transform.parent.gameObject.SetActive(true);
        if (MenuMap != null && MenuMap.MapOverlayCamera != null && MenuMap.MapOverlayCamera.transform.parent != null)
            MenuMap.MapOverlayCamera.transform.parent.gameObject.SetActive(true);
        if (SectorMap != null && SectorMap.InfluenceCamera != null)
            SectorMap.InfluenceCamera.gameObject.SetActive(true);
        var impactFeedback = FindFirstObjectByType<ImpactFeedback>(FindObjectsInactive.Include);
        if (impactFeedback != null) impactFeedback.gameObject.SetActive(true);

        if (ItemManager == null)
        {
            ItemManager = new ItemManager(
                RunStart.NoRunSeed,
                CultCache, RunSave.Lots(CultCache),
                Settings.GameplaySettings, Debug.Log, modsRoot: ModsPath);
        }
        if (ZoneRenderer != null) ZoneRenderer.ItemManager = ItemManager;

        #region Input Handling

        // The latch is the game's own, so it can disagree with the keyboard's Caps Lock light: show it.
        Bind(Input.Player.ToggleFaceAim, context => _helm.Toggle());
        var markParent = GameplayUI != null ? GameplayUI.transform : UiRoot.transform;
        var markObject = new GameObject("Face Aim Mark", typeof(RectTransform));
        markObject.transform.SetParent(markParent, false);
        _faceAimMark = markObject.AddComponent<TextMeshProUGUI>();
        _faceAimMark.text = "FACE AIM";
        _faceAimMark.fontSize = 24;
        _faceAimMark.alignment = TextAlignmentOptions.Center;
        _faceAimMark.raycastTarget = false;
        _faceAimMark.rectTransform.anchorMin = _faceAimMark.rectTransform.anchorMax = new Vector2(.5f, .12f);
        _faceAimMark.rectTransform.sizeDelta = new Vector2(300, 40);
        _faceAimMark.enabled = false;

        _zoomLevelIndex = Settings.DefaultMinimapZoom;
        Bind(Input.Player.MinimapZoom, context =>
        {
            _zoomLevelIndex = (_zoomLevelIndex + 1) % Settings.MinimapZoomLevels.Length;
            ZoneRenderer.MinimapDistance = Settings.MinimapZoomLevels[_zoomLevelIndex];
        });

        // The tactical view is a distinct camera over the grid (ruling tactical-view-distinct-mode): the wheel is one axis
        // from the chase view through a detent into it, and TacticalView the one owner of where on that axis the camera is.
        _tactical = new TacticalView(Settings.TacticalZoomStep, Settings.TacticalBlendStart, Settings.TacticalBlendEnd,
            Settings.TacticalTimeScale, Settings.TacticalFitPerRadius, Settings.DetentResistance, Settings.DetentRelaxTime,
            Settings.ViewEaseTime);
        // The view rig: the chase camera (child 0) and the tactical camera (child 1) mixed by the blend, built here so the
        // scene stays as authored. The mix is a function of the eased distance, not a brain blend on a priority switch.
        var rig = new GameObject("View Rig");
        _viewRig = rig.AddComponent<CinemachineMixingCamera>();
        _viewRig.Priority = FollowCamera.Priority;
        _viewRig.enabled = false;
        FollowCamera.transform.SetParent(rig.transform, false);
        FollowCamera.transform.SetAsFirstSibling();
        FollowCamera.enabled = true;
        var tacticalCamera = new GameObject("Tactical Camera");
        tacticalCamera.transform.SetParent(rig.transform, false);
        _tacticalCamera = tacticalCamera.AddComponent<CinemachineVirtualCamera>();
        _tacticalFade = ScriptableObject.CreateInstance<TacticalFade>();
        _tacticalFade.enabled.Override(true);
        _tacticalFade.Background.Override(Settings.TacticalBackground);
        _tacticalVolume = PostProcessManager.instance.QuickVolume(DeathPost.gameObject.layer, 100f, _tacticalFade);
        _tacticalVolume.weight = 0;
        var schematic = new GameObject("Tactical Schematic Camera");
        schematic.transform.SetParent(ZoneRenderer.MainCamera.transform, false);
        _schematicCamera = schematic.AddComponent<Camera>();
        _schematicCamera.clearFlags = CameraClearFlags.Depth;
        _schematicCamera.depth = ZoneRenderer.MainCamera.depth + 1;
        _schematicCamera.cullingMask = 1 << LayerMask.NameToLayer("Minimap");
        _schematicCamera.enabled = false;
        Bind(Input.Player.Zoom, context =>
        {
            var scroll = context.ReadValue<float>();
            if (scroll == 0 || !Flying) return;
            var was = _tactical.Tactical;
            _tactical.Scroll(-Mathf.Sign(scroll));
            if (_tactical.Tactical != was)
            {
                EnablePlayerInput();
                SfxHooks.EmitUi(_tactical.Tactical ? SfxCue.TacticalViewEnter : SfxCue.TacticalViewExit);
            }
        });
        _commanderInput = gameObject.AddComponent<TacticalCommanderInput>();
        _commanderInput.Initialize(
            (action, performed, canceled) => Bind(action, performed, canceled),
            action => Held(action),
            (InputAction action, out Vector2 value) => TryRead(action, out value),
            Input.Player.TacticalSelect,
            Input.Player.TacticalOrder,
            Input.Player.TacticalRetreat,
            Input.Player.TacticalModifier,
            Input.Player.Point,
            ZoneRenderer.MainCamera,
            () => Flying && _tactical.Tactical && RunLive,
            () => Zone,
            () => CurrentEntity as Ship,
            () => CurrentEntity?.Faction,
            () => Clock.Lead,
            () => (EventSystem.current != null && EventSystem.current.IsPointerOverGameObject()) ||
                  (HudSchematics?.Host?.WantsPointer ?? false));

        Bind(Input.Player.HideUI, context =>
        {
            _uiHidden = !_uiHidden;
            GameplayUI.alpha = _uiHidden ? 0 : 1;
            ActionBar.gameObject.SetActive(!_uiHidden);
        });

        // The switches and the ping are presses on the entity's command, flipped at the next step.
        // Outcomes emit through ZoneSfxObserver so simulation remains the single authority.
        Bind(Input.Player.OverrideShutdown, context => CurrentEntity.Command.ToggleOverrideShutdown());
        Bind(Input.Player.Ping, context => CurrentEntity.Command.Ping());
        Bind(Input.Player.ToggleHeatsinks, context => CurrentEntity.Command.ToggleHeatsinks());
        Bind(Input.Player.ToggleShield, context => CurrentEntity.Command.ToggleShield());

        // Flips the player's own stance on the current target between hostile and neutral. Going
        // neutral mid-fight safes weapons (Weapon.StanceAllowsFire); an unmarked/undetected target
        // reads as non-hostile, so the first press declares hostile. The flip reads the target and its stance when applied,
        // after the step's target presses, so two presses in a step cancel.
        Bind(Input.Player.ToggleStance, context => CurrentEntity.Command.ToggleStance());

        #region Targeting

        // The reticle, nearest, next and previous presses each command a verb; the applier chooses through Entity at the
        // next step (mining target-queries cut): the rule lives with the entity, so the player, the test agent and any
        // director pick alike.
        Bind(Input.Player.TargetReticle, context => { CurrentEntity.Command.Verb(TargetVerb.UnderReticle); SfxHooks.EmitUi(SfxCue.UiClick); });
        Bind(Input.Player.TargetNearest, context => { CurrentEntity.Command.Verb(TargetVerb.NearestEnemy); SfxHooks.EmitUi(SfxCue.UiClick); });
        Bind(Input.Player.TargetNext, context => { CurrentEntity.Command.Verb(TargetVerb.Next); SfxHooks.EmitUi(SfxCue.UiClick); });
        Bind(Input.Player.TargetPrevious, context => { CurrentEntity.Command.Verb(TargetVerb.Previous); SfxHooks.EmitUi(SfxCue.UiClick); });

        // Cut 2 (docs/fire-control-cut.md): steps the aim through the target's schematic rows -- every mount this ship
        // has located, empty or not, minus the ones it saw destroyed. Decides nothing: the entity owns the cycle, applied at
        // the next step.
        Bind(Input.Player.CycleTargetItem, context => { CurrentEntity.Command.CycleAim(); SfxHooks.EmitUi(SfxCue.UiClick); });

        // The tractor is held while its key is: a press and a release each set it. It is not polled, so a key already down when the
        // flight view returns does nothing until it is pressed again, as with fire; Update releases it while the view is tactical.
        Bind(Input.Player.TractorBeam, context => CurrentEntity.Command.Tractor = context.ReadValue<float>(), context => CurrentEntity.Command.Tractor = 0);

        #endregion


        #region Action Bar

        ActionBarSlot createBinding(string controlPath)
        {
            var action = new InputAction(binding: controlPath);
            _actionBarActions.Add(action);
            var slot = Instantiate(ActionBarSlot, ActionBar);
            slot.Binding = null;
            _actionBarSlots.Add(slot);
            _actionBarPaths.Add(controlPath);
            action.started += context => slot.Binding?.Activate();
            action.canceled += context => slot.Binding?.Deactivate();

            var shortName = controlPath.Substring(controlPath.LastIndexOf('/') + 1);
            var sprite = Resources.Load<Sprite>($"Sprites/Input/{shortName}");
            if (sprite != null)
            {
                slot.InputIcon.sprite = sprite;
                slot.InputLabel.gameObject.SetActive(false);
            }
            else
            {
                slot.InputLabel.text = shortName;
                slot.InputIcon.gameObject.SetActive(false);
            }

            slot.PointerEnterTrigger.OnPointerEnterAsObservable().Subscribe(_ =>
            {
                RegisterDragTarget(dragAction =>
                {
                    switch (dragAction)
                    {
                        case EquippedItemDragObject equippedItemDragAction:
                            var trigger = equippedItemDragAction.EquippedItem.GetBehavior<ActivatedBehavior>();
                            if (trigger == null) return false;
                            slot.Binding = new ActionBarGearBinding(CurrentEntity, slot, equippedItemDragAction.EquippedItem, trigger);
                            return true;
                        case ItemInstanceDragObject itemInstanceDragAction:
                            if (!(ItemManager.GetData(itemInstanceDragAction.Item) is ConsumableItemData consumable)) return false;
                            slot.Binding = new ActionBarConsumableBinding(CurrentEntity, slot, consumable);
                            return true;
                        case WeaponGroupDragObject weaponGroupDragAction:
                            slot.Binding = new ActionBarWeaponGroupBinding(CurrentEntity, slot, weaponGroupDragAction.Group);
                            return true;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(dragAction));
                    }
                });
            });
            slot.PointerExitTrigger.OnPointerExitAsObservable().Subscribe(_ =>
            {
                UnregisterDragTarget();
            });
            return slot;
        }

        var bindings = PlayerSettings.InputSettings.ActionBarInputs.OrderBy(i => i)
            .Select(createBinding).ToList();

        #endregion

        #endregion
        
        ConsoleController.AddCommand("revealzones",
            _ =>
            {
                foreach (var zones in CurrentGalaxy.Zones
                    .Where(z=>!CurrentGalaxy.DiscoveredZones.Contains(z))
                    .GroupBy(z=>z.Distance[CurrentGalaxy.Entrance])
                    .OrderBy(g=>g.Key))
                {
                    SectorMap.QueueZoneReveal(zones);
                }
            });
        
        ConsoleController.AddCommand("give",
            args =>
            {
                var itemName = string.Join(" ", args);
                var item = ItemManager.ItemData.GetAll<EquippableItemData>()
                    .FirstOrDefault(itemData => string.Equals(itemData.Name, itemName, StringComparison.InvariantCultureIgnoreCase));
                if (item == null)
                {
                    ConsoleController.Instance.AppendLogLine($"No equippable item named \"{itemName}\"");
                    return;
                }
                if (item is HullData hull)
                {
                    if (hull.HullType != HullType.Ship)
                    {
                        ConsoleController.Instance.AppendLogLine($"Refused: {item.Name} is a {hull.HullType} hull, not a ship");
                        return;
                    }
                    if (DockedEntity == null)
                    {
                        ConsoleController.Instance.AppendLogLine($"Refused: dock to take delivery of a {item.Name}");
                        return;
                    }
                    CommissionShip(ItemManager.CreateInstance(ItemManager.CreateLot(item, default, .95f)) as EquippableItem);
                    ConsoleController.Instance.AppendLogLine($"{item.Name} moored at {DockedEntity.Name}");
                    return;
                }
                if (!_currentEntity.CargoBays.First().TryStore(ItemManager.CreateInstance(ItemManager.CreateLot(item, default, .95f))))
                    ConsoleController.Instance.AppendLogLine($"Refused: no cargo space for {item.Name}");
            });
        
        ConsoleController.AddCommand("trackmissile",
            _ =>
            {
                foreach (var missileManager in FindObjectsByType<GuidedProjectileManager>(FindObjectsSortMode.None))
                {
                    missileManager.OnFireGuided.Where(x => x.source == _currentEntity).Take(1).Subscribe(x =>
                    {
                        FollowCamera.Follow = x.missile.transform;
                        FollowCamera.LookAt = x.target ? x.target : x.missile.transform;
                        x.missile.OnKill += () => FrameFollow(CurrentEntity);
                    });
                }
            });
        
        ConsoleController.AddCommand("spawnturret",
            _ =>
            {
                var nearestFaction = CurrentGalaxy.Factions.MinBy(f => CurrentGalaxy.HomeZones[f].Distance[Zone.GalaxyZone]);

                var loadoutGenerator = new LoadoutGenerator(ref ItemManager.Random, ItemManager, CurrentGalaxy, Zone.GalaxyZone, nearestFaction, .5f);

                var turret = EntitySerializer.Unpack(ItemManager, Zone, loadoutGenerator.GenerateTurretLoadout());
                turret.Position.xz = _currentEntity.Position.xz +
                                     ItemManager.Random.NextFloat2Direction() * ItemManager.Random.NextFloat(50, 500);
                Zone.Admit(turret, piloted: false);
            });
        // "summon" lists the formations; "summon <id>" places one 400 m ahead of the current ship, facing back toward it. The
        // faction rule decides who fights whom: a summon writes no stance.
        ConsoleController.AddCommand("summon",
            args =>
            {
                var console = ConsoleController.Instance;
                if (args.Length == 0)
                {
                    console.AppendLogLine("Formations: " + string.Join(", ", Formations.All.Select(formation => formation.Id)));
                    return;
                }
                var formation = Formations.ById(args[0]);
                if (formation == null)
                {
                    console.AppendLogLine($"No formation \"{args[0]}\"; summon alone lists them");
                    return;
                }
                if (_currentEntity == null || _currentEntity.Parent != null)
                {
                    console.AppendLogLine("Refused: undock first");
                    return;
                }
                var failures = new List<string>();
                var summoned = formation.Summon(ItemManager, Zone, _currentEntity.Position.xz + _currentEntity.Direction * 400, -_currentEntity.Direction, failures);
                foreach (var failure in failures) console.AppendLogLine($"summon {formation.Id}: {failure}");
                if (summoned != null) console.AppendLogLine($"Summoned {formation.Name}: {string.Join(", ", summoned.Select(entity => entity.Name))}");
            });
        // "fly Djinni": a freshly fitted ship of the named hull beside the current one, and you in it. The ship you leave
        // stays where it is, unpiloted.
        ConsoleController.AddCommand("fly",
            args =>
            {
                var hullName = string.Join(" ", args);
                if (_currentEntity == null || _currentEntity.Parent != null)
                {
                    ConsoleController.Instance.AppendLogLine("Refused: undock first");
                    return;
                }
                var generator = new LoadoutGenerator(ref ItemManager.Random, ItemManager, CurrentGalaxy, Zone.GalaxyZone, null, 2);
                var pack = generator.GenerateShipLoadout(data => string.Equals(data.Name, hullName, StringComparison.InvariantCultureIgnoreCase));
                Ship ship;
                if (pack != null) ship = (Ship) EntitySerializer.Unpack(ItemManager, Zone, pack);
                else
                {
                    // An unoffered hull is drawn by nobody; it reaches a ship only through a Loadout (ruling off-market-is-general).
                    var failures = new List<string>();
                    var loadout = ItemManager.ItemData.GetAll<Loadout>().FirstOrDefault(l =>
                        ItemManager.ItemData.Get(l.Hull) is { HullType: HullType.Ship } hull &&
                        string.Equals(hull.Name, hullName, StringComparison.InvariantCultureIgnoreCase));
                    ship = loadout == null ? null : Loadouts.Materialize(ItemManager, Zone, loadout, generator.ChooseProduct, failures) as Ship;
                    if (ship == null)
                    {
                        ConsoleController.Instance.AppendLogLine(failures.Count > 0
                            ? $"Cannot build \"{hullName}\": {string.Join("; ", failures)}"
                            : $"No ship hull named \"{hullName}\" that a maker offers or a Loadout fits");
                        return;
                    }
                }
                ship.IsPlayerShip = true;
                ship.Direction = _currentEntity.Direction;
                ship.Position.xz = _currentEntity.Position.xz + _currentEntity.Direction.Rotate(ItemRotation.Clockwise) * 30;
                ship.Velocity = _currentEntity.Velocity;
                Zone.Admit(ship, piloted: false);
                UnbindEntity(); // or the ship you leave still owns your death
                BindToEntity(ship);
            });
        //Temporary, or not
        ConsoleController.AddCommand("tow", _ => TowShip());

        ConsoleController.AddCommand("leave", _ =>
        {
            if (Simulation == null) Debug.Log("leave: only a simulation can be left; there is no simulation");
            else LeaveSimulation();
        });

        // Manual IFF override for the player's current target, for hand-testing combat.
        // "iff hostile"/"iff neutral" force a stance; "iff clear" restores the derived faction rule.
        ConsoleController.AddCommand("iff", args =>
        {
            var console = ConsoleController.Instance;
            var target = _currentEntity?.Target.Value.Entity;
            if (target == null) { console.AppendLogLine("iff: no target selected"); return; }
            var mode = args.Length > 0 ? args[0] : "";
            if (mode != "hostile" && mode != "neutral" && mode != "clear")
            {
                console.AppendLogLine("usage: iff hostile|neutral|clear");
                return;
            }
            bool? hostile = mode == "hostile" ? true : mode == "neutral" ? false : (bool?) null;
            _currentEntity.Command.Iff(target, hostile);
            console.AppendLogLine($"{target.Name}: {mode} queued; it applies at the next step");
        });

        // Editor only: capturepreset "<name>" [replace] writes the piloted ship as a catalog preset. A multi-word name must
        // be quoted; any other second argument than replace is refused rather than dropped.
        if (Application.isEditor)
            ConsoleController.AddCommand("capturepreset", args =>
            {
                var console = ConsoleController.Instance;
                var name = args.Length > 0 ? args[0] : "";
                var replace = args.Length == 2 && args[1] == "replace";
                if (string.IsNullOrWhiteSpace(name) || args.Length > 2 || args.Length == 2 && !replace)
                {
                    console.AppendLogLine("usage: capturepreset \"<name>\" [replace] (quote a name with spaces)");
                    return;
                }
                if (!(_currentEntity is Ship ship)) { console.AppendLogLine("capturepreset: pilot a ship first"); return; }
                try
                {
                    var written = Loadouts.Commit(CatalogPath, Loadouts.Capture(ItemManager, ship, name), replace);
                    console.AppendLogLine(written
                        ? $"Loadout '{name}' written to {CatalogPath}. This session sees it after the catalog reloads (next launch). " +
                          "Reopen CultCache Studio before saving there: a Studio session opened earlier overwrites captured loadouts."
                        : $"Loadout '{name}' changed on disk since load; nothing written");
                }
                catch (InvalidOperationException e)
                {
                    console.AppendLogLine(e.Message);
                }
            });
    }

    public void BeginDrag(DragObject dragObject)
    {
        this.DragObject = dragObject;
    }

    public void RegisterDragTarget(Func<DragObject, bool> onEndDrag)
    {
        _endDragCallback = onEndDrag;
    }

    public void UnregisterDragTarget()
    {
        _endDragCallback = null;
    }

    public bool EndDrag()
    {
        var success = _endDragCallback?.Invoke(DragObject);
        DragObject = null;
        return success ?? false;
    }

    // Ruling tactical-input-hands-off: the one route every Player and Global action is subscribed and read through. TacticalInput
    // decides per action whether it is live (an unclassified action is not); a press, a release or a read that is not live is
    // dropped, never queued, so the ship holds its last commands. A test scans this file and fails if an action is touched anywhere else.
    private bool Live(InputAction action) => TacticalInput.Live(_tactical, action.actionMap.name, action.name);

    private void Bind(InputAction action, Action<InputAction.CallbackContext> performed, Action<InputAction.CallbackContext> canceled = null)
    {
        action.performed += context => { if (Live(action)) performed(context); };
        if (canceled != null) action.canceled += context => { if (Live(action)) canceled(context); };
    }

    private bool TryRead<T>(InputAction action, out T value) where T : struct
    {
        value = default;
        if (!Live(action)) return false;
        value = action.ReadValue<T>();
        return true;
    }

    private bool Held(InputAction action) => Live(action) && action.IsPressed();

    private InputControl ActiveControl(InputAction action) => Live(action) ? action.activeControl : null;

    // The one writer of the cursor lock and the action bar while playing: the tactical view frees the cursor,
    // middle-drag pans, and left-click/box-select and right-click orders drive TacticalCommanderInput, so the bar is off there.
    // It is re-applied whenever Tactical changes.
    public void EnablePlayerInput()
    {
        Cursor.lockState = _tactical.Tactical ? CursorLockMode.None : CursorLockMode.Locked;
        Input.Player.Enable();
        foreach (var a in _actionBarActions)
            if (_tactical.Tactical) a.Disable(); else a.Enable();
    }

    public void DisablePlayerInput()
    {
        _commanderInput?.CancelDrag();
        Cursor.lockState = CursorLockMode.None;
        Input.Player.Disable();
        foreach (var a in _actionBarActions) a.Disable();
    }

    private void EnterWormhole(Wormhole wormhole)
    {
        if (!(CurrentEntity is Ship ship) || ship.WormholeAnimationInProgress) return;
        ship.EnterWormhole(wormhole.Position);
        WormholeWarpPresenter.Begin(ship, DeathPost.gameObject.layer,
            Mathf.Max(DeathPost.priority, HeatstrokePost.priority, HypothermiaPost.priority,
                SevereHeatstrokePost.priority, SevereHypothermiaPost.priority) + 1);
        ship.OnEnteredWormhole += () =>
        {
            var oldZone = Zone;
            PopulateLevel(wormhole.Target);
            foreach (var zone in wormhole.Target.AdjacentZones)
                CurrentGalaxy.DiscoveredZones.Add(zone);
            SectorMap.QueueZoneReveal(wormhole.Target.AdjacentZones);
            ship.ExitWormhole(Zone.WormholeTo(oldZone.GalaxyZone),
                Settings.GameplaySettings.WormholeExitVelocity * ItemManager.Random.NextFloat2Direction());
            CurrentEntity.Zone = Zone;
            SaveRun();
        };
    }

    // The one way out of a simulation: freezes the live simulation and starts the Terminus run. AL7 puts the pilot pick in front of this call.
    public void LeaveSimulation()
    {
        _paused = true;
        ClearAprMatchState();
        DisablePlayerInput();
        if (UiRoot != null) UiRoot.SetActive(false);
        MainMenu.Launch(Scenarios.Terminus);
    }

    public void RestartProfitsRising()
    {
        _paused = true;
        DisablePlayerInput();
        if (UiRoot != null) UiRoot.SetActive(false);
        ClearAprMatchState();
        HudSchematics?.Clear();
        if (MainMenu == null) return;
        MainMenu.Launch(Scenarios.ProfitsRising);
    }

    public void PopulateLevel(GalaxyZone galaxyZone)
    {
        if (galaxyZone == null) throw new ArgumentNullException(nameof(galaxyZone));
        
        // RunStart.Materialize owns every zone's existence; RegionClock.Enter settles the zone entered, records the sighting
        // of the zone left and writes the visit. The traveller leaves first, so the sighting holds no player.
        var leaving = Zone;
        if (CurrentEntity != null)
        {
            CurrentEntity.Deactivate();
            CurrentEntity.Zone.Remove(CurrentEntity);
        }
        Zone = RegionClock.Enter(CurrentGalaxy, leaving, galaxyZone);
        _zoneEntered = true; // the clock forgets its lead between frames, never inside a step
        PlayMusic(MusicType.Overworld);
        _music = MusicType.Overworld;
        
        Zone.Log = s => Debug.Log($"Zone: {s}");

        if (CurrentEntity != null)
        {
            CurrentEntity.Zone = Zone;
            Zone.Admit(CurrentEntity, piloted: false);
        }
        
        ZoneRenderer.LoadZone(Zone);

        _zoneSfxObserver?.Dispose();
        _zoneSfxObserver = new ZoneSfxObserver(Zone, SfxHooks.LiveSink, () => CurrentEntity, entity => DrawsAt(entity) || entity == CurrentEntity);
        
        if (CurrentEntity != null)
        {
            UnbindEntity();
            BindToEntity(CurrentEntity);
        }
    }

    private void ToggleFullscreenMenu(GameObject menu)
    {
        if (IsLaunching) return;
        if (EventSystem.current != null && EventSystem.current.currentSelectedGameObject != null && EventSystem.current.currentSelectedGameObject.GetComponent<TMP_InputField>() != null) return;
        if (CurrentEntity == null) return;
        if (menu.activeSelf)
        {
            _paused = false;
            menu.SetActive(false);
            UiRoot.SetActive(true);
            SfxHooks.EmitUi(SfxCue.UiMenuClose);
            if (!_menuShown)
            {
                EnablePlayerInput();
                UpdatePlayerPanel();
                UpdateTargetPanel(CurrentEntity.Target.Value);
            }
        }
        else
        {
            _paused = true;
            menu.SetActive(true);
            UiRoot.SetActive(false);
            SfxHooks.EmitUi(SfxCue.UiMenuOpen);
            _menuShown = Menu.gameObject.activeSelf;
            if (!_menuShown) DisablePlayerInput();
        }
    }

    private void ToggleMenuTab(MenuTab tab)
    {
        if (EventSystem.current.currentSelectedGameObject != null && EventSystem.current.currentSelectedGameObject.GetComponent<TMP_InputField>() != null) return;
        if (MainMenu.gameObject.activeSelf) return;
        if (Menu.gameObject.activeSelf && Menu.CurrentTab == tab)
        {
            Menu.gameObject.SetActive(false);
            if (CurrentEntity != null && CurrentEntity.Parent == null)
            {
                EnablePlayerInput();
                UpdatePlayerPanel();
                UpdateTargetPanel(CurrentEntity.Target.Value);
                GameplayUI.gameObject.SetActive(true);
            }
            return;
        }

        DisablePlayerInput();
        Menu.ShowTab(tab);
        GameplayUI.gameObject.SetActive(false);
    }

    // Enters a run prepared off-main-thread by MainMenu: binds scene state, populates the entry zone, queues map reveal,
    // restores action bar on Continue, and emits RunStart. Heavy generation and Materialize never run here.
    private void StartGame(PreparedRun prepared)
    {
        if (prepared == null) return;
        ClearAprMatchState();
        Simulation = prepared.Simulation;
        if (prepared.Staged != null)
        {
            Credits = prepared.Staged.Credits;
            PopulateLevel(CurrentGalaxy.Entrance);
            SectorMap.QueueZoneReveal(CurrentGalaxy.Entrance.AdjacentZones.Prepend(CurrentGalaxy.Entrance));
            BindToEntity(prepared.Staged.Player);
            if (prepared.Scenario?.AprSpec != null)
            {
                var processingKindKey = StationKindData.KeyOf("processing");
                var playerFaction = prepared.Staged.Player?.Faction;
                OrbitalEntity homeStation = null;
                int stationMatches = 0;
                for (int i = 0; i < Zone.Entities.Count; i++)
                {
                    if (Zone.Entities[i] is OrbitalEntity orbital &&
                        orbital.Kind.IsSet() &&
                        orbital.Kind.Key.Equals(processingKindKey) &&
                        (playerFaction == null || ReferenceEquals(orbital.Faction, playerFaction)))
                    {
                        homeStation = orbital;
                        stationMatches++;
                    }
                }
                if (stationMatches != 1)
                {
                    throw new InvalidOperationException($"Expected unique player-owned processing OrbitalEntity in Zone, found {stationMatches}.");
                }

                var initialDefenders = new List<Ship>();
                if (prepared.Staged.Entities != null)
                {
                    for (int i = 0; i < prepared.Staged.Entities.Count; i++)
                    {
                        if (prepared.Staged.Entities[i] is Ship ship &&
                            !ReferenceEquals(ship, prepared.Staged.Player) &&
                            (playerFaction == null || ReferenceEquals(ship.Faction, playerFaction)))
                        {
                            initialDefenders.Add(ship);
                        }
                    }
                }

                _aprMatch = new AprWaveMatch(
                    Zone,
                    homeStation,
                    prepared.Staged.Player,
                    prepared.Scenario.AprSpec,
                    initialDefenders,
                    seed: (int)prepared.Scenario.Seed);
                if (_commanderInput != null)
                    _commanderInput.RetreatFilter = _aprMatch.IsMinionEscort;
            }
            SfxHooks.EmitAlert(SfxCue.RunStart);
        }
        else if (prepared.Saved != null)
        {
            var saved = prepared.Saved;
            Credits = saved.Credits;
            foreach (var group in CurrentGalaxy.DiscoveredZones
                .GroupBy(dz => dz.Distance[CurrentGalaxy.Entrance]))
                SectorMap.QueueZoneReveal(group);
            PopulateLevel(CurrentGalaxy.Zones[saved.CurrentZone]);
            var targetEntity = Zone.Entities[saved.CurrentZoneEntity];
            if (targetEntity is OrbitalEntity orbitalEntity)
            {
                CurrentEntity = targetEntity.Children.First(c => c is Ship { IsPlayerShip: true });
                DoDock(orbitalEntity, orbitalEntity.DockingBays.First());
            }
            else
            {
                BindToEntity(targetEntity);
            }

            for (var i = 0; i < _actionBarSlots.Count; i++)
            {
                _actionBarSlots[i].Restore(saved.ActionBarBindings[i], CurrentEntity);
            }
            SfxHooks.EmitAlert(SfxCue.RunStart);
        }
    }

    public void Dock()
    {
        if (CurrentEntity.Parent != null) return;
        if (CurrentEntity is Ship ship)
        {
            foreach (var entity in Zone.Entities.ToArray())
            {
                if (entity != CurrentEntity && lengthsq(entity.Position.xz - CurrentEntity.Position.xz) <
                    Settings.GameplaySettings.DockingDistance * Settings.GameplaySettings.DockingDistance)
                {
                    var bay = entity.TryDock(ship);
                    if (bay != null)
                    {
                        UnbindEntity();
                        DoDock(entity, bay);
                        return;
                    }
                }
            }
            SfxHooks.EmitUi(SfxCue.DockFail);
        }
    }

    // A ship hull acquired while docked becomes a bare player ship moored at the docked entity. It takes no docking
    // bay: mothballed ships do not need one. Buying from the trade menu and the give command both land here.
    public Ship CommissionShip(EquippableItem hull)
    {
        var ship = new Ship(ItemManager, Zone, hull, ItemManager.GameplaySettings.DefaultEntitySettings) { IsPlayerShip = true };
        ship.SetParent(DockedEntity);
        return ship;
    }

    private void DoDock(Entity entity, EquippedDockingBay dockingBay)
    {
        _commanderInput?.Clear();
        DockedEntity = entity;
        ZoneRenderer.PerspectiveEntity = DockedEntity;
        DockingBay = dockingBay;
        DockCamera.enabled = true;
        _viewRig.enabled = false;
        var orbital = (OrbitalEntity) entity;
        DockCamera.Follow = ZoneRenderer.EntityInstances[orbital].transform;
        var parentOrbit = Zone.Orbits[orbital.OrbitData].Data.Parent.Key;
        var parentOrbitPlanet = Zone.Planets.FirstOrDefault(p => p.Value.Orbit.Key.Equals(parentOrbit)).Key;
        if (parentOrbitPlanet.IsSet() && ZoneRenderer.Planets.ContainsKey(parentOrbitPlanet))
            DockCamera.LookAt = ZoneRenderer.Planets[parentOrbitPlanet].Body.transform;
        else DockCamera.LookAt = ZoneRenderer.ZoneRoot;
        if (entity is OrbitalEntity {CanTow: true})
            TowingStation = entity;
        Menu.ShowTab(MenuTab.Inventory);
    }

    public void Undock()
    {
        if (CurrentEntity.Parent == null) return;
        if (CurrentEntity is Ship ship)
        {
            if (CurrentEntity.GetBehavior<Cockpit>() == null)
            {
                Dialog.Clear();
                Dialog.Title.text = "Can't undock. Missing cockpit component!";
                Dialog.Show();
                Dialog.MoveToCursor();
                SfxHooks.EmitUi(SfxCue.UndockFail);
            }
            else if (CurrentEntity.GetBehavior<Thruster>() == null)
            {
                Dialog.Clear();
                Dialog.Title.text = "Can't undock. Missing thruster component!";
                Dialog.Show();
                Dialog.MoveToCursor();
                SfxHooks.EmitUi(SfxCue.UndockFail);
            }
            else if (CurrentEntity.GetBehavior<Reactor>() == null)
            {
                Dialog.Clear();
                Dialog.Title.text = "Can't undock. Missing reactor component!";
                Dialog.Show();
                Dialog.MoveToCursor();
                SfxHooks.EmitUi(SfxCue.UndockFail);
            }
            else if (CurrentEntity.Parent.TryUndock(ship))
            {
                BindToEntity(ship);
            }
            else
            {
                Dialog.Title.text = "Can't undock. Must empty docking bay!";
                Dialog.Show();
                Dialog.MoveToCursor();
                SfxHooks.EmitUi(SfxCue.UndockFail);
            }
        }
    }

    public void TowShip()
    {
        if (CurrentEntity.Parent != null) return;
        if (CurrentEntity is Ship ship)
        {
            if (Zone.Equals(TowingStation.Zone))
            {
                var distance = (int)length(TowingStation.Position.xz - CurrentEntity.Position.xz);
                CurrentEntity.Position.xz = TowingStation.Position.xz;
                Dock();
                //Debug.Log($"${distance}");
                //payment = distance * TowingZoneRate;
            }
            else
            {
                var distance = Zone.GalaxyZone.Distance[TowingStation.Zone.GalaxyZone];
                PopulateLevel(TowingStation.Zone.GalaxyZone);
                CurrentEntity.Zone = Zone;
                CurrentEntity.Position.xz = TowingStation.Position.xz;
                Dock();
                //Debug.Log($"${distance * 1000}");
                //payment = distance * TowingGalaxyRate;
            }
        }
    }

    private void UnbindEntity()
    {
        foreach (var indicator in _visibleHostileIndicators) Destroy(indicator.Value.gameObject);
        _visibleHostileIndicators.Clear();
        
        foreach (var indicator in _visibleFriendlyIndicators) Destroy(indicator.Value.gameObject);
        _visibleFriendlyIndicators.Clear();

        foreach (var marker in _bearingMarkers.Values) RetireMarker(marker);
        _bearingMarkers.Clear();
        foreach (var flash in _sweepFlashes) RetireFlash(flash.indicator, flash.image);
        _sweepFlashes.Clear();
        _pendingSweeps.Clear();
        
        if(_progressIndicators!=null) foreach(var (_, _, indicator, _) in _progressIndicators)
            indicator.GetComponent<Prototype>().ReturnToPool();
        if(_incomingLockIndicator.indicator != null) _incomingLockIndicator.indicator.GetComponent<Prototype>().ReturnToPool();
        _incomingLockIndicator = default;
        DisablePlayerInput();
        GameplayUI.gameObject.SetActive(false);
        HudSchematics?.Clear();
        
        foreach(var subscription in _shipSubscriptions) subscription.Dispose();
        _shipSubscriptions.Clear();
        _debugLastShots.Clear();
        if (DebugInfoText != null) DebugInfoText.text = "";
    }

    // The weapon group a slot's input fires by default: mouse left, right and middle fire groups 1-3, and number key N fires group N.
    private static int DefaultWeaponGroup(string controlPath) => controlPath switch
    {
        "<Mouse>/leftButton" => 0,
        "<Mouse>/rightButton" => 1,
        "<Mouse>/middleButton" => 2,
        _ when controlPath.StartsWith("<Keyboard>/") && int.TryParse(controlPath.Substring("<Keyboard>/".Length), out var n) && n >= 1 => n - 1,
        _ => -1
    };

    // A new ship's first action bar: each slot's default weapon group when the group has weapons. Gear and consumables the
    // player placed are kept; a slot holding another ship's weapon group is rebound to this ship, or cleared when its default
    // group here is empty.
    private void AutoBindWeaponGroups()
    {
        if (CurrentEntity?.WeaponGroups == null) return;
        for (var i = 0; i < _actionBarSlots.Count; i++)
        {
            var slot = _actionBarSlots[i];
            if (slot.Binding != null && slot.Binding is not ActionBarWeaponGroupBinding) continue;
            var group = DefaultWeaponGroup(_actionBarPaths[i]);
            if (group < 0) continue;
            if (group < CurrentEntity.WeaponGroups.Length && CurrentEntity.WeaponGroups[group].weapons.Any())
                slot.Binding = new ActionBarWeaponGroupBinding(CurrentEntity, slot, group);
            else if (slot.Binding is ActionBarWeaponGroupBinding)
                slot.Binding = null;
        }
    }

    private void BindToEntity(Entity entity)
    {
        // A tractor held through a ship change would stay on for the ship we leave: its release is a press we will no longer see.
        if (CurrentEntity != null) CurrentEntity.Command.Tractor = 0;
        if (!ZoneRenderer.EntityInstances.ContainsKey(entity))
        {
            Debug.LogError($"Attempted to bind to entity {entity.Name}, but SectorRenderer has no such instance!");
            return;
        }
        
        CurrentEntity = entity;
        if (_commanderZone != null && !ReferenceEquals(_commanderZone, entity.Zone))
            _commanderInput?.Clear();
        _commanderZone = entity.Zone;
        _tactical.Reset(entity.Zone.Pack.Radius, BaseFollowDistance(entity), DrawAhead.Position(entity, Clock.Lead).xz);
        DeathPost.weight = 0;
        ZoneRenderer.PerspectiveEntity = CurrentEntity;
        
        Menu.gameObject.SetActive(false);
        DockedEntity = null;
        DockingBay = null;
        DockCamera.enabled = false;
        _viewRig.enabled = true;

        if (length(CurrentEntity.Direction) > .1f)
            _viewDirection = float3(CurrentEntity.Direction.x,0,CurrentEntity.Direction.y);

        EnablePlayerInput();
        GameplayUI.gameObject.SetActive(true);
        ShipPanel.Display(CurrentEntity, true);
        HudSchematics?.ShowShip(CurrentEntity);

        _shipSubscriptions.Add(CurrentEntity.Zone.ShotResolved
            .Where(outcome => outcome.Source == CurrentEntity)
            .Subscribe(outcome => _debugLastShots[outcome.Weapon] = outcome));
        _shipSubscriptions.Add(CurrentEntity.Zone.CargoGained
            .Where(gain => gain.Taker == CurrentEntity)
            .Subscribe(gain =>
            {
                if (EventLog != null) EventLog.LogMessage(HaulFeed.Line(gain, ItemManager), gain.Adrift > 0 ? Color.yellow : Color.white);
            }));
        
        FrameFollow(CurrentEntity);
        _articulationGroups = CurrentEntity.Equipment
            .Where(item => item.Behaviors.Any(x => x.Data is WeaponData && !(x.Data is LauncherData)))
            .GroupBy(item => ZoneRenderer.EntityInstances[CurrentEntity]
                .GetBarrel(item.Hardpoint)
                .GetComponentInParent<ArticulationPoint>()?.Group ?? -1)
            .Select((group, index) => {
                return (
                    group.Select(item => item.Hardpoint).ToArray(),
                    group.Select(item => ZoneRenderer.EntityInstances[CurrentEntity].GetBarrel(item.Hardpoint)).ToArray(),
                    Crosshairs[index]
                );
            }).ToArray();
        
        foreach (var crosshair in Crosshairs)
            crosshair.gameObject.SetActive(false);
        foreach (var group in _articulationGroups)
            group.crosshair.gameObject.SetActive(true);

        // A loaded run's bar is restored after this and replaces it, so a saved setup is never overwritten.
        if (_actionBarSetUp.Add(CurrentEntity))
            AutoBindWeaponGroups();
        
        _shipSubscriptions.Add(CurrentEntity.Target.Subscribe(target =>
        {
            // Clear previous subscriptions related to currently targeted enemy
            foreach(var subscription in _targetSubscriptions)
                subscription.Dispose();
            _targetSubscriptions.Clear();

            UpdateTargetPanel(target);
            var targetEntity = target.Entity;
            if (targetEntity != null)
            {
                if (targetEntity.Shield != null)
                {
                    TargetShieldsBackground.color = new Color(ShieldColor.r, ShieldColor.g, ShieldColor.b, .4f);
                    TargetShieldsIcon.color = ShieldColor;
                    TargetShieldsIcon.sprite = ShieldIcon;
                }
                else
                {
                    TargetShieldsBackground.color = new Color(NoShieldColor.r, NoShieldColor.g, NoShieldColor.b, .4f);
                    TargetShieldsIcon.color = NoShieldColor;
                    TargetShieldsIcon.sprite = NoShieldIcon;
                }
                
                // Subscribe to incoming hits from the player ship to display the hit marker
                _targetSubscriptions.Add(targetEntity.IncomingHit.Where(e => e == CurrentEntity).Subscribe(_ =>
                {
                    HitMarker.SetActive(true);
                    _hitMarkerTime = HitMarkerDuration;
                }));
            }
        }));

        foreach (var hostile in CurrentEntity.VisibleEnemies)
        {
            var indicator = HostileTargetIndicator.Instantiate<VisibleTargetIndicator>();
            _visibleHostileIndicators.Add(hostile, indicator);
        }
        
        _shipSubscriptions.Add(CurrentEntity.VisibleEnemies.ObserveAdd().Subscribe(addEvent =>
        {
            var indicator = HostileTargetIndicator.Instantiate<VisibleTargetIndicator>();
            _visibleHostileIndicators.Add(addEvent.Value, indicator);
        }));
        
        _shipSubscriptions.Add(CurrentEntity.VisibleEnemies.ObserveRemove().Subscribe(removeEvent =>
        {
            _visibleHostileIndicators[removeEvent.Value].GetComponent<Prototype>().ReturnToPool();
            _visibleHostileIndicators.Remove(removeEvent.Value);
        }));

        foreach (var friendly in CurrentEntity.VisibleFriendlies)
        {
            var indicator = FriendlyTargetIndicator.Instantiate<VisibleTargetIndicator>();
            _visibleFriendlyIndicators.Add(friendly, indicator);
        }
        
        _shipSubscriptions.Add(CurrentEntity.VisibleFriendlies.ObserveAdd().Subscribe(addEvent =>
        {
            var indicator = FriendlyTargetIndicator.Instantiate<VisibleTargetIndicator>();
            _visibleFriendlyIndicators.Add(addEvent.Value, indicator);
        }));
        
        _shipSubscriptions.Add(CurrentEntity.VisibleFriendlies.ObserveRemove().Subscribe(removeEvent =>
        {
            _visibleFriendlyIndicators[removeEvent.Value].GetComponent<Prototype>().ReturnToPool();
            _visibleFriendlyIndicators.Remove(removeEvent.Value);
        }));
        
        _shipSubscriptions.Add(CurrentEntity.Death.Subscribe(Die));
        
        var progressSources = CurrentEntity.GetBehaviors<LockWeapon>().Select(x => ((Func<float>) (() => x.Lock), true))
            .Concat(CurrentEntity.GetBehaviors<Scanner>().Select(x => ((Func<float>) (() => x.Progress), false)));
        _progressIndicators = progressSources
            .Select(x =>
            {
                var i = LockIndicator.Instantiate<PlaceUIElementWorldspace>();
                return (x.Item1, x.Item2, i, i.GetComponent<Rotate>());
            }).ToArray();

        var incoming = LockIndicator.Instantiate<PlaceUIElementWorldspace>();
        incoming.gameObject.SetActive(false);
        _incomingLockIndicator = (incoming, incoming.GetComponent<Rotate>());
    }

    private CinemachineFramingTransposer _framingTransposer;
    private CinemachineMixingCamera _viewRig;
    private CinemachineVirtualCamera _tacticalCamera;
    // The grid point the Pan drag holds under the cursor; one gesture's state, nothing else.
    private float2? _grab;
    private TacticalView _tactical;
    private TacticalFade _tacticalFade;
    private PostProcessVolume _tacticalVolume;
    private Camera _schematicCamera;

    // Flying: a ship under the player's hand, not docked. Everything tactical reads 0 otherwise.
    private bool Flying => RunLive && CurrentEntity != null && DockedEntity == null;

    // The one writer of the follow camera's Follow, LookAt and distance for an entity: the distance is
    // the hull's reach (from its centre of mass, where Follow sits) times the authored ratio.
    private void FrameFollow(Entity entity)
    {
        var instance = ZoneRenderer.EntityInstances[entity];
        FollowCamera.LookAt = instance.LookAtPoint;
        FollowCamera.Follow = instance.transform;
        ApplyFraming(entity);
    }

    private float BaseFollowDistance(Entity entity) => Settings.FollowCameraDistancePerReach * Contacts.Radius(entity);

    // The one writer of the follow camera's distance: the eased view distance. It asks ZoneRenderer, the one writer of the
    // far clip, to see the whole zone from there.
    private void ApplyFraming(Entity entity)
    {
        if (_framingTransposer == null)
            _framingTransposer = FollowCamera.GetCinemachineComponent<CinemachineFramingTransposer>();
        var distance = _tactical.Distance;
        _framingTransposer.m_CameraDistance = distance;
        ZoneRenderer.FarClipNeeded = distance + 2 * entity.Zone.Pack.Radius;
    }

    // The one writer of the tactical camera: three-quarters top-down over the view target on the grid surface, the chase
    // view's yaw held, at the eased distance. Its lens is the chase camera's, so the far clip is the one writer's.
    private void PoseTactical()
    {
        var target = _tactical.Target;
        var target3 = new Vector3(target.x, DrawAhead.Height(CurrentEntity.Zone, target, Clock.Lead), target.y);
        var rotation = Quaternion.Euler(Settings.TacticalPitch, _entityYawPitch.x * Mathf.Rad2Deg, 0);
        _tacticalCamera.transform.SetPositionAndRotation(target3 - rotation * Vector3.forward * _tactical.Distance, rotation);
        _tacticalCamera.m_Lens = FollowCamera.m_Lens;
    }

    // Drag: the grid point under the cursor when the button went down stays under it.
    private void PanTarget()
    {
        if (!Held(Input.Player.Pan))
        {
            _grab = null;
            return;
        }
        var height = DrawAhead.Height(CurrentEntity.Zone, _tactical.Target, Clock.Lead);
        TryRead(Input.Player.Point, out Vector2 pointer);
        var ray = ZoneRenderer.MainCamera.ScreenPointToRay(pointer);
        if (!new Plane(Vector3.up, new Vector3(0, height, 0)).Raycast(ray, out var hit)) return;
        var point = ray.GetPoint(hit);
        var ground = float2(point.x, point.z);
        if (_grab is { } grab) _tactical.Pan(grab - ground);
        else _grab = ground;
    }

    // Everything the tactical view shows is read off the eased camera distance: the fade, the rig's mix, the schematic, the
    // map icons' size and the minimap cameras. Time is the Update line that feeds the clock.
    private float TacticalBlend() => Flying ? _tactical.Blend(_tactical.Distance) : 0f;

    private void ShowTactical(float blend)
    {
        _viewRig.SetWeight(0, 1 - blend);
        _viewRig.SetWeight(1, blend);
        _tacticalVolume.weight = blend;
        _schematicCamera.enabled = blend > 0;
        ZoneRenderer.Map.SetTacticalScale(blend > 0 ? _tactical.Distance * Settings.TacticalIconSize : 0);
        ZoneRenderer.Map.SetTacticalSelection(
            blend > 0 ? _commanderInput?.Selected : null,
            blend > 0 ? _commanderInput?.SideShips : null);
        foreach (var camera in ZoneRenderer.MinimapCameras) camera.enabled = blend == 0;

        if (_aprMatch != null)
        {
            UpdateAprHud(blend > 0f);
        }
    }

    // Driver-only (GOAP/Utility/BT) ships populate PilotView separately from Flight;
    // flagship/Minion sightings populate TacticalCommander.GetHostileContacts.
    private void UpdateAprHud(bool isTactical)
    {
        bool stationSelected = false;
        int selectedShipCount = 0;
        int selectedEscortCount = 0;
        bool flagshipSelected = false;
        AprSquadPolicy? uniformPolicy = null;
        bool mixedPolicy = false;
        string orderLabel = "None";

        var selected = _commanderInput?.Selected;
        if (selected != null)
        {
            foreach (var entity in selected)
            {
                if (ReferenceEquals(entity, _aprMatch.HomeStation))
                {
                    stationSelected = true;
                }
                else if (entity is Ship ship)
                {
                    selectedShipCount++;
                    if (_aprMatch.IsFlagship(ship))
                    {
                        flagshipSelected = true;
                    }
                    else if (_aprMatch.IsPlayerDefender(ship))
                    {
                        selectedEscortCount++;
                        AprSquadPolicy policy = _aprMatch.GetShipPolicy(ship);
                        if (!uniformPolicy.HasValue)
                            uniformPolicy = policy;
                        else if (uniformPolicy.Value != policy)
                            mixedPolicy = true;

                        if (policy == AprSquadPolicy.Minion && Zone != null)
                        {
                            var order = Zone.OrderOf(ship);
                            if (order.HasValue && order.Value.Kind != FleetOrderKind.None)
                                orderLabel = order.Value.Kind.ToString();
                        }
                    }
                }
            }
        }

        string policyLabel;
        if (selectedEscortCount == 0 && flagshipSelected)
        {
            policyLabel = "Flagship (manual/skip)";
        }
        else if (mixedPolicy)
        {
            policyLabel = "Mixed";
            orderLabel = "Per-ship";
        }
        else
        {
            AprSquadPolicy p = uniformPolicy ?? AprSquadPolicy.Minion;
            switch (p)
            {
                case AprSquadPolicy.Minion:
                    policyLabel = "Minion (direct orders)";
                    break;
                case AprSquadPolicy.Goap:
                    policyLabel = "GOAP (autonomous, ignores FleetOrder)";
                    orderLabel = "IGNORED (autonomous)";
                    break;
                case AprSquadPolicy.Utility:
                    policyLabel = "Utility (autonomous, ignores FleetOrder)";
                    orderLabel = "IGNORED (autonomous)";
                    break;
                case AprSquadPolicy.BehaviorTree:
                    policyLabel = "BT (autonomous, ignores FleetOrder)";
                    orderLabel = "IGNORED (autonomous)";
                    break;
                default:
                    policyLabel = p.ToString();
                    break;
            }
        }

        AprStationView stationView = (isTactical && stationSelected)
            ? _aprMatch.BuildStationView()
            : null;
        int zoneTimeSec = Zone != null ? (int)Math.Floor(Zone.ExactTime) : 0;

        var aprState = new AprHudState(
            _aprMatch.WaveSnapshot,
            zoneTimeSec,
            isTactical,
            stationSelected,
            selectedShipCount > 0,
            selectedShipCount,
            selectedEscortCount,
            flagshipSelected,
            _aprSkippedFlagshipCount,
            policyLabel,
            orderLabel,
            stationView,
            _aprFeedback);

        HudSchematics?.SetAprState(in aprState, HandleAprHudAction);
    }

    private void HandleAprHudAction(AprHudAction action)
    {
        if (_aprMatch == null) return;

        switch (action.Kind)
        {
            case AprHudActionKind.RetoolFacility:
            {
                var res = _aprMatch.RetoolHomeFacility(action.FacilityOrdinal, action.TargetKey);
                _aprFeedback = res.Succeeded ? "Retooled facility." : res.Message;
                break;
            }
            case AprHudActionKind.BuildShip:
            {
                var ship = _aprMatch.BuildHomeShip(action.TargetKey, out var res);
                _aprFeedback = res.Succeeded ? $"Built {ship?.Name ?? "ship"}." : res.Message;
                break;
            }
            case AprHudActionKind.InstallStationGear:
            {
                var res = _aprMatch.InstallHomeGear(action.TargetKey);
                _aprFeedback = res.Succeeded ? "Installed station gear." : res.Message;
                break;
            }
            case AprHudActionKind.Retreat:
            {
                int issued = _commanderInput != null && _aprMatch.HomeStation != null
                    ? _commanderInput.IssueRetreatOrder(_aprMatch.HomeStation.Position.xz, _aprMatch.IsMinionEscort)
                    : 0;
                _aprFeedback = AprWaveMatch.FormatRetreatFeedback(issued);
                break;
            }
            case AprHudActionKind.SwapPolicy:
            {
                var summary = _aprMatch.SetSquadPolicy(_commanderInput?.Selected, action.Policy);
                _aprSkippedFlagshipCount = summary.SkippedFlagship;
                _aprFeedback = $"Policy {action.Policy}: {summary.Applied} applied" +
                               (summary.SkippedFlagship > 0 ? $" (flagship skipped: {summary.SkippedFlagship})" : string.Empty);
                break;
            }
            case AprHudActionKind.Restart:
            {
                RestartProfitsRising();
                break;
            }
        }
    }

    private void UpdatePlayerPanel()
    {
        ShipPanel.Display(CurrentEntity, true);
        HudSchematics?.ShowShip(CurrentEntity);
    }

    // Mining Cut 3: any target gets the indicator; only a ship target gets the ship panel.
    private void UpdateTargetPanel(TargetRef target)
    {
        TargetIndicator.gameObject.SetActive(!target.IsNone);
        if (TargetShipPanel != null) TargetShipPanel.gameObject.SetActive(false);
        if (TargetShieldsBackground != null && TargetShieldsBackground.transform.parent != null)
            TargetShieldsBackground.transform.parent.gameObject.SetActive(target.Entity != null);
        if (target.Entity != null)
        {
            HudSchematics?.ShowTarget(target.Entity, CurrentEntity);
            ShowTargetRockLabel(null);
        }
        else if (target.Chunk is ChunkId chunk && CurrentEntity != null)
        {
            HudSchematics?.ShowTarget(null, CurrentEntity);
            UpdateRockTargetReadout(chunk);
        }
        else
        {
            HudSchematics?.ShowTarget(null, CurrentEntity);
            ShowTargetRockLabel(null);
        }
    }

    private void UpdateRockTargetReadout(ChunkId chunk)
    {
        var readout = CurrentEntity.ChunkReadout(chunk);
        TargetVisibilityFill.fillAmount = lerp(.25f, .75f, readout.VisibilityFraction);
        TargetHitpointsFill.fillAmount = lerp(.25f, .75f, readout.HealthFraction);
        VisibilityToTargetFill.fillAmount = 0f;
        TargetShieldsFill.fillAmount = 0f;
        ShowTargetRockLabel(readout.FormatLabel());
    }

    // Lazily builds the rock readout label under TargetIndicator on first rock target (no scene or prefab edit).
    private void ShowTargetRockLabel(string text)
    {
        var show = !string.IsNullOrEmpty(text);
        if (_targetRockLabel == null)
        {
            if (!show || TargetIndicator == null) return;
            var child = new GameObject("RockReadoutLabel", typeof(RectTransform));
            child.transform.SetParent(TargetIndicator.transform, false);
            _targetRockLabel = child.AddComponent<TextMeshProUGUI>();
            _targetRockLabel.fontSize = 14;
            _targetRockLabel.alignment = TextAlignmentOptions.Top;
            _targetRockLabel.raycastTarget = false;
            var rect = _targetRockLabel.rectTransform;
            rect.anchorMin = rect.anchorMax = new Vector2(.5f, 0f);
            rect.pivot = new Vector2(.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, -6f);
            rect.sizeDelta = new Vector2(220f, 40f);
        }
        _targetRockLabel.gameObject.SetActive(show);
        if (show && _targetRockLabel.text != text) _targetRockLabel.text = text;
    }

    // The one way a run ends, won or lost: the run is cleared and the main menu returns.
    public void EndRun() => EndRun(enterShowcase: true);

    private void EndRun(bool enterShowcase)
    {
        if (IsLaunching) return;
        _paused = false;
        Clock.Rate = 1f;
        Clock.Reset();
        ClearAprMatchState();
        _commanderInput?.Clear();
        _commanderZone = null;
        _zoneSfxObserver?.Dispose();
        _zoneSfxObserver = null;
        SfxHooks.UpdateFlight(default);
        UnbindEntity();
        CurrentEntity = null;
        DockedEntity = null;
        if (Menu != null) Menu.gameObject.SetActive(false);
        if (SectorMap != null)
        {
            SectorMap.ClearMap();
            SectorMap.gameObject.SetActive(false);
        }
        if (UiRoot != null) UiRoot.SetActive(false);
        ZeroPostProcessWeights();
        Zone = null;
        ZoneRenderer?.ClearZone();
        CurrentGalaxy = null;
        if (Simulation != null) DiscardSimulation();
        else RunSave.Clear(CultCache);
        SavePlayerSettings();
        if (enterShowcase) EnterShowcase();
    }

    // The one way a run is won: RunGoal decides whether the exit is open (read before EndRun clears the galaxy), the
    // caller shows its own refusal.
    private bool TryWin()
    {
        if (!RunGoal.ExitOpen(Zone)) return false;
        SfxHooks.EmitAlert(SfxCue.RunVictory);
        EndRun();
        Dialog.Clear();
        Dialog.Title.text = "You have escaped the Terminus. This was the demo; the whole of it is yet to come.";
        Dialog.Show();
        Dialog.MoveToCursor();
        return true;
    }

    public void Die(CauseOfDeath cause)
    {
        _deathFadeSubscription?.Dispose();
        _deathFadeSubscription = null;
        var deathTime = Time.time;
        SfxHooks.EmitAlert(SfxCue.RunDefeat);
        EndRun(enterShowcase: false);
        if (DeathPostTransitionTime <= 0f || !Application.isPlaying)
        {
            ZeroPostProcessWeights();
            EnterShowcase();
            return;
        }
        _deathFadeSubscription = Observable.EveryUpdate()
            .TakeWhile(_ => Time.time - deathTime < DeathPostTransitionTime)
            .Subscribe(_ =>
                {
                    var t = (Time.time - deathTime) / DeathPostTransitionTime;
                    if (cause == CauseOfDeath.Heatstroke)
                    {
                        if (HeatstrokePost != null) HeatstrokePost.weight = 1 - t;
                        if (SevereHeatstrokePost != null) SevereHeatstrokePost.weight = 1 - t;
                    }
                    else if (cause == CauseOfDeath.Hypothermia)
                    {
                        if (HypothermiaPost != null) HypothermiaPost.weight = 1 - t;
                        if (SevereHypothermiaPost != null) SevereHypothermiaPost.weight = 1 - t;
                    }
                    if (DeathPost != null) DeathPost.weight = t;
                },
                () =>
                {
                    _deathFadeSubscription = null;
                    ZeroPostProcessWeights();
                    EnterShowcase();
                });
    }

    // public void ToggleEditMode()
    // {
    //     _editMode = !_editMode;
    //     FollowCamera.gameObject.SetActive(!_editMode);
    //     TopDownCamera.gameObject.SetActive(_editMode);
    // }
    
    public IEnumerable<EquippedCargoBay> AvailableCargoBays()
    {
        if (CurrentEntity.Parent != null)
        {
            foreach (var bay in CurrentEntity.Parent.DockingBays)
            {
                if (bay.DockedShip.IsPlayerShip) yield return bay;
            }
        }
    }

    public IEnumerable<Entity> AvailableEntities()
    {
        if(DockedEntity != null)
            foreach (var entity in DockedEntity.Children)
            {
                if (entity is Ship { IsPlayerShip: true }) yield return entity;
            }
        else if (CurrentEntity != null)
            yield return CurrentEntity;
    }

    public void PlayMusic(MusicType type)
    {
        // TODO: SFX: Music
    }

    // What the player's own instruments say about combat, nothing a hostile knows: a hostile tracked, a paint on the
    // player, or a remembered hostile the player still has a bearing on (a reveal younger than BearingMemory).
    private void UpdateMusic()
    {
        var combat = CurrentEntity.VisibleEnemies.Count > 0 || CurrentEntity.IncomingPaints.Count > 0;
        combat |= CurrentEntity.RememberedHostiles.Any();
        var type = combat ? MusicType.Combat : MusicType.Overworld;
        if (_music == type) return;
        _music = type;
        PlayMusic(type);
    }

    // An indicator's fill is how far the player's own sensors have resolved the ship from a track toward identifying
    // it (ContactOf.Info over the detection-to-gear span): nothing of what the ship sees of the player.
    private void PlaceFill(VisibleTargetIndicator indicator, Entity subject)
    {
        indicator.Fill.enabled = subject.Active;
        if (!subject.Active) return;
        var settings = Settings.GameplaySettings;
        indicator.Fill.fillAmount = saturate(unlerp(settings.TargetDetectionInfoThreshold, settings.TargetGearInfoThreshold,
            CurrentEntity.ContactOf(subject).Info));
    }

    // Whether an effect drawn at `subject`'s true position may be drawn: the player's own ship, or a ship its
    // instruments track. The one seam for impact and hit effects (follow-up presentation-gated-on-tracked); a bearing
    // alone (Detected without Tracked) places nothing there. No player ship, nothing to gate on.
    public static bool DrawsAt(Entity subject) =>
        Instance == null || Instance.CurrentEntity == null || subject == null || subject == Instance.CurrentEntity ||
        Instance.CurrentEntity.ContactOf(subject).Tracked;

    void Update()
    {
        if (!_gameplayInitialized || !RunLive) return;
        if (Flying)
        {
            _tactical.Tick(Time.unscaledDeltaTime);
            _tactical.Track(DrawAhead.Position(CurrentEntity, Clock.Lead).xz);
            if (_tactical.Tactical)
            {
                PanTarget();
                _commanderInput.TickTactical();
            }
            else
            {
                _grab = null;
                _commanderInput.CancelDrag();
            }
            ApplyFraming(CurrentEntity);
            PoseTactical();
        }
        else
        {
            _commanderInput.CancelDrag();
        }
        var blend = TacticalBlend();
        ShowTactical(blend);
        var paused = _paused || IsLaunching;
        if (paused) _commanderInput.CancelDrag();
        if (!paused)
        {
            _time += Time.deltaTime;
            _hitMarkerTime -= Time.deltaTime;
            if(HitMarker.activeSelf && _hitMarkerTime < 0) HitMarker.SetActive(false);
            // ItemManager.Time = _time;
            if(CurrentEntity !=null && CurrentEntity.Parent==null)
            {
                foreach (var indicator in _visibleHostileIndicators)
                {
                    indicator.Value.gameObject.SetActive(indicator.Key!=CurrentEntity.Target.Value.Entity);
                    indicator.Value.Place.Target = DrawAhead.Position(indicator.Key, Clock.Lead).ToUnity();
                    PlaceFill(indicator.Value, indicator.Key);
                }
                foreach (var indicator in _visibleFriendlyIndicators)
                {
                    indicator.Value.gameObject.SetActive(indicator.Key!=CurrentEntity.Target.Value.Entity);
                    indicator.Value.Place.Target = DrawAhead.Position(indicator.Key, Clock.Lead).ToUnity();
                    PlaceFill(indicator.Value, indicator.Key);
                }
                // The tactical view does not steer: the aim and the chase yaw hold while the mouse pans the view.
                if (TryRead(Input.Player.Look, out Vector2 look))
                {
                    var sensitivity = PlayerSettings.InputSettings.Sensitivity;
                    _entityYawPitch = float2(_entityYawPitch.x + look.x * sensitivity.x, clamp(_entityYawPitch.y + look.y * sensitivity.y, -.45f * PI, .45f * PI));
                    _viewDirection = mul(float3(0, 0, 1), CultMath.float3x3.Euler(float3(_entityYawPitch.yx, 0), RotationOrder.YXZ));
                }
                CurrentEntity.Command.Aim = _viewDirection;
                HeatstrokePost.weight = saturate(unlerp(0, Settings.GameplaySettings.SevereHeatstrokeRiskThreshold, CurrentEntity.Heatstroke));
                var severeHeatstrokeLerp = saturate(unlerp(Settings.GameplaySettings.SevereHeatstrokeRiskThreshold, 1, CurrentEntity.Heatstroke));
                SevereHeatstrokePost.weight =
                    severeHeatstrokeLerp + severeHeatstrokeLerp * (1 - severeHeatstrokeLerp) *
                    max(Settings.HeatstrokePhasingFloor, sin(Time.time * Settings.HeatstrokePhasingFrequency));
                
                _faceAimMark.enabled = _helm.Latched;
                if (CurrentEntity is Ship ship && TryRead(Input.Player.Move, out Vector2 move))
                {
                    ship.Command.Movement = move.ToCultMath();
                    _helm.Held = Held(Input.Player.FaceAim);
                    if (ActiveControl(Input.Player.Turn) is { } turnControl)
                        _turnDigital = turnControl.device is UnityEngine.InputSystem.Keyboard;
                    TryRead(Input.Player.Turn, out float turn);
                    var turnAxis = _helm.TurnAxis(turn, _turnDigital, Time.deltaTime, KeyboardTurnRampTime);
                    ship.Command.Turn = _helm.Demand(_viewDirection.xz, ship.BandedTurn(turnAxis));
                }

                UpdateMusic();
                UpdateFireControlDebug(CurrentEntity.Target.Value);
                var currentTarget = CurrentEntity.Target.Value;
                var target = currentTarget.Entity;
                if (target != null)
                {
                    var threshold = Settings.GameplaySettings.TargetDetectionInfoThreshold;
                    TargetVisibilityFill.fillAmount = lerp(.25f, .75f, (CurrentEntity.ContactOf(target).Info - threshold)/(1-threshold));
                    VisibilityToTargetFill.fillAmount = lerp(.25f, .75f, saturate(CurrentEntity.Visibility / OwnSignatureFullScale));
                    TargetHitpointsFill.fillAmount = lerp(.25f, .75f, target.Hull.Durability / target.EquippedHull.Data.Durability);
                    TargetShieldsFill.fillAmount = target.Shield == null ? 0 : lerp(.25f, .75f, target.Shield.Progress);
                }
                else if (currentTarget.Chunk is ChunkId targetChunk)
                {
                    UpdateRockTargetReadout(targetChunk);
                }

                if (!Live(Input.Player.TractorBeam)) CurrentEntity.Command.Tractor = 0;
            }
        }
        // One clock steps the zone, paused or not: a paused frame feeds it no real time.
        // A zone entered inside a step (a wormhole) ends this frame's stepping: the rest of its steps are the old zone's.
        void EnterNewZone() { if (_zoneEntered) { Clock.Reset(); _zoneEntered = false; } }
        EnterNewZone();
        var steppedZone = Zone;
        Clock.Rate = _tactical.TimeRate(blend);
        Clock.Advance(paused ? 0f : Time.deltaTime, delta =>
        {
            if (Zone != steppedZone) return;
            RegionClock.Step(steppedZone, delta);
            if (_aprMatch != null && ReferenceEquals(steppedZone, _aprMatch.Zone))
                _aprMatch.AfterZoneStep();
            _zoneSfxObserver?.SampleState();
            // A warning lives one tick, so sweeps are collected per tick, never read per frame.
            if (CurrentEntity != null && CurrentEntity.Zone == steppedZone)
                foreach (var warning in CurrentEntity.IncomingPaints)
                    if (warning.Mode == PaintMode.Search) _pendingSweeps.Add((warning.Bearing, steppedZone.Time));
        });
        EnterNewZone();
        if (SfxRouter.Instance != null)
        {
            var cam = Camera.main;
            Vector3 listenerPos = CurrentEntity != null
                ? new Vector3(CurrentEntity.Position.x, CurrentEntity.Position.y, CurrentEntity.Position.z)
                : (cam != null ? cam.transform.position : Vector3.zero);
            Vector3 listenerRight = cam != null ? cam.transform.right : Vector3.right;
            SfxRouter.Instance.UpdateListenerPose(listenerPos, listenerRight);
        }
    }

    private static string ResultLabel(ShotResult result) => result switch
    {
        ShotResult.Hit => "HIT",
        ShotResult.Burst => "BURST",
        _ => "MISS"
    };

    private void UpdateFireControlDebug(TargetRef target)
    {
        if (DebugInfoText == null) return;

        EquippedItem selectedItem = null;
        Weapon selectedWeapon = null;
        foreach (var item in CurrentEntity.Equipment)
        {
            var weapon = item.Behaviors.OfType<Weapon>().FirstOrDefault(x => !(x is LockWeapon));
            if (weapon == null) continue;
            selectedItem = item;
            selectedWeapon = weapon;
            break;
        }

        if (selectedWeapon == null)
        {
            DebugInfoText.text = "FIRE CONTROL\nNo non-lock weapon";
            return;
        }

        // Mining Cut 3: fire control prices ships; a chunk target reads as none there until Cut 4.
        var d = FireControl.Inspect(selectedWeapon, CurrentEntity, target.Entity);
        var pendingLine = "pending: none";
        for (var i = CurrentEntity.Zone.PendingShots.Count - 1; i >= 0; i--)
        {
            var shot = CurrentEntity.Zone.PendingShots[i];
            if (shot.Source != CurrentEntity || shot.Weapon != selectedItem) continue;
            if (shot.Committed)
                pendingLine = $"shot {shot.ShotId}: committed {ResultLabel(shot.Outcome.Result)}";
            else
            {
                var pDeviation = FireControl.DeviationProbability(shot, CurrentEntity.Zone.Time, out var deviation);
                // Cut 12.2 (docs/fire-control-cut.md): retires the inline estimate (shot.PBase * pDeviation),
                // a second, wrong copy of the model now that the target's facing enters at Commit -- this
                // calls the same function Commit itself rolls against (TheHudEstimateIsTheCommitPrice).
                var estimate = FireControl.CommitProbability(shot, CurrentEntity.Zone.Time, out _);
                pendingLine = $"shot {shot.ShotId}: dev {deviation:F1}/{shot.Tracking:F1} x{pDeviation:F3} estimate {estimate:P1}";
            }
            break;
        }

        var lastLine = _debugLastShots.TryGetValue(selectedItem, out var lastShot)
            ? $"last {lastShot.ShotId}: {ResultLabel(lastShot.Result)} cell {lastShot.Cell.x},{lastShot.Cell.y}"
            : "last: none";
        var gates = target.Chunk.HasValue ? "target: chunk"
            : target.Entity == null
            ? "target: none"
            : $"gates designated {d.Designated} arc {d.InArc}";

        // A fused weapon's forecast is its outcome, not a hit chance: the burst point or the refusal.
        var outcomeLine = d.Outcome == FireOutcome.Burst ? $"burst at {d.BurstReach:F0}"
            : d.Outcome == FireOutcome.Refused ? "refused: arming distance exceeds range"
            : $"base {d.PBase:P1}";

        DebugInfoText.text =
            $"FIRE CONTROL - {ItemManager.Title(selectedItem.EquippableItem)}\n" +
            $"{gates}\n" +
            $"range {d.Range:F0} [{d.MinRange:F0}..{d.MaxRange:F0}]\n" +
            $"info {d.Info:F3}/{d.InfoDemandCeiling:F3} sensor {d.PSensor:F3}\n" +
            $"accuracy {d.Accuracy:F3} spread {d.PSpread:F3} hull {d.POnHull:F3}\n" +
            $"precision {d.Precision:F3} tracking {d.Tracking:F1}\n" +
            $"mount {d.AngularVelocity:F1}/{d.TrackingRate:F1} x{d.PMount:F3}\n" +
            $"{outcomeLine}\n" +
            $"{pendingLine}\n" +
            lastLine;
    }

    private void LateUpdate()
    {
        if (!_gameplayInitialized || !RunLive) return;
        // The schematic camera is the game camera's pose and lens, seeing only the map's layer.
        var output = ZoneRenderer.MainCamera;
        _schematicCamera.fieldOfView = output.fieldOfView;
        _schematicCamera.nearClipPlane = output.nearClipPlane;
        _schematicCamera.farClipPlane = output.farClipPlane;
        UpdateTargetIndicators();
    }

    private void UpdateTargetIndicators()
    {
        if (CurrentEntity == null || CurrentEntity.Parent != null) return;

        var lead = Clock.Lead;
        var ownDrawn = DrawAhead.Position(CurrentEntity, lead);
        ViewDot.Target = ZoneRenderer.EntityInstances[CurrentEntity].LookAtPoint.position;
        var target = CurrentEntity.Target.Value;
        if (target.Chunk is ChunkId chunk)
            TargetIndicator.Target = DrawAhead.Chunk(CurrentEntity.Zone, Settings.GameplaySettings, chunk, lead).ToUnity();
        else if (target.Entity != null)
            TargetIndicator.Target = DrawAhead.Position(target.Entity, lead).ToUnity();
        var distance = length(ViewDot.Target.ToCultMath() - ownDrawn);
        // The aim's pitch, applied to each barrel's planar bearing: the crosshair sits where the guns point at the view's
        // elevation, not on the ship's level plane (which is the horizon).
        var aim = CurrentEntity.Aim;
        var aimLevel = length(aim.xz);
        foreach (var (_, barrels, crosshair) in _articulationGroups)
        {
            var averagePosition = Vector3.zero;
            foreach (var barrel in barrels)
            {
                var bearing = new Vector2(barrel.forward.x, barrel.forward.z).normalized;
                averagePosition += barrel.position + new Vector3(bearing.x * aimLevel, aim.y, bearing.y * aimLevel) * distance;
            }
            averagePosition /= barrels.Length;
            crosshair.Target = averagePosition;
        }
        
        foreach (var (progress, hostileOnly, indicator, spin) in _progressIndicators)
        {
            var value = progress();
            var targetEntity = CurrentEntity.Target.Value.Entity;
            var showIndicator = value > .01f && targetEntity != null && (!hostileOnly || CurrentEntity.IsHostileTo(targetEntity));
            indicator.gameObject.SetActive(showIndicator);
            if(showIndicator)
            {
                indicator.Target = DrawAhead.Position(targetEntity, lead).ToUnity();
                ApplyLockProgress(indicator, spin, value);
            }
        }

        // The strongest lock or scan on the player's ship, read only from IncomingPaints (never another ship's LockWeapon or
        // Scanner). A Scan paint's Strength is the scan's progress (ruling scan-is-an-act). Search paints (ping sweeps) are
        // this class's sweep flashes (UpdateSweepFlashes). Same curves as the outgoing indicator, driven by the warning's Strength.
        var warnings = CurrentEntity.IncomingPaints;
        var strongest = -1;
        for (var w = 0; w < warnings.Count; w++)
            if ((warnings[w].Mode is PaintMode.Track or PaintMode.Scan) && (strongest < 0 || warnings[w].Strength > warnings[strongest].Strength)) strongest = w;
        var (incomingIndicator, incomingSpin) = _incomingLockIndicator;
        incomingIndicator.gameObject.SetActive(strongest >= 0);
        if (strongest >= 0)
        {
            var warning = warnings[strongest];
            incomingIndicator.Target = DrawAhead.AtBearing(CurrentEntity, warning.Bearing, IncomingLockIndicatorDistance, lead).ToUnity();
            ApplyLockProgress(incomingIndicator, incomingSpin, warning.Strength);
        }

        UpdateBearingMarkers();
        UpdateSweepFlashes();
    }

    // One marker per remembered hostile (a contact held by a bearing only): at the bearing the book keeps, labelled with the
    // classes it claimed. Never at the subject's position, never read from its gear.
    private void UpdateBearingMarkers()
    {
        var remembered = CurrentEntity.RememberedHostiles.ToList();
        _markerScratch.Clear();
        foreach (var subject in _bearingMarkers.Keys)
            if (!remembered.Contains(subject)) _markerScratch.Add(subject);
        foreach (var subject in _markerScratch)
        {
            RetireMarker(_bearingMarkers[subject]);
            _bearingMarkers.Remove(subject);
        }
        foreach (var subject in remembered)
        {
            if (!_bearingMarkers.TryGetValue(subject, out var marker))
            {
                marker = HostileTargetIndicator.Instantiate<VisibleTargetIndicator>();
                marker.Fill.enabled = false;
                _bearingMarkers.Add(subject, marker);
            }
            marker.gameObject.SetActive(true);
            var bearing = CurrentEntity.ContactOf(subject).Bearing;
            marker.Place.Target = DrawAhead.AtBearing(CurrentEntity, bearing, BearingMarkerDistance, Clock.Lead).ToUnity();
            marker.ShowLabel(string.Join(", ", CurrentEntity.ClaimedClasses(subject).Select(c => c.Name)));
        }
    }

    // A pooled indicator goes back as the next hostile indicator will want it: label hidden, fill restored.
    private static void RetireMarker(VisibleTargetIndicator marker)
    {
        marker.ShowLabel(null);
        marker.Fill.enabled = true;
        marker.GetComponent<Prototype>().ReturnToPool();
    }

    private static void RetireFlash(PlaceUIElementWorldspace indicator, Image image)
    {
        if (image != null) image.color = new Color(image.color.r, image.color.g, image.color.b, 1);
        indicator.GetComponent<Prototype>().ReturnToPool();
    }

    // A ping crossing the player draws one flash toward the pinger, fading over SearchFlashSeconds of zone time.
    private void UpdateSweepFlashes()
    {
        foreach (var (bearing, time) in _pendingSweeps)
        {
            var indicator = LockIndicator.Instantiate<PlaceUIElementWorldspace>();
            ApplyLockProgress(indicator, indicator.GetComponent<Rotate>(), 0); // a pooled lock indicator keeps its last tightening
            _sweepFlashes.Add((indicator, indicator.GetComponentInChildren<Image>(), bearing, time));
        }
        _pendingSweeps.Clear();
        for (var i = _sweepFlashes.Count - 1; i >= 0; i--)
        {
            var (indicator, image, bearing, time) = _sweepFlashes[i];
            var age = Zone.Time - time;
            if (age < 0 || age >= SearchFlashSeconds)
            {
                RetireFlash(indicator, image);
                _sweepFlashes.RemoveAt(i);
                continue;
            }
            indicator.Target = DrawAhead.AtBearing(CurrentEntity, bearing, IncomingLockIndicatorDistance, Clock.Lead).ToUnity();
            if (image != null) image.color = new Color(image.color.r, image.color.g, image.color.b, 1 - age / SearchFlashSeconds);
        }
    }

    // The one lock-indicator curve: outgoing (the player's own lock) and incoming (the warning's strength) both tighten through it.
    private void ApplyLockProgress(PlaceUIElementWorldspace indicator, Rotate spin, float progress)
    {
        indicator.NoiseAmplitude = Settings.GameplaySettings.LockIndicatorNoiseAmplitude * (1 - progress);
        indicator.NoiseFrequency = Settings.GameplaySettings.LockIndicatorFrequency.Evaluate(progress);
        spin.Speed = Settings.GameplaySettings.LockSpinSpeed.Evaluate(progress);
    }
}

public abstract class DragObject{}

public class WeaponGroupDragObject : DragObject
{
    public WeaponGroupDragObject(int group)
    {
        Group = group;
    }

    public int Group { get; }
}

public abstract class ItemDragObject : DragObject
{
    protected ItemDragObject(int2 originCellOffset, ItemInstance item)
    {
        OriginCellOffset = originCellOffset;
        Item = item;
    }

    public ItemInstance Item { get; }
    public int2 OriginCellOffset { get; }
}

public class ItemInstanceDragObject : ItemDragObject
{
    public ItemInstanceDragObject(ItemInstance item, EquippedCargoBay originInventory, int2 originCellOffset) : base(originCellOffset, item)
    {
        OriginInventory = originInventory;
    }

    public EquippedCargoBay OriginInventory { get; }
}

public class EquippedItemDragObject : ItemDragObject
{
    public EquippedItemDragObject(EquippedItem item, Entity originEntity, int2 originCellOffset) : base(originCellOffset, item.EquippableItem)
    {
        EquippedItem = item;
        OriginEntity = originEntity;
    }

    public EquippedItem EquippedItem { get; }
    public Entity OriginEntity { get; }
}
