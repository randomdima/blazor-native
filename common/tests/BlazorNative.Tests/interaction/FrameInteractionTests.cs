using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;

namespace BlazorNative.Tests;

/// <summary>
/// Input and focus across frames (Mirror-Plan.md N2; Embedding-Requirements.md ER3–ER5, ER9, ER30). The orders pinned here
/// are Chromium 158's, recorded through the DevTools protocol on the same pages (Engineering-Notes.md, Frames' input): the
/// mouse family Chromium fires beside each pointer event is the engine's one event, so only the pointer names are listed.
/// </summary>
[Collection(TextPorts.Collection)]
public class FrameInteractionTests
{
    private const string Host = """
        <!DOCTYPE html>
        <html><head><style>
        html, body { margin: 0; }
        body { height: 2000px; }
        button { position: absolute; width: 100px; height: 50px; }
        iframe { position: absolute; }
        #a { left: 0; top: 0; }
        #c { left: 0; top: 300px; }
        #d { left: 0; top: 400px; }
        #f { left: 200px; top: 0; width: 300px; height: 200px; border: 10px solid #808080; padding: 5px; }
        #g { left: 200px; top: 300px; width: 100px; height: 50px; }
        </style></head><body>
        <button id="a">A</button>
        <iframe id="f" src="inner.html"></iframe>
        <button id="c">C</button>
        <iframe id="g" src="empty.html"></iframe>
        <button id="d">D</button>
        </body></html>
        """;

    private const string Inner = """
        <!DOCTYPE html>
        <html><head><style>
        html, body { margin: 0; }
        body { height: 600px; }
        #b { margin: 20px; width: 100px; height: 60px; background-color: #ffcccc; cursor: pointer; }
        #s { width: 120px; height: 60px; overflow: auto; margin: 0 20px; }
        #s div { height: 200px; }
        </style></head><body>
        <div id="b"><span id="bs">B</span></div>
        <input id="i1" value="hello world"><button id="n1">N1</button>
        <div id="s" tabindex="-1"><div>scroll</div></div>
        <button id="n2">N2</button>
        </body></html>
        """;

    private const string Empty = """
        <!DOCTYPE html>
        <html><head><style>html, body { margin: 0; }</style></head><body><p id="ep">no focusables</p></body></html>
        """;

    /// <summary>The content box's origin of <c>#f</c> in the host: 200 + 10 border + 5 padding.</summary>
    private const int Inside = 215;

    private sealed class Page
    {
        public Document Document;
        public DocumentView View;
        public Document InnerDocument;
        public Interaction Interaction;
        public readonly List<string> Log = [];
        public readonly List<UiEvent> Events = [];

        public DocumentView Nested(string id) => View.Frames.ViewOf(Element(id))!;
        public Element Element(string id) => Tree.ById(Document, id);
        public Element In(string id) => Tree.ById(InnerDocument, id);
        public void Update() => View.Update(800, 600);

        public string Name(Element e)
        {
            string doc = e.Document == Document ? "host" : e.Document == InnerDocument ? "in" : "empty";
            string id = e.GetAttribute(KnownAtoms.Id);
            return $"{doc}:{EventName(_type)}@{(string.IsNullOrEmpty(id) ? e.Document.Atoms.Name(e.Tag) : id)}";
        }

        private UiEventType _type;

        public void Record(UiEvent e)
        {
            _type = e.Type;
            Events.Add(e);
            Log.Add(Name(e.Target));
        }

        /// <summary>The events since the last call, those <paramref name="keep"/> chooses.</summary>
        public string[] Take(Func<UiEventType, bool> keep = null)
        {
            string[] taken = Events.Select((e, i) => (e, i)).Where(p => keep == null || keep(p.e.Type)).Select(p => Log[p.i]).ToArray();
            Log.Clear();
            Events.Clear();
            return taken;
        }
    }

