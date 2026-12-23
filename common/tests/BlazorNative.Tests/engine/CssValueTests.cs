using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Parsing;

namespace BlazorNative.Tests;

/// <summary>The property registry, typed values, shorthands and stylesheets of U1's subset (UI-Engine-Plan.md §4.4).</summary>
[Collection(TextPorts.Collection)]
public class CssValueTests
{
    private readonly AtomTable _atoms = new AtomTable();

    private (CssDeclaration[] Declarations, Diagnostics Diagnostics) Declarations(string css)
    {
        var diagnostics = new Diagnostics();
        return (CssStyleSheet.ParseStyleAttribute(css, "style", _atoms, diagnostics), diagnostics);
    }

    /// <summary>The declarations of <paramref name="css"/> as "property=value" in order, failing on any diagnostic.</summary>
    private string Values(string css)
    {
        (CssDeclaration[] declarations, Diagnostics diagnostics) = Declarations(css);
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        return string.Join(" ", declarations.Select(d => $"{CssProperties.Name(d.Property)}={Show(d.Value)}"));
    }

    private string Show(CssValue value) => value.Kind switch
    {
        CssValueKind.Keyword => _atoms.Name(value.Keyword),
        CssValueKind.FontFamilies => string.Join(",", ((FontFamily[])value.Data!).Select(f => f.IsGeneric ? "<" + f.Name + ">" : f.Name)),
        CssValueKind.LinearGradient => Gradient((LinearGradient)value.Data!),
        CssValueKind.Sum => $"{value.Number}px+{value.Percent}%",
        CssValueKind.Calc => "calc",
        CssValueKind.Content => string.Join("+", ((ContentList)value.Data!).Parts.Select(p => p.Attribute != AtomTable.None ? $"attr({_atoms.Name(p.Attribute)})" : $"'{p.Text}'")),
        CssValueKind.Shadow => string.Join(",", ((ShadowList)value.Data!).Shadows.Select(s =>
            $"{(s.Inset ? "inset " : "")}{Show(s.OffsetX)} {Show(s.OffsetY)} {Show(s.Blur)} {Show(s.Spread)} {Show(s.Color)}")),
        CssValueKind.List => string.Join(" ", ((ValueList)value.Data!).Items.Select(Show)),
        CssValueKind.Time => $"{value.Number}s",
        CssValueKind.Timing => "timing",
        CssValueKind.Cursor => string.Join(",", ((CursorList)value.Data!).Images.Select(i => $"url({i.Url})" + (i.HasHotSpot ? $" {i.HotX} {i.HotY}" : "")))
                               + "," + _atoms.Name(((CursorList)value.Data!).Fallback),
        _ => value.ToString(),
    };

    private string Gradient(LinearGradient g)
        => $"lg({(g.Corner != GradientCorner.None ? g.Corner.ToString() : g.AngleDegrees + "deg")}|{string.Join("|", g.Stops.Select(s => Show(s.Color) + (s.Position.Kind == CssValueKind.None ? "" : " " + Show(s.Position))))})";

    [Fact]
    public void EveryInitialValueParsesWithItsOwnGrammar()
    {
        for (int i = 0; i < CssProperties.Count; i++)
        {
            var property = (CssProperty)i;
            (CssDeclaration[] declarations, Diagnostics diagnostics) = Declarations($"{CssProperties.Name(property)}: {CssProperties.InitialText(property)}");
            Assert.True(diagnostics.Count == 0, $"{CssProperties.Name(property)}: {(diagnostics.Count > 0 ? diagnostics[0].ToString() : "")}");
            Assert.Equal(property, Assert.Single(declarations).Property);
        }
        Assert.True(CssProperties.IsInherited(CssProperty.Color) && !CssProperties.IsInherited(CssProperty.MarginTop));
        Assert.Equal(CssGroup.Flex, CssProperties.Group(CssProperty.FlexGrow));
    }

