namespace BlazorNative.Html
{
    /// <summary>Markup declarations: comments, bogus comments, the doctype and CDATA's opening (WHATWG HTML §13.2.5.41–68).</summary>
    internal sealed partial class HtmlTokenizer
    {
        private bool EmitComment()
        {
            _state = TokenizerState.Data;
            _token.Kind = HtmlTokenKind.Comment;
            _token.Data = _value.ToString();
            _value.Clear();
            return true;
        }

        private bool CommentStates()
        {
            while (true)
            {
                if (_state == TokenizerState.MarkupDeclarationOpen)
                    return MarkupDeclarationOpenState();
                int c = Read();
                switch (_state)
                {
                    case TokenizerState.BogusComment:
                        if (c == '>')
                            return EmitComment();
                        if (c == Eof)
                        {
                            Unread();
                            return EmitComment();
                        }
                        _value.Append(c == '\0' ? '�' : (char)c);
                        break;

                    case TokenizerState.CommentStart:
                        if (c == '-')
                            _state = TokenizerState.CommentStartDash;
                        else if (c == '>')
                        {
                            Error();
                            return EmitComment();
                        }
                        else
                        {
                            Unread();
                            _state = TokenizerState.Comment;
                        }
                        break;

                    case TokenizerState.CommentStartDash:
                        if (c == '-')
                            _state = TokenizerState.CommentEnd;
                        else if (c == '>')
                        {
                            Error();
                            return EmitComment();
                        }
                        else if (c == Eof)
                            return CommentAtEof();
                        else
                        {
                            _value.Append('-');
                            Unread();
                            _state = TokenizerState.Comment;
                        }
                        break;

                    case TokenizerState.Comment:
                        if (c == '<')
                        {
                            _value.Append('<');
                            _state = TokenizerState.CommentLessThan;
                        }
                        else if (c == '-')
                            _state = TokenizerState.CommentEndDash;
                        else if (c == '\0')
                        {
                            Error();
                            _value.Append('�');
                        }
                        else if (c == Eof)
                            return CommentAtEof();
                        else
                            _value.Append((char)c);
                        break;

                    case TokenizerState.CommentLessThan:
                        if (c == '!')
                        {
                            _value.Append('!');
                            _state = TokenizerState.CommentLessThanBang;
                        }
                        else if (c == '<')
                            _value.Append('<');
                        else
                        {
                            Unread();
                            _state = TokenizerState.Comment;
                        }
                        break;

                    case TokenizerState.CommentLessThanBang:
                        if (c == '-')
                            _state = TokenizerState.CommentLessThanBangDash;
                        else
                        {
                            Unread();
                            _state = TokenizerState.Comment;
                        }
                        break;

                    case TokenizerState.CommentLessThanBangDash:
                        if (c == '-')
                            _state = TokenizerState.CommentLessThanBangDashDash;
                        else
                        {
                            Unread();
                            _state = TokenizerState.CommentEndDash;
                        }
                        break;

                    case TokenizerState.CommentLessThanBangDashDash:
                        if (c is not ('>' or Eof))
                            Error();
                        Unread();
                        _state = TokenizerState.CommentEnd;
                        break;

                    case TokenizerState.CommentEndDash:
                        if (c == '-')
                            _state = TokenizerState.CommentEnd;
                        else if (c == Eof)
                            return CommentAtEof();
                        else
                        {
                            _value.Append('-');
                            Unread();
                            _state = TokenizerState.Comment;
                        }
                        break;

                    case TokenizerState.CommentEnd:
                        if (c == '>')
                            return EmitComment();
                        if (c == '!')
                            _state = TokenizerState.CommentEndBang;
                        else if (c == '-')
                            _value.Append('-');
                        else if (c == Eof)
                            return CommentAtEof();
                        else
                        {
                            _value.Append("--");
                            Unread();
                            _state = TokenizerState.Comment;
                        }
                        break;

                    case TokenizerState.CommentEndBang:
                        if (c == '-')
                        {
                            _value.Append("--!");
                            _state = TokenizerState.CommentEndDash;
                        }
                        else if (c == '>')
                        {
                            Error();
                            return EmitComment();
                        }
                        else if (c == Eof)
                            return CommentAtEof();
                        else
                        {
                            _value.Append("--!");
                            Unread();
                            _state = TokenizerState.Comment;
                        }
                        break;
                }
            }
        }

