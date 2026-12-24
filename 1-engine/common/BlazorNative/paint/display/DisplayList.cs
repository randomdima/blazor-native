using System;
using System.Collections.Generic;
using BlazorNative.Dom;

namespace BlazorNative.Paint
{
    /// <summary>A rectangle in whole device pixels, snapped as Chromium snaps a box: edges rounded, so the size follows them.</summary>
    public readonly record struct PixelRect(int X, int Y, int Width, int Height)
    {
        public int Right => X + Width;
        public int Bottom => Y + Height;

        /// <summary>A rectangle in layout units, its edges snapped (<see cref="Layout.LayoutUnits.Snap"/>).</summary>
        public static PixelRect Snap(int x, int y, int width, int height)
        {
            int left = Layout.LayoutUnits.Snap(x), top = Layout.LayoutUnits.Snap(y);
            return new PixelRect(left, top, Layout.LayoutUnits.Snap(x + width) - left, Layout.LayoutUnits.Snap(y + height) - top);
        }
    }

    /// <summary>A corner's radii in px, horizontal and vertical (CSS Backgrounds 3 §5.1).</summary>
    public readonly record struct CornerRadius(float X, float Y)
    {
        public bool IsZero => X <= 0 || Y <= 0;
    }

    /// <summary>Radii of the four corners, clockwise from the top left; already scaled down where adjacent ones would overlap (§5.5).</summary>
    public readonly record struct CornerRadii(CornerRadius TopLeft, CornerRadius TopRight, CornerRadius BottomRight, CornerRadius BottomLeft)
    {
        public bool IsZero => TopLeft.IsZero && TopRight.IsZero && BottomRight.IsZero && BottomLeft.IsZero;
    }

    /// <summary>A border's four sides, clockwise from the top: widths in whole px, colours as RGBA, styles as keyword atoms.</summary>
    public readonly record struct BorderSides(int Top, int Right, int Bottom, int Left, uint TopColor, uint RightColor, uint BottomColor, uint LeftColor,
                                              int TopStyle, int RightStyle, int BottomStyle, int LeftStyle);

    /// <summary>A gradient stop: its offset along the gradient line (0 at the start point, 1 at the end) and its RGBA colour.</summary>
    public readonly record struct GradientStop(float Offset, uint Color);

    /// <summary>
    /// A box shadow (CSS Backgrounds 3 §7.1), resolved for its box: the shadow's shape (the border box, or for an inset
    /// shadow the padding box, moved by the offsets and grown by the spread; its radii grown with it), its blur as a
    /// Gaussian's standard deviation (half the blur radius) and colour; and the box it is cut by: drawn only outside the
    /// border box (<see cref="Inset"/> false), or only inside the padding box.
    /// </summary>
    public readonly record struct ShadowFill(float X, float Y, float Width, float Height, CornerRadii ShapeRadii, float Sigma, uint Color, bool Inset,
                                             PixelRect Cut, CornerRadii CutRadii);

    /// <summary>
    /// An image as a background's tiles (CSS Backgrounds 3 §3.4, Hosting-Model-Plan.md HM4): its <see cref="Images.ImageStore"/>
    /// id, one tile's place and size in px (fractional), and the step from a tile to the next along each axis, the tile and
    /// the space after it; 0 along an axis it does not repeat on. A <see cref="Tint"/> (RGBA) paints that colour through the
    /// image's alpha instead of the image: a mask over a background colour (Web-Pages-Plan.md WE10); 0 paints the image.
    /// </summary>
    public readonly record struct ImageTiling(int Image, float X, float Y, float Width, float Height, float StepX, float StepY, uint Tint = 0);

    /// <summary>A linear gradient's line in page px and its stops (CSS Images 3 §3.1.1), resolved for the box it fills.</summary>
    public readonly record struct GradientFill(float StartX, float StartY, float EndX, float EndY, int FirstStop, int StopCount);

    /// <summary>
    /// A glyph placed on the page: its id in the run's font, and its origin (pen position on the baseline) in px as laid
    /// out. Drawn upright, the origin goes to whole px (<see cref="X"/>, <see cref="Y"/>) and in x a phase of
    /// <see cref="Subpixel"/> quarters of a pixel more, which picks the glyph's rasterisation, as Skia's subpixel
    /// positioning places glyphs (the references show it); under a transform, Skia places the origin as laid out.
    /// </summary>
    public readonly record struct PlacedGlyph(int Glyph, float PenX, float PenY)
    {
        public const int SubpixelShift = 2, SubpixelSteps = 1 << SubpixelShift;

        public int X => Quarters >> SubpixelShift;
        public int Y => (int)MathF.Floor(PenY + 0.5f);
        public int Subpixel => Quarters & (SubpixelSteps - 1);

        /// <summary>The origin's x to the nearest quarter pixel.</summary>
        private int Quarters => (int)MathF.Floor(PenX * SubpixelSteps + 0.5f);
    }

