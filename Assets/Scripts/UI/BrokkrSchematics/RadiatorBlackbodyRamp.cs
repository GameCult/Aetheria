using System;
using GameCult.Thing.Contract;

namespace Aetheria.BrokkrSchematics
{
    /// <summary>
    /// Linear-space RGB triple returned by <see cref="RadiatorBlackbodyRamp"/> without UnityEngine dependency.
    /// </summary>
    public readonly struct BlackbodyLinearRgb
    {
        public readonly float R;
        public readonly float G;
        public readonly float B;

        public BlackbodyLinearRgb(float r, float g, float b)
        {
            R = r;
            G = g;
            B = b;
        }
    }

    /// <summary>
    /// Single owner of the 300 K - 2,400 K Planckian blackbody Kelvin ramp shared between
    /// 3D radiator mesh emission (<c>EntityInstance</c> MaterialPropertyBlock) and 2D schematic
    /// radiator <c>fin_array</c> fill (<c>SchematicThermalPalette</c>).
    /// </summary>
    public static class RadiatorBlackbodyRamp
    {
        public const float MinKelvin = 300f;
        public const float MaxKelvin = 2400f;

        private readonly struct RampStop
        {
            public readonly float Kelvin;
            public readonly float R;
            public readonly float G;
            public readonly float B;

            public RampStop(float kelvin, byte r, byte g, byte b)
            {
                Kelvin = kelvin;
                R = r / 255f;
                G = g / 255f;
                B = b / 255f;
            }
        }

        // Fixed 300 K - 2,400 K sRGB stops: cold dark slate below the Draper point (~798 K),
        // progressing through dull ember, cherry red, orange, amber, and 2,400 K incandescent white-gold.
        private static readonly RampStop[] Stops =
        {
            new RampStop(300f,  22,  38,  54),   // Cold ambient radiator slate
            new RampStop(550f,  46,  28,  34),   // Pre-incandescent warm gunmetal
            new RampStop(700f,  96,  24,  18),   // Draper threshold dull ember
            new RampStop(1000f, 198, 42,  14),   // Cherry red
            new RampStop(1400f, 245, 92,  22),   // Bright red-orange
            new RampStop(1800f, 255, 146, 48),   // Vivid orange-amber
            new RampStop(2000f, 255, 174, 76),   // Warm amber-gold
            new RampStop(2400f, 255, 214, 138),  // Incandescent yellow-white
        };

        public static Rgba EvaluateSrgb(float kelvin)
        {
            EvaluateSrgb01(kelvin, out float r, out float g, out float b);
            return new Rgba(ToByte(r), ToByte(g), ToByte(b), 255);
        }

        public static BlackbodyLinearRgb EvaluateLinear(float kelvin)
        {
            EvaluateSrgb01(kelvin, out float r, out float g, out float b);
            return new BlackbodyLinearRgb(SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b));
        }

        /// <summary>
        /// Exact IEC 61966-2-1 sRGB-to-Linear transfer matching <c>ThingGpuFrame.shader</c> <c>thingSrgbToLinear</c>.
        /// </summary>
        public static float SrgbToLinear(float c)
        {
            if (float.IsNaN(c) || c <= 0f) return 0f;
            if (c >= 1f) return 1f;
            return c <= 0.04045f
                ? c / 12.92f
                : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        public static BlackbodyLinearRgb SrgbToLinear(Rgba srgb) =>
            new BlackbodyLinearRgb(
                SrgbToLinear(srgb.R / 255f),
                SrgbToLinear(srgb.G / 255f),
                SrgbToLinear(srgb.B / 255f));

        private static void EvaluateSrgb01(float kelvin, out float r, out float g, out float b)
        {
            if (float.IsNaN(kelvin) || float.IsNegativeInfinity(kelvin) || kelvin <= Stops[0].Kelvin)
            {
                r = Stops[0].R;
                g = Stops[0].G;
                b = Stops[0].B;
                return;
            }

            int last = Stops.Length - 1;
            if (float.IsPositiveInfinity(kelvin) || kelvin >= Stops[last].Kelvin)
            {
                r = Stops[last].R;
                g = Stops[last].G;
                b = Stops[last].B;
                return;
            }

            for (int i = 0; i < last; i++)
            {
                ref readonly var a = ref Stops[i];
                ref readonly var c = ref Stops[i + 1];
                if (kelvin <= c.Kelvin)
                {
                    float t = (kelvin - a.Kelvin) / (c.Kelvin - a.Kelvin);
                    r = a.R + (c.R - a.R) * t;
                    g = a.G + (c.G - a.G) * t;
                    b = a.B + (c.B - a.B) * t;
                    return;
                }
            }

            r = Stops[last].R;
            g = Stops[last].G;
            b = Stops[last].B;
        }

        private static byte ToByte(float v)
        {
            int iv = (int)MathF.Round(v * 255f);
            if (iv <= 0) return 0;
            if (iv >= 255) return 255;
            return (byte)iv;
        }
    }
}
