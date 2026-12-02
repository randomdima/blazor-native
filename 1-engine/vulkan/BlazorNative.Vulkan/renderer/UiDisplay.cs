using System;
using System.Globalization;

namespace BlazorNative.Vulkan
{
    /// <summary>A display mode: its visible region in px and its refresh rate in millihertz, as VkDisplayModeParametersKHR has them.</summary>
    public readonly record struct UiDisplayMode(int Width, int Height, int RefreshMillihertz);

    /// <summary>
    /// The display a VK_KHR_display screen shows on (HiDPI-Plan.md §3.2, H4): what it reports, the mode chosen on it, and the
    /// device pixel ratio its physical size suggests. Its choices are pure functions of the reported values, so recorded
    /// displays test them.
    /// </summary>
    /// <param name="PhysicalWidth">The panel's own resolution (<c>physicalResolution</c>); 0 when the driver does not know it.</param>
    /// <param name="WidthMillimetres">The visible area's size (<c>physicalDimensions</c>, from the EDID); 0 when unknown.</param>
    public sealed record UiDisplay(string Name, int PhysicalWidth, int PhysicalHeight, int WidthMillimetres, int HeightMillimetres, UiDisplayMode Mode)
    {
        /// <summary>Ratio 1's density: CSS's reference px is 1/96 in (CSS Values 4 §6.2), at a desk's distance.</summary>
        public const double ReferenceDpi = 96;

        /// <summary>
        /// Above this the size cannot be the display's: the densest phone panels are about 560 dpi. Lower densities are
        /// plausible (a large TV is 40) and give 1.
        /// </summary>
        public const double MaximumDpi = 600;

        /// <summary>
        /// The density counts this much more before it is rounded down: an EDID's basic size is whole centimetres, up to
        /// 5 mm (about 1.5 % of a panel's width) smaller than the panel, which would otherwise drop a display at a whole step
        /// to the step below.
        /// </summary>
        public const double SizeAllowance = 1.02;

        /// <summary>Px and mm whose aspects differ by more than this are not the same rectangle: the size is not the display's.</summary>
        public const double AspectTolerance = 1.2;

        public const float MaximumRatio = 4;

        /// <summary>The mode is the panel's own resolution, so nothing scales the image to it.</summary>
        public bool Native => Mode.Width == PhysicalWidth && Mode.Height == PhysicalHeight;

        /// <summary>The mode's density in dots per inch over the reported size; null when there is no size, or one that is not the display's.</summary>
        public double? Dpi => Density(Mode.Width, Mode.Height, WidthMillimetres, HeightMillimetres);

        /// <summary>The device pixel ratio its density suggests (<see cref="RatioFor"/>), for the mode's px.</summary>
        public float Ratio => RatioFor(Mode.Width, Mode.Height, WidthMillimetres, HeightMillimetres);

        /// <summary>
        /// The index of the native mode in <paramref name="modes"/>: of those whose visible region is the physical
        /// resolution, the highest refresh rate, the first listed at equal rates. Without one (an unknown resolution, or
        /// none of its size), the first listed, which drivers make the preferred one (Linux sorts it first). -1 for none.
        /// </summary>
        public static int ChooseMode(int physicalWidth, int physicalHeight, ReadOnlySpan<UiDisplayMode> modes)
        {
            int chosen = -1;
            for (int i = 0; i < modes.Length; i++)
            {
                if (modes[i].Width == physicalWidth && modes[i].Height == physicalHeight
                    && (chosen < 0 || modes[i].RefreshMillihertz > modes[chosen].RefreshMillihertz))
                    chosen = i;
            }
            return chosen >= 0 ? chosen : modes.Length > 0 ? 0 : -1;
        }

        /// <summary>
        /// The ratio for <paramref name="width"/> by <paramref name="height"/> px shown over the given millimetres: the density
        /// against <see cref="ReferenceDpi"/>, with <see cref="SizeAllowance"/>, rounded down to a quarter, between 1 and
        /// <see cref="MaximumRatio"/>. 1 for no size or one that is not the display's (<see cref="Density"/>).
        /// </summary>
        /// <remarks>Rounded down: a display between two steps gets the smaller UI, which keeps more of a page on it.</remarks>
        public static float RatioFor(int width, int height, int widthMillimetres, int heightMillimetres)
        {
            if (Density(width, height, widthMillimetres, heightMillimetres) is not double dpi)
                return 1;
            double quarters = Math.Floor(dpi / ReferenceDpi * SizeAllowance * 4);
            return Math.Clamp((float)(quarters / 4), 1, MaximumRatio);
        }

        /// <summary>
        /// Px along the diagonal per inch of it; null when a size is 0, is an aspect ratio rather than a size (16×9 or 16×10
        /// at cm, mm or tenths of a mm: TVs and projectors put them in the EDID, as this machine's LG TV does with 160×90 cm),
        /// is not the shape of the px (<see cref="AspectTolerance"/>), or is denser than <see cref="MaximumDpi"/>.
        /// </summary>
        public static double? Density(int width, int height, int widthMillimetres, int heightMillimetres)
        {
            if (width <= 0 || height <= 0 || widthMillimetres <= 0 || heightMillimetres <= 0 || IsAspect(widthMillimetres, heightMillimetres))
                return null;
            double pixels = width / (double)height, millimetres = widthMillimetres / (double)heightMillimetres;
            if (Math.Max(pixels, millimetres) / Math.Min(pixels, millimetres) > AspectTolerance)
                return null;
            double dpi = Math.Sqrt((double)width * width + (double)height * height)
                         / Math.Sqrt((double)widthMillimetres * widthMillimetres + (double)heightMillimetres * heightMillimetres) * 25.4;
            return dpi <= MaximumDpi ? dpi : null;
        }

        private static bool IsAspect(int widthMillimetres, int heightMillimetres)
        {
            for (int unit = 1; unit <= 100; unit *= 10)
            {
                if (widthMillimetres == 16 * unit && (heightMillimetres == 9 * unit || heightMillimetres == 10 * unit))
                    return true;
            }
            return false;
        }

        /// <summary>What it reports and what was chosen, for the console.</summary>
        public string Describe()
        {
            var c = CultureInfo.InvariantCulture;
            string size = WidthMillimetres > 0 && HeightMillimetres > 0 ? $"{WidthMillimetres}x{HeightMillimetres} mm" : "no size";
            string ratio = Dpi is double dpi
                ? string.Format(c, "{0:0} dpi: ratio {1:0.##}", dpi, Ratio)
                : WidthMillimetres > 0 && HeightMillimetres > 0 ? "not the display's size: ratio 1" : "ratio 1";
            return string.Format(c, "{0}: {1}x{2} px, {3}; mode {4}x{5} at {6:0.###} Hz, {7}; {8}", Name, PhysicalWidth, PhysicalHeight, size,
                Mode.Width, Mode.Height, Mode.RefreshMillihertz / 1000.0, Native ? "native" : "not native", ratio);
        }
    }
}
