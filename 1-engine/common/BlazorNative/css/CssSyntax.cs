using System;
using System.Collections.Generic;

namespace BlazorNative.Css
{
    /// <summary>A declaration as CSS Syntax parses it: its name token and its value's tokens, white space trimmed, without "!important".</summary>
    public readonly record struct CssDeclarationSyntax(int Name, int ValueStart, int ValueEnd, bool Important);

    /// <summary>
    /// A rule as CSS Syntax parses it (§5): an at-rule's name, or a qualified rule; its prelude's tokens; its block's
    /// tokens (none for an at-rule ended by ';'); for a qualified rule, its block as declarations.
    /// </summary>
    public sealed class CssRuleSyntax
    {
        /// <summary>The at-keyword token; -1 for a qualified rule.</summary>
        public int AtKeyword { get; init; } = -1;

        public int PreludeStart { get; init; }
        public int PreludeEnd { get; init; }

        /// <summary>The tokens between the braces; -1 when there is no block.</summary>
        public int BlockStart { get; init; } = -1;
        public int BlockEnd { get; init; } = -1;

        /// <summary>The block's declarations; for a style rule or an at-rule nested in one, those before its first nested rule.</summary>
        public CssDeclarationSyntax[] Declarations { get; init; } = [];

        /// <summary>
        /// For an at-rule whose block holds rules (<c>@media</c>, <c>@keyframes</c>), those rules. For a style rule, and an
        /// at-rule nested in one (<see cref="Nested"/>), what its block holds after its first declarations (CSS Nesting 1 §2):
        /// nested style rules, nested at-rules, and each later run of declarations as a rule of its own
        /// (<see cref="IsNestedDeclarations"/>), in order.
        /// </summary>
        public CssRuleSyntax[] Rules { get; init; } = [];

        /// <summary>An at-rule inside a style rule: its block holds declarations and nested rules, as a style rule's does.</summary>
        public bool Nested { get; init; }

        /// <summary>Declarations after a nested rule (CSS Nesting 1 §2.3, <c>CSSNestedDeclarations</c>): they apply with the parent's selectors, ordered after the rules before them.</summary>
        public bool IsNestedDeclarations { get; init; }

        public bool IsAtRule => AtKeyword >= 0;
    }

    /// <summary>
    /// A stylesheet as CSS Syntax Level 3 parses it (§5.3.3, §5.4): rules over tokens, before selectors and values mean
    /// anything. Whatever the spec drops in error recovery is dropped here too, with a warning that says where.
    /// </summary>
    public sealed class CssSyntax
    {
        private readonly Diagnostics _diagnostics;
        private readonly LineMap _lines;

        private CssSyntax(string text, CssTokens tokens, LineMap lines, Diagnostics diagnostics)
        {
            Text = text;
            Tokens = tokens;
            _lines = lines;
            _diagnostics = diagnostics;
        }

        /// <summary>The preprocessed source the tokens refer to.</summary>
        public string Text { get; }

        public CssTokens Tokens { get; }
        public CssRuleSyntax[] Rules { get; private set; } = [];
        public LineMap Lines => _lines;

        public static CssSyntax ParseStyleSheet(string source, string name, Diagnostics diagnostics)
        {
            string text = CssTokenizer.Preprocess(source);
            var syntax = new CssSyntax(text, CssTokenizer.Tokenize(text), new LineMap(name, text), diagnostics);
            syntax.Rules = syntax.ConsumeRules(0, syntax.Tokens.Length - 1, topLevel: true).ToArray();
            return syntax;
        }

        /// <summary>A style attribute's declarations (§5.3.6, a list of declarations without braces).</summary>
        public static (CssSyntax Syntax, CssDeclarationSyntax[] Declarations) ParseDeclarations(string source, string name, Diagnostics diagnostics)
        {
            string text = CssTokenizer.Preprocess(source);
            var syntax = new CssSyntax(text, CssTokenizer.Tokenize(text), new LineMap(name, text), diagnostics);
            return (syntax, syntax.ConsumeDeclarations(0, syntax.Tokens.Length - 1));
        }

        /// <summary>Tokens only, for a grammar read on its own (a selector list given to <c>querySelector</c>): the last token is the end of the file.</summary>
        public static CssSyntax ParseComponents(string source, string name, Diagnostics diagnostics)
        {
            string text = CssTokenizer.Preprocess(source);
            return new CssSyntax(text, CssTokenizer.Tokenize(text), new LineMap(name, text), diagnostics);
        }

        public SourceLocation Locate(int token) => _lines.Locate(Tokens[token].Start);

