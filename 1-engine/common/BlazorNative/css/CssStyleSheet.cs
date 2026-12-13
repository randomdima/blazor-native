using System;
using System.Collections.Generic;

namespace BlazorNative.Css
{
    public enum CssOrigin : byte
    {
        UserAgent,
        Author,
    }

    /// <summary>
    /// A declaration with its value typed: a longhand (a shorthand is expanded into its longhands where it is written),
    /// or a custom property, whose value stays text until var() substitutes it.
    /// </summary>
    public readonly record struct CssDeclaration(CssProperty Property, CssValue Value, bool Important, int CustomName = AtomTable.None, string CustomText = null)
    {
        public bool IsCustom => CustomName != AtomTable.None;
    }

    /// <summary>
    /// A style rule: its selectors and its declarations in source order; <see cref="Order"/> is its place in its sheet;
    /// <see cref="Media"/> the <c>@media</c> it is in, which applies it only while the viewport matches (null: always).
    /// </summary>
    /// <param name="layered">Inside an <c>@layer</c> block: below the unlayered rules of its origin (CSS Cascade 5 §6.4), every layer alike.</param>
    public sealed class CssStyleRule(Selector[] selectors, CssDeclaration[] declarations, int order, SourceLocation location, CssMedia media = null, bool layered = false)
    {
        public bool Layered { get; } = layered;
        public Selector[] Selectors { get; } = selectors;
        public CssDeclaration[] Declarations { get; } = declarations;
        public int Order { get; } = order;
        public SourceLocation Location { get; } = location;
        public CssMedia Media { get; } = media;
    }

    /// <summary>One keyframe of an <c>@keyframes</c> rule: its offset in 0..1 and its declarations.</summary>
    public readonly record struct Keyframe(float Offset, CssDeclaration[] Declarations);

    /// <summary>
    /// An <c>@keyframes</c> rule (CSS Animations 1 §4): its name's atom, its keyframes by offset, and the <c>@media</c> it
    /// is in, which it counts only while the viewport matches (null: always).
    /// </summary>
    public sealed class Keyframes(int name, Keyframe[] frames, CssMedia media = null)
    {
        public int Name { get; } = name;
        public Keyframe[] Frames { get; } = frames;
        public CssMedia Media { get; } = media;
    }

    /// <summary>
    /// A stylesheet of the subset (UI-Engine-Plan.md §4.4, Design.md §3.4): its style rules with selectors compiled and values typed.
    /// What is outside the subset is reported with its location and otherwise ignored, as CSS ignores what it does not
    /// understand: an unknown property or invalid value drops its declaration, an invalid selector its rule.
    /// </summary>
    public sealed class CssStyleSheet
    {
        private CssStyleSheet(string source, CssOrigin origin, CssStyleRule[] rules, Keyframes[] keyframes, CssMedia[] media, CssFontFace[] fontFaces, string location,
            string[] imports, bool usesViewportUnits = false)
        {
            UsesViewportUnits = usesViewportUnits;
            Source = source;
            Origin = origin;
            Rules = rules;
            Keyframes = keyframes;
            Media = media;
            FontFaces = fontFaces;
            Location = location;
            Imports = imports;
        }

        public string Source { get; }

        /// <summary>
        /// The URLs of the sheet's <c>@import</c> rules, in order, as written, relative to <see cref="Location"/>: their sheets
        /// come before this one in the cascade, and its loader puts them there (CSS Cascade 4 §2). Only those before every
        /// other rule count, as CSS says; one with conditions (media queries, <c>supports()</c>, <c>layer</c>) is reported
        /// and left out.
        /// </summary>
        public string[] Imports { get; }

        /// <summary>Where the sheet's relative URLs resolve from: its file, or for a style element its document's; null for the document's.</summary>
        public string Location { get; }

        /// <summary>The sheet's top-level <c>@font-face</c> rules, in order.</summary>
        public CssFontFace[] FontFaces { get; }
        public CssOrigin Origin { get; }
        public CssStyleRule[] Rules { get; }

        /// <summary>Every <c>@media</c> of the sheet, nested ones included: what a new viewport size may switch on or off.</summary>
        public CssMedia[] Media { get; }

        /// <summary>Whether the sheet's text has a viewport unit anywhere (<see cref="CssSyntax.HasViewportUnits"/>).</summary>
        public bool UsesViewportUnits { get; }

