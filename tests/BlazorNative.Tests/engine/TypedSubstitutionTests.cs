using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>
/// Typed var() substitution (Performance-Plan.md P19): a declaration whose var()s sit inside math functions compiled once
/// and evaluated per element without text gives every style the text path gives, and allocates no more than the value.
/// </summary>
[Collection(TextPorts.Collection)]
public class TypedSubstitutionTests
{
    [Theory]
    [InlineData("12.5px", CalcType.Length, 12.5f)]
    [InlineData(" -3 ", CalcType.Number, -3f)]
    [InlineData("+.5", CalcType.Number, 0.5f)]
    [InlineData("1e2deg", CalcType.Angle, 100f)]
    [InlineData("2E-1PX", CalcType.Length, 0.2f)]
    [InlineData("0.25turn", CalcType.Angle, 90f)]
    [InlineData("100grad", CalcType.Angle, 90f)]
    public void ANumberLengthOrAngleIsReadAsTheTokenizerReadsIt(string text, CalcType type, float value)
    {
        Assert.True(VarTemplate.ReadNumber(text, out CalcResult result));
        Assert.Equal(type, result.Type);
        Assert.Equal(value, result.Value, 5);
        Assert.Equal(0, result.Percent);
    }

    [Theory]
    [InlineData("50%")]
    [InlineData("2em")]
    [InlineData("1vw")]
    [InlineData("1.")]
    [InlineData("1e")]
    [InlineData("px")]
    [InlineData("-")]
    [InlineData("")]
    [InlineData("1 + 2")]
    [InlineData("atan2(1, 2)")]
    [InlineData("10px10")]
    public void AnythingElseIsLeftToTheParse(string text) => Assert.False(VarTemplate.ReadNumber(text, out _));

    [Theory]
    [InlineData("transform", "rotate(atan2(calc(var(--cy) - var(--y)), calc(var(--cx) - var(--x))))", 4)]
    [InlineData("transform", "rotate(calc(var(--a) * 2)) translate(calc(var(--b) + 1px), 3em)", 2)]
    [InlineData("transform", "scale(calc(var(--a)/4), calc(var(--a) * var(--a)))", 1)]
    [InlineData("transform-origin", "calc(var(--a) * 2) 50%", 1)]
    [InlineData("width", "calc(var( --w ) * 3)", 1)]
    [InlineData("width", "calc(var(--w, 10px) * 3 + var(--w, 2px))", 2)]
    [InlineData("left", "min(var(--a), 20px)", 1)]
    [InlineData("width", "calc(var(--w)*-2)", 1)]
    public void VarsInMathFunctionsCompile(string property, string value, int slots)
    {
        VarTemplate template = Compile(property, value);
        Assert.NotSame(VarTemplate.None, template);
        Assert.Equal(slots, template.Slots.Length);
    }

    [Theory]
    [InlineData("transform", "rotate(var(--a))")]                          // a var() standing for a component, not an operand
    [InlineData("transform", "translate(var(--x), var(--y))")]
    [InlineData("transform", "rotate(calc(var(--a) * 1deg + 1em))")]         // beside a relative length
    [InlineData("transform", "translate(calc(var(--a) + 1em))")]
    [InlineData("line-height", "calc(var(--a) * 1.5)")]                      // a number or a length: the type chooses the grammar
    [InlineData("box-shadow", "calc(var(--a) * 1px) 2px #000000")]           // a hole where no rebuild reaches
    [InlineData("width", "calc(var(--w, var(--v)) * 2)")]                    // a nested var()
    [InlineData("width", "calc(var(--w) /* a */ * 2)")]                      // the text path's text holds what the tokens drop
    [InlineData("width", "calc(2px +var(--w))")]
    [InlineData("width", "calc(var(-w) * 2)")]
    [InlineData("width", "calc(var(--w) var(--v))")]
    public void OtherValuesKeepTheTextPath(string property, string value) => Assert.Same(VarTemplate.None, Compile(property, value));

    private static VarTemplate Compile(string property, string value)
    {
        var atoms = new AtomTable();
        CssDeclaration[] declarations = CssStyleSheet.ParseStyleAttribute($"{property}: {value}", "test", atoms, new Diagnostics(), out _);
        CssDeclaration declaration = Assert.Single(declarations);
        Assert.Equal(CssValueKind.Unresolved, declaration.Value.Kind);
        return VarTemplate.Compile(declaration.Property, (UnresolvedValue)declaration.Value.Data, atoms);
    }

