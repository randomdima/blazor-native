using System;
using System.Text;

namespace BlazorNative.Html
{
    /// <summary>The tokenizer's states (WHATWG HTML §13.2.5), those a tree builder or a test starts it in first.</summary>
    internal enum TokenizerState : byte
    {
        Data,
        Rcdata,
        Rawtext,
        ScriptData,
        Plaintext,
        CdataSection,
        TagOpen,
        EndTagOpen,
        TagName,
        RcdataLessThan,
        RcdataEndTagOpen,
        RcdataEndTagName,
        RawtextLessThan,
        RawtextEndTagOpen,
        RawtextEndTagName,
        ScriptDataLessThan,
        ScriptDataEndTagOpen,
        ScriptDataEndTagName,
        ScriptDataEscapeStart,
        ScriptDataEscapeStartDash,
        ScriptDataEscaped,
        ScriptDataEscapedDash,
        ScriptDataEscapedDashDash,
        ScriptDataEscapedLessThan,
        ScriptDataEscapedEndTagOpen,
        ScriptDataEscapedEndTagName,
        ScriptDataDoubleEscapeStart,
        ScriptDataDoubleEscaped,
        ScriptDataDoubleEscapedDash,
        ScriptDataDoubleEscapedDashDash,
        ScriptDataDoubleEscapedLessThan,
        ScriptDataDoubleEscapeEnd,
        BeforeAttributeName,
        AttributeName,
        AfterAttributeName,
        BeforeAttributeValue,
        AttributeValueDoubleQuoted,
        AttributeValueSingleQuoted,
        AttributeValueUnquoted,
        AfterAttributeValueQuoted,
        SelfClosingStartTag,
        BogusComment,
        MarkupDeclarationOpen,
        CommentStart,
        CommentStartDash,
        Comment,
        CommentLessThan,
        CommentLessThanBang,
        CommentLessThanBangDash,
        CommentLessThanBangDashDash,
        CommentEndDash,
        CommentEnd,
        CommentEndBang,
        Doctype,
        BeforeDoctypeName,
        DoctypeName,
        AfterDoctypeName,
        AfterDoctypePublicKeyword,
        BeforeDoctypePublicIdentifier,
        DoctypePublicIdentifierDoubleQuoted,
        DoctypePublicIdentifierSingleQuoted,
        AfterDoctypePublicIdentifier,
        BetweenDoctypePublicAndSystemIdentifiers,
        AfterDoctypeSystemKeyword,
        BeforeDoctypeSystemIdentifier,
        DoctypeSystemIdentifierDoubleQuoted,
        DoctypeSystemIdentifierSingleQuoted,
        AfterDoctypeSystemIdentifier,
        BogusDoctype,
        CdataSectionBracket,
        CdataSectionEnd,
    }

    /// <summary>
    /// HTML's tokenizer (WHATWG HTML §13.2.5) over input that arrives in pieces: one token per <see cref="Next"/>, its
    /// structure AngleSharp's (a run of text ends where a tag may begin, and the next call starts there).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The input is the characters appended so far (<see cref="Append"/>), newlines normalised as they come (§13.2.3.5), so
    /// no state sees a CR. Until <see cref="Close"/> the input may run dry inside a token: <see cref="Next"/> then rewinds to
    /// where the token began, its state too, and returns false, to be called again with more. Text read before it ran dry
    /// is returned as a token of its own where nothing else is half read, so a page's text shows as it arrives.
    /// </para>
    /// <para>
    /// Parse errors are counted, not reported: the web's markup is full of them, and the tree builder recovers from each.
    /// </para>
    /// </remarks>
    internal sealed partial class HtmlTokenizer
    {
        private const int Eof = -1;

        private readonly AtomTable _atoms;
        private readonly HtmlToken _token = new HtmlToken();

        private const int InitialCapacity = 4096;

        // The input from _dropped on: positions in the fields are in _chars, those the class takes and gives (Position,
        // Limit, Insert's) count from the input's start (DropConsumed).
        private char[] _chars = new char[InitialCapacity];
        private int _length;
        private int _position;
        private int _limit = int.MaxValue;
        private int _dropped;
        private bool _closed;
        private bool _lastWasCr;

        private TokenizerState _state;
        private int _lastStartTag = AtomTable.None;

        // What a token being read has gathered: a tag's name, an attribute's name and value, a comment's or doctype's text,
        // an end tag's name in text (the temporary buffer).
        private char[] _name = new char[32];
        private int _nameLength;
        private readonly StringBuilder _value = new StringBuilder();
        private readonly StringBuilder _temporary = new StringBuilder();
        private bool _attributeDropped;

