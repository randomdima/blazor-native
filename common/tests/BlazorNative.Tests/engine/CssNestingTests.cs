using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>CSS Nesting 1: nested style rules and at-rules, their selectors resolved against the parent's, and their place in the cascade.</summary>
[Collection(TextPorts.Collection)]
public class CssNestingTests
{
    private static uint Color(Document document, string id) => Tree.ById(document, id).Style!.Color.Rgba;

    private static Document Page(string css, string body)
        => MarkupPage.Load($"<!DOCTYPE html><html><head><style>{css}</style></head><body>{body}</body></html>").Document;

    [Fact]
    public void NestedRulesTakeTheParentExplicitlyOrImplicitly()
    {
        Document d = Page("""
            .card { color: rgb(1, 0, 0);
              .title { color: rgb(2, 0, 0); }
              > .direct { color: rgb(3, 0, 0); }
              &.on { color: rgb(4, 0, 0); }
              .wrap & { color: rgb(5, 0, 0); }
              & + & { color: rgb(6, 0, 0); }
              p { color: rgb(7, 0, 0); }
              a:hover, span { color: rgb(8, 0, 0); }
            }
            """,
            """
            <div class="card" id="c"><i><b class="title" id="t">t</b></i><b class="direct" id="d">d</b><p id="p">p</p><span id="s">s</span></div>
            <span><div class="card on" id="on">x</div></span><div class="wrap"><div class="card" id="w">w</div></div>
            """);
        Assert.Equal(0x010000FFu, Color(d, "c"));
        Assert.Equal(0x020000FFu, Color(d, "t"));
        Assert.Equal(0x030000FFu, Color(d, "d"));
        Assert.Equal(0x040000FFu, Color(d, "on"));
        Assert.Equal(0x050000FFu, Color(d, "w"));
        Assert.Equal(0x070000FFu, Color(d, "p"));                    // a type selector first: a rule, not a declaration
        Assert.Equal(0x080000FFu, Color(d, "s"));
    }

    [Fact]
    public void TheParentListIsMatchedAsIsAndCountsItsMostSpecificSelector()
    {
        // `.a, #b { & .x }` is `:is(.a, #b) .x`: an id's specificity for both, so it beats `.a .x.y`... only a later id rule wins.
        Document d = Page("""
            .a, #b { .x { color: rgb(1, 0, 0); } }
            .a .x.y { color: rgb(2, 0, 0); }
            .p .q { .r & { color: rgb(3, 0, 0); } }
            """,
            """
            <div class="a"><span class="x y" id="x">x</span></div>
            <div class="p"><div class="r"><span class="q" id="q1">q</span></div></div>
            <div class="r"><div class="p"><span class="q" id="q2">q</span></div></div>
            """);
        Assert.Equal(0x010000FFu, Color(d, "x"));
        Assert.Equal(0x030000FFu, Color(d, "q1"));                   // :is(.p .q) inside .r: .p need not be inside .r
        Assert.Equal(0x030000FFu, Color(d, "q2"));
    }

    [Fact]
    public void DeclarationsAfterANestedRuleComeAfterItInTheCascade()
    {
        Document d = Page(".x { color: rgb(1, 0, 0); & { color: rgb(2, 0, 0); } color: rgb(3, 0, 0); }", """<p class="x" id="x">x</p>""");
        Assert.Equal(0x030000FFu, Color(d, "x"));
    }

    [Fact]
    public void NestedMediaAndSupportsApplyTheirDeclarationsAndRules()
    {
        Document d = Page("""
            .x { color: rgb(1, 0, 0);
              @media (min-width: 100px) { color: rgb(2, 0, 0); .y { color: rgb(3, 0, 0); } }
              @media (min-width: 9999px) { background-color: red; }
              @supports (display: grid) { .z { color: rgb(4, 0, 0); } }
              @supports (display: nonsense) { .z { color: red; } }
              @container (min-width: 1px) { .y { color: red; } }
            }
            """,
            """<div class="x" id="x"><i class="y" id="y">y</i><i class="z" id="z">z</i></div>""");
        Assert.Equal(0x020000FFu, Color(d, "x"));
        Assert.Equal(0x030000FFu, Color(d, "y"));
        Assert.Equal(0x040000FFu, Color(d, "z"));
        Assert.Equal(0u, Tree.ById(d, "x").Style!.BackgroundColor.Rgba);
    }

    [Fact]
    public void RulesNestDeeplyAndAnInvalidParentDropsItsChildren()
    {
        Document d = Page("""
            .a { .b { &:first-child { .c { color: rgb(1, 0, 0); } } } }
            .a:nonsense { .c { color: red; } }
            """,
            """<div class="a"><div class="b"><span class="c" id="c">c</span></div></div>""");
        Assert.Equal(0x010000FFu, Color(d, "c"));
    }

    [Fact]
    public void ASemicolonBeforeABlockIsABadDeclarationNotARule()
    {
        var diagnostics = new Diagnostics();
        CssSyntax syntax = CssSyntax.ParseStyleSheet("p { color red; width: 1px; div { a: b } }", "t.css", diagnostics);
        CssRuleSyntax rule = Assert.Single(syntax.Rules);
        Assert.Equal(["width"], rule.Declarations.Select(x => syntax.Value(x.Name).ToString()));
        Assert.Single(rule.Rules);
        Assert.Contains(Enumerable.Range(0, diagnostics.Count), i => diagnostics[i].Message.Contains("neither a declaration nor a nested rule"));
    }
}
