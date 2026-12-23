using System;
using System.Collections.Generic;
using BlazorNative.Dom;

namespace BlazorNative.Css
{
    /// <summary>
    /// Selectors Level 4's grammar as far as the engine's subset goes (Design.md §3.4): type, universal, id, class and
    /// attribute selectors, the structural pseudo-classes with <c>:nth-*()</c>, the state pseudo-classes (:hover, :active,
    /// :focus, :focus-visible, :focus-within; Interaction-Plan.md U3.1), <c>:not()</c>, <c>:is()</c> and <c>:where()</c>, and
    /// the four combinators. Anything else makes the whole list invalid, as CSS requires, with a warning saying what and
    /// where; only <c>:is()</c> and <c>:where()</c> forgive, dropping the arguments they cannot read.
    /// </summary>
    public sealed class SelectorParser
    {

        private readonly CssSyntax _syntax;
        private readonly CssTokens _tokens;
        private readonly AtomTable _atoms;
        private readonly Diagnostics _diagnostics;
        private int _end;
        private int _i;
        private PseudoElement _pseudoElement;
        private Selector[] _slotted;
        private string _part;

        private SelectorParser(CssSyntax syntax, AtomTable atoms, Diagnostics diagnostics)
        {
            _syntax = syntax;
            _tokens = syntax.Tokens;
            _atoms = atoms;
            _diagnostics = diagnostics;
        }

        /// <summary>The selector list of tokens <paramref name="start"/> to <paramref name="end"/>; null, with a warning, when it is invalid.</summary>
        public static Selector[] Parse(CssSyntax syntax, int start, int end, AtomTable atoms, Diagnostics diagnostics)
        {
            var parser = new SelectorParser(syntax, atoms, diagnostics);
            var selectors = new List<Selector>();
            int from = start;
            for (int i = start; i <= end; i++)
            {
                if (i == end || syntax.Tokens[i].Kind == CssTokenKind.Comma)
                {
                    Selector selector = parser.ParseComplex(from, i);
                    if (selector == null)
                        return null;
                    selectors.Add(selector);
                    from = i + 1;
                }
                else
                    i = syntax.SkipComponentValue(i, end) - 1;
            }
            return selectors.ToArray();
        }

        private bool Fail(int token, string message)
        {
            _diagnostics.Warn(_syntax.Locate(Math.Min(token, _tokens.Length - 1)), message + "; the rule is dropped");
            return false;
        }

        private bool At(CssTokenKind kind) => _i < _end && _tokens[_i].Kind == kind;

        private bool AtDelim(char delim) => _i < _end && _tokens[_i].Kind == CssTokenKind.Delim && _tokens[_i].Delim == delim;

        private void SkipWhitespace()
        {
            while (At(CssTokenKind.Whitespace))
                _i++;
        }

        private Selector ParseComplex(int start, int end)
        {
            _i = start;
            _end = end;
            _pseudoElement = PseudoElement.None;
            (_slotted, _part) = (null, null);
            SkipWhitespace();
            var compounds = new List<List<SimpleSelector>>();
            var combinators = new List<Combinator>();         // left to right
            while (true)
            {
                int compoundStart = _i;
                var compound = new List<SimpleSelector>();
                if (!ParseCompound(compound))
                    return null;
                if (_i == compoundStart)
                {
                    Fail(_i, _i < _end ? "a selector was expected here" : "a selector is missing");
                    return null;
                }
                compounds.Add(compound);
                if (_pseudoElement != PseudoElement.None)
                {
                    SkipWhitespace();
                    if (_i < _end)
                    {
                        Fail(_i, "nothing may follow a pseudo-element");
                        return null;
                    }
                    break;
                }
                bool spaced = At(CssTokenKind.Whitespace);
                SkipWhitespace();
                if (_i >= _end)
                    break;
                if (AtDelim('>') || AtDelim('+') || AtDelim('~'))
                {
                    int combinator = _i;
                    char c = _tokens[_i].Delim;
                    combinators.Add(c == '>' ? Combinator.Child : c == '+' ? Combinator.NextSibling : Combinator.SubsequentSibling);
                    _i++;
                    SkipWhitespace();
                    if (_i >= _end)
                    {
                        Fail(combinator, "a combinator with no selector after it");
                        return null;
                    }
                }
                else if (spaced)
                    combinators.Add(Combinator.Descendant);
                else
                {
                    Fail(_i, "this is not part of a selector");
                    return null;
                }
            }
            return Compile(compounds, combinators, _pseudoElement, _slotted, _part);
        }

