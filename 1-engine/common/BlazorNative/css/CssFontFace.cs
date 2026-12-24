using System;
using System.Collections.Generic;
using System.Text;

namespace BlazorNative.Css
{
    /// <summary>
    /// One source of an <c>@font-face</c>'s <c>src</c> list: a URL with its <c>format()</c> hint (lower case; null without
    /// one), or a <c>local()</c> font's name.
    /// </summary>
    public readonly record struct CssFontSource(string Url, string Format, string Local)
    {
        public bool IsLocal => Local != null;
    }

    /// <summary>A face's <c>font-display</c> (CSS Fonts 4 §4.9): whether text waits for it or is drawn with a fallback until it arrives.</summary>
    public enum FontDisplay : byte
    {
        Auto,
        Block,
        Swap,
        Fallback,
        Optional,
    }

    /// <summary>
    /// An <c>@font-face</c> rule (CSS Fonts 4 §4): the family it defines, its sources in order of preference, and the
    /// weights and slant it serves. Loading is the text library's (<c>FontScope</c>).
    /// </summary>
    /// <remarks>
    /// The descriptors of the subset are <c>font-family</c>, <c>src</c>, <c>font-weight</c> (one weight or a range) and
    /// <c>font-style</c> (oblique taken as italic), <c>font-display</c> (<see cref="Display"/>) and <c>unicode-range</c>
    /// (<see cref="UnicodeRange"/>); every other descriptor is reported and ignored. A <c>src</c> component with <c>tech()</c> is
    /// dropped, as the engine claims no font technology.
    /// </remarks>
    public sealed class CssFontFace(string family, CssFontSource[] sources, int minWeight, int maxWeight, bool italic, SourceLocation location)
    {
        public string Family { get; } = family;
        public CssFontSource[] Sources { get; } = sources;
        public int MinWeight { get; } = minWeight;
        public int MaxWeight { get; } = maxWeight;
        public bool Italic { get; } = italic;
        public SourceLocation Location { get; } = location;

        /// <summary>
        /// Whether a document's first view waits for the face (<c>auto</c> and <c>block</c>, as browsers take <c>auto</c>) or is
        /// made with a fallback, the face swapped in when it arrives (<c>DocumentLoader.LoadAsync</c>).
        /// </summary>
        public FontDisplay Display { get; init; }

        /// <summary>The characters the face is for (CSS Fonts 4 §4.5), each range's first and last; null for all.</summary>
        public (int First, int Last)[] UnicodeRange { get; init; }

        /// <summary>Whether <paramref name="codePoint"/> is in the face's <see cref="UnicodeRange"/>.</summary>
        public bool Covers(int codePoint)
        {
            if (UnicodeRange == null)
                return true;
            foreach ((int first, int last) in UnicodeRange)
            {
                if (codePoint >= first && codePoint <= last)
                    return true;
            }
            return false;
        }

        /// <summary>The rule from its declarations, or null (reported) when it lacks a family or a usable source.</summary>
        internal static CssFontFace Parse(CssSyntax syntax, CssRuleSyntax rule, Diagnostics diagnostics)
        {
            SourceLocation location = syntax.Locate(rule.AtKeyword);
            string family = null;
            CssFontSource[] sources = null;
            (int min, int max) = (400, 400);
            bool italic = false;
            FontDisplay display = FontDisplay.Auto;
            (int, int)[] range = null;
            foreach (CssDeclarationSyntax declaration in rule.Declarations)
            {
                ReadOnlySpan<char> name = syntax.Value(declaration.Name);
                (int start, int end) = Trim(syntax, declaration.ValueStart, declaration.ValueEnd);
                bool valid = true;
                if (name.Equals("font-family", StringComparison.OrdinalIgnoreCase))
                    valid = (family = ParseFamily(syntax, start, end)) != null;
                else if (name.Equals("src", StringComparison.OrdinalIgnoreCase))
                    valid = (sources = ParseSources(syntax, start, end)) != null;
                else if (name.Equals("font-weight", StringComparison.OrdinalIgnoreCase))
                    valid = Weights(syntax, start, end, ref min, ref max);
                else if (name.Equals("font-style", StringComparison.OrdinalIgnoreCase))
                    valid = Style(syntax, start, end, ref italic);
                else if (name.Equals("font-display", StringComparison.OrdinalIgnoreCase))
                    valid = end - start == 1 && syntax.Tokens[start].Kind == CssTokenKind.Ident && Enum.TryParse(syntax.Value(start), ignoreCase: true, out display);
                else if (name.Equals("unicode-range", StringComparison.OrdinalIgnoreCase))
                    valid = Ranges(end > start ? syntax.Text.AsSpan(syntax.Tokens[start].Start, syntax.Tokens[end - 1].Start + syntax.Tokens[end - 1].Length - syntax.Tokens[start].Start) : "", ref range);
                else
                {
                    diagnostics.Warn(syntax.Locate(declaration.Name), $"@font-face descriptor '{name}' is not supported; ignored");
                    continue;
                }
                if (!valid)
                    diagnostics.Warn(syntax.Locate(declaration.Name), $"invalid @font-face '{name}'; ignored");
            }
            if (family == null || sources == null)
            {
                diagnostics.Warn(location, $"@font-face without {(family == null ? "a font-family" : "a usable src")}; ignored");
                return null;
            }
            return new CssFontFace(family, sources, min, max, italic, location) { Display = display, UnicodeRange = range };
        }

