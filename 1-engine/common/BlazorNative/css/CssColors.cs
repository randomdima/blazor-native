using System;

namespace BlazorNative.Css
{
    /// <summary>
    /// The colour spaces of CSS Color 4 and 5 the engine reads (<c>lab()</c>, <c>lch()</c>, <c>oklab()</c>, <c>oklch()</c>,
    /// <c>hwb()</c>) and mixes in (<c>color-mix()</c>), converted to the sRGB it draws in, out-of-gamut channels clipped. The
    /// matrices are CSS Color 4 §18's sample code's (Lab with a D50 white, Bradford adaptation to sRGB's D65).
    /// </summary>
    internal static class CssColors
    {
        /// <summary>A space <c>color-mix()</c> interpolates in.</summary>
        public enum Space : byte
        {
            Srgb,
            SrgbLinear,
            Lab,
            Oklab,
            Lch,
            Oklch,
        }

        public static Space? SpaceNamed(ReadOnlySpan<char> name)
            => name.Equals("srgb", StringComparison.OrdinalIgnoreCase) ? Space.Srgb
             : name.Equals("srgb-linear", StringComparison.OrdinalIgnoreCase) ? Space.SrgbLinear
             : name.Equals("lab", StringComparison.OrdinalIgnoreCase) ? Space.Lab
             : name.Equals("oklab", StringComparison.OrdinalIgnoreCase) ? Space.Oklab
             : name.Equals("lch", StringComparison.OrdinalIgnoreCase) ? Space.Lch
             : name.Equals("oklch", StringComparison.OrdinalIgnoreCase) ? Space.Oklch
             : null;

        /// <summary>Whether the space's third component is a hue, interpolated round the circle.</summary>
        public static bool Polar(Space space) => space is Space.Lch or Space.Oklch;

        public static uint Rgba(float r, float g, float b, float alpha) => Byte(r) << 24 | Byte(g) << 16 | Byte(b) << 8 | Byte(alpha);

        private static uint Byte(float unit) => float.IsNaN(unit) ? 0 : (uint)MathF.Round(Math.Clamp(unit, 0, 1) * 255);

        public static float ToLinear(float c) => MathF.Abs(c) <= 0.04045f ? c / 12.92f : MathF.Sign(c) * MathF.Pow((MathF.Abs(c) + 0.055f) / 1.055f, 2.4f);

        public static float ToGamma(float c) => MathF.Abs(c) <= 0.0031308f ? c * 12.92f : MathF.Sign(c) * (1.055f * MathF.Pow(MathF.Abs(c), 1 / 2.4f) - 0.055f);

        public static (float R, float G, float B) OklabToSrgb(float l, float a, float b)
        {
            float l_ = l + 0.3963377774f * a + 0.2158037573f * b;
            float m_ = l - 0.1055613458f * a - 0.0638541728f * b;
            float s_ = l - 0.0894841775f * a - 1.2914855480f * b;
            (float lc, float mc, float sc) = (l_ * l_ * l_, m_ * m_ * m_, s_ * s_ * s_);
            return (ToGamma(4.0767416621f * lc - 3.3077115913f * mc + 0.2309699292f * sc),
                    ToGamma(-1.2684380046f * lc + 2.6097574011f * mc - 0.3413193965f * sc),
                    ToGamma(-0.0041960863f * lc - 0.7034186147f * mc + 1.7076147010f * sc));
        }

        public static (float L, float A, float B) SrgbToOklab(float r, float g, float b)
        {
            (r, g, b) = (ToLinear(r), ToLinear(g), ToLinear(b));
            float l = MathF.Cbrt(0.4122214708f * r + 0.5363325363f * g + 0.0514459929f * b);
            float m = MathF.Cbrt(0.2119034982f * r + 0.6806995451f * g + 0.1073969566f * b);
            float s = MathF.Cbrt(0.0883024619f * r + 0.2817188376f * g + 0.6299787005f * b);
            return (0.2104542553f * l + 0.7936177850f * m - 0.0040720468f * s,
                    1.9779984951f * l - 2.4285922050f * m + 0.4505937099f * s,
                    0.0259040371f * l + 0.7827717662f * m - 0.8086757660f * s);
        }