        /// <summary>Thrown when a read finds no more input before <see cref="Close"/>; caught by <see cref="Next"/>.</summary>
        private sealed class DryException : Exception
        {
        }

        private static readonly DryException Dry = new DryException();

        public HtmlTokenizer(AtomTable atoms) => _atoms = atoms;

        public TokenizerState State
        {
            get => _state;
            set => _state = value;
        }

        /// <summary>The name of the last start tag emitted, for the "appropriate end tag" test; tests set it.</summary>
        public int LastStartTag
        {
            get => _lastStartTag;
            set => _lastStartTag = value;
        }

        /// <summary>Whether <c>&lt;![CDATA[</c> opens a CDATA section: the adjusted current node is not in the HTML namespace. The tree builder sets it.</summary>
        public bool AllowCdata { get; set; }

        public int ErrorCount { get; private set; }

        /// <summary>Where the next token begins: the insertion point <c>document.write</c> inserts at.</summary>
        public int Position => _dropped + _position;

        /// <summary>
        /// Where reading stops as if the input had run dry: a <c>document.write</c>'s insertion point, which the parser
        /// processes the written text up to; past the input's end otherwise.
        /// </summary>
        public int Limit
        {
            get => _limit == int.MaxValue ? int.MaxValue : _dropped + _limit;
            set => _limit = value == int.MaxValue ? int.MaxValue : value - _dropped;
        }

        /// <summary>Appends <paramref name="text"/> to the input, CR and CR LF made LF (a CR LF split between two appends too).</summary>
        public void Append(ReadOnlySpan<char> text)
        {
            if (_closed)
                throw new InvalidOperationException("the input was closed");
            EnsureSpace(text.Length);
            _length += Normalize(text, _chars.AsSpan(_length), ref _lastWasCr);
        }

        /// <summary>
        /// Inserts <paramref name="text"/> at <paramref name="at"/> (at or after <see cref="Position"/>), newlines normalised:
        /// <c>document.write</c>'s insertion. Returns where the inserted text ends.
        /// </summary>
        public int Insert(int at, ReadOnlySpan<char> text)
        {
            at -= _dropped;
            if (at < _position || at > _length)
                throw new ArgumentOutOfRangeException(nameof(at));
            bool cr = false;
            var normalized = new char[text.Length];
            int count = Normalize(text, normalized, ref cr);
            EnsureSpace(count);
            Array.Copy(_chars, at, _chars, at + count, _length - at);
            normalized.AsSpan(0, count).CopyTo(_chars.AsSpan(at));
            _length += count;
            return _dropped + at + count;
        }

        /// <summary>The end of the input: what is still unread is read to its end-of-file token.</summary>
        public void Close() => _closed = true;

        /// <summary>Whether the first <paramref name="count"/> characters are <paramref name="other"/>'s; false once either dropped any (<see cref="DropConsumed"/>).</summary>
        public bool SameAs(HtmlTokenizer other, int count)
            => _dropped == 0 && other._dropped == 0 && count <= _length && count <= other._length && _chars.AsSpan(0, count).SequenceEqual(other._chars.AsSpan(0, count));

        /// <summary>The characters from <paramref name="start"/> on.</summary>
        public ReadOnlySpan<char> Rest(int start) => _chars.AsSpan(start - _dropped, _length - (start - _dropped));

        /// <summary>
        /// Replaces the characters from <paramref name="at"/> on, unread, with <paramref name="text"/>: the parser decoded
        /// its bytes again in another encoding. Allowed after <see cref="Close"/>, which still holds.
        /// </summary>
        public void ReplaceRest(int at, ReadOnlySpan<char> text)
        {
            at -= _dropped;
            if (at < _position || at > _length)
                throw new ArgumentOutOfRangeException(nameof(at));
            _length = at;
            _lastWasCr = false;
            EnsureSpace(text.Length);
            _length += Normalize(text, _chars.AsSpan(_length), ref _lastWasCr);
        }

        /// <summary>Consumed input dropped below this many characters is not worth the copy.</summary>
        private const int MinDropped = 16384;

