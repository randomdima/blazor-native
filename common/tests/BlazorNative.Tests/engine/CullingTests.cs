using System.Text;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// Paint follows the change, not the page (Performance-Plan.md P15): what the viewport cannot show is left out of the
/// display list, and between layouts only the boxes of what changed are classified again. A culled list draws the frame
/// the whole list draws, exactly, and hits what it hits anywhere in the viewport, after scrolling and after changes.
/// </summary>
[Collection(TextPorts.Collection)]
public class CullingTests(ITestOutputHelper output)
{
    private const int Width = 500, Height = 300;

    /// <summary>
    /// A long page with what can paint outside its box or away from where flow puts it: shadows, outlines, bullets, a
    /// positioned row with an absolute child past its edge, a turned row, a translucent one, an ellipsis, decorated inline
    /// boxes; a sticky header and a fixed footer; a scroller with a sticky heading and an absolute box escaping its clip;
    /// a select, a text field.
    /// </summary>
    internal static string LongPage(int rows = 160)
    {
        var html = new StringBuilder("""
            <!DOCTYPE html>
            <html><head><style>
            body { margin: 0; font-family: sans-serif; font-size: 13px; }
            ul { margin: 0 0 0 30px; padding: 0; width: 380px; }
            li { padding: 2px 8px; border-bottom: 1px solid #e5e7eb; }
            li.shadow { box-shadow: 0 6px 12px 2px rgba(0, 0, 0, 0.4); }
            li.outline { outline: 3px solid #3366cc; outline-offset: 4px; }
            li.rel { position: relative; z-index: 1; background-color: #fff3c4; }
            li.rel b { position: absolute; right: -40px; top: 2px; background-color: #cc0000; color: #ffffff; }
            li.turn { transform: rotate(4deg); background-color: #ddeeff; }
            li.dim { opacity: 0.5; background-color: #224488; color: #ffffff; }
            li.cut { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
            span.tag { background-color: #eeeeff; box-shadow: 0 0 6px #0000ff; padding: 0 3px; }
            .tint { color: #aa0000; }
            .tint i { background-color: currentcolor; color: #ffffff; }
            #head { position: sticky; top: 0; background-color: #333333; color: #ffffff; z-index: 2; }
            #foot { position: fixed; bottom: 0; right: 0; width: 120px; height: 20px; background-color: #00aa00; }
            #escape { position: relative; }
            #box { margin: 10px 30px; height: 150px; width: 300px; overflow: auto; border: 2px solid #888888; }
            #box div { height: 18px; border-bottom: 1px solid #cccccc; }
            #box h4 { position: sticky; top: 0; margin: 0; background-color: #ffffee; }
            #out { position: absolute; left: 340px; top: 200px; width: 60px; height: 40px; background-color: #9900cc; }
            #pinned { position: fixed; top: 40px; left: 420px; width: 60px; height: 20px; background-color: #ff8800; }
            #field { width: 80px; }
            </style></head><body>
            <div id="head">Header</div>
            <p><select id="pick"><option>One</option><option>Two</option><option>Three</option><option>Four</option></select>
            <input id="field" value="a text field"></p>
            <ul id="first">
            """);
        string[] kinds = ["", "shadow", "outline", "rel", "turn", "dim", "cut", "", "tint"];
        for (int i = 0; i < rows; i++)
        {
            string kind = kinds[i % kinds.Length];
            html.Append($"<li id=\"r{i}\" class=\"{kind}\">Row {i} <span class=\"tag\">tag</span>");
            html.Append(kind switch
            {
                "rel" => " <b>badge</b>",
                "cut" => " a long line of text that runs past the row's end and is cut with an ellipsis there",
                "tint" => " <i>current</i>",
                _ => "",
            });
            html.Append("</li>");
            if (i == 40)
                html.Append("<li id=\"far\" style=\"position: relative\">Holds a fixed box <em id=\"pinned\">pinned</em></li>");
            if (i == rows / 2)
            {
                html.Append("</ul><div id=\"escape\"><div id=\"box\"><h4>Sticky in the box</h4>");
                for (int j = 0; j < 40; j++)
                    html.Append($"<div id=\"in{j}\">Inner {j}</div>");
                html.Append("<i id=\"out\"></i></div></div><ul id=\"second\">");
            }
        }
        html.Append("</ul><div id=\"foot\"></div></body></html>");
        return html.ToString();
    }

