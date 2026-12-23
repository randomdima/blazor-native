using System.Globalization;
using BlazorNative.Css;

namespace BlazorNative.Tests;

/// <summary>CSS Syntax Level 3's tokenizer (§4) and parser (§5), the cases the spec's algorithms name.</summary>
public class CssSyntaxTests
{
    /// <summary>The tokens of <paramref name="css"/> in a compact form, without the end of input.</summary>
    private static string Tokens(string css)
    {
        string text = CssTokenizer.Preprocess(css);
        return string.Join(" ", CssTokenizer.Tokenize(text).ToArray().SkipLast(1).Select(t => Describe(t, text)));
    }

    private static string Describe(CssToken t, string text)
    {
        string number = t.Number.ToString(CultureInfo.InvariantCulture);
        return t.Kind switch
        {
            CssTokenKind.Ident => $"ident({t.Value(text)})",
            CssTokenKind.Function => $"fn({t.Value(text)})",
            CssTokenKind.AtKeyword => $"at({t.Value(text)})",
            CssTokenKind.Hash => $"hash{(t.IsIdentifierHash ? "" : "?")}({t.Value(text)})",
            CssTokenKind.String => $"str({t.Value(text)})",
            CssTokenKind.Url => $"url({t.Value(text)})",
            CssTokenKind.Delim => $"'{t.Delim}'",
            CssTokenKind.Number => $"{(t.IsInteger ? "int" : "num")}({number})",
            CssTokenKind.Percentage => $"pct({number})",
            CssTokenKind.Dimension => $"dim({number}{t.Value(text)})",
            CssTokenKind.Whitespace => "_",
            CssTokenKind.Colon => ":",
            CssTokenKind.Semicolon => ";",
            CssTokenKind.Comma => ",",
            CssTokenKind.LeftBrace => "{",
            CssTokenKind.RightBrace => "}",
            CssTokenKind.LeftParenthesis => "(",
            CssTokenKind.RightParenthesis => ")",
            CssTokenKind.LeftSquare => "[",
            CssTokenKind.RightSquare => "]",
            _ => t.Kind.ToString(),
        };
    }

    [Theory]
    [InlineData("a-b _x -foo --custom", "ident(a-b) _ ident(_x) _ ident(-foo) _ ident(--custom)")]
    [InlineData("\\31 a \\41\\42  \\@x", "ident(1a) _ ident(AB) _ ident(@x)")]          // an escape takes one white space after it
    [InlineData("\\41\\42 \\@x", "ident(AB@x)")]
    [InlineData("é \\1F600", "ident(é) _ ident(😀)")]
    [InlineData("12 +3 -4.5 .5 1e3 1E-2 2e +.5e1", "int(12) _ int(3) _ num(-4.5) _ num(0.5) _ num(1000) _ num(0.01) _ dim(2e) _ num(5)")]
    [InlineData("10px 1.5em 50% -0 3e2px 1.e2", "dim(10px) _ dim(1.5em) _ pct(50) _ int(-0) _ dim(300px) _ int(1) '.' ident(e2)")]
    [InlineData("#main #1x #-a", "hash(main) _ hash?(1x) _ hash(-a)")]
    [InlineData("\"a b\" 'it''s' \"a\\\"b\" \"x\\\ny\"", "str(a b) _ str(it) str(s) _ str(a\"b) _ str(xy)")]
    [InlineData("\"open\nnext", "BadString _ ident(next)")]
    [InlineData("url(img.png) url( a\\)b ) url(\"q.png\") URL(x)", "url(img.png) _ url(a)b) _ fn(url) str(q.png) ) _ url(x)")]
    [InlineData("url(a b) x", "BadUrl _ ident(x)")]
    [InlineData("rgb(1,2) @media !important", "fn(rgb) int(1) , int(2) ) _ at(media) _ '!' ident(important)")]
    [InlineData("a/**/b /* x */ c", "ident(a) ident(b) _ _ ident(c)")]
    [InlineData("<!-- --> -->", "Cdo _ Cdc _ Cdc")]
    [InlineData("a{b:c;}[d]", "ident(a) { ident(b) : ident(c) ; } [ ident(d) ]")]
    [InlineData("\r\n\f a\0", "_ ident(a�)")]
    public void TokensAreTheSpecs(string css, string expected) => Assert.Equal(expected, Tokens(css));

