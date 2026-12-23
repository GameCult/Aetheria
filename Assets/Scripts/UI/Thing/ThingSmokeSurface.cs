using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;
using UnityEngine;
using UnityEngine.Rendering;

namespace Aetheria.Thing
{
    /// <summary>
    /// Minimal surface.v2 smoke fixture: Krypton text, rounded box, non-zero-winding hollow PathNode
    /// (stroke: null, stable cacheKey), and live ThemeToken color updates via thing_host_set_theme.
    /// </summary>
    [RequireComponent(typeof(ThingHostBehaviour))]
    public sealed class ThingSmokeSurface : MonoBehaviour
    {
        public const string ProviderId = "aetheria.smoke";
        public const string SurfaceLabel = "smoke";
        public const long SmokePathCacheKey = 0x5448_494E_475F_534DL;
        public const string PanelColorToken = "smoke.panel";
        public const string BorderColorToken = "smoke.border";
        public const string AccentColorToken = "smoke.accent";

        private static readonly ColorToken PanelToken = ColorToken.Custom(PanelColorToken);
        private static readonly ColorToken BorderToken = ColorToken.Custom(BorderColorToken);
        private static readonly ColorToken AccentToken = ColorToken.Custom(AccentColorToken);

        private ThingHostBehaviour _host;
        private readonly ThingThemeColorEntry[] _themeBuffer = new ThingThemeColorEntry[3];

        public static SurfaceDocument BuildDocument(long version = 1L)
        {
            var ops = BuildHollowRingOps();
            var surface = ProviderSurface.Define(
                ProviderId,
                SurfaceLabel,
                version,
                "Thing 2.1 Smoke",
                ui =>
                {
                    ui.Box(box =>
                    {
                        box.Text("THING 2.1 // KRYPTON", TextToken.Body, wrap: false, id: "smoke-title");
                        box.Path(
                            width: 96.0,
                            height: 96.0,
                            ops: ops,
                            cacheKey: SmokePathCacheKey,
                            fill: new SolidFill(AccentToken),
                            stroke: null,
                            shadow: null,
                            id: "smoke-hollow");
                    },
                    new LayoutStyle
                    {
                        Direction = new DirectionColumn(),
                        Gap = 10.0,
                        Padding = Pad.All(14.0),
                        Background = new SolidFill(PanelToken),
                        Border = new Border(new SolidFill(BorderToken), 1.5),
                        Radii = CornerRadii.Uniform(8.0),
                    },
                    id: "smoke-card");
                },
                ThingWire.Default);

            return surface.Document;
        }

        /// <summary>
        /// Pure non-zero winding hollow square: CW outer contour, CCW inner hole.
        /// </summary>
        public static PathOp[] BuildHollowRingOps() => new PathOp[]
        {
            // Outer square (CW in Y-down)
            new PathMoveTo(8.0, 8.0),
            new PathLineTo(88.0, 8.0),
            new PathLineTo(88.0, 88.0),
            new PathLineTo(8.0, 88.0),
            new PathOpClose(),
            // Inner square hole (CCW in Y-down)
            new PathMoveTo(28.0, 28.0),
            new PathLineTo(28.0, 68.0),
            new PathLineTo(68.0, 68.0),
            new PathLineTo(68.0, 28.0),
            new PathOpClose(),
        };

        public static IReadOnlyList<ThingThemeColorEntry> MakeThemePalette(ThingRgba accent) => new[]
        {
            new ThingThemeColorEntry(PanelColorToken, new ThingRgba(18, 24, 34, 230)),
            new ThingThemeColorEntry(BorderColorToken, new ThingRgba(82, 130, 175, 255)),
            new ThingThemeColorEntry(AccentColorToken, accent),
        };

        void OnEnable()
        {
            _host = GetComponent<ThingHostBehaviour>();
            if (_host == null || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                return;

            _host.UpdateThemeColors(MakeThemePalette(new ThingRgba(255, 132, 48, 255)));
            _host.AdmitSurface(BuildDocument(1L), show: true);
        }

        void Update()
        {
            if (_host == null || !_host.IsReady)
                return;

            float pulse = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 2.5f);
            byte r = (byte)Mathf.RoundToInt(Mathf.Lerp(64f, 255f, pulse));
            byte g = (byte)Mathf.RoundToInt(Mathf.Lerp(196f, 110f, pulse));
            byte b = (byte)Mathf.RoundToInt(Mathf.Lerp(255f, 40f, pulse));

            _themeBuffer[0] = new ThingThemeColorEntry(PanelColorToken, new ThingRgba(18, 24, 34, 230));
            _themeBuffer[1] = new ThingThemeColorEntry(BorderColorToken, new ThingRgba(82, 130, 175, 255));
            _themeBuffer[2] = new ThingThemeColorEntry(AccentColorToken, new ThingRgba(r, g, b, 255));
            _host.UpdateThemeColors(_themeBuffer);
        }
    }
}