    private static DocumentView View(string markup, Action<DocumentView> before = null)
    {
        (_, DocumentView view) = HitTestTests.Page(markup, before);
        view.Update(Width, Height);
        return view;
    }

    private static DisplayList Whole(DocumentView view)
    {
        var list = new DisplayList();
        new Painter(view.Layout, view.Scroll) { Culls = false }.Paint(list);
        return list;
    }

    /// <summary>The element and part hit at every 5th pixel of the viewport, by element index in document order.</summary>
    private static string Hits(DisplayList list, Document document)
    {
        var index = StyleTests.Elements(document.DocumentElement!, "html:0").Select((e, i) => (e.Element, i)).ToDictionary(p => p.Element, p => p.i);
        var hits = new StringBuilder();
        for (int y = 0; y < Height; y += 5)
        {
            for (int x = 0; x < Width; x += 5)
            {
                HitResult hit = list.HitTest(x, y);
                hits.Append(hit.Element == null ? "-" : index[hit.Element].ToString()).Append(hit.Part switch { HitPart.Text => "t", HitPart.Box => "", _ => "s" }).Append(' ');
            }
            hits.AppendLine();
        }
        return hits.ToString();
    }

    private void AssertSameFrames(DisplayList expected, Images.ImageStore expectedImages, DisplayList actual, Images.ImageStore actualImages, string what)
    {
        (UiDevice device, string problem) = RenderTests.Device.Value;
        if (device == null)
        {
            output.WriteLine($"no Vulkan: {problem}");
            return;
        }
        uint[] a = RenderTests.Frame(device, expected, expectedImages), b = RenderTests.Frame(device, actual, actualImages);
        int differ = a.Zip(b).Count(p => p.First != p.Second);
        Assert.True(differ == 0, $"{what}: {differ} pixels differ");
    }

    /// <summary>The viewport scrolled through the long page, and the inner scroller through its rows, step by step.</summary>
    [Fact]
    public void ACulledListDrawsAndHitsAsTheWholeListAtEveryScrollStep()
    {
        DocumentView view = View(LongPage());
        Element root = view.Document.DocumentElement!, box = view.Document.GetElementById("box")!;
        (int _, int end) = view.Scroll.Range(root);
        int boxEnd = view.Scroll.Range(box).Y;
        Assert.True(view.TryGetClientRect(view.Document.GetElementById("out")!, out LayoutRect escaping));
        int checkedSteps = 0;
        // At escaping.Y / 64 - 10 the box that does not clip it is out of view above it.
        foreach (int y in new[] { 0, 1, 13, 250, 777, end / 2 - 120, end / 2, escaping.Y / 64 - 10, end - 300, end })
        {
            foreach (int inner in new[] { 0, 37, boxEnd })
            {
                view.Scroll.ScrollTo(root, 0, y);
                view.Scroll.ScrollTo(box, 0, inner);
                view.Update(Width, Height);
                DisplayList whole = Whole(view);
                string at = $"viewport at {y}, box at {inner}";
                Assert.True(view.List.Commands.Count < whole.Commands.Count / 4, $"{at}: {view.List.Commands.Count} of {whole.Commands.Count} commands");
                Assert.Equal(Hits(whole, view.Document), Hits(view.List, view.Document));
                AssertSameFrames(whole, view.Layout.Images, view.List, view.Layout.Images, at);
                checkedSteps++;
            }
        }
        output.WriteLine($"{checkedSteps} steps; the last list {view.List.Commands.Count} commands");
    }

