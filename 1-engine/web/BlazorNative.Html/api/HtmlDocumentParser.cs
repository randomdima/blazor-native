using System;
using System.Collections.Generic;
using System.Text;
using BlazorNative.Dom;

namespace BlazorNative.Html
{
    /// <summary>What <see cref="HtmlDocumentParser.Run"/> stopped at.</summary>
    public enum HtmlParseStatus
    {
        /// <summary>Everything appended is parsed; more input (or <see cref="HtmlDocumentParser.Close"/>) lets it go on.</summary>
        NeedsInput,

        /// <summary>A script's end tag: <see cref="HtmlDocumentParser.PendingScript"/> waits for the browser (<see cref="HtmlDocumentParser.Resume"/>).</summary>
        Script,

        /// <summary>The document is parsed (WHATWG HTML §13.2.7's "stop parsing").</summary>
        Done,
    }

    /// <summary>
    /// The HTML parser for one document (WHATWG HTML §13.2; Browser-Requirements.md WR1–WR3): bytes or text appended as
    /// they arrive, parsed as far as they go, the <see cref="Document"/> usable throughout; the encoding sniffed from the
    /// bytes; a pause at each script's end tag for the browser, which runs it, <c>document.write</c> included.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The engine runs no script (Design.md §1): at a script's end tag the parser calls <see cref="ScriptReached"/>, which
    /// runs an inline script then and there and says whether parsing goes on; without one, or when it says not yet (an
    /// external script still loading), <see cref="Run"/> returns <see cref="HtmlParseStatus.Script"/>, and parsing goes
    /// on with <see cref="Resume"/>. While a script runs from either, <see cref="Write"/> inserts text at the insertion
    /// point (§8.4.3) and parses it there and then. Script points are reported only with <see cref="Scripting"/> on.
    /// </para>
    /// <para>
    /// Used from one thread at a time, as the document is. The encoding: a byte order mark, else
    /// <see cref="TransportCharset"/>, is certain; else the prescan of the first 1024 bytes, else windows-1252, is
    /// tentative, and a <c>meta</c> declaring another changes to it when the text decoded so far reads the same in both
    /// (§13.2.3.4's change on the fly); a change that would need the document parsed again is ignored and kept in
    /// <see cref="EncodingChangeIgnored"/>.
    /// </para>
    /// </remarks>
    public sealed class HtmlDocumentParser
    {
        private readonly HtmlTokenizer _tokenizer;
        private readonly HtmlTreeBuilder _builder;
        private bool _started;
        private bool _done;
        private int _insertionPoint = -1;
        private readonly List<int> _savedInsertionPoints = new List<int>();
        private bool _written;

        // Bytes: those kept until the encoding is known, and while it is tentative (a meta may change it); the decoder.
        private byte[] _bytes = [];
        private int _byteCount;
        private Decoder _decoder;
        private char[] _decoded = [];
        private bool _bytesClosed;

        public HtmlDocumentParser(string source = null, AtomTable atoms = null)
        {
            Document = new Document(atoms ?? new AtomTable()) { Source = source };
            _tokenizer = new HtmlTokenizer(Document.Atoms);
            _builder = new HtmlTreeBuilder(Document, _tokenizer) { EncodingDeclared = EncodingDeclared };
        }

        public Document Document { get; }

        /// <summary>
        /// Whether scripting is enabled for the document (§13.2.4.5): <c>noscript</c>'s content is then raw text, and
        /// scripts are reported. Set before the first <see cref="Run"/>.
        /// </summary>
        public bool Scripting
        {
            get => _builder.Scripting;
            set
            {
                if (_started)
                    throw new InvalidOperationException("set before parsing starts");
                _builder.Scripting = value;
                Document.Scripting = value;
            }
        }

        /// <summary>The charset the transport gave (HTTP's Content-Type), set before the first bytes; null for none.</summary>
        public string TransportCharset { get; set; }

        /// <summary>The encoding the bytes are decoded in, by its standard name; null until known, and for text appended as text.</summary>
        public string EncodingName { get; private set; }

