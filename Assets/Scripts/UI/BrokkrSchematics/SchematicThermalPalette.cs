using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;
using GameCult.Thing.Contract.Authoring;

namespace Aetheria.BrokkrSchematics
{
    public readonly struct GearTokenGroup
    {
        public const string BackgroundCutoutToken = "brokkr.bg";

        public readonly string SlotKey;
        public readonly string InternalFillToken;
        public readonly string RadiatorFinFillToken;
        public readonly string StrokeToken;
        public readonly string RadiatorFinStrokeToken;

        public GearTokenGroup(string slotKey)
        {
            SlotKey = slotKey ?? throw new ArgumentNullException(nameof(slotKey));
            InternalFillToken = "brokkr." + slotKey + ".int";
            RadiatorFinFillToken = "brokkr." + slotKey + ".fin";
            StrokeToken = "brokkr." + slotKey + ".stk";
            RadiatorFinStrokeToken = "brokkr." + slotKey + ".fstk";
        }
    }

    public readonly struct GearResolvedColors
    {
        public readonly Rgba InternalFill;
        public readonly Rgba RadiatorFinFill;
        public readonly Rgba Stroke;
        public readonly Rgba RadiatorFinStroke;

        public GearResolvedColors(Rgba internalFill, Rgba radiatorFinFill, Rgba stroke, Rgba radiatorFinStroke)
        {
            InternalFill = internalFill;
            RadiatorFinFill = radiatorFinFill;
            Stroke = stroke;
            RadiatorFinStroke = radiatorFinStroke;
        }
    }

    /// <summary>
    /// Typed fill-only PathNode emitter and dual-channel thermal/status palette for Brokkr schematics.
    /// Separates own-ship telemetry (<see cref="EvaluateOwnColors"/>) from observer-scoped enemy
    /// beliefs (<see cref="EvaluateBeliefColors"/>).
    /// </summary>
    public static class SchematicThermalPalette
    {
        public static readonly Rgba BackgroundColor = new Rgba(6, 16, 28, 255);        // #06101C
        public static readonly Rgba NominalFillColor = new Rgba(18, 52, 77, 255);      // #12344D
        public static readonly Rgba MidHeatFillColor = new Rgba(52, 102, 132, 255);    // #346684
        public static readonly Rgba HotFillColor = new Rgba(184, 69, 30, 255);         // #B8451E
        public static readonly Rgba MountFillColor = new Rgba(12, 34, 51, 255);        // #0C2233

        public static readonly Rgba NominalStrokeColor = new Rgba(184, 242, 255, 255); // #B8F2FF
        public static readonly Rgba MountStrokeColor = new Rgba(90, 140, 168, 255);    // #5A8CA8
        public static readonly Rgba AimHighlightStrokeColor = new Rgba(255, 224, 102, 255); // #FFE066
        public static readonly Rgba DamagedStrokeColor = new Rgba(229, 193, 69, 255);  // #E5C145
        public static readonly Rgba BrownoutStrokeColor = new Rgba(255, 174, 43, 255); // #FFAE2B
        public static readonly Rgba ThermalTripStrokeColor = new Rgba(255, 94, 43, 255); // #FF5E2B
        public static readonly Rgba PumpStallStrokeColor = new Rgba(255, 59, 107, 255); // #FF3B6B
        public static readonly Rgba DestroyedStrokeColor = new Rgba(168, 36, 36, 255);  // #A82424

        public static string ResolveLayerToken(in BrokkrPathLayer layer, in GearTokenGroup tokens)
        {
            if (layer.IsCutout)
                return GearTokenGroup.BackgroundCutoutToken;

            return layer.Group switch
            {
                BrokkrThermalGroup.RadiatorFin => tokens.RadiatorFinFillToken,
                BrokkrThermalGroup.Stroke => layer.SourceGroup == BrokkrThermalGroup.RadiatorFin
                    ? tokens.RadiatorFinStrokeToken
                    : tokens.StrokeToken,
                _ => tokens.InternalFillToken,
            };
        }

        public static void EmitFillOnlyGlyph(
            UiBuilder ui,
            BrokkrDrawing drawing,
            in GearTokenGroup tokens,
            float pxPerCell,
            string idPrefix)
        {
            float widthPx = drawing.WCells * pxPerCell;
            float heightPx = drawing.HCells * pxPerCell;
            var layers = BrokkrPathBuilder.EmitFillOnlyLayers(drawing, pxPerCell);
            var localTokens = tokens;

            ui.Box(stack =>
            {
                for (int i = 0; i < layers.Count; i++)
                {
                    var layer = layers[i];
                    string tokenName = ResolveLayerToken(in layer, in localTokens);
                    stack.Box(layerBox =>
                    {
                        layerBox.Path(
                            width: widthPx,
                            height: heightPx,
                            ops: layer.Ops,
                            cacheKey: layer.CacheKey,
                            fill: new SolidFill(ColorToken.Custom(tokenName)),
                            stroke: null,
                            shadow: null,
                            id: $"{idPrefix}-p{i}");
                    },
                    new LayoutStyle
                    {
                        Position = new PositionAbsolute(),
                        Inset = Pad.Only(top: Dim.Zero, left: Dim.Zero),
                        Width = Dim.Px(widthPx),
                        Height = Dim.Px(heightPx),
                    },
                    id: $"{idPrefix}-l{i}");
                }
            },
            new LayoutStyle
            {
                Position = new PositionRelative(),
                Width = Dim.Px(widthPx),
                Height = Dim.Px(heightPx),
                Background = new SolidFill(ColorToken.Custom(GearTokenGroup.BackgroundCutoutToken)),
            },
            id: idPrefix);
        }