    /// <summary>A run of glyphs in one font, size and colour; <see cref="FirstGlyph"/> indexes <see cref="DisplayList.Glyphs"/>.</summary>
    public readonly record struct GlyphRun(int Font, float Size, uint Color, int FirstGlyph, int GlyphCount);

    public enum DisplayCommandKind : byte
    {
        /// <summary>Fills <see cref="DisplayCommand.Rect"/> (rounded by its radii) with <see cref="DisplayCommand.Color"/>.</summary>
        Rect,

        /// <summary>Fills the rect (rounded) with <see cref="DisplayList.Gradients"/>[Index].</summary>
        Gradient,

        /// <summary>The border ring inside the rect (the border box) with <see cref="DisplayList.Borders"/>[Index]; the radii are the outer edge's.</summary>
        Border,

        /// <summary><see cref="DisplayList.Runs"/>[Index]; the rect bounds the text fragment.</summary>
        Glyphs,

        /// <summary>Image <see cref="DisplayCommand.Index"/> (an <see cref="Images.ImageStore"/> id) scaled into the rect, sampled smoothly.</summary>
        Image,

        /// <summary><see cref="DisplayList.Shadows"/>[Index]; the rect bounds what it can cover.</summary>
        Shadow,

        /// <summary>Clips what follows, up to the matching pop, to the rect (rounded).</summary>
        PushClip,
        PopClip,

        /// <summary>Composites what follows, up to the matching pop, as one layer at <see cref="DisplayCommand.Opacity"/>.</summary>
        PushLayer,
        PopLayer,

        /// <summary>
        /// Draws what follows, up to the matching pop, through <see cref="DisplayList.Transforms"/>[Index] (Interaction-Plan.md
        /// §4.8): its matrix, composed with every enclosing one, from the commands' coordinates to the target's. Clips
        /// pushed inside are in those coordinates; the transform keeps the target clip in force where it was pushed.
        /// </summary>
        PushTransform,
        PopTransform,

        /// <summary>The tiles of <see cref="DisplayList.Tilings"/>[Index] that fall in the rect, each its image scaled into it, sampled smoothly.</summary>
        Tiles,

        /// <summary>
        /// The nested document of frame <see cref="DisplayList.Frames"/>[Index] (Mirror-Plan.md N1), its viewport's origin at
        /// the rect's (the frame's content box), under the clip pushed before it. Drawn only once composed
        /// (<see cref="DocumentView.FrameList"/>); a renderer given the list itself draws nothing for it.
        /// </summary>
        Frame,
    }

    /// <summary>One command of the display list: plain data, with resource ids and indices into the list's side arrays, never GPU handles or font objects.</summary>
    public struct DisplayCommand
    {
        public DisplayCommandKind Kind;
        public PixelRect Rect;
        public CornerRadii Radii;
        public uint Color;
        public float Opacity;
        public int Index;
    }

    /// <summary>
    /// A stacking context's commands, [<see cref="Start"/>, <see cref="End"/>) of the list, its nested contexts' included;
    /// none for a context the viewport cannot show. Not spliced: a repaint writes the list anew (Performance-Plan.md P15).
    /// </summary>
    public readonly record struct DisplayPartition(Element Element, int Parent, int Start, int End);

    /// <summary>
    /// What the pointer can hit (Interaction-Plan.md §4.3): an element's border box (or an inline box's piece, or a text
    /// fragment) where it is painted, clipped as its paint is. Recorded in paint order, so the last region holding a point
    /// is the topmost there.
    /// </summary>
    public readonly record struct HitRegion(PixelRect Rect, PixelRect Clip, Element Element, HitPart Part, int Transform = -1, int RoundedClip = -1);

    /// <summary>
    /// A clip with radii, or a rounded box's own shape, that hit regions are tested against: its rectangle and radii in the coordinates of
    /// <see cref="DisplayList.Transforms"/>[<see cref="Transform"/>] (-1 for none), and the rounded clip around it (-1 for none).
    /// </summary>
    public readonly record struct RoundedHitClip(PixelRect Rect, CornerRadii Radii, int Transform, int Parent);

