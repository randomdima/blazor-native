using System;
using BlazorNative.Dom;
using static BlazorNative.Html.ElementKinds;

namespace BlazorNative.Html
{
    /// <summary>The "in body" insertion mode (WHATWG HTML §13.2.6.4.7).</summary>
    internal sealed partial class HtmlTreeBuilder
    {
        private void InBody(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character:
                    if (IsNull(token))
                        return;
                    ReconstructFormatting();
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
                    InBodyStartTag(token);
                    return;
                case HtmlTokenKind.EndTag:
                    InBodyEndTag(token);
                    return;
                case HtmlTokenKind.EndOfFile:
                    if (_templateModes.Count > 0)
                        InTemplate(token);
                    else
                        Stop();
                    return;
            }
        }

        private void InBodyStartTag(HtmlToken token)
        {
            switch (token.Name)
            {
                case KnownAtoms.Html:
                    if (!IsOpen(KnownAtoms.Template))
                        AddMissingAttributes(_open[0], token);
                    return;
                case KnownAtoms.Base or KnownAtoms.Basefont or KnownAtoms.Bgsound or KnownAtoms.Link or KnownAtoms.Meta or KnownAtoms.Noframes
                    or KnownAtoms.Script or KnownAtoms.Style or KnownAtoms.Template or KnownAtoms.Title:
                    InHead(token);
                    return;
                case KnownAtoms.Body:
                    if (_open.Count == 1 || !IsHtml(_open[1], KnownAtoms.Body) || IsOpen(KnownAtoms.Template))
                        return;
                    _framesetOk = false;
                    AddMissingAttributes(_open[1], token);
                    return;
                case KnownAtoms.Frameset:
                    if (_open.Count == 1 || !IsHtml(_open[1], KnownAtoms.Body) || !_framesetOk)
                        return;
                    _open[1].Parent?.RemoveChild(_open[1]);
                    while (_open.Count > 1)
                        Pop();
                    InsertElement(token);
                    _mode = InsertionMode.InFrameset;
                    return;
                case KnownAtoms.Address or KnownAtoms.Article or KnownAtoms.Aside or KnownAtoms.Blockquote or KnownAtoms.Center or KnownAtoms.Details
                    or KnownAtoms.Dialog or KnownAtoms.Dir or KnownAtoms.Div or KnownAtoms.Dl or KnownAtoms.Fieldset or KnownAtoms.Figcaption
                    or KnownAtoms.Figure or KnownAtoms.Footer or KnownAtoms.Header or KnownAtoms.Hgroup or KnownAtoms.Main or KnownAtoms.Menu
                    or KnownAtoms.Nav or KnownAtoms.Ol or KnownAtoms.P or KnownAtoms.Search or KnownAtoms.Section or KnownAtoms.Summary or KnownAtoms.Ul:
                    ClosePInButtonScope();
                    InsertElement(token);
                    return;
                case KnownAtoms.H1 or KnownAtoms.H2 or KnownAtoms.H3 or KnownAtoms.H4 or KnownAtoms.H5 or KnownAtoms.H6:
                    ClosePInButtonScope();
                    if (CurrentNode.Namespace == ElementNamespace.Html && IsHeading(CurrentNode.Tag))
                        Pop();
                    InsertElement(token);
                    return;
                case KnownAtoms.Pre or KnownAtoms.Listing:
                    ClosePInButtonScope();
                    InsertElement(token);
                    _skipNewline = true;
                    _framesetOk = false;
                    return;
                case KnownAtoms.Form:
                    if (_form != null && !IsOpen(KnownAtoms.Template))
                        return;
                    ClosePInButtonScope();
                    Element form = InsertElement(token);
                    if (!IsOpen(KnownAtoms.Template))
                        _form = form;
                    return;
                case KnownAtoms.Li:
                case KnownAtoms.Dd or KnownAtoms.Dt:
                    ListItem(token);
                    return;
                case KnownAtoms.Plaintext:
                    ClosePInButtonScope();
                    InsertElement(token);
                    _tokenizer.State = TokenizerState.Plaintext;
                    return;
                case KnownAtoms.Button:
                    if (InScope(KnownAtoms.Button))
                    {
                        GenerateImpliedEndTags();
                        PopUntil(KnownAtoms.Button);
                    }
                    ReconstructFormatting();
                    InsertElement(token);
                    _framesetOk = false;
                    return;
                case KnownAtoms.A:
                    for (int i = _formatting.Count - 1; i >= 0 && !_formatting[i].IsMarker; i--)
                    {
                        if (_formatting[i].Element.Tag == KnownAtoms.A)
                        {
                            Element existing = _formatting[i].Element;
                            AdoptionAgency(_fake.AsTag(HtmlTokenKind.EndTag, KnownAtoms.A));
                            int index = FormattingIndexOf(existing);
                            if (index >= 0)
                                _formatting.RemoveAt(index);
                            RemoveFromStack(existing);
                            break;
                        }
                    }
                    ReconstructFormatting();
                    PushFormatting(InsertElement(token), token);
                    return;
                case KnownAtoms.B or KnownAtoms.Big or KnownAtoms.Code or KnownAtoms.Em or KnownAtoms.Font or KnownAtoms.I or KnownAtoms.S
                    or KnownAtoms.Small or KnownAtoms.Strike or KnownAtoms.Strong or KnownAtoms.Tt or KnownAtoms.U:
                    ReconstructFormatting();
                    PushFormatting(InsertElement(token), token);
                    return;
                case KnownAtoms.Nobr:
                    ReconstructFormatting();
                    if (InScope(KnownAtoms.Nobr))
                    {
                        AdoptionAgency(_fake.AsTag(HtmlTokenKind.EndTag, KnownAtoms.Nobr));
                        ReconstructFormatting();
                    }
                    PushFormatting(InsertElement(token), token);
                    return;
                case KnownAtoms.Applet or KnownAtoms.Marquee or KnownAtoms.Object:
                    ReconstructFormatting();
                    InsertElement(token);
                    InsertMarker();
                    _framesetOk = false;
                    return;
                case KnownAtoms.Table:
                    if (_document.Mode != DocumentMode.Quirks)
                        ClosePInButtonScope();
                    InsertElement(token);
                    _framesetOk = false;
                    _mode = InsertionMode.InTable;
                    return;
                case KnownAtoms.Area or KnownAtoms.Br or KnownAtoms.Embed or KnownAtoms.Img or KnownAtoms.Keygen or KnownAtoms.Wbr:
                    ReconstructFormatting();
                    InsertElement(token);
                    Pop();
                    _framesetOk = false;
                    return;
                case KnownAtoms.Image:
                    token.Name = KnownAtoms.Img;
                    Reprocess(token);
                    return;
                case KnownAtoms.Input:
                    if (_context != null && IsHtml(_context, KnownAtoms.Select))
                        return;
                    if (InScope(KnownAtoms.Select))
                        PopUntil(KnownAtoms.Select);
                    ReconstructFormatting();
                    InsertElement(token);
                    Pop();
                    if (!string.Equals(token.GetAttribute(KnownAtoms.Type), "hidden", StringComparison.OrdinalIgnoreCase))
                        _framesetOk = false;
                    return;
                case KnownAtoms.Param or KnownAtoms.Source or KnownAtoms.Track:
                    InsertElement(token);
                    Pop();
                    return;
                case KnownAtoms.Hr:
                    ClosePInButtonScope();
                    if (InScope(KnownAtoms.Select))
                        GenerateImpliedEndTags();
                    InsertElement(token);
                    Pop();
                    _framesetOk = false;
                    return;
                case KnownAtoms.Textarea:
                    InsertElement(token);
                    _skipNewline = true;
                    _tokenizer.State = TokenizerState.Rcdata;
                    _originalMode = _mode;
                    _framesetOk = false;
                    _mode = InsertionMode.Text;
                    return;
                case KnownAtoms.Xmp:
                    ClosePInButtonScope();
                    ReconstructFormatting();
                    _framesetOk = false;
                    TextElement(token, TokenizerState.Rawtext);
                    return;
                case KnownAtoms.Iframe:
                    _framesetOk = false;
                    TextElement(token, TokenizerState.Rawtext);
                    return;
                case KnownAtoms.Noembed:
                case KnownAtoms.Noscript when Scripting:
                    TextElement(token, TokenizerState.Rawtext);
                    return;
                case KnownAtoms.Select:
                    if (_context != null && IsHtml(_context, KnownAtoms.Select))
                        return;
                    if (InScope(KnownAtoms.Select))
                    {
                        PopUntil(KnownAtoms.Select);
                        return;
                    }
                    ReconstructFormatting();
                    InsertElement(token);
                    _framesetOk = false;
                    return;
                case KnownAtoms.Option:
                    if (InScope(KnownAtoms.Select))
                        GenerateImpliedEndTags(KnownAtoms.Optgroup);
                    else if (IsHtml(CurrentNode, KnownAtoms.Option))
                        Pop();
                    ReconstructFormatting();
                    InsertElement(token);
                    return;
                case KnownAtoms.Optgroup:
                    if (InScope(KnownAtoms.Select))
                        GenerateImpliedEndTags();
                    else if (IsHtml(CurrentNode, KnownAtoms.Option))
                        Pop();
                    ReconstructFormatting();
                    InsertElement(token);
                    return;
                case KnownAtoms.Rb or KnownAtoms.Rtc:
                    if (InScope(KnownAtoms.Ruby))
                        GenerateImpliedEndTags();
                    InsertElement(token);
                    return;
                case KnownAtoms.Rp or KnownAtoms.Rt:
                    if (InScope(KnownAtoms.Ruby))
                        GenerateImpliedEndTags(KnownAtoms.Rtc);
                    InsertElement(token);
                    return;
                case KnownAtoms.Math:
                    ReconstructFormatting();
                    ForeignNames.AdjustMathMLAttributes(token, _atoms);
                    InsertElement(token, ElementNamespace.MathML);
                    if (token.SelfClosing)
                        Pop();
                    return;
                case KnownAtoms.Svg:
                    ReconstructFormatting();
                    ForeignNames.AdjustSvgAttributes(token, _atoms);
                    InsertElement(token, ElementNamespace.Svg);
                    if (token.SelfClosing)
                        Pop();
                    return;
                case KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Frame or KnownAtoms.Head or KnownAtoms.Tbody
                    or KnownAtoms.Td or KnownAtoms.Tfoot or KnownAtoms.Th or KnownAtoms.Thead or KnownAtoms.Tr:
                    return;
                default:
                    ReconstructFormatting();
                    InsertElement(token);
                    return;
            }
        }