    [Theory]
    [InlineData("width: 120px; height: 50%; margin-left: -1.5em; top: 2rem; left: 10vw; bottom: 0; min-height: 5vh",
                "width=120px height=50% margin-left=-1.5em top=2rem left=10vw bottom=0px min-height=5vh")]
    [InlineData("width: auto; max-width: none; z-index: -3; order: 2; flex-grow: 0.5; opacity: 50%; line-height: 1.5",
                "width=auto max-width=none z-index=-3 order=2 flex-grow=0.5 opacity=0.5 line-height=1.5")]
    [InlineData("display: INLINE-block; position: absolute; white-space: pre; vertical-align: -2px; border-top-width: thick",
                "display=inline-block position=absolute white-space=pre vertical-align=-2px border-top-width=thick")]
    [InlineData("color: #F00; background-color: #11223344; border-top-color: #abcd; text-decoration-color: rebeccapurple",
                "color=#ff0000ff background-color=#11223344 border-top-color=#aabbccdd text-decoration-color=#663399ff")]
    [InlineData("color: rgb(255, 128, 0); background-color: rgb(100% 0% 0% / 25%); border-top-color: rgba(0,0,255,.5)",
                "color=#ff8000ff background-color=#ff000040 border-top-color=#0000ff80")]
    [InlineData("color: hsl(120, 100%, 25%); background-color: hsl(0.5turn 50% 50%); border-top-color: transparent; text-decoration-color: currentColor",
                "color=#008000ff background-color=#40bfbfff border-top-color=#00000000 text-decoration-color=currentcolor")]
    [InlineData("font-family: \"Liberation Sans\", Liberation Mono, sans-serif; font-weight: 700; font-size: x-large",
                "font-family=Liberation Sans,Liberation Mono,<sans-serif> font-weight=700 font-size=x-large")]
    [InlineData("text-decoration-line: underline line-through; flex-basis: content; row-gap: normal",
                "text-decoration-line=5 flex-basis=content row-gap=normal")]
    [InlineData("background-image: linear-gradient(to right, #1f4e79, #00a3ad 80%)",
                "background-image=lg(90deg|#1f4e79ff|#00a3adff 80%)")]
    [InlineData("background-image: linear-gradient(45deg, red 0 20px, blue)",
                "background-image=lg(45deg|#ff0000ff 0px|#ff0000ff 20px|#0000ffff)")]
    [InlineData("background-image: linear-gradient(to top left, red, blue)", "background-image=lg(TopLeft|#ff0000ff|#0000ffff)")]
    [InlineData("box-shadow: 1px 2px", "box-shadow=1px 2px 0px 0px currentcolor")]
    [InlineData("width: calc(100px * 3 / 2); height: calc(50% - 50%); line-height: calc(1.5 * 2)", "width=150px height=0px line-height=3")]
    [InlineData("width: calc(100% - 40px); left: calc((100% + 10px) / 2)", "width=-40px+100% left=5px+50%")]
    [InlineData("width: min(200px, 10px * 30); max-width: clamp(10px, 5px, 20px)", "width=200px max-width=10px")]
    [InlineData("width: calc(50% + 2em); margin-left: max(1rem, 2px)", "width=calc margin-left=calc")]
    [InlineData("content: \"\\201C\" attr(data-tip) \")\"", "content='“'+attr(data-tip)+')'")]
    [InlineData("content: none", "content=none")]
    [InlineData("cursor: not-allowed", "cursor=not-allowed")]
    [InlineData("cursor: url(bn-cursor:tab) 3 4, url(\"hand.png\"), Pointer", "cursor=url(bn-cursor:tab) 3 4,url(hand.png),pointer")]
    [InlineData("cursor: url(bn-cursor:tab), auto", "cursor=url(bn-cursor:tab),auto")]
    [InlineData("box-shadow: red 0 -2px 4px, inset 1em 0 0 3px rgba(0, 0, 0, 0.5)", "box-shadow=0px -2px 4px 0px #ff0000ff,inset 1em 0px 0px 3px #00000080")]
    [InlineData("box-shadow: 1px 2px 3px blue inset", "box-shadow=inset 1px 2px 3px 0px #0000ffff")]
    // Review-Plan Q4, each against Chromium 158's computed values: a centre before the keyword naming its axis, math in a
    // shadow's lengths, a name as a string, negative delays.
    [InlineData("transform-origin: center left; object-position: center right", "transform-origin=0% 50% object-position=100% 50%")]
    [InlineData("transform-origin: center top; object-position: bottom left", "transform-origin=50% 0% object-position=0% 100%")]
    [InlineData("transform-origin: 10px top; object-position: right", "transform-origin=10px 0% object-position=100% 50%")]
    [InlineData("box-shadow: calc(1px + 2px) min(4px, 5px) calc(1em) red", "box-shadow=3px 4px calc 0px #ff0000ff")]
    [InlineData("animation-name: \"spin\", x", "animation-name=spin x")]
    [InlineData("transition-delay: -1s; animation-delay: -2s, 1s", "transition-delay=-1s animation-delay=-2s 1s")]
    public void LonghandsParseIntoTypedValues(string css, string expected) => Assert.Equal(expected, Values(css));