        /// <summary>
        /// Forgets the input read so far, between tokens, once it is at least as long as what is still unread (so each
        /// character is copied a bounded number of times), and makes the buffer smaller where it is mostly empty. For the
        /// parser where nothing will read the consumed input again: no insertion point lies before <see cref="Position"/>,
        /// and an encoding no longer tentative compares nothing (<see cref="SameAs"/>).
        /// </summary>
        /// <remarks>Without it the buffer held the whole document for the parser's life (Memory-Plan.md ME4).</remarks>
        public void DropConsumed()
        {
            int consumed = Math.Min(_position, _length);
            int unread = _length - consumed;
            if (consumed < MinDropped || consumed < unread)
                return;
            int capacity = _chars.Length > 4 * Math.Max(unread, InitialCapacity) ? Math.Max(2 * unread, InitialCapacity) : _chars.Length;
            char[] into = capacity == _chars.Length ? _chars : new char[capacity];
            Array.Copy(_chars, consumed, into, 0, unread);
            _chars = into;
            _dropped += consumed;
            _position -= consumed;
            _length = unread;
            if (_limit != int.MaxValue)
                _limit -= consumed;
        }

        /// <summary>
        /// Lets go of every buffer once the document is parsed: nothing reads on after the end-of-file token, and a
        /// <c>document.write</c> then opens a new document (Memory-Plan.md ME4).
        /// </summary>
        /// <summary>The characters the input's, the token's and the gathering buffers can hold now.</summary>
        internal long HeldCapacity => _chars.Length + _token.TextBuffer.Length + _value.Capacity + _temporary.Capacity;

        public void Release()
        {
            _dropped += _length;
            (_chars, _length, _position) = ([], 0, 0);
            _limit = int.MaxValue;
            _token.Release();
            _value.Clear().Capacity = 0;
            _temporary.Clear().Capacity = 0;
        }

        private void EnsureSpace(int count)
        {
            // Doubled as it fills, not to twice what is appended (Memory-Plan.md ME9): a page given whole took an array of twice its text.
            if (_length + count > _chars.Length)
                Array.Resize(ref _chars, Math.Max(Math.Max(_chars.Length * 2, InitialCapacity), _length + count));
        }

        private static int Normalize(ReadOnlySpan<char> text, Span<char> into, ref bool lastWasCr)
        {
            int written = 0;
            while (text.Length > 0)
            {
                if (lastWasCr && text[0] == '\n')
                    text = text[1..];
                lastWasCr = false;
                int cr = text.IndexOf('\r');
                if (cr < 0)
                {
                    text.CopyTo(into[written..]);
                    return written + text.Length;
                }
                text[..cr].CopyTo(into[written..]);
                written += cr;
                into[written++] = '\n';
                lastWasCr = true;
                text = text[(cr + 1)..];
            }
            return written;
        }

        /// <summary>
        /// The next token, in <paramref name="token"/>; false when the input ran dry before one was whole (it is read again
        /// from its start once more is appended). After the end-of-file token it gives that token again.
        /// </summary>
        public bool Next(out HtmlToken token)
        {
            token = _token;
            if (_position > _length)
                _position = _length;
            int start = _position;
            TokenizerState state = _state;
            int errors = ErrorCount;
            _token.TextStart = 0;
            _token.TextLength = 0;
            try
            {
                while (!Step())
                {
                }
                return true;
            }
            catch (DryException)
            {
                _position = start;
                _state = state;
                ErrorCount = errors;
                return false;
            }
        }

