using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Aetheria.BrokkrSchematics;
using Aetheria.Thing;
using CultMath;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;
using UnityEngine;
using UnityEngine.Rendering;
using static CultMath.math;

namespace Aetheria.UI.HUD
{
    /// <summary>
    /// Single-host Thing v2 HUD controller replacing legacy <c>SchematicDisplay</c> and
    /// <c>SchematicListElement</c>. Renders bottom-left own-ship Brokkr gear schematics + full telemetry
    /// and conditional top-right observer-scoped target schematics inside one persistent fullscreen surface.
    /// </summary>
    [RequireComponent(typeof(ThingHostBehaviour))]
    public sealed class ThingHudSchematicController : MonoBehaviour
    {
        public const string ProviderId = "aetheria.hud.schematics";
        public const string SurfaceLabel = "hud_schematics";
        public const float GlyphPxPerCell = 64f;

        private const string PanelBgToken = "hud.panel.bg";
        private const string PanelBorderToken = "hud.panel.border";
        private const string TargetPanelBgToken = "hud.target.bg";
        private const string TargetPanelBorderToken = "hud.target.border";
        private const string ShieldBadgeToken = "hud.badge.shield";
        private const string HeatsinkBadgeToken = "hud.badge.heatsink";
        private const string OverrideBadgeToken = "hud.badge.override";

        [SerializeField] private GameSettings _settings;
        [SerializeField] private CanvasGroup _gameplayUi;

        private ThingHostBehaviour _host;
        private Entity _player;
        private Entity _target;
        private long _surfaceVersion = 1L;
        private bool _wasHidden = true;

        private readonly List<(EquippedItem item, GearTokenGroup tokens)> _ownRows = new();
        private readonly List<(SchematicRow row, GearTokenGroup tokens)> _targetRows = new();
        private readonly List<ThingThemeColorEntry> _themeBuffer = new();
        private readonly List<ThingThemeColorEntry> _lastSentTheme = new();
        private string _lastStructureSig = string.Empty;
        private string _lastTelemetrySig = string.Empty;
        private string _lastAprSig = string.Empty;
        private long _lastVersionAdmitted;
        private readonly AprCommandRouter _aprCommandRouter = new();
        private bool _hasAprState;
        private AprHudState _aprState;
        private Action<AprHudAction> _onAprAction;
        private bool _subscribedOutbound;

        public ThingHostBehaviour Host => _host;
        public bool HasTargetPanel { get; private set; }
        public int OwnRowCount => _ownRows.Count;
        public int TargetRowCount => _targetRows.Count;

        void Awake()
        {
            _host = GetComponent<ThingHostBehaviour>();
        }

        void OnEnable()
        {
            if (_host == null) _host = GetComponent<ThingHostBehaviour>();
            if (_host != null && !_subscribedOutbound)
            {
                _host.OutboundCommand += HandleOutboundCommand;
                _subscribedOutbound = true;
            }
            RefreshNow(forceStructure: true);
        }

        void OnDisable()
        {
            if (_host != null && _subscribedOutbound)
            {
                _host.OutboundCommand -= HandleOutboundCommand;
                _subscribedOutbound = false;
            }
            _aprCommandRouter.Clear();
        }

        public void SetAprState(in AprHudState state, Action<AprHudAction> onAction)
        {
            _hasAprState = true;
            _aprState = state;
            _onAprAction = onAction;
            RefreshNow(forceStructure: false);
        }

        public void ClearAprState()
        {
            _hasAprState = false;
            _aprState = default;
            _onAprAction = null;
            _lastAprSig = string.Empty;
            _aprCommandRouter.Clear();
            RefreshNow(forceStructure: true);
        }

        private void HandleOutboundCommand(byte[] wireBytes)
        {
            if (_host == null || wireBytes == null || wireBytes.Length == 0)
                return;

            _aprCommandRouter.HandleInvocationWire(wireBytes, out string recordKey, out byte[] resultPayload);
            _host.AdmitResult(ProviderId, recordKey, resultPayload);
        }