        private static Selector Compile(List<List<SimpleSelector>> compounds, List<Combinator> leftToRight, PseudoElement pseudoElement, Selector[] slotted = null, string part = null)
        {
            // Sized before they are filled (Memory-Plan.md ME9): growing lists and copying them out made two or three arrays a selector.
            int count = compounds.Count, total = 0;
            foreach (List<SimpleSelector> compound in compounds)
                total += compound.Count;
            var simples = new SimpleSelector[total];
            int filled = 0;
            var starts = new int[count + 1];
            Combinator[] combinators = count == 1 ? [] : new Combinator[count - 1];
            Span<int> ancestorBuffer = stackalloc int[16];
            var ancestors = new AtomBuffer(ancestorBuffer);
            for (int c = 0; c < count; c++)
            {
                starts[c] = filled;
                List<SimpleSelector> compound = compounds[count - 1 - c];
                compound.CopyTo(simples, filled);
                filled += compound.Count;
                if (c > 0)
                {
                    combinators[c - 1] = leftToRight[count - 1 - c];
                    // Left of a child or descendant combinator stands an ancestor of the subject (siblings share their parent).
                    if (combinators[c - 1] is Combinator.Child or Combinator.Descendant)
                    {
                        foreach (SimpleSelector simple in compound)
                        {
                            if (simple.Kind is SimpleSelectorKind.Type or SimpleSelectorKind.Id or SimpleSelectorKind.Class && !ancestors.Contains(simple.Atom))
                                ancestors.Add(simple.Atom);
                        }
                    }
                }
            }
            starts[count] = filled;
            if (count == 1 && filled < SingleCompoundStarts.Length)
                starts = SingleCompoundStarts[filled];
            return new Selector(simples, starts, combinators, ancestors.ToArray(), pseudoElement, slotted, part);
        }

        /// <summary>The ancestor atoms a selector gathers, on the stack until there are more than its buffer holds.</summary>
        private ref struct AtomBuffer(Span<int> buffer)
        {
            private Span<int> _items = buffer;
            private int _count;

            public readonly bool Contains(int atom) => _items[.._count].Contains(atom);

            public void Add(int atom)
            {
                if (_count == _items.Length)
                {
                    var grown = new int[2 * _items.Length];
                    _items.CopyTo(grown);
                    _items = grown;
                }
                _items[_count++] = atom;
            }

            public readonly int[] ToArray() => _count == 0 ? [] : _items[.._count].ToArray();
        }

        /// <summary>
        /// A selector of one compound's starts, [0, n], shared by every such selector of n simples (Memory-Plan.md ME8: most of a
        /// sheet's selectors are one compound); never written.
        /// </summary>
        private static readonly int[][] SingleCompoundStarts = Starts(16);

        private static int[][] Starts(int count)
        {
            var starts = new int[count][];
            for (int n = 0; n < count; n++)
                starts[n] = [0, n];
            return starts;
        }

        /// <summary>A compound: an optional type or '*', then ids, classes, attributes and pseudo-classes with nothing between them.</summary>
        private bool ParseCompound(List<SimpleSelector> compound)
        {
            if (At(CssTokenKind.Ident))
            {
                compound.Add(new SimpleSelector(SimpleSelectorKind.Type, InternLower(_syntax.Value(_i))));
                _i++;
            }
            else if (AtDelim('*'))
                _i++;
            if (AtDelim('|'))
                return Fail(_i, "namespaces in selectors are not supported");
            while (_i < _end)
            {
                CssToken token = _tokens[_i];
                if (token.Kind == CssTokenKind.Hash)
                {
                    if (!token.IsIdentifierHash)
                        return Fail(_i, $"'#{token.Value(_syntax.Text)}' is not a valid id selector");
                    compound.Add(new SimpleSelector(SimpleSelectorKind.Id, _atoms.Intern(token.Value(_syntax.Text))));
                    _i++;
                }
                else if (token.Kind == CssTokenKind.Delim && token.Delim == '.')
                {
                    _i++;
                    if (!At(CssTokenKind.Ident))
                        return Fail(_i - 1, "'.' must be followed by a class name");
                    compound.Add(new SimpleSelector(SimpleSelectorKind.Class, _atoms.Intern(_syntax.Value(_i))));
                    _i++;
                }
                else if (token.Kind == CssTokenKind.LeftSquare)
                {
                    if (!ParseAttribute(compound))
                        return false;
                }
                else if (token.Kind == CssTokenKind.Colon)
                {
                    if (!ParsePseudoClass(compound))
                        return false;
                    if (_pseudoElement != PseudoElement.None)
                        break;
                }
                else
                    break;
            }
            return true;
        }