    [Theory]
    [InlineData("margin: 1px 2px 3px", "margin-top=1px margin-right=2px margin-bottom=3px margin-left=2px")]
    [InlineData("padding: 4px", "padding-top=4px padding-right=4px padding-bottom=4px padding-left=4px")]
    [InlineData("border-radius: 1px 2px", "border-top-left-radius=1px border-top-right-radius=2px border-bottom-right-radius=1px border-bottom-left-radius=2px")]
    [InlineData("border-top: solid 2px #000", "border-top-width=2px border-top-style=solid border-top-color=#000000ff")]
    [InlineData("border-left: dashed", "border-left-width=initial border-left-style=dashed border-left-color=initial")]
    [InlineData("overflow: hidden; gap: 4px 8px", "overflow-x=hidden overflow-y=hidden row-gap=4px column-gap=8px")]
    [InlineData("flex: 1", "flex-grow=1 flex-shrink=1 flex-basis=0px")]
    [InlineData("flex: 2 3 10%", "flex-grow=2 flex-shrink=3 flex-basis=10%")]
    [InlineData("flex: none", "flex-grow=0 flex-shrink=0 flex-basis=auto")]
    [InlineData("flex: 30px", "flex-grow=1 flex-shrink=1 flex-basis=30px")]
    [InlineData("flex: 100px 2", "flex-grow=2 flex-shrink=1 flex-basis=100px")]
    [InlineData("flex: 10% 2 3", "flex-grow=2 flex-shrink=3 flex-basis=10%")]
    [InlineData("animation: \"spin\" 1s -0.5s",
                "animation-name=spin animation-duration=1s animation-timing-function=ease animation-delay=-0.5s animation-iteration-count=1 animation-direction=normal animation-fill-mode=none")]
    [InlineData("flex-flow: wrap column", "flex-direction=column flex-wrap=wrap")]
    [InlineData("background: linear-gradient(red, blue) #fff", "background-color=#ffffffff background-image=lg(180deg|#ff0000ff|#0000ffff) " + InitialLayer)]
    [InlineData("background: url(x.png) no-repeat 1rem/1.8rem, #b32121",
                "background-color=#b32121ff background-image=url(x.png) none background-position-x=1rem 0% background-position-y=50% 0% "
                + "background-size=1.8rem auto auto auto background-repeat=no-repeat no-repeat repeat repeat background-attachment=scroll scroll "
                + "background-origin=padding-box padding-box background-clip=border-box border-box")]
    [InlineData("background: transparent url(\"a.svg\") center/1em auto no-repeat",
                "background-color=#00000000 background-image=url(a.svg) background-position-x=50% background-position-y=50% background-size=1em auto "
                + "background-repeat=no-repeat no-repeat background-attachment=scroll background-origin=padding-box background-clip=border-box")]
    [InlineData("background: linear-gradient(red, blue) 0 0 / 50% 50% padding-box content-box, url(b.png) right 10px top fixed repeat-y",
                "background-color=initial background-image=lg(180deg|#ff0000ff|#0000ffff) url(b.png) background-position-x=0px -10px+100% background-position-y=0px 0% "
                + "background-size=50% 50% auto auto background-repeat=repeat repeat no-repeat repeat background-attachment=scroll fixed "
                + "background-origin=padding-box padding-box background-clip=content-box border-box")]
    [InlineData("background-position: right 10px bottom 30%, center, left top 4px", "background-position-x=-10px+100% 50% 0% background-position-y=70% 50% 4px")]
    [InlineData("background-repeat: repeat-x, space round; background-size: cover, 20px; background-position-x: right 1em",
                "background-repeat=repeat no-repeat space round background-size=cover auto 20px auto background-position-x=calc")]
    [InlineData("text-decoration: underline red", "text-decoration-line=1 text-decoration-color=#ff0000ff")]
    [InlineData("text-decoration: overline red underline", "text-decoration-line=3 text-decoration-color=#ff0000ff")]
    [InlineData("font: italic bold 14px/1.5 \"Liberation Mono\", monospace",
                "font-style=italic font-weight=bold font-size=14px line-height=1.5 font-family=Liberation Mono,<monospace>")]
    [InlineData("font: 12px sans-serif", "font-style=initial font-weight=initial font-size=12px line-height=initial font-family=<sans-serif>")]
    public void ShorthandsExpandIntoTheirLonghands(string css, string expected) => Assert.Equal(expected, Values(css));