        private const double Kappa = 24389.0 / 27, Epsilon = 216.0 / 24389;
        private static readonly double[] D50 = [0.3457 / 0.3585, 1, (1 - 0.3457 - 0.3585) / 0.3585];

        public static (float R, float G, float B) LabToSrgb(float lightness, float a, float b)
        {
            double fy = (lightness + 16) / 116.0, fx = a / 500.0 + fy, fz = fy - b / 200.0;
            double x = fx * fx * fx > Epsilon ? fx * fx * fx : (116 * fx - 16) / Kappa;
            double y = lightness > Kappa * Epsilon ? fy * fy * fy : lightness / Kappa;
            double z = fz * fz * fz > Epsilon ? fz * fz * fz : (116 * fz - 16) / Kappa;
            (x, y, z) = (x * D50[0], y * D50[1], z * D50[2]);
            // Bradford D50 to D65, then XYZ to linear sRGB.
            double x65 = 0.955473421488075 * x - 0.02309845494876471 * y + 0.06325924320057072 * z;
            double y65 = -0.0283697093338637 * x + 1.0099953980813041 * y + 0.021041441191917323 * z;
            double z65 = 0.012314014864481998 * x - 0.020507649298898964 * y + 1.330365926242124 * z;
            return (ToGamma((float)(3.2409699419045226 * x65 - 1.537383177570094 * y65 - 0.4986107602930034 * z65)),
                    ToGamma((float)(-0.9692436362808796 * x65 + 1.8759675015077202 * y65 + 0.04155505740717559 * z65)),
                    ToGamma((float)(0.05563007969699366 * x65 - 0.20397695888897652 * y65 + 1.0569715142428786 * z65)));
        }

        public static (float L, float A, float B) SrgbToLab(float r, float g, float b)
        {
            (double lr, double lg, double lb) = (ToLinear(r), ToLinear(g), ToLinear(b));
            double x65 = 0.41239079926595934 * lr + 0.357584339383878 * lg + 0.1804807884018343 * lb;
            double y65 = 0.21263900587151027 * lr + 0.715168678767756 * lg + 0.07219231536073371 * lb;
            double z65 = 0.01933081871559182 * lr + 0.11919477979462598 * lg + 0.9505321522496607 * lb;
            double x = 1.0479298208405488 * x65 + 0.022946793341019088 * y65 - 0.05019222954313557 * z65;
            double y = 0.029627815688159344 * x65 + 0.990434484573249 * y65 - 0.01707382502938514 * z65;
            double z = -0.009243058152591178 * x65 + 0.015055144896577895 * y65 + 0.7518742899580008 * z65;
            double fx = F(x / D50[0]), fy = F(y / D50[1]), fz = F(z / D50[2]);
            return ((float)(116 * fy - 16), (float)(500 * (fx - fy)), (float)(200 * (fy - fz)));

            static double F(double t) => t > Epsilon ? Math.Cbrt(t) : (Kappa * t + 16) / 116;
        }

        /// <summary>A polar form's (lightness, chroma, hue in degrees) rectangular one.</summary>
        public static (float L, float A, float B) FromPolar(float lightness, float chroma, float hue)
        {
            float radians = hue * MathF.PI / 180;
            return (lightness, MathF.Max(chroma, 0) * MathF.Cos(radians), MathF.Max(chroma, 0) * MathF.Sin(radians));
        }

        /// <summary>A rectangular form's polar one; the hue NaN (powerless) where there is no chroma to speak of.</summary>
        public static (float L, float C, float H) ToPolar(float lightness, float a, float b, float powerless)
        {
            float chroma = MathF.Sqrt(a * a + b * b);
            float hue = chroma <= powerless ? float.NaN : MathF.Atan2(b, a) * 180 / MathF.PI;
            return (lightness, chroma, hue < 0 ? hue + 360 : hue);
        }

