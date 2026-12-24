using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Style;

namespace BlazorNative.Paint
{
    /// <summary>
    /// Paints a laid-out document into a display list (UI-Engine-Plan.md §4.8) in CSS 2.1 Appendix E's order: per stacking
    /// context its background and border, negative z-index layers, block backgrounds, inline content and atomic boxes
    /// (inline-blocks, flex items), positioned descendants in tree order, then positive z-index layers. Snaps to device
    /// pixels here, once, so every backend sees the same rectangles (glyphs: x to quarter pixels, y to whole ones).
    /// </summary>
    /// <remarks>
    /// Simplifications for U1: a positioned box whose z-index is auto, and an atomic box, paint their positioned
    /// descendants within themselves rather than handing them to the enclosing stacking context; a positioned inline box
    /// paints in flow.
    /// <para>
    /// Scrolling (Interaction-Plan.md §4.6): a scroller's content is painted moved by its offset in <paramref name="scroll"/>,
    /// inside its clip; the viewport's offset moves the whole document but not fixed boxes. Absolute boxes whose containing
    /// block is outside a scroller still move with it here.
    /// </para>
    /// </remarks>
    public sealed partial class Painter(LayoutEngine layout, ScrollState scroll = null)
    {
        private readonly record struct Layer(LayoutBox Box, int X, int Y, int Z);

        /// <summary>Insertion sort by Z (unique: z-index, then tree order): layers are few and mostly in order, and List.Sort with a comparer allocates.</summary>
        private void SortByZ(int first, int count)
        {
            for (int i = first + 1; i < first + count; i++)
            {
                Layer layer = _layers[i];
                int j = i - 1;
                for (; j >= first && _layers[j].Z > layer.Z; j--)
                    _layers[j + 1] = _layers[j];
                _layers[j + 1] = layer;
            }
        }

        // Stacks shared by the recursion: a context's layers, and a layer's clips, are a range at the end, removed when done.
        private readonly List<Layer> _layers = new List<Layer>();
        private readonly List<(LayoutBox Box, int X, int Y)> _clips = new List<(LayoutBox, int, int)>();

        // Outlines met while painting a stacking context, painted over all of its content when it ends (Appendix E step 10).
        private readonly List<(ComputedStyle Style, PixelRect Rect)> _outlines = new List<(ComputedStyle, PixelRect)>();

        // Scrollers under the pointer met while painting a stacking context: their thumbs go over all of it, with the outlines.
        private readonly List<(LayoutBox Box, PixelRect Padding)> _thumbs = new List<(LayoutBox, PixelRect)>();

        // An open select's list, painted over everything once the page is painted.
        private (LayoutBox Box, PixelRect Border)? _openList;
        private readonly List<TextGlyph> _shaped = new List<TextGlyph>();
        private TextGlyph[] _rowGlyphs = [];                // a row's glyphs, copied into the list as it is painted

        // A gradient's stop offsets while they are fixed up; grown, never shrunk.
        private float[] _stopOffsets = new float[8];

        private DisplayList _list;
        private LayoutBox _canvasSource;

        /// <summary>
        /// A canvas without a background stays transparent instead of white (a browser's default): for a document composited
        /// over something else, as a window's frame over the desktop.
        /// </summary>
        public bool TransparentCanvas { get; set; }

        /// <summary>
        /// The canvas is painted opaque even where <see cref="TransparentCanvas"/> asks otherwise: a nested document whose
        /// root's used colour scheme differs from its frame element's (<see cref="DocumentView.EmbedderDark"/>).
        /// </summary>
        public bool OpaqueCanvas { get; set; }

        /// <summary>
        /// Leaves out what the viewport and the overflow clips around it cannot show (Performance-Plan.md P15): a subtree
        /// whose ink (<see cref="LayoutBox.InkLeft"/>) misses them, a text fragment or an inline box's piece that does. The
        /// renderer culls the same way, so the frame is the same; hit regions are kept for every point of the viewport.
        /// </summary>
        /// <remarks>Each scroll repaints (Interaction-Plan.md U3.3), so what scrolling reveals is painted when it does.</remarks>
        public bool Culls { get; set; } = true;

        /// <summary>The boxes the last <see cref="Paint"/> classified: all of them after a layout, else those of the elements marked for paint; 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public int BoxesClassified { get; private set; }

        // The layout pass whose boxes are classified; another pass recycled them.
        private int _classifiedPass = -1;

        /// <summary>What rewriting an entry of the list's transforms needs: the entry it composes with (-1: none), the box's own matrix and snapped border box.</summary>
        private struct TransformSource
        {
            public int Parent;
            public Affine Own;
            public PixelRect Border;
            public LayoutBox Box;

            /// <summary>The box's element when the box is its principal one (not a pseudo-element's): what a rewrite reads.</summary>
            public Element Element;
            public int Stamp;
        }

        // Per entry of the last list painted; the entries open while painting, innermost last.
        private readonly List<TransformSource> _transformSources = new List<TransformSource>();
        private readonly List<int> _openTransforms = new List<int>();
        private DisplayList _painted;
        private int _paintedVersion, _rewriteStamp;
        private bool _boxPaintedTwice;

        /// <summary>The entries the last <see cref="RewriteTransforms"/> rewrote; 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public int TransformsRewritten { get; private set; }

        public void Paint(DisplayList list)
        {
            _list = list;
            list.Clear();
            layout.Images?.BeginPaint();
            list.Fonts.Add(layout.Text);
            _textHits.Clear();
            _transformSources.Clear();
            _openTransforms.Clear();
            _boxPaintedTwice = false;
            list.Width = LayoutUnits.Snap(layout.ViewportWidth);
            list.Height = LayoutUnits.Snap(layout.ViewportHeight);
            LayoutBox root = layout.Root;
            _canvasSource = CanvasSource(root);
            uint canvas = _canvasSource != null ? ColorOf(_canvasSource.Style, _canvasSource.Style.BackgroundColor) : 0;
            if (PerformanceDiagnostics.Enabled)
                (BoxesClassified, TransformsRewritten) = (0, 0);
            if (layout.Pass != _classifiedPass)
            {
                Classify(root, default);
                _classifiedPass = layout.Pass;
            }
            else if (root.Element != null)
                Reclassify(root.Element);
            _culls.Clear();
            _cull = Culls ? new Cull(0, 0, list.Width * LayoutUnits.PerPixel, list.Height * LayoutUnits.PerPixel) : Cull.Everything;
            int partition = list.BeginPartition(root.Element, -1);
            if (Alpha(canvas) != 0 || !TransparentCanvas || OpaqueCanvas)
                list.FillRect(new PixelRect(0, 0, list.Width, list.Height), default, Alpha(canvas) == 0 ? 0xFFFFFFFF : canvas);
            (int viewportX, int viewportY) = scroll?.Offset(root.Element) ?? default;
            int rootX = root.X + root.RelativeX - viewportX * LayoutUnits.PerPixel, rootY = root.Y + root.RelativeY - viewportY * LayoutUnits.PerPixel;
            if (_canvasSource != null)
                CanvasBackground(root, rootX, rootY);
            _openList = null;
            PaintContext(root, rootX, rootY, partition, stackingContext: false);
            if (_openList is { } open)
                PaintSelectList(open.Box, open.Border);
            list.EndPartition(partition);
            _list = null;
            (_canvasSource, _openList, _lineStyle, _lineMetricsOf) = (null, null, null, null);      // boxes are valid only until the next layout recycles them
            (_painted, _paintedVersion) = (list, list.Painted);
        }

        /// <summary>
        /// Rewrites the matrices of <paramref name="elements"/>' transforms, and of every transform inside them, in the list
        /// the last <see cref="Paint"/> wrote, from the elements' current styles, without painting (Performance-Plan.md P18):
        /// what a repaint would write when nothing but transforms changed (<see cref="StyleChange.Transform"/>). Returns the
        /// entries rewritten, every element's <see cref="NodeFlags.TransformChanged"/> cleared; or -1 when that cannot stand
        /// for a repaint: the list was written since, a layout ran, or an element's transform is not one entry of it.
        /// </summary>
        /// <remarks>
        /// Nothing else in the list depends on a matrix: a transformed box's ink is unbounded and culling starts again
        /// inside it, clips inside are in its coordinates, and an open select's list is painted outside every transform.
        /// </remarks>
        public int RewriteTransforms(DisplayList list, List<Element> elements)
        {
            if (list != _painted || list.Painted != _paintedVersion || layout.Pass != _classifiedPass || _boxPaintedTwice)
                return -1;
            Span<TransformSource> sources = CollectionsMarshal.AsSpan(_transformSources);
            int stamp = ++_rewriteStamp, first = sources.Length;
            if (elements.Count >= sources.Length / 8)
            {
                // Many: the entries scanned in order for their flagged elements, sparing a lookup each (Performance-Plan.md P18).
                int found = 0;
                for (int i = 0; i < sources.Length; i++)
                {
                    if (sources[i].Element is not { } element || (element.Flags & NodeFlags.TransformChanged) == 0)
                        continue;
                    found++;
                    if (!Reread(sources, i, stamp))
                        return -1;
                    if (sources[i].Stamp == stamp)
                        first = Math.Min(first, i);
                }
                if (found != elements.Count)
                    return -1;                          // one has no entry, or is in the list twice
            }
            else
            {
                foreach (Element element in elements)
                {
                    LayoutBox box = layout.BoxFor(element);
                    if (box == null || (uint)box.TransformEntry >= (uint)sources.Length || sources[box.TransformEntry].Box != box)
                        return -1;
                    if (!Reread(sources, box.TransformEntry, stamp))
                        return -1;
                    if (sources[box.TransformEntry].Stamp == stamp)
                        first = Math.Min(first, box.TransformEntry);
                }
            }
            // An entry follows every entry it composes with.
            Span<DisplayTransform> table = CollectionsMarshal.AsSpan(list.Transforms);
            int rewritten = 0;
            for (int i = first; i < sources.Length; i++)
            {
                ref TransformSource source = ref sources[i];
                if (source.Stamp != stamp && (source.Parent < 0 || sources[source.Parent].Stamp != stamp))
                    continue;
                source.Stamp = stamp;
                Affine outer = source.Parent < 0 ? Affine.Identity : table[source.Parent].Matrix;
                table[i] = new DisplayTransform(outer.Then(source.Own), table[i].Outer);
                rewritten++;
            }
            if (rewritten > 0)
                list.TransformsWereRewritten();
            if (PerformanceDiagnostics.Enabled)
                (BoxesClassified, TransformsRewritten) = (0, rewritten);
            return rewritten;
        }

        /// <summary>
        /// Entry <paramref name="i"/>'s own matrix from its box's element's style now, stamped when it moved, the element's
        /// <see cref="NodeFlags.TransformChanged"/> cleared; false when the element has no transform.
        /// </summary>
        private static bool Reread(Span<TransformSource> sources, int i, int stamp)
        {
            ref TransformSource source = ref sources[i];
            Element element = source.Element;
            element.Flags &= ~NodeFlags.TransformChanged;
            ComputedStyle style = element.Style;
            StyleGroup group = style.Groups[TransformGroup];
            if (group.Objects?[TransformSlot] is not TransformList)
                return false;
            Affine own = Own(group, source.Border.X, source.Border.Y, source.Border.Width, source.Border.Height);
            if (own != source.Own)
                (source.Own, source.Stamp) = (own, stamp);
            return true;
        }

        private static readonly int TransformGroup = (int)CssProperties.Group(CssProperty.Transform), TransformSlot = CssProperties.Slot(CssProperty.Transform),
            OriginSlot = CssProperties.Slot(CssProperty.TransformOrigin);

        /// <summary>
        /// A box's own matrix from its style's transform group (read directly: P18 reads it for every arrow of a move), for
        /// a border box at (<paramref name="x"/>, <paramref name="y"/>) sized <paramref name="width"/> × <paramref name="height"/> px.
        /// </summary>
        private static Affine Own(StyleGroup group, float x, float y, float width, float height)
            => Affine.Of((TransformList)group.Objects[TransformSlot], ((ValueList)group.Objects[OriginSlot]).Items, x, y, width, height);

        /// <summary>A transformed style's matrix for a border box at (<paramref name="x"/>, <paramref name="y"/>) sized <paramref name="width"/> × <paramref name="height"/> px.</summary>
        internal static Affine TransformOf(ComputedStyle style, float x, float y, float width, float height) => Own(style.Groups[TransformGroup], x, y, width, height);

        /// <summary>The box whose background paints the canvas (CSS Backgrounds 3 §2.11.2): the root's, else the body's.</summary>
        private static LayoutBox CanvasSource(LayoutBox root)
        {
            if (HasBackground(root.Style))
                return root;
            foreach (LayoutBox child in root.Children)
            {
                if (child.Element?.Tag == KnownAtoms.Body)
                    return HasBackground(child.Style) ? child : null;
            }
            return null;

            static bool HasBackground(ComputedStyle style) => Alpha(ColorOf(style, style.BackgroundColor)) != 0 || HasImages(style);
        }

        /// <summary>Whether a background-image names any image: a gradient, a URL, or layers (CSS Backgrounds 3 §3.1).</summary>
        private static bool HasImages(ComputedStyle style) => style.BackgroundImage.Kind is CssValueKind.LinearGradient or CssValueKind.Url or CssValueKind.List;

        /// <summary>
        /// The canvas source's image layers over the whole canvas (CSS Backgrounds 3 §2.11.2), placed in the root's boxes,
        /// its border box at (<paramref name="rootX"/>, <paramref name="rootY"/>), as the root's own background would be, and
        /// repeated past them as their repeats say.
        /// </summary>
        private void CanvasBackground(LayoutBox root, int rootX, int rootY)
        {
            var placed = new BackgroundBox(rootX, rootY, root.Width, root.Height, root.BorderTop, root.BorderRight, root.BorderBottom, root.BorderLeft,
                root.PaddingTop, root.PaddingRight, root.PaddingBottom, root.PaddingLeft);
            Background(_canvasSource.Style, placed, placed, default, canvas: new PixelRect(0, 0, _list.Width, _list.Height));
        }