        private bool Step() => _state switch
        {
            TokenizerState.Data => DataState(),
            TokenizerState.Rcdata => TextState(TokenizerState.Rcdata, references: true, TokenizerState.RcdataLessThan),
            TokenizerState.Rawtext => TextState(TokenizerState.Rawtext, references: false, TokenizerState.RawtextLessThan),
            TokenizerState.ScriptData => TextState(TokenizerState.ScriptData, references: false, TokenizerState.ScriptDataLessThan),
            TokenizerState.Plaintext => TextState(TokenizerState.Plaintext, references: false, TokenizerState.Plaintext),
            TokenizerState.CdataSection => CdataSectionState(),
            TokenizerState.CdataSectionBracket => CdataSectionBracketState(),
            TokenizerState.CdataSectionEnd => CdataSectionEndState(),
            TokenizerState.TagOpen => TagOpenState(),
            TokenizerState.EndTagOpen => EndTagOpenState(),
            TokenizerState.TagName => TagNameState(),
            TokenizerState.RcdataLessThan => TextLessThanState(TokenizerState.Rcdata, TokenizerState.RcdataEndTagOpen),
            TokenizerState.RcdataEndTagOpen => TextEndTagOpenState(TokenizerState.Rcdata, TokenizerState.RcdataEndTagName),
            TokenizerState.RcdataEndTagName => TextEndTagNameState(TokenizerState.Rcdata),
            TokenizerState.RawtextLessThan => TextLessThanState(TokenizerState.Rawtext, TokenizerState.RawtextEndTagOpen),
            TokenizerState.RawtextEndTagOpen => TextEndTagOpenState(TokenizerState.Rawtext, TokenizerState.RawtextEndTagName),
            TokenizerState.RawtextEndTagName => TextEndTagNameState(TokenizerState.Rawtext),
            TokenizerState.ScriptDataEndTagOpen => TextEndTagOpenState(TokenizerState.ScriptData, TokenizerState.ScriptDataEndTagName),
            TokenizerState.ScriptDataEndTagName => TextEndTagNameState(TokenizerState.ScriptData),
            TokenizerState.ScriptDataEscapedEndTagOpen => TextEndTagOpenState(TokenizerState.ScriptDataEscaped, TokenizerState.ScriptDataEscapedEndTagName),
            TokenizerState.ScriptDataEscapedEndTagName => TextEndTagNameState(TokenizerState.ScriptDataEscaped),
            TokenizerState.BeforeAttributeName or TokenizerState.AttributeName or TokenizerState.AfterAttributeName
                or TokenizerState.BeforeAttributeValue or TokenizerState.AttributeValueDoubleQuoted or TokenizerState.AttributeValueSingleQuoted
                or TokenizerState.AttributeValueUnquoted or TokenizerState.AfterAttributeValueQuoted or TokenizerState.SelfClosingStartTag => AttributeStates(),
            >= TokenizerState.ScriptDataLessThan and <= TokenizerState.ScriptDataDoubleEscapeEnd => ScriptStates(),
            >= TokenizerState.BogusComment and <= TokenizerState.CommentEndBang => CommentStates(),
            >= TokenizerState.Doctype and <= TokenizerState.BogusDoctype => DoctypeStates(),
            _ => throw new InvalidOperationException(_state.ToString()),
        };

        // ---- reading ----

        /// <summary>The next input character, or <see cref="Eof"/> once the input is closed and read; throws <see cref="Dry"/> before then.</summary>
        private int Read()
        {
            if (_position < End)
                return _chars[_position++];
            if (AtEdge)
                throw Dry;
            _position++;
            return Eof;
        }

        /// <summary>Where the characters that may be read end: the input's end, or the <see cref="Limit"/> before it.</summary>
        private int End => Math.Min(_length, _limit);

        /// <summary>
        /// Whether a read at the position would find nothing yet: it reached the limit, or the input ran dry before it was
        /// closed. The end of a closed input lies past any limit, as the end-of-file follows the insertion point.
        /// </summary>
        private bool AtEdge => _position >= _limit || _position >= _length && !_closed;

        /// <summary>Reconsume: the character just read is read again.</summary>
        private void Unread() => _position--;

