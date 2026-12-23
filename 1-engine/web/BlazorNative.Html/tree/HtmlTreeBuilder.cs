using System;
using System.Collections.Generic;
using System.Text;
using BlazorNative.Dom;
using static BlazorNative.Html.ElementKinds;

namespace BlazorNative.Html
{
    internal enum InsertionMode : byte
    {
        Initial,
        BeforeHtml,
        BeforeHead,
        InHead,
        InHeadNoscript,
        AfterHead,
        InBody,
        Text,
        InTable,
        InTableText,
        InCaption,
        InColumnGroup,
        InTableBody,
        InRow,
        InCell,
        InTemplate,
        AfterBody,
        InFrameset,
        AfterFrameset,
        AfterAfterBody,
        AfterAfterFrameset,
    }

    /// <summary>
    /// HTML's tree construction (WHATWG HTML §13.2.6) onto the engine's <see cref="Document"/>, ported from AngleSharp's
    /// <c>HtmlDomBuilder</c> (MIT) and brought to the standard's current text: <c>select</c> parsed in body, as the standard
    /// has had it since customizable selects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Elements are created with their attributes and appended the parser's way while their parent is still unstyled
    /// (<see cref="ParentNode.AppendParsed"/>, no walk up the tree); anywhere else, or when a mutation feed follows the
    /// document, through the DOM's own insertion, which marks what a shown document must redo. Text is gathered and
    /// inserted when another token comes (the standard's pending text), so a run of text is one string.
    /// </para>
    /// <para>
    /// Not kept: processing instructions and declarative shadow roots, which the DOM lacks; form association. A
    /// <c>template</c>'s contents go into its <see cref="Element.TemplateContent"/>, a fragment of the document's inert
    /// <see cref="Document.TemplateContentsOwner"/>, and the nodes inside are made in that document (§13.2.6.1, the intended
    /// parent's node document).
    /// </para>
    /// </remarks>
    internal sealed partial class HtmlTreeBuilder
    {
        private readonly Document _document;
        private readonly AtomTable _atoms;
        private readonly HtmlTokenizer _tokenizer;

        private InsertionMode _mode;
        private InsertionMode _originalMode;
        private readonly List<Element> _open = new List<Element>();
        private readonly List<Formatting> _formatting = new List<Formatting>();
        private readonly List<InsertionMode> _templateModes = new List<InsertionMode>();
        private Element _head;
        private Element _form;
        private Element _context;
        private bool _framesetOk = true;
        private bool _fosterParenting;
        private bool _skipNewline;

        private readonly StringBuilder _pendingText = new StringBuilder();
        private ParentNode _pendingParent;
        private Node _pendingBefore;

        private readonly StringBuilder _tableText = new StringBuilder();
        private bool _tableTextHasContent;

        private readonly HtmlToken _fake = new HtmlToken();

        /// <summary>An entry of the list of active formatting elements: an element and its token's attributes, or a marker (no element).</summary>
        private readonly struct Formatting(Element element, int[] names, string[] values)
        {
            public readonly Element Element = element;
            public readonly int[] Names = names;
            public readonly string[] Values = values;

            public bool IsMarker => Element == null;
        }

        public HtmlTreeBuilder(Document document, HtmlTokenizer tokenizer)
        {
            _document = document;
            _atoms = document.Atoms;
            _tokenizer = tokenizer;
        }

        /// <summary>Whether scripting is enabled for the document: <c>noscript</c>'s content is then raw text.</summary>
        public bool Scripting { get; set; }

        /// <summary>The script whose end tag was just processed (§13.2.6.4.8), for the parser to report; null otherwise.</summary>
        public Element ScriptEnded { get; set; }

        /// <summary>The parser stopped (§13.2.7): the end-of-file token was processed.</summary>
        public bool Stopped { get; private set; }

        /// <summary>A <c>meta</c> in the head declared an encoding (§13.2.6.4.4), its label, for the parser to change to.</summary>
        public Action<string> EncodingDeclared { get; set; }

        private Element CurrentNode => _open.Count > 0 ? _open[^1] : null;