        /// <summary>The comment is emitted as it is, and the end-of-file token after it.</summary>
        private bool CommentAtEof()
        {
            Error();
            Unread();
            return EmitComment();
        }

        /// <summary>§13.2.5.42: a comment, a doctype, a CDATA section in foreign content, or a bogus comment.</summary>
        private bool MarkupDeclarationOpenState()
        {
            _value.Clear();
            if (ContinuesWith("--", ignoreCase: false))
                _state = TokenizerState.CommentStart;
            else if (ContinuesWith("doctype", ignoreCase: true))
                _state = TokenizerState.Doctype;
            else if (ContinuesWith("[CDATA[", ignoreCase: false))
            {
                if (AllowCdata)
                    _state = TokenizerState.CdataSection;
                else
                {
                    Error();
                    _value.Append("[CDATA[");
                    _state = TokenizerState.BogusComment;
                }
            }
            else
            {
                Error();
                _state = TokenizerState.BogusComment;
            }
            return false;
        }

        // ---- the doctype ----

        private bool EmitDoctype(bool forceQuirks)
        {
            _state = TokenizerState.Data;
            _token.Kind = HtmlTokenKind.Doctype;
            _token.ForceQuirks |= forceQuirks;
            return true;
        }

        private bool DoctypeAtEof()
        {
            Error();
            Unread();
            return EmitDoctype(forceQuirks: true);
        }