        private bool ParseAttribute(List<SimpleSelector> compound)
        {
            int open = _i;
            int close = _syntax.SkipComponentValue(_i, _end) - 1;
            if (_tokens[close].Kind != CssTokenKind.RightSquare)
                return Fail(open, "'[' is not closed");
            int outerEnd = _end;
            _end = close;
            _i = open + 1;
            SkipWhitespace();
            if (!At(CssTokenKind.Ident))
                return Fail(_i, "an attribute selector needs an attribute name");
            int name = InternLower(_syntax.Value(_i));
            _i++;
            SkipWhitespace();
            SimpleSelector simple = new SimpleSelector(SimpleSelectorKind.AttributeExists, name);
            if (_i < _end)
            {
                SimpleSelectorKind kind;
                if (AtDelim('='))
                {
                    kind = SimpleSelectorKind.AttributeEquals;
                    _i++;
                }
                else if (_i + 1 < _end && _tokens[_i].Kind == CssTokenKind.Delim && _tokens[_i + 1].Kind == CssTokenKind.Delim && _tokens[_i + 1].Delim == '='
                         && _tokens[_i].Delim is '~' or '|' or '^' or '$' or '*')
                {
                    kind = _tokens[_i].Delim switch
                    {
                        '~' => SimpleSelectorKind.AttributeIncludes,
                        '|' => SimpleSelectorKind.AttributeDashMatch,
                        '^' => SimpleSelectorKind.AttributePrefix,
                        '$' => SimpleSelectorKind.AttributeSuffix,
                        _ => SimpleSelectorKind.AttributeSubstring,
                    };
                    _i += 2;
                }
                else
                    return Fail(_i, "an attribute selector's operator must be =, ~=, |=, ^=, $= or *=");
                SkipWhitespace();
                if (!At(CssTokenKind.Ident) && !At(CssTokenKind.String))
                    return Fail(_i, "an attribute selector's value must be a name or a string");
                string value = _syntax.Value(_i).ToString();
                _i++;
                SkipWhitespace();
                bool ignoreCase = false;
                if (At(CssTokenKind.Ident))
                {
                    ReadOnlySpan<char> flag = _syntax.Value(_i);
                    if (flag.Equals("i", StringComparison.OrdinalIgnoreCase))
                        ignoreCase = true;
                    else if (!flag.Equals("s", StringComparison.OrdinalIgnoreCase))
                        return Fail(_i, "an attribute selector's flag must be i or s");
                    _i++;
                    SkipWhitespace();
                }
                if (_i < _end)
                    return Fail(_i, "unexpected tokens in an attribute selector");
                simple = new SimpleSelector(kind, name, value, ignoreCase);
            }
            compound.Add(simple);
            _end = outerEnd;
            _i = close + 1;
            return true;
        }