        public ReadOnlySpan<char> Value(int token) => Tokens[token].Value(Text);

        /// <summary>
        /// Whether any token is a dimension in a viewport unit, wherever it stands: in a value, a custom property's text or
        /// a keyframe. Styles from text without one do not depend on the viewport's size.
        /// </summary>
        public bool HasViewportUnits()
        {
            for (int i = 0; i < Tokens.Length; i++)
            {
                if (Tokens[i].Kind == CssTokenKind.Dimension && CssUnits.Length(Value(i)) is CssUnit.Vw or CssUnit.Vh)
                    return true;
            }
            return false;
        }

        private void Warn(int token, string message) => _diagnostics.Warn(Locate(token), message);

        /// <summary>The index after the component value at <paramref name="i"/>: a block or function with its contents, else one token.</summary>
        public int SkipComponentValue(int i, int end)
        {
            CssTokenKind close = Tokens[i].Kind switch
            {
                CssTokenKind.LeftBrace => CssTokenKind.RightBrace,
                CssTokenKind.LeftSquare => CssTokenKind.RightSquare,
                CssTokenKind.LeftParenthesis or CssTokenKind.Function => CssTokenKind.RightParenthesis,
                _ => CssTokenKind.EndOfFile,
            };
            if (close == CssTokenKind.EndOfFile)
                return i + 1;
            i++;
            while (i < end && Tokens[i].Kind != close)
                i = SkipComponentValue(i, end);
            return i < end ? i + 1 : end;           // an unclosed block ends with the input (§5.4.8)
        }

        /// <summary>The block opened at <paramref name="open"/>: where its contents end, and the index after its '}' (the end of input if unclosed).</summary>
        private int Block(int open, int end, out int contentEnd)
        {
            int i = open + 1;
            while (i < end && Tokens[i].Kind != CssTokenKind.RightBrace)
                i = SkipComponentValue(i, end);
            contentEnd = i;
            return i < end ? i + 1 : end;
        }

        private List<CssRuleSyntax> ConsumeRules(int i, int end, bool topLevel)
        {
            var rules = new List<CssRuleSyntax>();
            while (i < end)
            {
                CssTokenKind kind = Tokens[i].Kind;
                if (kind == CssTokenKind.Whitespace || (topLevel && kind is CssTokenKind.Cdo or CssTokenKind.Cdc))
                    i++;
                else if (kind == CssTokenKind.AtKeyword)
                    rules.Add(ConsumeAtRule(ref i, end));
                else
                {
                    CssRuleSyntax rule = ConsumeQualifiedRule(ref i, end);
                    if (rule != null)
                        rules.Add(rule);
                }
            }
            return rules;
        }

        private CssRuleSyntax ConsumeAtRule(ref int i, int end, bool nested = false)
        {
            int keyword = i++;
            int preludeStart = i;
            while (i < end)
            {
                CssTokenKind kind = Tokens[i].Kind;
                if (kind == CssTokenKind.Semicolon)
                {
                    var rule = new CssRuleSyntax { AtKeyword = keyword, PreludeStart = preludeStart, PreludeEnd = i };
                    i++;
                    return rule;
                }
                if (kind == CssTokenKind.LeftBrace)
                {
                    int after = Block(i, end, out int contentEnd);
                    CssRuleSyntax rule;
                    if (nested && HoldsRules(keyword))
                    {
                        (CssDeclarationSyntax[] declarations, CssRuleSyntax[] rules) = ConsumeBlockContents(i + 1, contentEnd);
                        rule = new CssRuleSyntax
                        {
                            AtKeyword = keyword, PreludeStart = preludeStart, PreludeEnd = i, BlockStart = i + 1, BlockEnd = contentEnd,
                            Declarations = declarations, Rules = rules, Nested = true,
                        };
                    }
                    else
                    {
                        rule = new CssRuleSyntax
                        {
                            AtKeyword = keyword,
                            PreludeStart = preludeStart,
                            PreludeEnd = i,
                            BlockStart = i + 1,
                            BlockEnd = contentEnd,
                            Rules = HoldsRules(keyword) ? ConsumeRules(i + 1, contentEnd, topLevel: false).ToArray() : [],
                            Declarations = Tokens[keyword].Is(CssTokenKind.AtKeyword, Text, "font-face") ? ConsumeDeclarations(i + 1, contentEnd) : [],
                        };
                    }
                    i = after;
                    return rule;
                }
                i = SkipComponentValue(i, end);
            }
            return new CssRuleSyntax { AtKeyword = keyword, PreludeStart = preludeStart, PreludeEnd = i };
        }

