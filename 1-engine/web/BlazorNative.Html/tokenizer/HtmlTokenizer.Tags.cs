using System;

namespace BlazorNative.Html
{
    /// <summary>Tags and their attributes (WHATWG HTML §13.2.5.6–14, §13.2.5.32–40).</summary>
    internal sealed partial class HtmlTokenizer
    {
        private void BeginTag(HtmlTokenKind kind)
        {
            _token.Kind = kind;
            _token.SelfClosing = false;
            _token.AttributeCount = 0;
            _nameLength = 0;
        }

        private void AppendName(char c)
        {
            if (_nameLength == _name.Length)
                Array.Resize(ref _name, _name.Length * 2);
            _name[_nameLength++] = c;
        }

        private int InternName()
        {
            int atom = _atoms.Intern(_name.AsSpan(0, _nameLength));
            _nameLength = 0;
            return atom;
        }

        /// <summary>Emits the tag being read (§13.2.5.8's "emit"): a start tag becomes the last one; an end tag's attributes and self-closing flag are errors.</summary>
        private bool EmitTag()
        {
            _state = TokenizerState.Data;
            if (_token.Kind == HtmlTokenKind.StartTag)
                _lastStartTag = _token.Name;
            else if (_token.AttributeCount > 0 || _token.SelfClosing)
                Error();
            return true;
        }

        private bool TagOpenState()
        {
            int c = Read();
            if (c == '!')
            {
                _state = TokenizerState.MarkupDeclarationOpen;
                return false;
            }
            if (c == '/')
            {
                _state = TokenizerState.EndTagOpen;
                return false;
            }
            if (IsAsciiAlpha(c))
            {
                BeginTag(HtmlTokenKind.StartTag);
                Unread();
                _state = TokenizerState.TagName;
                return false;
            }
            Error();
            if (c == '?')
            {
                _value.Clear();
                Unread();
                _state = TokenizerState.BogusComment;
                return false;
            }
            AppendText('<');
            Unread();
            _state = TokenizerState.Data;
            return c == Eof ? EmitText() : false;
        }

        private bool EndTagOpenState()
        {
            int c = Read();
            if (IsAsciiAlpha(c))
            {
                BeginTag(HtmlTokenKind.EndTag);
                Unread();
                _state = TokenizerState.TagName;
                return false;
            }
            Error();
            if (c == '>')
            {
                _state = TokenizerState.Data;
                return false;
            }
            if (c == Eof)
            {
                AppendText("</");
                Unread();
                _state = TokenizerState.Data;
                return EmitText();
            }
            _value.Clear();
            Unread();
            _state = TokenizerState.BogusComment;
            return false;
        }

        private bool TagNameState()
        {
            while (true)
            {
                int c = Read();
                switch (c)
                {
                    case '\t' or '\n' or '\f' or ' ':
                        _token.Name = InternName();
                        _state = TokenizerState.BeforeAttributeName;
                        return false;
                    case '/':
                        _token.Name = InternName();
                        _state = TokenizerState.SelfClosingStartTag;
                        return false;
                    case '>':
                        _token.Name = InternName();
                        return EmitTag();
                    case '\0':
                        Error();
                        AppendName('�');
                        break;
                    case Eof:
                        Error();
                        _state = TokenizerState.Data;
                        return EmitEndOfFile();
                    default:
                        AppendName(ToLower(c));
                        break;
                }
            }
        }

        // ---- end tags in RCDATA, RAWTEXT and script data ----

        /// <summary>RCDATA's and RAWTEXT's less-than sign states (§13.2.5.9, 12): an end tag may follow.</summary>
        private bool TextLessThanState(TokenizerState text, TokenizerState endTagOpen)
        {
            if (Read() == '/')
            {
                _temporary.Clear();
                _state = endTagOpen;
                return false;
            }
            AppendText('<');
            Unread();
            _state = text;
            return false;
        }