    /// <summary>What the background shorthand sets a layer's lists to when it names only an image and a colour.</summary>
    private const string InitialLayer = "background-position-x=0% background-position-y=0% background-size=auto auto background-repeat=repeat repeat "
                                        + "background-attachment=scroll background-origin=padding-box background-clip=border-box";

    /// <summary>A background's colour belongs to its last layer; a layer has one image and one position (CSS Backgrounds 3 §3.10).</summary>
    [Theory]
    [InlineData("background: red, url(a.png)")]
    [InlineData("background: url(a.png) url(b.png)")]
    [InlineData("background: url(a.png) / 10px")]
    [InlineData("background-position: left 10px top 5px 3px")]
    [InlineData("background-size: cover 10px")]
    public void InvalidBackgroundsAreDropped(string css)
    {
        (CssDeclaration[] declarations, Diagnostics diagnostics) = Declarations(css);
        Assert.Empty(declarations);
        Assert.Equal(1, diagnostics.Count);
    }

    [Fact]
    public void BorderSetsEverySide()
    {
        string values = Values("border: 1px solid #d1d5db");
        Assert.Equal(12, values.Split(' ').Length);
        Assert.Contains("border-left-color=#d1d5dbff", values);
        Assert.Contains("border-bottom-style=solid", values);
    }

    [Fact]
    public void VarAndWideKeywordsWaitForTheCascade()
    {
        (CssDeclaration[] declarations, _) = Declarations("--accent: #2e6da4 ; color: var(--accent); margin: 0 var(--gap, 4px); width: inherit; height: unset; top: initial");
        Assert.True(declarations[0].IsCustom);
        Assert.Equal("--accent", _atoms.Name(declarations[0].CustomName));
        Assert.Equal("#2e6da4", declarations[0].CustomText);
        Assert.Equal(CssValueKind.Unresolved, declarations[1].Value.Kind);
        Assert.Equal("var(--accent)", ((UnresolvedValue)declarations[1].Value.Data!).Text);
        var margin = declarations.Where(d => d.Property is CssProperty.MarginTop or CssProperty.MarginLeft).ToArray();
        Assert.Equal(2, margin.Length);
        Assert.All(margin, d => Assert.Equal(CssProperties.FindShorthand("margin"), ((UnresolvedValue)d.Value.Data!).Shorthand));
        Assert.Equal([CssValueKind.Inherit, CssValueKind.Unset, CssValueKind.Initial], declarations[^3..].Select(d => d.Value.Kind));
    }