        // ---- stacking contexts and layers ----

        // HoldsLayers: a descendant is a layer, which the stacking context collects from inside the box.
        private const byte Positioned = 1, StackingContext = 2, Atomic = 4, Clipping = 8, Decorated = 16, Translucent = 32, Transformed = 64, HoldsLayers = 128;

        /// <summary>Every box's flags and ink, after a layout, under the decorations in force from its parent (<paramref name="scope"/>); the box's ink.</summary>
        private Ink Classify(LayoutBox box, DecorationScope scope)
        {
            ClassifyOwn(box);
            Ink ink = OwnInk(box, scope);
            scope = Inside(box, scope);
            bool held = false;
            foreach (LayoutBox child in box.Children)
            {
                Ink childInk = Classify(child, scope);
                bool layered = Layered(child);
                held |= layered;
                ink = ink.Union(Contribution(box, child, childInk, layered));
            }
            if (held)
                box.PaintFlags |= HoldsLayers;
            SetInk(box, ink);
            return ink;
        }

        /// <summary>
        /// Classifies again, between layouts, the boxes of the elements marked for paint since the last paint, found along
        /// the marks' path from <paramref name="element"/>, and grows their ancestors' ink to hold theirs. Every element whose
        /// style changed is marked (StyleEngine), as is what changes a select's list or a field's caret.
        /// </summary>
        private void Reclassify(Element element)
        {
            NodeFlags flags = element.Flags;
            if ((flags & NodeFlags.PaintDirty) != 0)
                ReclassifyBoxesOf(element);
            if ((flags & NodeFlags.ChildPaintDirty) == 0)
                return;
            for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
            {
                if ((child.Flags & (NodeFlags.PaintDirty | NodeFlags.ChildPaintDirty)) != 0)
                    Reclassify(child);
            }
        }

        private void ReclassifyBoxesOf(Element element)
        {
            // An inline element has no box of its own to look up: its boxes are inside its nearest ancestor's.
            LayoutBox from = layout.BoxFor(element);
            for (Element a = element.Parent as Element; from == null && a != null; a = a.Parent as Element)
                from = layout.BoxFor(a);
            ReclassifyIn(from ?? layout.Root, element);
        }

        private void ReclassifyIn(LayoutBox box, Element element)
        {
            if (box.Element == element)
            {
                byte held = (byte)(box.PaintFlags & HoldsLayers);
                ClassifyOwn(box);
                box.PaintFlags |= held;
                Ink ink = InkOf(box).Union(OwnInk(box, default));
                if (DecorationLines(box.Style) != 0)
                {
                    // Its lines are drawn across its descendants' text, whose ink was classified without them.
                    DecorationScope scope = Inside(box, ScopeOf(box));
                    foreach (LayoutBox child in box.Children)
                    {
                        bool layered = Layered(child);
                        if (layered)
                            box.PaintFlags |= HoldsLayers;
                        ink = ink.Union(Contribution(box, child, Classify(child, scope), layered));
                    }
                }
                SetInk(box, ink);
                for (LayoutBox child = box, parent = box.Parent; parent != null && Contribute(parent, child); child = parent, parent = parent.Parent)
                {
                }
            }
            foreach (LayoutBox child in box.Children)
            {
                if (child.Element == null || child.Element == element || child.Kind == BoxKind.Inline)
                    ReclassifyIn(child, element);
            }
        }

        /// <summary>
        /// Reads what painting needs of the box's style once, into its flags. They read only the box's own non-inherited
        /// values and its parent's display: a child taking an animated parent's inherited group whole follows it unrestyled
        /// and unmarked (Engineering-Notes.md), so whether a decoration shows (visibility, currentcolor) is read as it is painted.
        /// </summary>
        private void ClassifyOwn(LayoutBox box)
        {
            if (PerformanceDiagnostics.Enabled)
                BoxesClassified++;
            byte flags = 0;
            if (box.Element != null)
            {
                ComputedStyle style = box.Style;
                bool flexItem = IsFlexItem(box);
                if (style.Opacity.Number < 1)
                    flags |= Translucent;
                if (style.Transform.Kind == CssValueKind.Transform && box.Kind != BoxKind.Inline)
                    flags |= Transformed | StackingContext;             // CSS Transforms 1 §3: a transform makes a stacking context
                if (box.Kind != BoxKind.Inline)
                {
                    bool positioned = style.Position.Keyword != CssKeywords.Static;
                    if (positioned)
                        flags |= Positioned;
                    // CSS Positioned Layout 3 §4.1: fixed and sticky boxes make stacking contexts whatever their z-index, as in Chromium.
                    if (((positioned || flexItem) && style.ZIndex.Kind == CssValueKind.Number) || (flags & Translucent) != 0
                        || style.Position.Keyword is CssKeywords.Fixed or CssKeywords.Sticky)
                        flags |= StackingContext;
                    if (box.OverflowX != CssKeywords.Visible)
                        flags |= Clipping;
                }
                if (box.Kind == BoxKind.InlineBlock || flexItem || Layout.FloatContext.IsFloat(box))
                    flags |= Atomic;                                // a float paints as an atomic box does (CSS 2.2 Appendix E, step 5)
                if (MayShow(style.BackgroundColor) || HasImages(style)
                    || style.BoxShadow.Kind == CssValueKind.Shadow
                    || style.BorderTopWidth.Number + style.BorderRightWidth.Number + style.BorderBottomWidth.Number + style.BorderLeftWidth.Number > 0
                    || Themed(box))
                    flags |= Decorated;
                if (box.Control == ControlKind.TextField && box.Element.Control is { } field)
                    Reveal(box, field, LayoutUnits.DeviceLine(1, layout.DeviceScale));
            }
            else if (box.Kind == BoxKind.InlineBlock || IsFlexItem(box))
                flags |= Atomic;
            box.PaintFlags = flags;

            static bool MayShow(CompactValue color) => color.IsKeyword(CssKeywords.Currentcolor) || (color.Kind == CssValueKind.Color && Alpha(color.Rgba) != 0);
        }

        private static bool IsFlexItem(LayoutBox box) => box.Parent?.Element != null && box.Parent.Style.MakesItems;

        // ---- ink: what a box can paint, for culling ----

        /// <summary>Bounds in layout units. Sentinels far past any page, so they survive offsets: nothing, and what is not bounded here.</summary>
        private readonly record struct Ink(int Left, int Top, int Right, int Bottom)
        {
            public const int Far = 1 << 29;
            public static readonly Ink Empty = new Ink(Far, Far, -Far, -Far);
            public static readonly Ink Unbounded = new Ink(-Far, -Far, Far, Far);

            public bool IsEmpty => Left > Right;
            public bool IsUnbounded => this == Unbounded;

            public Ink Union(Ink other)
                => IsUnbounded || other.IsUnbounded ? Unbounded : other.IsEmpty ? this : IsEmpty ? other
                    : new Ink(Math.Min(Left, other.Left), Math.Min(Top, other.Top), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));

            public Ink Offset(int x, int y) => IsEmpty || IsUnbounded ? this : new Ink(Left + x, Top + y, Right + x, Bottom + y);

            public static Ink Of(LayoutRect r, int outset = 0) => new Ink(r.X - outset, r.Y - outset, r.X + r.Width + outset, r.Y + r.Height + outset);
        }

        private static Ink InkOf(LayoutBox box) => new Ink(box.InkLeft, box.InkTop, box.InkRight, box.InkBottom);

        private static void SetInk(LayoutBox box, Ink ink) => (box.InkLeft, box.InkTop, box.InkRight, box.InkBottom) = (ink.Left, ink.Top, ink.Right, ink.Bottom);

        /// <summary>
        /// What the box paints itself: its border box with its outer shadows and outline; an inline box's pieces with theirs;
        /// a text run's fragments with the decoration lines <paramref name="scope"/> draws across them. Unbounded through a
        /// transform, and for an open select, whose list goes over the page.
        /// </summary>
        private Ink OwnInk(LayoutBox box, DecorationScope scope)
        {
            if ((box.PaintFlags & Transformed) != 0 || (box.Control == ControlKind.Select && box.Element.Control is { Open: true }))
                return Ink.Unbounded;
            Ink ink = Ink.Empty;
            switch (box.Kind)
            {
                case BoxKind.Text:
                    (int above, int below) = Reach(scope);
                    foreach (TextFragment fragment in box.Fragments)
                        ink = ink.Union(Ink.Of(DecoratedRect(fragment, above, below)));
                    return ink;
                case BoxKind.Inline:
                    int pieceReach = PieceReach(box);
                    foreach (LayoutRect piece in box.Pieces)
                        ink = ink.Union(Ink.Of(piece, pieceReach));
                    return ink;
            }
            ink = Ink.Of(new LayoutRect(0, 0, box.Width, box.Height), box.Element != null ? Reach(box.Style) : 0);
            foreach (TextFragment ellipsis in box.Ellipses)
                ink = ink.Union(Ink.Of(ellipsis.Rect));
            return ink;
        }

        /// <summary>How far a box's outer shadows and outline can reach past its border box, in layout units.</summary>
        private static int Reach(ComputedStyle style)
        {
            float reach = 0;
            if (style.BoxShadow.Kind == CssValueKind.Shadow && style.BoxShadow.Data is ShadowList shadows)
            {
                // Shadows(): the shape moved and spread, blurred 3σ + 1 px further (σ half the blur), rounded out.
                foreach (BoxShadow shadow in shadows.Shadows)
                {
                    if (!shadow.Inset)
                        reach = Math.Max(reach, Math.Max(Math.Abs(shadow.OffsetX.Number), Math.Abs(shadow.OffsetY.Number)) + Math.Max(0, shadow.Spread.Number) + 1.5f * Math.Max(0, shadow.Blur.Number) + 2);
                }
            }
            if (style.OutlineStyle.Keyword != CssKeywords.None)
                reach = Math.Max(reach, style.OutlineWidth.Number + style.OutlineOffset.Number);
            return (int)MathF.Ceiling(reach) * LayoutUnits.PerPixel;
        }

        /// <summary>How far an inline box paints past each of its pieces: a marker's bullet sits by the font's ascent, not the piece's height.</summary>
        private static int PieceReach(LayoutBox box)
            => box.Generated == PseudoElement.Marker ? Math.Max(Reach(box.Style), (int)MathF.Ceiling(2 * box.Style.FontSize) * LayoutUnits.PerPixel) : Reach(box.Style);

        /// <summary>Whether the box is a layer or holds one: what its stacking context collects from inside its parent.</summary>
        private static bool Layered(LayoutBox box) => (box.PaintFlags & (Positioned | StackingContext | HoldsLayers)) != 0;

        /// <summary>What <paramref name="child"/>, of ink <paramref name="ink"/>, can paint, where its parent paints it from.</summary>
        private static Ink Contribution(LayoutBox parent, LayoutBox child, Ink ink, bool layered)
        {
            if (Clips(parent))
                return layered ? Ink.Unbounded : Ink.Empty;                 // inside the clip, moved by the scroll offset; an absolute box may escape both
            if (parent.Control == ControlKind.TextField)
                return Ink.Unbounded;                                        // moved by the field's scroll
            if (child.Kind is BoxKind.Inline or BoxKind.Text)
                return ink;                                                  // placed from its container, as the parent is
            if (IsPositioned(child) && child.Style.Position.Keyword is CssKeywords.Fixed or CssKeywords.Sticky)
                return Ink.Unbounded;                                        // placed by the viewport, or by its scroller's offset
            return ink.Offset(child.X + child.RelativeX, child.Y + child.RelativeY);
        }

        /// <summary>Adds what <paramref name="child"/> can paint to its parent's ink, and its layers to the parent's flag; whether either grew.</summary>
        private static bool Contribute(LayoutBox parent, LayoutBox child)
        {
            bool layered = Layered(child);
            byte flags = layered ? (byte)(parent.PaintFlags | HoldsLayers) : parent.PaintFlags;
            Ink before = InkOf(parent), after = before.Union(Contribution(parent, child, InkOf(child), layered));
            if (flags == parent.PaintFlags && after == before)
                return false;
            parent.PaintFlags = flags;
            SetInk(parent, after);
            return true;
        }

        // ---- culling ----

        /// <summary>
        /// Where what is painted now can show, in layout units in the painter's coordinates: the viewport within the overflow
        /// clips pushed since the innermost transform, as the renderer clips (its commands' rectangles are tested the same way).
        /// </summary>
        private readonly record struct Cull(int Left, int Top, int Right, int Bottom)
        {
            public static readonly Cull Everything = new Cull(-(1 << 30), -(1 << 30), 1 << 30, 1 << 30);

            // A pixel of slack: painting snaps edges to pixels, which moves them by up to half of one.
            public bool Shows(int left, int top, int right, int bottom)
                => right > Left - LayoutUnits.PerPixel && left < Right + LayoutUnits.PerPixel && bottom > Top - LayoutUnits.PerPixel && top < Bottom + LayoutUnits.PerPixel;

            public bool Shows(LayoutRect r, int x, int y) => Shows(x + r.X, y + r.Y, x + r.X + r.Width, y + r.Y + r.Height);
        }

        private Cull _cull = Cull.Everything;
        private readonly List<Cull> _culls = new List<Cull>();

        /// <summary>Whether anything <paramref name="box"/> paints, from (<paramref name="x"/>, <paramref name="y"/>), can show.</summary>
        private bool Shows(LayoutBox box, int x, int y) => _cull.Shows(x + box.InkLeft, y + box.InkTop, x + box.InkRight, y + box.InkBottom);

        /// <summary>Where <paramref name="box"/>'s content goes, the box being at (<paramref name="x"/>, <paramref name="y"/>): moved back by its scroll offset.</summary>
        private (int X, int Y) Content(LayoutBox box, int x, int y)
        {
            if (box.Control == ControlKind.TextField && box.Element.Control is { } field)
                return (x - field.ScrollX * LayoutUnits.PerPixel, y);
            if (scroll == null || box.Element == null || box == layout.Root || (box.PaintFlags & Clipping) == 0)
                return (x, y);
            (int sx, int sy) = scroll.Offset(box.Element);
            return (x - sx * LayoutUnits.PerPixel, y - sy * LayoutUnits.PerPixel);
        }

