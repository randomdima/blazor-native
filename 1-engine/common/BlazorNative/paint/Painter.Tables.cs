using System;
using BlazorNative.Css;
using BlazorNative.Layout;
using BlazorNative.Style;

namespace BlazorNative.Paint
{
    public sealed partial class Painter
    {
        // ---- tables (CSS 2.1 §17.5.1, §17.6; Chromium's table painters) ----

        /// <summary>
        /// A table part's decorations, where they differ from a block's; false to paint it as one. A table paints its
        /// background and border around its grid alone, its captions outside, then its columns' backgrounds into their
        /// cells; a row group or row paints its background into its cells; a column paints nothing itself; a cell whose
        /// borders collapse leaves them to its table, and one empty with <c>empty-cells: hide</c> paints nothing.
        /// </summary>
        private bool DecorateTablePart(LayoutBox box, int x, int y)
        {
            switch (box.TablePart)
            {
                case TablePart.Table:
                    TableGrid grid = box.Grid;
                    if ((box.PaintFlags & Decorated) != 0)
                    {
                        bool canvas = box == layout.Root || box == _canvasSource;
                        Decorate(box.Style, x, y + grid.GridTop, box.Width, grid.GridHeight, background: !canvas, borders: !grid.Collapsed);
                    }
                    PaintColumnBackgrounds(box, x, y);
                    return true;
                case TablePart.RowGroup:
                case TablePart.Row:
                    if ((box.PaintFlags & Decorated) != 0 && Visible(box.Style))
                        PaintPartIntoCells(box, box.Style, x, y, PixelRect.Snap(x, y, box.Width, box.Height));
                    return true;
                case TablePart.Column:
                case TablePart.ColumnGroup:
                    return true;
                case TablePart.Cell:
                    TableGrid table = TableOf(box);
                    if (table == null)
                        return false;
                    if (!table.Collapsed && box.Children.Count == 0 && box.Style.EmptyCells.Keyword == CssKeywords.Hide)
                        return true;
                    if ((box.PaintFlags & Decorated) != 0)
                        Decorate(box.Style, x, y, box.Width, box.Height, background: true, borders: !table.Collapsed);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>A cell's table: its row's row group's.</summary>
        private static TableGrid TableOf(LayoutBox cell) => cell.Parent?.Parent?.Parent?.Grid;

        /// <summary>
        /// A row group's or row's background into each of its cells' border boxes, positioned over the part's own box, as
        /// Chromium's PaintTablePartBackgroundIntoCells; nothing between the cells.
        /// </summary>
        private void PaintPartIntoCells(LayoutBox part, ComputedStyle style, int x, int y, PixelRect whole)
        {
            if (part.TablePart == TablePart.Row)
            {
                foreach (LayoutBox cell in part.Children)
                {
                    if (cell.TablePart == TablePart.Cell)
                        FillCell(style, cell, x + cell.X, y + cell.Y, whole);
                }
                return;
            }
            foreach (LayoutBox row in part.Children)
            {
                if (row.TablePart == TablePart.Row)
                    PaintPartIntoCells(row, style, x + row.X, y + row.Y, whole);
            }
        }

        private void FillCell(ComputedStyle style, LayoutBox cell, int x, int y, PixelRect whole)
        {
            if (!Visible(cell.Style))
                return;
            PixelRect rect = PixelRect.Snap(x, y, cell.Width, cell.Height);
            uint color = ColorOf(style, style.BackgroundColor);
            if (Alpha(color) != 0)
                _list.FillRect(rect, default, color);
            CssValue image = style.BackgroundImage;
            if (image.Kind == CssValueKind.LinearGradient)
                _list.FillGradient(rect, default, Gradient(style, (LinearGradient)image.Data, whole));
        }

        /// <summary>The backgrounds of the table's col and colgroup elements into the cells of their columns (Chromium's PaintColumnsBackground).</summary>
        private void PaintColumnBackgrounds(LayoutBox table, int x, int y)
        {
            TableGrid grid = table.Grid;
            for (int i = 0; i < grid.ColumnElementCount; i++)
            {
                TableGrid.ColumnElement element = grid.ColumnElements[i];
                LayoutBox column = element.Box;
                if (element.Span == 0 || !Visible(column.Style)
                    || (Alpha(ColorOf(column.Style, column.Style.BackgroundColor)) == 0 && column.Style.BackgroundImage.Kind != CssValueKind.LinearGradient))
                    continue;
                int cx = x + column.X, cy = y + column.Y;
                if (column.Parent != table)
                    (cx, cy) = (cx + column.Parent.X, cy + column.Parent.Y);
                PixelRect whole = PixelRect.Snap(cx, cy, column.Width, column.Height);
                int last = element.Start + element.Span - 1;
                for (int s = 0; s < grid.SectionCount; s++)
                {
                    LayoutBox section = grid.Sections[s].Box;
                    foreach (LayoutBox row in section.Children)
                    {
                        if (row.TablePart != TablePart.Row)
                            continue;
                        foreach (LayoutBox cell in row.Children)
                        {
                            if (cell.TablePart != TablePart.Cell)
                                continue;
                            int index = grid.Cells[cell.TableIndex].Column;
                            if (index >= element.Start && index <= last)
                                FillCell(column.Style, cell, x + section.X + row.X + cell.X, y + section.Y + row.Y + cell.Y, whole);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// The table's collapsed borders (CSS 2.1 §17.6.2), section by section as Chromium's PaintCollapsedBorders: each
        /// edge as wide as its winning border, centred on its grid line, stretched or shortened by half the joints it wins
        /// or loses, in its border's colour.
        /// </summary>
        private void PaintCollapsedBorders(LayoutBox table, int x, int y)
        {
            TableGrid grid = table.Grid;
            if (grid.EdgesPerRow == 0 || grid.ColumnCount == 0 || !Visible(table.Style))
                return;
            int perRow = grid.EdgesPerRow, columns = Math.Min(grid.ColumnCount, perRow / 2 - 1);
            int previousPainted = -1;
            for (int s = 0; s < grid.SectionCount; s++)
            {
                TableGrid.Section section = grid.Sections[s];
                if (section.RowCount == 0)
                    continue;
                LayoutBox sectionBox = section.Box;
                int sx = x + sectionBox.X, sy = y + sectionBox.Y;
                for (int index = section.FirstRow * perRow; index < grid.EdgesPerRow * grid.EdgeRowCount; index++)
                {
                    int row = index / perRow, column = index % perRow / 2;
                    int inSection = row - section.FirstRow;
                    if (inSection > section.RowCount)
                    {
                        previousPainted = row - 1;
                        break;
                    }
                    if (!grid.CanPaint(index) || column > columns)
                        continue;
                    int rowStart = RowOffset(grid, section, inSection);
                    int width = grid.EdgeWidth(index);
                    int left, top, w, h;
                    bool inline = index % perRow % 2 != 0;
                    if (inline)
                    {
                        if (column + 1 > columns || (previousPainted == row))
                            continue;
                        left = ColumnOffset(grid, column);
                        w = ColumnOffset(grid, column + 1) - left;
                        top = rowStart - width / 2;
                        h = width;
                        (int startJoint, int endJoint, bool startWins, bool endWins) = Joints(grid, index, inline);
                        if (startWins)
                        {
                            left -= startJoint / 2;
                            w += startJoint / 2;
                        }
                        else
                        {
                            left += startJoint / 2;
                            w -= startJoint / 2;
                        }
                        w += endWins ? endJoint / 2 : -(endJoint / 2);
                    }
                    else
                    {
                        if (inSection + 1 > section.RowCount)
                            continue;
                        top = rowStart;
                        h = RowOffset(grid, section, inSection + 1) - rowStart;
                        left = ColumnOffset(grid, column) - width / 2;
                        w = width;
                        (int startJoint, int endJoint, bool startWins, bool endWins) = Joints(grid, index, inline);
                        if (startWins)
                        {
                            top -= startJoint / 2;
                            h += startJoint / 2;
                        }
                        else
                        {
                            top += startJoint / 2;
                            h -= startJoint / 2;
                        }
                        h += endWins ? endJoint / 2 : -(endJoint / 2);
                    }
                    TableGrid.Edge edge = grid.Edges[index];
                    uint color = ColorOf(edge.Style, edge.Side switch
                    {
                        TableGrid.EdgeSide.Top => edge.Style.BorderTopColor,
                        TableGrid.EdgeSide.Right => edge.Style.BorderRightColor,
                        TableGrid.EdgeSide.Bottom => edge.Style.BorderBottomColor,
                        _ => edge.Style.BorderLeftColor,
                    });
                    PixelRect rect = PixelRect.Snap(sx + left, sy + top, w, h);
                    if (Alpha(color) != 0 && rect.Width > 0 && rect.Height > 0)
                        _list.FillRect(rect, default, color);
                }
            }
        }

        /// <summary>A row's start in its section, or the section's last row's end; collapsed borders have no spacing between rows.</summary>
        private static int RowOffset(TableGrid grid, in TableGrid.Section section, int inSection)
        {
            if (inSection < section.RowCount)
                return grid.Rows[section.FirstRow + inSection].Box.Y;
            LayoutBox last = grid.Rows[section.FirstRow + section.RowCount - 1].Box;
            return last.Y + last.Height;
        }

        /// <summary>A column's start in its section, or the last column's end.</summary>
        private static int ColumnOffset(TableGrid grid, int column)
            => column < grid.ColumnCount ? grid.Columns[column].Offset : grid.Columns[grid.ColumnCount - 1].Offset + grid.Columns[grid.ColumnCount - 1].Size;

        /// <summary>
        /// Chromium's ComputeEdgeJoints: at each end of an edge, how wide the crossing is (the larger of the two edges across
        /// it, by paint precedence), and whether this edge takes it.
        /// </summary>
        private static (int Start, int End, bool StartWins, bool EndWins) Joints(TableGrid grid, int index, bool inline)
        {
            int perRow = grid.EdgesPerRow;
            int before = inline ? index - 2 : index - 1, after = inline ? index : index + 1;
            int over = inline ? index - (perRow + 1) : index - perRow, under = inline ? index - 1 : index;
            int inlineCompare = Compare(grid, before, after);
            int blockCompare = Compare(grid, over, under);
            int start = blockCompare == 1 ? Width(grid, over) : Width(grid, under);
            int startCross = inlineCompare == 1 ? Width(grid, before) : Width(grid, after);
            int inlineVsBlock = Compare(grid, inlineCompare == 1 ? before : after, blockCompare == 1 ? over : under);
            bool startWins = inline ? inlineVsBlock != -1 && inlineCompare != 1 : inlineVsBlock != 1 && blockCompare != 1;

            before = inline ? index : index + perRow - 1;
            after = inline ? index + 2 : index + perRow + 1;
            over = inline ? index - (perRow - 1) : index;
            under = inline ? index + 1 : index + perRow;
            inlineCompare = Compare(grid, before, after);
            blockCompare = Compare(grid, over, under);
            int end = blockCompare == 1 ? Width(grid, over) : Width(grid, under);
            int endCross = inlineCompare == 1 ? Width(grid, before) : Width(grid, after);
            inlineVsBlock = Compare(grid, inlineCompare == 1 ? before : after, blockCompare == 1 ? over : under);
            bool endWins = inline ? inlineVsBlock != -1 && inlineCompare != -1 : inlineVsBlock != 1 && blockCompare != -1;
            // An inline edge widens by the block joint's inline size; a block edge by the inline joint's block size.
            return inline ? (start, end, startWins, endWins) : (startCross, endCross, startWins, endWins);
        }

        private static int Width(TableGrid grid, int index) => index >= 0 ? grid.EdgeWidth(index) : 0;

        /// <summary>
        /// Chromium's TableCollapsedEdge::CompareForPaint: 1 when the first edge takes the joint, -1 when the second, 0 for
        /// a tie: wider wins, then by style (hidden first), then the earlier box.
        /// </summary>
        private static int Compare(TableGrid grid, int a, int b)
        {
            if (a == b)
                return 0;
            bool aPaints = a >= 0 && grid.CanPaint(a), bPaints = b >= 0 && grid.CanPaint(b);
            if (aPaints && bPaints)
            {
                int aWidth = grid.EdgeWidth(a), bWidth = grid.EdgeWidth(b);
                if (aWidth != bWidth)
                    return aWidth > bWidth ? 1 : -1;
                TableGrid.Edge ea = grid.Edges[a], eb = grid.Edges[b];
                int aStyle = TableGrid.StyleOf(ea.Style, ea.Side), bStyle = TableGrid.StyleOf(eb.Style, eb.Side);
                if (aStyle == bStyle)
                    return ea.Order < eb.Order ? 1 : ea.Order > eb.Order ? -1 : 0;
                if (bStyle == CssKeywords.Hidden)
                    return 1;
                if (aStyle == CssKeywords.Hidden)
                    return -1;
                return TableGrid.Rank(aStyle) > TableGrid.Rank(bStyle) ? 1 : -1;
            }
            if (!aPaints && !bPaints)
                return 0;
            return aPaints ? 1 : -1;
        }
    }
}