    /// <summary>The reference pages, and their scroll states, culled to their viewports: the frames whole lists draw.</summary>
    [Theory]
    [MemberData(nameof(PaintTests.Pages), MemberType = typeof(PaintTests))]
    public void ReferencePagesCulledDrawTheirWholeFrames(string page)
    {
        (DocumentView view, float width, float height) = IncrementalTests.View(page);
        AssertSameFrames(Whole(view), view.Layout.Images, view.List, view.Layout.Images, page);
        string html = File.ReadAllText(Repository.Path("1-engine/common/tests/reference/pages", page + ".html"));
        foreach (System.Text.RegularExpressions.Match state in System.Text.RegularExpressions.Regex.Matches(html, "<meta\\s+name=\"bn-state\"\\s+content=\"[^ ]+ scroll ([^ ]+) (\\d+) (\\d+)\""))
        {
            string target = state.Groups[1].Value;
            Element scroller = target == "viewport" ? view.Document.DocumentElement! : HitTestTests.ById(view.Document, target.TrimStart('#'));
            view.Scroll.ScrollTo(scroller, int.Parse(state.Groups[2].Value), int.Parse(state.Groups[3].Value));
            view.Update(width, height);
            AssertSameFrames(Whole(view), view.Layout.Images, view.List, view.Layout.Images, $"{page} scrolled {target}");
        }
    }

    /// <summary>A row far below the viewport is not in the list until scrolling brings it there; then the pointer finds it.</summary>
    [Fact]
    public void RowsScrolledIntoPreviouslyCulledPlacesAreHit()
    {
        DocumentView view = View(LongPage());
        Element row = view.Document.GetElementById("r140")!, inner = view.Document.GetElementById("in39")!;
        Assert.DoesNotContain(view.List.HitRegions, r => r.Element == row);
        Assert.True(view.TryGetClientRect(row, out LayoutRect before));
        view.Scroll.ScrollTo(view.Document.DocumentElement!, 0, before.Y / 64 - 100);
        view.Update(Width, Height);
        Assert.True(view.TryGetClientRect(row, out LayoutRect after));
        Assert.Equal(100, after.Y / 64);
        Assert.Same(row, view.List.HitTest(after.X / 64 + 4, after.Y / 64 + 2).Element);

        // The inner scroller's last row, culled by the scroller's clip, then scrolled into it.
        Assert.True(view.TryGetClientRect(inner.Parent as Element, out LayoutRect scroller));
        view.Scroll.ScrollTo(view.Document.DocumentElement!, 0, view.Scroll.Offset(view.Document.DocumentElement!).Y + scroller.Y / 64 - 50);
        view.Update(Width, Height);
        Assert.DoesNotContain(view.List.HitRegions, r => r.Element == inner);
        view.Scroll.ScrollTo((Element)inner.Parent!, 0, view.Scroll.Range((Element)inner.Parent!).Y);
        view.Update(Width, Height);
        Assert.True(view.TryGetClientRect(inner, out LayoutRect shown));
        Assert.Same(inner, view.List.HitTest(shown.X / 64 + 4, shown.Y / 64 + 2).Element);
    }