        private bool ParsePseudoClass(List<SimpleSelector> compound)
        {
            int colon = _i++;
            if (At(CssTokenKind.Colon))
            {
                _i++;
                if (At(CssTokenKind.Function) && _syntax.Value(_i).ToString().ToLowerInvariant() is "slotted" or "part")
                    return ParseShadowPseudoElement(colon);
                if (!At(CssTokenKind.Ident) || PseudoElementNamed(_syntax.Value(_i)) is not { } element)
                    return Fail(colon, $"'::{(At(CssTokenKind.Ident) || At(CssTokenKind.Function) ? _syntax.Value(_i).ToString() : "")}' is not a pseudo-element the engine supports (::before, ::after)");
                _pseudoElement = element;
                _i++;
                return true;
            }
            if (At(CssTokenKind.Ident) && PseudoElementNamed(_syntax.Value(_i)) is { } legacy)
            {
                _pseudoElement = legacy;                          // CSS 2's single-colon spelling
                _i++;
                return true;
            }
            if (At(CssTokenKind.Function))
                return ParseFunctional(compound);
            if (!At(CssTokenKind.Ident))
                return Fail(colon, "':' must be followed by a pseudo-class name");
            string name = _syntax.Value(_i).ToString().ToLowerInvariant();
            SimpleSelectorKind? kind = name switch
            {
                "root" => SimpleSelectorKind.Root,
                "scope" => SimpleSelectorKind.Scope,
                "first-child" => SimpleSelectorKind.FirstChild,
                "last-child" => SimpleSelectorKind.LastChild,
                "only-child" => SimpleSelectorKind.OnlyChild,
                "first-of-type" => SimpleSelectorKind.FirstOfType,
                "last-of-type" => SimpleSelectorKind.LastOfType,
                "empty" => SimpleSelectorKind.Empty,
                "any-link" or "link" => SimpleSelectorKind.AnyLink,
                "visited" => SimpleSelectorKind.Never,
                "disabled" => SimpleSelectorKind.Disabled,
                "enabled" => SimpleSelectorKind.Enabled,
                "host" => SimpleSelectorKind.Host,
                "defined" => SimpleSelectorKind.Defined,
                _ => null,
            };
            ElementState state = name switch
            {
                "hover" => ElementState.Hover,
                "active" => ElementState.Active,
                "focus" => ElementState.Focus,
                "focus-visible" => ElementState.FocusVisible,
                "focus-within" => ElementState.FocusWithin,
                "target" => ElementState.Target,
                "checked" => ElementState.Checked,
                _ => ElementState.None,
            };
            if (state != ElementState.None)
            {
                compound.Add(new SimpleSelector(SimpleSelectorKind.State, (int)state));
                _i++;
                return true;
            }
            if (kind == null)
                return Fail(_i, $"':{name}' is not a pseudo-class the engine knows");
            compound.Add(kind is SimpleSelectorKind.Disabled or SimpleSelectorKind.Enabled
                ? new SimpleSelector(kind.Value, KnownAtoms.Disabled) : new SimpleSelector(kind.Value));
            _i++;
            return true;
        }

        private static PseudoElement? PseudoElementNamed(ReadOnlySpan<char> name)
            => name.Equals("before", StringComparison.OrdinalIgnoreCase) ? PseudoElement.Before
                : name.Equals("after", StringComparison.OrdinalIgnoreCase) ? PseudoElement.After : null;

