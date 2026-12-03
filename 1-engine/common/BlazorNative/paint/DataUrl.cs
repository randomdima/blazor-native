using System;
using System.IO;
using System.Text;

namespace BlazorNative.Images
{
    /// <summary>
    /// <c>data:</c> URLs (RFC 2397, as the Fetch standard's data: URL processor reads them): a media type, then the bytes,
    /// percent-encoded or in base64. A resource the document carries, read without the resource port.
    /// </summary>
    public static class DataUrl
    {
        public static bool Is(string url) => url != null && url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

        /// <summary>The URL's bytes and its media type, lowercased and without parameters ("" when it names none).</summary>
        /// <exception cref="InvalidDataException">No comma, or base64 that does not decode.</exception>
        public static byte[] Decode(string url, out string mediaType)
        {
            int comma = url.IndexOf(',');
            if (!Is(url) || comma < 0)
                throw new InvalidDataException("a data: URL without a comma");
            ReadOnlySpan<char> header = url.AsSpan(5, comma - 5).Trim();
            bool base64 = false;
            int semicolon = header.LastIndexOf(';');
            if (semicolon >= 0 && header[(semicolon + 1)..].Trim().Equals("base64", StringComparison.OrdinalIgnoreCase))
            {
                base64 = true;
                header = header[..semicolon];
            }
            int parameters = header.IndexOf(';');
            mediaType = (parameters >= 0 ? header[..parameters] : header).Trim().ToString().ToLowerInvariant();
            byte[] bytes = PercentDecode(url.AsSpan(comma + 1));
            return base64 ? Base64(bytes) : bytes;
        }

        /// <summary>The body's bytes: %XX as the octet, everything else as its UTF-8.</summary>
        private static byte[] PercentDecode(ReadOnlySpan<char> body)
        {
            var bytes = new byte[Encoding.UTF8.GetMaxByteCount(body.Length)];
            int length = 0;
            Span<char> one = stackalloc char[2];
            for (int i = 0; i < body.Length; i++)
            {
                char c = body[i];
                if (c == '%' && i + 2 < body.Length && char.IsAsciiHexDigit(body[i + 1]) && char.IsAsciiHexDigit(body[i + 2]))
                {
                    bytes[length++] = (byte)(Hex(body[i + 1]) << 4 | Hex(body[i + 2]));
                    i += 2;
                }
                else if (c < 0x80)
                    bytes[length++] = (byte)c;
                else
                {
                    int count = char.IsHighSurrogate(c) && i + 1 < body.Length ? 2 : 1;
                    body.Slice(i, count).CopyTo(one);
                    length += Encoding.UTF8.GetBytes(one[..count], bytes.AsSpan(length));
                    i += count - 1;
                }
            }
            Array.Resize(ref bytes, length);
            return bytes;
        }

        private static int Hex(char c) => char.IsAsciiDigit(c) ? c - '0' : (c | 0x20) - 'a' + 10;

        /// <summary>Forgiving base64: ASCII white space dropped, padding optional.</summary>
        private static byte[] Base64(byte[] encoded)
        {
            var text = new StringBuilder(encoded.Length + 3);
            foreach (byte b in encoded)
            {
                if (b is not ((byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\f' or (byte)'\r'))
                    text.Append((char)b);
            }
            if (text.Length % 4 == 0 && text.Length > 0 && text[^1] == '=')
                text.Length -= text[^2] == '=' ? 2 : 1;
            if (text.Length % 4 == 1)
                throw new InvalidDataException("base64 of a length that does not decode");
            text.Append('=', (4 - text.Length % 4) % 4);
            try
            {
                return Convert.FromBase64String(text.ToString());
            }
            catch (FormatException)
            {
                throw new InvalidDataException("a data: URL's base64 does not decode");
            }
        }
    }
}