        /// <summary>An at-rule whose block holds rules: <c>@media</c>'s, <c>@layer</c>'s, <c>@supports</c>' and <c>@container</c>'s style rules, <c>@keyframes</c>' keyframes.</summary>
        private bool HoldsRules(int keyword)
            => Tokens[keyword].Is(CssTokenKind.AtKeyword, Text, "media") || Tokens[keyword].Is(CssTokenKind.AtKeyword, Text, "keyframes")
               || Tokens[keyword].Is(CssTokenKind.AtKeyword, Text, "layer") || Tokens[keyword].Is(CssTokenKind.AtKeyword, Text, "supports")
               || Tokens[keyword].Is(CssTokenKind.AtKeyword, Text, "container");

        private CssRuleSyntax ConsumeQualifiedRule(ref int i, int end, bool nested = false)
        {
            int start = i;
            while (i < end)
            {
                if (Tokens[i].Kind == CssTokenKind.LeftBrace)
                {
                    int blockEnd = Block(i, end, out int contentEnd);
                    (CssDeclarationSyntax[] declarations, CssRuleSyntax[] rules) = ConsumeBlockContents(i + 1, contentEnd);
                    var rule = new CssRuleSyntax
                    {
                        PreludeStart = start,
                        PreludeEnd = i,
                        BlockStart = i + 1,
                        BlockEnd = contentEnd,
                        Declarations = declarations,
                        Rules = rules,
                    };
                    i = blockEnd;
                    return rule;
                }
                if (nested && Tokens[i].Kind == CssTokenKind.Semicolon)
                {
                    // §5.5.3: in a block, a ';' before any '{' makes it a bad declaration, dropped up to and with the ';'.
                    Warn(start, "neither a declaration nor a nested rule: dropped up to the next ';'");
                    i++;
                    return null;
                }
                i = SkipComponentValue(i, end);
            }
            Warn(start, "a rule without a block: dropped");
            return null;
        }

        /// <summary>
        /// A style rule's block (CSS Syntax 3 §5.5.4, "consume a block's contents", with CSS Nesting 1): declarations, nested
        /// style rules and nested at-rules. An item starting with an identifier is a declaration if it reads as one (a name,
        /// ':' and a value without a '{}' block beside other tokens), else a nested rule, as the spec reparses it. The
        /// declarations before the first nested rule are the rule's own; each later run becomes a nested declarations rule.
        /// </summary>
        private (CssDeclarationSyntax[] Declarations, CssRuleSyntax[] Rules) ConsumeBlockContents(int i, int end)
        {
            // A list per nesting depth, reused (Memory-Plan.md ME9): a block's own list grew and was copied for every rule.
            if (_blockDepth == _blockLists.Count)
                _blockLists.Add(new List<CssDeclarationSyntax>());
            List<CssDeclarationSyntax> declarations = _blockLists[_blockDepth++];
            declarations.Clear();
            try
            {
                return ConsumeBlockContents(i, end, declarations);
            }
            finally
            {
                _blockDepth--;
            }
        }

        private readonly List<List<CssDeclarationSyntax>> _blockLists = new List<List<CssDeclarationSyntax>>();
        private int _blockDepth;

        private (CssDeclarationSyntax[] Declarations, CssRuleSyntax[] Rules) ConsumeBlockContents(int i, int end, List<CssDeclarationSyntax> declarations)
        {
            List<CssRuleSyntax> rules = null;
            List<CssDeclarationSyntax> run = declarations;
            while (i < end)
            {
                CssTokenKind kind = Tokens[i].Kind;
                if (kind is CssTokenKind.Whitespace or CssTokenKind.Semicolon)
                {
                    i++;
                    continue;
                }
                if (kind == CssTokenKind.Ident)
                {
                    int start = i;
                    while (i < end && Tokens[i].Kind != CssTokenKind.Semicolon)
                        i = SkipComponentValue(i, end);
                    if (ReadsAsDeclaration(start, i) && Declaration(start, i) is CssDeclarationSyntax declaration)
                    {
                        run.Add(declaration);
                        continue;
                    }
                    i = start;
                }
                CssRuleSyntax rule = kind == CssTokenKind.AtKeyword ? ConsumeAtRule(ref i, end, nested: true) : ConsumeQualifiedRule(ref i, end, nested: true);
                if (rule == null)
                    continue;
                rules ??= new List<CssRuleSyntax>();
                if (run != declarations && run.Count > 0)
                    rules.Add(new CssRuleSyntax { PreludeStart = rule.PreludeStart, PreludeEnd = rule.PreludeStart, Declarations = run.ToArray(), IsNestedDeclarations = true });
                rules.Add(rule);
                run = new List<CssDeclarationSyntax>();
            }
            if (rules != null && run != declarations && run.Count > 0)
                rules.Add(new CssRuleSyntax { PreludeStart = end, PreludeEnd = end, Declarations = run.ToArray(), IsNestedDeclarations = true });
            return (declarations.ToArray(), rules?.ToArray() ?? []);
        }