    /// <summary>
    /// One declaration under custom properties, typed and as text: the same computed value; <paramref name="typed"/>
    /// says whether the template evaluated it (else the text path did).
    /// </summary>
    [Theory]
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: 15deg", true)]
    [InlineData("transform", "rotate(atan2(calc(var(--y) - 5px), calc(var(--x) - 3px)))", "--x: 10px; --y: -7.25px", true)]
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: atan2(-1, 1)", true)]               // an expression in the slot
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: calc(10deg + 5deg)", true)]
    [InlineData("transform", "rotate(calc(var(--a) * 1deg))", "--a: pi", true)]
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: 1rad", true)]
    [InlineData("transform", "rotate(calc(var(--a) * 1))", "--a: acos(2)", true)]                     // NaN: 0
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: 1deg + 2deg", false)]                // tokens: 1deg + 4deg
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: 10px", true)]                        // not an angle: unset
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "", true)]                                // missing: unset
    [InlineData("transform", "rotate(calc(var(--a, 4deg) * 2))", "", true)]                          // the fallback
    [InlineData("transform", "rotate(calc(var(--a, 4px) * 2))", "", true)]
    [InlineData("transform", "rotate(calc(var(--a, 2deg + 2deg) * 2))", "", false)]
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: var(--b); --b: 7deg", false)]         // nested
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: inherit", true)]                     // nothing to inherit: unset
    [InlineData("transform", "rotate(calc(var(--a, 4deg) * 2))", "--a: initial", true)]               // invalid: the fallback
    [InlineData("transform", "rotate(calc(var(--a) * 2))", "--a: 3deg !important", true)]
    [InlineData("transform", "rotate(calc(var(--a) / 0))", "--a: 3deg", true)]                        // division by zero: unset
    [InlineData("transform", "translate(calc(var(--a) * 2), 1em) scale(calc(var(--n) / 2))", "--a: 3px; --n: 3", true)]
    [InlineData("transform", "translate(calc(var(--a) * 2))", "--a: 10%", false)]
    [InlineData("transform", "translate(calc(var(--a) * 2))", "--a: 2em", false)]
    [InlineData("transform", "translate(calc(var(--a) * 2))", "--a: 2vw", false)]
    [InlineData("transform-origin", "calc(var(--a) * 2) bottom", "--a: 3px", true)]
    [InlineData("width", "calc(var(--a) * 2)", "--a: 3px", true)]
    [InlineData("width", "calc(var(--a) * 2)", "--a: -3px", true)]
    [InlineData("width", "calc(var(--a) * 2)", "--a: 3", true)]                                       // a number: unset, auto
    [InlineData("width", "calc(var(--a) * 1px + 10%)", "--a: 3", true)]                               // a sum
    [InlineData("border-left-width", "calc(var(--a) * 1px)", "--a: 2.5", true)]
    [InlineData("letter-spacing", "max(var(--a), 1px)", "--a: -3px", true)]
    [InlineData("width", "calc(var(--a) * 2)", "--a: ", false)]
    public void ATypedValueIsTheTextPathsValue(string property, string value, string custom, bool typed)
    {
        CssProperty longhand = (CssProperty)CssProperties.FindLonghand(property);
        string markup = $"<!DOCTYPE html><html><head><style>.p {{ font-size: 10px; }} .t {{ {property}: {value}; border-left-style: solid; }}</style></head>"
                        + $"<body><div class=\"p\"><div class=\"t\" style=\"{custom}\"></div></div></body></html>";
        var values = new CssValue[2];
        var counts = new int[2];
        foreach (bool on in new[] { false, true })
        {
            (Document document, StyleEngine engine) = Styled(markup, on);
            Element element = StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Single(e => e.HasClass("t"));
            values[on ? 1 : 0] = element.Style![longhand];
            counts[on ? 1 : 0] = engine.TypedSubstitutions;
        }
        Assert.Equal(values[0], values[1]);
        Assert.Equal(0, counts[0]);
        Assert.Equal(typed ? 1 : 0, counts[1]);
    }

    private static (Document Document, StyleEngine Engine) Styled(string markup, bool typed)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(markup, "test.html", atoms, diagnostics)!;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics) };
        for (Element element = document.DocumentElement!.FirstElementChild!.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                sheets.Add(CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, "test.html", CssOrigin.Author, atoms, diagnostics));
        }
        var engine = new StyleEngine(atoms, sheets, 800, 600, diagnostics) { UseTypedSubstitution = typed };
        engine.Style(document);
        return (document, engine);
    }

    private static void AssertSameStyles(Document expected, Document actual, string what)
    {
        var e = StyleTests.Elements(expected.DocumentElement!, "html:0").ToArray();
        var a = StyleTests.Elements(actual.DocumentElement!, "html:0").ToArray();
        Assert.Equal(e.Length, a.Length);
        for (int i = 0; i < e.Length; i++)
        {
            (string path, Element want) = e[i];
            Element got = a[i].Element;
            Assert.True(InvalidationTests.Same(got.Style!, want.Style!), $"{what}: {path}: {Differences(got.Style, want.Style)}");
            Assert.True(got.CustomProperties!.Equivalent(want.CustomProperties!), $"{what}: {path}: custom properties");
            Assert.True(InvalidationTests.Same(got.BeforeStyle, want.BeforeStyle), $"{what}: {path}::before: {Differences(got.BeforeStyle, want.BeforeStyle)}");
            Assert.True(InvalidationTests.Same(got.AfterStyle, want.AfterStyle), $"{what}: {path}::after: {Differences(got.AfterStyle, want.AfterStyle)}");
            Assert.True(InvalidationTests.Same(got.MarkerStyle, want.MarkerStyle), $"{what}: {path}::marker: {Differences(got.MarkerStyle, want.MarkerStyle)}");
        }
    }

    private static string Differences(ComputedStyle got, ComputedStyle want)
    {
        if (got == null || want == null)
            return got == null ? "none, as text one" : "one, as text none";
        var lines = new List<string>();
        for (int p = 0; p < CssProperties.Count; p++)
        {
            if (!got[(CssProperty)p].Equals(want[(CssProperty)p]))
                lines.Add($"{CssProperties.Name((CssProperty)p)}: {got[(CssProperty)p]}, as text {want[(CssProperty)p]}");
        }
        return string.Join("; ", lines);
    }

    /// <summary>
    /// Every reference page, 26-trig.html's arrows and its var() holding an expression among them, typed and as text: the
    /// same styles once loaded and after each element is hovered and left.
    /// </summary>
    [Theory]
    [MemberData(nameof(MarkupParserTests.Pages), MemberType = typeof(MarkupParserTests))]
    public void TypedSubstitutionChangesNothingOnTheReferencePages(string page)
    {
        var text = StyleTests.Style(page, typed: false);
        var typed = StyleTests.Style(page, typed: true);
        AssertSameStyles(text.Document, typed.Document, "loaded");
        Assert.Equal(text.Diagnostics.Count, typed.Diagnostics.Count);
        Element[] texts = StyleTests.Elements(text.Document.DocumentElement!, "html:0").Select(e => e.Element).ToArray();
        Element[] types = StyleTests.Elements(typed.Document.DocumentElement!, "html:0").Select(e => e.Element).ToArray();
        for (int i = 0; i < texts.Length; i++)
        {
            foreach (bool on in new[] { true, false })
            {
                foreach ((Element element, StyleEngine engine, Document document) in new[] { (texts[i], text.Engine, text.Document), (types[i], typed.Engine, typed.Document) })
                {
                    if (element.SetState(ElementState.Hover, on))
                        engine.StateChanged(element, ElementState.Hover);
                    engine.Style(document);
                }
                AssertSameStyles(text.Document, typed.Document, $"{StyleTests.Elements(text.Document.DocumentElement!, "html:0").ElementAt(i).Path} {(on ? "hovered" : "left")}");
            }
        }
        Assert.Equal(0, text.Engine.TypedSubstitutions);
        if (page == "26-trig")
            Assert.True(typed.Engine.TypedSubstitutions > 30, $"{typed.Engine.TypedSubstitutions} typed");
    }

    private const string Synthetic = """
        <!DOCTYPE html>
        <html><head><style>
        :root { --n: 2; --len: 10px; --ang: 30deg; --expr: atan2(-1, 1); --sum: 1 + 2; --pct: 50%; --em: 2em; --kw: inherit;
                --nan: acos(2); --rad: 1rad; --nested: var(--len); font-size: 10px; }
        @keyframes spin { from { transform: rotate(0deg); } to { transform: rotate(90deg); } }
        .field { position: relative; width: 300px; height: 100px; --cx: 150px; --cy: 50px; }
        .arrow { width: 18px; height: 4px; transform-origin: calc(var(--len) + 2px) 50%;
                 transform: rotate(atan2(calc(var(--cy) - var(--y)), calc(var(--cx) - var(--x)))); }
        .arrow::after { content: ""; width: 0; border-left: 8px solid; }
        .arrow.reads::after { width: calc(var(--len) * var(--n)); }
        .a { transform: rotate(calc(var(--ang) * var(--n))) translate(calc(var(--len) * 2), 1em); }
        .b { transform: rotate(calc(var(--expr) * 2)) scale(calc(var(--n) / 4), calc(var(--sum) * 2)); }
        .c { transform: rotate(calc(var(--missing, 15deg) + 1deg)) skewX(calc(var(--rad) / 2)); }
        .d { transform: rotate(calc(var(--missing) + 1deg)); width: calc(var(--len) * 1deg); }
        .e { width: calc(var(--len) * var(--n)); height: calc(var(--pct) + 4px); margin-left: calc(var(--em) + 1px); }
        .f { width: calc(var(--kw) * 1px); transform: rotate(calc(var(--nan) * 1)); letter-spacing: calc(var(--len) * -1); }
        .g { transform: rotate(calc(var(--nested) * 0 + 5deg)); line-height: calc(var(--n) * 1.5); }
        .h { transform: rotate(var(--ang)); border-left: calc(var(--n) * 1px) solid; }
        .i { transform: rotate(calc(var(--ang) * 3)) !important; }
        .j { transform: var(--kw); width: var(--missing, inherit); }
        .k { transform: rotate(calc(var(--ang)*2)); animation: spin 1s linear infinite; }
        .l { width: calc(var(--n) * var(--len)); }
        .l > .m { width: inherit; transform: inherit; }
        </style></head>
        <body>
        <div class="field">
        <div class="arrow" style="--x: 30px; --y: 15px"></div><div class="arrow reads" style="--x: 90px; --y: 15px"></div>
        <div class="arrow" style="--x: 150px; --y: 45px"></div><div class="arrow" style="--x: 270px; --y: 75px"></div>
        </div>
        <div class="a"><p class="b">b</p><p class="c">c</p></div>
        <div class="d"></div><div class="e"></div><div class="f"></div><div class="g"></div><div class="h"></div>
        <div class="i" style="transform: rotate(calc(var(--ang) * 4))"></div><div class="j"></div><div class="k"></div>
        <div class="l a"><div class="m"></div><div class="m b"></div></div>
        </body></html>
        """;

    /// <summary>
    /// Each round's custom properties: on the root, the field and a container, as style attributes; numbers, lengths and
    /// angles, expressions, sums that only text substitution reads right, percentages, relative lengths, keywords, nested
    /// var()s and none at all.
    /// </summary>
    private static readonly (string Root, string Field, string Container)[] Rounds =
    [
        ("--n: 3; --ang: 45deg", "--cx: 50px; --cy: 45px", "--len: 4px"),
        ("--n: 1.5; --ang: 1rad", "--cx: 250px; --cy: 5px", "--len: 2em"),
        ("--n: 1 + 1; --ang: calc(10deg * 2)", "--cx: 250px; --cy: 5px", "--len: 7px; --n: 4"),
        ("--n: 2; --ang: inherit", "--cx: 30px", "--len: 25%"),
        ("--n: atan2(1, 1); --ang: 10deg", "--cx: 150px; --cy: 50px", "--len: var(--n)"),
        ("--n: -2; --ang: -0.25turn", "--cx: 0; --cy: 0", ""),
        ("--n: 3; --ang: 45deg", "--cx: 50px; --cy: 45px", "--len: 4px"),
    ];

    /// <summary>
    /// The synthetic page typed and as text, with an animation's clock in step: the same styles after each round of
    /// custom properties and at frames of the animation of a transform driven by them.
    /// </summary>
    [Fact]
    public void TypedSubstitutionChangesNothingOnASyntheticPage()
    {
        long now = 0;
        var runs = new (Document Document, DocumentView View)[2];
        for (int r = 0; r < 2; r++)
        {
            bool typed = r == 1;
            runs[r] = HitTestTests.Page(Synthetic, v =>
            {
                v.Style.UseTypedSubstitution = typed;
                v.Animations.Clock = () => now;
            });
            runs[r].View.Update(400, 300);
        }
        AssertSameStyles(runs[0].Document, runs[1].Document, "loaded");
        int round = 0;
        foreach ((string root, string field, string container) in Rounds)
        {
            now += 130;
            foreach ((Document document, DocumentView view) in runs)
            {
                int style = document.Atoms.Intern("style");
                Set(document.DocumentElement!, root);
                Set(StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).First(e => e.HasClass("field")), field);
                Set(StyleTests.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).First(e => e.HasClass("a")), container);
                view.Update(400, 300);

                void Set(Element element, string text)
                {
                    if (text.Length == 0)
                        element.RemoveAttribute(style);
                    else
                        element.SetAttribute(style, new string(text.AsSpan()));
                }
            }
            AssertSameStyles(runs[0].Document, runs[1].Document, $"round {round++}");
        }
        Assert.Equal(0, runs[0].View.Style.TypedSubstitutions);
        Assert.True(runs[1].View.Style.TypedSubstitutions > 50, $"{runs[1].View.Style.TypedSubstitutions} typed");
    }

    /// <summary>
    /// A change of custom properties alone, warm: a typed value that is a length allocates nothing, a transform only its new
    /// value, and one that comes out the same nothing; a pseudo-element reading no custom property keeps its style.
    /// </summary>
    [Fact]
    public void ACustomPropertyChangeAllocatesAtMostTheNewValues()
    {
        const int Count = 500;
        var markup = new System.Text.StringBuilder("""
            <!DOCTYPE html><html><head><style>
            .w { width: calc(var(--x) * var(--k)); }
            .t { transform: rotate(atan2(calc(var(--cy) - var(--y)), calc(var(--cx) - var(--x)))); }
            .t::after { content: ""; width: 4px; }
            </style></head><body>
            """);
        foreach (string kind in new[] { "w", "t" })
        {
            markup.Append($"<div id=\"{kind}\" style=\"--k: 1; --cx: 0px; --cy: 0px\">");
            for (int i = 0; i < Count; i++)
                markup.Append($"<div class=\"{kind}\" style=\"--x: {i}px; --y: {i % 7}px\"></div>");
            markup.Append("</div>");
        }
        markup.Append("</body></html>");
        (Document document, DocumentView view) = HitTestTests.Page(markup.ToString());
        view.Update(400, 300);
        int style = document.Atoms.Intern("style");
        StyleEngine engine = view.Style;
        Element widths = HitTestTests.ById(document, "w"), turns = HitTestTests.ById(document, "t");
        List<Element> arrows = StyleTests.Elements(turns, "t").Select(e => e.Element).Where(e => e.HasClass("t")).ToList();

        (long Substitution, long Style, int Typed) Change(Element element, string text)
        {
            StylePhases before = engine.Phases;
            int typed = engine.TypedSubstitutions;
            element.SetAttribute(style, text);
            view.Update(400, 300);
            return ((engine.Phases - before).Substitution.Bytes, view.StyleBytes, engine.TypedSubstitutions - typed);
        }

        for (int warm = 0; warm < 2; warm++)
        {
            Change(widths, "--k: 2; --cx: 0px; --cy: 0px");
            Change(widths, "--k: 1; --cx: 0px; --cy: 0px");
            Change(turns, "--k: 1; --cx: 50px; --cy: 9px");
            Change(turns, "--k: 1; --cx: 0px; --cy: 0px");
        }
        (long substituted, _, int typed) = Change(widths, "--k: 3; --cx: 0px; --cy: 0px");
        Assert.Equal(Count, typed);
        Assert.Equal(0, substituted);

        ComputedStyle after = arrows[0].AfterStyle!;
        (substituted, long styled, typed) = Change(turns, "--k: 1; --cx: 70px; --cy: 3px");
        Assert.Equal(Count, typed);
        Assert.True(substituted <= Count * 160L, $"{substituted / Count} B a transform");
        Assert.Same(after, arrows[0].AfterStyle);

        // The same angles from other custom properties: the transforms stay.
        TransformList kept = (TransformList)arrows[5].Style![CssProperty.Transform].Data;
        (substituted, _, typed) = Change(turns, "--k: 5; --cx: 70px; --cy: 3px");
        Assert.Equal(Count, typed);
        Assert.Equal(0, substituted);
        Assert.Same(kept, arrows[5].Style![CssProperty.Transform].Data);
        Assert.True(styled > 0);
    }
}