    /// <summary>
    /// A frame element painted into the list, and its content box: where its nested document goes (<see cref="DisplayCommandKind.Frame"/>);
    /// in the coordinates of <see cref="DisplayList.Transforms"/>[<see cref="Transform"/>] (-1 for none), as hit regions are.
    /// </summary>
    public readonly record struct DisplayFrame(Element Element, PixelRect Content, int Transform = -1);

    /// <summary>A transform of the list: its composed matrix, and the target clip in force where it was pushed.</summary>
    public readonly record struct DisplayTransform(Affine Matrix, PixelRect Outer);

    /// <summary>What of an element a region is.</summary>
    public enum HitPart : byte
    {
        Box,
        Text,

        /// <summary>The thumb of the element's vertical overlay scrollbar (Interaction-Plan.md §4.6).</summary>
        VerticalThumb,
        HorizontalThumb,
    }

    /// <summary>The topmost element under a point, and which part of it (its text, for <c>cursor: auto</c>; a scrollbar's thumb).</summary>
    public readonly record struct HitResult(Element Element, HitPart Part, PixelRect Rect)
    {
        public bool OverText => Part == HitPart.Text;

        /// <summary>The point tested, in <see cref="Rect"/>'s coordinates: through the inverse of the region's transform.</summary>
        public float LocalX { get; init; }
        public float LocalY { get; init; }
    }

    /// <summary>
    /// The display list (UI-Engine-Plan.md §4.8): a flat, backend-neutral sequence of commands in paint order, partitioned
    /// by stacking context, with side arrays for what does not fit a command. Arrays are reused across builds.
    /// </summary>
    public sealed class DisplayList
    {
        public List<DisplayCommand> Commands { get; } = new List<DisplayCommand>();
        public List<DisplayPartition> Partitions { get; } = new List<DisplayPartition>();
        public List<BorderSides> Borders { get; } = new List<BorderSides>();
        public List<GradientFill> Gradients { get; } = new List<GradientFill>();
        public List<ShadowFill> Shadows { get; } = new List<ShadowFill>();
        public List<GradientStop> Stops { get; } = new List<GradientStop>();
        public List<ImageTiling> Tilings { get; } = new List<ImageTiling>();
        public List<GlyphRun> Runs { get; } = new List<GlyphRun>();
        public List<PlacedGlyph> Glyphs { get; } = new List<PlacedGlyph>();
        public List<HitRegion> HitRegions { get; } = new List<HitRegion>();
        public List<DisplayTransform> Transforms { get; } = new List<DisplayTransform>();
        public List<RoundedHitClip> RoundedClips { get; } = new List<RoundedHitClip>();

        /// <summary>The frame elements painted, in paint order: what <see cref="DisplayCommandKind.Frame"/> commands index.</summary>
        public List<DisplayFrame> Frames { get; } = new List<DisplayFrame>();

        /// <summary>
        /// The text ports whose fonts the runs name. A port with a document's own faces is what keeps them (Memory-Plan.md
        /// ME13): a list drawn after its view matched its text anew, or went, still has its glyphs.
        /// </summary>
        internal List<Layout.ITextPort> Fonts { get; } = new List<Layout.ITextPort>();

        // The transforms pushed and not popped, innermost last, and where the clip stack stood when each was pushed.
        private readonly List<(int Transform, int Clips)> _transforms = new List<(int, int)>();

        // The intersection of the clips pushed so far, and the innermost rounded one, for the hit regions recorded under them.
        private readonly List<(PixelRect Rect, int Rounded)> _clips = new List<(PixelRect, int)>();
        private static readonly PixelRect Unclipped = new PixelRect(int.MinValue / 2, int.MinValue / 2, int.MaxValue, int.MaxValue);

        /// <summary>The viewport's size in px: what the canvas covers.</summary>
        public int Width { get; internal set; }
        public int Height { get; internal set; }

        /// <summary>Moves with every <see cref="Clear"/>: instances built from the list stand while it has not moved.</summary>
        public int Painted { get; private set; }

        /// <summary>
        /// Moves each time matrices of <see cref="Transforms"/> are rewritten in place, the rest of the list kept
        /// (Performance-Plan.md P18): a renderer whose instances are this <see cref="Painted"/>'s rewrites its entries.
        /// </summary>
        public int TransformsRewritten { get; private set; }