    private static string EventName(UiEventType type) => type switch
    {
        UiEventType.PointerMove => "pointermove",
        UiEventType.PointerDown => "pointerdown",
        UiEventType.PointerUp => "pointerup",
        UiEventType.PointerOver => "pointerover",
        UiEventType.PointerOut => "pointerout",
        UiEventType.PointerEnter => "pointerenter",
        UiEventType.PointerLeave => "pointerleave",
        UiEventType.GotPointerCapture => "gotpointercapture",
        UiEventType.LostPointerCapture => "lostpointercapture",
        _ => type.ToString().ToLowerInvariant(),
    };

    private static bool Focusing(UiEventType t) => t is UiEventType.Focus or UiEventType.Blur or UiEventType.FocusIn or UiEventType.FocusOut or UiEventType.KeyDown;

    private static Page Load(string host = Host, Action<DocumentView> before = null)
    {
        var resources = new MemoryResources(new Dictionary<string, string> { ["inner.html"] = Inner, ["empty.html"] = Empty, ["inner2.html"] = Inner });
        (Document document, DocumentView view) = MarkupPage.Load(host, v =>
        {
            v.Frames.Resolver = DocumentLoader.Resolver("host.html", TextPorts.Vendored, resources, new Diagnostics());
            before?.Invoke(v);
        });
        var page = new Page { Document = document, View = view, Interaction = new Interaction(view, view.Style) };
        page.Update();
        page.InnerDocument = page.Nested("f").Document;
        page.Interaction.Dispatched += page.Record;
        return page;
    }

    [Fact]
    public void HoverCrossesTheFrameEdgesAsChromiumOrdersIt()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        string[] Move(int x, int y)
        {
            interaction.PointerMove(x, y);
            return page.Take();
        }

