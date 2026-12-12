using System;
using System.IO;
using System.Text;

namespace BlazorNative.Html.Tests
{
    /// <summary>
    /// html5lib-tests' encoding suite: each test's bytes parsed with no transport charset, the encoding the parser ends in
    /// (its sniffing: BOM, prescan, else windows-1252; then a <c>meta</c> past the prescan) compared with the expected one by name.
    /// </summary>
    internal static class EncodingSuite
    {
        public static FileResult Run(string file, StringBuilder failures)
        {
            string name = "encoding/" + Path.GetFileName(file);
            byte[] bytes = File.ReadAllBytes(file);
            int passed = 0, total = 0;
            int at = 0;
            while ((at = IndexOf(bytes, "#data\n"u8, at)) >= 0)
            {
                int start = at + 6;
                int encodingAt = IndexOf(bytes, "\n#encoding\n"u8, start);
                if (encodingAt < 0)
                    break;
                int nameStart = encodingAt + 11;
                int nameEnd = IndexOf(bytes, "\n"u8, nameStart);
                if (nameEnd < 0)
                    nameEnd = bytes.Length;
                string expected = Encoding.ASCII.GetString(bytes, nameStart, nameEnd - nameStart).Trim();
                byte[] data = bytes[start..encodingAt];
                total++;
                string got = Parse(data, null);
                if (got == HtmlEncodings.FromLabel(expected)?.Name)
                    passed++;
                else
                    failures.Append($"## {name} #{total}\n\n```html\n{Encoding.Latin1.GetString(data)}\n```\n\nexpected {expected}, got {got}\n\n");
                at = nameEnd;
            }
            return new FileResult(name, passed, total);
        }

        /// <summary>The encoding the parse ends in; a change it could not make on the fly made by parsing again, as a browser navigates again.</summary>
        private static string Parse(byte[] data, string charset)
        {
            var parser = new HtmlDocumentParser { TransportCharset = charset };
            parser.Append(data);
            parser.Close();
            while (parser.Run() == HtmlParseStatus.Script)
                parser.Resume();
            return parser.EncodingChangeIgnored is { } again && charset == null ? Parse(data, again) : parser.EncodingName;
        }

        private static int IndexOf(byte[] bytes, ReadOnlySpan<byte> value, int from)
        {
            int index = bytes.AsSpan(from).IndexOf(value);
            return index < 0 ? -1 : from + index;
        }
    }
}