        internal void TransformsWereRewritten() => TransformsRewritten++;

        /// <summary>Paints in a row in which some side array held more than four times what it used (<see cref="GiveBack"/>).</summary>
        private int _oversizedPaints;

        public void Clear()
        {
            Painted++;
            GiveBack();
            Commands.Clear();
            Partitions.Clear();
            Borders.Clear();
            Gradients.Clear();
            Shadows.Clear();
            Stops.Clear();
            Tilings.Clear();
            Runs.Clear();
            Glyphs.Clear();
            Fonts.Clear();
            HitRegions.Clear();
            RoundedClips.Clear();
            _clips.Clear();
            Transforms.Clear();
            _transforms.Clear();
            Frames.Clear();
        }

        /// <summary>
        /// Lets the side arrays shrink after a document does (Tech-Debt S62): once some list has held more than four times what
        /// it used for 8 paints in a row, each such list falls to twice its last use. Kept at their largest otherwise, so a
        /// frame allocates nothing (Design.md §3.2).
        /// </summary>
        private void GiveBack()
        {
            const int Floor = 64, Paints = 8;
            bool oversized = Oversized(Commands) || Oversized(Partitions) || Oversized(Borders) || Oversized(Gradients) || Oversized(Shadows)
                || Oversized(Stops) || Oversized(Tilings) || Oversized(Runs) || Oversized(Glyphs) || Oversized(HitRegions) || Oversized(Transforms)
                || Oversized(RoundedClips) || Oversized(Frames);
            _oversizedPaints = oversized ? _oversizedPaints + 1 : 0;
            if (_oversizedPaints < Paints)
                return;
            _oversizedPaints = 0;
            Shrink(Commands); Shrink(Partitions); Shrink(Borders); Shrink(Gradients); Shrink(Shadows); Shrink(Stops); Shrink(Tilings);
            Shrink(Runs); Shrink(Glyphs); Shrink(HitRegions); Shrink(Transforms); Shrink(RoundedClips); Shrink(Frames);

            static bool Oversized<T>(List<T> list) => list.Capacity > Floor && list.Capacity > 4 * list.Count;

            static void Shrink<T>(List<T> list)
            {
                if (Oversized(list))
                    list.Capacity = Math.Max(2 * list.Count, Floor);
            }
        }

        /// <summary>
        /// Records that <paramref name="element"/> can be hit over <paramref name="rect"/> less the corners outside
        /// <paramref name="radii"/> (CSS Backgrounds 3 §5.3), under the clips in effect.
        /// </summary>
        /// <remarks>The radii shape this region only, not its box's descendants: a shape is a rounded clip no other region names.</remarks>
        public void AddHitRegion(PixelRect rect, Element element, HitPart part = HitPart.Box, CornerRadii radii = default)
        {
            if (element == null || rect.Width <= 0 || rect.Height <= 0)
                return;
            int rounded = RoundedClipInForce;
            if (!radii.IsZero)
            {
                RoundedClips.Add(new RoundedHitClip(rect, radii, TransformInForce, rounded));
                rounded = RoundedClips.Count - 1;
            }
            HitRegions.Add(new HitRegion(rect, LocalClip, element, part, TransformInForce, rounded));
        }

        /// <summary>The topmost region holding pixel (<paramref name="x"/>, <paramref name="y"/>); no element when none does.</summary>
        /// <remarks>
        /// The painter leaves out what the viewport cannot show (Painter.Culls), so a point outside the viewport may find
        /// nothing where the page has something.
        /// </remarks>
        public HitResult HitTest(int x, int y)
        {
            for (int i = HitRegions.Count - 1; i >= 0; i--)
            {
                if (Hits(HitRegions[i], x, y, out float px, out float py))
                    return new HitResult(HitRegions[i].Element, HitRegions[i].Part, HitRegions[i].Rect) { LocalX = px, LocalY = py };
            }
            return default;
        }

        /// <summary>
        /// Every element with a region holding pixel (<paramref name="x"/>, <paramref name="y"/>), topmost first, each once,
        /// added to <paramref name="into"/>: CSSOM View's <c>elementsFromPoint</c> over what was painted.
        /// </summary>
        /// <remarks>With <paramref name="hits"/>, each element's topmost hit is added to it in the same order.</remarks>
        public void HitTestAll(int x, int y, List<Element> into, List<HitResult> hits = null)
        {
            int first = into.Count;
            for (int i = HitRegions.Count - 1; i >= 0; i--)
            {
                if (Hits(HitRegions[i], x, y, out float px, out float py) && into.IndexOf(HitRegions[i].Element, first) < 0)
                {
                    into.Add(HitRegions[i].Element);
                    hits?.Add(new HitResult(HitRegions[i].Element, HitRegions[i].Part, HitRegions[i].Rect) { LocalX = px, LocalY = py });
                }
            }
        }

