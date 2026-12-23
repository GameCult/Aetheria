using System;
using System.Collections.Generic;
using System.Text;
using GameCult.Caching;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;

namespace Aetheria.Thing
{
    public enum AprHudActionKind : byte
    {
        RetoolFacility = 0,
        BuildShip = 1,
        InstallStationGear = 2,
        Retreat = 3,
        SwapPolicy = 4,
        Restart = 5
    }

    public readonly struct AprHudAction
    {
        public AprHudActionKind Kind { get; }
        public int FacilityOrdinal { get; }
        public CultRecordKey TargetKey { get; }
        public AprSquadPolicy Policy { get; }

        private AprHudAction(
            AprHudActionKind kind,
            int facilityOrdinal = 0,
            CultRecordKey targetKey = default,
            AprSquadPolicy policy = AprSquadPolicy.Minion)
        {
            Kind = kind;
            FacilityOrdinal = facilityOrdinal;
            TargetKey = targetKey;
            Policy = policy;
        }

        public static AprHudAction RetoolFacility(int facilityOrdinal, CultRecordKey recipeKey) =>
            new AprHudAction(AprHudActionKind.RetoolFacility, facilityOrdinal: facilityOrdinal, targetKey: recipeKey);

        public static AprHudAction BuildShip(CultRecordKey hullKey) =>
            new AprHudAction(AprHudActionKind.BuildShip, targetKey: hullKey);

        public static AprHudAction InstallStationGear(CultRecordKey gearKey) =>
            new AprHudAction(AprHudActionKind.InstallStationGear, targetKey: gearKey);

        public static AprHudAction Retreat() =>
            new AprHudAction(AprHudActionKind.Retreat);

        public static AprHudAction SwapPolicy(AprSquadPolicy policy) =>
            new AprHudAction(AprHudActionKind.SwapPolicy, policy: policy);

        public static AprHudAction Restart() =>
            new AprHudAction(AprHudActionKind.Restart);
    }

    public readonly struct AprHudState
    {
        public AprWaveSnapshot Snapshot { get; }
        public int ZoneTimeSec { get; }
        public bool IsTactical { get; }
        public bool StationSelected { get; }
        public bool SquadSelected { get; }
        public int SelectedShipCount { get; }
        public int SelectedEscortCount { get; }
        public bool FlagshipSelected { get; }
        public int SkippedFlagshipCount { get; }
        public string SquadPolicyLabel { get; }
        public string SquadOrderLabel { get; }
        public AprStationView Station { get; }
        public string Feedback { get; }

        public AprHudState(
            AprWaveSnapshot snapshot,
            int zoneTimeSec,
            bool isTactical,
            bool stationSelected,
            bool squadSelected,
            int selectedShipCount,
            int selectedEscortCount,
            bool flagshipSelected,
            int skippedFlagshipCount,
            string squadPolicyLabel,
            string squadOrderLabel,
            AprStationView station,
            string feedback)
        {
            Snapshot = snapshot;
            ZoneTimeSec = zoneTimeSec;
            IsTactical = isTactical;
            StationSelected = stationSelected;
            SquadSelected = squadSelected;
            SelectedShipCount = selectedShipCount;
            SelectedEscortCount = selectedEscortCount;
            FlagshipSelected = flagshipSelected;
            SkippedFlagshipCount = skippedFlagshipCount;
            SquadPolicyLabel = squadPolicyLabel ?? string.Empty;
            SquadOrderLabel = squadOrderLabel ?? string.Empty;
            Station = station;
            Feedback = feedback ?? string.Empty;
        }

        public string ComputeSignature()
        {
            var sb = new StringBuilder(192);
            int hpPct = (int)(Snapshot.HomeStationHpRatio * 100.0);
            int countdown = Snapshot.NextWaveAtSec.HasValue
                ? Math.Max(0, (int)Math.Ceiling(Snapshot.NextWaveAtSec.Value - ZoneTimeSec))
                : -1;
            sb.Append((byte)Snapshot.Status).Append('|')
              .Append((byte)Snapshot.EndReason).Append('|')
              .Append(Snapshot.CurrentWave).Append('/').Append(Snapshot.TotalWaves).Append('|')
              .Append(countdown).Append('|')
              .Append(Snapshot.LivingAttackers).Append('|')
              .Append(hpPct).Append('|')
              .Append(IsTactical ? '1' : '0').Append('|')
              .Append(StationSelected ? '1' : '0').Append('|')
              .Append(SquadSelected ? '1' : '0').Append('|')
              .Append(SelectedShipCount).Append('|')
              .Append(SelectedEscortCount).Append('|')
              .Append(FlagshipSelected ? '1' : '0').Append('|')
              .Append(SkippedFlagshipCount).Append('|')
              .Append(SquadPolicyLabel).Append('|')
              .Append(SquadOrderLabel).Append('|')
              .Append(Feedback);

            if (IsTactical && StationSelected && Station != null)
            {
                for (int i = 0; i < Station.StockLines.Count; i++)
                {
                    var st = Station.StockLines[i];
                    sb.Append(';').Append(st.DesignKey.Value).Append('=').Append(st.Units);
                }
                for (int i = 0; i < Station.Facilities.Count; i++)
                {
                    var f = Station.Facilities[i];
                    sb.Append(';').Append(f.Ordinal).Append(':').Append(f.CurrentRecipeName);
                }
                for (int i = 0; i < Station.BuildableHulls.Count; i++)
                {
                    var h = Station.BuildableHulls[i];
                    sb.Append(';').Append(h.DesignKey.Value).Append(':').Append(h.CanAfford ? '1' : '0');
                }
                for (int i = 0; i < Station.InstallableGear.Count; i++)
                {
                    var g = Station.InstallableGear[i];
                    sb.Append(';').Append(g.DesignKey.Value).Append(':')
                      .Append(g.CanAfford ? '1' : '0').Append(g.CanFit ? '1' : '0');
                }
            }
            return sb.ToString();
        }
    }