    [Theory]
    [InlineData("width: -4px", "style:1:8: warning: invalid value for 'width': a negative value is not allowed here; ignored")]
    [InlineData("width: 10pt", "style:1:8: warning: invalid value for 'width': the unit 'pt' is not supported (px, em, rem, vw, vh, ch, ex); ignored")]
    [InlineData("display: ruby", "style:1:10: warning: invalid value for 'display': 'ruby' is not a valid keyword here; ignored")]
    [InlineData("box-shadow: 1px 2px -3px red", "style:1:21: warning: invalid value for 'box-shadow': a shadow's blur cannot be negative; ignored")]
    [InlineData("box-shadow: 1px red 2px", "style:1:21: warning: invalid value for 'box-shadow': a shadow's lengths are written together; ignored")]
    [InlineData("box-shadow: 1px", "style:1:13: warning: invalid value for 'box-shadow': a shadow needs at least its two offsets; ignored")]
    [InlineData("box-shadow: 1px 2px, , 3px 4px", "style:1:22: warning: invalid value for 'box-shadow': a shadow is missing; ignored")]
    [InlineData("content: counter(n)", "style:1:10: warning: invalid value for 'content': content is strings and attr(name), or normal or none (counters, quotes and images are not supported); ignored")]
    [InlineData("width: calc(10px * 2px)", "style:1:8: warning: invalid value for 'width': the math function's types do not fit together (a length times a length, a division by a length, a number plus a length, sin() of a length, atan2() of two types); ignored")]
    [InlineData("width: calc(10px -5px)", "style:1:18: warning: invalid value for 'width': unexpected in 'calc()'; ignored")]
    [InlineData("width: min(50%, 100px)", "style:1:8: warning: invalid value for 'width': min(), max() and clamp() of percentages are not supported; ignored")]
    [InlineData("width: calc(1 + 2)", "style:1:8: warning: invalid value for 'width': the math function must come to a length or percentage here; ignored")]
    [InlineData("border-top-width: calc(10%)", "style:1:19: warning: invalid value for 'border-top-width': the math function must come to a length here; ignored")]
    [InlineData("text-shadow: none", "style:1:1: warning: 'text-shadow' is not a property the engine supports (Design.md §3.4); ignored")]
    [InlineData("flex: 1 100px 2", "style:1:15: warning: invalid value for 'flex': flex is none, auto, or a grow factor, a shrink factor and a basis; ignored")]
    [InlineData("animation-timing-function: steps(1, jump-none)", "style:1:28: warning: invalid value for 'animation-timing-function': steps() with jump-none takes at least two steps; ignored")]
    [InlineData("transform-origin: left right", "style:1:24: warning: invalid value for 'transform-origin': two positions are x then y, or keywords of both axes in either order; ignored")]
    [InlineData("transform-origin: top 10px", "style:1:23: warning: invalid value for 'transform-origin': two positions are x then y, or keywords of both axes in either order; ignored")]
    [InlineData("animation-duration: -1s", "style:1:21: warning: invalid value for 'animation-duration': a negative time is not allowed here; ignored")]
    [InlineData("transition: color -1s", "style:1:19: warning: invalid value for 'transition': a negative time is not allowed here; ignored")]
    [InlineData("color: #12345", "style:1:8: warning: invalid value for 'color': a hex colour has 3, 4, 6 or 8 digits; ignored")]
    [InlineData("margin: 1px 2px 3px 4px 5px", "style:1:25: warning: invalid value for 'margin': one to four values; ignored")]
    [InlineData("border: 1px 2px", "style:1:13: warning: invalid value for 'border': '2px' fits none of the shorthand's properties, or one given twice; ignored")]
    [InlineData("text-decoration: underline underline", "style:1:28: warning: invalid value for 'text-decoration': 'underline' fits none of the shorthand's properties, or one given twice; ignored")]
    [InlineData("background-image: linear-gradient(red)", "style:1:19: warning: invalid value for 'background-image': a gradient needs two colour stops; ignored")]
    [InlineData("cursor: url(bn-cursor:a)", "style:1:9: warning: invalid value for 'cursor': a cursor ends with a keyword, after any url() images; ignored")]
    [InlineData("cursor: url(a.png) 1, auto", "style:1:9: warning: invalid value for 'cursor': a cursor image is url() and an optional hot spot (two numbers), followed by a comma; ignored")]
    [InlineData("cursor: url(a.png) -1 0, auto", "style:1:20: warning: invalid value for 'cursor': a cursor's hot spot is two numbers, not negative; ignored")]
    [InlineData("cursor: pointer, auto", "style:1:9: warning: invalid value for 'cursor': a cursor image is url() and an optional hot spot (two numbers), followed by a comma; ignored")]
    [InlineData("cursor: zoom-in", "style:1:9: warning: invalid value for 'cursor': 'zoom-in' is not a valid keyword here; ignored")]
    public void InvalidValuesAreDroppedWithAReason(string css, string message)
    {
        (CssDeclaration[] declarations, Diagnostics diagnostics) = Declarations(css);
        Assert.Empty(declarations);
        Assert.Equal(message, diagnostics[0].ToString());
    }

    /// <summary>The transform's functions as "name(arguments)", each angle in degrees to four places.</summary>
    private string Transform(string css)
    {
        (CssDeclaration[] declarations, Diagnostics diagnostics) = Declarations("transform: " + css);
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        return string.Join(" ", ((TransformList)Assert.Single(declarations).Value.Data!).Functions.Select(f =>
            $"{f.Kind}({string.Join(",", f.Arguments.Select(a => a.Kind == CssValueKind.Calc ? "calc" : Math.Round(a.Number, 4).ToString(System.Globalization.CultureInfo.InvariantCulture)))})"));
    }

