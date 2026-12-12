using System;
using System.Collections.Generic;
using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Style
{
    /// <summary>One declaration of a style attribute as written: its property name (lower case but for custom properties), value text and priority.</summary>
    public readonly record struct InlineDeclaration(string Name, string Value, bool Important);

    /// <summary>
    /// A style attribute as the CSSOM sees it (Browser-Requirements.md WR26, CSSOM §6.6): its declarations by property name
    /// as written, parsed with the engine's own syntax, a value checked against the property's grammar before it is set,
    /// and the block serialized back (<c>name: value;</c>, <c>!important</c> kept). Shorthands are kept as written, not
    /// expanded into their longhands, and a write sets the attribute's text, which the style engine parses again.
    /// </summary>
    public static class InlineStyle
    {
        /// <summary>The declarations of <paramref name="text"/> in order, a later one of a name replacing the earlier; those the engine cannot read left out.</summary>
        public static List<InlineDeclaration> Parse(string text, AtomTable atoms)
        {
            var list = new List<InlineDeclaration>();
            if (string.IsNullOrWhiteSpace(text))
                return list;
            var diagnostics = new Diagnostics();
            (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(text, "style", diagnostics);
            foreach (CssDeclarationSyntax declaration in declarations)
            {
                string name = syntax.Value(declaration.Name).ToString();
                if (!name.StartsWith("--", StringComparison.Ordinal))
                    name = name.ToLowerInvariant();
                string value = ValueText(syntax, declaration.ValueStart, declaration.ValueEnd);
                if (!IsValid(name, value, atoms))
                    continue;
                Set(list, new InlineDeclaration(name, value, declaration.Important));
            }
            return list;
        }

        /// <summary>Whether <paramref name="name"/> is a property the engine knows (a longhand, a shorthand or a custom property) and <paramref name="value"/> parses for it.</summary>
        public static bool IsValid(string name, string value, AtomTable atoms)
        {
            if (name.StartsWith("--", StringComparison.Ordinal))
                return true;
            if (CssProperties.FindLonghand(name) < 0 && CssProperties.FindShorthand(name) < 0)
                return false;
            var diagnostics = new Diagnostics();
            return CssStyleSheet.ParseStyleAttribute(name + ":" + value, "style", atoms, diagnostics).Length > 0;
        }

        /// <summary>Whether <paramref name="name"/> names a property the engine knows.</summary>
        public static bool IsProperty(string name)
            => name.StartsWith("--", StringComparison.Ordinal) || CssProperties.FindLonghand(name) >= 0 || CssProperties.FindShorthand(name) >= 0;

        /// <summary>Sets or replaces the declaration of <paramref name="declaration"/>'s name, in place if it was there.</summary>
        public static void Set(List<InlineDeclaration> list, InlineDeclaration declaration)
        {
            int at = list.FindIndex(d => d.Name == declaration.Name);
            if (at >= 0)
                list[at] = declaration;
            else
                list.Add(declaration);
        }

        /// <summary>The block as CSSOM serializes it: <c>name: value;</c> separated by spaces.</summary>
        public static string Serialize(List<InlineDeclaration> list)
        {
            var text = new StringBuilder();
            foreach (InlineDeclaration d in list)
            {
                if (text.Length > 0)
                    text.Append(' ');
                text.Append(d.Name).Append(": ").Append(d.Value);
                if (d.Important)
                    text.Append(" !important");
                text.Append(';');
            }
            return text.ToString();
        }

        /// <summary>The value's text between two tokens, white space at either end dropped and runs inside it made one space.</summary>
        private static string ValueText(CssSyntax syntax, int start, int end)
        {
            if (end <= start)
                return string.Empty;
            CssToken first = syntax.Tokens[start], last = syntax.Tokens[end - 1];
            string raw = syntax.Text.Substring(first.Start, last.Start + last.Length - first.Start).Trim();
            var text = new StringBuilder(raw.Length);
            bool space = false;
            foreach (char c in raw)
            {
                if (Element.IsSpace(c))
                {
                    space = true;
                    continue;
                }
                if (space && text.Length > 0)
                    text.Append(' ');
                space = false;
                text.Append(c);
            }
            return text.ToString();
        }
    }
}