    public sealed class AprCommandRouter
    {
        public const int RingCapacity = 8;

        private readonly ProviderSurface[] _ring = new ProviderSurface[RingCapacity];
        private int _cursor;
        private int _nextSeq = 1;

        public void Record(ProviderSurface surface)
        {
            if (surface == null) throw new ArgumentNullException(nameof(surface));
            _ring[_cursor] = surface;
            _cursor = (_cursor + 1) % RingCapacity;
        }

        public void Clear()
        {
            Array.Clear(_ring, 0, _ring.Length);
            _cursor = 0;
            _nextSeq = 1;
        }

        public bool HandleInvocationWire(byte[] invocationWire, out string recordKey, out byte[] resultPayload) =>
            HandleInvocationWire(invocationWire, out recordKey, out resultPayload, out _);

        public bool HandleInvocationWire(byte[] invocationWire, out string recordKey, out byte[] resultPayload, out CommandResult result)
        {
            if (invocationWire == null || invocationWire.Length == 0)
            {
                throw new ArgumentException("Invocation wire payload must be non-empty.", nameof(invocationWire));
            }

            CommandInvocation inv = ThingWire.Default.DecodeInvocation(invocationWire);
            int seq = _nextSeq++;

            ProviderSurface sameSurfaceFallback = null;
            for (int offset = 1; offset <= RingCapacity; offset++)
            {
                int idx = (_cursor - offset + RingCapacity) % RingCapacity;
                ProviderSurface candidate = _ring[idx];
                if (candidate == null) continue;
                if (!string.Equals(candidate.Document.RecordKey, inv.SurfaceKey, StringComparison.Ordinal))
                    continue;

                sameSurfaceFallback ??= candidate;
                if (candidate.Document.Version == inv.SurfaceVersion)
                {
                    result = candidate.HandleInvocation(inv, seq);
                    recordKey = result.RecordKey;
                    resultPayload = ThingWire.Default.EncodeResult(result);
                    return true;
                }
            }

            if (sameSurfaceFallback != null)
            {
                result = sameSurfaceFallback.HandleInvocation(inv, seq);
                recordKey = result.RecordKey;
                resultPayload = ThingWire.Default.EncodeResult(result);
                return false;
            }

            result = CommandResult.Failed(inv, seq, "surface_version_expired");
            recordKey = result.RecordKey;
            resultPayload = ThingWire.Default.EncodeResult(result);
            return false;
        }
    }