        /// <summary>sRGB (0..1 each) in <paramref name="space"/>'s components.</summary>
        public static (float, float, float) FromSrgb(Space space, float r, float g, float b) => space switch
        {
            Space.Srgb => (r, g, b),
            Space.SrgbLinear => (ToLinear(r), ToLinear(g), ToLinear(b)),
            Space.Lab => SrgbToLab(r, g, b),
            Space.Oklab => SrgbToOklab(r, g, b),
            Space.Lch => Polarize(SrgbToLab(r, g, b), 0.0015f),
            _ => Polarize(SrgbToOklab(r, g, b), 0.000004f),
        };

        private static (float, float, float) Polarize((float L, float A, float B) c, float powerless) => ToPolar(c.L, c.A, c.B, powerless);

        /// <summary><paramref name="space"/>'s components in sRGB, unclipped.</summary>
        public static (float R, float G, float B) ToSrgb(Space space, float c1, float c2, float c3) => space switch
        {
            Space.Srgb => (c1, c2, c3),
            Space.SrgbLinear => (ToGamma(c1), ToGamma(c2), ToGamma(c3)),
            Space.Lab => LabToSrgb(c1, c2, c3),
            Space.Oklab => OklabToSrgb(c1, c2, c3),
            Space.Lch => LabFromPolar(FromPolar(c1, c2, float.IsNaN(c3) ? 0 : c3)),
            _ => OklabFromPolar(FromPolar(c1, c2, float.IsNaN(c3) ? 0 : c3)),
        };

        private static (float, float, float) LabFromPolar((float L, float A, float B) c) => LabToSrgb(c.L, c.A, c.B);

        private static (float, float, float) OklabFromPolar((float L, float A, float B) c) => OklabToSrgb(c.L, c.A, c.B);

        /// <summary>
        /// <c>color-mix()</c> (CSS Color 5 §2): <paramref name="first"/> and <paramref name="second"/> (RGBA) interpolated in
        /// <paramref name="space"/> with premultiplied alpha, <paramref name="weight"/> of the way to the second, the alpha then
        /// scaled by <paramref name="alphaScale"/> (the percentages' sum below 100%); a hue the shorter way round.
        /// </summary>
        public static uint Mix(Space space, uint first, uint second, float weight, float alphaScale)
        {
            (float a1, float a2) = ((first & 0xFF) / 255f, (second & 0xFF) / 255f);
            (float x1, float y1, float z1) = FromSrgb(space, (first >> 24) / 255f, (first >> 16 & 0xFF) / 255f, (first >> 8 & 0xFF) / 255f);
            (float x2, float y2, float z2) = FromSrgb(space, (second >> 24) / 255f, (second >> 16 & 0xFF) / 255f, (second >> 8 & 0xFF) / 255f);
            bool polar = Polar(space);
            if (polar)
            {
                // A powerless hue takes the other's (CSS Color 4 §12.4); a transparent colour's lightness and chroma likewise.
                if (float.IsNaN(z1))
                    z1 = float.IsNaN(z2) ? 0 : z2;
                if (float.IsNaN(z2))
                    z2 = z1;
                if (z2 - z1 > 180)
                    z1 += 360;
                else if (z2 - z1 < -180)
                    z2 += 360;
            }
            float alpha = a1 + (a2 - a1) * weight;
            float Mixed(float c1, float c2, bool hue)
            {
                if (hue)
                    return c1 + (c2 - c1) * weight;
                float premultiplied = c1 * a1 + (c2 * a2 - c1 * a1) * weight;
                return alpha == 0 ? 0 : premultiplied / alpha;
            }
            float m1 = Mixed(x1, x2, false), m2 = Mixed(y1, y2, false), m3 = Mixed(z1, z2, polar);
            if (polar)
                m3 = (m3 % 360 + 360) % 360;
            (float r, float g, float b) = ToSrgb(space, m1, m2, m3);
            return Rgba(r, g, b, alpha * alphaScale);
        }
    }
}