        private static (int Start, int End) Trim(CssSyntax syntax, int start, int end)
        {
            while (start < end && syntax.Tokens[start].Kind == CssTokenKind.Whitespace)
                start++;
            while (end > start && syntax.Tokens[end - 1].Kind == CssTokenKind.Whitespace)
                end--;
            return (start, end);
        }

        /// <summary>One family name: a string, or identifiers joined by single spaces (CSS Fonts 4 §4.2); not a generic family.</summary>
        private static string ParseFamily(CssSyntax syntax, int start, int end)
        {
            if (end - start == 1 && syntax.Tokens[start].Kind == CssTokenKind.String)
                return syntax.Value(start).ToString();
            var name = new StringBuilder();
            for (int i = start; i < end; i++)
            {
                CssTokenKind kind = syntax.Tokens[i].Kind;
                if (kind == CssTokenKind.Whitespace)
                    continue;
                if (kind != CssTokenKind.Ident)
                    return null;
                name.Append(name.Length > 0 ? " " : "").Append(syntax.Value(i));
            }
            string family = name.ToString();
            return family.Length == 0 || (end - start == 1 && IsGeneric(family)) ? null : family;
        }

        private static bool IsGeneric(string name)
            => name.ToLowerInvariant() is "serif" or "sans-serif" or "monospace" or "cursive" or "fantasy" or "system-ui" or "inherit" or "initial" or "unset" or "default";

        /// <summary>
        /// The comma-separated sources; a component that is not <c>url(…) [format(…)]</c> or <c>local(…)</c>, or that names a
        /// <c>tech()</c>, is dropped alone (CSS Fonts 4 §4.3.1); null when none is left.
        /// </summary>
        private static CssFontSource[] ParseSources(CssSyntax syntax, int start, int end)
        {
            var sources = new List<CssFontSource>();
            int i = start;
            while (i < end)
            {
                int componentEnd = i;
                while (componentEnd < end && syntax.Tokens[componentEnd].Kind != CssTokenKind.Comma)
                    componentEnd = syntax.SkipComponentValue(componentEnd, end);
                if (Source(syntax, i, componentEnd) is CssFontSource source)
                    sources.Add(source);
                i = componentEnd + 1;
            }
            return sources.Count > 0 ? sources.ToArray() : null;
        }

        private static CssFontSource? Source(CssSyntax syntax, int start, int end)
        {
            (start, end) = Trim(syntax, start, end);
            if (start >= end)
                return null;
            CssToken first = syntax.Tokens[start];
            int next = syntax.SkipComponentValue(start, end);
            if (first.Kind == CssTokenKind.Function && syntax.Value(start).Equals("local", StringComparison.OrdinalIgnoreCase))
            {
                (int nameStart, int nameEnd) = Trim(syntax, start + 1, next - 1);
                string local = ParseFamily(syntax, nameStart, nameEnd);
                return local != null && Trim(syntax, next, end).Start == end ? new CssFontSource(null, null, local) : null;
            }
            string url = Url(syntax, start, next);
            if (url == null)
                return null;
            string format = null;
            for (int i = Trim(syntax, next, end).Start; i < end; i = Trim(syntax, i, end).Start)
            {
                int after = syntax.SkipComponentValue(i, end);
                if (syntax.Tokens[i].Kind != CssTokenKind.Function)
                    return null;
                ReadOnlySpan<char> function = syntax.Value(i);
                (int argument, int argumentEnd) = Trim(syntax, i + 1, after - 1);
                if (function.Equals("format", StringComparison.OrdinalIgnoreCase) && format == null && argumentEnd - argument == 1
                    && syntax.Tokens[argument].Kind is CssTokenKind.String or CssTokenKind.Ident)
                    format = syntax.Value(argument).ToString().ToLowerInvariant();
                else
                    return null;                                // tech(), or anything else
                i = after;
            }
            return new CssFontSource(url, format, null);
        }