        private bool DoctypeStates()
        {
            while (true)
            {
                int c = Read();
                switch (_state)
                {
                    case TokenizerState.Doctype:
                        _token.Data = _token.PublicId = _token.SystemId = null;
                        _token.ForceQuirks = false;
                        if (c == Eof)
                            return DoctypeAtEof();
                        if (!IsWhitespace(c))
                        {
                            Error();
                            Unread();
                        }
                        _state = TokenizerState.BeforeDoctypeName;
                        break;

                    case TokenizerState.BeforeDoctypeName:
                        if (IsWhitespace(c))
                            break;
                        if (c == '>')
                        {
                            Error();
                            return EmitDoctype(forceQuirks: true);
                        }
                        if (c == Eof)
                            return DoctypeAtEof();
                        _value.Clear();
                        _value.Append(c == '\0' ? '�' : ToLower(c));
                        _state = TokenizerState.DoctypeName;
                        break;

                    case TokenizerState.DoctypeName:
                        if (IsWhitespace(c))
                        {
                            _token.Data = _value.ToString();
                            _state = TokenizerState.AfterDoctypeName;
                        }
                        else if (c == '>')
                        {
                            _token.Data = _value.ToString();
                            return EmitDoctype(forceQuirks: false);
                        }
                        else if (c == Eof)
                        {
                            _token.Data = _value.ToString();
                            return DoctypeAtEof();
                        }
                        else
                            _value.Append(c == '\0' ? '�' : ToLower(c));
                        break;

                    case TokenizerState.AfterDoctypeName:
                        if (IsWhitespace(c))
                            break;
                        if (c == '>')
                            return EmitDoctype(forceQuirks: false);
                        if (c == Eof)
                            return DoctypeAtEof();
                        Unread();
                        if (ContinuesWith("public", ignoreCase: true))
                            _state = TokenizerState.AfterDoctypePublicKeyword;
                        else if (ContinuesWith("system", ignoreCase: true))
                            _state = TokenizerState.AfterDoctypeSystemKeyword;
                        else
                        {
                            _position++;
                            Error();
                            _token.ForceQuirks = true;
                            _state = TokenizerState.BogusDoctype;
                        }
                        break;

                    case TokenizerState.AfterDoctypePublicKeyword:
                    case TokenizerState.BeforeDoctypePublicIdentifier:
                    case TokenizerState.AfterDoctypeSystemKeyword:
                    case TokenizerState.BeforeDoctypeSystemIdentifier:
                        bool isPublic = _state is TokenizerState.AfterDoctypePublicKeyword or TokenizerState.BeforeDoctypePublicIdentifier;
                        bool afterKeyword = _state is TokenizerState.AfterDoctypePublicKeyword or TokenizerState.AfterDoctypeSystemKeyword;
                        if (IsWhitespace(c))
                        {
                            if (afterKeyword)
                                _state = isPublic ? TokenizerState.BeforeDoctypePublicIdentifier : TokenizerState.BeforeDoctypeSystemIdentifier;
                        }
                        else if (c is '"' or '\'')
                        {
                            if (afterKeyword)
                                Error();
                            _value.Clear();
                            _state = (isPublic, c == '"') switch
                            {
                                (true, true) => TokenizerState.DoctypePublicIdentifierDoubleQuoted,
                                (true, false) => TokenizerState.DoctypePublicIdentifierSingleQuoted,
                                (false, true) => TokenizerState.DoctypeSystemIdentifierDoubleQuoted,
                                _ => TokenizerState.DoctypeSystemIdentifierSingleQuoted,
                            };
                            if (isPublic)
                                _token.PublicId = string.Empty;
                            else
                                _token.SystemId = string.Empty;
                        }
                        else if (c == '>')
                        {
                            Error();
                            return EmitDoctype(forceQuirks: true);
                        }
                        else if (c == Eof)
                            return DoctypeAtEof();
                        else
                        {
                            Error();
                            _token.ForceQuirks = true;
                            Unread();
                            _state = TokenizerState.BogusDoctype;
                        }
                        break;

                    case TokenizerState.DoctypePublicIdentifierDoubleQuoted:
                    case TokenizerState.DoctypePublicIdentifierSingleQuoted:
                    case TokenizerState.DoctypeSystemIdentifierDoubleQuoted:
                    case TokenizerState.DoctypeSystemIdentifierSingleQuoted:
                        bool publicId = _state is TokenizerState.DoctypePublicIdentifierDoubleQuoted or TokenizerState.DoctypePublicIdentifierSingleQuoted;
                        char quote = _state is TokenizerState.DoctypePublicIdentifierDoubleQuoted or TokenizerState.DoctypeSystemIdentifierDoubleQuoted ? '"' : '\'';
                        if (c == quote || c == '>' || c == Eof)
                        {
                            if (publicId)
                                _token.PublicId = _value.ToString();
                            else
                                _token.SystemId = _value.ToString();
                            _value.Clear();
                            if (c == quote)
                                _state = publicId ? TokenizerState.AfterDoctypePublicIdentifier : TokenizerState.AfterDoctypeSystemIdentifier;
                            else if (c == '>')
                            {
                                Error();
                                return EmitDoctype(forceQuirks: true);
                            }
                            else
                                return DoctypeAtEof();
                        }
                        else
                            _value.Append(c == '\0' ? '�' : (char)c);
                        if (c == '\0')
                            Error();
                        break;

                    case TokenizerState.AfterDoctypePublicIdentifier:
                    case TokenizerState.BetweenDoctypePublicAndSystemIdentifiers:
                        bool between = _state == TokenizerState.BetweenDoctypePublicAndSystemIdentifiers;
                        if (IsWhitespace(c))
                            _state = TokenizerState.BetweenDoctypePublicAndSystemIdentifiers;
                        else if (c == '>')
                            return EmitDoctype(forceQuirks: false);
                        else if (c is '"' or '\'')
                        {
                            if (!between)
                                Error();
                            _value.Clear();
                            _token.SystemId = string.Empty;
                            _state = c == '"' ? TokenizerState.DoctypeSystemIdentifierDoubleQuoted : TokenizerState.DoctypeSystemIdentifierSingleQuoted;
                        }
                        else if (c == Eof)
                            return DoctypeAtEof();
                        else
                        {
                            Error();
                            _token.ForceQuirks = true;
                            Unread();
                            _state = TokenizerState.BogusDoctype;
                        }
                        break;

                    case TokenizerState.AfterDoctypeSystemIdentifier:
                        if (IsWhitespace(c))
                            break;
                        if (c == '>')
                            return EmitDoctype(forceQuirks: false);
                        if (c == Eof)
                            return DoctypeAtEof();
                        Error();
                        Unread();
                        _state = TokenizerState.BogusDoctype;
                        break;

                    case TokenizerState.BogusDoctype:
                        if (c == '>')
                            return EmitDoctype(forceQuirks: false);
                        if (c == Eof)
                        {
                            Unread();
                            return EmitDoctype(forceQuirks: false);
                        }
                        if (c == '\0')
                            Error();
                        break;
                }
            }
        }
    }
}
