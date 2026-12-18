using System;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Block formatting (CSS 2.1 §10.3.3, §10.6.3, §8.3.1; UI-Engine-Plan.md §4.7): widths from the containing block,
    /// auto margins, min and max sizes; children stacked with their adjoining margins collapsed; heights from content.
    /// </summary>
    internal sealed class BlockLayout(LayoutEngine engine)
    {
        /// <summary>
        /// A length, a percentage of <paramref name="basis"/>, or a calc() sum of both, in layout units; null for anything
        /// else, and for a percentage when the basis is indefinite (-1), where it behaves as auto.
        /// </summary>
        public static int? Resolve(CompactValue value, int basis) => Resolve(value.Kind, value.Number, value.Percent, basis);

        public static int? Resolve(CssValue value, int basis) => Resolve(value.Kind, value.Number, value.Percent, basis);

        private static int? Resolve(CssValueKind kind, float number, float percent, int basis) => kind switch
        {
            CssValueKind.Length => LayoutUnits.FromPixels(number),
            CssValueKind.Percentage when basis >= 0 => LayoutUnits.FromPixels(LayoutUnits.ToPixels(basis) * number / 100),
            CssValueKind.Sum when basis >= 0 => LayoutUnits.FromPixels(number + LayoutUnits.ToPixels(basis) * percent / 100),
            _ => null,
        };

        /// <summary>Margins, borders and padding; percentages of padding and margin refer to the containing block's width.</summary>
        public static void BoxModel(LayoutBox box, int containingWidth)
        {
            ComputedStyle style = box.Style;
            box.MarginTop = Resolve(style.MarginTop, containingWidth) ?? 0;
            box.MarginRight = Resolve(style.MarginRight, containingWidth) ?? 0;
            box.MarginBottom = Resolve(style.MarginBottom, containingWidth) ?? 0;
            box.MarginLeft = Resolve(style.MarginLeft, containingWidth) ?? 0;
            box.PaddingTop = Resolve(style.PaddingTop, containingWidth) ?? 0;
            box.PaddingRight = Resolve(style.PaddingRight, containingWidth) ?? 0;
            box.PaddingBottom = Resolve(style.PaddingBottom, containingWidth) ?? 0;
            box.PaddingLeft = Resolve(style.PaddingLeft, containingWidth) ?? 0;
            box.BorderTop = LayoutUnits.FromPixels(style.BorderTopWidth.Number);
            box.BorderRight = LayoutUnits.FromPixels(style.BorderRightWidth.Number);
            box.BorderBottom = LayoutUnits.FromPixels(style.BorderBottomWidth.Number);
            box.BorderLeft = LayoutUnits.FromPixels(style.BorderLeftWidth.Number);
            TableLayout.ApplyCollapsedBorders(box);
        }

        public static bool BorderBox(ComputedStyle style) => style.BoxSizing.Keyword == CssKeywords.BorderBox;

        /// <summary>
        /// An element's box whose overflow along an axis makes it a scroll container: neither <c>visible</c> nor <c>clip</c>,
        /// which clips without scrolling and, unlike <c>hidden</c>, makes no formatting context (CSS Overflow 3 §3.1).
        /// </summary>
        public static bool ScrollContainer(LayoutBox box, CompactValue overflow)
            => box.Element != null && overflow.Keyword is not (CssKeywords.Visible or CssKeywords.Clip);

        /// <summary>A block establishes a new formatting context: its margins never collapse with its children's.</summary>
        public static bool EstablishesContext(LayoutBox box)
        {
            ComputedStyle style = box.Style;
            return box.Parent == null || box.Kind == BoxKind.InlineBlock
                   || box.TablePart is TablePart.Table or TablePart.Cell or TablePart.Caption
                   || ScrollContainer(box, style.OverflowX)
                   || style.Position.Keyword is CssKeywords.Absolute or CssKeywords.Fixed
                   || style.MakesItems
                   || box.Parent.Style.MakesItems
                   || (box.Element != null && style.Display.Keyword == CssKeywords.FlowRoot)
                   || FloatContext.IsFloat(box);
        }

        /// <summary>
        /// Lays out a block-level box in a containing block <paramref name="containingWidth"/> wide (and <paramref name="containingHeight"/>
        /// high, or -1). With <paramref name="shrinkToFit"/> (atomic inlines), an auto width is the content's preferred width
        /// within what is available (CSS 2.1 §10.3.5), and auto margins are 0 (§10.3.2, §10.3.9).
        /// </summary>
        public void Layout(LayoutBox box, int containingWidth, int containingHeight, bool shrinkToFit = false)
        {
            if (box.Element != null)
                BoxModel(box, containingWidth);
            int content = UsedWidth(box, containingWidth, containingWidth, containingHeight, shrinkToFit, autoMargins: !shrinkToFit);
            LayoutAtContentWidth(box, content, containingWidth, containingHeight, forcedHeight: -1);
        }

        /// <summary>
        /// Sets the box's width, and its auto margins when <paramref name="autoMargins"/> (else they stay 0), and returns its
        /// content width. Percentages refer to <paramref name="containingWidth"/>; an auto width fills <paramref name="available"/>,
        /// or shrinks to fit within it, which an absolutely positioned box's insets narrow.
        /// </summary>
        /// <remarks>The box model must be resolved first (<see cref="BoxModel"/>).</remarks>
        public int UsedWidth(LayoutBox box, int containingWidth, int available, int containingHeight, bool shrinkToFit, bool autoMargins)
        {
            if (box.Grid != null)
                return TableWidth(box, containingWidth, available, autoMargins);
            ComputedStyle style = box.Style;
            int horizontal = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            int? width = box.Element != null ? Resolve(style.Width, containingWidth) : null;
            if (width != null && BorderBox(style))
                width = Math.Max(0, width.Value - horizontal);
            else if (box.Element != null && IsIntrinsic(style.Width))
                width = IntrinsicWidth(box, style.Width, available - box.MarginLeft - box.MarginRight - horizontal);
            if (box.Replaced && width == null)
                width = ReplacedWidth(box, containingHeight);
            if (width == null && box.Control is ControlKind.TextField or ControlKind.TextArea or ControlKind.Select)
                width = ControlWidth(box);
            else if (width == null && box.Control is ControlKind.Checkbox or ControlKind.Radio)
                width = ToggleSize(box, horizontal);
            bool autoLeft = autoMargins && box.Element != null && style.MarginLeft.IsKeyword(CssKeywords.Auto);
            bool autoRight = autoMargins && box.Element != null && style.MarginRight.IsKeyword(CssKeywords.Auto);
            int content = width ?? Math.Max(0, available - box.MarginLeft - box.MarginRight - horizontal);
            if (width == null && shrinkToFit)
            {
                (int min, int max) = IntrinsicContentWidths(box);
                content = Math.Min(Math.Max(min, content), max);
            }
            content = ClampWidth(box, content, containingWidth, horizontal, available - box.MarginLeft - box.MarginRight - horizontal);
            if (width != null || content != available - box.MarginLeft - box.MarginRight - horizontal)
            {
                // Over-constrained or with auto margins: the auto margins take the rest (centred when both are auto).
                int rest = available - content - horizontal - (autoLeft ? 0 : box.MarginLeft) - (autoRight ? 0 : box.MarginRight);
                if (autoLeft && autoRight)
                {
                    box.MarginLeft = Math.Max(0, rest / 2);
                    box.MarginRight = rest - box.MarginLeft;
                }
                else if (autoLeft)
                    box.MarginLeft = rest;
                else if (autoRight)
                    box.MarginRight = rest;
            }
            box.Width = content + horizontal;
            return content;
        }

        /// <summary>
        /// A table's width (<see cref="TableLayout.ContentWidth"/>): fit-content whatever the context, its auto margins
        /// taking what is left; returns its content width.
        /// </summary>
        private int TableWidth(LayoutBox box, int containingWidth, int available, bool autoMargins)
        {
            TableLayout.ApplyCollapsedBorders(box);
            ComputedStyle style = box.Style;
            int horizontal = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
            bool autoLeft = autoMargins && box.Element != null && style.MarginLeft.IsKeyword(CssKeywords.Auto);
            bool autoRight = autoMargins && box.Element != null && style.MarginRight.IsKeyword(CssKeywords.Auto);
            int content = engine.Table.ContentWidth(box, containingWidth, available - (autoLeft ? 0 : box.MarginLeft) - (autoRight ? 0 : box.MarginRight));
            int rest = available - content - horizontal - (autoLeft ? 0 : box.MarginLeft) - (autoRight ? 0 : box.MarginRight);
            if (autoLeft && autoRight)
            {
                box.MarginLeft = Math.Max(0, rest / 2);
                box.MarginRight = rest - box.MarginLeft;
            }
            else if (autoLeft)
                box.MarginLeft = rest;
            else if (autoRight)
                box.MarginRight = rest;
            box.Width = content + horizontal;
            return content;
        }

        /// <summary>
        /// Lays out a table cell's content at its border-box width (<see cref="TableLayout"/>, which set its box model) and
        /// returns the content's height: a cell's own height is the row's to apply, not its block layout's (CSS 2.1 §17.5.3).
        /// </summary>
        internal int LayoutTableCell(LayoutBox cell, int width)
        {
            cell.Width = width;
            int content = Math.Max(0, width - cell.BorderLeft - cell.PaddingLeft - cell.PaddingRight - cell.BorderRight);
            cell.CollapsedTop = cell.CollapsedBottom = default;
            return LayoutContent(cell, content, -1, sizing: false);
        }

        /// <summary>
        /// Moves a laid-out box's content down by <paramref name="dy"/> (a table cell's vertical-align): its block children,
        /// or its lines' fragments, pieces and atoms, and its baselines. The box's layout memo is dropped, since its subtree
        /// no longer stands as its content layout left it.
        /// </summary>
        internal static void MoveContent(LayoutBox box, int dy)
        {
            bool inline = box.Kind == BoxKind.InlineContainer || box.InlineContent;
            foreach (LayoutBox child in box.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                    child.StaticY += dy;
                else if (inline)
                    MoveInline(child, dy);
                else
                    child.Y += dy;
            }
            if (box.HasEllipses)
            {
                foreach (ref TextFragment ellipsis in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(box.EllipsisList))
                    ellipsis = ellipsis with { Rect = ellipsis.Rect with { Y = ellipsis.Rect.Y + dy } };
            }
            if (box.FirstBaseline >= 0)
                box.FirstBaseline += dy;
            if (box.LastBaseline >= 0)
                box.LastBaseline += dy;
            box.Memo.Last.Pass = box.Memo.Sizing.Pass = 0;

            static void MoveInline(LayoutBox item, int dy)
            {
                if (item.Kind == BoxKind.Text)
                {
                    foreach (ref TextFragment fragment in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(item.FragmentList))
                        fragment = fragment with { Rect = fragment.Rect with { Y = fragment.Rect.Y + dy } };
                    return;
                }
                if (item.Kind != BoxKind.Inline)
                {
                    item.Y += dy;
                    return;
                }
                foreach (ref LayoutRect piece in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(item.PieceList))
                    piece = piece with { Y = piece.Y + dy };
                foreach (LayoutBox child in item.Children)
                {
                    if (PositionedLayout.IsOutOfFlow(child))
                        child.StaticY += dy;
                    else
                        MoveInline(child, dy);
                }
            }
        }

        /// <summary>
        /// Lays out the content of a box whose width is set, and sets its height: <paramref name="forcedHeight"/> (a border-box
        /// height) when not -1, else its own or its content's.
        /// </summary>
        /// <param name="sizing">
        /// Only the box's height and baselines are read before it is laid out again in the same parent's layout: an earlier
        /// sizing layout's results may stand in, the subtree left as another layout left it (<see cref="LayoutMemo"/>).
        /// </param>
        public void LayoutAtContentWidth(LayoutBox box, int content, int containingWidth, int containingHeight, int forcedHeight, bool sizing = false)
        {
            box.CollapsedTop = default(CollapsedMargin).With(box.MarginTop);
            box.CollapsedBottom = default(CollapsedMargin).With(box.MarginBottom);
            LayoutContentAndHeight(box, content, containingHeight, forcedHeight, sizing);
            if (box.Kind == BoxKind.Block && box.Children.Count == 0 && Resolve(box.Style.Height, containingHeight) == null)
                box.CollapsesThrough = box.Height == 0 && !EstablishesContext(box);
            if (box.CollapsesThrough)
                box.CollapsedTop = box.CollapsedBottom = box.CollapsedTop.With(box.CollapsedBottom);
            Relative(box, containingWidth, containingHeight);
        }

        /// <summary>
        /// Lays out the box's content <paramref name="content"/> wide and sets its height: <paramref name="forcedHeight"/> (a
        /// border-box height a flex container imposes) when not -1, else its own height, else its content's, clamped.
        /// </summary>
        private void LayoutContentAndHeight(LayoutBox box, int content, int containingHeight, int forcedHeight, bool sizing)
        {
            ComputedStyle style = box.Style;
            int vertical = box.BorderTop + box.PaddingTop + box.PaddingBottom + box.BorderBottom;
            int definite = forcedHeight >= 0 ? Math.Max(0, forcedHeight - vertical) : DefiniteHeight(box, containingHeight);
            int contentHeight = LayoutContent(box, content, definite, sizing);
            if (box.Control == ControlKind.TextArea)
                contentHeight = ControlRows(box);
            else if (box.Control is ControlKind.Checkbox or ControlKind.Radio)
                contentHeight = ToggleSize(box, vertical);
            box.ContentBlockSize = contentHeight;
            if (box.Grid != null)
            {
                // A table sizes its grid by its height itself, and its captions add to it (TableLayout.Layout).
                box.Height = forcedHeight >= 0 ? forcedHeight : contentHeight + vertical;
                return;
            }
            bool sized = forcedHeight >= 0;
            if (sized)
                box.Height = forcedHeight;
            else
            {
                int? height = box.Element != null ? Resolve(style.Height, containingHeight) : null;
                sized = height != null;
                if (height != null && BorderBox(style))
                    height = Math.Max(0, height.Value - vertical);
                if (height == null && box.Element != null && RatioOf(style) is { } ratio)
                {
                    // aspect-ratio (CSS Sizing 4 §5.1): the height from the width, on the box-sizing box; content that is
                    // taller still grows the box unless it clips its overflow (the automatic minimum, §5.2).
                    int horizontal = box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight;
                    int fromRatio = BorderBox(style) ? Math.Max(0, (int)MathF.Round((content + horizontal) / ratio) - vertical) : (int)MathF.Round(content / ratio);
                    height = ScrollContainer(box, style.OverflowY) ? fromRatio : Math.Max(fromRatio, contentHeight);
                }
                box.Height = ClampHeight(box, height ?? contentHeight, containingHeight, vertical) + vertical;
            }
            int free = box.Height - vertical - contentHeight;
            if (free > 0 && CentresContent(box, sized))
                MoveContent(box, free / 2);
        }

        /// <summary>
        /// A button whose display is not flex (or grid, or a table) lays its content out in an anonymous box centred
        /// vertically in it (HTML §15.5.3, button layout), so a height, min-height or stretch beyond its content centres it;
        /// content taller stays at the top, as Chromium centres it safely (<c>55-control-heights.html</c>). A single-line
        /// text field centres its line the same way, as Chromium centres its inner editor, but only in a height it was
        /// <paramref name="sized"/> to (a height, a flex item's or grid item's stretch): a min-height leaves its line at the
        /// top, as in Chromium (<c>78-text-field-centring.html</c>).
        /// </summary>
        private static bool CentresContent(LayoutBox box, bool sized)
            => box.Element is { } element
                && (element.Tag == KnownAtoms.Button || box.Control == ControlKind.InputButton || box.Control == ControlKind.TextField && sized)
                && !box.Replaced && box.Grid == null && !box.Style.IsFlexContainer;

        private enum ContentKind : byte
        {
            Replaced,
            Table,
            Flex,
            Grid,
            Inline,
            Blocks,
        }

        /// <summary>
        /// Lays out the box's content <paramref name="content"/> wide, with a definite height <paramref name="definite"/> (or
        /// -1), and returns its height; children's margins that collapse through the box's edges join its own.
        /// </summary>
        /// <remarks>
        /// Memoised (<see cref="LayoutMemo"/>): the same constraints again in a pass, as a flex item's stretch or a measured
        /// column item's layout repeats, leave the subtree as it is and put back what the last layout left on the box; a
        /// <paramref name="sizing"/> layout also takes the last sizing layout's, as a nested flex item's in its parent's
        /// repeated layouts.
        /// </remarks>
        private int LayoutContent(LayoutBox box, int content, int definite, bool sizing)
        {
            ContentKind kind = box.Replaced ? ContentKind.Replaced
                : box.Grid != null ? ContentKind.Table
                : box.Element != null && box.Style.IsFlexContainer ? ContentKind.Flex
                : box.Element != null && box.Style.IsGridContainer ? ContentKind.Grid
                : box.Kind == BoxKind.InlineContainer || box.InlineContent ? ContentKind.Inline
                : ContentKind.Blocks;
            // The height as the content sees it: a replaced box sees none; blocks and inline content only if one of them, or
            // the box's min-height, resolves against it.
            int seen = kind is ContentKind.Flex or ContentKind.Grid or ContentKind.Table || (kind == ContentKind.Blocks && BlocksSeeHeight(box)) || (kind == ContentKind.Inline && AtomsSeeHeight(box)) ? definite : -1;
            int bottomEdge = box.PaddingBottom + box.BorderBottom;
            ref LayoutMemo memo = ref box.Memo;
            // Floats beside the box, or placed by it in a context it shares, make its layout depend on more than its constraints.
            bool memoise = engine.UseMemoisation && !(box.FloatsInside || (engine.Floats is { Count: > 0 } && !EstablishesContext(box)));
            if (memoise)
            {
                int pass = engine.Pass;
                if (memo.Last.Matches(pass, content, seen, box.ContentLeft, box.ContentTop, bottomEdge))
                    return Restore(box, in memo.Last, kind);
                if (sizing && memo.Sizing.Matches(pass, content, seen, box.ContentLeft, box.ContentTop, bottomEdge))
                    return Restore(box, in memo.Sizing, kind);
            }
            engine.Counters.LaidOut(box);
            box.FirstBaseline = box.LastBaseline = -1;
            CollapsedMargin top = default, bottom = default;
            int height = kind switch
            {
                ContentKind.Replaced => ReplacedHeight(box, content),
                ContentKind.Table => engine.Table.Layout(box, content, definite),
                ContentKind.Flex => engine.Flex.Layout(box, content, definite),
                ContentKind.Grid => engine.GridItems.Layout(box, content, definite),
                ContentKind.Inline => engine.Inline.Layout(box, content, seen),
                _ => LayoutChildren(box, content, definite, out top, out bottom),
            };
            if (kind == ContentKind.Blocks)
                CollapseThrough(box, top, bottom, box.CollapsesThrough);
            if (memoise)
            {
                memo.Last = new ContentLayout
                {
                    Pass = engine.Pass, Width = content, Definite = seen, Left = box.ContentLeft, Top = box.ContentTop, BottomEdge = bottomEdge,
                    Height = height, FirstBaseline = box.FirstBaseline, LastBaseline = box.LastBaseline,
                    ThroughTop = top, ThroughBottom = bottom, CollapsesThrough = box.CollapsesThrough,
                };
                if (sizing)
                    memo.Sizing = memo.Last;
            }
            return height;
        }

        private static int Restore(LayoutBox box, in ContentLayout layout, ContentKind kind)
        {
            if (kind == ContentKind.Blocks)
                CollapseThrough(box, layout.ThroughTop, layout.ThroughBottom, layout.CollapsesThrough);
            box.FirstBaseline = layout.FirstBaseline;
            box.LastBaseline = layout.LastBaseline;
            return layout.Height;
        }

        private static void CollapseThrough(LayoutBox box, CollapsedMargin top, CollapsedMargin bottom, bool collapsesThrough)
        {
            box.CollapsedTop = default(CollapsedMargin).With(box.MarginTop).With(top);
            box.CollapsedBottom = default(CollapsedMargin).With(box.MarginBottom).With(bottom);
            box.CollapsesThrough = collapsesThrough;
        }

        /// <summary>Whether laying out the box's block children depends on its definite height: their percentage heights or offsets, or its percentage min-height.</summary>
        private static bool BlocksSeeHeight(LayoutBox box)
        {
            if (box.Element != null && OfBasis(box.Style.MinHeight))
                return true;
            foreach (LayoutBox child in box.Children)
            {
                if (child.Element == null)
                    continue;
                ComputedStyle style = child.Style;
                if (HeightsOfBasis(style) || (style.Position.Keyword == CssKeywords.Relative && (OfBasis(style.Top) || OfBasis(style.Bottom))))
                    return true;
            }
            return false;
        }

        /// <summary>Whether an atomic inline in the box's lines, inside inline boxes too, has a percentage height, min-height or max-height.</summary>
        private static bool AtomsSeeHeight(LayoutBox box)
        {
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind == BoxKind.Inline ? AtomsSeeHeight(child)
                    : child.Kind != BoxKind.Text && child.Element != null && !PositionedLayout.IsOutOfFlow(child) && HeightsOfBasis(child.Style))
                    return true;
            }
            return false;
        }

        private static bool HeightsOfBasis(ComputedStyle style) => OfBasis(style.Height) || OfBasis(style.MinHeight) || OfBasis(style.MaxHeight);

        private static bool OfBasis(CompactValue value) => value.Kind is CssValueKind.Percentage or CssValueKind.Sum;

        /// <summary>The box's aspect-ratio as width over height; null for auto.</summary>
        public static float? RatioOf(ComputedStyle style)
        {
            if (style.AspectRatio.Data is not ValueList { Items: var items } || items.Length < 2)
                return null;
            float width = items[^2].Number, height = items[^1].Number;
            return width > 0 && height > 0 ? width / height : null;
        }

        /// <summary>
        /// Lays out a flex item at the border-box width the flex algorithm gave it (and height, or -1 to take its content's),
        /// in a container <paramref name="containingWidth"/> wide for its percentages.
        /// </summary>
        /// <param name="sizing">As <see cref="LayoutAtContentWidth"/>'s.</param>
        public void LayoutAt(LayoutBox box, int width, int height, int containingWidth, int containingHeight, bool sizing = false)
        {
            if (box.Element != null)
                BoxModel(box, containingWidth);
            box.Width = width;
            int content = Math.Max(0, width - box.BorderLeft - box.PaddingLeft - box.PaddingRight - box.BorderRight);
            LayoutAtContentWidth(box, content, containingWidth, containingHeight, height, sizing);
        }

        /// <summary>
        /// A text control's width when its own is auto: its <c>size</c> (a field) or <c>cols</c> (a text area) columns of
        /// "0", 20 by default. HTML sizes them by the font's average character width; <c>ch</c> is close and the engine's own.
        /// </summary>
        private int ControlWidth(LayoutBox box)
        {
            if (box.Control == ControlKind.Select)
            {
                // As wide as its widest option's label, whichever is shown: Chromium's menu list measures labels unkerned, in whole pixels.
                int widest = 0;
                foreach (Element option in FormControl.Of(box.Element).Options())
                    widest = Math.Max(widest, engine.Inline.TextWidth(box.Style, FormControl.LabelOf(option), kerning: false));
                return LayoutUnits.FromPixels((widest + LayoutUnits.PerPixel - 1) / LayoutUnits.PerPixel);
            }
            int columns = Number(box.Element, box.Control == ControlKind.TextArea ? KnownAtoms.Cols : KnownAtoms.Size, 20);
            return LayoutUnits.FromPixels(columns * engine.Inline.ZeroAdvance(box.Style));
        }

        /// <summary>
        /// A checkbox's or radio button's content size, either axis, when its own is auto: Chromium's themed control, 13px
        /// on its border box, for <c>appearance: auto</c>; none for any other appearance, which leaves its edges alone.
        /// </summary>
        /// <remarks>
        /// An intrinsic size, not the user-agent sheet's width and height, so a flex container stretches it as Chromium does,
        /// and paint centres the control in it (<c>56-stretched-controls.html</c>).
        /// </remarks>
        private int ToggleSize(LayoutBox box, int edges)
            => box.Style.Appearance.Keyword == CssKeywords.Auto ? Math.Max(0, LayoutUnits.FromPixels(ToggleCssPixels * engine.DeviceScale) - edges) : 0;

        private const int ToggleCssPixels = 13;

        /// <summary>A text area's content height: its <c>rows</c> (2 by default) lines; what it holds beyond them scrolls.</summary>
        private int ControlRows(LayoutBox box) => Number(box.Element, KnownAtoms.Rows, 2) * engine.Inline.LineHeight(box.Style);

        private static int Number(Element element, int name, int fallback)
            => int.TryParse(element.GetAttribute(name), out int value) && value > 0 ? value : fallback;

        /// <summary>
        /// A replaced box's content width when CSS leaves it auto (CSS 2.1 §10.3.2): its width attribute, else its height
        /// (CSS's, else the attribute) times the image's ratio, else the image's width.
        /// </summary>
        private static int ReplacedWidth(LayoutBox box, int containingHeight)
        {
            if (box.HintWidth >= 0)
                return box.HintWidth;
            int? height = Resolve(box.Style.Height, containingHeight);
            if (height != null && BorderBox(box.Style))
                height = Math.Max(0, height.Value - box.BorderTop - box.PaddingTop - box.PaddingBottom - box.BorderBottom);
            height ??= box.HintHeight >= 0 ? box.HintHeight : null;
            if (height != null && box.IntrinsicWidth > 0 && box.IntrinsicHeight > 0)
                return (int)((long)height.Value * box.IntrinsicWidth / box.IntrinsicHeight);
            return box.IntrinsicWidth;
        }

        /// <summary>Its content height when CSS leaves it auto (§10.6.2): the height attribute, else its width over the image's ratio, else the image's height.</summary>
        private static int ReplacedHeight(LayoutBox box, int contentWidth)
        {
            if (box.HintHeight >= 0)
                return box.HintHeight;
            if (box.IntrinsicWidth > 0 && box.IntrinsicHeight > 0)
                return (int)((long)contentWidth * box.IntrinsicHeight / box.IntrinsicWidth);
            return box.IntrinsicHeight;
        }

        private int DefiniteHeight(LayoutBox box, int containingHeight)
        {
            if (box.Element == null)
                return -1;
            int? height = Resolve(box.Style.Height, containingHeight);
            if (height == null)
                return box.Parent == null ? containingHeight : -1;          // the root fills the viewport's height as its percentages' basis
            return BorderBox(box.Style) ? Math.Max(0, height.Value - box.BorderTop - box.PaddingTop - box.PaddingBottom - box.BorderBottom) : height.Value;
        }

        /// <summary>
        /// Clamps a content width by min-width and max-width. An intrinsic keyword there is the content's size, whatever
        /// box-sizing says; fit-content fits <paramref name="available"/>, the content width the box could take (-1: unknown).
        /// </summary>
        public int ClampWidth(LayoutBox box, int content, int containingWidth, int horizontal, int available = -1)
        {
            if (box.Element == null)
                return content;
            ComputedStyle style = box.Style;
            bool borderBox = BorderBox(style);
            int? max = Resolve(style.MaxWidth, containingWidth);
            if (max != null)
                content = Math.Min(content, borderBox ? max.Value - horizontal : max.Value);
            else if (IsIntrinsic(style.MaxWidth))
                content = Math.Min(content, IntrinsicWidth(box, style.MaxWidth, available));
            int? min = Resolve(style.MinWidth, containingWidth);
            if (min != null)
                content = Math.Max(content, borderBox ? min.Value - horizontal : min.Value);
            else if (IsIntrinsic(style.MinWidth))
                content = Math.Max(content, IntrinsicWidth(box, style.MinWidth, available));
            return Math.Max(0, content);
        }

        /// <summary>Whether a size is one of the intrinsic sizing keywords: min-content, max-content, fit-content (CSS Sizing 3 §3.1).</summary>
        public static bool IsIntrinsic(CompactValue size)
            => size.Kind == CssValueKind.Keyword && size.Keyword is CssKeywords.MinContent or CssKeywords.MaxContent or CssKeywords.FitContent;

        /// <summary>
        /// Whether a height leaves the box its automatic height: auto, or an intrinsic keyword, which in the block axis is
        /// the automatic size (CSS Sizing 3 §3.1).
        /// </summary>
        public static bool AutoHeight(CompactValue height) => height.IsKeyword(CssKeywords.Auto) || IsIntrinsic(height);

        /// <summary>
        /// The content width an intrinsic keyword gives the box (CSS Sizing 3 §3.1): its min-content or max-content width,
        /// or fit-content, <paramref name="available"/> clamped between the two (max-content when it is negative, unknown).
        /// </summary>
        public int IntrinsicWidth(LayoutBox box, CompactValue keyword, int available)
        {
            (int min, int max) = IntrinsicContentWidths(box);
            return keyword.Keyword switch
            {
                CssKeywords.MinContent => min,
                CssKeywords.MaxContent => max,
                _ => available < 0 ? max : Math.Min(Math.Max(min, available), max),
            };
        }

        public static int ClampHeight(LayoutBox box, int content, int containingHeight, int vertical)
        {
            if (box.Element == null)
                return content;
            int? max = Resolve(box.Style.MaxHeight, containingHeight);
            int? min = Resolve(box.Style.MinHeight, containingHeight);
            bool borderBox = BorderBox(box.Style);
            if (max != null)
                content = Math.Min(content, borderBox ? max.Value - vertical : max.Value);
            if (min != null)
                content = Math.Max(content, borderBox ? min.Value - vertical : min.Value);
            return Math.Max(0, content);
        }

        /// <summary>
        /// Stacks the in-flow children: a child's top margin collapses with the bottom margin before it, and into this box's
        /// own top (bottom) margin when nothing (border, padding, a formatting context) separates them: those children's are
        /// <paramref name="throughTop"/> and <paramref name="throughBottom"/>. Returns the content height.
        /// </summary>
        private int LayoutChildren(LayoutBox box, int contentWidth, int contentHeight, out CollapsedMargin throughTop, out CollapsedMargin throughBottom)
        {
            bool context = EstablishesContext(box);
            bool topAdjoins = !context && box.BorderTop == 0 && box.PaddingTop == 0;
            bool heightAuto = box.Element == null || AutoHeight(box.Style.Height);
            bool bottomAdjoins = !context && box.BorderBottom == 0 && box.PaddingBottom == 0 && heightAuto;
            throughTop = throughBottom = default;

            // The float context (Web-Pages-Plan.md WE13): a formatting-context root starts its own, in its own coordinates;
            // any other box shares its parent's, placed at the origin the parent gave it.
            FloatContext outer = engine.Floats;
            int outerX = engine.FloatX, outerY = engine.FloatY;
            FloatContext floats = context ? (box.FloatsInside ? engine.RentFloats() : null) : outer ?? (box.FloatsInside ? engine.RentFloats() : null);
            bool owns = floats != null && floats != outer;
            int originX = context ? 0 : outerX, originY = context ? 0 : outerY;
            int left = originX + box.ContentLeft, right = left + contentWidth;

            int y = box.ContentTop;
            var pending = default(CollapsedMargin);
            bool first = true;
            foreach (LayoutBox child in box.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                {
                    // Its static position: where the next in-flow box's border edge would start.
                    child.StaticX = box.ContentLeft;
                    child.StaticY = y + (first && topAdjoins ? 0 : pending.Value);
                    engine.Positioned.Defer(child);
                    continue;
                }
                if (floats != null && FloatContext.IsFloat(child))
                {
                    PlaceFloat(child, floats, contentWidth, contentHeight, originY + y + (first && topAdjoins ? 0 : pending.Value), left, right, originX, originY);
                    continue;
                }
                int hypothetical = y + (first && topAdjoins ? 0 : pending.With(EstimatedMarginTop(child, contentWidth)).Value);
                int clearance = floats != null && FloatContext.ClearOf(child) != CssKeywords.None ? floats.ClearY(FloatContext.ClearOf(child)) - originY : int.MinValue;
                bool cleared = clearance > hypothetical;
                int placedY = cleared ? clearance : hypothetical;
                int floatsBefore = floats?.Count ?? 0;
                bool besideFloats = floats != null && floats.Count > 0 && (EstablishesContext(child) || child.Replaced);
                if (besideFloats)
                    placedY = LayoutBesideFloats(child, floats, contentWidth, contentHeight, placedY, left, right, originX, originY);
                else
                {
                    (engine.Floats, engine.FloatX, engine.FloatY) = (floats, left + EstimatedMarginLeft(child, contentWidth), originY + placedY);
                    Layout(child, contentWidth, contentHeight);
                    child.X = box.ContentLeft + child.MarginLeft;
                }
                if (cleared)
                {
                    // Clearance (§9.5.2): the border edge goes below the floats, and no margin collapses across it.
                    child.Y = besideFloats ? placedY : clearance;
                    InheritBaselines(box, child);
                    y = child.Y + child.Height;
                    pending = child.CollapsedBottom;
                    first = false;
                }
                else if (child.CollapsesThrough)
                {
                    pending = pending.With(child.CollapsedTop);
                    child.Y = y + pending.Value;
                    if (first && topAdjoins)
                        child.Y = y;
                }
                else
                {
                    CollapsedMargin before = pending.With(child.CollapsedTop);
                    if (first && topAdjoins)
                    {
                        throughTop = before;
                        child.Y = y;
                    }
                    else
                        child.Y = y + before.Value;
                    if (besideFloats)
                        child.Y = Math.Max(child.Y, placedY);
                    InheritBaselines(box, child);
                    y = child.Y + child.Height;
                    pending = child.CollapsedBottom;
                    first = false;
                }
                // Floats the child placed at its estimated place move with it to where margin collapsing put it.
                if (floats != null && !besideFloats)
                    floats.Shift(floatsBefore, originX + child.X - (left + EstimatedMarginLeft(child, contentWidth)), child.Y - placedY);
            }
            (engine.Floats, engine.FloatX, engine.FloatY) = (outer, outerX, outerY);
            // A formatting-context root's auto height holds its floats (§10.6.7).
            int floatsBottom = owns && heightAuto ? floats.Bottom - box.ContentTop : 0;
            if (owns)
                engine.ReturnFloats();
            if (first)
            {
                // Nothing but boxes margins collapse through: their margins join this box's own, top and bottom.
                if (topAdjoins)
                    throughTop = pending;
                box.CollapsesThrough = topAdjoins && bottomAdjoins && box.Element != null && floatsBottom <= 0
                                       && Resolve(box.Style.MinHeight, contentHeight).GetValueOrDefault() == 0;
                return Math.Max(0, floatsBottom);
            }
            if (bottomAdjoins)
            {
                throughBottom = pending;
                return Math.Max(y - box.ContentTop, floatsBottom);
            }
            return Math.Max(y + pending.Value - box.ContentTop, floatsBottom);
        }

        /// <summary>A child's top margin before its layout resolves it: where its floats are placed until its own place is known.</summary>
        private static int EstimatedMarginTop(LayoutBox child, int containingWidth)
            => child.Element != null ? Resolve(child.Style.MarginTop, containingWidth) ?? 0 : 0;

        private static int EstimatedMarginLeft(LayoutBox child, int containingWidth)
            => child.Element != null ? Resolve(child.Style.MarginLeft, containingWidth) ?? 0 : 0;

        /// <summary>
        /// A float (§9.5.1): laid out shrink-to-fit in its own formatting context, cleared as it asks, then placed in
        /// <paramref name="floats"/> no higher than <paramref name="top"/>, within the containing block [left, right).
        /// </summary>
        private void PlaceFloat(LayoutBox child, FloatContext floats, int contentWidth, int contentHeight, int top, int left, int right, int originX, int originY)
        {
            engine.Floats = null;
            Layout(child, contentWidth, contentHeight, shrinkToFit: true);
            engine.Floats = floats;
            if (FloatContext.ClearOf(child) != CssKeywords.None)
                top = Math.Max(top, floats.ClearY(FloatContext.ClearOf(child)));
            int width = child.MarginLeft + child.Width + child.MarginRight, height = child.MarginTop + child.Height + child.MarginBottom;
            (int x, int y) = floats.Place(child.Style.Float.Keyword == CssKeywords.Left, Math.Max(0, width), Math.Max(0, height), top, left, right);
            child.X = x - originX + child.MarginLeft;
            child.Y = y - originY + child.MarginTop;
        }

        /// <summary>
        /// A formatting-context root (or a replaced box) beside floats (§9.5): its border box may not overlap them, so it is
        /// laid out in the space they leave at its place, moved down past them where it does not fit; returns its top.
        /// </summary>
        private int LayoutBesideFloats(LayoutBox child, FloatContext floats, int contentWidth, int contentHeight, int top, int left, int right, int originX, int originY)
        {
            engine.Floats = null;
            while (true)
            {
                (int l, int r, bool beside) = floats.Band(originY + top, 1, left, right);
                if (child.Element != null)
                    BoxModel(child, contentWidth);
                int content = UsedWidth(child, contentWidth, r - l, contentHeight, shrinkToFit: false, autoMargins: true);
                int marginBox = child.MarginLeft + child.Width + child.MarginRight;
                int next = floats.NextBottom(originY + top);
                if (beside && marginBox > r - l && next != int.MaxValue)
                {
                    top = next - originY;
                    continue;
                }
                LayoutAtContentWidth(child, content, contentWidth, contentHeight, forcedHeight: -1);
                child.X = l - originX + child.MarginLeft;
                engine.Floats = floats;
                return top;
            }
        }

        /// <summary>A block container's first baseline is its first in-flow child's that has one, its last the last such child's.</summary>
        private static void InheritBaselines(LayoutBox box, LayoutBox child)
        {
            if (box.FirstBaseline < 0 && child.FirstBaseline >= 0)
                box.FirstBaseline = child.Y + child.FirstBaseline;
            int last = LastBaselineOf(child);
            if (last >= 0)
                box.LastBaseline = child.Y + last;
        }

        /// <summary>
        /// The box's last baseline, from its border-box top, or -1: a block container that is a scroll container (overflow
        /// neither visible nor clip) has its bottom margin edge as its last baseline, whether inline-block or block-level
        /// (CSS 2.1 §10.8.1; Chromium's <c>UseLogicalBottomMarginEdgeForInlineBlockBaseline</c>). Flex containers and the
        /// text controls keep theirs.
        /// </summary>
        public static int LastBaselineOf(LayoutBox box)
        {
            bool scrolls = !box.Replaced && ScrollContainer(box, box.Style.OverflowX) && !box.Style.MakesItems
                           && box.Control is not (ControlKind.TextField or ControlKind.Select);
            return scrolls ? box.Height + box.MarginBottom : box.LastBaseline;
        }

        /// <summary>
        /// The content's min-content and max-content widths (CSS Sizing 3 §5): of inline content, the widest unbreakable
        /// piece and the widest line unwrapped; of blocks, the widest child with its own edges (or its fixed width).
        /// </summary>
        /// <remarks>Measured once a pass (<see cref="LayoutMemo"/>): the widths depend on the subtree's styles alone.</remarks>
        public (int Min, int Max) IntrinsicContentWidths(LayoutBox box)
        {
            bool memoise = engine.UseMemoisation;
            if (memoise && box.Memo.MeasuredPass == engine.Pass)
                return (box.Memo.MinContent, box.Memo.MaxContent);
            (int min, int max) = MeasureContent(box);
            if (memoise)
                (box.Memo.MeasuredPass, box.Memo.MinContent, box.Memo.MaxContent) = (engine.Pass, min, max);
            return (min, max);
        }

        private (int Min, int Max) MeasureContent(LayoutBox box)
        {
            engine.Counters.Measured(box);
            if (box.Control is ControlKind.TextField or ControlKind.TextArea or ControlKind.Select)
            {
                int width = ControlWidth(box);
                return (width, width);
            }
            if (box.Control is ControlKind.Checkbox or ControlKind.Radio)
            {
                int size = ToggleSize(box, box.BorderLeft + box.PaddingLeft + box.PaddingRight + box.BorderRight);
                return (size, size);
            }
            if (box.Replaced)
            {
                int width = ReplacedWidth(box, -1);
                return (width, width);
            }
            if (box.Grid != null)
                return engine.Table.IntrinsicWidths(box);
            if (box.Element != null && box.Style.IsFlexContainer)
                return engine.Flex.IntrinsicWidths(box);
            if (box.Element != null && box.Style.IsGridContainer)
                return engine.GridItems.IntrinsicWidths(box);
            if (box.Kind == BoxKind.InlineContainer || box.InlineContent)
                return engine.Inline.IntrinsicWidths(box);
            int min = 0, max = 0;
            foreach (LayoutBox child in box.Children)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                    continue;
                (int childMin, int childMax) = OuterIntrinsicWidths(child);
                min = Math.Max(min, childMin);
                max = Math.Max(max, childMax);
            }
            return (min, max);
        }

        /// <summary>
        /// A box's min-content and max-content contributions (CSS Sizing 3 §5.2): its intrinsic widths, or its fixed width,
        /// clamped by min-width and max-width, with its margins, borders and padding (percentages of an unknown width count as 0).
        /// </summary>
        /// <remarks>Writes nothing into the box: a measurement is memoised, and its margins and padding are layout's.</remarks>
        public (int Min, int Max) OuterIntrinsicWidths(LayoutBox box)
        {
            int horizontal = 0, edges = 0;
            if (box.Element != null)
            {
                ComputedStyle style = box.Style;
                horizontal = (Resolve(style.PaddingLeft, 0) ?? 0) + (Resolve(style.PaddingRight, 0) ?? 0)
                             + LayoutUnits.FromPixels(style.BorderLeftWidth.Number) + LayoutUnits.FromPixels(style.BorderRightWidth.Number);
                if (box.Grid is { Collapsed: true } grid)
                    horizontal = grid.BorderLeft + grid.BorderRight;
                edges = (Resolve(style.MarginLeft, 0) ?? 0) + horizontal + (Resolve(style.MarginRight, 0) ?? 0);
            }
            int? fixedWidth = box.Element != null ? Resolve(box.Style.Width, -1) : null;
            int min, max;
            if (fixedWidth != null)
                min = max = BorderBox(box.Style) ? fixedWidth.Value - horizontal : fixedWidth.Value;
            else
            {
                (min, max) = IntrinsicContentWidths(box);
                if (box.Element != null && box.Style.Width.IsKeyword(CssKeywords.MinContent))
                    max = min;
                else if (box.Element != null && box.Style.Width.IsKeyword(CssKeywords.MaxContent))
                    min = max;
            }
            return (ClampWidth(box, min, -1, horizontal) + edges, ClampWidth(box, max, -1, horizontal) + edges);
        }

        /// <summary>Relative positioning (CSS 2.1 §9.4.3): an offset from where flow placed the box; left wins over right, top over bottom.</summary>
        public static void Relative(LayoutBox box, int containingWidth, int containingHeight)
        {
            if (box.Element == null || box.Style.Position.Keyword != CssKeywords.Relative)
                return;
            ComputedStyle style = box.Style;
            int? left = Resolve(style.Left, containingWidth), right = Resolve(style.Right, containingWidth);
            int? top = Resolve(style.Top, containingHeight), bottom = Resolve(style.Bottom, containingHeight);
            box.RelativeX = left ?? (right != null ? -right.Value : 0);
            box.RelativeY = top ?? (bottom != null ? -bottom.Value : 0);
        }
    }
}
