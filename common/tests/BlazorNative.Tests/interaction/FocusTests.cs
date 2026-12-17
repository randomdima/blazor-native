using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>Focus, activation and links (Interaction-Plan.md U3.2).</summary>
[Collection(TextPorts.Collection)]
public class FocusTests
{
    private const string Markup = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        .box { width: 100px; height: 20px; }
        #panel:focus-within { background-color: #eeeeee; }
        #fragment:target { color: #ff0000; }
        a:focus-visible { outline: 3px solid #00ff00; outline-offset: 2px; }
        a:link { color: #0000ff; }
        a:visited, #never { color: #800080; }
        </style></head>
        <body>
        <div id="panel"><a href="second.html" id="first">first</a> <button id="button">press</button></div>
        <div class="box" tabindex="2" id="two"></div><div class="box" tabindex="1" id="one"></div>
        <div class="box" tabindex="-1" id="minus"></div><div class="box" tabindex="0" id="zero"></div>
        <div style="display: none"><a href="hidden.html" id="hidden">hidden</a></div>
        <a href="#fragment" id="jump">jump</a><p id="fragment">target</p><span id="never">never</span>
        </body></html>
        """;

    private static (Document Document, DocumentView View, Interaction Interaction, List<UiEvent> Events, List<string> Navigations) Setup()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Markup);
        var interaction = new Interaction(view, view.Style);
        var events = new List<UiEvent>();
        var navigations = new List<string>();
        interaction.Dispatched += events.Add;
        interaction.NavigationRequested += navigations.Add;
        return (document, view, interaction, events, navigations);
    }

    private static Element Id(Document document, string id) => Tree.ById(document, id);

    [Fact]
    public void TabFollowsTabindexThenDocumentOrderAndSkipsWhatIsNotRendered()
    {
        (Document document, _, Interaction interaction, _, _) = Setup();
        var order = new List<string>();
        for (int i = 0; i < 7; i++)
        {
            interaction.KeyDown(UiKey.Tab, UiModifiers.None);
            order.Add(interaction.Focused == null ? "none" : document.Atoms.Name(interaction.Focused.Id));
        }
        Assert.Equal(["one", "two", "first", "button", "zero", "jump", "none"], order);
        interaction.KeyDown(UiKey.Tab, UiModifiers.Shift);
        Assert.Same(Id(document, "jump"), interaction.Focused);
        interaction.KeyDown(UiKey.Tab, UiModifiers.Shift);
        Assert.Same(Id(document, "zero"), interaction.Focused);
    }

    [Fact]
    public void KeyboardFocusShowsAndFocusWithinReachesTheAncestors()
    {
        (Document document, DocumentView view, Interaction interaction, _, _) = Setup();
        interaction.Focus(Id(document, "first"), visible: true);
        Element link = Id(document, "first"), panel = Id(document, "panel");
        Assert.True(link.State.HasFlag(ElementState.Focus | ElementState.FocusVisible));
        Assert.True(panel.State.HasFlag(ElementState.FocusWithin) && document.DocumentElement!.State.HasFlag(ElementState.FocusWithin));
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));              // the outline and the panel's background: no layout
        Assert.Equal(0xEEEEEEFFu, panel.Style.BackgroundColor.Rgba);
        Assert.Equal(3, link.Style.OutlineWidth.Number);
        Assert.Contains(view.List.Commands, c => c.Kind == Paint.DisplayCommandKind.Border && view.List.Borders[c.Index].TopColor == 0x00FF00FFu);

        interaction.Focus(Id(document, "zero"), visible: true);
        Assert.False(panel.State.HasFlag(ElementState.FocusWithin));
        Assert.False(link.State.HasFlag(ElementState.Focus));
    }

    [Fact]
    public void APressFocusesTheNearestFocusableWithoutShowingIt()
    {
        (Document document, DocumentView view, Interaction interaction, _, _) = Setup();
        Layout.LayoutRect box = view.Layout.BoxOf(Id(document, "two"));
        interaction.PointerDown(Interaction.PrimaryButton, box.X / 64 + 2, box.Y / 64 + 2);
        Assert.Same(Id(document, "two"), interaction.Focused);
        Assert.False(Id(document, "two").State.HasFlag(ElementState.FocusVisible));
        interaction.PointerUp(Interaction.PrimaryButton, box.X / 64 + 2, box.Y / 64 + 2);
        interaction.PointerDown(Interaction.PrimaryButton, 390, 290);          // the canvas: nothing focusable, so the focus goes
        Assert.Null(interaction.Focused);
    }

    [Fact]
    public void LinksAreFollowedByClickOrEnterAndFragmentsSetTheTarget()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events, List<string> navigations) = Setup();
        Layout.LayoutRect first = view.Layout.BoxOf(Id(document, "first"));
        interaction.PointerDown(Interaction.PrimaryButton, first.X / 64 + 2, first.Y / 64 + 4);
        interaction.PointerUp(Interaction.PrimaryButton, first.X / 64 + 2, first.Y / 64 + 4);
        Assert.Equal(["second.html"], navigations);

        interaction.Focus(Id(document, "jump"), visible: true);
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Assert.Single(navigations);                                          // a fragment of this document: no load
        Assert.Same(Id(document, "fragment"), interaction.Target);
        view.Update(400, 300);
        Assert.Equal(0xFF0000FFu, Id(document, "fragment").Style.Color.Rgba);

        events.Clear();
        interaction.Focus(Id(document, "button"), visible: true);
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        Assert.DoesNotContain(events, e => e.Type == UiEventType.Click);
        interaction.KeyUp(UiKey.Space, UiModifiers.None);
        Assert.Contains(events, e => e.Type == UiEventType.Click && e.Target == Id(document, "button"));
    }

    [Fact]
    public void LinksMatchAnyLinkAndNothingIsVisited()
    {
        (Document document, _, _, _, _) = Setup();
        Assert.Equal(0x0000FFFFu, Id(document, "first").Style.Color.Rgba);
        Assert.Equal(0x800080FFu, Id(document, "never").Style.Color.Rgba);       // a list naming :visited keeps its other selectors
    }

    [Fact]
    public void AFocusedElementThatIsRemovedLosesTheFocus()
    {
        (Document document, _, Interaction interaction, _, _) = Setup();
        Element button = Id(document, "button");
        interaction.Focus(button, visible: true);
        button.Parent!.RemoveChild(button);
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Same(Id(document, "one"), interaction.Focused);        // Tab starts again from the start
    }

    [Fact]
    public void RemovingTheFocusedElementLeavesNoFocusStateOnItOrItsFormerAncestors()
    {
        (Document document, DocumentView view, Interaction interaction, List<UiEvent> events, _) = Setup();
        Element button = Id(document, "button"), panel = Id(document, "panel"), root = document.DocumentElement!;
        interaction.Focus(button, visible: true);
        view.Update(400, 300);
        panel.RemoveChild(button);
        view.Update(400, 300);
        interaction.PointerMove(1, 1);                                  // any input runs the fix-up; focus goes to none
        Assert.Null(interaction.Focused);
        Assert.False(panel.State.HasFlag(ElementState.FocusWithin));
        Assert.False(root.State.HasFlag(ElementState.FocusWithin));
        Assert.Equal(default, button.State & (ElementState.Focus | ElementState.FocusVisible | ElementState.FocusWithin));
        view.Update(400, 300);
        Assert.NotEqual(0xEEEEEEFFu, panel.Style.BackgroundColor.Rgba);

        panel.AppendChild(button);
        view.Update(400, 300);
        Assert.False(button.State.HasFlag(ElementState.Focus) || panel.State.HasFlag(ElementState.FocusWithin));
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Same(Id(document, "one"), interaction.Focused);
        Assert.True(root.State.HasFlag(ElementState.FocusWithin));
        Assert.False(panel.State.HasFlag(ElementState.FocusWithin));

        interaction.Focus(button, visible: true);
        panel.RemoveChild(button);
        events.Clear();
        interaction.Focus(Id(document, "zero"), visible: true);         // focus from code, with no input between
        Assert.False(panel.State.HasFlag(ElementState.FocusWithin));
        Assert.True(Id(document, "zero").State.HasFlag(ElementState.Focus) && root.State.HasFlag(ElementState.FocusWithin));
        Assert.DoesNotContain(events, e => e.Type == UiEventType.Blur);  // HTML's removing steps fire no blur
    }

    [Fact]
    public void TabFromOutsideTheOrderGoesOnInTreeOrder()
    {
        (Document document, _, Interaction interaction, _, _) = Setup();
        Assert.True(interaction.RequestFocus(Id(document, "minus")));    // tabindex -1: focusable, not in the order
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Same(Id(document, "zero"), interaction.Focused);         // the first after it in tree order
        interaction.RequestFocus(Id(document, "minus"));
        interaction.KeyDown(UiKey.Tab, UiModifiers.Shift);
        Assert.Same(Id(document, "one"), interaction.Focused);          // the last before it in tree order, whatever its tabindex (HTML §6.6.3, DOM)
    }

    [Fact]
    public void SpaceActivatesOnlyWhatItWentDownOnUnprevented()
    {
        (Document document, _, Interaction interaction, _, _) = Setup();
        Element button = Id(document, "button");
        int clicks = 0;
        button.AddEventListener(UiEventType.Click, _ => clicks++);
        void Prevent(UiEventArgs e) => e.PreventDefault();
        button.AddEventListener(UiEventType.KeyDown, Prevent);
        interaction.Focus(button, visible: true);
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        interaction.KeyUp(UiKey.Space, UiModifiers.None);
        Assert.Equal(0, clicks);                                        // its keydown was prevented
        button.RemoveEventListener(UiEventType.KeyDown, Prevent);

        interaction.Focus(Id(document, "zero"), visible: true);
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        interaction.Focus(button, visible: true);
        interaction.KeyUp(UiKey.Space, UiModifiers.None);
        Assert.Equal(0, clicks);                                        // it went down elsewhere

        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        button.Parent!.RemoveChild(button);
        interaction.KeyUp(UiKey.Space, UiModifiers.None);
        Assert.Equal(0, clicks);                                        // removed in between
        Assert.Null(interaction.Focused);

        Id(document, "panel").AppendChild(button);
        interaction.Focus(button, visible: true);
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        interaction.KeyUp(UiKey.Space, UiModifiers.None);
        Assert.Equal(1, clicks);
    }

    [Fact]
    public void AFragmentTargetInternsNoName()
    {
        (Document document, _, Interaction interaction, _, _) = Setup();
        int atoms = document.Atoms.Count;
        interaction.SetTarget("no-such-element");
        Assert.Equal(atoms, document.Atoms.Count);
        interaction.SetTarget("fragment");
        Assert.True(Id(document, "fragment").State.HasFlag(ElementState.Target));
    }

    [Fact]
    public void TheCaretStopsBlinkingInARemovedField()
    {
        (Document document, DocumentView view, Interaction interaction, _, _) = Setup();
        Element field = document.CreateElement("input");
        Id(document, "panel").AppendChild(field);
        view.Update(400, 300);
        interaction.Focus(field, visible: true);
        Assert.True(interaction.Tick() > 0);
        field.Parent!.RemoveChild(field);
        Assert.Equal(-1, interaction.Tick());
        Assert.Null(interaction.Focused);
    }

    [Fact]
    public void TabFindsElementsMadeSinceTheLastFrame()
    {
        (Document document, DocumentView view, Interaction interaction, _, _) = Setup();
        Element made = document.CreateElement("button");
        made.SetAttribute("id", "made");
        made.TextContent = "new";
        document.DocumentElement!.FirstElementChild!.NextElementSibling!.AppendChild(made);   // the end of the body, no frame since
        interaction.Focus(Id(document, "jump"), visible: true);
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Same(made, interaction.Focused);
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));     // laid out already: the frame paints it
    }

    /// <summary>
    /// Code's focus, blur and scroll calls are reported (what a web mirror repeats in its viewers, Web-Mirror-Plan.md WM2),
    /// whether they moved anything or not; the engine's own focusing and scrolling (Tab, a fragment link) are not.
    /// </summary>
    [Fact]
    public void CodesFocusBlurAndScrollCallsAreReportedAndInputIsNot()
    {
        (Document document, DocumentView view, Interaction interaction, _, _) = Setup();
        view.Update(400, 300);
        var calls = new List<string>();
        interaction.Called += (call, element, flag) => calls.Add($"{call} {document.Atoms.Name(element.Id)} {flag}");
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        interaction.Focus(Id(document, "jump"), visible: true);
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);            // the fragment: :target, scrolled to
        Assert.Empty(calls);

        Assert.True(interaction.RequestFocus(Id(document, "zero"), preventScroll: true));
        Assert.False(interaction.RequestFocus(Id(document, "never")));  // not focusable: reported all the same
        interaction.Blur(Id(document, "zero"));
        interaction.ScrollIntoView(Id(document, "fragment"), start: true);
        Element removed = Id(document, "never");
        removed.Parent!.RemoveChild(removed);
        interaction.Blur(removed);
        Assert.Equal(["Focus zero True", "Focus never False", "Blur zero False", "ScrollIntoView fragment True"], calls);
    }

    /// <summary>
    /// Focus from code reaches an element with a box of no size (an editor's hidden text area, as Chromium focuses it) but not
    /// a hidden one; a key's release carries the character it typed, for the page's <c>keyup</c> (Web-Pages-Plan WE25).
    /// </summary>
    [Fact]
    public void AnEmptyBoxTakesTheFocusAHiddenOneDoesNotAndKeyUpCarriesItsText()
    {
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>body { margin: 0; } #area { width: 0; height: 0; padding: 0; border: 0; } #ghost { visibility: hidden; }</style></head>
            <body><textarea id="area"></textarea><button id="ghost">ghost</button><button id="gone" style="display: none">gone</button></body></html>
            """);
        var interaction = new Interaction(view, view.Style);
        Assert.True(interaction.RequestFocus(Id(document, "area")));
        Assert.False(interaction.RequestFocus(Id(document, "ghost")));
        Assert.False(interaction.RequestFocus(Id(document, "gone")));
        Assert.Same(Id(document, "area"), interaction.Focused);

        var keys = new KeyHost();
        document.EventHost = keys;
        interaction.KeyDown(UiKey.Other, UiModifiers.None, 'q');
        interaction.KeyUp(UiKey.Other, UiModifiers.None, 'q');
        Assert.Equal(["KeyDown q", "Input \\0", "KeyUp q"], keys.Seen);
        Assert.Equal("q", FormControl.Of(Id(document, "area"))!.Value);
    }

    private sealed class KeyHost : IDocumentEventHost
    {
        public readonly List<string> Seen = new List<string>();

        public void Dispatch(UiEventArgs e) => Seen.Add($"{e.Type} {(e.Text == 0 ? "\\0" : char.ConvertFromUtf32(e.Text))}");
    }
}