        /// <summary>The sheet's <c>@keyframes</c> rules, in order (a later one of a name replaces an earlier one).</summary>
        public Keyframes[] Keyframes { get; }

        /// <param name="location">The sheet's <see cref="Location"/>.</param>
        public static CssStyleSheet Parse(string text, string source, CssOrigin origin, AtomTable atoms, Diagnostics diagnostics, string location = null)
        {
            CssSyntax syntax = CssSyntax.ParseStyleSheet(text, source, diagnostics);
            var values = new CssValueParser(syntax, atoms) { Location = location };
            var rules = new List<CssStyleRule>();
            var keyframes = new List<Keyframes>();
            var media = new List<CssMedia>();
            var fontFaces = new List<CssFontFace>();
            var imports = new List<string>();
            bool importsEnded = false;
            void Add(CssRuleSyntax[] list, CssMedia within, bool layered = false)
            {
                foreach (CssRuleSyntax rule in list)
                {
                    ReadOnlySpan<char> name = rule.IsAtRule ? syntax.Value(rule.AtKeyword) : default;
                    if (name.Equals("import", StringComparison.OrdinalIgnoreCase))
                    {
                        if (importsEnded || within != null)
                            diagnostics.Warn(syntax.Locate(rule.AtKeyword), "@import after other rules is ignored, as CSS ignores it");
                        else if (ImportUrl(syntax, rule) is { } url)
                            imports.Add(url);
                        else
                            diagnostics.Warn(syntax.Locate(rule.AtKeyword), "@import with conditions (media queries, supports(), layer) or without a URL is not supported; ignored");
                        continue;
                    }
                    importsEnded |= !name.Equals("charset", StringComparison.OrdinalIgnoreCase);
                    if (rule.IsAtRule)
                    {
                        if (name.Equals("keyframes", StringComparison.OrdinalIgnoreCase))
                        {
                            if (ParseKeyframes(syntax, values, rule, within, atoms, diagnostics) is { } parsed)
                                keyframes.Add(parsed);
                        }
                        else if (name.Equals("media", StringComparison.OrdinalIgnoreCase) && rule.BlockStart >= 0)
                        {
                            CssMedia query = CssMedia.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, within, diagnostics);
                            media.Add(query);
                            Add(rule.Rules, query, layered);
                        }
                        else if (name.Equals("layer", StringComparison.OrdinalIgnoreCase))
                        {
                            // A layer block's rules are kept, below the unlayered ones; the layers' own order is not (Tech-Debt E31).
                            // The statement form (@layer a, b;) only names layers.
                            if (rule.BlockStart >= 0)
                                Add(rule.Rules, within, layered: true);
                        }
                        else if (name.Equals("supports", StringComparison.OrdinalIgnoreCase) && rule.BlockStart >= 0)
                        {
                            if (CssSupports.Matches(syntax, values, atoms, rule.PreludeStart, rule.PreludeEnd))
                                Add(rule.Rules, within, layered);
                        }
                        else if (name.Equals("font-face", StringComparison.OrdinalIgnoreCase) && within == null && rule.BlockStart >= 0)
                        {
                            if (CssFontFace.Parse(syntax, rule, diagnostics) is { } face)
                                fontFaces.Add(face);
                        }
                        else
                            diagnostics.Warn(syntax.Locate(rule.AtKeyword), $"@{name} is not supported; ignored");
                        continue;
                    }
                    Selector[] selectors = SelectorParser.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, atoms, diagnostics);
                    if (selectors == null)
                        continue;
                    CssDeclaration[] declarations = Declarations(syntax, values, rule.Declarations, atoms, diagnostics);
                    rules.Add(new CssStyleRule(selectors, declarations, rules.Count, syntax.Locate(rule.PreludeStart), within, layered));
                }
            }
            Add(syntax.Rules, null);
            return new CssStyleSheet(source, origin, rules.ToArray(), keyframes.ToArray(), media.ToArray(), fontFaces.ToArray(), location, imports.ToArray(),
                syntax.HasViewportUnits());
        }

        /// <summary><c>@import</c>'s URL (a string, or <c>url()</c> with or without quotes), when nothing follows it; else null.</summary>
        private static string ImportUrl(CssSyntax syntax, CssRuleSyntax rule)
        {
            int i = Skip(rule.PreludeStart);
            if (i >= rule.PreludeEnd)
                return null;
            string url;
            CssToken token = syntax.Tokens[i];
            if (token.Kind is CssTokenKind.String or CssTokenKind.Url)
                url = syntax.Value(i).ToString();
            else if (token.Kind == CssTokenKind.Function && syntax.Value(i).Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                i = Skip(i + 1);
                if (i >= rule.PreludeEnd || syntax.Tokens[i].Kind != CssTokenKind.String)
                    return null;
                url = syntax.Value(i).ToString();
                i = Skip(i + 1);
                if (i >= rule.PreludeEnd || syntax.Tokens[i].Kind != CssTokenKind.RightParenthesis)
                    return null;
            }
            else
                return null;
            return Skip(i + 1) >= rule.PreludeEnd && rule.BlockStart < 0 ? url : null;

            int Skip(int at)
            {
                while (at < rule.PreludeEnd && syntax.Tokens[at].Kind == CssTokenKind.Whitespace)
                    at++;
                return at;
            }
        }

        /// <summary>
        /// <c>@keyframes NAME { from {...} 50% {...} to {...} }</c>, its keyframes the rules of its block, whose preludes are
        /// offsets. A keyframe with an invalid offset is dropped; animation properties and !important declarations inside
        /// are ignored, as CSS Animations 1 §4 says.
        /// </summary>
        private static Keyframes ParseKeyframes(CssSyntax syntax, CssValueParser values, CssRuleSyntax rule, CssMedia within, AtomTable atoms, Diagnostics diagnostics)
        {
            int nameToken = rule.PreludeStart;
            while (nameToken < rule.PreludeEnd && syntax.Tokens[nameToken].Kind == CssTokenKind.Whitespace)
                nameToken++;
            if (nameToken >= rule.PreludeEnd || syntax.Tokens[nameToken].Kind is not (CssTokenKind.Ident or CssTokenKind.String) || rule.BlockStart < 0)
            {
                diagnostics.Warn(syntax.Locate(rule.AtKeyword), "@keyframes needs a name and a block; ignored");
                return null;
            }
            int name = atoms.Intern(syntax.Value(nameToken));
            var frames = new List<Keyframe>();
            var offsets = new List<float>();
            var kept = new List<CssDeclarationSyntax>();
            foreach (CssRuleSyntax frame in rule.Rules)
            {
                if (frame.IsAtRule)
                {
                    diagnostics.Warn(syntax.Locate(frame.AtKeyword), $"@{syntax.Value(frame.AtKeyword)} inside @keyframes; ignored");
                    continue;
                }
                if (!Offsets(syntax, frame, offsets, out int invalid))
                {
                    diagnostics.Warn(syntax.Locate(invalid),
                        $"'{Text(syntax, invalid, invalid + 1)}' is not a keyframe selector (from, to or a percentage from 0% to 100%); the keyframe is dropped");
                    continue;
                }
                kept.Clear();
                foreach (CssDeclarationSyntax declaration in frame.Declarations)
                {
                    if (declaration.Important)
                        diagnostics.Warn(syntax.Locate(declaration.Name), $"!important in a keyframe: '{syntax.Value(declaration.Name)}' ignored");
                    else
                        kept.Add(declaration);
                }
                CssDeclaration[] declarations = Declarations(syntax, values, kept.ToArray(), atoms, diagnostics);
                declarations = Array.FindAll(declarations, d => d.IsCustom || !CssProperties.Name(d.Property).StartsWith("animation", StringComparison.Ordinal));
                foreach (float offset in offsets)
                    frames.Add(new Keyframe(offset, declarations));
            }
            frames.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            return new Keyframes(name, frames.ToArray(), within);
        }

        /// <summary>A keyframe's selectors, comma-separated: from, to and percentages; false at the first invalid one.</summary>
        private static bool Offsets(CssSyntax syntax, CssRuleSyntax frame, List<float> offsets, out int invalid)
        {
            offsets.Clear();
            invalid = frame.PreludeEnd;                 // no selector at all: its '{'
            for (int i = frame.PreludeStart; i < frame.PreludeEnd; i++)
            {
                CssToken t = syntax.Tokens[i];
                if (t.Kind is CssTokenKind.Whitespace or CssTokenKind.Comma)
                    continue;
                if (t.Kind == CssTokenKind.Percentage && t.Number is >= 0 and <= 100)
                    offsets.Add((float)(t.Number / 100));
                else if (t.Kind == CssTokenKind.Ident && syntax.Value(i).Equals("from", StringComparison.OrdinalIgnoreCase))
                    offsets.Add(0);
                else if (t.Kind == CssTokenKind.Ident && syntax.Value(i).Equals("to", StringComparison.OrdinalIgnoreCase))
                    offsets.Add(1);
                else
                {
                    invalid = i;
                    return false;
                }
            }
            return offsets.Count > 0;
        }

        /// <summary>A style attribute's declarations (its location is the element's, given as <paramref name="source"/>).</summary>
        public static CssDeclaration[] ParseStyleAttribute(string text, string source, AtomTable atoms, Diagnostics diagnostics)
            => ParseStyleAttribute(text, source, atoms, diagnostics, out _);

        /// <inheritdoc cref="ParseStyleAttribute(string, string, AtomTable, Diagnostics)"/>
        /// <param name="usesViewportUnits">Whether the text has a viewport unit anywhere (<see cref="CssSyntax.HasViewportUnits"/>).</param>
        public static CssDeclaration[] ParseStyleAttribute(string text, string source, AtomTable atoms, Diagnostics diagnostics, out bool usesViewportUnits)
        {
            (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(text, source, diagnostics);
            usesViewportUnits = syntax.HasViewportUnits();
            return Declarations(syntax, new CssValueParser(syntax, atoms), declarations, atoms, diagnostics);
        }

        private static CssDeclaration[] Declarations(CssSyntax syntax, CssValueParser values, CssDeclarationSyntax[] declarations, AtomTable atoms, Diagnostics diagnostics)
        {
            var result = new List<CssDeclaration>(declarations.Length);
            var expanded = new List<(CssProperty Property, CssValue Value)>();
            Span<char> lower = stackalloc char[64];
            foreach (CssDeclarationSyntax declaration in declarations)
            {
                ReadOnlySpan<char> name = syntax.Value(declaration.Name);
                if (name.StartsWith("--", StringComparison.Ordinal))
                {
                    // A custom property's name is case-sensitive, and its value any tokens, kept as written.
                    string text = declaration.ValueEnd > declaration.ValueStart ? Text(syntax, declaration.ValueStart, declaration.ValueEnd) : string.Empty;
                    result.Add(new CssDeclaration(default, default, declaration.Important, atoms.Intern(name), text));
                    continue;
                }
                if (name.Length > lower.Length)
                {
                    diagnostics.Warn(syntax.Locate(declaration.Name), $"'{name}' is not a property the engine supports; ignored");
                    continue;
                }
                Span<char> folded = lower[..name.Length];
                name.ToLowerInvariant(folded);
                int longhand = CssProperties.FindLonghand(folded);
                if (longhand >= 0)
                {
                    if (values.ParseLonghand((CssProperty)longhand, declaration.ValueStart, declaration.ValueEnd, out CssValue value))
                        result.Add(new CssDeclaration((CssProperty)longhand, value, declaration.Important));
                    else
                        diagnostics.Warn(syntax.Locate(values.ErrorToken), $"invalid value for '{folded}': {values.Error}; ignored");
                    continue;
                }
                int shorthand = CssProperties.FindShorthand(folded);
                if (shorthand >= 0)
                {
                    expanded.Clear();
                    if (values.ParseShorthand(shorthand, declaration.ValueStart, declaration.ValueEnd, expanded))
                    {
                        foreach ((CssProperty property, CssValue value) in expanded)
                            result.Add(new CssDeclaration(property, value, declaration.Important));
                    }
                    else
                        diagnostics.Warn(syntax.Locate(values.ErrorToken), $"invalid value for '{folded}': {values.Error}; ignored");
                    continue;
                }
                diagnostics.Warn(syntax.Locate(declaration.Name), $"'{folded}' is not a property the engine supports (Design.md §3.4); ignored");
            }
            return result.ToArray();
        }

        private static string Text(CssSyntax syntax, int start, int end)
            => syntax.Text.Substring(syntax.Tokens[start].Start, syntax.Tokens[end - 1].Start + syntax.Tokens[end - 1].Length - syntax.Tokens[start].Start);
    }
}
