using System;
using BlazorNative.Dom;
using static BlazorNative.Html.ElementKinds;

namespace BlazorNative.Html
{
    /// <summary>Tables' insertion modes (WHATWG HTML §13.2.6.4.9–15).</summary>
    internal sealed partial class HtmlTreeBuilder
    {
        private void InTable(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.Character when CurrentNode.Namespace == ElementNamespace.Html
                                                  && CurrentNode.Tag is KnownAtoms.Table or KnownAtoms.Tbody or KnownAtoms.Template or KnownAtoms.Tfoot or KnownAtoms.Thead or KnownAtoms.Tr:
                    _tableText.Clear();
                    _tableTextHasContent = false;
                    _originalMode = _mode;
                    _mode = InsertionMode.InTableText;
                    Reprocess(token);
                    return;
                case HtmlTokenKind.Comment:
                    InsertComment(token);
                    return;
                case HtmlTokenKind.Doctype:
                    return;
                case HtmlTokenKind.StartTag:
                    switch (token.Name)
                    {
                        case KnownAtoms.Caption:
                            ClearStackToTableContext();
                            InsertMarker();
                            InsertElement(token);
                            _mode = InsertionMode.InCaption;
                            return;
                        case KnownAtoms.Colgroup:
                            ClearStackToTableContext();
                            InsertElement(token);
                            _mode = InsertionMode.InColumnGroup;
                            return;
                        case KnownAtoms.Col:
                            ClearStackToTableContext();
                            InsertElement(KnownAtoms.Colgroup);
                            _mode = InsertionMode.InColumnGroup;
                            Reprocess(token);
                            return;
                        case KnownAtoms.Tbody or KnownAtoms.Tfoot or KnownAtoms.Thead:
                            ClearStackToTableContext();
                            InsertElement(token);
                            _mode = InsertionMode.InTableBody;
                            return;
                        case KnownAtoms.Td or KnownAtoms.Th or KnownAtoms.Tr:
                            ClearStackToTableContext();
                            InsertElement(KnownAtoms.Tbody);
                            _mode = InsertionMode.InTableBody;
                            Reprocess(token);
                            return;
                        case KnownAtoms.Table:
                            if (!InScope(KnownAtoms.Table, Scope.Table))
                                return;
                            PopUntil(KnownAtoms.Table);
                            ResetInsertionMode();
                            Reprocess(token);
                            return;
                        case KnownAtoms.Style or KnownAtoms.Script or KnownAtoms.Template:
                            InHead(token);
                            return;
                        case KnownAtoms.Input when string.Equals(token.GetAttribute(KnownAtoms.Type), "hidden", StringComparison.OrdinalIgnoreCase):
                            InsertElement(token);
                            Pop();
                            return;
                        case KnownAtoms.Form:
                            if (_form != null || IsOpen(KnownAtoms.Template))
                                return;
                            _form = InsertElement(token);
                            Pop();
                            return;
                    }
                    break;
                case HtmlTokenKind.EndTag:
                    switch (token.Name)
                    {
                        case KnownAtoms.Table:
                            if (!InScope(KnownAtoms.Table, Scope.Table))
                                return;
                            PopUntil(KnownAtoms.Table);
                            ResetInsertionMode();
                            return;
                        case KnownAtoms.Body or KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Html or KnownAtoms.Tbody
                            or KnownAtoms.Td or KnownAtoms.Tfoot or KnownAtoms.Th or KnownAtoms.Thead or KnownAtoms.Tr:
                            return;
                        case KnownAtoms.Template:
                            InHead(token);
                            return;
                    }
                    break;
                case HtmlTokenKind.EndOfFile:
                    InBody(token);
                    return;
            }
            InBodyFostered(token);
        }

        /// <summary>In table's "anything else": the token in body, foster parenting on.</summary>
        private void InBodyFostered(HtmlToken token)
        {
            _fosterParenting = true;
            InBody(token);
            _fosterParenting = false;
        }