    public static class ThingAprOverlay
    {
        public const string WaveBgToken = "apr.wave.bg";
        public const string WaveBorderToken = "apr.wave.border";
        public const string PanelBgToken = "apr.panel.bg";
        public const string PanelBorderToken = "apr.panel.border";

        public static void AppendThemeColors(List<ThingThemeColorEntry> dst)
        {
            if (dst == null) return;
            dst.Add(new ThingThemeColorEntry(WaveBgToken, new ThingRgba(10, 20, 32, 224)));
            dst.Add(new ThingThemeColorEntry(WaveBorderToken, new ThingRgba(84, 152, 198, 255)));
            dst.Add(new ThingThemeColorEntry(PanelBgToken, new ThingRgba(10, 20, 32, 232)));
            dst.Add(new ThingThemeColorEntry(PanelBorderToken, new ThingRgba(92, 158, 196, 255)));
        }

        public static void BuildOverlay(UiBuilder root, in AprHudState state, Action<AprHudAction> onAction)
        {
            BuildWaveBar(root, in state, onAction);
            if (!state.IsTactical)
            {
                return;
            }

            if (state.StationSelected && state.Station != null)
            {
                BuildStationPanel(root, in state, onAction);
            }

            if (state.SquadSelected)
            {
                BuildSquadPanel(root, in state, onAction);
            }
        }

        private static void BuildWaveBar(UiBuilder root, in AprHudState state, Action<AprHudAction> onAction)
        {
            AprWaveSnapshot snap = state.Snapshot;
            int hullPct = Math.Clamp((int)Math.Round(snap.HomeStationHpRatio * 100.0), 0, 100);
            string phaseText;
            if (snap.Status == AprMatchStatus.Victory)
            {
                phaseText = "VICTORY (ALL CLEARED)";
            }
            else if (snap.Status == AprMatchStatus.Defeat)
            {
                phaseText = "DEFEAT (HQ LOST)";
            }
            else if (snap.NextWaveAtSec.HasValue)
            {
                int remSec = Math.Max(0, (int)Math.Ceiling(snap.NextWaveAtSec.Value - state.ZoneTimeSec));
                phaseText = $"NEXT {remSec}s";
            }
            else
            {
                phaseText = "ACTIVE";
            }

            root.Box(bar =>
            {
                bar.Row(row =>
                {
                    row.Text(
                        $"W{snap.CurrentWave}/{snap.TotalWaves} | {phaseText} | HQ {hullPct}% | RDR {snap.LivingAttackers}",
                        TextToken.Body,
                        wrap: false,
                        id: "apr-wave-text");

                    if (snap.Status != AprMatchStatus.InProgress)
                    {
                        row.Spacer(grow: 1, id: "apr-wave-sp");
                        row.Button(
                            "Restart",
                            _ =>
                            {
                                onAction?.Invoke(AprHudAction.Restart());
                                return Reply.Complete();
                            },
                            enabled: true,
                            id: "apr-restart-btn");
                    }
                },
                new LayoutStyle { Width = Dim.Percent(100), Gap = 8, AlignItems = new ItemAlignCenter() },
                id: "apr-wave-row");
            },
            new LayoutStyle
            {
                Position = new PositionAbsolute(),
                Inset = new Edges(Dim.Px(12), Dim.Auto, Dim.Auto, Dim.Px(340)),
                Width = Dim.Px(580),
                Direction = new DirectionColumn(),
                Gap = 4,
                Padding = Pad.Symmetric(10, 6),
                Background = new SolidFill(ColorToken.Custom(WaveBgToken)),
                Border = new Border(new SolidFill(ColorToken.Custom(WaveBorderToken)), 1.0),
                Radii = CornerRadii.Uniform(6),
            },
            id: "apr-wave-bar");
        }

