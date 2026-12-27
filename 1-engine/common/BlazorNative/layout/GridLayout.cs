using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BlazorNative.Css;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Grid layout (CSS Grid 2, Web-Pages-Plan.md WE16): the explicit grid from the templates and areas, items placed by
    /// their lines or auto-placed (§8.5), tracks sized by §12's algorithm (intrinsic contributions, maximised, flexible
    /// tracks expanded, auto tracks stretched), then each item laid out in its area and aligned in it.
    /// </summary>
    /// <remarks>
    /// A pass allocates nothing once warm (Memory-Plan.md ME19): what a container's layout works on is a <see cref="Scratch"/>,
    /// one per depth of grids in grids, kept across passes.
    /// </remarks>
    internal sealed class GridLayout(LayoutEngine engine)
    {
        private const int Infinite = int.MaxValue;

        /// <summary>A track's sizing function (§7.2): its minimum and maximum, a length-percentage, a keyword or a flex factor (a number).</summary>
        private readonly record struct TrackSize(CssValue Min, CssValue Max, int FitContent = -1);

        private struct Track(TrackSize size)
        {
            public readonly TrackSize Size = size;
            public int Base, Limit;
            public float Flex;
            public bool Collapsed, Inflexible;
            public int Position;
        }

        /// <summary>Lines along one axis: track indices, the end exclusive; not definite while an item waits to be auto-placed.</summary>
        private readonly record struct Lines(int Start, int End, bool Definite)
        {
            public int Span => End - Start;

            /// <summary>The same tracks counted from <paramref name="low"/>.</summary>
            public Lines From(int low) => new Lines(Start - low, End - low, Definite);
        }

        private struct GridItem(LayoutBox box)
        {
            public readonly LayoutBox Box = box;
            public Lines Rows, Columns;
            public int MinWidth, MaxWidth, Height;          // outer contributions

            public readonly Lines Along(bool columns) => columns ? Columns : Rows;
            public readonly int Min(bool columns) => columns ? MinWidth : Height;
            public readonly int Max(bool columns, bool minContent) => !columns ? Height : minContent ? MinWidth : MaxWidth;
        }

        private readonly record struct Area(int Row, int RowEnd, int Column, int ColumnEnd);

        /// <summary>What one container's layout works on.</summary>
        private sealed class Scratch
        {
            private const int Kept = 64;

            public readonly List<GridItem> Items = new List<GridItem>();
            public readonly List<Track> Columns = new List<Track>(), Rows = new List<Track>();
            public readonly List<TrackSize> ExplicitColumns = new List<TrackSize>(), ExplicitRows = new List<TrackSize>(), Auto = new List<TrackSize>();
            public readonly Dictionary<int, Area> Areas = new Dictionary<int, Area>();
            public readonly HashSet<(int Line, int Major)> Occupied = new HashSet<(int, int)>();
            public readonly Dictionary<int, int> LineCursors = new Dictionary<int, int>();
            public readonly List<long> Spanning = new List<long>();     // span above item index, so sorting them is stable

            private int _mostItems, _mostTracks, _mostOccupied;         // since the last Trim

            /// <summary>Empties it, so that it holds no box and no style's value between passes.</summary>
            public void Clear()
            {
                _mostItems = Math.Max(_mostItems, Items.Count);
                _mostTracks = Math.Max(_mostTracks, Math.Max(Columns.Count, Rows.Count));
                _mostOccupied = Math.Max(_mostOccupied, Occupied.Count);
                Items.Clear();
                Columns.Clear();
                Rows.Clear();
                ExplicitColumns.Clear();
                ExplicitRows.Clear();
                Auto.Clear();
                Areas.Clear();
                Occupied.Clear();
                LineCursors.Clear();
                Spanning.Clear();
            }

            /// <summary>Gives back what is more than four times what the last pass used, as boxes do (Memory-Plan.md ME6).</summary>
            public void Trim()
            {
                Trim(Items, _mostItems);
                Trim(Spanning, _mostItems);
                Trim(Columns, _mostTracks);
                Trim(Rows, _mostTracks);
                Trim(ExplicitColumns, _mostTracks);
                Trim(ExplicitRows, _mostTracks);
                Trim(Auto, _mostTracks);
                if (Occupied.Capacity > 4 * _mostOccupied + Kept)
                    Occupied.TrimExcess(2 * _mostOccupied);
                if (LineCursors.Capacity > 4 * _mostTracks + Kept)
                    LineCursors.TrimExcess(2 * _mostTracks);
                (_mostItems, _mostTracks, _mostOccupied) = (0, 0, 0);
            }

            private static void Trim<T>(List<T> list, int most)
            {
                if (list.Capacity > 4 * most + Kept)
                    list.Capacity = 2 * most;
            }
        }

        // One per depth: laying out or measuring an item reaches the grids inside it while its container's is in use.
        private readonly List<Scratch> _scratch = new List<Scratch>();
        private int _depth;

        /// <summary>At a pass's start: whatever an exception left in use is given back, and what the last pass did not need trimmed.</summary>
        public void Begin()
        {
            while (_depth > 0)
                Return();
            foreach (Scratch scratch in _scratch)
                scratch.Trim();
        }

        private Scratch Rent()
        {
            if (_depth == _scratch.Count)
                _scratch.Add(new Scratch());
            return _scratch[_depth++];
        }

        private void Return() => _scratch[--_depth].Clear();

        /// <summary>Lays out <paramref name="container"/>'s items in a content box <paramref name="contentWidth"/> wide (and <paramref name="definiteHeight"/> high, or -1); returns the content height.</summary>
        public int Layout(LayoutBox container, int contentWidth, int definiteHeight)
        {
            ComputedStyle style = container.Style;
            int columnGap = Gap(style.ColumnGap, contentWidth), rowGap = Gap(style.RowGap, definiteHeight);
            Scratch scratch = Rent();
            foreach (LayoutBox child in container.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                {
                    child.StaticX = container.ContentLeft;
                    child.StaticY = container.ContentTop;
                    engine.Positioned.Defer(child);
                    continue;
                }
                scratch.Items.Add(new GridItem(child));
            }
            Place(container, scratch, contentWidth, definiteHeight, columnGap, rowGap);
            Span<GridItem> items = CollectionsMarshal.AsSpan(scratch.Items);
            Span<Track> columns = CollectionsMarshal.AsSpan(scratch.Columns), rows = CollectionsMarshal.AsSpan(scratch.Rows);

            foreach (ref GridItem item in items)
                (item.MinWidth, item.MaxWidth) = engine.Block.OuterIntrinsicWidths(item.Box);
            SizeTracks(columns, items, scratch.Spanning, contentWidth, columnGap, columnsAxis: true, minContent: false, style.JustifyContent.Keyword);
            Positions(columns, columnGap, contentWidth, style.JustifyContent.Keyword);

            // Rows: each item's height laid out at the width its columns give it.
            foreach (ref GridItem item in items)
            {
                int areaWidth = SizeOf(columns, item.Columns);
                int width = ItemWidth(item.Box, areaWidth, style);
                engine.Block.LayoutAt(item.Box, width, -1, areaWidth, -1, sizing: true);
                item.Height = item.Box.MarginTop + item.Box.Height + item.Box.MarginBottom;
            }
            SizeTracks(rows, items, scratch.Spanning, definiteHeight, rowGap, columnsAxis: false, minContent: false, style.AlignContent.Keyword);
            int height = Total(rows, rowGap);
            Positions(rows, rowGap, definiteHeight >= 0 ? definiteHeight : height, style.AlignContent.Keyword);

            container.FirstBaseline = container.LastBaseline = -1;
            foreach (ref GridItem item in items)
            {
                LayoutBox box = item.Box;
                int areaWidth = SizeOf(columns, item.Columns);
                int areaHeight = SizeOf(rows, item.Rows);
                int width = ItemWidth(box, areaWidth, style);
                int forced = Stretches(box, style, vertical: true) ? Math.Max(0, areaHeight - box.MarginTop - box.MarginBottom) : -1;
                engine.Block.LayoutAt(box, width, forced, areaWidth, areaHeight);
                box.X = container.ContentLeft + columns[item.Columns.Start].Position + Offset(box, style, areaWidth, vertical: false);
                box.Y = container.ContentTop + rows[item.Rows.Start].Position + Offset(box, style, areaHeight, vertical: true);
                if (container.FirstBaseline < 0 && item.Rows.Start == 0 && box.FirstBaseline >= 0)
                    container.FirstBaseline = container.LastBaseline = box.Y + box.FirstBaseline;
            }
            Return();
            return height;
        }

        /// <summary>The container's min-content and max-content widths: its columns sized under each constraint (§12.1).</summary>
        public (int Min, int Max) IntrinsicWidths(LayoutBox container)
        {
            ComputedStyle style = container.Style;
            int columnGap = Gap(style.ColumnGap, -1);
            Scratch scratch = Rent();
            foreach (LayoutBox child in container.Children)
            {
                if (!PositionedLayout.IsOutOfFlow(child))
                    scratch.Items.Add(new GridItem(child));
            }
            Place(container, scratch, -1, -1, columnGap, 0);
            Span<GridItem> items = CollectionsMarshal.AsSpan(scratch.Items);
            Span<Track> columns = CollectionsMarshal.AsSpan(scratch.Columns);
            foreach (ref GridItem item in items)
                (item.MinWidth, item.MaxWidth) = engine.Block.OuterIntrinsicWidths(item.Box);
            SizeTracks(columns, items, scratch.Spanning, -1, columnGap, columnsAxis: true, minContent: true, CssKeywords.Normal);
            int min = Total(columns, columnGap);
            SizeTracks(columns, items, scratch.Spanning, -1, columnGap, columnsAxis: true, minContent: false, CssKeywords.Normal);
            int max = Total(columns, columnGap);
            Return();
            return (min, max);
        }

        private static int Gap(CompactValue gap, int basis) => BlockLayout.Resolve(gap, basis) ?? 0;

        // ---- the explicit grid and placement (§7, §8) ----

        /// <summary>Places the scratch's items and makes the tracks of the implicit grid, explicit ones first in each axis (after any implicit ones before line 1).</summary>
        private static void Place(LayoutBox container, Scratch scratch, int width, int height, int columnGap, int rowGap)
        {
            ComputedStyle style = container.Style;
            FindAreas(style.GridTemplateAreas, scratch.Areas, out int areaRows, out int areaColumns);
            Expand(style.GridTemplateColumns, width, columnGap, scratch.ExplicitColumns, out int autoFitColumns, out int repeatColumnsAt);
            Expand(style.GridTemplateRows, height, rowGap, scratch.ExplicitRows, out int autoFitRows, out int repeatRowsAt);
            int columnCount = Math.Max(scratch.ExplicitColumns.Count, areaColumns), rowCount = Math.Max(scratch.ExplicitRows.Count, areaRows);
            Span<GridItem> items = CollectionsMarshal.AsSpan(scratch.Items);

            // Lines resolved to track indices relative to the explicit grid; negative indices are implicit tracks before it.
            foreach (ref GridItem item in items)
            {
                LayoutBox box = item.Box;
                bool element = box.Element != null;
                item.Columns = LinesOf(element ? box.Style.GridColumnStart : default, element ? box.Style.GridColumnEnd : default, columnCount, scratch.Areas, columns: true);
                item.Rows = LinesOf(element ? box.Style.GridRowStart : default, element ? box.Style.GridRowEnd : default, rowCount, scratch.Areas, columns: false);
            }
            int lowColumn = 0, lowRow = 0, highColumn = columnCount, highRow = rowCount;
            foreach (ref GridItem item in items)
            {
                if (item.Columns.Definite)
                    (lowColumn, highColumn) = (Math.Min(lowColumn, item.Columns.Start), Math.Max(highColumn, item.Columns.End));
                else
                    highColumn = Math.Max(highColumn, item.Columns.Span);
                if (item.Rows.Definite)
                    (lowRow, highRow) = (Math.Min(lowRow, item.Rows.Start), Math.Max(highRow, item.Rows.End));
                else
                    highRow = Math.Max(highRow, item.Rows.Span);
            }

            bool columnFlow = style.GridAutoFlow.Keyword == CssKeywords.Column
                              || style.GridAutoFlow.Data is ValueList { Items: [{ Keyword: CssKeywords.Column }, ..] };
            bool dense = style.GridAutoFlow.Data is ValueList flow && Array.Exists(flow.Items, static v => v.IsKeyword(CssKeywords.Dense));
            // Work in the flow's axes: "major" is the axis the cursor moves along within a line (columns for row flow).
            HashSet<(int Line, int Major)> occupied = scratch.Occupied;
            int majorLow = columnFlow ? lowRow : lowColumn, majorHigh = columnFlow ? highRow : highColumn;
            void Occupy(Lines line, Lines major)
            {
                for (int l = line.Start; l < line.End; l++)
                    for (int m = major.Start; m < major.End; m++)
                        occupied.Add((l, m));
            }
            bool Free(int line, int lineEnd, int major, int majorEnd)
            {
                for (int l = line; l < lineEnd; l++)
                    for (int m = major; m < majorEnd; m++)
                        if (occupied.Contains((l, m)))
                            return false;
                return true;
            }
            static ref Lines MajorOf(ref GridItem item, bool columnFlow) => ref columnFlow ? ref item.Rows : ref item.Columns;
            static ref Lines LineOf(ref GridItem item, bool columnFlow) => ref columnFlow ? ref item.Columns : ref item.Rows;

            // §8.5 step 1: items with both positions definite; step 2: those locked to a line.
            foreach (ref GridItem item in items)
            {
                if (item.Rows.Definite && item.Columns.Definite)
                    Occupy(LineOf(ref item, columnFlow), MajorOf(ref item, columnFlow));
            }
            foreach (ref GridItem item in items)
            {
                ref Lines major = ref MajorOf(ref item, columnFlow);
                Lines line = LineOf(ref item, columnFlow);
                if (major.Definite || !line.Definite)
                    continue;
                int span = major.Span;
                int at = dense ? majorLow : scratch.LineCursors.GetValueOrDefault(line.Start, majorLow);
                while (!Free(line.Start, line.End, at, at + span))
                    at++;
                major = new Lines(at, at + span, true);
                majorHigh = Math.Max(majorHigh, at + span);
                Occupy(line, major);
                scratch.LineCursors[line.Start] = at + span;
            }
            // Steps 3 and 4: the rest by the cursor, wrapping at the implicit grid's end in the major axis.
            int cursorLine = columnFlow ? lowColumn : lowRow, cursorMajor = majorLow;
            foreach (ref GridItem item in items)
            {
                ref Lines major = ref MajorOf(ref item, columnFlow);
                ref Lines line = ref LineOf(ref item, columnFlow);
                if (line.Definite)
                    continue;
                int lineSpan = line.Span, majorSpan = major.Span;
                if (dense)
                    (cursorLine, cursorMajor) = (columnFlow ? lowColumn : lowRow, majorLow);
                if (major.Definite)
                {
                    if (!dense && major.Start < cursorMajor)
                        cursorLine++;
                    while (!Free(cursorLine, cursorLine + lineSpan, major.Start, major.Start + majorSpan))
                        cursorLine++;
                }
                else
                {
                    while (true)
                    {
                        if (cursorMajor + majorSpan > Math.Max(majorHigh, majorLow + majorSpan))
                        {
                            cursorLine++;
                            cursorMajor = majorLow;
                            continue;
                        }
                        if (Free(cursorLine, cursorLine + lineSpan, cursorMajor, cursorMajor + majorSpan))
                            break;
                        cursorMajor++;
                    }
                    major = new Lines(cursorMajor, cursorMajor + majorSpan, true);
                }
                line = new Lines(cursorLine, cursorLine + lineSpan, true);
                Occupy(line, major);
                cursorMajor = major.End;
            }
            foreach (ref GridItem item in items)
            {
                (lowColumn, highColumn) = (Math.Min(lowColumn, item.Columns.Start), Math.Max(highColumn, item.Columns.End));
                (lowRow, highRow) = (Math.Min(lowRow, item.Rows.Start), Math.Max(highRow, item.Rows.End));
            }
            foreach (ref GridItem item in items)
                (item.Columns, item.Rows) = (item.Columns.From(lowColumn), item.Rows.From(lowRow));
            MakeTracks(scratch.Columns, scratch.ExplicitColumns, style.GridAutoColumns, scratch.Auto, lowColumn, highColumn);
            MakeTracks(scratch.Rows, scratch.ExplicitRows, style.GridAutoRows, scratch.Auto, lowRow, highRow);
            Collapse(CollectionsMarshal.AsSpan(scratch.Columns), items, autoFitColumns, repeatColumnsAt - lowColumn, columns: true);
            Collapse(CollectionsMarshal.AsSpan(scratch.Rows), items, autoFitRows, repeatRowsAt - lowRow, columns: false);
        }

        /// <summary>auto-fit's repeated tracks that no item is in collapse (§7.2.3.2): no size, no gutters.</summary>
        private static void Collapse(Span<Track> tracks, ReadOnlySpan<GridItem> items, int count, int at, bool columns)
        {
            for (int t = Math.Max(at, 0); t < at + count && t < tracks.Length; t++)
            {
                bool used = false;
                foreach (ref readonly GridItem item in items)
                {
                    Lines lines = item.Along(columns);
                    used |= lines.Start <= t && t < lines.End;
                }
                tracks[t].Collapsed = !used;
            }
        }

        /// <summary>The implicit grid's tracks from <paramref name="low"/> to <paramref name="high"/>: the explicit ones where they are, grid-auto-* cycling elsewhere (§7.6).</summary>
        private static void MakeTracks(List<Track> tracks, List<TrackSize> explicitTracks, CssValue auto, List<TrackSize> autoSizes, int low, int high)
        {
            Expand(auto, -1, 0, autoSizes, out _, out _);
            if (autoSizes.Count == 0)
                autoSizes.Add(new TrackSize(CssValue.FromKeyword(CssKeywords.Auto), CssValue.FromKeyword(CssKeywords.Auto)));
            for (int i = low; i < high; i++)
            {
                TrackSize size = i >= 0 && i < explicitTracks.Count ? explicitTracks[i]
                    : i >= explicitTracks.Count ? autoSizes[(i - explicitTracks.Count) % autoSizes.Count]
                    : autoSizes[((i % autoSizes.Count) + autoSizes.Count) % autoSizes.Count];
                tracks.Add(new Track(size));
            }
        }

        /// <summary>
        /// A track list's sizes into <paramref name="sizes"/>, repeat()s expanded: auto-fill and auto-fit repeat as often as fits <paramref name="available"/>
        /// (once when indefinite, §7.2.3.2); <paramref name="autoFit"/> counts auto-fit's repeated tracks, from <paramref name="repeatAt"/>.
        /// </summary>
        private static void Expand(CssValue list, int available, int gap, List<TrackSize> sizes, out int autoFit, out int repeatAt)
        {
            autoFit = 0;
            repeatAt = 0;
            sizes.Clear();
            if (list.Data is not ValueList { Items: var items })
            {
                if (list.Kind != CssValueKind.Keyword || list.Keyword != CssKeywords.None)
                    sizes.Add(SizeOf(list));
                return;
            }
            int fixedTotal = 0;
            CssValue autoRepeat = default;
            foreach (CssValue item in items)
            {
                if (IsFunction(item, CssKeywords.Repeat, out CssValue[] arguments) && arguments[1].Kind == CssValueKind.Keyword)
                    autoRepeat = item;
                else if (IsFunction(item, CssKeywords.Repeat, out arguments))
                {
                    for (int r = 0; r < (int)arguments[1].Number; r++)
                        for (int a = 2; a < arguments.Length; a++)
                            fixedTotal += FixedSize(SizeOf(arguments[a]), available) + gap;
                }
                else
                    fixedTotal += FixedSize(SizeOf(item), available) + gap;
            }
            foreach (CssValue item in items)
            {
                if (!IsFunction(item, CssKeywords.Repeat, out CssValue[] arguments))
                {
                    sizes.Add(SizeOf(item));
                    continue;
                }
                int count;
                if (arguments[1].Kind == CssValueKind.Keyword)
                {
                    int one = 0;
                    for (int a = 2; a < arguments.Length; a++)
                        one += Math.Max(1, FixedSize(SizeOf(arguments[a]), available)) + gap;
                    count = available < 0 ? 1 : Math.Max(1, (available - fixedTotal + gap) / Math.Max(1, one));
                    repeatAt = sizes.Count;
                    if (arguments[1].Keyword == CssKeywords.AutoFit)
                        autoFit = count * (arguments.Length - 2);
                }
                else
                    count = (int)arguments[1].Number;
                for (int r = 0; r < count; r++)
                    for (int a = 2; a < arguments.Length; a++)
                        sizes.Add(SizeOf(arguments[a]));
            }
        }

        /// <summary>A track's size where it is fixed, for counting auto repetitions: its maximum if fixed, else its minimum if fixed, else 0.</summary>
        private static int FixedSize(TrackSize size, int available)
        {
            int? max = size.Max.Kind == CssValueKind.Number ? null : BlockLayout.Resolve(size.Max, available);
            int? min = size.Min.Kind == CssValueKind.Number ? null : BlockLayout.Resolve(size.Min, available);
            return max ?? min ?? 0;
        }

        private static bool IsFunction(CssValue value, int keyword, out CssValue[] items)
        {
            items = value.Data is ValueList list && list.Items.Length > 0 && list.Items[0].IsKeyword(keyword) ? list.Items : null;
            return items != null;
        }

        /// <summary>A track size as its minimum and maximum: a flex factor alone is minmax(auto, flex) (§7.2.4); fit-content(x) is auto, max-content limited to x.</summary>
        private static TrackSize SizeOf(CssValue value)
        {
            if (IsFunction(value, CssKeywords.Minmax, out CssValue[] items))
                return new TrackSize(items[1], items[2]);
            var auto = CssValue.FromKeyword(CssKeywords.Auto);
            if (IsFunction(value, CssKeywords.FitContent, out items))
                return new TrackSize(auto, CssValue.FromKeyword(CssKeywords.MaxContent), FitContent: BlockLayout.Resolve(items[1], -1) ?? -1);
            return value.Kind == CssValueKind.Number ? new TrackSize(auto, value) : new TrackSize(value, value);
        }

        /// <summary>grid-template-areas' named areas as track rectangles (§7.3) into <paramref name="areas"/>, and the grid it makes.</summary>
        private static void FindAreas(CssValue value, Dictionary<int, Area> areas, out int rows, out int columns)
        {
            rows = columns = 0;
            if (value.Data is not ValueList { Items: var items } || items.Length < 2)
                return;
            columns = (int)items[0].Number;
            rows = (items.Length - 1) / columns;
            for (int cell = 1; cell < items.Length; cell++)
            {
                int name = items[cell].Keyword;
                if (name == CssKeywords.None)
                    continue;
                int row = (cell - 1) / columns, column = (cell - 1) % columns;
                areas[name] = areas.TryGetValue(name, out Area area)
                    ? new Area(Math.Min(area.Row, row), Math.Max(area.RowEnd, row + 1), Math.Min(area.Column, column), Math.Max(area.ColumnEnd, column + 1))
                    : new Area(row, row + 1, column, column + 1);
            }
        }

        /// <summary>
        /// An item's start and end lines in one axis as track indices of the explicit grid (§8.3): integers count from either
        /// edge, a name is an area's (or its -start or -end line), span reaches from the other line; definite when either line is.
        /// </summary>
        private static Lines LinesOf(CssValue start, CssValue end, int count, Dictionary<int, Area> areas, bool columns)
        {
            int? s = Line(start, count, areas, columns, isEnd: false, out int startSpan);
            int? e = Line(end, count, areas, columns, isEnd: true, out int endSpan);
            if (s != null && e != null)
            {
                if (e < s)
                    (s, e) = (e, s);
                if (e == s)
                    e = s + 1;
                return new Lines(s.Value, e.Value, true);
            }
            if (s != null)
                return new Lines(s.Value, s.Value + Math.Max(1, endSpan), true);
            if (e != null)
                return new Lines(e.Value - Math.Max(1, startSpan), e.Value, true);
            return new Lines(0, Math.Max(1, startSpan), false);
        }

        private static int? Line(CssValue value, int count, Dictionary<int, Area> areas, bool columns, bool isEnd, out int span)
        {
            span = 0;
            if (IsFunction(value, CssKeywords.Span, out CssValue[] items))
            {
                span = (int)items[1].Number;
                return null;
            }
            if (value.Kind == CssValueKind.Number)
            {
                int n = (int)value.Number;
                return n > 0 ? n - 1 : count + 1 + n;
            }
            if (value.Kind == CssValueKind.Keyword && value.Keyword != CssKeywords.Auto && value.Keyword != 0)
            {
                // An area's name, or its line by the -start and -end names the area makes (§7.3.2).
                if (areas.TryGetValue(value.Keyword, out Area area))
                    return columns ? (isEnd ? area.ColumnEnd : area.Column) : (isEnd ? area.RowEnd : area.Row);
            }
            return null;
        }

        // ---- the track sizing algorithm (§12) ----

        /// <summary>
        /// Sizes the tracks of one axis in <paramref name="available"/> (-1: indefinite): initial sizes, intrinsic
        /// contributions (single-span items, then spanning items spread over their intrinsic tracks), maximised, flexible
        /// tracks expanded, and auto tracks stretched under normal or stretch content distribution.
        /// </summary>
        private static void SizeTracks(Span<Track> tracks, ReadOnlySpan<GridItem> items, List<long> spanning, int available, int gap, bool columnsAxis, bool minContent, int distribution)
        {
            foreach (ref Track track in tracks)
            {
                TrackSize size = track.Size;
                track.Flex = size.Max.Kind == CssValueKind.Number ? size.Max.Number : 0;
                track.Base = track.Collapsed ? 0 : IsIntrinsic(size.Min, available) ? 0 : BlockLayout.Resolve(size.Min, available) ?? 0;
                track.Limit = track.Collapsed ? 0 : track.Flex > 0 ? track.Base : IsIntrinsic(size.Max, available) ? Infinite : Math.Max(track.Base, BlockLayout.Resolve(size.Max, available) ?? 0);
            }
            // §12.5: single-span items first, then spanning items by increasing span.
            spanning.Clear();
            for (int i = 0; i < items.Length; i++)
            {
                ref readonly GridItem item = ref items[i];
                Lines lines = item.Along(columnsAxis);
                if (lines.Span != 1)
                {
                    spanning.Add((long)lines.Span << 32 | (uint)i);
                    continue;
                }
                ref Track track = ref tracks[lines.Start];
                if (track.Collapsed)
                    continue;
                TrackSize size = track.Size;
                if (IsIntrinsic(size.Min, available))
                    track.Base = Math.Max(track.Base, size.Min.IsKeyword(CssKeywords.MaxContent) ? item.Max(columnsAxis, minContent) : item.Min(columnsAxis));
                if (track.Flex == 0 && IsIntrinsic(size.Max, available))
                {
                    int contribution = size.Max.IsKeyword(CssKeywords.MinContent) ? item.Min(columnsAxis) : item.Max(columnsAxis, minContent);
                    if (size.FitContent >= 0)
                        contribution = Math.Min(contribution, Math.Max(size.FitContent, track.Base));
                    track.Limit = track.Limit == Infinite ? contribution : Math.Max(track.Limit, contribution);
                }
            }
            CollectionsMarshal.AsSpan(spanning).Sort();
            foreach (long entry in spanning)
            {
                ref readonly GridItem item = ref items[(int)(uint)entry];
                Lines lines = item.Along(columnsAxis);
                Span<Track> spanned = tracks[lines.Start..lines.End];
                if (CrossesFlex(spanned))
                    continue;
                int gutters = gap * (lines.Span - 1), bases = SumBase(spanned);
                Spread(spanned, item.Min(columnsAxis) - bases - gutters, available, toBase: true);
                int limits = 0;
                foreach (ref Track track in spanned)
                    limits += track.Limit == Infinite ? track.Base : track.Limit;
                Spread(spanned, item.Max(columnsAxis, minContent) - limits - gutters, available, toBase: false);
            }
            foreach (ref Track track in tracks)
            {
                if (track.Limit == Infinite)
                    track.Limit = track.Base;
                track.Limit = Math.Max(track.Limit, track.Base);
            }

            // §12.6: maximise towards the limits.
            int gaps = Gaps(tracks, gap);
            if (available >= 0)
            {
                int free = available - gaps - SumBase(tracks);
                GrowToLimits(tracks, free);
            }
            else
            {
                foreach (ref Track track in tracks)
                    track.Base = Math.Max(track.Base, track.Limit);
            }

            // §12.7: flexible tracks.
            float flexSum = 0;
            foreach (ref Track track in tracks)
                flexSum += track.Flex;
            if (flexSum > 0)
            {
                float frSize;
                if (available >= 0)
                    frSize = FindFrSize(tracks, available - gaps);
                else
                {
                    frSize = 0;
                    foreach (ref Track track in tracks)
                    {
                        if (track.Flex > 0)
                            frSize = Math.Max(frSize, track.Flex > 1 ? track.Base / track.Flex : track.Base);
                    }
                    foreach (ref readonly GridItem item in items)
                    {
                        Lines lines = item.Along(columnsAxis);
                        Span<Track> spanned = tracks[lines.Start..lines.End];
                        if (!CrossesFlex(spanned))
                            continue;
                        float flex = 0;
                        int fixedPart = gap * (lines.Span - 1);
                        foreach (ref Track track in spanned)
                        {
                            if (track.Flex > 0)
                                flex += track.Flex;
                            else
                                fixedPart += track.Base;
                        }
                        frSize = Math.Max(frSize, (item.Max(columnsAxis, minContent) - fixedPart) / Math.Max(1, flex));
                    }
                }
                // Each flexible track's share as the difference of rounded running totals: the units lost to rounding go to the later tracks, as Chromium's do.
                double running = 0;
                int given = 0;
                foreach (ref Track track in tracks)
                {
                    if (track.Flex <= 0 || track.Collapsed || track.Base > frSize * track.Flex)
                        continue;
                    running += frSize * track.Flex;
                    int size = (int)Math.Floor(running + 1e-3) - given;
                    given += size;
                    track.Base = Math.Max(track.Base, size);
                }
            }

            // §12.8: auto tracks stretched over what is left.
            if (available >= 0 && distribution is CssKeywords.Normal or CssKeywords.Stretch)
            {
                int free = available - gaps - SumBase(tracks);
                int autos = 0;
                foreach (ref Track track in tracks)
                    autos += track.Size.Max.IsKeyword(CssKeywords.Auto) && !track.Collapsed ? 1 : 0;
                if (free > 0 && autos > 0)
                {
                    // The units left over go to the last tracks, as Chromium's distribution leaves them.
                    int share = free / autos, rest = free - share * autos, seen = 0;
                    foreach (ref Track track in tracks)
                    {
                        if (!track.Size.Max.IsKeyword(CssKeywords.Auto) || track.Collapsed)
                            continue;
                        track.Base += share + (seen++ >= autos - rest ? 1 : 0);
                    }
                }
            }
        }

        /// <summary>Whether a sizing function is intrinsic: auto, min-content, max-content, or a percentage of an indefinite size.</summary>
        private static bool IsIntrinsic(CssValue size, int available)
            => size.Kind == CssValueKind.Keyword || (size.Kind is CssValueKind.Percentage or CssValueKind.Sum && available < 0);

        private static bool CrossesFlex(Span<Track> tracks)
        {
            foreach (ref Track track in tracks)
            {
                if (track.Flex > 0)
                    return true;
            }
            return false;
        }

        private static int SumBase(Span<Track> tracks)
        {
            int sum = 0;
            foreach (ref Track track in tracks)
                sum += track.Base;
            return sum;
        }

        /// <summary>The gutters between tracks that are not collapsed.</summary>
        private static int Gaps(Span<Track> tracks, int gap)
        {
            int count = 0;
            foreach (ref Track track in tracks)
                count += track.Collapsed ? 0 : 1;
            return gap * Math.Max(0, count - 1);
        }

        /// <summary>
        /// Spreads <paramref name="extra"/> equally over the spanned tracks whose minimum (<paramref name="toBase"/>) or
        /// inflexible maximum is intrinsic, into their bases or their limits (§12.5.1, without its finer phases).
        /// </summary>
        private static void Spread(Span<Track> tracks, int extra, int available, bool toBase)
        {
            if (extra <= 0)
                return;
            int count = 0;
            foreach (ref Track track in tracks)
                count += Takes(track) ? 1 : 0;
            if (count == 0)
                return;
            int share = extra / count, rest = extra - share * count, seen = 0;
            foreach (ref Track track in tracks)
            {
                if (!Takes(track))
                    continue;
                int add = share + (seen++ >= count - rest ? 1 : 0);
                if (toBase)
                    track.Base += add;
                else
                    track.Limit = (track.Limit == Infinite ? track.Base : track.Limit) + add;
            }

            bool Takes(in Track track)
                => !track.Collapsed && (toBase ? IsIntrinsic(track.Size.Min, available) : track.Flex == 0 && IsIntrinsic(track.Size.Max, available));
        }

        /// <summary>Grows the tracks' bases equally towards their limits until <paramref name="free"/> is used (§12.6).</summary>
        private static void GrowToLimits(Span<Track> tracks, int free)
        {
            while (free > 0)
            {
                int growing = 0;
                foreach (ref Track track in tracks)
                    growing += track.Limit > track.Base ? 1 : 0;
                if (growing == 0)
                    return;
                // Equal shares, the units left over to the last tracks; those that reach their limits stop, and the rest goes round again.
                int share = free / growing, rest = free - share * growing, seen = 0, before = free;
                foreach (ref Track track in tracks)
                {
                    if (track.Limit <= track.Base)
                        continue;
                    int add = Math.Min(share + (seen++ >= growing - rest ? 1 : 0), track.Limit - track.Base);
                    track.Base += add;
                    free -= add;
                }
                if (free == before)
                    return;
            }
        }

        /// <summary>The size of 1fr in <paramref name="space"/> (§12.7.1): tracks whose base exceeds their share are taken as inflexible, until none does.</summary>
        private static float FindFrSize(Span<Track> tracks, int space)
        {
            foreach (ref Track track in tracks)
                track.Inflexible = false;
            while (true)
            {
                int left = space;
                float flex = 0;
                foreach (ref Track track in tracks)
                {
                    if (track.Flex > 0 && !track.Inflexible && !track.Collapsed)
                        flex += track.Flex;
                    else
                        left -= track.Base;
                }
                float fr = Math.Max(0, left) / Math.Max(1f, flex);
                bool changed = false;
                foreach (ref Track track in tracks)
                {
                    if (track.Flex > 0 && !track.Inflexible && track.Base > fr * track.Flex)
                    {
                        track.Inflexible = true;
                        changed = true;
                    }
                }
                if (!changed)
                    return fr;
            }
        }

        /// <summary>Each track's offset from the content edge, the content distributed by justify-content or align-content (§10.5).</summary>
        private static void Positions(Span<Track> tracks, int gap, int size, int distribution)
        {
            int total = Total(tracks, gap), free = size >= 0 ? size - total : 0;
            int count = 0;
            foreach (ref Track track in tracks)
                count += track.Collapsed ? 0 : 1;
            (int start, double between) = free <= 0 && distribution is not (CssKeywords.Center or CssKeywords.End or CssKeywords.FlexEnd or CssKeywords.Right) ? (0, 0) : distribution switch
            {
                CssKeywords.End or CssKeywords.FlexEnd or CssKeywords.Right => (free, 0),
                CssKeywords.Center => (free / 2, 0),
                CssKeywords.SpaceBetween => (0, count > 1 ? free / (double)(count - 1) : 0),
                CssKeywords.SpaceAround => (free / (2 * Math.Max(1, count)), free / (double)Math.Max(1, count)),
                CssKeywords.SpaceEvenly => (free / (count + 1), free / (double)(count + 1)),
                _ => (0, 0),
            };
            double at = start;
            bool first = true;
            foreach (ref Track track in tracks)
            {
                if (track.Collapsed)
                {
                    track.Position = (int)Math.Round(at);
                    continue;
                }
                if (!first)
                    at += gap + between;
                track.Position = (int)Math.Round(at);
                at += track.Base;
                first = false;
            }
        }

        private static int Total(Span<Track> tracks, int gap) => SumBase(tracks) + Gaps(tracks, gap);

        /// <summary>The size of the tracks between <paramref name="lines"/> with the gutters between them: a grid area's.</summary>
        private static int SizeOf(ReadOnlySpan<Track> tracks, Lines lines)
        {
            if (lines.End <= lines.Start)
                return 0;
            ref readonly Track last = ref tracks[lines.End - 1];
            return last.Position + last.Base - tracks[lines.Start].Position;
        }

        // ---- items in their areas (§11) ----

        private static int Self(LayoutBox box, ComputedStyle container, bool vertical)
        {
            int self = box.Element == null ? CssKeywords.Auto : vertical ? box.Style.AlignSelf.Keyword : box.Style.JustifySelf.Keyword;
            if (self == CssKeywords.Auto)
                self = vertical ? container.AlignItems.Keyword : container.JustifyItems.Keyword;
            return self is CssKeywords.Normal or CssKeywords.Legacy ? (box.Replaced ? CssKeywords.Start : CssKeywords.Stretch) : self;
        }

        /// <summary>Whether the item fills its area along an axis: stretch, its size auto, no auto margin on that axis.</summary>
        private static bool Stretches(LayoutBox box, ComputedStyle container, bool vertical)
        {
            if (Self(box, container, vertical) != CssKeywords.Stretch)
                return false;
            if (box.Element == null)
                return true;
            ComputedStyle style = box.Style;
            return (vertical ? BlockLayout.AutoHeight(style.Height) : style.Width.IsKeyword(CssKeywords.Auto))
                   && !(vertical ? style.MarginTop.IsKeyword(CssKeywords.Auto) || style.MarginBottom.IsKeyword(CssKeywords.Auto)
                                 : style.MarginLeft.IsKeyword(CssKeywords.Auto) || style.MarginRight.IsKeyword(CssKeywords.Auto));
        }

        /// <summary>The item's border-box width in an area <paramref name="areaWidth"/> wide: the area's less its margins when it stretches, else its own or fit-content.</summary>
        private int ItemWidth(LayoutBox box, int areaWidth, ComputedStyle container)
        {
            if (box.Element != null)
                BlockLayout.BoxModel(box, areaWidth);
            int horizontal = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            int available = Math.Max(0, areaWidth - box.MarginLeft - box.MarginRight);
            if (Stretches(box, container, vertical: false))
                return engine.Block.ClampWidth(box, Math.Max(0, available - horizontal), areaWidth, horizontal) + horizontal;
            int content = engine.Block.UsedWidth(box, areaWidth, areaWidth, -1, shrinkToFit: true, autoMargins: false);
            return content + horizontal;
        }

        /// <summary>Where the item's border box goes in its area along an axis: auto margins first, then its alignment (§11.2, §11.3).</summary>
        private static int Offset(LayoutBox box, ComputedStyle container, int area, bool vertical)
        {
            int size = vertical ? box.Height : box.Width;
            int before = vertical ? box.MarginTop : box.MarginLeft, after = vertical ? box.MarginBottom : box.MarginRight;
            int free = area - size - before - after;
            if (box.Element != null)
            {
                ComputedStyle style = box.Style;
                bool autoBefore = (vertical ? style.MarginTop : style.MarginLeft).IsKeyword(CssKeywords.Auto);
                bool autoAfter = (vertical ? style.MarginBottom : style.MarginRight).IsKeyword(CssKeywords.Auto);
                if (autoBefore || autoAfter)
                    return before + (free <= 0 ? 0 : autoBefore && autoAfter ? free / 2 : autoBefore ? free : 0);
            }
            return before + Self(box, container, vertical) switch
            {
                CssKeywords.End or CssKeywords.FlexEnd or CssKeywords.SelfEnd or CssKeywords.Right => free,
                CssKeywords.Center => free / 2,
                _ => 0,
            };
        }
    }
}
