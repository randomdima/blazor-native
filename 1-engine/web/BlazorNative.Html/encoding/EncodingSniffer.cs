using System;
using System.Text;

namespace BlazorNative.Html
{
    /// <summary>
    /// The encoding sniffing algorithm's parts (WHATWG HTML §13.2.3.2): the byte order mark, the prescan of a document's
    /// first bytes for a <c>meta</c> or an XML declaration, and a <c>meta</c>'s <c>content</c> charset (§2.6.4's "extracting a
    /// character encoding from a meta element").
    /// </summary>
    public static class EncodingSniffer
    {
        /// <summary>How many bytes the prescan reads (the standard encourages 1024).</summary>
        public const int PrescanLength = 1024;

        /// <summary>BOM sniffing (Encoding §6): the encoding <paramref name="bytes"/> starts with a mark of, and the mark's length; null for none.</summary>
        public static HtmlEncodings.Entry Bom(ReadOnlySpan<byte> bytes, out int length)
        {
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            {
                length = 3;
                return HtmlEncodings.Utf8;
            }
            length = 2;
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
                return HtmlEncodings.Utf16BE;
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
                return HtmlEncodings.Utf16LE;
            length = 0;
            return null;
        }

        /// <summary>
        /// Prescan a byte stream to determine its encoding (§13.2.3.2) over <paramref name="bytes"/>, the document's first
        /// bytes: null when it finds none.
        /// </summary>
        public static HtmlEncodings.Entry Prescan(ReadOnlySpan<byte> bytes)
        {
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0x3C, 0x00, 0x3F, 0x00, 0x78, 0x00]))
                return HtmlEncodings.Utf16LE;
            if (bytes.StartsWith((ReadOnlySpan<byte>)[0x00, 0x3C, 0x00, 0x3F, 0x00, 0x78]))
                return HtmlEncodings.Utf16BE;
            var scan = new Prescanner(bytes);
            return scan.Run() ?? XmlEncoding(bytes);
        }

        /// <summary>The prescan's walk: <see cref="Run"/> ends with null when the bytes run out.</summary>
        private ref struct Prescanner(ReadOnlySpan<byte> bytes)
        {
            private readonly ReadOnlySpan<byte> _bytes = bytes;
            private int _position;
            private readonly StringBuilder _name = new StringBuilder();
            private readonly StringBuilder _value = new StringBuilder();

            public HtmlEncodings.Entry Run()
            {
                for (; _position < _bytes.Length; _position++)
                {
                    ReadOnlySpan<byte> rest = _bytes[_position..];
                    if (rest.StartsWith("<!--"u8))
                    {
                        int end = rest[2..].IndexOf("-->"u8);
                        if (end < 0)
                            return null;
                        _position += 2 + end + 2;
                    }
                    else if (rest.Length >= 6 && rest[0] == '<' && (rest[1] | 0x20) == 'm' && (rest[2] | 0x20) == 'e' && (rest[3] | 0x20) == 't'
                             && (rest[4] | 0x20) == 'a' && rest[5] is 0x09 or 0x0A or 0x0C or 0x0D or 0x20 or 0x2F)
                    {
                        _position += 5;
                        if (Meta() is { } found)
                            return found;
                    }
                    else if (rest.Length >= 2 && rest[0] == '<' && (IsAsciiAlpha(rest[1]) || rest.Length >= 3 && rest[1] == '/' && IsAsciiAlpha(rest[2])))
                    {
                        while (_position < _bytes.Length && _bytes[_position] is not (0x09 or 0x0A or 0x0C or 0x0D or 0x20 or 0x3E))
                            _position++;
                        while (Attribute(out _, out _) == AttributeResult.Found)
                        {
                        }
                        if (_position >= _bytes.Length)
                            return null;
                    }
                    else if (rest.StartsWith("<!"u8) || rest.StartsWith("</"u8) || rest.StartsWith("<?"u8))
                    {
                        int end = rest.IndexOf((byte)'>');
                        if (end < 0)
                            return null;
                        _position += end;
                    }
                }
                return null;
            }

            /// <summary>A <c>meta</c>'s attributes, after its name: its charset when it declares one.</summary>
            private HtmlEncodings.Entry Meta()
            {
                var names = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                bool gotPragma = false;
                bool? needPragma = null;
                HtmlEncodings.Entry charset = null;
                bool charsetFailed = false;
                while (true)
                {
                    AttributeResult result = Attribute(out string name, out string value);
                    if (result == AttributeResult.RanOut)
                        return null;
                    if (result == AttributeResult.None)
                        break;
                    if (!names.Add(name))
                        continue;
                    if (name == "http-equiv")
                    {
                        if (value == "content-type")
                            gotPragma = true;
                    }
                    else if (name == "content")
                    {
                        if (charset == null && !charsetFailed && CharsetOfContentType(value) is { } label)
                        {
                            charset = HtmlEncodings.FromLabel(label);
                            charsetFailed = charset == null;
                            needPragma = true;
                        }
                    }
                    else if (name == "charset")
                    {
                        charset = HtmlEncodings.FromLabel(value);
                        charsetFailed = charset == null;
                        needPragma = false;
                    }
                }
                if (needPragma == null || needPragma == true && !gotPragma || charset == null)
                    return null;
                if (charset == HtmlEncodings.Utf16BE || charset == HtmlEncodings.Utf16LE)
                    return HtmlEncodings.Utf8;
                return charset.Name == "x-user-defined" ? HtmlEncodings.Windows1252 : charset;
            }

            private enum AttributeResult
            {
                Found,
                None,
                RanOut,
            }

            /// <summary>Get an attribute (§13.2.3.2): its name and value, lower-cased; None at a '&gt;', RanOut past the bytes.</summary>
            private AttributeResult Attribute(out string name, out string value)
            {
                name = value = null;
                _name.Clear();
                _value.Clear();
                while (true)
                {
                    if (_position >= _bytes.Length)
                        return AttributeResult.RanOut;
                    byte b = _bytes[_position];
                    if (b is 0x09 or 0x0A or 0x0C or 0x0D or 0x20 or 0x2F)
                    {
                        _position++;
                        continue;
                    }
                    if (b == 0x3E)
                        return AttributeResult.None;
                    break;
                }
                while (true)
                {
                    if (_position >= _bytes.Length)
                        return AttributeResult.RanOut;
                    byte b = _bytes[_position];
                    if (b == 0x3D && _name.Length > 0)
                    {
                        _position++;
                        goto Value;
                    }
                    if (b is 0x09 or 0x0A or 0x0C or 0x0D or 0x20)
                        break;
                    if (b is 0x2F or 0x3E)
                        return Done(out name, out value);
                    _name.Append(Lower(b));
                    _position++;
                }
                while (_position < _bytes.Length && _bytes[_position] is 0x09 or 0x0A or 0x0C or 0x0D or 0x20)
                    _position++;
                if (_position >= _bytes.Length)
                    return AttributeResult.RanOut;
                if (_bytes[_position] != 0x3D)
                    return Done(out name, out value);
                _position++;
            Value:
                while (_position < _bytes.Length && _bytes[_position] is 0x09 or 0x0A or 0x0C or 0x0D or 0x20)
                    _position++;
                if (_position >= _bytes.Length)
                    return AttributeResult.RanOut;
                byte first = _bytes[_position];
                if (first is 0x22 or 0x27)
                {
                    while (true)
                    {
                        _position++;
                        if (_position >= _bytes.Length)
                            return AttributeResult.RanOut;
                        if (_bytes[_position] == first)
                        {
                            _position++;
                            return Done(out name, out value);
                        }
                        _value.Append(Lower(_bytes[_position]));
                    }
                }
                if (first == 0x3E)
                    return Done(out name, out value);
                while (true)
                {
                    if (_position >= _bytes.Length)
                        return AttributeResult.RanOut;
                    byte b = _bytes[_position];
                    if (b is 0x09 or 0x0A or 0x0C or 0x0D or 0x20 or 0x3E)
                        return Done(out name, out value);
                    _value.Append(Lower(b));
                    _position++;
                }
            }

            private AttributeResult Done(out string name, out string value)
            {
                name = _name.ToString();
                value = _value.ToString();
                return AttributeResult.Found;
            }

            private static char Lower(byte b) => (char)(b is >= 0x41 and <= 0x5A ? b + 0x20 : b);
        }

        private static bool IsAsciiAlpha(byte b) => (uint)((b | 0x20) - 'a') <= 'z' - 'a';

        /// <summary>Get an XML encoding (§13.2.3.2): the encoding an XML declaration at the very start names; UTF-16 read as UTF-8.</summary>
        private static HtmlEncodings.Entry XmlEncoding(ReadOnlySpan<byte> bytes)
        {
            if (!bytes.StartsWith("<?xml"u8))
                return null;
            int end = bytes.IndexOf((byte)'>');
            if (end < 0)
                return null;
            ReadOnlySpan<byte> declaration = bytes[..end];
            int at = declaration.IndexOf("encoding"u8);
            if (at < 0)
                return null;
            int i = at + 8;
            while (i < declaration.Length && declaration[i] <= 0x20)
                i++;
            if (i >= declaration.Length || declaration[i] != '=')
                return null;
            i++;
            while (i < declaration.Length && declaration[i] <= 0x20)
                i++;
            if (i >= declaration.Length || declaration[i] is not ((byte)'"' or (byte)'\''))
                return null;
            byte quote = declaration[i++];
            int close = declaration[i..].IndexOf(quote);
            if (close < 0)
                return null;
            ReadOnlySpan<byte> name = declaration.Slice(i, close);
            foreach (byte b in name)
            {
                if (b <= 0x20)
                    return null;
            }
            HtmlEncodings.Entry encoding = HtmlEncodings.FromLabel(Encoding.Latin1.GetString(name));
            return encoding == HtmlEncodings.Utf16BE || encoding == HtmlEncodings.Utf16LE ? HtmlEncodings.Utf8 : encoding;
        }

        /// <summary>
        /// The charset label a <c>meta</c>'s <c>content</c> names (§2.6.4, "extracting a character encoding from a meta
        /// element"): what follows <c>charset=</c>, quoted or up to whitespace or ';'; null for none.
        /// </summary>
        public static string CharsetOfContentType(string content)
        {
            int position = 0;
            while (true)
            {
                int at = content.IndexOf("charset", position, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                    return null;
                int i = at + 7;
                while (i < content.Length && IsWhitespace(content[i]))
                    i++;
                if (i >= content.Length || content[i] != '=')
                {
                    position = i;
                    continue;
                }
                i++;
                while (i < content.Length && IsWhitespace(content[i]))
                    i++;
                if (i >= content.Length)
                    return null;
                char first = content[i];
                if (first is '"' or '\'')
                {
                    int close = content.IndexOf(first, i + 1);
                    return close < 0 ? null : content.Substring(i + 1, close - i - 1);
                }
                int end = i;
                while (end < content.Length && !IsWhitespace(content[end]) && content[end] != ';')
                    end++;
                return content[i..end];
            }
        }

        private static bool IsWhitespace(char c) => c is '\t' or '\n' or '\f' or '\r' or ' ';
    }
}
