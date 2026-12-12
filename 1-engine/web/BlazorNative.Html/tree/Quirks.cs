using System;
using BlazorNative.Dom;

namespace BlazorNative.Html
{
    /// <summary>A document's mode from its doctype (WHATWG HTML §13.2.6.4.1): identifiers compared without regard to ASCII case.</summary>
    internal static class Quirks
    {
        public static DocumentMode ModeOf(HtmlToken doctype)
        {
            string publicId = doctype.PublicId, systemId = doctype.SystemId;
            if (doctype.ForceQuirks || doctype.Data != "html")
                return DocumentMode.Quirks;
            if (publicId != null)
            {
                if (Is(publicId, "-//W3O//DTD W3 HTML Strict 3.0//EN//") || Is(publicId, "-/W3C/DTD HTML 4.0 Transitional/EN") || Is(publicId, "HTML"))
                    return DocumentMode.Quirks;
                foreach (string prefix in QuirksPublicPrefixes)
                {
                    if (publicId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        return DocumentMode.Quirks;
                }
                bool html401 = publicId.StartsWith("-//W3C//DTD HTML 4.01 Frameset//", StringComparison.OrdinalIgnoreCase)
                               || publicId.StartsWith("-//W3C//DTD HTML 4.01 Transitional//", StringComparison.OrdinalIgnoreCase);
                if (html401 && string.IsNullOrEmpty(systemId))
                    return DocumentMode.Quirks;
                if (html401 || publicId.StartsWith("-//W3C//DTD XHTML 1.0 Frameset//", StringComparison.OrdinalIgnoreCase)
                            || publicId.StartsWith("-//W3C//DTD XHTML 1.0 Transitional//", StringComparison.OrdinalIgnoreCase))
                    return DocumentMode.LimitedQuirks;
            }
            if (systemId != null && Is(systemId, "http://www.ibm.com/data/dtd/v11/ibmxhtml1-transitional.dtd"))
                return DocumentMode.Quirks;
            return DocumentMode.NoQuirks;
        }

        private static bool Is(string value, string expected) => value.Equals(expected, StringComparison.OrdinalIgnoreCase);

        private static readonly string[] QuirksPublicPrefixes =
        [
            "+//silmaril//dtd html pro v0r11 19970101//",
            "-//as//dtd html 3.0 aswedit + extensions//",
            "-//advasoft ltd//dtd html 3.0 aswedit + extensions//",
            "-//ietf//dtd html 2.0 level 1//",
            "-//ietf//dtd html 2.0 level 2//",
            "-//ietf//dtd html 2.0 strict level 1//",
            "-//ietf//dtd html 2.0 strict level 2//",
            "-//ietf//dtd html 2.0 strict//",
            "-//ietf//dtd html 2.0//",
            "-//ietf//dtd html 2.1e//",
            "-//ietf//dtd html 3.0//",
            "-//ietf//dtd html 3.2 final//",
            "-//ietf//dtd html 3.2//",
            "-//ietf//dtd html 3//",
            "-//ietf//dtd html level 0//",
            "-//ietf//dtd html level 1//",
            "-//ietf//dtd html level 2//",
            "-//ietf//dtd html level 3//",
            "-//ietf//dtd html strict level 0//",
            "-//ietf//dtd html strict level 1//",
            "-//ietf//dtd html strict level 2//",
            "-//ietf//dtd html strict level 3//",
            "-//ietf//dtd html strict//",
            "-//ietf//dtd html//",
            "-//metrius//dtd metrius presentational//",
            "-//microsoft//dtd internet explorer 2.0 html strict//",
            "-//microsoft//dtd internet explorer 2.0 html//",
            "-//microsoft//dtd internet explorer 2.0 tables//",
            "-//microsoft//dtd internet explorer 3.0 html strict//",
            "-//microsoft//dtd internet explorer 3.0 html//",
            "-//microsoft//dtd internet explorer 3.0 tables//",
            "-//netscape comm. corp.//dtd html//",
            "-//netscape comm. corp.//dtd strict html//",
            "-//o'reilly and associates//dtd html 2.0//",
            "-//o'reilly and associates//dtd html extended 1.0//",
            "-//o'reilly and associates//dtd html extended relaxed 1.0//",
            "-//sq//dtd html 2.0 hotmetal + extensions//",
            "-//softquad software//dtd hotmetal pro 6.0::19990601::extensions to html 4.0//",
            "-//softquad//dtd hotmetal pro 4.0::19971010::extensions to html 4.0//",
            "-//spyglass//dtd html 2.0 extended//",
            "-//sun microsystems corp.//dtd hotjava html//",
            "-//sun microsystems corp.//dtd hotjava strict html//",
            "-//w3c//dtd html 3 1995-03-24//",
            "-//w3c//dtd html 3.2 draft//",
            "-//w3c//dtd html 3.2 final//",
            "-//w3c//dtd html 3.2//",
            "-//w3c//dtd html 3.2s draft//",
            "-//w3c//dtd html 4.0 frameset//",
            "-//w3c//dtd html 4.0 transitional//",
            "-//w3c//dtd html experimental 19960712//",
            "-//w3c//dtd html experimental 970421//",
            "-//w3c//dtd w3 html//",
            "-//w3o//dtd w3 html 3.0//",
            "-//webtechs//dtd mozilla html 2.0//",
            "-//webtechs//dtd mozilla html//",
        ];
    }
}
