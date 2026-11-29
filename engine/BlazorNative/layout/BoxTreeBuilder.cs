using System.Collections.Generic;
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
    internal sealed class BoxTreeBuilder(Diagnostics diagnostics, ImageStore images)
    {
        public LayoutBox Build(Element root)
        {
            var box = new LayoutBox(BoxKind.Block, root, root.Style);
            AddChildren(box, root);
            return box;
        }

        private static int Display(Element element) => element.Style.Display.Keyword;

        private static bool IsFlexContainer(Element element) => Display(element) is CssKeywords.Flex or CssKeywords.InlineFlex;

        private void AddChildren(LayoutBox box, Element element)
        {
            bool flexContainer = IsFlexContainer(element);
            var children = new List<LayoutBox>();
            if (element.BeforeStyle != null)
                children.Add(Generated(element, element.BeforeStyle, PseudoElement.Before, flexContainer));
            for (Node node = element.FirstChild; node != null; node = node.NextSibling)
            {
                if (node is TextNode text)
                {
                    if (text.Data.Length > 0)
                        children.Add(new LayoutBox(BoxKind.Text, null, element.Style, text));
                    continue;
                }
                if (node is not Element child || child.Style == null)
                    continue;
                int display = Display(child);
                if (display == CssKeywords.None)
                    continue;
                // A flex item is blockified (CSS Display §2.7): an inline element is laid out as a block.
                BoxKind kind = display switch
                {
                    CssKeywords.Inline when !flexContainer => BoxKind.Inline,
                    CssKeywords.InlineBlock or CssKeywords.InlineFlex => BoxKind.InlineBlock,
                    _ => BoxKind.Block,
                };
                var childBox = new LayoutBox(kind, child, child.Style);
                ControlKind control = FormControl.KindOf(child);
                if (child.Tag == KnownAtoms.Img)
                    Replace(childBox, child);
                else if (control == ControlKind.Hidden)
                    continue;
                else if (control != ControlKind.None)
                    Control(childBox, FormControl.Of(child));
                else
                    AddChildren(childBox, child);
                if (kind == BoxKind.Inline && childBox.Children.Exists(IsBlockLevel))
                    diagnostics.Warn(new SourceLocation(element.Document.Source ?? "(document)", 0, 0), "a block inside an inline element is not supported in U1; laid out as if inline");
                children.Add(childBox);
            }
            if (element.AfterStyle != null)
                children.Add(Generated(element, element.AfterStyle, PseudoElement.After, flexContainer));
            Arrange(box, children, flexContainer);
        }

        /// <summary>
        /// A box's children in place: an inline box takes them as they are, a flex container as items, and a block container
        /// either blocks or inline content, its inline runs among blocks wrapped in anonymous blocks.
        /// </summary>
        private static void Arrange(LayoutBox box, List<LayoutBox> children, bool flexContainer)
        {
            if (box.Kind == BoxKind.Inline)
            {
                Adopt(box, children);
                return;
            }
            if (flexContainer)
            {
                AddFlexItems(box, children);
                return;
            }
            bool hasBlocks = children.Exists(IsBlockLevel);
            if (!hasBlocks)
            {
                if (children.Count > 0 && !AllCollapsibleWhitespace(children))
                {
                    if (box.Kind == BoxKind.Block)
                        box.Kind = BoxKind.InlineContainer;
                    else
                        box.InlineContent = true;
                    Adopt(box, children);
                }
                return;
            }
            // Blocks among inline content: each run of inline-level boxes goes into an anonymous block container.
            var run = new List<LayoutBox>();
            foreach (LayoutBox child in children)
            {
                if (IsBlockLevel(child))
                {
                    Flush(box, run);
                    Adopt(box, child);
                }
                else
                    run.Add(child);
            }
            Flush(box, run);
        }

        /// <summary>
        /// The box of an element's <c>::before</c> or <c>::after</c> (CSS Generated Content 3): its display's kind (blockified
        /// in a flex container), holding its content's text; laid out as a child of the element, never the element's box.
        /// </summary>
        private static LayoutBox Generated(Element element, ComputedStyle style, PseudoElement which, bool flexItem)
        {
            int display = style.Display.Keyword;
            BoxKind kind = display switch
            {
                CssKeywords.Inline when !flexItem => BoxKind.Inline,
                CssKeywords.InlineBlock or CssKeywords.InlineFlex => BoxKind.InlineBlock,
                _ => BoxKind.Block,
            };
            var box = new LayoutBox(kind, element, style) { Generated = which };
            var text = new System.Text.StringBuilder();
            foreach (ContentPart part in ((ContentList)style.Content.Data).Parts)
                text.Append(part.Attribute != AtomTable.None ? element.GetAttribute(part.Attribute) ?? "" : part.Text);
            var children = new List<LayoutBox>(1);
            if (text.Length > 0)
                children.Add(new LayoutBox(BoxKind.Text, null, style, element.Document.CreateText(text.ToString())));
            Arrange(box, children, display is CssKeywords.Flex or CssKeywords.InlineFlex);
            return box;
        }

        /// <summary>An <c>img</c>: inline ones are atomic, like inline-blocks; its image's size and its size attributes, in layout units.</summary>
        private void Replace(LayoutBox box, Element element)
        {
            if (box.Kind == BoxKind.Inline)
                box.Kind = BoxKind.InlineBlock;
            box.Replaced = true;
            if (images != null && images.TryGet(element, out int id, out DecodedImage image))
            {
                box.ImageId = id;
                box.IntrinsicWidth = LayoutUnits.FromPixels(image.Width);
                box.IntrinsicHeight = LayoutUnits.FromPixels(image.Height);
            }
            box.HintWidth = Dimension(element, "width");
            box.HintHeight = Dimension(element, "height");
        }

        /// <summary>
        /// A form control (Interaction-Plan.md §3.4 B): an atomic box the user-agent sheet styles, with internal content the
        /// document never sees. A text control's is its value, or its placeholder while empty (a space when there is neither,
        /// so the line keeps its height); a select's is its chosen option's label; a checkbox or radio button has none, its
        /// mark is painted.
        /// </summary>
        private static void Control(LayoutBox box, FormControl control)
        {
            if (box.Kind == BoxKind.Inline)
                box.Kind = BoxKind.InlineBlock;
            box.Control = control.Kind;
            if (control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                return;
            bool placeholder = control.ShowsPlaceholder;
            string text = control.Kind == ControlKind.Select ? FormControl.LabelOf(control.SelectedOption) : placeholder ? control.Placeholder : control.Value;
            if (text.Length == 0)
                text = " ";
            var textBox = new LayoutBox(BoxKind.Text, null, box.Style, control.Element.Document.CreateText(text)) { Placeholder = placeholder };
            if (control.Kind != ControlKind.TextArea)
                box.WhiteSpaceOverride = textBox.WhiteSpaceOverride = CssKeywords.Pre;      // one line, spaces kept
            box.InlineContent = true;
            Adopt(box, textBox);
        }

        /// <summary>A size attribute's non-negative integer pixels, in layout units; -1 when absent or not one.</summary>
        private static int Dimension(Element element, string name)
        {
            int atom = element.Document.Atoms.Find(name);
            string value = atom != AtomTable.None ? element.GetAttribute(atom) : null;
            return int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int pixels)
                ? LayoutUnits.FromPixels(pixels) : -1;
        }

        /// <summary>
        /// A flex container's items (CSS Flexbox §4): each child box is one, and each run of text between them is wrapped in
        /// an anonymous item; a run of collapsible white space alone makes none.
        /// </summary>
        private static void AddFlexItems(LayoutBox box, List<LayoutBox> children)
        {
            var run = new List<LayoutBox>();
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
        }

        /// <summary>A block box, whatever its content: blocks, or lines of inline content.</summary>
        private static bool IsBlockLevel(LayoutBox box) => box.Kind is BoxKind.Block or BoxKind.InlineContainer;

        private static void Flush(LayoutBox box, List<LayoutBox> run)
        {
            if (run.Count > 0 && !AllCollapsibleWhitespace(run))
            {
                var anonymous = new LayoutBox(BoxKind.InlineContainer, null, box.Style);
                Adopt(anonymous, run);
                Adopt(box, anonymous);
            }
            run.Clear();
        }

        private static void Adopt(LayoutBox parent, List<LayoutBox> children)
        {
            foreach (LayoutBox child in children)
                Adopt(parent, child);
        }

        private static void Adopt(LayoutBox parent, LayoutBox child)
        {
            child.Parent = parent;
            parent.Children.Add(child);
        }

        /// <summary>Text runs of spaces, tabs and line breaks only, in a white-space mode that collapses them.</summary>
        private static bool AllCollapsibleWhitespace(List<LayoutBox> run)
        {
            foreach (LayoutBox box in run)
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
            }
            return true;
        }
    }
}