        private bool TextEndTagOpenState(TokenizerState text, TokenizerState endTagName)
        {
            int c = Read();
            Unread();
            if (IsAsciiAlpha(c))
            {
                BeginTag(HtmlTokenKind.EndTag);
                _state = endTagName;
                return false;
            }
            AppendText("</");
            _state = text;
            return false;
        }

        /// <summary>
        /// An end tag's name in text (§13.2.5.11, 14, 17, 25): a tag only when it is the appropriate end tag, the one that
        /// closes the element whose text this is; anything else is text. Text read before it is returned first.
        /// </summary>
        private bool TextEndTagNameState(TokenizerState text)
        {
            while (true)
            {
                int c = Read();
                switch (c)
                {
                    case '\t' or '\n' or '\f' or ' ' or '/' or '>':
                        if (IsAppropriateEndTag())
                        {
                            if (HasText)
                            {
                                // The text before the tag goes first; the tag is read again from its '<'.
                                _position -= _temporary.Length + 3;
                                _state = text;
                                return EmitText();
                            }
                            _token.Name = InternName();
                            if (c == '>')
                                return EmitTag();
                            _state = c == '/' ? TokenizerState.SelfClosingStartTag : TokenizerState.BeforeAttributeName;
                            return false;
                        }
                        goto default;
                    default:
                        if (IsAsciiAlpha(c))
                        {
                            AppendName(ToLower(c));
                            _temporary.Append((char)c);
                            break;
                        }
                        AppendText("</");
                        AppendText(_temporary);
                        Unread();
                        _state = text;
                        return false;
                }
            }
        }

        private bool IsAppropriateEndTag()
            => _lastStartTag != AtomTable.None && _atoms.Span(_lastStartTag).SequenceEqual(_name.AsSpan(0, _nameLength));

        // ---- attributes ----