        private bool Hits(HitRegion region, int x, int y, out float px, out float py)
        {
            float targetX = x + 0.5f, targetY = y + 0.5f;
            (px, py) = (targetX, targetY);
            if (region.Transform >= 0)
            {
                // A transformed region: tested in its own coordinates, inside the clip its transform was pushed under.
                DisplayTransform transform = Transforms[region.Transform];
                if (!Contains(transform.Outer, px, py))
                    return false;
                (px, py) = transform.Matrix.Inverse().Apply(px, py);
            }
            return Contains(region.Rect, px, py) && Contains(region.Clip, px, py) && InsideRoundedClips(region.RoundedClip, targetX, targetY);
        }

        private static bool Contains(PixelRect r, float x, float y) => x >= r.X && y >= r.Y && x < (long)r.X + r.Width && y < (long)r.Y + r.Height;

        /// <summary>Whether the target's point is inside rounded clip <paramref name="index"/> and every one around it, each in its own coordinates.</summary>
        private bool InsideRoundedClips(int index, float x, float y)
        {
            for (; index >= 0; index = RoundedClips[index].Parent)
            {
                RoundedHitClip clip = RoundedClips[index];
                (float px, float py) = clip.Transform >= 0 ? Transforms[clip.Transform].Matrix.Inverse().Apply(x, y) : (x, y);
                if (!InsideRoundedRect(clip.Rect, clip.Radii, px, py))
                    return false;
            }
            return true;
        }

        /// <summary>The rectangle less what its corners' ellipses leave out: the shape ui.glsl's <c>roundedBox</c> covers.</summary>
        private static bool InsideRoundedRect(PixelRect r, CornerRadii radii, float x, float y)
        {
            if (!Contains(r, x, y))
                return false;
            float left = r.X, top = r.Y, right = (long)r.X + r.Width, bottom = (long)r.Y + r.Height;
            CornerRadius c = radii.TopLeft;
            if (!c.IsZero && x < left + c.X && y < top + c.Y)
                return InsideEllipse(x - (left + c.X), y - (top + c.Y), c);
            c = radii.TopRight;
            if (!c.IsZero && x > right - c.X && y < top + c.Y)
                return InsideEllipse(x - (right - c.X), y - (top + c.Y), c);
            c = radii.BottomRight;
            if (!c.IsZero && x > right - c.X && y > bottom - c.Y)
                return InsideEllipse(x - (right - c.X), y - (bottom - c.Y), c);
            c = radii.BottomLeft;
            if (!c.IsZero && x < left + c.X && y > bottom - c.Y)
                return InsideEllipse(x - (left + c.X), y - (bottom - c.Y), c);
            return true;

            static bool InsideEllipse(float dx, float dy, CornerRadius c) => (dx / c.X) * (dx / c.X) + (dy / c.Y) * (dy / c.Y) <= 1;
        }

