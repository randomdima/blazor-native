using System;
using System.Collections.Generic;

namespace BlazorNative.Css
{
    /// <summary>
    /// Parses declared values by the registry's grammars into <see cref="CssValue"/>s, and expands shorthands into their
    /// longhands (UI-Engine-Plan.md §4.4). A value with var() is kept as text; one outside U1's subset fails with a reason.
    /// </summary>
    public sealed class CssValueParser
    {
        /// <summary>text-decoration-line's values, as bits of a number (none is 0).</summary>
        public const int Underline = 1, Overline = 2, LineThrough = 4;

        /// <summary>color-scheme's values, as bits of a number (normal is 0).</summary>
        public const int SchemeLight = 1, SchemeDark = 2, SchemeOnly = 4;

        private readonly CssSyntax _syntax;
        private readonly CssTokens _tokens;
        private readonly AtomTable _atoms;
        private readonly List<(int Start, int End)> _components = new List<(int, int)>();

        /// <summary>Lists a sheet's declaration blocks are gathered in, one block at a time (not reentrant).</summary>
        internal List<CssDeclaration> DeclarationScratch { get; } = new List<CssDeclaration>();
        internal List<(CssProperty Property, CssValue Value)> ExpandedScratch { get; } = new List<(CssProperty, CssValue)>();
        private readonly char[] _lower = new char[64];

        // A template's parse (ParseTemplate): var()s in math functions become slots, and each math function holding one a
        // hole. Null otherwise, when a var() is never parsed.
        private List<VarSlot> _slots;
        private List<MathHole> _holes;
        private int _varLeaves;
        private bool _holeRefused;

        public CssValueParser(CssSyntax syntax, AtomTable atoms)
        {
            _syntax = syntax;
            _tokens = syntax.Tokens;
            _atoms = atoms;
        }

        /// <summary>Where the <c>url()</c>s parsed resolve from: the sheet's location; null for the document's.</summary>
        public string Location { get; init; }

        /// <summary>
        /// The value is parsed for one element (var() substituted): <c>light-dark()</c> is chosen by <see cref="Dark"/>, not
        /// kept as text for each element to choose.
        /// </summary>
        public bool ForElement { get; init; }

        /// <summary>The element's used colour scheme is dark, so <c>light-dark()</c> takes its second colour.</summary>
        public bool Dark { get; init; }

        /// <summary>Why the last parse failed, and at which token.</summary>
        public string Error { get; private set; }
        public int ErrorToken { get; private set; }

        private bool Fail(int token, string message)
        {
            Error = message;
            ErrorToken = token;
            return false;
        }

        // ---- entry points ----

        public bool ParseLonghand(CssProperty property, int start, int end, out CssValue value)
        {
            value = default;
            if (start >= end)
                return Fail(start, "the value is empty");
            if (ContainsVar(start, end))
            {
                value = CssValue.Pending(Unresolved(start, end, -1));
                return true;
            }
            if (WideKeyword(start, end, out value))
                return true;
            Split(start, end);
            if (!ParseGrammar(property, _components, out value))
                return false;
            // Checked now, chosen per element by its colour scheme as var() is substituted.
            if (!ForElement && ContainsLightDark(start, end))
                value = CssValue.Pending(Unresolved(start, end, -1));
            return true;
        }

        /// <summary>
        /// A value with var()s parsed into a template (<see cref="VarTemplate"/>, Performance-Plan.md P19): each var() a slot
        /// of the math function it sits in, and each such function a hole, kept as an expression. False when a var() stands
        /// anywhere else, or in a math function whose value is checked or chooses the grammar after it is parsed, or with a
        /// relative length beside it: such values keep the text path.
        /// </summary>
        internal bool ParseTemplate(CssProperty property, int start, int end, List<VarSlot> slots, List<MathHole> holes, out CssValue shape)
        {
            shape = default;
            (_slots, _holes, _holeRefused) = (slots, holes, false);
            try
            {
                if (start >= end || WideKeyword(start, end, out _))
                    return false;
                Split(start, end);
                return ParseGrammar(property, _components, out shape) && !_holeRefused;
            }
            finally
            {
                (_slots, _holes) = (null, null);
            }
        }

        /// <summary>
        /// A custom property's text as the one math operand it would be where a template's var() stands: null when it is
        /// more than one (a sum, a list, a keyword), holds a var(), a relative length or a percentage, all of which the text
        /// path decides.
        /// </summary>
        internal static CalcNode ParseOperand(string text, AtomTable atoms)
        {
            if (text.Contains("var(", StringComparison.OrdinalIgnoreCase))
                return null;
            (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations("--operand: " + text, "(var)", new Diagnostics());
            if (declarations.Length != 1 || declarations[0].Important || declarations[0].ValueStart >= declarations[0].ValueEnd)
                return null;
            var parser = new CssValueParser(syntax, atoms);
            int i = declarations[0].ValueStart, end = declarations[0].ValueEnd;
            CalcNode node = parser.MathFactor(ref i, end);
            parser.SkipSpaces(ref i, end);
            return node != null && i == end && !node.HasRelativeLengths && !node.HasPercentages ? node : null;
        }

        /// <summary>The shorthand's longhands and their values, the ones it leaves out as initial; false with <see cref="Error"/> when the value is invalid.</summary>
        public bool ParseShorthand(int shorthand, int start, int end, List<(CssProperty Property, CssValue Value)> output)
        {
            ReadOnlySpan<CssProperty> longhands = CssProperties.Longhands(shorthand);
            if (start >= end)
                return Fail(start, "the value is empty");
            if (ContainsVar(start, end))
            {
                var pending = CssValue.Pending(Unresolved(start, end, shorthand));
                foreach (CssProperty longhand in longhands)
                    output.Add((longhand, pending));
                return true;
            }
            if (WideKeyword(start, end, out CssValue wide))
            {
                foreach (CssProperty longhand in longhands)
                    output.Add((longhand, wide));
                return true;
            }
            if (!ForElement && ContainsLightDark(start, end))
            {
                int checkedFrom = output.Count;
                if (!ParseShorthandGrammar(shorthand, start, end, output))
                    return false;
                var pending = CssValue.Pending(Unresolved(start, end, shorthand));
                for (int i = checkedFrom; i < output.Count; i++)
                    output[i] = (output[i].Property, pending);
                return true;
            }
            return ParseShorthandGrammar(shorthand, start, end, output);
        }

        private bool ParseShorthandGrammar(int shorthand, int start, int end, List<(CssProperty Property, CssValue Value)> output)
        {
            ReadOnlySpan<CssProperty> longhands = CssProperties.Longhands(shorthand);
            Split(start, end);
            var components = new List<(int, int)>(_components);
            var values = new CssValue[longhands.Length];
            bool ok = CssProperties.Expansion(shorthand) switch
            {
                CssExpansion.Box4 => Box4(longhands, components, values),
                CssExpansion.Pair => Pair(longhands, components, values),
                CssExpansion.AnyOrder => AnyOrder(longhands, components, values, longhands.Length),
                CssExpansion.Border => Border(longhands, components, values),
                CssExpansion.Flex => Flex(components, values),
                CssExpansion.Transition or CssExpansion.Animation => Motion(CssProperties.Expansion(shorthand) == CssExpansion.Animation, components, values),
                CssExpansion.Background => Background(components, values),
                CssExpansion.BackgroundPosition => BackgroundPositions(components, values),
                CssExpansion.Mask => Mask(components, values),
                CssExpansion.Alias => ParseGrammar(longhands[0], components, out values[0]),
                CssExpansion.GridLines => GridLines(longhands, components, values),
                CssExpansion.GridTemplate => GridTemplate(longhands, components, values),
                _ => Font(components, values),
            };
            if (!ok)
                return false;
            for (int i = 0; i < longhands.Length; i++)
                output.Add((longhands[i], values[i].Kind == CssValueKind.None ? CssValue.Initial : values[i]));
            return true;
        }

        // ---- components ----

        // The sheet's values with var() by their shorthand and text, so a text written many times is held once and compiled once
        // (Memory-Plan.md ME8: GitHub writes var(--base-size-16) 939 times); one parser parses one sheet, on one thread.
        private Dictionary<string, UnresolvedValue> _unresolved;
        private char[] _unresolvedKey = new char[64];

        private UnresolvedValue Unresolved(int start, int end, int shorthand)
        {
            int from = _tokens[start].Start, length = _tokens[end - 1].Start + _tokens[end - 1].Length - from;
            if (_unresolvedKey.Length < length + 1)
                _unresolvedKey = new char[Math.Max(length + 1, 2 * _unresolvedKey.Length)];
            _unresolvedKey[0] = (char)(shorthand + 1);
            _syntax.Text.AsSpan(from, length).CopyTo(_unresolvedKey.AsSpan(1));
            ReadOnlySpan<char> key = _unresolvedKey.AsSpan(0, length + 1);
            Dictionary<string, UnresolvedValue>.AlternateLookup<ReadOnlySpan<char>> lookup = (_unresolved ??= new Dictionary<string, UnresolvedValue>()).GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(key, out UnresolvedValue value))
                lookup[key] = value = new UnresolvedValue(Text(start, end), shorthand);
            return value;
        }

        private string Text(int start, int end) => _syntax.Text.Substring(_tokens[start].Start, _tokens[end - 1].Start + _tokens[end - 1].Length - _tokens[start].Start);

        private bool ContainsVar(int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (_tokens[i].Is(CssTokenKind.Function, _syntax.Text, "var"))
                    return true;
            }
            return false;
        }