        private static int? ZIndex(LayoutBox box)
        {
            CompactValue z = box.Style.ZIndex;
            return z.Kind == CssValueKind.Number ? (int)z.Number : null;
        }

        private static float Opacity(LayoutBox box) => (box.PaintFlags & Translucent) != 0 ? box.Style.Opacity.Number : 1;

        private static bool IsPositioned(LayoutBox box) => (box.PaintFlags & Positioned) != 0;

        private static bool IsStackingContext(LayoutBox box) => (box.PaintFlags & StackingContext) != 0;

        /// <summary>A box painted out of flow by the stacking context it belongs to.</summary>
        private static bool IsLayer(LayoutBox box) => (box.PaintFlags & (Positioned | StackingContext)) != 0;

        /// <summary>A box painted atomically in its parent's foreground, as an inline-block is (flex items are, by CSS Flexbox §4.3).</summary>
        private static bool IsAtomic(LayoutBox box) => (box.PaintFlags & Atomic) != 0;

        /// <param name="inFlow">Painted where it is in the tree (an atomic box), under its parent's decorations; else (a layer, the root) they are found from its ancestors.</param>
        private void PaintContext(LayoutBox box, int x, int y, int partition, bool stackingContext, bool inFlow = false)
        {
            int decorationsFrom = _decorationsFrom, decorations = _decorations.Count;
            if (!inFlow || StopsDecorations(box))
            {
                _decorationsFrom = decorations;
                if (!inFlow)
                    PushPropagated(box);
            }
            PushOwn(box);
            if (stackingContext)
                partition = _list.BeginPartition(box.Element, partition);
            bool transformed = (box.PaintFlags & Transformed) != 0;
            if (transformed)
            {
                var border = PixelRect.Snap(x, y, box.Width, box.Height);
                Affine own = Own(box.Style.Groups[TransformGroup], border.X, border.Y, border.Width, border.Height);
                int entry = _transformSources.Count;
                _boxPaintedTwice |= (uint)box.TransformEntry < (uint)entry && _transformSources[box.TransformEntry].Box == box;
                box.TransformEntry = entry;
                _transformSources.Add(new TransformSource { Parent = _openTransforms.Count > 0 ? _openTransforms[^1] : -1, Own = own, Border = border, Box = box,
                    Element = box.Generated == PseudoElement.None ? box.Element : null,
                });
                _openTransforms.Add(entry);
                _list.PushTransform(_list.CurrentTransform.Then(own));
                _culls.Add(_cull);
                _cull = Cull.Everything;        // in the transform's coordinates: only the clips pushed inside it are known there
            }
            float opacity = Opacity(box);
            if (opacity < 1)
                _list.PushLayer(opacity);

            int outlines = _outlines.Count, thumbs = _thumbs.Count;
            int first = _layers.Count;
            (int contentX, int contentY) = Content(box, x, y);
            // A positioned box with z-index auto and an atomic box paint as if they made a stacking context, but their layers
            // belong to the one they are in (CSS 2.2 Appendix E, steps 8 and 5), which collected them.
            if (stackingContext || box == layout.Root)
                CollectLayers(box, contentX, contentY, contentX, contentY, first);
            int count = _layers.Count - first;
            SortByZ(first, count);

            Decorate(box, x, y);
            for (int i = first; i < first + count; i++)
            {
                if (_layers[i].Z < 0)
                    PaintLayer(_layers[i], box, partition);
            }
            bool clipped = PushOverflowClip(box, x, y);
            PaintBlockBackgrounds(box, contentX, contentY);
            PaintForeground(box, contentX, contentY);
            if (clipped)
                PopOverflowClip();
            for (int i = first; i < first + count; i++)
            {
                if (_layers[i].Z >= 0)
                    PaintLayer(_layers[i], box, partition);
            }
            _layers.RemoveRange(first, count);
            if (stackingContext || box == layout.Root)
            {
                PaintOutlines(outlines);
                PaintThumbs(thumbs);
            }

            if (opacity < 1)
                _list.PopLayer();
            if (transformed)
            {
                _openTransforms.RemoveAt(_openTransforms.Count - 1);
                _list.PopTransform();
                _cull = _culls[^1];
                _culls.RemoveAt(_culls.Count - 1);
            }
            if (stackingContext)
                _list.EndPartition(partition);
            _decorations.RemoveRange(decorations, _decorations.Count - decorations);
            _decorationsFrom = decorationsFrom;
        }