        private Element AdjustedCurrentNode => _context != null && _open.Count == 1 ? _context : CurrentNode;

        // ---- the fragment case (§13.4) ----

        /// <summary>
        /// Starts a fragment parse in <paramref name="context"/> (§13.4 steps 4–11): the root <c>html</c> element on the
        /// stack, the insertion mode reset for the context, the tokenizer in the context's state. The fragment is that root's
        /// children; the root stays detached, made by the context's document, which owns the fragment's nodes.
        /// </summary>
        public Element StartFragment(Element context)
        {
            _context = context;
            if (context.Namespace == ElementNamespace.Html)
            {
                _tokenizer.State = context.Tag switch
                {
                    KnownAtoms.Title or KnownAtoms.Textarea => TokenizerState.Rcdata,
                    KnownAtoms.Style or KnownAtoms.Xmp or KnownAtoms.Iframe or KnownAtoms.Noembed or KnownAtoms.Noframes => TokenizerState.Rawtext,
                    KnownAtoms.Noscript when Scripting => TokenizerState.Rawtext,
                    KnownAtoms.Script => TokenizerState.ScriptData,
                    KnownAtoms.Plaintext => TokenizerState.Plaintext,
                    _ => TokenizerState.Data,
                };
            }
            Element root = CreateElement(KnownAtoms.Html, ElementNamespace.Html);
            _open.Add(root);
            if (IsHtml(context, KnownAtoms.Template))
                _templateModes.Add(InsertionMode.InTemplate);
            ResetInsertionMode();
            for (Node node = context; node != null; node = node.Parent)
            {
                if (node is Element { Tag: KnownAtoms.Form, Namespace: ElementNamespace.Html } form)
                {
                    _form = form;
                    break;
                }
            }
            return root;
        }

        // ---- the dispatcher (§13.2.6) ----

        /// <summary>Processes one token; the tokenizer's CDATA switch follows the adjusted current node for the next.</summary>
        public void Process(HtmlToken token)
        {
            if (token.Kind != HtmlTokenKind.Character)
                FlushPendingText();
            if (_skipNewline)
            {
                _skipNewline = false;
                if (token.Kind == HtmlTokenKind.Character && token.TextLength > 0 && token.TextBuffer[token.TextStart] == '\n')
                {
                    token.TextStart++;
                    token.TextLength--;
                    if (token.TextLength == 0)
                        return;
                }
            }
            Element node = AdjustedCurrentNode;
            if (node == null || node.Namespace == ElementNamespace.Html || token.Kind == HtmlTokenKind.EndOfFile
                || IsMathMLTextIntegrationPoint(node) && (token.Kind == HtmlTokenKind.Character
                                                         || token.Kind == HtmlTokenKind.StartTag && token.Name is not (KnownAtoms.Mglyph or KnownAtoms.Malignmark))
                || node.Namespace == ElementNamespace.MathML && node.Tag == KnownAtoms.AnnotationXml && token.Kind == HtmlTokenKind.StartTag && token.Name == KnownAtoms.Svg
                || IsHtmlIntegrationPoint(node) && token.Kind is HtmlTokenKind.StartTag or HtmlTokenKind.Character)
                ProcessInMode(_mode, token);
            else
                Foreign(token);
            Element adjusted = AdjustedCurrentNode;
            _tokenizer.AllowCdata = adjusted != null && adjusted.Namespace != ElementNamespace.Html;
        }