        private bool ContainsLightDark(int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (_tokens[i].Is(CssTokenKind.Function, _syntax.Text, "light-dark"))
                    return true;
            }
            return false;
        }

        private bool WideKeyword(int start, int end, out CssValue value)
        {
            value = default;
            if (end - start != 1 || _tokens[start].Kind != CssTokenKind.Ident)
                return false;
            ReadOnlySpan<char> name = _syntax.Value(start);
            if (name.Equals("initial", StringComparison.OrdinalIgnoreCase))
                value = CssValue.Initial;
            else if (name.Equals("inherit", StringComparison.OrdinalIgnoreCase))
                value = CssValue.Inherit;
            else if (name.Equals("unset", StringComparison.OrdinalIgnoreCase) || name.Equals("revert", StringComparison.OrdinalIgnoreCase))
                value = CssValue.Unset;         // revert, with only the user-agent and author origins, acts as unset for author rules
            else
                return false;
            return true;
        }

        /// <summary>The value's top-level component values, white space between them dropped, into <see cref="_components"/>.</summary>
        private void Split(int start, int end)
        {
            _components.Clear();
            for (int i = start; i < end;)
            {
                if (_tokens[i].Kind == CssTokenKind.Whitespace)
                {
                    i++;
                    continue;
                }
                int next = _syntax.SkipComponentValue(i, end);
                _components.Add((i, next));
                i = next;
            }
        }

        private int Keyword(int token)
        {
            if (_tokens[token].Kind != CssTokenKind.Ident)
                return AtomTable.None;
            ReadOnlySpan<char> name = _syntax.Value(token);
            if (name.Length > _lower.Length)
                return AtomTable.None;
            Span<char> lower = _lower.AsSpan(0, name.Length);
            for (int i = 0; i < name.Length; i++)
                lower[i] = char.IsAsciiLetterUpper(name[i]) ? (char)(name[i] | 0x20) : name[i];
            return _atoms.Find(lower);
        }

        // ---- grammars ----

        private bool ParseGrammar(CssProperty property, List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            CssGrammar grammar = CssProperties.Grammar(property);
            string name = CssProperties.Name(property);
            if (grammar == CssGrammar.FontFamily)
                return FontFamilies(components, 0, components.Count, out value);
            if (grammar == CssGrammar.DecorationLine)
                return DecorationLine(components, out value);
            if (grammar == CssGrammar.ColorScheme)
                return ColorScheme(components, out value);
            if (grammar == CssGrammar.Transform)
                return Transform(components, out value);
            if (grammar == CssGrammar.Shadow)
                return Shadow(components, out value);
            if (grammar == CssGrammar.Content)
                return Content(components, out value);
            if (grammar == CssGrammar.Cursor)
                return Cursor(components, out value);
            if (grammar == CssGrammar.Ratio)
                return Ratio(components, out value);
            if (grammar == CssGrammar.Origin)
                return Origin(components, out value);
            if (grammar == CssGrammar.TrackList)
                return TrackList(components, out value);
            if (grammar == CssGrammar.SvgDasharray)
                return Dasharray(components, out value);
            if (grammar == CssGrammar.GridAreas)
                return GridAreas(components, out value);
            if (grammar == CssGrammar.GridLine)
                return GridLine(components, out value);
            if (grammar == CssGrammar.GridAutoFlow)
                return GridAutoFlow(components, out value);
            if (grammar is CssGrammar.PropertyList or CssGrammar.TimeList or CssGrammar.DelayList or CssGrammar.TimingList or CssGrammar.NameList
                or CssGrammar.CountList or CssGrammar.DirectionList or CssGrammar.FillList)
                return ListOf(grammar, components, out value);
            if (grammar is CssGrammar.Image or CssGrammar.PositionXList or CssGrammar.PositionYList or CssGrammar.SizeList or CssGrammar.RepeatList
                or CssGrammar.AttachmentList or CssGrammar.BoxList)
                return Layers(grammar, components, out value);
            if (components.Count != 1)
                return Fail(components.Count > 1 ? components[1].Start : components[0].Start, $"'{name}' takes one value here");
            (int start, int end) = components[0];
            return grammar switch
            {
                CssGrammar.Keyword => KeywordOf(start, CssProperties.Keywords(property), out value),
                CssGrammar.LengthPercentageAuto => KeywordOr(start, CssKeywords.Auto, out value) || LengthPercentage(start, negative: true, out value),
                CssGrammar.Size or CssGrammar.MinSize => KeywordOr(start, CssKeywords.Auto, out value) || KeywordOf(start, SizingKeywords, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.MaxSize => KeywordOr(start, CssKeywords.None, out value) || KeywordOf(start, SizingKeywords, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.NonNegativeLengthPercentage => LengthPercentage(start, negative: false, out value),
                CssGrammar.IntegerOrAuto => KeywordOr(start, CssKeywords.Auto, out value) || Integer(start, out value),
                CssGrammar.Integer => Integer(start, out value),
                CssGrammar.VerticalAlign => KeywordOf(start, VerticalAlignKeywords, out value) || LengthPercentage(start, negative: true, out value),
                CssGrammar.BorderWidth => KeywordOf(start, BorderWidthKeywords, out value) || Length(start, negative: false, out value),
                CssGrammar.Color => Color(start, end, out value),
                CssGrammar.Alpha => Alpha(start, out value),
                CssGrammar.SvgLength => SvgLength(start, negative: false, out value),
                CssGrammar.SvgOffset => SvgLength(start, negative: true, out value),
                CssGrammar.SvgPaint => KeywordOr(start, CssKeywords.None, out value) || SvgPaintServer(start, end, out value) || Color(start, end, out value),
                CssGrammar.FontSize => KeywordOf(start, FontSizeKeywords, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.FontWeight => FontWeight(start, out value),
                CssGrammar.LineHeight => KeywordOr(start, CssKeywords.Normal, out value) || NonNegativeNumber(start, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.NonNegativeNumber => NonNegativeNumber(start, out value),
                CssGrammar.FlexBasis => KeywordOr(start, CssKeywords.Auto, out value) || KeywordOr(start, CssKeywords.Content, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.Gap => KeywordOr(start, CssKeywords.Normal, out value) || LengthPercentage(start, negative: false, out value),
                CssGrammar.Spacing => KeywordOr(start, CssKeywords.Normal, out value) || Length(start, negative: true, out value),
                CssGrammar.LengthPercentage => LengthPercentage(start, negative: true, out value),
                CssGrammar.Length => Length(start, negative: true, out value),
                CssGrammar.NonNegativeLength => Length(start, negative: false, out value),
                _ => Fail(start, $"no grammar for '{name}'"),
            };
        }

        // ---- SVG (SVG 2 §13.5) ----

        /// <summary>A length or percentage, or a number taken as px, as SVG's presentation attributes write lengths.</summary>
        private bool SvgLength(int token, bool negative, out CssValue value)
        {
            if (_tokens[token].Kind == CssTokenKind.Number && (negative || _tokens[token].Number >= 0))
            {
                value = CssValue.Length((float)_tokens[token].Number, CssUnit.Px);
                return true;
            }
            return LengthPercentage(token, negative, out value);
        }

        /// <summary>none, or a list of non-negative lengths separated by commas, spaces or both: a list of them, as given.</summary>
        private bool Dasharray(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out value))
                return true;
            var items = new List<CssValue>();
            bool afterComma = true;
            foreach ((int start, _) in components)
            {
                if (_tokens[start].Kind == CssTokenKind.Comma)
                {
                    if (afterComma)
                        return Fail(start, "a length is missing before ','");
                    afterComma = true;
                    continue;
                }
                if (!SvgLength(start, negative: false, out CssValue item))
                    return false;
                items.Add(item);
                afterComma = false;
            }
            if (items.Count == 0 || afterComma)
                return Fail(components.Count > 0 ? components[^1].Start : 0, "a length was expected");
            value = CssValue.List(new ValueList(items.ToArray()));
            return true;
        }

        // ---- grid (CSS Grid 2 §7, §8; Web-Pages-Plan.md WE16) ----

        /// <summary>none, or track sizes and repeat()s, line names ([…]) skipped: see properties.txt for the list's shape.</summary>
        private bool TrackList(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            components = new List<(int Start, int End)>(components);
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out value))
                return true;
            var tracks = new List<CssValue>();
            foreach ((int start, int end) in components)
            {
                if (_tokens[start].Kind == CssTokenKind.LeftSquare)
                    continue;
                if (!Track(start, end, repeat: true, out CssValue track))
                    return false;
                tracks.Add(track);
            }
            if (tracks.Count == 0)
                return Fail(components[0].Start, "a track list was expected");
            value = CssValue.List(new ValueList(tracks.ToArray()));
            return true;
        }

        /// <summary>One track size, or (where <paramref name="repeat"/>) a repeat().</summary>
        private bool Track(int start, int end, bool repeat, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[start];
            if (t.Kind == CssTokenKind.Dimension && t.Value(_syntax.Text).Equals("fr", StringComparison.OrdinalIgnoreCase))
            {
                if (t.Number < 0)
                    return Fail(start, "a negative value is not allowed here");
                value = CssValue.FromNumber((float)t.Number);
                return true;
            }
            int keyword = Keyword(start);
            if (keyword is CssKeywords.Auto or CssKeywords.MinContent or CssKeywords.MaxContent)
            {
                value = CssValue.FromKeyword(keyword);
                return true;
            }
            if (t.Kind == CssTokenKind.Function && !IsMathFunction(start))
            {
                string name = _syntax.Value(start).ToString().ToLowerInvariant();
                Split(start + 1, end - 1);
                var arguments = new List<(int Start, int End)>(_components);
                if (name == "minmax")
                {
                    if (arguments.Count != 3 || _tokens[arguments[1].Start].Kind != CssTokenKind.Comma)
                        return Fail(start, "minmax() takes two sizes separated by a comma");
                    if (!Track(arguments[0].Start, arguments[0].End, false, out CssValue min) || !Track(arguments[2].Start, arguments[2].End, false, out CssValue max))
                        return false;
                    if (min.Kind == CssValueKind.Number)
                        return Fail(arguments[0].Start, "a flexible size is not a minimum");
                    value = CssValue.List(new ValueList([CssValue.FromKeyword(CssKeywords.Minmax), min, max]));
                    return true;
                }
                if (name == "fit-content")
                {
                    if (arguments.Count != 1 || !LengthPercentage(arguments[0].Start, negative: false, out CssValue limit))
                        return Fail(start, "fit-content() takes a length or percentage");
                    value = CssValue.List(new ValueList([CssValue.FromKeyword(CssKeywords.FitContent), limit]));
                    return true;
                }
                if (name == "repeat" && repeat)
                {
                    if (arguments.Count < 3 || _tokens[arguments[1].Start].Kind != CssTokenKind.Comma)
                        return Fail(start, "repeat() takes a count, a comma and tracks");
                    CssValue count;
                    int countKeyword = Keyword(arguments[0].Start);
                    if (countKeyword is CssKeywords.AutoFill or CssKeywords.AutoFit)
                        count = CssValue.FromKeyword(countKeyword);
                    else if (!Integer(arguments[0].Start, out count) || count.Number < 1)
                        return Fail(arguments[0].Start, "repeat()'s count is a positive integer, auto-fill or auto-fit");
                    var items = new List<CssValue> { CssValue.FromKeyword(CssKeywords.Repeat), count };
                    for (int i = 2; i < arguments.Count; i++)
                    {
                        if (_tokens[arguments[i].Start].Kind == CssTokenKind.LeftSquare)
                            continue;
                        if (!Track(arguments[i].Start, arguments[i].End, false, out CssValue track))
                            return false;
                        items.Add(track);
                    }
                    if (items.Count == 2)
                        return Fail(start, "repeat() repeats at least one track");
                    value = CssValue.List(new ValueList(items.ToArray()));
                    return true;
                }
                return Fail(start, $"'{name}()' is not a track function the engine reads (minmax, fit-content, repeat)");
            }
            return LengthPercentage(start, negative: false, out value);
        }

        /// <summary>none, or strings of names, one row each: the column count, then each cell's name ('.' for none).</summary>
        private bool GridAreas(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out value))
                return true;
            var cells = new List<CssValue>();
            int columns = -1;
            foreach ((int start, _) in components)
            {
                if (_tokens[start].Kind != CssTokenKind.String)
                    return Fail(start, "grid-template-areas is none or strings");
                string[] names = _syntax.Value(start).ToString().Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
                if (columns >= 0 && names.Length != columns)
                    return Fail(start, "each row of grid-template-areas names as many columns");
                columns = names.Length;
                foreach (string name in names)
                    cells.Add(CssValue.FromKeyword(name.Trim('.').Length == 0 ? CssKeywords.None : _atoms.Intern(name)));
            }
            if (columns <= 0)
                return Fail(components[0].Start, "grid-template-areas names at least one column");
            cells.Insert(0, CssValue.FromNumber(columns));
            value = CssValue.List(new ValueList(cells.ToArray()));
            return true;
        }

        /// <summary>auto, an integer line, span with a count, or an area's name.</summary>
        private bool GridLine(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count == 1)
            {
                int start = components[0].Start;
                if (KeywordOr(start, CssKeywords.Auto, out value))
                    return true;
                if (_tokens[start].Kind == CssTokenKind.Number)
                {
                    if (!Integer(start, out value) || value.Number == 0)
                        return Fail(start, "a grid line is a non-zero integer");
                    return true;
                }
                if (_tokens[start].Kind == CssTokenKind.Ident && Keyword(start) != CssKeywords.Span)
                {
                    value = CssValue.FromKeyword(_atoms.Intern(_syntax.Value(start)));
                    return true;
                }
            }
            if (components.Count == 2 && Keyword(components[0].Start) == CssKeywords.Span)
            {
                if (_tokens[components[1].Start].Kind == CssTokenKind.Number)
                {
                    if (!Integer(components[1].Start, out CssValue span) || span.Number < 1)
                        return Fail(components[1].Start, "a span is a positive integer");
                    value = CssValue.List(new ValueList([CssValue.FromKeyword(CssKeywords.Span), span]));
                    return true;
                }
            }
            return Fail(components[0].Start, "a grid line is auto, an integer, span and a count, or an area's name");
        }

        /// <summary>row or column, and dense: a keyword, or a list of the keyword and dense.</summary>
        private bool GridAutoFlow(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            int direction = CssKeywords.Row;
            bool dense = false;
            foreach ((int start, _) in components)
            {
                int keyword = Keyword(start);
                if (keyword is CssKeywords.Row or CssKeywords.Column)
                    direction = keyword;
                else if (keyword == CssKeywords.Dense)
                    dense = true;
                else
                    return Fail(start, "grid-auto-flow is row or column, and dense");
            }
            value = dense ? CssValue.List(new ValueList([CssValue.FromKeyword(direction), CssValue.FromKeyword(CssKeywords.Dense)])) : CssValue.FromKeyword(direction);
            return true;
        }

        /// <summary>grid-row, grid-column, grid-area: lines separated by '/', those left out auto, or the first line's when it names an area (§8.4).</summary>
        private bool GridLines(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values)
        {
            components = new List<(int Start, int End)>(components);
            var parts = new List<List<(int Start, int End)>> { new List<(int Start, int End)>() };
            foreach (var component in components)
            {
                if (_tokens[component.Start].Kind == CssTokenKind.Delim && _tokens[component.Start].Delim == '/')
                    parts.Add(new List<(int Start, int End)>());
                else
                    parts[^1].Add(component);
            }
            if (parts.Count > longhands.Length || parts.Exists(p => p.Count == 0))
                return Fail(components[0].Start, "lines separated by '/', none of them empty");
            for (int i = 0; i < parts.Count; i++)
            {
                if (!ParseGrammar(longhands[i], parts[i], out values[i]))
                    return false;
            }
            for (int i = parts.Count; i < longhands.Length; i++)
            {
                // A name stands for the line it names on the other side too: grid-area's column start copies the row start.
                int from = longhands.Length == 4 ? (i == 1 ? 0 : i - 2) : 0;
                CssValue copied = values[from];
                values[i] = copied.Kind == CssValueKind.Keyword && copied.Keyword != CssKeywords.Auto ? copied : CssValue.FromKeyword(CssKeywords.Auto);
            }
            return true;
        }

        /// <summary>grid-template: none, or rows '/' columns; its areas are none either way.</summary>
        private bool GridTemplate(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values)
        {
            components = new List<(int Start, int End)>(components);
            values[2] = CssValue.FromKeyword(CssKeywords.None);
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out values[0]))
            {
                values[1] = values[0];
                return true;
            }
            int slash = components.FindIndex(c => _tokens[c.Start].Kind == CssTokenKind.Delim && _tokens[c.Start].Delim == '/');
            if (slash <= 0 || slash == components.Count - 1)
                return Fail(components[0].Start, "grid-template is none or rows / columns (its areas form is not read)");
            return TrackList(components.GetRange(0, slash), out values[0]) && TrackList(components.GetRange(slash + 1, components.Count - slash - 1), out values[1]);
        }

        // ---- aspect-ratio (CSS Sizing 4 §5.1) ----

        /// <summary>auto, a ratio (a number, or width / height), or both: a list of auto (when given) and the two numbers; auto alone a keyword.</summary>
        private bool Ratio(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            var rest = new List<(int Start, int End)>(components);
            if (rest.Count > 0 && Keyword(rest[0].Start) == CssKeywords.Auto)
                rest.RemoveAt(0);
            else if (rest.Count > 0 && Keyword(rest[^1].Start) == CssKeywords.Auto)
                rest.RemoveAt(rest.Count - 1);
            if (rest.Count == 0)
                return components.Count == 1 ? KeywordOr(components[0].Start, CssKeywords.Auto, out value) : Fail(components[0].Start, "a ratio was expected");
            if (!NonNegativeNumber(rest[0].Start, out CssValue width))
                return false;
            float height = 1;
            if (rest.Count == 3 && _tokens[rest[1].Start].Kind == CssTokenKind.Delim && _tokens[rest[1].Start].Delim == '/')
            {
                if (!NonNegativeNumber(rest[2].Start, out CssValue second))
                    return false;
                height = second.Number;
            }
            else if (rest.Count != 1)
                return Fail(rest[1].Start, "a ratio is a number, or width / height");
            CssValue ratio = CssValue.FromNumber(height);
            value = CssValue.List(new ValueList(rest.Count == components.Count ? [width, ratio] : [CssValue.FromKeyword(CssKeywords.Auto), width, ratio]));
            return true;
        }

        // ---- cursor (CSS UI 4 §5.1) ----

        private static readonly int[] CursorKeywords =
        [
            CssKeywords.Auto, CssKeywords.Default, CssKeywords.None, CssKeywords.Pointer, CssKeywords.Text, CssKeywords.Move, CssKeywords.NotAllowed,
            CssKeywords.Grab, CssKeywords.Grabbing, CssKeywords.Wait, CssKeywords.Progress, CssKeywords.Crosshair, CssKeywords.Help,
            CssKeywords.EwResize, CssKeywords.NsResize, CssKeywords.NeswResize, CssKeywords.NwseResize,
        ];

        /// <summary>A keyword, or <c>url()</c> images each with an optional hot spot (two numbers), separated by commas, then a keyword.</summary>
        private bool Cursor(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            components = new List<(int Start, int End)>(components);       // a math function's arguments are split into _components
            var images = new List<CursorUrl>();
            int first = 0;
            for (int c = 0; c < components.Count; c++)
            {
                if (_tokens[components[c].Start].Kind != CssTokenKind.Comma)
                    continue;
                int count = c - first;
                if (count is not (1 or 3) || Url(components[first].Start, components[first].End) is not { } url)
                    return Fail(components[first < c ? first : c].Start, "a cursor image is url() and an optional hot spot (two numbers), followed by a comma");
                float x = float.NaN, y = float.NaN;
                if (count == 3)
                {
                    if (!Number(components[first + 1].Start, out CssValue hotX) || !Number(components[first + 2].Start, out CssValue hotY))
                        return false;
                    if (hotX.Kind != CssValueKind.Number || hotY.Kind != CssValueKind.Number || hotX.Number < 0 || hotY.Number < 0)
                        return Fail(components[first + 1].Start, "a cursor's hot spot is two numbers, not negative");
                    (x, y) = (hotX.Number, hotY.Number);
                }
                images.Add(new CursorUrl(url, x, y));
                first = c + 1;
            }
            if (components.Count - first != 1 || Url(components[first].Start, components[first].End) != null)
                return Fail(components[Math.Min(first, components.Count - 1)].Start, "a cursor ends with a keyword, after any url() images");
            if (!KeywordOf(components[first].Start, CursorKeywords, out CssValue fallback))
                return false;
            value = images.Count == 0 ? fallback : CssValue.Cursors(new CursorList(images.ToArray(), fallback.Keyword));
            return true;
        }

        // ---- generated content (CSS Generated Content 3 §1) ----

        /// <summary>normal, none, or strings and <c>attr(name)</c> one after another.</summary>
        private bool Content(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count == 1 && (KeywordOr(components[0].Start, CssKeywords.Normal, out value) || KeywordOr(components[0].Start, CssKeywords.None, out value)))
                return true;
            var parts = new ContentPart[components.Count];
            for (int c = 0; c < components.Count; c++)
            {
                (int start, int end) = components[c];
                if (_tokens[start].Kind == CssTokenKind.String)
                    parts[c] = new ContentPart(_syntax.Value(start).ToString());
                else if (_tokens[start].Is(CssTokenKind.Function, _syntax.Text, "attr") && end - start >= 3 && _tokens[start + 1].Kind == CssTokenKind.Ident
                         && _tokens[end - 1].Kind == CssTokenKind.RightParenthesis)
                    parts[c] = new ContentPart("", _atoms.Intern(_syntax.Value(start + 1).ToString().ToLowerInvariant()));
                else
                    return Fail(start, "content is strings and attr(name), or normal or none (counters, quotes and images are not supported)");
            }
            value = CssValue.Contents(new ContentList(parts));
            return true;
        }

        // ---- shadows (CSS Backgrounds 3 §7.1) ----

        /// <summary>none, or shadows separated by commas.</summary>
        private bool Shadow(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out value))
                return true;
            components = new List<(int Start, int End)>(components);       // a colour function's arguments are split into _components
            var shadows = new List<BoxShadow>();
            int first = 0;
            for (int c = 0; c <= components.Count; c++)
            {
                if (c < components.Count && _tokens[components[c].Start].Kind != CssTokenKind.Comma)
                    continue;
                if (c == first)
                    return Fail(c < components.Count ? components[c].Start : components[^1].Start, "a shadow is missing");
                if (!OneShadow(components, first, c, out BoxShadow shadow))
                    return false;
                shadows.Add(shadow);
                first = c + 1;
            }
            value = CssValue.Shadows(new ShadowList(shadows.ToArray()));
            return true;
        }

        /// <summary>
        /// One shadow: <c>inset</c>, two to four lengths together (x, y, blur, spread; the blur not negative, unless a math
        /// function's, which the painter clamps) and a colour, in any order.
        /// </summary>
        private bool OneShadow(List<(int Start, int End)> components, int from, int to, out BoxShadow shadow)
        {
            shadow = null;
            bool inset = false, coloured = false;
            CssValue color = CssValue.FromKeyword(CssKeywords.Currentcolor);
            var lengths = new List<CssValue>(4);
            int lengthsEnd = -1;
            for (int c = from; c < to; c++)
            {
                (int start, int end) = components[c];
                if (!inset && Keyword(start) == CssKeywords.Inset)
                {
                    inset = true;
                    continue;
                }
                if (_tokens[start].Kind == CssTokenKind.Dimension || (_tokens[start].Kind == CssTokenKind.Number && _tokens[start].Number == 0) || IsMathFunction(start))
                {
                    if (lengths.Count > 0 && lengthsEnd != c)
                        return Fail(start, "a shadow's lengths are written together");
                    if (lengths.Count == 4)
                        return Fail(start, "a shadow takes at most four lengths");
                    if (!Length(start, negative: lengths.Count != 2, out CssValue length))
                        return lengths.Count == 2 && _tokens[start].Number < 0 ? Fail(start, "a shadow's blur cannot be negative") : false;
                    lengths.Add(length);
                    lengthsEnd = c + 1;
                    continue;
                }
                if (!coloured && Color(start, end, out color))
                {
                    coloured = true;
                    continue;
                }
                return Fail(start, "a shadow is inset, two to four lengths and a colour");
            }
            if (lengths.Count < 2)
                return Fail(components[from].Start, "a shadow needs at least its two offsets");
            CssValue zero = CssValue.Length(0, CssUnit.Px);
            shadow = new BoxShadow(lengths[0], lengths[1], lengths.Count > 2 ? lengths[2] : zero, lengths.Count > 3 ? lengths[3] : zero, color, inset);
            return true;
        }

        // ---- transforms (Interaction-Plan.md §4.8) ----

        /// <summary>none, or 2D transform functions separated by white space.</summary>
        private bool Transform(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            components = new List<(int Start, int End)>(components);       // a function's arguments are split into _components
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out value))
                return true;
            var functions = new TransformFunction[components.Count];
            for (int c = 0; c < components.Count; c++)
            {
                (int start, int end) = components[c];
                if (_tokens[start].Kind != CssTokenKind.Function)
                    return Fail(start, "a transform function was expected (translate, scale, rotate, skew, matrix)");
                string name = _syntax.Value(start).ToString().ToLowerInvariant();
                TransformKind? kind = name switch
                {
                    "translate" => TransformKind.Translate,
                    "translatex" => TransformKind.TranslateX,
                    "translatey" => TransformKind.TranslateY,
                    "scale" => TransformKind.Scale,
                    "scalex" => TransformKind.ScaleX,
                    "scaley" => TransformKind.ScaleY,
                    "rotate" => TransformKind.Rotate,
                    "skew" => TransformKind.Skew,
                    "skewx" => TransformKind.SkewX,
                    "skewy" => TransformKind.SkewY,
                    "matrix" => TransformKind.Matrix,
                    _ => null,
                };
                if (kind == null)
                    return Fail(start, $"'{name}()' is not a transform function the engine supports (2D: translate, scale, rotate, skew, matrix)");
                Split(start + 1, end - 1);
                var arguments = new List<CssValue>();
                for (int i = 0; i < _components.Count; i++)
                {
                    int token = _components[i].Start;
                    if (_tokens[token].Kind == CssTokenKind.Comma)
                    {
                        if (i % 2 == 0)
                            return Fail(token, "misplaced ','");
                        continue;
                    }
                    if (i % 2 == 1)
                        return Fail(token, "the arguments are separated by commas");
                    CssValue argument;
                    bool ok = kind switch
                    {
                        TransformKind.Translate or TransformKind.TranslateX or TransformKind.TranslateY => LengthPercentage(token, negative: true, out argument),
                        TransformKind.Rotate or TransformKind.Skew or TransformKind.SkewX or TransformKind.SkewY => Angle(token, out argument),
                        _ => Number(token, out argument),
                    };
                    if (!ok)
                        return false;
                    arguments.Add(argument);
                }
                int count = arguments.Count;
                bool valid = kind switch
                {
                    TransformKind.Translate or TransformKind.Scale or TransformKind.Skew => count is 1 or 2,
                    TransformKind.Matrix => count == 6,
                    _ => count == 1,
                };
                if (!valid)
                    return Fail(start, $"'{name}()' takes {(kind == TransformKind.Matrix ? "six arguments" : kind is TransformKind.Translate or TransformKind.Scale or TransformKind.Skew ? "one or two arguments" : "one argument")}");
                functions[c] = new TransformFunction(kind.Value, arguments.ToArray());
            }
            value = CssValue.Transform(new TransformList(functions));
            return true;
        }

        /// <summary>An angle (deg, rad, grad, turn; or 0) as degrees, or a math function coming to one.</summary>
        private bool Angle(int token, out CssValue value)
        {
            value = default;
            if (IsMathFunction(token))
                return MathFunction(token, MathType.Angle, out value, holes: true);
            if (!Angle(token, out float degrees))
            {
                return _tokens[token].Kind == CssTokenKind.Dimension
                    ? Fail(token, $"the unit '{_syntax.Value(token)}' is not an angle (deg, rad, grad, turn)")
                    : Fail(token, "an angle was expected (deg, rad, grad, turn)");
            }
            value = CssValue.FromNumber(degrees);
            return true;
        }

        private bool Number(int token, out CssValue value)
        {
            value = default;
            if (IsMathFunction(token))
                return MathFunction(token, MathType.Number, out value, holes: true);
            if (_tokens[token].Kind != CssTokenKind.Number)
                return Fail(token, "a number was expected");
            value = CssValue.FromNumber((float)_tokens[token].Number);
            return true;
        }

        /// <summary>Which axis a position names: a keyword its own, center either, a length or percentage the place it stands in.</summary>
        private enum PositionAxis : byte
        {
            X,
            Y,
            Either,
            Place,
        }

        /// <summary>
        /// transform-origin and object-position: one or two positions as [x, y] (CSS Transforms 1 §6, CSS Backgrounds 3 §3.5's
        /// 2D forms). A keyword names its axis and center either, so two keywords come in either order (<c>center left</c>);
        /// beside a length or percentage, x comes first.
        /// </summary>
        private bool Origin(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count is < 1 or > 2)
                return Fail(components.Count > 0 ? components[^1].Start : 0, "transform-origin takes one or two positions here (2D)");
            if (!Position(components[0].Start, out CssValue first, out PositionAxis firstAxis))
                return false;
            if (components.Count == 1)
            {
                value = CssValue.List(new ValueList(firstAxis == PositionAxis.Y ? [CssValue.Percentage(50), first] : [first, CssValue.Percentage(50)]));
                return true;
            }
            int token = components[1].Start;
            if (!Position(token, out CssValue second, out PositionAxis secondAxis))
                return false;
            bool swapped = firstAxis == PositionAxis.Y || secondAxis == PositionAxis.X;
            bool valid = swapped ? (firstAxis is PositionAxis.Y or PositionAxis.Either) && (secondAxis is PositionAxis.X or PositionAxis.Either)
                                 : firstAxis != PositionAxis.Y && secondAxis != PositionAxis.X;
            if (!valid)
                return Fail(token, "two positions are x then y, or keywords of both axes in either order");
            value = CssValue.List(new ValueList(swapped ? [second, first] : [first, second]));
            return true;
        }

        private bool Position(int token, out CssValue value, out PositionAxis axis)
        {
            int keyword = Keyword(token);
            (value, axis) = keyword switch
            {
                CssKeywords.Left => (CssValue.Percentage(0), PositionAxis.X),
                CssKeywords.Right => (CssValue.Percentage(100), PositionAxis.X),
                CssKeywords.Top => (CssValue.Percentage(0), PositionAxis.Y),
                CssKeywords.Bottom => (CssValue.Percentage(100), PositionAxis.Y),
                CssKeywords.Center => (CssValue.Percentage(50), PositionAxis.Either),
                _ => (default, PositionAxis.Place),
            };
            if (value.Kind != CssValueKind.None)
                return true;
            if (_tokens[token].Kind != CssTokenKind.Ident && LengthPercentage(token, negative: true, out value))
                return true;
            return Fail(token, "a position was expected (left, center, right, top, bottom, a length or a percentage)");
        }

        // ---- motion: lists of times, timing functions, names and keywords (Interaction-Plan.md U3.6) ----

        private static readonly int[] TimingKeywords =
            [CssKeywords.Ease, CssKeywords.Linear, CssKeywords.EaseIn, CssKeywords.EaseOut, CssKeywords.EaseInOut, CssKeywords.StepStart, CssKeywords.StepEnd];

        /// <summary>The intrinsic sizing keywords of width, height and their minimums and maximums (CSS Sizing 3 §3.1).</summary>
        private static readonly int[] SizingKeywords = [CssKeywords.MinContent, CssKeywords.MaxContent, CssKeywords.FitContent];

        private static readonly int[] DirectionKeywords = [CssKeywords.Normal, CssKeywords.Reverse, CssKeywords.Alternate, CssKeywords.AlternateReverse];

        private static readonly int[] FillKeywords = [CssKeywords.None, CssKeywords.Forwards, CssKeywords.Backwards, CssKeywords.Both];

        private static readonly int[] StepPositions = [CssKeywords.JumpStart, CssKeywords.JumpEnd, CssKeywords.JumpNone, CssKeywords.JumpBoth, CssKeywords.Start, CssKeywords.End];

        /// <summary>A comma-separated list of one-component items of a list grammar.</summary>
        private bool ListOf(CssGrammar grammar, List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            components = new List<(int Start, int End)>(components);       // a timing function's arguments are split into _components
            var items = new List<CssValue>();
            bool expectItem = true;
            foreach ((int start, int end) in components)
            {
                if (_tokens[start].Kind == CssTokenKind.Comma)
                {
                    if (expectItem)
                        return Fail(start, "an item is missing before ','");
                    expectItem = true;
                    continue;
                }
                if (!expectItem)
                    return Fail(start, "items are separated by commas");
                if (!ListItem(grammar, start, end, items))
                    return false;
                expectItem = false;
            }
            if (expectItem)
                return Fail(components.Count > 0 ? components[^1].Start : 0, "the list ends with ','");
            if (grammar is CssGrammar.PropertyList or CssGrammar.NameList && items.Count > 1 && items.Exists(i => i.IsKeyword(CssKeywords.None)))
                return Fail(components[0].Start, "'none' cannot be one of several items");
            value = CssValue.List(new ValueList(items.ToArray()));
            return true;
        }

        private bool ListItem(CssGrammar grammar, int start, int end, List<CssValue> items)
        {
            CssValue item = default;
            bool ok = grammar switch
            {
                CssGrammar.TimeList => Time(start, negative: false, out item),
                CssGrammar.DelayList => Time(start, negative: true, out item),
                CssGrammar.TimingList => Timing(start, end, out item),
                CssGrammar.CountList => KeywordOr(start, CssKeywords.Infinite, out item) || NonNegativeNumber(start, out item),
                CssGrammar.DirectionList => KeywordOf(start, DirectionKeywords, out item),
                CssGrammar.FillList => KeywordOf(start, FillKeywords, out item),
                CssGrammar.NameList => KeywordOr(start, CssKeywords.None, out item) || Name(start, out item),
                _ => TransitionProperty(start, items),
            };
            if (ok && grammar != CssGrammar.PropertyList)
                items.Add(item);
            return ok;
        }

        /// <summary>A time: seconds or milliseconds (CSS Values 4 §7.2), as seconds; negative only for a delay.</summary>
        private bool Time(int token, bool negative, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[token];
            if (t.Kind != CssTokenKind.Dimension)
                return Fail(token, "a time (s or ms) was expected");
            ReadOnlySpan<char> unit = t.Value(_syntax.Text);
            double seconds = unit.Equals("s", StringComparison.OrdinalIgnoreCase) ? t.Number
                : unit.Equals("ms", StringComparison.OrdinalIgnoreCase) ? t.Number / 1000 : double.NaN;
            if (double.IsNaN(seconds))
                return Fail(token, $"the unit '{unit}' is not a time (s, ms)");
            if (seconds < 0 && !negative)
                return Fail(token, "a negative time is not allowed here");
            value = CssValue.Seconds((float)seconds);
            return true;
        }

        /// <summary>A timing function: a keyword, cubic-bezier(x1, y1, x2, y2) with x in 0..1, or steps(n[, position]).</summary>
        private bool Timing(int start, int end, out CssValue value)
        {
            value = default;
            if (_tokens[start].Kind == CssTokenKind.Ident)
                return KeywordOf(start, TimingKeywords, out value);
            bool bezier = _tokens[start].Is(CssTokenKind.Function, _syntax.Text, "cubic-bezier");
            if (!bezier && !_tokens[start].Is(CssTokenKind.Function, _syntax.Text, "steps"))
                return Fail(start, "a timing function was expected (ease, linear, cubic-bezier(), steps(), ...)");
            Split(start + 1, end - 1);
            var arguments = new List<int>();
            for (int i = 0; i < _components.Count; i++)
            {
                bool comma = _tokens[_components[i].Start].Kind == CssTokenKind.Comma;
                if (comma != (i % 2 == 1))
                    return Fail(_components[i].Start, "the arguments are separated by commas");
                if (!comma)
                    arguments.Add(_components[i].Start);
            }
            if (bezier)
            {
                if (arguments.Count != 4 || arguments.Exists(a => _tokens[a].Kind != CssTokenKind.Number))
                    return Fail(start, "cubic-bezier() takes four numbers");
                float x1 = (float)_tokens[arguments[0]].Number, x2 = (float)_tokens[arguments[2]].Number;
                if (x1 is < 0 or > 1 || x2 is < 0 or > 1)
                    return Fail(start, "cubic-bezier()'s x values are between 0 and 1");
                value = CssValue.Timing(new TimingFunction(false, x1, (float)_tokens[arguments[1]].Number, x2, (float)_tokens[arguments[3]].Number, 0, AtomTable.None));
                return true;
            }
            if (arguments.Count is < 1 or > 2 || _tokens[arguments[0]].Kind != CssTokenKind.Number || !_tokens[arguments[0]].IsInteger || _tokens[arguments[0]].Number < 1)
                return Fail(start, "steps() takes a positive integer and an optional position");
            int position = CssKeywords.End;
            if (arguments.Count == 2)
            {
                if (!KeywordOf(arguments[1], StepPositions, out CssValue keyword))
                    return false;
                position = keyword.Keyword;
            }
            int count = (int)_tokens[arguments[0]].Number;
            if (position == CssKeywords.JumpNone && count < 2)
                return Fail(start, "steps() with jump-none takes at least two steps");
            value = CssValue.Timing(new TimingFunction(true, 0, 0, 0, 0, count, position));
            return true;
        }

        /// <summary>An animation's name: an identifier or a string (CSS Animations 1 §3.2), case-sensitive, as written.</summary>
        private bool Name(int token, out CssValue value)
        {
            value = default;
            if (_tokens[token].Kind is not (CssTokenKind.Ident or CssTokenKind.String))
                return Fail(token, "a name was expected");
            value = CssValue.FromKeyword(_atoms.Intern(_syntax.Value(token)));
            return true;
        }

        /// <summary>A transition-property item: all, none, or a property (a shorthand its longhands, each a number: its id; an unknown one -1, kept as CSS keeps it).</summary>
        private bool TransitionProperty(int token, List<CssValue> items)
        {
            if (_tokens[token].Kind != CssTokenKind.Ident)
                return Fail(token, "a property name was expected");
            int keyword = Keyword(token);
            if (keyword is CssKeywords.All or CssKeywords.None)
            {
                items.Add(CssValue.FromKeyword(keyword));
                return true;
            }
            Span<char> name = stackalloc char[64];
            ReadOnlySpan<char> written = _syntax.Value(token);
            if (written.Length > name.Length)
            {
                items.Add(CssValue.FromNumber(-1));
                return true;
            }
            name = name[..written.Length];
            written.ToLowerInvariant(name);
            int longhand = CssProperties.FindLonghand(name), shorthand = CssProperties.FindShorthand(name);
            if (longhand >= 0)
                items.Add(CssValue.FromNumber(longhand));
            else if (shorthand >= 0)
            {
                foreach (CssProperty member in CssProperties.Longhands(shorthand))
                    items.Add(CssValue.FromNumber((int)member));
            }
            else
                items.Add(CssValue.FromNumber(-1));
            return true;
        }

        /// <summary>
        /// The transition and animation shorthands: comma-separated items, each its components in any order, into the
        /// longhands' lists; what an item leaves out is its longhand's initial value. A first time is the duration, a second
        /// the delay; an animation's name is whatever identifier no other part takes.
        /// </summary>
        private bool Motion(bool animation, List<(int Start, int End)> components, CssValue[] values)
        {
            int count = animation ? 7 : 4;
            var lists = new List<CssValue>[count];
            for (int i = 0; i < count; i++)
                lists[i] = new List<CssValue>();
            var item = new CssValue[count];
            int index = 0;
            for (int at = 0; at <= components.Count; at++)
            {
                if (at < components.Count && _tokens[components[at].Start].Kind != CssTokenKind.Comma)
                    continue;
                // An item: the components since the last comma.
                Array.Clear(item);
                List<CssValue> named = null;                                // a shorthand names several longhands: one item each
                int times = 0;
                for (int c = index; c < at; c++)
                {
                    (int start, int end) = components[c];
                    const int duration = 1, timing = 2, delay = 3;          // the same places in both shorthands' longhand lists
                    if (_tokens[start].Kind == CssTokenKind.Dimension)
                    {
                        if (times == 2)
                            return Fail(start, "an item has at most two times");
                        if (!Time(start, negative: times == 1, out CssValue time))
                            return false;
                        item[times++ == 0 ? duration : delay] = time;
                        continue;
                    }
                    if (item[timing].Kind == CssValueKind.None && (_tokens[start].Kind == CssTokenKind.Function || Keyword(start) is int k && Array.IndexOf(TimingKeywords, k) >= 0)
                        && Timing(start, end, out CssValue function))
                    {
                        item[timing] = function;
                        continue;
                    }
                    if (!animation)
                    {
                        if (named != null || !TransitionProperty(start, named = new List<CssValue>()))
                            return Fail(start, "an item names at most one property");
                        continue;
                    }
                    int keyword = Keyword(start);
                    if (item[4].Kind == CssValueKind.None && (keyword == CssKeywords.Infinite || _tokens[start].Kind == CssTokenKind.Number)
                        && (KeywordOr(start, CssKeywords.Infinite, out CssValue iterations) || NonNegativeNumber(start, out iterations)))
                        item[4] = iterations;
                    else if (item[5].Kind == CssValueKind.None && Array.IndexOf(DirectionKeywords, keyword) >= 0)
                        item[5] = CssValue.FromKeyword(keyword);
                    else if (item[6].Kind == CssValueKind.None && Array.IndexOf(FillKeywords, keyword) >= 0 && keyword != CssKeywords.None)
                        item[6] = CssValue.FromKeyword(keyword);
                    else if (item[0].Kind == CssValueKind.None && (keyword == CssKeywords.None || Name(start, out _)))
                        item[0] = keyword == CssKeywords.None ? CssValue.FromKeyword(CssKeywords.None) : CssValue.FromKeyword(_atoms.Intern(_syntax.Value(start)));
                    else
                        return Fail(start, "this part of an animation item is given twice or not understood");
                }
                if (at == index && components.Count > 0)
                    return Fail(at < components.Count ? components[at].Start : components[^1].Start, "an item is empty");
                for (int p = 0; p < (named?.Count ?? 1); p++)
                {
                    if (named != null)
                        item[0] = named[p];
                    for (int i = 0; i < count; i++)
                        lists[i].Add(item[i].Kind != CssValueKind.None ? item[i] : MotionInitial(animation, i));
                }
                index = at + 1;
            }
            for (int i = 0; i < count; i++)
                values[i] = CssValue.List(new ValueList(lists[i].ToArray()));
            return true;
        }

        private static CssValue MotionInitial(bool animation, int index) => (animation, index) switch
        {
            (false, 0) => CssValue.FromKeyword(CssKeywords.All),
            (_, 1) or (_, 3) => CssValue.Seconds(0),
            (_, 2) => CssValue.FromKeyword(CssKeywords.Ease),
            (true, 0) => CssValue.FromKeyword(CssKeywords.None),
            (true, 4) => CssValue.FromNumber(1),
            (true, 5) => CssValue.FromKeyword(CssKeywords.Normal),
            _ => CssValue.FromKeyword(CssKeywords.None),
        };

        private static readonly int[] VerticalAlignKeywords =
            [CssKeywords.Baseline, CssKeywords.Sub, CssKeywords.Super, CssKeywords.TextTop, CssKeywords.TextBottom, CssKeywords.Middle, CssKeywords.Top, CssKeywords.Bottom];

        private static readonly int[] BorderWidthKeywords = [CssKeywords.Thin, CssKeywords.Medium, CssKeywords.Thick];

        private static readonly int[] FontSizeKeywords =
        [
            CssKeywords.XxSmall, CssKeywords.XSmall, CssKeywords.Small, CssKeywords.Medium, CssKeywords.Large, CssKeywords.XLarge,
            CssKeywords.XxLarge, CssKeywords.XxxLarge, CssKeywords.Smaller, CssKeywords.Larger,
        ];

        private bool KeywordOr(int token, int keyword, out CssValue value)
        {
            bool match = Keyword(token) == keyword;
            value = match ? CssValue.FromKeyword(keyword) : default;
            return match;
        }

        private bool KeywordOf(int token, int[] keywords, out CssValue value)
        {
            int atom = Keyword(token);
            if (atom != AtomTable.None && Array.IndexOf(keywords, atom) >= 0)
            {
                value = CssValue.FromKeyword(atom);
                return true;
            }
            value = default;
            return Fail(token, $"'{_syntax.Value(token)}' is not a valid keyword here");
        }

        private bool Length(int token, bool negative, out CssValue value) => Dimension(token, negative, percentage: false, out value);

        private bool LengthPercentage(int token, bool negative, out CssValue value) => Dimension(token, negative, percentage: true, out value);

        private bool Dimension(int token, bool negative, bool percentage, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[token];
            if (IsMathFunction(token))
                return MathFunction(token, percentage ? MathType.LengthPercentage : MathType.Length, out value, holes: true);
            if (!negative && t.Kind is CssTokenKind.Number or CssTokenKind.Dimension or CssTokenKind.Percentage && t.Number < 0)
                return Fail(token, "a negative value is not allowed here");
            switch (t.Kind)
            {
                case CssTokenKind.Number when t.Number == 0:
                    value = CssValue.Length(0, CssUnit.Px);
                    return true;
                case CssTokenKind.Percentage when percentage:
                    value = CssValue.Percentage((float)t.Number);
                    return true;
                case CssTokenKind.Dimension:
                    ReadOnlySpan<char> unit = t.Value(_syntax.Text);
                    if (CssUnits.Length(unit) is not { } known)
                        return Fail(token, $"the unit '{unit}' is not supported (px, em, rem, vw, vh, ch, ex)");
                    value = CssValue.Length((float)t.Number, known);
                    return true;
                default:
                    return Fail(token, percentage ? "a length or percentage was expected" : "a length was expected");
            }
        }

        // ---- math functions (CSS Values 4 §10) ----

        internal enum MathType : byte
        {
            Number,
            Length,
            LengthPercentage,
            Angle,

            /// <summary>A hue: an angle, or a number of degrees.</summary>
            AngleOrNumber,
        }

        private bool IsMathFunction(int token) => _tokens[token].Kind == CssTokenKind.Function && MathOp(_syntax.Value(token)) != null;

        /// <summary>The operation of the math function named <paramref name="name"/>; <see cref="CalcOp.Value"/> for calc(), which is its argument.</summary>
        internal static CalcOp? MathOp(ReadOnlySpan<char> name)
        {
            foreach ((string Name, CalcOp Op) function in MathFunctions)
            {
                if (name.Equals(function.Name, StringComparison.OrdinalIgnoreCase))
                    return function.Op;
            }
            return null;
        }

        private static readonly (string Name, CalcOp Op)[] MathFunctions =
        [
            ("calc", CalcOp.Value), ("min", CalcOp.Min), ("max", CalcOp.Max), ("clamp", CalcOp.Clamp), ("sin", CalcOp.Sin), ("cos", CalcOp.Cos),
            ("tan", CalcOp.Tan), ("asin", CalcOp.Asin), ("acos", CalcOp.Acos), ("atan", CalcOp.Atan), ("atan2", CalcOp.Atan2),
        ];

        /// <summary>
        /// A math function at <paramref name="token"/> (calc(), min(), max(), clamp(), sin(), cos(), tan(), asin(), acos(),
        /// atan(), atan2()), which must come to <paramref name="type"/>: folded into a number, length, percentage, sum or
        /// angle (a number of degrees) when it holds no relative length, else kept for the computed-value step. Percentages
        /// compared by min(), max() or clamp(), or inside a trigonometric function, are not supported.
        /// </summary>
        /// <param name="holes">
        /// Whether a template (<see cref="ParseTemplate"/>) may keep var()s here, its type checked per element: only where the
        /// value is taken as it comes, without a check or a choice of grammar made on it after.
        /// </param>
        private bool MathFunction(int token, MathType type, out CssValue value, bool holes = false)
        {
            value = default;
            int end = _syntax.SkipComponentValue(token, _tokens.Length);
            int i = token;
            int slotted = _varLeaves;
            CalcNode node = MathCall(ref i, end);
            if (node == null)
                return false;
            if (node.ComparesPercentages)
                return Fail(token, "min(), max() and clamp() of percentages are not supported");
            if (_varLeaves != slotted)
                return Hole(token, node, type, holes, out value);
            if (node.Evaluate(CalcBasis.Ones) is not { } shape)
                return Fail(token, "the math function's types do not fit together (a length times a length, a division by a length, a number plus a length, sin() of a length, atan2() of two types)");
            if (!Fits(type, shape, node.HasPercentages))
            {
                return Fail(token, type switch
                {
                    MathType.Number => "the math function must come to a number here",
                    MathType.Length => "the math function must come to a length here",
                    MathType.LengthPercentage => "the math function must come to a length or percentage here",
                    MathType.Angle => "the math function must come to an angle here",
                    _ => "the math function must come to an angle or a number here",
                });
            }
            value = node.HasRelativeLengths ? CssValue.Expression(node) : CssValue.Of(node.Evaluate(CalcBasis.Ones).Value);
            return true;
        }

        /// <summary>A template's math function holding var()s, whose type the values of its slots decide per element.</summary>
        private bool Hole(int token, CalcNode node, MathType type, bool holes, out CssValue value)
        {
            value = default;
            if (!holes || node.HasRelativeLengths)
            {
                _holeRefused = true;
                return Fail(token, "a var() here keeps its text");
            }
            _holes.Add(new MathHole(node, type, node.HasPercentages));
            value = CssValue.Expression(node);
            return true;
        }

        /// <summary>
        /// A var() in a template's math function, as a slot: its name and fallback as the text path finds them in the text
        /// (StyleEngine.Resolve), and set apart from its neighbours, so that a single operand substituted for it could
        /// not run into them as text.
        /// </summary>
        private CalcNode VarSlot(ref int i, int end)
        {
            int function = i, after = _syntax.SkipComponentValue(i, end), close = after - 1;
            int name = function + 1;
            SkipSpaces(ref name, close);
            int next = name + 1;
            SkipSpaces(ref next, close);
            if (_tokens[close].Kind != CssTokenKind.RightParenthesis || after >= _tokens.Length || !SetApart(_tokens[function - 1], before: true)
                || !SetApart(_tokens[after], before: false) || name >= close || _tokens[name].Kind != CssTokenKind.Ident
                || (next < close && _tokens[next].Kind != CssTokenKind.Comma))
                return RefuseSlot(function);
            int nameStart = _tokens[function].Start + _tokens[function].Length;
            string text = _syntax.Text[nameStart..(next < close ? _tokens[next].Start : _tokens[close].Start)].Trim();
            string fallback = next < close ? _syntax.Text[(_tokens[next].Start + _tokens[next].Length).._tokens[close].Start].Trim() : null;
            if (!text.StartsWith("--", StringComparison.Ordinal) || !_syntax.Value(name).SequenceEqual(text)
                || (fallback != null && fallback.Contains("var(", StringComparison.OrdinalIgnoreCase)))
                return RefuseSlot(function);
            var slot = new VarSlot(_atoms.Intern(text), fallback);
            int index = _slots.IndexOf(slot);
            if (index < 0)
            {
                index = _slots.Count;
                _slots.Add(slot);
            }
            _varLeaves++;
            i = after;
            return new CalcNode(CalcOp.Var, CssValue.FromNumber(index), null);

            static bool SetApart(CssToken token, bool before) => token.Kind switch
            {
                CssTokenKind.Whitespace or CssTokenKind.Comma => true,
                CssTokenKind.Function or CssTokenKind.LeftParenthesis => before,
                CssTokenKind.RightParenthesis => !before,
                CssTokenKind.Delim => token.Delim is '*' or '/',
                _ => false,
            };
        }

        private CalcNode RefuseSlot(int function)
        {
            _holeRefused = true;
            Fail(function, "this var() keeps its text");
            return null;
        }

        /// <summary>Whether a math function whose value has <paramref name="shape"/> stands where <paramref name="type"/> is wanted.</summary>
        internal static bool Fits(MathType type, CalcResult shape, bool hasPercentages) => type switch
        {
            MathType.Number => shape.Type == CalcType.Number,
            MathType.Length => shape.Type == CalcType.Length && shape.Percent == 0 && !hasPercentages,
            MathType.LengthPercentage => shape.Type == CalcType.Length,
            MathType.Angle => shape.Type == CalcType.Angle,
            _ => shape.Type != CalcType.Length,
        };

        /// <summary>A math function at <paramref name="i"/> (its arguments up to its ')'); <paramref name="i"/> ends after it.</summary>
        private CalcNode MathCall(ref int i, int end)
        {
            int function = i;
            CalcOp op = MathOp(_syntax.Value(function)).Value;
            int close = _syntax.SkipComponentValue(i, end) - 1;
            if (_tokens[close].Kind != CssTokenKind.RightParenthesis)
            {
                Fail(i, $"'{Name()}(' is not closed");
                return null;
            }
            int most = op switch
            {
                CalcOp.Min or CalcOp.Max => int.MaxValue,
                CalcOp.Clamp => 3,
                CalcOp.Atan2 => 2,
                _ => 1,
            };
            var arguments = new List<CalcNode>();
            int at = i + 1;
            while (true)
            {
                CalcNode argument = MathSum(ref at, close);
                if (argument == null)
                    return null;
                arguments.Add(argument);
                SkipSpaces(ref at, close);
                if (at >= close)
                    break;
                if (_tokens[at].Kind != CssTokenKind.Comma || arguments.Count == most)
                {
                    Fail(at, $"unexpected in '{Name()}()'");
                    return null;
                }
                at++;
            }
            i = close + 1;
            if (op == CalcOp.Value)
                return arguments[0];
            if (op is CalcOp.Clamp or CalcOp.Atan2 && arguments.Count != most)
            {
                Fail(close, $"{Name()}() takes {(most == 3 ? "three" : "two")} arguments");
                return null;
            }
            if (op >= CalcOp.Sin && arguments.Exists(a => a.HasPercentages))
            {
                Fail(function, $"a percentage cannot be an argument of {Name()}() (Chromium refuses it too)");
                return null;
            }
            return new CalcNode(op, default, arguments.ToArray());

            string Name() => _syntax.Value(function).ToString().ToLowerInvariant();
        }

        private void SkipSpaces(ref int i, int end)
        {
            while (i < end && _tokens[i].Kind == CssTokenKind.Whitespace)
                i++;
        }

        /// <summary>Terms joined by + and - (which CSS wants white space around).</summary>
        private CalcNode MathSum(ref int i, int end)
        {
            CalcNode left = MathProduct(ref i, end);
            while (left != null)
            {
                int before = i;
                SkipSpaces(ref i, end);
                if (i >= end || _tokens[i].Kind != CssTokenKind.Delim || _tokens[i].Delim is not ('+' or '-'))
                {
                    i = before;
                    break;
                }
                if (i == before || i + 1 >= end || _tokens[i + 1].Kind != CssTokenKind.Whitespace)
                {
                    Fail(i, "+ and - need white space on both sides in a math function");
                    return null;
                }
                CalcOp op = _tokens[i].Delim == '+' ? CalcOp.Add : CalcOp.Subtract;
                i++;
                CalcNode right = MathProduct(ref i, end);
                left = right == null ? null : new CalcNode(op, default, [left, right]);
            }
            return left;
        }

        /// <summary>Factors joined by * and /.</summary>
        private CalcNode MathProduct(ref int i, int end)
        {
            CalcNode left = MathFactor(ref i, end);
            while (left != null)
            {
                int before = i;
                SkipSpaces(ref i, end);
                if (i >= end || _tokens[i].Kind != CssTokenKind.Delim || _tokens[i].Delim is not ('*' or '/'))
                {
                    i = before;
                    break;
                }
                CalcOp op = _tokens[i].Delim == '*' ? CalcOp.Multiply : CalcOp.Divide;
                i++;
                CalcNode right = MathFactor(ref i, end);
                left = right == null ? null : new CalcNode(op, default, [left, right]);
            }
            return left;
        }

        /// <summary>A number, length or percentage, a parenthesised sum, or a nested math function.</summary>
        private CalcNode MathFactor(ref int i, int end)
        {
            SkipSpaces(ref i, end);
            if (i >= end)
            {
                Fail(Math.Min(i, _tokens.Length - 1), "a value is missing in a math function");
                return null;
            }
            CssToken t = _tokens[i];
            switch (t.Kind)
            {
                case CssTokenKind.Number:
                    i++;
                    return new CalcNode(CalcOp.Value, CssValue.FromNumber((float)t.Number), null);
                case CssTokenKind.Percentage:
                    i++;
                    return new CalcNode(CalcOp.Value, CssValue.Percentage((float)t.Number), null);
                case CssTokenKind.Dimension when CssUnits.DegreesPer(t.Value(_syntax.Text)) is var degrees && !double.IsNaN(degrees):
                    i++;
                    return new CalcNode(CalcOp.Angle, CssValue.FromNumber((float)(t.Number * degrees)), null);
                case CssTokenKind.Dimension:
                    if (!Dimension(i, negative: true, percentage: false, out CssValue length))
                        return null;
                    i++;
                    return new CalcNode(CalcOp.Value, length, null);
                case CssTokenKind.Ident when Constant(_syntax.Value(i)) is { } constant:
                    i++;
                    return new CalcNode(CalcOp.Value, CssValue.FromNumber(constant), null);
                case CssTokenKind.LeftParenthesis:
                {
                    int close = _syntax.SkipComponentValue(i, end) - 1;
                    int inside = i + 1;
                    CalcNode sum = MathSum(ref inside, close);
                    SkipSpaces(ref inside, close);
                    if (sum == null)
                        return null;
                    if (inside != close)
                    {
                        Fail(inside, "unexpected in a parenthesised math expression");
                        return null;
                    }
                    i = close + 1;
                    return sum;
                }
                case CssTokenKind.Function when _slots != null && t.Is(CssTokenKind.Function, _syntax.Text, "var"):
                    return VarSlot(ref i, end);
                case CssTokenKind.Function when IsMathFunction(i):
                    return MathCall(ref i, end);
                default:
                    Fail(i, "a number, length, percentage, angle, e, pi or math function was expected");
                    return null;
            }
        }

        /// <summary>
        /// e and pi (CSS Values 4 §10.7.1). Not infinity, -infinity or NaN: the engine has no clamp of an infinite length
        /// to the largest one, so they are left out rather than half done.
        /// </summary>
        private static float? Constant(ReadOnlySpan<char> name)
            => name.Equals("e", StringComparison.OrdinalIgnoreCase) ? MathF.E : name.Equals("pi", StringComparison.OrdinalIgnoreCase) ? MathF.PI : null;

        private bool Integer(int token, out CssValue value)
        {
            value = default;
            if (_tokens[token].Kind != CssTokenKind.Number || !_tokens[token].IsInteger)
                return Fail(token, "an integer was expected");
            value = CssValue.FromNumber((float)_tokens[token].Number);
            return true;
        }

        private bool NonNegativeNumber(int token, out CssValue value)
        {
            value = default;
            if (IsMathFunction(token))
                return MathFunction(token, MathType.Number, out value);
            if (_tokens[token].Kind != CssTokenKind.Number)
                return Fail(token, "a number was expected");
            if (_tokens[token].Number < 0)
                return Fail(token, "a negative number is not allowed here");
            value = CssValue.FromNumber((float)_tokens[token].Number);
            return true;
        }

        /// <summary>A number or percentage, clamped to 0..1 as opacity's computed value is.</summary>
        private bool Alpha(int token, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[token];
            if (t.Kind is not (CssTokenKind.Number or CssTokenKind.Percentage))
                return Fail(token, "a number or percentage was expected");
            value = CssValue.FromNumber(Math.Clamp((float)(t.Kind == CssTokenKind.Percentage ? t.Number / 100 : t.Number), 0, 1));
            return true;
        }

        private bool FontWeight(int token, out CssValue value)
        {
            if (KeywordOr(token, CssKeywords.Normal, out value) || KeywordOr(token, CssKeywords.Bold, out value)
                || KeywordOr(token, CssKeywords.Bolder, out value) || KeywordOr(token, CssKeywords.Lighter, out value))
                return true;
            if (_tokens[token].Kind == CssTokenKind.Number && _tokens[token].Number is >= 1 and <= 1000)
            {
                value = CssValue.FromNumber((float)_tokens[token].Number);
                return true;
            }
            return Fail(token, "a font weight is normal, bold, bolder, lighter or a number from 1 to 1000");
        }

        private bool DecorationLine(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count == 1 && KeywordOr(components[0].Start, CssKeywords.None, out value))
                return true;
            int lines = 0;
            foreach ((int start, _) in components)
            {
                int line = DecorationLineOf(start);
                if (line == 0 || (lines & line) != 0)
                    return Fail(start, "text-decoration-line takes none, or underline, overline and line-through once each");
                lines |= line;
            }
            value = CssValue.FromNumber(lines);
            return true;
        }

        /// <summary>
        /// <c>normal | [ light | dark | &lt;custom-ident&gt; ]+ &amp;&amp; only?</c> (CSS Color Adjust 1 §2.1): the schemes
        /// as bits, a custom ident (a scheme the engine does not know) kept out; <c>only</c> alone is invalid.
        /// </summary>
        private bool ColorScheme(List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            if (components.Count == 1 && Keyword(components[0].Start) == CssKeywords.Normal)
            {
                value = CssValue.FromNumber(0);
                return true;
            }
            int schemes = 0, named = 0;
            foreach ((int start, int end) in components)
            {
                int atom = Keyword(start);
                if (end - start != 1 || _tokens[start].Kind != CssTokenKind.Ident || atom is CssKeywords.Normal or CssKeywords.None
                    || atom is CssKeywords.Initial or CssKeywords.Inherit or CssKeywords.Unset or CssKeywords.Revert)
                    return Fail(start, "color-scheme takes normal, or scheme names and only");
                if (atom == CssKeywords.Only)
                {
                    if ((schemes & SchemeOnly) != 0)
                        return Fail(start, "only is given once in color-scheme");
                    schemes |= SchemeOnly;
                    continue;
                }
                named++;
                schemes |= atom == CssKeywords.Light ? SchemeLight : atom == CssKeywords.Dark ? SchemeDark : 0;
            }
            if (named == 0)
                return Fail(components[0].Start, "color-scheme names a scheme besides only");
            value = CssValue.FromNumber(schemes);
            return true;
        }

        /// <summary>The text-decoration-line bit a keyword names; 0 for any other component.</summary>
        private int DecorationLineOf(int start)
        {
            int atom = Keyword(start);
            return atom == CssKeywords.Underline ? Underline : atom == CssKeywords.Overline ? Overline : atom == CssKeywords.LineThrough ? LineThrough : 0;
        }

        /// <summary>
        /// Adds a component to a text-decoration-line the shorthand already set from lines: its value is several
        /// components (<c>text-decoration: underline overline</c>), which <see cref="AnyOrder"/> sees one at a time.
        /// </summary>
        private bool MoreDecorationLines(ReadOnlySpan<CssProperty> longhands, (int Start, int End) component, CssValue[] values, int count)
        {
            int i = longhands[..count].IndexOf(CssProperty.TextDecorationLine);
            if (i < 0 || values[i].Kind != CssValueKind.Number)
                return false;
            int line = DecorationLineOf(component.Start), lines = (int)values[i].Number;
            if (line == 0 || (lines & line) != 0)
                return false;
            values[i] = CssValue.FromNumber(lines | line);
            return true;
        }

        /// <summary>A comma-separated list of family names (strings, or identifiers joined by spaces) and generic families.</summary>
        private bool FontFamilies(List<(int Start, int End)> components, int from, int to, out CssValue value)
        {
            value = default;
            var families = new List<FontFamily>();
            int i = from;
            while (i < to)
            {
                (int start, _) = components[i];
                if (_tokens[start].Kind == CssTokenKind.String)
                {
                    families.Add(new FontFamily(_syntax.Value(start).ToString()));
                    i++;
                }
                else if (_tokens[start].Kind == CssTokenKind.Ident)
                {
                    int atom = Keyword(start);
                    bool generic = atom is CssKeywords.Serif or CssKeywords.SansSerif or CssKeywords.Monospace or CssKeywords.Cursive or CssKeywords.Fantasy or CssKeywords.SystemUi;
                    if (generic && (i + 1 == to || _tokens[components[i + 1].Start].Kind == CssTokenKind.Comma))
                    {
                        families.Add(new FontFamily(_atoms.Name(atom), atom));
                        i++;
                    }
                    else
                    {
                        string name = _syntax.Value(start).ToString();
                        for (i++; i < to && _tokens[components[i].Start].Kind == CssTokenKind.Ident; i++)
                            name += " " + _syntax.Value(components[i].Start).ToString();
                        families.Add(new FontFamily(name));
                    }
                }
                else
                    return Fail(start, "a font family is a name or a string");
                if (i < to)
                {
                    if (_tokens[components[i].Start].Kind != CssTokenKind.Comma || i + 1 == to)
                        return Fail(components[i].Start, "font families are separated by commas");
                    i++;
                }
            }
            if (families.Count == 0)
                return Fail(components.Count > 0 ? components[0].Start : 0, "no font family");
            value = CssValue.Families(families.ToArray());
            return true;
        }

        // ---- colours ----

        private bool Color(int start, int end, out CssValue value)
        {
            value = default;
            CssToken t = _tokens[start];
            if (t.Kind == CssTokenKind.Hash)
                return HexColor(start, out value);
            if (t.Kind == CssTokenKind.Ident)
            {
                int atom = Keyword(start);
                if (atom == CssKeywords.Currentcolor)
                {
                    value = CssValue.FromKeyword(atom);
                    return true;
                }
                if (atom == CssKeywords.Transparent)
                {
                    value = CssValue.Color(0);
                    return true;
                }
                if (NamedColors.Find(t.Value(_syntax.Text), out uint rgb))
                {
                    value = CssValue.Color(rgb << 8 | 0xFF);
                    return true;
                }
                return Fail(start, $"'{t.Value(_syntax.Text)}' is not a colour");
            }
            if (t.Kind == CssTokenKind.Function)
            {
                ReadOnlySpan<char> name = t.Value(_syntax.Text);
                bool rgb = name.Equals("rgb", StringComparison.OrdinalIgnoreCase) || name.Equals("rgba", StringComparison.OrdinalIgnoreCase);
                bool hsl = name.Equals("hsl", StringComparison.OrdinalIgnoreCase) || name.Equals("hsla", StringComparison.OrdinalIgnoreCase);
                if (rgb || hsl)
                    return ColorFunction(start, end, hsl, out value);
                if (name.Equals("color-mix", StringComparison.OrdinalIgnoreCase))
                    return ColorMix(start, end, out value);
                if (name.Equals("light-dark", StringComparison.OrdinalIgnoreCase))
                    return LightDark(start, end, out value);
                if (SpaceFunction(name) is { } function)
                    return SpaceColor(start, end, function, out value);
            }
            return Fail(start, "a colour was expected");
        }

        private bool HexColor(int token, out CssValue value)
        {
            value = default;
            ReadOnlySpan<char> hex = _syntax.Value(token);
            if (hex.Length is not (3 or 4 or 6 or 8))
                return Fail(token, "a hex colour has 3, 4, 6 or 8 digits");
            uint digits = 0;
            foreach (char c in hex)
            {
                if (!char.IsAsciiHexDigit(c))
                    return Fail(token, "a hex colour has only hex digits");
                digits = digits << 4 | (uint)(char.IsAsciiDigit(c) ? c - '0' : (c | 0x20) - 'a' + 10);
            }
            uint rgba = hex.Length switch
            {
                3 => Double(digits >> 8 & 0xF) << 24 | Double(digits >> 4 & 0xF) << 16 | Double(digits & 0xF) << 8 | 0xFF,
                4 => Double(digits >> 12 & 0xF) << 24 | Double(digits >> 8 & 0xF) << 16 | Double(digits >> 4 & 0xF) << 8 | Double(digits & 0xF),
                6 => digits << 8 | 0xFF,
                _ => digits,
            };
            value = CssValue.Color(rgba);
            return true;

            static uint Double(uint nibble) => nibble << 4 | nibble;
        }

        /// <summary>rgb()/rgba()/hsl()/hsla() in either syntax: commas between three or four arguments, or spaces with "/ alpha".</summary>
        private bool ColorFunction(int function, int end, bool hsl, out CssValue value)
        {
            value = default;
            Split(function + 1, end - 1);
            var arguments = new List<int>();
            bool commas = _components.Exists(c => _tokens[c.Start].Kind == CssTokenKind.Comma);
            int alpha = -1;
            for (int i = 0; i < _components.Count; i++)
            {
                int token = _components[i].Start;
                CssToken t = _tokens[token];
                if (commas && t.Kind == CssTokenKind.Comma)
                {
                    if (i % 2 == 0)
                        return Fail(token, "misplaced ',' in a colour function");
                    continue;
                }
                if (!commas && t.Kind == CssTokenKind.Delim && t.Delim == '/')
                {
                    if (arguments.Count != 3 || i + 2 != _components.Count)
                        return Fail(token, "'/' comes before the alpha, the last argument");
                    alpha = _components[i + 1].Start;
                    break;
                }
                if (commas && i % 2 == 1)
                    return Fail(token, "arguments are separated by commas here");
                arguments.Add(token);
            }
            if (commas && arguments.Count == 4)
            {
                alpha = arguments[3];
                arguments.RemoveAt(3);
            }
            if (arguments.Count != 3)
                return Fail(function, "a colour function has three arguments and an optional alpha");
            float a = 1;
            if (alpha >= 0)
            {
                if (!Alpha(alpha, out CssValue alphaValue))
                    return false;
                a = alphaValue.Number;
            }
            float r, g, b;
            if (hsl)
            {
                if (!Hue(arguments[0], out float h) || !Fraction(arguments[1], out float s) || !Fraction(arguments[2], out float l))
                    return false;
                (r, g, b) = HslToRgb(h, s, l);
            }
            else if (!Channel(arguments[0], out r) || !Channel(arguments[1], out g) || !Channel(arguments[2], out b))
                return false;
            value = CssValue.Color(Byte(r) << 24 | Byte(g) << 16 | Byte(b) << 8 | Byte(a));
            return true;

            static uint Byte(float unit) => (uint)MathF.Round(Math.Clamp(unit, 0, 1) * 255);
        }

        private enum ColorSpaceFunction : byte
        {
            Hwb,
            Lab,
            Lch,
            Oklab,
            Oklch,
        }

        private static ColorSpaceFunction? SpaceFunction(ReadOnlySpan<char> name)
            => name.Equals("hwb", StringComparison.OrdinalIgnoreCase) ? ColorSpaceFunction.Hwb
             : name.Equals("lab", StringComparison.OrdinalIgnoreCase) ? ColorSpaceFunction.Lab
             : name.Equals("lch", StringComparison.OrdinalIgnoreCase) ? ColorSpaceFunction.Lch
             : name.Equals("oklab", StringComparison.OrdinalIgnoreCase) ? ColorSpaceFunction.Oklab
             : name.Equals("oklch", StringComparison.OrdinalIgnoreCase) ? ColorSpaceFunction.Oklch
             : null;

        /// <summary>
        /// <c>hwb()</c>, <c>lab()</c>, <c>lch()</c>, <c>oklab()</c> and <c>oklch()</c> (CSS Color 4 §8–§9): three components
        /// separated by spaces and an optional <c>/ alpha</c>, each a number, a percentage (of the component's reference
        /// range), <c>none</c> (0) or a math function; converted to sRGB and clipped. No relative colour syntax (<c>from</c>).
        /// </summary>
        private bool SpaceColor(int function, int end, ColorSpaceFunction space, out CssValue value)
        {
            value = default;
            Split(function + 1, end - 1);
            var parts = new List<(int Start, int End)>(_components);
            if (parts.Count > 0 && _tokens[parts[0].Start].Kind == CssTokenKind.Ident && _syntax.Value(parts[0].Start).Equals("from", StringComparison.OrdinalIgnoreCase))
                return Fail(parts[0].Start, "relative colour syntax (from) is not supported (Tech-Debt E39)");
            int alphaToken = -1;
            if (parts.Count == 5 && _tokens[parts[3].Start].Kind == CssTokenKind.Delim && _tokens[parts[3].Start].Delim == '/')
                alphaToken = parts[4].Start;
            else if (parts.Count != 3)
                return Fail(function, "this colour function has three components and an optional '/ alpha'");
            float alpha = 1;
            if (alphaToken >= 0 && !ColorAlpha(alphaToken, out alpha))
                return false;
            // Each component's reference range: what 100% means (CSS Color 4 §8.1, §9.1).
            (float First, float Second, float Third) range = space switch
            {
                ColorSpaceFunction.Lab => (100, 125, 125),
                ColorSpaceFunction.Lch => (100, 150, 0),
                ColorSpaceFunction.Oklab => (1, 0.4f, 0.4f),
                ColorSpaceFunction.Oklch => (1, 0.4f, 0),
                _ => (0, 100, 100),
            };
            bool hueFirst = space == ColorSpaceFunction.Hwb, hueThird = space is ColorSpaceFunction.Lch or ColorSpaceFunction.Oklch;
            if (!Component(parts[0].Start, hueFirst, range.First, out float c1) || !Component(parts[1].Start, false, range.Second, out float c2)
                || !Component(parts[2].Start, hueThird, range.Third, out float c3))
                return false;
            (float r, float g, float b) = space switch
            {
                ColorSpaceFunction.Hwb => Hwb(c1, c2 / 100, c3 / 100),
                ColorSpaceFunction.Lab => CssColors.LabToSrgb(Math.Clamp(c1, 0, 100), c2, c3),
                ColorSpaceFunction.Lch => CssColors.ToSrgb(CssColors.Space.Lch, Math.Clamp(c1, 0, 100), MathF.Max(c2, 0), c3),
                ColorSpaceFunction.Oklab => CssColors.OklabToSrgb(Math.Clamp(c1, 0, 1), c2, c3),
                _ => CssColors.ToSrgb(CssColors.Space.Oklch, Math.Clamp(c1, 0, 1), MathF.Max(c2, 0), c3),
            };
            value = CssValue.Color(CssColors.Rgba(r, g, b, alpha));
            return true;

            static (float, float, float) Hwb(float hue, float white, float black)
            {
                (white, black) = (Math.Clamp(white, 0, 1), Math.Clamp(black, 0, 1));
                if (white + black >= 1)
                {
                    float gray = white / (white + black);
                    return (gray, gray, gray);
                }
                (float r, float g, float b) = HslToRgb(hue, 1, 0.5f);
                float scale = 1 - white - black;
                return (r * scale + white, g * scale + white, b * scale + white);
            }
        }

        /// <summary>A colour function's component: a number, a percentage of <paramref name="hundred"/>, <c>none</c> or a math function; with <paramref name="hue"/>, an angle or a number of degrees.</summary>
        private bool Component(int token, bool hue, float hundred, out float value)
        {
            value = 0;
            CssToken t = _tokens[token];
            if (t.Kind == CssTokenKind.Ident && _syntax.Value(token).Equals("none", StringComparison.OrdinalIgnoreCase))
                return true;
            if (hue)
                return Hue(token, out value);
            if (t.Kind == CssTokenKind.Number)
            {
                value = (float)t.Number;
                return true;
            }
            if (t.Kind == CssTokenKind.Percentage)
            {
                value = (float)(t.Number / 100 * hundred);
                return true;
            }
            if (IsMathFunction(token))
            {
                if (MathFunction(token, MathType.LengthPercentage, out CssValue folded) && folded.Kind is CssValueKind.Percentage or CssValueKind.Number)
                {
                    value = folded.Kind == CssValueKind.Percentage ? folded.Number / 100 * hundred : folded.Number;
                    return true;
                }
                if (MathFunction(token, MathType.Number, out folded) && folded.Kind == CssValueKind.Number)
                {
                    value = folded.Number;
                    return true;
                }
                return Fail(token, "a colour component's math function must come to a number or a percentage");
            }
            return Fail(token, "a colour component is a number, a percentage or none");
        }

        /// <summary>An alpha: a number, a percentage, <c>none</c> (0) or a math function, clamped to 0..1.</summary>
        private bool ColorAlpha(int token, out float alpha)
        {
            if (!Component(token, false, 1, out alpha))
                return false;
            alpha = Math.Clamp(alpha, 0, 1);
            return true;
        }

        /// <summary>
        /// <c>color-mix(in SPACE [shorter hue]?, COLOR [P]?, COLOR [P]?)</c> (CSS Color 5 §2): the percentages as the spec
        /// normalises them (one missing is the rest of 100%, both missing 50% each, a sum under 100% scaling the alpha), in
        /// srgb, srgb-linear, lab, oklab, lch or oklch; the hue the shorter way (another method is refused).
        /// </summary>
        private bool ColorMix(int function, int end, out CssValue value)
        {
            value = default;
            var groups = new List<List<(int Start, int End)>> { new List<(int, int)>() };
            Split(function + 1, end - 1);
            foreach ((int Start, int End) component in _components)
            {
                if (_tokens[component.Start].Kind == CssTokenKind.Comma)
                    groups.Add(new List<(int, int)>());
                else
                    groups[^1].Add(component);
            }
            if (groups.Count != 3 || groups[0].Count < 2 || !_syntax.Value(groups[0][0].Start).Equals("in", StringComparison.OrdinalIgnoreCase))
                return Fail(function, "color-mix() takes 'in' and a colour space, then two colours");
            if (_tokens[groups[0][1].Start].Kind != CssTokenKind.Ident || CssColors.SpaceNamed(_syntax.Value(groups[0][1].Start)) is not { } space)
                return Fail(groups[0][1].Start, "color-mix() interpolates in srgb, srgb-linear, lab, oklab, lch or oklch here");
            if (groups[0].Count > 2 && !(groups[0].Count == 4 && CssColors.Polar(space) && _syntax.Value(groups[0][2].Start).Equals("shorter", StringComparison.OrdinalIgnoreCase)
                && _syntax.Value(groups[0][3].Start).Equals("hue", StringComparison.OrdinalIgnoreCase)))
                return Fail(groups[0][2].Start, "only the shorter hue interpolation is supported");
            if (!MixPart(groups[1], out uint first, out float? p1) || !MixPart(groups[2], out uint second, out float? p2))
                return false;
            float w1 = p1 ?? 1 - (p2 ?? 0.5f), w2 = p2 ?? 1 - (p1 ?? 0.5f);
            if (w1 < 0 || w2 < 0 || w1 + w2 <= 0)
                return Fail(function, "color-mix()'s percentages must not be negative or both zero");
            float sum = w1 + w2;
            value = CssValue.Color(CssColors.Mix(space, first, second, w2 / sum, MathF.Min(sum, 1)));
            return true;
        }

        /// <summary>One of <c>color-mix()</c>'s colours with its percentage, before or after it.</summary>
        private bool MixPart(List<(int Start, int End)> part, out uint rgba, out float? percentage)
        {
            (rgba, percentage) = (0, null);
            if (part.Count is not (1 or 2))
                return Fail(part.Count > 0 ? part[0].Start : 0, "a colour of color-mix() is a colour and an optional percentage");
            int colour = 0;
            if (part.Count == 2)
            {
                int percent = _tokens[part[0].Start].Kind == CssTokenKind.Percentage || IsMathFunction(part[0].Start) ? 0 : 1;
                colour = 1 - percent;
                if (!Component(part[percent].Start, false, 1, out float p))
                    return false;
                if (p is < 0 or > 1)
                    return Fail(part[percent].Start, "a percentage of color-mix() is from 0% to 100%");
                percentage = p;
            }
            if (!Color(part[colour].Start, part[colour].End, out CssValue parsed))
                return false;
            if (parsed.Kind != CssValueKind.Color)
                return Fail(part[colour].Start, "currentcolor inside color-mix() is not supported");
            rgba = parsed.Rgba;
            return true;
        }

        /// <summary>
        /// <c>light-dark(LIGHT, DARK)</c> (CSS Color 5 §4): the colour for the element's used colour scheme (<see cref="Dark"/>);
        /// both must be colours. A declaration holding one is kept as text and parsed again per element, as var() is.
        /// </summary>
        private bool LightDark(int function, int end, out CssValue value)
        {
            value = default;
            Split(function + 1, end - 1);
            var parts = new List<(int Start, int End)>(_components);
            if (parts.Count != 3 || _tokens[parts[1].Start].Kind != CssTokenKind.Comma)
                return Fail(function, "light-dark() takes two colours separated by a comma");
            (int Start, int End) chosen = Dark ? parts[2] : parts[0], other = Dark ? parts[0] : parts[2];
            return Color(other.Start, other.End, out _) && Color(chosen.Start, chosen.End, out value);
        }

        /// <summary>An rgb() channel, 0..255 or a percentage, as 0..1.</summary>
        private bool Channel(int token, out float value)
        {
            CssToken t = _tokens[token];
            value = t.Kind switch
            {
                CssTokenKind.Number => (float)(t.Number / 255),
                CssTokenKind.Percentage => (float)(t.Number / 100),
                _ => float.NaN,
            };
            return !float.IsNaN(value) || Fail(token, "a colour channel is a number or a percentage");
        }

        private bool Fraction(int token, out float value)
        {
            CssToken t = _tokens[token];
            value = t.Kind is CssTokenKind.Percentage or CssTokenKind.Number ? (float)(t.Number / 100) : float.NaN;
            return !float.IsNaN(value) || Fail(token, "saturation and lightness are percentages");
        }

        private bool Hue(int token, out float degrees)
        {
            if (IsMathFunction(token))
                return FoldedAngle(token, MathType.AngleOrNumber, out degrees);
            if (Angle(token, out degrees) || _tokens[token].Kind == CssTokenKind.Number)
            {
                if (_tokens[token].Kind == CssTokenKind.Number)
                    degrees = (float)_tokens[token].Number;
                return true;
            }
            return Fail(token, "a hue is a number or an angle");
        }

        /// <summary>An angle token (deg, rad, grad, turn; or 0) as degrees, without a diagnostic: false for any other token.</summary>
        private bool Angle(int token, out float degrees)
        {
            degrees = 0;
            CssToken t = _tokens[token];
            if (t.Kind == CssTokenKind.Number && t.Number == 0)
                return true;
            if (t.Kind != CssTokenKind.Dimension)
                return false;
            double factor = CssUnits.DegreesPer(t.Value(_syntax.Text));
            degrees = (float)(t.Number * factor);
            return !double.IsNaN(factor);
        }

        /// <summary>A math function's angle where only a folded one is kept (a hue, a gradient's direction).</summary>
        private bool FoldedAngle(int token, MathType type, out float degrees)
        {
            degrees = 0;
            if (!MathFunction(token, type, out CssValue value))
                return false;
            if (value.Kind == CssValueKind.Calc)
                return Fail(token, "an angle here cannot hold em, rem, vw or vh (Tech-Debt E9)");
            degrees = value.Number;
            return true;
        }

        /// <summary>CSS Color 4 §7.1's conversion.</summary>
        private static (float R, float G, float B) HslToRgb(float hue, float saturation, float lightness)
        {
            hue = ((hue % 360) + 360) % 360;
            saturation = Math.Clamp(saturation, 0, 1);
            lightness = Math.Clamp(lightness, 0, 1);
            float F(int n)
            {
                float k = (n + hue / 30) % 12;
                float a = saturation * Math.Min(lightness, 1 - lightness);
                return lightness - a * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1));
            }
            return (F(0), F(8), F(4));
        }

        // ---- linear-gradient() ----

        private bool Gradient(int function, int end, out CssValue value)
        {
            value = default;
            if (!_tokens[function].Is(CssTokenKind.Function, _syntax.Text, "linear-gradient"))
                return Fail(function, "an image is none, url() or linear-gradient()");
            Split(function + 1, end - 1);
            var arguments = new List<List<(int, int)>> { new List<(int, int)>() };
            foreach ((int start, int stop) in _components)
            {
                if (_tokens[start].Kind == CssTokenKind.Comma)
                    arguments.Add(new List<(int, int)>());
                else
                    arguments[^1].Add((start, stop));
            }
            float angle = 180;
            GradientCorner corner = GradientCorner.None;
            int first = 0;
            List<(int Start, int End)> direction = arguments[0];
            if (direction.Count == 1 && IsMathFunction(direction[0].Start))
            {
                if (!FoldedAngle(direction[0].Start, MathType.Angle, out angle))
                    return false;
                first = 1;
            }
            else if (direction.Count == 1 && Angle(direction[0].Start, out float degrees))
            {
                angle = degrees;
                first = 1;
            }
            else if (direction.Count >= 2 && Keyword(direction[0].Start) == CssKeywords.To)
            {
                if (!SideOrCorner(direction, out angle, out corner))
                    return false;
                first = 1;
            }
            var stops = new List<ColorStop>();
            for (int i = first; i < arguments.Count; i++)
            {
                List<(int Start, int End)> stop = arguments[i];
                if (stop.Count is < 1 or > 3)
                    return Fail(stop.Count > 0 ? stop[0].Start : function, "a colour stop is a colour and up to two positions");
                if (!Color(stop[0].Start, stop[0].End, out CssValue color))
                    return Fail(stop[0].Start, "colour hints are not supported; a colour stop starts with its colour");
                if (stop.Count == 1)
                    stops.Add(new ColorStop(color, default));
                for (int p = 1; p < stop.Count; p++)
                {
                    if (!LengthPercentage(stop[p].Start, negative: true, out CssValue position))
                        return false;
                    stops.Add(new ColorStop(color, position));
                }
            }
            if (stops.Count < 2)
                return Fail(function, "a gradient needs two colour stops");
            value = CssValue.Gradient(new LinearGradient(angle, corner, stops.ToArray()));
            return true;
        }

        private bool SideOrCorner(List<(int Start, int End)> direction, out float angle, out GradientCorner corner)
        {
            angle = 180;
            corner = GradientCorner.None;
            int horizontal = AtomTable.None, vertical = AtomTable.None;
            for (int i = 1; i < direction.Count; i++)
            {
                int atom = Keyword(direction[i].Start);
                if (atom is CssKeywords.Left or CssKeywords.Right && horizontal == AtomTable.None)
                    horizontal = atom;
                else if (atom is CssKeywords.Top or CssKeywords.Bottom && vertical == AtomTable.None)
                    vertical = atom;
                else
                    return Fail(direction[i].Start, "'to' takes a side or a corner");
            }
            if (direction.Count > 3)
                return Fail(direction[3].Start, "'to' takes a side or a corner");
            if (horizontal != AtomTable.None && vertical != AtomTable.None)
                corner = vertical == CssKeywords.Top ? (horizontal == CssKeywords.Left ? GradientCorner.TopLeft : GradientCorner.TopRight)
                                                     : (horizontal == CssKeywords.Left ? GradientCorner.BottomLeft : GradientCorner.BottomRight);
            else
                angle = vertical == CssKeywords.Top ? 0 : horizontal == CssKeywords.Right ? 90 : vertical == CssKeywords.Bottom ? 180 : 270;
            return true;
        }

        // ---- backgrounds (CSS Backgrounds 3 §3, Hosting-Model-Plan.md HM4) ----

        private static readonly int[] RepeatKeywords = [CssKeywords.Repeat, CssKeywords.NoRepeat, CssKeywords.Space, CssKeywords.Round];
        private static readonly int[] AttachmentKeywords = [CssKeywords.Scroll, CssKeywords.Fixed, CssKeywords.Local];
        private static readonly int[] BoxKeywords = [CssKeywords.BorderBox, CssKeywords.PaddingBox, CssKeywords.ContentBox];

        /// <summary>
        /// A background layer list: comma-separated items of <paramref name="grammar"/> as a list, positions one value an
        /// item, sizes and repeats two (x, then y); a single image is the image itself.
        /// </summary>
        private bool Layers(CssGrammar grammar, List<(int Start, int End)> components, out CssValue value)
        {
            value = default;
            components = new List<(int Start, int End)>(components);       // a function's arguments are split into _components
            var items = new List<CssValue>();
            for (int from = 0; from <= components.Count;)
            {
                int to = LayerEnd(components, from);
                if (to == from)
                    return Fail(components[Math.Min(from, components.Count - 1)].Start, "a layer is missing before or after ','");
                if (!Layer(grammar, components, from, to, items))
                    return false;
                from = to + 1;
            }
            value = grammar == CssGrammar.Image && items.Count == 1 ? items[0] : CssValue.List(new ValueList(items.ToArray()));
            return true;
        }

        /// <summary>Where the layer starting at component <paramref name="from"/> ends: the next comma, or the end.</summary>
        private int LayerEnd(List<(int Start, int End)> components, int from)
        {
            while (from < components.Count && _tokens[components[from].Start].Kind != CssTokenKind.Comma)
                from++;
            return from;
        }

        private bool Layer(CssGrammar grammar, List<(int Start, int End)> components, int from, int to, List<CssValue> items)
        {
            CssValue item;
            switch (grammar)
            {
                case CssGrammar.Image:
                    if (to - from != 1)
                        return Fail(components[from + 1].Start, "a layer has one image");
                    if (!BackgroundImage(components[from].Start, components[from].End, out item))
                        return false;
                    break;
                case CssGrammar.PositionXList or CssGrammar.PositionYList:
                    if (!AxisPosition(components, from, to, grammar == CssGrammar.PositionXList, out item))
                        return false;
                    break;
                case CssGrammar.SizeList:
                    return BackgroundSize(components, from, to, items);
                case CssGrammar.RepeatList:
                    return Repeat(components, from, to, items);
                default:
                    if (to - from != 1)
                        return Fail(components[from + 1].Start, "a layer takes one keyword here");
                    if (!KeywordOf(components[from].Start, grammar == CssGrammar.AttachmentList ? AttachmentKeywords : BoxKeywords, out item))
                        return false;
                    break;
            }
            items.Add(item);
            return true;
        }

        /// <summary>A background image: none, <c>url()</c> or <c>linear-gradient()</c>.</summary>
        private bool BackgroundImage(int start, int end, out CssValue value)
        {
            if (KeywordOr(start, CssKeywords.None, out value))
                return true;
            if (Url(start, end) is { } url)
            {
                value = CssValue.Image(new CssUrl(url, Location));
                return true;
            }
            return Gradient(start, end, out value);
        }

        /// <summary>An SVG paint's server (SVG 2 §13.2): a <c>url()</c> of a gradient or pattern, kept with the sheet's location.</summary>
        private bool SvgPaintServer(int start, int end, out CssValue value)
        {
            value = default;
            if (Url(start, end) is not { } url)
                return false;
            value = CssValue.Image(new CssUrl(url, Location));
            return true;
        }

        /// <summary>A <c>url()</c> token, or <c>url("…")</c> as a function with one string; null for anything else.</summary>
        private string Url(int start, int end)
        {
            if (_tokens[start].Kind == CssTokenKind.Url)
                return _syntax.Value(start).ToString();
            if (!_tokens[start].Is(CssTokenKind.Function, _syntax.Text, "url") || _tokens[end - 1].Kind != CssTokenKind.RightParenthesis)
                return null;
            int argument = start + 1, close = end - 1;
            SkipSpaces(ref argument, close);
            int after = argument + 1;
            SkipSpaces(ref after, close);
            return argument < close && _tokens[argument].Kind == CssTokenKind.String && after == close ? _syntax.Value(argument).ToString() : null;
        }

        /// <summary>
        /// One layer's position on one axis (background-position-x or -y, CSS Backgrounds 4 §2.3): center, an edge, a length
        /// or percentage, or an edge and an offset from it; as a length, a percentage, a sum of both (right 10px is
        /// calc(100% - 10px)) or an expression.
        /// </summary>
        private bool AxisPosition(List<(int Start, int End)> components, int from, int to, bool x, out CssValue value)
        {
            value = default;
            int start = components[from].Start, keyword = Keyword(start);
            int near = x ? CssKeywords.Left : CssKeywords.Top, far = x ? CssKeywords.Right : CssKeywords.Bottom;
            string expected = x ? "a position is center, left or right, an offset, or left or right and an offset"
                                : "a position is center, top or bottom, an offset, or top or bottom and an offset";
            if (to - from > 2)
                return Fail(components[from + 2].Start, expected);
            if (keyword == CssKeywords.Center && to - from == 1)
            {
                value = CssValue.Percentage(50);
                return true;
            }
            if (keyword != near && keyword != far)
                return to - from == 1 && _tokens[start].Kind != CssTokenKind.Ident ? LengthPercentage(start, negative: true, out value) : Fail(start, expected);
            if (to - from == 1)
            {
                value = CssValue.Percentage(keyword == near ? 0 : 100);
                return true;
            }
            if (_tokens[components[from + 1].Start].Kind == CssTokenKind.Ident || !LengthPercentage(components[from + 1].Start, negative: true, out CssValue offset))
                return Fail(components[from + 1].Start, expected);
            value = FromEdge(keyword == far, offset);
            return true;
        }

        /// <summary>An offset from the near edge as it is; from the far edge, 100% less it.</summary>
        private CssValue FromEdge(bool far, CssValue offset)
        {
            if (!far)
                return offset;
            switch (offset.Kind)
            {
                case CssValueKind.Percentage:
                    return CssValue.Percentage(100 - offset.Number);
                case CssValueKind.Sum:
                    return CssValue.Sum(-offset.Number, 100 - offset.Percent);
                case CssValueKind.Length when offset.Unit == CssUnit.Px:
                    return CssValue.Sum(-offset.Number, 100);
            }
            // A relative length or an expression: 100% less it once computed. A template's hole cannot be wrapped.
            if (offset.Kind == CssValueKind.Calc && _slots != null)
                _holeRefused = true;
            CalcNode subtrahend = offset.Kind == CssValueKind.Calc ? (CalcNode)offset.Data : new CalcNode(CalcOp.Value, offset, null);
            return CssValue.Expression(new CalcNode(CalcOp.Subtract, default, [new CalcNode(CalcOp.Value, CssValue.Percentage(100), null), subtrahend]));
        }

        /// <summary>
        /// A layer's <c>&lt;bg-position&gt;</c> (CSS Backgrounds 3 §3.6) as x and y: one or two values as transform-origin
        /// takes them, or three or four as edges with offsets (<c>right 10px top</c>, <c>left 4px bottom 20%</c>).
        /// </summary>
        private bool LayerPosition(List<(int Start, int End)> components, int from, int to, out CssValue x, out CssValue y)
        {
            (x, y) = (default, default);
            int count = to - from;
            if (count is 1 or 2)
            {
                if (!Position(components[from].Start, out CssValue first, out PositionAxis firstAxis))
                    return false;
                if (count == 1)
                {
                    (x, y) = firstAxis == PositionAxis.Y ? (CssValue.Percentage(50), first) : (first, CssValue.Percentage(50));
                    return true;
                }
                int token = components[from + 1].Start;
                if (!Position(token, out CssValue second, out PositionAxis secondAxis))
                    return false;
                bool swapped = firstAxis == PositionAxis.Y || secondAxis == PositionAxis.X;
                bool valid = swapped ? (firstAxis is PositionAxis.Y or PositionAxis.Either) && (secondAxis is PositionAxis.X or PositionAxis.Either)
                                     : firstAxis != PositionAxis.Y && secondAxis != PositionAxis.X;
                if (!valid)
                    return Fail(token, "two positions are x then y, or keywords of both axes in either order");
                (x, y) = swapped ? (second, first) : (first, second);
                return true;
            }
            if (count is not (3 or 4))
                return Fail(components[from + Math.Min(count - 1, 4)].Start, "a position has one to four values");
            const string Edges = "three or four values are edges, each but center with an offset after it (right 10px top)";
            for (int c = from; c < to;)
            {
                int keyword = Keyword(components[c].Start);
                bool horizontal = keyword is CssKeywords.Left or CssKeywords.Right, vertical = keyword is CssKeywords.Top or CssKeywords.Bottom;
                if (!horizontal && !vertical && keyword != CssKeywords.Center)
                    return Fail(components[c].Start, Edges);
                CssValue value = CssValue.Percentage(keyword is CssKeywords.Left or CssKeywords.Top ? 0 : keyword == CssKeywords.Center ? 50 : 100);
                if (++c < to && _tokens[components[c].Start].Kind != CssTokenKind.Ident)
                {
                    if (keyword == CssKeywords.Center || !LengthPercentage(components[c].Start, negative: true, out CssValue offset))
                        return Fail(components[c].Start, Edges);
                    value = FromEdge(keyword is CssKeywords.Right or CssKeywords.Bottom, offset);
                    c++;
                }
                // center takes whichever axis the other edge leaves.
                bool toX = horizontal || (keyword == CssKeywords.Center && x.Kind == CssValueKind.None && !(c < to && Keyword(components[c].Start) is CssKeywords.Left or CssKeywords.Right));
                if (toX ? x.Kind != CssValueKind.None : y.Kind != CssValueKind.None)
                    return Fail(components[c - 1].Start, Edges);
                if (toX)
                    x = value;
                else
                    y = value;
            }
            return x.Kind != CssValueKind.None && y.Kind != CssValueKind.None || Fail(components[from].Start, Edges);
        }

        /// <summary>A layer's size: cover, contain, or one or two of auto and non-negative lengths and percentages, as two items (height auto when one is given).</summary>
        private bool BackgroundSize(List<(int Start, int End)> components, int from, int to, List<CssValue> items)
        {
            int keyword = Keyword(components[from].Start);
            if (keyword is CssKeywords.Cover or CssKeywords.Contain)
            {
                if (to - from != 1)
                    return Fail(components[from + 1].Start, "cover and contain stand alone");
                items.Add(CssValue.FromKeyword(keyword));
                items.Add(CssValue.FromKeyword(CssKeywords.Auto));
                return true;
            }
            if (to - from > 2)
                return Fail(components[from + 2].Start, "a size is cover, contain, or a width and a height");
            for (int c = from; c < to; c++)
            {
                if (!KeywordOr(components[c].Start, CssKeywords.Auto, out CssValue size) && !LengthPercentage(components[c].Start, negative: false, out size))
                    return false;
                items.Add(size);
            }
            if (to - from == 1)
                items.Add(CssValue.FromKeyword(CssKeywords.Auto));
            return true;
        }

        /// <summary>A layer's repeat as two items, x then y: repeat-x, repeat-y, or one or two of repeat, space, round and no-repeat.</summary>
        private bool Repeat(List<(int Start, int End)> components, int from, int to, List<CssValue> items)
        {
            int keyword = Keyword(components[from].Start);
            if (keyword is CssKeywords.RepeatX or CssKeywords.RepeatY)
            {
                if (to - from != 1)
                    return Fail(components[from + 1].Start, "repeat-x and repeat-y stand alone");
                items.Add(CssValue.FromKeyword(keyword == CssKeywords.RepeatX ? CssKeywords.Repeat : CssKeywords.NoRepeat));
                items.Add(CssValue.FromKeyword(keyword == CssKeywords.RepeatX ? CssKeywords.NoRepeat : CssKeywords.Repeat));
                return true;
            }
            if (to - from > 2)
                return Fail(components[from + 2].Start, "a repeat is one or two keywords");
            for (int c = from; c < to; c++)
            {
                if (!KeywordOf(components[c].Start, RepeatKeywords, out CssValue repeat))
                    return false;
                items.Add(repeat);
            }
            if (to - from == 1)
                items.Add(items[^1]);
            return true;
        }

        /// <summary>background-position: comma-separated positions of one to four values, into the x and y lists.</summary>
        private bool BackgroundPositions(List<(int Start, int End)> components, CssValue[] values)
        {
            components = new List<(int Start, int End)>(components);
            var xs = new List<CssValue>();
            var ys = new List<CssValue>();
            for (int from = 0; from <= components.Count;)
            {
                int to = LayerEnd(components, from);
                if (to == from)
                    return Fail(components[Math.Min(from, components.Count - 1)].Start, "a position is missing before or after ','");
                if (!LayerPosition(components, from, to, out CssValue x, out CssValue y))
                    return false;
                xs.Add(x);
                ys.Add(y);
                from = to + 1;
            }
            values[0] = CssValue.List(new ValueList(xs.ToArray()));
            values[1] = CssValue.List(new ValueList(ys.ToArray()));
            return true;
        }

        /// <summary>
        /// background (CSS Backgrounds 3 §3.10): comma-separated layers, each an image, a position with an optional '/' and
        /// size, a repeat, an attachment and one or two boxes (origin, then clip; one is both) in any order, the last layer
        /// also a colour; what a layer leaves out is initial. Values go to the longhands in properties.txt's order.
        /// </summary>
        private bool Background(List<(int Start, int End)> components, CssValue[] values)
        {
            components = new List<(int Start, int End)>(components);       // a function's arguments are split into _components
            var lists = new List<CssValue>[8];
            for (int i = 0; i < lists.Length; i++)
                lists[i] = new List<CssValue>();
            const int Image = 0, X = 1, Y = 2, Size = 3, Repeats = 4, Attachment = 5, Origin = 6, Clip = 7;
            CssValue color = default;
            for (int from = 0; from <= components.Count;)
            {
                int to = LayerEnd(components, from);
                if (to == from)
                    return Fail(components[Math.Min(from, components.Count - 1)].Start, "a layer is missing before or after ','");
                bool last = to == components.Count;
                CssValue image = default, x = default, y = default, attachment = default, origin = default, clip = default;
                int sizes = lists[Size].Count, repeats = lists[Repeats].Count;
                for (int c = from; c < to;)
                {
                    (int start, int end) = components[c];
                    int keyword = Keyword(start);
                    if (image.Kind == CssValueKind.None && (keyword == CssKeywords.None || IsImage(start)))
                    {
                        if (!BackgroundImage(start, end, out image))
                            return false;
                        c++;
                    }
                    else if (x.Kind == CssValueKind.None && IsPositionPart(start))
                    {
                        int run = c;
                        while (run < to && run - c < 4 && IsPositionPart(components[run].Start))
                            run++;
                        if (!LayerPosition(components, c, run, out x, out y))
                            return false;
                        c = run;
                        if (c < to && _tokens[components[c].Start].Kind == CssTokenKind.Delim && _tokens[components[c].Start].Delim == '/')
                        {
                            int size = c + 1;
                            while (size < to && size - c <= 2 && IsSizePart(components[size].Start))
                                size++;
                            if (size == c + 1)
                                return Fail(components[c].Start, "'/' is followed by a size");
                            if (!BackgroundSize(components, c + 1, size, lists[Size]))
                                return false;
                            c = size;
                        }
                    }
                    else if (lists[Repeats].Count == repeats && (Array.IndexOf(RepeatKeywords, keyword) >= 0 || keyword is CssKeywords.RepeatX or CssKeywords.RepeatY))
                    {
                        int run = c + 1;
                        if (keyword is not (CssKeywords.RepeatX or CssKeywords.RepeatY) && run < to && Array.IndexOf(RepeatKeywords, Keyword(components[run].Start)) >= 0)
                            run++;
                        if (!Repeat(components, c, run, lists[Repeats]))
                            return false;
                        c = run;
                    }
                    else if (attachment.Kind == CssValueKind.None && Array.IndexOf(AttachmentKeywords, keyword) >= 0)
                    {
                        attachment = CssValue.FromKeyword(keyword);
                        c++;
                    }
                    else if (Array.IndexOf(BoxKeywords, keyword) >= 0 && clip.Kind == CssValueKind.None)
                    {
                        if (origin.Kind == CssValueKind.None)
                            origin = CssValue.FromKeyword(keyword);
                        else
                            clip = CssValue.FromKeyword(keyword);
                        c++;
                    }
                    else if (last && color.Kind == CssValueKind.None && Color(start, end, out color))
                        c++;
                    else
                        return Fail(start, $"'{Text(start, end)}' is not part of a background layer, or is given twice (a colour only in the last layer)");
                }
                lists[Image].Add(image.Kind != CssValueKind.None ? image : CssValue.FromKeyword(CssKeywords.None));
                lists[X].Add(x.Kind != CssValueKind.None ? x : CssValue.Percentage(0));
                lists[Y].Add(y.Kind != CssValueKind.None ? y : CssValue.Percentage(0));
                if (lists[Size].Count == sizes)
                {
                    lists[Size].Add(CssValue.FromKeyword(CssKeywords.Auto));
                    lists[Size].Add(CssValue.FromKeyword(CssKeywords.Auto));
                }
                if (lists[Repeats].Count == repeats)
                {
                    lists[Repeats].Add(CssValue.FromKeyword(CssKeywords.Repeat));
                    lists[Repeats].Add(CssValue.FromKeyword(CssKeywords.Repeat));
                }
                lists[Attachment].Add(attachment.Kind != CssValueKind.None ? attachment : CssValue.FromKeyword(CssKeywords.Scroll));
                lists[Origin].Add(origin.Kind != CssValueKind.None ? origin : CssValue.FromKeyword(CssKeywords.PaddingBox));
                lists[Clip].Add(clip.Kind != CssValueKind.None ? clip : origin.Kind != CssValueKind.None ? origin : CssValue.FromKeyword(CssKeywords.BorderBox));
                from = to + 1;
            }
            values[0] = color;
            values[1] = lists[Image].Count == 1 ? lists[Image][0] : CssValue.List(new ValueList(lists[Image].ToArray()));
            for (int i = 1; i < lists.Length; i++)
                values[i + 1] = CssValue.List(new ValueList(lists[i].ToArray()));
            return true;
        }

        /// <summary>
        /// mask (CSS Masking 1 §6.13) as far as an icon's mask needs it: background's layer syntax without a colour or an
        /// attachment, into image, position, size and repeat; mask-mode, mask-composite and two boxes are not read (Tech-Debt E32).
        /// </summary>
        private bool Mask(List<(int Start, int End)> components, CssValue[] values)
        {
            var background = new CssValue[9];
            if (!Background(components, background))
                return false;
            if (background[0].Kind != CssValueKind.None)
                return Fail(components[^1].Start, "a mask has no colour");
            Array.Copy(background, 1, values, 0, 5);
            return true;
        }

        private bool IsImage(int token)
            => _tokens[token].Kind == CssTokenKind.Url || _tokens[token].Is(CssTokenKind.Function, _syntax.Text, "url")
               || _tokens[token].Is(CssTokenKind.Function, _syntax.Text, "linear-gradient");

        private bool IsPositionPart(int token)
            => Keyword(token) is CssKeywords.Left or CssKeywords.Right or CssKeywords.Top or CssKeywords.Bottom or CssKeywords.Center
               || _tokens[token].Kind is CssTokenKind.Number or CssTokenKind.Dimension or CssTokenKind.Percentage || IsMathFunction(token);

        private bool IsSizePart(int token)
            => Keyword(token) is CssKeywords.Auto or CssKeywords.Cover or CssKeywords.Contain
               || _tokens[token].Kind is CssTokenKind.Number or CssTokenKind.Dimension or CssTokenKind.Percentage || IsMathFunction(token);

        // ---- shorthands ----

        private bool One(CssProperty property, (int Start, int End) component, out CssValue value)
        {
            var single = new List<(int, int)> { component };
            return ParseGrammar(property, single, out value);
        }

        private bool Box4(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values)
        {
            if (components.Count is < 1 or > 4)
                return Fail(components.Count > 4 ? components[4].Start : 0, "one to four values");
            int[] map = components.Count switch { 1 => [0, 0, 0, 0], 2 => [0, 1, 0, 1], 3 => [0, 1, 2, 1], _ => [0, 1, 2, 3] };
            for (int side = 0; side < 4; side++)
            {
                if (!One(longhands[side], components[map[side]], out values[side]))
                    return false;
            }
            return true;
        }

        private bool Pair(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values)
        {
            if (components.Count is < 1 or > 2)
                return Fail(components.Count > 2 ? components[2].Start : 0, "one or two values");
            return One(longhands[0], components[0], out values[0]) && One(longhands[1], components[^1], out values[1]);
        }

        /// <summary>Each component goes to the first of the first <paramref name="count"/> longhands, not yet given one, whose grammar takes it.</summary>
        private bool AnyOrder(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values, int count)
        {
            foreach ((int Start, int End) component in components)
            {
                bool placed = false;
                for (int i = 0; i < count && !placed; i++)
                {
                    if (values[i].Kind == CssValueKind.None && One(longhands[i], component, out CssValue value))
                    {
                        values[i] = value;
                        placed = true;
                    }
                }
                if (!placed && !MoreDecorationLines(longhands, component, values, count))
                    return Fail(component.Start, $"'{Text(component.Start, component.End)}' fits none of the shorthand's properties, or one given twice");
            }
            return true;
        }

        /// <summary>border: width, style and colour in any order, the same on all four sides.</summary>
        private bool Border(ReadOnlySpan<CssProperty> longhands, List<(int Start, int End)> components, CssValue[] values)
        {
            if (!AnyOrder(longhands, components, values, 3))
                return false;
            for (int i = 3; i < values.Length; i++)
                values[i] = values[i % 3];
            return true;
        }

        /// <summary>
        /// flex: none, auto, or grow and shrink, together, and a basis before or after them, in their CSS Flexbox §7.2 forms;
        /// a lone number sets basis 0.
        /// </summary>
        private bool Flex(List<(int Start, int End)> components, CssValue[] values)
        {
            if (components.Count == 1)
            {
                int atom = Keyword(components[0].Start);
                if (atom is CssKeywords.None or CssKeywords.Auto)
                {
                    float grow = atom == CssKeywords.Auto ? 1 : 0;
                    values[0] = CssValue.FromNumber(grow);
                    values[1] = CssValue.FromNumber(grow);
                    values[2] = CssValue.FromKeyword(CssKeywords.Auto);
                    return true;
                }
            }
            var numbers = new List<float>();
            CssValue basis = default;
            int lastNumber = -2;
            for (int c = 0; c < components.Count; c++)
            {
                int start = components[c].Start;
                CssToken t = _tokens[start];
                if (t.Kind == CssTokenKind.Number && (numbers.Count == 0 || (numbers.Count == 1 && lastNumber == c - 1)))
                {
                    lastNumber = c;
                    if (t.Number < 0)
                        return Fail(start, "flex factors cannot be negative");
                    numbers.Add((float)t.Number);
                }
                else if (basis.Kind == CssValueKind.None && One(CssProperty.FlexBasis, (start, start + 1), out CssValue b))
                    basis = b;
                else
                    return Fail(start, "flex is none, auto, or a grow factor, a shrink factor and a basis");
            }
            values[0] = CssValue.FromNumber(numbers.Count > 0 ? numbers[0] : 1);
            values[1] = CssValue.FromNumber(numbers.Count > 1 ? numbers[1] : 1);
            values[2] = basis.Kind != CssValueKind.None ? basis : numbers.Count > 0 ? CssValue.Length(0, CssUnit.Px) : CssValue.FromKeyword(CssKeywords.Auto);
            return true;
        }

        /// <summary>font: [style || weight]? size [/ line-height]? family (CSS Fonts §2.8, without variants, stretch and system fonts).</summary>
        private bool Font(List<(int Start, int End)> components, CssValue[] values)
        {
            int i = 0;
            for (; i < components.Count; i++)
            {
                int token = components[i].Start;
                int atom = Keyword(token);
                if (atom == CssKeywords.Normal)
                    continue;
                if (values[0].Kind == CssValueKind.None && atom is CssKeywords.Italic or CssKeywords.Oblique)
                    values[0] = CssValue.FromKeyword(atom);
                else if (values[1].Kind == CssValueKind.None && (atom is CssKeywords.Bold or CssKeywords.Bolder or CssKeywords.Lighter
                                                                  || (_tokens[token].Kind == CssTokenKind.Number && _tokens[token].Number is >= 1 and <= 1000)))
                    FontWeight(token, out values[1]);
                else
                    break;
            }
            if (i >= components.Count || !One(CssProperty.FontSize, components[i], out values[2]))
                return Fail(i < components.Count ? components[i].Start : components[^1].Start, "font needs a size and a family");
            i++;
            if (i < components.Count && _tokens[components[i].Start].Kind == CssTokenKind.Delim && _tokens[components[i].Start].Delim == '/')
            {
                if (i + 1 >= components.Count || !One(CssProperty.LineHeight, components[i + 1], out values[3]))
                    return Fail(components[i].Start, "'/' must be followed by a line height");
                i += 2;
            }
            if (i >= components.Count)
                return Fail(components[^1].Start, "font needs a family after its size");
            return FontFamilies(components, i, components.Count, out values[4]);
        }
    }
}