        /// <summary>Whether <see cref="EncodingName"/> is certain, or tentative (a <c>meta</c> may still change it).</summary>
        public bool EncodingCertain { get; private set; }

        /// <summary>An encoding a <c>meta</c> declared that the parser could not change to without parsing again; null for none.</summary>
        public string EncodingChangeIgnored { get; private set; }

        /// <summary>
        /// Called at each script's end tag while <see cref="Scripting"/> is on, with the script element, the insertion point
        /// set for <see cref="Write"/>: true when the script ran and parsing goes on, false to pause until <see cref="Resume"/>.
        /// </summary>
        public Func<Element, bool> ScriptReached { get; set; }

        /// <summary>The script the parser paused at; null while it is not paused.</summary>
        public Element PendingScript { get; private set; }

        /// <summary>The parse errors so far (§13.2.2): counted, not kept, as the parser recovers from each.</summary>
        public int ErrorCount => _tokenizer.ErrorCount;

        public bool IsDone => _done;

        /// <summary>The characters (and bytes) the parser's buffers can hold now, for tests of what it keeps.</summary>
        internal long HeldCapacity => _tokenizer.HeldCapacity + _builder.HeldCapacity + _decoded.Length + _bytes.Length;

        /// <summary>Appends text, already decoded: the input is then text, its encoding the caller's.</summary>
        public void Append(ReadOnlySpan<char> text)
        {
            if (_decoder != null || _byteCount > 0)
                throw new InvalidOperationException("the input is bytes");
            EncodingCertain = true;
            _tokenizer.Append(text);
        }

        /// <summary>Appends bytes as they arrive; they are decoded once their encoding is known (see the remarks).</summary>
        public void Append(ReadOnlySpan<byte> bytes)
        {
            if (_bytesClosed)
                throw new InvalidOperationException("the input was closed");
            if (_decoder == null)
            {
                Keep(bytes);
                if (ChooseEncoding(final: false))
                    DecodeKept(flush: false);
                return;
            }
            if (!EncodingCertain)
                Keep(bytes);
            Decode(bytes, flush: false);
        }

        private int _bomLength;

