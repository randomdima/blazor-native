using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text;

namespace BlazorNative.Html
{
    /// <summary>
    /// The Encoding Standard's encodings that HTML supports (WHATWG HTML §13.2.3.3), found by label (Encoding §4.2) and
    /// decoded by .NET's encodings: UTF-8 and UTF-16 built in, the rest through <see cref="CodePagesEncodingProvider"/>.
    /// </summary>
    /// <remarks>
    /// ISO-8859-10, -14 and -16, which .NET's code pages lack, are not found: a label naming one is ignored as an unknown
    /// label is; so is the replacement encoding's. x-user-defined decodes as windows-1252, which HTML changes it to wherever
    /// a document declares it.
    /// </remarks>
    public static class HtmlEncodings
    {
        /// <summary>An encoding by its standard name (lower case, as the Encoding Standard's names are compared) and its .NET code page.</summary>
        public sealed record Entry(string Name, int CodePage)
        {
            private Encoding _encoding;

            /// <summary>The decoder's encoding: invalid input decoded as U+FFFD; null when this runtime cannot decode it.</summary>
            public Encoding Encoding => _encoding ??= Create(CodePage);
        }

        public static readonly Entry Utf8 = new Entry("utf-8", 65001);
        public static readonly Entry Utf16LE = new Entry("utf-16le", 1200);
        public static readonly Entry Utf16BE = new Entry("utf-16be", 1201);
        public static readonly Entry Windows1252 = new Entry("windows-1252", 1252);

