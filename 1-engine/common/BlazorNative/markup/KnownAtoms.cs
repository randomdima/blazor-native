using System;

namespace BlazorNative
{
    /// <summary>
    /// The names every <see cref="AtomTable"/> starts with, so their atoms are the same constants everywhere: the elements
    /// the engine knows, then the attributes it reads. <see cref="Names"/> and the constants must stay in the same order
    /// (a test checks).
    /// </summary>
    public static class KnownAtoms
    {
        // Elements: the document's structure, text-level semantics, and what U1's pages use.
        public const int Html = 0, Head = 1, Body = 2, Title = 3, Meta = 4, Link = 5, Style = 6, Script = 7, Base = 8;
        public const int Div = 9, Span = 10, P = 11, A = 12, B = 13, I = 14, Strong = 15, Em = 16, Code = 17, Pre = 18;
        public const int Br = 19, Hr = 20, Img = 21, H1 = 22, H2 = 23, H3 = 24, H4 = 25, H5 = 26, H6 = 27;
        public const int Ul = 28, Ol = 29, Li = 30, Section = 31, Header = 32, Footer = 33, Nav = 34, Main = 35, Article = 36, Aside = 37;
        public const int Small = 38, Sub = 39, Sup = 40, U = 41, S = 42, Mark = 43, Label = 44, Button = 45, Input = 46, Textarea = 47;
        public const int Area = 48, Col = 49, Embed = 50, Source = 51, Track = 52, Wbr = 53, Blockquote = 54, Figure = 55, Figcaption = 56;
        public const int Select = 57, Option = 58, Optgroup = 59, Iframe = 60;
        public const int Table = 61, Caption = 62, Colgroup = 63, Thead = 64, Tbody = 65, Tfoot = 66, Tr = 67, Td = 68, Th = 69;

        /// <summary>The first atom that is not an element name.</summary>
        public const int FirstAttribute = 70;

        // Attributes; the style attribute is the style element's atom, and span the span element's, as one name is one atom.
        public const int Id = 70, Class = 71, Href = 72, Src = 73, Rel = 74, Type = 75, Name = 76, Alt = 77;
        public const int Width = 78, Height = 79, Content = 80, Value = 81, Checked = 82, Selected = 83, Disabled = 84;
        public const int Placeholder = 85, Tabindex = 86, For = 87, Start = 88, Rows = 89, Cols = 90, Size = 91;
        public const int Colspan = 92, Rowspan = 93;

        // The names the HTML parser's tree builder tests (WHATWG HTML §13.2.6), the elements it knows beyond those above and
        // the attributes it reads, so that it compares constants (Browser-Requirements.md WR43). They are not known elements
        // to the strict parser (<see cref="IsKnownElement"/>), which warns of them as before.
        /// <summary>The first of the parser's names.</summary>
        public const int FirstParserName = 94;

        public const int Address = 94, Applet = 95, Basefont = 96, Bgsound = 97, Big = 98, Center = 99, Dd = 100, Details = 101;
        public const int Dialog = 102, Dir = 103, Dl = 104, Dt = 105, Fieldset = 106, Font = 107, Form = 108, Frame = 109;
        public const int Frameset = 110, Hgroup = 111, Image = 112, Keygen = 113, Listing = 114, Marquee = 115, Menu = 116, Nobr = 117;
        public const int Noembed = 118, Noframes = 119, Noscript = 120, Object = 121, Param = 122, Plaintext = 123, Rb = 124, Rp = 125;
        public const int Rt = 126, Rtc = 127, Ruby = 128, Search = 129, Strike = 130, Summary = 131, Template = 132, Tt = 133;
        public const int Var = 134, Xmp = 135, Math = 136, Svg = 137, Mi = 138, Mo = 139, Mn = 140, Ms = 141;
        public const int Mtext = 142, AnnotationXml = 143, Mglyph = 144, Malignmark = 145, ForeignObject = 146, Desc = 147, Encoding = 148, Color = 149;
        public const int Face = 150, Charset = 151, HttpEquiv = 152;

