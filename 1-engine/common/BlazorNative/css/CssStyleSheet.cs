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
    /// <remarks>
    /// 24 bytes (Memory-Plan.md ME8): the value's fields, with the property and the flags in what would be its padding; a
    /// custom property keeps its name in the keyword and its text in the data. A sheet holds one per longhand written.
    /// </remarks>
    public readonly struct CssDeclaration : IEquatable<CssDeclaration>
    {
        private const byte ImportantFlag = 1, CustomFlag = 2;

        private readonly object _data;
        private readonly float _number;
        private readonly int _keyword;
        private readonly uint _rgba;
        private readonly CssValueKind _kind;
        private readonly CssUnit _unit;
        private readonly CssProperty _property;
        private readonly byte _flags;

        public CssDeclaration(CssProperty property, CssValue value, bool important, int customName = AtomTable.None, string customText = null)
        {
            bool custom = customName != AtomTable.None;
            (_data, _number, _keyword, _rgba, _kind, _unit) = custom
                ? (customText, 0, customName, 0, default, default)
                : (value.Data, value.Number, value.Keyword, value.Rgba, value.Kind, value.Unit);
            _property = custom ? default : property;
            _flags = (byte)((important ? ImportantFlag : 0) | (custom ? CustomFlag : 0));
        }

        public CssProperty Property => _property;
        public CssValue Value => IsCustom ? default : CssValue.Of(_kind, _number, _unit, _keyword, _rgba, _data);
        public bool Important => (_flags & ImportantFlag) != 0;
        public bool IsCustom => (_flags & CustomFlag) != 0;

        /// <summary>A custom property's name as an atom; <see cref="AtomTable.None"/> for a longhand.</summary>
        public int CustomName => IsCustom ? _keyword : AtomTable.None;

        /// <summary>A custom property's value as written; null for a longhand.</summary>
        public string CustomText => IsCustom ? (string)_data : null;

        public bool Equals(CssDeclaration other)
            => _flags == other._flags && _property == other._property && CustomName == other.CustomName && CustomText == other.CustomText && Value.Equals(other.Value);

        public override bool Equals(object obj) => obj is CssDeclaration other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_property, _flags, Value, CustomName, CustomText);

        public static bool operator ==(CssDeclaration left, CssDeclaration right) => left.Equals(right);
        public static bool operator !=(CssDeclaration left, CssDeclaration right) => !left.Equals(right);

        public override string ToString() => IsCustom ? $"--{CustomName}: {CustomText}" : $"{Property}: {Value}{(Important ? " !important" : "")}";
    }

    /// <summary>
    /// A style rule: its selectors and its declarations in source order; <see cref="Order"/> is its place in its sheet;
    /// <see cref="Media"/> the <c>@media</c> it is in, which applies it only while the viewport matches (null: always).
    /// </summary>
    /// <param name="layer">The cascade layer it is in, an index into its sheet's <see cref="CssStyleSheet.Layers"/>; -1 for none (CSS Cascade 5 §6.4).</param>
    public sealed class CssStyleRule(Selector[] selectors, CssDeclaration[] declarations, int order, SourceLocation location, CssMedia media = null, int layer = -1)
    {
        public int Layer { get; } = layer;
        public bool Layered => Layer >= 0;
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
            string[] imports, bool usesViewportUnits, string[] layers, AtomTable atoms, CssMedia sheetMedia)
        {
            (Atoms, _sheetMedia) = (atoms, sheetMedia);
            Layers = layers;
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

        /// <summary>
        /// The cascade layers the sheet names, by full dotted name, in the order it first names them, a layer's enclosing
        /// layers before it (Web-Pages-Plan.md WE15); an anonymous layer has a name no other sheet can give.
        /// </summary>
        public string[] Layers { get; }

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
        /// <param name="sheetMedia">The query list the whole sheet applies under (its element's <c>media</c> attribute); null for always.</param>
        public static CssStyleSheet Parse(string text, string source, CssOrigin origin, AtomTable atoms, Diagnostics diagnostics, string location = null, CssMedia sheetMedia = null)
        {
            CssSyntax syntax = CssSyntax.ParseStyleSheet(text, source, diagnostics);
            var values = new CssValueParser(syntax, atoms) { Location = location };
            var blocks = new DeclarationBlocks();
            var rules = new List<CssStyleRule>();
            var keyframes = new List<Keyframes>();
            var media = new List<CssMedia>();
            var fontFaces = new List<CssFontFace>();
            var imports = new List<string>();
            bool importsEnded = false;
            var layers = new List<string>();
            int anonymous = 0;
            string sheetTag = "\u0001" + System.Threading.Interlocked.Increment(ref s_sheets).ToString(System.Globalization.CultureInfo.InvariantCulture) + "-";
            int Declare(string name)
            {
                int index = layers.IndexOf(name);
                if (index >= 0)
                    return index;
                int dot = name.LastIndexOf('.');
                if (dot > 0)
                    Declare(name[..dot]);
                layers.Add(name);
                return layers.Count - 1;
            }
            void Add(CssRuleSyntax[] list, CssMedia within, int layer = -1)
            {
                foreach (CssRuleSyntax rule in list)
                {
                    ReadOnlySpan<char> name = rule.IsAtRule ? syntax.Value(rule.AtKeyword) : default;
                    if (name.Equals("import", StringComparison.OrdinalIgnoreCase))
                    {
                        if (importsEnded || within != sheetMedia)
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
                            Add(rule.Rules, query, layer);
                        }
                        else if (name.Equals("layer", StringComparison.OrdinalIgnoreCase))
                        {
                            // Names inside a layer are its sublayers; a block without a name is a layer of its own, and the
                            // statement form (@layer a, b;) only declares the names in order.
                            string prefix = layer >= 0 ? layers[layer] + "." : "";
                            List<string> names = LayerNames(syntax, rule.PreludeStart, rule.PreludeEnd);
                            if (rule.BlockStart >= 0)
                                Add(rule.Rules, within, Declare(prefix + (names.Count > 0 ? names[0] : sheetTag + anonymous++)));
                            else
                            {
                                foreach (string declared in names)
                                    Declare(prefix + declared);
                            }
                        }
                        else if (name.Equals("supports", StringComparison.OrdinalIgnoreCase) && rule.BlockStart >= 0)
                        {
                            if (CssSupports.Matches(syntax, values, atoms, rule.PreludeStart, rule.PreludeEnd))
                                Add(rule.Rules, within, layer);
                        }
                        else if (name.Equals("font-face", StringComparison.OrdinalIgnoreCase) && within == sheetMedia && rule.BlockStart >= 0)
                        {
                            if (CssFontFace.Parse(syntax, rule, diagnostics) is { } face)
                                fontFaces.Add(face);
                        }
                        else
                            diagnostics.Warn(syntax.Locate(rule.AtKeyword), $"@{name} is not supported; ignored");
                        continue;
                    }
                    AddStyle(rule, within, layer, null);
                }
            }
            // A style rule, top-level (no parent) or nested in a parent's block, its selectors resolved against the
            // parent's (CSS Nesting 1 §3); then what its block nests, in order.
            void AddStyle(CssRuleSyntax rule, CssMedia within, int layer, Parent parent)
            {
                string text = null;
                Selector[] selectors;
                if (parent == null)
                    selectors = SelectorParser.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, atoms, diagnostics);
                else
                {
                    text = CssNesting.Resolve(syntax, rule.PreludeStart, rule.PreludeEnd, parent.Text, parent.Selectors);
                    selectors = text == null ? null : CssNesting.ParseSelectors(text, syntax.Locate(rule.PreludeStart), atoms, diagnostics);
                }
                if (selectors == null)
                    return;
                CssDeclaration[] declarations = blocks.Of(syntax, values, rule.Declarations, atoms, diagnostics);
                rules.Add(new CssStyleRule(selectors, declarations, rules.Count, syntax.Locate(rule.PreludeStart), within, layer));
                if (rule.Rules.Length == 0)
                    return;
                var self = new Parent(text ?? Text(syntax, rule.PreludeStart, TrimmedEnd(syntax, rule.PreludeStart, rule.PreludeEnd)), selectors);
                foreach (CssRuleSyntax nested in rule.Rules)
                    AddNested(nested, within, layer, self);
            }
            void AddNested(CssRuleSyntax rule, CssMedia within, int layer, Parent parent)
            {
                if (rule.IsNestedDeclarations)
                {
                    rules.Add(new CssStyleRule(parent.Selectors, blocks.Of(syntax, values, rule.Declarations, atoms, diagnostics), rules.Count,
                        syntax.Locate(Math.Min(rule.PreludeStart, syntax.Tokens.Length - 1)), within, layer));
                    return;
                }
                if (!rule.IsAtRule)
                {
                    AddStyle(rule, within, layer, parent);
                    return;
                }
                ReadOnlySpan<char> name = syntax.Value(rule.AtKeyword);
                if (!rule.Nested)
                {
                    diagnostics.Warn(syntax.Locate(rule.AtKeyword), $"@{name} inside a style rule is not supported; ignored");
                    return;
                }
                if (name.Equals("media", StringComparison.OrdinalIgnoreCase))
                {
                    within = CssMedia.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, within, diagnostics);
                    media.Add(within);
                }
                else if (name.Equals("supports", StringComparison.OrdinalIgnoreCase))
                {
                    if (!CssSupports.Matches(syntax, values, atoms, rule.PreludeStart, rule.PreludeEnd))
                        return;
                }
                else if (name.Equals("layer", StringComparison.OrdinalIgnoreCase))
                {
                    List<string> names = LayerNames(syntax, rule.PreludeStart, rule.PreludeEnd);
                    layer = Declare((layer >= 0 ? layers[layer] + "." : "") + (names.Count > 0 ? names[0] : sheetTag + anonymous++));
                }
                else
                {
                    diagnostics.Warn(syntax.Locate(rule.AtKeyword), $"@{name} is not supported; ignored");     // @container: no container queries
                    return;
                }
                // Declarations straight inside a nested at-rule apply with the parent's selectors (§3.2).
                if (rule.Declarations.Length > 0)
                    rules.Add(new CssStyleRule(parent.Selectors, blocks.Of(syntax, values, rule.Declarations, atoms, diagnostics), rules.Count,
                        syntax.Locate(rule.AtKeyword), within, layer));
                foreach (CssRuleSyntax nested in rule.Rules)
                    AddNested(nested, within, layer, parent);
            }
            if (sheetMedia != null)
                media.Add(sheetMedia);
            Add(syntax.Rules, sheetMedia);
            return new CssStyleSheet(source, origin, rules.ToArray(), keyframes.ToArray(), media.ToArray(), fontFaces.ToArray(), location, imports.ToArray(),
                syntax.HasViewportUnits(), layers.ToArray(), atoms, sheetMedia);
        }

        private readonly CssMedia _sheetMedia;

        /// <summary>The table its names are atoms of: its document's.</summary>
        internal AtomTable Atoms { get; }

        /// <summary>
        /// The sheet as <see cref="Parse"/> makes it with <paramref name="sheetMedia"/>, its selectors and declarations shared:
        /// a link's <c>media</c> changed (<c>media="print" onload="this.media='all'"</c>) reads no text again.
        /// </summary>
        internal CssStyleSheet Under(CssMedia sheetMedia)
        {
            if (sheetMedia == _sheetMedia)
                return this;
            var moved = new Dictionary<CssMedia, CssMedia>();
            CssMedia[] nested = Array.FindAll(Media, m => m != _sheetMedia);
            // An anonymous layer is this sheet's alone (Layers), its copy's another.
            string tag = "\u0001" + System.Threading.Interlocked.Increment(ref s_sheets).ToString(System.Globalization.CultureInfo.InvariantCulture) + "-";
            return new CssStyleSheet(Source, Origin,
                Array.ConvertAll(Rules, r => new CssStyleRule(r.Selectors, r.Declarations, r.Order, r.Location, Move(r.Media), r.Layer)),
                Array.ConvertAll(Keyframes, k => new Keyframes(k.Name, k.Frames, Move(k.Media))),
                [.. sheetMedia != null ? [sheetMedia] : Array.Empty<CssMedia>(), .. Array.ConvertAll(nested, Move)],
                FontFaces, Location, Imports, UsesViewportUnits, Array.ConvertAll(Layers, l => l.Replace("\u0001", tag, StringComparison.Ordinal)), Atoms, sheetMedia);

            CssMedia Move(CssMedia media)
            {
                if (media == _sheetMedia || media == null)
                    return sheetMedia;
                if (!moved.TryGetValue(media, out CssMedia now))
                    moved.Add(media, now = media.Within(Move(media.Outer)));
                return now;
            }
        }

        private static int s_sheets;

        /// <summary>A nesting parent: its selector list as text, resolved against its own parents, and as parsed.</summary>
        private sealed record Parent(string Text, Selector[] Selectors);

        private static int TrimmedEnd(CssSyntax syntax, int start, int end)
        {
            while (end > start && syntax.Tokens[end - 1].Kind == CssTokenKind.Whitespace)
                end--;
            return end;
        }

        /// <summary>The layer names of an <c>@layer</c> prelude: identifiers joined by dots, separated by commas.</summary>
        private static List<string> LayerNames(CssSyntax syntax, int start, int end)
        {
            var names = new List<string>();
            var name = new System.Text.StringBuilder();
            for (int i = start; i < end; i++)
            {
                CssToken token = syntax.Tokens[i];
                if (token.Kind == CssTokenKind.Ident)
                    name.Append(syntax.Value(i));
                else if (token.Kind == CssTokenKind.Delim && token.Delim == '.')
                    name.Append('.');
                else if (token.Kind == CssTokenKind.Comma && name.Length > 0)
                {
                    names.Add(name.ToString());
                    name.Clear();
                }
            }
            if (name.Length > 0)
                names.Add(name.ToString());
            return names;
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

        /// <summary>
        /// Declarations as one element computes them: <c>light-dark()</c> chosen by <paramref name="dark"/> rather than kept as
        /// text for the cascade (a canvas's fill and stroke colours, which are never cascaded).
        /// </summary>
        internal static CssDeclaration[] ParseForElement(string text, string source, AtomTable atoms, bool dark)
        {
            var diagnostics = new Diagnostics();
            (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(text, source, diagnostics);
            return Declarations(syntax, new CssValueParser(syntax, atoms) { ForElement = true, Dark = dark }, declarations, atoms, diagnostics);
        }

        private static CssDeclaration[] Declarations(CssSyntax syntax, CssValueParser values, CssDeclarationSyntax[] declarations, AtomTable atoms, Diagnostics diagnostics)
        {
            // The parser's lists, reused from block to block of a sheet (Memory-Plan.md ME9); the result is copied out exactly.
            List<CssDeclaration> result = values.DeclarationScratch;
            result.Clear();
            List<(CssProperty Property, CssValue Value)> expanded = values.ExpandedScratch;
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
                    diagnostics.Warn(syntax.Locate(declaration.Name), "'{0}' is not a property the engine supports; ignored", name.ToString());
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
                        diagnostics.Warn(syntax.Locate(values.ErrorToken), "invalid value for '{0}': {1}; ignored", CssProperties.Name((CssProperty)longhand), values.Error);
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
                        diagnostics.Warn(syntax.Locate(values.ErrorToken), "invalid value for '{0}': {1}; ignored", CssProperties.ShorthandName(shorthand), values.Error);
                    continue;
                }
                diagnostics.Warn(syntax.Locate(declaration.Name), "'{0}' is not a property the engine supports (Design.md §3.4); ignored", folded.ToString());
            }
            return result.ToArray();
        }

        private static string Text(CssSyntax syntax, int start, int end)
            => syntax.Text.Substring(syntax.Tokens[start].Start, syntax.Tokens[end - 1].Start + syntax.Tokens[end - 1].Length - syntax.Tokens[start].Start);

        private static ReadOnlySpan<char> Span(CssSyntax syntax, int start, int end)
            => start >= end ? default : syntax.Text.AsSpan(syntax.Tokens[start].Start, syntax.Tokens[end - 1].Start + syntax.Tokens[end - 1].Length - syntax.Tokens[start].Start);

        /// <summary>
        /// A sheet's declaration blocks, each parsed once and its array shared by every block of the sheet written the same
        /// (Memory-Plan.md ME8: about half of GitHub's and YouTube's blocks repeat one written before). Arrays are never
        /// written once made. A block that reported something is parsed again wherever it is met, so its reports stay.
        /// </summary>
        private sealed class DeclarationBlocks
        {
            private readonly Dictionary<string, CssDeclaration[]> _blocks = new Dictionary<string, CssDeclaration[]>();
            private char[] _key = new char[256];

            public CssDeclaration[] Of(CssSyntax syntax, CssValueParser values, CssDeclarationSyntax[] declarations, AtomTable atoms, Diagnostics diagnostics)
            {
                if (declarations.Length == 0)
                    return [];
                // Each part after its length, so no two blocks share a key whatever their values hold.
                int length = 0;
                foreach (CssDeclarationSyntax declaration in declarations)
                {
                    int value = Span(syntax, declaration.ValueStart, declaration.ValueEnd).Length;
                    if (value >= char.MaxValue || syntax.Value(declaration.Name).Length >= char.MaxValue)
                        return Declarations(syntax, values, declarations, atoms, diagnostics);
                    length += syntax.Value(declaration.Name).Length + value + 3;
                }
                if (_key.Length < length)
                    _key = new char[Math.Max(length, 2 * _key.Length)];
                int at = 0;
                foreach (CssDeclarationSyntax declaration in declarations)
                {
                    at += Append(syntax.Value(declaration.Name), at);
                    _key[at++] = declaration.Important ? '!' : ':';
                    at += Append(Span(syntax, declaration.ValueStart, declaration.ValueEnd), at);
                }
                ReadOnlySpan<char> key = _key.AsSpan(0, at);
                Dictionary<string, CssDeclaration[]>.AlternateLookup<ReadOnlySpan<char>> lookup = _blocks.GetAlternateLookup<ReadOnlySpan<char>>();
                if (lookup.TryGetValue(key, out CssDeclaration[] found))
                    return found;
                int reported = diagnostics.Reported;
                found = Declarations(syntax, values, declarations, atoms, diagnostics);
                if (diagnostics.Reported == reported)
                    lookup[key] = found;
                return found;
            }

            private int Append(ReadOnlySpan<char> text, int at)
            {
                _key[at] = (char)text.Length;
                text.CopyTo(_key.AsSpan(at + 1));
                return text.Length + 1;
            }
        }
    }

    /// <summary>
    /// CSS Nesting 1 §3: a nested rule's selectors resolved against its parent's, as text the selector parser reads again.
    /// Each complex selector without <c>&amp;</c> is relative, <c>&amp; </c> put before it; each <c>&amp;</c> becomes the
    /// parent's list as <c>:is(…)</c>, whose specificity is its most specific argument's, as the spec defines the nesting
    /// selector's, or the parent itself where that matches the same: a single compound, at the start of a compound.
    /// </summary>
    internal static class CssNesting
    {
        /// <summary>The selector list tokens [<paramref name="start"/>, <paramref name="end"/>) mean under the parent; null when empty.</summary>
        public static string Resolve(CssSyntax syntax, int start, int end, string parentText, Selector[] parent)
        {
            bool compound = parent.Length == 1 && parent[0].CompoundCount == 1 && parent[0].PseudoElement == PseudoElement.None;
            string wrapped = ":is(" + parentText + ")";
            var result = new System.Text.StringBuilder();
            int partStart = start;
            for (int i = start; i <= end; i++)
            {
                bool split = i == end || (syntax.Tokens[i].Kind == CssTokenKind.Comma && Depth(syntax, partStart, i) == 0);
                if (!split)
                    continue;
                AppendPart(partStart, i);
                partStart = i + 1;
            }
            return result.Length == 0 ? null : result.ToString();

            void AppendPart(int from, int to)
            {
                while (from < to && syntax.Tokens[from].Kind == CssTokenKind.Whitespace)
                    from++;
                while (to > from && syntax.Tokens[to - 1].Kind == CssTokenKind.Whitespace)
                    to--;
                if (from >= to)
                    return;
                if (result.Length > 0)
                    result.Append(", ");
                bool nests = false;
                for (int i = from; i < to; i++)
                    nests |= IsNesting(syntax.Tokens[i]);
                bool compoundStart = true;
                if (!nests)
                    result.Append(compound ? parentText : wrapped).Append(' ');
                for (int i = from; i < to; i++)
                {
                    CssToken token = syntax.Tokens[i];
                    if (IsNesting(token))
                        result.Append(compound && compoundStart ? parentText : wrapped);
                    else
                        result.Append(syntax.Text, token.Start, token.Length);
                    compoundStart = token.Kind == CssTokenKind.Whitespace || token.Kind == CssTokenKind.Delim && token.Delim is '>' or '+' or '~'
                        || token.Kind is CssTokenKind.Function or CssTokenKind.Comma or CssTokenKind.LeftParenthesis;
                }
            }
        }

        private static bool IsNesting(CssToken token) => token.Kind == CssTokenKind.Delim && token.Delim == '&';

        private static int Depth(CssSyntax syntax, int from, int to)
        {
            int depth = 0;
            for (int i = from; i < to; i++)
            {
                CssTokenKind kind = syntax.Tokens[i].Kind;
                if (kind is CssTokenKind.Function or CssTokenKind.LeftParenthesis or CssTokenKind.LeftSquare)
                    depth++;
                else if (kind is CssTokenKind.RightParenthesis or CssTokenKind.RightSquare)
                    depth--;
            }
            return depth;
        }

        /// <summary>A resolved selector list parsed; null when it is invalid (the rule is dropped, reported at <paramref name="location"/>).</summary>
        public static Selector[] ParseSelectors(string text, SourceLocation location, AtomTable atoms, Diagnostics diagnostics)
        {
            var local = new Diagnostics();
            CssSyntax syntax = CssSyntax.ParseComponents(text, location.ToString(), local);
            Selector[] selectors = SelectorParser.Parse(syntax, 0, syntax.Tokens.Length - 1, atoms, local);
            foreach (Diagnostic diagnostic in local)
                diagnostics.Warn(location, $"{diagnostic.Message} (in the nested selector '{text}')");
            return selectors;
        }
    }
}