        private void ProcessInMode(InsertionMode mode, HtmlToken token)
        {
            switch (mode)
            {
                case InsertionMode.Initial: Initial(token); break;
                case InsertionMode.BeforeHtml: BeforeHtml(token); break;
                case InsertionMode.BeforeHead: BeforeHead(token); break;
                case InsertionMode.InHead: InHead(token); break;
                case InsertionMode.InHeadNoscript: InHeadNoscript(token); break;
                case InsertionMode.AfterHead: AfterHead(token); break;
                case InsertionMode.InBody: InBody(token); break;
                case InsertionMode.Text: Text(token); break;
                case InsertionMode.InTable: InTable(token); break;
                case InsertionMode.InTableText: InTableText(token); break;
                case InsertionMode.InCaption: InCaption(token); break;
                case InsertionMode.InColumnGroup: InColumnGroup(token); break;
                case InsertionMode.InTableBody: InTableBody(token); break;
                case InsertionMode.InRow: InRow(token); break;
                case InsertionMode.InCell: InCell(token); break;
                case InsertionMode.InTemplate: InTemplate(token); break;
                case InsertionMode.AfterBody: AfterBody(token); break;
                case InsertionMode.InFrameset: InFrameset(token); break;
                case InsertionMode.AfterFrameset: AfterFrameset(token); break;
                case InsertionMode.AfterAfterBody: AfterAfterBody(token); break;
                case InsertionMode.AfterAfterFrameset: AfterAfterFrameset(token); break;
            }
        }

        private void Reprocess(HtmlToken token) => ProcessInMode(_mode, token);

        /// <summary>The token's leading ASCII whitespace inserted (as several modes do), the rest left in it; true when nothing is left.</summary>
        private bool InsertLeadingWhitespace(HtmlToken token)
        {
            int count = LeadingWhitespace(token.Text);
            if (count > 0)
            {
                InsertCharacters(token.Text[..count]);
                token.TextStart += count;
                token.TextLength -= count;
            }
            return token.TextLength == 0;
        }

        /// <summary>The token's leading ASCII whitespace dropped; true when nothing is left.</summary>
        private static bool SkipLeadingWhitespace(HtmlToken token)
        {
            int count = LeadingWhitespace(token.Text);
            token.TextStart += count;
            token.TextLength -= count;
            return token.TextLength == 0;
        }

        private static int LeadingWhitespace(ReadOnlySpan<char> text)
        {
            int count = 0;
            while (count < text.Length && IsWhitespace(text[count]))
                count++;
            return count;
        }

        private static bool IsAllWhitespace(ReadOnlySpan<char> text) => LeadingWhitespace(text) == text.Length;

        private static bool IsNull(HtmlToken token) => token.TextLength == 1 && token.TextBuffer[token.TextStart] == '\0';

        // ---- creating and inserting nodes (§13.2.6.1) ----

        private Element CreateElement(int tag, ElementNamespace ns, Document document = null)
        {
            Element element = (document ?? _document).CreateElement(tag);
            element.Namespace = ns;
            return element;
        }

        private Element CreateElement(HtmlToken token, ElementNamespace ns, Document document = null)
        {
            Element element = CreateElement(token.Name, ns, document);
            for (int i = 0; i < token.AttributeCount; i++)
                element.AddParsedAttribute(token.AttributeNames[i], token.AttributeValues[i]);
            return element;
        }

        private Element CreateElement(in Formatting entry)
        {
            Element element = CreateElement(entry.Element.Tag, ElementNamespace.Html);
            for (int i = 0; i < entry.Names.Length; i++)
                element.AddParsedAttribute(entry.Names[i], entry.Values[i]);
            return element;
        }

        /// <summary>The appropriate place for inserting a node (§13.2.6.1), foster parenting included; a template's is its contents.</summary>
        private (ParentNode Parent, Node Before) AppropriatePlace(Element target = null)
        {
            target ??= CurrentNode;
            if (_fosterParenting && target.Namespace == ElementNamespace.Html
                                 && target.Tag is KnownAtoms.Table or KnownAtoms.Tbody or KnownAtoms.Tfoot or KnownAtoms.Thead or KnownAtoms.Tr)
            {
                int template = LastIndexOf(KnownAtoms.Template), table = LastIndexOf(KnownAtoms.Table);
                if (template >= 0 && (table < 0 || template > table))
                    return (_open[template].TemplateContent, null);
                if (table < 0)
                    return (_open[0], null);
                Element tableElement = _open[table];
                if (tableElement.Parent != null)
                    return (tableElement.Parent, tableElement);
                return (_open[table - 1], null);
            }
            if (IsHtml(target, KnownAtoms.Template))
                return (target.TemplateContent, null);
            return (target, null);
        }