        /// <summary>A functional pseudo-class at <see cref="_i"/>: its arguments up to its ')', which <see cref="_i"/> ends after.</summary>
        private bool ParseFunctional(List<SimpleSelector> compound)
        {
            int function = _i;
            string name = _syntax.Value(_i).ToString().ToLowerInvariant();
            int after = _syntax.SkipComponentValue(_i, _end), close = after - 1;
            if (close <= function || _tokens[close].Kind != CssTokenKind.RightParenthesis)
                return Fail(function, $"':{name}(' is not closed");
            int start = function + 1;
            SimpleSelector simple;
            switch (name)
            {
                case "not":
                    Selector[] not = Parse(_syntax, start, close, _atoms, _diagnostics);
                    if (not == null)
                        return false;
                    if (Array.Exists(not, s => s.PseudoElement != PseudoElement.None))
                        return Fail(start, "a pseudo-element cannot be an argument");
                    simple = new SimpleSelector(SimpleSelectorKind.Not, Arguments: not);
                    break;
                case "is" or "where" or "matches" or "any":
                    simple = new SimpleSelector(name == "where" ? SimpleSelectorKind.Where : SimpleSelectorKind.Is, Arguments: ParseForgiving(name, start, close));
                    break;
                case "has":
                    if (!ParseRelative(start, close, out Selector[] relative, out string combinators))
                        return false;
                    simple = new SimpleSelector(SimpleSelectorKind.Has, Value: combinators, Arguments: relative);
                    break;
                case "nth-child" or "nth-last-child" or "nth-of-type" or "nth-last-of-type":
                    bool children = name is "nth-child" or "nth-last-child";
                    int of = children ? FindOf(start, close) : -1;
                    if (!TryParseAnPlusB(start, of >= 0 ? of : close, out int step, out int offset))
                        return Fail(start, $"':{name}()' needs An+B, odd or even");
                    Selector[] filter = null;
                    if (of >= 0 && (filter = Parse(_syntax, of + 1, close, _atoms, _diagnostics)) == null)
                        return false;
                    if (filter != null && Array.Exists(filter, s => s.PseudoElement != PseudoElement.None))
                        return Fail(of + 1, "a pseudo-element cannot be an argument");
                    SimpleSelectorKind kind = name switch
                    {
                        "nth-child" => SimpleSelectorKind.NthChild,
                        "nth-last-child" => SimpleSelectorKind.NthLastChild,
                        "nth-of-type" => SimpleSelectorKind.NthOfType,
                        _ => SimpleSelectorKind.NthLastOfType,
                    };
                    simple = new SimpleSelector(kind, Arguments: filter, Step: step, Offset: offset);
                    break;
                case "host":
                    Selector[] host = Parse(_syntax, start, close, _atoms, _diagnostics);
                    if (host == null)
                        return false;
                    simple = new SimpleSelector(SimpleSelectorKind.Host, Arguments: host);
                    break;
                default:
                    return Fail(function, $"':{name}()' is not a pseudo-class the engine knows");
            }
            compound.Add(simple);
            _i = after;
            return true;
        }

        /// <summary><c>::slotted(S)</c> or <c>::part(name)</c> at <see cref="_i"/> (CSS Scoping 1 §3.2.2, CSS Shadow Parts 1 §4.1).</summary>
        private bool ParseShadowPseudoElement(int colon)
        {
            int function = _i;
            string name = _syntax.Value(_i).ToString().ToLowerInvariant();
            int after = _syntax.SkipComponentValue(_i, _end), close = after - 1;
            if (close <= function || _tokens[close].Kind != CssTokenKind.RightParenthesis)
                return Fail(colon, $"'::{name}(' is not closed");
            if (name == "slotted")
            {
                Selector[] slotted = Parse(_syntax, function + 1, close, _atoms, _diagnostics);
                if (slotted == null)
                    return false;
                (_slotted, _pseudoElement) = (slotted, PseudoElement.Slotted);
            }
            else
            {
                int ident = FirstNonBlank(function + 1, close);
                if (ident < 0 || _tokens[ident].Kind != CssTokenKind.Ident)
                    return Fail(colon, "'::part()' needs a part name");
                (_part, _pseudoElement) = (_syntax.Value(ident).ToString(), PseudoElement.Part);
            }
            _i = after;
            return true;
        }

        /// <summary>
        /// A forgiving selector list (<c>:is()</c>, <c>:where()</c>; Selectors 4 §4.2): each argument that does not parse is
        /// dropped with a warning, and the rest are kept; an empty list matches nothing.
        /// </summary>
        /// <summary>
        /// <c>:has()</c>'s relative selectors (Selectors 4 §3.6.2): each its leading combinator (none for a descendant) and
        /// the selector after it. Unforgiving: one argument it cannot read fails the whole.
        /// </summary>
        private bool ParseRelative(int start, int end, out Selector[] selectors, out string combinators)
        {
            var list = new List<Selector>();
            var leading = new System.Text.StringBuilder();
            selectors = null;
            combinators = null;
            int from = start;
            for (int i = start; i <= end; i++)
            {
                if (i < end && _tokens[i].Kind != CssTokenKind.Comma)
                {
                    i = _syntax.SkipComponentValue(i, end) - 1;
                    continue;
                }
                int first = FirstNonBlank(from, i);
                if (first < 0)
                    return Fail(from, "':has()' needs a selector");
                char combinator = ' ';
                if (_tokens[first].Kind == CssTokenKind.Delim && _tokens[first].Delim is '>' or '+' or '~')
                {
                    combinator = _tokens[first].Delim;
                    first++;
                }
                Selector[] one = Parse(_syntax, first, i, _atoms, _diagnostics);
                if (one == null)
                    return false;
                if (Array.Exists(one, s => s.PseudoElement != PseudoElement.None))
                    return Fail(first, "a pseudo-element cannot be an argument");
                foreach (Selector selector in one)
                {
                    list.Add(selector);
                    leading.Append(combinator);
                }
                from = i + 1;
            }
            (selectors, combinators) = (list.ToArray(), leading.ToString());
            return true;
        }

