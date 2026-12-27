using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Layout
{
    /// <summary>An element's border box in the page, in layout units.</summary>
    public readonly record struct LayoutRect(int X, int Y, int Width, int Height);

    /// <summary>
    /// Lays out a styled document (UI-Engine-Plan.md §4.7): builds the box tree, lays the root out in the viewport (the
    /// initial containing block), and keeps every element's border box in page coordinates.
    /// </summary>
    public sealed class LayoutEngine
    {
        private readonly Dictionary<Element, LayoutRect> _boxes = new Dictionary<Element, LayoutRect>();
        private readonly Dictionary<Element, LayoutBox> _principal = new Dictionary<Element, LayoutBox>();

        public LayoutEngine(ITextPort text, Diagnostics diagnostics)
        {
            Text = text;
            Diagnostics = diagnostics;
            Block = new BlockLayout(this);
            Inline = new InlineLayout(this);
            Positioned = new PositionedLayout(this);
            Flex = new FlexLayout(this);
            GridItems = new GridLayout(this);
            Table = new TableLayout(this);
            Builder = new BoxTreeBuilder(Counters) { Text = text };
        }

        public ITextPort Text { get; private set; }

        /// <summary>Lays text out through <paramref name="text"/> from the next pass: a document's faces changed (<see cref="BlazorNative.DocumentView"/>).</summary>
        internal void ChangeText(ITextPort text)
        {
            Text = text;
            Inline.ForgetFonts();
        }

        /// <summary>The document's decoded images, for <c>img</c> boxes' intrinsic sizes; none when null.</summary>
        public Images.ImageStore Images { get; set; }
        public Diagnostics Diagnostics { get; }
        internal BlockLayout Block { get; }
        internal InlineLayout Inline { get; }
        internal PositionedLayout Positioned { get; }
        internal FlexLayout Flex { get; }
        internal GridLayout GridItems { get; }
        internal TableLayout Table { get; }
        private BoxTreeBuilder Builder { get; }

        /// <summary>
        /// The float context the box being laid out is in, null outside any (Web-Pages-Plan.md WE13), and that box's border-box
        /// origin in its root's coordinates: set by a block container around each child's layout.
        /// </summary>
        internal FloatContext Floats;
        internal int FloatX, FloatY;

        private readonly List<FloatContext> _floatPool = new List<FloatContext>();
        private int _floatsRented;

        /// <summary>An empty context for a formatting-context root with floats inside, given back by <see cref="ReturnFloats"/>.</summary>
        internal FloatContext RentFloats()
        {
            if (_floatsRented == _floatPool.Count)
                _floatPool.Add(new FloatContext());
            FloatContext floats = _floatPool[_floatsRented++];
            floats.Clear();
            return floats;
        }

        internal void ReturnFloats() => _floatsRented--;

        /// <summary>The box tree's root, valid until the next <see cref="Layout"/>, which recycles its boxes (<see cref="LayoutBox"/>).</summary>
        public LayoutBox Root { get; private set; }

        /// <summary>
        /// A debugging aid (Performance-Plan.md P5): each layout fills the previous tree's boxes with garbage and builds from
        /// boxes released a layout earlier, so a field recycling does not reset, or a box held across a layout, shows in the
        /// results. On for every engine when <c>BLAZOR_NATIVE_POISON_BOXES=1</c>.
        /// </summary>
        internal bool PoisonRecycledBoxes { get; set; } = Environment.GetEnvironmentVariable("BLAZOR_NATIVE_POISON_BOXES") == "1";

        /// <summary>
        /// Does each box's work once a pass (Performance-Plan.md P6): intrinsic widths measured once, a content layout
        /// repeated under the same constraints skipped, an out-of-flow box queued once. Off, nested flex boxes measure and
        /// lay out their content again each time, as before; for A/B measurements and tests.
        /// </summary>
        public bool UseMemoisation { get; set; } = true;

        /// <summary>The pass under way, stamped on what a box memoises (<see cref="LayoutMemo"/>); never 0, a reset box's stamp.</summary>
        internal int Pass { get; private set; }

        /// <summary>What the last <see cref="Layout"/> did (Performance-Plan.md P0); all 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public LayoutCounters Counters { get; } = new LayoutCounters();
        public int ViewportWidth { get; private set; }
        public int ViewportHeight { get; private set; }

        /// <summary>
        /// The device pixel ratio the document was styled at (<see cref="Style.StyleEngine.DeviceScale"/>), for what layout and
        /// paint size on their own in CSS px: images' natural sizes and size attributes, list markers' offsets, scrollbars,
        /// the caret and the controls' marks (HiDPI-Plan.md §4). <see cref="DocumentView"/> keeps it equal to its style's.
        /// </summary>
        public float DeviceScale
        {
            get => Builder.DeviceScale;
            set => Builder.DeviceScale = value;
        }

        public void Layout(Document document, float viewportWidth, float viewportHeight)
        {
            ViewportWidth = LayoutUnits.FromPixels(viewportWidth);
            ViewportHeight = LayoutUnits.FromPixels(viewportHeight);
            _boxes.Clear();
            _principal.Clear();
            bool measured = PerformanceDiagnostics.Enabled;
            if (measured)
                Counters.Reset();
            Pass = Pass == int.MaxValue ? 1 : Pass + 1;
            (Floats, _floatsRented) = (null, 0);
            long start = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
            Root = Builder.Build(document.DocumentElement, Images ??= new Images.ImageStore(), PoisonRecycledBoxes);
            long built = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
            Positioned.Begin();
            Flex.Begin();
            GridItems.Begin();
            Inline.Begin();
            Block.Layout(Root, ViewportWidth, ViewportHeight);
            Positioned.LayoutDeferred();
            long flowed = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
            Place(Root, 0, 0);
            PlaceSticky(Root);
            if (measured)
            {
                Counters.Allocated(built - start, flowed - built, GC.GetAllocatedBytesForCurrentThread() - flowed);
                Counters.CountLists(Root);
            }
            document.ClearFlags(NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty);
        }

        // ---- position: sticky (CSS Position 3 §3.4) ----

        /// <summary>
        /// Sticky boxes, outermost first, moved by their offset with nothing scrolled, as Chromium's geometry shows them
        /// (their descendants too); scrolling moves them further when painted.
        /// </summary>
        private void PlaceSticky(LayoutBox box)
        {
            foreach (LayoutBox child in box.Children)
            {
                if (child.Element != null && child.Generated == Css.PseudoElement.None && child.Style.Position.Keyword == CssKeywords.Sticky)
                {
                    (child.StickyX, child.StickyY) = StickyOffset(child, null);
                    if ((child.StickyX, child.StickyY) != (0, 0))
                        Shift(child, child.StickyX, child.StickyY);
                }
                PlaceSticky(child);
            }
        }

        /// <summary>Moves the page geometry of a box and everything in it.</summary>
        private void Shift(LayoutBox box, int dx, int dy)
        {
            if (box.Kind == BoxKind.Text)
                return;                                             // its fragments are in its container's coordinates, which move
            if (box.Element != null && box.Generated == Css.PseudoElement.None && _boxes.TryGetValue(box.Element, out LayoutRect rect))
                _boxes[box.Element] = rect with { X = rect.X + dx, Y = rect.Y + dy };
            foreach (LayoutBox child in box.Children)
                Shift(child, dx, dy);
        }

        /// <summary>
        /// How far a sticky box moves from where flow put it, in layout units, with its scroller scrolled as
        /// <paramref name="scroll"/> has it (null: unscrolled): so that its inset edges stay inside the scroller's scrollport
        /// (the viewport's for the root), but never past its containing block's content box, which for a box in a scroller
        /// of its own reaches as far as the scroller scrolls.
        /// </summary>
        public (int X, int Y) StickyOffset(LayoutBox box, ScrollState scroll)
        {
            LayoutBox scroller = box.Parent;
            while (scroller != Root && (scroller.Element == null || !ScrollsOrClips(scroller)))
                scroller = scroller.Parent;
            LayoutBox container = box.Parent;
            while (container.Element == null)
                container = container.Parent;
            LayoutRect self = BoxOf(box.Element), outer = BoxOf(container.Element);
            self = self with { X = self.X - box.StickyX, Y = self.Y - box.StickyY };      // where flow put it
            var block = new LayoutRect(outer.X + container.ContentLeft, outer.Y + container.ContentTop, container.ContentWidth, container.ContentHeight);
            if (container == scroller && scroller != Root)
            {
                // A scroller's own child sticks over all it scrolls (Chromium: its scrollable overflow), not only its box's height.
                (int rangeX, int rangeY) = ScrollRange(scroller);
                block = block with { Width = block.Width + rangeX, Height = block.Height + rangeY };
            }
            LayoutRect port;
            if (scroller == Root)
                port = new LayoutRect(0, 0, ViewportWidth, ViewportHeight);
            else
            {
                LayoutRect s = BoxOf(scroller.Element);
                port = new LayoutRect(s.X + scroller.BorderLeft, s.Y + scroller.BorderTop,
                    s.Width - scroller.BorderLeft - scroller.BorderRight, s.Height - scroller.BorderTop - scroller.BorderBottom);
            }
            (int ox, int oy) = scroll?.Offset(scroller.Element) ?? default;
            port = port with { X = port.X + ox * LayoutUnits.PerPixel, Y = port.Y + oy * LayoutUnits.PerPixel };     // what shows, unscrolled
            Style.ComputedStyle style = box.Style;
            int dy = Shift(BlockLayout.Resolve(style.Top, port.Height), BlockLayout.Resolve(style.Bottom, port.Height), self.Y, self.Height, port.Y, port.Height, block.Y, block.Height);
            int dx = Shift(BlockLayout.Resolve(style.Left, port.Width), BlockLayout.Resolve(style.Right, port.Width), self.X, self.Width, port.X, port.Width, block.X, block.Width);
            return (dx, dy);

            static bool ScrollsOrClips(LayoutBox b)
                => b.OverflowX is CssKeywords.Hidden or CssKeywords.Scroll or CssKeywords.Auto || b.OverflowY is CssKeywords.Hidden or CssKeywords.Scroll or CssKeywords.Auto;

            // Along one axis: the start inset pushes the box forward to the port's start, the end inset back from its end; neither past the block.
            static int Shift(int? start, int? end, int at, int size, int portAt, int portSize, int blockAt, int blockSize)
            {
                if (start is { } s && portAt + s > at)
                    return System.Math.Max(0, System.Math.Min(portAt + s - at, blockAt + blockSize - (at + size)));
                if (end is { } e && at + size > portAt + portSize - e)
                    return -System.Math.Max(0, System.Math.Min(at + size - (portAt + portSize - e), at - blockAt));
                return 0;
            }
        }

        /// <summary>
        /// Points every box at its element's current style, after a restyle that changed only paint-only properties
        /// (<see cref="Style.StyleChange.Paint"/>): the used values stand, and paint reads the new colours. A document's
        /// text takes its element's style, which is not its box's inside a <c>display: contents</c> element; generated text
        /// and anonymous boxes share the style of the box they are in, as BoxTreeBuilder gives it them.
        /// </summary>
        public void RefreshStyles()
        {
            if (Root != null)
                Refresh(Root, Root.Style);
        }

        private static void Refresh(LayoutBox box, Style.ComputedStyle parent)
        {
            box.Style = box.Generated switch
            {
                Css.PseudoElement.Before => box.Element.BeforeStyle,
                Css.PseudoElement.After => box.Element.AfterStyle,
                Css.PseudoElement.Marker => box.Element.MarkerStyle,
                _ => box.Element?.Style ?? (box.Text?.Parent is Dom.Element { Style: { } own } ? own : parent),
            };
            foreach (LayoutBox child in box.Children)
                Refresh(child, box.Style);
        }

        /// <summary>The pieces of <paramref name="text"/> on each line, in the page: a new array, found by walking the tree, for tests and tools.</summary>
        /// <remarks>A text box's fragments are kept in its container's coordinates only (Memory-Plan.md ME6).</remarks>
        public TextFragment[] FragmentsOf(TextNode text)
        {
            LayoutBox box = Root == null ? null : Find(Root);
            if (box == null)
                return [];
            (int x, int y) = Origin(Container(box));
            var fragments = box.Fragments.ToArray();
            foreach (ref TextFragment f in fragments.AsSpan())
                f = f with { Rect = f.Rect with { X = x + f.Rect.X, Y = y + f.Rect.Y } };
            return fragments;

            LayoutBox Find(LayoutBox b)
            {
                if (b.Kind == BoxKind.Text)
                    return b.Text == text ? b : null;
                foreach (LayoutBox child in b.Children)
                {
                    if (Find(child) is { } found)
                        return found;
                }
                return null;
            }

            static LayoutBox Container(LayoutBox b)
            {
                do
                    b = b.Parent;
                while (b != null && b.Kind is BoxKind.Inline or BoxKind.Text);
                return b;
            }

            // As Place and PlaceSticky put a box that is not inline: its container's corner, its offsets and its sticky offset.
            static (int X, int Y) Origin(LayoutBox b)
            {
                if (b == null)
                    return (0, 0);
                (int x, int y) = Origin(Container(b));
                return (x + b.X + b.RelativeX + b.StickyX, y + b.Y + b.RelativeY + b.StickyY);
            }
        }

        /// <summary>The border box of <paramref name="element"/> in the page (an inline element's spans its pieces on every line); empty when it generated no box.</summary>
        public LayoutRect BoxOf(Element element) => _boxes.TryGetValue(element, out LayoutRect rect) ? rect : default;

        /// <summary>Whether <paramref name="element"/> generated a box: a principal box, or an inline element's pieces.</summary>
        public bool HasBox(Element element) => _boxes.ContainsKey(element);

        /// <summary>The element's block-level or atomic box; null for an inline element or one without a box.</summary>
        /// <remarks>Valid until the next <see cref="Layout"/>, which recycles it (<see cref="LayoutBox"/>): look it up again rather than keep it.</remarks>
        public LayoutBox BoxFor(Element element) => _principal.TryGetValue(element, out LayoutBox box) ? box : null;

        /// <summary>
        /// How far <paramref name="box"/>'s content can scroll, in layout units (Interaction-Plan.md §4.6): its scrollable
        /// overflow (CSS Overflow 3 §2.2: the descendants' boxes and text, a clipping descendant counting as its border box,
        /// fixed boxes not at all, with the box's end padding after them) past its padding box. Zero where it fits.
        /// </summary>
        /// <remarks>Worked out once a layout (Performance-Plan.md P6): painting, wheel steps and thumb drags ask for it often, the root's walks the whole tree.</remarks>
        public (int X, int Y) ScrollRange(LayoutBox box)
        {
            if (!box.Memo.RangeKnown)
            {
                (box.Memo.RangeX, box.Memo.RangeY) = ComputeScrollRange(box);
                box.Memo.RangeKnown = true;
            }
            return (box.Memo.RangeX, box.Memo.RangeY);
        }

        private (int X, int Y) ComputeScrollRange(LayoutBox box)
        {
            if (box == Root)
            {
                // The viewport scrolls the root's margin box and whatever overflows it (CSS Overflow 3 §3.3).
                (int x, int y) = OverflowRange(box, 0, 0);
                int marginRight = box.X + box.Width + box.MarginRight + x, marginBottom = box.Y + box.Height + box.MarginBottom + y;
                return (Math.Max(0, marginRight - ViewportWidth), Math.Max(0, marginBottom - ViewportHeight));
            }
            return OverflowRange(box, box.PaddingRight, box.PaddingBottom);
        }

        /// <summary>How far past its padding box the box's content (with the end padding after it) reaches.</summary>
        private static (int X, int Y) OverflowRange(LayoutBox box, int endPaddingRight, int endPaddingBottom)
        {
            int right = 0, bottom = 0;
            foreach (LayoutBox child in box.Children)
                Extend(child, child.Kind is BoxKind.Inline or BoxKind.Text ? 0 : child.X + child.RelativeX,
                    child.Kind is BoxKind.Inline or BoxKind.Text ? 0 : child.Y + child.RelativeY, 0, 0, ref right, ref bottom);
            int paddingRight = box.Width - box.BorderRight, paddingBottom = box.Height - box.BorderBottom;
            return (Math.Max(0, right + endPaddingRight - paddingRight), Math.Max(0, bottom + endPaddingBottom - paddingBottom));

            static void Extend(LayoutBox b, int x, int y, int containerX, int containerY, ref int right, ref int bottom)
            {
                if (b.Element != null && b.Style.Position.Keyword == Css.CssKeywords.Fixed)
                    return;
                if (b.Kind == BoxKind.Text)
                {
                    foreach (TextFragment fragment in b.Fragments)
                    {
                        right = Math.Max(right, containerX + fragment.Rect.X + fragment.Rect.Width);
                        bottom = Math.Max(bottom, containerY + fragment.Rect.Y + fragment.Rect.Height);
                    }
                    return;
                }
                if (b.Kind == BoxKind.Inline)
                {
                    foreach (LayoutRect piece in b.Pieces)
                    {
                        right = Math.Max(right, containerX + piece.X + piece.Width);
                        bottom = Math.Max(bottom, containerY + piece.Y + piece.Height);
                    }
                    foreach (LayoutBox child in b.Children)
                        Extend(child, containerX + child.X + child.RelativeX, containerY + child.Y + child.RelativeY, containerX, containerY, ref right, ref bottom);
                    return;
                }
                right = Math.Max(right, x + b.Width);
                bottom = Math.Max(bottom, y + b.Height);
                if (b.Element != null && b.OverflowX != Css.CssKeywords.Visible)
                    return;                                         // it clips its own content; an anonymous block carries its parent's style, clipping nothing
                foreach (LayoutBox child in b.Children)
                {
                    bool inFlow = child.Kind is BoxKind.Inline or BoxKind.Text;
                    Extend(child, inFlow ? x : x + child.X + child.RelativeX, inFlow ? y : y + child.Y + child.RelativeY, x, y, ref right, ref bottom);
                }
            }
        }

        /// <summary>Inline content has no position of its own: text fragments, inline box pieces and atomic inlines are placed relative to the container.</summary>
        private void PlaceInlineContent(LayoutBox box, int containerX, int containerY)
        {
            if (box.Kind == BoxKind.Text)
            {
                return;                                             // in its container's coordinates (FragmentsOf)
            }
            foreach (LayoutRect r in box.Pieces)
            {
                if (box.Generated != Css.PseudoElement.None)
                    break;                                          // a pseudo-element's box is not its element's
                var placed = new LayoutRect(containerX + r.X, containerY + r.Y, r.Width, r.Height);
                _boxes[box.Element] = _boxes.TryGetValue(box.Element, out LayoutRect before) ? Union(before, placed) : placed;
            }
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind is BoxKind.Inline or BoxKind.Text)
                    PlaceInlineContent(child, containerX, containerY);
                else
                    Place(child, containerX, containerY);
            }
        }

        private static LayoutRect Union(LayoutRect a, LayoutRect b)
        {
            int left = System.Math.Min(a.X, b.X), top = System.Math.Min(a.Y, b.Y);
            int right = System.Math.Max(a.X + a.Width, b.X + b.Width), bottom = System.Math.Max(a.Y + a.Height, b.Y + b.Height);
            return new LayoutRect(left, top, right - left, bottom - top);
        }

        private void Place(LayoutBox box, int parentX, int parentY)
        {
            int x = parentX + box.X + box.RelativeX, y = parentY + box.Y + box.RelativeY;
            if (box.Element != null && box.Kind != BoxKind.Inline && box.Generated == Css.PseudoElement.None)
            {
                _boxes[box.Element] = new LayoutRect(x, y, box.Width, box.Height);
                _principal[box.Element] = box;
            }
            for (LayoutBox split = box.SplitInline; split != null; split = split.SplitInline)
            {
                var rect = new LayoutRect(x, y, box.Width, box.Height);
                _boxes[split.Element] = _boxes.TryGetValue(split.Element, out LayoutRect before) ? Union(before, rect) : rect;
            }
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind is not (BoxKind.Inline or BoxKind.Text))
                    Place(child, x, y);
                else
                    PlaceInlineContent(child, x, y);
            }
        }
    }
}