    /// <summary>
    /// A paint-only change on one row of a long list classifies that row's box alone and writes what the viewport shows,
    /// the same for 1,000 rows as for 10,000, allocating nothing in paint.
    /// </summary>
    [Fact]
    public void AOneRowPaintChangeTouchesItsRowAndWhatShowsWhateverTheListsLength()
    {
        var counts = new List<(int Rows, int Classified, int Commands, int Regions, long Bytes)>();
        foreach (int rows in new[] { 1000, 10000 })
        {
            var markup = new StringBuilder("<!DOCTYPE html><html><head><style>body { margin: 0; font-family: sans-serif; } ul { margin: 0; padding: 0; width: 400px; } li { padding: 2px 8px; border-bottom: 1px solid #e5e7eb; }</style></head><body><ul>");
            for (int i = 0; i < rows; i++)
                markup.Append(i == rows / 2 ? "<li id=\"row\">Row</li>" : "<li>Row</li>");
            DocumentView view = View(markup.Append("</ul></body></html>").ToString());
            Assert.True(view.BoxesClassified > 3 * rows, "the first paint classifies every box");
            Element row = view.Document.GetElementById("row")!;
            Assert.True(view.TryGetClientRect(row, out LayoutRect box));
            view.Scroll.ScrollTo(view.Document.DocumentElement!, 0, box.Y / 64 - 100);
            view.Update(Width, Height);
            int style = view.Document.Atoms.Intern("style");
            for (int i = 0; i < 4; i++)
            {
                row.SetAttribute(style, i % 2 == 0 ? "background-color: #fedcba" : "background-color: #abcdef");
                Assert.Equal(ViewChange.Repainted, view.Update(Width, Height));
            }
            counts.Add((rows, view.BoxesClassified, view.List.Commands.Count, view.List.HitRegions.Count, view.PaintBytes));
            Assert.Contains(view.List.Commands, c => c.Kind == DisplayCommandKind.Rect && c.Color == 0xABCDEFFF);
        }
        output.WriteLine(string.Join("\n", counts));
        // The row's box and its marker's.
        Assert.All(counts, c => Assert.True(c.Classified == 2 && c.Bytes == 0, $"{c.Rows} rows: {c.Classified} boxes classified, {c.Bytes} B"));
        Assert.Equal(counts[0].Commands, counts[1].Commands);
        Assert.Equal(counts[0].Regions, counts[1].Regions);
        Assert.True(counts[0].Commands < 100, $"{counts[0].Commands} commands");
    }