        private static void BuildStationPanel(UiBuilder root, in AprHudState state, Action<AprHudAction> onAction)
        {
            AprStationView station = state.Station;
            string feedback = state.Feedback;

            root.Box(panel =>
            {
                panel.Text("HOME STATION", TextToken.Body, wrap: false, id: "apr-st-hdr");

                string stockSummary;
                if (station.StockLines.Count == 0)
                {
                    stockSummary = "STOCK: EMPTY";
                }
                else
                {
                    var parts = new string[station.StockLines.Count];
                    for (int i = 0; i < station.StockLines.Count; i++)
                    {
                        AprStockLine line = station.StockLines[i];
                        parts[i] = $"{line.Name} {line.Units}";
                    }
                    stockSummary = "STOCK: " + string.Join(" | ", parts);
                }
                panel.Text(stockSummary, TextToken.Body, wrap: true, id: "apr-st-stock");

                panel.Column(list =>
                {
                    for (int f = 0; f < station.Facilities.Count; f++)
                    {
                        AprFacilityView fac = station.Facilities[f];
                        list.Text($"{fac.Name}: {fac.CurrentRecipeName}", TextToken.Body, wrap: false, id: $"apr-fac-{f}");
                        if (!fac.IsRaw && fac.Options.Count > 0)
                        {
                            int facOrdinal = fac.Ordinal;
                            list.Row(row =>
                            {
                                for (int r = 0; r < fac.Options.Count; r++)
                                {
                                    AprFacilityRetoolOption opt = fac.Options[r];
                                    CultRecordKey recipeKey = opt.RecipeKey;
                                    string label = opt.IsSelected ? $"*{opt.OutputName}" : opt.OutputName;
                                    row.Button(
                                        label,
                                        _ =>
                                        {
                                            onAction?.Invoke(AprHudAction.RetoolFacility(facOrdinal, recipeKey));
                                            return Reply.Complete();
                                        },
                                        enabled: true,
                                        id: $"apr-retool-{facOrdinal}-{r}");
                                }
                            }, new LayoutStyle { Gap = 4, Wrap = new WrapWrap() }, id: $"apr-retool-row-{facOrdinal}");
                        }
                    }

                    for (int h = 0; h < station.BuildableHulls.Count; h++)
                    {
                        AprBuildOption hull = station.BuildableHulls[h];
                        CultRecordKey hullKey = hull.DesignKey;
                        string tag = hull.CanAfford ? "BUILD" : "SHORT";
                        list.Button(
                            $"[{tag}] {hull.Name} ({hull.BillLabel})",
                            _ =>
                            {
                                onAction?.Invoke(AprHudAction.BuildShip(hullKey));
                                return Reply.Complete();
                            },
                            enabled: true,
                            id: $"apr-build-{h}");
                    }

                    for (int g = 0; g < station.InstallableGear.Count; g++)
                    {
                        AprBuildOption gear = station.InstallableGear[g];
                        CultRecordKey gearKey = gear.DesignKey;
                        string tag = !gear.CanFit ? "FULL" : (gear.CanAfford ? "GEAR" : "SHORT");
                        list.Button(
                            $"[{tag}] {gear.Name} ({gear.BillLabel})",
                            _ =>
                            {
                                onAction?.Invoke(AprHudAction.InstallStationGear(gearKey));
                                return Reply.Complete();
                            },
                            enabled: true,
                            id: $"apr-gear-{g}");
                    }
                },
                new LayoutStyle
                {
                    Gap = 4,
                    Overflow = new OverflowScroll(),
                    MaxHeight = Dim.Px(220),
                },
                id: "apr-st-list");

                if (!string.IsNullOrEmpty(feedback))
                {
                    panel.Text(feedback, TextToken.Body, wrap: true, id: "apr-st-feedback");
                }
            },
            new LayoutStyle
            {
                Position = new PositionAbsolute(),
                Inset = new Edges(Dim.Auto, Dim.Px(16), Dim.Px(16), Dim.Auto),
                Width = Dim.Px(340),
                MaxHeight = Dim.Px(300),
                Direction = new DirectionColumn(),
                Gap = 4,
                Padding = Pad.All(8),
                Background = new SolidFill(ColorToken.Custom(PanelBgToken)),
                Border = new Border(new SolidFill(ColorToken.Custom(PanelBorderToken)), 1.0),
                Radii = CornerRadii.Uniform(6),
            },
            id: "apr-station-panel");
        }