        /// <summary>
        /// Whether tokens [<paramref name="start"/>, <paramref name="end"/>) read as a declaration (§5.5.6): an identifier,
        /// ':' and a value that, unless the name is a custom property's, holds no '{}' block beside other tokens.
        /// </summary>
        private bool ReadsAsDeclaration(int start, int end)
        {
            int i = start + 1;
            while (i < end && Tokens[i].Kind == CssTokenKind.Whitespace)
                i++;
            if (i >= end || Tokens[i].Kind != CssTokenKind.Colon)
                return false;
            if (Value(start).StartsWith("--", StringComparison.Ordinal))
                return true;
            bool block = false, other = false;
            for (i++; i < end; i = SkipComponentValue(i, end))
            {
                CssTokenKind kind = Tokens[i].Kind;
                if (kind == CssTokenKind.LeftBrace)
                    block = true;
                else if (kind != CssTokenKind.Whitespace)
                    other = true;
            }
            return !(block && other);
        }

        /// <summary>A block's contents as declarations (§5.4.5); an at-rule or anything else that is not a declaration is dropped with a warning.</summary>
        private CssDeclarationSyntax[] ConsumeDeclarations(int i, int end)
        {
            var declarations = new List<CssDeclarationSyntax>();
            while (i < end)
            {
                CssTokenKind kind = Tokens[i].Kind;
                if (kind is CssTokenKind.Whitespace or CssTokenKind.Semicolon)
                {
                    i++;
                    continue;
                }
                int start = i;
                if (kind != CssTokenKind.Ident)
                {
                    // An at-rule, or a nested rule ('&', '.', ':', …), ends at its ';' or with its block (§5.4.2, §5.4.3), not
                    // at the next declaration's ';'.
                    while (i < end && Tokens[i].Kind is not (CssTokenKind.Semicolon or CssTokenKind.LeftBrace))
                        i = SkipComponentValue(i, end);
                    bool block = i < end && Tokens[i].Kind == CssTokenKind.LeftBrace;
                    i = i < end ? SkipComponentValue(i, end) : end;
                    Warn(start, kind == CssTokenKind.AtKeyword ? $"@{Value(start)} inside a block: dropped"
                        : block ? "a rule inside a block (CSS nesting) is not supported: dropped"
                        : "a declaration must start with a property name: dropped up to the next ';'");
                    continue;
                }
                while (i < end && Tokens[i].Kind != CssTokenKind.Semicolon)
                    i = SkipComponentValue(i, end);
                if (Declaration(start, i) is CssDeclarationSyntax declaration)
                    declarations.Add(declaration);
            }
            return declarations.ToArray();
        }

        /// <summary>§5.4.6: the name, ':' and the value, with a trailing "!important" taken off.</summary>
        private CssDeclarationSyntax? Declaration(int name, int end)
        {
            int i = name + 1;
            while (i < end && Tokens[i].Kind == CssTokenKind.Whitespace)
                i++;
            if (i >= end || Tokens[i].Kind != CssTokenKind.Colon)
            {
                Warn(name, $"'{Value(name)}' is not followed by ':': dropped");
                return null;
            }
            int valueStart = i + 1;
            while (valueStart < end && Tokens[valueStart].Kind == CssTokenKind.Whitespace)
                valueStart++;
            int valueEnd = TrimEnd(valueStart, end);
            bool important = false;
            if (valueEnd - valueStart >= 2 && Tokens[valueEnd - 1].Is(CssTokenKind.Ident, Text, "important"))
            {
                int bang = TrimEnd(valueStart, valueEnd - 1);
                if (bang > valueStart && Tokens[bang - 1].Kind == CssTokenKind.Delim && Tokens[bang - 1].Delim == '!')
                {
                    important = true;
                    valueEnd = TrimEnd(valueStart, bang - 1);
                }
            }
            return new CssDeclarationSyntax(name, valueStart, valueEnd, important);
        }

        private int TrimEnd(int start, int end)
        {
            while (end > start && Tokens[end - 1].Kind == CssTokenKind.Whitespace)
                end--;
            return end;
        }
    }
}
