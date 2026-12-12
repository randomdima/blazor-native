using System;
using BlazorNative.Dom;
using static BlazorNative.Html.ElementKinds;

namespace BlazorNative.Html
{
    /// <summary>The insertion modes up to the body, and "text" (WHATWG HTML §13.2.6.4.1–6, 8).</summary>
    internal sealed partial class HtmlTreeBuilder
    {
        private void Initial(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character when SkipLeadingWhitespace(token):
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token, _document);
                    return;
                case HtmlTokenKind.Doctype:
                    Insert(_document, _document.CreateDocumentType(token.Data, token.PublicId, token.SystemId), null);
                    _document.HasDoctype = true;
                    _document.Mode = Quirks.ModeOf(token);
                    _mode = InsertionMode.BeforeHtml;
                    return;
            }
            _document.Mode = DocumentMode.Quirks;
            _mode = InsertionMode.BeforeHtml;
            Reprocess(token);
        }

        private void BeforeHtml(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Doctype:
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token, _document);
                    return;
                case HtmlTokenKind.Character when SkipLeadingWhitespace(token):
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Html:
                    Element html = CreateElement(token, ElementNamespace.Html);
                    _document.InsertBefore(html, null);
                    _open.Add(html);
                    _mode = InsertionMode.BeforeHead;
                    return;
                case HtmlTokenKind.EndTag when token.Name is not (KnownAtoms.Head or KnownAtoms.Body or KnownAtoms.Html or KnownAtoms.Br):
                    return;
            }
            Element root = CreateElement(KnownAtoms.Html, ElementNamespace.Html);
            _document.InsertBefore(root, null);
            _open.Add(root);
            _mode = InsertionMode.BeforeHead;
            Reprocess(token);
        }

        private void BeforeHead(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character when SkipLeadingWhitespace(token):
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token);
                    return;
                case HtmlTokenKind.Doctype:
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Html:
                    InBody(token);
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Head:
                    _head = InsertElement(token);
                    _mode = InsertionMode.InHead;
                    return;
                case HtmlTokenKind.EndTag when token.Name is not (KnownAtoms.Head or KnownAtoms.Body or KnownAtoms.Html or KnownAtoms.Br):
                    return;
            }
            _head = InsertElement(KnownAtoms.Head);
            _mode = InsertionMode.InHead;
            Reprocess(token);
        }

        private void InHead(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character when InsertLeadingWhitespace(token):
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token);
                    return;
                case HtmlTokenKind.Doctype:
                    return;
                case HtmlTokenKind.StartTag:
                    switch (token.Name)
                    {
                        case KnownAtoms.Html:
                            InBody(token);
                            return;
                        case KnownAtoms.Base or KnownAtoms.Basefont or KnownAtoms.Bgsound or KnownAtoms.Link:
                            InsertElement(token);
                            Pop();
                            return;
                        case KnownAtoms.Meta:
                            Element meta = InsertElement(token);
                            Pop();
                            DeclaredEncoding(meta);
                            return;
                        case KnownAtoms.Title:
                            TextElement(token, TokenizerState.Rcdata);
                            return;
                        case KnownAtoms.Noscript when Scripting:
                        case KnownAtoms.Noframes or KnownAtoms.Style:
                            TextElement(token, TokenizerState.Rawtext);
                            return;
                        case KnownAtoms.Noscript:
                            InsertElement(token);
                            _mode = InsertionMode.InHeadNoscript;
                            return;
                        case KnownAtoms.Script:
                            InsertElement(token);
                            _tokenizer.State = TokenizerState.ScriptData;
                            _originalMode = _mode;
                            _mode = InsertionMode.Text;
                            return;
                        case KnownAtoms.Template:
                            InsertMarker();
                            _framesetOk = false;
                            _mode = InsertionMode.InTemplate;
                            _templateModes.Add(InsertionMode.InTemplate);
                            InsertElement(token);
                            return;
                        case KnownAtoms.Head:
                            return;
                    }
                    break;
                case HtmlTokenKind.EndTag:
                    switch (token.Name)
                    {
                        case KnownAtoms.Head:
                            Pop();
                            _mode = InsertionMode.AfterHead;
                            return;
                        case KnownAtoms.Body or KnownAtoms.Html or KnownAtoms.Br:
                            break;
                        case KnownAtoms.Template:
                            EndTemplate();
                            return;
                        default:
                            return;
                    }
                    break;
            }
            Pop();
            _mode = InsertionMode.AfterHead;
            Reprocess(token);
        }

        /// <summary>An end tag "template" (§13.2.6.4.4).</summary>
        private void EndTemplate()
        {
            if (!IsOpen(KnownAtoms.Template))
                return;
            GenerateImpliedEndTagsThoroughly();
            PopUntil(KnownAtoms.Template);
            ClearFormattingToLastMarker();
            _templateModes.RemoveAt(_templateModes.Count - 1);
            ResetInsertionMode();
        }

        /// <summary>
        /// A <c>meta</c>'s encoding (§13.2.6.4.4): its <c>charset</c>, or the charset of a Content-Type <c>http-equiv</c>'s
        /// <c>content</c>, given to the parser, which changes to it while its confidence is tentative.
        /// </summary>
        private void DeclaredEncoding(Element meta)
        {
            if (EncodingDeclared == null)
                return;
            if (meta.GetAttribute(KnownAtoms.Charset) is { } charset)
                EncodingDeclared(charset);
            else if (meta.GetAttribute(KnownAtoms.HttpEquiv) is { } equiv && equiv.Equals("content-type", StringComparison.OrdinalIgnoreCase)
                     && meta.GetAttribute(KnownAtoms.Content) is { } content && EncodingSniffer.CharsetOfContentType(content) is { } declared)
                EncodingDeclared(declared);
        }

        /// <summary>The generic raw text and RCDATA element parsing algorithms (§13.2.6.2).</summary>
        private void TextElement(HtmlToken token, TokenizerState state)
        {
            InsertElement(token);
            _tokenizer.State = state;
            _originalMode = _mode;
            _mode = InsertionMode.Text;
        }

        private void InHeadNoscript(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Doctype:
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Html:
                    InBody(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Noscript:
                    Pop();
                    _mode = InsertionMode.InHead;
                    return;
                case HtmlTokenKind.Character:
                    int whitespace = LeadingWhitespace(token.Text);
                    if (whitespace > 0)
                    {
                        InsertCharacters(token.Text[..whitespace]);
                        token.TextStart += whitespace;
                        token.TextLength -= whitespace;
                    }
                    if (token.TextLength == 0)
                        return;
                    break;
                case HtmlTokenKind.Comment:
                case HtmlTokenKind.StartTag when token.Name is KnownAtoms.Basefont or KnownAtoms.Bgsound or KnownAtoms.Link or KnownAtoms.Meta or KnownAtoms.Noframes or KnownAtoms.Style:
                    InHead(token);
                    return;
                case HtmlTokenKind.StartTag when token.Name is KnownAtoms.Head or KnownAtoms.Noscript:
                    return;
                case HtmlTokenKind.EndTag when token.Name != KnownAtoms.Br:
                    return;
            }
            Pop();
            _mode = InsertionMode.InHead;
            Reprocess(token);
        }

        private void AfterHead(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character when InsertLeadingWhitespace(token):
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token);
                    return;
                case HtmlTokenKind.Doctype:
                    return;
                case HtmlTokenKind.StartTag:
                    switch (token.Name)
                    {
                        case KnownAtoms.Html:
                            InBody(token);
                            return;
                        case KnownAtoms.Body:
                            InsertElement(token);
                            _framesetOk = false;
                            _mode = InsertionMode.InBody;
                            return;
                        case KnownAtoms.Frameset:
                            InsertElement(token);
                            _mode = InsertionMode.InFrameset;
                            return;
                        case KnownAtoms.Base or KnownAtoms.Basefont or KnownAtoms.Bgsound or KnownAtoms.Link or KnownAtoms.Meta or KnownAtoms.Noframes
                            or KnownAtoms.Script or KnownAtoms.Style or KnownAtoms.Template or KnownAtoms.Title:
                            Element head = _head;
                            _open.Add(head);
                            InHead(token);
                            RemoveFromStack(head);
                            return;
                        case KnownAtoms.Head:
                            return;
                    }
                    break;
                case HtmlTokenKind.EndTag:
                    if (token.Name == KnownAtoms.Template)
                    {
                        InHead(token);
                        return;
                    }
                    if (token.Name is not (KnownAtoms.Body or KnownAtoms.Html or KnownAtoms.Br))
                        return;
                    break;
            }
            InsertElement(KnownAtoms.Body);
            _framesetOk = true;
            _mode = InsertionMode.InBody;
            Reprocess(token);
        }

        private void Text(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character:
                    InsertCharacters(token.Text);
                    return;
                case HtmlTokenKind.EndOfFile:
                    Pop();
                    _mode = _originalMode;
                    Reprocess(token);
                    return;
                case HtmlTokenKind.EndTag:
                    Element current = CurrentNode;
                    Pop();
                    _mode = _originalMode;
                    if (token.Name == KnownAtoms.Script && IsHtml(current, KnownAtoms.Script))
                        ScriptEnded = current;
                    return;
            }
        }
    }
}