    // Values from Chromium 158's getComputedStyle (1-engine/common/tests/reference/pages/26-trig.html and a probe of the cases below).
    [Theory]
    [InlineData("rotate(atan2(1, 1))", "Rotate(45)")]
    [InlineData("rotate(atan2(-3px, -4px))", "Rotate(-143.1301)")]
    [InlineData("rotate(atan2(1deg, 0.5turn))", "Rotate(0.3183)")]
    [InlineData("rotate(calc(45deg + 0.25turn))", "Rotate(135)")]
    [InlineData("rotate(calc(pi * 1rad))", "Rotate(180)")]
    [InlineData("rotate(calc(100grad - 0deg))", "Rotate(90)")]
    [InlineData("rotate(asin(0.5)) rotate(acos(0.5)) rotate(atan(1))", "Rotate(30) Rotate(60) Rotate(45)")]
    [InlineData("rotate(acos(2))", "Rotate(0)")]                                       // NaN, taken as 0
    [InlineData("rotate(calc(E * 10deg))", "Rotate(27.1828)")]
    [InlineData("rotate(min(10deg, 0.1turn)) rotate(clamp(0deg, 2rad, 90deg)) rotate(max(-1turn, -2rad))", "Rotate(10) Rotate(90) Rotate(-114.5916)")]
    [InlineData("rotate(calc(sin(90deg) * 1deg)) rotate(calc(cos(pi / 3) * 60deg)) rotate(calc(tan(45deg) * 1deg))", "Rotate(1) Rotate(30) Rotate(1)")]
    [InlineData("skew(atan(1), -10deg) skewX(calc(0.125turn)) skewY(asin(-0.5))", "Skew(45,-10) SkewX(45) SkewY(-30)")]
    [InlineData("scale(cos(60deg), calc(2 * sin(30deg)))", "Scale(0.5,1)")]
    [InlineData("rotate(atan2(1em, 10px)) rotate(calc(1rad * sin(atan2(1vw, 1px))))", "Rotate(calc) Rotate(calc)")]
    public void AnglesTakeMathFunctionsAndTrigonometry(string css, string expected) => Assert.Equal(expected, Transform(css));

    [Theory]
    [InlineData("width: calc(100px * sin(30deg)); line-height: cos(0)", "width=50px line-height=1")]
    [InlineData("background-image: linear-gradient(calc(90deg + 45deg), red, blue)", "background-image=lg(135deg|#ff0000ff|#0000ffff)")]
    [InlineData("background-image: linear-gradient(atan2(1, 0), red, blue)", "background-image=lg(90deg|#ff0000ff|#0000ffff)")]
    [InlineData("color: hsl(calc(60deg * 2) 100% 50%); background-color: hsl(calc(240) 100% 50%)", "color=#00ff00ff background-color=#0000ffff")]
    public void TrigonometryFeedsLengthsNumbersGradientsAndHues(string css, string expected) => Assert.Equal(expected, Values(css));

    [Theory]
    [InlineData("transform: rotate(atan2(10%, 20%))", "style:1:19: warning: invalid value for 'transform': a percentage cannot be an argument of atan2() (Chromium refuses it too); ignored")]
    [InlineData("transform: rotate(atan2(1px, 1))", "style:1:19: warning: invalid value for 'transform': the math function's types do not fit together (a length times a length, a division by a length, a number plus a length, sin() of a length, atan2() of two types); ignored")]
    [InlineData("transform: rotate(tan(45deg))", "style:1:19: warning: invalid value for 'transform': the math function must come to an angle here; ignored")]
    [InlineData("transform: rotate(calc(10))", "style:1:19: warning: invalid value for 'transform': the math function must come to an angle here; ignored")]
    [InlineData("transform: rotate(sin(1deg, 2deg))", "style:1:27: warning: invalid value for 'transform': unexpected in 'sin()'; ignored")]
    [InlineData("transform: rotate(atan2(1deg))", "style:1:29: warning: invalid value for 'transform': atan2() takes two arguments; ignored")]
    [InlineData("transform: rotate(calc(infinity * 1deg))", "style:1:24: warning: invalid value for 'transform': a number, length, percentage, angle, e, pi or math function was expected; ignored")]
    [InlineData("width: calc(10px + 1deg)", "style:1:8: warning: invalid value for 'width': the math function's types do not fit together (a length times a length, a division by a length, a number plus a length, sin() of a length, atan2() of two types); ignored")]
    [InlineData("background-image: linear-gradient(atan2(1em, 1px), red, blue)", "style:1:35: warning: invalid value for 'background-image': an angle here cannot hold em, rem, vw or vh (Tech-Debt E9); ignored")]
    public void MisfitAnglesAreDroppedWithAReason(string css, string message) => InvalidValuesAreDroppedWithAReason(css, message);

