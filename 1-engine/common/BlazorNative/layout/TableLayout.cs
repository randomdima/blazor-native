using System;
using BlazorNative.Css;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Table layout (CSS 2.1 §17, CSS Tables 3; Hosting-Model-Plan.md HM6): column constraints from the cells and column
    /// elements, the table's width and its distribution over the columns (automatic or fixed layout), row heights from the
    /// cells measured at their widths (spanning cells, row, section and table heights distributed), then captions,
    /// sections, rows and cells placed, each cell's content aligned by its <c>vertical-align</c>.
    /// </summary>
    /// <remarks>
    /// The arithmetic is Chromium's TableNG (BSD-3; THIRD_PARTY_NOTICES.md), the oracle, step for step and in its units
    /// (1/64 px, truncating divisions and float percentages where it has them), so that geometry matches exactly. Scratch
    /// is kept across passes (Design.md §3.2); a table's structure is its <see cref="TableGrid"/>.
    /// </remarks>
    internal sealed class TableLayout(LayoutEngine engine)
    {
        /// <summary>Chromium's largest table width a percentage may ask for (TableTypes::kTableMaxInlineSize).</summary>
        private const int MaxInlineSize = 1_000_000 * LayoutUnits.PerPixel;

        internal struct CellConstraint
        {
            public int Min, Max;
            public float Percent;                       // NaN: none
            public int PercentBorderPadding;
            public bool Constrained, Present;

            public void Encompass(in CellConstraint other)
            {
                if (other.Min > Min)
                    Min = other.Min;
                if (Constrained == other.Constrained)
                    Max = Math.Max(Max, other.Max);
                else if (Constrained)
                    Max = Math.Max(Max, other.Min);
                else
                    Max = Math.Max(Min, other.Max);
                Constrained |= other.Constrained;
                if (other.Percent > Percent || (float.IsNaN(Percent) && !float.IsNaN(other.Percent)))
                {
                    Percent = other.Percent;
                    PercentBorderPadding = other.PercentBorderPadding;
                }
            }
        }

        internal struct ColspanCell
        {
            public CellConstraint Constraint;
            public int Start, Span;
        }

        // Scratch kept across tables and passes; what measuring a cell's content may reenter (a table in a cell) is its table's own (TableGrid).
        private int[] _sizes = new int[8];
        private int[] _rowIndices = new int[8];

        // ---- the table's box model and width ----

        /// <summary>A table whose borders collapse has no padding, and half its outer edges as its border (CSS 2.1 §17.6.2).</summary>
        public static void ApplyCollapsedBorders(LayoutBox table)
        {
            if (table.Grid is not { Collapsed: true } grid)
                return;
            table.PaddingTop = table.PaddingRight = table.PaddingBottom = table.PaddingLeft = 0;
            (table.BorderTop, table.BorderRight, table.BorderBottom, table.BorderLeft) = (grid.BorderTop, grid.BorderRight, grid.BorderBottom, grid.BorderLeft);
        }

        /// <summary>The table's border and padding across, from its style when it has not been laid out (percentages as 0).</summary>
        private static int Horizontal(LayoutBox table, bool laidOut)
        {
            if (table.Grid.Collapsed)
                return table.Grid.BorderLeft + table.Grid.BorderRight;
            if (laidOut)
                return table.BorderLeft + table.PaddingLeft + table.PaddingRight + table.BorderRight;
            if (table.Element == null)
                return 0;
            ComputedStyle style = table.Style;
            return (BlockLayout.Resolve(style.PaddingLeft, 0) ?? 0) + (BlockLayout.Resolve(style.PaddingRight, 0) ?? 0)
                   + LayoutUnits.FromPixels(style.BorderLeftWidth.Number) + LayoutUnits.FromPixels(style.BorderRightWidth.Number);
        }

        /// <summary>The border spacing across that no column takes: one more than the columns that cannot merge away, at least two.</summary>
        private static int Undistributable(TableGrid grid, int horizontal)
        {
            int count = 0;
            for (int i = 0; i < grid.ColumnCount; i++)
            {
                if (!grid.Columns[i].Mergeable)
                    count++;
            }
            return horizontal + Math.Max(2, count + 1) * grid.SpacingX;
        }

        /// <summary>The table's content-box min-content and max-content widths: its grid's, or its widest caption's minimum (Chromium's ComputeMinMaxSizes).</summary>
        public (int Min, int Max) IntrinsicWidths(LayoutBox table)
        {
            TableGrid grid = table.Grid;
            Constraints(table);
            int horizontal = Horizontal(table, laidOut: false);
            (int min, int max) = GridMinMax(grid, Undistributable(grid, horizontal), AllowPercentagesInMeasure(table));
            min = Math.Max(min, grid.CaptionMin);
            max = Math.Max(max, grid.CaptionMin);
            if (grid.Fixed && table.Style.Width.Kind is CssValueKind.Percentage or CssValueKind.Sum)
                max = MaxInlineSize;
            return (Math.Max(0, min - horizontal), Math.Max(0, max - horizontal));
        }

        /// <summary>Chromium measures column percentages into the table's widths only outside cells and flex containers.</summary>
        private static bool AllowPercentagesInMeasure(LayoutBox table)
        {
            for (LayoutBox box = table.Parent; box != null; box = box.Parent)
            {
                if (box.TablePart == TablePart.Cell || (box.Element != null && box.Style.IsFlexContainer))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// The table's content width (CSS Tables 3 §3.9.2, Chromium's ComputeUsedInlineSizeForTableFragment): its width
        /// (fit-content when auto: the grid's max-content within <paramref name="available"/>, not below its min-content),
        /// clamped by min-width and max-width, never below the grid's minimum or the widest caption's.
        /// </summary>
        public int ContentWidth(LayoutBox table, int containingWidth, int available)
        {
            TableGrid grid = table.Grid;
            Constraints(table);
            int horizontal = Horizontal(table, laidOut: true);
            int undistributable = Undistributable(grid, horizontal);
            (int min, int max) = GridMinMax(grid, undistributable, allowPercentages: true);
            ComputedStyle style = table.Style;
            bool borderBox = table.Element == null || BlockLayout.BorderBox(style);
            int? width = table.Element != null ? BlockLayout.Resolve(style.Width, containingWidth) : null;
            int used;
            if (width != null)
                used = borderBox ? width.Value : width.Value + horizontal;
            else
                used = Math.Min(Math.Max(min, available), max);
            if (table.Element != null)
            {
                int? maxWidth = BlockLayout.Resolve(style.MaxWidth, containingWidth), minWidth = BlockLayout.Resolve(style.MinWidth, containingWidth);
                if (maxWidth != null)
                    used = Math.Min(used, borderBox ? maxWidth.Value : maxWidth.Value + horizontal);
                if (minWidth != null)
                    used = Math.Max(used, borderBox ? minWidth.Value : minWidth.Value + horizontal);
            }
            used = Math.Max(used, min);
            used = Math.Max(used, grid.CaptionMin);
            if (grid.ColumnCount == 0)
                used = EmptyTableWidth(table, used, undistributable, horizontal);
            return Math.Max(0, used - horizontal);
        }

        /// <summary>Chromium's ComputeEmptyTableInlineSize: a table without columns is its width, else its captions', else its border and padding.</summary>
        private static int EmptyTableWidth(LayoutBox table, int used, int undistributable, int horizontal)
        {
            ComputedStyle style = table.Style;
            if (table.Element != null && (!style.Width.IsKeyword(CssKeywords.Auto) || !style.MinWidth.IsKeyword(CssKeywords.Auto)))
                return used;
            if (table.Grid.CaptionMin > 0)
                return Math.Max(table.Grid.CaptionMin, horizontal);
            if (table.Grid.Collapsed)
                return 0;
            return used - undistributable + horizontal;
        }

        // ---- column constraints (Chromium's ComputeColumnConstraints) ----

        /// <summary>The columns' constraints and the captions' minimum, once a pass.</summary>
        private void Constraints(LayoutBox table)
        {
            TableGrid grid = table.Grid;
            if (grid.ConstraintsPass == engine.Pass && engine.UseMemoisation)
                return;
            grid.ConstraintsPass = engine.Pass;
            int captionMin = 0;
            for (int i = 0; i < grid.CaptionCount; i++)
                captionMin = Math.Max(captionMin, engine.Block.OuterIntrinsicWidths(grid.Captions[i]).Min);
            grid.CaptionMin = captionMin;

            int columns = ColumnElementConstraints(grid);
            int cellColumns = Math.Max(grid.CellColumnCount, 0);
            TableGrid.Grow(ref grid.CellConstraints, cellColumns);
            Array.Clear(grid.CellConstraints, 0, cellColumns);
            int colspanCount = 0;
            bool firstSection = true;
            for (int s = 0; s < grid.SectionCount; s++)
            {
                TableGrid.Section section = grid.Sections[s];
                if (section.RowCount == 0)
                    continue;
                for (int r = section.FirstRow; r < section.FirstRow + section.RowCount; r++)
                {
                    bool firstRow = r == section.FirstRow;
                    if (grid.Fixed && (!firstSection || !firstRow))
                        continue;
                    TableGrid.Row row = grid.Rows[r];
                    for (int c = row.FirstCell; c < row.FirstCell + row.CellCount; c++)
                    {
                        TableGrid.Cell cell = grid.Cells[c];
                        CellConstraint constraint = CellInline(grid, cell);
                        if (cell.ColumnSpan == 1)
                        {
                            ref CellConstraint slot = ref grid.CellConstraints[cell.Column];
                            if (slot.Present)
                                slot.Encompass(constraint);
                            else
                                slot = constraint;
                        }
                        else
                        {
                            TableGrid.Grow(ref grid.ColspanCells, colspanCount + 1);
                            grid.ColspanCells[colspanCount++] = new ColspanCell { Constraint = constraint, Start = cell.Column, Span = cell.ColumnSpan };
                        }
                    }
                }
                firstSection = false;
            }
            ApplyCellConstraints(grid, columns, cellColumns, colspanCount);
        }

        /// <summary>The columns the col and colgroup elements make, before any cell (Chromium's ColumnConstraintsBuilder); returns how many.</summary>
        private static int ColumnElementConstraints(TableGrid grid)
        {
            int count = 0;
            for (int i = 0; i < grid.ColumnElementCount; i++)
            {
                TableGrid.ColumnElement element = grid.ColumnElements[i];
                LayoutBox box = element.Box;
                if (box.TablePart == TablePart.ColumnGroup && element.HasChildren)
                    continue;
                TableGrid.Column column;
                if (box.TablePart == TablePart.ColumnGroup)
                    column = ColumnOf(box.Style, null, grid.Fixed);
                else
                {
                    int? fallback = null;
                    if (!grid.Fixed && box.Parent?.TablePart == TablePart.ColumnGroup && ColumnOf(box.Parent.Style, null, false) is { HasMax: true } group)
                        fallback = group.Max;
                    column = ColumnOf(box.Style, fallback, grid.Fixed);
                }
                TableGrid.Grow(ref grid.Columns, element.Start + element.Span);
                for (int k = count; k < element.Start; k++)
                    grid.Columns[k] = new TableGrid.Column { Percent = float.NaN, TableFixed = grid.Fixed, Mergeable = !grid.Fixed };
                for (int k = 0; k < element.Span; k++)
                    grid.Columns[element.Start + k] = column;
                count = Math.Max(count, element.Start + element.Span);
            }
            return count;
        }

        /// <summary>A column from a col or colgroup's style (Chromium's CreateColumn).</summary>
        private static TableGrid.Column ColumnOf(ComputedStyle style, int? fallback, bool tableFixed)
        {
            (int? width, int? min, _, float percent) = Sizes(style, 0, null);
            width ??= fallback;
            if (min != null && width != null)
                width = Math.Max(width.Value, min.Value);
            if (percent == 0)
                percent = float.NaN;
            return new TableGrid.Column
            {
                Min = min ?? 0, HasMin = true, Max = width ?? 0, HasMax = width != null, Percent = percent,
                Constrained = width != null, TableFixed = tableFixed,
                Mergeable = !tableFixed && (width ?? 0) == 0 && (float.IsNaN(percent) || percent == 0),
            };
        }

        /// <summary>
        /// A style's widths as border-box lengths (Chromium's InlineSizesFromStyle): width, min-width and max-width when px,
        /// and a percentage width (NaN for none), kept under a percentage max-width.
        /// </summary>
        private static (int? Width, int? Min, int? Max, float Percent) Sizes(ComputedStyle style, int borderPadding, LayoutBox box)
        {
            if (box != null && box.Element == null)
                return (null, null, null, float.NaN);
            bool contentBox = !BlockLayout.BorderBox(style);
            int? width = Fixed(style.Width), min = Fixed(style.MinWidth), max = Fixed(style.MaxWidth);
            if (max != null && min != null)
                max = Math.Max(min.Value, max.Value);
            float percent = style.Width.Kind switch
            {
                CssValueKind.Percentage => style.Width.Number,
                CssValueKind.Sum when style.Width.Number == 0 => style.Width.Percent,
                _ => float.NaN,
            };
            if (!float.IsNaN(percent) && style.MaxWidth.Kind == CssValueKind.Percentage)
                percent = Math.Min(percent, style.MaxWidth.Number);
            return (width, min, max, percent);

            int? Fixed(CompactValue value)
            {
                if (value.Kind != CssValueKind.Length)
                    return null;
                int length = LayoutUnits.FromPixels(value.Number);
                return contentBox ? length + borderPadding : Math.Max(length, borderPadding);
            }
        }

        /// <summary>A cell's inline constraint (Chromium's CreateCellInlineConstraint): its content's widths with its border and padding, under its own widths.</summary>
        private CellConstraint CellInline(TableGrid grid, in TableGrid.Cell cell)
        {
            LayoutBox box = cell.Box;
            int borderPadding = CellBorderLeft(grid, cell) + CellBorderRight(grid, cell);
            if (box.Element != null)
                borderPadding += (BlockLayout.Resolve(box.Style.PaddingLeft, 0) ?? 0) + (BlockLayout.Resolve(box.Style.PaddingRight, 0) ?? 0);
            (int? width, int? minWidth, int? maxWidth, float percent) = Sizes(box.Style, borderPadding, box);
            (int contentMin, int contentMax) = engine.Block.IntrinsicContentWidths(box);
            int min = 0;
            if (!grid.Fixed)
                min = Math.Max(contentMin + borderPadding, minWidth ?? 0);
            int max = width ?? contentMax + borderPadding;
            if (maxWidth != null)
            {
                max = Math.Min(max, maxWidth.Value);
                min = Math.Min(min, maxWidth.Value);
            }
            max = Math.Max(min, max);
            int percentBorderPadding = grid.Fixed && !float.IsNaN(percent) && box.Element != null && !BlockLayout.BorderBox(box.Style) ? borderPadding : 0;
            return new CellConstraint { Min = min, Max = max, Percent = percent, PercentBorderPadding = percentBorderPadding, Constrained = width != null, Present = true };
        }

        private static int CellBorderLeft(TableGrid grid, in TableGrid.Cell cell)
            => grid.Collapsed ? cell.BorderLeft : cell.Box.Element != null ? LayoutUnits.FromPixels(cell.Box.Style.BorderLeftWidth.Number) : 0;

        private static int CellBorderRight(TableGrid grid, in TableGrid.Cell cell)
            => grid.Collapsed ? cell.BorderRight : cell.Box.Element != null ? LayoutUnits.FromPixels(cell.Box.Style.BorderRightWidth.Number) : 0;

        /// <summary>Chromium's ApplyCellConstraintsToColumnConstraints: columns made or trimmed to the cells, the cells taken in, the spanning ones distributed, percentages capped.</summary>
        private void ApplyCellConstraints(TableGrid grid, int columns, int cellColumns, int colspanCount)
        {
            if (columns < cellColumns)
            {
                TableGrid.Grow(ref grid.Columns, cellColumns);
                for (int i = columns; i < cellColumns; i++)
                    grid.Columns[i] = new TableGrid.Column { Percent = float.NaN, TableFixed = grid.Fixed, Mergeable = !grid.Fixed };
                columns = cellColumns;
            }
            else if (columns > cellColumns)
            {
                int last = columns - 1;
                while (last + 1 > cellColumns && grid.Columns[last].Mergeable)
                    last--;
                columns = last + 1;
            }
            grid.ColumnCount = columns;
            Span<TableGrid.Column> all = grid.Columns.AsSpan(0, columns);
            for (int i = 0; i < colspanCount; i++)
            {
                ColspanCell spanning = grid.ColspanCells[i];
                if (spanning.Start >= columns)
                    continue;
                Span<TableGrid.Column> spanned = all.Slice(spanning.Start, Math.Min(spanning.Span, columns - spanning.Start));
                int first = 0;
                while (first < spanned.Length && spanned[first].Collapsed)
                    first++;
                spanned[first < spanned.Length ? first : 0].Mergeable = false;
            }
            for (int i = 0; i < cellColumns; i++)
                Encompass(ref all[i], grid.CellConstraints[i]);

            // Spanning cells by span, then first column, stably (an insertion sort: few, and no allocation).
            for (int i = 1; i < colspanCount; i++)
            {
                ColspanCell item = grid.ColspanCells[i];
                int j = i - 1;
                while (j >= 0 && (grid.ColspanCells[j].Span > item.Span || (grid.ColspanCells[j].Span == item.Span && grid.ColspanCells[j].Start > item.Start)))
                {
                    grid.ColspanCells[j + 1] = grid.ColspanCells[j];
                    j--;
                }
                grid.ColspanCells[j + 1] = item;
            }
            for (int i = 0; i < colspanCount; i++)
            {
                if (grid.ColspanCells[i].Start < columns)
                {
                    if (grid.Fixed)
                        DistributeColspanFixed(all, grid.ColspanCells[i], grid.SpacingX);
                    else
                        DistributeColspanAuto(all, grid.ColspanCells[i], grid.SpacingX);
                }
            }

            float total = 0;
            foreach (ref TableGrid.Column column in all)
            {
                if (column.HasPercent)
                {
                    if (!grid.Fixed && column.Percent + total > 100)
                        column.Percent = 100 - total;
                    total += column.Percent;
                }
                if (!column.HasMin)
                    (column.Min, column.HasMin) = (0, true);
                if (!column.HasMax)
                    (column.Max, column.HasMax) = (0, true);
            }
            if (grid.Fixed && total > 100)
            {
                foreach (ref TableGrid.Column column in all)
                {
                    if (column.HasPercent)
                        column.Percent = column.Percent * 100 / total;
                }
            }
            Array.Clear(grid.ColspanCells, 0, colspanCount);
        }

        /// <summary>A column takes a cell's constraint in (Chromium's Column::Encompass); a constrained column of a fixed table keeps its own.</summary>
        private static void Encompass(ref TableGrid.Column column, in CellConstraint cell)
        {
            if (!cell.Present)
                return;
            if (column.Constrained && column.TableFixed)
                return;
            if (!column.TableFixed)
                column.Mergeable = false;
            if (column.HasMin)
            {
                if (column.Min < cell.Min)
                    column.Min = cell.Min;
                if (column.Constrained)
                    column.Max = Math.Max(column.Max, cell.Constrained ? cell.Max : cell.Min);
                else
                    column.Max = Math.Max(column.HasMax ? column.Max : 0, cell.Max);
            }
            else
            {
                column.Min = cell.Min;
                column.Max = cell.Max;
            }
            column.HasMin = column.HasMax = true;
            column.Max = Math.Max(column.Min, column.Max);
            if (cell.Percent > column.Percent || (!column.HasPercent && !float.IsNaN(cell.Percent)))
            {
                column.Percent = cell.Percent;
                column.PercentBorderPadding = cell.PercentBorderPadding;
            }
            column.Constrained |= cell.Constrained;
        }

        /// <summary>Chromium's DistributeColspanCellToColumnsFixed: a spanning cell's widths shared evenly, each column taking only what it lacks.</summary>
        private static void DistributeColspanFixed(Span<TableGrid.Column> all, in ColspanCell cell, int spacing)
        {
            Span<TableGrid.Column> spanned = all.Slice(cell.Start, Math.Min(cell.Span, all.Length - cell.Start));
            int innerSpacing = 0, span = 0;
            foreach (ref TableGrid.Column column in spanned)
            {
                if (column.Mergeable)
                    continue;
                if (span++ > 0)
                    innerSpacing += spacing;
            }
            if (span == 0)
                return;
            int min = cell.Constraint.Constrained ? Math.Max(0, cell.Constraint.Min - innerSpacing) : 0;
            int max = Math.Max(0, cell.Constraint.Max - innerSpacing);
            int newMin = LayoutUnits.FromPixels(LayoutUnits.ToPixels(min) / span), newMax = LayoutUnits.FromPixels(LayoutUnits.ToPixels(max) / span);
            float percent = float.IsNaN(cell.Constraint.Percent) ? float.NaN : cell.Constraint.Percent / span;
            int restMin = min, restMax = max, last = -1;
            for (int i = 0; i < spanned.Length; i++)
            {
                ref TableGrid.Column column = ref spanned[i];
                if (column.Mergeable)
                    continue;
                last = i;
                restMin -= newMin;
                restMax -= newMax;
                if (!column.HasMin)
                {
                    column.Constrained |= cell.Constraint.Constrained;
                    (column.Min, column.HasMin) = (newMin, true);
                }
                if (!column.HasMax)
                {
                    column.Constrained |= cell.Constraint.Constrained;
                    (column.Max, column.HasMax) = (newMax, true);
                }
                if (!column.HasPercent && !column.Constrained && !float.IsNaN(percent))
                    column.Percent = percent;
            }
            spanned[last].Min += restMin;
            spanned[last].Max += restMax;
        }

        /// <summary>Chromium's DistributeColspanCellToColumnsAuto: a spanning cell's surplus percentage, then its min and max widths, through the distribution algorithm.</summary>
        private void DistributeColspanAuto(Span<TableGrid.Column> all, in ColspanCell cell, int spacing)
        {
            Span<TableGrid.Column> spanned = all.Slice(cell.Start, Math.Min(cell.Span, all.Length - cell.Start));
            int innerSpacing = 0;
            bool first = true;
            foreach (ref TableGrid.Column column in spanned)
            {
                if (column.Mergeable)
                    continue;
                if (!first)
                    innerSpacing += spacing;
                first = false;
            }
            int min = Math.Max(0, cell.Constraint.Min - innerSpacing), max = Math.Max(0, cell.Constraint.Max - innerSpacing);
            if (!float.IsNaN(cell.Constraint.Percent))
            {
                float columnsPercent = 0;
                int count = 0, percentCount = 0, otherCount = 0, otherMax = 0;
                foreach (ref TableGrid.Column column in spanned)
                {
                    if (!column.HasMax)
                        (column.Max, column.HasMax) = (0, true);
                    if (!column.HasMin)
                        (column.Min, column.HasMin) = (0, true);
                    if (column.Mergeable)
                        continue;
                    count++;
                    if (column.HasPercent)
                    {
                        percentCount++;
                        columnsPercent += column.Percent;
                    }
                    else
                    {
                        otherCount++;
                        otherMax += column.Max;
                    }
                }
                float surplus = cell.Constraint.Percent - columnsPercent;
                if (surplus > 0 && count > percentCount)
                {
                    foreach (ref TableGrid.Column column in spanned)
                    {
                        if (column.HasPercent || column.Mergeable)
                            continue;
                        column.Percent = otherMax != 0 ? surplus * LayoutUnits.ToPixels(column.Max) / LayoutUnits.ToPixels(otherMax) : surplus / otherCount;
                    }
                }
            }
            foreach (ref TableGrid.Column column in spanned)
            {
                if (!column.HasMin)
                    (column.Min, column.HasMin) = (0, true);
                if (!column.HasMax)
                    (column.Max, column.HasMax) = (0, true);
            }
            TableGrid.Grow(ref _sizes, spanned.Length);
            Span<int> sizes = _sizes.AsSpan(0, spanned.Length);
            DistributeAuto(min, spanned, true, sizes);
            for (int i = 0; i < spanned.Length; i++)
                spanned[i].Min = Math.Max(spanned[i].Min, sizes[i]);
            DistributeAuto(max, spanned, cell.Constraint.Constrained, sizes);
            for (int i = 0; i < spanned.Length; i++)
                spanned[i].Max = Math.Max(Math.Max(spanned[i].Min, spanned[i].Max), sizes[i]);
        }

        /// <summary>
        /// The grid's min-content and max-content widths (Chromium's ComputeGridInlineMinMax): the columns' sums, the
        /// maximum raised to fit the percentage columns, plus the space no column takes.
        /// </summary>
        private static (int Min, int Max) GridMinMax(TableGrid grid, int undistributable, bool allowPercentages)
        {
            int min = 0, max = 0, percentEstimate = 0, otherMax = 0;
            float percentSum = 0;
            for (int i = 0; i < grid.ColumnCount; i++)
            {
                TableGrid.Column column = grid.Columns[i];
                min += grid.Fixed && column.IsFixed ? column.Max : column.Min;
                if (column.HasPercent && column.Percent > 0)
                {
                    if (column.Max > 0)
                        percentEstimate = Math.Max(percentEstimate, LayoutUnits.FromPixels(100 / column.Percent * LayoutUnits.ToPixels(column.Max - column.PercentBorderPadding)));
                }
                else
                    otherMax += column.Max;
                max += column.Max;
                if (column.HasPercent)
                    percentSum += column.Percent;
            }
            percentSum = Math.Min(percentSum, 100);
            if (percentSum > 0 && allowPercentages)
            {
                int fromPercent = 0;
                if (otherMax != 0)
                    fromPercent = percentSum == 100 ? MaxInlineSize : LayoutUnits.FromPixels(100 / (100 - percentSum) * LayoutUnits.ToPixels(otherMax));
                max = Math.Max(max, fromPercent);
                max = Math.Max(max, percentEstimate);
            }
            max = Math.Max(min, max);
            return (min + undistributable, max + undistributable);
        }

        // ---- width distribution (CSS Tables 3 §3.10, Chromium's DistributeInlineSizeToComputedInlineSizeAuto) ----

        private static int MulDiv(int value, int multiplier, int divisor) => (int)((long)value * multiplier / divisor);

        /// <summary>
        /// The columns' widths for <paramref name="target"/>: from the first guess that reaches it (minimums, percentages,
        /// specified widths, maximums), growing the kind of column that guess grows in proportion; past the maximums, auto
        /// columns grow, else fixed ones (a constrained target), else percentage ones. Mergeable columns get nothing.
        /// </summary>
        private static void DistributeAuto(int target, ReadOnlySpan<TableGrid.Column> columns, bool constrainedTarget, Span<int> sizes)
        {
            int percentCount = 0, fixedCount = 0, autoCount = 0;
            int minGuess = 0, percentGuess = 0, specifiedGuess = 0, maxGuess = 0;
            int percentIncrease = 0, specifiedIncrease = 0, maxIncrease = 0;
            float totalPercent = 0;
            int autoMax = 0, fixedMax = 0;
            foreach (TableGrid.Column column in columns)
            {
                if (column.Mergeable)
                    continue;
                if (column.HasPercent)
                {
                    percentCount++;
                    totalPercent += column.Percent;
                    int percentSize = column.ResolvePercent(target);
                    minGuess += column.Min;
                    percentGuess += percentSize;
                    specifiedGuess += percentSize;
                    maxGuess += percentSize;
                    percentIncrease += percentSize - column.Min;
                }
                else if (column.Constrained)
                {
                    fixedCount++;
                    fixedMax += column.Max;
                    minGuess += column.Min;
                    percentGuess += column.Min;
                    specifiedGuess += column.Max;
                    maxGuess += column.Max;
                    specifiedIncrease += column.Max - column.Min;
                }
                else
                {
                    autoCount++;
                    autoMax += column.Max;
                    minGuess += column.Min;
                    percentGuess += column.Min;
                    specifiedGuess += column.Min;
                    maxGuess += column.Max;
                    maxIncrease += column.Max - column.Min;
                }
            }
            sizes.Clear();
            target = Math.Max(target, minGuess);
            int last = -1;
            if (minGuess >= target)
            {
                for (int i = 0; i < columns.Length; i++)
                {
                    if (!columns[i].Mergeable)
                        sizes[i] = columns[i].Min;
                }
                return;
            }
            if (percentGuess >= target)
            {
                int distributable = target - minGuess, rest = distributable;
                for (int i = 0; i < columns.Length; i++)
                {
                    TableGrid.Column column = columns[i];
                    if (column.Mergeable)
                        continue;
                    if (column.HasPercent)
                    {
                        last = i;
                        int increase = column.ResolvePercent(target) - column.Min;
                        int delta = percentIncrease > 0 ? MulDiv(distributable, increase, percentIncrease) : distributable / percentCount;
                        rest -= delta;
                        sizes[i] = column.Min + delta;
                    }
                    else
                        sizes[i] = column.Min;
                }
                if (rest != 0 && last >= 0)
                    sizes[last] += rest;
                return;
            }
            if (specifiedGuess >= target)
            {
                int distributable = target - percentGuess, rest = distributable;
                for (int i = 0; i < columns.Length; i++)
                {
                    TableGrid.Column column = columns[i];
                    if (column.Mergeable)
                        continue;
                    if (column.HasPercent)
                        sizes[i] = column.ResolvePercent(target);
                    else if (column.Constrained)
                    {
                        last = i;
                        int delta = specifiedIncrease > 0 ? MulDiv(distributable, column.Max - column.Min, specifiedIncrease) : distributable / fixedCount;
                        rest -= delta;
                        sizes[i] = column.Min + delta;
                    }
                    else
                        sizes[i] = column.Min;
                }
                if (rest != 0 && last >= 0)
                    sizes[last] += rest;
                return;
            }
            if (maxGuess >= target)
            {
                int distributable = target - specifiedGuess;
                // An exact match is an auto table at its max-content width: every column at its maximum, unrounded.
                bool exact = target == maxGuess;
                int rest = exact ? 0 : distributable;
                for (int i = 0; i < columns.Length; i++)
                {
                    TableGrid.Column column = columns[i];
                    if (column.Mergeable)
                        continue;
                    if (column.HasPercent)
                        sizes[i] = column.ResolvePercent(target);
                    else if (column.Constrained || exact)
                        sizes[i] = column.Max;
                    else
                    {
                        last = i;
                        int delta = maxIncrease > 0 ? MulDiv(distributable, column.Max - column.Min, maxIncrease) : distributable / autoCount;
                        rest -= delta;
                        sizes[i] = column.Min + delta;
                    }
                }
                if (rest != 0 && last >= 0)
                    sizes[last] += rest;
                return;
            }
            int excess = target - maxGuess;
            if (autoCount > 0)
            {
                int rest = excess;
                for (int i = 0; i < columns.Length; i++)
                {
                    TableGrid.Column column = columns[i];
                    if (column.Mergeable)
                        continue;
                    if (column.HasPercent)
                        sizes[i] = column.ResolvePercent(target);
                    else if (column.Constrained)
                        sizes[i] = column.Max;
                    else
                    {
                        last = i;
                        int delta = autoMax > 0 ? MulDiv(excess, column.Max, autoMax) : excess / autoCount;
                        rest -= delta;
                        sizes[i] = column.Max + delta;
                    }
                }
                if (rest != 0 && last >= 0)
                    sizes[last] += rest;
            }
            else if (fixedCount > 0 && constrainedTarget)
            {
                int rest = excess;
                for (int i = 0; i < columns.Length; i++)
                {
                    TableGrid.Column column = columns[i];
                    if (column.Mergeable)
                        continue;
                    if (column.HasPercent)
                        sizes[i] = column.ResolvePercent(target);
                    else
                    {
                        last = i;
                        int delta = fixedMax > 0 ? MulDiv(excess, column.Max, fixedMax) : excess / fixedCount;
                        rest -= delta;
                        sizes[i] = column.Max + delta;
                    }
                }
                if (rest != 0 && last >= 0)
                    sizes[last] += rest;
            }
            else if (percentCount > 0)
            {
                int rest = excess;
                for (int i = 0; i < columns.Length; i++)
                {
                    TableGrid.Column column = columns[i];
                    if (column.Mergeable || !column.HasPercent)
                        continue;
                    last = i;
                    int delta = totalPercent != 0 ? LayoutUnits.FromPixels(LayoutUnits.ToPixels(excess) * column.Percent / totalPercent) : excess / percentCount;
                    rest -= delta;
                    sizes[i] = column.ResolvePercent(target) + delta;
                }
                // Chromium tests the index for non-zero, so the first column never takes the rest.
                if (rest != 0 && last > 0)
                    sizes[last] += rest;
            }
        }

        /// <summary>Chromium's SynchronizeAssignableTableInlineSizeAndColumnsFixed: fixed columns as given, percentages of the target, auto columns sharing the rest.</summary>
        private static void DistributeFixed(int target, ReadOnlySpan<TableGrid.Column> columns, Span<int> sizes)
        {
            int all = 0, percentCount = 0, autoCount = 0, fixedCount = 0, zeroCount = 0;
            int totalPercent = 0, totalFixed = 0, assigned = 0;
            sizes.Clear();
            foreach (TableGrid.Column column in columns)
            {
                all++;
                if (column.HasPercent)
                {
                    percentCount++;
                    totalPercent += column.ResolvePercent(target);
                }
                else if (TreatAsFixed(column))
                {
                    fixedCount++;
                    totalFixed += column.Max;
                }
                else if (column.Constrained && column.Max == 0)
                    zeroCount++;
                else
                    autoCount++;
            }
            int last = -1;
            if (fixedCount > 0)
            {
                float scale = 1;
                bool scaleAvailable = true;
                int targetFixed = Math.Max(0, target - totalPercent);
                bool up = totalFixed < targetFixed && autoCount == 0, down = totalFixed > target;
                if (up || down)
                {
                    if (totalFixed != 0)
                        scale = LayoutUnits.ToPixels(targetFixed) / LayoutUnits.ToPixels(totalFixed);
                    else
                        scaleAvailable = false;
                }
                for (int i = 0; i < columns.Length; i++)
                {
                    if (!TreatAsFixed(columns[i]))
                        continue;
                    last = i;
                    sizes[i] = scaleAvailable ? LayoutUnits.FromPixels(scale * LayoutUnits.ToPixels(columns[i].Max)) : LayoutUnits.FromPixels(LayoutUnits.ToPixels(target) / fixedCount);
                    assigned += sizes[i];
                }
            }
            if (assigned >= target)
                return;
            if (percentCount > 0)
            {
                float scale = 1;
                bool scaleAvailable = true;
                bool up = totalPercent < target - assigned && autoCount == 0, down = totalPercent > target - assigned;
                if (up || down)
                {
                    if (totalPercent != 0)
                        scale = LayoutUnits.ToPixels(target - assigned) / LayoutUnits.ToPixels(totalPercent);
                    else
                        scaleAvailable = false;
                }
                for (int i = 0; i < columns.Length; i++)
                {
                    if (!columns[i].HasPercent)
                        continue;
                    last = i;
                    sizes[i] = scaleAvailable ? LayoutUnits.FromPixels(scale * LayoutUnits.ToPixels(columns[i].ResolvePercent(target)))
                        : LayoutUnits.FromPixels(LayoutUnits.ToPixels(target - assigned) / percentCount);
                    assigned += sizes[i];
                }
            }
            int distributing = target - assigned;
            bool zeroGrow = zeroCount == all;
            for (int i = 0; i < columns.Length; i++)
            {
                TableGrid.Column column = columns[i];
                if (column.HasPercent || TreatAsFixed(column))
                    continue;
                if (column.Constrained && column.Max == 0 && !zeroGrow)
                    continue;
                last = i;
                sizes[i] = LayoutUnits.FromPixels(LayoutUnits.ToPixels(distributing) / (zeroGrow ? zeroCount : autoCount));
                assigned += sizes[i];
            }
            if (last >= 0)
                sizes[last] += target - assigned;

            static bool TreatAsFixed(TableGrid.Column column) => column.IsFixed && column.Max != 0;
        }

        // ---- layout ----

        /// <summary>
        /// Lays out the table's captions and grid in a border box <paramref name="contentWidth"/> plus its border and
        /// padding wide; returns its height less them (captions are outside the border, which wraps the grid alone).
        /// </summary>
        /// <param name="definiteHeight">The table's content height when its height is definite, else -1: the grid's minimum.</param>
        public int Layout(LayoutBox table, int contentWidth, int definiteHeight)
        {
            TableGrid grid = table.Grid;
            Constraints(table);
            int horizontal = Horizontal(table, laidOut: true);
            int width = contentWidth + horizontal;
            int vertical = table.BorderTop + table.PaddingTop + table.PaddingBottom + table.BorderBottom;
            int columns = grid.ColumnCount;
            int undistributable = Undistributable(grid, horizontal);
            int assignable = Math.Max(0, width - undistributable);

            Span<TableGrid.Column> all = grid.Columns.AsSpan(0, columns);
            TableGrid.Grow(ref _sizes, columns);
            Span<int> sizes = _sizes.AsSpan(0, columns);
            if (columns > 0)
            {
                if (grid.Fixed)
                    DistributeFixed(assignable, all, sizes);
                else
                    DistributeAuto(assignable, all, true, sizes);
            }
            Locate(grid, sizes);
            bool empty = columns == 0;
            int spacingX = empty ? 0 : grid.SpacingX, spacingY = empty ? 0 : grid.SpacingY;
            int gridWidth = width - horizontal;

            // Captions first, at the table's width.
            for (int i = 0; i < grid.CaptionCount; i++)
            {
                LayoutBox caption = grid.Captions[i];
                engine.Block.Layout(caption, width, -1);
                caption.X = caption.MarginLeft;
            }

            Rows(table, grid, gridWidth);
            int cssHeight = definiteHeight >= 0 ? definiteHeight + vertical : -1;
            if (cssHeight >= 0 && table.Element != null)
                cssHeight = BlockLayout.ClampHeight(table, cssHeight - vertical, -1, vertical) + vertical;
            if (cssHeight >= 0 && grid.SectionCount > 0)
            {
                int distributable = Math.Max(0, cssHeight - vertical);
                int minimum = 0;
                for (int s = 0; s < grid.SectionCount; s++)
                    minimum += grid.Sections[s].Height;
                if (distributable > minimum)
                    DistributeToSections(grid, spacingY, distributable);
            }

            // Top captions, the grid, bottom captions.
            int y = 0;
            for (int i = 0; i < grid.CaptionCount; i++)
            {
                LayoutBox caption = grid.Captions[i];
                if (caption.Style.CaptionSide.Keyword != CssKeywords.Bottom)
                    y = PlaceCaption(caption, y);
            }
            int gridTop = y;
            y += table.BorderTop + table.PaddingTop;
            int sectionX = table.BorderLeft + table.PaddingLeft + spacingX, sectionWidth = Math.Max(0, width - horizontal - 2 * spacingX);
            bool started = false;
            int spacingAfter = 0;
            table.FirstBaseline = table.LastBaseline = -1;
            for (int s = 0; s < grid.SectionCount; s++)
            {
                ref TableGrid.Section section = ref grid.Sections[s];
                int before = y;
                y += spacingY;
                PlaceSection(grid, ref section, sectionX, y, sectionWidth, gridWidth);
                if (section.RowCount == 0)
                    y = before;
                else
                {
                    spacingAfter = spacingY;
                    started = true;
                    int first = grid.Rows[section.FirstRow].Box.Y + grid.Rows[section.FirstRow].Baseline;
                    int last = grid.Rows[section.FirstRow + section.RowCount - 1].Box.Y + grid.Rows[section.FirstRow + section.RowCount - 1].Baseline;
                    if (table.FirstBaseline < 0)
                        table.FirstBaseline = y + first;
                    table.LastBaseline = y + last;
                }
                section.Box.Y = y;
                y += section.Box.Height;
            }
            _ = started;
            y += spacingAfter + table.PaddingBottom + table.BorderBottom;
            int gridHeight = Math.Max(y - gridTop, cssHeight);
            y = gridTop + gridHeight;
            grid.GridTop = gridTop;
            grid.GridHeight = gridHeight;
            for (int i = 0; i < grid.CaptionCount; i++)
            {
                LayoutBox caption = grid.Captions[i];
                if (caption.Style.CaptionSide.Keyword == CssKeywords.Bottom)
                    y = PlaceCaption(caption, y);
            }
            PlaceColumnElements(table, grid);
            foreach (LayoutBox child in table.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                {
                    child.StaticX = table.ContentLeft;
                    child.StaticY = gridTop + table.ContentTop;
                    engine.Positioned.Defer(child);
                }
            }
            return y - vertical;
        }

        private static int PlaceCaption(LayoutBox caption, int y)
        {
            caption.Y = y + caption.MarginTop;
            return caption.Y + caption.Height + caption.MarginBottom;
        }

        /// <summary>The columns' offsets from the sections' start: the first after one spacing, each after the last and a spacing; an empty mergeable column takes no spacing.</summary>
        private static void Locate(TableGrid grid, ReadOnlySpan<int> sizes)
        {
            int offset = grid.SpacingX;
            bool first = true;
            for (int i = 0; i < grid.ColumnCount; i++)
            {
                ref TableGrid.Column column = ref grid.Columns[i];
                if (column.Mergeable && sizes[i] == 0)
                {
                    (column.Offset, column.Size, column.Collapsed) = (offset, 0, true);
                    continue;
                }
                if (!first)
                    offset += grid.SpacingX;
                first = false;
                (column.Offset, column.Size, column.Collapsed) = (offset, sizes[i], false);
                offset += sizes[i];
            }
        }

        /// <summary>A cell's border-box width: from its first column's start to its last's end.</summary>
        private static int CellWidth(TableGrid grid, in TableGrid.Cell cell)
        {
            if (grid.ColumnCount == 0 || cell.Column >= grid.ColumnCount)
                return 0;
            int end = Math.Min(cell.Column + cell.ColumnSpan - 1, grid.ColumnCount - 1);
            return grid.Columns[end].Offset + grid.Columns[end].Size - grid.Columns[cell.Column].Offset;
        }

        /// <summary>A cell's box model: no margins; its border, or its share of the collapsed edges; its padding against the grid's width.</summary>
        private static void CellBoxModel(TableGrid grid, in TableGrid.Cell cell, int gridWidth)
        {
            LayoutBox box = cell.Box;
            box.MarginTop = box.MarginRight = box.MarginBottom = box.MarginLeft = 0;
            if (box.Element == null)
            {
                box.PaddingTop = box.PaddingRight = box.PaddingBottom = box.PaddingLeft = 0;
                box.BorderTop = box.BorderRight = box.BorderBottom = box.BorderLeft = 0;
            }
            else
            {
                ComputedStyle style = box.Style;
                box.PaddingTop = BlockLayout.Resolve(style.PaddingTop, gridWidth) ?? 0;
                box.PaddingRight = BlockLayout.Resolve(style.PaddingRight, gridWidth) ?? 0;
                box.PaddingBottom = BlockLayout.Resolve(style.PaddingBottom, gridWidth) ?? 0;
                box.PaddingLeft = BlockLayout.Resolve(style.PaddingLeft, gridWidth) ?? 0;
                box.BorderTop = LayoutUnits.FromPixels(style.BorderTopWidth.Number);
                box.BorderRight = LayoutUnits.FromPixels(style.BorderRightWidth.Number);
                box.BorderBottom = LayoutUnits.FromPixels(style.BorderBottomWidth.Number);
                box.BorderLeft = LayoutUnits.FromPixels(style.BorderLeftWidth.Number);
            }
            if (grid.Collapsed)
                (box.BorderTop, box.BorderRight, box.BorderBottom, box.BorderLeft) = (cell.BorderTop, cell.BorderRight, cell.BorderBottom, cell.BorderLeft);
        }

        private enum Alignment : byte
        {
            Baseline,
            Start,
            Center,
            End,
        }

        /// <summary>vertical-align in a cell (CSS 2.1 §17.5.3): top, middle and bottom; everything else is baseline, as an anonymous cell's.</summary>
        private static Alignment AlignmentOf(LayoutBox cell) => cell.Element == null ? Alignment.Baseline : cell.Style.VerticalAlign.Keyword switch
        {
            CssKeywords.Top => Alignment.Start,
            CssKeywords.Middle => Alignment.Center,
            CssKeywords.Bottom => Alignment.End,
            _ => Alignment.Baseline,
        };

        /// <summary>Whether a cell has in-flow content: a cell of white space alone has none.</summary>
        private static bool HasContent(LayoutBox cell)
        {
            foreach (LayoutBox child in cell.Children)
            {
                if (!PositionedLayout.IsOutOfFlow(child))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Chromium's RowBaselineTabulator: baseline-aligned cells with content give the row its baseline and how far below
        /// it the tallest reaches; without any, the baseline is the lowest content edge.
        /// </summary>
        private struct BaselineTabulator
        {
            private int _ascent, _descent, _fallback;
            private bool _hasAscent, _hasFallback;

            public void Process(int blockSize, int baseline, bool baselineAligned, bool hasContent, bool spanning, int bottomEdge)
            {
                if (baselineAligned && hasContent)
                {
                    _ascent = _hasAscent ? Math.Max(_ascent, baseline) : baseline;
                    int descent = spanning ? 0 : blockSize - baseline;
                    _descent = _hasAscent ? Math.Max(_descent, descent) : descent;
                    if (spanning && !_hasAscent)
                        _descent = 0;
                    _hasAscent = true;
                }
                if (!_hasAscent)
                {
                    _fallback = _hasFallback ? Math.Min(_fallback, bottomEdge) : bottomEdge;
                    _hasFallback = true;
                }
            }

            public readonly int RowHeight(int cells) => _hasAscent ? Math.Max(cells, _ascent + _descent) : cells;

            public readonly int Baseline(int rowHeight) => _hasAscent ? _ascent : _hasFallback ? Math.Max(0, rowHeight - _fallback) : 0;
        }

        /// <summary>
        /// Each row's height (Chromium's ComputeSectionMinimumRowBlockSizes): its cells measured at their widths, their
        /// heights and baselines, its own height; spanning cells and section heights distributed.
        /// </summary>
        private void Rows(LayoutBox table, TableGrid grid, int gridWidth)
        {
            for (int s = 0; s < grid.SectionCount; s++)
            {
                ref TableGrid.Section section = ref grid.Sections[s];
                float totalPercent = 0;
                int height = 0;
                for (int r = section.FirstRow; r < section.FirstRow + section.RowCount; r++)
                {
                    MinimumRow(grid, r, gridWidth);
                    ref TableGrid.Row row = ref grid.Rows[r];
                    if (!float.IsNaN(row.Percent))
                    {
                        row.Percent = Math.Min(100 - totalPercent, row.Percent);
                        totalPercent += row.Percent;
                    }
                    height += row.Height;
                }
                // The section's height is its rows' before spanning cells grew them, as Chromium sums it.
                DistributeRowspans(grid, section);
                height += grid.SpacingY * Math.Max(0, section.RowCount - 1);
                LayoutBox box = section.Box;
                section.Percent = float.NaN;
                section.Constrained = false;
                section.Grown = false;
                if (box.Element != null)
                {
                    CompactValue css = box.Style.Height;
                    if (css.Kind == CssValueKind.Length)
                    {
                        int fixedHeight = LayoutUnits.FromPixels(css.Number);
                        if (fixedHeight > height)
                        {
                            DistributeToRows(grid, section.FirstRow, section.RowCount, fixedHeight, false, grid.SpacingY, fixedHeight);
                            height = fixedHeight;
                        }
                        section.Constrained = true;
                    }
                    else if (css.Kind == CssValueKind.Percentage)
                    {
                        section.Constrained = true;
                        section.Percent = css.Number;
                    }
                }
                section.Height = height;
            }
        }

        /// <summary>A row's minimum height and baseline from its cells (Chromium's ComputeMinimumRowBlockSize); a spanning cell's height waits for distribution.</summary>
        private void MinimumRow(TableGrid grid, int rowIndex, int gridWidth)
        {
            ref TableGrid.Row row = ref grid.Rows[rowIndex];
            int cells = 0;
            float percent = float.NaN;
            bool constrained = false, rowspanStart = false;
            var tabulator = new BaselineTabulator();
            for (int c = row.FirstCell; c < row.FirstCell + row.CellCount; c++)
            {
                ref TableGrid.Cell cell = ref grid.Cells[c];
                LayoutBox box = cell.Box;
                CellBoxModel(grid, cell, gridWidth);
                int contentHeight = engine.Block.LayoutTableCell(box, CellWidth(grid, cell));
                int vertical = box.BorderTop + box.PaddingTop + box.PaddingBottom + box.BorderBottom;
                cell.Measured = contentHeight + vertical;
                cell.HasContent = HasContent(box);
                cell.MeasuredBaseline = box.FirstBaseline >= 0 ? box.FirstBaseline : cell.Measured - box.PaddingBottom - box.BorderBottom;
                bool spanning = cell.RowSpan > 1;
                tabulator.Process(cell.Measured, cell.MeasuredBaseline, AlignmentOf(box) == Alignment.Baseline, cell.HasContent, spanning, box.PaddingBottom + box.BorderBottom);
                int? css = null;
                float cssPercent = float.NaN;
                cell.Constrained = false;
                if (box.Element != null)
                {
                    CompactValue height = box.Style.Height;
                    if (height.Kind == CssValueKind.Percentage)
                        cssPercent = height.Number;
                    else if (height.Kind == CssValueKind.Length)
                    {
                        cell.Constrained = true;
                        int size = LayoutUnits.FromPixels(height.Number);
                        css = BlockLayout.BorderBox(box.Style) ? Math.Max(vertical, size) : vertical + size;
                    }
                }
                if (!spanning)
                {
                    constrained |= cell.Constrained || css != null || !float.IsNaN(cssPercent);
                    if (!float.IsNaN(cssPercent))
                        percent = float.IsNaN(percent) ? cssPercent : Math.Max(percent, cssPercent);
                    cells = Math.Max(cells, Math.Max(cell.Measured, css ?? 0));
                }
                else
                {
                    rowspanStart = true;
                    cell.Measured = Math.Max(cell.Measured, css ?? 0);
                }
            }
            LayoutBox rowBox = row.Box;
            if (rowBox.Element != null)
            {
                CompactValue height = rowBox.Style.Height;
                if (height.Kind == CssValueKind.Percentage)
                {
                    constrained = true;
                    percent = float.IsNaN(percent) ? height.Number : Math.Max(percent, height.Number);
                }
                else if (height.Kind == CssValueKind.Length)
                {
                    constrained = true;
                    cells = Math.Max(LayoutUnits.FromPixels(height.Number), cells);
                }
            }
            row.Height = tabulator.RowHeight(cells);
            row.Baseline = tabulator.Baseline(row.Height);
            row.Percent = percent;
            row.Constrained = constrained;
            row.RowspanStart = rowspanStart;
        }

        /// <summary>Spanning cells' heights over their rows, inner ones first (Chromium's RowspanCell ordering).</summary>
        private void DistributeRowspans(TableGrid grid, in TableGrid.Section section)
        {
            int count = 0;
            for (int r = section.FirstRow; r < section.FirstRow + section.RowCount; r++)
            {
                TableGrid.Row row = grid.Rows[r];
                for (int c = row.FirstCell; c < row.FirstCell + row.CellCount; c++)
                {
                    if (grid.Cells[c].RowSpan > 1)
                    {
                        TableGrid.Grow(ref _rowIndices, count + 1);
                        _rowIndices[count++] = c;
                    }
                }
            }
            if (count == 0)
                return;
            // A stable insertion sort by Chromium's order: equal spans the larger first, an enclosed span before its encloser, else the lower row.
            for (int i = 1; i < count; i++)
            {
                int item = _rowIndices[i];
                int j = i - 1;
                while (j >= 0 && Before(grid.Cells[item], grid.Cells[_rowIndices[j]]))
                {
                    _rowIndices[j + 1] = _rowIndices[j];
                    j--;
                }
                _rowIndices[j + 1] = item;
            }
            for (int i = 0; i < count; i++)
            {
                TableGrid.Cell cell = grid.Cells[_rowIndices[i]];
                DistributeToRows(grid, cell.Row, cell.RowSpan, cell.Measured, true, grid.SpacingY, -1);
            }

            static bool Before(in TableGrid.Cell a, in TableGrid.Cell b)
            {
                if (a.Row == b.Row && a.RowSpan == b.RowSpan)
                    return a.Measured > b.Measured;
                if (a.Row >= b.Row && a.Row + a.RowSpan <= b.Row + b.RowSpan)
                    return true;
                if (b.Row >= a.Row && b.Row + b.RowSpan <= a.Row + a.RowSpan)
                    return false;
                return a.Row < b.Row;
            }
        }

        /// <summary>
        /// Chromium's DistributeExcessBlockSizeToRows: what <paramref name="desired"/> leaves over the rows' heights goes to
        /// percentage rows up to their percentage, then (spanning cells) rows where another span starts, then unconstrained
        /// rows with content, then empty rows, then all rows with content, each in proportion.
        /// </summary>
        private void DistributeToRows(TableGrid grid, int start, int count, int desired, bool rowspan, int spacing, int percentBasis)
        {
            if (count == 0)
                return;
            int end = start + count;
            int total = 0, percentDeficit = 0, unconstrainedSize = 0, constrainedNonEmpty = 0;
            int originating = 0, percentRows = 0, unconstrainedNonEmpty = 0, empty = 0, nonEmpty = 0, unconstrainedEmpty = 0;
            for (int i = start; i < end; i++)
            {
                TableGrid.Row row = grid.Rows[i];
                total += row.Height;
                if (rowspan && i != start && row.RowspanStart)
                    originating++;
                bool isEmpty = row.Height == 0;
                if (!float.IsNaN(row.Percent) && row.Percent != 0 && percentBasis >= 0)
                {
                    int deficit = Deficit(row, percentBasis);
                    if (deficit != 0)
                    {
                        percentRows++;
                        percentDeficit += deficit;
                        isEmpty = false;
                    }
                }
                bool rowConstrained = row.Constrained && (float.IsNaN(row.Percent) || percentBasis >= 0);
                if (isEmpty)
                {
                    empty++;
                    if (!rowConstrained)
                        unconstrainedEmpty++;
                }
                else
                {
                    nonEmpty++;
                    if (rowConstrained)
                        constrainedNonEmpty++;
                    else
                    {
                        unconstrainedNonEmpty++;
                        unconstrainedSize += row.Height;
                    }
                }
            }
            int distributable = desired - spacing * (count - 1) - total;
            if (distributable <= 0)
                return;

            if (percentRows > 0)
            {
                int share = Math.Min(percentDeficit, distributable), rest = share, lastRow = -1;
                for (int i = start; i < end; i++)
                {
                    ref TableGrid.Row row = ref grid.Rows[i];
                    if (float.IsNaN(row.Percent) || row.Percent == 0 || Deficit(row, percentBasis) == 0)
                        continue;
                    int delta = MulDiv(share, Deficit(row, percentBasis), percentDeficit);
                    row.Height += delta;
                    total += delta;
                    distributable -= delta;
                    rest -= delta;
                    lastRow = i;
                }
                grid.Rows[lastRow].Height += rest;
                distributable -= rest;
                if (distributable <= 0)
                    return;
            }
            if (originating > 0)
            {
                int rest = distributable, lastRow = -1;
                for (int i = start + 1; i < end; i++)
                {
                    if (!grid.Rows[i].RowspanStart)
                        continue;
                    int delta = distributable / originating;
                    grid.Rows[i].Height += delta;
                    rest -= delta;
                    lastRow = i;
                }
                grid.Rows[lastRow].Height = Math.Max(0, grid.Rows[lastRow].Height + rest);
                return;
            }
            if (unconstrainedNonEmpty > 0)
            {
                int rest = distributable, lastRow = -1;
                for (int i = start; i < end; i++)
                {
                    ref TableGrid.Row row = ref grid.Rows[i];
                    if (!IsNonEmpty(row, percentBasis) || IsConstrained(row, percentBasis))
                        continue;
                    int delta = MulDiv(distributable, row.Height, unconstrainedSize);
                    row.Height += delta;
                    rest -= delta;
                    lastRow = i;
                }
                grid.Rows[lastRow].Height += rest;
                return;
            }
            if (empty > 0)
            {
                bool onlyEmpty = empty == count;
                if (rowspan)
                {
                    if (onlyEmpty)
                    {
                        for (int i = end - 1; i >= start; i--)
                        {
                            if (!IsNonEmpty(grid.Rows[i], percentBasis))
                            {
                                grid.Rows[i].Height += distributable;
                                return;
                            }
                        }
                    }
                }
                else if (onlyEmpty || empty + constrainedNonEmpty == count)
                {
                    bool unconstrainedOnly = unconstrainedEmpty > 0;
                    int growing = unconstrainedOnly ? unconstrainedEmpty : empty;
                    int rest = distributable, lastRow = -1;
                    for (int i = start; i < end; i++)
                    {
                        ref TableGrid.Row row = ref grid.Rows[i];
                        if (IsNonEmpty(row, percentBasis) || (unconstrainedOnly && IsConstrained(row, percentBasis)))
                            continue;
                        int delta = distributable / growing;
                        row.Height = delta;
                        rest -= delta;
                        lastRow = i;
                    }
                    grid.Rows[lastRow].Height += rest;
                    return;
                }
            }
            if (nonEmpty > 0)
            {
                int rest = distributable, lastRow = -1;
                for (int i = start; i < end; i++)
                {
                    ref TableGrid.Row row = ref grid.Rows[i];
                    if (!IsNonEmpty(row, percentBasis))
                        continue;
                    int delta = MulDiv(distributable, row.Height, total);
                    row.Height += delta;
                    rest -= delta;
                    lastRow = i;
                }
                grid.Rows[lastRow].Height += rest;
            }

            static int Deficit(in TableGrid.Row row, int basis)
                => Math.Max(0, LayoutUnits.FromPixels(row.Percent * LayoutUnits.ToPixels(basis) / 100) - row.Height);

            // As the rows were sorted before any grew: empty unless a percentage left them short.
            static bool IsNonEmpty(in TableGrid.Row row, int basis) => row.Height != 0 || (!float.IsNaN(row.Percent) && row.Percent != 0 && basis >= 0 && Deficit(row, basis) != 0);

            static bool IsConstrained(in TableGrid.Row row, int basis) => row.Constrained && (float.IsNaN(row.Percent) || basis >= 0);
        }

        /// <summary>Chromium's DistributeTableBlockSizeToSections: a definite table height over its sections, percentage ones first, then bodies (auto, fixed, percentage), then into their rows.</summary>
        private void DistributeToSections(TableGrid grid, int spacing, int tableHeight)
        {
            int count = grid.SectionCount;
            int distributable = Math.Max(0, tableHeight - (count + 1) * spacing);
            int minimumGuess = 0, percentGuess = 0;
            bool hasBody = false;
            for (int s = 0; s < count; s++)
            {
                TableGrid.Section section = grid.Sections[s];
                minimumGuess += section.Height;
                percentGuess += !float.IsNaN(section.Percent) ? PercentSize(section, distributable) : section.Height;
                hasBody |= section.IsBody;
            }
            if (distributable <= minimumGuess)
                return;
            int percentSize = 0;
            if (percentGuess > minimumGuess)
            {
                int share = Math.Min(percentGuess, distributable) - minimumGuess, difference = percentGuess - minimumGuess, rest = share, lastSection = -1;
                for (int s = 0; s < count; s++)
                {
                    ref TableGrid.Section section = ref grid.Sections[s];
                    if (float.IsNaN(section.Percent))
                        continue;
                    int delta = MulDiv(share, PercentSize(section, distributable) - section.Height, difference);
                    section.Height += delta;
                    section.Grown = true;
                    rest -= delta;
                    minimumGuess += delta;
                    lastSection = s;
                }
                if (lastSection >= 0)
                {
                    grid.Sections[lastSection].Height += rest;
                    minimumGuess += rest;
                }
            }
            // Which sections grow: bodies before headers and footers; auto, then fixed, then percentage ones.
            int kind = -1;
            for (int candidate = 0; candidate < 3 && kind < 0; candidate++)
            {
                for (int s = 0; s < count; s++)
                {
                    if ((!hasBody || grid.Sections[s].IsBody) && KindOf(grid.Sections[s]) == candidate)
                    {
                        kind = candidate;
                        break;
                    }
                }
            }
            int sectionsSize = 0, growing = 0;
            for (int s = 0; s < count; s++)
            {
                if ((!hasBody || grid.Sections[s].IsBody) && KindOf(grid.Sections[s]) == kind)
                {
                    sectionsSize += grid.Sections[s].Height;
                    growing++;
                }
            }
            _ = percentSize;
            int remaining = distributable - minimumGuess;
            if (remaining > 0 && growing > 0)
            {
                int rest = remaining, lastSection = -1;
                for (int s = 0; s < count; s++)
                {
                    ref TableGrid.Section section = ref grid.Sections[s];
                    if ((hasBody && !section.IsBody) || KindOf(section) != kind)
                        continue;
                    int delta = sectionsSize > 0 ? MulDiv(remaining, section.Height, sectionsSize) : remaining / growing;
                    section.Height += delta;
                    section.Grown = true;
                    rest -= delta;
                    lastSection = s;
                }
                grid.Sections[lastSection].Height += rest;
            }
            for (int s = 0; s < count; s++)
            {
                TableGrid.Section section = grid.Sections[s];
                if (section.Grown)
                    DistributeToRows(grid, section.FirstRow, section.RowCount, section.Height, false, spacing, section.Height);
            }

            static int PercentSize(in TableGrid.Section section, int distributable)
                => Math.Max(section.Height, LayoutUnits.FromPixels(section.Percent * LayoutUnits.ToPixels(distributable) / 100));

            static int KindOf(in TableGrid.Section section) => !float.IsNaN(section.Percent) ? 2 : section.Constrained ? 1 : 0;
        }

        /// <summary>A section's rows and their cells placed (Chromium's section and row layout algorithms): rows a spacing apart, each cell at its columns, as tall as its rows, its content aligned.</summary>
        private void PlaceSection(TableGrid grid, ref TableGrid.Section section, int x, int y, int width, int gridWidth)
        {
            LayoutBox box = section.Box;
            box.X = x;
            box.Width = width;
            ResetEdges(box);
            int offset = 0;
            for (int r = section.FirstRow; r < section.FirstRow + section.RowCount; r++)
            {
                if (r > section.FirstRow)
                    offset += grid.SpacingY;
                ref TableGrid.Row row = ref grid.Rows[r];
                LayoutBox rowBox = row.Box;
                rowBox.X = 0;
                rowBox.Y = offset;
                rowBox.Width = width;
                rowBox.Height = row.Height;
                ResetEdges(rowBox);
                PlaceCells(grid, ref row, gridWidth);
                BlockLayout.Relative(rowBox, width, -1);
                offset += row.Height;
            }
            box.Height = section.RowCount == 0 ? section.Height : offset;
            BlockLayout.Relative(box, width, -1);
        }

        private static void ResetEdges(LayoutBox box)
        {
            box.MarginTop = box.MarginRight = box.MarginBottom = box.MarginLeft = 0;
            box.BorderTop = box.BorderRight = box.BorderBottom = box.BorderLeft = 0;
            box.PaddingTop = box.PaddingRight = box.PaddingBottom = box.PaddingLeft = 0;
        }

        private void PlaceCells(TableGrid grid, ref TableGrid.Row row, int gridWidth)
        {
            var tabulator = new BaselineTabulator();
            for (int c = row.FirstCell; c < row.FirstCell + row.CellCount; c++)
            {
                ref TableGrid.Cell cell = ref grid.Cells[c];
                LayoutBox box = cell.Box;
                int height = 0;
                for (int i = 0; i < cell.RowSpan; i++)
                    height += grid.Rows[cell.Row + i].Height + (i > 0 ? grid.SpacingY : 0);
                int width = CellWidth(grid, cell);
                CellBoxModel(grid, cell, gridWidth);
                engine.Block.LayoutTableCell(box, width);         // as measured: the memo keeps what that layout left
                box.X = cell.Column < grid.ColumnCount ? grid.Columns[cell.Column].Offset - grid.SpacingX : 0;
                box.Y = 0;
                box.Height = height;
                Alignment alignment = AlignmentOf(box);
                int shift = alignment switch
                {
                    Alignment.Center => (height - cell.Measured) / 2,
                    Alignment.End => height - cell.Measured,
                    Alignment.Baseline when cell.HasContent => row.Baseline - cell.MeasuredBaseline,
                    _ => 0,
                };
                if (shift != 0)
                    BlockLayout.MoveContent(box, shift);
                if (alignment == Alignment.Baseline && box.FirstBaseline < 0)
                    box.FirstBaseline = box.LastBaseline = cell.MeasuredBaseline + shift;
                tabulator.Process(height, cell.MeasuredBaseline + shift, alignment == Alignment.Baseline, cell.HasContent, cell.RowSpan > 1, box.PaddingBottom + box.BorderBottom);
                BlockLayout.Relative(box, gridWidth, -1);
            }
            row.Baseline = tabulator.Baseline(row.Height);
            foreach (LayoutBox child in row.Box.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                {
                    (child.StaticX, child.StaticY) = (0, 0);
                    engine.Positioned.Defer(child);
                }
            }
        }

        /// <summary>
        /// The col and colgroup boxes over the columns they span (Chromium's column geometries): from the first section's top
        /// to the last's bottom, a column group's columns placed in it.
        /// </summary>
        private static void PlaceColumnElements(LayoutBox table, TableGrid grid)
        {
            if (grid.ColumnElementCount == 0)
                return;
            int top = 0, bottom = 0, x = 0;
            bool any = false;
            for (int s = 0; s < grid.SectionCount; s++)
            {
                LayoutBox section = grid.Sections[s].Box;
                if (!any)
                {
                    (top, bottom, x) = (section.Y, section.Y + section.Height, section.X);
                    any = true;
                }
                else
                {
                    top = Math.Min(top, section.Y);
                    bottom = Math.Max(bottom, section.Y + section.Height);
                }
            }
            int first = grid.ColumnCount > 0 ? grid.Columns[0].Offset : 0;
            for (int i = 0; i < grid.ColumnElementCount; i++)
            {
                TableGrid.ColumnElement element = grid.ColumnElements[i];
                LayoutBox box = element.Box;
                ResetEdges(box);
                int start = element.Start, span = Math.Min(element.Span, grid.ColumnCount - start);
                if (!any || start >= grid.ColumnCount || span <= 0)
                {
                    box.X = box.Y = box.Width = box.Height = 0;
                    continue;
                }
                int end = start + span - 1;
                box.X = x + grid.Columns[start].Offset - first;
                box.Y = top;
                box.Width = grid.Columns[end].Offset + grid.Columns[end].Size - grid.Columns[start].Offset;
                box.Height = bottom - top;
            }
            // A column's place is in its group's box.
            for (int i = 0; i < grid.ColumnElementCount; i++)
            {
                LayoutBox box = grid.ColumnElements[i].Box;
                if (box.TablePart == TablePart.Column && box.Parent != table && box.Parent.TablePart == TablePart.ColumnGroup)
                {
                    box.X -= box.Parent.X;
                    box.Y -= box.Parent.Y;
                }
            }
        }
    }
}