        /// <summary>
        /// Inserts <paramref name="child"/>: appended the parser's way when it is new and its parent is new too (unstyled, so
        /// the path to it is marked) and no feed follows the parent; through the DOM's insertion otherwise.
        /// </summary>
        private static void Insert(ParentNode parent, Node child, Node before)
        {
            if (child.Document != DocumentOf(parent))
                DocumentOf(parent).Adopt(child);
            if (before == null && child.Parent == null && child.Flags == NodeFlags.None && parent.FeedId == 0 && (parent.Flags & NodeFlags.StyleDirty) != 0)
                parent.AppendParsed(child);
            else
                parent.InsertBefore(child, before);
        }

        private void InsertAtAppropriatePlace(Node node, Element target = null)
        {
            (ParentNode parent, Node before) = AppropriatePlace(target);
            InsertAt(parent, before, node);
        }

        private void InsertAt(ParentNode parent, Node before, Node node)
        {
            if (parent is Document && node is Element && _document.DocumentElement != null)
                return;
            Insert(parent, node, before);
        }

        private static Document DocumentOf(ParentNode parent) => parent as Document ?? parent.Document;

        /// <summary>Insert a foreign element for the token (§13.2.6.1), and push it.</summary>
        private Element InsertElement(HtmlToken token, ElementNamespace ns = ElementNamespace.Html)
        {
            (ParentNode parent, Node before) = AppropriatePlace();
            Element element = CreateElement(token, ns, DocumentOf(parent));
            InsertAt(parent, before, element);
            _open.Add(element);
            return element;
        }

        /// <summary>Insert an HTML element for a start tag token with no attributes.</summary>
        private Element InsertElement(int tag)
        {
            (ParentNode parent, Node before) = AppropriatePlace();
            Element element = CreateElement(tag, ElementNamespace.Html, DocumentOf(parent));
            InsertAt(parent, before, element);
            _open.Add(element);
            return element;
        }

        /// <summary>Insert the characters (§13.2.6.1): gathered as pending text for their place, inserted by <see cref="FlushPendingText"/>.</summary>
        private void InsertCharacters(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty)
                return;
            (ParentNode parent, Node before) = AppropriatePlace();
            if (_pendingText.Length > 0 && (parent != _pendingParent || before != _pendingBefore))
                FlushPendingText();
            if (parent is Document)
                return;
            (_pendingParent, _pendingBefore) = (parent, before);
            _pendingText.Append(text);
        }

        /// <summary>Flush pending text (§13.2.6.1): appended to a text node just before its place, or inserted as a new one.</summary>
        /// <summary>Lets go of the text buffers once the document is parsed (Memory-Plan.md ME4); the tokenizer's are its own.</summary>
        internal long HeldCapacity => _pendingText.Capacity + _tableText.Capacity + _fake.TextBuffer.Length;

        public void Release()
        {
            _pendingText.Clear().Capacity = 0;
            _tableText.Clear().Capacity = 0;
            _fake.Release();
        }

        public void FlushPendingText()
        {
            if (_pendingText.Length == 0)
                return;
            (ParentNode parent, Node before) = (_pendingParent, _pendingBefore);
            string data = _pendingText.ToString();
            _pendingText.Clear();
            (_pendingParent, _pendingBefore) = (null, null);
            if (before != null && before.Parent != parent)
                return;
            Node previous = before != null ? before.PreviousSibling : parent.LastChild;
            if (previous is TextNode text)
                text.Data += data;
            else
                Insert(parent, DocumentOf(parent).CreateText(data), before);
        }

        private void InsertComment(HtmlToken token, ParentNode parent = null)
        {
            Node before = null;
            if (parent == null)
                (parent, before) = AppropriatePlace();
            Insert(parent, DocumentOf(parent).CreateComment(token.Data), before);
        }

        // ---- the stack of open elements (§13.2.4.2) ----