        private void ClearStackToTableContext()
        {
            while (!(CurrentNode.Namespace == ElementNamespace.Html && CurrentNode.Tag is KnownAtoms.Table or KnownAtoms.Template or KnownAtoms.Html))
                Pop();
        }

        private void ClearStackToTableBodyContext()
        {
            while (!(CurrentNode.Namespace == ElementNamespace.Html
                     && CurrentNode.Tag is KnownAtoms.Tbody or KnownAtoms.Tfoot or KnownAtoms.Thead or KnownAtoms.Template or KnownAtoms.Html))
                Pop();
        }

        private void ClearStackToTableRowContext()
        {
            while (!(CurrentNode.Namespace == ElementNamespace.Html && CurrentNode.Tag is KnownAtoms.Tr or KnownAtoms.Template or KnownAtoms.Html))
                Pop();
        }

        /// <summary>In table text (§13.2.6.4.10): text gathered until another token says where it goes, fostered when it is not all whitespace.</summary>
        private void InTableText(HtmlToken token)
        {
            if (token.Kind == HtmlTokenKind.Character)
            {
                if (IsNull(token))
                    return;
                _tableText.Append(token.Text);
                _tableTextHasContent |= !IsAllWhitespace(token.Text);
                return;
            }
            if (_tableText.Length > 0)
            {
                string text = _tableText.ToString();
                _tableText.Clear();
                if (_tableTextHasContent)
                {
                    _fosterParenting = true;
                    ReconstructFormatting();
                    InsertCharacters(text);
                    _framesetOk = false;
                    _fosterParenting = false;
                }
                else
                    InsertCharacters(text);
                FlushPendingText();
            }
            _mode = _originalMode;
            Reprocess(token);
        }

        private void InCaption(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Caption:
                    CloseCaption();
                    return;
                case HtmlTokenKind.StartTag when token.Name is KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Tbody
                    or KnownAtoms.Td or KnownAtoms.Tfoot or KnownAtoms.Th or KnownAtoms.Thead or KnownAtoms.Tr:
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Table:
                    if (CloseCaption())
                        Reprocess(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name is KnownAtoms.Body or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Html
                    or KnownAtoms.Tbody or KnownAtoms.Td or KnownAtoms.Tfoot or KnownAtoms.Th or KnownAtoms.Thead or KnownAtoms.Tr:
                    return;
            }
            InBody(token);
        }

        private bool CloseCaption()
        {
            if (!InScope(KnownAtoms.Caption, Scope.Table))
                return false;
            GenerateImpliedEndTags();
            PopUntil(KnownAtoms.Caption);
            ClearFormattingToLastMarker();
            _mode = InsertionMode.InTable;
            return true;
        }