        /// <summary>An <c>li</c>, <c>dd</c> or <c>dt</c> start tag: the open item it ends closed first.</summary>
        private void ListItem(HtmlToken token)
        {
            _framesetOk = false;
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                Element node = _open[i];
                int closes = token.Name == KnownAtoms.Li
                    ? (IsHtml(node, KnownAtoms.Li) ? KnownAtoms.Li : AtomTable.None)
                    : IsHtml(node, KnownAtoms.Dd) ? KnownAtoms.Dd : IsHtml(node, KnownAtoms.Dt) ? KnownAtoms.Dt : AtomTable.None;
                if (closes != AtomTable.None)
                {
                    GenerateImpliedEndTags(closes);
                    PopUntil(closes);
                    break;
                }
                if (IsSpecial(node) && !(node.Namespace == ElementNamespace.Html && node.Tag is KnownAtoms.Address or KnownAtoms.Div or KnownAtoms.P))
                    break;
            }
            ClosePInButtonScope();
            InsertElement(token);
        }

        /// <summary>The token's attributes that <paramref name="element"/> lacks, added (a second <c>html</c> or <c>body</c> tag).</summary>
        private static void AddMissingAttributes(Element element, HtmlToken token)
        {
            for (int i = 0; i < token.AttributeCount; i++)
            {
                if (element.GetAttribute(token.AttributeNames[i]) == null)
                    element.SetAttribute(token.AttributeNames[i], token.AttributeValues[i]);
            }
        }

        private void InBodyEndTag(HtmlToken token)
        {
            switch (token.Name)
            {
                case KnownAtoms.Template:
                    InHead(token);
                    return;
                case KnownAtoms.Body:
                    if (InScope(KnownAtoms.Body))
                        _mode = InsertionMode.AfterBody;
                    return;
                case KnownAtoms.Html:
                    if (!InScope(KnownAtoms.Body))
                        return;
                    _mode = InsertionMode.AfterBody;
                    Reprocess(token);
                    return;
                case KnownAtoms.Address or KnownAtoms.Article or KnownAtoms.Aside or KnownAtoms.Blockquote or KnownAtoms.Button or KnownAtoms.Center
                    or KnownAtoms.Details or KnownAtoms.Dialog or KnownAtoms.Dir or KnownAtoms.Div or KnownAtoms.Dl or KnownAtoms.Fieldset
                    or KnownAtoms.Figcaption or KnownAtoms.Figure or KnownAtoms.Footer or KnownAtoms.Header or KnownAtoms.Hgroup or KnownAtoms.Listing
                    or KnownAtoms.Main or KnownAtoms.Menu or KnownAtoms.Nav or KnownAtoms.Ol or KnownAtoms.Pre or KnownAtoms.Search or KnownAtoms.Section
                    or KnownAtoms.Select or KnownAtoms.Summary or KnownAtoms.Ul:
                    if (!InScope(token.Name))
                        return;
                    GenerateImpliedEndTags();
                    PopUntil(token.Name);
                    return;
                case KnownAtoms.Form:
                    if (!IsOpen(KnownAtoms.Template))
                    {
                        Element node = _form;
                        _form = null;
                        if (node == null || !InScope(node))
                            return;
                        GenerateImpliedEndTags();
                        RemoveFromStack(node);
                        return;
                    }
                    if (!InScope(KnownAtoms.Form))
                        return;
                    GenerateImpliedEndTags();
                    PopUntil(KnownAtoms.Form);
                    return;
                case KnownAtoms.P:
                    if (!InScope(KnownAtoms.P, Scope.Button))
                        InsertElement(KnownAtoms.P);
                    ClosePElement();
                    return;
                case KnownAtoms.Li:
                    if (!InScope(KnownAtoms.Li, Scope.ListItem))
                        return;
                    GenerateImpliedEndTags(KnownAtoms.Li);
                    PopUntil(KnownAtoms.Li);
                    return;
                case KnownAtoms.Dd or KnownAtoms.Dt:
                    if (!InScope(token.Name))
                        return;
                    GenerateImpliedEndTags(token.Name);
                    PopUntil(token.Name);
                    return;
                case KnownAtoms.H1 or KnownAtoms.H2 or KnownAtoms.H3 or KnownAtoms.H4 or KnownAtoms.H5 or KnownAtoms.H6:
                    if (!HeadingInScope())
                        return;
                    GenerateImpliedEndTags();
                    PopUntilHeading();
                    return;
                case KnownAtoms.A or KnownAtoms.B or KnownAtoms.Big or KnownAtoms.Code or KnownAtoms.Em or KnownAtoms.Font or KnownAtoms.I
                    or KnownAtoms.Nobr or KnownAtoms.S or KnownAtoms.Small or KnownAtoms.Strike or KnownAtoms.Strong or KnownAtoms.Tt or KnownAtoms.U:
                    AdoptionAgency(token);
                    return;
                case KnownAtoms.Applet or KnownAtoms.Marquee or KnownAtoms.Object:
                    if (!InScope(token.Name))
                        return;
                    GenerateImpliedEndTags();
                    PopUntil(token.Name);
                    ClearFormattingToLastMarker();
                    return;
                case KnownAtoms.Br:
                    token.Kind = HtmlTokenKind.StartTag;
                    token.AttributeCount = 0;
                    token.SelfClosing = false;
                    InBodyStartTag(token);
                    return;
                default:
                    AnyOtherEndTag(token);
                    return;
            }
        }
    }
}
