namespace BlazorNative.Html
{
    /// <summary>Script data's escaped and double-escaped states (WHATWG HTML §13.2.5.15–31): text whose state outlives a token.</summary>
    internal sealed partial class HtmlTokenizer
    {
        private bool ScriptStates()
        {
            while (true)
            {
                if (TextEndsHere && _state is TokenizerState.ScriptDataEscaped or TokenizerState.ScriptDataEscapedDash or TokenizerState.ScriptDataEscapedDashDash
                        or TokenizerState.ScriptDataDoubleEscaped or TokenizerState.ScriptDataDoubleEscapedDash or TokenizerState.ScriptDataDoubleEscapedDashDash)
                    return EmitText();
                int c = Read();
                switch (_state)
                {
                    case TokenizerState.ScriptDataLessThan:
                        if (c == '/')
                        {
                            _temporary.Clear();
                            _state = TokenizerState.ScriptDataEndTagOpen;
                            return false;
                        }
                        if (c == '!')
                        {
                            AppendText("<!");
                            _state = TokenizerState.ScriptDataEscapeStart;
                            break;
                        }
                        AppendText('<');
                        Unread();
                        _state = TokenizerState.ScriptData;
                        return false;

                    case TokenizerState.ScriptDataEscapeStart:
                    case TokenizerState.ScriptDataEscapeStartDash:
                        if (c == '-')
                        {
                            AppendText('-');
                            _state = _state == TokenizerState.ScriptDataEscapeStart ? TokenizerState.ScriptDataEscapeStartDash : TokenizerState.ScriptDataEscapedDashDash;
                            break;
                        }
                        Unread();
                        _state = TokenizerState.ScriptData;
                        return false;

                    case TokenizerState.ScriptDataEscaped:
                    case TokenizerState.ScriptDataEscapedDash:
                    case TokenizerState.ScriptDataEscapedDashDash:
                        if (c == '-')
                        {
                            AppendText('-');
                            _state = _state == TokenizerState.ScriptDataEscaped ? TokenizerState.ScriptDataEscapedDash : TokenizerState.ScriptDataEscapedDashDash;
                        }
                        else if (c == '<')
                        {
                            if (HasText)
                            {
                                Unread();
                                return EmitText();
                            }
                            _state = TokenizerState.ScriptDataEscapedLessThan;
                        }
                        else if (c == '>' && _state == TokenizerState.ScriptDataEscapedDashDash)
                        {
                            AppendText('>');
                            _state = TokenizerState.ScriptData;
                            return false;
                        }
                        else if (c == '\0')
                        {
                            Error();
                            AppendText('�');
                            _state = TokenizerState.ScriptDataEscaped;
                        }
                        else if (c == Eof)
                        {
                            Error();
                            return EmitEndOfFile();
                        }
                        else
                        {
                            AppendText((char)c);
                            _state = TokenizerState.ScriptDataEscaped;
                        }
                        break;

                    case TokenizerState.ScriptDataEscapedLessThan:
                        if (c == '/')
                        {
                            _temporary.Clear();
                            _state = TokenizerState.ScriptDataEscapedEndTagOpen;
                            return false;
                        }
                        AppendText('<');
                        Unread();
                        if (IsAsciiAlpha(c))
                        {
                            _temporary.Clear();
                            _state = TokenizerState.ScriptDataDoubleEscapeStart;
                        }
                        else
                            _state = TokenizerState.ScriptDataEscaped;
                        break;

                    case TokenizerState.ScriptDataDoubleEscapeStart:
                    case TokenizerState.ScriptDataDoubleEscapeEnd:
                        bool start = _state == TokenizerState.ScriptDataDoubleEscapeStart;
                        if (IsWhitespace(c) || c is '/' or '>')
                        {
                            bool script = _temporary.Length == 6 && _temporary.Equals("script");
                            _state = script == start ? TokenizerState.ScriptDataDoubleEscaped : TokenizerState.ScriptDataEscaped;
                            AppendText((char)c);
                        }
                        else if (IsAsciiAlpha(c))
                        {
                            _temporary.Append(ToLower(c));
                            AppendText((char)c);
                        }
                        else
                        {
                            Unread();
                            _state = start ? TokenizerState.ScriptDataEscaped : TokenizerState.ScriptDataDoubleEscaped;
                        }
                        break;

                    case TokenizerState.ScriptDataDoubleEscaped:
                    case TokenizerState.ScriptDataDoubleEscapedDash:
                    case TokenizerState.ScriptDataDoubleEscapedDashDash:
                        if (c == '-')
                        {
                            AppendText('-');
                            _state = _state == TokenizerState.ScriptDataDoubleEscaped ? TokenizerState.ScriptDataDoubleEscapedDash : TokenizerState.ScriptDataDoubleEscapedDashDash;
                        }
                        else if (c == '<')
                        {
                            AppendText('<');
                            _state = TokenizerState.ScriptDataDoubleEscapedLessThan;
                        }
                        else if (c == '>' && _state == TokenizerState.ScriptDataDoubleEscapedDashDash)
                        {
                            AppendText('>');
                            _state = TokenizerState.ScriptData;
                            return false;
                        }
                        else if (c == '\0')
                        {
                            Error();
                            AppendText('�');
                            _state = TokenizerState.ScriptDataDoubleEscaped;
                        }
                        else if (c == Eof)
                        {
                            Error();
                            return EmitEndOfFile();
                        }
                        else
                        {
                            AppendText((char)c);
                            _state = TokenizerState.ScriptDataDoubleEscaped;
                        }
                        break;

                    case TokenizerState.ScriptDataDoubleEscapedLessThan:
                        if (c == '/')
                        {
                            AppendText('/');
                            _temporary.Clear();
                            _state = TokenizerState.ScriptDataDoubleEscapeEnd;
                        }
                        else
                        {
                            Unread();
                            _state = TokenizerState.ScriptDataDoubleEscaped;
                        }
                        break;
                }
            }
        }
    }
}