        public static float NormalizeEntityTemp(float itemTemp, float entityMinTemp, float entityMaxTemp)
        {
            if (float.IsNaN(itemTemp) || float.IsInfinity(itemTemp) ||
                float.IsNaN(entityMinTemp) || float.IsNaN(entityMaxTemp) ||
                entityMaxTemp <= entityMinTemp + 1e-4f ||
                entityMinTemp > 1e30f || entityMaxTemp < -1e30f)
            {
                return 0f;
            }
            float t = (itemTemp - entityMinTemp) / (entityMaxTemp - entityMinTemp);
            return t < 0f ? 0f : (t > 1f ? 1f : t);
        }

        /// <summary>
        /// Guarded pump-stall check matching <c>Radiator.cs:93</c>:
        /// <c>WasteHeat > 0 &amp;&amp; Temperature > 0 &amp;&amp; max(RadiatorTemperature / Temperature, 1) > PumpedHeat / WasteHeat</c>.
        /// Returns false (never NaN/Inf) for unstepped, zero-waste, or zero-temperature radiators.
        /// </summary>
        public static bool IsPumpStalled(Radiator radiator)
        {
            if (radiator == null) return false;
            float waste = radiator.WasteHeat;
            float temp = radiator.Temperature;
            float radTemp = radiator.RadiatorTemperature;
            if (!(waste > 0f) || !(temp > 0f) || float.IsNaN(radTemp) || float.IsInfinity(radTemp))
                return false;

            float tempRatio = MathF.Max(radTemp / temp, 1f);
            float capacityRatio = radiator.PumpedHeat / waste;
            if (float.IsNaN(capacityRatio))
                return false;

            return tempRatio > capacityRatio;
        }

        public static GearResolvedColors EvaluateOwnColors(EquippedItem item, Entity ownerEntity)
        {
            if (item == null || ownerEntity == null)
            {
                return new GearResolvedColors(
                    NominalFillColor, NominalFillColor, NominalStrokeColor, NominalStrokeColor);
            }

            float itemTemp = item.Temperature;
            float normTemp = NormalizeEntityTemp(itemTemp, ownerEntity.MinTemp, ownerEntity.MaxTemp);
            Rgba internalFill = EvaluateInternalFill(normTemp);

            Radiator radiator = FindRadiator(item);
            Rgba finFill = radiator != null
                ? RadiatorBlackbodyRamp.EvaluateSrgb(radiator.RadiatorTemperature)
                : internalFill;

            Rgba stroke = EvaluateOwnGearStroke(item);
            Rgba finStroke = EvaluateRadiatorFinStroke(item, radiator, stroke);
            return new GearResolvedColors(internalFill, finFill, stroke, finStroke);
        }

        /// <summary>
        /// Observer-scoped enemy belief coloring. Reads ONLY <see cref="SchematicRow.Mount"/> and
        /// <paramref name="isResolvedAim"/>; never inspects enemy <see cref="EquippedItem"/> truth.
        /// </summary>
        public static GearResolvedColors EvaluateBeliefColors(SchematicRow row, bool isResolvedAim)
        {
            bool isMountOnly = row.Mount != null;
            Rgba fill = isMountOnly ? MountFillColor : NominalFillColor;
            Rgba stroke = isResolvedAim
                ? AimHighlightStrokeColor
                : (isMountOnly ? MountStrokeColor : NominalStrokeColor);
            return new GearResolvedColors(fill, fill, stroke, stroke);
        }

        private static Rgba EvaluateInternalFill(float t)
        {
            t = t < 0f ? 0f : (t > 1f ? 1f : t);
            if (t <= 0.5f)
                return LerpRgba(NominalFillColor, MidHeatFillColor, t * 2f);
            return LerpRgba(MidHeatFillColor, HotFillColor, (t - 0.5f) * 2f);
        }

        private static Rgba EvaluateOwnGearStroke(EquippedItem item)
        {
            var eq = item.EquippableItem;
            if (eq != null && eq.IsDestroyed)
                return DestroyedStrokeColor;

            if (!item.ThermalOnline.Value)
                return ThermalTripStrokeColor;

            if (!item.DurabilityOnline.Value)
                return DamagedStrokeColor;

            if (item.PowerSupply < 1f)
                return BrownoutStrokeColor;

            if (eq != null && item.Data != null && item.Data.Durability > 0f)
            {
                float ratio = eq.Durability / item.Data.Durability;
                if (ratio < 0.65f)
                    return DamagedStrokeColor;
            }

            return NominalStrokeColor;
        }

        private static Rgba EvaluateRadiatorFinStroke(EquippedItem item, Radiator radiator, Rgba fallbackStroke)
        {
            if ((item.EquippableItem != null && item.EquippableItem.IsDestroyed) ||
                !item.DurabilityOnline.Value ||
                !item.ThermalOnline.Value)
            {
                return fallbackStroke;
            }

            if (radiator != null)
            {
                if (IsPumpStalled(radiator))
                    return PumpStallStrokeColor;
                if (item.PowerSupply < 1f)
                    return BrownoutStrokeColor;
            }
            return fallbackStroke;
        }

        private static Radiator FindRadiator(EquippedItem item)
        {
            var behaviors = item.Behaviors;
            if (behaviors == null) return null;
            for (int i = 0; i < behaviors.Length; i++)
            {
                if (behaviors[i] is Radiator r)
                    return r;
            }
            return null;
        }

        private static Rgba LerpRgba(Rgba a, Rgba b, float t)
        {
            byte r = (byte)MathF.Round(a.R + (b.R - a.R) * t);
            byte g = (byte)MathF.Round(a.G + (b.G - a.G) * t);
            byte bl = (byte)MathF.Round(a.B + (b.B - a.B) * t);
            return new Rgba(r, g, bl, 255);
        }
    }
}