    /// <summary>Angles kept for the computed-value step: relative lengths in atan2(), and var()s substituted into one.</summary>
    [Fact]
    public void RelativeLengthsAndVarsInAnAngleResolveWhenComputed()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse("""
            <html><head><style>
            div { font-size: 10px; }
            #a { transform: rotate(atan2(1em, 10px)); }
            #b { --x: 3px; --y: 4px; transform: rotate(atan2(calc(var(--y) - 1px), var(--x))) skewX(calc(var(--t) * 1turn)); --t: 0.125; }
            #c { --x: 1px; transform: rotate(atan2(var(--x), 1)); }
            </style></head><body><div id="a"></div><div id="b"></div><div id="c"></div></body></html>
            """, "trig.html", atoms, diagnostics)!;
        Element head = document.DocumentElement!.FirstElementChild!;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics), CssStyleSheet.Parse(((TextNode)head.FirstElementChild!.FirstChild!).Data, "trig.html", CssOrigin.Author, atoms, diagnostics) };
        new Style.StyleEngine(atoms, sheets, 400, 300, diagnostics).Style(document);
        Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics));
        string Computed(string id)
        {
            CssValue value = document.GetElementById(id)!.Style![CssProperty.Transform];
            return value.Data is TransformList list
                ? string.Join(" ", list.Functions.Select(f => $"{f.Kind}({string.Join(",", f.Arguments.Select(a => $"{a.Kind}:{Math.Round(a.Number, 4)}"))})"))
                : atoms.Name(value.Keyword);
        }
        Assert.Equal("Rotate(Number:45)", Computed("a"));
        Assert.Equal("Rotate(Number:45) SkewX(Number:45)", Computed("b"));
        Assert.Equal("none", Computed("c"));                       // atan2() of a length and a number: invalid at computed-value time
    }

    /// <summary>Evaluating a kept expression allocates nothing (Design.md §3.2): it runs in every restyle of its element.</summary>
    [Fact]
    public void EvaluatingAnExpressionAllocatesNothing()
    {
        (CssDeclaration[] declarations, _) = Declarations("transform: rotate(calc(atan2(1em, min(10px, 2rem, 3vw)) + asin(sin(clamp(0deg, atan2(1vh, 1px), 1turn)))))");
        var node = (CalcNode)((TransformList)declarations[0].Value.Data!).Functions[0].Arguments[0].Data!;
        var basis = new CalcBasis(10, 16, 800, 600);
        CalcResult? result = null;
        for (int i = 0; i < 100; i++)
            result = node.Evaluate(basis);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            result = node.Evaluate(basis);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(CalcType.Angle, result!.Value.Type);
        Assert.Equal(45 + Math.Atan2(6, 1) * 180 / Math.PI, result.Value.Value, 3);      // 1em = 10px, 1vh = 6px
    }

    /// <summary>
    /// A gradient's stops in relative units resolve when computed, calc() among them (left to the painter as NaN before
    /// Review-Plan Q4; Chromium 158 computes 20px), and a gradient with nothing to resolve is the declared object.
    /// </summary>
    [Fact]
    public void GradientStopsResolveWhenComputedAndAPlainGradientIsKept()
    {
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse("""
            <html><head><style>
            div { font-size: 10px; }
            #a { background-image: linear-gradient(red calc(1em + 10px), blue 2em, green calc(50% + 1rem)); }
            #b { background-image: linear-gradient(red 10%, blue 20px); }
            </style></head><body><div id="a"></div><div id="b"></div></body></html>
            """, "gradient.html", _atoms, diagnostics)!;
        Element head = document.DocumentElement!.FirstElementChild!;
        CssStyleSheet author = CssStyleSheet.Parse(((TextNode)head.FirstElementChild!.FirstChild!).Data, "gradient.html", CssOrigin.Author, _atoms, diagnostics);
        new Style.StyleEngine(_atoms, [UserAgentStyleSheet.Parse(_atoms, diagnostics), author], 400, 300, diagnostics).Style(document);
        Assert.True(diagnostics.Count == 0, string.Join("\n", diagnostics));
        var a = (LinearGradient)document.GetElementById("a")!.Style![CssProperty.BackgroundImage].Data!;
        Assert.Equal(["20px", "20px", "16px+50%"], a.Stops.Select(s => Show(s.Position)));
        Assert.Same(author.Rules[2].Declarations[0].Value.Data, document.GetElementById("b")!.Style![CssProperty.BackgroundImage].Data);
    }

    /// <summary>
    /// <c>@keyframes</c> as the sheet's syntax consumed it (Review-Plan Q4; it was parsed again from a substring): diagnostics
    /// at their places in the sheet, a keyframe with an invalid selector dropped with a warning, and an !important
    /// declaration ignored, as CSS Animations 1 §4 says and Chromium 158 does.
    /// </summary>
    [Fact]
    public void KeyframesAreReadFromTheSheetsSyntaxAndReportedWhereTheyStand()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse(
            "a { }\n@keyframes k {\n  from { opacity: 0; width: 2pt }\n  150%, to { opacity: 1 }\n  foo { height: 1px }\n  to { color: red; opacity: 1 !important }\n  @media all { }\n}",
            "page.css", CssOrigin.Author, _atoms, diagnostics);
        Keyframes k = Assert.Single(sheet.Keyframes);
        Assert.Equal([0f, 1f], k.Frames.Select(f => f.Offset));
        Assert.Equal([CssProperty.Opacity], k.Frames[0].Declarations.Select(d => d.Property));
        Assert.Equal([CssProperty.Color], k.Frames[1].Declarations.Select(d => d.Property));
        Assert.Equal(
            ["page.css:3:29: warning: invalid value for 'width': the unit 'pt' is not supported (px, em, rem, vw, vh, ch, ex); ignored",
             "page.css:4:3: warning: '150%' is not a keyframe selector (from, to or a percentage from 0% to 100%); the keyframe is dropped",
             "page.css:5:3: warning: 'foo' is not a keyframe selector (from, to or a percentage from 0% to 100%); the keyframe is dropped",
             "page.css:6:20: warning: !important in a keyframe: 'opacity' ignored",
             "page.css:7:3: warning: @media inside @keyframes; ignored"],
            Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString()));
    }

    [Fact]
    public void StyleSheetsKeepRulesInOrderAndReportWhatTheyDrop()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse("@page { p { } }\na:indeterminate { color: red }\n.a, #b > c { margin: 0; color: blue !important }\np { width: 1px }",
            "page.css", CssOrigin.Author, _atoms, diagnostics);
        Assert.Equal(2, sheet.Rules.Length);
        Assert.Equal([0, 1], sheet.Rules.Select(r => r.Order));
        Assert.Equal(2, sheet.Rules[0].Selectors.Length);
        Assert.Equal(5, sheet.Rules[0].Declarations.Length);
        Assert.True(sheet.Rules[0].Declarations[^1].Important);
        Assert.Equal("page.css:3:1", sheet.Rules[0].Location.ToString());
        Assert.Equal(
            ["page.css:1:1: warning: @page is not supported; ignored",
             "page.css:2:3: warning: ':indeterminate' is not a pseudo-class the engine knows; the rule is dropped"],
            Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString()));
    }

    [Fact]
    public void TheUserAgentStyleSheetIsInTheSubset()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = UserAgentStyleSheet.Parse(_atoms, diagnostics);
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        Assert.True(sheet.Rules.Length > 20);
        Assert.Equal(CssOrigin.UserAgent, sheet.Origin);
    }

    /// <summary>Every reference page's stylesheet is inside U1's subset: nothing in it is dropped.</summary>
    [Theory]
    [MemberData(nameof(ReferencePages.All), MemberType = typeof(ReferencePages))]
    public void ReferencePageStyleSheetsAreInTheSubset(string page)
    {
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(File.ReadAllText(Repository.ReferencePages(page + ".html")), page + ".html", _atoms, diagnostics)!;
        Element head = document.DocumentElement!.FirstElementChild!;
        for (Element element = head.FirstElementChild; element != null; element = element.NextElementSibling)
        {
            if (element.Tag == KnownAtoms.Style)
                CssStyleSheet.Parse(((TextNode)element.FirstChild!).Data, page + ".html <style>", CssOrigin.Author, _atoms, diagnostics);
        }
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
    }
}