        public void FillRect(PixelRect rect, CornerRadii radii, uint color)
            => Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Rect, Rect = rect, Radii = radii, Color = color });

        public void FillGradient(PixelRect rect, CornerRadii radii, GradientFill gradient)
        {
            Gradients.Add(gradient);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Gradient, Rect = rect, Radii = radii, Index = Gradients.Count - 1 });
        }

        /// <summary>A shadow, over <paramref name="bounds"/>: all it can cover.</summary>
        public void DrawShadow(PixelRect bounds, ShadowFill shadow)
        {
            Shadows.Add(shadow);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Shadow, Rect = bounds, Color = shadow.Color, Index = Shadows.Count - 1 });
        }

        public void Border(PixelRect rect, CornerRadii radii, BorderSides sides)
        {
            Borders.Add(sides);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Border, Rect = rect, Radii = radii, Index = Borders.Count - 1 });
        }

        public void DrawGlyphs(PixelRect bounds, GlyphRun run)
        {
            Runs.Add(run);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Glyphs, Rect = bounds, Color = run.Color, Index = Runs.Count - 1 });
        }

        public void DrawImage(PixelRect rect, int image) => Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Image, Rect = rect, Index = image });

        /// <summary>The tiles of <paramref name="tiling"/> that fall in <paramref name="rect"/>.</summary>
        public void DrawTiles(PixelRect rect, ImageTiling tiling)
        {
            Tilings.Add(tiling);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Tiles, Rect = rect, Index = Tilings.Count - 1 });
        }

        /// <summary>The place of <paramref name="frame"/>'s nested document, its viewport <paramref name="content"/>.</summary>
        public void DrawFrame(PixelRect content, Element frame)
        {
            Frames.Add(new DisplayFrame(frame, content, TransformInForce));
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.Frame, Rect = content, Index = Frames.Count - 1 });
        }

        public void PushClip(PixelRect rect, CornerRadii radii)
        {
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.PushClip, Rect = rect, Radii = radii });
            PixelRect local = LocalClip;
            int rounded = RoundedClipInForce;
            if (!radii.IsZero)
            {
                RoundedClips.Add(new RoundedHitClip(rect, radii, TransformInForce, rounded));
                rounded = RoundedClips.Count - 1;
            }
            _clips.Add((local == Unclipped ? rect : Intersect(local, rect), rounded));
        }

        /// <summary>The clips pushed since the innermost transform, intersected: what hit regions and instances test locally.</summary>
        private PixelRect LocalClip => _clips.Count > (_transforms.Count > 0 ? _transforms[^1].Clips : 0) ? _clips[^1].Rect : Unclipped;

        /// <summary>The innermost rounded clip pushed and not popped, across transforms: <see cref="RoundedClips"/>' index, or -1.</summary>
        private int RoundedClipInForce => _clips.Count > 0 ? _clips[^1].Rounded : -1;

        private int TransformInForce => _transforms.Count > 0 ? _transforms[^1].Transform : -1;

        /// <summary>Starts drawing through <paramref name="matrix"/> (absolute: already composed with the enclosing transforms).</summary>
        public void PushTransform(Affine matrix)
        {
            PixelRect outer = _transforms.Count > 0 ? Transforms[_transforms[^1].Transform].Outer : _clips.Count > 0 ? _clips[^1].Rect : Unclipped;
            Transforms.Add(new DisplayTransform(matrix, outer));
            _transforms.Add((Transforms.Count - 1, _clips.Count));
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.PushTransform, Index = Transforms.Count - 1 });
        }

        public void PopTransform()
        {
            _transforms.RemoveAt(_transforms.Count - 1);
            Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.PopTransform });
        }

        /// <summary>The composed matrix in force, for a transform pushed inside it.</summary>
        public Affine CurrentTransform => _transforms.Count > 0 ? Transforms[_transforms[^1].Transform].Matrix : Affine.Identity;

        /// <summary>Ends the clip; one that clipped nothing is dropped with its push.</summary>
        public void PopClip()
        {
            Pop(DisplayCommandKind.PushClip, DisplayCommandKind.PopClip);
            _clips.RemoveAt(_clips.Count - 1);
        }

        private static PixelRect Intersect(PixelRect a, PixelRect b)
        {
            int left = Math.Max(a.X, b.X), top = Math.Max(a.Y, b.Y);
            int right = (int)Math.Min((long)a.X + a.Width, (long)b.X + b.Width), bottom = (int)Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height);
            return new PixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
        }

        public void PushLayer(float opacity) => Commands.Add(new DisplayCommand { Kind = DisplayCommandKind.PushLayer, Opacity = opacity });

        public void PopLayer() => Pop(DisplayCommandKind.PushLayer, DisplayCommandKind.PopLayer);

        private void Pop(DisplayCommandKind push, DisplayCommandKind pop)
        {
            if (Commands.Count > 0 && Commands[^1].Kind == push)
                Commands.RemoveAt(Commands.Count - 1);
            else
                Commands.Add(new DisplayCommand { Kind = pop });
        }

        internal int BeginPartition(Element element, int parent)
        {
            Partitions.Add(new DisplayPartition(element, parent, Commands.Count, -1));
            return Partitions.Count - 1;
        }

        internal void EndPartition(int partition) => Partitions[partition] = Partitions[partition] with { End = Commands.Count };

        /// <summary>The glyphs of <paramref name="run"/>.</summary>
        public ReadOnlySpan<PlacedGlyph> GlyphsOf(GlyphRun run) => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Glyphs).Slice(run.FirstGlyph, run.GlyphCount);
    }
}
