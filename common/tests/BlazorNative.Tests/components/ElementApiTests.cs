using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Tests.Components;
using Microsoft.AspNetCore.Components;

namespace BlazorNative.Tests;

/// <summary>
/// The engine's calls for components (Cross-Platform-Plan.md X3, §8): focus, scrolling into view, measuring, selection, frame
/// callbacks and the window, on a 400×300 viewport.
/// </summary>
[Collection(TextPorts.Collection)]
#pragma warning disable BL0016 // the test calls the runtime to see what it answers
public class ElementApiTests
{
    private const string Shell = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; }
        #bar { position: fixed; top: 0; left: 300px; width: 100px; height: 20px; }
        input { display: block; width: 200px; }
        #outer { height: 100px; overflow: auto; }
        #inner { height: 60px; overflow: auto; }
        .spacer { height: 200px; }
        #deep { height: 20px; }
        .row { height: 30px; }
        #tail { height: 1000px; }
        </style></head><body><div id="app"></div><div id="tail"></div></body></html>
        """;

    private sealed record Setup(Document Document, DocumentView View, Interaction Interaction, DomRenderer Renderer, ElementProbe Probe)
    {
        /// <summary>Runs <paramref name="action"/> as the renderer's dispatcher does: inline, on this thread.</summary>
        public void Run(Action action) => Renderer.Dispatcher.InvokeAsync(action).GetAwaiter().GetResult();
    }

    private static string Id(Element element) => element?.GetAttribute("id");

    private static Setup Render()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Shell);
        var interaction = new Interaction(view, view.Style);
        var renderer = new DomRenderer(document) { Interaction = interaction };
        ElementProbe probe = null;
        Task rendered = renderer.AddComponentAsync<ElementProbe>(document.GetElementById("app"),
            ParameterView.FromDictionary(new Dictionary<string, object> { [nameof(ElementProbe.Ready)] = (Action<ElementProbe>)(p => probe = p) }));
        Assert.True(rendered.IsCompletedSuccessfully);
        view.Update(400, 300);
        return new Setup(document, view, interaction, renderer, probe!);
    }

    [Fact]
    public void FocusMovesWithFocusAndBlurEvents()
    {
        Setup s = Render();
        Assert.True(s.Probe.First.Focus());
        Assert.Equal("first", Id(s.Interaction.Focused));
        Assert.True((s.Interaction.Focused!.State & ElementState.FocusVisible) != 0);        // a text field shows its focus
        Assert.True(s.Probe.Second.Focus());
        Assert.Equal([ElementProbe.Line.FocusFirst, ElementProbe.Line.BlurFirst], s.Probe.Log);

        Assert.False(s.Probe.Plain.Focus());                                              // not focusable: the focus stays
        Assert.Equal("second", Id(s.Interaction.Focused));
        s.Probe.First.Blur();                                                             // has no focus: nothing
        Assert.Equal("second", Id(s.Interaction.Focused));
        s.Probe.Second.Blur();
        Assert.Null(s.Interaction.Focused);
    }

    [Fact]
    public async Task BlazorsOwnFocusAsyncWorksAndOtherInteropCompletesWithADefault()
    {
        Setup s = Render();
        Task focused = null;
        s.Run(() => focused = s.Probe.FocusSecondTheBlazorWay());
        Assert.True(focused!.IsCompletedSuccessfully);
        Assert.Equal("second", Id(s.Interaction.Focused));

        ValueTask<string> prompt = s.Renderer.JSRuntime.InvokeAsync<string>("prompt", ["name?"]);
        Assert.True(prompt.IsCompletedSuccessfully);
        Assert.Null(await prompt);
        Assert.Equal(["prompt"], s.Renderer.JSRuntime.Unanswered);
    }

    [Fact]
    public void ScrollIntoViewReachesThroughNestedScrollers()
    {
        Setup s = Render();
        Element deep = s.Document.GetElementById("deep")!;
        Assert.True(s.Probe.Deep.GetBoundingClientRect().Y > 300);                       // below the viewport, inside two scrollers
        s.Probe.Deep.ScrollIntoView();
        Assert.NotEqual((0, 0), s.View.Scroll.Offset(s.Document.GetElementById("inner")!));
        Assert.NotEqual((0, 0), s.View.Scroll.Offset(s.Document.GetElementById("outer")!));
        Assert.Equal(0, s.Probe.Deep.GetBoundingClientRect().Y);                         // its top at the top of each, the viewport's too
        Assert.Equal(20, s.Probe.Deep.GetBoundingClientRect().Height);

        Assert.True(s.Probe.Deep.Focus(preventScroll: true));                            // focusable by tabindex; already in view
        s.View.Scroll.ScrollTo(s.Document.DocumentElement!, 0, 100_000);                 // the page's end: After is above the viewport
        Assert.True(s.Probe.After.GetBoundingClientRect().Bottom < 0);
        s.Probe.After.ScrollIntoView(alignToTop: false);                                 // the least scroll: its top at the viewport's
        Assert.Equal(0, s.Probe.After.GetBoundingClientRect().Y);
        Assert.Equal(deep, s.Interaction.Focused);
    }

    [Fact]
    public void AnInlineElementScrollsIntoViewAndMeasures()
    {
        Setup s = Render();
        UiRect before = s.Probe.Word.GetBoundingClientRect();
        Assert.True(before.Y > 300 && before.Width > 0 && before.Height > 0);
        s.Probe.Word.ScrollIntoView(alignToTop: false);
        UiRect shown = s.Probe.Word.GetBoundingClientRect();
        Assert.Equal((before.X, before.Width, before.Height), (shown.X, shown.Width, shown.Height));
        Assert.InRange(shown.Y, 0, 300 - shown.Height);
        Assert.NotEqual((0, 0), s.View.Scroll.Offset(s.Document.GetElementById("inner")!));
    }

    [Fact]
    public void MeasuresAreViewportRelativeAfterScrollingAndAfterPendingChanges()
    {
        Setup s = Render();
        UiRect before = s.Probe.After.GetBoundingClientRect();
        Assert.Equal(400, before.Width);
        s.View.Scroll.ScrollTo(s.Document.DocumentElement!, 0, 50);
        Assert.Equal(before.Y - 50, s.Probe.After.GetBoundingClientRect().Y);
        Assert.Equal(new UiRect(300, 0, 100, 20), s.Probe.Bar.GetBoundingClientRect());  // fixed: the viewport's scroll does not move it

        s.Run(() => s.Probe.Grow(5));                                                   // laid out by the call, before any frame
        Assert.Equal(before.Y - 50 + 5 * 30, s.Probe.After.GetBoundingClientRect().Y);
    }

    [Fact]
    public void RemovedElementsGiveEmptyResults()
    {
        Setup s = Render();
        ElementReference gone = s.Probe.Gone;
        Assert.NotEqual(default, gone.GetBoundingClientRect());
        s.Run(() => s.Probe.Remove());
        Assert.Equal(default, gone.GetBoundingClientRect());
        Assert.False(gone.Focus());
        gone.ScrollIntoView();
        Assert.Equal((0, 0), gone.GetSelection());
        Assert.Equal(default, default(ElementReference).GetBoundingClientRect());      // never captured
    }

    [Fact]
    public void SelectionReadsAndSets()
    {
        Setup s = Render();
        Assert.Equal((11, 11), s.Probe.Second.GetSelection());                          // the caret after "Hello world"
        s.Probe.Second.SetSelectionRange(6, 11);
        Assert.Equal((6, 11), s.Probe.Second.GetSelection());
        Assert.Equal("world", s.Document.GetElementById("second")!.Control.SelectedText);
        s.Probe.Second.SetSelectionRange(-3, 99);
        Assert.Equal((0, 11), s.Probe.Second.GetSelection());
        s.Probe.Second.SetSelectionRange(4, 2);                                          // an end before the start collapses to it
        Assert.Equal((4, 4), s.Probe.Second.GetSelection());
        s.Probe.Second.Select();
        Assert.Equal((0, 11), s.Probe.Second.GetSelection());
        Assert.Equal((0, 0), s.Probe.Plain.GetSelection());
    }

    [Fact]
    public void FrameCallbacksRunOncePerFrame()
    {
        Setup s = Render();
        UiWindow window = s.Renderer.Window;
        Assert.False(window.FrameRequested);
        s.Run(() => s.Probe.CountFrames(3));
        for (int frame = 1; frame <= 3; frame++)
        {
            Assert.True(window.FrameRequested);
            s.Renderer.Pump();
            Assert.Equal(frame.ToString(), s.Document.GetElementById("frames")!.TextContent);
        }
        Assert.False(window.FrameRequested);

        int ran = 0;
        int id = window.RequestAnimationFrame(_ => ran++);
        window.CancelAnimationFrame(id);
        s.Renderer.Pump();
        Assert.Equal(0, ran);
    }

    [Fact]
    public void TheWindowGivesItsSizeTitleAndClipboard()
    {
        Setup s = Render();
        UiWindow window = s.Renderer.Window;
        Assert.Equal((400, 300), (window.InnerWidth, window.InnerHeight));
        s.View.DeviceScale = 1.5f;
        s.View.Update(962, 723);                                                          // 641×482 at 1.5, 961.5 rounded away from zero
        Assert.Equal((641, 482), (window.InnerWidth, window.InnerHeight));                // whole CSS px, as Chromium's innerWidth (S88)
        s.View.DeviceScale = 1;
        window.Title = "Tasks";
        Assert.Equal("Tasks", window.Title);
        window.Close();                                                                   // not shown: nothing to close

        Interaction.Clipboard = null;
        window.Clipboard.WriteText("copied");
        Assert.Same(Interaction.Clipboard, window.Clipboard);                             // the one Ctrl+C and V use
        ValueTask<string> read = window.Clipboard.ReadTextAsync();
        Assert.True(read.IsCompletedSuccessfully);                                        // the process's answers at once
        Assert.Equal("copied", ((ProcessClipboard)window.Clipboard).Text);
    }
}
