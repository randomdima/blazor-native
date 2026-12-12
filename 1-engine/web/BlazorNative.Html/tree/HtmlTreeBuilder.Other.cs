using System;
using BlazorNative.Dom;
using static BlazorNative.Html.ElementKinds;

namespace BlazorNative.Html
{
    /// <summary>Templates, what follows the body, framesets, and foreign content (WHATWG HTML §13.2.6.4.16–21, §13.2.6.5).</summary>
    internal sealed partial class HtmlTreeBuilder
    {
        private void InTemplate(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character or HtmlTokenKind.Comment or HtmlTokenKind.Doctype:
                    InBody(token);
                    return;
                case HtmlTokenKind.StartTag:
                    switch (token.Name)
                    {
                        case KnownAtoms.Base or KnownAtoms.Basefont or KnownAtoms.Bgsound or KnownAtoms.Link or KnownAtoms.Meta or KnownAtoms.Noframes
                            or KnownAtoms.Script or KnownAtoms.Style or KnownAtoms.Template or KnownAtoms.Title:
                            InHead(token);
                            return;
                        case KnownAtoms.Caption or KnownAtoms.Colgroup or KnownAtoms.Tbody or KnownAtoms.Tfoot or KnownAtoms.Thead:
                            SwitchTemplateMode(InsertionMode.InTable, token);
                            return;
                        case KnownAtoms.Col:
                            SwitchTemplateMode(InsertionMode.InColumnGroup, token);
                            return;
                        case KnownAtoms.Tr:
                            SwitchTemplateMode(InsertionMode.InTableBody, token);
                            return;
                        case KnownAtoms.Td or KnownAtoms.Th:
                            SwitchTemplateMode(InsertionMode.InRow, token);
                            return;
                        default:
                            SwitchTemplateMode(InsertionMode.InBody, token);
                            return;
                    }
                case HtmlTokenKind.EndTag:
                    if (token.Name == KnownAtoms.Template)
                        InHead(token);
                    return;
                case HtmlTokenKind.EndOfFile:
                    if (!IsOpen(KnownAtoms.Template))
                    {
                        Stop();
                        return;
                    }
                    PopUntil(KnownAtoms.Template);
                    ClearFormattingToLastMarker();
                    _templateModes.RemoveAt(_templateModes.Count - 1);
                    ResetInsertionMode();
                    Reprocess(token);
                    return;
            }
        }

        private void SwitchTemplateMode(InsertionMode mode, HtmlToken token)
        {
            _templateModes[^1] = mode;
            _mode = mode;
            Reprocess(token);
        }

