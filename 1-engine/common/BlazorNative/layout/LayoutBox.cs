using System;
using System.Collections.Generic;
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
    /// What only some boxes have (Memory-Plan.md ME6): a relatively positioned box's offsets, a sticky box's offset, a
    /// replaced box's image and sizes, a control's white-space, a table part's index and grid, a split inline, ellipses and a
    /// transform's entry. Made on the first write of a value other than its default and kept by a recycled box until it
    /// becomes a text box, few of which have one (Memory-Plan.md ME11).
    /// </summary>
    internal sealed class BoxRare
    {
        public int StickyX, StickyY, RelativeX, RelativeY;
        public int WhiteSpaceOverride;
        public int ImageId = -1, IntrinsicWidth, IntrinsicHeight, HintWidth = -1, HintHeight = -1;
        public int TransformEntry = -1, TableIndex = -1;
        public TableGrid Grid;
        public LayoutBox SplitInline;
        public TextFragment[] Ellipses;
        public int EllipsisCount;

        public void Reset()
        {
            StickyX = StickyY = RelativeX = RelativeY = 0;
            WhiteSpaceOverride = 0;
            ImageId = HintWidth = HintHeight = -1;
            IntrinsicWidth = IntrinsicHeight = 0;
            TransformEntry = TableIndex = -1;
            Grid = null;
            SplitInline = null;
            LayoutBox.Empty(ref Ellipses, ref EllipsisCount, clear: true, keep: true);
        }
    }

    /// <summary>
    /// What a box's own layout leaves for the next look at it (Memory-Plan.md ME6): its memo, the margins collapsing through
    /// its edges, its content's block size and an out-of-flow box's static position. Made for boxes laid out or measured as
    /// blocks, never for text or inline boxes that stay such, and kept by a recycled box until it becomes one (Memory-Plan.md ME11).
    /// </summary>
    internal sealed class BoxWork
    {
        public LayoutMemo Memo;
        public CollapsedMargin CollapsedTop, CollapsedBottom;
        public int ContentBlockSize;
        public int StaticX, StaticY;

        public void Reset()
        {
            Memo = default;
            CollapsedTop = CollapsedBottom = default;
            ContentBlockSize = 0;
            StaticX = StaticY = 0;
        }
    }

    /// <summary>
    /// A box of the box tree (UI-Engine-Plan.md §4.7): what an element (or anonymous content) generates, and its used
    /// values once laid out, in layout units. Positions are of the border box, relative to the parent box's border box.
    /// </summary>
    /// <remarks>
    /// Valid until the next <see cref="LayoutEngine.Layout"/>: each layout recycles the previous tree's boxes into the new
    /// one (Performance-Plan.md P5), so a box kept across a layout may describe another element, or nothing. Rare fields live
    /// in <see cref="BoxRare"/>, a laid-out block's work in <see cref="BoxWork"/>, and lists in arrays grown from one item
    /// (Memory-Plan.md ME6): most boxes are text runs and leaves.
    /// </remarks>
    public sealed class LayoutBox
    {
        internal LayoutBox(BoxKind kind, Element element, ComputedStyle style, TextNode text = null) => Reset(kind, element, style, text);

        /// <summary>
        /// Makes the box as a new one for another place in the tree: every field as a new box has it, its lists emptied with
        /// their capacity kept unless it is more than four times what the box last used (Tech-Debt S62). The one reset path
        /// of recycled boxes (Performance-Plan.md P5).
        /// </summary>
        /// <remarks>A field added to the box is reset here too, or <c>BoxRecyclingTests</c> fails.</remarks>
        internal void Reset(BoxKind kind, Element element, ComputedStyle style, TextNode text)
        {
            Kind = kind;
            Element = element;
            Style = style;
            Text = text;
            Parent = null;
            Empty(ref _children, ref _childCount, clear: true, keep: kind != BoxKind.Text);
            X = Y = Width = Height = 0;
            MarginTop = MarginRight = MarginBottom = MarginLeft = 0;
            BorderTop = BorderRight = BorderBottom = BorderLeft = 0;
            PaddingTop = PaddingRight = PaddingBottom = PaddingLeft = 0;
            FirstBaseline = LastBaseline = -1;
            InlineContent = false;
            CollapsesThrough = false;
            FloatsInside = false;
            Empty(ref _fragments, ref _fragmentCount, clear: true, keep: kind == BoxKind.Text);
            Empty(ref _pieces, ref _pieceCount, clear: false, keep: kind == BoxKind.Inline);
            HiddenByEllipsis = false;
            Generated = Css.PseudoElement.None;
            Replaced = false;
            ShowsDocument = false;
            Control = Dom.ControlKind.None;
            Placeholder = false;
            OverflowToViewport = false;
            PaintFlags = 0;
            InkLeft = InkTop = InkRight = InkBottom = 0;
            TablePart = TablePart.None;
            if (kind != _rentedKind && kind is (BoxKind.Text or BoxKind.Inline))
            {
                _work = null;
                if (kind == BoxKind.Text)
                    _rare = null;
            }
            _rentedKind = kind;
            _rare?.Reset();
            _work?.Reset();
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
            AddChild(Poisoned);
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
            AddFragment(fragment);
            AddPiece(fragment.Rect);
            AddEllipsis(fragment);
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

        private BoxRare _rare;
        private BoxWork _work;

        // The kind the box was last made as: a box made as the same one again keeps its side objects, so an inline that turns
        // atomic (an image) or a control's text allocates none at each layout.
        private BoxKind _rentedKind;

        private BoxRare Rare => _rare ??= new BoxRare();
        private BoxWork Work => _work ??= new BoxWork();

        public BoxKind Kind { get; internal set; }

        /// <summary>The element that generated the box; null for an anonymous box or a text run.</summary>
        public Element Element { get; private set; }
        public ComputedStyle Style { get; internal set; }
        public TextNode Text { get; private set; }
        public LayoutBox Parent { get; internal set; }

        /// <summary>The box's children, in order.</summary>
        public ReadOnlySpan<LayoutBox> Children => new ReadOnlySpan<LayoutBox>(_children, 0, _childCount);

        /// <summary>The children to reorder in place (<c>order</c>).</summary>
        internal Span<LayoutBox> ChildrenToReorder => new Span<LayoutBox>(_children, 0, _childCount);

        internal void AddChild(LayoutBox child) => Append(ref _children, ref _childCount, child);

        internal void ClearChildren()
        {
            Array.Clear(_children ?? [], 0, _childCount);
            _childCount = 0;
        }

        private LayoutBox[] _children;
        private int _childCount;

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
        internal CollapsedMargin CollapsedTop
        {
            get => _work?.CollapsedTop ?? default;
            set { if (value != default || _work != null) Work.CollapsedTop = value; }
        }

        internal CollapsedMargin CollapsedBottom
        {
            get => _work?.CollapsedBottom ?? default;
            set { if (value != default || _work != null) Work.CollapsedBottom = value; }
        }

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
        internal int StaticX
        {
            get => _work?.StaticX ?? 0;
            set { if (value != 0 || _work != null) Work.StaticX = value; }
        }

        internal int StaticY
        {
            get => _work?.StaticY ?? 0;
            set { if (value != 0 || _work != null) Work.StaticY = value; }
        }

        /// <summary>No border, padding, height or content: its top and bottom margins adjoin and collapse through it.</summary>
        internal bool CollapsesThrough;

        /// <summary>A float among the box's descendants (Web-Pages-Plan.md WE13): its layout places floats, so it is not memoised.</summary>
        internal bool FloatsInside;

        /// <summary>
        /// For a block taken out of an inline box that held it (<c>BoxTreeBuilder.SplitAroundBlocks</c>), and for that
        /// inline's own box when an inline around it was broken too: the inline's box, whose element's rect takes this box's in.
        /// </summary>
        internal LayoutBox SplitInline
        {
            get => _rare?.SplitInline;
            set { if (value != null || _rare != null) Rare.SplitInline = value; }
        }

        /// <summary>A text run's fragments, or an inline box's pieces, one per line it is on, relative to its container's border box.</summary>
        internal ReadOnlySpan<TextFragment> Fragments => new ReadOnlySpan<TextFragment>(_fragments, 0, _fragmentCount);
        internal ReadOnlySpan<LayoutRect> Pieces => new ReadOnlySpan<LayoutRect>(_pieces, 0, _pieceCount);

        /// <summary>The fragments and pieces to move in place.</summary>
        internal Span<TextFragment> FragmentsToMove => new Span<TextFragment>(_fragments, 0, _fragmentCount);
        internal Span<LayoutRect> PiecesToMove => new Span<LayoutRect>(_pieces, 0, _pieceCount);

        internal void AddFragment(in TextFragment fragment) => Append(ref _fragments, ref _fragmentCount, fragment);
        internal void AddPiece(LayoutRect piece) => Append(ref _pieces, ref _pieceCount, piece);

        private TextFragment[] _fragments;
        private LayoutRect[] _pieces;
        private int _fragmentCount, _pieceCount;

        /// <summary>A block container's ellipses (text-overflow), one per line it cuts, relative to its border box; painted with its style.</summary>
        internal ReadOnlySpan<TextFragment> Ellipses => _rare == null ? default : new ReadOnlySpan<TextFragment>(_rare.Ellipses, 0, _rare.EllipsisCount);
        internal Span<TextFragment> EllipsesToMove => _rare == null ? default : new Span<TextFragment>(_rare.Ellipses, 0, _rare.EllipsisCount);
        internal void AddEllipsis(in TextFragment ellipsis) => Append(ref Rare.Ellipses, ref Rare.EllipsisCount, ellipsis);

        /// <summary>Empties the fragment and piece lists a layout fills.</summary>
        internal void ClearInlineGeometry()
        {
            Array.Clear(_fragments ?? [], 0, _fragmentCount);
            _fragmentCount = _pieceCount = 0;
        }

        internal void ClearEllipses()
        {
            if (_rare != null)
            {
                Array.Clear(_rare.Ellipses ?? [], 0, _rare.EllipsisCount);
                _rare.EllipsisCount = 0;
            }
        }

        /// <summary>The fragment, piece and ellipsis arrays made, how many of them are empty, and the text fragments (Performance-Plan.md P0's counters).</summary>
        internal (int Made, int Empty, int Fragments) LazyLists()
        {
            int made = 0, empty = 0;
            Count(_fragments, _fragmentCount);
            Count(_pieces, _pieceCount);
            Count(_rare?.Ellipses, _rare?.EllipsisCount ?? 0);
            return (made, empty, _fragmentCount);

            void Count(Array array, int count)
            {
                if (array == null)
                    return;
                made++;
                if (count == 0)
                    empty++;
            }
        }

        internal bool HasEllipses => _rare is { EllipsisCount: > 0 };

        /// <summary>Appends to a list kept as an array and a count, growing it from one item by doubling.</summary>
        private static void Append<T>(ref T[] items, ref int count, in T item)
        {
            if (items == null || count == items.Length)
                Array.Resize(ref items, Math.Max(1, 2 * count));
            items[count++] = item;
        }

        /// <summary>
        /// Empties a list kept as an array and a count for the box's next use, clearing what it references: the array goes
        /// where the box's next kind keeps no such list (<paramref name="keep"/>), and one more than four times larger than its
        /// last use (and over 4) falls to twice that use, or to none (Tech-Debt S62).
        /// </summary>
        internal static void Empty<T>(ref T[] items, ref int count, bool clear, bool keep)
        {
            if (items == null)
                return;
            if (!keep)
                items = null;
            else if (items.Length > 4 && items.Length > 4 * count)
                items = count == 0 ? null : new T[2 * count];
            else if (clear)
                Array.Clear(items, 0, count);
            count = 0;
        }

        /// <summary>An atomic inline text-overflow cut away: laid out, not painted.</summary>
        internal bool HiddenByEllipsis;

        /// <summary>
        /// The <c>::before</c> or <c>::after</c> this box is for: generated content of <see cref="Element"/>, styled by the
        /// element's pseudo-element style, never its principal box. <see cref="Css.PseudoElement.None"/> for the rest.
        /// </summary>
        internal Css.PseudoElement Generated;

        /// <summary>A sticky box's offset with nothing scrolled, in its page geometry (<see cref="LayoutEngine.BoxOf"/>) though not in <see cref="X"/>, <see cref="Y"/>.</summary>
        internal int StickyX
        {
            get => _rare?.StickyX ?? 0;
            set { if (value != 0 || _rare != null) Rare.StickyX = value; }
        }

        internal int StickyY
        {
            get => _rare?.StickyY ?? 0;
            set { if (value != 0 || _rare != null) Rare.StickyY = value; }
        }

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

        internal int WhiteSpaceOverride
        {
            get => _rare?.WhiteSpaceOverride ?? 0;
            set { if (value != 0 || _rare != null) Rare.WhiteSpaceOverride = value; }
        }

        internal int ImageId
        {
            get => _rare?.ImageId ?? -1;
            set { if (value != -1 || _rare != null) Rare.ImageId = value; }
        }

        internal int IntrinsicWidth
        {
            get => _rare?.IntrinsicWidth ?? 0;
            set { if (value != 0 || _rare != null) Rare.IntrinsicWidth = value; }
        }

        internal int IntrinsicHeight
        {
            get => _rare?.IntrinsicHeight ?? 0;
            set { if (value != 0 || _rare != null) Rare.IntrinsicHeight = value; }
        }

        /// <summary>The height the box's content took at its last block layout, before its own height and limits applied: a flex column's content size suggestion (CSS Flexbox §4.5).</summary>
        internal int ContentBlockSize
        {
            get => _work?.ContentBlockSize ?? 0;
            set { if (value != 0 || _work != null) Work.ContentBlockSize = value; }
        }

        /// <summary>
        /// The box's overflow is the viewport's (CSS Overflow 3 §3.3): the root's when it is not visible, else the body's
        /// (<see cref="BoxTreeBuilder"/> sets it); the box's own used overflow is then visible.
        /// </summary>
        internal bool OverflowToViewport;

        /// <summary>The used <c>overflow-x</c> keyword: the computed one, visible where it went to the viewport.</summary>
        internal int OverflowX => OverflowToViewport ? Css.CssKeywords.Visible : Style.OverflowX.Keyword;

        /// <summary>The used <c>overflow-y</c> keyword (<see cref="OverflowX"/>).</summary>
        internal int OverflowY => OverflowToViewport ? Css.CssKeywords.Visible : Style.OverflowY.Keyword;

        internal int HintWidth
        {
            get => _rare?.HintWidth ?? -1;
            set { if (value != -1 || _rare != null) Rare.HintWidth = value; }
        }

        internal int HintHeight
        {
            get => _rare?.HintHeight ?? -1;
            set { if (value != -1 || _rare != null) Rare.HintHeight = value; }
        }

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
        internal int TransformEntry
        {
            get => _rare?.TransformEntry ?? -1;
            set { if (value != -1 || _rare != null) Rare.TransformEntry = value; }
        }

        /// <summary>The offset relative positioning adds to where flow put the box.</summary>
        internal int RelativeX
        {
            get => _rare?.RelativeX ?? 0;
            set { if (value != 0 || _rare != null) Rare.RelativeX = value; }
        }

        internal int RelativeY
        {
            get => _rare?.RelativeY ?? 0;
            set { if (value != 0 || _rare != null) Rare.RelativeY = value; }
        }

        /// <summary>The box's part in a table, <see cref="TablePart.None"/> outside one.</summary>
        internal TablePart TablePart;

        /// <summary>A table's structure and the geometry its last layout gave its grid; null for any other box.</summary>
        internal TableGrid Grid
        {
            get => _rare?.Grid;
            set { if (value != null || _rare != null) Rare.Grid = value; }
        }

        /// <summary>A cell's index in its table's cells, a row's in its rows: -1 for any other box.</summary>
        internal int TableIndex
        {
            get => _rare?.TableIndex ?? -1;
            set { if (value != -1 || _rare != null) Rare.TableIndex = value; }
        }

        /// <summary>What this pass already worked out for the box, so a repeat is not done again (<see cref="LayoutMemo"/>).</summary>
        /// <remarks>Makes the box's <see cref="BoxWork"/>: ask only of a box laid out or measured as a block.</remarks>
        internal ref LayoutMemo Memo => ref Work.Memo;

        /// <summary>Forgets the content layouts the memo holds, without making one.</summary>
        internal void ForgetContentLayouts()
        {
            if (_work != null)
                _work.Memo.Last.Pass = _work.Memo.Sizing.Pass = 0;
        }

        public int ContentLeft => BorderLeft + PaddingLeft;
        public int ContentTop => BorderTop + PaddingTop;
        public int ContentWidth => Width - BorderLeft - PaddingLeft - PaddingRight - BorderRight;
        public int ContentHeight => Height - BorderTop - PaddingTop - PaddingBottom - BorderBottom;

        public override string ToString() => $"{Kind} {Element?.Document.Atoms.Name(Element.Tag) ?? "(anonymous)"} {LayoutUnits.ToPixels(X)},{LayoutUnits.ToPixels(Y)} {LayoutUnits.ToPixels(Width)}x{LayoutUnits.ToPixels(Height)}";
    }
}
