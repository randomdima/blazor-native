using System;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// A table's structure, read from its box tree when the tree is built (CSS 2.1 §17.2, §17.5; Hosting-Model-Plan.md HM6):
    /// its captions, column elements and sections in layout order (the first header group, the bodies, the first footer
    /// group), its rows and cells with the slots they take, and with <c>border-collapse: collapse</c> the edges the cells'
    /// and parts' borders resolve into (CSS 2.1 §17.6.2.1). Layout fills its columns and geometry
    /// (<see cref="TableLayout"/>); the painter reads them until the next layout.
    /// </summary>
    /// <remarks>
    /// Follows Chromium's TableNG (BSD-3; THIRD_PARTY_NOTICES.md), the oracle's own engine: its column tabulation, its
    /// edge model (two edges per cell and row, the block-start and the inline-start one) and its conflict resolution. Kept
    /// by the box tree builder and reused build after build, its arrays at their largest (Design.md §3.2).
    /// </remarks>
    internal sealed class TableGrid
    {
        internal struct Section
        {
            public LayoutBox Box;
            public int FirstRow, RowCount;
            public bool IsBody;

            // Layout's: the block size, its percentage (NaN: none), whether it is constrained, and whether the table's height grew it.
            public int Height;
            public float Percent;
            public bool Constrained, Grown;
        }

        internal struct Row
        {
            public LayoutBox Box;
            public int Section, FirstCell, CellCount;

            // Layout's: its block size, its baseline (-1: none yet), its percentage (NaN: none), whether a cell or its
            // own height constrains it, and whether a cell spanning rows starts in it.
            public int Height, Baseline;
            public float Percent;
            public bool Constrained, RowspanStart;
        }

        internal struct Cell
        {
            public LayoutBox Box;
            public int Row, Column, ColumnSpan, RowSpan;

            /// <summary>Its share of the collapsed borders around it, half of each edge's widest (layout units); 0 when separate.</summary>
            public int BorderTop, BorderRight, BorderBottom, BorderLeft;

            // Layout's: its block size measured at its column width, its first baseline then, and whether its height is a length.
            public int Measured, MeasuredBaseline;
            public bool Constrained, HasContent;
        }

        /// <summary>A <c>col</c> or <c>colgroup</c> and the columns it spans (Chromium's VisitLayoutTableColumn).</summary>
        internal struct ColumnElement
        {
            public LayoutBox Box;
            public int Start, Span;
            public bool HasChildren;
        }

        /// <summary>One column's constraints (CSS Tables 3 §3.9.3) and, once laid out, its place: offsets from the section's start.</summary>
        internal struct Column
        {
            public int Min, Max;
            public bool HasMin, HasMax;
            public float Percent;                       // NaN: none; 100% is 100
            public int PercentBorderPadding;
            public bool Constrained, TableFixed, Mergeable;
            public int Size, Offset;
            public bool Collapsed;

            public readonly bool HasPercent => !float.IsNaN(Percent);

            public readonly bool IsFixed => Constrained && !HasPercent && HasMax;

            public readonly int ResolvePercent(int basis) => Math.Max(HasMin ? Min : 0, LayoutUnits.FromPixels(Percent * LayoutUnits.ToPixels(basis) / 100) + PercentBorderPadding);
        }

        /// <summary>Which side of its style an edge took its border from; <see cref="DoNotFill"/> marks an edge inside a spanning cell.</summary>
        internal enum EdgeSide : byte
        {
            Top,
            Right,
            Bottom,
            Left,
            DoNotFill,
        }

        /// <summary>
        /// A collapsed edge: the part whose border won it (null: none yet), which side of it, and its box order (Chromium's).
        /// The part's style is read as it is now, so a change of colour alone repaints without a layout.
        /// </summary>
        internal struct Edge
        {
            public LayoutBox Box;
            public EdgeSide Side;
            public int Order;

            public readonly ComputedStyle Style => Box?.Style;
        }

        public LayoutBox Table;
        public bool Collapsed, Fixed;

        /// <summary>The border spacing in layout units: 0 when borders collapse.</summary>
        public int SpacingX, SpacingY;

        public LayoutBox[] Captions = new LayoutBox[2];
        public int CaptionCount;
        public ColumnElement[] ColumnElements = new ColumnElement[4];
        public int ColumnElementCount;
        public Section[] Sections = new Section[4];
        public int SectionCount;
        public Row[] Rows = new Row[8];
        public int RowCount;
        public Cell[] Cells = new Cell[16];
        public int CellCount;

        /// <summary>The columns the cells reach before column elements are counted: each cell's first (auto layout), or all it spans (fixed).</summary>
        public int CellColumnCount;

        /// <summary>The columns of the last layout's constraints and places.</summary>
        public Column[] Columns = new Column[8];
        public int ColumnCount;

        /// <summary>Layout's scratch while it gathers the constraints: the cells', column by column, and the spanning cells'.</summary>
        internal TableLayout.CellConstraint[] CellConstraints = new TableLayout.CellConstraint[8];
        internal TableLayout.ColspanCell[] ColspanCells = new TableLayout.ColspanCell[4];

        /// <summary>The pass the column constraints are of (<see cref="LayoutEngine.Pass"/>).</summary>
        public int ConstraintsPass;

        /// <summary>The grid's min-content and max-content widths with the space no column takes, and the widest caption's minimum.</summary>
        public int GridMin, GridMax, CaptionMin;

        /// <summary>The table box's border box without its captions, from the table's border-box top (layout units): what its background and border paint.</summary>
        public int GridTop, GridHeight;

        // Collapsed borders: (rows + 1) × (columns + 1) × 2 edges, row by row; the table's own border, half its outer edges.
        public Edge[] Edges = new Edge[16];
        public int EdgesPerRow, EdgeRowCount;
        public int BorderTop, BorderRight, BorderBottom, BorderLeft;

        // Scratch of the column tabulation: a cell spanning rows holds its columns for the rows still to come.
        private (int Start, int Span, int Remaining)[] _spanning = new (int, int, int)[4];
        private int _spanningCount;

        /// <summary>Drops every box and style held from the last build, so nothing keeps a removed subtree alive.</summary>
        public void Release()
        {
            Table = null;
            Array.Clear(Captions, 0, CaptionCount);
            Array.Clear(ColumnElements, 0, ColumnElementCount);
            Array.Clear(Sections, 0, SectionCount);
            Array.Clear(Rows, 0, RowCount);
            Array.Clear(Cells, 0, CellCount);
            Array.Clear(Edges, 0, EdgesPerRow * EdgeRowCount);
            CaptionCount = ColumnElementCount = SectionCount = RowCount = CellCount = 0;
            EdgesPerRow = EdgeRowCount = 0;
            ColumnCount = CellColumnCount = 0;
            ConstraintsPass = 0;
        }

        /// <summary>Reads the structure of <paramref name="table"/>, whose children are already the table's proper ones.</summary>
        public void Build(LayoutBox table)
        {
            Release();
            Table = table;
            ComputedStyle style = table.Style;
            Collapsed = style.BorderCollapse.Keyword == CssKeywords.Collapse;
            Fixed = table.Element != null && style.TableLayout.Keyword == CssKeywords.Fixed && !style.Width.IsKeyword(CssKeywords.Auto);
            SpacingX = Collapsed ? 0 : LayoutUnits.FromPixels(style.WebkitBorderHorizontalSpacing.Number);
            SpacingY = Collapsed ? 0 : LayoutUnits.FromPixels(style.WebkitBorderVerticalSpacing.Number);

            int header = -1, footer = -1, bodies = 0;
            foreach (LayoutBox child in table.Children)
            {
                switch (child.TablePart)
                {
                    case TablePart.Caption:
                        Add(ref Captions, ref CaptionCount, child);
                        break;
                    case TablePart.Column or TablePart.ColumnGroup:
                        Grow(ref ColumnElements, ColumnElementCount + 1);
                        ColumnElements[ColumnElementCount++] = new ColumnElement { Box = child };
                        break;
                    case TablePart.RowGroup:
                        int display = child.Element != null ? child.Style.Display.Keyword : CssKeywords.TableRowGroup;
                        if (display == CssKeywords.TableHeaderGroup && header < 0)
                            header = AddSection(child, isBody: false);
                        else if (display == CssKeywords.TableFooterGroup && footer < 0)
                            footer = AddSection(child, isBody: false);
                        else
                        {
                            AddSection(child, isBody: true);
                            bodies++;
                        }
                        break;
                }
            }
            OrderSections(header, footer);

            for (int s = 0; s < SectionCount; s++)
                Tabulate(s);
            VisitColumnElements();
            CountColumns();
            if (Collapsed)
                CollapseBorders();
        }

        private int AddSection(LayoutBox box, bool isBody)
        {
            Grow(ref Sections, SectionCount + 1);
            Sections[SectionCount] = new Section { Box = box, IsBody = isBody };
            return SectionCount++;
        }

        /// <summary>Puts the header group first and the footer group last, the bodies between in tree order.</summary>
        private void OrderSections(int header, int footer)
        {
            if (header > 0)
            {
                Section moved = Sections[header];
                Array.Copy(Sections, 0, Sections, 1, header);
                Sections[0] = moved;
                if (footer >= 0 && footer < header)
                    footer++;
            }
            if (footer >= 0 && footer != SectionCount - 1)
            {
                Section moved = Sections[footer];
                Array.Copy(Sections, footer + 1, Sections, footer, SectionCount - 1 - footer);
                Sections[SectionCount - 1] = moved;
            }
        }

        /// <summary>
        /// HTML's colspan (§4.9.11): a valid integer from 1 to 1000, else 1; rowspan: from 0 to 65534, 0 spanning the rest
        /// of the section (int.MaxValue here), else 1.
        /// </summary>
        private static int Span(Element element, int atom, int min, int max)
        {
            if (element == null)
                return 1;
            string text = element.GetAttribute(atom);
            if (text == null || !int.TryParse(text.AsSpan().Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int value) || value < min)
                return 1;
            return value == 0 ? int.MaxValue : Math.Min(value, max);
        }

        /// <summary>The section's rows and cells, each cell in the first column no cell spanning down from above holds (Chromium's ColspanCellTabulator).</summary>
        private void Tabulate(int sectionIndex)
        {
            ref Section section = ref Sections[sectionIndex];
            section.FirstRow = RowCount;
            int rowsInSection = 0;
            foreach (LayoutBox row in section.Box.Children)
            {
                if (row.TablePart == TablePart.Row)
                    rowsInSection++;
            }
            _spanningCount = 0;
            int rowInSection = 0;
            foreach (LayoutBox row in section.Box.Children)
            {
                if (row.TablePart != TablePart.Row)
                    continue;
                Grow(ref Rows, RowCount + 1);
                row.TableIndex = RowCount;
                Rows[RowCount] = new Row { Box = row, Section = sectionIndex, FirstCell = CellCount, Baseline = -1, Percent = float.NaN };
                int column = 0;
                foreach (LayoutBox cell in row.Children)
                {
                    if (cell.TablePart != TablePart.Cell)
                        continue;
                    column = NextFreeColumn(column);
                    int colspan = Span(cell.Element, KnownAtoms.Colspan, 1, 1000);
                    int rowspan = Span(cell.Element, KnownAtoms.Rowspan, 0, 65534);
                    int effective = rowspan > 1 ? Math.Min(rowspan, rowsInSection - rowInSection) : 1;
                    Grow(ref Cells, CellCount + 1);
                    cell.TableIndex = CellCount;
                    Cells[CellCount++] = new Cell { Box = cell, Row = RowCount, Column = column, ColumnSpan = colspan, RowSpan = effective };
                    CellColumnCount = Math.Max(CellColumnCount, Fixed ? column + colspan : column + 1);
                    if (rowspan > 1)
                    {
                        Grow(ref _spanning, _spanningCount + 1);
                        _spanning[_spanningCount++] = (column, colspan, rowspan);
                    }
                    column += colspan;
                }
                Rows[RowCount].CellCount = CellCount - Rows[RowCount].FirstCell;
                RowCount++;
                rowInSection++;
                EndRow();
            }
            section.RowCount = RowCount - section.FirstRow;
        }

        private int NextFreeColumn(int column)
        {
            for (int i = 0; i < _spanningCount; i++)
            {
                (int start, int span, _) = _spanning[i];
                if (start <= column && start + span > column)
                    column = start + span;
            }
            return column;
        }

        /// <summary>Counts a row off the cells spanning down, dropping those that end, and keeps them by first column.</summary>
        private void EndRow()
        {
            int kept = 0;
            for (int i = 0; i < _spanningCount; i++)
            {
                (int start, int span, int remaining) = _spanning[i];
                if (remaining - 1 > 0)
                    _spanning[kept++] = (start, span, remaining - 1);
            }
            _spanningCount = kept;
            _spanning.AsSpan(0, kept).Sort(ByStart);
        }

        private static int ByStart((int Start, int Span, int Remaining) a, (int Start, int Span, int Remaining) b) => a.Start.CompareTo(b.Start);

        /// <summary>Each column element's first column and span; a column group without columns spans by its own attribute.</summary>
        private void VisitColumnElements()
        {
            int raw = ColumnElementCount;
            int column = 0;
            // Column groups' columns are listed after their group, in order.
            for (int i = 0; i < raw; i++)
            {
                LayoutBox box = ColumnElements[i].Box;
                if (box.TablePart == TablePart.Column)
                {
                    int span = Span(box.Element, KnownAtoms.Span, 1, 1000);
                    ColumnElements[i] = new ColumnElement { Box = box, Start = column, Span = span };
                    column += span;
                    continue;
                }
                int start = column;
                bool hasChildren = false;
                foreach (LayoutBox col in box.Children)
                {
                    if (col.TablePart != TablePart.Column)
                        continue;
                    hasChildren = true;
                    int span = Span(col.Element, KnownAtoms.Span, 1, 1000);
                    Grow(ref ColumnElements, ColumnElementCount + 1);
                    ColumnElements[ColumnElementCount++] = new ColumnElement { Box = col, Start = column, Span = span };
                    column += span;
                }
                if (!hasChildren)
                    column += Span(box.Element, KnownAtoms.Span, 1, 1000);
                ColumnElements[i] = new ColumnElement { Box = box, Start = start, Span = column - start, HasChildren = hasChildren };
            }
        }

        /// <summary>Whether a column element's width makes its column one layout keeps (Chromium's is_mergeable inverted): only in auto layout can a column merge away.</summary>
        internal bool Mergeable(ComputedStyle style, ComputedStyle group)
        {
            if (Fixed)
                return false;
            bool sized = WidthOf(style) is > 0 || (group != null && WidthOf(group) is > 0);
            return !sized && !(PercentOf(style) > 0);
        }

        private static int? WidthOf(ComputedStyle style) => style.Width.Kind == CssValueKind.Length ? LayoutUnits.FromPixels(style.Width.Number) : null;

        private static float PercentOf(ComputedStyle style) => style.Width.Kind == CssValueKind.Percentage ? style.Width.Number : 0;

        /// <summary>
        /// The table's columns: as many as the cells reach, and the column elements' beyond them up to the last one that
        /// cannot merge away (Chromium's ApplyCellConstraintsToColumnConstraints).
        /// </summary>
        private void CountColumns()
        {
            int fromElements = 0, lastKept = 0;
            for (int i = 0; i < ColumnElementCount; i++)
            {
                ColumnElement element = ColumnElements[i];
                LayoutBox box = element.Box;
                bool counted = box.TablePart == TablePart.Column || !element.HasChildren;
                if (!counted)
                    continue;
                ComputedStyle group = box.TablePart == TablePart.Column && box.Parent?.TablePart == TablePart.ColumnGroup ? box.Parent.Style : null;
                fromElements = element.Start + element.Span;
                if (!Mergeable(box.Style, group))
                    lastKept = fromElements;
            }
            ColumnCount = fromElements <= CellColumnCount ? CellColumnCount : Math.Max(CellColumnCount, lastKept);
        }

        // ---- collapsed borders (CSS 2.1 §17.6.2.1, Chromium's TableBorders) ----

        /// <summary>
        /// Resolves every edge: cells first, then rows, sections, columns, column groups and the table, each taking an edge
        /// it beats (wider; then by style, hidden beating everything; then the earlier). Then each cell's share, and the table's.
        /// </summary>
        private void CollapseBorders()
        {
            int columns = Math.Max(ColumnCount, LastNonMergeableElementColumn());
            for (int i = 0; i < CellCount; i++)
                columns = Math.Max(columns, Cells[i].Column + 1);
            EdgesPerRow = (columns + 1) * 2;
            EdgeRowCount = RowCount + 1;
            Grow(ref Edges, EdgesPerRow * EdgeRowCount);
            Array.Clear(Edges, 0, EdgesPerRow * EdgeRowCount);
            int order = 0;
            for (int i = 0; i < CellCount; i++)
            {
                Cell cell = Cells[i];
                Merge(cell.Row, cell.Column, cell.RowSpan, ClampColumns(cell.Column, cell.ColumnSpan, columns), cell.Box, ++order, inner: true);
            }
            for (int r = 0; r < RowCount; r++)
                Merge(r, 0, 1, columns, Rows[r].Box, ++order, inner: false);
            for (int s = 0; s < SectionCount; s++)
                Merge(Sections[s].FirstRow, 0, Sections[s].RowCount, columns, Sections[s].Box, ++order, inner: false);
            order++;
            for (int i = 0; i < ColumnElementCount; i++)
            {
                ColumnElement element = ColumnElements[i];
                if (element.Box.TablePart == TablePart.Column && element.Start < columns)
                {
                    for (int c = element.Start; c < Math.Min(columns, element.Start + element.Span); c++)
                        Merge(0, c, RowCount, 1, element.Box, order, inner: false);
                }
            }
            order++;
            for (int i = 0; i < ColumnElementCount; i++)
            {
                ColumnElement element = ColumnElements[i];
                if (element.Box.TablePart == TablePart.ColumnGroup && element.Start < columns && element.Span > 0)
                    Merge(0, element.Start, RowCount, Math.Min(element.Span, columns - element.Start), element.Box, order, inner: false);
            }
            Merge(0, 0, RowCount, columns, Table, ++order, inner: false);

            for (int i = 0; i < CellCount; i++)
            {
                ref Cell cell = ref Cells[i];
                (cell.BorderTop, cell.BorderRight, cell.BorderBottom, cell.BorderLeft) = CellBorders(cell.Row, cell.Column, cell.RowSpan, ClampColumns(cell.Column, cell.ColumnSpan, columns));
            }
            (BorderTop, BorderRight, BorderBottom, BorderLeft) = CellBorders(0, 0, RowCount, columns);
        }

        private static int ClampColumns(int column, int span, int columns) => Math.Max(0, Math.Min(span, columns - column));

        private int LastNonMergeableElementColumn()
        {
            int last = 0;
            for (int i = 0; i < ColumnElementCount; i++)
            {
                ColumnElement element = ColumnElements[i];
                LayoutBox box = element.Box;
                if (box.TablePart == TablePart.ColumnGroup && element.HasChildren)
                    continue;
                ComputedStyle group = box.TablePart == TablePart.Column && box.Parent?.TablePart == TablePart.ColumnGroup ? box.Parent.Style : null;
                if (!Mergeable(box.Style, group))
                    last = element.Start + element.Span;
            }
            return last;
        }

        /// <summary>A part's borders onto the edges around the rows and columns it covers; a spanning cell's inner edges are kept unfilled.</summary>
        private void Merge(int row, int column, int rows, int columns, LayoutBox box, int order, bool inner)
        {
            if (rows <= 0 || columns <= 0 || box.Element == null)
                return;
            ComputedStyle style = box.Style;
            MergeRowAxis(row, column, columns, box, order, EdgeSide.Top);
            MergeRowAxis(row + rows, column, columns, box, order, EdgeSide.Bottom);
            MergeColumnAxis(row, column, rows, box, order, EdgeSide.Left);
            MergeColumnAxis(row, column + columns, rows, box, order, EdgeSide.Right);
            if (inner && (rows > 1 || columns > 1))
            {
                for (int r = row; r < row + rows; r++)
                {
                    for (int c = column + 1; c < column + columns; c++)
                    {
                        ref Edge edge = ref Edges[r * EdgesPerRow + c * 2];
                        if (edge.Style == null)
                            edge.Side = EdgeSide.DoNotFill;
                    }
                }
                for (int r = row + 1; r < row + rows; r++)
                {
                    for (int c = column; c < column + columns; c++)
                    {
                        ref Edge edge = ref Edges[r * EdgesPerRow + c * 2 + 1];
                        if (edge.Style == null)
                            edge.Side = EdgeSide.DoNotFill;
                    }
                }
            }
        }

        private void MergeRowAxis(int row, int column, int columns, LayoutBox box, int order, EdgeSide side)
        {
            ComputedStyle style = box.Style;
            int borderStyle = StyleOf(style, side);
            if (borderStyle == CssKeywords.None)
                return;
            int width = WidthOf(style, side);
            for (int c = column; c < column + columns; c++)
                Take(ref Edges[row * EdgesPerRow + c * 2 + 1], box, side, borderStyle, width, order);
        }

        private void MergeColumnAxis(int row, int column, int rows, LayoutBox box, int order, EdgeSide side)
        {
            ComputedStyle style = box.Style;
            int borderStyle = StyleOf(style, side);
            if (borderStyle == CssKeywords.None)
                return;
            int width = WidthOf(style, side);
            for (int r = row; r < row + rows; r++)
                Take(ref Edges[r * EdgesPerRow + column * 2], box, side, borderStyle, width, order);
        }

        /// <summary>The edge goes to the source when the source is more specific (Chromium's IsSourceMoreSpecificThanEdge).</summary>
        private static void Take(ref Edge edge, LayoutBox box, EdgeSide side, int borderStyle, int width, int order)
        {
            if (edge.Side == EdgeSide.DoNotFill)
                return;
            if (edge.Style != null && borderStyle != CssKeywords.Hidden)
            {
                int edgeStyle = StyleOf(edge.Style, edge.Side);
                if (edgeStyle == CssKeywords.Hidden)
                    return;
                int edgeWidth = WidthOf(edge.Style, edge.Side);
                if (width < edgeWidth || (width == edgeWidth && Rank(borderStyle) <= Rank(edgeStyle)))
                    return;
            }
            edge = new Edge { Box = box, Side = side, Order = order };
        }

        /// <summary>A border style's precedence, Chromium's EBorderStyle order: double wins over solid, down to inset; hidden and none apart.</summary>
        internal static int Rank(int style) => style switch
        {
            CssKeywords.Hidden => 1,
            CssKeywords.Inset => 2,
            CssKeywords.Groove => 3,
            CssKeywords.Outset => 4,
            CssKeywords.Ridge => 5,
            CssKeywords.Dotted => 6,
            CssKeywords.Dashed => 7,
            CssKeywords.Solid => 8,
            CssKeywords.Double => 9,
            _ => 0,
        };

        internal static int StyleOf(ComputedStyle style, EdgeSide side) => side switch
        {
            EdgeSide.Top => style.BorderTopStyle.Keyword,
            EdgeSide.Right => style.BorderRightStyle.Keyword,
            EdgeSide.Bottom => style.BorderBottomStyle.Keyword,
            EdgeSide.Left => style.BorderLeftStyle.Keyword,
            _ => CssKeywords.None,
        };

        internal static int WidthOf(ComputedStyle style, EdgeSide side) => LayoutUnits.FromPixels(side switch
        {
            EdgeSide.Top => style.BorderTopWidth.Number,
            EdgeSide.Right => style.BorderRightWidth.Number,
            EdgeSide.Bottom => style.BorderBottomWidth.Number,
            EdgeSide.Left => style.BorderLeftWidth.Number,
            _ => 0,
        });

        /// <summary>Whether an edge paints: won by a style whose border on that side is neither none nor hidden, and has width.</summary>
        internal bool CanPaint(int index)
        {
            if ((uint)index >= (uint)(EdgesPerRow * EdgeRowCount) || Edges[index].Style == null)
                return false;
            Edge edge = Edges[index];
            int style = StyleOf(edge.Style, edge.Side);
            return style is not (CssKeywords.None or CssKeywords.Hidden) && WidthOf(edge.Style, edge.Side) > 0;
        }

        internal int EdgeWidth(int index)
            => (uint)index < (uint)(EdgesPerRow * EdgeRowCount) && Edges[index].Style != null ? WidthOf(Edges[index].Style, Edges[index].Side) : 0;

        /// <summary>The halves of the widest edges around the cells given (Chromium's GetCellBorders): what the cells, or the table, take into their border boxes.</summary>
        private (int Top, int Right, int Bottom, int Left) CellBorders(int row, int column, int rows, int columns)
        {
            int top = 0, right = 0, bottom = 0, left = 0;
            if (column * 2 >= EdgesPerRow || row >= EdgeRowCount)
                return default;
            for (int r = row; r < row + rows; r++)
            {
                int start = r * EdgesPerRow + column * 2;
                left = Math.Max(left, CanPaint(start) ? EdgeWidth(start) : 0);
                int end = start + columns * 2;
                right = Math.Max(right, CanPaint(end) ? EdgeWidth(end) : 0);
            }
            for (int c = column; c < column + columns && c * 2 + 1 < EdgesPerRow; c++)
            {
                int start = row * EdgesPerRow + c * 2 + 1;
                top = Math.Max(top, CanPaint(start) ? EdgeWidth(start) : 0);
                int end = start + rows * EdgesPerRow;
                bottom = Math.Max(bottom, CanPaint(end) ? EdgeWidth(end) : 0);
            }
            return (top / 2, right / 2, bottom / 2, left / 2);
        }

        // ---- arrays ----

        private static void Add(ref LayoutBox[] array, ref int count, LayoutBox box)
        {
            Grow(ref array, count + 1);
            array[count++] = box;
        }

        internal static void Grow<T>(ref T[] array, int needed)
        {
            if (array.Length < needed)
                Array.Resize(ref array, Math.Max(needed, 2 * array.Length));
        }
    }
}