        // Elements the engine draws beyond the strict parser's (Web-Pages-Plan.md WE23).
        public const int Canvas = 153;

        /// <summary>How many there are: <see cref="Css.CssKeywords"/> come next.</summary>
        public const int Count = 154;

        public static readonly string[] Names =
        [
            "html", "head", "body", "title", "meta", "link", "style", "script", "base",
            "div", "span", "p", "a", "b", "i", "strong", "em", "code", "pre",
            "br", "hr", "img", "h1", "h2", "h3", "h4", "h5", "h6",
            "ul", "ol", "li", "section", "header", "footer", "nav", "main", "article", "aside",
            "small", "sub", "sup", "u", "s", "mark", "label", "button", "input", "textarea",
            "area", "col", "embed", "source", "track", "wbr", "blockquote", "figure", "figcaption",
            "select", "option", "optgroup", "iframe",
            "table", "caption", "colgroup", "thead", "tbody", "tfoot", "tr", "td", "th",
            "id", "class", "href", "src", "rel", "type", "name", "alt",
            "width", "height", "content", "value", "checked", "selected", "disabled",
            "placeholder", "tabindex", "for", "start", "rows", "cols", "size",
            "colspan", "rowspan",
            "address", "applet", "basefont", "bgsound", "big", "center", "dd", "details",
            "dialog", "dir", "dl", "dt", "fieldset", "font", "form", "frame",
            "frameset", "hgroup", "image", "keygen", "listing", "marquee", "menu", "nobr",
            "noembed", "noframes", "noscript", "object", "param", "plaintext", "rb", "rp",
            "rt", "rtc", "ruby", "search", "strike", "summary", "template", "tt",
            "var", "xmp", "math", "svg", "mi", "mo", "mn", "ms",
            "mtext", "annotation-xml", "mglyph", "malignmark", "foreignObject", "desc", "encoding", "color",
            "face", "charset", "http-equiv",
            "canvas",
        ];

        public static bool IsKnownElement(int atom) => atom >= 0 && atom < FirstAttribute || atom == Canvas;

        /// <summary>
        /// A valid custom element name (HTML §4.13.3): a lowercase ASCII letter, then name characters with a hyphen among them,
        /// none an uppercase ASCII letter, and not one of the hyphenated names SVG and MathML took.
        /// </summary>
        public static bool IsCustomElementName(ReadOnlySpan<char> name)
        {
            if (name.Length < 2 || !char.IsAsciiLetterLower(name[0]) || !name.Contains('-'))
                return false;
            foreach (char c in name)
            {
                if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && !IsCustomNameChar(c))
                    return false;
            }
            return name switch
            {
                "annotation-xml" or "color-profile" or "font-face" or "font-face-src" or "font-face-uri" or "font-face-format"
                    or "font-face-name" or "missing-glyph" => false,
                _ => true,
            };
        }

        /// <summary>
        /// A character of a custom element name besides ASCII letters and digits (HTML's PCENChar); a surrogate stands for the
        /// planes above, which PCENChar takes up to U+EFFFF.
        /// </summary>
        public static bool IsCustomNameChar(char c) => c is '-' or '.' or '_' or '·'
            or >= 'À' and <= 'Ö' or >= 'Ø' and <= 'ö' or >= 'ø' and <= 'ͽ' or >= 'Ϳ' and <= '῿'
            or '‌' or '‍' or '‿' or '⁀' or >= '⁰' and <= '↏' or >= 'Ⰰ' and <= '⿯'
            or >= '、' and <= '퟿' or >= '\uD800' and <= '\uDFFF' or >= '豈' and <= '﷏' or >= 'ﷰ' and <= '�';

        /// <summary>HTML's void elements: no content and no end tag.</summary>
        public static bool IsVoid(int atom) => atom is Meta or Link or Base or Br or Hr or Img or Input or Area or Col or Embed or Source or Track or Wbr;
    }
}