        private void InColumnGroup(HtmlToken token)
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
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Html:
                    InBody(token);
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Col:
                    InsertElement(token);
                    Pop();
                    return;
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Colgroup:
                    if (IsHtml(CurrentNode, KnownAtoms.Colgroup))
                    {
                        Pop();
                        _mode = InsertionMode.InTable;
                    }
                    return;
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Col:
                    return;
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Template:
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Template:
                    InHead(token);
                    return;
                case HtmlTokenKind.EndOfFile:
                    InBody(token);
                    return;
            }
            if (!IsHtml(CurrentNode, KnownAtoms.Colgroup))
                return;
            Pop();
            _mode = InsertionMode.InTable;
            Reprocess(token);
        }

        private void InTableBody(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.StartTag when token.Name == KnownAtoms.Tr:
                    ClearStackToTableBodyContext();
                    InsertElement(token);
                    _mode = InsertionMode.InRow;
                    return;
                case HtmlTokenKind.StartTag when token.Name is KnownAtoms.Th or KnownAtoms.Td:
                    ClearStackToTableBodyContext();
                    InsertElement(KnownAtoms.Tr);
                    _mode = InsertionMode.InRow;
                    Reprocess(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name is KnownAtoms.Tbody or KnownAtoms.Tfoot or KnownAtoms.Thead:
                    if (!InScope(token.Name, Scope.Table))
                        return;
                    ClearStackToTableBodyContext();
                    Pop();
                    _mode = InsertionMode.InTable;
                    return;
                case HtmlTokenKind.StartTag when token.Name is KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Tbody
                    or KnownAtoms.Tfoot or KnownAtoms.Thead:
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Table:
                    if (!InScope(KnownAtoms.Tbody, Scope.Table) && !InScope(KnownAtoms.Thead, Scope.Table) && !InScope(KnownAtoms.Tfoot, Scope.Table))
                        return;
                    ClearStackToTableBodyContext();
                    Pop();
                    _mode = InsertionMode.InTable;
                    Reprocess(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name is KnownAtoms.Body or KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup
                    or KnownAtoms.Html or KnownAtoms.Td or KnownAtoms.Th or KnownAtoms.Tr:
                    return;
            }
            InTable(token);
        }

        private void InRow(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.StartTag when token.Name is KnownAtoms.Th or KnownAtoms.Td:
                    ClearStackToTableRowContext();
                    InsertElement(token);
                    _mode = InsertionMode.InCell;
                    InsertMarker();
                    return;
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Tr:
                    CloseRow();
                    return;
                case HtmlTokenKind.StartTag when token.Name is KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Tbody
                    or KnownAtoms.Tfoot or KnownAtoms.Thead or KnownAtoms.Tr:
                case HtmlTokenKind.EndTag when token.Name == KnownAtoms.Table:
                    if (CloseRow())
                        Reprocess(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name is KnownAtoms.Tbody or KnownAtoms.Tfoot or KnownAtoms.Thead:
                    if (!InScope(token.Name, Scope.Table))
                        return;
                    if (CloseRow())
                        Reprocess(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name is KnownAtoms.Body or KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup
                    or KnownAtoms.Html or KnownAtoms.Td or KnownAtoms.Th:
                    return;
            }
            InTable(token);
        }

        private bool CloseRow()
        {
            if (!InScope(KnownAtoms.Tr, Scope.Table))
                return false;
            ClearStackToTableRowContext();
            Pop();
            _mode = InsertionMode.InTableBody;
            return true;
        }

        private void InCell(HtmlToken token)
        {
            switch (token.Kind)
            {
                case HtmlTokenKind.EndTag when token.Name is KnownAtoms.Td or KnownAtoms.Th:
                    if (!InScope(token.Name, Scope.Table))
                        return;
                    GenerateImpliedEndTags();
                    PopUntil(token.Name);
                    ClearFormattingToLastMarker();
                    _mode = InsertionMode.InRow;
                    return;
                case HtmlTokenKind.StartTag when token.Name is KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Tbody
                    or KnownAtoms.Td or KnownAtoms.Tfoot or KnownAtoms.Th or KnownAtoms.Thead or KnownAtoms.Tr:
                    if (!InScope(KnownAtoms.Td, Scope.Table) && !InScope(KnownAtoms.Th, Scope.Table))
                        return;
                    CloseCell();
                    Reprocess(token);
                    return;
                case HtmlTokenKind.EndTag when token.Name is KnownAtoms.Body or KnownAtoms.Caption or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Html:
                    return;
                case HtmlTokenKind.EndTag when token.Name is KnownAtoms.Table or KnownAtoms.Tbody or KnownAtoms.Tfoot or KnownAtoms.Thead or KnownAtoms.Tr:
                    if (!InScope(token.Name, Scope.Table))
                        return;
                    CloseCell();
                    Reprocess(token);
                    return;
            }
            InBody(token);
        }

        private void CloseCell()
        {
            GenerateImpliedEndTags();
            while (_open.Count > 0)
            {
                Element popped = CurrentNode;
                Pop();
                if (popped.Namespace == ElementNamespace.Html && popped.Tag is KnownAtoms.Td or KnownAtoms.Th)
                    break;
            }
            ClearFormattingToLastMarker();
            _mode = InsertionMode.InRow;
        }
    }
}