        private bool AttributeStates()
        {
            while (true)
            {
                int c = Read();
                switch (_state)
                {
                    case TokenizerState.BeforeAttributeName:
                        if (IsWhitespace(c))
                            break;
                        if (c is '/' or '>' or Eof)
                        {
                            Unread();
                            _state = TokenizerState.AfterAttributeName;
                            break;
                        }
                        _nameLength = 0;
                        _value.Clear();
                        if (c == '=')
                        {
                            Error();
                            AppendName('=');
                        }
                        else
                            Unread();
                        _state = TokenizerState.AttributeName;
                        break;

                    case TokenizerState.AttributeName:
                        if (IsWhitespace(c) || c is '/' or '>' or Eof)
                        {
                            Unread();
                            EndAttributeName();
                            _state = TokenizerState.AfterAttributeName;
                        }
                        else if (c == '=')
                        {
                            EndAttributeName();
                            _state = TokenizerState.BeforeAttributeValue;
                        }
                        else if (c == '\0')
                        {
                            Error();
                            AppendName('�');
                        }
                        else
                        {
                            if (c is '"' or '\'' or '<')
                                Error();
                            AppendName(ToLower(c));
                        }
                        break;

                    case TokenizerState.AfterAttributeName:
                        if (IsWhitespace(c))
                            break;
                        if (c == '/')
                            _state = TokenizerState.SelfClosingStartTag;
                        else if (c == '=')
                            _state = TokenizerState.BeforeAttributeValue;
                        else if (c == '>')
                            return EmitTag();
                        else if (c == Eof)
                        {
                            Error();
                            _state = TokenizerState.Data;
                            return EmitEndOfFile();
                        }
                        else
                        {
                            _nameLength = 0;
                            _value.Clear();
                            Unread();
                            _state = TokenizerState.AttributeName;
                        }
                        break;

                    case TokenizerState.BeforeAttributeValue:
                        if (IsWhitespace(c))
                            break;
                        if (c == '"')
                            _state = TokenizerState.AttributeValueDoubleQuoted;
                        else if (c == '\'')
                            _state = TokenizerState.AttributeValueSingleQuoted;
                        else if (c == '>')
                        {
                            Error();
                            EndAttributeValue();
                            return EmitTag();
                        }
                        else
                        {
                            Unread();
                            _state = TokenizerState.AttributeValueUnquoted;
                        }
                        break;

                    case TokenizerState.AttributeValueDoubleQuoted:
                    case TokenizerState.AttributeValueSingleQuoted:
                        char quote = _state == TokenizerState.AttributeValueDoubleQuoted ? '"' : '\'';
                        if (c == quote)
                        {
                            EndAttributeValue();
                            _state = TokenizerState.AfterAttributeValueQuoted;
                        }
                        else if (c == '&')
                            AppendCharacterReference(inAttribute: true);
                        else if (c == '\0')
                        {
                            Error();
                            _value.Append('�');
                        }
                        else if (c == Eof)
                        {
                            Error();
                            _state = TokenizerState.Data;
                            return EmitEndOfFile();
                        }
                        else
                            ScanAttributeValue((char)c, quote);
                        break;

                    case TokenizerState.AttributeValueUnquoted:
                        if (IsWhitespace(c))
                        {
                            EndAttributeValue();
                            _state = TokenizerState.BeforeAttributeName;
                        }
                        else if (c == '&')
                            AppendCharacterReference(inAttribute: true);
                        else if (c == '>')
                        {
                            EndAttributeValue();
                            return EmitTag();
                        }
                        else if (c == '\0')
                        {
                            Error();
                            _value.Append('�');
                        }
                        else if (c == Eof)
                        {
                            Error();
                            _state = TokenizerState.Data;
                            return EmitEndOfFile();
                        }
                        else
                        {
                            if (c is '"' or '\'' or '<' or '=' or '`')
                                Error();
                            _value.Append((char)c);
                        }
                        break;

                    case TokenizerState.AfterAttributeValueQuoted:
                        if (IsWhitespace(c))
                            _state = TokenizerState.BeforeAttributeName;
                        else if (c == '/')
                            _state = TokenizerState.SelfClosingStartTag;
                        else if (c == '>')
                            return EmitTag();
                        else if (c == Eof)
                        {
                            Error();
                            _state = TokenizerState.Data;
                            return EmitEndOfFile();
                        }
                        else
                        {
                            Error();
                            Unread();
                            _state = TokenizerState.BeforeAttributeName;
                        }
                        break;

                    case TokenizerState.SelfClosingStartTag:
                        if (c == '>')
                        {
                            _token.SelfClosing = true;
                            return EmitTag();
                        }
                        if (c == Eof)
                        {
                            Error();
                            _state = TokenizerState.Data;
                            return EmitEndOfFile();
                        }
                        Error();
                        Unread();
                        _state = TokenizerState.BeforeAttributeName;
                        break;
                }
            }
        }

        /// <summary>Appends the quoted value's run that holds nothing special, from <paramref name="first"/> on.</summary>
        private void ScanAttributeValue(char first, char quote)
        {
            _value.Append(first);
            ReadOnlySpan<char> rest = _chars.AsSpan(_position, End - _position);
            int end = rest.IndexOfAny(quote, '&', '\0');
            if (end < 0)
                end = rest.Length;
            _value.Append(rest[..end]);
            _position += end;
        }

        /// <summary>
        /// The attribute's name is read: added to the tag with an empty value, or, when the tag has one of that name
        /// already, dropped with its value (§13.2.5.33).
        /// </summary>
        private void EndAttributeName()
        {
            int name = InternName();
            if (Array.IndexOf(_token.AttributeNames, name, 0, _token.AttributeCount) >= 0)
            {
                Error();
                _attributeDropped = true;
                return;
            }
            _attributeDropped = false;
            _token.AddAttribute(name, string.Empty);
        }

        private void EndAttributeValue()
        {
            if (!_attributeDropped && _value.Length > 0)
                _token.AttributeValues[_token.AttributeCount - 1] = _value.ToString();
            _value.Clear();
        }
    }
}