        /// <summary>
        /// The descendants the context paints as layers: positioned boxes and stacking contexts, not looking inside the
        /// stacking contexts; inside positioned boxes with z-index auto and atomic boxes, whose layers are the context's too.
        /// Z orders them by z-index (auto as 0), then tree order.
        /// </summary>
        private void CollectLayers(LayoutBox box, int x, int y, int containerX, int containerY, int first)
        {
            if ((box.PaintFlags & HoldsLayers) == 0)
                return;
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind is BoxKind.Inline or BoxKind.Text)
                {
                    // Inline boxes have no position of their own: what is inside them is placed relative to the container.
                    CollectLayers(child, containerX, containerY, containerX, containerY, first);
                    continue;
                }
                int cx = (box.Kind == BoxKind.Inline ? containerX : x) + child.X + child.RelativeX;
                int cy = (box.Kind == BoxKind.Inline ? containerY : y) + child.Y + child.RelativeY;
                if (IsLayer(child))
                {
                    (int stickyX, int stickyY) = Sticky(child);
                    (cx, cy) = (cx + stickyX, cy + stickyY);
                    if (scroll != null && child.Style.Position.Keyword == CssKeywords.Fixed)
                    {
                        // Fixed boxes stay where layout put them in the viewport, whatever scrolls around them.
                        (cx, cy) = PlacedInViewport(child);
                    }
                    int z = Math.Clamp(ZIndex(child) ?? 0, -(1 << 15), (1 << 15) - 1);
                    _layers.Add(new Layer(child, cx, cy, z * (1 << 16) + _layers.Count - first));
                    if (IsStackingContext(child))
                        continue;
                }
                (int contentX, int contentY) = Content(child, cx, cy);
                CollectLayers(child, contentX, contentY, contentX, contentY, first);
            }
        }

        /// <summary>A fixed box's border-box origin as layout placed it in the viewport: its element's box, or a pseudo-element's own, which is not its element's.</summary>
        private (int X, int Y) PlacedInViewport(LayoutBox box)
        {
            if (box.Generated != PseudoElement.None)
                return PositionedLayout.PageOrigin(box);
            LayoutRect placed = layout.BoxOf(box.Element);
            return (placed.X, placed.Y);
        }

        /// <summary>How far a sticky box moves from where flow put it, with its scroller as scrolled now (LayoutEngine.StickyOffset); nothing for any other box.</summary>
        private (int X, int Y) Sticky(LayoutBox box)
            => box.Element == null || box.Generated != PseudoElement.None || box.Style.Position.Keyword != CssKeywords.Sticky ? default
                : layout.StickyOffset(box, scroll);

        /// <summary>Paints a layer inside the overflow clips that apply to it between it and its stacking context.</summary>
        private void PaintLayer(Layer layer, LayoutBox context, int partition)
        {
            if (!Shows(layer.Box, layer.X, layer.Y))
                return;
            int first = _clips.Count;
            int position = layer.Box.Style.Position.Keyword;
            if (position != CssKeywords.Fixed)
            {
                // An absolute box escapes the clips of the boxes outside its containing block (the nearest positioned ancestor).
                bool contained = position != CssKeywords.Absolute;
                // (x, y): where the parent's content goes; each ancestor's own position is that moved by its scroll offset.
                (int stickyX, int stickyY) = Sticky(layer.Box);
                int x = layer.X - layer.Box.X - layer.Box.RelativeX - stickyX, y = layer.Y - layer.Box.Y - layer.Box.RelativeY - stickyY;
                for (LayoutBox a = layer.Box.Parent; a != null; a = a.Parent)
                {
                    if (a.Kind == BoxKind.Inline)
                        continue;
                    (int contentX, int contentY) = Content(a, 0, 0);
                    int ax = x - contentX, ay = y - contentY;
                    contained |= IsPositioned(a);
                    if (contained && Clips(a))
                        _clips.Add((a, ax, ay));
                    if (a == context)
                        break;
                    x = ax - a.X - a.RelativeX;
                    y = ay - a.Y - a.RelativeY;
                }
            }
            int count = _clips.Count - first;
            for (int i = _clips.Count - 1; i >= first; i--)
                PushOverflowClip(_clips[i].Box, _clips[i].X, _clips[i].Y);
            _clips.RemoveRange(first, count);
            PaintContext(layer.Box, layer.X, layer.Y, partition, IsStackingContext(layer.Box));
            for (int i = 0; i < count; i++)
                PopOverflowClip();
        }

        // ---- flow phases ----

        /// <summary>Step 4: the backgrounds and borders of the in-flow, non-atomic block descendants, in tree order.</summary>
        private void PaintBlockBackgrounds(LayoutBox box, int x, int y)
        {
            if (box.Kind == BoxKind.InlineContainer || box.InlineContent)
                return;
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind is BoxKind.Inline or BoxKind.Text || IsLayer(child) || IsAtomic(child))
                    continue;
                int cx = x + child.X + child.RelativeX, cy = y + child.Y + child.RelativeY;
                if (!Shows(child, cx, cy))
                    continue;
                Decorate(child, cx, cy);
                bool clipped = PushOverflowClip(child, cx, cy);
                (int contentX, int contentY) = Content(child, cx, cy);
                PaintBlockBackgrounds(child, contentX, contentY);
                if (clipped)
                    PopOverflowClip();
            }
            if (box.Grid is { Collapsed: true })
                PaintCollapsedBorders(box, x, y);
        }

        /// <summary>Step 7: inline content, with atomic boxes painted whole where they occur.</summary>
        private void PaintForeground(LayoutBox box, int x, int y)
        {
            if (box.ShowsDocument)
            {
                if (Visible(box.Style))
                    Frame(box, x, y);
                return;
            }
            if (box.Replaced)
            {
                // The image fills the content box (object-fit: fill).
                if (box.ImageId >= 0 && Visible(box.Style))
                    Image(box, PixelRect.Snap(x + box.ContentLeft, y + box.ContentTop, box.ContentWidth, box.ContentHeight));
                return;
            }
            if (box.Kind == BoxKind.InlineContainer || box.InlineContent)
            {
                ComputedStyle lineStyle = _lineStyle;
                _lineStyle = box.Style;
                PaintInlineContent(box, x, y);
                _lineStyle = lineStyle;
                if (box.HasEllipses && Visible(box.Style))
                {
                    foreach (TextFragment ellipsis in box.Ellipses)
                    {
                        if (_cull.Shows(ellipsis.Rect, x, y))
                            PaintText(box.Style, ellipsis, x, y);
                    }
                }
                return;
            }
            foreach (LayoutBox child in box.Children)
            {
                if (IsLayer(child))
                    continue;
                int cx = x + child.X + child.RelativeX, cy = y + child.Y + child.RelativeY;
                if (!Shows(child, cx, cy))
                    continue;
                if (IsAtomic(child))
                {
                    PaintAtomic(child, cx, cy);
                    continue;
                }
                bool clipped = PushOverflowClip(child, cx, cy);
                (int contentX, int contentY) = Content(child, cx, cy);
                int decorations = _decorations.Count;
                PushOwn(child);
                PaintForeground(child, contentX, contentY);
                _decorations.RemoveRange(decorations, _decorations.Count - decorations);
                if (clipped)
                    PopOverflowClip();
            }
        }

        private void PaintAtomic(LayoutBox box, int x, int y) => PaintContext(box, x, y, partition: -1, stackingContext: false, inFlow: true);

        /// <summary>Inline content in tree order: each inline box's pieces, then what is inside it (in a layer when translucent); text; atomic inlines whole.</summary>
        private void PaintInlineContent(LayoutBox parent, int x, int y)
        {
            foreach (LayoutBox child in parent.Children)
            {
                switch (child.Kind)
                {
                    case BoxKind.Text:
                        if (Visible(child.Style))
                        {
                            bool hittable = Hittable(child.Style);
                            FormControl editing = parent.Control is ControlKind.TextField or ControlKind.TextArea
                                && parent.Element.Control is { } control && (parent.Element.State & ElementState.Focus) != 0 ? control : null;
                            int caret = editing != null && editing.CaretVisible ? CaretFragment(child.Fragments, editing.ToShown(editing.Focus)) : -1;
                            bool decorated = _decorations.Count > _decorationsFrom;
                            (int above, int below) = decorated ? PaintedReach() : default;
                            for (int f = 0; f < child.Fragments.Length; f++)
                            {
                                TextFragment fragment = child.Fragments[f];
                                if (fragment.Hidden || !_cull.Shows(decorated ? DecoratedRect(fragment, above, below) : fragment.Rect, x, y))
                                    continue;
                                if (editing is { HasSelection: true } && !child.Placeholder)
                                    Highlight(fragment, editing.ToShown(editing.SelectionStart), editing.ToShown(editing.SelectionEnd), x, y);
                                else if (Selection != null && editing == null && Selection.TryRange(child.Text, out int selectedFrom, out int selectedTo))
                                    HighlightSelected(child, fragment, selectedFrom, selectedTo, x, y);
                                // Underlines and overlines go under the glyphs, line-throughs over them (CSS Text Decoration 3 §2.2).
                                if (decorated)
                                    DecorateText(fragment, x, y, CssValueParser.Underline | CssValueParser.Overline);
                                PaintText(child.Style, fragment, x, y, child.Placeholder);
                                if (decorated)
                                    DecorateText(fragment, x, y, CssValueParser.LineThrough);
                                if (f == caret)
                                {
                                    // The caret: a CSS pixel wide, the line's height, in the text's colour (no caret-color yet).
                                    int at = Round(LayoutUnits.ToPixels(x + CaretX(fragment, child.Placeholder ? fragment.Start : editing.ToShown(editing.Focus))));
                                    PixelRect line = PixelRect.Snap(x + fragment.Rect.X, y + fragment.Rect.Y, fragment.Rect.Width, fragment.Rect.Height);
                                    _list.FillRect(new PixelRect(at, line.Y, LayoutUnits.DeviceLine(1, layout.DeviceScale), line.Height), default, ColorOf(child.Style, child.Style.Color));
                                }
                                if (hittable)
                                {
                                    int regions = _list.HitRegions.Count;
                                    _list.AddHitRegion(PixelRect.Snap(x + fragment.Rect.X, y + fragment.Rect.Y, fragment.Rect.Width, fragment.Rect.Height), child.Text.Parent as Element, HitPart.Text);
                                    if (_list.HitRegions.Count > regions && parent.Control == ControlKind.None)
                                        _textHits.Add(new TextHit(regions, child, f, x, y));
                                }
                            }
                        }
                        break;
                    case BoxKind.Inline:
                    {
                        if (!Shows(child, x, y))
                            break;
                        float opacity = Opacity(child);
                        if (opacity < 1)
                            _list.PushLayer(opacity);
                        bool hittable = Hittable(child.Style);
                        int outset = PieceReach(child);
                        bool rounded = hittable && Rounded(child.Style);
                        ReadOnlySpan<LayoutRect> pieces = child.Pieces;
                        int stitched = 0, before = 0;
                        foreach (LayoutRect piece in pieces)
                            stitched += piece.Width;
                        for (int p = 0; p < pieces.Length; before += pieces[p].Width, p++)
                        {
                            LayoutRect rect = pieces[p];
                            if (!_cull.Shows(x + rect.X - outset, y + rect.Y - outset, x + rect.X + rect.Width + outset, y + rect.Y + rect.Height + outset))
                                continue;
                            Edges edges = PieceEdges(p, pieces.Length);
                            if (hittable)
                            {
                                PixelRect border = PixelRect.Snap(x + rect.X, y + rect.Y, rect.Width, rect.Height);
                                _list.AddHitRegion(border, child.Element, HitPart.Box, rounded ? Radii(child.Style, border.Width, border.Height, edges) : default);
                            }
                            Outline(child.Style, PixelRect.Snap(x + rect.X, y + rect.Y, rect.Width, rect.Height));
                            if ((child.PaintFlags & Decorated) != 0)
                                Decorate(child, x + rect.X, y + rect.Y, rect.Width, rect.Height, background: true, edges, before, stitched);
                            if (child.Generated == PseudoElement.Marker && BoxTreeBuilder.IsBullet(child.Style.ListStyleType.Keyword) && Visible(child.Style))
                                Bullet(child.Style, PixelRect.Snap(x + rect.X, y + rect.Y, rect.Width, rect.Height));
                        }
                        int decorationsFrom = _decorationsFrom, decorations = _decorations.Count;
                        if (StopsDecorations(child))
                            _decorationsFrom = decorations;
                        PushOwn(child);
                        PaintInlineContent(child, x, y);
                        _decorations.RemoveRange(decorations, _decorations.Count - decorations);
                        _decorationsFrom = decorationsFrom;
                        if (opacity < 1)
                            _list.PopLayer();
                        break;
                    }
                    default:
                        int cx = x + child.X + child.RelativeX, cy = y + child.Y + child.RelativeY;
                        if (!IsLayer(child) && !child.HiddenByEllipsis && Shows(child, cx, cy))
                            PaintAtomic(child, cx, cy);
                        break;
                }
            }
        }

        /// <summary>The colour of a control's placeholder (Chromium's <c>::placeholder</c>).</summary>
        private const uint PlaceholderColor = 0x757575FF;

        private void PaintText(ComputedStyle style, TextFragment fragment, int containerX, int containerY, bool placeholder = false, uint? color = null)
        {
            if (fragment.Glyphs.Count == 0)
                return;
            int left = containerX + fragment.Rect.X;
            float baseline = LayoutUnits.ToPixels(containerY + fragment.Rect.Y + fragment.Ascent);
            float pen = LayoutUnits.ToPixels(left);
            List<PlacedGlyph> placed = _list.Glyphs;
            int first = placed.Count;
            ReadOnlySpan<TextGlyph> glyphs = fragment.Glyphs;
            CollectionsMarshal.SetCount(placed, first + glyphs.Length);
            Span<PlacedGlyph> target = CollectionsMarshal.AsSpan(placed).Slice(first);
            for (int i = 0; i < glyphs.Length; i++)
            {
                target[i] = new PlacedGlyph(glyphs[i].Glyph, pen, baseline);
                pen += glyphs[i].Advance;
            }
            uint paint = color ?? (placeholder ? PlaceholderColor : ColorOf(style, style.Color));
            _list.DrawGlyphs(PixelRect.Snap(left, containerY + fragment.Rect.Y, fragment.Rect.Width, fragment.Rect.Height),
                new GlyphRun(fragment.Font, fragment.Size, paint, first, fragment.Glyphs.Count));
        }

        // ---- text decoration (CSS Text Decoration 3 §2) ----

        /// <summary>
        /// Where a font's decoration lines go, in whole pixels from the baseline (down positive), as Chromium places them for
        /// <c>text-decoration-thickness</c> and <c>text-underline-offset</c> auto: a tenth of the font size thick (at least
        /// 1 px, truncated); an underline half that below the baseline (at least 1 px); an overline on the ascent; a
        /// line-through centred a third of the ascent above the baseline. Of the font, only the ascent counts (Engineering-Notes.md).
        /// </summary>
        private readonly record struct DecorationMetrics(int Thickness, int Underline, int Overline, int LineThrough)
        {
            public int Above => -Overline;
            public int Below => Underline + Thickness;
        }

        private DecorationMetrics MetricsFor(ComputedStyle style)
        {
            float ascent = layout.Text.Metrics(layout.Inline.FontOf(style), style.FontSize).Ascent;
            float thickness = Math.Max(1, style.FontSize / 10);
            int whole = (int)thickness;
            return new DecorationMetrics(whole, Math.Max(1, (int)MathF.Ceiling(thickness / 2)), -(int)ascent - whole, Round(-ascent / 3 - thickness / 2));
        }

        /// <summary>
        /// A decoration in force for the text being painted: its lines and colour, as the element that set it computes them.
        /// One an inline box set is drawn by its font (<see cref="Metrics"/>); one a block set, by each line's block's
        /// (<see cref="_lineStyle"/>), as Chromium's decorating boxes are.
        /// </summary>
        private readonly record struct Decoration(int Lines, uint Color, bool ByLine, DecorationMetrics Metrics);

        // The decorations in force are [_decorationsFrom, Count), outermost first; a stop starts a range past them.
        private readonly List<Decoration> _decorations = new List<Decoration>();
        private int _decorationsFrom;

        // The block whose lines are being painted, and its metrics once asked for in this paint.
        private ComputedStyle _lineStyle, _lineMetricsOf;
        private DecorationMetrics _lineMetrics;

        private DecorationMetrics LineMetrics(ComputedStyle line)
        {
            if (line != _lineMetricsOf)
                (_lineMetrics, _lineMetricsOf) = (MetricsFor(line), line);
            return _lineMetrics;
        }

        private DecorationMetrics Metrics(Decoration decoration) => decoration.ByLine ? LineMetrics(_lineStyle) : decoration.Metrics;

        private static int DecorationLines(ComputedStyle style)
            => style.TextDecorationLine.Kind == CssValueKind.Number ? (int)style.TextDecorationLine.Number : 0;

        /// <summary>
        /// Whether a box keeps its ancestors' decorations out (CSS Text Decoration 3 §2.1): an atomic inline (not a flex item,
        /// which is blockified), a box out of flow, and an outside list marker (as Chromium has it). Its own still apply inside it.
        /// </summary>
        private static bool StopsDecorations(LayoutBox box)
            => box.Kind == BoxKind.InlineBlock ? !IsFlexItem(box)
                : box.Generated == PseudoElement.Marker ? box.Style.ListStylePosition.Keyword == CssKeywords.Outside
                : box.Element != null && box.Style.Position.Keyword is CssKeywords.Absolute or CssKeywords.Fixed;

        /// <summary>Puts the box's own decoration, if it sets one, in force.</summary>
        private void PushOwn(LayoutBox box)
        {
            if (box.Element == null)
                return;
            int lines = DecorationLines(box.Style);
            if (lines == 0)
                return;
            bool byLine = box.Kind != BoxKind.Inline;
            _decorations.Add(new Decoration(lines, ColorOf(box.Style, box.Style.TextDecorationColor), byLine, byLine ? default : MetricsFor(box.Style)));
        }

        /// <summary>Puts the decorations <paramref name="box"/>'s ancestors propagate to it in force, outermost first: for a box painted away from its place in the tree.</summary>
        private void PushPropagated(LayoutBox box)
        {
            int first = _decorations.Count;
            for (LayoutBox inner = box, a = box.Parent; a != null && !StopsDecorations(inner); inner = a, a = a.Parent)
                PushOwn(a);
            CollectionsMarshal.AsSpan(_decorations).Slice(first).Reverse();
        }

        /// <summary>The lines among <paramref name="lines"/> of the decorations in force, across a fragment, each in its decoration's colour.</summary>
        private void DecorateText(TextFragment fragment, int containerX, int containerY, int lines)
        {
            if (fragment.Glyphs.Count == 0)
                return;
            int left = LayoutUnits.Snap(containerX + fragment.Rect.X), right = LayoutUnits.Snap(containerX + fragment.Rect.X + fragment.Rect.Width);
            if (right <= left)
                return;
            int baseline = Round(LayoutUnits.ToPixels(containerY + fragment.Rect.Y + fragment.Ascent));
            for (int i = _decorationsFrom; i < _decorations.Count; i++)
            {
                Decoration decoration = _decorations[i];
                int drawn = decoration.Lines & lines;
                if (drawn == 0 || Alpha(decoration.Color) == 0)
                    continue;
                DecorationMetrics metrics = Metrics(decoration);
                if ((drawn & CssValueParser.Underline) != 0)
                    _list.FillRect(new PixelRect(left, baseline + metrics.Underline, right - left, metrics.Thickness), default, decoration.Color);
                if ((drawn & CssValueParser.Overline) != 0)
                    _list.FillRect(new PixelRect(left, baseline + metrics.Overline, right - left, metrics.Thickness), default, decoration.Color);
                if ((drawn & CssValueParser.LineThrough) != 0)
                    _list.FillRect(new PixelRect(left, baseline + metrics.LineThrough, right - left, metrics.Thickness), default, decoration.Color);
            }
        }

        /// <summary>How far the lines of the decorations in force reach above and below a baseline, in pixels.</summary>
        private (int Above, int Below) PaintedReach()
        {
            int above = 0, below = 0;
            for (int i = _decorationsFrom; i < _decorations.Count; i++)
            {
                DecorationMetrics metrics = Metrics(_decorations[i]);
                (above, below) = (Math.Max(above, metrics.Above), Math.Max(below, metrics.Below));
            }
            return (above, below);
        }

        /// <summary>
        /// What classifying needs of the decorations in force for a box's text, for its ink: how far those inline boxes set
        /// reach around a baseline, in pixels; whether a block set any, and the block whose lines hold the text.
        /// </summary>
        private readonly record struct DecorationScope(int Above, int Below, bool ByLine, ComputedStyle Line);

        /// <summary>The decorations in force inside <paramref name="box"/>, those in force around it being <paramref name="outer"/>.</summary>
        private DecorationScope Inside(LayoutBox box, DecorationScope outer)
        {
            DecorationScope scope = StopsDecorations(box) ? default : outer;
            if (box.Kind == BoxKind.InlineContainer || box.InlineContent)
                scope = scope with { Line = box.Style };
            if (box.Element == null || DecorationLines(box.Style) == 0)
                return scope;
            if (box.Kind != BoxKind.Inline)
                return scope with { ByLine = true };
            DecorationMetrics metrics = MetricsFor(box.Style);
            return scope with { Above = Math.Max(scope.Above, metrics.Above), Below = Math.Max(scope.Below, metrics.Below) };
        }

        /// <summary>The decorations in force around <paramref name="box"/>, from the root down.</summary>
        private DecorationScope ScopeOf(LayoutBox box)
        {
            int first = _path.Count;
            for (LayoutBox a = box.Parent; a != null; a = a.Parent)
                _path.Add(a);
            DecorationScope scope = default;
            for (int i = _path.Count - 1; i >= first; i--)
                scope = Inside(_path[i], scope);
            _path.RemoveRange(first, _path.Count - first);
            return scope;
        }

        private readonly List<LayoutBox> _path = new List<LayoutBox>();

        private (int Above, int Below) Reach(DecorationScope scope)
        {
            if (!scope.ByLine || scope.Line == null)
                return (scope.Above, scope.Below);
            DecorationMetrics metrics = LineMetrics(scope.Line);
            return (Math.Max(scope.Above, metrics.Above), Math.Max(scope.Below, metrics.Below));
        }

        /// <summary>A fragment's rectangle grown to hold lines reaching <paramref name="above"/> and <paramref name="below"/> px around its baseline, a pixel more for its rounding.</summary>
        private static LayoutRect DecoratedRect(TextFragment fragment, int above, int below)
        {
            LayoutRect rect = fragment.Rect;
            if (above == 0 && below == 0)
                return rect;
            int baseline = rect.Y + fragment.Ascent;
            int top = Math.Min(rect.Y, baseline - (above + 1) * LayoutUnits.PerPixel), bottom = Math.Max(rect.Y + rect.Height, baseline + (below + 1) * LayoutUnits.PerPixel);
            return new LayoutRect(rect.X, top, rect.Width, bottom - top);
        }

        // ---- editing: the caret and the selection (Interaction-Plan.md §4.7) ----

        /// <summary>The colour behind selected text (Chromium's focused selection).</summary>
        private const uint SelectionColor = 0xB4D5FEFF;

        /// <summary>The document's selection outside text controls, painted behind its glyphs; null for none.</summary>
        public DocumentSelection Selection { get; set; }

        /// <summary>
        /// A text fragment outside text controls painted with a hit region: the region's index in the list, the text box, the
        /// fragment's index and its container's origin in the list, in layout units. What the pointer selects text by.
        /// </summary>
        internal readonly record struct TextHit(int Region, LayoutBox Box, int Fragment, int X, int Y);

        private readonly List<TextHit> _textHits = new List<TextHit>();

        /// <summary>The text fragments the last <see cref="Paint"/> gave hit regions, in paint order; valid until the next layout recycles the boxes.</summary>
        internal List<TextHit> TextHits => _textHits;

        /// <summary>The selected part of a document's text fragment: its data's [<paramref name="from"/>, <paramref name="to"/>), mapped to the glyphs past collapsed white space.</summary>
        private void HighlightSelected(LayoutBox box, TextFragment fragment, int from, int to, int x, int y)
        {
            from = Math.Max(from, fragment.Start);
            to = Math.Min(to, fragment.End);
            if (from >= to)
                return;
            string data = box.Text.Data;
            int whiteSpace = box.WhiteSpace;
            int start = fragment.Start + DocumentSelection.CollapsedLength(data, whiteSpace, fragment.Start, from);
            int end = fragment.Start + DocumentSelection.CollapsedLength(data, whiteSpace, fragment.Start, to);
            int left = CaretX(fragment, start), right = end >= fragment.Start + DocumentSelection.CollapsedLength(data, whiteSpace, fragment.Start, fragment.End)
                ? fragment.Rect.X + fragment.Rect.Width : CaretX(fragment, end);
            if (right > left)
                _list.FillRect(PixelRect.Snap(x + left, y + fragment.Rect.Y, right - left, fragment.Rect.Height), default, SelectionColor);
        }

        /// <summary>
        /// The horizontal extent, in layout units in the fragment's container, of <paramref name="box"/>'s text data
        /// [<paramref name="from"/>, <paramref name="to"/>) within <paramref name="fragment"/>, collapsed white space mapped
        /// to the glyphs; an empty extent at the caret's place for <paramref name="from"/> equal to <paramref name="to"/>.
        /// False when the span does not touch the fragment.
        /// </summary>
        internal static bool TextSpan(LayoutBox box, TextFragment fragment, int from, int to, out int left, out int right)
        {
            (left, right) = (0, 0);
            bool collapsed = from == to;
            from = Math.Max(from, fragment.Start);
            to = Math.Min(to, fragment.End);
            if (collapsed ? from != to : from >= to)
                return false;
            string data = box.Text.Data;
            int whiteSpace = box.WhiteSpace;
            int shown = DocumentSelection.CollapsedLength(data, whiteSpace, fragment.Start, fragment.End);
            int start = fragment.Start + DocumentSelection.CollapsedLength(data, whiteSpace, fragment.Start, from);
            int end = fragment.Start + DocumentSelection.CollapsedLength(data, whiteSpace, fragment.Start, to);
            left = start >= fragment.Start + shown ? fragment.Rect.X + fragment.Rect.Width : CaretX(fragment, start);
            right = end >= fragment.Start + shown ? fragment.Rect.X + fragment.Rect.Width : CaretX(fragment, end);
            return true;
        }

        /// <summary>The fragment the caret at <paramref name="index"/> is drawn in: the one holding it, else the last one ending there; -1 when none.</summary>
        private static int CaretFragment(ReadOnlySpan<TextFragment> fragments, int index)
        {
            int ending = -1;
            for (int i = 0; i < fragments.Length; i++)
            {
                if (index >= fragments[i].Start && index < fragments[i].End)
                    return i;
                if (index == fragments[i].End)
                    ending = i;
            }
            return fragments.Length == 0 ? -1 : ending >= 0 ? ending : index <= fragments[0].Start ? 0 : -1;
        }

        /// <summary>Where the caret before character <paramref name="index"/> of a fragment goes, in layout units in the fragment's container.</summary>
        private static int CaretX(TextFragment fragment, int index)
        {
            ReadOnlySpan<TextGlyph> glyphs = fragment.Glyphs;
            int first = glyphs.Length > 0 ? glyphs[0].Cluster : 0, target = index - fragment.Start;
            float advance = 0;
            foreach (TextGlyph glyph in glyphs)
            {
                if (glyph.Cluster - first < target)
                    advance += glyph.Advance;
            }
            return fragment.Rect.X + LayoutUnits.FromPixels(advance);
        }

        /// <summary>The selected part of a fragment, as a rectangle behind its glyphs.</summary>
        private void Highlight(TextFragment fragment, int start, int end, int x, int y)
        {
            int from = Math.Max(start, fragment.Start), to = Math.Min(end, fragment.End);
            if (from >= to)
                return;
            int left = CaretX(fragment, from), right = CaretX(fragment, to);
            _list.FillRect(PixelRect.Snap(x + left, y + fragment.Rect.Y, right - left, fragment.Rect.Height), default, SelectionColor);
        }

        /// <summary>
        /// Moves a field's text (its <see cref="FormControl.ScrollX"/>) by the least that shows the caret, after an edit or a
        /// caret move, and never further left than its end allows. The caret is <paramref name="caretWidth"/> device px wide.
        /// </summary>
        private static void Reveal(LayoutBox box, FormControl field, int caretWidth)
        {
            if (!field.RevealCaret)
                return;
            field.RevealCaret = false;
            LayoutBox text = box.Children.Length > 0 ? box.Children[0] : null;
            if (text == null || text.Kind != BoxKind.Text || text.Fragments.Length == 0 || text.Placeholder)
            {
                field.ScrollX = 0;
                return;
            }
            TextFragment fragment = text.Fragments[0];
            int caret = CaretX(fragment, field.ToShown(field.Focus)) / LayoutUnits.PerPixel, end = (fragment.Rect.X + fragment.Rect.Width) / LayoutUnits.PerPixel;
            int left = box.ContentLeft / LayoutUnits.PerPixel, right = (box.ContentLeft + box.ContentWidth) / LayoutUnits.PerPixel - caretWidth;
            int scroll = field.ScrollX;
            if (caret - scroll < left)
                scroll = caret - left;
            else if (caret - scroll > right)
                scroll = caret - right;
            scroll = Math.Min(scroll, Math.Max(0, end - right));
            field.ScrollX = Math.Max(0, scroll);
        }

        // ---- backgrounds, borders and clips ----

        private static bool Visible(ComputedStyle style) => style.Visibility.Keyword != CssKeywords.Hidden;

        /// <summary>Whether the pointer can hit what the style paints (CSS UI 4 §5.1: hidden boxes and pointer-events: none cannot).</summary>
        private static bool Hittable(ComputedStyle style) => Visible(style) && style.PointerEvents.Keyword != CssKeywords.None;

        /// <summary>The box's hit region, and its background and border where it has any.</summary>
        private void Decorate(LayoutBox box, int x, int y)
        {
            if (box.Element != null && Hittable(box.Style))
            {
                PixelRect border = PixelRect.Snap(x, y, box.Width, box.Height);
                _list.AddHitRegion(border, box.Element, HitPart.Box, Rounded(box.Style) ? Radii(box.Style, border.Width, border.Height) : default);
            }
            if (box.Element != null)
                Outline(box.Style, PixelRect.Snap(x, y, box.Width, box.Height));
            if (scroll != null && box.Element != null && (box.Element.State & ElementState.Hover) != 0 && scroll.IsScroller(box.Element))
            {
                PixelRect padding = box == layout.Root
                    ? new PixelRect(0, 0, LayoutUnits.Snap(layout.ViewportWidth), LayoutUnits.Snap(layout.ViewportHeight))
                    : PixelRect.Snap(x + box.BorderLeft, y + box.BorderTop, box.Width - box.BorderLeft - box.BorderRight, box.Height - box.BorderTop - box.BorderBottom);
                _thumbs.Add((box, padding));
            }
            if (box.TablePart != TablePart.None && DecorateTablePart(box, x, y))
                return;
            if ((box.PaintFlags & Decorated) == 0)
                return;
            bool canvas = box == layout.Root || box == _canvasSource;
            Decorate(box, x, y, box.Width, box.Height, background: !canvas);
            if (Themed(box) && Visible(box.Style))
                Toggle(box, x, y);
            if (box.Control == ControlKind.Select && Visible(box.Style))
            {
                PixelRect border = PixelRect.Snap(x, y, box.Width, box.Height);
                if (box.Style.Appearance.Keyword == CssKeywords.Auto)
                    Chevron(box, border);
                if (box.Element.Control is { Open: true })
                    _openList = (box, border);
            }
        }

        /// <summary>
        /// The vertical edges of a box that a piece of it has (CSS Fragmentation 3 §5.4, <c>box-decoration-break: slice</c>):
        /// a box broken across lines has its left edge on its first piece only and its right edge on its last.
        /// </summary>
        [Flags]
        private enum Edges { None = 0, Left = 1, Right = 2, Both = Left | Right }

        private static Edges PieceEdges(int piece, int count)
            => (piece == 0 ? Edges.Left : Edges.None) | (piece == count - 1 ? Edges.Right : Edges.None);

        /// <summary>
        /// A box's background and border over its border box (<paramref name="width"/> × <paramref name="height"/> at
        /// <paramref name="x"/>, <paramref name="y"/>: the box's, or a piece's), rounded by its radii; a piece without an
        /// edge has neither that side's border nor its corners' radii.
        /// </summary>
        /// <remarks>
        /// A piece of a broken box takes its background's placement and its shadows from the stitched box (CSS Fragmentation
        /// 3 §5.4): the pieces laid end to end, <paramref name="before"/> the widths of the pieces before this one and
        /// <paramref name="stitched"/> all of theirs, in layout units. Chromium cuts the shadows at the piece's open ends only.
        /// </remarks>
        /// <param name="borders">False for a part whose borders collapse into its table's, which paints them.</param>
        private void Decorate(LayoutBox box, int x, int y, int width, int height, bool background, Edges edges = Edges.Both, int before = 0, int stitched = 0, bool borders = true)
        {
            ComputedStyle style = box.Style;
            if (!Visible(style))
                return;
            PixelRect rect = PixelRect.Snap(x, y, width, height);
            PixelRect whole = edges == Edges.Both ? rect : PixelRect.Snap(x - before, y, stitched, height);
            CornerRadii radii = Radii(style, rect.Width, rect.Height, edges);
            var sides = new BorderSides(
                (int)style.BorderTopWidth.Number, (edges & Edges.Right) != 0 ? (int)style.BorderRightWidth.Number : 0,
                (int)style.BorderBottomWidth.Number, (edges & Edges.Left) != 0 ? (int)style.BorderLeftWidth.Number : 0,
                ColorOf(style, style.BorderTopColor), ColorOf(style, style.BorderRightColor),
                ColorOf(style, style.BorderBottomColor), ColorOf(style, style.BorderLeftColor),
                style.BorderTopStyle.Keyword, style.BorderRightStyle.Keyword,
                style.BorderBottomStyle.Keyword, style.BorderLeftStyle.Keyword);
            ShadowList shadows = style.BoxShadow.Data as ShadowList;
            if (shadows != null)
                Shadows(style, shadows, whole, rect, edges, radii, inset: false);
            if (background)
            {
                bool left = (edges & Edges.Left) != 0, right = (edges & Edges.Right) != 0;
                var placed = new BackgroundBox(edges == Edges.Both ? x : x - before, y, edges == Edges.Both ? width : stitched, height,
                    box.BorderTop, box.BorderRight, box.BorderBottom, box.BorderLeft, box.PaddingTop, box.PaddingRight, box.PaddingBottom, box.PaddingLeft);
                var painted = new BackgroundBox(x, y, width, height, box.BorderTop, right ? box.BorderRight : 0, box.BorderBottom, left ? box.BorderLeft : 0,
                    box.PaddingTop, right ? box.PaddingRight : 0, box.PaddingBottom, left ? box.PaddingLeft : 0);
                Background(style, placed, painted, radii);
            }
            if (shadows != null)
                Shadows(style, shadows, whole, rect, edges, radii, inset: true);
            if (borders && sides.Top + sides.Right + sides.Bottom + sides.Left > 0)
                _list.Border(rect, radii, sides);
        }

        /// <summary>
        /// The box's outer or inset shadows (CSS Backgrounds 3 §7.1), the last written first, so the first is on top. An outer
        /// shadow is the border box moved and grown by its spread, cut away inside the border box; an inset one is the
        /// padding box moved and shrunk, drawn inside the padding box where the shape does not reach. <paramref name="border"/>
        /// is the stitched box of a broken one, whose shadows are cut at <paramref name="piece"/>'s open ends; its radii are
        /// the piece's, as only its closed ends' corners show.
        /// </summary>
        private void Shadows(ComputedStyle style, ShadowList list, PixelRect border, PixelRect piece, Edges edges, CornerRadii radii, bool inset)
        {
            PixelRect cut = border;
            CornerRadii cutRadii = radii;
            if (inset)
            {
                int top = (int)style.BorderTopWidth.Number, right = (int)style.BorderRightWidth.Number;
                int bottom = (int)style.BorderBottomWidth.Number, left = (int)style.BorderLeftWidth.Number;
                cut = new PixelRect(border.X + left, border.Y + top, Math.Max(0, border.Width - left - right), Math.Max(0, border.Height - top - bottom));
                cutRadii = InnerRadii(radii, top, right, bottom, left);
            }
            for (int i = list.Shadows.Length - 1; i >= 0; i--)
            {
                BoxShadow shadow = list.Shadows[i];
                if (shadow.Inset != inset)
                    continue;
                uint color = ColorOf(style, shadow.Color);
                if (Alpha(color) == 0)
                    continue;
                float spread = inset ? -shadow.Spread.Number : shadow.Spread.Number, sigma = Math.Max(0, shadow.Blur.Number) / 2;
                float sx = cut.X + shadow.OffsetX.Number - spread, sy = cut.Y + shadow.OffsetY.Number - spread;
                float sw = cut.Width + 2 * spread, sh = cut.Height + 2 * spread;
                if (!inset && (sw <= 0 || sh <= 0))
                    continue;
                var shape = new CornerRadii(Spread(cutRadii.TopLeft, spread), Spread(cutRadii.TopRight, spread), Spread(cutRadii.BottomRight, spread), Spread(cutRadii.BottomLeft, spread));
                PixelRect bounds = cut;
                if (!inset)
                {
                    float reach = 3 * sigma + 1;
                    int left = (int)MathF.Floor(sx - reach), top = (int)MathF.Floor(sy - reach);
                    bounds = new PixelRect(left, top, (int)MathF.Ceiling(sx + Math.Max(0, sw) + reach) - left, (int)MathF.Ceiling(sy + Math.Max(0, sh) + reach) - top);
                }
                if (edges != Edges.Both)
                {
                    int x0 = (edges & Edges.Left) != 0 ? bounds.X : Math.Max(bounds.X, piece.X);
                    int x1 = (edges & Edges.Right) != 0 ? bounds.Right : Math.Min(bounds.Right, piece.Right);
                    if (x1 <= x0)
                        continue;
                    bounds = new PixelRect(x0, bounds.Y, x1 - x0, bounds.Height);
                }
                _list.DrawShadow(bounds, new ShadowFill(sx, sy, Math.Max(0, sw), Math.Max(0, sh), shape, sigma, color, inset, cut, cutRadii));
            }

            // A radius grows with the spread, except that one smaller than it grows less, and none stays none (§7.1.1).
            static CornerRadius Spread(CornerRadius r, float spread) => new CornerRadius(Grow(r.X, spread), Grow(r.Y, spread));

            static float Grow(float r, float spread)
            {
                if (spread <= 0)
                    return Math.Max(0, r + spread);
                if (r >= spread)
                    return r + spread;
                float ratio = r / spread - 1;
                return r + spread * (1 + ratio * ratio * ratio);
            }
        }

        /// <summary>
        /// A select's arrow, for <c>appearance: auto</c>: a small downward triangle in the text's colour, in rows of a CSS
        /// pixel, at the box's right end. Chromium draws its native arrow there; the engine's is plainer.
        /// </summary>
        private void Chevron(LayoutBox box, PixelRect border)
        {
            uint color = ColorOf(box.Style, box.Style.Color);
            float ratio = layout.DeviceScale;
            int right = border.Right - (int)box.Style.BorderRightWidth.Number - LayoutUnits.DevicePixels(6, ratio), middle = border.Y + border.Height / 2;
            for (int row = 0; row < 4; row++)
            {
                int top = LayoutUnits.DevicePixels(row - 2, ratio), left = LayoutUnits.DevicePixels(row - 7, ratio);
                _list.FillRect(new PixelRect(right + left, middle + top, LayoutUnits.DevicePixels(7 - 2 * row, ratio),
                    LayoutUnits.DevicePixels(row - 1, ratio) - top), default, color);
            }
        }

        /// <summary>The highlight of an open select's highlighted option, and its text: Chromium's list on Linux.</summary>
        private const uint ListHighlight = 0x1967D2FF, ListHighlightText = 0xFFFFFFFF, ListDisabledText = 0x6D6D6DFF;

        /// <summary>
        /// An open select's list over the page: a row per option in the select's font, below the select (above it when the
        /// viewport has no room below), as wide as the select or its widest label. Each row is a hit region for its option,
        /// painted last, so it is on top for the pointer as for the eye.
        /// </summary>
        private void PaintSelectList(LayoutBox box, PixelRect border)
        {
            FormControl control = box.Element.Control;
            ComputedStyle style = box.Style;
            int font = layout.Inline.FontOf(style);
            FontMetrics metrics = layout.Text.Metrics(font, style.FontSize);
            // Its padding, its rows' and its frame's lines are CSS px.
            float ratio = layout.DeviceScale;
            int padding = LayoutUnits.DevicePixels(4, ratio), line = LayoutUnits.DeviceLine(1, ratio), labelTop = LayoutUnits.DevicePixels(2, ratio);
            int ascent = (int)MathF.Ceiling(metrics.Ascent), rowHeight = ascent + (int)MathF.Ceiling(metrics.Descent) + 2 * labelTop;
            int widest = 0, count = 0;
            foreach (Element option in control.Options())
            {
                widest = Math.Max(widest, LayoutUnits.Snap(layout.Inline.TextWidth(style, FormControl.LabelOf(option))));
                count++;
            }
            int width = Math.Max(border.Width, widest + 2 * padding + 2 * line), height = count * rowHeight + 2 * line;
            int top = border.Bottom + height > _list.Height && border.Y - height >= 0 ? border.Y - height : border.Bottom;
            var frame = new PixelRect(border.X, top, width, height);
            _list.FillRect(frame, default, 0xFFFFFFFF);
            _list.Border(frame, default, new BorderSides(line, line, line, line, 0x767676FF, 0x767676FF, 0x767676FF, 0x767676FF,
                CssKeywords.Solid, CssKeywords.Solid, CssKeywords.Solid, CssKeywords.Solid));
            int i = 0;
            foreach (Element option in control.Options())
            {
                var row = new PixelRect(frame.X + line, frame.Y + line + i++ * rowHeight, frame.Width - 2 * line, rowHeight);
                bool highlighted = option == control.Highlight;
                if (highlighted)
                    _list.FillRect(row, default, ListHighlight);
                _shaped.Clear();
                layout.Text.Shape(font, style.FontSize, FormControl.LabelOf(option), _shaped);
                if (_rowGlyphs.Length < _shaped.Count)
                    _rowGlyphs = new TextGlyph[Math.Max(_shaped.Count, 2 * _rowGlyphs.Length)];
                _shaped.CopyTo(_rowGlyphs);
                var label = new TextFragment(new LayoutRect(LayoutUnits.FromPixels(row.X + padding), LayoutUnits.FromPixels(row.Y + labelTop), 0, LayoutUnits.FromPixels(rowHeight - 2 * labelTop)), 0, 0)
                {
                    Font = font, Size = style.FontSize, Ascent = LayoutUnits.FromPixels(ascent), Glyphs = new ArraySegment<TextGlyph>(_rowGlyphs, 0, _shaped.Count),
                };
                PaintText(style, label, 0, 0, color: highlighted ? ListHighlightText : FormControl.OptionDisabled(option) ? ListDisabledText : 0x000000FF);
                _list.AddHitRegion(row, option);
            }
        }

        /// <summary>
        /// A list item's bullet in its marker's box (Chromium's ListMarker symbol rect): a square as wide as the box, 1 px in,
        /// <c>3·(ascent − ascent·2/3)/2</c> px down from its top; a filled circle for disc, a 1 px ring for circle, a square for square.
        /// Its px are device px at every ratio, as Chromium's (21-lists@2): only the ascent is zoomed.
        /// </summary>
        private void Bullet(ComputedStyle style, PixelRect box)
        {
            int ascent = (int)MathF.Round(layout.Text.Metrics(layout.Inline.FontOf(style), style.FontSize).Ascent);
            int size = box.Width, top = 3 * (ascent - ascent * 2 / 3) / 2;
            var rect = new PixelRect(box.X + 1, box.Y + top, size, size);
            uint color = ColorOf(style, style.Color);
            var round = new CornerRadius(size / 2f, size / 2f);
            var circle = new CornerRadii(round, round, round, round);
            switch (style.ListStyleType.Keyword)
            {
                case CssKeywords.Disc:
                    _list.FillRect(rect, circle, color);
                    break;
                case CssKeywords.Circle:
                    _list.Border(rect, circle, new BorderSides(1, 1, 1, 1, color, color, color, color, CssKeywords.Solid, CssKeywords.Solid, CssKeywords.Solid, CssKeywords.Solid));
                    break;
                default:
                    _list.FillRect(rect, default, color);
                    break;
            }
        }

        /// <summary>
        /// A replaced element's image in its content box (CSS Images 3 §5.5, §5.6): sized by object-fit from its natural
        /// size (fill stretches it to the box; contain and cover scale it whole to fit or to cover; none keeps it;
        /// scale-down is the smaller of none and contain), placed by object-position, and clipped to the box.
        /// </summary>
        private void Image(LayoutBox box, PixelRect content)
        {
            int fit = box.Style.ObjectFit.Keyword;
            float naturalWidth = LayoutUnits.ToPixels(box.IntrinsicWidth), naturalHeight = LayoutUnits.ToPixels(box.IntrinsicHeight);
            if (fit == CssKeywords.Fill || naturalWidth <= 0 || naturalHeight <= 0)
            {
                DrawImage(content, box.ImageId);
                return;
            }
            float contain = Math.Min(content.Width / naturalWidth, content.Height / naturalHeight);
            float scale = fit switch
            {
                CssKeywords.Contain => contain,
                CssKeywords.Cover => Math.Max(content.Width / naturalWidth, content.Height / naturalHeight),
                CssKeywords.ScaleDown => Math.Min(1, contain),
                _ => 1,
            };
            float width = naturalWidth * scale, height = naturalHeight * scale;
            CssValue[] position = ((ValueList)box.Style.ObjectPosition.Data).Items;
            float left = content.X + Pixels(position[0].Kind, position[0].Number, position[0].Percent, content.Width - width);
            float top = content.Y + Pixels(position[1].Kind, position[1].Number, position[1].Percent, content.Height - height);
            var image = new PixelRect((int)MathF.Round(left), (int)MathF.Round(top), (int)MathF.Round(left + width) - (int)MathF.Round(left), (int)MathF.Round(top + height) - (int)MathF.Round(top));
            bool clips = image.X < content.X || image.Y < content.Y || image.Right > content.Right || image.Bottom > content.Bottom;
            if (clips)
                _list.PushClip(content, default);
            DrawImage(image, box.ImageId);
            if (clips)
                _list.PopClip();
        }

        private void DrawImage(PixelRect rect, int id)
        {
            layout.Images?.Drawn(id);
            _list.DrawImage(rect, id);
        }

        /// <summary>
        /// A frame element's nested document (Mirror-Plan.md N1): its place in the list, clipped to the content box, rounded
        /// by the content edge's radii (CSS Backgrounds 3 §5.3), as Chromium clips a frame. The user agent's
        /// <c>overflow: clip</c> already clips to the padding box, which is the content box without padding.
        /// </summary>
        private void Frame(LayoutBox box, int x, int y)
        {
            PixelRect border = PixelRect.Snap(x, y, box.Width, box.Height);
            PixelRect content = PixelRect.Snap(x + box.ContentLeft, y + box.ContentTop, box.ContentWidth, box.ContentHeight);
            if (content.Width <= 0 || content.Height <= 0)
                return;
            bool clipped = Clips(box) && box.PaddingTop == 0 && box.PaddingRight == 0 && box.PaddingBottom == 0 && box.PaddingLeft == 0;
            if (!clipped)
            {
                CornerRadii radii = Rounded(box.Style)
                    ? InnerRadii(Radii(box.Style, border.Width, border.Height), LayoutUnits.ToPixels(box.BorderTop + box.PaddingTop),
                        LayoutUnits.ToPixels(box.BorderRight + box.PaddingRight), LayoutUnits.ToPixels(box.BorderBottom + box.PaddingBottom),
                        LayoutUnits.ToPixels(box.BorderLeft + box.PaddingLeft))
                    : default;
                _list.PushClip(content, radii);
            }
            _list.DrawFrame(content, box.Element);
            if (!clipped)
                _list.PopClip();
        }

        /// <summary>The colour of a checked control's mark: Chromium's default accent.</summary>
        private const uint AccentColor = 0x0075FFFF;

        private static bool Themed(LayoutBox box)
            => box.Control is ControlKind.Checkbox or ControlKind.Radio && box.Style.Appearance.Keyword == CssKeywords.Auto;

        /// <summary>
        /// A checkbox or radio button with <c>appearance: auto</c>, drawn by the engine as Chromium draws its themed control: a
        /// square as large as the box's smaller side, centred in it however the box was sized or stretched, with a grey frame
        /// on white (a checked radio button's in the accent colour) and, when checked, the mark. The user-agent sheet gives it
        /// no CSS border or background (<c>56-stretched-controls.html</c>).
        /// </summary>
        private void Toggle(LayoutBox box, int x, int y)
        {
            PixelRect border = PixelRect.Snap(x, y, box.Width, box.Height);
            int side = Math.Min(border.Width, border.Height);
            var square = new PixelRect(border.X + (border.Width - side) / 2, border.Y + (border.Height - side) / 2, side, side);
            if (square.Width <= 0)
                return;
            float r = box.Control == ControlKind.Radio ? square.Width / 2f : square.Width * 2f / 13;     // Chromium's 2px at 13px, scaled
            var radius = new CornerRadius(r, r);
            var radii = new CornerRadii(radius, radius, radius, radius);
            int line = LayoutUnits.DeviceLine(1, layout.DeviceScale);
            bool checkedRadio = box.Control == ControlKind.Radio && (box.Element.State & ElementState.Checked) != 0;
            uint frame = checkedRadio ? AccentColor : ToggleFrame;
            _list.FillRect(square, radii, ToggleFill);
            _list.Border(square, radii, new BorderSides(line, line, line, line, frame, frame, frame, frame,
                CssKeywords.Solid, CssKeywords.Solid, CssKeywords.Solid, CssKeywords.Solid));
            if ((box.Element.State & ElementState.Checked) != 0)
                Mark(box, square);
        }

        private const uint ToggleFill = 0xFFFFFFFF, ToggleFrame = 0x767676FF;

        /// <summary>
        /// A checked checkbox's or radio button's mark: a filled square, or a dot, inside its frame. Chromium draws its native
        /// control there; the engine's is plainer by design.
        /// </summary>
        private void Mark(LayoutBox box, PixelRect border)
        {
            bool radio = box.Control == ControlKind.Radio;
            // Chromium's dot is 0.6 of the control's side, so the inset scales with it; rounded in CSS px, so a page at 2 draws it twice as large.
            float ratio = layout.DeviceScale;
            int inset = LayoutUnits.DevicePixels(radio ? (int)MathF.Round(border.Width / ratio * 0.2f) : 2, ratio);
            var rect = new PixelRect(border.X + inset, border.Y + inset, border.Width - 2 * inset, border.Height - 2 * inset);
            if (rect.Width <= 0 || rect.Height <= 0)
                return;
            float r = radio ? Math.Min(rect.Width, rect.Height) / 2f : ratio;
            var radius = new CornerRadius(r, r);
            _list.FillRect(rect, new CornerRadii(radius, radius, radius, radius), AccentColor);
        }

        /// <summary>Notes a box's outline, if it has one, for its stacking context to paint last.</summary>
        private void Outline(ComputedStyle style, PixelRect border)
        {
            if (style.OutlineStyle.Keyword != CssKeywords.None && style.OutlineWidth.Number > 0 && Visible(style))
                _outlines.Add((style, border));
        }

        /// <summary>
        /// The outlines noted since <paramref name="first"/>: rings outside the border box at outline-offset, following its
        /// radii grown by as much (CSS UI 4 §4.4). <c>auto</c> is drawn as <c>solid</c>.
        /// </summary>
        private void PaintOutlines(int first)
        {
            for (int i = first; i < _outlines.Count; i++)
            {
                (ComputedStyle style, PixelRect border) = _outlines[i];
                int width = (int)style.OutlineWidth.Number, grow = width + (int)style.OutlineOffset.Number;
                var rect = new PixelRect(border.X - grow, border.Y - grow, border.Width + 2 * grow, border.Height + 2 * grow);
                if (rect.Width <= 0 || rect.Height <= 0)
                    continue;
                CornerRadii radii = Radii(style, border.Width, border.Height);
                radii = new CornerRadii(Grow(radii.TopLeft, grow), Grow(radii.TopRight, grow), Grow(radii.BottomRight, grow), Grow(radii.BottomLeft, grow));
                uint color = ColorOf(style, style.OutlineColor);
                int line = style.OutlineStyle.Keyword == CssKeywords.Auto ? CssKeywords.Solid : style.OutlineStyle.Keyword;
                _list.Border(rect, radii, new BorderSides(width, width, width, width, color, color, color, color, line, line, line, line));
            }
            _outlines.RemoveRange(first, _outlines.Count - first);

            static CornerRadius Grow(CornerRadius r, int by) => r.X > 0 || r.Y > 0 ? new CornerRadius(Math.Max(0, r.X + by), Math.Max(0, r.Y + by)) : r;
        }

        /// <summary>
        /// The overlay scrollbars of the hovered scrollers noted since <paramref name="first"/> (Interaction-Plan.md §4.6): a
        /// rounded thumb inside the padding edge for each direction the content overflows, with a hit region to drag it.
        /// </summary>
        private void PaintThumbs(int first)
        {
            for (int i = first; i < _thumbs.Count; i++)
            {
                (LayoutBox box, PixelRect padding) = _thumbs[i];
                (int rangeX, int rangeY) = scroll.Range(box.Element);
                (int offsetX, int offsetY) = scroll.Offset(box.Element);
                float ratio = layout.DeviceScale;
                int size = LayoutUnits.DevicePixels(ScrollState.ThumbSize, ratio), inset = LayoutUnits.DevicePixels(ScrollState.ThumbInset, ratio);
                int minimum = LayoutUnits.DevicePixels(ScrollState.ThumbMinimum, ratio);
                var radii = new CornerRadii(new CornerRadius(size / 2f, size / 2f), new CornerRadius(size / 2f, size / 2f),
                    new CornerRadius(size / 2f, size / 2f), new CornerRadius(size / 2f, size / 2f));
                if (rangeY > 0)
                {
                    (int start, int length) = ScrollState.Thumb(padding.Height - 2 * inset, padding.Height, rangeY, offsetY, minimum);
                    var thumb = new PixelRect(padding.X + padding.Width - inset - size, padding.Y + inset + start, size, length);
                    _list.FillRect(thumb, radii, ScrollState.ThumbColor);
                    _list.AddHitRegion(thumb, box.Element, HitPart.VerticalThumb);
                }
                if (rangeX > 0)
                {
                    (int start, int length) = ScrollState.Thumb(padding.Width - 2 * inset, padding.Width, rangeX, offsetX, minimum);
                    var thumb = new PixelRect(padding.X + inset + start, padding.Y + padding.Height - inset - size, length, size);
                    _list.FillRect(thumb, radii, ScrollState.ThumbColor);
                    _list.AddHitRegion(thumb, box.Element, HitPart.HorizontalThumb);
                }
            }
            _thumbs.RemoveRange(first, _thumbs.Count - first);
        }

        private static bool Clips(LayoutBox box) => (box.PaintFlags & Clipping) != 0;

        /// <summary>overflow other than visible clips the box's content to its padding box, whose radii are the border's inner edge (CSS Backgrounds 3 §5.2).</summary>
        private bool PushOverflowClip(LayoutBox box, int x, int y)
        {
            if (!Clips(box))
                return false;
            PixelRect border = PixelRect.Snap(x, y, box.Width, box.Height);
            PixelRect padding = PixelRect.Snap(x + box.BorderLeft, y + box.BorderTop, box.Width - box.BorderLeft - box.BorderRight, box.Height - box.BorderTop - box.BorderBottom);
            CornerRadii inner = InnerRadii(Radii(box.Style, border.Width, border.Height), LayoutUnits.ToPixels(box.BorderTop),
                LayoutUnits.ToPixels(box.BorderRight), LayoutUnits.ToPixels(box.BorderBottom), LayoutUnits.ToPixels(box.BorderLeft));
            _list.PushClip(padding, inner);
            _culls.Add(_cull);
            if (Culls)
            {
                const int Unit = LayoutUnits.PerPixel;
                _cull = new Cull(Math.Max(_cull.Left, padding.X * Unit), Math.Max(_cull.Top, padding.Y * Unit),
                    Math.Min(_cull.Right, padding.Right * Unit), Math.Min(_cull.Bottom, padding.Bottom * Unit));
            }
            return true;
        }

        /// <summary>The radii of the padding edge inside a border of these widths, in px (CSS Backgrounds 3 §5.2).</summary>
        private static CornerRadii InnerRadii(CornerRadii outer, float top, float right, float bottom, float left)
        {
            return new CornerRadii(Inner(outer.TopLeft, left, top), Inner(outer.TopRight, right, top), Inner(outer.BottomRight, right, bottom), Inner(outer.BottomLeft, left, bottom));

            static CornerRadius Inner(CornerRadius r, float x, float y) => new CornerRadius(Math.Max(0, r.X - x), Math.Max(0, r.Y - y));
        }

        private void PopOverflowClip()
        {
            _list.PopClip();
            _cull = _culls[^1];
            _culls.RemoveAt(_culls.Count - 1);
        }

        private static bool Rounded(ComputedStyle style)
            => NonZero(style.BorderTopLeftRadius) || NonZero(style.BorderTopRightRadius)
                || NonZero(style.BorderBottomRightRadius) || NonZero(style.BorderBottomLeftRadius);

        private static bool NonZero(CompactValue radius) => radius.Number != 0 || radius.Kind == CssValueKind.Sum;

        /// <summary>
        /// The border radii for a box <paramref name="width"/> × <paramref name="height"/> px, scaled down together where
        /// adjacent ones would overlap (§5.5); the corners of an edge not in <paramref name="edges"/> are square, before scaling.
        /// </summary>
        private static CornerRadii Radii(ComputedStyle style, int width, int height, Edges edges = Edges.Both)
        {
            CornerRadius Corner(CompactValue value) => new CornerRadius(Pixels(value.Kind, value.Number, value.Percent, width), Pixels(value.Kind, value.Number, value.Percent, height));
            CornerRadius tl = Corner(style.BorderTopLeftRadius), tr = Corner(style.BorderTopRightRadius);
            CornerRadius br = Corner(style.BorderBottomRightRadius), bl = Corner(style.BorderBottomLeftRadius);
            if ((edges & Edges.Left) == 0)
                tl = bl = default;
            if ((edges & Edges.Right) == 0)
                tr = br = default;
            float f = 1;
            f = Fit(f, width, tl.X + tr.X);
            f = Fit(f, width, bl.X + br.X);
            f = Fit(f, height, tl.Y + bl.Y);
            f = Fit(f, height, tr.Y + br.Y);
            if (f < 1)
            {
                tl = new CornerRadius(tl.X * f, tl.Y * f);
                tr = new CornerRadius(tr.X * f, tr.Y * f);
                br = new CornerRadius(br.X * f, br.Y * f);
                bl = new CornerRadius(bl.X * f, bl.Y * f);
            }
            return new CornerRadii(tl, tr, br, bl);

            static float Fit(float f, float side, float sum) => sum > 0 ? Math.Min(f, side / sum) : f;
        }

        // ---- backgrounds (CSS Backgrounds 3 §3, Hosting-Model-Plan.md HM4) ----

        /// <summary>A box a background is placed or painted in: its border box and its border and padding widths, in layout units.</summary>
        private readonly record struct BackgroundBox(int X, int Y, int Width, int Height, int BorderTop, int BorderRight, int BorderBottom, int BorderLeft,
                                                     int PaddingTop, int PaddingRight, int PaddingBottom, int PaddingLeft)
        {
            /// <summary>Its border, padding or content box, as <paramref name="keyword"/> names it, snapped.</summary>
            public PixelRect Box(int keyword)
            {
                (int top, int right, int bottom, int left) = keyword switch
                {
                    CssKeywords.BorderBox => (0, 0, 0, 0),
                    CssKeywords.ContentBox => (BorderTop + PaddingTop, BorderRight + PaddingRight, BorderBottom + PaddingBottom, BorderLeft + PaddingLeft),
                    _ => (BorderTop, BorderRight, BorderBottom, BorderLeft),
                };
                return PixelRect.Snap(X + left, Y + top, Math.Max(0, Width - left - right), Math.Max(0, Height - top - bottom));
            }

            /// <summary>The radii of that box's edge, inside the border box's <paramref name="radii"/> (§5.2).</summary>
            public CornerRadii Radii(int keyword, CornerRadii radii) => keyword switch
            {
                CssKeywords.BorderBox => radii,
                CssKeywords.ContentBox => InnerRadii(radii, LayoutUnits.ToPixels(BorderTop + PaddingTop), LayoutUnits.ToPixels(BorderRight + PaddingRight),
                    LayoutUnits.ToPixels(BorderBottom + PaddingBottom), LayoutUnits.ToPixels(BorderLeft + PaddingLeft)),
                _ => InnerRadii(radii, LayoutUnits.ToPixels(BorderTop), LayoutUnits.ToPixels(BorderRight), LayoutUnits.ToPixels(BorderBottom), LayoutUnits.ToPixels(BorderLeft)),
            };
        }

        /// <summary>
        /// A background (CSS Backgrounds 3 §3): its colour over the bottom layer's clip box, then its image layers, the last
        /// first, each placed in its origin box of <paramref name="placed"/> (the viewport for <c>fixed</c>) and painted in its
        /// clip box of <paramref name="painted"/>, rounded as that box's edge is. A <paramref name="canvas"/> is painted whole,
        /// its colour already there.
        /// </summary>
        private void Background(ComputedStyle style, BackgroundBox placed, BackgroundBox painted, CornerRadii radii, PixelRect? canvas = null)
        {
            CssValue images = style.BackgroundImage;
            ReadOnlySpan<CssValue> layers = images.Kind == CssValueKind.List ? ((ValueList)images.Data).Items : new ReadOnlySpan<CssValue>(in images);
            uint color = ColorOf(style, style.BackgroundColor);
            if (canvas == null && Alpha(color) != 0 && style.MaskImage.Kind == CssValueKind.Url && !HasImages(style))
            {
                // An icon's mask over its background colour: the colour through the mask image's alpha, over the border box
                // (mask-origin and mask-clip's initial border-box); the element's border and content stay unmasked (Tech-Debt E32).
                var masks = new LayerLists(style.MaskSize, style.MaskRepeat, style.MaskPositionX, style.MaskPositionY);
                PixelRect box = painted.Box(CssKeywords.BorderBox);
                ImageLayer(style, style.MaskImage, 0, placed.Box(CssKeywords.BorderBox), box, radii, masks, color);
                return;
            }
            if (canvas == null && Alpha(color) != 0)
            {
                int clip = Item(style.BackgroundClip, layers.Length - 1).Keyword;
                _list.FillRect(painted.Box(clip), painted.Radii(clip, radii), color);
            }
            for (int i = layers.Length - 1; i >= 0; i--)
            {
                if (layers[i].Kind is not (CssValueKind.Url or CssValueKind.LinearGradient))
                    continue;
                int clip = Item(style.BackgroundClip, i).Keyword;
                (PixelRect paint, CornerRadii paintRadii) = canvas is { } whole ? (whole, default) : (painted.Box(clip), painted.Radii(clip, radii));
                PixelRect area = Item(style.BackgroundAttachment, i).IsKeyword(CssKeywords.Fixed)
                    ? new PixelRect(0, 0, _list.Width, _list.Height) : placed.Box(Item(style.BackgroundOrigin, i).Keyword);
                ImageLayer(style, layers[i], i, area, paint, paintRadii, new LayerLists(style.BackgroundSize, style.BackgroundRepeat, style.BackgroundPositionX, style.BackgroundPositionY));
            }
        }

        /// <summary>
        /// Layer <paramref name="layer"/>'s item of a layer list, <paramref name="stride"/> items a layer: the list repeats
        /// where it is shorter than the images (§3.1).
        /// </summary>
        private static CssValue Item(CssValue list, int layer, int stride = 1, int part = 0)
        {
            if (list.Data is not ValueList { Items: { Length: > 0 } items })
                return list;
            return items[layer % Math.Max(1, items.Length / stride) * stride + part];
        }

        /// <summary>The lists that size, repeat and place a layer: a background's, or a mask's (CSS Masking 1 §6, the same grammars).</summary>
        private readonly record struct LayerLists(CssValue Size, CssValue Repeat, CssValue PositionX, CssValue PositionY);

        /// <summary>
        /// One image layer in its positioning <paramref name="area"/>: sized (§3.9), rounded (§3.4), positioned (§3.6) and
        /// repeated over <paramref name="paint"/>, rounded by <paramref name="paintRadii"/>, by <paramref name="lists"/>. An
        /// image is one command however many tiles it has (the renderer repeats it); a gradient is a fill per tile. A
        /// <paramref name="tint"/> paints that colour through an image's alpha.
        /// </summary>
        private void ImageLayer(ComputedStyle style, CssValue image, int layer, PixelRect area, PixelRect paint, CornerRadii paintRadii, LayerLists lists, uint tint = 0)
        {
            if (paint.Width <= 0 || paint.Height <= 0)
                return;
            int id = -1;
            float naturalWidth = float.NaN, naturalHeight = float.NaN, ratio = float.NaN;
            if (image.Kind == CssValueKind.Url)
            {
                var url = (CssUrl)image.Data;
                ImageStore images = layout.Images ??= new ImageStore();
                if ((id = images.Background(url.Url, url.Base)) < 0)
                    return;
                DecodedImage decoded = images[id];
                (naturalWidth, naturalHeight, ratio) = decoded.Vector is { } vector ? vector.Intrinsic
                    : (decoded.Width, decoded.Height, decoded.Height > 0 ? (float)decoded.Width / decoded.Height : float.NaN);
                (naturalWidth, naturalHeight) = (naturalWidth * layout.DeviceScale, naturalHeight * layout.DeviceScale);
            }
            CssValue sizeX = Item(lists.Size, layer, 2, 0), sizeY = Item(lists.Size, layer, 2, 1);
            int repeatX = Item(lists.Repeat, layer, 2, 0).Keyword, repeatY = Item(lists.Repeat, layer, 2, 1).Keyword;
            (float width, float height) = TileSize(sizeX, sizeY, naturalWidth, naturalHeight, ratio, area.Width, area.Height);
            bool fitted = sizeX.Keyword is CssKeywords.Cover or CssKeywords.Contain;
            if (repeatX == CssKeywords.Round && width > 0)
            {
                float rounded = area.Width / Math.Max(1, MathF.Floor(area.Width / width + 0.5f));
                if (repeatY != CssKeywords.Round && sizeY.IsKeyword(CssKeywords.Auto) && !fitted)
                    height *= rounded / width;
                width = rounded;
            }
            if (repeatY == CssKeywords.Round && height > 0)
            {
                float rounded = area.Height / Math.Max(1, MathF.Floor(area.Height / height + 0.5f));
                if (repeatX != CssKeywords.Round && sizeX.IsKeyword(CssKeywords.Auto))
                    width *= rounded / height;
                height = rounded;
            }
            if (!(width > 0 && height > 0))
                return;                                             // §3.9: a size of zero shows nothing
            CssValue positionX = Item(lists.PositionX, layer), positionY = Item(lists.PositionY, layer);
            if (!Tiling(repeatX, area.X, area.Width, ref width, Pixels(positionX.Kind, positionX.Number, positionX.Percent, area.Width - width), paint.X, paint.Right,
                    out float x, out float stepX, out int left, out int right)
                || !Tiling(repeatY, area.Y, area.Height, ref height, Pixels(positionY.Kind, positionY.Number, positionY.Percent, area.Height - height), paint.Y, paint.Bottom,
                    out float y, out float stepY, out int top, out int bottom))
                return;
            var cover = new PixelRect(left, top, right - left, bottom - top);
            if (id < 0)
            {
                GradientTiles(style, (LinearGradient)image.Data, cover, paint, paintRadii, x, y, width, height, stepX, stepY);
                return;
            }
            bool clipped = !paintRadii.IsZero;
            if (clipped)
                _list.PushClip(paint, paintRadii);
            layout.Images.Drawn(id);
            _list.DrawTiles(cover, new ImageTiling(id, x, y, width, height, stepX, stepY, tint));
            if (clipped)
                _list.PopClip();
        }

        /// <summary>
        /// A layer's tile size in px (§3.9; CSS Images 3 §5.3's default sizing for auto), from background-size's
        /// <paramref name="width"/> and <paramref name="height"/>, and the image's natural size and ratio (NaN where it has
        /// none: a gradient has neither), in a positioning area of <paramref name="areaWidth"/> × <paramref name="areaHeight"/>.
        /// </summary>
        private static (float Width, float Height) TileSize(CssValue width, CssValue height, float naturalWidth, float naturalHeight, float ratio, float areaWidth, float areaHeight)
        {
            if (width.Keyword is CssKeywords.Cover or CssKeywords.Contain)
            {
                if (float.IsNaN(ratio))
                    return (areaWidth, areaHeight);
                // Fitted by the axis that sets the scale, which then has the area's size exactly.
                bool byWidth = (width.Keyword == CssKeywords.Contain) == (areaWidth / ratio <= areaHeight);
                return byWidth ? (areaWidth, areaWidth / ratio) : (areaHeight * ratio, areaHeight);
            }
            float w = width.IsKeyword(CssKeywords.Auto) ? float.NaN : Pixels(width.Kind, width.Number, width.Percent, areaWidth);
            float h = height.IsKeyword(CssKeywords.Auto) ? float.NaN : Pixels(height.Kind, height.Number, height.Percent, areaHeight);
            if (float.IsNaN(w) && float.IsNaN(h))
            {
                if (!float.IsNaN(naturalWidth) && !float.IsNaN(naturalHeight))
                    return (naturalWidth, naturalHeight);
                if (!float.IsNaN(naturalWidth))
                    return (naturalWidth, float.IsNaN(ratio) ? areaHeight : naturalWidth / ratio);
                if (!float.IsNaN(naturalHeight))
                    return (float.IsNaN(ratio) ? areaWidth : naturalHeight * ratio, naturalHeight);
                return TileSize(CssValue.FromKeyword(CssKeywords.Contain), height, naturalWidth, naturalHeight, ratio, areaWidth, areaHeight);
            }
            if (float.IsNaN(w))
                w = !float.IsNaN(ratio) ? h * ratio : !float.IsNaN(naturalWidth) ? naturalWidth : areaWidth;
            else if (float.IsNaN(h))
                h = !float.IsNaN(ratio) ? w / ratio : !float.IsNaN(naturalHeight) ? naturalHeight : areaHeight;
            return (w, h);
        }

        /// <summary>
        /// One axis of a layer's tiles (§3.4, §3.6): where a tile starts (<paramref name="origin"/>), the step to the next (0
        /// where it does not repeat: then the tile's edges are snapped to whole px, <paramref name="size"/> with them), and the span of the painting
        /// area from <paramref name="paintStart"/> to <paramref name="paintEnd"/> its tiles cover; false when they cover none.
        /// </summary>
        private static bool Tiling(int repeat, int areaStart, int areaSize, ref float size, float offset, int paintStart, int paintEnd,
            out float origin, out float step, out int start, out int end)
        {
            origin = areaStart + offset;
            step = 0;
            if (repeat == CssKeywords.Space)
            {
                // As many whole tiles as fit, the first and last at the area's edges; fewer than two place one by position.
                int count = (int)MathF.Floor(areaSize / size);
                if (count >= 2)
                    (origin, step) = (areaStart, size + (areaSize - count * size) / (count - 1));
            }
            else if (repeat != CssKeywords.NoRepeat)
                step = size;
            if (step > 0)
            {
                (start, end) = (paintStart, paintEnd);
                return end > start;
            }
            origin = MathF.Floor(origin + 0.5f);
            float last = MathF.Floor(origin + size + 0.5f);
            size = last - origin;
            start = (int)Math.Max(paintStart, origin);
            end = (int)Math.Min(paintEnd, last);
            return end > start && size > 0;
        }

        /// <summary>Gradient tiles a layer has at most: past them (a tiny tile over a large area) the rest are not drawn.</summary>
        private const int MostGradientTiles = 4096;

        /// <summary>
        /// A gradient layer's tiles over <paramref name="cover"/>, a fill of each, clipped to the painting area; one fill,
        /// rounded as the area is, when a single tile covers it.
        /// </summary>
        private void GradientTiles(ComputedStyle style, LinearGradient gradient, PixelRect cover, PixelRect paint, CornerRadii radii,
            float x, float y, float width, float height, float stepX, float stepY)
        {
            int firstX = stepX > 0 ? (int)MathF.Floor((cover.X - x) / stepX) : 0, firstY = stepY > 0 ? (int)MathF.Floor((cover.Y - y) / stepY) : 0;
            PixelRect first = TileRect(firstX, firstY);
            if (first.X <= paint.X && first.Y <= paint.Y && first.Right >= paint.Right && first.Bottom >= paint.Bottom)
            {
                _list.FillGradient(paint, radii, Gradient(style, gradient, first));
                return;
            }
            bool clipped = !radii.IsZero;
            if (clipped)
                _list.PushClip(paint, radii);
            int count = 0;
            for (int row = firstY; count < MostGradientTiles; row++)
            {
                PixelRect start = TileRect(firstX, row);
                if (start.Y >= cover.Bottom || (stepY == 0 && row != firstY))
                    break;
                for (int column = firstX; count < MostGradientTiles; column++, count++)
                {
                    PixelRect tile = TileRect(column, row);
                    if (tile.X >= cover.Right || (stepX == 0 && column != firstX))
                        break;
                    PixelRect shown = Intersect(tile, cover);
                    if (shown.Width > 0 && shown.Height > 0)
                        _list.FillGradient(shown, default, Gradient(style, gradient, tile));
                }
            }
            if (clipped)
                _list.PopClip();

            PixelRect TileRect(int column, int row)
            {
                float left = x + column * stepX, top = y + row * stepY;
                int l = Round(left), t = Round(top);
                return new PixelRect(l, t, Round(left + width) - l, Round(top + height) - t);
            }
        }

        private static PixelRect Intersect(PixelRect a, PixelRect b)
        {
            int left = Math.Max(a.X, b.X), top = Math.Max(a.Y, b.Y);
            return new PixelRect(left, top, Math.Max(0, Math.Min(a.Right, b.Right) - left), Math.Max(0, Math.Min(a.Bottom, b.Bottom) - top));
        }

        /// <summary>The gradient line through the box's centre (CSS Images 3 §3.1.1) and its stops, positions resolved and fixed up.</summary>
        private GradientFill Gradient(ComputedStyle style, LinearGradient gradient, PixelRect rect)
        {
            float w = rect.Width, h = rect.Height;
            double corner = Math.Atan2(h, w) * 180 / Math.PI;
            double degrees = gradient.Corner switch
            {
                GradientCorner.TopRight => corner,
                GradientCorner.BottomRight => 180 - corner,
                GradientCorner.BottomLeft => 180 + corner,
                GradientCorner.TopLeft => -corner,
                _ => gradient.AngleDegrees,
            };
            double radians = degrees * Math.PI / 180;
            float dx = (float)Math.Sin(radians), dy = (float)-Math.Cos(radians);
            float length = Math.Abs(w * dx) + Math.Abs(h * dy);
            float cx = rect.X + w / 2, cy = rect.Y + h / 2;

            ColorStop[] stops = gradient.Stops;
            if (_stopOffsets.Length < stops.Length)
                _stopOffsets = new float[Math.Max(stops.Length, 2 * _stopOffsets.Length)];
            Span<float> offsets = _stopOffsets.AsSpan(0, stops.Length);
            for (int i = 0; i < stops.Length; i++)
            {
                CssValue position = stops[i].Position;
                offsets[i] = position.Kind switch
                {
                    CssValueKind.Percentage => position.Number / 100,
                    CssValueKind.Length => length > 0 ? position.Number / length : 0,
                    _ => float.NaN,
                };
            }
            if (float.IsNaN(offsets[0]))
                offsets[0] = 0;
            if (float.IsNaN(offsets[^1]))
                offsets[^1] = 1;
            // No position below the largest given before it (§3.4.3); an unpositioned stop between them does not count.
            float largest = offsets[0];
            for (int i = 1; i < offsets.Length; i++)
            {
                if (!float.IsNaN(offsets[i]))
                    largest = offsets[i] = Math.Max(offsets[i], largest);
            }
            for (int i = 1; i < offsets.Length; i++)
            {
                if (!float.IsNaN(offsets[i]))
                    continue;
                int next = i;
                while (float.IsNaN(offsets[next]))
                    next++;
                float from = offsets[i - 1], step = (offsets[next] - from) / (next - i + 1);
                for (int j = i; j < next; j++)
                    offsets[j] = from + step * (j - i + 1);
            }
            int first = _list.Stops.Count;
            for (int i = 0; i < stops.Length; i++)
                _list.Stops.Add(new GradientStop(offsets[i], ColorOf(style, stops[i].Color)));
            return new GradientFill(cx - dx * length / 2, cy - dy * length / 2, cx + dx * length / 2, cy + dy * length / 2, first, stops.Length);
        }

        // ---- values and snapping ----

        private static uint ColorOf(ComputedStyle style, CompactValue value)
            => value.Kind == CssValueKind.Color ? value.Rgba : value.IsKeyword(CssKeywords.Currentcolor) ? style.Color.Rgba : 0;

        private static uint ColorOf(ComputedStyle style, CssValue value) => ColorOf(style, new CompactValue(value));

        /// <summary>A length in px, a percentage of <paramref name="basis"/> px, or a calc() sum of both, as px.</summary>
        private static float Pixels(CssValueKind kind, float number, float percent, float basis) => kind switch
        {
            CssValueKind.Percentage => basis * number / 100,
            CssValueKind.Sum => number + basis * percent / 100,
            _ => number,
        };

        private static uint Alpha(uint rgba) => rgba & 0xFF;

        private static int Round(float pixels) => (int)MathF.Floor(pixels + 0.5f);
    }
}
