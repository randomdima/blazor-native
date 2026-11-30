using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>Transitions and animations (Interaction-Plan.md U3.6): parsing, timing, interpolation and the frames they ask for.</summary>
[Collection(TextPorts.Collection)]
public class AnimationTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        #fade { width: 100px; height: 20px; background-color: #ff0000; transition: background-color 1s linear, width 2s ease-in 0.5s; }
        #fade.on { background-color: #0000ff; width: 300px; }
        @keyframes pulse { from { opacity: 0 } 50% { opacity: 0.8 } to { opacity: 1 } }
        @keyframes tint { to { color: #00ff00 } }
        #pulse { height: 10px; animation: pulse 2s linear 2 alternate; }
        #held { height: 10px; animation: pulse 1s linear 1s both; }
        #parent { animation: tint 1s linear forwards; color: #000000; }
        </style></head>
        <body><div id="fade"></div><div id="pulse"></div><div id="held"></div><div id="parent"><p id="child">text</p></div></body></html>
        """;

    private static (Document Document, DocumentView View, Func<long, long> Advance) Setup()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page(Markup, view => view.Animations.Clock = () => now);
        return (document, view, ms => now += ms);
    }

    private static Element Id(Document d, string id) => HitTestTests.ById(d, id);

    [Fact]
    public void TheShorthandsExpandIntoListsAndKeyframesParse()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse("a { transition: color 200ms, width 1s steps(4, jump-start) 100ms; animation: spin 3s infinite reverse both; } "
                                                  + "@keyframes spin { from, 50% { opacity: 0 } to { opacity: 1; animation-duration: 9s } } b { transition-duration: -1s }",
            "test.css", CssOrigin.Author, atoms, diagnostics);
        CssDeclaration[] declarations = sheet.Rules[0].Declarations;
        ValueList durations = (ValueList)declarations.Single(d => d.Property == CssProperty.TransitionDuration).Value.Data!;
        Assert.Equal([0.2f, 1f], durations.Items.Select(i => i.Number));
        ValueList timings = (ValueList)declarations.Single(d => d.Property == CssProperty.TransitionTimingFunction).Value.Data!;
        Assert.Equal(new TimingFunction(true, 0, 0, 0, 0, 4, CssKeywords.JumpStart), timings.Items[1].Data);
        ValueList counts = (ValueList)declarations.Single(d => d.Property == CssProperty.AnimationIterationCount).Value.Data!;
        Assert.True(counts.Items[0].IsKeyword(CssKeywords.Infinite));
        Assert.Equal(atoms.Intern("spin"), ((ValueList)declarations.Single(d => d.Property == CssProperty.AnimationName).Value.Data!).Items[0].Keyword);
        Keyframes spin = Assert.Single(sheet.Keyframes);
        Assert.Equal([0f, 0.5f, 1f], spin.Frames.Select(f => f.Offset));
        Assert.Single(spin.Frames[2].Declarations);                     // animation-duration inside a keyframe is ignored
        Assert.Contains("a negative time is not allowed here", diagnostics[0].ToString());
    }

    [Fact]
    public void AnElementRemovedWhileAnimatedStopsAskingForFrames()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        Element pulse = Id(document, "pulse"), fade = Id(document, "fade");
        fade.SetAttribute(document.Atoms.Intern("class"), "on");
        advance(100);
        view.Update(400, 300);
        int animated = view.Animations.Count;
        pulse.Parent!.RemoveChild(pulse);                               // its animation runs 4 s
        fade.Parent!.RemoveChild(fade);                                 // its transitions 2.5 s
        advance(16);
        view.Update(400, 300);
        Assert.Equal(animated - 2, view.Animations.Count);
        advance(2000);                                                  // what is left has ended
        view.Update(400, 300);
        Assert.False(view.Animations.NeedsFrames);
    }

    [Fact]
    public void ATransitionItemNamingAShorthandBecomesOneItemPerLonghand()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = CssStyleSheet.Parse("a { transition: border-color 150ms ease-in, opacity 1s; }", "test.css", CssOrigin.Author, atoms, diagnostics);
        Assert.Equal(0, diagnostics.Count);
        CssDeclaration[] declarations = sheet.Rules[0].Declarations;
        ValueList properties = (ValueList)declarations.Single(d => d.Property == CssProperty.TransitionProperty).Value.Data!;
        Assert.Equal([CssProperty.BorderTopColor, CssProperty.BorderRightColor, CssProperty.BorderBottomColor, CssProperty.BorderLeftColor, CssProperty.Opacity],
            properties.Items.Select(i => (CssProperty)(int)i.Number));
        ValueList durations = (ValueList)declarations.Single(d => d.Property == CssProperty.TransitionDuration).Value.Data!;
        Assert.Equal([0.15f, 0.15f, 0.15f, 0.15f, 1f], durations.Items.Select(i => i.Number));
    }

    [Fact]
    public void EasingFunctionsGiveTheirCurves()
    {
        Assert.Equal(0.8024f, Animation.Easing.Apply(CssValue.FromKeyword(CssKeywords.Ease), 0.5f), 3);
        Assert.Equal(0.5f, Animation.Easing.Apply(CssValue.FromKeyword(CssKeywords.Linear), 0.5f));
        Assert.Equal(0.25f, Animation.Easing.Apply(CssValue.Timing(new TimingFunction(true, 0, 0, 0, 0, 4, CssKeywords.End)), 0.3f));
        Assert.Equal(0.5f, Animation.Easing.Apply(CssValue.Timing(new TimingFunction(true, 0, 0, 0, 0, 4, CssKeywords.JumpStart)), 0.3f));
    }

    [Fact]
    public void ATransitionRunsFromTheOldValueToTheNewAndEnds()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        Element fade = Id(document, "fade");
        fade.SetAttribute(document.Atoms.Intern("class"), "on");
        view.Update(400, 300);
        Assert.True(view.NeedsFrames);
        Assert.Equal(0xFF0000FFu, fade.Style!.BackgroundColor.Rgba);       // starts where it was
        advance(500);
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));        // the colour moves, the width waits out its delay
        Assert.Equal(0x800080FFu, fade.Style!.BackgroundColor.Rgba);
        Assert.Equal(100, fade.Style.Width.Number);
        advance(1000);
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));          // 1 of 2 s into the width's ease-in
        Assert.Equal(0x0000FFFFu, fade.Style!.BackgroundColor.Rgba);
        Assert.InRange(fade.Style.Width.Number, 100 + 200 * 0.25f, 100 + 200 * 0.4f);
        advance(1500);
        view.Update(400, 300);
        Assert.Equal(300, fade.Style!.Width.Number);
        advance(5000);                                                   // the page's animations end too (or hold)
        view.Update(400, 300);
        Assert.False(view.NeedsFrames);
        Assert.Equal(ViewChange.None, view.Update(400, 300));
    }

    [Fact]
    public void AnAnimationAlternatesThenEndsAndFillModesHoldItsEnds()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        Element pulse = Id(document, "pulse"), held = Id(document, "held");
        view.Update(400, 300);
        Assert.Equal(0, pulse.Style!.Opacity.Number);
        Assert.Equal(0, held.Style!.Opacity.Number);                    // in its delay, filling backwards
        advance(500);
        view.Update(400, 300);
        Assert.Equal(0.4f, pulse.Style!.Opacity.Number, 3);              // a quarter through: half of the first half
        advance(2000);
        view.Update(400, 300);
        Assert.Equal(0.9f, pulse.Style!.Opacity.Number, 3);              // the second iteration runs backwards from 1
        Assert.Equal(1f, held.Style!.Opacity.Number, 3);                // 1.5 s past its delay: its end, held (both)
        advance(2000);
        view.Update(400, 300);
        Assert.Equal(1, pulse.Style!.Opacity.Number);                    // ended, fill none: the cascade's value
        Assert.Equal(1, held.Style!.Opacity.Number);
        Assert.False(view.NeedsFrames);
    }

    [Fact]
    public void AnAnimatedInheritedValueReachesTheDescendants()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        view.Update(400, 300);
        advance(500);
        view.Update(400, 300);
        Assert.Equal(0x008000FFu, Id(document, "child").Style!.Color.Rgba & 0xFFFFFFFF);
        advance(1000);
        view.Update(400, 300);
        Assert.Equal(0x00FF00FFu, Id(document, "child").Style!.Color.Rgba);  // forwards: it stays
    }

    /// <summary>
    /// S52 (Performance-Plan.md P2): children that declare a property in the group their parent animates (text-align beside an animated
    /// color, an em margin and a font-style under an animated font-size) take the parent's value on every frame, not a
    /// cached style keyed on the parent's group, which the animator rewrites in place.
    /// </summary>
    [Fact]
    public void AChildDeclaringInItsParentsAnimatedGroupFollowsItEveryFrame()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>
            @keyframes tint { to { color: #00ff00 } }
            @keyframes grow { to { font-size: 32px } }
            #tint { color: #000000; animation: tint 1s linear forwards; }
            #tint p { text-align: center; }
            #grow { font-size: 16px; animation: grow 1s linear forwards; }
            #grow p { font-style: italic; margin-left: 1em; }
            </style></head>
            <body><div id="tint"><p id="a">a</p><p id="b">b</p></div><div id="grow"><p id="c">c</p></div></body></html>
            """, v => v.Animations.Clock = () => now);
        view.Update(400, 300);
        var seen = new List<string>();
        for (int frame = 1; frame <= 4; frame++)
        {
            now = frame * 200;
            view.Update(400, 300);
            uint color = Id(document, "tint").Style!.Color.Rgba;
            float size = Id(document, "grow").Style!.FontSize;
            seen.Add($"{now} ms: tint {color:X8}, a {Id(document, "a").Style!.Color.Rgba:X8}, b {Id(document, "b").Style!.Color.Rgba:X8}; "
                     + $"grow {size}, c {Id(document, "c").Style!.FontSize} with margin {Id(document, "c").Style![CssProperty.MarginLeft].Number}");
            Assert.True(color != 0x000000FFu && size > 16, seen[^1]);
            Assert.True(Id(document, "a").Style!.Color.Rgba == color && Id(document, "b").Style!.Color.Rgba == color, string.Join("\n", seen));
            Assert.True(Id(document, "c").Style!.FontSize == size && Id(document, "c").Style![CssProperty.MarginLeft].Number == size, string.Join("\n", seen));
        }
    }

    /// <summary>
    /// A grandchild declaring in the animated group, under a child that takes the group whole: the frame restyles the
    /// child alone (Performance-Plan.md P3), whose style object stays the same, holding the animated group; the grandchild
    /// must still follow. It kept the first frame's colour when a same style ended the descent.
    /// </summary>
    [Fact]
    public void AGrandchildDeclaringInItsAncestorsAnimatedGroupFollowsItEveryFrame()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>
            @keyframes tint { to { color: #00ff00 } }
            #tint { color: #000000; animation: tint 1s linear forwards; }
            #tint p { text-align: center; }
            </style></head>
            <body><div id="tint"><div id="between"><p id="a">a</p></div></div></body></html>
            """, v => v.Animations.Clock = () => now);
        view.Update(400, 300);
        for (int frame = 1; frame <= 4; frame++)
        {
            now = frame * 200;
            view.Update(400, 300);
            uint color = Id(document, "tint").Style!.Color.Rgba;
            Assert.True(color != 0x000000FFu);
            Assert.Equal(color, Id(document, "a").Style!.Color.Rgba);
        }
    }

    /// <summary>
    /// A child that takes a non-inherited animated property with <c>inherit</c> follows it every frame, as Chromium's
    /// does (S54): it kept the value of its last restyle until the animation ended.
    /// </summary>
    [Fact]
    public void AChildInheritingANonInheritedAnimatedPropertyFollowsItEveryFrame()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>
            @keyframes grow { to { width: 300px } }
            #grow { width: 100px; animation: grow 1s linear forwards; }
            #grow > div { width: inherit; height: 10px; }
            </style></head>
            <body><div id="grow"><div id="child"></div><p id="other">o</p></div></body></html>
            """, v => v.Animations.Clock = () => now);
        view.Update(400, 300);
        int styled = view.Style.ElementsStyled;
        for (int frame = 1; frame <= 4; frame++)
        {
            now = frame * 200;
            view.Update(400, 300);
            float width = Id(document, "grow").Style!.Width.Number;
            Assert.True(width > 100);
            Assert.Equal(width, Id(document, "child").Style!.Width.Number);
        }
        Assert.Equal(styled + 4, view.Style.ElementsStyled);                     // the inheriting child each frame, not its sibling
    }

    /// <summary>A keyframe value with an object (a gradient) written into a group that held none keeps its object; it was lost, and paint threw.</summary>
    [Fact]
    public void AnAnimatedGradientOnAnElementWithoutOneKeepsItsValue()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>
            @keyframes g { from, to { background-image: linear-gradient(#ff0000, #0000ff) } }
            #box { width: 40px; height: 40px; animation: g 1s linear infinite; }
            </style></head>
            <body><div id="box"></div></body></html>
            """, v => v.Animations.Clock = () => now);
        now = 300;
        view.Update(400, 300);
        CssValue value = Id(document, "box").Style![CssProperty.BackgroundImage];
        Assert.Equal(CssValueKind.LinearGradient, value.Kind);
        Assert.Equal(2, ((LinearGradient)value.Data!).Stops.Length);
    }

    [Fact]
    public void AnAnimatedFrameAllocatesNothingOnceWarm()
    {
        (Document document, DocumentView view, Func<long, long> advance) = Setup();
        Id(document, "fade").SetAttribute(document.Atoms.Intern("class"), "x");
        Id(document, "held").RemoveAttribute(document.Atoms.Intern("id"));
        view.Update(400, 300);
        for (int i = 0; i < 20; i++)
        {
            advance(16);
            view.Update(400, 300);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            advance(16);
            view.Update(400, 300);
        }
        Assert.True(view.NeedsFrames);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ADelayOrAValueThatDoesNotMoveAsksForNoFrameUntilItCan()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>
            @keyframes tick { from { opacity: 0 } to { opacity: 1 } }
            #late { height: 10px; transition: opacity 1s linear 500ms; }
            #late.on { opacity: 0.5; }
            #tick { height: 10px; animation: tick 2s steps(2) 300ms infinite; }
            </style></head>
            <body><div id="late"></div><div id="tick"></div></body></html>
            """, v => v.Animations.Clock = () => now);
        view.Update(400, 300);
        Id(document, "late").SetAttribute(document.Atoms.Intern("class"), "on");
        view.Update(400, 300);
        Assert.True(view.NeedsFrames);
        Assert.Equal(300, view.Animations.NextFrameMilliseconds);             // the first delay's end
        now = 300;
        view.Update(400, 300);
        Assert.Equal(0, view.Animations.NextFrameMilliseconds);                // the first step's value is new
        now = 316;
        view.Update(400, 300);
        Assert.Equal(Animation.Animations.UnchangedFrameMilliseconds, view.Animations.NextFrameMilliseconds);   // the step holds
        now = 340;
        Assert.Equal(0, view.Animations.NextFrameMilliseconds);                // due again
        now = 500;
        view.Update(400, 300);
        Assert.Equal(16, view.Animations.NextFrameMilliseconds);               // the transition's delay ends at its from value
        now = 516;
        view.Update(400, 300);
        Assert.Equal(0, view.Animations.NextFrameMilliseconds);                // then it moves every frame
    }

    [Fact]
    public void AnImplicitNoneEndpointAllocatesNothingPerFrameOnceWarm()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>@keyframes slide { to { transform: translateX(40px) scale(2) } }
            #slide { width: 40px; height: 40px; background-color: #336699; animation: slide 2s linear infinite; }</style></head>
            <body><div id="slide"></div></body></html>
            """, v => v.Animations.Clock = () => now);
        for (int i = 0; i < 50; i++)
        {
            now += 16;
            view.Update(400, 300);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        int transformed = 0;
        for (int i = 0; i < 20; i++)
        {
            now += 16;
            transformed += view.Update(400, 300) == ViewChange.Transformed ? 1 : 0;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(20, transformed);
        float x = ((TransformList)Id(document, "slide").Style![CssProperty.Transform].Data!).Functions[0].Arguments[0].Number;
        Assert.Equal(40f * (70 * 16 % 2000) / 2000, x, 2);                     // from none: translateX(0) scale(1)
    }

    [Fact]
    public void ATransformTransitionsFunctionByFunctionAndOnlyRewritesItsMatrix()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>#slide { width: 50px; height: 50px; transition: transform 1s linear; } #slide.on { transform: translateX(100px) rotate(90deg); }</style></head>
            <body><div id="slide"></div></body></html>
            """, v => v.Animations.Clock = () => now);
        Element slide = Id(document, "slide");
        slide.SetAttribute(document.Atoms.Intern("class"), "on");
        view.Update(400, 300);
        now += 500;
        Assert.Equal(ViewChange.Transformed, view.Update(400, 300));      // a frame of the running transition (Performance-Plan.md P18)
        TransformFunction[] functions = ((TransformList)slide.Style![CssProperty.Transform].Data!).Functions;
        Assert.Equal(50, functions[0].Arguments[0].Number);            // none to the list: from its identity
        Assert.Equal(45, functions[1].Arguments[0].Number);
        Assert.Contains(view.List.Commands, c => c.Kind == Paint.DisplayCommandKind.PushTransform);
    }

    [Fact]
    public void ASpinningTransformAllocatesNothingPerFrameOnceWarm()
    {
        long now = 0;
        (Document document, DocumentView view) = HitTestTests.Page("""
            <!DOCTYPE html>
            <html><head><style>@keyframes spin { from { transform: rotate(0deg) } to { transform: rotate(360deg) } }
            #spin { width: 40px; height: 40px; background-color: #336699; animation: spin 2s linear infinite; }</style></head>
            <body><div id="spin">spin</div></body></html>
            """, v => v.Animations.Clock = () => now);
        for (int i = 0; i < 200; i++)
        {
            now += 16;
            view.Update(400, 300);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        int transformed = 0;
        for (int i = 0; i < 20; i++)
        {
            now += 16;
            transformed += view.Update(400, 300) == ViewChange.Transformed ? 1 : 0;     // no assertion inside: xunit's comparer allocates
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(20, transformed);
        float angle = ((TransformList)Id(document, "spin").Style![CssProperty.Transform].Data!).Functions[0].Arguments[0].Number;
        Assert.Equal(360f * (220 * 16 % 2000) / 2000, angle, 2);
    }
}