    /// <summary>
    /// Changes between layouts, applied to two views of the long page: one classifies incrementally and culls, the other
    /// is painted whole by a new painter each time (every box classified anew). Ink only grows between layouts, so a shadow taken
    /// away or a transform removed leaves more painted than needed, never less: the frames and hits stay the same.
    /// </summary>
    [Fact]
    public void ChangesBetweenLayoutsDrawAsAFreshClassificationDoes()
    {
        long now = 0;
        DocumentView view = View(LongPage(), v => v.Animations.Clock = () => now), reference = View(LongPage(), v => v.Animations.Clock = () => now);
        var interactions = new Dictionary<DocumentView, Interaction> { [view] = new Interaction(view, view.Style), [reference] = new Interaction(reference, reference.Style) };
        int step = 0;
        void Change(string what, Action<DocumentView, Interaction> change)
        {
            foreach (DocumentView v in new[] { view, reference })
            {
                change(v, interactions[v]);
                v.Update(Width, Height);
            }
            var fresh = new DisplayList();
            new Painter(reference.Layout, reference.Scroll) { Culls = false }.Paint(fresh);
            string at = $"step {++step}, {what}";
            Assert.True(Hits(fresh, reference.Document) == Hits(view.List, view.Document), $"{at}: the hits differ");
            AssertSameFrames(fresh, reference.Layout.Images, view.List, view.Layout.Images, at);
        }
        static void Style(DocumentView v, string id, string declarations) => v.Document.GetElementById(id)!.SetAttribute(v.Document.Atoms.Intern("style"), declarations);
        static void ScrollTo(DocumentView v, int y) => v.Scroll.ScrollTo(v.Document.DocumentElement!, 0, y);
        static LayoutRect Client(DocumentView v, string id)
        {
            Assert.True(v.TryGetClientRect(v.Document.GetElementById(id)!, out LayoutRect r));
            return r;
        }
        static (int X, int Y) Middle(DocumentView v, string id)
        {
            LayoutRect r = Client(v, id);
            return ((r.X + r.Width / 2) / 64, (r.Y + r.Height / 2) / 64);
        }
        // Plain rows (no transform, shadow or outline of their own) out of view: the last above it, the first below, with
        // how far out each is, in pixels.
        (string Id, int Distance) Out(bool below)
        {
            (string, int) found = default;
            for (int i = 0; i < 100; i += i % 9 == 0 ? 7 : 2)
            {
                LayoutRect r = Client(view, "r" + i);
                int top = r.Y / 64, bottom = (r.Y + r.Height + 63) / 64;
                if (below && top > Height)
                    return ("r" + i, top - Height);
                if (!below && bottom < 0)
                    found = ("r" + i, -bottom);
            }
            return found.Item1 != null ? found : throw new InvalidOperationException("no such row");
        }

        Change("scrolled", (v, _) => ScrollTo(v, 200));
        ((string below, int down), (string above, int up)) = (Out(below: true), Out(below: false));
        Change("a shadow cast up from below the viewport", (v, _) => Style(v, below, $"box-shadow: 0 -{down + 20}px 10px 4px rgba(0, 0, 0, 0.6)"));
        Change("the shadow taken away", (v, _) => Style(v, below, ""));
        Change("a row made translucent, a layer", (v, _) => Style(v, "r12", "opacity: 0.4"));
        Change("a row below moved up into view", (v, _) => Style(v, below, $"transform: translateY(-{down + 30}px)"));
        Change("its transform taken away", (v, _) => Style(v, below, ""));
        Change("an outline reaching down from above", (v, _) => Style(v, above, $"outline: 8px solid #ff00ff; outline-offset: {up + 10}px"));
        Change("a hidden row with a visible child", (v, _) => Style(v, "r13", "visibility: hidden"));
        Change("currentcolor behind a child", (v, _) => Style(v, "r17", "color: #0000ff"));
        Change("scrolled a little", (v, _) => ScrollTo(v, 237));
        Change("scrolled to the select", (v, _) => ScrollTo(v, 0));
        Change("the select opened", (v, i) =>
        {
            (int x, int y) = Middle(v, "pick");
            i.PointerDown(Interaction.PrimaryButton, x, y);
            i.PointerUp(Interaction.PrimaryButton, x, y);
            Assert.NotNull(i.OpenedSelect);
        });
        int pastSelect = (Client(view, "pick").Y + Client(view, "pick").Height) / 64 + 2;
        Change("the select scrolled out, its list still showing", (v, _) => ScrollTo(v, pastSelect));
        Change("the select closed", (v, i) => i.KeyDown(UiKey.Escape, UiModifiers.None));
        Change("the field focused", (v, i) =>
        {
            ScrollTo(v, 0);
            v.Update(Width, Height);
            (int x, int y) = Middle(v, "field");
            i.PointerDown(Interaction.PrimaryButton, x, y);
            i.PointerUp(Interaction.PrimaryButton, x, y);
        });
        Change("typed into", (v, i) => Type(i, " with more words typed"));
        Change("scrolled away", (v, _) => ScrollTo(v, 400));
        Change("typed into out of view", (v, i) =>
        {
            i.KeyDown(UiKey.Home, UiModifiers.None);
            Type(i, "start ");
        });
        Change("scrolled back", (v, _) => ScrollTo(v, 0));
        Assert.Equal(reference.Document.GetElementById("field")!.Control!.ScrollX, view.Document.GetElementById("field")!.Control!.ScrollX);

        // Decorations a list gives all its rows: into a relative layer and a turned row, not into the absolute badge.
        Change("a list decorated", (v, _) => Style(v, "first", "text-decoration: underline overline line-through; text-decoration-color: #ff0000"));
        Change("scrolled with its lines", (v, _) => ScrollTo(v, 237));
        Change("its decoration taken away", (v, _) => Style(v, "first", ""));

        // A parent's opacity animated, followed by a child taking it with inherit and no restyle that marks it.
        Change("an animation started", (v, _) =>
        {
            Style(v, "r1", "transition: opacity 1s linear");
            v.Update(Width, Height);
            Style(v, "r1", "transition: opacity 1s linear; opacity: 0.2");
            v.Document.GetElementById("r1")!.FirstElementChild!.SetAttribute(v.Document.Atoms.Intern("style"), "opacity: inherit; background-color: #00ff00");
        });
        for (int frame = 1; frame <= 3; frame++)
        {
            now = frame * 300;
            Change($"animation frame {frame}", (_, _) => { });
        }

        static void Type(Interaction interaction, string text)
        {
            foreach (char c in text)
                interaction.KeyDown(c == ' ' ? UiKey.Space : UiKey.Other, UiModifiers.None, c);
        }
    }
}