        private Selector[] ParseForgiving(string name, int start, int end)
        {
            var selectors = new List<Selector>();
            int from = start;
            for (int i = start; i <= end; i++)
            {
                if (i < end && _tokens[i].Kind != CssTokenKind.Comma)
                {
                    i = _syntax.SkipComponentValue(i, end) - 1;
                    continue;
                }
                Selector[] one = Parse(_syntax, from, i, _atoms, new Diagnostics());
                if (one != null && !Array.Exists(one, s => s.PseudoElement != PseudoElement.None))
                    selectors.AddRange(one);
                else if (FirstNonBlank(from, i) is int first and >= 0)
                    _diagnostics.Warn(_syntax.Locate(first), $"an argument of ':{name}()' is not a selector the engine reads; it is ignored");
                from = i + 1;
            }
            return selectors.ToArray();
        }

        /// <summary>The first token that is not white space between <paramref name="start"/> and <paramref name="end"/>; -1 when all are.</summary>
        private int FirstNonBlank(int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (_tokens[i].Kind != CssTokenKind.Whitespace)
                    return i;
            }
            return -1;
        }

        /// <summary>The token of an <c>nth-child</c>'s <c>of</c> keyword between <paramref name="start"/> and <paramref name="end"/>; -1 without one.</summary>
        private int FindOf(int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (_tokens[i].Kind == CssTokenKind.Ident && _syntax.Value(i).Equals("of", StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// The <c>An+B</c> microsyntax (CSS Syntax 3 §6) over tokens <paramref name="start"/> to <paramref name="end"/>, read
        /// from their source text: <c>odd</c>, <c>even</c>, <c>B</c>, <c>An</c>, <c>An+B</c>, with the signs and the
        /// coefficient 1 left out as CSS allows. White space anywhere in it is accepted, where CSS forbids some.
        /// </summary>
        private bool TryParseAnPlusB(int start, int end, out int step, out int offset)
        {
            (step, offset) = (0, 0);
            var text = new System.Text.StringBuilder();
            for (int i = start; i < end; i++)
            {
                if (_tokens[i].Kind != CssTokenKind.Whitespace)
                    text.Append(_syntax.Text, _tokens[i].Start, _tokens[i].Length);
            }
            string t = text.ToString().ToLowerInvariant();
            if (t is "odd" or "even")
            {
                (step, offset) = (2, t == "odd" ? 1 : 0);
                return true;
            }
            const System.Globalization.NumberStyles Signed = System.Globalization.NumberStyles.AllowLeadingSign;
            System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;
            int n = t.IndexOf('n');
            if (n < 0)
                return t.Length > 0 && char.IsAsciiDigit(t[^1]) && int.TryParse(t, Signed, invariant, out offset);
            string a = t[..n], b = t[(n + 1)..];
            if (a is "" or "+")
                step = 1;
            else if (a == "-")
                step = -1;
            else if (!int.TryParse(a, Signed, invariant, out step))
                return false;
            return b.Length == 0 || (b[0] is '+' or '-' && b.Length > 1 && char.IsAsciiDigit(b[1]) && int.TryParse(b, Signed, invariant, out offset));
        }

        /// <summary>HTML's tag and attribute names match without regard to ASCII case: interned lower-cased, as the parser interns them.</summary>
        private int InternLower(ReadOnlySpan<char> name)
        {
            if (name.Length > 64)
                return _atoms.Intern(name.ToString().ToLowerInvariant());
            Span<char> lower = stackalloc char[name.Length];
            for (int i = 0; i < name.Length; i++)
                lower[i] = char.IsAsciiLetterUpper(name[i]) ? (char)(name[i] | 0x20) : name[i];
            return _atoms.Intern(lower);
        }
    }
}