        public void Configure(GameSettings settings, CanvasGroup gameplayUi)
        {
            _settings = settings;
            _gameplayUi = gameplayUi;
        }

        public void ShowShip(Entity player)
        {
            _player = player;
            RefreshNow(forceStructure: false);
        }

        public void ShowTarget(Entity target, Entity player = null)
        {
            if (player != null) _player = player;
            _target = target;
            RefreshNow(forceStructure: false);
        }

        public void Clear()
        {
            _player = null;
            _target = null;
            RefreshNow(forceStructure: true);
        }

        void Update()
        {
            RefreshNow(forceStructure: false);
        }

        public void RefreshNow(bool forceStructure)
        {
            if (_host == null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return;

            bool hudHidden = (_player == null && !_hasAprState) ||
                             (_gameplayUi != null && (!_gameplayUi.gameObject.activeInHierarchy || _gameplayUi.alpha <= 0.01f));

            if (hudHidden)
            {
                if (!_wasHidden || forceStructure)
                {
                    _wasHidden = true;
                    _ownRows.Clear();
                    _targetRows.Clear();
                    HasTargetPanel = false;
                    _lastStructureSig = string.Empty;
                    _lastTelemetrySig = string.Empty;
                    _lastAprSig = string.Empty;
                    _aprCommandRouter.Clear();
                    SendThemeColorsIfDirty(BuildEmptyThemePalette());
                    _host.AdmitSurface(BuildEmptyDocument(++_surfaceVersion), show: true);
                }
                return;
            }

            _wasHidden = false;
            var ownItems = CollectOwnEquipment(_player);
            var targetRows = (_player != null && _target != null) ? _player.SchematicRows(_target).ToList() : null;

            string structureSig = ComputeStructureSignature(_player, ownItems, _target, targetRows);
            string telemetrySig = ComputeTelemetrySignature(_player, ownItems, _target, targetRows, _settings);
            string aprSig = _hasAprState ? _aprState.ComputeSignature() : string.Empty;

            if (forceStructure || structureSig != _lastStructureSig || telemetrySig != _lastTelemetrySig || aprSig != _lastAprSig || _lastVersionAdmitted == 0)
            {
                _lastStructureSig = structureSig;
                _lastTelemetrySig = telemetrySig;
                _lastAprSig = aprSig;
                RebuildSlotLists(ownItems, targetRows);

                UpdateThemeColorsInternal();
                var surface = BuildSurface(
                    ++_surfaceVersion,
                    _player,
                    _ownRows,
                    _target,
                    _targetRows,
                    _settings,
                    _hasAprState ? (AprHudState?)_aprState : null,
                    _onAprAction);
                _aprCommandRouter.Record(surface);
                _lastVersionAdmitted = _surfaceVersion;
                _host.AdmitSurface(surface.Document, show: true);
            }
            else
            {
                UpdateThemeColorsInternal();
            }
        }

        private void UpdateThemeColorsInternal()
        {
            CollectThemeColors(
                _player,
                _ownRows,
                _targetRows,
                Time.unscaledTime,
                _themeBuffer);
            if (_hasAprState)
            {
                ThingAprOverlay.AppendThemeColors(_themeBuffer);
            }
            SendThemeColorsIfDirty(_themeBuffer);
        }

        private void SendThemeColorsIfDirty(IReadOnlyList<ThingThemeColorEntry> next)
        {
            if (ThemeColorsMatch(_lastSentTheme, next))
                return;

            _lastSentTheme.Clear();
            for (int i = 0; i < next.Count; i++)
                _lastSentTheme.Add(next[i]);
            _host.UpdateThemeColors(next);
        }

        private static bool ThemeColorsMatch(IReadOnlyList<ThingThemeColorEntry> a, IReadOnlyList<ThingThemeColorEntry> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal)) return false;
                var ca = a[i].Color;
                var cb = b[i].Color;
                if (ca.r != cb.r || ca.g != cb.g || ca.b != cb.b || ca.a != cb.a) return false;
            }
            return true;
        }

        private void RebuildSlotLists(List<EquippedItem> ownItems, List<SchematicRow> targetRows)
        {
            _ownRows.Clear();
            for (int i = 0; i < ownItems.Count; i++)
                _ownRows.Add((ownItems[i], new GearTokenGroup($"own.{i}")));

            _targetRows.Clear();
            if (targetRows != null)
            {
                for (int i = 0; i < targetRows.Count; i++)
                    _targetRows.Add((targetRows[i], new GearTokenGroup($"tgt.{i}")));
            }
            HasTargetPanel = _target != null;
        }

        public static List<EquippedItem> CollectOwnEquipment(Entity player)
        {
            var result = new List<EquippedItem>();
            if (player == null) return result;
            foreach (var item in player.Equipment)
            {
                if (item?.Data != null)
                    result.Add(item);
            }
            return result;
        }

        public static SurfaceDocument BuildEmptyDocument(long version = 1L)
        {
            var surface = ProviderSurface.Define(
                ProviderId,
                SurfaceLabel,
                version,
                "HUD Schematics",
                ui =>
                {
                    ui.Box(_ => { }, new LayoutStyle
                    {
                        Width = Dim.Percent(100),
                        Height = Dim.Percent(100),
                    }, id: "hud-root-empty");
                },
                ThingWire.Default);
            return surface.Document;
        }

        public static SurfaceDocument BuildDocument(
            long version,
            Entity player,
            IReadOnlyList<(EquippedItem item, GearTokenGroup tokens)> ownRows,
            Entity target,
            IReadOnlyList<(SchematicRow row, GearTokenGroup tokens)> targetRows,
            GameSettings settings = null)
        {
            return BuildSurface(version, player, ownRows, target, targetRows, settings, null, null).Document;
        }

        public static ProviderSurface BuildSurface(
            long version,
            Entity player,
            IReadOnlyList<(EquippedItem item, GearTokenGroup tokens)> ownRows,
            Entity target,
            IReadOnlyList<(SchematicRow row, GearTokenGroup tokens)> targetRows,
            GameSettings settings = null,
            AprHudState? aprState = null,
            Action<AprHudAction> onAprAction = null)
        {
            var surface = ProviderSurface.Define(
                ProviderId,
                SurfaceLabel,
                version,
                "HUD Schematics",
                ui =>
                {
                    ui.Box(root =>
                    {
                        if (player != null)
                        {
                            BuildPlayerPanel(root, player, ownRows, settings);
                        }
                        if (player != null && target != null && targetRows != null)
                        {
                            BuildTargetPanel(root, player, target, targetRows);
                        }
                        if (aprState.HasValue)
                        {
                            AprHudState state = aprState.Value;
                            ThingAprOverlay.BuildOverlay(root, in state, onAprAction);
                        }
                    },
                    new LayoutStyle
                    {
                        Width = Dim.Percent(100),
                        Height = Dim.Percent(100),
                        Position = new PositionRelative(),
                    },
                    id: "hud-root");
                },
                ThingWire.Default);
            return surface;
        }

        private static void BuildPlayerPanel(
            UiBuilder root,
            Entity player,
            IReadOnlyList<(EquippedItem item, GearTokenGroup tokens)> ownRows,
            GameSettings settings)
        {
            var hull = player.Hull;
            var hullData = hull != null ? player.ItemManager?.GetData(hull) : null;
            float hullFrac = (hull != null && hullData != null && hullData.Durability > 0f)
                ? saturate(hull.Durability / hullData.Durability)
                : 1f;

            var cockpit = player.GetBehavior<Cockpit>();
            var reactor = player.GetBehavior<Reactor>();
            var capacitors = player.GetBehaviors<Capacitor>().ToArray();
            var radiators = player.GetBehaviors<Radiator>().ToArray();
            var heatStorages = player.GetBehaviors<HeatStorage>().ToArray();
            var cargoBays = player.CargoBays.ToArray();

            string energyText;
            if (capacitors.Length == 0)
            {
                float draw = reactor?.Draw ?? 0f;
                energyText = $"ENG {draw:0}";
            }
            else
            {
                float charge = capacitors.Sum(c => c.Charge);
                float cap = capacitors.Sum(c => c.Capacity);
                float draw = reactor?.Draw ?? 0f;
                energyText = $"ENG {(int)charge}/{(int)cap} (+{(int)draw})";
            }

            string radText = FormatTempRange(radiators.Length,
                i => radiators[i].RadiatorTemperature);
            string hstText = FormatTempRange(heatStorages.Length,
                i => heatStorages[i].Item.Temperature);
            string crgText = FormatTempRange(cargoBays.Length,
                i => cargoBays[i].Temperature);
            string ckpText = cockpit != null ? $"{ToCelsius(cockpit.Item.Temperature)}C" : "N/A";

            string riskText = string.Empty;
            if (cockpit != null)
            {
                float hypoT = settings != null ? settings.GameplaySettings.HypothermiaTemperature : 273f;
                float heatT = settings != null ? settings.GameplaySettings.HeatstrokeTemperature : 330f;
                float lim = saturate(unlerp(hypoT, heatT, cockpit.Item.Temperature));
                riskText = $"HS {(int)(player.Heatstroke * 100f)}%  HY {(int)(player.Hypothermia * 100f)}%  LIM {(int)(lim * 100f)}%";
            }

            int sensorPct = (int)((player.Sensor?.Cooldown ?? 0f) * 100f);
            int vis = (int)player.Visibility;

            root.Box(panel =>
            {
                panel.Row(hdr =>
                {
                    hdr.Text($"{player.Name} // HULL {(int)(hullFrac * 100f)}%", TextToken.Body, wrap: false, id: "own-hdr-hull");
                    hdr.Spacer(grow: 1, id: "own-hdr-sp");
                    hdr.Box(b => b.Text("SHD", TextToken.Body, wrap: false, id: "own-shd-t"),
                        new LayoutStyle { Padding = Pad.Symmetric(4, 1), Background = new SolidFill(ColorToken.Custom(ShieldBadgeToken)), Radii = CornerRadii.Uniform(3) }, id: "own-shd");
                    hdr.Box(b => b.Text("HS", TextToken.Body, wrap: false, id: "own-hs-t"),
                        new LayoutStyle { Padding = Pad.Symmetric(4, 1), Background = new SolidFill(ColorToken.Custom(HeatsinkBadgeToken)), Radii = CornerRadii.Uniform(3) }, id: "own-hs");
                    hdr.Box(b => b.Text("OVR", TextToken.Body, wrap: false, id: "own-ovr-t"),
                        new LayoutStyle { Padding = Pad.Symmetric(4, 1), Background = new SolidFill(ColorToken.Custom(OverrideBadgeToken)), Radii = CornerRadii.Uniform(3) }, id: "own-ovr");
                }, new LayoutStyle { Gap = 6, AlignItems = new ItemAlignCenter() }, id: "own-hdr");

                panel.Text($"{energyText}  |  SNS {sensorPct}%  VIS {vis}", TextToken.Body, wrap: false, id: "own-tel-1");
                panel.Text($"CKP {ckpText}  RAD {radText}  HST {hstText}  CRG {crgText}", TextToken.Body, wrap: false, id: "own-tel-2");
                if (!string.IsNullOrEmpty(riskText))
                    panel.Text(riskText, TextToken.Body, wrap: false, id: "own-tel-risk");

                panel.Column(list =>
                {
                    for (int i = 0; i < ownRows.Count; i++)
                    {
                        var (item, tokens) = ownRows[i];
                        var rot = item.EquippableItem?.Rotation ?? ItemRotation.None;
                        var maker = (item.EquippableItem != null && item.ItemManager != null)
                            ? item.ItemManager.Brand(item.EquippableItem).Maker
                            : null;
                        var drawing = BrokkrGearCatalog.Build(item.Data, rot, maker?.ShortName);

                        string line1 = FormatOwnRowTitle(item);
                        string line2 = FormatOwnRowTelemetry(item);

                        int idx = i;
                        list.Row(row =>
                        {
                            SchematicThermalPalette.EmitFillOnlyGlyph(row, drawing, in tokens, GlyphPxPerCell, $"own-g{idx}");
                            row.Column(info =>
                            {
                                info.Text(line1, TextToken.Body, wrap: false, id: $"own-r{idx}-t1");
                                info.Text(line2, TextToken.Body, wrap: false, id: $"own-r{idx}-t2");
                            }, new LayoutStyle { Gap = 2, Grow = 1 }, id: $"own-r{idx}-info");
                        }, new LayoutStyle { Gap = 8, AlignItems = new ItemAlignCenter() }, id: $"own-r{idx}");
                    }
                }, new LayoutStyle
                {
                    Gap = 4,
                    Overflow = new OverflowScroll(),
                    MaxHeight = Dim.Px(260),
                }, id: "own-list");
            },
            new LayoutStyle
            {
                Position = new PositionAbsolute(),
                Inset = Pad.Only(left: Dim.Px(276), bottom: Dim.Px(16)),
                Width = Dim.Px(360),
                Direction = new DirectionColumn(),
                Gap = 4,
                Padding = Pad.All(8),
                Background = new SolidFill(ColorToken.Custom(PanelBgToken)),
                Border = new Border(new SolidFill(ColorToken.Custom(PanelBorderToken)), 1.0),
                Radii = CornerRadii.Uniform(6),
            },
            id: "own-panel");
        }

        private static void BuildTargetPanel(
            UiBuilder root,
            Entity player,
            Entity target,
            IReadOnlyList<(SchematicRow row, GearTokenGroup tokens)> targetRows)
        {
            var contact = player.ContactOf(target);
            string targetTitle = contact.Identified && contact.Profile != null
                ? $"TARGET // {contact.Profile.Name}"
                : "TARGET // CONTACT";

            root.Box(panel =>
            {
                panel.Text(targetTitle, TextToken.Body, wrap: false, id: "tgt-hdr");
                panel.Column(list =>
                {
                    for (int i = 0; i < targetRows.Count; i++)
                    {
                        var (row, tokens) = targetRows[i];
                        bool isAim = row.Marks(player.ResolvedAim);
                        BrokkrDrawing drawing;
                        string label;
                        if (row.Mount != null)
                        {
                            drawing = BrokkrGearCatalog.Build(row.Mount.Type, 1, 1, ItemRotation.None);
                            label = $"[MOUNT] {row.Mount.Type}";
                        }
                        else
                        {
                            drawing = BrokkrGearCatalog.Build(row.Claimed, ItemRotation.None);
                            string baseName = row.Claimed?.Name ?? "UNKNOWN";
                            string rng = row.Range.HasValue ? $" {(int)row.Range.Value}m" : string.Empty;
                            label = $"{baseName}{rng}";
                        }

                        string displayLabel = isAim ? $"> {label}" : label;
                        int idx = i;
                        list.Row(r =>
                        {
                            SchematicThermalPalette.EmitFillOnlyGlyph(r, drawing, in tokens, GlyphPxPerCell, $"tgt-g{idx}");
                            r.Text(displayLabel, TextToken.Body, wrap: false, id: $"tgt-r{idx}-t");
                        }, new LayoutStyle { Gap = 8, AlignItems = new ItemAlignCenter() }, id: $"tgt-r{idx}");
                    }
                }, new LayoutStyle
                {
                    Gap = 4,
                    Overflow = new OverflowScroll(),
                    MaxHeight = Dim.Px(340),
                }, id: "tgt-list");
            },
            new LayoutStyle
            {
                Position = new PositionAbsolute(),
                Inset = Pad.Only(top: Dim.Px(16), right: Dim.Px(16)),
                Width = Dim.Px(300),
                Direction = new DirectionColumn(),
                Gap = 4,
                Padding = Pad.All(8),
                Background = new SolidFill(ColorToken.Custom(TargetPanelBgToken)),
                Border = new Border(new SolidFill(ColorToken.Custom(TargetPanelBorderToken)), 1.0),
                Radii = CornerRadii.Uniform(6),
            },
            id: "tgt-panel");
        }

        public static List<ThingThemeColorEntry> BuildEmptyThemePalette() => new()
        {
            new ThingThemeColorEntry(GearTokenGroup.BackgroundCutoutToken, ToThing(SchematicThermalPalette.BackgroundColor)),
            new ThingThemeColorEntry(PanelBgToken, new ThingRgba(8, 16, 26, 0)),
            new ThingThemeColorEntry(PanelBorderToken, new ThingRgba(0, 0, 0, 0)),
            new ThingThemeColorEntry(TargetPanelBgToken, new ThingRgba(8, 16, 26, 0)),
            new ThingThemeColorEntry(TargetPanelBorderToken, new ThingRgba(0, 0, 0, 0)),
        };

        public static void CollectThemeColors(
            Entity player,
            IReadOnlyList<(EquippedItem item, GearTokenGroup tokens)> ownRows,
            IReadOnlyList<(SchematicRow row, GearTokenGroup tokens)> targetRows,
            float unscaledTime,
            List<ThingThemeColorEntry> dst)
        {
            dst.Clear();
            dst.Add(new ThingThemeColorEntry(GearTokenGroup.BackgroundCutoutToken, ToThing(SchematicThermalPalette.BackgroundColor)));
            dst.Add(new ThingThemeColorEntry(PanelBgToken, new ThingRgba(8, 18, 30, 224)));
            dst.Add(new ThingThemeColorEntry(PanelBorderToken, new ThingRgba(74, 140, 184, 255)));
            dst.Add(new ThingThemeColorEntry(TargetPanelBgToken, new ThingRgba(12, 18, 28, 224)));
            dst.Add(new ThingThemeColorEntry(TargetPanelBorderToken, new ThingRgba(168, 92, 68, 255)));

            bool shieldOn = player?.Shield != null && player.Shield.Item.Active.Value;
            bool hsOn = player != null && player.HeatsinksEnabled;
            bool ovrBlink = player != null && player.OverrideShutdown && cos(unscaledTime * 10f) > 0f;
            dst.Add(new ThingThemeColorEntry(ShieldBadgeToken, shieldOn ? new ThingRgba(44, 128, 178, 255) : new ThingRgba(24, 34, 46, 180)));
            dst.Add(new ThingThemeColorEntry(HeatsinkBadgeToken, hsOn ? new ThingRgba(52, 142, 118, 255) : new ThingRgba(24, 34, 46, 180)));
            dst.Add(new ThingThemeColorEntry(OverrideBadgeToken, ovrBlink ? new ThingRgba(214, 72, 42, 255) : new ThingRgba(24, 34, 46, 180)));

            if (ownRows != null)
            {
                for (int i = 0; i < ownRows.Count; i++)
                {
                    var (item, tokens) = ownRows[i];
                    var resolved = SchematicThermalPalette.EvaluateOwnColors(item, player);
                    dst.Add(new ThingThemeColorEntry(tokens.InternalFillToken, ToThing(resolved.InternalFill)));
                    dst.Add(new ThingThemeColorEntry(tokens.RadiatorFinFillToken, ToThing(resolved.RadiatorFinFill)));
                    dst.Add(new ThingThemeColorEntry(tokens.StrokeToken, ToThing(resolved.Stroke)));
                    dst.Add(new ThingThemeColorEntry(tokens.RadiatorFinStrokeToken, ToThing(resolved.RadiatorFinStroke)));
                }
            }

            if (targetRows != null && player != null)
            {
                var aim = player.ResolvedAim;
                for (int i = 0; i < targetRows.Count; i++)
                {
                    var (row, tokens) = targetRows[i];
                    var resolved = SchematicThermalPalette.EvaluateBeliefColors(row, row.Marks(aim));
                    dst.Add(new ThingThemeColorEntry(tokens.InternalFillToken, ToThing(resolved.InternalFill)));
                    dst.Add(new ThingThemeColorEntry(tokens.RadiatorFinFillToken, ToThing(resolved.RadiatorFinFill)));
                    dst.Add(new ThingThemeColorEntry(tokens.StrokeToken, ToThing(resolved.Stroke)));
                    dst.Add(new ThingThemeColorEntry(tokens.RadiatorFinStrokeToken, ToThing(resolved.RadiatorFinStroke)));
                }
            }
        }

        private static string FormatOwnRowTitle(EquippedItem item)
        {
            var data = item.Data;
            float maxDur = data != null && data.Durability > 0f ? data.Durability : 1f;
            int durPct = item.EquippableItem != null ? (int)(item.EquippableItem.Durability / maxDur * 100f) : 100;
            return $"{data?.Name ?? "GEAR"}  {durPct}%";
        }

        private static string FormatOwnRowTelemetry(EquippedItem item)
        {
            var data = item.Data;
            float heatFrac = data != null
                ? saturate(unlerp(data.MinimumTemperature, data.MaximumTemperature, item.Temperature))
                : 0f;
            int heatPct = (int)(heatFrac * 100f);

            var sb = new StringBuilder(48);
            sb.Append($"H {heatPct}%");

            IProgressBehavior progress = null;
            Weapon weapon = null;
            Radiator radiator = null;
            if (item.Behaviors != null)
            {
                for (int i = 0; i < item.Behaviors.Length; i++)
                {
                    var b = item.Behaviors[i];
                    if (progress == null && b is IProgressBehavior p) progress = p;
                    if (weapon == null && b is Weapon w) weapon = w;
                    if (radiator == null && b is Radiator r) radiator = r;
                }
            }

            if (progress != null)
                sb.Append($" CD {(int)(progress.Progress * 100f)}%");
            if (weapon != null)
            {
                sb.Append(weapon.ShowsAmmoReadout ? $" [{weapon.AmmoReadout}]" : " [INF]");
                sb.Append($" {(int)weapon.Range}m");
            }
            if (radiator != null)
            {
                sb.Append($" {ToCelsius(radiator.RadiatorTemperature)}C");
                if (SchematicThermalPalette.IsPumpStalled(radiator))
                    sb.Append(" STALL");
            }
            return sb.ToString();
        }

        private static string FormatTempRange(int count, Func<int, float> getTemp)
        {
            if (count <= 0) return "N/A";
            if (count == 1) return $"{ToCelsius(getTemp(0))}C";
            float minT = float.MaxValue, maxT = float.MinValue;
            for (int i = 0; i < count; i++)
            {
                float t = getTemp(i);
                if (t < minT) minT = t;
                if (t > maxT) maxT = t;
            }
            return $"{ToCelsius(minT)}-{ToCelsius(maxT)}C";
        }

        private static int ToCelsius(float kelvin) => (int)(kelvin - 273.15f);

        private static ThingRgba ToThing(Rgba c) => new ThingRgba(c.R, c.G, c.B, c.A);

        private static string ComputeStructureSignature(
            Entity player,
            List<EquippedItem> ownItems,
            Entity target,
            List<SchematicRow> targetRows)
        {
            var sb = new StringBuilder(128);
            sb.Append(player?.GetHashCode() ?? 0).Append(':').Append(ownItems.Count);
            for (int i = 0; i < ownItems.Count; i++)
            {
                var item = ownItems[i];
                var eq = item.EquippableItem;
                var maker = (eq != null && item.ItemManager != null)
                    ? item.ItemManager.Brand(eq).Maker
                    : null;
                sb.Append('|').Append(item.GetHashCode())
                  .Append(':').Append((int)(eq?.Rotation ?? ItemRotation.None))
                  .Append(':').Append(maker?.ShortName ?? string.Empty);
            }
            sb.Append('#').Append(target?.GetHashCode() ?? 0);
            if (targetRows != null)
            {
                sb.Append(':').Append(targetRows.Count);
                for (int i = 0; i < targetRows.Count; i++)
                {
                    var key = targetRows[i].Key;
                    sb.Append('|').Append(key.Item1?.GetHashCode() ?? 0)
                      .Append(',').Append(key.Item2?.GetHashCode() ?? 0)
                      .Append(',').Append(key.Item3?.GetHashCode() ?? 0);
                }
            }
            return sb.ToString();
        }

        private static string ComputeTelemetrySignature(
            Entity player,
            List<EquippedItem> ownItems,
            Entity target,
            List<SchematicRow> targetRows,
            GameSettings settings)
        {
            var sb = new StringBuilder(256);
            if (player != null)
            {
                var hull = player.Hull;
                var hullData = hull != null ? player.ItemManager?.GetData(hull) : null;
                float hullFrac = (hull != null && hullData != null && hullData.Durability > 0f) ? saturate(hull.Durability / hullData.Durability) : 1f;
                var cockpit = player.GetBehavior<Cockpit>();
                var reactor = player.GetBehavior<Reactor>();
                var capacitors = player.GetBehaviors<Capacitor>().ToArray();
                var radiators = player.GetBehaviors<Radiator>().ToArray();
                var heatStorages = player.GetBehaviors<HeatStorage>().ToArray();
                var cargoBays = player.CargoBays.ToArray();

                sb.Append(player.Name).Append('|')
                  .Append((int)(hullFrac * 100f)).Append('|')
                  .Append((int)(reactor?.Draw ?? 0f)).Append('|')
                  .Append((int)capacitors.Sum(c => c.Charge)).Append('|')
                  .Append((int)capacitors.Sum(c => c.Capacity)).Append('|')
                  .Append((int)((player.Sensor?.Cooldown ?? 0f) * 100f)).Append('|')
                  .Append((int)player.Visibility).Append('|')
                  .Append(cockpit != null ? ToCelsius(cockpit.Item.Temperature) : 0).Append('|')
                  .Append((int)(player.Heatstroke * 100f)).Append('|')
                  .Append((int)(player.Hypothermia * 100f)).Append('|')
                  .Append(FormatTempRange(radiators.Length, i => radiators[i].RadiatorTemperature)).Append('|')
                  .Append(FormatTempRange(heatStorages.Length, i => heatStorages[i].Item.Temperature)).Append('|')
                  .Append(FormatTempRange(cargoBays.Length, i => cargoBays[i].Temperature));

                for (int i = 0; i < ownItems.Count; i++)
                    sb.Append(';').Append(FormatOwnRowTitle(ownItems[i])).Append('/').Append(FormatOwnRowTelemetry(ownItems[i]));
            }

            if (target != null && targetRows != null && player != null)
            {
                var contact = player.ContactOf(target);
                sb.Append('#').Append(contact.Identified).Append(':').Append(contact.Profile?.Name ?? "");
                var aim = player.ResolvedAim;
                for (int i = 0; i < targetRows.Count; i++)
                {
                    var row = targetRows[i];
                    sb.Append(';').Append(row.Marks(aim) ? 1 : 0).Append(':').Append(row.Range.HasValue ? (int)row.Range.Value : -1);
                }
            }
            return sb.ToString();
        }
    }
}