        private void Keep(ReadOnlySpan<byte> bytes)
        {
            if (_byteCount + bytes.Length > _bytes.Length)
                Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, Math.Max(_byteCount + bytes.Length, 4096)));
            bytes.CopyTo(_bytes.AsSpan(_byteCount));
            _byteCount += bytes.Length;
        }

        /// <summary>The bytes kept while the encoding was sought, decoded once it is known; forgotten when it is certain.</summary>
        private void DecodeKept(bool flush)
        {
            Decode(_bytes.AsSpan(_bomLength, _byteCount - _bomLength), flush);
            if (EncodingCertain)
                ForgetBytes();
        }

        /// <summary>
        /// The encoding sniffing algorithm (§13.2.3.2) over the bytes kept: false while it waits for more (a BOM's bytes, or
        /// the prescan's 1024) before <paramref name="final"/>.
        /// </summary>
        private bool ChooseEncoding(bool final)
        {
            ReadOnlySpan<byte> bytes = _bytes.AsSpan(0, _byteCount);
            if (bytes.Length < 3 && !final && (bytes.Length == 0 || bytes[0] is 0xEF or 0xFE or 0xFF))
                return false;
            HtmlEncodings.Entry encoding = EncodingSniffer.Bom(bytes, out _bomLength);
            bool certain = encoding != null;
            if (encoding == null && TransportCharset != null && HtmlEncodings.FromLabel(TransportCharset) is { } transport)
                (encoding, certain) = (transport, true);
            if (encoding == null)
            {
                if (bytes.Length < EncodingSniffer.PrescanLength && !final)
                    return false;
                encoding = EncodingSniffer.Prescan(bytes[..Math.Min(bytes.Length, EncodingSniffer.PrescanLength)]) ?? HtmlEncodings.Windows1252;
            }
            if (encoding == HtmlEncodings.Utf16BE || encoding == HtmlEncodings.Utf16LE)
                certain = true;
            Use(encoding, certain, encoding.Encoding.GetDecoder());
            return true;
        }

        private void Use(HtmlEncodings.Entry encoding, bool certain, Decoder decoder)
        {
            EncodingName = encoding.Name;
            EncodingCertain = certain;
            _decoder = decoder;
        }

        private void ForgetBytes()
        {
            _bytes = [];
            _byteCount = 0;
        }

        private void Decode(ReadOnlySpan<byte> bytes, bool flush)
        {
            int count = _decoder.GetCharCount(bytes, flush);
            if (count > _decoded.Length)
                _decoded = new char[Math.Max(count, 4096)];
            int written = _decoder.GetChars(bytes, _decoded, flush);
            _tokenizer.Append(_decoded.AsSpan(0, written));
        }

        /// <summary>
        /// A <c>meta</c>'s declared encoding (§13.2.3.4): while the encoding is tentative, used from where the tokenizer is
        /// when everything read so far decodes the same in it; otherwise the encoding becomes certain as it is.
        /// </summary>
        private void EncodingDeclared(string label)
        {
            if (EncodingCertain || _decoder == null)
                return;
            HtmlEncodings.Entry declared = HtmlEncodings.FromLabel(label);
            if (declared == null)
                return;
            if (declared == HtmlEncodings.Utf16BE || declared == HtmlEncodings.Utf16LE)
                declared = HtmlEncodings.Utf8;
            else if (declared.Name == "x-user-defined")
                declared = HtmlEncodings.Windows1252;
            if (declared.Name != EncodingName)
            {
                // The bytes so far decoded anew (a sequence split at their end stays in the decoder for the next), normalised
                // as the tokenizer's input is: what it has read must read the same.
                Decoder decoder = declared.Encoding.GetDecoder();
                ReadOnlySpan<byte> bytes = _bytes.AsSpan(_bomLength, _byteCount - _bomLength);
                var chars = new char[decoder.GetCharCount(bytes, flush: _bytesClosed)];
                decoder.GetChars(bytes, chars, flush: _bytesClosed);
                var again = new HtmlTokenizer(Document.Atoms);
                again.Append(chars);
                int read = _tokenizer.Position;
                if (_written || !_tokenizer.SameAs(again, read))
                    EncodingChangeIgnored = declared.Name;
                else
                {
                    _tokenizer.ReplaceRest(read, again.Rest(read));
                    Use(declared, certain: true, decoder);
                }
            }
            EncodingCertain = true;
            ForgetBytes();
        }

        /// <summary>The end of the input: the bytes' last characters decoded, and the end-of-file after them.</summary>
        public void Close()
        {
            if (_bytesClosed)
                return;
            _bytesClosed = true;
            if (_decoder == null && _byteCount > 0)
            {
                ChooseEncoding(final: true);
                DecodeKept(flush: true);
            }
            else if (_decoder != null)
                Decode([], flush: true);
            _tokenizer.Close();
        }

        /// <summary>Parses what has been appended, until it runs out, a script waits, or the document is done.</summary>
        public HtmlParseStatus Run()
        {
            _started = true;
            if (_done)
                return HtmlParseStatus.Done;
            if (PendingScript != null)
                return HtmlParseStatus.Script;
            _tokenizer.Limit = int.MaxValue;
            HtmlParseStatus status = Parse(nested: false);
            _builder.FlushPendingText();
            if (_done)
                Release();
            else if (EncodingCertain)
                _tokenizer.DropConsumed();
            return status;
        }

        /// <summary>
        /// Goes on after <see cref="PendingScript"/>: <paramref name="execute"/> (the script, run by the browser) is called
        /// first with the insertion point set for <see cref="Write"/>, then parsing continues as <see cref="Run"/> does.
        /// </summary>
        public HtmlParseStatus Resume(Action execute = null)
        {
            BeginScript();
            try
            {
                execute?.Invoke();
            }
            finally
            {
                EndScript();
            }
            return Run();
        }

        /// <summary>
        /// The browser begins running <see cref="PendingScript"/> (returned), which it may do asynchronously: until
        /// <see cref="EndScript"/>, <see cref="Write"/> inserts at the insertion point after the script and parses there and
        /// then. Then <see cref="Run"/> goes on. <see cref="Resume"/> is the three in one, for a script run synchronously.
        /// </summary>
        public Element BeginScript()
        {
            Element script = PendingScript ?? throw new InvalidOperationException("the parser is not paused at a script");
            PendingScript = null;
            _insertionPoint = _tokenizer.Position;
            return script;
        }

        /// <summary>The script <see cref="BeginScript"/> began has run: the insertion point is undefined again.</summary>
        public void EndScript() => _insertionPoint = -1;

        /// <summary>
        /// <c>document.write</c> while a script runs from a script point (§8.4.3): <paramref name="text"/> inserted at the
        /// insertion point, and parsed up to it there and then unless the parser is paused, where it waits. False when there
        /// is no insertion point: a write from anywhere else opens a new document, which is the browser's to do.
        /// </summary>
        public bool Write(string text)
        {
            if (_insertionPoint < 0 || _done)
                return false;
            int at = _insertionPoint;
            int end = _tokenizer.Insert(at, text);
            int count = end - at;
            _written = true;
            _insertionPoint = end;
            for (int i = 0; i < _savedInsertionPoints.Count; i++)
            {
                if (_savedInsertionPoints[i] >= at)
                    _savedInsertionPoints[i] += count;
            }
            if (PendingScript != null)
                return true;
            int limit = _tokenizer.Limit;
            Parse(nested: true);
            _tokenizer.Limit = limit;
            _builder.FlushPendingText();
            return true;
        }

        /// <summary>
        /// Every buffer let go once the document is parsed: the input, the decoder's, the tokenizer's and the tree builder's.
        /// A caller that keeps the parser (a browser's page, for <c>document.write</c>) kept them all for the document's
        /// life: 2–6.6 MB a document on GitHub, Wikipedia and YouTube (Memory-Plan.md §9).
        /// </summary>
        private void Release()
        {
            _tokenizer.Release();
            _builder.Release();
            _decoded = [];
            ForgetBytes();
        }

        /// <summary>The token loop: to the input's end, or (<paramref name="nested"/>, a write's) to the insertion point.</summary>
        private HtmlParseStatus Parse(bool nested)
        {
            while (true)
            {
                if (nested)
                {
                    _tokenizer.Limit = _insertionPoint;
                    if (_tokenizer.Position >= _insertionPoint)
                        return HtmlParseStatus.NeedsInput;
                }
                if (!_tokenizer.Next(out HtmlToken token))
                    return HtmlParseStatus.NeedsInput;
                _builder.Process(token);
                if (_builder.Stopped)
                {
                    _done = true;
                    return HtmlParseStatus.Done;
                }
                if (_builder.ScriptEnded is { } script)
                {
                    _builder.ScriptEnded = null;
                    if (Scripting && !ScriptRan(script))
                        return HtmlParseStatus.Script;
                }
            }
        }

        /// <summary>A script point (§13.2.6.4.8): the script given to <see cref="ScriptReached"/>, the insertion point set while it runs; false when the parser pauses.</summary>
        private bool ScriptRan(Element script)
        {
            _builder.FlushPendingText();
            if (ScriptReached == null)
            {
                PendingScript = script;
                return false;
            }
            _savedInsertionPoints.Add(_insertionPoint);
            _insertionPoint = _tokenizer.Position;
            int limit = _tokenizer.Limit;
            bool ran;
            try
            {
                ran = ScriptReached(script);
            }
            finally
            {
                _tokenizer.Limit = limit;
                _insertionPoint = _savedInsertionPoints[^1];
                _savedInsertionPoints.RemoveAt(_savedInsertionPoints.Count - 1);
            }
            if (!ran)
                PendingScript = script;
            return ran && PendingScript == null;
        }
    }
}