        private static readonly FrozenDictionary<string, Entry> Labels = Build(
            (Utf8, "unicode-1-1-utf-8 unicode11utf8 unicode20utf8 utf-8 utf8 x-unicode20utf8"),
            (new Entry("ibm866", 866), "866 cp866 csibm866 ibm866"),
            (new Entry("iso-8859-2", 28592), "csisolatin2 iso-8859-2 iso-ir-101 iso8859-2 iso88592 iso_8859-2 iso_8859-2:1987 l2 latin2"),
            (new Entry("iso-8859-3", 28593), "csisolatin3 iso-8859-3 iso-ir-109 iso8859-3 iso88593 iso_8859-3 iso_8859-3:1988 l3 latin3"),
            (new Entry("iso-8859-4", 28594), "csisolatin4 iso-8859-4 iso-ir-110 iso8859-4 iso88594 iso_8859-4 iso_8859-4:1988 l4 latin4"),
            (new Entry("iso-8859-5", 28595), "csisolatincyrillic cyrillic iso-8859-5 iso-ir-144 iso8859-5 iso88595 iso_8859-5 iso_8859-5:1988"),
            (new Entry("iso-8859-6", 28596), "arabic asmo-708 csiso88596e csiso88596i csisolatinarabic ecma-114 iso-8859-6 iso-8859-6-e iso-8859-6-i iso-ir-127 iso8859-6 iso88596 iso_8859-6 iso_8859-6:1987"),
            (new Entry("iso-8859-7", 28597), "csisolatingreek ecma-118 elot_928 greek greek8 iso-8859-7 iso-ir-126 iso8859-7 iso88597 iso_8859-7 iso_8859-7:1987 sun_eu_greek"),
            (new Entry("iso-8859-8", 28598), "csiso88598e csisolatinhebrew hebrew iso-8859-8 iso-8859-8-e iso-ir-138 iso8859-8 iso88598 iso_8859-8 iso_8859-8:1988 visual"),
            (new Entry("iso-8859-8-i", 38598), "csiso88598i iso-8859-8-i logical"),
            (new Entry("iso-8859-13", 28603), "iso-8859-13 iso8859-13 iso885913"),
            (new Entry("iso-8859-15", 28605), "csisolatin9 iso-8859-15 iso8859-15 iso885915 iso_8859-15 l9"),
            (new Entry("koi8-r", 20866), "cskoi8r koi koi8 koi8-r koi8_r"),
            (new Entry("koi8-u", 21866), "koi8-ru koi8-u"),
            (new Entry("macintosh", 10000), "csmacintosh mac macintosh x-mac-roman"),
            (new Entry("windows-874", 874), "dos-874 iso-8859-11 iso8859-11 iso885911 tis-620 windows-874"),
            (new Entry("windows-1250", 1250), "cp1250 windows-1250 x-cp1250"),
            (new Entry("windows-1251", 1251), "cp1251 windows-1251 x-cp1251"),
            (Windows1252, "ansi_x3.4-1968 ascii cp1252 cp819 csisolatin1 ibm819 iso-8859-1 iso-ir-100 iso8859-1 iso88591 iso_8859-1 iso_8859-1:1987 l1 latin1 us-ascii windows-1252 x-cp1252"),
            (new Entry("windows-1253", 1253), "cp1253 windows-1253 x-cp1253"),
            (new Entry("windows-1254", 1254), "cp1254 csisolatin5 iso-8859-9 iso-ir-148 iso8859-9 iso88599 iso_8859-9 iso_8859-9:1989 l5 latin5 windows-1254 x-cp1254"),
            (new Entry("windows-1255", 1255), "cp1255 windows-1255 x-cp1255"),
            (new Entry("windows-1256", 1256), "cp1256 windows-1256 x-cp1256"),
            (new Entry("windows-1257", 1257), "cp1257 windows-1257 x-cp1257"),
            (new Entry("windows-1258", 1258), "cp1258 windows-1258 x-cp1258"),
            (new Entry("x-mac-cyrillic", 10007), "x-mac-cyrillic x-mac-ukrainian"),
            (new Entry("gbk", 936), "chinese csgb2312 csiso58gb231280 gb2312 gb_2312 gb_2312-80 gbk iso-ir-58 x-gbk"),
            (new Entry("gb18030", 54936), "gb18030"),
            (new Entry("big5", 950), "big5 big5-hkscs cn-big5 csbig5 x-x-big5"),
            (new Entry("euc-jp", 51932), "cseucpkdfmtjapanese euc-jp x-euc-jp"),
            (new Entry("iso-2022-jp", 50220), "csiso2022jp iso-2022-jp"),
            (new Entry("shift_jis", 932), "csshiftjis ms932 ms_kanji shift-jis shift_jis sjis windows-31j x-sjis"),
            (new Entry("euc-kr", 51949), "cseuckr csksc56011987 euc-kr iso-ir-149 korean ks_c_5601-1987 ks_c_5601-1989 ksc5601 ksc_5601 windows-949"),
            (Utf16BE, "unicodefffe utf-16be"),
            (Utf16LE, "csunicode iso-10646-ucs-2 ucs-2 unicode unicodefeff utf-16 utf-16le"),
            (new Entry("x-user-defined", 1252), "x-user-defined"));

        private static FrozenDictionary<string, Entry> Build(params (Entry Entry, string Labels)[] encodings)
        {
            var labels = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach ((Entry entry, string names) in encodings)
            {
                foreach (string label in names.Split(' '))
                    labels.Add(label, entry);
            }
            return labels.ToFrozenDictionary(StringComparer.Ordinal);
        }

        /// <summary>Get an encoding (Encoding §4.2): <paramref name="label"/> without its ASCII whitespace, in ASCII lower case; null for none, or one this runtime cannot decode.</summary>
        public static Entry FromLabel(ReadOnlySpan<char> label)
        {
            label = label.Trim("\t\n\f\r ");
            if (label.IsEmpty || label.Length > 32)
                return null;
            Span<char> lower = stackalloc char[label.Length];
            for (int i = 0; i < label.Length; i++)
                lower[i] = label[i] is >= 'A' and <= 'Z' ? (char)(label[i] + 0x20) : label[i];
            return Labels.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(lower, out Entry entry) && entry.Encoding != null ? entry : null;
        }

        private static Encoding Create(int codePage)
        {
            switch (codePage)
            {
                case 65001:
                    return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
                case 1200:
                    return new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false);
                case 1201:
                    return new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: false);
            }
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            try
            {
                return Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback("�"));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            {
                return null;
            }
        }
    }
}
