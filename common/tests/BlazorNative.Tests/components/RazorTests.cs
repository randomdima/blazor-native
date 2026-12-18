using System.Diagnostics;
using BlazorNative.Components;
using BlazorNative.Dom;
using Microsoft.AspNetCore.Components;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>Razor components in the engine's DOM (Components-Plan.md U4.3): the render, its edits, events back to the component, and the costs.</summary>
[Collection(TextPorts.Collection)]
public class RazorTests(ITestOutputHelper output)
{
    private const string Shell = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; } input { width: 200px; }</style></head><body><div id="app"></div></body></html>
        """;

    private static List<string> Items(Document document)
        => Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.Tag == document.Atoms.Intern("li"))
            .Select(li => ((TextNode)li.FirstChild!).Data).ToList();

    private void Type(Interaction interaction, string text)
    {
        foreach (char c in text)
            interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
    }

    [Fact]
    public async Task TheComponentRendersIntoTheDomAndItsHandlersReRenderIt()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shell);
        long start = Stopwatch.GetTimestamp(), allocated = GC.GetAllocatedBytesForCurrentThread();
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<RazorTasks.TaskList>(document.GetElementById("app"));
        output.WriteLine($"first render {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / 1024} KiB");
        Assert.Equal(["Write report", "Buy bread", "Call Jane", "Water plants"], Items(document));
        Assert.Equal("4 of 4 shown", document.GetElementById("count").TextContent);
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));

        var interaction = new Interaction(view, view.Style);
        interaction.Focus(document.GetElementById("new"), visible: true);
        Type(interaction, "buy milk");
        interaction.KeyDown(UiKey.Enter, UiModifiers.None);
        Assert.Equal(["Write report", "Buy bread", "Call Jane", "Water plants", "buy milk"], Items(document));
        Assert.Equal("", document.GetElementById("new").Control.Value);             // the bound field emptied by the component
        output.WriteLine($"add: {renderer.LastEventMilliseconds:F3} ms, {renderer.LastEventAllocated} B");

        interaction.Focus(document.GetElementById("filter"), visible: true);
        Type(interaction, "bu");
        Assert.Equal(["Buy bread", "buy milk"], Items(document));
        output.WriteLine($"filter keystroke: {renderer.LastEventMilliseconds:F3} ms, {renderer.LastEventAllocated} B");

        view.Update(400, 300);
        Element remove = Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).First(e => e.HasClass("remove"));
        Layout.LayoutRect box = view.Layout.BoxOf(remove);
        interaction.PointerDown(Interaction.PrimaryButton, (box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        interaction.PointerUp(Interaction.PrimaryButton, (box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        Assert.Equal(["buy milk"], Items(document));                                // keyed: the right item went
        Assert.Equal("1 of 4 shown", document.GetElementById("count").TextContent);
        Assert.NotEqual(ViewChange.None, view.Update(400, 300));
    }

    [Fact]
    public async Task ABoundSelectShowsTheFieldAndSetsItWhenThePersonChooses()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shell);
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<Components.SelectBind>(document.GetElementById("app"));
        view.Update(400, 300);
        Element pick = document.GetElementById("pick");
        Assert.Equal("y", pick.Control.Value);                               // the value was set before the options were rendered
        Assert.Equal("Y", view.Layout.BoxFor(pick)!.Children[0].Text.Data);
        var interaction = new Interaction(view, view.Style);
        interaction.RequestFocus(pick);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        Assert.Equal("z", document.GetElementById("shown").TextContent);    // @bind's change event carried the option's value
    }

    private static void Click(DocumentView view, Interaction interaction, Element element)
    {
        view.Update(400, 300);
        Layout.LayoutRect box = view.Layout.BoxOf(element);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
    }

    private static async Task<(Document, DocumentView, Interaction, DomRenderer)> Probe(Dictionary<string, object> parameters)
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shell);
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<Components.Probe>(document.GetElementById("app"), ParameterView.FromDictionary(parameters));
        return (document, view, new Interaction(view, view.Style), renderer);
    }

    [Fact]
    public async Task StaticMarkupBecomesElementsNotText()
    {
        (Document document, _, _, _) = await Probe([]);
        Element title = document.GetElementById("title");
        Assert.NotNull(title);
        Assert.Equal("Static markup & more", title.TextContent);
        Assert.Equal("em", document.Atoms.Name(title.FirstElementChild.Tag));
        Assert.NotNull(document.GetElementById("light"));                         // what follows the markup lands after it
    }

    [Fact]
    public async Task ABoundCheckboxFollowsTheUserAndTheComponent()
    {
        (Document document, DocumentView view, Interaction interaction, _) = await Probe([]);
        Element dark = document.GetElementById("dark"), status = document.GetElementById("status");
        Click(view, interaction, dark);
        Assert.Equal("dark, idle", status.TextContent);
        Assert.True(dark.Control.Checked);
        Assert.Equal("dark, idle", status.TextContent);
        Click(view, interaction, document.GetElementById("light"));               // the component unchecks it
        Assert.False(dark.Control.Checked);
        Assert.Equal("light, idle", status.TextContent);
        Assert.NotEqual(ViewChange.None, view.Update(400, 300));                  // the unchecked box repainted
    }

    [Fact]
    public async Task EventFlagsActOnTheEnginesEvent()
    {
        var log = new List<Components.Probe.Line>();
        (Document document, DocumentView view, Interaction interaction, _) = await Probe(new() { ["Log"] = log });
        var navigations = new List<string>();
        interaction.NavigationRequested += navigations.Add;
        Click(view, interaction, document.GetElementById("link"));
        Assert.Empty(navigations);                                                // preventDefault: the link not followed
        Click(view, interaction, document.GetElementById("inner"));
        Assert.Equal([Components.Probe.Line.Link, Components.Probe.Line.Inner], log);   // stopPropagation: the outer handler not reached
        Click(view, interaction, document.GetElementById("outer"));
        Assert.Equal(Components.Probe.Line.Outer, log[^1]);
    }

    /// <summary>
    /// A flag is read after its element's handler and the render it caused, as blazor.web.js reads it: a handler that sets
    /// the flag by key cancels that key's default (the arrows do not scroll) and leaves another's (Tab moves the focus),
    /// each from its first press, and the flag set back to false stops preventing.
    /// </summary>
    [Fact]
    public async Task AFlagTheHandlerSetsActsOnItsOwnEvent()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shell);
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<Components.KeyFlagProbe>(document.GetElementById("app"));
        view.Update(400, 300);
        var interaction = new Interaction(view, view.Style);
        renderer.Interaction = interaction;
        Element scroller = document.GetElementById("scroller"), box = document.GetElementById("box");
        interaction.Focus(box, visible: true);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        interaction.KeyDown(UiKey.ArrowDown, UiModifiers.None);
        view.Update(400, 300);
        Assert.Equal("2", box.TextContent);
        Assert.Equal((0, 0), view.Scroll.Offset(scroller));                       // taken from the first press
        interaction.KeyDown(UiKey.Tab, UiModifiers.None);
        Assert.Equal(document.GetElementById("after"), interaction.Focused);       // judged anew: Tab keeps its default
        interaction.Focus(box, visible: true);
        view.Update(400, 300);
        int top = view.Scroll.Offset(scroller).Y;
        interaction.KeyDown(UiKey.PageDown, UiModifiers.None);
        view.Update(400, 300);
        Assert.True(view.Scroll.Offset(scroller).Y > top, "a key the handler leaves scrolls");
    }

    [Fact]
    public async Task AReferenceNamesItsElement()
    {
        ElementReference captured = default;
        (Document document, _, _, DomRenderer renderer) = await Probe(new() { ["Captured"] = (Action<ElementReference>)(r => captured = r) });
        Assert.Same(document.GetElementById("name"), renderer.ElementOf(captured));
    }

    [Fact]
    public async Task AnAwaitingHandlerDoesNotHoldTheUiThreadAndFinishesWhenPumped()
    {
        var gate = new TaskCompletionSource();
        (Document document, DocumentView view, Interaction interaction, DomRenderer renderer) = await Probe(new() { ["Gate"] = gate.Task });
        Element status = document.GetElementById("status");
        Click(view, interaction, document.GetElementById("slow"));
        Assert.Equal("light, working", status.TextContent);                       // rendered at the first await
        gate.SetResult();
        Assert.Equal("light, working", status.TextContent);                       // the continuation waits for the UI thread's turn
        renderer.Pump();
        Assert.Equal("light, done", status.TextContent);
    }

    [Fact]
    public async Task AnErrorBoundaryShowsItsErrorContent()
    {
        (Document document, DocumentView view, Interaction interaction, _) = await Probe([]);
        Click(view, interaction, document.GetElementById("break"));
        Assert.Equal("That part failed.", document.GetElementById("error")?.TextContent);
        Assert.NotNull(document.GetElementById("status"));                        // the rest of the component lives on
    }

    [Fact]
    public async Task TheSettingsPanelInRazorBehavesLikeTheDirectApiOneByKeyboard()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shell);
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<RazorSettings.SettingsPanel>(document.GetElementById("app"));
        view.Update(800, 600);
        var interaction = new Interaction(view, view.Style);
        void Press(UiKey key, UiModifiers modifiers = UiModifiers.None, int text = 0)
        {
            interaction.KeyDown(key, modifiers, text);
            interaction.KeyUp(key, modifiers);
        }
        // 4-apps/settings/Settings's guest step (os.net's system test, common/tests/system, `DriveSettings`): the theme, the larger text, the name, Save.
        Press(UiKey.Tab);
        Press(UiKey.Space);
        Press(UiKey.Tab);
        Press(UiKey.Tab);
        Press(UiKey.Tab);
        Press(UiKey.Space);
        Press(UiKey.Tab);
        Type(interaction, "Ann");
        Press(UiKey.Tab);
        Press(UiKey.Enter);
        Assert.Equal("Saved: Ann, 18 px, dark, notifications on", document.GetElementById("status").TextContent);
        Assert.True(document.GetElementById("app").FirstElementChild.HasClass("dark"));
        Assert.Equal("18", document.GetElementById("size").TextContent);
        Assert.NotEqual(ViewChange.None, view.Update(800, 600));
    }

    /// <summary>
    /// A field focused from <c>OnAfterRenderAsync</c>, Blazor's way and the engine's: the focus moves once the render batch
    /// ends, so the focus handler's render is a batch of its own (Review-Plan Q7). Inside the batch it dispatched the
    /// handler and ran a second batch within the first, whose end the first then read as its own: the components were told
    /// of their renders out of order and twice ("focuser first", "focuser again", "child first", "focuser again", …).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFieldFocusedAfterRenderTakesTheFocusOnceTheBatchEnds(bool engineCall)
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shell);
        view.Update(400, 300);
        var renderer = new DomRenderer(document) { Interaction = new Interaction(view, view.Style) };
        var exceptions = new List<Exception>();
#pragma warning disable BL0006 // the renderer's own event, which DomRenderer reports through
        renderer.UnhandledSynchronizationException += (_, e) => exceptions.Add((Exception)e.ExceptionObject);
#pragma warning restore BL0006
        bool? focused = null;
        var log = new List<string>();
        Task rendered = renderer.AddComponentAsync<Components.FocusOnRender>(document.GetElementById("app"), ParameterView.FromDictionary(new Dictionary<string, object>
        {
            [nameof(Components.FocusOnRender.EngineCall)] = engineCall,
            [nameof(Components.FocusOnRender.Focused)] = (Action<bool>)(f => focused = f),
            [nameof(Components.FocusOnRender.Log)] = log,
        }));
        Assert.True(rendered.IsCompletedSuccessfully, rendered.Exception?.ToString());
        Assert.Equal(true, focused);
        Assert.Equal("field", renderer.Interaction.Focused?.GetAttribute("id"));
        Assert.Equal("1", document.GetElementById("focuses").TextContent);
        Assert.Equal(["focuser first", "child first", "focuser again", "child again"], log);         // the focus handler's batch after the first
        Assert.Empty(exceptions);
    }

    /// <summary>Handlers are given their event's type as bound (click, mousedown, pointerup, keydown) and the Meta key.</summary>
    [Fact]
    public async Task HandlersAreGivenTheEventsTypeAndTheMetaKey()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shell);
        var log = new List<string>();
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<Components.EventArgsProbe>(document.GetElementById("app"),
            ParameterView.FromDictionary(new Dictionary<string, object> { [nameof(Components.EventArgsProbe.Log)] = log }));
        view.Update(400, 300);
        var interaction = new Interaction(view, view.Style);
        Element target = document.GetElementById("target");
        Layout.LayoutRect box = view.Layout.BoxOf(target);
        (int x, int y) = ((box.X + box.Width / 2) / 64, (box.Y + box.Height / 2) / 64);
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
        interaction.KeyDown(UiKey.Other, UiModifiers.Meta, 'a');
        Assert.Equal(["mousedown meta False", "pointerup meta False", "click meta False", "keydown a meta True"], log);
    }

    /// <summary>
    /// A frame callback and posted work (an <c>async void</c> handler's continuation) that throw are reported as the
    /// renderer's unhandled exceptions, and the callbacks and work after them still run; they ended the app.
    /// </summary>
    [Fact]
    public async Task ThrowingFrameCallbacksAndContinuationsAreReportedAndTheRestRuns()
    {
        (Document document, _) = MarkupPage.Load(Shell);
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<Components.FocusOnRender>(document.GetElementById("app"));
        var exceptions = new List<string>();
#pragma warning disable BL0006 // the renderer's own event, which DomRenderer reports through
        renderer.UnhandledSynchronizationException += (_, e) => exceptions.Add(((Exception)e.ExceptionObject).Message);
#pragma warning restore BL0006
        int ran = 0;
        renderer.Window.RequestAnimationFrame(_ => throw new InvalidOperationException("frame"));
        renderer.Window.RequestAnimationFrame(_ => ran++);
        SynchronizationContext context;
        var dispatcher = (UiDispatcher)renderer.Dispatcher;
        using (dispatcher.Enter())
            context = SynchronizationContext.Current!;
        OnAnotherThread(() =>
        {
            context.Post(_ => throw new InvalidOperationException("continuation"), null);
            context.Post(_ => ran++, null);
        });
        Task thrown = null;
        OnAnotherThread(() => thrown = dispatcher.InvokeAsync(new Func<Task>(() => throw new InvalidOperationException("work"))));
        renderer.Pump();
        Assert.Equal(2, ran);
        Assert.Equal(["continuation", "frame"], exceptions);
        Assert.Equal("work", Assert.Throws<InvalidOperationException>(() => thrown!.GetAwaiter().GetResult()).Message);
    }

    /// <summary>
    /// A drain runs the work queued before it, not what that work queues: a chain of posts (a page's event loop posting its
    /// next turn) once ran inside one pass until it ended, and jsfiddle drew no frame for 10 s (Jsfiddle-Plan JF6). Work
    /// left over runs at the next drain, and an idle pump allocates nothing.
    /// </summary>
    [Fact]
    public async Task ADrainRunsOnlyWhatWasQueuedBeforeItAndAnIdlePumpAllocatesNothing()
    {
        (Document document, _) = MarkupPage.Load(Shell);
        var renderer = new DomRenderer(document);
        await renderer.AddComponentAsync<Components.FocusOnRender>(document.GetElementById("app"));
        var dispatcher = (UiDispatcher)renderer.Dispatcher;
        SynchronizationContext context;
        using (dispatcher.Enter())
            context = SynchronizationContext.Current!;
        var log = new List<int>();
        int woken = 0;
        dispatcher.Queued = () => woken++;
        void Step(int n)
        {
            log.Add(n);
            if (n < 3)
                context.Post(_ => Step(n + 1), null);
        }
        OnAnotherThread(() => context.Post(_ => Step(1), null));
        renderer.RunQueued();
        Assert.Equal([1], log);
        Assert.Equal(2, woken);
        renderer.RunQueued();
        renderer.RunQueued();
        renderer.RunQueued();
        Assert.Equal([1, 2, 3], log);
        renderer.Pump();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            renderer.Pump();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>
    /// Runs <paramref name="action"/> on a thread of its own, never the dispatcher's: a pool thread (<c>Task.Run</c>) can be
    /// the one the dispatcher was made on, the test's, where its work runs inline (seen in full runs, 2026-12-03).
    /// </summary>
    private static void OnAnotherThread(Action action)
    {
        var thread = new Thread(() => action());
        thread.Start();
        thread.Join();
    }
}