        /// <summary>A <c>url()</c> token, or <c>url("…")</c> as a function with one string.</summary>
        private static string Url(CssSyntax syntax, int start, int end)
        {
            CssToken token = syntax.Tokens[start];
            if (token.Kind == CssTokenKind.Url)
                return syntax.Value(start).ToString();
            if (token.Kind != CssTokenKind.Function || !syntax.Value(start).Equals("url", StringComparison.OrdinalIgnoreCase))
                return null;
            (int argument, int argumentEnd) = Trim(syntax, start + 1, end - 1);
            return argumentEnd - argument == 1 && syntax.Tokens[argument].Kind == CssTokenKind.String ? syntax.Value(argument).ToString() : null;
        }

        /// <summary><c>normal</c>, <c>bold</c>, a number from 1 to 1000, or two of them as a range (CSS Fonts 4 §4.5).</summary>
        private static bool Weights(CssSyntax syntax, int start, int end, ref int min, ref int max)
        {
            Span<int> weights = stackalloc int[2];
            int count = 0;
            for (int i = start; i < end; i++)
            {
                CssToken token = syntax.Tokens[i];
                if (token.Kind == CssTokenKind.Whitespace)
                    continue;
                int weight = token.Kind == CssTokenKind.Number && token.Number is >= 1 and <= 1000 ? (int)Math.Round(token.Number)
                    : token.Is(CssTokenKind.Ident, syntax.Text, "normal") ? 400
                    : token.Is(CssTokenKind.Ident, syntax.Text, "bold") ? 700
                    : -1;
                if (weight < 0 || count == 2)
                    return false;
                weights[count++] = weight;
            }
            if (count == 0)
                return false;
            (min, max) = count == 1 ? (weights[0], weights[0]) : (Math.Min(weights[0], weights[1]), Math.Max(weights[0], weights[1]));
            return true;
        }

        /// <summary>
        /// Comma-separated <c>U+26</c>, <c>U+0-7F</c> or <c>U+4??</c> (CSS Syntax 3 §7's &lt;urange&gt;), read from the text, as
        /// the tokenizer splits them into numbers and identifiers; none valid makes the descriptor invalid.
        /// </summary>
        private static bool Ranges(ReadOnlySpan<char> text, ref (int, int)[] ranges)
        {
            var read = new List<(int, int)>();
            foreach (Range part in text.Split(','))
            {
                ReadOnlySpan<char> range = text[part].Trim(" \t\r\n\f");
                if (!range.StartsWith("U+", StringComparison.OrdinalIgnoreCase))
                    return false;
                range = range[2..];
                int dash = range.IndexOf('-'), wild = range.IndexOf('?');
                ReadOnlySpan<char> from = dash >= 0 ? range[..dash] : range, to = dash >= 0 ? range[(dash + 1)..] : range;
                if (from.Length is 0 or > 6 || to.Length is 0 or > 6 || (wild >= 0 && (dash >= 0 || range[wild..].ContainsAnyExcept('?'))))
                    return false;
                if (!Hex(from, '0', out int first) || !Hex(to, 'F', out int last) || last > 0x10FFFF || first > last)
                    return false;
                read.Add((first, last));
            }
            ranges = read.ToArray();
            return true;

            static bool Hex(ReadOnlySpan<char> digits, char wildcard, out int value)
            {
                Span<char> all = stackalloc char[digits.Length];
                digits.CopyTo(all);
                all.Replace('?', wildcard);
                return int.TryParse(all, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out value);
            }
        }

        /// <summary><c>normal</c>, <c>italic</c>, or <c>oblique</c> with its angles, which are not kept: an oblique face serves italic text.</summary>
        private static bool Style(CssSyntax syntax, int start, int end, ref bool italic)
        {
            if (start >= end || syntax.Tokens[start].Kind != CssTokenKind.Ident)
                return false;
            if (syntax.Tokens[start].Is(CssTokenKind.Ident, syntax.Text, "oblique"))
            {
                italic = true;
                return true;
            }
            if (end - start != 1)
                return false;
            if (syntax.Tokens[start].Is(CssTokenKind.Ident, syntax.Text, "normal"))
                italic = false;
            else if (syntax.Tokens[start].Is(CssTokenKind.Ident, syntax.Text, "italic"))
                italic = true;
            else
                return false;
            return true;
        }
    }
}
