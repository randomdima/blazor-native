using BlazorNative.Dom;

namespace BlazorNative.Html
{
    /// <summary>The categories and scopes of WHATWG HTML §13.2.4.2–3, by an element's atom and namespace.</summary>
    internal static class ElementKinds
    {
        public static bool IsHtml(Element element, int tag) => element.Tag == tag && element.Namespace == ElementNamespace.Html;

        /// <summary>The special category (§13.2.4.2).</summary>
        public static bool IsSpecial(Element element) => element.Namespace switch
        {
            ElementNamespace.Html => element.Tag is KnownAtoms.Address or KnownAtoms.Applet or KnownAtoms.Area or KnownAtoms.Article or KnownAtoms.Aside
                or KnownAtoms.Base or KnownAtoms.Basefont or KnownAtoms.Bgsound or KnownAtoms.Blockquote or KnownAtoms.Body or KnownAtoms.Br
                or KnownAtoms.Button or KnownAtoms.Caption or KnownAtoms.Center or KnownAtoms.Col or KnownAtoms.Colgroup or KnownAtoms.Dd
                or KnownAtoms.Details or KnownAtoms.Dir or KnownAtoms.Div or KnownAtoms.Dl or KnownAtoms.Dt or KnownAtoms.Embed
                or KnownAtoms.Fieldset or KnownAtoms.Figcaption or KnownAtoms.Figure or KnownAtoms.Footer or KnownAtoms.Form or KnownAtoms.Frame
                or KnownAtoms.Frameset or KnownAtoms.H1 or KnownAtoms.H2 or KnownAtoms.H3 or KnownAtoms.H4 or KnownAtoms.H5 or KnownAtoms.H6
                or KnownAtoms.Head or KnownAtoms.Header or KnownAtoms.Hgroup or KnownAtoms.Hr or KnownAtoms.Html or KnownAtoms.Iframe
                or KnownAtoms.Img or KnownAtoms.Input or KnownAtoms.Keygen or KnownAtoms.Li or KnownAtoms.Link or KnownAtoms.Listing
                or KnownAtoms.Main or KnownAtoms.Marquee or KnownAtoms.Menu or KnownAtoms.Meta or KnownAtoms.Nav or KnownAtoms.Noembed
                or KnownAtoms.Noframes or KnownAtoms.Noscript or KnownAtoms.Object or KnownAtoms.Ol or KnownAtoms.P or KnownAtoms.Param
                or KnownAtoms.Plaintext or KnownAtoms.Pre or KnownAtoms.Script or KnownAtoms.Search or KnownAtoms.Section or KnownAtoms.Select
                or KnownAtoms.Source or KnownAtoms.Style or KnownAtoms.Summary or KnownAtoms.Table or KnownAtoms.Tbody or KnownAtoms.Td
                or KnownAtoms.Template or KnownAtoms.Textarea or KnownAtoms.Tfoot or KnownAtoms.Th or KnownAtoms.Thead or KnownAtoms.Title
                or KnownAtoms.Tr or KnownAtoms.Track or KnownAtoms.Ul or KnownAtoms.Wbr or KnownAtoms.Xmp,
            ElementNamespace.MathML => IsMathMLTextIntegrationPoint(element) || element.Tag == KnownAtoms.AnnotationXml,
            _ => element.Tag is KnownAtoms.ForeignObject or KnownAtoms.Desc or KnownAtoms.Title,
        };

        /// <summary>The elements that bound "has an element in scope" (§13.2.4.2).</summary>
        public static bool BoundsScope(Element element) => element.Namespace switch
        {
            ElementNamespace.Html => element.Tag is KnownAtoms.Applet or KnownAtoms.Caption or KnownAtoms.Html or KnownAtoms.Table or KnownAtoms.Td
                or KnownAtoms.Th or KnownAtoms.Marquee or KnownAtoms.Object or KnownAtoms.Select or KnownAtoms.Template,
            ElementNamespace.MathML => IsMathMLTextIntegrationPoint(element) || element.Tag == KnownAtoms.AnnotationXml,
            _ => element.Tag is KnownAtoms.ForeignObject or KnownAtoms.Desc or KnownAtoms.Title,
        };

        public static bool BoundsTableScope(Element element)
            => element.Namespace == ElementNamespace.Html && element.Tag is KnownAtoms.Html or KnownAtoms.Table or KnownAtoms.Template;

        /// <summary>The formatting category (§13.2.4.2), by tag; formatting elements are HTML elements.</summary>
        public static bool IsFormatting(int tag) => tag is KnownAtoms.A or KnownAtoms.B or KnownAtoms.Big or KnownAtoms.Code or KnownAtoms.Em
            or KnownAtoms.Font or KnownAtoms.I or KnownAtoms.Nobr or KnownAtoms.S or KnownAtoms.Small or KnownAtoms.Strike
            or KnownAtoms.Strong or KnownAtoms.Tt or KnownAtoms.U;

        /// <summary>What "generate implied end tags" pops (§13.2.6.3).</summary>
        public static bool HasImpliedEndTag(Element element) => element.Namespace == ElementNamespace.Html
            && element.Tag is KnownAtoms.Dd or KnownAtoms.Dt or KnownAtoms.Li or KnownAtoms.Optgroup or KnownAtoms.Option or KnownAtoms.P
                or KnownAtoms.Rb or KnownAtoms.Rp or KnownAtoms.Rt or KnownAtoms.Rtc;

        /// <summary>What "generate all implied end tags thoroughly" pops.</summary>
        public static bool HasImpliedEndTagThoroughly(Element element) => HasImpliedEndTag(element) || element.Namespace == ElementNamespace.Html
            && element.Tag is KnownAtoms.Caption or KnownAtoms.Colgroup or KnownAtoms.Tbody or KnownAtoms.Td or KnownAtoms.Tfoot
                or KnownAtoms.Th or KnownAtoms.Thead or KnownAtoms.Tr;

        /// <summary>The elements an end of body, html or the document may leave open without a parse error.</summary>
        public static bool MayStayOpen(Element element) => HasImpliedEndTagThoroughly(element) && element.Tag is not (KnownAtoms.Caption or KnownAtoms.Colgroup)
            || IsHtml(element, KnownAtoms.Body) || IsHtml(element, KnownAtoms.Html);

        public static bool IsMathMLTextIntegrationPoint(Element element) => element.Namespace == ElementNamespace.MathML
            && element.Tag is KnownAtoms.Mi or KnownAtoms.Mo or KnownAtoms.Mn or KnownAtoms.Ms or KnownAtoms.Mtext;

        /// <summary>An HTML integration point (§13.2.6): SVG's foreignObject, desc and title, and an annotation-xml holding HTML.</summary>
        public static bool IsHtmlIntegrationPoint(Element element)
        {
            if (element.Namespace == ElementNamespace.Svg)
                return element.Tag is KnownAtoms.ForeignObject or KnownAtoms.Desc or KnownAtoms.Title;
            if (element.Namespace != ElementNamespace.MathML || element.Tag != KnownAtoms.AnnotationXml)
                return false;
            string encoding = element.GetAttribute(KnownAtoms.Encoding);
            return encoding != null && (encoding.Equals("text/html", System.StringComparison.OrdinalIgnoreCase)
                                        || encoding.Equals("application/xhtml+xml", System.StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsHeading(int tag) => tag is KnownAtoms.H1 or KnownAtoms.H2 or KnownAtoms.H3 or KnownAtoms.H4 or KnownAtoms.H5 or KnownAtoms.H6;

        public static bool IsWhitespace(char c) => c is '\t' or '\n' or '\f' or '\r' or ' ';
    }
}
