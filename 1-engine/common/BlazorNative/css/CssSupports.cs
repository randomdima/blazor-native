using System;
using System.Collections.Generic;

namespace BlazorNative.Css
{
    /// <summary>
    /// <c>@supports</c>' condition (CSS Conditional 3 §2): <c>(property: value)</c> true when the engine's parser keeps the
    /// declaration, <c>selector(S)</c> when its selector parser reads S, joined by <c>not</c>, <c>and</c> and <c>or</c>;
    /// anything else (a function it does not know, <c>font-tech()</c>) false (Web-Pages-Plan.md WE9).
    /// </summary>
    internal static class CssSupports
    {
        public static bool Matches(CssSyntax syntax, CssValueParser values, AtomTable atoms, int start, int end)
        {
            var items = new List<int>();
            for (int i = start; i < end; i = syntax.SkipComponentValue(i, end))
            {
                if (syntax.Tokens[i].Kind != CssTokenKind.Whitespace)
                    items.Add(i);
            }
            int at = 0;
            return Condition(syntax, values, atoms, items, ref at, end) && at == items.Count;
        }

        private static bool IsIdent(CssSyntax syntax, int token, string name)
            => syntax.Tokens[token].Kind == CssTokenKind.Ident && syntax.Value(token).Equals(name, StringComparison.OrdinalIgnoreCase);

        private static bool Condition(CssSyntax syntax, CssValueParser values, AtomTable atoms, List<int> items, ref int at, int end)
        {
            if (at < items.Count && IsIdent(syntax, items[at], "not"))
            {
                at++;
                return at < items.Count && !InParens(syntax, values, atoms, items[at++], end);
            }
            if (at >= items.Count)
                return false;
            bool result = InParens(syntax, values, atoms, items[at++], end);
            while (at + 1 < items.Count && (IsIdent(syntax, items[at], "and") || IsIdent(syntax, items[at], "or")))
            {
                bool and = IsIdent(syntax, items[at], "and");
                bool next = InParens(syntax, values, atoms, items[at + 1], end);
                result = and ? result && next : result || next;
                at += 2;
            }
            return result;
        }

        /// <summary>A parenthesised condition or declaration, or <c>selector(…)</c>, at token <paramref name="open"/>.</summary>
        private static bool InParens(CssSyntax syntax, CssValueParser values, AtomTable atoms, int open, int end)
        {
            CssToken token = syntax.Tokens[open];
            int close = syntax.SkipComponentValue(open, end) - 1;
            if (token.Kind == CssTokenKind.Function && syntax.Value(open).Equals("selector", StringComparison.OrdinalIgnoreCase))
                return SelectorParser.Parse(syntax, open + 1, close, atoms, new Diagnostics()) != null;
            if (token.Kind != CssTokenKind.LeftParenthesis)
                return false;
            int first = open + 1;
            while (first < close && syntax.Tokens[first].Kind == CssTokenKind.Whitespace)
                first++;
            if (first >= close)
                return false;
            if (syntax.Tokens[first].Kind == CssTokenKind.Ident)
            {
                int colon = first + 1;
                while (colon < close && syntax.Tokens[colon].Kind == CssTokenKind.Whitespace)
                    colon++;
                if (colon < close && syntax.Tokens[colon].Kind == CssTokenKind.Colon)
                    return Declaration(syntax, values, first, colon + 1, close);
            }
            return Matches(syntax, values, atoms, first, close);
        }

        /// <summary>Whether the engine keeps <c>name: value</c>: a custom property always, else what its parser reads.</summary>
        private static bool Declaration(CssSyntax syntax, CssValueParser values, int name, int valueStart, int valueEnd)
        {
            ReadOnlySpan<char> property = syntax.Value(name);
            if (property.StartsWith("--", StringComparison.Ordinal))
                return true;
            while (valueStart < valueEnd && syntax.Tokens[valueStart].Kind == CssTokenKind.Whitespace)
                valueStart++;
            while (valueEnd > valueStart && syntax.Tokens[valueEnd - 1].Kind == CssTokenKind.Whitespace)
                valueEnd--;
            if (valueStart >= valueEnd)
                return false;
            string lower = property.ToString().ToLowerInvariant();
            int longhand = CssProperties.FindLonghand(lower);
            if (longhand >= 0)
                return values.ParseLonghand((CssProperty)longhand, valueStart, valueEnd, out _);
            int shorthand = CssProperties.FindShorthand(lower);
            return shorthand >= 0 && values.ParseShorthand(shorthand, valueStart, valueEnd, new List<(CssProperty, CssValue)>());
        }
    }
}