        private void AfterBody(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character when IsAllWhitespace(token.Text):
                    InBody(token);
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token, _open[0]);
                    return;
                case HtmlTokenKind.Doctype:
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Html:
                    InBody(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Html:
                    if (_context == null)
                        _mode = InsertionMode.AfterAfterBody;
                    return;
                case HtmlTokenKind.EndOfFile:
                    Stop();
                    return;
                case HtmlTokenKind.Character:
                    // Whitespace before the first other character stays where in body puts it, as each character token would.
                    int whitespace = LeadingWhitespace(token.Text);
                    if (whitespace > 0)
                    {
                        ReconstructFormatting();
                        InsertCharacters(token.Text[..whitespace]);
                        token.TextStart += whitespace;
                        token.TextLength -= whitespace;
                    }
                    break;
            }
            _mode = InsertionMode.InBody;
            Reprocess(token);
        }

        private void InFrameset(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character:
                    InsertWhitespaceOnly(token);
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token);
                    return;
                case HtmlTokenKind.StartTag:
                    switch (token.Name)
                    {
                        case KnownAtoms.Html:
                            InBody(token);
                            return;
                        case KnownAtoms.Frameset:
                            InsertElement(token);
                            return;
                        case KnownAtoms.Frame:
                            InsertElement(token);
                            Pop();
                            return;
                        case KnownAtoms.Noframes:
                            InHead(token);
                            return;
                    }
                    return;
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Frameset:
                    if (_open.Count == 1)
                        return;
                    Pop();
                    if (_context == null && !IsHtml(CurrentNode, KnownAtoms.Frameset))
                        _mode = InsertionMode.AfterFrameset;
                    return;
                case HtmlTokenKind.EndOfFile:
                    Stop();
                    return;
            }
        }

        /// <summary>The whitespace of a character token inserted, the rest ignored as frameset modes do.</summary>
        private void InsertWhitespaceOnly(HtmlToken token)
        {
            foreach (char c in token.Text)
            {
                if (IsWhitespace(c))
                    InsertCharacters([c]);
            }
        }

        private void AfterFrameset(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character:
                    InsertWhitespaceOnly(token);
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token);
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Html:
                    InBody(token);
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Noframes:
                    InHead(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Html:
                    _mode = InsertionMode.AfterAfterFrameset;
                    return;
                case HtmlTokenKind.EndOfFile:
                    Stop();
                    return;
            }
        }

        private void AfterAfterBody(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Comment:
                    InsertComment(token, _document);
                    return;
                case HtmlTokenKind.Doctype:
                case HtmlTokenKind.Character when IsAllWhitespace(token.Text):
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Html:
                    InBody(token);
                    return;
                case HtmlTokenKind.EndOfFile:
                    Stop();
                    return;
                case HtmlTokenKind.Character:
                    int whitespace = LeadingWhitespace(token.Text);
                    if (whitespace > 0)
                    {
                        ReconstructFormatting();
                        InsertCharacters(token.Text[..whitespace]);
                        token.TextStart += whitespace;
                        token.TextLength -= whitespace;
                    }
                    break;
            }
            _mode = InsertionMode.InBody;
            Reprocess(token);
        }

        private void AfterAfterFrameset(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Comment:
                    InsertComment(token, _document);
                    return;
                case HtmlTokenKind.Doctype:
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Html:
                    InBody(token);
                    return;
                case HtmlTokenKind.Character:
                    foreach (char c in token.Text)
                    {
                        if (IsWhitespace(c))
                        {
                            ReconstructFormatting();
                            InsertCharacters([c]);
                        }
                    }
                    return;
                case HtmlTokenKind.EndOfFile:
                    Stop();
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Noframes:
                    InHead(token);
                    return;
            }
        }

        // ---- foreign content (§13.2.6.5) ----

        private void Foreign(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character:
                    if (IsNull(token))
                    {
                        InsertCharacters("�");
                        return;
                    }
                    // A CDATA section's U+0000 comes within its text.
                    token.TextBuffer.AsSpan(token.TextStart, token.TextLength).Replace('\0', '\uFFFD');
                    InsertCharacters(token.Text);
                    if (!IsAllWhitespace(token.Text))
                        _framesetOk = false;
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token);
                    return;
                case HtmlTokenKind.Doctype:
                    return;
                case HtmlTokenKind.StartTag:
                    if (BreaksOut(token))
                    {
                        while (!(IsMathMLTextIntegrationPoint(CurrentNode) || IsHtmlIntegrationPoint(CurrentNode) || CurrentNode.Namespace == ElementNamespace.Html))
                            Pop();
                        Reprocess(token);
                        return;
                    }
                    ForeignStartTag(token);
                    return;
                case HtmlTokenKind.EndTag:
                    if (token.Name is KnownAtoms.Br or KnownAtoms.P)
                    {
                        while (!(IsMathMLTextIntegrationPoint(CurrentNode) || IsHtmlIntegrationPoint(CurrentNode) || CurrentNode.Namespace == ElementNamespace.Html))
                            Pop();
                        Reprocess(token);
                        return;
                    }
                    if (token.Name == KnownAtoms.Script && CurrentNode.Tag == KnownAtoms.Script && CurrentNode.Namespace == ElementNamespace.Svg)
                    {
                        ScriptEnded = CurrentNode;
                        Pop();
                        return;
                    }
                    ForeignEndTag(token);
                    return;
            }
        }

        /// <summary>The start tags that leave foreign content (§13.2.6.5): HTML's own, and a <c>font</c> with presentational attributes.</summary>
        private static bool BreaksOut(HtmlToken token) => token.Name switch
        {
            KnownAtoms.B or KnownAtoms.Big or KnownAtoms.Blockquote or KnownAtoms.Body or KnownAtoms.Br or KnownAtoms.Center or KnownAtoms.Code
                or KnownAtoms.Dd or KnownAtoms.Div or KnownAtoms.Dl or KnownAtoms.Dt or KnownAtoms.Em or KnownAtoms.Embed or KnownAtoms.H1
                or KnownAtoms.H2 or KnownAtoms.H3 or KnownAtoms.H4 or KnownAtoms.H5 or KnownAtoms.H6 or KnownAtoms.Head or KnownAtoms.Hr
                or KnownAtoms.I or KnownAtoms.Img or KnownAtoms.Li or KnownAtoms.Listing or KnownAtoms.Menu or KnownAtoms.Meta or KnownAtoms.Nobr
                or KnownAtoms.Ol or KnownAtoms.P or KnownAtoms.Pre or KnownAtoms.Ruby or KnownAtoms.S or KnownAtoms.Small or KnownAtoms.Span
                or KnownAtoms.Strong or KnownAtoms.Strike or KnownAtoms.Sub or KnownAtoms.Sup or KnownAtoms.Table or KnownAtoms.Tt or KnownAtoms.U
                or KnownAtoms.Ul or KnownAtoms.Var => true,
            KnownAtoms.Font => token.GetAttribute(KnownAtoms.Color) != null || token.GetAttribute(KnownAtoms.Face) != null || token.GetAttribute(KnownAtoms.Size) != null,
            _ => false,
        };

        private void ForeignStartTag(HtmlToken token)
        {
            ElementNamespace ns = AdjustedCurrentNode.Namespace;
            if (ns == ElementNamespace.MathML)
                ForeignNames.AdjustMathMLAttributes(token, _atoms);
            else if (ns == ElementNamespace.Svg)
            {
                token.Name = ForeignNames.AdjustSvgTagName(token.Name, _atoms);
                ForeignNames.AdjustSvgAttributes(token, _atoms);
            }
            InsertElement(token, ns);
            if (!token.SelfClosing)
                return;
            if (token.Name == KnownAtoms.Script && ns == ElementNamespace.Svg)
                ScriptEnded = CurrentNode;
            Pop();
        }

        private void ForeignEndTag(HtmlToken token)
        {
            int i = _open.Count - 1;
            Element node = _open[i];
            while (true)
            {
                if (i == 0)
                    return;
                if (EqualsIgnoringAsciiCase(node.Tag, token.Name))
                {
                    PopUntil(node);
                    return;
                }
                node = _open[--i];
                if (node.Namespace == ElementNamespace.Html)
                {
                    ProcessInMode(_mode, token);
                    return;
                }
            }
        }

        /// <summary>A foreign element's name, lower-cased, against an end tag's (which the tokenizer lower-cased).</summary>
        private bool EqualsIgnoringAsciiCase(int tag, int lowerTag)
        {
            if (tag == lowerTag)
                return true;
            System.ReadOnlySpan<char> name = _atoms.Span(tag), lower = _atoms.Span(lowerTag);
            if (name.Length != lower.Length)
                return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if ((c is >= 'A' and <= 'Z' ? (char)(c + 0x20) : c) != lower[i])
                    return false;
            }
            return true;
        }
    }
}