        Assert.Equal(["host:pointerover@a", "host:pointerenter@html", "host:pointerenter@body", "host:pointerenter@a", "host:pointermove@a"], Move(50, 25));
        Assert.Equal(["host:pointerout@a", "host:pointerleave@a", "host:pointerover@f", "host:pointerenter@f", "host:pointermove@f"], Move(205, 50));   // the border
        Assert.Equal(["host:pointermove@f"], Move(212, 50));                                                                                            // the padding
        Assert.Equal(["in:pointerover@html", "in:pointerenter@html", "in:pointermove@html"], Move(220, 20));
        Assert.Equal(["in:pointerout@html", "in:pointerover@b", "in:pointerenter@body", "in:pointerenter@b", "in:pointermove@b"], Move(250, 50));
        Assert.Equal(["in:pointermove@b"], Move(260, 55));
        Assert.Equal(["in:pointerout@b", "in:pointerleave@b", "in:pointerleave@body", "in:pointerleave@html",
            "host:pointerout@f", "host:pointerleave@f", "host:pointerover@c", "host:pointerenter@c", "host:pointermove@c"], Move(50, 325));
        Assert.Equal(["host:pointerout@c", "host:pointerleave@c", "host:pointerover@f", "host:pointerenter@f",
            "in:pointerover@b", "in:pointerenter@html", "in:pointerenter@body", "in:pointerenter@b", "in:pointermove@b"], Move(250, 50));
        Assert.Equal(["in:pointerout@b", "in:pointerleave@b", "in:pointerleave@body", "in:pointerleave@html",
            "host:pointerout@f", "host:pointerleave@f", "host:pointerover@a", "host:pointerenter@a", "host:pointermove@a"], Move(50, 25));
        Assert.Equal(["host:pointerout@a", "host:pointerleave@a", "host:pointerover@f", "host:pointerenter@f",
            "in:pointerover@html", "in:pointerenter@html", "in:pointermove@html"], Move(220, 20));
        Assert.Equal(["in:pointerout@html", "in:pointerleave@html", "host:pointermove@f"], Move(205, 50));
        Assert.Equal(["in:pointerover@b", "in:pointerenter@html", "in:pointerenter@body", "in:pointerenter@b", "in:pointermove@b"], Move(250, 50));
        interaction.PointerMove(700, 500);
        Assert.Equal((485.0, 485.0), (page.Events[0].X, page.Events[0].Y));                 // the nested out at the point in its viewport
        Assert.Equal(["in:pointerout@b", "in:pointerleave@b", "in:pointerleave@body", "in:pointerleave@html",
            "host:pointerout@f", "host:pointerleave@f", "host:pointerover@body", "host:pointermove@body"], page.Take());
    }

    [Fact]
    public void ThePointerReachesNestedElementsInTheirOwnCoordinatesAndCursor()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        interaction.PointerMove(260, 55);
        UiEvent move = page.Events[^1];
        Assert.Same(page.In("b"), move.Target);
        Assert.Equal((45.0, 40.0), (move.X, move.Y));
        Assert.Same(page.Element("f"), interaction.Hovered);
        Assert.Equal(CssKeywords.Pointer, interaction.Cursor);                              // the nested element's cursor
        interaction.PointerMove(212, 50);
        Assert.Equal(CssKeywords.Default, interaction.Cursor);

        // A hover change inside the frame restyles nothing in the host.
        interaction.PointerMove(220, 20);
        page.Update();
        interaction.PointerMove(250, 50);
        Assert.Equal(0, (int)(page.Document.Flags & NodeFlags.AnyDirty));
        Assert.True(page.In("b").State.HasFlag(ElementState.Hover));
        Assert.True(page.Element("f").State.HasFlag(ElementState.Hover));
    }

    [Fact]
    public void APressInsideKeepsThePointerUntilItsReleaseAndAPressOutsideDoesNotEnter()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        interaction.PointerMove(250, 50);
        page.Take();
        interaction.PointerDown(Interaction.PrimaryButton, 250, 50);
        Assert.Equal(["in:pointerdown@b"], page.Take(t => !Focusing(t)));
        Assert.True(page.Element("f").State.HasFlag(ElementState.Active));                  // the frame is active in the host
        Assert.Same(page.Element("f"), interaction.Focused);                                // its document took the focus
        Assert.Null(interaction.InnermostFocused);

        interaction.PointerMove(50, 325);                                                   // dragged out over C: still the frame's
        Assert.Equal(["in:pointerout@b", "in:pointerleave@b", "in:pointerleave@body", "in:pointerover@html", "in:pointermove@html"], page.Take());
        interaction.PointerMove(50, 25);
        Assert.Equal(["in:pointermove@html"], page.Take());
        interaction.PointerUp(Interaction.PrimaryButton, 50, 25);
        Assert.Equal(["in:pointerup@html", "in:click@html"], page.Take());
        Assert.False(page.Element("f").State.HasFlag(ElementState.Active));

        interaction.PointerMove(50, 325);
        Assert.Equal(["in:pointerout@html", "in:pointerleave@html", "host:pointerout@f", "host:pointerleave@f",
            "host:pointerover@c", "host:pointerenter@c", "host:pointermove@c"], page.Take());
        interaction.PointerDown(Interaction.PrimaryButton, 50, 325);
        Assert.Equal(["host:pointerdown@c", "host:focus@c", "host:focusin@c"], page.Take());
        interaction.PointerMove(250, 50);                                                   // pressed in the host: the host keeps the moves
        Assert.Equal(["host:pointerout@c", "host:pointerleave@c", "host:pointerover@f", "host:pointerenter@f", "host:pointermove@f"], page.Take());
        interaction.PointerUp(Interaction.PrimaryButton, 250, 50);                          // the release is the frame's; no click anywhere
        Assert.Equal(["in:pointerover@b", "in:pointerenter@html", "in:pointerenter@body", "in:pointerenter@b", "in:pointerup@b"], page.Take());
    }

    [Fact]
    public void PointerCaptureHoldsThePointerOutsideTheElementAndItsFrame()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        Interaction nested = page.View.Frames.InteractionOf(page.Element("f"))!;
        Element b = page.In("b");
        b.AddEventListener(UiEventType.PointerDown, _ => nested.SetPointerCapture(b));
        interaction.PointerMove(250, 50);
        page.Take();
        interaction.PointerDown(Interaction.PrimaryButton, 250, 50);
        Assert.True(nested.HasPointerCapture(b));
        Assert.Equal(["in:pointerdown@b"], page.Take(t => !Focusing(t)));
        interaction.PointerMove(50, 325);
        Assert.Equal((-165.0, 310.0), (page.Events[^1].X, page.Events[^1].Y));
        Assert.Equal(["in:gotpointercapture@b", "in:pointermove@b"], page.Take());
        interaction.PointerMove(790, 590);
        UiEvent outside = page.Events[0];
        Assert.Equal(["in:pointermove@b"], page.Take());
        Assert.Equal((575.0, 575.0), (outside.X, outside.Y));
        interaction.PointerUp(Interaction.PrimaryButton, 790, 590);
        Assert.Equal(["in:pointerup@b", "in:lostpointercapture@b", "in:click@b", "in:pointerout@b", "in:pointerleave@b",
            "in:pointerleave@body", "in:pointerover@html"], page.Take());
        Assert.False(nested.HasPointerCapture(b));

        // The host's own: a drag from A over the frame stays A's, and the frame's document sees nothing until the next move.
        Element a = page.Element("a");
        interaction.PointerMove(50, 25);
        page.Take();
        Assert.False(interaction.SetPointerCapture(a));                                     // no button down
        a.AddEventListener(UiEventType.PointerDown, _ => interaction.SetPointerCapture(a));
        interaction.PointerDown(Interaction.PrimaryButton, 50, 25);
        page.Take();
        interaction.PointerMove(250, 50);
        Assert.Equal(["host:gotpointercapture@a", "host:pointermove@a"], page.Take());
        interaction.PointerUp(Interaction.PrimaryButton, 250, 50);
        Assert.Equal(["host:pointerup@a", "host:lostpointercapture@a", "host:click@a", "host:pointerout@a", "host:pointerleave@a",
            "host:pointerover@f", "host:pointerenter@f"], page.Take());
        interaction.PointerMove(255, 50);
        Assert.Equal(["in:pointerover@b", "in:pointerenter@html", "in:pointerenter@body", "in:pointerenter@b", "in:pointermove@b"], page.Take());
    }

    [Fact]
    public void TabEntersAndLeavesFramesWithFocusAndBlurInEachDocumentAsChromium()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        interaction.PointerMove(50, 25);
        interaction.PointerDown(Interaction.PrimaryButton, 50, 25);
        interaction.PointerUp(Interaction.PrimaryButton, 50, 25);
        Assert.Equal(["host:focus@a", "host:focusin@a"], page.Take(Focusing));
        string[] Tab(bool back)
        {
            interaction.KeyDown(UiKey.Tab, back ? UiModifiers.Shift : UiModifiers.None);
            return page.Take(Focusing);
        }

        Assert.Equal(["host:keydown@a", "host:blur@a", "host:focusout@a", "in:focus@i1", "in:focusin@i1"], Tab(false));
        Assert.Same(page.Element("f"), interaction.Focused);                                // the host's activeElement is the frame
        Assert.Same(page.In("i1"), interaction.InnermostFocused);
        Assert.False(page.Element("f").State.HasFlag(ElementState.Focus));                  // matching neither :focus nor :focus-within, as Chromium's
        Assert.False(page.Element("f").State.HasFlag(ElementState.FocusWithin));
        Assert.False(page.Document.DocumentElement!.State.HasFlag(ElementState.FocusWithin));
        Assert.Equal((0, 11), (page.In("i1").Control!.SelectionStart, page.In("i1").Control!.SelectionEnd));
        Assert.Equal(["in:keydown@i1", "in:blur@i1", "in:focusout@i1", "in:focus@n1", "in:focusin@n1"], Tab(false));
        Assert.Equal(["in:keydown@n1", "in:blur@n1", "in:focusout@n1", "in:focus@n2", "in:focusin@n2"], Tab(false));
        Assert.Equal(["in:keydown@n2", "in:blur@n2", "in:focusout@n2", "host:focus@c", "host:focusin@c"], Tab(false));
        Assert.Equal(["host:keydown@c", "host:blur@c", "host:focusout@c"], Tab(false));         // into a document with nothing to focus
        Assert.Same(page.Element("g"), interaction.Focused);
        Assert.Null(interaction.InnermostFocused);
        Assert.Equal(["empty:keydown@body", "host:focus@d", "host:focusin@d"], Tab(false));     // keys with nothing focused go to its body
        Assert.Equal(["host:keydown@d", "host:blur@d", "host:focusout@d"], Tab(true));
        Assert.Equal(["empty:keydown@body", "host:focus@c", "host:focusin@c"], Tab(true));
        Assert.Equal(["host:keydown@c", "host:blur@c", "host:focusout@c", "in:focus@n2", "in:focusin@n2"], Tab(true));
        Assert.Equal(["in:keydown@n2", "in:blur@n2", "in:focusout@n2", "in:focus@n1", "in:focusin@n1"], Tab(true));
        Assert.Equal(["in:keydown@n1", "in:blur@n1", "in:focusout@n1", "in:focus@i1", "in:focusin@i1"], Tab(true));
        Assert.Equal(["in:keydown@i1", "in:blur@i1", "in:focusout@i1", "host:focus@a", "host:focusin@a"], Tab(true));
        Assert.Same(page.Element("a"), interaction.Focused);
        Assert.True(page.Document.DocumentElement!.State.HasFlag(ElementState.FocusWithin));
    }

    [Fact]
    public void PressesAndCodeMoveTheFocusBetweenDocumentsAsChromium()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        Interaction nested = page.View.Frames.InteractionOf(page.Element("f"))!;
        void Click(int x, int y)
        {
            interaction.PointerMove(x, y);
            interaction.PointerDown(Interaction.PrimaryButton, x, y);
            interaction.PointerUp(Interaction.PrimaryButton, x, y);
        }

        Click(50, 25);
        page.Take();
        Click(250, 50);                                                                     // nothing focusable there: the document takes the focus
        Assert.Equal(["host:blur@a", "host:focusout@a"], page.Take(Focusing));
        Assert.Same(page.Element("f"), interaction.Focused);
        Click(50, 25);
        Assert.Equal(["host:focus@a", "host:focusin@a"], page.Take(Focusing));

        Click(205, 50);                                                                     // the frame's border focuses the frame element itself
        Assert.Equal(["host:blur@a", "host:focusout@a", "host:focus@f", "host:focusin@f"], page.Take(Focusing));
        Assert.True(page.Element("f").State.HasFlag(ElementState.Focus));
        Assert.False(page.Element("f").State.HasFlag(ElementState.FocusVisible));

        Assert.True(nested.RequestFocus(page.In("n1")));                                    // code in the frame's document
        Assert.Equal(["host:blur@f", "host:focusout@f", "in:focus@n1", "in:focusin@n1"], page.Take(Focusing));
        Assert.False(page.Element("f").State.HasFlag(ElementState.Focus));
        Assert.True(interaction.RequestFocus(page.Element("a")));                           // the host's code takes it back
        Assert.Equal(["in:blur@n1", "in:focusout@n1", "host:focus@a", "host:focusin@a"], page.Take(Focusing));
        Assert.Null(nested.Focused);
        Assert.True(nested.RequestFocus(page.In("n1")));
        page.Take();
        interaction.Blur(page.Element("f"));                                                // the frame's blur() takes it from its document
        Assert.Equal(["in:blur@n1", "in:focusout@n1"], page.Take(Focusing));
        Assert.Null(interaction.Focused);
    }

    [Fact]
    public void KeysAndTheirDefaultActionsWorkInTheFocusedDocumentAndCopyCrossesDocuments()
    {
        Page page = Load(Host.Replace("""<iframe id="g" src="empty.html">""", """<iframe id="g" src="inner2.html">"""));
        Interaction interaction = page.Interaction;
        Interaction nested = page.View.Frames.InteractionOf(page.Element("f"))!, other = page.View.Frames.InteractionOf(page.Element("g"))!;
        Element i1 = page.In("i1"), other1 = Tree.ById(page.View.Frames.ViewOf(page.Element("g"))!.Document, "i1");
        nested.RequestFocus(i1);
        interaction.KeyDown(UiKey.End, UiModifiers.None);
        interaction.KeyDown(UiKey.Other, UiModifiers.None, '!');
        Assert.Equal("hello world!", i1.Control!.Value);
        Assert.Contains("in:input@i1", page.Take());
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'a');
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'c');                        // selected and copied in one document
        other.RequestFocus(other1);                                                         // the focus, and so the selection shown, moves to the other
        Assert.False(i1.State.HasFlag(ElementState.Focus));
        Assert.Same(other1, interaction.InnermostFocused);
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'a');
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 'v');
        Assert.Equal("hello world!", other1.Control!.Value);
        Assert.True(interaction.Tick() > 0);                                                // the caret blinks in the frame's field

        // Space activates the frame's button; PageDown scrolls the frame's root, then the host's.
        nested.RequestFocus(page.In("n1"));
        page.Take();
        interaction.KeyDown(UiKey.Space, UiModifiers.None);
        interaction.KeyUp(UiKey.Space, UiModifiers.None);
        Assert.Equal(["in:keydown@n1", "in:keyup@n1", "in:click@n1"], page.Take());
        DocumentView inner = page.Nested("f");
        Element root = inner.Document.DocumentElement!, hostRoot = page.Document.DocumentElement!;
        for (int i = 0; i < 40; i++)
            interaction.KeyDown(UiKey.PageDown, UiModifiers.None);
        Assert.True(inner.Scroll.Offset(root).Y > 0 && inner.Scroll.Offset(root).Y == inner.Scroll.Range(root).Y);
        Assert.True(page.View.Scroll.Offset(hostRoot).Y > 0);                               // chained out at the frame's end, as Chromium's PageDown
    }

    [Fact]
    public void TheHostsKeyFilterTakesKeysBeforeAnyDocumentAndLeavesTheRest()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        Interaction nested = page.View.Frames.InteractionOf(page.Element("f"))!;
        var shortcuts = new List<string>();
        UiKeyFilter filter = (key, modifiers, text, down) =>
        {
            bool mine = modifiers == UiModifiers.Control && text is 't' or 'T';
            if (mine && down)
                shortcuts.Add("new tab");
            return mine;
        };
        interaction.AddKeyFilter(filter);
        nested.RequestFocus(page.In("i1"));
        page.Take();
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 't');
        interaction.KeyUp(UiKey.Other, UiModifiers.Control);                                // its up is taken with it
        Assert.Equal(["new tab"], shortcuts);
        Assert.Empty(page.Take());
        Assert.Equal("hello world", page.In("i1").Control!.Value);

        interaction.KeyDown(UiKey.Other, UiModifiers.None, 'x');                           // not the host's: reaches the field unchanged
        interaction.KeyUp(UiKey.Other, UiModifiers.None);
        Assert.Equal(["in:keydown@i1", "in:input@i1", "in:keyup@i1"], page.Take());
        interaction.RemoveKeyFilter(filter);
        interaction.KeyDown(UiKey.Other, UiModifiers.Control, 't');
        Assert.Equal(["in:keydown@i1"], page.Take());
    }

    [Fact]
    public void TheWheelScrollsTheInnermostScrollerThenTheFramesRootThenTheHosts()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        DocumentView inner = page.Nested("f");
        Element s = page.In("s"), root = inner.Document.DocumentElement!, hostRoot = page.Document.DocumentElement!;
        LayoutRect box = inner.Layout.BoxOf(s);
        int x = Inside + box.X / 64 + 30, y = 15 + box.Y / 64 + 30;
        interaction.PointerMove(x, y);
        Assert.Same(s, page.Events.Last(e => e.Type == UiEventType.PointerMove).Target.Parent);
        page.Take();
        var offsets = new List<(int S, int Root, int Host)>();
        for (int i = 0; i < 14; i++)
        {
            interaction.Wheel(0, 1, x, y);
            page.Update();
            offsets.Add((inner.Scroll.Offset(s).Y, inner.Scroll.Offset(root).Y, page.View.Scroll.Offset(hostRoot).Y));
        }
        Assert.Equal((60, 0, 0), offsets[0]);
        Assert.Equal((140, 0, 0), offsets[2]);                                              // s at its end (200 - 60)
        Assert.Equal((140, 60, 0), offsets[3]);
        int frameEnd = inner.Scroll.Range(root).Y;
        int first = offsets.FindIndex(o => o.Host > 0);
        Assert.True(first > 3 && offsets[first].Root == frameEnd && offsets[first - 1].Host == 0, string.Join(" ", offsets));
        Assert.Contains("in:wheel@", string.Join(" ", page.Take()));
    }

    [Fact]
    public void HitTestingHonoursTheHostsStackingClipsAndTransforms()
    {
        const string host = """
            <!DOCTYPE html>
            <html><head><style>
            html, body { margin: 0; }
            iframe { display: block; border: 0; width: 200px; height: 100px; }
            #over { position: absolute; left: 0; top: 0; width: 50px; height: 50px; background-color: #f59e0b; }
            #clip { position: absolute; left: 0; top: 150px; width: 100px; height: 60px; overflow: hidden; }
            #turned { position: absolute; left: 300px; top: 0; transform: translate(10px, 20px) scale(2); transform-origin: 0 0; }
            </style></head><body>
            <iframe id="f" src="inner.html"></iframe>
            <div id="over"></div>
            <div id="clip"><iframe id="g" src="inner.html"></iframe></div>
            <div id="turned"><iframe id="t" src="inner.html"></iframe></div>
            </body></html>
            """;
        Page page = Load(host);
        Interaction interaction = page.Interaction;
        Element Target(int px, int py)
        {
            interaction.PointerMove(px, py);
            Element target = page.Events.Last(e => e.Type == UiEventType.PointerMove).Target;
            page.Take();
            return target;
        }

        Assert.Same(page.Element("over"), Target(30, 30));                                  // a host box painted over the frame
        Assert.Same(page.In("b"), Target(60, 30));
        Assert.Equal(page.View.Frames.ViewOf(page.Element("g"))!.Document, Target(50, 170).Document);
        Assert.NotEqual(page.View.Frames.ViewOf(page.Element("g"))!.Document, Target(150, 170).Document);   // clipped away by its ancestor
        // Under translate(10, 20) scale(2): nested (30, 25) is at 300 + 10 + 60, 20 + 50.
        interaction.PointerMove(370, 70);
        UiEvent move = page.Events.Last(e => e.Type == UiEventType.PointerMove);
        Assert.Equal(page.View.Frames.ViewOf(page.Element("t"))!.Document, move.Target.Document);
        Assert.Equal((30.0, 25.0), (move.X, move.Y));
    }

    [Fact]
    public void AtARatioThePointReachesTheFrameInItsCssPixels()
    {
        Page page = Load(before: v => v.DeviceScale = 2);
        Interaction interaction = page.Interaction;
        page.View.Update(1600, 1200);
        interaction.PointerMove(2 * 260, 2 * 55);
        UiEvent move = page.Events[^1];
        Assert.Same(page.In("b"), move.Target);
        Assert.Equal((45.0, 40.0), (move.X, move.Y));
    }

    [Fact]
    public void ARemovedFrameDropsItsFocusAndPointerSilently()
    {
        Page page = Load();
        Interaction interaction = page.Interaction;
        Interaction nested = page.View.Frames.InteractionOf(page.Element("f"))!;
        interaction.PointerMove(250, 50);
        nested.RequestFocus(page.In("n1"));
        Element frame = page.Element("f");
        frame.Parent!.RemoveChild(frame);
        page.Update();
        page.Take();
        interaction.PointerMove(260, 55);
        interaction.KeyDown(UiKey.Other, UiModifiers.None, 'x');
        Assert.Null(interaction.Focused);
        Assert.DoesNotContain(page.Take(), e => e.StartsWith("in:", StringComparison.Ordinal) || e.Contains("blur"));
        Assert.False(page.In("n1").State.HasFlag(ElementState.Focus));
    }

    /// <summary>Documents at URLs, relative ones resolved against the document's, as a browser's are.</summary>
    private sealed class UrlResources(Dictionary<string, string> files) : IResourcePort
    {
        public byte[] Load(string url, string documentLocation)
            => files.TryGetValue(Locate(url, documentLocation), out string text) ? System.Text.Encoding.UTF8.GetBytes(text) : throw new FileNotFoundException(url);

        public string Locate(string url, string documentLocation) => new Uri(new Uri(documentLocation ?? Pages), url).AbsoluteUri;
    }

    private const string Pages = "https://pages.invalid/";

    /// <summary>
    /// A link followed in a frame (Tech-Debt S97) navigates the frame, as a browser's frame does: the link resolved against
    /// the frame's document, loaded through the host's resolver, its fragment targeted; the element's <c>src</c> stays, and
    /// a new <c>src</c> wins over it.
    /// </summary>
    [Fact]
    public void ALinkFollowedInAFrameNavigatesTheFrame()
    {
        var resources = new UrlResources(new Dictionary<string, string>
        {
            [Pages + "docs/a.html"] = """
                <!DOCTYPE html>
                <html><head><style>html, body { margin: 0; } a { display: block; width: 100px; height: 40px; }</style></head>
                <body><a id="next" href="b.html#end">next</a></body></html>
                """,
            [Pages + "docs/b.html"] = """
                <!DOCTYPE html>
                <html><head><style>html, body { margin: 0; } div { height: 300px; }</style></head>
                <body><div id="start">b</div><div id="end">end</div></body></html>
                """,
            [Pages + "c.html"] = Empty,
        });
        (Document document, DocumentView view) = MarkupPage.Load("""
            <!DOCTYPE html>
            <html><head><style>html, body { margin: 0; } iframe { display: block; border: 0; width: 300px; height: 200px; }</style></head>
            <body><iframe id="f" src="docs/a.html"></iframe></body></html>
            """, v => v.Frames.Resolver = DocumentLoader.Resolver(Pages + "host.html", TextPorts.Vendored, resources, new Diagnostics()));
        var interaction = new Interaction(view, view.Style);
        view.Update(800, 600);
        Element frame = Tree.ById(document, "f");
        Assert.NotNull(view.Frames.ViewOf(frame)!.Document.GetElementById("next"));

        interaction.PointerMove(20, 20);
        interaction.PointerDown(Interaction.PrimaryButton, 20, 20);
        interaction.PointerUp(Interaction.PrimaryButton, 20, 20);
        view.Update(800, 600);
        DocumentView b = view.Frames.ViewOf(frame)!;
        Element end = b.Document.GetElementById("end")!;
        Assert.True(end.State.HasFlag(ElementState.Target));
        Assert.Equal((0, 300), b.Scroll.Offset(b.Document.DocumentElement!));
        Assert.Equal("docs/a.html", frame.GetAttribute("src"));
        Assert.Same(b, view.Frames.ViewOf(frame));                                // followed once

        frame.SetAttribute("src", "c.html");
        view.Update(800, 600);
        Assert.NotNull(view.Frames.ViewOf(frame)!.Document.GetElementById("ep"));
    }
}
