using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// A piece of a text node on one line: where it lies in the page, which characters of the node it shows, and the
    /// glyphs that show them, in <see cref="Font"/> at <see cref="Size"/> px from the left of <see cref="Rect"/> on a
    /// baseline <see cref="Ascent"/> below its top.
    /// </summary>
    public readonly record struct TextFragment(LayoutRect Rect, int Start, int End)
    {
        /// <summary>Laid out but not painted: text-overflow shows a copy cut short in its place.</summary>
        public bool Hidden { get; init; }

        public int Font { get; init; }
        public float Size { get; init; }
        public int Ascent { get; init; }
        public ArraySegment<TextGlyph> Glyphs { get; init; }
    }

    /// <summary>
    /// Inline formatting (CSS 2.1 §10.8, CSS Text 3; UI-Engine-Plan.md §4.7): white space processed, runs shaped once,
    /// lines broken greedily at UAX #14 opportunities, line boxes from each inline box's ascent, descent and leading,
    /// text aligned. Geometry follows Chromium's rounding: text widths round up to 1/64 px, half-leading down to whole pixels.
    /// </summary>
    internal sealed class InlineLayout(LayoutEngine engine)
    {
        private enum ItemKind : byte
        {
            Text,
            Open,
            Close,
            Atomic,
            ForcedBreak,

            /// <summary>An absolutely or fixed positioned box: no room on the line, its static position taken from where it falls.</summary>
            OutOfFlow,
        }

        /// <summary>
        /// One item of a container's inline content. A text item covers [Start, End) of the container's processed text,
        /// with each character's offset into its text node, and the advance before each character (shaped once).
        /// </summary>
        private sealed class Item
        {
            public ItemKind Kind;
            public LayoutBox Box;               // the text run, inline box or atomic inline
            public ComputedStyle Style;
            public int Start, End;
            public int BreakSource;              // a forced break's offset in its text node
            public float[] Prefix;              // Prefix[PrefixStart + i]: advance of characters Start..Start+i
            public int PrefixStart;
            public FontMetrics Metrics;
            public int Font;
            public ArraySegment<TextGlyph> Glyphs;
            public int ClusterBase;             // Glyphs' cluster of the item's first character (Start)
            public int InlineStart, InlineEnd;  // an inline box's margin, border and padding at its start and end
            public int OpenStart;               // a close's: where its box opened (an empty box closes on the line it opens on)
            public bool Deferred;               // an out-of-flow item's: handed to positioned layout by this layout
        }

        private readonly List<Item> _items = new List<Item>();
        // The container's processed text, kept across calls rather than made a string per container.
        private char[] _text = new char[256];
        private int _textLength;
        private readonly List<int> _sourceOffsets = new List<int>();
        private List<BreakOpportunity> _breaks = new List<BreakOpportunity>();
        private List<BreakOpportunity> _merged = new List<BreakOpportunity>();

        // Per-run white-space (Tech-Debt E25): whether the container's white-space wraps, whether any run or inline box's
        // differs, whether the last space kept was in a run that does not wrap, and soft wrap opportunities UAX #14 does not
        // give (positions, ascending once sorted).
        private bool _containerWraps, _mixedWrap, _keptSpaceNoWrap;
        private readonly List<int> _extraBreaks = new List<int>();

        /// <summary>
        /// Lays out <paramref name="box"/>'s inline content <paramref name="width"/> wide, in a content box
        /// <paramref name="definiteHeight"/> high (-1 when indefinite) for its atomic inlines' percentage heights; returns the
        /// content height.
        /// </summary>
        /// <remarks>Each call works on state of its own: an inline-block's content is laid out while its line is.</remarks>
        public int Layout(LayoutBox box, int width, int definiteHeight)
        {
            InlineLayout work = Rent();
            try
            {
                ReadOnlySpan<char> text = work.Prepare(box, width);
                foreach (Item item in work._items)
                {
                    item.Box.ClearInlineGeometry();
                    item.Box.HiddenByEllipsis = false;
                }
                box.ClearEllipses();
                return work.BreakLines(box, text, width, definiteHeight);
            }
            finally
            {
                _free.Add(work);
            }
        }

        // Workers, one per level of nesting (an inline-block's content is laid out while its line is), reused with their buffers.
        private readonly List<InlineLayout> _free = new List<InlineLayout>();

        private InlineLayout Rent()
        {
            if (_free.Count == 0)
                return new InlineLayout(engine);
            InlineLayout work = _free[^1];
            _free.RemoveAt(_free.Count - 1);
            return work;
        }

        private readonly List<Item> _itemPool = new List<Item>();
        private int _itemsUsed;
        private readonly List<Placed> _placedPool = new List<Placed>();
        private int _placedUsed;
        private float[] _prefix = new float[1024];
        private int _prefixUsed;
        private readonly List<Placed> _line = new List<Placed>();
        private readonly Dictionary<LayoutBox, (int Left, int Right)> _inlineBoxes = new Dictionary<LayoutBox, (int, int)>();

        private Item NewItem(ItemKind kind, LayoutBox box, int start, int end)
        {
            if (_itemsUsed == _itemPool.Count)
                _itemPool.Add(new Item());
            Item item = _itemPool[_itemsUsed++];
            (item.Kind, item.Box, item.Style, item.Start, item.End) = (kind, box, box.Style, start, end);
            (item.BreakSource, item.Prefix, item.PrefixStart, item.Glyphs, item.ClusterBase, item.InlineStart, item.InlineEnd, item.OpenStart) = (0, null, 0, default, 0, 0, 0, 0);
            item.Deferred = false;
            return item;
        }

        private Placed NewPlaced(Item item, int from, int to, int x, int width)
        {
            if (_placedUsed == _placedPool.Count)
                _placedPool.Add(new Placed());
            Placed placed = _placedPool[_placedUsed++];
            (placed.Item, placed.From, placed.To, placed.X, placed.Width) = (item, from, to, x, width);
            return placed;
        }

        /// <param name="containingWidth">What inline boxes' percentage margins and padding refer to: the content width, 0 when measuring.</param>
        /// <param name="intrinsic">Measuring min-content: word-break: break-word's cuts count as break opportunities (CSS Text 3 §5.5).</param>
        private ReadOnlySpan<char> Prepare(LayoutBox box, int containingWidth, bool intrinsic = false)
        {
            _items.Clear();
            _textLength = 0;
            _sourceOffsets.Clear();
            _itemsUsed = _placedUsed = _prefixUsed = 0;
            _containerWraps = Wraps(box.WhiteSpace);
            _mixedWrap = _keptSpaceNoWrap = false;
            _extraBreaks.Clear();
            bool collapseSpace = true;
            Collect(box, containingWidth, ref collapseSpace);
            ReadOnlySpan<char> text = _text.AsSpan(0, _textLength);
            Shape(text);
            FindBreaks(text);
            // break-all, and anywhere as Chromium lays it out, break between any two characters; word-break: break-word's
            // cuts count for min-content only.
            int wordBreak = box.Style.WordBreak.Keyword;
            if (wordBreak == CssKeywords.BreakAll || box.Style.OverflowWrap.Keyword == CssKeywords.Anywhere || (intrinsic && wordBreak == CssKeywords.BreakWord))
                BreakEverywhere(text);
            if (!_containerWraps || _mixedWrap)
                KeepWrappingBreaks(text);
            return text;
        }

        private static bool Wraps(int whiteSpace) => whiteSpace is not (CssKeywords.Nowrap or CssKeywords.Pre);

        private static bool IsBreakableSpace(char c) => c is ' ' or '\t';

        /// <summary>
        /// The white-space a text run breaks by: its own, but a list marker's text, kept <c>pre</c> for its spaces, breaks
        /// by its marker's style, as Chromium breaks after an inside marker.
        /// </summary>
        private static int BreakingWhiteSpace(LayoutBox run)
            => run.Parent?.Generated == PseudoElement.Marker ? run.Parent.WhiteSpace : run.WhiteSpace;

        /// <summary>Whether the white-space in effect at a content item allows soft wrapping: a text run's, an atomic inline's parent's.</summary>
        private static bool ItemWraps(Item item) => item.Kind switch
        {
            ItemKind.Text => Wraps(BreakingWhiteSpace(item.Box)),
            ItemKind.Atomic => Wraps(item.Box.Parent.WhiteSpace),
            _ => true,
        };

        /// <summary>
        /// Keeps the soft wrap opportunities that the white-space of the runs around them allows (CSS Text 3 §5.1), as
        /// Chromium 158's line breaker decides them (54-inline-white-space.html; Engineering-Notes "Inline white-space"):
        /// <list type="bullet">
        /// <item>an opportunity counts when the run or atomic inline before it wraps: after a space, the run of the last
        /// space kept;</item>
        /// <item>after a run that does not wrap and does not end in a space, it counts when an inline box closing there
        /// leaves a parent that wraps;</item>
        /// <item>a wrapping inline box closing before a space adds one before that space, unless an inline box opens right
        /// after it, or the parent preserves spaces and wraps (pre-wrap, break-spaces) and no space comes before;</item>
        /// <item>a space collapsed in a wrapping run after a kept space of one that does not wrap adds one after the kept
        /// space (noted while collecting).</item>
        /// </list>
        /// Forced breaks always count.
        /// </summary>
        private void KeepWrappingBreaks(ReadOnlySpan<char> text)
        {
            List<Item> items = _items;
            List<int> extra = _extraBreaks;
            bool sorted = true;
            if (_mixedWrap)
            {
                for (int j = 0; j < items.Count; j++)
                {
                    Item close = items[j];
                    int p = close.Start;
                    if (close.Kind != ItemKind.Close || p == 0 || p >= text.Length || !IsBreakableSpace(text[p]) || !Wraps(close.Box.WhiteSpace))
                        continue;
                    if (j + 1 < items.Count && items[j + 1].Kind == ItemKind.Open)
                        continue;
                    if (close.Box.Parent.WhiteSpace is CssKeywords.PreWrap or CssKeywords.BreakSpaces && !IsBreakableSpace(text[p - 1]))
                        continue;
                    sorted &= extra.Count == 0 || extra[^1] <= p;
                    extra.Add(p);
                }
            }
            if (!sorted)
                extra.Sort();
            List<BreakOpportunity> kept = _merged;
            kept.Clear();
            int next = 0, holder = 0;
            foreach (BreakOpportunity opportunity in _breaks)
            {
                int position = opportunity.Position;
                for (; next < extra.Count && extra[next] < position; next++)
                    AddExtra(kept, extra[next], text.Length);
                bool added = false;
                for (; next < extra.Count && extra[next] == position; next++)
                    added = true;
                if (opportunity.Mandatory || added || (_mixedWrap && Allowed(position, ref holder, text)))
                    kept.Add(opportunity);
            }
            for (; next < extra.Count; next++)
                AddExtra(kept, extra[next], text.Length);
            (_breaks, _merged) = (kept, _breaks);
        }

        private static void AddExtra(List<BreakOpportunity> kept, int position, int length)
        {
            if (position > 0 && position < length && (kept.Count == 0 || kept[^1].Position != position))
                kept.Add(new BreakOpportunity(position, false));
        }

        /// <summary>
        /// Whether a UAX #14 opportunity at <paramref name="position"/> is a soft wrap opportunity under the runs' white-space;
        /// <paramref name="holder"/> is a cursor over the items, for positions asked in increasing order.
        /// </summary>
        private bool Allowed(int position, ref int holder, ReadOnlySpan<char> text)
        {
            List<Item> items = _items;
            while (holder < items.Count && (items[holder].Kind is ItemKind.Open or ItemKind.Close or ItemKind.OutOfFlow || items[holder].End < position))
                holder++;
            if (holder == items.Count)
                return false;
            Item before = items[holder];
            if (ItemWraps(before))
                return true;
            if (before.End != position || IsBreakableSpace(text[position - 1]))
                return false;
            for (int j = holder + 1; j < items.Count && items[j].Kind is ItemKind.Open or ItemKind.Close or ItemKind.OutOfFlow; j++)
            {
                Item close = items[j];
                if (close.Kind == ItemKind.Close && !Wraps(close.Box.WhiteSpace) && Wraps(close.Box.Parent.WhiteSpace))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The content's min-content width (its widest piece between break opportunities) and max-content width (its widest
        /// line with only forced breaks), trailing spaces hanging, inline box edges and atomic inlines included.
        /// </summary>
        public (int Min, int Max) IntrinsicWidths(LayoutBox box)
        {
            InlineLayout work = Rent();
            try
            {
                return work.Intrinsic(box);
            }
            finally
            {
                _free.Add(work);
            }
        }

        private (int Min, int Max) Intrinsic(LayoutBox box)
        {
            ReadOnlySpan<char> text = Prepare(box, 0, intrinsic: true);
            List<Item> items = _items;
            int max = 0, line = 0, min = 0, piece = 0;
            int nextBreak = 0;
            // A piece after a soft wrap opportunity before a space starts past the collapsible spaces, as a line would.
            int pieceStart = 0;
            // Each item ends the pieces at the break opportunities in (Start, End]: an atomic inline, one character, at the
            // break after it (UAX #14 breaks around U+FFFC).
            for (int index = 0; index < items.Count; index++)
            {
                Item item = items[index];
                switch (item.Kind)
                {
                    case ItemKind.Open:
                        line += item.InlineStart;
                        piece += item.InlineStart;
                        continue;
                    case ItemKind.Close:
                        line += item.InlineEnd;
                        piece += item.InlineEnd;
                        continue;
                    case ItemKind.OutOfFlow:
                        continue;
                    case ItemKind.ForcedBreak:
                        max = Math.Max(max, line);
                        min = Math.Max(min, piece);
                        line = piece = 0;
                        pieceStart = item.End;
                        continue;
                    case ItemKind.Atomic:
                    {
                        (int atomMin, int atomMax) = engine.Block.OuterIntrinsicWidths(item.Box);
                        line += atomMax;
                        piece += atomMin;
                        while (nextBreak < _breaks.Count && _breaks[nextBreak].Position <= item.Start)
                            nextBreak++;
                        if (nextBreak < _breaks.Count && _breaks[nextBreak].Position == item.End)
                        {
                            min = Math.Max(min, piece);
                            piece = 0;
                            pieceStart = item.End;
                            nextBreak++;
                        }
                        continue;
                    }
                }
                int from = item.Start;
                while (nextBreak < _breaks.Count && _breaks[nextBreak].Position <= from)
                    nextBreak++;
                for (; nextBreak < _breaks.Count && _breaks[nextBreak].Position <= item.End; nextBreak++)
                {
                    int position = _breaks[nextBreak].Position;
                    from = SkipLeadingSpaces(item, from, ref pieceStart, position, text);
                    piece += TextWidth(item, from, position);
                    min = Math.Max(min, piece - TrailingSpaces(item, from, position, text));
                    piece = 0;
                    from = pieceStart = position;
                }
                from = SkipLeadingSpaces(item, from, ref pieceStart, item.End, text);
                piece += TextWidth(item, from, item.End);
                line += TextWidth(item, item.Start, item.End);
                if (index == items.Count - 1 || items[index + 1].Kind == ItemKind.ForcedBreak)
                    line -= TrailingSpaces(item, item.Start, item.End, text);
            }
            max = Math.Max(max, line);
            min = Math.Max(min, piece);
            return (Math.Min(min, max), max);
        }

        /// <summary>
        /// Past a text item's collapsible spaces at the start of a piece (<paramref name="pieceStart"/>, moved past them),
        /// up to <paramref name="end"/>; <paramref name="from"/> otherwise.
        /// </summary>
        private static int SkipLeadingSpaces(Item item, int from, ref int pieceStart, int end, ReadOnlySpan<char> text)
        {
            if (from != pieceStart || !Collapsible(item))
                return from;
            while (from < end && text[from] == ' ')
                from++;
            return pieceStart = from;
        }

        // ---- items and white space ----

        private void Collect(LayoutBox container, int containingWidth, ref bool afterSpace)
        {
            foreach (LayoutBox child in container.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                {
                    _items.Add(NewItem(ItemKind.OutOfFlow, child, _textLength, _textLength));
                    continue;
                }
                switch (child.Kind)
                {
                    case BoxKind.Text:
                        AddText(child, ref afterSpace);
                        break;
                    case BoxKind.Inline:
                        _mixedWrap |= Wraps(child.WhiteSpace) != _containerWraps;
                        BlockLayout.BoxModel(child, containingWidth);
                        Item open = NewItem(ItemKind.Open, child, _textLength, _textLength);
                        open.InlineStart = child.MarginLeft + child.BorderLeft + child.PaddingLeft;
                        if (child.Generated == PseudoElement.Marker)
                            open.InlineStart = MarkerMargins(child);
                        _items.Add(open);
                        if (child.Element?.Tag == KnownAtoms.Br)
                        {
                            _items.Add(NewItem(ItemKind.ForcedBreak, child, _textLength, _textLength + 1));
                            Append('\n');
                            _sourceOffsets.Add(-1);
                            afterSpace = true;
                            _keptSpaceNoWrap = false;
                        }
                        Collect(child, containingWidth, ref afterSpace);
                        Item close = NewItem(ItemKind.Close, child, _textLength, _textLength);
                        close.InlineEnd = child.PaddingRight + child.BorderRight + child.MarginRight;
                        close.OpenStart = open.Start;
                        _items.Add(close);
                        break;
                    default:
                        // An atomic inline (inline-block): a replaced character in the text for breaking, laid out as a block.
                        _items.Add(NewItem(ItemKind.Atomic, child, _textLength, _textLength + 1));
                        _mixedWrap |= Wraps(container.WhiteSpace) != _containerWraps;
                        Append('￼');
                        _sourceOffsets.Add(-1);
                        afterSpace = _keptSpaceNoWrap = false;
                        break;
                }
            }
        }

        /// <summary>CSS Text 3 §4.1: in normal, nowrap and pre-line, runs of spaces (and line breaks, except in pre-line) become one space, dropped after another.</summary>
        private void AddText(LayoutBox run, ref bool afterSpace)
        {
            int whiteSpace = run.WhiteSpace;
            bool preserveSpaces = whiteSpace is CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces;
            bool preserveBreaks = preserveSpaces || whiteSpace == CssKeywords.PreLine;
            bool wraps = Wraps(BreakingWhiteSpace(run));
            _mixedWrap |= wraps != _containerWraps;
            Item item = NewItem(ItemKind.Text, run, _textLength, _textLength);
            string data = run.Text.Data;
            int transform = run.Style.TextTransform.Keyword;
            for (int i = 0; i < data.Length; i++)
            {
                char c = data[i];
                if (c == '\n' && preserveBreaks)
                {
                    // A preserved line break ends the line: the text so far is one item, the break another.
                    Close(item);
                    Item forced = NewItem(ItemKind.ForcedBreak, run, _textLength, _textLength + 1);
                    forced.BreakSource = i;
                    _items.Add(forced);
                    Append('\n');
                    _sourceOffsets.Add(i);
                    item = NewItem(ItemKind.Text, run, _textLength, _textLength);
                    afterSpace = true;
                    _keptSpaceNoWrap = false;
                    continue;
                }
                if (!preserveSpaces && c is ' ' or '\t' or '\n')
                {
                    if (afterSpace)
                    {
                        // A collapsed space keeps its soft wrap opportunity: Chromium makes one after the space it
                        // collapsed into when that one does not wrap and this one does.
                        if (wraps && _keptSpaceNoWrap)
                        {
                            _extraBreaks.Add(_textLength);
                            _keptSpaceNoWrap = false;
                        }
                        continue;
                    }
                    c = ' ';
                    afterSpace = true;
                    _keptSpaceNoWrap = !wraps;
                }
                else
                {
                    afterSpace = _keptSpaceNoWrap = false;
                    if (transform != CssKeywords.None)
                        c = Transform(c, transform);
                }
                Append(c);
                _sourceOffsets.Add(i);
            }
            Close(item);
        }

        /// <summary>
        /// text-transform on one character (CSS Text 3 §2.1), by the invariant culture's case mapping, one character for one
        /// (ß stays ß, where CSS makes SS). capitalize raises the first letter of each word: one after anything but a letter,
        /// a digit or an apostrophe, in the processed text so far, across elements.
        /// </summary>
        private char Transform(char c, int transform)
        {
            switch (transform)
            {
                case CssKeywords.Uppercase:
                    return char.ToUpperInvariant(c);
                case CssKeywords.Lowercase:
                    return char.ToLowerInvariant(c);
                case CssKeywords.Capitalize:
                    char before = _textLength > 0 ? _text[_textLength - 1] : ' ';
                    return char.IsLetterOrDigit(before) || before is '\'' or '\u2019' ? c : char.ToUpperInvariant(c);
                default:
                    return c;
            }
        }

        private void Append(char c)
        {
            if (_textLength == _text.Length)
                Array.Resize(ref _text, _text.Length * 2);
            _text[_textLength++] = c;
        }

        private void Close(Item item)
        {
            item.End = _textLength;
            if (item.End > item.Start)
                _items.Add(item);
        }

        // ---- shaping ----

        /// <summary>
        /// A break opportunity between every two characters of text (word-break: break-all), besides those UAX #14 found;
        /// never inside a surrogate pair, nor next to an atomic inline or a forced break.
        /// </summary>
        private void BreakEverywhere(ReadOnlySpan<char> text)
        {
            List<BreakOpportunity> merged = _merged;
            merged.Clear();
            int next = 0;
            for (int position = 1; position <= text.Length; position++)
            {
                while (next < _breaks.Count && _breaks[next].Position < position)
                    merged.Add(_breaks[next++]);
                if (next < _breaks.Count && _breaks[next].Position == position)
                    merged.Add(_breaks[next++]);
                else if (position < text.Length && !char.IsLowSurrogate(text[position]) && text[position - 1] is not ('\n' or '\uFFFC') && text[position] is not ('\n' or '\uFFFC'))
                    merged.Add(new BreakOpportunity(position, false));
            }
            while (next < _breaks.Count)
                merged.Add(_breaks[next++]);
            (_breaks, _merged) = (merged, _breaks);
        }

        /// <summary>
        /// overflow-wrap: break-word or anywhere (or word-break: break-word): a line whose only piece is wider than the line is
        /// cut at the last character that fits, keeping at least one. Returns where the line ends.
        /// </summary>
        private int CutOverflowingWord(LayoutBox box, int start, int end, int available, ReadOnlySpan<char> text)
        {
            if (box.Style.OverflowWrap.Keyword == CssKeywords.Normal && box.Style.WordBreak.Keyword != CssKeywords.BreakWord)
                return end;
            BeginWidth(start);
            if (WidthTo(end, text) <= available)
                return end;
            if (_mixedWrap)
                return CutWrappingRuns(start, end, available, text);
            if (end - 1 <= start + 1)
                return end - 1 > start ? end - 1 : end;
            // The last cut after the first character that fits and splits no surrogate pair, else after the first character;
            // widths are not monotonic (kerning), so every cut is tried, from the start with a running width.
            int last = start + 1;
            BeginWidth(start);
            for (int cut = start + 2; cut < end; cut++)
            {
                if (!char.IsLowSurrogate(text[cut]) && WidthTo(cut, text) <= available)
                    last = cut;
            }
            return last;
        }

        /// <summary><see cref="CutOverflowingWord"/> among runs of several white-space values: a cut only inside text that wraps.</summary>
        private int CutWrappingRuns(int start, int end, int available, ReadOnlySpan<char> text)
        {
            int first = -1, last = -1;
            BeginWidth(start);
            for (int cut = start + 1; cut < end; cut++)
            {
                if (char.IsLowSurrogate(text[cut]) || ItemAt(cut - 1) is not Item before || before.Kind != ItemKind.Text || !ItemWraps(before)
                    || ItemAt(cut) is not Item after || after.Kind != ItemKind.Text || !ItemWraps(after))
                    continue;
                if (first < 0)
                    first = cut;
                if (WidthTo(cut, text) <= available)
                    last = cut;
            }
            return last >= 0 ? last : first >= 0 ? first : end;
        }

        // Glyphs of text measured apart from the content: a marker, an option's label.
        private readonly List<TextGlyph> _measured = new List<TextGlyph>();

        /// <summary>The advance of "0" in the style's font, in px: CSS's <c>ch</c>, what form controls size their columns by.</summary>
        internal float ZeroAdvance(ComputedStyle style)
        {
            List<TextGlyph> glyphs = _measured;
            engine.Text.Shape(FontOf(style), style.FontSize, "0", glyphs);
            return glyphs.Count > 0 ? glyphs[0].Advance : style.FontSize / 2;
        }

        /// <summary>The width of <paramref name="text"/> in the style's font on one line, in layout units, rounded up as a fragment's is.</summary>
        internal int TextWidth(ComputedStyle style, string text, bool kerning = true)
        {
            List<TextGlyph> glyphs = _measured;
            int font = FontOf(style);
            float width = 0;
            if (kerning)
            {
                engine.Text.Shape(font, style.FontSize, text, glyphs);
                foreach (TextGlyph glyph in glyphs)
                    width += glyph.Advance;
            }
            else
            {
                for (int i = 0; i < text.Length; i++)
                {
                    int length = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
                    engine.Text.Shape(font, style.FontSize, text.AsSpan(i, length), glyphs);
                    foreach (TextGlyph glyph in glyphs)
                        width += glyph.Advance;
                    i += length - 1;
                }
            }
            return (int)MathF.Ceiling(width * LayoutUnits.PerPixel - 0.001f);
        }

        /// <summary>The height of one line of the style's text, in layout units, as a line box of it alone would be.</summary>
        internal int LineHeight(ComputedStyle style)
        {
            (int ascent, int descent) = Extents(style, MetricsOf(FontOf(style), style.FontSize));
            return ascent + descent;
        }

        /// <remarks>
        /// The port's last few answers are kept, keyed by the call's own arguments, so they never go stale (Performance-Plan.md
        /// P6): a paragraph's items take a handful of fonts, and the port's dictionary lookup, not the interface call, was
        /// 8–11% of a layout pass.
        /// </remarks>
        internal int FontOf(ComputedStyle style)
        {
            FontFamily[] families = style.FontFamilies;
            int weight = (int)style.FontWeight.Number;
            bool italic = style.FontStyle.Keyword != CssKeywords.Normal;
            for (int i = 0; i < Recent; i++)
            {
                ref var entry = ref _recentFonts[i];
                if (ReferenceEquals(entry.Families, families) && entry.Weight == weight && entry.Italic == italic)
                    return entry.Font;
            }
            int font = engine.Text.MatchFont(families, weight, italic);
            _recentFonts[_nextFont] = (families, weight, italic, font);
            _nextFont = (_nextFont + 1) % Recent;
            return font;
        }

        /// <inheritdoc cref="FontOf" path="/remarks"/>
        private FontMetrics MetricsOf(int font, float size)
        {
            for (int i = 0; i < Recent; i++)
            {
                ref var entry = ref _recentMetrics[i];
                if (entry.Font == font && entry.Size == size)
                    return entry.Metrics;
            }
            FontMetrics metrics = engine.Text.Metrics(font, size);
            _recentMetrics[_nextMetrics] = (font, size, metrics);
            _nextMetrics = (_nextMetrics + 1) % Recent;
            return metrics;
        }

        private const int Recent = 4;

        /// <summary>Forgets the fonts and metrics matched lately: the text port changed (<see cref="LayoutEngine.ChangeText"/>).</summary>
        internal void ForgetFonts()
        {
            _recentFonts.AsSpan().Fill((null, -1, false, 0));
            _recentMetrics.AsSpan().Fill((-1, 0, default));
            foreach (InlineLayout work in _free)
                work.ForgetFonts();
        }
        // Empty entries: a weight of -1 matches no style, a font of -1 no font.
        private readonly (FontFamily[] Families, int Weight, bool Italic, int Font)[] _recentFonts = [(null, -1, false, 0), (null, -1, false, 0), (null, -1, false, 0), (null, -1, false, 0)];
        private readonly (int Font, float Size, FontMetrics Metrics)[] _recentMetrics = [(-1, 0, default), (-1, 0, default), (-1, 0, default), (-1, 0, default)];
        private int _nextFont, _nextMetrics;

        /// <summary>
        /// Shapes the text items. Consecutive ones in the same font and size are shaped as one run across the inline boxes
        /// between them, as Chromium shapes them, so a kerning pair across an element's edge is kerned; each item then takes
        /// its own glyphs back. An atomic inline or a forced break ends a run.
        /// </summary>
        private void Shape(ReadOnlySpan<char> text)
        {
            foreach (Item item in _items)
            {
                item.Font = FontOf(item.Style);
                item.Metrics = MetricsOf(item.Font, item.Style.FontSize);
            }
            for (int first = 0; first < _items.Count; first++)
            {
                Item head = _items[first];
                if (head.Kind != ItemKind.Text)
                    continue;
                int last = first;
                for (int next = first + 1; next < _items.Count && !IsMarker(head); next++)
                {
                    Item item = _items[next];
                    if (item.Kind is ItemKind.Open or ItemKind.Close or ItemKind.OutOfFlow)
                        continue;
                    if (item.Kind != ItemKind.Text || item.Font != head.Font || item.Style.FontSize != head.Style.FontSize || item.Start != _items[last].End || IsMarker(item))
                        break;
                    last = next;
                }
                int start = head.Start, end = _items[last].End;
                ReadOnlySpan<char> run = text.Slice(start, end - start);
                TextGlyph[] glyphs = engine.Inline._runGlyphs.Get(engine, head.Font, head.Style.FontSize, run, head);
                for (int i = first; i <= last; i++)
                {
                    if (_items[i].Kind == ItemKind.Text)
                        TakeGlyphs(_items[i], start, glyphs);
                }
                first = last;
            }
        }

        /// <summary>
        /// letter-spacing after every character and word-spacing after each space (CSS Text 3 §8), added to the glyphs'
        /// advances (clusters relative to the item) and to the advances before each character (<paramref name="prefix"/>,
        /// not yet summed).
        /// </summary>
        private void Spacing(Item item, Span<TextGlyph> glyphs, Span<float> prefix)
        {
            CompactValue letters = item.Style.LetterSpacing, words = item.Style.WordSpacing;
            float letter = letters.Kind == CssValueKind.Length ? letters.Number : 0, word = words.Kind == CssValueKind.Length ? words.Number : 0;
            for (int g = 0; g < glyphs.Length; g++)
            {
                int position = item.Start + glyphs[g].Cluster;
                float extra = letter + (_text[position] is ' ' or '\u00A0' ? word : 0);
                glyphs[g] = glyphs[g] with { Advance = glyphs[g].Advance + extra };
                prefix[glyphs[g].Cluster + 1] += extra;
            }
        }

        /// <summary>
        /// A list marker's margins, as Chromium sets them (its ListMarker): an outside numbered marker goes back by its text's
        /// width. A bullet is a square <c>(ascent·2/3 + 1)/2</c> px wide, held as the box's end padding; outside, its box
        /// starts <c>ascent·2/3 + 8</c> px before the content and takes no room on the line; inside, it starts 1 px back and
        /// is followed by <c>ascent·2/3 + 8</c> px. Returns the start edge's width.
        /// </summary>
        /// <remarks>
        /// At a device pixel ratio (HiDPI-Plan.md H2) the ascent is the zoomed font's, and Chromium zooms only 6 of the inside
        /// marker's 8 px after it: the other px stay device px (21-lists@2 and @1.5).
        /// </remarks>
        private int MarkerMargins(LayoutBox marker)
        {
            ComputedStyle style = marker.Style;
            bool outside = style.ListStylePosition.Keyword == CssKeywords.Outside;
            if (!BoxTreeBuilder.IsBullet(style.ListStyleType.Keyword))
                return marker.MarginLeft = outside ? -TextWidth(style, marker.Children[0].Text.Data) : 0;
            int ascent = (int)MathF.Round(MetricsOf(FontOf(style), style.FontSize).Ascent);
            int offset = ascent * 2 / 3, bullet = (offset + 1) / 2;
            marker.PaddingRight = LayoutUnits.FromPixels(bullet);
            marker.MarginLeft = LayoutUnits.FromPixels(outside ? -(offset + 8) : -1);
            marker.MarginRight = LayoutUnits.FromPixels(outside ? offset + 8 - bullet : offset + 2 + LayoutUnits.DevicePixels(6, engine.DeviceScale));
            return marker.MarginLeft;
        }

        /// <summary>A list marker's text: shaped alone, as Chromium lays the marker out apart from the item's content.</summary>
        private static bool IsMarker(Item item) => item.Box.Parent?.Generated == PseudoElement.Marker;

        /// <summary>
        /// The item's glyphs out of a run shaped from <paramref name="runStart"/> (shaped left to right, so they are
        /// consecutive), and the advance before each of its characters.
        /// </summary>
        private void TakeGlyphs(Item item, int runStart, TextGlyph[] run)
        {
            int from = item.Start - runStart, to = item.End - runStart;
            int first = 0;
            while (first < run.Length && run[first].Cluster < from)
                first++;
            int last = first;
            while (last < run.Length && run[last].Cluster < to)
                last++;
            var glyphs = new ArraySegment<TextGlyph>(run, first, last - first);
            int clusterBase = from;
            int length = item.End - item.Start + 1;
            if (_prefixUsed + length > _prefix.Length)
                _prefix = new float[Math.Max(_prefix.Length * 2, length)];     // earlier items keep the old array, which holds their sums
            Span<float> prefix = _prefix.AsSpan(_prefixUsed, length);
            prefix.Clear();
            foreach (TextGlyph glyph in glyphs)
                prefix[glyph.Cluster - clusterBase + 1] += glyph.Advance;
            if (HasSpacing(item.Style))
            {
                // Spacing writes into the glyphs: the item's own copy, its clusters made its own.
                ArraySegment<TextGlyph> spaced = engine.Inline.RentSpaced(glyphs.Count);
                for (int g = 0; g < spaced.Count; g++)
                    spaced[g] = glyphs[g] with { Cluster = glyphs[g].Cluster - from };
                Spacing(item, spaced, prefix);
                (glyphs, clusterBase) = (spaced, 0);
            }
            for (int i = 1; i < prefix.Length; i++)
                prefix[i] += prefix[i - 1];
            (item.Glyphs, item.ClusterBase, item.Prefix, item.PrefixStart) = (glyphs, clusterBase, _prefix, _prefixUsed);
            _prefixUsed += length;
        }

        private static bool HasSpacing(ComputedStyle style)
            => (style.LetterSpacing.Kind == CssValueKind.Length && style.LetterSpacing.Number != 0) || (style.WordSpacing.Kind == CssValueKind.Length && style.WordSpacing.Number != 0);

        // Spaced items' glyphs, for every worker, emptied at each pass's start: the pass's fragments hold slices of it. Only the root's is used.
        private TextGlyph[] _spaced = [];
        private int _spacedUsed;

        /// <summary>Empties the spaced glyphs at a pass's start: the last pass's fragments, which held them, are gone.</summary>
        public void Begin() => _spacedUsed = 0;

        /// <summary>Room for <paramref name="count"/> spaced glyphs, valid for the pass.</summary>
        private ArraySegment<TextGlyph> RentSpaced(int count)
        {
            if (_spacedUsed + count > _spaced.Length)
            {
                _spaced = new TextGlyph[Math.Max(Math.Max(2 * _spaced.Length, 256), count)];     // earlier slices keep the old array
                _spacedUsed = 0;
            }
            var spaced = new ArraySegment<TextGlyph>(_spaced, _spacedUsed, count);
            _spacedUsed += count;
            return spaced;
        }

        // Runs' glyph arrays, shared by every worker and pass (Performance-Plan.md P4); only the root's is used.
        private readonly RunGlyphs _runGlyphs = new RunGlyphs();

        /// <summary>
        /// Runs shaped and scaled to a size, by font, size and text, so a run laid out again (every pass, and each time a
        /// flex item is measured or laid out) takes the same array, and its items and fragments slices of it.
        /// </summary>
        /// <remarks>The arrays are shared by fragments of every pass and never written: an item with spacing copies its glyphs.</remarks>
        private sealed class RunGlyphs
        {
            private readonly Dictionary<(int Font, float Size), TextCache<TextGlyph[]>> _bySize = new Dictionary<(int, float), TextCache<TextGlyph[]>>();
            private readonly List<TextGlyph> _shaped = new List<TextGlyph>();

            public TextGlyph[] Get(LayoutEngine engine, int font, float size, ReadOnlySpan<char> run, Item head)
            {
                if (!_bySize.TryGetValue((font, size), out TextCache<TextGlyph[]> runs))
                    _bySize[(font, size)] = runs = new TextCache<TextGlyph[]>();
                if (runs.TryGet(run, engine.Pass, out TextGlyph[] glyphs))
                    return glyphs;
                engine.Text.Shape(font, size, run, _shaped);
                glyphs = _shaped.ToArray();
                runs.Add(run, engine.Pass, glyphs, WholeText(head, run));
                return glyphs;
            }
        }

        // Break opportunities by container text, as the runs' glyphs: only the root's is used.
        private readonly TextCache<BreakOpportunity[]> _breakCache = new TextCache<BreakOpportunity[]>();

        private void FindBreaks(ReadOnlySpan<char> text)
        {
            TextCache<BreakOpportunity[]> cache = engine.Inline._breakCache;
            if (!cache.TryGet(text, engine.Pass, out BreakOpportunity[] found))
            {
                engine.Text.FindBreaks(text, _breaks);
                cache.Add(text, engine.Pass, _breaks.ToArray(), _items.Count == 1 && _items[0].Kind == ItemKind.Text ? WholeText(_items[0], text) : null);
                return;
            }
            _breaks.Clear();
            _breaks.AddRange(found);
        }

        /// <summary>
        /// The text node's string when <paramref name="run"/> is all of it as white-space processing left it, for the caches to
        /// keep as their key instead of a copy (Memory-Plan.md ME7); null for a run of several items or of changed text.
        /// </summary>
        private static string WholeText(Item item, ReadOnlySpan<char> run) => item.Box.Text?.Data is { } data && run.SequenceEqual(data) ? data : null;

        /// <summary>The width of characters [from, to) of a text item, rounded up to the layout unit as Chromium snaps a text fragment's width.</summary>
        private static int TextWidth(Item item, int from, int to)
        {
            float width = item.Prefix[item.PrefixStart + to - item.Start] - item.Prefix[item.PrefixStart + from - item.Start];
            return (int)MathF.Ceiling(width * LayoutUnits.PerPixel - 0.001f);
        }

        // ---- lines ----

        private sealed class Placed
        {
            public Item Item;
            public int From, To;                // characters of a text item on this line
            public int X, Width;
        }

        /// <summary>
        /// Breaks the content into lines: positions in the container's text, an atomic inline being one character and a
        /// forced break a line feed. A line ends at the furthest break opportunity whose content (trailing spaces hanging)
        /// fits, else at the first, or at a forced break.
        /// </summary>
        private int BreakLines(LayoutBox box, ReadOnlySpan<char> text, int available, int definiteHeight)
        {
            // Floats beside the lines (Web-Pages-Plan.md WE13): the context and this box's origin in it, read before the atoms'
            // layouts above changed them.
            FloatContext current = engine.Floats, floats = current is { Count: > 0 } ? current : null;
            int floatLeft = engine.FloatX + box.ContentLeft, floatTop = engine.FloatY + box.ContentTop;
            int estimatedHeight = floats != null ? LineHeight(box.Style) : 0;
            engine.Floats = null;
            foreach (Item item in _items)
            {
                if (item.Kind == ItemKind.Atomic)
                    engine.Block.Layout(item.Box, available, definiteHeight, shrinkToFit: true);
            }
            engine.Floats = current;
            List<Placed> line = _line;
            _lineItem = 0;
            int y = 0, start = SkipSpaces(0, text), breakIndex = 0;
            // text-indent (CSS Text 3 §8.1): the first line only, shorter by it and starting that far in.
            int indent = BlockLayout.Resolve(box.Style.TextIndent, available) ?? 0;
            bool first = true;
            int previousEnd = -1;
            while (start < text.Length || (start == text.Length && HasEdgesAt(start) && y == 0))
            {
                while (_lineItem < _items.Count && _items[_lineItem].Start < start && _items[_lineItem].End <= start)
                    _lineItem++;
                int lineAvailable = first ? available - indent : available;
                int intrudeLeft = 0;
                bool besideFloats = false;
                if (floats != null)
                {
                    (int l, int r, besideFloats) = floats.Band(floatTop + y, estimatedHeight, floatLeft, floatLeft + available);
                    intrudeLeft = l - floatLeft;
                    lineAvailable -= intrudeLeft + (floatLeft + available - r);
                }
                int end = -1;
                bool forced = false, firstTooWide = false;
                BeginWidth(start);
                // The opportunities after the start, then the text's end; those white-space does not allow are gone (Prepare).
                for (int b = breakIndex; b <= _breaks.Count; b++)
                {
                    (int position, bool mandatory) = b < _breaks.Count ? _breaks[b] : new BreakOpportunity(text.Length, true);
                    if (position <= start && b < _breaks.Count)
                        continue;
                    if (end >= 0 && WidthTo(position, text) > lineAvailable)
                        break;
                    if (end < 0 && besideFloats)
                        firstTooWide = WidthTo(position, text) > lineAvailable;     // the running width goes forward only
                    end = position;
                    forced = mandatory;
                    if (mandatory)
                        break;
                }
                if (end < 0)
                    end = text.Length;
                if (firstTooWide && floats.NextBottom(floatTop + y) is var below && below != int.MaxValue)
                {
                    // Too narrow beside the floats: the line moves down past the nearest of them (§9.5).
                    y = below - floatTop;
                    continue;
                }
                if (_containerWraps)
                    end = CutOverflowingWord(box, start, end, lineAvailable, text);
                while (breakIndex < _breaks.Count && _breaks[breakIndex].Position <= end)
                    breakIndex++;
                Line(line, start, end, text, previousEnd);
                previousEnd = end;
                int lineWidth = TrimTrailingSpaces(line, text);
                if (!forced && end < text.Length)
                    SplitHangingSpaces(line, text);
                int lineIndent = first ? indent : 0;
                int height = PlaceLine(box, line, y, lineIndent + intrudeLeft + Offset(box, lineAvailable, lineWidth));
                if (lineWidth > lineAvailable && Ellipsizes(box))
                    Ellipsize(box, line, lineIndent, lineAvailable);
                y += height;
                first = false;
                start = SkipSpaces(end, text);
                if (end == text.Length)
                    break;
            }
            foreach (Item item in _items)
            {
                // On no line (content that made none): where the next line would start.
                if (item.Kind == ItemKind.OutOfFlow && !item.Deferred)
                    Defer(item, box.ContentLeft, box.ContentTop + y);
            }
            return y;
        }

        /// <summary>An out-of-flow box's static position, relative to the container's border box, and its turn after flow.</summary>
        private void Defer(Item item, int x, int y)
        {
            (item.Box.StaticX, item.Box.StaticY) = (x, y);
            engine.Positioned.Defer(item.Box);
            item.Deferred = true;
        }

        private bool HasEdgesAt(int position)
        {
            foreach (Item item in _items)
            {
                if (item.Kind is ItemKind.Open or ItemKind.Close && item.Start == position)
                    return true;
            }
            return false;
        }

        /// <summary>Past the collapsible spaces at a line's start.</summary>
        private int SkipSpaces(int position, ReadOnlySpan<char> text)
        {
            while (position < text.Length && text[position] == ' ' && ItemAt(position) is Item item && item.Kind == ItemKind.Text && Collapsible(item))
                position++;
            return position;
        }

        /// <summary>The item holding <paramref name="position"/>, at or after the line's first item.</summary>
        private Item ItemAt(int position)
        {
            for (int i = _lineItem; i < _items.Count && _items[i].Start <= position; i++)
            {
                Item item = _items[i];
                if (item.End > item.Start && position < item.End)
                    return item;
            }
            return null;
        }

        // The line under way (Performance-Plan.md P6): its first item, the first one with any part at or after its start
        // (items are in text order, so a cursor moves forward over a container's lines); and a running width from its start,
        // the items before _widthItem summed in _widthFixed. Each item's share is rounded alone, as a sum over every item
        // rounded it before (Chromium's rounding, §6), so the running sum is that sum exactly.
        private int _lineItem, _widthStart, _widthItem, _widthFixed;

        private void BeginWidth(int start) => (_widthStart, _widthItem, _widthFixed) = (start, _lineItem, 0);

        /// <summary>
        /// The width of positions [start, <paramref name="end"/>) from <see cref="BeginWidth"/>'s start, trailing spaces left
        /// out; ends asked for in increasing order. Linear over a line, where a sum over the container's items made breaking
        /// quadratic in the spans of rich text.
        /// </summary>
        private int WidthTo(int end, ReadOnlySpan<char> text)
        {
            // An item whose share no longer depends on where the line ends joins the fixed sum: a text item ended before the
            // end (no trailing spaces to trim), an edge or atomic inline inside it.
            for (; _widthItem < _items.Count; _widthItem++)
            {
                Item item = _items[_widthItem];
                if (item.Kind == ItemKind.Text ? item.End >= end : item.Kind == ItemKind.Close ? item.Start > end : item.Start >= end)
                    break;
                _widthFixed += Share(item, _widthStart, end, text);
            }
            int width = _widthFixed;
            for (int i = _widthItem; i < _items.Count && _items[i].Start <= end; i++)
                width += Share(_items[i], _widthStart, end, text);
            return width;
        }

        /// <summary>
        /// An item's part of the width of positions [start, end): text, atomic inlines, and the edges of inline boxes that
        /// open at a position inside it or close at one after its start; trailing spaces left out. Zero for items outside.
        /// </summary>
        private static int Share(Item item, int start, int end, ReadOnlySpan<char> text)
        {
            switch (item.Kind)
            {
                case ItemKind.Open when item.Start >= start && item.Start < end:
                    return item.InlineStart;
                case ItemKind.Close when item.Start > start && item.Start <= end || (item.Start == start && item.OpenStart == start):
                    return item.InlineEnd;
                case ItemKind.Atomic when item.Start >= start && item.Start < end:
                    return item.Box.MarginLeft + item.Box.Width + item.Box.MarginRight;
                case ItemKind.Text when item.End > start && item.Start < end:
                {
                    int from = Math.Max(start, item.Start), to = Math.Min(end, item.End);
                    int width = TextWidth(item, from, to);
                    return to == end ? width - TrailingSpaces(item, from, to, text) : width;
                }
                default:
                    return 0;
            }
        }

        /// <summary>
        /// The items of positions [start, end), placed left to right. An inline box with no content and no edges where the
        /// line breaks stays on the line before the break, as Chromium keeps an empty item (its <c>AddEmptyItem</c>);
        /// <paramref name="previousEnd"/> is where the line before ended.
        /// </summary>
        private List<Placed> Line(List<Placed> line, int start, int end, ReadOnlySpan<char> text, int previousEnd)
        {
            line.Clear();
            _placedUsed = 0;
            int x = 0;
            for (int i = _lineItem; i < _items.Count && _items[i].Start <= end; i++)
            {
                Item item = _items[i];
                switch (item.Kind)
                {
                    case ItemKind.Open when item.Start == start && start == previousEnd && IsEmptyBox(i):
                    case ItemKind.Close when item.Start == start && start == previousEnd && i > 0 && IsEmptyBox(i - 1):
                        break;
                    case ItemKind.Open when item.Start >= start && item.Start < end || (item.Start == end && end == text.Length && item.Start == start)
                                            || (item.Start == end && end > start && IsEmptyBox(i)):
                        line.Add(NewPlaced(item, 0, 0, x, 0));
                        x += item.InlineStart;
                        break;
                    case ItemKind.Close when item.Start > start && item.Start <= end || (item.Start == start && (start == end || item.OpenStart == start)):
                        x += item.InlineEnd;
                        line.Add(NewPlaced(item, 0, 0, x, 0));
                        break;
                    case ItemKind.Atomic when item.Start >= start && item.Start < end:
                        line.Add(NewPlaced(item, 0, 0, x + item.Box.MarginLeft, item.Box.Width));
                        x += item.Box.MarginLeft + item.Box.Width + item.Box.MarginRight;
                        break;
                    case ItemKind.OutOfFlow when item.Start >= start && item.Start < end || (item.Start == end && end == text.Length):
                        line.Add(NewPlaced(item, 0, 0, x, 0));
                        break;
                    case ItemKind.ForcedBreak when item.Start >= start && item.Start < end:
                        if (item.Box.Kind == BoxKind.Text)
                            line.Add(NewPlaced(item, item.Start, item.Start, x, 0));
                        break;
                    case ItemKind.Text when item.End > start && item.Start < end:
                    {
                        int from = Math.Max(start, item.Start), to = Math.Min(end, item.End);
                        int width = TextWidth(item, from, to);
                        line.Add(NewPlaced(item, from, to, x, width));
                        x += width;
                        break;
                    }
                }
            }
            return line;
        }

        /// <summary>
        /// The width of the spaces ending characters [from, to) of a text item that do not count towards fitting a line or
        /// its min-content: collapsible ones, and pre-wrap's, which hang (CSS Text 3 §4.1.3).
        /// </summary>
        /// <summary>Whether item <paramref name="index"/> opens an inline box that closes right after it with no edges.</summary>
        private bool IsEmptyBox(int index)
        {
            Item open = _items[index];
            if (open.Kind != ItemKind.Open || open.InlineStart != 0 || index + 1 >= _items.Count)
                return false;
            Item close = _items[index + 1];
            return close.Kind == ItemKind.Close && close.Box == open.Box && close.InlineEnd == 0;
        }

        private static int TrailingSpaces(Item item, int from, int to, ReadOnlySpan<char> text)
        {
            if (item.Kind != ItemKind.Text || !(Collapsible(item) || item.Box.WhiteSpace == CssKeywords.PreWrap))
                return 0;
            int end = to;
            while (end > from && text[end - 1] == ' ')
                end--;
            return end == to ? 0 : TextWidth(item, from, to) - TextWidth(item, from, end);
        }

        private static bool Collapsible(Item item) => item.Box.WhiteSpace is not (CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces);

        /// <summary>
        /// Removes the collapsible spaces at the line's end (CSS Text 3 §4.1.2): the text fragments that end it lose them,
        /// and a fragment of nothing else goes. Returns the line's width without them.
        /// </summary>
        private static int TrimTrailingSpaces(List<Placed> line, ReadOnlySpan<char> text)
        {
            for (int i = line.Count - 1; i >= 0; i--)
            {
                Placed placed = line[i];
                if (placed.Item.Kind is ItemKind.Open or ItemKind.Close or ItemKind.OutOfFlow)
                    continue;
                if (placed.Item.Kind != ItemKind.Text || !Collapsible(placed.Item))
                    break;
                int end = placed.To;
                while (end > placed.From && text[end - 1] == ' ')
                    end--;
                if (end == placed.From)
                {
                    ShiftAfter(line, i, placed.Width);
                    line.RemoveAt(i);
                    continue;
                }
                int trimmed = TextWidth(placed.Item, placed.From, end);
                ShiftAfter(line, i, placed.Width - trimmed);
                placed.To = end;
                placed.Width = trimmed;
                break;
            }
            int width = 0;
            foreach (Placed placed in line)
                width = Math.Max(width, placed.X + placed.Width);
            return width;
        }

        /// <summary>Moves the edges placed after <paramref name="index"/> back by the spaces taken off it: an inline box ends at its trimmed text.</summary>
        private static void ShiftAfter(List<Placed> line, int index, int removed)
        {
            for (int j = index + 1; j < line.Count; j++)
                line[j].X -= removed;
        }

        /// <summary>
        /// pre-wrap's spaces ending a line at a soft wrap opportunity inside their run become a fragment of their own, as
        /// Chromium adds them as an item apart (its <c>HandleTrailingSpaces</c>).
        /// </summary>
        private void SplitHangingSpaces(List<Placed> line, ReadOnlySpan<char> text)
        {
            for (int i = line.Count - 1; i >= 0; i--)
            {
                Placed placed = line[i];
                if (placed.Item.Kind is ItemKind.Open or ItemKind.Close or ItemKind.OutOfFlow)
                    continue;
                if (placed.Item.Kind != ItemKind.Text || placed.Item.Box.WhiteSpace != CssKeywords.PreWrap)
                    return;
                int cut = placed.To;
                while (cut > placed.From && text[cut - 1] == ' ')
                    cut--;
                // Spaces ending their run stay in its fragment: Chromium breaks after the item there.
                if (cut == placed.To || cut == placed.From || placed.To == placed.Item.End)
                    return;
                int width = TextWidth(placed.Item, placed.From, cut);
                line.Insert(i + 1, NewPlaced(placed.Item, cut, placed.To, placed.X + width, TextWidth(placed.Item, cut, placed.To)));
                (placed.To, placed.Width) = (cut, width);
                return;
            }
        }

        // ---- text-overflow (CSS Overflow 3 §4.1) ----

        private const string EllipsisText = "\u2026";

        // The ellipsis shaped once per font and size: its glyphs and width in layout units.
        private readonly Dictionary<(int Font, float Size), (TextGlyph[] Glyphs, int Width)> _ellipses = new Dictionary<(int, float), (TextGlyph[], int)>();

        /// <summary><c>text-overflow: ellipsis</c> on an element that clips its overflow.</summary>
        private static bool Ellipsizes(LayoutBox box)
            => box.Element != null && box.Style.TextOverflow.Keyword == CssKeywords.Ellipsis && box.Style.OverflowX.Keyword != CssKeywords.Visible;

        /// <summary>
        /// A line too wide for <paramref name="available"/>, already placed, shown cut with an ellipsis. Layout keeps the line as
        /// it is (the property does not affect layout); what crosses the limit that leaves room for the ellipsis is hidden: a
        /// text fragment is hidden and a copy cut at a character takes its place, as Chromium paints it; an atomic inline and
        /// everything after goes whole. The ellipsis, in the container's font, follows what is kept.
        /// </summary>
        /// <remarks>Called right after the line is placed: its fragments are the last of their boxes, and the container's last baseline is its.</remarks>
        /// <param name="indent">Where the line starts: a first line's text-indent (a line too long to fit is not aligned).</param>
        private void Ellipsize(LayoutBox container, List<Placed> line, int indent, int available)
        {
            int font = FontOf(container.Style);
            float size = container.Style.FontSize;
            if (!_ellipses.TryGetValue((font, size), out var shaped))
            {
                var glyphs = new List<TextGlyph>(1);
                engine.Text.Shape(font, size, EllipsisText, glyphs);
                float advance = 0;
                foreach (TextGlyph glyph in glyphs)
                    advance += glyph.Advance;
                _ellipses[(font, size)] = shaped = (glyphs.ToArray(), (int)MathF.Ceiling(advance * LayoutUnits.PerPixel - 0.001f));
            }
            int limit = available - shaped.Width, end = 0;
            bool cut = false;
            foreach (Placed placed in line)
            {
                Item item = placed.Item;
                bool text = item.Kind == ItemKind.Text && item.Box.Kind == BoxKind.Text && placed.To > placed.From;
                if (!cut && placed.X + placed.Width <= limit)
                {
                    if (text || item.Kind == ItemKind.Atomic)
                        end = Math.Max(end, placed.X + placed.Width);
                    continue;
                }
                if (item.Kind == ItemKind.Atomic)
                    item.Box.HiddenByEllipsis = true;
                if (text)
                {
                    ref TextFragment last = ref item.Box.FragmentsToMove[^1];
                    TextFragment whole = last;
                    last = whole with { Hidden = true };
                    int keep = placed.From;
                    if (!cut)
                    {
                        keep = placed.To;
                        while (keep > placed.From && placed.X + TextWidth(item, placed.From, keep) > limit)
                            keep--;
                        if (keep > placed.From && char.IsHighSurrogate(_text[keep - 1]))
                            keep--;
                    }
                    if (keep > placed.From)
                    {
                        int width = TextWidth(item, placed.From, keep);
                        item.Box.AddFragment(new TextFragment(whole.Rect with { Width = width }, whole.Start, _sourceOffsets[keep - 1] + 1)
                        {
                            Font = whole.Font, Size = whole.Size, Ascent = whole.Ascent, Glyphs = GlyphsOf(item, placed.From, keep),
                        });
                        end = Math.Max(end, placed.X + width);
                    }
                }
                cut = item.Kind is ItemKind.Text or ItemKind.Atomic || cut;
            }
            FontMetrics metrics = MetricsOf(font, size);
            int ascent = LayoutUnits.FromPixels(metrics.Ascent);
            var rect = new LayoutRect(container.ContentLeft + indent + end, container.LastBaseline - ascent, shaped.Width,
                LayoutUnits.FromPixels(metrics.Ascent + metrics.Descent));
            container.AddEllipsis(new TextFragment(rect, 0, 0) { Font = font, Size = size, Ascent = ascent, Glyphs = shaped.Glyphs });
        }

        /// <summary>Where text-align puts a line; one too long to fit is start-aligned and overflows the end (CSS Text 3 §7.1).</summary>
        private static int Offset(LayoutBox box, int available, int lineWidth)
        {
            int free = Math.Max(0, available - lineWidth);
            return box.Style.TextAlign.Keyword switch
            {
                CssKeywords.Center or CssKeywords.WebkitCenter => free / 2,
                CssKeywords.Right or CssKeywords.End => free,
                _ => 0,
            };
        }

        /// <summary>
        /// The line box (CSS 2.1 §10.8.1): each inline box, the container's strut included, takes its ascent and descent
        /// plus half the leading its line-height leaves (floored to whole pixels, as Chromium does); the line spans them all.
        /// Positions the line's fragments and boxes; returns the line's height.
        /// </summary>
        private int PlaceLine(LayoutBox container, List<Placed> line, int top, int offset)
        {
            FontMetrics strut = MetricsOf(FontOf(container.Style), container.Style.FontSize);
            (int strutAscent, int strutDescent) = Extents(container.Style, strut);
            int ascent = strutAscent, descent = strutDescent, lineEdgeHeight = 0;
            foreach (Placed placed in line)
            {
                if (placed.Item.Kind == ItemKind.OutOfFlow)
                    continue;
                if (placed.Item.Kind == ItemKind.Atomic && LineRelative(placed.Item.Box))
                {
                    // vertical-align: top and bottom align with the line box itself, after the rest (CSS 2.1 §10.8.1).
                    (int edgeAscent, int edgeDescent) = AtomicExtents(placed.Item.Box);
                    lineEdgeHeight = Math.Max(lineEdgeHeight, edgeAscent + edgeDescent);
                    continue;
                }
                if (placed.Item.Kind == ItemKind.Atomic)
                {
                    (int atomAscent, int atomDescent) = AlignedExtents(placed.Item.Box, strut);
                    ascent = Math.Max(ascent, atomAscent);
                    descent = Math.Max(descent, atomDescent);
                    continue;
                }
                (int a, int d) = Extents(placed.Item.Style, placed.Item.Metrics);
                ascent = Math.Max(ascent, a);
                descent = Math.Max(descent, d);
            }
            if (lineEdgeHeight > ascent + descent)
            {
                // A box taller than the line: a top one grows it downwards; one aligned to the bottom only, upwards.
                bool bottomOnly = true;
                foreach (Placed placed in line)
                {
                    if (placed.Item.Kind == ItemKind.Atomic && LineRelative(placed.Item.Box) && placed.Item.Box.Style.VerticalAlign.Keyword == CssKeywords.Top)
                        bottomOnly = false;
                }
                if (bottomOnly)
                    ascent = lineEdgeHeight - descent;
                else
                    descent = lineEdgeHeight - ascent;
            }
            int baseline = top + ascent;
            Dictionary<LayoutBox, (int Left, int Right)> inlineBoxes = _inlineBoxes;
            inlineBoxes.Clear();
            // A box opened on an earlier line has no Open item here; every such box is an ancestor of the line's first item.
            if (line.Count > 0)
            {
                Item first = line[0].Item;
                for (LayoutBox b = first.Kind == ItemKind.Open ? first.Box.Parent : first.Box; b != null && b != container; b = b.Parent)
                {
                    if (b.Kind == BoxKind.Inline)
                        inlineBoxes[b] = (offset, int.MinValue);
                }
            }
            foreach (Placed placed in line)
            {
                Item item = placed.Item;
                int contentAscent = LayoutUnits.FromPixels(item.Metrics.Ascent), contentHeight = LayoutUnits.FromPixels(item.Metrics.Ascent + item.Metrics.Descent);
                switch (item.Kind)
                {
                    case ItemKind.Text:
                    case ItemKind.ForcedBreak:
                        if (item.Box.Kind != BoxKind.Text)
                            break;
                        var rect = new LayoutRect(container.ContentLeft + offset + placed.X, container.ContentTop + baseline - contentAscent, placed.Width, contentHeight);
                        int start = item.Kind == ItemKind.ForcedBreak ? item.BreakSource : _sourceOffsets[placed.From];
                        int end = item.Kind == ItemKind.ForcedBreak ? start + 1 : placed.To > placed.From ? _sourceOffsets[placed.To - 1] + 1 : start;
                        item.Box.AddFragment(new TextFragment(rect, start, end)
                        {
                            Font = item.Font, Size = item.Style.FontSize, Ascent = contentAscent,
                            Glyphs = item.Kind == ItemKind.Text ? GlyphsOf(item, placed.From, placed.To) : default,
                        });
                        break;
                    case ItemKind.Open:
                        inlineBoxes[item.Box] = (offset + placed.X + item.Box.MarginLeft, int.MinValue);
                        break;
                    case ItemKind.Close:
                        if (inlineBoxes.TryGetValue(item.Box, out var span))
                            inlineBoxes[item.Box] = (span.Left, offset + placed.X - item.Box.MarginRight);
                        else
                            inlineBoxes[item.Box] = (offset, offset + placed.X - item.Box.MarginRight);
                        break;
                    case ItemKind.Atomic:
                    {
                        item.Box.X = container.ContentLeft + offset + placed.X;
                        if (LineRelative(item.Box))
                        {
                            (int atomTop, int atomBottom) = AtomicExtents(item.Box);
                            item.Box.Y = container.ContentTop + (item.Box.Style.VerticalAlign.Keyword == CssKeywords.Top ? top : top + ascent + descent - atomTop - atomBottom) + item.Box.MarginTop;
                            break;
                        }
                        (int atomAscent, _) = AlignedExtents(item.Box, strut);
                        item.Box.Y = container.ContentTop + baseline - atomAscent + item.Box.MarginTop;
                        break;
                    }
                    case ItemKind.OutOfFlow:
                        Defer(item, container.ContentLeft + offset + placed.X, container.ContentTop + top);
                        break;
                }
            }
            // Inline boxes: their content area around the baseline, border and padding outside it; open at the line's end if they continue.
            int lineEnd = offset + (line.Count > 0 ? line[^1].X + line[^1].Width : 0);
            foreach ((LayoutBox inline, (int left, int right)) in inlineBoxes)
            {
                FontMetrics metrics = MetricsOf(FontOf(inline.Style), inline.Style.FontSize);
                int contentAscent = LayoutUnits.FromPixels(metrics.Ascent), contentHeight = LayoutUnits.FromPixels(metrics.Ascent + metrics.Descent);
                int r = right == int.MinValue ? lineEnd : right;
                var rect = new LayoutRect(container.ContentLeft + left, container.ContentTop + baseline - contentAscent - inline.PaddingTop - inline.BorderTop,
                    r - left, contentHeight + inline.PaddingTop + inline.BorderTop + inline.PaddingBottom + inline.BorderBottom);
                inline.AddPiece(rect);
            }
            container.LastBaseline = container.ContentTop + baseline;
            if (container.FirstBaseline < 0)
                container.FirstBaseline = container.LastBaseline;
            return ascent + descent;
        }

        /// <summary>The glyphs of characters [from, to) of a text item, which is shaped left to right (UI-Engine-Plan.md §4.6).</summary>
        private static ArraySegment<TextGlyph> GlyphsOf(Item item, int from, int to)
        {
            ArraySegment<TextGlyph> glyphs = item.Glyphs;
            int clusterFrom = item.ClusterBase + from - item.Start, clusterTo = item.ClusterBase + to - item.Start;
            int first = 0;
            while (first < glyphs.Count && glyphs[first].Cluster < clusterFrom)
                first++;
            int last = first;
            while (last < glyphs.Count && glyphs[last].Cluster < clusterTo)
                last++;
            return glyphs.Slice(first, last - first);
        }

        /// <summary>
        /// An atomic inline's ascent and descent: about an inline-block's last baseline (CSS 2.1 §10.8.1), any other atom's
        /// first (CSS Inline 3's <c>baseline-source: auto</c>), or its bottom margin edge when it has none.
        /// </summary>
        private static (int Ascent, int Descent) AtomicExtents(LayoutBox atom)
        {
            int outer = atom.MarginTop + atom.Height + atom.MarginBottom;
            int baseline = atom.Style.Display.Keyword == CssKeywords.InlineBlock ? BlockLayout.LastBaselineOf(atom) : atom.FirstBaseline;
            if (baseline < 0)
                return (outer, 0);
            int ascent = atom.MarginTop + baseline;
            return (ascent, outer - ascent);
        }

        /// <summary>An atomic inline aligned with the line box (vertical-align: top or bottom) rather than with the baseline.</summary>
        private static bool LineRelative(LayoutBox atom) => atom.Style.VerticalAlign.Keyword is CssKeywords.Top or CssKeywords.Bottom;

        /// <summary>
        /// An atomic inline's ascent and descent once its <c>vertical-align</c> moves it (CSS 2.1 §10.8.1), against the font of
        /// the line's container: <c>middle</c> puts its midpoint half an x-height above the baseline; <c>text-top</c> and
        /// <c>text-bottom</c> line its edge up with the font's content area; a length raises it. <c>top</c>, <c>bottom</c>,
        /// <c>sub</c> and <c>super</c> stay on the baseline.
        /// </summary>
        private static (int Ascent, int Descent) AlignedExtents(LayoutBox atom, FontMetrics parent)
        {
            (int ascent, int descent) = AtomicExtents(atom);
            int outer = ascent + descent;
            CompactValue align = atom.Style.VerticalAlign;
            if (align.Kind == CssValueKind.Length)
                ascent += LayoutUnits.FromPixels(align.Number);
            else if (align.Kind == CssValueKind.Keyword)
            {
                ascent = align.Keyword switch
                {
                    CssKeywords.Middle => outer / 2 + (int)MathF.Round(parent.XHeight / 2 * LayoutUnits.PerPixel),   // rounded, as Chromium does
                    CssKeywords.TextTop => LayoutUnits.FromPixels(parent.Ascent),
                    CssKeywords.TextBottom => outer - LayoutUnits.FromPixels(parent.Descent),
                    _ => ascent,
                };
            }
            return (ascent, outer - ascent);
        }

        /// <summary>An inline box's ascent and descent in the line: its font's, plus half the leading its line-height leaves, floored to whole pixels.</summary>
        private static (int Ascent, int Descent) Extents(ComputedStyle style, FontMetrics metrics)
        {
            float content = metrics.Ascent + metrics.Descent;
            CompactValue lineHeight = style.LineHeight;
            float height = lineHeight.Kind switch
            {
                CssValueKind.Length => lineHeight.Number,
                CssValueKind.Number => lineHeight.Number * style.FontSize,
                _ => content + metrics.LineGap,
            };
            float halfLeading = MathF.Floor((height - content) / 2);
            int ascent = LayoutUnits.FromPixels(metrics.Ascent + halfLeading);
            return (ascent, LayoutUnits.FromPixels(height) - ascent);
        }
    }
}
