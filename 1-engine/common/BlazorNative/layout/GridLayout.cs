using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Grid layout (CSS Grid 2, Web-Pages-Plan.md WE16): the explicit grid from the templates and areas, items placed by
    /// their lines or auto-placed (§8.5), tracks sized by §12's algorithm (intrinsic contributions, maximised, flexible
    /// tracks expanded, auto tracks stretched), then each item laid out in its area and aligned in it.
    /// </summary>
    internal sealed class GridLayout(LayoutEngine engine)
    {
        private const int Infinite = int.MaxValue;

        /// <summary>A track's sizing function (§7.2): its minimum and maximum, a length-percentage, a keyword or a flex factor (a number).</summary>
        private readonly record struct TrackSize(CssValue Min, CssValue Max, int FitContent = -1);

        private sealed class Track
        {
            public TrackSize Size;
            public int Base, Limit;
            public float Flex;
            public bool Collapsed;
            public int Position;
        }

        private sealed class GridItem
        {
            public LayoutBox Box;
            public int Row, RowEnd, Column, ColumnEnd;      // track indices, end exclusive
            public int MinWidth, MaxWidth, Height;          // outer contributions
        }

        /// <summary>Lays out <paramref name="container"/>'s items in a content box <paramref name="contentWidth"/> wide (and <paramref name="definiteHeight"/> high, or -1); returns the content height.</summary>
        public int Layout(LayoutBox container, int contentWidth, int definiteHeight)
        {
            ComputedStyle style = container.Style;
            int columnGap = Gap(style.ColumnGap, contentWidth), rowGap = Gap(style.RowGap, definiteHeight);
            var items = new List<GridItem>();
            foreach (LayoutBox child in container.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                {
                    child.StaticX = container.ContentLeft;
                    child.StaticY = container.ContentTop;
                    engine.Positioned.Defer(child);
                    continue;
                }
                items.Add(new GridItem { Box = child });
            }
            (List<Track> columns, List<Track> rows) = Place(container, items, contentWidth, definiteHeight, columnGap, rowGap);

            foreach (GridItem item in items)
                (item.MinWidth, item.MaxWidth) = engine.Block.OuterIntrinsicWidths(item.Box);
            SizeTracks(columns, items, contentWidth, columnGap, columnsAxis: true, minContent: false, style.JustifyContent.Keyword);
            Positions(columns, columnGap, contentWidth, style.JustifyContent.Keyword);

            // Rows: each item's height laid out at the width its columns give it.
            foreach (GridItem item in items)
            {
                int areaWidth = Span(columns, item.Column, item.ColumnEnd, columnGap);
                int width = ItemWidth(item.Box, areaWidth, style);
                engine.Block.LayoutAt(item.Box, width, -1, areaWidth, -1, sizing: true);
                item.Height = item.Box.MarginTop + item.Box.Height + item.Box.MarginBottom;
            }
            SizeTracks(rows, items, definiteHeight, rowGap, columnsAxis: false, minContent: false, style.AlignContent.Keyword);
            int height = Total(rows, rowGap);
            Positions(rows, rowGap, definiteHeight >= 0 ? definiteHeight : height, style.AlignContent.Keyword);

            container.FirstBaseline = container.LastBaseline = -1;
            foreach (GridItem item in items)
            {
                LayoutBox box = item.Box;
                int areaWidth = Span(columns, item.Column, item.ColumnEnd, columnGap);
                int areaHeight = Span(rows, item.Row, item.RowEnd, rowGap);
                int width = ItemWidth(box, areaWidth, style);
                int forced = Stretches(box, style, vertical: true) ? Math.Max(0, areaHeight - box.MarginTop - box.MarginBottom) : -1;
                engine.Block.LayoutAt(box, width, forced, areaWidth, areaHeight);
                box.X = container.ContentLeft + columns[item.Column].Position + Offset(box, style, areaWidth, vertical: false);
                box.Y = container.ContentTop + rows[item.Row].Position + Offset(box, style, areaHeight, vertical: true);
                if (container.FirstBaseline < 0 && item.Row == 0 && box.FirstBaseline >= 0)
                    container.FirstBaseline = container.LastBaseline = box.Y + box.FirstBaseline;
            }
            return height;
        }

        /// <summary>The container's min-content and max-content widths: its columns sized under each constraint (§12.1).</summary>
        public (int Min, int Max) IntrinsicWidths(LayoutBox container)
        {
            ComputedStyle style = container.Style;
            int columnGap = Gap(style.ColumnGap, -1);
            var items = new List<GridItem>();
            foreach (LayoutBox child in container.Children)
            {
                if (!PositionedLayout.IsOutOfFlow(child))
                    items.Add(new GridItem { Box = child });
            }
            foreach (GridItem item in items)
                (item.MinWidth, item.MaxWidth) = engine.Block.OuterIntrinsicWidths(item.Box);
            (List<Track> columns, _) = Place(container, items, -1, -1, columnGap, 0);
            SizeTracks(columns, items, -1, columnGap, columnsAxis: true, minContent: true, CssKeywords.Normal);
            int min = Total(columns, columnGap);
            (columns, _) = Place(container, items, -1, -1, columnGap, 0);
            SizeTracks(columns, items, -1, columnGap, columnsAxis: true, minContent: false, CssKeywords.Normal);
            return (min, Total(columns, columnGap));
        }

        private static int Gap(CompactValue gap, int basis) => BlockLayout.Resolve(gap, basis) ?? 0;

        // ---- the explicit grid and placement (§7, §8) ----

        /// <summary>Places the items and returns the tracks of the implicit grid, explicit ones first in each axis (after any implicit ones before line 1).</summary>
        private (List<Track> Columns, List<Track> Rows) Place(LayoutBox container, List<GridItem> items, int width, int height, int columnGap, int rowGap)
        {
            ComputedStyle style = container.Style;
            var areas = Areas(style.GridTemplateAreas, out int areaRows, out int areaColumns);
            List<TrackSize> explicitColumns = Expand(style.GridTemplateColumns, width, columnGap, out int autoFitColumns, out int repeatColumnsAt);
            List<TrackSize> explicitRows = Expand(style.GridTemplateRows, height, rowGap, out int autoFitRows, out int repeatRowsAt);
            int columnCount = Math.Max(explicitColumns.Count, areaColumns), rowCount = Math.Max(explicitRows.Count, areaRows);

            // Lines resolved to track indices relative to the explicit grid; negative indices are implicit tracks before it.
            var columnsOf = new (int Start, int End, bool Definite)[items.Count];
            var rowsOf = new (int Start, int End, bool Definite)[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                LayoutBox box = items[i].Box;
                bool element = box.Element != null;
                columnsOf[i] = Lines(element ? box.Style.GridColumnStart : default, element ? box.Style.GridColumnEnd : default, columnCount, areas, columns: true);
                rowsOf[i] = Lines(element ? box.Style.GridRowStart : default, element ? box.Style.GridRowEnd : default, rowCount, areas, columns: false);
            }
            int lowColumn = 0, lowRow = 0, highColumn = columnCount, highRow = rowCount;
            for (int i = 0; i < items.Count; i++)
            {
                if (columnsOf[i].Definite)
                    (lowColumn, highColumn) = (Math.Min(lowColumn, columnsOf[i].Start), Math.Max(highColumn, columnsOf[i].End));
                else
                    highColumn = Math.Max(highColumn, columnsOf[i].End - columnsOf[i].Start);
                if (rowsOf[i].Definite)
                    (lowRow, highRow) = (Math.Min(lowRow, rowsOf[i].Start), Math.Max(highRow, rowsOf[i].End));
                else
                    highRow = Math.Max(highRow, rowsOf[i].End - rowsOf[i].Start);
            }

            bool columnFlow = style.GridAutoFlow.Keyword == CssKeywords.Column
                              || style.GridAutoFlow.Data is ValueList { Items: [{ Keyword: CssKeywords.Column }, ..] };
            bool dense = style.GridAutoFlow.Data is ValueList flow && Array.Exists(flow.Items, v => v.IsKeyword(CssKeywords.Dense));
            // Work in the flow's axes: "major" is the axis the cursor moves along within a line (columns for row flow).
            var occupied = new HashSet<(int Line, int Major)>();
            int majorLow = columnFlow ? lowRow : lowColumn, majorHigh = columnFlow ? highRow : highColumn;
            void Occupy(int line, int lineEnd, int major, int majorEnd)
            {
                for (int l = line; l < lineEnd; l++)
                    for (int m = major; m < majorEnd; m++)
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
            ref (int Start, int End, bool Definite) MajorOf(int i) => ref columnFlow ? ref rowsOf[i] : ref columnsOf[i];
            ref (int Start, int End, bool Definite) LineOf(int i) => ref columnFlow ? ref columnsOf[i] : ref rowsOf[i];

            // §8.5 step 1: items with both positions definite; step 2: those locked to a line.
            for (int i = 0; i < items.Count; i++)
            {
                if (MajorOf(i).Definite && LineOf(i).Definite)
                    Occupy(LineOf(i).Start, LineOf(i).End, MajorOf(i).Start, MajorOf(i).End);
            }
            var lineCursors = new Dictionary<int, int>();
            for (int i = 0; i < items.Count; i++)
            {
                if (MajorOf(i).Definite || !LineOf(i).Definite)
                    continue;
                int span = MajorOf(i).End - MajorOf(i).Start;
                int line = LineOf(i).Start, lineEnd = LineOf(i).End;
                int major = dense ? majorLow : lineCursors.GetValueOrDefault(line, majorLow);
                while (!Free(line, lineEnd, major, major + span))
                    major++;
                MajorOf(i) = (major, major + span, true);
                majorHigh = Math.Max(majorHigh, major + span);
                Occupy(line, lineEnd, major, major + span);
                lineCursors[line] = major + span;
            }
            // Steps 3 and 4: the rest by the cursor, wrapping at the implicit grid's end in the major axis.
            int cursorLine = columnFlow ? lowColumn : lowRow, cursorMajor = majorLow;
            for (int i = 0; i < items.Count; i++)
            {
                if (LineOf(i).Definite)
                    continue;
                int lineSpan = LineOf(i).End - LineOf(i).Start, majorSpan = MajorOf(i).End - MajorOf(i).Start;
                if (dense)
                    (cursorLine, cursorMajor) = (columnFlow ? lowColumn : lowRow, majorLow);
                if (MajorOf(i).Definite)
                {
                    int major = MajorOf(i).Start;
                    if (!dense && major < cursorMajor)
                        cursorLine++;
                    while (!Free(cursorLine, cursorLine + lineSpan, major, major + majorSpan))
                        cursorLine++;
                    cursorMajor = major;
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
                    MajorOf(i) = (cursorMajor, cursorMajor + majorSpan, true);
                }
                LineOf(i) = (cursorLine, cursorLine + lineSpan, true);
                Occupy(cursorLine, cursorLine + lineSpan, MajorOf(i).Start, MajorOf(i).End);
                cursorMajor = MajorOf(i).End;
            }
            for (int i = 0; i < items.Count; i++)
            {
                (lowColumn, highColumn) = (Math.Min(lowColumn, columnsOf[i].Start), Math.Max(highColumn, columnsOf[i].End));
                (lowRow, highRow) = (Math.Min(lowRow, rowsOf[i].Start), Math.Max(highRow, rowsOf[i].End));
            }
            var columnTracks = Tracks(explicitColumns, style.GridAutoColumns, lowColumn, highColumn);
            var rowTracks = Tracks(explicitRows, style.GridAutoRows, lowRow, highRow);
            for (int i = 0; i < items.Count; i++)
            {
                GridItem item = items[i];
                (item.Column, item.ColumnEnd) = (columnsOf[i].Start - lowColumn, columnsOf[i].End - lowColumn);
                (item.Row, item.RowEnd) = (rowsOf[i].Start - lowRow, rowsOf[i].End - lowRow);
            }
            Collapse(columnTracks, items, autoFitColumns, repeatColumnsAt - lowColumn, columns: true);
            Collapse(rowTracks, items, autoFitRows, repeatRowsAt - lowRow, columns: false);
            return (columnTracks, rowTracks);
        }

        /// <summary>auto-fit's repeated tracks that no item is in collapse (§7.2.3.2): no size, no gutters.</summary>
        private static void Collapse(List<Track> tracks, List<GridItem> items, int count, int at, bool columns)
        {
            for (int t = at; t < at + count && t < tracks.Count; t++)
            {
                if (t < 0)
                    continue;
                bool used = items.Exists(i => columns ? i.Column <= t && t < i.ColumnEnd : i.Row <= t && t < i.RowEnd);
                tracks[t].Collapsed = !used;
            }
        }

        /// <summary>The implicit grid's tracks from <paramref name="low"/> to <paramref name="high"/>: the explicit ones where they are, grid-auto-* cycling elsewhere (§7.6).</summary>
        private static List<Track> Tracks(List<TrackSize> explicitTracks, CssValue auto, int low, int high)
        {
            List<TrackSize> autoSizes = Expand(auto, -1, 0, out _, out _);
            if (autoSizes.Count == 0)
                autoSizes.Add(new TrackSize(CssValue.FromKeyword(CssKeywords.Auto), CssValue.FromKeyword(CssKeywords.Auto)));
            var tracks = new List<Track>(high - low);
            for (int i = low; i < high; i++)
            {
                TrackSize size = i >= 0 && i < explicitTracks.Count ? explicitTracks[i]
                    : i >= explicitTracks.Count ? autoSizes[(i - explicitTracks.Count) % autoSizes.Count]
                    : autoSizes[((i % autoSizes.Count) + autoSizes.Count) % autoSizes.Count];
                tracks.Add(new Track { Size = size });
            }
            return tracks;
        }

        /// <summary>
        /// A track list's sizes, repeat()s expanded: auto-fill and auto-fit repeat as often as fits <paramref name="available"/>
        /// (once when indefinite, §7.2.3.2); <paramref name="autoFit"/> counts auto-fit's repeated tracks, from <paramref name="repeatAt"/>.
        /// </summary>
        private static List<TrackSize> Expand(CssValue list, int available, int gap, out int autoFit, out int repeatAt)
        {
            autoFit = 0;
            repeatAt = 0;
            var sizes = new List<TrackSize>();
            if (list.Data is not ValueList { Items: var items })
            {
                if (list.Kind != CssValueKind.Keyword || list.Keyword != CssKeywords.None)
                    sizes.Add(SizeOf(list));
                return sizes;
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
            return sizes;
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

        /// <summary>grid-template-areas' named areas as track rectangles (§7.3), and the grid it makes.</summary>
        private static Dictionary<int, (int Row, int RowEnd, int Column, int ColumnEnd)> Areas(CssValue value, out int rows, out int columns)
        {
            rows = columns = 0;
            var areas = new Dictionary<int, (int, int, int, int)>();
            if (value.Data is not ValueList { Items: var items } || items.Length < 2)
                return areas;
            columns = (int)items[0].Number;
            rows = (items.Length - 1) / columns;
            for (int cell = 1; cell < items.Length; cell++)
            {
                int name = items[cell].Keyword;
                if (name == CssKeywords.None)
                    continue;
                int row = (cell - 1) / columns, column = (cell - 1) % columns;
                areas[name] = areas.TryGetValue(name, out var area)
                    ? (Math.Min(area.Item1, row), Math.Max(area.Item2, row + 1), Math.Min(area.Item3, column), Math.Max(area.Item4, column + 1))
                    : (row, row + 1, column, column + 1);
            }
            return areas;
        }

        /// <summary>
        /// An item's start and end lines in one axis as track indices of the explicit grid (§8.3): integers count from either
        /// edge, a name is an area's (or its -start or -end line), span reaches from the other line; definite when either line is.
        /// </summary>
        private static (int Start, int End, bool Definite) Lines(CssValue start, CssValue end, int count,
            Dictionary<int, (int Row, int RowEnd, int Column, int ColumnEnd)> areas, bool columns)
        {
            int? s = Line(start, count, areas, columns, isEnd: false, out int startSpan);
            int? e = Line(end, count, areas, columns, isEnd: true, out int endSpan);
            if (s != null && e != null)
            {
                if (e < s)
                    (s, e) = (e, s);
                if (e == s)
                    e = s + 1;
                return (s.Value, e.Value, true);
            }
            if (s != null)
                return (s.Value, s.Value + Math.Max(1, endSpan), true);
            if (e != null)
                return (e.Value - Math.Max(1, startSpan), e.Value, true);
            return (0, Math.Max(1, startSpan), false);
        }

        private static int? Line(CssValue value, int count, Dictionary<int, (int Row, int RowEnd, int Column, int ColumnEnd)> areas, bool columns, bool isEnd, out int span)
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
                foreach ((int name, var area) in areas)
                {
                    if (name == value.Keyword)
                        return columns ? (isEnd ? area.ColumnEnd : area.Column) : (isEnd ? area.RowEnd : area.Row);
                }
            }
            return null;
        }

        // ---- the track sizing algorithm (§12) ----

        /// <summary>
        /// Sizes the tracks of one axis in <paramref name="available"/> (-1: indefinite): initial sizes, intrinsic
        /// contributions (single-span items, then spanning items spread over their intrinsic tracks), maximised, flexible
        /// tracks expanded, and auto tracks stretched under normal or stretch content distribution.
        /// </summary>
        private static void SizeTracks(List<Track> tracks, List<GridItem> items, int available, int gap, bool columnsAxis, bool minContent, int distribution)
        {
            foreach (Track track in tracks)
            {
                TrackSize size = track.Size;
                track.Flex = size.Max.Kind == CssValueKind.Number ? size.Max.Number : 0;
                track.Base = track.Collapsed ? 0 : IsIntrinsic(size.Min, available) ? 0 : BlockLayout.Resolve(size.Min, available) ?? 0;
                track.Limit = track.Collapsed ? 0 : track.Flex > 0 ? track.Base : IsIntrinsic(size.Max, available) ? Infinite : Math.Max(track.Base, BlockLayout.Resolve(size.Max, available) ?? 0);
            }
            int Min(GridItem i) => columnsAxis ? i.MinWidth : i.Height;
            int Max(GridItem i) => columnsAxis ? (minContent ? i.MinWidth : i.MaxWidth) : i.Height;
            (int Start, int End) SpanOf(GridItem i) => columnsAxis ? (i.Column, i.ColumnEnd) : (i.Row, i.RowEnd);
            bool CrossesFlex(GridItem i)
            {
                (int s, int e) = SpanOf(i);
                for (int t = s; t < e; t++)
                    if (tracks[t].Flex > 0)
                        return true;
                return false;
            }

            // §12.5: single-span items first, then spanning items by increasing span.
            var spanning = new List<GridItem>();
            foreach (GridItem item in items)
            {
                (int s, int e) = SpanOf(item);
                if (e - s != 1)
                {
                    spanning.Add(item);
                    continue;
                }
                Track track = tracks[s];
                if (track.Collapsed)
                    continue;
                TrackSize size = track.Size;
                if (IsIntrinsic(size.Min, available))
                    track.Base = Math.Max(track.Base, size.Min.IsKeyword(CssKeywords.MaxContent) ? Max(item) : Min(item));
                if (track.Flex == 0 && IsIntrinsic(size.Max, available))
                {
                    int contribution = size.Max.IsKeyword(CssKeywords.MinContent) ? Min(item) : Max(item);
                    if (size.FitContent >= 0)
                        contribution = Math.Min(contribution, Math.Max(size.FitContent, track.Base));
                    track.Limit = track.Limit == Infinite ? contribution : Math.Max(track.Limit, contribution);
                }
            }
            spanning.Sort((a, b) => (SpanOf(a).End - SpanOf(a).Start).CompareTo(SpanOf(b).End - SpanOf(b).Start));
            foreach (GridItem item in spanning)
            {
                if (CrossesFlex(item))
                    continue;
                (int s, int e) = SpanOf(item);
                Spread(tracks, s, e, Min(item) - Sum(tracks, s, e, t => t.Base) - gap * (e - s - 1), t => IsIntrinsic(t.Size.Min, available), toBase: true);
                Spread(tracks, s, e, Max(item) - Sum(tracks, s, e, t => t.Limit == Infinite ? t.Base : t.Limit) - gap * (e - s - 1), t => t.Flex == 0 && IsIntrinsic(t.Size.Max, available), toBase: false);
            }
            foreach (Track track in tracks)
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
                foreach (Track track in tracks)
                    track.Base = Math.Max(track.Base, track.Limit);
            }

            // §12.7: flexible tracks.
            float flexSum = 0;
            foreach (Track track in tracks)
                flexSum += track.Flex;
            if (flexSum > 0)
            {
                float frSize;
                if (available >= 0)
                    frSize = FindFrSize(tracks, available - gaps);
                else
                {
                    frSize = 0;
                    foreach (Track track in tracks)
                    {
                        if (track.Flex > 0)
                            frSize = Math.Max(frSize, track.Flex > 1 ? track.Base / track.Flex : track.Base);
                    }
                    foreach (GridItem item in items)
                    {
                        if (!CrossesFlex(item))
                            continue;
                        (int s, int e) = SpanOf(item);
                        float flex = 0;
                        int fixedPart = gap * (e - s - 1);
                        for (int t = s; t < e; t++)
                        {
                            if (tracks[t].Flex > 0)
                                flex += tracks[t].Flex;
                            else
                                fixedPart += tracks[t].Base;
                        }
                        frSize = Math.Max(frSize, (Max(item) - fixedPart) / Math.Max(1, flex));
                    }
                }
                // Each flexible track's share as the difference of rounded running totals: the units lost to rounding go to the later tracks, as Chromium's do.
                double running = 0;
                int given = 0;
                foreach (Track track in tracks)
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
                foreach (Track track in tracks)
                    autos += track.Size.Max.IsKeyword(CssKeywords.Auto) && !track.Collapsed ? 1 : 0;
                if (free > 0 && autos > 0)
                {
                    // The units left over go to the last tracks, as Chromium's distribution leaves them.
                    int share = free / autos, rest = free - share * autos, seen = 0;
                    foreach (Track track in tracks)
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

        private static int Sum(List<Track> tracks, int start, int end, Func<Track, int> of)
        {
            int sum = 0;
            for (int t = start; t < end; t++)
                sum += of(tracks[t]);
            return sum;
        }

        private static int SumBase(List<Track> tracks)
        {
            int sum = 0;
            foreach (Track track in tracks)
                sum += track.Base;
            return sum;
        }

        /// <summary>The gutters between tracks that are not collapsed.</summary>
        private static int Gaps(List<Track> tracks, int gap)
        {
            int count = 0;
            foreach (Track track in tracks)
                count += track.Collapsed ? 0 : 1;
            return gap * Math.Max(0, count - 1);
        }

        /// <summary>Spreads <paramref name="extra"/> equally over the spanned tracks <paramref name="eligible"/> chooses (§12.5.1, without its finer phases).</summary>
        private static void Spread(List<Track> tracks, int start, int end, int extra, Func<Track, bool> eligible, bool toBase)
        {
            if (extra <= 0)
                return;
            int count = 0;
            for (int t = start; t < end; t++)
                count += eligible(tracks[t]) && !tracks[t].Collapsed ? 1 : 0;
            if (count == 0)
                return;
            int share = extra / count, rest = extra - share * count, seen = 0;
            for (int t = start; t < end; t++)
            {
                Track track = tracks[t];
                if (!eligible(track) || track.Collapsed)
                    continue;
                int add = share + (seen++ >= count - rest ? 1 : 0);
                if (toBase)
                    track.Base += add;
                else
                    track.Limit = (track.Limit == Infinite ? track.Base : track.Limit) + add;
            }
        }

        /// <summary>Grows the tracks' bases equally towards their limits until <paramref name="free"/> is used (§12.6).</summary>
        private static void GrowToLimits(List<Track> tracks, int free)
        {
            while (free > 0)
            {
                int growing = 0;
                foreach (Track track in tracks)
                    growing += track.Limit > track.Base ? 1 : 0;
                if (growing == 0)
                    return;
                // Equal shares, the units left over to the last tracks; those that reach their limits stop, and the rest goes round again.
                int share = free / growing, rest = free - share * growing, seen = 0, before = free;
                foreach (Track track in tracks)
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
        private static float FindFrSize(List<Track> tracks, int space)
        {
            var inflexible = new HashSet<Track>();
            while (true)
            {
                int left = space;
                float flex = 0;
                foreach (Track track in tracks)
                {
                    if (track.Flex > 0 && !inflexible.Contains(track) && !track.Collapsed)
                        flex += track.Flex;
                    else
                        left -= track.Base;
                }
                float fr = Math.Max(0, left) / Math.Max(1f, flex);
                bool changed = false;
                foreach (Track track in tracks)
                {
                    if (track.Flex > 0 && !inflexible.Contains(track) && track.Base > fr * track.Flex)
                    {
                        inflexible.Add(track);
                        changed = true;
                    }
                }
                if (!changed)
                    return fr;
            }
        }

        /// <summary>Each track's offset from the content edge, the content distributed by justify-content or align-content (§10.5).</summary>
        private static void Positions(List<Track> tracks, int gap, int size, int distribution)
        {
            int total = Total(tracks, gap), free = size >= 0 ? size - total : 0;
            int count = 0;
            foreach (Track track in tracks)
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
            foreach (Track track in tracks)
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

        private static int Total(List<Track> tracks, int gap) => SumBase(tracks) + Gaps(tracks, gap);

        /// <summary>The size of the tracks from <paramref name="start"/> to <paramref name="end"/> with the gutters between them: a grid area's.</summary>
        private static int Span(List<Track> tracks, int start, int end, int gap)
        {
            if (end <= start)
                return 0;
            int last = end - 1;
            return tracks[last].Position + tracks[last].Base - tracks[start].Position;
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