        private static void BuildSquadPanel(UiBuilder root, in AprHudState state, Action<AprHudAction> onAction)
        {
            float rightPx = state.StationSelected ? 368f : 16f;
            int selectedShipCount = state.SelectedShipCount;
            int selectedEscortCount = state.SelectedEscortCount;
            bool flagshipSelected = state.FlagshipSelected;
            int skippedFlagshipCount = state.SkippedFlagshipCount;
            string squadPolicyLabel = state.SquadPolicyLabel;
            string squadOrderLabel = state.SquadOrderLabel;
            string feedback = state.Feedback;
            string flagshipNote = flagshipSelected
                ? $" (incl. flagship, escorts: {selectedEscortCount})"
                : string.Empty;
            string skippedNote = skippedFlagshipCount > 0
                ? $"  |  Flagship skipped: {skippedFlagshipCount}"
                : string.Empty;

            root.Box(panel =>
            {
                panel.Text($"SQUAD x{selectedShipCount}{flagshipNote}", TextToken.Body, wrap: true, id: "apr-sq-hdr");
                panel.Text($"MODE: {squadPolicyLabel}", TextToken.Body, wrap: true, id: "apr-sq-mode");
                panel.Text($"ORDER: {squadOrderLabel}{skippedNote}", TextToken.Body, wrap: true, id: "apr-sq-order");

                panel.Row(row =>
                {
                    row.Button(
                        "Retreat",
                        _ =>
                        {
                            onAction?.Invoke(AprHudAction.Retreat());
                            return Reply.Complete();
                        },
                        enabled: true,
                        id: "apr-retreat-btn");
                }, new LayoutStyle { Gap = 4, Shrink = 0 }, id: "apr-sq-actions");

                panel.Row(row =>
                {
                    row.Button("Minion", _ => { onAction?.Invoke(AprHudAction.SwapPolicy(AprSquadPolicy.Minion)); return Reply.Complete(); }, enabled: true, id: "apr-pol-minion");
                    row.Button("GOAP", _ => { onAction?.Invoke(AprHudAction.SwapPolicy(AprSquadPolicy.Goap)); return Reply.Complete(); }, enabled: true, id: "apr-pol-goap");
                    row.Button("Utility", _ => { onAction?.Invoke(AprHudAction.SwapPolicy(AprSquadPolicy.Utility)); return Reply.Complete(); }, enabled: true, id: "apr-pol-utility");
                    row.Button("BT", _ => { onAction?.Invoke(AprHudAction.SwapPolicy(AprSquadPolicy.BehaviorTree)); return Reply.Complete(); }, enabled: true, id: "apr-pol-bt");
                }, new LayoutStyle { Gap = 4, Wrap = new WrapWrap(), Shrink = 0 }, id: "apr-sq-policies");

                if (!string.IsNullOrEmpty(feedback))
                {
                    panel.Column(
                        fb => fb.Text(feedback, TextToken.Body, wrap: true, id: "apr-sq-feedback"),
                        new LayoutStyle
                        {
                            Overflow = new OverflowScroll(),
                            MaxHeight = Dim.Px(180),
                        },
                        id: "apr-sq-feedback-box");
                }
            },
            new LayoutStyle
            {
                Position = new PositionAbsolute(),
                Inset = new Edges(Dim.Auto, Dim.Px(rightPx), Dim.Px(16), Dim.Auto),
                Width = Dim.Px(270),
                MaxHeight = Dim.Px(460),
                Direction = new DirectionColumn(),
                Gap = 4,
                Padding = Pad.All(8),
                Background = new SolidFill(ColorToken.Custom(PanelBgToken)),
                Border = new Border(new SolidFill(ColorToken.Custom(PanelBorderToken)), 1.0),
                Radii = CornerRadii.Uniform(6),
            },
            id: "apr-squad-panel");
        }
    }
}
