namespace BlazorNative.Platform.Wayland;

/// <summary>
/// A surface's scale in fractional-scale-v1's 120ths, and the conversions between the protocol's logical px and the
/// engine's device px (HiDPI-Plan.md §4). Sizes round as fractional-scale-v1 says for a toplevel: half away from zero.
/// </summary>
internal static class SurfaceScale
{
    /// <summary>Scale 1: fractional-scale-v1's denominator.</summary>
    public const int One = 120;

    /// <summary>The scale nearest <paramref name="ratio"/>, at least 1/120.</summary>
    public static int Of(float ratio) => Math.Max(1, (int)MathF.Round(ratio * One));

    /// <summary>
    /// A logical length in device px: a buffer's size for a surface of that size ("multiplying the surface size by the
    /// intended scale … rounded halfway away from zero", fractional-scale-v1.xml).
    /// </summary>
    public static int Device(int logical, int scale) => (int)RoundHalfAway((long)logical * scale, One);

    /// <summary>A device length in logical px, rounded half away from zero.</summary>
    public static int Logical(int device, int scale) => (int)RoundHalfAway((long)device * One, scale);

    /// <summary>The logical coordinate at or after a device one: a region's start, rounded inward.</summary>
    public static int LogicalCeiling(int device, int scale) => (int)-FloorDivide(-(long)device * One, scale);

    /// <summary>The logical coordinate at or before a device one: a region's end, rounded inward.</summary>
    public static int LogicalFloor(int device, int scale) => (int)FloorDivide((long)device * One, scale);

    /// <summary>The device px a <c>wl_fixed</c> logical coordinate (1/256 px) falls in; at scale 1, <c>fixed &gt;&gt; 8</c>.</summary>
    public static int DevicePoint(int fixedLogical, int scale) => (int)FloorDivide((long)fixedLogical * scale, 256L * One);

    /// <summary>
    /// The viewport's destination for a buffer of <paramref name="buffer"/> device px on a window of <paramref name="window"/>
    /// logical px: the window's size and, beyond it, the rest of the buffer (a shadow drawn around it) in logical px.
    /// </summary>
    /// <remarks>
    /// The buffer is <see cref="Device"/> of the destination, as the protocol asks, when the part beyond the window is a
    /// whole device length at the scale: the window frame's shadow, <c>Device(2 × margin)</c>, is at every multiple of 0.25.
    /// </remarks>
    public static (int Width, int Height) Destination((int Width, int Height) buffer, (int Width, int Height) window, int scale)
        => (window.Width + Logical(buffer.Width - Device(window.Width, scale), scale), window.Height + Logical(buffer.Height - Device(window.Height, scale), scale));

    private static long RoundHalfAway(long numerator, long denominator)
        => numerator >= 0 ? (numerator + denominator / 2) / denominator : -((-numerator + denominator / 2) / denominator);

    private static long FloorDivide(long numerator, long denominator)
        => numerator >= 0 ? numerator / denominator : -((-numerator + denominator - 1) / denominator);
}

/// <summary>
/// The <c>wp_viewport</c> destination last sent: double-buffered surface state, applied by the commit Mesa makes inside the
/// present, so it is sent before each present whose buffer would otherwise be shown at the wrong size (HiDPI-Plan.md §4).
/// </summary>
internal struct ViewportDestination
{
    /// <summary>No destination: the surface is its buffer's size. A new viewport's state.</summary>
    public static readonly (int Width, int Height) Unset = (-1, -1);

    private (int Width, int Height)? _sent;

    public (int Width, int Height) Sent => _sent ?? Unset;

    /// <summary>
    /// Whether a present of <paramref name="buffer"/> on a <paramref name="window"/> of logical px at <paramref name="scale"/>
    /// needs a new destination first, and which (<see cref="Unset"/> at scale 1, as before any was sent).
    /// </summary>
    public bool Next((int Width, int Height) buffer, (int Width, int Height) window, int scale, out (int Width, int Height) destination)
    {
        destination = scale == SurfaceScale.One ? Unset : SurfaceScale.Destination(buffer, window, scale);
        if (buffer.Width <= 0 || buffer.Height <= 0 || destination == Sent)
            return false;
        _sent = destination;
        return true;
    }
}
