using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Builds the box tree from a styled document (CSS 2.1 §9.2, UI-Engine-Plan.md §4.7): display decides each element's
    /// box, none makes nothing; a block container holds blocks or inline content, never both, so mixed children have
    /// their inline runs wrapped in anonymous blocks, and an anonymous block of collapsible white space alone is dropped.
    /// </summary>
    internal sealed class BoxTreeBuilder(LayoutCounters counters)
    {
        private ImageStore _images;

        /// <summary>The floats of the inline box just built, for its parent's list (<see cref="ArrangeFlow"/>).</summary>
        private readonly List<LayoutBox> _hoisted = new List<LayoutBox>();

        /// <summary>The device pixel ratio images' natural sizes and size attributes, in CSS px, are zoomed by (<see cref="LayoutEngine.DeviceScale"/>).</summary>
        public float DeviceScale { get; set; } = 1;

        /// <summary>The text port an inline svg's scene shapes its <c>text</c> elements with (SVG-Plan.md SV6).</summary>
        public ITextPort Text { get; set; }

        // Scratch kept across passes: an element's child boxes, one list per depth (its children's are built meanwhile), and
        // a run of inline-level boxes, which Arrange fills and empties without building anything.
        private readonly List<List<LayoutBox>> _children = new List<List<LayoutBox>>();
        private int _depth;
        private readonly List<LayoutBox> _run = new List<LayoutBox>();

        // Every box made so far, rented again in the order a build asks for them (Performance-Plan.md P5): a tree of the
        // previous one's shape gets each box back in the same place, so its lists' capacity fits and nothing is allocated.
        // Poisoning rents from the other generation, so the tree just released stays poisoned until the next build.
        private List<LayoutBox> _pool = new List<LayoutBox>();
        private List<LayoutBox> _otherGeneration = new List<LayoutBox>();
        private int _rented;

        /// <summary>The pool's first boxes, which may still describe an element: those an earlier build rented.</summary>
        private int _described;

        /// <summary>Builds the tree of <paramref name="root"/>, recycling the boxes of the tree built before, which becomes invalid.</summary>
        /// <param name="poison">Poison the previous tree's boxes rather than rent them straight away (<see cref="LayoutEngine.PoisonRecycledBoxes"/>).</param>
        public LayoutBox Build(Element root, ImageStore images, bool poison)
        {
            _images = images;
            _depth = 0;
            _hoisted.Clear();
            if (poison)
            {
                for (int i = 0; i < _rented; i++)
                    _pool[i].Poison();
                (_pool, _otherGeneration) = (_otherGeneration, _pool);
                _described = _pool.Count;
            }
            _rented = 0;
            _gridsRented = 0;
            LayoutBox box = Rent(BoxKind.Block, root, root.Style);
            box.TablePart = PartOf(root.Style.Display.Keyword);
            counters.Adopted();
            AddChildren(box, root, 1);
            PropagateOverflow(box);
            // A tree that shrank to a quarter gives back what it no longer needs, keeping twice its size for one that grows again.
            if (_pool.Count > 4 * _rented + 256)
                _pool.RemoveRange(2 * _rented + 256, _pool.Count - (2 * _rented + 256));
            // The boxes kept but not rented: through their elements a subtree removed from the document would stay alive.
            for (int i = _rented; i < Math.Min(_described, _pool.Count); i++)
                _pool[i].Reset(BoxKind.Block, null, null, null);
            _described = _rented;
            // The lists too: a trimmed box is reset no more, and a depth not reached again would hold it.
            foreach (List<LayoutBox> children in _children)
                children.Clear();
            for (int i = _gridsRented; i < _grids.Count; i++)
                _grids[i].Release();
            return box;
        }

        /// <summary>
        /// CSS Overflow 3 §3.3: the root's overflow, or when it is visible on both axes an HTML root's first <c>body</c>
        /// child's, is the viewport's (which always scrolls here), and the box it came from has visible overflow: a page
        /// giving <c>body</c> <c>overflow-y: scroll</c> scrolls the viewport, not a body as tall as its in-flow content.
        /// </summary>
        private static void PropagateOverflow(LayoutBox root)
        {
            ComputedStyle style = root.Style;
            if (style.OverflowX.Keyword != CssKeywords.Visible || style.OverflowY.Keyword != CssKeywords.Visible)
            {
                root.OverflowToViewport = true;
                return;
            }
            if (root.Element is not { Tag: KnownAtoms.Html, Namespace: ElementNamespace.Html })
                return;
            foreach (LayoutBox child in root.Children)
            {
                if (child.Element is { Tag: KnownAtoms.Body, Namespace: ElementNamespace.Html } body && body.Parent == root.Element
                    && child.Generated == PseudoElement.None)
                {
                    child.OverflowToViewport = child.Style.OverflowX.Keyword != CssKeywords.Visible || child.Style.OverflowY.Keyword != CssKeywords.Visible;
                    return;
                }
            }
        }

        // Tables' structures, rented in build order as the boxes are (TableGrid).
        private readonly List<TableGrid> _grids = new List<TableGrid>();
        private int _gridsRented;

        private TableGrid RentGrid()
        {
            if (_gridsRented == _grids.Count)
                _grids.Add(new TableGrid());
            return _grids[_gridsRented++];
        }

        private LayoutBox Rent(BoxKind kind, Element element, ComputedStyle style, TextNode text = null)
        {
            LayoutBox box;
            if (_rented < _pool.Count)
            {
                box = _pool[_rented];
                box.Reset(kind, element, style, text);
            }
            else
            {
                box = new LayoutBox(kind, element, style, text);
                _pool.Add(box);
            }
            _rented++;
            return box;
        }

        private List<LayoutBox> RentChildren()
        {
            if (_depth == _children.Count)
                _children.Add(new List<LayoutBox>());
            List<LayoutBox> children = _children[_depth++];
            children.Clear();
            return children;
        }

        /// <summary>The kind of box a display makes; a flex item is blockified (CSS Display §2.7), an inline element laid out as a block.</summary>
        private static BoxKind KindOf(int display, bool flexItem) => display switch
        {
            CssKeywords.Inline when !flexItem => BoxKind.Inline,
            CssKeywords.InlineBlock or CssKeywords.InlineFlex or CssKeywords.InlineGrid or CssKeywords.InlineTable => BoxKind.InlineBlock,
            _ => BoxKind.Block,
        };

        /// <summary>What a display makes of a box in a table (CSS 2.1 §17.2).</summary>
        private static TablePart PartOf(int display) => display switch
        {
            CssKeywords.Table or CssKeywords.InlineTable => TablePart.Table,
            CssKeywords.TableCaption => TablePart.Caption,
            CssKeywords.TableRowGroup or CssKeywords.TableHeaderGroup or CssKeywords.TableFooterGroup => TablePart.RowGroup,
            CssKeywords.TableRow => TablePart.Row,
            CssKeywords.TableCell => TablePart.Cell,
            CssKeywords.TableColumn => TablePart.Column,
            CssKeywords.TableColumnGroup => TablePart.ColumnGroup,
            _ => TablePart.None,
        };

        /// <param name="ordinal">The element's number in its list, when it is a list item.</param>
        private void AddChildren(LayoutBox box, Element element, int ordinal)
        {
            bool flexContainer = element.Style.MakesItems;
            List<LayoutBox> children = RentChildren();
            if (element.MarkerStyle != null)
                children.Add(Marker(element, ordinal));
            AddContent(children, element, flexContainer);
            Arrange(box, children, flexContainer);
            _depth--;
        }

        /// <summary>
        /// The boxes of <paramref name="element"/>'s content, its pseudo-elements and children, added to
        /// <paramref name="children"/>: the box's own, or its parent's when the element is <c>display: contents</c>.
        /// </summary>
        private void AddContent(List<LayoutBox> children, Element element, bool flexContainer)
        {
            // The list items' numbers, counted as they come rather than by each item walking back over its siblings.
            int listItems = 0, lastOrdinal = 0;
            if (element.BeforeStyle != null)
                children.Add(Generated(element, element.BeforeStyle, PseudoElement.Before, flexContainer));
            // A host's or a slot's flat children (Web-Pages-Plan.md WE7): its shadow root's, or those assigned to it.
            List<Node> flat = null;
            if (element.Document.HasShadowRoots && FlatTree.Redirects(element))
                FlatTree.Children(element, flat = new List<Node>());
            int index = 0;
            for (Node node = flat == null ? element.FirstChild : At(flat, 0); node != null; node = flat == null ? node.NextSibling : At(flat, ++index))
            {
                if (node is TextNode text)
                {
                    if (text.Data.Length > 0)
                        children.Add(Rent(BoxKind.Text, null, element.Style, text));
                    continue;
                }
                if (node is not Element child || child.Style == null)
                    continue;
                int display = child.Style.Display.Keyword;
                if (display == CssKeywords.None)
                    continue;
                ControlKind control = FormControl.KindOf(child);
                if (control == ControlKind.Hidden)
                    continue;
                if (display == CssKeywords.Contents)
                {
                    // Its content takes its place in the parent's box (CSS Display 3 §2.5); a replaced element or a form
                    // control has none to give, and makes no box at all, as Chromium has it.
                    if (child.Tag != KnownAtoms.Img && child.Tag != KnownAtoms.Iframe && !IsCanvas(child) && control == ControlKind.None)
                        AddContent(children, child, flexContainer);
                    continue;
                }
                if (display == CssKeywords.ListItem)
                    lastOrdinal = Ordinal(element, child, listItems++ == 0, lastOrdinal);
                BoxKind kind = KindOf(display, flexContainer);
                LayoutBox childBox = Rent(kind, child, child.Style);
                if (child.Tag == KnownAtoms.Img)
                    Replace(childBox, child);
                else if (child.Namespace == ElementNamespace.Svg)
                    InlineSvg(childBox, child);
                else if (child.Tag == KnownAtoms.Iframe)
                    Frame(childBox, child);
                else if (IsCanvas(child))
                    Canvas(childBox, child);
                else if (control != ControlKind.None)
                    Control(childBox, FormControl.Of(child));
                else
                {
                    childBox.TablePart = PartOf(display);
                    AddChildren(childBox, child, lastOrdinal);
                }
                if (kind == BoxKind.Inline && Any(childBox.Children, IsInFlowBlock))
                    SplitAroundBlocks(children, childBox);
                else
                    children.Add(childBox);
                if (_hoisted.Count > 0)
                {
                    children.AddRange(_hoisted);
                    _hoisted.Clear();
                }
            }
            if (element.AfterStyle != null)
                children.Add(Generated(element, element.AfterStyle, PseudoElement.After, flexContainer));
        }

        private static Node At(List<Node> nodes, int index) => index < nodes.Count ? nodes[index] : null;

        private readonly List<LayoutBox> _split = new List<LayoutBox>();

        /// <summary>
        /// An inline box holding in-flow blocks, broken around them (CSS 2.1 §9.2.1.1): its inline content before, between
        /// and after them stays in inline boxes of the element (the first its own box), and the blocks become siblings of
        /// those, so the parent's flow wraps the inline runs in anonymous blocks and the blocks take the parent's width. An
        /// inline parent of the element is broken the same way when its own children are placed. Each block keeps the inline
        /// it came from (<see cref="LayoutBox.SplitInline"/>), so the inline's rect covers it, as Chromium's does.
        /// </summary>
        private void SplitAroundBlocks(List<LayoutBox> children, LayoutBox inline)
        {
            _split.Clear();
            _split.AddRange(inline.Children);
            inline.ClearChildren();
            inline.FloatsInside = false;
            children.Add(inline);
            LayoutBox part = inline;
            foreach (LayoutBox child in _split)
            {
                if (IsInFlowBlock(child))
                {
                    child.Parent = null;
                    children.Add(child);
                    part = null;
                    LayoutBox owner = child;
                    while (owner.SplitInline != null)
                        owner = owner.SplitInline;
                    if (owner != inline)
                        owner.SplitInline = inline;
                    continue;
                }
                if (part == null)
                {
                    part = Rent(BoxKind.Inline, inline.Element, inline.Style);
                    children.Add(part);
                }
                Adopt(part, child);
            }
            _split.Clear();
        }

        /// <summary>
        /// A box's children in place: an inline box takes them as they are, a flex container as items, and a block container
        /// either blocks or inline content, its inline runs among blocks wrapped in anonymous blocks. An out-of-flow box goes
        /// with the inline content around it, which gives it its static position on a line; where that content makes no line,
        /// it stays a child of the block, positioned from where the next block would start.
        /// </summary>
        private void Arrange(LayoutBox box, List<LayoutBox> children, bool flexContainer)
        {
            switch (box.TablePart)
            {
                case TablePart.Table:
                    ArrangeTable(box, children);
                    return;
                case TablePart.RowGroup:
                    ArrangeParts(box, children, TablePart.Row);
                    return;
                case TablePart.Row:
                    ArrangeParts(box, children, TablePart.Cell);
                    return;
                case TablePart.ColumnGroup or TablePart.Column:
                    // A column group holds columns only; a column holds nothing (CSS 2.1 §17.2.1, rule 1).
                    foreach (LayoutBox child in children)
                    {
                        if (box.TablePart == TablePart.ColumnGroup && child.TablePart == TablePart.Column)
                            Adopt(box, child);
                    }
                    return;
            }
            if (HasLooseParts(children))
            {
                List<LayoutBox> wrapped = WrapLooseParts(box, children);
                ArrangeFlow(box, wrapped, flexContainer);
                _depth--;
                return;
            }
            ArrangeFlow(box, children, flexContainer);
        }

        private void ArrangeFlow(LayoutBox box, List<LayoutBox> children, bool flexContainer)
        {
            if (box.Kind == BoxKind.Inline)
            {
                // A float inside an inline box goes up to the block container around it, after the inline box (Tech-Debt E33).
                foreach (LayoutBox child in children)
                {
                    if (FloatContext.IsFloat(child))
                        _hoisted.Add(child);
                    else
                        Adopt(box, child);
                }
                return;
            }
            if (flexContainer)
            {
                AddFlexItems(box, children);
                return;
            }
            bool hasBlocks = children.Exists(IsInFlowBlock);
            if (!hasBlocks)
            {
                if (!MakesNoLine(CollectionsMarshal.AsSpan(children)))
                {
                    if (box.Kind == BoxKind.Block)
                        box.Kind = BoxKind.InlineContainer;
                    else
                        box.InlineContent = true;
                    Adopt(box, children);
                }
                else
                    AdoptOutOfFlow(box, children);
                return;
            }
            // Blocks among inline content: each run of inline-level boxes goes into an anonymous block container.
            List<LayoutBox> run = _run;
            foreach (LayoutBox child in children)
            {
                if (IsInFlowBlock(child))
                {
                    Flush(box, run);
                    Adopt(box, child);
                }
                else
                    run.Add(child);
            }
            Flush(box, run);
        }

        // ---- tables: anonymous table objects (CSS 2.1 §17.2.1) ----

        /// <summary>A part that only a table, or a part of one, holds properly: anything of a table but a table itself.</summary>
        private static bool IsInternal(LayoutBox box) => box.TablePart is not (TablePart.None or TablePart.Table);

        private static bool HasLooseParts(List<LayoutBox> children)
        {
            foreach (LayoutBox child in children)
            {
                if (IsInternal(child))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The children with each run of table parts outside a table wrapped in an anonymous table (§17.2.1, rule 3), an
        /// inline one in an inline box; white space between two parts goes. The list is rented: the caller gives its depth back.
        /// </summary>
        private List<LayoutBox> WrapLooseParts(LayoutBox box, List<LayoutBox> children)
        {
            List<LayoutBox> wrapped = RentChildren();
            List<LayoutBox> run = RentChildren();
            int spaceFrom = -1;         // white space after the run's last part, held in `wrapped` until a part or other content comes
            foreach (LayoutBox child in children)
            {
                if (IsInternal(child))
                {
                    if (spaceFrom >= 0)
                    {
                        counters.Dropped(wrapped.Count - spaceFrom);
                        wrapped.RemoveRange(spaceFrom, wrapped.Count - spaceFrom);
                        spaceFrom = -1;
                    }
                    run.Add(child);
                    continue;
                }
                if (run.Count > 0 && IsCollapsibleSpace(child))
                {
                    if (spaceFrom < 0)
                        spaceFrom = wrapped.Count;
                    wrapped.Add(child);
                    continue;
                }
                CloseRun(box, run, wrapped, ref spaceFrom);
                wrapped.Add(child);
            }
            CloseRun(box, run, wrapped, ref spaceFrom);
            _depth--;
            return wrapped;
        }

        /// <summary>A run of loose parts as an anonymous table, put before the white space held after it.</summary>
        private void CloseRun(LayoutBox parent, List<LayoutBox> parts, List<LayoutBox> into, ref int spaceFrom)
        {
            if (parts.Count == 0)
                return;
            LayoutBox table = Rent(parent.Kind == BoxKind.Inline ? BoxKind.InlineBlock : BoxKind.Block, null, parent.Style);
            table.TablePart = TablePart.Table;
            ArrangeTable(table, parts);
            parts.Clear();
            if (spaceFrom >= 0)
                into.Insert(spaceFrom, table);
            else
                into.Add(table);
            spaceFrom = -1;
        }

        /// <summary>
        /// A table's children: captions, column elements and row groups as they are, each run of anything else in an
        /// anonymous row group (Chromium's anonymous tbody), out-of-flow boxes the table's own. Then its structure.
        /// </summary>
        private void ArrangeTable(LayoutBox table, List<LayoutBox> children)
        {
            List<LayoutBox> run = RentChildren();
            foreach (LayoutBox child in children)
            {
                if (child.TablePart is TablePart.Caption or TablePart.ColumnGroup or TablePart.Column or TablePart.RowGroup)
                {
                    WrapRun(table, run, TablePart.RowGroup);
                    Adopt(table, child);
                }
                else if (PositionedLayout.IsOutOfFlow(child))
                    Adopt(table, child);
                else
                    run.Add(child);
            }
            WrapRun(table, run, TablePart.RowGroup);
            _depth--;
            TableGrid grid = RentGrid();
            table.Grid = grid;
            grid.Build(table);
        }

        /// <summary>A row group's rows, or a row's cells: each run of anything else in an anonymous row, or cell.</summary>
        private void ArrangeParts(LayoutBox parent, List<LayoutBox> children, TablePart proper)
        {
            List<LayoutBox> run = RentChildren();
            foreach (LayoutBox child in children)
            {
                if (child.TablePart == proper)
                {
                    WrapRun(parent, run, proper);
                    Adopt(parent, child);
                }
                else if (PositionedLayout.IsOutOfFlow(child))
                    Adopt(parent, child);
                else
                    run.Add(child);
            }
            WrapRun(parent, run, proper);
            _depth--;
        }

        /// <summary>The run in an anonymous part of the kind given, arranged as one; a run of white space alone makes none.</summary>
        private void WrapRun(LayoutBox parent, List<LayoutBox> run, TablePart part)
        {
            if (run.Count == 0)
                return;
            bool space = true;
            foreach (LayoutBox box in run)
                space &= IsCollapsibleSpace(box);
            if (space)
            {
                counters.Dropped(run.Count);
                run.Clear();
                return;
            }
            LayoutBox anonymous = Rent(BoxKind.Block, null, parent.Style);
            anonymous.TablePart = part;
            switch (part)
            {
                case TablePart.RowGroup:
                    ArrangeParts(anonymous, run, TablePart.Row);
                    break;
                case TablePart.Row:
                    ArrangeParts(anonymous, run, TablePart.Cell);
                    break;
                default:
                    Arrange(anonymous, run, flexContainer: false);
                    break;
            }
            run.Clear();
            Adopt(parent, anonymous);
        }

        /// <summary>A text run of spaces, tabs and line breaks only, in a white-space mode that collapses them.</summary>
        private static bool IsCollapsibleSpace(LayoutBox box)
        {
            if (box.Kind != BoxKind.Text)
                return false;
            int whiteSpace = box.WhiteSpace;
            if (whiteSpace is CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces)
                return false;
            foreach (char c in box.Text.Data)
            {
                if (c is not (' ' or '\t' or '\n') || (c == '\n' && whiteSpace == CssKeywords.PreLine))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// A list item's marker (CSS Lists 3 §3): an inline box first in its content, in the item's inherited style. A
        /// numbered marker holds its counter's text; a bullet (disc, circle, square) holds nothing, as Chromium paints it
        /// as a shape. Inline layout hangs an outside one before the line's start.
        /// </summary>
        private LayoutBox Marker(Element item, int ordinal)
        {
            ComputedStyle style = item.MarkerStyle;
            LayoutBox box = Rent(BoxKind.Inline, item, style);
            box.Generated = PseudoElement.Marker;
            int type = style.ListStyleType.Keyword;
            if (!IsBullet(type))
            {
                GeneratedText cache = item.GeneratedText ??= new GeneratedText();
                if (cache.Marker == null || cache.MarkerType != type || cache.MarkerOrdinal != ordinal)
                    (cache.Marker, cache.MarkerType, cache.MarkerOrdinal) = (item.Document.CreateText(MarkerText(type, ordinal)), type, ordinal);
                LayoutBox text = Rent(BoxKind.Text, null, style, cache.Marker);
                text.WhiteSpaceOverride = CssKeywords.Pre;
                Adopt(box, text);
            }
            return box;
        }

        internal static bool IsBullet(int type) => type is CssKeywords.Disc or CssKeywords.Circle or CssKeywords.Square;

        /// <summary>
        /// A list item's number in <paramref name="list"/> (HTML §4.4.8): its value attribute, else one more than the previous
        /// item's (<paramref name="previous"/>), else, for the first item, the list's start attribute (1 by default).
        /// </summary>
        private static int Ordinal(Element list, Element item, bool first, int previous)
        {
            if (int.TryParse(item.GetAttribute(KnownAtoms.Value), out int own))
                return own;
            if (!first)
                return previous + 1;
            return int.TryParse(list.GetAttribute(KnownAtoms.Start), out int given) ? given : 1;
        }

        /// <summary>A numeric counter style's representation of <paramref name="n"/> with its suffix (CSS Counter Styles 3 §6–§7). Bullets are shapes, not text (<see cref="IsBullet"/>).</summary>
        private static string MarkerText(int type, int n) => type switch
        {
            CssKeywords.DecimalLeadingZero => (n is >= 0 and < 10 ? "0" + n : n.ToString(System.Globalization.CultureInfo.InvariantCulture)) + ". ",
            CssKeywords.LowerAlpha or CssKeywords.LowerLatin when n > 0 => Alphabetic(n, 'a') + ". ",
            CssKeywords.UpperAlpha or CssKeywords.UpperLatin when n > 0 => Alphabetic(n, 'A') + ". ",
            CssKeywords.LowerRoman when n is > 0 and < 4000 => Roman(n).ToLowerInvariant() + ". ",
            CssKeywords.UpperRoman when n is > 0 and < 4000 => Roman(n) + ". ",
            _ => n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ". ",           // decimal, and the fallback outside a style's range
        };

        private static string Alphabetic(int n, char first)
        {
            var letters = new System.Text.StringBuilder();
            for (; n > 0; n = (n - 1) / 26)
                letters.Insert(0, (char)(first + (n - 1) % 26));
            return letters.ToString();
        }

        private static string Roman(int n)
        {
            ReadOnlySpan<(int Value, string Symbol)> table = [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
            var roman = new System.Text.StringBuilder();
            foreach ((int value, string symbol) in table)
            {
                for (; n >= value; n -= value)
                    roman.Append(symbol);
            }
            return roman.ToString();
        }

        /// <summary>
        /// The box of an element's <c>::before</c> or <c>::after</c> (CSS Generated Content 3): its display's kind (blockified
        /// in a flex container), holding its content's text; laid out as a child of the element, never the element's box.
        /// </summary>
        private LayoutBox Generated(Element element, ComputedStyle style, PseudoElement which, bool flexItem)
        {
            LayoutBox box = Rent(KindOf(style.Display.Keyword, flexItem), element, style);
            box.Generated = which;
            box.TablePart = PartOf(style.Display.Keyword);
            ContentPart[] parts = ((ContentList)style.Content.Data).Parts;
            GeneratedText cache = element.GeneratedText ??= new GeneratedText();
            ref TextNode text = ref which == PseudoElement.Before ? ref cache.Before : ref cache.After;
            if (text == null || !IsContent(text.Data, parts, element))
                text = element.Document.CreateText(Content(parts, element));
            List<LayoutBox> children = RentChildren();
            if (text.Data.Length > 0)
                children.Add(Rent(BoxKind.Text, null, style, text));
            Arrange(box, children, style.MakesItems);
            _depth--;
            return box;
        }

        private static string PartText(ContentPart part, Element element)
            => part.Attribute != AtomTable.None ? element.GetAttribute(part.Attribute) ?? "" : part.Text;

        private static string Content(ContentPart[] parts, Element element)
        {
            if (parts.Length == 1)
                return PartText(parts[0], element);
            var text = new System.Text.StringBuilder();
            foreach (ContentPart part in parts)
                text.Append(PartText(part, element));
            return text.ToString();
        }

        /// <summary>Whether <paramref name="data"/> is what the parts make now, compared without making it.</summary>
        private static bool IsContent(string data, ContentPart[] parts, Element element)
        {
            int at = 0;
            foreach (ContentPart part in parts)
            {
                string piece = PartText(part, element);
                if (!data.AsSpan(at).StartsWith(piece, StringComparison.Ordinal))
                    return false;
                at += piece.Length;
            }
            return at == data.Length;
        }

        /// <summary>
        /// An <c>img</c>: inline ones are atomic, like inline-blocks; its image's size and its size attributes, in layout units.
        /// An image pixel is a CSS px (no <c>srcset</c>, Design.md §3.4), zoomed by the ratio as Chromium does, unrounded; a
        /// live image's pixel is a device px (Mirror-Plan.md N7), not zoomed.
        /// </summary>
        private void Replace(LayoutBox box, Element element)
        {
            if (box.Kind == BoxKind.Inline)
                box.Kind = BoxKind.InlineBlock;
            box.Replaced = true;
            if (_images != null && _images.TryGet(element, out int id, out DecodedImage image))
            {
                float zoom = image.Live != null ? 1 : DeviceScale;
                box.ImageId = id;
                box.IntrinsicWidth = LayoutUnits.FromPixels(image.Width * zoom);
                box.IntrinsicHeight = LayoutUnits.FromPixels(image.Height * zoom);
            }
            box.HintWidth = Dimension(element, "width", DeviceScale);
            box.HintHeight = Dimension(element, "height", DeviceScale);
        }

        /// <summary>
        /// An inline <c>svg</c> (Web-Pages-Plan.md WE12): a replaced box showing its scene's drawing (SVG-Plan.md SV2), sized
        /// as an <c>img</c> of the same SVG, its <c>width</c> and <c>height</c> attributes standing in where CSS leaves its size
        /// auto; its children make no boxes.
        /// </summary>
        private void InlineSvg(LayoutBox box, Element element)
        {
            if (box.Kind == BoxKind.Inline)
                box.Kind = BoxKind.InlineBlock;
            box.Replaced = true;
            SvgScene scene = SvgScene.Of(element);
            scene.LaidOutAt(DeviceScale, Text);
            box.ImageId = _images?.SceneImage(scene) ?? -1;
            (int width, int height) = scene.NaturalSize;
            box.IntrinsicWidth = LayoutUnits.FromPixels(width * DeviceScale);
            box.IntrinsicHeight = LayoutUnits.FromPixels(height * DeviceScale);
            box.HintWidth = Dimension(element, "width", DeviceScale);
            box.HintHeight = Dimension(element, "height", DeviceScale);
        }

        /// <summary>
        /// An <c>iframe</c>: a replaced box whose content box shows a nested document (Mirror-Plan.md N1), atomic when inline.
        /// It has no natural size or ratio: its width and height attributes, else HTML's default object size of 300 × 150 CSS
        /// px (§15.4.1), stand in where CSS leaves its size auto, each on its own.
        /// </summary>
        private void Frame(LayoutBox box, Element element)
        {
            if (box.Kind == BoxKind.Inline)
                box.Kind = BoxKind.InlineBlock;
            box.Replaced = true;
            box.ShowsDocument = true;
            int width = Dimension(element, "width", DeviceScale), height = Dimension(element, "height", DeviceScale);
            box.HintWidth = width >= 0 ? width : LayoutUnits.FromPixels(DefaultFrameWidth * DeviceScale);
            box.HintHeight = height >= 0 ? height : LayoutUnits.FromPixels(DefaultFrameHeight * DeviceScale);
        }

        private const int DefaultFrameWidth = 300, DefaultFrameHeight = 150;

        private static bool IsCanvas(Element element) => element.Tag == KnownAtoms.Canvas && element.Namespace == ElementNamespace.Html;

        /// <summary>
        /// A <c>canvas</c> (Web-Pages-Plan.md WE23): a replaced box, atomic when inline, whose natural size is its bitmap's,
        /// the <c>width</c> and <c>height</c> attributes (300 × 150 when missing or not a non-negative integer, HTML §4.12.5)
        /// in CSS px zoomed by the ratio. It shows what its producer drew (<see cref="Images.CanvasImage"/>); its children are
        /// fallback content and make no boxes, as with scripting on.
        /// </summary>
        private void Canvas(LayoutBox box, Element element)
        {
            if (box.Kind == BoxKind.Inline)
                box.Kind = BoxKind.InlineBlock;
            box.Replaced = true;
            if (_images != null && _images.TryGet(element, out int id, out _))
                box.ImageId = id;
            box.IntrinsicWidth = LayoutUnits.FromPixels(CanvasSide(element, KnownAtoms.Width, DefaultFrameWidth) * DeviceScale);
            box.IntrinsicHeight = LayoutUnits.FromPixels(CanvasSide(element, KnownAtoms.Height, DefaultFrameHeight) * DeviceScale);
        }

        /// <summary>A canvas's width or height attribute by HTML's rules for parsing non-negative integers (§2.3.4.2), else the default.</summary>
        public static int CanvasSide(Element element, int attribute, int fallback)
        {
            ReadOnlySpan<char> value = element.GetAttribute(attribute).AsSpan().TrimStart(" \t\n\f\r");
            if (value.StartsWith("+"))
                value = value[1..];
            int digits = 0;
            while (digits < value.Length && char.IsAsciiDigit(value[digits]))
                digits++;
            return digits > 0 && int.TryParse(value[..digits], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int side) ? side : fallback;
        }

        /// <summary>
        /// A form control (Interaction-Plan.md §3.4 B): an atomic box the user-agent sheet styles, with internal content the
        /// document never sees. A text control's is its value, or its placeholder while empty (a space when there is neither,
        /// so the line keeps its height); a select's is its chosen option's label; a checkbox or radio button has none, its
        /// mark is painted.
        /// </summary>
        private void Control(LayoutBox box, FormControl control)
        {
            if (box.Kind == BoxKind.Inline)
                box.Kind = BoxKind.InlineBlock;
            box.Control = control.Kind;
            if (control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                return;
            bool placeholder = control.ShowsPlaceholder;
            string text = control.Kind == ControlKind.Select ? FormControl.LabelOf(control.SelectedOption) : placeholder ? control.Placeholder : control.ShownText;
            if (text.Length == 0)
                text = " ";
            GeneratedText cache = control.Element.GeneratedText ??= new GeneratedText();
            if (cache.Control == null || cache.Control.Data != text)
                cache.Control = control.Element.Document.CreateText(text);
            LayoutBox textBox = Rent(BoxKind.Text, null, box.Style, cache.Control);
            textBox.Placeholder = placeholder;
            if (control.Kind != ControlKind.TextArea)
                box.WhiteSpaceOverride = textBox.WhiteSpaceOverride = CssKeywords.Pre;      // one line, spaces kept
            box.InlineContent = true;
            Adopt(box, textBox);
        }

        /// <summary>A size attribute's non-negative integer CSS px, zoomed to layout units; -1 when absent or not one.</summary>
        private static int Dimension(Element element, string name, float ratio)
        {
            int atom = element.Document.Atoms.Find(name);
            string value = atom != AtomTable.None ? element.GetAttribute(atom) : null;
            return int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pixels)
                ? LayoutUnits.FromPixels(pixels * ratio) : -1;
        }

        /// <summary>
        /// A flex container's items (CSS Flexbox §4): each child box is one, and each run of text between them is wrapped in
        /// an anonymous item; a run of collapsible white space alone makes none. The items are in order-modified document
        /// order (§5.4), which layout and paint, and so hit testing, follow; focus order stays the document's.
        /// </summary>
        private void AddFlexItems(LayoutBox box, List<LayoutBox> children)
        {
            List<LayoutBox> run = _run;
            foreach (LayoutBox child in children)
            {
                if (child.Kind == BoxKind.Text)
                {
                    run.Add(child);
                    continue;
                }
                Flush(box, run);
                Adopt(box, child);
            }
            Flush(box, run);
            SortByOrder(box.ChildrenToReorder);
        }

        // Scratch for SortByOrder: each item's order above its position, so the sort is stable without allocating.
        private long[] _orderKeys = new long[16];
        private LayoutBox[] _orderItems = new LayoutBox[16];

        private void SortByOrder(Span<LayoutBox> items)
        {
            int previous = int.MinValue;
            bool sorted = true;
            foreach (LayoutBox item in items)
            {
                int order = OrderOf(item);
                sorted &= order >= previous;
                previous = order;
            }
            if (sorted)
                return;
            int count = items.Length;
            if (_orderKeys.Length < count)
            {
                _orderKeys = new long[Math.Max(count, 2 * _orderKeys.Length)];
                _orderItems = new LayoutBox[_orderKeys.Length];
            }
            for (int i = 0; i < count; i++)
            {
                _orderKeys[i] = ((long)OrderOf(items[i]) << 32) | (uint)i;
                _orderItems[i] = items[i];
            }
            _orderKeys.AsSpan(0, count).Sort(_orderItems.AsSpan(0, count));
            for (int i = 0; i < count; i++)
                items[i] = _orderItems[i];
            Array.Clear(_orderItems, 0, count);
        }

        /// <summary>An item's <c>order</c>; an anonymous item's is the initial 0, though it carries its container's style.</summary>
        private static int OrderOf(LayoutBox item) => item.Element == null ? 0 : (int)item.Style.Order.Number;

        /// <summary>A block box in flow, whatever its content (blocks, or lines of inline content).</summary>
        private static bool IsInFlowBlock(LayoutBox box) => box.Kind is BoxKind.Block or BoxKind.InlineContainer && !PositionedLayout.IsOutOfFlow(box);

        private static bool Any(ReadOnlySpan<LayoutBox> boxes, Predicate<LayoutBox> test)
        {
            foreach (LayoutBox box in boxes)
            {
                if (test(box))
                    return true;
            }
            return false;
        }

        private void Flush(LayoutBox box, List<LayoutBox> run)
        {
            if (run.Count == 0)
                return;
            if (!MakesNoLine(CollectionsMarshal.AsSpan(run)))
            {
                LayoutBox anonymous = Rent(BoxKind.InlineContainer, null, box.Style);
                Adopt(anonymous, run);
                Adopt(box, anonymous);
            }
            else
                AdoptOutOfFlow(box, run);
            run.Clear();
        }

        /// <summary>A run that makes no line: its out-of-flow boxes become the block's children, its white space goes.</summary>
        private void AdoptOutOfFlow(LayoutBox box, List<LayoutBox> run)
        {
            int dropped = 0;
            foreach (LayoutBox child in run)
            {
                if (PositionedLayout.IsOutOfFlow(child))
                    Adopt(box, child);
                else
                    dropped++;
            }
            counters.Dropped(dropped);
        }

        private void Adopt(LayoutBox parent, List<LayoutBox> children)
        {
            foreach (LayoutBox child in children)
                Adopt(parent, child);
        }

        private void Adopt(LayoutBox parent, LayoutBox child)
        {
            counters.Adopted();
            child.Parent = parent;
            parent.AddChild(child);
            if (child.FloatsInside || FloatContext.IsFloat(child))
                parent.FloatsInside = true;
        }

        /// <summary>
        /// Out-of-flow boxes, text runs of spaces, tabs and line breaks only in a white-space mode that collapses them, and
        /// inline boxes of elements, <c>::before</c> and <c>::after</c> without inline-axis margins, padding or borders holding only
        /// such text (CSS 2.1 §9.4.2: a line of them is zero-height; Chromium makes none, as for the <c>blazor-focus-on-navigate</c>
        /// element FocusOnNavigate renders, or for <c>content: ""</c>). A list marker makes one, empty or not, as in Chromium.
        /// </summary>
        private static bool MakesNoLine(ReadOnlySpan<LayoutBox> run)
        {
            foreach (LayoutBox box in run)
            {
                if (PositionedLayout.IsOutOfFlow(box))
                    continue;
                if (box.Kind == BoxKind.Inline && box.Element != null && box.Generated != PseudoElement.Marker && !HasInlineEdges(box.Style)
                    && !Any(box.Children, PositionedLayout.IsOutOfFlow) && MakesNoLine(box.Children))
                    continue;
                if (box.Kind != BoxKind.Text)
                    return false;
                int whiteSpace = box.WhiteSpace;
                if (whiteSpace is CssKeywords.Pre or CssKeywords.PreWrap or CssKeywords.BreakSpaces)
                    return false;
                foreach (char c in box.Text.Data)
                {
                    if (c is not (' ' or '\t' or '\n') || (c == '\n' && whiteSpace == CssKeywords.PreLine))
                        return false;
                }
            }
            return true;
        }

        private static bool HasInlineEdges(ComputedStyle style)
            => NonZero(style.MarginLeft) || NonZero(style.MarginRight) || NonZero(style.PaddingLeft) || NonZero(style.PaddingRight)
               || style.BorderLeftWidth.Number != 0 || style.BorderRightWidth.Number != 0;

        private static bool NonZero(CompactValue value) => value.Kind switch
        {
            CssValueKind.Length or CssValueKind.Percentage => value.Number != 0,
            CssValueKind.Sum => value.Number != 0 || value.Percent != 0,
            _ => false,
        };
    }

    /// <summary>
    /// The text nodes the box tree last made for an element's <c>::before</c>, <c>::after</c> and numbered marker
    /// (Performance-Plan.md P4), and a form control's internal text (P5), reused by the next pass while their text is the same.
    /// </summary>
    /// <remarks>
    /// Checked against what the element generates now on every pass, so nothing invalidates them: a changed attribute,
    /// <c>content</c>, counter style, number or control value makes a new node. They are in no document tree.
    /// </remarks>
    internal sealed class GeneratedText
    {
        public TextNode Before, After, Marker, Control;
        public int MarkerType, MarkerOrdinal;
    }
}
