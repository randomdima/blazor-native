using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Flex layout (CSS Flexbox 1 §9; UI-Engine-Plan.md §4.7): flex base and hypothetical sizes, lines, flexible lengths
    /// resolved with freezing, cross sizes and stretching, then justify-content, align-content and align-self. Rows and
    /// columns, wrapping (<c>wrap-reverse</c> too), gaps and baseline alignment; items come in <c>order</c> from the box tree
    /// (<see cref="BoxTreeBuilder"/>).
    /// </summary>
    internal sealed class FlexLayout(LayoutEngine engine)
    {
        private sealed class FlexItem
        {
            public LayoutBox Box;
            public float Grow, Shrink;
            public int Base, Hypothetical, Min, Max;   // inner (content-box) main sizes
            public int MainEdges, CrossEdges;           // margins, borders and padding along each axis
            public int MainBorderPadding, CrossBorderPadding;
            public int Target;                          // the resolved inner main size
            public bool Frozen;
            public int Cross;                           // the border-box cross size
            public int MainPosition, CrossPosition;     // of the margin box, in the container's content box
            public int AlignSelf;
            public int Ascent;                          // from the margin box's top to the baseline it aligns by; -1 when not aligned by baseline
            public bool AutoMainStart, AutoMainEnd;

            public int OuterTarget => Target + MainEdges;
            public int OuterCross => Cross + CrossEdges - CrossBorderPadding;
        }

        /// <summary>Lays out <paramref name="container"/>'s items in a content box <paramref name="contentWidth"/> wide (and <paramref name="definiteHeight"/> high, or -1); returns the content height.</summary>
        public int Layout(LayoutBox container, int contentWidth, int definiteHeight)
        {
            ComputedStyle style = container.Style;
            int direction = style.FlexDirection.Keyword;
            bool row = direction is CssKeywords.Row or CssKeywords.RowReverse;
            bool reverse = direction is CssKeywords.RowReverse or CssKeywords.ColumnReverse;
            bool wrap = style.FlexWrap.Keyword != CssKeywords.Nowrap;
            bool wrapReverse = style.FlexWrap.Keyword == CssKeywords.WrapReverse;
            int mainSize = row ? contentWidth : definiteHeight;
            int crossSize = row ? definiteHeight : contentWidth;
            int mainGap = Gap((row ? style.ColumnGap : style.RowGap), row ? contentWidth : definiteHeight);
            int crossGap = Gap((row ? style.RowGap : style.ColumnGap), row ? definiteHeight : contentWidth);

            // This container's items and lines go above the marks; nested containers, laid out or measured meanwhile, push
            // theirs above them and take them off again.
            int itemsMark = _itemsUsed, linesMark = _lines.Count;
            foreach (LayoutBox child in container.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                {
                    child.StaticX = container.ContentLeft;
                    child.StaticY = container.ContentTop;
                    engine.Positioned.Defer(child);
                    continue;
                }
                Item(RentItem(), child, container, row, contentWidth, definiteHeight);
            }
            // Nested containers may have grown the array: these items' references are in the one there is now.
            ReadOnlySpan<FlexItem> items = _items.AsSpan(itemsMark, _itemsUsed - itemsMark);

            // Lines: break before the item that would overflow the main size (a single line when nowrap or the size is indefinite).
            int used = 0, lineStart = 0;
            for (int i = 0; i < items.Length; i++)
            {
                int outer = items[i].Hypothetical + items[i].MainEdges;
                if (wrap && mainSize >= 0 && i > lineStart && used + mainGap + outer > mainSize)
                {
                    _lines.Add((i, 0, -1));
                    lineStart = i;
                    used = 0;
                }
                used += (i > lineStart ? mainGap : 0) + outer;
            }
            if (items.Length > lineStart)
                _lines.Add((items.Length, 0, -1));
            int lineCount = _lines.Count - linesMark;

            // A single-line column of indefinite height takes its items' sum clamped by its min-height and max-height as its
            // main size, and its items flex in that (§9.3 step 4, as Chromium does): under a max-height a scroller shrinks to fit.
            if (mainSize < 0 && !row && lineCount == 1)
            {
                (int minHeight, int maxHeight) = HeightLimits(container);
                int sum = HypotheticalSum(Line(items, linesMark, 0), mainGap);
                if (sum < minHeight || sum > maxHeight)
                    mainSize = Math.Clamp(sum, minHeight, maxHeight);
            }

            int usedMain = 0;
            for (int l = 0; l < lineCount; l++)
            {
                ReadOnlySpan<FlexItem> line = Line(items, linesMark, l);
                if (mainSize >= 0)
                    ResolveFlexibleLengths(line, mainSize, mainGap);
                else
                {
                    foreach (FlexItem item in line)
                        item.Target = item.Hypothetical;
                }
                usedMain = Math.Max(usedMain, Sum(line, mainGap));
            }
            int main = mainSize >= 0 ? mainSize : usedMain;

            // Cross sizes: each item laid out at its main size, then lines as tall as their tallest item, or as their items
            // aligned by baseline reach above and below their shared baseline (§9.4 step 8); the container's, if single and definite.
            for (int l = 0; l < lineCount; l++)
            {
                int cross = 0, ascent = -1, descent = 0;
                foreach (FlexItem item in Line(items, linesMark, l))
                {
                    // A row's item that stretches is laid out again at the line's height, so this one only sizes it.
                    LayoutItem(item, row, contentWidth, definiteHeight, crossFromLine: -1, sizing: row && Stretches(item, row));
                    if (item.AlignSelf == CssKeywords.Baseline && !AutoCrossMargins(item.Box, row))
                    {
                        LayoutBox box = item.Box;
                        item.Ascent = box.MarginTop + (box.FirstBaseline >= 0 ? box.FirstBaseline : box.Height);
                        ascent = Math.Max(ascent, item.Ascent);
                        descent = Math.Max(descent, item.OuterCross - item.Ascent);
                    }
                    else
                        cross = Math.Max(cross, item.OuterCross);
                }
                _lines[linesMark + l] = (_lines[linesMark + l].End, ascent >= 0 ? Math.Max(cross, ascent + descent) : cross, ascent);
            }
            // An indefinite cross size is the lines' clamped by the container's min and max (§9.4 steps 8 and 15): a single
            // line takes it, and lines stretch into it (the templates' navbar, centred in its min-height).
            (int crossMin, int crossMax) = crossSize < 0 && row ? HeightLimits(container) : (0, int.MaxValue);
            if (lineCount == 1 && !wrap)
                SetLineCross(linesMark, crossSize >= 0 ? crossSize : Math.Clamp(_lines[linesMark].Cross, crossMin, Math.Max(crossMin, crossMax)));

            // align-content: the lines in the cross axis (stretching them when there is room and nothing else is asked for).
            int totalCross = 0;
            for (int l = 0; l < lineCount; l++)
                totalCross += _lines[linesMark + l].Cross + (l > 0 ? crossGap : 0);
            int containerCross = crossSize >= 0 ? crossSize : Math.Clamp(totalCross, crossMin, Math.Max(crossMin, crossMax));
            int alignContent = style.AlignContent.Keyword;
            int crossFree = containerCross - totalCross;
            if (wrap && crossFree > 0 && alignContent is CssKeywords.Normal or CssKeywords.Stretch)
            {
                // Each line's share kept fractional and its ends rounded, as Chromium has it: 8 px over 3 lines go 171, 170, 171 units.
                double extra = crossFree / (double)lineCount;
                for (int l = 0; l < lineCount; l++)
                    SetLineCross(linesMark + l, _lines[linesMark + l].Cross + Round((l + 1) * extra) - Round(l * extra));
                crossFree = 0;
            }
            (int crossStart, double crossBetween) = wrap ? Distribute(alignContent, crossFree, lineCount, wrapReverse) : (0, 0);
            double crossExtra = 0;

            // Stretch, then place: main axis by justify-content and auto margins, cross axis by align-self.
            int justify = style.JustifyContent.Keyword;
            int crossOffset = 0;
            // wrap-reverse places lines from the physical start too, the last first, as with items in a reversed line.
            for (int placed = 0; placed < lineCount; placed++)
            {
                int l = wrapReverse ? lineCount - 1 - placed : placed;
                ReadOnlySpan<FlexItem> line = Line(items, linesMark, l);
                (_, int lineCross, int lineAscent) = _lines[linesMark + l];
                foreach (FlexItem item in line)
                {
                    if (Stretches(item, row))
                        LayoutItem(item, row, contentWidth, definiteHeight, crossFromLine: lineCross, sizing: false);
                }
                int free = main - Sum(line, mainGap);
                int autoMargins = 0;
                foreach (FlexItem item in line)
                    autoMargins += (item.AutoMainStart ? 1 : 0) + (item.AutoMainEnd ? 1 : 0);
                (int start, double between) = autoMargins > 0 && free > 0 ? (0, 0) : Distribute(justify, free, line.Length, reverse);
                int perMargin = autoMargins > 0 && free > 0 ? free / autoMargins : 0;
                int position = start;
                double extra = 0;
                int lineOffset = crossStart + crossOffset + Round(crossExtra);
                // Reversed lines are placed from the physical start too, last item first, as Chromium does (it decides which item a rounding favours).
                for (int i = 0; i < line.Length; i++)
                {
                    FlexItem item = line[reverse ? line.Length - 1 - i : i];
                    if (reverse ? item.AutoMainEnd : item.AutoMainStart)
                        position += perMargin;
                    item.MainPosition = position + Round(extra);
                    position += item.OuterTarget + ((reverse ? item.AutoMainStart : item.AutoMainEnd) ? perMargin : 0) + mainGap;
                    extra += between;
                    item.CrossPosition = lineOffset + CrossOffset(item, lineCross - item.OuterCross, lineAscent, row, wrapReverse);
                    Place(item, container, row, item.MainPosition);
                }
                if (placed == 0 && line.Length > 0)
                    TakeBaselines(container, line, reverse);
                crossOffset += lineCross + crossGap;
                crossExtra += crossBetween;
            }
            Release(items);
            _itemsUsed = itemsMark;
            _lines.RemoveRange(linesMark, _lines.Count - linesMark);
            return row ? containerCross : main;
        }

        /// <summary>
        /// The container's first and last baselines are both its first line's (CSS Flexbox 1 §8.5): the baseline its items
        /// aligned by baseline share, else that of the item placed first, synthesized from its bottom border edge when it has
        /// none. The first line and item are those placed physically first: the last in order in a reversed row or column,
        /// the last line with wrap-reverse. Chromium 158 gives a flex container no other last baseline, in a column or a
        /// wrapped row too.
        /// </summary>
        private static void TakeBaselines(LayoutBox container, ReadOnlySpan<FlexItem> line, bool reverse)
        {
            LayoutBox first = line[reverse ? ^1 : 0].Box;
            foreach (FlexItem item in line)
            {
                if (item.Ascent >= 0)
                {
                    first = item.Box;
                    break;
                }
            }
            int baseline = first.Y + (first.FirstBaseline >= 0 ? first.FirstBaseline : first.Height);
            container.FirstBaseline = container.LastBaseline = baseline;
        }

        /// <summary>A container's content height limits from its min-height and max-height (percentages of an indefinite height as none).</summary>
        private static (int Min, int Max) HeightLimits(LayoutBox container)
        {
            int vertical = container.BorderTop + container.PaddingTop + container.PaddingBottom + container.BorderBottom;
            return (BlockLayout.ClampHeight(container, 0, -1, vertical), BlockLayout.ClampHeight(container, int.MaxValue, -1, vertical));
        }

        // Scratch kept across calls and passes, as stacks (see Layout).
        private FlexItem[] _items = new FlexItem[64];
        private int _itemsUsed;
        private readonly List<(int End, int Cross, int Ascent)> _lines = new List<(int, int, int)>();

        /// <summary>Empties the scratch stacks at a pass's start, whatever an exception left on them.</summary>
        public void Begin()
        {
            Release(_items.AsSpan(0, _itemsUsed));
            _itemsUsed = 0;
            _lines.Clear();
        }

        /// <summary>
        /// Drops the items' boxes as they go back on the stack: the stack keeps its largest size, and a box held there would
        /// keep its element and the tree around it alive after they left the document.
        /// </summary>
        private static void Release(ReadOnlySpan<FlexItem> items)
        {
            foreach (FlexItem item in items)
                item.Box = null;
        }

        private FlexItem RentItem()
        {
            if (_itemsUsed == _items.Length)
                Array.Resize(ref _items, _items.Length * 2);
            return _items[_itemsUsed++] ??= new FlexItem();
        }

        /// <summary>Line <paramref name="index"/> of the container whose lines start at <paramref name="linesMark"/>.</summary>
        private ReadOnlySpan<FlexItem> Line(ReadOnlySpan<FlexItem> items, int linesMark, int index)
        {
            int start = index > 0 ? _lines[linesMark + index - 1].End : 0;
            return items[start.._lines[linesMark + index].End];
        }

        private void SetLineCross(int line, int cross) => _lines[line] = _lines[line] with { Cross = cross };

        /// <summary>
        /// The container's min-content and max-content widths: in a row, the items' contributions side by side (a wrapping
        /// row's min-content is its widest item's); in a column, the widest item's.
        /// </summary>
        public (int Min, int Max) IntrinsicWidths(LayoutBox container)
        {
            ComputedStyle style = container.Style;
            bool row = style.FlexDirection.Keyword is CssKeywords.Row or CssKeywords.RowReverse;
            bool wrap = style.FlexWrap.Keyword != CssKeywords.Nowrap;
            int gap = row ? Gap(style.ColumnGap, -1) : 0;
            int min = 0, max = 0, count = 0;
            foreach (LayoutBox child in container.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                    continue;
                (int childMin, int childMax) = engine.Block.OuterIntrinsicWidths(child);
                count++;
                if (row)
                {
                    min = wrap ? Math.Max(min, childMin) : min + childMin;
                    max += childMax;
                }
                else
                {
                    min = Math.Max(min, childMin);
                    max = Math.Max(max, childMax);
                }
            }
            int gaps = gap * Math.Max(0, count - 1);
            return (wrap ? min : min + gaps, max + gaps);
        }

        private static int Gap(CompactValue gap, int basis) => BlockLayout.Resolve(gap, basis) ?? 0;

        private static int Sum(ReadOnlySpan<FlexItem> line, int gap)
        {
            int sum = 0;
            foreach (FlexItem item in line)
                sum += item.OuterTarget;
            return sum + gap * Math.Max(0, line.Length - 1);
        }

        private static int HypotheticalSum(ReadOnlySpan<FlexItem> line, int gap)
        {
            int sum = 0;
            foreach (FlexItem item in line)
                sum += item.Hypothetical + item.MainEdges;
            return sum + gap * Math.Max(0, line.Length - 1);
        }

        /// <summary>
        /// justify-content and align-content, items (lines) taken from the physical start: the free space before the first,
        /// truncated to a layout unit, and between each two, kept fractional and rounded per position. That is Chromium's
        /// arithmetic, found by probing: 3 units over 2 gaps go 2 then 1.
        /// </summary>
        private static (int Start, double Between) Distribute(int keyword, int free, int count, bool reverse)
        {
            if (count == 0)
                return (0, 0);
            return keyword switch
            {
                CssKeywords.FlexEnd => (reverse ? 0 : free, 0),
                CssKeywords.End or CssKeywords.Right => (free, 0),
                CssKeywords.Start or CssKeywords.Left => (0, 0),
                CssKeywords.Center => (free / 2, 0),
                CssKeywords.SpaceBetween => free > 0 && count > 1 ? (0, free / (double)(count - 1)) : (0, 0),
                CssKeywords.SpaceAround => free > 0 ? (free / (2 * count), free / (double)count) : (free / 2, 0),
                CssKeywords.SpaceEvenly => free > 0 ? (free / (count + 1), free / (double)(count + 1)) : (free / 2, 0),
                _ => (reverse ? free : 0, 0),
            };
        }

        /// <summary>
        /// Where the item's margin box goes in its line's cross size: auto margins take the room first, then align-self.
        /// An item aligned by baseline puts its baseline on the line's (<paramref name="lineAscent"/> below the line's top).
        /// wrap-reverse swaps cross-start and cross-end, so flex-start (and stretch, normal, as their fallback) is the
        /// bottom and flex-end the top; baseline alignment stays at the top, as Chromium 158 has it.
        /// </summary>
        private static int CrossOffset(FlexItem item, int room, int lineAscent, bool row, bool wrapReverse)
        {
            ComputedStyle style = item.Box.Style;
            bool anonymous = item.Box.Element == null;
            bool autoStart = !anonymous && (row ? style.MarginTop : style.MarginLeft).IsKeyword(CssKeywords.Auto);
            bool autoEnd = !anonymous && (row ? style.MarginBottom : style.MarginRight).IsKeyword(CssKeywords.Auto);
            if ((autoStart || autoEnd) && room > 0)
                return autoStart && autoEnd ? room / 2 : autoStart ? room : 0;
            if (item.Ascent >= 0)
                return lineAscent - item.Ascent;
            return item.AlignSelf switch
            {
                CssKeywords.FlexEnd => wrapReverse ? 0 : room,
                CssKeywords.End or CssKeywords.SelfEnd => room,
                CssKeywords.Center => room / 2,
                CssKeywords.Start or CssKeywords.SelfStart => 0,
                _ => wrapReverse ? room : 0,
            };
        }

        /// <summary>To the nearest layout unit, halves away from zero (LayoutUnit::FromFloatRound).</summary>
        private static int Round(double units) => (int)Math.Round(units, MidpointRounding.AwayFromZero);

        /// <summary>Fills <paramref name="item"/>, rented and possibly used before, for <paramref name="box"/>: every field is set.</summary>
        private void Item(FlexItem item, LayoutBox box, LayoutBox container, bool row, int contentWidth, int definiteHeight)
        {
            // An anonymous item (a run of text) has the initial values of the non-inherited properties: no edges, flex 0 1 auto.
            bool anonymous = box.Element == null;
            if (!anonymous)
                BlockLayout.BoxModel(box, contentWidth);
            ComputedStyle style = box.Style;
            item.Box = box;
            item.Grow = anonymous ? 0 : style.FlexGrow.Number;
            item.Shrink = anonymous ? 1 : style.FlexShrink.Number;
            item.MainBorderPadding = row ? box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight : box.BorderTop + box.PaddingTop + box.PaddingBottom + box.BorderBottom;
            item.CrossBorderPadding = row ? box.BorderTop + box.PaddingTop + box.PaddingBottom + box.BorderBottom : box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            item.AutoMainStart = !anonymous && (row ? style.MarginLeft : style.MarginTop).IsKeyword(CssKeywords.Auto);
            item.AutoMainEnd = !anonymous && (row ? style.MarginRight : style.MarginBottom).IsKeyword(CssKeywords.Auto);
            (item.Target, item.Frozen, item.Cross, item.MainPosition, item.CrossPosition, item.Ascent) = (0, false, 0, 0, 0, -1);
            item.MainEdges = item.MainBorderPadding + (row ? box.MarginLeft + box.MarginRight : box.MarginTop + box.MarginBottom);
            item.CrossEdges = item.CrossBorderPadding + (row ? box.MarginTop + box.MarginBottom : box.MarginLeft + box.MarginRight);
            int alignSelf = anonymous ? CssKeywords.Auto : style.AlignSelf.Keyword;
            item.AlignSelf = alignSelf == CssKeywords.Auto ? container.Style.AlignItems.Keyword : alignSelf;
            // A column's items cannot share a baseline along the cross axis: baseline falls back to flex-start (§8.3).
            if (item.AlignSelf == CssKeywords.Baseline && !row)
                item.AlignSelf = CssKeywords.FlexStart;

            int mainBasis = row ? contentWidth : definiteHeight;
            bool borderBox = BlockLayout.BorderBox(style);
            int? Inner(CompactValue value)
            {
                if (anonymous)
                    return null;
                if (row && BlockLayout.IsIntrinsic(value))
                    return engine.Block.IntrinsicWidth(box, value, mainBasis < 0 ? -1 : Math.Max(0, mainBasis - item.MainEdges));
                int? size = BlockLayout.Resolve(value, mainBasis);
                return size == null ? null : borderBox ? Math.Max(0, size.Value - item.MainBorderPadding) : size;
            }
            CompactValue basis = style.FlexBasis;
            int? baseSize = basis.Kind is CssValueKind.Length or CssValueKind.Percentage or CssValueKind.Sum ? Inner(basis) : null;
            baseSize ??= basis.IsKeyword(CssKeywords.Auto) ? Inner((row ? style.Width : style.Height)) : null;
            item.Base = baseSize ?? ContentMainSize(box, row, contentWidth);

            int? specified = Inner(row ? style.Width : style.Height);
            int? min = Inner(row ? style.MinWidth : style.MinHeight);
            int? max = Inner(row ? style.MaxWidth : style.MaxHeight);
            if (min == null)
            {
                // The automatic minimum size (§4.5) of an item that is not a scroll container: the content's min-content
                // size, capped by a specified size and by the max size.
                bool scrolls = BlockLayout.ScrollContainer(box, row ? style.OverflowX : style.OverflowY);
                int contentMin = scrolls ? 0 : row ? engine.Block.IntrinsicContentWidths(box).Min : ContentBlockSize(box, contentWidth);
                min = Math.Min(Math.Min(contentMin, specified ?? int.MaxValue), max ?? int.MaxValue);
            }
            item.Min = min.Value;
            item.Max = max ?? int.MaxValue;
            item.Hypothetical = Math.Clamp(item.Base, item.Min, Math.Max(item.Min, item.Max));
        }

        /// <summary>
        /// A column item's content size suggestion (§4.5): its content's height laid out at the container's width, whatever
        /// height it has; a replaced box's is its height there.
        /// </summary>
        private int ContentBlockSize(LayoutBox box, int contentWidth)
        {
            int height = ContentMainSize(box, row: false, contentWidth);
            return box.Replaced ? height : box.ContentBlockSize;
        }

        /// <summary>The content's main size: its max-content width in a row; in a column, its height laid out at the container's width.</summary>
        private int ContentMainSize(LayoutBox box, bool row, int contentWidth)
        {
            if (row)
                return engine.Block.IntrinsicContentWidths(box).Max;
            int horizontal = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            int width = engine.Block.ClampWidth(box, contentWidth - box.MarginLeft - box.MarginRight - horizontal, contentWidth, horizontal) + horizontal;
            engine.Block.LayoutAt(box, width, -1, contentWidth, -1, sizing: true);           // LayoutItem lays it out again
            return box.Height - box.BorderTop - box.PaddingTop - box.PaddingBottom - box.BorderBottom;
        }

        /// <summary>
        /// §9.7: grow or shrink the line's items toward its main size, freezing those that hit their limits, until every item
        /// is frozen. Shrinking is weighted by each item's base size.
        /// </summary>
        private static void ResolveFlexibleLengths(ReadOnlySpan<FlexItem> line, int mainSize, int gap)
        {
            int hypotheticalSum = gap * Math.Max(0, line.Length - 1);
            foreach (FlexItem item in line)
                hypotheticalSum += item.Hypothetical + item.MainEdges;
            bool growing = hypotheticalSum < mainSize;
            foreach (FlexItem item in line)
            {
                item.Target = item.Hypothetical;
                float factor = growing ? item.Grow : item.Shrink;
                item.Frozen = factor == 0 || (growing && item.Base > item.Hypothetical) || (!growing && item.Base < item.Hypothetical);
            }
            int initialFree = FreeSpace(line, mainSize, gap);
            while (true)
            {
                bool anyUnfrozen = false;
                double factors = 0;
                foreach (FlexItem item in line)
                {
                    if (item.Frozen)
                        continue;
                    anyUnfrozen = true;
                    factors += growing ? item.Grow : item.Shrink;
                }
                if (!anyUnfrozen)
                    break;
                int free = FreeSpace(line, mainSize, gap);
                if (factors < 1 && Math.Abs(initialFree * factors) < Math.Abs(free))
                    free = (int)(initialFree * factors);
                double scaledShrinkSum = 0;
                foreach (FlexItem item in line)
                {
                    if (!item.Frozen && !growing)
                        scaledShrinkSum += (double)item.Shrink * item.Base;
                }
                int totalViolation = 0;
                foreach (FlexItem item in line)
                {
                    if (item.Frozen)
                        continue;
                    double share = growing ? free * (item.Grow / factors)
                        : scaledShrinkSum > 0 ? free * (item.Shrink * item.Base / scaledShrinkSum) : 0;
                    int target = item.Base + Round(share);
                    int clamped = Math.Clamp(target, item.Min, Math.Max(item.Min, item.Max));
                    totalViolation += clamped - target;
                    item.Target = clamped;
                }
                foreach (FlexItem item in line)
                {
                    if (item.Frozen)
                        continue;
                    bool atMin = item.Target == item.Min, atMax = item.Target == item.Max;
                    if (totalViolation == 0 || (totalViolation > 0 && atMin) || (totalViolation < 0 && atMax))
                        item.Frozen = true;
                }
            }
        }

        private static int FreeSpace(ReadOnlySpan<FlexItem> line, int mainSize, int gap)
        {
            int used = gap * Math.Max(0, line.Length - 1);
            foreach (FlexItem item in line)
                used += (item.Frozen ? item.Target : item.Base) + item.MainEdges;
            return mainSize - used;
        }

        private static bool CrossSizeAuto(LayoutBox box, bool row)
            => box.Element == null || (row ? BlockLayout.AutoHeight(box.Style.Height) : box.Style.Width.IsKeyword(CssKeywords.Auto));

        private static bool Stretches(FlexItem item, bool row)
            => item.AlignSelf is CssKeywords.Stretch or CssKeywords.Normal && CrossSizeAuto(item.Box, row) && !AutoCrossMargins(item.Box, row);

        private static bool AutoCrossMargins(LayoutBox box, bool row)
            => box.Element != null
               && ((row ? box.Style.MarginTop : box.Style.MarginLeft).IsKeyword(CssKeywords.Auto)
                   || (row ? box.Style.MarginBottom : box.Style.MarginRight).IsKeyword(CssKeywords.Auto));

        /// <summary>
        /// Lays the item out at its main size; its cross size from its own height (width), or, stretched, from the line's,
        /// clamped by its min and max cross sizes (§9.4 step 11).
        /// </summary>
        private void LayoutItem(FlexItem item, bool row, int contentWidth, int definiteHeight, int crossFromLine, bool sizing)
        {
            LayoutBox box = item.Box;
            int main = item.Target + item.MainBorderPadding;
            int edges = item.CrossBorderPadding;
            int stretched = crossFromLine >= 0 ? crossFromLine - (item.CrossEdges - edges) : -1;
            if (row)
            {
                if (stretched >= 0)
                    stretched = BlockLayout.ClampHeight(box, stretched - edges, definiteHeight, edges) + edges;
                engine.Block.LayoutAt(box, main, stretched, contentWidth, definiteHeight, sizing);
                item.Cross = box.Height;
            }
            else
            {
                int width = stretched >= 0 ? stretched
                    : CrossSizeAuto(box, row) && item.AlignSelf is CssKeywords.Stretch or CssKeywords.Normal ? contentWidth - box.MarginLeft - box.MarginRight
                    : FitContentWidth(box, contentWidth);
                width = engine.Block.ClampWidth(box, width - edges, contentWidth, edges, contentWidth - box.MarginLeft - box.MarginRight - edges) + edges;
                engine.Block.LayoutAt(box, width, main, contentWidth, definiteHeight, sizing);
                item.Cross = box.Width;
            }
        }

        /// <summary>A column item's width when not stretched: its own width, or its content's within the container's.</summary>
        private int FitContentWidth(LayoutBox box, int contentWidth)
        {
            int edges = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            int? width = box.Element != null ? BlockLayout.Resolve(box.Style.Width, contentWidth) : null;
            if (width != null)
                return BlockLayout.BorderBox(box.Style) ? width.Value : width.Value + edges;
            int available = contentWidth - box.MarginLeft - box.MarginRight - edges;
            if (box.Element != null && BlockLayout.IsIntrinsic(box.Style.Width))
                return engine.Block.IntrinsicWidth(box, box.Style.Width, available) + edges;
            (int min, int max) = engine.Block.IntrinsicContentWidths(box);
            return Math.Min(Math.Max(min, available), max) + edges;
        }

        private static void Place(FlexItem item, LayoutBox container, bool row, int mainPosition)
        {
            LayoutBox box = item.Box;
            if (row)
            {
                box.X = container.ContentLeft + mainPosition + box.MarginLeft;
                box.Y = container.ContentTop + item.CrossPosition + box.MarginTop;
            }
            else
            {
                box.X = container.ContentLeft + item.CrossPosition + box.MarginLeft;
                box.Y = container.ContentTop + mainPosition + box.MarginTop;
            }
        }
    }
}