    private static (CssSyntax Syntax, Diagnostics Diagnostics) Parse(string css)
    {
        var diagnostics = new Diagnostics();
        return (CssSyntax.ParseStyleSheet(css, "test.css", diagnostics), diagnostics);
    }

    private static string Range(CssSyntax syntax, int start, int end)
        => string.Join(" ", syntax.Tokens.ToArray()[start..end].Select(t => Describe(t, syntax.Text)));

    [Fact]
    public void RulesHaveTheirPreludesAndDeclarations()
    {
        (CssSyntax syntax, Diagnostics diagnostics) = Parse("body { margin: 0 auto; color: red !important ; }\n.a > b, #c { --x: { 1 } ; width: calc(100% - 2px) }\n@import \"x.css\";\n@media (min-width: 600px) { p { } }");
        Assert.Equal(0, diagnostics.Count);
        Assert.Equal(4, syntax.Rules.Length);

        CssRuleSyntax body = syntax.Rules[0];
        Assert.Equal("ident(body) _", Range(syntax, body.PreludeStart, body.PreludeEnd));
        Assert.Equal(2, body.Declarations.Length);
        Assert.Equal("int(0) _ ident(auto)", Range(syntax, body.Declarations[0].ValueStart, body.Declarations[0].ValueEnd));
        Assert.Equal("ident(red)", Range(syntax, body.Declarations[1].ValueStart, body.Declarations[1].ValueEnd));
        Assert.True(body.Declarations[1].Important && !body.Declarations[0].Important);

        CssRuleSyntax second = syntax.Rules[1];
        Assert.Equal("--x", syntax.Value(second.Declarations[0].Name).ToString());
        Assert.Equal("{ _ int(1) _ }", Range(syntax, second.Declarations[0].ValueStart, second.Declarations[0].ValueEnd));
        Assert.Equal("fn(calc) pct(100) _ '-' _ dim(2px) )", Range(syntax, second.Declarations[1].ValueStart, second.Declarations[1].ValueEnd));

        Assert.Equal("import", syntax.Value(syntax.Rules[2].AtKeyword).ToString());
        Assert.Equal(-1, syntax.Rules[2].BlockStart);
        CssRuleSyntax media = syntax.Rules[3];
        Assert.Equal("_ ( ident(min-width) : _ dim(600px) ) _", Range(syntax, media.PreludeStart, media.PreludeEnd));
        Assert.Equal("_ ident(p) _ { _ } _", Range(syntax, media.BlockStart, media.BlockEnd));
    }