        private int LastIndexOf(int tag)
        {
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                if (IsHtml(_open[i], tag))
                    return i;
            }
            return -1;
        }

        private bool IsOpen(int tag) => LastIndexOf(tag) >= 0;

        private void Pop() => _open.RemoveAt(_open.Count - 1);

        /// <summary>Pops until an HTML element named <paramref name="tag"/> has been popped.</summary>
        private void PopUntil(int tag)
        {
            while (_open.Count > 0)
            {
                Element popped = _open[^1];
                Pop();
                if (IsHtml(popped, tag))
                    return;
            }
        }

        private void PopUntilHeading()
        {
            while (_open.Count > 0)
            {
                Element popped = _open[^1];
                Pop();
                if (popped.Namespace == ElementNamespace.Html && IsHeading(popped.Tag))
                    return;
            }
        }

        private void PopUntil(Element element)
        {
            while (_open.Count > 0)
            {
                Element popped = _open[^1];
                Pop();
                if (popped == element)
                    return;
            }
        }

        private void RemoveFromStack(Element element)
        {
            int index = _open.LastIndexOf(element);
            if (index >= 0)
                _open.RemoveAt(index);
        }

        private enum Scope : byte
        {
            Default,
            ListItem,
            Button,
            Table,
        }

        /// <summary>Whether the stack has an HTML element named <paramref name="tag"/> in <paramref name="scope"/> (§13.2.4.2).</summary>
        private bool InScope(int tag, Scope scope = Scope.Default)
        {
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                Element node = _open[i];
                if (IsHtml(node, tag))
                    return true;
                if (Bounds(node, scope))
                    return false;
            }
            return false;
        }

        private bool InScope(Element element)
        {
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                Element node = _open[i];
                if (node == element)
                    return true;
                if (Bounds(node, Scope.Default))
                    return false;
            }
            return false;
        }

        private bool HeadingInScope()
        {
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                Element node = _open[i];
                if (node.Namespace == ElementNamespace.Html && IsHeading(node.Tag))
                    return true;
                if (Bounds(node, Scope.Default))
                    return false;
            }
            return false;
        }

        private static bool Bounds(Element node, Scope scope) => scope switch
        {
            Scope.Table => BoundsTableScope(node),
            Scope.ListItem => BoundsScope(node) || node.Namespace == ElementNamespace.Html && node.Tag is KnownAtoms.Ol or KnownAtoms.Ul,
            Scope.Button => BoundsScope(node) || IsHtml(node, KnownAtoms.Button),
            _ => BoundsScope(node),
        };

        /// <summary>Generate implied end tags (§13.2.6.3), but for HTML elements named <paramref name="except"/>.</summary>
        private void GenerateImpliedEndTags(int except = AtomTable.None)
        {
            while (_open.Count > 0 && HasImpliedEndTag(CurrentNode) && CurrentNode.Tag != except)
                Pop();
        }

        private void GenerateImpliedEndTagsThoroughly()
        {
            while (_open.Count > 0 && HasImpliedEndTagThoroughly(CurrentNode))
                Pop();
        }

        /// <summary>Close a p element (§13.2.6.4.7).</summary>
        private void ClosePElement()
        {
            GenerateImpliedEndTags(KnownAtoms.P);
            PopUntil(KnownAtoms.P);
        }

        private void ClosePInButtonScope()
        {
            if (InScope(KnownAtoms.P, Scope.Button))
                ClosePElement();
        }

        // ---- the list of active formatting elements (§13.2.4.3) ----

        private void InsertMarker() => _formatting.Add(default);

        private void ClearFormattingToLastMarker()
        {
            while (_formatting.Count > 0)
            {
                Formatting entry = _formatting[^1];
                _formatting.RemoveAt(_formatting.Count - 1);
                if (entry.IsMarker)
                    return;
            }
        }

        private int FormattingIndexOf(Element element)
        {
            for (int i = _formatting.Count - 1; i >= 0; i--)
            {
                if (_formatting[i].Element == element)
                    return i;
            }
            return -1;
        }

        /// <summary>Push onto the list of active formatting elements, with the Noah's Ark clause: three of a kind at most.</summary>
        private void PushFormatting(Element element, HtmlToken token)
        {
            var names = new int[token.AttributeCount];
            var values = new string[token.AttributeCount];
            Array.Copy(token.AttributeNames, names, names.Length);
            Array.Copy(token.AttributeValues, values, values.Length);
            int same = 0, earliest = -1;
            for (int i = _formatting.Count - 1; i >= 0 && !_formatting[i].IsMarker; i--)
            {
                Formatting entry = _formatting[i];
                if (entry.Element.Tag == element.Tag && SameAttributes(entry, names, values))
                {
                    same++;
                    earliest = i;
                }
            }
            if (same >= 3)
                _formatting.RemoveAt(earliest);
            _formatting.Add(new Formatting(element, names, values));
        }

        private static bool SameAttributes(in Formatting entry, int[] names, string[] values)
        {
            if (entry.Names.Length != names.Length)
                return false;
            for (int i = 0; i < names.Length; i++)
            {
                int other = Array.IndexOf(entry.Names, names[i]);
                if (other < 0 || entry.Values[other] != values[i])
                    return false;
            }
            return true;
        }

        /// <summary>Reconstruct the active formatting elements (§13.2.4.3).</summary>
        private void ReconstructFormatting()
        {
            if (_formatting.Count == 0)
                return;
            Formatting last = _formatting[^1];
            if (last.IsMarker || _open.Contains(last.Element))
                return;
            int index = _formatting.Count - 1;
            while (index > 0)
            {
                Formatting entry = _formatting[index - 1];
                if (entry.IsMarker || _open.Contains(entry.Element))
                    break;
                index--;
            }
            for (; index < _formatting.Count; index++)
            {
                Formatting entry = _formatting[index];
                Element element = CreateElement(entry);
                InsertAtAppropriatePlace(element);
                _open.Add(element);
                _formatting[index] = new Formatting(element, entry.Names, entry.Values);
            }
        }

        // ---- the adoption agency algorithm (§13.2.6.4.7) ----

        private void AdoptionAgency(HtmlToken token)
        {
            int subject = token.Name;
            Element current = CurrentNode;
            if (IsHtml(current, subject) && FormattingIndexOf(current) < 0)
            {
                Pop();
                return;
            }
            for (int outer = 0; outer < 8; outer++)
            {
                int formattingIndex = -1;
                for (int i = _formatting.Count - 1; i >= 0 && !_formatting[i].IsMarker; i--)
                {
                    if (_formatting[i].Element.Tag == subject)
                    {
                        formattingIndex = i;
                        break;
                    }
                }
                if (formattingIndex < 0)
                {
                    AnyOtherEndTag(token);
                    return;
                }
                Formatting formatting = _formatting[formattingIndex];
                Element formattingElement = formatting.Element;
                int stackIndex = _open.LastIndexOf(formattingElement);
                if (stackIndex < 0)
                {
                    _formatting.RemoveAt(formattingIndex);
                    return;
                }
                if (!InScope(formattingElement))
                    return;
                int furthestIndex = -1;
                for (int i = stackIndex + 1; i < _open.Count; i++)
                {
                    if (IsSpecial(_open[i]))
                    {
                        furthestIndex = i;
                        break;
                    }
                }
                if (furthestIndex < 0)
                {
                    PopUntil(formattingElement);
                    _formatting.RemoveAt(formattingIndex);
                    return;
                }
                Element furthestBlock = _open[furthestIndex];
                Element commonAncestor = _open[stackIndex - 1];
                int bookmark = formattingIndex;
                Element lastNode = furthestBlock;
                int nodeIndex = furthestIndex;
                for (int inner = 1; ; inner++)
                {
                    nodeIndex--;
                    Element node = _open[nodeIndex];
                    if (node == formattingElement)
                        break;
                    int nodeFormatting = FormattingIndexOf(node);
                    if (inner > 3 && nodeFormatting >= 0)
                    {
                        _formatting.RemoveAt(nodeFormatting);
                        if (nodeFormatting < bookmark)
                            bookmark--;
                        nodeFormatting = -1;
                    }
                    if (nodeFormatting < 0)
                    {
                        _open.RemoveAt(nodeIndex);
                        continue;
                    }
                    Element replacement = CreateElement(_formatting[nodeFormatting]);
                    _formatting[nodeFormatting] = new Formatting(replacement, _formatting[nodeFormatting].Names, _formatting[nodeFormatting].Values);
                    _open[nodeIndex] = replacement;
                    node = replacement;
                    if (lastNode == furthestBlock)
                        bookmark = nodeFormatting + 1;
                    Move(lastNode, node, null);
                    lastNode = node;
                }
                lastNode.Parent?.RemoveChild(lastNode);
                InsertAtAppropriatePlace(lastNode, commonAncestor);
                Element newElement = CreateElement(formatting);
                while (furthestBlock.FirstChild is { } child)
                    Move(child, newElement, null);
                Insert(furthestBlock, newElement, null);
                int oldIndex = FormattingIndexOf(formattingElement);
                _formatting.RemoveAt(oldIndex);
                if (oldIndex < bookmark)
                    bookmark--;
                _formatting.Insert(Math.Min(bookmark, _formatting.Count), new Formatting(newElement, formatting.Names, formatting.Values));
                RemoveFromStack(formattingElement);
                _open.Insert(_open.IndexOf(furthestBlock) + 1, newElement);
            }
        }

        /// <summary>Moves <paramref name="node"/> into <paramref name="parent"/> before <paramref name="before"/>, from wherever it was.</summary>
        private static void Move(Node node, ParentNode parent, Node before)
        {
            node.Parent?.RemoveChild(node);
            parent.InsertBefore(node, before);
        }

        /// <summary>In body's "any other end tag" (§13.2.6.4.7).</summary>
        private void AnyOtherEndTag(HtmlToken token)
        {
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                Element node = _open[i];
                if (IsHtml(node, token.Name))
                {
                    GenerateImpliedEndTags(token.Name);
                    PopUntil(node);
                    return;
                }
                if (IsSpecial(node))
                    return;
            }
        }

        // ---- resetting the insertion mode (§13.2.4.1) ----

        private void ResetInsertionMode()
        {
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                Element node = _open[i];
                bool last = i == 0;
                if (last && _context != null)
                    node = _context;
                if (node.Namespace == ElementNamespace.Html)
                {
                    switch (node.Tag)
                    {
                        case KnownAtoms.Td or KnownAtoms.Th when !last:
                            _mode = InsertionMode.InCell;
                            return;
                        case KnownAtoms.Tr:
                            _mode = InsertionMode.InRow;
                            return;
                        case KnownAtoms.Tbody or KnownAtoms.Thead or KnownAtoms.Tfoot:
                            _mode = InsertionMode.InTableBody;
                            return;
                        case KnownAtoms.Caption:
                            _mode = InsertionMode.InCaption;
                            return;
                        case KnownAtoms.Colgroup:
                            _mode = InsertionMode.InColumnGroup;
                            return;
                        case KnownAtoms.Table:
                            _mode = InsertionMode.InTable;
                            return;
                        case KnownAtoms.Template:
                            _mode = _templateModes[^1];
                            return;
                        case KnownAtoms.Head when !last:
                            _mode = InsertionMode.InHead;
                            return;
                        case KnownAtoms.Body:
                            _mode = InsertionMode.InBody;
                            return;
                        case KnownAtoms.Frameset:
                            _mode = InsertionMode.InFrameset;
                            return;
                        case KnownAtoms.Html:
                            _mode = _head == null ? InsertionMode.BeforeHead : InsertionMode.AfterHead;
                            return;
                    }
                }
                if (last)
                {
                    _mode = InsertionMode.InBody;
                    return;
                }
            }
        }

        /// <summary>Stop parsing (§13.2.7): what is still open is left as it is, the pending text inserted.</summary>
        private void Stop()
        {
            FlushPendingText();
            _open.Clear();
            Stopped = true;
        }
    }
}
