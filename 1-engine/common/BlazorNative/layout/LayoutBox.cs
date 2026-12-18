using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BlazorNative.Dom;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Layout's units (UI-Engine-Plan.md §4.7): ints of 1/64 px, Chromium's LayoutUnit, so geometry compares exactly with
    /// the references. A float becomes one by truncation toward zero, as LayoutUnit(float) does.
    /// </summary>
    public static class LayoutUnits
    {
        private const int PixelShift = 6;

        public const int PerPixel = 1 << PixelShift;

        /// <summary>The largest length a style gives, in units: 2²⁴ px, a page's "infinite" box (2²⁴ px is what editors use) at ratio 1.</summary>
        /// <remarks>
        /// Chromium's LayoutUnit saturates every sum; ours are plain ints, so a length is clamped where it enters, with room
        /// for a box's offsets and edges on top of it. Unclamped, 2²⁴ CSS px at ratio 2 is 2³¹ units: the box wrapped to a
        /// negative size and clipped all its content away.
        /// </remarks>
        public const int MaxLength = 1 << 30;

        public static int FromPixels(float pixels) => (int)Math.Clamp(pixels * PerPixel, -MaxLength, MaxLength);

        /// <summary>Units to the nearest whole pixel, halves up, as Chromium snaps a box's edges (LayoutUnit::Round).</summary>
        public static int Snap(int units) => (units + PerPixel / 2) >> PixelShift;

        public static float ToPixels(int units) => units / (float)PerPixel;

        /// <summary>
        /// One of the engine's own lengths, given in CSS px (a scrollbar's thickness, a mark's inset, a wheel step), as whole
        /// device px at <paramref name="ratio"/>, rounded half up (HiDPI-Plan.md §4: px constants outside style).
        /// </summary>
        public static int DevicePixels(int css, float ratio) => ratio == 1 ? css : (int)MathF.Floor(css * ratio + 0.5f);

        /// <summary>The width of one of the engine's own lines (a caret, a ring) in device px: floored and at least 1, as style floors border widths.</summary>
        public static int DeviceLine(int css, float ratio) => ratio == 1 ? css : Math.Max(1, (int)MathF.Floor(css * ratio));
    }

    public enum BoxKind : byte
    {
        /// <summary>A block container whose children are blocks.</summary>
        Block,

        /// <summary>A block container that holds inline content (lines).</summary>
        InlineContainer,

        Inline,
        InlineBlock,
        Text,
    }

    /// <summary>What a box is in a table (CSS 2.1 §17.2): from its display, or the anonymous part the box tree made (§17.2.1).</summary>
    internal enum TablePart : byte
    {
        None,
        Table,
        Caption,
        RowGroup,
        Row,
        Cell,
        Column,
        ColumnGroup,
    }

    /// <summary>Margins that adjoin and collapse into one (CSS 2.1 §8.3.1): the largest positive and the most negative.</summary>
    public readonly record struct CollapsedMargin(int Positive, int Negative)
    {
        public int Value => Positive + Negative;

        public CollapsedMargin With(int margin) => margin >= 0 ? this with { Positive = Math.Max(Positive, margin) } : this with { Negative = Math.Min(Negative, margin) };

        public CollapsedMargin With(CollapsedMargin other) => new CollapsedMargin(Math.Max(Positive, other.Positive), Math.Min(Negative, other.Negative));
    }

    /// <summary>A content layout's constraints, stamped with its pass, and what it left on the box itself.</summary>
    internal struct ContentLayout
    {
        // The key: the content width, the definite height the content can see (-1 where it sees none), the content box's
        // offsets in the border box and the bottom border and padding, which margin collapsing looks at.
        public int Pass, Width, Definite, Left, Top, BottomEdge;

        // What it left on the box: its content height, baselines, the margins of children collapsing through its top and
        // bottom edges, and whether its own margins collapse through it.
        public int Height, FirstBaseline, LastBaseline;
        public CollapsedMargin ThroughTop, ThroughBottom;
        public bool CollapsesThrough;

        public readonly bool Matches(int pass, int width, int definite, int left, int top, int bottomEdge)
            => Pass == pass && Width == width && Definite == definite && Left == left && Top == top && BottomEdge == bottomEdge;
    }

    /// <summary>
    /// A box's work within one layout pass, stamped with the pass (Performance-Plan.md P6): its intrinsic widths, its last
    /// content layout and its last sizing one, whether it is queued as out of flow, and its scroll range once asked.
    /// </summary>
    /// <remarks>
    /// A repeat of the last content layout is skipped: the subtree still holds that layout's results, since nothing but the
    /// box's own content layout writes into its descendants (measuring writes nothing). A sizing layout (a flex item's
    /// height found before it is laid out again; Performance-Plan.md §9, S59) may also take the last sizing layout's results, which only
    /// the box itself holds: the layout that follows it puts the subtree right. Not a result of layout: comparisons of box
    /// trees leave it out.
    /// </remarks>
    internal struct LayoutMemo
    {
        public int MeasuredPass, MinContent, MaxContent;

        public ContentLayout Last, Sizing;

        public int DeferredPass;

        // The scroll range, from the laid-out tree; valid until the next layout resets the box.
        public bool RangeKnown;
        public int RangeX, RangeY;
    }

    /// <summary>
    /// A box of the box tree (UI-Engine-Plan.md §4.7): what an element (or anonymous content) generates, and its used
    /// values once laid out, in layout units. Positions are of the border box, relative to the parent box's border box.
    /// </summary>
    /// <remarks>
    /// Valid until the next <see cref="LayoutEngine.Layout"/>: each layout recycles the previous tree's boxes into the new
    /// one (Performance-Plan.md P5), so a box kept across a layout may describe another element, or nothing.
    /// </remarks>
    public sealed class LayoutBox
    {
        internal LayoutBox(BoxKind kind, Element element, ComputedStyle style, TextNode text = null) => Reset(kind, element, style, text);

        /// <summary>
        /// Makes the box as a new one for another place in the tree: every field as a new box has it, its lists emptied with
        /// their capacity kept. The one reset path of recycled boxes (Performance-Plan.md P5).
        /// </summary>
        /// <remarks>A field added to the box is reset here too, or <c>BoxRecyclingTests</c> fails.</remarks>
        /// <summary>
        /// For a block taken out of an inline box that held it (<c>BoxTreeBuilder.SplitAroundBlocks</c>), and for that
        /// inline's own box when an inline around it was broken too: the inline's box, whose element's rect takes this box's in.
        /// </summary>
        internal LayoutBox SplitInline;

        internal void Reset(BoxKind kind, Element element, ComputedStyle style, TextNode text)
        {
            Kind = kind;
            Element = element;
            Style = style;
            Text = text;
            Parent = null;
            Children.Clear();
            X = Y = Width = Height = 0;
            MarginTop = MarginRight = MarginBottom = MarginLeft = 0;
            BorderTop = BorderRight = BorderBottom = BorderLeft = 0;
            PaddingTop = PaddingRight = PaddingBottom = PaddingLeft = 0;
            CollapsedTop = CollapsedBottom = default;
            FirstBaseline = LastBaseline = -1;
            InlineContent = false;
            StaticX = StaticY = 0;
            CollapsesThrough = false;
            FloatsInside = false;
            SplitInline = null;
            _fragments?.Clear();
            _pieces?.Clear();
            _ellipses?.Clear();
            HiddenByEllipsis = false;
            Generated = Css.PseudoElement.None;
            StickyX = StickyY = 0;
            Replaced = false;
            ShowsDocument = false;
            Control = Dom.ControlKind.None;
            Placeholder = false;
            WhiteSpaceOverride = 0;
            ImageId = -1;
            IntrinsicWidth = IntrinsicHeight = 0;
            HintWidth = HintHeight = -1;
            ContentBlockSize = 0;
            OverflowToViewport = false;
            PaintFlags = 0;
            InkLeft = InkTop = InkRight = InkBottom = 0;
            TransformEntry = -1;
            RelativeX = RelativeY = 0;
            TablePart = TablePart.None;
            Grid = null;
            TableIndex = -1;
            Memo = default;
        }

        /// <summary>
        /// Fills every field with values a new box never has, for <see cref="LayoutEngine.PoisonRecycledBoxes"/>: a field
        /// <see cref="Reset"/> missed, or a box read after the layout that released it, then shows in the results.
        /// </summary>
        internal void Poison()
        {
            const int Garbage = -0x1BADB0;
            Kind = BoxKind.InlineBlock;
            Element = null;
            Style = null;
            Text = null;
            Parent = Poisoned;
            Children.Add(Poisoned);
            X = Y = Width = Height = Garbage;
            MarginTop = MarginRight = MarginBottom = MarginLeft = Garbage;
            BorderTop = BorderRight = BorderBottom = BorderLeft = Garbage;
            PaddingTop = PaddingRight = PaddingBottom = PaddingLeft = Garbage;
            CollapsedTop = CollapsedBottom = new CollapsedMargin(-Garbage, Garbage);
            FirstBaseline = LastBaseline = Garbage;
            InlineContent = true;
            StaticX = StaticY = Garbage;
            CollapsesThrough = true;
            FloatsInside = true;
            var fragment = new TextFragment(new LayoutRect(Garbage, Garbage, -Garbage, -Garbage), 0, 1);
            _fragments?.Add(fragment);
            _pieces?.Add(fragment.Rect);
            _ellipses?.Add(fragment);
            HiddenByEllipsis = true;
            Generated = Css.PseudoElement.After;
            StickyX = StickyY = Garbage;
            Replaced = true;
            ShowsDocument = true;
            Control = Dom.ControlKind.Checkbox;
            Placeholder = true;
            WhiteSpaceOverride = Css.CssKeywords.Pre;
            ImageId = Garbage;
            IntrinsicWidth = IntrinsicHeight = HintWidth = HintHeight = -Garbage;
            ContentBlockSize = Garbage;
            OverflowToViewport = true;
            PaintFlags = 0xFF;
            InkLeft = InkTop = InkRight = InkBottom = Garbage;
            TransformEntry = Garbage;
            RelativeX = RelativeY = Garbage;
            TablePart = TablePart.Column;
            Grid = null;
            TableIndex = Garbage;
            var content = new ContentLayout
            {
                Pass = Garbage, Height = Garbage, FirstBaseline = Garbage, LastBaseline = Garbage,
                ThroughTop = CollapsedTop, ThroughBottom = CollapsedBottom, CollapsesThrough = true,
            };
            Memo = new LayoutMemo
            {
                MeasuredPass = Garbage, Last = content, Sizing = content, DeferredPass = Garbage, RangeKnown = true, RangeX = Garbage, RangeY = Garbage,
            };
        }

        /// <summary>What a poisoned box's parent and children are: a box without style, which fails whoever reads it.</summary>
        private static readonly LayoutBox Poisoned = new LayoutBox(BoxKind.Block, null, null);

        public BoxKind Kind { get; internal set; }

        /// <summary>The element that generated the box; null for an anonymous box or a text run.</summary>
        public Element Element { get; private set; }
        public ComputedStyle Style { get; internal set; }
        public TextNode Text { get; private set; }
        public LayoutBox Parent { get; internal set; }
        public List<LayoutBox> Children { get; } = new List<LayoutBox>();

        public int X { get; internal set; }
        public int Y { get; internal set; }
        public int Width { get; internal set; }
        public int Height { get; internal set; }

        public int MarginTop { get; internal set; }
        public int MarginRight { get; internal set; }
        public int MarginBottom { get; internal set; }
        public int MarginLeft { get; internal set; }
        public int BorderTop { get; internal set; }
        public int BorderRight { get; internal set; }
        public int BorderBottom { get; internal set; }
        public int BorderLeft { get; internal set; }
        public int PaddingTop { get; internal set; }
        public int PaddingRight { get; internal set; }
        public int PaddingBottom { get; internal set; }
        public int PaddingLeft { get; internal set; }

        /// <summary>The box's top and bottom margins with those of its children that adjoin them.</summary>
        internal CollapsedMargin CollapsedTop;
        internal CollapsedMargin CollapsedBottom;

        /// <summary>
        /// The box's first and last baselines, from its border-box top; -1 when it has none (an atomic inline then sits on its
        /// bottom margin edge). A block container's are its first and last lines', in nested blocks too (CSS 2.1 §10.8.1); a
        /// flex container's are both its first line's (<see cref="FlexLayout.Layout"/>). Read the last through
        /// <see cref="BlockLayout.LastBaselineOf"/>, which applies the scroll container's rule.
        /// </summary>
        /// <remarks>Written by the box's content layout, and put back by a memoised repeat of it (<see cref="LayoutMemo"/>).</remarks>
        internal int FirstBaseline, LastBaseline;

        /// <summary>An inline-block (or other atomic box) whose children are inline content: laid out as lines.</summary>
        internal bool InlineContent;

        /// <summary>Where an out-of-flow box would have been in flow, relative to its parent box (CSS 2.1 §10.3.7's static position).</summary>
        internal int StaticX, StaticY;

        /// <summary>No border, padding, height or content: its top and bottom margins adjoin and collapse through it.</summary>
        internal bool CollapsesThrough;

        /// <summary>A float among the box's descendants (Web-Pages-Plan.md WE13): its layout places floats, so it is not memoised.</summary>
        internal bool FloatsInside;

        /// <summary>A text run's fragments, or an inline box's pieces, one per line it is on, relative to its container's border box.</summary>
        /// <remarks>Reading makes no list: most boxes have one of the two kinds, or neither (Performance-Plan.md P4).</remarks>
        internal ReadOnlySpan<TextFragment> Fragments => CollectionsMarshal.AsSpan(_fragments);
        internal ReadOnlySpan<LayoutRect> Pieces => CollectionsMarshal.AsSpan(_pieces);

        /// <summary>The lists to write into, made on first use.</summary>
        internal List<TextFragment> FragmentList => _fragments ??= new List<TextFragment>();
        internal List<LayoutRect> PieceList => _pieces ??= new List<LayoutRect>();
        private List<TextFragment> _fragments;
        private List<LayoutRect> _pieces;

        /// <summary>A block container's ellipses (text-overflow), one per line it cuts, relative to its border box; painted with its style.</summary>
        internal ReadOnlySpan<TextFragment> Ellipses => CollectionsMarshal.AsSpan(_ellipses);
        internal List<TextFragment> EllipsisList => _ellipses ??= new List<TextFragment>();
        private List<TextFragment> _ellipses;

        /// <summary>Empties the fragment and piece lists a layout fills, without making them.</summary>
        internal void ClearInlineGeometry()
        {
            _fragments?.Clear();
            _pieces?.Clear();
        }

        internal void ClearEllipses() => _ellipses?.Clear();

        /// <summary>The lazy lists made, how many of them stayed empty, and the text fragments, without making any (Performance-Plan.md P0's counters).</summary>
        internal (int Made, int Empty, int Fragments) LazyLists()
        {
            int made = 0, empty = 0;
            Count(_fragments?.Count);
            Count(_pieces?.Count);
            Count(_ellipses?.Count);
            return (made, empty, _fragments?.Count ?? 0);

            void Count(int? count)
            {
                if (count == null)
                    return;
                made++;
                if (count == 0)
                    empty++;
            }
        }

        internal bool HasEllipses => _ellipses is { Count: > 0 };

        /// <summary>An atomic inline text-overflow cut away: laid out, not painted.</summary>
        internal bool HiddenByEllipsis;

        /// <summary>
        /// The <c>::before</c> or <c>::after</c> this box is for: generated content of <see cref="Element"/>, styled by the
        /// element's pseudo-element style, never its principal box. <see cref="Css.PseudoElement.None"/> for the rest.
        /// </summary>
        internal Css.PseudoElement Generated;

        /// <summary>A sticky box's offset with nothing scrolled, in its page geometry (<see cref="LayoutEngine.BoxOf"/>) though not in <see cref="X"/>, <see cref="Y"/>.</summary>
        internal int StickyX, StickyY;

        /// <summary>
        /// A replaced element (<c>img</c>): no children; sized by its image's intrinsic size (0 when it has none), its
        /// <c>width</c> and <c>height</c> attributes as hints under CSS, and the image's ratio (CSS 2.1 §10.3.2, §10.6.2).
        /// </summary>
        internal bool Replaced;

        /// <summary>A frame element's replaced box (<c>iframe</c>): its content box shows a nested document (Mirror-Plan.md N1), painted as a frame command.</summary>
        internal bool ShowsDocument;

        /// <summary>A form control's box (Interaction-Plan.md U3.4): sized by its attributes where its width or height is auto.</summary>
        internal Dom.ControlKind Control;

        /// <summary>A text box holding a control's placeholder, painted in the placeholder's colour.</summary>
        internal bool Placeholder;

        /// <summary>
        /// The white-space keyword layout uses: a text field's internal text is <c>pre</c> whatever the field's computed
        /// <c>white-space</c> (Chromium's inner editor), else the style's.
        /// </summary>
        internal int WhiteSpace => WhiteSpaceOverride != 0 ? WhiteSpaceOverride : Style.WhiteSpace.Keyword;

        internal int WhiteSpaceOverride;
        internal int ImageId;
        internal int IntrinsicWidth, IntrinsicHeight;

        /// <summary>The height the box's content took at its last block layout, before its own height and limits applied: a flex column's content size suggestion (CSS Flexbox §4.5).</summary>
        internal int ContentBlockSize;

        /// <summary>
        /// The box's overflow is the viewport's (CSS Overflow 3 §3.3): the root's when it is not visible, else the body's
        /// (<see cref="BoxTreeBuilder"/> sets it); the box's own used overflow is then visible.
        /// </summary>
        internal bool OverflowToViewport;

        /// <summary>The used <c>overflow-x</c> keyword: the computed one, visible where it went to the viewport.</summary>
        internal int OverflowX => OverflowToViewport ? Css.CssKeywords.Visible : Style.OverflowX.Keyword;

        /// <summary>The used <c>overflow-y</c> keyword (<see cref="OverflowX"/>).</summary>
        internal int OverflowY => OverflowToViewport ? Css.CssKeywords.Visible : Style.OverflowY.Keyword;
        internal int HintWidth, HintHeight;

        /// <summary>The painter's classification of the box (Paint.Painter's flags): set for every box after a layout, then for the boxes of elements whose paint changed.</summary>
        internal byte PaintFlags;

        /// <summary>
        /// The painter's bounds of all that painting the box and its subtree can touch, in layout units from where the box is
        /// painted (its border box's corner; an inline box's or a text run's container's), so it can leave out what no
        /// scroller shows (Performance-Plan.md P15). Only grows between layouts.
        /// </summary>
        internal int InkLeft, InkTop, InkRight, InkBottom;

        /// <summary>
        /// The painter's entry for the box's transform in the last list it painted (<c>DisplayList.Transforms</c>), which a
        /// change of its transform alone rewrites (Performance-Plan.md P18); the painter checks it is the box's before use.
        /// </summary>
        internal int TransformEntry = -1;

        /// <summary>The offset relative positioning adds to where flow put the box.</summary>
        internal int RelativeX, RelativeY;

        /// <summary>The box's part in a table, <see cref="TablePart.None"/> outside one.</summary>
        internal TablePart TablePart;

        /// <summary>A table's structure and the geometry its last layout gave its grid; null for any other box.</summary>
        internal TableGrid Grid;

        /// <summary>A cell's index in its table's cells, a row's in its rows: -1 for any other box.</summary>
        internal int TableIndex = -1;

        /// <summary>What this pass already worked out for the box, so a repeat is not done again (<see cref="LayoutMemo"/>).</summary>
        internal LayoutMemo Memo;

        public int ContentLeft => BorderLeft + PaddingLeft;
        public int ContentTop => BorderTop + PaddingTop;
        public int ContentWidth => Width - BorderLeft - PaddingLeft - PaddingRight - BorderRight;
        public int ContentHeight => Height - BorderTop - PaddingTop - PaddingBottom - BorderBottom;

        public override string ToString() => $"{Kind} {Element?.Document.Atoms.Name(Element.Tag) ?? "(anonymous)"} {LayoutUnits.ToPixels(X)},{LayoutUnits.ToPixels(Y)} {LayoutUnits.ToPixels(Width)}x{LayoutUnits.ToPixels(Height)}";
    }
}