    [Fact]
    public void ErrorsAreRecoveredAsTheSpecSaysAndReportedWhere()
    {
        (CssSyntax syntax, Diagnostics diagnostics) = Parse("p {\n  color red;\n  12px: x;\n  width: 1px\n}\nh1 { a: (b; c) ; d: e }\ndangling");
        Assert.Equal(2, syntax.Rules.Length);
        Assert.Equal(["width"], syntax.Rules[0].Declarations.Select(d => syntax.Value(d.Name).ToString()));
        // ';' inside parentheses does not end the declaration: "a" keeps all of "(b; c)".
        Assert.Equal(["a", "d"], syntax.Rules[1].Declarations.Select(d => syntax.Value(d.Name).ToString()));
        // In a block, what is neither a declaration nor a rule with a block is a bad declaration up to its ';' (CSS Syntax 3 §5.5.4).
        Assert.Equal(
            [
                "test.css:2:3: warning: neither a declaration nor a nested rule: dropped up to the next ';' (and 1 more times in this source)",
                "test.css:7:1: warning: a rule without a block: dropped",
            ],
            Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString()));
    }

    /// <summary>
    /// A block holds declarations and nested rules (CSS Nesting 1, CSS Syntax 3 §5.5.4): an at-rule ends at its ';' or its
    /// block, and the declarations after a nested rule are a nested declarations rule of their own, in order.
    /// </summary>
    [Fact]
    public void ABlockHoldsDeclarationsAndNestedRulesInOrder()
    {
        (CssSyntax syntax, Diagnostics diagnostics) = Parse("p { color: red; @media (x) { a: b } width: 1px; @foo bar; height: 2px; &:hover { c: d } top: 0 }");
        Assert.Equal(0, diagnostics.Count);
        CssRuleSyntax rule = syntax.Rules[0];
        Assert.Equal(["color"], rule.Declarations.Select(d => syntax.Value(d.Name).ToString()));
        Assert.Equal(["@media", "[width]", "@foo", "[height]", "&:hover", "[top]"], rule.Rules.Select(r =>
            r.IsNestedDeclarations ? "[" + string.Join(",", r.Declarations.Select(d => syntax.Value(d.Name).ToString())) + "]"
            : r.IsAtRule ? "@" + syntax.Value(r.AtKeyword).ToString()
            : syntax.Text[syntax.Tokens[r.PreludeStart].Start..syntax.Tokens[r.PreludeEnd].Start].Trim()));
        Assert.True(rule.Rules[0].Nested);
        Assert.Equal(["a"], rule.Rules[0].Declarations.Select(d => syntax.Value(d.Name).ToString()));
    }

    [Fact]
    public void KeyframesHoldTheirKeyframesAsRules()
    {
        (CssSyntax syntax, Diagnostics diagnostics) = Parse("@keyframes k { from { a: b } 50% { c: d } }");
        Assert.Equal(0, diagnostics.Count);
        CssRuleSyntax keyframes = Assert.Single(syntax.Rules);
        Assert.Equal(2, keyframes.Rules.Length);
        Assert.Equal("pct(50) _", Range(syntax, keyframes.Rules[1].PreludeStart, keyframes.Rules[1].PreludeEnd));
        Assert.Equal("c", syntax.Value(keyframes.Rules[1].Declarations[0].Name).ToString());
    }

    [Fact]
    public void AnUnclosedBlockEndsWithTheInput()
    {
        (CssSyntax syntax, Diagnostics diagnostics) = Parse("a { b { c: d } e: f");
        CssRuleSyntax rule = Assert.Single(syntax.Rules);
        Assert.Equal(0, diagnostics.Count);
        Assert.Equal(2, rule.Rules.Length);                              // "b { c: d }" nested, then "e: f" after it
        Assert.True(rule.Rules[1].IsNestedDeclarations);
        Assert.Equal("_ ident(b) _ { _ ident(c) : _ ident(d) _ } _ ident(e) : _ ident(f)", Range(syntax, rule.BlockStart, rule.BlockEnd));
    }

    [Fact]
    public void AStyleAttributeIsADeclarationList()
    {
        var diagnostics = new Diagnostics();
        (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations("color: red; margin : 0 !IMPORTANT", "style", diagnostics);
        Assert.Equal(2, declarations.Length);
        Assert.True(declarations[1].Important);
        Assert.Equal("int(0)", Range(syntax, declarations[1].ValueStart, declarations[1].ValueEnd));
    }

    /// <summary>
    /// A large sheet's tokens are kept in chunks under the large object heap's threshold and allocated once (Memory-Plan.md
    /// ME9): a list presized to a quarter of the text, grown and copied out made two arrays of up to 36 MB for YouTube's sheet.
    /// </summary>
    [Fact]
    public void ALargeSheetsTokensAreAllocatedOnceInSmallChunks()
    {
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < 20000; i++)
            text.Append(".c").Append(i).Append(" { color: red; margin: 0 1px }\n");
        string css = CssTokenizer.Preprocess(text.ToString());
        CssTokenizer.Tokenize(css);
        long before = GC.GetAllocatedBytesForCurrentThread();
        CssTokens tokens = CssTokenizer.Tokenize(css);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        int size = System.Runtime.CompilerServices.Unsafe.SizeOf<CssToken>();
        Assert.True(2048 * size < 85000);
        Assert.True(allocated < (long)tokens.Length * size * 11 / 10 + 64 * 1024, $"{allocated} B for {tokens.Length} tokens of {size} B");
        Assert.Equal(CssTokenKind.EndOfFile, tokens[tokens.Length - 1].Kind);
    }
}