        /// <summary>Whether the input continues with <paramref name="text"/> (ASCII, <paramref name="ignoreCase"/> for its letters); consumes it if so.</summary>
        private bool ContinuesWith(string text, bool ignoreCase)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (_position + i >= End)
                {
                    if (_position + i >= _limit || !_closed)
                        throw Dry;
                    return false;
                }
                char c = _chars[_position + i];
                if (c != text[i] && !(ignoreCase && char.IsAsciiLetterUpper(c) && (char)(c + 0x20) == text[i]))
                    return false;
            }
            _position += text.Length;
            return true;
        }

        private void Error() => ErrorCount++;

        // ---- emitting ----

        private void AppendText(char c)
        {
            HtmlToken token = _token;
            if (token.TextLength == token.TextBuffer.Length)
                Array.Resize(ref token.TextBuffer, Math.Max(token.TextBuffer.Length * 2, 16));
            token.TextBuffer[token.TextLength++] = c;
        }

        private void AppendText(ReadOnlySpan<char> text)
        {
            HtmlToken token = _token;
            if (token.TextLength + text.Length > token.TextBuffer.Length)
                Array.Resize(ref token.TextBuffer, Math.Max(token.TextBuffer.Length * 2, token.TextLength + text.Length));
            text.CopyTo(token.TextBuffer.AsSpan(token.TextLength));
            token.TextLength += text.Length;
        }

        private void AppendText(StringBuilder text)
        {
            foreach (ReadOnlyMemory<char> chunk in text.GetChunks())
                AppendText(chunk.Span);
        }

        private bool HasText => _token.TextLength > 0;

        private bool EmitText()
        {
            _token.Kind = HtmlTokenKind.Character;
            return true;
        }

        private bool EmitEndOfFile()
        {
            if (HasText)
            {
                Unread();
                return EmitText();
            }
            _token.Kind = HtmlTokenKind.EndOfFile;
            return true;
        }

        /// <summary>Whether text gathered so far is returned rather than read on: the input ran dry after it.</summary>
        private bool TextEndsHere => HasText && _position >= End && AtEdge;

        // ---- the text states ----

        /// <summary>The data state (§13.2.5.1): text with references, up to a <c>&lt;</c>; a U+0000 alone.</summary>
        private bool DataState()
        {
            while (true)
            {
                if (TextEndsHere)
                    return EmitText();
                int c = Read();
                switch (c)
                {
                    case '&':
                        AppendCharacterReference(inAttribute: false);
                        break;
                    case '<':
                        if (HasText)
                        {
                            Unread();
                            return EmitText();
                        }
                        _state = TokenizerState.TagOpen;
                        return false;
                    case '\0':
                        Error();
                        if (HasText)
                        {
                            Unread();
                            return EmitText();
                        }
                        AppendText('\0');
                        return EmitText();
                    case Eof:
                        return EmitEndOfFile();
                    default:
                        AppendText((char)c);
                        ScanPlainText(DataSpecials);
                        break;
                }
            }
        }

        /// <summary>Copies the run of characters from the position that no text state treats specially.</summary>
        private void ScanPlainText(System.Buffers.SearchValues<char> specials)
        {
            ReadOnlySpan<char> rest = _chars.AsSpan(_position, End - _position);
            int end = rest.IndexOfAny(specials);
            if (end < 0)
                end = rest.Length;
            AppendText(rest[..end]);
            _position += end;
        }

        private static readonly System.Buffers.SearchValues<char> DataSpecials = System.Buffers.SearchValues.Create("&<\0");
        private static readonly System.Buffers.SearchValues<char> RawSpecials = System.Buffers.SearchValues.Create("<\0");
        private static readonly System.Buffers.SearchValues<char> NullSpecials = System.Buffers.SearchValues.Create("\0");

        /// <summary>
        /// RCDATA, RAWTEXT, script data and PLAINTEXT (§13.2.5.2–5): text up to a <c>&lt;</c> (PLAINTEXT's never ends), U+0000
        /// replaced; RCDATA decodes references.
        /// </summary>
        private bool TextState(TokenizerState self, bool references, TokenizerState lessThan)
        {
            while (true)
            {
                if (TextEndsHere)
                    return EmitText();
                int c = Read();
                switch (c)
                {
                    case '&' when references:
                        AppendCharacterReference(inAttribute: false);
                        break;
                    case '<' when self != TokenizerState.Plaintext:
                        if (HasText)
                        {
                            Unread();
                            return EmitText();
                        }
                        _state = lessThan;
                        return false;
                    case '\0':
                        Error();
                        AppendText('�');
                        break;
                    case Eof:
                        return EmitEndOfFile();
                    default:
                        AppendText((char)c);
                        ScanPlainText(references ? DataSpecials : self == TokenizerState.Plaintext ? NullSpecials : RawSpecials);
                        break;
                }
            }
        }

        /// <summary>The CDATA section state (§13.2.5.69): its characters as text up to <c>]]&gt;</c>.</summary>
        private bool CdataSectionState()
        {
            while (true)
            {
                if (TextEndsHere)
                    return EmitText();
                int c = Read();
                switch (c)
                {
                    case ']':
                        _state = TokenizerState.CdataSectionBracket;
                        return false;
                    case Eof:
                        Error();
                        return EmitEndOfFile();
                    default:
                        AppendText((char)c);
                        break;
                }
            }
        }

        private bool CdataSectionBracketState()
        {
            if (Read() == ']')
            {
                _state = TokenizerState.CdataSectionEnd;
                return false;
            }
            AppendText(']');
            Unread();
            _state = TokenizerState.CdataSection;
            return false;
        }

        private bool CdataSectionEndState()
        {
            int c = Read();
            if (c == ']')
            {
                AppendText(']');
                return false;
            }
            if (c == '>')
            {
                _state = TokenizerState.Data;
                return false;
            }
            AppendText("]]");
            Unread();
            _state = TokenizerState.CdataSection;
            return false;
        }

        private static bool IsWhitespace(int c) => c is '\t' or '\n' or '\f' or ' ';

        private static bool IsAsciiAlpha(int c) => (uint)((c | 0x20) - 'a') <= 'z' - 'a';

        private static char ToLower(int c) => (char)(c is >= 'A' and <= 'Z' ? c + 0x20 : c);
    }
}
